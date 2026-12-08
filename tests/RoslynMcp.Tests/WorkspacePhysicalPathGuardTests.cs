using RoslynMcp.Roslyn.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class WorkspacePhysicalPathGuardTests
{
    [TestMethod]
    public void EnsurePhysicalPath_PreResolvedPhysical_RefusesLinkWithoutReResolving()
    {
        var logical = @"C:\repo\SampleLib\LinkedHierarchy\AnimalService.cs";
        var physical = @"C:\repo\SampleLib\Hierarchy\AnimalService.cs";

        var thrown = Assert.ThrowsExactly<InvalidOperationException>(
            () => WorkspacePhysicalPathGuard.EnsurePhysicalPath(logical, physical));

        StringAssert.Contains(thrown.Message, "filesystem-link component");
    }
}