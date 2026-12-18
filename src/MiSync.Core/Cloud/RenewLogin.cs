using System.Net;
using System.Text.Json;

namespace MiSync.Core.Cloud;

public sealed partial class XiaomiDrive
{
    // The account client is separate from the cloud connection after restore or renewal.
    private HttpClient? accountClient;
    private Func<CookieContainer, HttpClient>? renewalFactory;

    private long nextRenewalCheck;

    // Sync polls also cover resume from sleep. If the server supplied an expiry,
    // renew before sending an operation, with a cooldown for short-lived grants.
    private async Task RenewIfDueAsync(CancellationToken ct)
    {
        if (accountClient == null || Environment.TickCount64 < Interlocked.Read(ref nextRenewalCheck)) return;
        var token = cookies?.GetCookies(Origin)["serviceToken"];
        if (token == null || token.Expires == DateTime.MinValue ||
            token.Expires.ToUniversalTime() > DateTime.UtcNow.AddMinutes(5)) return;

        await verification.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (Environment.TickCount64 < Interlocked.Read(ref nextRenewalCheck)) return;
            RecordLoginEvent("renew before-expiry");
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
                if (Field(approval, "code") != "0" || Field(approval, "notificationUrl") is { Length: > 0 })
                {
                    RecordLoginEvent("renew interaction-required");
                    return null;
                }
                if (Field(approval, "userId") is { } user && user != AccountId)
                    throw new CloudLoginRequiredException("授权账号不一致，已暂停同步。请重新扫码。");
                location = Field(approval, "location");
            }

            if (!IsCloudCallback(location))
            {
                RecordLoginEvent("renew no-cloud-grant");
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
                CaptureRenewal();
                previous = connection;
                connection = next;
                adopted = true;
            }
            if (previous.Client != accountClient) previous.Client.Dispose();
            SaveChanges();
            RecordLoginEvent("renew verified");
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
