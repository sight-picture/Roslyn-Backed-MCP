using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>What the enclosing syntax requires of an expression that a shared helper call would replace.</summary>
internal enum SharedExpressionUseSiteKind
{
    /// <summary>A plain value: a value-returning helper call can take its place.</summary>
    Eligible,

    /// <summary>
    /// The enclosing syntax needs a variable (assignment target, ref/out/in argument, mutated struct receiver), or takes
    /// one in a position not known to copy it.
    /// </summary>
    StorageRequired,

    /// <summary>The expression declares a variable that code outside it uses.</summary>
    DeclarationUsedOutside,

    /// <summary>
    /// The expression writes, or may write, a variable declared outside it, or such a variable can change
    /// between the point a helper would receive it by value and the point the expression reads it.
    /// </summary>
    WritesCapturedVariable,

    /// <summary>
    /// The occurrence is inside a lambda that is converted to an <c>Expression&lt;T&gt;</c> (including implicit query
    /// lambdas over <c>IQueryable</c>): a helper call would change the tree a provider receives.
    /// </summary>
    ExpressionTree,

    /// <summary>The occurrence, or the constant expression it belongs to, sits in a slot that only accepts a compile-time constant.</summary>
    ConstantRequired,
}

/// <summary>
/// Use-site check for <c>extract_shared_expression_to_helper_preview</c>: a generated helper call is a value, so an
/// occurrence whose enclosing syntax needs storage cannot be replaced by it, nor can one whose by-value copy of a
/// local or parameter could differ from the variable. Decided from the compiler's own binding of the occurrence, its parents and its
/// variables, for the example and for every candidate.
/// </summary>
internal static class SharedExpressionUseSite
{
    public static SharedExpressionUseSiteKind Classify(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        if (IsInExpressionTree(expression, model, ct)) return SharedExpressionUseSiteKind.ExpressionTree;
        if (RequiresStorage(expression, model, ct) || !IsValueOrCopied(expression, model, ct))
            return SharedExpressionUseSiteKind.StorageRequired;
        if (DeclaresVariableUsedOutside(expression, model, ct)) return SharedExpressionUseSiteKind.DeclarationUsedOutside;
        if (WritesCapturedVariable(expression, model, ct)) return SharedExpressionUseSiteKind.WritesCapturedVariable;
        return RequiresConstant(expression, model, ct) ? SharedExpressionUseSiteKind.ConstantRequired : SharedExpressionUseSiteKind.Eligible;
    }

    /// <summary>
    /// A constant occurrence is only replaceable where nothing above it needs the constant. Its enclosing constant
    /// expression (`6 * 7 + 1` around `6 * 7`) decides: ancestors merely losing constness is fine
    /// (`int x = 6 * 7 + 1;`), a constant-only slot is not.
    /// </summary>
    private static bool RequiresConstant(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        if (!model.GetConstantValue(expression, ct).HasValue) return false;

        SyntaxNode top = expression;
        while (top.Parent is ExpressionSyntax parent && model.GetConstantValue(parent, ct).HasValue) top = parent;

        return top.Parent switch
        {
            InterpolationAlignmentClauseSyntax => true,
            CaseSwitchLabelSyntax => true,
            ConstantPatternSyntax => true,
            RelationalPatternSyntax => true,
            GotoStatementSyntax { RawKind: (int)SyntaxKind.GotoCaseStatement } => true,
            AttributeArgumentSyntax => true,
            // Not listed, because they never reach this check: enum member values (an enum declaration is not a
            // type declaration, so the shared extraction never treats an occurrence in it as a candidate) and
            // fixed-size buffer lengths (the semantic model reports no constant for them, so their binding cannot
            // be proven equivalent and the extraction is refused by the binding check).
            EqualsValueClauseSyntax { Parent: ParameterSyntax } => true,
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator } =>
                model.GetDeclaredSymbol(declarator, ct) is ILocalSymbol { IsConst: true } or IFieldSymbol { IsConst: true },
            _ => false,
        };
    }

    private static bool IsInExpressionTree(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        var expressionType = model.Compilation.GetTypeByMetadataName("System.Linq.Expressions.Expression`1");
        if (expressionType is null) return false;

        var child = (SyntaxNode)expression;
        for (var parent = child.Parent; parent is not null; child = parent, parent = parent.Parent)
        {
            // A lambda nested in a tree is itself part of the tree, so every enclosing lambda counts.
            if (parent is AnonymousFunctionExpressionSyntax function &&
                IsExpressionTreeType(model.GetTypeInfo(function, ct).ConvertedType, expressionType))
            {
                return true;
            }

            // Query clauses have no lambda syntax: the compiler binds them to Queryable.* methods whose
            // parameters are Expression<>.
            if (IsQueryLambdaPart(parent, child) &&
                GetQueryMethod(parent, model, ct) is { } method &&
                method.Parameters.Any(parameter => IsExpressionTreeType(parameter.Type, expressionType)))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsExpressionTreeType(ITypeSymbol? type, INamedTypeSymbol expressionType) =>
        type is INamedTypeSymbol named && SymbolEqualityComparer.Default.Equals(named.OriginalDefinition, expressionType);

    /// <summary>True when <paramref name="child"/> is the part of query clause <paramref name="clause"/> that becomes a lambda body.</summary>
    private static bool IsQueryLambdaPart(SyntaxNode clause, SyntaxNode child) => clause switch
    {
        WhereClauseSyntax where => where.Condition == child,
        LetClauseSyntax let => let.Expression == child,
        OrderingSyntax ordering => ordering.Expression == child,
        SelectClauseSyntax select => select.Expression == child,
        GroupClauseSyntax group => group.GroupExpression == child || group.ByExpression == child,
        JoinClauseSyntax join => join.LeftExpression == child || join.RightExpression == child,
        // The first from clause is the query source; a later one becomes a SelectMany selector lambda.
        FromClauseSyntax { Parent: QueryBodySyntax } from => from.Expression == child,
        _ => false,
    };

    private static IMethodSymbol? GetQueryMethod(SyntaxNode clause, SemanticModel model, CancellationToken ct) => clause switch
    {
        QueryClauseSyntax queryClause => model.GetQueryClauseInfo(queryClause, ct).OperationInfo.Symbol as IMethodSymbol,
        SelectOrGroupClauseSyntax selectOrGroup => model.GetSymbolInfo(selectOrGroup, ct).Symbol as IMethodSymbol,
        OrderingSyntax ordering => model.GetSymbolInfo(ordering, ct).Symbol as IMethodSymbol,
        _ => null,
    };

    /// <summary>
    /// Whether the helper's return value can stand for <paramref name="expression"/>: it already is a value, or it is a
    /// variable in a position that copies it. The compiler takes the address of a variable without any keyword (an
    /// <c>in</c> argument or operator operand, a struct receiver), so positions not listed here are refused.
    /// </summary>
    private static bool IsValueOrCopied(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        if (IsValue(expression, model, ct)) return true;

        var variable = OutermostSameVariable(expression);
        var type = model.GetTypeInfo(variable, ct).Type;
        if (type is not null && ExtractMethodSafety.IsInlineArray(type)) return false;
        if (model.GetConversion(variable, ct) is { IsUserDefined: true, MethodSymbol.Parameters: [{ RefKind: not RefKind.None }] })
            return false;

        return variable.Parent switch
        {
            ArgumentSyntax argument => model.GetOperation(argument, ct) is IArgumentOperation { Parameter.RefKind: RefKind.None },
            BinaryExpressionSyntax binary => binary.Kind() is SyntaxKind.LogicalAndExpression
                or SyntaxKind.LogicalOrExpression or SyntaxKind.CoalesceExpression || IsBuiltInOperator(binary, model, ct),
            PrefixUnaryExpressionSyntax unary => IsBuiltInOperator(unary, model, ct),
            AssignmentExpressionSyntax assignment => assignment.Right == variable
                && (assignment.Kind() is SyntaxKind.SimpleAssignmentExpression or SyntaxKind.CoalesceAssignmentExpression
                    || IsBuiltInOperator(assignment, model, ct)),
            EqualsValueClauseSyntax { Parent: VariableDeclaratorSyntax declarator } =>
                model.GetDeclaredSymbol(declarator, ct) is ILocalSymbol,
            ReturnStatementSyntax or ArrowExpressionClauseSyntax => true,
            LambdaExpressionSyntax lambda => lambda.ExpressionBody == variable,
            MemberAccessExpressionSyntax member => member.Expression == variable && type is { IsReferenceType: true },
            ConditionalAccessExpressionSyntax access => access.Expression == variable && type is { IsReferenceType: true },
            _ => false,
        };
    }

    // Syntax that only ever produces a value. Anything else, including an unbound name, is treated as a variable.
    private static bool IsValue(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        while (expression is ParenthesizedExpressionSyntax or CheckedExpressionSyntax
            or PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.SuppressNullableWarningExpression })
        {
            expression = expression switch
            {
                ParenthesizedExpressionSyntax parenthesized => parenthesized.Expression,
                CheckedExpressionSyntax checkedExpression => checkedExpression.Expression,
                _ => ((PostfixUnaryExpressionSyntax)expression).Operand,
            };
        }

        if (model.GetConstantValue(expression, ct).HasValue) return true;

        return expression switch
        {
            LiteralExpressionSyntax or BinaryExpressionSyntax or IsPatternExpressionSyntax or RangeExpressionSyntax
                or CastExpressionSyntax or BaseObjectCreationExpressionSyntax or AnonymousObjectCreationExpressionSyntax
                or ArrayCreationExpressionSyntax or ImplicitArrayCreationExpressionSyntax or CollectionExpressionSyntax
                or TupleExpressionSyntax or WithExpressionSyntax or SwitchExpressionSyntax
                or InterpolatedStringExpressionSyntax or AnonymousFunctionExpressionSyntax or QueryExpressionSyntax
                or AwaitExpressionSyntax or TypeOfExpressionSyntax or SizeOfExpressionSyntax or DefaultExpressionSyntax
                or ConditionalAccessExpressionSyntax => true,
            PrefixUnaryExpressionSyntax unary => unary.Kind() is not (SyntaxKind.PreIncrementExpression
                or SyntaxKind.PreDecrementExpression or SyntaxKind.PointerIndirectionExpression),
            ConditionalExpressionSyntax conditional => conditional.WhenTrue is not RefExpressionSyntax,
            InvocationExpressionSyntax or MemberAccessExpressionSyntax or ElementAccessExpressionSyntax or SimpleNameSyntax =>
                model.GetSymbolInfo(expression, ct).Symbol
                    is IMethodSymbol { RefKind: RefKind.None } or IPropertySymbol { RefKind: RefKind.None },
            _ => false,
        };
    }

    private static bool IsBuiltInOperator(ExpressionSyntax operation, SemanticModel model, CancellationToken ct) =>
        model.GetSymbolInfo(operation, ct).Symbol is IMethodSymbol { MethodKind: MethodKind.BuiltinOperator };

    /// <summary>
    /// Every reference through which <paramref name="expression"/> reads a local, parameter or range variable declared
    /// outside it, in syntax order: what a helper has to receive. A <c>nameof</c> operand reads nothing.
    /// </summary>
    internal static IEnumerable<(IdentifierNameSyntax Name, ISymbol Symbol)> CapturedUses(
        ExpressionSyntax expression, SemanticModel model, CancellationToken ct) =>
        OuterVariableUses(expression, model, ct)
            .Where(use => EnclosingNameOf(use.Name, expression, model, ct) is null);

    /// <summary>
    /// <paramref name="expression"/> with each <c>nameof</c> over an outer variable outside
    /// <paramref name="captures"/> replaced by its constant: a helper has no such variable to name.
    /// </summary>
    internal static ExpressionSyntax FoldUncapturedNameOf(
        ExpressionSyntax expression, SemanticModel model, IEnumerable<ISymbol> captures, CancellationToken ct)
    {
        var received = captures.ToHashSet(SymbolEqualityComparer.Default);
        var folded = OuterVariableUses(expression, model, ct)
            .Where(use => !received.Contains(use.Symbol))
            .Select(use => EnclosingNameOf(use.Name, expression, model, ct))
            .OfType<InvocationExpressionSyntax>()
            .ToHashSet();

        return folded.Count == 0
            ? expression
            : expression.ReplaceNodes(folded, (original, _) => SyntaxFactory.LiteralExpression(
                SyntaxKind.StringLiteralExpression,
                SyntaxFactory.Literal((string)model.GetConstantValue(original, ct).Value!)));
    }

    /// <summary>References in <paramref name="expression"/> to variables declared outside it, evaluated or not.</summary>
    internal static IEnumerable<(IdentifierNameSyntax Name, ISymbol Symbol)> OuterVariableUses(
        ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        foreach (var name in expression.DescendantNodesAndSelf().OfType<IdentifierNameSyntax>())
        {
            // `M(value: 1)` names a parameter of the called method, which is no variable here.
            if (name.Parent is NameColonSyntax) continue;
            if (model.GetSymbolInfo(name, ct).Symbol is { } symbol
                && symbol is ILocalSymbol or IParameterSymbol { IsThis: false } or IRangeVariableSymbol
                && !IsDeclaredWithin(symbol, expression))
            {
                yield return (name, symbol);
            }
        }
    }

    private static InvocationExpressionSyntax? EnclosingNameOf(
        SyntaxNode name, ExpressionSyntax expression, SemanticModel model, CancellationToken ct) =>
        name.Ancestors().TakeWhile(node => node != expression.Parent)
            .OfType<InvocationExpressionSyntax>()
            .FirstOrDefault(invocation => model.GetOperation(invocation, ct) is INameOfOperation);

    private static bool IsDeclaredWithin(ISymbol symbol, ExpressionSyntax expression) =>
        symbol.DeclaringSyntaxReferences.Any(declaration =>
            declaration.SyntaxTree == expression.SyntaxTree && expression.Span.Contains(declaration.Span));

    // Only a designation (`out var`, a pattern, a deconstruction) declares a variable that outlives its expression.
    private static bool DeclaresVariableUsedOutside(
        ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        var declared = expression.DescendantNodes().OfType<SingleVariableDesignationSyntax>()
            .Select(designation => designation.Identifier.ValueText)
            .ToHashSet(StringComparer.Ordinal);
        if (declared.Count == 0) return false;

        return expression.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault() is { } member
            && member.DescendantNodes().OfType<IdentifierNameSyntax>().Any(name =>
                declared.Contains(name.Identifier.ValueText)
                && !expression.Span.Contains(name.Span)
                && model.GetSymbolInfo(name, ct).Symbol is ILocalSymbol local
                && IsDeclaredWithin(local, expression));
    }

    /// <summary>
    /// Whether <paramref name="expression"/> writes a variable declared outside it, or could see such a
    /// variable differ from the copy a helper receives. Data flow misses writes through type-parameter values and some
    /// member paths, so <see cref="ExtractMethodSafety.Mutation"/> is asked too.
    /// </summary>
    private static bool WritesCapturedVariable(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        var captured = CapturedUses(expression, model, ct).ToList();
        if (captured.Count == 0) return false;

        var analysis = model.AnalyzeDataFlow(expression);
        if (analysis is not { Succeeded: true }
            || captured.Any(use => analysis.WrittenInside.Contains(use.Symbol, SymbolEqualityComparer.Default)
                || ExtractMethodSafety.Mutation(use.Name, model, ct).Writes))
        {
            return true;
        }

        var member = expression.Ancestors().OfType<MemberDeclarationSyntax>().FirstOrDefault();
        if (member is null) return false;
        bool Shared(ISymbol variable) => ExtractMethodSafety.SharesStorage(model, member, variable, ct);

        // A closure inside the expression would keep the helper's copy after the call returns, so neither the copy nor
        // the original may ever change.
        if (captured.Any(use => IsInsideClosure(use.Name, expression)
                && (Shared(use.Symbol) || !ExtractMethodSafety.IsNeverWritten(model, member, use.Symbol, ct))))
        {
            return true;
        }

        // The helper receives each value before the expression runs. Unless nothing can run or write during it, a
        // shared variable can change between that copy and the read.
        return !IsInert(model.GetOperation(expression, ct)) && captured.Any(use => Shared(use.Symbol));
    }

    private static bool IsInsideClosure(SyntaxNode name, ExpressionSyntax occurrence) =>
        name.Ancestors().TakeWhile(node => node != occurrence.Parent)
            .Any(node => node is AnonymousFunctionExpressionSyntax or QueryExpressionSyntax);

    // Only constants, variable reads and built-in operators over scalars run no user code and write nothing. Every
    // other operation, known or not, counts as running code.
    private static bool IsInert(IOperation? operation) => operation switch
    {
        null => false,
        { ConstantValue.HasValue: true } => true,
        ILocalReferenceOperation or IParameterReferenceOperation => true,
        IUnaryOperation { OperatorMethod: null } unary => IsScalar(unary.Type) && IsInertScalar(unary.Operand),
        IBinaryOperation { OperatorMethod: null } binary =>
            IsScalar(binary.Type) && IsInertScalar(binary.LeftOperand) && IsInertScalar(binary.RightOperand),
        IConversionOperation { OperatorMethod: null } conversion =>
            IsScalar(conversion.Type) && IsInertScalar(conversion.Operand),
        _ => false,
    };

    private static bool IsInertScalar(IOperation operand) =>
        operand.ConstantValue.HasValue || (IsScalar(operand.Type) && IsInert(operand));

    private static bool IsScalar(ITypeSymbol? type) => type switch
    {
        INamedTypeSymbol
        {
            OriginalDefinition.SpecialType: SpecialType.System_Nullable_T, TypeArguments: [var underlying],
        } => IsScalar(underlying),
        { TypeKind: TypeKind.Enum } => true,
        _ => type?.SpecialType is >= SpecialType.System_Boolean and <= SpecialType.System_UIntPtr,
    };

    /// <summary>
    /// The outermost expression that still denotes the same variable as <paramref name="expression"/>: parentheses,
    /// <c>!</c>, <c>checked</c> and <c>unchecked</c> keep it.
    /// </summary>
    internal static ExpressionSyntax OutermostSameVariable(ExpressionSyntax expression)
    {
        while (expression.Parent is ExpressionSyntax parent && parent.Kind() is SyntaxKind.ParenthesizedExpression
            or SyntaxKind.SuppressNullableWarningExpression or SyntaxKind.CheckedExpression or SyntaxKind.UncheckedExpression)
        {
            expression = parent;
        }

        return expression;
    }

    internal static bool RequiresStorage(ExpressionSyntax expression, SemanticModel model, CancellationToken ct)
    {
        var child = (SyntaxNode)OutermostSameVariable(expression);

        switch (child.Parent)
        {
            case AssignmentExpressionSyntax assignment when assignment.Left == child:
            case PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PreIncrementExpression or (int)SyntaxKind.PreDecrementExpression or (int)SyntaxKind.AddressOfExpression }:
            case PostfixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PostIncrementExpression or (int)SyntaxKind.PostDecrementExpression }:
            case RefExpressionSyntax:
                return true;
            // An explicit ref/out/in keyword needs a variable; an argument for an in or ref readonly parameter written
            // without the keyword takes a value and stays eligible.
            case ArgumentSyntax { RefKindKeyword.RawKind: (int)SyntaxKind.RefKeyword or (int)SyntaxKind.OutKeyword or (int)SyntaxKind.InKeyword }:
                return true;
            case ArgumentSyntax { Parent: TupleExpressionSyntax tuple }:
                return IsDeconstructionTarget(tuple);
            case MemberAccessExpressionSyntax member when member.Expression == child:
                // A struct variable that a mutating member reaches: the helper would hand back a copy. Deliberately
                // refused for every non-readonly struct member, even when it happens not to mutate.
                return IsStructVariable(model.GetOperation(expression, ct)) && RequiresStorageThroughMember(member, model, ct);
            default:
                return false;
        }
    }

    private static bool RequiresStorageThroughMember(MemberAccessExpressionSyntax member, SemanticModel model, CancellationToken ct)
    {
        if (member.Parent is InvocationExpressionSyntax invocation && invocation.Expression == member)
        {
            return model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol { ContainingType.IsValueType: true } method &&
                !method.IsReadOnly && !method.ContainingType.IsReadOnly;
        }

        // `receiver.Field = value`, `receiver.Property++`, `ref receiver.Field` and the like.
        return RequiresStorage(member, model, ct);
    }

    private static bool IsDeconstructionTarget(TupleExpressionSyntax tuple)
    {
        SyntaxNode node = tuple;
        while (node.Parent is ArgumentSyntax { Parent: TupleExpressionSyntax outer }) node = outer;
        return node.Parent switch
        {
            AssignmentExpressionSyntax assignment => assignment.Left == node,
            ForEachVariableStatementSyntax forEach => forEach.Variable == node,
            _ => false,
        };
    }

    private static bool IsStructVariable(IOperation? operation) =>
        operation is { Type.IsValueType: true } && operation switch
        {
            IFieldReferenceOperation field => !field.Field.IsReadOnly && !field.Field.IsConst,
            ILocalReferenceOperation local => !local.Local.IsConst,
            IParameterReferenceOperation => true,
            IArrayElementReferenceOperation => true,
            IPropertyReferenceOperation property => property.Property.RefKind == RefKind.Ref,
            IInvocationOperation invocation => invocation.TargetMethod.RefKind == RefKind.Ref,
            _ => false,
        };
}
