using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Keeps <c>extract_method</c> results faithful to the original: chooses the selected statements that can move, and
/// finds the extractions that must be refused. Every <c>Find</c> check returns the client-facing refusal reason, or
/// <see langword="null"/> when the selection passes it.
/// </summary>
internal static class ExtractMethodSafety
{
    /// <summary>
    /// A using declaration disposes at the end of its block. Moving it while statements stay behind it in that block
    /// would dispose when the new method returns, before those statements run.
    /// </summary>
    public static string? FindUsingDeclarationRefusal(IReadOnlyList<StatementSyntax> selection, BlockSyntax parentBlock)
    {
        var usingDeclaration = selection.OfType<LocalDeclarationStatementSyntax>()
            .FirstOrDefault(declaration => declaration.UsingKeyword.IsKind(SyntaxKind.UsingKeyword));
        if (usingDeclaration is null) return null;

        var remaining = parentBlock.Statements.Skip(parentBlock.Statements.IndexOf(selection[^1]) + 1);
        if (remaining.All(statement => statement is LocalFunctionStatementSyntax)) return null;

        return $"Cannot extract: the using declaration of '{usingDeclaration.Declaration.Variables[0].Identifier.ValueText}' " +
            "would be disposed when the extracted method returns, before the statements that follow the selection. " +
            "Extend the selection to the end of the block, or convert the declaration to a using statement.";
    }

    /// <summary>
    /// The selected statements that move. A constant or local function that code outside the moved statements uses, and
    /// no moved statement uses, stays in the caller.
    /// </summary>
    public static List<StatementSyntax> SelectMovedStatements(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> selection,
        CancellationToken ct)
    {
        var moved = selection.ToList();
        bool keptAny;
        do
        {
            // Keeping one declaration can make another one used only by kept code, so repeat until stable.
            keptAny = false;
            foreach (var candidate in moved.ToArray())
            {
                var declared = DeclaredByKeepable(model, candidate, ct);
                if (declared.Length == 0
                    || ReferencedSymbols(model, moved.Where(statement => statement != candidate), ct).Any(declared.Contains)
                    || !ReferencedOutside(model, member, moved, ct).Any(declared.Contains))
                {
                    continue;
                }

                moved.Remove(candidate);
                keptAny = true;
            }
        }
        while (keptAny);

        return moved;
    }

    // Only declarations that can follow the call unchanged: a constant has no runtime effect, a local function is hoisted.
    private static ISymbol[] DeclaredByKeepable(SemanticModel model, StatementSyntax statement, CancellationToken ct) => statement switch
    {
        LocalDeclarationStatementSyntax { IsConst: true } constant => constant.Declaration.Variables
            .Select(variable => model.GetDeclaredSymbol(variable, ct)).OfType<ISymbol>().ToArray(),
        LocalFunctionStatementSyntax function when model.GetDeclaredSymbol(function, ct) is { } symbol => [symbol],
        _ => [],
    };

    /// <summary>
    /// A local or local function that the moved statements declare and other code uses has no declaration left in the
    /// caller, unless the call returns it.
    /// </summary>
    public static string? FindEscapingDeclarationRefusal(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        IReadOnlySet<ISymbol> carried,
        CancellationToken ct)
    {
        var escaping = ReferencedOutside(model, member, moved, ct).FirstOrDefault(symbol =>
            symbol is ILocalSymbol or IMethodSymbol { MethodKind: MethodKind.LocalFunction }
            && !carried.Contains(symbol)
            && symbol.DeclaringSyntaxReferences.Any(declaration =>
                moved.Any(statement => statement.SyntaxTree == declaration.SyntaxTree && statement.Span.Contains(declaration.Span))));
        return escaping is null
            ? null
            : $"Cannot extract: the selection declares '{escaping.Name}', which code outside the moved statements uses, so " +
                "the declaration cannot move into the new method. Leave the declaration out of the selection, or include every use.";
    }

    /// <summary>
    /// Whether a by-value copy of <paramref name="variable"/> can behave differently from the variable itself. A closure
    /// shares its storage: one created by the moved statements keeps the copy, and one that can run while they execute
    /// reads or writes the original instead of it. So does a reference or pointer to it that outlives the expression
    /// taking it (<see cref="AliasesStorage"/>). Without any of these, data flow returns the writes it reports; one it
    /// does not report (through a type-parameter value or a struct member path) mutates the copy in place.
    /// </summary>
    public static bool CopyCanDiverge(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        ISymbol variable,
        CancellationToken ct)
    {
        var declaration = variable.DeclaringSyntaxReferences[0].GetSyntax(ct);
        var uses = UsesOf(model, member, moved, variable, declaration, ct);
        var ancestors = moved[0].Ancestors().TakeWhile(node => node != member).ToList();
        var hasGoto = member.DescendantNodes().OfType<GotoStatementSyntax>().Any();
        var sharingLoops = ancestors.Where(node => SharesAcrossIterations(node, declaration)).ToList();

        // A closure or alias created at or past this position does not exist yet while the selection runs. A goto, or a
        // selection that is itself inside a closure, can run the selection after any position in the member.
        var horizon = hasGoto || ancestors.Any(node => IsFunction(node) && !node.Span.Contains(declaration.Span))
            ? member.Span.End
            : sharingLoops.Select(loop => loop.Span.End).Append(moved[^1].Span.End).Max();
        if (uses.Any(use => use.Name.SpanStart < horizon && AliasesStorage(use.Name, model, ct))) return true;

        if (uses.Any(use => use.Function is { } function && moved.Any(statement => statement.Span.Contains(function.Span))))
        {
            // A write ahead of the selection finished before the copy was taken, unless control can come back to it.
            var canRunAgain = hasGoto || sharingLoops.Count > 0
                || ancestors.Any(node => node is LocalFunctionStatementSyntax);
            return uses.Any(use => use.Writes && (use.Function is not null || use.InMoved))
                || uses.Any(use => use.Writes && (canRunAgain || use.Name.Span.End > moved[0].SpanStart));
        }

        var running = uses
            .Where(use => use.Function is { } function
                && CanRunDuringSelection(model, member, moved, function, horizon, [], ct))
            .ToHashSet();
        if (running.Count > 0 && uses.Any(use => use.Writes && (use.InMoved || running.Contains(use)))) return true;

        // Data flow returns the writes it reports. It reports no call through a type-parameter receiver, nor writes
        // such as a property set through one or a struct event subscription: those change only a by-value copy.
        var reported = moved.Any(statement => model.AnalyzeDataFlow(statement) is { Succeeded: true } flow
            && flow.WrittenInside.Contains(variable, SymbolEqualityComparer.Default));
        var unreported = uses
            .Where(use => use.InMoved && use.Writes && (use.TypeParameterCall is not null || !reported))
            .ToList();
        if (unreported.Count == 0) return false;

        // The mutation matters only where the variable is observed again; Dispose observes a using variable.
        return hasGoto || sharingLoops.Count > 0
            || uses.Any(use => !use.InMoved && (use.Function is not null || use.Name.SpanStart >= moved[^1].Span.End))
            || (variable is ILocalSymbol { IsUsing: true }
                && unreported.Any(use =>
                    use.TypeParameterCall is not (nameof(ToString) or nameof(Equals) or nameof(GetHashCode))));
    }

    /// <summary>
    /// Whether <paramref name="variable"/> can change, or be changed, other than by the code that names it: it is itself
    /// a reference, a reference or pointer to its storage is kept somewhere in <paramref name="member"/>, a
    /// <c>ref</c> extension-block member is called on it, or a closure writes it. A primary constructor parameter is
    /// shared by the whole type, so any write to it counts.
    /// </summary>
    internal static bool SharesStorage(
        SemanticModel model, MemberDeclarationSyntax member, ISymbol variable, CancellationToken ct)
    {
        if (variable is ILocalSymbol { RefKind: not RefKind.None } or IParameterSymbol { RefKind: not RefKind.None })
            return true;

        // `value` and an accessor's indexer parameters have no declaration syntax: the member declares them.
        var declaration = variable.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) ?? member;
        if (declaration is ParameterSyntax { Parent.Parent: TypeDeclarationSyntax })
        {
            return variable.ContainingType.DeclaringSyntaxReferences
                .Select(reference => (TypeDeclarationSyntax)reference.GetSyntax(ct))
                .Any(part =>
                {
                    var partModel = model.Compilation.GetSemanticModel(part.SyntaxTree);
                    return UsesOf(partModel, part, [], variable, declaration, ct).Any(use => use.Writes
                        || AliasesStorage(use.Name, partModel, ct) || IsRefExtensionReceiver(use.Name, partModel, ct));
                });
        }

        return UsesOf(model, member, [], variable, declaration, ct).Any(use => (use.Function is not null && use.Writes)
            || AliasesStorage(use.Name, model, ct) || IsRefExtensionReceiver(use.Name, model, ct));
    }

    /// <summary>
    /// Whether no use of <paramref name="variable"/> in <paramref name="member"/> can write it, apart from its
    /// declaration. Writes through an alias are <see cref="SharesStorage"/>'s concern.
    /// </summary>
    internal static bool IsNeverWritten(
        SemanticModel model, MemberDeclarationSyntax member, ISymbol variable, CancellationToken ct)
    {
        var declaration = variable.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) ?? member;
        return UsesOf(model, member, [], variable, declaration, ct).All(use => !use.Writes);
    }

    // A C# 14 `extension(ref T)` member writes its receiver with no keyword, and `Mutation` sees an ordinary call.
    private static bool IsRefExtensionReceiver(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        while (true)
        {
            expression = SharedExpressionUseSite.OutermostSameVariable(expression);
            if (expression.Parent is not MemberAccessExpressionSyntax access || access.Expression != expression)
                return false;
            var member = model.GetSymbolInfo(access, ct).Symbol;
            if (member?.ContainingType?.ExtensionParameter?.RefKind == RefKind.Ref) return true;
            if (member is not IFieldSymbol) return false;
            expression = access;
        }
    }

    /// <summary>
    /// Whether this use hands out a reference or pointer to the variable's storage that can outlive the expression,
    /// following the parts stored inside the variable: fields, inline-array elements and fixed buffers, whether or not
    /// the type is readonly (the variable can still be replaced as a whole). A fixed buffer used other than by element
    /// decays to a pointer into the variable, which counts unless it is only read through
    /// (<see cref="IsReadOnlyPointer"/>).
    /// </summary>
    private static bool AliasesStorage(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        while (true)
        {
            expression = SharedExpressionUseSite.OutermostSameVariable(expression);
            if (TakesReference(expression, model, ct)) return true;
            var type = model.GetTypeInfo(expression, ct).Type;
            if (type is null || type.IsReferenceType) return false;

            switch (expression.Parent)
            {
                case MemberAccessExpressionSyntax access when access.Expression == expression:
                    var member = model.GetSymbolInfo(access, ct).Symbol;
                    // Such a member may return a reference into the value it is called on.
                    if (IsUnscopedRef(member)) return true;
                    if (member is not IFieldSymbol field) return false;
                    // Behind `->` the buffer lives in the pointee, not in the variable.
                    if (field.IsFixedSizeBuffer && access.IsKind(SyntaxKind.SimpleMemberAccessExpression)
                        && SharedExpressionUseSite.OutermostSameVariable(access).Parent is not ElementAccessExpressionSyntax
                        && !IsReadOnlyPointer(access, model, [], ct))
                    {
                        return true;
                    }

                    expression = access;
                    break;
                case ElementAccessExpressionSyntax element when element.Expression == expression
                    && (IsInlineArray(type)
                        || model.GetSymbolInfo(element.Expression, ct).Symbol is IFieldSymbol { IsFixedSizeBuffer: true }):
                    expression = element;
                    break;
                default:
                    return false;
            }
        }
    }

    /// <summary>
    /// Whether the pointer <paramref name="pointer"/> yields is only read through: nothing writes what it points to or
    /// keeps the pointer. A use not listed here counts as doing either.
    /// </summary>
    private static bool IsReadOnlyPointer(
        ExpressionSyntax pointer, SemanticModel model, HashSet<IParameterSymbol> visited, CancellationToken ct)
    {
        var use = SharedExpressionUseSite.OutermostSameVariable(pointer);
        bool CopiesWhatItReads(ExpressionSyntax read) =>
            !SharedExpressionUseSite.RequiresStorage(read, model, ct)
            && SharedExpressionUseSite.IsValueOrCopied(read, model, ct);

        switch (use.Parent)
        {
            case PrefixUnaryExpressionSyntax dereference when dereference.IsKind(SyntaxKind.PointerIndirectionExpression):
                return CopiesWhatItReads(dereference);
            case ElementAccessExpressionSyntax element when element.Expression == use:
                return CopiesWhatItReads(element);
            // Arithmetic yields another pointer; a comparison or difference does not.
            case BinaryExpressionSyntax binary:
                return model.GetTypeInfo(binary, ct).Type is not IPointerTypeSymbol
                    || IsReadOnlyPointer(binary, model, visited, ct);
            case ArgumentSyntax argument
                when model.GetOperation(argument, ct) is IArgumentOperation { Parameter: { RefKind: RefKind.None } parameter } passed:
                return passed.Parent switch
                {
                    // `new string(char*)` copies the characters.
                    IObjectCreationOperation creation => creation.Type?.SpecialType == SpecialType.System_String,
                    IInvocationOperation => CalleeOnlyReads(parameter.OriginalDefinition, model, visited, ct),
                    _ => false,
                };
            default:
                return false;
        }
    }

    // Only a body this compilation holds, that no override can replace, proves what a callee does with its pointer.
    private static bool CalleeOnlyReads(
        IParameterSymbol parameter, SemanticModel model, HashSet<IParameterSymbol> visited, CancellationToken ct)
    {
        // A delegate's `Invoke` is excluded by kind: its declaration has no body to judge.
        if (parameter.ContainingSymbol is not IMethodSymbol
            {
                MethodKind: MethodKind.Ordinary or MethodKind.LocalFunction,
                IsVirtual: false, IsOverride: false, IsAbstract: false, IsExtern: false,
            } method
            || parameter.Ordinal >= (method.PartialImplementationPart ?? method).Parameters.Length)
        {
            return false;
        }

        var implementation = (method.PartialImplementationPart ?? method).Parameters[parameter.Ordinal];
        if (implementation.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(ct) is not { Parent.Parent: { } declaration }
            || !model.Compilation.ContainsSyntaxTree(declaration.SyntaxTree))
        {
            return false;
        }

        // A parameter already under inspection adds nothing: any other use of it is judged by that inspection.
        if (!visited.Add(implementation)) return true;

        var calleeModel = model.Compilation.GetSemanticModel(declaration.SyntaxTree);
        return declaration.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(name => name.Identifier.ValueText == implementation.Name
                && SymbolEqualityComparer.Default.Equals(calleeModel.GetSymbolInfo(name, ct).Symbol, implementation))
            // A closure that captures the parameter keeps it.
            .All(name => !name.Ancestors().TakeWhile(node => node != declaration).Any(IsFunction)
                && IsReadOnlyPointer(name, calleeModel, visited, ct));
    }

    // Whether the syntax around `expression` keeps a reference to what it denotes.
    private static bool TakesReference(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        // An inline array turns into a span over itself by conversion, by slicing, or for a `foreach (ref …)`.
        if (model.GetTypeInfo(expression, ct) is { Type: { } type } info && IsInlineArray(type)
            && (info.ConvertedType?.IsRefLikeType == true
                || expression.Parent is ForEachStatementSyntax { Type: RefTypeSyntax }
                || (expression.Parent is ElementAccessExpressionSyntax slice
                    && model.GetTypeInfo(slice, ct).Type?.IsRefLikeType == true)))
        {
            return true;
        }

        // A user-defined conversion can take its operand by `in`.
        if (model.GetConversion(expression, ct) is { IsUserDefined: true, MethodSymbol: { Parameters: [var operand] } conversion }
            && Retains(conversion, operand))
        {
            return true;
        }

        return expression.Parent switch
        {
            RefExpressionSyntax or MakeRefExpressionSyntax => true,
            PrefixUnaryExpressionSyntax prefix when prefix.IsKind(SyntaxKind.AddressOfExpression) => true,
            ArgumentSyntax argument => model.GetOperation(argument, ct) is IArgumentOperation
            {
                Parameter: { } parameter,
            } operation && Retains(operation.Parent switch
            {
                IInvocationOperation invocation => invocation.TargetMethod,
                IObjectCreationOperation creation => creation.Constructor,
                IPropertyReferenceOperation property => property.Property.GetMethod,
                _ => null,
            }, parameter),
            CastExpressionSyntax cast when model.GetSymbolInfo(cast, ct).Symbol
                is IMethodSymbol { Parameters: [var input] } method => Retains(method, input),
            MemberAccessExpressionSyntax { Parent: InvocationExpressionSyntax call } access
                when access.Expression == expression
                    && model.GetSymbolInfo(call, ct).Symbol is IMethodSymbol { ReducedFrom: { } extension } =>
                Retains(extension, extension.Parameters[0]),
            _ => false,
        };
    }

    // Whether the callee can keep the reference it gets through `parameter`. An unknown callee counts.
    private static bool Retains(IMethodSymbol? method, IParameterSymbol parameter)
    {
        // An `out` parameter is implicitly scoped, so it cannot be kept. A declared `scoped ref` still counts:
        // `MemoryMarshal.CreateSpan` declares one and returns a span over it.
        if (parameter.RefKind == RefKind.None
            || (parameter.RefKind == RefKind.Out && parameter.ScopedKind == ScopedKind.ScopedRef))
        {
            return false;
        }

        return method is null
            || method.ReturnsByRef || method.ReturnsByRefReadonly
            || method.ReturnType.IsRefLikeType || method.ReturnType.TypeKind == TypeKind.Pointer
            || (!method.IsStatic && method.ContainingType.IsRefLikeType)
            || method.Parameters.Any(other =>
                other.RefKind is RefKind.Ref or RefKind.Out && other.Type.IsRefLikeType);
    }

    private static bool IsUnscopedRef(ISymbol? member)
    {
        static bool Marked(ISymbol? symbol) => symbol?.GetAttributes()
            .Any(attribute => attribute.AttributeClass?.Name == "UnscopedRefAttribute") == true;

        return Marked(member) || (member is IPropertySymbol property && Marked(property.GetMethod));
    }

    internal static bool IsInlineArray(ITypeSymbol type) =>
        type.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == "InlineArrayAttribute");

    /// <summary>
    /// Whether the closure <paramref name="function"/> can exist or run while the moved statements execute. A lambda or
    /// query exists from where it is written; a local function is hoisted, so only its references say when it runs.
    /// </summary>
    private static bool CanRunDuringSelection(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        SyntaxNode function,
        int horizon,
        HashSet<SyntaxNode> visited,
        CancellationToken ct)
    {
        if (function.Span.Contains(moved[0].Span)) return true;
        if (!visited.Add(function)) return false;

        // The closure around a node that does not also hold the selection: that node runs only when the closure does.
        SyntaxNode? Enclosing(SyntaxNode node) => node.Ancestors().TakeWhile(ancestor => ancestor != member)
            .FirstOrDefault(ancestor => IsFunction(ancestor) && !ancestor.Span.Contains(moved[0].Span));
        bool Runs(SyntaxNode closure) => CanRunDuringSelection(model, member, moved, closure, horizon, visited, ct);

        if (Enclosing(function) is { } outer) return Runs(outer);
        if (function is not LocalFunctionStatementSyntax local) return function.SpanStart < horizon;

        var symbol = model.GetDeclaredSymbol(local, ct);
        return member.DescendantNodes().OfType<SimpleNameSyntax>()
            .Where(name => name.Identifier.ValueText == local.Identifier.ValueText && !local.Span.Contains(name.Span)
                && BoundSymbols(model, [name], ct).Contains(symbol, SymbolEqualityComparer.Default))
            .Any(name => moved.Any(statement => statement.Span.Contains(name.Span))
                || (Enclosing(name) is { } caller ? Runs(caller) : name.SpanStart < horizon));
    }

    private static bool IsFunction(SyntaxNode node) =>
        node is AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax or QueryExpressionSyntax;

    /// <summary>
    /// A variable declared by the moved statements and returned is copied into the caller. A closure created by the
    /// moved statements keeps the original, so a later write on either side is not seen by the other.
    /// </summary>
    public static string? FindReturnedSharedVariableRefusal(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        IReadOnlySet<ISymbol> carried,
        CancellationToken ct)
    {
        var shared = carried.FirstOrDefault(variable =>
        {
            if (IsDeclaredOutside(variable, member, moved)) return false;
            var uses = UsesOf(model, member, moved, variable, variable.DeclaringSyntaxReferences[0].GetSyntax(ct), ct);
            return uses.Any(use => use.Function is not null && use.InMoved)
                && uses.Any(use => use.Writes && (use.Function is not null || !use.InMoved));
        });
        return shared is null
            ? null
            : $"Cannot extract: '{shared.Name}' is declared in the selection, returned to the caller and also captured by " +
                "a lambda or local function there, so the caller's copy and the captured variable would no longer change " +
                "together. Include every later use in the selection.";
    }

    /// <summary>One reference to a variable inside the enclosing member.</summary>
    private sealed record VariableUse(
        IdentifierNameSyntax Name, bool InMoved, SyntaxNode? Function, bool Writes, string? TypeParameterCall);

    private static List<VariableUse> UsesOf(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        ISymbol variable,
        SyntaxNode declaration,
        CancellationToken ct) =>
        member.DescendantNodes().OfType<IdentifierNameSyntax>()
            .Where(name => name.Identifier.ValueText == variable.Name && name.Parent is not NameColonSyntax
                && SymbolEqualityComparer.Default.Equals(model.GetSymbolInfo(name, ct).Symbol, variable))
            .Select(name =>
            {
                var (writes, typeParameterCall) = Mutation(name, model, ct);
                // A function or query between the reference and the declaration captures the variable.
                var capturing = name.Ancestors().TakeWhile(node => node != member)
                    .FirstOrDefault(node => IsFunction(node) && !node.Span.Contains(declaration.Span));
                return new VariableUse(
                    name, moved.Any(statement => statement.Span.Contains(name.Span)), capturing, writes, typeParameterCall);
            })
            .ToList();

    /// <summary>
    /// Whether this use can change the variable's storage, following value-type receivers (<c>s.Field.Bump()</c>,
    /// <c>s[0] = 1</c>). A type that is not known to be a reference type counts as a value type.
    /// </summary>
    internal static (bool Writes, string? TypeParameterCall) Mutation(
        ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        while (true)
        {
            var operand = expression;
            expression = SharedExpressionUseSite.OutermostSameVariable(expression);
            if (model.GetTypeInfo(expression, ct).Type is not { IsReferenceType: false } type) break;

            // The step from the value to what it contains: `value.Member`, `value[…]`, or the leftmost binding of
            // `value?.…`.
            ExpressionSyntax? path = expression.Parent switch
            {
                MemberAccessExpressionSyntax member when member.Expression == expression => member,
                ElementAccessExpressionSyntax element when element.Expression == expression => element,
                ConditionalAccessExpressionSyntax conditional when conditional.Expression == expression =>
                    conditional.WhenNotNull.DescendantNodesAndSelf().OfType<ExpressionSyntax>().FirstOrDefault(node =>
                        node is MemberBindingExpressionSyntax or ElementBindingExpressionSyntax),
                _ => null,
            };
            if (path is null) break;
            // A write through a pointer changes what it points to, not the variable. A fixed-size buffer is typed as a
            // pointer too but lives inside its struct; `operand` is that member before widening.
            if (type.TypeKind == TypeKind.Pointer
                && model.GetSymbolInfo(operand, ct).Symbol is not IFieldSymbol { IsFixedSizeBuffer: true })
            {
                return (false, null);
            }
            if (path.Parent is InvocationExpressionSyntax call && call.Expression == path)
                return CallMutation(type, call, model, ct);

            // A readonly struct cannot change through its members: what `span[0] = x` writes lives elsewhere.
            if (type.IsReadOnly) return (false, null);
            expression = path;
        }

        // An `in` argument cannot write what it passes, however deep the path that reaches it.
        var passedIn = expression.Parent is ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.InKeyword };
        return (!passedIn && SharedExpressionUseSite.RequiresStorage(expression, model, ct), null);
    }

    private static (bool Writes, string? TypeParameterCall) CallMutation(
        ITypeSymbol receiver, InvocationExpressionSyntax call, SemanticModel model, CancellationToken ct)
    {
        if (model.GetSymbolInfo(call, ct).Symbol is not IMethodSymbol method) return (false, null);

        bool writes;
        if (method.ReducedFrom is { } extension)
            writes = extension.Parameters[0].RefKind == RefKind.Ref;
        else if (receiver is ITypeParameterSymbol)
            writes = !method.IsStatic && !method.IsReadOnly && method.Name != nameof(GetType);
        else
            // Nullable<T>.ToString, Equals and GetHashCode run on the stored value, so they write when it can change.
            writes = !method.IsStatic && !method.IsReadOnly
                && method.ContainingType is { IsValueType: true, IsReadOnly: false }
                && method.ContainingType is not
                {
                    OriginalDefinition.SpecialType: SpecialType.System_Nullable_T,
                    TypeArguments: [{ IsReadOnly: true } or { TypeKind: TypeKind.Enum }],
                };

        return (writes, writes && receiver is ITypeParameterSymbol ? method.Name : null);
    }

    // True when one iteration of `loop` sees the storage the previous one left: the declaration is not re-created.
    private static bool SharesAcrossIterations(SyntaxNode loop, SyntaxNode declaration)
    {
        SyntaxNode? body;
        SyntaxNode? perIteration;
        switch (loop)
        {
            case ForStatementSyntax forLoop:
                (body, perIteration) = (forLoop.Statement, forLoop.Condition);
                break;
            case WhileStatementSyntax whileLoop:
                (body, perIteration) = (whileLoop.Statement, whileLoop.Condition);
                break;
            case DoStatementSyntax doLoop:
                (body, perIteration) = (doLoop.Statement, doLoop.Condition);
                break;
            case ForEachStatementSyntax forEach:
                // The iteration variable's declaration is the statement itself.
                return declaration != forEach && !forEach.Statement.Span.Contains(declaration.Span);
            case ForEachVariableStatementSyntax forEachVariable:
                (body, perIteration) = (forEachVariable.Statement, forEachVariable.Variable);
                break;
            default:
                return false;
        }

        return !body.Span.Contains(declaration.Span) && perIteration?.Span.Contains(declaration.Span) != true;
    }

    /// <summary>
    /// Variables that <see cref="CopyCanDiverge"/> reports, and <c>ref</c> and <c>out</c> parameters, are passed by
    /// reference; other parameters and results are emitted by value.
    /// A ref local (writable or readonly) or an <c>in</c> parameter that crosses the selection boundary would become a
    /// copy: writes through the reference are lost and later changes to the referenced storage are not seen. Read-only
    /// use is refused too; writes cannot be detected reliably. A moved ref assignment to a by-reference parameter is
    /// refused because it would rebind only the new method's alias, which compiles.
    /// </summary>
    public static string? FindByReferenceRefusal(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        IReadOnlySet<ISymbol> carried,
        CancellationToken ct)
    {
        var rebound = moved
            .SelectMany(statement => statement.DescendantNodesAndSelf().OfType<AssignmentExpressionSyntax>())
            .Select(assignment => model.GetOperation(assignment, ct))
            .OfType<ISimpleAssignmentOperation>()
            .Where(assignment => assignment.IsRef)
            .Select(assignment => assignment.Target)
            .OfType<IParameterReferenceOperation>()
            .Select(reference => reference.Parameter)
            .FirstOrDefault(parameter => parameter.RefKind != RefKind.None && IsDeclaredOutside(parameter, member, moved));
        if (rebound is not null)
            return $"Cannot extract: the selection ref-assigns the parameter '{rebound.Name}', which would change only " +
                "the new method's reference and leave the caller on the old storage. Leave the ref assignment in the caller.";

        var copied = carried
            .Concat(ReferencedSymbols(model, moved, ct).Where(symbol => IsDeclaredOutside(symbol, member, moved)))
            .FirstOrDefault(IsReadThroughReference);
        return copied is null
            ? null
            : $"Cannot extract: '{copied.Name}' refers to its storage by reference, and the extracted method would receive " +
                "or return a copy of the value. Select the whole lifetime of the reference, or copy it into a local first.";
    }

    private static bool IsReadThroughReference(ISymbol symbol) => symbol switch
    {
        ILocalSymbol local => local.RefKind != RefKind.None,
        IParameterSymbol parameter => parameter.RefKind is RefKind.In or RefKind.RefReadOnlyParameter,
        _ => false,
    };

    /// <summary>
    /// The extracted method is a sibling of the enclosing member, so it sees nothing that member declares unless the
    /// declaration moves with the selection or is carried in. A name left behind fails to bind, or binds to a member of
    /// the same name and silently changes behavior. Symbols are compared, never names.
    /// </summary>
    public static string? FindUncarriedSymbolRefusal(
        SemanticModel model,
        MemberDeclarationSyntax member,
        IReadOnlyList<StatementSyntax> moved,
        IReadOnlySet<ISymbol> carried,
        CancellationToken ct)
    {
        foreach (var symbol in ReferencedSymbols(model, moved, ct))
        {
            if (carried.Contains(symbol) || !IsDeclaredOutside(symbol, member, moved)) continue;
            if (DescribeMemberScoped(symbol) is not { } kind) continue;

            return $"Cannot extract: the selection uses the {kind} '{symbol.Name}', which is declared in the enclosing " +
                "method outside the selection and would not reach the extracted method. Include its declaration in the selection.";
        }

        return null;
    }

    private static IEnumerable<ISymbol> ReferencedSymbols(SemanticModel model, IEnumerable<SyntaxNode> nodes, CancellationToken ct) =>
        BoundSymbols(model, nodes.SelectMany(node => node.DescendantNodesAndSelf().OfType<SimpleNameSyntax>()), ct);

    private static IEnumerable<ISymbol> ReferencedOutside(
        SemanticModel model, SyntaxNode member, IReadOnlyList<StatementSyntax> moved, CancellationToken ct) =>
        BoundSymbols(
            model,
            member.DescendantNodes().OfType<SimpleNameSyntax>()
                .Where(name => !moved.Any(statement => statement.Span.Contains(name.Span))),
            ct);

    private static IEnumerable<ISymbol> BoundSymbols(SemanticModel model, IEnumerable<SimpleNameSyntax> names, CancellationToken ct) =>
        names
            // A named-argument label binds to a parameter of the callee; it is not a read of that parameter.
            .Where(name => name.Parent is not NameColonSyntax)
            .SelectMany(name =>
            {
                var info = model.GetSymbolInfo(name, ct);
                return info.Symbol is { } symbol ? [symbol] : info.CandidateSymbols;
            })
            .Select(symbol => symbol.OriginalDefinition);

    private static bool IsDeclaredOutside(ISymbol symbol, SyntaxNode member, IReadOnlyList<StatementSyntax> moved) =>
        symbol.DeclaringSyntaxReferences.Any(declaration =>
            declaration.SyntaxTree == member.SyntaxTree
            && member.Span.Contains(declaration.Span)
            && !moved.Any(statement => statement.Span.Contains(declaration.Span)));

    // Null for every symbol kind that stays visible from a sibling member.
    private static string? DescribeMemberScoped(ISymbol symbol) => symbol switch
    {
        ILocalSymbol => "local",
        IMethodSymbol { MethodKind: MethodKind.LocalFunction } => "local function",
        IParameterSymbol => "parameter",
        ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Method } => "type parameter",
        _ => null,
    };

    /// <summary>
    /// Compiles the projected solution and refuses any new error or nullable warning, so a preview never stores a
    /// result that breaks the build or loses state the compiler had proven at the original position.
    /// </summary>
    public static async Task<string?> FindIntroducedDiagnosticRefusalAsync(
        Solution baseline, Solution pending, ProjectId changedProject, CancellationToken ct)
    {
        var introduced = await PreviewCompilationDelta.IntroducedDiagnosticsAsync(
            baseline, pending, [changedProject], PreviewCompilationDelta.DocumentKey, BreaksTheOriginal, ct).ConfigureAwait(false);
        if (introduced.Count == 0) return null;

        var findings = introduced
            .Select(finding => $"{finding.Diagnostic.Id}: {finding.Diagnostic.GetMessage(CultureInfo.InvariantCulture)}")
            .Distinct(StringComparer.Ordinal);
        return "Cannot extract: the result would add compiler diagnostics the original does not have (" +
            string.Join("; ", findings) + ").";
    }

    // The CS86xx and CS87xx ranges hold the nullable-analysis warnings and a few others, such as CS8656 (a readonly
    // member copying `this`). A new one of either kind means the result does not behave like the original.
    private static bool BreaksTheOriginal(Diagnostic diagnostic) =>
        InterfaceNullableProjection.IsError(diagnostic)
        || (diagnostic.Severity == DiagnosticSeverity.Warning
            && (diagnostic.Id.StartsWith("CS86", StringComparison.Ordinal)
                || diagnostic.Id.StartsWith("CS87", StringComparison.Ordinal)));
}
