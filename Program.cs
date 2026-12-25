using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Windows;

namespace Backup;

static class Program
{
    /// The running app's mutex; with ".Show", the event that wakes it.
    public static string Instance => @"Local\limburatorul.BackupLabs" + (Ecosystem.TestRoot == null ? "" : ".Test");

    /// Exists while a backup, a restore or a clone runs: the installer, which stops the app, waits for its end
    /// or refuses to start (PrepareToInstall in installer\BackupLabs.iss). For the whole PC and open to everyone, as the installer stops every
    /// user's copy and may run as another user, the administrator.
    public static Mutex BusyMark()
    {
        var access = new MutexSecurity();
        access.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(false, Instance.Replace("Local", "Global") + ".Busy", out _, access);
    }

    [STAThread]
    static int Main(string[] args)
    {
        if (args.Length == 2 && args[0] == "--elevated-job") return Elevated.Run(args[1]);
        if (args.Length == 2 && args[0] == "--elevated-clone") return Elevated.RunClone(args[1]);
        if (args.Length == 2 && args[0] == "--elevated-netlabs") return Elevated.RunNetLabs(args[1]);

        if (args.Length == 1 && args[0] == "--mcp") return Mcp.Serve();
        var instance = Instance;
        var verifyAt = Array.IndexOf(args, "--verify");
        if (verifyAt >= 0 && verifyAt + 1 < args.Length) return Headless.Verify(args[verifyAt + 1], Console.Out, Console.Error);
        var runAt = Array.IndexOf(args, "--run");
        if (runAt >= 0 && runAt + 1 < args.Length) return Headless.Run(args[runAt + 1], Console.Out, Console.Error);
        using var mutex = new Mutex(true, instance, out bool first);
        using var show = new EventWaitHandle(false, EventResetMode.AutoReset, instance + ".Show");
        // folders and files to back up, from File Labs' "Back up with Backup Labs" or any command line
        var paths = args.Where(a => !a.StartsWith("--")).ToList();
        // a whole job from a sister app (Shelf's game saves): read now, the app that wrote the file may delete it
        var at = Array.IndexOf(args, "--job-from");
        if (at >= 0 && at + 1 < args.Length)
        {
            paths.Remove(args[at + 1]);
            Directory.CreateDirectory(Store.DataDir); // for the log, on a PC where Backup Labs never ran
            try
            {
                if (Ecosystem.ReadSpec(File.ReadAllText(args[at + 1])) is JobSpec spec) paths.Add(Ecosystem.Line(spec));
                else Store.Log("--job-from: nothing to back up in " + args[at + 1]);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException) { Store.Log("--job-from: " + e.Message); }
        }
        // a sister app asking for one job on screen (SpaceScan's "Show in Backup Labs")
        var shown = Array.IndexOf(args, "--show-job");
        if (shown >= 0 && shown + 1 < args.Length)
        {
            paths.Remove(args[shown + 1]);
            if (Ecosystem.IsJobId(args[shown + 1])) paths.Add("job:" + args[shown + 1]);
        }
        // a backup double-clicked in Explorer (the installer's .bkl association): the Restore panel on that file
        var open = Array.IndexOf(args, "--open");
        if (open >= 0 && open + 1 < args.Length)
        {
            paths.Remove(args[open + 1]);
            if (Engine.OpenProblem(args[open + 1]) is string why) { Directory.CreateDirectory(Store.DataDir); Store.Log($"--open: ignored {args[open + 1]}: {why}"); }
            else paths.Add("open:" + Path.GetFullPath(args[open + 1]));
        }
        if (!first) { Store.Leave(paths.ToArray()); show.Set(); return 0; } // the running instance comes forward and takes them

        var app = new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        app.Resources = (ResourceDictionary)Application.LoadComponent(new Uri("/BackupLabs;component/Theme.xaml", UriKind.Relative));
        var window = new MainWindow(show);
        if (!args.Contains("--tray")) window.Show();
        window.NewJobFor(paths.Concat(Store.Take()));
        app.Run();
        return 0;
    }
}

// A USB disk can come back under another letter; its volume id stays.
static class Drives
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool GetVolumeNameForVolumeMountPoint(string mountPoint, StringBuilder volumeName, int size);

    public static string Volume(string path)
    {
        var root = Path.IsPathFullyQualified(path) ? Path.GetPathRoot(path) : null;
        if (string.IsNullOrEmpty(root) || root.StartsWith(@"\\")) return "";
        var name = new StringBuilder(64);
        return GetVolumeNameForVolumeMountPoint(root, name, name.Capacity) ? name.ToString() : "";
    }

    /// Whether the job's backup drive is connected; follows it to a new letter if it moved.
    public static bool Present(Job j)
    {
        if (j.DestVolume == "") return Directory.Exists(Path.GetPathRoot(j.Destination) ?? "");
        if (Volume(j.Destination) == j.DestVolume) return true;
        foreach (var d in DriveInfo.GetDrives())
            if (Volume(d.Name) == j.DestVolume)
            {
                var rel = Path.GetRelativePath(Path.GetPathRoot(j.Destination)!, j.Destination);
                j.Destination = rel == "." ? d.Name : Path.Combine(d.Name, rel);
                Store.Log($"{j.Name}: the backup drive is now {d.Name}");
                return true;
            }
        return false;
    }

    /// Whether a backup has to wait for its drive. A job set to run when the drive is plugged in waits for that very drive;
    /// any other only while no drive has the destination's letter, so a stick that was replaced or formatted still works.
    /// A network folder is never waited for: asking an offline one takes seconds, and this is asked every 20 on the UI thread.
    public static bool Missing(Job j) => j.OnDriveConnected ? !Present(j)
        : Path.GetPathRoot(j.Destination) is { Length: > 0 } root && !root.StartsWith(@"\\")
          && new DriveInfo(root).DriveType == DriveType.NoRootDirectory && !Present(j);
}

// Open files need a shadow copy, and that needs administrator rights, so such a job runs in a second,
// elevated copy of the app (one UAC prompt per backup). The two talk through small files next to the
// settings: progress and cancel while it runs, the result at the end.
static class Elevated
{
    public sealed record Outcome(RunResult? Result, string? Error, bool Cancelled, CloneResult? Cloned = null);

    public static string FileFor(string id, string kind) => Path.Combine(Store.DataDir, $"elevated-{id}.{kind}");

    /// What the elevated copy says for a full disk; Windows' own message is in the user's language.
    public const string DriveFull = "The backup drive is full.";

    public static int Run(string jobId) => Serve(jobId, "Backup with open files", (progress, ct) =>
    {
        var job = Store.Load().Jobs.FirstOrDefault(j => j.Id == jobId) ?? throw new InvalidOperationException("The job no longer exists.");
        return new Outcome(Engine.Run(job.Options(), Store.Log, progress, ct), null, false);
    });

    /// A disk clone: reading and writing whole disks needs administrator rights. The request comes as a file.
    public static int RunClone(string id) => Serve(id, "Clone", (progress, ct) =>
    {
        var request = JsonSerializer.Deserialize<CloneRequest>(File.ReadAllText(FileFor(id, "request"))) ?? throw new InvalidOperationException("The clone request is unreadable.");
        return new Outcome(null, null, false, Clone.Run(request, Store.Log, progress, ct));
    });

    /// Net Labs' settings put back: they live in HKLM, and its service is stopped and started around them. The request
    /// file holds the path of the restored settings file.
    public static int RunNetLabs(string id) => Serve(id, "Net Labs restore", (progress, ct) =>
    {
        NetLabs.RestorePc(File.ReadAllText(FileFor(id, "request")));
        return new Outcome(null, null, false);
    });

    static int Serve(string id, string what, Func<Action<double, string>, CancellationToken, Outcome> work)
    {
        using var busy = Program.BusyMark(); // of its own: this copy can outlive the app
        using var cts = new CancellationTokenSource();
        using var watch = new Timer(_ => { if (File.Exists(FileFor(id, "cancel"))) cts.Cancel(); }, null, 500, 500);
        Outcome outcome;
        try
        {
            outcome = work((f, text) =>
            {
                try { File.WriteAllText(FileFor(id, "progress"), f.ToString(CultureInfo.InvariantCulture) + "\n" + text); }
                catch (IOException) { } // the app is reading it right now; the next report comes in 150 ms
            }, cts.Token);
        }
        catch (OperationCanceledException) { outcome = new Outcome(null, null, true); }
        catch (Exception e) { outcome = new Outcome(null, Engine.DiskFull(e) ? DriveFull : e.Message, false); Store.Log($"{what} failed: {e}"); }
        File.WriteAllText(FileFor(id, "result"), JsonSerializer.Serialize(outcome));
        return 0;
    }
}

/// `BackupLabs.exe --run <job name or id>`: Cron Labs, a script or Task Scheduler runs one job and gets its result.
/// The job runs in the app (started in the tray if it isn't running), the same as "Back up now", so the window,
/// the schedule and open-file backups stay in one place. This process waits for it and prints the result.
/// Exit code: 0 done, 1 done with skipped files, 2 failed, cancelled, or no such job.
static class Headless
{
    public static int Run(string name, TextWriter output, TextWriter error)
    {
        var instance = Program.Instance;
        if (Find(name) is not Job job)
        {
            error.WriteLine($"No Backup Labs job is called \"{name}\". Jobs: {string.Join(", ", Store.Peek()?.Jobs.Select(j => j.Name) ?? [])}");
            return 2;
        }
        var before = job.LastAttempt;
        if (!Mutex.TryOpenExisting(instance, out var running))
        {
            // through the shell: the app must not inherit this process's output, or whoever reads it (Cron Labs) waits for the app to close
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(Ecosystem.SelfExe, "--tray") { UseShellExecute = true });
            for (var i = 0; i < 60 && !Mutex.TryOpenExisting(instance, out running); i++) Thread.Sleep(500);
            if (running == null) { error.WriteLine("Backup Labs did not start."); return 2; }
        }
        running.Dispose();
        Store.Leave(new[] { "run:" + job.Id });
        using (var show = EventWaitHandle.OpenExisting(instance + ".Show")) show.Set();
        output.WriteLine($"{job.Name}: started");
        while (true) // ponytail: reads the settings every 2 s; the app saves them when the run ends
        {
            Thread.Sleep(2000);
            if (Find(job.Id) is not Job now || now.LastAttempt == before) continue;
            output.WriteLine($"{now.Name}: {now.LastResult.Replace("→", "->")}"); // plain ASCII: a reader may use the console code page
            return now.LastResult.StartsWith("Failed") || now.LastResult.StartsWith("Cancelled") ? 2 : now.LastResult.Contains("skipped") ? 1 : 0;
        }
    }

    /// `BackupLabs.exe --verify <job>`: reads the job's newest backup through, here, without the window. Exit code: 0 whole,
    /// 2 damaged, missing, or no such job.
    public static int Verify(string name, TextWriter output, TextWriter error)
    {
        if (Find(name) is not Job job) { error.WriteLine($"No Backup Labs job is called \"{name}\"."); return 2; }
        Drives.Present(job); // a USB drive may be back under another letter
        if (Engine.Snapshots(job.Destination).LastOrDefault() is not string newest) { error.WriteLine($"{job.Name}: no backup in {job.Destination} yet."); return 2; }
        try
        {
            var r = Engine.Verify(newest, job.Format == "Encrypted" ? job.PlainPassword() : null, CancellationToken.None);
            output.WriteLine($"{job.Name}: {Path.GetFileName(newest)}, {r.Files:N0} files, {Engine.Size(r.Bytes)}: " + (r.Bad.Count == 0 ? "all readable and whole" : $"{r.Bad.Count} damaged"));
            foreach (var b in r.Bad.Take(50)) output.WriteLine("  " + b);
            Store.Log($"{job.Name}: verified {Path.GetFileName(newest)}: " + (r.Bad.Count == 0 ? "whole" : $"{r.Bad.Count} damaged"));
            return r.Bad.Count == 0 ? 0 : 2;
        }
        catch (Exception e) when (e is InvalidDataException or InvalidOperationException or IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            error.WriteLine($"{job.Name}: {Path.GetFileName(newest)} cannot be read: {e.Message}");
            return 2;
        }
    }

    internal static Job? Find(string name) => Store.Peek()?.Jobs.FirstOrDefault(j => j.Id == name)
        ?? Store.Peek()?.Jobs.FirstOrDefault(j => j.Name.Equals(name.Trim(), StringComparison.OrdinalIgnoreCase));
}
