using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;
using Drawing = System.Drawing;
using Forms = System.Windows.Forms;

namespace Backup;

public partial class MainWindow : Window
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run", RunValue = "Backup Labs";

    readonly AppSettings app;
    Job job;                        // the one on screen
    Job? running;                   // the one backing up or restoring
    CancellationTokenSource? cts    // the running backup's, restore's or clone's
    {
        get;
        set { field = value; busyMark?.Dispose(); busyMark = value == null ? null : Program.BusyMark(); }
    }
    Mutex? busyMark;
    bool updating;                  // the installer runs, and waits for its turn: no scheduled backup starts now
    string? note;                   // outcome of the last restore, shown until the next backup
    bool loading;                   // filling the editor: control events must not write back
    readonly List<FileSystemWatcher> watchers = new();
    readonly Forms.NotifyIcon tray;
    readonly Drawing.Icon icon = Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath!)!;
    readonly DispatcherTimer spin = new() { Interval = TimeSpan.FromMilliseconds(125) }; // turns the tray icon's hands or arrow, see Spin
    Drawing.Icon[]? turns, clock, arrow; // turns is the one of the other two that shows
    int turn;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(20) };
    readonly DispatcherTimer updateTimer = new() { Interval = TimeSpan.FromMinutes(60) };
    UpdateDialog? updateDialog;
    bool exiting;

    public bool Busy => cts != null;

    public MainWindow(EventWaitHandle show)
    {
        InitializeComponent();
        var firstRun = !File.Exists(Store.SettingsPath);
        app = Store.Load();
        FollowWindows(app.Theme);
        job = app.Jobs[0];
        // A start right after an update says nothing again: a wait for a drive was already told before it.
        if (app.RanVersion != Updater.Current.ToString())
        {
            if (app.JustUpdated(Updater.Current.ToString()))
                foreach (var j in app.Jobs) j.ToldMissing = !j.OnDriveConnected && Overdue(j) && Drives.Missing(j);
            Store.Save(app);
        }
        PlaceWindow();
        VersionText.Text = "  v" + Updater.Current;
        UpdateTitle.Text = "Version " + Updater.Current;
        Ecosystem.WriteCard(Updater.Current.ToString());
        Ecosystem.WriteJobs(app.Jobs.Select(j => j.Shared())); // a PC where they were never shared yet
        ShowWorksWith();
        Nudge.Attach(PizzaButton, this);

        var menu = TrayMenu.Create();
        menu.Items.Add("Open", null, (_, _) => ShowWindow());
        // only jobs that can run now: a request left on an unfinished job started it the moment it was finished
        menu.Items.Add("Back up all jobs now", null, (_, _) => { foreach (var j in app.Jobs.Where(j => Problem(j) == null && !Drives.Missing(j))) j.Requested = true; Pump(); });
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("What's new", null, (_, _) => WhatsNewWindow.Open(IsVisible ? this : null));
        menu.Items.Add(new Forms.ToolStripSeparator());
        menu.Items.Add("Exit", null, (_, _) => Exit());
        tray = new Forms.NotifyIcon { Icon = icon, Text = "Backup Labs", Visible = true, ContextMenuStrip = menu };
        tray.MouseClick += (_, e) => { if (e.Button == Forms.MouseButtons.Left) ShowWindow(); };
        spin.Tick += (_, _) => tray.Icon = turns![turn = (turn + 1) % turns.Length];

        AutostartBox.IsChecked = Registry.CurrentUser.OpenSubKey(RunKey)?.GetValue(RunValue) != null;
        // On from the very first start, as a schedule needs the app running. Not in the Store copy: there it is the user's to
        // turn on. The settings are saved at once, so turning it off is never mistaken for another first start.
        if (firstRun && !Ecosystem.Packaged) { AutostartBox.IsChecked = true; Store.Save(app); }
        if (AutostartBox.IsChecked == true) SetAutostart(true); // the exe may have moved since
        ShowUpdateChoice();
        if (Ecosystem.Packaged) // the Microsoft Store updates that copy
        {
            AutoUpdateBox.Visibility = AutoInstallBox.Visibility = Visibility.Collapsed;
            UpdateRow.BorderThickness = default;
            UpdateSaid.Text = "The Microsoft Store keeps it up to date";
        }
        Bind(FormatBar, v => { job.Format = v; });
        // the dumps keep the level they had: the two rows are chosen apart from here on
        Bind(CompressionPanel, v => { job.DumpLevel ??= job.Dumps; job.Compression = Enum.Parse<CompressionLevel>(v); });
        Bind(DumpsPanel, v => job.DumpLevel = int.Parse(v));
        Bind(IntervalPanel, v => { job.IntervalHours = int.Parse(v); Rescheduled(); });
        Bind(DayPanel, v => { job.Day = (DayOfWeek)int.Parse(v); Rescheduled(); });
        MainView.LayoutUpdated += (_, _) =>
        {
            var rows = MainView.RowDefinitions;
            var room = JobPage.RowDefinitions[1].ActualHeight - rows[0].MinHeight - rows[1].ActualHeight - rows[3].ActualHeight - Options.Margin.Top;
            if (room > 0 && Math.Abs(Options.MaxHeight - room) > 0.5) Options.MaxHeight = room;
        };
        FillFormats();
        UseFormats();
        FormatsButton.ContextMenu.Opened += (_, _) => { FormatsButton.ContextMenu.Items.Clear(); FillFormats(); UseFormats(); }; // the examples are now
        Bind(HalfPanel, v => { job.At = job.At % 720 + (v == "PM" ? 720 : 0); Rescheduled(); });
        Bind(KeepBar, v => job.SmartKeep = v == "Smart");

        JobList.ItemsSource = app.Jobs;
        SortJobs();
        job = (Job)JobList.Items[0];
        JobList.SelectedItem = job;
        UpdateJobStatuses();
        Watch();

        timer.Tick += (_, _) => { Pump(); Refresh(); if (DateTime.Now - drivesChecked > TimeSpan.FromDays(1)) _ = CheckDrives(); };
        timer.Start();
        StartUpdateChecks();
        ThreadPool.RegisterWaitForSingleObject(show, (_, _) => Dispatcher.Invoke(() =>
        {
            var items = Store.Take();
            if (!items.All(i => i.StartsWith("run:")) || items.Length == 0) ShowWindow(); // a run from the command line stays in the tray
            NewJobFor(items);
        }), null, -1, false);
        SourceInitialized += (_, _) => Glass(this);
        IsVisibleChanged += (_, e) => { if ((bool)e.NewValue) Dispatcher.BeginInvoke(FitToScreen); MarkOpen(); if (IsVisible) { ShowUpdateChoice(); if (DateTime.Now - drivesChecked > TimeSpan.FromMinutes(10)) _ = CheckDrives(); } };
        StateChanged += (_, _) => MarkOpen();
        Closing += (_, e) => { KeepPlacement(); if (!exiting) { e.Cancel = true; Hide(); GoHome(); } }; // opened again, it starts from the job
        // a window handle even while hidden in the tray, to hear about drives being plugged in
        var hwnd = new WindowInteropHelper(this).EnsureHandle();
        HwndSource.FromHwnd(hwnd).AddHook(DeviceChanges);
    }

    // ---- the editor ----

    // Segmented controls: save the Tag of the button the user checks.
    void Bind(Panel bar, Action<string> set)
    {
        foreach (RadioButton r in bar.Children)
            r.Checked += (_, _) => { if (loading) return; set((string)r.Tag); Save(); Refresh(); };
    }

    static void Select(Panel bar, string value)
    {
        foreach (RadioButton r in bar.Children) r.IsChecked = (string)r.Tag == value;
    }

    void ShowJob()
    {
        loading = true;
        NameBox.Text = job.Name;
        SourceList.ItemsSource = job.Sources;
        SourceList.Items.Refresh();
        DestBox.Text = job.Destination;
        Select(FormatBar, job.Format);
        Select(CompressionPanel, job.Compression.ToString());
        Select(DumpsPanel, job.Dumps.ToString());
        Select(IntervalPanel, job.IntervalHours.ToString());
        Select(DayPanel, ((int)job.Day).ToString());
        ShowTime();
        Select(KeepBar, job.SmartKeep ? "Smart" : "Last");
        KeepBox.Text = job.Keep.ToString();
        ExcludeBox.Text = string.Join("; ", job.Exclude);
        RealTimeBox.IsChecked = job.RealTime;
        DriveBox.IsChecked = job.OnDriveConnected;
        OpenFilesBox.IsChecked = job.OpenFiles;
        PasswordBox.Clear();
        PasswordAgain.Clear();
        loading = false;
        Refresh();
        ShowDrives();
        ShowEject();
    }

    void JobList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (JobList.SelectedItem is not Job j) return;
        if (showing) return; // Show marks the job on its pages
        job = j;
        if (page == "Setup") Show(page); else GoHome();
        ShowJob();
    }

    void Refresh()
    {
        EmptyHint.Visibility = job.Sources.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        var zip = job.Format != "Folders";
        // A dump that goes straight into the archive (Engine.Dump) has its own levels; the files' row shows only where the job
        // has files too, and then the dumps' row is told apart by its name.
        bool Dumped(string source) => !job.OpenFiles && Databases.Link(app.Databases, source) is { } l && Databases.Streamed(l, true);
        var dumps = zip && job.Sources.Any(Dumped);
        var files = zip && (!dumps || !job.Sources.All(Dumped));
        CompressionLabel.Visibility = CompressionBar.Visibility = files ? Visibility.Visible : Visibility.Collapsed;
        DumpsLabel.Visibility = DumpsBar.Visibility = dumps ? Visibility.Visible : Visibility.Collapsed;
        DumpsLabel.Text = files ? "DATABASES" : "COMPRESSION";
        PasswordLabel.Visibility = PasswordRow.Visibility = job.Format == "Encrypted" ? Visibility.Visible : Visibility.Collapsed;
        PasswordState.Text = job.Password == "" ? "Not set yet." : "Saved.";
        PasswordState.SetResourceReference(TextBlock.ForegroundProperty, job.Password == "" ? "Warn" : "Dim");
        KeepBox.Visibility = job.SmartKeep ? Visibility.Collapsed : Visibility.Visible;
        KeepText.Text = job.SmartKeep ? "All from the last 24 h, one a day for a month, one a week for a year." : "backups";
        DeleteJobButton.IsEnabled = app.Jobs.Count > 1 && running != job;
        EjectButton.IsEnabled = cts == null;

        ShowBanner();

        var timed = job.IntervalHours is 24 or 168;
        WhenRow.Visibility = timed ? Visibility.Visible : Visibility.Collapsed;
        DayBar.Visibility = job.IntervalHours == 168 ? Visibility.Visible : Visibility.Collapsed;

        var last = job.LastRun is DateTime l ? Times.Show(l) : "never";
        var when = new List<string>();
        var overdue = Overdue(job);
        var waiting = overdue && Drives.Missing(job);
        if (Schedule.Next(job.IntervalHours, job.At, job.Day, job.LastRun, job.Since) is DateTime due)
        {
            if (job.RetryAfter > due) due = job.RetryAfter;
            when.Add(waiting ? "when the drive is connected" : due <= DateTime.Now ? "within a minute" : (job.IntervalHours == 168 ? $"{due:ddd} " : "") + Times.Show(due));
        }
        if (job.RealTime) when.Add("on changes");
        if (job.OnDriveConnected && !waiting) when.Add("when the drive is plugged in");
        Summary.Text = $"Last backup {last}  ·  Next {(when.Count == 0 ? "manual only" : string.Join(", ", when))}";

        SkipButton.Visibility = overdue && running != job ? Visibility.Visible : Visibility.Collapsed;
        if (cts != null) return;
        var problem = Problem(job) ?? (waiting ? $"Waiting for the backup drive ({Path.GetPathRoot(job.Destination)}), which isn't connected." : null);
        Status.Text = problem ?? note ?? job.LastResult + (Unpluggable(job) ? "  ·  safe to unplug the drive" : "");
        Status.SetResourceReference(TextBlock.ForegroundProperty, problem != null ? "Warn" : "Dim");
        TrayText(TrayTip.Text(app.Jobs, DateTime.Now, Problem, Drives.Missing, j => Unpluggable(j) && !Drives.Missing(j)));
    }

    static string? Problem(Job j) =>
        Engine.Problem(j.Sources, j.Destination)
        ?? (j.Format == "Encrypted" && j.Password == "" ? "Set a password for the encrypted backups." : null);

    void UpdateJobStatuses()
    {
        foreach (var j in app.Jobs)
            j.Status = j == running ? "Running…"
                : Problem(j) is string p ? p
                : j.LastRun is DateTime l ? $"{Times.Show(l)} · {(j.LastResult.StartsWith("Failed") ? "failed" : j.LastResult.StartsWith("Cancelled") ? "cancelled" : j.LastResult.Contains("skipped") ? "files skipped" : "successful")}"
                : "Not backed up yet";
        MarkDrives();
        SortJobs();
        SortButton.Visibility = app.Jobs.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    // set anew each time: a list with a sort of its own doesn't read app.Jobs again on Refresh
    void SortJobs()
    {
        var place = JobList.Items.IndexOf(job);
        ((ListCollectionView)CollectionViewSource.GetDefaultView(app.Jobs)).CustomSort = JobOrder.By(app.JobOrder, app.Jobs);
        if (JobList.Items.IndexOf(job) != place) Dispatcher.BeginInvoke(() => JobList.ScrollIntoView(job), DispatcherPriority.Background); // it moved: the list follows it, once its rows are made again
        foreach (MenuItem m in SortButton.ContextMenu.Items)
            if (m.IsChecked = (string)m.Tag == app.JobOrder) SortButton.Content = $"{m.Header} ▾";
        AutomationProperties.SetName(SortButton, $"Sort jobs: {SortButton.Content}".TrimEnd(' ', '▾'));
    }

    void Sort_Click(object sender, RoutedEventArgs e)
    {
        SortButton.ContextMenu.PlacementTarget = SortButton;
        SortButton.ContextMenu.IsOpen = true;
    }

    void SortBy_Click(object sender, RoutedEventArgs e)
    {
        app.JobOrder = (string)((MenuItem)sender).Tag;
        SortJobs();
        Store.Save(app);
    }

    void Save()
    {
        Store.Save(app);
        Ecosystem.WriteJobs(app.Jobs.Select(j => j.Shared()));
        UpdateJobStatuses();
    }

    // A new schedule counts from now: a time already past today waits for tomorrow instead of running at once.
    void Rescheduled()
    {
        job.Since = DateTime.Now;
        job.RetryAfter = default;
    }

    // What or where changed on a job that never ran: it counts from now, so finishing a job's setup never starts it.
    static void Edited(Job j)
    {
        if (j.LastRun == null) j.Since = DateTime.Now;
    }

    void ShowTime()
    {
        TimeBox.Text = Times.Clock(job.At);
        Select(HalfPanel, job.At < 720 ? "AM" : "PM");
    }

    // ---- the colours, dates and times: as in Windows, unless chosen here ----

    void FillFormats()
    {
        var example = DateTime.Now;
        void Add(string part, string value, string header)
        {
            var item = new MenuItem { Header = header, Tag = (part, value) };
            item.Click += (_, _) =>
            {
                if (part == "theme") app.Theme = value; else if (part == "day") app.DateFormat = value; else app.TimeFormat = value;
                Store.Save(app);
                theme = app.Theme;
                Tint();
                UseFormats();
                loading = true;
                ShowTime();
                loading = false;
                UpdateJobStatuses();
                Refresh();
                ShowDrives();
                SnapshotList.Items.Refresh();
                VersionList.Items.Refresh();
                HistoryList.Items.Refresh();
            };
            FormatsButton.ContextMenu.Items.Add(item);
        }
        Add("theme", "", "Theme: matches Windows");
        foreach (var one in new[] { "Light", "Dark" }) Add("theme", one, one);
        FormatsButton.ContextMenu.Items.Add(new Separator());
        Add("day", "", $"Date: matches Windows ({example:d})");
        foreach (var day in Times.Days) Add("day", day, example.ToString("d", Times.Made(day, "")));
        FormatsButton.ContextMenu.Items.Add(new Separator());
        Add("clock", "", $"Time: matches Windows ({example:t})");
        foreach (var clock in new[] { "12", "24" }) Add("clock", clock, example.ToString("t", Times.Made("", clock)));
    }

    void UseFormats()
    {
        Times.Use(app.DateFormat, app.TimeFormat);
        foreach (var m in FormatsButton.ContextMenu.Items.OfType<MenuItem>())
            m.IsChecked = ((string, string))m.Tag is var (part, value) && value == (part == "theme" ? app.Theme : part == "day" ? app.DateFormat : app.TimeFormat);
        FormatsSaid.Text = $"{(app.Theme == "" ? "Matches Windows" : app.Theme)}  ·  {Times.Show(DateTime.Now)}";
        HalfBar.Visibility = Times.TwelveHour ? Visibility.Visible : Visibility.Collapsed;
        AmButton.Content = Times.Format.AMDesignator;
        PmButton.Content = Times.Format.PMDesignator;
    }

    void Formats_Click(object sender, RoutedEventArgs e)
    {
        FormatsButton.ContextMenu.PlacementTarget = FormatsButton;
        FormatsButton.ContextMenu.IsOpen = true;
    }

    void TimeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (Times.Minutes(TimeBox.Text, Times.TwelveHour ? job.At >= 720 : null) is int at && at != job.At)
        {
            job.At = at;
            Rescheduled();
            Save();
        }
        ShowTime();
        Refresh();
    }

    void TimeBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) TimeBox_LostFocus(sender, e); }

    void NameBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var name = NameBox.Text.Trim();
        if (name != "" && name != job.Name) { job.Name = name; Save(); }
        NameBox.Text = job.Name;
    }

    void NewJob_Click(object sender, RoutedEventArgs e)
    {
        var j = new Job { Name = $"Backup {app.Jobs.Count + 1}" };
        app.Jobs.Add(j);
        Save();
        JobList.SelectedItem = j;
        JobList.ScrollIntoView(j);
        NameBox.Focus();
        NameBox.SelectAll();
    }

    /// A job for what another program handed over (File Labs' "Back up with Backup Labs"): the paths
    /// become its sources and the window opens on it, waiting for a destination. A line holding a whole
    /// job (`--job-from`, see Ecosystem) creates that job, or updates it when its id is already here.
    internal void NewJobFor(IEnumerable<string> items)
    {
        var list = items.ToList();
        foreach (var spec in list.Where(l => l.StartsWith('{')).Select(Ecosystem.ReadSpec).OfType<JobSpec>()) JobFrom(spec);
        // "run:<id>": back it up now (BackupLabs.exe --run, see Headless in Program.cs)
        foreach (var r in list.Where(l => l.StartsWith("run:")))
            if (app.Jobs.FirstOrDefault(x => x.Id == r[4..]) is Job rj) RunRequested(rj);
        // "job:<id>": that job on screen, as it is
        if (list.LastOrDefault(l => l.StartsWith("job:")) is string ask && app.Jobs.FirstOrDefault(x => x.Id == ask[4..]) is Job asked)
        {
            job = asked;
            GoHome();
            ShowJob();
            ShowWindow();
        }
        // "open:<file>": a backup opened from Explorer (checked in Program: an existing .bkl or .zip)
        if (list.LastOrDefault(l => l.StartsWith("open:")) is string file) OpenBackup(file[5..]);
        var sources = Ecosystem.Existing(list.Where(l => !l.StartsWith('{') && !l.StartsWith("job:") && !l.StartsWith("open:")));
        if (sources.Count == 0) return;
        var j = BlankJob();
        j.Name = FolderName(sources[0]);
        j.Sources.AddRange(sources);
        Bring(j);
    }

    void JobFrom(JobSpec spec)
    {
        var j = spec.Id == null ? null : app.Jobs.FirstOrDefault(x => x.Id == spec.Id);
        if (j == null)
        {
            j = BlankJob();
            if (spec.Id != null) j.Id = spec.Id;
            j.Name = spec.Name != "" ? spec.Name : FolderName(spec.Sources[0]);
        }
        // the sources are replaced; destination, schedule and name stay the user's
        j.Sources.Clear();
        j.Sources.AddRange(spec.Sources);
        Bring(j);
    }

    // the untouched job a fresh install starts with is filled in, not left empty beside a new one
    Job BlankJob()
    {
        var j = app.Jobs.FirstOrDefault(x => x.Sources.Count == 0 && x.Destination == "" && x.LastRun == null);
        if (j == null) app.Jobs.Add(j = new Job());
        return j;
    }

    static string FolderName(string path) => Path.GetFileName(path.TrimEnd('\\')) is { Length: > 0 } name ? name : path;

    // saved, selected and on screen, focus on the destination
    void Bring(Job j)
    {
        Edited(j);
        Save();
        Watch();
        job = j;
        Show("Setup");
        JobList.ScrollIntoView(j);
        ShowJob();
        ShowWindow();
        DestBox.Focus();
    }

    // One job for the settings and data of our apps on this PC, waiting for a destination; a second click opens it.
    void AppsJob_Click(object sender, RoutedEventArgs e)
    {
        var j = app.Jobs.FirstOrDefault(x => x.Id == Ecosystem.AppsJobId);
        if (j == null)
        {
            var (sources, exclude) = Ecosystem.AppsJob();
            j = BlankJob();
            j.Id = Ecosystem.AppsJobId;
            j.Name = "Protagonist Labs apps";
            j.Sources = sources;
            j.Exclude = exclude;
            j.IntervalHours = 24;
            Store.Log($"{j.Name}: job made with {sources.Count} folders, {exclude.Count} caches left out");
        }
        Bring(j);
    }

    void DeleteJob_Click(object sender, RoutedEventArgs e)
    {
        if (app.Jobs.Count < 2 || running == job) return;
        if (!Ask.Yes(this, "Delete job", $"Delete the job \"{job.Name}\"? Its backups stay where they are.")) return;
        app.Jobs.Remove(job);
        Save();
        Watch();
        JobList.SelectedItem = JobList.Items[0];
        GoHome();
    }

    void Add_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Choose folders to back up", Multiselect = true };
        if (dlg.ShowDialog(this) == true) AddSources(dlg.FolderNames);
    }

    void AddFiles_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "Choose files to back up", Multiselect = true };
        if (dlg.ShowDialog(this) == true) AddSources(dlg.FileNames);
    }

    void AddSources(IEnumerable<string> paths)
    {
        foreach (var f in paths)
            if (!job.Sources.Contains(f, StringComparer.OrdinalIgnoreCase)) job.Sources.Add(f);
        Edited(job);
        SourceList.Items.Refresh();
        Save();
        Watch();
        Refresh();
        ShowDrives();
    }

    void NetLabs_Click(object sender, RoutedEventArgs e)
    {
        NetLabsPcItem.IsEnabled = NetLabs.PcInstalled();
        NetLabsPcItem.Header = NetLabsPcItem.IsEnabled ? "Net Labs on this PC" : "Net Labs on this PC (not installed)";
        NetLabsButton.ContextMenu.PlacementTarget = NetLabsButton;
        NetLabsButton.ContextMenu.IsOpen = true;
    }

    void NetLabsPc_Click(object sender, RoutedEventArgs e)
    {
        try { NetLabs.ExportPc(); }
        catch (Exception x) when (x is InvalidOperationException or IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            Status.Text = x.Message; Status.SetResourceReference(TextBlock.ForegroundProperty, "Warn"); return;
        }
        AddSources(new[] { NetLabs.PcFolder });
    }

    async void NetLabsHome_Click(object sender, RoutedEventArgs e)
    {
        if (ConnectHome(null, null) is not HomeLink link) return;
        try { await NetLabs.ExportHome(link); }
        catch (InvalidOperationException x) { Status.Text = x.Message; Status.SetResourceReference(TextBlock.ForegroundProperty, "Warn"); return; }
        AddSources(new[] { NetLabs.HomeFolder(new Uri(link.Address)) });
    }

    /// A Homeport server's apps, fetched at each run. Opens on the server selected in the list, or the one added last.
    void Homeport_Click(object sender, RoutedEventArgs e)
    {
        var before = app.Homeports.LastOrDefault(h => Homeport.FolderFor(new Uri(h.Address)) == SourceList.SelectedItem as string) ?? app.Homeports.LastOrDefault();
        var dlg = new HomeDialog(this, homeport: true, before: before);
        var added = dlg.ShowDialog() == true;
        if (dlg.Link is not HomeLink link) return;
        if (!added)
        {
            // cancelled after a new key was made: Homeport dropped the earlier one, so a server in use takes the new one
            if (app.Homeports.FirstOrDefault(h => h.Address == link.Address) is HomeLink used) { used.Key = link.Key; Save(); }
            return;
        }
        app.Homeports.RemoveAll(h => h.Address == link.Address);
        app.Homeports.Add(link);
        AddSources(new[] { Homeport.FolderFor(new Uri(link.Address)) }); // saves too
        Store.Log($"Homeport at {new Uri(link.Address).Authority}: connected" + (link.Skip.Count > 0 ? $", without {string.Join(", ", link.Skip.Select(k => k[2..]))}" : ""));
    }

    /// The connect dialog; its key replaces one kept for the same address.
    HomeLink? ConnectHome(string? address, string? why)
    {
        var dlg = new HomeDialog(this, address, why);
        if (dlg.ShowDialog() != true || dlg.Link is not HomeLink link) return null;
        app.Homes.RemoveAll(h => h.Address == link.Address);
        app.Homes.Add(link);
        Save();
        Store.Log($"Net Labs Home at {new Uri(link.Address).Authority}: connected");
        return link;
    }

    /// A database server and the databases ticked on it; adding the same server again changes which. The folder and its
    /// note are made now, so the job has its source; the databases are saved at each run.
    void Databases_Click(object sender, RoutedEventArgs e)
    {
        var before = app.Databases.FirstOrDefault(d => job.Sources.Any(s => string.Equals(s, d.Folder, StringComparison.OrdinalIgnoreCase)));
        if (ConnectDb(before, null, true) is not DbLink link) return;
        try { Databases.WriteMarker(link); }
        catch (Exception x) when (x is IOException or UnauthorizedAccessException) { Status.Text = x.Message; Status.SetResourceReference(TextBlock.ForegroundProperty, "Warn"); return; }
        SourceList.Items.Refresh(); // the row of a server added again names its databases anew
        AddSources(new[] { link.Folder });
    }

    /// The database dialog; its sign-in replaces one kept for the same server.
    DbLink? ConnectDb(DbLink? before, string? why, bool pick)
    {
        var dlg = new DbDialog(this, before, why, pick);
        if (dlg.ShowDialog() != true || dlg.Link is not DbLink link) return null;
        app.Databases.RemoveAll(d => string.Equals(d.Folder, link.Folder, StringComparison.OrdinalIgnoreCase));
        app.Databases.Add(link);
        Save();
        Store.Log($"{Databases.Name(link.Kind)} at {link.Server}: connected, {string.Join(", ", link.Names)}");
        return link;
    }

    /// After a restore to the original places: the database files it wrote go back on their server, after asking, since each
    /// replaces the database there. `only`, a file name: just that one (a single file restored).
    async Task PutBackDatabases(string folder, string? only = null)
    {
        if (Databases.ReadMarker(folder) is not DbLink saved) return;
        var names = saved.Names.Where(n => only == null ? File.Exists(Path.Combine(folder, Databases.FileFor(saved.Kind, n)))
            : string.Equals(Databases.FileFor(saved.Kind, n), only, StringComparison.OrdinalIgnoreCase)).ToList();
        if (names.Count == 0) return;
        var server = $"{Databases.Name(saved.Kind)} at {saved.Server}";
        if (!Ask.Yes(this, "Databases", $"Put {string.Join(", ", names)} back on {server}? Each database there is replaced with the backup's, "
                + "and what changed in it since is lost. Whoever is connected to it is disconnected.", warning: true)) return;
        var link = app.Databases.FirstOrDefault(d => string.Equals(d.Folder, Path.GetFullPath(folder).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase))
                   ?? ConnectDb(saved, "Sign in to put the databases back on it.", false);
        if (link == null) return;
        var done = new List<string>();
        foreach (var name in names)
        {
            Status.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
            Status.Text = $"Putting {name} back on {server}…";
            try { await Databases.Restore(link, folder, name, CancellationToken.None); done.Add(name); }
            catch (Exception x) when (x is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                note = $"{server}: {name} not put back: {x.Message}";
                Store.Log(note);
                Refresh();
                return;
            }
        }
        note = $"{server}: {string.Join(", ", done)} put back";
        Store.Log(note);
        Refresh();
    }

    /// After a restore to the original places: the Net Labs folders it wrote are sent back where they came from, each
    /// after asking, since they replace what Net Labs or Net Labs Home has now.
    async Task PutBackNetLabs(IEnumerable<string> folders)
    {
        foreach (var folder in folders.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            string said;
            try
            {
                if (File.Exists(Path.Combine(folder, NetLabs.PcSettings)) && string.Equals(folder.TrimEnd('\\'), NetLabs.PcFolder, StringComparison.OrdinalIgnoreCase))
                {
                    if (!Ask.Yes(this, "Net Labs", "Put Net Labs' settings from this backup back on this PC? Its rules, lists, switches and other settings are replaced. "
                            + "Net Labs' service restarts, and Windows asks for administrator permission.")) continue;
                    var id = Guid.NewGuid().ToString("N");
                    File.WriteAllText(Elevated.FileFor(id, "request"), Path.Combine(folder, NetLabs.PcSettings));
                    await Elevate(id, $"--elevated-netlabs {id}", (_, _) => { }, CancellationToken.None,
                        "Administrator permission was declined, so Net Labs' settings weren't put back.");
                    said = "Net Labs: settings put back, its service restarted.";
                }
                else if (File.Exists(Path.Combine(folder, NetLabs.HomeBackup)))
                {
                    var address = File.ReadAllText(Path.Combine(folder, NetLabs.HomeAddress)).Trim();
                    var authority = new Uri(address).Authority;
                    if (!Ask.Yes(this, "Net Labs Home", $"Put this backup back on Net Labs Home at {authority}? Its filter lists, custom rules, records, profiles, "
                            + "devices' names and DHCP settings are replaced with the backup's. Its password and keys stay as they are.")) continue;
                    var link = app.Homes.FirstOrDefault(h => h.Address == address) ?? ConnectHome(address, "Connect to put the backup back on it.");
                    if (link == null) continue;
                    try { said = await NetLabs.RestoreHome(link, folder); }
                    catch (NetLabs.KeyRefused x)
                    {   // reinstalled since, or the key removed: a new key, and the restore once more
                        if (ConnectHome(address, x.Message) is not HomeLink again) continue;
                        said = await NetLabs.RestoreHome(again, folder);
                    }
                    said = $"Net Labs Home at {authority}: {said}";
                }
                else continue;
            }
            catch (Exception x) when (x is InvalidOperationException or IOException or UnauthorizedAccessException or JsonException or UriFormatException)
            {
                said = $"{NetLabs.Label(folder)}: not put back: {x.Message}";
            }
            Store.Log(said);
            note = said;
            Refresh();
        }
    }

    void Remove_Click(object sender, RoutedEventArgs e)
    {
        foreach (var f in SourceList.SelectedItems.Cast<string>().ToList()) job.Sources.Remove(f);
        Edited(job);
        SourceList.Items.Refresh();
        Save();
        Watch();
        Refresh();
        ShowDrives();
    }

    void SourceList_SelectionChanged(object sender, SelectionChangedEventArgs e) => RemoveButton.IsEnabled = SourceList.SelectedItems.Count > 0;
    void SourceList_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Delete) Remove_Click(sender, e); }

    void Browse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Where should backups be saved?" };
        if (dlg.ShowDialog(this) != true) return;
        DestBox.Text = dlg.FolderName;
        DestBox_LostFocus(sender, e);
    }

    void DestBox_LostFocus(object sender, RoutedEventArgs e)
    {
        var dest = DestBox.Text.Trim();
        if (dest == job.Destination) return;
        job.Destination = dest;
        job.DestVolume = Drives.Volume(dest);
        job.RetryAfter = default;
        Edited(job);
        Save();
        Refresh();
        ShowDrives();
        ShowEject();
    }

    /// Eject is there for a USB drive that is connected; asking Windows takes a moment, so not on this thread.
    async void ShowEject()
    {
        var dest = job.Destination;
        var usb = await Task.Run(() => Drives.Usb(dest));
        if (dest == job.Destination) EjectButton.Visibility = usb ? Visibility.Visible : Visibility.Collapsed;
    }

    async void Eject_Click(object sender, RoutedEventArgs e)
    {
        if (cts != null) return;
        var dest = job.Destination;
        var root = Path.GetPathRoot(dest)!.TrimEnd('\\');
        var backedUp = Backed(job);
        cts = new CancellationTokenSource(); // no backup starts meanwhile
        RunButton.IsEnabled = false;
        Refresh();
        Status.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        Status.Text = $"Ejecting {root}…";
        foreach (var w in watchers) w.Dispose(); // a folder watched on that drive would keep it
        watchers.Clear();
        var gone = await Task.Run(() => Drives.Eject(dest));
        Watch();
        cts.Dispose();
        cts = null;
        RunButton.IsEnabled = true;
        if (gone) Store.Log($"{root} ejected");
        Refresh();
        ShowEject();
        Pump();
        if (gone) Ask.Say(this, $"{root} Safe to remove backup drive", backedUp ? "The last backup completed successfully, and Windows has released the drive." : "Windows has released the drive.");
        else Ask.Say(this, $"{root} is still in use", "Windows didn't let go of the drive. Close the files and folders that are open from it, then try again.");
    }

    // In File Labs, the sister app, when it is installed: found through its card, else the uninstall entry its
    // installer writes ("never change AppId", its script says), per machine or per user. Otherwise in whatever opens folders
    // on this PC, which is File Explorer unless the user chose something else.
    void Open_Click(object sender, RoutedEventArgs e)
    {
        if (!Directory.Exists(job.Destination)) return;
        var exe = FileLabsExe();
        if (exe == null)
        {
            Process.Start(new ProcessStartInfo(job.Destination) { UseShellExecute = true });
            return;
        }
        // ArgumentList, not a quoted string: a drive root ends in a backslash, which would escape the closing quote
        var start = new ProcessStartInfo(exe);
        start.ArgumentList.Add(job.Destination);
        Process.Start(start);
    }

    static string? FileLabsExe() => Ecosystem.Exe("filelabs") ?? Ecosystem.Uninstalled("{7E4C2B9A-3F1D-4C8E-9A6B-51D0C2E8F4A7}_is1");

    // ---- Works with: the sister apps that add something here, one quiet line each ----

    static readonly (string Id, string Name)[] Paid = { ("shelf", "Shelf"), ("stash", "Stash"), ("frostpane", "Frostpane"), ("reel", "Reel"), ("planner", "Planner"), ("reminder", "Reminder") };

    static string Page(string id, string? code = null) =>
        $"https://protagonistlabs.app/{id}/?{(code == null ? "" : $"code={code}&")}utm_source=backuplabs&utm_medium=app&utm_campaign=works-with";

    void ShowWorksWith()
    {
        var (installed, bought) = Ecosystem.Sisters();
        AppsJobButton.Visibility = installed.Any(id => id != "backuplabs") || app.Jobs.Any(j => j.Id == Ecosystem.AppsJobId) ? Visibility.Visible : Visibility.Collapsed;
        WorksWith.Inlines.Clear();
        WorksWith.Inlines.Add("Backup Labs also works with ");
        // the name links to the app's page; what the two do together is in the tooltip
        void Sister(string id, string name, bool here, string does, string would, string after)
        {
            var link = SiteLink(name, Page(id));
            link.ToolTip = here ? does : would;
            WorksWith.Inlines.Add(link);
            WorksWith.Inlines.Add(after);
        }
        Sister("shelf", "Shelf", installed.Contains("shelf"), "Keeps the game saves job in step with your games", "Would back up every game's saves in one job", ", ");
        Sister("stash", "Stash", installed.Contains("stash"), "Its Thunderbird and Firefox backups get versions here, on another disk or NAS", "Its Thunderbird and Firefox backups would get versions here, on another disk or NAS", ", ");
        Sister("filelabs", "File Labs", installed.Contains("filelabs") || FileLabsExe() != null, "Opens your backups", "Would open your backups", ", and ");
        // SpaceScan: its name opens it on the job's backup drive, when it is here
        if (Ecosystem.Exe("spacescan") is string spaceScan)
        {
            var link = new Hyperlink(new Run("SpaceScan")) { Style = (Style)FindResource("Quiet"), FontWeight = FontWeights.SemiBold, ToolTip = "Shows what fills the backup drive, and names your backup folders" };
            link.Click += (_, _) => OpenInSpaceScan(spaceScan, job.Destination);
            WorksWith.Inlines.Add(link);
            WorksWith.Inlines.Add(".");
        }
        else Sister("spacescan", "SpaceScan", false, "", "Would show what fills the backup drive", ".");

        var offers = Paid.Where(p => !installed.Contains(p.Id)).Take(4).ToList();
        if (bought && offers.Count > 0)
        {
            WorksWith.Inlines.Add(new LineBreak());
            WorksWith.Inlines.Add("Owners of one of our apps get 30% off the others: ");
            for (int i = 0; i < offers.Count; i++)
            {
                if (i > 0) WorksWith.Inlines.Add(" · ");
                WorksWith.Inlines.Add(SiteLink(offers[i].Name, Page(offers[i].Id, offers[i].Id == "shelf" ? "SECOND30SHELF" : "SECOND30")));
            }
        }
    }

    /// SpaceScan scanning the backup folder, or its drive when the folder isn't there (yet).
    static void OpenInSpaceScan(string exe, string destination)
    {
        var path = Directory.Exists(destination) ? destination : Path.IsPathFullyQualified(destination) ? Path.GetPathRoot(destination) : null;
        var start = new ProcessStartInfo(exe);
        if (path != null && Directory.Exists(path)) start.ArgumentList.Add(path); // ArgumentList: a drive root ends in a backslash
        Process.Start(start);
    }

    Hyperlink SiteLink(string text, string url)
    {
        var link = new Hyperlink(new Run(text)) { Style = (Style)FindResource("Quiet"), FontWeight = FontWeights.SemiBold };
        link.Click += (_, _) => Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        return link;
    }

    void Log_Click(object sender, RoutedEventArgs e)
    {
        if (File.Exists(Store.LogPath)) Process.Start(new ProcessStartInfo(Store.LogPath) { UseShellExecute = true });
    }

    void KeepBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (int.TryParse(KeepBox.Text, out var n) && n >= 1 && n != job.Keep) { job.Keep = n; Save(); }
        KeepBox.Text = job.Keep.ToString();
    }

    void ExcludeBox_LostFocus(object sender, RoutedEventArgs e)
    {
        job.Exclude = Engine.ParsePatterns(ExcludeBox.Text);
        ExcludeBox.Text = string.Join("; ", job.Exclude);
        Save();
    }

    void SavePassword_Click(object sender, RoutedEventArgs e)
    {
        if (PasswordBox.Password.Length < 8) { PasswordState.Text = "Use at least 8 characters."; PasswordState.SetResourceReference(TextBlock.ForegroundProperty, "Warn"); return; }
        if (PasswordBox.Password != PasswordAgain.Password) { PasswordState.Text = "The two passwords differ."; PasswordState.SetResourceReference(TextBlock.ForegroundProperty, "Warn"); return; }
        var changed = job.Password != "";
        job.Password = Crypto.Protect(PasswordBox.Password);
        PasswordBox.Clear();
        PasswordAgain.Clear();
        Save();
        Refresh();
        if (changed) PasswordState.Text = "Saved. Older backups still open only with the password they were made with.";
    }

    void Triggers_Click(object sender, RoutedEventArgs e)
    {
        job.RealTime = RealTimeBox.IsChecked == true;
        job.OnDriveConnected = DriveBox.IsChecked == true;
        job.OpenFiles = OpenFilesBox.IsChecked == true;
        if (job.OnDriveConnected && job.DestVolume == "") job.DestVolume = Drives.Volume(job.Destination);
        Save();
        Watch();
        Refresh();
    }

    void Autostart_Click(object sender, RoutedEventArgs e) => SetAutostart(AutostartBox.IsChecked == true);

    async void AutoUpdate_Click(object sender, RoutedEventArgs e)
    {
        app.AutoUpdate = AutoUpdateBox.IsChecked == true;
        Save();
        await CheckForUpdate(manual: false);
    }

    /// Installing them by itself is for the whole PC and includes looking for them.
    void ShowUpdateChoice()
    {
        var installs = AutoInstall.On;
        AutoInstallBox.IsChecked = installs;
        AutoUpdateBox.IsChecked = installs || app.AutoUpdate;
        AutoUpdateBox.IsEnabled = !installs;
    }

    async void AutoInstall_Click(object sender, RoutedEventArgs e)
    {
        AutoInstallBox.IsEnabled = false;
        var said = await AutoInstall.Ask(AutoInstallBox.IsChecked == true);
        AutoInstallBox.IsEnabled = true;
        ShowUpdateChoice();
        if (said != null) Ask.Say(this, "Install updates automatically", said);
    }

    static void SetAutostart(bool on)
    {
        if (Ecosystem.TestRoot != null) return; // a test copy must not repoint the user's own autostart entry
        using var key = Registry.CurrentUser.CreateSubKey(RunKey);
        if (on) key.SetValue(RunValue, $"\"{Ecosystem.SelfExe}\" --tray");
        else key.DeleteValue(RunValue, false);
    }

    // ---- when jobs run: schedule, changes, a drive plugged in, or by hand; one at a time ----

    bool Due(Job j)
    {
        if (DateTime.Now < j.RetryAfter || Problem(j) != null) return false;
        if (Drives.Missing(j)) return false; // waits for the drive
        if (j.Requested) return true;
        // changes made while the job was being set up don't count
        if (j.RealTime && j.ChangedAt > j.StartedAt && j.ChangedAt > j.Since && DateTime.Now - j.ChangedAt >= TimeSpan.FromMinutes(1)) return true;
        return Overdue(j);
    }

    static bool Overdue(Job j) =>
        Problem(j) == null && Schedule.Next(j.IntervalHours, j.At, j.Day, j.LastRun, j.Since) is DateTime next && DateTime.Now >= next;

    // The schedule counts from now, so the backup that is due (failed, or waiting for its drive) is dropped, after a restart too.
    void Skip_Click(object sender, RoutedEventArgs e)
    {
        Rescheduled();
        job.Requested = false;
        job.ToldMissing = false;
        job.LastResult = "Cancelled";
        Store.Log($"{job.Name}: the backup that was due is skipped");
        Save();
        Refresh();
    }

    /// A run asked for from outside: queued like "Back up now", or, when it cannot run now, a failed result at once,
    /// so whoever asked is not left waiting (a drive that isn't connected, no destination).
    void RunRequested(Job j)
    {
        var why = Problem(j) ?? (Drives.Missing(j) ? "the backup drive isn't connected" : null);
        if (why != null)
        {
            j.LastAttempt = DateTime.Now;
            j.LastResult = "Failed: " + why;
            Store.Log($"{j.Name}: backup asked for from the command line, not run: {why}");
            Save();
            Refresh();
            return;
        }
        j.Requested = true;
        j.RetryAfter = default;
        Pump();
    }

    void Pump()
    {
        // the update waits for those asked for (by hand, by a drive plugged in): they aren't saved, a scheduled one is due again after it
        if (cts != null || updating && !app.Jobs.Any(j => j.Requested && Due(j))) return;
        // said once, not at every check; a job set to run when its drive is plugged in expects the drive to be away
        foreach (var j in app.Jobs.Where(j => !j.ToldMissing && !j.OnDriveConnected && Overdue(j) && Drives.Missing(j)))
        {
            j.ToldMissing = true;
            Store.Log($"{j.Name}: a backup is due and waits for its drive ({j.Destination}), which isn't connected");
            Alert.Post($"{j.Name}: waiting for the backup drive", $"{Path.GetPathRoot(j.Destination)} isn't connected. The backup runs when it's back.");
        }
        var next = app.Jobs.FirstOrDefault(Due);
        if (next != null) _ = RunAsync(next);
    }

    void Watch()
    {
        foreach (var w in watchers) w.Dispose();
        watchers.Clear();
        foreach (var j in app.Jobs.Where(j => j.RealTime))
            foreach (var src in j.Sources.Where(s => Path.Exists(s) && !NetLabs.Is(s) && !Databases.Is(s) && !Homeport.Is(s))) // Net Labs', the databases' and Homeport's folders change only as a run writes them
            {
                // a single file is watched through its folder, by name
                bool file = File.Exists(src);
                var w = new FileSystemWatcher(file ? Path.GetDirectoryName(src)! : src)
                {
                    IncludeSubdirectories = !file,
                    NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size,
                    InternalBufferSize = 64 * 1024,
                };
                if (file) w.Filter = Path.GetFileName(src);
                FileSystemEventHandler changed = (_, e) => { if (!Engine.ExcludedPath(j.Exclude, e.FullPath)) j.ChangedAt = DateTime.Now; };
                w.Changed += changed; w.Created += changed; w.Deleted += changed;
                w.Renamed += (s, e) => changed(s, e);
                w.Error += (_, _) => j.ChangedAt = DateTime.Now; // buffer overflow: something changed, back up to be sure
                w.EnableRaisingEvents = true;
                watchers.Add(w);
            }
    }

    IntPtr DeviceChanges(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        const int WM_DEVICECHANGE = 0x219, DBT_DEVICEARRIVAL = 0x8000, DBT_DEVICEREMOVECOMPLETE = 0x8004, DBT_DEVTYP_VOLUME = 2;
        if (msg == WM_DEVICECHANGE && (int)wParam is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE && ClonePanel.Visibility == Visibility.Visible && !cloning)
        {   // a card or stick in or out: the clone panel's lists follow
            var later = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2) };
            later.Tick += (_, _) => { later.Stop(); if (!cloning) _ = RefreshDisks(); };
            later.Start();
        }
        if (msg == WM_DEVICECHANGE && (int)wParam is DBT_DEVICEARRIVAL or DBT_DEVICEREMOVECOMPLETE) { ShowEject(); _ = CheckDrives(); }
        if (msg == WM_DEVICECHANGE && (int)wParam == DBT_DEVICEARRIVAL && lParam != IntPtr.Zero && Marshal.ReadInt32(lParam, 4) == DBT_DEVTYP_VOLUME)
        {
            var settle = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) }; // let Windows finish mounting it
            settle.Tick += (_, _) =>
            {
                settle.Stop();
                foreach (var j in app.Jobs.Where(j => j.OnDriveConnected && Problem(j) == null && Drives.Present(j)))
                    if (j.LastRun is not DateTime last || DateTime.Now - last > TimeSpan.FromMinutes(10)) j.Requested = true;
                // a drive under its letter that isn't known: said once, or the job would wait for the old one without a word
                foreach (var j in app.Jobs.Where(j => j.OnDriveConnected && !j.ToldMissing && Problem(j) == null && !Drives.Present(j) && Drives.Volume(j.Destination) != ""))
                {
                    j.ToldMissing = true;
                    var root = Path.GetPathRoot(j.Destination);
                    Store.Log($"{j.Name}: not started, {root} isn't the drive it was set up with");
                    Alert.Post($"{j.Name}: is this the backup drive?", $"{root} is connected, but it isn't the drive this backup was set up with. If it is the right one, back up now and Backup Labs will know it.",
                        "Back up now", () => { Drives.Accept(j); j.Requested = true; j.RetryAfter = default; Pump(); });
                }
                Save();
                Pump();
            };
            settle.Start();
        }
        return IntPtr.Zero;
    }

    // ---- running: one backup or restore at a time, sharing the progress bar and the Cancel button ----

    Action<double, string> StartJob(Job j, bool restore, string start)
    {
        var doing = restore ? "restoring" : "backing up";
        running = j;
        cts = new CancellationTokenSource();
        RunButton.Content = "Cancel";
        RestoreTab.IsEnabled = false;
        ProgressLine.Value = 0;
        ProgressLine.Visibility = Visibility.Visible;
        Status.SetResourceReference(TextBlock.ForegroundProperty, "Dim");
        Status.Text = "Counting files…";
        UpdateJobStatuses();
        Refresh();
        Spin($"{j.Name}: {doing}…", restore);
        Store.Log(start);
        IProgress<(double f, string t)> p = new Progress<(double f, string t)>(x =>
        {
            ProgressLine.Value = x.f;
            // the backup is made, old ones are going: the clock stops, as nothing is being backed up now
            if (x.t.StartsWith(Engine.Made) && tray.Icon != icon) { spin.Stop(); tray.Icon = icon; }
            Status.Text = (app.Jobs.Count > 1 ? running!.Name + "  ·  " : "") + (x.f < 1 ? $"{x.f:P0}  ·  {x.t}" : x.t);
            TrayText($"{j.Name}: " + (x.f < 1 ? $"{doing}, {x.f:P0}" : char.ToLower(x.t[0]) + x.t[1..])); // 1: the files are done, x.t is what is left
        });
        return (f, t) => p.Report((f, t));
    }

    void EndJob()
    {
        cts!.Dispose();
        cts = null;
        running = null;
        RunButton.Content = "Back up now";
        RestoreTab.IsEnabled = true;
        ProgressLine.Visibility = Visibility.Collapsed;
        Spin(null);
        UpdateJobStatuses();
        Refresh();
    }

    async Task RunAsync(Job j)
    {
        j.Requested = false;
        j.ToldMissing = false;
        // the job Shelf made follows Shelf's list of save folders, so a game installed since is in it
        if (j.Id == Ecosystem.ShelfJobId && Ecosystem.ShelfSaves() is { } saves && !saves.SequenceEqual(j.Sources, StringComparer.OrdinalIgnoreCase))
        {
            j.Sources.Clear();
            j.Sources.AddRange(saves);
            if (j == job) SourceList.Items.Refresh();
            Watch();
            Store.Log($"{j.Name}: {saves.Count} save folders and files from Shelf");
        }
        // the job Stash made follows Stash's backup folder, moved there or not
        var before = string.Join("; ", j.Sources);
        if (Ecosystem.FollowStash(j.Id, j.Sources))
        {
            if (j == job) SourceList.Items.Refresh();
            Watch();
            Store.Log($"{j.Name}: Stash's backup folder is now {j.Sources[0]} (was {(before == "" ? "nothing" : before)})");
        }
        j.StartedAt = DateTime.Now;
        var began = Stopwatch.GetTimestamp(); // the history's "took": not the clock's, which a time change moves
        Drives.Present(j); // follow a USB drive to its current letter
        var progress = StartJob(j, false, $"{j.Name}: backup started ({j.Format.ToLowerInvariant()})");
        var token = cts!.Token;
        if (j == job) note = null;
        var (files, read, written, problem) = (0, 0L, 0L, (string?)null); // for the history; no problem named: the run didn't finish
        try
        {
            await NetLabs.Refresh(j.Sources, app.Homes);
            // A job with open files runs as administrator, and the dump tools, found on the PATH too, must never start with
            // those rights: its databases are saved as files here first, as in a job of folders.
            var o = j.Options();
            if (!j.OpenFiles) o = o with { Databases = app.Databases };
            await Databases.Refresh(j.Sources, app.Databases, o.Zip != null && !j.OpenFiles,
                app.Jobs.Where(x => x.Format == "Folders").SelectMany(x => x.Sources), progress, token);
            await Homeport.Refresh(j.Sources, app.Homeports, progress, token);
            var r = j.OpenFiles ? await RunElevated(j, progress, token) : await Task.Run(() => Engine.Run(o, Store.Log, progress, token));
            j.LastRun = DateTime.Now;
            j.DestVolume = Drives.Volume(j.Destination);
            j.LastBackup = Path.GetFileName(r.Snapshot);
            (files, read, written) = (r.Copied + r.Linked, r.BytesCopied + r.BytesLinked, o.Zip == null ? r.BytesCopied : new FileInfo(r.Snapshot).Length);
            j.LastResult = o.Zip == null
                ? $"{r.Copied:N0} copied ({Size(r.BytesCopied)}), {r.Linked:N0} unchanged"
                : $"{r.Copied:N0} files archived ({Size(r.BytesCopied)} → {Size(written)})";
            if (r.Failed > 0)
            {
                j.LastResult += $", {r.Failed:N0} skipped (see Log file)";
                Alert.Post($"{j.Name} finished with problems", $"{r.Failed:N0} items were skipped. Open the log for details.");
            }
            Store.Log($"{j.Name}: backup done: {Path.GetFileName(r.Snapshot)}: {j.LastResult}");
            problem = r.Failed > 0 ? $"{r.Failed:N0} skipped" : "";
        }
        catch (OperationCanceledException)
        {
            j.LastResult = "Cancelled";
            j.RetryAfter = DateTime.Now.AddHours(Math.Max(1, j.IntervalHours)); // skip this slot, don't restart in a minute
            j.Since = DateTime.Now;                                             // nor when the app starts again: RetryAfter isn't saved
            Store.Log($"{j.Name}: backup cancelled");
        }
        catch (Exception e) when (Engine.DiskFull(e) || e.Message == Elevated.DriveFull)
        {   // retrying in half an hour won't help: say so, and offer SpaceScan to see what fills the drive
            j.LastResult = "Failed: the backup drive is full";
            j.RetryAfter = DateTime.Now.AddHours(Math.Max(1, j.IntervalHours));
            Store.Log($"{j.Name}: backup failed: the backup drive is full ({j.Destination})");
            var spaceScan = Ecosystem.Exe("spacescan");
            var full = j.Destination;
            if (spaceScan != null) Alert.Post($"{j.Name}: the backup drive is full", "Click to see what fills it, in SpaceScan.", "Open SpaceScan", () => OpenInSpaceScan(spaceScan, full));
            else Alert.Post($"{j.Name}: the backup drive is full", "Free some space on it, or keep fewer backups.");
        }
        catch (Exception e)
        {
            j.LastResult = "Failed: " + e.Message;
            j.RetryAfter = DateTime.Now.AddMinutes(30);
            Store.Log($"{j.Name}: backup failed: {e}");
            j.ToldMissing = Drives.Missing(j); // unplugged during the backup: this alert says it
            Alert.Post($"{j.Name}: backup failed", e.Message
                + (!Overdue(j) ? "" : j.ToldMissing ? " Trying again when the drive is back." : " Retrying in 30 minutes."));
        }
        j.LastAttempt = DateTime.Now;
        j.Ran(new RunEntry(j.StartedAt, (int)Stopwatch.GetElapsedTime(began).TotalSeconds, files, read, written, problem ?? j.LastResult));
        Save();
        EndJob();
        if (j == job && page == "History") ShowHistory();
        _ = CheckDrives(); // it is awake now, and has less room
        Pump(); // another job may have come due meanwhile
    }

    // Open files: the same job in an elevated copy of the app (see Elevated in Program.cs).
    async Task<RunResult> RunElevated(Job j, Action<double, string> progress, CancellationToken token)
    {
        Store.Save(app); // the elevated copy reads the job from the settings file
        return (await Elevate(j.Id, $"--elevated-job {j.Id}", progress, token,
            "Administrator permission was declined, so open files couldn't be included.")).Result!;
    }

    /// Runs the elevated copy of the app (one UAC prompt) and follows it through the files it writes.
    async Task<Elevated.Outcome> Elevate(string id, string args, Action<double, string> progress, CancellationToken token, string declined)
    {
        string F(string kind) => Elevated.FileFor(id, kind);
        foreach (var kind in new[] { "progress", "cancel", "result" }) File.Delete(F(kind));
        Process process;
        try
        {
            process = Process.Start(new ProcessStartInfo(Ecosystem.SelfExe, args) { UseShellExecute = true, Verb = "runas" })!;
        }
        catch (Win32Exception e)
        {
            throw new InvalidOperationException(AutoInstall.Refusal(e, declined));
        }
        while (!process.HasExited)
        {
            await Task.Delay(250);
            if (token.IsCancellationRequested && !File.Exists(F("cancel"))) File.WriteAllText(F("cancel"), "");
            try
            {
                var parts = File.ReadAllText(F("progress")).Split('\n', 2);
                if (parts.Length == 2) progress(double.Parse(parts[0], CultureInfo.InvariantCulture), parts[1]);
            }
            catch (Exception e) when (e is IOException or FormatException) { } // not written yet, or mid-write
        }
        var outcome = File.Exists(F("result")) ? JsonSerializer.Deserialize<Elevated.Outcome>(File.ReadAllText(F("result"))) : null;
        foreach (var kind in new[] { "progress", "cancel", "result", "request" }) File.Delete(F(kind));
        if (outcome == null) throw new InvalidOperationException("The administrator copy of Backup Labs ended without a result.");
        if (outcome.Cancelled) throw new OperationCanceledException();
        if (outcome.Error != null) throw new InvalidOperationException(outcome.Error);
        return outcome;
    }

    internal static string Size(long b) => Engine.Size(b);

    void Run_Click(object sender, RoutedEventArgs e)
    {
        if (cts != null) { cts.Cancel(); Status.Text = "Cancelling…"; return; }
        job.Requested = true;
        job.RetryAfter = default;
        Drives.Accept(job);
        if (!Due(job)) { Status.Text = Problem(job) ?? (Drives.Missing(job) ? "The backup drive isn't connected." : ""); Status.SetResourceReference(TextBlock.ForegroundProperty, "Warn"); job.Requested = false; return; }
        Pump();
    }

    // ---- restore panel ----

    public sealed record Snapshot(string Path)
    {
        public string Name => System.IO.Path.GetFileName(Path);
        public string Label => When(Path, d => Times.Show(d, "T"));
        public bool Encrypted { get; } = Sealed(Path); // read once: it opens the file
        public string Detail
        {
            get
            {
                if (!Engine.IsArchive(Path)) return "folders";
                var f = new FileInfo(Path); // gone since it was listed (removed, or its drive unplugged): its size isn't known
                return (Encrypted ? "encrypted" : "zip") + (f.Exists ? " · " + Size(f.Length) : "");
            }
        }
    }

    // the header, not the name; a file that can't be read right now (a drive going away) lists as plain and says why at restore
    static bool Sealed(string snapshot)
    {
        try { return Engine.IsArchive(snapshot) && Engine.Encrypted(snapshot); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { return false; }
    }

    // a backup opened from Explorer may have been renamed: then its name stands in for its date
    static string When(string snapshot, Func<DateTime, string> show) =>
        Engine.IsStamp(Path.GetFileNameWithoutExtension(snapshot)) ? show(Engine.Date(snapshot)) : Path.GetFileName(snapshot);

    // A file of a backup, or with Dir one of its folders (only where one backup is walked through). Alone: one backup is
    // shown, so the file doesn't say which one it is from.
    public sealed record VersionItem(FileVersion V, bool Dir = false, bool Alone = false)
    {
        public string Name => Dir && !V.Rel.Contains('\\') ? V.OriginalPath : V.Name; // a drive, at the top of a backup, reads C:\
        public string Folder => Dir ? "Folder" : System.IO.Path.GetDirectoryName(V.OriginalPath) ?? "";
        public string When => Dir ? "" : Times.Show(V.Modified);
        public string Detail => Dir ? "" : Size(V.Size) + (Alone ? "" : $" · backup of {When(V.Snapshot, Times.Day)}");
        public ImageSource? Icon => TypeIcon(Dir ? null : System.IO.Path.GetExtension(V.Name));
        // what a screen reader says for the row
        public override string ToString() => Dir ? $"{Name}, folder" : $"{Name}, in {Folder}, changed {When}, {Detail}";
    }

    static readonly Dictionary<string, ImageSource?> typeIcons = new(StringComparer.OrdinalIgnoreCase);

    /// The icon Explorer shows for a file type, or for a folder (null), as this PC's apps registered it. Asked for by the
    /// extension alone: the file itself is in a backup, maybe inside an archive.
    static ImageSource? TypeIcon(string? extension)
    {
        const uint Directory = 0x10, Normal = 0x80, Icon = 0x100 /* the large one */, ByAttributes = 0x10;
        var key = extension ?? "\\";
        if (typeIcons.TryGetValue(key, out var known)) return known;
        var info = new ShellFileInfo();
        ImageSource? image = null;
        if (SHGetFileInfo("file" + extension, extension == null ? Directory : Normal, ref info, (uint)Marshal.SizeOf<ShellFileInfo>(), Icon | ByAttributes) != 0 && info.Icon != 0)
        {
            image = Imaging.CreateBitmapSourceFromHIcon(info.Icon, Int32Rect.Empty, null);
            image.Freeze();
            DestroyIcon(info.Icon);
        }
        return typeIcons[key] = image;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct ShellFileInfo
    {
        public nint Icon;
        public int Index;
        public uint Attributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string Type;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern nint SHGetFileInfo(string path, uint attributes, ref ShellFileInfo info, uint size, uint flags);
    [DllImport("user32.dll")] static extern bool DestroyIcon(nint icon);

    // A backup opened from Explorer, shown alone in the Restore panel wherever it is; null: the job's backups.
    // `opener` is the job whose destination holds it, if any: only then are the original places offered,
    // and its saved password is tried when none is typed.
    string? opened;
    Job? opener;

    void RestoreOpen_Click(object sender, RoutedEventArgs e)
    {
        opened = null;
        var list = Engine.Snapshots(job.Destination).Select(p => new Snapshot(p)).Reverse().ToList();
        ShowSnapshots(list, $"{list.Count} backup{(list.Count == 1 ? "" : "s")} in {job.Destination}", "No backups in the destination yet.");
    }

    void OpenBackup(string file)
    {
        opened = file;
        opener = app.Jobs.OrderBy(j => j != job).FirstOrDefault(j => Path.IsPathFullyQualified(j.Destination) // the job shown first: two may share a destination
            && Engine.Snapshots(j.Destination).Any(s => string.Equals(Path.GetFullPath(s), file, StringComparison.OrdinalIgnoreCase)));
        if (opener != null && opener != job) { job = opener; ShowJob(); }
        var list = new List<Snapshot>();
        string? problem = null;
        try
        {
            // an encrypted one is checked with its password, at restore; one in folders (opened from History) has no archive to read
            if (Engine.IsArchive(file) && !Engine.Encrypted(file)) Engine.Probe(file, null);
            list.Add(new Snapshot(file));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException) { problem = ex.Message; }
        ShowSnapshots(list, $"{Path.GetFileName(file)}  ·  {Path.GetDirectoryName(file)}" + (opener != null ? $"  ·  a backup of {opener.Name}" : ""), problem ?? "");
        ShowWindow();
        if (OpenPasswordRow.Visibility == Visibility.Visible) OpenPassword.Focus();
    }

    void ShowSnapshots(List<Snapshot> list, string sub, string empty)
    {
        SnapshotList.ItemsSource = list;
        NoSnapshots.Text = empty;
        NoSnapshots.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (list.Count > 0) SnapshotList.SelectedIndex = 0;
        RestoreSub.Text = sub;
        RestoreStatus.Text = "";
        VersionList.ItemsSource = null;
        at = ""; searched = false; // another backup's folder means nothing in this one
        back = null;
        browsing++;
        FolderTree.Items.Clear();
        TreePanel.Visibility = TreeSplitter.Visibility = opened == null ? Visibility.Collapsed : Visibility.Visible;
        TreeColumn.Width = new GridLength(opened == null ? 0 : 230);
        BrowseRow.Visibility = Visibility.Collapsed;
        FileTab.Content = opened == null ? "Find a file" : "Files and folders";
        SearchHint.Text = opened == null ? "Every version of a file across all backups of this job." : "Every file in this backup whose name contains this.";
        SearchHint.Visibility = Visibility.Visible;
        OpenPassword.Clear();
        OpenPasswordRow.Visibility = opened != null && list.Count > 0 && list[0].Encrypted ? Visibility.Visible : Visibility.Collapsed;
        WholeTab.IsChecked = true;
        // the original places come from the archive itself; offered only for a job's own backup, not a file from anywhere
        var original = opened == null || opener != null;
        TargetOriginal.Visibility = original ? Visibility.Visible : Visibility.Collapsed;
        (original ? TargetOriginal : TargetFolder).IsChecked = true;
        Target_Checked(this, new RoutedEventArgs());
        WholeBackButton.Visibility = FileBackButton.Visibility = opened == null ? Visibility.Collapsed : Visibility.Visible;
        Show("Restore");
    }

    List<string> Shown()
    {
        if (opened != null) return new() { opened };
        var list = Engine.Snapshots(job.Destination);
        list.Reverse();
        return list;
    }

    // the opened backup's typed password, else the job's saved one
    string? RestorePassword() => opened != null && OpenPassword.Password != "" ? OpenPassword.Password : (opened == null ? job : opener)?.PlainPassword();

    // ---- the pages: a job's tabs, and the app's own ----

    string page = "";   // a tab's or a sidebar row's Tag
    bool showing;       // Show checks the buttons itself

    void Show(string to)
    {
        if (cloning) to = "Clone"; // a running clone keeps its page until it's done
        page = to;
        static void On(UIElement part, bool on) => part.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        var ofJob = to is "Overview" or "Setup" or "History" or "Restore";
        var alone = to == "Restore" && opened != null && opener == null; // a backup that is no job's
        On(JobPage, ofJob);
        On(JobHead, !alone);
        On(RestoreTitle, alone);
        On(OverviewPanel, to == "Overview");
        On(MainView, to == "Setup");
        On(HistoryPanel, to == "History");
        On(RestorePanel, to == "Restore");
        On(JobFooter, to is "Overview" or "Setup");
        On(ClonePanel, to == "Clone");
        On(DrivesPanel, to == "Drives");
        On(SettingsPanel, to == "Settings");
        showing = true;
        foreach (RadioButton r in TabBar.Children) r.IsChecked = (string)r.Tag == to;
        foreach (var r in new[] { DrivesNav, CloneNav, SettingsNav }) r.IsChecked = (string)r.Tag == to;
        JobList.SelectedItem = ofJob && !alone ? job : null;
        showing = false;
    }

    void Tab_Checked(object sender, RoutedEventArgs e)
    {
        if (showing) return;
        switch ((string)((RadioButton)sender).Tag)
        {
            case "History": History_Click(sender, e); break;
            case "Restore": RestoreOpen_Click(sender, e); break;
            case var tab: Show(tab); break;
        }
    }

    void Nav_Checked(object sender, RoutedEventArgs e)
    {
        if (showing) return;
        Show((string)((RadioButton)sender).Tag);
        if (page == "Clone" && !cloning) CloneOpened();
        if (page == "Drives") _ = CheckDrives();
    }

    void RestoreMode_Checked(object sender, RoutedEventArgs e)
    {
        var file = FileTab.IsChecked == true;
        WholeView.Visibility = file ? Visibility.Collapsed : Visibility.Visible;
        FileView.Visibility = file ? Visibility.Visible : Visibility.Collapsed;
        if (file) SearchBox.Focus();
        if (file && opened != null && VersionList.ItemsSource == null) _ = Browse("");
        RestoreSelection_Changed(sender, e);
    }

    void RestoreSelection_Changed(object sender, RoutedEventArgs e)
    {
        var file = FileTab.IsChecked == true;
        RestoreStartButton.IsEnabled = (file ? VersionList.SelectedItem : SnapshotList.SelectedItem) != null;
        SnapshotOpenButton.Visibility = file || opened != null ? Visibility.Collapsed : Visibility.Visible;
        SnapshotOpenButton.IsEnabled = SnapshotList.SelectedItem != null;
    }

    void SearchBox_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) Search_Click(sender, e); }

    async void Search_Click(object sender, RoutedEventArgs e)
    {
        var query = SearchBox.Text.Trim();
        if (query == "") { if (opened != null) await Browse(at); return; } // nothing asked for: the folders again
        SearchButton.IsEnabled = false;
        RestoreStatus.Text = "Searching…";
        var asked = ++browsing;
        try
        {
            var snapshots = Shown();
            var password = RestorePassword();
            var found = await Task.Run(() => Engine.Find(snapshots, query, password, CancellationToken.None));
            if (asked != browsing) { SearchButton.IsEnabled = true; return; } // another backup, job or folder is shown by now
            VersionList.ItemsSource = found.Take(2000).Select(v => new VersionItem(v, Alone: opened != null)).ToList();
            SearchHint.Visibility = found.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            SearchHint.Text = opened == null ? "Nothing by that name in any backup of this job." : "Nothing by that name in this backup.";
            var files = found.Select(v => v.Rel.ToLowerInvariant()).Distinct().Count();
            RestoreStatus.Text = found.Count == 0 ? "" : $"{found.Count:N0} version{(found.Count == 1 ? "" : "s")} of {files:N0} file{(files == 1 ? "" : "s")}"
                                                    + (found.Count > 2000 ? ", showing the first 2,000" : "");
            if (opened != null)
            {
                searched = true;
                ShowInTree("");
                BrowsePath.Text = $"Files whose name contains “{query}”";
                UpButton.Content = "Back to folders";
                UpButton.IsEnabled = true;
                BrowseRow.Visibility = Visibility.Visible;
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            if (asked == browsing) RestoreStatus.Text = ex.Message;
        }
        SearchButton.IsEnabled = true;
    }

    // ---- one backup opened: walked through folder by folder ----

    string at = "";   // the folder shown, as the backup names it (C\Users\me); "" is its top
    bool searched;    // the list holds a search's results, not a folder
    int browsing;     // counts what was asked for: an answer that comes after a newer question is dropped

    async Task Browse(string folder)
    {
        var file = opened!;
        var asked = ++browsing;
        RestoreStatus.Text = "Reading…";
        try
        {
            var password = RestorePassword(); // fails too, when the settings came from another PC
            var list = await Task.Run(() => Engine.List(file, folder, password));
            if (asked != browsing) return;
            at = folder;
            searched = false;
            VersionList.ItemsSource = list.Select(x => new VersionItem(x.V, x.Dir, true)).ToList();
            SearchHint.Text = "This folder is empty.";
            SearchHint.Visibility = list.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            ShowPath(folder);
            if (folder == "" && FolderTree.Items.Count == 0) Fill(FolderTree, list);
            else if (NodeOf(folder) is { } node && Unread(node)) Fill(node, list);
            ShowInTree(folder);
            UpButton.Content = "Up";
            UpButton.IsEnabled = folder != "";
            BrowseRow.Visibility = Visibility.Visible;
            var folders = list.Count(x => x.Dir);
            var files = list.Count - folders;
            RestoreStatus.Text = $"{folders:N0} folder{(folders == 1 ? "" : "s")}, {files:N0} file{(files == 1 ? "" : "s")}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            if (asked != browsing) return;
            RestoreStatus.Text = ex.Message; // a wrong password among them: typed again, Enter reads the folder again
            ShowInTree(searched ? "" : at);
        }
    }

    // The way to the folder shown, each part of it a link to that folder.
    void ShowPath(string folder)
    {
        BrowsePath.Inlines.Clear();
        var parts = folder.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i <= parts.Length; i++)
        {
            var rel = string.Join('\\', parts[..i]);
            var name = i == 0 ? "This backup" : PartName(rel);
            if (i > 0) BrowsePath.Inlines.Add(new Run("  ›  "));
            if (i == parts.Length) { BrowsePath.Inlines.Add(new Run(name)); break; }
            var link = new Hyperlink(new Run(name)) { Style = (Style)FindResource("Quiet") };
            link.Click += (_, _) => { VersionList.Focus(); _ = Browse(rel); }; // the link goes with the old path: the keyboard stays in the list
            BrowsePath.Inlines.Add(link);
        }
    }

    // ---- the folder tree: a node's Tag is its folder as the backup names it; one not read yet holds a null in place of its folders ----

    string PartName(string rel) => new VersionItem(new FileVersion(opened!, rel, default, 0), true).Name;

    static bool Unread(TreeViewItem node) => node.Items.Count == 1 && node.Items[0] is not TreeViewItem;

    void Fill(ItemsControl node, List<(FileVersion V, bool Dir, bool Sub)> list)
    {
        node.Items.Clear();
        foreach (var x in list.Where(x => x.Dir))
        {
            var name = PartName(x.V.Rel);
            var row = new DockPanel { ToolTip = name };
            row.Children.Add(new Image { Source = TypeIcon(null), Width = 18, Height = 18, Margin = new Thickness(0, 0, 7, 0) });
            row.Children.Add(new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis });
            var child = new TreeViewItem { Header = row, Tag = x.V.Rel };
            AutomationProperties.SetName(child, name);
            if (x.Sub) child.Items.Add(null);
            node.Items.Add(child);
        }
    }

    // the node of a folder, if the tree has read that far
    TreeViewItem? NodeOf(string folder) => folder == "" ? null
        : (Path.GetDirectoryName(folder) is { Length: > 0 } up ? NodeOf(up) : (ItemsControl)FolderTree)?.Items.OfType<TreeViewItem>()
            .FirstOrDefault(n => string.Equals((string)n.Tag, folder, StringComparison.OrdinalIgnoreCase));

    // chooses the folder in the tree, with the way to it unfolded; "" chooses none
    void ShowInTree(string folder)
    {
        if (NodeOf(folder) is not { } node)
        {
            if (FolderTree.SelectedItem is TreeViewItem was) was.IsSelected = false;
            return;
        }
        for (var up = node.Parent as TreeViewItem; up != null; up = up.Parent as TreeViewItem) up.IsExpanded = true;
        node.IsSelected = true;
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => ((FrameworkElement)node.Header).BringIntoView());
    }

    void FolderTree_Selected(object sender, RoutedPropertyChangedEventArgs<object> e)
    {
        if (e.NewValue is TreeViewItem { Tag: string folder } && (searched || folder != at)) _ = Browse(folder);
    }

    async void FolderTree_Expanded(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not TreeViewItem node || !Unread(node)) return;
        var (file, folder, password) = (opened!, (string)node.Tag, RestorePassword());
        try
        {
            var list = await Task.Run(() => Engine.List(file, folder, password));
            if (Unread(node)) Fill(node, list);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException or System.Security.Cryptography.CryptographicException)
        {
            node.IsExpanded = false;
            RestoreStatus.Text = ex.Message;
        }
    }

    void Up_Click(object sender, RoutedEventArgs e) => _ = Browse(searched ? at : Path.GetDirectoryName(at) ?? "");

    // only a click on a row counts, not one on the scroll bar beside a chosen row
    static bool OnRow(ListBox list, RoutedEventArgs e) => e.OriginalSource is DependencyObject d && ItemsControl.ContainerFromElement(list, d) != null;

    void VersionList_Open(object sender, MouseButtonEventArgs e)
    {
        if (OnRow(VersionList, e) && VersionList.SelectedItem is VersionItem { Dir: true } item) _ = Browse(item.V.Rel);
    }

    void VersionList_KeyDown(object sender, KeyEventArgs e)
    {
        if (opened == null) return;
        if (e.Key == Key.Enter && VersionList.SelectedItem is VersionItem { Dir: true } item) _ = Browse(item.V.Rel);
        else if (e.Key == Key.Back && UpButton.IsEnabled) Up_Click(sender, e);
        else return;
        e.Handled = true;
    }

    void OpenPassword_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter && FileTab.IsChecked == true && opened != null) _ = Browse(at);
    }

    void Target_Checked(object sender, RoutedEventArgs e)
    {
        var another = TargetFolder.IsChecked == true;
        RestoreFolderRow.Visibility = another ? Visibility.Visible : Visibility.Collapsed;
        RestoreNote.SetResourceReference(TextBlock.ForegroundProperty, another ? "Dim" : "Warn");
        RestoreNote.Text = another
            ? "The backup's layout is recreated inside this folder: drive letter first, then the original path."
            : "Files that differ are overwritten with the backed-up version. Files that aren't in the backup are left alone.";
    }

    void RestoreBrowse_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "Restore into which folder?" };
        if (dlg.ShowDialog(this) == true) RestoreBox.Text = dlg.FolderName;
    }

    Action? back; // where Back goes from a backup opened from a list: that list again

    void RestoreBack_Click(object sender, RoutedEventArgs e) => (back ?? GoHome)();

    /// To the job: how it is, or its setup while that isn't finished.
    void GoHome() => Show(job.Sources.Count == 0 || job.Destination == "" ? "Setup" : "Overview");

    // ---- history: what each run of the job took and made ----

    // Backup: the one this run made, if it is still in the destination
    public sealed record HistoryRow(RunEntry Run, string? Backup = null)
    {
        public string When => Times.Show(Run.Started);
        public string Took => Times.Span(Run.Seconds);
        public bool Failed => Run.Problem.StartsWith("Failed");
        bool Unfinished => Failed || Run.Problem == "Cancelled"; // no backup was made: nothing to count
        public string Files => Unfinished ? "" : $"{Run.Files:N0}";
        public string Read => Unfinished ? "" : Size(Run.Read);
        public string Written => Unfinished ? "" : Size(Run.Written) + (Run.Read == 0 ? "" : $" · {100.0 * Run.Written / Run.Read:0}%");
        public string Result => Run.Problem == "" ? "Successful" : Run.Problem;
        // what a screen reader says for the row
        public override string ToString() => $"{When}, took {Took}, {Result}" + (Read == "" ? "" : $", {Files} file{(Run.Files == 1 ? "" : "s")}, {Read}, {Written} on the drive");
    }

    void History_Click(object sender, RoutedEventArgs e)
    {
        ShowHistory();
        Show("History");
    }

    void ShowHistory()
    {
        var done = job.History.Where(r => r.Problem != "Cancelled" && !r.Problem.StartsWith("Failed")).ToList();
        HistorySub.Text = (job.History.Count == 0 ? "" : $"{job.History.Count:N0} run{(job.History.Count == 1 ? "" : "s")}, {done.Count:N0} finished")
            + (done.Count == 0 ? "" : $"  ·  {Times.Span((int)done.Average(r => r.Seconds))} on average");
        var backups = Engine.Snapshots(job.Destination);
        HistoryList.ItemsSource = job.History.AsEnumerable().Reverse().Select(r => new HistoryRow(r, Engine.BackupOf(backups, r.Started, r.Seconds))).ToList();
        NoHistory.Visibility = job.History.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HistorySelection_Changed(this, new RoutedEventArgs());
    }

    void HistorySelection_Changed(object sender, RoutedEventArgs e)
    {
        var row = HistoryList.SelectedItem as HistoryRow;
        HistoryOpenButton.IsEnabled = row?.Backup != null;
        HistoryNote.Text = row == null ? (job.History.Count == 0 ? "" : "Choose a run to open the backup it made.")
            : row.Backup == null ? "This run's backup isn't in the destination: none was made, it was removed since, or the drive is away."
            : $"{Path.GetFileName(row.Backup)}  ·  {new Snapshot(row.Backup).Detail}";
    }

    // The run's backup alone in the Restore panel, at its files and folders: looked through, searched, restored from.
    void HistoryOpen_Click(object sender, RoutedEventArgs e)
    {
        if (HistoryList.SelectedItem is not HistoryRow { Backup: { } file }) return;
        LookInside(file, () => History_Click(sender, e));
    }

    void LookInside(string file, Action from)
    {
        OpenBackup(file);
        back = from;
        if (SnapshotList.Items.Count > 0) FileTab.IsChecked = true;
    }

    // The same for a backup chosen in Restore's list
    void SnapshotOpen_Click(object sender, RoutedEventArgs e)
    {
        if (opened != null || SnapshotList.SelectedItem is not Snapshot snap) return;
        LookInside(snap.Path, () =>
        {
            RestoreOpen_Click(sender, e);
            SnapshotList.SelectedItem = SnapshotList.Items.Cast<Snapshot>().FirstOrDefault(s => s.Path == snap.Path);
            SnapshotList.ScrollIntoView(SnapshotList.SelectedItem);
        });
    }

    void SnapshotList_DoubleClick(object sender, MouseButtonEventArgs e) { if (OnRow(SnapshotList, e)) SnapshotOpen_Click(sender, e); }

    void SnapshotList_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { SnapshotOpen_Click(sender, e); e.Handled = true; } }

    void HistoryList_DoubleClick(object sender, MouseButtonEventArgs e) { if (OnRow(HistoryList, e)) HistoryOpen_Click(sender, e); }

    void HistoryList_KeyDown(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { HistoryOpen_Click(sender, e); e.Handled = true; } }

    async void RestoreStart_Click(object sender, RoutedEventArgs e)
    {
        if (cts != null) { RestoreStatus.Text = "A backup or a restore is running. Restore when it ends."; return; }
        string? into = null;
        if (TargetFolder.IsChecked == true)
        {
            into = RestoreBox.Text.Trim();
            if (!Path.IsPathFullyQualified(into)) { RestoreNote.Text = "Choose a full folder path, like D:\\Restored."; return; }
        }
        if (FileTab.IsChecked == true)
        {
            if (VersionList.SelectedItem is not VersionItem item) return;
            if (item.Dir)
            {   // a folder goes the way a whole backup does: it can be long, so it runs in the job's footer
                var from = new Snapshot(item.V.Snapshot);
                if (into == null && !Ask.Yes(this, "Restore", $"Overwrite changed files in {item.V.OriginalPath} with the versions from {from.Label}?", warning: true)) return;
                Show("Overview"); // its progress shows there
                _ = RestoreAsync(opener ?? new Job { Name = from.Name }, from, into, from.Encrypted ? RestorePassword() : null, item.V.Rel);
                return;
            }
            if (into == null && !Ask.Yes(this, "Restore", $"Replace {Path.Combine(item.Folder, item.Name)} with the version from {item.When}?", warning: true)) return;
            try
            {
                using var busy = Program.BusyMark();
                var to = Engine.RestoreFile(item.V, into, RestorePassword());
                RestoreStatus.Text = "Restored to " + to;
                Ask.Say(this, "Restore complete", $"{Path.GetFileName(to)} was restored to {Path.GetDirectoryName(to)}.");
                Store.Log($"{(opened == null ? job : opener)?.Name ?? "Opened backup"}: restored {to} from {item.V.Snapshot}");
                if (into == null && NetLabs.Is(Path.GetDirectoryName(to)!)) await PutBackNetLabs(new[] { Path.GetDirectoryName(to)! });
                if (into == null && Databases.Is(Path.GetDirectoryName(to)!)) await PutBackDatabases(Path.GetDirectoryName(to)!, Path.GetFileName(to));
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException)
            {
                RestoreStatus.Text = "Could not restore: " + ex.Message;
            }
            return;
        }
        if (SnapshotList.SelectedItem is not Snapshot snap) return;
        var password = snap.Encrypted ? RestorePassword() : null;
        if (opened != null)
        {   // a wrong password is said here, where it can be typed again, not after the panel has closed
            RestoreStartButton.IsEnabled = false;
            RestoreStatus.Text = "Checking…";
            try { if (Engine.IsArchive(snap.Path)) await Task.Run(() => Engine.Probe(snap.Path, password)); RestoreStatus.Text = ""; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or InvalidDataException) { RestoreStatus.Text = ex.Message; return; }
            finally { RestoreStartButton.IsEnabled = true; }
            if (cts != null) { RestoreStatus.Text = "A backup started meanwhile: restore when it ends."; return; }
        }
        if (into == null && !Ask.Yes(this, "Restore", $"Overwrite changed files in their original locations with the versions from {snap.Label}?", warning: true)) return;
        Show("Overview"); // its progress shows there
        // a backup from anywhere has no job: a stand-in named after the file carries the restore and its log lines
        _ = RestoreAsync(opened == null ? job : opener ?? new Job { Name = snap.Name }, snap, into, password);
    }

    // `only`: one folder of the backup, as the backup names it
    async Task RestoreAsync(Job j, Snapshot snap, string? into, string? password, string? only = null)
    {
        bool Within(FileVersion v) => only == null || v.Rel.StartsWith(only + "\\", StringComparison.OrdinalIgnoreCase);
        var progress = StartJob(j, true, $"{j.Name}: restore of {snap.Name}{(only == null ? "" : ", folder " + Engine.Original(only) + ",")} to {into ?? "original locations"} started");
        var token = cts!.Token;
        List<string> netLabs = new(), databases = new();
        using var busy = Program.BusyMark(); // past EndJob: no update until the databases are back on their server too
        string title = "Restore complete", said = "";
        try
        {
            var r = await Task.Run(() => Engine.Restore(snap.Path, into, password, Store.Log, progress, token, only));
            if (r.Failed > 0) title = "Restore finished, with problems";
            static string Count(int n, string what) => $"{n:N0} {what}{(n == 1 ? "" : "s")}";
            var done = new List<string>();
            if (r.Copied > 0) done.Add($"{Count(r.Copied, "file")} ({Size(r.BytesCopied)})");
            if (r.Folders > 0) done.Add(Count(r.Folders, "empty folder"));
            note = (done.Count > 0 ? "Restored " + string.Join(" and ", done) : "Nothing to restore")
                 + (r.Linked > 0 ? $", {Count(r.Linked, "file")} already up to date" : "")
                 + (r.Failed > 0 ? $", {r.Failed:N0} failed (see Log file)" : "");
            if (into == null && j.Sources.FirstOrDefault(Homeport.Is) is string port
                && (only == null || (Engine.RelPath(port) + "\\").StartsWith(only + "\\", StringComparison.OrdinalIgnoreCase)
                                 || (only + "\\").StartsWith(Engine.RelPath(port) + "\\", StringComparison.OrdinalIgnoreCase)))
                note += $". Homeport's apps: open Homeport, Backups…, Restore from a file…, and choose the app's file in {port}";
            said = done.Count == 0 ? note + "." : $"{note}.\n\n{(into != null ? "Restored into " + into : only != null ? "Restored to " + Engine.Original(only) : "Restored to the original locations")}.";
            // back in their places, Net Labs' files go on to where they came from (PutBackNetLabs asks first)
            if (into == null)
                netLabs = (await Task.Run(() => Engine.Find(new[] { snap.Path }, "netlabs-", password, CancellationToken.None)))
                    .Where(Within).Select(v => Path.GetDirectoryName(v.OriginalPath)!).Where(NetLabs.Is).ToList();
            if (into == null)
                databases = (await Task.Run(() => Engine.Find(new[] { snap.Path }, Databases.Marker, password, CancellationToken.None)))
                    .Where(Within).Select(v => Path.GetDirectoryName(v.OriginalPath)!).Where(Databases.Is).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }
        catch (OperationCanceledException) { note = "Restore cancelled; files restored so far stay in place"; }
        catch (Exception e) { title = "Restore failed"; said = e.Message; note = "Restore failed: " + e.Message; Store.Log($"{j.Name}: restore failed: {e}"); }
        Store.Log($"{j.Name}: {note}");
        EndJob();
        if (netLabs.Count > 0) await PutBackNetLabs(netLabs);
        foreach (var folder in databases) await PutBackDatabases(folder);
        Pump();
        // after this method, so an open message doesn't hold back an update
        if (said != "") _ = Dispatcher.BeginInvoke(() => Ask.Say(this, title, said));
    }

    // ---- self-update, File Labs' schedule: 3 s after launch, then every 60 minutes ----

    void StartUpdateChecks()
    {
        var first = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        first.Tick += async (_, _) =>
        {
            first.Stop();
            ShowWhatsNew();
            await CheckForUpdate(manual: false);
        };
        first.Start();
        updateTimer.Tick += async (_, _) => await CheckForUpdate(manual: false);
        updateTimer.Start();
    }

    /// What's new waits for the window: after an update in the tray nothing opens until the user looks.
    Mutex? openMark; // while it exists no update installs by itself, as that would take the window away
    void MarkOpen()
    {
        var open = IsVisible && WindowState != WindowState.Minimized;
        if (open) openMark ??= AutoInstall.Mark("Open");
        else { openMark?.Dispose(); openMark = null; }
    }

    void ShowWhatsNew()
    {
        if (IsVisible) WhatsNewWindow.OpenOnceAfterUpdate(app, this, Save);
        else IsVisibleChanged += FirstShowing;
    }

    void FirstShowing(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (!IsVisible) return;
        IsVisibleChanged -= FirstShowing;
        Dispatcher.BeginInvoke(ShowWhatsNew); // once the window is on screen
    }

    /// Returns what to tell the user (only used by the manual check).
    async Task<string?> CheckForUpdate(bool manual)
    {
        // updates that install by themselves are only told about while this window is open, as that holds them back
        if (!manual && (AutoInstall.On ? openMark == null : !app.AutoUpdate)) return null;
        if (updateDialog != null) { updateDialog.Activate(); return null; }
        if (updating) return manual ? "Installs when it's idle" : null; // its dialog was closed meanwhile
        if (Ecosystem.Packaged) return manual ? "The Microsoft Store keeps it up to date" : null;
        Updater.Release? release;
        try { release = await Updater.Check(manual); }
        catch (Exception ex) when (Updater.Failed(ex))
        {
            return manual ? Updater.CheckFailed : null; // the automatic check stays quiet and tries again next hour
        }
        if (release == null) return manual ? "Up to date" : null;
        if (updateDialog != null) return null; // a manual and a timed check can race over the await
        updateDialog = new UpdateDialog(openMark != null ? this : null, release); // minimized, this window would hide it
        if (!manual)
        {
            // Windows opens it behind the program in use, where nobody sees it: on top, until it is clicked
            updateDialog.Topmost = true;
            updateDialog.Activated += (_, _) => { if (updateDialog != null) updateDialog.Topmost = false; };
        }
        updateDialog.Closed += (_, _) => { Updater.Dismiss(release); updateDialog = null; Store.Save(app); };
        PlaceUpdate(updateDialog);
        updateDialog.Show();
        return null;
    }

    /// Runs the downloaded installer, which waits for a running backup, restore or clone, stops this app and starts the new
    /// version. So when this returns, nothing was installed (a "no" to Windows' permission, or a failed setup) and this
    /// version goes on as it was.
    internal async Task InstallUpdate(string installer)
    {
        updating = true;
        KeepPlacement();
        Store.Save(app); // the update window's place too: KeepPlacement saves nothing while this window was never shown
        try
        {
            using var setup = Updater.Install(installer);
            while (!setup.HasExited)
            {
                tray.Visible = Busy; // the installer ends the app abruptly, and the icon would stay behind
                await Task.Delay(200);
            }
        }
        finally { updating = false; tray.Visible = true; }
    }

    void WhatsNew_Click(object sender, RoutedEventArgs e) => WhatsNewWindow.Open(this);

    /// Adds the MCP server (BackupLabs.exe --mcp, see Mcp.cs) to Claude Desktop's config, and puts Claude Code's command on
    /// the clipboard. Same as Sysoptimizer's Connect to Claude.
    void ConnectClaude_Click(object sender, RoutedEventArgs e)
    {
        var said = new List<string>();
        var classic = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Claude");
        var packages = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Packages");
        var dirs = new[] { classic }.Concat(Directory.Exists(packages)
            ? Directory.GetDirectories(packages, "Claude_*").Select(p => Path.Combine(p, "LocalCache", "Roaming", "Claude")) : []).Where(Directory.Exists);
        foreach (var dir in dirs)
        {
            var config = Path.Combine(dir, "claude_desktop_config.json");
            try
            {
                var root = File.Exists(config) ? System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(config)) as System.Text.Json.Nodes.JsonObject : new();
                if (root == null) throw new JsonException("not a JSON object");
                if (root["mcpServers"] is not System.Text.Json.Nodes.JsonObject servers) root["mcpServers"] = servers = new();
                servers["backup-labs"] = new System.Text.Json.Nodes.JsonObject { ["command"] = Ecosystem.SelfExe, ["args"] = new System.Text.Json.Nodes.JsonArray("--mcp") };
                if (File.Exists(config)) File.Copy(config, config + ".bak", overwrite: true);
                File.WriteAllText(config, root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
                said.Add("Claude Desktop: added. Restart it to load Backup Labs.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { said.Add($"Claude Desktop: {config} left as it was: {ex.Message}"); }
        }
        Clipboard.SetText($"claude mcp add --scope user backup-labs -- \"{Ecosystem.SelfExe}\" --mcp");
        said.Add("Claude Code and other agents: the command is on your clipboard; paste it into a terminal. Others start \"" + Ecosystem.SelfExe + "\" --mcp.");
        Ask.Say(this, "Connect to Claude", string.Join("\n\n", said));
    }

    void Studio_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("https://protagonistlabs.app/?utm_source=backuplabs&utm_medium=app&utm_campaign=header") { UseShellExecute = true });

    void Pizza_Click(object sender, RoutedEventArgs e) => Process.Start(new ProcessStartInfo("https://buymeacoffee.com/protagonistlabs") { UseShellExecute = true });

    async void CheckUpdates_Click(object sender, RoutedEventArgs e)
    {
        UpdateCheckButton.IsEnabled = false;
        UpdateSaid.Text = "Checking…";
        UpdateSaid.Text = await CheckForUpdate(manual: true) ?? "A new version is out";
        UpdateCheckButton.IsEnabled = true;
    }

    // ---- window and tray ----

    void TrayText(string tip)
    {
        tip = "Backup Labs · " + tip;
        tray.Text = tip.Length > 127 ? tip[..126] + "…" : tip; // NotifyIcon's limit
    }

    /// While something runs, the tray icon's clock hands turn, or its arrow, which points back in time, for a restore; the
    /// tooltip says what runs. Null when it ended (Refresh writes the tooltip again). With Windows' animation effects off,
    /// they stand turned halfway instead.
    void Spin(string? what, bool restore = false)
    {
        if (what == null) { spin.Stop(); tray.Icon = icon; return; }
        turns = restore ? arrow ??= Turns(12, 0, 30) : clock ??= Turns(24, 30, 0);
        turn = 0;
        TrayText(what);
        if (SystemParameters.ClientAreaAnimation) spin.Start(); else tray.Icon = turns[6];
    }

    // app.ico drawn again with its hands or its arrow turned that many degrees more in each frame, each the way it goes. The
    // short hand goes at half the long one's speed, so 24 frames bring both back. Measures are the 256 px icon's.
    // Made once and kept, so the icon handles need no freeing.
    static Drawing.Icon[] Turns(int frames, int hand, int back) => Enumerable.Range(0, frames).Select(n =>
    {
        static Drawing.PointF Tip(double length, double degrees) =>
            new((float)(128 + length * Math.Sin(degrees * Math.PI / 180)), (float)(134 - length * Math.Cos(degrees * Math.PI / 180)));
        using var bmp = new Drawing.Bitmap(32, 32);
        using var g = Drawing.Graphics.FromImage(bmp);
        g.SmoothingMode = Drawing.Drawing2D.SmoothingMode.AntiAlias;
        g.PixelOffsetMode = Drawing.Drawing2D.PixelOffsetMode.HighQuality;
        g.ScaleTransform(32 / 256f, 32 / 256f);
        using var tile = new Drawing.Drawing2D.GraphicsPath();
        foreach (var (x, y, from) in new[] { (0, 0, 180), (144, 0, 270), (144, 144, 0), (0, 144, 90) }) tile.AddArc(x, y, 112, 112, from, 90);
        using var fill = new Drawing.Drawing2D.LinearGradientBrush(new Drawing.Point(0, 0), new Drawing.Point(256, 256), Drawing.Color.FromArgb(0x63, 0x66, 0xF1), Drawing.Color.FromArgb(0xD9, 0x46, 0xEF));
        g.FillPath(fill, tile);
        using var hands = new Drawing.Pen(Drawing.Color.White, 21) { StartCap = Drawing.Drawing2D.LineCap.Round, EndCap = Drawing.Drawing2D.LineCap.Round, LineJoin = Drawing.Drawing2D.LineJoin.Round };
        g.DrawLines(hands, new[] { Tip(50, hand * n), new(128, 134), Tip(39, 124.5 + hand * n / 2.0) });
        g.TranslateTransform(128, 131);
        g.RotateTransform(-back * n);
        using var ink = new Drawing.SolidBrush(Drawing.Color.FromArgb(0x17, 0x0E, 0x28));
        using var ring = new Drawing.Pen(ink, 33) { StartCap = Drawing.Drawing2D.LineCap.Round };
        g.DrawArc(ring, -83, -83, 166, 166, 146, -290);
        g.FillPolygon(ink, new Drawing.Point[] { new(-70, -82), new(-108, -34), new(-52, -26) });
        return Drawing.Icon.FromHandle(bmp.GetHicon());
    }).ToArray();

    // The window opens where it was last closed, at its size, maximized if it was; centered the first time, and
    // when its title bar would be off every screen now (a monitor unplugged since).
    void PlaceWindow()
    {
        if (app.Window is [var left, var top, var width, var height]
            && new Rect(SystemParameters.VirtualScreenLeft, SystemParameters.VirtualScreenTop, SystemParameters.VirtualScreenWidth, SystemParameters.VirtualScreenHeight)
                .IntersectsWith(new Rect(left, top, width, 40)))
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            (Left, Top, Width, Height) = (left, top, width, height);
        }
        if (app.Maximized) WindowState = WindowState.Maximized;
    }

    // The update window opens where it was last moved to. Until it is moved once: over this window, or while this one is in
    // the tray, on the screen the mouse is on.
    void PlaceUpdate(Window w)
    {
        if (app.UpdateWindow is [var left, var top])
        {
            w.WindowStartupLocation = WindowStartupLocation.Manual;
            (w.Left, w.Top) = (left, top);
            w.SourceInitialized += (_, _) => KeepOnScreen(w);
        }
        // from here on it is the user who moves it
        w.ContentRendered += (_, _) => w.LocationChanged += (_, _) =>
        {
            if (w.WindowState == WindowState.Normal) app.UpdateWindow = [w.Left, w.Top];
        };
    }

    // On a screen shorter than the window (1080p at 125% has about 825 of the 880 it asks for), centering put the title
    // bar above the screen's top: no minimize, maximize or close, no dragging, only Alt+Space. The window is kept within
    // the screen it is on, made smaller if it has to be, at every show (a monitor may have gone while it was in the tray).
    void FitToScreen()
    {
        if (WindowState != WindowState.Normal) return;
        var area = Forms.Screen.FromHandle(new WindowInteropHelper(this).Handle).WorkingArea;
        var dpi = VisualTreeHelper.GetDpi(this);
        MinWidth = Math.Min(940, area.Width / dpi.DpiScaleX);
        MinHeight = Math.Min(780, area.Height / dpi.DpiScaleY);
        KeepOnScreen(this);
    }

    static void KeepOnScreen(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        var area = Forms.Screen.FromHandle(h).WorkingArea;   // pixels, like GetWindowRect: positions across monitors of mixed DPI stay right
        GetWindowRect(h, out var r);
        int width = Math.Min(r.Right - r.Left, area.Width), height = Math.Min(r.Bottom - r.Top, area.Height);
        int x = Math.Clamp(r.Left, area.Left, area.Right - width), y = Math.Clamp(r.Top, area.Top, area.Bottom - height);
        if ((x, y, width, height) != (r.Left, r.Top, r.Right - r.Left, r.Bottom - r.Top))
            SetWindowPos(h, IntPtr.Zero, x, y, width, height, 0x0014); // SWP_NOZORDER | SWP_NOACTIVATE
    }

    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr hwnd, out Rect32 rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);
    struct Rect32 { public int Left, Top, Right, Bottom; }

    void KeepPlacement()
    {
        var b = RestoreBounds; // the normal size and place, also while maximized
        if (b.IsEmpty) return; // never shown: it stayed in the tray
        app.Window = [b.Left, b.Top, b.Width, b.Height];
        app.Maximized = WindowState == WindowState.Maximized;
        Store.Save(app);
    }

    // After a backup that worked, on a drive meant to be unplugged: a stick, or the drive a job waits for. Since 1.10.1
    // a run ends only once its files are on the drive.
    // ponytail: a USB hard disk counts only through "When the backup drive is plugged in" (Windows calls it fixed);
    // ask the disk's bus, as the clone panel does, if that falls short.
    static bool Unpluggable(Job j) =>
        j.LastRun != null && !j.LastResult.StartsWith("Failed") && !j.LastResult.StartsWith("Cancelled")
        && Path.GetPathRoot(j.Destination) is { Length: > 0 } root && !root.StartsWith(@"\")
        && (j.OnDriveConnected || new DriveInfo(root).DriveType == DriveType.Removable);

    void ShowWindow()
    {
        ShowWorksWith(); // a sister installed since the last look shows up
        Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
    }

    internal void Exit()
    {
        exiting = true;
        cts?.Cancel(); // an unfinished backup's .partial is cleaned up by the next run
        // an elevated clone outlives us: tell it to stop, rather than leave it writing a disk unattended
        if (cloneId != null) try { File.WriteAllText(Elevated.FileFor(cloneId, "cancel"), ""); } catch (IOException) { }
        foreach (var w in watchers) w.Dispose();
        tray.Visible = false;
        tray.Dispose();
        Application.Current.Shutdown();
    }

    // ---- look: DWM acrylic behind a transparent WPF window (see Branding → WPF) ----

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);
    [DllImport("dwmapi.dll")] static extern int DwmExtendFrameIntoClientArea(IntPtr hwnd, ref Margins margins);
    struct Margins { public int Left, Right, Top, Bottom; }

    static int Dwm(IntPtr h, int attr, int value) => DwmSetWindowAttribute(h, attr, ref value, sizeof(int));

    static bool light;
    static string theme = "";

    /// The colours of Windows' mode for apps, light or dark, now and whenever it is changed (Settings, Personalization, Colors),
    /// unless one of them was chosen here.
    static void FollowWindows(string chosen)
    {
        theme = chosen;
        Tint();
        // comes on a thread of its own, and for many settings
        Microsoft.Win32.SystemEvents.UserPreferenceChanged += (_, e) => { if (e.Category == Microsoft.Win32.UserPreferenceCategory.General) Application.Current?.Dispatcher.BeginInvoke(Tint); };
    }

    static void Tint()
    {
        var now = theme is "Light" or "Dark" ? theme == "Light" : Microsoft.Win32.Registry.GetValue(@"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", "AppsUseLightTheme", 0) is 1;
        if (now == light) return;
        light = now;
        var colours = (ResourceDictionary)Application.LoadComponent(new Uri($"/BackupLabs;component/{(light ? "Light" : "Theme")}.xaml", UriKind.Relative));
        foreach (var key in colours.Keys)
            if (colours[key] is SolidColorBrush brush) Application.Current.Resources[key] = brush;
        foreach (Window w in Application.Current.Windows)
            if (!w.AllowsTransparency && new WindowInteropHelper(w).Handle is var h and not 0) Frame(h); // an alert has no frame
    }

    /// The parts of a window that Windows draws.
    static void Frame(IntPtr h)
    {
        Dwm(h, 20, light ? 0 : 1);                       // title bar and acrylic
        Dwm(h, 34, light ? 0x00E1DAD5 : 0x003A2F2A);     // border, 0x00BBGGRR
        Dwm(h, 36, light ? 0x00231D1A : 0x00F6EEE8);     // caption text
    }

    internal static void Glass(Window w)
    {
        var h = new WindowInteropHelper(w).Handle;
        HwndSource.FromHwnd(h).CompositionTarget.BackgroundColor = Colors.Transparent; // else partial alpha composes over black
        Frame(h);
        var m = new Margins { Left = -1, Right = -1, Top = -1, Bottom = -1 };
        DwmExtendFrameIntoClientArea(h, ref m);
        if (Dwm(h, 38, 3) != 0)                          // acrylic; missing before Windows 11 22H2
            w.SetResourceReference(BackgroundProperty, "Ground");
        Dwm(h, 33, 2);                                   // rounded corners
        Chrome(w, h);
    }

    struct ThemeOptions { public uint Flags, Mask; }
    [DllImport("uxtheme.dll")] static extern int SetWindowThemeAttribute(IntPtr hwnd, int attribute, ref ThemeOptions options, uint size);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);

    /// The title bar, drawn by the window itself over what it holds, so that it wears the window's own floor: the bar
    /// Windows draws shows the acrylic alone, lighter than the rest. Icon, title, and the buttons a window of its kind has.
    // ponytail: the pointer over Maximize doesn't open Windows 11's snap layouts (Win+Z does); that takes answering WM_NCHITTEST.
    static void Chrome(Window w, IntPtr h)
    {
        // The frame reaches over the whole window (for the acrylic), and Windows draws its own buttons in it, faintly, behind
        // these. The theme attribute stops that in a normal window; maximized, only a window without the system-menu style is
        // spared, so Alt+Space opens no menu here. Before the first frame: changed later, they come back. (As File Labs does.)
        SetWindowLong(h, -16 /* GWL_STYLE */, GetWindowLong(h, -16) & ~0x00080000 /* WS_SYSMENU */);
        var bare = new ThemeOptions { Flags = 1 | 2 | 4, Mask = 1 | 2 | 4 }; // NODRAWCAPTION | NODRAWICON | NOSYSMENU
        SetWindowThemeAttribute(h, 1 /* WTA_NONCLIENT */, ref bare, (uint)Marshal.SizeOf<ThemeOptions>());
        var sized = w.ResizeMode != ResizeMode.NoResize;
        var all = new Grid { RowDefinitions = { new RowDefinition { Height = GridLength.Auto }, new RowDefinition() } };
        System.Windows.Shell.WindowChrome.SetWindowChrome(w, new()
        {
            CaptionHeight = 32, GlassFrameThickness = new Thickness(-1), UseAeroCaptionButtons = false,
            ResizeBorderThickness = sized ? SystemParameters.WindowResizeBorderThickness : default,
        });
        var body = (FrameworkElement)w.Content;
        var bar = new DockPanel { Height = 32 };
        // The floor under the bar, in whichever theme. A layer of its own, below the body: what the body draws up into the
        // bar (the main window's sidebar shade) then lies on the floor as it does lower down, and under the bar's own things.
        var floor = new Border();
        floor.SetBinding(Border.BackgroundProperty, new Binding("Background") { Source = body });
        var faded = new List<UIElement>(); // what a window that isn't the active one shows paler, as Windows does

        Button Cap(string glyph, string name, Action act, string style = "Caption")
        {
            var b = new Button { Content = glyph, Style = (Style)Application.Current.FindResource(style), ToolTip = name };
            AutomationProperties.SetName(b, name);
            b.Click += (_, _) => act();
            DockPanel.SetDock(b, Dock.Right);
            bar.Children.Add(b);
            faded.Add(b);
            return b;
        }
        Cap("\uE8BB", "Close", w.Close, "CaptionClose");
        if (sized)
        {
            var max = Cap("\uE922", "Maximize", () => w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized);
            void State()
            {
                var full = w.WindowState == WindowState.Maximized;
                // maximized, Windows pushes the window's frame past the screen's edges: its resize border and 4 more
                var b = SystemParameters.WindowResizeBorderThickness;
                all.Margin = full ? new Thickness(b.Left + 4, b.Top + 4, b.Right + 4, b.Bottom + 4) : default;
                max.Content = full ? "\uE923" : "\uE922";
                max.ToolTip = full ? "Restore down" : "Maximize";
                AutomationProperties.SetName(max, (string)max.ToolTip);
            }
            w.StateChanged += (_, _) => State();
            State();
            Cap("\uE921", "Minimize", () => w.WindowState = WindowState.Minimized);
        }
        var mark = new Image { Source = System.Windows.Media.Imaging.BitmapFrame.Create(new Uri("pack://application:,,,/app.ico")), Width = 16, Height = 16, Margin = new Thickness(12, 0, 8, 0) };
        RenderOptions.SetBitmapScalingMode(mark, BitmapScalingMode.HighQuality);
        bar.Children.Add(mark);
        var title = new TextBlock { FontSize = 12, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        title.SetBinding(TextBlock.TextProperty, new Binding("Title") { Source = w });
        bar.Children.Add(title);
        faded.Add(title);
        void Active() { foreach (var e in faded) e.Opacity = w.IsActive ? 1 : 0.5; }
        w.Activated += (_, _) => Active();
        w.Deactivated += (_, _) => Active();

        w.Content = all; // takes the body out of the window first
        Grid.SetRow(body, 1);
        Panel.SetZIndex(bar, 1);
        all.Children.Add(floor);
        all.Children.Add(body);
        all.Children.Add(bar);
    }
}
