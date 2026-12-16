using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace MiSync.Core.Cloud;

public sealed partial class XiaomiDrive
{
    private sealed record Session(string User, string Token, DateTime Expiry, string? Parent);
    public string? ConfirmedParent { get; private set; }
    private static string SessionPath(string home) => Path.Combine(home, "login.bin");

    public static void Forget(string home)
    {
        if (Directory.Exists(home)) File.Delete(SessionPath(home));
    }

    public void SaveLogin(string home, string? parent)
    {
        var token = cookies?.GetCookies(Origin)["serviceToken"];
        if (token == null || string.IsNullOrEmpty(token.Value)) throw new IOException("登录凭据已过期。");
        var raw = JsonSerializer.SerializeToUtf8Bytes(new Session(AccountId, token.Value,
            token.Expires == DateTime.MinValue ? DateTime.MaxValue : token.Expires.ToUniversalTime(), parent));
        var path = SessionPath(home);
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(home);
            File.WriteAllBytes(tmp, ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser));
            File.Move(tmp, path, true);
            ConfirmedParent = parent;
        }
        finally { CryptographicOperations.ZeroMemory(raw); File.Delete(tmp); }
    }

    public static Task<XiaomiDrive?> RestoreAsync(string home, CancellationToken ct) =>
        RestoreAsync(home, CreateClient, ct);

    internal static async Task<XiaomiDrive?> RestoreAsync(string home, Func<CookieContainer,HttpClient> factory, CancellationToken ct)
    {
        string path = SessionPath(home);
        if (!File.Exists(path)) return null;
        Session? data;
        try
        {
            if (new FileInfo(path).Length > 65536) throw new JsonException();
            var raw = ProtectedData.Unprotect(await File.ReadAllBytesAsync(path, ct).ConfigureAwait(false),
                null, DataProtectionScope.CurrentUser);
            try { data = JsonSerializer.Deserialize<Session>(raw); }
            finally { CryptographicOperations.ZeroMemory(raw); }
        }
        catch (Exception ex) when (ex is CryptographicException or JsonException)
        { Forget(home); return null; }
        if (data == null || data.Expiry <= DateTime.UtcNow ||
            string.IsNullOrEmpty(data.User) || string.IsNullOrEmpty(data.Token))
        { Forget(home); return null; }

        var jar = new CookieContainer();
        jar.Add(Origin, new Cookie("userId", data.User, "/") { Secure = true });
        jar.Add(Origin, new Cookie("serviceToken", data.Token, "/") { Secure = true, HttpOnly = true });
        var drive = new XiaomiDrive(factory(jar), jar, data.User) { ConfirmedParent = data.Parent };
        try
        {
            await drive.CheckEncryptionAsync(ct).ConfigureAwait(false);
            _ = Records(await drive.ChildrenAsync("0", 1, 1, ct).ConfigureAwait(false));
            if (jar.GetCookies(Origin)["userId"]?.Value != data.User)
                throw new CloudLoginRequiredException();
            return drive;
        }
        catch (CloudLoginRequiredException) { drive.Dispose(); Forget(home); return null; }
        catch { drive.Dispose(); throw; }
    }
}
