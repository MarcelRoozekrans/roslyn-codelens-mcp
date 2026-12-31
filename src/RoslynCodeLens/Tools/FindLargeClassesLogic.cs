using Microsoft.CodeAnalysis;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

public static class FindLargeClassesLogic
{
    public static IReadOnlyList<LargeClassInfo> Execute(LoadedSolution loaded, SymbolResolver resolver, string? project, int maxMembers, int maxLines)
    {
        var results = new List<LargeClassInfo>();

        foreach (var instances in resolver.InstancesIn(ProjectSelector.Create(loaded.Solution, project)))
        {
            // One row per type. The target frameworks of a project can compile it differently, so the largest version
            // that is over a limit gives the row, with both its numbers.
            LargeClassInfo? largest = null;
            foreach (var type in instances)
            {
                if (Measure(type, resolver, maxMembers, maxLines) is { } row
                    && (largest is null || (row.MemberCount, row.LineCount).CompareTo((largest.MemberCount, largest.LineCount)) > 0))
                {
                    largest = row;
                }
            }

            if (largest is not null)
                results.Add(largest);
        }

        return results.OrderByDescending(r => r.MemberCount).ToList();
    }

    /// <summary>The row of one instance of a type, or null when it is within the limits or not a class or struct in source.</summary>
    private static LargeClassInfo? Measure(INamedTypeSymbol type, SymbolResolver resolver, int maxMembers, int maxLines)
    {
        if (type.TypeKind != TypeKind.Class && type.TypeKind != TypeKind.Struct)
            return null;

        if (!type.Locations.Any(l => l.IsInSource))
            return null;

        var memberCount = TypeSizeMetrics.CountMembers(type);
        var lineCount = TypeSizeMetrics.CountLines(type);
        if (memberCount <= maxMembers && lineCount <= maxLines)
            return null;

        var (file, line) = resolver.GetFileAndLine(type);
        return new LargeClassInfo(type.ToDisplayString(), memberCount, lineCount, file, line, resolver.GetProjectName(type));
    }
}
