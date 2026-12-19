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
        await FirstSyncRenewalAsync();
        await PersistentRenewalAsync();
        await RenewalAsync();
        using var mock = new Server();
        using var drive = await mock.LoginAsync();
        Require(drive.AccountId == Account && mock.Pictures == 1 && mock.Probes == 1, "Login did not verify the drive.");

        var home = Directory.CreateTempSubdirectory("MiSync-Login-").FullName;
        try
        {
            drive.SaveLogin(home, home);
            Require(!drive.HasSavedRenewal, "Missing account authorization presented as persistent");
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
            foreach (var mode in new[] { Scenario.Forbidden, Scenario.Redirect, Scenario.JsonDenied, Scenario.Uncertain })
            {
                using var transient = new Server { Mode = mode };
                if (mode == Scenario.Uncertain)
                    await ExpectAsync<InvalidDataException>(() => XiaomiDrive.RestoreAsync(home, _ => new HttpClient(transient), default));
                else
                    await ExpectAsync<HttpRequestException>(() => XiaomiDrive.RestoreAsync(home, _ => new HttpClient(transient), default));
                Require(transient.Closed && File.Exists(file), $"Lost saved login after {mode}");
            }

            using var once = new Server { Mode = Scenario.Once };
            using var recovered = await XiaomiDrive.RestoreAsync(home, _ => new HttpClient(once), default);
            Require(recovered != null && once.Pictures == 0 && once.Probes == 1, "Single 401 forced a new login");
            once.Mode = Scenario.DeniedWrite;
            await ExpectAsync<HttpRequestException>(() => recovered!.CreateFolderAsync("0", "offline", default));
            Require(once.Writes == 1 && once.Probes == 2 && File.Exists(file), "Denied write replayed or login lost");

            // A successful response updates the session. Simulate two restarts without scanning again.
            var until = DateTime.UtcNow.AddDays(2);
            mock.UpdateSession(until);
            await drive.ListAsync("0", default);
            for (int i = 0; i < 2; i++)
            {
                using var fresh = new Server();
                using var restart = await XiaomiDrive.RestoreAsync(home, jar =>
                {
                    var cookie = jar.GetCookies(new Uri("https://i.mi.com/"))["serviceToken"];
                    Require(cookie?.Value == "updated-offline-fixture" && cookie.Expires.ToUniversalTime() == until,
                        "Lost session rotation or expiration across restarts");
                    return new HttpClient(fresh);
                }, default);
                Require(restart?.ConfirmedParent == home && fresh.Pictures == 0, "Lost folder after rotation");
                restart!.SaveLogin(home, home);
            }
            var waits = new List<double>();
            Task FastForward(TimeSpan wait, CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                waits.Add(wait.TotalSeconds);
                return Task.CompletedTask;
            }

            using var burst = new Server { Rejections = 3 };
            using var resumed = await XiaomiDrive.RestoreAsync(home, _ => new HttpClient(burst), default, FastForward);
            Require(resumed != null && burst.Pictures == 0 && waits.SequenceEqual(new double[] { 5, 20 }),
                "A short authorization outage lost the saved session");
            waits.Clear();
            burst.Rejections = 2;
            burst.UseApiCode = true;
            await ExpectAsync<HttpRequestException>(() => resumed!.ListAsync("docs", default));
            Require(waits.SequenceEqual(new double[] { 5 }) && File.Exists(file) &&
                (await resumed!.ListAsync("docs", default)).Count == 2, "Running session did not recover after two API errors");
            using var stop = new CancellationTokenSource();
            burst.Rejections = 4;
            resumed!.VerificationDelay = (_, token) => { stop.Cancel(); return Task.Delay(1, token); };
            await ExpectAsync<OperationCanceledException>(() => resumed.ListAsync("docs", stop.Token));
            Require(File.Exists(file), "Cancelling revalidation removed the login");
            waits.Clear();
            using var expired = new Server { Mode = Scenario.Expired };
            Require(await XiaomiDrive.RestoreAsync(home, _ => new HttpClient(expired), default, FastForward) == null &&
                !File.Exists(file) && waits.SequenceEqual(new double[] { 5, 20, 60 }), "Persistent denial not verified");
            string events = File.ReadAllText(Path.Combine(home, "login-events.log"));
            Require(events.Contains("HTTP 401") && events.Contains("API 3") && events.Contains("recovered") &&
                !events.Contains(Account) && !events.Contains("fixture") && !events.Contains("docs") && !events.Contains(home),
                "Incomplete or unsafe login diagnostics");
            Console.WriteLine("PASS delayed authorization recovery, cancellation, persistent denial and private diagnostics");
            File.WriteAllText(file, "invalid");
            Require(await XiaomiDrive.RestoreAsync(home, default) == null, "Invalid session accepted");
            drive.SaveLogin(home, null);
            drive.SignOut(home);
            mock.UpdateSession(until.AddDays(1));
            await drive.ListAsync("0", default);
            Require(!File.Exists(file), "Late response restored a signed-out session");
            Console.WriteLine("PASS encrypted login restore, offline retention, expiry, corruption and sign-out");
        }
        finally
        {
            XiaomiDrive.Forget(home);
            File.Delete(Path.Combine(home, "login-events.log"));
            Directory.Delete(home);
        }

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
        drive.VerificationDelay = (_, _) => Task.CompletedTask;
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

    private static readonly Uri LoginEndpoint = new("https://account.xiaomi.com/pass/serviceLogin");

    private static async Task FirstSyncRenewalAsync()
    {
        string home = Directory.CreateTempSubdirectory("MiSync-FirstSync-").FullName;
        try
        {
            foreach (var mode in new[] { Scenario.EarlyGrant, Scenario.LoginForm, Scenario.RejectedGrant,
                         Scenario.OtherError, Scenario.VerifyPhone })
            {
                using var server = new Server();
                server.AddLoginState();
                using var drive = await server.LoginAsync();
                drive.SaveLogin(home, home);
                Require(drive.LoginSummary.Contains("尚未验证"), "Persistent cookie reported as successful renewal");
                server.Mode = mode;
                drive.VerificationDelay = (_, _) => Task.CompletedTask;
                Require((await drive.ListAsync("docs", default)).Count == 2 && server.Renewals == 1,
                    "First check lost a still-valid grant");
                Require((await drive.ListAsync("docs", default)).Count == 2 && server.Renewals == 1,
                    "Unexpected repeated account requests");
                string log = File.ReadAllText(Path.Combine(home, "login-events.log"));
                string result = mode switch
                {
                    Scenario.EarlyGrant => "renew verified",
                    Scenario.LoginForm => "account API 70016 login-form",
                    Scenario.RejectedGrant => "account API 70016 not-approved",
                    Scenario.OtherError => "account API 12345 not-approved",
                    _ => "confirmation-required"
                };
                Require(log.Contains(result) && !log.Contains("fixture") &&
                    drive.LoginSummary.Contains("已自动续期") == (mode == Scenario.EarlyGrant),
                    "Incorrect renewal classification " + mode);
                if (mode is Scenario.VerifyPhone or Scenario.LoginForm or Scenario.RejectedGrant)
                {
                    server.Mode = Scenario.Expired;
                    await ExpectAsync<CloudLoginRequiredException>(() => drive.ListAsync("docs", default));
                    Require(server.Renewals == 1, "Retried after request for user confirmation");
                }
                drive.SignOut(home);
            }
            Console.WriteLine("PASS first-sync renewal, account errors, confirmation and continued access with valid grant");
        }
        finally
        {
            XiaomiDrive.Forget(home);
            File.Delete(Path.Combine(home, "login-events.log"));
            Directory.Delete(home);
        }
    }

    private static async Task PersistentRenewalAsync()
    {
        string home = Directory.CreateTempSubdirectory("MiSync-Persist-").FullName;
        string path = Path.Combine(home, "login.bin");
        try
        {
            using (var qr = new Server())
            {
                qr.AddLoginState();
                using var initial = await qr.LoginAsync();
                qr.UpdateSession(DateTime.UtcNow.AddMinutes(3));
                initial.SaveLogin(home, home);
            }
            Require(!File.ReadAllText(path).Contains("persistent-fixture"), "Unprotected account session");
            int grants = 0, connections = 0;
            bool offline = false;
            string expected = "persistent-fixture";
            HttpClient RestoreClient(CookieContainer jar)
            {
                connections++;
                var accountCookies = jar.GetCookies(LoginEndpoint);
                if (accountCookies.Count > 0)
                {
                    Require(accountCookies.Count == 2 && accountCookies["fixture"]?.Value == expected &&
                        accountCookies["userId"] is { Secure: true, HttpOnly: true, Value: Account } &&
                        jar.GetCookies(new Uri("http://account.xiaomi.com/pass/serviceLogin")).Count == 0 &&
                        jar.GetCookies(new Uri(Callback)).Count == 0 &&
                        jar.GetCookies(new Uri("https://account.xiaomi.com/other")).Count == 0,
                        "Renewal persistence was not scoped to the login endpoint");
                    return new HttpClient(new Server { jar = jar, Mode = offline ? Scenario.Offline : Scenario.Renew });
                }
                if (jar.GetCookies(new Uri(Callback))["userId"] != null)
                    return new HttpClient(new Server { jar = jar, Mode = Scenario.Expired });
                grants++;
                return new HttpClient(new Server { jar = jar, candidate = true });
            }
            Task Skip(TimeSpan _, CancellationToken token) => Task.CompletedTask;
            using (var first = await XiaomiDrive.RestoreAsync(home, RestoreClient, default, Skip))
            {
                Require(first?.ConfirmedParent == home && first.HasSavedRenewal && grants == 1 &&
                    File.ReadAllText(Path.Combine(home, "login-events.log")).Contains("renew before-expiry"),
                    "Did not renew before expiry after restart");
                Require((await first!.ListAsync("docs", default)).Count == 2 && grants == 1, "Repeated early renewal");
            }
            expected = "rotated-fixture";
            using (var second = await XiaomiDrive.RestoreAsync(home, RestoreClient, default, Skip))
                Require(second?.ConfirmedParent == home && grants == 2, "HTTP 401 after second restart lost rotated authorization");

            // Exercise an already-expired cloud session with a still-valid login.
            using (var qr = new Server())
            {
                qr.AddLoginState();
                using var initial = await qr.LoginAsync();
                qr.UpdateSession(DateTime.UtcNow.AddSeconds(1));
                initial.SaveLogin(home, home);
            }
            await Task.Delay(1150);
            expected = "persistent-fixture";
            offline = true;
            await ExpectAsync<HttpRequestException>(() => XiaomiDrive.RestoreAsync(home, RestoreClient, default, Skip));
            Require(File.Exists(path), "Transient failure removed saved renewal");
            offline = false;
            using (var after = await XiaomiDrive.RestoreAsync(home, RestoreClient, default, Skip))
            {
                Require(after?.ConfirmedParent == home && connections == 12 &&
                    File.ReadAllText(Path.Combine(home, "login-events.log")).Contains("restore cloud-expired"),
                    "Offline expiry could not be recovered");
                after!.SignOut(home);
                Require(!after.HasSavedRenewal, "Sign-out retained renewal");
            }
            Require(await XiaomiDrive.RestoreAsync(home, RestoreClient, default, Skip) == null &&
                !File.Exists(path), "Signed-out account restored");
            Require(!File.ReadAllText(Path.Combine(home, "login-events.log")).Contains("fixture"), "Sensitive diagnostic");
            Console.WriteLine("PASS persistent login, scoped cookies, proactive and post-expiry renewal, rotation, offline retry, sign-out");
        }
        finally
        {
            XiaomiDrive.Forget(home);
            File.Delete(Path.Combine(home, "login-events.log"));
            Directory.Delete(home);
        }
    }

    private static async Task RenewalAsync()
    {
        string home = Directory.CreateTempSubdirectory("MiSync-Renew-").FullName;
        try
        {
            using var original = new Server();
            using var drive = await original.LoginAsync();
            drive.SaveLogin(home, home);
            drive.VerificationDelay = (_, _) => Task.CompletedTask;
            original.Mode = Scenario.Renew;
            await ExpectAsync<HttpRequestException>(() => drive.ListAsync("docs", default));
            Require(original.Renewals == 1 && original.Pictures == 1 && original.Candidate?.Probes == 1 &&
                (await drive.ListAsync("docs", default)).Count == 2, "Verified session not adopted after HTTP 401");

            using var restore = new Server();
            using var restart = await XiaomiDrive.RestoreAsync(home, jar =>
            {
                Require(jar.GetCookies(new Uri(Callback))["serviceToken"]?.Value == "renewed-fixture",
                    "Replaced grant not persisted");
                return new HttpClient(restore);
            }, default);
            Require(restart?.ConfirmedParent == home && restore.Pictures == 0, "Lost folder after renewal");
            original.Candidate!.Mode = Scenario.Renew;
            await ExpectAsync<HttpRequestException>(() => drive.ListAsync("docs", default));
            Require(original.Renewals == 2 && original.Pictures == 1, "Second renewal failed");
            foreach (var reason in new[] { Scenario.WrongGrant, Scenario.WrongCallback, Scenario.Challenge,
                         Scenario.UnknownLocation, Scenario.EncryptedGrant, Scenario.BadRoot })
            {
                using var denied = new Server();
                using var client = await denied.LoginAsync();
                client.VerificationDelay = (_, _) => Task.CompletedTask;
                denied.Mode = reason;
                await ExpectAsync<CloudLoginRequiredException>(() => client.ListAsync("docs", default));
                Require(denied.Renewals == 1 && denied.Candidate?.Closed == true && denied.Pictures == 1,
                    $"Renewal did not stop on {reason}");
                if (reason is Scenario.Challenge or Scenario.UnknownLocation or Scenario.WrongGrant)
                    Require(denied.Candidate!.Callbacks == 0, "Unapproved callback followed");
                Require(denied.Candidate!.Pages.Count == 0, "Used unverified session");
            }
            string events = File.ReadAllText(Path.Combine(home, "login-events.log"));
            Require(events.Contains("renew verified") && !events.Contains("fixture") && !events.Contains(Account) &&
                !events.Contains(Callback), "Incomplete or unsafe renewal diagnostics");
            Console.WriteLine("PASS repeated session renewal, restart, account isolation, consent, encryption and root checks");
        }
        finally
        {
            XiaomiDrive.Forget(home);
            File.Delete(Path.Combine(home, "login-events.log"));
            Directory.Delete(home);
        }
    }

    private enum Scenario
    {
        EarlyGrant, LoginForm, RejectedGrant, OtherError, VerifyPhone,
        Offline, Renew, WrongGrant, WrongCallback, Challenge, UnknownLocation, EncryptedGrant, BadRoot,
        Normal, DeniedWrite, Forbidden, Redirect, JsonDenied, Once, Uncertain, Duplicate, WrongParent, EmptyPage, Expired, Unconfirmed, DifferentAccount, Encrypted, NotApproved, BadPicture
    }

    // All requests terminate here. Only synthetic test data is persisted in a temporary folder.
    private sealed class Server : HttpMessageHandler
    {
        internal CookieContainer jar = new();
        public int Renewals, Callbacks;
        public Server? Candidate;
        internal bool candidate;
        public Scenario Mode = Scenario.Normal;
        public int Pictures, Probes, Details, Writes, Rejections;
        public bool UseApiCode;
        public readonly List<int> Pages = [];
        public bool Closed;

        public void AddLoginState()
        {
            var expiry = DateTime.UtcNow.AddDays(2);
            jar.Add(LoginEndpoint, new Cookie("fixture", "persistent-fixture", "/") { Secure = true, Expires = expiry, HttpOnly = true });
            jar.Add(LoginEndpoint, new Cookie("transient", "session-only", "/") { Secure = true });
            jar.Add(LoginEndpoint, new Cookie("discard", "discard", "/") { Secure = true, Expires = expiry, Discard = true });
            jar.Add(LoginEndpoint, new Cookie("insecure", "insecure", "/") { Expires = expiry });
            jar.Add(LoginEndpoint, new Cookie("userId", Account, "/") { Expires = expiry });
        }

        public void UpdateSession(DateTime until) =>
            jar.Add(new Uri(Callback), new Cookie("serviceToken", "updated-offline-fixture", "/") { Expires = until });

        public Task<XiaomiDrive> LoginAsync(CancellationTokenSource? cancel = null) =>
            XiaomiDrive.CompleteLoginAsync(new HttpClient(this), jar, bytes =>
            {
                Require(bytes.AsSpan().SequenceEqual(Image), "Wrong QR bytes.");
                Pictures++;
                cancel?.Cancel();
            }, cancel?.Token ?? default, fresh =>
            {
                Renewals++;
                Candidate = new Server
                {
                    candidate = true, jar = fresh,
                    Mode = Mode switch
                    {
                        Scenario.WrongCallback => Scenario.DifferentAccount,
                        Scenario.EncryptedGrant => Scenario.Encrypted,
                        Scenario.BadRoot => Scenario.BadRoot,
                        _ => Scenario.Normal
                    }
                };
                return new HttpClient(Candidate);
            });

        protected override void Dispose(bool disposing)
        {
            Closed = true;
            base.Dispose(disposing);
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Mode == Scenario.DeniedWrite && request.Method == HttpMethod.Post)
            {
                Writes++;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            }
            Require(request.Method == HttpMethod.Get, "Unexpected mutation.");
            Uri uri = request.RequestUri!;
            if (uri.AbsolutePath == LoginEndpoint.AbsolutePath)
            {
                if (Mode == Scenario.EarlyGrant) return Task.FromResult(Json(new { code = 0, userId = Account, location = Callback }));
                if (Mode == Scenario.LoginForm) return Task.FromResult(Json(new { code = 70016, callback = Callback }));
                if (Mode == Scenario.RejectedGrant) return Task.FromResult(Json(new { code = 70016 }));
                if (Mode == Scenario.OtherError) return Task.FromResult(Json(new { code = 12345, description = "fixture" }));
                if (Mode == Scenario.VerifyPhone) return Task.FromResult(Json(new { code = 0, notificationUrl = "https://account.xiaomi.com/fixture" }));
            }
            if (Mode == Scenario.Offline) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
            if (uri.AbsolutePath == LoginEndpoint.AbsolutePath && Mode == Scenario.Renew &&
                jar.GetCookies(LoginEndpoint)["fixture"] != null)
                jar.Add(LoginEndpoint, new Cookie("fixture", "rotated-fixture", LoginEndpoint.AbsolutePath)
                    { Secure = true, HttpOnly = true, Expires = DateTime.UtcNow.AddDays(3) });
            if ((!candidate || Mode == Scenario.Renew) && Mode is Scenario.Renew or Scenario.WrongGrant or
                Scenario.WrongCallback or Scenario.Challenge or Scenario.UnknownLocation or Scenario.EncryptedGrant or Scenario.BadRoot)
            {
                if (uri.AbsolutePath == "/pass/serviceLogin")
                    return Task.FromResult(Json(new
                    {
                        code = 0, userId = Mode == Scenario.WrongGrant ? "different" : Account,
                        location = Mode == Scenario.UnknownLocation ? "https://example.org/sts" : Callback,
                        notificationUrl = Mode == Scenario.Challenge ? "https://account.xiaomi.com/verify" : null
                    }));
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }
            if (Rejections > 0)
            {
                Rejections--;
                return Task.FromResult(UseApiCode ? Json(new { code = 3 }) : new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }
            if (Mode == Scenario.Expired) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            if (Mode == Scenario.Once)
            {
                Mode = Scenario.Normal;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Unauthorized));
            }
            if (Mode == Scenario.Redirect) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Found));
            if (Mode == Scenario.Forbidden) return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden));
            if (Mode == Scenario.JsonDenied) return Task.FromResult(Json(new { code = 403 }));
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
                ("i.mi.com", "/mic/keybag/v1/getEncInfo") when Mode == Scenario.Uncertain => Data(new { }),
                ("i.mi.com", "/mic/keybag/v1/getEncInfo") => Data(new { e2eeStatus = Mode == Scenario.Encrypted ? "open" : "close" }),
                ("i.mi.com", "/drive/v2/user/folders/children") => Children(query["parentId"], query["pageNo"], query["limit"]),
                ("i.mi.com", "/drive/v2/user/files/doc") => Detail(),
                _ => throw new InvalidOperationException($"Unexpected offline request to {uri.AbsolutePath}.")
            };
            return Task.FromResult(response);
        }

        private HttpResponseMessage Confirm(Uri uri)
        {
            Callbacks++;
            if (Mode != Scenario.Unconfirmed)
            {
                jar.Add(uri, new Cookie("userId", Mode == Scenario.DifferentAccount ? "different-test" : Account, "/"));
                jar.Add(uri, new Cookie("serviceToken", candidate ? "renewed-fixture" : "invalid-offline-fixture", "/"));
            }
            return new(HttpStatusCode.NoContent);
        }

        private HttpResponseMessage Children(string? parent, string? page, string? limit)
        {
            if (parent == "0" && page == "1")
            {
                if (Mode == Scenario.BadRoot) return Data(new { });
                Probes++;
                return Data(new { records = Array.Empty<object>() });
            }
            Require(parent == "docs" && limit == "100" && page is "1" or "2", "Unexpected folder query.");
            Pages.Add(int.Parse(page!));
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
