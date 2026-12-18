using System.Net;
using System.Text.Json;

namespace MiSync.Core.Cloud;

public sealed partial class XiaomiDrive
{
    public static async Task<XiaomiDrive> SignInAsync(Action<byte[]> displayQr, CancellationToken ct)
    {
        var jar = new CookieContainer();
        return await CompleteLoginAsync(CreateClient(jar), jar, displayQr, ct, CreateClient).ConfigureAwait(false);
    }

    private static HttpClient CreateClient(CookieContainer jar)
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            CookieContainer = jar, AllowAutoRedirect = false,
            AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate,
#if !NETFRAMEWORK
            ConnectTimeout = TimeSpan.FromSeconds(12),
            PooledConnectionLifetime = TimeSpan.FromMinutes(10)
#endif
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
            MaxResponseContentBufferSize = 4 * 1024 * 1024
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("MiSync/1.0 (Windows; Desktop)");
        client.DefaultRequestHeaders.AcceptLanguage.ParseAdd("zh-CN,zh;q=0.9");
        return client;
    }

    private static async Task<Uri> LoginEndpointAsync(HttpClient client, CancellationToken token)
    {
        // Start at the cloud service: a generic Xiaomi account callback has no
        // service-issued follow-up, even when the phone approves the QR code.
        var start = new Uri(Origin, "/api/user/login?followUp=https%3A%2F%2Fi.mi.com%2F&_locale=zh_CN");
        var entry = await LoginDataAsync(client, start, token).ConfigureAwait(false);
        if (Field(entry, "code") != "0" || !entry.TryGetProperty("data", out var data))
            throw new InvalidDataException("无法获取小米云服务登录入口。");
        var endpoint = AccountAddress(Required(data, "loginUrl"));
        if (endpoint.AbsolutePath != "/pass/serviceLogin" || endpoint.Fragment.Length != 0)
            throw new InvalidDataException("小米账号登录入口发生变化。");
        return new Uri(endpoint.AbsoluteUri + "&_json=true");
    }

    internal static async Task<XiaomiDrive> CompleteLoginAsync(
        HttpClient client, CookieContainer jar, Action<byte[]> displayQr, CancellationToken ct,
        Func<CookieContainer, HttpClient> renewalFactory)
    {
        const string account = "https://account.xiaomi.com";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = timeout.Token;
        bool handedOff = false;
        try
        {
            timeout.CancelAfter(TimeSpan.FromSeconds(35));
            var endpoint = await LoginEndpointAsync(client, token).ConfigureAwait(false);
            var init = await LoginDataAsync(client, endpoint, token).ConfigureAwait(false);
            var form = new Dictionary<string, string>
            {
                ["sid"] = "i.mi.com", ["_json"] = "true", ["_locale"] = "zh_CN", ["_qrsize"] = "360"
            };
            foreach (var field in new[] { "qs", "callback", "_sign", "serviceParam" })
                if (Field(init, field) is { } value) form[field] = value;
            if (!form.TryGetValue("callback", out var callback) || !IsCloudCallback(callback))
                throw new InvalidDataException("小米账号登录入口不可用，请稍后再试。");
            var qr = await LoginDataAsync(client, new Uri(account + "/longPolling/loginUrl?" + Query(form)), token)
                .ConfigureAwait(false);
            if (Field(qr, "code") != "0") throw LoginProblem(qr);
            Uri picture = AccountAddress(Required(qr, "qr"));
            Uri poll = AccountAddress(Required(qr, "lp"));
            using (var image = await client.GetAsync(picture, token).ConfigureAwait(false))
            {
                var bytes = await image.Content.ReadAsByteArrayAsync(token).ConfigureAwait(false);
                if (!image.IsSuccessStatusCode || bytes.Length > 1024 * 1024 ||
                    !bytes.AsSpan().StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
                    throw new InvalidDataException("无法加载小米登录二维码。");
                displayQr(bytes);
            }

            int validFor = int.TryParse(Field(qr, "timeout"), out int seconds) ? Math.Clamp(seconds, 30, 300) : 300;
            timeout.CancelAfter(TimeSpan.FromSeconds(validFor));
            JsonElement approved;
            while (true)
            {
                token.ThrowIfCancellationRequested();
                using var response = await client.GetAsync(poll, token).ConfigureAwait(false);
                if ((int)response.StatusCode is 204 or 408 or 504)
                {
                    await Task.Delay(1200, token).ConfigureAwait(false);
                    continue;
                }
                if (!response.IsSuccessStatusCode) throw new CloudLoginRequiredException("二维码已失效，请刷新后重试。");
                approved = await ReadJsonAsync(response, token).ConfigureAwait(false);
                if (Field(approved, "code") != "0") throw LoginProblem(approved);
                break;
            }

            timeout.CancelAfter(TimeSpan.FromSeconds(45));
            var location = Field(approved, "location");
            if (!IsCloudCallback(location))
                throw new CloudLoginRequiredException("登录尚未完成，请在手机上确认小米云服务授权，再重新扫码。");

            // Only the callback for the cloud service is needed. Never load its dashboard.
            using (var response = await client.GetAsync(location, token).ConfigureAwait(false))
            {
                if ((int)response.StatusCode >= 400)
                    throw new CloudLoginRequiredException($"手机已确认，但云服务未接受登录（HTTP {(int)response.StatusCode}）。");
            }
            var cloud = jar.GetCookies(Origin);
            var accountId = cloud["userId"]?.Value ?? Field(approved, "userId");
            if (string.IsNullOrEmpty(accountId) || string.IsNullOrEmpty(cloud["serviceToken"]?.Value))
                throw new CloudLoginRequiredException("小米云服务未确认账号授权，请重新扫码。");
            if (Field(approved, "userId") is { } confirmed && confirmed != accountId)
                throw new CloudLoginRequiredException("账号信息不一致，请重新扫码。");

            var drive = new XiaomiDrive(client, jar, accountId!);
            string stage = "检查加密状态";
            try
            {
                await drive.CheckEncryptionAsync(token).ConfigureAwait(false);
                stage = "连接云盘";
                _ = Records(await drive.ChildrenAsync("0", 1, 1, token).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is IOException or CloudLoginRequiredException or InvalidDataException)
            {
                throw new CloudLoginRequiredException($"{stage}时遇到问题。{ex.Message}");
            }
            drive.accountClient = client;
            drive.accountJar = jar;
            drive.CaptureRenewal();
            drive.renewalFactory = renewalFactory;
            handedOff = true;
            return drive;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new CloudLoginRequiredException("登录已超时，请刷新二维码。"); }
        finally { if (!handedOff) client.Dispose(); }
    }

    private const string EncryptionPath = "/mic/keybag/v1/getEncInfo?hsid=2&appId=micloud";

    private async Task CheckEncryptionAsync(CancellationToken token)
    {
        var info = await RequestAsync(EncryptionPath, null, token)
            .ConfigureAwait(false);
        RequireUnencrypted(info);
    }

    private static void RequireUnencrypted(JsonElement info)
    {
        switch (Field(info, "e2eeStatus"))
        {
            case "close": return;
            case "open": throw new CloudLoginRequiredException("此账号开启了端到端加密，小米云盘PC暂不支持，未传输文件。");
            default: throw new InvalidDataException("无法确认云盘加密状态，已停止同步，请稍后重试。");
        }
    }

    private static bool IsCloudCallback(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
        uri.IsDefaultPort && uri.UserInfo == "" && uri.IdnHost is "i.mi.com" or "cn.i.mi.com" &&
        (uri.AbsolutePath == "/sts" || uri.AbsolutePath.StartsWith("/sts/", StringComparison.Ordinal));

    private static Uri AccountAddress(string value)
    {
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps &&
            uri.IsDefaultPort && uri.UserInfo == "" && (uri.IdnHost == "account.xiaomi.com" ||
                uri.IdnHost.EndsWith(".account.xiaomi.com", StringComparison.OrdinalIgnoreCase))) return uri;
        throw new InvalidDataException("小米返回了无法识别的登录地址。");
    }

    private static async Task<JsonElement> LoginDataAsync(HttpClient client, Uri address, CancellationToken token)
    {
        using var response = await client.GetAsync(address, token).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode) throw new CloudLoginRequiredException("小米账号服务暂时不可用。");
        return await ReadJsonAsync(response, token).ConfigureAwait(false);
    }

    private static Exception LoginProblem(JsonElement json) =>
        new CloudLoginRequiredException($"小米账号未完成登录（{SafeCode(Field(json, "code"))}），请刷新二维码。");
}
