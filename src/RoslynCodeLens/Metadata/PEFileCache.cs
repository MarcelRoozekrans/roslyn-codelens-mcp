using System.Reflection.PortableExecutable;
using ICSharpCode.Decompiler.Metadata;

namespace RoslynCodeLens.Metadata;

/// <summary>
/// The assembly files read last, by path. A reader holds its file through a <see cref="PEFileLease"/>: the file watcher
/// drops an entry on its own thread and an unload disposes the cache, while a tool call can still be reading. A dropped file
/// is closed when its last reader is done. Reading a closed one reads freed memory, which ends the process (#802).
/// </summary>
public sealed class PEFileCache : IDisposable
{
    private readonly Lock _lock = new();
    private readonly Dictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    /// <summary>
    /// The file at <paramref name="path"/> as it is on disk now, open until the lease is disposed. Whether it is, is told by
    /// its timestamp.
    /// </summary>
    public PEFileLease Open(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        lock (_lock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_entries.TryGetValue(path, out var cached) && cached.Timestamp == stamp)
                return Lease(cached);
        }

        // Read outside the lock, which the file watcher waits for.
        var opened = new Entry(stamp, ReadFile(path));
        FileReadForTest?.Invoke();
        lock (_lock)
        {
            if (_disposed)
            {
                opened.File.Dispose();
                throw new ObjectDisposedException(nameof(PEFileCache));
            }

            // Also when another call stored a file with the same timestamp meanwhile: that can be an older build, which a
            // slower call read before the file was replaced (#864).
            if (_entries.TryGetValue(path, out var current))
                Release(current);

            _entries[path] = opened;
            return Lease(opened);
        }
    }

    public void Invalidate(string path)
    {
        lock (_lock)
        {
            if (_entries.Remove(path, out var entry))
                Release(entry);
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed)
                return;

            _disposed = true;
            foreach (var entry in _entries.Values)
                Release(entry);
            _entries.Clear();
        }
    }

    /// <summary>Runs when a call has read a file and not stored it yet, so a test can let other calls run in between.</summary>
    internal Action? FileReadForTest { get; set; }

    private PEFileLease Lease(Entry entry)
    {
        entry.Holders++;
        return new PEFileLease(entry.File, () =>
        {
            lock (_lock)
                Release(entry);
        });
    }

    private static void Release(Entry entry)
    {
        if (--entry.Holders == 0)
            entry.File.Dispose();
    }

    // PEFile leaves a file open that it cannot read, such as one that a build has written half.
    private static PEFile ReadFile(string path)
    {
        var reader = new PEReader(new FileStream(path, FileMode.Open, FileAccess.Read));
        try
        {
            return new PEFile(path, reader);
        }
        catch
        {
            reader.Dispose();
            throw;
        }
    }

    private sealed class Entry(DateTime timestamp, PEFile file)
    {
        public DateTime Timestamp { get; } = timestamp;

        public PEFile File { get; } = file;

        /// <summary>The readers, and the cache itself while it has the entry. Guarded by the cache's lock.</summary>
        public int Holders { get; set; } = 1;
    }
}
