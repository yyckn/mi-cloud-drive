using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiSync.Core.Cloud;
using MiSync.Core.Sync;

namespace MiSync.Core.Mount;

/// <summary>A single account's Windows sync root. The Explorer navigation item points at this directory.</summary>
public sealed class MountedDrive : IDisposable, ISyncPass, IDeleteEvents
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly ICloudDrive cloud;
    private readonly IChangeFeed? feed;
    private readonly CloudConnection connection;
    private readonly string statePath;
    private readonly ConcurrentDictionary<string, DriveItem> online = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> locations = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DriveItem> baseline = new(Names);
    // Only entries actually observed in this connection can produce a delete.
    // Missing items on startup, watcher overflow and renames are never proof of a delete.
    private sealed record Observed(string Parent, DriveItem Item);
    private sealed record Removal(Observed File, long At);
    private readonly ConcurrentDictionary<string, Observed> observed = new(Names);
    private readonly ConcurrentDictionary<string, Removal> pending = new(Names);
    private sealed record Move(string Source, Observed File);
    private readonly ConcurrentDictionary<string, Move> moves = new(Names);

    void IDeleteEvents.OnRenamed(string? source, string? target)
    {
        var events = (IDeleteEvents)this;
        if (source != null && target != null && cloud is IFileRecycler &&
            !Names.Equals(source, target) && Path.GetFileName(source) == Path.GetFileName(target) &&
            observed.TryRemove(source, out var original))
        {
            events.OnRestored(target);
            moves[target] = new(source, original);
            return;
        }
        events.OnRestored(source);
        events.OnRestored(target);
    }

    void IDeleteEvents.OnRemoved(string? relative)
    {
        if (relative == null || cloud is not IFileRecycler) return;
        moves.TryRemove(relative, out _);
        if (observed.TryRemove(relative, out var file))
            pending[relative] = new(file, Environment.TickCount64);
        else if (!pending.IsEmpty)
        {
            string prefix = relative + Path.DirectorySeparatorChar;
            foreach (var child in pending.Keys)
                if (child.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) pending.TryRemove(child, out _);
        }
    }

    void IDeleteEvents.OnRestored(string? relative)
    {
        if (relative != null)
        {
            moves.TryRemove(relative, out _);
            pending.TryRemove(relative, out _);
            observed.TryRemove(relative, out _);
            // NTFS often reports cross-directory moves as Deleted + Created, not Renamed.
            if (pending.IsEmpty) return;
            foreach (var pair in pending)
            {
                if (Path.GetFileName(relative) != pair.Value.File.Item.Name) continue;
                try
                {
                    var target = Path.Combine(Root, relative);
                    if (Placeholders.Inspect(target).Identity != pair.Value.File.Item.Id) continue;
                    if (((ICollection<KeyValuePair<string, Removal>>)pending).Remove(pair))
                        moves[relative] = new(pair.Key, pair.Value.File);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // An inaccessible target cannot safely be distinguished from a move.
                    ((ICollection<KeyValuePair<string, Removal>>)pending).Remove(pair);
                    return;
                }
            }
        }
    }

    private ExplorerDrive? mount;
    private bool changed;
    private readonly SemaphoreSlim gate = new(1, 1);
    private Dictionary<string, string>? requestedUploads;

    // The UI can authorize one full pass, only for the exact placeholders it displayed.
    public void RetryIssues(IReadOnlyList<SyncIssue> issues)
    {
        var targets = new Dictionary<string, string>(Names);
        foreach (var issue in issues)
            if (issue.RetryIdentity is { Length: > 0 } id) targets[issue.RelativePath] = id;
        Interlocked.Exchange(ref requestedUploads, targets);
    }
    public string Root { get; }
    private ExplorerDrive Sidebar => mount ?? throw new InvalidOperationException("云盘尚未连接。");
    public string PathInExplorer => Sidebar.Path;
    public string ShellPath => Sidebar.ShellPath;
    public Guid NamespaceId => Sidebar.NamespaceId;

    public MountedDrive(string home, ICloudDrive cloud, Action<string> activity, string? previousHome = null)
    {
        this.cloud = cloud;
        feed = cloud as IChangeFeed;
        ArgumentException.ThrowIfNullOrWhiteSpace(cloud.AccountId);
        var account = SyncLocation.Account(home, cloud.AccountId);
        statePath = Path.Combine(account, "catalog.json");
        Root = Path.Combine(account, "小米云盘");
        var previousRoot = previousHome == null ? null : Path.Combine(SyncLocation.Account(previousHome, cloud.AccountId), "小米云盘");
        connection = new CloudConnection(Root, cloud, id => online.GetValueOrDefault(id), activity,
            previousRoot, id => locations.GetValueOrDefault(id));
    }

    public void Connect()
    {
        if (mount != null) return;
        var dirs = new Stack<DirectoryInfo>();
        for (var dir = new DirectoryInfo(Root); dir != null; dir = dir.Parent) dirs.Push(dir);
        while (dirs.TryPop(out var dir))
        {
            if (!dir.Exists) dir.Create();
            if (!Names.Equals(dir.FullName, Root)) CloudConnection.CheckParent(dir.FullName);
            else CloudConnection.CheckRoot(Root, cloud.AccountId);
        }
        if (new FileInfo(statePath).IsLink()) throw new IOException("索引文件不能是链接。");
        if (File.Exists(statePath))
        {
            using var file = File.OpenRead(statePath);
            var saved = JsonSerializer.Deserialize<Dictionary<string, DriveItem>>(file)
                ?? throw new InvalidDataException("本地云盘索引不完整。");
            foreach (var (path, item) in saved)
            {
                baseline[path] = item;
                locations[item.Id] = path;
                online[item.Id] = item;
            }
        }
        connection.Connect();
        mount = connection.Sidebar;
    }

    public void Dispose()
    {
        mount = null;
        connection.Dispose();
    }

    public async Task<SyncResult> SyncAsync(IEnumerable<string>? relativePaths = null,
        IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (mount == null) throw new InvalidOperationException("云盘尚未连接。");
            var retry = relativePaths == null ? Interlocked.Exchange(ref requestedUploads, null) : null;
            if (relativePaths == null && feed != null)
                await feed.RefreshIndexAsync(cancellationToken).ConfigureAwait(false);
            var pass = new IndexPass(this, progress, cancellationToken, retry);
            return await pass.ExecuteAsync(relativePaths).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                if (changed)
                {
                    var temporary = statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            await JsonSerializer.SerializeAsync(file, baseline).ConfigureAwait(false);
                            file.Flush(true);
                        }
                        File.Move(temporary, statePath, true);
                        changed = false;
                    }
                    finally { File.Delete(temporary); }
                }
            }
            finally { gate.Release(); }
        }
    }

    private void Remember(string path, DriveItem item)
    {
        online[item.Id] = item;
        locations[item.Id] = path;
        if (baseline.GetValueOrDefault(path) == item) return;
        baseline[path] = item;
        changed = true;
    }

    private sealed class Selection
    {
        public readonly Dictionary<string, Selection> Next = new(Names);
        public bool All;
        public void Include(string path)
        {
            if (Path.IsPathRooted(path)) throw new InvalidDataException("无效的变动路径。");
            var current = this;
            foreach (string part in path.Split(['/', '\\']))
            {
                SyncEngine.ValidateName(part);
                if (!current.Next.TryGetValue(part, out var node))
                    current.Next[part] = node = new();
                current = node;
            }
            current.All = true;
        }
    }

    private sealed class IndexPass(MountedDrive owner, IProgress<SyncProgress>? progress, CancellationToken ct,
        Dictionary<string, string>? retry)
    {
        private readonly List<SyncIssue> errors = [];
        private readonly HashSet<string> seen = new(StringComparer.Ordinal) { "0" };
        // Keep suppressing the old placeholder for this pass even if the destination is visited first.
        private readonly HashSet<string> moving = new(owner.moves.Values.Select(m => m.Source), Names);
        private int count, sent, conflicts, recycled;
        private long lastReport;

        public async Task<SyncResult> ExecuteAsync(IEnumerable<string>? paths)
        {
            Selection? filter = null;
            if (paths != null)
            {
                filter = new();
                foreach (var path in paths)
                {
                    try { filter.Include(path); }
                    catch (InvalidDataException ex) { errors.Add(new(path, ex.Message)); }
                }
            }
            await VisitAsync("0", "", filter);
            return new(count, sent, 0, conflicts, errors) { Recycled = recycled };
        }

        private async Task VisitAsync(string parentId, string relative, Selection? selection)
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(owner.Root, relative);
            if (relative.Length != 0) _ = Placeholders.Inspect(full); // Refuse foreign reparse points.
            var list = owner.feed?.CachedChildren(parentId) ?? await owner.cloud.ListAsync(parentId, ct);
            var children = new Dictionary<string, DriveItem>(Names);
            var ambiguous = new HashSet<string>(Names);
            var names = new HashSet<string>(Names);
            foreach (var remote in list)
            {
                if (!children.TryAdd(remote.Name, remote)) ambiguous.Add(remote.Name);
            }
            if (selection == null)
            {
                foreach (string path in Directory.EnumerateFileSystemEntries(full))
                    if (!names.Add(Path.GetFileName(path))) ambiguous.Add(Path.GetFileName(path));
                names.UnionWith(children.Keys);
            }
            else names.UnionWith(selection.Next.Keys);

            // Materialize all immediate names before descending, so Explorer can display the root early.
            var nested = new List<(string Id, string Relative, Selection? Selection)>();
            foreach (var name in names)
            {
                ct.ThrowIfCancellationRequested();
                if (SyncEngine.Ignore(name) || name.StartsWith("~$", StringComparison.Ordinal)) continue;
                string path = Path.Combine(relative, name);
                try
                {
                    SyncEngine.ValidateName(name);
                    if (ambiguous.Contains(name)) throw new IOException("存在多个同名项目，未自动合并。");
                    children.TryGetValue(name, out var item);
                    if (item != null && (string.IsNullOrWhiteSpace(item.Id) || item.Id == "0"))
                        throw new InvalidDataException("云盘返回的项目标识无效。");
                    string local = Path.Combine(full, name);
                    var previous = owner.baseline.GetValueOrDefault(path);
                    var attributes = Attributes(local);
                    if (attributes == null && moving.Contains(path)) continue;
                    if (attributes == null && owner.pending.TryGetValue(path, out var removal))
                    {
                        // A poll can race a replacement save. Wait for the watcher's settle interval.
                        long remaining = 400 - (Environment.TickCount64 - removal.At);
                        if (remaining > 0) await Task.Delay((int)remaining, ct);
                        var expected = removal.File.Item;
                        bool Missing() => owner.pending.TryGetValue(path, out var request) &&
                            ReferenceEquals(request, removal) && Directory.Exists(full) && Attributes(local) == null;
                        try
                        {
                            if (!Missing()) continue;
                            if (parentId != removal.File.Parent || previous != expected ||
                                (item != null && (item.IsFolder || !EqualVersion(expected, item) ||
                                item.Name != expected.Name || item.Revision != expected.Revision)))
                                throw new InvalidDataException("文件版本或位置已变化，未删除云端文件。");
                            if (item != null)
                            {
                                await ((IFileRecycler)owner.cloud).RecycleAsync(parentId, expected, Missing, ct);
                                recycled++;
                            }
                            owner.baseline.Remove(path);
                            owner.online.TryRemove(expected.Id, out _);
                            owner.locations.TryRemove(expected.Id, out _);
                            owner.changed = true;
                            ((ICollection<KeyValuePair<string, Removal>>)owner.pending).Remove(new(path, removal));
                            count++;
                            continue;
                        }
                        catch (InvalidDataException)
                        {
                            ((ICollection<KeyValuePair<string, Removal>>)owner.pending).Remove(new(path, removal));
                            throw;
                        }
                    }
                    if (attributes != null && owner.pending.ContainsKey(path) && Attributes(local) != null)
                        owner.pending.TryRemove(path, out _);
                    if (attributes == null && item == null) continue;
                    count++;
                    if (Environment.TickCount64 - lastReport > 160)
                    {
                        progress?.Report(new(count, sent, 0, conflicts, path));
                        lastReport = Environment.TickCount64;
                    }

                    if (attributes == null)
                    {
                        if (item!.IsFolder || item.Sha1 is { Length: 40 })
                        {
                            owner.online[item.Id] = item;
                            Placeholders.Create(full, item);
                        }
                        else throw new IOException("缺少文件校验信息。");
                    }
                    else
                    {
                        var info = Placeholders.Inspect(local);
                        bool folder = attributes.Value.HasFlag(FileAttributes.Directory);
                        if (!folder && owner.moves.TryGetValue(path, out var move))
                        {
                            if (item != null || info.Identity != move.File.Item.Id)
                                throw new IOException("移动目标已存在或文件标识变化，未覆盖云端文件。");
                            item = await MoveAsync(move, path, local, parentId);
                            previous = item;
                            info = Placeholders.Inspect(local);
                        }
                        if (item != null && folder != item.IsFolder)
                            throw new IOException("文件与文件夹同名，未覆盖。");
                        if (item == null && !folder && info.Identity is { Length: > 0 } id)
                        {
                            if (info.IsPartial || retry?.GetValueOrDefault(path) != id)
                            {
                                errors.Add(new(path, info.IsPartial
                                    ? "本地文件不完整，请先从原位置或回收站恢复。"
                                    : "云端位置已变化。可尝试将本地文件重新上传到当前位置。")
                                    { RetryIdentity = info.IsPartial ? null : id });
                                continue;
                            }
                            var fresh = await owner.cloud.ListAsync(parentId, ct);
                            if (fresh.Any(x => Names.Equals(x.Name, name)))
                                throw new IOException("云端已有同名项目，未覆盖。");
                            var current = Placeholders.Inspect(local);
                            if (current.Identity != id || current.IsPartial)
                                throw new IOException("本地文件已变化，请重新核对。");
                            item = await PublishAsync(local, parentId, name, null, null);
                            previous = item;
                            info = Placeholders.Inspect(local);
                        }
                        if (item == null && (info.IsPlaceholder || previous != null))
                            throw new IOException("云端位置已变化，已保留本地项目，未重新上传。");
                        if (info.IsPlaceholder && info.Identity != item?.Id)
                            throw new IOException("文件标识发生变化，未覆盖本地项目。");
                        if (folder)
                        {
                            if (item == null)
                            {
                                item = await owner.cloud.CreateFolderAsync(parentId, name, ct);
                                if (!item.IsFolder || !Names.Equals(item.Name, name)) throw new IOException("新目录名称不一致。");
                                owner.feed?.RememberItem(parentId, item);
                            }
                            if (!info.IsPlaceholder) Placeholders.MarkUploaded(local, item);
                        }
                        else if (info.IsPlaceholder && info.IsInSync)
                        {
                            if (previous == null || !EqualVersion(previous, item!))
                            {
                                if (item!.Sha1 is not { Length: 40 }) throw new IOException("云端校验信息不完整。");
                                Placeholders.Refresh(local, item);
                            }
                        }
                        else
                        {
                            if (info.IsPartial) throw new IOException("等待文件读取完成。");
                            item = await PublishAsync(local, parentId, name, item, previous);
                        }
                        if (!folder && info.ReleaseRequested && info.IsInSync)
                            Placeholders.Release(local, item!, ct);
                    }

                    owner.Remember(path, item!);
                    if (!item!.IsFolder && item.Sha1 is { Length: 40 })
                        owner.observed[path] = new(parentId, item);
                    if (item!.IsFolder)
                    {
                        if (!seen.Add(item.Id)) throw new IOException("云盘目录重复。");
                        var child = selection?.Next[name];
                        nested.Add((item.Id, path, child?.All == true ? null : child));
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
                { errors.Add(new(path, ex.Message)); }
            }

            foreach (var child in nested)
            {
                try { await VisitAsync(child.Id, child.Relative, child.Selection); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                { errors.Add(new(child.Relative, ex.Message)); }
            }
        }

        private static FileAttributes? Attributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException) { return null; }
        }

        private static bool EqualVersion(DriveItem a, DriveItem b) => a.Id == b.Id && a.Size == b.Size &&
            a.Sha1 != null && string.Equals(a.Sha1, b.Sha1, StringComparison.OrdinalIgnoreCase);

        private async Task<DriveItem> MoveAsync(Move move, string path, string local, string parent)
        {
            var original = move.File.Item;
            string source = Path.Combine(owner.Root, move.Source);
            bool Current() => owner.moves.TryGetValue(path, out var current) && ReferenceEquals(current, move) &&
                Directory.Exists(Path.GetDirectoryName(source)) && Attributes(source) == null;
            if (!Current() || owner.baseline.GetValueOrDefault(move.Source) != original ||
                parent == move.File.Parent || original.Size <= 0 || original.Size > 4L * 1024 * 1024 * 1024)
                throw new IOException("原位置已变化或文件大小不支持移动，已保留云端原件。");
            var before = await owner.cloud.ListAsync(move.File.Parent, ct);
            if (!before.Any(x => EqualVersion(x, original) && x.Name == original.Name &&
                    x.Revision == original.Revision && !x.IsFolder) ||
                (await owner.cloud.ListAsync(parent, ct)).Any(x => Names.Equals(x.Name, original.Name)))
                throw new IOException("云端原文件已变化或目标有同名项目，移动已暂停。");

            // No atomic move in ICloudDrive. Never recycle until a distinct, verified copy is present.
            Placeholders.HydrateForMove(local, original.Id);
            if (!Current()) throw new IOException("移动已取消。");
            var copy = await owner.cloud.UploadAsync(parent, original.Name, local, null, ct);
            var matches = (await owner.cloud.ListAsync(parent, ct)).Where(x => Names.Equals(x.Name, original.Name)).ToArray();
            if (!Current() || copy.Id == original.Id || copy.IsFolder || matches.Length != 1 ||
                matches[0].IsFolder || !EqualVersion(matches[0], copy) || Placeholders.Inspect(local).Identity != original.Id)
                throw new IOException("未能确认移动目标，已保留云端原件。");
            Placeholders.MarkUploaded(local, copy);
            owner.feed?.RememberItem(parent, copy);
            owner.Remember(path, copy);
            sent++;
            bool Verified() => Current() && Placeholders.Inspect(local) is { IsInSync: true } state && state.Identity == copy.Id;
            try
            {
                await ((IFileRecycler)owner.cloud).RecycleAsync(move.File.Parent, original, Verified, ct);
                owner.baseline.Remove(move.Source);
                owner.online.TryRemove(original.Id, out _);
                owner.locations.TryRemove(original.Id, out _);
                owner.changed = true;
                return copy;
            }
            finally { ((ICollection<KeyValuePair<string, Move>>)owner.moves).Remove(new(path, move)); }
        }

        private async Task<DriveItem> PublishAsync(string local, string parent, string name, DriveItem? item, DriveItem? previous)
        {
            DriveItem uploaded;
            using (var lease = new FileStream(local, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
            {
                if (lease.Length == 0 || lease.Length > 4L * 1024 * 1024 * 1024)
                    throw new IOException("小米云盘不支持空文件或超过 4 GiB 的文件。");
                if (item != null && (previous == null || !EqualVersion(previous, item)))
                {
                    var hash = Convert.ToHexString(await SHA1.HashDataAsync(lease, ct));
                    if (!string.Equals(hash, item.Sha1, StringComparison.OrdinalIgnoreCase))
                    {
                        conflicts++;
                        throw new IOException("本地和云端内容冲突，已保留两端版本。请将本地文件另存为新名称。");
                    }
                    uploaded = item;
                }
                else
                {
                    uploaded = await owner.cloud.UploadAsync(parent, name, local, item, ct);
                    if (uploaded.IsFolder || !Names.Equals(uploaded.Name, name) || uploaded.Size != lease.Length)
                        throw new IOException("云盘上传结果异常。");
                    owner.feed?.RememberItem(parent, uploaded);
                    sent++;
                }
            }
            Placeholders.MarkUploaded(local, uploaded);
            return uploaded;
        }
    }
}
