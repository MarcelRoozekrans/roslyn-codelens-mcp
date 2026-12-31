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
        var marked = new Dictionary<ISymbol, AttributeData>(SymbolEqualityComparer.Default);
        foreach (var (symbol, attribute) in entries)
        {
            if (SymbolResolver.GetLocation(symbol)?.SourceTree is { FilePath.Length: > 0 })
                marked.TryAdd(symbol, attribute);
        }

        // Which copies are one declaration shows only when all of them are known, so those without the attribute count too.
        var copies = new DeclarationCopies<ISymbol>(resolver);
        var added = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var readTypes = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        var readBlocksOf = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var symbol in marked.Keys)
        {
            // The members of a type, or of all extension blocks of a class, are read once, not for each of them that has the
            // attribute.
            var isRead = symbol is not INamedTypeSymbol && !(symbol.ContainingType.IsExtension
                ? readBlocksOf.Add(symbol.ContainingType.ContainingType)
                : readTypes.Add(symbol.ContainingType));
            foreach (var copy in (isRead ? [] : SymbolsOfEveryFramework(resolver, symbol)).Append(symbol))
            {
                if (resolver.GetProject(copy) is { } project && added.Add(copy))
                    copies.Add(project, Places(resolver, copy), copy, copy);
            }
        }

        return copies.Groups()
            .Select(group => group.Where(marked.ContainsKey)
                .MinBy(symbol => resolver.GetProjectName(symbol), StringComparer.Ordinal))
            .OfType<ISymbol>()
            .Select(symbol => ToUsage(resolver, symbol, marked[symbol], fallbackAttributeName))
            .ToList();
    }

    // The symbols that can be copies of this one, and those that tell them apart: a type as every target framework has it,
    // or for a member all members of that type. None for a project with one framework.
    private static IEnumerable<ISymbol> SymbolsOfEveryFramework(SymbolResolver resolver, ISymbol symbol)
    {
        if (symbol is INamedTypeSymbol type)
            return resolver.InstancesOfEveryFramework(type);

        // The parts of an extension block are found through the class that has them.
        var container = symbol.ContainingType;
        var instances = resolver.InstancesOfEveryFramework(container.IsExtension ? container.ContainingType : container);
        if (instances.Count < 2)
            return [];

        return (container.IsExtension ? instances.SelectMany(i => i.GetTypeMembers()).Where(t => t.IsExtension) : instances)
            .SelectMany(i => i.GetMembers())
            .SelectMany(m => m is IEventSymbol { PartialImplementationPart: { AddMethod: { } add, RemoveMethod: { } remove } }
                ? [m, add, remove]
                : (ISymbol[])[m])
            .Where(m => m is not INamedTypeSymbol && !m.IsImplicitlyDeclared);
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
    // A partial member has the place of its definition only: with that of a shared implementation too, one overload could
    // be taken for another, and its row be lost.
    // A primary constructor has the place of its type, but is another target. Its scope keeps them apart when each
    // target framework marks only one of them.
    private static IEnumerable<(string Scope, int Position)> Places(SymbolResolver resolver, ISymbol symbol)
        => symbol.Locations
            .Where(l => resolver.IsProjectDocument(symbol, l.SourceTree?.FilePath))
            .Select(l => ($"{l.SourceTree!.FilePath}\0{(symbol is INamedTypeSymbol ? "type" : "member")}", l.SourceSpan.Start));
}
