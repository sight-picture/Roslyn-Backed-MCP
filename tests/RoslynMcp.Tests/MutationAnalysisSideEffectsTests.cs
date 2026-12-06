using Microsoft.Extensions.Logging.Abstractions;
using RoslynMcp.Core.Models;
using RoslynMcp.Roslyn.Helpers;
using RoslynMcp.Roslyn.Services;

namespace RoslynMcp.Tests;

// donotparallelize-audit-wave-16: [DoNotParallelize] removed. ClassInit writes its fixtures only into a
// private GUID-named sample copy under TestTempRoot.Current (CreateSampleSolutionCopy) before loading it;
// every test then performs read-only FindTypeMutationsAsync analysis on that class-owned workspace, and
// ClassCleanup closes only its own WorkspaceId — no shared workspace, static, or process-global mutation.
// The same private-copy LoadAsync/Close pattern already runs in parallel (e.g. MoveTypeDiskStateTests).
// Verified with 3x runs alone, 3x alongside its wave-16 siblings, and 3x in a concurrent fixture-copy mix.
[TestClass]
public sealed class MutationAnalysisSideEffectsTests : SharedWorkspaceTestBase
{
    private static string CopiedRoot { get; set; } = null!;
    private static string CopiedSolutionPath { get; set; } = null!;
    private static string WorkspaceId { get; set; } = null!;

    [ClassInitialize]
    public static async Task ClassInit(TestContext _)
    {
        InitializeServices();
        CopiedSolutionPath = CreateSampleSolutionCopy();
        CopiedRoot = Path.GetDirectoryName(CopiedSolutionPath)!;

        // Fixture #1: a file-IO-only class (no instance-field reassignment) — the canonical
        // case from the 2026-04-07 FirewallAnalyzer audit. Pre-fix find_type_mutations
        // returned zero mutating members because IsMutatingMember only checked
        // IAssignmentOperation on instance fields. After the side-effect classifier lands,
        // every public method that calls File.WriteAllText/Delete/etc. is reported with
        // MutationScopes containing IO.
        var ioPath = Path.Combine(CopiedRoot, "SampleLib", "FileSnapshotStoreSample.cs");
        await File.WriteAllTextAsync(ioPath, """
namespace SampleLib;

using System.IO;

public class FileSnapshotStoreSample
{
    private readonly string _root;

    public FileSnapshotStoreSample(string root)
    {
        _root = root;
    }

    public void WriteManifest(string content)
    {
        File.WriteAllText(Path.Combine(_root, "manifest.txt"), content);
    }

    public void DeleteManifest()
    {
        File.Delete(Path.Combine(_root, "manifest.txt"));
    }

    public string ReadManifest()
    {
        return File.ReadAllText(Path.Combine(_root, "manifest.txt"));
    }
}

public static class FileSnapshotStoreSampleCaller
{
    public static void Persist(FileSnapshotStoreSample store)
    {
        store.WriteManifest("content");
    }
}
""", CancellationToken.None);

        // Fixture #3: a lifecycle-manager class that mutates a ConcurrentDictionary field via
        // TryAdd / TryRemove / indexer-write / Clear across sync + async methods. Regression
        // guard for find-type-mutations-undercounts-lifecycle-writes — pre-fix only the Clear()
        // call in DisposeAll was detected because TryAdd / TryRemove were not in the mutator
        // name list and indexer-writes were not recognized as collection mutations.
        var lifecyclePath = Path.Combine(CopiedRoot, "SampleLib", "LifecycleManagerSample.cs");
        await File.WriteAllTextAsync(lifecyclePath, """
namespace SampleLib;

using System.Collections.Concurrent;
using System.Threading;
using System.Threading.Tasks;

public class LifecycleManagerSample
{
    private readonly ConcurrentDictionary<string, string> _sessions = new();

    public async Task<string> LoadAsync(string path, CancellationToken ct)
    {
        await Task.Yield();
        var id = System.Guid.NewGuid().ToString();
        _sessions.TryAdd(id, path);
        return id;
    }

    public async Task ReloadAsync(string id, CancellationToken ct)
    {
        await Task.Yield();
        _sessions[id] = "reloaded";
    }

    public bool Close(string id)
    {
        return _sessions.TryRemove(id, out _);
    }

    public void DisposeAll()
    {
        _sessions.Clear();
    }
}
""", CancellationToken.None);

        // Fixture #2: a no-side-effect computational class — should report zero mutations.
        var pureClassPath = Path.Combine(CopiedRoot, "SampleLib", "PureComputeSample.cs");
        await File.WriteAllTextAsync(pureClassPath, """
namespace SampleLib;

public class PureComputeSample
{
    private readonly int _multiplier;

    public PureComputeSample(int multiplier)
    {
        _multiplier = multiplier;
    }

    public int Compute(int input)
    {
        return input * _multiplier;
    }
}
""", CancellationToken.None);

        // Fixture #4: a compound-mutation class whose SyncEntryAsync performs BOTH a
        // ConcurrentDictionary.TryAdd (CollectionWrite) AND a File.WriteAllText (IO).
        // Pre-fix ClassifyMethodMutationScope short-circuited on the side-effect scope and
        // returned only "IO", masking the CollectionWrite signal. Regression guard for
        // gh #741 — MutationScopes must surface every applicable scope rather than only
        // the highest-severity one.
        var compoundPath = Path.Combine(CopiedRoot, "SampleLib", "CompoundMutationSample.cs");
        await File.WriteAllTextAsync(compoundPath, """
namespace SampleLib;

using System.Collections.Concurrent;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

public class CompoundMutationSample
{
    private readonly ConcurrentDictionary<string, string> _entries = new();

    public async Task SyncEntryAsync(string path, string content, CancellationToken ct)
    {
        await Task.Yield();
        File.WriteAllText(path, content);
        _entries.TryAdd(path, content);
    }
}
""", CancellationToken.None);

        await WriteReceiverFixturesAsync();
        await WriteCollectionReceiverFixtureAsync();

        var status = await WorkspaceManager.LoadAsync(CopiedSolutionPath, CancellationToken.None);
        WorkspaceId = status.WorkspaceId;
    }

    private static Task WriteCollectionReceiverFixtureAsync() =>
        File.WriteAllTextAsync(Path.Combine(CopiedRoot, "SampleLib", "CollectionReceiverSample.cs"), """
namespace SampleLib;

using System.Collections.Generic;
using System.Runtime.CompilerServices;

public sealed class CollectionReceiverSample
{
    private readonly List<int> _items = new() { 0, 0 };
    private readonly RangeIndexer _range = new();
    private readonly CustomCollection _custom = new();
    private readonly int[][] _jagged = { new int[2] };
    private readonly InlineBuffer[] _buffers = new InlineBuffer[1];
    private readonly List<int>[] _arrOfLists = { new() };
    private readonly List<List<int>> _nestedLists = new() { new() };
    private readonly List<MutableValue> _values = new() { default };
    private InlineBuffer _buffer;

    private int Count => _items.Count;
    private int this[int index]
    {
        get => _items[index];
        set => _items[index] = value;
    }

    public void WriteFromEnd() => _items[^1] = 1;
    public void WriteThisFromEnd() => this[^1] = 1;
    public void WriteRange() => _range[0..1] = 1;
    public void WriteInline() => _buffer[0] = 1;
    public void WriteInlineFromEnd() => _buffer[^1]++;
    public void WriteCustom() => _custom.Add(1);
    public void WriteJagged() => _jagged[0][1] = 1;
    public void WriteInlineInArray() => _buffers[0][0] = 1;
    public void WriteArrayOfLists() => _arrOfLists[0].Add(1);
    public void WriteNestedFromEnd() => _nestedLists[^1].Add(1);
    public void WrongValueCopy() => _values[^1].Add(1);
    public void WrongFromEnd(List<int> items) => items[^1] = 1;
    public void WrongRange(RangeIndexer range) => range[0..1] = 1;
    public void WrongInline(InlineBuffer buffer) => buffer[0] = 1;

    public int ProbeImplicit() => Add(1);
    private int ProbeExplicit() => this.Add(1);
    public int ProbePeer(CollectionReceiverSample peer) => peer.Add(1);
    public int ProbeAlias()
    {
        var alias = this;
        return alias.Add(1);
    }
    private int Add(int value) => value + 1;

    [InlineArray(2)]
    public struct InlineBuffer
    {
        private int _element0;
    }

    public sealed class RangeIndexer
    {
        private readonly int[] _items = new int[2];
        public int Length => _items.Length;
        public ref int Slice(int start, int length) => ref _items[start];
    }

    private sealed class CustomCollection
    {
        private readonly List<int> _entries = new();
        public void Add(int value) => _entries.Add(value);
    }

    public struct MutableValue
    {
        private int _value;
        public void Add(int value) => _value += value;
    }
}

public sealed class CollectionSubclassSample : List<int>
{
    public void Record() => this.Add(1);
    public void RecordImplicit() => Add(1);
    public void RecordPeer(CollectionSubclassSample peer) => peer.Add(1);
    public void WrongLocal()
    {
        var local = new List<int>();
        local.Add(1);
    }
}
""", CancellationToken.None);

    private static async Task WriteReceiverFixturesAsync()
    {
        var sampleLib = Path.Combine(CopiedRoot, "SampleLib");
        await File.WriteAllTextAsync(Path.Combine(sampleLib, "DeclarationSlotSample.cs"), """
namespace SampleLib;

using System.Collections.Generic;

public class DeclarationSlotSample
{
    private Dictionary<int, int>? _syntaxSlots;

    public bool Matches(int input)
    {
        var pending = new Stack<int>();
        pending.Push(input);
        return pending.TryPop(out var item) && item == input;
    }

    private int GetDeclarationSlot() => (_syntaxSlots ??= new() { [0] = 1 })[0];
}
""", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(sampleLib, "MutationReceiverSample.cs"), """
namespace SampleLib;

using System;
using System.Collections.Generic;
using System.IO;

public class MutationReceiverBase
{
    protected int BaseValue;
}

public sealed partial class MutationReceiverSample : MutationReceiverBase
{
    private int _counter;
    private int Value { get; set; }
    private readonly int[] _array = new int[2];
    private readonly IDictionary<int, int> _dictionary = new Dictionary<int, int>();
    private readonly List<int>? _list = new();
    private readonly Holder _holder = new();
    private readonly Convertible _convertible = new();
    private readonly Mutable _mutable;
    private static readonly List<int> StaticItems = new();

    private int this[int index]
    {
        get => _array[index];
        set => _array[index] = value;
    }

    public partial int Recalculate();
    public void WriteFields() => (_counter, Value) = (1, 2);
    public void WritePeer(MutationReceiverSample peer) => peer.Value = 1;
    public void IncrementBase() => base.BaseValue++;
    public void WriteIndex() => this[0] = 1;
    public void WriteArray() => _array[0]++;
    public void WriteNested() => _holder.Items.Add(1);
    public void WriteCast() => ((ICollection<int>)_list!).Add(1);
    public void WriteConditional() => _list?.Add(1);
    public bool WriteReduced() => _dictionary.TryAdd(1, 2);
    public bool WriteAlias()
    {
        var alias = _dictionary;
        var next = alias;
        return next.TryAdd(1, 2);
    }

    public event Action? Changed;
    private static event Action? StaticChanged;
    public void Subscribe(Action handler) => Changed += handler;
    public void WrongStaticEvent(Action handler) => StaticChanged += handler;
    public void WrongPeerEvent(Other peer, Action handler) => peer.Changed += handler;

    private void DirectWithDeferredIO(string path)
    {
        _counter++;
        Action deferred = () => File.WriteAllText(path, "");
    }

    private void DirectWithDirectIO(string path)
    {
        _counter++;
        File.WriteAllText(path, "");
    }

    private Action DeferredWrite() => () => _counter = 1;
    private Action DeferredIO(string path) => () => File.WriteAllText(path, "");
    private void DeferredLocalFunction()
    {
        void Deferred() => _counter = 2;
    }
    private void OnlyIO(string path) => File.WriteAllText(path, "");
    public Action PublicDeferredWrite() => () => _counter = 1;
    public Action PublicDeferredIO(string path) => () => File.WriteAllText(path, "");
    public void UpdateByName() { }

    public int LocalShadow()
    {
        var _counter = 0;
        _counter = 1;
        return _counter;
    }

    public int ParameterShadow(int _counter) => _counter = 1;
    public void WrongReceiver(Other peer) => peer._counter = 1;
    public void WrongCast(object peer) => ((MutationReceiverSample)peer)._counter = 1;
    public void WrongTemporary() => new MutationReceiverSample()._counter = 1;
    public void WrongTemporaryLocal()
    {
        var peer = new MutationReceiverSample();
        peer._counter = 1;
    }
    public MutationReceiverSample WrongObjectInitializer() => new() { Value = 1 };
    public void WrongArray(int[] input) => input[0] = 1;
    public bool WrongReduced(IDictionary<int, int> input) => input.TryAdd(1, 2);
    public bool WrongStaticForm() => CollectionExtensions.TryAdd(_dictionary, 1, 2);
    public void WrongStaticValue() => StaticItems.Add(1);
    public void WrongConversion() => ((List<int>)_convertible).Add(1);
    public void WrongCopy()
    {
        var copy = _mutable;
        copy.Add(1);
    }
    public void WrongReassignedAlias()
    {
        var alias = _dictionary;
        alias = new Dictionary<int, int>();
        alias.TryAdd(1, 2);
    }
    public void WrongRefAlias()
    {
        var alias = _dictionary;
        Replace(ref alias);
        alias.TryAdd(1, 2);
    }
    public void WrongRefLocalAlias()
    {
        var alias = _dictionary;
        ref var reference = ref alias;
        reference = new Dictionary<int, int>();
        alias.TryAdd(1, 2);
    }
    public void WrongCapturedAlias()
    {
        var alias = _dictionary;
        void Rebind() => (alias, _) = (new Dictionary<int, int>(), 0);
        Rebind();
        alias.TryAdd(1, 2);
    }

    private static void Replace(ref IDictionary<int, int> value) => value = new Dictionary<int, int>();
    private sealed class Holder
    {
        public List<int> Items { get; } = new();
    }
    public sealed class Other
    {
        public int _counter;
        public event Action? Changed;
    }
    private sealed class Convertible
    {
        public static explicit operator List<int>(Convertible _) => new();
    }
    private struct Mutable
    {
        private int _value;
        public void Add(int value) => _value += value;
    }
}
""", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(sampleLib, "MutationReceiverImplementation.cs"), """
namespace SampleLib;

public sealed partial class MutationReceiverSample
{
    public partial int Recalculate() => _counter += 1;
}
""", CancellationToken.None);
        await File.WriteAllTextAsync(Path.Combine(sampleLib, "MutationReceiverCaller.cs"), """
namespace SampleLib;

public sealed class MutationReceiverCaller
{
    public MutationReceiverCaller(MutationReceiverSample target)
    {
        target.Recalculate();
    }

    public static void Invoke(MutationReceiverSample target)
    {
        target.Recalculate();
    }
}
""", CancellationToken.None);
    }

    [ClassCleanup]
    public static void ClassCleanup()
    {
        try
        {
            if (WorkspaceId is not null)
            {
                WorkspaceManager.Close(WorkspaceId);
            }
        }
        finally
        {
            DeleteDirectoryIfExists(CopiedRoot);
            DisposeServices();
        }
    }

    [TestMethod]
    public async Task FindTypeMutations_FileIOClass_FlagsWriteMethodsAsIO()
    {
        var locator = SymbolLocator.ByMetadataName("SampleLib.FileSnapshotStoreSample");
        var result = await MutationAnalysisService.FindTypeMutationsAsync(WorkspaceId, locator, CancellationToken.None);

        Assert.IsNotNull(result, "FileSnapshotStoreSample should resolve to a named type.");

        var writeManifest = result.MutatingMembers.FirstOrDefault(m => m.Name == "WriteManifest");
        Assert.IsNotNull(writeManifest, "WriteManifest should be flagged as a mutating member after the side-effect classifier lands.");
        CollectionAssert.Contains(writeManifest.MutationScopes.ToList(), SideEffectClassifier.Scopes.IO,
            "File.WriteAllText should classify as IO.");
        var externalCaller = writeManifest.ExternalCallers.Single(
            caller => caller.Location.ContainingMember?.Contains("FileSnapshotStoreSampleCaller.Persist", StringComparison.Ordinal) == true);
        Assert.IsNotNull(externalCaller.Location);
        Assert.AreEqual(externalCaller.CallerPhase, externalCaller.Location.Classification);

        var deleteManifest = result.MutatingMembers.FirstOrDefault(m => m.Name == "DeleteManifest");
        Assert.IsNotNull(deleteManifest);
        CollectionAssert.Contains(deleteManifest.MutationScopes.ToList(), SideEffectClassifier.Scopes.IO,
            "File.Delete should classify as IO.");
    }

    [TestMethod]
    public async Task FindTypeMutations_CompoundIOAndCollectionWrite_ReportsBothScopes()
    {
        // Regression guard for gh #741: the classifier returned at the
        // first catalogued side effect, so a method performing
        // BOTH IO (File.WriteAllText) and CollectionWrite (ConcurrentDictionary.TryAdd)
        // reported only "IO". The single-scope `MutationScope` string field has been
        // replaced by `MutationScopes` (IReadOnlyList<string>) which must surface every
        // applicable scope.
        var locator = SymbolLocator.ByMetadataName("SampleLib.CompoundMutationSample");
        var result = await MutationAnalysisService.FindTypeMutationsAsync(WorkspaceId, locator, CancellationToken.None);

        Assert.IsNotNull(result, "CompoundMutationSample should resolve to a named type.");

        var syncEntry = result.MutatingMembers.FirstOrDefault(m => m.Name == "SyncEntryAsync");
        Assert.IsNotNull(syncEntry, "SyncEntryAsync should be flagged as a mutating member (File.WriteAllText + TryAdd).");

        var scopes = syncEntry.MutationScopes.ToList();
        CollectionAssert.Contains(scopes, SideEffectClassifier.Scopes.IO,
            $"SyncEntryAsync should report IO for File.WriteAllText. Got: [{string.Join(", ", scopes)}]");
        CollectionAssert.Contains(scopes, SideEffectClassifier.Scopes.CollectionWrite,
            $"SyncEntryAsync should report CollectionWrite for _entries.TryAdd. Got: [{string.Join(", ", scopes)}]");
    }

    [TestMethod]
    public async Task FindTypeMutations_LifecycleManager_FlagsAsyncCollectionMutators()
    {
        var locator = SymbolLocator.ByMetadataName("SampleLib.LifecycleManagerSample");
        var result = await MutationAnalysisService.FindTypeMutationsAsync(WorkspaceId, locator, CancellationToken.None);

        Assert.IsNotNull(result, "LifecycleManagerSample should resolve to a named type.");

        // Regression: at least LoadAsync (TryAdd), ReloadAsync (indexer-write), Close (TryRemove),
        // DisposeAll (Clear) — four mutating members. Pre-fix only DisposeAll was detected because
        // TryAdd/TryRemove were missing from the collection-mutator name list and indexer-writes
        // were not recognized as collection mutations.
        var mutatorNames = result.MutatingMembers.Select(m => m.Name).ToHashSet();
        Assert.IsTrue(mutatorNames.Contains("LoadAsync"),
            $"LoadAsync (TryAdd in async body) should be flagged. Got: [{string.Join(", ", mutatorNames)}]");
        Assert.IsTrue(mutatorNames.Contains("ReloadAsync"),
            $"ReloadAsync (indexer-write in async body) should be flagged. Got: [{string.Join(", ", mutatorNames)}]");
        Assert.IsTrue(mutatorNames.Contains("Close"),
            $"Close (TryRemove) should be flagged. Got: [{string.Join(", ", mutatorNames)}]");
        Assert.IsTrue(mutatorNames.Contains("DisposeAll"),
            $"DisposeAll (Clear) should be flagged. Got: [{string.Join(", ", mutatorNames)}]");
        Assert.IsTrue(result.MutatingMembers.Count >= 4,
            $"Expected at least 4 mutating members on LifecycleManagerSample, got {result.MutatingMembers.Count}.");
    }

    [TestMethod]
    public async Task FindTypeMutations_PureComputeClass_ReportsZeroMutations()
    {
        var locator = SymbolLocator.ByMetadataName("SampleLib.PureComputeSample");
        var result = await MutationAnalysisService.FindTypeMutationsAsync(WorkspaceId, locator, CancellationToken.None);

        Assert.IsNotNull(result);
        Assert.AreEqual(0, result.MutatingMembers.Count,
            "PureComputeSample has no settable properties, no field writes, and no side-effect calls — should report zero mutations.");
    }

    [TestMethod]
    public async Task FindTypeMutations_PrivateCoalescingAssignment_ReportsFieldWrite()
    {
        var result = await FindMutationsAsync("DeclarationSlotSample");

        var member = result.MutatingMembers.SingleOrDefault(m => m.Name == "GetDeclarationSlot");
        Assert.IsNotNull(member, "The private method writes the instance field with ??=.");
        CollectionAssert.AreEqual(new[] { "FieldWrite" }, member.MutationScopes.ToArray());
        Assert.HasCount(0, member.ExternalCallers);
    }

    [TestMethod]
    public async Task FindTypeMutations_FreshLocalStack_ReportsNoCollectionWrite()
    {
        var result = await FindMutationsAsync("DeclarationSlotSample");

        Assert.IsFalse(result.MutatingMembers.Any(m => m.Name == "Matches"),
            "Push and TryPop only change the local stack.");
    }

    [TestMethod]
    public async Task FindTypeMutations_BoundReceivers_ReportsOnlyOwnedWritesAndExistingPublicScopes()
    {
        var result = await FindMutationsAsync("MutationReceiverSample");

        CollectionAssert.AreEquivalent(new[]
        {
            "DirectWithDeferredIO:FieldWrite",
            "DirectWithDirectIO:IO,FieldWrite",
            "IncrementBase:FieldWrite",
            "PublicDeferredIO:IO",
            "PublicDeferredWrite:FieldWrite",
            "Recalculate:FieldWrite",
            "Subscribe:FieldWrite",
            "UpdateByName:FieldWrite",
            "WriteAlias:CollectionWrite",
            "WriteArray:CollectionWrite",
            "WriteCast:CollectionWrite",
            "WriteConditional:CollectionWrite",
            "WriteFields:FieldWrite",
            "WriteIndex:CollectionWrite",
            "WriteNested:CollectionWrite",
            "WritePeer:FieldWrite",
            "WriteReduced:CollectionWrite",
        }, result.MutatingMembers.Select(m => $"{m.Name}:{string.Join(",", m.MutationScopes)}").ToArray());
    }

    [TestMethod]
    [DataRow("CollectionReceiverSample", "WriteFromEnd")]
    [DataRow("CollectionReceiverSample", "WriteThisFromEnd")]
    [DataRow("CollectionReceiverSample", "WriteRange")]
    [DataRow("CollectionReceiverSample", "WriteInline")]
    [DataRow("CollectionReceiverSample", "WriteInlineFromEnd")]
    [DataRow("CollectionReceiverSample", "WriteCustom")]
    // Inherited framework collection mutators bound on the analyzed instance itself.
    [DataRow("CollectionSubclassSample", "Record")]
    [DataRow("CollectionSubclassSample", "RecordImplicit")]
    [DataRow("CollectionSubclassSample", "RecordPeer")]
    // Element and indexer paths nested inside owned state.
    [DataRow("CollectionReceiverSample", "WriteJagged")]
    [DataRow("CollectionReceiverSample", "WriteInlineInArray")]
    [DataRow("CollectionReceiverSample", "WriteArrayOfLists")]
    [DataRow("CollectionReceiverSample", "WriteNestedFromEnd")]
    public async Task FindTypeMutations_OwnedCollectionReceivers_ReportCollectionWrite(string typeName, string name)
    {
        var result = await FindMutationsAsync(typeName);

        var member = result.MutatingMembers.SingleOrDefault(m => m.Name == name);
        Assert.IsNotNull(member, $"{name} writes to an owned collection receiver.");
        CollectionAssert.AreEqual(new[] { "CollectionWrite" }, member.MutationScopes.ToArray());
    }

    [TestMethod]
    [DataRow("CollectionReceiverSample", "WrongFromEnd")]
    [DataRow("CollectionReceiverSample", "WrongRange")]
    [DataRow("CollectionReceiverSample", "WrongInline")]
    [DataRow("CollectionReceiverSample", "ProbeImplicit")]
    [DataRow("CollectionReceiverSample", "ProbeExplicit")]
    [DataRow("CollectionReceiverSample", "ProbePeer")]
    [DataRow("CollectionReceiverSample", "ProbeAlias")]
    [DataRow("CollectionSubclassSample", "WrongLocal")]
    [DataRow("CollectionReceiverSample", "WrongValueCopy")]
    public async Task FindTypeMutations_UnownedIndicesAndCallsOnTypeRoot_DoNotReportCollectionWrite(string typeName, string name)
    {
        var result = await FindMutationsAsync(typeName);

        Assert.IsFalse(result.MutatingMembers.Any(m => m.Name == name), $"{name} has no owned collection write.");
    }

    [TestMethod]
    public async Task FindTypeMutations_PartialImplementation_PreservesDefinitionAndCallerSpans()
    {
        var result = await FindMutationsAsync("MutationReceiverSample");

        var member = result.MutatingMembers.SingleOrDefault(m => m.Name == "Recalculate");
        Assert.IsNotNull(member, "The partial implementation updates the instance field.");
        CollectionAssert.AreEqual(new[] { "FieldWrite" }, member.MutationScopes.ToArray());
        Assert.AreEqual(Path.Combine(CopiedRoot, "SampleLib", "MutationReceiverSample.cs"), member.FilePath);
        Assert.AreEqual(30, member.Line);
        Assert.HasCount(2, member.ExternalCallers);
        AssertCaller("Construction", "SampleLib.MutationReceiverCaller.MutationReceiverCaller(SampleLib.MutationReceiverSample)", 7);
        AssertCaller("PostConstruction", "SampleLib.MutationReceiverCaller.Invoke(SampleLib.MutationReceiverSample)", 12);

        void AssertCaller(string phase, string containingMember, int line)
        {
            var caller = member.ExternalCallers.Single(c => c.CallerPhase == phase);
            var location = caller.Location;
            Assert.AreEqual(phase, location.Classification);
            Assert.AreEqual(Path.Combine(CopiedRoot, "SampleLib", "MutationReceiverCaller.cs"), location.FilePath);
            Assert.AreEqual(containingMember, location.ContainingMember);
            Assert.AreEqual(line, location.StartLine);
            Assert.AreEqual(line, location.EndLine);
            Assert.AreEqual(16, location.StartColumn);
            Assert.AreEqual(27, location.EndColumn);
        }
    }

    [TestMethod]
    [TestCategory("RepoSolution")]
    public async Task FindTypeMutations_ReferencedProject_BindsBothLocatorsToTheDeclaringCompilation()
    {
        using var watcher = new FileWatcherService(NullLogger<FileWatcherService>.Instance);
        using var manager = new WorkspaceManager(NullLogger<WorkspaceManager>.Instance, new PreviewStore(), watcher);
        using var cache = new CompilationCache(manager);
        var service = new MutationAnalysisService(manager, cache);
        var workspace = await manager.LoadAsync(Path.Combine(RepositoryRootPath, "RoslynMcp.slnx"), CancellationToken.None);
        var byName = await service.FindTypeMutationsAsync(workspace.WorkspaceId,
            SymbolLocator.ByMetadataName("RoslynMcp.Roslyn.Helpers.SharedExpressionBindings"), CancellationToken.None);
        Assert.IsNotNull(byName?.Type.Location);
        var declaration = byName.Type.Location;
        var byPosition = await service.FindTypeMutationsAsync(workspace.WorkspaceId,
            SymbolLocator.BySource(declaration.FilePath, declaration.StartLine, declaration.StartColumn), CancellationToken.None);
        Assert.IsNotNull(byPosition);

        AssertDeclarationSlot(byPosition);
        AssertDeclarationSlot(byName);

        static void AssertDeclarationSlot(TypeMutationDto result)
        {
            var member = result.MutatingMembers.SingleOrDefault();
            Assert.IsNotNull(member, "The resolved type's declaration contains the private coalescing write.");
            Assert.AreEqual("GetDeclarationSlot", member.Name);
            CollectionAssert.AreEqual(new[] { "FieldWrite" }, member.MutationScopes.ToArray());
            Assert.HasCount(0, member.ExternalCallers);
        }
    }

    private static async Task<TypeMutationDto> FindMutationsAsync(string typeName)
    {
        var locator = SymbolLocator.ByMetadataName($"SampleLib.{typeName}");
        var result = await MutationAnalysisService.FindTypeMutationsAsync(WorkspaceId, locator, CancellationToken.None);
        Assert.IsNotNull(result);
        return result;
    }
}
