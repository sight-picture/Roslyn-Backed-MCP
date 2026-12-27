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

    private enum ExpectedJsonShape
    {
        String,
        Boolean,
        Number,
        Array,
        Object,
    }

    private static (Type EffectiveType, ExpectedJsonShape Shape) ClassifyExpectedJson(Type parameterType)
    {
        var effectiveType = Nullable.GetUnderlyingType(parameterType) ?? parameterType;
        if (effectiveType == typeof(string) || effectiveType == typeof(char) || effectiveType.IsEnum)
            return (effectiveType, ExpectedJsonShape.String);
        if (effectiveType == typeof(bool))
            return (effectiveType, ExpectedJsonShape.Boolean);
        if (effectiveType.IsPrimitive || effectiveType == typeof(decimal))
            return (effectiveType, ExpectedJsonShape.Number);
        if (effectiveType.IsArray || typeof(System.Collections.IEnumerable).IsAssignableFrom(effectiveType))
            return (effectiveType, ExpectedJsonShape.Array);
        return (effectiveType, ExpectedJsonShape.Object);
    }

    /// <summary>
    /// Describes the JSON type a prompt argument must use. Numeric parameters accept a JSON
    /// number or a numeric string because the MCP prompt binder reads numbers from strings
    /// (<c>McpJsonUtilities.DefaultOptions</c>).
    /// </summary>
    internal static string DescribeExpectedJsonType(Type parameterType)
    {
        var (effectiveType, shape) = ClassifyExpectedJson(parameterType);
        return shape switch
        {
            ExpectedJsonShape.String => $"a JSON string ({effectiveType.Name})",
            ExpectedJsonShape.Boolean => "a JSON boolean (Boolean)",
            ExpectedJsonShape.Number => $"a JSON number or numeric string ({effectiveType.Name})",
            ExpectedJsonShape.Array => $"a JSON array ({effectiveType.Name})",
            ExpectedJsonShape.Object or _ => $"a JSON object ({effectiveType.Name})",
        };
    }

    internal static string GetExpectedJsonValue(Type parameterType)
    {
        var (_, shape) = ClassifyExpectedJson(parameterType);
        return shape switch
        {
            ExpectedJsonShape.String => "\"value\"",
            ExpectedJsonShape.Boolean => "true",
            ExpectedJsonShape.Number => "1",
            ExpectedJsonShape.Array => "[]",
            ExpectedJsonShape.Object or _ => "{}",
        };
    }
}
