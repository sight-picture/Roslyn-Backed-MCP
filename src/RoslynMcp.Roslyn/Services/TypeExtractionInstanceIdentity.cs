using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;

namespace RoslynMcp.Roslyn.Services;

/// <summary>
/// Finds moved members whose behavior depends on which object they run on. After the move that object is the
/// extracted type, so the only use of the source instance that keeps its meaning is as the receiver of a
/// member that moves too.
/// </summary>
internal static class TypeExtractionInstanceIdentity
{
    /// <summary>Names of the offending moved members, in declaration order.</summary>
    internal static List<string> Collect(
        SemanticModel semanticModel, IReadOnlyList<SyntaxNode> analysisNodes, CancellationToken ct)
    {
        var moved = TypeExtractionSameFileConsumerRewriter.ToOriginalDefinitionSet(
            TypeExtractionSameFileConsumerRewriter.DeclaredSymbols(analysisNodes, semanticModel, ct));
        var offending = new List<string>();

        foreach (var node in analysisNodes)
        {
            if (!TypeExtractionSameFileConsumerRewriter.IsDeclarationNode(node)) continue;
            if (semanticModel.GetDeclaredSymbol(node, ct) is not { } symbol) continue;

            if (LocksItsInstance(symbol) || ObservesSourceInstance(node, semanticModel, moved, ct))
                offending.Add(symbol.Name);
        }

        return offending.Distinct(StringComparer.Ordinal).ToList();
    }

    // [MethodImpl(Synchronized)] locks `this` (the containing type for a static method) without writing it.
    private static bool LocksItsInstance(ISymbol symbol)
    {
        IMethodSymbol?[] methods = symbol switch
        {
            IMethodSymbol method => [method],
            IPropertySymbol property => [property.GetMethod, property.SetMethod],
            IEventSymbol @event => [@event.AddMethod, @event.RemoveMethod],
            _ => []
        };

        return methods.Any(method => method is not null
            && method.MethodImplementationFlags.HasFlag(MethodImplAttributes.Synchronized));
    }

    // Implicit receivers have no syntax of their own, so the operation trees are walked from their roots.
    private static bool ObservesSourceInstance(
        SyntaxNode member, SemanticModel semanticModel, HashSet<ISymbol> moved, CancellationToken ct)
        => member.DescendantNodesAndSelf()
            .Select(node => semanticModel.GetOperation(node, ct))
            .Where(operation => operation is { Parent: null })
            .SelectMany(root => root!.DescendantsAndSelf())
            .OfType<IInstanceReferenceOperation>()
            .Any(reference => reference.ReferenceKind == InstanceReferenceKind.ContainingTypeInstance
                && !IsReceiverOfMovedMember(reference, moved)
                && !IsInsideNameOf(reference));

    private static bool IsReceiverOfMovedMember(IInstanceReferenceOperation reference, HashSet<ISymbol> moved)
    {
        ISymbol? target = reference.Parent switch
        {
            IInvocationOperation invocation when invocation.Instance == reference => invocation.TargetMethod,
            IMemberReferenceOperation member when member.Instance == reference => member.Member,
            _ => null
        };

        return target is not null && moved.Contains(target.OriginalDefinition);
    }

    private static bool IsInsideNameOf(IOperation operation)
    {
        for (var current = operation.Parent; current is not null; current = current.Parent)
        {
            if (current is INameOfOperation) return true;
        }

        return false;
    }
}
