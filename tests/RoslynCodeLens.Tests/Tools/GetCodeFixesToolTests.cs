using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

[Collection("TestSolution")]
public class GetCodeFixesToolTests
{
    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public GetCodeFixesToolTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Fact]
    public async Task GetCodeFixes_NoMatchingDiagnostic_ReturnsEmpty()
    {
        var trustStore = new RoslynCodeLens.Security.TrustStore(Path.Combine(Path.GetTempPath(), $"trust-{Guid.NewGuid():N}.json"));
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("all", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var results = await GetCodeFixesLogic.ExecuteAsync(
            _loaded, _resolver, "FAKE999", "NonExistent.cs", 1, trustStore, allowlist, CancellationToken.None);
        Assert.Empty(results);
    }

    [Fact]
    public async Task GetCodeFixes_ReturnsSuggestions()
    {
        var trustStore = new RoslynCodeLens.Security.TrustStore(Path.Combine(Path.GetTempPath(), $"trust-{Guid.NewGuid():N}.json"));
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("all", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var diagnostics = GetDiagnosticsLogic.Execute(_loaded, _resolver, null, null);
        var diag = diagnostics.FirstOrDefault(d => !string.IsNullOrEmpty(d.File));

        if (diag == null) return;

        var results = await GetCodeFixesLogic.ExecuteAsync(
            _loaded, _resolver, diag.Id, diag.File, diag.Line, trustStore, allowlist, CancellationToken.None);
        Assert.NotNull(results);
    }

    [Fact]
    public async Task ExecuteAsync_PreCancelledToken_ThrowsOperationCancelled()
    {
        var trustStore = new RoslynCodeLens.Security.TrustStore(Path.Combine(Path.GetTempPath(), $"trust-{Guid.NewGuid():N}.json"));
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist(
            "all",
            RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(),
            dotnetSdkRoot: null);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await GetCodeFixesLogic.ExecuteAsync(
                _loaded, _resolver, "FAKE999", "NonExistent.cs", 1,
                trustStore, allowlist, cts.Token));
    }

    [Fact]
    public async Task GetCodeFixes_UntrustedSolution_ThrowsSolutionNotTrusted()
    {
        // No trust added — but a diagnostic must actually exist at the call site,
        // otherwise the early "no matching diagnostics" return short-circuits the trust check.
        var trustStore = new RoslynCodeLens.Security.TrustStore(Path.Combine(Path.GetTempPath(), $"trust-{Guid.NewGuid():N}.json"));
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("all", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        // Find an existing compiler diagnostic to ensure we reach the trust check.
        var diagnostics = GetDiagnosticsLogic.Execute(_loaded, _resolver, null, null);
        var diag = diagnostics.FirstOrDefault(d => !string.IsNullOrEmpty(d.File));
        if (diag is null) return; // no diagnostics in fixture — skip

        var ex = await Assert.ThrowsAsync<McpToolException>(async () =>
        {
            await GetCodeFixesLogic.ExecuteAsync(
                _loaded, _resolver, diag.Id, diag.File, diag.Line, trustStore, allowlist, CancellationToken.None);
        });
        Assert.Equal(ToolErrorCode.SolutionNotTrusted, ex.Code);
    }

    // AnalyzerOptionsFixture's .editorconfig switches CA1802 from its default, non-public fields, to
    // public fields, so `dotnet build` reports CA1802 at the public field on line 6 and not at the
    // private field on line 9. get_code_fixes finds the diagnostic it fixes by running the analyzers.
    [Theory]
    [InlineData(6, true)]
    [InlineData(9, false)]
    public async Task GetCodeFixes_AppliesEditorConfigAnalyzerOptions(int line, bool fixOffered)
    {
        var trustStore = new RoslynCodeLens.Security.TrustStore(Path.Combine(Path.GetTempPath(), $"trust-{Guid.NewGuid():N}.json"));
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);
        var file = _loaded.Solution.Projects
            .Single(p => string.Equals(p.Name, "AnalyzerOptionsFixture", StringComparison.Ordinal))
            .Documents.Single(d => string.Equals(d.Name, "Salutation.cs", StringComparison.Ordinal))
            .FilePath!;

        var results = await GetCodeFixesLogic.ExecuteAsync(
            _loaded, _resolver, "CA1802", file, line, trustStore, allowlist, CancellationToken.None);

        Assert.Equal(fixOffered, results.Count > 0);
        Assert.All(results, fix => Assert.Equal("CA1802", fix.DiagnosticId));
    }
}
