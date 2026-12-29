namespace RoslynMcp.Tests.Helpers;

[TestClass]
public sealed class FixtureConstructionScopeTests
{
    [TestMethod]
    public void Create_CompensatesConstructionFailureAndPreservesCleanupFailure()
    {
        var constructionFailure = new IOException("construction failed");
        var cleanupFailure = new IOException("root cleanup failed");
        var dualFailRoot = Path.Combine(
            TestTempRoot.Current, nameof(FixtureConstructionScopeTests), Guid.NewGuid().ToString("N"));
        var failure = Assert.ThrowsExactly<AggregateException>(() =>
            FixtureConstructionScope.Create<bool>(
                dualFailRoot,
                () => throw constructionFailure,
                path =>
                {
                    TestFixtureFileSystem.DeleteDirectoryIfExists(path);
                    throw cleanupFailure;
                }));

        Assert.AreSame(constructionFailure, failure.InnerExceptions[0]);
        Assert.AreSame(cleanupFailure, failure.InnerExceptions[1]);
        Assert.IsFalse(Directory.Exists(dualFailRoot));

        var compensatedRoot = Path.Combine(
            TestTempRoot.Current, nameof(FixtureConstructionScopeTests), Guid.NewGuid().ToString("N"));
        var observed = Assert.ThrowsExactly<IOException>(() =>
            FixtureConstructionScope.Create<bool>(
                compensatedRoot,
                () => throw constructionFailure,
                TestFixtureFileSystem.DeleteDirectoryIfExists));
        Assert.AreSame(constructionFailure, observed);
        Assert.IsFalse(Directory.Exists(compensatedRoot));
    }
}
