namespace RoslynCodeLens.Tests;

/// <summary>
/// A test about paths that differ only in casing. They name one file on Windows and macOS, which report the test as
/// skipped instead of a pass that checked nothing.
/// </summary>
internal sealed class CaseSensitivePathsFactAttribute : FactAttribute
{
    public CaseSensitivePathsFactAttribute()
    {
        if (OperatingSystem.IsWindows() || OperatingSystem.IsMacOS())
            Skip = "Paths that differ only in casing name one file here.";
    }
}
