using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Backup;

// Self-update, ported from File Labs (vault: File Labs/Release si update.md):
//   • check 3 s after launch and every 60 minutes: the app lives in the tray for days;
//   • a check that fails (offline, timeout, GitHub rate limit or 5xx, an unreadable answer) throws,
//     so it is never mistaken for "nothing newer": the manual check says it couldn't check, the
//     automatic one stays quiet and tries again next hour;
//   • "Later" silences that one version for this session only, and the manual check ignores it,
//     because asking explicitly deserves an answer;
//   • updating downloads the release's installer, checks its size and the SHA-256 GitHub publishes
//     for it, then starts it through the shell. It asks for administrator rights (Backup Labs installs per
//     machine since 1.6.0, in Program Files), waits for a running backup, restore or clone to end
//     (Program.BusyMark), stops the app and starts the new version when it is done; a "no" to the UAC
//     prompt leaves this version running as it was;
//   • without that prompt, when the user turned it on: AutoInstall.cs.
public static class Updater
{
    public const string Repo = "limburatorul/backup-labs";

    public record Release(Version Version, string Tag, string Notes, string AssetUrl, long AssetSize, string? Sha256);

    public static Version Current => typeof(Updater).Assembly.GetName().Version is { } v ? new Version(v.Major, v.Minor, v.Build) : new Version(0, 0, 0);
    static string? dismissed; // tag the user said "Later" to; deliberately not persisted

    static readonly HttpClient http = new() { Timeout = TimeSpan.FromSeconds(30) };

    // the tests point this at an unreachable host or a local server that answers 403
    internal static string Feed = $"https://api.github.com/repos/{Repo}/releases/latest";

    public const string CheckFailed = "Couldn't check for updates — no connection or GitHub is busy. Try again later.";

    /// True for the exceptions a failed check throws (as opposed to a bug).
    public static bool Failed(Exception ex) =>
        ex is HttpRequestException or TaskCanceledException or JsonException or KeyNotFoundException or InvalidOperationException;

    /// The latest release when it is newer than what's running, else null. Throws when the check
    /// itself failed (see Failed).
    public static async Task<Release?> Check(bool manual)
    {
        var release = await Latest();
        if (release == null || release.Version <= Current) return null;
        if (!manual && release.Tag == dismissed) return null; // "Later" must not become a nag
        return release;
    }

    /// The latest release as published, whatever its version; null when it has no installer.
    /// Throws when GitHub couldn't be asked or its answer couldn't be read.
    public static async Task<Release?> Latest()
    {
        var request = new HttpRequestMessage(HttpMethod.Get, Feed);
        request.Headers.UserAgent.ParseAdd("BackupLabs");
        using var response = await http.SendAsync(request);
        response.EnsureSuccessStatusCode(); // 403 (rate limit) and 5xx are failures, not "nothing new"
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var tag = root.GetProperty("tag_name").GetString() ?? "";
        if (!Version.TryParse(tag.TrimStart('v', 'V'), out var version)) throw new JsonException($"tag {tag} is not a version");
        var asset = root.GetProperty("assets").EnumerateArray()
            .FirstOrDefault(a => (a.GetProperty("name").GetString() ?? "").EndsWith("setup.exe", StringComparison.OrdinalIgnoreCase));
        if (asset.ValueKind != JsonValueKind.Object) return null; // a release without an installer: nothing to install
        // GitHub publishes each asset's SHA-256 as "sha256:<hex>"
        var digest = asset.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString() : null;
        return new Release(version, tag, root.GetProperty("body").GetString() ?? "",
                           asset.GetProperty("browser_download_url").GetString()!, asset.GetProperty("size").GetInt64(),
                           digest?.StartsWith("sha256:") == true ? digest[7..] : null);
    }

    public static void Dismiss(Release release) => dismissed = release.Tag;

    /// Downloads the installer into the folder (the temp folder), reporting 0..1 progress. Returns its path.
    public static async Task<string> Download(Release release, IProgress<double> progress, CancellationToken token, string? folder = null)
    {
        var path = Path.Combine(folder ?? Path.GetTempPath(), $"BackupLabs-{release.Version}-setup.exe");
        using (var response = await http.GetAsync(release.AssetUrl, HttpCompletionOption.ResponseHeadersRead, token))
        {
            response.EnsureSuccessStatusCode();
            var total = response.Content.Headers.ContentLength ?? release.AssetSize;
            using var source = await response.Content.ReadAsStreamAsync(token);
            using var file = File.Create(path);
            var buffer = new byte[128 * 1024];
            long done = 0;
            int n;
            while ((n = await source.ReadAsync(buffer, token)) > 0)
            {
                await file.WriteAsync(buffer.AsMemory(0, n), token);
                done += n;
                progress.Report(total > 0 ? (double)done / total : 0);
            }
        }
        // A truncated download would otherwise be run as an installer.
        var length = new FileInfo(path).Length;
        if (length != release.AssetSize)
        {
            File.Delete(path);
            throw new IOException($"Download is {MainWindow.Size(length)}, expected {MainWindow.Size(release.AssetSize)}");
        }
        // The size catches a cut-off download; the checksum catches everything else. This file is about
        // to be run as an installer, so one that differs from what was published never is.
        if (release.Sha256 != null && !Same(path, release))
        {
            File.Delete(path);
            throw new IOException("The download doesn't match the checksum GitHub published for it");
        }
        return path;
    }

    /// Whether the file is the release's installer, by its checksum.
    public static bool Same(string path, Release release)
    {
        using var file = File.OpenRead(path);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).Equals(release.Sha256, StringComparison.OrdinalIgnoreCase);
    }

    /// Starts the installer, which installs for every user and so asks Windows for permission (UAC), then stops this
    /// app itself and starts the new version when it is done (its [Run] entry for a silent install). The process ends with
    /// the app still running when nothing was installed.
    public static Process Install(string installer) =>
        // Not Verb = "runas": started elevated, Setup has no un-elevated user to go back to, and its runasoriginaluser restart
        // brought the app back as administrator (26.10.2026: File Labs, whose pipe then refused every hand-off). Setup asks for
        // elevation itself (PrivilegesRequired=admin, asInvoker manifest) and restarts the app as the user.
        Process.Start(new ProcessStartInfo(installer, "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /WAIT=1") { UseShellExecute = true })!;
}
