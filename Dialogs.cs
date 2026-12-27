using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace Backup;

// Backup Labs' own question box and notifications, in the look of its other windows, where Windows drew them before.

/// A question or a message, over its owner. A question's safe answer is No: it has the focus, and Enter and Esc press it.
sealed class Ask : Window
{
    public static bool Yes(Window owner, string title, string text, bool warning = false) => new Ask(owner, title, text, true, warning).ShowDialog() == true;

    public static void Say(Window owner, string title, string text) => new Ask(owner, title, text, false, false).ShowDialog();

    internal Ask(Window? owner, string title, string text, bool question, bool warning)
    {
        // hidden in the tray (a restore that ended meanwhile): in the taskbar, so the question is not lost
        if (owner is { IsVisible: true }) { Owner = owner; WindowStartupLocation = WindowStartupLocation.CenterOwner; }
        else WindowStartupLocation = WindowStartupLocation.CenterScreen;
        Title = title;
        Width = 500;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = Owner == null;
        Background = Brushes.Transparent;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 14;
        SetResourceReference(ForegroundProperty, "Text");
        SourceInitialized += (_, _) => MainWindow.Glass(this);
        AutomationProperties.SetHelpText(this, text); // a screen reader reads the question with the window

        var head = new DockPanel();
        if (warning)
        {
            var sign = new TextBlock
            {
                Text = "\uE7BA", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 20,
                VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 2, 12, 0),
            };
            sign.SetResourceReference(TextBlock.ForegroundProperty, "Warn");
            head.Children.Add(sign);
        }
        head.Children.Add(new TextBlock { Text = title, FontSize = 20, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap });

        var body = new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, LineHeight = 21 };
        body.SetResourceReference(TextBlock.ForegroundProperty, "Body");
        var scroll = new ScrollViewer { Content = body, MaxHeight = 360, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 12, 0, 0), Focusable = false };

        var safe = new Button { Content = question ? "No" : "OK", Style = (Style)Application.Current.FindResource("Primary"), IsDefault = true, IsCancel = true, MinWidth = 96 };
        if (!question) safe.Click += (_, _) => Close();
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 20, 0, 0) };
        if (question)
        {
            var yes = new Button { Content = "Yes", MinWidth = 96, Margin = new Thickness(0, 0, 10, 0) };
            yes.Click += (_, _) => DialogResult = true;
            buttons.Children.Add(yes);
        }
        buttons.Children.Add(safe);

        var stack = new StackPanel { Margin = new Thickness(24, 20, 24, 20) };
        stack.Children.Add(head);
        stack.Children.Add(scroll);
        stack.Children.Add(buttons);
        var floor = new Border { Child = stack };
        floor.SetResourceReference(Border.BackgroundProperty, "DialogFloor");
        Content = floor;
        Loaded += (_, _) => safe.Focus();
    }
}

/// An alert in the corner above the taskbar: a failed or waiting backup, a full drive. It never takes the focus,
/// waits while a full-screen game or a presentation runs, and stays until it is closed. Several stack, never more
/// than fit on the screen; the rest follow as room is made. A newer one with the same title replaces the older.
/// One can be dragged out of the way; it then stays where it was put.
sealed class Alert : Window
{
    sealed record Item(string Title, string Body, string Action, Action? OnAction);

    static readonly List<Alert> open = new();
    static readonly List<Item> waiting = new();
    static DispatcherTimer? retry;
    internal static Func<Rect> Area = () => SystemParameters.WorkArea; // a test puts it off screen

    public static void Post(string title, string body, string action = "OK", Action? onAction = null)
    {
        waiting.RemoveAll(c => c.Title == title);
        foreach (var old in open.Where(a => a.Title == title).ToList()) { open.Remove(old); old.Close(); }
        waiting.Add(new(title, body, action, onAction));
        Pump();
    }

    static void Pump()
    {
        while (waiting.Count > 0 && CanInterrupt())
        {
            var next = new Alert(waiting[0]) { Left = -10000, Top = -10000 };
            next.Show();
            if (open.Count > 0 && open.Sum(a => a.ActualHeight) + next.ActualHeight > Area().Height - 12) { next.Close(); break; }
            waiting.RemoveAt(0);
            open.Add(next);
            next.Closed += (_, _) => { if (!open.Remove(next)) return; Place(); Pump(); };
            Place();
            next.Speak();
        }
        // waiting for a game to end; for room, a close pumps again
        if (waiting.Count > 0 && retry == null)
        {
            retry = new DispatcherTimer { Interval = TimeSpan.FromMinutes(1) };
            retry.Tick += (_, _) => { retry!.Stop(); retry = null; Pump(); };
            retry.Start();
        }
    }

    /// Bottom right of the screen the taskbar is on, the newest at the bottom, the others above it.
    static void Place()
    {
        var area = Area();
        var bottom = area.Bottom - 6;
        for (var i = open.Count - 1; i >= 0; i--)
        {
            if (open[i].moved) continue; // where the user put it
            open[i].Left = area.Right - open[i].ActualWidth - 6;
            open[i].Top = bottom -= open[i].ActualHeight;
        }
    }

    bool moved;
    readonly TextBlock heading;
    readonly string spoken;

    Alert(Item c)
    {
        Title = c.Title; // never drawn (no title bar): the name a screen reader finds the window by
        spoken = $"{c.Title}. {c.Body}";
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        Background = Brushes.Transparent;
        Topmost = true;
        ShowActivated = false;
        ShowInTaskbar = false;
        ResizeMode = ResizeMode.NoResize;
        SizeToContent = SizeToContent.Height;
        Width = 392;
        FontFamily = new FontFamily("Segoe UI");
        FontSize = 13.5;
        SetResourceReference(ForegroundProperty, "Text");

        var card = new Border
        {
            CornerRadius = new CornerRadius(14), BorderThickness = new Thickness(1), Margin = new Thickness(10), Padding = new Thickness(16, 14, 14, 14),
            Effect = new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 18, ShadowDepth = 4, Opacity = 0.45 },
        };
        card.SetResourceReference(Border.BackgroundProperty, "Card");
        card.SetResourceReference(Border.BorderBrushProperty, "EdgeBright");

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition());
        // the largest picture in app.ico: the default one is 16 px, blurred when drawn at 40
        var icon = BitmapDecoder.Create(new Uri("pack://application:,,,/BackupLabs;component/app.ico"), BitmapCreateOptions.None, BitmapCacheOption.OnLoad)
            .Frames.OrderByDescending(f => f.PixelWidth).First();
        grid.Children.Add(new Image { Source = icon, Width = 40, Height = 40, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 14, 0) });

        var text = new StackPanel();
        Grid.SetColumn(text, 1);
        var top = new DockPanel();
        var close = new Button
        {
            Content = "\uE8BB", FontFamily = new FontFamily("Segoe Fluent Icons, Segoe MDL2 Assets"), FontSize = 10, ToolTip = "Close",
            Padding = new Thickness(8), VerticalAlignment = VerticalAlignment.Top, Background = Brushes.Transparent, BorderBrush = Brushes.Transparent,
        };
        AutomationProperties.SetName(close, "Close");
        close.Click += (_, _) => Close();
        DockPanel.SetDock(close, Dock.Right);
        top.Children.Add(close);
        heading = new TextBlock { Text = c.Title, FontSize = 14.5, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 6, 0) };
        top.Children.Add(heading);
        text.Children.Add(top);
        var body = new TextBlock
        {
            Text = c.Body, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 0), MaxHeight = 120, TextTrimming = TextTrimming.CharacterEllipsis,
        };
        body.SetResourceReference(TextBlock.ForegroundProperty, "Body");
        text.Children.Add(body);
        var button = new Button
        {
            Content = c.Action, Style = (Style)Application.Current.FindResource("Primary"), HorizontalAlignment = HorizontalAlignment.Left,
            Padding = new Thickness(18, 6, 18, 6), Margin = new Thickness(0, 12, 0, 0),
        };
        button.Click += (_, _) => { Close(); c.OnAction?.Invoke(); };
        text.Children.Add(button);
        grid.Children.Add(text);
        card.Child = grid;
        Content = card;

        // Dragged by its empty area or texts, inside the screen. A press that didn't move is a click. Moved by hand, in
        // pixels: Windows' own move doesn't follow the pointer on a window that never takes the focus.
        if (c.OnAction != null) card.Cursor = Cursors.Hand;
        System.Drawing.Point from = default;
        Rect32 at = default;
        var dragged = false;
        card.MouseLeftButtonDown += (_, e) =>
        {
            for (var d = e.OriginalSource as DependencyObject; d != null; d = d is Visual ? VisualTreeHelper.GetParent(d) : LogicalTreeHelper.GetParent(d))
                if (d is Button) return;
            from = System.Windows.Forms.Cursor.Position;
            GetWindowRect(new WindowInteropHelper(this).Handle, out at);
            dragged = false;
            card.CaptureMouse();
        };
        card.MouseMove += (_, _) =>
        {
            if (!card.IsMouseCaptured) return;
            var now = System.Windows.Forms.Cursor.Position;
            int x = now.X - from.X, y = now.Y - from.Y;
            if (!dragged && Math.Abs(x) < 4 && Math.Abs(y) < 4) return;
            dragged = moved = true;
            var area = System.Windows.Forms.Screen.FromPoint(now).WorkingArea;
            var to = Inside(at.Left + x, at.Top + y, at.Right - at.Left, at.Bottom - at.Top, area);
            SetWindowPos(new WindowInteropHelper(this).Handle, IntPtr.Zero, to.X, to.Y, 0, 0, 0x0015); // SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE
        };
        card.MouseLeftButtonUp += (_, _) =>
        {
            if (!card.IsMouseCaptured) return;
            card.ReleaseMouseCapture();
            if (dragged || c.OnAction == null) return;
            Close();
            c.OnAction();
        };
        SourceInitialized += (_, _) =>
        {
            // WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW: never steals the focus from a game or a text being typed, and stays out of Alt+Tab
            var hwnd = new WindowInteropHelper(this).Handle;
            SetWindowLong(hwnd, -20, GetWindowLong(hwnd, -20) | 0x08000000 | 0x80);
        };
    }

    /// Where a window of that size may be put inside the area.
    internal static System.Drawing.Point Inside(int x, int y, int width, int height, System.Drawing.Rectangle area) =>
        new(Math.Max(area.Left, Math.Min(x, area.Right - width)), Math.Max(area.Top, Math.Min(y, area.Bottom - height)));

    /// An alert never takes the focus, so a screen reader would otherwise never know it came.
    void Speak()
    {
        AutomationProperties.SetName(heading, spoken);
        AutomationProperties.SetLiveSetting(heading, AutomationLiveSetting.Assertive);
        UIElementAutomationPeer.CreatePeerForElement(heading)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    struct Rect32 { public int Left, Top, Right, Bottom; }
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, out Rect32 rect);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr hwnd, int index);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr hwnd, int index, int value);
    [DllImport("shell32.dll")] static extern int SHQueryUserNotificationState(out int state);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern IntPtr GetShellWindow();
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
    [DllImport("user32.dll")] static extern bool IsZoomed(IntPtr window);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr window, [Out] int[] rect);
    [DllImport("user32.dll")] static extern IntPtr MonitorFromWindow(IntPtr window, uint nearest);
    [DllImport("user32.dll")] static extern bool GetMonitorInfo(IntPtr monitor, [In, Out] int[] info);

    /// Not during a full-screen app, a presentation or quiet hours. Windows also says "busy" (2) with nothing full
    /// screen, and then an alert would never come: that one counts only while the window in front covers its screen.
    static bool CanInterrupt()
    {
        if (SHQueryUserNotificationState(out int state) != 0 || state == 5) return true;
        if (state is not (2 or 7)) return false;
        var front = GetForegroundWindow();
        GetWindowThreadProcessId(front, out uint owner);
        GetWindowThreadProcessId(GetShellWindow(), out uint shell);
        int[] window = new int[4], screen = new int[10];
        screen[0] = 40; // MONITORINFO: its size, the screen, the work area, flags
        return owner == shell || IsZoomed(front) || !GetWindowRect(front, window) || !GetMonitorInfo(MonitorFromWindow(front, 2), screen)
            || window[0] > screen[1] || window[1] > screen[2] || window[2] < screen[3] || window[3] < screen[4];
    }
}
