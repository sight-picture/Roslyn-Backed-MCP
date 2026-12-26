using System.Reflection;

namespace RoslynMcp.Host.Stdio.Catalog;

/// <summary>
/// Owns the prompt-parameter boundary shared by catalog publication, prompt shim binding, and
/// pre-dispatch wire validation. Service and cancellation parameters are supplied by the host;
/// every remaining parameter is caller-owned input.
/// </summary>
internal static class PromptParameterClassifier
{
    internal static bool IsCallerInput(ParameterInfo parameter) =>
        parameter.ParameterType != typeof(CancellationToken) &&
        !IsServiceType(parameter.ParameterType);

    internal static bool IsServiceType(Type type) =>
        type.IsInterface ||
        type.Namespace?.StartsWith("Microsoft.Extensions", StringComparison.Ordinal) == true;

    /// <summary>
    /// Describes the JSON type a prompt argument must use. Numeric parameters accept a JSON
    /// number or a numeric string because the MCP prompt binder reads numbers from strings
    /// (<c>McpJsonUtilities.DefaultOptions</c>).
    /// </summary>
    internal static string DescribeExpectedJsonType(Type parameterType)
    {
        var effectiveType = Nullable.GetUnderlyingType(parameterType) ?? parameterType;
        if (effectiveType == typeof(string) || effectiveType == typeof(char) || effectiveType.IsEnum)
            return $"a JSON string ({effectiveType.Name})";
        if (effectiveType == typeof(bool))
            return "a JSON boolean (Boolean)";
        if (effectiveType.IsPrimitive || effectiveType == typeof(decimal))
            return $"a JSON number or numeric string ({effectiveType.Name})";
        if (effectiveType.IsArray || typeof(System.Collections.IEnumerable).IsAssignableFrom(effectiveType))
            return $"a JSON array ({effectiveType.Name})";
        return $"a JSON object ({effectiveType.Name})";
    }
}
