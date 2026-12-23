using Microsoft.CodeAnalysis;
using RoslynCodeLens.Metadata;
using RoslynCodeLens.Models;
using RoslynCodeLens.StackTrace;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class PeekIlLogic
{
    public static IlPeekResult Execute(
        LoadedSolution loaded,
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        IlDisassemblerAdapter disassembler,
        string methodSymbol)
    {
        var method = ResolveMethod(resolver, metadata, methodSymbol);

        var assembly = method.ContainingAssembly
            ?? throw new ArgumentException($"Could not determine containing assembly for '{methodSymbol}'.", nameof(methodSymbol));

        var assemblyPath = FindAssemblyPath(loaded, assembly)
            ?? throw new ArgumentException(
                $"Could not locate on-disk path for assembly '{assembly.Identity.Name}'.", nameof(methodSymbol));

        var ilText = disassembler.DisassembleMethod(assemblyPath, method.OriginalDefinition.MetadataToken);

        return new IlPeekResult(
            method.ToDisplayString(),
            assembly.Identity.Name,
            assembly.Identity.Version.ToString(),
            ilText);
    }

    private static IMethodSymbol ResolveMethod(
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        string methodSymbol)
    {
        var resolved = metadata.Resolve(methodSymbol);
        if (resolved != null)
        {
            ValidateResolved(resolved, methodSymbol);
            return (IMethodSymbol)resolved.Symbol;
        }

        var method = ResolveFrameForm(resolver, metadata, methodSymbol)
            ?? ResolveExplicitImplementation(resolver, methodSymbol)
            ?? throw new ArgumentException(
                $"Symbol '{methodSymbol}' not found. Pass a fully-qualified method name with parameter types.", nameof(methodSymbol));

        return method;
    }

    private static void ValidateResolved(ResolvedSymbol resolved, string methodSymbol)
    {
        if (!string.Equals(resolved.Origin.Kind, "metadata", StringComparison.Ordinal))
            throw new ArgumentException(
                $"'{methodSymbol}' is a source symbol. Use go_to_definition to navigate to source.", nameof(methodSymbol));

        if (resolved.Symbol is not IMethodSymbol method)
            throw new ArgumentException(
                $"'{methodSymbol}' is not a method. peek_il only works on methods.", nameof(methodSymbol));

        ValidateMethodBody(method, methodSymbol);
    }

    /// <summary>
    /// The parameters of a request that writes them as a stack frame does, each with its name:
    /// <c>Pick(String value)</c>. Null for any other request, whose types <see cref="SignatureQuery"/> reads.
    /// </summary>
    private static (string Name, FrameParameters Parameters)? FrameForm(string methodSymbol)
    {
        if (!SignatureQuery.TrySplitParameterList(methodSymbol.Trim(), out var name, out var parameterList))
            return null;
        var parameters = FrameParameters.Parse(parameterList);
        return parameters.AreAllNamed ? (name, parameters) : null;
    }

    private static IMethodSymbol? ResolveFrameForm(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string methodSymbol)
    {
        if (FrameForm(methodSymbol) is not { } frame)
            return null;

        bool Fits(ISymbol symbol) => symbol is IMethodSymbol m && frame.Parameters.Matches(m);
        if (metadata.Resolve(frame.Name, Fits) is not { } resolved)
            return null;

        ValidateResolved(resolved, methodSymbol);
        // A frame leaves out namespaces and type arguments, so its types can fit more than one overload.
        var fitting = resolved.Symbol.ContainingType.GetMembers(resolved.Symbol.Name).Where(Fits).ToList();
        return SingleOverload(fitting, resolver, methodSymbol);
    }

    /// <summary>
    /// The explicit interface implementation <paramref name="methodSymbol"/> names, whose member name is itself
    /// qualified: <c>System.Collections.Generic.List`1.System.Collections.IList.Add(System.Object)</c>. A name that is
    /// no full name is then tried as a partial one, since resolve_stack_trace prints <c>List&lt;T&gt;.IList.Add(object)</c>.
    /// </summary>
    private static IMethodSymbol? ResolveExplicitImplementation(SymbolResolver resolver, string methodSymbol)
    {
        var query = SignatureQuery.Parse(methodSymbol);
        IReadOnlyList<ISymbol> candidates;
        if (query.IsDocumentationId)
        {
            candidates = MembersOfDocumentationIdType(resolver, query);
        }
        else
        {
            var frame = FrameForm(methodSymbol)?.Parameters;
            var written = query.Name.Trim();
            var name = TypeArgumentLists.Strip(written);
            int? arity = name.Length == written.Length ? null : TypeArgumentLists.Count(written[name.Length..]);
            candidates = SelectExplicitImplementations(resolver, query, frame, name, arity, NameMatch.Full);
            if (candidates.Count == 0)
                candidates = SelectExplicitImplementations(resolver, query, frame, name, arity, NameMatch.Partial);
        }

        if (candidates.Count == 0)
            return null;

        var method = SingleOverload(candidates, resolver, methodSymbol);
        ValidateMethodBody(method, methodSymbol);
        return method;
    }

    private static IMethodSymbol SingleOverload(
        IReadOnlyList<ISymbol> candidates, SymbolResolver resolver, string methodSymbol)
    {
        var overloads = LogicalMemberGroups.DistinctOverloads(candidates, resolver);
        if (overloads.Count > 1)
        {
            var described = LogicalMemberGroups.DescribeDeclarations(overloads, resolver);
            throw new McpToolException(ToolErrorCode.AmbiguousMatch,
                $"'{methodSymbol}' matches several methods: {string.Join(", ", described)}. "
                    + "Pass the full name of one of them, with its parameter types.",
                new { candidates = described });
        }

        return (IMethodSymbol)overloads[0];
    }

    private static List<ISymbol> SelectExplicitImplementations(
        SymbolResolver resolver, SignatureQuery query, FrameParameters? frame, string name, int? arity, NameMatch match)
    {
        var found = ExplicitImplementationLookup.Find(
            resolver, TypeNameNormalizer.Normalize(name),
            ExplicitImplementationLookup.BacktickArities(TypeNameNormalizer.StripInstantiations(name)), match, []);
        var selected = query.Select(found);
        if (selected.Count == 0 && frame != null)
            selected = found.Where(s => s is IMethodSymbol m && frame.Matches(m)).ToList();
        var methods = selected.OfType<IMethodSymbol>()
            .Where(m => arity == null || m.Arity == arity)
            .ToList<ISymbol>();
        // "Save()" also fits Save<T>(), but where a non-generic Save() exists it is the one written.
        var nonGeneric = query.HasSignature ? methods.Where(m => m is IMethodSymbol { Arity: 0 }).ToList() : [];
        return nonGeneric.Count > 0 ? nonGeneric : methods;
    }

    // A documentation id writes the dots of an explicit implementation's member name as '#', so its last dot does end
    // the containing type.
    private static IReadOnlyList<ISymbol> MembersOfDocumentationIdType(SymbolResolver resolver, SignatureQuery query)
    {
        var lastDot = query.MetadataName.LastIndexOf('.');
        if (lastDot <= 0)
            return [];

        var typeName = query.MetadataName[..lastDot];
        var types = ExplicitImplementationLookup
            .FindTypes(resolver, TypeNameNormalizer.Normalize(typeName), typeName).Types;
        return query.Select(types.SelectMany(type => resolver.GetMembersOfAllInstances(type)).OfType<IMethodSymbol>());
    }

    private static void ValidateMethodBody(IMethodSymbol method, string methodSymbol)
    {
        if (method.Locations.Any(l => l.IsInSource))
            throw new ArgumentException(
                $"'{methodSymbol}' is a source symbol. Use go_to_definition to navigate to source.", nameof(methodSymbol));

        // A default interface method is an interface member with a body, so only abstract members have none.
        if (method.IsAbstract)
            throw new ArgumentException(
                $"'{methodSymbol}' has no body (abstract member).", nameof(methodSymbol));
    }

    // The file of the very assembly symbol the method came from: a metadata token holds only within its own file, and
    // another target framework's copy of the assembly is another symbol.
    private static string? FindAssemblyPath(LoadedSolution loaded, IAssemblySymbol assembly)
    {
        foreach (var compilation in loaded.Compilations.Values)
        {
            foreach (var reference in compilation.References)
            {
                if (reference is not PortableExecutableReference pe)
                    continue;
                var refAsm = compilation.GetAssemblyOrModuleSymbol(reference) as IAssemblySymbol;
                if (refAsm != null && SymbolEqualityComparer.Default.Equals(refAsm, assembly))
                    return pe.FilePath;
            }
        }
        return null;
    }
}
