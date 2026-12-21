using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.StackTrace;

/// <summary>
/// The parameter list a frame writes, as type names to hold overloads to. The runtime writes CLR names
/// ("Int32 id", "Dictionary`2 map", "Int32&amp; x"), Demystifier C# ones ("int id", "Dictionary&lt;string, int&gt; map",
/// "ref int x"). Each type is compared by its own simple name, with array and pointer suffixes: type arguments and
/// namespaces are not, as the runtime does not write them. A type this cannot read matches any parameter.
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

    private static readonly string[] Modifiers = ["ref readonly ", "ref ", "out ", "in ", "params ", "this ", "scoped ", "readonly "];

    private readonly IReadOnlyList<string?> _types;

    private FrameParameters(IReadOnlyList<string?> types) => _types = types;

    /// <summary>The number of parameters the frame lists.</summary>
    public int Count => _types.Count;

    /// <summary>Reads <paramref name="parameters"/>, the text between a frame's parentheses.</summary>
    public static FrameParameters Parse(string? parameters)
        => new(string.IsNullOrWhiteSpace(parameters) ? [] : SplitTopLevel(parameters).Select(TypeKey).ToList());

    /// <summary>Whether <paramref name="method"/> takes as many parameters as the frame lists, of the types it names.</summary>
    public bool Matches(IMethodSymbol method) => MatchesTypes(method.Parameters.Select(p => p.Type).ToImmutableArray());

    /// <summary>Whether <paramref name="types"/> are as many as the listed types, and of the types they name: the
    /// parameters of a method, or the type arguments of an interface a frame spells.</summary>
    public bool MatchesTypes(ImmutableArray<ITypeSymbol> types)
    {
        if (types.Length != _types.Count)
            return false;
        for (var i = 0; i < _types.Count; i++)
        {
            var type = types[i];
            if (_types[i] is { } key && type is not IFunctionPointerTypeSymbol
                && !Fits(key, type))
                return false;
        }
        return true;
    }

    private static List<string> SplitTopLevel(string parameters)
    {
        var parts = new List<string>();
        var depth = 0;
        var start = 0;
        for (var i = 0; i < parameters.Length; i++)
        {
            switch (parameters[i])
            {
                case '<' or '[' or '(': depth++; break;
                case '>' or ']' or ')': if (depth > 0) depth--; break;
                case ',' when depth == 0:
                    parts.Add(parameters[start..i]);
                    start = i + 1;
                    break;
            }
        }
        parts.Add(parameters[start..]);
        return parts;
    }

    /// <summary>The key of one "Type name" entry, or null when its type cannot be read.</summary>
    private static string? TypeKey(string parameter)
    {
        var text = parameter.Trim();
        text = text[AfterModifiers(text)..];

        var type = TypePart(text);
        if (type.Length == 0)
            return null;

        // Peel the trailing "&", "?", "*" and "[,]" by moving an end index, so a long run of them is read once.
        var end = type.Length;
        var suffixStart = end;
        var keptLength = 0;
        while (end > 0)
        {
            var last = type[end - 1];
            if (last is '&' or '?' or '*')
            {
                end--;
                if (last != '&')
                    keptLength++;
            }
            else if (last == ']' && type.LastIndexOf('[', end - 1) is var open and > 0 && IsRank(type, open, end - 1))
            {
                keptLength += end - open;
                end = open;
            }
            else
            {
                break;
            }
        }
        // The suffix as written, without the by-ref markers the key leaves out: Demystifier writes "int?" for
        // Nullable<int> and "string?" for an annotated string.
        var suffix = new StringBuilder(keptLength);
        for (var i = end; i < suffixStart; i++)
        {
            if (type[i] != '&')
                suffix.Append(type[i]);
        }
        type = type[..end];

        if (type.StartsWith('('))
            return "ValueTuple" + suffix;
        // A compiler-generated name ("<>f__AnonymousType0`1[System.Int32]", "Outer+<>c") is not one a frame can be held to.
        if (type[LastSegmentStart(type)..].StartsWith('<'))
            return null;

        type = WithoutGenericSyntax(type);
        type = type[(type.LastIndexOfAny(['.', '+']) + 1)..];
        if (type.Length == 0)
            return null;

        return (Keywords.TryGetValue(type, out var clrName) ? clrName : type) + suffix;
    }

    /// <summary>Where the last '.' or '+' separated name of <paramref name="type"/> starts, outside its brackets.</summary>
    private static int LastSegmentStart(string type)
    {
        var depth = 0;
        for (var i = type.Length - 1; i >= 0; i--)
        {
            switch (type[i])
            {
                case '>' or ']': depth++; break;
                case '<' or '[': depth--; break;
                case '.' or '+' when depth == 0: return i + 1;
            }
        }
        return 0;
    }

    private static bool Fits(string key, ITypeSymbol type)
    {
        foreach (var pattern in SymbolKeys(type))
        {
            if (KeyMatches(key, pattern))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Whether a frame's <paramref name="key"/> fits a symbol's <paramref name="pattern"/>. A type parameter's pattern
    /// starts with '*': a frame of an instantiated generic method writes the concrete type ("Int32" for T, "Int32[]" for
    /// T[]), which the declaration does not contradict.
    /// </summary>
    private static bool KeyMatches(string key, string pattern)
        => pattern.StartsWith('*')
            ? key.Length > pattern.Length - 1 && key.EndsWith(pattern[1..], StringComparison.Ordinal)
            : string.Equals(key, pattern, StringComparison.Ordinal);

    /// <summary>
    /// <paramref name="type"/> without type argument groups and arity markers, keeping the names after them:
    /// "Outer&lt;int&gt;.Inner" and "Outer`1[System.Int32]+Inner" both become a name ending in "Inner".
    /// </summary>
    private static string WithoutGenericSyntax(string type)
    {
        var sb = new StringBuilder(type.Length);
        var depth = 0;
        for (var i = 0; i < type.Length; i++)
        {
            var c = type[i];
            if (c is '<' or '[')
            {
                depth++;
            }
            else if (c is '>' or ']')
            {
                depth--;
            }
            else if (depth == 0 && c == '`')
            {
                while (i + 1 < type.Length && char.IsAsciiDigit(type[i + 1]))
                    i++;
            }
            else if (depth == 0)
            {
                sb.Append(c);
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Where the type of a parameter starts, after its modifiers. Modifiers combine: "scoped ref int x", "this ref
    /// readonly int x". An index moves past them, so a long run of them is read once.
    /// </summary>
    private static int AfterModifiers(string text)
    {
        var start = 0;
        while (LeadingModifier(text, start) is { } modifier)
        {
            start += modifier.Length;
            while (start < text.Length && char.IsWhiteSpace(text[start]))
                start++;
        }
        return start;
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
            if (type[i] != ',')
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
        var type = space < 0 ? text : text[..space];
        return string.Concat(type.Where(c => !char.IsWhiteSpace(c)));
    }

    private static IEnumerable<string> SymbolKeys(ITypeSymbol type)
    {
        switch (type)
        {
            case IArrayTypeSymbol array:
                var rank = array.Rank == 1 ? "[]" : $"[{new string(',', array.Rank - 1)}]";
                return SymbolKeys(array.ElementType).Select(key => key + rank);
            case IPointerTypeSymbol pointer:
                return SymbolKeys(pointer.PointedAtType).Select(key => key + "*");
            case INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable:
                // The runtime writes "Nullable`1", Demystifier "int?"; a plain "Int32" is the non-nullable overload.
                return SymbolKeys(nullable.TypeArguments[0]).Select(key => key + "?").Prepend("Nullable");
            case IDynamicTypeSymbol:
                return ["Object"];
            case ITypeParameterSymbol:
                return ["*"];
            case { IsValueType: true }:
                return [type.Name];
            default:
                // A reference type can carry a nullable annotation in a demystified frame.
                return [type.Name, type.Name + "?"];
        }
    }
}
