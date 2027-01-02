using System.ComponentModel;
using ModelContextProtocol.Server;
using RoslynMcp.Core.Models;
using RoslynMcp.Core.Services;
using RoslynMcp.Host.Stdio.Catalog;
using RoslynMcp.Roslyn.Contracts;

namespace RoslynMcp.Host.Stdio.Tools;

/// <summary>
/// Preview method and class/struct/record primary-constructor parameter changes.
/// Bound declarations and callsites are verified together before storing a token.
/// </summary>
[McpServerToolType]
public static class ChangeSignatureTools
{
    /// <remarks>
    /// The preview changes the declaration and every call site together. Choose <c>op</c> and
    /// supply the matching operation-specific arguments before redeeming the returned token.
    /// Invalid declarations, remaining parameter references, and changed retained bindings are refused.
    /// Struct last-parameter removal uses a marker constructor; adding to an explicit zero constructor
    /// retains its original initialization path. Record add/remove is refused when a reader, <c>with</c>,
    /// pattern or deconstruction depends on a synthesized member the edit changes. Rename is refused when the
    /// new name would change what existing code binds to or stop compiling.
    /// </remarks>
    [McpServerTool(Name = "change_signature_preview", ReadOnly = true, Destructive = false, Idempotent = false, OpenWorld = false),
     McpToolMetadata("refactoring", "experimental", true, false,
        "Preview method and class/struct/record primary-constructor parameter changes atomically; last-parameter struct removal uses a marker constructor and explicit-zero addition retains runtime construction."),
     Description("Preview method or class/struct/record primary-constructor parameter changes with every callsite under one preview token. Struct zero-construction semantics are preserved.")]
    public static Task<string> PreviewChangeSignature(
        IWorkspaceExecutionGate gate,
        IChangeSignatureService changeSignatureService,
        [Description("Workspace session id from workspace_load.")] string workspaceId,
        [Description("Operation: 'add', 'remove', 'rename', or 'reorder'.")] string op,
        [Description("Optional: absolute path to the source file containing the method, constructor, type declaration, or parameter")] string? filePath = null,
        [Description("Optional: 1-based line number of the target declaration or parameter")] int? line = null,
        [Description("Optional: 1-based column number of the target declaration or parameter")] int? column = null,
        [Description("Optional: stable symbol handle returned by other semantic tools")] string? symbolHandle = null,
        [Description("Optional: bare fully-qualified method or primary-constructor type name without parentheses (e.g. 'Foo.Bar.Baz'). For overloaded methods supply file/line/column to disambiguate, or use symbolHandle from symbol_search. Parenthesized signatures like 'Foo.Bar.Baz(string)' are NOT accepted.")] string? metadataName = null,
        [Description("Parameter name. For op='add': the new parameter's name. For op='remove': the existing parameter to drop (or use position). For op='rename': the current name.")] string? name = null,
        [Description("op='rename' only: the new parameter name.")] string? newName = null,
        [Description("op='add' only: the parameter type (e.g. 'string', 'IReadOnlyList<int>', 'CancellationToken').")] string? parameterType = null,
        [Description("op='add' only: compile-time constant written as the new parameter's default (makes it optional) and passed at every existing callsite unless callsiteExpression is given. With neither, callsites pass 'default'.")] string? defaultValue = null,
        [Description("Optional position (0-based) of the parameter. For op='add': insertion index (defaults to trailing). For op='remove': index to drop.")] int? position = null,
        [Description("op='reorder' only: comma-separated permutation of parameter names or 0-based indices (e.g. 'b,a,c' or '1,0,2'). Must list every parameter exactly once.")] string? newOrder = null,
        [Description("op='add' only: C# expression passed at every existing callsite instead of defaultValue (e.g. 'Directory.CreateDirectory'); adds no declaration default and must compile at each callsite.")] string? callsiteExpression = null,
        CancellationToken ct = default)
    {
        return ToolDispatch.ReadByWorkspaceIdAsync(
            gate,
            workspaceId,
            async c =>
            {
                var locator = new SymbolLocator(filePath, line, column, symbolHandle, metadataName);
                locator.Validate();
                var request = new ChangeSignatureRequest(op, name, newName, parameterType, defaultValue, position, newOrder, callsiteExpression);
                return await changeSignatureService
                    .PreviewChangeSignatureAsync(workspaceId, locator, request, c)
                    .ConfigureAwait(false);
            },
            ct);
    }
}
