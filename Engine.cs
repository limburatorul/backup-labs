using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.IO.Enumeration;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using ZstdSharp;

namespace Backup;

public sealed record RunOptions(IReadOnlyList<string> Sources, string Destination)
{
    public CompressionLevel? Zip { get; init; }                      // null: incremental folders
    public int Dumps { get; init; }                                  // with Zip: zstd's level for database dumps, 0 leaves them as they are
    public string? Password { get; init; }                           // with Zip: an encrypted archive
    public IReadOnlyList<string> Exclude { get; init; } = Array.Empty<string>();
    public bool SmartKeep { get; init; }                             // else: the last Keep backups
    public int Keep { get; init; } = 30;
    public bool OpenFiles { get; init; }                             // read from a VSS shadow copy (needs admin)
    public IReadOnlyList<DbLink> Databases { get; init; } = Array.Empty<DbLink>(); // with Zip: their dumps go straight into the archive
}

/// BytesLinked: what the unchanged files of a backup in folders hold; they are links to the previous backup and take no room.
public sealed record RunResult(string Snapshot, int Copied, int Linked, int Failed, long BytesCopied, long BytesLinked = 0, int Folders = 0);

public sealed record FileVersion(string Snapshot, string Rel, DateTime Modified, long Size)
{
    public string Name => Path.GetFileName(Rel);
    public string OriginalPath => Engine.Original(Rel);
}

// Every backup is a complete folder tree named by its date. Files unchanged since the previous
// backup (same size + modified time) are NTFS hard links to it, so they cost no space, and any
// backup can be deleted without breaking the others. Archive mode writes one full archive per run
// instead: <stamp>.bkl, a plain zip or an encrypted one (told apart by the first bytes, see Encrypted).
// Before 1.3.0 plain archives were <stamp>.zip; those are still listed, restored and pruned.
public static class Engine
{
    const string Stamp = "yyyy-MM-dd_HHmmss";
    const string Partial = ".partial";

    sealed class Stats
    {
        public int Copied, Linked, Failed, Folders; // Folders: the empty ones a restore made again
        public long Bytes, Unchanged, Done, Total;
        public bool LinkWarned;
        public bool ListCopies;                   // log each file copied: the new and changed ones, after a first backup
        public IReadOnlyList<string> Exclude = Array.Empty<string>();
        public readonly Stopwatch Clock = Stopwatch.StartNew();
    }

    public static string? Problem(IReadOnlyList<string> sources, string dest)
    {
        if (sources.Count == 0) return "Add at least one folder or file to back up.";
        if (string.IsNullOrWhiteSpace(dest)) return "Choose where the backups go.";
        if (!Path.IsPathFullyQualified(dest)) return "The destination must be a full path, like E:\\Backups.";
        foreach (var src in sources)
            if (Inside(src, dest) || Inside(dest, src)) return $"The destination overlaps {src}.";
        return null;
    }

    public static RunResult Run(RunOptions o, Action<string> log, Action<double, string>? progress, CancellationToken ct)
    {
        if (Problem(o.Sources, o.Destination) is string p) throw new InvalidOperationException(p);
        var dest = Path.GetFullPath(o.Destination);
        var sources = o.Sources.Select(Path.GetFullPath).ToList();
        var present = sources.Where(Path.Exists).ToList(); // a source is a folder, or a single file
        if (present.Count == 0) throw new InvalidOperationException("None of the folders or files exist right now (drive disconnected?).");

        Directory.CreateDirectory(dest);
        foreach (var left in Directory.GetFileSystemEntries(dest, "*" + Partial)) // by an interrupted run
            Remove(left, "Clearing what an interrupted run left", log, progress, ct);
        ct.ThrowIfCancellationRequested();

        var previous = Snapshots(dest);
        previous.Reverse();
        var ext = o.Zip == null ? "" : ".bkl";
        var final = Path.Combine(dest, DateTime.Now.ToString(Stamp, CultureInfo.InvariantCulture)) + ext;
        if (Path.Exists(final)) throw new InvalidOperationException("A backup was made less than a second ago.");
        var work = final + Partial;
        var st = new Stats { Exclude = o.Exclude, ListCopies = o.Zip == null && previous.Count > 0 };

        var shadows = new List<Shadow>();
        try
        {
            // where each source is read from: itself, or the same path inside a shadow copy of its volume
            var read = present.ToDictionary(s => s, s => s, StringComparer.OrdinalIgnoreCase);
            if (o.OpenFiles)
                foreach (var volume in present.Where(s => !s.StartsWith(@"\\")).GroupBy(s => Path.GetPathRoot(s)!, StringComparer.OrdinalIgnoreCase))
                {
                    var shadow = Shadow.Create(volume.Key);
                    shadows.Add(shadow);
                    log($"Shadow copy of {volume.Key} created");
                    foreach (var s in volume) read[s] = shadow.Device + @"\" + s[volume.Key.Length..];
                }

            progress?.Invoke(0, "Counting files…");
            st.Total = present.Sum(s => File.Exists(read[s]) ? new FileInfo(read[s]).Length + PerFile : Scan(new DirectoryInfo(read[s]), s, st, ct));

            Stream? output = o.Zip == null ? null : new SteadyFile(work);
            if (output != null && o.Password != null) output = new EncryptStream(output, o.Password);
            using (var archive = output == null ? null : new ZipArchive(output, ZipArchiveMode.Create))
            {
                foreach (var src in sources)
                {
                    if (!present.Contains(src)) { st.Failed++; log($"Missing, skipped: {src}"); continue; }
                    var rel = RelPath(src);
                    if (File.Exists(read[src]))
                    {
                        // A file added by name is wanted whatever the exclusions say; they are for what a folder holds.
                        if (archive == null) Directory.CreateDirectory(Path.GetDirectoryName(Path.Combine(work, rel))!);
                        CopyFile(new FileInfo(read[src]), src, archive != null ? rel.Replace('\\', '/') : Path.Combine(work, rel),
                            archive != null ? null : previous.Select(s => Path.Combine(s, rel)).FirstOrDefault(File.Exists),
                            archive, o.Zip ?? default, st, log, progress);
                    }
                    else if (archive != null)
                    {
                        if (Databases.Link(o.Databases, src) is { } link && Databases.Streamed(link, true))
                        {
                            // of the folder only its note: a dump lying there is a job of folders' own, and an older one
                            Dump(link, rel.Replace('\\', '/'), archive, o.Dumps, st, progress, ct);
                            CopyFile(new FileInfo(Path.Combine(read[src], Databases.Marker)), Path.Combine(src, Databases.Marker),
                                rel.Replace('\\', '/') + "/" + Databases.Marker, null, archive, o.Zip!.Value, st, log, progress);
                        }
                        else Copy(new DirectoryInfo(read[src]), src, rel.Replace('\\', '/'), null, archive, o.Zip!.Value, st, log, progress, ct);
                    }
                    else
                    {
                        var baseDir = previous.Select(s => Path.Combine(s, rel)).FirstOrDefault(Directory.Exists);
                        Copy(new DirectoryInfo(read[src]), src, Path.Combine(work, rel), baseDir, null, default, st, log, progress, ct);
                    }
                }
                progress?.Invoke(1, "Finishing the backup…"); // the end of an archive, the shadow copies, a NAS that delays the rename
            }
        }
        finally
        {
            foreach (var s in shadows) s.Dispose();
        }
        if (o.Zip != null) FlushToDisk(work);
        Rename(work, final, folder: o.Zip == null);

        // A missing folder (unplugged drive) makes an incomplete backup; pruning after it could
        // eventually delete every good copy of that folder.
        if (present.Count == sources.Count) Prune(dest, o, log, progress, ct);
        else log("Old backups kept because a folder was missing.");
        return new RunResult(final, st.Copied, st.Linked, st.Failed, st.Bytes, st.Unchanged);
    }

    // dst is a folder path, or the entry prefix inside `zip` when archiving. `orig` is src's real path
    // (src may be inside a shadow copy): exclusions, messages and the log speak in real paths.
    static void Copy(DirectoryInfo src, string orig, string dst, string? baseDir, ZipArchive? zip, CompressionLevel level, Stats st,
        Action<string> log, Action<double, string>? progress, CancellationToken ct)
    {
        if (zip == null) Directory.CreateDirectory(dst);
        FileSystemInfo[] entries;
        try { entries = src.GetFileSystemInfos(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            st.Failed++; log($"Cannot read {orig}: {e.Message}"); return;
        }
        // keep empty folders, and those left empty by what is not backed up
        if (zip != null && entries.All(e => Excluded(st.Exclude, e.Name, Path.Combine(orig, e.Name)) || e is DirectoryInfo { LinkTarget: not null })) zip.CreateEntry(dst + "/");

        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            var real = Path.Combine(orig, e.Name);
            if (Excluded(st.Exclude, e.Name, real)) continue;
            var to = zip == null ? Path.Combine(dst, e.Name) : dst + "/" + e.Name;
            var from = baseDir == null ? null : Path.Combine(baseDir, e.Name);
            if (e is DirectoryInfo d)
            {
                if (d.LinkTarget != null) continue; // junctions/symlinks: loops or duplicates (OneDrive placeholders are not links)
                Copy(d, real, to, from, zip, level, st, log, progress, ct);
                continue;
            }
            CopyFile((FileInfo)e, real, to, from, zip, level, st, log, progress);
        }
    }

    // `to` is a file path, or the entry name inside `zip`; `from` is the same file in the previous backup, if any.
    static void CopyFile(FileInfo f, string real, string to, string? from, ZipArchive? zip, CompressionLevel level, Stats st,
        Action<string> log, Action<double, string>? progress)
    {
        try
        {
            if (zip != null) { zip.CreateEntryFromFile(f.FullName, to, level); st.Copied++; st.Bytes += f.Length; }
            else if (from != null && Same(f, from) && Link(to, from, st, log)) { st.Linked++; st.Unchanged += f.Length; }
            else
            {
                f.CopyTo(to); FlushToDisk(to); st.Copied++; st.Bytes += f.Length;
                if (st.ListCopies) log($"Copied {real}");
            }
        }
        catch (Exception ex) when ((ex is IOException or UnauthorizedAccessException) && !DiskFull(ex))
        {   // a full backup drive fails every file after it: that ends the backup, with one clear reason
            st.Failed++; log($"Skipped {real}: {ex.Message}");
        }
        Advance(st, f.Length, real, progress);
    }

    // A database server's folder in an archive job: each database is written into the archive as its server sends it, so
    // it is compressed (and encrypted) on the way and never lies on this PC's drive. The folder's note follows, as a file.
    // How large a dump will be isn't known before it ends, so the bar stays where it is and the line counts what has come.
    // A dump is compressed with zstd on several threads, where a file gets the zip's own Deflate on one: a tenth smaller and
    // no slower than its server sends it (measured on dumps of 1 to 10 GB). The archive keeps it as it is, name.sql.zst.
    static void Dump(DbLink link, string prefix, ZipArchive zip, int level, Stats st, Action<double, string>? progress, CancellationToken ct)
    {
        var at = st.Total == 0 ? 0 : Math.Min(0.99, (double)st.Done / st.Total);
        for (int i = 0; i < link.Names.Count; i++)
        {
            var what = $"Backing up the database {link.Names[i]} ({i + 1} of {link.Names.Count})";
            progress?.Invoke(at, what);
            long size = 0;
            var name = prefix + "/" + Databases.FileFor(link.Kind, link.Names[i]);
            using (var entry = level == 0 ? zip.CreateEntry(name, CompressionLevel.NoCompression).Open()
                       : Zstd(zip.CreateEntry(name + ".zst", CompressionLevel.NoCompression).Open(), level))
                Databases.DumpTo(link, link.Names[i], entry, total =>
                {
                    size = total;
                    if (progress == null || st.Clock.ElapsedMilliseconds < 150) return;
                    st.Clock.Restart();
                    progress(at, $"{what} · {Size(total)}");
                }, ct).GetAwaiter().GetResult();
            st.Copied++;
            st.Bytes += size;
        }
    }

    /// What compresses a dump on its way into `to`, which it closes with itself.
    internal static Stream Zstd(Stream to, int level)
    {
        var z = new CompressionStream(to, level, leaveOpen: false);
        // ponytail: eight threads at most: level 9 then takes about 170 MB a second, more than a server sends. More threads, more memory.
        z.SetParameter(ZstdSharp.Unsafe.ZSTD_cParameter.ZSTD_c_nbWorkers, Math.Min(Environment.ProcessorCount, 8));
        return z;
    }

    /// A database's dump as Dump left it in an archive: name.sql.zst beside its folder's note. Restored, it is the .sql again.
    static bool IsDump(ZipArchive zip, ZipArchiveEntry e) => e.Name.EndsWith(".sql.zst", StringComparison.OrdinalIgnoreCase)
        && zip.GetEntry(e.FullName[..^e.Name.Length] + Databases.Marker) != null;

    /// One file out of an archive; returns its size there.
    static long Extract(ZipArchiveEntry e, string to, bool dump)
    {
        if (!dump) { e.ExtractToFile(to, true); return e.Length; }
        try
        {
            using (var from = new DecompressionStream(e.Open(), leaveOpen: false))
            using (var file = File.Create(to)) from.CopyTo(file);
        }
        catch (Exception ex)
        {
            File.Delete(to); // half a dump must not be left where it would be offered to its server
            if (ex is ZstdException) throw new InvalidDataException(ex.Message, ex); // damaged: said the way a damaged zip entry is
            throw;
        }
        File.SetLastWriteTime(to, e.LastWriteTime.DateTime);
        return new FileInfo(to).Length;
    }

    // A NAS can refuse the rename for a few seconds after the copy ("Access to the path is denied"): Windows' SMB
    // client still holds handles to files just written (handle caching), or the NAS is indexing them. A rename a
    // moment later works, so it is tried again for about half a minute before the backup fails.
    internal static void Rename(string from, string to, bool folder)
    {
        for (var wait = 1; ; wait *= 2)
            try
            {
                if (folder) Directory.Move(from, to); else File.Move(from, to);
                return;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException && wait <= 16 && !Path.Exists(to))
            {
                Thread.Sleep(wait * 1000);
            }
    }

    // Waits until the file is on the drive, not only in Windows' write cache: otherwise "done" comes minutes before
    // the data reaches a USB stick, unplugging it then loses the end of the backup, and on a slow drive (a stick behind
    // a hub) the unwritten data piles up until the PC freezes. FlushFileBuffers needs write access, so a read-only
    // copy loses its attribute for a moment.
    // ponytail: one flush per copied file, slower on many small files than letting Windows batch them; flush the
    // volume once at the end instead if that ever matters (that needs administrator rights).
    static void FlushToDisk(string file)
    {
        var attrs = File.GetAttributes(file);
        var readOnly = attrs.HasFlag(FileAttributes.ReadOnly);
        if (readOnly) File.SetAttributes(file, attrs & ~FileAttributes.ReadOnly);
        try
        {
            using var fs = new FileStream(file, FileMode.Open, FileAccess.Write, FileShare.ReadWrite);
            fs.Flush(flushToDisk: true);
        }
        finally { if (readOnly) File.SetAttributes(file, attrs); }
    }

    // An archive, written to the drive as it grows, for the reasons above: left to the end, a slow drive got most of it
    // after 100%, for minutes.
    sealed class SteadyFile(string path) : FileStream(path, FileMode.Create, FileAccess.Write)
    {
        long waiting;
        public override void Write(byte[] buffer, int offset, int count) { base.Write(buffer, offset, count); Written(count); }
        public override void Write(ReadOnlySpan<byte> buffer) { base.Write(buffer); Written(buffer.Length); }
        void Written(int count)
        {
            if ((waiting += count) < 64 << 20) return;
            waiting = 0;
            Flush(flushToDisk: true);
        }
    }

    // Name patterns (node_modules, *.tmp) match any file or folder name; patterns with a backslash
    // (C:\Users\*\AppData) match whole paths.
    static bool Excluded(IReadOnlyList<string> patterns, string name, string path)
    {
        foreach (var p in patterns)
            if (p.Contains('\\')
                    ? FileSystemName.MatchesSimpleExpression(p.Replace(@"\", @"\\"), path) // '\' is the expression's escape character
                    : FileSystemName.MatchesSimpleExpression(p, name))
                return true;
        return false;
    }

    /// Whether a changed path falls under an exclusion (used by the real-time watcher).
    public static bool ExcludedPath(IReadOnlyList<string> patterns, string path)
    {
        var parts = path.Split('\\');
        for (int i = 1; i <= parts.Length; i++)
            if (Excluded(patterns, parts[i - 1], string.Join('\\', parts, 0, i))) return true;
        return false;
    }

    // ',' separates too: easy to type for ';', and a name with a comma in it is rare enough to give up
    public static List<string> ParsePatterns(string text) =>
        text.Split(new[] { ';', ',', '\n' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(p => p.TrimEnd('\\')).Where(p => p != "").Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    static bool Same(FileInfo f, string other)
    {
        var o = new FileInfo(other);
        return o.Exists && o.Length == f.Length && o.LastWriteTimeUtc == f.LastWriteTimeUtc;
    }

    // Progress weighs bytes plus a fixed cost per file, so folders of many small files still move the bar. It stops at
    // 99%: 1 is for what comes after the files, and the window then says what that is.
    const long PerFile = 64 * 1024;

    static void Advance(Stats st, long bytes, string path, Action<double, string>? progress)
    {
        st.Done += bytes + PerFile;
        if (progress == null || st.Clock.ElapsedMilliseconds < 150) return;
        st.Clock.Restart();
        progress(st.Total == 0 ? 0 : Math.Min(0.99, (double)st.Done / st.Total), $"{st.Copied + st.Linked:N0} files · {path}");
    }

    static long Scan(DirectoryInfo dir, string orig, Stats st, CancellationToken ct)
    {
        long total = 0;
        try
        {
            foreach (var e in dir.GetFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                var real = Path.Combine(orig, e.Name);
                if (Excluded(st.Exclude, e.Name, real)) continue;
                if (e is FileInfo f) total += f.Length + PerFile;
                else if (e is DirectoryInfo d && d.LinkTarget == null) total += Scan(d, real, st, ct);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } // the copy pass reports it
        return total;
    }

    // ---- restore ----

    public static bool IsArchive(string snapshot) =>
        snapshot.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || snapshot.EndsWith(".bkl", StringComparison.OrdinalIgnoreCase);

    /// Encrypted or plain, by the file's first bytes and never its name: a .bkl is either, and a renamed
    /// file (a plain one called .bkl, an encrypted one called .zip) is still read right.
    public static bool Encrypted(string archive)
    {
        using var f = File.OpenRead(archive);
        Span<byte> head = stackalloc byte[8];
        return f.ReadAtLeast(head, head.Length, throwOnEndOfStream: false) == head.Length && Crypto.IsHeader(head);
    }

    static ZipArchive OpenArchive(string snapshot, string? password)
    {
        if (Encrypted(snapshot))
        {
            if (password == null) throw new InvalidOperationException("This backup is encrypted: its password is needed.");
            return new ZipArchive(new DecryptStream(File.OpenRead(snapshot), password), ZipArchiveMode.Read);
        }
        try { return ZipFile.OpenRead(snapshot); }
        catch (InvalidDataException) // the file can come from anywhere (a double-click in Explorer): say what it isn't
        {
            throw new InvalidDataException($"{Path.GetFileName(snapshot)} is not a Backup Labs backup: neither a zip nor an encrypted archive.");
        }
    }

    /// Why a path handed to `--open` is not opened, or null when it is an existing .bkl or .zip file.
    public static string? OpenProblem(string path)
    {
        if (!Path.IsPathFullyQualified(path)) return "not a full path";
        if (!(path.EndsWith(".bkl", StringComparison.OrdinalIgnoreCase) || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))) return "not a .bkl or .zip file";
        return File.Exists(path) ? null : "no such file";
    }

    public sealed record VerifyResult(string Snapshot, int Files, long Bytes, List<string> Bad);

    /// Reads a backup through: every file of an archive against the CRC the archive recorded for it (encrypted ones
    /// decrypted on the way), every file of a folder backup to its end. What cannot be read whole is listed in Bad.
    public static VerifyResult Verify(string snapshot, string? password, CancellationToken ct)
    {
        var bad = new List<string>();
        int files = 0;
        long bytes = 0;
        var buffer = new byte[1 << 16];
        if (IsArchive(snapshot))
        {
            using var zip = OpenArchive(snapshot, password);
            foreach (var e in zip.Entries)
            {
                if (e.FullName.EndsWith('/')) continue;
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var s = e.Open();
                    uint crc = 0xFFFFFFFF;
                    long length = 0;
                    for (int n; (n = s.Read(buffer, 0, buffer.Length)) > 0; length += n)
                        for (var i = 0; i < n; i++) crc = Crc[(crc ^ buffer[i]) & 0xFF] ^ (crc >> 8);
                    if (length != e.Length || ~crc != e.Crc32) bad.Add($"{e.FullName}: damaged (its contents do not match what was backed up)");
                }
                catch (Exception x) when (x is InvalidDataException or IOException or System.Security.Cryptography.CryptographicException) { bad.Add($"{e.FullName}: {x.Message}"); }
                files++;
                bytes += e.Length;
            }
        }
        else
            foreach (var f in Directory.EnumerateFiles(snapshot, "*", SearchOption.AllDirectories))
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    using var s = File.OpenRead(f);
                    while (s.Read(buffer, 0, buffer.Length) > 0) { }
                    bytes += s.Length;
                }
                catch (Exception x) when (x is IOException or UnauthorizedAccessException) { bad.Add($"{Path.GetRelativePath(snapshot, f)}: {x.Message}"); }
                files++;
            }
        return new VerifyResult(snapshot, files, bytes, bad);
    }

    static readonly uint[] Crc = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320 ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    /// Opens the archive and lets it go: throws what restoring it would (not a backup, wrong password), before any file is written.
    public static void Probe(string archive, string? password) => OpenArchive(archive, password).Dispose();

    static void CheckRestoreTarget(string snapshot, string? into)
    {
        if (into == null) return;
        if (!Path.IsPathFullyQualified(into)) throw new InvalidOperationException("Choose a full folder path to restore into.");
        // writing into the backup folder could overwrite hard-linked files shared by other backups
        if (Inside(into, Path.GetDirectoryName(snapshot)!)) throw new InvalidOperationException("Restore somewhere outside the backup folder.");
    }

    // into == null: back to the original paths. Otherwise the backup's layout (C\Users\...) is recreated
    // inside `into`. Files already identical are skipped; files not in the backup are left alone.
    // `only`: just that folder of the backup, named as the backup names it (C\Users\me).
    public static RunResult Restore(string snapshot, string? into, string? password, Action<string> log, Action<double, string>? progress, CancellationToken ct, string? only = null)
    {
        CheckRestoreTarget(snapshot, into);
        var st = new Stats();
        if (IsArchive(snapshot))
        {
            using var zip = OpenArchive(snapshot, password);
            var entries = only == null ? zip.Entries.ToList()
                : zip.Entries.Where(e => e.FullName.StartsWith(only.Replace('\\', '/') + "/", StringComparison.OrdinalIgnoreCase)).ToList();
            st.Total = entries.Sum(e => e.Length + PerFile);
            foreach (var e in entries)
            {
                ct.ThrowIfCancellationRequested();
                var dump = IsDump(zip, e);
                var to = Target(dump ? e.FullName[..^4] : e.FullName, into);
                if (to == null) { st.Failed++; log($"Skipped unexpected entry {e.FullName}"); continue; }
                try
                {
                    if (e.FullName.EndsWith('/')) MakeFolder(to, st);
                    else { Prepare(to); st.Bytes += Extract(e, to, dump); st.Copied++; }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException)
                {
                    st.Failed++; log($"Could not restore {to}: {ex.Message}");
                }
                Advance(st, e.Length, to, progress);
            }
        }
        else
        {
            var from = new DirectoryInfo(only == null ? snapshot : Path.Combine(snapshot, only));
            st.Total = Scan(from, from.FullName, st, ct);
            RestoreDir(from, only ?? "", into, st, log, progress, ct);
        }
        return new RunResult(snapshot, st.Copied, st.Linked, st.Failed, st.Bytes, Folders: st.Folders);
    }

    static void MakeFolder(string to, Stats st)
    {
        if (Directory.Exists(to)) return;
        Directory.CreateDirectory(to);
        st.Folders++;
    }

    static void RestoreDir(DirectoryInfo dir, string rel, string? into, Stats st,
        Action<string> log, Action<double, string>? progress, CancellationToken ct)
    {
        FileSystemInfo[] entries;
        try { entries = dir.GetFileSystemInfos(); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            st.Failed++; log($"Cannot read {dir.FullName}: {e.Message}"); return;
        }
        if (entries.Length == 0 && Target(rel, into) is { } empty) // the others are made with their first file
            try { MakeFolder(empty, st); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { st.Failed++; log($"Could not restore {empty}: {e.Message}"); }
        foreach (var e in entries)
        {
            ct.ThrowIfCancellationRequested();
            var r = rel == "" ? e.Name : rel + "\\" + e.Name;
            if (e is DirectoryInfo d) { RestoreDir(d, r, into, st, log, progress, ct); continue; }
            var f = (FileInfo)e;
            var to = Target(r, into);
            if (to == null) { st.Failed++; log($"Skipped unexpected file {f.FullName}"); continue; }
            try
            {
                if (Same(f, to)) st.Linked++;
                else { Prepare(to); f.CopyTo(to, true); st.Copied++; st.Bytes += f.Length; }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                st.Failed++; log($"Could not restore {to}: {ex.Message}");
            }
            Advance(st, f.Length, to, progress);
        }
    }

    /// What one folder of a backup holds, folders first: `folder` as the backup names it (C\Users\me), "" for its top.
    /// A folder comes with no time and no size; Sub says that it has folders of its own.
    // ponytail: an archive is read through for each folder shown; keep its list of names if a huge one opens slowly.
    public static List<(FileVersion V, bool Dir, bool Sub)> List(string snapshot, string folder, string? password)
    {
        var found = new List<(FileVersion V, bool Dir, bool Sub)>();
        if (IsArchive(snapshot))
        {
            var prefix = folder == "" ? "" : folder.Replace('\\', '/') + "/";
            var folders = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
            using var zip = OpenArchive(snapshot, password);
            foreach (var e in zip.Entries)
            {
                if (e.FullName.Length == prefix.Length || !e.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;
                var slash = e.FullName.IndexOf('/', prefix.Length);
                if (slash < 0) // a dump under the name it is restored to, as Find lists it
                    found.Add((new FileVersion(snapshot, (IsDump(zip, e) ? e.FullName[..^4] : e.FullName).Replace('/', '\\'), e.LastWriteTime.DateTime, e.Length), false, false));
                else if (e.FullName.IndexOf('/', slash + 1) >= 0) folders[e.FullName[..slash]] = true;
                else folders.TryAdd(e.FullName[..slash], false);
            }
            found.AddRange(folders.Select(f => (new FileVersion(snapshot, f.Key.Replace('/', '\\'), default, 0), true, f.Value)));
        }
        else
            foreach (var e in new DirectoryInfo(Path.Combine(snapshot, folder)).EnumerateFileSystemInfos())
                found.Add(e is FileInfo f ? (new FileVersion(snapshot, Path.Combine(folder, f.Name), f.LastWriteTime, f.Length), false, false)
                                          : (new FileVersion(snapshot, Path.Combine(folder, e.Name), default, 0), true,
                                             Directory.EnumerateDirectories(e.FullName, "*", new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = true }).Any()));
        return found.OrderByDescending(x => x.Dir).ThenBy(x => x.V.Name, StringComparer.OrdinalIgnoreCase).ToList();
    }

    /// Every distinct version of files whose name contains `query`, across the given backups.
    public static List<FileVersion> Find(IEnumerable<string> snapshots, string query, string? password, CancellationToken ct)
    {
        var found = new List<FileVersion>();
        foreach (var s in snapshots)
        {
            ct.ThrowIfCancellationRequested();
            if (IsArchive(s))
            {
                using var zip = OpenArchive(s, password);
                foreach (var e in zip.Entries)
                    if (!e.FullName.EndsWith('/') && e.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) // a dump under the name it is restored to
                        found.Add(new FileVersion(s, (IsDump(zip, e) ? e.FullName[..^4] : e.FullName).Replace('/', '\\'), e.LastWriteTime.DateTime, e.Length));
            }
            else
            {
                var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = 0, IgnoreInaccessible = true };
                foreach (var f in new DirectoryInfo(s).EnumerateFiles("*", options))
                    if (f.Name.Contains(query, StringComparison.OrdinalIgnoreCase))
                        found.Add(new FileVersion(s, Path.GetRelativePath(s, f.FullName), f.LastWriteTime, f.Length));
            }
        }
        // One file unchanged across many backups is one version: keep the newest backup holding it.
        // Zip times are 2-second precise, hence the rounding.
        return found
            .OrderByDescending(v => v.Snapshot, StringComparer.Ordinal)
            .GroupBy(v => (v.Rel.ToLowerInvariant(), v.Size, v.Modified.Ticks / (2 * TimeSpan.TicksPerSecond)))
            .Select(g => g.First())
            .OrderBy(v => v.Rel, StringComparer.OrdinalIgnoreCase).ThenByDescending(v => v.Modified)
            .ToList();
    }

    /// Restores one version; returns where it went.
    public static string RestoreFile(FileVersion v, string? into, string? password)
    {
        CheckRestoreTarget(v.Snapshot, into);
        var to = Target(v.Rel, into) ?? throw new InvalidOperationException("Unexpected path in the backup.");
        if (IsArchive(v.Snapshot))
        {
            using var zip = OpenArchive(v.Snapshot, password);
            var name = v.Rel.Replace('\\', '/');
            var entry = zip.GetEntry(name);
            var dump = entry == null && zip.GetEntry(name + ".zst") is { } packed && IsDump(zip, entry = packed); // Find lists a dump as its .sql
            if (entry == null || dump != entry.FullName.Length > name.Length) throw new FileNotFoundException("Not found in the backup.", v.Rel);
            Prepare(to);
            Extract(entry, to, dump);
        }
        else { Prepare(to); File.Copy(Path.Combine(v.Snapshot, v.Rel), to, true); }
        return to;
    }

    static void Prepare(string file)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var cur = new FileInfo(file);
        if (cur.Exists && cur.IsReadOnly) cur.IsReadOnly = false; // else the overwrite is refused
    }

    // Inverse of RelPath. Null for anything that isn't drive\... or UNC\server\share\..., or that tries to
    // climb out with ".." (a tampered zip must not write outside its target).
    static string? Target(string rel, string? into)
    {
        var parts = rel.Split(new[] { '/', '\\' }, StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0 || parts.Any(p => p is "." or ".." || p.Contains(':'))) return null;
        if (into != null) return Path.Combine(into, Path.Combine(parts));
        if (parts[0] == "UNC" && parts.Length >= 3) return @"\\" + string.Join('\\', parts[1..]);
        if (parts[0].Length == 1 && char.IsAsciiLetter(parts[0][0])) return parts[0] + @":\" + string.Join('\\', parts[1..]);
        return null;
    }

    /// Where a file in a backup came from, for display.
    public static string Original(string rel) => Target(rel, null) ?? rel;

    /// The disk being written to is full (ERROR_DISK_FULL, ERROR_HANDLE_DISK_FULL).
    public static bool DiskFull(Exception e) => e.HResult is unchecked((int)0x80070070) or unchecked((int)0x80070027);

    public static string Size(long b) => b < 1024 ? $"{b} B" : b < 1 << 20 ? $"{b / 1024.0:0.#} KB" : b < 1 << 30 ? $"{b / 1048576.0:0.#} MB" : b < 1L << 40 ? $"{b / 1073741824.0:0.##} GB" : $"{b / 1099511627776.0:0.##} TB";

    public static DateTime Date(string snapshot) =>
        DateTime.ParseExact(Path.GetFileNameWithoutExtension(snapshot), Stamp, CultureInfo.InvariantCulture);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateHardLink(string newFile, string existingFile, IntPtr security);

    // Fails on FAT/exFAT, some network shares, or past NTFS's 1023 links per file: the caller then copies.
    static bool Link(string to, string from, Stats st, Action<string> log)
    {
        if (CreateHardLink(Long(to), Long(from), IntPtr.Zero)) return true;
        if (!st.LinkWarned) { st.LinkWarned = true; log($"Hard links not possible here (error {Marshal.GetLastWin32Error()}), copying unchanged files instead."); }
        return false;
    }

    static string Long(string p) => p.StartsWith(@"\\?\") ? p : p.StartsWith(@"\\") ? @"\\?\UNC\" + p[2..] : @"\\?\" + p;

    // C:\Users\me\Docs -> C\Users\me\Docs, \\nas\share -> UNC\nas\share: unique and stable across runs.
    public static string RelPath(string full)
    {
        full = full.TrimEnd('\\');
        return full.StartsWith(@"\\") ? Path.Combine("UNC", full[2..]) : full.Replace(":", "");
    }

    static bool Inside(string child, string parent) =>
        (Path.GetFullPath(child).TrimEnd('\\') + '\\').StartsWith(Path.GetFullPath(parent).TrimEnd('\\') + '\\', StringComparison.OrdinalIgnoreCase);

    // ---- retention ----

    // Backup folders and archives (.bkl, and .zip from before 1.3.0), oldest first.
    public static List<string> Snapshots(string dest) => !Directory.Exists(dest) ? new() :
        Directory.GetDirectories(dest).Where(d => IsStamp(Path.GetFileName(d)))
            .Concat(Directory.GetFiles(dest).Where(f => IsArchive(f) && IsStamp(Path.GetFileNameWithoutExtension(f))))
            .OrderBy(Path.GetFileName, StringComparer.Ordinal).ToList();

    /// The backup a run made, among a destination's: the one named while the run went. Null when it made none, or it is gone.
    // ponytail: told by the clock on both sides; a run across the hour the clocks go back may find none.
    public static string? BackupOf(IEnumerable<string> snapshots, DateTime started, int seconds)
    {
        var from = new DateTime(started.Ticks - started.Ticks % TimeSpan.TicksPerSecond); // a backup's name holds whole seconds
        return snapshots.FirstOrDefault(s => Date(s) >= from && Date(s) <= started.AddSeconds(seconds + 1));
    }

    public static bool IsStamp(string name) => DateTime.TryParseExact(name, Stamp, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// Which backups the policy lets go. Smart: everything from the last 24 hours, the newest of each
    /// day for 30 days, the newest of each week for a year. The newest backup always stays.
    public static List<string> Expired(List<string> oldestFirst, bool smart, int keep, DateTime now)
    {
        if (!smart) return oldestFirst.Take(oldestFirst.Count - Math.Max(1, keep)).ToList();
        var kept = new HashSet<string>();
        var days = new HashSet<DateTime>();
        var weeks = new HashSet<(int, int)>();
        foreach (var s in Enumerable.Reverse(oldestFirst))
        {
            var d = Date(s);
            var age = now - d;
            if (age <= TimeSpan.FromHours(24)) kept.Add(s);
            else if (age <= TimeSpan.FromDays(30)) { if (days.Add(d.Date)) kept.Add(s); }
            else if (age <= TimeSpan.FromDays(365)) { if (weeks.Add((ISOWeek.GetYear(d), ISOWeek.GetWeekOfYear(d)))) kept.Add(s); }
        }
        if (oldestFirst.Count > 0) kept.Add(oldestFirst[^1]);
        return oldestFirst.Where(s => !kept.Contains(s)).ToList();
    }

    /// How the progress text starts once the backup itself is made and only old ones are being removed (the window's clock stops turning).
    public const string Made = "Backup complete";

    // The new backup is whole by now, so Cancel only leaves the rest of the old ones for the next run.
    static void Prune(string dest, RunOptions o, Action<string> log, Action<double, string>? progress, CancellationToken ct)
    {
        var old = Expired(Snapshots(dest), o.SmartKeep, o.Keep, DateTime.Now);
        for (var i = 0; i < old.Count && !ct.IsCancellationRequested; i++)
            if (Remove(old[i], Made + (old.Count == 1 ? ", performing maintenance" : $", performing maintenance ({i + 1} of {old.Count})"), log, progress, ct))
                log($"Removed old backup {Path.GetFileName(old[i])}");
    }

    // Removes a backup, a folder or an archive, saying how far it is: one with many files takes minutes on a USB drive.
    // It loses its name first, so that one half removed (the app closed, the drive unplugged) is never listed as a backup;
    // the next run removes the rest. False when it isn't all gone.
    static bool Remove(string path, string what, Action<string> log, Action<double, string>? progress, CancellationToken ct)
    {
        progress?.Invoke(1, what + "…");
        var files = 0;
        var clock = Stopwatch.StartNew();
        try
        {
            if (!path.EndsWith(Partial)) Directory.Move(path, path += Partial); // moves a file too
            if (File.Exists(path)) File.Delete(path); else Empty(new DirectoryInfo(path));
            return true;
        }
        catch (OperationCanceledException) { return false; }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { log($"Could not remove {path}: {e.Message}"); return false; }

        void Empty(DirectoryInfo dir)
        {
            foreach (var e in dir.EnumerateFileSystemInfos())
            {
                ct.ThrowIfCancellationRequested();
                if (e is DirectoryInfo d && d.LinkTarget == null) { Empty(d); continue; }
                if (e.Attributes.HasFlag(FileAttributes.ReadOnly)) e.Attributes = FileAttributes.Normal;
                e.Delete(); // of a link, the link alone
                files++;
                if (clock.ElapsedMilliseconds < 150) continue;
                clock.Restart();
                progress?.Invoke(1, $"{what}  ·  {files:N0} files");
            }
            dir.Delete();
        }
    }

    // ---- open files: a Volume Shadow Copy of each source volume, through WMI (needs admin) ----

    internal sealed class Shadow : IDisposable
    {
        dynamic? copy;
        public string Device = "";

        public static Shadow Create(string volume)
        {
            dynamic locator = Activator.CreateInstance(Type.GetTypeFromProgID("WbemScripting.SWbemLocator")!)!;
            dynamic wmi = locator.ConnectServer(".", @"root\cimv2");
            dynamic cls = wmi.Get("Win32_ShadowCopy");
            dynamic input = cls.Methods_.Item("Create").InParameters.SpawnInstance_();
            input.Properties_.Item("Volume").Value = volume;
            input.Properties_.Item("Context").Value = "ClientAccessible";
            dynamic output = cls.ExecMethod_("Create", input);
            int code = output.Properties_.Item("ReturnValue").Value;
            if (code != 0) throw new InvalidOperationException($"Could not make a shadow copy of {volume}: " + code switch
            {   // Win32_ShadowCopy.Create's return values
                1 => "it needs administrator rights.",
                3 or 4 => "Windows can't shadow-copy that volume.",
                6 => "the volume has too little room for one (small volumes can't hold a shadow copy).",
                8 => "the volume already has as many shadow copies as Windows allows.",
                9 => "another shadow copy is being made right now; try again in a moment.",
                _ => $"Windows answered with code {code}.",
            });
            string id = output.Properties_.Item("ShadowID").Value;
            dynamic copy = wmi.Get($"Win32_ShadowCopy.ID='{id}'");
            // through Properties_, never copy.DeviceObject: `dynamic` caches how it reached a property on the first
            // object, and WMI numbers them per object, so the second shadow copy in a process failed right here
            // (after it was made, so it stayed on the disk)
            return new Shadow { copy = copy, Device = (string)copy.Properties_.Item("DeviceObject").Value };
        }

        public void Dispose()
        {
            copy?.Delete_();
            copy = null;
        }
    }
}
