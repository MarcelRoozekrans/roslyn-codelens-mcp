using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;

namespace RoslynCodeLens.StackTrace;

/// <summary>
/// The parameter list a frame writes, as types to hold overloads to. The runtime writes CLR names ("Int32 id",
/// "Dictionary`2 map", "Int32&amp; x", at times "List`1[System.Int32]"), Demystifier C# ones ("int id",
/// "Dictionary&lt;string, int&gt; map", "ref int x"). Each type is read into its simple name, the arity and type arguments
/// it writes, and its array, pointer and nullable suffixes; namespaces are not compared. A part the frame leaves out,
/// such as the type arguments of "List`1", is unknown and contradicts nothing. A type this cannot read matches any
/// parameter. The type arguments a frame writes on its method stand in for the method's type parameters.
/// </summary>
internal sealed class FrameParameters
{
    private static readonly Dictionary<string, string> Keywords = new(StringComparer.Ordinal)
    {
        ["bool"] = "Boolean", ["byte"] = "Byte", ["sbyte"] = "SByte", ["char"] = "Char", ["decimal"] = "Decimal",
        ["double"] = "Double", ["float"] = "Single", ["int"] = "Int32", ["uint"] = "UInt32", ["nint"] = "IntPtr",
        ["nuint"] = "UIntPtr", ["long"] = "Int64", ["ulong"] = "UInt64", ["short"] = "Int16", ["ushort"] = "UInt16",
        ["object"] = "Object", ["dynamic"] = "Object", ["string"] = "String", ["void"] = "Void",
    };

    private const int MaxDepth = 32;

    private const string GlobalAlias = "global::";

    private static readonly string[] Modifiers = ["ref readonly ", "ref ", "out ", "in ", "params ", "this ", "scoped ", "readonly "];

    private readonly IReadOnlyList<FrameType?> _types;
    private readonly IReadOnlyList<Passing> _passing;
    private readonly IReadOnlyList<FrameType?>? _methodTypeArguments;

    private FrameParameters(
        IReadOnlyList<(FrameType? Type, Passing Passing, bool IsNamed)> parameters, IReadOnlyList<FrameType?>? methodTypeArguments)
    {
        _types = parameters.Select(p => p.Type).ToList();
        _passing = parameters.Select(p => p.Passing).ToList();
        AreAllNamed = parameters.Count > 0 && parameters.All(p => p.IsNamed);
        _methodTypeArguments = methodTypeArguments;
    }

    /// <summary>The number of parameters the frame lists.</summary>
    public int Count => _types.Count;

    /// <summary>For each parameter, whether it is written without a marker for passing by reference.</summary>
    public IReadOnlyList<bool> UnmarkedParameters => _passing.Select(p => p == Passing.Value).ToList();

    /// <summary>Whether there are parameters and each is written with its name, "Int32 id", as a frame does.</summary>
    public bool AreAllNamed { get; }

    /// <summary>
    /// Reads <paramref name="parameters"/>, the text between a frame's parentheses, and
    /// <paramref name="methodTypeArguments"/>, the text between the brackets after its method name, when it writes any.
    /// </summary>
    public static FrameParameters Parse(string? parameters, string? methodTypeArguments = null)
        => new(
            string.IsNullOrWhiteSpace(parameters)
                ? []
                : SplitTopLevel(parameters).Select(ParseParameter).ToList(),
            string.IsNullOrWhiteSpace(methodTypeArguments)
                ? null
                : SplitTopLevel(methodTypeArguments).Select(e => ParseArgumentEntry(e, depth: 0)).ToList());

    /// <summary>Whether <paramref name="method"/> takes as many parameters as the frame lists, of the types it names and
    /// passed the way the frame says.</summary>
    /// <param name="method">The method to compare.</param>
    /// <param name="compareNamespaces">Whether a type written with more than its simple name must be the type of that name.</param>
    /// <param name="unmarkedFitsAnyRefKind">Whether a parameter without a marker, "Int32 x", also fits one that is passed
    /// by reference. The runtime always writes the marker, but a person who types a request can leave it out.</param>
    public bool Matches(IMethodSymbol method, bool compareNamespaces = false, bool unmarkedFitsAnyRefKind = false)
    {
        // Type arguments of another count than the method's type parameters bind none of them.
        var bindings = _methodTypeArguments is { } written && written.Count == method.Arity ? written : null;
        if (!MatchesTypes(method.Parameters.Select(p => p.Type).ToImmutableArray(), bindings, compareNamespaces))
            return false;
        for (var i = 0; i < _passing.Count; i++)
        {
            if (!Fits(_passing[i], method.Parameters[i].RefKind) && !(unmarkedFitsAnyRefKind && _passing[i] == Passing.Value))
                return false;
        }
        return true;
    }

    /// <summary>How a frame writes a parameter is passed.</summary>
    private enum Passing
    {
        /// <summary>By value: no marker.</summary>
        Value,

        /// <summary>By reference of an unstated kind: the runtime's "Int32&amp;".</summary>
        Reference,

        /// <summary>Demystifier's "ref".</summary>
        Ref,

        /// <summary>Demystifier's "out".</summary>
        Out,

        /// <summary>Demystifier's "in" or "ref readonly".</summary>
        In,
    }

    /// <summary>
    /// Whether a parameter passed as <paramref name="refKind"/> can be written as <paramref name="passing"/>. A
    /// "ref readonly" parameter is new in C# 12, and a Demystifier that predates it writes it as "ref" or "in".
    /// </summary>
    private static bool Fits(Passing passing, RefKind refKind) => passing switch
    {
        Passing.Value => refKind == RefKind.None,
        Passing.Reference => refKind != RefKind.None,
        Passing.Ref => refKind is RefKind.Ref or RefKind.RefReadOnlyParameter,
        Passing.Out => refKind == RefKind.Out,
        _ => refKind is RefKind.In or RefKind.RefReadOnlyParameter,
    };

    /// <summary>
    /// One "Type name" entry: its type, whether it is passed by reference, and whether it has a name. The runtime marks that with "&amp;"
    /// ("Int32&amp; x"), Demystifier with a modifier ("ref int x", "out int x", "in int x").
    /// </summary>
    private static (FrameType? Type, Passing Passing, bool IsNamed) ParseParameter(string parameter)
    {
        var (text, passing) = SkipModifiers(parameter.Trim());
        var type = TypePart(text);
        if (passing == Passing.Value && type.TrimEnd().EndsWith('&'))
            passing = Passing.Reference;
        // What follows the type is its name only if it can be one: "int []" is an array type, not a parameter "[]".
        var isNamed = SyntaxFacts.IsValidIdentifier(text[type.Length..].Trim().TrimStart('@'));
        return (ParseType(type, depth: 0), passing, isNamed);
    }

    /// <summary>Whether <paramref name="types"/> are as many as the listed types, and of the types they name: the
    /// parameters of a method, or the type arguments of an interface a frame spells. With
    /// <paramref name="compareNamespaces"/>, a type written with more than its simple name is held to its full name.</summary>
    public bool MatchesTypes(ImmutableArray<ITypeSymbol> types, bool compareNamespaces = false)
        => MatchesTypes(types, bindings: null, compareNamespaces);

    private bool MatchesTypes(
        ImmutableArray<ITypeSymbol> types, IReadOnlyList<FrameType?>? bindings, bool compareNamespaces)
    {
        if (types.Length != _types.Count)
            return false;
        for (var i = 0; i < _types.Count; i++)
        {
            if (_types[i] is { } written && !Fits(written, types[i], bindings, compareNamespaces))
                return false;
        }
        return true;
    }

    /// <summary>One '.' or '+' separated name of a type: "Outer`1[System.Int32]", "Dictionary&lt;string, int&gt;", "Inner".</summary>
    /// <param name="Name">The simple name, without arity marker or type arguments.</param>
    /// <param name="Arity">The arity the frame states, by a backtick or by the type arguments it writes; null when it states none.</param>
    /// <param name="Arguments">The type arguments written, an unreadable one null; null when the frame writes none.</param>
    /// <param name="IsTuple">Whether the frame writes the type in tuple syntax, "(int, string)".</param>
    private sealed record TypeLevel(string Name, int? Arity, IReadOnlyList<FrameType?>? Arguments, bool IsTuple = false);

    /// <summary>A type a frame writes: its names from outermost to innermost, and the array ranks, pointers and "?"
    /// written after them, without the by-ref markers a frame can add.</summary>
    /// <param name="Levels">The names, outermost first, without "global::".</param>
    /// <param name="Suffix">The array ranks, pointers and "?".</param>
    /// <param name="IsRooted">Whether the names start with "global::", so that even a single one is a full name.</param>
    private sealed record FrameType(IReadOnlyList<TypeLevel> Levels, string Suffix, bool IsRooted = false)
    {
        public TypeLevel Type => Levels[^1];

        /// <summary>Whether more than the type's simple name is written.</summary>
        public bool IsQualified => IsRooted || Levels.Count > 1;
    }

    private static List<string> SplitTopLevel(string text)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')': if (depth > 0) depth--; break;
                case ',' when depth == 0:
                    parts.Add(text[start..i]);
                    start = i + 1;
                    break;
            }
        }
        parts.Add(text[start..]);
        return parts;
    }

    /// <summary>
    /// One entry of a type argument list. The runtime can write an argument assembly-qualified and bracketed,
    /// "[System.Int32, System.Private.CoreLib, Version=...]": the assembly is no part of the type.
    /// </summary>
    private static FrameType? ParseArgumentEntry(string entry, int depth)
    {
        var text = entry.Trim();
        if (text.Length > 1 && text[0] == '[' && MatchingClose(text, 0) == text.Length - 1)
            text = SplitTopLevel(text[1..^1])[0].Trim();
        return ParseType(text, depth);
    }

    /// <summary>
    /// The type <paramref name="text"/> writes, or null when it cannot be read. A type nested in more than
    /// <see cref="MaxDepth"/> type arguments or tuples is not read, so a pasted line cannot nest the parser out of stack.
    /// </summary>
    private static FrameType? ParseType(string text, int depth)
    {
        if (depth > MaxDepth)
            return null;
        var (end, suffix) = PeelSuffix(text);
        var core = text[..end].Trim();
        if (core.Length == 0)
            return null;

        if (core[0] == '(')
        {
            if (MatchingClose(core, 0) != core.Length - 1)
                return null;
            var elements = SplitTopLevel(core[1..^1]).Select(e => ParseType(TypePart(e.Trim()), depth + 1)).ToList();
            return new FrameType([new TypeLevel("ValueTuple", elements.Count, elements, IsTuple: true)], suffix);
        }

        var isRooted = core.StartsWith(GlobalAlias, StringComparison.Ordinal);
        if (isRooted)
            core = core[GlobalAlias.Length..];
        var segments = SplitLevels(core);
        // A compiler-generated name ("<>f__AnonymousType0`1[System.Int32]", "Outer+<>c") is not one a frame can be
        // held to, nor is "__Canon", the runtime's stand-in for the reference types shared generic code runs over.
        var last = RemoveWhitespace(segments[^1]);
        if (last.Length == 0 || last.StartsWith('<') || last is "__Canon")
            return null;

        var levels = segments.Select(segment => ParseLevel(segment, depth)).ToList();
        if (levels[^1].Name.Length == 0)
            return null;
        DistributeRuntimeArguments(levels);
        if (Keywords.TryGetValue(levels[^1].Name, out var clrName))
            levels[^1] = levels[^1] with { Name = clrName };
        return new FrameType(levels, suffix, isRooted);
    }

    /// <summary>
    /// Where the type of <paramref name="text"/> ends before its trailing "&amp;", "?", "*" and "[,]", and those
    /// suffixes without the by-ref markers. An end index moves past them, so a long run of them is read once.
    /// </summary>
    private static (int End, string Suffix) PeelSuffix(string text)
    {
        var end = text.Length;
        var kept = new List<string>();
        while (end > 0)
        {
            var last = text[end - 1];
            if (char.IsWhiteSpace(last) || last == '&')
            {
                end--;
            }
            else if (last is '?' or '*')
            {
                end--;
                kept.Add(last == '?' ? "?" : "*");
            }
            else if (last == ']' && text.LastIndexOf('[', end - 1) is var open and > 0 && IsRank(text, open, end - 1))
            {
                kept.Add(RemoveWhitespace(text[open..end]));
                end = open;
            }
            else
            {
                break;
            }
        }
        kept.Reverse();
        return (end, string.Concat(kept));
    }

    /// <summary>The '.' or '+' separated names of <paramref name="type"/>, outside its brackets.</summary>
    private static List<string> SplitLevels(string type)
    {
        var segments = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < type.Length; i++)
        {
            switch (type[i])
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')': if (depth > 0) depth--; break;
                case '.' or '+' when depth == 0:
                    segments.Add(type[start..i]);
                    start = i + 1;
                    break;
            }
        }
        segments.Add(type[start..]);
        return segments;
    }

    /// <summary>Reads one name: "List", "List`1", "List`1[System.Int32]", "List&lt;int&gt;".</summary>
    private static TypeLevel ParseLevel(string segment, int depth)
    {
        var text = segment.Trim();
        var marker = text.IndexOfAny(['`', '<', '[']);
        if (marker <= 0)
            return new TypeLevel(RemoveWhitespace(text), null, null);

        var name = RemoveWhitespace(text[..marker]);
        int? arity = null;
        var i = marker;
        if (text[i] == '`')
        {
            var digits = i + 1;
            while (digits < text.Length && char.IsAsciiDigit(text[digits]))
                digits++;
            // Digits too many to read state an arity no type has, which is a contradiction rather than an unknown.
            if (digits > i + 1)
                arity = int.TryParse(text.AsSpan(i + 1, digits - i - 1), NumberStyles.None, CultureInfo.InvariantCulture, out var stated)
                    ? stated
                    : int.MaxValue;
            i = digits;
            while (i < text.Length && char.IsWhiteSpace(text[i]))
                i++;
        }
        if (i >= text.Length || text[i] is not ('<' or '[') || MatchingClose(text, i) != text.Length - 1)
            return new TypeLevel(name, arity, null);

        var inner = text[(i + 1)..^1];
        if (text[i] == '<')
        {
            var arguments = SplitTopLevel(inner).Select(e => ParseType(e.Trim(), depth + 1)).ToList();
            return new TypeLevel(name, arguments.Count, arguments);
        }
        return new TypeLevel(name, arity, SplitTopLevel(inner).Select(e => ParseArgumentEntry(e, depth + 1)).ToList());
    }

    /// <summary>
    /// The runtime writes the type arguments of a nested generic type after its innermost name, outermost first:
    /// "Outer`1+Inner[System.Int32]" is Outer&lt;int&gt;.Inner. Bracketed arguments are handed to the names whose
    /// backtick arities they add up to; arguments that do not add up are unknown.
    /// </summary>
    private static void DistributeRuntimeArguments(List<TypeLevel> levels)
    {
        var innermost = levels.Count - 1;
        // Summed wide: arities a line states can add up past int.MaxValue.
        long statedArity = 0;
        var outerArguments = false;
        for (var k = 0; k < levels.Count; k++)
        {
            statedArity += levels[k].Arity ?? 0;
            if (k < innermost && levels[k].Arguments != null)
                outerArguments = true;
        }
        for (var k = 0; k < levels.Count; k++)
        {
            if (levels[k].Arguments is not { } arguments || levels[k].Arity == arguments.Count)
                continue;
            if (k == innermost && !outerArguments && statedArity == arguments.Count)
            {
                var offset = 0;
                for (var j = 0; j < levels.Count; j++)
                {
                    var own = new List<FrameType?>(levels[j].Arity ?? 0);
                    for (var n = 0; n < levels[j].Arity; n++)
                        own.Add(arguments[offset++]);
                    levels[j] = levels[j] with { Arguments = levels[j].Arity == null ? null : own };
                }
                return;
            }
            levels[k] = levels[k] with { Arguments = null };
        }
    }

    /// <summary>Whether the frame's <paramref name="written"/> type fits <paramref name="type"/>, with the method's type
    /// parameters standing for <paramref name="bindings"/> when the frame writes them.</summary>
    private static bool Fits(
        FrameType written, ITypeSymbol type, IReadOnlyList<FrameType?>? bindings, bool compareNamespaces)
    {
        if (type is IFunctionPointerTypeSymbol)
            return true;
        foreach (var (core, suffix) in Shapes(type))
        {
            if (FitsShape(written, core, suffix, bindings, compareNamespaces))
                return true;
        }
        return false;
    }

    /// <summary>
    /// The ways a frame can write <paramref name="type"/>: a core type and the suffixes after it. The runtime writes
    /// "Nullable`1", Demystifier "int?"; a plain "Int32" is the non-nullable overload. A reference type, or a type
    /// parameter declared "T?", can carry a nullable annotation in a demystified frame.
    /// </summary>
    private static IEnumerable<(ITypeSymbol Core, string Suffix)> Shapes(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                var rank = array.Rank == 1 ? "[]" : $"[{new string(',', array.Rank - 1)}]";
                return Shapes(array.ElementType).Select(s => (s.Core, s.Suffix + rank));
            case IPointerTypeSymbol pointer:
                return Shapes(pointer.PointedAtType).Select(s => (s.Core, s.Suffix + "*"));
            case INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable:
                return Shapes(nullable.TypeArguments[0]).Select(s => (s.Core, s.Suffix + "?")).Prepend((type, ""));
            case ITypeParameterSymbol { NullableAnnotation: not NullableAnnotation.Annotated }:
                // Only a parameter declared "T?" is written with a "?" the type argument does not carry.
                return [(type, "")];
            case { IsValueType: true } and not ITypeParameterSymbol:
                return [(type, "")];
            default:
                return [(type, ""), (type, "?")];
        }
    }

    private static bool FitsShape(
        FrameType written, ITypeSymbol core, string suffix, IReadOnlyList<FrameType?>? bindings, bool compareNamespaces)
    {
        if (core is ITypeParameterSymbol parameter)
        {
            // A type parameter takes the concrete type a frame of an instantiated method writes ("Int32" for T,
            // "Int32[]" for T[]); a method's own stands for the type argument the frame writes in its place.
            if (!written.Suffix.EndsWith(suffix, StringComparison.Ordinal))
                return false;
            var bound = parameter.TypeParameterKind == TypeParameterKind.Method && bindings != null
                && parameter.Ordinal < bindings.Count
                ? bindings[parameter.Ordinal]
                : null;
            return bound == null
                || Equivalent(written with { Suffix = written.Suffix[..^suffix.Length] }, bound, compareNamespaces);
        }
        return string.Equals(written.Suffix, suffix, StringComparison.Ordinal)
            && FitsNamed(written, core, bindings, compareNamespaces);
    }

    private static bool FitsNamed(
        FrameType written, ITypeSymbol core, IReadOnlyList<FrameType?>? bindings, bool compareNamespaces)
    {
        var name = core is IDynamicTypeSymbol ? "Object" : core.Name;
        if (!string.Equals(written.Type.Name, name, StringComparison.Ordinal))
            return false;
        if (core is not INamedTypeSymbol named)
            return written.Type.Arity is null or 0;
        if (compareNamespaces && written.IsQualified && !SpellsFullName(written, named))
            return false;
        if (!FitsLevel(written.Type, named, bindings, compareNamespaces))
            return false;
        // An enclosing generic type is held to the type arguments the frame writes on it: "Outer<int>.Inner". Its name
        // is not compared, as a frame's '.' does not tell an enclosing type from a namespace.
        var container = named.ContainingType;
        for (var i = written.Levels.Count - 2; i >= 0 && container != null; i--)
        {
            if (!FitsLevel(written.Levels[i], container, bindings, compareNamespaces))
                return false;
            container = container.ContainingType;
        }
        return true;
    }

    /// <summary>Whether <paramref name="written"/>'s names are <paramref name="type"/>'s and those of the types and
    /// namespaces around it.</summary>
    private static bool SpellsFullName(FrameType written, INamedTypeSymbol type)
    {
        INamespaceOrTypeSymbol? current = type;
        for (var i = written.Levels.Count - 1; i >= 0; i--)
        {
            if (current == null || !string.Equals(written.Levels[i].Name, current.Name, StringComparison.Ordinal))
                return false;
            current = (INamespaceOrTypeSymbol?)current.ContainingType ?? current.ContainingNamespace;
        }
        return current is null or INamespaceSymbol { IsGlobalNamespace: true };
    }

    /// <summary>Whether the arity and type arguments <paramref name="level"/> writes fit <paramref name="type"/>'s.</summary>
    private static bool FitsLevel(
        TypeLevel level, INamedTypeSymbol type, IReadOnlyList<FrameType?>? bindings, bool compareNamespaces)
    {
        var arguments = level.IsTuple && type.IsTupleType
            ? type.TupleElements.Select(e => e.Type).ToImmutableArray()
            : type.TypeArguments;
        if (level.Arity is { } arity && arity != arguments.Length)
            return false;
        if (level.Arguments is not { } written)
            return true;
        if (written.Count != arguments.Length)
            return false;
        for (var i = 0; i < written.Count; i++)
        {
            if (written[i] is { } argument && !Fits(argument, arguments[i], bindings, compareNamespaces))
                return false;
        }
        return true;
    }

    /// <summary>Whether two types a frame writes can be one type: what either leaves out contradicts nothing. With
    /// <paramref name="compareNamespaces"/>, two types written with more than their simple names have the same full name.</summary>
    private static bool Equivalent(FrameType a, FrameType b, bool compareNamespaces)
    {
        // The runtime writes Nullable`1 where Demystifier writes "int?": both are one type. A "?" is not dropped
        // otherwise: without a symbol it cannot tell an annotated reference type from Nullable<T>.
        a = WithNullableAsSuffix(a);
        b = WithNullableAsSuffix(b);
        var aOpen = IsNullableOfUnwrittenType(a);
        if (aOpen != IsNullableOfUnwrittenType(b))
        {
            var (open, other) = aOpen ? (a, b) : (b, a);
            return string.Equals(other.Suffix, "?" + open.Suffix, StringComparison.Ordinal);
        }
        if (!string.Equals(a.Suffix, b.Suffix, StringComparison.Ordinal))
            return false;
        var compareAllNames = compareNamespaces && a.IsQualified && b.IsQualified;
        if (compareAllNames && a.Levels.Count != b.Levels.Count)
            return false;
        // Otherwise names are compared innermost only: a namespace one of them writes is no enclosing type the other leaves out.
        for (int i = a.Levels.Count - 1, j = b.Levels.Count - 1; i >= 0 && j >= 0; i--, j--)
        {
            if (!EquivalentLevels(
                    a.Levels[i], b.Levels[j], compareNames: compareAllNames || i == a.Levels.Count - 1, compareNamespaces))
                return false;
        }
        return true;
    }

    /// <summary><paramref name="type"/> with a Nullable&lt;X&gt; it writes read as "X?".</summary>
    private static FrameType WithNullableAsSuffix(FrameType type)
        => IsNullable(type.Type) && type.Type.Arguments is [{ } underlying]
            ? underlying with { Suffix = underlying.Suffix + "?" + type.Suffix }
            : type;

    /// <summary>Whether <paramref name="type"/> is a Nullable that does not write its type argument.</summary>
    private static bool IsNullableOfUnwrittenType(FrameType type)
        => IsNullable(type.Type) && type.Type.Arguments is not [{ }];

    /// <summary>Whether <paramref name="level"/> names Nullable&lt;T&gt;: a bare "Nullable" states no arity, which is no contradiction.</summary>
    private static bool IsNullable(TypeLevel level)
        => level.Arity is null or 1 && string.Equals(level.Name, "Nullable", StringComparison.Ordinal);

    private static bool EquivalentLevels(TypeLevel a, TypeLevel b, bool compareNames, bool compareNamespaces)
    {
        if (compareNames && !string.Equals(a.Name, b.Name, StringComparison.Ordinal))
            return false;
        if (a.Arity is { } left && b.Arity is { } right && left != right)
            return false;
        if (a.Arguments is not { } first || b.Arguments is not { } second)
            return true;
        if (first.Count != second.Count)
            return false;
        for (var i = 0; i < first.Count; i++)
        {
            if (first[i] is { } x && second[i] is { } y && !Equivalent(x, y, compareNamespaces))
                return false;
        }
        return true;
    }

    /// <summary>The index of the bracket that closes the one at <paramref name="open"/>, or -1.</summary>
    private static int MatchingClose(string text, int open)
    {
        var depth = 0;
        for (var i = open; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')':
                    if (--depth == 0)
                        return i;
                    break;
            }
        }
        return -1;
    }

    /// <summary>
    /// <paramref name="text"/> after its modifiers, and how they pass it. Modifiers combine: "scoped ref int x",
    /// "this ref readonly int x". An index moves past them, so a long run of them is read once.
    /// </summary>
    private static (string Text, Passing Passing) SkipModifiers(string text)
    {
        var start = 0;
        var passing = Passing.Value;
        while (LeadingModifier(text, start) is { } modifier)
        {
            passing = modifier switch
            {
                "ref " => Passing.Ref,
                "out " => Passing.Out,
                "in " or "ref readonly " => Passing.In,
                _ => passing,
            };
            start += modifier.Length;
            while (start < text.Length && char.IsWhiteSpace(text[start]))
                start++;
        }
        return (text[start..], passing);
    }

    /// <summary>The modifier <paramref name="text"/> has at <paramref name="start"/>, else null.</summary>
    private static string? LeadingModifier(string text, int start)
    {
        foreach (var modifier in Modifiers)
        {
            if (string.CompareOrdinal(text, start, modifier, 0, modifier.Length) == 0)
                return modifier;
        }
        return null;
    }

    /// <summary>Whether the brackets from <paramref name="open"/> to <paramref name="close"/> hold an array rank: "[]", "[,]".</summary>
    private static bool IsRank(string type, int open, int close)
    {
        for (var i = open + 1; i < close; i++)
        {
            if (type[i] != ',' && !char.IsWhiteSpace(type[i]))
                return false;
        }
        return true;
    }

    /// <summary>The type of a "Type name" entry: all but the trailing name, when there is one outside brackets.</summary>
    private static string TypePart(string text)
    {
        var depth = 0;
        var space = -1;
        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')': if (depth > 0) depth--; break;
                case ' ' when depth == 0: space = i; break;
            }
        }
        return space < 0 ? text : text[..space];
    }

    private static string RemoveWhitespace(string text)
    {
        if (!text.Any(char.IsWhiteSpace))
            return text;
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (!char.IsWhiteSpace(c))
                sb.Append(c);
        }
        return sb.ToString();
    }
}
