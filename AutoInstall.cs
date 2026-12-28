using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Security.Principal;
using System.Text;
using System.Threading;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace Backup;

// Updates that install by themselves, off until the user turns them on (one UAC prompt, --updates on):
//   • turning them on makes a scheduled task that runs `BackupLabs.exe --update` as SYSTEM every hour; turning them off
//     deletes it. A PC where they are off has nothing of this on it.
//   • the task takes no input: no arguments, nothing read from a user's folder or settings. What it installs is GitHub's latest
//     release, only when its installer has a valid signature by the same signer as this exe and is a newer Backup Labs.
//   • everything it runs or writes is under Program Files, where only administrators can write. An exe anywhere else
//     is refused: a user's program could replace it and be run as SYSTEM.
//   • it waits (until its next run) while a backup, restore or clone runs or while someone has the window open. So Backup
//     Labs always comes back in the notification area, in the sessions where it was running: Setup, which stops the app
//     and this process with it, starts the new version's `--return <sessions>` at its end (installer\BackupLabs.iss).
static class AutoInstall
{
    const string TaskPath = @"Protagonist Labs\Backup Labs update"; // also in installer\BackupLabs.iss
    const string Key = @"SOFTWARE\ProtagonistLabs\Backup Labs", Value = "InstallsUpdates";
    static readonly string Exe = Environment.ProcessPath!;
    static readonly string Folder = Path.Combine(Path.GetDirectoryName(Exe)!, "updates");

    /// Written by the elevated switch: the task itself can't be seen without administrator rights.
    public static bool On => Ecosystem.TestRoot == null && Registry.GetValue(@"HKEY_LOCAL_MACHINE\" + Key, Value, 0) is 1;

    // ---- marks: named objects that exist while something is so, for the whole PC and open to everyone, as the installer stops
    //      every user's copy and may run as another user ----

    static string MarkName(string kind) => @"Global\limburatorul.BackupLabs" + (Ecosystem.TestRoot == null ? "." : ".Test.") + kind;

    /// "Busy": a backup, restore or clone runs. "Open": a window is on the screen. "Session<n>": the app runs in that session.
    public static Mutex Mark(string kind)
    {
        var access = new MutexSecurity();
        access.AddAccessRule(new MutexAccessRule(new SecurityIdentifier(WellKnownSidType.WorldSid, null), MutexRights.FullControl, AccessControlType.Allow));
        return MutexAcl.Create(false, MarkName(kind), out _, access);
    }

    static bool Marked(string kind)
    {
        if (!Mutex.TryOpenExisting(MarkName(kind), out var mark)) return false;
        mark.Dispose();
        return true;
    }

    // ---- the switch ----

    /// Asks Windows for permission and turns it on or off. Returns what to tell the user, null when it is done.
    public static async System.Threading.Tasks.Task<string?> Ask(bool on)
    {
        if (Ecosystem.TestRoot != null) return "Not in a test copy.";
        if (on && Unfit(Exe) is string why) return why;
        try
        {
            using var elevated = Process.Start(new ProcessStartInfo(Exe, "--updates " + (on ? "on" : "off")) { UseShellExecute = true, Verb = "runas" })!;
            await elevated.WaitForExitAsync();
            return elevated.ExitCode == 0 ? null : "Windows didn't accept the change. Nothing was changed.";
        }
        catch (Win32Exception e) { return Refusal(e, "Windows' permission was declined, so nothing was changed."); }
    }

    /// What to say when Windows didn't start the elevated copy: 1223 is a No in its prompt; on a managed PC the policy can
    /// refuse without asking (1260), which closed the app in 1.15.0.
    internal static string Refusal(Win32Exception e, string declined) =>
        e.NativeErrorCode == 1223 ? declined : "Windows didn't give permission. " + new Win32Exception(e.NativeErrorCode).Message; // e.Message also names paths

    /// Why this copy can't be updated by the task, or null.
    internal static string? Unfit(string exe) =>
        !exe.StartsWith(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles) + "\\", StringComparison.OrdinalIgnoreCase)
            ? "Updates can install by themselves only when Backup Labs is installed in Program Files, where other programs can't change it."
        : Signer(exe) == null ? "This copy of Backup Labs isn't signed, so it can't tell a real update from a false one."
        : null;

    /// `--updates on|off`, elevated.
    public static int Switch(bool on)
    {
        try
        {
            if (on && Unfit(Exe) != null) return 2;
            // the task's definition is handed over in memory: a file in a temp folder could be changed on the way
            dynamic service = Activator.CreateInstance(Type.GetTypeFromProgID("Schedule.Service")!)!;
            service.Connect();
            using var key = Registry.LocalMachine.CreateSubKey(Key);
            if (on)
            {
                service.GetFolder("\\").RegisterTask(TaskPath, Definition(Exe), 6 /* create or update */, "SYSTEM", null, 5 /* service account */);
                key.SetValue(Value, 1);
            }
            else
            {
                try { service.GetFolder("\\").DeleteTask(TaskPath, 0); }
                catch (Exception e) when (e is FileNotFoundException or DirectoryNotFoundException) { } // someone deleted it already
                key.DeleteValue(Value, false);
            }
            return 0;
        }
        catch (Exception e) when (e is COMException or UnauthorizedAccessException or SecurityException or IOException) { return 1; }
    }

    internal static string Definition(string exe) => $"""
        <Task version="1.2" xmlns="http://schemas.microsoft.com/windows/2004/02/mit/task">
          <RegistrationInfo><Author>Protagonist Labs</Author><Description>Installs new versions of Backup Labs. Turned on and off in Backup Labs: Install updates automatically.</Description></RegistrationInfo>
          <Triggers><TimeTrigger><StartBoundary>2026-01-01T00:20:00</StartBoundary><RandomDelay>PT15M</RandomDelay><Repetition><Interval>PT1H</Interval></Repetition></TimeTrigger></Triggers>
          <Principals><Principal id="Author"><UserId>S-1-5-18</UserId><RunLevel>HighestAvailable</RunLevel></Principal></Principals>
          <Settings>
            <MultipleInstancesPolicy>IgnoreNew</MultipleInstancesPolicy>
            <DisallowStartIfOnBatteries>false</DisallowStartIfOnBatteries><StopIfGoingOnBatteries>false</StopIfGoingOnBatteries>
            <StartWhenAvailable>true</StartWhenAvailable><RunOnlyIfNetworkAvailable>true</RunOnlyIfNetworkAvailable>
            <ExecutionTimeLimit>PT2H</ExecutionTimeLimit>
          </Settings>
          <Actions Context="Author"><Exec><Command>{SecurityElement.Escape(exe)}</Command><Arguments>--update</Arguments></Exec></Actions>
        </Task>
        """;

    // ---- the task's run ----

    /// `--update`, as SYSTEM.
    public static int Update()
    {
        if (!IsSystem() || !On || Unfit(Exe) != null) return 2;
        Directory.CreateDirectory(Folder);
        try
        {
            var release = Updater.Latest().GetAwaiter().GetResult();
            var newer = release != null && release.Version > Updater.Current;
            var name = newer ? $"BackupLabs-{release!.Version}-setup.exe" : null;
            foreach (var old in Directory.GetFiles(Folder, "*.exe*").Where(f => name == null || !Path.GetFileName(f).StartsWith(name))) File.Delete(old);
            if (!newer || Marked("Busy") || Marked("Open")) return 0;

            var setup = Path.Combine(Folder, name!);
            var tried = setup + ".tried"; // an installer that fails is not run again, stopping the app, every hour
            if (File.Exists(tried) && File.GetLastWriteTimeUtc(tried) > DateTime.UtcNow.AddDays(-1)) return 0;
            if (release!.Sha256 == null) return Say($"{release.Version}: not installed, GitHub gives no checksum for it", 1);
            if (!File.Exists(setup) || !Updater.Same(setup, release)) Updater.Download(release, new Progress<double>(), CancellationToken.None, Folder).GetAwaiter().GetResult();
            if (Refused(setup, Exe, Updater.Current) is string why)
            {
                File.Delete(setup);
                return Say($"{release.Version}: not installed, {why}", 1);
            }
            if (Marked("Busy") || Marked("Open")) return 0; // started during the download: it is kept for the next run

            var sessions = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(Exe)).Select(p => p.SessionId).Distinct().Where(s => s != 0 && Marked("Session" + s));
            File.WriteAllText(tried, "");
            Say($"{release.Version}: installing", 0);
            var start = new ProcessStartInfo(setup, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /SESSIONS={string.Join(",", sessions)}") { UseShellExecute = false, WorkingDirectory = Folder };
            start.Environment["TEMP"] = start.Environment["TMP"] = Folder; // Windows' own temp folder is open to every user
            using var installer = Process.Start(start)!;
            installer.WaitForExit(); // Setup ends this process too, so what follows is a Setup that stopped before that
            return Say($"{release.Version}: Setup ended with code {installer.ExitCode} before installing", 1);
        }
        catch (Exception e) when (Updater.Failed(e) || e is IOException or UnauthorizedAccessException or Win32Exception) { return Say(e.Message, 1); } // again next hour
    }

    /// `--return 1,3`, as SYSTEM, from Setup: the app back in the notification area of those sessions, as their users.
    public static int Return(string sessions)
    {
        if (!IsSystem()) return 2;
        foreach (var text in sessions.Split(',', StringSplitOptions.RemoveEmptyEntries))
            if (uint.TryParse(text, out var session) && StartIn(session) is int error) Say($"not started again in session {session}: {new Win32Exception(error).Message}", 1);
        return 0;
    }

    static bool IsSystem() { using var me = WindowsIdentity.GetCurrent(); return me.IsSystem; }

    static int Say(string text, int code)
    {
        File.AppendAllText(Path.Combine(Folder, "updates.log"), $"{DateTime.Now:yyyy-MM-dd HH:mm:ss}  {text}{Environment.NewLine}");
        return code;
    }

    /// Why a downloaded installer must not run, or null: it has to be a newer Backup Labs signed by who signed `exe`. The name
    /// and version are read from the signed file, not from what GitHub said about it.
    internal static string? Refused(string installer, string exe, Version current)
    {
        if (Signer(installer) is not string signer) return "its installer has no valid signature";
        if (signer != Signer(exe)) return "its installer is signed by someone else";
        var info = FileVersionInfo.GetVersionInfo(installer);
        if (info.ProductName?.Trim() != "Backup Labs") return "its installer is another program's";
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) > current ? null : "its installer is not newer";
    }

    // ---- Windows ----

    /// The certificate's subject of a file whose Authenticode signature holds, else null.
    internal static string? Signer(string path)
    {
        var file = new TrustFile { Size = Marshal.SizeOf<TrustFile>(), Path = path };
        var at = Marshal.AllocHGlobal(file.Size);
        try
        {
            Marshal.StructureToPtr(file, at, false);
            var data = new TrustData { Size = Marshal.SizeOf<TrustData>(), Ui = 2 /* none */, Union = 1 /* a file */, File = at, State = 1 /* verify */, Flags = 0x10 /* no revocation check */ };
            var action = new Guid("00AAC56B-CD44-11d0-8CC2-00C04FC295EE"); // WINTRUST_ACTION_GENERIC_VERIFY_V2
            var verdict = WinVerifyTrust(-1, ref action, ref data);
            data.State = 2; // close
            WinVerifyTrust(-1, ref action, ref data);
            if (verdict != 0) return null;
#pragma warning disable SYSLIB0057 // the signer's certificate, from a file Windows has just verified
            using var certificate = X509Certificate.CreateFromSignedFile(path);
#pragma warning restore SYSLIB0057
            return certificate.Subject;
        }
        catch (CryptographicException) { return null; }
        finally { Marshal.DestroyStructure<TrustFile>(at); Marshal.FreeHGlobal(at); }
    }

    /// Starts this exe with --tray as the user of that session; null, or Windows' error.
    static int? StartIn(uint session)
    {
        if (!WTSQueryUserToken(session, out var user)) return Marshal.GetLastWin32Error();
        using (user)
        {
            if (!CreateEnvironmentBlock(out var environment, user, false)) return Marshal.GetLastWin32Error();
            try
            {
                var startup = new StartupInfo { Size = Marshal.SizeOf<StartupInfo>(), Desktop = @"winsta0\default" };
                if (!CreateProcessAsUserW(user, Exe, new StringBuilder($"\"{Exe}\" --tray"), 0, 0, false, 0x400 /* unicode environment */, environment,
                        Path.GetDirectoryName(Exe)!, ref startup, out var started)) return Marshal.GetLastWin32Error();
                CloseHandle(started.Thread);
                CloseHandle(started.Process);
                return null;
            }
            finally { DestroyEnvironmentBlock(environment); }
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TrustFile { public int Size; public string Path; public nint Handle, Subject; }

    [StructLayout(LayoutKind.Sequential)]
    struct TrustData
    {
        public int Size;
        public nint Policy, Sip;
        public int Ui, Revocation, Union;
        public nint File;
        public int State;
        public nint StateData, Url;
        public int Flags, UiContext;
        public nint Settings;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct StartupInfo
    {
        public int Size;
        public string? Reserved, Desktop, Title;
        public int X, Y, XSize, YSize, XChars, YChars, Fill, Flags;
        public short Show, Reserved2;
        public nint Reserved3, Input, Output, Error;
    }

    [StructLayout(LayoutKind.Sequential)]
    struct Started { public nint Process, Thread; public int ProcessId, ThreadId; }

    [DllImport("wintrust.dll")] static extern int WinVerifyTrust(nint window, ref Guid action, ref TrustData data);
    [DllImport("wtsapi32.dll", SetLastError = true)] static extern bool WTSQueryUserToken(uint session, out SafeAccessTokenHandle token);
    [DllImport("userenv.dll", SetLastError = true)] static extern bool CreateEnvironmentBlock(out nint environment, SafeAccessTokenHandle token, bool inherit);
    [DllImport("userenv.dll")] static extern bool DestroyEnvironmentBlock(nint environment);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(nint handle);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern bool CreateProcessAsUserW(SafeAccessTokenHandle token, string application, StringBuilder commandLine, nint processAttributes,
        nint threadAttributes, bool inheritHandles, uint flags, nint environment, string directory, ref StartupInfo startup, out Started started);
}
