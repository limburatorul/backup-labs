using System.IO.Compression;
using Backup;

// Before anything else: the app's code under test resolves %APPDATA% through BACKUPLABS_TEST_ROOT (Ecosystem.TestRoot),
// and reading Store's settings folder moves %APPDATA%\BackupLabs into the shared folder. Never the user's own.
Environment.SetEnvironmentVariable("BACKUPLABS_TEST_ROOT", Path.Combine(Path.GetTempPath(), "backup-test-appdata-" + DateTime.Now.Ticks));
if (!Ecosystem.AppData.StartsWith(Path.GetTempPath())) { Console.WriteLine("FAIL the tests would reach the real %APPDATA%"); return 1; }

// Disk cloning on virtual disks. Needs admin: Tests.exe --clone <result file>
if (args.Length >= 2 && args[0] == "--clone") return CloneTests.Run(args[1], args.Length > 2 ? args[2] : null);

// Open files through a shadow copy. Needs admin, so it runs on its own: Tests.exe --vss <result file>
if (args.Length == 2 && args[0] == "--vss")
{
    var vroot = Path.Combine(Path.GetTempPath(), "backup-vss-" + DateTime.Now.Ticks);
    var vsrc = Path.Combine(vroot, "src");
    Directory.CreateDirectory(vsrc);
    File.WriteAllText(Path.Combine(vsrc, "locked.pst"), "mail database");
    string outcome;
    using (var held = new FileStream(Path.Combine(vsrc, "locked.pst"), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    {
        try
        {
            var plain = Engine.Run(new RunOptions(new[] { vsrc }, Path.Combine(vroot, "plain")), _ => { }, null, default);
            var shadow = Engine.Run(new RunOptions(new[] { vsrc }, Path.Combine(vroot, "shadow")) { OpenFiles = true }, _ => { }, null, default);
            var copied = Path.Combine(shadow.Snapshot, Engine.RelPath(vsrc), "locked.pst");
            Thread.Sleep(1100);
            // a second shadow copy in the same process: it used to be made and then fail, staying on the disk
            var second = Engine.Run(new RunOptions(new[] { vsrc }, Path.Combine(vroot, "shadow")) { OpenFiles = true }, _ => { }, null, default);
            outcome = plain.Failed == 1 && shadow.Failed == 0 && second.Failed == 0 && File.ReadAllText(copied) == "mail database"
                ? "ok   a file held open by another program is copied through a shadow copy, twice in a row"
                : $"FAIL plain failed={plain.Failed}, shadow failed={shadow.Failed}, second failed={second.Failed}";
        }
        catch (Exception e) { outcome = "FAIL " + e; }
    }
    File.WriteAllText(args[1], outcome);
    return outcome.StartsWith("ok") ? 0 : 1;
}

var root = Path.Combine(Path.GetTempPath(), "backup-test-" + DateTime.Now.Ticks);
var src = Path.Combine(root, "src");
var dst = Path.Combine(root, "dst");
Directory.CreateDirectory(Path.Combine(src, "sub"));
File.WriteAllText(Path.Combine(src, "a.txt"), "one");
File.WriteAllText(Path.Combine(src, "sub", "b.txt"), "two");
File.SetAttributes(Path.Combine(src, "sub", "b.txt"), FileAttributes.ReadOnly);
var rel = Engine.RelPath(src);
var log = new List<string>();
string Read(RunResult r, string f) => File.ReadAllText(Path.Combine(r.Snapshot, rel, f));
RunResult Backup(RunOptions o, Action<double, string>? progress = null, CancellationToken ct = default) { Thread.Sleep(1100); return Engine.Run(o, log.Add, progress, ct); }
RunResult Run(int keep, params string[] sources) => Backup(new RunOptions(sources, dst) { Keep = keep });
int failures = 0;
void Check(bool ok, string what) { Console.WriteLine((ok ? "ok   " : "FAIL ") + what); if (!ok) failures++; }

// ---- incremental folders ----
var r1 = Run(2, src);
Check(r1.Copied == 2 && r1.Linked == 0, "first backup copies everything");
Check(!log.Any(l => l.StartsWith("Copied ")), "a first backup doesn't list every file in the log");
Check(File.GetAttributes(Path.Combine(r1.Snapshot, rel, "sub", "b.txt")).HasFlag(FileAttributes.ReadOnly), "a read-only file stays read-only after it is flushed to the drive");
{   // a NAS refuses the final rename for a moment: here a file left open inside the folder, closed 1.5 s later
    var busy = Path.Combine(root, "busy.partial");
    Directory.CreateDirectory(busy);
    var held = File.Open(Path.Combine(busy, "f.txt"), FileMode.Create);
    var release = Task.Delay(1500).ContinueWith(_ => held.Dispose());
    Engine.Rename(busy, Path.Combine(root, "busy-done"), folder: true);
    release.Wait();
    Check(Directory.Exists(Path.Combine(root, "busy-done")) && !Directory.Exists(busy), "the final rename is tried again while the folder is busy");
}

File.WriteAllText(Path.Combine(src, "a.txt"), "changed");
log.Clear();
var r2 = Run(2, src);
Check(r2.Copied == 1 && r2.Linked == 1, "second backup copies only the changed file");
Check(r2.BytesCopied + r2.BytesLinked == Directory.EnumerateFiles(src, "*", SearchOption.AllDirectories).Sum(f => new FileInfo(f).Length) && r2.BytesLinked > 0,
    "and tells how much the unchanged files hold, so a run's size is that of all its files");
{   // the history of a job: the last runs, through the settings file and back
    var j = new Job();
    for (int i = 0; i < Job.HistoryKept + 5; i++) j.Ran(new RunEntry(new DateTime(2026, 1, 1).AddHours(i), i, i, 10L * i, i, i == 7 ? "Failed: the backup drive is full" : ""));
    var runs = Store.Parse(System.Text.Json.JsonSerializer.Serialize(new AppSettings { Jobs = { j } }), DateTime.Now)!.Jobs[0].History;
    Check(runs.Count == Job.HistoryKept && runs[0].Seconds == 5 && runs[2] == j.History[2] && runs[2].Problem.StartsWith("Failed") && runs[^1].Read == 10L * (Job.HistoryKept + 4),
        "a job keeps its last runs, oldest dropped first, and they come back from the settings file as they were");
    Check(Store.Parse("""{ "Jobs": [ { "Name": "old" } ] }""", DateTime.Now)!.Jobs[0].History.Count == 0, "a job from before the history starts with none");
    var retried = new Job();
    foreach (var (hour, problem) in new[] { (1, ""), (2, "Failed: no answer"), (3, "Failed: no answer"), (4, "Failed: no access"), (5, ""), (6, "") })
        retried.Ran(new RunEntry(new DateTime(2026, 1, 1, hour, 0, 0), 1, 0, 0, 0, problem));
    Check(retried.History.Select(r => r.Started.Hour).SequenceEqual(new[] { 1, 3, 4, 5, 6 }), "a failure that repeats is listed once, at its latest try; other runs each have their line");
    Check(Times.Span(42) == "42 s" && Times.Span(192) == "3 min 12 s" && Times.Span(7500) == "2 h 5 min" && Times.Span(0) == "0 s", "how long a run took reads as seconds, minutes or hours");
}
Check(log.Count(l => l.StartsWith("Copied ")) == 1 && log.Contains("Copied " + Path.Combine(src, "a.txt")), "the log lists the changed file, not the linked one");
Check(Read(r1, "a.txt") == "one" && Read(r2, "a.txt") == "changed", "each backup keeps its own version");
Check(Read(r2, @"sub\b.txt") == "two", "unchanged file is present in the new backup");

var versions = Engine.Find(Engine.Snapshots(dst), "a.tx", null, default);
Check(versions.Count == 2 && versions.All(v => v.Name == "a.txt"), "find lists each distinct version once");
var restoredOld = Engine.RestoreFile(versions.OrderBy(v => v.Modified).First(), Path.Combine(root, "one-file"), null);
Check(File.ReadAllText(restoredOld) == "one", "one old version restored on its own");
Check(Engine.Find(Engine.Snapshots(dst), "b.txt", null, default).Count == 1, "an unchanged file is one version, not one per backup");

File.Delete(Path.Combine(src, "a.txt"));
var r3 = Run(2, src);
Check(!File.Exists(Path.Combine(r3.Snapshot, rel, "a.txt")), "deleted file is absent from the new backup");
Check(!Directory.Exists(r1.Snapshot) && Engine.Snapshots(dst).Count == 2, "retention removes the oldest (read-only file included)");
Check(Read(r2, @"sub\b.txt") == "two" && Read(r3, @"sub\b.txt") == "two", "pruning leaves linked files intact");

{
    // 1.13.2: what comes after the files is said, can be cancelled, and never leaves half a backup among the whole ones
    var (many, kept, outside) = (Path.Combine(root, "many"), Path.Combine(root, "dst-many"), Path.Combine(root, "outside"));
    Directory.CreateDirectory(many); Directory.CreateDirectory(outside);
    File.WriteAllText(Path.Combine(outside, "mine.txt"), "mine");
    for (var i = 0; i < 300; i++) File.WriteAllText(Path.Combine(many, i + ".txt"), "x");
    RunResult Again(int keep, Action<double, string>? said, CancellationToken ct = default) =>
        Backup(new RunOptions(new[] { many }, kept) { Keep = keep }, said, ct);
    var first = Again(5, null);
    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("cmd", $"/c mklink /J \"{Path.Combine(first.Snapshot, "link")}\" \"{outside}\"") { CreateNoWindow = true })!.WaitForExit();
    var heard = new List<(double F, string T)>();
    using var stop = new CancellationTokenSource();
    var second = Again(1, (f, t) => { heard.Add((f, t)); if (t.StartsWith(Engine.Made)) stop.Cancel(); }, stop.Token);
    Check(heard.Any(h => h.F == 1 && h.T.StartsWith("Backup complete, performing maintenance")) && heard.All(h => h.F < 1 || !h.T.Contains(".txt")), "100% is only for what comes after the files, and says what it is");
    Check(Engine.Snapshots(kept).SequenceEqual(new[] { second.Snapshot }) && Directory.Exists(first.Snapshot + ".partial"), "cancelled while an old backup is removed: the new one is whole, the old one isn't listed");
    var third = Again(5, null);
    Check(!Directory.Exists(first.Snapshot + ".partial") && third.Linked == 300 && Engine.Snapshots(kept).Count == 2, "the next backup clears what was left of it");
    Check(File.Exists(Path.Combine(outside, "mine.txt")), "a link put in a backup is removed, not what it leads to");
}
var r4 = Run(1, src, Path.Combine(root, "missing"));
Check(r4.Failed == 1 && Engine.Snapshots(dst).Count == 3, "a missing folder blocks pruning");

// ---- exclusions ----
Directory.CreateDirectory(Path.Combine(src, "node_modules", "x"));
File.WriteAllText(Path.Combine(src, "node_modules", "x", "big.js"), "junk");
File.WriteAllText(Path.Combine(src, "sub", "scratch.tmp"), "junk");
Directory.CreateDirectory(Path.Combine(src, "cache"));
File.WriteAllText(Path.Combine(src, "cache", "c.bin"), "junk");
Check(Engine.ParsePatterns("a; b, c\nd").SequenceEqual(new[] { "a", "b", "c", "d" }), "exclusions split on ; , and new lines");
var exclude = Engine.ParsePatterns($"node_modules; *.tmp ;{Path.Combine(src, "cache")}\\");
var ex = Backup(new RunOptions(new[] { src }, Path.Combine(root, "dst-ex")) { Exclude = exclude });
Check(!Directory.Exists(Path.Combine(ex.Snapshot, rel, "node_modules")) && !File.Exists(Path.Combine(ex.Snapshot, rel, "sub", "scratch.tmp"))
      && !Directory.Exists(Path.Combine(ex.Snapshot, rel, "cache")) && File.Exists(Path.Combine(ex.Snapshot, rel, "sub", "b.txt")),
      "exclusions skip names, wildcards and full paths");
Check(Engine.ExcludedPath(exclude, Path.Combine(src, "node_modules", "x", "big.js")) && !Engine.ExcludedPath(exclude, Path.Combine(src, "sub", "b.txt")),
      "the watcher sees the same exclusions");

// ---- archives ----
Directory.CreateDirectory(Path.Combine(src, "empty"));
var z = Backup(new RunOptions(new[] { src }, dst) { Zip = CompressionLevel.SmallestSize, Keep = 3, Exclude = exclude });
using (var a = ZipFile.OpenRead(z.Snapshot))
{
    var prefix = rel.Replace('\\', '/') + "/";
    Check(z.Snapshot.EndsWith(".bkl") && new StreamReader(a.GetEntry(prefix + "sub/b.txt")!.Open()).ReadToEnd() == "two", "archive holds the files");
    Check(a.GetEntry(prefix + "empty/") != null, "archive keeps empty folders");
}
Check(Engine.Snapshots(dst).Count == 3 && Engine.Snapshots(dst)[^1] == z.Snapshot, "archives count toward retention");

// ---- encrypted archives ----
var encDst = Path.Combine(root, "dst-enc");
var enc = Backup(new RunOptions(new[] { src }, encDst) { Zip = CompressionLevel.Fastest, Password = "correct horse", Exclude = exclude });
Check(enc.Snapshot.EndsWith(".bkl") && !File.ReadAllText(enc.Snapshot).Contains("b.txt"), "encrypted archive hides even the file names");
var fromEnc = Path.Combine(root, "from-enc");
Engine.Restore(enc.Snapshot, fromEnc, "correct horse", log.Add, null, default);
Check(File.ReadAllText(Path.Combine(fromEnc, rel, "sub", "b.txt")) == "two", "encrypted archive restores with the password");
Check(Engine.Find(new[] { enc.Snapshot }, "b.txt", "correct horse", default).Count == 1, "find looks inside encrypted archives");
try { Engine.Restore(enc.Snapshot, Path.Combine(root, "x"), "wrong", log.Add, null, default); Check(false, "wrong password refused"); }
catch (InvalidOperationException e) { Check(e.Message.Contains("Wrong password"), "wrong password is refused"); }
var tampered = Path.Combine(root, "tampered");
Directory.CreateDirectory(tampered);
var bytes = File.ReadAllBytes(enc.Snapshot);
bytes[^20] ^= 1;
File.WriteAllBytes(Path.Combine(tampered, Path.GetFileName(enc.Snapshot)), bytes);
try { Engine.Restore(Path.Combine(tampered, Path.GetFileName(enc.Snapshot)), Path.Combine(root, "y"), "correct horse", log.Add, null, default); Check(false, "tampering detected"); }
catch (Exception e) when (e is InvalidDataException or InvalidOperationException) { Check(true, "an altered encrypted archive is refused"); }
{   // several chunks, the last one partial, read back through random seeks
    var data = new byte[3 * (1 << 20) + 12345];
    new Random(1).NextBytes(data);
    var file = Path.Combine(root, "chunks.bin");
    using (var w = new EncryptStream(File.Create(file), "pw", 100_000)) w.Write(data);
    using var r = new DecryptStream(File.OpenRead(file), "pw");
    r.Position = (1 << 20) - 5;
    var part = new byte[20];
    r.ReadExactly(part);
    Check(r.Length == data.Length && part.SequenceEqual(data.Skip((1 << 20) - 5).Take(20)), "encryption spans chunks and seeks");
    var cut = Path.Combine(root, "cut.bin");
    File.WriteAllBytes(cut, File.ReadAllBytes(file).Take(Crypto.HeaderSize + 2 * ((1 << 20) + 16)).ToArray());
    try { using var c = new DecryptStream(File.OpenRead(cut), "pw"); c.Position = (1 << 20) + 1; c.ReadByte(); Check(false, "truncation detected"); }
    catch (InvalidDataException) { Check(true, "an archive cut at a chunk boundary is detected"); }
}
// ---- 1.3.0: every archive is .bkl, plain or encrypted told apart by the first bytes; the old names still work ----
{
    var nroot = Path.Combine(root, "naming");
    var nsrc = Path.Combine(nroot, "src");
    Directory.CreateDirectory(nsrc);
    var blob = new byte[300_000];
    new Random(7).NextBytes(blob);
    File.WriteAllBytes(Path.Combine(nsrc, "data.bin"), blob);
    var nrel = Engine.RelPath(nsrc);
    var ndst = Path.Combine(nroot, "dst");
    bool Identical(string into) => File.Exists(Path.Combine(into, nrel, "data.bin")) && File.ReadAllBytes(Path.Combine(into, nrel, "data.bin")).SequenceEqual(blob);
    string Into(string name) => Path.Combine(nroot, name);
    bool Refused(Action a, Func<Exception, bool> right) { try { a(); return false; } catch (Exception e) { return right(e); } }

    var plain = Backup(new RunOptions(new[] { nsrc }, ndst) { Zip = CompressionLevel.Optimal });
    Check(plain.Snapshot.EndsWith(".bkl") && !Engine.Encrypted(plain.Snapshot), "a plain archive is written as <stamp>.bkl");
    using (var a = ZipFile.OpenRead(plain.Snapshot)) Check(a.GetEntry(nrel.Replace('\\', '/') + "/data.bin") != null, "and is an ordinary zip inside, readable without Backup Labs");
    Engine.Restore(plain.Snapshot, Into("r-plain"), null, log.Add, null, default);
    Check(Identical(Into("r-plain")), "a plain .bkl restores byte for byte");
    var sealedArc = Backup(new RunOptions(new[] { nsrc }, ndst) { Zip = CompressionLevel.Fastest, Password = "pw 1.3.0" });
    Engine.Restore(sealedArc.Snapshot, Into("r-enc"), "pw 1.3.0", log.Add, null, default);
    Check(sealedArc.Snapshot.EndsWith(".bkl") && Engine.Encrypted(sealedArc.Snapshot) && Identical(Into("r-enc")), "an encrypted .bkl still restores byte for byte");

    // what 1.2 wrote: <stamp>.zip for plain archives, <stamp>.bkl for encrypted ones (same bytes as today's)
    var odst = Path.Combine(nroot, "old");
    Directory.CreateDirectory(odst);
    var oldZip = Path.Combine(odst, "2026-01-01_120000.zip");
    var oldBkl = Path.Combine(odst, "2026-01-02_120000.bkl");
    File.Copy(plain.Snapshot, oldZip);
    File.Copy(sealedArc.Snapshot, oldBkl);
    Check(Engine.Snapshots(odst).SequenceEqual(new[] { oldZip, oldBkl }), "an old .zip and an old encrypted .bkl are both listed");
    Engine.Restore(oldZip, Into("r-oldzip"), null, log.Add, null, default);
    Engine.Restore(oldBkl, Into("r-oldbkl"), "pw 1.3.0", log.Add, null, default);
    Check(Identical(Into("r-oldzip")) && Identical(Into("r-oldbkl")), "and both restore");
    Check(Engine.Find(Engine.Snapshots(odst), "data", "pw 1.3.0", default).Count == 1, "find reads both (one version, unchanged across them)");
    var newer = Backup(new RunOptions(new[] { nsrc }, odst) { Zip = CompressionLevel.Fastest, Keep = 1 });
    Check(Engine.Snapshots(odst).SequenceEqual(new[] { newer.Snapshot }) && !File.Exists(oldZip) && !File.Exists(oldBkl), "and retention removes them like any other backup");

    // the header decides, never the name
    var odd = Path.Combine(nroot, "odd");
    Directory.CreateDirectory(odd);
    var zipAsBkl = Path.Combine(odd, "made-by-another-tool.bkl");
    ZipFile.CreateFromDirectory(nsrc, zipAsBkl); // any zip, named .bkl
    Engine.Restore(zipAsBkl, Into("r-zipasbkl"), null, log.Add, null, default);
    Check(!Engine.Encrypted(zipAsBkl) && File.ReadAllBytes(Path.Combine(Into("r-zipasbkl"), "data.bin")).SequenceEqual(blob), "a plain zip named .bkl is read as a zip");
    var bklAsZip = Path.Combine(odd, "renamed.zip");
    File.Copy(sealedArc.Snapshot, bklAsZip);
    Check(Engine.Encrypted(bklAsZip) && Refused(() => Engine.Restore(bklAsZip, Into("r-x"), null, log.Add, null, default), e => e is InvalidOperationException && e.Message.Contains("encrypted")),
          "an encrypted archive named .zip asks for its password instead of failing as a broken zip");
    Engine.Restore(bklAsZip, Into("r-bklaszip"), "pw 1.3.0", log.Add, null, default);
    Check(Identical(Into("r-bklaszip")), "and restores with it");
    var junk = Path.Combine(odd, "junk.bkl");
    var noise = new byte[50_000];
    new Random(3).NextBytes(noise);
    File.WriteAllBytes(junk, noise);
    var tiny = Path.Combine(odd, "tiny.bkl");
    File.WriteAllBytes(tiny, new byte[] { 0x42, 0x4B });
    bool NotABackup(Exception e) => e is InvalidDataException && e.Message.Contains("not a Backup Labs backup");
    Check(Refused(() => Engine.Restore(junk, Into("r-junk"), null, log.Add, null, default), NotABackup)
          && Refused(() => Engine.Find(new[] { junk }, "x", null, default), NotABackup)
          && Refused(() => Engine.Probe(junk, null), NotABackup) && Refused(() => Engine.Probe(tiny, null), NotABackup)
          && !Directory.Exists(Into("r-junk")), "random bytes (or two bytes) named .bkl are refused clearly, nothing written");
    Check(Engine.OpenProblem(junk) == null && Engine.OpenProblem(bklAsZip) == null && Engine.OpenProblem("relative.bkl") != null
          && Engine.OpenProblem(Path.Combine(odd, "missing.bkl")) != null && Engine.OpenProblem(Path.Combine(nsrc, "data.bin")) != null,
          "--open takes only an existing .bkl or .zip given by its full path");
}
var saved = Crypto.Protect("s3cret");
Check(saved != "s3cret" && Crypto.Unprotect(saved) == "s3cret", "saved password round-trips through DPAPI");

// ---- smart retention ----
var now = new DateTime(2026, 9, 28, 12, 0, 0);
string S(DateTime d) => Path.Combine(root, d.ToString("yyyy-MM-dd_HHmmss"));
var times = new[]
{
    now.AddHours(-1), now.AddHours(-5),                         // last 24 h: both stay
    now.AddDays(-2).AddHours(-1), now.AddDays(-2).AddHours(-3), // same day: the newer stays
    now.AddDays(-100), now.AddDays(-101),                       // same ISO week, 100 days ago: the newer stays
    now.AddDays(-400),                                          // older than a year: goes
};
var fake = times.OrderBy(d => d).Select(S).ToList();
var gone = Engine.Expired(fake, true, 0, now).Select(Engine.Date).ToHashSet();
Check(gone.SetEquals(new[] { now.AddDays(-2).AddHours(-3), now.AddDays(-101), now.AddDays(-400) }),
      "smart retention: all of the last day, daily for a month, weekly for a year");
Check(Engine.Expired(fake.Take(1).ToList(), true, 0, now).Count == 0, "the newest backup always stays");

// ---- restore ----
var b = Path.Combine(src, "sub", "b.txt");
var same = Engine.Restore(r3.Snapshot, null, null, log.Add, null, default);
Check(same.Copied == 0 && same.Linked == 1, "restore skips files that are already identical");
File.SetAttributes(b, FileAttributes.Normal); File.WriteAllText(b, "broken!"); File.SetAttributes(b, FileAttributes.ReadOnly);
var back = Engine.Restore(r3.Snapshot, null, null, log.Add, null, default);
Check(back.Copied == 1 && File.ReadAllText(b) == "two", "restore to original location overwrites a changed read-only file");
var fromZip = Path.Combine(root, "fromzip");
Engine.Restore(z.Snapshot, fromZip, null, log.Add, null, default);
Check(File.ReadAllText(Path.Combine(fromZip, rel, "sub", "b.txt")) == "two" && Directory.Exists(Path.Combine(fromZip, rel, "empty")), "restore from zip into another folder");
Engine.Restore(r3.Snapshot, Path.Combine(root, "fromdir"), null, log.Add, null, default);
Check(File.ReadAllText(Path.Combine(root, "fromdir", rel, "sub", "b.txt")) == "two", "restore from folders into another folder");
{   // folders with nothing in them come back too: deleted ones in their place, from a folder backup and from an archive, whole or one by one
    var work = Path.Combine(root, "empties"); var at = Engine.RelPath(work);
    string[] bare = { Path.Combine(work, "Test"), Path.Combine(work, "deep", "er"), Path.Combine(work, "OnlyExcluded") };
    foreach (var f in bare) Directory.CreateDirectory(f);
    File.WriteAllText(Path.Combine(work, "a.txt"), "a"); File.WriteAllText(Path.Combine(bare[2], "x.tmp"), "x");
    foreach (var level in new CompressionLevel?[] { null, CompressionLevel.Fastest })
    {
        var made = Engine.Run(new RunOptions(new[] { work }, Path.Combine(root, "empties-" + (level == null ? "dir" : "zip"))) { Zip = level, Exclude = new[] { "*.tmp" } }, log.Add, null, default);
        foreach (var f in bare) Directory.Delete(f, true);
        var r = Engine.Restore(made.Snapshot, null, null, log.Add, null, default);
        Check(bare.All(Directory.Exists) && r is { Folders: 3, Failed: 0, Copied: <= 1 }, $"deleted empty folders are restored ({(level == null ? "folders" : "archive")})");
        Check(Engine.Restore(made.Snapshot, null, null, log.Add, null, default).Folders == 0, "and not counted when they are there");
        Directory.Delete(bare[0]);
        var single = Engine.Restore(made.Snapshot, null, null, log.Add, null, default, Path.Combine(at, "Test"));
        Check(Directory.Exists(bare[0]) && single.Folders == 1, "an empty folder restored by itself");
        File.WriteAllText(Path.Combine(bare[2], "x.tmp"), "x");
    }
}
Check(!Drives.Usb(Path.GetTempPath()) && !Drives.Usb(@"\\server\share\x") && !Drives.Usb("") && Drives.DeviceOn("PCI", Environment.SystemDirectory) != 0, "a built-in drive is not offered for ejecting, and what it is plugged into is found");
Directory.CreateDirectory(Path.Combine(root, "z"));
var evil = Path.Combine(root, "z", "evil.zip");
using (var a = ZipFile.Open(evil, ZipArchiveMode.Create))
    using (var w = new StreamWriter(a.CreateEntry("../escape.txt").Open())) w.Write("x");
var ev = Engine.Restore(evil, Path.Combine(root, "evilout"), null, log.Add, null, default);
Check(ev.Failed == 1 && !File.Exists(Path.Combine(root, "escape.txt")), "zip entries climbing out of the target are refused");
try { Engine.Restore(r3.Snapshot, Path.Combine(dst, "x"), null, log.Add, null, default); Check(false, "restore into backup folder refused"); }
catch (InvalidOperationException) { Check(true, "restore into the backup folder is refused"); }

try { Engine.Run(new RunOptions(new[] { src }, Path.Combine(src, "bk")), log.Add, null, default); Check(false, "overlap refused"); }
catch (InvalidOperationException) { Check(true, "destination inside a source is refused"); }

Check(Engine.RelPath(@"D:\") == "D" && Engine.RelPath(@"\\nas\share\x") == @"UNC\nas\share\x", "path mapping");

// ---- one backup looked through folder by folder, one folder of it restored, the backup a run made ----
{
    var bsrc = Path.Combine(root, "browse");
    foreach (var (folder, file) in new[] { ("", "top.txt"), ("docs", "a.txt"), (@"docs\old", "b.txt"), ("docs2", "c.txt"), ("pics", "p.txt") })
    {
        Directory.CreateDirectory(Path.Combine(bsrc, folder));
        File.WriteAllText(Path.Combine(bsrc, folder, file), "x");
    }
    var brel = Engine.RelPath(bsrc);
    foreach (var (zip, kind) in new[] { ((CompressionLevel?)null, "a backup of folders"), (CompressionLevel.Fastest, "an archive") })
    {
        var run = Backup(new RunOptions(new[] { bsrc }, Path.Combine(root, "browse-dst-" + kind.Length)) { Zip = zip });
        var top = Engine.List(run.Snapshot, "", null);
        var here = Engine.List(run.Snapshot, brel, null);
        Check(top.Count == 1 && top[0].Dir && top[0].V.Rel == brel.Split('\\')[0]
              && here.Select(x => (x.V.Name, x.Dir)).SequenceEqual(new[] { ("docs", true), ("docs2", true), ("pics", true), ("top.txt", false) })
              && here[3].V.Size == 1 && here[0].V.Rel == brel + @"\docs",
              $"{kind} is listed one folder at a time, folders first");
        Check(top[0].Sub && here.Select(x => x.Sub).SequenceEqual(new[] { true, false, false, false }), $"{kind} tells the folders that have folders of their own");
        var one = Path.Combine(root, "one-folder-" + kind.Length);
        var part = Engine.Restore(run.Snapshot, one, null, log.Add, null, default, brel + @"\docs");
        Check(part.Copied == 2 && part.Failed == 0 && File.Exists(Path.Combine(one, brel, "docs", "old", "b.txt"))
              && Directory.GetFileSystemEntries(Path.Combine(one, brel)).Length == 1,
              $"one folder of {kind} is restored alone with what is under it, not its neighbours");
    }
    var began = new DateTime(2026, 12, 31, 14, 0, 5).AddMilliseconds(300);
    var made = new[] { @"D:\b\2026-12-31_135900", @"D:\b\2026-12-31_140005.bkl", @"D:\b\2026-12-31_140200.bkl" };
    Check(Engine.BackupOf(made, began, 60) == made[1] && Engine.BackupOf(made, began.AddSeconds(100), 30) == made[2]
          && Engine.BackupOf(made, began.AddSeconds(-30), 20) == null && Engine.BackupOf(made, began.AddSeconds(2), 60) == null,
          "a run's backup is the one named while it went: the same second counts, an earlier or a later one doesn't");
}

// ---- a single file as a source ----
var lone = Path.Combine(root, "lone", "notes.txt");
Directory.CreateDirectory(Path.GetDirectoryName(lone)!);
File.WriteAllText(lone, "just this");
File.WriteAllText(Path.Combine(root, "lone", "neighbour.txt"), "not asked for");
var loneDst = Path.Combine(root, "dst-file");
var f1 = Backup(new RunOptions(new[] { lone }, loneDst));
Check(f1.Copied == 1 && f1.Failed == 0 && File.ReadAllText(Path.Combine(f1.Snapshot, Engine.RelPath(lone))) == "just this", "a single file is backed up");
Check(Directory.GetFiles(Path.GetDirectoryName(Path.Combine(f1.Snapshot, Engine.RelPath(lone)))!).Length == 1, "and nothing else from its folder");
var f2 = Backup(new RunOptions(new[] { lone }, loneDst));
Check(f2.Copied == 0 && f2.Linked == 1, "unchanged, the file is linked to the previous backup");
var f3 = Backup(new RunOptions(new[] { lone, Path.Combine(src, "sub") }, Path.Combine(root, "dst-file-zip")) { Zip = CompressionLevel.Fastest, Exclude = Engine.ParsePatterns("*.txt") });
using (var both = ZipFile.OpenRead(f3.Snapshot))
    Check(both.GetEntry(Engine.RelPath(lone).Replace('\\', '/')) != null && both.Entries.Count(e => e.Name.EndsWith(".txt")) == 1,
        "in a zip beside a folder, and kept although the folder's exclusions name it");
Engine.Restore(f1.Snapshot, Path.Combine(root, "restored-file"), null, log.Add, null, default);
Check(File.ReadAllText(Path.Combine(root, "restored-file", Engine.RelPath(lone))) == "just this", "and restored");

// ---- jobs from sister apps (--job-from) and Shelf's save folders ----
string J(object o) => System.Text.Json.JsonSerializer.Serialize(o);
var missing = Path.Combine(root, "no-such-save");
var spec = Ecosystem.ReadSpec(J(new { id = "shelf-saves", name = "Game saves (Shelf)", sources = new[] { src, lone, missing, "relative\\x", src } }));
Check(spec is { Id: "shelf-saves", Name: "Game saves (Shelf)" } && spec.Sources.SequenceEqual(new[] { src, lone }), "a job request keeps only full paths that exist, each once");
Check(Ecosystem.ReadSpec(Ecosystem.Line(spec!)) is { Id: "shelf-saves" } again && again.Sources.Count == 2, "and survives the one-line handoff to a running instance");
Check(Ecosystem.ReadSpec(J(new { name = "x", sources = new[] { missing } })) == null, "a request naming nothing that exists is ignored");
Check(Ecosystem.ReadSpec(J(new { id = "..\\evil", sources = new[] { src } })) == null && Ecosystem.ReadSpec("not json") == null && Ecosystem.ReadSpec("[1]") == null,
    "an odd id or a file that is not a job is ignored");
var shelf = J(new { schema = 1, updated = "2026-10-15T09:00:00Z", games = new object[] {
    new { id = "a", name = "A", saves = new[] { src, missing } }, new { id = "b", name = "B", saves = new[] { lone, src } }, new { id = "c", name = "C" }, 5 } });
Check(Ecosystem.ShelfSaves(shelf) is { } saves && saves.SequenceEqual(new[] { src, lone }), "Shelf's save folders: every game's existing saves, once");
Check(Ecosystem.ShelfSaves(J(new { schema = 2, games = new[] { new { saves = new[] { src } } } })) == null && Ecosystem.ShelfSaves("{") == null
    && Ecosystem.ShelfSaves(J(new { schema = 1, games = "x" })) == null && Ecosystem.ShelfSaves(J(new { schema = 1, games = new[] { new { saves = new[] { missing } } } })) == null,
    "a Shelf file with another schema, garbage or no existing saves changes nothing");

// ---- the job Stash made follows Stash's backup folder (data\stash.items.json), only while Stash is installed ----
var eco = Path.Combine(root, "eco");
Directory.CreateDirectory(Path.Combine(eco, "apps"));
Directory.CreateDirectory(Path.Combine(eco, "data"));
var stashExe = Path.Combine(root, "Stash.exe");
File.WriteAllText(stashExe, "");
var stashDest = Path.Combine(root, "stash-moved");
Directory.CreateDirectory(stashDest);
void Card(object o) => File.WriteAllText(Path.Combine(eco, "apps", "stash.json"), J(o));
void Items(string text) => File.WriteAllText(Path.Combine(eco, "data", "stash.items.json"), text);
List<string> Src() => new() { src };
bool Kept(string id) { var s = Src(); return !Ecosystem.FollowStash(id, s, eco) && s.SequenceEqual(new[] { src }); }
Card(new { schema = 1, id = "stash", exe = stashExe });
Items("\uFEFF" + J(new { schema = 1, updated = "2026-10-20T09:00:00Z", folder = stashDest, items = new[] { new { name = "x.zip" } } })); // PowerShell writes a BOM
var sj = Src();
Check(Ecosystem.FollowStash(Ecosystem.StashJobId, sj, eco) && sj.SequenceEqual(new[] { stashDest }) && !Ecosystem.FollowStash(Ecosystem.StashJobId, sj, eco),
    "Stash's job: a moved backup folder replaces its sources (file with a BOM), and only once");
Check(Kept("other") && Kept(Ecosystem.ShelfJobId), "a job with another id is left alone");
Card(new { schema = 1, id = "stash", exe = Path.Combine(root, "gone.exe") });
Check(Kept(Ecosystem.StashJobId), "Stash's card naming an exe that is gone changes nothing");
Card(new { schema = 1, id = "stash", exe = @"\\localhost\c$\Windows\notepad.exe" });
Check(Kept(Ecosystem.StashJobId), "nor a card whose exe is on a network share");
Card(new { schema = 2, id = "stash", exe = stashExe });
Check(Kept(Ecosystem.StashJobId), "nor a schema 2 card");
File.Delete(Path.Combine(eco, "apps", "stash.json"));
Check(Kept(Ecosystem.StashJobId), "nor no card at all");
Card(new { schema = 1, id = "stash", exe = stashExe });
foreach (var (bad, why) in new[] {
    (J(new { schema = 2, folder = stashDest }), "schema 2"), (J(new { schema = "1", folder = stashDest }), "schema as text"), (J(new { schema = 1.5, folder = stashDest }), "schema 1.5"),
    (J(new { schema = 1, folder = 5 }), "folder as a number"), (J(new { schema = 1 }), "no folder"),
    (J(new { schema = 1, folder = @"\\server\share\Stash" }), "a UNC folder"), (J(new { schema = 1, folder = @"\\?\C:\Windows" }), "a device path"),
    (J(new { schema = 1, folder = "relative\\Stash" }), "a relative folder"), (J(new { schema = 1, folder = Path.Combine(root, "no-such-folder") }), "a missing folder"),
    (J(new { schema = 1, folder = lone }), "a file, not a folder"), ("{\"schema\":1,\"folder\":", "cut-off JSON"), ("[1,2]", "an array"), ("", "an empty file") })
{
    Items(bad);
    Check(Kept(Ecosystem.StashJobId), $"Stash's file with {why} changes nothing");
}
Items(J(new { schema = 1, folder = stashDest, pad = new string('x', 1 << 20) }));
Check(Kept(Ecosystem.StashJobId), "nor one over 1 MB");
File.Delete(Path.Combine(eco, "data", "stash.items.json"));
Check(Kept(Ecosystem.StashJobId), "nor no file at all");

// ---- 1.5.0: when a job runs by itself (Schedule.Next) ----
{
    DateTime T(string s) => DateTime.ParseExact(s, "yyyy-MM-dd HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture);
    DateTime? N(int hours, string at, DayOfWeek day, string? last, string since) =>
        Schedule.Next(hours, (int)TimeSpan.Parse(at).TotalMinutes, day, last == null ? null : T(last), T(since));
    const DayOfWeek Mon = DayOfWeek.Monday;
    Check(N(0, "12:00", Mon, "2026-10-20 12:00:00", "2026-10-01 00:00:00") == null, "schedule: manual never comes due");
    Check(N(1, "12:00", Mon, "2026-10-21 10:00:00", "2026-10-01 00:00:00") == T("2026-10-21 11:00:00")
          && N(6, "12:00", Mon, "2026-10-21 10:00:00", "2026-10-01 00:00:00") == T("2026-10-21 16:00:00"), "hourly and every 6 h: that long after the last run, as before");
    // the 1.4.0 bug: a job that never ran was due at once, so it started as soon as it had folders and a destination
    Check(N(1, "12:00", Mon, null, "2026-10-21 09:30:00") == T("2026-10-21 10:30:00"), "a new hourly job waits an hour from its setup");
    Check(N(24, "12:00", Mon, null, "2026-10-21 13:00:00") == T("2026-10-22 12:00:00"), "a new daily job set up after its time waits for tomorrow");
    Check(N(24, "12:00", Mon, null, "2026-10-21 11:00:00") == T("2026-10-21 12:00:00"), "and set up before it runs today at that time");
    Check(N(168, "09:00", DayOfWeek.Wednesday, null, "2026-10-21 08:00:00") == T("2026-10-21 09:00:00")
          && N(168, "09:00", DayOfWeek.Wednesday, null, "2026-10-21 10:00:00") == T("2026-10-28 09:00:00")
          && N(168, "09:00", Mon, null, "2026-10-21 10:00:00") == T("2026-10-26 09:00:00"), "weekly: the next such day at that time, today if still ahead");
    Check(N(24, "12:00", Mon, "2026-10-20 12:00:20", "2026-10-01 00:00:00") == T("2026-10-21 12:00:00"), "daily: the day after the last run, at its time");
    Check(N(24, "12:00", Mon, "2026-10-21 11:00:00", "2026-10-01 00:00:00") == T("2026-10-21 12:00:00"), "a run by hand before the time doesn't move it");
    Check(N(24, "12:00", Mon, "2026-10-20 12:00:20", "2026-10-21 09:00:00") == T("2026-10-21 12:00:00")
          && N(24, "08:00", Mon, "2026-10-20 08:00:20", "2026-10-21 09:00:00") == T("2026-10-22 08:00:00"),
          "a time changed today: still today if ahead, else tomorrow, never at once");
    Check(N(24, "12:00", Mon, "2026-10-19 12:00:20", "2026-10-21 14:00:00") == T("2026-10-22 12:00:00")
          && N(1, "12:00", Mon, "2026-10-19 12:00:20", "2026-10-21 14:00:00") == T("2026-10-21 15:00:00"),
          "an overdue backup skipped or cancelled is dropped: the next one is at its usual time");
    // the PC off or asleep through the time: due at the next check, once
    var missed = N(24, "12:00", Mon, "2026-10-17 12:00:30", "2026-10-01 00:00:00")!.Value;
    var woke = T("2026-10-21 08:00:00");
    Check(missed == T("2026-10-18 12:00:00") && woke >= missed && N(24, "12:00", Mon, "2026-10-21 08:00:05", "2026-10-01 00:00:00") == T("2026-10-21 12:00:00"),
          "PC asleep for days: one catch-up run on waking, then the usual time");
    var weekMissed = N(168, "20:00", DayOfWeek.Friday, "2026-10-02 20:00:10", "2026-10-01 00:00:00")!.Value;
    Check(weekMissed == T("2026-10-09 20:00:00") && N(168, "20:00", DayOfWeek.Friday, "2026-10-21 08:00:05", "2026-10-01 00:00:00") == T("2026-10-23 20:00:00"),
          "weekly missed twice: one catch-up, then the next Friday");
    Check(N(24, "23:30", Mon, "2026-10-31 23:30:05", "2026-10-01 00:00:00") == T("2026-11-01 23:30:00")
          && N(24, "00:15", Mon, "2026-02-28 23:59:00", "2026-01-01 00:00:00") == T("2026-03-01 00:15:00")
          && N(168, "09:00", Mon, "2026-02-27 09:00:00", "2026-01-01 00:00:00") == T("2026-03-02 09:00:00")
          && N(168, "09:00", DayOfWeek.Thursday, "2026-12-31 10:00:00", "2026-01-01 00:00:00") == T("2027-01-07 09:00:00"),
          "end of month, end of February, end of year");
    // DST in Romania (GTB Standard Time): 28 Mar 2027 03:00 -> 04:00; 25 Oct 2026 04:00 -> 03:00
    var ro = TimeZoneInfo.FindSystemTimeZoneById("GTB Standard Time");
    var spring = N(24, "03:30", Mon, "2027-03-27 03:30:10", "2027-01-01 00:00:00")!.Value;
    Check(spring == T("2027-03-28 03:30:00") && ro.IsInvalidTime(spring) && T("2027-03-28 04:00:00") >= spring,
          "DST spring: a time that doesn't exist that day runs when the clock jumps past it");
    var autumn = N(24, "03:30", Mon, "2026-10-25 03:30:10", "2026-01-01 00:00:00")!.Value;
    Check(ro.IsAmbiguousTime(T("2026-10-25 03:30:00")) && autumn == T("2026-10-26 03:30:00"),
          "DST autumn: a time that comes twice runs once (the second 03:30 is before the next time)");
    Check(N(24, "12:00", Mon, "2026-03-28 12:00:10", "2026-01-01 00:00:00") == T("2026-03-29 12:00:00"), "a DST day is still one run a day at its time");
}
// ---- 1.5.0: settings from 1.4.0 ----
{
    var upgraded = new DateTime(2026, 10, 21, 8, 0, 0);
    var old = """
    {
      "Jobs": [
        { "Id": "a", "Name": "Daily", "Sources": ["C:\\x"], "Destination": "E:\\B", "IntervalHours": 24, "LastRun": "2026-10-19T21:15:42.123+03:00", "LastResult": "ok" },
        { "Id": "b", "Name": "Weekly", "Sources": ["C:\\x"], "Destination": "E:\\B", "IntervalHours": 168, "LastRun": "2026-10-14T08:00:05" },
        { "Id": "c", "Name": "Hourly", "Sources": ["C:\\x"], "Destination": "E:\\B", "IntervalHours": 1, "LastRun": "2026-10-21T07:20:00" },
        { "Id": "d", "Name": "Never ran", "Sources": ["C:\\x"], "Destination": "E:\\B", "IntervalHours": 24, "LastRun": null }
      ],
      "LastSeenVersion": "1.4.0"
    }
    """;
    var s = Store.Parse(old, upgraded)!;
    var (a, wk, h, d) = (s.Jobs[0], s.Jobs[1], s.Jobs[2], s.Jobs[3]);
    DateTime? Next(Job j) => Schedule.Next(j.IntervalHours, j.At, j.Day, j.LastRun, j.Since);
    var lastA = a.LastRun!.Value; // read in local time, as 1.4.0 saved and compared it
    Check(s.TimedSchedules && a.At == lastA.Hour * 60 + lastA.Minute && a.Day == lastA.DayOfWeek
          && Next(a) == lastA.Date.AddDays(1).AddMinutes(a.At), "1.4.0 daily job: its last run's time, so it comes due when 1.4.0 would have run it");
    Check(wk.Day == DayOfWeek.Wednesday && wk.At == 8 * 60 && Next(wk) == new DateTime(2026, 10, 21, 8, 0, 0) && upgraded >= Next(wk),
          "1.4.0 weekly job a week old: due at once, as in 1.4.0 (catch-up kept)");
    Check(Next(h) == new DateTime(2026, 10, 21, 8, 20, 0), "1.4.0 hourly job: an hour after its last run, unchanged");
    Check(d.Since == upgraded && d.At == 12 * 60 && Next(d) == new DateTime(2026, 10, 21, 12, 0, 0) && !(upgraded >= Next(d)),
          "1.4.0 job that never ran: waits for its time (12:00), no run on upgrade");
    var reread = Store.Parse(System.Text.Json.JsonSerializer.Serialize(s), upgraded.AddDays(3))!;
    Check(reread.Jobs[0].At == a.At && reread.Jobs[3].Since == upgraded, "a 1.5.0 file is read as saved, not migrated again");
    var odd = Store.Parse("""{ "TimedSchedules": true, "Jobs": [ { "At": 5000, "Day": 9, "Since": "2099-01-01T00:00:00" } ] }""", upgraded)!.Jobs[0];
    Check(odd.At == 12 * 60 && odd.Day == DayOfWeek.Monday && odd.Since == upgraded, "a hand-edited time, day or future date falls back to sane values");
    Check(Store.Parse("null", upgraded) == null, "an empty settings file is no settings");
}
// ---- the first start after an update is told apart, once ----
{
    var s = new AppSettings { LastSeenVersion = "1.0.0" };
    Check(s.JustUpdated("1.1.0") && !s.JustUpdated("1.1.0") && s.JustUpdated("1.2.0"), "after an update: told once, also for settings from before RanVersion");
    Check(!new AppSettings().JustUpdated("1.1.0"), "a first install is not an update");
    Check(Store.Parse("{}", DateTime.Now)!.AutoUpdate && !Store.Parse("""{ "AutoUpdate": false }""", DateTime.Now)!.AutoUpdate,
          "update checks: on for settings from before the choice, off stays off");
}
// ---- the tray icon's tooltip, one case for each thing it can say ----
{
    var today = new DateTime(2026, 12, 25, 14, 0, 0);
    Job Made(string name, string result = "3 copied (1 KB), 9 unchanged", bool ran = true) => new()
    {
        Name = name, Sources = { @"C:\x" }, Destination = @"E:\B", Since = today.AddDays(-9),
        LastRun = ran ? today.AddHours(-2).AddMinutes(5) : null, LastAttempt = ran ? today.AddHours(-2).AddMinutes(5) : null, LastResult = result,
    };
    void Tip(string what, string expected, Job[] jobs, bool away = false, bool unplug = false)
    {
        string D(int day, int h, int m) => Times.Show(new DateTime(2026, 12, day, h, m, 0)); // month names follow Windows' language
        expected = expected.Replace("{last}", D(25, 12, 5)).Replace("{next}", D(26, 12, 0)).Replace("{retry}", D(25, 14, 30));
        var said = TrayTip.Text(jobs, today, j => Engine.Problem(j.Sources, j.Destination), _ => away, _ => unplug);
        Check(said == expected, $"tray, {what}: {said.Replace("\n", " | ")}");
    }
    Job With(Job j, Action<Job> change) { change(j); return j; }
    const string none = "";
    Tip("one good backup", "Last backup successful\n{last}\nNext {next}", [Made("A")]);
    Tip("good, on a stick", "Last backup successful\n{last}\nNext {next}\nSafe to unplug the drive", [Made("A")], unplug: true);
    Tip("several, all good", "All backups successful\nB, {last}\nNext A, {next}", [With(Made("A"), j => j.LastAttempt = today.AddHours(-3)), Made("B")]);
    Tip("several, one never ran", "Last backup successful\nA, {last}\nNext A, {next}", [Made("A"), With(Made("B", none, false), j => j.IntervalHours = 0)]);
    Tip("a job being set up is no news", "Last backup successful\nA, {last}\nNext A, {next}", [Made("A"), new Job()]);
    Tip("nothing set up", "No backup set up yet", [new Job()]);
    Tip("never ran", "No backup made yet\nNext {next}", [With(Made("A", none, false), j => j.Since = today)]);
    Tip("manual only", "Last backup successful\n{last}\nNext only when you start it", [With(Made("A"), j => j.IntervalHours = 0)]);
    Tip("on changes", "Last backup successful\n{last}\nNext on changes", [With(Made("A"), j => (j.IntervalHours, j.RealTime) = (0, true))]);
    Tip("scheduled and on changes", "Last backup successful\n{last}\nNext {next}, or on changes", [With(Made("A"), j => j.RealTime = true)]);
    Tip("due now", "Last backup successful\n{last}\nNext within a minute", [With(Made("A"), j => j.IntervalHours = 1)]);
    Tip("due, its drive expected to be away", "Last backup successful\n{last}\nNext when the drive is plugged in", [With(Made("A"), j => (j.IntervalHours, j.OnDriveConnected) = (1, true))], away: true);
    Tip("due, drive away", "Waiting for its drive\nE:\\ isn't connected. The backup runs when it's back.", [With(Made("A"), j => j.IntervalHours = 1)], away: true);
    Tip("drive away, not due yet", "Last backup successful\n{last}\nNext {next}", [Made("A")], away: true);
    Tip("failed", "Last backup failed\nNext try {retry}\nthe backup drive is full", [With(Made("A", "Failed: the backup drive is full"), j => (j.IntervalHours, j.RetryAfter) = (1, today.AddMinutes(30)))]);
    Tip("failed, manual only", "Last backup failed\nno access", [With(Made("A", "Failed: no access"), j => j.IntervalHours = 0)]);
    Tip("one of several failed", "B: last backup failed\nNext try {next}\nno access", [Made("A"), Made("B", "Failed: no access")]);
    Tip("two need a look", "2 backups need a look\nB: last backup failed\nC: last backup done, 3 skipped (see Log file)", [Made("A"), Made("B", "Failed: no access"), Made("C", "5 copied (1 KB), 9 unchanged, 3 skipped (see Log file)")]);
    Tip("files skipped", "Last backup done, 3 skipped (see Log file)\n{last}\nNext {next}", [Made("A", "5 copied (1 KB), 9 unchanged, 3 skipped (see Log file)")]);
    Tip("cancelled", "Last backup cancelled\nLast good one {last}\nNext {next}", [Made("A", "Cancelled")]);
    Tip("the first one cancelled", "Last backup cancelled\nNext {next}", [With(Made("A", "Cancelled", false), j => j.Since = today)]);
    Tip("can't run", "Can't run\nChoose where the backups go.", [With(Made("A"), j => j.Destination = "")]);
}
// ---- 1.10.7: times as Windows shows them, typed in either form ----
{
    var mine = System.Globalization.CultureInfo.CurrentCulture;
    void In(string name, Action check)
    {
        System.Globalization.CultureInfo.CurrentCulture = new(name, useUserOverride: false);
        try { check(); } finally { System.Globalization.CultureInfo.CurrentCulture = mine; }
    }
    var at = new DateTime(2026, 12, 25, 14, 5, 9);
    string Plain(string s) => s.Replace('\u202f', ' '); // the space some ICU versions put before PM
    In("en-US", () => Check(Plain(Times.Show(at)) == "12/25/2026, 2:05 PM" && Plain(Times.Show(at, "T")) == "12/25/2026, 2:05:09 PM", "times: 12/25/2026, 2:05 PM in the US"));
    In("en-GB", () => Check(Times.Show(at) == "25/12/2026, 14:05", "times: 25/12/2026, 14:05 in the UK"));
    In("ro-RO", () => Check(Times.Show(at) == "25.12.2026, 14:05" && Times.Clock(65) is "01:05" or "1:05", "times: 14:05 where it uses a 24-hour one"));
    foreach (var name in new[] { "en-US", "ro-RO" })
        In(name, () => Check(new[] { ("9:30 PM", 1290), ("9:30pm", 1290), (" 9 pm ", 1260), ("9PM", 1260), ("21:30", 1290), ("21", 1260), ("9:05", 545), ("09:05", 545), ("0", 0), ("12 AM", 0), ("12:15 pm", 735) }
            .All(c => Times.Minutes(c.Item1) == c.Item2) && new[] { "", "24", "25:00", "13 PM", "9:60", "noon" }.All(c => Times.Minutes(c) == null), $"times: typed either way in {name}, nonsense refused"));
    // 1.13.0: AM and PM are buttons on a 12-hour clock
    In("ro-RO", () => Check(!Times.TwelveHour && Times.Minutes("9:30") == 570, "times: no AM and PM on a 24-hour clock"));
    In("en-US", () => Check(Times.TwelveHour && Times.Clock(660) == "11:00" && Times.Clock(1380) == "11:00" && Times.Clock(0) == "12:00"
        && new[] { ("9:30", true, 1290), ("9:30", false, 570), ("12:15", false, 15), ("12:15", true, 735), ("9:30 AM", true, 570), ("9pm", false, 1260), ("21:30", false, 1290), ("0:30", true, 30) }
            .All(c => Times.Minutes(c.Item1, c.Item2) == c.Item3), "times: a time typed alone keeps the AM or PM chosen, one typed with it or in 24 hours wins"));
    var lost = System.Globalization.CultureInfo.GetCultures(System.Globalization.CultureTypes.SpecificCultures).Where(c =>
    {
        var ok = true;
        In(c.Name, () => ok = new[] { "", "12", "24" }.All(clock =>
        {
            Times.Use("", clock);
            return (clock == "" || Times.TwelveHour == (clock == "12")) && new[] { 0, 65, 720, 1290 }.All(m => Times.Minutes(Times.Clock(m), Times.TwelveHour ? m >= 720 : null) == m);
        }));
        Times.Use("", "");
        return !ok;
    }).Select(c => c.Name).ToList();
    Check(lost.Count == 0, $"times: what the time box shows reads back the same in every region {string.Join(" ", lost)}");
}
// ---- dates and times in a format of the app's own, whatever Windows uses ----
foreach (var name in new[] { "en-US", "ro-RO", "ja-JP" })
{
    var mine = System.Globalization.CultureInfo.CurrentCulture;
    System.Globalization.CultureInfo.CurrentCulture = new(name, useUserOverride: false);
    var at = new DateTime(2026, 12, 5, 14, 5, 9);
    var windows = Times.Show(at);
    var shown = Times.Days.Take(4).Select(d => { Times.Use(d, "24"); return Times.Show(at, "T"); }).ToList();
    Times.Use("junk", "junk");
    var junk = Times.Show(at);
    Times.Use("dd/MM/yyyy", "");
    var half = Times.Show(at);
    Times.Use("", "");
    System.Globalization.CultureInfo.CurrentCulture = mine;
    Check(shown.SequenceEqual(["12/05/2026, 14:05:09", "05/12/2026, 14:05:09", "05.12.2026, 14:05:09", "2026-12-05, 14:05:09"]) && junk == windows
        && half == "05/12/2026" + windows[windows.IndexOf(',')..], $"times: the app's own format in {name}, and only the part that was chosen");
}
// ---- the light and the dark colours ----
{
    Dictionary<string, uint> Colours(string file) => System.Xml.Linq.XDocument.Load(Path.Combine(AppContext.BaseDirectory, file)).Root!.Elements().Where(e => e.Name.LocalName == "SolidColorBrush")
        .ToDictionary(e => e.Attributes().First(a => a.Name.LocalName == "Key").Value, e => Convert.ToUInt32(e.Attribute("Color")!.Value[1..].PadLeft(8, 'F'), 16));
    double Light(uint c)
    {
        double Part(int shift) { var v = (c >> shift & 255) / 255.0; return v <= 0.04045 ? v / 12.92 : Math.Pow((v + 0.055) / 1.055, 2.4); }
        return 0.2126 * Part(16) + 0.7152 * Part(8) + 0.0722 * Part(0);
    }
    var (dark, light) = (Colours("Theme.xaml"), Colours("Light.xaml"));
    Check(dark.Count > 0 && dark.Keys.Order().SequenceEqual(light.Keys.Order()), "colours: the light ones have every name of the dark ones");
    foreach (var (name, set) in new[] { ("dark", dark), ("light", light) })
    {
        double Contrast(string a, string b) { var (x, y) = (Light(set[a]), Light(set[b])); return (Math.Max(x, y) + 0.05) / (Math.Min(x, y) + 0.05); }
        var poor = new[] { "Text", "Body", "Dim", "Dimmer", "Warn" }.SelectMany(t => new[] { "Ground", "Card", "Menu" }.Select(b => (t, b))).Append(("OnAccent", "Accent")).Where(p => Contrast(p.Item1, p.Item2) < 4.5).ToList();
        Check(poor.Count == 0, $"colours: {name} texts can be read, 4.5 to 1 or better {string.Join(" ", poor)}");
    }
}
// ---- a backup drive whose volume id changed ----
{
    var dest = Path.Combine(root, "stick");
    Directory.CreateDirectory(Path.Combine(dest, "2026-12-25_104834"));
    var here = Drives.Volume(dest);
    Job Made(string volume, string last) => new() { Destination = dest, DestVolume = volume, LastBackup = last, OnDriveConnected = true };
    const string oldId = @"\\?\Volume{00000000-0000-0000-0000-000000000000}\";
    var known = Made(here, "");
    var moved = Made(oldId, "2026-12-25_104834");
    var other = Made(oldId, "2026-12-26_120000");
    var before = Made(oldId, "");
    Check(here != "" && !Drives.Missing(known) && !Drives.Missing(moved) && moved.DestVolume == here, "backup drive: known by its id, or by the job's last backup on it when the id changed");
    Check(Drives.Missing(other) && Drives.Missing(before) && other.DestVolume == oldId, "backup drive: another one under the known letter is not taken for it");
    Drives.Accept(before);
    Check(!Drives.Missing(before) && before.DestVolume == here, "backup drive: Back up now takes the one that is there");
    var off = new Job { Destination = @"B:\x", DestVolume = oldId, OnDriveConnected = true };
    Drives.Accept(off);
    Check(Drives.Missing(off) && off.DestVolume == oldId, "backup drive: not connected stays not connected");
}
// ---- the order of the job list ----
{
    Job Made(string name, int? day, int hours) => new() { Name = name, LastRun = day is int d ? new DateTime(2026, 12, d, 9, 0, 0) : null, Since = new DateTime(2026, 12, 1), IntervalHours = hours, At = 540 };
    var jobs = new List<Job> { Made("Backup 10", 20, 168), Made("backup 2", 24, 0), Made("New", null, 0), Made("Archive", 22, 24), Made("Backup 1", null, 0) };
    string Order(string by) { var list = jobs.ToList(); list.Sort(JobOrder.By(by, jobs)); return string.Join(", ", list.Select(j => j.Name)); }
    Check(Order("Newest") == "backup 2, Archive, Backup 10, New, Backup 1", "job list: the newest backup first, jobs never backed up last");
    Check(Order("Next") == "Backup 10, Archive, backup 2, New, Backup 1", "job list: the next backup first, manual jobs last");
    Check(Order("Name") == "Archive, Backup 1, backup 2, Backup 10, New", "job list: by name, 2 before 10");
    Check(Order("Added") == "Backup 10, backup 2, New, Archive, Backup 1" && Order("junk") == Order("Added"), "job list: as added");
}
// ---- 1.6.0: every app's data in %APPDATA%\ProtagonistLabs; the apps job backs up that folder alone ----
{
    var pr = Path.Combine(root, "preset");
    var roaming = Path.Combine(pr, "profile", "AppData", "Roaming");
    var programData = Path.Combine(pr, "programdata");
    var plRoot = Path.Combine(roaming, "ProtagonistLabs");
    var (fresh, freshExcl) = (new List<string> { plRoot }, Ecosystem.AppsExclude(plRoot));
    Check(fresh.SequenceEqual(new[] { plRoot }) && freshExcl.Count == 9, "the button's job: the shared folder alone, 9 cache patterns left out");

    // the job as 1.5.0 made it on the user's PC (23.10.2026), plus a folder and an exclusion the user added by hand
    var gb = Path.Combine(roaming, "game-browser");
    var mine = @"D:\My notes";
    var sources = new List<string> { plRoot }
        .Concat(new[] { "game-browser", "reel", "SteamRadar", "Lume", "Frostpane", "FileLabs", "ThunderbirdBackup", "SpaceScan", "AutoClicker", "Glaze" }.Select(f => Path.Combine(roaming, f)))
        .Append(Path.Combine(programData, "Sysoptimizer")).Append(Path.Combine(roaming, "BackupLabs")).Append(mine).ToList();
    var excl = new List<string> { Path.Combine(gb, "covers"), Path.Combine(gb, "Cache"), Path.Combine(roaming, "Lume", "icons"), "*.tmp" };
    Check(Ecosystem.MoveAppsJob(sources, excl, plRoot, roaming, programData) && sources.SequenceEqual(new[] { plRoot, mine }),
          "the apps job: old per-app folders out, the shared folder first, a folder the user added stays");
    Check(excl[0] == "*.tmp" && excl.Skip(1).SequenceEqual(Ecosystem.AppsExclude(plRoot)), "its old caches' exclusions give way to the new ones; the user's own stays");
    Check(!Ecosystem.MoveAppsJob(sources, excl, plRoot, roaming, programData) && sources.Count == 2 && excl.Count == 10, "a second start changes nothing");
    var edited = new List<string> { mine };
    Check(!Ecosystem.MoveAppsJob(edited, new List<string>(), plRoot, roaming, programData) && edited.SequenceEqual(new[] { mine }),
          "a job the user later trimmed to their own folder is left alone");
    var inside = new List<string> { Path.Combine(roaming, "reel"), Path.Combine(plRoot, "Shelf") + "\\", Path.Combine(roaming, "game-browser-old") };
    Check(Ecosystem.MoveAppsJob(inside, new List<string>(), plRoot, roaming, programData) && inside.SequenceEqual(new[] { plRoot, Path.Combine(roaming, "game-browser-old") }),
          "a folder inside the shared one would be backed up twice: out; a sibling whose name starts like an old folder stays");

    // the patterns do what they say, on a synthetic shared folder after every app moved in
    void Fill(string dir, int kb) { Directory.CreateDirectory(dir); File.WriteAllBytes(Path.Combine(dir, "f.bin"), new byte[kb * 1024]); }
    var shelfDir = Path.Combine(plRoot, "Shelf");
    Fill(shelfDir, 64); Fill(Path.Combine(shelfDir, "save-backups"), 512);
    Fill(Path.Combine(shelfDir, "covers"), 3000); Fill(Path.Combine(shelfDir, "trailers"), 9000); Fill(Path.Combine(shelfDir, "Cache"), 1500); Fill(Path.Combine(shelfDir, "GPUCache"), 100);
    Fill(Path.Combine(plRoot, "Reel", "Code Cache"), 700); Fill(Path.Combine(plRoot, "Reel", "posters"), 50);
    Fill(Path.Combine(plRoot, "Lume", "icons"), 300); Fill(Path.Combine(plRoot, "Backup Labs"), 10); Fill(Path.Combine(plRoot, "apps"), 1);
    // Shelf's 2026-10 layout (Shelf Beta first): art in Game Data, Chromium's files a level down in Browser
    var beta = Path.Combine(plRoot, "Shelf Beta");
    Fill(Path.Combine(beta, "Game Data", "covers"), 200); Fill(Path.Combine(beta, "Game Data", "trailers"), 400); Fill(Path.Combine(beta, "Library"), 5);
    Fill(Path.Combine(beta, "Browser"), 2); Fill(Path.Combine(beta, "Browser", "Cache"), 1500); Fill(Path.Combine(beta, "Browser", "GPUCache"), 100);
    Fill(Path.Combine(shelfDir, "Browser", "Code Cache"), 700);
    var with = Engine.Run(new RunOptions(fresh, Path.Combine(pr, "dst-with")) { Exclude = freshExcl }, log.Add, null, default);
    var without = Engine.Run(new RunOptions(fresh, Path.Combine(pr, "dst-without")), log.Add, null, default);
    Console.WriteLine($"     synthetic shared folder: {Engine.Size(without.BytesCopied)} in full, {Engine.Size(with.BytesCopied)} with the caches left out ({with.Copied} files)");
    string In(string p) => Path.Combine(with.Snapshot, Engine.RelPath(p), "f.bin");
    Check(with.Failed == 0 && File.Exists(In(Path.Combine(shelfDir, "save-backups"))) && File.Exists(In(Path.Combine(plRoot, "Reel", "posters"))) && File.Exists(In(Path.Combine(plRoot, "Backup Labs")))
          && !File.Exists(In(Path.Combine(shelfDir, "Cache"))) && !File.Exists(In(Path.Combine(plRoot, "Reel", "Code Cache"))) && !File.Exists(In(Path.Combine(plRoot, "Lume", "icons"))),
          "the job backs up every app's settings and saves, not the caches");
    Check(File.Exists(In(Path.Combine(shelfDir, "covers"))) && File.Exists(In(Path.Combine(shelfDir, "trailers")))
          && File.Exists(In(Path.Combine(beta, "Game Data", "covers"))) && File.Exists(In(Path.Combine(beta, "Game Data", "trailers"))),
          "1.6.3: Shelf's art is backed up, in the old layout and in Game Data");
    Check(File.Exists(In(Path.Combine(beta, "Library"))) && File.Exists(In(Path.Combine(beta, "Browser")))
          && !File.Exists(In(Path.Combine(beta, "Browser", "Cache"))) && !File.Exists(In(Path.Combine(beta, "Browser", "GPUCache"))) && !File.Exists(In(Path.Combine(shelfDir, "Browser", "Code Cache"))),
          @"Chromium's caches under Shelf\Browser and Shelf Beta\Browser stay out; the rest of Browser is in");

    // Backup Labs' own folder, moved once by a rename
    var oldData = Path.Combine(pr, "old", "BackupLabs");
    var newData = Path.Combine(pr, "new", "ProtagonistLabs", "Backup Labs");
    Fill(oldData, 1);
    Check(Ecosystem.DataFolder(oldData, newData) == newData && !Directory.Exists(oldData) && File.Exists(Path.Combine(newData, "f.bin")), "data folder: moved to the shared folder");
    Check(Ecosystem.DataFolder(oldData, newData) == newData && File.Exists(Path.Combine(newData, "f.bin")), "and a second start finds nothing to move");
    Fill(oldData, 2);
    Check(Ecosystem.DataFolder(oldData, newData) == newData && File.Exists(Path.Combine(oldData, "f.bin")) && new FileInfo(Path.Combine(newData, "f.bin")).Length == 1024
          && File.ReadAllText(Path.Combine(newData, "backup.log")).Contains("was left where it is"), "both holding data: nothing mixed, the old one stays, the log says so");
    Directory.Delete(newData, true);
    Directory.CreateDirectory(newData);
    Check(Ecosystem.DataFolder(oldData, newData) == newData && !Directory.Exists(oldData) && new FileInfo(Path.Combine(newData, "f.bin")).Length == 2048, "an empty new folder is taken over");
    Fill(oldData, 3);
    Directory.Delete(newData, true);
    using (new FileStream(Path.Combine(oldData, "f.bin"), FileMode.Open, FileAccess.Read, FileShare.None))
        Check(Ecosystem.DataFolder(oldData, newData) == oldData && File.Exists(Path.Combine(oldData, "f.bin")), "a file held open: this session uses the old folder, nothing half moved");
    Check(Ecosystem.DataFolder(oldData, newData) == newData && !Directory.Exists(oldData), "and the next start moves it");

    Check(Ecosystem.Uninstalled("{00000000-0000-0000-0000-000000000000}_is1") == null, "an app with no uninstall entry anywhere is not installed");
}

// ---- What's new: the notes built into the exe ----
{
    var heads = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "whatsnew.txt")).Where(l => l.StartsWith("## ")).Select(l => l[3..].Split(" | ")).ToList();
    Check(heads.Count > 10 && heads.All(h => h.Length == 3 && Version.TryParse(h[0], out _) && DateTime.TryParseExact(h[1], "yyyy-MM-dd", null, System.Globalization.DateTimeStyles.None, out _) && h[2].Trim() != ""),
          "What's new: every release reads as version | date | title");
    var csproj = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Backup.csproj"));
    Check(csproj.Contains($"<Version>{heads[0][0]}</Version>"), "What's new: the newest release is the version being built");
}

// ---- updates that install by themselves: what the task accepts ----
{
    var signed = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(), @"..\..\..\dotnet.exe"));
    var changed = Path.Combine(Path.GetTempPath(), $"bl-signed-{Guid.NewGuid():N}.exe");
    var own = Environment.ProcessPath!; // just built, not signed
    try
    {
        var altered = File.ReadAllBytes(signed);
        altered[altered.Length / 2] ^= 1;
        File.WriteAllBytes(changed, altered);
        Check(AutoInstall.Signer(signed)?.Contains("Microsoft") == true, "signature: a signed file names its signer");
        Check(AutoInstall.Signer(changed) == null, "signature: one byte changed after signing, refused");
        Check(AutoInstall.Signer(own) == null && AutoInstall.Signer(changed + ".none") == null, "signature: unsigned or missing, refused");
        Check(AutoInstall.Refused(changed, signed, new Version(0, 0, 1)) == "its installer has no valid signature", "update: a changed installer is refused");
        Check(AutoInstall.Refused(signed, own, new Version(0, 0, 1)) == "its installer is signed by someone else", "update: another signer is refused");
        Check(AutoInstall.Refused(signed, signed, new Version(0, 0, 1)) == "its installer is another program's", "update: the same signer's other program is refused");
        Check(AutoInstall.Unfit(changed) != null, "update: an exe outside Program Files can't be updated by the task");
        Check(AutoInstall.Refusal(new System.ComponentModel.Win32Exception(1223), "no") == "no" && AutoInstall.Refusal(new System.ComponentModel.Win32Exception(1260), "no").StartsWith("Windows didn't give permission. "), "update: Windows refusing without asking is a message, not a crash");
    }
    finally { File.Delete(changed); }
    System.Xml.Linq.XNamespace t = "http://schemas.microsoft.com/windows/2004/02/mit/task";
    var task = System.Xml.Linq.XDocument.Parse(AutoInstall.Definition(@"C:\Program Files\A & B\BackupLabs.exe"));
    Check(task.Descendants(t + "Command").Single().Value == @"C:\Program Files\A & B\BackupLabs.exe" && task.Descendants(t + "Arguments").Single().Value == "--update",
          "update task: runs this exe with --update, nothing else");
    Check(AutoInstall.Update() == 2, "update task: does nothing for anyone but SYSTEM");
}
// ---- a failed update check is a failure, never "nothing newer" ----
bool CheckFails(string feed)
{
    Updater.Feed = feed;
    try { Updater.Check(manual: true).GetAwaiter().GetResult(); return false; }
    catch (Exception e) when (Updater.Failed(e)) { return true; }
}
static string Serve(int status, string body)
{
    var probe = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    probe.Start(); int port = ((System.Net.IPEndPoint)probe.LocalEndpoint).Port; probe.Stop();
    var listener = new System.Net.HttpListener();
    listener.Prefixes.Add($"http://localhost:{port}/");
    listener.Start();
    _ = Task.Run(() =>
    {
        var c = listener.GetContext();
        c.Response.StatusCode = status;
        var bytes = System.Text.Encoding.UTF8.GetBytes(body);
        c.Response.ContentLength64 = bytes.Length;
        c.Response.OutputStream.Write(bytes);
        c.Response.Close(); // the listener is left to the process: stopping it here can cut the answer off
    });
    return $"http://localhost:{port}/";
}
Check(CheckFails("http://127.0.0.1:9/"), "update check: offline is a failure");
Check(CheckFails(Serve(403, "{\"message\":\"API rate limit exceeded\"}")), "update check: 403 (rate limit) is a failure");
Check(CheckFails(Serve(502, "")), "update check: 5xx is a failure");
Check(CheckFails(Serve(200, "<html>")), "update check: an unreadable answer is a failure");
Updater.Feed = Serve(200, "{\"tag_name\":\"v0.0.1\",\"body\":\"\",\"assets\":[{\"name\":\"BackupLabs-0.0.1-setup.exe\",\"browser_download_url\":\"x\",\"size\":1}]}");
Check(Updater.Check(manual: true).GetAwaiter().GetResult() == null, "update check: nothing newer is not a failure");

// ---- what SpaceScan reads: data\backuplabs.jobs.json ----
{
    var json = Ecosystem.JobsJson(new[] { new SharedJob("a1", "Photos", new() { @"D:\Photos" }, @"E:\Backups", "folders", "2026-10-17T08:00:00Z", "ok") }, new DateTime(2026, 10, 17, 9, 0, 0));
    using var doc = System.Text.Json.JsonDocument.Parse(json);
    var r = doc.RootElement;
    var j = r.GetProperty("jobs")[0];
    Check(r.GetProperty("schema").GetInt32() == 1 && r.GetProperty("updated").GetString() == "2026-10-17T09:00:00Z"
          && j.GetProperty("id").GetString() == "a1" && j.GetProperty("sources")[0].GetString() == @"D:\Photos"
          && j.GetProperty("destination").GetString() == @"E:\Backups" && j.GetProperty("lastRun").GetString() == "2026-10-17T08:00:00Z"
          && j.GetProperty("lastResult").GetString() == "ok", "the shared jobs file has the contract's shape (schema 1, camelCase, UTC times)");
    Check(Ecosystem.IsJobId("a1b2-c_3") && !Ecosystem.IsJobId("..\\x") && !Ecosystem.IsJobId("a\" --x"), "--show-job takes plain ids only");
}

// ---- disk cloning: the parts that need no administrator ----
Check(Clone.Crc32("123456789"u8) == 0xCBF43926, "CRC-32 matches the standard check value");
{
    var disk = CloneTests.MakeGpt(4096, (new Guid("ebd0a0a2-b9e5-4433-87c0-68b6b72699c7"), 2048, 2559), (new Guid("de94bba4-06d1-4d40-a16a-bfd50179d6ac"), 2560, 3071));
    var gpt = Clone.Gpt.Parse(disk[..(1 << 20 > disk.Length ? disk.Length : 1 << 20)], 512)!;
    Check(gpt != null && gpt.Parts().Count() == 2 && gpt.LastUsed == 3071, "a GPT table is read: two partitions, the last ending at sector 3071");
    Check(Clone.Needed(disk, 512, disk.Length) == (3071 + 1 + 32 + 1) * 512L, "the space a GPT disk needs ends with its backup table");
    var bigger = new byte[8192 * 512];
    disk.AsSpan(0, 34 * 512).CopyTo(bigger);
    gpt!.Move(1, 8192 - 33 - 512 - 1 - 7); // the recovery partition, to near the new end
    foreach (var (lba, data) in gpt.Relocated(8192, disk[..512])) data.CopyTo(bigger, lba * 512);
    Check(CloneTests.ValidGpt(bigger, 512, 8192, out var why), "fitted to a bigger disk, both GPT headers and tables check out" + (why == "" ? "" : $" ({why})"));
    var moved = Clone.Gpt.Parse(bigger[..(34 * 512)], 512)!.Parts().ToList();
    Check(moved[1].First == 8192 - 33 - 512 - 1 - 7 && moved[1].Last - moved[1].First == 511, "the moved partition keeps its length at its new place");
    var mbr = new byte[512];
    mbr[510] = 0x55; mbr[511] = 0xAA; mbr[446 + 4] = 0x0C;
    BitConverter.GetBytes(2048u).CopyTo(mbr, 446 + 8); BitConverter.GetBytes(10000u).CopyTo(mbr, 446 + 12);
    Check(Clone.Needed(mbr, 512, 1L << 30) == (2048 + 10000) * 512L, "an MBR card needs up to the end of its last partition");
}
var cloneDisks = Clone.Disks();
var system = cloneDisks.FirstOrDefault(d => d.System);
Check(system != null && system.Parts.Count > 0, "the disk list finds the disk Windows runs from, with its partitions");
if (system != null)
{
    var other = cloneDisks.FirstOrDefault(d => !d.System && !d.Boot);
    Check(Clone.Problem(new CloneRequest("ImageToDisk", -1, Path.Combine(root, "x.img"), system.Number, null, false, true, false, "", system.Id), cloneDisks) != null,
          "nothing is ever written to the disk Windows runs from");
    File.WriteAllBytes(Path.Combine(root, "x.img"), new byte[1 << 20]);
    Check(Clone.Problem(new CloneRequest("ImageToDisk", -1, Path.Combine(root, "x.img"), system.Number, null, false, true, false, "", system.Id), cloneDisks)!.Contains("Windows runs from"),
          "an image can't be written onto the system disk");
    Check(Clone.Problem(new CloneRequest("DiskToImage", system.Number, null, -1, Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, "x.img"), false, true, false, system.Id, ""), cloneDisks) != null,
          "an image isn't saved on the disk it copies");
    if (other != null)
        Check(Clone.Problem(new CloneRequest("DiskToDisk", other.Number, null, other.Number, null, false, true, false, other.Id, other.Id), cloneDisks) != null,
              "a disk isn't cloned onto itself");
}

// ---- 1.6.3: Shelf's art is backed up; the four exclusions 1.6.0 wrote leave the apps job once ----
{
    var shelfPl = Path.Combine(Ecosystem.Root, "Shelf");
    var art = new[] { "covers", "screenshots", "trailers", "thumbs" }.Select(n => Path.Combine(shelfPl, n)).ToList();
    var job162 = Ecosystem.AppsExclude(Ecosystem.Root).Concat(art).Append("*.tmp").Append(Path.Combine(shelfPl, "Game Data", "trailers")).ToList();
    var settings = new AppSettings { TimedSchedules = true, Jobs = { new Job { Id = Ecosystem.AppsJobId, Name = "Protagonist Labs apps", Sources = { Ecosystem.Root }, Exclude = job162 } } };
    Directory.CreateDirectory(Store.DataDir);
    Store.Save(settings);
    var after = Store.Load();
    var appsEx = after.Jobs.Single(j => j.Id == Ecosystem.AppsJobId).Exclude;
    Check(after.ShelfArtKept && !appsEx.Any(art.Contains) && appsEx.SequenceEqual(Ecosystem.AppsExclude(Ecosystem.Root).Append("*.tmp").Append(Path.Combine(shelfPl, "Game Data", "trailers"))),
          "a 1.6.2 apps job: its four Shelf art exclusions go, the user's own stay");
    Check(!Ecosystem.KeepShelfArt(new List<string> { art[0].ToUpperInvariant(), art[1] + "\\", Path.Combine(Ecosystem.Root, "Shelf Beta", "covers") }, Ecosystem.Root),
          "only the exact paths Backup Labs wrote: a user's look-alike stays");
    after.Jobs[0].Exclude.Add(art[0]);
    Store.Save(after);
    Check(Store.Load().Jobs[0].Exclude.Contains(art[0]), "done once: the same path added back by hand later stays");
}

// ---- Homeport: the newest backup of each app fetched once, nothing half-fetched kept, nothing written outside the folder ----
{
    using var web = new System.Net.HttpListener();
    var port = new Random().Next(20000, 60000);
    web.Prefixes.Add($"http://127.0.0.1:{port}/");
    web.Start();
    string files = "", sentBytes = "first", key = "hpb_x";
    int sent = 0;
    _ = Task.Run(async () =>
    {
        while (web.IsListening)
        {
            System.Net.HttpListenerContext x;
            try { x = await web.GetContextAsync(); } catch { return; }
            var path = x.Request.Url!.AbsolutePath;
            var auth = x.Request.Headers["Authorization"];
            var (code, body) = path == "/api/backups/key" ? auth == "Bearer p%20w" ? (200, $"{{\"key\":\"{key}\"}}") : (401, "{\"error\":\"Wrong password\"}")
                : auth != "Bearer hpb_x" ? (401, "{\"error\":\"This key is no longer accepted\"}")
                : path == "/api/backups" ? (200, $"{{\"apps\":[{files}]}}") : (200, sentBytes);
            if (path.EndsWith(".tar.gz")) sent++;
            x.Response.StatusCode = code;
            x.Response.OutputStream.Write(System.Text.Encoding.UTF8.GetBytes(body));
            x.Response.Close();
        }
    });
    string App(string id, long t, int size) => $"{{\"key\":\"{id}\",\"name\":\"n\",\"files\":[{{\"file\":\"2026-12-25_03-00-00.tar.gz\",\"t\":{t},\"size\":{size}}},{{\"file\":\"old\",\"t\":1,\"size\":1}}]}}";
    string? Said(Func<Task> what) { try { what().GetAwaiter().GetResult(); return null; } catch (InvalidOperationException e) { return e.Message; } }
    var at = new Uri($"http://127.0.0.1:{port}/");
    Check(Said(() => Homeport.Connect(at, "no")) == "Wrong password", "Homeport: a wrong password is said");
    var link = Homeport.Connect(at, "p w").GetAwaiter().GetResult();
    var folder = Homeport.FolderFor(at);
    Task FetchAll() => Homeport.Refresh(new[] { folder, @"D:\Photos" }, new List<HomeLink> { link }, (_, _) => { }, default);
    Check(Homeport.Is(folder) && !Homeport.Is(Homeport.Root) && !Homeport.Is(@"D:\Photos") && Databases.Label(folder) == $"Homeport at 127.0.0.1:{port} (its apps)" && !link.Key.Contains("hpb_"),
          "Homeport: its folder is known and named, the key is kept protected");
    files = App("s-paper", 1798227240000, 5) + "," + App("c-paper", 1798227240000, 5) + ",{\"key\":\"s-none\",\"name\":\"n\",\"files\":[]}";
    FetchAll().GetAwaiter().GetResult(); FetchAll().GetAwaiter().GetResult();
    var stack = Path.Combine(folder, "paper.tar.gz");
    Check(sent == 2 && File.ReadAllText(stack) == "first" && File.Exists(Path.Combine(folder, "paper (container).tar.gz")) && new DateTimeOffset(File.GetLastWriteTimeUtc(stack)).ToUnixTimeMilliseconds() == 1798227240000
          && Homeport.Apps(link).GetAwaiter().GetResult() is [("s-paper", "paper", 5), ("c-paper", "paper (container)", 5)], "Homeport: each app's newest backup is fetched once, with the time it was made");
    link.Skip = new() { "c-paper" };
    FetchAll().GetAwaiter().GetResult();
    Check(sent == 2 && File.Exists(stack) && !File.Exists(Path.Combine(folder, "paper (container).tar.gz")), "Homeport: an app that was unticked isn't fetched and leaves the folder");
    link.Skip = new();
    sentBytes = "cut"; files = App("s-paper", 1798313640000, 6);
    Check(Said(FetchAll) is string cut && cut.Contains("before its end") && File.ReadAllText(stack) == "first", "Homeport: a download cut short fails the run and leaves the earlier file");
    sentBytes = "second";
    FetchAll().GetAwaiter().GetResult();
    Check(File.ReadAllText(stack) == "second" && Directory.GetFiles(folder, "*.gz").Length == 1 && Directory.GetFiles(folder, "*.part").Length == 0, "Homeport: a newer backup replaces it, an app gone from Homeport leaves the folder");
    Check(Homeport.FileFor(@"s-..\..\x") == null && Homeport.FileFor("s-../x") == null && Homeport.FileFor("s-a\n") == null, "Homeport: a name that would reach outside the folder is refused");
    link.Key = Crypto.Protect("hpb_gone");
    Check(Said(FetchAll)?.Contains("add it again") == true && File.Exists(stack), "Homeport: a key taken away is said, and nothing is deleted");
    web.Stop();
    Check(Said(FetchAll)?.Contains("doesn't answer") == true, "Homeport: a server that is off is said");
}

// ---- Net Labs: addresses read as Net Labs reads them, and the folders its settings are written into ----
{
    Check(NetLabs.Address("192.168.1.10")?.ToString() == "http://192.168.1.10:3000/" && NetLabs.Address("nas.local:8080")?.ToString() == "http://nas.local:8080/"
          && NetLabs.Address("https://home.example")?.ToString() == "https://home.example/", "a Net Labs Home address: port 3000 unless one is given, http unless https is written");
    Check(NetLabs.Address("192.168.1.10/admin") == null && NetLabs.Address("user:pw@192.168.1.10") == null && NetLabs.Address("") == null, "an address with a path, a user or nothing at all is refused");
    var home = NetLabs.HomeFolder(new Uri("http://192.168.1.10:3000/"));
    Check(NetLabs.Is(home) && NetLabs.Is(NetLabs.PcFolder) && !NetLabs.Is(NetLabs.HomeRoot) && !NetLabs.Is(Store.DataDir) && !NetLabs.Is(@"C:\Users"),
          "only Net Labs' own folders count as Net Labs sources");
    Check(NetLabs.Label(home) == "Net Labs Home at 192.168.1.10_3000" && NetLabs.Label(NetLabs.PcFolder) == "Net Labs on this PC (its settings)" && NetLabs.Label(@"D:\Photos") == @"D:\Photos",
          "the source list names them by what they hold");
    Check(Path.GetFileName(NetLabs.HomeFolder(new Uri("http://[fd00::1]:3000/"))) == "[fd00--1]_3000", "an IPv6 address makes a folder name Windows takes");

    Check(Databases.HostPort("db.local") == ("db.local", 3306) && Databases.HostPort("db.local:3307") == ("db.local", 3307)
          && Databases.HostPort("[fd00::5]:3307") == ("fd00::5", 3307) && Databases.HostPort("fd00::5") == ("fd00::5", 3306) && Databases.HostPort("db:99999") == ("db:99999", 3306),
          "a MySQL server: port 3306 unless one is written, IPv6 in brackets");
    Check(Databases.OptionFile("h", 3306, "u", "a\\b\"c") == "[client]\nhost=\"h\"\nport=3306\nuser=\"u\"\npassword=\"a\\\\b\\\"c\"\n",
          "a password with \\ and \" is escaped in MySQL's option file");
    Check(Databases.DataSource(" 100.83.93.101:5433 ") == "100.83.93.101,5433" && Databases.DataSource("sql,1433") == "sql,1433"
          && Databases.DataSource(@"pc\SQLEXPRESS") == @"pc\SQLEXPRESS" && Databases.DataSource("tcp:sql") == "tcp:sql" && Databases.DataSource("fd00::5") == "fd00::5",
          "SQL Server: an address:port becomes address,port; an instance, a comma, tcp: and IPv6 stay as they are");
    Check(Databases.HostPort("pg.local", 5432) == ("pg.local", 5432) && Databases.HostPort("pg.local:5433", 5432) == ("pg.local", 5433)
          && Databases.PasswordFile("me", "a:b\\c") == "*:*:*:me:a\\:b\\\\c\n",
          "PostgreSQL: port 5432 unless one is written; a password with : and \\ is escaped in its password file");
    var dumps = Path.Combine(root, "dumps");
    Directory.CreateDirectory(dumps);
    File.WriteAllText(Path.Combine(dumps, "a.sql"), "\\restrict AAA\nCREATE TABLE t ();\n\\unrestrict AAA\n");
    File.WriteAllText(Path.Combine(dumps, "b.sql"), "\\restrict BBB\nCREATE TABLE t ();\n\\unrestrict BBB\n");
    File.WriteAllText(Path.Combine(dumps, "c.sql"), "\\restrict CCC\nCREATE TABLE u ();\n\\unrestrict CCC\n");
    Check(Databases.SameDump(Path.Combine(dumps, "a.sql"), Path.Combine(dumps, "b.sql")) && !Databases.SameDump(Path.Combine(dumps, "a.sql"), Path.Combine(dumps, "c.sql")),
          "two pg_dumps differing only in their \\restrict key are the same dump; a changed table is not");
    var sqlFolder = Databases.FolderFor(Databases.SqlServer, @"localhost\SQLEXPRESS");
    Check(Path.GetFileName(sqlFolder) == "mssql_localhost-SQLEXPRESS" && Databases.Is(sqlFolder) && !Databases.Is(Databases.Root) && !Databases.Is(@"D:\Photos")
          && Databases.FileFor(Databases.SqlServer, "a/b:c") == "a_b_c.bak" && Databases.FileFor(Databases.MySql, "shop") == "shop.sql",
          "a database server has its folder under Backup Labs' data, a database its file");
    var dbLink = new DbLink { Kind = Databases.MySql, Server = "db.local:3307", User = "backup", Password = Crypto.Protect("secret"), Names = { "shop", "blog" } };
    Databases.WriteMarker(dbLink);
    Check(Databases.Label(dbLink.Folder) == "MySQL at db.local:3307 (shop, blog)" && Databases.Label(home) == NetLabs.Label(home) && Databases.Label(@"D:\Photos") == @"D:\Photos"
          && !File.ReadAllText(Path.Combine(dbLink.Folder, Databases.Marker)).Contains(dbLink.Password),
          "a database folder's row names its server and databases; its note keeps no password");
    Check(Databases.Streamed(dbLink, true) && !Databases.Streamed(dbLink, false) && !Databases.Streamed(new DbLink { Kind = Databases.SqlServer }, true),
          "MySQL's and PostgreSQL's dumps go straight into an archive; SQL Server's .bak, and a job of folders, go through the folder");
}

// ---- a dump in an archive is zstd's; restored, it is the .sql again ----
{
    var arc = Path.Combine(root, "dst-zst", "2026-01-01 10.00.00.zip");
    Directory.CreateDirectory(Path.GetDirectoryName(arc)!);
    var sql = string.Concat(Enumerable.Range(0, 60000).Select(i => $"INSERT INTO orders VALUES ({i}, 'note {i % 97}');\r\n")); // over a megabyte
    using (var zip = ZipFile.Open(arc, ZipArchiveMode.Create))
    {
        void Put(string name, int level)
        {
            using var to = Engine.Zstd(zip.CreateEntry(name, CompressionLevel.NoCompression).Open(), level);
            to.Write(System.Text.Encoding.UTF8.GetBytes(sql));
        }
        Put("C/db/shop.sql.zst", 9);
        Put("C/db/small.sql.zst", 15);
        zip.CreateEntryFromFile(Path.Combine(Databases.FolderFor(Databases.MySql, "db.local:3307"), Databases.Marker), "C/db/" + Databases.Marker);
        Put("C/mine/notes.sql.zst", 3); // a file of the user's own with that ending: no note beside it
    }
    var into = Path.Combine(root, "from-zst");
    var unpacked = Engine.Restore(arc, into, null, log.Add, null, default);
    long packed;
    using (var zip = ZipFile.OpenRead(arc)) packed = zip.GetEntry("C/db/shop.sql.zst")!.Length;
    Check(unpacked.Failed == 0 && File.ReadAllText(Path.Combine(into, "C", "db", "shop.sql")) == sql && File.ReadAllText(Path.Combine(into, "C", "db", "small.sql")) == sql
          && !File.Exists(Path.Combine(into, "C", "db", "shop.sql.zst")) && packed < sql.Length / 4,
          "a dump compressed with zstd in an archive is restored as the .sql it was");
    Check(File.Exists(Path.Combine(into, "C", "mine", "notes.sql.zst")) && !File.Exists(Path.Combine(into, "C", "mine", "notes.sql")),
          "a .sql.zst that isn't a database's dump is restored as it is");
    var listed = Engine.Find(new[] { arc }, ".sql", null, default).Select(v => v.Rel).ToList();
    var one = Engine.RestoreFile(new FileVersion(arc, @"C\db\shop.sql", DateTime.Now, packed), Path.Combine(root, "one-zst"), null);
    Check(listed.SequenceEqual(new[] { @"C\db\shop.sql", @"C\db\small.sql", @"C\mine\notes.sql.zst" }) && one.EndsWith(@"C\db\shop.sql") && File.ReadAllText(one) == sql,
          "a dump is listed and restored alone under its .sql name");
    // cut short: nothing of it is left to be put back on a server
    var cut = Path.Combine(root, "dst-zst", "2026-01-02 10.00.00.zip");
    using (var zip = ZipFile.Open(cut, ZipArchiveMode.Create))
    {
        var whole = new MemoryStream();
        using (var packer = Engine.Zstd(whole, 9)) packer.Write(System.Text.Encoding.UTF8.GetBytes(sql));
        using (var to = zip.CreateEntry("C/db/shop.sql.zst", CompressionLevel.NoCompression).Open()) to.Write(whole.ToArray(), 0, whole.ToArray().Length / 2);
        zip.CreateEntryFromFile(Path.Combine(Databases.FolderFor(Databases.MySql, "db.local:3307"), Databases.Marker), "C/db/" + Databases.Marker);
    }
    var half = Engine.Restore(cut, Path.Combine(root, "from-cut"), null, log.Add, null, default);
    Check(half.Failed == 1 && !File.Exists(Path.Combine(root, "from-cut", "C", "db", "shop.sql")) && File.Exists(Path.Combine(root, "from-cut", "C", "db", Databases.Marker)),
          "a dump cut short in the archive fails alone and leaves no half of itself");
    var damaged = false;
    try { Engine.RestoreFile(new FileVersion(cut, @"C\db\shop.sql", DateTime.Now, 0), Path.Combine(root, "one-cut"), null); }
    catch (Exception x) when (x is IOException or InvalidDataException) { damaged = true; } // what the window catches
    Check(damaged && !File.Exists(Path.Combine(root, "one-cut", "C", "db", "shop.sql")), "a damaged dump restored alone is refused as a damaged file is");
    Check(new Job { Compression = CompressionLevel.NoCompression }.Dumps == 0 && new Job().Dumps == 9 && new Job { Compression = CompressionLevel.SmallestSize }.Dumps == 12
          && new Job { Compression = CompressionLevel.NoCompression, DumpLevel = 15 }.Options().Dumps == 15,
          "a job that never chose how hard its dumps are compressed gets what its compression meant; one that chose gets its choice");
    var notDump = false;
    try { Engine.RestoreFile(new FileVersion(arc, @"C\mine\notes.sql", DateTime.Now, 0), Path.Combine(root, "one-cut"), null); }
    catch (FileNotFoundException) { notDump = true; }
    Check(notDump, "a .sql.zst of the user's own isn't handed out under a .sql name");
    Check(Engine.List(arc, @"C\db", null).Any(x => x.V.Name == "shop.sql") && Engine.List(arc, @"C\mine", null).Single().V.Name == "notes.sql.zst",
          "a folder's list names a dump as the .sql it is restored to, and a .sql.zst of the user's own as it is");
}

// ---- a database dumped straight into an archive: on a PC with PostgreSQL installed, against a server made for the test ----
var pgBin = Directory.Exists(@"C:\Program Files\PostgreSQL")
    ? Directory.EnumerateDirectories(@"C:\Program Files\PostgreSQL").Select(d => Path.Combine(d, "bin")).LastOrDefault(b => File.Exists(Path.Combine(b, "..", "share", "postgres.bki"))) : null; // the server too, not only its tools
if (pgBin == null) Console.WriteLine("skip a database dumped straight into an archive: PostgreSQL's server isn't installed here");
else
{
    var listener = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
    listener.Start();
    var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port.ToString();
    listener.Stop();
    var data = Path.Combine(root, "pg");
    void Pg(string exe, params string[] a)
    {
        var start = new System.Diagnostics.ProcessStartInfo(Path.Combine(pgBin, exe)) { UseShellExecute = false, CreateNoWindow = true };
        foreach (var x in a) start.ArgumentList.Add(x);
        using var p = System.Diagnostics.Process.Start(start)!;
        p.WaitForExit();
        if (p.ExitCode != 0) throw new InvalidOperationException($"{exe} {string.Join(' ', a)}: exit code {p.ExitCode}");
    }
    void Sql(string db, string sql) => Pg("psql.exe", "-h", "127.0.0.1", "-p", port, "-U", "postgres", "-d", db, "-q", "-v", "ON_ERROR_STOP=1", "-c", sql);
    Pg("initdb.exe", "-D", data, "-U", "postgres", "-A", "trust", "-E", "UTF8", "--no-sync");
    Pg("pg_ctl.exe", "-D", data, "-o", $"-p {port} -c listen_addresses=127.0.0.1", "-l", Path.Combine(root, "pg.log"), "-w", "start");
    try
    {
        Sql("postgres", "CREATE DATABASE shop");
        // more than the pipe holds at once (1 MB), and a function whose body has Windows' line ends, which must come back as they are
        Sql("shop", "CREATE TABLE orders AS SELECT g AS id, md5(g::text) AS note FROM generate_series(1, 80000) g;"
            + " CREATE FUNCTION two() RETURNS text LANGUAGE sql AS $$ SELECT E'a\r\nb' -- one\r\n $$");
        var pg = new DbLink { Kind = Databases.Postgres, Server = "127.0.0.1:" + port, User = "postgres", Names = { "shop" } };
        var sources = new[] { pg.Folder };
        var file = Path.Combine(pg.Folder, "shop.sql");
        Databases.Refresh(sources, new() { pg }, false, sources, (_, _) => { }, default).GetAwaiter().GetResult();
        var viaFolder = Path.Combine(root, "shop-folder.sql");
        File.Copy(file, viaFolder);
        Databases.Refresh(sources, new() { pg }, true, sources, (_, _) => { }, default).GetAwaiter().GetResult();
        Check(File.Exists(file), "an archive job leaves the dump of a job of folders on the same server where it is");
        File.WriteAllText(file, "an older dump"); // must not reach the archive, in the fresh dump's place or beside it

        var said = new List<string>();
        var arc = Backup(new RunOptions(sources, Path.Combine(root, "dst-pg")) { Zip = CompressionLevel.Fastest, Password = "pw", Databases = new[] { pg } }, (_, t) => said.Add(t));
        var fromPg = Path.Combine(root, "from-pg");
        Engine.Restore(arc.Snapshot, fromPg, "pw", log.Add, null, default);
        var viaArchive = Path.Combine(fromPg, Engine.RelPath(pg.Folder), "shop.sql");
        Check(new FileInfo(viaFolder).Length > 2 << 20 && File.ReadAllText(viaFolder).Contains("a\r\nb") && Databases.SameDump(viaFolder, viaArchive)
              && new FileInfo(viaArchive).Length == new FileInfo(viaFolder).Length,
              "a database dumped straight into an encrypted archive is the dump the folder way gives, line ends and all");
        Databases.Refresh(sources, new() { pg }, true, Array.Empty<string>(), (_, _) => { }, default).GetAwaiter().GetResult();
        Check(!File.Exists(file) && File.Exists(Path.Combine(pg.Folder, Databases.Marker)), "with no job of folders on the server, an archive job leaves no dump in the database's folder, only its note");
        Check(arc.Copied == 2 && arc.Failed == 0 && arc.BytesCopied > 2 << 20 && !File.Exists(file) && File.Exists(Path.Combine(fromPg, Engine.RelPath(pg.Folder), Databases.Marker))
              && said.Any(t => t.StartsWith("Backing up the database shop (1 of 1) · ")),
              "the archive holds the dump and the folder's note, and the progress line counts what has come");
        Check(Engine.Verify(arc.Snapshot, "pw", default).Bad.Count == 0, "such an archive verifies whole");

        try
        {
            Backup(new RunOptions(sources, Path.Combine(root, "dst-pg")) { Zip = CompressionLevel.Fastest, Databases = new[] { new DbLink { Kind = pg.Kind, Server = pg.Server, User = "postgres", Names = { "nosuch" } } } });
            Check(false, "a database that can't be dumped fails the backup");
        }
        catch (InvalidOperationException e) { Check(e.Message.Contains("nosuch") && Engine.Snapshots(Path.Combine(root, "dst-pg")).Count == 1, "a database that can't be dumped fails the backup, and leaves no archive: " + e.Message); }
        using (var stop = new CancellationTokenSource())
        {
            Sql("shop", "CREATE TABLE big AS SELECT g AS id, repeat(md5(g::text), 8) AS note FROM generate_series(1, 400000) g");
            var others = System.Diagnostics.Process.GetProcessesByName("pg_dump").Select(p => p.Id).ToHashSet(); // not this test's
            try
            {
                Backup(new RunOptions(sources, Path.Combine(root, "dst-pg")) { Zip = CompressionLevel.NoCompression, Databases = new[] { pg } }, (_, t) => { if (t.Contains(" · ")) stop.Cancel(); }, stop.Token);
                Check(false, "cancelling stops a dump");
            }
            catch (OperationCanceledException) { Check(Engine.Snapshots(Path.Combine(root, "dst-pg")).Count == 1, "cancelling stops a dump, and leaves no archive"); }
            Thread.Sleep(1500);
            Check(System.Diagnostics.Process.GetProcessesByName("pg_dump").All(p => others.Contains(p.Id)), "a cancelled dump leaves no pg_dump running");
        }
    }
    finally { Pg("pg_ctl.exe", "-D", data, "-m", "immediate", "-w", "stop"); }
}

// ---- drive health and room ----
{
    static byte[] Smart(params (int Id, int Now, long Raw)[] all)
    {
        var d = new byte[512];
        for (var i = 0; i < all.Length; i++)
        {
            d[2 + i * 12] = (byte)all[i].Id;
            d[5 + i * 12] = (byte)all[i].Now;
            BitConverter.GetBytes(all[i].Raw).AsSpan(0, 6).CopyTo(d.AsSpan(7 + i * 12));
        }
        return d;
    }
    static byte[] Log(int warning, int used, long errors)
    {
        var d = new byte[512];
        d[0] = (byte)warning; d[1] = 312 & 0xFF; d[2] = 312 >> 8; d[3] = 100; d[5] = (byte)used;
        BitConverter.GetBytes(16288L).CopyTo(d, 128);
        BitConverter.GetBytes(errors).CopyTo(d, 160);
        return d;
    }
    var fine = Health.Sata(Smart((5, 100, 0), (9, 86, 12425), (194, 36, 68719476772), (197, 100, 0), (198, 100, 0)), false, false);
    Check(fine.Level == Level.Good && fine.Said == "Healthy · no bad sectors · 36 °C", "a good hard disk: " + fine.Said);
    var bad = Health.Sata(Smart((5, 100, 8), (194, 34, 34), (197, 100, 16), (198, 100, 16)), false, false);
    Check(bad.Level == Level.Bad && bad.Said == "May be failing · 16 unstable sectors · 8 replaced" && bad.Trouble == 16, "unstable sectors are serious, and counted once: " + bad.Said);
    var few = Health.Sata(Smart((5, 100, 8), (197, 100, 0)), false, false);
    Check(few.Level == Level.Watch && few.Said == "Worth watching · 8 replaced sectors", "replaced sectors alone are only worth watching: " + few.Said);
    Check(Health.Sata(Smart((5, 100, 0)), true, false).Level == Level.Bad, "the drive's own warning is serious");
    Check(Health.Sata(new byte[512], false, false).Level == Level.Unknown, "a drive that answers nothing is unknown, not healthy");
    var ssd = Health.Sata(Smart((5, 100, 0), (177, 81, 1362), (190, 68, 32)), false, true);
    Check(ssd.Level == Level.Good && ssd.Said == "Healthy · 81% life left · 32 °C", "an SSD says its life left: " + ssd.Said);
    var nvme = Health.Nvme(Log(0, 12, 0));
    Check(nvme.Level == Level.Good && nvme.Said == "Healthy · 88% life left · 39 °C", "an NVMe SSD: " + nvme.Said);
    Check(Health.Nvme(Log(2, 12, 0)).Level == Level.Good && Health.Nvme(Log(8, 12, 0)).Level == Level.Bad && Health.Nvme(Log(0, 12, 3)).Level == Level.Bad && Health.Nvme(Log(0, 130, 0)) is { Level: Level.Watch, Said: "Worth watching · 0% life left · 39 °C" or "Worth watching · 0% life left" },
        "NVMe: hot is not failing, read-only and read errors are, worn out is worth watching");

    var seen = new DriveSeen();
    var today = new DateTime(2027, 1, 2);
    Check(few.Since(seen, today).Level == Level.Watch && few.Since(seen, today.AddDays(1)).Level == Level.Watch, "replaced sectors that don't grow stay worth watching");
    var more = few with { Replaced = 9 };
    Check(more.Since(seen, today.AddDays(2)).Level == Level.Bad && more.Since(seen, today.AddDays(20)).Level == Level.Bad && more.Since(seen, today.AddDays(40)).Level == Level.Watch, "growing ones are serious, for a month");
    seen = new DriveSeen();
    Check(few.News(seen) && !few.News(seen) && bad.News(seen) && !bad.News(seen) && !Health.Unknown.News(seen) && !bad.News(seen) && (bad with { Trouble = 17 }).News(seen) && !fine.News(seen) && bad.News(seen),
        "a warning is said when it starts and when it gets worse, not at each check");

    var j = new Job { Format = "Folders" };
    RunEntry Made(long written, string problem = "") => new(today, 1, 1, written, written, problem);
    Check(DriveState.Next(j) == null, "no run to go by, no estimate");
    j.Ran(Made(1000)); Check(DriveState.Next(j) == 1000, "one run is all there is to go by");
    j.Ran(Made(10)); j.Ran(Made(30)); j.Ran(Made(0, "Cancelled")); j.Ran(Made(20, "1 skipped"));
    Check(DriveState.Next(j) == 30, "a folders job's first, full run doesn't count once there are others");
    j.Format = "Zip"; Check(DriveState.Next(j) == 1000, "archives are each full, so there it does");
    var drive = new DriveState("E:\\", "E:", "USB drive", "", fine, 500L << 30, 4000L << 30);
    Check(drive.Short(30L << 30) == null && drive.Short(null) == null && drive.Short(600L << 30) == "The next backup may not fit"
          && (drive with { Free = 19L << 30 }).Short(1) == "Running out of space" && (drive with { Free = 0, Size = 0 }).Short(1) == null, "too little room is told, a drive that is away isn't");
    Check(DriveState.RootOf(@"D:\Ana\x") == @"D:\" && DriveState.RootOf(@"\\nas\share\x") == @"\\nas\share\" && DriveState.RootOf("") == null, "the drive or share of a path");
    var mine = DriveState.Read(Path.GetPathRoot(root)!);
    Check(mine.Here && mine.Free < mine.Size, $"this PC's own drive is read: {mine.Kind}, {mine.Health.Said}");
    Check(!DriveState.Read(@"\\localhost\no-such-share\").Here, "a share that isn't there is not connected");
}

foreach (var f in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories)) File.SetAttributes(f, FileAttributes.Normal);
Directory.Delete(root, true);
Console.WriteLine(failures == 0 ? "all passed" : $"{failures} failed");
return failures;

// Updater.cs reports a wrong download size through the window's formatter; the tests have no window.
namespace Backup { static class MainWindow { public static string Size(long bytes) => $"{bytes} B"; } }
