using System.ComponentModel;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Catalog;
using ModelContextProtocol.Server;

namespace RoslynMcp.Host.Stdio.Tools;

/// <summary>
/// Item 7 (v1.18, <c>agent-symbol-refactor-unified-preview</c>): one composite preview that
/// chains rename + edit + restructure operations in order. Each op sees the rewritten state
/// from earlier ops; the final accumulator is stored under one preview token.
/// </summary>
[McpServerToolType]
public static class SymbolRefactorTools
{
    /// <remarks>
    /// Each operation is <c>{ kind: 'rename'|'edit'|'restructure', ... }</c>; see
    /// <see cref="ISymbolRefactorService"/> for the per-kind field shape. Later operations see the
    /// rewritten state produced by earlier ones, and the accumulated result is stored under a
    /// single preview token.
    /// </remarks>
    [McpServerTool(Name = "symbol_refactor_preview", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false),
     McpToolMetadata("refactoring", "experimental", true, false,
        "Composite preview chaining rename + edit + restructure operations into a single token."),
     Description("Composite preview chaining heterogeneous refactor operations (rename, multi-file edit, structural rewrite) in order. Atomic: a failure in any step aborts the whole preview.")]
    public static Task<string> PreviewSymbolRefactor(
        IWorkspaceExecutionGate gate,
        ISymbolRefactorService symbolRefactorService,
        [Description("The workspace session identifier returned by workspace_load")] string workspaceId,
        [Description("Ordered list of operations. Each is { kind: 'rename'|'edit'|'restructure', ...kind-specific fields }. Order matters — later ops see earlier ops' rewritten state.")] SymbolRefactorOperation[] operations,
        CancellationToken ct = default)
        => ToolDispatch.ReadByWorkspaceIdAsync(
            gate,
            workspaceId,
            c => symbolRefactorService.PreviewAsync(workspaceId, operations ?? [], c),
            ct);

    /// <remarks>
    /// Built on <c>symbol_refactor_preview</c> primitives. The facade keeps the source
    /// constructor's signature and creates the partitions, so DI registrations stay as they are.
    /// </remarks>
    [McpServerTool(Name = "split_service_with_di_preview", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false),
     McpToolMetadata("refactoring", "experimental", true, false,
        "Composite preview splitting a service into partitions constructed by a forwarding facade."),
     Description("Composite preview that splits a service type into partitions constructed by a forwarding facade, under one preview token; constructor signature and DI registrations are unchanged.")]
    public static Task<string> PreviewSplitServiceWithDi(
        IWorkspaceExecutionGate gate,
        ISymbolRefactorService symbolRefactorService,
        [Description("The workspace session identifier returned by workspace_load")] string workspaceId,
        [Description("Absolute path to the source file containing the type to split")] string sourceFilePath,
        [Description("Name of the concrete type to split (e.g., 'Foo'). " + ToolDispatch.QualifiedTypeNameDescription)] string sourceType,
        [Description("Partition specs: each { typeName, memberNames[] } — every MemberName must exist on sourceType and each member must belong to exactly one partition.")] SplitServicePartition[] partitions,
        CancellationToken ct = default)
        => ToolDispatch.ReadByWorkspaceIdAsync(
            gate,
            workspaceId,
            c => symbolRefactorService.PreviewSplitServiceWithDiAsync(
                workspaceId, sourceFilePath, sourceType, partitions ?? [], c),
            ct);

    /// <remarks>
    /// Composite preset <c>record-field-add-satellite-member-sync</c>. It inspects the type's
    /// existing fields, infers the satellite-sync pattern (Clone/Snapshot/With/ToJson/Increment),
    /// and proposes edits for every mirror site. Redeem the returned <c>previewToken</c> via
    /// <c>apply_composite</c>.
    /// </remarks>
    [McpServerTool(Name = "record_field_add_with_satellites_preview", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false),
     McpToolMetadata("refactoring", "experimental", true, false,
        "Composite preview synthesizing coordinated edits for satellite members when a type gains a new field."),
     Description("Composite preview proposing satellite edits (Clone/Snapshot/With) when a type gains a field. Requires ≥2 sibling fields with identical satellite coverage, else empty with `patternDetectionReason`.")]
    public static Task<string> PreviewRecordFieldAddWithSatellites(
        IWorkspaceExecutionGate gate,
        ISymbolRefactorService symbolRefactorService,
        [Description("The workspace session identifier returned by workspace_load")] string workspaceId,
        [Description("Fully qualified metadata name of the target record/class (e.g. 'SampleLib.Counters')")] string typeMetadataName,
        [Description("The new field name (valid C# identifier)")] string newFieldName,
        [Description("The new field type display string (e.g. 'int', 'string', 'System.Guid')")] string newFieldType,
        CancellationToken ct = default)
        => ToolDispatch.ReadByWorkspaceIdAsync(
            gate,
            workspaceId,
            c => symbolRefactorService.PreviewRecordFieldAddWithSatellitesAsync(
                workspaceId, typeMetadataName, newFieldName, newFieldType, c),
            ct);
}
