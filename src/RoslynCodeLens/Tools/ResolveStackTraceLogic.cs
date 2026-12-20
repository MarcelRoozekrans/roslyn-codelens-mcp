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
        // A frame writes a generic method's type parameters ("Run[T]", "Run<T>"), so a plain
        // method frame without them names a non-generic method. A runtime frame of generated code
        // names the method only through its generated type or member: type parameters it writes
        // ("<Work>g__Local|0_0[T]") belong to that generated member, so they say nothing about the
        // method. A demystified frame writes the method itself ("Work<T>(T x)+Local()").
        var methodArity = target.Kind == DemangledKind.Plain
            ? line.MethodArity ?? 0
            : line.IsDemystified ? line.MethodArity : null;
        var method = ResolveMethod(
            resolver, metadata, target, spelledTypeName, arityTypeName, methodArity, line.Parameters);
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
        string spelledTypeName, string? arityTypeName, int? methodArity, string? parameters)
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
                ? types.SelectMany(type => resolver.GetMembersOfAllInstances(type, target.MethodName)).ToList()
                : resolver.FindSymbols($"{target.TypeName}.{target.MethodName}");
            if (candidates.Count == 0)
                candidates = FindExplicitImplementations(resolver, target, spelledTypeName, arityTypeName);
        }

        // Overloads can differ in their type parameters alone: Pick<T>(int) and Pick<T, U>(int).
        if (methodArity is { } arity && !isConstructor)
            candidates = candidates.Where(c => c is not IMethodSymbol m || m.Arity == arity).ToList();

        if (candidates.Count == 0)
            return ResolveViaMetadata(metadata, target, arityTypeName, isConstructor, methodArity, CountParameters(parameters));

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
            .SelectMany(type => resolver.GetMembersOfAllInstances(type))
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
            return OneDeclarationOrNone(exact, resolver);

        var interfaces = matches
            .Select(match => match.Implemented!.ContainingType)
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .Count();
        return interfaces == 1 ? OneDeclarationOrNone(matches.Select(match => (ISymbol)match.Method).ToList(), resolver) : [];
    }

    /// <summary>
    /// <paramref name="implementations"/> when they are one declaration, else none: two assemblies can each declare
    /// "Ns.Store : Ns.IStore", and the frame does not say which ran. The copies a multi-targeted project compiles of one
    /// declaration are one declaration.
    /// </summary>
    private static IReadOnlyList<ISymbol> OneDeclarationOrNone(IReadOnlyList<ISymbol> implementations, SymbolResolver resolver)
        => LogicalMemberGroups.DistinctDeclarations(implementations, resolver).Count == 1 ? implementations : [];

    /// <summary>
    /// The types <paramref name="typeName"/> names, held to the arities the runtime name states.
    /// The lookup name drops backtick arity, so "Box`1" also finds a non-generic Box, and
    /// "Outer`2.Inner" finds the Inner of every Outer. When <paramref name="arityTypeName"/>
    /// states arities the found types lack, the types that have them are returned instead and
    /// Corrected is true; that list is empty when no type has them, and when a stated arity is
    /// not a number an int holds. Demystified frames pass null: they state no backtick arity.
    /// </summary>
    private static (IReadOnlyList<INamedTypeSymbol> Types, bool Corrected) FindTypes(
        SymbolResolver resolver, string typeName, string? arityTypeName)
    {
        var types = resolver.FindNamedTypes(typeName);
        if (arityTypeName == null || StatedArities(arityTypeName, typeName) is not { } stated
            || types.All(type => HasArities(type, stated)))
            return (types, false);

        var fitting = resolver.TypesBySimpleName.TryGetValue(stated[^1].Name, out var sameName)
            ? sameName
                .Where(type => HasArities(type, stated)
                    && string.Equals(type.ToDisplayString(InterfaceNameFormat), typeName, StringComparison.Ordinal))
                .ToList()
            : [];
        return (fitting, true);
    }

    /// <summary>
    /// The segments of <paramref name="runtimeTypeName"/> that spell <paramref name="typeName"/>,
    /// each with the arity its backtick states: 0 without one, null when the number does not fit
    /// an int. An explicit implementation's runtime name continues with the interface
    /// ("Ns.Box`1.Ns.IKeyed" for "Ns.Box"), so only the leading segments count. Null when the
    /// runtime name does not start with <paramref name="typeName"/>'s segments.
    /// </summary>
    private static List<(string Name, int? Arity)>? StatedArities(string runtimeTypeName, string typeName)
    {
        var names = typeName.Split('.');
        var segments = RuntimeSegments(runtimeTypeName);
        if (segments.Count < names.Length)
            return null;

        segments = segments.GetRange(0, names.Length);
        for (var i = 0; i < names.Length; i++)
        {
            if (!string.Equals(segments[i].Name, names[i], StringComparison.Ordinal))
                return null;
        }
        return segments;
    }

    /// <summary>Splits a runtime type name at its top-level '.' and '+'. Dots inside an
    /// interface's type arguments ("IRepo&lt;System.String&gt;") stay in their segment, whose
    /// type arguments are then dropped; a generated name such as "&lt;Run&gt;d__2" is kept whole.</summary>
    private static List<(string Name, int? Arity)> RuntimeSegments(string runtimeTypeName)
    {
        var segments = new List<(string Name, int? Arity)>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i <= runtimeTypeName.Length; i++)
        {
            var c = i < runtimeTypeName.Length ? runtimeTypeName[i] : '.';
            if (c is '<' or '[')
                depth++;
            else if (c is '>' or ']')
                depth--;
            else if (c is '.' or '+' && depth == 0)
            {
                segments.Add(ParseSegment(runtimeTypeName[start..i]));
                start = i + 1;
            }
        }
        return segments;
    }

    private static (string Name, int? Arity) ParseSegment(string segment)
    {
        var angle = segment.IndexOf('<');
        if (angle > 0)
            segment = segment[..angle];

        var backtick = segment.LastIndexOf('`');
        if (backtick <= 0 || backtick == segment.Length - 1)
            return (segment, 0);

        var digits = segment[(backtick + 1)..];
        if (!digits.All(char.IsAsciiDigit))
            return (segment, 0);

        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var arity)
            ? (segment[..backtick], arity)
            : (segment[..backtick], null);
    }

    /// <summary>Whether <paramref name="type"/> and the types containing it have the arities the
    /// innermost segments state: "Outer`2.Inner" asks Inner for 0 and Outer for 2. The segments
    /// beyond the outermost type are namespaces, which have no arity.</summary>
    private static bool HasArities(INamedTypeSymbol type, List<(string Name, int? Arity)> stated)
    {
        var current = type;
        for (var i = stated.Count - 1; i >= 0 && current != null; i--, current = current.ContainingType)
        {
            if (stated[i].Arity != current.Arity)
                return false;
        }
        return true;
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
    /// a 'T..ctor' member name can never match a metadata member lookup. The display name has
    /// lost the backtick arity, so it is not tried when the runtime name states one: "Box`1" or
    /// an arity no type has would otherwise settle for the non-generic Box.
    /// </summary>
    /// <summary>
    /// The member, else the type, from the metadata resolver. A method of another arity than the frame's
    /// <paramref name="methodArity"/> is no match, so the resolver skips it and goes on to the next member of that
    /// name: the generic method the arity filter rejected is not handed back, and an inherited overload of the right
    /// arity is not hidden by an earlier one of another arity. Among those, an overload with the frame's
    /// <paramref name="parameterCount"/> wins, as it does for source candidates; without one, the first that fits the
    /// arity is taken, so the frame still names a method rather than its type. A runtime frame also states the arity of
    /// the containing type, <paramref name="arityTypeName"/>: "Box" is not <c>Box&lt;T&gt;</c>, which the resolver's
    /// source lookup reaches by its arity-free name, so a member or type of other arities is no match either.
    /// </summary>
    private static ISymbol? ResolveViaMetadata(
        MetadataSymbolResolver metadata, DemangledTarget target, string? arityTypeName, bool isConstructor,
        int? methodArity, int parameterCount)
    {
        var skipDisplayName = string.Equals(target.RuntimeTypeName, target.TypeName, StringComparison.Ordinal)
            || target.RuntimeTypeName.Contains('`', StringComparison.Ordinal);
        var stated = arityTypeName == null ? null : StatedArities(arityTypeName, target.TypeName);
        // Only a type of the frame's name answers for the arity the frame states. A member inherited from a base
        // ("Derived : Base<int>") is declared on another type, reached through the frame's own type.
        bool HasStatedArities(INamedTypeSymbol? type) => stated == null || type == null
            || !string.Equals(type.Name, stated[^1].Name, StringComparison.Ordinal) || HasArities(type, stated);
        if (!isConstructor)
        {
            bool FitsArity(ISymbol symbol) => HasStatedArities(symbol as INamedTypeSymbol ?? symbol.ContainingType)
                && (symbol is not IMethodSymbol method || methodArity is not { } arity || method.Arity == arity);
            bool FitsSignature(ISymbol symbol) => FitsArity(symbol)
                && (symbol is not IMethodSymbol method || method.Parameters.Length == parameterCount);
            var member = ResolveMember(FitsSignature) ?? ResolveMember(FitsArity);
            if (member != null)
                return member.Symbol;
        }

        bool FitsType(ISymbol symbol) => symbol is not INamedTypeSymbol type || HasStatedArities(type);
        var type = metadata.Resolve(target.RuntimeTypeName, FitsType)
            ?? (skipDisplayName ? null : metadata.Resolve(target.TypeName, FitsType));
        return type?.Symbol;

        ResolvedSymbol? ResolveMember(Func<ISymbol, bool> accept)
            => metadata.Resolve($"{target.RuntimeTypeName}.{target.MethodName}", accept)
               ?? (skipDisplayName ? null : metadata.Resolve($"{target.TypeName}.{target.MethodName}", accept));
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
