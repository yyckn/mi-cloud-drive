#if NETFRAMEWORK
global using HttpIOException = System.IO.IOException;
global using SocketsHttpHandler = System.Net.Http.HttpClientHandler;
using System.Net;
using System.Runtime.InteropServices;

namespace MiSync.Core;

internal static class Framework
{
    [DllImport("kernel32.dll")] private static extern long GetTickCount64();
    extension(Environment) { public static long TickCount64 => GetTickCount64(); }
    extension(FileSystemInfo info)
    {
        public bool IsLink() => info.Attributes != (FileAttributes)(-1) &&
            (info.Attributes & FileAttributes.ReparsePoint) != 0;
    }
    extension(ArgumentException)
    {
        public static void ThrowIfNullOrWhiteSpace(string value)
        { if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException(); }
    }
    extension(ObjectDisposedException)
    {
        public static void ThrowIf(bool disposed, object instance)
        { if (disposed) throw new ObjectDisposedException(instance.GetType().Name); }
    }
    extension(Path)
    {
        public static bool IsPathFullyQualified(string path) =>
            Path.IsPathRooted(path) && (path.StartsWith(@"\\") || Path.GetPathRoot(path).Length >= 3);
    }
}
#else
namespace MiSync.Core;
internal static class Framework
{
    public static bool IsLink(this FileSystemInfo info) => info.LinkTarget != null;
}
#endif
