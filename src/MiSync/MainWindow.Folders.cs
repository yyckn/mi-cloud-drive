using System;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using MiSync.Core.Mount;

namespace MiSync;

public partial class MainWindow
{
    private SyncLocation? folders;
    private string selected = "", saved = "";
    private string? confirmed;
    private bool switching;

    private void ChooseFolder(SyncLocation location)
    {
        folders = location;
        saved = location.Load();
        confirmed = null;
        SetStatus("待确认位置", Busy);
        ShowFolderPage();
    }

    private void ShowFolderPage()
    {
        SyncPage.Visibility = Issues.Visibility = Visibility.Collapsed;
        FolderPage.Visibility = Visibility.Visible;
        FolderAccount.Text = Account.Text;
        CancelFolder.Visibility = confirmed == null ? Visibility.Collapsed : Visibility.Visible;
        PreviewFolder(confirmed ?? saved);
    }

    private void PreviewFolder(string parent)
    {
        selected = parent;
        ParentPath.ToolTip = ParentPath.Text = parent;
        FolderPreview.ToolTip = FolderPreview.Text = "实际路径  " + folders!.Root(parent);
        bool changing = !StringComparer.OrdinalIgnoreCase.Equals(parent, saved);
        FolderHint.ToolTip = FolderHint.Text = changing
            ? "切换后，旧文件保留在原处。请先完成上传，未上传的修改不会自动迁移。"
            : "确认后开始同步。打开文件时按需下载，新建和编辑的文件会自动上传。";
        ApplyFolder.Content = confirmed == null ? "开始同步" : "确认位置";
    }

    private void ChangeFolderClick(object sender, RoutedEventArgs e) => ShowFolderPage();
    private void DefaultClick(object sender, RoutedEventArgs e) => PreviewFolder(SyncLocation.DefaultParent);

    private void BrowseClick(object sender, RoutedEventArgs e)
    {
#if NETFRAMEWORK
        var dialog = new Ookii.Dialogs.Wpf.VistaFolderBrowserDialog
        {
            Description = "选择小米云盘的存放位置", UseDescriptionForTitle = true,
            SelectedPath = Directory.Exists(selected) ? selected : SyncLocation.DefaultParent
        };
        var current = folders;
        if (dialog.ShowDialog(this) == true && !closing && folders == current && current != null)
            PreviewFolder(dialog.SelectedPath);
#else
        var dialog = new Microsoft.Win32.OpenFolderDialog
        {
            Title = "选择小米云盘的存放位置",
            InitialDirectory = Directory.Exists(selected) ? selected : SyncLocation.DefaultParent
        };
        var current = folders;
        if (dialog.ShowDialog(this) == true && !closing && folders == current && current != null)
            PreviewFolder(dialog.FolderName);
#endif
    }

    private void ShowDashboard()
    {
        FolderPage.Visibility = Visibility.Collapsed;
        SyncPage.Visibility = Visibility.Visible;
        CurrentFolder.ToolTip = CurrentFolder.Text = folders!.Root(confirmed!);
        ShowIssues(issues);
    }

    private void CancelFolderClick(object sender, RoutedEventArgs e) => ShowDashboard();

    private async void ApplyFolderClick(object sender, RoutedEventArgs e)
    {
        if (switching || closing || folders == null || drive == null) return;
        if (StringComparer.OrdinalIgnoreCase.Equals(confirmed, selected))
        {
            ShowDashboard();
            return;
        }
        if (syncing != null && mounted == null) return;
        var current = folders;
        switching = true;
        FolderPage.IsEnabled = SignOut.IsEnabled = false;
        try
        {
            await Task.Run(() => current.Validate(selected));
            if (closing || current != folders) return;
            bool resume = syncing != null;
            if (resume)
            {
                syncing!.Cancel();
                if (active != null) await active;
                if (closing || current != folders) return;
            }
            var fallback = resume ? confirmed : null;
            confirmed = selected;
            ShowDashboard();
            StartMount(fallback);
        }
        catch (Exception ex)
        {
            if (current == folders && !closing)
                FolderHint.ToolTip = FolderHint.Text = Describe(ex);
        }
        finally
        {
            switching = false;
            FolderPage.IsEnabled = SignOut.IsEnabled = true;
        }
    }
}
