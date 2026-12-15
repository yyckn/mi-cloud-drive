using System.Security.Cryptography;
using System.Text;

namespace MiSync.Core.Mount;

public sealed class SyncLocation(string accountId, string settingsHome)
{
    public static string DefaultParent => Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    public static string Home(string parent) => Path.Combine(parent, "MiSync");
    internal static string Key(string id) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(id)))[..32];
    internal static string Account(string home, string id) => Path.Combine(Path.GetFullPath(home), "Drives", Key(id));
    public string Root(string parent) => Path.Combine(Account(Home(parent), accountId), "小米云盘");
    private string SettingsFile => Path.Combine(settingsHome, "Locations", Key(accountId) + ".txt");

    private static bool Local(string path) => path.Length >= 3 && char.IsAsciiLetter(path[0]) &&
        path[1] == ':' && path[2] == '\\' && path.IndexOfAny(Path.GetInvalidPathChars()) < 0 &&
        path.IndexOf(':', 2) < 0;

    public string Load()
    {
        try
        {
            string value = File.ReadAllText(SettingsFile);
            if (Local(value)) return Path.TrimEndingDirectorySeparator(Path.GetFullPath(value));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { }
        return DefaultParent;
    }

    public void Save(string parent)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(SettingsFile)!);
        string temp = SettingsFile + "." + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(temp, parent);
            File.Move(temp, SettingsFile, true);
        }
        finally { File.Delete(temp); }
    }

    public void Validate(string parent)
    {
        if (!Local(parent)) throw new IOException("请选择本机 NTFS 磁盘上的文件夹。");
        var disk = new DriveInfo(parent[..3]);
        if (disk.DriveType != DriveType.Fixed || !disk.IsReady || disk.DriveFormat != "NTFS")
            throw new IOException("请选择可用的本地 NTFS 固定磁盘。");
        if (!Directory.Exists(parent)) throw new IOException("找不到所选文件夹，请重新选择。");
        string root = Root(parent);
        var chain = new Stack<DirectoryInfo>();
        for (var dir = new DirectoryInfo(root); dir != null; dir = dir.Parent) chain.Push(dir);
        while (chain.TryPop(out var dir))
        {
            if (dir.LinkTarget != null || File.Exists(dir.FullName))
                throw new IOException("路径包含链接或同名文件，请换一个位置。");
            if (!dir.Exists) break;
            if (chain.Count == 0) CloudConnection.CheckRoot(dir.FullName, accountId);
            else CloudConnection.CheckParent(dir.FullName);
        }
    }
}
