using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ReforgerMcp;

[McpServerToolType]
public sealed class WorkbenchWindowTools(WorkbenchInstances instances)
{
    private static async Task<object> Report(Func<Task<object>> action)
    {
        try { return await action(); }
        catch (Exception ex) when (ex is not (McpException or OperationCanceledException)) { throw new McpException(ex.Message); }
    }
    [McpServerTool(Name = "workbench_windows", ReadOnly = true, OpenWorld = false)]
    [Description("List Workbench windows, dialogs, their text and buttons, with fresh selection IDs valid for 2 minutes. details=false returns headers only. Listing invalidates earlier selections of that editor. unsavedTabs lists tabs marked with *; its absence does not prove that everything is saved.")]
    public Task<object> List(bool details = true, CancellationToken cancellationToken = default, [Description(WorkbenchInstances.OptionalProcess)] int? processId = null) => Report(() =>
    {
        var windows = instances.Resolve(processId).Windows;
        return ToolOutput.Windows(details ? windows.List(cancellationToken) : windows.Headers(cancellationToken));
    });

    [McpServerTool(Name = "workbench_controls", ReadOnly = true, OpenWorld = false)]
    [Description("List direct children of window/control selectionId. Returned control IDs identify child containers; nextOffset continues the same parent. Non-password editable text clips at 1024 characters.")]
    public Task<object> Controls(string selectionId, int offset = 0, CancellationToken cancellationToken = default)
        => Report(() => instances.ForId(selectionId).Windows.Controls(selectionId, offset, cancellationToken));

    [McpServerTool(Name = "workbench_window_action", ReadOnly = false, Destructive = true, OpenWorld = false)]
    [Description("Run advertised native action on observed selectionId; may save/delete/open dialogs. Selections expire after 2 minutes, a listing/action or restart.")]
    public Task<object> Act(string selectionId, [Description("invoke|menu|toggle|set_text|finish_edit|select|activate|expand|collapse|open_choices|choose|add_item|close; only advertised capabilities. finish_edit emits the editable property combo's normal editingFinished signal after input validation; may commit a property change. activate accepts a native type-picker row.")] string action, [Description("set_text: at most 1024 UTF-16 units, no NUL; changes editor text without finishing the edit. finish_edit takes no value. choose: exact advertised label. add_item: array row.")] string? value = null, CancellationToken cancellationToken = default)
        => Report(() => instances.ForId(selectionId).Windows.Act(selectionId, action, cancellationToken, value));
}
