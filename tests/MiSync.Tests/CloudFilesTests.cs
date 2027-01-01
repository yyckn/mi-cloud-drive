using Microsoft.Win32;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MiSync.Core.Cloud;
using MiSync.Core.Mount;

namespace MiSync.Tests;

/// <summary>Opt-in Windows integration test. Only the remote file store is simulated.</summary>
internal static class CloudFilesTests
{
    [System.Runtime.InteropServices.DllImport("kernel32.dll", CharSet = System.Runtime.InteropServices.CharSet.Unicode)]
    private static extern uint GetCompressedFileSizeW(string path, out uint high);

    public static async Task RunAsync()
    {
        await CancelQueuedHydrationsAsync();
        var root = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            $"MiSync-CfTest-{Guid.NewGuid():N}")).FullName;
        var cloud = new MemoryDrive();
        var folder = new DriveItem("folder", "测试目录", true, 0, null, DateTimeOffset.UtcNow);
        var directory = Path.Combine(root, folder.Name);
        var path = Path.Combine(directory, cloud.Item.Name);
        var local = Path.Combine(directory, "local.bin");
        CloudConnection Open() => new(root, cloud, id => id == cloud.Item.Id ? cloud.Item : null, Console.WriteLine);
        var letters = Environment.GetLogicalDrives();
        string classKey, namespaceKey, guid;
        try
        {
            using (var connection = Open())
            {
                connection.Connect();
                Placeholders.Create(root, folder);
                Placeholders.Create(directory, cloud.Item);
                Require(Placeholders.Inspect(directory) is { IsPlaceholder: true, Identity: "folder" },
                    "Missing directory placeholder.");
                Require(Placeholders.Inspect(path) is { IsInSync: true, IsPartial: true, Identity: "file" },
                    "Initial placeholder state is invalid.");
                var mount = connection.Sidebar;
                Require(Windows.Storage.Provider.StorageProviderSyncRootManager.GetCurrentSyncRoots()
                    .Any(info => info.Id == mount.RootId && info.Path.Path == root), "Sync root not enumerated by Windows.");
                string mounted = Path.Combine(mount.Path, folder.Name, cloud.Item.Name);
                Require(File.Exists(mounted), "The test file is missing on the drive.");
                Require(mount.Path == root && Environment.GetLogicalDrives().SequenceEqual(letters),
                    "The sidebar must point directly at the local folder without a new drive.");
                guid = mount.NamespaceId.ToString("B");
                classKey = @"Software\Classes\CLSID\" + guid;
                namespaceKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace\" + guid;
                using (var entry = Registry.CurrentUser.OpenSubKey(namespaceKey))
                using (var cls = Registry.CurrentUser.OpenSubKey(classKey))
                using (var bag = cls?.OpenSubKey(@"Instance\InitPropertyBag"))
                {
                    Require(entry != null && cls?.GetValue("System.IsPinnedToNameSpaceTree") is 1,
                        "The shell folder was not pinned to the Explorer sidebar.");
                    Require(bag?.GetValue("TargetFolderPath") as string == root, "Shell folder target is wrong.");
                }
                string label = await ShellAsync(mount.ShellPath,
                    "$folder = (New-Object -ComObject Shell.Application).NameSpace($env:MISYNC_TEST_PATH); " +
                    "if (!$folder -or !$folder.ParseName('测试目录')) { throw 'The Explorer folder was not resolved.' }; " +
                    "$folder.Title");
                Console.WriteLine($"Explorer sidebar: {label}");
                Require(cloud.Downloads == 0, "Metadata operations downloaded a file.");
                await ReadAsync(mounted, cloud);
                Require(Placeholders.Inspect(path) is { IsInSync: true, IsPartial: false },
                    "Downloaded file is not hydrated.");
                await ReadAsync(mounted, cloud);
                Require(cloud.Downloads == 1, "The local cache was not reused.");
                Require(label.Contains("小米云盘"), "Explorer did not resolve the expected label.");
            }

            using (var cls = Registry.CurrentUser.OpenSubKey(classKey))
                Require(cls?.GetValue("System.IsPinnedToNameSpaceTree") is 0, "Sidebar was left visible after disconnect.");
            await CheckPreviousCacheAsync(root, folder.Name, cloud);
            using (var wrong = new CloudConnection(root, new MemoryDrive("different"), _ => null, Console.WriteLine))
            {
                try
                {
                    wrong.Connect();
                    throw new InvalidOperationException("A different account took over the existing sync root.");
                }
                catch (IOException) { }
            }

            using (var connection = Open())
            {
                connection.Connect();
                using (var cls = Registry.CurrentUser.OpenSubKey(classKey))
                    Require(cls?.GetValue("System.IsPinnedToNameSpaceTree") is 1, "Sidebar was not restored.");
                cloud.Data = "updated file after reconnect"u8.ToArray();
                Placeholders.Refresh(path, cloud.Item);
                Require(Placeholders.Inspect(path) is { IsPartial: true, IsInSync: true }
                    && cloud.Downloads == 1, "Refresh unexpectedly downloaded the file.");
                await ReadAsync(path, cloud);
                Require(cloud.Downloads == 2, "Refresh did not retrieve the new content.");
                cloud.Data = RandomNumberGenerator.GetBytes(1024 * 1024 + 7);
                Placeholders.Refresh(path, cloud.Item);
                await ReadAsync(path, cloud);
                uint before = GetCompressedFileSizeW(path, out _);
                await ShellAsync(path, "attrib.exe +U -P $env:MISYNC_TEST_PATH");
                Require(Placeholders.Inspect(path).ReleaseRequested, "Missing unpin request");
                try
                {
                    Placeholders.Release(path, cloud.Item with { Sha1 = new string('0', 40) }, default);
                    throw new InvalidOperationException("Eviction ignored a content mismatch");
                }
                catch (IOException) { }
                Require(!Placeholders.Inspect(path).IsPartial, "Mismatched data discarded");
                Placeholders.Release(path, cloud.Item, default);
                uint after = GetCompressedFileSizeW(path, out _);
                Require(before >= cloud.Data.Length && before != uint.MaxValue && after == 0, $"Allocation {before} -> {after}");
                Console.WriteLine($"PASS disk allocation {before} -> {after} bytes, hash mismatch protected");
                await ReadAsync(path, cloud);
                await File.WriteAllBytesAsync(local, cloud.Data);
                var uploaded = cloud.Item with { Name = "local.bin", Id = "local" };
                Placeholders.MarkUploaded(local, uploaded);
                Require(Placeholders.Inspect(local) is { IsInSync: true, IsPartial: false, Identity: "local" },
                    "MarkUploaded did not convert a new local file.");
                await File.AppendAllTextAsync(local, "more");
                await ShellAsync(local, "attrib.exe +U -P $env:MISYNC_TEST_PATH");
                try
                {
                    Placeholders.Release(local, uploaded, default);
                    throw new InvalidOperationException("Eviction discarded unsynced edits");
                }
                catch (IOException) { }
                Require(!Placeholders.Inspect(local).IsInSync, "Local modification did not invalidate sync.");
                try
                {
                    Placeholders.Refresh(local, uploaded);
                    throw new InvalidOperationException("Refresh discarded a local edit.");
                }
                catch (IOException) { }
                var updated = await File.ReadAllBytesAsync(local);
                Require(updated.AsSpan().EndsWith("more"u8), "Failed refresh damaged the new local content.");
                Placeholders.MarkUploaded(local, uploaded with
                {
                    Size = updated.Length, Sha1 = Convert.ToHexString(SHA1.HashData(updated))
                });
                Require(Placeholders.Inspect(local).IsInSync, "MarkUploaded did not resync a local edit.");
            }
        }
        finally
        {
            CloudConnection.Unregister(root);
            // Remove only this test's two files and its empty directories.
            File.Delete(path);
            File.Delete(local);
            if (Directory.Exists(directory)) Directory.Delete(directory);
            Directory.Delete(root);
        }
    }

    private static async Task CancelQueuedHydrationsAsync()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var root = Directory.CreateDirectory(Path.Combine(home, $"MiSync-CancelTest-{Guid.NewGuid():N}")).FullName;
        var cloud = new MemoryDrive { BlockTransfers = true };
        var template = cloud.Item;
        var files = Enumerable.Range(0, 6).Select(i => template with { Name = $"read-{i}.bin", Id = $"f{i}" }).ToList();
        CloudConnection Open() => new(root, cloud, id => files.SingleOrDefault(x => x.Id == id), _ => { });
        try
        {
            using var connection = Open();
            connection.Connect();
            Require(Placeholders.CreateFiles(root, files).All(hr => hr >= 0), "Create hydration test files");
            int Partial() => files.Count(x => Placeholders.Inspect(Path.Combine(root, x.Name)).IsPartial);
            Require(Partial() == files.Count, "Batch was not initially online only");
            var clients = files.Select(item => ShellAsync(Path.Combine(root, item.Name),
                "try { $null = [IO.File]::ReadAllBytes($env:MISYNC_TEST_PATH); 'unexpected' } catch { 'cancelled' }")).ToArray();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            try
            {
                while (connection.PendingHydrations < files.Count || Volatile.Read(ref cloud.Downloads) < 3)
                    await Task.Delay(20, timeout.Token);
                Require(cloud.Downloads == 3, $"Hydration concurrency exceeded the worker cap: {cloud.Downloads}");
            }
            finally
            {
                var elapsed = Stopwatch.StartNew();
                connection.Dispose();
                Console.WriteLine($"Disconnect took {elapsed.ElapsedMilliseconds}ms; outstanding={connection.PendingHydrations}");
            }
            var results = await Task.WhenAll(clients);
            while (connection.PendingHydrations > 0) await Task.Delay(20, timeout.Token);
            int disconnected = Partial();
            cloud.BlockTransfers = false;
            using var resumed = Open();
            resumed.Connect();
            Console.WriteLine($"Shutdown: reads={string.Join(",", results)}, downloads={cloud.Downloads}, " +
                $"partial offline={disconnected} resumed={Partial()} allocation={GetCompressedFileSizeW(Path.Combine(root, files[0].Name), out _)}");
            Require(results.All(x => x == "cancelled") && cloud.Downloads == 3 && Partial() == files.Count,
                "Shutdown left queued requests or unverified content");
            await ReadAsync(Path.Combine(root, files[0].Name), cloud);
            Console.WriteLine("PASS 6 simultaneous reads, 3-slot limit, cancellation, drain and reconnect");
        }
        finally
        {
            CloudConnection.Unregister(root);
            foreach (var item in files) File.Delete(Path.Combine(root, item.Name));
            Directory.Delete(root);
        }
    }

    private static async Task CheckPreviousCacheAsync(string oldRoot, string folder, MemoryDrive cloud)
    {
        var root = Directory.CreateDirectory(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            $"MiSync-CacheTest-{Guid.NewGuid():N}")).FullName;
        string file = Path.Combine(root, cloud.Item.Name);
        try
        {
            using var connection = new CloudConnection(root, cloud, _ => cloud.Item, Console.WriteLine, oldRoot,
                _ => Path.Combine(folder, cloud.Item.Name));
            connection.Connect();
            Placeholders.Create(root, cloud.Item);
            await ReadAsync(file, cloud);
            Require(cloud.Downloads == 1, "A matching hydrated file from the previous cache was downloaded again.");
            Require(Placeholders.Inspect(Path.Combine(oldRoot, folder, cloud.Item.Name)).IsInSync,
                "The previous cache was modified.");
        }
        finally
        {
            CloudConnection.Unregister(root);
            File.Delete(file);
            Directory.Delete(root);
        }
    }

    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    private static async Task ReadAsync(string path, MemoryDrive cloud)
    {
        var hash = await ShellAsync(path, "[BitConverter]::ToString([Security.Cryptography.SHA1]::Create()" +
            ".ComputeHash([IO.File]::ReadAllBytes($env:MISYNC_TEST_PATH))).Replace('-', '')");
        Require(hash == cloud.Item.Sha1, "File read through the Windows filesystem returned wrong content.");
    }

    internal static async Task<string> ShellAsync(string path, string command)
    {
        var options = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory,
            @"WindowsPowerShell\v1.0\powershell.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            ArgumentList = { "-NoProfile", "-STA", "-NonInteractive", "-WindowStyle", "Hidden", "-Command",
                "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=[Text.Encoding]::UTF8; " + command }
        };
        options.Environment["MISYNC_TEST_PATH"] = path;
        using var process = Process.Start(options)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try { await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); }
        catch (TimeoutException)
        {
            if (!process.HasExited) process.Kill();
            throw;
        }
        Require(process.ExitCode == 0, await error);
        return (await output).Trim();
    }

    private sealed class MemoryDrive(string accountId = "isolated-test") : ICloudDrive
    {
        public string AccountId => accountId;
        public byte[] Data = RandomNumberGenerator.GetBytes(1024 * 1024 + 7);
        public int Downloads;
        public bool BlockTransfers;
        public DriveItem Item => new("file", "测试文件.bin", false, Data.Length,
            Convert.ToHexString(SHA1.HashData(Data)), DateTimeOffset.UtcNow);

        public async Task DownloadAsync(DriveItem item, Stream destination, CancellationToken ct)
        {
            Interlocked.Increment(ref Downloads);
            if (BlockTransfers) await Task.Delay(Timeout.Infinite, ct);
            await destination.WriteAsync(Data, ct);
        }

        public Task<IReadOnlyList<DriveItem>> ListAsync(string parentId, CancellationToken ct) => throw new NotSupportedException();
        public Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken ct) => throw new NotSupportedException();
        public Task<DriveItem> UploadAsync(string parentId, string name, string filePath, DriveItem? existing,
            CancellationToken ct) => throw new NotSupportedException();
    }
}
