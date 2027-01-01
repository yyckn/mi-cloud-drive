using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Channels;
using MiSync.Core.Cloud;
using MiSync.Core.Mount;
using MiSync.Core.Sync;

namespace MiSync.Tests;

internal static class MountedDriveTests
{
    private const string Remote = "云端.bin", NewFile = "本地.bin", DirectoryName = "新建目录", Child = "child.bin";

    public static async Task RunAsync()
    {
        string home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            $"MiSync-MountTest-{Guid.NewGuid():N}");
        Require(!Directory.Exists(home), "Unexpected test directory collision.");
        Directory.CreateDirectory(home);
        var cloud = new Store();
        await TestLocationAsync(home);
        await MoveAsync(home);
        await AmbiguousChangesAsync(home);
        cloud.Write("0", Remote, "original");
        string? root = null;
        Guid sidebar;
        try
        {
            using (var drive = new MountedDrive(home, cloud, Console.WriteLine))
            {
                root = drive.Root;
                drive.Connect();
                sidebar = drive.NamespaceId;
                Require(drive.PathInExplorer == root, "Sidebar should use the actual cloud folder.");
                var first = await drive.SyncAsync();
                Check(first);
                string path = Path.Combine(drive.PathInExplorer, Remote);
                Require(File.Exists(path) && Placeholders.Inspect(path).IsPartial && cloud.Downloads == 0,
                    "First index must discover the file without reading it.");
                await ReadFromExplorerAsync(path, "original");
                Require(cloud.Downloads == 1 && !Placeholders.Inspect(path).IsPartial, "On-demand read failed.");
                cloud.Write("0", Remote, "after remote edit");
                Check(await drive.SyncAsync());
                Require(Placeholders.Inspect(path).IsPartial && cloud.Downloads == 1, "Refresh downloaded content.");
            }

            using (var drive = new MountedDrive(home, cloud, Console.WriteLine))
            {
                drive.Connect();
                Require(drive.Root == root && drive.NamespaceId == sidebar, "Reconnect changed the folder or sidebar ID.");
                string path = Path.Combine(drive.PathInExplorer, Remote);
                // Reconnect must be usable with the persisted catalog before a new listing finishes.
                await ReadFromExplorerAsync(path, "after remote edit");
                Require(cloud.Downloads == 2, "The persisted catalog did not hydrate a cloud edit.");
                await WatchAsync(drive, cloud);
            }
        }
        finally
        {
            if (root != null && Directory.Exists(root))
            {
                CloudConnection.Unregister(root);
                File.Delete(Path.Combine(root, Remote));
                File.Delete(Path.Combine(root, NewFile));
                if (Directory.Exists(Path.Combine(root, DirectoryName))) File.Delete(Path.Combine(root, DirectoryName, Child));
                string nested = Path.Combine(root, DirectoryName);
                if (Directory.Exists(nested)) Directory.Delete(nested);
                Directory.Delete(root);
                var account = Path.GetDirectoryName(root)!;
                File.Delete(Path.Combine(account, "catalog.json"));
                Directory.Delete(account);
            }
            var drives = Path.Combine(home, "Drives");
            if (Directory.Exists(drives)) Directory.Delete(drives);
            Directory.Delete(home);
        }
    }

    private static async Task AmbiguousChangesAsync(string home)
    {
        string sandbox = Directory.CreateDirectory(Path.Combine(home, "ambiguous")).FullName;
        var store = new Store();
        var first = store.Write("0", Remote, "same content");
        store.Write("0", Child, "other");
        var destination = await store.CreateFolderAsync("0", "target", default);
        using var drive = new MountedDrive(sandbox, store, Console.WriteLine);
        drive.Connect();
        try
        {
            var changes = (IDeleteEvents)drive;
            Check(await drive.SyncAsync());
            string oldPath = Path.Combine(drive.Root, Remote);
            string otherPath = Path.Combine(drive.Root, Child);
            Require(Placeholders.Inspect(oldPath).Identity == first.Id, "Initial batch identity");
            File.Delete(oldPath);
            changes.OnRemoved(Remote);
            changes.OnWatcherReset(); // A missing Created after a watcher error is NOT a confirmed delete.
            Check(await drive.SyncAsync());
            Require(File.Exists(oldPath) && store.Recycled == 0, "Watcher overflow recycled a file");

            var renamed = Path.Combine("target", "other.bin");
            File.Move(oldPath, Path.Combine(drive.Root, renamed));
            changes.OnRemoved(Remote);
            changes.OnRestored(renamed);
            var orphans = await drive.SyncAsync();
            Require(orphans.Issues.Count == 1 && orphans.Issues[0].RetryIdentity == null &&
                store.Recycled == 0 && store.Uploads == 0 && File.Exists(oldPath),
                "Rename of a partial placeholder removed the original");
            drive.RetryIssues(orphans.Issues);
            Require((await drive.SyncAsync()).Issues.Count == 1 && store.Uploads == 0,
                "Retry uploaded an incomplete file");
            File.Delete(Path.Combine(drive.Root, renamed));

            // Even if a pass runs between the two notifications, do not recycle
            // the only copy of an online-only file.
            File.Move(oldPath, Path.Combine(drive.Root, renamed));
            changes.OnRestored(renamed);
            Require((await drive.SyncAsync([renamed])).Issues.Count == 1, "Missing orphan");
            changes.OnRemoved(Remote);
            Check(await drive.SyncAsync([Remote]));
            Require(store.Recycled == 0 && File.Exists(oldPath), "Late source delete recycled orphan");
            File.Delete(Path.Combine(drive.Root, renamed));

            // A server-side restore of the same ID makes a partial placeholder usable
            // again without any upload. Never equate a new ID with the original.
            store.Hide("0", Remote);
            var gone = await drive.SyncAsync();
            Require(gone.Issues.Count == 1 && !gone.Issues[0].CanRetryUpload, "Offered partial re-upload");
            store.Restore("0", first with { Id = "different" });
            Require((await drive.SyncAsync()).Issues.Count == 1 && Placeholders.Inspect(oldPath).Identity == first.Id,
                "A different cloud file replaced the placeholder");
            store.Restore("0", first);
            Check(await drive.SyncAsync());
            await ReadFromExplorerAsync(oldPath, "same content");
            Require(store.Uploads == 0 && store.Recycled == 0, "Restore triggered a mutation");
            Console.WriteLine("PASS split-event orphan, different-ID protection and same-ID restore");

            var moved = Path.Combine("target", Child);
            File.Move(otherPath, Path.Combine(drive.Root, moved));
            changes.OnRestored(moved); // Reverse order must be paired before recycling.
            changes.OnRemoved(Child);
            Check(await drive.SyncAsync());
            Require(store.Recycled == 1 && store.Uploads == 1 && store.Read(destination.Id, Child) == "other",
                "Reverse order move lost content");
            Console.WriteLine("PASS watcher overflow, partial orphan, renamed destination and reverse event order");

            // A local file appears in the middle of the batch after directory enumeration.
            string conflictPath = Path.Combine(drive.Root, "conflict.bin");
            File.WriteAllText(conflictPath, "never overwrite");
            var files = new List<DriveItem>
            {
                first with { Id = "before", Name = "before.bin" },
                first with { Id = "existing", Name = "conflict.bin" },
                first with { Id = "after", Name = "尾部.bin" }
            };
            var hr = Placeholders.CreateFiles(drive.Root, files);
            Require(hr[0] >= 0 && hr[1] < 0 && hr[2] >= 0 &&
                Placeholders.Inspect(Path.Combine(drive.Root, "before.bin")).Identity == "before" &&
                Placeholders.Inspect(Path.Combine(drive.Root, "尾部.bin")).Identity == "after" &&
                File.ReadAllText(conflictPath) == "never overwrite" && !Placeholders.Inspect(conflictPath).IsPlaceholder,
                "Batch overwrote a local file, stopped early or mismatched results");
            try
            {
                Placeholders.CreateFiles(drive.Root, [first with { Name = @"..\outside.bin" }]);
                throw new Exception("Native batch accepted an unsafe name");
            }
            catch (InvalidDataException) { }
            Console.WriteLine("PASS Cloud Files batch preserves concurrent local creation and rejects invalid names");
        }
        finally
        {
            drive.Dispose();
            CloudConnection.Unregister(drive.Root);
            Directory.Delete(sandbox, true);
        }
    }

    private static async Task MoveAsync(string home)
    {
        string sandbox = Directory.CreateDirectory(Path.Combine(home, "moves")).FullName;
        var store = new Store();
        var a = await store.CreateFolderAsync("0", "A", default);
        var b = await store.CreateFolderAsync("0", "B", default);
        store.Write(a.Id, Remote, "online");
        store.Write(a.Id, Child, "cached");
        store.Write(a.Id, "failure.txt", "keep");
        store.Write(a.Id, "conflict.txt", "original");
        store.Write(a.Id, "retry.txt", "recover");
        using var drive = new MountedDrive(sandbox, store, Console.WriteLine);
        drive.Connect();
        Check(await drive.SyncAsync());
        string original = Path.Combine(drive.Root, "A", "retry.txt");
        string moved = Path.Combine(drive.Root, "B", "retry.txt");
        await ReadFromExplorerAsync(original, "recover");
        File.Move(original, moved); // Simulate a move missed by a previous client.
        var stale = await drive.SyncAsync();
        Require(stale.Issues.Count == 1 && store.Uploads == 0, "Orphan was silently uploaded");
        drive.RetryIssues(stale.Issues);
        Check(await drive.SyncAsync());
        Check(await drive.SyncAsync());
        Require(store.Uploads == 1 && store.Recycled == 0 && store.Read(a.Id, "retry.txt") == "recover" &&
            store.Read(b.Id, "retry.txt") == "recover" && Placeholders.Inspect(moved).IsInSync,
            "Explicit retry must restore destination once without recycling original");
        Console.WriteLine("PASS explicit retry restores missed move and preserves old copy");
        var reports = Channel.CreateUnbounded<SyncResult>();
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var runner = new SyncRunner(drive, drive.Root);
        var running = runner.RunAsync(new Progress<SyncProgress>(),
            new Reporter(result => reports.Writer.TryWrite(result)), new Progress<string>(), stop.Token);
        try
        {
            Check(await reports.Reader.ReadAsync(stop.Token));
            foreach (var name in new[] { Child, Remote })
            {
                string source = Path.Combine(drive.Root, "A", name);
                string target = Path.Combine(drive.Root, "B", name);
                if (name == Child) await ReadFromExplorerAsync(source, "cached");
                else Require(Placeholders.Inspect(source).IsPartial, "Expected online-only source");
                File.Move(source, target);
                do { Check(await reports.Reader.ReadAsync(stop.Token)); }
                while (Volatile.Read(ref store.Recycled) < (name == Child ? 1 : 2));
                Check(await drive.SyncAsync());
                Require(!File.Exists(source) && Placeholders.Inspect(target).IsInSync &&
                    store.Read(b.Id, name) == (name == Child ? "cached" : "online") &&
                    !(await store.ListAsync(a.Id, default)).Any(x => x.Name == name), "Move did not persist");
            }
            Console.WriteLine("PASS watcher moves cached and online-only files between folders");
            store.FailUploads = true;
            File.Move(Path.Combine(drive.Root, "A", "failure.txt"), Path.Combine(drive.Root, "B", "failure.txt"));
            while (!(await reports.Reader.ReadAsync(stop.Token)).Issues.Any(x => x.Message == "Injected upload failure")) { }
            Require(store.Recycled == 2 && store.Read(a.Id, "failure.txt") == "keep", "Failed upload lost source");
            store.Write(b.Id, "conflict.txt", "other");
            File.Move(Path.Combine(drive.Root, "A", "conflict.txt"), Path.Combine(drive.Root, "B", "conflict.txt"));
            while (!(await reports.Reader.ReadAsync(stop.Token)).Issues.Any(x => x.RelativePath == Path.Combine("B", "conflict.txt"))) { }
            Require(store.Recycled == 2 && store.Read(a.Id, "conflict.txt") == "original" &&
                store.Read(b.Id, "conflict.txt") == "other", "Move overwrote conflicting file");
            Console.WriteLine("PASS move retains originals on upload failure and destination conflict");
        }
        finally
        {
            stop.Cancel();
            try { await running; } catch (OperationCanceledException) { }
            drive.Dispose();
            CloudConnection.Unregister(drive.Root);
            Directory.Delete(sandbox, true);
        }
    }

    private static async Task TestLocationAsync(string home)
    {
        var store = new Store();
        var location = new SyncLocation(store.AccountId, home);
        var other = new SyncLocation("../another", home);
        var alternate = Directory.CreateDirectory(Path.Combine(home, "alternate")).FullName;
        var marker = Path.Combine(home, "unrelated.txt");
        File.WriteAllText(marker, "outside sync");
        store.Write("0", Remote, "cached");
        void Reject(string path)
        {
            try { location.Validate(path); }
            catch (IOException) { return; }
            throw new Exception("Unexpectedly accepted " + path);
        }
        try
        {
            Require(other.Root(home) != location.Root(home), "account isolation");
            Reject(Path.Combine(home, "absent"));
            Reject(@"\\server\share");
            Directory.CreateDirectory(location.Root(home));
            string file = Path.Combine(location.Root(home), "private.txt");
            File.WriteAllText(file, "unrelated");
            Reject(home);
            File.Delete(file);
            string? previous = null;
            foreach (string parent in new[] { home, alternate, home })
            {
                location.Validate(parent);
                using var mount = new MountedDrive(SyncLocation.Home(parent), store, Console.WriteLine, previous);
                Require(location.Root(parent) == mount.Root, "Preview must match real folder");
                mount.Connect();
                Reject(mount.Root);
                location.Save(parent);
                Require(new SyncLocation(store.AccountId, home).Load() == parent &&
                    other.Load() == SyncLocation.DefaultParent, "Settings leaked between accounts");
                Check(await mount.SyncAsync());
                await ReadFromExplorerAsync(Path.Combine(mount.Root, Remote), "cached");
                Require(store.Uploads == 0 && store.Downloads == 1, "Unexpected upload or redundant download");
                previous = SyncLocation.Home(parent);
            }
            Console.WriteLine("PASS folder switching, account isolation, cache reuse, nested and unrelated folder protection");
        }
        finally
        {
            foreach (string parent in new[] { home, alternate })
            {
                if (Directory.Exists(location.Root(parent))) CloudConnection.Unregister(location.Root(parent));
                if (Directory.Exists(SyncLocation.Home(parent))) Directory.Delete(SyncLocation.Home(parent), true);
            }
            Directory.Delete(alternate);
            File.Delete(marker);
            if (Directory.Exists(Path.Combine(home, "Locations"))) Directory.Delete(Path.Combine(home, "Locations"), true);
        }
    }

    private static async Task WatchAsync(MountedDrive drive, Store cloud)
    {
        var runner = new SyncRunner(drive, drive.Root);
        var reports = Channel.CreateUnbounded<SyncResult>();
        using var stop = new CancellationTokenSource();
        var running = runner.RunAsync(new Progress<SyncProgress>(),
            new Reporter(result => reports.Writer.TryWrite(result)), new Progress<string>(), stop.Token);
        async Task WaitForUploadAsync()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            while (true)
            {
                var result = await reports.Reader.ReadAsync(timeout.Token);
                Check(result);
                if (result.ToCloud > 0) return;
            }
        }
        try
        {
            Check(await reports.Reader.ReadAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10)));
            string remote = Path.Combine(drive.PathInExplorer, Remote);
            await File.WriteAllTextAsync(remote, "edited locally");
            await WaitForUploadAsync();
            Require(cloud.Read("0", Remote) == "edited locally", "Editing a hydrated file did not upload.");

            string local = Path.Combine(drive.PathInExplorer, NewFile);
            await File.WriteAllTextAsync(local, "new file");
            await WaitForUploadAsync();
            Require(cloud.Read("0", NewFile) == "new file" && Placeholders.Inspect(local).IsInSync,
                "A new file did not upload or convert.");
            async Task ReleaseAsync(string file, string expected)
            {
                using var attrib = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "attrib.exe"))
                {
                    UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
                    Arguments = $"+U -P \"{file}\""
                })!;
                await attrib.WaitForExitAsync();
                Require(attrib.ExitCode == 0, "Windows rejected the unpin request");
                for (int i = 0; i < 50 && !Placeholders.Inspect(file).IsPartial; i++) await Task.Delay(100);
                Require(Placeholders.Inspect(file) is { IsPartial: true, IsInSync: true },
                    "Unpinned file is still resident.");
                await ReadFromExplorerAsync(file, expected);
                Check(await drive.SyncAsync());
                Require(!Placeholders.Inspect(file).IsPartial, "A later poll discarded a fresh download.");
            }
            await ReleaseAsync(remote, "edited locally");
            await ReleaseAsync(local, "new file");
            Console.WriteLine("PASS Windows unpin, eviction and on-demand reopen after upload");
            await File.WriteAllTextAsync(local, "new file updated");
            await WaitForUploadAsync();
            Require(cloud.Read("0", NewFile) == "new file updated", "Editing a converted file did not upload.");

            string dir = Directory.CreateDirectory(Path.Combine(drive.PathInExplorer, DirectoryName)).FullName;
            await File.WriteAllTextAsync(Path.Combine(dir, Child), "nested");
            await WaitForUploadAsync();
            Require(cloud.Read(cloud.Folder(DirectoryName), Child) == "nested" && cloud.Uploads == 4,
                "Nested creation failed or a file was transferred twice.");
            File.Delete(local);
            File.Delete(Path.Combine(dir, Child));
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            while (Volatile.Read(ref cloud.Recycled) < 2)
                Check(await reports.Reader.ReadAsync(timeout.Token));
            Check(await drive.SyncAsync());
            Require(!File.Exists(local) && !File.Exists(Path.Combine(dir, Child)) && cloud.Recycled == 2,
                "Deleted files reappeared after reconciliation");
            cloud.Write("0", NewFile, "online only");
            Check(await drive.SyncAsync());
            await Task.Delay(650);
            Require(Placeholders.Inspect(local).IsPartial, "Test expected an online-only file");
            File.Delete(local);
            while (Volatile.Read(ref cloud.Recycled) < 3) Check(await reports.Reader.ReadAsync(timeout.Token));
            Check(await drive.SyncAsync());
            Require(!File.Exists(local) && cloud.Uploads == 4, "Placeholder reappeared or was uploaded");
            Console.WriteLine("PASS watcher soft deletes uploaded, nested and online-only files");

        }
        finally
        {
            stop.Cancel();
            try { await running.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        string remotePath = Path.Combine(drive.Root, Remote);
        File.Delete(remotePath);
        Check(await drive.SyncAsync());
        Require(File.Exists(remotePath) && cloud.Recycled == 3, "Missing file alone caused cloud deletion");
        ((IDeleteEvents)drive).OnRemoved(Remote);
        File.Delete(remotePath);
        cloud.Write("0", Remote, "changed before delete");
        await Task.Delay(400);
        Require((await drive.SyncAsync()).Issues.Count > 0 && cloud.Recycled == 3, "Deleted changed cloud file");
        Check(await drive.SyncAsync());
        await ReadFromExplorerAsync(remotePath, "changed before delete");
        Console.WriteLine("PASS missing file and remote version conflict protection");

        // Make both changes while the watcher is stopped so neither side can win a timing race.
        cloud.Write("0", Remote, "server version");
        string path = Path.Combine(drive.PathInExplorer, Remote);
        await File.WriteAllTextAsync(path, "local version");
        var conflict = await drive.SyncAsync();
        Require(conflict.Conflicts == 1 && conflict.ToCloud == 0 &&
            File.ReadAllText(path) == "local version" && cloud.Read("0", Remote) == "server version",
            "Diverging edits were not preserved.");
    }

    private static async Task ReadFromExplorerAsync(string path, string expected)
    {
        var text = await CloudFilesTests.ShellAsync(path, "[IO.File]::ReadAllText($env:MISYNC_TEST_PATH)");
        Require(text == expected, "Wrong content on the mounted drive.");
    }

    private static void Require(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException(message);
    }

    private static void Check(SyncResult result) =>
        Require(result.Issues.Count == 0, string.Join(Environment.NewLine, result.Issues));

    private sealed class Reporter(Action<SyncResult> action) : IProgress<SyncResult>
    {
        public void Report(SyncResult value) => action(value);
    }

    private sealed class Store : ICloudDrive, IFileRecycler
    {
        private readonly Dictionary<(string Parent, string Name), DriveItem> files = [];
        private readonly Dictionary<string, string> text = [];
        public string AccountId => "test-mount-only";
        public int Uploads, Downloads, Recycled;
        public volatile bool FailUploads;
        public Task RecycleAsync(string parent, DriveItem expected, Func<bool> stillMissing, CancellationToken ct)
        {
            Require(stillMissing() && files[(parent, expected.Name)] == expected && !expected.IsFolder,
                "Deletion failed local or remote version check");
            files.Remove((parent, expected.Name));
            Interlocked.Increment(ref Recycled);
            return Task.CompletedTask;
        }
        public void Hide(string parent, string name) => files.Remove((parent, name));
        public void Restore(string parent, DriveItem item) => files[(parent, item.Name)] = item;
        public string Folder(string name) => files[("0", name)].Id;
        public string Read(string parent, string name) => text[files[(parent, name)].Id];
        public DriveItem Write(string parent, string name, string value)
        {
            var id = files.GetValueOrDefault((parent, name))?.Id ?? Guid.NewGuid().ToString("N");
            var bytes = Encoding.UTF8.GetBytes(value);
            text[id] = value;
            return files[(parent, name)] = new(id, name, false, bytes.Length,
                Convert.ToHexStringLower(SHA1.HashData(bytes)), DateTimeOffset.UtcNow);
        }

        public Task<IReadOnlyList<DriveItem>> ListAsync(string parentId, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<DriveItem>>(files.Where(p => p.Key.Parent == parentId).Select(p => p.Value).ToArray());

        public Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken ct)
        {
            var item = new DriveItem(Guid.NewGuid().ToString("N"), name, true, 0, null, DateTimeOffset.UtcNow);
            files.Add((parentId, name), item);
            return Task.FromResult(item);
        }

        public async Task<DriveItem> UploadAsync(string parentId, string name, string filePath, DriveItem? existing,
            CancellationToken ct)
        {
            Require(existing == files.GetValueOrDefault((parentId, name)), "Wrong upload revision.");
            if (FailUploads) throw new IOException("Injected upload failure");
            Uploads++;
            return Write(parentId, name, await File.ReadAllTextAsync(filePath, ct));
        }

        public async Task DownloadAsync(DriveItem item, Stream destination, CancellationToken ct)
        {
            Interlocked.Increment(ref Downloads);
            await destination.WriteAsync(Encoding.UTF8.GetBytes(text[item.Id]), ct);
        }
    }
}
