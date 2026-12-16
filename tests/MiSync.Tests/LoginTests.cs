using System.Net;
using System.Text.Json;
using MiSync.Core.Cloud;

namespace MiSync.Tests;

internal static class LoginTests
{
    private const string Account = "offline-test-only";
    private const string Hash = "0123456789abcdef0123456789abcdef01234567";
    private const string Callback = "https://i.mi.com/sts/offline-test";
    private static readonly byte[] Image = [137, 80, 78, 71, 13, 10, 26, 10, 0, 0];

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
        using var mock = new Server();
        using var drive = await mock.LoginAsync();
        Require(drive.AccountId == Account && mock.Pictures == 1 && mock.Probes == 1, "Login did not verify the drive.");

        var home = Directory.CreateTempSubdirectory("MiSync-Login-").FullName;
        try
        {
            drive.SaveLogin(home, home);
            var file = Path.Combine(home, "login.bin");
            Require(!File.ReadAllText(file).Contains("invalid-offline-fixture"), "Plaintext session");
            using var server = new Server();
            using var restored = await XiaomiDrive.RestoreAsync(home, jar =>
            {
                Require(jar.GetCookies(new Uri("https://i.mi.com/"))["serviceToken"]?.Value == "invalid-offline-fixture",
                    "Session token not restored");
                return new HttpClient(server);
            }, default);
            Require(restored?.AccountId == Account && restored.ConfirmedParent == home &&
                server.Probes == 1 && server.Pictures == 0, "Restore failed");
            await ExpectAsync<HttpRequestException>(() => XiaomiDrive.RestoreAsync(home, _ => throw new HttpRequestException(), default));
            Require(File.Exists(file), "Transient failure cleared session");
            using var expired = new Server { Mode = Scenario.Expired };
            Require(await XiaomiDrive.RestoreAsync(home, _ => new HttpClient(expired), default) == null &&
                !File.Exists(file), "Expired login was not invalidated");
            File.WriteAllText(file, "invalid");
            Require(await XiaomiDrive.RestoreAsync(home, default) == null, "Invalid session accepted");
            drive.SaveLogin(home, null);
            XiaomiDrive.Forget(home);
            Require(!File.Exists(file), "Sign-out failed");
            Console.WriteLine("PASS encrypted login restore, offline retention, expiry, corruption and sign-out");
        }
        finally { XiaomiDrive.Forget(home); Directory.Delete(home); }

        var items = await drive.ListAsync("docs", default);
        Require(items.Count == 2 && items[0] is { IsFolder: true, Name: "子目录" } &&
            items[1] == new DriveItem("doc", "笔记.txt", false, 12, Hash, DateTimeOffset.FromUnixTimeMilliseconds(12345), "2"),
            "Paged listing, filtering, or metadata lookup failed.");
        Require(mock.Pages.SequenceEqual([1, 2]) && mock.Details == 1, "Unexpected pagination or metadata requests.");

        foreach (var scenario in new[] { Scenario.Duplicate, Scenario.WrongParent, Scenario.EmptyPage })
        {
            mock.Mode = scenario;
            await ExpectAsync<InvalidDataException>(() => drive.ListAsync("docs", default));
        }
        mock.Mode = Scenario.Expired;
        await ExpectAsync<CloudLoginRequiredException>(() => drive.ListAsync("docs", default));

        foreach (var scenario in new[] { Scenario.Unconfirmed, Scenario.DifferentAccount, Scenario.Encrypted, Scenario.NotApproved })
        {
            using var rejected = new Server { Mode = scenario };
            await ExpectAsync<CloudLoginRequiredException>(() => rejected.LoginAsync());
            Require(rejected.Probes == 0 && rejected.Closed, "Failed login queried the drive or leaked its HTTP client.");
        }
        using var badPicture = new Server { Mode = Scenario.BadPicture };
        await ExpectAsync<InvalidDataException>(() => badPicture.LoginAsync());
        Require(badPicture.Pictures == 0 && badPicture.Closed, "Invalid image displayed.");

        using var cancelled = new Server();
        using var cts = new CancellationTokenSource();
        await ExpectAsync<OperationCanceledException>(() => cancelled.LoginAsync(cts));
        Require(cancelled.Pictures == 1 && cancelled.Probes == 0 && cancelled.Closed, "Cancellation did not stop login.");
    }

    private enum Scenario
    {
        Normal, Duplicate, WrongParent, EmptyPage, Expired, Unconfirmed, DifferentAccount, Encrypted, NotApproved, BadPicture
    }

    // All HTTP requests terminate here. The jar is newly allocated per case and never persisted.
    private sealed class Server : HttpMessageHandler
    {
        private readonly CookieContainer jar = new();
        public Scenario Mode;
        public int Pictures, Probes, Details;
        public readonly List<int> Pages = [];
        public bool Closed;

        public Task<XiaomiDrive> LoginAsync(CancellationTokenSource? cancel = null) =>
            XiaomiDrive.CompleteLoginAsync(new HttpClient(this), jar, bytes =>
            {
                Require(bytes.AsSpan().SequenceEqual(Image), "Wrong QR bytes.");
                Pictures++;
                cancel?.Cancel();
            }, cancel?.Token ?? default);

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Require(request.Method == HttpMethod.Get, "Unexpected mutation.");
            Uri uri = request.RequestUri!;
            var query = System.Web.HttpUtility.ParseQueryString(uri.Query);
            HttpResponseMessage response = (uri.Host, uri.AbsolutePath) switch
            {
                ("i.mi.com", "/api/user/login") when query["followUp"] == "https://i.mi.com/" =>
                    Data(new { loginUrl = "https://account.xiaomi.com/pass/serviceLogin?sid=i.mi.com&callback=from-cloud" }),
                ("account.xiaomi.com", "/pass/serviceLogin") when query["callback"] == "from-cloud" && query["_json"] == "true" =>
                    Json(new { callback = Callback }),
                ("account.xiaomi.com", "/longPolling/loginUrl") when query["callback"] == Callback =>
                    Json(new { code = 0, qr = "https://account.xiaomi.com/image", lp = "https://account.xiaomi.com/poll" }),
                ("account.xiaomi.com", "/image") => new(HttpStatusCode.OK)
                    { Content = new ByteArrayContent(Mode == Scenario.BadPicture ? [1, 2] : Image) },
                ("account.xiaomi.com", "/poll") when Pictures == 1 =>
                    Json(new { code = Mode == Scenario.NotApproved ? 1 : 0, userId = Account, location = Callback }),
                ("i.mi.com", "/sts/offline-test") => Confirm(uri),
                ("i.mi.com", "/mic/keybag/v1/getEncInfo") when Mode == Scenario.Expired => new(HttpStatusCode.Unauthorized),
                ("i.mi.com", "/mic/keybag/v1/getEncInfo") => Data(new { e2eeStatus = Mode == Scenario.Encrypted ? "open" : "close" }),
                ("i.mi.com", "/drive/v2/user/folders/children") => Children(query["parentId"], query["pageNo"], query["limit"]),
                ("i.mi.com", "/drive/v2/user/files/doc") => Detail(),
                _ => throw new InvalidOperationException($"Unexpected offline request to {uri.AbsolutePath}.")
            };
            return Task.FromResult(response);
        }

        private HttpResponseMessage Confirm(Uri uri)
        {
            if (Mode != Scenario.Unconfirmed)
            {
                jar.Add(uri, new Cookie("userId", Mode == Scenario.DifferentAccount ? "different-test" : Account, "/"));
                jar.Add(uri, new Cookie("serviceToken", "invalid-offline-fixture", "/"));
            }
            return new(HttpStatusCode.NoContent);
        }

        private HttpResponseMessage Children(string? parent, string? page, string? limit)
        {
            if ((parent, page, limit) == ("0", "1", "1"))
            {
                Probes++;
                return Data(new { records = Array.Empty<object>() });
            }
            Require(parent == "docs" && limit == "100" && page is "1" or "2", "Unexpected folder query.");
            Pages.Add(int.Parse(page!));
            if (Mode == Scenario.Expired) return new(HttpStatusCode.Unauthorized);
            if (Mode == Scenario.EmptyPage) return Data(new { hasMore = true, records = Array.Empty<object>() });
            var folder = new { id = "sub", type = "folder", name = "子目录", parentId = Mode == Scenario.WrongParent ? "other" : parent };
            if (page == "1") return Data(new
            {
                hasMore = true,
                records = new object[] { folder, new { status = "DELETED" }, new { status = "purged" }, new { privacyStatus = "hidden" } }
            });
            if (Mode == Scenario.Duplicate) return Data(new { hasMore = false, list = new[] { folder } });
            return Data(new { allCount = 2, list = new[] { new { id = "doc", type = "file", name = "笔记.txt", size = "12" } } });
        }

        private HttpResponseMessage Detail()
        {
            Details++;
            return Data(new { id = "doc", type = "file", name = "笔记.txt", size = 12, sha1 = Hash, revision = 2, localModifyTime = 12345 });
        }

        private static HttpResponseMessage Data(object data) => Json(new { code = 0, data });
        private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
            { Content = new StringContent("&&&START&&&" + JsonSerializer.Serialize(payload)) };
    }
}
