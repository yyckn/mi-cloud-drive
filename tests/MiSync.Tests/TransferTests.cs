using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MiSync.Core.Cloud;

namespace MiSync.Tests;

internal static class TransferTests
{
    private const int BlockSize = 4 * 1024 * 1024;
    private const string Files = "/drive/v2/user/files/";
    private static readonly byte[] Data = RandomNumberGenerator.GetBytes(BlockSize + 5);
    private static readonly DriveItem Remote = new("123", "文件.txt", false, Data.Length, Hash(Data), null, "1");
    private static readonly DriveItem Old = Remote with { Sha1 = Hash("old"u8), Revision = "0" };
    private static readonly DriveItem Download = Remote with { Size = 18, Sha1 = Hash("PlaintextPlaintext"u8) };

    private static string Hash(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(SHA1.HashData(bytes));
    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static async Task ExpectFailure(Func<Task> action)
    {
        try { await action(); }
        catch (IOException ex)
        {
            Require(!ex.Message.Contains("private-query"), "Storage URL leaked in error message.");
            return;
        }
        throw new InvalidOperationException("Expected the transfer to fail.");
    }

    public static async Task RunAsync()
    {
        await UploadProbe.RunAsync(measure: false);
        var server = new FakeServer();
        using var api = new HttpClient(new Handler(server.ApiAsync));
        using var storage = new HttpClient(new Handler(server.StorageAsync));
        using var drive = new XiaomiDrive(api, storage, "test");
        string path = Path.GetTempFileName();
        try
        {
            Task<DriveItem> Upload(DriveItem? old) => drive.UploadAsync("0", Remote.Name, path, old, default);
            await ExpectFailure(() => Upload(null)); // empty file
            await File.WriteAllBytesAsync(path, Data);
            Require(await Upload(Old) == Remote && server.Uploads == 1, "Upload should skip the first block.");
            await ExpectFailure(() => Upload(Old)); // server changed before create
            server.Deduplicate = true;
            Require(await Upload(null) == Remote && server.Uploads == 1, "Whole-file deduplication failed.");
            server.Deduplicate = false;
            server.Current = Old;
            server.EditDuringUpload = true;
            await ExpectFailure(() => Upload(Old)); // revision alone changed between create and commit
            Require(server.Commits == 1 && server.Uploads == 2, "Concurrent edit was overwritten.");
        }
        finally { File.Delete(path); }

        using var dst = new MemoryStream();
        Task Fetch() => drive.DownloadAsync(Download, dst, default);
        await Fetch();
        Require(dst.ToArray().AsSpan().SequenceEqual("PlaintextPlaintext"u8), "Wrong decoded block order or content.");
        dst.SetLength(0);
        server.Corrupt = true;
        await ExpectFailure(Fetch);
        Require(dst.Length == 0, "An unverified block was written to disk.");
        server.Corrupt = false;
        server.Redirect = true;
        await ExpectFailure(Fetch);
        server.Redirect = false;
        int count = server.Requests;
        foreach (var bad in new[] { "mi.com.example.org", "examplemi.com", "user@mi.com", "mi.com:8080" })
        {
            server.Host = bad;
            await ExpectFailure(Fetch);
        }
        server.Host = "files.mi.com";
        server.Encrypted = true;
        await ExpectFailure(Fetch);
        Require(count == server.Requests, "Encrypted or untrusted downloads must not contact storage.");
        try
        {
            await drive.DownloadAsync(Download, dst, new CancellationToken(true));
            throw new InvalidOperationException("Cancellation was ignored.");
        }
        catch (OperationCanceledException) { }
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            send(request, ct);
    }

    private sealed class FakeServer
    {
        public DriveItem Current = Old;
        public bool Deduplicate, EditDuringUpload, Corrupt, Redirect, Encrypted;
        public string Host = "files.mi.com";
        public int Requests, Uploads, Commits;

        private static HttpResponseMessage Json(object obj) =>
            new(HttpStatusCode.OK) { Content = new StringContent(JsonSerializer.Serialize(obj)) };
        private static HttpResponseMessage Ok(object data) => Json(new { code = 0, data });

        public async Task<HttpResponseMessage> ApiAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            if (uri.AbsolutePath == "/mic/keybag/v1/getEncInfo") return Ok(new { e2eeStatus = "close" });
            if (uri.AbsolutePath == Files + "123")
                return Ok(new { id = Current.Id, name = Current.Name, type = "file", sha1 = Current.Sha1,
                    size = Current.Size, revision = Current.Revision });
            if (uri.AbsolutePath == Files + "download")
            {
                Require(WebUtility.UrlDecode(uri.Query).Contains("ids=[\"123\"]"), "Wrong file ID.");
                // Known RC4 test vector. Two blocks exercise the per-block stream reset.
                var blocks = Enumerable.Range(0, 2).Select(i => new { size = 9, sha1 = Hash("Plaintext"u8),
                    urls = new[] { $"https://{Host}/{i}?private-query" } });
                return Ok(new { downLoads = new[] { new { kss = new { secure_key = "4b6579", blocks },
                    encryptInfo = Encrypted ? new { enabled = true } : null } } });
            }
            Require(request.Method == HttpMethod.Post, "Upload metadata must use POST.");
            string form = await request.Content!.ReadAsStringAsync(ct);
            var body = form.Split('&').Select(p => p.Split('=', 2)).ToDictionary(
                p => WebUtility.UrlDecode(p[0]), p => WebUtility.UrlDecode(p[1]));
            if (uri.AbsolutePath == Files + "create")
            {
                using var info = JsonDocument.Parse(body["data"]);
                var file = info.RootElement;
                Require(file.GetProperty("sha1").GetString() == Remote.Sha1 &&
                    file.GetProperty("fileName").GetString() == Remote.Name &&
                    file.GetProperty("size").GetInt64() == Data.Length, "Wrong upload metadata.");
                Require(Deduplicate ? !file.TryGetProperty("recordId", out _) :
                    file.GetProperty("recordId").GetString() == Old.Id, "Wrong recordId.");
                using var kss = JsonDocument.Parse(body["kss"]);
                var b = kss.RootElement.GetProperty("block_infos");
                Require(b.GetArrayLength() == 2 && b[0].GetProperty("size").GetInt32() == BlockSize &&
                    b[1].GetProperty("size").GetInt32() == 5 &&
                    b[1].GetProperty("sha1").GetString() == Hash(Data.AsSpan(BlockSize)) &&
                    b[1].GetProperty("md5").GetString() == Convert.ToHexStringLower(MD5.HashData(Data.AsSpan(BlockSize))),
                    "Bad block boundaries or checksums.");
                if (Deduplicate) return Ok(new { exists = true, id = Remote.Id });
                return Ok(new { uploadId = "456", kss = new { node_urls = new[] { "https://files.mi.com" },
                    file_meta = "test", block_metas = new object[] { new { is_existed = 1, commit_meta = "previous" },
                        new { is_existed = 0, block_meta = "abc" } } } });
            }
            Require(uri.AbsolutePath == Files + "commit" && body["uploadId"] == "456" && body["file_meta"] == "test"
                && body["commit_metas"] == "[{\"commit_meta\":\"previous\"},{\"commit_meta\":\"new\"}]",
                "Wrong commit fields or order.");
            Current = Remote;
            Commits++;
            return Ok(new { id = Remote.Id });
        }

        public async Task<HttpResponseMessage> StorageAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            Require(request.RequestUri!.Host == "files.mi.com" && request.RequestUri.Scheme == "https" &&
                !request.Headers.Contains("Cookie"), "Untrusted storage request.");
            if (request.Method == HttpMethod.Post)
            {
                Uploads++;
                Require(request.RequestUri.PathAndQuery == "/upload_block_chunk?chunk_pos=0&file_meta=test&block_meta=abc",
                    "Bad upload URL.");
                Require((await request.Content!.ReadAsByteArrayAsync(ct)).SequenceEqual(Data.Skip(BlockSize)),
                    "Wrong upload block.");
                if (EditDuringUpload) Current = Old with { Revision = "2" };
                return Json(new { commit_meta = "new" });
            }
            if (Redirect) return new(HttpStatusCode.Found) { Headers = { Location = new Uri("https://example.org/") } };
            var bytes = Convert.FromHexString("BBF316E8D940AF0AD3");
            if (Corrupt) bytes[0] ^= 1;
            return new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };
        }
    }
}
