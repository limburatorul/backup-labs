using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Backup;

// What a drive says about its own health, and the room on it. Read without administrator rights: a handle opened for no
// access is enough for NVMe's health log and for the SMART data Windows hands out with its failure prediction (SATA).
// Most USB enclosures and RAID controllers answer neither; their health is then unknown, never "healthy".

public enum Level { Unknown, Good, Watch, Bad }

/// Trouble counts what can't be read and Replaced what the drive put aside: a warning is said again only when they grow.
public sealed record Health(Level Level, string Said, IReadOnlyList<(string Name, string Value, Level Level)> Facts, long Trouble = 0, long Replaced = 0)
{
    public static readonly Health Unknown = new(Level.Unknown, "Health isn't available for this drive", []);

    /// SMART attributes as the drive keeps them: 30 entries of 12 bytes after a version number. `failing`: the drive's own verdict.
    public static Health Sata(ReadOnlySpan<byte> data, bool failing, bool ssd)
    {
        var raw = new Dictionary<int, long>();
        var life = 100;
        for (var i = 2; i + 12 <= data.Length && i < 2 + 30 * 12; i += 12)
        {
            int id = data[i], now = data[i + 3];
            if (id == 0) continue;
            raw[id] = BitConverter.ToUInt32(data[(i + 5)..]); // the upper two bytes hold other counts on some drives
            if (ssd && id is 169 or 177 or 202 or 231 or 232 or 233 && now is > 0 and <= 100) life = Math.Min(life, now); // each maker's own "life left"
        }
        if (raw.Count == 0) return failing ? Judge(true, 0, 0, null, []) : Unknown;
        long Of(int id) => raw.GetValueOrDefault(id);
        // 197 and 198 count the same sectors on most drives, so the larger of the two
        long unstable = Math.Max(Of(197), Of(198)), errors = Of(187), replaced = Of(5);
        var facts = new List<(string, string, Level)>
        {
            ("Unstable sectors", $"{unstable:N0}", unstable > 0 ? Level.Bad : Level.Good),
            ("Replaced sectors", $"{replaced:N0}", replaced > 0 ? Level.Watch : Level.Good),
            ("Read errors", $"{errors:N0}", errors > 0 ? Level.Bad : Level.Good),
        };
        int? heat = raw.TryGetValue(194, out var t) || raw.TryGetValue(190, out t) ? (int)(t & 0xFF) : null;
        return Judge(failing, unstable + errors, replaced, ssd ? life : null, facts, heat, Of(9),
            unstable > 0 ? Count(unstable, "unstable sector") : errors > 0 ? Count(errors, "read error") : null);
    }

    /// NVMe's health log (page 2).
    public static Health Nvme(ReadOnlySpan<byte> log)
    {
        var errors = (long)Math.Min(BitConverter.ToUInt64(log[160..]), long.MaxValue);
        // 1 spare below its threshold, 4 unreliable, 8 read-only, 16 its power-loss backup failed; 2 is only the temperature
        var failing = (log[0] & 0b11101) != 0;
        var facts = new List<(string, string, Level)>
        {
            ("Read errors", $"{errors:N0}", errors > 0 ? Level.Bad : Level.Good),
            ("Spare space left", $"{log[3]}%", (log[0] & 1) != 0 ? Level.Bad : Level.Good),
        };
        var heat = BitConverter.ToUInt16(log[1..]);
        return Judge(failing, errors, 0, Math.Max(0, 100 - log[5]), facts, heat == 0 ? null : heat - 273, (long)BitConverter.ToUInt64(log[128..]),
            errors > 0 ? Count(errors, "read error") : null);
    }

    static Health Judge(bool failing, long trouble, long replaced, int? life, List<(string, string, Level)> facts, int? heat = null, long hours = 0, string? what = null)
    {
        if (life is int l) facts.Add(("Life left", $"{l}%", l <= 10 ? Level.Watch : Level.Good));
        if (hours > 0) facts.Add(("Powered on", $"{hours:N0} hours", Level.Good));
        if (heat is int h) facts.Add(("Temperature", $"{h} °C", Level.Good));
        var level = failing || trouble > 0 ? Level.Bad : replaced > 0 || life <= 10 ? Level.Watch : Level.Good;
        var said = new List<string> { level switch { Level.Bad => "May be failing", Level.Watch => "Worth watching", _ => "Healthy" } };
        if (failing) said.Add("the drive reports that it is failing");
        if (what != null) said.Add(what);
        if (replaced > 0) said.Add(what == null ? Count(replaced, "replaced sector") : $"{replaced:N0} replaced");
        if (life is int left && (level != Level.Bad || left <= 10)) said.Add($"{left}% life left");
        if (level == Level.Good && life == null) said.Add("no bad sectors");
        if (level == Level.Good && heat is int c) said.Add($"{c} °C");
        return new(level, string.Join(" · ", said), facts, trouble, replaced);
    }

    static string Count(long n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";

    /// A few sectors replaced long ago are nothing to act on, more of them are: seen growing, the drive may be failing for a month after.
    public Health Since(DriveSeen seen, DateTime now)
    {
        if (Level == Level.Unknown) return this; // didn't answer this time: what is known of it stays
        if (seen.Checked != default && Replaced > seen.Replaced) seen.Grew = now;
        seen.Replaced = Replaced;
        seen.Checked = now;
        return Level == Level.Watch && Replaced > 0 && now - seen.Grew < TimeSpan.FromDays(30)
            ? this with { Level = Level.Bad, Said = Said.Replace("Worth watching", "May be failing") + ", and the number is growing" } : this;
    }

    /// Whether to say it now: when it starts and when it gets worse, not at each check.
    public bool News(DriveSeen seen)
    {
        if (Level == Level.Unknown) return false; // didn't answer this time: what was said stays said
        var news = Level > Level.Good && (Level > seen.Told || Level == Level.Bad && Trouble + Replaced > seen.ToldCount);
        (seen.Told, seen.ToldCount) = (Level, Trouble + Replaced);
        return news;
    }
}

/// What is remembered of a drive between checks, in the settings; known by its model and serial number.
public sealed class DriveSeen
{
    public string Id { get; set; } = "";
    public DateTime Checked { get; set; }
    public long Replaced { get; set; }
    public DateTime Grew { get; set; }
    public Level Told { get; set; }
    public long ToldCount { get; set; }
}

/// A place jobs read from or save to: a drive or a network share. Id: the physical disk's, "" when it isn't known.
public sealed record DriveState(string Root, string Name, string Kind, string Id, Health Health, long Free, long Size)
{
    public bool Here => Size > 0;

    /// "D:\" for a path on it, "\\server\share\" for one on the network; null for what isn't a full path.
    public static string? RootOf(string path) =>
        Path.IsPathFullyQualified(path) && Path.GetPathRoot(path) is { Length: > 0 } root ? root.TrimEnd('\\') + "\\" : null;

    public static DriveState Read(string root)
    {
        var name = root.TrimEnd('\\');
        var here = GetDiskFreeSpaceEx(root, out var free, out var size, out _);
        if (root.StartsWith(@"\\"))
            return new(root, name, "network folder", "", Health.Unknown with { Said = here ? "Health isn't available for network folders" : "Not connected" }, free, size);
        if (!here) return new(root, name, "", "", Health.Unknown with { Said = "Not connected" }, 0, 0);
        try { if (new DriveInfo(root).VolumeLabel is { Length: > 0 } label) name += " " + label; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // gone since, or locked: its letter is enough
        var disk = Clone.DiskOf(root);
        if (disk < 0) return new(root, name, "volume on several disks", "", Health.Unknown, free, size);
        using var h = CreateFile(@"\\.\PhysicalDrive" + disk, 0, 3, 0, 3, 0, 0);
        if (h.IsInvalid) return new(root, name, "drive", "", Health.Unknown, free, size);

        var about = new byte[1024]; // STORAGE_DEVICE_DESCRIPTOR
        string Text(int at) => BitConverter.ToInt32(about, at) is > 0 and < 1024 and var from ? Encoding.ASCII.GetString(about, from, Math.Max(0, Array.IndexOf(about, (byte)0, from) - from)).Trim() : "";
        var known = Query(h, new byte[12], about);
        var bus = known ? about[28] : 0;
        var id = known && Text(24) is { Length: > 0 } serial ? $"{Text(16)} {serial}" : "";
        var seek = new byte[12];
        var ssd = Query(h, [7, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0], seek) && seek[8] == 0;
        var kind = bus switch { 7 => "USB drive", 17 => "NVMe SSD", 12 or 13 => "memory card", _ => ssd ? "SSD" : "hard disk" };
        return new(root, name, kind, id, Ask(h, ssd), free, size);
    }

    static Health Ask(SafeFileHandle h, bool ssd)
    {
        var log = new byte[8 + 40 + 512]; // STORAGE_PROPERTY_QUERY up to its parameters, STORAGE_PROTOCOL_SPECIFIC_DATA, the log
        foreach (var (at, value) in new[] { (0, 50), (8, 3), (12, 2), (16, 2), (20, -1), (24, 40), (28, 512) }) BitConverter.TryWriteBytes(log.AsSpan(at), value);
        if (DeviceIoControl(h, 0x2D1400, log, log.Length, log, log.Length, out _, 0) && log.AsSpan(48).IndexOfAnyExcept((byte)0) >= 0) return Health.Nvme(log.AsSpan(48));
        var smart = new byte[4 + 512]; // IOCTL_STORAGE_PREDICT_FAILURE: the verdict, then the SMART data
        return DeviceIoControl(h, 0x2D1100, null, 0, smart, smart.Length, out _, 0)
            ? Health.Sata(smart.AsSpan(4), BitConverter.ToInt32(smart) != 0, ssd) : Health.Unknown;
    }

    static bool Query(SafeFileHandle h, byte[] what, byte[] answer) => DeviceIoControl(h, 0x2D1400, what, what.Length, answer, answer.Length, out _, 0);

    /// What the next backup of a job may take on the drive, going by its last good ones; null before there is one to go by.
    /// The largest of the last five. In a job of folders the first run copied everything, which the next ones don't.
    public static long? Next(Job j)
    {
        var good = j.History.Where(r => r.Problem != "Cancelled" && !r.Problem.StartsWith("Failed")).Select(r => r.Written).ToList();
        if (j.Format == "Folders" && good.Count > 1 && good.Count < 6) good.RemoveAt(0);
        return good.Count == 0 ? null : good.TakeLast(5).Max();
    }

    /// Why there is too little room for a job's backups, null while there is enough.
    public string? Short(long? next) =>
        !Here ? null : next > Free ? "The next backup may not fit" : Free < Math.Min(Size / 20, 20L << 30) ? "Running out of space" : null;

    [DllImport("kernel32.dll", EntryPoint = "GetDiskFreeSpaceExW", CharSet = CharSet.Unicode)]
    static extern bool GetDiskFreeSpaceEx(string folder, out long free, out long size, out long allFree);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, nint security, uint creation, uint flags, nint template);
    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[]? input, int inputSize, byte[] output, int outputSize, out int returned, nint overlapped);
}
