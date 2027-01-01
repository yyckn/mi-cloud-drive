using System.Security.Cryptography;
using System.Threading.Channels;
using MiSync.Core.Cloud;
using MiSync.Core.Sync;

namespace MiSync.Tests;

internal static class RunnerTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    public static async Task RunAsync()
    {
        IssueSnapshots();
        await WatchAndManualAsync();
        await RetryAsync();
        await FatalAsync(new CloudLoginRequiredException());
        await FatalAsync(new IOException("Local drive unavailable"));
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static void IssueSnapshots()
    {
        SyncIssue a = new(@"Folder\a", "old"), b = new("b", "unrelated");
        SyncIssue changed = new(@"folder\a", "new");
        var next = SyncRunner.MergeIssues([a, b], [changed], [@"folder\a"]);
        Require(next.Count == 2 && next.Contains(changed) && next.Contains(b), "Incremental issue replaced unrelated issue");
        var blocked = SyncRunner.MergeIssues(next, [new("Folder", "access")], [@"folder\a"]);
        Require(blocked.Count == 3 && blocked.Contains(changed), "Parent error cleared an unexamined child");
        var resolved = SyncRunner.MergeIssues(blocked, [], ["FOLDER"]);
        Require(resolved.Count == 1 && resolved.Contains(b) && next.Count == 2, "Retry snapshot mutated or retained resolved paths");
        Require(SyncRunner.MergeIssues(resolved, [], null).Count == 0, "Full scan retained stale issues");
    }

    private static async Task WatchAndManualAsync()
    {
        await using var test = new Session();
        File.WriteAllText(Path.Combine(test.Local, "seed.txt"), "startup");
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        test.Cloud.Pause = release.Task;
        test.Start();
        await test.Cloud.Started.Task.WaitAsync(Timeout);
        Parallel.For(0, 10_000, _ => test.Runner.RequestFullSync());
        release.SetResult();
        var first = await test.Completed.NextAsync();
        var second = await test.Completed.NextAsync();
        Require(first is { Scanned: 1, ToCloud: 1 } && second is { Scanned: 1, ToCloud: 0 },
            "Manual request during initial scan was lost or a file transferred twice.");

        string path = Path.Combine(test.Local, "new.txt");
        for (int i = 1; i <= 12; i++) File.WriteAllText(path, $"save {i}");
        var incremental = await test.Completed.NextAsync();
        Require(incremental is { Scanned: 1, ToCloud: 1 } && test.Cloud.LastText == "save 12",
            "Watcher should batch file saves and only sync the affected path.");

        test.Runner.RequestFullSync();
        var full = await test.Completed.NextAsync();
        Require(full is { Scanned: 2, ToCloud: 0 } && test.Cloud.Passes == 4,
            "Manual sync must be full and repeated requests should coalesce.");
        await test.CancelAsync();
    }

    private static async Task RetryAsync()
    {
        await using var test = new Session();
        test.Cloud.Failure = new HttpRequestException("private diagnostic detail");
        test.Start();
        string message = await test.Retrying.NextAsync();
        Require(!message.Contains("private", StringComparison.OrdinalIgnoreCase), "Raw network error reached the UI.");
        var result = await test.Completed.NextAsync();
        Require(test.Cloud.Passes == 2 && result.Issues.Count == 0, "Transient exception was not retried.");
        test.Cloud.Failure = new TimeoutException();
        test.Runner.RequestFullSync();
        await test.Retrying.NextAsync();
        test.Runner.RequestFullSync();
        await test.Completed.NextAsync().WaitAsync(TimeSpan.FromSeconds(1.5));
        Require(test.Cloud.Passes == 4, "Manual request did not interrupt retry backoff.");
        await test.CancelAsync();
    }

    private static async Task FatalAsync(Exception failure)
    {
        await using var test = new Session();
        test.Cloud.Failure = failure;
        test.Start();
        try
        {
            await test.Running.WaitAsync(Timeout);
            throw new InvalidOperationException("Fatal failure was swallowed.");
        }
        catch (Exception ex) when (ReferenceEquals(ex, failure)) { }
        Require(test.Cloud.Passes == 1, "Fatal error entered the retry loop.");
    }

    private sealed class Reports<T> : IProgress<T>
    {
        private readonly Channel<T> events = Channel.CreateUnbounded<T>();
        public void Report(T value) => events.Writer.TryWrite(value);
        public Task<T> NextAsync() => events.Reader.ReadAsync().AsTask().WaitAsync(Timeout);
    }

    private sealed class Session : IAsyncDisposable
    {
        private readonly string root = Directory.CreateTempSubdirectory("MiSyncRunner-").FullName;
        private readonly CancellationTokenSource stop = new();
        public readonly TestDrive Cloud = new();
        public readonly Reports<SyncResult> Completed = new();
        public readonly Reports<string> Retrying = new();
        public string Local { get; }
        public SyncRunner Runner { get; }
        public Task Running { get; private set; } = Task.CompletedTask;

        public Session()
        {
            Local = Directory.CreateDirectory(Path.Combine(root, "local")).FullName;
            Runner = new SyncRunner(new SyncEngine(Local, "test", Path.Combine(root, "state"), Cloud), Local);
        }

        public void Start() => Running = Runner.RunAsync(new Reports<SyncProgress>(), Completed, Retrying, stop.Token);

        public async Task CancelAsync()
        {
            stop.Cancel();
            try { await Running.WaitAsync(Timeout); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
            Require(Running.IsCanceled, "Runner did not observe cancellation.");
        }

        public async ValueTask DisposeAsync()
        {
            stop.Cancel();
            try { await Running.WaitAsync(Timeout); }
            catch (Exception) when (Running.IsCanceled || Running.IsFaulted) { }
            stop.Dispose();
            Directory.Delete(root, true);
        }
    }

    private sealed class TestDrive : ICloudDrive
    {
        private readonly Dictionary<string, DriveItem> files = [];
        public string AccountId => "test-account";
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Pause { get; set; } = Task.CompletedTask;
        public Exception? Failure;
        public int Passes;
        public string? LastText { get; private set; }

        public async Task<IReadOnlyList<DriveItem>> ListAsync(string parentId, CancellationToken ct)
        {
            if (parentId != "0") return files.Values.ToArray();
            Interlocked.Increment(ref Passes);
            Started.TrySetResult();
            await Pause.WaitAsync(ct);
            if (Interlocked.Exchange(ref Failure, null) is { } failure) throw failure;
            return [new DriveItem("folder", "test", true, 0, null, null)];
        }

        public async Task<DriveItem> UploadAsync(string parentId, string name, string filePath, DriveItem? existing, CancellationToken ct)
        {
            var data = await File.ReadAllBytesAsync(filePath, ct);
            LastText = System.Text.Encoding.UTF8.GetString(data);
            return files[name] = new DriveItem(name, name, false, data.Length, Convert.ToHexString(SHA1.HashData(data)), null);
        }

        public Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected folder creation.");

        public Task DownloadAsync(DriveItem item, Stream destination, CancellationToken ct) =>
            throw new InvalidOperationException("Unexpected download.");
    }
}
