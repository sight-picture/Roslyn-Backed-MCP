using System.Globalization;
using System.Resources;
using System.Runtime.CompilerServices;
using Microsoft.Build.Framework;
using Microsoft.Build.Logging;
using Microsoft.CodeAnalysis.MSBuild;

namespace RoslynMcp.Roslyn.Helpers;

internal enum BuildEventClassification
{
    Unknown,
    Warning,
    Error,
}

/// <summary>
/// Captures MSBuild warning/error classifications for a single workspace load via an
/// out-of-band <see cref="BinaryLogger"/> and replays it lazily only when the load
/// produces failures. Necessary because Roslyn's <c>MSBuildWorkspace</c> reports both
/// MSBuild warnings and MSBuild errors as <c>WorkspaceDiagnosticKind.Failure</c> with
/// identical formatted text.
/// </summary>
internal sealed class BuildWarningDiagnostics
{
    private const string _binlogFileName = "load.binlog";
    private const string _tempRootDirectoryName = "RoslynMcpBuildLogs";

    private static readonly ResourceManager _workspaceResources = new(
        "Microsoft.CodeAnalysis.MSBuild.WorkspaceMSBuildResources",
        typeof(MSBuildWorkspace).Assembly);

    private readonly HashSet<string> _warnings;
    private readonly HashSet<string> _errors;

    private BuildWarningDiagnostics(HashSet<string> warnings, HashSet<string> errors)
    {
        _warnings = warnings;
        _errors = errors;
    }

    internal static BuildWarningDiagnostics Empty { get; } = new([], []);

    internal static string? TryCreateLogDirectory()
    {
        try
        {
            var directory = Path.Combine(
                Path.GetTempPath(),
                _tempRootDirectoryName,
                Guid.NewGuid().ToString("N"));
            if (directory.Contains(';', StringComparison.Ordinal))
            {
                return null;
            }

            Directory.CreateDirectory(directory);
            return directory;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    internal static void TryDeleteLogDirectory(string? directory)
    {
        if (string.IsNullOrEmpty(directory))
        {
            return;
        }

        try
        {
            NoFollowDirectoryDeleter.Delete(directory, CancellationToken.None);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup with zero logger calls so throwing-logger cleanup tests stay intact.
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Task OpenSolutionAsync(
        MSBuildWorkspace workspace,
        string path,
        string? binlogDirectory,
        CancellationToken ct)
    {
        ILogger? logger = binlogDirectory is null ? null : CreateBinaryLogger(binlogDirectory);
        return workspace.OpenSolutionAsync(path, msbuildLogger: logger, progress: null, cancellationToken: ct);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    internal static Task OpenProjectAsync(
        MSBuildWorkspace workspace,
        string path,
        string? binlogDirectory,
        CancellationToken ct)
    {
        ILogger? logger = binlogDirectory is null ? null : CreateBinaryLogger(binlogDirectory);
        return workspace.OpenProjectAsync(path, msbuildLogger: logger, progress: null, cancellationToken: ct);
    }

    internal static BuildWarningDiagnostics Read(
        string? binlogDirectory,
        CultureInfo uiCulture,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (string.IsNullOrEmpty(binlogDirectory) || !Directory.Exists(binlogDirectory))
        {
            return Empty;
        }

        string[] binlogFiles;
        try
        {
            binlogFiles = Directory.GetFiles(binlogDirectory, "*.binlog", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return Empty;
        }

        if (binlogFiles.Length == 0)
        {
            return Empty;
        }

        try
        {
            return ReadFromBinlogs(binlogFiles, uiCulture, ct);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception)
        {
            // Fail closed: unreadable or truncated binlogs fall back to Unknown -> Error.
            return Empty;
        }
    }

    internal BuildEventClassification Classify(string message)
    {
        if (string.IsNullOrEmpty(message))
        {
            return BuildEventClassification.Unknown;
        }

        var normalized = message.ReplaceLineEndings("\n");
        if (_errors.Contains(normalized))
        {
            return BuildEventClassification.Error;
        }

        if (_warnings.Contains(normalized))
        {
            return BuildEventClassification.Warning;
        }

        return BuildEventClassification.Unknown;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static ILogger CreateBinaryLogger(string binlogDirectory) =>
        new BinaryLogger
        {
            Parameters = Path.Combine(binlogDirectory, _binlogFileName) + ";ProjectImports=None",
        };

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static BuildWarningDiagnostics ReadFromBinlogs(
        string[] binlogPaths,
        CultureInfo uiCulture,
        CancellationToken ct)
    {
        var warnings = new HashSet<string>(StringComparer.Ordinal);
        var errors = new HashSet<string>(StringComparer.Ordinal);
        foreach (var binlogPath in binlogPaths)
        {
            var source = new BinaryLogReplayEventSource { AllowForwardCompatibility = true };
            source.RecoverableReadError += _ => { };
            source.WarningRaised += (_, e) => warnings.Add(FormatMessage(e.ProjectFile, e.Message, uiCulture));
            source.ErrorRaised += (_, e) => errors.Add(FormatMessage(e.ProjectFile, e.Message, uiCulture));
            source.Replay(binlogPath, ct);
        }

        warnings.ExceptWith(errors);
        return new BuildWarningDiagnostics(warnings, errors);
    }

    private static string FormatMessage(string? projectFile, string? message, CultureInfo uiCulture)
    {
        var file = projectFile ?? string.Empty;
        string formatted;
        if (string.IsNullOrEmpty(message))
        {
            var template = _workspaceResources.GetString(
                "Msbuild_failed_when_processing_the_file_0", uiCulture)
                ?? "Msbuild failed when processing the file '{0}'";
            formatted = string.Format(uiCulture, template, file);
        }
        else
        {
            var template = _workspaceResources.GetString(
                "Msbuild_failed_when_processing_the_file_0_with_message_1", uiCulture)
                ?? "Msbuild failed when processing the file '{0}' with message: {1}";
            formatted = string.Format(uiCulture, template, file, message);
        }

        return formatted.ReplaceLineEndings("\n");
    }
}
