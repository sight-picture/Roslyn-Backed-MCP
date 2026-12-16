using Microsoft.CodeAnalysis;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Filters file paths to exclude generated, NuGet content, and build output files
/// from analysis results.
/// </summary>
internal static class PathFilter
{
    private static readonly string[] ExcludedSegments =
    [
        $"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}",
        $"{Path.AltDirectorySeparatorChar}obj{Path.AltDirectorySeparatorChar}",
        $"{Path.DirectorySeparatorChar}_content{Path.DirectorySeparatorChar}",
        $"{Path.AltDirectorySeparatorChar}_content{Path.AltDirectorySeparatorChar}",
        $"{Path.DirectorySeparatorChar}contentFiles{Path.DirectorySeparatorChar}",
        $"{Path.AltDirectorySeparatorChar}contentFiles{Path.AltDirectorySeparatorChar}",
    ];

    // NuGet writes this marker into every package it extracts, whatever the packages folder is
    // called, so it identifies package files without reading configuration or environment.
    private const string PackageMarkerFileName = ".nupkg.metadata";

    private static readonly string[] DefaultPackageFolderSegments =
    [
        $"{Path.DirectorySeparatorChar}.nuget{Path.DirectorySeparatorChar}",
        $"{Path.AltDirectorySeparatorChar}.nuget{Path.AltDirectorySeparatorChar}",
    ];

    /// <summary>
    /// Returns <see langword="true"/> if the file belongs to a NuGet package (for example a source
    /// file the package's build targets add to the consuming project), so it is not the user's code.
    /// </summary>
    public static bool IsPackageFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return false;

        if (DefaultPackageFolderSegments.Any(segment => filePath.Contains(segment, StringComparison.OrdinalIgnoreCase)))
            return true;

        for (var directory = Path.GetDirectoryName(filePath);
             !string.IsNullOrEmpty(directory);
             directory = Path.GetDirectoryName(directory))
        {
            if (File.Exists(Path.Combine(directory, PackageMarkerFileName)))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Returns <see langword="true"/> if the symbol has source declarations and every one of them
    /// is in a package file.
    /// </summary>
    public static bool IsDeclaredOnlyInPackageFiles(ISymbol symbol) =>
        symbol.DeclaringSyntaxReferences.Length > 0
        && symbol.DeclaringSyntaxReferences.All(reference => IsPackageFile(reference.SyntaxTree.FilePath));

    /// <summary>
    /// Returns <see langword="true"/> if the file path appears to be a generated file,
    /// NuGet content file, or build output that should be excluded from analysis results.
    /// </summary>
    public static bool IsGeneratedOrContentFile(string? filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
            return true;

        foreach (var segment in ExcludedSegments)
        {
            if (filePath.Contains(segment, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        return IsPackageFile(filePath);
    }
}
