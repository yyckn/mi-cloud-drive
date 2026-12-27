using System.Collections.Generic;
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
        Retry.SetBinding(IsEnabledProperty, new Binding("IsEnabled") { Source = owner.SyncNow });
    }

    private void RetryClick(object sender, RoutedEventArgs e) => DialogResult = true;
}
