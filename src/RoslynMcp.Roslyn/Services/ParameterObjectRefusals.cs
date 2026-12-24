using System.Runtime.CompilerServices;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Services;

internal static class ParameterObjectRefusals
{
    // Authored refusals are public, so their messages reach the caller and must stay free of
    // directory paths and caller text. Weak, private ownership lets read-only feasibility
    // distinguish them from unexpected internal errors.
    private static readonly ConditionalWeakTable<Exception, Ownership> _owned = new();

    internal static PublicArgumentException Argument(string message, string paramName) =>
        Own(new PublicArgumentException(message, paramName));

    internal static InvalidOperationException InvalidOperation(string message) =>
        Own(new PublicInvalidOperationException(message));

    internal static bool IsExpected(Exception exception) =>
        exception is not OperationCanceledException && _owned.TryGetValue(exception, out _);

    private static T Own<T>(T exception) where T : Exception
    {
        _owned.Add(exception, new Ownership());
        return exception;
    }

    private sealed class Ownership
    {
    }
}
