using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.TestDiscovery;

namespace RoslynCodeLens.Tools;

public static class GetProjectHealthLogic
{
    public static GetProjectHealthResult Execute(
        LoadedSolution loaded,
        SymbolResolver resolver,
        string? project,
        int hotspotsPerDimension)
    {
        // Outer filter is load-bearing: 5 of the 7 underlying tools (complexity, large classes,
        // naming, unused, reflection) don't filter test projects internally — only async-violations
        // and disposable-misuse do. Removing this would leak test projects into the result.
        var testProjectIds = TestProjectDetector.GetTestProjectIds(loaded.Solution);
        var rows = BuildRows(loaded.Solution.Projects.Where(p => !testProjectIds.Contains(p.Id)));
        if (project is not null)
        {
            rows = rows.Where(r => r.Matches(project)).ToList();
            if (rows.Count == 0)
                return new GetProjectHealthResult([]);
        }

        // A filter that names one project with one target framework narrows the underlying tools too. The findings
        // of a multi-targeted project carry the name of a target framework's project, "Core(net8.0)", and some
        // tools match their filter by equality, so they run unfiltered for it. The row is then the same as in an
        // unfiltered call, including which project a file linked into several of them is attributed to.
        var toolFilter = project is not null && rows is [{ ProjectNames: [var only] }] ? only : null;

        var complexity = GetComplexityMetricsLogic.Execute(loaded, resolver, toolFilter, threshold: 10);
        var largeClasses = FindLargeClassesLogic.Execute(loaded, resolver, toolFilter, maxMembers: 20, maxLines: 500);
        var naming = FindNamingViolationsLogic.Execute(loaded, resolver, toolFilter);
        var (unused, _) = FindUnusedSymbolsLogic.Execute(loaded, resolver, toolFilter, includeInternal: false);
        var reflection = FindReflectionUsageLogic.Execute(loaded, resolver, symbol: null);
        var async = FindAsyncViolationsLogic.Execute(loaded, resolver).Violations;
        // An Info finding, a value handed to an owning wrapper, is not misuse: it is left out of
        // the count, and of the hotspots, where it sorts after the errors and warnings and would
        // fill the slots they leave free.
        var disposable = FindDisposableMisuseLogic.Execute(loaded, resolver).Violations
            .Where(d => d.Severity != DisposableMisuseSeverity.Info);

        // Group each dimension's findings by project name once. Avoids O(N×M) re-filtering
        // per project below.
        var fileToProject = BuildFileToProjectMap(loaded);
        var byProjectComplexity = complexity.GroupBy(c => c.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ComplexityMetric>)g.ToList(), StringComparer.Ordinal);
        var byProjectLarge = largeClasses.GroupBy(c => c.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<LargeClassInfo>)g.ToList(), StringComparer.Ordinal);
        var byProjectNaming = naming.GroupBy(n => n.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<NamingViolation>)g.ToList(), StringComparer.Ordinal);
        var byProjectUnused = unused.GroupBy(u => u.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<UnusedSymbolInfo>)g.ToList(), StringComparer.Ordinal);
        var byProjectReflection = reflection
            .Select(r => (Usage: r, Project: fileToProject.TryGetValue(r.File, out var p) ? p : ""))
            .GroupBy(r => r.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<ReflectionUsage>)g.Select(x => x.Usage).ToList(), StringComparer.Ordinal);
        var byProjectAsync = async.GroupBy(a => a.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<AsyncViolation>)g.ToList(), StringComparer.Ordinal);
        var byProjectDisposable = disposable.GroupBy(d => d.Project, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<DisposableMisuseViolation>)g.ToList(), StringComparer.Ordinal);

        var entries = new List<ProjectHealth>(rows.Count);
        foreach (var row in rows)
        {
            var pComplexity = Collect(byProjectComplexity, row);
            var pLarge = Collect(byProjectLarge, row);
            var pNaming = Collect(byProjectNaming, row);
            var pUnused = Collect(byProjectUnused, row);
            var pReflection = Collect(byProjectReflection, row);
            var pAsync = Collect(byProjectAsync, row);
            var pDisposable = Collect(byProjectDisposable, row);

            var counts = new ProjectHealthCounts(
                ComplexityHotspots: pComplexity.Count,
                LargeClasses: pLarge.Count,
                NamingViolations: pNaming.Count,
                UnusedSymbols: pUnused.Count,
                ReflectionUsages: pReflection.Count,
                AsyncViolations: pAsync.Count,
                DisposableMisuse: pDisposable.Count);

            var n = Math.Max(0, hotspotsPerDimension);
            var hotspots = new ProjectHealthHotspots(
                Complexity: pComplexity.OrderByDescending(c => c.Complexity).Take(n).ToList(),
                LargeClasses: pLarge.OrderByDescending(c => c.LineCount).Take(n).ToList(),
                Naming: pNaming.Take(n).ToList(),
                Unused: pUnused.Take(n).ToList(),
                Reflection: pReflection.Take(n).ToList(),
                // Most severe first: both severity enums declare Error = 0, so ascending.
                Async: pAsync
                    .OrderBy(a => (int)a.Severity)
                    .ThenBy(a => a.FilePath, StringComparer.Ordinal)
                    .ThenBy(a => a.Line)
                    .Take(n)
                    .ToList(),
                Disposable: pDisposable
                    .OrderBy(d => (int)d.Severity)
                    .ThenBy(d => d.FilePath, StringComparer.Ordinal)
                    .ThenBy(d => d.Line)
                    .Take(n)
                    .ToList());

            entries.Add(new ProjectHealth(row.Name, counts, hotspots, row.TargetFrameworks));
        }

        entries.Sort((a, b) => string.CompareOrdinal(a.Project, b.Project));
        return new GetProjectHealthResult(entries);
    }

    /// <summary>
    /// One row per project. MSBuildWorkspace loads a multi-targeted project as one project per target framework,
    /// named "&lt;name&gt;(&lt;target framework&gt;)", all with the same project file. Those become one row named
    /// &lt;name&gt;. Projects are grouped only when at least two of them share the project file and the name, so
    /// a project whose own name ends in parentheses keeps it.
    /// </summary>
    private static List<Row> BuildRows(IEnumerable<Project> projects)
    {
        var rows = new List<Row>();
        var byProjectFile = new Dictionary<(string FilePath, string Name), List<(string Project, string TargetFramework)>>();
        foreach (var p in projects)
        {
            if (p.FilePath is { } filePath && SplitTargetFramework(p.Name) is var (name, targetFramework))
            {
                if (!byProjectFile.TryGetValue((filePath, name), out var members))
                    byProjectFile[(filePath, name)] = members = [];
                members.Add((p.Name, targetFramework));
            }
            else
            {
                rows.Add(new Row(p.Name, [p.Name], TargetFrameworks: null));
            }
        }

        foreach (var ((_, name), members) in byProjectFile)
        {
            if (members.Count == 1)
            {
                rows.Add(new Row(members[0].Project, [members[0].Project], TargetFrameworks: null));
                continue;
            }

            members.Sort((a, b) => string.CompareOrdinal(a.Project, b.Project));
            rows.Add(new Row(name, members.ConvertAll(m => m.Project), members.ConvertAll(m => m.TargetFramework)));
        }

        return rows;
    }

    // "Core(net8.0)" -> ("Core", "net8.0"). Roslyn parses the same form in ProjectInfo.NameAndFlavor, which is internal.
    // The last "(" starts the target framework, since a target framework moniker has no parentheses and a project
    // name may: "A(b)(net8.0)" -> ("A(b)", "net8.0").
    private static (string Name, string TargetFramework)? SplitTargetFramework(string projectName)
    {
        var open = projectName.LastIndexOf('(');
        if (open <= 0 || open >= projectName.Length - 2 || projectName[^1] != ')')
            return null;
        return (projectName[..open], projectName[(open + 1)..^1]);
    }

    // The findings of every project in the row, in the row's project order, so hotspots without a sort key are stable.
    private static List<T> Collect<T>(Dictionary<string, IReadOnlyList<T>> byProject, Row row)
    {
        var findings = new List<T>();
        foreach (var name in row.ProjectNames)
        {
            if (byProject.TryGetValue(name, out var list))
                findings.AddRange(list);
        }
        return findings;
    }

    private sealed record Row(string Name, IReadOnlyList<string> ProjectNames, IReadOnlyList<string>? TargetFrameworks)
    {
        // Case-insensitive like the underlying tools' filters; a target framework's project name selects the whole row.
        public bool Matches(string project)
            => string.Equals(Name, project, StringComparison.OrdinalIgnoreCase)
               || ProjectNames.Any(n => string.Equals(n, project, StringComparison.OrdinalIgnoreCase));
    }

    private static Dictionary<string, string> BuildFileToProjectMap(LoadedSolution loaded)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var p in loaded.Solution.Projects)
        {
            foreach (var doc in p.Documents)
            {
                if (!string.IsNullOrEmpty(doc.FilePath))
                    map[doc.FilePath] = p.Name;
            }
        }
        return map;
    }
}
