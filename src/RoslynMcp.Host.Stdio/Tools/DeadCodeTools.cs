using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Catalog;

namespace RoslynMcp.Host.Stdio.Tools;

/// <summary>
/// MCP tool entry points for dead-code removal. each shim body
/// delegates to the corresponding <see cref="ToolDispatch"/> helper instead of
/// carrying the dispatch boilerplate inline.
/// </summary>
[McpServerToolType]
public static class DeadCodeTools
{

    /// <remarks>
    /// When <c>removeEmptyFiles</c> is true, a file is deleted only when nothing remains after the
    /// removal except trivia (including comments and XML docs), file-local using and extern alias
    /// directives, and empty namespace shells. A file that still holds a type, any other
    /// non-namespace member (delegate, global statement, ...), a <c>global using</c> directive, an
    /// assembly or module attribute list, or text disabled by <c>#if</c> is kept (UX-005).
    /// </remarks>
    [McpServerTool(Name = "remove_dead_code_preview", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false),
     McpToolMetadata("dead-code", "stable", true, false,
        "Preview removing unused symbols by handle."),
     Description("Preview removing unused symbols by handle; keeps exterior trivia. removeEmptyFiles spares files with a type, member, global using, assembly/module attribute or #if-disabled text (UX-005).")]
    public static Task<string> PreviewRemoveDeadCode(
        IWorkspaceExecutionGate gate,
        IDeadCodeService deadCodeService,
        [Description("The workspace session identifier returned by workspace_load")] string workspaceId,
        [Description("Array of stable symbol handles returned by semantic tools")] string[] symbolHandles,
        [Description("When true, delete a file when, after the removal, only trivia, non-global using and extern alias directives, and empty namespace shells remain; files with types, other members, global using directives, assembly/module attributes, or #if-disabled text are kept (UX-005). False keeps every file and warns for each one the removal would empty")] bool removeEmptyFiles = false,
        CancellationToken ct = default)
        => ToolDispatch.ReadByWorkspaceIdAsync(
            gate,
            workspaceId,
            c => deadCodeService.PreviewRemoveDeadCodeAsync(
                workspaceId,
                new DeadCodeRemovalDto(symbolHandles, removeEmptyFiles),
                c),
            ct);

    [McpServerTool(Name = "remove_dead_code_apply", ReadOnly = false, Destructive = true, Idempotent = false, OpenWorld = false),
     McpToolMetadata("dead-code", "experimental", false, true,
        "Apply a previously previewed dead-code removal operation."),
     Description("Apply a previously previewed dead-code removal operation.")]
    public static Task<string> ApplyRemoveDeadCode(
        IWorkspaceExecutionGate gate,
        IRefactoringService refactoringService,
        IPreviewStore previewStore,
        [Description("The preview token returned by remove_dead_code_preview")] string previewToken,
        [Description(ToolDispatch.ForceApplyDescription)] bool force = false,
        CancellationToken ct = default)
        => ToolDispatch.ApplyByTokenAsync(
            gate,
            previewStore,
            previewToken,
            c => refactoringService.ApplyRefactoringAsync(previewToken, "remove_dead_code_apply", force, c),
            ct,
            // preview-token-apply-route-provenance: bind this route to its producer family so a
            // token minted by a different *_preview is refused before any workspace mutation.
            expectedKind: PreviewKind.RemoveDeadCode,
            invokedRoute: "remove_dead_code_apply");
}
