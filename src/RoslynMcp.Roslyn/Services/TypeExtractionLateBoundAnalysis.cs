using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Finds reflection, <c>dynamic</c> and <c>[UnsafeAccessor]</c> sites that may name a member an extraction
/// moves. Symbol-based reference search cannot see them, and they only fail at run time. A site is reported
/// unless its target is provably unrelated; only syntax and static types are read, never data flow.
/// </summary>
internal sealed class TypeExtractionLateBoundAnalysis
{
    [Flags]
    private enum Target
    {
        Unrelated = 0,
        Source = 1,
        Helper = 2,
        Unknown = 4,
    }

    [Flags]
    private enum MemberKinds
    {
        None = 0,
        Method = 1,
        Field = 2,
        Property = 4,
        Event = 8,
        Type = 16,
        All = Method | Field | Property | Event | Type,
    }

    private sealed record Member(string Name, MemberKinds Kind, bool IsPublic, bool IsPrivate);

    private sealed record Site(
        SyntaxNode Node, SemanticModel Model, Project Project, bool InMovedCode, bool InSourceDeclaration);

    // Every declaration of the source type, one per compilation that links the source file.
    private readonly HashSet<string> _sourceTypes = new(StringComparer.Ordinal);
    private readonly HashSet<string> _baseTypes = new(StringComparer.Ordinal);
    private readonly List<INamedTypeSymbol> _sourceSymbols = [];
    private readonly List<Member> _extracted = [];
    private readonly List<Member> _retained = [];
    private readonly List<BlockingDependencyDto> _hits = [];
    private readonly HashSet<BlockingDependencyDto> _seen = [];
    private readonly string _sourcePath;
    private readonly IReadOnlyList<SyntaxNode> _movedNodes;
    private readonly CancellationToken _ct;

    private TypeExtractionLateBoundAnalysis(string sourcePath, IReadOnlyList<SyntaxNode> movedNodes, CancellationToken ct)
    {
        _sourcePath = sourcePath;
        _movedNodes = movedNodes;
        _ct = ct;
    }

    /// <summary>One entry per late-bound site and member it may name; empty when none can be affected.</summary>
    internal static async Task<List<BlockingDependencyDto>> CollectAsync(
        Solution solution,
        Document sourceDocument,
        TypeDeclarationSyntax typeDecl,
        SemanticModel semanticModel,
        INamedTypeSymbol typeSymbol,
        IReadOnlyList<SyntaxNode> analysisNodes,
        CancellationToken ct)
    {
        var movedNodes = analysisNodes.Where(TypeExtractionSameFileConsumerRewriter.IsDeclarationNode).ToList();
        var analysis = new TypeExtractionLateBoundAnalysis(sourceDocument.FilePath!, movedNodes, ct);
        analysis.CollectMembers(typeSymbol, TypeExtractionSameFileConsumerRewriter.DeclaredSymbols(movedNodes, semanticModel, ct));

        var linkedProjects = new HashSet<ProjectId> { sourceDocument.Project.Id };
        analysis.AddSourceType(typeSymbol);
        foreach (var documentId in solution.GetDocumentIdsWithFilePath(sourceDocument.FilePath!))
        {
            linkedProjects.Add(documentId.ProjectId);
            var document = solution.GetDocument(documentId)!;
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (root is null || model is null) continue;
            foreach (var declaration in root.DescendantNodes().OfType<TypeDeclarationSyntax>()
                .Where(candidate => candidate.Identifier.SpanStart == typeDecl.Identifier.SpanStart))
            {
                if (model.GetDeclaredSymbol(declaration, ct) is { } linked) analysis.AddSourceType(linked);
            }
        }

        var graph = solution.GetProjectDependencyGraph();
        var scope = new HashSet<ProjectId>(linkedProjects);
        foreach (var id in linkedProjects)
            scope.UnionWith(graph.GetProjectsThatTransitivelyDependOnThisProject(id));

        foreach (var id in scope)
        {
            var project = solution.GetProject(id)!;
            if (project.Language != LanguageNames.CSharp) continue;
            var compilation = await project.GetCompilationAsync(ct).ConfigureAwait(false)
                ?? throw InvalidOperationErrors.Internal($"Compilation for '{project.Name}' is unavailable.");
            foreach (var tree in compilation.SyntaxTrees)
                analysis.Scan(project, compilation, await tree.GetRootAsync(ct).ConfigureAwait(false));
        }

        // A base class declared upstream can reach a source instance through `this`.
        for (var baseType = typeSymbol.BaseType;
             baseType is { SpecialType: not SpecialType.System_Object };
             baseType = baseType.BaseType)
        {
            foreach (var reference in baseType.OriginalDefinition.DeclaringSyntaxReferences)
            {
                var document = solution.GetDocument(reference.SyntaxTree);
                if (document is null || scope.Contains(document.Project.Id)) continue;
                var compilation = await document.Project.GetCompilationAsync(ct).ConfigureAwait(false)
                    ?? throw InvalidOperationErrors.Internal($"Compilation for '{document.Project.Name}' is unavailable.");
                analysis.Scan(document.Project, compilation, await reference.GetSyntaxAsync(ct).ConfigureAwait(false));
            }
        }

        return analysis._hits;
    }

    private void CollectMembers(INamedTypeSymbol typeSymbol, IReadOnlyList<ISymbol> extracted)
    {
        var moved = TypeExtractionSameFileConsumerRewriter.ToOriginalDefinitionSet(extracted);
        foreach (var symbol in extracted) AddMember(_extracted, symbol);
        for (var type = typeSymbol; type is { SpecialType: not SpecialType.System_Object }; type = type.BaseType)
        {
            foreach (var symbol in type.GetMembers())
            {
                if (!symbol.IsImplicitlyDeclared && !moved.Contains(symbol.OriginalDefinition))
                    AddMember(_retained, symbol);
            }
        }
    }

    private static void AddMember(List<Member> members, ISymbol symbol)
    {
        void Add(string name, MemberKinds kind, ISymbol declared) => members.Add(new Member(
            name, kind,
            declared.DeclaredAccessibility == Accessibility.Public,
            declared.DeclaredAccessibility == Accessibility.Private));

        void AddAccessor(IMethodSymbol? accessor)
        {
            if (accessor is not null) Add(accessor.Name, MemberKinds.Method, accessor);
        }

        switch (symbol)
        {
            case IMethodSymbol { MethodKind: MethodKind.Ordinary }:
                Add(symbol.Name, MemberKinds.Method, symbol);
                break;
            case IFieldSymbol:
                Add(symbol.Name, MemberKinds.Field, symbol);
                break;
            case IPropertySymbol property:
                Add(property.Name, MemberKinds.Property, property);
                AddAccessor(property.GetMethod);
                AddAccessor(property.SetMethod);
                break;
            case IEventSymbol @event:
                Add(@event.Name, MemberKinds.Event, @event);
                AddAccessor(@event.AddMethod);
                AddAccessor(@event.RemoveMethod);
                break;
            case INamedTypeSymbol:
                Add(symbol.Name, MemberKinds.Type, symbol);
                break;
        }
    }

    private void AddSourceType(INamedTypeSymbol type)
    {
        if (!_sourceTypes.Add(Key(type))) return;
        _sourceSymbols.Add(type);
        for (var baseType = type.BaseType; baseType is not null; baseType = baseType.BaseType)
            _baseTypes.Add(Key(baseType));
    }

    private static string Key(ITypeSymbol type)
        => type.OriginalDefinition.ContainingAssembly?.Name + "|" +
           type.OriginalDefinition.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);

    private bool IsSourceOrDerived(ITypeSymbol? type)
    {
        for (; type is not null; type = type.BaseType)
        {
            if (_sourceTypes.Contains(Key(type))) return true;
        }

        return false;
    }

    private void Scan(Project project, Compilation compilation, SyntaxNode root)
    {
        SemanticModel? model = null;
        foreach (var node in root.DescendantNodesAndSelf().Where(IsCandidate))
        {
            _ct.ThrowIfCancellationRequested();
            model ??= compilation.GetSemanticModel(node.SyntaxTree);
            var inSourceFile = TypeExtractionService.IsSameFilePath(
                string.IsNullOrEmpty(node.SyntaxTree.FilePath) ? project.FilePath! : node.SyntaxTree.FilePath, _sourcePath);
            var site = new Site(
                node, model, project,
                inSourceFile && _movedNodes.Any(moved => moved.Span.Contains(node.Span)),
                node.Ancestors().OfType<TypeDeclarationSyntax>().Any(declaration =>
                    model.GetDeclaredSymbol(declaration, _ct) is { } declared && _sourceTypes.Contains(Key(declared))));

            switch (node)
            {
                case InvocationExpressionSyntax invocation:
                    InspectInvocation(site, invocation);
                    break;
                case MemberAccessExpressionSyntax access:
                    InspectMemberName(site, access.Expression, access.Name);
                    break;
                case MemberBindingExpressionSyntax binding:
                    if (binding.Ancestors().OfType<ConditionalAccessExpressionSyntax>()
                            .FirstOrDefault(conditional => conditional.WhenNotNull.Span.Contains(binding.Span)) is { } owner)
                        InspectMemberName(site, owner.Expression, binding.Name);
                    break;
                default:
                    InspectUnsafeAccessor(site);
                    break;
            }
        }
    }

    // Syntax-only prefilter, so most trees are never bound.
    private bool IsCandidate(SyntaxNode node) => node switch
    {
        InvocationExpressionSyntax invocation => InvokedName(invocation) is { } name
            && (name.StartsWith("Get", StringComparison.Ordinal)
                || name is "InvokeMember" or "FindMembers" or "CreateDelegate" or "Property" or "Field" or "PropertyOrField" or "Call"),
        MemberAccessExpressionSyntax access => IsCandidateMemberName(access.Name),
        MemberBindingExpressionSyntax binding => IsCandidateMemberName(binding.Name),
        MethodDeclarationSyntax method => method.Modifiers.Any(SyntaxKind.ExternKeyword),
        LocalFunctionStatementSyntax local => local.Modifiers.Any(SyntaxKind.ExternKeyword),
        _ => false,
    };

    private bool IsCandidateMemberName(SimpleNameSyntax name)
    {
        var text = name.Identifier.ValueText;
        return text.StartsWith("Declared", StringComparison.Ordinal)
            || _extracted.Concat(_retained).Any(member => member.Name == text);
    }

    private static string? InvokedName(InvocationExpressionSyntax invocation) => invocation.Expression switch
    {
        MemberAccessExpressionSyntax access => access.Name.Identifier.ValueText,
        MemberBindingExpressionSyntax binding => binding.Name.Identifier.ValueText,
        SimpleNameSyntax name => name.Identifier.ValueText,
        _ => null,
    };

    private void InspectMemberName(Site site, ExpressionSyntax receiver, SimpleNameSyntax name)
    {
        if (site.Model.GetTypeInfo(receiver, _ct).Type?.TypeKind == TypeKind.Dynamic)
        {
            ReportDynamic(site, Classify(site, receiver), name.Identifier.ValueText);
            return;
        }

        if (site.Model.GetSymbolInfo(name, _ct).Symbol is IPropertySymbol property
            && property.ContainingType.ToDisplayString() == "System.Reflection.TypeInfo"
            && property.Name switch
            {
                "DeclaredMembers" => MemberKinds.All,
                "DeclaredMethods" => MemberKinds.Method,
                "DeclaredFields" => MemberKinds.Field,
                "DeclaredProperties" => MemberKinds.Property,
                "DeclaredEvents" => MemberKinds.Event,
                "DeclaredNestedTypes" => MemberKinds.Type,
                _ => MemberKinds.None,
            } is var kinds and not MemberKinds.None)
        {
            ReportReflection(site, Classify(site, receiver), kinds, name: null, publicOnly: false, "TypeInfo." + property.Name);
        }
    }

    private void InspectInvocation(Site site, InvocationExpressionSyntax invocation)
    {
        if (site.Model.GetOperation(invocation, _ct) is not IInvocationOperation operation) return;
        var method = operation.TargetMethod;
        var containingType = method.ContainingType.ToDisplayString();
        var kinds = LookupKinds(containingType, method.Name);
        if (kinds == MemberKinds.None) return;

        var nameParameter = method.Parameters.FirstOrDefault(parameter => parameter.Type.SpecialType == SpecialType.System_String);
        var expressionApi = containingType is "System.Delegate" or "System.Linq.Expressions.Expression";
        if (expressionApi && nameParameter is null) return;

        // The target is whatever precedes the name; an enumeration names only its extension receiver.
        var targetOrdinal = nameParameter is null ? (method.IsExtensionMethod ? 0 : -1) : nameParameter.Ordinal - 1;
        var target = targetOrdinal < 0
            ? Classify(site, operation.Instance)
            : Classify(site, Argument(operation, targetOrdinal)?.Value);
        var name = nameParameter is null
            ? null
            : Argument(operation, nameParameter.Ordinal)?.Value.ConstantValue is { HasValue: true, Value: string constant }
                ? constant
                : null;

        var publicOnly = containingType is "System.Type" or "System.Reflection.TypeInfo"
            && method.Name.StartsWith("Get", StringComparison.Ordinal)
            && !method.Name.StartsWith("GetDeclared", StringComparison.Ordinal)
            && method.Parameters.All(parameter => parameter.Type.ToDisplayString() != "System.Reflection.BindingFlags");
        ReportReflection(site, target, kinds, name, publicOnly, method.ContainingType.Name + "." + method.Name);
    }

    private static IArgumentOperation? Argument(IInvocationOperation operation, int ordinal)
        => operation.Arguments.FirstOrDefault(argument => argument.Parameter?.Ordinal == ordinal);

    private static MemberKinds LookupKinds(string containingType, string method) => containingType switch
    {
        "System.Type" or "System.Reflection.TypeInfo" or "System.Reflection.IReflect" or "System.Reflection.TypeExtensions"
            => method switch
            {
                "GetMethod" or "GetMethods" or "GetDeclaredMethod" or "GetDeclaredMethods" => MemberKinds.Method,
                "GetField" or "GetFields" or "GetDeclaredField" => MemberKinds.Field,
                "GetProperty" or "GetProperties" or "GetDeclaredProperty" => MemberKinds.Property,
                "GetEvent" or "GetEvents" or "GetDeclaredEvent" => MemberKinds.Event,
                "GetNestedType" or "GetNestedTypes" or "GetDeclaredNestedType" => MemberKinds.Type,
                "GetMember" or "GetMembers" or "InvokeMember" or "FindMembers" or "GetDefaultMembers" => MemberKinds.All,
                _ => MemberKinds.None,
            },
        "System.Reflection.RuntimeReflectionExtensions" => method switch
        {
            "GetRuntimeMethod" or "GetRuntimeMethods" => MemberKinds.Method,
            "GetRuntimeField" or "GetRuntimeFields" => MemberKinds.Field,
            "GetRuntimeProperty" or "GetRuntimeProperties" => MemberKinds.Property,
            "GetRuntimeEvent" or "GetRuntimeEvents" => MemberKinds.Event,
            _ => MemberKinds.None,
        },
        "System.Delegate" => method == "CreateDelegate" ? MemberKinds.Method : MemberKinds.None,
        "System.Linq.Expressions.Expression" => method switch
        {
            "Property" => MemberKinds.Property,
            "Field" => MemberKinds.Field,
            "PropertyOrField" => MemberKinds.Property | MemberKinds.Field,
            "Call" => MemberKinds.Method,
            _ => MemberKinds.None,
        },
        _ => MemberKinds.None,
    };

    private void InspectUnsafeAccessor(Site site)
    {
        if (site.Model.GetDeclaredSymbol(site.Node, _ct) is not IMethodSymbol { Parameters.Length: > 0 } method) return;
        var attribute = method.GetAttributes().FirstOrDefault(candidate => candidate.AttributeClass?.ToDisplayString()
            == "System.Runtime.CompilerServices.UnsafeAccessorAttribute");
        if (attribute is not { ConstructorArguments: [{ Value: int accessorKind }] }) return;
        // UnsafeAccessorKind: 0 = Constructor, 1-2 = methods, 3-4 = fields.
        if (accessorKind == 0) return;

        var name = attribute.NamedArguments.FirstOrDefault(argument => argument.Key == "Name").Value.Value as string
            ?? method.Name;
        var target = ClassifyType(method.Parameters[0].Type, site.InMovedCode);
        var kinds = accessorKind <= 2 ? MemberKinds.Method : MemberKinds.Field;
        Report(site, Affected(site, target, publicOnlyForSource: false), kinds, name, StringComparison.Ordinal, "UnsafeAccessor");
    }

    private Target Classify(Site site, IOperation? operation)
    {
        while (operation is IConversionOperation { IsImplicit: true } conversion) operation = conversion.Operand;
        return operation switch
        {
            null => Target.Unknown,
            IInstanceReferenceOperation { IsImplicit: true } => ClassifyThis(site),
            { Syntax: ExpressionSyntax expression } => Classify(site, expression),
            _ => Target.Unknown,
        };
    }

    private Target Classify(Site site, ExpressionSyntax expression)
    {
        switch (expression)
        {
            case ParenthesizedExpressionSyntax parenthesized:
                return Classify(site, parenthesized.Expression);
            case PostfixUnaryExpressionSyntax postfix when postfix.IsKind(SyntaxKind.SuppressNullableWarningExpression):
                return Classify(site, postfix.Operand);
            case CastExpressionSyntax cast when IsErasingType(site, cast.Type):
                return Classify(site, cast.Expression);
            case BinaryExpressionSyntax asExpression when asExpression.IsKind(SyntaxKind.AsExpression)
                && IsErasingType(site, (TypeSyntax)asExpression.Right):
                return Classify(site, asExpression.Left);
            case ThisExpressionSyntax or BaseExpressionSyntax:
                return ClassifyThis(site);
            case TypeOfExpressionSyntax typeOf:
                return site.Model.GetTypeInfo(typeOf.Type, _ct).Type switch
                {
                    null or ITypeParameterSymbol or IErrorTypeSymbol => Target.Unknown,
                    var type => IsSourceOrDerived(type) ? Target.Source : Target.Unrelated,
                };
            case InvocationExpressionSyntax invocation
                when site.Model.GetOperation(invocation, _ct) is IInvocationOperation operation:
                var method = operation.TargetMethod;
                // The operation's receiver covers implicit `this` and `x?.GetType()` alike.
                if (method is { Name: "GetType", Parameters.Length: 0, ContainingType.SpecialType: SpecialType.System_Object })
                    return Classify(site, operation.Instance);
                if (method.Name == "GetTypeInfo"
                    && method.ContainingType.ToDisplayString() == "System.Reflection.IntrospectionExtensions")
                    return Classify(site, Argument(operation, 0)?.Value);
                break;
        }

        return ClassifyType(site.Model.GetTypeInfo(expression, _ct).Type, site.InMovedCode);
    }

    private bool IsErasingType(Site site, TypeSyntax type)
        => site.Model.GetTypeInfo(type, _ct).Type is { } symbol
            && (symbol.SpecialType == SpecialType.System_Object || symbol.TypeKind == TypeKind.Dynamic);

    // In moved code `this` becomes the extracted helper.
    private Target ClassifyThis(Site site)
    {
        if (site.InMovedCode) return Target.Helper;
        var containing = site.Node.Ancestors().OfType<TypeDeclarationSyntax>().FirstOrDefault() is { } declaration
            ? site.Model.GetDeclaredSymbol(declaration, _ct)
            : null;
        return ClassifyType(containing, inMovedCode: false);
    }

    private Target ClassifyType(ITypeSymbol? type, bool inMovedCode)
    {
        if (type is null) return Target.Unknown;
        // A source-typed value in moved code may alias `this` (`var self = this`).
        if (IsSourceOrDerived(type)) return inMovedCode ? Target.Source | Target.Helper : Target.Source;
        if (type.SpecialType == SpecialType.System_Object
            || type.TypeKind is TypeKind.Dynamic or TypeKind.TypeParameter or TypeKind.Error
            || _baseTypes.Contains(Key(type))
            || type.ToDisplayString() == "System.Reflection.IReflect")
            return Target.Unknown;
        for (var current = type; current is not null; current = current.BaseType)
        {
            if (current.ToDisplayString() is "System.Reflection.MemberInfo" or "System.Linq.Expressions.Expression")
                return Target.Unknown;
        }

        if (type.TypeKind == TypeKind.Interface)
        {
            var key = Key(type);
            return _sourceSymbols.Any(source => !source.IsSealed || source.AllInterfaces.Any(item => Key(item) == key))
                ? Target.Unknown
                : Target.Unrelated;
        }

        return Target.Unrelated;
    }

    private IEnumerable<Member> Affected(Site site, Target target, bool publicOnlyForSource)
    {
        var affected = new List<Member>();
        if (target.HasFlag(Target.Source))
            affected.AddRange(_extracted.Where(member => !publicOnlyForSource || member.IsPublic));
        if (target.HasFlag(Target.Helper))
        {
            affected.AddRange(_retained);
            affected.AddRange(_extracted.Where(member => !member.IsPublic));
        }

        if (target.HasFlag(Target.Unknown))
        {
            affected.AddRange(_extracted);
            if (site.InMovedCode) affected.AddRange(_retained);
        }

        return affected;
    }

    private void ReportReflection(Site site, Target target, MemberKinds kinds, string? name, bool publicOnly, string api)
    {
        // An unknown name over an unknown target (serializers) is not evidence of a use.
        if (name is null) target &= ~Target.Unknown;
        Report(site, Affected(site, target, publicOnly), kinds, name, StringComparison.OrdinalIgnoreCase, api);
    }

    private void ReportDynamic(Site site, Target target, string name)
    {
        var affected = new List<Member>();
        if (target.HasFlag(Target.Source))
        {
            affected.AddRange(_extracted);
            // Moved code loses the source type's private binder context.
            if (site.InMovedCode) affected.AddRange(_retained.Where(member => !member.IsPublic));
        }

        if (target.HasFlag(Target.Helper)) affected.AddRange(_retained);
        if (target.HasFlag(Target.Unknown))
        {
            affected.AddRange(_extracted);
            if (site.InMovedCode) affected.AddRange(_retained);
        }

        // The runtime binder never let code outside the declaring type reach its private members.
        if (!site.InSourceDeclaration)
            affected.RemoveAll(member => member.IsPrivate && _extracted.Contains(member));

        Report(site, affected, MemberKinds.All, name, StringComparison.Ordinal, "dynamic");
    }

    private void Report(
        Site site, IEnumerable<Member> affected, MemberKinds kinds, string? name, StringComparison comparison, string api)
    {
        if (!affected.Any(member => (member.Kind & kinds) != 0
                && (name is null || string.Equals(member.Name, name, comparison))))
            return;

        var line = site.Node.SyntaxTree.GetLineSpan(site.Node.Span, _ct).StartLinePosition.Line + 1;
        var hit = new BlockingDependencyDto(
            name ?? "*",
            $"Late-bound {api} in project '{site.Project.Name}', {Path.GetFileName(site.Node.SyntaxTree.FilePath)} line {line}, " +
            "may name a member that does not survive the extraction.");
        if (_seen.Add(hit)) _hits.Add(hit);
    }
}
