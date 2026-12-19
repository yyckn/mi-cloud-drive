using System.Net;
using System.Security.Cryptography;
using System.Text.Json;

namespace MiSync.Core.Cloud;

public sealed partial class XiaomiDrive
{
    private sealed record Session(string User, string Token, DateTime Expiry, string? Parent,
        LoginCookie[]? Renewal = null, DateTime? NextCheck = null);
    private sealed record LoginCookie(string Name, string Value, DateTime Expiry);

    // Only the dedicated HTTPS login endpoint can receive the restored session.
    // Do not import browser data or turn session-only cookies into persistent ones.
    private static readonly Uri AccountLogin = new("https://account.xiaomi.com/pass/serviceLogin");
    private CookieContainer? accountJar;
    private LoginCookie[]? renewal;
    private bool restored;

    public bool HasSavedRenewal
    {
        get { lock (sessionLock) return saved?.Renewal?.Any(c => c.Expiry > DateTime.UtcNow) == true; }
    }

    private void CaptureRenewal()
    {
        if (accountJar == null) return;
        var persistent = accountJar.GetCookies(AccountLogin).Cast<Cookie>()
            // Secure restricts transport. The account identifier itself may lack
            // that flag. Retain it only if issued persistently for the verified user.
            .Where(c => (c.Secure || (c.Name == "userId" && c.Value == AccountId)) &&
                !c.Discard && c.Expires != DateTime.MinValue && !c.Expired
                && c.Port.Length == 0 && c.Value.Length != 0)
            .Select(c => new LoginCookie(c.Name, c.Value, c.Expires.ToUniversalTime()))
            .ToArray();
        if (renewal != null && renewal.SequenceEqual(persistent)) return;
        renewal = persistent.Length == 0 ? null : persistent;
    }

    private void RestoreRenewal(Session data, Func<CookieContainer, HttpClient> factory)
    {
        if (data.Renewal == null) return;
        var account = new CookieContainer();
        foreach (var entry in data.Renewal)
        {
            if (entry == null || entry.Expiry <= DateTime.UtcNow || string.IsNullOrEmpty(entry.Name) ||
                string.IsNullOrEmpty(entry.Value)) continue;
            if (entry.Name == "userId" && entry.Value != AccountId)
                throw new CloudLoginRequiredException("登录记录账号不一致，请重新扫码。");
            account.Add(AccountLogin, new Cookie(entry.Name, entry.Value, AccountLogin.AbsolutePath)
            {
                Secure = true, HttpOnly = true, Expires = entry.Expiry
            });
        }
        if (account.Count == 0) return;
        accountJar = account;
        accountClient = factory(account);
        renewalFactory = factory;
        CaptureRenewal();
    }

    private readonly object sessionLock = new();
    private string? sessionHome;
    private Session? saved;
    private string? diagnosticHome;

    // Only fixed categories and allowlisted status codes. Never pass a URL or exception message.
    private void RecordLoginEvent(string category)
    {
        lock (sessionLock)
        {
            if (disposed || diagnosticHome == null) return;
            try
            {
                var file = new FileInfo(Path.Combine(diagnosticHome, "login-events.log"));
                if (file.Exists && file.Length >= 32768) file.Delete();
                File.AppendAllText(file.FullName, $"{DateTimeOffset.Now:O} {category}{Environment.NewLine}");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }
    private bool disposed;
    public string? ConfirmedParent { get; private set; }
    private static string SessionPath(string home) => Path.Combine(home, "login.bin");

    public static void Forget(string home)
    {
        if (Directory.Exists(home)) File.Delete(SessionPath(home));
    }

    public void SaveLogin(string home, string? parent)
    {
        lock (sessionLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (sessionHome != home) saved = null;
            diagnosticHome = sessionHome = home;
            ConfirmedParent = parent;
            bool first = saved == null;
            if (first && !restored)
                ScheduleCheck(renewal == null ? DateTime.UtcNow.AddMinutes(10) : DateTime.UtcNow);
            PersistSession(home);
            if (first)
            {
                RecordLoginEvent(renewal == null ? "login cloud-only" : "login persistent-session");
                RecordLoginEvent(saved!.Expiry == DateTime.MaxValue ? "cloud lifetime unspecified" :
                    saved.Expiry <= DateTime.UtcNow.AddMinutes(15) ? "cloud lifetime short" : "cloud lifetime over-15m");
            }
        }
    }

    public void SignOut(string home)
    {
        lock (sessionLock)
        {
            Forget(home);
            diagnosticHome = sessionHome = null;
            saved = null;
            renewal = null;
            accountJar = null;
        }
    }

    // Read the current jar inside the lock so a slower response cannot overwrite a newer session.
    private void SaveChanges()
    {
        lock (sessionLock)
        {
            if (disposed || sessionHome == null) return;
            try { PersistSession(sessionHome); }
            // A local cache error must not turn a completed cloud mutation into a failed one.
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException) { }
        }
    }

    private void PersistSession(string home)
    {
        var current = cookies?.GetCookies(Origin);
        var token = current?["serviceToken"];
        if (token == null || token.Expired || string.IsNullOrEmpty(token.Value) || current?["userId"]?.Value != AccountId)
            throw new CloudLoginRequiredException();
        var next = new Session(AccountId, token.Value,
            token.Expires == DateTime.MinValue ? DateTime.MaxValue : token.Expires.ToUniversalTime(), ConfirmedParent, renewal, ScheduledCheck);
        if (next == saved) return;
        var raw = JsonSerializer.SerializeToUtf8Bytes(next);
        var path = SessionPath(home);
        var tmp = path + "." + Guid.NewGuid().ToString("N");
        try
        {
            Directory.CreateDirectory(home);
            var encrypted = ProtectedData.Protect(raw, null, DataProtectionScope.CurrentUser);
            if (encrypted.Length > 65536) throw new IOException("登录记录过大，无法保存。");
            File.WriteAllBytes(tmp, encrypted);
            File.Move(tmp, path, true);
            saved = next;
        }
        finally { CryptographicOperations.ZeroMemory(raw); File.Delete(tmp); }
    }

    public static Task<XiaomiDrive?> RestoreAsync(string home, CancellationToken ct) =>
        RestoreAsync(home, CreateClient, ct);

    internal static async Task<XiaomiDrive?> RestoreAsync(string home, Func<CookieContainer,HttpClient> factory,
        CancellationToken ct, Func<TimeSpan, CancellationToken, Task>? delay = null)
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
        if (data == null || string.IsNullOrEmpty(data.User) || string.IsNullOrEmpty(data.Token))
        { Forget(home); return null; }

        var jar = new CookieContainer();
        jar.Add(Origin, new Cookie("userId", data.User, "/") { Secure = true });
        var token = new Cookie("serviceToken", data.Token, "/") { Secure = true, HttpOnly = true };
        if (data.Expiry != DateTime.MaxValue) token.Expires = data.Expiry;
        if (!token.Expired) jar.Add(Origin, token);
        var drive = new XiaomiDrive(factory(jar), jar, data.User) { ConfirmedParent = data.Parent, diagnosticHome = home };
        if (delay != null) drive.VerificationDelay = delay;
        try
        {
            drive.restored = true;
            drive.ScheduleCheck(data.NextCheck ?? DateTime.UtcNow.AddMinutes(10));
            drive.RestoreRenewal(data, factory);
            if (data.Expiry <= DateTime.UtcNow)
            {
                drive.RecordLoginEvent("restore cloud-expired");
                if (drive.accountClient == null) throw new CloudLoginRequiredException();
                var refreshed = await drive.TryRenewAsync(EncryptionPath, ct).ConfigureAwait(false);
                if (!refreshed.HasValue) throw new CloudLoginRequiredException();
            }
            else
            {
                await drive.CheckEncryptionAsync(ct).ConfigureAwait(false);
                _ = Records(await drive.ChildrenAsync("0", 1, 1, ct).ConfigureAwait(false));
            }
            ct.ThrowIfCancellationRequested();
            if (drive.cookies?.GetCookies(Origin)["userId"]?.Value != data.User)
                throw new CloudLoginRequiredException();
            drive.saved = data.Renewal != null && drive.renewal != null && data.Renewal.SequenceEqual(drive.renewal)
                ? data with { Renewal = drive.renewal } : data;
            drive.sessionHome = home;
            drive.SaveChanges();
            drive.RecordLoginEvent(drive.HasSavedRenewal ? "restore persistent-session" : "restore cloud-only");
            return drive;
        }
        catch (CloudLoginRequiredException)
        {
            drive.Dispose();
            ct.ThrowIfCancellationRequested();
            Forget(home);
            return null;
        }
        catch { drive.Dispose(); throw; }
    }
}
