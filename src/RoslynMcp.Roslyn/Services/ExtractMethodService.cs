using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.Extensions.Logging;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Extracts a selection of statements into a new method, using Roslyn's DataFlowAnalysis
/// to infer parameters (DataFlowsIn) and return values (DataFlowsOut).
/// </summary>
public sealed class ExtractMethodService : IExtractMethodService
{
    private readonly IWorkspaceManager _workspace;
    private readonly IPreviewStore _previewStore;
    private readonly ILogger<ExtractMethodService> _logger;
    private readonly IUnexpectedExceptionReporter? _exceptionReporter;

    public ExtractMethodService(
        IWorkspaceManager workspace,
        IPreviewStore previewStore,
        ILogger<ExtractMethodService> logger,
        IUnexpectedExceptionReporter? exceptionReporter = null)
    {
        _workspace = workspace;
        _previewStore = previewStore;
        _logger = logger;
        _exceptionReporter = exceptionReporter;
    }

    public async Task<RefactoringPreviewDto> PreviewExtractMethodAsync(
        string workspaceId, string filePath,
        int startLine, int startColumn, int endLine, int endColumn,
        string methodName, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(methodName))
            throw new PublicArgumentException("Method name must not be empty.", nameof(methodName));
        IdentifierValidation.ThrowIfInvalidPublicIdentifier(methodName, nameof(methodName), allowContextualKeywords: true);

        var (root, semanticModel, text, document, solution) =
            await ResolveDocumentAsync(workspaceId, filePath, ct).ConfigureAwait(false);

        var selectionSpan = BuildSelectionSpan(text, startLine, startColumn, endLine, endColumn,
            nameof(startLine), nameof(startColumn), nameof(endLine), nameof(endColumn));

        var (enclosingMember, statementsInSelection, parentBlock) =
            FindEnclosingMethodAndStatements(root, selectionSpan);

        if (parentBlock.Statements.Any(statement =>
                statement.SpanStart < selectionSpan.Start && selectionSpan.Start < statement.Span.End))
            return Refused(methodName,
                "Cannot extract: the selection starts inside a statement, which would stay behind. " +
                "Start the selection at the beginning of a statement.");

        if (ExtractMethodSafety.FindUsingDeclarationRefusal(statementsInSelection, parentBlock) is { } usingRefusal)
            return Refused(methodName, usingRefusal);

        // The analyses below cover the contiguous selection; only these statements become the new method's body.
        var movedStatements = ExtractMethodSafety.SelectMovedStatements(semanticModel, enclosingMember, statementsInSelection, ct);
        if (movedStatements.Count == 0)
            return Refused(methodName,
                "Cannot extract: the selection contains only declarations that code outside it uses, so nothing would move.");

        if (FindTakenNameRefusal(semanticModel, enclosingMember, movedStatements, methodName, ct) is { } nameRefusal)
            return Refused(methodName, nameRefusal);

        var (parameters, flowsOut, carried, variablesDeclaredInRegion, isStatic, dataFlow, outputs) =
            AnalyzeFlowAndInferSignature(
                semanticModel, statementsInSelection, enclosingMember,
                _exceptionReporter, startLine, endLine);
        PassSharedStorageByReference(
            semanticModel, enclosingMember, movedStatements, dataFlow, outputs, parameters, flowsOut, ct);

        if (ExtractMethodSafety.FindByReferenceRefusal(
                semanticModel, enclosingMember, movedStatements, carried, ct) is { } byReferenceRefusal)
            return Refused(methodName, byReferenceRefusal);

        if (ExtractMethodSafety.FindEscapingDeclarationRefusal(
                semanticModel, enclosingMember, movedStatements, carried, ct) is { } escapingRefusal)
            return Refused(methodName, escapingRefusal);

        if (ExtractMethodSafety.FindUncarriedSymbolRefusal(
                semanticModel, enclosingMember, movedStatements, carried, ct) is { } uncarriedRefusal)
            return Refused(methodName, uncarriedRefusal);

        if (ExtractMethodSafety.FindReturnedSharedVariableRefusal(
                semanticModel, enclosingMember, movedStatements, carried, ct) is { } sharedReturnRefusal)
            return Refused(methodName, sharedReturnRefusal);

        var isAsync = ContainsAwait(movedStatements);
        if (isAsync && flowsOut.Count == 1 && flowsOut[0].Type?.IsRefLikeType == true)
        {
            var refStructName = flowsOut[0].Type!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            return new RefactoringPreviewDto(
                string.Empty,
                $"Cannot extract async method returning ref struct '{refStructName}'",
                [],
                null,
                GuidanceMessage: "Cannot extract: an async extracted method cannot return a ref struct type. Extract a synchronous helper or avoid returning the ref struct across await.");
        }

        var returnValueAnnotation = new SyntaxAnnotation();
        var extractedMethodAnnotation = new SyntaxAnnotation();
        var callSiteAnnotation = new SyntaxAnnotation();
        // A struct method that promises not to mutate `this` can only call a method that promises the same.
        var isReadOnly = enclosingMember.Modifiers.Any(SyntaxKind.ReadOnlyKeyword);
        var (newMethod, callStatement) =
            BuildMethodAndCallSite(methodName, parameters, flowsOut, variablesDeclaredInRegion, isStatic,
                isReadOnly, isAsync, semanticModel, enclosingMember.SpanStart,
                movedStatements, returnValueAnnotation, extractedMethodAnnotation, callSiteAnnotation);

        var newRoot = ReplaceStatementsAndInsertMethod(
            root, parentBlock, statementsInSelection,
            [callStatement, .. statementsInSelection.Except(movedStatements)], newMethod, enclosingMember);

        if (flowsOut.Count == 1 && flowsOut[0].Type is { IsReferenceType: true } declaredType &&
            declaredType.NullableAnnotation != NullableAnnotation.None)
        {
            // The local's declared annotation does not describe its flow state at the
            // synthesized return. Ask the semantic model of the candidate method, where
            // the moved statements and parameters have their final scope and order.
            var candidateDocument = document.WithSyntaxRoot(newRoot);
            newRoot = await candidateDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
                ?? throw new InvalidOperationException("Extracted method produced no syntax root.");
            var candidateModel = await candidateDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
                ?? throw new InvalidOperationException("Extracted method semantic model could not be created.");
            var returnedValue = newRoot.GetAnnotatedNodes(returnValueAnnotation)
                .OfType<IdentifierNameSyntax>()
                .Single();
            var flowState = candidateModel.GetTypeInfo(returnedValue, ct).Nullability.FlowState;
            var returnAnnotation = flowState switch
            {
                NullableFlowState.NotNull => NullableAnnotation.NotAnnotated,
                NullableFlowState.MaybeNull => NullableAnnotation.Annotated,
                _ => declaredType.NullableAnnotation,
            };
            if (returnAnnotation != declaredType.NullableAnnotation)
            {
                var candidateMethod = newRoot.GetAnnotatedNodes(extractedMethodAnnotation)
                    .OfType<MethodDeclarationSyntax>()
                    .Single();
                var returnType = BuildExtractedReturnType(
                    declaredType.WithNullableAnnotation(returnAnnotation),
                    isAsync,
                    semanticModel,
                    enclosingMember.SpanStart);
                newRoot = newRoot.ReplaceNode(candidateMethod,
                    candidateMethod.WithReturnType(returnType.WithTriviaFrom(candidateMethod.ReturnType)));

                if (variablesDeclaredInRegion.Contains(flowsOut[0].Name))
                {
                    // A `var` replacement would infer the narrowed method return type,
                    // changing the original local's declared nullable type at the caller.
                    var callSite = newRoot.GetAnnotatedNodes(callSiteAnnotation)
                        .OfType<LocalDeclarationStatementSyntax>()
                        .Single();
                    var localType = SyntaxFactory.ParseTypeName(
                        declaredType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
                    newRoot = newRoot.ReplaceNode(callSite,
                        callSite.WithDeclaration(callSite.Declaration.WithType(localType)));
                }
            }
        }

        // dr-9-7-produces-output-that-violates-project-formatting +
        // dr-9-9-format-bug-004-produces-malformed-body-closing-b: route the synthesized
        // method declaration AND the synthesized call statement through Roslyn's
        // `Formatter.FormatAsync` so editorconfig-driven indentation, spacing, and
        // brace placement are applied. Both the new method and the call statement
        // carry `Formatter.Annotation`; the formatter touches only those nodes plus
        // their immediate context, leaving the rest of the document untouched.
        var documentWithEdit = document.WithSyntaxRoot(newRoot);
        var formattedDocument = await Formatter.FormatAsync(
            documentWithEdit,
            Formatter.Annotation,
            options: null,
            cancellationToken: ct).ConfigureAwait(false);
        var formattedRoot = await formattedDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Formatted document produced no syntax root.");
        var newSolution = solution.WithDocumentSyntaxRoot(document.Id, formattedRoot);
        if (await ExtractMethodSafety.FindIntroducedDiagnosticRefusalAsync(solution, newSolution, document.Project.Id, ct)
                .ConfigureAwait(false) is { } diagnosticRefusal)
            return Refused(methodName, diagnosticRefusal);

        var changes = await SolutionDiffHelper.ComputeChangesAsync(solution, newSolution, ct).ConfigureAwait(false);
        var description = $"Extract {movedStatements.Count} statement(s) into method '{methodName}'";
        var token = _previewStore.Store(
            // Item #4 — pass changes so the store knows whether the diff was truncated.
            workspaceId, newSolution,
            _workspace.GetCurrentVersion(workspaceId), description, changes, PreviewKind.ExtractMethod);

        _logger.LogDebug("Extract method preview: {Description}", description);

        return new RefactoringPreviewDto(token, description, changes, null);
    }

    /// <summary>The empty-token envelope: nothing is stored and <paramref name="reason"/> says why.</summary>
    private static RefactoringPreviewDto Refused(string methodName, string reason) =>
        new(string.Empty, $"Cannot extract method '{methodName}'", [], null, GuidanceMessage: reason);

    /// <summary>Refuses a method name that existing code, or the new call, could bind differently (see <see cref="TakenMemberName"/>).</summary>
    private static string? FindTakenNameRefusal(
        SemanticModel model, MemberDeclarationSyntax member, IReadOnlyList<StatementSyntax> moved, string methodName,
        CancellationToken ct)
    {
        var name = IdentifierValidation.CreateMemberIdentifierToken(methodName).ValueText;
        if (member.Parent is not TypeDeclarationSyntax type || model.GetDeclaredSymbol(type, ct) is not { } owner)
            return null;

        var isInstance = !member.Modifiers.Any(SyntaxKind.StaticKeyword);
        return TakenMemberName.IsVisibleInOwner(model.Compilation, owner, name, includeExtensions: isInstance, ct)
            || TakenMemberName.IsLocalNameAt(model, moved[0].SpanStart, name, moved)
            ? $"Cannot extract: '{name}' already names a member or local visible in '{owner.Name}', so a method of that " +
                "name could change what existing code or the new call binds to. Choose a different method name."
            : null;
    }

    private async Task<(CompilationUnitSyntax Root, SemanticModel Model, Microsoft.CodeAnalysis.Text.SourceText Text, Document Document, Solution Solution)>
        ResolveDocumentAsync(string workspaceId, string filePath, CancellationToken ct)
    {
        var solution = _workspace.GetCurrentSolution(workspaceId);
        var document = SymbolResolver.FindDocument(solution, filePath)
            ?? throw new InvalidOperationException($"Document not found: {filePath}");

        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new InvalidOperationException("Source document must be a C# compilation unit.");

        var semanticModel = await document.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Semantic model could not be created.");

        var text = await document.GetTextAsync(ct).ConfigureAwait(false);

        return (root, semanticModel, text, document, solution);
    }

    private static Microsoft.CodeAnalysis.Text.TextSpan BuildSelectionSpan(
        Microsoft.CodeAnalysis.Text.SourceText text,
        int startLine, int startColumn, int endLine, int endColumn,
        string startLineParameter, string startColumnParameter,
        string endLineParameter, string endColumnParameter)
    {
        var startPosition = ResolveSelectionPosition(text, startLine, startColumn, startLineParameter, startColumnParameter);
        var endPosition = ResolveSelectionPosition(text, endLine, endColumn, endLineParameter, endColumnParameter);
        if (startLine > endLine)
            throw new PublicArgumentException(
                $"{startLineParameter} must not be after {endLineParameter}.", startLineParameter);
        if (startLine == endLine && startColumn > endColumn)
            throw new PublicArgumentException(
                $"{startColumnParameter} must not be after {endColumnParameter} on the same line.", startColumnParameter);

        return Microsoft.CodeAnalysis.Text.TextSpan.FromBounds(startPosition, endPosition);
    }

    private static int ResolveSelectionPosition(
        Microsoft.CodeAnalysis.Text.SourceText text, int line, int column,
        string lineParameter, string columnParameter)
    {
        if (line < 1 || line > text.Lines.Count)
            throw new PublicArgumentOutOfRangeException(
                $"{lineParameter} must be between 1 and the source line count.", lineParameter);

        var sourceLine = text.Lines[line - 1];
        if (column < 1 || (long)column > (long)sourceLine.Span.Length + 1)
            throw new PublicArgumentOutOfRangeException(
                $"{columnParameter} must be between 1 and the selected line length plus 1.", columnParameter);

        // Bounds above make this sum no greater than sourceLine.End (and therefore text.Length).
        return checked(sourceLine.Start + (column - 1));
    }

    private static (MemberDeclarationSyntax EnclosingMember, List<StatementSyntax> Statements, BlockSyntax ParentBlock)
        FindEnclosingMethodAndStatements(CompilationUnitSyntax root, Microsoft.CodeAnalysis.Text.TextSpan selectionSpan)
    {
        var enclosingMember = root.FindNode(selectionSpan)
            .AncestorsAndSelf()
            .OfType<MemberDeclarationSyntax>()
            .FirstOrDefault(m => m is MethodDeclarationSyntax)
            ?? throw new InvalidOperationException("Selection must be inside a method body.");

        var statementsInSelection = FindStatementsInSelection(enclosingMember, selectionSpan);
        if (statementsInSelection.Count == 0)
            throw new InvalidOperationException(
                "No complete statements found in selection. Select one or more complete statements.");

        var parentBlock = statementsInSelection[0].Parent as BlockSyntax;
        if (parentBlock is null || statementsInSelection.Any(s => s.Parent != parentBlock))
            throw new InvalidOperationException(
                "All selected statements must be in the same block scope.");

        return (enclosingMember, statementsInSelection, parentBlock);
    }

    /// <summary>A parameter of the extracted method; <see cref="Modifier"/> is absent for a by-value one.</summary>
    private sealed record ExtractedParameter(
        string Name, ITypeSymbol? Type, SyntaxToken Modifier = default, bool SuppressNullArgument = false);

    private static (List<ExtractedParameter> Parameters, List<(string Name, ITypeSymbol? Type)> FlowsOut, HashSet<ISymbol> Carried, HashSet<string> VariablesDeclaredInRegion, bool IsStatic, DataFlowAnalysis DataFlow, List<ISymbol> Outputs)
        AnalyzeFlowAndInferSignature(
            SemanticModel semanticModel,
            List<StatementSyntax> statementsInSelection,
            MemberDeclarationSyntax enclosingMember,
            IUnexpectedExceptionReporter? exceptionReporter,
            int startLine,
            int endLine)
    {
        var firstStatement = statementsInSelection[0];
        var lastStatement = statementsInSelection[^1];

        DataFlowAnalysis? dataFlow;
        try
        {
            dataFlow = semanticModel.AnalyzeDataFlow(firstStatement, lastStatement);
        }
        catch (ArgumentException ex)
        {
            // analysis-flow-error-detail-redaction: never publish raw Roslyn exception text
            // in the client-visible failure message; route through the shared secret-safe
            // projection and keep the original exception server-side as InnerException.
            throw FlowAnalysisFailurePolicy.CreateFailure(
                exceptionReporter, ex, FlowAnalysisOperation.ExtractMethod, startLine, endLine);
        }

        if (dataFlow is null || !dataFlow.Succeeded)
            throw new InvalidOperationException("Data flow analysis did not succeed for the selected region.");

        var controlFlow = semanticModel.AnalyzeControlFlow(firstStatement, lastStatement);
        if (controlFlow is null || !controlFlow.Succeeded)
            throw new InvalidOperationException("Control flow analysis did not succeed for the selected region.");

        if (controlFlow.ReturnStatements.Length > 0)
            throw new InvalidOperationException(
                "Cannot extract: the selection contains return statements. " +
                "Extract method requires a single-exit region without return statements.");

        // extract-method-input-null-flow: the parameter type follows the flow state where the moved
        // code is entered, not only the declared annotation. Written inputs keep the declared type.
        var entryPosition = firstStatement.SpanStart;
        var parameters = dataFlow.DataFlowsIn
            .Where(IsCapturableVariable)
            .Select(s => (s.Name, Type: AdjustExtractedParameterType(
                s, GetSymbolType(s), dataFlow.WrittenInside, semanticModel, entryPosition)))
            .Where(p => p.Type is not null)
            .ToList();

        // Data flow reports a constant declared in the selection like any variable, but returning it would turn it
        // into a local in the caller. It stays in the caller or the extraction is refused.
        var outputs = dataFlow.DataFlowsOut
            .Where(IsCapturableVariable)
            .Where(s => s is not ILocalSymbol { IsConst: true })
            .ToList();

        var flowsOut = outputs
            .Select(s => (s.Name, Type: GetSymbolType(s)))
            .Where(p => p.Type is not null)
            .ToList();

        if (flowsOut.Count > 1)
            throw new InvalidOperationException(
                $"Cannot extract: {flowsOut.Count} variables flow out of the selection " +
                $"({string.Join(", ", flowsOut.Select(v => v.Name))}). " +
                "Extract method supports at most one output variable as a return value.");

        // extract-method-apply-var-redeclaration: VariablesDeclared lists symbols whose declaration
        // is INSIDE the extracted region. If the single flowsOut variable is in this set the call
        // site needs `var x = M(...)` to introduce it; if it's NOT in this set the variable was
        // declared in an enclosing scope and we must emit a plain assignment `x = M(...)` —
        // otherwise we shadow the existing local and produce CS0136 + CS0841.
        var variablesDeclaredInRegion = dataFlow.VariablesDeclared
            .Where(s => s is ILocalSymbol)
            .Select(s => s.Name)
            .ToHashSet(StringComparer.Ordinal);

        if (flowsOut.Count == 1)
        {
            var outName = flowsOut[0].Name;
            var declaredInside = variablesDeclaredInRegion.Contains(outName);
            var inParameters = parameters.Any(p => p.Name == outName);
            var alwaysAssigned = dataFlow.AlwaysAssigned.Any(s => s.Name == outName);

            if (!declaredInside && !inParameters && !alwaysAssigned)
            {
                if (flowsOut[0].Type is { IsValueType: true, SpecialType: SpecialType.None })
                {
                    // A struct local mutated via field/property writes (e.g. `s.X = 1;`) is in
                    // DataFlowsOut without being in DataFlowsIn or AlwaysAssigned. Pass it as a
                    // parameter so other fields are preserved and `return s;` is definitely assigned.
                    parameters.Add(flowsOut[0]);
                }
                else
                {
                    throw new InvalidOperationException(
                        $"Cannot extract: variable '{outName}' flows out of the selection but is not always assigned. " +
                        "This typically indicates a compound write (e.g. `x +=`) that cannot be safely replaced with a plain assignment from the extracted method.");
                }
            }
        }

        var isStatic = enclosingMember.Modifiers.Any(SyntaxKind.StaticKeyword);

        // The symbols the extracted method declares for itself, as a parameter or as its returned local.
        var carried = dataFlow.DataFlowsIn.Where(IsCapturableVariable).Concat(outputs)
            .ToHashSet(SymbolEqualityComparer.Default);

        var signature = parameters.Select(p => new ExtractedParameter(p.Name, p.Type)).ToList();
        return (signature, flowsOut, carried, variablesDeclaredInRegion, isStatic, dataFlow, outputs);
    }

    // Item #9 — extract-method-preview-fabricates-this-parameter. `DataFlowsIn`
    // includes the implicit `this` pointer when the extracted region reads instance
    // state via an unqualified member access (e.g. `_field`). Roslyn models `this`
    // as an `IParameterSymbol` subtype (`IThisParameterSymbol`) whose Name is
    // literally "this" and Type is the containing type. Without the explicit
    // exclusion below, the filter `s is ILocalSymbol or IParameterSymbol` accepts
    // it, the rendered parameter list becomes `(MusicManager this, Audio item, …)`,
    // and the generated method fails to compile (audit: Jellyfin stress test §5).
    // The extracted method is always declared on the same containing type (isStatic
    // is derived from the enclosing member below), so `this` is implicitly available
    // — the exclusion is correct for every branch.
    private static bool IsCapturableVariable(ISymbol s)
        => s is ILocalSymbol
           || (s is IParameterSymbol parameter && !parameter.IsThis);

    private static void PassSharedStorageByReference(
        SemanticModel semanticModel,
        MemberDeclarationSyntax enclosingMember,
        List<StatementSyntax> movedStatements,
        DataFlowAnalysis dataFlow,
        List<ISymbol> outputs,
        List<ExtractedParameter> signature,
        List<(string Name, ITypeSymbol? Type)> flowsOut,
        CancellationToken ct)
    {
        // A copy of a ref or out parameter, or of a variable whose storage is shared, loses writes and misses later
        // changes, so the new method receives the reference itself and does not return it. This runs after the output
        // checks of the signature inference, which keep deciding on every output.
        var byReference = dataFlow.DataFlowsIn.Concat(outputs)
            .Where(IsCapturableVariable)
            .Distinct(SymbolEqualityComparer.Default)
            .Where(symbol => symbol is IParameterSymbol { RefKind: RefKind.Ref or RefKind.Out }
                || (!dataFlow.VariablesDeclared.Contains(symbol, SymbolEqualityComparer.Default)
                    && ExtractMethodSafety.CopyCanDiverge(semanticModel, enclosingMember, movedStatements, symbol, ct)));
        foreach (var symbol in byReference)
        {
            var declaredType = GetSymbolType(symbol)!;
            // `out` only where the new method assigns it on every path and never reads the incoming value.
            var isOut = symbol is IParameterSymbol { RefKind: RefKind.Out }
                && !dataFlow.DataFlowsIn.Contains(symbol, SymbolEqualityComparer.Default)
                && dataFlow.AlwaysAssigned.Contains(symbol, SymbolEqualityComparer.Default);
            var modifier = SyntaxFactory.Token(isOut ? SyntaxKind.OutKeyword : SyntaxKind.RefKeyword);
            var index = signature.FindIndex(p => p.Name == symbol.Name);
            if (index < 0)
            {
                signature.Add(new ExtractedParameter(symbol.Name, declaredType, modifier));
            }
            else if (declaredType.NullableAnnotation == NullableAnnotation.NotAnnotated
                && signature[index].Type?.NullableAnnotation == NullableAnnotation.Annotated)
            {
                // A reference must match nullability both ways, so it cannot be widened like a value: keep the
                // declared type and suppress the maybe-null state on the argument.
                signature[index] = new ExtractedParameter(symbol.Name, declaredType, modifier, SuppressNullArgument: true);
            }
            else
            {
                signature[index] = signature[index] with { Modifier = modifier };
            }
            flowsOut.RemoveAll(output => output.Name == symbol.Name);
        }
    }

    private static (MethodDeclarationSyntax NewMethod, StatementSyntax CallStatement)
        BuildMethodAndCallSite(
            string methodName,
            List<ExtractedParameter> parameters,
            List<(string Name, ITypeSymbol? Type)> flowsOut,
            HashSet<string> variablesDeclaredInRegion,
            bool isStatic,
            bool isReadOnly,
            bool isAsync,
            SemanticModel semanticModel,
            int returnTypePosition,
            List<StatementSyntax> movedStatements,
            SyntaxAnnotation returnValueAnnotation,
            SyntaxAnnotation extractedMethodAnnotation,
            SyntaxAnnotation callSiteAnnotation)
    {
        var returnType = BuildExtractedReturnType(
            flowsOut.Count == 1 ? flowsOut[0].Type : null,
            isAsync,
            semanticModel,
            returnTypePosition);

        var accessModifier = SyntaxFactory.Token(SyntaxKind.PrivateKeyword);

        // dr-9-7 / dr-9-9: build the parameter list with raw factory nodes — no manual
        // trailing-space hacks. `Formatter.FormatAsync` (invoked on the final document
        // in PreviewExtractMethodAsync) inserts proper spacing per editorconfig.
        var parameterList = SyntaxFactory.ParameterList(
            SyntaxFactory.SeparatedList(
                parameters.Select(p =>
                    SyntaxFactory.Parameter(SyntaxFactory.Identifier(p.Name))
                        .WithModifiers(p.Modifier.IsKind(SyntaxKind.None) ? default : SyntaxFactory.TokenList(p.Modifier))
                        .WithType(SyntaxFactory.ParseTypeName(
                            p.Type!.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))))));

        // Build extracted method body. Statements are taken verbatim from the source —
        // their original trivia (including indentation and line breaks for multi-line
        // chains) is preserved. The block is wrapped in elastic braces so the formatter
        // re-indents the body to match the target class scope while keeping intra-statement
        // formatting intact (dr-9-9: closing-brace + body-indent regression).
        var extractedStatements = new List<StatementSyntax>(movedStatements);
        if (flowsOut.Count == 1)
        {
            var outName = flowsOut[0].Name;
            if (!variablesDeclaredInRegion.Contains(outName) &&
                !parameters.Any(parameter => parameter.Name == outName))
            {
                // A write-only outer local is in DataFlowsOut but not DataFlowsIn. It
                // still needs a declaration inside the extracted method; passing the
                // caller's value would reject an originally unassigned local.
                extractedStatements.Insert(0,
                    SyntaxFactory.LocalDeclarationStatement(
                        SyntaxFactory.VariableDeclaration(
                            SyntaxFactory.ParseTypeName(flowsOut[0].Type!
                                .ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat)),
                            SyntaxFactory.SingletonSeparatedList(
                                SyntaxFactory.VariableDeclarator(outName)))));
            }
            extractedStatements.Add(
                SyntaxFactory.ReturnStatement(
                    SyntaxFactory.IdentifierName(outName)
                        .WithAdditionalAnnotations(returnValueAnnotation)));
        }

        var body = SyntaxFactory.Block(
            SyntaxFactory.Token(SyntaxKind.OpenBraceToken)
                .WithLeadingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed),
            SyntaxFactory.List(extractedStatements),
            SyntaxFactory.Token(SyntaxKind.CloseBraceToken)
                .WithLeadingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)
                .WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed));

        // Use Formatter.Annotation so the document-wide Formatter.FormatAsync pass
        // (in PreviewExtractMethodAsync) re-flows whitespace inside this method —
        // including class-scope indentation on the declaration line and a clean
        // newline before the next sibling member's closing brace.
        var modifiers = new List<SyntaxToken> { accessModifier };
        if (isStatic)
            modifiers.Add(SyntaxFactory.Token(SyntaxKind.StaticKeyword));
        if (isReadOnly)
            modifiers.Add(SyntaxFactory.Token(SyntaxKind.ReadOnlyKeyword));
        if (isAsync)
            modifiers.Add(SyntaxFactory.Token(SyntaxKind.AsyncKeyword));

        var newMethod = SyntaxFactory.MethodDeclaration(returnType, IdentifierValidation.CreateMemberIdentifierToken(methodName))
            .WithModifiers(SyntaxFactory.TokenList(modifiers))
            .WithParameterList(parameterList)
            .WithBody(body)
            .WithLeadingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)
            .WithAdditionalAnnotations(Formatter.Annotation, extractedMethodAnnotation);

        // Build call site with raw factory nodes; spacing around `=`, `,`, etc. is
        // handled by Formatter.FormatAsync via the Formatter.Annotation tag below.
        var arguments = SyntaxFactory.ArgumentList(
            SyntaxFactory.SeparatedList(
                parameters.Select(p =>
                {
                    ExpressionSyntax value = SyntaxFactory.IdentifierName(p.Name);
                    if (p.SuppressNullArgument)
                        value = SyntaxFactory.PostfixUnaryExpression(SyntaxKind.SuppressNullableWarningExpression, value);
                    return SyntaxFactory.Argument(value).WithRefKindKeyword(p.Modifier);
                })));

        ExpressionSyntax callExpression = SyntaxFactory.InvocationExpression(
            SyntaxFactory.IdentifierName(IdentifierValidation.CreateMemberIdentifierToken(methodName)), arguments);
        if (isAsync)
            callExpression = SyntaxFactory.AwaitExpression(callExpression);

        StatementSyntax callStatement;
        if (flowsOut.Count == 1)
        {
            var outName = flowsOut[0].Name;
            // extract-method-apply-var-redeclaration: if the variable was declared OUTSIDE the
            // extracted region (not in dataFlow.VariablesDeclared), emit a plain assignment to
            // avoid CS0136 (variable shadowing) + CS0841 (use before declaration). Only synthesize
            // `var x = M(...)` when x is genuinely a new local introduced by the extracted region.
            if (variablesDeclaredInRegion.Contains(outName))
            {
                callStatement = SyntaxFactory.LocalDeclarationStatement(
                    SyntaxFactory.VariableDeclaration(
                        SyntaxFactory.IdentifierName("var"),
                        SyntaxFactory.SingletonSeparatedList(
                            SyntaxFactory.VariableDeclarator(outName)
                                .WithInitializer(SyntaxFactory.EqualsValueClause(callExpression)))));
            }
            else
            {
                callStatement = SyntaxFactory.ExpressionStatement(
                    SyntaxFactory.AssignmentExpression(
                        SyntaxKind.SimpleAssignmentExpression,
                        SyntaxFactory.IdentifierName(outName),
                        callExpression));
            }
        }
        else
        {
            callStatement = SyntaxFactory.ExpressionStatement(callExpression);
        }

        // Preserve the leading trivia from the original first statement so the call site
        // sits at the correct column inside the enclosing block, but tag the node with
        // Formatter.Annotation so `Formatter.FormatAsync` corrects intra-statement
        // spacing (e.g., the `=` and `,` tokens) per editorconfig.
        callStatement = callStatement
            .WithLeadingTrivia(movedStatements[0].GetLeadingTrivia())
            .WithTrailingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)
            .WithAdditionalAnnotations(Formatter.Annotation, callSiteAnnotation);

        return (newMethod, callStatement);
    }

    private static CompilationUnitSyntax ReplaceStatementsAndInsertMethod(
        CompilationUnitSyntax root,
        BlockSyntax parentBlock,
        List<StatementSyntax> statementsInSelection,
        IReadOnlyList<StatementSyntax> replacement,
        MethodDeclarationSyntax newMethod,
        MemberDeclarationSyntax enclosingMember)
    {
        // Replace the selection with the call site, followed by any declaration that stays in the caller.
        var newStatements = new List<SyntaxNode>();
        var replacedCallSite = false;

        foreach (var statement in parentBlock.Statements)
        {
            if (statementsInSelection.Contains(statement))
            {
                if (!replacedCallSite)
                {
                    newStatements.AddRange(replacement);
                    replacedCallSite = true;
                }
            }
            else
            {
                newStatements.Add(statement);
            }
        }

        var newBlock = parentBlock.WithStatements(
            SyntaxFactory.List(newStatements.Cast<StatementSyntax>()));

        // Find the immediate enclosing member and its containing type declaration.
        var topLevelMember = enclosingMember.AncestorsAndSelf()
            .OfType<MemberDeclarationSyntax>()
            .FirstOrDefault(m => m.Parent is TypeDeclarationSyntax)
            ?? enclosingMember;

        var typeDecl = topLevelMember.Parent as TypeDeclarationSyntax
            ?? throw InvalidOperationErrors.Internal("Could not find the enclosing type declaration.");

        // Apply block replacement and track the enclosing type and top-level member by annotation
        // so same-named types (different namespaces, generic arity, or nested) are never confused.
        // Annotate `rewritten` (not `original`) so the inner block replacement is preserved.
        var typeAnnotation = new SyntaxAnnotation();
        var topMemberAnnotation = new SyntaxAnnotation();
        var newRoot = root.ReplaceNodes(
            new SyntaxNode[] { parentBlock, topLevelMember, typeDecl },
            (original, rewritten) =>
            {
                if (original == parentBlock)
                    return newBlock;
                if (original == topLevelMember)
                    return rewritten.WithAdditionalAnnotations(topMemberAnnotation);
                if (original == typeDecl)
                    return rewritten.WithAdditionalAnnotations(typeAnnotation);
                return rewritten;
            });

        var newTypeDecl = newRoot.GetAnnotatedNodes(typeAnnotation)
            .OfType<TypeDeclarationSyntax>()
            .Single();
        var newTopLevelMember = newTypeDecl.GetAnnotatedNodes(topMemberAnnotation)
            .OfType<MemberDeclarationSyntax>()
            .Single();

        var memberIndex = newTypeDecl.Members.IndexOf(newTopLevelMember);
        var updatedMembers = memberIndex >= 0
            ? newTypeDecl.Members.Insert(memberIndex + 1, newMethod)
            : newTypeDecl.Members.Add(newMethod);
        newRoot = newRoot.ReplaceNode(newTypeDecl, newTypeDecl.WithMembers(updatedMembers));

        // dependency-inversion-noisy-diff: avoid reformatting the entire compilation unit;
        // only the extracted method node was normalized earlier in the pipeline.
        return newRoot;
    }

    private static bool ContainsAwait(IEnumerable<StatementSyntax> statements)
    {
        foreach (var statement in statements)
        {
            foreach (var node in statement.DescendantNodesAndSelf(
                         n => n is not (LambdaExpressionSyntax or AnonymousMethodExpressionSyntax or LocalFunctionStatementSyntax)))
            {
                if (node is AwaitExpressionSyntax
                    || (node is CommonForEachStatementSyntax fe && fe.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword))
                    || (node is UsingStatementSyntax us && us.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword))
                    || (node is LocalDeclarationStatementSyntax ld && ld.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword)))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static TypeSyntax BuildExtractedReturnType(
        ITypeSymbol? flowOutType,
        bool isAsync,
        SemanticModel semanticModel,
        int position)
    {
        if (!isAsync)
        {
            return flowOutType is not null
                ? SyntaxFactory.ParseTypeName(flowOutType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))
                : SyntaxFactory.PredefinedType(SyntaxFactory.Token(SyntaxKind.VoidKeyword));
        }

        if (flowOutType is not null)
        {
            var taskOfT = semanticModel.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task`1");
            if (taskOfT is not null)
            {
                var constructed = taskOfT.Construct(flowOutType);
                return SyntaxFactory.ParseTypeName(constructed.ToMinimalDisplayString(semanticModel, position));
            }

            var innerTypeName = flowOutType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat);
            return SyntaxFactory.ParseTypeName($"global::System.Threading.Tasks.Task<{innerTypeName}>");
        }

        var taskType = semanticModel.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");
        return taskType is not null
            ? SyntaxFactory.ParseTypeName(taskType.ToMinimalDisplayString(semanticModel, position))
            : SyntaxFactory.ParseTypeName("global::System.Threading.Tasks.Task");
    }

    private static List<StatementSyntax> FindStatementsInSelection(
        SyntaxNode enclosingMember, Microsoft.CodeAnalysis.Text.TextSpan selectionSpan)
    {
        // extract-method-preview-same-block-scope-false-negative (gh #744):
        // the previous implementation walked every descendant `StatementSyntax`
        // and filtered with `selectionSpan.Contains(s.Span)`. That predicate
        // rejected the outer statement when `BuildSelectionSpan` produced an
        // end position one short of the statement's exclusive `Span.End` — the
        // classic "endColumn points at the closing brace" case — while still
        // accepting the statement's nested-block children. The collected set
        // then mixed children of the enclosing block with children of a nested
        // block, and the caller's same-parent guard fired the false-negative
        // "All selected statements must be in the same block scope" error.
        //
        // The fix is two changes in one:
        //
        //   (a) anchor the selection on statement start (`SpanStart`) rather
        //       than full-span containment, so a multi-line statement whose
        //       closing brace lands exactly at `selectionSpan.End` is captured;
        //
        //   (b) restrict the collected set to DIRECT statement children of
        //       the innermost block enclosing the selection start, so we do
        //       not also collect descendants from compound statements (e.g.
        //       the `if`-body children when the user selected the `if` as a
        //       whole). The caller's same-parent guard then naturally holds.
        var targetBlock = FindEnclosingBlock(enclosingMember, selectionSpan.Start);
        if (targetBlock is null)
            return new List<StatementSyntax>();

        return targetBlock.Statements
            .Where(s => s.SpanStart >= selectionSpan.Start
                     && s.SpanStart < selectionSpan.End)
            .OrderBy(s => s.SpanStart)
            .ToList();
    }

    private static BlockSyntax? FindEnclosingBlock(SyntaxNode enclosingMember, int position)
    {
        // Walk from the token at `position` up to the enclosing member,
        // returning the first `BlockSyntax` ancestor. `FindToken` skips
        // leading trivia and returns the next real token, so selections
        // starting on indentation whitespace still resolve to the correct
        // statement's containing block.
        var token = enclosingMember.FindToken(position);
        var current = token.Parent;
        while (current is not null && current != enclosingMember.Parent)
        {
            if (current is BlockSyntax block)
                return block;
            current = current.Parent;
        }
        return null;
    }

    private static ITypeSymbol? GetSymbolType(ISymbol symbol) => symbol switch
    {
        ILocalSymbol local => local.Type,
        IParameterSymbol param => param.Type,
        _ => null
    };

    /// <summary>
    /// extract_method input parameter type: the declared type, adjusted to the entry flow state of the
    /// symbol at the first statement of the region. A symbol the region writes keeps its declared type.
    /// </summary>
    private static ITypeSymbol? AdjustExtractedParameterType(
        ISymbol symbol,
        ITypeSymbol? declared,
        IEnumerable<ISymbol> writtenInside,
        SemanticModel model,
        int entryPosition)
    {
        if (declared is null) return null;
        if (writtenInside.Any(written => SymbolEqualityComparer.Default.Equals(written, symbol)))
            return declared;

        var entry = model.GetSpeculativeTypeInfo(
            entryPosition, VariableReference(symbol.Name), SpeculativeBindingOption.BindAsExpression)
            .Nullability.FlowState;
        return ApplyEntryFlowState(declared, entry);
    }

    /// <summary>
    /// The shared rule for synthesized parameter types: (declared type, entry flow state) -> emitted type.
    /// Only the top-level annotation changes. A non-null entry narrows a nullable declaration; a MaybeNull
    /// entry widens a non-null declaration, unless the type parameter is not proven non-null. Value types,
    /// oblivious declarations and oblivious flow stay as declared.
    /// </summary>
    private static ITypeSymbol ApplyEntryFlowState(ITypeSymbol declared, NullableFlowState entry)
    {
        if (declared.IsValueType) return declared;
        return (declared.NullableAnnotation, entry) switch
        {
            (NullableAnnotation.Annotated, NullableFlowState.NotNull)
                => declared.WithNullableAnnotation(NullableAnnotation.NotAnnotated),
            (NullableAnnotation.NotAnnotated, NullableFlowState.MaybeNull) when CanBeNullableWhenWidened(declared)
                => declared.WithNullableAnnotation(NullableAnnotation.Annotated),
            _ => declared,
        };
    }

    /// <summary>
    /// Widening to nullable is only safe when the type is not a type parameter that admits null (unconstrained,
    /// <c>class?</c>, or chained to such a parameter): its normal flow state is MaybeNull, so <c>T?</c> would make
    /// a later <c>List&lt;T&gt;.Add(v)</c> warn. A constraint naming another type parameter (<c>where T : U</c>)
    /// is annotated non-null even when <c>U</c> is unconstrained, so it proves only what <c>U</c> proves.
    /// </summary>
    private static bool CanBeNullableWhenWidened(ITypeSymbol declared)
    {
        if (declared is not ITypeParameterSymbol typeParameter) return true;
        return typeParameter.HasNotNullConstraint
            || (typeParameter.HasReferenceTypeConstraint
                && typeParameter.ReferenceTypeConstraintNullableAnnotation == NullableAnnotation.NotAnnotated)
            || typeParameter.ConstraintTypes.Any(constraint =>
                constraint.NullableAnnotation == NullableAnnotation.NotAnnotated && CanBeNullableWhenWidened(constraint));
    }

    /// <summary>
    /// A reference to a variable by name that binds as a plain identifier even when the name is a keyword
    /// (for example a parameter declared as <c>@class</c>).
    /// </summary>
    private static IdentifierNameSyntax VariableReference(string name) =>
        SyntaxFactory.IdentifierName(SyntaxFactory.Identifier(
            SyntaxFactory.TriviaList(), SyntaxKind.IdentifierToken, "@" + name, name, SyntaxFactory.TriviaList()));

    // ============================================================================
    // extract_shared_expression_to_helper_preview
    // ----------------------------------------------------------------------------
    // Detects the expression at the example span, scans the enclosing type (or
    // project when allowCrossFile=true) for structurally-identical expressions, and
    // synthesizes a private static helper that every hit is rewritten to call.
    // See IExtractMethodService.PreviewExtractSharedExpressionToHelperAsync for the
    // full contract.
    // ============================================================================

    public async Task<RefactoringPreviewDto> PreviewExtractSharedExpressionToHelperAsync(
        string workspaceId,
        string exampleFilePath,
        int exampleStartLine, int exampleStartColumn,
        int exampleEndLine, int exampleEndColumn,
        string helperName,
        string helperAccessibility,
        bool allowCrossFile,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(helperName))
            throw new PublicArgumentException("Helper name must not be empty.", nameof(helperName));
        IdentifierValidation.ThrowIfInvalidPublicIdentifier(helperName, nameof(helperName), allowContextualKeywords: true);

        var accessibilityToken = ParseAccessibility(helperAccessibility);

        var solution = _workspace.GetCurrentSolution(workspaceId);
        var exampleDocument = SymbolResolver.FindDocument(solution, exampleFilePath)
            ?? throw new InvalidOperationException($"Document not found: {exampleFilePath}");

        var exampleRoot = await exampleDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false) as CompilationUnitSyntax
            ?? throw new InvalidOperationException("Source document must be a C# compilation unit.");
        var exampleModel = await exampleDocument.GetSemanticModelAsync(ct).ConfigureAwait(false)
            ?? throw new InvalidOperationException("Semantic model could not be created for the example document.");
        var exampleText = await exampleDocument.GetTextAsync(ct).ConfigureAwait(false);

        var exampleSpan = BuildSelectionSpan(
            exampleText, exampleStartLine, exampleStartColumn, exampleEndLine, exampleEndColumn,
            nameof(exampleStartLine), nameof(exampleStartColumn), nameof(exampleEndLine), nameof(exampleEndColumn));

        if (exampleSpan.IsEmpty)
            throw new PublicArgumentException(
                "Select a nonempty complete value expression.", nameof(exampleStartColumn));

        var exampleExpression = FindContainedExpression(
            exampleRoot, exampleModel, exampleSpan, nameof(exampleStartColumn));
        var exampleType = exampleExpression.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault()
            ?? throw new InvalidOperationException(
                "Example expression must be inside a type declaration.");
        var helperOwner = exampleModel.GetDeclaredSymbol(exampleType, ct)
            ?? throw InvalidOperationErrors.Internal("Could not resolve the shared helper's declaring type.");
        var qualifiedOwner = helperOwner.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        var ownerTypeSyntax = SyntaxFactory.ParseTypeName(qualifiedOwner);

        // Derive the helper signature from free variables (locals + parameters) referenced by
        // the example expression. Each free variable becomes an ordered parameter; the expression's
        // inferred type becomes the helper's return type. Order-stable: first appearance wins.
        var exampleFreeVars = CollectFreeVariables(exampleExpression, exampleModel);
        var exampleTypeInfo = exampleModel.GetTypeInfo(exampleExpression, ct);
        var returnType = exampleTypeInfo.ConvertedType ?? exampleTypeInfo.Type
            ?? throw new InvalidOperationException(
                "Could not infer the expression's return type. The example span must resolve to a typed expression.");
        if (returnType.SpecialType == SpecialType.System_Void)
            throw new InvalidOperationException(
                "Cannot extract a void expression to a helper. Select a typed sub-expression instead.");

        // Scan candidate documents for structurally and semantically equivalent expressions (phase 2).
        var exampleBindings = new SharedExpressionBindings(
            exampleExpression, new SharedExpressionBindings.BindingContext(exampleModel),
            exampleFreeVars.Select(variable => variable.Symbol), ct);
        var helperIdentifier = IdentifierValidation.CreateMemberIdentifierToken(helperName).ValueText;
        await ThrowIfHelperNameIsTakenAsync(
            solution, exampleModel.Compilation, helperOwner, helperIdentifier,
            isPrivate: accessibilityToken.IsKind(SyntaxKind.PrivateKeyword), ct).ConfigureAwait(false);
        var (hits, expressionTreeOccurrences) = await CollectMatchingExpressionHitsAsync(
            exampleDocument, exampleExpression, exampleType, exampleFreeVars, exampleBindings, helperOwner, ownerTypeSyntax,
            helperIdentifier, allowCrossFile, ct)
            .ConfigureAwait(false);

        if (hits.Count < 2 && expressionTreeOccurrences > 0)
            throw new PublicInvalidOperationException(
                $"{expressionTreeOccurrences} matching occurrence(s) are inside an expression tree, where a helper call would change the tree a " +
                $"provider receives, so they stay unchanged; {hits.Count} occurrence(s) outside expression trees remain and at least 2 are needed. " +
                "Select an example outside expression trees or narrow the extraction scope.");
        if (hits.Count == 0)
            throw new InvalidOperationException(
                "No structurally-identical expressions found — even the example span did not match. " +
                "Verify the span covers a complete expression.");
        if (hits.Count < 2)
            throw new InvalidOperationException(
                "Only one occurrence of the expression was found. Use `extract_method_preview` for a single-site extraction; " +
                "`extract_shared_expression_to_helper_preview` is intended for 2+ call sites.");

        var helperMethod = BuildHelperMethod(
            helperName, accessibilityToken, returnType,
            AdjustSharedHelperParameters(exampleFreeVars, hits), exampleExpression);
        var ownerExpression = SyntaxFactory.ParseExpression(qualifiedOwner);

        // Rewrite hits grouped by document and insert the helper (phase 3), emitting per-file change records.
        var (accumulator, fileChanges) = await RewriteHitsAndFormatDocumentsAsync(
            solution, hits, exampleDocument, exampleType,
            helperName, helperMethod, ownerExpression, ct)
            .ConfigureAwait(false);

        // Verify the projected solution before any token exists (see SharedExpressionProjectionVerifier).
        var refusal = await SharedExpressionProjectionVerifier.VerifyAsync(
            solution, accumulator,
            new ProjectedHelper(exampleDocument, exampleType, exampleExpression, CaptureSymbols),
            hits.Select(h => new ProjectedHit(h.Document, h.Expression, h.Index)).ToList(), ct)
            .ConfigureAwait(false);
        if (refusal is not null) throw new PublicInvalidOperationException(refusal);

        var description =
            $"Extract shared expression into helper '{helperName}' and rewrite {hits.Count} site(s) across {fileChanges.Count} file(s)";
        var token = _previewStore.Store(
            workspaceId, accumulator, _workspace.GetCurrentVersion(workspaceId), description);

        _logger.LogDebug("Extract shared expression preview: {Description}", description);

        return new RefactoringPreviewDto(token, description, fileChanges, null);
    }

    /// <summary>
    /// Refuses a helper name that existing code already uses: where the helper is declared, and for a helper that is not
    /// private also in derived types and files importing its type. Adding the helper could rebind those calls,
    /// including the helper body's own, which then calls itself.
    /// </summary>
    private static async Task ThrowIfHelperNameIsTakenAsync(
        Solution solution, Compilation compilation, INamedTypeSymbol owner, string helperName, bool isPrivate,
        CancellationToken ct)
    {
        if (TakenMemberName.IsVisibleInOwner(compilation, owner, helperName, includeExtensions: false, ct)
            || (!isPrivate
                && await TakenMemberName.IsBoundOutsideOwnerAsync(solution, owner, helperName, ct).ConfigureAwait(false)))
        {
            throw new PublicInvalidOperationException(
                $"'{helperName}' already names a member visible to code that would see a helper in '{owner.Name}', so a " +
                "helper of that name could change the binding of existing code. Choose a different helper name.");
        }
    }

    private static IEnumerable<ISymbol> CaptureSymbols(ExpressionSyntax expression, SemanticModel model) =>
        CollectFreeVariables(expression, model).Select(variable => variable.Symbol);

    /// <summary>
    /// Phase 2 of <see cref="PreviewExtractSharedExpressionToHelperAsync"/>: scan documents in the
    /// effective scope (the example document when <paramref name="allowCrossFile"/> is false; the
    /// whole project otherwise) for expressions structurally equivalent to <paramref name="exampleExpression"/>.
    /// Applies the containing-type guard (same-type unless cross-file) and the semantic-type guard
    /// (every free variable must carry the same <see cref="ITypeSymbol"/> as the example's).
    /// Refuses extraction when a candidate's binding cannot be proven equivalent to the example, or when
    /// its use site needs a variable or a compile-time constant, or it writes a variable the helper would receive by
    /// value (<see cref="SharedExpressionUseSite"/>).
    /// Occurrences inside expression trees are skipped and counted, never rewritten.
    /// </summary>
    private static async Task<(List<ExpressionHit> Hits, int ExpressionTreeOccurrences)> CollectMatchingExpressionHitsAsync(
        Document exampleDocument,
        ExpressionSyntax exampleExpression,
        TypeDeclarationSyntax exampleType,
        IReadOnlyList<FreeVariable> exampleFreeVars,
        SharedExpressionBindings exampleBindings,
        INamedTypeSymbol helperOwner,
        TypeSyntax ownerTypeSyntax,
        string helperIdentifier,
        bool allowCrossFile,
        CancellationToken ct)
    {
        var scope = allowCrossFile
            ? exampleDocument.Project.Documents
            : new[] { exampleDocument };
        // Refuse the example's own use site first. Candidates are scanned in document order and are compared with
        // the example's bindings, which an example in a write, address-of or constant-only position can fail before
        // the scan reaches it, hiding the use-site reason.
        ThrowIfUseSiteRefused(
            SharedExpressionUseSite.Classify(exampleExpression, exampleBindings.Context.Model, ct), exampleDocument, exampleExpression);

        var hits = new List<ExpressionHit>();
        var expressionTreeOccurrences = 0;
        foreach (var doc in scope)
        {
            ct.ThrowIfCancellationRequested();
            var docRoot = await doc.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            if (docRoot is null) continue;
            var docModel = await doc.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (docModel is null) continue;
            var bindingContext = doc.Id == exampleDocument.Id
                ? exampleBindings.Context
                : new SharedExpressionBindings.BindingContext(docModel);

            foreach (var candidate in docRoot.DescendantNodes().OfType<ExpressionSyntax>())
            {
                if (!SyntaxFactory.AreEquivalent(exampleExpression, candidate, topLevel: false))
                    continue;
                if (!IsValueExpression(candidate, docModel)) continue;

                // Apply containing-type guard when allowCrossFile=false. Different containing
                // types would force the helper to sit across a type boundary that the plan's
                // guard explicitly forbids.
                var candidateType = candidate.AncestorsAndSelf().OfType<TypeDeclarationSyntax>().FirstOrDefault();
                if (candidateType is null) continue;
                if (!allowCrossFile && candidateType != exampleType) continue;

                // Use-site guard, for the example and every candidate. An occurrence inside an expression tree
                // stays unchanged (a helper call would change the tree a provider receives). A helper call is a
                // value, so an occurrence that needs a variable (assignment target, ref/out/in argument, mutated
                // struct receiver) cannot be replaced by it and refuses the extraction, as does one that writes a
                // variable the helper would receive by value.
                var useSite = SharedExpressionUseSite.Classify(candidate, docModel, ct);
                if (useSite == SharedExpressionUseSiteKind.ExpressionTree)
                {
                    expressionTreeOccurrences++;
                    continue;
                }

                ThrowIfUseSiteRefused(useSite, doc, candidate);

                // Semantic-type guard: every free variable must have the same ITypeSymbol as the
                // example. Matches by position (structural equivalence aligns them 1:1).
                var candidateFreeVars = CollectFreeVariables(candidate, docModel);
                if (candidateFreeVars.Count != exampleFreeVars.Count)
                    throw InvalidOperationErrors.Internal(
                        $"Structurally-identical match in '{doc.FilePath ?? doc.Name}' has {candidateFreeVars.Count} free variables; " +
                        $"the example has {exampleFreeVars.Count}. Cannot extract — the capture sets differ.");
                for (var i = 0; i < candidateFreeVars.Count; i++)
                {
                    var a = exampleFreeVars[i].Type;
                    var b = candidateFreeVars[i].Type;
                    if (!SymbolEqualityComparer.Default.Equals(a, b))
                        throw InvalidOperationErrors.Internal(
                            $"Free-variable semantic-type mismatch at match in '{doc.FilePath ?? doc.Name}': " +
                            $"example variable '{exampleFreeVars[i].Name}' is '{a?.ToDisplayString() ?? "<null>"}' but " +
                            $"candidate variable '{candidateFreeVars[i].Name}' is '{b?.ToDisplayString() ?? "<null>"}'. " +
                            "Cannot synthesize a shared helper with different parameter types.");
                }

                // A local name can hide a member even in the helper's own
                // declaration. Other declarations also need the exact owner.
                var needsQualifiedOwner = candidateType != exampleType ||
                    docModel.LookupSymbols(candidate.SpanStart, name: helperIdentifier).Any(symbol =>
                        symbol.Kind is SymbolKind.Local or SymbolKind.Parameter or SymbolKind.RangeVariable or SymbolKind.TypeParameter ||
                        symbol is IMethodSymbol { MethodKind: MethodKind.LocalFunction });
                if (needsQualifiedOwner)
                {
                    // In particular, an open generic owner can only be named where its
                    // actual type parameters are in scope, including its containing types.
                    var boundOwner = docModel.GetSpeculativeSymbolInfo(
                        candidate.SpanStart, ownerTypeSyntax, SpeculativeBindingOption.BindAsTypeOrNamespace).Symbol;
                    if (!SymbolEqualityComparer.Default.Equals(boundOwner, helperOwner))
                    {
                        throw new PublicInvalidOperationException(
                            "The shared helper's declaring type cannot be referenced at every matching expression. " +
                            "Select a different example or narrow the extraction scope.");
                    }
                }

                var isExample = doc.Id == exampleDocument.Id && candidate.Span == exampleExpression.Span;
                if (!isExample && !exampleBindings.Matches(new SharedExpressionBindings(
                        candidate, bindingContext, candidateFreeVars.Select(variable => variable.Symbol), ct), ct))
                {
                    throw new PublicInvalidOperationException(
                        "The matching expressions do not have provably equivalent bindings. " +
                        "Select a different example or narrow the extraction scope.");
                }

                hits.Add(new ExpressionHit(
                    doc, candidate, candidateFreeVars, needsQualifiedOwner, hits.Count,
                    CollectEntryFlows(candidate, candidateFreeVars, docModel)));
            }
        }
        return (hits, expressionTreeOccurrences);
    }

    /// <summary>
    /// Refuses an occurrence whose use site a value-returning helper call cannot satisfy: a position that needs a
    /// variable (assignment target, ref/out/in argument, mutated struct receiver) or a compile-time constant.
    /// </summary>
    private static void ThrowIfUseSiteRefused(SharedExpressionUseSiteKind useSite, Document document, ExpressionSyntax occurrence)
    {
        var location = $"{document.Name}:{occurrence.GetLocation().GetLineSpan().StartLinePosition.Line + 1}";
        switch (useSite)
        {
            case SharedExpressionUseSiteKind.ConstantRequired:
                throw new PublicInvalidOperationException(
                    $"The expression at {location} sits in a position that requires a compile-time constant, " +
                    "which a helper call is not. Select a different example or narrow the extraction scope.");
            case SharedExpressionUseSiteKind.StorageRequired:
                throw new PublicInvalidOperationException(
                    $"The expression at {location} is used where a writable variable or by-reference storage is required, " +
                    "which a value-returning helper cannot provide. Select a different example or narrow the extraction scope.");
            case SharedExpressionUseSiteKind.WritesCapturedVariable:
                throw new PublicInvalidOperationException(
                    $"The expression at {location} writes, or may write (including through a non-readonly call, a reference, " +
                    "a pointer or a closure), a local or parameter that the helper would receive by value. Select a " +
                    "different example or narrow the extraction scope.");
        }
    }

    /// <summary>
    /// Phase 3 of <see cref="PreviewExtractSharedExpressionToHelperAsync"/>: rewrite each hit to a
    /// helper invocation, insert the helper declaration into the example's type, and route the resulting root through
    /// <see cref="Formatter.FormatAsync(Document, SyntaxAnnotation, Microsoft.CodeAnalysis.Options.OptionSet?, CancellationToken)"/>
    /// so editorconfig-driven indentation/spacing is applied. Returns the mutated solution and the
    /// per-file <see cref="FileChangeDto"/> list the caller will hand back to the preview store.
    /// The example document is always processed, even with no rewritten hit of its own (its example
    /// occurrence can be left unchanged, for instance inside an expression tree), so the helper
    /// declaration is inserted by this one pipeline.
    /// </summary>
    private static async Task<(Solution Accumulator, List<FileChangeDto> FileChanges)>
        RewriteHitsAndFormatDocumentsAsync(
            Solution solution,
            IReadOnlyList<ExpressionHit> hits,
            Document exampleDocument,
            TypeDeclarationSyntax exampleType,
            string helperName,
            MethodDeclarationSyntax helperMethod,
            ExpressionSyntax ownerExpression,
            CancellationToken ct)
    {
        var accumulator = solution;
        var fileChanges = new List<FileChangeDto>();

        var documents = hits.GroupBy(h => h.Document.Id).ToDictionary(group => group.Key, group => group.ToList());
        var documentOrder = documents.Keys.ToList();
        if (!documents.ContainsKey(exampleDocument.Id))
        {
            documents[exampleDocument.Id] = [];
            documentOrder.Add(exampleDocument.Id);
        }

        foreach (var documentId in documentOrder)
        {
            ct.ThrowIfCancellationRequested();
            var group = documents[documentId];
            var doc = group.Count > 0 ? group[0].Document : exampleDocument;
            var docRoot = await doc.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal($"Could not read syntax root for '{doc.FilePath ?? doc.Name}'.");
            var oldText = docRoot.ToFullString();

            var rewrites = group.ToDictionary(
                h => (SyntaxNode)h.Expression,
                h => BuildInvocation(
                    helperName,
                    h.FreeVariables,
                    h.NeedsQualifiedOwner ? ownerExpression : null,
                    h.Expression,
                    h.Index));

            // Rewrite the exact declaration together with its descendants. An earlier
            // replacement can shift its span, and another declaration can share its name.
            var editedNodes = doc.Id == exampleDocument.Id ? rewrites.Keys.Append(exampleType) : rewrites.Keys;
            var newDocRoot = docRoot.ReplaceNodes(
                editedNodes,
                (original, rewritten) => rewritten is TypeDeclarationSyntax editedType
                    ? editedType.AddMembers(helperMethod)
                    : rewrites[original].WithTriviaFrom(original).WithAdditionalAnnotations(Formatter.Annotation));

            // Route the rewritten root through `Formatter.FormatAsync` so the synthesized helper
            // and the Formatter.Annotation-tagged invocation sites pick up editorconfig-driven
            // indentation and spacing. Without this, the raw SyntaxFactory output emits
            // `privatestaticstringHelper(stringarg)` (no whitespace between modifiers/tokens)
            // and the synthesized helper fails CS1520 at apply time.
            var documentWithEdit = doc.WithSyntaxRoot(newDocRoot);
            var formattedDocument = await Formatter.FormatAsync(
                documentWithEdit,
                Formatter.Annotation,
                options: null,
                cancellationToken: ct).ConfigureAwait(false);
            var formattedRoot = await formattedDocument.GetSyntaxRootAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal(
                    $"Formatter produced no syntax root for '{doc.FilePath ?? doc.Name}'.");

            var newText = formattedRoot.ToFullString();
            accumulator = accumulator.WithDocumentSyntaxRoot(doc.Id, formattedRoot);

            var docPath = doc.FilePath ?? doc.Name;
            fileChanges.Add(new FileChangeDto(
                FilePath: docPath,
                UnifiedDiff: DiffGenerator.GenerateUnifiedDiff(oldText, newText, docPath)));
        }

        return (accumulator, fileChanges);
    }

    private static SyntaxToken ParseAccessibility(string helperAccessibility)
    {
        if (string.IsNullOrWhiteSpace(helperAccessibility))
            return SyntaxFactory.Token(SyntaxKind.PrivateKeyword);

        return helperAccessibility.Trim().ToLowerInvariant() switch
        {
            "private" => SyntaxFactory.Token(SyntaxKind.PrivateKeyword),
            "internal" => SyntaxFactory.Token(SyntaxKind.InternalKeyword),
            "public" => SyntaxFactory.Token(SyntaxKind.PublicKeyword),
            _ => throw new PublicArgumentException(
                "Use private, internal, or public for helperAccessibility.",
                nameof(helperAccessibility))
        };
    }

    private static bool IsValueExpression(ExpressionSyntax expression, SemanticModel model)
    {
        // Names inherit TypeSyntax even in value positions. Use context and binding, not the CLR node type.
        return !SyntaxFacts.IsInNamespaceOrTypeContext(expression)
            && model.GetSymbolInfo(expression).Symbol is not ITypeSymbol and not INamespaceSymbol;
    }

    private static ExpressionSyntax FindContainedExpression(
        CompilationUnitSyntax root, SemanticModel model,
        Microsoft.CodeAnalysis.Text.TextSpan selectionSpan, string selectionParameter)
    {
        // Prefer the largest value expression fully contained by the selection.
        ExpressionSyntax? best = null;
        foreach (var expression in root.DescendantNodes().OfType<ExpressionSyntax>())
        {
            if (!selectionSpan.Contains(expression.Span) || !IsValueExpression(expression, model)) continue;
            if (best is null || expression.Span.Length > best.Span.Length) best = expression;
        }

        if (best is not null) return best;

        var startNode = root.FindNode(selectionSpan, getInnermostNodeForTie: true);
        var innermost = startNode.AncestorsAndSelf().OfType<ExpressionSyntax>().FirstOrDefault();
        if (innermost is null || !IsValueExpression(innermost, model))
            throw new PublicArgumentException(
                "Select a complete value expression rather than a type or namespace name.", selectionParameter);

        return innermost;
    }

    private static List<FreeVariable> CollectFreeVariables(ExpressionSyntax expression, SemanticModel model)
    {
        // A "free variable" is a local/parameter symbol that is REFERENCED by the expression but
        // is DECLARED OUTSIDE the expression's own lexical boundary. Order-preserving by the
        // syntactic position of the first reference — matches how invocation arguments will be
        // emitted at each rewrite site.
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var list = new List<FreeVariable>();
        foreach (var identifier in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
        {
            var symbol = model.GetSymbolInfo(identifier).Symbol;
            if (symbol is not ILocalSymbol and not IParameterSymbol) continue;

            // `this` parameter is implicit; not a free variable the caller should supply.
            if (symbol is IParameterSymbol p && p.IsThis) continue;

            var name = symbol.Name;
            if (!seen.Add(name)) continue;

            var type = symbol switch
            {
                ILocalSymbol local => local.Type,
                IParameterSymbol parameter => parameter.Type,
                _ => null
            };
            if (type is null) continue;
            list.Add(new FreeVariable(name, type, symbol));
        }
        return list;
    }

    /// <summary>
    /// Per free variable of one hit: the flow state at its first evaluated reference in that hit's model.
    /// </summary>
    private static IReadOnlyList<NullableFlowState> CollectEntryFlows(
        ExpressionSyntax expression, IReadOnlyList<FreeVariable> freeVariables, SemanticModel model)
    {
        return freeVariables
            .Select(variable => FirstEvaluatedReferenceFlowState(expression, variable.Symbol, model))
            .ToList();
    }

    /// <summary>
    /// A <c>nameof</c> operand is never evaluated and reads NotNull whatever the flow, so it is skipped.
    /// A variable with no evaluated reference has no entry state (<see cref="NullableFlowState.None"/>).
    /// </summary>
    private static NullableFlowState FirstEvaluatedReferenceFlowState(
        ExpressionSyntax expression, ISymbol symbol, SemanticModel model)
    {
        var reference = expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>()
            .FirstOrDefault(identifier =>
                SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(identifier).Symbol, symbol)
                && !identifier.Ancestors().OfType<InvocationExpressionSyntax>()
                    .Any(invocation => model.GetOperation(invocation) is INameOfOperation));
        return reference is null ? NullableFlowState.None : model.GetTypeInfo(reference).Nullability.FlowState;
    }

    /// <summary>
    /// Helper parameter types: the example's declared type adjusted by the flow of every hit, never the first hit
    /// alone. Any None (oblivious) keeps the declared type; otherwise any MaybeNull entry widens, and
    /// only all-NotNull entries narrow.
    /// </summary>
    private static List<FreeVariable> AdjustSharedHelperParameters(
        IReadOnlyList<FreeVariable> exampleFreeVars, IReadOnlyList<ExpressionHit> hits)
    {
        var adjusted = new List<FreeVariable>(exampleFreeVars.Count);
        for (var position = 0; position < exampleFreeVars.Count; position++)
        {
            var variable = exampleFreeVars[position];
            var flows = hits.Select(hit => hit.EntryFlows[position]).ToList();
            adjusted.Add(variable with { Type = ApplyAggregatedEntryFlow(variable.Type, flows) });
        }
        return adjusted;
    }

    private static ITypeSymbol ApplyAggregatedEntryFlow(ITypeSymbol declared, IReadOnlyList<NullableFlowState> flows)
    {
        if (flows.Any(flow => flow == NullableFlowState.None))
            return declared;

        var aggregate = flows.Any(flow => flow == NullableFlowState.MaybeNull)
            ? NullableFlowState.MaybeNull
            : NullableFlowState.NotNull;
        return ApplyEntryFlowState(declared, aggregate);
    }

    private static MethodDeclarationSyntax BuildHelperMethod(
        string helperName,
        SyntaxToken accessibility,
        ITypeSymbol returnType,
        IReadOnlyList<FreeVariable> freeVariables,
        ExpressionSyntax expression)
    {
        var returnTypeSyntax = SyntaxFactory.ParseTypeName(
            returnType.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat));
        var parameterList = SyntaxFactory.ParameterList(
            SyntaxFactory.SeparatedList(
                freeVariables.Select(v =>
                    SyntaxFactory.Parameter(SyntaxFactory.Identifier(v.Name))
                        .WithType(SyntaxFactory.ParseTypeName(
                            v.Type.ToDisplayString(SymbolDisplayFormat.MinimallyQualifiedFormat))))));
        // Strip trivia from the expression clone: the helper's body sits on its own line and
        // should not inherit leading/trailing comments or whitespace from its first appearance.
        var bodyExpression = expression.WithoutTrivia();
        var body = SyntaxFactory.Block(
            SyntaxFactory.List<StatementSyntax>(new[]
            {
                (StatementSyntax)SyntaxFactory.ReturnStatement(bodyExpression)
                    .WithAdditionalAnnotations(Formatter.Annotation)
            }));

        return SyntaxFactory.MethodDeclaration(returnTypeSyntax, IdentifierValidation.CreateMemberIdentifierToken(helperName))
            .WithModifiers(SyntaxFactory.TokenList(
                accessibility,
                SyntaxFactory.Token(SyntaxKind.StaticKeyword)))
            .WithParameterList(parameterList)
            .WithBody(body)
            .WithLeadingTrivia(SyntaxFactory.ElasticCarriageReturnLineFeed)
            .WithAdditionalAnnotations(Formatter.Annotation, SharedExpressionProjectionVerifier.HelperAnnotation);
    }

    private static ExpressionSyntax BuildInvocation(
        string helperName,
        IReadOnlyList<FreeVariable> freeVariables,
        ExpressionSyntax? owner,
        ExpressionSyntax occurrence,
        int hitIndex)
    {
        var argumentList = SyntaxFactory.ArgumentList(
            SyntaxFactory.SeparatedList(
                freeVariables.Select(v => SyntaxFactory.Argument(SyntaxFactory.IdentifierName(v.Name)))));

        var name = SyntaxFactory.IdentifierName(IdentifierValidation.CreateMemberIdentifierToken(helperName));
        ExpressionSyntax target = owner is null
            ? name
            : SyntaxFactory.MemberAccessExpression(SyntaxKind.SimpleMemberAccessExpression, owner, name);

        // Formatter.Annotation lets `Formatter.FormatAsync` re-flow spacing around commas,
        // parentheses, and (when fully-qualified) dotted member-access chains per editorconfig.
        // The hit annotation lets SharedExpressionProjectionVerifier find the call again after formatting.
        var invocation = SyntaxFactory.InvocationExpression(target, argumentList)
            .WithAdditionalAnnotations(Formatter.Annotation, SharedExpressionProjectionVerifier.CreateHitAnnotation(hitIndex));

        // In an interpolation, the first colon of global:: can be parsed as
        // a format separator when the generated source is read back.
        return owner is not null && occurrence.Ancestors().Any(ancestor => ancestor is InterpolationSyntax)
            ? SyntaxFactory.ParenthesizedExpression(invocation)
            : invocation;
    }

    private sealed record FreeVariable(string Name, ITypeSymbol Type, ISymbol Symbol);

    private sealed record ExpressionHit(
        Document Document,
        ExpressionSyntax Expression,
        IReadOnlyList<FreeVariable> FreeVariables,
        bool NeedsQualifiedOwner,
        int Index,
        IReadOnlyList<NullableFlowState> EntryFlows);
}
