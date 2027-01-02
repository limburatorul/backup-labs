using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Backup;

/// One run of a job, as its history keeps it. Read is what the backed up files hold, Written what the backup added to
/// the drive: the archive, or in a job of folders the new and changed files (the unchanged ones are links). Problem is
/// "" for a good run, else "3 skipped", "Cancelled" or "Failed: why"; a run that didn't finish has no files and sizes.
public sealed record RunEntry(DateTime Started, int Seconds, int Files, long Read, long Written, string Problem);

public sealed class Job
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string Name { get; set; } = "My backup";
    public List<string> Sources { get; set; } = new();
    public string Destination { get; set; } = "";
    public string DestVolume { get; set; } = "";      // volume id, to find a USB drive again after its letter changes
    public string Format { get; set; } = "Folders";   // Folders | Zip | Encrypted
    public CompressionLevel Compression { get; set; } = CompressionLevel.Optimal;
    public int? DumpLevel { get; set; }               // zstd's level for database dumps in an archive, 0 none; null: as Compression says (see Dumps)
    public string Password { get; set; } = "";        // DPAPI-protected, this user on this PC
    public List<string> Exclude { get; set; } = new();
    public int IntervalHours { get; set; } = 24;      // 0 = manual only
    public int At { get; set; } = 12 * 60;            // Daily and Weekly: minutes after midnight
    public DayOfWeek Day { get; set; } = DayOfWeek.Monday; // Weekly
    public DateTime Since { get; set; } = DateTime.Now; // set up or rescheduled: the schedule counts from here (see Schedule)
    public bool RealTime { get; set; }
    public bool OnDriveConnected { get; set; }
    public bool OpenFiles { get; set; }
    public bool SmartKeep { get; set; } = true;
    public int Keep { get; set; } = 30;
    public DateTime? LastRun { get; set; }
    public DateTime? LastAttempt { get; set; }        // the end of the last run, failed ones too; LastRun (the schedule's) moves only on success
    public string LastResult { get; set; } = "";
    public string LastBackup { get; set; } = "";      // the file or folder name of the last good one: tells the drive when its volume id changed
    public List<RunEntry> History { get; set; } = new(); // oldest first, the last HistoryKept runs
    public bool ToldShort { get; set; }               // already said that its backup drive is short of room
    public const int HistoryKept = 300;               // a daily job's ten months; the settings file holds them, so not more

    public void Ran(RunEntry run)
    {
        // a job that keeps failing is tried again every half hour: the same failure takes the last one's place, or it would push the good runs out
        if (run.Problem.StartsWith("Failed") && History.Count > 0 && History[^1].Problem == run.Problem) History[^1] = run;
        else History.Add(run);
        if (History.Count > HistoryKept) History.RemoveRange(0, History.Count - HistoryKept);
    }

    // runtime only
    [JsonIgnore] public DateTime RetryAfter;
    [JsonIgnore] public bool Requested;               // run as soon as nothing else runs
    [JsonIgnore] public bool ToldMissing;             // already said that this backup waits for its drive
    [JsonIgnore] public DateTime ChangedAt;           // last change the real-time watcher saw
    [JsonIgnore] public DateTime StartedAt;
    [JsonIgnore] public string Status { get; set; } = "";
    [JsonIgnore] public string Mark { get; set; } = ""; // Watch or Bad: one of its drives has a problem
    // what a screen reader says for the job in the list
    public override string ToString() => $"{Name}, {Status}" + (Mark == "Bad" ? ", a drive may be failing" : Mark == "Watch" ? ", a drive needs a look" : "");

    public string? PlainPassword() => Password == "" ? null : Crypto.Unprotect(Password);

    public SharedJob Shared() => new(Id, Name, Sources, Destination, Format.ToLowerInvariant(),
        (LastAttempt ?? LastRun)?.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ"),
        LastRun == null && LastResult == "" ? null : LastResult.StartsWith("Failed") ? "failed" : LastResult.StartsWith("Cancelled") ? "cancelled" : "ok");

    /// How hard a database's dump is compressed in an archive. A job that never chose gets what its Compression meant
    /// before there was a choice: Smallest is 12, which takes the time the old Smallest took.
    [JsonIgnore] public int Dumps => DumpLevel ?? Compression switch { CompressionLevel.NoCompression => 0, CompressionLevel.Fastest => 3, CompressionLevel.SmallestSize => 12, _ => 9 };

    public RunOptions Options() => new(Sources, Destination)
    {
        Zip = Format == "Folders" ? null : Compression,
        Dumps = Dumps,
        Password = Format == "Encrypted" ? PlainPassword() ?? throw new InvalidOperationException("Set a password for this encrypted job.") : null,
        Exclude = Exclude,
        SmartKeep = SmartKeep,
        Keep = Keep,
        OpenFiles = OpenFiles,
    };
}

public sealed class AppSettings
{
    public List<Job> Jobs { get; set; } = new();
    public string LastSeenVersion { get; set; } = ""; // for "What's new" after an update
    public string RanVersion { get; set; } = "";      // the version of the last start

    /// Whether this is the first start after an update; records the version. Settings from before RanVersion go by
    /// the What's new last seen.
    public bool JustUpdated(string current)
    {
        var before = RanVersion != "" ? RanVersion : LastSeenVersion;
        RanVersion = current;
        return before != "" && before != current;
    }
    public bool TimedSchedules { get; set; }          // false in a file from 1.4.0 or older: see Store.Parse
    public bool ShelfArtKept { get; set; }            // false in a file from 1.6.2 or older: see Store.Load
    public List<HomeLink> Homes { get; set; } = new(); // the Net Labs Home servers jobs back up (NetLabs.cs)
    public List<HomeLink> Homeports { get; set; } = new(); // the Homeport servers whose apps jobs back up (Homeport.cs)
    public List<DbLink> Databases { get; set; } = new(); // the database servers jobs back up (Databases.cs)
    public List<DriveSeen> Drives { get; set; } = new(); // what the last check found on each drive (Health.cs)
    public double[]? Window { get; set; }             // the window's left, top, width, height when last closed (not maximized)
    public bool Maximized { get; set; }
    public double[]? UpdateWindow { get; set; }       // the left and top the update window was last moved to
    public bool AutoUpdate { get; set; } = true;     // look for updates by itself; off, only "Check for updates" does
    public string Theme { get; set; } = "";           // "Light" | "Dark", "" as Windows
    public string DateFormat { get; set; } = "";      // one of Times.Days, "" as Windows shows dates
    public string TimeFormat { get; set; } = "";      // "12" | "24", "" as Windows shows times
    public string JobOrder { get; set; } = "Newest";  // the job list: Newest | Next | Name | Added (see JobOrder)
}

static class Store
{
    // with the other studio apps' data since 1.6.0; moved from %APPDATA%\BackupLabs on the first start (see DataFolder)
    // Not moved by the Store copy: the website installer moves that data, and a move from inside the package would be virtualized.
    public static readonly string DataDir = Ecosystem.Packaged ? Path.Combine(Ecosystem.Root, "Backup Labs")
        : Ecosystem.DataFolder(Path.Combine(Ecosystem.AppData, "BackupLabs"), Path.Combine(Ecosystem.Root, "Backup Labs"));
    public static readonly string SettingsPath = Path.Combine(DataDir, "settings.json");
    public static readonly string LogPath = Path.Combine(DataDir, "backup.log");
    static readonly object LogLock = new();

    public static AppSettings Load()
    {
        Directory.CreateDirectory(DataDir);
        AppSettings? s = null;
        if (File.Exists(SettingsPath))
            try { s = Parse(File.ReadAllText(SettingsPath), DateTime.Now); }
            catch (JsonException e) { Log("Settings unreadable, starting fresh: " + e.Message); }
        s ??= new AppSettings { TimedSchedules = true };
        if (s.Jobs.Count == 0) s.Jobs.Add(new Job());
        if (s.Jobs.FirstOrDefault(j => j.Id == Ecosystem.AppsJobId) is { } apps && Ecosystem.MoveAppsJob(apps.Sources, apps.Exclude))
        {
            Log($"{apps.Name}: now backs up {string.Join("; ", apps.Sources)}, where every studio app keeps its data");
            Save(s);
        }
        if (!s.ShelfArtKept)
        {
            if (s.Jobs.FirstOrDefault(j => j.Id == Ecosystem.AppsJobId) is { } job && Ecosystem.KeepShelfArt(job.Exclude, Ecosystem.Root))
                Log($"{job.Name}: Shelf's covers, screenshots, trailers and thumbs are backed up from now on");
            s.ShelfArtKept = true;
            Save(s);
        }
        return s;
    }

    /// The settings file, brought up to date. 1.4.0 ran Daily and Weekly jobs 24 h or 7 days after their last run;
    /// 1.5.0 runs them at a time of day (and a day). A job that already ran gets the time and day of its last run, and
    /// counts from that run, so it comes due exactly when 1.4.0 would have run it, catch-up included. A job that never
    /// ran counts from now (Since's default): it waits for its first time instead of starting at once.
    public static AppSettings? Parse(string json, DateTime now)
    {
        var s = JsonSerializer.Deserialize<AppSettings>(json);
        if (s == null) return null;
        foreach (var j in s.Jobs)
        {
            if (!s.TimedSchedules && j.LastRun is DateTime last)
            {
                j.At = last.Hour * 60 + last.Minute;
                j.Day = last.DayOfWeek;
                j.Since = default;
            }
            if (j.At is < 0 or >= 24 * 60) j.At = 12 * 60; // a hand-edited file
            if (!Enum.IsDefined(j.Day)) j.Day = DayOfWeek.Monday;
            if (j.Since > now) j.Since = now;              // the clock was set back: don't wait for a date that far
        }
        s.TimedSchedules = true;
        return s;
    }

    /// The settings as saved, read without changing anything (another process may be the app): null while it is being written.
    public static AppSettings? Peek()
    {
        try { return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(SettingsPath)); }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    public static void Save(AppSettings s)
    {
        var tmp = SettingsPath + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(s, new JsonSerializerOptions { WriteIndented = true }));
        File.Move(tmp, SettingsPath, true);
    }

    // What a second launch was started with, one path a line, left where the running instance looks
    // when it is told to come forward. The elevated run talks to the window through files here too.
    static readonly string IncomingPath = Path.Combine(DataDir, "incoming.txt");

    public static void Leave(string[] paths)
    {
        if (paths.Length == 0) return;
        Directory.CreateDirectory(DataDir);
        File.AppendAllLines(IncomingPath, paths);
    }

    public static string[] Take()
    {
        try
        {
            var paths = File.ReadAllLines(IncomingPath);
            File.Delete(IncomingPath);
            return paths;
        }
        catch (IOException) { return Array.Empty<string>(); } // nothing was left, the usual case
    }

    public static void Log(string message)
    {
        lock (LogLock)
        {
            // each copied file is listed since 1.10.2, so an hourly job grows it fast: past 16 MB the older half goes
            if (new FileInfo(LogPath) is { Exists: true, Length: > 16 << 20 })
            {
                var lines = File.ReadAllLines(LogPath);
                File.WriteAllLines(LogPath, lines[(lines.Length / 2)..]);
            }
            File.AppendAllText(LogPath, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {message}{Environment.NewLine}");
        }
    }
}

/// When a job runs by itself. Daily and Weekly run at their time (and day); Hourly and Every 6 h run that long after
/// the last run. Every schedule counts from the later of the last run and `since`, the moment the job was set up or
/// its schedule changed: a job just made, or given its folders and destination, waits for its first time. (1.4.0
/// counted a never-run job as due, so it started on the next 20-second check, the moment it could.) A time missed
/// while the PC was off or asleep is in the past at the next check, so the job runs then, once: its new last run
/// moves the next time past now.
public static class Schedule
{
    public static DateTime? Next(int intervalHours, int at, DayOfWeek day, DateTime? lastRun, DateTime since)
    {
        if (intervalHours <= 0) return null;
        var from = lastRun > since ? lastRun.Value : since;
        if (intervalHours is not (24 or 168)) return from.AddHours(intervalHours);
        // wall-clock arithmetic on purpose: 02:30 stays 02:30 across a DST change; on the spring day it doesn't exist and
        // the job runs at 03:00, when the clock has passed it; on the autumn day the run after the first 02:30 moves the
        // next time to the following day, so it doesn't run twice
        var slot = from.Date.AddMinutes(at);
        if (intervalHours == 168) slot = slot.AddDays(((int)day - (int)from.DayOfWeek + 7) % 7);
        return slot > from ? slot : slot.AddDays(intervalHours / 24);
    }
}

/// The order of the job list. Only what is shown: jobs due together still run in the order they were added.
public static class JobOrder
{
    public static Comparer<Job> By(string order, List<Job> jobs)
    {
        var names = StringComparer.Create(CultureInfo.CurrentCulture, CompareOptions.IgnoreCase | CompareOptions.NumericOrdering); // Backup 2 before Backup 10
        // never backed up, or without a time to run at: last
        DateTime Next(Job j) => Schedule.Next(j.IntervalHours, j.At, j.Day, j.LastRun, j.Since) is not DateTime d ? DateTime.MaxValue : d < j.RetryAfter ? j.RetryAfter : d;
        return Comparer<Job>.Create((a, b) => order switch
        {
            "Newest" => Nullable.Compare(b.LastRun, a.LastRun),
            "Next" => Next(a).CompareTo(Next(b)),
            "Name" => names.Compare(a.Name, b.Name),
            _ => 0
        } is var c and not 0 ? c : jobs.IndexOf(a).CompareTo(jobs.IndexOf(b)));
    }
}

/// Dates and times the way Windows is set to show them (Settings, Time & language, Region): 12/26/2026, 2:30 PM or 26.12.2026, 14:30.
/// Or the way chosen in Backup Labs, for those who want another one only here.
public static class Times
{
    public static readonly string[] Days = ["MM/dd/yyyy", "dd/MM/yyyy", "dd.MM.yyyy", "yyyy-MM-dd", "d MMM yyyy"];
    static DateTimeFormatInfo? own;
    public static DateTimeFormatInfo Format => own ?? DateTimeFormatInfo.CurrentInfo;

    public static void Use(string day, string clock) => own = Made(day, clock);

    /// Windows' format with the chosen parts put in; null when nothing (or nothing known, in a hand-edited file) is chosen.
    public static DateTimeFormatInfo? Made(string day, string clock)
    {
        if (!Days.Contains(day) && clock is not ("12" or "24")) return null;
        var f = (DateTimeFormatInfo)DateTimeFormatInfo.CurrentInfo.Clone();
        if (Days.Contains(day)) (f.DateSeparator, f.ShortDatePattern) = ("/", day);
        if (clock is "12" or "24") (f.TimeSeparator, f.ShortTimePattern, f.LongTimePattern) = clock == "12" ? (":", "h:mm tt", "h:mm:ss tt") : (":", "HH:mm", "HH:mm:ss");
        if (clock == "12" && (f.AMDesignator == "" || f.PMDesignator == "")) (f.AMDesignator, f.PMDesignator) = ("AM", "PM"); // not every language has them
        return f;
    }

    public static string Day(DateTime t) => t.ToString("d", Format);
    public static string Show(DateTime t, string time = "t") => Day(t) + ", " + t.ToString(time, Format);

    /// How long something took: 42 s, 3 min 12 s, 2 h 5 min.
    public static string Span(int seconds) => seconds < 60 ? $"{seconds} s" : seconds < 3600 ? $"{seconds / 60} min {seconds % 60} s" : $"{seconds / 3600} h {seconds % 3600 / 60} min";

    /// Whether times are shown on a 12-hour clock: AM and PM are then buttons beside the time.
    public static bool TwelveHour => Format is { AMDesignator: not "", PMDesignator: not "" } f && f.ShortTimePattern.Contains('t');

    /// Minutes after midnight, as text and back; on a 12-hour clock without AM or PM, which `pm` gives back. What is typed
    /// may be in either form, whatever Windows uses: 9:30 PM, 9pm, 21:30, 21. An AM or PM that is typed wins over `pm`.
    public static string Clock(int minutes) => DateTime.Today.AddMinutes(minutes).ToString(TwelveHour ? "h:mm" : "t", Format);

    public static int? Minutes(string typed, bool? pm = null)
    {
        foreach (var format in new[] { Format, DateTimeFormatInfo.InvariantInfo })
            if (DateTime.TryParseExact(typed, ["t", "H:mm", "%H", "h:mm tt", "h:mmtt", "h tt", "htt"], format, DateTimeStyles.AllowWhiteSpaces, out var t))
                return (pm is bool half && t.Hour is >= 1 and <= 12 && !typed.Any(char.IsLetter) ? t.Hour % 12 + (half ? 12 : 0) : t.Hour) * 60 + t.Minute;
        return null;
    }
}

/// The tray icon's tooltip while nothing runs: the backups that need a look, or else how the last one went and when the
/// next one is. The important part comes first, as Windows shows 127 characters of it.
public static class TrayTip
{
    public static string Text(IReadOnlyList<Job> all, DateTime now, Func<Job, string?> problem, Func<Job, bool> missing, Func<Job, bool> unpluggable)
    {
        // a job still being set up is no news, unless there is no other
        var jobs = all.Where(j => problem(j) == null || j.LastRun != null).ToList();
        if (jobs.Count == 0) return "No backup set up yet";

        string Named(Job j, string text) => all.Count > 1 ? $"{j.Name}: {text}" : char.ToUpper(text[0]) + text[1..];
        DateTime? Due(Job j) => problem(j) != null || Schedule.Next(j.IntervalHours, j.At, j.Day, j.LastRun, j.Since) is not DateTime d ? null
            : d < j.RetryAfter ? j.RetryAfter : d;
        // a job set to run when its drive is plugged in expects the drive to be away
        bool Away(Job j) => Due(j) <= now && missing(j);

        (string What, string Detail)? Trouble(Job j) =>
            problem(j) is string p ? ("can't run", p)
            : !j.OnDriveConnected && Away(j) ? ("waiting for its drive", $"{Path.GetPathRoot(j.Destination)} isn't connected. The backup runs when it's back.")
            : j.LastResult.StartsWith("Failed") ? ("last backup failed", (Due(j) is DateTime d && d > now ? $"Next try {Times.Show(d)}\n" : "") + j.LastResult["Failed: ".Length..])
            : j.LastResult.Contains("skipped") ? ("last backup done, " + j.LastResult[(j.LastResult.LastIndexOf(", ") + 2)..], $"{Times.Show(j.LastRun ?? now)}\n{Next()}")
            : null;

        string Next()
        {
            if (jobs.Where(j => Due(j) != null && !Away(j)).MinBy(Due) is { } j)
                return "Next " + (all.Count > 1 ? j.Name + ", " : "") + (Due(j) <= now ? "within a minute" : Times.Show(Due(j)!.Value)) + (j.RealTime ? ", or on changes" : "");
            return jobs.Any(j => j.RealTime) ? "Next on changes" : jobs.Any(j => j.OnDriveConnected) ? "Next when the drive is plugged in" : "Next only when you start it";
        }

        var look = jobs.Where(j => Trouble(j) != null).ToList();
        if (look.Count > 1) return $"{look.Count} backups need a look\n" + string.Join("\n", look.Select(j => Named(j, Trouble(j)!.Value.What)));
        if (look.Count == 1) return Named(look[0], Trouble(look[0])!.Value.What) + "\n" + Trouble(look[0])!.Value.Detail;

        var ran = jobs.Where(j => j.LastRun != null || j.LastResult != "").ToList();
        if (ran.Count == 0) return "No backup made yet\n" + Next();
        var last = ran.MaxBy(j => j.LastAttempt ?? j.LastRun ?? default)!;
        if (last.LastResult.StartsWith("Cancelled"))
            return Named(last, "last backup cancelled") + (last.LastRun is DateTime good ? $"\nLast good one {Times.Show(good)}" : "") + "\n" + Next();
        return (jobs.Count > 1 && jobs.All(j => j.LastRun != null && !j.LastResult.StartsWith("Cancelled")) ? "All backups successful" : "Last backup successful")
            + $"\n{(all.Count > 1 ? last.Name + ", " : "")}{Times.Show(last.LastRun!.Value)}\n{Next()}" + (unpluggable(last) ? "\nSafe to unplug the drive" : "");
    }
}

// A USB disk can come back under another letter; its volume id stays.
// The id can change too: after formatting, or, for a stick without a serial number of its own, in another USB port.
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
        if (j.LastBackup == "" || !Path.Exists(Path.Combine(j.Destination, j.LastBackup))) return false;
        j.DestVolume = Volume(j.Destination); // another id, but the job's last backup is on it
        return true;
    }

    /// "Back up now" with an unknown drive under the destination's letter: the user says it is the one.
    public static void Accept(Job j)
    {
        if (!Present(j) && Volume(j.Destination) is { Length: > 0 } here) j.DestVolume = here;
    }

    /// Whether a backup has to wait for its drive. A job set to run when the drive is plugged in waits for that very drive;
    /// any other only while no drive has the destination's letter, so a stick that was replaced or formatted still works.
    /// A network folder is never waited for: asking an offline one takes seconds, and this is asked every 20 on the UI thread.
    public static bool Missing(Job j) => j.OnDriveConnected ? !Present(j)
        : Path.GetPathRoot(j.Destination) is { Length: > 0 } root && !root.StartsWith(@"\\")
          && new DriveInfo(root).DriveType == DriveType.NoRootDirectory && !Present(j);

    // ---- safe removal of a USB drive, what the icon in Windows' tray does ----

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint device, string id, int flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_Parent(out uint parent, uint device, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_IDW(uint device, StringBuilder id, int size, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Request_Device_EjectW(uint device, out int veto, StringBuilder name, int size, int flags);

    /// The nearest device above the path's disk that sits on `bus`, 0 if there is none. By the devices and not by the drive's
    /// type: Windows calls a USB hard disk fixed. A part of a composite device (&MI_) is passed by: the whole is what unplugs.
    internal static uint DeviceOn(string bus, string path)
    {
        if (!Path.IsPathFullyQualified(path) || Clone.DiskOf(path) is var disk && disk < 0) return 0;
        try
        {
            if (Clone.DeviceId(disk) is not string drive || CM_Locate_DevNodeW(out var device, drive, 0) != 0) return 0;
            var id = new StringBuilder(256);
            while (CM_Get_Parent(out device, device, 0) == 0 && CM_Get_Device_IDW(device, id, id.Capacity, 0) == 0)
                if (id.ToString() is var name && name.StartsWith(bus + "\\", StringComparison.OrdinalIgnoreCase) && !name.Contains("&MI_")) return device;
        }
        catch (COMException e) { Store.Log($"Could not tell how the drive of {path} is connected: {e.Message}"); }
        return 0;
    }

    public static bool Usb(string path) => DeviceOn("USB", path) != 0;

    /// Writes out what is left, lets go of the drive's volumes and the device. False: something has it open.
    public static bool Eject(string path)
    {
        var device = DeviceOn("USB", path);
        if (device == 0) return false;
        for (var left = 3; ; Thread.Sleep(700)) // Windows itself may look at the drive for a moment
        {
            var name = new StringBuilder(260);
            var result = CM_Request_Device_EjectW(device, out var veto, name, name.Capacity, 0);
            if (result == 0 && veto == 0) return true;
            if (--left > 0) continue;
            Store.Log($"Could not eject the drive of {path}: result {result}, veto {veto} {name}");
            return false;
        }
    }
}
