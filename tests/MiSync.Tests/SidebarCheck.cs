using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using Windows.Storage.Provider;

namespace MiSync.Tests;

/// <summary>Read-only check of the current client's navigation item. Never lists the user's files.</summary>
internal static class SidebarCheck
{
    public static void Run()
    {
        const string provider = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\SyncRootManager\";
        const string desktop = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\";
        int visible = 0;
        foreach (var root in StorageProviderSyncRootManager.GetCurrentSyncRoots())
        {
            if (!root.Id.StartsWith("MiSync!", StringComparison.OrdinalIgnoreCase)) continue;
            using var info = Registry.LocalMachine.OpenSubKey(provider + root.Id);
            if (!Guid.TryParse(info?.GetValue("NamespaceCLSID") as string, out var id)) continue;
            using var cls = Registry.CurrentUser.OpenSubKey(@"Software\Classes\CLSID\" + id.ToString("B"));
            if (cls?.GetValue("System.IsPinnedToNameSpaceTree") is not 1) continue;
            using var entry = Registry.CurrentUser.OpenSubKey(desktop + id.ToString("B"));
            if (entry == null) throw new InvalidOperationException("Missing Explorer namespace item.");
            var path = root.Path.Path;
            VerifyTarget("shell:::" + id.ToString("B"), path);
            visible++;
        }
        if (visible == 0) throw new InvalidOperationException("No connected MiSync sidebar folder.");
        Console.WriteLine($"Verified {visible} MiSync sidebar target(s) against Windows Cloud Files.");
    }

    public static void VerifyTarget(string shellPath, string expected)
    {
        Marshal.ThrowExceptionForHR(SHParseDisplayName(shellPath, IntPtr.Zero, out var item, 0, out _));
        try
        {
            var buffer = new StringBuilder(32768);
            if (!SHGetPathFromIDListEx(item, buffer, (uint)buffer.Capacity, 0) ||
                !StringComparer.OrdinalIgnoreCase.Equals(buffer.ToString(), expected))
                throw new InvalidOperationException("The shell address did not resolve to the registered sync root.");
        }
        finally { Marshal.FreeCoTaskMem(item); }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int SHParseDisplayName(string name, IntPtr bind, out IntPtr result, uint flags, out uint attrs);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool SHGetPathFromIDListEx(IntPtr item, StringBuilder path, uint length, uint flags);
}
