using System;
using System.Windows.Controls;
using System.Windows.Threading;

namespace MiSync;

// The visual tree, its display clock and its counters have one account lifetime.
public partial class SyncDashboard : UserControl
{
    private readonly DispatcherTimer summaryTimer = new();
    private DateTimeOffset? lastSync;
    private int itemCount, uploaded, downloads;

    public SyncDashboard()
    {
        InitializeComponent();
        summaryTimer.Tick += (_, _) => UpdateSummary();
        Detail.IsVisibleChanged += (_, _) => UpdateSummary();
        Unloaded += (_, _) => summaryTimer.Stop();
    }

    internal void SetStep(string heading, string message)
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

    internal void ShowSummary(int count, int sent, int received)
    {
        itemCount = count;
        uploaded = sent;
        downloads = received;
        Step.ToolTip = Step.Text = "云盘已就绪";
        lastSync = DateTimeOffset.Now;
        UpdateSummary();
    }

    private void UpdateSummary()
    {
        summaryTimer.Stop();
        if (lastSync is not DateTimeOffset synced || !Detail.IsVisible) return;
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
}
