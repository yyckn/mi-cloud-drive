using System.Net;
using System.Text.Json;
using MiSync.Core.Cloud;

namespace MiSync.Tests;

internal static class ChangeFeedTests
{
    private const string Hash = "abcdef0123456789abcdef0123456789abcdef01";
    private static object Folder(string id) =>
        new { id, parentId = "0", type = "folder", name = id, privacyStatus = "NORMAL", status = "normal" };
    private static object FileRow(string id, string parent, string? sha1 = Hash) =>
        new { id, parentId = parent, name = id + ".txt", type = "file", size = 1, sha1, status = "normal", privacyStatus = "NORMAL" };

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static async Task ExpectAsync<T>(Func<Task> action) where T : Exception
    {
        try { await action(); }
        catch (T) { return; }
        throw new InvalidOperationException($"Expected {typeof(T).Name}.");
    }

    public static async Task RunAsync()
    {
        await RecycleAsync();
        await IncrementalAsync();
        await FallbackAsync();
        await InterruptedAsync();
        await SnapshotAsync();
    }

    private static async Task SnapshotAsync()
    {
        using var server = new Server();
        using var client = new HttpClient(server);
        using var drive = new XiaomiDrive(client, client, "test");
        server.Page("", "one", false, Folder("docs"), Folder("other"), FileRow("a", "docs"));
        server.Root(Folder("docs"), Folder("other"));
        await drive.RefreshIndexAsync(default);
        var first = (FolderSnapshot)drive.CachedChildren("docs")!;
        var root = drive.CachedChildren("0");
        Require(first.Find("A.TXT")?.Id == "a" && first.Find("b") == null, "Case-insensitive lookup failed");
        for (int i = 0; i < 10000; i++)
            Require(ReferenceEquals(first, drive.CachedChildren("docs")), "Unchanged folder rebuilt");
        drive.RememberItem("docs", first[0] with { Id = "duplicate", Name = "A.txt" });
        var duplicate = (FolderSnapshot)drive.CachedChildren("docs")!;
        await ExpectAsync<IOException>(() => Task.FromResult(duplicate.Find("a.txt")));
        Require(first.Count == 1 && duplicate.Count == 2 && ReferenceEquals(root, drive.CachedChildren("0")),
            "A write mutated an active snapshot or invalidated an unrelated folder");
        server.Page("one", "two", false, FileRow("a", "other"), new { id = "duplicate", status = "deleted" });
        await drive.RefreshIndexAsync(default);
        Require(drive.CachedChildren("docs")?.Count == 0 &&
            drive.CachedChildren("other")?.Single().Id == "a", "Move did not invalidate both folders");
        server.Page("two", "three", false, FileRow("a", "other", new string('z', 40)));
        await drive.RefreshIndexAsync(default);
        Require(drive.CachedChildren("other") == null, "Invalid metadata reused an older snapshot");
        server.Verify();
        Console.WriteLine("PASS 10000 snapshot reads, ambiguous names and invalidation");
    }

    private static async Task RecycleAsync()
    {
        using var server = new Server();
        using var client = new HttpClient(server);
        using var drive = new XiaomiDrive(client, client, "test");
        var cloud = (IFileRecycler)drive;
        var row = FileRow("a", "0");
        server.Page("", "start", false, row);
        server.Root(row);
        await drive.RefreshIndexAsync(default);
        var file = drive.CachedChildren("0")!.Single();
        server.Response("detail", FileRow("a", "other"));
        await ExpectAsync<InvalidDataException>(() => cloud.RecycleAsync("0", file, () => true, default));
        server.Response("detail", row);
        await ExpectAsync<InvalidDataException>(() => cloud.RecycleAsync("0", file, () => false, default));
        server.Response("detail", row);
        server.Response("trash", new { success = true });
        await cloud.RecycleAsync("0", file, () => true, default);
        Require(drive.CachedChildren("0")!.Count == 0, "Recycled file still cached");
        server.Verify();
    }

    private static async Task IncrementalAsync()
    {
        using var server = new Server();
        using var client = new HttpClient(server);
        using var drive = new XiaomiDrive(client, client, "test");
        Require(drive.CachedChildren("0") == null, "Uninitialized index reported an empty cloud.");
        server.Page("", "one+/=", true, FileRow("a", "docs"), Folder("docs"));
        server.Page("one+/=", "two", false, Folder("dest"), FileRow("b", "docs"), FileRow("c", "docs"));
        server.Root(Folder("docs"), Folder("dest"));
        await drive.RefreshIndexAsync(default);
        Require(drive.CachedChildren("docs")?.Count == 3 && drive.CachedChildren("dest")?.Count == 0 &&
            drive.CachedChildren("missing") == null, "Initial index did not distinguish empty and unknown directories.");

        server.Page("two", "three", false, FileRow("a", "dest"), new { id = "b", status = "deleted" },
            new { id = "c", status = "purged" }, FileRow("d", "docs", null));
        await drive.RefreshIndexAsync(default);
        Require(drive.CachedChildren("dest")?.Single().Id == "a" && drive.CachedChildren("docs") == null &&
            drive.CachedChildren("0")?.Count == 2, "Move or selective SHA-1 fallback failed.");
        drive.RememberItem("docs", new("d", "d.txt", false, 1, Hash, null));
        Require(drive.CachedChildren("docs")?.Single().Id == "d", "Local upload not reflected in cache.");

        server.Page("three", "four", false, new { id = "d", status = "normal", privacyStatus = "HIDDEN" });
        await drive.RefreshIndexAsync(default);
        server.Page("four", "four", false);
        await drive.RefreshIndexAsync(default);
        Require(drive.CachedChildren("docs")?.Count == 0 && drive.CachedChildren("dest")?.Count == 1,
            "Unchanged cursor or private record corrupted the cache.");
        drive.RememberItem("docs", new("sub", "sub", true, 0, null, null));
        Require(drive.CachedChildren("sub")?.Count == 0, "New child folder missing.");
        server.Page("four", "five", false, new { id = "docs", status = "deleted" });
        await drive.RefreshIndexAsync(default);
        Require(drive.CachedChildren("sub") == null, "Detached folder remained accessible from the cache.");
        server.Verify();
    }

    private static async Task FallbackAsync()
    {
        Action<Server>[] cases =
        [
            server => { server.Page("", "first", false); server.Root(Folder("real")); },
            server => server.Response("", new { syncToken = "missing-list", hasMore = false }),
            server => server.Page("", "bad", false, new { id = "invalid" }),
            server => { server.Page("", "loop", true, Folder("a")); server.Page("loop", "loop", true, Folder("a")); },
            server => server.Error("", HttpStatusCode.NotFound),
            server => server.Error("", HttpStatusCode.MethodNotAllowed)
        ];
        foreach (var configure in cases)
        {
            using var server = new Server();
            using var client = new HttpClient(server);
            using var drive = new XiaomiDrive(client, client, "test");
            configure(server);
            await drive.RefreshIndexAsync(default);
            Require(drive.CachedChildren("0") == null, "Unverified root must fall back to live listing.");
            server.Root(Folder("real"));
            Require((await drive.ListAsync("0", default)).Single().Id == "real", "Fallback did not read the live directory.");
            server.Verify();
        }
    }

    private static async Task InterruptedAsync()
    {
        using var server = new Server();
        using var client = new HttpClient(server);
        using var drive = new XiaomiDrive(client, client, "test");
        server.Page("", "start", false, Folder("a"));
        server.Root(Folder("a"));
        await drive.RefreshIndexAsync(default);
        server.Page("start", "partial", true, Folder("b"));
        server.Error("partial", HttpStatusCode.ServiceUnavailable);
        await ExpectAsync<HttpRequestException>(() => drive.RefreshIndexAsync(default));
        Require(drive.CachedChildren("0") == null, "Half-refreshed index was exposed.");
        server.Page("start", "end", false, Folder("c"));
        await drive.RefreshIndexAsync(default);
        Require(drive.CachedChildren("0")?.Select(x => x.Id).Order().SequenceEqual(["a", "c"]) == true,
            "Failed page advanced cursor or applied changes.");
        server.Error("end", HttpStatusCode.Unauthorized);
        await ExpectAsync<CloudLoginRequiredException>(() => drive.RefreshIndexAsync(default));
        await ExpectAsync<OperationCanceledException>(() => drive.RefreshIndexAsync(new CancellationToken(true)));
        server.Verify();
    }

    private sealed class Server : HttpMessageHandler
    {
        private readonly Queue<(string? Token, HttpStatusCode Status, object? Payload)> requests = new();
        public void Root(params object[] records) => requests.Enqueue((null, HttpStatusCode.OK, new { records, hasMore = false }));
        public void Page(string from, string syncToken, bool hasMore, params object[] list) =>
            Response(from, new { list, syncToken, hasMore });
        public void Response(string from, object data) => requests.Enqueue((from, HttpStatusCode.OK, data));
        public void Error(string from, HttpStatusCode status) => requests.Enqueue((from, status, null));
        public void Verify() => Require(requests.Count == 0, "Missing metadata request.");

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var (token, status, data) = requests.Dequeue();
            Uri uri = request.RequestUri!;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            if (token == "trash")
            {
                var body = System.Web.HttpUtility.ParseQueryString(request.Content!.ReadAsStringAsync(ct).GetAwaiter().GetResult());
                Require(request.Method == HttpMethod.Post && uri.AbsolutePath == "/drive/user/files/a/delete" &&
                    body["data"] == "{\"content\":{\"permanent\":false}}", "Expected non-permanent file removal");
            }
            else if (token == "detail")
                Require(request.Method == HttpMethod.Get && uri.AbsolutePath == "/drive/v2/user/files/a", "Missing live verification");
            else
            {
            Require(request.Method == HttpMethod.Get, "Reading an index should not issue writes.");
            if (token == null)
                Require(uri.AbsolutePath == "/drive/v2/user/folders/children" && query["parentId"] == "0" &&
                    query["pageNo"] == "1", "Wrong verification request.");
            else
                Require(uri.AbsolutePath == "/drive/v2/user/records/sync" && query["syncToken"] == token &&
                    query["limit"] == "200", "Incorrect change feed token or page size.");
            }
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(new { code = 0, data }))
            });
        }
    }
}
