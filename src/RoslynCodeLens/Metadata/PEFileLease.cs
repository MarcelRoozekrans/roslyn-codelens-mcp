using ICSharpCode.Decompiler.Metadata;

namespace RoslynCodeLens.Metadata;

/// <summary>A reader's hold on a file of <see cref="PEFileCache"/>. Do not use <see cref="File"/> after disposing it.</summary>
public sealed class PEFileLease : IDisposable
{
    private Action? _release;

    internal PEFileLease(PEFile file, Action release)
    {
        File = file;
        _release = release;
    }

    public PEFile File { get; }

    public void Dispose() => Interlocked.Exchange(ref _release, null)?.Invoke();
}
