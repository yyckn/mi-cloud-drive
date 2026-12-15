using Microsoft.Win32;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using Windows.Security.Cryptography;
using Windows.Storage;
using Windows.Storage.Provider;

namespace MiSync.Core.Mount;

/// <summary>Windows creates the shell folder, icon and navigation entry for this sync root.</summary>
public sealed class ExplorerDrive
{
    private const string Manager = @"Software\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\";
    private const string Classes = @"Software\Classes\CLSID\";
    private const string Pinned = "System.IsPinnedToNameSpaceTree";
    private const string Label = "小米云盘";
    public string Path { get; }
    public Guid NamespaceId { get; }
    public string ShellPath => "shell:::" + NamespaceId.ToString("B");
    public string RootId { get; }

    private ExplorerDrive(string path, string rootId, Guid namespaceId)
    {
        Path = path;
        RootId = rootId;
        NamespaceId = namespaceId;
    }

    private static string IdFor(string path)
    {
        using var user = WindowsIdentity.GetCurrent();
        var sid = user.User?.Value ?? throw new IOException("无法识别当前 Windows 用户。");
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()));
        return $"MiSync!{sid}!{Convert.ToHexString(hash.AsSpan(0, 16))}";
    }

    internal static ExplorerDrive Register(string path, Guid provider, byte[] identity, bool existing)
    {
        var id = IdFor(path);
        if (!existing)
        {
            using var occupied = Registry.LocalMachine.OpenSubKey(Manager + id);
            if (occupied != null) throw new IOException("此云盘标识已注册，未改动现有目录。");
            if (!StorageProviderSyncRootManager.IsSupported())
                throw new IOException("当前系统不支持 Windows 云文件。");
            // Only register a NEW, empty directory. Registering again on a populated
            // root can invalidate placeholders. Reconnect using CfConnectSyncRoot.
            var folder = StorageFolder.GetFolderFromPathAsync(path).AsTask().GetAwaiter().GetResult();
            StorageProviderSyncRootManager.Register(new StorageProviderSyncRootInfo
            {
                Id = id, Path = folder, ProviderId = provider, Version = "1.0.0",
                DisplayNameResource = Label, IconResource = Environment.ProcessPath + ",0",
                Context = CryptographicBuffer.CreateFromByteArray(identity),
                HydrationPolicy = StorageProviderHydrationPolicy.Full,
                PopulationPolicy = StorageProviderPopulationPolicy.AlwaysFull,
                InSyncPolicy = StorageProviderInSyncPolicy.FileLastWriteTime,
                AllowPinning = false,
                ShowSiblingsAsGroup = false
            });
        }
        StorageProviderSyncRootInfo info;
        try { info = StorageProviderSyncRootManager.GetSyncRootInformationForId(id); }
        catch (Exception ex) { throw new IOException("Windows 未识别此同步目录，请将云盘放在用户文件夹内。", ex); }
        if (!StringComparer.OrdinalIgnoreCase.Equals(info.Path?.Path, path) || info.Context == null ||
            !CryptographicBuffer.Compare(info.Context, CryptographicBuffer.CreateFromByteArray(identity)))
            throw new IOException("同步目录标识不匹配，未接管其他云盘。");

        using var registration = Registry.LocalMachine.OpenSubKey(Manager + id);
        if (!Guid.TryParse(registration?.GetValue("NamespaceCLSID") as string, out var clsid) || clsid == Guid.Empty)
            throw new IOException("Windows 未创建云盘导航项。");
        return new ExplorerDrive(path, id, clsid);
    }

    // Change visibility only. Unregister would discard online-only files and
    // detach local edits from their version history.
    internal void SetVisible(bool visible)
    {
        using var cls = Registry.CurrentUser.OpenSubKey(Classes + NamespaceId.ToString("B"), writable: true);
        using var bag = cls?.OpenSubKey(@"Instance\InitPropertyBag");
        if (cls == null || !StringComparer.OrdinalIgnoreCase.Equals(bag?.GetValue("TargetFolderPath") as string, Path))
            throw new IOException("资源管理器导航项的目标不匹配。");
        cls.SetValue(Pinned, visible ? 1 : 0);
        const uint MkDir = 8, RmDir = 16, UpdateDir = 0x1000, IdListFlushNoWait = 0x2000;
        if (SHParseDisplayName("::" + NamespaceId.ToString("B"), IntPtr.Zero, out var item, 0, out _) == 0)
        {
            SHChangeNotify(visible ? MkDir : RmDir, IdListFlushNoWait, item, IntPtr.Zero);
            Marshal.FreeCoTaskMem(item);
        }
        if (SHGetSpecialFolderLocation(IntPtr.Zero, 0, out var desktop) == 0)
        {
            SHChangeNotify(UpdateDir, IdListFlushNoWait, desktop, IntPtr.Zero);
            Marshal.FreeCoTaskMem(desktop);
        }
    }

    internal static void Unregister(string root)
    {
        var id = IdFor(root);
        var info = StorageProviderSyncRootManager.GetSyncRootInformationForId(id);
        if (StringComparer.OrdinalIgnoreCase.Equals(info.Path?.Path, root))
            StorageProviderSyncRootManager.Unregister(id);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bind, out IntPtr result, uint flags, out uint attrs);

    [DllImport("shell32.dll")]
    private static extern int SHGetSpecialFolderLocation(IntPtr hwnd, int folder, out IntPtr pidl);

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);
}
