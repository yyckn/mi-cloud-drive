using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text.Json;

[assembly: InternalsVisibleTo("MiSync.Tests")]

namespace MiSync.Core.Cloud;

/// <summary>Each instance belongs exclusively to the account that approved this app's QR code.</summary>
public sealed partial class XiaomiDrive : ICloudDrive, IDisposable
{
    private static readonly Uri Origin = new("https://i.mi.com/");
    private sealed record Connection(HttpClient Client, CookieContainer? Jar);
    private volatile Connection connection;
    private readonly HttpClient blockClient;
    private CookieContainer? cookies => connection.Jar;
    public string AccountId { get; }

    internal XiaomiDrive(HttpClient api, HttpClient storage, string accountId)
    {
        connection = new(api, null);
        blockClient = storage;
        AccountId = accountId;
    }

    private XiaomiDrive(HttpClient client, CookieContainer jar, string accountId)
        : this(client, BlockClient, accountId) => connection = new(client, jar);

    public void Dispose()
    {
        lock (sessionLock)
        {
            disposed = true;
            accountJar = null;
            renewal = null;
            sessionHome = null;
            saved = null;
        }
        connection.Client.Dispose();
        if (accountClient != connection.Client) accountClient?.Dispose();
    }

    private static string? Field(JsonElement element, string key) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(key, out var value)
        && value.ValueKind is JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False
            ? value.ToString() : null;

    private static string Required(JsonElement value, string key)
    {
        var field = Field(value, key);
        return !string.IsNullOrWhiteSpace(field) ? field! : throw new InvalidDataException($"小米云盘未返回 {key}。");
    }

    private static string Id(string id)
    {
        if (id.Length is < 1 or > 128)
            throw new InvalidDataException("云盘返回的文件标识无效。");
        foreach (char c in id)
            if (!char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_'))
                throw new InvalidDataException("云盘返回的文件标识无效。");
        return id;
    }

    // Numeric metadata is usually an integer. Older endpoints also send it as
    // a string. Preserve the wire fallback without allocating for all numeric rows.
    private static bool TryReadInt64(JsonElement row, string key, out long result, string? fallback = null)
    {
        if ((!row.TryGetProperty(key, out var value) || value.ValueKind is JsonValueKind.Null
                or JsonValueKind.Object or JsonValueKind.Array) && fallback != null)
            row.TryGetProperty(fallback, out value);
        if (value.ValueKind == JsonValueKind.Number) return value.TryGetInt64(out result);
        return long.TryParse(value.ValueKind == JsonValueKind.String ? value.GetString() : null,
            NumberStyles.Integer, CultureInfo.InvariantCulture, out result);
    }

    private static DriveItem ParseItem(JsonElement row, string? validatedId = null)
    {
        string id = validatedId ?? Id(Required(row, "id"));
        string name = Required(row, "name");
        bool folder = Required(row, "type").Equals("folder", StringComparison.OrdinalIgnoreCase);
        long size = 0;
        if (!folder && (!TryReadInt64(row, "size", out size) || size < 0))
            throw new InvalidDataException("云端文件缺少大小信息。");
        DateTimeOffset? time = null;
        if (TryReadInt64(row, "localModifyTime", out long ms, "modifyTime")
            && ms is > 0 and <= 253402300799999)
            time = DateTimeOffset.FromUnixTimeMilliseconds(ms);
        return new(id, name, folder, size, Field(row, "sha1"), time, Field(row, "revision"));
    }

    public async Task<IReadOnlyList<DriveItem>> ListAsync(string parentId, CancellationToken ct)
    {
        const int limit = 100;
        var result = new List<DriveItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (int page = 1; ; page++)
        {
            var data = await ChildrenAsync(parentId, page, limit, ct).ConfigureAwait(false);
            var rows = Records(data);
            foreach (var row in rows.EnumerateArray())
            {
                ct.ThrowIfCancellationRequested();
                if (Field(row, "status")?.ToLowerInvariant() is "deleted" or "purged") continue;
                if (Field(row, "privacyStatus") is { } privacy && !privacy.Equals("NORMAL", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (Field(row, "parentId") is { } pid && pid != parentId)
                    throw new InvalidDataException("云盘目录在读取期间发生变化，请重试。");
                var item = ParseItem(row);
                if (!seen.Add(item.Id)) throw new InvalidDataException("云盘分页出现重复记录，请重试。");
                if (!item.IsFolder && string.IsNullOrEmpty(item.Sha1))
                    item = await DetailAsync(item.Id, ct).ConfigureAwait(false);
                result.Add(item);
            }
            var hasMore = Field(data, "hasMore")?.ToLowerInvariant() switch
            {
                "true" or "1" => true,
                "false" or "0" => false,
                _ => long.TryParse(Field(data, "allCount"), out long count)
                    ? count > page * (long)limit : rows.GetArrayLength() == limit
            };
            if (!hasMore) return result;
            if (rows.GetArrayLength() == 0 || page > 100000)
                throw new InvalidDataException("云盘返回了不完整的目录。");
        }
    }

    private Task<JsonElement> ChildrenAsync(string parentId, int page, int limit, CancellationToken ct) =>
        RequestAsync(ChildrenPath(parentId, page, limit), null, ct);

    private static string ChildrenPath(string parentId, int page, int limit) =>
        "/drive/v2/user/folders/children?" + Query(new()
        {
            ["parentId"] = Id(parentId), ["pageNo"] = page.ToString(CultureInfo.InvariantCulture),
            ["limit"] = limit.ToString(CultureInfo.InvariantCulture), ["type"] = "", ["order"] = "NAME", ["reverse"] = "false"
        });

    private static JsonElement Records(JsonElement data)
    {
        if (data.ValueKind == JsonValueKind.Object &&
            (data.TryGetProperty("records", out var rows) || data.TryGetProperty("list", out rows)) &&
            rows.ValueKind == JsonValueKind.Array) return rows;
        throw new InvalidDataException("小米云盘返回的目录格式发生变化，已停止同步。");
    }

    public async Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken ct)
    {
        var data = await PostAsync("/drive/v2/user/folders/create",
            new() { ["parentId"] = Id(parentId), ["name"] = name }, ct).ConfigureAwait(false);
        if (Field(data, "parentId") is { } pid && pid != parentId)
            throw new InvalidDataException("新建目录位置异常。");
        return new(Id(Required(data, "id")), Field(data, "name") ?? name, true, 0, null, null);
    }

    private async Task<DriveItem> DetailAsync(string id, CancellationToken ct)
    {
        var data = await GetAsync(FilesPath + Id(id), new(), ct).ConfigureAwait(false);
        var item = ParseItem(data);
        if (item.Id != id) throw new InvalidDataException("云端文件标识发生变化。");
        return item;
    }

    private static string Query(Dictionary<string, string> values) =>
        string.Join("&", values.Select(p => Uri.EscapeDataString(p.Key) + "=" + Uri.EscapeDataString(p.Value)));

    private Task<JsonElement> GetAsync(string path, Dictionary<string, string> query, CancellationToken ct) =>
        RequestAsync(path + (query.Count == 0 ? "" : "?" + Query(query)), null, ct);

    private Task<JsonElement> PostAsync(string path, Dictionary<string, string> body, CancellationToken ct) =>
        RequestAsync(path, body, ct);

    private async Task<JsonElement> RequestAsync(string path, Dictionary<string, string>? body, CancellationToken ct, bool allowEmpty = false)
    {
        await RenewIfDueAsync(ct).ConfigureAwait(false);
        var active = connection;
        try
        {
            var data = await SendAsync(active, path, body, ct, allowEmpty).ConfigureAwait(false);
            SaveChanges();
            return data;
        }
        catch (ObjectDisposedException) when (active != connection)
        {
            throw new HttpRequestException("云盘登录已更新，请重新核对。");
        }
        catch (AuthorizationFailure first)
        {
            if (cookies == null) throw new CloudLoginRequiredException();
            string probe = path == EncryptionPath ? path : ChildrenPath("0", 1, 1);
            var result = await VerifyAccessAsync(active, first, probe, ct).ConfigureAwait(false);
            if (body == null && path == probe) return result;
            // The sync runner reconciles the next pass. Never replay a mutation here.
            throw new HttpRequestException("登录验证已恢复，正在重新核对云盘。");
        }
    }

    private sealed class AuthorizationFailure(string code, bool expired) : Exception
    {
        internal string Code { get; } = code;
        internal bool Expired { get; } = expired;
    }

    private readonly SemaphoreSlim verification = new(1, 1);
    internal Func<TimeSpan, CancellationToken, Task> VerificationDelay { get; set; } = Task.Delay;
    public event Action<string>? VerificationStatus;

    private async Task<JsonElement> VerifyAccessAsync(Connection active, AuthorizationFailure first, string probe, CancellationToken ct)
    {
        await verification.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (active != connection) throw new HttpRequestException("登录已更新，请重新核对云盘。");
            string kind = probe == EncryptionPath ? "encryption" : "root";
            string source = !restored ? "qr" : accountClient == null ? "saved" : "restored";
            RecordLoginEvent($"first {first.Code} check={kind} session={source}");
            foreach (int seconds in new[] { 0, 5, 20, 60 })
            {
                if (seconds > 0)
                {
                    VerificationStatus?.Invoke($"云盘暂时拒绝访问，{seconds} 秒后重新验证。");
                    await VerificationDelay(TimeSpan.FromSeconds(seconds), ct).ConfigureAwait(false);
                }
                try
                {
                    var data = await SendAsync(active, probe, null, ct, false).ConfigureAwait(false);
                    if (kind == "root") _ = Records(data);
                    SaveChanges();
                    RecordLoginEvent($"check={kind} recovered");
                    return data;
                }
                catch (AuthorizationFailure rejected)
                {
                    RecordLoginEvent($"check={kind} delay={seconds} {rejected.Code}");
                    if (!first.Expired || !rejected.Expired)
                        throw new HttpRequestException("暂时无法验证云盘授权。");
                    if (seconds == 5 && accountClient != null)
                    {
                        if (!needsConfirmation)
                        {
                            var renewed = await TryRenewAsync(probe, ct).ConfigureAwait(false);
                            if (renewed.HasValue) return renewed.Value;
                        }
                        if (needsConfirmation)
                            throw new CloudLoginRequiredException("云盘授权已失效，小米账号需要重新登录，请扫码确认。");
                    }
                    if (seconds == 60)
                    {
                        ct.ThrowIfCancellationRequested();
                        throw new CloudLoginRequiredException($"云盘持续拒绝授权（{rejected.Code}），同步已暂停。请重新扫码。");
                    }
                }
            }
            throw new HttpRequestException("暂时无法验证云盘授权。");
        }
        finally { verification.Release(); }
    }

    private async Task<JsonElement> SendAsync(Connection active, string path, Dictionary<string, string>? body, CancellationToken ct, bool allowEmpty)
    {
        ct.ThrowIfCancellationRequested();
        var cookies = active.Jar;
        if (cookies != null)
        {
            var current = cookies.GetCookies(Origin);
            if (current["userId"]?.Value is { } user && user != AccountId)
                throw new CloudLoginRequiredException("账号信息已变化，请重新扫码。");
            if (string.IsNullOrEmpty(current["serviceToken"]?.Value))
                throw new AuthorizationFailure("local expired", true);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(45));
        using var request = new HttpRequestMessage(body is null ? HttpMethod.Get : HttpMethod.Post, new Uri(Origin, path));
        request.Headers.Referrer = new Uri(Origin, "drive/h5");
        request.Headers.Add("Accept", "application/json");
        if (body != null)
        {
            request.Headers.Add("Origin", "https://i.mi.com");
            // First-party form requests require the anti-CSRF field from this login's own jar.
            if (cookies != null)
                body["serviceToken"] = cookies.GetCookies(Origin)["serviceToken"]?.Value ?? throw new CloudLoginRequiredException();
            request.Content = new FormUrlEncodedContent(body);
        }

        try
        {
            using var response = await active.Client.SendAsync(request, timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ||
                (int)response.StatusCode is >= 300 and < 400)
                throw new AuthorizationFailure($"HTTP {(int)response.StatusCode}", response.StatusCode == HttpStatusCode.Unauthorized);
            if (cookies != null && cookies.GetCookies(Origin)["userId"]?.Value != AccountId)
                throw new CloudLoginRequiredException("账号信息已变化，请重新扫码。");
            if (!response.IsSuccessStatusCode)
                throw new StatusError($"小米云盘暂时不可用（HTTP {(int)response.StatusCode}）。", response.StatusCode);
            var json = await ReadJsonAsync(response, timeout.Token).ConfigureAwait(false);
            var code = Required(json, "code");
            if (code is "401" or "403" or "70016" or "3")
                throw new AuthorizationFailure($"API {code}", code is "401" or "70016" or "3");
            if (code != "0")
                throw new CloudOperationException(code switch
                {
                    "10006" => "小米云盘空间不足。",
                    "10002" => "小米云盘不支持这个文件名。",
                    "11004" => "云盘上级目录已变化，请重新同步。",
                    "50050" => "云端文件已不存在。",
                    "53003" => "请先在小米云服务确认隐私协议。",
                    _ => $"小米云盘未完成请求（错误 {SafeCode(code)}）。"
                });
            if (allowEmpty && (!json.TryGetProperty("data", out var payload) ||
                payload.ValueKind is JsonValueKind.Null or JsonValueKind.True))
                return json;
            if (!json.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("小米云盘响应不完整。");
            return data;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        { throw new HttpRequestException("小米云盘请求超时。"); }
    }

    private static string SafeCode(string? code) => long.TryParse(code, out _) ? code! : "未知";

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        string raw = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        int offset = raw.StartsWith("&&&START&&&", StringComparison.Ordinal) ? 11 : 0;
        try
        {
            return JsonElement.Parse(raw.AsSpan(offset));
        }
        catch (JsonException) { throw new InvalidDataException("小米服务没有返回预期的数据，请重新登录或稍后重试。"); }
    }
}
