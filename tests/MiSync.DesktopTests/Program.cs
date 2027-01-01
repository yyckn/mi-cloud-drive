using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Collections.Generic;
using MiSync.Core.Mount;
using MiSync.Core.Cloud;
using System;
using System.Linq;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace MiSync.DesktopTests;

// Uses an isolated dispatcher, real WPF windows and an ephemeral notification icon.
// Login and opening the user's files are deliberately replaced in this process.
internal sealed class DesktopTests : Application
{
#if NETFRAMEWORK
    private static void CheckCaption(Window window, bool dark)
    {
        Check(FrameworkTheme.UpdateCaption(window),
            $"Native caption {window.GetType().Name} dark={dark}");
    }
#endif
    [STAThread]
    private static int Main()
    {
        var app = new DesktopTests();
        app.ShutdownMode = ShutdownMode.OnMainWindowClose;
#if NETFRAMEWORK
        FrameworkTheme.Apply(app);
#else
#pragma warning disable WPF0001
        app.ThemeMode = ThemeMode.System;
#pragma warning restore WPF0001
#endif
        app.Resources.MergedDictionaries.Add(new ResourceDictionary
        {
            Source = new Uri("pack://application:,,,/小米云盘PC;component/Controls.xaml")
        });
        return app.Run();
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
        Console.WriteLine("PASS " + message);
    }

    private static Forms.NotifyIcon? IconOf(MainWindow window) =>
        (Forms.NotifyIcon?)typeof(MainWindow).GetField("tray", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window);

    private static void ClickIcon(Forms.NotifyIcon icon, Forms.MouseButtons button) =>
        typeof(Forms.NotifyIcon).GetMethod("OnMouseClick", BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(icon, [new Forms.MouseEventArgs(button, 1, 0, 0, 0)]);

    private static void ClickButton(Window window, string name)
    {
        var button = (Button)(window.FindName(name) ?? ((MainWindow)window).Dashboard.FindName(name));
        Check(button.IsVisible && button.IsEnabled, name + " is accessible");
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    }

    private void Answer(bool confirm)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = Windows.OfType<ExitDialog>().Single();
            ClickButton(dialog, confirm ? "ConfirmExit" : "CancelExit");
        }));
    }

    private sealed class EmptyCloud : ICloudDrive
    {
        public int Listings;
        public string AccountId => "desktop-test";
        public Task<IReadOnlyList<DriveItem>> ListAsync(string parentId, CancellationToken ct)
        {
            Interlocked.Increment(ref Listings);
            return Task.FromResult<IReadOnlyList<DriveItem>>([]);
        }
        public Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<DriveItem> UploadAsync(string parentId, string name, string filePath, DriveItem? existing, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(DriveItem item, Stream destination, CancellationToken ct) => throw new NotSupportedException();
    }

    private static async Task Until(Func<bool> condition)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(12));
        while (!condition()) await Task.Delay(30, timeout.Token);
    }

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Length == 2 && e.Args[0] is "--measure" or "--measure-ready" or "--capture" or "--capture-light" or "--soak")
        {
            if (e.Args[0] == "--capture-light")
            {
#if NETFRAMEWORK
                ModernWpf.ThemeManager.Current.ApplicationTheme = ModernWpf.ApplicationTheme.Light;
#else
#pragma warning disable WPF0001
                ThemeMode = ThemeMode.Light;
#pragma warning restore WPF0001
#endif
            }
            await DesktopProbe.RunAsync(e.Args[0] == "--capture-light" ? "--capture" : e.Args[0], e.Args[1]);
            return;
        }
        string instanceName = "MiSync.Test." + Guid.NewGuid().ToString("N");
        int launched = 0;
        int Primary(string pipeName)
        {
            launched++;
            using var server = new System.IO.Pipes.NamedPipeServerStream(pipeName,
                System.IO.Pipes.PipeDirection.In, 1, System.IO.Pipes.PipeTransmissionMode.Byte,
                System.IO.Pipes.PipeOptions.Asynchronous);
            var waiting = server.WaitForConnectionAsync();
            Check(MiSync.Program.RunOnce(instanceName, true, _ => throw new Exception()) == 0 && !waiting.IsCompleted,
                "Second background launch does not activate a window");
            Check(MiSync.Program.RunOnce(instanceName, false, _ => throw new Exception()) == 0 &&
                waiting.Wait(TimeSpan.FromSeconds(2)), "Second foreground launch signals the first");
            return 42;
        }
        Check(MiSync.Program.RunOnce(instanceName, false, Primary) == 42 && launched == 1 &&
            MiSync.Program.RunOnce(instanceName, false, _ => 7) == 7, "Single instance guard releases after exit");
        int logins = 0, opens = 0;
        var fixture = Path.Combine(Path.GetTempPath(), "MiSync-Startup-" + Guid.NewGuid());
        Directory.CreateDirectory(fixture);
        var template = Path.Combine(fixture, "template.lnk");
        File.WriteAllText(template, "test");
        var startup = new StartupShortcut(template, Path.Combine(fixture, "startup"), fixture);
        var window = new MiSync.MainWindow(() => logins++, () => opens++, startup)
        {
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = -12000, Top = -12000, ShowActivated = false, ShowInTaskbar = false
        };
        MainWindow = window;
        window.StartInTray();
        Check(!window.IsVisible && startup.Enabled && window.DashboardHost.Child == null && logins == 1,
            "Background launch stays hidden and enables startup by default");
        window.Show();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
#if NETFRAMEWORK
        foreach (var theme in new[] { ModernWpf.ApplicationTheme.Light, ModernWpf.ApplicationTheme.Dark })
        {
            ModernWpf.ThemeManager.Current.ApplicationTheme = theme;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var bg = (System.Windows.Media.SolidColorBrush)window.Background;
            Check((bg.Color.R < 128) == (theme == ModernWpf.ApplicationTheme.Dark), "Window palette " + theme);
            CheckCaption(window, bg.Color.R < 128);
            var dialog = new ExitDialog(window, false);
            new System.Windows.Interop.WindowInteropHelper(dialog).EnsureHandle();
            CheckCaption(dialog, bg.Color.R < 128);
            dialog.Close();
        }
        ModernWpf.ThemeManager.Current.ApplicationTheme = null;
        foreach (var name in new[] { "TextFillColorPrimaryBrush", "CardBackgroundFillColorDefaultBrush",
            "TextFillColorSecondaryBrush", "ApplicationBackgroundBrush", "AccentButtonStyle", "SystemFillColorSuccessBrush" })
            Check(window.TryFindResource(name) != null, "Theme resource: " + name);
#endif
        var icon = IconOf(window)!;
        Check(window.ResizeMode == ResizeMode.CanResize && window.Width > window.MinWidth && window.Height > window.MinHeight,
            "Resizable main window supports smaller and larger sizes");
        var now = new DateTimeOffset(2026, 3, 4, 12, 0, 0, TimeSpan.Zero);
        string Ago(int seconds) => MiSync.SyncDashboard.RelativeTime(now.AddSeconds(-seconds), now);
        Check(Ago(0) == "0秒前" && Ago(59) == "59秒前" && Ago(60) == "1分钟前" &&
            Ago(3599) == "59分钟前" && Ago(3600) == "今天 11:00", "Seconds, minutes and hour boundaries");
        Check(Ago(86400) == "昨天 12:00" && Ago(172800) == "前天 12:00" &&
            Ago(259200) == "03月01日 12:00" && Ago(86400 * 63) == "2025年12月31日 12:00",
            "Calendar day and year boundaries");
        TimeSpan Next(double seconds) => MiSync.SyncDashboard.NextSummaryUpdate(now.AddSeconds(-seconds), now);
        Check(Next(59.75).TotalMilliseconds == 250 && Next(60).TotalSeconds == 60 &&
            Next(3599).TotalSeconds == 1 && Next(3600).TotalHours == 12,
            "Summary wakes at the next visible time boundary only");
        var midnight = new DateTimeOffset(2026, 1, 1, 0, 15, 0, TimeSpan.Zero);
        Check(MiSync.SyncDashboard.RelativeTime(midnight.AddMinutes(-30), midnight) == "30分钟前" &&
            MiSync.SyncDashboard.RelativeTime(midnight.AddHours(-1), midnight) == "昨天 23:15",
            "Elapsed minutes take priority across midnight");
        Check(window.Title == "小米云盘PC" && window.AppVersion.Text == "v" +
            typeof(MiSync.MainWindow).Assembly.GetName().Version!.ToString(3) && icon.Visible,
            "Startup title, version and persistent tray icon");
        window.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!window.IsVisible && icon.Visible, "Window close hides to tray");
        ClickIcon(icon, Forms.MouseButtons.Left);
        Check(window.IsVisible && icon.Visible, "Left click shows login when disconnected");
        ClickButton(window, "ToTray");
        Check(!window.IsVisible && icon.Visible, "Hide button keeps icon");
        ClickIcon(icon, Forms.MouseButtons.Right);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        var menu = (ContextMenu)window.FindResource("TrayMenu");
        Check(menu.IsOpen && !((MenuItem)menu.Items[0]).IsEnabled, "Hidden window has Fluent menu with cloud action disabled");
        ((MenuItem)menu.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!menu.IsOpen && window.IsVisible && icon.Visible && logins == 1, "Restore preserves login and tray");
        var home = Directory.CreateDirectory(Path.Combine(SyncLocation.DefaultParent, "MiSync-UI-" + Guid.NewGuid())).FullName;
        var cloud = new EmptyCloud();
        var location = new SyncLocation(cloud.AccountId, home);
        location.Save(home);
        window.ShowSync(cloud, home);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
#if NETFRAMEWORK
        foreach (var theme in new[] { ModernWpf.ApplicationTheme.Light, ModernWpf.ApplicationTheme.Dark })
        {
            ModernWpf.ThemeManager.Current.ApplicationTheme = theme;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var pathBrush = (System.Windows.Media.SolidColorBrush)window.Dashboard.ParentPath.Foreground;
            var panelBrush = (System.Windows.Media.SolidColorBrush)window.Dashboard.FolderCard.Background;
            Check(Math.Abs(pathBrush.Color.R - panelBrush.Color.R) > 150 &&
                window.Dashboard.ParentPath.Padding.Left >= 8, "Readable path and padding in " + theme);
        }
        ModernWpf.ThemeManager.Current.ApplicationTheme = null;
#endif
        Check(window.Dashboard.AutoStart.IsChecked == true, "Settings show the current startup preference when first opened");
        Check(window.Dashboard.FolderPage.IsVisible && !window.Dashboard.SyncPage.IsVisible && !window.OpenDrive.IsEnabled &&
            !window.OpenDrive.IsVisible && !window.Dashboard.CancelFolder.IsVisible, "Selection required before connection");
        ClickButton(window, "DefaultFolder");
        Check(window.Dashboard.FolderPreview.Text.EndsWith(location.Root(MiSync.Core.Mount.SyncLocation.DefaultParent)) &&
            window.Dashboard.ApplyFolder.IsVisible && window.Dashboard.ApplyFolder.TranslatePoint(new Point(),window).Y + window.Dashboard.ApplyFolder.ActualHeight <
            window.ExitApp.TranslatePoint(new Point(),window).Y, "Default location and confirmation layout");
        void Preview(string path) => typeof(MainWindow).GetMethod("PreviewFolder", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [path]);
        Preview(home);
        ClickButton(window, "ApplyFolder");
        await Until(() => window.OpenDrive.IsEnabled && window.Dashboard.Step.Text == "云盘已就绪");
        var summary = window.Dashboard.Detail.Text;
        Check(summary.EndsWith("秒前 已同步 0 项，上传了 0 个文件，下载了 0 个文件"), "Ready summary format");
        await Until(() => window.Dashboard.Detail.Text != summary && window.Dashboard.Detail.Text.Contains("秒前 已同步"));
        var failures = Enumerable.Range(0, 10000).Select(i => new MiSync.Core.Sync.SyncIssue($"test{i}", "保留本地项目")).ToArray();
        typeof(MainWindow).GetMethod("ShowIssues", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window, [failures]);
        var beforeRetry = cloud.Listings;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            var dialog = Windows.OfType<IssuesDialog>().Single();
            Check(dialog.Files.Items.Count == failures.Length && dialog.Dismiss.IsVisible, "Retry dialog lists all issues");
            ClickIcon(icon, Forms.MouseButtons.Right);
            Check(!menu.IsOpen && dialog.IsVisible, "Tray cannot open another modal over retry dialog");
            Check(!System.Windows.Input.ApplicationCommands.Copy.CanExecute(null, dialog),
                "Copy requires a selected row");
            dialog.Files.SelectedIndex = 0;
            Check(System.Windows.Input.ApplicationCommands.Copy.CanExecute(null, dialog),
                "Keyboard copy available for selected issue");
            var generator = dialog.Files.ItemContainerGenerator;
            Check(generator.ContainerFromIndex(0) != null && generator.ContainerFromIndex(5000) == null,
                "Large issue list only creates visible rows");
            dialog.Files.ScrollIntoView(failures[9999]);
            dialog.Files.UpdateLayout();
            Check(generator.ContainerFromIndex(9999) != null && generator.ContainerFromIndex(5000) == null,
                "Last of 10000 issues remains reachable");
            ClickButton(dialog, "Retry");
        }));
        ClickButton(window, "Issues");
        await Until(() => cloud.Listings > beforeRetry && !window.Issues.IsVisible && window.Dashboard.Step.Text == "云盘已就绪");
        Check(window.Dashboard.Detail.Text.Contains("已同步"), "Retry requests a fresh scan and clears resolved issues");
        var width = window.Dashboard.FolderCard.ActualWidth;
        window.Width = 960;
        window.Height = 650;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(window.Dashboard.FolderCard.ActualWidth > width + 200, "Settings expand with window");
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(window.Dashboard.FolderPage.ScrollableWidth == 0 && window.Dashboard.Detail.ActualHeight <= 32 &&
            window.OpenDrive.IsVisible && window.IsCompact && window.Dashboard.FolderPage.ScrollableHeight == 0,
            "Minimum size keeps actions and delete notice available without scrolling");
        window.Width = 690;
        window.Height = 502;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        ClickButton(window, "DefaultFolder");
        window.UpdateLayout();
        Check(window.Dashboard.CancelFolder.IsVisible && window.Dashboard.ApplyFolder.IsVisible && window.Dashboard.SyncCard.IsVisible &&
            location.Load() == home && window.Dashboard.StartupCard.TranslatePoint(new Point(), window).Y +
            window.Dashboard.StartupCard.ActualHeight <= window.ExitApp.TranslatePoint(new Point(), window).Y,
            "Pending folder fits inline and keeps original connection");
        ClickButton(window, "CancelFolder");
        window.UpdateLayout();
        Check(window.OpenDrive.IsEnabled && window.Dashboard.ParentPath.Text == home && !window.Dashboard.ApplyFolder.IsVisible,
            "Cancel retains the current connection");
        Check(Equals(window.Dashboard.ParentPath.ToolTip, home) && window.Dashboard.FindName("FolderAccount") == null &&
            window.Dashboard.FolderPreview.Text.EndsWith(location.Root(home)) && !window.LoginNotice.IsVisible &&
            !window.SaveWarning.IsVisible, "Dashboard shows actual path without account or login notice");
        Check(window.Dashboard.StartupCard.IsVisible && window.Dashboard.DeleteNotice.IsVisible &&
            window.Dashboard.DeleteNotice.TranslatePoint(new Point(), window.Dashboard.SyncPage).Y +
            window.Dashboard.DeleteNotice.ActualHeight <= window.Dashboard.SyncPage.ActualHeight, "Compact cards and startup fit default window");
        Point Origin(FrameworkElement element) => element.TranslatePoint(new Point(), window.Dashboard.SyncPage);
        var cards = new[] { window.Dashboard.FolderCard, window.Dashboard.SyncCard, window.Dashboard.StartupCard };
        var icons = new[] { window.Dashboard.FolderIcon, window.Dashboard.SyncIcon, window.Dashboard.StartupIcon };
        var titles = new[] { window.Dashboard.Location, window.Dashboard.Step, window.Dashboard.StartupTitle };
        Check(cards.Skip(1).All(c => Math.Abs(c.ActualHeight - 68) <= 3) &&
            Enumerable.Range(1, 2).All(i => Math.Abs(Origin(cards[i]).Y - Origin(cards[i-1]).Y -
                cards[i-1].ActualHeight - 4) <= 1), "Settings cards: content height and spacing");
        Check(icons.All(icon => Math.Abs(icon.ActualWidth - 20) <= 1 && Math.Abs(icon.ActualHeight - 20) <= 1 &&
            Math.Abs(Origin(icon).X - 20) <= 1) && titles.All(t => Math.Abs(Origin(t).X - 58) <= 2),
            "Settings icons and titles share a grid");
        Check(new[] { window.OpenDrive, window.Dashboard.DefaultFolder, window.Dashboard.BrowseFolder, window.Dashboard.SyncNow, window.Dashboard.StartStop }
            .All(b => Math.Abs(b.ActualHeight - 32) <= 1) &&
            Math.Abs(Origin(window.Dashboard.BrowseFolder).X - Origin(window.Dashboard.StartStop).X) <= 1 &&
            Math.Abs(Origin(window.Dashboard.SyncNow).X - Origin(window.Dashboard.DefaultFolder).X) <= 1, "Settings actions align");
        Check(window.OpenDrive.IsVisible && Math.Abs(Origin(window.OpenDrive).Y - Origin(window.ExitApp).Y) <= 1 &&
            Math.Abs(Origin(window.OpenDrive).X - Origin(window.ExitApp).X - window.ExitApp.ActualWidth - 8) <= 1,
            "Open drive is right of permanent exit");
        void ToggleStartup() => typeof(System.Windows.Controls.Primitives.ToggleButton)
            .GetMethod("OnClick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(window.Dashboard.AutoStart, null);
        ToggleStartup();
        startup.Initialize();
        Check(!startup.Enabled && window.Dashboard.AutoStart.IsChecked == false, "Startup stays off on next launch");
        window.Dashboard.AutoStart.IsChecked = true;
        Check(startup.Enabled && window.Dashboard.AutoStart.IsChecked == true, "Startup can be enabled again via toggle state");
        Directory.Delete(fixture, true);
        string bad = Path.Combine(home, "broken");
        var account = Directory.CreateDirectory(Path.GetDirectoryName(location.Root(bad))!);
        File.WriteAllText(Path.Combine(account.FullName, "catalog.json"), "invalid");
        Preview(bad);
        ClickButton(window, "ApplyFolder");
        await Until(() => window.Dashboard.FolderHint.Text.StartsWith("切换失败") && window.OpenDrive.IsEnabled);
        Check(location.Load() == home && window.Dashboard.ParentPath.Text == bad && window.Dashboard.CancelFolder.IsVisible, "Failed switch restores old root and settings");
        string next = Directory.CreateDirectory(Path.Combine(home, "new")).FullName;
        Preview(next);
        ClickButton(window, "ApplyFolder");
        await Until(() => window.OpenDrive.IsEnabled && location.Load() == next);
        Check(window.Dashboard.ParentPath.Text == next && Equals(window.Dashboard.ParentPath.ToolTip, next), "Switch connects and saves new folder");
        ClickButton(window, "SignOut");
        await Until(() => window.LoginPage.IsVisible);
        Check(window.DashboardHost.Child == null && !window.OpenDrive.IsVisible, "Sign out releases account-specific settings");
        CloudConnection.Unregister(location.Root(home));
        CloudConnection.Unregister(location.Root(next));
        Directory.Delete(home, true);
        ((Button)window.FindName("OpenDrive")).IsEnabled = true;
        window.WindowState = WindowState.Minimized;
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(!window.IsVisible && icon.Visible, "Minimize hides to tray");
        ClickIcon(icon, Forms.MouseButtons.Left);
        Check(opens == 1 && !window.IsVisible, "Single left click opens the cloud folder only once");
        ClickIcon(icon, Forms.MouseButtons.Right);
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Check(menu.IsOpen && ((MenuItem)menu.Items[0]).IsEnabled, "Menu reflects active cloud connection");
        Answer(false);
        ((MenuItem)menu.Items[3]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Check(!window.IsVisible && icon.Visible && !menu.IsOpen, "Cancel from tray keeps window hidden and retains tray");
        ((MenuItem)menu.Items[1]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Answer(false);
        ClickButton(window, "ExitApp");
        Check(window.IsVisible && icon.Visible, "Cancel from window leaves client running");
        Answer(true);
        ClickButton(window, "ExitApp");
        Check(IconOf(window) == null && !window.IsVisible, "Confirmed permanent exit releases the icon and window");
    }
}
