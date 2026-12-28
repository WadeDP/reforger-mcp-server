using System.ComponentModel;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ReforgerMcp;

[McpServerToolType]
public sealed class LogTools(ConsoleLogs logs, WorkbenchInstances instances)
{
    static object Report(Func<object> action)
    {
        try { return action(); }
        catch (Exception ex) when (ex is not (McpException or OperationCanceledException)) { throw new McpException(ex.Message); }
    }

    [McpServerTool(Name = "log_sessions", ReadOnly = true, OpenWorld = false)]
    [Description("List console.log sources and running Workbenches, servers and clients with the log each one writes; or newest sessions for source. Labels come from logDirectories, plus instance-<name>[/server|/clientN|/peerN] for named Workbench instances.")]
    public object Sessions(string? source = null, int limit = 10) => Report(() => source is null ? new { sources = logs.Labels(), running = GameProcesses.Report(instances, logs) } : logs.Sessions(source, limit));

    [McpServerTool(Name = "log_read", ReadOnly = true, OpenWorld = false)]
    [Description("Read console.log of processId (a Workbench, server or client; servers and clients also after they ended) or of a source label from log_sessions. scope=latest starts at the newest script compilation; session reads all; tail only the last lines. Filters ignore case; regex is opt-in. nextLine continues as startLine with the same session and filters; revision pins the same content while paging. limit=1-200, 24 KB per page.")]
    public object Read(string? source = null, int? processId = null, string? session = null, string scope = "latest", int cycleOffset = 0,
        string? severity = null, string? category = null, string? query = null, bool regex = false,
        int startLine = 1, int limit = 80, string? revision = null, CancellationToken cancellationToken = default)
        => Report(() => ToolOutput.Log(logs.Read(logs.Source(source, processId), session, scope, cycleOffset, severity, category, query, regex, startLine, limit, revision, cancellationToken)));

    [McpServerTool(Name = "log_wait", ReadOnly = true, OpenWorld = false)]
    [Description("Wait in the server until a new console.log line of processId (Workbench, server or client) or source matches, and return it. Also ends on a script error, process exit or timeoutSeconds (1-50); state says which. startLine = nextLine of an earlier result continues without a gap; omitted starts now. Without query and severity it waits for a script error or exit.")]
    public async Task<object> Wait(int? processId = null, string? source = null, string? query = null, bool regex = false, string? severity = null,
        int? startLine = null, int timeoutSeconds = 45, [Description("false ignores script errors that are not matches")] bool stopOnScriptError = true, CancellationToken cancellationToken = default)
    {
        try { return await logs.Wait(source, processId, query, regex, severity, startLine, stopOnScriptError, TimeSpan.FromSeconds(timeoutSeconds), cancellationToken); }
        catch (Exception ex) when (ex is not (McpException or OperationCanceledException)) { throw new McpException(ex.Message); }
    }
}
