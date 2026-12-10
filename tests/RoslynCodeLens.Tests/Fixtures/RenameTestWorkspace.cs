using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;

namespace RoslynCodeLens.Tests.Fixtures;

/// <summary>
/// Opt-in capabilities for <see cref="RenameTestWorkspace"/>. Both are off by default so that
/// existing tests keep their cheap, hermetic corelib-only workspace.
/// </summary>
[Flags]
internal enum RenameTestWorkspaceOptions
{
    None = 0,

    /// <summary>
    /// Reference the full trusted-platform-assemblies closure instead of corelib alone.
    /// <para>
    /// Needed by any test that touches the BCL beyond <c>System.Private.CoreLib</c> — most
    /// importantly LINQ. With the corelib-only default, <c>System.Linq.Enumerable</c> does not
    /// exist in the compilation at all, so BCL extension methods are silently unresolvable and a
    /// test asserting "Where applies to List&lt;int&gt;" fails with the code under test blameless.
    /// </para>
    /// </summary>
    FrameworkReferences = 1,

    /// <summary>
    /// Parse with <see cref="LanguageVersion.Preview"/>. Documents are added as
    /// <see cref="SourceText"/>, so the parse options must be set on the ProjectInfo.
    /// C# 14 <c>extension</c> blocks happen to parse under the compiler's default language
    /// version too, but a test relying on that is relying on an SDK default; this states it.
    /// </summary>
    PreviewLanguage = 2,
}

/// <summary>
/// Builds an in-memory LoadedSolution + SymbolResolver from source strings.
/// Pass absolute paths as file names when a test needs apply-mode disk writes.
/// The multi-project overload adds projects in order, each referencing all
/// earlier ones (ProjectReference), so later projects are downstream dependents.
/// <see cref="CreateFromDisk"/> loads document text from the files themselves via
/// SourceText.From(stream) — capturing the on-disk encoding/BOM exactly the way
/// MSBuildWorkspace's file loader does — for tests that exercise encoding
/// preservation on the write path.
/// </summary>
internal static class RenameTestWorkspace
{
    /// <summary>Adds a generated syntax tree to each selected compilation without creating a project document.</summary>
    public static (LoadedSolution Loaded, SymbolResolver Resolver) WithGeneratedTree(
        (LoadedSolution Loaded, SymbolResolver Resolver) workspace, string filePath, string source, params string[] projects)
    {
        var generated = new LoadedSolution
        {
            Solution = workspace.Loaded.Solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(workspace.Loaded.Compilations.Select(
                pair => KeyValuePair.Create(pair.Key,
                    projects.Length == 0 || projects.Contains(workspace.Loaded.Solution.GetProject(pair.Key)!.Name)
                        ? pair.Value.AddSyntaxTrees(CSharpSyntaxTree.ParseText(source, path: filePath))
                        : pair.Value))),
        };
        return (generated, new SymbolResolver(generated));
    }

    /// <summary>Recompiles every project after defining <paramref name="symbols"/> in the parse options of <paramref name="project"/>.</summary>
    public static (LoadedSolution Loaded, SymbolResolver Resolver) WithPreprocessorSymbols(
        (LoadedSolution Loaded, SymbolResolver Resolver) workspace, string project, params string[] symbols)
    {
        var solution = workspace.Loaded.Solution;
        var target = solution.Projects.Single(p => p.Name == project);
        var parseOptions = target.ParseOptions as CSharpParseOptions ?? CSharpParseOptions.Default;
        solution = solution.WithProjectParseOptions(target.Id, parseOptions.WithPreprocessorSymbols(symbols));
        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(solution.ProjectIds.Select(
                id => KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };
        return (loaded, new SymbolResolver(loaded));
    }

    /// <summary>
    /// One project multi-targeted across <paramref name="frameworks"/>, as MSBuildWorkspace loads it: one compilation per
    /// target framework, named <c>Project(framework)</c>, with the same project file, assembly name and documents. Each
    /// target framework defines its own preprocessor symbols.
    /// </summary>
    public static (LoadedSolution Loaded, SymbolResolver Resolver) CreateMultiTargeted(
        string project, (string Framework, string[] Symbols)[] frameworks, params (string FilePath, string Source)[] files)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var projectIds = new List<ProjectId>();
        foreach (var (framework, symbols) in frameworks)
        {
            var projectId = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                    projectId, VersionStamp.Create(), $"{project}({framework})", project, LanguageNames.CSharp,
                    filePath: $"{project}/{project}.csproj",
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    parseOptions: CSharpParseOptions.Default.WithPreprocessorSymbols(symbols))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]));
            foreach (var (path, source) in files)
                solution = solution.AddDocument(DocumentId.CreateNewId(projectId), Path.GetFileName(path), source, filePath: path);

            projectIds.Add(projectId);
        }

        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(projectIds.Select(
                id => KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };
        return (loaded, new SymbolResolver(loaded));
    }

    /// <summary>
    /// Compilations with explicit assembly names, preprocessor symbols and documents, so one solution can mix plain projects
    /// with the target frameworks of a multi-targeted one: give those the same assembly name and project file, and name
    /// each <c>Project(framework)</c> as MSBuildWorkspace does. A target framework's own files are listed only under it.
    /// </summary>
    public static (LoadedSolution Loaded, SymbolResolver Resolver) CreateCompilations(
        params (string Name, string AssemblyName, string[] Symbols, (string FilePath, string Source)[] Files)[] compilations)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var projectIds = new List<ProjectId>();
        foreach (var (name, assemblyName, symbols, files) in compilations)
        {
            var projectId = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                    projectId, VersionStamp.Create(), name, assemblyName, LanguageNames.CSharp,
                    filePath: $"{assemblyName}/{assemblyName}.csproj",
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    parseOptions: CSharpParseOptions.Default.WithPreprocessorSymbols(symbols))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)]));
            foreach (var (path, source) in files)
                solution = solution.AddDocument(DocumentId.CreateNewId(projectId), Path.GetFileName(path), source, filePath: path);

            projectIds.Add(projectId);
        }

        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = new ConcurrentDictionary<ProjectId, Compilation>(projectIds.Select(
                id => KeyValuePair.Create(id, solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!))),
        };
        return (loaded, new SymbolResolver(loaded));
    }

    public static (LoadedSolution Loaded, SymbolResolver Resolver) Create(
        params (string FilePath, string Source)[] files)
        => Create(("RenameProj", files));

    public static (LoadedSolution Loaded, SymbolResolver Resolver) Create(
        params (string ProjectName, (string FilePath, string Source)[] Files)[] projects)
        => Create(RenameTestWorkspaceOptions.None, projects);

    /// <inheritdoc cref="Create(RenameTestWorkspaceOptions, ValueTuple{string, ValueTuple{string, string}[]}[])"/>
    public static (LoadedSolution Loaded, SymbolResolver Resolver) Create(
        RenameTestWorkspaceOptions options,
        params (string FilePath, string Source)[] files)
        => Create(options, ("RenameProj", files));

    /// <summary>
    /// As <see cref="Create(ValueTuple{string, string}[])"/>, but with the opt-in capabilities in
    /// <see cref="RenameTestWorkspaceOptions"/> — a full framework reference closure and/or
    /// preview-language parse options.
    /// </summary>
    public static (LoadedSolution Loaded, SymbolResolver Resolver) Create(
        RenameTestWorkspaceOptions options,
        params (string ProjectName, (string FilePath, string Source)[] Files)[] projects)
        => CreateCore(
            projects
                .Select(p => (p.ProjectName, p.Files
                    .Select(f => (f.FilePath, SourceText.From(f.Source)))
                    .ToArray()))
                .ToArray(),
            chainOnly: false,
            options);

    /// <summary>
    /// Projects in a STRICT chain: each references only its immediate predecessor, so the last
    /// project depends on the first transitively but not directly. The multi-project overload
    /// above cannot express this — it references every earlier project — which makes it unable to
    /// distinguish direct from transitive dependents.
    /// </summary>
    public static (LoadedSolution Loaded, SymbolResolver Resolver) CreateChain(
        params (string ProjectName, (string FilePath, string Source)[] Files)[] projects)
        => CreateCore(
            projects
                .Select(p => (p.ProjectName, p.Files
                    .Select(f => (f.FilePath, SourceText.From(f.Source)))
                    .ToArray()))
                .ToArray(),
            chainOnly: true);

    /// <summary>
    /// Single project whose documents are read from existing files on disk, so each
    /// document's SourceText carries the detected encoding (incl. BOM presence).
    /// </summary>
    public static (LoadedSolution Loaded, SymbolResolver Resolver) CreateFromDisk(
        params string[] filePaths)
        => CreateCore(("RenameProj", filePaths
            .Select(path =>
            {
                using var stream = File.OpenRead(path);
                return (path, SourceText.From(stream));
            })
            .ToArray()));

    private static (LoadedSolution Loaded, SymbolResolver Resolver) CreateCore(
        params (string ProjectName, (string FilePath, SourceText Text)[] Files)[] projects)
        => CreateCore(projects, chainOnly: false);

    private static (LoadedSolution Loaded, SymbolResolver Resolver) CreateCore(
        (string ProjectName, (string FilePath, SourceText Text)[] Files)[] projects,
        bool chainOnly,
        RenameTestWorkspaceOptions options = RenameTestWorkspaceOptions.None)
    {
        IReadOnlyList<MetadataReference> references =
            options.HasFlag(RenameTestWorkspaceOptions.FrameworkReferences)
                ? FrameworkReferences.Value
                : [MetadataReference.CreateFromFile(typeof(object).Assembly.Location)];
        var parseOptions = options.HasFlag(RenameTestWorkspaceOptions.PreviewLanguage)
            ? new CSharpParseOptions(LanguageVersion.Preview)
            : null;

        var workspace = new AdhocWorkspace();
        var solution = workspace.CurrentSolution;
        var projectIds = new List<ProjectId>();

        foreach (var (projectName, files) in projects)
        {
            var projectId = ProjectId.CreateNewId();
            var projectInfo = ProjectInfo.Create(
                    projectId, VersionStamp.Create(), projectName, projectName, LanguageNames.CSharp,
                    compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary),
                    parseOptions: parseOptions)
                .WithMetadataReferences(references)
                .WithProjectReferences(
                    (chainOnly ? projectIds.TakeLast(1) : projectIds)
                        .Select(id => new ProjectReference(id)));

            solution = solution.AddProject(projectInfo);
            foreach (var (path, text) in files)
            {
                solution = solution.AddDocument(
                    DocumentId.CreateNewId(projectId), Path.GetFileName(path),
                    text, filePath: path);
            }

            projectIds.Add(projectId);
        }

        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var projectId in projectIds)
        {
            compilations[projectId] = solution.GetProject(projectId)!
                .GetCompilationAsync().GetAwaiter().GetResult()!;
        }

        var loaded = new LoadedSolution
        {
            Solution = solution,
            Compilations = compilations,
        };
        return (loaded, new SymbolResolver(loaded));
    }

    /// <summary>
    /// The full trusted-platform-assemblies closure of the test host, built once and shared —
    /// reading ~175 assemblies per workspace would dominate test time.
    /// </summary>
    private static readonly Lazy<IReadOnlyList<MetadataReference>> FrameworkReferences =
        new(() => ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.Ordinal))
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p))
            .ToList());
}
