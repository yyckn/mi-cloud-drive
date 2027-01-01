using MiSync.Core.Cloud;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace MiSync.Core.Sync;

internal interface IDeleteEvents
{
    void OnWatcherReset();
    void OnRemoved(string? relative);
    void OnRestored(string? relative);
    void OnRenamed(string? source, string? target);
}

/// <summary>Serializes manual sync, Windows file system notifications and remote polls.</summary>
public sealed class SyncRunner(ISyncPass engine, string localRoot)
{
    private const int PollMs = 120_000;
    private const int SettleMs = 400;
    private const int MaxDelayMs = 2_500;
    private const int MaxPaths = 2_048;
    private readonly object gate = new();
    private readonly HashSet<string> paths = new(StringComparer.OrdinalIgnoreCase);
    // Work lives under gate, only a single wake-up needs to be queued.
    private readonly Channel<byte> wake = Channel.CreateBounded<byte>(new BoundedChannelOptions(1)
    {
        SingleReader = true, FullMode = BoundedChannelFullMode.DropWrite
    });
    private int running;
    private bool manual, overflow, resetWatcher;
    private long firstChange, lastChange;

    public void RequestFullSync()
    {
        lock (gate)
        {
            if (manual) return;
            manual = true;
            paths.Clear();
        }
        wake.Writer.TryWrite(0);
    }

    public Task RunAsync(IProgress<SyncProgress> progress, IProgress<SyncResult> completed,
        IProgress<string> retrying, CancellationToken ct) => Task.Run(async () =>
    {
        if (Interlocked.CompareExchange(ref running, 1, 0) != 0)
            throw new InvalidOperationException("此文件夹已经在同步。");
        FileSystemWatcher? watcher = null;
        try
        {
            long nextPoll = Environment.TickCount64;
            int failures = 0;
            IReadOnlyList<SyncIssue> outstanding = [];
            while (true)
            {
                var batch = await WaitForWorkAsync(nextPoll, failures > 0, ct);
                if (watcher == null || batch.ResetWatcher)
                {
                    watcher?.Dispose();
                    watcher = StartWatcher();
                }

                SyncResult result;
                try
                {
                    result = await engine.SyncAsync(batch.Paths, progress, ct);
                }
                catch (Exception error) when (!ct.IsCancellationRequested && IsTransient(error))
                {
                    // The next pass is full so the failed batch cannot be lost. Local
                    // notifications cannot bypass backoff, but a manual request can.
                    failures = Math.Min(7, failures + 1);
                    int seconds = Math.Min(120, 1 << failures);
                    nextPoll = Environment.TickCount64 + seconds * 1000;
                    retrying.Report($"暂时无法连接小米云盘，{seconds} 秒后重试。");
                    continue;
                }

                failures = 0;
                if (batch.Paths == null) nextPoll = Environment.TickCount64 + PollMs;
                outstanding = MergeIssues(outstanding, result.Issues, batch.Paths);
                completed.Report(result with { FullScan = batch.Paths == null, Issues = outstanding });
            }
        }
        finally
        {
            watcher?.Dispose();
            (engine as IDeleteEvents)?.OnWatcherReset();
            Volatile.Write(ref running, 0);
        }
    }, ct);

    // A successful incremental pass clears only the paths it examined, not unrelated
    // errors. Keep the previous snapshot immutable while a retry dialog is open.
    internal static IReadOnlyList<SyncIssue> MergeIssues(IReadOnlyList<SyncIssue> previous,
        IReadOnlyList<SyncIssue> current, string[]? paths)
    {
        if (paths == null || previous.Count == 0) return current;
        var checkedPaths = new HashSet<string>(paths, StringComparer.OrdinalIgnoreCase);
        var failed = new HashSet<string>(current.Select(x => x.RelativePath), StringComparer.OrdinalIgnoreCase);
        var next = new List<SyncIssue>(previous.Count);
        foreach (var issue in previous)
        {
            string path = issue.RelativePath;
            if (failed.Contains(path)) continue;
            // Failure on an ancestor prevents its descendants from being rechecked.
            bool keep = !checkedPaths.Contains(path);
            for (int end = path.LastIndexOf('\\'); end > 0; end = path.LastIndexOf('\\', end - 1))
            {
                string parent = path.Substring(0, end);
                if (failed.Contains(parent)) { keep = true; break; }
                if (checkedPaths.Contains(parent)) keep = false;
            }
            if (keep) next.Add(issue);
        }
        if (next.Count == previous.Count && current.Count == 0) return previous;
        next.AddRange(current);
        return next;
    }

    private static bool IsTransient(Exception error) => error switch
    {
        StatusError http => http.ResponseCode is HttpStatusCode.RequestTimeout
            or (HttpStatusCode)429 or >= HttpStatusCode.InternalServerError,
        HttpRequestException or SocketException or TimeoutException or OperationCanceledException => true,
        IOException { InnerException: SocketException } => true,
        _ => false
    };

    private FileSystemWatcher StartWatcher()
    {
        var watcher = new FileSystemWatcher(localRoot, "*")
        {
            IncludeSubdirectories = true,
            InternalBufferSize = 64 * 1024,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size | NotifyFilters.Attributes
        };
        var deletes = engine as IDeleteEvents;
        watcher.Created += (_, e) => { deletes?.OnRestored(e.Name); Changed(e.Name); };
        watcher.Changed += (_, e) => Changed(e.Name);
        watcher.Deleted += (_, e) => { deletes?.OnRemoved(e.Name); Changed(e.Name); };
        watcher.Renamed += (_, e) =>
        {
            deletes?.OnRenamed(e.OldName, e.Name);
            Changed(e.OldName);
            Changed(e.Name);
        };
        watcher.Error += (_, _) =>
        {
            deletes?.OnWatcherReset();
            lock (gate)
            {
                overflow = resetWatcher = true;
                paths.Clear();
            }
            wake.Writer.TryWrite(0);
        };
        try
        {
            watcher.EnableRaisingEvents = true;
            return watcher;
        }
        catch
        {
            watcher.Dispose();
            throw;
        }
    }

    private void Changed(string? path)
    {
        if (!string.IsNullOrEmpty(path) && SyncPath.Ignore(Path.GetFileName(path))) return;
        lock (gate)
        {
            if (manual || overflow) return;
            if (string.IsNullOrEmpty(path) || paths.Count >= MaxPaths)
            {
                overflow = true;
                paths.Clear();
            }
            else
            {
                lastChange = Environment.TickCount64;
                bool first = paths.Count == 0;
                paths.Add(path!);
                // The waiter rechecks lastChange at its deadline. Later events can
                // extend that deadline but cannot make it earlier.
                if (!first) return;
                firstChange = lastChange;
            }
        }
        wake.Writer.TryWrite(0);
    }

    private async Task<(string[]? Paths, bool ResetWatcher)> WaitForWorkAsync(long deadline, bool backoff, CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            int delay;
            lock (gate)
            {
                long now = Environment.TickCount64;
                if (manual || (!backoff && overflow) || now >= deadline)
                {
                    bool reset = resetWatcher;
                    resetWatcher = manual = overflow = false;
                    paths.Clear();
                    return (null, reset);
                }
                long due = deadline;
                if (!backoff && paths.Count > 0)
                {
                    due = Math.Min(deadline, Math.Min(firstChange + MaxDelayMs, lastChange + SettleMs));
                    if (now >= due)
                    {
                        string[] batch = [.. paths];
                        paths.Clear();
                        return (batch, false);
                    }
                }
                delay = (int)(due - now);
            }

            using var timer = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timer.CancelAfter(delay);
            try { await wake.Reader.ReadAsync(timer.Token); }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        }
    }
}
