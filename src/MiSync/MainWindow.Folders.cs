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
        Dashboard.SyncPage.Visibility = confirmed == null ? Visibility.Collapsed : Visibility.Visible;
        Dashboard.FolderCard.IsEnabled = syncing == null || mounted != null;
        ShowIssues(issues);
        Dashboard.CancelFolder.Visibility = confirmed == null ? Visibility.Collapsed : Visibility.Visible;
        PreviewFolder(confirmed ?? saved);
    }

    private void PreviewFolder(string parent)
    {
        selected = parent;
        Dashboard.ParentPath.ToolTip = Dashboard.ParentPath.Text = parent;
        Dashboard.FolderPreview.ToolTip = Dashboard.FolderPreview.Text = "实际路径  " + folders!.Root(parent);
        bool pending = !StringComparer.OrdinalIgnoreCase.Equals(parent, confirmed);
        Dashboard.FolderActions.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        Dashboard.DeleteNotice.Visibility = pending ? Visibility.Collapsed : Visibility.Visible;
        Dashboard.FolderHint.ToolTip = Dashboard.FolderHint.Text = pending && !StringComparer.OrdinalIgnoreCase.Equals(parent, saved)
            ? "旧目录会保留，未上传的修改不会自动迁移。请先完成上传。"
            : "";
        Dashboard.ApplyFolder.Content = confirmed == null ? "开始同步" : "确认位置";
    }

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

    private void CancelFolderClick(object sender, RoutedEventArgs e) => ShowFolderPage();

    private async void ApplyFolderClick(object sender, RoutedEventArgs e)
    {
        if (switching || closing || folders == null || drive == null) return;
        if (StringComparer.OrdinalIgnoreCase.Equals(confirmed, selected))
        {
            ShowFolderPage();
            return;
        }
        if (syncing != null && mounted == null) return;
        var current = folders;
        string target = selected;
        var page = Dashboard;
        switching = true;
        page.FolderPage.IsEnabled = SignOut.IsEnabled = false;
        try
        {
            await Task.Run(() => current.Validate(target));
            if (closing || current != folders) return;
            bool resume = syncing != null;
            if (resume)
            {
                syncing!.Cancel();
                if (active != null) await active;
                if (closing || current != folders) return;
            }
            var fallback = resume ? confirmed : null;
            confirmed = target;
            ShowFolderPage();
            StartMount(fallback);
        }
        catch (Exception ex)
        {
            if (current == folders && !closing)
                Dashboard.FolderHint.ToolTip = Dashboard.FolderHint.Text = Describe(ex);
        }
        finally
        {
            switching = false;
            page.FolderPage.IsEnabled = SignOut.IsEnabled = true;
        }
    }
}
