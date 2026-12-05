namespace AnalyzerOptionsFixture;

internal static class Quiet
{
    // Banned, but .editorconfig turns the ApiDesign category off in this file, so no RS0030.
    internal static System.DateTime Read() => System.DateTime.Now;
}
