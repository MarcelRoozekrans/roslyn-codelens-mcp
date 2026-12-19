using System.Globalization;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.StackTrace;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

/// <summary>Resolved trace plus the count of frame-like lines that failed all grammars
/// (those are also present in Frames as Kind="unknown"/Origin="unresolved" items, in order).</summary>
public sealed record StackTraceResolution(IReadOnlyList<StackFrameInfo> Frames, int SkippedFrameLike);

public static class ResolveStackTraceLogic
{
    public static StackTraceResolution Execute(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string stackTrace)
    {
        var parsed = StackTraceParser.Parse(stackTrace);
        if (parsed.Lines.Count == 0)
        {
            throw new McpToolException(ToolErrorCode.InvalidArgument,
                "No stack frames recognized in input.", new { });
        }

        var frames = new List<StackFrameInfo>(parsed.Lines.Count);
        var skippedFrameLike = 0;
        foreach (var line in parsed.Lines)
        {
            if (line.IsFrameLikeUnparsed)
            {
                // Keep trace structure complete: emit the unrecognized frame-like line
                // as an unknown item at its original position.
                skippedFrameLike++;
                frames.Add(new StackFrameInfo(frames.Count, line.Raw, "unknown", line.Raw,
                    null, null, null, "unresolved", null));
                continue;
            }
            frames.Add(line.IsExceptionHeader
                ? ResolveException(resolver, metadata, line, frames.Count)
                : ResolveFrame(resolver, metadata, line, frames.Count));
        }
        return new StackTraceResolution(frames, skippedFrameLike);
    }

    private static StackFrameInfo ResolveException(
        SymbolResolver resolver, MetadataSymbolResolver metadata, ParsedTraceLine line, int index)
    {
        var typeName = line.TypeFullName; // parser emits headers already display-normalized
        var type = resolver.FindSymbols(typeName).FirstOrDefault() ?? metadata.Resolve(typeName)?.Symbol;
        var (origin, file, srcLine, project) = Locate(resolver, type);
        return new StackFrameInfo(index, line.Raw, "exception", typeName,
            null, file, srcLine, origin, project);
    }

    private static StackFrameInfo ResolveFrame(
        SymbolResolver resolver, MetadataSymbolResolver metadata, ParsedTraceLine line, int index)
    {
        var target = line.IsDemystified
            ? DemystifiedTarget(line)
            : StackFrameDemangler.Demangle(line.TypeFullName, line.MethodName);

        // The lookup name of a demystified frame has its <...> blocks stripped; the frame's own
        // spelling keeps them, and an explicit implementation needs them to pick its interface.
        var spelledTypeName = line.IsDemystified ? TypeNameNormalizer.Normalize(line.TypeFullName) : target.TypeName;
        // A runtime frame states a generic type's arity ("Box`1"); a demystified one does not.
        var arityTypeName = line.IsDemystified ? null : target.RuntimeTypeName;
        var method = ResolveMethod(resolver, metadata, target, spelledTypeName, arityTypeName, line.Parameters);
        var kind = KindOf(target, method);
        var symbol = method?.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat)
                     ?? $"{target.TypeName}.{target.MethodName}";

        var (origin, file, srcLine, project) = Locate(resolver, method);
        // A trace-supplied location is exact — it wins over the declaration site.
        if (line.File != null)
        {
            file = line.File;
            srcLine = line.Line;
        }

        return new StackFrameInfo(index, line.Raw, kind, symbol,
            target.Kind is DemangledKind.Lambda or DemangledKind.LocalFunction ? target.EnclosingMethod : null,
            file, srcLine, origin, project);
    }

    /// <summary>Demystifier lines carry display-form names plus optional
    /// '+LocalFunc(...)' / '+(...) =&gt; { }' suffixes mapped here. Generic types keep
    /// their '&lt;TKey, TValue&gt;' blocks in the parsed text; the lookup name strips them
    /// so the arity-stripped source index matches (RuntimeTypeName keeps the original).</summary>
    private static DemangledTarget DemystifiedTarget(ParsedTraceLine line)
    {
        var runtime = TypeNameNormalizer.StripInstantiations(line.TypeFullName);
        var typeName = TypeNameNormalizer.StripAngleGenerics(TypeNameNormalizer.Normalize(line.TypeFullName));
        if (line.DemystifiedLambda)
        {
            return new DemangledTarget(typeName, line.MethodName,
                DemangledKind.Lambda, line.MethodName, null, runtime);
        }
        if (line.DemystifiedLocalFunction is { } localFunction)
        {
            return new DemangledTarget(typeName, line.MethodName,
                DemangledKind.LocalFunction, line.MethodName, localFunction, runtime);
        }
        return new DemangledTarget(typeName, line.MethodName,
            line.DemystifiedAsync ? DemangledKind.StateMachine : DemangledKind.Plain,
            null, null, runtime);
    }

    private static ISymbol? ResolveMethod(
        SymbolResolver resolver, MetadataSymbolResolver metadata, DemangledTarget target,
        string spelledTypeName, string? arityTypeName, string? parameters)
    {
        var isConstructor = target.Kind == DemangledKind.Constructor;
        IReadOnlyList<ISymbol> candidates;
        if (isConstructor)
        {
            // Constructor: resolve the type, pick a ctor by param count. '.cctor' is the
            // static (type) constructor — a distinct symbol set from InstanceConstructors.
            var type = FindTypes(resolver, target.TypeName, arityTypeName).Types.FirstOrDefault();
            candidates = type == null
                ? []
                : string.Equals(target.MethodName, ".cctor", StringComparison.Ordinal)
                    ? type.StaticConstructors.Cast<ISymbol>().ToList()
                    : type.InstanceConstructors.Cast<ISymbol>().ToList();
        }
        else
        {
            var (types, arityCorrected) = FindTypes(resolver, target.TypeName, arityTypeName);
            candidates = arityCorrected
                ? types.SelectMany(type => type.GetMembers(target.MethodName)).ToList()
                : resolver.FindSymbols($"{target.TypeName}.{target.MethodName}");
            if (candidates.Count == 0)
                candidates = FindExplicitImplementations(resolver, target, spelledTypeName, arityTypeName);
        }

        if (candidates.Count == 0)
            return ResolveViaMetadata(metadata, target, isConstructor);

        if (candidates.Count == 1)
            return candidates[0];

        // Overloads: prefer matching parameter count from the parsed parameter list.
        var paramCount = CountParameters(parameters);
        return candidates.OfType<IMethodSymbol>().FirstOrDefault(m => m.Parameters.Length == paramCount)
            ?? candidates[0];
    }

    private static readonly SymbolDisplayFormat InterfaceNameFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.None);

    // The runtime spells an explicit implementation's interface with qualified type
    // arguments: "Ns.IRepo<System.String>". Demystifier writes keywords: "Ns.IRepo<string>".
    private static readonly SymbolDisplayFormat ConstructedInterfaceFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters);

    private static readonly SymbolDisplayFormat ConstructedInterfaceKeywordFormat =
        ConstructedInterfaceFormat.AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    /// <summary>
    /// Explicit interface implementations (#755). The runtime names such a member after the
    /// interface member, so "Ns.Store.Ns.IStore.Insert" holds no type/method split the index
    /// knows: the containing type is "Ns.Store" and the member is "Ns.IStore.Insert". Each
    /// split point is tried, longest containing type first, and a member matches when it
    /// explicitly implements the remaining interface member. The type index includes
    /// referenced metadata, so this covers framework frames too.
    /// <para>
    /// Members are found with interface type arguments stripped, then narrowed by the
    /// frame's own spelling: one type can implement IRepo&lt;int&gt; and IRepo&lt;string&gt;, or
    /// IKeyed and IKeyed&lt;T&gt;. When the frame's spelling picks none of them and the
    /// stripped name fits more than one interface, nothing is returned rather than a guess.
    /// </para>
    /// </summary>
    private static IReadOnlyList<ISymbol> FindExplicitImplementations(
        SymbolResolver resolver, DemangledTarget target, string spelledTypeName, string? arityTypeName)
    {
        var frameName = RemoveWhitespace($"{spelledTypeName}.{target.MethodName}");
        var segments = TypeNameNormalizer.StripAngleGenerics(frameName).Split('.');

        // The containing type needs at least one segment, the interface member at least two.
        for (var split = segments.Length - 2; split >= 1; split--)
        {
            var matches = MatchExplicitImplementations(
                resolver, string.Join('.', segments[..split]), string.Join('.', segments[split..]), frameName,
                arityTypeName);
            if (matches != null)
                return matches;
        }

        return [];
    }

    /// <summary>The members of <paramref name="typeName"/> that explicitly implement
    /// <paramref name="interfaceMember"/> (interface type arguments stripped), narrowed by
    /// <paramref name="frameName"/>; null when no member fits, empty when the fit is ambiguous.</summary>
    private static IReadOnlyList<ISymbol>? MatchExplicitImplementations(
        SymbolResolver resolver, string typeName, string interfaceMember, string frameName, string? arityTypeName)
    {
        var matches = FindTypes(resolver, typeName, arityTypeName).Types
            .SelectMany(type => type.GetMembers())
            .OfType<IMethodSymbol>()
            .Select(method => (Method: method, Implemented: method.ExplicitInterfaceImplementations
                .FirstOrDefault(implemented => string.Equals(
                    $"{implemented.ContainingType.ToDisplayString(InterfaceNameFormat)}.{implemented.Name}",
                    interfaceMember, StringComparison.Ordinal))))
            .Where(match => match.Implemented != null)
            .ToList();
        if (matches.Count == 0)
            return null;

        var exact = matches
            .Where(match => SpellsInterfaceMember(frameName, match.Implemented!, ConstructedInterfaceFormat)
                || SpellsInterfaceMember(frameName, match.Implemented!, ConstructedInterfaceKeywordFormat))
            .Select(match => (ISymbol)match.Method)
            .ToList();
        if (exact.Count > 0)
            return exact;

        var interfaces = matches
            .Select(match => match.Implemented!.ContainingType)
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .Count();
        return interfaces == 1 ? matches.Select(match => (ISymbol)match.Method).ToList() : [];
    }

    /// <summary>
    /// The types <paramref name="typeName"/> names, held to the arity the runtime name states.
    /// The lookup name drops backtick arity, so "Box`1" also finds a non-generic Box, and the
    /// index answers with that exact match alone. When <paramref name="arityTypeName"/> states
    /// an arity the found types lack, the types of that arity are returned instead and
    /// Corrected is true. Demystified frames pass null: they state no backtick arity.
    /// </summary>
    private static (IReadOnlyList<INamedTypeSymbol> Types, bool Corrected) FindTypes(
        SymbolResolver resolver, string typeName, string? arityTypeName)
    {
        var types = resolver.FindNamedTypes(typeName);
        var simpleName = typeName[(typeName.LastIndexOf('.') + 1)..];
        if (arityTypeName == null || StatedArity(arityTypeName, simpleName) is not { } arity
            || types.All(type => type.Arity == arity)
            || !resolver.TypesBySimpleName.TryGetValue(simpleName, out var sameName))
            return (types, false);

        var fitting = sameName
            .Where(type => type.Arity == arity
                && string.Equals(type.ToDisplayString(InterfaceNameFormat), typeName, StringComparison.Ordinal))
            .ToList();
        return fitting.Count > 0 ? (fitting, true) : (types, false);
    }

    /// <summary>The arity the runtime name gives the segment <paramref name="simpleName"/>:
    /// "Box`1" is 1, a bare "Box" is 0; null when no segment has that name.</summary>
    private static int? StatedArity(string runtimeTypeName, string simpleName)
    {
        for (var at = runtimeTypeName.IndexOf(simpleName, StringComparison.Ordinal);
             at >= 0;
             at = runtimeTypeName.IndexOf(simpleName, at + 1, StringComparison.Ordinal))
        {
            if (at > 0 && runtimeTypeName[at - 1] is not ('.' or '+'))
                continue;
            var end = at + simpleName.Length;
            if (end == runtimeTypeName.Length || runtimeTypeName[end] is '.' or '+' or '[')
                return 0;
            if (runtimeTypeName[end] != '`')
                continue;
            var digits = end + 1;
            while (digits < runtimeTypeName.Length && char.IsAsciiDigit(runtimeTypeName[digits]))
                digits++;
            if (digits > end + 1)
                return int.Parse(runtimeTypeName.AsSpan(end + 1, digits - end - 1), CultureInfo.InvariantCulture);
        }
        return null;
    }

    private static bool SpellsInterfaceMember(string frameName, IMethodSymbol implemented, SymbolDisplayFormat format)
        => frameName.EndsWith(
            $".{RemoveWhitespace(implemented.ContainingType.ToDisplayString(format))}.{implemented.Name}",
            StringComparison.Ordinal);

    private static string RemoveWhitespace(string text)
        => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));

    /// <summary>
    /// Metadata fallback. GetTypeByMetadataName speaks the runtime name form ('+' nesting,
    /// backtick arity), so RuntimeTypeName goes first, the display-normalized name second;
    /// member form before type-only. Constructor frames skip the member form entirely —
    /// a 'T..ctor' member name can never match a metadata member lookup.
    /// </summary>
    private static ISymbol? ResolveViaMetadata(
        MetadataSymbolResolver metadata, DemangledTarget target, bool isConstructor)
    {
        var sameName = string.Equals(target.RuntimeTypeName, target.TypeName, StringComparison.Ordinal);
        if (!isConstructor)
        {
            var member = metadata.Resolve($"{target.RuntimeTypeName}.{target.MethodName}")
                ?? (sameName ? null : metadata.Resolve($"{target.TypeName}.{target.MethodName}"));
            if (member != null)
                return member.Symbol;
        }
        var type = metadata.Resolve(target.RuntimeTypeName)
            ?? (sameName ? null : metadata.Resolve(target.TypeName));
        return type?.Symbol;
    }

    /// <summary>
    /// Parameter count from the parsed parameter text: commas count only at bracket
    /// depth 0 — generic ('&lt;&gt;'), instantiation/array ('[]'), and tuple ('()') commas
    /// belong to a single parameter's type.
    /// </summary>
    private static int CountParameters(string? parameters)
    {
        if (string.IsNullOrWhiteSpace(parameters))
            return 0;
        var count = 1;
        var depth = 0;
        foreach (var c in parameters)
        {
            switch (c)
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')': if (depth > 0) depth--; break;
                case ',' when depth == 0: count++; break;
            }
        }
        return count;
    }

    private static string KindOf(DemangledTarget target, ISymbol? method) => target.Kind switch
    {
        DemangledKind.Lambda => "lambda",
        DemangledKind.LocalFunction => "localFunction",
        DemangledKind.Constructor => "constructor",
        DemangledKind.StateMachine when method is IMethodSymbol ms =>
            ms.IsAsync || ms.ReturnType.Name is "Task" or "ValueTask" ? "asyncMethod"
            : ms.ReturnType.Name.StartsWith("IEnumera", StringComparison.Ordinal)
              || ms.ReturnType.Name.StartsWith("IAsyncEnumera", StringComparison.Ordinal) ? "iterator"
            : "method",
        DemangledKind.StateMachine => "unknown",
        _ => method == null ? "unknown" : "method",
    };

    private static (string Origin, string? File, int? Line, string? Project) Locate(
        SymbolResolver resolver, ISymbol? symbol)
    {
        if (symbol == null)
            return ("unresolved", null, null, null);
        if (!symbol.Locations.Any(l => l.IsInSource))
            return ("metadata", null, null, null);
        var (file, line) = resolver.GetFileAndLine(symbol);
        return ("source", file, line, resolver.GetProjectName(symbol));
    }
}
