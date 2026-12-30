using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// A symbol request split into the name to look up and the signature that selects among the symbols of that name.
/// </summary>
/// <remarks>
/// <para>
/// The server prints overloads with a parameter list (get_overloads: <c>Printer.Print(int)</c>, go_to_definition:
/// <c>Demo.Printer.Print(int)</c>), so a request may carry one back. Accepted forms, each selecting one overload:
/// </para>
/// <list type="bullet">
/// <item>a C# parameter list with keyword or metadata type names, qualified or not: <c>Print(int)</c>,
/// <c>Print(System.Int32)</c>, <c>Print(List&lt;int&gt;, ref int)</c>; a method's type parameters may precede it:
/// <c>Echo&lt;T&gt;(T)</c>;</item>
/// <item>a documentation comment id: <c>M:Demo.Printer.Print(System.Int32)</c>,
/// <c>M:Demo.Widget.#ctor(System.Int32)</c>.</item>
/// </list>
/// <para>
/// A parameter type written with a namespace or containing type must end in it: <c>A.Item</c> selects
/// <c>Demo.A.Item</c>, not <c>Demo.B.Item</c>; a simple name or keyword matches whatever qualifies it. A parameter written
/// without <c>ref</c>, <c>out</c> or <c>in</c> matches any ref kind, unless an overload takes it by value; when the
/// overloads it matches differ only in ref kinds and none takes it by value, the request is ambiguous
/// (<see cref="Select{T}"/>).
/// </para>
/// </remarks>
public sealed partial class SignatureQuery
{
    private const string ConstructorDocumentationName = "#ctor";

    private static readonly SymbolDisplayFormat ParameterTypeFormat = new(
        globalNamespaceStyle: SymbolDisplayGlobalNamespaceStyle.Omitted,
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.None);

    private static readonly SymbolDisplayFormat AnnotatedParameterTypeFormat = ParameterTypeFormat
        .AddMiscellaneousOptions(SymbolDisplayMiscellaneousOptions.IncludeNullableReferenceTypeModifier);

    private static readonly Dictionary<string, string> KeywordTypes = new(StringComparer.Ordinal)
    {
        ["bool"] = "Boolean", ["byte"] = "Byte", ["sbyte"] = "SByte", ["char"] = "Char",
        ["short"] = "Int16", ["ushort"] = "UInt16", ["int"] = "Int32", ["uint"] = "UInt32",
        ["long"] = "Int64", ["ulong"] = "UInt64", ["nint"] = "IntPtr", ["nuint"] = "UIntPtr",
        ["float"] = "Single", ["double"] = "Double", ["decimal"] = "Decimal",
        ["string"] = "String", ["object"] = "Object", ["void"] = "Void",
    };

    private readonly IReadOnlyList<RequestedParameter>? _parameters;
    private readonly int? _typeParameterCount;
    private readonly string? _documentationId;

    private SignatureQuery(
        string name, IReadOnlyList<RequestedParameter>? parameters, int? typeParameterCount, string? documentationId,
        string? metadataName = null)
    {
        Name = NameSpelling.Normalize(name);
        MetadataName = metadataName ?? Name;
        Text = name;
        _parameters = parameters;
        _typeParameterCount = typeParameterCount;
        _documentationId = documentationId;
    }

    /// <summary>
    /// The name to look up, without a documentation id prefix, parameter list or method type parameters. A
    /// documentation id's constructor name <c>#ctor</c> becomes <c>.ctor</c>, as in <c>Demo.Widget..ctor</c>. It is in
    /// the spelling of <see cref="NameSpelling"/>, whatever that of the request.
    /// </summary>
    /// <remarks>
    /// A documentation id's generic arity markers are removed, since the source indexes hold <c>Demo.Box</c> and
    /// <c>Demo.Box&lt;T&gt;</c>: <c>M:Demo.Box`1.Run(System.Int32)</c> looks up <c>Demo.Box.Run</c>.
    /// </remarks>
    public string Name { get; }

    /// <summary>
    /// The name to look up among metadata types, which <see cref="Compilation.GetTypeByMetadataName"/> knows by their
    /// arity: a documentation id keeps <c>List`1</c>. Other requests use <see cref="Name"/>.
    /// </summary>
    public string MetadataName { get; }

    /// <summary>The request as written, for messages.</summary>
    private string Text { get; init; }

    /// <summary>Whether the request carries a signature, so that <see cref="Matches"/> can reject a symbol.</summary>
    public bool HasSignature => _parameters != null || _documentationId != null;

    /// <summary>
    /// Whether the request is a documentation id, whose type names carry their arity: its <see cref="Name"/> may name
    /// a generic type and a non-generic one of the same name, and only <see cref="Matches"/> tells them apart.
    /// </summary>
    public bool IsDocumentationId => _documentationId != null;

    public static SignatureQuery Parse(string symbol)
    {
        var text = symbol.Trim();
        if (DocumentationIdPrefix().IsMatch(text))
            return ParseDocumentationId(text);

        if (!TrySplitParameterList(text, out var name, out var parameterList))
            return new SignatureQuery(symbol, null, null, null);

        int? typeParameterCount = null;
        var withoutTypeParameters = TypeArgumentLists.Strip(name);
        if (!string.Equals(withoutTypeParameters, name, StringComparison.Ordinal))
        {
            typeParameterCount = TypeArgumentLists.Count(name[withoutTypeParameters.Length..]);
            name = withoutTypeParameters;
        }

        var parameters = SplitTopLevel(parameterList).Select(RequestedParameter.Parse).ToList();
        return new SignatureQuery(name.TrimEnd(), parameters, typeParameterCount, null) { Text = text };
    }

    /// <summary>
    /// The candidates with the requested signature. When a parameter written without a modifier matches overloads that
    /// differ only in how they take it, <c>M(int)</c> against <c>M(int)</c> and <c>M(ref int)</c>, the by-value
    /// overload is the one meant; the modifier may be left out only where no by-value overload exists. Overloads that
    /// also differ in a parameter type, as a simple type name can match, are kept apart and all selected.
    /// </summary>
    /// <param name="candidates">The members or types to select from.</param>
    /// <param name="ofOneType">
    /// Whether the candidates are the members of one type, inherited ones included. Overloads are then compared whatever
    /// type declares them; otherwise only those of the same declaring type are.
    /// </param>
    /// <exception cref="McpToolException">
    /// <see cref="ToolErrorCode.AmbiguousMatch"/>: overloads that differ only in ref kinds take the unmarked parameters
    /// in different ref kinds and none takes them all by value, as <c>M(int, int)</c> against <c>M(ref int, int)</c>
    /// and <c>M(int, ref int)</c>.
    /// </exception>
    public IReadOnlyList<T> Select<T>(IEnumerable<T> candidates, bool ofOneType = false) where T : ISymbol
    {
        var matches = Select(candidates, out var ambiguity, ofOneType);
        return ambiguity == null ? matches : throw ambiguity;
    }

    /// <summary>
    /// As <see cref="Select{T}(IEnumerable{T}, bool)"/>, but overloads the request cannot choose between are all selected,
    /// for a caller that still has to choose the type or the build they come from.
    /// </summary>
    /// <param name="candidates">The members or types to select from.</param>
    /// <param name="ambiguity">The error for those overloads, null when there are none.</param>
    /// <param name="ofOneType">Whether the candidates are the members of one type, inherited ones included.</param>
    public IReadOnlyList<T> Select<T>(IEnumerable<T> candidates, out McpToolException? ambiguity, bool ofOneType = false)
        where T : ISymbol
    {
        var matches = candidates.Where(c => Matches(c)).ToList();
        ambiguity = null;
        if (_parameters == null)
            return matches;

        var selected = PreferByValue(matches, UnmarkedParameters, out var undecided, ofOneType);
        if (undecided.Count > 0)
        {
            ambiguity = new McpToolException(ToolErrorCode.AmbiguousMatch,
                $"'{Text}' matches overloads that differ only in ref kinds: {string.Join(", ", undecided)}. "
                    + "Write ref, out or in on the parameters to select one.",
                new { overloads = undecided });
        }

        return selected;
    }

    /// <summary>For each parameter, whether it is written without a ref kind. Empty without a parameter list.</summary>
    internal IReadOnlyList<bool> UnmarkedParameters => _parameters?.Select(p => p.RefKind == null).ToList() ?? [];

    /// <summary>
    /// <paramref name="matches"/>, which fit a request, without the overloads that <see cref="Select{T}(IEnumerable{T}, bool)"/>
    /// drops for one that takes the unmarked parameters by value.
    /// </summary>
    /// <param name="matches">The members or types that fit, methods with as many parameters as the request.</param>
    /// <param name="unmarked">For each parameter, whether the request leaves out its ref kind.</param>
    /// <param name="undecided">The signatures of the first overloads that differ only in ref kinds and are all kept, empty
    /// when there are none.</param>
    /// <param name="ofOneType">Whether the matches are the members of one type, inherited ones included.</param>
    internal static IReadOnlyList<T> PreferByValue<T>(
        IReadOnlyList<T> matches, IReadOnlyList<bool> unmarked, out IReadOnlyList<string> undecided, bool ofOneType = false)
        where T : ISymbol
    {
        undecided = [];
        if (matches.Count < 2)
            return matches;

        var dropped = new HashSet<IMethodSymbol>(SymbolEqualityComparer.Default);
        foreach (var overloads in matches.OfType<IMethodSymbol>().GroupBy(m => m, new OverloadComparer(unmarked, ofOneType)))
        {
            var group = overloads.ToList();
            var byValue = group.Where(m => TakesUnmarkedParametersByValue(m, unmarked)).ToList();
            if (byValue.Count > 0)
            {
                dropped.UnionWith(group.Except(byValue, SymbolEqualityComparer.Default).Cast<IMethodSymbol>());
                continue;
            }

            if (undecided.Count == 0
                && group.Select(m => UnmarkedRefKinds(m, unmarked)).Distinct(StringComparer.Ordinal).Skip(1).Any())
            {
                undecided = group.Select(m => m.ToDisplayString(SymbolDisplayFormat.CSharpShortErrorMessageFormat))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
            }
        }

        return dropped.Count == 0 ? matches : matches.Where(c => c is not IMethodSymbol m || !dropped.Contains(m)).ToList();
    }

    /// <summary>
    /// Whether two methods are one overload but for the ref kinds of the parameters written without a modifier: the same
    /// containing type unless they are members of one type, name and arity, and parameter types that are the same symbols. Symbols, not their names, so
    /// same-named types from different assemblies stay apart wherever they occur in a type. A method's own type
    /// parameters are lined up by position.
    /// </summary>
    private sealed class OverloadComparer(IReadOnlyList<bool> unmarked, bool ofOneType) : IEqualityComparer<IMethodSymbol>
    {
        public bool Equals(IMethodSymbol? x, IMethodSymbol? y)
        {
            if (ReferenceEquals(x, y))
                return true;
            if (x is null || y is null
                || !string.Equals(x.Name, y.Name, StringComparison.Ordinal)
                || x.Arity != y.Arity
                || x.Parameters.Length != y.Parameters.Length
                || (!ofOneType && !SymbolEqualityComparer.Default.Equals(x.ContainingType, y.ContainingType)))
            {
                return false;
            }

            var left = x.ConstructedFrom;
            var right = y.Arity == 0 ? y.ConstructedFrom : y.ConstructedFrom.Construct([.. left.TypeParameters]);
            for (var i = 0; i < left.Parameters.Length; i++)
            {
                var (a, b) = (left.Parameters[i], right.Parameters[i]);
                if (!unmarked[i] && a.RefKind != b.RefKind)
                    return false;
                if (!SymbolEqualityComparer.Default.Equals(a.Type, b.Type))
                    return false;
            }

            return true;
        }

        public int GetHashCode(IMethodSymbol obj) => HashCode.Combine(
            ofOneType ? 0 : SymbolEqualityComparer.Default.GetHashCode(obj.ContainingType),
            StringComparer.Ordinal.GetHashCode(obj.Name),
            obj.Arity,
            obj.Parameters.Length);
    }

    private static string UnmarkedRefKinds(IMethodSymbol method, IReadOnlyList<bool> unmarked)
        => string.Join(",", unmarked.Select((isUnmarked, i) => isUnmarked ? method.Parameters[i].RefKind.ToString() : ""));

    private static bool TakesUnmarkedParametersByValue(IMethodSymbol method, IReadOnlyList<bool> unmarked)
        => !unmarked.Where((isUnmarked, i) => isUnmarked && method.Parameters[i].RefKind != RefKind.None).Any();

    /// <summary>Whether <paramref name="symbol"/> has the requested signature; always true without one.</summary>
    public bool Matches(ISymbol symbol)
    {
        if (_documentationId != null)
            return DocumentationIdMatches(symbol) || DocumentationIdMatches(symbol.OriginalDefinition);

        if (_parameters == null)
            return true;

        if (symbol is not IMethodSymbol method
            || method.Parameters.Length != _parameters.Count
            || (_typeParameterCount is { } arity && method.TypeParameters.Length != arity))
        {
            return false;
        }

        for (var i = 0; i < _parameters.Count; i++)
        {
            if (!_parameters[i].Matches(method.Parameters[i]))
                return false;
        }

        return true;
    }

    /// <summary>
    /// Whether the declaration id of <paramref name="symbol"/> is the requested one. Roslyn may append the return type
    /// ("~System.Int32"), which only a conversion operator needs to be told apart; a request without one ignores it.
    /// The compiler's id, which XML documentation files hold and this server prints, differs for an explicit
    /// implementation of a generic interface: <c>IRepo{System#String}#Get</c> where the declaration id has
    /// <c>IRepo&lt;System#String&gt;#Get</c>.
    /// </summary>
    private bool DocumentationIdMatches(ISymbol symbol)
        => DocumentationIdMatches(DocumentationCommentId.CreateDeclarationId(symbol))
            || DocumentationIdMatches(symbol.GetDocumentationCommentId());

    private bool DocumentationIdMatches(string? id)
    {
        // A symbol without an id, such as a local, matches no requested one.
        if (string.IsNullOrEmpty(id))
            return false;

        var returnType = id.IndexOf('~', StringComparison.Ordinal);
        if (returnType >= 0 && !_documentationId!.Contains('~', StringComparison.Ordinal))
            id = id[..returnType];

        return string.Equals(id, _documentationId, StringComparison.Ordinal);
    }

    private static SignatureQuery ParseDocumentationId(string text)
    {
        var documentationId = WhitespacePattern().Replace(text, "");

        // The name ends before the parameter list, or before a conversion operator's return type: "op_Implicit~Int32".
        var name = documentationId[2..];
        var end = name.IndexOfAny(['(', '~']);
        if (end > 0)
            name = name[..end];

        name = MethodArityPattern().Replace(name, "");
        if (name.EndsWith("." + ConstructorDocumentationName, StringComparison.Ordinal))
            name = name[..^ConstructorDocumentationName.Length] + ".ctor";

        return new SignatureQuery(TypeArityPattern().Replace(name, ""), null, null, documentationId, name);
    }

    /// <summary>
    /// Splits "Type.Method(params)" into the name and the text between the parentheses. False when the request does not
    /// end in a parameter list, or the list is part of a type argument (a tuple type in <c>Box&lt;(int, int)&gt;</c>).
    /// </summary>
    internal static bool TrySplitParameterList(string text, out string name, out string parameterList)
    {
        name = text;
        parameterList = "";
        if (!text.EndsWith(')'))
            return false;

        var depth = 0;
        for (var i = text.Length - 1; i >= 0; i--)
        {
            if (text[i] == ')')
            {
                depth++;
            }
            else if (text[i] == '(' && --depth == 0)
            {
                var prefix = text[..i].TrimEnd();
                if (prefix.Length == 0 || !(char.IsLetterOrDigit(prefix[^1]) || prefix[^1] is '_' or '>'))
                    return false;

                if (prefix.Count(c => c == '<') != prefix.Count(c => c == '>'))
                    return false;

                name = prefix;
                parameterList = text[(i + 1)..^1];
                return true;
            }
        }

        return false;
    }

    /// <summary>The comma-separated items of a list; commas inside brackets or parentheses do not separate.</summary>
    private static List<string> SplitTopLevel(string list)
    {
        var items = new List<string>();
        if (string.IsNullOrWhiteSpace(list))
            return items;

        var depth = 0;
        var start = 0;
        for (var i = 0; i < list.Length; i++)
        {
            switch (list[i])
            {
                case '<' or '(' or '[' or '{':
                    depth++;
                    break;
                case '>' or ')' or ']' or '}':
                    depth--;
                    break;
                case ',' when depth == 0:
                    items.Add(list[start..i]);
                    start = i + 1;
                    break;
            }
        }

        items.Add(list[start..]);
        return items;
    }

    /// <summary>
    /// A type name split into its qualified names, each as its parts with a keyword spelled as its type
    /// (<c>int</c> is <c>System.Int32</c>), and the punctuation between them without whitespace:
    /// <c>List&lt;int&gt;</c> becomes <c>[List]</c>, <c>&lt;</c>, <c>[System, Int32]</c>, <c>&gt;</c>. A name after
    /// <c>global::</c> is marked as rooted, without that prefix.
    /// </summary>
    private static List<TypeToken> Tokenize(string type)
    {
        const string rootMark = "!";
        var text = type.Replace("global::", rootMark, StringComparison.Ordinal);
        var tokens = new List<TypeToken>();
        var position = 0;
        foreach (Match name in QualifiedNamePattern().Matches(text))
        {
            var before = text[position..name.Index].TrimEnd();
            var isRooted = before.EndsWith(rootMark, StringComparison.Ordinal);
            AddPunctuation(tokens, isRooted ? before[..^rootMark.Length] : before);
            var parts = name.Value.Split('.').Select(p => p.Trim().TrimStart('@')).ToArray();
            tokens.Add(new TypeToken(
                parts is [var keyword] && KeywordTypes.TryGetValue(keyword, out var typeName) ? ["System", typeName] : parts,
                null,
                isRooted));
            position = name.Index + name.Length;
        }

        AddPunctuation(tokens, text[position..]);
        return tokens;

        static void AddPunctuation(List<TypeToken> tokens, string text)
        {
            var punctuation = WhitespacePattern().Replace(text, "");
            if (punctuation.Length > 0)
                tokens.Add(new TypeToken(null, punctuation));
        }
    }

    /// <summary>
    /// Whether a requested type names <paramref name="actual"/>: the same shape, with each requested qualified name
    /// ending the actual one, or being all of it when it is rooted.
    /// </summary>
    private static bool TypeMatches(List<TypeToken> requested, List<TypeToken> actual)
    {
        if (requested.Count != actual.Count)
            return false;

        for (var i = 0; i < requested.Count; i++)
        {
            var (want, have) = (requested[i], actual[i]);
            if (want.Parts == null || have.Parts == null)
            {
                if (!string.Equals(want.Punctuation, have.Punctuation, StringComparison.Ordinal))
                    return false;
            }
            else if (want.Parts.Length > have.Parts.Length
                     || (want.IsRooted && want.Parts.Length != have.Parts.Length)
                     || !want.Parts.AsSpan().SequenceEqual(have.Parts.AsSpan(have.Parts.Length - want.Parts.Length)))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>A qualified name's parts, or the punctuation between names.</summary>
    private sealed record TypeToken(string[]? Parts, string? Punctuation, bool IsRooted = false);

    [GeneratedRegex(@"^[TMPFE]:", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentationIdPrefix();

    [GeneratedRegex(@"``\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex MethodArityPattern();

    [GeneratedRegex(@"`\d+", RegexOptions.CultureInvariant)]
    private static partial Regex TypeArityPattern();

    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespacePattern();

    [GeneratedRegex(@"@?[\p{L}_][\p{L}\p{N}_]*(\s*\.\s*@?[\p{L}_][\p{L}\p{N}_]*)*", RegexOptions.CultureInvariant)]
    private static partial Regex QualifiedNamePattern();

    private sealed record RequestedParameter(RefKind? RefKind, List<TypeToken> Type)
    {
        public static RequestedParameter Parse(string text)
        {
            var rest = text.Trim();
            RefKind? refKind = null;
            while (true)
            {
                if (TryStripModifier(ref rest, "ref readonly")) refKind = Microsoft.CodeAnalysis.RefKind.RefReadOnlyParameter;
                else if (TryStripModifier(ref rest, "ref")) refKind = Microsoft.CodeAnalysis.RefKind.Ref;
                else if (TryStripModifier(ref rest, "out")) refKind = Microsoft.CodeAnalysis.RefKind.Out;
                else if (TryStripModifier(ref rest, "in")) refKind = Microsoft.CodeAnalysis.RefKind.In;
                else if (!TryStripModifier(ref rest, "params") && !TryStripModifier(ref rest, "this")
                         && !TryStripModifier(ref rest, "scoped"))
                    break;
            }

            return new RequestedParameter(refKind, Tokenize(rest));
        }

        public bool Matches(IParameterSymbol parameter)
        {
            if (RefKind is { } refKind && !RefKindMatches(refKind, parameter.RefKind))
                return false;

            return TypeMatches(Type, Tokenize(parameter.Type.ToDisplayString(ParameterTypeFormat)))
                || TypeMatches(Type, Tokenize(parameter.Type.ToDisplayString(AnnotatedParameterTypeFormat)));
        }

        private static bool RefKindMatches(RefKind requested, RefKind actual) =>
            requested == actual
            || (requested == Microsoft.CodeAnalysis.RefKind.In && actual == Microsoft.CodeAnalysis.RefKind.RefReadOnlyParameter);

        private static bool TryStripModifier(ref string text, string modifier)
        {
            if (text.Length <= modifier.Length
                || !text.StartsWith(modifier, StringComparison.Ordinal)
                || !char.IsWhiteSpace(text[modifier.Length]))
            {
                return false;
            }

            text = text[modifier.Length..].TrimStart();
            return true;
        }
    }
}
