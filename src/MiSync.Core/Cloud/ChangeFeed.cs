using System.Net;
using System.Text.Json;

namespace MiSync.Core.Cloud;

internal sealed class CloudOperationException(string message) : IOException(message);

/// <summary>Optional directory cache, used only by the serialized sync passes.</summary>
public interface IChangeFeed
{
    Task RefreshIndexAsync(CancellationToken ct);
    /// <returns>Null if a live ListAsync request is required, including unverified directories.</returns>
    IReadOnlyList<DriveItem>? CachedChildren(string parentId);
    void RememberItem(string parentId, DriveItem item);
}

public sealed partial class XiaomiDrive : IChangeFeed
{
    private const int FeedLimit = 200;
    private readonly Dictionary<string, string> parentById = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Folder> children = new(StringComparer.Ordinal);

    private sealed class Folder
    {
        private readonly Dictionary<string, DriveItem> entries = new(StringComparer.Ordinal);
        private FolderSnapshot? snapshot;
        public int Count => entries.Count;
        public DriveItem? Find(string id) => entries.GetValueOrDefault(id);
        public void Set(DriveItem item)
        {
            if (Find(item.Id) == item) return;
            entries[item.Id] = item;
            snapshot = null;
        }
        public void Remove(string id)
        {
            if (entries.Remove(id)) snapshot = null;
        }

        public FolderSnapshot? Snapshot()
        {
            if (snapshot != null) return snapshot;
            foreach (var item in entries.Values)
            {
                if (item.IsFolder) continue;
                if (item.Sha1 is not { Length: 40 } hash) return null;
                foreach (char c in hash)
                    if (!Uri.IsHexDigit(c)) return null;
            }
            return snapshot = new(entries.Values.ToArray());
        }
    }
    private string cursor = "";
    private bool feedUnavailable, indexReady;

    public async Task RefreshIndexAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (feedUnavailable) return;
        indexReady = false;
        try
        {
            bool initial = cursor.Length == 0;
            string token = cursor;
            var visited = new HashSet<string>(StringComparer.Ordinal) { token };
            // Stage incremental changes until the final page succeeds. For the much
            // larger initial scan the entire index is private until root verification.
            List<Change>? pending = initial ? null : [];
            if (initial) ClearIndex();
            while (true)
            {
                var data = await GetAsync("/drive/v2/user/records/sync", new()
                {
                    ["limit"] = FeedLimit.ToString(System.Globalization.CultureInfo.InvariantCulture),
                    ["syncToken"] = token
                }, ct).ConfigureAwait(false);
                if (!data.TryGetProperty("list", out var rows) || rows.ValueKind != JsonValueKind.Array)
                    throw new InvalidDataException("增量目录格式异常。");
                string next = Required(data, "syncToken");
                bool more = Field(data, "hasMore")?.ToLowerInvariant() switch
                {
                    "true" or "1" => true,
                    "false" or "0" => false,
                    _ => throw new InvalidDataException("增量目录缺少翻页状态。")
                };
                if ((more || rows.GetArrayLength() > 0 || next != token) && !visited.Add(next))
                    throw new InvalidDataException("增量目录未正常翻页。");
                if (more && (rows.GetArrayLength() == 0 || visited.Count > 100000))
                    throw new InvalidDataException("增量目录不完整。");
                foreach (var row in rows.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    var change = ParseChange(row);
                    if (initial) Apply(change);
                    else pending!.Add(change);
                }
                token = next;
                if (!more) break;
            }

            if (initial) await VerifyRootAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (pending != null) foreach (var change in pending) Apply(change);
            cursor = token;
            indexReady = true;
        }
        catch (Exception ex) when (ex is InvalidDataException or CloudOperationException ||
            ex is StatusError { ResponseCode: HttpStatusCode.NotFound or HttpStatusCode.MethodNotAllowed
                or HttpStatusCode.BadRequest or HttpStatusCode.Gone or HttpStatusCode.NotImplemented })
        {
            // This endpoint is optional. Never turn unsupported data into a successful
            // empty listing. Transient HTTP, sign-in and cancellation errors propagate.
            feedUnavailable = true;
            ClearIndex();
        }
    }

    private void ClearIndex()
    {
        parentById.Clear();
        children.Clear();
        cursor = "";
        indexReady = false;
    }

    private readonly record struct Change(string Id, string? Parent, DriveItem? Item);

    private static Change ParseChange(JsonElement row)
    {
        string id = Id(Required(row, "id"));
        string status = Required(row, "status").ToLowerInvariant();
        if (status is "deleted" or "purged") return new(id, null, null);
        string privacy = Required(row, "privacyStatus");
        if (!privacy.Equals("NORMAL", StringComparison.OrdinalIgnoreCase)) return new(id, null, null);
        string parent = Id(Required(row, "parentId"));
        if (status != "normal" || id == "0" || parent == id)
            throw new InvalidDataException("增量目录记录异常。");
        return new(id, parent, ParseItem(row, id));
    }

    private void Apply(Change change)
    {
        if (change.Parent != null && change.Item != null && parentById.GetValueOrDefault(change.Id) == change.Parent)
        {
            children[change.Parent].Set(change.Item);
            return;
        }
        if (parentById.Remove(change.Id, out var previous))
        {
            var siblings = children[previous];
            siblings.Remove(change.Id);
            if (siblings.Count == 0) children.Remove(previous);
        }
        if (change.Item == null || change.Parent == null) return;
        parentById[change.Id] = change.Parent;
        if (!children.TryGetValue(change.Parent, out var items))
            children[change.Parent] = items = new();
        items.Set(change.Item);
    }

    private async Task VerifyRootAsync(CancellationToken ct)
    {
        const int limit = 100;
        var data = await ChildrenAsync("0", 1, limit, ct).ConfigureAwait(false);
        var rows = Records(data);
        children.TryGetValue("0", out var root);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var row in rows.EnumerateArray())
        {
            ct.ThrowIfCancellationRequested();
            if (Field(row, "status")?.ToLowerInvariant() is "deleted" or "purged") continue;
            if (Field(row, "privacyStatus") is { } privacy && !privacy.Equals("NORMAL", StringComparison.OrdinalIgnoreCase))
                continue;
            var item = ParseItem(row);
            if (Field(row, "parentId") is { } parent && parent != "0" ||
                root == null || !seen.Add(item.Id) || root.Find(item.Id) is not { } known ||
                known.Name != item.Name || known.IsFolder != item.IsFolder || known.Size != item.Size ||
                (item.Sha1 != null && known.Sha1 != null && !item.Sha1.Equals(known.Sha1, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("增量目录与云盘根目录不一致。");
        }
        bool more = Field(data, "hasMore")?.ToLowerInvariant() switch
        {
            "true" or "1" => true,
            "false" or "0" => false,
            _ => long.TryParse(Field(data, "allCount"), out long count) ? count > limit : rows.GetArrayLength() == limit
        };
        if ((!more && seen.Count != (root?.Count ?? 0)) || (more && (root?.Count ?? 0) <= seen.Count))
            throw new InvalidDataException("增量目录的根目录数量异常。");
    }

    public IReadOnlyList<DriveItem>? CachedChildren(string parentId)
    {
        if (!indexReady) return null;
        // A move, deletion, or privacy change may detach a whole subtree without
        // sending one record per descendant. Only serve folders reachable from root.
        string folder = parentId;
        for (int depth = 0; folder != "0"; depth++)
        {
            if (depth >= 512 || !parentById.TryGetValue(folder, out var parent) ||
                children[parent].Find(folder)?.IsFolder != true) return null;
            folder = parent;
        }
        return children.TryGetValue(parentId, out var items) ? items.Snapshot() : FolderSnapshot.Empty;
    }

    public void RememberItem(string parentId, DriveItem item)
    {
        if (indexReady) Apply(new(item.Id, parentId, item));
    }
}
