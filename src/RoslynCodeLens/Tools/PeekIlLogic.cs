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
        string methodSymbol,
        string? assembly = null)
    {
        var assemblyRequest = assembly == null ? null : AssemblyRequest.Parse(assembly, nameof(assembly));
        var method = ResolveMethod(resolver, metadata, methodSymbol, assemblyRequest);

        var declaring = method.ContainingAssembly
            ?? throw new ArgumentException($"Could not determine containing assembly for '{methodSymbol}'.", nameof(methodSymbol));

        var assemblyPath = FindAssemblyPath(loaded, declaring)
            ?? throw new ArgumentException(
                $"Could not locate on-disk path for assembly '{declaring.Identity.Name}'.", nameof(methodSymbol));

        using var lease = OpenLoadedBuild(method, disassembler.Cache, assemblyPath);
        var ilText = IlDisassemblerAdapter.DisassembleMethod(lease.File, method.OriginalDefinition.MetadataToken);

        return new IlPeekResult(
            MethodRequest.FullName(method),
            declaring.Identity.Name,
            declaring.Identity.Version.ToString(),
            ilText);
    }

    private static IMethodSymbol ResolveMethod(
        SymbolResolver resolver,
        MetadataSymbolResolver metadata,
        string methodSymbol,
        AssemblyRequest? assembly)
    {
        var request = MethodRequest.Parse(methodSymbol);
        var named = FindNamed(resolver, metadata, methodSymbol, request, assembly);

        IMethodSymbol method;
        if (named.Count > 0)
        {
            method = MethodOf(named[0], methodSymbol);
            // Without a signature, the first overload is the one meant. A signature means one of them.
            if (request.HasSignature)
                method = SingleOverload(
                    OneBuildPerType(
                        SelectPerType(named, request, out _), resolver),
                    request, resolver, methodSymbol);
        }
        else
        {
            var found = OneBuildPerType(
                SelectPerType(
                    FindExplicitImplementations(
                        resolver, metadata, request, assembly == null ? null : type => assembly.Matches(type.ContainingAssembly)),
                    request, out _),
                resolver);
            if (found.Count == 0)
                throw NotFound(resolver, metadata, methodSymbol, request, assembly);
            method = SingleOverload(found, request, resolver, methodSymbol);
        }

        ValidateMethodBody(method, methodSymbol);
        return method;
    }

    /// <summary>
    /// The overloads the request fits in each assembly that declares its type, which only a source declaration precedes. One
    /// build stands for an assembly, the first that has one. With <paramref name="assembly"/>, those of the first type that
    /// has any in this assembly: a type can inherit them from another assembly than its own. These are the only candidates,
    /// so whatever is left out here is not chosen later.
    /// </summary>
    private static List<ISymbol> FindNamed(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string methodSymbol, MethodRequest request, AssemblyRequest? assembly)
    {
        return WithEitherReading(methodSymbol, request, Find);

        List<ISymbol> Find(string name, Func<ISymbol, bool> accept)
        {
            if (assembly != null)
            {
                // The assembly's own types first; only without one that has the member, the types that inherit from it.
                var own = InScope(name, accept, type => assembly.Matches(type.ContainingAssembly));
                return own.Count > 0 ? own : InScope(name, accept, type => InheritsFrom(type, assembly));
            }

            var resolved = metadata.Resolve(name, accept, firstOfAmbiguous: true)?.Symbol;
            if (resolved != null && resolved.Locations.Any(l => l.IsInSource))
                return [resolved];

            var inEach = metadata.ResolveInEachAssembly(name, accept, IsCompiled);
            var first = inEach.FirstOrDefault(m => resolved == null || m.Members.Contains(resolved, SymbolEqualityComparer.Default));
            if (first.Members == null)
                return resolved == null ? [] : [resolved];

            // A simple name also fits types of other namespaces, which are not the type that was found.
            var typeName = SymbolResolver.FullMetadataName(first.Type);
            return inEach
                .Where(m => string.Equals(SymbolResolver.FullMetadataName(m.Type), typeName, StringComparison.Ordinal))
                .Prepend(first)
                .DistinctBy(m => m.Type, resolver.TypeComparer)
                .SelectMany(m => m.Members)
                .ToList();
        }

        List<ISymbol> InScope(string name, Func<ISymbol, bool> accept, Func<INamedTypeSymbol, bool> inScope)
            => metadata.ResolveInEachAssembly(name, accept, inScope, assembly!.Matches).Take(1).SelectMany(m => m.Members).ToList();
    }

    private static bool IsCompiled(INamedTypeSymbol type) => type.ContainingAssembly?.GetMetadata() != null;

    private static bool InheritsFrom(INamedTypeSymbol type, AssemblyRequest assembly)
    {
        if (type.TypeKind == TypeKind.Interface)
            return type.AllInterfaces.Any(i => assembly.Matches(i.ContainingAssembly));

        for (var current = type.BaseType; current != null; current = current.BaseType)
        {
            if (assembly.Matches(current.ContainingAssembly))
                return true;
        }
        return false;
    }

    // The metadata resolver does not read a stack frame's parameters, nor type parameters without a parameter list.
    private static List<ISymbol> WithEitherReading(
        string methodSymbol, MethodRequest request, Func<string, Func<ISymbol, bool>, List<ISymbol>> find)
    {
        var named = find(methodSymbol, static _ => true);
        return named.Count == 0 && request.HasSignature && !request.IsDocumentationId
            ? find(request.Name, symbol => request.Select([symbol], out _).Count > 0)
            : named;
    }

    // The builds of an assembly can declare different overloads. Those of one build are the choices.
    private static List<IMethodSymbol> OneBuildPerType(List<IMethodSymbol> methods, SymbolResolver resolver)
        => methods
            .GroupBy(m => m.ContainingType, resolver.TypeComparer)
            .SelectMany(type => type.Where(
                m => SymbolEqualityComparer.Default.Equals(m.ContainingAssembly, type.First().ContainingAssembly)))
            .ToList();

    private static ArgumentException NotFound(
        SymbolResolver resolver, MetadataSymbolResolver metadata, string methodSymbol, MethodRequest request, AssemblyRequest? assembly)
    {
        const string hint = "Pass a fully-qualified method name with parameter types.";
        if (assembly == null)
            return new ArgumentException($"Symbol '{methodSymbol}' not found. {hint}", nameof(methodSymbol));
        if (!metadata.HasAssembly(assembly))
            return metadata.NotReferenced(assembly, nameof(assembly));

        // Any assembly, but without the members that are hidden, because passing their assembly does not find them either.
        var members = WithEitherReading(methodSymbol, request, (name, accept) => metadata
            .ResolveInEachAssembly(name, accept, IsCompiled, declaredIn: static _ => true).SelectMany(m => m.Members).ToList());
        if (members.Count == 0)
            members.AddRange(SelectPerType(FindExplicitImplementations(resolver, metadata, request, IsCompiled), request, out _));
        var elsewhere = members
            .Select(m => $"'{m.ContainingAssembly.Identity.GetDisplayName()}'")
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return new ArgumentException(
            $"Symbol '{methodSymbol}' not found in assembly '{assembly}'. "
                + (elsewhere.Count > 0 ? $"It is in {string.Join(", ", elsewhere)}." : hint),
            nameof(methodSymbol));
    }

    private static IMethodSymbol MethodOf(ISymbol resolved, string methodSymbol)
    {
        if (resolved.Locations.Any(l => l.IsInSource))
            throw new ArgumentException(
                $"'{methodSymbol}' is a source symbol. Use go_to_definition to navigate to source.", nameof(methodSymbol));

        return resolved as IMethodSymbol
            ?? throw new ArgumentException(
                $"'{methodSymbol}' is not a method. peek_il only works on methods.", nameof(methodSymbol));
    }

    /// <summary>
    /// The explicit interface implementations of the requested name, whose member name is itself qualified:
    /// <c>System.Collections.Generic.List`1.System.Collections.IList.Add</c>. For a documentation id, which writes that
    /// name's dots as '#' so that its last dot does end the containing type, all members of the type.
    /// <paramref name="inScope"/> limits the types to look in, and adds the compiled copies of loaded projects.
    /// </summary>
    private static IEnumerable<ISymbol> FindExplicitImplementations(
        SymbolResolver resolver, MetadataSymbolResolver metadata, MethodRequest request, Func<INamedTypeSymbol, bool>? inScope)
    {
        if (!request.IsDocumentationId)
        {
            // Without any arity in it, the name states none: "Ns.List.Ns.IList.Add" reaches List<T>, as "Ns.List.Add" does.
            var arities = request.Name.AsSpan().IndexOfAny('`', '<') < 0
                ? null
                : ExplicitImplementationLookup.BacktickArities(TypeNameNormalizer.StripInstantiations(request.Name));
            return ExplicitImplementationLookup.Find(resolver, TypeNameNormalizer.Normalize(request.Name), arities, [], isRequest: true, MembersOf);
        }

        var lastDot = request.Name.LastIndexOf('.');
        if (lastDot <= 0)
            return [];
        var typeName = request.Name[..lastDot];
        return ExplicitImplementationLookup.FindTypes(resolver, TypeNameNormalizer.Normalize(typeName), typeName).Types
            .SelectMany(MembersOf);

        IEnumerable<ISymbol> MembersOf(INamedTypeSymbol type)
            => (inScope == null ? metadata.InstancesInAllBuilds(type) : metadata.InstancesIn(type, inScope))
                .SelectMany(instance => instance.GetMembers());
    }

    /// <summary>
    /// The methods the signature fits in each type. Preferring one overload to another, as Save() to Save&lt;T&gt;(), is a
    /// choice within a type: between types or builds it would choose the assembly.
    /// </summary>
    private static List<IMethodSymbol> SelectPerType(
        IEnumerable<ISymbol> candidates, MethodRequest request, out McpToolException? ambiguity)
    {
        ambiguity = null;
        var selected = new List<IMethodSymbol>();
        foreach (var type in candidates.GroupBy<ISymbol, ISymbol>(m => m.ContainingType, SymbolEqualityComparer.Default))
        {
            selected.AddRange(request.Select(type, out var ofType));
            ambiguity ??= ofType;
        }
        return selected;
    }

    private static IMethodSymbol SingleOverload(
        IEnumerable<ISymbol> candidates, MethodRequest request, SymbolResolver resolver, string methodSymbol)
    {
        var selected = SelectPerType(candidates, request, out var ambiguity);
        // Ref kinds choose between the overloads of one type. Between types, the error below lists what to choose from.
        if (ambiguity != null && !selected.DistinctBy(m => m.ContainingType, resolver.TypeComparer).Skip(1).Any())
            throw ambiguity;

        var overloads = LogicalMemberGroups.DistinctOverloads(selected, resolver);
        if (overloads.Count > 1)
        {
            // A full name can be the request itself, and then only the assembly chooses that candidate. So each is listed
            // with its assembly when they are in several.
            var severalAssemblies = overloads.DistinctBy(o => o.ContainingAssembly.Identity.Name, StringComparer.Ordinal).Skip(1).Any();
            var described = LogicalMemberGroups.DescribeDeclarations(
                overloads, resolver, symbol => MethodRequest.FullName((IMethodSymbol)symbol), severalAssemblies);
            var hints = new List<string>();
            var severalNames = overloads.DistinctBy(o => MethodRequest.FullName((IMethodSymbol)o), StringComparer.Ordinal).Skip(1).Any();
            if (severalNames)
                hints.Add("Pass the full name of one of them, with its parameter types.");
            if (severalAssemblies || !severalNames)
                hints.Add($"To choose between assemblies, pass one as 'assembly': {AssemblyRequest.Form}.");
            throw new McpToolException(ToolErrorCode.AmbiguousMatch,
                $"'{methodSymbol}' matches several methods: {string.Join(", ", described)}. {string.Join(' ', hints)}",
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

        if (method.IsImplicitlyDeclared)
            throw new ArgumentException(
                $"'{methodSymbol}' has no body (a struct's implicit constructor is not in the assembly).", nameof(methodSymbol));
    }

    /// <summary>
    /// The assembly's file, in the build <paramref name="method"/> was loaded from. A metadata token names a method only
    /// in its own build, and the file can have been replaced since. The cache tells builds apart by timestamp, which a
    /// replaced file can share, so a cached build that does not match is read again.
    /// </summary>
    private static PEFileLease OpenLoadedBuild(IMethodSymbol method, PEFileCache cache, string assemblyPath)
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
        PEFileLease? TryOpen()
        {
            PEFileLease? lease = null;
            try
            {
                lease = cache.Open(assemblyPath);
                var reader = lease.File.Metadata;
                if (reader.GetGuid(reader.GetModuleDefinition().Mvid) != loaded)
                    return null;

                var opened = lease;
                lease = null;
                return opened;
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or BadImageFormatException
                or MetadataFileNotSupportedException)
            {
                return null;
            }
            finally
            {
                lease?.Dispose();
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
