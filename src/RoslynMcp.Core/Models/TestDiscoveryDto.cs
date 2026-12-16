using System.Text.Json.Serialization;

namespace RoslynMcp.Core.Models;

/// <summary>
/// Represents discovered test projects and test cases.
/// </summary>
public sealed record TestDiscoveryDto(
    IReadOnlyList<TestProjectDto> TestProjects)
{
    /// <summary>
    /// Host-side signal, never serialized: discovery threw for at least one test project, so
    /// <see cref="TestProjects"/> is partial. A partial result is never cached.
    /// </summary>
    [JsonIgnore]
    public bool HasSkippedProjects { get; init; }
}

/// <summary>
/// Represents a test project and its discovered test cases.
/// </summary>
public sealed record TestProjectDto(
    string ProjectName,
    string ProjectFilePath,
    IReadOnlyList<TestCaseDto> Tests);

/// <summary>
/// Represents a discovered test case.
/// </summary>
public sealed record TestCaseDto(
    string DisplayName,
    string FullyQualifiedName,
    string? FilePath,
    int? Line);
