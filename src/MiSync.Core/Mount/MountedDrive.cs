using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using MiSync.Core.Cloud;
using MiSync.Core.Sync;

namespace MiSync.Core.Mount;

/// <summary>A single account's Windows sync root. The Explorer navigation item points at this directory.</summary>
public sealed partial class MountedDrive : IDisposable, ISyncPass, IDeleteEvents
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly ICloudDrive cloud;
    private readonly IChangeFeed? feed;
    private readonly CloudConnection connection;
    private readonly string statePath;
    // Hydration callbacks read the item and path together, independently of the scan gate.
    private sealed record OnlineEntry(string Path, DriveItem Item);
    private readonly ConcurrentDictionary<string, OnlineEntry> online = new(StringComparer.Ordinal);
    private readonly Dictionary<string, DriveItem> baseline = new(Names);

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
        connection = new CloudConnection(Root, cloud, id => online.GetValueOrDefault(id)?.Item, activity,
            previousRoot, id => online.GetValueOrDefault(id)?.Path);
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
                online[item.Id] = new(path, item);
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
            ResolveCreations(cancellationToken);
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

    private void Remember(string path, DriveItem item, string? parent = null)
    {
        if (parent != null && !item.IsFolder && item.Sha1 is { Length: 40 } && cloud is IFileRecycler &&
            (!observed.TryGetValue(path, out var observation) ||
             observation.Parent != parent || observation.Item != item))
            observed[path] = new(parent, item);
        if (!online.TryGetValue(item.Id, out var entry) || entry.Item != item || entry.Path != path)
            online[item.Id] = new(path, item);
        if (baseline.GetValueOrDefault(path) == item) return;
        baseline[path] = item;
        changed = true;
    }

    private sealed class IndexPass(MountedDrive owner, IProgress<SyncProgress>? progress, CancellationToken ct,
        Dictionary<string, string>? retry)
    {
        private readonly List<SyncIssue> errors = [];
        private HashSet<string>? seen;
        // Keep suppressing the old placeholder for this pass even if the destination is visited first.
        private readonly HashSet<string>? moving = owner.moves.IsEmpty ? null : new(owner.moves.Values.Select(m => m.Source), Names);
        private int count, sent, conflicts, recycled;
        private long lastReport;

        public async Task<SyncResult> ExecuteAsync(IEnumerable<string>? paths)
        {
            PathSelection? filter = null;
            if (paths != null)
            {
                filter = new();
                foreach (var path in paths)
                {
                    try { filter.Add(path); }
                    catch (InvalidDataException ex) { errors.Add(new(path, ex.Message)); }
                }
                if (filter.Children.Count == 0) return new(0, 0, 0, 0, errors);
            }
            await VisitAsync("0", "", filter);
            return new(count, sent, 0, conflicts, errors) { Recycled = recycled };
        }

        private void Report(string path)
        {
            count++;
            if (progress == null || Environment.TickCount64 - lastReport <= 160) return;
            progress.Report(new(count, sent, 0, conflicts, path));
            lastReport = Environment.TickCount64;
        }

        private void CreateFiles(string full, string relative, string parentId, List<DriveItem> pending)
        {
            ct.ThrowIfCancellationRequested();
            // Explorer may request hydration before CfCreatePlaceholders returns.
            // Stage lookups first, then roll back just the reservations that failed.
            var paths = new string[pending.Count];
            Span<bool> reserved = stackalloc bool[pending.Count];
            int[]? results = null;
            int prepared = 0;
            try
            {
                for (; prepared < pending.Count; prepared++)
                {
                    var file = pending[prepared];
                    string path = paths[prepared] = Path.Combine(relative, file.Name);
                    reserved[prepared] = owner.online.TryAdd(file.Id, new(path, file));
                }
                results = Placeholders.CreateFiles(full, pending);
            }
            finally
            {
                for (int i = 0; i < prepared; i++)
                    if (reserved[i] && (results == null || results[i] < 0)) owner.online.TryRemove(pending[i].Id, out _);
            }
            for (int i = 0; i < pending.Count; i++)
            {
                var file = pending[i];
                string path = paths[i];
                if (results[i] >= 0) owner.Remember(path, file, parentId);
                else errors.Add(new(path, $"未创建占位文件，已保留现有内容（0x{results[i]:X8}）。"));
            }
            pending.Clear();
        }

        private static IEnumerable<string> LocalNames(string directory)
        {
#if NETFRAMEWORK
            foreach (var path in Directory.EnumerateFileSystemEntries(directory))
                yield return Path.GetFileName(path);
#else
            // Only materialize the leaf. Building an absolute path for every entry
            // here and a second one at inspection time doubles path allocations.
            return new System.IO.Enumeration.FileSystemEnumerable<string>(directory,
                static (ref System.IO.Enumeration.FileSystemEntry entry) => entry.FileName.ToString(),
                new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false });
#endif
        }

        private async Task VisitAsync(string parentId, string relative, PathSelection? selection)
        {
            ct.ThrowIfCancellationRequested();
            var full = Path.Combine(owner.Root, relative);
            if (relative.Length != 0) _ = Placeholders.Inspect(full); // Refuse foreign reparse points.
            var list = owner.feed?.CachedChildren(parentId) ?? await owner.cloud.ListAsync(parentId, ct);
            var children = list as FolderSnapshot ?? new FolderSnapshot(list);
            HashSet<string>? ambiguous = null;
            IEnumerable<string> names;
            List<DriveItem>? batch = null;
            if (selection == null)
            {
                HashSet<string>? locals = null;
                foreach (string localName in LocalNames(full))
                {
                    ct.ThrowIfCancellationRequested();
                    locals ??= new HashSet<string>(children.Count, Names);
                    if (!locals.Add(localName)) (ambiguous ??= new(Names)).Add(localName);
                }
                if (locals == null)
                {
                    // Only the first population of a blank directory skips the per-file
                    // open. A concurrent creation cannot be overwritten by our batch.
                    names = children.Names;
                    if (children.Count > 1) batch = new(Placeholders.BatchLimit);
                }
                else
                {
                    locals.UnionWith(children.Names);
                    names = locals;
                }
            }
            else names = selection.Children.Keys;

            // Materialize all immediate names before descending, so Explorer can display the root early.
            List<(string Id, string Relative, PathSelection? Selection)>? nested = null;
            foreach (var name in names)
            {
                ct.ThrowIfCancellationRequested();
                if (SyncPath.Ignore(name) || name.StartsWith("~$", StringComparison.Ordinal)) continue;
                string path = Path.Combine(relative, name);
                try
                {
                    SyncPath.ValidateName(name);
                    if (ambiguous?.Contains(name) == true) throw new IOException("存在多个同名项目，未自动合并。");
                    var item = children.Find(name);
                    if (item != null && (string.IsNullOrWhiteSpace(item.Id) || item.Id == "0"))
                        throw new InvalidDataException("云盘返回的项目标识无效。");
                    var previous = owner.baseline.GetValueOrDefault(path);
                    if (batch != null && previous == null && item is { IsFolder: false, Sha1.Length: 40 } &&
                        moving?.Contains(path) != true && !owner.pending.ContainsKey(path) && !owner.moves.ContainsKey(path))
                    {
                        Placeholders.ValidateLength(item);
                        Report(path);
                        batch.Add(item);
                        if (batch.Count == Placeholders.BatchLimit) CreateFiles(full, relative, parentId, batch);
                        continue;
                    }
                    string local = Path.Combine(full, name);
                    var info = Placeholders.InspectIfPresent(local, out bool folder, item?.Id ?? previous?.Id);
                    if (info == null && moving?.Contains(path) == true) continue;
                    if (info == null && owner.pending.TryGetValue(path, out var removal))
                    {
                        await RecycleAsync(parentId, path, full, local, previous, item, removal);
                        continue;
                    }
                    if (info != null && owner.pending.ContainsKey(path) && Attributes(local) != null)
                        owner.pending.TryRemove(path, out _);
                    if (info == null && item == null) continue;
                    Report(path);

                    if (info == null)
                    {
                        if (!item!.IsFolder && item.Sha1 is not { Length: 40 }) throw new IOException("缺少文件校验信息。");
                        bool reserved = owner.online.TryAdd(item.Id, new(path, item));
                        try { Placeholders.Create(full, item); }
                        catch
                        {
                            if (reserved) owner.online.TryRemove(item.Id, out _);
                            throw;
                        }
                    }
                    else
                    {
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
                            owner.ProtectOrphan(path, id);
                            if (info.IsPartial || retry?.GetValueOrDefault(path) != id)
                            {
                                errors.Add(new(path, info.IsPartial
                                    ? "本地内容不完整。请从原位置或云盘「最近删除」恢复，再刷新。"
                                    : "云端位置已变化。可尝试将本地文件重新上传到当前位置。")
                                    { RetryIdentity = info.IsPartial ? null : id });
                                continue;
                            }
                            item = await RetryUploadAsync(local, parentId, name, id);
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

                    owner.Remember(path, item!, parentId);
                    if (item!.IsFolder)
                    {
                        if (!(seen ??= new(StringComparer.Ordinal) { "0" }).Add(item.Id)) throw new IOException("云盘目录重复。");
                        var child = selection?.Children[name];
                        (nested ??= []).Add((item.Id, path, child?.All == true ? null : child));
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException or NotSupportedException)
                { errors.Add(new(path, ex.Message)); }
            }

            if (batch is { Count: > 0 }) CreateFiles(full, relative, parentId, batch);
            if (nested == null) return;
            foreach (var child in nested)
            {
                try { await VisitAsync(child.Id, child.Relative, child.Selection); }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
                { errors.Add(new(child.Relative, ex.Message)); }
            }
        }

        private async Task RecycleAsync(string parentId, string path, string full, string local,
            DriveItem? previous, DriveItem? item, Removal removal)
        {
            // A poll can race a replacement save. Wait for the watcher's settle interval.
            long remaining = 400 - (Environment.TickCount64 - removal.At);
            if (remaining > 0) await Task.Delay((int)remaining, ct);
            var expected = removal.File.Item;
            bool Missing() => Directory.Exists(full) && Attributes(local) == null && owner.CanRecycle(path, removal);
            try
            {
                if (!Missing()) return;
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
                owner.changed = true;
                ((ICollection<KeyValuePair<string, Removal>>)owner.pending).Remove(new(path, removal));
                count++;
            }
            catch (InvalidDataException)
            {
                ((ICollection<KeyValuePair<string, Removal>>)owner.pending).Remove(new(path, removal));
                throw;
            }
        }

        private async Task<DriveItem> RetryUploadAsync(string local, string parentId, string name, string id)
        {
            var fresh = await owner.cloud.ListAsync(parentId, ct);
            if (fresh.Any(x => Names.Equals(x.Name, name)))
                throw new IOException("云端已有同名项目，未覆盖。");
            var current = Placeholders.Inspect(local);
            if (current.Identity != id || current.IsPartial)
                throw new IOException("本地文件已变化，请重新核对。");
            return await PublishAsync(local, parentId, name, null, null);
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
