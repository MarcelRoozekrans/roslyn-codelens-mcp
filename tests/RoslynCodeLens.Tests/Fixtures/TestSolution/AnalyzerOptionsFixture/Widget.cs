namespace AnalyzerOptionsFixture;

// PublicAPI.Shipped.txt declares every public member here except Stop.
public class Widget
{
    // BannedSymbols.txt bans DateTime.Now, so BannedApiAnalyzers reports RS0030 here.
    public System.DateTime Run() => System.DateTime.Now;

    // Not declared, so PublicApiAnalyzers reports RS0016 here, and only here.
    public void Stop() { }
}
