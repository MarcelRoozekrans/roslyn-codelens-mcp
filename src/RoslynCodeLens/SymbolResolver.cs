using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens;

public partial class SymbolResolver
{
    private readonly FileLocalTypeMap _fileLocalTypes;
    private readonly NamedTypeSignatureComparer _typeComparer;
    private readonly SymbolSignatureComparer _symbolComparer;
    private readonly List<INamedTypeSymbol> _allTypes;
    private readonly Dictionary<INamedTypeSymbol, INamedTypeSymbol[]> _typeInstances;
    private readonly Dictionary<string, List<INamedTypeSymbol>> _typesBySimpleName;
    private readonly Dictionary<string, List<INamedTypeSymbol>> _typesByFullName;
    private readonly Dictionary<string, List<INamedTypeSymbol>> _typesByStrippedFullName;
    private readonly Dictionary<string, string> _fileToProjectName;
    private readonly Dictionary<IAssemblySymbol, HashSet<string>> _documentPathsByAssembly;
    private readonly Dictionary<ProjectId, string> _projectIdToName;
    private readonly Dictionary<IAssemblySymbol, ProjectInstance> _projectsByAssembly;
    private readonly Dictionary<string, IAssemblySymbol[]> _compilationAssembliesByName;
    private readonly Dictionary<INamedTypeSymbol, INamedTypeSymbol[]> _targetFrameworkCounterparts;
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _interfaceImplementors;
    private readonly Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> _derivedTypes;
    // The types of the referenced builds that the index leaves out: a second version of an assembly has a type under the
    // same identity, but not always the same members or base types.
    private readonly List<INamedTypeSymbol> _otherBuildTypes;
    private readonly Lazy<ILookup<INamedTypeSymbol, INamedTypeSymbol>> _otherBuilds;
    // As the two above, for the types in OtherInstances. Built on first use: only a member lookup reads it.
    private readonly Lazy<(Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> Implementors,
        Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>> Derived)> _otherInstanceInheritance;
    // Built on first use: it reads every member and attribute of every type, those of referenced assemblies included.
    // Every edit builds a new resolver, and most tools read neither index.
    private readonly Lazy<MemberAndAttributeIndexes> _memberIndexes;
    // The listed type of every type in _targetFrameworkCounterparts, which is keyed by the listed one.
    private readonly Lazy<Dictionary<INamedTypeSymbol, INamedTypeSymbol>> _listedTypes;
    private readonly HashSet<string> _generatedFilePaths;
    private readonly Dictionary<string, string> _generatedToMarkup;

    public SymbolResolver(LoadedSolution loaded)
    {
        var compilations = CompilationsInStableOrder(loaded);
        _fileLocalTypes = FileLocalTypeMap.Build(compilations);
        _typeComparer = new NamedTypeSignatureComparer(TypeForwardingMap.Build(compilations), _fileLocalTypes);
        _symbolComparer = new SymbolSignatureComparer(_typeComparer);

        (_allTypes, _typeInstances, _otherBuildTypes) = CollectAllTypes(compilations, _typeComparer);
        _compilationAssembliesByName = compilations
            .Select(c => c.Assembly)
            .GroupBy(a => a.Identity.Name, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.ToArray(), StringComparer.Ordinal);
        _targetFrameworkCounterparts = BuildTargetFrameworkCounterparts();
        (_typesBySimpleName, _typesByFullName, _typesByStrippedFullName) = BuildTypeLookups(_allTypes);
        (_fileToProjectName, _documentPathsByAssembly, _projectIdToName, _projectsByAssembly) = BuildProjectLookups(loaded);
        (_interfaceImplementors, _derivedTypes) = BuildInheritanceMaps(_allTypes, _typeComparer);

        _otherBuilds = new(() => _otherBuildTypes.ToLookup(t => t, _typeComparer));
        _otherInstanceInheritance = new(() => BuildInheritanceMaps(OtherInstances.ToList(), _typeComparer));
        _memberIndexes = new Lazy<MemberAndAttributeIndexes>(BuildMemberAndAttributeIndexes);
        _listedTypes = new(BuildListedTypes);

        _generatedFilePaths = BuildGeneratedFileIndex(loaded);
        _generatedToMarkup = Analysis.MarkupDocumentMap.BuildGeneratedToMarkup(loaded);
    }

    // The compilation order decides which instance represents a type and the order of same-named types, so it must
    // not depend on the load. Compilations is keyed by ProjectIds, which are new GUIDs on every load; Solution.Projects
    // follows the load order, which for a solution opened project by project (legacy projects, fallbacks) is the
    // enumeration order of a dictionary keyed by project path, whose string hashes are randomized per process. The
    // project file path (and the name, which tells the target frameworks of one project apart) does not depend on
    // the load.
    internal static List<Compilation> CompilationsInStableOrder(LoadedSolution loaded)
    {
        var projects = loaded.Solution.Projects
            .Where(p => loaded.Compilations.ContainsKey(p.Id))
            .OrderBy(p => p.FilePath ?? string.Empty, StringComparer.Ordinal)
            .ThenBy(p => p.Name, StringComparer.Ordinal);

        var compilations = new List<Compilation>(loaded.Compilations.Count);
        foreach (var project in projects)
            compilations.Add(loaded.Compilations[project.Id]);
        return compilations;
    }

    // Every logical type once, represented by the instance found first. Same-named types of different assemblies
    // stay separate entries unless type forwarding makes them one (see TypeForwardingMap).
    // The types that the projects declare come first: one project may reference a compiled copy of another, and the
    // copy has no source location, so as the representative it would hide the declaration.
    // Per logical type the index also keeps one instance per distinct assembly — a forwarded framework type has
    // one per target framework family — for the tools that must query each of them (see GetInstances).
    // The types of a second build of an assembly are listed apart. A build of a loaded project is not: the project's own
    // declarations are the current ones.
    private static (List<INamedTypeSymbol>, Dictionary<INamedTypeSymbol, INamedTypeSymbol[]>, List<INamedTypeSymbol>) CollectAllTypes(
        List<Compilation> compilations, NamedTypeSignatureComparer comparer)
    {
        var allTypes = new List<INamedTypeSymbol>();
        var instances = new Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>(comparer);

        // Compilations that bind their references alike share the symbols of the referenced assemblies. The merged global
        // namespace hides that, so its constituents, one per module, are read instead, each of them once. Reading them
        // again for every project dominated the time to apply an edit (#786).
        var visited = new HashSet<INamespaceSymbol>(SymbolEqualityComparer.Default);
        var otherBuildTypes = new List<INamedTypeSymbol>();
        var projectAssemblies = compilations.Select(c => c.Assembly.Identity.Name).ToHashSet(StringComparer.Ordinal);
        // The first build of each assembly, and every other one once: projects that bind their references differently have
        // a symbol each for the same file.
        var builds = new Dictionary<string, HashSet<Guid>>(StringComparer.Ordinal);
        foreach (var compilation in compilations)
            CollectModules(compilation.Assembly.GlobalNamespace);
        foreach (var compilation in compilations)
            CollectModules(compilation.GlobalNamespace);

        var typeInstances = new Dictionary<INamedTypeSymbol, INamedTypeSymbol[]>(comparer);
        foreach (var (type, list) in instances)
        {
            if (list.Count > 1)
                typeInstances[type] = list.ToArray();
        }

        return (allTypes, typeInstances, otherBuildTypes);

        void CollectModules(INamespaceSymbol globalNamespace)
        {
            foreach (var module in globalNamespace.ConstituentNamespaces)
            {
                if (visited.Add(module))
                    Collect(module, IsOtherBuild(module.ContainingAssembly));
            }
        }

        bool IsOtherBuild(IAssemblySymbol? assembly)
        {
            if (assembly?.GetMetadata() is not { } metadata || projectAssemblies.Contains(assembly.Identity.Name))
                return false;

            var id = metadata.GetModules()[0].GetModuleVersionId();
            if (builds.TryGetValue(assembly.Identity.Name, out var known))
                return known.Add(id);

            builds[assembly.Identity.Name] = [id];
            return false;
        }

        void Collect(INamespaceSymbol ns, bool isOtherBuild)
        {
            foreach (var type in GetAllTypes(ns))
            {
                if (!instances.TryGetValue(type, out var list))
                {
                    instances[type] = [type];
                    allTypes.Add(type);
                }
                else if (type.IsExtension && SymbolEqualityComparer.Default.Equals(type.ContainingType, list[0].ContainingType))
                {
                    // Another part of the same extension block, see BlockParts.
                    allTypes.Add(type);
                }
                else if (!ContainsAssembly(list, type.ContainingAssembly?.Identity.Name))
                {
                    list.Add(type);
                }
                else if (isOtherBuild)
                {
                    otherBuildTypes.Add(type);
                }
            }
        }
    }

    // The compilations of a multi-targeted project share an assembly name, so the type index keeps only the first one's
    // instance of each type. A member that exists only in another target framework (a target-specific file, #if) is
    // declared only on that framework's instance, so the members of a type are read from these counterparts too.
    private Dictionary<INamedTypeSymbol, INamedTypeSymbol[]> BuildTargetFrameworkCounterparts()
    {
        var counterparts = new Dictionary<INamedTypeSymbol, INamedTypeSymbol[]>(SymbolEqualityComparer.Default);
        foreach (var type in _allTypes)
        {
            if (type.ContainingAssembly is not { } assembly
                || !_compilationAssembliesByName.TryGetValue(assembly.Identity.Name, out var assemblies)
                || assemblies.Length < 2)
            {
                continue;
            }

            // The parts of an extension block have no counterpart each, so the first one gets every part of the others.
            if (type.IsExtension && !ReferenceEquals(BlockParts(type.ContainingType, type, _typeComparer).First(), type))
                continue;

            var metadataNames = FullMetadataNames(type.IsExtension ? type.ContainingType : type);
            List<INamedTypeSymbol>? found = null;
            foreach (var other in assemblies)
            {
                if (!SymbolEqualityComparer.Default.Equals(other, assembly)
                    && Find(metadataNames, other.GetTypeByMetadataName) is { } counterpart)
                {
                    (found ??= []).AddRange(type.IsExtension ? BlockParts(counterpart, type, _typeComparer) : [counterpart]);
                }
            }

            if (found is { Count: > 0 })
                counterparts[type] = [.. found];
        }

        return counterparts;
    }

    // The extension blocks of a class with the same receiver as the given one. The compiler merges them into one, but in
    // source each has a symbol of its own that holds only its own members.
    private static IEnumerable<INamedTypeSymbol> BlockParts(
        INamedTypeSymbol containingType, INamedTypeSymbol block, NamedTypeSignatureComparer comparer)
        => containingType.GetTypeMembers().Where(t => t.IsExtension && comparer.Equals(t, block));

    private static bool ContainsAssembly(List<INamedTypeSymbol> types, string? assemblyName)
    {
        foreach (var type in types)
        {
            if (string.Equals(type.ContainingAssembly?.Identity.Name, assemblyName, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Fully qualified name without generic type parameters: renders
    /// "Data.Repository&lt;T&gt;" as "Data.Repository" and nested
    /// "Ns.Outer&lt;T&gt;.Inner" as "Ns.Outer.Inner".
    /// </summary>
    private static readonly SymbolDisplayFormat StrippedGenericsFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.None);

    private static (Dictionary<string, List<INamedTypeSymbol>>, Dictionary<string, List<INamedTypeSymbol>>,
                     Dictionary<string, List<INamedTypeSymbol>>)
        BuildTypeLookups(List<INamedTypeSymbol> allTypes)
    {
        var bySimple = new Dictionary<string, List<INamedTypeSymbol>>(StringComparer.Ordinal);
        var byFull = new Dictionary<string, List<INamedTypeSymbol>>(StringComparer.Ordinal);
        var byStripped = new Dictionary<string, List<INamedTypeSymbol>>(StringComparer.Ordinal);

        foreach (ref readonly var type in CollectionsMarshal.AsSpan(allTypes))
        {
            // Two projects may declare the same full name; both types stay reachable under it.
            var fullName = NameSpelling.Normalize(type.ToDisplayString());
            if (!byFull.TryGetValue(fullName, out var fullList))
            {
                fullList = new List<INamedTypeSymbol>();
                byFull[fullName] = fullList;
            }
            fullList.Add(type);

            // Generic types display with their type parameters ("Data.Repository<T>"),
            // so the documented qualified form "Data.Repository" misses byFull. Index
            // them under the arity-stripped name too; multiple arities share a key and
            // surface as multiple matches for the caller's ambiguity handling.
            var strippedName = NameSpelling.Normalize(type.ToDisplayString(StrippedGenericsFormat));
            if (!string.Equals(strippedName, fullName, StringComparison.Ordinal))
            {
                if (!byStripped.TryGetValue(strippedName, out var strippedList))
                {
                    strippedList = new List<INamedTypeSymbol>();
                    byStripped[strippedName] = strippedList;
                }
                strippedList.Add(type);
            }

            if (!bySimple.TryGetValue(type.Name, out var list))
            {
                list = new List<INamedTypeSymbol>();
                bySimple[type.Name] = list;
            }
            list.Add(type);
        }

        return (bySimple, byFull, byStripped);
    }

    private static (Dictionary<string, string>, Dictionary<IAssemblySymbol, HashSet<string>>, Dictionary<ProjectId, string>,
        Dictionary<IAssemblySymbol, ProjectInstance>) BuildProjectLookups(LoadedSolution loaded)
    {
        var fileToProject = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var documentPathsByAssembly = new Dictionary<IAssemblySymbol, HashSet<string>>(SymbolEqualityComparer.Default);
        var idToName = new Dictionary<ProjectId, string>();
        var assemblyToProject = new Dictionary<IAssemblySymbol, ProjectInstance>(SymbolEqualityComparer.Default);

        foreach (var project in loaded.Solution.Projects)
        {
            idToName[project.Id] = project.Name;
            var documentPaths = new HashSet<string>(SolutionLoader.PathComparer);
            foreach (var doc in project.Documents)
            {
                if (doc.FilePath != null)
                {
                    fileToProject[doc.FilePath] = project.Name;
                    documentPaths.Add(doc.FilePath);
                }
            }

            // Source-generated documents are not in project.Documents, but their symbols are
            // real and get returned by search_symbols/find_references. Indexing only the
            // on-disk documents left every generated symbol reporting an empty project name
            // — which is most symbols in a Blazor project, where components live in
            // generator output. The compilation is the only place both kinds appear together.
            if (loaded.Compilations.TryGetValue(project.Id, out var compilation))
            {
                assemblyToProject[compilation.Assembly] = ProjectInstance.Of(project);
                documentPathsByAssembly[compilation.Assembly] = documentPaths;
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (!string.IsNullOrEmpty(tree.FilePath))
                        fileToProject[tree.FilePath] = project.Name;
                }
            }
        }

        // A compilation sees a referenced project through its own assembly symbol when it binds the project's references
        // differently (other versions or another core library): the referenced project's types are then retargeted, and
        // the type index may hold exactly those instances.
        foreach (var compilation in loaded.Compilations.Values)
        {
            foreach (var reference in compilation.References.OfType<CompilationReference>())
            {
                if (compilation.GetAssemblyOrModuleSymbol(reference) is IAssemblySymbol seen
                    && assemblyToProject.TryGetValue(reference.Compilation.Assembly, out var declaring))
                {
                    assemblyToProject.TryAdd(seen, declaring);
                    documentPathsByAssembly.TryAdd(seen, documentPathsByAssembly[reference.Compilation.Assembly]);
                }
            }
        }

        return (fileToProject, documentPathsByAssembly, idToName, assemblyToProject);
    }

    private static (Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>,
                     Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>)
        BuildInheritanceMaps(List<INamedTypeSymbol> allTypes, NamedTypeSignatureComparer comparer)
    {
        var implementors = new Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>(comparer);
        var derived = new Dictionary<INamedTypeSymbol, List<INamedTypeSymbol>>(comparer);

        foreach (ref readonly var type in CollectionsMarshal.AsSpan(allTypes))
        {
            foreach (var iface in type.AllInterfaces)
            {
                // Skip error symbols (e.g. NoPiaMissingCanonicalTypeSymbol from unresolved
                // embedded-interop types) — they have no real identity and would pollute the index.
                if (iface.TypeKind == TypeKind.Error) continue;
                if (!implementors.TryGetValue(iface, out var implList))
                {
                    implList = new List<INamedTypeSymbol>();
                    implementors[iface] = implList;
                }
                implList.Add(type);
            }

            var baseType = type.BaseType;
            while (baseType != null && baseType.SpecialType != SpecialType.System_Object)
            {
                if (baseType.TypeKind == TypeKind.Error) break;
                if (!derived.TryGetValue(baseType, out var derivedList))
                {
                    derivedList = new List<INamedTypeSymbol>();
                    derived[baseType] = derivedList;
                }
                derivedList.Add(type);
                baseType = baseType.BaseType;
            }
        }

        return (implementors, derived);
    }

    private sealed record MemberAndAttributeIndexes(
        Dictionary<string, List<ISymbol>> MembersBySimpleName,
        Dictionary<string, List<(ISymbol Symbol, AttributeData Attribute)>> AttributeIndex);

    private MemberAndAttributeIndexes BuildMemberAndAttributeIndexes()
    {
        var indexes = new MemberAndAttributeIndexes(
            new Dictionary<string, List<ISymbol>>(StringComparer.OrdinalIgnoreCase),
            new Dictionary<string, List<(ISymbol, AttributeData)>>(StringComparer.OrdinalIgnoreCase));

        foreach (ref readonly var type in CollectionsMarshal.AsSpan(_allTypes))
        {
            IndexAttributesOfInstance(type, indexes.AttributeIndex);

            foreach (var member in type.GetMembers())
            {
                if (member.IsImplicitlyDeclared || string.IsNullOrEmpty(member.Name))
                    continue;

                if (member is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove })
                    continue;

                if (!indexes.MembersBySimpleName.TryGetValue(member.Name, out var memberList))
                {
                    memberList = new List<ISymbol>();
                    indexes.MembersBySimpleName[member.Name] = memberList;
                }
                memberList.Add(member);
            }

            AddTargetFrameworkOnlyMembers(type, indexes.MembersBySimpleName);

            // Under #if, a target framework can put an attribute on a type or member that all of them declare. So the
            // index has a shared usage once per framework, and its consumers report it once.
            if (_targetFrameworkCounterparts.TryGetValue(type, out var counterparts))
            {
                foreach (var counterpart in counterparts)
                    IndexAttributesOfInstance(counterpart, indexes.AttributeIndex);
            }
        }

        // Attributes can differ per referenced instance of a type too, e.g. String.Copy(string) is [Obsolete] in
        // System.Runtime of net10.0 but not in mscorlib of net48, and find_obsolete_usage reads metadata attributes from
        // the index. The member index stays with the representative: its only consumer reports members with a source
        // location.
        foreach (var (type, instances) in _typeInstances)
        {
            foreach (var instance in instances)
            {
                if (!SymbolEqualityComparer.Default.Equals(instance, type))
                    IndexAttributesOfInstance(instance, indexes.AttributeIndex);
            }
        }

        return indexes;
    }

    // Indexes the members that only a target-framework counterpart of the type declares, once each.
    private void AddTargetFrameworkOnlyMembers(INamedTypeSymbol type, Dictionary<string, List<ISymbol>> membersBySimpleName)
    {
        if (!_targetFrameworkCounterparts.TryGetValue(type, out var counterparts))
            return;

        INamedTypeSymbol[] parts = type.IsExtension ? [.. BlockParts(type.ContainingType, type, _typeComparer)] : [type];
        var known = new List<ISymbol>();
        foreach (var counterpart in counterparts)
        {
            foreach (var member in counterpart.GetMembers())
            {
                if (member.IsImplicitlyDeclared || string.IsNullOrEmpty(member.Name)
                    || member is IMethodSymbol { MethodKind: MethodKind.PropertyGet or MethodKind.PropertySet or MethodKind.EventAdd or MethodKind.EventRemove }
                    || parts.Any(p => p.GetMembers(member.Name).Contains(member, _symbolComparer))
                    || known.Contains(member, _symbolComparer))
                {
                    continue;
                }

                known.Add(member);
                if (!membersBySimpleName.TryGetValue(member.Name, out var memberList))
                {
                    memberList = new List<ISymbol>();
                    membersBySimpleName[member.Name] = memberList;
                }
                memberList.Add(member);
            }
        }
    }

    private static HashSet<string> BuildGeneratedFileIndex(LoadedSolution loaded)
    {
        var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var compilation in loaded.Compilations.Values)
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                if (IsGeneratedPath(tree.FilePath))
                    paths.Add(tree.FilePath);
            }
        }
        return paths;
    }

    // The attributes of one instance of a type and of the members it declares, accessors included.
    private static void IndexAttributesOfInstance(
        INamedTypeSymbol type, Dictionary<string, List<(ISymbol Symbol, AttributeData Attribute)>> attributeIndex)
    {
        IndexAttributes(type, attributeIndex);
        foreach (var member in type.GetMembers())
        {
            if (!member.IsImplicitlyDeclared && !string.IsNullOrEmpty(member.Name))
                IndexAttributes(member, attributeIndex);

            // The accessors of a partial event are written in its implementation only. The definition has implicit ones.
            if (member is IEventSymbol { PartialImplementationPart: { AddMethod: { } add, RemoveMethod: { } remove } })
            {
                IndexAttributes(add, attributeIndex);
                IndexAttributes(remove, attributeIndex);
            }
        }
    }

    private static void IndexAttributes(
        ISymbol symbol, Dictionary<string, List<(ISymbol Symbol, AttributeData Attribute)>> attributeIndex)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            var attrName = attr.AttributeClass?.Name;
            if (string.IsNullOrEmpty(attrName))
                continue;

            // Index by full name (e.g., "ObsoleteAttribute")
            if (!attributeIndex.TryGetValue(attrName, out var list))
            {
                list = new List<(ISymbol, AttributeData)>();
                attributeIndex[attrName] = list;
            }
            list.Add((symbol, attr));

            // Also index by short name (e.g., "Obsolete")
            if (attrName.EndsWith("Attribute", StringComparison.Ordinal))
            {
                var shortName = attrName[..^"Attribute".Length];
                if (!attributeIndex.TryGetValue(shortName, out var shortList))
                {
                    shortList = new List<(ISymbol, AttributeData)>();
                    attributeIndex[shortName] = shortList;
                }
                shortList.Add((symbol, attr));
            }
        }
    }

    /// <summary>
    /// Every logical type across all compilations once, cached at construction. Same-named types of different
    /// assemblies are separate entries unless type forwarding makes them one type.
    /// </summary>
    public IReadOnlyList<INamedTypeSymbol> AllTypes => _allTypes;

    /// <summary>
    /// <see cref="AllTypes"/> of the projects that pass <paramref name="filter"/>, each with every instance that such a
    /// project declares, in a stable order. <see cref="AllTypes"/> holds a multi-targeted project's type for one target
    /// framework only, and the others can compile it differently, under <c>#if</c> or in files of their own. The instances
    /// are one type, so a tool that checks each of them reports what they share once. Unrelated projects can have the same
    /// assembly name, which is all the index goes by, and their types are kept apart here.
    /// </summary>
    internal IEnumerable<IReadOnlyList<INamedTypeSymbol>> InstancesIn(Analysis.ProjectSelector filter)
    {
        foreach (var type in _allTypes)
        {
            // An extension block that a target framework declares in parts has an instance per part.
            IEnumerable<INamedTypeSymbol> instances = _targetFrameworkCounterparts.TryGetValue(type, out var counterparts)
                ? [type, .. counterparts]
                : [type];
            foreach (var ofOneProject in instances
                         .Where(i => filter.Matches(GetProjectName(i)))
                         .GroupBy(i => GetProject(i)?.File, StringComparer.Ordinal))
            {
                yield return ofOneProject.ToList();
            }
        }
    }

    /// <summary>
    /// What every target framework of its project has of <paramref name="type"/>, which can be the type of any of them, in
    /// the order of the frameworks. Not for an extension block, whose parts have no counterpart each.
    /// </summary>
    internal IReadOnlyList<INamedTypeSymbol> InstancesOfEveryFramework(INamedTypeSymbol type)
    {
        var listed = _listedTypes.Value.GetValueOrDefault(type, type);
        return _targetFrameworkCounterparts.TryGetValue(listed, out var counterparts) ? [listed, .. counterparts] : [type];
    }

    private Dictionary<INamedTypeSymbol, INamedTypeSymbol> BuildListedTypes()
    {
        var listed = new Dictionary<INamedTypeSymbol, INamedTypeSymbol>(SymbolEqualityComparer.Default);
        foreach (var (type, counterparts) in _targetFrameworkCounterparts)
        {
            foreach (var counterpart in counterparts)
                listed[counterpart] = type;
        }

        return listed;
    }

    /// <summary>
    /// The instances of types that <see cref="AllTypes"/> leaves out and that can differ from the listed one: those of a
    /// multi-targeted project's other target frameworks, under <c>#if</c>, and those of other referenced builds.
    /// </summary>
    internal IEnumerable<INamedTypeSymbol> OtherInstances
        => _targetFrameworkCounterparts.Values.SelectMany(c => c).Concat(_otherBuildTypes);

    /// <summary>The instance in <see cref="AllTypes"/> of the logical type that <paramref name="type"/> is an instance of.</summary>
    internal INamedTypeSymbol GetIndexed(INamedTypeSymbol type)
        => FindNamedTypes(type.Name).FirstOrDefault(t => _typeComparer.Equals(t, type)) ?? type;

    /// <summary>
    /// The instances of <paramref name="type"/> in the builds of its assembly that the index leaves out, as when projects
    /// reference different versions of it.
    /// </summary>
    internal IEnumerable<INamedTypeSymbol> GetOtherBuilds(INamedTypeSymbol type) => _otherBuilds.Value[type];

    /// <summary>
    /// Compares types by signature and treats the instances of a forwarded framework type as one type.
    /// </summary>
    internal NamedTypeSignatureComparer TypeComparer => _typeComparer;

    /// <summary>
    /// Compares types and members by signature, with types compared as <see cref="TypeComparer"/> does.
    /// </summary>
    internal SymbolSignatureComparer SymbolComparer => _symbolComparer;

    /// <summary>
    /// The types a name refers to. A full name can match several types when projects declare the same name;
    /// they are returned ordered by the path of their project file. Any other name can still name a nested type by its
    /// containing types, "Outer.Inner" for <c>Ns.Outer.Inner</c>, and "Box&lt;T&gt;" names <c>Ns.Box&lt;T&gt;</c>. Each type in that name has its type parameters as
    /// declared, or none, and an escaped name may be written with or without its "@".
    /// </summary>
    public IReadOnlyList<INamedTypeSymbol> FindNamedTypes(string symbol)
    {
        var name = NameSpelling.Normalize(symbol);
        var types = FindIndexedTypes(name);
        return types.Count > 0 ? types : FindTypesAsDeclared(name);
    }

    // The types whose full name this is, or the end of it from the type itself or a containing type on. Neither index has
    // a name such as "Outer.Inner" or "Box<T>".
    private IReadOnlyList<INamedTypeSymbol> FindTypesAsDeclared(string symbol)
    {
        var name = TypeArgumentLists.Strip(symbol);
        return FindIndexedTypes(name[(name.LastIndexOf('.') + 1)..]).Where(type => IsNamedAsDeclared(type, symbol)).ToList();
    }

    // Whether the name is the type's own, or that from a containing type or the namespace on. Each type in it has its
    // type parameters as declared, or none: "Outer.Box<int>" names no type, as "Ns.Outer.Box<int>" does not.
    private static bool IsNamedAsDeclared(INamedTypeSymbol type, ReadOnlySpan<char> name)
    {
        for (var current = type; current != null; current = current.ContainingType)
        {
            if (current.Arity > 0)
            {
                var typeParameters = $"<{string.Join(',', current.TypeParameters.Select(p => p.Name))}>";
                if (name.EndsWith(typeParameters, StringComparison.Ordinal))
                    name = name[..^typeParameters.Length];
            }

            if (!name.EndsWith(current.Name, StringComparison.Ordinal))
                return false;

            name = name[..^current.Name.Length];
            if (name.IsEmpty)
                return true;
            if (name[^1] != '.')
                return false;

            name = name[..^1];
        }

        return type.ContainingNamespace is { IsGlobalNamespace: false } ns
            && name.SequenceEqual(NameSpelling.Normalize(ns.ToDisplayString()));
    }

    // The types whose simple or full name this is, in the spelling of NameSpelling.
    private IReadOnlyList<INamedTypeSymbol> FindIndexedTypes(string symbol)
    {
        if (symbol.Contains('.', StringComparison.Ordinal))
        {
            if (_typesByFullName.TryGetValue(symbol, out var types))
                return types;

            // Fall back to the arity-stripped index so the documented qualified form
            // ("Data.Repository") reaches generic types ("Data.Repository<T>").
            return _typesByStrippedFullName.TryGetValue(symbol, out var strippedMatches)
                ? strippedMatches
                : [];
        }

        return _typesBySimpleName.TryGetValue(symbol, out var list)
            ? list
            : [];
    }

    /// <summary>
    /// The methods "Type.Method" names. A parameter list or documentation id keeps the overloads it describes
    /// (<see cref="SignatureQuery"/>).
    /// </summary>
    public IReadOnlyList<IMethodSymbol> FindMethods(string symbol)
    {
        var query = SignatureQuery.Parse(symbol);
        return query.Select(FindMembersByName(query).OfType<IMethodSymbol>());
    }

    private const string ConstructorRequestSuffix = "..ctor";

    /// <summary>
    /// The instance constructors a request names with the signature it asks for. "Ns.Type.Type" and "Ns.Type..ctor"
    /// name them: a constructor's member name is ".ctor", so a member lookup under the type's name never finds it.
    /// Any other request names none.
    /// </summary>
    public IReadOnlyList<IMethodSymbol> FindConstructors(SignatureQuery query)
    {
        var typeName = GetConstructorTypeName(query.Name);
        if (typeName == null)
            return [];

        var types = query.IsDocumentationId ? FindNamedTypes(query, typeName) : FindConstructorTypes(typeName);
        return query.Select(types.SelectMany(FindInstanceConstructors));
    }

    /// <summary>
    /// The types a request's type name refers to. A documentation id's name has lost its arity, so it refers to the
    /// generic and the non-generic type of that name alike, "Demo.Box" to <c>Demo.Box</c> and <c>Demo.Box&lt;T&gt;</c>;
    /// the id itself tells them apart.
    /// </summary>
    internal IReadOnlyList<INamedTypeSymbol> FindNamedTypes(SignatureQuery query, string typeName)
    {
        return query.IsDocumentationId ? FindTypesOfAnyArity(typeName) : FindNamedTypes(typeName);
    }

    private IReadOnlyList<INamedTypeSymbol> FindTypesOfAnyArity(string typeName)
    {
        if (!typeName.Contains('.', StringComparison.Ordinal))
            return FindNamedTypes(typeName);

        var exact = _typesByFullName.TryGetValue(typeName, out var types) ? types : [];
        var stripped = _typesByStrippedFullName.TryGetValue(typeName, out var generic) ? generic : [];
        return exact.Concat(stripped).Distinct<INamedTypeSymbol>(SymbolEqualityComparer.Default).ToList();
    }

    /// <summary>
    /// The types a constructor request names. A simple generic name takes any type arguments: "Box&lt;int&gt;" names every
    /// Box with one type parameter.
    /// </summary>
    /// <param name="typeName">The type part of the request.</param>
    /// <param name="asDeclared">Whether the type parameters have to be those of the declaration, for a tool that can write
    /// the constructor: "Box&lt;int&gt;" is then not <c>Box&lt;T&gt;</c>.</param>
    internal IReadOnlyList<INamedTypeSymbol> FindConstructorTypes(string typeName, bool asDeclared = false)
    {
        // As metadata spells it: "Ns.Outer`1+Box`1".
        if (typeName.AsSpan().ContainsAny('`', '+'))
        {
            var name = typeName.Replace('+', '.');
            return FindTypesOfAnyArity(StripArity(name))
                .Where(t => string.Equals(
                    name.Contains('.', StringComparison.Ordinal) ? FullMetadataName(t).Replace('+', '.') : t.MetadataName,
                    name, StringComparison.Ordinal))
                .ToList();
        }

        var stripped = TypeArgumentLists.Strip(typeName);
        if (asDeclared || stripped.Length == typeName.Length || stripped.Contains('.'))
            return FindNamedTypes(typeName);

        var arity = TypeArgumentLists.Count(typeName[stripped.Length..]);
        return FindNamedTypes(stripped).Where(t => t.Arity == arity).ToList();
    }

    /// <summary>
    /// The type part of a constructor request ("Ns.Type.Type" or "Ns.Type..ctor"), or null for any other name. A
    /// generic type may be named with its type parameters, "Ns.Box&lt;T&gt;.Box", or its arity, "Ns.Box`1.Box". The type
    /// parameters may be repeated, "Ns.Box&lt;T&gt;.Box&lt;T&gt;", which is how the candidates of an ambiguous request are listed.
    /// </summary>
    internal static string? GetConstructorTypeName(string symbol)
    {
        symbol = NameSpelling.Normalize(symbol);
        if (symbol.EndsWith(ConstructorRequestSuffix, StringComparison.Ordinal))
        {
            var typeName = symbol[..^ConstructorRequestSuffix.Length];
            return typeName.Length > 0 ? typeName : null;
        }

        var lastDot = symbol.LastIndexOf('.');
        if (lastDot <= 0)
            return null;

        var typePart = symbol[..lastDot];
        var memberPart = symbol[(lastDot + 1)..];
        var typeSimpleName = StripArity(TypeArgumentLists.Strip(typePart).Split('.', '+')[^1]);
        return string.Equals(typeSimpleName, memberPart, StringComparison.Ordinal) || RepeatsTypeParameters(typePart, memberPart)
            ? typePart
            : null;
    }

    // "Ns.Box<T>" and "Box<T>".
    private static bool RepeatsTypeParameters(string typePart, string memberPart)
        => memberPart.EndsWith('>') && (string.Equals(typePart, memberPart, StringComparison.Ordinal)
            || (typePart.EndsWith(memberPart, StringComparison.Ordinal) && typePart[^(memberPart.Length + 1)] is '.' or '+'));

    /// <summary>
    /// The instance constructors of a type, merged over its instances and target-framework counterparts: a
    /// multi-targeted type can declare a constructor on one target framework only.
    /// </summary>
    public IReadOnlyList<IMethodSymbol> FindInstanceConstructors(INamedTypeSymbol type)
        => GetMembersOfAllInstances(type, WellKnownMemberNames.InstanceConstructorName)
            .OfType<IMethodSymbol>()
            .ToList();

    public IReadOnlyList<IEventSymbol> FindEvents(string symbol)
    {
        var results = new List<IEventSymbol>();
        var parts = NameSpelling.Normalize(symbol).Split('.');
        if (parts.Length < 2) return results;

        var typeName = string.Join('.', parts[..^1]);
        var eventName = parts[^1];

        foreach (var type in FindNamedTypes(typeName))
        {
            results.AddRange(GetMembersOfAllInstances(type, eventName).OfType<IEventSymbol>());
        }

        return results;
    }

    /// <summary>
    /// <paramref name="type"/> and its instances in other assemblies and target frameworks, which can differ, e.g. in
    /// their base type under <c>#if</c>.
    /// </summary>
    internal IReadOnlyList<INamedTypeSymbol> GetAllInstances(INamedTypeSymbol type)
    {
        var result = new List<INamedTypeSymbol> { type };
        var instances = _typeInstances.TryGetValue(type, out var found) ? found : [];
        var counterparts = _targetFrameworkCounterparts.TryGetValue(type, out var others) ? others : [];
        foreach (var instance in instances.Concat(counterparts))
        {
            if (!result.Contains(instance, SymbolEqualityComparer.Default))
                result.Add(instance);
        }
        return result;
    }

    // The members of a type merged over its instances: an instance can declare members the representative lacks, e.g.
    // String.Contains(string, StringComparison) exists in System.Runtime of net10.0 but not in mscorlib of net48. The
    // target-framework counterparts of a multi-targeted project's type are merged the same way. A null name takes
    // every member. A member that one instance declares and another has from the compiler, such as a parameterless
    // constructor, is the declared one. A constructed type such as Base<int> has only its own members, because the
    // instances are declarations, whose members have a T.
    internal IReadOnlyList<ISymbol> GetMembersOfAllInstances(INamedTypeSymbol type, string? name = null)
    {
        var members = name is null ? type.GetMembers() : type.GetMembers(name);
        if (!SymbolEqualityComparer.Default.Equals(type, type.OriginalDefinition))
            return members;

        var hasInstances = _typeInstances.TryGetValue(type, out var instances);
        var hasCounterparts = _targetFrameworkCounterparts.TryGetValue(type, out var counterparts);
        if (!hasInstances && !hasCounterparts)
            return members;

        var result = new List<ISymbol>(members);
        foreach (var instance in (instances ?? []).Concat(counterparts ?? []))
        {
            if (SymbolEqualityComparer.Default.Equals(instance, type))
                continue;

            foreach (var member in name is null ? instance.GetMembers() : instance.GetMembers(name))
            {
                var index = result.FindIndex(m => _symbolComparer.Equals(m, member));
                if (index < 0)
                    result.Add(member);
                else if (result[index].IsImplicitlyDeclared && !member.IsImplicitlyDeclared)
                    result[index] = member;
            }
        }

        return result;
    }

    public static IEnumerable<INamedTypeSymbol> GetAllTypes(INamespaceSymbol ns)
    {
        return ns.GetTypeMembers().SelectMany(GetAllNestedTypes)
            .Concat(ns.GetNamespaceMembers().SelectMany(GetAllTypes));
    }

    private static IEnumerable<INamedTypeSymbol> GetAllNestedTypes(INamedTypeSymbol type)
    {
        return new[] { type }
            .Concat(type.GetTypeMembers().SelectMany(GetAllNestedTypes));
    }

    public static Location? GetLocation(ISymbol symbol)
    {
        return symbol.Locations.FirstOrDefault(l => l.IsInSource);
    }

    public (string File, int Line) GetFileAndLine(ISymbol symbol)
    {
        var location = GetLocation(symbol);
        if (location == null) return ("", 0);

        var lineSpan = location.GetLineSpan();
        return (lineSpan.Path, lineSpan.StartLinePosition.Line + 1);
    }

    /// <summary>
    /// The project of <paramref name="symbol"/>: the one whose compilation declares it, else the project of its source
    /// file, else an empty string. The file alone cannot tell apart the projects of a file linked into several of them,
    /// or of generated documents that have the same path in several projects.
    /// </summary>
    public string GetProjectName(ISymbol symbol)
    {
        var declaring = GetDeclaringProjectName(symbol);
        if (declaring.Length > 0) return declaring;

        var location = GetLocation(symbol);
        if (location?.SourceTree == null) return "";

        return _fileToProjectName.TryGetValue(location.SourceTree.FilePath, out var name)
            ? name
            : "";
    }

    public string GetProjectName(ProjectId projectId)
    {
        return _projectIdToName.TryGetValue(projectId, out var name) ? name : "";
    }

    /// <summary>
    /// The project whose compilation declares <paramref name="symbol"/>, or an empty string for a symbol from a referenced
    /// assembly. Unlike <see cref="GetProjectName(ISymbol)"/>, it never falls back to the project of the symbol's file.
    /// </summary>
    public string GetDeclaringProjectName(ISymbol symbol)
    {
        return GetProject(symbol) is { } project ? GetProjectName(project.Id) : "";
    }

    /// <summary>The project whose compilation declares <paramref name="symbol"/>, or null when none does.</summary>
    internal ProjectInstance? GetProject(ISymbol symbol)
        => symbol.ContainingAssembly is { } assembly && _projectsByAssembly.TryGetValue(assembly, out var project)
            ? project
            : null;

    /// <summary>
    /// The members "Type.Member" names. A parameter list or documentation id keeps the overloads it describes
    /// (<see cref="SignatureQuery"/>).
    /// </summary>
    public IReadOnlyList<ISymbol> FindMembers(string symbol)
    {
        var query = SignatureQuery.Parse(symbol);
        return query.Select(FindMembersByName(query));
    }

    private List<ISymbol> FindMembersByName(SignatureQuery query)
    {
        var results = new List<ISymbol>();
        var parts = query.Name.Split('.');
        if (parts.Length < 2) return results;

        var typeName = string.Join('.', parts[..^1]);
        var memberName = parts[^1];

        foreach (var type in FindNamedTypes(query, typeName))
            results.AddRange(GetMembersOfAllInstances(type, memberName));

        return results;
    }

    /// <summary>
    /// The types a name refers to, else the members "Type.Member" names. A request with a parameter list selects
    /// members only; a documentation id selects the kind its prefix names (<see cref="SignatureQuery"/>).
    /// </summary>
    public IReadOnlyList<ISymbol> FindSymbols(string symbol)
    {
        var symbols = FindSymbols(symbol, out var ambiguity);
        return ambiguity == null ? symbols : throw ambiguity;
    }

    /// <summary>
    /// As <see cref="FindSymbols(string)"/>, but overloads that differ only in ref kinds the request leaves out are all
    /// returned, with the error for them in <paramref name="ambiguity"/>.
    /// </summary>
    internal IReadOnlyList<ISymbol> FindSymbols(string symbol, out McpToolException? ambiguity)
    {
        var query = SignatureQuery.Parse(symbol);

        // A nested type named by its containing types is also a member of them. The member lookup finds it, together with
        // the members of that name in other types.
        var types = query.Select(
            query.IsDocumentationId ? FindTypesOfAnyArity(query.Name) : FindIndexedTypes(query.Name), out ambiguity);
        if (types.Count > 0)
            return types.Cast<ISymbol>().ToList();

        var members = query.Select(FindMembersByName(query), out ambiguity);
        // With its type parameters, "Outer.Box<T>", a nested type is not a member name.
        return members.Count > 0
            ? members
            : query.Select(FindNamedTypes(query, query.Name)).Cast<ISymbol>().ToList();
    }

    public IReadOnlyDictionary<string, List<INamedTypeSymbol>> TypesBySimpleName => _typesBySimpleName;
    public IReadOnlyDictionary<string, List<ISymbol>> MembersBySimpleName => _memberIndexes.Value.MembersBySimpleName;
    public IReadOnlyDictionary<string, List<(ISymbol Symbol, AttributeData Attribute)>> AttributeIndex => _memberIndexes.Value.AttributeIndex;

    /// <summary>
    /// Returns all types that implement the given interface, using pre-built index.
    /// </summary>
    public IReadOnlyList<INamedTypeSymbol> GetInterfaceImplementors(INamedTypeSymbol iface)
    {
        return _interfaceImplementors.TryGetValue(iface, out var list) ? list : [];
    }

    /// <summary>
    /// Returns all types that derive from the given type (directly or transitively), using pre-built index.
    /// </summary>
    public IReadOnlyList<INamedTypeSymbol> GetDerivedTypes(INamedTypeSymbol baseType)
    {
        return _derivedTypes.TryGetValue(baseType, out var list) ? list : [];
    }

    /// <summary>
    /// The types in <see cref="OtherInstances"/> that implement or derive from <paramref name="type"/>. The
    /// listed instance of such a type need not do so.
    /// </summary>
    internal IReadOnlyList<INamedTypeSymbol> GetOtherInstancesBelow(INamedTypeSymbol type)
    {
        var (implementors, derived) = _otherInstanceInheritance.Value;
        return (type.TypeKind == TypeKind.Interface ? implementors : derived).TryGetValue(type, out var list) ? list : [];
    }

    /// <summary>
    /// <paramref name="symbol"/> followed by its instances in the other assemblies of its logical type. A framework
    /// type that type forwarding unites across target frameworks has one instance per assembly (System.IDisposable
    /// in mscorlib, netstandard and System.Runtime); members are mapped to their counterparts by signature. Every
    /// other symbol yields just itself.
    /// </summary>
    /// <remarks>
    /// Roslyn's SymbolFinder matches a symbol only in compilations that can see its assembly: a start symbol from
    /// System.Runtime finds no usage in a net48 project. Tools built on it query every instance and merge the results.
    /// </remarks>
    public IReadOnlyList<ISymbol> GetInstances(ISymbol symbol)
    {
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null
            || !SymbolEqualityComparer.Default.Equals(type, type.OriginalDefinition)
            || !_typeInstances.TryGetValue(type, out var instances))
        {
            return [symbol];
        }

        var assembly = type.ContainingAssembly?.Identity.Name;
        var result = new List<ISymbol>(instances.Length) { symbol };
        foreach (var instance in instances)
        {
            if (string.Equals(instance.ContainingAssembly?.Identity.Name, assembly, StringComparison.Ordinal))
                continue;

            if (symbol is INamedTypeSymbol)
            {
                result.Add(instance);
                continue;
            }

            foreach (var member in instance.GetMembers(symbol.Name))
            {
                if (_symbolComparer.Equals(member, symbol))
                {
                    result.Add(member);
                    break;
                }
            }
        }

        return result;
    }

    /// <summary>
    /// The instances of <paramref name="symbol"/> in the other compilations with its assembly name, i.e. in the other
    /// target frameworks of a multi-targeted project: the type of the same metadata name, or for a file-local type what
    /// <see cref="FileLocalTypeMap"/> matches, or its member of the same name
    /// and signature. They are the same type or member whatever declaration each framework compiles, so a target-specific
    /// file or an <c>#if</c> branch that declares it again still yields its copy. Empty for any other symbol.
    /// </summary>
    internal IReadOnlyList<ISymbol> GetTargetFrameworkCopies(ISymbol symbol)
    {
        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null || symbol.ContainingAssembly is not { } assembly
            || !_compilationAssembliesByName.TryGetValue(assembly.Identity.Name, out var assemblies) || assemblies.Length < 2)
        {
            return [];
        }

        var metadataNames = FullMetadataNames(type.OriginalDefinition);
        var definition = symbol.OriginalDefinition;
        var copies = new List<ISymbol>();
        foreach (var other in assemblies)
        {
            if (SymbolEqualityComparer.Default.Equals(other, assembly) || Find(metadataNames, other.GetTypeByMetadataName) is not { } counterpart)
                continue;

            if (symbol is INamedTypeSymbol)
            {
                copies.Add(counterpart);
                continue;
            }

            foreach (var member in counterpart.GetMembers(symbol.Name))
            {
                if (_symbolComparer.Equals(member, definition))
                    copies.Add(member);
            }
        }

        return copies;
    }

    /// <summary>
    /// The assemblies that contain <paramref name="symbol"/>: its own assembly, followed by the assemblies of the other loaded
    /// compilations with the same assembly name that contain its counterpart. The compilations of a multi-targeted project
    /// share an assembly name, and the type index keeps one instance per name, so a symbol found there stands for its
    /// counterparts in all of them. Types are matched by metadata name, file-local ones as <see cref="FileLocalTypeMap"/> does, members by signature. A symbol without an assembly
    /// yields no assembly.
    /// </summary>
    /// <param name="symbol">The symbol to locate.</param>
    /// <returns>The distinct assemblies containing the symbol or its counterpart, the symbol's own assembly first.</returns>
    internal IReadOnlyList<IAssemblySymbol> GetCompilationAssemblies(ISymbol symbol)
    {
        var assembly = symbol.ContainingAssembly;
        if (assembly is null)
            return [];

        var type = symbol as INamedTypeSymbol ?? symbol.ContainingType;
        if (type is null || !_compilationAssembliesByName.TryGetValue(assembly.Identity.Name, out var candidates))
            return [assembly];

        var metadataNames = FullMetadataNames(type.OriginalDefinition);
        var definition = symbol.OriginalDefinition;
        var result = new List<IAssemblySymbol>(candidates.Length) { assembly };
        foreach (var candidate in candidates)
        {
            if (SymbolEqualityComparer.Default.Equals(candidate, assembly))
                continue;

            var counterpart = Find(metadataNames, candidate.GetTypeByMetadataName);
            if (counterpart is null)
                continue;

            if (symbol is INamedTypeSymbol || CounterpartCandidates(counterpart, symbol).Any(m => _symbolComparer.Equals(m, definition)))
                result.Add(candidate);
        }

        return result;
    }

    /// <summary>
    /// The declarations of <paramref name="member"/> in the loaded project that its assembly is a compiled or retargeted copy
    /// of, one per target framework, or the member itself when a project declares it already or no project does. A declaration
    /// that now has another type is another member: it need not implement what the compiled one does.
    /// </summary>
    internal IReadOnlyList<ISymbol> GetProjectDeclarations(ISymbol member)
    {
        if (GetDeclaringProjectName(member).Length > 0 || member.ContainingType is not { } type)
            return [member];

        // The first assembly is the member's own.
        var declarations = GetCompilationAssemblies(member)
            .Skip(1)
            .SelectMany(a => CounterpartCandidates(FindCounterpart(type.OriginalDefinition, a.GetTypeByMetadataName)!, member))
            .Where(m => _symbolComparer.Equals(m, member.OriginalDefinition)
                && SymbolSignatureComparer.HaveSameType(m, member.OriginalDefinition))
            .ToList();
        return declarations.Count > 0 ? declarations : [member];
    }

    // The members of a type among which the counterpart of a member is. An explicit implementation can have another name
    // there, see SymbolSignatureComparer.
    private static IEnumerable<ISymbol> CounterpartCandidates(INamedTypeSymbol type, ISymbol member)
        => SymbolSignatureComparer.ExplicitlyImplemented(member) is null ? type.GetMembers(member.Name) : type.GetMembers();

    private static string StripArity(string typeName) => ArityPattern().Replace(typeName, "");

    [GeneratedRegex(@"`\d+", RegexOptions.CultureInvariant)]
    private static partial Regex ArityPattern();

    // The name IAssemblySymbol.GetTypeByMetadataName() expects: namespaces joined by '.', nested types by '+', generic
    // types with their arity suffix. Built from the metadata names, as a display string would escape keywords ('@class').
    internal static string FullMetadataName(INamedTypeSymbol type) => FullMetadataName(type, outermostName: null);

    private static string FullMetadataName(INamedTypeSymbol type, string? outermostName)
    {
        var parts = new List<string> { type.MetadataName };
        for (var outer = type.ContainingType; outer is not null; outer = outer.ContainingType)
            parts.Insert(0, outer.MetadataName);
        parts[0] = outermostName ?? parts[0];

        var name = string.Join('+', parts);
        for (var ns = type.ContainingNamespace; !ns.IsGlobalNamespace; ns = ns.ContainingNamespace)
            name = $"{ns.MetadataName}.{name}";
        return name;
    }

    // The full metadata names under which the target frameworks of its project have a type, its own first.
    private string[] FullMetadataNames(INamedTypeSymbol type)
    {
        var outermost = type;
        while (outermost.ContainingType is { } outer)
            outermost = outer;

        // Every type of the index comes here, and nearly all have one name.
        var own = FullMetadataName(type);
        var others = _fileLocalTypes.OtherMetadataNames(outermost);
        return others.Count == 0 ? [own] : [own, .. others.Select(name => FullMetadataName(type, name))];
    }

    /// <summary>
    /// What an assembly or a compilation has of <paramref name="type"/>, given its GetTypeByMetadataName. Another target
    /// framework can have a file-local type under another metadata name, see <see cref="FileLocalTypeMap"/>.
    /// </summary>
    internal INamedTypeSymbol? FindCounterpart(INamedTypeSymbol type, Func<string, INamedTypeSymbol?> getTypeByMetadataName)
        => Find(FullMetadataNames(type), getTypeByMetadataName);

    private static INamedTypeSymbol? Find(string[] metadataNames, Func<string, INamedTypeSymbol?> getTypeByMetadataName)
    {
        foreach (var metadataName in metadataNames)
        {
            if (getTypeByMetadataName(metadataName) is { } type)
                return type;
        }

        return null;
    }

    /// <summary>
    /// The markup file (.razor/.cshtml) a generated document was produced from, or null when the
    /// file is not generator output from markup. Lets results that necessarily point into obj/
    /// name the file the user can actually edit.
    /// </summary>
    public string? GetMarkupSource(string? filePath) =>
        filePath is not null && _generatedToMarkup.TryGetValue(filePath, out var markup) ? markup : null;

    /// <summary>
    /// True when <paramref name="filePath"/> is a regular document of the project whose compilation declares
    /// <paramref name="symbol"/>. Source-generated documents are not: they exist only in the compilation, and the same
    /// generator can give them the same path in every project, even the path of another project's regular document.
    /// </summary>
    public bool IsProjectDocument(ISymbol symbol, string? filePath) =>
        symbol.ContainingAssembly is { } assembly && IsProjectDocument(assembly, filePath);

    /// <summary>As the overload for a symbol, for the project whose compilation has <paramref name="assembly"/>.</summary>
    internal bool IsProjectDocument(IAssemblySymbol assembly, string? filePath) =>
        !string.IsNullOrEmpty(filePath)
        && _documentPathsByAssembly.TryGetValue(assembly, out var documentPaths)
        && documentPaths.Contains(filePath);

    public bool IsGenerated(string? filePath)
    {
        if (string.IsNullOrEmpty(filePath))
            return true;
        if (_generatedFilePaths.Contains(filePath))
            return true;
        return IsGeneratedPath(filePath);
    }

    private static bool IsGeneratedPath(string? path)
    {
        if (string.IsNullOrEmpty(path))
            return true;
        return path.Contains("/obj/", StringComparison.Ordinal)
            || path.Contains("\\obj\\", StringComparison.Ordinal);
    }
}
