using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Server;

namespace ReforgerMcp;

// Runs an addon in a windowless dedicated server, without an editor or dialogs. The server compiles its scripts once at
// start, so the same addon can be edited and reloaded in Workbench while a long test runs.
public sealed class TestServer(Configuration configuration, WorkbenchInstances instances)
{
    internal const string Marker = "test", DefaultWorld = "worlds/MP/MpTest/MpTest.ent";
    private const int FirstPort = 2301, Limit = 4;
    private const string Online = "Entered online game state";
    private static readonly TimeSpan StartWait = TimeSpan.FromSeconds(45); // Below the usual 60-second client limit.
    private readonly SemaphoreSlim gate = new(1);
    private readonly Dictionary<int, (Process Process, int Port)> running = [];

    internal static string Executable(WorkbenchConfiguration config)
    {
        // Steam installs the tools, the game and the server as neighbors.
        var path = config.ServerExecutable ?? Path.GetFullPath(Path.Combine(Path.GetDirectoryName(config.Executable)!, "..", "..", "Arma Reforger Server", "ArmaReforgerServerDiag.exe"));
        return File.Exists(path) ? path : throw new InvalidOperationException("Diagnostic server not found: " + path + ". Install Arma Reforger Server from Steam or set workbench.serverExecutable.");
    }

    internal static ProcessStartInfo StartInfo(WorkbenchConfiguration config, string projectPath, string world, string[] parameters, int port, string profile)
    {
        var executable = Executable(config);
        var folder = Path.GetDirectoryName(executable)!;
        var start = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = folder, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        // The server's own game data comes first: the client's can be another version.
        foreach (var argument in (string[])["-gproj", projectPath, "-addonsDir", string.Join(",", [Path.Combine(folder, "addons"), .. Workbench.AddonSearch(config, projectPath)]),
            "-server", world, "-maxFPS", "60", .. parameters, GameErrorDialogs.NoThrow, "-" + GameIsolation.Marker, Marker, "-profile", profile, "-addr", "127.0.0.1:" + port])
            start.ArgumentList.Add(argument);
        return start;
    }

    internal async Task<object> Start(string projectPath, string world, string[] parameters, int maxMinutes, CancellationToken ct)
    {
        var config = configuration.Workbench ?? throw new InvalidOperationException("Workbench is not configured.");
        projectPath = Path.GetFullPath(projectPath);
        if (!projectPath.EndsWith(".gproj", StringComparison.OrdinalIgnoreCase) || !File.Exists(projectPath)) throw new ArgumentException("projectPath must be an existing .gproj file.");
        if (!world.EndsWith(".ent", StringComparison.OrdinalIgnoreCase)) throw new ArgumentException("world must be a .ent resource.");
        if (maxMinutes is < 1 or > 240) throw new ArgumentException("maxMinutes must be 1-240.");
        if (parameters.Length > 32 || parameters.Any(p => p.Length is 0 or > 500 || p.Any(char.IsControl))) throw new ArgumentException("parameters: at most 32 non-empty arguments.");
        Process process; int port; string profile;
        await gate.WaitAsync(ct);
        try
        {
            foreach (var (id, entry) in running.ToArray()) if (entry.Process.HasExited) { entry.Process.Dispose(); running.Remove(id); }
            if (running.Count >= Limit) throw new InvalidOperationException($"{Limit} test servers are running. Stop one first: {string.Join(", ", running.Keys)}.");
            var used = GameProcesses.UdpPorts().Values.SelectMany(p => p).Concat(running.Values.Select(r => r.Port)).ToHashSet();
            port = Enumerable.Range(FirstPort, 200).First(p => !used.Contains(p));
            profile = Path.Combine(configuration.DataDirectory, "test-servers", port.ToString());
            Directory.CreateDirectory(profile);
            process = Process.Start(StartInfo(config, projectPath, world, parameters, port, profile)) ?? throw new InvalidOperationException("The server did not start.");
            // The same lines are in console.log; an unread pipe would block the server.
            process.OutputDataReceived += (_, _) => { }; process.ErrorDataReceived += (_, _) => { };
            process.BeginOutputReadLine(); process.BeginErrorReadLine();
            running.Add(process.Id, (process, port));
        }
        finally { gate.Release(); }
        _ = StopLater(process, TimeSpan.FromMinutes(maxMinutes));
        var events = new List<LogEvent>();
        LogFollower? follower = null;
        var watch = Stopwatch.StartNew();
        var state = "starting";
        while (state == "starting" && watch.Elapsed < StartWait)
        {
            await Task.Delay(100, ct);
            var exited = process.HasExited; // Before the last read, so its final lines are included.
            if (follower is null && MultiplayerProcess.Sessions(Path.Combine(profile, "logs"), process.StartTime.ToUniversalTime()).FirstOrDefault() is { } session &&
                Path.Combine(profile, "logs", Path.GetFileName(session), "console.log") is var path && File.Exists(path))
            {
                follower = new(path, 1);
                GameProcesses.Logs[process.Id] = (Path.Combine(profile, "logs"), Path.GetFileName(session));
            }
            if (follower is not null) events.AddRange(follower.Drain());
            state = ConsoleLogs.FailedCompilation(events) is not null ? "compile_failed" : events.Any(e => e.Text.Contains(Online, StringComparison.Ordinal)) ? "running" : exited ? "exited" : state;
        }
        var result = new JsonObject { ["state"] = state, ["processId"] = process.Id, ["port"] = port, ["waitedMs"] = watch.ElapsedMilliseconds, ["nextLine"] = follower?.NextLine ?? 1 };
        var errors = ConsoleLogs.FailedCompilation(events) is { } failed ? new JsonArray([.. failed.Select(e => (JsonNode?)e)]) : LogEvent.ScriptErrors(events.Where(e => e.ScriptError));
        if (errors.Count > 0) result["scriptErrors"] = errors;
        if (state is "compile_failed") Kill(process);
        else if (state is "running" or "starting") result["next"] = $"Continue working; log_wait(processId, startLine=1) returns the result line whenever it is written. Stops by itself after {maxMinutes} min.";
        else result["log"] = new JsonArray([.. events.TakeLast(8).Select(e => (JsonNode?)e.ToString())]);
        return result;
    }

    internal object Stop(int processId)
    {
        Process process;
        try { process = Process.GetProcessById(processId); }
        catch (ArgumentException) { return new { state = "already_stopped", processId }; }
        using (process)
        {
            // The marker also identifies servers started before this MCP server was restarted.
            if (!GameProcesses.Rows(instances).Any(r => r.ProcessId == processId && r.Role == "server" && r.Instance == Marker))
                throw new ArgumentException("Not a test server started by test_server.");
            Kill(process);
            return new { state = "stopped", processId };
        }
    }

    private static void Kill(Process process)
    {
        try { process.Kill(); process.WaitForExit(5000); }
        catch (InvalidOperationException) { } // Already ended.
    }
    private static async Task StopLater(Process process, TimeSpan after)
    {
        try { await process.WaitForExitAsync(new CancellationTokenSource(after).Token); }
        catch (OperationCanceledException) { Kill(process); }
        catch (InvalidOperationException) { }
    }
}

[McpServerToolType]
public sealed class TestServerTools(TestServer servers)
{
    [McpServerTool(Name = "test_server", ReadOnly = false, Destructive = true, OpenWorld = false)]
    [Description("action=start runs an addon in a windowless dedicated server and returns when it is online, with startup script errors. It keeps the scripts it started with, so editing and reloading the addon in Workbench does not disturb it. No editor, dialogs or player; a client can join its port. Read results with log_wait. action=stop ends it by processId.")]
    public async Task<object> Run(string action, [Description("Absolute .gproj path (start)")] string? projectPath = null,
        [Description("World resource; the default is small and has a game mode, factions and spawn points")] string world = TestServer.DefaultWorld,
        [Description("Extra launch arguments, such as [\"-myTest\"] read in script with System.IsCLIParam(\"myTest\")")] string[]? parameters = null,
        int maxMinutes = 15, int? processId = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return action switch
            {
                "start" => await servers.Start(projectPath ?? throw new ArgumentException("projectPath is required."), world, parameters ?? [], maxMinutes, cancellationToken),
                "stop" => servers.Stop(processId ?? throw new ArgumentException("processId is required.")),
                _ => throw new ArgumentException("action must be start or stop.")
            };
        }
        catch (Exception ex) when (ex is not (McpException or OperationCanceledException)) { throw new McpException(ex.Message); }
    }
}
