using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MiSync.Core.Cloud;

namespace MiSync.Core.Sync;

public sealed record SyncProgress(int Scanned, int ToCloud, int ToLocal, int Conflicts, string RelativePath);
public sealed record SyncResult(int Scanned, int ToCloud, int ToLocal, int Conflicts, IReadOnlyList<SyncIssue> Issues)
{
    public int Recycled { get; init; }
    public bool FullScan { get; init; } = true;
}
public sealed record SyncIssue(string RelativePath, string Message)
{
    internal string? RetryIdentity { get; init; }
}

public interface ISyncPass
{
    Task<SyncResult> SyncAsync(IEnumerable<string>? relativePaths = null,
        IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default);
}

/// <summary>One pair of roots and one account. All passes run off the UI thread and are serialized.</summary>
public sealed partial class SyncEngine : ISyncPass
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly string localRoot;
    private readonly string remoteFolderName;
    private readonly string stateDirectory;
    private readonly string statePath;
    private readonly string accountId;
    private readonly ICloudDrive drive;
    // The gate protects a single cached snapshot. An external writer invalidates it.
    private (long Length, DateTime WriteTime, Dictionary<string, Baseline> Entries)? cached;

    public SyncEngine(string localRoot, string remoteFolderName, string stateDirectory, ICloudDrive drive)
    {
        this.drive = drive ?? throw new ArgumentNullException(nameof(drive));
        accountId = drive.AccountId;
        ArgumentException.ThrowIfNullOrWhiteSpace(accountId);
        ValidateName(remoteFolderName);
        this.remoteFolderName = remoteFolderName;
        this.localRoot = Absolute(localRoot);
        this.stateDirectory = Absolute(stateDirectory);
        if (ContainsPath(this.localRoot, this.stateDirectory) || ContainsPath(this.stateDirectory, this.localRoot))
            throw new ArgumentException("同步目录和状态目录不能重叠。");

        string key = string.Join('\0', accountId, this.localRoot.ToUpperInvariant(), remoteFolderName.ToUpperInvariant());
        statePath = Path.Combine(this.stateDirectory, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".json");
    }

    public Task<SyncResult> SyncAsync(IEnumerable<string>? relativePaths = null,
        IProgress<SyncProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        var paths = relativePaths?.ToArray();
        return Task.Run(async () =>
        {
            await gate.WaitAsync(cancellationToken);
            try
            {
                var pass = new Pass(this, progress, cancellationToken);
                return await pass.ExecuteAsync(paths);
            }
            finally { gate.Release(); }
        }, cancellationToken);
    }

    private static string Absolute(string path)
    {
        if (!Path.IsPathFullyQualified(path))
            throw new ArgumentException("请指定绝对路径。");
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
    }

    private static bool ContainsPath(string root, string path) =>
        Names.Equals(root, path) || path.StartsWith(Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);

    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();
    private static readonly HashSet<string> Devices = new(Names)
        { "CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$" };

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(InvalidChars) >= 0 ||
            name.EndsWith('.') || name.EndsWith(' '))
            throw new InvalidDataException("名称无法安全用于 Windows 文件夹。");
        string first = name.Split('.', 2)[0].TrimEnd().ToUpperInvariant();
        if (Devices.Contains(first) || (first.Length == 4 && first[..3] is "COM" or "LPT" && "0123456789¹²³".Contains(first[3])))
            throw new InvalidDataException("文件名与 Windows 设备名冲突。");
    }

    internal static bool Ignore(string name) =>
        Names.Equals(name, "desktop.ini") || Names.Equals(name, "Thumbs.db") ||
        (name.StartsWith(".misync-", StringComparison.OrdinalIgnoreCase) &&
         name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));

    // Re-check parents immediately before disk operations, including incremental requests
    // that might otherwise enter a newly created junction without a directory scan.
    private static void CheckDirectory(string path, bool create = false)
    {
        var chain = new Stack<DirectoryInfo>();
        for (var d = new DirectoryInfo(path); d != null; d = d.Parent)
            chain.Push(d);
        foreach (var d in chain)
        {
            if (create && !d.Exists) Directory.CreateDirectory(d.FullName);
            var attributes = File.GetAttributes(d.FullName);
            if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
                throw new IOException("无法使用链接、挂载点或非目录路径。");
        }
    }

    // A null hash represents a paired directory. Only record a file after both sides
    // have the same verified content. Retain the baseline when either side disappears.
    private sealed record Baseline(string? Hash, long Size, long Modified, long Created);

    private sealed class Filter
    {
        public bool All;
        public readonly Dictionary<string, Filter> Children = new(Names);

        public void Add(string relative)
        {
            if (Path.IsPathRooted(relative)) throw new InvalidDataException("请求的路径必须是相对路径。");
            var parts = relative.Split(['/', '\\']);
            foreach (string part in parts) ValidateName(part);
            var node = this;
            foreach (string part in parts)
            {
                if (!node.Children.TryGetValue(part, out var child))
                    node.Children[part] = child = new Filter();
                node = child;
            }
            node.All = true;
        }
    }

    private sealed partial class Pass(SyncEngine owner, IProgress<SyncProgress>? progress, CancellationToken ct)
    {
        private readonly List<SyncIssue> issues = [];
        private readonly HashSet<string> folderIds = new(StringComparer.Ordinal) { "0" };
        private Dictionary<string, Baseline> previous = new(Names);
        private HashSet<string>? unseen;
        private bool dirty, incremental;
        private int scanned, toCloud, toLocal, conflicts;
        private long lastReport;
        private string current = "";

        private ICloudDrive Drive
        {
            get
            {
                ct.ThrowIfCancellationRequested();
                if (owner.drive.AccountId != owner.accountId)
                    throw new InvalidOperationException("小米账号已切换，已停止同步。");
                return owner.drive;
            }
        }

        private void Report(bool force = false)
        {
            if (progress is not null && (force || Environment.TickCount64 - lastReport >= 150))
            {
                progress.Report(new SyncProgress(scanned, toCloud, toLocal, conflicts, current));
                lastReport = Environment.TickCount64;
            }
        }

        public async Task<SyncResult> ExecuteAsync(string[]? paths)
        {
            Filter? filter = null;
            if (paths != null)
            {
                incremental = true;
                filter = new Filter();
                foreach (string path in paths)
                {
                    try { filter.Add(path); }
                    catch (InvalidDataException ex) { issues.Add(new(path, ex.Message)); }
                }
                if (filter.Children.Count == 0) return new(0, 0, 0, 0, issues);
            }

            CheckDirectory(owner.localRoot);
            CheckDirectory(owner.stateDirectory, create: true);
            using var lease = new FileStream(owner.statePath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            var state = new FileInfo(owner.statePath);
            if (state.Exists)
            {
                if (owner.cached is { } cache && cache.Length == state.Length && cache.WriteTime == state.LastWriteTimeUtc)
                    previous = cache.Entries;
                else
                {
                    using var input = File.OpenRead(owner.statePath);
                    var data = await JsonSerializer.DeserializeAsync<Dictionary<string, Baseline>>(input, cancellationToken: ct)
                        ?? throw new InvalidDataException("同步记录已损坏。");
                    previous = new(data, Names);
                    owner.cached = (state.Length, state.LastWriteTimeUtc, previous);
                }
            }
            if (!incremental && previous.Count != 0) unseen = new(previous.Keys, Names);

            var roots = await Drive.ListAsync("0", ct);
            var matches = roots.Where(x => Names.Equals(x.Name, owner.remoteFolderName)).ToList();
            if (matches.Count > 1 || matches.Any(x => !x.IsFolder))
                throw new IOException("云盘中存在同名文件或多个同名目录，请先解决重名。");
            var root = matches.SingleOrDefault() ?? await Drive.CreateFolderAsync("0", owner.remoteFolderName, ct);
            CheckFolder(root, owner.remoteFolderName);
            try
            {
                await WalkAsync(new Folder(null, "", owner.localRoot, true, root), filter);
                // Forget a tombstone only after a complete, error-free listing confirms
                // that BOTH copies are gone. A future recreation is a new file.
                if (issues.Count == 0 && unseen != null)
                    foreach (string path in unseen) dirty |= previous.Remove(path);
                Report(true);
                return new(scanned, toCloud, toLocal, conflicts, issues);
            }
            finally
            {
                // Keep completed work on cancellation or remote failure. Never persist
                // unverified transfers, even if a provider partially committed them.
                if (dirty)
                {
                    owner.cached = null;
                    string temp = owner.statePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                    try
                    {
                        using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                        {
                            await JsonSerializer.SerializeAsync(output, previous, cancellationToken: CancellationToken.None);
                            output.Flush(true);
                        }
                        File.Move(temp, owner.statePath, overwrite: true);
                        state.Refresh();
                        owner.cached = (state.Length, state.LastWriteTimeUtc, previous);
                    }
                    finally { File.Delete(temp); }
                }
            }
        }

        private void Remember(string path, Baseline value)
        {
            unseen?.Remove(path);
            if (previous.TryGetValue(path, out var old) && old == value) return;
            previous[path] = value;
            dirty = true;
        }

        private void CheckFolder(DriveItem item, string name)
        {
            if (!item.IsFolder || !Names.Equals(item.Name, name) || string.IsNullOrWhiteSpace(item.Id) || !folderIds.Add(item.Id))
                throw new InvalidDataException("云盘返回的目录名称、类型或标识异常。");
        }

        private sealed class Folder(Folder? parent, string relative, string path, bool local, DriveItem? remote)
        {
            public readonly Folder? Parent = parent;
            public readonly string Relative = relative;
            public readonly string Path = path;
            public bool Local = local;
            public DriveItem? Remote = remote;
        }

        private async Task EnsurePairAsync(Folder folder)
        {
            if (!folder.Local || folder.Remote == null)
            {
                var parent = folder.Parent ?? throw new IOException("根目录不可用。");
                await EnsurePairAsync(parent);
                if (!folder.Local)
                {
                    CheckDirectory(folder.Path, create: true);
                    folder.Local = true;
                }
                if (folder.Remote == null)
                {
                    var name = Path.GetFileName(folder.Path);
                    var created = await Drive.CreateFolderAsync(parent.Remote!.Id, name, ct);
                    CheckFolder(created, name);
                    folder.Remote = created;
                }
            }
            if (folder.Parent != null) Remember(folder.Relative, new(null, 0, 0, 0));
        }
    }
}
