using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Net.Http;
using System.Diagnostics;
using MiSync.Core.Mount;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using Shape = System.Windows.Shapes.Shape;
using System.Windows.Media.Imaging;
using MiSync.Core.Cloud;
using MiSync.Core.Sync;

namespace MiSync;

public partial class MainWindow : Window
{
    private static readonly string PreviousHome = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiSync");
    private ICloudDrive? drive;
    private MountedDrive? mounted;
    private CancellationTokenSource? login, syncing;
    private SyncRunner? runner;
    private Task? active;
    private bool closing;
    private bool loginWhenShown;
    private string? statusBrush;
    private (string Account, string Parent)? interrupted;
    private IReadOnlyList<SyncIssue> issues = [];
    private readonly System.Windows.Threading.DispatcherTimer summaryTimer = new();
    private DateTimeOffset? lastSync;
    private int uploaded;
    private int downloads;
    private int itemCount;
    private const string Ok = "SystemFillColorSuccessBrush";
    private const string Busy = "AccentFillColorDefaultBrush";
    private const string Warning = "SystemFillColorCautionBrush";

    private readonly Action startLogin;
    private readonly Action openCloudFolder;
    private readonly StartupShortcut? startup;

    public MainWindow() : this(null, null, StartupShortcut.CurrentUser()) { }

    internal MainWindow(Action? startLogin, Action? openCloudFolder, StartupShortcut? startup = null)
    {
        this.startup = startup;
        this.startLogin = startLogin ?? BeginLogin;
        this.openCloudFolder = openCloudFolder ?? OpenCloudFolder;
        InitializeComponent();
        summaryTimer.Tick += (_, _) => UpdateSummary();
        Detail.IsVisibleChanged += (_, _) => UpdateSummary();
#if NETFRAMEWORK
        FrameworkTheme.TrackCaption(this);
#endif

        AppVersion.Text = "v" + typeof(MainWindow).Assembly.GetName().Version!.ToString(3);
    }

    private void OnLoaded(object sender, RoutedEventArgs e) => StartInTray();

    internal void StartInTray()
    {
        if (tray != null || closing) return;
        CreateTray();
        UpdateStartup(null);
        startLogin();
    }

    private bool updatingStartup;

    private void StartupChanged(object sender, RoutedEventArgs e)
    {
        if (!updatingStartup) UpdateStartup(AutoStart.IsChecked == true);
    }

    private void UpdateStartup(bool? enabled)
    {
        if (startup == null) return;
        try
        {
            if (enabled.HasValue) startup.SetEnabled(enabled.Value);
            else startup.Initialize();
            AutoStart.ToolTip = null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
        {
            AutoStart.ToolTip = "无法设置开机自启，请检查启动文件夹权限或重新安装。";
            if (enabled.HasValue) MessageBox.Show(this, AutoStart.ToolTip.ToString(), "开机自启");
        }
        updatingStartup = true;
        try { AutoStart.IsChecked = startup.Enabled; }
        finally { updatingStartup = false; }
    }

    private void SetStatus(string text, string brushKey = "TextFillColorTertiaryBrush")
    {
        if (statusBrush != brushKey)
        {
            statusBrush = brushKey;
            StatusDot.SetResourceReference(Shape.FillProperty, brushKey);
        }
        if (Status.Text == text) return;
        Status.Text = text;
        if (tray != null) tray.Text = Title + " · " + text;
    }

    private void SetStep(string heading, string message)
    {
        lastSync = null;
        summaryTimer.Stop();
        Step.ToolTip = Step.Text = heading;
        Detail.ToolTip = Detail.Text = message;
    }

    internal static string RelativeTime(DateTimeOffset then, DateTimeOffset now)
    {
        var age = now - then;
        if (age.TotalSeconds < 60) return $"{Math.Max(0, (int)age.TotalSeconds)}秒前";
        if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes}分钟前";
        var format = (now.Date - then.Date).Days switch
        {
            0 => "今天 HH:mm",
            1 => "昨天 HH:mm",
            2 => "前天 HH:mm",
            _ => then.Year == now.Year ? "MM月dd日 HH:mm" : "yyyy年MM月dd日 HH:mm"
        };
        return then.ToString(format, System.Globalization.CultureInfo.InvariantCulture);
    }

    private void ShowSummary()
    {
        Step.ToolTip = Step.Text = "云盘已就绪";
        lastSync = DateTimeOffset.Now;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        summaryTimer.Stop();
        if (closing || !Detail.IsVisible || lastSync is not DateTimeOffset synced) return;
        var now = DateTimeOffset.Now;
        var time = RelativeTime(synced.ToLocalTime(), now);
        var message = $"{time} 已同步 {itemCount} 项，上传了 {uploaded} 个文件，下载了 {downloads} 个文件";
        if (Detail.Text != message) Detail.ToolTip = Detail.Text = message;
        summaryTimer.Interval = NextSummaryUpdate(synced, now);
        summaryTimer.Start();
    }

    internal static TimeSpan NextSummaryUpdate(DateTimeOffset then, DateTimeOffset now)
    {
        var elapsed = now - then;
        if (elapsed < TimeSpan.Zero) return TimeSpan.FromSeconds(1);
        if (elapsed.TotalHours >= 1) return now.Date.AddDays(1) - now.DateTime;
        long unit = elapsed.TotalMinutes < 1 ? TimeSpan.TicksPerSecond : TimeSpan.TicksPerMinute;
        // Round up, not down, to avoid a spin on the previous second.
        return TimeSpan.FromMilliseconds(Math.Ceiling((unit - elapsed.Ticks % unit) / (double)TimeSpan.TicksPerMillisecond));
    }

    private void HandleShortcut(object sender, KeyEventArgs e)
    {
        if (closing || switching || issuesDialog != null || exitDialog != null) return;
        if (e.Key == Key.F5 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if (SyncNow.IsVisible && SyncNow.IsEnabled) runner?.RequestFullSync();
            else if (Refresh.IsVisible && Refresh.IsEnabled && !e.IsRepeat) startLogin();
            else return;
        }
        else if (e.Key == Key.O && Keyboard.Modifiers == ModifierKeys.Control &&
            OpenDrive.IsVisible && OpenDrive.IsEnabled && !e.IsRepeat) openCloudFolder();
        else return;
        e.Handled = true;
    }

    private void RefreshClick(object sender, RoutedEventArgs e) => startLogin();

    private async Task<XiaomiDrive?> RestoreWithRetryAsync(CancellationToken ct)
    {
        int delay = 5;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            try { return await XiaomiDrive.RestoreAsync(PreviousHome, ct); }
            catch (HttpRequestException) when (!ct.IsCancellationRequested)
            {
                SetStatus("等待重试", Warning);
                QrMessage.Text = $"暂时无法验证登录，已保留登录记录。{delay} 秒后自动重试。";
                Refresh.IsEnabled = true;
                RefreshText.Text = "立即重试";
                ScanAgain.Visibility = Visibility.Visible;
                await Task.Delay(TimeSpan.FromSeconds(delay), ct);
                delay = Math.Min(120, delay * 2);
                QrMessage.Text = "正在检查登录状态…";
                Refresh.IsEnabled = false;
            }
        }
    }

    private void ScanAgainClick(object sender, RoutedEventArgs e) => BeginLoginCore(true);

    private void BeginLogin() => BeginLoginCore(false);

    private async void BeginLoginCore(bool scanAgain)
    {
        loginWhenShown = false;
        login?.Cancel();
        using var request = new CancellationTokenSource();
        login = request;
        ScanAgain.Visibility = Visibility.Collapsed;
        RefreshText.Text = "刷新二维码";
        Qr.Source = null;
        QrMessage.Text = "正在获取二维码…";
        QrHint.Visibility = QrLoading.Visibility = Visibility.Visible;
        Refresh.IsEnabled = false;
        SetStatus("等待登录");
        try
        {
            QrMessage.Text = "正在检查登录状态…";
            var previous = scanAgain ? null : await RestoreWithRetryAsync(request.Token);
            if (closing || login != request) { previous?.Dispose(); return; }
            // A startup in the notification area may restore an existing session, but
            // requesting a new QR code while nobody can see it just wastes a poll.
            if (previous == null && !IsVisible)
            {
                loginWhenShown = true;
                QrLoading.Visibility = Visibility.Collapsed;
                Refresh.IsEnabled = true;
                return;
            }
            RefreshText.Text = "刷新二维码";
            ScanAgain.Visibility = Visibility.Collapsed;
            QrMessage.Text = "正在获取二维码…";
            var signedIn = previous ?? await XiaomiDrive.SignInAsync(bytes =>
            {
                using var stream = new MemoryStream(bytes);
                var image = new BitmapImage();
                image.BeginInit();
                image.CacheOption = BitmapCacheOption.OnLoad;
                image.StreamSource = stream;
                image.EndInit();
                image.Freeze();
                Dispatcher.InvokeAsync(() =>
                {
                    if (login != request || closing) return;
                    Qr.Source = image;
                    QrHint.Visibility = Visibility.Collapsed;
                    Refresh.IsEnabled = true;
                    SetStatus("等待扫码", Busy);
                });
            }, request.Token);
            if (login != request || closing)
            {
                signedIn.Dispose();
                return;
            }
            ShowSync(signedIn, PreviousHome);
            var parent = previous?.ConfirmedParent;
            if (previous == null && interrupted is { } pending && pending.Account == signedIn.AccountId)
                parent = pending.Parent;
            interrupted = null;
            bool resume = parent != null && StringComparer.OrdinalIgnoreCase.Equals(parent, saved)
                && Directory.Exists(folders!.Root(parent));
            SaveSession(signedIn, resume ? parent : null);
            if (resume)
            {
                confirmed = parent;
                ShowFolderPage();
                StartMount();
            }
        }
        catch (OperationCanceledException) when (request.IsCancellationRequested) { }
        catch (Exception ex)
        {
            if (login == request && !closing)
            {
                LoginError(Describe(ex));
                if (File.Exists(Path.Combine(PreviousHome, "login.bin")))
                {
                    RefreshText.Text = "立即重试";
                    ScanAgain.Visibility = Visibility.Visible;
                }
            }
        }
        finally
        {
            if (login == request) login = null;
        }
    }

    private void SaveSession(XiaomiDrive account, string? parent)
    {
        try
        {
            account.SaveLogin(PreviousHome, parent);
            SaveWarning.Visibility = Visibility.Collapsed;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { SaveWarning.Visibility = Visibility.Visible; }
    }

    private static string Describe(Exception error) => error switch
    {
        HttpRequestException => "连接小米服务失败，请检查网络后重试。",
        OperationCanceledException => "请求超时，请稍后重试。",
        CloudLoginRequiredException or IOException or InvalidDataException or UnauthorizedAccessException => error.Message,
        _ => "无法完成操作，请检查网络和文件夹权限后重试。"
    };

    private void LoginError(string message)
    {
        Qr.Source = null;
        QrHint.Visibility = Visibility.Visible;
        QrLoading.Visibility = Visibility.Collapsed;
        Refresh.IsEnabled = true;
        QrMessage.Text = message;
        SetStatus("待重新登录", Warning);
    }

    internal void ShowSync(ICloudDrive signedIn, string settingsHome)
    {
        drive = signedIn;
        Qr.Source = null;
        QrLoading.Visibility = Visibility.Collapsed;
        LoginPage.Visibility = Visibility.Collapsed;
        SignOut.Visibility = Visibility.Visible;
        uploaded = downloads = itemCount = 0;
        ChooseFolder(new SyncLocation(signedIn.AccountId, settingsHome));
    }

    private void StartMount(string? fallback = null)
    {
        if (confirmed == null || drive == null || syncing != null || closing) return;
        active = RunAsync(drive, confirmed, fallback);
    }

    private void StartStopClick(object sender, RoutedEventArgs e)
    {
        if (switching) return;
        if (syncing == null) { StartMount(); return; }
        StartStop.IsEnabled = SyncNow.IsEnabled = OpenDrive.IsEnabled = false;
        SetStatus("正在断开");
        syncing.Cancel();
    }

    private void OpenDriveClick(object sender, RoutedEventArgs e) => openCloudFolder();

    private void OpenCloudFolder()
    {
        if (closing || mounted == null || !OpenDrive.IsEnabled) return;
        try
        {
            var explorer = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");
            using var shell = Process.Start(new ProcessStartInfo(explorer) { UseShellExecute = false, Arguments = mounted.ShellPath });
        }
        catch (Exception ex) when (ex is Win32Exception or IOException or InvalidOperationException)
        {
            RestoreWindow();
            MessageBox.Show(this, "无法打开资源管理器，请在左侧导航栏选择「小米云盘」。", "打开云盘");
        }
    }

    private async Task RunAsync(ICloudDrive account, string parent, string? fallback)
    {
        using var control = new CancellationTokenSource();
        syncing = control;
        bool Current() => syncing == control && !control.IsCancellationRequested && !closing;
        FolderCard.IsEnabled = false;
        bool reconnect = false;
        bool connected = false;
        string? loginError = null;
        SyncNow.IsEnabled = StartStop.IsEnabled = OpenDrive.IsEnabled = false;
        StartStop.Content = "断开云盘";
        ShowIssues([]);
        SetStatus("连接中", Busy);
        SetStep("正在连接云盘", "正在准备本地占位文件…");

        var activity = new Progress<string>(message =>
        {
            if (!Current()) return;
            if (message.StartsWith("已下载 ", StringComparison.Ordinal))
            {
                downloads++;
                if (Status.Text == "已连接" && issues.Count == 0)
                {
                    ShowSummary();
                    return;
                }
            }
            SetStep(message, $"本次运行已上传 {uploaded} 个，下载 {downloads} 个");
        });
        void Verifying(string message) => Dispatcher.InvokeAsync(() =>
        {
            if (!Current()) return;
            SetStatus("验证登录中", Warning);
            SetStep("正在重新验证登录", message);
        });
        if (account is XiaomiDrive client) client.VerificationStatus += Verifying;
        MountedDrive? session = null;
        try
        {
            var location = folders!;
            var previous = StringComparer.OrdinalIgnoreCase.Equals(saved, parent) ? PreviousHome : SyncLocation.Home(saved);
            session = new MountedDrive(SyncLocation.Home(parent), account, ((IProgress<string>)activity).Report, previous);
            await Task.Run(() =>
            {
                location.Validate(parent);
                session.Connect();
                control.Token.ThrowIfCancellationRequested();
                if (!StringComparer.OrdinalIgnoreCase.Equals(location.Load(), parent)) location.Save(parent);
            }, control.Token);
            saved = parent;
            if (account is XiaomiDrive cloud) SaveSession(cloud, parent);
            connected = true;
            FolderCard.IsEnabled = true;
            control.Token.ThrowIfCancellationRequested();
            mounted = session;
            StartStop.IsEnabled = OpenDrive.IsEnabled = SyncNow.IsEnabled = true;
            SetStatus("已连接", Ok);
            SetStep("正在读取云端目录", "仅加载文件信息，打开时按需下载。");
            runner = new SyncRunner(session, session.Root);
            var progress = new Progress<SyncProgress>(p =>
            {
                if (Current()) SetStep($"正在核对第 {p.Scanned} 项", p.RelativePath);
            });
            var completed = new Progress<SyncResult>(r =>
            {
                if (!Current()) return;
                uploaded += r.ToCloud;
                if (r.FullScan) itemCount = r.Scanned;
                if (issues.Count != 0 || r.Issues.Count != 0) ShowIssues(r.Issues);
                SetStatus(issues.Count > 0 ? "部分未同步" : "已连接", issues.Count > 0 ? Warning : Ok);
                if (issues.Count == 0) ShowSummary();
                else SetStep("有未同步项目", $"上次全盘核对 {itemCount} 项，{issues.Count} 项未同步");
            });
            var retrying = new Progress<string>(s =>
            {
                if (!Current()) return;
                SetStatus("等待重试", Warning);
                SetStep("暂时无法同步", s);
            });
            await runner.RunAsync(progress, completed, retrying, control.Token);
        }
        catch (OperationCanceledException) when (control.IsCancellationRequested)
        {
            SetStatus("已断开");
            SetStep("云盘已断开", "重新连接后可继续访问云端文件。");
        }
        catch (CloudLoginRequiredException ex) { loginError = ex.Message; }
        catch (Exception ex)
        {
            if (closing) return;
            reconnect = true;
            SetStatus("连接失败", Warning);
            SetStep("云盘连接已停止", Describe(ex));
            RestoreWindow();
        }
        finally
        {
            if (account is XiaomiDrive clientToDetach) clientToDetach.VerificationStatus -= Verifying;
            mounted = null;
            runner = null;
            OpenDrive.IsEnabled = SyncNow.IsEnabled = StartStop.IsEnabled = false;
            try { if (session != null) await Task.Run(session.Dispose); }
            catch (Exception ex) { SetStep("未能完全断开云盘", Describe(ex)); }
            syncing = null;
            FolderCard.IsEnabled = StartStop.IsEnabled = true;
            SignOut.IsEnabled = !switching;
            StartStop.Content = "连接云盘";
        }
        if (!connected && reconnect && !closing && !control.IsCancellationRequested)
        {
            string error = Detail.Text;
            confirmed = fallback;
            if (fallback == null)
            {
                ShowFolderPage();
                PreviewFolder(parent);
                FolderHint.ToolTip = FolderHint.Text = error;
            }
            else
            {
                StartMount();
                ShowFolderPage();
                PreviewFolder(parent);
                FolderHint.ToolTip = FolderHint.Text = "切换失败，正在重新连接原位置。" + error;
            }
        }
        if (loginError != null && !closing && !control.IsCancellationRequested)
        {
            ResetLogin();
            if (drive != null) return;
            if (connected) interrupted = (account.AccountId, parent);
            LoginError(loginError);
            if (IsVisible) startLogin();
            if (!IsVisible)
                tray?.ShowBalloonTip(6000, Title, loginError, System.Windows.Forms.ToolTipIcon.Warning);
        }
    }

    private void SyncNowClick(object sender, RoutedEventArgs e) => runner?.RequestFullSync();

    private void ShowIssues(IReadOnlyList<SyncIssue> list)
    {
        issues = list;
        Issues.Visibility = SyncPage.Visibility == Visibility.Visible && list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        Issues.Content = $"{list.Count} 项未同步";
    }

    private void IssuesClick(object sender, RoutedEventArgs e)
    {
        var snapshot = issues;
        var session = mounted;
        if (issuesDialog != null || closing) return;
        issuesDialog = new IssuesDialog(this, snapshot);
        try
        {
            if (issuesDialog.ShowDialog() != true || session == null ||
                session != mounted || runner == null || !SyncNow.IsEnabled || closing) return;
        }
        finally { issuesDialog = null; }
        session.RetryIssues(snapshot);
        SetStep("正在尝试重新同步", "正在核对未同步的文件…");
        runner.RequestFullSync();
    }

    private void ResetLogin()
    {
        if (drive is XiaomiDrive account)
        {
            try { account.SignOut(PreviousHome); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                MessageBox.Show(this, "未能清除本机登录，请检查文件权限后重试。", "退出登录");
                return;
            }
        }
        (drive as IDisposable)?.Dispose();
        drive = null;
        folders = null;
        confirmed = null;
        FolderPage.Visibility = Visibility.Collapsed;
        ShowIssues([]);
        LoginPage.Visibility = Visibility.Visible;
        SyncPage.Visibility = SignOut.Visibility = Issues.Visibility = Visibility.Collapsed;
        SaveWarning.Visibility = Visibility.Collapsed;
    }

    private async void SignOutClick(object sender, RoutedEventArgs e)
    {
        if (closing || drive == null) return;
        if (syncing != null)
        {
            FolderCard.IsEnabled = SignOut.IsEnabled = false;
            StartStopClick(sender, e);
            if (active != null) await active;
            if (closing || drive == null) return;
        }
        interrupted = null;
        ResetLogin();
        if (drive != null) return;
        RestoreWindow();
        startLogin();
    }

}
