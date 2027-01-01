using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MiSync.Core.Sync;
using MiSync.Core.Mount;
using MiSync.Core.Cloud;
using System.Collections.Generic;
using System.Threading;

namespace MiSync.DesktopTests;

// Offscreen WPF probe: no real credentials, session restore, cloud traffic or real startup shortcut.
internal static class DesktopProbe
{
    private sealed class NoNetwork : ICloudDrive
    {
        public string AccountId => "demo";
        public Task<IReadOnlyList<DriveItem>> ListAsync(string parentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<DriveItem> UploadAsync(string parentId, string name, string path, DriveItem? existing, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(DriveItem file, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }

    private static void Show(Window window)
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = window.Top = -12000;
        window.ShowActivated = window.ShowInTaskbar = false;
        window.Show();
        window.UpdateLayout();
    }

    private static SyncIssue[] Problems(int n) => Enumerable.Range(1, n)
        .Select(i => new SyncIssue($@"项目资料\归档\每周记录-{i:0000}.pdf", i % 2 == 0
            ? "云端已有同名项目，未覆盖。" : "本地文件不完整，请先从原位置或回收站恢复。")).ToArray();

    public static async Task RunAsync(string mode, string arg)
    {
        using var process = Process.GetCurrentProcess();
        var started = process.StartTime.ToUniversalTime();
        var clock = Stopwatch.StartNew();
        var window = new MainWindow(() => { }, () => { });
        Application.Current.MainWindow = window;
        try
        {
            var init = clock.Elapsed.TotalMilliseconds;
            window.StartInTray();
            var tray = (DateTime.UtcNow - started).TotalMilliseconds;
            var trayPrivate = process.PrivateMemorySize64;
            var rendered = new TaskCompletionSource<bool>();
            window.ContentRendered += (_, _) => rendered.TrySetResult(true);
            Show(window);
            await rendered.Task;
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            var first = (DateTime.UtcNow - started).TotalMilliseconds;
            if (mode == "--capture")
            {
                Directory.CreateDirectory(arg);
                await CaptureAsync(window, arg);
                return;
            }

            await Task.Delay(300);
            process.Refresh();
            var priv = process.PrivateMemorySize64;
            var ws = process.WorkingSet64;
            var problems = Problems(int.Parse(arg));
            var heapBefore = GC.GetTotalMemory(true);
            clock.Restart();
            var dialog = new IssuesDialog(window, problems);
            Show(dialog);
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            double dialogMs = clock.Elapsed.TotalMilliseconds;
            process.Refresh();
            var opened = process.PrivateMemorySize64;
            var retained = GC.GetTotalMemory(true) - heapBefore;
            dialog.Close();
            Console.WriteLine(System.Text.Json.JsonSerializer.Serialize(new
            {
                init, tray, trayPrivate, first, priv, ws, dialogMs, opened, retained, count = problems.Length
            }));
        }
        finally
        {
            window.EndSession();
            window.Close();
        }
    }

    private static async Task CaptureAsync(MainWindow window, string folder)
    {
        // Render the actual WPF client area. Fixture strings are deterministic, never linked to a user account.
        async Task Capture(Window view, string name)
        {
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            view.UpdateLayout();
            var content = (FrameworkElement)view.Content;
            int width = (int)Math.Ceiling((content.ActualWidth + content.Margin.Left + content.Margin.Right) * 2);
            int height = (int)Math.Ceiling((content.ActualHeight + content.Margin.Top + content.Margin.Bottom) * 2);
            var bitmap = new RenderTargetBitmap(width, height, 192, 192, PixelFormats.Pbgra32);
            bitmap.Render(view);
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(bitmap));
            using var stream = File.Create(Path.Combine(folder, name + ".png"));
            encoder.Save(stream);
        }
        window.QrLoading.Visibility = Visibility.Collapsed;
        window.QrMessage.Text = "二维码已过期，请刷新。";
        await Capture(window, "login");
        var home = Path.Combine(Path.GetTempPath(), "MiSync-preview-" + Guid.NewGuid().ToString("N"));
        window.ShowSync(new NoNetwork(), home);
        window.ParentPath.Text = @"D:\云端资料";
        window.FolderPreview.Text = @"实际路径  D:\云端资料\MiSync\Drives\示例账号\小米云盘";
        await Capture(window, "folder");
        window.FolderActions.Visibility = Visibility.Collapsed;
        window.DeleteNotice.Visibility = Visibility.Visible;
        window.SyncPage.Visibility = Visibility.Visible;
        window.OpenDrive.IsEnabled = window.StartStop.IsEnabled = true;
        window.AutoStart.IsChecked = true;
        window.Status.Text = "已连接";
        window.StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SystemFillColorSuccessBrush");
        window.Step.Text = "云盘已就绪";
        window.Detail.Text = "12秒前 已同步 1023 项，上传了 5 个文件，下载了 2 个文件";
        await Capture(window, "dashboard");
        window.Issues.Content = "3 项未同步";
        window.Issues.Visibility = Visibility.Visible;
        window.Status.Text = "部分未同步";
        window.StatusDot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "SystemFillColorCautionBrush");
        window.Step.Text = "有未同步项目";
        window.Detail.Text = "上次全盘核对 1023 项，3 项未同步";
        var dialog = new IssuesDialog(window, Problems(3));
        Show(dialog);
        await Capture(dialog, "issues");
        dialog.Close();
        var exit = new ExitDialog(window, true);
        Show(exit);
        await Capture(exit, "exit");
        exit.Close();
        window.Width = window.MinWidth;
        window.Height = window.MinHeight;
        await Capture(window, "compact");
    }
}
