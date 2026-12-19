using System.Net;
using System.Text.Json;

namespace MiSync.Core.Cloud;

public sealed partial class XiaomiDrive
{
    // The account client is separate from the cloud connection after restore or renewal.
    private HttpClient? accountClient;
    private Func<CookieContainer, HttpClient>? renewalFactory;

    private long nextRenewalCheck;
    private long scheduledUtc;
    private volatile bool needsConfirmation;
    private volatile string? renewalResult;

    public string LoginSummary => renewalResult ?? (HasSavedRenewal
        ? "登录已保存 · 尚未验证自动续期"
        : "云盘登录已保存 · 授权失效后可能需要扫码");

    private void ScheduleCheck(DateTime when) => Interlocked.Exchange(ref scheduledUtc, when.Ticks);
    private DateTime ScheduledCheck => new(Interlocked.Read(ref scheduledUtc), DateTimeKind.Utc);

    private void Refused(string reason, bool confirmation = false)
    {
        RecordLoginEvent("renew " + reason);
        needsConfirmation = confirmation;
        renewalResult = confirmation ? "小米要求重新验证 · 当前授权失效后需扫码" : "未获得新授权 · 当前登录仍可使用";
        ScheduleCheck(DateTime.MaxValue);
    }

    // A cookie's expiry does not bound server-side validity. Test the live grant
    // once on first sync and schedule subsequent checks only after acceptance.
    private async Task RenewIfDueAsync(CancellationToken ct)
    {
        if (accountClient == null || needsConfirmation || Environment.TickCount64 < Interlocked.Read(ref nextRenewalCheck)) return;
        var token = cookies?.GetCookies(Origin)["serviceToken"];
        if (token == null) return;
        bool beforeExpiry = token.Expires != DateTime.MinValue &&
            token.Expires.ToUniversalTime() <= DateTime.UtcNow.AddMinutes(5);
        if (!beforeExpiry && (ConfirmedParent == null || ScheduledCheck > DateTime.UtcNow)) return;

        await verification.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Environment.TickCount64 < Interlocked.Read(ref nextRenewalCheck)) return;
            RecordLoginEvent(beforeExpiry ? "renew before-expiry" : "renew scheduled");
            try { await TryRenewAsync(EncryptionPath, ct).ConfigureAwait(false); }
            catch (HttpRequestException) when (!ct.IsCancellationRequested)
            {
                // A temporary failure must not interrupt a still-valid cloud session.
            }
        }
        finally { verification.Release(); }
    }

    // Called under verification or while restoring a private instance.
    // Keep the candidate isolated until its account,
    // encryption settings and root listing have all been checked.
    private async Task<JsonElement?> TryRenewAsync(string probe, CancellationToken ct)
    {
        Interlocked.Exchange(ref nextRenewalCheck, Environment.TickCount64 + 300_000);
        VerificationStatus?.Invoke("正在向小米申请更新云盘授权…");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(35));
        var token = timeout.Token;
        var jar = new CookieContainer();
        var next = new Connection(renewalFactory!(jar), jar);
        bool adopted = false;
        string stage = "entry";
        try
        {
            var endpoint = await LoginEndpointAsync(next.Client, token).ConfigureAwait(false);
            if (endpoint.IdnHost != AccountLogin.IdnHost)
            {
                RecordLoginEvent("renew unsupported-host");
                return null;
            }
            stage = "account";
            using var response = await accountClient!.GetAsync(endpoint, token).ConfigureAwait(false);
            string? location;
            if (response.StatusCode is HttpStatusCode.Found or HttpStatusCode.SeeOther)
                location = response.Headers.Location?.OriginalString;
            else
            {
                if (!response.IsSuccessStatusCode)
                {
                    RecordLoginEvent($"renew account HTTP {(int)response.StatusCode}");
                    if (TransientLoginStatus(response.StatusCode)) throw new HttpRequestException("小米账号服务暂时不可用。");
                    return null;
                }
                var approval = await ReadJsonAsync(response, token).ConfigureAwait(false);
                var code = Field(approval, "code");
                if (Field(approval, "notificationUrl") is { Length: > 0 } ||
                    Field(approval, "captchaUrl") is { Length: > 0 } captcha && captcha != "null")
                {
                    Refused("confirmation-required", true);
                    return null;
                }
                if (code != "0")
                {
                    var status = int.TryParse(code, out int number) && number is >= -999999 and <= 999999
                        ? number.ToString(System.Globalization.CultureInfo.InvariantCulture) : "unknown";
                    bool loginForm = Field(approval, "callback") != null && Field(approval, "location") == null;
                    // The account service can reject a restored session without
                    // returning a login form. Don't request the same grant again
                    // when the subsequent read-only cloud probe also returns 401.
                    Refused($"account API {status} " + (loginForm ? "login-form" : "not-approved"),
                        loginForm || code == "70016");
                    return null;
                }
                if (Field(approval, "userId") is { } user && user != AccountId)
                    throw new CloudLoginRequiredException("授权账号不一致，已暂停同步。请重新扫码。");
                location = Field(approval, "location");
            }

            if (!IsCloudCallback(location))
            {
                Refused("no-cloud-grant");
                return null;
            }
            stage = "callback";
            using (var callback = await next.Client.GetAsync(location, token).ConfigureAwait(false))
            {
                if ((int)callback.StatusCode >= 400)
                {
                    RecordLoginEvent($"renew callback HTTP {(int)callback.StatusCode}");
                    if (TransientLoginStatus(callback.StatusCode)) throw new HttpRequestException("小米云服务暂时不可用。");
                    return null;
                }
            }
            var cloud = jar.GetCookies(Origin);
            if (cloud["userId"]?.Value != AccountId || string.IsNullOrEmpty(cloud["serviceToken"]?.Value))
                throw new CloudLoginRequiredException("未能确认原账号的云盘授权，请重新扫码。");

            stage = "encryption";
            var encryption = await SendAsync(next, EncryptionPath, null, token, false).ConfigureAwait(false);
            RequireUnencrypted(encryption);
            stage = "root";
            var root = await SendAsync(next, ChildrenPath("0", 1, 1), null, token, false).ConfigureAwait(false);
            _ = Records(root);
            Connection previous;
            lock (sessionLock)
            {
                token.ThrowIfCancellationRequested();
                ObjectDisposedException.ThrowIf(disposed, this);
                var prior = cookies?.GetCookies(Origin)["serviceToken"];
                var updated = jar.GetCookies(Origin)["serviceToken"];
                if (updated == null || updated.Expired || string.IsNullOrEmpty(updated.Value))
                    throw new CloudLoginRequiredException();
                bool changed = prior == null || prior.Value != updated.Value ||
                    (prior.Expires != DateTime.MinValue && updated.Expires > prior.Expires);
                renewalResult = changed ? "已自动续期 · 云盘访问已验证" : "云盘访问正常 · 未确认授权延期";
                RecordLoginEvent(changed ? "renew verified" : "renew unchanged");
                ScheduleCheck(DateTime.UtcNow.AddMinutes(10));
                CaptureRenewal();
                previous = connection;
                connection = next;
                adopted = true;
            }
            if (previous.Client != accountClient) previous.Client.Dispose();
            SaveChanges();
            return probe == EncryptionPath ? encryption : root;
        }
        catch (AuthorizationFailure rejected)
        {
            RecordLoginEvent($"renew {stage} {rejected.Code}");
            return null;
        }
        catch (CloudLoginRequiredException) when (stage == "entry")
        {
            RecordLoginEvent("renew entry unavailable");
            throw new HttpRequestException("小米登录入口暂时不可用。");
        }
        catch (CloudLoginRequiredException)
        {
            RecordLoginEvent($"renew {stage} rejected");
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            RecordLoginEvent($"renew {stage} timeout");
            throw new HttpRequestException("申请云盘授权超时。");
        }
        catch (HttpRequestException)
        {
            RecordLoginEvent($"renew {stage} network");
            throw;
        }
        catch (Exception ex) when (ex is InvalidDataException or CloudOperationException or CookieException)
        {
            RecordLoginEvent($"renew {stage} invalid");
            return null;
        }
        finally { if (!adopted) next.Client.Dispose(); }
    }

    private static bool TransientLoginStatus(HttpStatusCode code) =>
        code == HttpStatusCode.RequestTimeout || (int)code == 429 || (int)code >= 500;
}
