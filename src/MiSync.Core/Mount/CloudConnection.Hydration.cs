using System.Buffers;
using System.Security.Cryptography;
using MiSync.Core.Cloud;
using MiSync.Core.Sync;

namespace MiSync.Core.Mount;

public sealed partial class CloudConnection
{
    private static unsafe int Execute(Fetch fetch, long offset, long length, int status, ReadOnlySpan<byte> data)
    {
        var op = new Native.Operation
        {
            Size = (uint)sizeof(Native.Operation), Type = 0, // CF_OPERATION_TYPE_TRANSFER_DATA
            Connection = fetch.Connection, Transfer = fetch.Transfer, Request = fetch.Request
        };
        fixed (byte* buffer = data)
        {
            var parameters = new Native.TransferData
            {
                Size = (uint)sizeof(Native.TransferData), Buffer = buffer,
                Offset = offset, Length = length, Status = status
            };
            return Native.CfExecute(&op, &parameters);
        }
    }

    private static void Fail(Fetch request, int status)
    {
        try { Execute(request, request.Offset, request.Length, status, default); }
        catch { /* Disconnect may have invalidated the request. */ }
    }

    private void Notify(string message)
    {
        try { report(message); }
        catch { /* A closing window must not fail hydration. */ }
    }

    // The progress timer does not touch the stream. FileStream members are not thread-safe.
    private sealed class StagingFile(string path) : FileStream(path, FileMode.CreateNew,
        FileAccess.ReadWrite, FileShare.None, 128 * 1024,
        FileOptions.Asynchronous | FileOptions.SequentialScan | FileOptions.DeleteOnClose)
    {
        private long received;
        public long Received => Interlocked.Read(ref received);

#if NETFRAMEWORK
        public override async Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken ct)
        {
            await base.WriteAsync(buffer, offset, count, ct).ConfigureAwait(false);
            Interlocked.Add(ref received, count);
        }
#else
        public override async ValueTask WriteAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            await base.WriteAsync(data, ct).ConfigureAwait(false);
            Interlocked.Add(ref received, data.Length);
        }
#endif
    }

    private async Task HydrateAsync(Fetch request, CancellationTokenSource source)
    {
        var ct = source.Token;
        string name = "云端文件";
        try
        {
            ct.ThrowIfCancellationRequested();
            var item = resolve(request.Identity);
            if (item == null || item.IsFolder || item.Size != request.Size || item.Size <= 0 ||
                item.Sha1 is not { Length: 40 } || request.Offset < 0 || request.Offset >= item.Size ||
                request.Length <= 0 || request.Offset % 4096 != 0)
                throw new IOException("云端索引已变化，请刷新后再试。");
            name = item.Name;
            // Windows times out a fetch without a progress signal. Include time queued for a slot.
            StagingFile? activeFile = null;
            using var progress = new Timer(_ =>
            {
                if (!ct.IsCancellationRequested)
                    Native.CfReportProviderProgress(request.Connection, request.Transfer, item.Size,
                        Volatile.Read(ref activeFile)?.Received ?? 0);
            }, null, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(10));
            await parallelism.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Linked tokens are cancelled one at a time. A worker that releases
                // its slot during shutdown can otherwise start the next queued read
                // before that read receives its own cancellation callback.
                if (shutdown.IsCancellationRequested) throw new OperationCanceledException(ct);
                ct.ThrowIfCancellationRequested();
                Notify($"正在下载 {name}");
                var path = Path.Combine(Path.GetTempPath(), $"misync-{Guid.NewGuid():N}.tmp");
                using var staged = new StagingFile(path);
                Volatile.Write(ref activeFile, staged);
                if (!await TryPreviousCacheAsync(item, staged, ct).ConfigureAwait(false))
                {
                    await drive.DownloadAsync(item, staged, ct).ConfigureAwait(false);
                    if (!await VerifiedAsync(item, staged, ct).ConfigureAwait(false))
                        throw new IOException("下载校验失败。");
                }
                await TransferAsync(request, staged, ct).ConfigureAwait(false);
                Notify($"已下载 {name}");
            }
            finally { parallelism.Release(); }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || shutdown.IsCancellationRequested)
        {
            Fail(request, Cancelled);
        }
        catch (Exception ex)
        {
            Fail(request, Failed);
            if (!ct.IsCancellationRequested)
                Notify($"{name} 下载失败。{(ex is IOException ? ex.Message : "请检查网络与登录状态。")}");
        }
        finally
        {
            source.Dispose();
            pending.TryRemove(request, out _);
            if (shutdown.IsCancellationRequested && pending.IsEmpty) drained.TrySetResult(true);
            ReleaseWorkersIfIdle();
        }
    }

    private static async Task<bool> VerifiedAsync(DriveItem item, Stream file, CancellationToken ct)
    {
        if (file.Length != item.Size) return false;
        file.Position = 0;
        var digest = await SHA1.HashDataAsync(file, ct).ConfigureAwait(false);
        return Convert.ToHexString(digest).Equals(item.Sha1, StringComparison.OrdinalIgnoreCase);
    }

    // Never re-register, move or enumerate the previous root. A requested file
    // can be reused only when its account, ID, cloud version and content match.
    private async Task<bool> TryPreviousCacheAsync(DriveItem item, StagingFile staged, CancellationToken ct)
    {
        if (previousRoot == null || previousPath?.Invoke(item.Id) is not { } relative ||
            Path.IsPathRooted(relative) || !Directory.Exists(previousRoot)) return false;
        try
        {
            var owner = ReadOwner(previousRoot);
            if (owner == null || !owner.AsSpan().SequenceEqual(SHA256.HashData(StrictUtf8.GetBytes(drive.AccountId))))
                return false;
            var path = previousRoot;
            string[] parts = relative.Split(['\\', '/']);
            for (int i = 0; i < parts.Length; i++)
            {
                SyncPath.ValidateName(parts[i]);
                path = Path.Combine(path, parts[i]);
                var info = Placeholders.Inspect(path);
                if (!info.IsPlaceholder || !info.IsInSync || info.IsPartial) return false;
                if (i == parts.Length - 1 && info.Identity != item.Id) return false;
            }
            using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                128 * 1024, FileOptions.Asynchronous | FileOptions.SequentialScan);
            if (input.Length != item.Size) return false;
            await input.CopyToAsync(staged, ct).ConfigureAwait(false);
            if (await VerifiedAsync(item, staged, ct).ConfigureAwait(false)) return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            // Offline or edited cache entries are never uploaded, modified or removed.
        }
        staged.SetLength(0);
        staged.Position = 0;
        return false;
    }

    private static async Task TransferAsync(Fetch request, FileStream file, CancellationToken ct)
    {
        // Transfer only the required range. Recovery reads can request a missing suffix.
        var remaining = Math.Min(request.Size - request.Offset, request.Length);
        var offset = file.Position = request.Offset;
        const int chunk = 1024 * 1024;
        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(remaining, chunk));
        try
        {
            while (remaining > 0)
            {
                int length = (int)Math.Min(remaining, chunk);
                await file.ReadExactlyAsync(buffer.AsMemory(0, length), ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                Check(Execute(request, offset, length, 0, buffer.AsSpan(0, length)), "写入云盘占位文件");
                remaining -= length;
                offset += length;
            }
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }
}
