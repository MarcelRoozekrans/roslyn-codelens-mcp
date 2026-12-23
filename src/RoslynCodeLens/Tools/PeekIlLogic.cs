using System.Reflection.Metadata;
using ICSharpCode.Decompiler.Metadata;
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

        var file = OpenLoadedBuild(method, disassembler.Cache, assemblyPath);
        var ilText = IlDisassemblerAdapter.DisassembleMethod(file, method.OriginalDefinition.MetadataToken);

        return new IlPeekResult(
            MethodRequest.FullName(method),
            assembly.Identity.Name,
            assembly.Identity.Version.ToString(),
            ilText);
    }

    private static IMethodSymbol ResolveMethod(
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        string methodSymbol)
    {
        var request = MethodRequest.Parse(methodSymbol);
        var resolved = metadata.Resolve(methodSymbol);
        // The metadata resolver does not read a stack frame's parameters, nor type parameters without a parameter list.
        if (resolved == null && request.HasSignature && !request.IsDocumentationId)
            resolved = metadata.Resolve(request.Name, symbol => request.Select([symbol]).Count > 0);

        IMethodSymbol method;
        if (resolved != null)
        {
            method = MethodOf(resolved, methodSymbol);
            // The resolver returns the first overload that fits; a request that states a signature means one of them.
            if (request.HasSignature)
                method = SingleOverload(request.Select(method.ContainingType.GetMembers(method.Name)), resolver, methodSymbol);
        }
        else
        {
            var found = request.Select(FindExplicitImplementations(resolver, request));
            if (found.Count == 0)
                throw new ArgumentException(
                    $"Symbol '{methodSymbol}' not found. Pass a fully-qualified method name with parameter types.", nameof(methodSymbol));
            method = SingleOverload(found, resolver, methodSymbol);
        }

        ValidateMethodBody(method, methodSymbol);
        return method;
    }

    private static IMethodSymbol MethodOf(ResolvedSymbol resolved, string methodSymbol)
    {
        if (!string.Equals(resolved.Origin.Kind, "metadata", StringComparison.Ordinal))
            throw new ArgumentException(
                $"'{methodSymbol}' is a source symbol. Use go_to_definition to navigate to source.", nameof(methodSymbol));

        return resolved.Symbol as IMethodSymbol
            ?? throw new ArgumentException(
                $"'{methodSymbol}' is not a method. peek_il only works on methods.", nameof(methodSymbol));
    }

    /// <summary>
    /// The explicit interface implementations of the requested name, whose member name is itself qualified:
    /// <c>System.Collections.Generic.List`1.System.Collections.IList.Add</c>. For a documentation id, which writes that
    /// name's dots as '#' so that its last dot does end the containing type, all members of the type.
    /// </summary>
    private static IEnumerable<ISymbol> FindExplicitImplementations(SymbolResolver resolver, MethodRequest request)
    {
        if (!request.IsDocumentationId)
        {
            // Without any arity in it, the name states none: "Ns.List.Ns.IList.Add" reaches List<T>, as "Ns.List.Add" does.
            var arities = request.Name.AsSpan().IndexOfAny('`', '<') < 0
                ? null
                : ExplicitImplementationLookup.BacktickArities(TypeNameNormalizer.StripInstantiations(request.Name));
            return ExplicitImplementationLookup.Find(resolver, TypeNameNormalizer.Normalize(request.Name), arities, [], isRequest: true);
        }

        var lastDot = request.Name.LastIndexOf('.');
        if (lastDot <= 0)
            return [];
        var typeName = request.Name[..lastDot];
        return ExplicitImplementationLookup.FindTypes(resolver, TypeNameNormalizer.Normalize(typeName), typeName).Types
            .SelectMany(type => resolver.GetMembersOfAllInstances(type));
    }

    private static IMethodSymbol SingleOverload(
        IReadOnlyList<ISymbol> candidates, SymbolResolver resolver, string methodSymbol)
    {
        var overloads = LogicalMemberGroups.DistinctOverloads(candidates, resolver);
        if (overloads.Count > 1)
        {
            var described = LogicalMemberGroups.DescribeDeclarations(
                overloads, resolver, symbol => MethodRequest.FullName((IMethodSymbol)symbol));
            throw new McpToolException(ToolErrorCode.AmbiguousMatch,
                $"'{methodSymbol}' matches several methods: {string.Join(", ", described)}. "
                    + "Pass the full name of one of them, with its parameter types.",
                new { candidates = described });
        }

        return (IMethodSymbol)overloads[0];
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

    /// <summary>
    /// The assembly's file, in the build <paramref name="method"/> was loaded from. A metadata token names a method only
    /// in its own build, and the file can have been replaced since. The cache tells builds apart by timestamp, which a
    /// replaced file can share, so a cached build that does not match is read again.
    /// </summary>
    private static PEFile OpenLoadedBuild(IMethodSymbol method, PEFileCache cache, string assemblyPath)
    {
        var loaded = method.ContainingModule.GetMetadata()?.GetModuleVersionId();
        if (TryOpen() is { } cached)
            return cached;

        cache.Invalidate(assemblyPath);
        if (TryOpen() is { } reread)
            return reread;

        throw new McpToolException(ToolErrorCode.InvalidArgument,
            $"Assembly '{method.ContainingAssembly.Identity.Name}' on disk is not the build the solution was loaded with. "
                + "Run rebuild_solution and try again.",
            new { assemblyPath });

        // Null for another build, and for a file that is gone or cut short, as a build in progress leaves it.
        PEFile? TryOpen()
        {
            try
            {
                var file = cache.Get(assemblyPath);
                return file.Metadata.GetGuid(file.Metadata.GetModuleDefinition().Mvid) == loaded ? file : null;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException
                or MetadataFileNotSupportedException)
            {
                return null;
            }
        }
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
