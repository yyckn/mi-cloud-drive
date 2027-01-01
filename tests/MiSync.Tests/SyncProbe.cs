using System.Diagnostics;
using System.Net;
using System.Text.Json;
using MiSync.Core.Cloud;
using MiSync.Core.Mount;

namespace MiSync.Tests;

/// <summary>Real Cloud Files + production change feed, but all HTTP handled in this process.</summary>
internal static class SyncProbe
{
    private const string Hash = "abcdef0123456789abcdef0123456789abcdef01";

    private sealed class Fixture : HttpMessageHandler
    {
        private readonly Queue<byte[]> pages = new();
        private readonly byte[] root, poll;

        internal Fixture(int count)
        {
            byte[] Response(object data) => JsonSerializer.SerializeToUtf8Bytes(new { code = 0, data });
            var rows = Enumerable.Range(0, count).Select(i => new
            {
                id = $"id{i:D8}", name = $"资料-{i:D8}.txt", parentId = "0", type = "file",
                size = 100, sha1 = Hash, status = "normal", privacyStatus = "NORMAL", modifyTime = 1600000000000L
            }).ToArray();
            root = Response(new { records = rows.Take(100), hasMore = count > 100 });
            for (int i = 0; i < count; i += 200)
            {
                bool hasMore = i + 200 < count;
                pages.Enqueue(Response(new { list = rows.Skip(i).Take(200), syncToken = hasMore ? $"p{i}" : "end", hasMore }));
            }
            poll = Response(new { list = Array.Empty<object>(), syncToken = "end", hasMore = false });
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            if (request.Method != HttpMethod.Get) throw new InvalidOperationException("Unexpected write");
            byte[] data = request.RequestUri!.AbsolutePath switch
            {
                "/drive/v2/user/records/sync" => pages.Count == 0 ? poll : pages.Dequeue(),
                "/drive/v2/user/folders/children" => root,
                _ => throw new InvalidOperationException("Unexpected metadata request")
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(data) });
        }
    }

    private static long Allocated()
    {
#if NETFRAMEWORK
        return AppDomain.CurrentDomain.MonitoringTotalAllocatedMemorySize;
#else
        return GC.GetTotalAllocatedBytes(true);
#endif
    }

    public static async Task RunAsync(int count)
    {
        if (count is < 100 or > 50000) throw new ArgumentOutOfRangeException(nameof(count));
#if NETFRAMEWORK
        AppDomain.MonitoringIsEnabled = true;
#endif
        using var process = Process.GetCurrentProcess();
        using var http = new HttpClient(new Fixture(count));
        using var cloud = new XiaomiDrive(http, http, "bench");
        var home = Path.Combine(SyncLocation.DefaultParent, $"MiSync-bench-{Guid.NewGuid():N}");
        if (Directory.Exists(home)) throw new IOException("Test path occupied");
        Directory.CreateDirectory(home);
        var mounted = new MountedDrive(home, cloud, _ => { });
        string root = mounted.Root;
        bool connected = false;
        try
        {
            var watch = Stopwatch.StartNew();
            mounted.Connect();
            connected = true;
            double connect = watch.Elapsed.TotalMilliseconds;
            long start = Allocated();
            watch.Restart();
            var result = await mounted.SyncAsync();
            var first = watch.Elapsed.TotalMilliseconds;
            var firstBytes = Allocated() - start;
            if (result.Scanned != count || result.Issues.Count > 0 ||
                Directory.EnumerateFiles(root).Count() != count || cloud.CachedChildren("0")?.Count != count)
                throw new InvalidOperationException("First load mismatch: " + result.Issues.FirstOrDefault());
            var managed = GC.GetTotalMemory(true);
            process.Refresh();
            long priv = process.PrivateMemorySize64, ws = process.WorkingSet64;
            var samples = new List<object>();
            foreach (int size in new[] { count, 1, 64 })
            {
                string[]? paths = size == count ? null :
                    Enumerable.Range(0, size).Select(i => $"资料-{i:D8}.txt").ToArray();
                int iterations = paths == null ? 6 : size == 1 ? 101 : 16;
                for (int i = 0; i < iterations; i++)
                {
                    start = Allocated();
                    watch.Restart();
                    result = await mounted.SyncAsync(paths);
                    double ms = watch.Elapsed.TotalMilliseconds;
                    long bytes = Allocated() - start;
                    if (result.Scanned != size || result.Issues.Count > 0) throw new InvalidOperationException("Recheck mismatch");
                    if (i > 0) samples.Add(new { size, ms, bytes });
                }
            }
            mounted.Dispose();
            mounted = new MountedDrive(home, cloud, _ => { });
            watch.Restart();
            mounted.Connect();
            double reopen = watch.Elapsed.TotalMilliseconds;
            if (!Placeholders.Inspect(Path.Combine(root, "资料-00000000.txt")).IsPartial)
                throw new InvalidOperationException("Unrequested hydration");
            Console.WriteLine(JsonSerializer.Serialize(new { count, connect, first, firstBytes, managed, priv, ws, reopen, samples }));
        }
        finally
        {
            mounted.Dispose();
            if (connected) CloudConnection.Unregister(root);
            if (connected && new DirectoryInfo(home).Name.StartsWith("MiSync-bench-", StringComparison.Ordinal))
                Directory.Delete(home, true);
        }
    }
}
