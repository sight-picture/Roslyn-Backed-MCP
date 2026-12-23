using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Tests.Helpers;

/// <summary>
/// Hand-rolled stub for <see cref="IGatedCommandExecutor"/> that returns canned stdout payloads
/// without invoking the dotnet CLI, so air-gapped runs of the vulnerability-scan tests produce the
/// same structured result without touching api.nuget.org. Call N returns payload N; the last payload
/// repeats.
/// </summary>
internal sealed class StubGatedCommandExecutor(params string[] stdOutPerCall) : IGatedCommandExecutor
{
    /// <summary>
    /// Number of times <see cref="ExecuteAsync"/> was invoked. A cache hit must short-circuit before
    /// shelling out to <c>dotnet list package --vulnerable</c>, so it does not advance this count.
    /// </summary>
    public int ExecuteCallCount { get; private set; }

    public Task<CommandExecutionDto> ExecuteAsync(
        string workspaceId,
        string targetPath,
        IReadOnlyList<string> arguments,
        TimeSpan timeout,
        IReadOnlyList<EarlyKillPattern>? earlyKillPatterns,
        CancellationToken ct)
    {
        var stdOut = stdOutPerCall[Math.Min(ExecuteCallCount, stdOutPerCall.Length - 1)];
        ExecuteCallCount++;
        return Task.FromResult(new CommandExecutionDto(
            Command: "dotnet",
            Arguments: arguments,
            WorkingDirectory: Path.GetDirectoryName(targetPath) ?? string.Empty,
            TargetPath: targetPath,
            ExitCode: 0,
            Succeeded: true,
            DurationMs: 5,
            StdOut: stdOut,
            StdErr: string.Empty));
    }

    // The scan only resolves a project when projectFilter is non-null; no stubbed test passes one,
    // and throwing keeps a future test honest about its dependency on this stub.
    public ProjectStatusDto ResolveProject(string workspaceId, string projectName) =>
        throw new NotSupportedException("StubGatedCommandExecutor does not implement project resolution.");

    public void Dispose()
    {
    }
}
