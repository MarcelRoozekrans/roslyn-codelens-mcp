namespace RoslynCodeLens.Tests;

/// <summary>
/// A test about one file named in two casings, as on Windows and macOS. The opposite of
/// <see cref="CaseSensitivePathsFactAttribute"/>.
/// </summary>
internal sealed class CaseInsensitivePathsFactAttribute : FactAttribute
{
    public CaseInsensitivePathsFactAttribute()
    {
        if (!OperatingSystem.IsWindows() && !OperatingSystem.IsMacOS())
            Skip = "Paths that differ only in casing name two files here.";
    }
}
