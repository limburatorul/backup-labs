using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace Backup;

/// A Net Labs Home this PC backs up: its address as Net Labs writes it (http://192.168.1.10:3000/) and the key Backup Labs
/// made on it, DPAPI-protected. The password typed to connect is never kept.
public sealed class HomeLink
{
    public string Address { get; set; } = "";
    public string Key { get; set; } = "";
    /// The Homeport apps left out, by its key for them; the others, those added there later too, are taken.
    public List<string> Skip { get; set; } = new();
}

/// What Net Labs keeps away from plain files is backed up as files: before each run they are written into a folder of
/// Backup Labs' own, which is the job's source, so schedules, formats, keeping and restoring all stay the engine's.
///   Net Labs Home: its own backup (GET /backup) and its DHCP settings (left out of that backup), through its API.
///   Net Labs on this PC: the Settings value in HKLM (every user may read it; writing it back needs administrator rights).
/// A restore to the original places writes the files back, and then sends them to Net Labs Home or into Net Labs.
static class NetLabs
{
    public static readonly string HomeRoot = Path.Combine(Store.DataDir, "Net Labs Home");
    public static readonly string PcFolder = Path.Combine(Store.DataDir, "Net Labs");
    public const string HomeBackup = "netlabs-home-backup.json", HomeDhcp = "netlabs-home-dhcp.json", HomeAddress = "netlabs-home-address.txt";
    public const string PcSettings = "netlabs-settings.json";
    const string SettingsKey = @"SOFTWARE\ProtagonistLabs\Net Labs", SettingsValue = "Settings";

    /// A source that is one of these folders: written before the run, not watched for changes.
    public static bool Is(string source) => Inside(source, HomeRoot) || Same(source, PcFolder);

    public static string HomeFolder(Uri address) =>
        Path.Combine(HomeRoot, string.Concat($"{address.Host}_{address.Port}".Select(c => Path.GetInvalidFileNameChars().Contains(c) || c == ':' ? '-' : c)));

    /// "Net Labs Home at 192.168.1.10:3000" for a source list row; other paths as they are.
    public static string Label(string source)
    {
        if (Same(source, PcFolder)) return "Net Labs on this PC (its settings)";
        if (!Inside(source, HomeRoot)) return source;
        var file = Path.Combine(source, HomeAddress);
        return "Net Labs Home at " + (File.Exists(file) && Uri.TryCreate(File.ReadAllText(file).Trim(), UriKind.Absolute, out var u) ? u.Authority : Path.GetFileName(source));
    }

    /// Writes every Net Labs source of the job; throws with a sentence for the job's status when one can't be had.
    public static async Task Refresh(IEnumerable<string> sources, List<HomeLink> homes)
    {
        foreach (var src in sources)
        {
            if (Same(src, PcFolder)) ExportPc();
            else if (Inside(src, HomeRoot))
            {
                var link = homes.FirstOrDefault(h => Same(HomeFolder(new Uri(h.Address)), src))
                           ?? throw new InvalidOperationException($"{Label(src)} isn't connected on this PC: remove it from the job and add it again.");
                await ExportHome(link);
            }
        }
    }

    // ---- Net Labs on this PC ----

    public static bool PcInstalled()
    {
        using var key = Registry.LocalMachine.OpenSubKey(SettingsKey);
        return key?.GetValue(SettingsValue) is string;
    }

    public static void ExportPc()
    {
        string json;
        using (var key = Registry.LocalMachine.OpenSubKey(SettingsKey))
            json = key?.GetValue(SettingsValue) as string ?? throw new InvalidOperationException("Net Labs isn't on this PC, or has no settings yet.");
        Directory.CreateDirectory(PcFolder);
        Write(Path.Combine(PcFolder, PcSettings), json);
    }

    /// In the elevated copy: Net Labs' service stopped (which puts Windows' DNS back), the settings written, the service
    /// started again. The DNS servers the adapters had before the filter (SavedDns) are dropped: the stop has just put
    /// them back, and the start saves them afresh; a backup's would be another day's, or another PC's.
    public static void RestorePc(string file)
    {
        var settings = JsonNode.Parse(File.ReadAllText(file)) as JsonObject;
        if (settings?["Lists"] is not JsonArray) throw new InvalidOperationException("That file isn't Net Labs' settings.");
        settings["SavedDns"] = new JsonObject();
        Net("stop");
        using (var key = Registry.LocalMachine.CreateSubKey(SettingsKey))
            key.SetValue(SettingsValue, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), RegistryValueKind.String);
        Net("start");
    }

    static void Net(string verb)
    {
        using var p = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("net.exe", $"{verb} NetLabs")
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!;
        var stderr = p.StandardError.ReadToEndAsync();
        p.StandardOutput.ReadToEnd();
        p.WaitForExit();
        var said = stderr.Result;
        // already as asked: NET HELPMSG 3521 (not started) on a stop, 2182 (already started) on a start
        if (p.ExitCode != 0 && !said.Contains("3521") && !said.Contains("2182"))
            throw new InvalidOperationException($"Net Labs' service didn't {verb}: {said.Trim()}");
    }

    // ---- Net Labs Home ----

    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    /// The server's address as typed (192.168.1.5, nas.local:3000, http://192.168.1.5:3000/), read the way Net Labs reads
    /// it: http unless https is written, port 3000 unless another is, nothing after it. Null when it isn't an address.
    public static Uri? Address(string text)
    {
        text = text.Trim();
        bool scheme = text.Contains("://");
        if (!Uri.TryCreate(scheme ? text : "http://" + text, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https")
            || u.UserInfo.Length > 0 || u.Host.Length == 0 || u.PathAndQuery is not "/" || u.Fragment.Length > 0) return null;
        return new UriBuilder(u.Scheme, u.Host, u.IsDefaultPort && !scheme ? 3000 : u.Port, "/").Uri;
    }

    /// Whether the server still waits for its first password, and whether signing in takes a code too.
    public static async Task<(bool NeedsSetup, bool TwoStep)> Ask(Uri address)
    {
        var json = await Call(address, HttpMethod.Get, "setup", null, null);
        return (json.GetProperty("needsSetup").GetBoolean(), json.TryGetProperty("twoStep", out var t) && t.GetBoolean());
    }

    /// Signs in with the password (setting it first on a server that has none, when `setUp`) and makes a key named after
    /// this PC; a key of that name made before is replaced. The cookie is this call's only.
    public static async Task<HomeLink> Connect(Uri address, string password, string? code, bool setUp)
    {
        using var handler = new HttpClientHandler { CookieContainer = new CookieContainer() };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(30) };
        await Call(address, HttpMethod.Post, setUp ? "setup" : "login", new { password, code }, null, http);
        var made = await Call(address, HttpMethod.Post, "keys", new { name = $"Backup Labs on {Environment.MachineName}" }, null, http);
        try { await Call(address, HttpMethod.Post, "logout", new { }, null, http); } catch (InvalidOperationException) { } // the key is made either way
        return new HomeLink { Address = address.ToString(), Key = Crypto.Protect(made.GetProperty("key").GetString()!) };
    }

    public static async Task ExportHome(HomeLink link)
    {
        var address = new Uri(link.Address);
        var key = Crypto.Unprotect(link.Key);
        var backup = await Call(address, HttpMethod.Get, "backup", null, key);
        var dhcp = await Call(address, HttpMethod.Get, "dhcp", null, key);
        var folder = HomeFolder(address);
        Directory.CreateDirectory(folder);
        Write(Path.Combine(folder, HomeBackup), JsonSerializer.Serialize(backup, Indented));
        // the settings only: what it is doing now (leases, running) isn't something to put back
        Write(Path.Combine(folder, HomeDhcp), JsonSerializer.Serialize(new
        {
            enabled = dhcp.GetProperty("enabled").GetBoolean(), from = dhcp.GetProperty("from").GetString(), to = dhcp.GetProperty("to").GetString(),
            router = dhcp.GetProperty("router").GetString(), leaseHours = dhcp.GetProperty("leaseHours").GetInt32(), @fixed = dhcp.GetProperty("fixed").GetString(),
        }, Indented));
        Write(Path.Combine(folder, HomeAddress), link.Address);
    }

    /// The folder's backup sent back to the server: everything its own restore takes, then the DHCP settings. Returns what
    /// to tell: DHCP refused (another DHCP server answers, say) is said, not thrown, since the rest is already back.
    public static async Task<string> RestoreHome(HomeLink link, string folder)
    {
        var address = new Uri(link.Address);
        var key = Crypto.Unprotect(link.Key);
        var backup = JsonNode.Parse(File.ReadAllText(Path.Combine(folder, HomeBackup)));
        await Call(address, HttpMethod.Post, "restore", backup, key);
        var dhcpFile = Path.Combine(folder, HomeDhcp);
        if (!File.Exists(dhcpFile)) return "Restored.";
        var dhcp = JsonNode.Parse(File.ReadAllText(dhcpFile))!.AsObject();
        dhcp["secondDns"] ??= ""; // GET /dhcp doesn't give it, PUT wants it: none
        try { await Call(address, HttpMethod.Put, "dhcp", dhcp, key); return "Restored, DHCP included."; }
        catch (InvalidOperationException e) { return $"Restored, but its DHCP server didn't start: {e.Message}"; }
    }

    /// Thrown when the server no longer takes Backup Labs' key (reinstalled, or the key removed): connect again.
    public sealed class KeyRefused(string message) : InvalidOperationException(message);

    static async Task<JsonElement> Call(Uri address, HttpMethod method, string path, object? body, string? key, HttpClient? http = null)
    {
        var request = new HttpRequestMessage(method, new Uri(address, "api/v1/" + path));
        if (key != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", key);
        else request.Headers.Add("X-Requested-With", "netlabs-home"); // what the page sends; a key needs none
        if (body != null) request.Content = new StringContent(body is JsonNode n ? n.ToJsonString() : JsonSerializer.Serialize(body), Encoding.UTF8, "application/json");
        HttpResponseMessage r;
        try { r = await (http ?? Http).SendAsync(request); }
        catch (Exception e) when (e is HttpRequestException or TaskCanceledException)
        {
            throw new InvalidOperationException($"Net Labs Home doesn't answer at {address.Authority}. Is it on, and the address right?");
        }
        using (r)
        {
            var text = await r.Content.ReadAsStringAsync();
            JsonElement json = default;
            try { if (text.Length > 0) json = JsonDocument.Parse(text).RootElement.Clone(); } catch (JsonException) { }
            if (r.IsSuccessStatusCode && json.ValueKind == JsonValueKind.Object) return json;
            string? said = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("error", out var e) ? e.GetString() : null;
            throw r.StatusCode switch
            {
                HttpStatusCode.Unauthorized => new KeyRefused($"Net Labs Home at {address.Authority} no longer takes Backup Labs' key: connect it again."),
                HttpStatusCode.Forbidden => new InvalidOperationException($"Net Labs Home at {address.Authority} refused this PC: its address isn't on the home network (AllowedNetworks, on the server)."),
                HttpStatusCode.TooManyRequests => new InvalidOperationException("Too many tries: wait a minute and try again."),
                _ when said != null => new InvalidOperationException(said),
                _ when r.IsSuccessStatusCode => new InvalidOperationException($"{address.Authority} answered, but not as Net Labs Home does. Is that its address and port?"),
                _ => new InvalidOperationException($"Net Labs Home answered {(int)r.StatusCode} {r.ReasonPhrase}."),
            };
        }
    }

    static readonly JsonSerializerOptions Indented = new() { WriteIndented = true };

    // only when it differs: an unchanged setting stays an unchanged file, hard-linked from one backup to the next
    static void Write(string file, string text)
    {
        if (File.Exists(file) && File.ReadAllText(file) == text) return;
        File.WriteAllText(file, text);
    }

    static bool Same(string a, string b) => string.Equals(Path.GetFullPath(a).TrimEnd('\\'), Path.GetFullPath(b).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase);
    static bool Inside(string child, string parent) =>
        Path.GetFullPath(child).StartsWith(Path.GetFullPath(parent).TrimEnd('\\') + "\\", StringComparison.OrdinalIgnoreCase);
}
