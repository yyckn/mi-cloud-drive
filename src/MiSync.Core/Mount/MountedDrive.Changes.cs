using System.Collections.Concurrent;
using MiSync.Core.Cloud;
using MiSync.Core.Sync;

namespace MiSync.Core.Mount;

public sealed partial class MountedDrive
{
    // Only deletes of a known version seen during this connection may reach the cloud.
    // Watcher callbacks never open a file. Resolve candidate moves on the serialized
    // sync worker, after coalescing both Created+Deleted and Deleted+Created.
    private sealed record Observed(string Parent, DriveItem Item);
    private sealed record Removal(Observed File, long At, long Sequence);
    private sealed record Move(string Source, Observed File);
    private readonly ConcurrentDictionary<string, Observed> observed = new(Names);
    private readonly ConcurrentDictionary<string, Removal> pending = new(Names);
    private readonly ConcurrentDictionary<string, Move> moves = new(Names);
    private readonly object eventGate = new();
    private readonly HashSet<string> created = new(Names);
    private long removalSequence, examinedThrough;

    void IDeleteEvents.OnWatcherReset()
    {
        lock (eventGate) ResetEvidence();
    }

    private void ResetEvidence()
    {
        // Missing an event makes every outstanding delete or move ambiguous.
        pending.Clear();
        moves.Clear();
        observed.Clear();
        created.Clear();
    }

    void IDeleteEvents.OnRenamed(string? source, string? target)
    {
        if (cloud is not IFileRecycler) return;
        lock (eventGate)
        {
            if (source != null && target != null && !Names.Equals(source, target) &&
                Path.GetFileName(source) == Path.GetFileName(target) &&
                observed.TryRemove(source, out var original))
            {
                ForgetChange(target);
                moves[target] = new(source, original);
                return;
            }
            if (source != null) ForgetChange(source);
            if (target != null) RecordCreation(target);
        }
    }

    void IDeleteEvents.OnRemoved(string? relative)
    {
        if (relative == null || cloud is not IFileRecycler) return;
        lock (eventGate)
        {
            moves.TryRemove(relative, out _);
            if (observed.TryRemove(relative, out var file))
                pending[relative] = new(file, Environment.TickCount64, ++removalSequence);
            else if (!pending.IsEmpty)
            {
                // Deleting a folder must not delete its contents from the cloud.
                string prefix = relative + Path.DirectorySeparatorChar;
                foreach (var pair in pending)
                    if (pair.Key.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) pending.TryRemove(pair.Key, out _);
            }
        }
    }

    void IDeleteEvents.OnRestored(string? relative)
    {
        if (relative == null || cloud is not IFileRecycler) return;
        lock (eventGate) RecordCreation(relative);
    }

    private void ForgetChange(string path)
    {
        created.Remove(path);
        moves.TryRemove(path, out _);
        pending.TryRemove(path, out _);
        observed.TryRemove(path, out _);
    }

    private void RecordCreation(string path)
    {
        ForgetChange(path);
        if (created.Count >= 8192) ResetEvidence();
        created.Add(path);
    }

    private void ProtectOrphan(string path, string id)
    {
        // If the destination reached a scan before the source's delete event,
        // the source must not subsequently be interpreted as a standalone delete.
        if (!online.TryGetValue(id, out var original) || Names.Equals(original.Path, path)) return;
        string source = original.Path;
        if (observed.TryGetValue(source, out var known) && known.Item.Id == id &&
            File.Exists(Path.Combine(Root, source))) return;
        lock (eventGate)
        {
            if (pending.TryGetValue(source, out var removal) && removal.File.Item.Id == id)
                pending.TryRemove(source, out _);
            if (observed.TryGetValue(source, out known) && known.Item.Id == id)
                observed.TryRemove(source, out _);
        }
    }

    private bool CanRecycle(string path, Removal removal)
    {
        lock (eventGate)
            return created.Count == 0 && removal.Sequence <= examinedThrough &&
                pending.TryGetValue(path, out var current) && ReferenceEquals(current, removal);
    }

    private void ResolveCreations(CancellationToken ct)
    {
        string[] candidates;
        KeyValuePair<string, Removal>[] removals;
        lock (eventGate)
        {
            examinedThrough = removalSequence;
            if (created.Count == 0 || pending.IsEmpty)
            {
                created.Clear();
                return;
            }
            candidates = [.. created];
            removals = pending.ToArray();
            created.Clear();
        }

        // Read each candidate at most once, regardless of the number of deletes.
        var byId = removals.ToLookup(pair => pair.Value.File.Item.Id, StringComparer.Ordinal);
        foreach (string path in candidates)
        {
            if (ct.IsCancellationRequested)
            {
                lock (eventGate) ResetEvidence();
                ct.ThrowIfCancellationRequested();
            }
            string? id;
            try { id = Placeholders.InspectIfPresent(Path.Combine(Root, path), out _)?.Identity; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException)
            {
                // An inaccessible target could be any of the removed originals.
                foreach (var pair in removals) ((ICollection<KeyValuePair<string, Removal>>)pending).Remove(pair);
                return;
            }
            if (id == null) continue;
            lock (eventGate)
            {
                foreach (var pair in byId[id])
                {
                    if (!((ICollection<KeyValuePair<string, Removal>>)pending).Remove(pair)) continue;
                    // A move that also changed the filename is not a supported upload,
                    // but is still evidence that the original was NOT deleted.
                    if (Path.GetFileName(path) == pair.Value.File.Item.Name && !created.Contains(path))
                        moves[path] = new(pair.Key, pair.Value.File);
                }
            }
        }
    }
}
