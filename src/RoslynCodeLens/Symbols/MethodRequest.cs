using Microsoft.CodeAnalysis;
using RoslynCodeLens.StackTrace;

namespace RoslynCodeLens.Symbols;

/// <summary>
/// A request for one method, read once: its name, and what it states of the method's type parameters and parameters.
/// Parameters are a C# list (<c>Pick(string)</c>), a documentation id's, or a stack frame's (<c>Pick(String value)</c>).
/// </summary>
internal sealed class MethodRequest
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
    /// The full name of <paramref name="method"/>, which peek_il reads back. An accessor keeps its runtime name,
    /// "Ns.Store.Ns.IStore.get_Count()": the displayed "Ns.Store.Ns.IStore.Count.get" could be an ordinary method's.
    /// </summary>
    public static string FullName(IMethodSymbol method)
    {
        if (method.AssociatedSymbol == null)
            return method.ToDisplayString();
        var parameters = method.Parameters.Select(p => p.ToDisplayString(SymbolDisplayFormat.CSharpErrorMessageFormat));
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
        int? arity = name.Length == written.Length ? null : TypeArgumentLists.Count(written[name.Length..]);
        // A frame writes simple type names. FrameParameters does not compare namespaces, so a list that has them is not
        // read as one: "Take(Other.Item item)" must not fit Take(Lib.Item).
        var parameters = hasParameterList && !parameterList.Contains('.', StringComparison.Ordinal)
            ? FrameParameters.Parse(parameterList)
            : null;
        return new MethodRequest(
            name, arity, signature, hasParameterList, parameters is { AreAllNamed: true } ? parameters : null);
    }

    /// <summary>A stack frame writes a method's type parameters in brackets: "Mark[T](String value)" is
    /// "Mark&lt;T&gt;(String value)".</summary>
    private static string WithAngleTypeParameters(string text)
    {
        var close = text.LastIndexOf("](", StringComparison.Ordinal);
        var open = close < 0 ? -1 : text.LastIndexOf('[', close);
        return open <= 0 ? text : $"{text[..open]}<{text[(open + 1)..close]}>{text[(close + 1)..]}";
    }

    /// <summary>
    /// The methods of <paramref name="candidates"/> with the requested signature. "Save()" also fits Save&lt;T&gt;(),
    /// but where a non-generic Save() exists it is the one written.
    /// </summary>
    public List<IMethodSymbol> Select(IEnumerable<ISymbol> candidates)
    {
        var methods = candidates.OfType<IMethodSymbol>().Where(m => Arity == null || m.Arity == Arity).ToList();
        var selected = _signature.Select(methods).ToList();
        if (selected.Count == 0 && _frameParameters != null)
            selected = methods.Where(_frameParameters.Matches).ToList();
        if (Arity != null || !_hasParameterList)
            return selected;

        var nonGeneric = selected.Where(m => m.Arity == 0).ToList();
        return nonGeneric.Count > 0 ? nonGeneric : selected;
    }
}
