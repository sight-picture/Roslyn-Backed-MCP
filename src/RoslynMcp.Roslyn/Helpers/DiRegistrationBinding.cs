using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcp.Roslyn.Helpers;

internal enum DiRegistrationCallStyle
{
    InstanceOrExtension,
    ExplicitStatic,
    BareStatic,
}

internal sealed record SplitRegistrationMatch(
    ExpressionStatementSyntax? Statement,
    InvocationExpressionSyntax Invocation,
    SemanticModel? Model,
    string Lifetime,
    bool IsTryAdd,
    bool IsServiceDescriptor,
    bool IsKeyed,
    bool IsHostedService,
    string RootReceiverText,
    DiRegistrationCallStyle CallStyle,
    string? StaticTargetText,
    bool HasRepeatableReceiver,
    bool HasExtraArguments)
{
    public int Line => Invocation.GetLocation().GetLineSpan().StartLinePosition.Line + 1;

    // Without a statement list around it (a braceless `if`), inserted statements would escape.
    public bool HasStatementListParent =>
        Statement?.Parent is BlockSyntax or SwitchSectionSyntax or GlobalStatementSyntax;

    public bool IsRewritable =>
        !IsTryAdd &&
        !IsServiceDescriptor &&
        !IsKeyed &&
        !IsHostedService &&
        HasStatementListParent &&
        HasRepeatableReceiver;
}

internal static class DiRegistrationBinding
{
    public static INamedTypeSymbol? ResolveServiceCollectionType(Compilation compilation) =>
        compilation.SourceModule.ReferencedAssemblySymbols
            .FirstOrDefault(assembly => string.Equals(
                assembly.Identity.Name,
                "Microsoft.Extensions.DependencyInjection.Abstractions",
                StringComparison.Ordinal))
            ?.GetTypeByMetadataName("Microsoft.Extensions.DependencyInjection.IServiceCollection");

    public static bool IsOrImplementsServiceCollection(ITypeSymbol? type, INamedTypeSymbol serviceCollectionType) =>
        type is not null &&
        (SymbolEqualityComparer.Default.Equals(type, serviceCollectionType) ||
         type.AllInterfaces.Any(candidate => SymbolEqualityComparer.Default.Equals(candidate, serviceCollectionType)));

    public static bool IsServiceCollectionMethod(
        IMethodSymbol method,
        INamedTypeSymbol serviceCollectionType,
        out bool isExplicitStaticCall)
    {
        isExplicitStaticCall = method.IsStatic && method.ReducedFrom is null;
        var receiverType = isExplicitStaticCall
            ? method.Parameters.FirstOrDefault()?.Type
            : method.ReceiverType;
        return IsOrImplementsServiceCollection(receiverType, serviceCollectionType);
    }

    public static bool HasCompatibleTwoTypeParameterOverload(
        IMethodSymbol method,
        INamedTypeSymbol implementationSymbol)
    {
        var unreduced = (method.ReducedFrom ?? method).OriginalDefinition;
        if (unreduced.Arity != 1 || unreduced.ContainingType is null)
            return false;

        var sourceTypeParam = unreduced.TypeParameters[0];
        foreach (var candidate in unreduced.ContainingType.GetMembers(unreduced.Name).OfType<IMethodSymbol>())
        {
            if (candidate.Arity != 2 ||
                candidate.IsStatic != unreduced.IsStatic ||
                candidate.Parameters.Length != unreduced.Parameters.Length)
            {
                continue;
            }

            var implParam = candidate.TypeParameters[1];
            if (implParam.HasReferenceTypeConstraint && !implementationSymbol.IsReferenceType)
                continue;
            if (implParam.HasValueTypeConstraint && !implementationSymbol.IsValueType)
                continue;

            var parametersMatch = true;
            for (var i = 0; i < unreduced.Parameters.Length; i++)
            {
                if (!AreParameterTypesCompatible(
                        unreduced.Parameters[i].Type,
                        candidate.Parameters[i].Type,
                        sourceTypeParam,
                        implParam))
                {
                    parametersMatch = false;
                    break;
                }
            }

            if (parametersMatch)
                return true;
        }

        return false;
    }

    public static async Task<IReadOnlyList<TextChange>> CollectSingleTypeInterfaceWireChangesAsync(
        IReadOnlyList<Document> documents,
        INamedTypeSymbol implementationSymbol,
        INamedTypeSymbol interfaceSymbol,
        CancellationToken ct)
    {
        // The definition's name; each registration supplies its own type arguments.
        var qualifiedInterfaceName = interfaceSymbol.ToDisplayString(
            SymbolDisplayFormat.FullyQualifiedFormat.WithGenericsOptions(SymbolDisplayGenericsOptions.None));
        var argumentFormat = SymbolDisplayFormat.FullyQualifiedFormat
            .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);
        var typeParameters = InterfaceTypeParameters.Of(implementationSymbol, interfaceSymbol);
        var changesBySpanStart = new SortedDictionary<int, TextChange>();
        foreach (var document in documents)
        {
            ct.ThrowIfCancellationRequested();
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            if (root is null) continue;

            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            if (model is null) continue;

            var serviceCollectionType = ResolveServiceCollectionType(model.Compilation);
            if (serviceCollectionType is null) continue;

            foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                var genericName = ExtractInvokedGenericName(invocation);
                if (genericName is null || genericName.TypeArgumentList.Arguments.Count != 1)
                    continue;

                if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method ||
                    method.Arity != 1 ||
                    !IsServiceCollectionMethod(method, serviceCollectionType, out _) ||
                    !IsInterfaceWireSupportedMethod(method.Name))
                {
                    continue;
                }

                var implArg = genericName.TypeArgumentList.Arguments[0];
                var argType = model.GetTypeInfo(implArg, ct).Type;
                if (argType is not INamedTypeSymbol registered || !GeneratedInterfaceReference.IsSame(registered, implementationSymbol))
                    continue;

                if (!HasCompatibleTwoTypeParameterOverload(method, implementationSymbol))
                    continue;

                var arguments = typeParameters.Arity == 0
                    ? string.Empty
                    : "<" + string.Join(", ", typeParameters.ArgumentsFor(registered).Select(type => type.ToDisplayString(argumentFormat))) + ">";
                changesBySpanStart.TryAdd(
                    implArg.SpanStart,
                    new TextChange(new TextSpan(implArg.SpanStart, 0), $"{qualifiedInterfaceName}{arguments}, "));
            }
        }

        return changesBySpanStart.Values.ToArray();
    }

    public static bool ContainsUnmappedGenericRegistrationSyntax(string content, string shortTypeName)
    {
        var tree = CSharpSyntaxTree.ParseText(content);
        var root = tree.GetRoot();
        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var genericName = ExtractInvokedGenericName(invocation);
            if (genericName is null || genericName.TypeArgumentList.Arguments.Count != 1)
                continue;

            if (!IsInterfaceWireSupportedMethod(genericName.Identifier.ValueText))
                continue;

            var argShortName = ShortTypeName(genericName.TypeArgumentList.Arguments[0].ToString());
            if (string.Equals(argShortName, shortTypeName, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static async Task<IReadOnlyList<SplitRegistrationMatch>> FindSplitRegistrationMatchesAsync(
        IReadOnlyList<Document> documents,
        string? sourceIdentity,
        CancellationToken ct)
    {
        var bySpanStart = new SortedDictionary<int, SplitRegistrationMatch>();
        foreach (var document in documents)
        {
            ct.ThrowIfCancellationRequested();
            var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
            if (root is null) continue;

            var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
            foreach (var match in FindSplitRegistrationMatches(root, model, sourceIdentity, ct))
            {
                bySpanStart.TryAdd(match.Invocation.SpanStart, match);
            }
        }

        return bySpanStart.Values.ToArray();
    }

    public static IReadOnlyList<SplitRegistrationMatch> FindSplitRegistrationMatches(
        SyntaxNode root,
        SemanticModel? model,
        string? sourceIdentity,
        CancellationToken ct)
    {
        var serviceCollectionType = model is not null ? ResolveServiceCollectionType(model.Compilation) : null;
        var matches = new List<SplitRegistrationMatch>();

        foreach (var invocation in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            ct.ThrowIfCancellationRequested();

            if (!TryClassifySplitRegistration(invocation, model, serviceCollectionType, ct, out var info))
                continue;

            if (sourceIdentity is not null &&
                !MatchesSourceType(invocation, info.GenericName, info.PayloadArguments, model, sourceIdentity, ct))
            {
                continue;
            }

            var statement = FindContainingExpressionStatement(invocation);
            var (rootReceiverText, hasRepeatableReceiver) = ExtractRootReceiver(
                info.ReceiverExpression,
                model,
                serviceCollectionType,
                ct);
            var hasExtraArguments = HasExtraPayloadArguments(info.PayloadArguments);

            matches.Add(new SplitRegistrationMatch(
                statement,
                invocation,
                model,
                info.Lifetime,
                info.IsTryAdd,
                info.IsServiceDescriptor,
                info.IsKeyed,
                info.IsHostedService,
                rootReceiverText,
                info.CallStyle,
                info.StaticTargetText,
                hasRepeatableReceiver,
                hasExtraArguments));
        }

        return matches;
    }

    public static string TypeIdentity(string typeName)
    {
        var identity = new StringBuilder();
        var depth = 0;
        var nested = 0;
        var arity = 0;
        foreach (var character in typeName)
        {
            if (character == '<' && depth++ == 0)
                arity = 1;
            else if (character == '>' && --depth == 0)
                identity.Append('`').Append(arity);
            else if (depth == 0)
                identity.Append(character);
            else if (character is '(' or '[')
                nested++;
            else if (character is ')' or ']')
                nested--;
            else if (character == ',' && depth == 1 && nested == 0)
                arity++;
        }

        return identity.ToString();
    }

    internal static GenericNameSyntax? ExtractInvokedGenericName(InvocationExpressionSyntax invocation) =>
        invocation.Expression switch
        {
            MemberAccessExpressionSyntax { Name: GenericNameSyntax generic } => generic,
            MemberBindingExpressionSyntax { Name: GenericNameSyntax generic } => generic,
            GenericNameSyntax generic => generic,
            _ => null,
        };

    internal static bool IsInterfaceWireSupportedMethod(string methodName) => methodName is
        "AddSingleton" or "AddScoped" or "AddTransient" or
        "AddKeyedSingleton" or "AddKeyedScoped" or "AddKeyedTransient" or
        "TryAddSingleton" or "TryAddScoped" or "TryAddTransient" or
        "TryAddKeyedSingleton" or "TryAddKeyedScoped" or "TryAddKeyedTransient";

    private static bool AreParameterTypesCompatible(
        ITypeSymbol expected,
        ITypeSymbol candidate,
        ITypeParameterSymbol sourceTypeParam,
        ITypeParameterSymbol targetImplTypeParam)
    {
        if (SymbolEqualityComparer.Default.Equals(expected, sourceTypeParam))
            return SymbolEqualityComparer.Default.Equals(candidate, targetImplTypeParam);

        if (expected is INamedTypeSymbol expectedNamed && candidate is INamedTypeSymbol candidateNamed)
        {
            if (!SymbolEqualityComparer.Default.Equals(expectedNamed.OriginalDefinition, candidateNamed.OriginalDefinition) ||
                expectedNamed.TypeArguments.Length != candidateNamed.TypeArguments.Length)
            {
                return false;
            }

            for (var i = 0; i < expectedNamed.TypeArguments.Length; i++)
            {
                if (!AreParameterTypesCompatible(
                        expectedNamed.TypeArguments[i],
                        candidateNamed.TypeArguments[i],
                        sourceTypeParam,
                        targetImplTypeParam))
                {
                    return false;
                }
            }

            return true;
        }

        if (expected is IArrayTypeSymbol expectedArray && candidate is IArrayTypeSymbol candidateArray)
        {
            return expectedArray.Rank == candidateArray.Rank &&
                   AreParameterTypesCompatible(
                       expectedArray.ElementType,
                       candidateArray.ElementType,
                       sourceTypeParam,
                       targetImplTypeParam);
        }

        return SymbolEqualityComparer.Default.Equals(expected, candidate);
    }

    private static string ShortTypeName(string typeName)
    {
        var tickIndex = typeName.IndexOf('<');
        var trimmed = (tickIndex >= 0 ? typeName[..tickIndex] : typeName).Trim();
        var lastDot = trimmed.LastIndexOf('.');
        var lastColon = trimmed.LastIndexOf(':');
        var sep = Math.Max(lastDot, lastColon);
        return sep >= 0 ? trimmed[(sep + 1)..].Trim() : trimmed;
    }

    private readonly record struct ClassifiedRegistration(
        string Lifetime,
        bool IsTryAdd,
        bool IsServiceDescriptor,
        bool IsKeyed,
        bool IsHostedService,
        GenericNameSyntax? GenericName,
        ExpressionSyntax? ReceiverExpression,
        DiRegistrationCallStyle CallStyle,
        string? StaticTargetText,
        ImmutableArray<ArgumentSyntax> PayloadArguments);

    private static bool TryClassifySplitRegistration(
        InvocationExpressionSyntax invocation,
        SemanticModel? model,
        INamedTypeSymbol? serviceCollectionType,
        CancellationToken ct,
        out ClassifiedRegistration classified)
    {
        classified = default;

        var simpleName = invocation.Expression switch
        {
            MemberAccessExpressionSyntax { Name: SimpleNameSyntax name } => name,
            MemberBindingExpressionSyntax { Name: SimpleNameSyntax name } => name,
            SimpleNameSyntax name => name,
            _ => null,
        };
        if (simpleName is null)
            return false;

        var methodName = simpleName.Identifier.ValueText;
        var genericName = simpleName as GenericNameSyntax;
        var allArgs = invocation.ArgumentList.Arguments;

        if (model is not null && serviceCollectionType is not null)
        {
            if (model.GetSymbolInfo(invocation, ct).Symbol is not IMethodSymbol method)
                return false;

            var isServiceCollectionMethod = IsServiceCollectionMethod(method, serviceCollectionType, out var isExplicitStatic);
            if (!isServiceCollectionMethod)
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax { Expression: var directReceiver } ||
                    !IsOrImplementsServiceCollection(model.GetTypeInfo(directReceiver, ct).Type, serviceCollectionType))
                {
                    return false;
                }

                isExplicitStatic = false;
            }

            if (!TryClassifyMethodName(methodName, allArgs, model, ct,
                    out var lifetime, out var isTryAdd, out var isDescriptor, out var isKeyed, out var isHosted))
            {
                return false;
            }

            var payloadArgs = allArgs;
            ExpressionSyntax? receiverExpr = null;
            DiRegistrationCallStyle callStyle;
            string? staticTarget = null;

            if (isExplicitStatic)
            {
                if (model.GetOperation(invocation, ct) is IInvocationOperation operation && method.Parameters.Length > 0)
                {
                    var receiverParam = method.Parameters[0];
                    var receiverOp = operation.Arguments.FirstOrDefault(arg =>
                        SymbolEqualityComparer.Default.Equals(arg.Parameter, receiverParam));
                    receiverExpr = (receiverOp?.Syntax as ArgumentSyntax)?.Expression ?? allArgs.FirstOrDefault()?.Expression;
                    payloadArgs = [.. operation.Arguments
                        .Where(arg => !SymbolEqualityComparer.Default.Equals(arg.Parameter, receiverParam))
                        .OrderBy(arg => arg.Parameter?.Ordinal)
                        .Select(arg => arg.Syntax)
                        .OfType<ArgumentSyntax>()];
                }
                else
                {
                    receiverExpr = allArgs.FirstOrDefault()?.Expression;
                    payloadArgs = allArgs.Count > 1 ? [.. allArgs.Skip(1)] : [];
                }

                if (invocation.Expression is MemberAccessExpressionSyntax staticMember)
                {
                    callStyle = DiRegistrationCallStyle.ExplicitStatic;
                    staticTarget = staticMember.Expression.ToString();
                }
                else
                {
                    callStyle = DiRegistrationCallStyle.BareStatic;
                }
            }
            else
            {
                receiverExpr = (invocation.Expression as MemberAccessExpressionSyntax)?.Expression;
                callStyle = DiRegistrationCallStyle.InstanceOrExtension;
            }

            classified = new ClassifiedRegistration(
                lifetime, isTryAdd, isDescriptor, isKeyed, isHosted,
                genericName, receiverExpr, callStyle, staticTarget, [.. payloadArgs]);
            return true;
        }

        // Syntactic fallback (loose hostRegistrationFile or MS.DI unreferenced):
        // strictly DI-named methods and explicit ServiceDescriptor-argument Add/Insert/Replace/TryAdd.
        if (!TryClassifyMethodName(methodName, allArgs, model: null, ct,
                out var fallbackLifetime, out var fallbackTryAdd, out var fallbackDescriptor,
                out var fallbackKeyed, out var fallbackHosted))
        {
            return false;
        }

        var fallbackExplicitStatic = invocation.Expression is SimpleNameSyntax ||
            (invocation.Expression is MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: var targetName } } &&
             targetName is "ServiceCollectionServiceExtensions" or "ServiceCollectionDescriptorExtensions");

        ExpressionSyntax? fallbackReceiver;
        DiRegistrationCallStyle fallbackStyle;
        string? fallbackStaticTarget = null;
        ImmutableArray<ArgumentSyntax> fallbackPayload;

        if (fallbackExplicitStatic)
        {
            fallbackReceiver = allArgs.FirstOrDefault()?.Expression;
            fallbackPayload = allArgs.Count > 1 ? [.. allArgs.Skip(1)] : [];
            if (invocation.Expression is MemberAccessExpressionSyntax staticMember)
            {
                fallbackStyle = DiRegistrationCallStyle.ExplicitStatic;
                fallbackStaticTarget = staticMember.Expression.ToString();
            }
            else
            {
                fallbackStyle = DiRegistrationCallStyle.BareStatic;
            }
        }
        else
        {
            fallbackReceiver = (invocation.Expression as MemberAccessExpressionSyntax)?.Expression;
            fallbackPayload = [.. allArgs];
            fallbackStyle = DiRegistrationCallStyle.InstanceOrExtension;
        }

        classified = new ClassifiedRegistration(
            fallbackLifetime, fallbackTryAdd, fallbackDescriptor, fallbackKeyed, fallbackHosted,
            genericName, fallbackReceiver, fallbackStyle, fallbackStaticTarget, fallbackPayload);
        return true;
    }

    private static bool TryClassifyMethodName(
        string methodName,
        SeparatedSyntaxList<ArgumentSyntax> allArgs,
        SemanticModel? model,
        CancellationToken ct,
        out string lifetime,
        out bool isTryAdd,
        out bool isServiceDescriptor,
        out bool isKeyed,
        out bool isHostedService)
    {
        lifetime = string.Empty;
        isTryAdd = false;
        isServiceDescriptor = false;
        isKeyed = false;
        isHostedService = false;

        switch (methodName)
        {
            case "AddTransient" or "AddScoped" or "AddSingleton":
                lifetime = methodName[3..];
                return true;
            case "TryAddTransient" or "TryAddScoped" or "TryAddSingleton":
                lifetime = methodName[6..];
                isTryAdd = true;
                return true;
            case "AddKeyedTransient" or "AddKeyedScoped" or "AddKeyedSingleton":
                lifetime = methodName[8..];
                isKeyed = true;
                return true;
            case "TryAddKeyedTransient" or "TryAddKeyedScoped" or "TryAddKeyedSingleton":
                lifetime = methodName[11..];
                isTryAdd = true;
                isKeyed = true;
                return true;
            case "AddHostedService":
                lifetime = "Singleton";
                isHostedService = true;
                return true;
            case "TryAddEnumerable":
                lifetime = "Enumerable";
                isTryAdd = true;
                isServiceDescriptor = true;
                return true;
            case "Add" or "Insert" or "Replace" or "TryAdd":
                if (!HasServiceDescriptorArgument(allArgs, model, ct))
                    return false;
                lifetime = "Descriptor";
                isTryAdd = methodName == "TryAdd";
                isServiceDescriptor = true;
                return true;
            default:
                return false;
        }
    }

    private static bool HasServiceDescriptorArgument(
        SeparatedSyntaxList<ArgumentSyntax> args,
        SemanticModel? model,
        CancellationToken ct)
    {
        foreach (var arg in args)
        {
            if (model is not null)
            {
                var type = model.GetTypeInfo(arg.Expression, ct).Type;
                if (type is not null && IsServiceDescriptorType(type))
                    return true;
            }
            else if (LooksLikeServiceDescriptorExpression(arg.Expression))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsServiceDescriptorType(ITypeSymbol type) =>
        type.Name == "ServiceDescriptor" &&
        type.ContainingNamespace?.ToDisplayString() == "Microsoft.Extensions.DependencyInjection";

    private static bool LooksLikeServiceDescriptorExpression(ExpressionSyntax expr) => expr switch
    {
        ObjectCreationExpressionSyntax obj => ShortTypeName(obj.Type.ToString()) == "ServiceDescriptor",
        InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Expression: IdentifierNameSyntax { Identifier.ValueText: "ServiceDescriptor" } } } => true,
        _ => false,
    };

    private static bool MatchesSourceType(
        InvocationExpressionSyntax invocation,
        GenericNameSyntax? genericName,
        ImmutableArray<ArgumentSyntax> payloadArgs,
        SemanticModel? model,
        string sourceIdentity,
        CancellationToken ct)
    {
        if (genericName is not null &&
            genericName.TypeArgumentList.Arguments.Any(arg => NamesSourceType(arg, model, sourceIdentity, ct)))
        {
            return true;
        }

        foreach (var arg in payloadArgs)
        {
            if (ExpressionMatchesSourceType(arg.Expression, model, sourceIdentity, ct))
                return true;
        }

        return false;
    }

    private static bool ExpressionMatchesSourceType(
        ExpressionSyntax expr,
        SemanticModel? model,
        string sourceIdentity,
        CancellationToken ct)
    {
        switch (expr)
        {
            case TypeOfExpressionSyntax typeOfExpr:
                return NamesSourceType(typeOfExpr.Type, model, sourceIdentity, ct);

            case AnonymousFunctionExpressionSyntax lambda:
                return lambda.DescendantNodes().OfType<ObjectCreationExpressionSyntax>()
                    .Any(creation => NamesSourceType(creation.Type, model, sourceIdentity, ct));

            case ObjectCreationExpressionSyntax creation when LooksLikeServiceDescriptorExpression(creation) ||
                (model is not null && model.GetTypeInfo(creation, ct).Type is { } t && IsServiceDescriptorType(t)):
                return creation.ArgumentList?.Arguments.Any(arg =>
                    ExpressionMatchesSourceType(arg.Expression, model, sourceIdentity, ct)) == true;

            case InvocationExpressionSyntax descriptorCall when LooksLikeServiceDescriptorExpression(descriptorCall) ||
                (model is not null && model.GetTypeInfo(descriptorCall, ct).Type is { } t && IsServiceDescriptorType(t)):
                if (descriptorCall.Expression is MemberAccessExpressionSyntax { Name: GenericNameSyntax descriptorGeneric } &&
                    descriptorGeneric.TypeArgumentList.Arguments.Any(arg => NamesSourceType(arg, model, sourceIdentity, ct)))
                {
                    return true;
                }

                return descriptorCall.ArgumentList.Arguments.Any(arg =>
                    ExpressionMatchesSourceType(arg.Expression, model, sourceIdentity, ct));

            default:
                return false;
        }
    }

    private static bool NamesSourceType(TypeSyntax argument, SemanticModel? model, string sourceIdentity, CancellationToken ct)
    {
        if (model?.GetTypeInfo(argument, ct).Type is { } type and not IErrorTypeSymbol)
            return TypeIdentity(type.ToDisplayString()) == sourceIdentity;

        if (model?.GetSymbolInfo(argument, ct).Symbol is INamedTypeSymbol symbol)
            return TypeIdentity(symbol.ToDisplayString()) == sourceIdentity;

        // Unbound (no workspace document, or an unresolved name): compare the last segment and its arity.
        var simpleName = argument switch
        {
            QualifiedNameSyntax qualified => qualified.Right,
            AliasQualifiedNameSyntax aliased => aliased.Name,
            SimpleNameSyntax simple => simple,
            _ => null,
        };
        if (simpleName is null)
            return false;

        var identity = simpleName is GenericNameSyntax generic
            ? $"{generic.Identifier.ValueText}`{generic.TypeArgumentList.Arguments.Count}"
            : simpleName.Identifier.ValueText;
        return identity == sourceIdentity[(sourceIdentity.LastIndexOf('.') + 1)..];
    }

    private static ExpressionStatementSyntax? FindContainingExpressionStatement(InvocationExpressionSyntax invocation)
    {
        SyntaxNode current = invocation;
        while (current.Parent is MemberAccessExpressionSyntax member &&
               member.Expression == current &&
               member.Parent is InvocationExpressionSyntax outer)
        {
            current = outer;
        }

        return current.Parent as ExpressionStatementSyntax;
    }

    private static (string ReceiverText, bool IsRepeatable) ExtractRootReceiver(
        ExpressionSyntax? receiverExpression,
        SemanticModel? model,
        INamedTypeSymbol? serviceCollectionType,
        CancellationToken ct)
    {
        var current = receiverExpression;
        while (current is InvocationExpressionSyntax inner &&
               IsFluentServiceCollectionCall(inner, model, serviceCollectionType, ct))
        {
            current = ((MemberAccessExpressionSyntax)inner.Expression).Expression;
        }

        if (current is null)
            return ("services", false);

        return (current.ToString(), IsRepeatableReceiverExpression(current));
    }

    private static bool IsFluentServiceCollectionCall(
        InvocationExpressionSyntax invocation,
        SemanticModel? model,
        INamedTypeSymbol? serviceCollectionType,
        CancellationToken ct)
    {
        if (invocation.Expression is not MemberAccessExpressionSyntax { Name: SimpleNameSyntax name })
            return false;

        if (model is not null && serviceCollectionType is not null)
        {
            return model.GetSymbolInfo(invocation, ct).Symbol is IMethodSymbol method &&
                   IsServiceCollectionMethod(method, serviceCollectionType, out var isExplicitStatic) &&
                   !isExplicitStatic &&
                   IsOrImplementsServiceCollection(method.ReturnType, serviceCollectionType);
        }

        var methodName = name.Identifier.ValueText;
        return methodName.StartsWith("Add", StringComparison.Ordinal) ||
               methodName.StartsWith("TryAdd", StringComparison.Ordinal);
    }

    private static bool IsRepeatableReceiverExpression(ExpressionSyntax expr) => expr switch
    {
        IdentifierNameSyntax => true,
        ThisExpressionSyntax => true,
        BaseExpressionSyntax => true,
        MemberAccessExpressionSyntax member => IsRepeatableReceiverExpression(member.Expression),
        _ => false,
    };

    private static bool HasExtraPayloadArguments(ImmutableArray<ArgumentSyntax> payloadArgs)
    {
        foreach (var arg in payloadArgs)
        {
            if (arg.Expression is not TypeOfExpressionSyntax)
                return true;
        }

        return false;
    }
}
