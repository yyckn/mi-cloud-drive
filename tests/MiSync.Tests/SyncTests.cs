using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using MiSync.Core.Cloud;
using MiSync.Core.Sync;

namespace MiSync.Tests;

internal static class SyncTests
{
    public static async Task RunAsync()
    {
        await RoundTripAsync();
        await ConflictsAsync();
        await DeletionsAsync();
        await InvalidPathsAsync();
        await InterruptedDownloadAsync();
        await ConcurrentLocalEditsAsync();
        await AccountIsolationAsync();
    }

    private static void Require(bool ok, string detail)
    {
        if (!ok) throw new InvalidOperationException(detail);
    }

    private static void Check(SyncResult result, int uploads, int downloads, int conflicts = 0)
    {
        Require(result.Issues.Count == 0, string.Join("\n", result.Issues));
        Require((result.ToCloud, result.ToLocal, result.Conflicts) == (uploads, downloads, conflicts),
            $"Expected {uploads} uploads, {downloads} downloads and {conflicts} conflicts, got {result}");
    }

    private static async Task RoundTripAsync()
    {
        using var pair = new Pair();
        var cloud = pair.Cloud;
        var engine = pair.Engine();
        Directory.CreateDirectory(pair.PathOf("文档"));
        Directory.CreateDirectory(pair.PathOf("空目录"));
        File.WriteAllText(pair.PathOf("文档/本地.txt"), "初稿");
        Check(await engine.SyncAsync(), 1, 0);
        string root = cloud.Folder("0", Pair.Name);
        string docs = cloud.Folder(root, "文档");
        Require(cloud.Read(docs, "本地.txt") == "初稿", "Nested upload failed.");
        _ = cloud.Folder(root, "空目录");

        string remote = await cloud.AddFolderAsync(root, "另一台电脑");
        cloud.Write(remote, "云端.txt", "远端");
        cloud.Write(root, "空文件", "");
        Check(await engine.SyncAsync(), 0, 2);
        Require(File.ReadAllText(pair.PathOf("另一台电脑/云端.txt")) == "远端" &&
            new FileInfo(pair.PathOf("空文件")).Length == 0, "Nested or empty download failed.");

        int transfers = cloud.Transfers;
        engine = pair.Engine();
        Check(await engine.SyncAsync(), 0, 0);
        Require(cloud.Transfers == transfers, "Repeated transfers after restarting.");

        // Deliberately preserve both file size and timestamp for a watcher-triggered write.
        string path = pair.PathOf("文档/本地.txt");
        var timestamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, "终稿");
        File.SetLastWriteTimeUtc(path, timestamp);
        cloud.Write(remote, "云端.txt", "云端更新");
        Check(await engine.SyncAsync(["文档/本地.txt", @"文档\本地.txt"]), 1, 0);
        Require(cloud.Read(docs, "本地.txt") == "终稿" &&
            File.ReadAllText(pair.PathOf("另一台电脑/云端.txt")) == "远端", "Incremental scope was ignored.");
        Check(await engine.SyncAsync(), 0, 1);
        Require(File.ReadAllText(pair.PathOf("另一台电脑/云端.txt")) == "云端更新", "Remote edit not applied.");
    }

    private static async Task ConflictsAsync()
    {
        using var pair = new Pair();
        string root = await pair.CreateRootAsync();
        string path = pair.PathOf("记录.txt");
        var engine = pair.Engine();
        for (int i = 1; i <= 2; i++)
        {
            string local = $"local-{i}", remote = $"remote-{i}";
            File.WriteAllText(path, local);
            pair.Cloud.Write(root, "记录.txt", remote);
            Check(await engine.SyncAsync(), 1, 1, 1);
            Require(File.ReadAllText(path) == remote && pair.Cloud.Read(root, "记录.txt") == remote,
                "Original name should retain cloud content on conflict.");
            var copy = Directory.EnumerateFiles(pair.Local).Single(p => File.ReadAllText(p) == local);
            Require(pair.Cloud.Read(root, Path.GetFileName(copy)) == local, "Conflict copy lost on cloud.");
            int transfers = pair.Cloud.Transfers;
            Check(await pair.Engine().SyncAsync(), 0, 0);
            Require(pair.Cloud.Transfers == transfers, "Conflicts should settle after one pass.");
        }
    }

    private static async Task DeletionsAsync()
    {
        using var pair = new Pair();
        string root = await pair.CreateRootAsync();
        var cloud = pair.Cloud;
        cloud.Write(root, "A", "a");
        cloud.Write(root, "B", "b");
        Check(await pair.Engine().SyncAsync(), 0, 2);
        File.Delete(pair.PathOf("A"));
        cloud.Remove(root, "B");
        Check(await pair.Engine().SyncAsync(), 0, 0);
        Require(!File.Exists(pair.PathOf("A")) && cloud.Read(root, "A") == "a" &&
            File.ReadAllText(pair.PathOf("B")) == "b" && !cloud.Contains(root, "B"), "Deletion propagated or reverted.");
        cloud.Write(root, "A", "a2");
        File.WriteAllText(pair.PathOf("B"), "b2");
        Check(await pair.Engine().SyncAsync(), 1, 1);
        Require(File.ReadAllText(pair.PathOf("A")) == "a2" && cloud.Read(root, "B") == "b2",
            "Editing a retained copy should resume sync.");
    }

    private static async Task InvalidPathsAsync()
    {
        var selection = new PathSelection();
        foreach (var invalid in new[] { "CON", "CoM¹.ext", "LPT0.txt", "CONOUT$.log", "conin$ .bak",
            @"safe\..\name", @"safe\NUL.ext", @"safe\\name", "AUX", "PRN.log", "a.", "name:stream" })
        {
            try { selection.Add(invalid); throw new InvalidOperationException("Accepted " + invalid); }
            catch (InvalidDataException) { }
        }
        Require(selection.Children.Count == 0, "Invalid suffix left a partially selected directory");
        selection.Add("资料/COM10.pdf");
        selection.Add(@"资料\com10.PDF");
        Require(selection.Children["资料"].Children.Count == 1, "Selection did not merge aliases");
        using var pair = new Pair();
        string root = await pair.CreateRootAsync();
        string outside = Directory.CreateDirectory(Path.Combine(pair.Base, "outside")).FullName;
        File.WriteAllText(Path.Combine(outside, "other.txt"), "private");
        string link = pair.PathOf("link");
        // A Windows junction can be created without Developer Mode or elevation.
        using (var process = Process.Start(new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            @"/d /c mklink /J local\link outside")
        {
            WorkingDirectory = pair.Base, UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true
        })!)
        {
            await process.WaitForExitAsync();
            Require(process.ExitCode == 0 && File.Exists(Path.Combine(link, "other.txt")), "Could not create test junction.");
        }
        try
        {
            string[] invalid = [@"..\escape", "folder/escape", "NUL.txt", "trailing.", "bad:stream"];
            foreach (string name in invalid) pair.Cloud.Write(root, name, "invalid");
            pair.Cloud.Write(root, "Case", "one");
            pair.Cloud.Write(root, "case", "two");
            var engine = pair.Engine();
            var result = await engine.SyncAsync();
            Require(result.Issues.Count >= invalid.Length + 2, "Unsafe or ambiguous remote names or junction ignored silently.");
            var invalidPaths = await engine.SyncAsync([@"..\outside\other.txt", Path.Combine(outside, "other.txt")]);
            var incremental = await engine.SyncAsync(["link/other.txt"]);
            Require(invalidPaths.Issues.Count == 2 && incremental.Issues.Any(i => i.RelativePath == "link") &&
                pair.Cloud.Transfers == 0 &&
                !File.Exists(Path.Combine(pair.Base, "escape")) && Directory.GetFileSystemEntries(pair.Local).Length == 1,
                "Unsafe path crossed a sync boundary.");
        }
        finally { Directory.Delete(link); }
    }

    private static async Task InterruptedDownloadAsync()
    {
        using var pair = new Pair();
        string root = await pair.CreateRootAsync();
        var engine = pair.Engine();
        var cloud = pair.Cloud;
        cloud.Write(root, "file", "old");
        Check(await engine.SyncAsync(), 0, 1);
        cloud.Write(root, "file", "new");
        cloud.Corrupt = true;
        var damaged = await engine.SyncAsync();
        Require(damaged.Issues.Count == 1 && damaged.ToLocal == 0, "Corrupted download accepted.");
        AssertOriginal();
        cloud.Corrupt = false;
        using var cts = new CancellationTokenSource();
        cloud.OnWrite = cts.Cancel;
        try
        {
            await engine.SyncAsync(cancellationToken: cts.Token);
            throw new InvalidOperationException("Cancellation was swallowed.");
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested) { }
        AssertOriginal();
        cloud.OnWrite = null;
        Check(await engine.SyncAsync(), 0, 1);
        Require(File.ReadAllText(pair.PathOf("file")) == "new", "Download did not recover after cancellation.");

        void AssertOriginal() => Require(File.ReadAllText(pair.PathOf("file")) == "old" &&
            Directory.GetFiles(pair.Local).Length == 1, "Incomplete download replaced the original or leaked temporary files.");
    }

    private static async Task ConcurrentLocalEditsAsync()
    {
        foreach (bool exists in new[] { false, true })
        {
            using var pair = new Pair();
            string root = await pair.CreateRootAsync();
            string path = pair.PathOf("draft");
            var engine = pair.Engine();
            if (exists)
            {
                pair.Cloud.Write(root, "draft", "old");
                Check(await engine.SyncAsync(), 0, 1);
            }

            pair.Cloud.Write(root, "draft", "new");
            pair.Cloud.OnWrite = () =>
            {
                // An editor saves the same path while the download is being staged.
                var stamp = File.GetLastWriteTimeUtc(path);
                File.WriteAllText(path, "wip");
                if (exists) File.SetLastWriteTimeUtc(path, stamp);
            };
            var result = await engine.SyncAsync();
            Require(result.Issues.Count == 1 && result.ToLocal == 0 &&
                File.ReadAllText(path) == "wip" && Directory.GetFiles(pair.Local).Length == 1,
                "A concurrent local edit was overwritten.");
            pair.Cloud.OnWrite = null;
            Check(await pair.Engine().SyncAsync(), 1, 1, 1);
        }
    }

    private static async Task AccountIsolationAsync()
    {
        using var pair = new Pair();
        var first = pair.Engine();
        File.WriteAllText(pair.PathOf("note"), "local");
        Check(await first.SyncAsync(), 1, 0);
        pair.Cloud.AccountId = "another-test-account";
        pair.Cloud.Write(pair.Cloud.Folder("0", Pair.Name), "note", "other");
        bool rejected = false;
        try { await first.SyncAsync(); }
        catch (InvalidOperationException) { rejected = true; }
        Require(rejected && pair.Cloud.Transfers == 1 && File.ReadAllText(pair.PathOf("note")) == "local",
            "Old engine continued after an account change.");

        // Reusing the first account's baseline would replace this file without saving its local version.
        Check(await pair.Engine().SyncAsync(), 1, 1, 1);
    }

    private sealed class Pair : IDisposable
    {
        public const string Name = "同步文件夹";
        public string Base { get; } = Directory.CreateTempSubdirectory("MiSync-").FullName;
        public string Local => Path.Combine(Base, "local");
        public MemoryDrive Cloud { get; } = new();
        public Pair() => Directory.CreateDirectory(Local);
        public string PathOf(string relative) => Path.Combine(Local, relative);
        public Task<string> CreateRootAsync() => Cloud.AddFolderAsync("0", Name);
        public SyncEngine Engine() => new(Local, Name, Path.Combine(Base, "state"), Cloud);
        public void Dispose() => Directory.Delete(Base, recursive: true);
    }

    private sealed class MemoryDrive : ICloudDrive
    {
        private readonly Dictionary<(string Parent, string Name), DriveItem> entries = [];
        private readonly Dictionary<string, byte[]> contents = [];
        private int revision;
        public string AccountId { get; set; } = "test";
        public int Transfers { get; private set; }
        public bool Corrupt { get; set; }
        public Action? OnWrite { get; set; }
        public bool Contains(string parent, string name) => entries.ContainsKey((parent, name));
        public void Remove(string parent, string name) => entries.Remove((parent, name));
        public string Folder(string parent, string name) =>
            entries[(parent, name)] is { IsFolder: true } folder ? folder.Id : throw new InvalidOperationException(name);
        public string Read(string parent, string name) => Encoding.UTF8.GetString(contents[entries[(parent, name)].Id]);
        public void Write(string parent, string name, string data) => Put(parent, name, Encoding.UTF8.GetBytes(data));
        public async Task<string> AddFolderAsync(string parent, string name) =>
            (await CreateFolderAsync(parent, name, default)).Id;

        private DriveItem Put(string parent, string name, byte[] data)
        {
            string id = entries.GetValueOrDefault((parent, name))?.Id ?? Guid.NewGuid().ToString("N");
            contents[id] = data;
            return entries[(parent, name)] = new(id, name, false, data.Length, Convert.ToHexStringLower(SHA1.HashData(data)),
                DateTimeOffset.UtcNow, (++revision).ToString());
        }

        public Task<IReadOnlyList<DriveItem>> ListAsync(string parentId, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return Task.FromResult<IReadOnlyList<DriveItem>>(entries.Where(x => x.Key.Parent == parentId)
                .Select(x => x.Value).ToArray());
        }

        public Task<DriveItem> CreateFolderAsync(string parentId, string name, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var item = new DriveItem(Guid.NewGuid().ToString("N"), name, true, 0, null, null);
            entries.Add((parentId, name), item);
            return Task.FromResult(item);
        }

        public async Task<DriveItem> UploadAsync(string parentId, string name, string filePath, DriveItem? existing, CancellationToken ct)
        {
            Require(existing == entries.GetValueOrDefault((parentId, name)), "Upload used a stale item revision.");
            Transfers++;
            return Put(parentId, name, await File.ReadAllBytesAsync(filePath, ct));
        }

        public async Task DownloadAsync(DriveItem item, Stream destination, CancellationToken ct)
        {
            Transfers++;
            byte[] data = contents[item.Id].ToArray();
            if (Corrupt) data[0] ^= 1;
            await destination.WriteAsync(data, ct);
            OnWrite?.Invoke();
            ct.ThrowIfCancellationRequested();
        }
    }
}
