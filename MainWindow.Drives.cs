using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace Backup;

// A job's Overview and the Drives page: whether the files are safe, how the drives are (Health.cs) and the room left on them.
// Checked at the start, once a day, after each backup, when a drive comes or goes, and when the window or the page is opened.
public partial class MainWindow
{
    Dictionary<string, DriveState> drives = new(StringComparer.OrdinalIgnoreCase); // by root, as last checked
    DateTime drivesChecked = DateTime.Now; // the constructor starts the first check itself
    bool checkingDrives, checkAgain;
    string bannerTo = ""; // the page the banner's button opens, "Log" for the log file

    static bool Backed(Job j) => j.LastRun != null && !j.LastResult.StartsWith("Failed") && !j.LastResult.StartsWith("Cancelled") && !j.LastResult.Contains("skipped");

    static IEnumerable<string> SourceRoots(Job j) => j.Sources.Select(DriveState.RootOf).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase);

    DriveState? DestinationOf(Job j) => DriveState.RootOf(j.Destination) is string root ? drives.GetValueOrDefault(root) : null;

    void CheckDrives_Click(object sender, RoutedEventArgs e) => _ = CheckDrives();

    async Task CheckDrives()
    {
        if (checkingDrives) { checkAgain = true; return; }
        checkingDrives = true;
        CheckDrivesButton.IsEnabled = false;
        do
        {
            checkAgain = false;
            var roots = app.Jobs.SelectMany(j => SourceRoots(j).Append(DriveState.RootOf(j.Destination))).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // each on its own: a network folder that is away takes long to say so
            var read = await Task.WhenAll(roots.Select(r => Task.Run(() => DriveState.Read(r))));
            drives = read.ToDictionary(d => d.Root, Remember, StringComparer.OrdinalIgnoreCase);
        }
        while (checkAgain);
        drivesChecked = DateTime.Now;
        foreach (var j in app.Jobs.Where(j => Problem(j) == null)) TellRoom(j);
        Store.Save(app);
        checkingDrives = false;
        CheckDrivesButton.IsEnabled = true;
        UpdateJobStatuses();
        Refresh();
        ShowDrives();
    }

    /// The drive with what is known of it from before taken into account; says it when it starts to fail or gets worse.
    DriveState Remember(DriveState d)
    {
        if (d.Health.Level == Level.Unknown) return d;
        var id = d.Id != "" ? d.Id : d.Root;
        var seen = app.Drives.FirstOrDefault(s => s.Id == id);
        if (seen == null) app.Drives.Add(seen = new DriveSeen { Id = id });
        d = d with { Health = d.Health.Since(seen, DateTime.Now) };
        if (!d.Health.News(seen)) return d;
        Store.Log($"Drive {d.Name}: {d.Health.Said}");
        var bad = d.Health.Level == Level.Bad;
        Alert.Post(bad ? $"Drive {d.Name} may be failing" : $"Drive {d.Name} is worth watching",
            $"{Detail(d)}. {(bad ? "Make sure its files are backed up, and plan to replace it." : "It still works. Backup Labs tells you if it gets worse.")}",
            "Details", () => { ShowWindow(); Show("Drives"); });
        return d;
    }

    void TellRoom(Job j)
    {
        if (DestinationOf(j) is not { Here: true } d) return;
        var shortOf = d.Short(DriveState.Next(j));
        if (shortOf != null && !j.ToldShort)
        {
            Store.Log($"{j.Name}: {shortOf} on {d.Name}, {Size(d.Free)} free");
            Alert.Post($"{j.Name}: {char.ToLower(shortOf[0])}{shortOf[1..]}", Room(j, d));
        }
        j.ToldShort = shortOf != null;
    }

    static string Room(Job j, DriveState d) =>
        $"{d.Name} has {Size(d.Free)} free{(DriveState.Next(j) is long next ? $", and the next backup may need {Size(next)}" : "")}. Free some space on it, or keep fewer backups.";

    /// What is wrong with the drive, without the verdict before it.
    static string Detail(DriveState d)
    {
        var what = d.Health.Said[(d.Health.Said.IndexOf(" · ") + 3)..];
        return char.ToUpper(what[0]) + what[1..];
    }

    // ---- the signs in the sidebar ----

    void MarkDrives()
    {
        static string Sign(Level l) => l >= Level.Watch ? l.ToString() : "";
        foreach (var j in app.Jobs)
        {
            var dest = DestinationOf(j);
            var worst = SourceRoots(j).Select(r => drives.GetValueOrDefault(r)?.Health.Level ?? Level.Unknown).Append(dest?.Health.Level ?? Level.Unknown).Max();
            if (worst < Level.Watch && Problem(j) == null && dest?.Short(DriveState.Next(j)) != null) worst = Level.Watch;
            j.Mark = Sign(worst);
        }
        var all = app.Jobs.Select(j => j.Mark).ToList();
        DrivesMark.Tag = all.Contains("Bad") ? "Bad" : all.Contains("Watch") ? "Watch" : "";
        DrivesMark.Visibility = (string)DrivesMark.Tag == "" ? Visibility.Collapsed : Visibility.Visible;
    }

    // ---- overview ----

    /// The one thing to know about the job, the most serious first.
    void ShowBanner()
    {
        var (level, title, text, button, to) = Say();
        Banner.SetResourceReference(Border.BackgroundProperty, level switch { Level.Bad => "BadSoft", Level.Watch => "WarnSoft", _ => "Panel" });
        Banner.SetResourceReference(Border.BorderBrushProperty, level switch { Level.Bad => "BadLine", Level.Watch => "WarnLine", _ => "Edge" });
        BannerMark.Tag = level.ToString();
        (BannerTitle.Text, BannerText.Text) = (title, text);
        BannerButton.Content = button;
        BannerButton.Visibility = button == "" ? Visibility.Collapsed : Visibility.Visible;
        bannerTo = to;
    }

    (Level, string Title, string Text, string Button, string To) Say()
    {
        if (Problem(job) is string problem) return (Level.Watch, "This backup isn't ready yet", problem, "Set it up", "Setup");
        var sources = SourceRoots(job).Select(r => drives.GetValueOrDefault(r)).OfType<DriveState>().ToList();
        var dest = DestinationOf(job);
        var last = job.LastResult.StartsWith("Failed") ? "The last backup failed."
            : job.LastResult.StartsWith("Cancelled") ? "The last backup was cancelled."
            : job.LastRun == null ? "Nothing is backed up yet."
            : Backed(job) ? "The last backup completed successfully." : "The last backup left some files out.";
        if (sources.FirstOrDefault(d => d.Health.Level == Level.Bad) is { } from)
            return (Level.Bad, "The drive you back up from may be failing", $"{from.Name}: {Detail(from)}. {last} Back up now, then plan to replace the drive.", "Details", "Drives");
        if (dest?.Health.Level == Level.Bad)
            return (Level.Bad, "The drive your backups are on may be failing", $"{dest.Name}: {Detail(dest)}. {last} Back up to another drive, and plan to replace this one.", "Details", "Drives");
        if (job.LastResult.StartsWith("Failed: ")) return (Level.Watch, "The last backup failed", job.LastResult["Failed: ".Length..], "", "");
        if (Overdue(job) && Drives.Missing(job)) return (Level.Watch, "Waiting for the backup drive", $"{dest?.Name ?? job.Destination} isn't connected. The backup runs when it's back.", "", "");
        if (dest?.Short(DriveState.Next(job)) is string shortOf) return (Level.Watch, shortOf, Room(job, dest), "", "");
        if (job.LastRun != null && job.LastResult.Contains("skipped")) return (Level.Watch, last.TrimEnd('.'), "The log file says which ones, and why.", "Log file", "Log");
        if (sources.Append(dest).FirstOrDefault(d => d?.Health.Level == Level.Watch) is { } watch)
            return (Level.Watch, $"{watch.Name} is worth watching", $"{Detail(watch)}. {last} Backup Labs tells you if the drive gets worse.", "Details", "Drives");
        if (job.LastResult.StartsWith("Cancelled"))
            return (Level.Watch, last.TrimEnd('.'), job.LastRun is DateTime good ? $"The last good one is from {Times.Show(good)}." : "Nothing is backed up yet.", "", "");
        if (job.LastRun == null) return (Level.Unknown, "Not backed up yet", "Back up now makes the first one.", "", "");
        var healthy = dest?.Health.Level == Level.Good && sources.Count > 0 && sources.All(d => d.Health.Level == Level.Good);
        return (Level.Good, "Your files are backed up", last.TrimEnd('.') + (healthy ? ", and the drives look healthy." : "."), "", "");
    }

    void Banner_Click(object sender, RoutedEventArgs e) { if (bannerTo == "Log") Log_Click(sender, e); else Show(bannerTo); }

    /// The drives on Overview and on the Drives page, as last checked; one that wasn't yet, after a job changed, is checked now.
    void ShowDrives()
    {
        SourceDrives.Children.Clear();
        foreach (var at in job.Sources.GroupBy(DriveState.RootOf, StringComparer.OrdinalIgnoreCase))
        {
            var body = new StackPanel();
            body.Children.Add(Head(at.Key ?? "", null));
            var list = new StackPanel { Margin = new Thickness(0, 10, 0, 0) };
            const int most = 3;
            foreach (var source in at.Take(most)) list.Children.Add(Line(Databases.Label(source)));
            if (at.Count() > most) list.Children.Add(Line($"and {at.Count() - most} more"));
            body.Children.Add(list);
            SourceDrives.Children.Add(Card(body));
        }
        if (job.Sources.Count == 0) SourceDrives.Children.Add(Card(Line("Nothing chosen yet.")));

        var root = DriveState.RootOf(job.Destination);
        var dest = DestinationOf(job);
        var shortOf = dest?.Short(DriveState.Next(job));
        DestHead.Content = root == null ? Line("Nowhere chosen yet.") : Head(root, shortOf);
        DestRoom.Content = dest is { Here: true } ? RoomBar(dest, shortOf != null, DriveState.Next(job) is long next ? $"The next backup may need {Size(next)}" : "") : null;
        DestPath.Text = job.Destination;
        DestPath.Visibility = root == null ? Visibility.Collapsed : Visibility.Visible;
        OpenButton.IsEnabled = dest?.Here == true;

        DrivesSub.Text = "The drives your backup jobs read from and save to." + (drives.Count == 0 ? "" : $" Checked {Times.Show(drivesChecked)}.");
        DriveList.Children.Clear();
        foreach (var d in drives.Values.OrderBy(d => d.Root.StartsWith('\\')).ThenBy(d => d.Root, StringComparer.OrdinalIgnoreCase))
        {
            var from = app.Jobs.Where(j => SourceRoots(j).Contains(d.Root, StringComparer.OrdinalIgnoreCase)).ToList();
            var to = app.Jobs.Where(j => string.Equals(DriveState.RootOf(j.Destination), d.Root, StringComparison.OrdinalIgnoreCase)).ToList();
            var less = to.Select(j => d.Short(DriveState.Next(j))).FirstOrDefault(s => s != null);
            static string Which(List<Job> jobs) => jobs.Count == 1 ? jobs[0].Name : $"{jobs.Count} jobs";
            var body = new StackPanel();
            body.Children.Add(Head(d.Root, less, string.Join("\n", new[] { from.Count > 0 ? "Backed up by " + Which(from) : "", to.Count > 0 ? "Holds backups of " + Which(to) : "" }.Where(t => t != ""))));
            if (d.Here) body.Children.Add(RoomBar(d, less != null, ""));
            if (d.Health.Level >= Level.Watch) body.Children.Add(Facts(d.Health));
            var card = Card(body);
            if (d.Health.Level >= Level.Watch || less != null) card.SetResourceReference(Border.BorderBrushProperty, d.Health.Level == Level.Bad ? "BadLine" : "WarnLine");
            DriveList.Children.Add(card);
        }
        if (drives.Count == 0) DriveList.Children.Add(Line("Choose what to back up and where to, and the drives are listed here."));

        if (SourceRoots(job).Append(root).OfType<string>().Any(r => !drives.ContainsKey(r))) _ = CheckDrives();
    }

    // ---- the pieces ----

    static TextBlock Line(string text, string colour = "Dim", double size = 14)
    {
        var line = new TextBlock { Text = text, FontSize = size, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(0, 2, 0, 2), ToolTip = text };
        line.SetResourceReference(TextBlock.ForegroundProperty, colour);
        return line;
    }

    static Border Card(UIElement body) => new() { Style = (Style)Application.Current.FindResource("CardBox"), Child = body, Margin = new Thickness(0, 0, 0, 10) };

    /// A drive's sign, its name and how it is. `less`: why there is too little room on it.
    UIElement Head(string root, string? less, string right = "")
    {
        var d = drives.GetValueOrDefault(root);
        var level = d?.Health.Level ?? Level.Unknown;
        var row = new DockPanel();
        row.Children.Add(new ContentControl { Style = (Style)FindResource("Mark"), Tag = (less != null && level < Level.Watch ? Level.Watch : level).ToString(), Margin = new Thickness(0, 0, 14, 0) });
        if (right != "")
        {
            var side = Line(right, size: 12.5);
            side.TextAlignment = TextAlignment.Right;
            side.VerticalAlignment = VerticalAlignment.Center;
            side.MaxWidth = 260;
            side.Margin = new Thickness(14, 0, 0, 0);
            DockPanel.SetDock(side, Dock.Right);
            row.Children.Add(side);
        }
        var name = new TextBlock { TextTrimming = TextTrimming.CharacterEllipsis };
        name.Inlines.Add(new System.Windows.Documents.Run(d?.Name ?? root.TrimEnd('\\')) { FontWeight = FontWeights.SemiBold });
        if (d is { Kind.Length: > 0 })
        {
            var kind = new System.Windows.Documents.Run("  ·  " + d.Kind);
            kind.SetResourceReference(System.Windows.Documents.TextElement.ForegroundProperty, "Dim");
            name.Inlines.Add(kind);
        }
        var said = d == null ? "Checking…" : less == null ? d.Health.Said : level == Level.Good ? less + " · the drive itself is healthy" : level == Level.Unknown ? less : $"{d.Health.Said} · {char.ToLower(less[0])}{less[1..]}";
        var text = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(name);
        text.Children.Add(Line(said, level == Level.Bad ? "Bad" : level == Level.Watch || less != null ? "Warn" : "Dim", 12.5));
        row.Children.Add(text);
        return row;
    }

    static UIElement RoomBar(DriveState d, bool less, string right)
    {
        var bar = new ProgressBar { Style = (Style)Application.Current.FindResource("Room"), Value = 1 - (double)d.Free / d.Size, Margin = new Thickness(0, 12, 0, 6) };
        if (less) bar.SetResourceReference(Control.ForegroundProperty, "WarnBar");
        System.Windows.Automation.AutomationProperties.SetName(bar, $"Room used on {d.Name}");
        var under = new DockPanel();
        var need = Line(right, size: 12.5);
        DockPanel.SetDock(need, Dock.Right);
        under.Children.Add(need);
        under.Children.Add(Line($"{Size(d.Free)} free of {Size(d.Size)}", size: 12.5));
        var room = new StackPanel();
        room.Children.Add(bar);
        room.Children.Add(under);
        return room;
    }

    static UIElement Facts(Health health)
    {
        var table = new Grid { Margin = new Thickness(0, 10, 0, 0) };
        table.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        table.ColumnDefinitions.Add(new ColumnDefinition());
        foreach (var (name, value, level) in health.Facts)
        {
            var (left, right) = (Line(name, size: 12.5), Line(value, level switch { Level.Bad => "Bad", Level.Watch => "Warn", _ => "Text" }, 12.5));
            right.Margin = new Thickness(24, 2, 0, 2);
            Grid.SetRow(left, table.RowDefinitions.Count);
            Grid.SetRow(right, table.RowDefinitions.Count);
            Grid.SetColumn(right, 1);
            table.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            table.Children.Add(left);
            table.Children.Add(right);
        }
        return table;
    }
}
