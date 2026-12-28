using System.Globalization;
using System.Text;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.StackTrace;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// Finds explicit interface implementations by the name the runtime gives them, which continues the containing type's
/// name with the interface's: <c>System.Collections.Generic.List`1.System.Collections.IList.Add</c>. Used by
/// resolve_stack_trace and peek_il, so a frame the first resolves is one the second can read.
/// </summary>
internal static class ExplicitImplementationLookup
{
    private const int MaxNameSegments = 64;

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
    /// <para>
    /// A name someone asks for (<paramref name="isRequest"/>) can be answered with the choices, so there every member it
    /// fits is returned: an interface written without type arguments fits any, and a type argument written with a
    /// namespace fits only the type of that full name.
    /// </para>
    /// </summary>
    /// <param name="resolver">The resolver whose types are searched.</param>
    /// <param name="name">The type, interface and member without backtick arities, with '.' between nested types.</param>
    /// <param name="arityTypeName">A name that starts with the containing type's and states arities with backticks.</param>
    /// <param name="implementing">The members that explicitly implement an interface member, by type name and stated
    /// arities; filled here, and shared between lookups.</param>
    /// <param name="isRequest">Whether the name is a request rather than a stack frame's.</param>
    /// <param name="membersOf">The members of a type to consider. Defaults to those of all its instances, merged.</param>
    public static IReadOnlyList<ISymbol> Find(
        SymbolResolver resolver, string name, string? arityTypeName,
        Dictionary<(string TypeName, string? ArityTypeName), List<IMethodSymbol>> implementing, bool isRequest = false,
        Func<INamedTypeSymbol, IEnumerable<ISymbol>>? membersOf = null)
    {
        membersOf ??= type => resolver.GetMembersOfAllInstances(type);
        var frameName = RemoveWhitespace(name);
        var segments = TypeNameNormalizer.StripAngleGenerics(frameName).Split('.');
        // Each split point looks the type up and reads its members; a frame name longer than any real one is not tried.
        if (segments.Length > MaxNameSegments)
            return [];

        // The containing type needs at least one segment, the interface member at least two.
        for (var split = segments.Length - 2; split >= 1; split--)
        {
            var matches = MatchMembers(
                resolver, string.Join('.', segments[..split]), string.Join('.', segments[split..]), frameName,
                arityTypeName, implementing, isRequest, membersOf);
            if (matches != null)
                return matches;
        }

        return [];
    }

    /// <summary>The members of <paramref name="typeName"/> that explicitly implement
    /// <paramref name="interfaceMember"/> (interface type arguments stripped), narrowed by
    /// <paramref name="frameName"/>; null when no member has that name, empty when
    /// none fits or, for a frame, when several interfaces do.</summary>
    private static IReadOnlyList<ISymbol>? MatchMembers(
        SymbolResolver resolver, string typeName, string interfaceMember, string frameName, string? arityTypeName,
        Dictionary<(string TypeName, string? ArityTypeName), List<IMethodSymbol>> implementing, bool isRequest,
        Func<INamedTypeSymbol, IEnumerable<ISymbol>> membersOf)
    {
        if (!implementing.TryGetValue((typeName, arityTypeName), out var members))
        {
            members = FindTypes(resolver, typeName, arityTypeName).Types
                .SelectMany(membersOf)
                .OfType<IMethodSymbol>()
                .Where(method => method.ExplicitInterfaceImplementations.Length > 0)
                .ToList();
            implementing[(typeName, arityTypeName)] = members;
        }
        var matches = members
            .Select(method => (Method: method, Implemented: method.ExplicitInterfaceImplementations
                .FirstOrDefault(implemented => string.Equals(
                    $"{implemented.ContainingType.ToDisplayString(InterfaceNameFormat)}.{implemented.Name}",
                    interfaceMember, StringComparison.Ordinal))))
            .Where(m => m.Implemented != null)
            .ToList();
        if (matches.Count == 0)
            return null;
        // Before the spelling is compared: "IKeyed`1" is not IKeyed, whose name the request's equals without arities.
        if (isRequest)
            matches.RemoveAll(m => StatesOtherArities(arityTypeName, m.Implemented!));

        var exact = matches
            .Where(m => SpellsInterfaceMember(frameName, m.Implemented!, ConstructedInterfaceFormat)
                || SpellsInterfaceMember(frameName, m.Implemented!, ConstructedInterfaceKeywordFormat))
            .Select(m => (ISymbol)m.Method)
            .ToList();
        if (exact.Count > 0)
            return exact;

        // The frame's spelling matched none exactly, e.g. "IRepo<int>" for IRepo<Int32>: a construction whose type
        // arguments the frame readably contradicts is ruled out, and of the rest only one interface may remain.
        // A request gets all that remain, to choose from.
        var compatible = matches
            .Where(m => !ContradictsInterface(frameName, m.Implemented!, isRequest))
            .ToList();
        if (isRequest)
            return compatible.Select(m => (ISymbol)m.Method).ToList();

        var interfaces = compatible
            .Select(m => m.Implemented!.ContainingType)
            .Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default)
            .Count();
        return interfaces == 1 ? compatible.Select(m => (ISymbol)m.Method).ToList() : [];
    }

    /// <summary>
    /// The types <paramref name="typeName"/> names, held to the arities the runtime name states.
    /// The lookup name drops backtick arity, so "Box`1" also finds a non-generic Box, and
    /// "Outer`2.Inner" finds the Inner of every Outer. When <paramref name="arityTypeName"/>
    /// states arities the found types lack, the types that have them are returned instead and
    /// Corrected is true; that list is empty when no type has them, and when a stated arity is
    /// not a number an int holds. Demystified frames pass null: they state no backtick arity.
    /// </summary>
    public static (IReadOnlyList<INamedTypeSymbol> Types, bool Corrected) FindTypes(
        SymbolResolver resolver, string typeName, string? arityTypeName)
    {
        // The frame names its type in full, so a global "Store" is not "Ns.Store".
        var types = resolver.FindNamedTypes(typeName).Where(type => IsNamed(type, typeName)).ToList();
        if (arityTypeName == null || types.Count == 0 || StatedArities(arityTypeName, typeName) is not { } stated
            || types.All(type => HasArities(type, stated)))
            return (types, false);

        var fitting = resolver.TypesBySimpleName.TryGetValue(stated[^1].Name, out var sameName)
            ? sameName
                .Where(type => HasArities(type, stated) && IsNamed(type, typeName))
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
    public static List<(string Name, int? Arity)>? StatedArities(string runtimeTypeName, string typeName)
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
    public static bool HasArities(INamedTypeSymbol type, List<(string Name, int? Arity)> stated)
    {
        var current = type;
        for (var i = stated.Count - 1; i >= 0 && current != null; i--, current = current.ContainingType)
        {
            if (stated[i].Arity != current.Arity)
                return false;
        }
        return true;
    }

    /// <summary>Whether <paramref name="type"/>'s full name, without type parameters, is <paramref name="typeName"/>.</summary>
    public static bool IsNamed(INamedTypeSymbol type, string typeName)
        => string.Equals(type.ToDisplayString(InterfaceNameFormat), typeName, StringComparison.Ordinal);

    /// <summary>
    /// "Ns.Box&lt;T&gt;.Inner" as "Ns.Box`1.Inner": a demystified frame states a generic type's arity through its type
    /// parameters, the runtime through a backtick. Commas inside a type argument's own brackets do not count.
    /// </summary>
    public static string BacktickArities(string typeName)
    {
        var sb = new StringBuilder(typeName.Length);
        var depth = 0;
        var entries = 0;
        foreach (var c in typeName)
        {
            if (depth == 0 && c != '<')
            {
                sb.Append(c);
                continue;
            }
            switch (c)
            {
                case '<' or '(' or '[':
                    if (depth++ == 0)
                        entries = 1;
                    break;
                case '>' or ')' or ']':
                    if (--depth == 0)
                        sb.Append('`').Append(entries);
                    break;
                case ',' when depth == 1:
                    entries++;
                    break;
            }
        }
        return sb.ToString();
    }

    /// <summary>
    /// Whether the interface <paramref name="frameName"/> spells before the member's name has type arguments other than
    /// <paramref name="implemented"/>'s: "Ns.IRepo&lt;System.Int32&gt;.Get" against IRepo&lt;string&gt;. An interface nested in
    /// a generic type is compared level by level, so "Ns.Outer&lt;int&gt;.IInner" is not Outer&lt;string&gt;.IInner. Type
    /// arguments it writes unreadably contradict nothing, nor do those a request leaves out.
    /// </summary>
    private static bool ContradictsInterface(string frameName, IMethodSymbol implemented, bool isRequest)
    {
        var end = frameName.Length - implemented.Name.Length - 1;
        for (var level = implemented.ContainingType; level != null && end > 0; level = level.ContainingType)
        {
            var start = SegmentStart(frameName, end);
            var segment = frameName[start..end];
            var open = segment.IndexOf('<', StringComparison.Ordinal);
            var arguments = open > 0 && segment.EndsWith('>') ? segment[(open + 1)..^1] : null;
            var contradicts = arguments == null
                ? level.TypeArguments.Length > 0 && !isRequest
                : !FrameParameters.Parse(arguments).MatchesTypes(level.TypeArguments, compareNamespaces: isRequest);
            if (contradicts)
                return true;
            end = start - 1;
        }
        return false;
    }

    /// <summary>Whether <paramref name="arityTypeName"/>, which ends in the member's name, states arities on the interface
    /// that are not <paramref name="implemented"/>'s: "Ns.Box.Ns.IRepo`2.Get" against IRepo&lt;T&gt;.</summary>
    private static bool StatesOtherArities(string? arityTypeName, IMethodSymbol implemented)
    {
        if (arityTypeName == null)
            return false;
        var levels = 0;
        for (var type = implemented.ContainingType; type != null; type = type.ContainingType)
            levels++;
        var stated = RuntimeSegments(arityTypeName).SkipLast(1).TakeLast(levels).ToList();
        return stated.Any(segment => segment.Arity != 0) && !HasArities(implemented.ContainingType, stated);
    }

    /// <summary>Where the '.' separated segment of <paramref name="name"/> that ends at <paramref name="end"/> starts,
    /// outside angle brackets.</summary>
    private static int SegmentStart(string name, int end)
    {
        var depth = 0;
        for (var i = end - 1; i >= 0; i--)
        {
            var c = name[i];
            if (c == '>')
                depth++;
            else if (c == '<')
                depth--;
            else if (c == '.' && depth == 0)
                return i + 1;
        }
        return 0;
    }

    private static bool SpellsInterfaceMember(string frameName, IMethodSymbol implemented, SymbolDisplayFormat format)
        => frameName.EndsWith(
            $".{RemoveWhitespace(implemented.ContainingType.ToDisplayString(format))}.{implemented.Name}",
            StringComparison.Ordinal);

    private static string RemoveWhitespace(string text)
        => string.Concat(text.Where(c => !char.IsWhiteSpace(c)));
}
