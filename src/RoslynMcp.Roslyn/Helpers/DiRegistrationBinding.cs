using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace RoslynMcp.Roslyn.Helpers;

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
}
