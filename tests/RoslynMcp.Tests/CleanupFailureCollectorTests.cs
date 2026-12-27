using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

[TestClass]
public sealed class CleanupFailureCollectorTests
{
    [TestMethod]
    public async Task RunAsync_DisposalFailureRemainsObservableAndLaterStepsStillRun()
    {
        var laterStepRan = false;
        var disposalFailure = new InvalidOperationException("injected workspace disposal failure");

        var aggregate = await Assert.ThrowsExactlyAsync<AggregateException>(async () =>
            await CleanupFailureCollector.RunAsync(
                "cleanup failed",
                CleanupFailureCollector.FromAction(() => throw disposalFailure),
                CleanupFailureCollector.FromAction(() => laterStepRan = true)));

        Assert.IsTrue(laterStepRan, "A failed disposal must not prevent later cleanup steps.");
        Assert.HasCount(1, aggregate.InnerExceptions);
        Assert.AreSame(disposalFailure, aggregate.InnerExceptions[0]);
    }

    [TestMethod]
    public async Task DeleteDirectoriesAsync_UnexpectedFailureIsReportedAndLaterDirectoryStillRuns()
    {
        var visited = new List<string>();
        var cleanupFailure = new UnauthorizedAccessException("injected fixture cleanup failure");

        var aggregate = await Assert.ThrowsExactlyAsync<AggregateException>(async () =>
            await CleanupFailureCollector.DeleteDirectoriesAsync(
                ["first", "second"],
                directory =>
                {
                    visited.Add(directory);
                    if (directory == "first")
                    {
                        throw cleanupFailure;
                    }
                }));

        CollectionAssert.AreEqual(new[] { "first", "second" }, visited);
        Assert.HasCount(1, aggregate.InnerExceptions);
        Assert.AreSame(cleanupFailure, aggregate.InnerExceptions[0]);
    }

    [TestMethod]
    public async Task DeleteDirectoriesAsync_RealFileSystemFailureIsReportedAndLaterDirectoryStillRuns()
    {
        var root1 = Path.Combine(TestTempRoot.Current, nameof(CleanupFailureCollectorTests), Guid.NewGuid().ToString("N"));
        var root2 = Path.Combine(TestTempRoot.Current, nameof(CleanupFailureCollectorTests), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root1);
        Directory.CreateDirectory(root2);
        var expectedFailure = new IOException("Injected delete failure.");
        try
        {
            var ex = await Assert.ThrowsExactlyAsync<AggregateException>(async () =>
                await CleanupFailureCollector.DeleteDirectoriesAsync(
                    [root1, root2],
                    root =>
                    {
                        if (string.Equals(root, root1, StringComparison.Ordinal))
                        {
                            throw expectedFailure;
                        }

                        Directory.Delete(root, recursive: true);
                    }));

            Assert.AreEqual(1, ex.InnerExceptions.Count);
            Assert.AreSame(expectedFailure, ex.InnerExceptions[0]);
            Assert.IsFalse(Directory.Exists(root2),
                "The second root's delete must still be attempted despite the first root's failure.");
        }
        finally
        {
            TestFixtureFileSystem.DeleteDirectoryIfExists(root1);
            TestFixtureFileSystem.DeleteDirectoryIfExists(root2);
        }
    }

    [TestMethod]
    public async Task RunAfterFailureAsync_PrimaryAndCleanupFailuresRemainObservable()
    {
        var primaryFailure = new InvalidOperationException("injected assertion failure");
        var cleanupFailure = new UnauthorizedAccessException("injected cleanup failure");

        var aggregate = await Assert.ThrowsExactlyAsync<AggregateException>(async () =>
            await CleanupFailureCollector.RunAfterFailureAsync(
                "operation and cleanup failed",
                primaryFailure,
                CleanupFailureCollector.FromAction(() => throw cleanupFailure)));

        CollectionAssert.AreEqual(
            new Exception[] { primaryFailure, cleanupFailure },
            aggregate.InnerExceptions.ToArray());
    }
}
