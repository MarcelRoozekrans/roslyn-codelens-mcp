using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class AnalyzeChangeImpactLogic
{
    public static ChangeImpact? Execute(LoadedSolution loaded, SymbolResolver resolver, MetadataSymbolResolver metadata, string symbol)
    {
        var references = FindReferencesLogic.Execute(loaded, resolver, metadata, symbol).References;
        var callers = FindCallersLogic.Execute(loaded, resolver, metadata, symbol).Callers;

        // If neither found anything, symbol doesn't exist
        if (references.Count == 0 && callers.Count == 0)
        {
            var targets = resolver.FindSymbols(symbol);
            if (targets.Count == 0)
                return null;
        }

        var affectedFiles = references.Select(r => r.File)
            .Concat(callers.Select(c => c.File))
            .Where(f => !string.IsNullOrEmpty(f))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        var affectedProjects = references.Select(r => r.Project)
            .Concat(callers.Select(c => c.Project))
            .Where(p => !string.IsNullOrEmpty(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new ChangeImpact(
            Symbol: symbol,
            DirectReferenceCount: references.Count,
            CallerCount: callers.Count,
            AffectedFiles: affectedFiles,
            AffectedProjects: affectedProjects,
            DirectReferences: references,
            Callers: callers);
    }
}
