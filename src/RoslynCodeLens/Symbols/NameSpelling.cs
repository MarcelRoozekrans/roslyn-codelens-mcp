using System.Text.RegularExpressions;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// The one spelling in which names are indexed and looked up. C# can write a name in several ways: an identifier with or
/// without its "@", and a type argument list with or without spaces.
/// </summary>
internal static partial class NameSpelling
{
    /// <summary>
    /// The name without the "@" of escaped identifiers and without the spaces around the brackets and commas of a type
    /// argument list: "N.@event.Pair&lt;K, @in&gt;" becomes "N.event.Pair&lt;K,in&gt;".
    /// </summary>
    public static string Normalize(string name)
        => name.AsSpan().ContainsAny('@', ' ') ? OptionalPattern().Replace(name, "") : name;

    // A compiler can put an "@" inside a name, "clo@12", which is part of it.
    [GeneratedRegex(@"(?<![\w@])@(?=[\p{L}_])|(?<=[<,]) +| +(?=[<>,])", RegexOptions.CultureInvariant)]
    private static partial Regex OptionalPattern();
}
