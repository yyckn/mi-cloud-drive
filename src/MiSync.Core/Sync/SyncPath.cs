namespace MiSync.Core.Sync;

/// <summary>Windows path policy shared by the mounted and standalone sync passes.</summary>
internal static class SyncPath
{
    private static readonly char[] InvalidChars = Path.GetInvalidFileNameChars();

    internal static void ValidateName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name.Length > 255 || name.IndexOfAny(InvalidChars) >= 0 ||
            name.EndsWith('.') || name.EndsWith(' '))
            throw new InvalidDataException("名称无法安全用于 Windows 文件夹。");

        int dot = name.IndexOf('.');
        var stem = (dot < 0 ? name.AsSpan() : name.AsSpan(0, dot)).TrimEnd();
        bool reserved = stem.Length switch
        {
            3 => Is(stem, "CON") || Is(stem, "PRN") || Is(stem, "AUX") || Is(stem, "NUL"),
            4 => (Is(stem.Slice(0, 3), "COM") || Is(stem.Slice(0, 3), "LPT")) &&
                "0123456789¹²³".Contains(stem[3]),
            6 => Is(stem, "CONIN$"),
            7 => Is(stem, "CONOUT$"),
            _ => false
        };
        if (reserved) throw new InvalidDataException("文件名与 Windows 设备名冲突。");

        static bool Is(ReadOnlySpan<char> part, string expected) =>
            part.Equals(expected.AsSpan(), StringComparison.OrdinalIgnoreCase);
    }

    internal static bool Ignore(string name) =>
        name.Equals("desktop.ini", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Thumbs.db", StringComparison.OrdinalIgnoreCase) ||
        (name.StartsWith(".misync-", StringComparison.OrdinalIgnoreCase) &&
         name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase));
}

/// <summary>A null selection means all entries. Validate the entire path before inserting a prefix.</summary>
internal sealed class PathSelection
{
    private static readonly char[] Separators = ['/', '\\'];
    internal bool All { get; private set; }
    private Dictionary<string, PathSelection>? children;
    internal Dictionary<string, PathSelection> Children => children ??= new(StringComparer.OrdinalIgnoreCase);

    internal void Add(string relative)
    {
        if (Path.IsPathRooted(relative)) throw new InvalidDataException("请求的路径必须是相对路径。");
        if (relative.IndexOfAny(Separators) < 0)
        {
            SyncPath.ValidateName(relative);
            Child(relative).All = true;
            return;
        }
        var parts = relative.Split(Separators);
        foreach (string part in parts) SyncPath.ValidateName(part);
        var node = this;
        foreach (string part in parts) node = node.Child(part);
        node.All = true;
    }

    private PathSelection Child(string name)
    {
        if (!Children.TryGetValue(name, out var child)) Children[name] = child = new();
        return child;
    }
}
