using System.Reflection.Metadata;
using RoslynCodeLens.Metadata;

namespace RoslynCodeLens.Tests.Metadata;

public sealed class PEFileCacheTests : IDisposable
{
    private readonly string _path = Path.Combine(Directory.CreateTempSubdirectory("pe-cache-").FullName, "Copy.dll");
    private readonly PEFileCache _cache = new();

    public PEFileCacheTests() => File.Copy(typeof(PEFileCacheTests).Assembly.Location, _path);

    public void Dispose()
    {
        _cache.Dispose();
        Directory.Delete(Path.GetDirectoryName(_path)!, recursive: true);
    }

    [Fact]
    public void Open_SamePath_SharesTheFile()
    {
        using var first = _cache.Open(_path);
        using var second = _cache.Open(_path);

        Assert.Same(first.File, second.File);
    }

    [Fact]
    public void Open_AfterTheReaderIsDone_ReusesTheFile()
    {
        var first = _cache.Open(_path);
        first.Dispose();
        using var second = _cache.Open(_path);

        Assert.Same(first.File, second.File);
        AssertReadable(second);
    }

    [Fact]
    public void Invalidate_DropsEntry()
    {
        using var first = _cache.Open(_path);
        _cache.Invalidate(_path);
        using var second = _cache.Open(_path);

        Assert.NotSame(first.File, second.File);
    }

    // The file watcher drops an entry on its own thread, and an unload disposes the cache, while a call reads the file.
    [Theory]
    [InlineData(Drop.Invalidate)]
    [InlineData(Drop.NewerTimestamp)]
    [InlineData(Drop.DisposeCache)]
    public void DroppedEntry_StaysOpenUntilItsLastReaderIsDone(Drop drop)
    {
        var first = _cache.Open(_path);
        var second = _cache.Open(_path);

        DropEntry(drop);
        AssertReadable(first);

        first.Dispose();
        // Once per reader: a second Dispose does not give up what the other reader holds.
        first.Dispose();
        AssertReadable(second);
        Assert.False(IsClosed());

        second.Dispose();
        Assert.True(IsClosed());
    }

    [Theory]
    [InlineData(Drop.Invalidate)]
    [InlineData(Drop.NewerTimestamp)]
    [InlineData(Drop.DisposeCache)]
    public void DroppedEntry_WithoutReaders_IsClosedAtOnce(Drop drop)
    {
        _cache.Open(_path).Dispose();
        Assert.False(IsClosed());

        DropEntry(drop);

        Assert.True(IsClosed());
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)]
    [InlineData(1000)]
    public void Open_DamagedFile_DoesNotLeaveItOpen(int length)
    {
        File.WriteAllBytes(_path, File.ReadAllBytes(_path)[..length]);

        Assert.ThrowsAny<Exception>(() => _cache.Open(_path));

        Assert.True(IsClosed());
    }

    [Fact]
    public void Open_FileWithoutMetadata_DoesNotLeaveItOpen()
    {
        var bytes = File.ReadAllBytes(_path);
        // The CLI header's entry in the data directories, of a PE32 image.
        var optionalHeader = BitConverter.ToInt32(bytes, 0x3c) + 24;
        Array.Clear(bytes, optionalHeader + 96 + (14 * 8), 8);
        File.WriteAllBytes(_path, bytes);

        Assert.ThrowsAny<Exception>(() => _cache.Open(_path));

        Assert.True(IsClosed());
    }

    [Fact]
    public void Open_AfterDispose_Throws()
    {
        _cache.Dispose();

        Assert.Throws<ObjectDisposedException>(() => _cache.Open(_path));
        Assert.True(IsClosed());
    }

    [Fact]
    public async Task Readers_WhileTheEntryIsDropped_NeverSeeAClosedFile()
    {
        using var stop = new CancellationTokenSource();
        var watcher = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
                _cache.Invalidate(_path);
        });

        try
        {
            await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
            {
                for (var i = 0; i < 200; i++)
                {
                    using var lease = _cache.Open(_path);
                    AssertReadable(lease);
                }
            })));
        }
        finally
        {
            await stop.CancelAsync();
            await watcher;
        }

        _cache.Invalidate(_path);
        Assert.True(IsClosed());
    }

    public enum Drop { Invalidate, NewerTimestamp, DisposeCache }

    private void DropEntry(Drop drop)
    {
        switch (drop)
        {
            case Drop.Invalidate:
                _cache.Invalidate(_path);
                break;
            case Drop.NewerTimestamp:
                File.SetLastWriteTimeUtc(_path, File.GetLastWriteTimeUtc(_path).AddMinutes(1));
                _cache.Open(_path).Dispose();
                // Only the newer entry is left to drop.
                _cache.Invalidate(_path);
                break;
            default:
                _cache.Dispose();
                break;
        }
    }

    // Reads the bodies too: they come from the file, while the metadata can already be in memory.
    private static void AssertReadable(PEFileLease lease)
    {
        var metadata = lease.File.Metadata;
        var method = metadata.MethodDefinitions.Select(metadata.GetMethodDefinition).First(m => m.RelativeVirtualAddress != 0);
        Assert.True(lease.File.GetMethodBody(method.RelativeVirtualAddress).GetILReader().Length > 0);
    }

    // An exclusive open fails while any handle on the file is left, on Windows and through file locks elsewhere.
    private bool IsClosed()
    {
        try
        {
            using var exclusive = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.None);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
