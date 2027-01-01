using System.Buffers;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;

namespace MiSync.Core.Cloud;

public sealed partial class XiaomiDrive
{
    private const int BlockSize = 4 * 1024 * 1024;
    private const long UploadLimit = 4L * 1024 * 1024 * 1024;
    private const string FilesPath = "/drive/v2/user/files/";

    // The service requires these exact wire names and both hashes for block deduplication.
    private sealed record BlockInfo(string sha1, string md5, int size);

    public async Task<DriveItem> UploadAsync(
        string parentId, string name, string filePath, DriveItem? existing, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        // Keep the handle open across both passes, excluding writers and renames on Windows.
        using var source = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read,
            1, FileOptions.Asynchronous | FileOptions.SequentialScan);
        long size = source.Length;
        if (size == 0) throw new IOException("小米云盘不支持同步空文件。");
        if (size > UploadLimit) throw new IOException("文件超过小米云盘的 4 GB 同步上限。");

        var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(size, BlockSize));
        try
        {
            // For a single block its digest is already the digest of the whole file.
            // Still compute and verify all service-required block and revision fields.
            using var hash = size > BlockSize ? IncrementalHash.CreateHash(HashAlgorithmName.SHA1) : null;
            var blocks = new List<BlockInfo>((int)((size + BlockSize - 1) / BlockSize));
            while (source.Position < size)
            {
                var data = buffer.AsMemory(0, (int)Math.Min(BlockSize, size - source.Position));
                await source.ReadExactlyAsync(data, ct).ConfigureAwait(false);
                hash?.AppendData(buffer, 0, data.Length);
                blocks.Add(new(Hex(SHA1.HashData(data.Span)), Hex(MD5.HashData(data.Span)), data.Length));
            }
            string sha1 = hash == null ? blocks[0].sha1 : Hex(hash.GetHashAndReset());
            var info = new Dictionary<string, object>
            {
                ["fileName"] = name,
                ["size"] = size,
                ["sha1"] = sha1,
                ["mimeType"] = FileMimeType(name),
                ["channel"] = "PC",
                ["parentId"] = parentId,
                ["localCreateTime"] = new DateTimeOffset(File.GetCreationTimeUtc(filePath)).ToUnixTimeMilliseconds(),
                ["localModifyTime"] = new DateTimeOffset(File.GetLastWriteTimeUtc(filePath)).ToUnixTimeMilliseconds()
            };
            if (existing is not null)
            {
                await EnsureCurrentAsync(existing, ct).ConfigureAwait(false);
                info["recordId"] = existing.Id;
            }

            var created = await PostAsync(FilesPath + "create", new()
            {
                ["data"] = JsonSerializer.Serialize(info),
                ["kss"] = JsonSerializer.Serialize(new { block_infos = blocks }),
                ["isClientUploadThumbnail"] = "false"
            }, ct).ConfigureAwait(false);
            CheckTransferEncryption(created);
            if (!IsSet(created, "exists"))
            {
                var kss = TransferProperty(created, "kss", JsonValueKind.Object);
                var metas = TransferProperty(kss, "block_metas", JsonValueKind.Array);
                if (metas.GetArrayLength() != blocks.Count) throw new IOException("上传分块数量不符。");
                var fileMeta = TransferField(kss, "file_meta");
                var uploadId = TransferField(created, "uploadId");
                var commits = new List<object>(blocks.Count);
                for (int i = 0; i < blocks.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    var meta = metas[i];
                    string commit;
                    if (IsSet(meta, "is_existed"))
                    {
                        commit = TransferField(meta, "commit_meta");
                    }
                    else
                    {
                        var block = blocks[i];
                        source.Position = (long)i * BlockSize;
                        await source.ReadExactlyAsync(buffer.AsMemory(0, block.size), ct).ConfigureAwait(false);
                        VerifyHash(block.sha1, SHA1.HashData(buffer.AsSpan(0, block.size)));
                        commit = await UploadBlockAsync(kss, fileMeta, TransferField(meta, "block_meta"),
                            buffer, block.size, ct).ConfigureAwait(false);
                    }
                    commits.Add(new { commit_meta = commit });
                }
                // A large upload can span many minutes. Recheck the revision just before committing.
                if (existing is not null) await EnsureCurrentAsync(existing, ct).ConfigureAwait(false);
                created = await PostAsync(FilesPath + "commit", new()
                {
                    ["uploadId"] = uploadId,
                    ["file_meta"] = fileMeta,
                    ["commit_metas"] = JsonSerializer.Serialize(commits),
                    ["parentId"] = parentId,
                    ["isClientUploadThumbnail"] = "false"
                }, ct).ConfigureAwait(false);
            }
            var result = await DetailAsync(TransferField(created, "id"), ct).ConfigureAwait(false);
            if (result.IsFolder || result.Size != size || !SameHash(sha1, result.Sha1))
                throw new IOException("云端返回的文件与上传内容不符，请重新同步。");
            return result;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
    }

    private async Task EnsureCurrentAsync(DriveItem expected, CancellationToken ct)
    {
        var current = await DetailAsync(expected.Id, ct).ConfigureAwait(false);
        if (expected.IsFolder || current.IsFolder || current.Id != expected.Id || current.Name != expected.Name
            || current.Size != expected.Size || !SameHash(current.Sha1, expected.Sha1)
            || (expected.Revision is not null && current.Revision != expected.Revision))
            throw new IOException("云端文件已变化，已停止覆盖，请重新同步。");
    }

    public async Task DownloadAsync(DriveItem item, Stream destination, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (item.IsFolder || item.Size < 0 || string.IsNullOrEmpty(item.Sha1))
            throw new IOException("下载文件缺少有效的大小或校验信息。");
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        if (item.Size > 0)
        {
            var response = await GetAsync(FilesPath + "download",
                new() { ["ids"] = JsonSerializer.Serialize(new[] { item.Id }) }, ct).ConfigureAwait(false);
            var downloads = TransferProperty(response, "downLoads", JsonValueKind.Array);
            if (downloads.GetArrayLength() != 1) throw new IOException("未取得云端文件下载信息。");
            CheckTransferEncryption(downloads[0]);
            var kss = TransferProperty(downloads[0], "kss", JsonValueKind.Object);
            var blocks = TransferProperty(kss, "blocks", JsonValueKind.Array);
            byte[] key;
            try { key = Convert.FromHexString(TransferField(kss, "secure_key")); }
            catch (FormatException) { throw new IOException("云盘返回的文件解码参数无效。"); }
            var buffer = ArrayPool<byte>.Shared.Rent((int)Math.Min(item.Size, BlockSize));
            try
            {
                long remaining = item.Size;
                foreach (var block in blocks.EnumerateArray())
                {
                    ct.ThrowIfCancellationRequested();
                    if (!int.TryParse(TransferField(block, "size"), NumberStyles.None, CultureInfo.InvariantCulture,
                            out int size) || size is <= 0 or > BlockSize || size > remaining)
                        throw new IOException("下载分块大小无效。");
                    var data = buffer.AsMemory(0, size);
                    await DownloadBlockAsync(block, data, key, ct).ConfigureAwait(false);
                    hash.AppendData(buffer, 0, data.Length);
                    await destination.WriteAsync(data, ct).ConfigureAwait(false);
                    remaining -= size;
                }
                if (remaining != 0) throw new IOException("下载文件不完整。");
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
        }
        VerifyHash(item.Sha1!, hash.GetHashAndReset());
    }

    private static string Hex(byte[] bytes) => Convert.ToHexStringLower(bytes);

    private static void CheckTransferEncryption(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Object && data.TryGetProperty("encryptInfo", out var info)
            && info.ValueKind is not (JsonValueKind.Null or JsonValueKind.False))
            throw new IOException("该文件启用了端到端加密，请使用小米官方客户端同步。");
    }

    private static bool SameHash(string? x, string? y) =>
        !string.IsNullOrEmpty(x) && string.Equals(x, y, StringComparison.OrdinalIgnoreCase);

    private static void VerifyHash(string expected, byte[] digest)
    {
        if (!SameHash(expected, Hex(digest))) throw new IOException("传输内容校验失败。");
    }

    private static JsonElement TransferProperty(JsonElement data, string key, JsonValueKind kind) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) && value.ValueKind == kind
            ? value : throw new IOException($"云端传输参数 {key} 无效。");

    private static string TransferField(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && Field(data, key) is { Length: > 0 } value
            ? value : throw new IOException($"云端传输参数 {key} 缺失。");

    private static bool IsSet(JsonElement data, string key) =>
        data.ValueKind == JsonValueKind.Object && data.TryGetProperty(key, out var value) &&
        (value.ValueKind == JsonValueKind.True || value.ToString() is "1" or "true");

    private static string FileMimeType(string name) => Path.GetExtension(name).ToLowerInvariant() switch
    {
        ".jpeg" or ".jpg" => "image/jpeg",
        ".png" => "image/png",
        ".heic" => "image/heic",
        ".heif" => "image/heif",
        ".gif" => "image/gif",
        ".webp" => "image/webp",
        ".mp3" => "audio/mpeg",
        ".mp4" => "video/mp4",
        ".mov" => "video/quicktime",
        ".txt" => "text/plain",
        ".pdf" => "application/pdf",
        ".zip" => "application/zip",
        _ => "application/octet-stream"
    };
}
