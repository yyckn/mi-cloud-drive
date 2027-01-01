namespace MiSync.Core.Sync;

public sealed record SyncProgress(int Scanned, int ToCloud, int ToLocal, int Conflicts, string RelativePath);
public sealed record SyncResult(int Scanned, int ToCloud, int ToLocal, int Conflicts, IReadOnlyList<SyncIssue> Issues)
{
    public int Recycled { get; init; }
    public bool FullScan { get; init; } = true;
}
public sealed record SyncIssue(string RelativePath, string Message)
{
    public bool CanRetryUpload => !string.IsNullOrEmpty(RetryIdentity);
    internal string? RetryIdentity { get; init; }
}

public interface ISyncPass
{
    Task<SyncResult> SyncAsync(IEnumerable<string>? relativePaths = null,
        IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default);
}
