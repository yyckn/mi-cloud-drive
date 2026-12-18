using System.Net;
using System.Text.Json;

namespace MiSync.Core.Cloud;

public sealed partial class XiaomiDrive
{
    // Only the live client that completed this app's QR login can ask the account
    // service for a new cloud grant. Never persist or import account-wide cookies.
    private HttpClient? accountClient;
    private Func<CookieContainer, HttpClient>? renewalFactory;

    // Called under verification. Keep the candidate isolated until its account,
    // encryption settings and root listing have all been checked.
    private async Task<JsonElement?> TryRenewAsync(string probe, CancellationToken ct)
    {
        VerificationStatus?.Invoke("正在通过本次扫码登录重新申请云盘授权…");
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
            return null;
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
}
