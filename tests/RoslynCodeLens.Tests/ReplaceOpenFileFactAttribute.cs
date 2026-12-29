namespace RoslynCodeLens.Tests;

/// <summary>A test that replaces an assembly while it is open, which Windows refuses.</summary>
internal sealed class ReplaceOpenFileFactAttribute : FactAttribute
{
    public ReplaceOpenFileFactAttribute()
    {
        if (OperatingSystem.IsWindows())
            Skip = "An open assembly cannot be replaced on Windows.";
    }
}
