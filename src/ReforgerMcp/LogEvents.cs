using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ReforgerMcp;

internal sealed record LogEvent(int Line, string Category, string Severity, string Text)
{
    // A missing addon counts too: the game goes on without it, so nothing that depends on it works.
    internal bool ScriptError => Severity == "error" && (Category == "SCRIPT" || Category == "ENGINE" && Text.Contains("ddon '", StringComparison.Ordinal) && Text.EndsWith("' not found", StringComparison.Ordinal));

    // One entry per distinct script error: the message, reason and stack on one line, with its first line number and count.
    // An exception that repeats every frame would otherwise fill the answer with copies of itself.
    internal static JsonArray ScriptErrors(IEnumerable<LogEvent> events)
    {
        var blocks = new List<(int Line, List<string> Parts)>();
        foreach (var entry in events)
            if (ConsoleLogs.Prefix.Match(entry.Text) is { Success: true } match) blocks.Add((entry.Line, [match.Groups["message"].Value.Trim()]));
            else if (blocks.Count == 0) blocks.Add((entry.Line, [entry.Text.Trim()]));
            else if (!string.IsNullOrWhiteSpace(entry.Text)) blocks[^1].Parts.Add(entry.Text.Trim());
        var distinct = blocks.Select(b => (b.Line, Text: string.Join(" | ", b.Parts))).GroupBy(b => b.Text).ToArray();
        var result = new JsonArray([.. distinct.Take(5).Select(g => (JsonNode?)$"{g.First().Line}{(g.Count() > 1 ? $" (x{g.Count()})" : "")}: {(g.Key.Length <= 700 ? g.Key : g.Key[..700] + " …[clipped]")}")]);
        if (distinct.Length > 5) result.Add($"{distinct.Length - 5} more distinct errors");
        return result;
    }
    public override string ToString() => $"{Line}: {(Text.Length <= 300 ? Text : Text[..300] + " …[clipped]")}";
}

// Reads only what a running game appends to its console.log. Line numbers match log_read.
internal sealed class LogFollower
{
    private readonly string path;
    private readonly DateTime created;
    private long offset;
    private string category = "UNKNOWN", severity = "info";
    internal int NextLine { get; private set; } = 1;

    // startLine null starts after the last complete line.
    internal LogFollower(string path, int? startLine = null)
    {
        if (startLine < 1) throw new ArgumentException("startLine must be positive.");
        this.path = path;
        created = File.GetCreationTimeUtc(path);
        using var file = Open();
        var buffer = new byte[1 << 16];
        long position = 0;
        int count;
        while ((startLine is null || NextLine < startLine) && (count = file.Read(buffer)) > 0)
        {
            for (var i = 0; i < count && (startLine is null || NextLine < startLine);)
            {
                var newline = buffer.AsSpan(i, count - i).IndexOf((byte)'\n');
                if (newline < 0) break;
                i += newline + 1;
                NextLine++;
                offset = position + i;
            }
            position += count;
        }
        if (startLine is { } wanted && NextLine < wanted) throw new ArgumentException($"startLine {wanted} is past the end of the log ({NextLine - 1} lines).");
    }

    private FileStream Open() => new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);

    // Complete lines added since the last call, at most 4 MB of them. An unfinished last line stays for the next call.
    internal List<LogEvent> Drain()
    {
        var result = new List<LogEvent>();
        using var file = Open();
        if (file.Length < offset || File.GetCreationTimeUtc(path) != created) throw new InvalidOperationException("The log was replaced while waiting; read it again without startLine.");
        if (file.Length == offset) return result;
        file.Position = offset;
        var bytes = new byte[(int)Math.Min(file.Length - offset, 4 << 20)];
        bytes = bytes[..file.ReadAtLeast(bytes, bytes.Length, throwOnEndOfStream: false)];
        var end = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        if (end == 0 && bytes.Length == 4 << 20) end = bytes.Length; // One absurd line must not stall the follower.
        offset += end;
        if (end == 0) return result;
        foreach (var raw in Encoding.UTF8.GetString(bytes, 0, end).TrimEnd('\n').Split('\n'))
        {
            var line = raw.TrimEnd('\r');
            if (ConsoleLogs.Prefix.Match(line) is { Success: true } match)
            {
                category = match.Groups["category"].Value;
                severity = match.Groups["severity"].Value switch { "E" or "F" => "error", "W" => "warning", _ => "info" };
            }
            result.Add(new(NextLine++, category, severity, line));
        }
        return result;
    }
}

public sealed partial class ConsoleLogs
{
    internal static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(50); // Below the usual 60-second client limit.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int, long), string> processLogs = new();

    // A process keeps one console.log for its lifetime, so the ownership check runs once.
    // Errors of the newest script compilation, or null unless that compilation has failed.
    internal static string[]? FailedCompilation(IReadOnlyList<LogEvent> events)
    {
        var failed = -1; var started = -1;
        for (var i = 0; i < events.Count; i++)
            if (events[i].Text.Contains("Can't compile \"", StringComparison.Ordinal)) failed = i;
            else if (events[i].Text.Contains("Compiling Game scripts", StringComparison.Ordinal) && events[i].Category == "SCRIPT") started = i;
        return failed <= started ? null
            : [.. events.Skip(started + 1).Take(failed - started).Where(e => e is { Category: "SCRIPT", Severity: "error" } && e.Text.Length > 0).Take(20).Select(e => $"{e.Line}: {e.Text}")];
    }

    internal string[]? FailedCompilation(Process process)
    {
        try { return FailedCompilation(new LogFollower(ProcessLog(process), 1).Drain()); }
        catch (Exception ex) when (Expected(ex)) { return null; }
    }

    internal string ProcessLog(Process process)
    {
        var key = (process.Id, process.StartTime.ToUniversalTime().Ticks);
        if (processLogs.TryGetValue(key, out var known) && File.Exists(known)) return known;
        var path = LogPath(Source(null, process.Id));
        return processLogs[key] = path;
    }

    private string LogPath(string source)
    {
        var game = GameProcesses.Log(source);
        var root = game?.Directory ?? Root(source);
        var session = game?.Session ?? Directory.GetDirectories(root).Select(Path.GetFileName).Where(p => p is not null && SessionName.IsMatch(p))
            .Max(StringComparer.Ordinal) ?? throw new InvalidOperationException("No log session yet.");
        var path = Path.Combine(root, session, "console.log");
        return File.Exists(path) ? path : throw new InvalidOperationException("No console.log yet.");
    }

    // Runs action and attaches what it wrote to the log, so the caller needs no separate log_read.
    // The log is a convenience here: its failure never hides the result of the action.
    internal object WithLog(Process process, bool errorsOnly, Func<object> action)
    {
        LogFollower? follower = null;
        try { follower = new(ProcessLog(process)); } catch (Exception ex) when (Expected(ex)) { }
        var start = follower?.NextLine;
        var result = action();
        if (follower is null) return result;
        JsonObject log;
        try
        {
            var all = follower.Drain();
            var events = errorsOnly ? [] : all.Where(e => e.Category == "SCRIPT" && !e.ScriptError && !e.Text.Contains(": RST_MCP_", StringComparison.Ordinal)).ToArray();
            log = new() { ["nextLine"] = errorsOnly ? start : follower.NextLine };
            if (events.Length > 0) log["lines"] = Texts(events.Take(20));
            if (events.Length > 20) log["omitted"] = events.Length - 20;
            if (all.Any(e => e.ScriptError)) log["scriptErrors"] = LogEvent.ScriptErrors(all.Where(e => e.ScriptError));
        }
        catch (Exception ex) when (Expected(ex)) { return result; }
        if (result is RuntimeResult runtime) return runtime with { Log = log };
        var value = System.Text.Json.JsonSerializer.SerializeToNode(result, Configuration.Json)!.AsObject();
        value["log"] = log;
        return value;
    }

    private static bool Expected(Exception ex) => ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.ComponentModel.Win32Exception;
    private static JsonArray Texts(IEnumerable<LogEvent> events) => new([.. events.Select(e => (JsonNode?)e.ToString())]);

    // Null for a server or client that has ended but whose log is known.
    private static Process? Running(int id)
    {
        try { return Process.GetProcessById(id); }
        catch (ArgumentException) when (GameProcesses.Logs.ContainsKey(id)) { return null; }
    }

    // Returns when a line matches, a script error is written, the process ends or the time is up.
    internal async Task<JsonObject> Wait(string? source, int? processId, string? query, bool regex, string? severity, int? startLine,
        bool stopOnScriptError, TimeSpan timeout, CancellationToken ct)
    {
        if ((source is null) == (processId is null)) throw new ArgumentException("Supply either source or processId.");
        if (timeout < TimeSpan.FromSeconds(1) || timeout > MaxWait) throw new ArgumentException($"timeoutSeconds must be 1-{MaxWait.TotalSeconds}.");
        var match = Filter(query, regex, severity);
        using var process = processId is { } id ? Running(id) : null;
        if (processId is { } gone && process is null) source = Source(null, gone);
        var timer = Stopwatch.StartNew();
        LogFollower? follower = null;
        var matched = new List<LogEvent>();
        var errors = new List<LogEvent>();
        var matches = 0;
        string? state = null, problem = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var exited = processId is not null && process?.HasExited != false; // Read before the log, so the last lines are not missed.
            try
            {
                // A log that appears during the wait is read from its beginning.
                follower ??= new(process is null ? LogPath(source!) : ProcessLog(process), startLine ?? (problem is null && !exited ? null : 1));
            }
            catch (InvalidOperationException ex) { problem = ex.Message; }
            if (follower is not null)
                foreach (var entry in follower.Drain())
                {
                    if (match is not null && match(entry)) { if (++matches <= 20) matched.Add(entry); }
                    else if (entry.ScriptError && errors.Count < 2000) errors.Add(entry);
                }
            if (matches > 0) state = "matched";
            else if (stopOnScriptError && errors.Count > 0) state = "script_error";
            else if (exited) state = "exited";
            else if (timer.Elapsed >= timeout) state = "timeout";
            if (state is not null) break;
            await Task.Delay(100, ct);
        }
        var result = new JsonObject { ["state"] = state, ["waitedMs"] = timer.ElapsedMilliseconds };
        if (matched.Count > 0) result["lines"] = Texts(matched);
        if (matches > matched.Count) result["omitted"] = matches - matched.Count;
        if (errors.Count > 0) result["scriptErrors"] = LogEvent.ScriptErrors(errors);
        if (follower is not null) result["nextLine"] = follower.NextLine;
        else result["reason"] = problem;
        return result;
    }

    internal static Func<LogEvent, bool>? Filter(string? query, bool regex, string? severity)
    {
        severity = severity?.ToLowerInvariant();
        if (severity is not (null or "error" or "warning" or "info")) throw new ArgumentException("severity must be error, warning or info.");
        if (query?.Length > 512) throw new ArgumentException("query too long (512 characters).");
        if (string.IsNullOrEmpty(query)) return severity is null ? null : e => e.Severity == severity;
        var pattern = regex ? new Regex(query, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100)) : null;
        return e => (severity is null || e.Severity == severity) && (pattern?.IsMatch(e.Text) ?? e.Text.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    // Background use by a client that can be woken by a command: one output line per event, ends on --once or process exit.
    internal async Task<int> Watch(int processId, string? query, bool once, int? startLine, TextWriter output, CancellationToken ct)
    {
        while (true)
        {
            var result = await Wait(null, processId, query, true, null, startLine, true, MaxWait, ct);
            foreach (var key in new[] { "lines", "scriptErrors" })
                if (result[key] is JsonArray lines) foreach (var line in lines) output.WriteLine((key == "lines" ? "" : "SCRIPT ERROR ") + line);
            output.Flush();
            var state = result["state"]!.GetValue<string>();
            if (state == "exited") { output.WriteLine($"Process {processId} ended."); return 3; }
            if (once && state != "timeout") return state == "matched" ? 0 : 2;
            startLine = result["nextLine"]?.GetValue<int>() ?? startLine;
        }
    }
}
