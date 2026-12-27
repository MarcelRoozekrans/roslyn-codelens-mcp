using System.Collections.Concurrent;
using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;
using RoslynCodeLens.Security;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// get_code_fixes loads and runs code fix providers from the solution's analyzer references, so the analyzer
/// allowlist applies to them as it does to the analyzers: trust in a solution does not cover a DLL that is
/// checked into it outside bin and obj.
/// </summary>
public class GetCodeFixesAllowlistTests : IDisposable
{
    private readonly string _solutionDir = Path.Combine(Path.GetTempPath(), "rcl-fix-allowlist", Guid.NewGuid().ToString("N"));
    private readonly string _assemblyName = $"FixProvider{Guid.NewGuid():N}";

    public GetCodeFixesAllowlistTests() => Directory.CreateDirectory(_solutionDir);
    public void Dispose() { try { Directory.Delete(_solutionDir, recursive: true); } catch { /* the loaded DLL is locked on Windows */ } }

    [Theory]
    [InlineData("nuget-and-solution-bin", "tools", false)]
    [InlineData("nuget-and-solution-bin", "tools/bin", true)]
    [InlineData("strict", "tools/bin", false)]
    [InlineData("all", "tools", true)]
    public async Task GetCodeFixes_LoadsAProviderOnlyFromAnAllowedLocation(string policy, string directory, bool allowed)
    {
        var fixes = await GetFixesAsync(policy, EmitProvider(Path.Combine(_solutionDir, directory)));

        Assert.Equal(allowed ? ["Fix from the DLL"] : [], fixes);
        // Loading alone can run code, through a module initializer, so a skipped DLL must not be loaded either.
        Assert.Equal(allowed, AppDomain.CurrentDomain.GetAssemblies()
            .Any(a => string.Equals(a.GetName().Name, _assemblyName, StringComparison.Ordinal)));
    }

    private async Task<IReadOnlyList<string>> GetFixesAsync(string policy, string providerPath)
    {
        var solutionPath = Path.Combine(_solutionDir, "App.sln");
        var filePath = Path.Combine(_solutionDir, "C.cs");
        var projectId = ProjectId.CreateNewId();

        using var workspace = new AdhocWorkspace();
        var solution = workspace
            .AddSolution(SolutionInfo.Create(SolutionId.CreateNewId(), VersionStamp.Create(), solutionPath))
            .AddProject(ProjectInfo.Create(projectId, VersionStamp.Create(), "App", "App", LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                metadataReferences: [TestReferences.CoreLib],
                analyzerReferences: [new AnalyzerFileReference(providerPath, new Loader())]))
            .AddDocument(DocumentId.CreateNewId(projectId), "C.cs", "class C { void M() { int unused; } }", filePath: filePath);
        var compilation = await solution.GetProject(projectId)!.GetCompilationAsync();
        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation> { [projectId] = compilation! },
        };

        var trustStore = new TrustStore(Path.Combine(_solutionDir, "trust.json"));
        trustStore.AddSessionTrust(solutionPath);
        var allowlist = new AnalyzerAllowlist(policy, AnalyzerAllowlist.DefaultNugetGlobal(), dotnetSdkRoot: null);

        var fixes = await GetCodeFixesLogic.ExecuteAsync(
            loaded, new SymbolResolver(loaded), "CS0168", filePath, 1, trustStore, allowlist, CancellationToken.None);
        return fixes.Select(f => f.Title).ToList();
    }

    private string EmitProvider(string directory)
    {
        const string source = """
            using System.Collections.Immutable;
            using System.Threading.Tasks;
            using Microsoft.CodeAnalysis;
            using Microsoft.CodeAnalysis.CodeActions;
            using Microsoft.CodeAnalysis.CodeFixes;
            using Microsoft.CodeAnalysis.Text;

            [ExportCodeFixProvider(LanguageNames.CSharp)]
            public sealed class Provider : CodeFixProvider
            {
                public override ImmutableArray<string> FixableDiagnosticIds => ImmutableArray.Create("CS0168");

                public override Task RegisterCodeFixesAsync(CodeFixContext context)
                {
                    context.RegisterCodeFix(CodeAction.Create("Fix from the DLL", async ct =>
                    {
                        var text = await context.Document.GetTextAsync(ct);
                        return context.Document.WithText(text.Replace(new TextSpan(0, 0), "// fixed "));
                    }, "fix"), context.Diagnostics);
                    return Task.CompletedTask;
                }
            }
            """;

        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, _assemblyName + ".dll");
        var result = CSharpCompilation.Create(_assemblyName, [CSharpSyntaxTree.ParseText(source)],
            TestReferences.TrustedPlatformAssemblies,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)).Emit(path);
        Assert.True(result.Success, string.Join(Environment.NewLine, result.Diagnostics));
        return path;
    }

    private sealed class Loader : IAnalyzerAssemblyLoader
    {
        public void AddDependencyLocation(string fullPath) { }
        public Assembly LoadFromPath(string fullPath) => Assembly.LoadFrom(fullPath);
    }
}
