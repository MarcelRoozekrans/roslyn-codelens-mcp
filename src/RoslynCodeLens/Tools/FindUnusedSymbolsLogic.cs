using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class FindUnusedSymbolsLogic
{
    public static (IReadOnlyList<UnusedSymbolInfo> Items, IReadOnlyDictionary<string, int> FilteredCounts) Execute(
        LoadedSolution loaded, SymbolResolver resolver, string? project, bool includeInternal)
    {
        var filter = ProjectSelector.Create(loaded.Solution, project);
        var referencedSymbols = CollectReferencedSymbols(loaded, resolver);
        var (items, counts) = FindUnusedTypesWithFilterCounts(
            resolver, referencedSymbols, new SharedDeclarations(FilesOfSeveralCompilations(loaded), resolver), filter, includeInternal);
        return (items, counts);
    }

    private static (List<UnusedSymbolInfo> items, Dictionary<string, int> counts)
        FindUnusedTypesWithFilterCounts(
            SymbolResolver resolver, HashSet<ISymbol> referencedSymbols, SharedDeclarations shared, ProjectSelector filter,
            bool includeInternal)
    {
        var results = new List<UnusedSymbolInfo>();
        var counts = NewCounts();
        var interfaceImplementations = CollectInterfaceImplementations(resolver);

        foreach (var instances in resolver.InstancesIn(filter))
        {
            // The members of an extension block are checked with those of the class around it.
            var representative = instances[0];
            if (representative.IsExtension || !representative.Locations.Any(l => l.IsInSource)) continue;

            // What one of the selected target frameworks makes of a type holds for the type: an entry point or a class
            // with extension methods is no dead code because another framework leaves the method out.
            if (instances.Any(HasEntryPoint)) continue;

            var isExtensionMethodClass = instances.Any(HasExtensionMethods);
            var isTypeUsed = new Lazy<bool>(() => instances.Any(i =>
                IsUsed(i, referencedSymbols, interfaceImplementations, shared)
                || ClassifyWithLocation(i, resolver) != DeadCodeFilters.Reason.None));

            // Each target framework's version of the type is checked, because #if and files of its own can give it
            // other members. The type, a member they share and a reason to leave the type out count once.
            var isTypeReported = false;
            var countedReasons = new HashSet<DeadCodeFilters.Reason>();
            var toWalk = new List<(INamedTypeSymbol Type, string ProjectName, IEnumerable<ISymbol> Members)>();
            var handled = new HandledMembers(resolver);

            foreach (var type in instances)
            {
                if (ShouldSkipType(type, includeInternal)) continue;

                var projectName = resolver.GetProjectName(type);
                var (typeFile, typeLine) = resolver.GetFileAndLine(type);
                var markupSource = resolver.GetMarkupSource(typeFile);

                // Razor infrastructure (_Imports.razor, _ViewImports/_ViewStart.cshtml) compiles to a
                // type nothing ever names, so it looks unused by construction — but deleting the file
                // strips every component's using directives and breaks the build. Reporting it is
                // worse than silent: it is confidently actionable and wrong.
                if (IsMarkupInfrastructure(markupSource))
                    continue;

                // A static class with extension methods is likely DI setup, so neither it nor its own members are reported.
                var (ownMembers, blockMembers) = MembersToCheck(type);
                if (isExtensionMethodClass && blockMembers.Count == 0) continue;

                var typeReason = ClassifyWithLocation(type, resolver);
                if (typeReason != DeadCodeFilters.Reason.None)
                {
                    // The reason holds for its members, which are not counted themselves.
                    CountOnce(typeReason);
                    foreach (var member in ownMembers.Concat(blockMembers))
                        handled.Add(type, member);
                    continue;
                }

                if (!isExtensionMethodClass && !isTypeUsed.Value)
                {
                    // BenchmarkDotNet discovers a benchmark class by reflection. Count it as filtered,
                    // then still walk its members so a dead helper inside it is reported.
                    if (!DeadCodeFilters.IsBenchmarkType(type))
                    {
                        if (!isTypeReported)
                        {
                            results.Add(new UnusedSymbolInfo(
                                type.ToDisplayString(), type.TypeKind.ToString(),
                                typeFile, typeLine, projectName, resolver.IsGenerated(typeFile),
                                markupSource));
                        }
                        isTypeReported = true;
                        continue;
                    }

                    CountOnce(DeadCodeFilters.Reason.Benchmark);
                }

                toWalk.Add((type, projectName, isExtensionMethodClass ? blockMembers : ownMembers.Concat(blockMembers)));
            }

            // Every framework's filtered members first: a member that one of them filters is not reported for another.
            foreach (var (type, _, members) in toWalk)
                CountFilteredMembers(type, members, interfaceImplementations, includeInternal, resolver, handled, counts);
            foreach (var (type, projectName, members) in toWalk)
            {
                CollectUnusedMembers(
                    type, members, referencedSymbols, interfaceImplementations, shared, includeInternal, projectName,
                    resolver, handled, results);
            }

            void CountOnce(DeadCodeFilters.Reason reason)
            {
                if (countedReasons.Add(reason))
                    counts[KeyFor(reason)]++;
            }
        }

        return (results, counts);
    }

    private static bool HasEntryPoint(INamedTypeSymbol type) => type.GetMembers("Main").Length > 0;

    private static bool HasExtensionMethods(INamedTypeSymbol type) =>
        type.IsStatic && MembersToCheck(type).Own.Any(m => m is IMethodSymbol { IsExtensionMethod: true });

    /// <summary>
    /// The members of <paramref name="type"/> itself, and those of its extension blocks. A block has no name to report,
    /// and the class also has a static method for each member of its blocks. Those stand for the members the user wrote,
    /// so the members of the blocks are checked instead.
    /// </summary>
    private static (List<ISymbol> Own, List<ISymbol> Blocks) MembersToCheck(INamedTypeSymbol type)
    {
        var blockMembers = type.GetTypeMembers().Where(t => t.IsExtension).SelectMany(t => t.GetMembers()).ToList();
        var blockImplementations = blockMembers.SelectMany(ExtensionImplementations).ToHashSet<ISymbol>(SymbolEqualityComparer.Default);
        return (type.GetMembers().Where(m => !blockImplementations.Contains(m)).ToList(), blockMembers);
    }

    /// <summary>
    /// The members of one type that are reported or counted, each with the target framework's instance of the type that
    /// they were found on. A member of another instance is the same one when it has the same signature, though each
    /// framework may declare it in a file of its own, or when it is the same declaration, though <c>#if</c> may give it
    /// another signature. Two members of one instance are never the same one, though the comparer takes the members of
    /// two extension blocks for it.
    /// </summary>
    private sealed class HandledMembers(SymbolResolver resolver)
    {
        private readonly Dictionary<ISymbol, HashSet<INamedTypeSymbol>> _bySignature = new(new StaticAwareComparer(resolver.SymbolComparer));
        private readonly Dictionary<(string File, int Start), HashSet<INamedTypeSymbol>> _byDeclaration = [];

        public bool IsHandledForAnother(INamedTypeSymbol instance, ISymbol member)
        {
            return (_bySignature.TryGetValue(member, out var instances) && HasAnother(instances))
                || Declarations(member).Any(d => _byDeclaration.TryGetValue(d, out var declaring) && HasAnother(declaring));

            bool HasAnother(HashSet<INamedTypeSymbol> found) => found.Count > 1 || !found.Contains(instance);
        }

        public void Add(INamedTypeSymbol instance, ISymbol member)
        {
            AddTo(_bySignature, member);
            foreach (var declaration in Declarations(member))
                AddTo(_byDeclaration, declaration);

            void AddTo<TKey>(Dictionary<TKey, HashSet<INamedTypeSymbol>> index, TKey key) where TKey : notnull
            {
                if (!index.TryGetValue(key, out var instances))
                    index[key] = instances = new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default);
                instances.Add(instance);
            }
        }

        private static IEnumerable<(string File, int Start)> Declarations(ISymbol member)
            => member.Locations
                .Where(l => !string.IsNullOrEmpty(l.SourceTree?.FilePath))
                .Select(l => (l.SourceTree!.FilePath, l.SourceSpan.Start));
    }

    private static void CountFilteredMembers(
        INamedTypeSymbol type, IEnumerable<ISymbol> members, HashSet<ISymbol> interfaceImplementations, bool includeInternal,
        SymbolResolver resolver, HandledMembers handled, Dictionary<string, int> counts)
    {
        foreach (var member in members)
        {
            if (ShouldSkipMember(member, includeInternal, interfaceImplementations)) continue;

            var reason = ClassifyWithLocation(member, resolver);
            if (reason == DeadCodeFilters.Reason.None) continue;

            if (!handled.IsHandledForAnother(type, member))
                counts[KeyFor(reason)]++;
            handled.Add(type, member);
        }
    }

    private static void CollectUnusedMembers(
        INamedTypeSymbol type, IEnumerable<ISymbol> members, HashSet<ISymbol> referencedSymbols,
        HashSet<ISymbol> interfaceImplementations, SharedDeclarations shared, bool includeInternal, string projectName,
        SymbolResolver resolver, HandledMembers handled, List<UnusedSymbolInfo> results)
    {
        foreach (var member in members)
        {
            if (ShouldSkipMember(member, includeInternal, interfaceImplementations)
                || ClassifyWithLocation(member, resolver) != DeadCodeFilters.Reason.None)
            {
                continue;
            }

            if (handled.IsHandledForAnother(type, member))
            {
                // A third framework can share the declaration with this one only.
                handled.Add(type, member);
                continue;
            }

            if (!IsUsed(member, referencedSymbols, interfaceImplementations, shared))
            {
                handled.Add(type, member);
                var (file, line) = resolver.GetFileAndLine(member);
                var kind = member switch
                {
                    IMethodSymbol => "Method",
                    IPropertySymbol => "Property",
                    IFieldSymbol => "Field",
                    IEventSymbol => "Event",
                    _ => member.Kind.ToString(),
                };
                var memberSymbol = $"{type.ToDisplayString()}.{member.Name}";
                results.Add(new UnusedSymbolInfo(
                    memberSymbol, kind, file, line, projectName, resolver.IsGenerated(file),
                    resolver.GetMarkupSource(file)));
            }
        }
    }

    /// <summary>
    /// True when <paramref name="symbol"/> is referenced, or another instance of its declaration is used. A file that
    /// several projects compile, such as a linked file, declares its types and members once per compilation, and a
    /// reference binds to the instance of its own compilation. The declaration is unused only when no instance of it is
    /// used: referenced, an interface implementation, or filtered by <see cref="DeadCodeFilters.Classify"/>, which the
    /// symbol itself was checked for before. An interface or attribute that only one project adds, through a derived
    /// type or a partial part of its own, makes its instance used.
    /// Instances are matched by their declaration, not their name, so <c>#if</c> can give them different namespaces; two
    /// projects that generate a document with the same path share nothing. They are looked up only for a symbol declared
    /// in a file that several compilations have.
    /// </summary>
    private static bool IsUsed(
        ISymbol symbol, HashSet<ISymbol> referencedSymbols, HashSet<ISymbol> interfaceImplementations,
        SharedDeclarations shared)
    {
        if (IsReferenced(symbol))
            return true;

        return shared.InstancesOf(symbol).Any(instance =>
            IsReferenced(instance)
            || interfaceImplementations.Contains(instance)
            || DeadCodeFilters.Classify(instance) != DeadCodeFilters.Reason.None);

        // A member of an extension block is looked up by its static methods, which code can also call directly.
        bool IsReferenced(ISymbol instance) =>
            ExtensionImplementations(instance).DefaultIfEmpty(instance).Any(referencedSymbols.Contains);
    }

    /// <summary>
    /// The paths of the syntax trees that more than one compilation has: files linked into several projects, the files
    /// of a project with several target frameworks, and generated documents that several projects give the same path.
    /// </summary>
    private static HashSet<string> FilesOfSeveralCompilations(LoadedSolution loaded)
    {
        var seen = new HashSet<string>(SolutionLoader.PathComparer);
        var shared = new HashSet<string>(SolutionLoader.PathComparer);
        foreach (var compilation in loaded.Compilations.Values)
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                if (!string.IsNullOrEmpty(tree.FilePath) && !seen.Add(tree.FilePath))
                    shared.Add(tree.FilePath);
            }
        }
        return shared;
    }

    /// <summary>
    /// The declarations of the files several compilations have, and the instances of each across them. One run shares
    /// the index, so the candidates of a name are built once however many declarations have that name.
    /// </summary>
    private sealed class SharedDeclarations(HashSet<string> files, SymbolResolver resolver)
    {
        private readonly LogicalMemberGroups.LinkedInstanceIndex _instances = new(resolver);

        /// <summary>
        /// The instances of <paramref name="symbol"/>'s declaration, none for a symbol outside the shared files. The index
        /// also matches members of two target frameworks by signature, which leaves out IsStatic: a static and an instance
        /// member are the same one only when they are one declaration, with <c>static</c> itself under <c>#if</c>.
        /// </summary>
        public IEnumerable<ISymbol> InstancesOf(ISymbol symbol)
            => symbol.DeclaringSyntaxReferences.Any(r => files.Contains(r.SyntaxTree.FilePath))
                ? _instances.Instances(symbol).Where(i => i.IsStatic == symbol.IsStatic || _instances.ShareADeclaration(i, symbol))
                : [];
    }

    private static Dictionary<string, int> NewCounts() => new(StringComparer.Ordinal)
    {
        ["testMethod"] = 0,
        ["testContainer"] = 0,
        ["mcpTool"] = 0,
        ["generated"] = 0,
        ["composition"] = 0,
        ["interop"] = 0,
        ["benchmark"] = 0,
    };

    private static string KeyFor(DeadCodeFilters.Reason reason) => reason switch
    {
        DeadCodeFilters.Reason.TestMethod => "testMethod",
        DeadCodeFilters.Reason.TestContainer => "testContainer",
        DeadCodeFilters.Reason.McpTool => "mcpTool",
        DeadCodeFilters.Reason.Generated => "generated",
        DeadCodeFilters.Reason.Composition => "composition",
        DeadCodeFilters.Reason.Interop => "interop",
        DeadCodeFilters.Reason.Benchmark => "benchmark",
        _ => throw new ArgumentOutOfRangeException(nameof(reason)),
    };

    /// <summary>
    /// Collects every symbol referenced anywhere in the solution.
    ///
    /// A generated document routinely references the very symbols it declares — the Razor
    /// generator emits a component's render tree into the same file that declares the component —
    /// and counting that as usage makes a component with no real consumers look used. That is why
    /// unused-component detection was previously arbitrary: MainLayout had zero references yet
    /// went unreported, while _Imports, whose generated file happens not to name it, was reported.
    /// Self-references inside a generated file are therefore not counted.
    ///
    /// The check is per symbol, not per file: a member declared in hand-written code-behind and
    /// genuinely called by the generated render tree stays used.
    ///
    /// Scoped to generated files on purpose. A component whose hand-written code-behind touches
    /// its own members still counts as used, because that is how this tool treats every
    /// hand-written type — suppressing self-reference there would change dead-code semantics for
    /// all C#, not just Razor, which is a far wider change than this fix warrants.
    /// </summary>
    private static HashSet<ISymbol> CollectReferencedSymbols(LoadedSolution loaded, SymbolResolver resolver)
    {
        var referencedSymbols = new HashSet<ISymbol>(new StaticAwareComparer(resolver.SymbolComparer));
        var implicitSymbols = new List<ISymbol>();

        // Shared by every compilation, so a base type they share is read once.
        var sourceMembers = new DeadCodeFilters.SourceMembers();

        foreach (var (_, compilation) in loaded.Compilations)
        {
            foreach (var syntaxTree in compilation.SyntaxTrees)
            {
                var semanticModel = compilation.GetSemanticModel(syntaxTree);
                var root = syntaxTree.GetRoot();
                var treePath = syntaxTree.FilePath;
                var suppressSelfReferences = resolver.IsGenerated(treePath);

                foreach (var node in root.DescendantNodes())
                {
                    ISymbol? symbol = node switch
                    {
                        IdentifierNameSyntax identifier => semanticModel.GetSymbolInfo(identifier).Symbol,
                        GenericNameSyntax genericName => semanticModel.GetSymbolInfo(genericName).Symbol,
                        ObjectCreationExpressionSyntax creation => semanticModel.GetSymbolInfo(creation).Symbol,
                        _ => null
                    };
                    ImplicitUsageCollector.Collect(node, semanticModel, implicitSymbols);

                    if (symbol != null)
                    {
                        AddReference(symbol, referencedSymbols, suppressSelfReferences, treePath);
                        continue;
                    }

                    // nameof(Method) names a method group, which binds to no single symbol: the
                    // method, or every overload, is only among the candidates. Count them all.
                    if (node is SimpleNameSyntax name)
                    {
                        var info = semanticModel.GetSymbolInfo(name);
                        if (info.CandidateReason == CandidateReason.MemberGroup)
                        {
                            foreach (var candidate in info.CandidateSymbols)
                                AddReference(candidate, referencedSymbols, suppressSelfReferences, treePath);
                        }
                    }
                }

                // A construct over a generic type binds the constructed member, such as
                // Resource<int>.DisposeAsync(int). SymbolComparer ignores the containing type's
                // type arguments, so that member would also match an unrelated overload
                // Resource<T>.DisposeAsync(int). The members checked are declarations, so the
                // original definition alone is recorded.
                foreach (var implicitSymbol in implicitSymbols)
                    AddReference(implicitSymbol.OriginalDefinition, referencedSymbols, suppressSelfReferences, treePath);
                implicitSymbols.Clear();
            }

            // BenchmarkDotNet reads the members that [ArgumentsSource] and [ParamsSource] name by
            // reflection, in the concrete benchmark type, and TUnit calls the member that
            // [MethodDataSource] names, so they count as referenced.
            foreach (var type in SymbolResolver.GetAllTypes(compilation.Assembly.GlobalNamespace))
                sourceMembers.AddSourceMembers(type, referencedSymbols);
        }

        AddOverriddenMembers(referencedSymbols);
        return referencedSymbols;
    }

    /// <summary>
    /// Counts the members that each referenced override overrides, up the chain. A call on a receiver whose type
    /// declares an override binds to the override, which <see cref="ShouldSkipMember"/> never reports for a method or a
    /// property, so the abstract or virtual member it overrides would look unreferenced: yet the call goes through it,
    /// and deleting it breaks every override with CS0115. A member hidden with <c>new</c> overrides nothing and adds
    /// nothing.
    /// </summary>
    private static void AddOverriddenMembers(HashSet<ISymbol> referencedSymbols)
    {
        foreach (var symbol in referencedSymbols.ToList())
        {
            // The chain is walked from definitions: Roslyn gives a constructed generic method, such as Create<int>(),
            // no overridden method, and the set may hold only that one. An overridden member can still be constructed,
            // such as Rule<string>.Pick(string) for a class that closes Rule<T>. Only its definition is added, as for
            // the members bound implicitly above: SymbolComparer ignores the containing type's type arguments.
            for (var overridden = OverriddenMember(symbol.OriginalDefinition);
                 overridden != null;
                 overridden = OverriddenMember(overridden.OriginalDefinition))
            {
                referencedSymbols.Add(overridden.OriginalDefinition);
            }
        }
    }

    private static ISymbol? OverriddenMember(ISymbol symbol) => symbol switch
    {
        IMethodSymbol method => method.OverriddenMethod,
        IPropertySymbol property => property.OverriddenProperty,
        IEventSymbol @event => @event.OverriddenEvent,
        _ => null,
    };

    /// <summary>
    /// Counts <paramref name="symbol"/> and its containing type as referenced, except a
    /// self-reference inside a generated file (see <see cref="CollectReferencedSymbols"/>). A member of an extension
    /// block also counts its static method, and with it the class around the block.
    /// </summary>
    private static void AddReference(
        ISymbol symbol, HashSet<ISymbol> referencedSymbols, bool suppressSelfReferences, string treePath)
    {
        if (!(suppressSelfReferences && DeclaredInFile(symbol, treePath)))
        {
            referencedSymbols.Add(symbol);
            if (symbol.OriginalDefinition != null)
                referencedSymbols.Add(symbol.OriginalDefinition);
        }

        foreach (var implementation in ExtensionImplementations(symbol))
            AddReference(implementation, referencedSymbols, suppressSelfReferences, treePath);

        if (symbol.ContainingType != null
            && !(suppressSelfReferences && DeclaredInFile(symbol.ContainingType, treePath)))
        {
            referencedSymbols.Add(symbol.ContainingType);
            if (symbol.ContainingType.OriginalDefinition != null)
                referencedSymbols.Add(symbol.ContainingType.OriginalDefinition);
        }
    }

    /// <summary>
    /// The static methods that the class around an extension block has for <paramref name="member"/> of the block: one
    /// for a method or an operator, one per accessor for a property. Empty for any other symbol. Their signature
    /// includes the receiver, and code can also call them directly.
    /// </summary>
    private static IEnumerable<ISymbol> ExtensionImplementations(ISymbol member)
    {
        if (member.ContainingType is not { IsExtension: true })
            return [];

        IEnumerable<IMethodSymbol?> methods = member.OriginalDefinition switch
        {
            IMethodSymbol method => [method],
            IPropertySymbol property => [property.GetMethod, property.SetMethod],
            _ => [],
        };
        return methods.Select(m => m?.AssociatedExtensionImplementation).OfType<ISymbol>();
    }

    /// <summary>True when one of the symbol's own declarations lives in <paramref name="path"/>.</summary>
    private static bool DeclaredInFile(ISymbol symbol, string? path)
    {
        if (string.IsNullOrEmpty(path))
            return false;

        foreach (var location in symbol.Locations)
        {
            if (location.IsInSource &&
                string.Equals(location.SourceTree?.FilePath, path, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// <see cref="DeadCodeFilters.Classify"/>, which reads attributes, and otherwise
    /// <see cref="DeadCodeFilters.Reason.Generated"/> when the symbol is declared only in generator output that no
    /// markup file produced. Nobody can delete such a declaration, and a generator often uses it only from its own
    /// output, which <see cref="CollectReferencedSymbols"/> does not count.
    /// </summary>
    private static DeadCodeFilters.Reason ClassifyWithLocation(ISymbol symbol, SymbolResolver resolver)
    {
        var reason = DeadCodeFilters.Classify(symbol);
        return reason == DeadCodeFilters.Reason.None && IsDeclaredOnlyInGeneratorOutput(symbol, resolver)
            ? DeadCodeFilters.Reason.Generated
            : reason;
    }

    /// <summary>
    /// True when every declaration of <paramref name="symbol"/>, the implementation part of a partial member included,
    /// is in a syntax tree of its compilation that is not one of its project's documents: the workspace adds a tree
    /// for each document, so any other tree is a source generator's output. A tree without a path can't be told apart
    /// from a document, and the Razor generator's output for a .razor or .cshtml file comes from markup the user
    /// wrote: both are declined. The Razor output is declined as a whole file, so a component, a view and any helper
    /// the generator writes beside them are still checked.
    /// </summary>
    private static bool IsDeclaredOnlyInGeneratorOutput(ISymbol symbol, SymbolResolver resolver)
    {
        var implementation = symbol switch
        {
            IMethodSymbol method => method.PartialImplementationPart,
            IPropertySymbol property => (ISymbol?)property.PartialImplementationPart,
            IEventSymbol @event => @event.PartialImplementationPart,
            _ => null,
        };

        var declared = false;
        foreach (var location in symbol.Locations.Concat(implementation?.Locations ?? []))
        {
            var path = location.SourceTree?.FilePath;

            // IsProjectDocument knows the documents of every compilation's assembly and of the retargeted views of
            // them, which is every assembly a source symbol of the solution can belong to.
            if (string.IsNullOrEmpty(path) || resolver.IsProjectDocument(symbol, path) || IsMarkupOutput(path))
                return false;
            declared = true;
        }

        return declared;
    }

    // The Razor generator names its output for a markup file after the file, Counter_razor.g.cs, and from the .NET 11
    // SDK on adds Counter_razor.decl.g.cs. The .NET 10 SDK joins the file's folders into that name,
    // Components_Counter_razor.g.cs, which the markup map does not match, so the name is tested here, not the map.
    private static readonly string[] MarkupOutputSuffixes =
        ["_razor.g.cs", "_razor.decl.g.cs", "_cshtml.g.cs", "_cshtml.decl.g.cs"];

    private static bool IsMarkupOutput(string path) =>
        MarkupOutputSuffixes.Any(s => path.EndsWith(s, StringComparison.OrdinalIgnoreCase));

    private static readonly string[] MarkupInfrastructureNames =
        ["_Imports.razor", "_ViewImports.cshtml", "_ViewStart.cshtml"];

    private static bool IsMarkupInfrastructure(string? markupPath) =>
        markupPath is not null &&
        MarkupInfrastructureNames.Any(n => Path.GetFileName(markupPath).Equals(n, StringComparison.OrdinalIgnoreCase));

    private static bool ShouldSkipType(INamedTypeSymbol type, bool includeInternal)
    {
        // Skip private or protected
        if (type.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
            return true;

        // Skip internal unless includeInternal
        if (!includeInternal && type.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal)
            return true;

        // Skip interfaces
        if (type.TypeKind == TypeKind.Interface)
            return true;

        return false;
    }

    private static bool ShouldSkipMember(
        ISymbol member, bool includeInternal, HashSet<ISymbol> interfaceImplementations)
    {
        // Skip implicitly declared
        if (member.IsImplicitlyDeclared)
            return true;

        // Skip private or protected
        if (member.DeclaredAccessibility is Accessibility.Private or Accessibility.Protected or Accessibility.ProtectedAndInternal)
            return true;

        // Skip internal unless includeInternal
        if (!includeInternal && member.DeclaredAccessibility is Accessibility.Internal or Accessibility.ProtectedOrInternal)
            return true;

        // Skip non-ordinary methods (property accessors, event accessors, constructors, etc.)
        if (member is IMethodSymbol method)
        {
            if (method.MethodKind != MethodKind.Ordinary)
                return true;

            // Skip override methods
            if (method.IsOverride)
                return true;
        }

        // Skip override properties
        if (member is IPropertySymbol { IsOverride: true })
            return true;

        // Skip implicit interface implementations: call sites bind to the interface member, so the
        // implementation itself is never referenced. Explicit implementations are private and skipped above.
        if (interfaceImplementations.Contains(member))
            return true;

        // A nested type is checked, reported and counted on its own by the type loop, which covers
        // nested types at every depth. Walking it again as a member would report an unused one a
        // second time, with kind NamedType, and count a filtered one twice.
        if (member is INamedTypeSymbol)
            return true;

        return false;
    }

    /// <summary>
    /// Every member that implements an interface member for some type declared in source.
    /// FindImplementationForInterfaceMember takes the interface member, not the implementing one,
    /// so the set is built from the interface side. It spans all source types, because a public
    /// member of a base type can implement an interface that only a derived type declares, possibly
    /// in another project.
    /// </summary>
    private static HashSet<ISymbol> CollectInterfaceImplementations(SymbolResolver resolver)
    {
        var implementations = new HashSet<ISymbol>(new StaticAwareComparer(resolver.SymbolComparer));

        // Every instance: a target framework can add an interface to a type under #if, and AllTypes lists the type as
        // another framework compiles it.
        foreach (var type in resolver.AllTypes.SelectMany(resolver.GetAllInstances))
        {
            // AllTypes includes referenced assemblies; their implementations are never reported.
            if (type.DeclaringSyntaxReferences.IsEmpty)
                continue;

            foreach (var iface in type.AllInterfaces)
            {
                foreach (var interfaceMember in iface.GetMembers())
                {
                    // Null for interface members nothing implements, such as static members.
                    if (type.FindImplementationForInterfaceMember(interfaceMember) is not { } impl)
                        continue;

                    // A base type's member seen through Derived : Base<int> is the constructed member. Only its
                    // definition is added: the members checked are declarations, and SymbolComparer ignores the
                    // containing type's type arguments, so the constructed Base<int>.Run(int) would also match an
                    // unrelated overload Base<T>.Run(int).
                    implementations.Add(impl.OriginalDefinition);
                }
            }
        }

        return implementations;
    }
}
