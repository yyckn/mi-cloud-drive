using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using MiSync.Core.Cloud;

namespace MiSync.Tests;

// Measure file reading + upload metadata preparation, not network throughput.
// The server only accepts a byte-verified whole-file deduplication request.
internal static class UploadProbe
{
    private const int Block = 4 * 1024 * 1024;
    private sealed class Fixture(byte[] data) : HttpMessageHandler
    {
        public string Digest { get; } = Convert.ToHexStringLower(SHA1.HashData(data));
        private readonly (string Sha1, string Md5)[] expected =
            Enumerable.Range(0, (data.Length + Block - 1) / Block).Select(i =>
            {
                var part = data.AsSpan(i * Block, Math.Min(Block, data.Length - i * Block));
                return (Convert.ToHexStringLower(SHA1.HashData(part)), Convert.ToHexStringLower(MD5.HashData(part)));
            }).ToArray();
        private static HttpResponseMessage Ok(object data) => new(HttpStatusCode.OK)
            { Content = new ByteArrayContent(JsonSerializer.SerializeToUtf8Bytes(new { code = 0, data })) };

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            string path = request.RequestUri!.AbsolutePath;
            if (request.Method == HttpMethod.Get && path == "/drive/v2/user/files/123")
                return Ok(new { id = "123", name = "test.bin", type = "file", sha1 = Digest, size = data.Length });

            if (request.Method != HttpMethod.Post || path != "/drive/v2/user/files/create")
                throw new InvalidOperationException("Unexpected storage request");
            var form = System.Web.HttpUtility.ParseQueryString(await request.Content!.ReadAsStringAsync(ct));
            using var info = JsonDocument.Parse(form["data"]!);
            using var meta = JsonDocument.Parse(form["kss"]!);
            var blocks = meta.RootElement.GetProperty("block_infos");
            if (info.RootElement.GetProperty("sha1").GetString() != Digest || blocks.GetArrayLength() != expected.Length)
                throw new InvalidDataException("Whole-file metadata mismatch");
            for (int i = 0; i < expected.Length; i++)
                if (blocks[i].GetProperty("sha1").GetString() != expected[i].Sha1 ||
                    blocks[i].GetProperty("md5").GetString() != expected[i].Md5 ||
                    blocks[i].GetProperty("size").GetInt32() != Math.Min(Block, data.Length - i * Block))
                    throw new InvalidDataException("Block metadata mismatch");
            return Ok(new { exists = true, id = "123" });
        }
    }

    public static async Task RunAsync(bool measure = true)
    {
        var samples = new List<object>();
        string path = Path.GetTempFileName();
        try
        {
            int[] sizes = measure ? [256 * 1024, Block, Block + 5] : [1, Block];
            foreach (int size in sizes)
            {
                var data = new byte[size];
                new Random(42).NextBytes(data);
                await File.WriteAllBytesAsync(path, data);
                using var fixture = new Fixture(data);
                using var http = new HttpClient(fixture);
                using var cloud = new XiaomiDrive(http, http, "bench");
                var timer = new Stopwatch();
                for (int i = 0; i < (measure ? 12 : 1); i++)
                {
                    timer.Restart();
                    var result = await cloud.UploadAsync("0", "test.bin", path, null, default);
                    timer.Stop();
                    if (result.Size != size || result.Sha1 != fixture.Digest)
                        throw new InvalidOperationException("Incorrect return value");
                    if (i >= 2) samples.Add(new { size, ms = timer.Elapsed.TotalMilliseconds });
                }
            }
            if (measure) Console.WriteLine(JsonSerializer.Serialize(samples));
        }
        finally { File.Delete(path); }
    }
}
