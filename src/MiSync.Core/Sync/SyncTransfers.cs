using System.Security.Cryptography;
using MiSync.Core.Cloud;

namespace MiSync.Core.Sync;

public sealed partial class SyncEngine
{
    private sealed partial class Pass
    {
        private async Task WalkAsync(Folder folder, Filter? filter)
        {
            ct.ThrowIfCancellationRequested();
            if (folder.Local) CheckDirectory(folder.Path);
            if (folder.Relative.Length > 0)
            {
                // A previously paired directory that disappeared on one side is
                // materialized again only when a descendant actually needs it.
                if ((folder.Local && folder.Remote != null) || !previous.ContainsKey(folder.Relative))
                    await EnsurePairAsync(folder);
            }

            var remote = new Dictionary<string, DriveItem>(Names);
            var ambiguous = new HashSet<string>(Names);
            if (folder.Remote != null)
            {
                var children = await Drive.ListAsync(folder.Remote.Id, ct);
                foreach (var item in children)
                {
                    ct.ThrowIfCancellationRequested();
                    try { ValidateName(item.Name); }
                    catch (InvalidDataException ex)
                    {
                        issues.Add(new(folder.Relative, $"已跳过云端名称「{item.Name}」。{ex.Message}"));
                        continue;
                    }
                    if (!remote.TryAdd(item.Name, item)) ambiguous.Add(item.Name);
                }
            }

            var names = new HashSet<string>(Names);
            if (filter == null)
            {
                if (folder.Local)
                    foreach (string path in Directory.EnumerateFileSystemEntries(folder.Path))
                    {
                        ct.ThrowIfCancellationRequested();
                        var name = Path.GetFileName(path);
                        if (!names.Add(name)) ambiguous.Add(name);
                    }
                names.UnionWith(remote.Keys);
            }
            else names.UnionWith(filter.Children.Keys);

            foreach (var name in names)
            {
                ct.ThrowIfCancellationRequested();
                if (Ignore(name)) continue;
                var relative = Path.Combine(folder.Relative, name);
                current = relative;
                Report();

                try
                {
                    ValidateName(name);
                    if (ambiguous.Contains(name)) throw new IOException("存在多个同名项，无法安全合并。");
                    var path = Path.Combine(folder.Path, name);
                    var local = folder.Local ? Attributes(path) : null;
                    remote.TryGetValue(name, out var item);
                    if (local == null && item == null) continue;
                    unseen?.Remove(relative);
                    if ((local & FileAttributes.ReparsePoint) == FileAttributes.ReparsePoint)
                        throw new IOException("已跳过链接或挂载点。");
                    if (item != null && (string.IsNullOrWhiteSpace(item.Id) || item.Id == "0"))
                        throw new InvalidDataException("云盘返回的项目标识异常。");

                    bool directory = local.HasValue ? local.Value.HasFlag(FileAttributes.Directory) : item!.IsFolder;
                    previous.TryGetValue(relative, out var baseline);
                    if ((item != null && item.IsFolder != directory) || (baseline != null && directory != (baseline.Hash == null)))
                        throw new IOException("文件与文件夹同名，已保留两端内容。");

                    var next = filter?.Children[name];
                    if (directory)
                    {
                        if (item != null) CheckFolder(item, name);
                        await WalkAsync(new Folder(folder, relative, path, local != null, item),
                            next?.All == true ? null : next);
                    }
                    else if (next == null || next.All)
                    {
                        scanned++;
                        await ReconcileAsync(folder, relative, path, local != null, item, baseline, remote);
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException
                    or NotSupportedException or ArgumentException)
                {
                    issues.Add(new(relative, ex.Message));
                }
            }
        }

        private static FileAttributes? Attributes(string path)
        {
            try { return File.GetAttributes(path); }
            catch (FileNotFoundException) { return null; }
            catch (DirectoryNotFoundException) { return null; }
        }

        private static string RemoteHash(DriveItem item)
        {
            if (item.Size < 0 || item.Size > 4L * 1024 * 1024 * 1024)
                throw new IOException("云端文件大小无效或超过 4 GB。");
            if (item.Sha1 is not { Length: 40 } hash || !hash.All(Uri.IsHexDigit))
                throw new InvalidDataException("云盘未提供有效的 SHA-1 校验值，已保留原文件。");
            return hash.ToUpperInvariant();
        }

        private static Baseline Snapshot(string path, string hash)
        {
            var info = new FileInfo(path);
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("文件已移动或变成链接，稍后重试。");
            if (info.Length > 4L * 1024 * 1024 * 1024)
                throw new IOException("单文件超过 4 GB，已跳过。");
            return new(hash, info.Length, info.LastWriteTimeUtc.Ticks, info.CreationTimeUtc.Ticks);
        }

        private static FileStream OpenStable(string path, bool allowRename = false)
        {
            CheckDirectory(Path.GetDirectoryName(path)!);
            if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
                throw new IOException("已跳过链接。");
            return new FileStream(path, FileMode.Open, FileAccess.Read, allowRename ? FileShare.Read | FileShare.Delete : FileShare.Read,
                128 * 1024, FileOptions.SequentialScan | FileOptions.Asynchronous);
        }

        private async Task<string> HashAsync(Stream stream)
        {
            stream.Position = 0;
            return Convert.ToHexString(await SHA1.HashDataAsync(stream, ct));
        }

        private async Task ReconcileAsync(Folder folder, string relative, string path, bool local, DriveItem? remote,
            Baseline? baseline, Dictionary<string, DriveItem> siblings)
        {
            var remoteHash = remote == null ? null : RemoteHash(remote);
            if (remote != null && remoteHash == baseline?.Hash && remote.Size != baseline!.Size)
                throw new InvalidDataException("云端文件大小与已知校验值不一致。");
            if (!local)
            {
                if (remoteHash == baseline?.Hash) return; // A local deletion is not an upload request.
                await EnsurePairAsync(folder);
                await DownloadAsync(relative, path, remote!, null);
                return;
            }

            var before = Snapshot(path, baseline?.Hash ?? "");
            if (!incremental && before == baseline && (remote == null || remoteHash == baseline!.Hash))
                return;

            string hash;
            await using (var input = OpenStable(path)) hash = await HashAsync(input);
            if (Snapshot(path, before.Hash!) != before) throw new IOException("文件正在修改，稍后重试。");
            var actual = before with { Hash = hash };
            if (hash == remoteHash)
            {
                if (remote!.Size != actual.Size) throw new InvalidDataException("校验值相同但两端文件大小不同。");
                Remember(relative, actual);
                return;
            }
            if (remote == null && hash == baseline?.Hash) return; // Preserve a cloud deletion.
            await EnsurePairAsync(folder);
            if (remote == null || remoteHash == baseline?.Hash)
            {
                await UploadAsync(folder, relative, path, actual, remote);
                return;
            }
            if (hash != baseline?.Hash)
            {
                // With no trusted common ancestor the first sync is also a conflict.
                // Preserve and upload the local version before replacing the original.
                await PreserveConflictAsync(folder, path, actual, siblings);
                conflicts++;
            }
            await DownloadAsync(relative, path, remote, actual);
        }

        private async Task UploadAsync(Folder folder, string relative, string path, Baseline expected, DriveItem? existing)
        {
            await using var lease = OpenStable(path);
            if (Snapshot(path, expected.Hash!) != expected)
                throw new IOException("文件正在修改，已推迟上传。");
            string name = existing?.Name ?? Path.GetFileName(path);
            var uploaded = await Drive.UploadAsync(folder.Remote!.Id, name, path, existing, ct);
            if (uploaded.IsFolder || !Names.Equals(name, uploaded.Name) || string.IsNullOrWhiteSpace(uploaded.Id) ||
                uploaded.Size != expected.Size || RemoteHash(uploaded) != expected.Hash)
                throw new InvalidDataException("上传结果与本地文件不符，未记为同步成功。");
            Remember(relative, expected);
            toCloud++;
        }

        private async Task PreserveConflictAsync(Folder folder, string path, Baseline actual, Dictionary<string, DriveItem> siblings)
        {
            var stem = Path.GetFileNameWithoutExtension(path);
            var ext = Path.GetExtension(path);
            if (ext.Length > 32) ext = "";
            if (stem.Length > 160) stem = stem[..(char.IsHighSurrogate(stem[159]) ? 159 : 160)].TrimEnd();
            for (int i = 1; i <= 100; ++i)
            {
                ct.ThrowIfCancellationRequested();
                var suffix = i == 1 ? "" : $"-{i}";
                string name = $"{stem} (本地冲突-{actual.Hash![..10]}{suffix}){ext}";
                if (siblings.TryGetValue(name, out var item) && (item.IsFolder || RemoteHash(item) != actual.Hash))
                    continue;
                string copy = Path.Combine(folder.Path, name);
                string relative = Path.Combine(folder.Relative, name);
                var attributes = Attributes(copy);
                if (attributes != null)
                {
                    if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0) continue;
                    await using var original = OpenStable(copy);
                    if (await HashAsync(original) != actual.Hash) continue;
                }
                else
                {
                    await using var input = OpenStable(path);
                    await StageAsync(copy, actual.Size, actual.Hash, null, null, output => input.CopyToAsync(output, ct));
                }
                var snapshot = Snapshot(copy, actual.Hash);
                if (item == null) await UploadAsync(folder, relative, copy, snapshot, null);
                else Remember(relative, snapshot);
                return;
            }
            throw new IOException("没有可用的冲突副本名称，已保留原文件。");
        }

        private async Task DownloadAsync(string relative, string path, DriveItem item, Baseline? expected)
        {
            var hash = RemoteHash(item);
            await StageAsync(path, item.Size, hash, item.Modified, expected, stream => Drive.DownloadAsync(item, stream, ct));
            Remember(relative, Snapshot(path, hash));
            toLocal++;
        }

        private async Task StageAsync(string path, long size, string hash, DateTimeOffset? modified,
            Baseline? expected, Func<Stream, Task> write)
        {
            var parent = Path.GetDirectoryName(path)!;
            CheckDirectory(parent);
            var temp = Path.Combine(parent, $".misync-{Guid.NewGuid():N}.tmp");
            bool created = false;
            try
            {
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None,
                    128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan))
                {
                    created = true;
                    // Hash the bytes as they arrive. Large downloads and local conflict
                    // copies never need a second pass over the temporary file.
                    using var digest = SHA1.Create();
                    await using var checkedOutput = new CryptoStream(output, digest, CryptoStreamMode.Write, leaveOpen: true);
                    await write(checkedOutput);
                    await checkedOutput.FlushFinalBlockAsync(ct);
                    if (output.Length != size || Convert.ToHexString(digest.Hash!) != hash)
                        throw new InvalidDataException("文件大小或 SHA-1 校验失败，已保留原文件。");
                    output.Flush(true);
                }
                if (modified is { Year: >= 1980 and <= 9998 } date) File.SetLastWriteTimeUtc(temp, date.UtcDateTime);
                ct.ThrowIfCancellationRequested();
                CheckDirectory(parent);
                if (expected == null)
                {
                    File.Move(temp, path); // Create-only, including if another writer just appeared.
                }
                else
                {
                    await using var lease = OpenStable(path, allowRename: true);
                    if (await HashAsync(lease) != expected.Hash || Snapshot(path, expected.Hash!) != expected)
                        throw new IOException("下载期间本地内容已变更，已保留本地版本。");
                    ct.ThrowIfCancellationRequested();
                    File.Replace(temp, path, null);
                }
                created = false;
            }
            finally
            {
                if (created) File.Delete(temp);
            }
        }
    }
}
