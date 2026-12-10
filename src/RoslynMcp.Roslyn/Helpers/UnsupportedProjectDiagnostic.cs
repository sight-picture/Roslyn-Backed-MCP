using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.MSBuild;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Decides whether a workspace failure is Roslyn refusing a project by its file extension (WiX,
/// C++, shared items) with nothing loaded depending on it. <see cref="WorkspaceDiagnostic"/> carries
/// only a kind and localized text, so the refusal is recognized by asking Roslyn again: opening
/// the named project must throw with exactly the same message.
/// </summary>
internal static partial class UnsupportedProjectDiagnostic
{
    /// <summary>
    /// Returns the path of the skipped project, or null when <paramref name="message"/> is any
    /// other failure, or when a <c>ProjectReference</c> from a project in <paramref name="loaded"/>
    /// to the refused project is unresolved.
    /// </summary>
    internal static async Task<string?> FindSkippedProjectPathAsync(string message, Solution loaded, CancellationToken ct)
    {
        var path = await FindRefusedProjectPathAsync(message, ct).ConfigureAwait(false);
        return path is null || MayBeUnresolvedReferenceTarget(path, loaded) ? null : path;
    }

    private static async Task<string?> FindRefusedProjectPathAsync(string message, CancellationToken ct)
    {
        var start = PathStart().Match(message);
        if (!start.Success) return null;

        // A directory name can contain a project extension too, so try every possible end.
        foreach (Match end in ProjectExtension().Matches(message, start.Index))
        {
            var candidate = message[start.Index..(end.Index + end.Length)];
            // Opening a language Roslyn knows would really load the project.
            if (Path.GetExtension(candidate).ToLowerInvariant() is ".csproj" or ".vbproj" or ".fsproj"
                || !File.Exists(candidate))
                continue;

            using var probe = MSBuildWorkspace.Create();
            try
            {
                await probe.OpenProjectAsync(candidate, cancellationToken: ct).ConfigureAwait(false);
            }
            catch (InvalidOperationException refusal)
            {
                if (refusal.Message == message) return candidate;
            }
        }

        return null;
    }

    /// <summary>
    /// Roslyn leaves a <c>ProjectReference</c> dangling only when it could neither load the target
    /// nor keep its built output. The target survives solely as the include text in the
    /// <see cref="ProjectId"/> debug name, which is not a public contract: any dangling reference
    /// that cannot be resolved to an existing file counts as a possible reference to
    /// <paramref name="projectPath"/>.
    /// </summary>
    private static bool MayBeUnresolvedReferenceTarget(string projectPath, Solution loaded)
    {
        var refused = Path.GetFullPath(projectPath);
        foreach (var project in loaded.Projects)
        {
            foreach (var reference in project.AllProjectReferences)
            {
                if (loaded.GetProject(reference.ProjectId) is not null) continue;

                var prefix = $"(ProjectId, #{reference.ProjectId.Id} - ";
                var text = reference.ProjectId.ToString();
                if (!text.StartsWith(prefix, StringComparison.Ordinal) || !text.EndsWith(')')
                    || Path.GetDirectoryName(project.FilePath) is not { Length: > 0 } directory)
                    return true;

                var include = text[prefix.Length..^1].Replace('\\', Path.DirectorySeparatorChar);
                var target = Path.GetFullPath(include, directory);
                if (!File.Exists(target) || FileSystemPath.Comparer.Equals(target, refused))
                    return true;
            }
        }

        return false;
    }

    [GeneratedRegex(@"[A-Za-z]:[\\/]|\\\\|(?<![\w.])/", RegexOptions.CultureInvariant)]
    private static partial Regex PathStart();

    [GeneratedRegex(@"\.(?:\w*proj|vcxitems)(?!\w)", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex ProjectExtension();
}
