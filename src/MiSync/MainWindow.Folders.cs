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
        SyncPage.Visibility = confirmed == null ? Visibility.Collapsed : Visibility.Visible;
        FolderCard.IsEnabled = syncing == null || mounted != null;
        ShowIssues(issues);
        FolderPage.Visibility = Visibility.Visible;
        CancelFolder.Visibility = confirmed == null ? Visibility.Collapsed : Visibility.Visible;
        PreviewFolder(confirmed ?? saved);
    }

    private void PreviewFolder(string parent)
    {
        selected = parent;
        ParentPath.ToolTip = ParentPath.Text = parent;
        FolderPreview.ToolTip = FolderPreview.Text = "实际路径  " + folders!.Root(parent);
        bool pending = !StringComparer.OrdinalIgnoreCase.Equals(parent, confirmed);
        FolderActions.Visibility = pending ? Visibility.Visible : Visibility.Collapsed;
        DeleteNotice.Visibility = pending ? Visibility.Collapsed : Visibility.Visible;
        FolderHint.ToolTip = FolderHint.Text = pending && !StringComparer.OrdinalIgnoreCase.Equals(parent, saved)
            ? "旧目录会保留，未上传的修改不会自动迁移。请先完成上传。"
            : "";
        ApplyFolder.Content = confirmed == null ? "开始同步" : "确认位置";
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
            ShowFolderPage();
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
