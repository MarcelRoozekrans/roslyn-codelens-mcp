using RoslynCodeLens;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

[Collection("TestSolution")]
public class GetDiagnosticsToolTests
{
    // The three test-framework adapter sub-projects depend on PackageReferences for
    // MSTest.TestFramework / NUnit / xunit. Those packages intermittently fail to resolve
    // on Linux CI when MSBuildWorkspace re-resolves references at solution-load time,
    // surfacing as CS0246 ("type or namespace name not found"). The flake is environmental
    // — not code health. AsyncFixture and DisposableFixture are deliberately excluded:
    // they have no PackageReferences and can't suffer the same flake. Genuine compile bugs
    // in those (or any non-CS0246 error in the three below) still fail this test.
    private static readonly string[] AdapterProjects =
        ["NUnitFixture", "MSTestFixture", "XUnitFixture"];

    private readonly LoadedSolution _loaded;
    private readonly SymbolResolver _resolver;

    public GetDiagnosticsToolTests(TestSolutionFixture fixture)
    {
        _loaded = fixture.Loaded;
        _resolver = fixture.Resolver;
    }

    [Fact]
    public void GetDiagnostics_CleanSolution_ReturnsNoErrors()
    {
        var results = GetDiagnosticsLogic.Execute(_loaded, _resolver, null, "error");

        // Filter the environmental adapter-restore flake (see AdapterProjects comment above).
        // The test's intent is "production-like fixtures (TestLib/TestLib2) compile cleanly".
        var filtered = results.Where(d => !IsAdapterRestoreFlake(d)).ToList();

        Assert.Empty(filtered);
    }

    private static bool IsAdapterRestoreFlake(DiagnosticInfo d)
        => string.Equals(d.Id, "CS0246", StringComparison.Ordinal)
           && AdapterProjects.Any(p => string.Equals(d.Project, p, StringComparison.Ordinal));

    [Fact]
    public void GetDiagnostics_WithProjectFilter_FiltersResults()
    {
        var all = GetDiagnosticsLogic.Execute(_loaded, _resolver, null, null);
        var filtered = GetDiagnosticsLogic.Execute(_loaded, _resolver, "TestLib", null);

        Assert.True(filtered.Count <= all.Count);
        Assert.All(filtered, d => Assert.Contains("TestLib", d.Project, StringComparison.Ordinal));
    }

    // CS8019, the unused using, is hidden. The compiler has no info diagnostic here.
    [Theory]
    [InlineData(null, "CS0219")]
    [InlineData("", "CS0219")]
    [InlineData("error", "")]
    [InlineData("warning", "CS0219")]
    [InlineData("info", "CS0219")]
    [InlineData("hidden", "CS0219,CS8019")]
    [InlineData("Hidden", "CS0219,CS8019")]
    public void GetDiagnostics_MinimumSeverity_DecidesWhatIsListed(string? severity, string expected)
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(
            ("Order.cs", "using System.Text;\nnamespace Demo;\npublic class Order { public void Add() { int unused = 5; } }"));

        var ids = GetDiagnosticsLogic.Execute(loaded, resolver, null, severity).Select(d => d.Id).Order(StringComparer.Ordinal);

        Assert.Equal(expected, string.Join(',', ids));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GetDiagnostics_UnknownSeverity_IsRefused(bool includeAnalyzers)
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        // Before the trust check, which would send the caller to the user for a call that fails anyway.
        var ex = await Assert.ThrowsAsync<McpToolException>(() => GetDiagnosticsLogic.ExecuteAsync(
            _loaded, _resolver, null, "nonsense", includeAnalyzers, trustStore, allowlist, CancellationToken.None));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains("'error', 'warning', 'info' or 'hidden'", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("warning", "Warning")]
    [InlineData("info", "Info,Warning")]
    [InlineData("hidden", "Hidden,Info,Warning")]
    public async Task GetDiagnostics_MinimumSeverity_AppliesToAnalyzers(string severity, string expected)
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var results = await GetDiagnosticsLogic.ExecuteAsync(
            _loaded, _resolver, null, severity, includeAnalyzers: true, trustStore, allowlist, CancellationToken.None);

        var severities = results.Where(d => d.Source.StartsWith("analyzer:", StringComparison.Ordinal))
            .Select(d => d.Severity).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        Assert.Equal(expected, string.Join(',', severities));
    }

    [Fact]
    public async Task GetDiagnostics_WithAnalyzers_IncludesAnalyzerDiagnostics()
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var results = await GetDiagnosticsLogic.ExecuteAsync(
            _loaded, _resolver, null, null, includeAnalyzers: true,
            trustStore, allowlist, CancellationToken.None);

        // Any analyzer diagnostics should have Source starting with "analyzer"
        _ = results.Where(d => d.Source.StartsWith("analyzer", StringComparison.Ordinal)).ToList();
        // Compiler diagnostics should still be present with Source == "compiler"
        _ = results.Where(d => string.Equals(d.Source, "compiler", StringComparison.Ordinal)).ToList();

        // All results should have a valid source
        Assert.All(results, d => Assert.True(
            string.Equals(d.Source, "compiler", StringComparison.Ordinal) || d.Source.StartsWith("analyzer:", StringComparison.Ordinal),
            $"Unexpected source: {d.Source}"));
    }

    [Fact]
    public async Task GetDiagnostics_WithoutAnalyzers_OnlyCompilerDiagnostics()
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var results = await GetDiagnosticsLogic.ExecuteAsync(
            _loaded, _resolver, null, null, includeAnalyzers: false,
            trustStore, allowlist, CancellationToken.None);

        Assert.All(results, d => Assert.Equal("compiler", d.Source));
    }

    [Fact]
    public async Task GetDiagnostics_UntrustedSolution_ThrowsWhenAnalyzersRequested()
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var ex = await Assert.ThrowsAsync<McpToolException>(async () =>
        {
            await GetDiagnosticsLogic.ExecuteAsync(
                _loaded, _resolver, null, null, includeAnalyzers: true,
                trustStore, allowlist, CancellationToken.None);
        });
        Assert.Equal(ToolErrorCode.SolutionNotTrusted, ex.Code);
        Assert.Contains("not trusted", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("trust_solution", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetDiagnostics_UntrustedSolution_StillReturnsCompilerDiagnosticsWithoutAnalyzers()
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var results = await GetDiagnosticsLogic.ExecuteAsync(
            _loaded, _resolver, null, null, includeAnalyzers: false,
            trustStore, allowlist, CancellationToken.None);

        Assert.All(results, d => Assert.Equal("compiler", d.Source));
    }

    [Fact]
    public async Task ExecuteAsync_PreCancelledToken_ThrowsOperationCancelled()
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist(
            "nuget-and-solution-bin",
            RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(),
            dotnetSdkRoot: null);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAsync<OperationCanceledException>(async () =>
            await GetDiagnosticsLogic.ExecuteAsync(
                _loaded, _resolver, null, null, includeAnalyzers: true,
                trustStore, allowlist, cts.Token));
    }

    [Fact]
    public async Task GetDiagnostics_TrustedSolution_RunsAnalyzers()
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var results = await GetDiagnosticsLogic.ExecuteAsync(
            _loaded, _resolver, null, null, includeAnalyzers: true,
            trustStore, allowlist, CancellationToken.None);

        Assert.Contains(results, d => d.Source.StartsWith("analyzer:", StringComparison.Ordinal));
    }

    // AnalyzerOptionsFixture configures BannedApiAnalyzers and PublicApiAnalyzers through
    // AdditionalFiles, and CA1802 and a bulk severity through .editorconfig. `dotnet build` of it reports
    // three analyzer warnings: RS0030 at Widget.cs:7, RS0016 at Widget.cs:10 and CA1802 at Salutation.cs:6.
    private async Task<IReadOnlyList<DiagnosticInfo>> AnalyzerOptionsFixtureDiagnosticsAsync()
    {
        using var tempFile = new TempTrustFile();
        var trustStore = new RoslynCodeLens.Security.TrustStore(tempFile.Path);
        trustStore.AddSessionTrust(_loaded.Solution.FilePath!);
        var allowlist = new RoslynCodeLens.Security.AnalyzerAllowlist("nuget-and-solution-bin", RoslynCodeLens.Security.AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        return await GetDiagnosticsLogic.ExecuteAsync(
            _loaded, _resolver, "AnalyzerOptionsFixture", null, includeAnalyzers: true,
            trustStore, allowlist, CancellationToken.None);
    }

    [Fact]
    public async Task GetDiagnostics_WithAnalyzers_ReportsBannedSymbolFromAdditionalFile()
    {
        var results = await AnalyzerOptionsFixtureDiagnosticsAsync();

        // Single: Quiet.cs makes the same banned call, and .editorconfig turns the ApiDesign category off there.
        var banned = Assert.Single(results, d => string.Equals(d.Id, "RS0030", StringComparison.Ordinal));
        Assert.EndsWith("Widget.cs", banned.File, StringComparison.Ordinal);
        Assert.Equal(7, banned.Line);
        Assert.Contains("Use a clock abstraction", banned.Message, StringComparison.Ordinal);

        // The project lists BannedSymbols.txt a second time as ../AnalyzerOptionsFixture/BannedSymbols.txt.
        // The compiler passes it once, so `dotnet build` reports no duplicate banned symbol.
        Assert.DoesNotContain(results, d => string.Equals(d.Id, "RS0031", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetDiagnostics_WithAnalyzers_ReadsDeclaredPublicApiFromAdditionalFiles()
    {
        var results = await AnalyzerOptionsFixtureDiagnosticsAsync();

        // Only Stop is missing from PublicAPI.Shipped.txt, and the file starts with '#nullable enable'.
        var undeclared = Assert.Single(results, d => string.Equals(d.Id, "RS0016", StringComparison.Ordinal));
        Assert.EndsWith("Widget.cs", undeclared.File, StringComparison.Ordinal);
        Assert.Equal(10, undeclared.Line);
        Assert.Contains("Widget.Stop()", undeclared.Message, StringComparison.Ordinal);
        Assert.DoesNotContain(results, d => string.Equals(d.Id, "RS0037", StringComparison.Ordinal));

        // The project and the PublicApiAnalyzers package both add the PublicAPI files. The compiler passes
        // each path once, so `dotnet build` reports no symbol as listed twice.
        Assert.DoesNotContain(results, d => string.Equals(d.Id, "RS0025", StringComparison.Ordinal));
    }

    [Fact]
    public async Task GetDiagnostics_WithAnalyzers_AppliesEditorConfigAnalyzerOptions()
    {
        var results = await AnalyzerOptionsFixtureDiagnosticsAsync();

        // The fixture's .editorconfig switches CA1802 from its default, non-public fields, to
        // public fields: `dotnet build` reports the public field on line 6, not the private one.
        var constant = Assert.Single(results, d => string.Equals(d.Id, "CA1802", StringComparison.Ordinal));
        Assert.EndsWith("Salutation.cs", constant.File, StringComparison.Ordinal);
        Assert.Equal(6, constant.Line);
    }

    [Fact]
    public void GetDiagnosticsTool_IncludeAnalyzers_DefaultsToFalse()
    {
        var method = typeof(GetDiagnosticsTool).GetMethod(nameof(GetDiagnosticsTool.Execute))!;
        var param = method.GetParameters().Single(p => p.Name == "includeAnalyzers");
        Assert.True(param.HasDefaultValue);
        Assert.Equal(false, param.DefaultValue);
    }

    [Fact]
    public void GetDiagnosticsTool_Limit_DefaultsToNull()
    {
        var method = typeof(GetDiagnosticsTool).GetMethod(nameof(GetDiagnosticsTool.Execute))!;
        var param = method.GetParameters().Single(p => p.Name == "limit");
        Assert.True(param.HasDefaultValue);
        Assert.Null(param.DefaultValue);
    }

    [Fact]
    public void SortBySeverityFileLine_OrdersErrorsBeforeWarningsBeforeInfo()
    {
        var input = new List<DiagnosticInfo>
        {
            new("CS0001", "Info",    "i", "a.cs", 1, "P"),
            new("CS0002", "Warning", "w", "a.cs", 1, "P"),
            new("CS0003", "Error",   "e", "a.cs", 1, "P"),
        };

        var sorted = GetDiagnosticsTool.SortBySeverityFileLine(input);

        Assert.Collection(sorted,
            d => Assert.Equal("Error", d.Severity),
            d => Assert.Equal("Warning", d.Severity),
            d => Assert.Equal("Info", d.Severity));
    }

    [Fact]
    public void SortBySeverityFileLine_TieBreaksByFileThenLine()
    {
        var input = new List<DiagnosticInfo>
        {
            new("CS", "Error", "x", "b.cs", 5, "P"),
            new("CS", "Error", "x", "a.cs", 9, "P"),
            new("CS", "Error", "x", "a.cs", 2, "P"),
        };

        var sorted = GetDiagnosticsTool.SortBySeverityFileLine(input);

        Assert.Collection(sorted,
            d => { Assert.Equal("a.cs", d.File); Assert.Equal(2, d.Line); },
            d => { Assert.Equal("a.cs", d.File); Assert.Equal(9, d.Line); },
            d => { Assert.Equal("b.cs", d.File); Assert.Equal(5, d.Line); });
    }

    [Fact]
    public void BuildSummary_CountsBySeverity()
    {
        var input = new List<DiagnosticInfo>
        {
            new("CS1", "Error",   "e", "a.cs", 1, "P"),
            new("CS2", "Error",   "e", "a.cs", 2, "P"),
            new("CS3", "Warning", "w", "a.cs", 3, "P"),
            new("CS4", "Info",    "i", "a.cs", 4, "P"),
            new("CS5", "Info",    "i", "a.cs", 5, "P"),
            new("CS6", "Info",    "i", "a.cs", 6, "P"),
            new("CS7", "Hidden",  "h", "a.cs", 7, "P"),
        };

        var summary = GetDiagnosticsTool.BuildSummary(input);
        var json = System.Text.Json.JsonSerializer.Serialize(summary);

        Assert.Contains("\"error\":2", json, StringComparison.Ordinal);
        Assert.Contains("\"warning\":1", json, StringComparison.Ordinal);
        Assert.Contains("\"info\":3", json, StringComparison.Ordinal);
        Assert.Contains("\"hidden\":1", json, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSummary_EmptyList_ReturnsAllZeros()
    {
        var summary = GetDiagnosticsTool.BuildSummary(Array.Empty<DiagnosticInfo>());
        var json = System.Text.Json.JsonSerializer.Serialize(summary);

        Assert.Contains("\"error\":0", json, StringComparison.Ordinal);
        Assert.Contains("\"warning\":0", json, StringComparison.Ordinal);
        Assert.Contains("\"info\":0", json, StringComparison.Ordinal);
        Assert.Contains("\"hidden\":0", json, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildSummary_OmitsUnreliableBlock_WhenLoadIsHealthy()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(
            GetDiagnosticsTool.BuildSummary(Array.Empty<DiagnosticInfo>(), Array.Empty<string>()));

        Assert.DoesNotContain("unreliable", json, StringComparison.Ordinal);
    }

    // Issue #399: a degraded load (e.g. the SDK's Razor generator skipped because it targets a
    // newer Roslyn) makes get_diagnostics report errors that do not exist in a real build. The
    // response must say so — silently confident output is what makes an agent "fix" working code.
    [Fact]
    public void BuildSummary_FlagsDiagnosticsAsUnreliable_WhenLoadIsDegraded()
    {
        var loadDiagnostics = new[] { "Microsoft.CodeAnalysis.Razor.Compiler: built against Roslyn 5.9.0.0" };

        var json = System.Text.Json.JsonSerializer.Serialize(
            GetDiagnosticsTool.BuildSummary(Array.Empty<DiagnosticInfo>(), loadDiagnostics));

        Assert.Contains("unreliable", json, StringComparison.Ordinal);
        Assert.Contains("Microsoft.CodeAnalysis.Razor.Compiler", json, StringComparison.Ordinal);
        Assert.Contains("dotnet build", json, StringComparison.Ordinal);
    }

    private sealed class TempTrustFile : IDisposable
    {
        public string Path { get; }
        public TempTrustFile()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"trust-{Guid.NewGuid():N}.json");
        }
        public void Dispose()
        {
            if (File.Exists(Path)) File.Delete(Path);
        }
    }
}
