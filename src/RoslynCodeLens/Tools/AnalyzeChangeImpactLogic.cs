using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class AnalyzeChangeImpactLogic
{
    public static ChangeImpact? Execute(LoadedSolution loaded, SymbolResolver resolver, MetadataSymbolResolver metadata, string symbol)
    {
        var referenceLookup = FindReferencesLogic.Execute(loaded, resolver, metadata, symbol);
        var callerLookup = FindCallersLogic.Execute(loaded, resolver, metadata, symbol);
        if (!referenceLookup.Found && !callerLookup.Found)
            return null;

        var references = referenceLookup.References;
        var callers = callerLookup.Callers;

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
