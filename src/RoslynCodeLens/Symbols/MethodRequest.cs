using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.StackTrace;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// A request for one method, read once: its name, and what it states of the method's type parameters and parameters.
/// Parameters are a C# list (<c>Pick(string)</c>), a documentation id's, or a stack frame's (<c>Pick(String value)</c>).
/// </summary>
internal sealed partial class MethodRequest
{
    private readonly SignatureQuery _signature;
    private readonly FrameParameters? _frameParameters;
    private readonly bool _hasParameterList;

    private MethodRequest(
        string name, int? arity, SignatureQuery signature, bool hasParameterList, FrameParameters? frameParameters)
    {
        Name = name;
        Arity = arity;
        _signature = signature;
        _hasParameterList = hasParameterList;
        _frameParameters = frameParameters;
    }

    /// <summary>The method's name with its containing type, without its own type parameters and parameter list. A
    /// documentation id's keeps the arities of types.</summary>
    public string Name { get; }

    /// <summary>The number of type parameters written on the method, null when none are.</summary>
    public int? Arity { get; }

    public bool IsDocumentationId => _signature.IsDocumentationId;

    /// <summary>Whether the request states which overload it means.</summary>
    public bool HasSignature => _signature.HasSignature || Arity != null;

    /// <summary>
    /// The full name of <paramref name="method"/>, which peek_il reads back. Methods that C# displays under another name
    /// than the runtime's, accessors, constructors and operators, keep the runtime name: "Ns.Store.get_Count()",
    /// "Ns.Store..ctor(int)". The displayed "Ns.Store.Count.get" could be an ordinary method's. Conversion operators
    /// can differ in their return type alone, which only a documentation id states.
    /// </summary>
    public static string FullName(IMethodSymbol method)
    {
        // An explicit implementation's name starts with the interface's: "Ns.ICast<Ns.Cast>.op_Explicit".
        if (method.Name[(method.Name.LastIndexOf('.') + 1)..] is WellKnownMemberNames.ImplicitConversionName
                or WellKnownMemberNames.ExplicitConversionName or WellKnownMemberNames.CheckedExplicitConversionName)
            return DocumentationCommentId.CreateDeclarationId(method.OriginalDefinition);

        var hasRuntimeName = method.AssociatedSymbol != null || method.MethodKind is MethodKind.Constructor
            or MethodKind.UserDefinedOperator;
        if (!hasRuntimeName)
            return method.ToDisplayString();
        // Without parameter names, as a method's own display string has them; a parameter's always has the name.
        var parameters = method.Parameters.Select(p => p.RefKind switch
        {
            RefKind.Ref => "ref ",
            RefKind.Out => "out ",
            RefKind.In => "in ",
            RefKind.RefReadOnlyParameter => "ref readonly ",
            _ => "",
        } + p.Type.ToDisplayString());
        return $"{method.ContainingType.ToDisplayString()}.{method.Name}({string.Join(", ", parameters)})";
    }

    public static MethodRequest Parse(string text)
    {
        text = WithAngleTypeParameters(text.Trim());
        var signature = SignatureQuery.Parse(text);
        if (signature.IsDocumentationId)
            return new MethodRequest(signature.MetadataName, null, signature, false, null);

        var hasParameterList = SignatureQuery.TrySplitParameterList(text, out var written, out var parameterList);
        var name = TypeArgumentLists.Strip(written);
        var typeArguments = name.Length == written.Length ? null : written[name.Length..];
        int? arity = typeArguments == null ? null : TypeArgumentLists.Count(typeArguments);
        var parameters = hasParameterList ? FrameParameters.Parse(parameterList, typeArguments?[1..^1]) : null;
        return new MethodRequest(
            name, arity, signature, hasParameterList, parameters is { AreAllNamed: true } ? parameters : null);
    }

    /// <summary>A stack frame writes a method's type parameters in brackets: "Mark[T](String value)" is
    /// "Mark&lt;T&gt;(String value)".</summary>
    private static string WithAngleTypeParameters(string text)
    {
        var close = BracketBeforeParameterList().Matches(text).LastOrDefault()?.Index ?? -1;
        // The bracket that opens the list, not one of a type argument: "Echo[Int32[]](Int32[] value)".
        var depth = 0;
        for (var i = close; i > 0; i--)
        {
            if (text[i] == ']')
                depth++;
            else if (text[i] == '[' && --depth == 0)
                return $"{text[..i]}<{text[(i + 1)..close]}>{text[(close + 1)..]}";
        }
        return text;
    }

    [GeneratedRegex(@"\]\s*\(", RegexOptions.CultureInvariant)]
    private static partial Regex BracketBeforeParameterList();

    /// <summary>
    /// The methods of <paramref name="candidates"/> with the requested signature, in either way to write it. A request can
    /// leave out type parameters and ref kinds: "Save()" also fits Save&lt;T&gt;(), and "Run(int)" fits Run(ref int). An
    /// overload is not selected when another one fits with less left out, so "Save()" means the non-generic one where that
    /// exists. For Run&lt;T&gt;(int) and Run(ref int) the request leaves out something else each time, and both are selected.
    /// </summary>
    public List<IMethodSymbol> Select(IEnumerable<ISymbol> candidates)
    {
        var methods = candidates.OfType<IMethodSymbol>().Where(m => Arity == null || m.Arity == Arity).ToList();
        var unmarked = _signature.UnmarkedParameters;
        var fitting = methods.Where(m => _signature.Matches(m)).ToList();
        if (fitting.Count == 0 && _frameParameters != null)
        {
            unmarked = _frameParameters.UnmarkedParameters;
            fitting = methods
                .Where(m => _frameParameters.Matches(m, compareNamespaces: true, unmarkedFitsAnyRefKind: true)).ToList();
        }

        if (!_hasParameterList)
            return fitting;

        var selected = SignatureQuery.PreferByValue(fitting, unmarked, out _);
        var nonGeneric = selected.Where(m => m.Arity == 0).ToList();
        if (Arity != null || nonGeneric.Count == 0)
            return [.. selected];

        return [.. nonGeneric, .. selected.Where(
            m => m.Arity > 0 && !nonGeneric.Exists(other => LeavesOutNoOtherRefKind(other, m, unmarked)))];
    }

    /// <summary>Whether <paramref name="method"/> takes by value each unmarked parameter that <paramref name="other"/> does.</summary>
    private static bool LeavesOutNoOtherRefKind(IMethodSymbol method, IMethodSymbol other, IReadOnlyList<bool> unmarked)
        => !unmarked.Where((isUnmarked, i) => isUnmarked
            && method.Parameters[i].RefKind != RefKind.None && other.Parameters[i].RefKind == RefKind.None).Any();
}
