namespace MiSync.Core.Cloud;

internal interface IFileRecycler
{
    Task RecycleAsync(string parent, DriveItem expected, Func<bool> stillMissing, CancellationToken ct);
}

public sealed partial class XiaomiDrive : IFileRecycler
{
    async Task IFileRecycler.RecycleAsync(string parent, DriveItem expected, Func<bool> stillMissing, CancellationToken ct)
    {
        if (expected.IsFolder || expected.Id == "0" || expected.Sha1 is not { Length: 40 })
            throw new InvalidDataException("缺少已同步文件信息，未删除云端文件。");
        string id = Id(expected.Id);
        var row = await GetAsync(FilesPath + id, new(), ct).ConfigureAwait(false);
        if (Field(row, "status")?.ToLowerInvariant() is "deleted" or "purged")
        {
            Apply(new(id, null, null));
            return;
        }
        DriveItem current = ParseItem(row);
        if (Field(row, "parentId") is not { } parentId)
        {
            var listing = await ListAsync(parent, ct).ConfigureAwait(false);
            parentId = listing.Any(x => x.Id == id && x.Name == expected.Name) ? parent : "";
        }
        if (parentId != parent || current.Id != id || current.IsFolder || current.Name != expected.Name ||
            current.Size != expected.Size || !SameHash(current.Sha1, expected.Sha1) ||
            (expected.Revision != null && current.Revision != expected.Revision) ||
            (Field(row, "privacyStatus") is { } privacy && !privacy.Equals("normal", StringComparison.OrdinalIgnoreCase)) ||
            (Field(row, "status") is { } status && !status.Equals("normal", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("云端文件已变化，已取消删除，请刷新后核对。");

        ct.ThrowIfCancellationRequested();
        if (!stillMissing()) throw new InvalidDataException("本地项目已变化，已取消删除。");
        var result = await RequestAsync($"/drive/user/files/{id}/delete",
            new() { ["data"] = "{\"content\":{\"permanent\":false}}" }, ct, allowEmpty: true).ConfigureAwait(false);
        if (Field(result, "success")?.ToLowerInvariant() is "false" or "0")
            throw new IOException("小米云盘未确认移入回收站。");
        Apply(new(id, null, null));
    }
}
