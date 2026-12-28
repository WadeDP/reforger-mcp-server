using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using Microsoft.Win32.SafeHandles;
using ModelContextProtocol;

namespace ReforgerMcp;

// One analysis process kept open on a prepared project, so that consecutive queries skip Java and
// Ghidra startup. It opens the project read-only and answers one request at a time over stdin.
internal sealed class GhidraWorker : IDisposable
{
    private const string Done = "REFORGER_BRIDGE_DONE ";
    private readonly Process process;
    private readonly SafeFileHandle family;
    private readonly StreamWriter log;
    private readonly ConcurrentDictionary<string, TaskCompletionSource> pending = new();
    private int disposed;

    internal string Project { get; }
    internal string LogPath { get; }
    internal int ProcessId => process.Id;
    internal bool Alive => Volatile.Read(ref disposed) == 0 && !process.HasExited;

    internal GhidraWorker(ProcessStartInfo start, string project, string logPath, SafeFileHandle family, Action<SafeFileHandle, Process> assign)
    {
        Project = project; LogPath = logPath; this.family = family;
        log = new StreamWriter(logPath) { AutoFlush = true };
        start.RedirectStandardInput = true;
        start.StandardInputEncoding = new UTF8Encoding(false);
        process = new Process { StartInfo = start };
        process.Start();
        try { assign(family, process); }
        catch { process.Kill(entireProcessTree: true); throw; }
        _ = Drain(process.StandardOutput);
        _ = Drain(process.StandardError);
    }

    private async Task Drain(StreamReader reader)
    {
        try
        {
            while (await reader.ReadLineAsync() is { } line)
            {
                // Ghidra may prefix script output, so the marker is searched for within the line.
                var at = line.IndexOf(Done, StringComparison.Ordinal);
                if (at >= 0 && pending.TryRemove(line[(at + Done.Length)..].Trim().Split(' ')[0], out var request)) { request.TrySetResult(); continue; }
                lock (log) if (disposed == 0) log.WriteLine(line);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) { }
        foreach (var id in pending.Keys)
            if (pending.TryRemove(id, out var request)) request.TrySetException(new McpException("Ghidra stopped before returning a result. Inspect " + LogPath));
    }

    internal async Task Request(string requestPath, string responsePath, CancellationToken ct)
    {
        var id = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        pending[id] = completion;
        if (!Alive) throw new McpException("Ghidra stopped before accepting the request. Inspect " + LogPath);
        await process.StandardInput.WriteLineAsync($"{id}\t{requestPath}\t{responsePath}".AsMemory(), ct);
        await process.StandardInput.FlushAsync(ct);
        await completion.Task.WaitAsync(ct);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref disposed, 1) != 0) return;
        try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(5000); } }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception) { }
        lock (log) log.Dispose();
        family.Dispose();
        process.Dispose();
    }
}
