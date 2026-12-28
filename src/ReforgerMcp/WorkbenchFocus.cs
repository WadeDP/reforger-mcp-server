using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReforgerMcp;

public sealed partial class WorkbenchSession
{
    internal volatile object AutomaticFocusPolicy = new { state = "not_started" };

    public Task<object> FocusPolicy(string action, int processId, CancellationToken ct)
    {
        if (action is not ("status" or "enable" or "disable"))
            throw new ArgumentException("action must be status, enable or disable.");
        return Run(_ =>
        {
            using var process = SelectProcess();
            if (process.Id != processId) throw new InvalidOperationException("Workbench process changed; inspect workbench_status.");
            return AutomaticFocusPolicy = NativeWorkbench.FocusPolicy(process, action);
        }, ct);
    }
}

internal sealed class WorkbenchFocusMonitor(Configuration configuration, WorkbenchInstances instances,
    ILogger<WorkbenchFocusMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (configuration.Workbench is null) return;
        var attempted = new HashSet<WorkbenchContext>();
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                var live = instances.Live();
                attempted.IntersectWith(live);
                foreach (var context in live.Where(c => !attempted.Contains(c))) Attach(context, attempted);
            }
            // Processes may exit or change access during discovery, which must never take the shared MCP host down.
            catch (Exception ex) when (ex is not OperationCanceledException)
            { logger.LogDebug("Workbench discovery failed: {Reason}", ex.Message); }
            await Task.Delay(1000, stoppingToken);
        }
    }

    private void Attach(WorkbenchContext context, HashSet<WorkbenchContext> attempted)
    {
        try
        {
            using var process = WorkbenchSession.SelectProcess(context.Configuration);
            if (process.MainWindowHandle == 0) return;
            context.Session.AutomaticFocusPolicy = NativeWorkbench.FocusPolicy(process, "ensure");
            attempted.Add(context);
            logger.LogInformation("Workbench background focus policy attached to process {ProcessId}", process.Id);
        }
        catch (WorkbenchBusyException) { /* Module loading / concurrent attach: defer. */ }
        catch (Exception ex)
        {
            attempted.Add(context);
            context.Session.AutomaticFocusPolicy = new { state = "unavailable", processId = context.ProcessId, reason = ex.Message };
            logger.LogWarning("Workbench background focus policy unavailable for process {ProcessId}: {Reason}", context.ProcessId, ex.Message);
        }
    }
}
