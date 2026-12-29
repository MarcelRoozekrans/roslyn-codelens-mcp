using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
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

    // A build can replace a file and keep its timestamp. The reader that found the wrong build then drops the entry and
    // reads again, and a slower call can store the old file in the meantime (#864).
    [ReplaceOpenFileFact]
    public async Task Open_WhenASlowerCallStoresAnOlderFile_ReturnsTheFileItRead()
    {
        var timeout = TimeSpan.FromSeconds(30);
        var older = ModuleVersion(_path);
        using var olderRead = new ManualResetEventSlim();
        using var storeOlder = new ManualResetEventSlim();
        // The hooks do not throw, which would leave the file that was just read open. Their results are checked below.
        var waitedForNewer = false;
        var olderStoredFirst = false;
        _cache.FileReadForTest = () =>
        {
            olderRead.Set();
            waitedForNewer = storeOlder.Wait(timeout);
        };
        var slower = Task.Run(() => _cache.Open(_path));
        try
        {
            Assert.True(olderRead.Wait(timeout));

            ReplaceKeepingTimestamp(typeof(PEFileCache).Assembly.Location);
            var newer = ModuleVersion(_path);
            Assert.NotEqual(older, newer);
            _cache.Invalidate(_path);
            _cache.FileReadForTest = () =>
            {
                storeOlder.Set();
                olderStoredFirst = Task.WaitAny([slower], timeout) == 0;
            };
            using var reread = _cache.Open(_path);
            _cache.FileReadForTest = null;

            Assert.True(olderStoredFirst);
            Assert.Equal(newer, ModuleVersion(reread));
            AssertReadable(reread);
            // The slower call still reads the file that was replaced in the cache.
            var replaced = await slower;
            Assert.True(waitedForNewer);
            Assert.Equal(older, ModuleVersion(replaced));
            AssertReadable(replaced);
            using var next = _cache.Open(_path);
            Assert.Same(reread.File, next.File);
        }
        finally
        {
            // Also after a failed assertion: the slower call would be left waiting, with its file open.
            storeOlder.Set();
            (await slower).Dispose();
        }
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

    private void ReplaceKeepingTimestamp(string source)
    {
        var timestamp = File.GetLastWriteTimeUtc(_path);
        File.Delete(_path);
        File.Copy(source, _path);
        File.SetLastWriteTimeUtc(_path, timestamp);
    }

    private static Guid ModuleVersion(string path)
    {
        using var reader = new PEReader(File.OpenRead(path));
        return ModuleVersion(reader.GetMetadataReader());
    }

    private static Guid ModuleVersion(PEFileLease lease) => ModuleVersion(lease.File.Metadata);

    private static Guid ModuleVersion(MetadataReader metadata) => metadata.GetGuid(metadata.GetModuleDefinition().Mvid);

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
