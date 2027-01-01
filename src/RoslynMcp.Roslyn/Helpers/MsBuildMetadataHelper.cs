using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Xml.Linq;
using Microsoft.Build.Evaluation;
using Microsoft.Build.Evaluation.Context;
using Microsoft.Build.Exceptions;
using Microsoft.Build.Execution;
using Microsoft.Build.Globbing;
using Microsoft.CodeAnalysis.MSBuild;
using RoslynMcp.Core.Services;

namespace RoslynMcp.Roslyn.Helpers;

/// <summary>
/// Locates and reads MSBuild metadata files (<c>Directory.Packages.props</c>,
/// <c>Directory.Build.props</c>) by walking the directory hierarchy.
/// </summary>
internal static class MsBuildMetadataHelper
{
    // Root capture and missing-assets readers accompany commands that restore with default settings.
    public static IReadOnlyDictionary<string, string> DefaultGlobalProperties { get; } = ImmutableDictionary<string, string>.Empty;

    public static IReadOnlyDictionary<string, string> GetWorkspaceGlobalProperties(Microsoft.CodeAnalysis.Workspace workspace) =>
        workspace is MSBuildWorkspace msbuildWorkspace ? msbuildWorkspace.Properties : DefaultGlobalProperties;

    /// <summary>
    /// Evaluates <paramref name="projectFilePath"/> with MSBuild in a throwaway
    /// <see cref="ProjectCollection"/> using the operation's explicit <paramref name="globalProperties"/>,
    /// and returns the evaluated value of each requested property
    /// (empty string when unset), in the order of <paramref name="propertyNames"/>. Evaluation
    /// failures propagate (an <c>InvalidProjectFileException</c> as <see cref="InvalidOperationException"/>,
    /// I/O as-is) so each caller picks its own degradation policy.
    /// </summary>
    public static string[] EvaluateProperties(string projectFilePath, IReadOnlyDictionary<string, string> globalProperties, params string[] propertyNames) =>
        EvaluateProperties(projectFilePath, globalProperties, shared: null, propertyNames);

    internal static string[] EvaluateProperties(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        SharedEvaluation? shared,
        params string[] propertyNames)
    {
        // The MSBuild types live in a separate non-inlined method: the JIT resolves
        // Microsoft.Build when it compiles a method that mentions those types, which must happen
        // only after EnsureInitialized has registered the MSBuild assembly resolver.
        MsBuildInitializer.EnsureInitialized();
        return EvaluatePropertiesCore(projectFilePath, globalProperties, shared, propertyNames);
    }

    internal readonly record struct EvaluatedBuildItem(
        string Include,
        string Version,
        string VersionOverride,
        bool IsImplicitlyDefined,
        string DefiningFile);

    internal readonly record struct EvaluatedProjectReference(
        string FullPath,
        string PrivateAssets,
        string IncludeAssets,
        string ExcludeAssets,
        bool ReferenceOutputAssembly,
        bool EmbedInteropTypes);

    internal sealed record EvaluatedProjectMetadata(
        IReadOnlyDictionary<string, string> Properties,
        ImmutableArray<EvaluatedBuildItem> PackageReferences,
        ImmutableArray<EvaluatedBuildItem> PackageVersions,
        ImmutableArray<EvaluatedProjectReference> ProjectReferences);

    internal static EvaluatedProjectMetadata EvaluateProjectMetadata(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        SharedEvaluation? shared,
        params string[] propertyNames)
    {
        MsBuildInitializer.EnsureInitialized();
        return EvaluateProjectMetadataCore(projectFilePath, globalProperties, shared, propertyNames);
    }

    internal static EvaluatedProjectMetadata EvaluateProjectMetadataForTargetFramework(
        string projectFilePath,
        IReadOnlyDictionary<string, string> baseGlobalProperties,
        string targetFramework,
        SharedEvaluation? shared,
        params string[] propertyNames)
    {
        MsBuildInitializer.EnsureInitialized();
        return EvaluateProjectMetadataForTargetFrameworkCore(
            projectFilePath, baseGlobalProperties, targetFramework, shared, propertyNames);
    }

    /// <summary>
    /// Whether the evaluated <c>Compile</c> items of <paramref name="projectFilePath"/> would include every one of
    /// <paramref name="filePaths"/> once those files exist. The project is evaluated against a file system that
    /// already holds them, so every evaluation-time route to an item counts and nothing is written. A file only a
    /// build target adds counts under the conditions of <c>TargetWildcardCompiles</c>.
    /// </summary>
    internal static bool CompileItemsWouldInclude(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        string sourceFilePath,
        IReadOnlyList<string> filePaths)
    {
        MsBuildInitializer.EnsureInitialized();
        return CompileItemsWouldIncludeCore(projectFilePath, globalProperties, sourceFilePath, filePaths);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool CompileItemsWouldIncludeCore(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        string sourceFilePath,
        IReadOnlyList<string> filePaths)
    {
        var globals = new Dictionary<string, string>(globalProperties);
        using var projectCollection = new ProjectCollection(globals);
        try
        {
            var project = Project.FromFile(projectFilePath, new Microsoft.Build.Definition.ProjectOptions
            {
                GlobalProperties = globals,
                ProjectCollection = projectCollection,
                // A file system is accepted only on a shared context; this one lives for this evaluation alone.
                EvaluationContext = EvaluationContext.Create(
                    EvaluationContext.SharingPolicy.Shared, new PendingFilesFileSystem(filePaths)),
            });
            var included = project.GetItems("Compile")
                .Select(item => Path.GetFullPath(item.EvaluatedInclude, project.DirectoryPath))
                .ToHashSet(FileSystemPath.Comparer);
            var pending = filePaths.Select(path => Path.GetFullPath(path))
                .Where(path => !included.Contains(path))
                .ToArray();
            var source = Path.GetFullPath(sourceFilePath);
            // A source that evaluation does not list is here because a target added it.
            return pending.Length == 0
                || !included.Contains(source) && TargetWildcardCompiles(project, [source, .. pending]);
        }
        catch (InvalidProjectFileException ex)
        {
            throw InvalidOperationErrors.Internal($"MSBuild could not evaluate '{projectFilePath}': {ex.Message}", ex);
        }
        finally
        {
            projectCollection.UnloadAllProjects();
        }
    }

    /// <summary>
    /// Whether one <c>Compile</c> wildcard in an authored target matches all of <paramref name="paths"/>. Targets are
    /// read, never run, so anything that needs a run to decide counts as no: a condition on the item, its group or
    /// its target, a target that is neither <c>BeforeCompile</c> nor hooked before it or <c>CoreCompile</c>, a
    /// property, item list or metadata reference, or a <c>Compile Remove</c> in any authored target.
    /// </summary>
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool TargetWildcardCompiles(Project project, IReadOnlyList<string> paths)
    {
        // SDK and package targets manage their own generated and content files.
        var external = new[] { "MSBuildExtensionsPath", "MSBuildBinPath", "MSBuildSDKsPath", "NuGetPackageRoot", "NuGetPackageFolders" }
            .SelectMany(name => project.GetPropertyValue(name).Split(';', StringSplitOptions.RemoveEmptyEntries))
            .Select(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar)
            .ToArray();
        var operations = project.Targets.Values
            .Where(target => !external.Any(root => target.FullPath.StartsWith(root, FileSystemPath.Comparison)))
            .SelectMany(target => target.Children.OfType<ProjectItemGroupTaskInstance>()
                .SelectMany(group => group.Items
                    .Where(item => string.Equals(item.ItemType, "Compile", StringComparison.OrdinalIgnoreCase))
                    .Select(item => (Target: target, Group: group, Item: item))))
            .ToArray();

        return !operations.Any(operation => operation.Item.Remove.Length > 0)
            && operations.Any(operation =>
            {
                if (!RunsOnEveryCompile(operation.Target)
                    || operation.Group.Condition.Length > 0 || operation.Item.Condition.Length > 0)
                {
                    return false;
                }

                var directory = Path.GetDirectoryName(operation.Group.FullPath)! + Path.DirectorySeparatorChar;
                var include = Globs(operation.Item.Include, directory);
                var exclude = Globs(operation.Item.Exclude, directory);
                return include is not null && exclude is not null && paths.All(path =>
                    include.Any(glob => glob.IsMatch(path)) && !exclude.Any(glob => glob.IsMatch(path)));
            });

        // A target reached any other way, such as through DependsOnTargets, may never run.
        static bool RunsOnEveryCompile(ProjectTargetInstance target) =>
            target.Condition.Length == 0
            && (IsCompileHook(target.Name, "BeforeCompile")
                || target.BeforeTargets.Split(';', StringSplitOptions.TrimEntries)
                    .Any(name => IsCompileHook(name, "BeforeCompile") || IsCompileHook(name, "CoreCompile")));

        static bool IsCompileHook(string name, string hook) => string.Equals(name, hook, StringComparison.OrdinalIgnoreCase);

        MSBuildGlob[]? Globs(string specification, string thisFileDirectory)
        {
            var expanded = specification
                .Replace("$(MSBuildThisFileDirectory)", thisFileDirectory, StringComparison.OrdinalIgnoreCase)
                .Replace("$(MSBuildProjectDirectory)", project.DirectoryPath, StringComparison.OrdinalIgnoreCase)
                // Holds only files already compiled, never a new one.
                .Replace("@(Compile)", string.Empty, StringComparison.OrdinalIgnoreCase);
            if (expanded.Contains("$(", StringComparison.Ordinal) || expanded.Contains("@(", StringComparison.Ordinal)
                || expanded.Contains("%(", StringComparison.Ordinal))
            {
                return null;
            }

            return [.. expanded.Split(';', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(fragment => MSBuildGlob.Parse(project.DirectoryPath, fragment))];
        }
    }

    /// <summary>Evaluates one MSBuild property expression in an empty in-memory project.</summary>
    internal static string EvaluateExpression(string expression)
    {
        MsBuildInitializer.EnsureInitialized();
        return EvaluateExpressionCore(expression);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string EvaluateExpressionCore(string expression)
    {
        using var projectCollection = new ProjectCollection();
        var root = Microsoft.Build.Construction.ProjectRootElement.Create(projectCollection);
        root.AddProperty("Result", expression);
        var evaluated = new Project(root, globalProperties: null, toolsVersion: null, projectCollection);
        var value = evaluated.GetPropertyValue("Result");
        projectCollection.UnloadAllProjects();
        return value;
    }

    internal static bool IsExpectedEvaluationFailure(Exception exception) =>
        exception is IOException or UnauthorizedAccessException ||
        exception.GetType() == typeof(InvalidOperationException) &&
        exception.InnerException is not null && IsInvalidProjectFailure(exception.InnerException);

    // EvaluateProperties registers the resolver before evaluation can produce this wrapper.
    // Keep the Microsoft.Build type out of callers' JIT compilation, just like the evaluator.
    [MethodImpl(MethodImplOptions.NoInlining)]
    private static bool IsInvalidProjectFailure(Exception exception) => exception is InvalidProjectFileException;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string[] EvaluatePropertiesCore(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        SharedEvaluation? shared,
        string[] propertyNames)
    {
        if (shared is not null)
        {
            if (!shared.Owns(globalProperties))
            {
                shared.RecordMiss();
            }
            else
            {
                return shared.Read(projectFilePath, globalProperties, propertyNames);
            }
        }

        using var projectCollection = new ProjectCollection(new Dictionary<string, string>(globalProperties));
        try
        {
            return ReadProperties(projectCollection, projectFilePath, propertyNames);
        }
        catch (InvalidProjectFileException ex)
        {
            // Surfaced as InvalidOperationException so callers never name a Microsoft.Build type
            // in a catch clause: the JIT would resolve it before the MSBuild resolver is registered.
            throw InvalidOperationErrors.Internal($"MSBuild could not evaluate '{projectFilePath}': {ex.Message}", ex);
        }
        finally
        {
            projectCollection.UnloadAllProjects();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static string[] ReadProperties(
        ProjectCollection projectCollection,
        string projectFilePath,
        string[] propertyNames)
    {
        var evaluated = projectCollection.LoadProject(projectFilePath);
        return propertyNames.Select(evaluated.GetPropertyValue).ToArray();
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvaluatedProjectMetadata EvaluateProjectMetadataCore(
        string projectFilePath,
        IReadOnlyDictionary<string, string> globalProperties,
        SharedEvaluation? shared,
        string[] propertyNames)
    {
        if (shared is not null)
        {
            if (!shared.Owns(globalProperties))
            {
                shared.RecordMiss();
            }
            else
            {
                return shared.ReadMetadata(projectFilePath, globalProperties, propertyNames);
            }
        }

        using var projectCollection = new ProjectCollection(new Dictionary<string, string>(globalProperties));
        try
        {
            var evaluated = projectCollection.LoadProject(projectFilePath);
            return ExtractProjectMetadata(evaluated, propertyNames);
        }
        catch (InvalidProjectFileException ex)
        {
            throw InvalidOperationErrors.Internal($"MSBuild could not evaluate '{projectFilePath}': {ex.Message}", ex);
        }
        finally
        {
            projectCollection.UnloadAllProjects();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvaluatedProjectMetadata EvaluateProjectMetadataForTargetFrameworkCore(
        string projectFilePath,
        IReadOnlyDictionary<string, string> baseGlobalProperties,
        string targetFramework,
        SharedEvaluation? shared,
        string[] propertyNames)
    {
        var tfmGlobals = new Dictionary<string, string>(baseGlobalProperties, StringComparer.Ordinal)
        {
            ["TargetFramework"] = targetFramework,
        };

        if (shared is not null)
        {
            if (!shared.Owns(baseGlobalProperties))
            {
                shared.RecordMiss();
            }
            else
            {
                return shared.ReadMetadataWithGlobals(projectFilePath, tfmGlobals, propertyNames);
            }
        }

        using var projectCollection = new ProjectCollection(tfmGlobals);
        try
        {
            var evaluated = projectCollection.LoadProject(projectFilePath);
            return ExtractProjectMetadata(evaluated, propertyNames);
        }
        catch (InvalidProjectFileException ex)
        {
            throw InvalidOperationErrors.Internal($"MSBuild could not evaluate '{projectFilePath}': {ex.Message}", ex);
        }
        finally
        {
            projectCollection.UnloadAllProjects();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static EvaluatedProjectMetadata ExtractProjectMetadata(Project evaluated, string[] propertyNames)
    {
        var properties = new Dictionary<string, string>(propertyNames.Length, StringComparer.OrdinalIgnoreCase);
        foreach (var propertyName in propertyNames)
        {
            properties[propertyName] = evaluated.GetPropertyValue(propertyName);
        }

        var packageReferences = evaluated.GetItems("PackageReference")
            .Select(static item => new EvaluatedBuildItem(
                item.EvaluatedInclude,
                item.GetMetadataValue("Version"),
                item.GetMetadataValue("VersionOverride"),
                string.Equals(item.GetMetadataValue("IsImplicitlyDefined"), "true", StringComparison.OrdinalIgnoreCase),
                item.GetMetadataValue("DefiningProjectFullPath")))
            .ToImmutableArray();

        var packageVersions = evaluated.GetItems("PackageVersion")
            .Select(static item => new EvaluatedBuildItem(
                item.EvaluatedInclude,
                item.GetMetadataValue("Version"),
                string.Empty,
                IsImplicitlyDefined: false,
                item.GetMetadataValue("DefiningProjectFullPath")))
            .ToImmutableArray();

        var projectReferences = evaluated.GetItems("ProjectReference")
            .Select(static item => new EvaluatedProjectReference(
                item.GetMetadataValue("FullPath"),
                item.GetMetadataValue("PrivateAssets"),
                item.GetMetadataValue("IncludeAssets"),
                item.GetMetadataValue("ExcludeAssets"),
                !string.Equals(item.GetMetadataValue("ReferenceOutputAssembly"), "false", StringComparison.OrdinalIgnoreCase),
                string.Equals(item.GetMetadataValue("EmbedInteropTypes"), "true", StringComparison.OrdinalIgnoreCase)))
            .ToImmutableArray();

        return new EvaluatedProjectMetadata(properties, packageReferences, packageVersions, projectReferences);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void UnloadOne(ProjectCollection projectCollection, string projectFilePath)
    {
        foreach (var project in projectCollection.GetLoadedProjects(projectFilePath).ToArray())
        {
            projectCollection.UnloadProject(project);
        }
    }

    /// <summary>
    /// One MSBuild project collection, for one set of global properties, for the reads of a single
    /// operation (a <c>BuildLoadProjection</c> call or one load's restore-warning pass). Another
    /// operation, including one running at the same time, creates its own. Disposal unloads every
    /// project loaded into it.
    /// </summary>
    internal sealed class SharedEvaluation : IDisposable
    {
        private readonly Dictionary<string, string> _globals;
        private readonly ProjectCollection _collection;
        private readonly List<EvaluationCall> _loads = new();
        private int _misses;
        private bool _disposed;

        internal SharedEvaluation(IReadOnlyDictionary<string, string> globalProperties)
        {
            MsBuildInitializer.EnsureInitialized();
            _globals = new Dictionary<string, string>(globalProperties, StringComparer.Ordinal);
            _collection = CreateCollection(_globals);
        }

        internal bool IsDisposed => _disposed;

        internal IReadOnlyList<EvaluationCall> Loads => _loads;

        internal int Misses => _misses;

        internal readonly record struct EvaluationCall(string ProjectPath, string Properties, string GlobalProperties);

        internal void RecordMiss() => _misses++;

        internal bool Owns(IReadOnlyDictionary<string, string> globalProperties)
        {
            if (_disposed || globalProperties.Count != _globals.Count)
            {
                return false;
            }

            foreach (var pair in globalProperties)
            {
                if (!_globals.TryGetValue(pair.Key, out var value) ||
                    !string.Equals(value, pair.Value, StringComparison.Ordinal))
                {
                    return false;
                }
            }

            return true;
        }

        internal string[] Read(string projectFilePath, IReadOnlyDictionary<string, string> globalProperties, string[] propertyNames)
        {
            var loadedBefore = _collection.Count;
            try
            {
                var values = ReadProperties(_collection, projectFilePath, propertyNames);
                if (_collection.Count > loadedBefore)
                {
                    _loads.Add(new EvaluationCall(
                        projectFilePath,
                        string.Join(",", propertyNames),
                        string.Join(
                            ";",
                            globalProperties
                                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                                .Select(pair => pair.Key + "=" + pair.Value))));
                }

                return values;
            }
            catch (InvalidProjectFileException ex)
            {
                UnloadOne(_collection, projectFilePath);
                throw InvalidOperationErrors.Internal($"MSBuild could not evaluate '{projectFilePath}': {ex.Message}", ex);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal EvaluatedProjectMetadata ReadMetadata(
            string projectFilePath,
            IReadOnlyDictionary<string, string> globalProperties,
            string[] propertyNames)
        {
            var loadedBefore = _collection.Count;
            try
            {
                var evaluated = _collection.LoadProject(projectFilePath);
                if (_collection.Count > loadedBefore)
                {
                    _loads.Add(new EvaluationCall(
                        projectFilePath,
                        string.Join(",", propertyNames),
                        string.Join(
                            ";",
                            globalProperties
                                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                                .Select(pair => pair.Key + "=" + pair.Value))));
                }

                return ExtractProjectMetadata(evaluated, propertyNames);
            }
            catch (InvalidProjectFileException ex)
            {
                UnloadOne(_collection, projectFilePath);
                throw InvalidOperationErrors.Internal($"MSBuild could not evaluate '{projectFilePath}': {ex.Message}", ex);
            }
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        internal EvaluatedProjectMetadata ReadMetadataWithGlobals(
            string projectFilePath,
            IDictionary<string, string> globalProperties,
            string[] propertyNames)
        {
            var loadedBefore = _collection.Count;
            try
            {
                var evaluated = _collection.LoadProject(projectFilePath, globalProperties, toolsVersion: null);
                if (_collection.Count > loadedBefore)
                {
                    _loads.Add(new EvaluationCall(
                        projectFilePath,
                        string.Join(",", propertyNames),
                        string.Join(
                            ";",
                            globalProperties
                                .OrderBy(pair => pair.Key, StringComparer.Ordinal)
                                .Select(pair => pair.Key + "=" + pair.Value))));
                }

                return ExtractProjectMetadata(evaluated, propertyNames);
            }
            catch (InvalidProjectFileException ex)
            {
                UnloadOne(_collection, projectFilePath);
                throw InvalidOperationErrors.Internal($"MSBuild could not evaluate '{projectFilePath}': {ex.Message}", ex);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _collection.UnloadAllProjects();
            _collection.Dispose();
        }

        [MethodImpl(MethodImplOptions.NoInlining)]
        private static ProjectCollection CreateCollection(Dictionary<string, string> globalProperties) =>
            new(new Dictionary<string, string>(globalProperties, StringComparer.Ordinal));
    }

    /// <summary>
    /// Authored-XML syntax helper: searches the directory tree from <paramref name="loadedPath"/> upward for
    /// the nearest <c>Directory.Packages.props</c> file. Not for evaluated CPM policy.
    /// </summary>
    /// <returns>The absolute path to the file, or <see langword="null"/> if not found.</returns>
    public static string? FindDirectoryPackagesProps(string? loadedPath)
    {
        return FindNearestFile(loadedPath, "Directory.Packages.props");
    }

    /// <summary>
    /// Authored-XML syntax helper: returns <see langword="true"/> if the given <c>Directory.Packages.props</c> file has
    /// <c>ManagePackageVersionsCentrally</c> set to <c>true</c>. Not for evaluated CPM policy.
    /// </summary>
    public static bool IsCentralPackageManagementEnabled(string packagesPropsPath)
    {
        if (!File.Exists(packagesPropsPath))
        {
            return false;
        }

        var document = XmlFileLoader.Load(packagesPropsPath, LoadOptions.PreserveWhitespace);
        return string.Equals(
            document.Descendants("ManagePackageVersionsCentrally").FirstOrDefault()?.Value,
            "true",
            StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Authored-XML syntax helper: returns <see langword="true"/> if a <c>PackageVersion</c> element with
    /// <c>Include="<paramref name="packageId"/>"</c> exists in the given <c>Directory.Packages.props</c> file.
    /// Not for evaluated CPM policy.
    /// </summary>
    public static bool ContainsCentralPackageVersion(string packagesPropsPath, string packageId)
    {
        if (!File.Exists(packagesPropsPath))
        {
            return false;
        }

        var document = XmlFileLoader.Load(packagesPropsPath, LoadOptions.PreserveWhitespace);
        return document.Descendants("PackageVersion").Any(element =>
            string.Equals((string?)element.Attribute("Include"), packageId, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Authored-XML syntax helper: returns the <c>Version</c> attribute for a <c>PackageVersion</c> with matching <c>Include</c>, or <see langword="null"/>.
    /// Not for evaluated CPM policy.
    /// </summary>
    public static string? TryGetCentralPackageVersion(string packagesPropsPath, string packageId)
    {
        if (!File.Exists(packagesPropsPath))
        {
            return null;
        }

        var document = XmlFileLoader.Load(packagesPropsPath, LoadOptions.PreserveWhitespace);
        var element = document.Descendants("PackageVersion").FirstOrDefault(e =>
            string.Equals((string?)e.Attribute("Include"), packageId, StringComparison.OrdinalIgnoreCase));
        return element?.Attribute("Version")?.Value;
    }

    private static string? FindNearestFile(string? loadedPath, string fileName)
    {
        var directory = ResolveDirectory(loadedPath);
        while (!string.IsNullOrWhiteSpace(directory))
        {
            var candidate = Path.Combine(directory, fileName);
            if (File.Exists(candidate))
            {
                return candidate;
            }

            directory = Directory.GetParent(directory)?.FullName;
        }

        return null;
    }

    private static string? ResolveDirectory(string? loadedPath)
    {
        if (string.IsNullOrWhiteSpace(loadedPath))
        {
            return null;
        }

        if (Directory.Exists(loadedPath))
        {
            return loadedPath;
        }

        if (File.Exists(loadedPath))
        {
            return Path.GetDirectoryName(loadedPath);
        }

        return Path.GetDirectoryName(loadedPath);
    }
}
