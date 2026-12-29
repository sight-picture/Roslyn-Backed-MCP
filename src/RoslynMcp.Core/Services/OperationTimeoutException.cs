namespace RoslynMcp.Core.Services;

/// <summary>A timeout with a known configuration source.</summary>
public sealed class OperationTimeoutException : TimeoutException
{
    public const string RequestEnvironmentKnob = "ROSLYNMCP_REQUEST_TIMEOUT_SECONDS";

    public string EnvironmentKnob { get; }
    public TimeSpan ConfiguredDuration { get; }
    public TimeSpan ElapsedDuration { get; }

    public OperationTimeoutException(
        TimeSpan configuredDuration,
        TimeSpan elapsedDuration,
        Exception innerException)
        : base("The operation timed out.", innerException)
    {
        if (configuredDuration <= TimeSpan.Zero) throw InvalidOperationErrors.Internal("The configured timeout must be positive.");
        if (elapsedDuration < TimeSpan.Zero) throw InvalidOperationErrors.Internal("The elapsed duration cannot be negative.");

        EnvironmentKnob = RequestEnvironmentKnob;
        ConfiguredDuration = configuredDuration;
        ElapsedDuration = elapsedDuration;
    }
}
