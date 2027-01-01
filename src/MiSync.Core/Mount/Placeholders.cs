using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Win32.SafeHandles;
using MiSync.Core.Cloud;

namespace MiSync.Core.Mount;

public sealed record PlaceholderInfo(bool IsPlaceholder, bool IsInSync, bool IsPartial, string? Identity)
{
    public bool ReleaseRequested { get; init; }
}

/// <summary>Cloud Files operations on one item inside a connected sync root.</summary>
public static unsafe class Placeholders
{
    private const int MaxIdentity = 4096;
    private const uint CreateDisablePopulation = 1, CreateMarkInSync = 2;
    private const uint UpdateVerifyInSync = 1, UpdateMarkInSync = 2, UpdateDehydrate = 4, UpdateDisablePopulation = 16;
    private const uint ConvertMarkInSync = 1;
    private const uint StatePlaceholder = 1, StateSyncRoot = 2, StatePartial = 16;
    private const uint ReadAttributes = 0x80, GenericRead = 0x80000000, GenericWrite = 0x40000000;
    private const uint OpenReparsePoint = 0x00200000, BackupSemantics = 0x02000000;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    internal const int BatchLimit = 64;

    public static void Create(string directory, DriveItem item)
    {
        byte[] identity = Validate(item);
        fixed (byte* id = identity)
        fixed (char* name = item.Name)
        {
            var info = new CreateInfo
            {
                Name = name, Metadata = Metadata(item, create: true),
                Identity = id, IdentityLength = (uint)identity.Length,
                Flags = CreateMarkInSync | (item.IsFolder ? CreateDisablePopulation : 0u)
            };
            // Never use SUPERSEDE. A concurrent local creation wins.
            Check(CfCreatePlaceholders(directory, &info, 1, 1, out uint count), "创建占位符");
            Check(info.Result, "创建占位符");
            if (count != 1) throw new IOException("Windows 未创建占位符。");
        }
    }

    public static PlaceholderInfo Inspect(string fullPath)
    {
        using var handle = Open(fullPath, ReadAttributes, FileShare.ReadWrite | FileShare.Delete);
        return Read(handle, out _);
    }

    // A bounded batch avoids an interop call per file. Pin two contiguous arrays only
    // for the duration of CfCreatePlaceholders; no pointers survive this synchronous call.
    internal static int[] CreateFiles(string directory, List<DriveItem> batch)
    {
        // Keep a stable bounded snapshot while working with native pointers.
        var files = batch.ToArray();
        if (files.Length is < 1 or > BatchLimit) throw new ArgumentOutOfRangeException(nameof(files));
        int chars = 0, bytes = 0;
        foreach (var item in files)
        {
            if (item.IsFolder) throw new ArgumentException("仅支持批量创建文件。");
            chars += item.Name.Length + 1;
            bytes += ValidateLength(item);
        }
        var names = new char[chars];
        var ids = new byte[bytes];
        var results = new int[files.Length];
        var info = stackalloc CreateInfo[files.Length];
        fixed (char* fileNames = names)
        fixed (byte* identities = ids)
        {
            int n = 0, b = 0;
            for (int i = 0; i < files.Length; i++)
            {
                var item = files[i];
                item.Name.CopyTo(0, names, n, item.Name.Length);
                int length = Utf8.GetBytes(item.Id, 0, item.Id.Length, ids, b);
                info[i] = new CreateInfo
                {
                    Name = fileNames + n, Identity = identities + b, IdentityLength = (uint)length,
                    Metadata = Metadata(item, create: true), Flags = CreateMarkInSync, Result = -1
                };
                n += item.Name.Length + 1;
                b += length;
            }
            // No SUPERSEDE, no STOP_ON_ERROR. An existing file wins; inspect every result
            // even when the aggregate HRESULT indicates failure.
            int hr = CfCreatePlaceholders(directory, info, (uint)files.Length, 0, out uint processed);
            for (int i = 0; i < files.Length; i++)
                results[i] = i < processed ? info[i].Result : hr < 0 ? hr : -1;
        }
        return results;
    }

    // One handle for both the reparse check and identity. Only the two "not found"
    // errors mean absent: a sharing violation or access denial must not cause a write.
    internal static PlaceholderInfo? InspectIfPresent(string path, out bool directory, string? expectedId = null)
    {
        using var handle = CreateFileW(path, ReadAttributes, FileShare.ReadWrite | FileShare.Delete,
            0, 3, OpenReparsePoint | BackupSemantics, 0);
        if (!handle.IsInvalid) return Read(handle, out directory, expectedId);
        int error = Marshal.GetLastWin32Error();
        if (error is not (2 or 3)) throw OpenFailure(error);
        directory = false;
        return null;
    }

    internal static void HydrateForMove(string path, string id)
    {
        using var handle = Open(path, GenericRead, FileShare.Read);
        var state = Read(handle, out bool directory);
        if (directory || state.Identity != id) throw new IOException("待移动的文件已变化。");
        if (state.IsPartial) Check(CfHydratePlaceholder(handle, 0, -1, 0, 0), "读取待移动文件");
    }

    // Windows marks the file UNPINNED. Consume the request once, even across restarts.
    internal static void Release(string path, DriveItem item, CancellationToken ct)
    {
        Validate(item, path);
        using var handle = Open(path, GenericRead | GenericWrite, FileShare.None);
        var state = Read(handle, out bool directory);
        if (!state.ReleaseRequested) return;
        if (directory || item.IsFolder || !state.IsInSync || state.Identity != item.Id || item.Sha1 is not { Length: 40 })
            throw new IOException("未确认文件已同步，已保留本地内容。");

        // Keep the same exclusive handle until the driver has discarded the verified bytes.
        using var input = state.IsPartial ? null : new FileStream(handle, FileAccess.Read, 128 * 1024);
        if (input != null)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            byte[] buffer = System.Buffers.ArrayPool<byte>.Shared.Rent(128 * 1024);
            try
            {
                int size;
                while ((size = input.Read(buffer)) != 0)
                {
                    ct.ThrowIfCancellationRequested();
                    hash.AppendData(buffer, 0, size);
                }
            }
            finally { System.Buffers.ArrayPool<byte>.Shared.Return(buffer, clearArray: true); }
            if (input.Length != item.Size || !string.Equals(Convert.ToHexString(hash.GetHashAndReset()),
                item.Sha1, StringComparison.OrdinalIgnoreCase))
                throw new IOException("文件与云端版本不一致，已取消释放空间。");
            ct.ThrowIfCancellationRequested();
            Check(CfDehydratePlaceholder(handle, 0, -1, 0, 0), "释放空间");
        }
        // A subsequent open should cache the content again, not evict it every poll.
        Check(CfSetPinState(handle, 0, 0, 0), "恢复按需下载状态");
    }

    public static void Refresh(string fullPath, DriveItem item)
    {
        byte[] identity = Validate(item, fullPath);
        // Dehydration requires exclusive access. Have the driver recheck the in-sync
        // bit in the same operation that discards stale data and updates the size.
        using var handle = Open(fullPath, GenericRead | GenericWrite, FileShare.None);
        var current = Read(handle, out bool directory);
        if (!current.IsPlaceholder || !current.IsInSync || directory != item.IsFolder || current.Identity != item.Id)
            throw new IOException("本地项目已变更或云端标识不符，已保留本地内容。");
        var metadata = Metadata(item, create: false);
        uint flags = UpdateVerifyInSync | UpdateMarkInSync | (directory ? UpdateDisablePopulation : UpdateDehydrate);
        fixed (byte* id = identity)
            Check(CfUpdatePlaceholder(handle, &metadata, id, (uint)identity.Length, 0, 0, flags, 0, 0), "刷新占位符");
    }

    public static void MarkUploaded(string fullPath, DriveItem item)
    {
        byte[] identity = Validate(item, fullPath);
        using var handle = Open(fullPath, GenericRead | GenericWrite, FileShare.Read);
        var current = Read(handle, out bool directory);
        if (directory != item.IsFolder || (!directory && current.IsPartial))
            throw new IOException("本地文件类型或驻留状态已变更，未标记为已同步。");

        // Recheck under the same non-writer-shared handle used for the state change.
        // A save after the upload must never be silently marked as synchronized.
        using var input = directory ? null : new FileStream(handle, FileAccess.Read, 128 * 1024);
        if (input != null && (input.Length != item.Size || item.Sha1 is not { Length: 40 } ||
            !string.Equals(Convert.ToHexString(SHA1.HashData(input)), item.Sha1, StringComparison.OrdinalIgnoreCase)))
            throw new IOException("上传后本地内容已变更，稍后重新同步。");

        fixed (byte* id = identity)
        {
            if (current.IsPlaceholder)
            {
                uint flags = UpdateMarkInSync | (directory ? UpdateDisablePopulation : 0u);
                Check(CfUpdatePlaceholder(handle, null, id, (uint)identity.Length, 0, 0, flags, 0, 0), "标记已同步");
            }
            else
                Check(CfConvertToPlaceholder(handle, id, (uint)identity.Length, ConvertMarkInSync, 0, 0), "转换为占位符");
        }
    }

    private static byte[] Validate(DriveItem item, string? path = null)
    {
        ValidateLength(item, path);
        return Utf8.GetBytes(item.Id);
    }

    internal static int ValidateLength(DriveItem item, string? path = null)
    {
        string name = item.Name;
        Sync.SyncPath.ValidateName(name);
        if (path != null && !string.Equals(Path.GetFileName(path), name, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("云端名称与本地名称不匹配。");
        if (item.Modified is { } stamp && stamp.UtcDateTime.Year < 1601)
            throw new InvalidDataException("云端时间无法用于 Windows 文件。");
        int length = string.IsNullOrWhiteSpace(item.Id) ? 0 : Utf8.GetByteCount(item.Id);
        if (length is 0 or > MaxIdentity || (!item.IsFolder && item.Size < 0))
            throw new InvalidDataException("云端标识或文件大小无效。");
        return length;
    }

    private static FsMetadata Metadata(DriveItem item, bool create)
    {
        long time = (item.Modified ?? DateTimeOffset.UtcNow).ToFileTime();
        return new FsMetadata
        {
            Creation = create ? time : 0, LastWrite = time,
            Attributes = item.IsFolder ? FileAttributes.Directory : FileAttributes.Normal,
            Size = item.IsFolder ? 0 : item.Size
        };
    }

    private static SafeFileHandle Open(string path, uint access, FileShare share)
    {
        var file = CreateFileW(path, access, share, 0, 3, OpenReparsePoint | BackupSemantics, 0);
        if (file.IsInvalid) throw OpenFailure(Marshal.GetLastWin32Error());
        return file;
    }

    private static IOException OpenFailure(int error) =>
        new($"无法打开本地项目。{new Win32Exception(error).Message}", error);

    private static PlaceholderInfo Read(SafeFileHandle handle, out bool directory, string? expectedId = null)
    {
        const int FileAttributeTagInfo = 9;
        if (!GetFileInformationByHandleEx(handle, FileAttributeTagInfo, out var tag, (uint)sizeof(AttributeTag)))
            throw new IOException(new Win32Exception(Marshal.GetLastWin32Error()).Message);
        directory = (tag.Attributes & FileAttributes.Directory) != 0;
        uint state = CfGetPlaceholderStateFromAttributeTag(tag.Attributes, tag.Tag);
        if (state == uint.MaxValue || (state & StateSyncRoot) != 0 ||
            ((state & StatePlaceholder) == 0 && (tag.Attributes & FileAttributes.ReparsePoint) != 0))
            throw new IOException("不支持同步根目录、链接或其他类型的重解析点。");
        if ((state & StatePlaceholder) == 0) return new(false, false, false, null);

        // CF_PLACEHOLDER_BASIC_INFO ends with a flexible array at offset 28.
        // sizeof(struct) includes padding, so use the actual offset of that array.
        const int header = 28;
        byte* buffer = stackalloc byte[header + MaxIdentity + 8];
        Check(CfGetPlaceholderInfo(handle, 0, buffer, header + MaxIdentity + 8, out uint length), "读取占位符");
        var basic = (BasicInfo*)buffer;
        if (length < header || basic->IdentityLength > MaxIdentity || header + basic->IdentityLength > length)
            throw new IOException("占位符标识长度异常。");
        string? id = Identity(buffer + header, (int)basic->IdentityLength, expectedId);
        return new(true, basic->InSync == 1, (state & StatePartial) != 0, id)
            { ReleaseRequested = basic->PinState == 2 };
    }

    // IDs supplied by the service are ASCII. An exact byte match reuses the
    // catalog string. Mismatches still go through the strict UTF-8 decoder.
    private static string? Identity(byte* data, int length, string? expected)
    {
        if (length == 0) return null;
        if (expected != null && expected.Length == length)
        {
            int i = 0;
            while (i < length && data[i] < 128 && data[i] == expected[i]) i++;
            if (i == length) return expected;
        }
        try { return Utf8.GetString(data, length); }
        catch (DecoderFallbackException ex) { throw new IOException("占位符标识编码无效。", ex); }
    }

    private static void Check(int hr, string operation)
    {
        if (hr < 0) throw new IOException($"{operation}失败。{Marshal.GetExceptionForHR(hr)?.Message} (0x{hr:X8})", hr);
    }

    // Windows SDK cfapi.h. FILE_BASIC_INFO has four bytes of trailing padding.
    [StructLayout(LayoutKind.Sequential)]
    private struct FsMetadata
    {
        public long Creation, LastAccess, LastWrite, Change;
        public FileAttributes Attributes;
        public long Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct CreateInfo
    {
        public char* Name;
        public FsMetadata Metadata;
        public byte* Identity;
        public uint IdentityLength, Flags;
        public int Result;
        public long CreateUsn;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BasicInfo
    {
        public uint PinState, InSync;
        public long FileId, RootId;
        public uint IdentityLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AttributeTag
    {
        public FileAttributes Attributes;
        public uint Tag;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share, nint security,
        uint disposition, uint flags, nint template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetFileInformationByHandleEx(SafeFileHandle handle, int infoClass, out AttributeTag tag, uint length);

    [DllImport("cldapi.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern int CfCreatePlaceholders(string directory, CreateInfo* items, uint count, uint flags, out uint processed);

    [DllImport("cldapi.dll")]
    private static extern uint CfGetPlaceholderStateFromAttributeTag(FileAttributes attributes, uint tag);

    [DllImport("cldapi.dll")]
    private static extern int CfGetPlaceholderInfo(SafeFileHandle handle, uint infoClass, byte* buffer, uint length, out uint returned);

    [DllImport("cldapi.dll")]
    private static extern int CfHydratePlaceholder(SafeFileHandle handle, long offset, long length, uint flags, nint overlapped);

    [DllImport("cldapi.dll")]
    private static extern int CfDehydratePlaceholder(SafeFileHandle handle, long offset, long length, uint flags, nint overlapped);

    [DllImport("cldapi.dll")]
    private static extern int CfSetPinState(SafeFileHandle handle, uint state, uint flags, nint overlapped);

    [DllImport("cldapi.dll")]
    private static extern int CfConvertToPlaceholder(SafeFileHandle handle, byte* identity, uint length,
        uint flags, nint usn, nint overlapped);

    [DllImport("cldapi.dll")]
    private static extern int CfUpdatePlaceholder(SafeFileHandle handle, FsMetadata* metadata, byte* identity, uint length,
        nint ranges, uint rangeCount, uint flags, nint usn, nint overlapped);
}
