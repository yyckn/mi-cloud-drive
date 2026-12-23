using System;
using System.IO;

namespace MiSync;

// The installer supplies the shortcut with the correct executable, arguments and icon.
internal sealed class StartupShortcut(string template, string folder, string home)
{
    private readonly string marker = Path.Combine(home, "startup.initialized");
    private readonly string link = Path.Combine(folder, "小米云盘PC.lnk");

    internal static StartupShortcut CurrentUser() => new(
        Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "MiCloudDrive-Startup.lnk"),
        Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.DoNotVerify),
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "MiSync"));

    internal bool Enabled => File.Exists(link);

    internal void Initialize()
    {
        // After the first launch, respect removal by the user and retain the setting across upgrades.
        if (!File.Exists(marker)) SetEnabled(true);
    }

    internal void SetEnabled(bool enabled)
    {
        if (string.IsNullOrEmpty(folder) || !File.Exists(template))
            throw new IOException("找不到启动快捷方式。");
        Directory.CreateDirectory(home);
        if (enabled && !Enabled)
        {
            Directory.CreateDirectory(folder);
            File.Copy(template, link);
        }
        if (!File.Exists(marker)) File.WriteAllText(marker, "1");
        if (!enabled && Enabled) File.Delete(link);
    }
}
