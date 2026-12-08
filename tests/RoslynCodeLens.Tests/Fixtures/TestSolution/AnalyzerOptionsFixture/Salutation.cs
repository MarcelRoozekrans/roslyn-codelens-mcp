namespace AnalyzerOptionsFixture;

public class Salutation
{
    // Reported: .editorconfig points CA1802 at public fields.
    public static readonly string Default = "hello";

    // Not reported, although CA1802 reports it without the .editorconfig option.
    private static readonly string Greeting = "hi";

    public string Text() => Greeting;
}
