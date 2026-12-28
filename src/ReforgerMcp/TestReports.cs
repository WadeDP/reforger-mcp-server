using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ModelContextProtocol.Protocol;

namespace ReforgerMcp;

// One file per finished test server, so a result reaches the chat that is waiting for it by whichever way comes first:
// test_server action=wait, the next Workbench call of the same chat, or a background command that ends with the test.
internal static class TestReports
{
    private const int LineLimit = 20;
    private static string Folder(Configuration config) => Path.Combine(config.DataDirectory, "test-servers", "results");
    private static string PathOf(Configuration config, int processId, bool seen) => Path.Combine(Folder(config), processId + (seen ? ".seen" : ".json"));

    // The game prints a test's own lines as "MYTEST ..."; PASS or FAIL as the next word ends it.
    internal static string? Verdict(string test, LogEvent entry) =>
        Line(test, entry) is { } text && Regex.Match(text, @"^\S+\s+(PASS|FAIL)\b", RegexOptions.CultureInvariant) is { Success: true } match ? match.Groups[1].Value : null;

    internal static string? Line(string test, LogEvent entry) =>
        ConsoleLogs.Prefix.Match(entry.Text) is { Success: true } match && match.Groups["category"].Value == "SCRIPT" &&
        match.Groups["message"].Value.Trim() is var text && (text == test || text.StartsWith(test + " ", StringComparison.Ordinal)) ? text : null;

    internal static JsonObject Create(int processId, string? test, string? verdict, string end, double seconds, IReadOnlyList<string> lines, IEnumerable<LogEvent> errors)
    {
        var report = new JsonObject { ["processId"] = processId };
        if (test is not null) report["test"] = test;
        // Ending without a verdict is never a pass.
        report["result"] = verdict switch { "PASS" => "pass", "FAIL" => "fail", _ => test is null ? end : "no_result" };
        if (verdict is null && test is not null) report["end"] = end;
        report["seconds"] = Math.Round(seconds, 1);
        if (lines.Count > 0) report["lines"] = new JsonArray([.. lines.TakeLast(LineLimit).Select(l => (JsonNode?)(l.Length <= 300 ? l : l[..300] + " …[clipped]"))]);
        if (lines.Count > LineLimit) report["omittedLines"] = lines.Count - LineLimit;
        if (LogEvent.ScriptErrors(errors) is { Count: > 0 } found) report["scriptErrors"] = found;
        return report;
    }

    // A process ID can be reused, so a start clears what an earlier server left.
    internal static void Clear(Configuration config, int processId)
    {
        Directory.CreateDirectory(Folder(config));
        foreach (var file in Directory.GetFiles(Folder(config)))
            if (Path.GetFileNameWithoutExtension(file) == processId.ToString() || File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-2)) File.Delete(file);
    }

    internal static void Write(Configuration config, JsonObject report, int? workbench)
    {
        var path = PathOf(config, report["processId"]!.GetValue<int>(), false);
        File.WriteAllText(path + ".tmp", new JsonObject { ["workbench"] = workbench, ["report"] = report.DeepClone() }.ToJsonString(ToolOutput.Json));
        File.Move(path + ".tmp", path, true);
    }

    internal static JsonObject? Read(Configuration config, int processId, bool unreadOnly = false)
    {
        foreach (var seen in unreadOnly ? new[] { false } : [false, true])
            try
            {
                var report = JsonNode.Parse(File.ReadAllText(PathOf(config, processId, seen)))!["report"]!.DeepClone().AsObject();
                if (!seen) Claim(config, processId);
                return report;
            }
            catch (IOException) { }
        return null;
    }

    // Renaming succeeds for one reader only, so a result is announced once.
    private static bool Claim(Configuration config, int processId)
    {
        try { File.Move(PathOf(config, processId, false), PathOf(config, processId, true), true); return true; }
        catch (IOException) { return false; }
    }

    // Results of tests started for this Workbench that nobody has read yet.
    internal static JsonArray Unread(Configuration config, int workbench)
    {
        var found = new JsonArray();
        if (!Directory.Exists(Folder(config))) return found;
        foreach (var file in Directory.GetFiles(Folder(config), "*.json"))
            try
            {
                var entry = JsonNode.Parse(File.ReadAllText(file))!;
                if (entry["workbench"]?.GetValue<int>() == workbench && Claim(config, entry["report"]!["processId"]!.GetValue<int>())) found.Add(entry["report"]!.DeepClone());
            }
            catch (IOException) { }
        return found;
    }

    // Adds finished tests to the answer of any call that names the chat's Workbench. The transport keeps no sessions,
    // so the Workbench a chat passes to its calls is what identifies it.
    internal static CallToolResult Announce(Configuration config, CallToolRequestParams? request, CallToolResult result)
    {
        try
        {
            if (request?.Arguments?.TryGetValue("processId", out var value) == true && value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var workbench) &&
                Unread(config, workbench) is { Count: > 0 } finished)
                result.Content = [.. result.Content, new TextContentBlock { Text = new JsonObject { ["finishedTests"] = finished }.ToJsonString(ToolOutput.Json) }];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { } // Never hides the result of the call itself.
        return result;
    }

    // --wait-test: prints each result as one line and ends with the last, which wakes a client that runs it in the background.
    internal static async Task<int> WaitCommand(Configuration config, int[] processIds, TextWriter output)
    {
        var failed = false;
        foreach (var id in processIds)
        {
            JsonObject? report;
            var gone = 0;
            while ((report = Read(config, id)) is null && gone < 20)
            {
                await Task.Delay(250);
                gone = Alive(id) ? 0 : gone + 1;
            }
            output.WriteLine(report?.ToJsonString(ToolOutput.Json) ?? $"{{\"processId\":{id},\"result\":\"no_result\",\"end\":\"no report; the MCP server may have been restarted\"}}");
            output.Flush();
            failed |= report?["result"]?.GetValue<string>() != "pass";
        }
        return failed ? 2 : 0;
    }

    internal static bool Alive(int processId)
    {
        try { using var process = System.Diagnostics.Process.GetProcessById(processId); return !process.HasExited; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return false; }
    }
}
