using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;

namespace MiSync.Core.Cloud;

public sealed partial class XiaomiDrive
{
    // Storage URLs are short-lived and self-contained. Never send the account client's cookies.
    private static readonly HttpClient BlockClient = new(new SocketsHttpHandler
    {
        UseCookies = false,
        AllowAutoRedirect = false,
#if !NETFRAMEWORK
        ConnectTimeout = TimeSpan.FromSeconds(15),
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
#endif
    }) { Timeout = Timeout.InfiniteTimeSpan };

    private static readonly string[] StorageDomains =
    [
        "mi.com", "xiaomi.net", "xiaomi.com", "mi-img.com", "miui.com", "ksyun.com", "kssws.ks-cdn.com"
    ];

    private static bool IsStorageUri(Uri uri)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort ||
            uri.UserInfo.Length != 0 || uri.Fragment.Length != 0 || uri.HostNameType != UriHostNameType.Dns)
            return false;
        var host = uri.IdnHost;
        return StorageDomains.Any(domain => host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase));
    }

    private static List<Uri> StorageNodes(JsonElement entry, string field)
    {
        var urls = TransferProperty(entry, field, JsonValueKind.Array);
        var nodes = new List<Uri>();
        foreach (var url in urls.EnumerateArray())
        {
            if (url.ValueKind != JsonValueKind.String || !Uri.TryCreate(url.GetString(), UriKind.Absolute, out var uri))
                continue;
            // Some server versions return an old http URL. Upgrade before the first request, never downgrade.
            if (uri.Scheme == Uri.UriSchemeHttp && uri.IsDefaultPort)
                uri = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri;
            if (IsStorageUri(uri)) nodes.Add(uri);
        }
        if (nodes.Count == 0) throw new IOException("未找到可信的小米云盘传输节点。");
        return nodes;
    }

    private async Task<string> UploadBlockAsync(JsonElement kss, string fileMeta, string blockMeta,
        byte[] buffer, int size, CancellationToken ct)
    {
        var nodes = StorageNodes(kss, "node_urls");
        for (int i = 0; i < nodes.Count; i++)
        {
            var node = nodes[i];
            if (node.Query.Length != 0) throw new IOException("上传节点地址无效。");
            nodes[i] = new Uri(node.AbsoluteUri.TrimEnd('/') + "/upload_block_chunk?chunk_pos=0&file_meta="
                + Uri.EscapeDataString(fileMeta) + "&block_meta=" + Uri.EscapeDataString(blockMeta));
        }

        return await SendBlockAsync(nodes, buffer, size, async (content, token) =>
        {
            await content.LoadIntoBufferAsync(64 * 1024, token).ConfigureAwait(false);
            using var json = JsonDocument.Parse(await content.ReadAsByteArrayAsync(token).ConfigureAwait(false));
            return TransferField(json.RootElement, "commit_meta");
        }, ct).ConfigureAwait(false);
    }

    private async Task DownloadBlockAsync(
        JsonElement block, Memory<byte> data, byte[] key, CancellationToken ct)
    {
        var nodes = StorageNodes(block, "urls");
        var expected = TransferField(block, "sha1");
        await SendBlockAsync(nodes, null, 0, async (content, token) =>
        {
            if (content.Headers.ContentLength is long length && length != data.Length)
                throw new IOException("云端返回的分块大小不符。");
            using var stream = await content.ReadAsStreamAsync(token).ConfigureAwait(false);
            await stream.ReadExactlyAsync(data, token).ConfigureAwait(false);
            if (await stream.ReadAsync(new byte[1], token).ConfigureAwait(false) != 0)
                throw new IOException("云端返回的分块过长。");
            DecodeBlock(data.Span, key);
            VerifyHash(expected, SHA1.HashData(data.Span));
            return true;
        }, ct).ConfigureAwait(false);
    }

    private async Task<T> SendBlockAsync<T>(List<Uri> nodes, byte[]? upload, int size,
        Func<HttpContent, CancellationToken, Task<T>> consume, CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            if (attempt > 0) await Task.Delay(TimeSpan.FromSeconds(attempt), ct).ConfigureAwait(false);
            var uri = nodes[attempt % nodes.Count];
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromMinutes(2));
            try
            {
                for (int redirects = 0; ; redirects++)
                {
                    using var request = new HttpRequestMessage(upload is null ? HttpMethod.Get : HttpMethod.Post, uri);
                    if (upload is not null)
                    {
                        request.Content = new ByteArrayContent(upload, 0, size);
                        request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
                    }
                    using var response = await blockClient.SendAsync(request,
                        HttpCompletionOption.ResponseHeadersRead, timeout.Token).ConfigureAwait(false);
                    if (response.IsSuccessStatusCode)
                        return await consume(response.Content, timeout.Token).ConfigureAwait(false);
                    if (redirects < 3 && upload is null &&
                        response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                            HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or (HttpStatusCode)308
                        && response.Headers.Location is { } location &&
                        Uri.TryCreate(uri, location, out var target) && IsStorageUri(target))
                    {
                        uri = target;
                        continue;
                    }
                    if (attempt < 2 && ((int)response.StatusCode >= 500 || (int)response.StatusCode is 408 or 429))
                        break;
                    throw new IOException($"云盘分块传输失败（HTTP {(int)response.StatusCode}）。");
                }
            }
            catch (Exception ex) when (ex is HttpRequestException or HttpIOException or
                OperationCanceledException or EndOfStreamException)
            {
                ct.ThrowIfCancellationRequested();
                // Transport exceptions may include the full signed URL. Never forward them to the UI.
                if (attempt >= 2) throw new IOException("云盘分块传输中断或超时，请稍后重试。");
            }
            catch (JsonException) { throw new IOException("上传节点返回了无法识别的数据。"); }
            catch (FormatException) { throw new IOException("云盘传输节点地址无效。"); }
        }
    }

    // The v2 drive protocol restarts the legacy RC4 stream independently for each downloaded block.
    // This is payload compatibility only. HTTPS is mandatory for both directions.
    private static void DecodeBlock(Span<byte> data, ReadOnlySpan<byte> key)
    {
        if (key.Length is < 1 or > 256) throw new IOException("云盘返回的文件解码参数无效。");
        Span<byte> state = stackalloc byte[256];
        for (int i = 0; i < state.Length; i++) state[i] = (byte)i;
        int j = 0;
        for (int i = 0; i < state.Length; i++)
        {
            j = (j + state[i] + key[i % key.Length]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
        }
        j = 0;
        for (int n = 0; n < data.Length; n++)
        {
            int i = (n + 1) & 255;
            j = (j + state[i]) & 255;
            (state[i], state[j]) = (state[j], state[i]);
            data[n] ^= state[(state[i] + state[j]) & 255];
        }
        CryptographicOperations.ZeroMemory(state);
    }
}
