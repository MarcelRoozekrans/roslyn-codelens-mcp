using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class GetMethodSourceLogic
{
    private const string MetadataNote =
        "member is defined in metadata — use peek_il or inspect_external_assembly";
    private const string CompilerGeneratedCtorNote =
        "type exists; its only constructors are compiler-generated";
    private const string WholeTypeNote =
        "whole types are not returned — use get_type_overview or Read";

    public static IReadOnlyList<MemberSourceInfo> Execute(
        SymbolResolver resolver, MetadataSymbolResolver metadata, IReadOnlyList<string> symbols)
    {
        if (symbols.Count == 0)
        {
            throw new McpToolException(ToolErrorCode.InvalidArgument,
                "symbols must contain at least one member name.",
                new { symbols });
        }

        var items = new List<MemberSourceInfo>();
        foreach (var requested in symbols)
            items.AddRange(ResolveOne(resolver, metadata, requested));
        return items;
    }

    private static IEnumerable<MemberSourceInfo> ResolveOne(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string requested)
    {
        // Items echo the original request.
        var lookup = ToLookupName(requested);
        var (matches, isConstructorRequest) = Lookup(resolver, lookup);
        if (isConstructorRequest)
            return CtorItems(resolver, requested, matches);

        if (matches.Count == 0)
        {
            var resolved = metadata.Resolve(lookup);
            if (resolved != null)
                return [NotInSource(requested, resolved.Symbol)];
            return [new MemberSourceInfo(requested, "notFound", null, null, null, null, null, null, null)];
        }

        // Overloads of one method are ONE logical request; distinct symbols are ambiguity —
        // unless they all share one full name: the request then names each of them, and no
        // more qualified name could select one, so the answer is the source of each.
        var groups = LogicalMemberGroups.GroupLogicalTargets(matches, resolver);
        if (groups.Count > 1 && !LogicalMemberGroups.ShareOneFullName(groups))
        {
            return [new MemberSourceInfo(requested, "ambiguous", null, null, null, null, null, null, null,
                LogicalMemberGroups.DescribeAmbiguity(groups, resolver,
                    lookup: name => LookupAs(resolver, name, constructorRequest: false)).Candidates.ToList())];
        }

        return groups.SelectMany(g => GroupItems(resolver, requested, g));
    }

    /// <summary>
    /// Resolves a candidate as a retry would, but only if the retry is read as the same kind of request as the one being
    /// answered: a linked type can have a full name in one project that is the constructor form of its name in another.
    /// </summary>
    /// <param name="resolver">The resolver to look the candidate up in.</param>
    /// <param name="candidate">The candidate request.</param>
    /// <param name="constructorRequest">Whether the request being answered is a constructor request.</param>
    /// <returns>The symbols a retry would match, or none if it would be read as the other kind of request.</returns>
    private static IReadOnlyList<ISymbol> LookupAs(SymbolResolver resolver, string candidate, bool constructorRequest)
    {
        var (symbols, isConstructorRequest) = Lookup(resolver, ToLookupName(candidate));
        return isConstructorRequest == constructorRequest ? symbols : [];
    }

    /// <summary>
    /// Indexers are named "this[]" in the symbol table; the natural "Type.this" spelling is accepted too.
    /// </summary>
    /// <param name="requested">The name as the caller passed it.</param>
    /// <returns>The name to look up.</returns>
    private static string ToLookupName(string requested)
        => requested.EndsWith(".this", StringComparison.Ordinal) ? requested + "[]" : requested;

    /// <summary>
    /// Resolves a name the way a request reads it: "Ns.Type.Type" (last segment equal to the type's simple name) asks
    /// for the constructors of the types named "Ns.Type"; any other name, or that form if it names no type, is looked
    /// up as a member, falling back to explicit interface implementations.
    /// </summary>
    /// <param name="resolver">The resolver to look the name up in.</param>
    /// <param name="lookup">The name, after <see cref="ToLookupName"/>.</param>
    /// <returns>The matched symbols, and whether they are the types of a constructor request.</returns>
    private static (IReadOnlyList<ISymbol> Symbols, bool IsConstructorRequest) Lookup(SymbolResolver resolver, string lookup)
    {
        // The constructor form must be checked first: constructors are named ".ctor"/".cctor", so the member index never
        // matches them under the type's name.
        var lastDot = lookup.LastIndexOf('.');
        if (lastDot > 0)
        {
            var typePart = lookup[..lastDot];
            if (string.Equals(typePart.Split('.')[^1], lookup[(lastDot + 1)..], StringComparison.Ordinal))
            {
                var types = resolver.FindSymbols(typePart).OfType<INamedTypeSymbol>().ToList<ISymbol>();
                if (types.Count > 0)
                    return (types, true);
            }
        }

        var matches = resolver.FindSymbols(lookup);
        if (matches.Count == 0)
            matches = FindExplicitImplementations(resolver, lookup);
        return (matches, false);
    }

    private static IEnumerable<MemberSourceInfo> GroupItems(
        SymbolResolver resolver, string requested, IEnumerable<ISymbol> group)
    {
        // A logical group with no source-backed symbol is ONE metadata answer for
        // the request — not one stub per overload. In a mixed group (some source,
        // some metadata overloads) the metadata-only overloads are simply skipped.
        var symbols = group.ToList();
        var sourceBacked = symbols
            .Where(s => s.Locations.Any(l => l.IsInSource))
            .ToList();
        if (sourceBacked.Count == 0)
            return [NotInSource(requested, symbols[0])];

        return sourceBacked.SelectMany(s => Items(resolver, requested, s));
    }

    /// <summary>
    /// Explicit interface implementations are named after the interface
    /// ("System.IDisposable.Dispose"), so a "Widget.Dispose" request misses the
    /// member index. Resolve the type part and scan its members for names ending
    /// in ".Dispose" (exact matches are already covered by FindSymbols).
    /// </summary>
    private static IReadOnlyList<ISymbol> FindExplicitImplementations(
        SymbolResolver resolver, string requested)
    {
        var lastDot = requested.LastIndexOf('.');
        if (lastDot <= 0)
            return [];

        var typeName = requested[..lastDot];
        var memberSuffix = requested[lastDot..]; // "." + member part

        var results = new List<ISymbol>();
        foreach (var type in resolver.FindNamedTypes(typeName))
        {
            foreach (var member in type.GetMembers())
            {
                if (member.Name.EndsWith(memberSuffix, StringComparison.Ordinal))
                    results.Add(member);
            }
        }
        return results;
    }

    private static IEnumerable<MemberSourceInfo> CtorItems(
        SymbolResolver resolver, string requested, IReadOnlyList<ISymbol> types)
    {
        // Distinct types share the name: merging their ctors as "ok" would silently
        // interleave unrelated constructors. Report ambiguity, consistent with the
        // member path — including its answer for types that share one full name.
        // Candidates keep the constructor form, so a retry asks for constructors again.
        var groups = LogicalMemberGroups.GroupLogicalTargets(types, resolver);
        if (groups.Count > 1 && !LogicalMemberGroups.ShareOneFullName(groups))
        {
            return [new MemberSourceInfo(requested, "ambiguous", null, null,
                null, null, null, null, null,
                LogicalMemberGroups.DescribeAmbiguity(groups, resolver,
                    requestForm: name => $"{name}.{name[(name.LastIndexOf('.') + 1)..]}",
                    lookup: name => LookupAs(resolver, name, constructorRequest: true)).Candidates.ToList())];
        }

        return groups.SelectMany(g => g).SelectMany(t => TypeCtorItems(resolver, requested, (INamedTypeSymbol)t));
    }

    private static IEnumerable<MemberSourceInfo> TypeCtorItems(
        SymbolResolver resolver, string requested, INamedTypeSymbol type)
    {
        var emitted = false;
        foreach (var ctor in type.InstanceConstructors.Concat(type.StaticConstructors))
        {
            // Only source-backed constructors: implicit default (and other
            // compiler-generated) ctors have no declaration to show — skip them
            // rather than emitting metadata items for a source type.
            if (ctor.IsImplicitlyDeclared || ctor.DeclaringSyntaxReferences.Length == 0)
                continue;

            foreach (var item in Items(resolver, requested, ctor))
            {
                emitted = true;
                yield return item;
            }
        }
        if (emitted)
            yield break;

        // The type exists but yielded no source-backed ctors — say why instead of
        // a bare notFound.
        if (!type.Locations.Any(l => l.IsInSource))
        {
            yield return new MemberSourceInfo(requested, "metadata", type.ToDisplayString(),
                "constructor", null, null, null, null, null, null,
                MetadataSymbolResolver.ToOrigin(type), MetadataNote);
        }
        else
        {
            yield return new MemberSourceInfo(requested, "notFound", type.ToDisplayString(),
                null, null, null, null, null, null, null, null, CompilerGeneratedCtorNote);
        }
    }

    private static IEnumerable<MemberSourceInfo> Items(
        SymbolResolver resolver, string requested, ISymbol symbol)
    {
        if (symbol is INamedTypeSymbol)
        {
            yield return WholeType(requested, symbol);
            yield break;
        }

        var refs = DeclarationReferences(symbol);
        if (refs.Count == 0 || !symbol.Locations.Any(l => l.IsInSource))
        {
            yield return NotInSource(requested, symbol);
            yield break;
        }

        var project = resolver.GetDeclaringProjectName(symbol);
        if (project.Length == 0)
            project = resolver.GetProjectName(symbol);
        foreach (var reference in refs)
        {
            // Climb to the member declaration: fields/events resolve to the variable
            // declarator, accessors to the accessor node — the useful source is the
            // whole declaration (modifiers, type, initializer).
            var node = reference.GetSyntax();
            node = node.FirstAncestorOrSelf<MemberDeclarationSyntax>() ?? node;

            var span = node.GetLocation().GetLineSpan();
            var (source, skippedLeadingLines) = ExtractSource(node);
            // StartLine must be the first line actually present in Source: the
            // node's FullSpan start (leading trivia incl. XML docs/attributes)
            // plus the blank lines ExtractSource trimmed. EndLine is the last
            // content line, which is the last token's line (trailing trivia never
            // spills onto a further line after TrimEnd).
            var startLine = node.SyntaxTree.GetLineSpan(node.FullSpan)
                .StartLinePosition.Line + skippedLeadingLines + 1;
            yield return new MemberSourceInfo(
                requested, "ok", symbol.ToDisplayString(), KindOf(symbol),
                span.Path, startLine, span.EndLinePosition.Line + 1,
                source,
                project);
        }
    }

    /// <summary>
    /// All declaration parts of a member. Partial methods, partial properties
    /// (C# 13) and partial events (C# 14) surface as a single symbol (the definition part) with the implementation
    /// as a separate linked symbol, each carrying only its own syntax reference —
    /// merge both so every part yields an item.
    /// </summary>
    internal static IReadOnlyList<SyntaxReference> DeclarationReferences(ISymbol symbol)
    {
        IEnumerable<SyntaxReference> refs = symbol.DeclaringSyntaxReferences;
        if (symbol is IMethodSymbol method)
        {
            if (method.PartialImplementationPart is { } impl && !SymbolEqualityComparer.Default.Equals(impl, symbol))
                refs = refs.Concat(impl.DeclaringSyntaxReferences);
            else if (method.PartialDefinitionPart is { } def && !SymbolEqualityComparer.Default.Equals(def, symbol))
                refs = def.DeclaringSyntaxReferences.Concat(refs);
        }
        else if (symbol is IPropertySymbol property)
        {
            if (property.PartialImplementationPart is { } impl && !SymbolEqualityComparer.Default.Equals(impl, symbol))
                refs = refs.Concat(impl.DeclaringSyntaxReferences);
            else if (property.PartialDefinitionPart is { } def && !SymbolEqualityComparer.Default.Equals(def, symbol))
                refs = def.DeclaringSyntaxReferences.Concat(refs);
        }
        else if (symbol is IEventSymbol @event)
        {
            if (@event.PartialImplementationPart is { } impl && !SymbolEqualityComparer.Default.Equals(impl, symbol))
                refs = refs.Concat(impl.DeclaringSyntaxReferences);
            else if (@event.PartialDefinitionPart is { } def && !SymbolEqualityComparer.Default.Equals(def, symbol))
                refs = def.DeclaringSyntaxReferences.Concat(refs);
        }

        // Defensive dedupe: if a resolver ever hands back both partial-part symbols,
        // the merged list would repeat a declaration.
        return refs
            .DistinctBy(r => (r.SyntaxTree, r.Span))
            .ToList();
    }

    /// <summary>
    /// Trivia decision: Source starts at the first content line (XML doc comment,
    /// attribute, or modifier). Leading blank lines are trimmed, but the first content
    /// line keeps its original indentation; trailing whitespace/newlines are trimmed.
    /// Also returns how many leading whitespace-only lines were trimmed so the caller
    /// can report a StartLine that matches the first line actually emitted.
    /// </summary>
    private static (string Source, int SkippedLeadingLines) ExtractSource(SyntaxNode node)
    {
        var text = node.ToFullString();
        var lines = text.Split('\n');
        var first = 0;
        while (first < lines.Length && string.IsNullOrWhiteSpace(lines[first]))
            first++;
        return (string.Join('\n', lines.Skip(first)).TrimEnd('\r', '\n', ' ', '\t'), first);
    }

    private static MemberSourceInfo NotInSource(string requested, ISymbol symbol)
        // A TYPE that only resolves via metadata (e.g. the backtick metadata-name
        // form) is still a whole type — not a kind='method' metadata member.
        => symbol is INamedTypeSymbol
            ? WholeType(requested, symbol)
            : new(requested, "metadata", symbol.ToDisplayString(), KindOf(symbol),
                null, null, null, null, null, null,
                MetadataSymbolResolver.ToOrigin(symbol), MetadataNote);

    private static MemberSourceInfo WholeType(string requested, ISymbol type)
        => new(requested, "unsupportedKind", type.ToDisplayString(), null,
            null, null, null, null, null, null, null, WholeTypeNote);

    private static string KindOf(ISymbol s) => s switch
    {
        IMethodSymbol { MethodKind: MethodKind.Constructor or MethodKind.StaticConstructor } => "constructor",
        IMethodSymbol => "method",
        IPropertySymbol { IsIndexer: true } => "indexer",
        IPropertySymbol => "property",
        IFieldSymbol => "field",
        IEventSymbol => "event",
        _ => "method",
    };
}
