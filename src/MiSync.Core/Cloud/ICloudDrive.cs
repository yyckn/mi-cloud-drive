namespace MiSync.Core.Cloud;

public sealed record DriveItem(string Id, string Name, bool IsFolder, long Size, string? Sha1,
    DateTimeOffset? Modified, string? Revision = null);

public interface ICloudDrive
{
    string AccountId { get; }
    Task<IReadOnlyList<DriveItem>> ListAsync(string parentId, CancellationToken ct);
    Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken ct);
    Task<DriveItem> UploadAsync(string parentId, string name, string filePath, DriveItem? existing, CancellationToken ct);
    Task DownloadAsync(DriveItem item, Stream destination, CancellationToken ct);
}

public sealed class CloudLoginRequiredException(string message = "登录已失效，请重新扫码登录。") : Exception(message);
