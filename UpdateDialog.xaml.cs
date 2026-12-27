using System;
using System.IO;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;

namespace Backup;

// "Update available": the release's notes from GitHub, and Update now. (What's new after an update is WhatsNewWindow.)
public partial class UpdateDialog : Window
{
    readonly Updater.Release release;
    readonly CancellationTokenSource cancel = new();

    // owner is null while the main window sits hidden in the tray (WPF refuses a never-shown owner)
    public UpdateDialog(Window? owner, Updater.Release release)
    {
        InitializeComponent();
        if (owner != null) Owner = owner;
        else { WindowStartupLocation = WindowStartupLocation.CenterScreen; ShowInTaskbar = true; }
        this.release = release;
        SourceInitialized += (_, _) => MainWindow.Glass(this);
        var lines = release.Notes.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        WhatsNewWindow.AddLines(Notes, lines.Length == 0 ? ["No release notes."] : lines);
        Heading.Text = $"Backup Labs {release.Version} is available";
        Sub.Text = $"You have version {Updater.Current}. The installer is {MainWindow.Size(release.AssetSize)}. After you click “Update now”, Windows asks for permission to install the update. Click “Yes” to continue.";
        Closed += (_, _) => cancel.Cancel();
    }

    void Later_Click(object s, RoutedEventArgs e) => Close();

    async void Update_Click(object s, RoutedEventArgs e)
    {
        var main = (MainWindow)Application.Current.MainWindow;
        UpdateButton.IsEnabled = LaterButton.IsEnabled = false;
        DownloadBar.Visibility = Visibility.Visible;
        Status.Text = "Downloading…";
        try
        {
            var progress = new Progress<double>(p => { DownloadBar.Value = p; Status.Text = $"Downloading… {p * 100:0}%"; });
            var installer = await Updater.Download(release, progress, cancel.Token);
            // Windows asks right away, while the user is here; the installer then waits for whatever runs
            Status.Text = main.Busy ? "Say Yes to Windows. It installs when the running backup, restore or clone ends." : "Waiting for Windows' permission…";
            await main.InstallUpdate(installer);
            DownloadBar.Visibility = Visibility.Collapsed;
            Status.Text = "Update not installed.";
            UpdateButton.IsEnabled = LaterButton.IsEnabled = true;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException or System.ComponentModel.Win32Exception)
        {
            DownloadBar.Visibility = Visibility.Collapsed;
            Status.Text = ex.Message;
            UpdateButton.IsEnabled = LaterButton.IsEnabled = true;
        }
    }
}
