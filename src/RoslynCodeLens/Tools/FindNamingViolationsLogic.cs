using System.Collections.Immutable;
using System.Globalization;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Naming violations from one of two sources, chosen per file. A file whose analyzer config (.editorconfig or a global
/// config) sets any <c>dotnet_naming_rule.*</c> key gets Roslyn's own IDE1006 analysis with those rules
/// (<see cref="EditorConfigSource"/>). Every other file gets the built-in .NET conventions (<see cref="BuiltInSource"/>).
/// A symbol is judged by the file of its first source location, which is where IDE1006 reports it, as compiled in its
/// own project: a file linked into several projects can be configured in one and not in another.
/// </summary>
public static class FindNamingViolationsLogic
{
    public const string EditorConfigSource = "editorconfig";
    public const string BuiltInSource = "built-in";

    private const string NamingRuleKeyPrefix = "dotnet_naming_rule.";

    public static IReadOnlyList<NamingViolation> Execute(LoadedSolution loaded, SymbolResolver resolver, string? project)
    {
        var filter = ProjectSelector.Create(loaded.Solution, project);
        var configuredByProject = FindConfiguredFiles(loaded, resolver, filter);
        var configuredByAssembly = ByAssemblyName(loaded, configuredByProject);
        var results = new List<NamingViolation>();

        if (configuredByProject.Count > 0)
            AddEditorConfigViolations(loaded, resolver, configuredByProject, results);

        // Every target framework's version of a type is checked, and a declaration they share is reported once.
        var reported = new ReportedDeclarations(resolver, results);
        foreach (var type in resolver.InstancesIn(filter).SelectMany(instances => instances))
        {
            if (type.IsImplicitlyDeclared)
                continue;

            // The project of this instance of the type, not of the file: a linked file is in several projects, and each
            // compiles it under its own rules.
            var projectName = resolver.GetProjectName(type);
            var configuredFiles = type.ContainingAssembly is { } assembly
                && configuredByAssembly.TryGetValue(assembly.Name, out var files)
                    ? files
                    : NoFiles;

            // A C# 14 extension block is a type without a name of its own; its members are still checked below.
            if (type.CanBeReferencedByName && !IsConfigured(type, configuredFiles))
                CheckTypeNaming(type, projectName, reported);

            // Check members
            CheckMembers(type, projectName, configuredFiles, reported);
        }

        return results;
    }

    private static readonly HashSet<string> NoFiles = [];

    // ---- .editorconfig: Roslyn's IDE1006 ---------------------------------------------------------------------------

    /// <summary>
    /// Per project that passes the <paramref name="filter"/>, the paths of the source files whose analyzer config
    /// in that project sets at least one naming rule. Per project, because a global config belongs to one project and a
    /// linked file is in several: a file configured only by a filtered-out project gets the built-in rules.
    /// </summary>
    private static Dictionary<Project, HashSet<string>> FindConfiguredFiles(
        LoadedSolution loaded, SymbolResolver resolver, ProjectSelector filter)
    {
        var configured = new Dictionary<Project, HashSet<string>>();
        foreach (var (project, compilation) in CompilationsInStableOrder(loaded))
        {
            if (!filter.Matches(resolver.GetProjectName(project.Id)))
                continue;

            var provider = project.AnalyzerOptions.AnalyzerConfigOptionsProvider;
            var files = compilation.SyntaxTrees
                .Where(tree => provider.GetOptions(tree).Keys.Any(k => k.StartsWith(NamingRuleKeyPrefix, StringComparison.OrdinalIgnoreCase)))
                .Select(tree => tree.FilePath)
                .ToHashSet(StringComparer.Ordinal);
            if (files.Count > 0)
                configured[project] = files;
        }

        return configured;
    }

    /// <summary>
    /// The configured files per assembly name, for the built-in rules to skip in the compilation that declares a symbol.
    /// By name, not by assembly symbol, because a type reached through a project reference can carry another instance of
    /// its assembly. The target frameworks of one project share the name, and their files.
    /// </summary>
    private static Dictionary<string, HashSet<string>> ByAssemblyName(
        LoadedSolution loaded, Dictionary<Project, HashSet<string>> configuredByProject)
    {
        var byName = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var (project, files) in configuredByProject)
        {
            var name = loaded.Compilations[project.Id].Assembly.Name;
            if (byName.TryGetValue(name, out var existing))
                existing.UnionWith(files);
            else
                byName[name] = new HashSet<string>(files, StringComparer.Ordinal);
        }

        return byName;
    }

    /// <summary>
    /// The compilations ordered by project path, then name, as SymbolResolver orders them: a file compiled in several
    /// projects is attributed to the same one on every load, not to whichever the dictionary lists first.
    /// </summary>
    private static IEnumerable<(Project Project, Compilation Compilation)> CompilationsInStableOrder(LoadedSolution loaded)
        => loaded.Solution.Projects
            .Where(p => loaded.Compilations.ContainsKey(p.Id))
            .OrderBy(p => p.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => (p, loaded.Compilations[p.Id]));

    private static bool IsConfigured(ISymbol symbol, HashSet<string> configuredFiles)
        => SymbolResolver.GetLocation(symbol)?.SourceTree?.FilePath is { } path && configuredFiles.Contains(path);

    /// <summary>
    /// Runs IDE1006 with each project's own analyzer options and keeps its diagnostics in the files that project
    /// configures. In other files it applies Roslyn's default rules, which the built-in rules stand in for. The analyzer
    /// is Roslyn's own, shipped with this server, so unlike a project's analyzers in get_diagnostics it needs no
    /// trust_solution.
    /// </summary>
    private static void AddEditorConfigViolations(
        LoadedSolution loaded, SymbolResolver resolver,
        Dictionary<Project, HashSet<string>> configuredByProject, List<NamingViolation> results)
    {
        var analyzers = ImmutableArray.Create(NamingStyleBridge.CreateAnalyzer());

        // A file compiled more than once, for each target framework of a project or as a linked file, is reported once
        // per naming style. A style is its definition, not its name: two projects can define `camel` differently.
        var seen = new HashSet<(string File, int Start, string Style)>();

        foreach (var (roslynProject, compilation) in CompilationsInStableOrder(loaded))
        {
            // Only projects that pass the filter and configure at least one file are in the map.
            if (!configuredByProject.TryGetValue(roslynProject, out var configuredFiles))
                continue;

            var projectName = resolver.GetProjectName(roslynProject.Id);

            // Sync over async, as in FindReferencesLogic: the tools run on the thread pool with no synchronization context.
            var diagnostics = compilation
                .WithAnalyzers(analyzers, roslynProject.AnalyzerOptions)
                .GetAnalyzerDiagnosticsAsync()
                .GetAwaiter().GetResult();

            ThrowIfAnalyzerFailed(diagnostics);

            foreach (var diagnostic in diagnostics)
            {
                // A rule with severity `silent` asks for the style without flagging names that break it; `none` is
                // already skipped by the analyzer.
                var tree = diagnostic.Location.SourceTree;
                if (diagnostic.Id != NamingStyleBridge.DiagnosticId || diagnostic.Severity == DiagnosticSeverity.Hidden ||
                    tree is null || !configuredFiles.Contains(tree.FilePath))
                    continue;

                // IDE1006 always attaches the violated style; a test pins the property name. The rule names the style,
                // not Roslyn's message, which repeats the symbol's words and would give every violation its own byRule key.
                var style = diagnostic.Properties[NamingStyleBridge.NamingStyleProperty]!;
                var styleElement = XElement.Parse(style);
                var rule = $"Names must match the naming style '{(string?)styleElement.Attribute("Name")}'";
                if (!seen.Add((tree.FilePath, diagnostic.Location.SourceSpan.Start, StyleDefinition(styleElement))))
                    continue;

                var name = tree.GetText().ToString(diagnostic.Location.SourceSpan);
                var suggestion = NamingStyleBridge.MakeCompliant(style, name);
                var lineSpan = diagnostic.Location.GetLineSpan();

                results.Add(new NamingViolation(
                    name, DescribeKind(DeclaredSymbol(compilation, diagnostic.Location)), rule, suggestion,
                    lineSpan.Path, lineSpan.StartLinePosition.Line + 1, projectName, EditorConfigSource));
            }
        }
    }

    /// <summary>
    /// A naming style's name and requirements: every attribute but its ID, which identifies one parse of the
    /// configuration, so the same style read for two compilations is still one style.
    /// </summary>
    private static string StyleDefinition(XElement style)
        => string.Join(
            "\n",
            style.Attributes()
                .Where(a => a.Name.LocalName != "ID")
                .Select(a => a.Name.LocalName + "=" + a.Value)
                .Order(StringComparer.Ordinal));

    /// <summary>
    /// An exception in the analyzer comes back as AD0001. Without this its files would silently have no violations:
    /// the built-in rules don't check configured files.
    /// </summary>
    internal static void ThrowIfAnalyzerFailed(ImmutableArray<Diagnostic> diagnostics)
    {
        if (diagnostics.FirstOrDefault(d => d.Id == "AD0001") is { } crash)
            throw new McpToolException(ToolErrorCode.Internal, "Roslyn's naming-rule analyzer failed: " + crash.GetMessage(CultureInfo.InvariantCulture));
    }

    /// <summary>The symbol declared at an IDE1006 location: the identifier of a declaration.</summary>
    private static ISymbol? DeclaredSymbol(Compilation compilation, Location location)
    {
        var tree = location.SourceTree!;
        var model = compilation.GetSemanticModel(tree);
        // The identifier token's parent is usually the declaration: a type, member, parameter, variable declarator,
        // foreach statement or designation. A namespace's identifier sits in a name node below its declaration.
        var token = tree.GetRoot().FindToken(location.SourceSpan.Start);
        return token.Parent!.AncestorsAndSelf()
            .Select(node => model.GetDeclaredSymbol(node))
            .FirstOrDefault(symbol => symbol is not null);
    }

    private static string DescribeKind(ISymbol? symbol) => symbol switch
    {
        INamedTypeSymbol { TypeKind: TypeKind.Interface } => "Interface",
        INamedTypeSymbol => "Type",
        null => "Symbol",
        _ => symbol.Kind.ToString(),
    };

    // ---- built-in rules ------------------------------------------------------------------------------------------

    /// <summary>
    /// The violations of the built-in rules. The target frameworks of a project compile the same declarations, except
    /// under <c>#if</c>, so a name is reported once per rule and declaration, whatever else about the symbol differs
    /// between them. A type or member is the same declaration when any part of it is. A parameter is reported at its
    /// method, so it is one of that method's. A file linked into several projects is still reported
    /// for each of them, because each compiles it under its own rules.
    /// </summary>
    private sealed class ReportedDeclarations(SymbolResolver resolver, List<NamingViolation> results)
    {
        private readonly HashSet<(string Assembly, string File, int Start, string Name, string Rule)> _seen = [];

        /// <param name="name">The name that breaks the rule.</param>
        /// <param name="reportedAt">The symbol whose file and line the violation gets.</param>
        public void Add(string name, ISymbol reportedAt, string kind, string rule, string suggestion, string projectName)
        {
            var (file, line) = resolver.GetFileAndLine(reportedAt);
            if (string.IsNullOrEmpty(file))
                return;

            var assembly = reportedAt.ContainingAssembly?.Name ?? "";
            var isNew = true;
            foreach (var location in reportedAt.Locations)
            {
                if (location.SourceTree is { } tree && !_seen.Add((assembly, tree.FilePath, location.SourceSpan.Start, name, rule)))
                    isNew = false;
            }

            if (isNew)
                results.Add(new NamingViolation(name, kind, rule, suggestion, file, line, projectName));
        }
    }

    private static void CheckTypeNaming(INamedTypeSymbol type, string projectName, ReportedDeclarations reported)
    {
        if (type.TypeKind == TypeKind.Interface)
        {
            if (!type.Name.StartsWith("I", StringComparison.Ordinal) || type.Name.Length < 2 || !char.IsUpper(type.Name[1]))
                reported.Add(type.Name, type, "Interface", "Interfaces must start with 'I'", $"I{type.Name}", projectName);
        }
        else if (!char.IsUpper(type.Name[0]))
        {
            reported.Add(type.Name, type, "Type", "Types must be PascalCase", PascalCase(type.Name), projectName);
        }
    }

    private static void CheckMembers(
        INamedTypeSymbol type, string projectName, HashSet<string> configuredFiles, ReportedDeclarations reported)
    {
        foreach (var member in type.GetMembers())
        {
            // CanBeReferencedByName is false for compiler-named members such as the top-level-statements entry point
            // <Main>$, constructors and accessors. An extern method is named after its native entry point. IDE1006 skips
            // these members too, though it still checks an extern method's parameters.
            if (member.IsImplicitlyDeclared || !member.CanBeReferencedByName || member.IsExtern || IsConfigured(member, configuredFiles))
                continue;

            switch (member)
            {
                case IMethodSymbol method when method.MethodKind == MethodKind.Ordinary:
                    CheckMethodNaming(method, projectName, reported);
                    break;

                case IPropertySymbol property:
                    if (!char.IsUpper(property.Name[0]))
                        reported.Add(property.Name, property, "Property", "Properties must be PascalCase", PascalCase(property.Name), projectName);
                    break;

                // A constant is PascalCase by .NET convention, so the private-field prefix doesn't apply to it.
                case IFieldSymbol { IsConst: false } field when field.DeclaredAccessibility == Accessibility.Private:
                    CheckPrivateFieldNaming(field, projectName, reported);
                    break;
            }
        }
    }

    /// <summary>
    /// Instance fields take <c>_</c>. Static fields take <c>s_</c>, or <c>t_</c> for a thread-static one, the .NET
    /// runtime's conventions, or <c>_</c>, which many codebases use for every field. The suggestion drops an
    /// <c>m_</c>, <c>s_</c> or <c>t_</c> prefix the name already has.
    /// </summary>
    private static void CheckPrivateFieldNaming(IFieldSymbol field, string projectName, ReportedDeclarations reported)
    {
        var name = field.Name;
        if (name.StartsWith('_') ||
            (field.IsStatic && (name.StartsWith("s_", StringComparison.Ordinal) || name.StartsWith("t_", StringComparison.Ordinal))))
            return;

        var (prefix, rule) = field.IsStatic
            ? ("s_", "Private static fields should start with 's_', 't_' or '_'")
            : ("_", "Private fields should start with '_'");
        reported.Add(name, field, "Field", rule, prefix + CamelCaseWithoutPrefix(name), projectName);
    }

    /// <summary><c>m_Inner</c> → <c>inner</c>. A name that is only a prefix, such as <c>m_</c>, is kept as it is.</summary>
    private static string CamelCaseWithoutPrefix(string name)
    {
        var core = name.Length > 2 && name[1] == '_' && name[0] is 'm' or 's' or 't'
            ? name[2..]
            : name;
        return CamelCase(core);
    }

    private static string PascalCase(string name) => char.ToUpper(name[0], CultureInfo.InvariantCulture).ToString() + name[1..];

    private static string CamelCase(string name) => char.ToLower(name[0], CultureInfo.InvariantCulture).ToString() + name[1..];

    private static void CheckMethodNaming(IMethodSymbol method, string projectName, ReportedDeclarations reported)
    {
        if (!char.IsUpper(method.Name[0]))
            reported.Add(method.Name, method, "Method", "Methods must be PascalCase", PascalCase(method.Name), projectName);

        // Check parameters
        foreach (var param in method.Parameters)
        {
            // A parameter without a name, in code that doesn't compile yet (CS1001), can't be referenced by name.
            if (!param.CanBeReferencedByName)
                continue;

            if (char.IsUpper(param.Name[0]))
                reported.Add(param.Name, method, "Parameter", "Parameters should be camelCase", CamelCase(param.Name), projectName);
        }
    }
}
