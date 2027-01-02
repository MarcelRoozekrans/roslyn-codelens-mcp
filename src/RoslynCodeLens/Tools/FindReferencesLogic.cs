using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class FindReferencesLogic
{
    public static FindReferencesResult Execute(
        LoadedSolution loaded, SymbolResolver source, MetadataSymbolResolver metadata, string symbol)
    {
        // "Type.Type" and "Type..ctor" name constructors, which a member lookup under that name never finds.
        var targets = source.FindSymbols(symbol);
        if (targets.Count == 0)
            targets = source.FindConstructors(SignatureQuery.Parse(symbol));
        if (targets.Count == 0)
        {
            var resolved = metadata.Resolve(symbol);
            if (resolved == null)
                return FindReferencesResult.NotFound;
            targets = [resolved.Symbol];
        }

        return new FindReferencesResult(true, ScanForReferences(loaded, source, targets));
    }

    private static List<SymbolReference> ScanForReferences(
        LoadedSolution loaded, SymbolResolver resolver, IReadOnlyList<ISymbol> targets)
    {
        var results = new List<SymbolReference>();
        var seen = new HashSet<(string File, int Line, int Column)>();
        // Semantic models are expensive, and only the rare COM-interop argument needs one.
        // Built on demand (see GetModel) and reused per document for the rest of the scan.
        var models = new Dictionary<DocumentId, SemanticModel>();

        // Targets of one hierarchy share a search: 35 overrides of one member would otherwise repeat it 35 times (#789).
        var searches = new ReferenceSearches(loaded.Solution);
        var order = new SourceOrder(loaded);

        // A forwarded framework symbol is queried once per assembly instance: SymbolFinder matches a start symbol
        // only in compilations that can see its assembly (see SymbolResolver.GetInstances). Locations are merged below.
        foreach (var target in targets.SelectMany(resolver.GetInstances))
        {
            // Roslyn's SymbolFinder handles cross-compilation symbol identity, generic
            // constructions, partial-class merges, and metadata-vs-source symbol unification.
            // A hand-rolled walk that compares with SymbolEqualityComparer.Default misses
            // references in downstream projects when the consuming compilation observes the
            // same logical symbol as a distinct ISymbol instance.
            var references = searches.Find(target);
            var filter = InterfaceConstructionFilter.Create(target, resolver.TypeComparer);

            var sites = references.SelectMany(r => r.Locations.Select(location => (r.Definition, Location: location)));
            foreach (var (definition, location) in order.Sort(
                         sites, s => s.Location.Location, s => s.Definition, s => s.Location.Document.Project.Id))
            {
                var sourceTree = location.Location.SourceTree;
                if (sourceTree == null)
                    continue;

                var lineSpan = location.Location.GetLineSpan();
                var file = lineSpan.Path;
                var line = lineSpan.StartLinePosition.Line + 1;
                var column = lineSpan.StartLinePosition.Character + 1;
                if (seen.Contains((file, line, column)))
                    continue;

                // getInnermostNodeForTie: a base-type entry such as `class Bar : Foo` has the
                // same span as its type name, and the default outermost pick would hand the
                // classifier a node with no SimpleName to read.
                // findInsideTrivia: a doc comment is trivia, and without it a cref yields the
                // declaration around the comment.
                var node = sourceTree.GetRoot()
                    .FindNode(location.Location.SourceSpan, findInsideTrivia: true, getInnermostNodeForTie: true);

                // Resolved lazily: only the rare argument that omits an explicit `out`/`ref`
                // (COM interop) needs a model, and the interface filter only for a member of a
                // type that implements a generic interface, so a solution-wide scan no longer
                // builds and pins one for every document it touches.
                var document = location.Document;
                if (filter != null && GetModel(models, document) is { } model && filter.IsUnreachable(node, model))
                    continue;

                // Only now: a site that the filter drops for this target can still be reached through another one.
                seen.Add((file, line, column));

                var kind = ReferenceClassifier.Classify(
                    node, definition, () => GetModel(models, document));
                var snippet = ExceptionQueries.StatementSnippet(node);
                var projectName = resolver.GetProjectName(location.Document.Project.Id);

                results.Add(new SymbolReference(
                    kind, file, line, column, snippet, projectName, resolver.IsGenerated(file),
                    resolver.GetMarkupSource(file)));
            }
        }

        return results;
    }

    private static SemanticModel? GetModel(Dictionary<DocumentId, SemanticModel> cache, Document document)
    {
        if (cache.TryGetValue(document.Id, out var cached))
            return cached;

        var model = document.GetSemanticModelAsync().GetAwaiter().GetResult();
        if (model != null)
            cache[document.Id] = model;
        return model;
    }
}
