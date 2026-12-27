using System;
using System.IO;
using System.Linq;
using System.Windows;
using System.Windows.Media;

namespace Backup;

// "Databases…": a server and its sign-in, then the databases to tick (Databases.List). Link is the result. With `pick` false
// (putting databases back on a server this PC has no sign-in for) it only connects: the databases are the backup's.
public partial class DbDialog : Window
{
    public DbLink? Link { get; private set; }

    readonly DbLink? before;
    readonly bool pick;
    bool connected, local = true;

    sealed class Row { public string Name { get; init; } = ""; public bool Ticked { get; set; } }

    public DbDialog(Window owner, DbLink? before, string? why, bool pick = true)
    {
        InitializeComponent();
        Owner = owner;
        this.before = before;
        this.pick = pick;
        SourceInitialized += (_, _) => MainWindow.Glass(this);
        if (before != null)
        {
            (before.Kind switch { Databases.SqlServer => SqlKind, Databases.Postgres => PgKind, _ => MySqlKind }).IsChecked = true;
            ServerBox.Text = before.Server;
            UserBox.Text = before.User;
            WindowsSignIn.IsChecked = before.Kind == Databases.SqlServer && before.User == "";
            ServerFolderBox.Text = before.ServerFolder;
            PcFolderBox.Text = before.PcFolder;
        }
        if (!pick)
        {
            Heading.Text = $"Connect to {Databases.Name(before?.Kind ?? Databases.MySql)}";
            Intro.Text = "To put the databases back on it. The password is kept, DPAPI-protected, for this user on this PC.";
            KindRow.Visibility = Visibility.Collapsed;
        }
        Status.Text = why ?? "";
        Loaded += (_, _) => (ServerBox.Text == "" ? ServerBox : UserBox.Text == "" && WindowsSignIn.IsChecked != true ? UserBox : (UIElement)PasswordBox).Focus();
    }

    string Kind => SqlKind.IsChecked == true ? Databases.SqlServer : PgKind.IsChecked == true ? Databases.Postgres : Databases.MySql;

    void Kind_Changed(object sender, RoutedEventArgs e)
    {
        if (WindowsSignIn == null) return; // while the window is built
        WindowsSignIn.Visibility = Kind == Databases.SqlServer ? Visibility.Visible : Visibility.Collapsed;
        WindowsSignIn.IsChecked = Kind == Databases.SqlServer && UserBox.Text == ""; // SQL Server on a PC usually signs in as the Windows user
        ServerBox.ToolTip = Kind switch
        {
            Databases.SqlServer => @"localhost\SQLEXPRESS, sqlserver, or sqlserver:1433",
            Databases.Postgres => "localhost, db.local, or db.local:5433",
            _ => "localhost, db.local, or db.local:3307",
        };
    }

    void SignIn_Changed(object sender, RoutedEventArgs e) =>
        CredentialRows.Visibility = WindowsSignIn.IsChecked == true ? Visibility.Collapsed : Visibility.Visible;

    async void Connect_Click(object sender, RoutedEventArgs e)
    {
        if (connected) { Finish(); return; }
        var server = ServerBox.Text.Trim();
        if (server == "") { Say("Type the server's name or address."); return; }
        var windows = Kind == Databases.SqlServer && WindowsSignIn.IsChecked == true;
        if (!windows && UserBox.Text.Trim() == "") { Say("Type the user to sign in as."); return; }
        var link = new DbLink { Kind = Kind, Server = server, User = windows ? "" : UserBox.Text.Trim() };
        // left empty while editing the same sign-in: the password kept before
        link.Password = windows ? "" : PasswordBox.Password != "" ? Crypto.Protect(PasswordBox.Password)
            : before != null && before.Kind == link.Kind && before.Server == link.Server && before.User == link.User ? before.Password : "";
        ConnectButton.IsEnabled = false;
        Say("Connecting…", false);
        try
        {
            var names = await Databases.List(link);
            if (link.Kind == Databases.SqlServer) local = await Databases.IsLocal(link);
            Link = link;
            connected = true;
            KindRow.IsEnabled = ServerBox.IsEnabled = WindowsSignIn.IsEnabled = CredentialRows.IsEnabled = false;
            if (pick)
            {
                var ticked = before?.Server == link.Server && before.Kind == link.Kind ? before.Names : new();
                NameList.ItemsSource = names.Select(n => new Row { Name = n, Ticked = ticked.Contains(n) }).ToList();
                ListRows.Visibility = Visibility.Visible;
            }
            ShareRows.Visibility = local ? Visibility.Collapsed : Visibility.Visible;
            ConnectButton.Content = pick ? "Add" : "Done";
            if (!pick && local) { Finish(); return; }
            Say(pick && names.Count == 0 ? "Connected, but it has no databases of its own yet." : "", false);
        }
        catch (InvalidOperationException x) { Say(x.Message); }
        finally { ConnectButton.IsEnabled = true; }
    }

    void Finish()
    {
        var link = Link!;
        if (pick)
        {
            link.Names = NameList.ItemsSource.Cast<Row>().Where(r => r.Ticked).Select(r => r.Name).ToList();
            if (link.Names.Count == 0) { Say("Tick at least one database."); return; }
        }
        else link.Names = before?.Names ?? new();
        if (!local)
        {
            link.ServerFolder = ServerFolderBox.Text.Trim();
            link.PcFolder = PcFolderBox.Text.Trim();
            if (link.ServerFolder == "") { Say("Type the folder the server writes its backups to."); return; }
            if (!Path.IsPathFullyQualified(link.PcFolder) || !Directory.Exists(link.PcFolder)) { Say("This PC can't reach that folder: type its full path, like \\\\nas\\sql-backups."); return; }
        }
        DialogResult = true;
    }

    void Say(string text, bool problem = true)
    {
        Status.Text = text;
        Status.SetResourceReference(System.Windows.Controls.TextBlock.ForegroundProperty, problem ? "Warn" : "Dim");
    }
}
