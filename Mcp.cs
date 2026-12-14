using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;

namespace Backup;

/// <summary>
/// <c>BackupLabs.exe --mcp</c>: a Model Context Protocol server on standard input and output, what an AI client (Claude
/// Desktop, Claude Code, any agent) starts. It reads the jobs and their backups here and asks the running app for a backup,
/// the same as <c>--run</c>. Nothing restores or deletes, nothing listens on the network. JSON-RPC, one message per line.
/// </summary>
static class Mcp
{
    static JsonObject Tool(string name, string description, bool readOnly, params (string Name, string Type, string Description)[] props)
    {
        var properties = new JsonObject();
        foreach (var (n, t, d) in props) properties[n] = new JsonObject { ["type"] = t, ["description"] = d };
        return new()
        {
            ["name"] = name, ["description"] = description,
            ["annotations"] = new JsonObject { ["readOnlyHint"] = readOnly, ["destructiveHint"] = false, ["openWorldHint"] = false },
            ["inputSchema"] = new JsonObject { ["type"] = "object", ["properties"] = properties, ["required"] = new JsonArray([.. props.Where(p => p.Name != "query" || name == "find_file").Select(p => (JsonNode)p.Name)]) },
        };
    }

    const string JobArg = "Job name or id, from list_jobs";

    static readonly JsonArray Tools =
    [
        Tool("list_jobs", "Lists the backup jobs as JSON: name, id, what they back up, where to, format, schedule, how many backups are kept, and the last run and its result.", true),
        Tool("list_backups", "Lists a job's backups, newest first: the time each was made.", true, ("job", "string", JobArg)),
        Tool("find_file", "Finds files whose name contains the text in a job's backups: every distinct version, with the backup it is in, its path, date and size.", true,
            ("job", "string", JobArg), ("query", "string", "Part of a file name")),
        Tool("run_backup", "Backs up a job now, in the running Backup Labs (started in the tray if needed), and waits for the result. Old backups are thinned by the job's own Keep setting, as on every run.", false,
            ("job", "string", JobArg)),
        Tool("verify_backup", "Reads a job's newest backup through and says whether every file is readable and whole.", true, ("job", "string", JobArg)),
    ];

    public static int Serve()
    {
        using var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        using var output = Console.OpenStandardOutput();
        while (input.ReadLine() is { } line)
        {
            if (line.Length == 0) continue;
            JsonObject? reply;
            try { reply = Handle(JsonNode.Parse(line)!.AsObject()); }
            catch (Exception e) when (e is JsonException or InvalidOperationException) { reply = Error(null, -32700, "Parse error"); }
            if (reply is null) continue; // a notification
            output.Write(Encoding.UTF8.GetBytes(reply.ToJsonString() + "\n"));
            output.Flush();
        }
        return 0;
    }

    static JsonObject Error(JsonNode? id, int code, string message) =>
        new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };

    internal static JsonObject? Handle(JsonObject req)
    {
        var id = req["id"];
        if (id is null) return null;
        JsonNode result;
        switch (req["method"]?.GetValue<string>())
        {
            case "initialize":
                result = new JsonObject
                {
                    ["protocolVersion"] = req["params"]?["protocolVersion"]?.DeepClone() ?? "2025-06-18",
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "backup-labs", ["version"] = typeof(Mcp).Assembly.GetName().Version?.ToString(3) },
                };
                break;
            case "ping": result = new JsonObject(); break;
            case "tools/list": result = new JsonObject { ["tools"] = Tools.DeepClone() }; break;
            case "tools/call":
                var (code, text) = Call(req["params"]?["name"]?.GetValue<string>() ?? "", req["params"]?["arguments"] as JsonObject ?? []);
                result = new JsonObject
                {
                    ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = text }),
                    ["isError"] = code == 2,
                };
                break;
            default: return Error(id, -32601, "Method not found");
        }
        return new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = result };
    }

    /// A tool's exit code (0 done, 1 done with a warning, 2 failed, as --run) and text.
    internal static (int, string) Call(string tool, JsonObject a)
    {
        var name = a["job"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
        if (tool == "list_jobs") return (0, Jobs());
        if (tool is not ("list_backups" or "find_file" or "run_backup" or "verify_backup")) return (2, $"No such tool: {tool}");
        if (Headless.Find(name) is not Job job)
            return (2, $"No Backup Labs job is called \"{name}\". Jobs: {string.Join(", ", Store.Peek()?.Jobs.Select(j => j.Name) ?? [])}");
        var output = new StringWriter();
        int code;
        switch (tool)
        {
            case "run_backup": code = Headless.Run(job.Id, output, output); break;
            case "verify_backup": code = Headless.Verify(job.Id, output, output); break;
            default:
                Drives.Present(job);
                var snapshots = Engine.Snapshots(job.Destination);
                if (snapshots.Count == 0) return (2, $"{job.Name}: no backup in {job.Destination} yet.");
                if (tool == "list_backups") return (0, string.Join("\n", snapshots.AsEnumerable().Reverse().Select(Path.GetFileName)));
                var query = a["query"] is JsonValue q && q.TryGetValue<string>(out var t) ? t.Trim() : "";
                if (query.Length == 0) return (2, "query: part of a file name is needed.");
                try
                {
                    var found = Engine.Find(snapshots, query, job.Format == "Encrypted" ? job.PlainPassword() : null, CancellationToken.None);
                    if (found.Count == 0) return (0, $"No file whose name contains \"{query}\" in {job.Name}'s backups.");
                    return (0, JsonSerializer.Serialize(found.Take(200).Select(f => new { backup = Path.GetFileName(f.Snapshot), path = f.Rel, modified = f.Modified, size = f.Size }))
                        + (found.Count > 200 ? $"\n{found.Count - 200} more; narrow the name." : ""));
                }
                catch (Exception e) when (e is InvalidDataException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
                {
                    return (2, $"{job.Name}: the backups cannot be read: {e.Message}");
                }
        }
        return (code, output.ToString().Trim());
    }

    static string Jobs() => JsonSerializer.Serialize((Store.Peek()?.Jobs ?? []).Select(j => new
    {
        name = j.Name, id = j.Id, sources = j.Sources.Select(Databases.Label), destination = j.Destination, format = j.Format,
        schedule = j.IntervalHours == 0 ? "manual" : j.IntervalHours == 24 ? $"daily at {j.At / 60:00}:{j.At % 60:00}"
            : j.IntervalHours == 168 ? $"weekly, {j.Day} at {j.At / 60:00}:{j.At % 60:00}" : $"every {j.IntervalHours} hours",
        realTime = j.RealTime, keep = j.SmartKeep ? "smart: all from the last 24 h, one a day for a month, one a week for a year" : $"the last {j.Keep}",
        lastRun = j.LastAttempt, lastResult = j.LastResult,
    }), new JsonSerializerOptions { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping });
}
