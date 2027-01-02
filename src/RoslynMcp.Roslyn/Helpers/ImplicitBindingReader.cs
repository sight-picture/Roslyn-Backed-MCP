using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>What the compiler binds at a node that names no member, and the methods that binding calls.</summary>
internal sealed record ImplicitBinding(string Identity, IReadOnlyList<IMethodSymbol> Methods)
{
    /// <summary>The binding could not be read on error-free code, so an edit cannot be verified against it.</summary>
    internal static readonly ImplicitBinding Unreadable = new("unreadable", []);
}

/// <summary>
/// Reads the bindings the compiler chooses without a written name: enumeration, deconstruction, positional
/// patterns, awaiting, query clauses, collection construction, pinning and operators. Such a binding can move
/// to another member with no diagnostic. Callers supply how methods and types are identified.
/// </summary>
internal static class ImplicitBindingReader
{
    internal static bool IsImplicitBindingNode(SyntaxNode node) => node switch
    {
        CommonForEachStatementSyntax or AssignmentExpressionSyntax or IsPatternExpressionSyntax or
            CasePatternSwitchLabelSyntax or SwitchExpressionArmSyntax or AwaitExpressionSyntax or QueryClauseSyntax or
            SelectOrGroupClauseSyntax or OrderingSyntax or SpreadElementSyntax or CollectionExpressionSyntax or
            FixedStatementSyntax or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or
            PostfixUnaryExpressionSyntax => true,
        InitializerExpressionSyntax initializer => initializer.IsKind(SyntaxKind.CollectionInitializerExpression),
        LocalDeclarationStatementSyntax local => local.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword),
        UsingStatementSyntax statement => statement.AwaitKeyword.IsKind(SyntaxKind.AwaitKeyword),
        _ => false,
    };

    /// <summary>Returns the binding at <paramref name="node"/>, or null when it has none.</summary>
    internal static ImplicitBinding? Read(
        SemanticModel model, SyntaxNode node, Func<IMethodSymbol, string> methodIdentity,
        Func<ITypeSymbol, string> typeIdentity, CancellationToken ct)
    {
        var methods = new List<IMethodSymbol>();
        string Method(IMethodSymbol method)
        {
            methods.Add(method);
            return methodIdentity(method);
        }

        var unreadable = false;
        var identity = node switch
        {
            ForEachStatementSyntax loop => Enumeration(model.GetForEachStatementInfo(loop), Method, typeIdentity),
            ForEachVariableStatementSyntax loop => Enumeration(model.GetForEachStatementInfo(loop), Method, typeIdentity)
                + DeconstructionIdentity(model.GetDeconstructionInfo(loop), Method, typeIdentity),
            AssignmentExpressionSyntax { Left: TupleExpressionSyntax or DeclarationExpressionSyntax } assignment
                when assignment.IsKind(SyntaxKind.SimpleAssignmentExpression) =>
                DeconstructionIdentity(model.GetDeconstructionInfo(assignment), Method, typeIdentity),
            AssignmentExpressionSyntax or BinaryExpressionSyntax or PrefixUnaryExpressionSyntax or
                PostfixUnaryExpressionSyntax =>
                model.GetSymbolInfo(node, ct).Symbol is IMethodSymbol { MethodKind: MethodKind.UserDefinedOperator } used
                    ? Method(used) : null,
            IsPatternExpressionSyntax => Pattern(
                (model.GetOperation(node, ct) as IIsPatternOperation)?.Pattern, Method, typeIdentity),
            CasePatternSwitchLabelSyntax => Pattern(
                (model.GetOperation(node, ct) as IPatternCaseClauseOperation)?.Pattern, Method, typeIdentity),
            SwitchExpressionArmSyntax => Pattern(
                (model.GetOperation(node, ct) as ISwitchExpressionArmOperation)?.Pattern, Method, typeIdentity),
            AwaitExpressionSyntax awaited => Awaiting(model.GetAwaitExpressionInfo(awaited), Method),
            LocalDeclarationStatementSyntax local => Awaiting(model.GetAwaitExpressionInfo(local), Method),
            UsingStatementSyntax statement => Awaiting(model.GetAwaitExpressionInfo(statement), Method),
            QueryClauseSyntax clause => Query(model.GetQueryClauseInfo(clause, ct), Method),
            SelectOrGroupClauseSyntax clause => model.GetSymbolInfo(clause, ct).Symbol is IMethodSymbol selected
                ? Method(selected) : null,
            OrderingSyntax ordering => model.GetSymbolInfo(ordering, ct).Symbol is IMethodSymbol ordered
                ? Method(ordered) : null,
            InitializerExpressionSyntax initializer => Join(initializer.Expressions.Select(element =>
                model.GetCollectionInitializerSymbolInfo(element, ct).Symbol is IMethodSymbol add ? Method(add) : null)),
            SpreadElementSyntax spread => SpreadLoop(model, spread) is { } info
                ? Enumeration(info, Method, typeIdentity) : Fail(ref unreadable),
            CollectionExpressionSyntax collection => Additions(model, collection, Method, ref unreadable, ct),
            FixedStatementSyntax pin => Pinning(model, pin, Method, ref unreadable, ct),
            _ => null,
        };
        if (unreadable && !model.GetDiagnostics(node.Span, ct).Any(item => item.Severity == DiagnosticSeverity.Error))
            return ImplicitBinding.Unreadable;
        return string.IsNullOrEmpty(identity) ? null : new ImplicitBinding(identity, methods);
    }

    /// <summary>What a foreach over a spread operand binds; null when it cannot be bound at that position.</summary>
    internal static ForEachStatementInfo? SpreadLoop(SemanticModel model, SpreadElementSyntax spread)
    {
        var loop = SyntaxFactory.ForEachStatement(SyntaxFactory.IdentifierName("var"), "__implicitSpread",
            spread.Expression.WithoutTrivia(), SyntaxFactory.Block()).NormalizeWhitespace();
        if (model.TryGetSpeculativeSemanticModel(spread.Expression.SpanStart, loop, out var statement))
            return statement.GetForEachStatementInfo(loop);
        // A field or property initializer takes no statement, but it takes a lambda that does.
        var clause = SyntaxFactory.EqualsValueClause(SyntaxFactory.ParenthesizedLambdaExpression(SyntaxFactory.Block(loop)));
        if (spread.Ancestors().OfType<EqualsValueClauseSyntax>().FirstOrDefault() is { } initializer
            && model.TryGetSpeculativeSemanticModel(initializer.SpanStart, clause, out var value))
            return value.GetForEachStatementInfo(clause.DescendantNodes().OfType<ForEachStatementSyntax>().Single());
        return null;
    }

    // Deconstruction is positional: the same method with reordered out parameters assigns different values.
    internal static string DeconstructIdentity(
        IMethodSymbol method, Func<IMethodSymbol, string> methodIdentity, Func<ITypeSymbol, string> typeIdentity) =>
        methodIdentity(method) + "(" + string.Join(",", method.Parameters.Select(parameter =>
            parameter.Name + ":" + typeIdentity(parameter.Type))) + ")";

    /// <summary>The Deconstruct methods and user conversions of one deconstruction, or null when it calls neither.</summary>
    internal static string? DeconstructionIdentity(
        DeconstructionInfo info, Func<IMethodSymbol, string> methodIdentity, Func<ITypeSymbol, string> typeIdentity)
    {
        var method = info.Method is null ? null : DeconstructIdentity(info.Method, methodIdentity, typeIdentity);
        var conversion = info.Conversion is { MethodSymbol: { } converter } ? methodIdentity(converter) : null;
        var nested = info.Nested.IsDefaultOrEmpty
            ? [] : info.Nested.Select(child => DeconstructionIdentity(child, methodIdentity, typeIdentity)).ToArray();
        return method is null && conversion is null && nested.All(child => child is null)
            ? null : method + conversion + "[" + string.Join(";", nested) + "]";
    }

    private static string? Fail(ref bool unreadable)
    {
        unreadable = true;
        return null;
    }

    private static string? Join(IEnumerable<string?> parts)
    {
        var read = parts.ToArray();
        return read.All(string.IsNullOrEmpty) ? null : "[" + string.Join(";", read) + "]";
    }

    private static string? Enumeration(
        ForEachStatementInfo info, Func<IMethodSymbol, string> method, Func<ITypeSymbol, string> typeIdentity)
    {
        // An unbound or dynamic loop calls nothing that could move.
        if (info.GetEnumeratorMethod is null)
            return null;

        string Called(IMethodSymbol? called) => called is null ? "" : method(called);
        var current = info.CurrentProperty is { } property
            ? typeIdentity(property.ContainingType) + "." + property.MetadataName + ":" + typeIdentity(property.Type)
            : "";
        var element = info.ElementType is { } type ? typeIdentity(type) : "";
        return "each[" + string.Join(";", method(info.GetEnumeratorMethod), Called(info.MoveNextMethod), current,
            Called(info.DisposeMethod), element, Called(info.ElementConversion.MethodSymbol),
            Called(info.CurrentConversion.MethodSymbol),
            info.MoveNextAwaitableInfo is { } moveNext ? Awaiting(moveNext, method) : null,
            info.DisposeAwaitableInfo is { } dispose ? Awaiting(dispose, method) : null) + "]";
    }

    private static string? Awaiting(AwaitExpressionInfo info, Func<IMethodSymbol, string> method) => Join(
    [
        info.GetAwaiterMethod is { } awaiter ? method(awaiter) : null,
        info.GetResultMethod is { } result ? method(result) : null,
    ]);

    private static string? Query(QueryClauseInfo info, Func<IMethodSymbol, string> method) => Join(
    [
        info.CastInfo.Symbol is IMethodSymbol cast ? method(cast) : null,
        info.OperationInfo.Symbol is IMethodSymbol operation ? method(operation) : null,
    ]);

    // `var (a, b)` has no operation of its own, so the whole pattern is read from its root.
    private static string? Pattern(
        IPatternOperation? pattern, Func<IMethodSymbol, string> method, Func<ITypeSymbol, string> typeIdentity) =>
        pattern is null ? null : Join(pattern.DescendantsAndSelf().OfType<IRecursivePatternOperation>()
            .Select(part => part.DeconstructSymbol switch
            {
                IMethodSymbol deconstruct => DeconstructIdentity(deconstruct, method, typeIdentity),
                ITypeSymbol => "ituple",
                _ => null,
            }).ToArray());

    // A collection expression of a type without a builder calls Add, which may be an extension. The semantic
    // model does not report that call. Where both sides can be written, each one is bound as written code at
    // the same position. Where a type has no written form (an anonymous type, a lambda's own delegate type)
    // or the call binds nothing static (a dynamic element), only an instance Add that is certain to apply is
    // accepted. Anything else is unreadable: which extension or constrained generic wins cannot be verified.
    private static string? Additions(
        SemanticModel model, CollectionExpressionSyntax collection, Func<IMethodSymbol, string> method,
        ref bool unreadable, CancellationToken ct)
    {
        var target = model.GetTypeInfo(collection, ct).ConvertedType;
        if (target is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable)
            target = nullable.TypeArguments[0];
        if (target is null || !CallsAdd(target))
            return null;

        var calls = new List<string?>();
        foreach (var element in collection.Elements)
        {
            var written = (element as ExpressionElementSyntax)?.Expression;
            var spread = element is SpreadElementSyntax spreadElement
                ? SpreadLoop(model, spreadElement)?.ElementType : null;
            if (written is null && spread is null)
                return Fail(ref unreadable);

            if (CanBeWritten(target) && (spread is null || CanBeWritten(spread)) &&
                Invoked(model, collection.SpanStart, DefaultValue(target), "Add",
                    written?.WithoutTrivia() ?? DefaultValue(spread!)) is { } added)
            {
                calls.Add(method(added));
                continue;
            }

            var certain = CertainInstanceAdds(model, collection.SpanStart, target, written, spread);
            if (certain.Length == 0)
                return Fail(ref unreadable);
            calls.Add(string.Join("|", certain.Select(method).Order(StringComparer.Ordinal)));
        }

        return Join(calls);
    }

    private static bool CanBeWritten(ITypeSymbol type) => type switch
    {
        IArrayTypeSymbol array => CanBeWritten(array.ElementType),
        IPointerTypeSymbol pointer => CanBeWritten(pointer.PointedAtType),
        INamedTypeSymbol named => (named.IsTupleType || named.CanBeReferencedByName) &&
            named.TypeArguments.All(CanBeWritten) &&
            (named.ContainingType is null || CanBeWritten(named.ContainingType)),
        _ => true,
    };

    // A certainly applicable instance method shuts every extension out, and the type declaring it does not
    // change with the caller's namespace.
    private static IMethodSymbol[] CertainInstanceAdds(
        SemanticModel model, int position, ITypeSymbol target, ExpressionSyntax? written, ITypeSymbol? spread)
    {
        var element = spread ?? model.GetTypeInfo(written!).Type;
        bool Certain(IMethodSymbol add)
        {
            if (add.IsStatic || add.ReducedFrom is not null || add.ContainingType?.IsExtension == true ||
                add.Parameters is not [{ RefKind: RefKind.None or RefKind.In } first, .. var rest] ||
                !rest.All(extra => extra.IsOptional || extra.IsParams))
            {
                return false;
            }

            if (!add.IsGenericMethod)
            {
                return written is not null
                    ? model.ClassifyConversion(written, first.Type).IsImplicit
                    : model.Compilation.ClassifyCommonConversion(spread!, first.Type).IsImplicit;
            }

            // Only `Add<T>(T)` with nothing to reject the inferred T.
            return add.TypeParameters is [
            {
                HasReferenceTypeConstraint: false, HasValueTypeConstraint: false,
                HasUnmanagedTypeConstraint: false, HasConstructorConstraint: false, ConstraintTypes.IsEmpty: true
            } only] &&
                SymbolEqualityComparer.Default.Equals(first.Type, only) &&
                element is { IsRefLikeType: false, TypeKind: not TypeKind.Pointer };
        }

        return model.LookupSymbols(position, target, "Add").OfType<IMethodSymbol>().Where(Certain).ToArray();
    }

    private static bool CallsAdd(ITypeSymbol type)
    {
        IEnumerable<INamedTypeSymbol> interfaces = type switch
        {
            INamedTypeSymbol { TypeKind: TypeKind.Class or TypeKind.Struct } named => named.AllInterfaces,
            ITypeParameterSymbol parameter => parameter.ConstraintTypes
                .SelectMany(constraint => constraint.AllInterfaces.Append(constraint as INamedTypeSymbol))
                .OfType<INamedTypeSymbol>(),
            _ => [],
        };
        return interfaces.Any(item => item.SpecialType == SpecialType.System_Collections_IEnumerable) &&
            !type.GetAttributes().Any(attribute => attribute.AttributeClass?.Name == "CollectionBuilderAttribute");
    }

    // `fixed` over anything but an array, a string or an address calls GetPinnableReference, which may be
    // an extension and is not reported by the semantic model either.
    private static string? Pinning(
        SemanticModel model, FixedStatementSyntax pin, Func<IMethodSymbol, string> method,
        ref bool unreadable, CancellationToken ct)
    {
        var calls = new List<string?>();
        foreach (var variable in pin.Declaration.Variables)
        {
            if (variable.Initializer?.Value is not { } value || value.IsKind(SyntaxKind.AddressOfExpression) ||
                model.GetTypeInfo(value, ct).Type is not { } type ||
                type is IArrayTypeSymbol or IPointerTypeSymbol || type.SpecialType == SpecialType.System_String)
            {
                continue;
            }

            var pinned = Invoked(model, pin.SpanStart,
                SyntaxFactory.ParenthesizedExpression(value.WithoutTrivia()), "GetPinnableReference", argument: null);
            if (pinned is null)
                return Fail(ref unreadable);
            calls.Add(method(pinned));
        }

        return Join(calls);
    }

    private static ExpressionSyntax DefaultValue(ITypeSymbol type) => SyntaxFactory.ParseExpression(
        "(default(" + type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat) + ")!)");

    private static IMethodSymbol? Invoked(
        SemanticModel model, int position, ExpressionSyntax receiver, string name, ExpressionSyntax? argument)
    {
        var call = SyntaxFactory.InvocationExpression(SyntaxFactory.MemberAccessExpression(
            SyntaxKind.SimpleMemberAccessExpression, receiver, SyntaxFactory.IdentifierName(name)));
        if (argument is not null)
            call = call.AddArgumentListArguments(SyntaxFactory.Argument(argument));
        return model.GetSpeculativeSymbolInfo(position, call, SpeculativeBindingOption.BindAsExpression).Symbol
            as IMethodSymbol;
    }
}
