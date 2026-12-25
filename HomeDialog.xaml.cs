using System;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Backup;

// "Net Labs Home…" and "Homeport…": the server's address and password, then a key made on it (Connect). Link is the result.
// Homeport's apps are ticked after that; for a server connected before, `before`, its key does without the password.
public partial class HomeDialog : Window
{
    public HomeLink? Link { get; private set; }
    readonly bool homeport;
    readonly HomeLink? before;

    sealed class Row { public string Key { get; init; } = ""; public string Name { get; init; } = ""; public bool Ticked { get; set; } }

    public HomeDialog(Window owner, string? address = null, string? why = null, bool homeport = false, HomeLink? before = null)
    {
        InitializeComponent();
        if (this.homeport = homeport)
        {
            Title = "Homeport";
            Heading.Text = "Back up Homeport's apps";
            About.Text = "The newest backup of each app on that server, settings and files. Homeport makes them: turn them on there, app by app, under Backups. "
                       + "Backup Labs makes a key on it for this PC, which only reads backups; the password isn't kept.";
        }
        if ((this.before = before) != null)
        {
            address = new Uri(before!.Address).Authority;
            why = "Connected already: leave the password empty to choose its apps again.";
        }
        Owner = owner;
        SourceInitialized += (_, _) => MainWindow.Glass(this);
        AddressBox.Text = address ?? "";
        Status.Text = why ?? "";
        Loaded += (_, _) => (address == null ? (UIElement)AddressBox : PasswordBox).Focus();
    }

    async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (AppList.ItemsSource != null) { Finish(); return; }
        if (NetLabs.Address(AddressBox.Text) is not Uri address) { Say("Type its address, like 192.168.1.10 or 192.168.1.10:3000."); return; }
        var known = PasswordBox.Password == "" && before?.Address == address.ToString() ? before : null;
        if (PasswordBox.Password == "" && known == null) { Say("Type its password."); return; }
        ConnectButton.IsEnabled = false;
        Say("Connecting…", false);
        try
        {
            if (homeport)
            {
                Link = known ?? await Homeport.Connect(address, PasswordBox.Password);
                var apps = await Homeport.Apps(Link);
                var skip = before?.Address == Link.Address ? before.Skip : new();
                AppList.ItemsSource = apps.Select(a => new Row { Key = a.Key, Name = $"{a.Name} · {MainWindow.Size(a.Size)}", Ticked = !skip.Contains(a.Key) }).ToList();
                AddressBox.IsEnabled = PasswordBox.IsEnabled = false;
                ConnectButton.Content = known == null ? "Add" : "Done";
                if (apps.Count > 0) ListRows.Visibility = Visibility.Visible;
                Say(apps.Count > 0 ? "" : "Homeport has no backups yet. Open it, right-click an app, choose Backups… and turn on “Back up every day”: "
                    + "this job then takes along the newest one of each app.", false);
                return;
            }
            var (needsSetup, twoStep) = await NetLabs.Ask(address);
            if (twoStep && CodeRow.Visibility != Visibility.Visible)
            {
                CodeRow.Visibility = Visibility.Visible;
                CodeBox.Focus();
                Say("It asks for a code too: type the one your authenticator app shows.", false);
                return;
            }
            if (needsSetup && MessageBox.Show(this, $"Net Labs Home at {address.Authority} has no password yet. Make this its password?",
                    "Net Labs Home", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                Say("Not connected.");
                return;
            }
            Link = await NetLabs.Connect(address, PasswordBox.Password, twoStep ? CodeBox.Text.Trim() : null, needsSetup);
            DialogResult = true;
        }
        catch (InvalidOperationException x) { Say(x.Message); }
        finally { ConnectButton.IsEnabled = true; }
    }

    void Finish()
    {
        var rows = AppList.ItemsSource.Cast<Row>().ToList();
        if (rows.Count > 0 && !rows.Any(r => r.Ticked)) { Say("Tick at least one app."); return; }
        Link!.Skip = rows.Where(r => !r.Ticked).Select(r => r.Key).ToList();
        DialogResult = true;
    }

    void Say(string text, bool problem = true)
    {
        Status.Text = text;
        Status.Foreground = problem ? MainWindow.Warning : (Brush)FindResource("Dim");
    }
}

/// A source list row: Net Labs' and the databases' folders by what they hold, the rest as their paths.
public sealed class SourceLabel : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) => Databases.Label((string)value);
    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) => throw new NotSupportedException();
}
