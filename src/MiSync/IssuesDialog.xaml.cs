using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows.Input;
using System.Windows;
using System.Windows.Data;
using MiSync.Core.Sync;

namespace MiSync;

public partial class IssuesDialog : Window
{
    public IssuesDialog(MainWindow owner, IReadOnlyList<SyncIssue> issues)
    {
        InitializeComponent();
#if NETFRAMEWORK
        FrameworkTheme.TrackCaption(this);
#endif
        Owner = owner;
        Files.ItemsSource = issues;
        CountLabel.Text = $"{issues.Count} 项未同步";
        if (issues.Any(i => i.CanRetryUpload))
            RetryHint.Text = "重试会在当前位置补传完整文件，保留原位置副本。";
        CopyFeedback.Text = "选中后按 Ctrl+C 复制相对路径";
        Retry.SetBinding(IsEnabledProperty, new Binding("IsEnabled") { Source = owner.OpenDrive });
    }

    private void CanCopyPath(object sender, CanExecuteRoutedEventArgs e) =>
        e.CanExecute = Files?.SelectedItem is SyncIssue;

    private void CopyPath(object sender, ExecutedRoutedEventArgs e)
    {
        if (Files.SelectedItem is not SyncIssue issue) return;
        try
        {
            Clipboard.SetText(issue.RelativePath);
            CopyFeedback.Text = "已复制相对路径";
        }
        catch (ExternalException) { CopyFeedback.Text = "剪贴板不可用，请重试"; }
    }

    private void SelectionChanged(object sender, RoutedEventArgs e) => CopyFeedback.Text = "Ctrl+C 复制相对路径";

    private void RetryClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
