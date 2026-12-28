using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;

namespace ReforgerMcp;

// What a model reads back. The owners keep their full records; repeated metadata, unset fields
// and escaped punctuation are dropped here because every byte stays in the caller's context.
internal static class ToolOutput
{
    // Source and logs are full of quotes and angle brackets, which the default encoder writes as six characters each.
    // An unset field is left out; a missing nextOffset means there is no further page.
    internal static readonly JsonSerializerOptions Json = new(McpJsonUtilities.DefaultOptions)
    { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping, DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull };

    internal static JsonObject Node(object value) => JsonSerializer.SerializeToNode(value, Configuration.Json)!.AsObject();

    // "12: text", with a marker when the owner clipped the line.
    internal static string Line(JsonNode line) =>
        $"{line["line"]}: {line["text"]}{(line["truncated"]?.GetValue<bool>() == true ? " …[clipped]" : "")}";

    private static JsonArray Lines(JsonNode? lines) => new([.. lines!.AsArray().Select(l => (JsonNode?)Line(l!))]);

    // Drops unset fields.
    internal static JsonObject Compact(object value)
    {
        var node = Node(value);
        foreach (var name in node.Where(p => p.Value is null).Select(p => p.Key).ToArray()) node.Remove(name);
        return node;
    }

    // What a caller needs to understand and answer a dialog. An explicit window listing has the rest.
    internal static JsonObject Dialogs(object inspection)
    {
        var full = Node(inspection);
        var compact = new JsonObject();
        Take(full, compact, "state", "reason", "disabledEditors", "expiresAt");
        if (full["windows"] is not JsonArray windows) return compact;
        compact["windows"] = new JsonArray([.. windows.Select(w => w!.AsObject()).Where(w => !w["isEditor"]!.GetValue<bool>() || w["unsavedTabs"] is JsonArray { Count: > 0 }).Select(w =>
        {
            var window = new JsonObject();
            Take(w, window, "windowId", "title");
            if (w["isEditor"]!.GetValue<bool>()) { Take(w, window, "unsavedTabs"); return (JsonNode?)window; }
            Take(w, window, "text");
            if (w["truncated"]!.GetValue<bool>()) window["truncated"] = true;
            window["buttons"] = new JsonArray([.. w["buttons"]!.AsArray().Where(b => b!["buttonId"] is not null)
                .Select(b => (JsonNode?)new JsonObject { ["text"] = b!["text"]?.DeepClone(), ["buttonId"] = b["buttonId"]!.DeepClone() })]);
            return window;
        })]);
        return compact;
    }

    private static void Take(JsonObject from, JsonObject to, params string[] names)
    {
        foreach (var name in names) if (from[name] is { } value) to[name] = value.DeepClone();
    }

    internal static object PakSearch(object result)
    {
        var full = Node(result);
        var compact = new JsonObject();
        Take(full, compact, "revision", "total", "nextOffset");
        compact["items"] = new JsonArray([.. full["items"]!.AsArray().Select(i => i!["id"]!.DeepClone())]);
        return compact;
    }

    internal static object PakRead(object result)
    {
        var full = Node(result);
        var compact = new JsonObject();
        Take(full, compact, "revision", "limited");
        if (full["results"] is JsonArray results)
        {
            compact["results"] = new JsonArray([.. results.Select(r => (JsonNode?)Page(r!.AsObject(), r["entryId"]))]);
            return compact;
        }
        foreach (var (name, value) in Page(full, full["entry"]!["id"]).ToArray()) compact[name] = value?.DeepClone();
        return compact;
    }

    private static JsonObject Page(JsonObject page, JsonNode? entryId)
    {
        var compact = new JsonObject { ["entryId"] = entryId?.DeepClone() };
        Take(page, compact, "error", "total", "nextOffset");
        if (page["lines"] is { } lines) compact["lines"] = Lines(lines);
        return compact;
    }

    internal static object PakText(object result)
    {
        var full = Node(result);
        var compact = new JsonObject();
        Take(full, compact, "revision", "total", "nextOffset", "searchedFiles");
        if (full["excludedUnreadableFiles"]!.GetValue<int>() > 0) Take(full, compact, "excludedUnreadableFiles");
        if (full["groups"] is JsonArray groups)
            compact["groups"] = new JsonArray([.. groups.Select(g =>
            {
                var group = new JsonObject();
                Take(g!.AsObject(), group, "query", "total", "nextOffset");
                group["files"] = Files(g["files"]);
                return (JsonNode?)group;
            })]);
        else compact["files"] = Files(full["files"]);
        return compact;
    }

    private static JsonArray Files(JsonNode? files) => new([.. files!.AsArray().Select(f =>
        (JsonNode?)new JsonObject { ["entryId"] = f!["entryId"]!.DeepClone(), ["matches"] = Lines(f["matches"]) })]);

    internal static object PakPrepared(object result)
    {
        var full = Node(result);
        var compact = new JsonObject();
        Take(full, compact, "state", "revision", "archiveCount", "reusedArchives", "looseFileCount", "entryCount", "searchableFiles", "excludedTextFiles");
        compact["sources"] = new JsonArray([.. full["sourceCoverage"]!.AsArray().Select(s => s!["source"]!.DeepClone())]);
        return compact;
    }

    // Every raw line already carries its time, category and severity mark.
    internal static object Log(LogResult log)
    {
        var compact = new JsonObject
        {
            ["source"] = log.Source, ["session"] = log.Session, ["revision"] = log.Revision,
            ["lines"] = new JsonArray([.. log.Entries.Select(e => (JsonNode?)$"{e.Line}: {e.Text}{(e.TextTruncated ? " …[clipped]" : "")}")]),
            ["matchedLines"] = log.MatchedLines, ["totalLines"] = log.TotalLines,
            ["errors"] = log.SeverityCounts.GetValueOrDefault("error"), ["warnings"] = log.SeverityCounts.GetValueOrDefault("warning")
        };
        if (log.Cycle is { } cycle)
            compact["cycle"] = new JsonObject { ["kind"] = cycle.Kind, ["startLine"] = cycle.StartLine, ["completionLine"] = cycle.CompletionLine };
        if (log.NextLine is { } next) compact["nextLine"] = next;
        if (log.PartialLastLineOmitted) compact["partialLastLineOmitted"] = true;
        return compact;
    }

    // Dispatch evidence of an editor operation is reported only where it shows something unusual.
    // workbench_operation(details=true) returns all of it.
    internal static object Native(object result, string? operationId = null)
    {
        if (JsonSerializer.SerializeToNode(result, Configuration.Json) is not JsonObject value) return result;
        static bool Same(JsonNode? a, JsonNode? b) => a is not null && JsonNode.DeepEquals(a, b);
        if (value.ContainsKey("actualThread"))
        {
            if (Same(value["expectedThread"], value["actualThread"])) { value.Remove("expectedThread"); value.Remove("actualThread"); }
            foreach (var key in new[] { "foregroundBefore", "foregroundAfter", "foregrounds" }) value.Remove(key); // The user switching windows is not a result.
            if (Same(value["allocationsReleased"], true)) value.Remove("allocationsReleased");
            if (Same(value["completed"], 2)) value.Remove("completed");
            if (Same(value["queued"], 1)) value.Remove("queued");
            if (Same(value["nativeResult"], 1)) value.Remove("nativeResult");
            if (Same(value["runReload"], false)) value.Remove("runReload");
            if (operationId is not null) value["operationId"] ??= operationId;
        }
        // Reload reports the Play stop it performed; only one that changed something matters.
        if (value["play"] is JsonObject play && play["state"]?.ToString() == "already_stopped") value.Remove("play");
        foreach (var key in value.Where(p => p.Value is null).Select(p => p.Key).ToArray()) value.Remove(key);
        return value;
    }

    private static void Remove(JsonNode? node, Func<string, JsonNode?, bool> unwanted, bool recurse = true)
    {
        if (node is JsonArray array) foreach (var item in array) Remove(item, unwanted);
        if (node is not JsonObject value) return;
        foreach (var key in value.Where(p => unwanted(p.Key, p.Value)).Select(p => p.Key).ToArray()) value.Remove(key);
        if (recurse) foreach (var child in value.ToArray()) Remove(child.Value, unwanted);
    }

    // The tool descriptions explain these results once; every answer need not repeat it.
    internal static JsonNode Policy(object result)
    {
        var value = JsonSerializer.SerializeToNode(Native(result), Configuration.Json)!;
        Remove(value, (key, item) => item is null || key is "scope" or "limits" || key == "nativeReload" && item["state"]?.ToString() == "not_active");
        if (value["automaticResourceLeakSuppression"] is JsonObject leaks && leaks["state"]?.ToString() == "suppressed") leaks.Remove("detail");
        foreach (var focus in new[] { value, value["automaticFocusPolicy"] })
            if (focus?["suppressedCalls"] is JsonArray calls)
            {
                foreach (var call in calls.Where(c => c?["count"]?.ToString() == "0").ToArray()) calls.Remove(call);
                if (calls.Count == 0) focus.AsObject().Remove("suppressedCalls");
            }
        return value;
    }

    internal static async Task<object> Windows(Task<object> listing)
    {
        var value = Node(await listing);
        value.Remove("scope");
        value.Remove("observedAt");
        if (value["windows"] is JsonArray windows)
            foreach (var window in windows)
                Remove(window, (key, item) => key is "expiresAt" or "unsavedTabsScope" || item is null or JsonArray { Count: 0 } ||
                    key is "modal" or "truncated" or "isEditor" && item.ToString() == "false" || key is "enabled" or "canClose" && item.ToString() == "true", recurse: false);
        return value;
    }

    internal static JsonObject Captures(object listing)
    {
        var value = Node(listing);
        if (value["supported"]?.ToString() == "true") value.Remove("supported");
        foreach (var key in new[] { "unavailable", "missingExecutables" }) if (value[key] is JsonArray { Count: 0 }) value.Remove(key);
        if (value["windows"] is JsonArray windows)
            foreach (var window in windows) Remove(window, (key, item) => key is "executable" or "expiresAt" || item is null || key == "minimized" && item.ToString() == "false", recurse: false);
        return value;
    }

    internal static JsonObject RuntimeObservation(JsonElement adapter, string state, int processId, string operationId, bool? attempted, JsonNode? log)
    {
        var value = JsonObject.Create(adapter.Clone())!;
        Remove(value, (key, item) => key is "protocol" or "token" or "adapterBuild" or "profileDirectory" or "resultJson" or "prepareMs" or "compileMs" or "invokeMs" or "invocationAttempted"
            || key == "nextOffset" && item?.ToString() == "-1" || key == "errorLine" && item?.ToString() == "0" || item is null || item is JsonValue && item.ToString().Length == 0, recurse: false);
        if (state != "observed")
        {
            // No entity was read, so its zero position is not an observation.
            foreach (var key in new[] { "position", "angles", "total" }) value.Remove(key);
            if (attempted is { } sent) value["invocationAttempted"] = sent;
        }
        value["state"] = state;
        value["processId"] = processId;
        value["operationId"] = operationId;
        if (log is not null) value["log"] = log.DeepClone();
        return value;
    }

    // Optional parameters are already absent from "required"; "or null, default null" on each adds no information.
    internal static JsonElement Schema(JsonElement schema)
    {
        var value = JsonNode.Parse(schema.GetRawText());
        Simplify(value);
        return JsonSerializer.SerializeToElement(value);

        static void Simplify(JsonNode? node)
        {
            if (node is JsonArray array) { foreach (var item in array) Simplify(item); return; }
            if (node is not JsonObject value) return;
            if (value.ContainsKey("type") && value.TryGetPropertyValue("default", out var fallback) && fallback is null) value.Remove("default");
            if (value["type"] is JsonArray types && types.FirstOrDefault(t => t?.ToString() == "null") is { } none)
            {
                types.Remove(none);
                if (types.Count == 1) value["type"] = types[0]!.DeepClone();
            }
            foreach (var child in value.ToArray()) Simplify(child.Value);
        }
    }

    // The SDK reports a missing or mistyped argument only as "An error occurred invoking 'tool'." Name what was wrong.
    // Every tool wraps its own failures in McpException, so anything else was thrown while binding arguments.
    internal static McpRequestHandler<CallToolRequestParams, CallToolResult> ExplainArguments(McpRequestHandler<CallToolRequestParams, CallToolResult> next) => async (request, ct) =>
    {
        try { return await next(request, ct); }
        catch (Exception ex) when (ex is ArgumentException or JsonException && request.MatchedPrimitive is McpServerTool)
        {
            var problem = ArgumentProblem(((McpServerTool)request.MatchedPrimitive!).ProtocolTool.InputSchema, request.Params?.Arguments);
            if (problem is null) throw;
            throw new McpException("The tool did not run. " + problem);
        }
    };

    internal static string? ArgumentProblem(JsonElement schema, IDictionary<string, JsonElement>? arguments)
    {
        arguments ??= new Dictionary<string, JsonElement>();
        var known = schema.TryGetProperty("properties", out var properties) ? properties.EnumerateObject().ToDictionary(p => p.Name, p => p.Value) : [];
        var required = schema.TryGetProperty("required", out var names) ? names.EnumerateArray().Select(n => n.GetString()!).ToArray() : [];
        var parts = new List<string>();
        if (required.Where(n => !arguments.ContainsKey(n)).ToArray() is { Length: > 0 } missing) parts.Add("Missing required: " + string.Join(", ", missing) + ".");
        foreach (var (name, value) in arguments)
            if (known.TryGetValue(name, out var expected) && expected.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                !(type.GetString() switch
                {
                    "string" => value.ValueKind == JsonValueKind.String,
                    "integer" => value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out _) || value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out _),
                    "number" => value.ValueKind == JsonValueKind.Number,
                    "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                    "array" => value.ValueKind == JsonValueKind.Array,
                    "object" => value.ValueKind == JsonValueKind.Object,
                    _ => true
                }) && !(value.ValueKind == JsonValueKind.Null && !required.Contains(name)))
                parts.Add($"{name} must be {type.GetString()}.");
        if (parts.Count == 0) return null;
        if (arguments.Keys.Where(n => !known.ContainsKey(n)).ToArray() is { Length: > 0 } unknown) parts.Add("Unknown: " + string.Join(", ", unknown) + ".");
        return string.Join(" ", parts);
    }
}
