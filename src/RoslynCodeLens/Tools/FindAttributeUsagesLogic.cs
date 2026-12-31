using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class FindAttributeUsagesLogic
{
    public static IReadOnlyList<AttributeUsageInfo> Execute(
        LoadedSolution loaded,
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        string attribute)
    {
        // Fast path: the attribute index is keyed by simple name
        // (e.g. "Obsolete", "ObsoleteAttribute"), so matches land here for the
        // common case of callers typing a short attribute name.
        if (resolver.AttributeIndex.TryGetValue(attribute, out var entries))
            return BuildResults(resolver, entries, fallbackAttributeName: attribute);

        // Fallback: the caller may have passed a fully-qualified attribute
        // (e.g. "System.ObsoleteAttribute") that the simple-name index does not
        // reach. Resolve the attribute types — several projects may declare the
        // same full name — and then scan the existing index values for usages
        // whose AttributeClass matches one of them.
        var attributeTypes = resolver.FindNamedTypes(attribute);
        if (attributeTypes.Count == 0)
        {
            if (metadata.Resolve(attribute)?.Symbol is not INamedTypeSymbol resolved)
                return [];
            attributeTypes = [resolved];
        }

        var candidates = new HashSet<INamedTypeSymbol>(attributeTypes, resolver.TypeComparer);
        var matches = new List<(ISymbol Symbol, AttributeData Attribute)>();
        foreach (var list in resolver.AttributeIndex.Values)
        {
            foreach (ref readonly var entry in CollectionsMarshal.AsSpan(list))
            {
                if (entry.Attribute.AttributeClass is { } attributeClass && candidates.Contains(attributeClass))
                    matches.Add(entry);
            }
        }

        return BuildResults(resolver, matches, fallbackAttributeName: attributeTypes[0].Name);
    }

    private static IReadOnlyList<AttributeUsageInfo> BuildResults(
        SymbolResolver resolver,
        IReadOnlyList<(ISymbol Symbol, AttributeData Attribute)> entries,
        string fallbackAttributeName)
    {
        // A symbol is in the index once per attribute, name of the attribute and target framework. The first two are the
        // same symbol, and the copies of the target frameworks are one declaration.
        var copies = new DeclarationCopies<(ISymbol Symbol, AttributeData Attribute)>(resolver);
        var seen = new HashSet<ISymbol>(SymbolEqualityComparer.Default);

        foreach (var (symbol, attr) in entries)
        {
            if (SymbolResolver.GetLocation(symbol)?.SourceTree is { FilePath.Length: > 0 } && resolver.GetProject(symbol) is { } project && seen.Add(symbol))
                copies.Add(project, Places(resolver, symbol), symbol, (symbol, attr));
        }

        return copies.Groups()
            .Select(usages => ToUsage(resolver, usages[0].Symbol, usages[0].Attribute, fallbackAttributeName))
            .ToList();
    }

    private static AttributeUsageInfo ToUsage(
        SymbolResolver resolver, ISymbol symbol, AttributeData attribute, string fallbackAttributeName)
    {
        var targetKind = symbol switch
        {
            INamedTypeSymbol t => t.TypeKind switch
            {
                TypeKind.Interface => "interface",
                TypeKind.Struct => "struct",
                TypeKind.Enum => "enum",
                _ => "class",
            },
            IMethodSymbol m when m.MethodKind == MethodKind.Constructor => "constructor",
            IMethodSymbol => "method",
            IPropertySymbol => "property",
            IFieldSymbol => "field",
            IEventSymbol => "event",
            _ => "member",
        };

        var position = MarkedLocation(symbol, attribute).GetLineSpan();
        return new AttributeUsageInfo(
            attribute.AttributeClass?.Name ?? fallbackAttributeName,
            targetKind, symbol.ToDisplayString(), position.Path, position.StartLinePosition.Line + 1,
            resolver.GetProjectName(symbol));
    }

    // The part of a partial type or member that has the attribute: the first name after it in its file.
    private static Location MarkedLocation(ISymbol symbol, AttributeData attribute)
        => symbol.Locations.Concat(ImplementationPart(symbol)?.Locations ?? [])
            .Where(l => attribute.ApplicationSyntaxReference is { } reference
                && l.SourceTree == reference.SyntaxTree && l.SourceSpan.Start >= reference.Span.End)
            .MinBy(l => l.SourceSpan.Start)
            ?? SymbolResolver.GetLocation(symbol)!;

    // The index has the definition part of a partial member, with the attributes of both parts.
    private static ISymbol? ImplementationPart(ISymbol symbol) => symbol switch
    {
        IMethodSymbol { AssociatedSymbol: IPropertySymbol { PartialImplementationPart: { } property } } accessor
            => accessor.MethodKind == MethodKind.PropertyGet ? property.GetMethod : property.SetMethod,
        IMethodSymbol method => method.PartialImplementationPart,
        IPropertySymbol property => property.PartialImplementationPart,
        IEventSymbol e => e.PartialImplementationPart,
        _ => null,
    };

    // A generated document has no place that says anything about another one: two projects, or two target frameworks of
    // one, can each generate their own at the same path. Its declarations are matched by signature only.
    // A primary constructor has the place of its type, but is another target. Its scope keeps them apart when each
    // target framework marks only one of them.
    private static IEnumerable<(string Scope, int Position)> Places(SymbolResolver resolver, ISymbol symbol)
        => symbol.Locations
            .Where(l => resolver.IsProjectDocument(symbol, l.SourceTree?.FilePath))
            .Select(l => ($"{l.SourceTree!.FilePath}\0{(symbol is INamedTypeSymbol ? "type" : "member")}", l.SourceSpan.Start));
}
