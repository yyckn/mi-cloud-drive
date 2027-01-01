using System.Collections;

namespace MiSync.Core.Cloud;

/// <summary>
/// Stable view used for one or more sync passes. An upload may mutate the underlying
/// feed while a pass is enumerating, so never expose a live dictionary to the walker.
/// A null value is an ambiguous Windows name, distinct from a missing entry.
/// </summary>
internal sealed class FolderSnapshot : IReadOnlyList<DriveItem>
{
    private readonly IReadOnlyList<DriveItem> entries;
    private readonly Dictionary<string, DriveItem?> names;
    internal static readonly FolderSnapshot Empty = new(Array.Empty<DriveItem>());

    internal FolderSnapshot(IReadOnlyList<DriveItem> entries)
    {
        this.entries = entries;
        names = new(entries.Count, StringComparer.OrdinalIgnoreCase);
        foreach (var entry in entries)
            if (!names.TryAdd(entry.Name, entry)) names[entry.Name] = null;
    }

    internal IEnumerable<string> Names => names.Keys;

    internal DriveItem? Find(string name)
    {
        if (!names.TryGetValue(name, out var entry)) return null;
        return entry ?? throw new IOException("存在多个同名项目，未自动合并。");
    }

    public int Count => entries.Count;
    public DriveItem this[int index] => entries[index];
    public IEnumerator<DriveItem> GetEnumerator() => entries.GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}
