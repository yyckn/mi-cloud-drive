using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using MiSync.Core.Cloud;

namespace MiSync.Core.Mount;

public sealed partial class CloudConnection : IDisposable
{
    private static readonly Guid ProviderId = new("F6D5A7A8-D1B6-465F-9EC2-3F9AF39D3B95");
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);
    private const int Failed = unchecked((int)0xC000CF12); // STATUS_CLOUD_FILE_UNSUCCESSFUL
    private const int Cancelled = unchecked((int)0xC000CF1B);

    private readonly string root;
    private readonly ICloudDrive drive;
    private readonly Func<string, DriveItem?> resolve;
    private readonly Action<string> report;
    private readonly string? previousRoot;
    private readonly Func<string, string?>? previousPath;
    private readonly object lifetime = new();
    private readonly CancellationTokenSource shutdown = new();
    private readonly ConcurrentDictionary<Fetch, CancellationTokenSource> pending = new();
    private readonly SemaphoreSlim parallelism = new(3);
    private readonly TaskCompletionSource<bool> drained = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal int PendingHydrations => pending.Count;
    private GCHandle context;
    private long connection;
    private bool disposed;
    private int workersReleased;
    private ExplorerDrive? sidebar;
    public ExplorerDrive Sidebar => sidebar ?? throw new InvalidOperationException("云盘尚未连接。");

    public CloudConnection(string rootPath, ICloudDrive drive, Func<string, DriveItem?> resolve, Action<string> report,
        string? previousRoot = null, Func<string, string?>? previousPath = null)
    {
        this.previousRoot = previousRoot;
        this.previousPath = previousPath;
        root = Normalize(rootPath);
        this.drive = drive;
        this.resolve = resolve;
        this.report = report;
    }

    private static string Normalize(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        if (Path.GetDirectoryName(full) is null || full.StartsWith(@"\\", StringComparison.Ordinal))
            throw new IOException("云盘需要独立的本地子目录。");
        return full;
    }

    private static void Check(int result, string operation)
    {
        if (result < 0)
            throw new IOException($"{operation}失败（0x{result:X8}）。{Marshal.GetExceptionForHR(result)?.Message}", result);
    }

    // Verify both provider and exact path. A query on a child of another sync root also returns success.
    private static byte[] OwnershipPrefix(string path) =>
        [.. ProviderId.ToByteArray(), .. SHA256.HashData(Encoding.UTF8.GetBytes(path.ToUpperInvariant()))];

    private static unsafe byte[]? ReadOwner(string path)
    {
        const int capacity = 8192;
        byte* buffer = stackalloc byte[capacity];
        int hr = Native.CfGetSyncRootInfoByPath(path, 1, buffer, capacity, out uint bytes);
        if (hr < 0) return null; // Registration still requires an empty, unregistered folder.
        var info = (Native.RootInfo*)buffer;
        long header = info->Identity - buffer;
        var prefix = OwnershipPrefix(path);
        if (bytes < header || info->IdentityLength != prefix.Length + 32 || bytes < header + info->IdentityLength ||
            !new ReadOnlySpan<byte>(info->Identity, prefix.Length).SequenceEqual(prefix))
            throw new IOException("目录属于其他同步根，不能接管。");
        return new ReadOnlySpan<byte>(info->Identity + prefix.Length, 32).ToArray();
    }

    internal static void CheckParent(string path)
    {
        if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) || ReadOwner(path) != null)
            throw new IOException("不能在链接或其他云盘中创建同步文件夹。");
    }

    internal static bool CheckRoot(string root, string accountId)
    {
        var owner = SHA256.HashData(Encoding.UTF8.GetBytes(accountId));
        var previous = ReadOwner(root);
        if (previous != null)
        {
            if (!previous.AsSpan().SequenceEqual(owner)) throw new IOException("此云盘目录已绑定其他账号。");
        }
        else
        {
            var dir = new DirectoryInfo(root);
            if (!dir.Exists || dir.Attributes.HasFlag(FileAttributes.ReparsePoint) || dir.EnumerateFileSystemInfos().Any())
                throw new IOException("首次连接需要独立、空白且非链接的本地目录。");
        }
        return previous != null;
    }

    private ExplorerDrive Register()
    {
        if (string.IsNullOrWhiteSpace(drive.AccountId)) throw new IOException("请先登录小米账号。");
        bool existing = CheckRoot(root, drive.AccountId);
        var owner = SHA256.HashData(Encoding.UTF8.GetBytes(drive.AccountId));
        return ExplorerDrive.Register(root, ProviderId, [.. OwnershipPrefix(root), .. owner], existing);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private unsafe delegate void CallbackHandler(Native.Info* info, Native.Parameters* range);
    private static unsafe class Callbacks
    {
        internal static readonly CallbackHandler Fetch = OnFetch, Cancel = OnCancel;
    }

    public unsafe void Connect()
    {
        lock (lifetime)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (context.IsAllocated) return;
            var entry = Register();
            Native.Callback* callbacks = stackalloc Native.Callback[]
            {
                new() { Type = 0, Function = Marshal.GetFunctionPointerForDelegate(Callbacks.Fetch) },
                new() { Type = 2, Function = Marshal.GetFunctionPointerForDelegate(Callbacks.Cancel) },
                new() { Type = -1 }
            };
            context = GCHandle.Alloc(this);
            try
            {
                const uint blockSelfImplicitHydration = 8;
                Check(Native.CfConnectSyncRoot(root, callbacks, GCHandle.ToIntPtr(context),
                    blockSelfImplicitHydration, out connection), "连接 Windows 云盘");
                try
                {
                    entry.SetVisible(true);
                    sidebar = entry;
                }
                catch
                {
                    Native.CfDisconnectSyncRoot(connection);
                    throw;
                }
            }
            catch
            {
                context.Free();
                throw;
            }
        }
    }

    public void Dispose()
    {
        lock (lifetime)
        {
            if (disposed) return;
            shutdown.Cancel();
            // Acknowledge cancelled reads while the transport is still valid.
            // Bound the grace period if a storage backend ignores cancellation.
            if (!pending.IsEmpty) drained.Task.Wait(1000);
            if (context.IsAllocated)
            {
                // The context must remain rooted until the platform stops dispatching callbacks.
                Check(Native.CfDisconnectSyncRoot(connection), "断开 Windows 云盘");
                context.Free();
            }
            var entry = sidebar;
            sidebar = null;
            Volatile.Write(ref disposed, true);
            ReleaseWorkersIfIdle();
            entry?.SetVisible(false);
        }
    }

    // CfDisconnect stops new callbacks. Already queued hydration workers still
    // need their cancellation source and semaphore until the last one completes.
    private void ReleaseWorkersIfIdle()
    {
        if (!Volatile.Read(ref disposed) || !pending.IsEmpty ||
            Interlocked.Exchange(ref workersReleased, 1) != 0) return;
        parallelism.Dispose();
        shutdown.Dispose();
    }

    /// <summary>Explicit removal only. Windows removes online-only placeholders when unregistering.</summary>
    public static void Unregister(string rootPath)
    {
        var path = Normalize(rootPath);
        if (ReadOwner(path) != null) ExplorerDrive.Unregister(path);
    }

    private sealed class Fetch
    {
        public long Connection, Transfer, Request, Size, Offset, Length;
        public string Identity = "";
    }

    private static unsafe void OnFetch(Native.Info* info, Native.Parameters* range)
    {
        Fetch? fetch = null;
        try
        {
            var owner = (CloudConnection)GCHandle.FromIntPtr(info->Context).Target!;
            fetch = new()
            {
                Connection = info->Connection, Transfer = info->Transfer, Size = info->FileSize,
                Request = info->Size >= sizeof(Native.Info) ? info->Request : 0,
                Offset = range->Offset, Length = range->Length
            };
            if (owner.shutdown.IsCancellationRequested)
            {
                Fail(fetch, Cancelled);
                return;
            }
            if (info->FileIdentity == null || info->FileIdentityLength is 0 or > 4096)
                throw new InvalidDataException();
            // All callback pointers expire on return. Only store copied fields.
            fetch.Identity = StrictUtf8.GetString(info->FileIdentity, (int)info->FileIdentityLength);
            var source = CancellationTokenSource.CreateLinkedTokenSource(owner.shutdown.Token);
            owner.pending[fetch] = source;
            try { _ = Task.Run(() => owner.HydrateAsync(fetch, source)); }
            catch
            {
                owner.pending.TryRemove(fetch, out _);
                source.Dispose();
                throw;
            }
        }
        catch
        {
            if (fetch != null) Fail(fetch, Failed);
        }
    }

    private static unsafe void OnCancel(Native.Info* info, Native.Parameters* range)
    {
        try
        {
            var owner = (CloudConnection)GCHandle.FromIntPtr(info->Context).Target!;
            long key = info->Size >= sizeof(Native.Info) ? info->Request : 0;
            foreach (var (request, source) in owner.pending)
            {
                if (request.Transfer != info->Transfer || (key != 0 && request.Request != key)) continue;
                if (range->Length > 0 && (request.Offset >= range->Offset + range->Length ||
                    range->Offset >= request.Offset + request.Length)) continue;
                try { source.Cancel(); } catch (ObjectDisposedException) { }
            }
        }
        catch { /* No managed exception may escape a native callback. */ }
    }
}
