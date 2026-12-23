using System.Runtime.Loader;
using Microsoft.CodeAnalysis;

namespace RoslynMcp.Tests.Helpers;

/// <summary>Compiles and runs the SampleLib project of a refactored solution, so tests can assert runtime behavior.</summary>
internal static class CompiledFixtureRunner
{
    /// <summary>The solution's SampleLib compilation, which must be error free.</summary>
    public static async Task<Compilation> GetCleanCompilationAsync(Solution solution)
    {
        var compilation = await solution.Projects.Single(project => project.Name == "SampleLib").GetCompilationAsync();
        Assert.IsNotNull(compilation);
        var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToArray();
        Assert.AreEqual(0, errors.Length, string.Join(Environment.NewLine, errors.Select(error => error.ToString())));
        return compilation;
    }

    /// <summary>Compiles the solution's SampleLib (it must be error free), emits it and calls <c>typeName.Run()</c>.</summary>
    public static async Task<int> RunAsync(Solution solution, string typeName)
    {
        var compilation = await GetCleanCompilationAsync(solution);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream);
        Assert.IsTrue(emit.Success, string.Join(Environment.NewLine, emit.Diagnostics));
        stream.Position = 0;
        var context = new AssemblyLoadContext(nameof(CompiledFixtureRunner), isCollectible: true);
        try
        {
            var method = context.LoadFromStream(stream).GetType(typeName)?.GetMethod("Run");
            Assert.IsNotNull(method, typeName);
            return (int)method.Invoke(null, null)!;
        }
        finally
        {
            context.Unload();
        }
    }
}
