using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Services;
using RoslynMcp.Roslyn.Contracts;
using RoslynMcp.Roslyn.Services;
using RoslynMcp.Tests.Helpers;

namespace RoslynMcp.Tests;

/// <summary>
/// per-workspace-caches-publish-after-close: no cache outside <see cref="WorkspaceManager"/> may keep an
/// entry for a workspace that closed while a caller was still working on it. Every test drives a REAL
/// manager; a hook lands the close between a service's read and its publish. Tests marked Control pin
/// what the publish guard must not break.
/// </summary>
[TestClass]
public sealed class WorkspaceCacheCloseRaceTests
{
    [TestMethod]
    public Task DiScan_CloseBetweenVersionReadAndPublish_LeavesNoBucket() =>
        RealWorkspaceLifecycleFixture.RunAsync(1, async (manager, paths) =>
        {
            var id = await LoadAsync(manager, paths[0]);
            var hooks = new LifecycleHookWorkspaceManager(manager);
            using var compilationCache = new CompilationCache(manager);
            var service = new DiRegistrationService(
                hooks, compilationCache, NullLogger<DiRegistrationService>.Instance);
            var closed = false;
            hooks.AfterGetCurrentVersion = workspaceId => closed = manager.Close(workspaceId);

            await Assert.ThrowsAsync<KeyNotFoundException>(() =>
                service.GetDiRegistrationsAsync(id, null, CancellationToken.None));

            Assert.IsTrue(closed);
            Assert.AreEqual(0, service.CachedWorkspaceCount);
        });

    [TestMethod]
    public Task MsBuildEvaluation_CloseBetweenVersionReadAndPublish_LeavesNoBucket() =>
        RealWorkspaceLifecycleFixture.RunAsync(1, async (manager, paths) =>
        {
            var id = await LoadAsync(manager, paths[0]);
            var hooks = new LifecycleHookWorkspaceManager(manager);
            var service = new MsBuildEvaluationService(hooks);
            var closed = false;
            hooks.AfterGetCurrentVersion = workspaceId => closed = manager.Close(workspaceId);

            var result = await service.EvaluatePropertyAsync(id, "SampleLib", "AssemblyName", CancellationToken.None);

            Assert.IsTrue(closed);
            Assert.AreEqual("SampleLib", result.EvaluatedValue, "The in-flight caller still receives its result.");
            Assert.AreEqual(0, service.CachedWorkspaceCount);
        });

    [TestMethod]
    public Task Control_MsBuildEvaluation_LiveWorkspaceKeepsItsBucketUntilClose() =>
        RealWorkspaceLifecycleFixture.RunAsync(1, async (manager, paths) =>
        {
            var id = await LoadAsync(manager, paths[0]);
            var service = new MsBuildEvaluationService(manager);

            await service.EvaluatePropertyAsync(id, "SampleLib", "AssemblyName", CancellationToken.None);
            Assert.AreEqual(1, service.CachedWorkspaceCount);

            Assert.IsTrue(manager.Close(id));
            Assert.AreEqual(0, service.CachedWorkspaceCount);
        });

    [TestMethod]
    public Task Compilation_CloseBetweenVersionReadAndPublish_LeavesNoEntry() =>
        RealWorkspaceLifecycleFixture.RunAsync(1, async (manager, paths) =>
        {
            var id = await LoadAsync(manager, paths[0]);
            var project = manager.GetCurrentSolution(id).Projects.First(p => p.Name == "SampleLib");
            var hooks = new LifecycleHookWorkspaceManager(manager);
            using var cache = new CompilationCache(hooks);
            var closed = false;
            hooks.AfterGetCurrentVersion = workspaceId => closed = manager.Close(workspaceId);

            var compilation = await cache.GetCompilationAsync(id, project, CancellationToken.None);

            Assert.IsTrue(closed);
            Assert.IsNotNull(compilation, "The in-flight caller still receives its result.");
            Assert.AreEqual(0, cache.CachedEntryCount);
        });

    [TestMethod]
    public Task RenameHint_IsReleasedWhenItsWorkspaceCloses() =>
        RealWorkspaceLifecycleFixture.RunAsync(2, async (manager, paths) =>
        {
            var closing = await LoadAsync(manager, paths[0]);
            var surviving = await LoadAsync(manager, paths[1]);
            var resolver = new PostApplySymbolResolver(manager);
            resolver.RegisterRename("closing-token", Hint(closing));
            resolver.RegisterRename("surviving-token", Hint(surviving));
            Assert.AreEqual(2, resolver.PendingHintCount, "Precondition: hints for live workspaces are kept.");

            Assert.IsTrue(manager.Close(closing));

            Assert.AreEqual(1, resolver.PendingHintCount);
        });

    [TestMethod]
    public Task RenameHint_RegisteredAfterClose_IsNotKept() =>
        RealWorkspaceLifecycleFixture.RunAsync(1, async (manager, paths) =>
        {
            var id = await LoadAsync(manager, paths[0]);
            var resolver = new PostApplySymbolResolver(manager);
            Assert.IsTrue(manager.Close(id));

            resolver.RegisterRename("late-token", Hint(id));

            Assert.AreEqual(0, resolver.PendingHintCount);
        });

    [TestMethod]
    public Task ExecutionGate_CloseBeforeLockLookup_LeavesNoLock() =>
        RealWorkspaceLifecycleFixture.RunAsync(1, async (manager, paths) =>
        {
            var id = await LoadAsync(manager, paths[0]);
            var hooks = new LifecycleHookWorkspaceManager(manager);
            using var gate = new WorkspaceExecutionGate(new ExecutionGateOptions(), hooks);
            var closed = false;
            hooks.AfterContainsWorkspace = workspaceId =>
            {
                hooks.AfterContainsWorkspace = null;
                closed = manager.Close(workspaceId);
            };

            await Assert.ThrowsAsync<KeyNotFoundException>(() =>
                gate.RunReadAsync(id, _ => Task.FromResult(0), CancellationToken.None));

            Assert.IsTrue(closed);
            Assert.AreEqual(0, gate.TrackedLockCount);
        });

    private static async Task<string> LoadAsync(IWorkspaceManager manager, string path) =>
        (await manager.LoadAsync(path, EvictPolicy.Strict, CancellationToken.None)).WorkspaceId;

    private static PostApplyRenameHint Hint(string workspaceId) => new(workspaceId, "Sample.cs", 1, 1, "Renamed");
}
