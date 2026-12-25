using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Backup;

/// Homeport's apps (Docker containers), backed up as files. Homeport makes the backups on its server, on its own schedule;
/// before each run the newest of every app is fetched into a folder of Backup Labs' own, which is the job's source. The
/// key only reads backups. A restore is Homeport's: it takes the file back ("Restore from a file…").
static class Homeport
{
    public static readonly string Root = Path.Combine(Store.DataDir, "Homeport");
    const string AddressFile = "homeport-address.txt", Ending = ".tar.gz";

    public static bool Is(string source) => Path.GetFullPath(source).StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase);

    public static string FolderFor(Uri address) =>
        Path.Combine(Root, string.Concat($"{address.Host}_{address.Port}".Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '-' : c)));

    /// "Homeport at 192.168.1.10:3000 (its apps)" for a source list row.
    public static string Label(string source)
    {
        var file = Path.Combine(source, AddressFile);
        return "Homeport at " + (File.Exists(file) && Uri.TryCreate(File.ReadAllText(file).Trim(), UriKind.Absolute, out var u) ? u.Authority : Path.GetFileName(source)) + " (its apps)";
    }

    /// Makes a key named after this PC with the admin password, which isn't kept; one of that name made before is replaced.
    public static async Task<HomeLink> Connect(Uri address, string password)
    {
        using var made = await Send(address, HttpMethod.Post, "api/backups/key", Uri.EscapeDataString(password), new { name = $"Backup Labs on {Environment.MachineName}" });
        var link = new HomeLink { Address = address.ToString(), Key = Crypto.Protect((await Json(address, made)).GetProperty("key").GetString()!) };
        Directory.CreateDirectory(FolderFor(address));
        File.WriteAllText(Path.Combine(FolderFor(address), AddressFile), link.Address);
        return link;
    }

    /// The apps that have a backup there: Homeport's key for each, its name and the size of its newest backup.
    public static async Task<List<(string Key, string Name, long Size)>> Apps(HomeLink link)
    {
        var address = new Uri(link.Address);
        using var list = await Send(address, HttpMethod.Get, "api/backups", Crypto.Unprotect(link.Key), null);
        return (await Json(address, list)).GetProperty("apps").EnumerateArray()
            .Where(a => a.GetProperty("files").GetArrayLength() > 0 && FileFor(a.GetProperty("key").GetString()!) != null)
            .Select(a => (a.GetProperty("key").GetString()!, FileFor(a.GetProperty("key").GetString()!)![..^Ending.Length], a.GetProperty("files")[0].GetProperty("size").GetInt64())).ToList();
    }

    public static async Task Refresh(IEnumerable<string> sources, List<HomeLink> links, Action<double, string> progress, CancellationToken ct)
    {
        foreach (var src in sources.Where(Is))
            await Fetch(links.FirstOrDefault(l => string.Equals(FolderFor(new Uri(l.Address)), Path.GetFullPath(src).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"{Label(src)} isn't connected on this PC: remove it from the job and add it again."), progress, ct);
    }

    /// The newest backup of each app, under the app's name and with the time it was made: one already here isn't fetched
    /// again, so it stays an unchanged file, hard-linked from one backup to the next.
    public static async Task Fetch(HomeLink link, Action<double, string> progress, CancellationToken ct)
    {
        var address = new Uri(link.Address);
        var key = Crypto.Unprotect(link.Key);
        var folder = FolderFor(address);
        Directory.CreateDirectory(folder);
        foreach (var part in Directory.EnumerateFiles(folder, "*.part")) File.Delete(part);
        using var list = await Send(address, HttpMethod.Get, "api/backups", key, null, ct);
        var keep = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var app in (await Json(address, list)).GetProperty("apps").EnumerateArray())
        {
            var id = app.GetProperty("key").GetString()!;
            if (app.GetProperty("files").EnumerateArray().FirstOrDefault() is not { ValueKind: JsonValueKind.Object } newest) continue;
            var remote = newest.GetProperty("file").GetString()!;
            if (FileFor(id) is not string name || link.Skip.Contains(id)) continue;
            var file = new FileInfo(Path.Combine(folder, name));
            var (made, size) = (DateTimeOffset.FromUnixTimeMilliseconds(newest.GetProperty("t").GetInt64()).UtcDateTime, newest.GetProperty("size").GetInt64());
            keep.Add(name);
            if (file.Exists && file.Length == size && file.LastWriteTimeUtc == made) continue;
            var part = file.FullName + ".part";
            using (var r = await Send(address, HttpMethod.Get, $"api/backups/{Uri.EscapeDataString(id)}/{Uri.EscapeDataString(remote)}", key, null, ct))
            {
                if (!r.IsSuccessStatusCode) await Json(address, r); // throws what it says
                await using var from = await r.Content.ReadAsStreamAsync(ct);
                await using var to = File.Create(part);
                var buffer = new byte[1 << 20];
                long got = 0;
                try
                {
                    for (int n; (n = await from.ReadAsync(buffer, ct)) > 0; got += n)
                    {
                        await to.WriteAsync(buffer.AsMemory(0, n), ct);
                        progress(size > 0 ? Math.Min(1, (double)got / size) : 0, $"Fetching {app.GetProperty("name").GetString()} from Homeport");
                    }
                }
                catch (Exception e) when (e is HttpRequestException or IOException) { throw new InvalidOperationException($"Fetching {name} from Homeport stopped: {e.Message}"); }
                if (got != size) throw new InvalidOperationException($"Fetching {name} from Homeport stopped before its end.");
            }
            File.SetLastWriteTimeUtc(part, made);
            File.Move(part, file.FullName, true);
        }
        // an app unticked here, or whose backups were deleted in Homeport, leaves the folder, so it leaves the next backups too
        foreach (var f in Directory.EnumerateFiles(folder, "*" + Ending)) if (!keep.Contains(Path.GetFileName(f))) File.Delete(f);
    }

    /// The file an app's backup is kept in: "paperless.tar.gz" for a stack, "gitea (container).tar.gz" for a container on its
    /// own, which can have a stack's name. Null when the server names something else, which could reach outside the folder.
    public static string? FileFor(string key) =>
        System.Text.RegularExpressions.Regex.IsMatch(key, @"\A[sc]-[a-zA-Z0-9][a-zA-Z0-9_.-]{0,127}\z") ? key[2..] + (key[0] == 'c' ? " (container)" : "") + Ending : null;

    // no limit on how long a download takes, only on how long the server takes to begin
    static readonly HttpClient Http = new() { Timeout = Timeout.InfiniteTimeSpan };

    static async Task<HttpResponseMessage> Send(Uri address, HttpMethod method, string path, string bearer, object? body, CancellationToken ct = default)
    {
        var request = new HttpRequestMessage(method, new Uri(address, path));
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (body != null) request.Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(30));
        try { return await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, limit.Token); }
        catch (Exception e) when (e is HttpRequestException || e is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new InvalidOperationException($"Homeport doesn't answer at {address.Authority}. Is it on, and the address right?");
        }
    }

    static async Task<JsonElement> Json(Uri address, HttpResponseMessage r)
    {
        JsonElement json = default;
        try { json = JsonDocument.Parse(await r.Content.ReadAsStringAsync()).RootElement.Clone(); } catch (JsonException) { }
        if (r.IsSuccessStatusCode && json.ValueKind == JsonValueKind.Object) return json;
        var said = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var e) ? e.GetString() : null;
        throw new InvalidOperationException(r.StatusCode switch
        {
            HttpStatusCode.Unauthorized when r.RequestMessage!.Method == HttpMethod.Get => $"Homeport at {address.Authority} no longer takes Backup Labs' key: remove it from the job and add it again.",
            HttpStatusCode.NotFound when said == "Not found" => $"The Homeport at {address.Authority} is too old to be backed up: update it first.",
            _ => said ?? $"{address.Authority} answered, but not as Homeport does. Is that its address and port?",
        });
    }
}
