using System.Diagnostics;

namespace RoslynMcp.Core.Services;

/// <summary>Identifies an owned timeout source without carrying caller input.</summary>
public enum OperationTimeoutTimer
{
    Request,
}

/// <summary>A timeout with a known timer and configuration source.</summary>
public sealed class OperationTimeoutException : TimeoutException
{
    public OperationTimeoutTimer Timer { get; }
    public string EnvironmentKnob { get; }
    public TimeSpan ConfiguredDuration { get; }
    public TimeSpan ElapsedDuration { get; }

    public OperationTimeoutException(
        OperationTimeoutTimer timer,
        TimeSpan configuredDuration,
        TimeSpan elapsedDuration,
        Exception innerException)
        : base("The operation timed out.", innerException)
    {
        if (configuredDuration <= TimeSpan.Zero) throw InvalidOperationErrors.Internal("The configured timeout must be positive.");
        if (elapsedDuration < TimeSpan.Zero) throw InvalidOperationErrors.Internal("The elapsed duration cannot be negative.");

        Timer = timer;
        EnvironmentKnob = timer switch
        {
            OperationTimeoutTimer.Request => "ROSLYNMCP_REQUEST_TIMEOUT_SECONDS",
            _ => throw new UnreachableException($"Unknown timeout timer: {timer}."),
        };
        ConfiguredDuration = configuredDuration;
        ElapsedDuration = elapsedDuration;
    }
}
