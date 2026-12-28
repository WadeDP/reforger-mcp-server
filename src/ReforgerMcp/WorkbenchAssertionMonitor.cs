using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace ReforgerMcp;

// A busy refusal is known to precede native dispatch; it is safe to defer it.
internal sealed class WorkbenchBusyException(string message) : InvalidOperationException(message);

internal sealed class WorkbenchAssertionMonitor(Configuration configuration, WorkbenchInstances instances,
    ILogger<WorkbenchAssertionMonitor> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (configuration.Workbench is null) return;
        // One worker per editor: a suppression waiting inside a blocked editor must not delay the others.
        var workers = new Dictionary<WorkbenchContext, Task>();
        while (!stoppingToken.IsCancellationRequested)
        {
            await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            try
            {
                var live = instances.Live();
                foreach (var gone in workers.Where(w => w.Value.IsCompleted && !live.Contains(w.Key)).Select(w => w.Key).ToArray()) workers.Remove(gone);
                foreach (var context in live.Where(c => !workers.ContainsKey(c))) workers.Add(context, Suppress(context, stoppingToken));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            { logger.LogDebug("Workbench discovery failed: {Reason}", ex.Message); }
        }
    }

    private async Task Suppress(WorkbenchContext context, CancellationToken stoppingToken)
    {
        var pid = context.ProcessId;
        string? previous = null;
        void Report(string state, object? detail)
        {
            var result = new { state, processId = pid, detail };
            context.Session.AutomaticResourceLeakSuppression = result;
            var text = JsonSerializer.Serialize(result, Configuration.Json);
            if (text == previous) return;
            previous = text;
            logger.LogInformation("Automatic resource-leak assertion suppression: {Result}", text);
        }
        try
        {
            while (true)
            {
                try
                {
                    var result = JsonSerializer.SerializeToElement(
                        await context.Session.SuppressResourceLeaksAutomatically(pid, stoppingToken), Configuration.Json);
                    var state = result.GetProperty("state").GetString()!;
                    Report(state, state == "blocked" ? result.GetProperty("reason").GetString() : result);
                    if (state != "blocked") return;
                }
                catch (WorkbenchBusyException ex) { Report("waiting_for_idle", ex.Message); }
                await Task.Delay(TimeSpan.FromSeconds(2), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
        // Never replay an uncertain dispatch or repeatedly probe an incompatible binary.
        catch (Exception ex) { Report("unavailable", ex.Message); }
    }
}
