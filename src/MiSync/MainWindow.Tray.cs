using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Forms = System.Windows.Forms;

namespace MiSync;

public partial class MainWindow
{
    private Forms.NotifyIcon? tray;
    private ContextMenu? trayMenu;
    private ExitDialog? exitDialog;
    private IssuesDialog? issuesDialog;
    private bool allowClose;

    private void CreateTray()
    {
        // NotifyIcon supplies the shell integration. All visible commands are native WPF.
        var icon = System.Drawing.Icon.ExtractAssociatedIcon(Forms.Application.ExecutablePath)
            ?? (System.Drawing.Icon)System.Drawing.SystemIcons.Application.Clone();
        tray = new Forms.NotifyIcon { Icon = icon, Text = Title + " · " + Status.Text };
        tray.MouseClick += TrayClick;
        tray.Visible = true;
    }

    private void TrayClick(object? sender, Forms.MouseEventArgs e)
    {
        if (closing) return;
        if (issuesDialog != null) { issuesDialog.Activate(); return; }
        if (exitDialog != null) { exitDialog.Activate(); return; }
        if (e.Button == Forms.MouseButtons.Left)
        {
            CloseTrayMenu();
            if (OpenDrive.IsEnabled) openCloudFolder();
            else RestoreWindow();
        }
        else if (e.Button == Forms.MouseButtons.Right)
        {
            if (trayMenu == null)
            {
                trayMenu = (ContextMenu)FindResource("TrayMenu");
                trayMenu.DataContext = OpenDrive;
            }
            trayMenu.IsOpen = !trayMenu.IsOpen;
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr handle);

    private void TrayMenuOpened(object sender, RoutedEventArgs e)
    {
        // A hidden main window cannot own keyboard focus for the notification-area menu.
        var menu = (ContextMenu)sender;
        if (PresentationSource.FromVisual(menu) is HwndSource source)
            SetForegroundWindow(source.Handle);
        menu.Focus();
    }

    private void CloseTrayMenu()
    {
        if (trayMenu != null) trayMenu.IsOpen = false;
    }

    private void OnStateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Minimized) HideToTray();
    }

    private void ToTrayClick(object sender, RoutedEventArgs e) => HideToTray();
    private void ShowWindowClick(object sender, RoutedEventArgs e) => RestoreWindow();

    private void HideToTray()
    {
        if (closing || exitDialog != null || issuesDialog != null || tray == null) return;
        CloseTrayMenu();
        Hide();
    }

    internal void RestoreWindow()
    {
        if (closing) return;
        if (issuesDialog != null) { issuesDialog.Activate(); return; }
        if (exitDialog != null) { exitDialog.Activate(); return; }
        CloseTrayMenu();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        if (!IsVisible) Show();
        Activate();
        if ((loginWhenShown || interrupted != null) && drive == null && login == null && Qr.Source == null)
            startLogin();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (allowClose) return;
        e.Cancel = true;
        // Let WPF finish processing WM_CLOSE before changing window visibility.
        if (!closing) Dispatcher.BeginInvoke(DispatcherPriority.Normal, new Action(HideToTray));
    }

    private async void ExitClick(object sender, RoutedEventArgs e)
    {
        if (closing) return;
        if (issuesDialog != null) { issuesDialog.Activate(); return; }
        if (exitDialog != null) { exitDialog.Activate(); return; }
        CloseTrayMenu();
        exitDialog = new ExitDialog(this, drive != null);
        try
        {
            if (exitDialog.ShowDialog() != true || closing) return;
        }
        finally { exitDialog = null; }

        closing = true;
        IsEnabled = false;
        SetStatus("正在退出");
        login?.Cancel();
        syncing?.Cancel();
        if (active != null) await active;
        if (allowClose) return;
        allowClose = true;
        Close();
    }

    internal void EndSession()
    {
        // Windows sign-out/shutdown cannot wait on a modal confirmation.
        closing = allowClose = true;
        login?.Cancel();
        syncing?.Cancel();
        ReleaseTray();
    }

    private void ReleaseTray()
    {
        if (tray == null) return;
        CloseTrayMenu();
        trayMenu = null;
        var icon = tray.Icon;
        tray.MouseClick -= TrayClick;
        tray.Visible = false;
        tray.Dispose();
        tray = null;
        icon?.Dispose();
    }

    protected override void OnClosed(EventArgs e)
    {
        summaryTimer.Stop();
        Qr.Source = null;
        ReleaseTray();
        (drive as IDisposable)?.Dispose();
        base.OnClosed(e);
    }
}
