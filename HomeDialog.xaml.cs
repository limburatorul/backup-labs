using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace Backup;

// "Net Labs Home…" and "Homeport…": the server's address and password, then a key made on it (Connect). Link is the result.
public partial class HomeDialog : Window
{
    public HomeLink? Link { get; private set; }
    readonly bool homeport;

    public HomeDialog(Window owner, string? address = null, string? why = null, bool homeport = false)
    {
        InitializeComponent();
        if (this.homeport = homeport)
        {
            Title = "Homeport";
            Heading.Text = "Back up Homeport's apps";
            About.Text = "The newest backup of each app on that server, settings and files. Homeport makes them: turn them on there, app by app, under Backups. "
                       + "Backup Labs makes a key on it for this PC, which only reads backups; the password isn't kept.";
        }
        Owner = owner;
        SourceInitialized += (_, _) => MainWindow.Glass(this);
        AddressBox.Text = address ?? "";
        Status.Text = why ?? "";
        Loaded += (_, _) => (address == null ? (UIElement)AddressBox : PasswordBox).Focus();
    }

    async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (NetLabs.Address(AddressBox.Text) is not Uri address) { Say("Type its address, like 192.168.1.10 or 192.168.1.10:3000."); return; }
        if (PasswordBox.Password == "") { Say("Type its password."); return; }
        ConnectButton.IsEnabled = false;
        Say("Connecting…", false);
        try
        {
            if (homeport)
            {
                Link = await Homeport.Connect(address, PasswordBox.Password);
                DialogResult = true;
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
