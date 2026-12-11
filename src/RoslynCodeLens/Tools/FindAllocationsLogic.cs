using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

public static class FindAllocationsLogic
{
    private const int SnippetMaxLength = 80;

    private static readonly SymbolDisplayFormat SignatureFormat = SymbolDisplayFormat.FullyQualifiedFormat
        .WithMemberOptions(
            SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeExplicitInterface
            | SymbolDisplayMemberOptions.IncludeRef)
        .WithParameterOptions(SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut)
        .WithGenericsOptions(SymbolDisplayGenericsOptions.IncludeTypeParameters);

    // Parameter types carry their namespaces, so that Run(A.Foo) and Run(B.Foo) keep their own labels.
    private static readonly SymbolDisplayFormat MethodDisplayFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.IncludeTypeParameters,
        memberOptions: SymbolDisplayMemberOptions.IncludeContainingType
            | SymbolDisplayMemberOptions.IncludeParameters
            | SymbolDisplayMemberOptions.IncludeExplicitInterface,
        // ref, out, in and params tell apart overloads that differ only in how a parameter is passed.
        parameterOptions: SymbolDisplayParameterOptions.IncludeType | SymbolDisplayParameterOptions.IncludeParamsRefOut,
        miscellaneousOptions: SymbolDisplayMiscellaneousOptions.UseSpecialTypes);

    private static readonly SymbolDisplayFormat ScopeTypeFormat = new(
        typeQualificationStyle: SymbolDisplayTypeQualificationStyle.NameAndContainingTypesAndNamespaces,
        genericsOptions: SymbolDisplayGenericsOptions.None);

    /// <summary>
    /// Returns null when <see cref="FindAllocationsOptions.Symbol"/> names no method or property.
    /// </summary>
    public static FindAllocationsResult? Execute(
        LoadedSolution loaded,
        SymbolResolver resolver,
        FindAllocationsOptions options,
        CancellationToken cancellationToken = default)
    {
        Validate(options);

        var index = new CompilationIndex(loaded);
        List<MethodRef> roots;
        if (options.Symbol is not null)
        {
            roots = SymbolRoots(resolver, index, options.Symbol);
            if (roots.Count == 0)
                return null;
        }
        else
        {
            roots = DeclaredRoots(loaded, index, options, cancellationToken);
        }

        var walk = new Walk(index, options, cancellationToken);
        walk.Run(roots);

        return BuildResult(roots, walk, resolver, index, options);
    }

    private static void Validate(FindAllocationsOptions options)
    {
        if (options.Symbol is not null && (options.Scope is not null || options.HotPathAttribute is not null))
            throw new McpToolException(ToolErrorCode.InvalidArgument, "Pass either 'symbol', or 'scope' and/or 'hotPathAttribute', not both.");
        if (options.Symbol is null && options.Scope is null && options.HotPathAttribute is null)
            throw new McpToolException(ToolErrorCode.InvalidArgument, "Pass 'symbol', 'scope' or 'hotPathAttribute'.");
        if (options.Scope is not null && !IsFileGlob(options.Scope) && !ScopePattern.IsValid(options.Scope))
            throw new McpToolException(ToolErrorCode.InvalidArgument,
                $"Invalid scope '{options.Scope}'. Use a namespace or type ('Demo.Cache', 'Demo.Cache.*', '*') or a file glob ('src/Cache/**/*.cs').");
        if (options.MaxDepth < 0 || options.MaxMethods < 1)
            throw new McpToolException(ToolErrorCode.InvalidArgument, "'maxDepth' must be 0 or more and 'maxMethods' 1 or more.");
    }

    // ---------------- roots ----------------

    private static List<MethodRef> SymbolRoots(SymbolResolver resolver, CompilationIndex index, string symbol)
    {
        var declared = new List<ISymbol>(resolver.FindMethods(symbol));
        if (declared.Count == 0)
        {
            var dot = symbol.LastIndexOf('.');
            if (dot > 0)
            {
                foreach (var type in resolver.FindNamedTypes(symbol[..dot]))
                    declared.AddRange(type.GetMembers(symbol[(dot + 1)..]).OfType<IPropertySymbol>());
            }
        }

        // Each declaration is resolved again in every compilation that holds its file, so each target framework of a
        // multi-targeted project is walked with its own preprocessor symbols. The resolver keeps one type per assembly
        // name, and each target framework parses a file into its own tree, so another target's member is found by its
        // documentation id, through the files of its containing type that the target also compiles: the target may
        // declare or implement the member in a file of its own, as for platform files.
        var roots = new List<MethodRef>();
        foreach (var declaredMember in declared)
        {
            var member = ImplementationPart(declaredMember);
            // A member without a documentation id is found in no other parse.
            var id = DocumentationCommentId.CreateDeclarationId(declaredMember) ?? string.Empty;
            foreach (var reference in member.DeclaringSyntaxReferences)
            {
                foreach (var compilation in index.CompilationsOf(reference.SyntaxTree))
                    AddRoot(roots, compilation.GetSemanticModel(reference.SyntaxTree).GetDeclaredSymbol(reference.GetSyntax()), compilation);
            }

            foreach (var typeReference in declaredMember.ContainingType.DeclaringSyntaxReferences)
            {
                foreach (var (compilation, tree) in index.OtherParsesOf(typeReference.SyntaxTree))
                {
                    foreach (var candidate in DocumentationCommentId.GetSymbolsForDeclarationId(id, compilation))
                    {
                        if (candidate.ContainingType.DeclaringSyntaxReferences.Any(r => r.SyntaxTree == tree))
                            AddRoot(roots, ImplementationPart(candidate), compilation);
                    }
                }
            }
        }

        return Distinct(roots);
    }

    /// <summary>A partial member's definition has no body; the implementation part is the one that runs.</summary>
    private static ISymbol ImplementationPart(ISymbol member) => member switch
    {
        IMethodSymbol method => method.PartialImplementationPart ?? method,
        IPropertySymbol property => property.PartialImplementationPart ?? property,
        _ => member,
    };

    private static void AddRoot(List<MethodRef> roots, ISymbol? member, Compilation compilation)
    {
        switch (member)
        {
            case IMethodSymbol method:
                roots.Add(new MethodRef(method, compilation));
                break;
            case IPropertySymbol property:
                AddAccessors(roots, property, compilation);
                break;
        }
    }

    private static List<MethodRef> DeclaredRoots(
        LoadedSolution loaded, CompilationIndex index, FindAllocationsOptions options, CancellationToken cancellationToken)
    {
        Regex? glob = null;
        string? solutionDirectory = null;
        if (options.Scope is not null && IsFileGlob(options.Scope))
        {
            glob = GlobToRegex(options.Scope);
            solutionDirectory = Path.GetDirectoryName(loaded.Solution.FilePath);
        }

        var roots = new List<MethodRef>();
        foreach (var (_, compilation) in loaded.Compilations)
        {
            foreach (var tree in compilation.SyntaxTrees)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (GeneratedCodeDetector.IsGenerated(tree))
                    continue;
                if (glob is not null && !MatchesGlob(glob, tree.FilePath, solutionDirectory))
                    continue;

                var model = compilation.GetSemanticModel(tree);
                foreach (var node in tree.GetRoot(cancellationToken).DescendantNodes())
                {
                    switch (node)
                    {
                        case BaseMethodDeclarationSyntax or AccessorDeclarationSyntax
                            when model.GetDeclaredSymbol(node, cancellationToken) is IMethodSymbol method:
                            AddDeclaredRoot(roots, method, compilation, options, glob is null);
                            break;
                        case BasePropertyDeclarationSyntax { AccessorList: null }
                            when model.GetDeclaredSymbol(node, cancellationToken) is IPropertySymbol { GetMethod: { } getter }:
                            AddDeclaredRoot(roots, getter, compilation, options, glob is null);
                            break;
                        case TypeDeclarationSyntax { ParameterList: not null }
                            when model.GetDeclaredSymbol(node, cancellationToken) is INamedTypeSymbol type:
                            foreach (var constructor in type.InstanceConstructors)
                            {
                                if (constructor.DeclaringSyntaxReferences.Any(r => r.GetSyntax(cancellationToken) == node))
                                    AddDeclaredRoot(roots, constructor, compilation, options, glob is null);
                            }

                            break;
                    }
                }
            }
        }

        return Distinct(roots);
    }

    private static void AddDeclaredRoot(
        List<MethodRef> roots, IMethodSymbol method, Compilation compilation, FindAllocationsOptions options, bool matchScopeByName)
    {
        if (method.IsAbstract || method.IsExtern || (method.IsPartialDefinition && method.PartialImplementationPart is not null))
            return;
        if (matchScopeByName && options.Scope is not null && !MatchesScope(method, options.Scope))
            return;
        if (options.HotPathAttribute is not null && !IsMarked(method, options.HotPathAttribute))
            return;
        roots.Add(new MethodRef(method, compilation));
    }

    private static void AddAccessors(List<MethodRef> roots, IPropertySymbol property, Compilation compilation)
    {
        if (property.GetMethod is { } getter)
            roots.Add(new MethodRef(getter, compilation));
        if (property.SetMethod is { } setter)
            roots.Add(new MethodRef(setter, compilation));
    }

    private static bool MatchesScope(IMethodSymbol method, string scope)
    {
        var ns = method.ContainingNamespace is { IsGlobalNamespace: false } containing ? containing.ToDisplayString() : string.Empty;
        return ScopePattern.Matches(scope, ns)
               || method.ContainingType is { } type && ScopePattern.Matches(scope, type.ToDisplayString(ScopeTypeFormat));
    }

    /// <summary>
    /// The method, or the property or event it is an accessor of, carries an attribute whose class or one of its base
    /// classes has the given name: short, with or without "Attribute", or namespace-qualified.
    /// </summary>
    private static bool IsMarked(IMethodSymbol method, string attributeName)
    {
        var attributes = method.GetAttributes().AsEnumerable();
        if (method.AssociatedSymbol is { } associated)
            attributes = attributes.Concat(associated.GetAttributes());

        foreach (var attribute in attributes)
        {
            for (var type = attribute.AttributeClass; type is not null; type = type.BaseType)
            {
                if (NameMatches(type, attributeName))
                    return true;
            }
        }

        return false;
    }

    private static bool NameMatches(INamedTypeSymbol type, string name)
    {
        var full = type.ToDisplayString(ScopeTypeFormat);
        return string.Equals(type.Name, name, StringComparison.Ordinal)
               || string.Equals(type.Name, name + "Attribute", StringComparison.Ordinal)
               || string.Equals(full, name, StringComparison.Ordinal)
               || string.Equals(full, name + "Attribute", StringComparison.Ordinal);
    }

    private static bool IsFileGlob(string scope)
        => scope.Contains('/', StringComparison.Ordinal)
           || scope.Contains('\\', StringComparison.Ordinal)
           || scope.EndsWith(".cs", StringComparison.OrdinalIgnoreCase);

    private static Regex GlobToRegex(string glob)
    {
        var pattern = new StringBuilder("^");
        var normalized = glob.Replace('\\', '/');
        for (var i = 0; i < normalized.Length; i++)
        {
            var c = normalized[i];
            if (c == '*' && i + 1 < normalized.Length && normalized[i + 1] == '*')
            {
                var slash = i + 2 < normalized.Length && normalized[i + 2] == '/';
                pattern.Append(slash ? "(?:.*/)?" : ".*");
                i += slash ? 2 : 1;
            }
            else if (c == '*')
            {
                pattern.Append("[^/]*");
            }
            else if (c == '?')
            {
                pattern.Append("[^/]");
            }
            else
            {
                pattern.Append(Regex.Escape(c.ToString()));
            }
        }

        pattern.Append('$');
        var regexOptions = RegexOptions.CultureInvariant;
        if (OperatingSystem.IsWindows())
            regexOptions |= RegexOptions.IgnoreCase;
        return new Regex(pattern.ToString(), regexOptions, TimeSpan.FromSeconds(1));
    }

    /// <summary>Matched against the path relative to the solution folder, and against the full path.</summary>
    private static bool MatchesGlob(Regex glob, string filePath, string? solutionDirectory)
    {
        var full = filePath.Replace('\\', '/');
        if (glob.IsMatch(full))
            return true;
        if (solutionDirectory is null)
            return false;
        var relative = Path.GetRelativePath(solutionDirectory, filePath).Replace('\\', '/');
        return glob.IsMatch(relative);
    }

    private static List<MethodRef> Distinct(List<MethodRef> roots)
    {
        var seen = new HashSet<MethodKey>();
        return roots.Where(r => seen.Add(r.Key)).ToList();
    }

    // ---------------- walk ----------------

    /// <summary>A method as seen in one compilation.</summary>
    private sealed record MethodRef(IMethodSymbol Method, Compilation Compilation)
    {
        public MethodKey Key => new(Compilation, Method.OriginalDefinition.ToDisplayString(SignatureFormat) + "|" + Method.MethodKind);
    }

    private readonly record struct MethodKey(Compilation Compilation, string Signature);

    private sealed record Visit(MethodRef Method, IReadOnlyList<string> Chain, bool Cold);

    private sealed record Scan(List<AllocationScanner.Site> Sites, List<AllocationScanner.Callee> Callees);

    private sealed class Walk(CompilationIndex index, FindAllocationsOptions options, CancellationToken cancellationToken)
    {
        private readonly Dictionary<MethodKey, Scan> _scans = [];
        private readonly Dictionary<Compilation, AllocationScanner> _scanners = [];

        public List<Visit> Visits { get; } = [];

        public bool Truncated { get; private set; }

        public int MethodsAnalyzed => _scans.Count;

        /// <summary>
        /// Breadth first, so each method is reached by a shortest chain. Calls on a throw path are followed only after
        /// every normal path, so a method reached both ways counts as normal. A throw path shorter than the normal one
        /// still expands the method's callees, with the depth it leaves.
        /// </summary>
        public void Run(List<MethodRef> roots)
        {
            var maxDepth = options.Transitive ? options.MaxDepth : 0;
            var hot = new HashSet<MethodKey>();
            var expandedAt = new Dictionary<MethodKey, int>();
            // Shallowest first, so a method reached cold from the hot phase deep down is still walked by its shortest
            // chain, with the most depth left for its callees.
            var coldQueue = new PriorityQueue<(MethodRef Method, int Depth, IReadOnlyList<string> Chain), int>();
            var queue = new Queue<(MethodRef Method, int Depth, IReadOnlyList<string> Chain)>();
            foreach (var root in roots)
            {
                if (hot.Add(root.Key))
                    queue.Enqueue((root, 0, [Display(root.Method)]));
            }

            while (queue.Count > 0)
            {
                var (method, depth, chain) = queue.Dequeue();
                var scan = ScanMethod(method);
                if (scan is null)
                    continue;
                Visits.Add(new Visit(method, chain, Cold: false));
                expandedAt[method.Key] = depth;
                if (depth >= maxDepth)
                    continue;

                foreach (var callee in scan.Callees)
                {
                    if (Resolve(callee.Method) is not { } target)
                        continue;
                    var next = (target, depth + 1, Append(chain, target));
                    if (callee.Cold)
                        coldQueue.Enqueue(next, next.Item2);
                    else if (hot.Add(target.Key))
                        queue.Enqueue(next);
                }
            }

            while (coldQueue.Count > 0)
            {
                var (method, depth, chain) = coldQueue.Dequeue();
                if (expandedAt.TryGetValue(method.Key, out var expanded) && depth >= expanded)
                    continue;
                var scan = ScanMethod(method);
                if (scan is null)
                    continue;

                // A method reached normally stays normal; only its callees are reached through this throw path.
                if (!hot.Contains(method.Key))
                    Visits.Add(new Visit(method, chain, Cold: true));
                expandedAt[method.Key] = depth;
                if (depth >= maxDepth)
                    continue;

                foreach (var callee in scan.Callees)
                {
                    if (Resolve(callee.Method) is { } target)
                        coldQueue.Enqueue((target, depth + 1, Append(chain, target)), depth + 1);
                }
            }
        }

        public Scan? ScanOf(MethodRef method) => _scans.GetValueOrDefault(method.Key);

        private static IReadOnlyList<string> Append(IReadOnlyList<string> chain, MethodRef method)
            => [.. chain, Display(method.Method)];

        /// <summary>The callee as declared in source, in the compilation that declares it.</summary>
        private MethodRef? Resolve(IMethodSymbol callee)
        {
            var method = (callee.ReducedFrom ?? callee).OriginalDefinition;
            method = method.PartialImplementationPart ?? method;
            if (method.IsAbstract || method.IsExtern || method.MethodKind is MethodKind.LocalFunction or MethodKind.AnonymousFunction)
                return null;

            // A record's synthesized Equals, ToString, operators and the like point at the record declaration, whose
            // base list would be scanned as their body. An implicit constructor stays: it runs the initializers.
            if (method.IsImplicitlyDeclared && method.MethodKind != MethodKind.Constructor)
                return null;
            if (!AllocationScanner.IsInSource(method))
                return null;

            var compilation = index.CompilationOf(method);
            return compilation is null ? null : new MethodRef(method, compilation);
        }

        private Scan? ScanMethod(MethodRef method)
        {
            if (_scans.TryGetValue(method.Key, out var existing))
                return existing;
            if (_scans.Count >= options.MaxMethods)
            {
                Truncated = true;
                return null;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!_scanners.TryGetValue(method.Compilation, out var scanner))
                _scanners[method.Compilation] = scanner = new AllocationScanner(method.Compilation);

            var scan = new Scan([], []);
            foreach (var (node, model) in Bodies(method))
            {
                if (model.GetOperation(node, cancellationToken) is { } body)
                    scanner.Scan(body, model, method.Method, scan.Sites, scan.Callees);
            }

            if (method.Method.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken) is { } declaration)
                AllocationScanner.ScanSignature(method.Method, declaration, scan.Sites);

            if (method.Method.MethodKind == MethodKind.Constructor
                && (method.Method.IsImplicitlyDeclared || IsPrimaryWithoutBaseArguments(method.Method)))
            {
                AddImplicitBaseConstructors(method, scan);
            }

            _scans[method.Key] = scan;
            return scan;
        }

        /// <summary>
        /// The syntax nodes whose operations make up the method's body. A constructor also runs the instance field and
        /// property initializers of its type, unless it chains with <c>this(...)</c> to a constructor that runs them; a
        /// static constructor runs the static ones.
        /// </summary>
        private IEnumerable<(SyntaxNode Node, SemanticModel Model)> Bodies(MethodRef method)
        {
            var symbol = method.Method;
            foreach (var reference in symbol.DeclaringSyntaxReferences)
            {
                if (!method.Compilation.ContainsSyntaxTree(reference.SyntaxTree))
                    continue;
                var node = reference.GetSyntax(cancellationToken);
                var model = method.Compilation.GetSemanticModel(reference.SyntaxTree);
                yield return (node, model);

                // A positional record's primary constructor has no body operation; its base call is the base list's.
                if (node is TypeDeclarationSyntax { BaseList.Types: var baseTypes })
                {
                    foreach (var primaryBase in baseTypes.OfType<PrimaryConstructorBaseTypeSyntax>())
                    {
                        if (model.GetOperation(node, cancellationToken) is null)
                            yield return (primaryBase, model);
                    }
                }
            }

            if (symbol.MethodKind is not (MethodKind.Constructor or MethodKind.StaticConstructor) || ChainsToInitializingConstructor(method))
                yield break;

            // new S() on a struct without a parameterless constructor is initobj: no initializer runs.
            if (symbol is { IsImplicitlyDeclared: true, MethodKind: MethodKind.Constructor, ContainingType.IsValueType: true })
                yield break;

            foreach (var typeReference in symbol.ContainingType.DeclaringSyntaxReferences)
            {
                if (!method.Compilation.ContainsSyntaxTree(typeReference.SyntaxTree)
                    || typeReference.GetSyntax(cancellationToken) is not TypeDeclarationSyntax type)
                {
                    continue;
                }

                var model = method.Compilation.GetSemanticModel(typeReference.SyntaxTree);
                foreach (var member in type.Members)
                {
                    var isStatic = member.Modifiers.Any(SyntaxKind.StaticKeyword) || member.Modifiers.Any(SyntaxKind.ConstKeyword);
                    if (isStatic != symbol.IsStatic)
                        continue;

                    switch (member)
                    {
                        case BaseFieldDeclarationSyntax field:
                            foreach (var variable in field.Declaration.Variables)
                            {
                                if (variable.Initializer is { } fieldInitializer)
                                    yield return (fieldInitializer, model);
                            }

                            break;
                        case PropertyDeclarationSyntax { Initializer: { } propertyInitializer }:
                            yield return (propertyInitializer, model);
                            break;
                    }
                }
            }
        }

        /// <summary>
        /// A primary constructor whose base list has no arguments, such as <c>class C(int x) : B</c>, calls the base
        /// constructor implicitly, and its operation tree doesn't show that call.
        /// </summary>
        private bool IsPrimaryWithoutBaseArguments(IMethodSymbol constructor)
            => constructor.DeclaringSyntaxReferences.Any(r =>
                r.GetSyntax(cancellationToken) is TypeDeclarationSyntax type
                && type.BaseList?.Types.Any(t => t is PrimaryConstructorBaseTypeSyntax) != true);

        /// <summary>
        /// The constructor chains with <c>this(...)</c> to a constructor that runs the initializers itself. A struct's
        /// implicit parameterless constructor doesn't: <c>this()</c> to it zeroes the struct, and the calling
        /// constructor runs them. A target that doesn't bind counts as one that runs them.
        /// </summary>
        private bool ChainsToInitializingConstructor(MethodRef constructor)
        {
            foreach (var reference in constructor.Method.DeclaringSyntaxReferences)
            {
                if (reference.GetSyntax(cancellationToken) is not ConstructorDeclarationSyntax { Initializer: { } initializer }
                    || !initializer.IsKind(SyntaxKind.ThisConstructorInitializer))
                {
                    continue;
                }

                var target = constructor.Compilation.ContainsSyntaxTree(reference.SyntaxTree)
                    ? constructor.Compilation.GetSemanticModel(reference.SyntaxTree).GetSymbolInfo(initializer, cancellationToken).Symbol
                    : null;
                return target is not IMethodSymbol { IsImplicitlyDeclared: true, ContainingType.IsValueType: true };
            }

            return false;
        }

        /// <summary>
        /// An implicit constructor, or a primary one without base arguments, calls <c>base()</c>. Of the accessible
        /// base constructors that need no argument, overload resolution keeps those of the highest
        /// [OverloadResolutionPriority] among them before comparing them, when the derived type's compilation is C# 13 or
        /// later. Among those a parameterless one wins over any that needs a default or params argument, and one that
        /// applies in its normal form wins over a params one that applies only in its expanded form. Whatever is left is
        /// followed, each of them, rather than redoing the rest of overload resolution.
        /// </summary>
        private void AddImplicitBaseConstructors(MethodRef constructor, Scan scan)
        {
            // The accessibility check takes only symbols of the compilation and its references, and a type seen through
            // a retargeted reference is not one: the compilation's own symbol for the declaration is used. The walk's
            // compilation always holds it, as CompilationOf picks the compilation by the declaring tree.
            var type = constructor.Method.ContainingType;
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                if (constructor.Compilation.ContainsSyntaxTree(reference.SyntaxTree)
                    && constructor.Compilation.GetSemanticModel(reference.SyntaxTree).GetDeclaredSymbol(reference.GetSyntax(cancellationToken), cancellationToken) is INamedTypeSymbol own)
                {
                    type = own;
                    break;
                }
            }

            // OverloadResolution.RemoveLowerPriorityMembers skips the priorities below C# 13, by the language version of
            // the compilation binding the call, also for a base constructor from a newer library. Every compilation here
            // is C#: the server loads no Visual Basic language services.
            var usesPriority = ((CSharpCompilation)constructor.Compilation).LanguageVersion >= LanguageVersion.CSharp13;
            var candidates = new List<IMethodSymbol>();
            var highest = int.MinValue;
            foreach (var candidate in type.BaseType?.InstanceConstructors ?? [])
            {
                if (!constructor.Compilation.IsSymbolAccessibleWithin(candidate, type)
                    || !candidate.Parameters.All(p => p.IsOptional || p.IsParams))
                {
                    continue;
                }

                var priority = usesPriority ? OverloadResolutionPriority(candidate) : 0;
                if (priority < highest)
                    continue;
                if (priority > highest)
                {
                    candidates.Clear();
                    highest = priority;
                }

                candidates.Add(candidate);
            }

            if (candidates.Find(c => c.Parameters.IsEmpty) is { } parameterless)
                candidates = [parameterless];
            else if (candidates.Exists(c => !c.Parameters.Any(p => p.IsParams)))
                candidates.RemoveAll(c => c.Parameters.Any(p => p.IsParams));
            foreach (var candidate in candidates)
                scan.Callees.Add(new AllocationScanner.Callee(candidate, Cold: false));
        }

        /// <summary>
        /// The method's [OverloadResolutionPriority], matched by full name and an int argument as the compiler does; 0
        /// without one. A polyfill may allow it more than once, and each one overwrites the compiler's value, so the last
        /// one counts.
        /// </summary>
        private static int OverloadResolutionPriority(IMethodSymbol method)
        {
            var result = 0;
            foreach (var attribute in method.GetAttributes())
            {
                if (attribute is
                    {
                        AttributeClass:
                        {
                            Name: "OverloadResolutionPriorityAttribute",
                            ContainingNamespace: { Name: "CompilerServices", ContainingNamespace: { Name: "Runtime", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } } },
                        },
                        ConstructorArguments: [{ Value: int priority }],
                    })
                {
                    result = priority;
                }
            }

            return result;
        }
    }

    /// <summary>Which compilations hold a syntax tree, and which one declares a symbol.</summary>
    private sealed class CompilationIndex
    {
        private readonly Dictionary<SyntaxTree, List<Compilation>> _byTree = [];
        private readonly Dictionary<string, List<(Compilation Compilation, SyntaxTree Tree)>> _byPath = new(StringComparer.Ordinal);
        private readonly Dictionary<IAssemblySymbol, Compilation> _byAssembly = new(SymbolEqualityComparer.Default);
        private readonly Dictionary<Compilation, ProjectId> _projects = [];

        public CompilationIndex(LoadedSolution loaded)
        {
            foreach (var (projectId, compilation) in loaded.Compilations.OrderBy(p => p.Key.Id))
            {
                _projects[compilation] = projectId;
                _byAssembly.TryAdd(compilation.Assembly, compilation);
                foreach (var tree in compilation.SyntaxTrees)
                {
                    if (!_byTree.TryGetValue(tree, out var list))
                        _byTree[tree] = list = [];
                    list.Add(compilation);

                    if (string.IsNullOrEmpty(tree.FilePath))
                        continue;
                    if (!_byPath.TryGetValue(tree.FilePath, out var parses))
                        _byPath[tree.FilePath] = parses = [];
                    parses.Add((compilation, tree));
                }
            }
        }

        public IReadOnlyList<Compilation> CompilationsOf(SyntaxTree tree)
            => _byTree.TryGetValue(tree, out var list) ? list : [];

        /// <summary>
        /// The other trees of the same file, each in the compilation that holds it: a project with several target
        /// frameworks parses the file once for each. A tree without a path is not indexed, so it has none.
        /// </summary>
        public IEnumerable<(Compilation Compilation, SyntaxTree Tree)> OtherParsesOf(SyntaxTree tree)
        {
            if (!_byPath.TryGetValue(tree.FilePath, out var parses))
                yield break;
            foreach (var parse in parses)
            {
                if (parse.Tree != tree)
                    yield return parse;
            }
        }

        public ProjectId? ProjectOf(Compilation compilation) => _projects.GetValueOrDefault(compilation);

        /// <summary>
        /// The compilation of the symbol's own assembly. A symbol seen through a reference that needed retargeting,
        /// such as a netstandard library's from a net10.0 project, has another assembly symbol of the same name.
        /// </summary>
        public Compilation? CompilationOf(IMethodSymbol method)
        {
            if (_byAssembly.TryGetValue(method.ContainingAssembly, out var own))
                return own;
            var location = method.Locations.First(l => l.IsInSource);
            return CompilationsOf(location.SourceTree!).FirstOrDefault(c => string.Equals(c.Assembly.Name, method.ContainingAssembly.Name, StringComparison.Ordinal));
        }
    }

    // ---------------- output ----------------

    private static FindAllocationsResult BuildResult(
        List<MethodRef> roots, Walk walk, SymbolResolver resolver, CompilationIndex index, FindAllocationsOptions options)
    {
        // Two sites can start at one position, such as xs.Where(f).Count(): the key includes the length.
        var sites = new Dictionary<(string File, int Position, int Length, string Kind), AllocationSite>();
        var omitted = new HashSet<(string File, int Position, int Length, string Kind)>();

        foreach (var visit in walk.Visits)
        {
            var scan = walk.ScanOf(visit.Method)!;
            var project = index.ProjectOf(visit.Method.Compilation) is { } projectId ? resolver.GetProjectName(projectId) : string.Empty;
            var containing = Display(visit.Method.Method);

            foreach (var site in scan.Sites)
            {
                var span = site.Node.GetLocation().GetLineSpan();
                var key = (span.Path ?? string.Empty, site.Node.SpanStart, site.Node.Span.Length, site.Kind);
                var inThrowPath = visit.Cold || site.Cold;

                // A site seen on a normal path is normal, in whichever order its observations come, such as one per
                // target framework.
                if (sites.TryGetValue(key, out var existing) && (inThrowPath || !existing.InThrowPath))
                    continue;
                if (inThrowPath && !options.IncludeThrowPaths)
                {
                    omitted.Add(key);
                    continue;
                }

                sites[key] = new AllocationSite(
                    Kind: site.Kind,
                    Type: site.Type,
                    FilePath: span.Path ?? string.Empty,
                    Line: span.StartLinePosition.Line + 1,
                    Snippet: Snippet(site.Node),
                    ContainingMethod: containing,
                    Project: project,
                    CallChain: visit.Chain,
                    InThrowPath: inThrowPath);
            }
        }

        // A site omitted on one path and reported on another is reported.
        omitted.ExceptWith(sites.Keys);

        var ordered = InSourceOrder(sites);
        var summary = ordered
            .GroupBy(s => s.Kind, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        return new FindAllocationsResult(
            Roots: roots.Select(r => Display(r.Method)).Distinct(StringComparer.Ordinal).ToList(),
            MethodsAnalyzed: walk.MethodsAnalyzed,
            Truncated: walk.Truncated,
            ThrowPathSitesOmitted: omitted.Count,
            Summary: summary,
            Sites: ordered);
    }

    private static List<AllocationSite> InSourceOrder(Dictionary<(string File, int Position, int Length, string Kind), AllocationSite> sites)
        => sites
            .OrderBy(p => p.Key.File, StringComparer.Ordinal)
            .ThenBy(p => p.Key.Position)
            .ThenBy(p => p.Key.Length)
            .ThenBy(p => p.Key.Kind, StringComparer.Ordinal)
            .Select(p => p.Value)
            .ToList();

    /// <summary>
    /// The method with its namespace and containing types, and its parameter types with theirs. A static constructor
    /// would display as the instance one, so it is marked.
    /// </summary>
    private static string Display(IMethodSymbol method)
    {
        var name = method.ToDisplayString(MethodDisplayFormat);
        return method.MethodKind == MethodKind.StaticConstructor ? "static " + name : name;
    }

    private static string Snippet(SyntaxNode node)
    {
        var text = node switch
        {
            BaseMethodDeclarationSyntax or LocalFunctionStatementSyntax or AccessorDeclarationSyntax => Header(node),
            _ => node.ToString(),
        };
        text = Regex.Replace(text, @"\s+", " ", RegexOptions.None, TimeSpan.FromSeconds(1)).Trim();
        return text.Length <= SnippetMaxLength ? text : text[..SnippetMaxLength] + "...";
    }

    /// <summary>A declaration up to its body, for the sites reported at a declaration.</summary>
    private static string Header(SyntaxNode node)
    {
        var body = node.ChildNodes().FirstOrDefault(n => n is BlockSyntax or ArrowExpressionClauseSyntax);
        return body is null
            ? node.ToString()
            : node.ToString()[..(body.SpanStart - node.SpanStart)];
    }
}
