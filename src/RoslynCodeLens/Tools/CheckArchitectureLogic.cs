using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tools;

/// <summary>
/// Evaluates user-supplied layering rules against the solution's real semantic type graph.
/// </summary>
/// <remarks>
/// Two semantics decide whether this tool is usable, and both are deliberate:
/// <list type="number">
/// <item><description><b>allowOnly considers only solution-internal, non-generated targets.</b>
/// Otherwise <c>using System;</c> violates "Api may depend only on Application" — absurd, and it
/// would bury every real finding; likewise generator output (regex implementations, JSON contexts,
/// DI registries) would be reported as an unlisted dependency the author cannot remove. Its target
/// set is open-ended, so it only reports targets the author can act on. To restrict a framework or
/// generated namespace, write an explicit <c>forbid</c>; that path names its target and <i>does</i>
/// evaluate metadata and generated ones.</description></item>
/// <item><description><b>Self-references are always allowed.</b> A scope depending on itself is
/// not a layering violation, under either rule kind.</description></item>
/// </list>
/// <para>A rule whose pattern names no scope still runs, and the result lists the pattern. A
/// misspelled or case-mismatched pattern would otherwise read exactly like a boundary that holds,
/// while a rule for a namespace that does not exist yet is legitimate and must stay usable.</para>
/// </remarks>
public static class CheckArchitectureLogic
{
    public const string NamespaceScope = "namespace";
    public const string ProjectScope = "project";
    public const string ForbidKind = "forbid";
    public const string AllowOnlyKind = "allowOnly";

    /// <summary>
    /// Which rule patterns have matched a scope so far. A <c>from</c> pattern is matched by a scope
    /// that can be a source; a <c>to</c> pattern by a scope that can be a target.
    /// </summary>
    private sealed class PatternCoverage
    {
        private readonly IReadOnlyList<ArchitectureRule> _rules;
        private readonly Func<string, string, bool> _matches;
        private readonly bool[] _from;
        private readonly bool[][] _to;
        private readonly HashSet<string> _observedTargets = new(StringComparer.Ordinal);
        private int _remainingFrom;
        private int _remainingTo;

        public PatternCoverage(IReadOnlyList<ArchitectureRule> rules, Func<string, string, bool> matches)
        {
            _rules = rules;
            _matches = matches;
            _from = new bool[rules.Count];
            _to = rules.Select(r => new bool[r.To.Count]).ToArray();
            _remainingFrom = rules.Count;
            _remainingTo = rules.Sum(r => r.To.Count);
        }

        public bool AllToMatched => _remainingTo == 0;

        public void ObserveSource(string scope)
        {
            for (var i = 0; _remainingFrom > 0 && i < _rules.Count; i++)
            {
                if (!_from[i] && _matches(_rules[i].From, scope))
                {
                    _from[i] = true;
                    _remainingFrom--;
                }
            }
        }

        public void ObserveTarget(string scope)
        {
            // The scan reports a target scope once per reference, and while a pattern stays
            // unmatched every one of them would test it again.
            if (_remainingTo == 0 || !_observedTargets.Add(scope))
                return;

            for (var i = 0; _remainingTo > 0 && i < _rules.Count; i++)
            {
                var to = _rules[i].To;
                for (var j = 0; j < to.Count; j++)
                {
                    if (!_to[i][j] && _matches(to[j], scope))
                    {
                        _to[i][j] = true;
                        _remainingTo--;
                    }
                }
            }
        }

        public IReadOnlyList<UnmatchedRulePatterns> Unmatched()
        {
            var unmatched = new List<UnmatchedRulePatterns>();
            for (var i = 0; i < _rules.Count; i++)
            {
                var rule = _rules[i];
                var to = new List<string>();
                for (var j = 0; j < rule.To.Count; j++)
                {
                    if (!_to[i][j])
                        to.Add(rule.To[j]);
                }

                if (_from[i] && to.Count == 0)
                    continue;

                unmatched.Add(new UnmatchedRulePatterns(i, _from[i] ? [] : [rule.From], to));
            }

            return unmatched;
        }
    }

    private sealed class Accumulator
    {
        public int Count;
        public readonly List<ViolationSite> Sites = [];
        public string ToPattern = string.Empty;
    }

    public static ArchitectureCheckResult Execute(
        LoadedSolution loaded,
        SymbolResolver resolver,
        IReadOnlyList<ArchitectureRule> rules,
        string scope = NamespaceScope,
        int maxSitesPerViolation = 5,
        CancellationToken cancellationToken = default)
        => ExecuteCore(loaded, resolver, rules, scope, maxSitesPerViolation, null, cancellationToken);

    /// <summary>
    /// As <see cref="Execute"/>, with a seam for tests to COUNT semantic models.
    /// </summary>
    /// <param name="modelFactory">
    /// Test observability seam ONLY; <see cref="Execute"/> passes null. The pre-model scope filter
    /// below is this tool's central performance claim, and the only evidence that it is still doing
    /// anything is how many models a scan builds — a number nothing else exposes.
    /// </param>
    internal static ArchitectureCheckResult ExecuteCore(
        LoadedSolution loaded,
        SymbolResolver resolver,
        IReadOnlyList<ArchitectureRule> rules,
        string scope,
        int maxSitesPerViolation,
        Func<Compilation, SyntaxTree, SemanticModel>? modelFactory,
        CancellationToken cancellationToken = default)
    {
        Validate(rules, scope, maxSitesPerViolation);

        var byNamespace = string.Equals(scope, NamespaceScope, StringComparison.Ordinal);
        Func<string, string, bool> matches = byNamespace
            ? ScopePattern.Matches
            : ProjectPatternMatcher(loaded.Solution);
        var coverage = new PatternCoverage(rules, matches);
        var groups = new Dictionary<(int RuleIndex, string Source, string Target), Accumulator>();
        var countedSites = new HashSet<(int RuleIndex, string Source, string Target, string File, int Position)>();

        var generatedTargets = new Dictionary<string, bool>(StringComparer.Ordinal);
        var solutionScopeNames = SolutionScopeNames(loaded.Solution);

        // Hoisted: with a forbid-only rule set nothing ever consults this, and computing it per
        // name node meant re-resolving generated-ness and solution membership for every reference
        // in the solution to answer a question no rule asked.
        var hasAllowOnly = rules.Any(r => string.Equals(r.Kind, AllowOnlyKind, StringComparison.Ordinal));

        // Source-side filtering, part 1: under project scope a whole compilation is either in play
        // or not, so the scanner is told to decide before touching its trees.
        //
        // The dedupe key is SCOPE-AWARE, because "the same work twice" means different things per
        // scope. Under namespace scope a linked file declares the same namespace in every
        // compilation, so walking it twice would double-count one written reference — dedupe by
        // identity alone. Under project scope its source scope DIFFERS per compilation, so an
        // undiscriminated key would credit the file to whichever project was enumerated first and
        // silently drop the other project's violations entirely. Each target framework of a
        // multi-targeted project is a project of its own, named Demo(net10.0), so it is walked too.
        // The key is the project's id, not its name: two projects in different folders can share a
        // name, and a file they share would otherwise be walked in only one of them.
        //
        // A file with `#if` is the exception under namespace scope: each compilation parses it with
        // its own preprocessor symbols, so its copies differ, and walking only the first would miss
        // every reference, and every namespace, inside another target framework's branch. Such a
        // file is walked per compilation, and `countedSites` keeps the code its copies share from
        // being counted twice. A shared file without `#if` is still walked once under namespace
        // scope, even where the projects bind a name in it differently, say through their own
        // global using aliases: that takes a per-project alias over the same text, which is rare
        // enough that the cost of walking every shared file per project is not worth paying.
        var scans = SolutionScanner.EnumerateTrees(
            loaded,
            resolver,
            projectFilter: byNamespace
                ? null
                : (_, projectName) => rules.Any(r => matches(r.From, projectName)),
            scopeDiscriminator: byNamespace
                ? (projectId, _, tree) => HasConditionalDirectives(tree, cancellationToken) ? ProjectKey(projectId) : string.Empty
                : (projectId, _, _) => ProjectKey(projectId),
            modelFactory: modelFactory,
            cancellationToken: cancellationToken);

        // Under project scope every project is a source scope, including those the filter above
        // keeps out of the scan.
        if (!byNamespace)
        {
            foreach (var projectId in loaded.Compilations.Keys)
                coverage.ObserveSource(resolver.GetProjectName(projectId));
        }

        foreach (var scan in scans)
        {
            var projectName = scan.ProjectName;

            // Source-side filtering, part 2: if none of the scopes this tree declares can match
            // any rule's From, the tree cannot produce a violation — skip it BEFORE creating a
            // semantic model. This is what keeps cost proportional to the rules written rather
            // than to solution size, and is why ScanTree hands over a model FACTORY.
            if (byNamespace)
            {
                var declared = DeclaredScopes(scan.Root);
                foreach (var sourceScope in SourceScopes(scan.Root))
                    coverage.ObserveSource(sourceScope);

                if (!declared.Any(s => rules.Any(r => matches(r.From, s))))
                    continue;
            }

            var model = scan.SemanticModel();
            var treeIdentity = SolutionScanner.TreeIdentity(scan.Tree, cancellationToken);

            // `using` directives are deliberately NOT walked. A using is not itself a
            // dependency — it is a name-resolution convenience — and counting it breaks the
            // tool twice over: a file-level using is attributed to the GLOBAL namespace (an
            // accusation against a scope that wrote no code), and an in-namespace using or
            // alias double-counts the single real usage below it. Skipping them is also what
            // makes the tool's own promise true: "an unused `using` is not reported".
            var walkedNodes = 0;
            foreach (var name in scan.Root
                         .DescendantNodes(descendIntoChildren: n => n is not UsingDirectiveSyntax)
                         .OfType<SimpleNameSyntax>())
            {
                // One generated or machine-written file can hold hundreds of thousands of name
                // nodes, so a token checked only per tree leaves the caller unable to cancel
                // partway through one. Every 1024 nodes is far below human latency and costs
                // nothing measurable.
                if ((++walkedNodes & 0x3FF) == 0)
                    cancellationToken.ThrowIfCancellationRequested();

                var target = ResolveTargetType(name, model);
                if (target is null)
                    continue;

                var sourceScope = byNamespace ? EnclosingNamespace(name) : projectName;
                var targetScope = byNamespace
                    ? NamespaceOf(target)
                    : TargetProject(target, resolver);

                // Before the self-reference check: a scope a tree depends on exists, whoever
                // depends on it. Once every `to` pattern has matched, this costs one comparison.
                if (!coverage.AllToMatched)
                    coverage.ObserveTarget(targetScope);

                // Self-reference: never a violation, under either rule kind.
                if (string.Equals(sourceScope, targetScope, StringComparison.Ordinal))
                    continue;

                // allowOnly's target set is open-ended, so it only evaluates targets the
                // author can actually act on: solution-internal, and not pure generator
                // output. `forbid` names its target explicitly and evaluates everything.
                var eligibleForAllowOnly = hasAllowOnly
                    && IsSolutionInternal(target, solutionScopeNames)
                    && !IsGeneratedOnly(target, generatedTargets);

                for (var i = 0; i < rules.Count; i++)
                {
                    var rule = rules[i];
                    if (!matches(rule.From, sourceScope))
                        continue;

                    string? toPattern;
                    if (string.Equals(rule.Kind, ForbidKind, StringComparison.Ordinal))
                    {
                        toPattern = rule.To.FirstOrDefault(p => matches(p, targetScope));
                        if (toPattern is null)
                            continue;
                    }
                    else
                    {
                        // allowOnly ignores everything outside the solution.
                        if (!eligibleForAllowOnly || rule.To.Any(p => matches(p, targetScope)))
                            continue;
                        toPattern = string.Join(", ", rule.To);
                    }

                    // One written reference is one site, however many compilations walked its file.
                    if (!countedSites.Add((i, sourceScope, targetScope, treeIdentity, name.SpanStart)))
                        continue;

                    var key = (i, sourceScope, targetScope);
                    if (!groups.TryGetValue(key, out var accumulator))
                    {
                        accumulator = new Accumulator { ToPattern = toPattern };
                        groups[key] = accumulator;
                    }

                    accumulator.Count++;
                    if (accumulator.Sites.Count < maxSitesPerViolation)
                    {
                        var position = name.GetLocation().GetLineSpan();
                        accumulator.Sites.Add(new ViolationSite(
                            File: position.Path,
                            Line: position.StartLinePosition.Line + 1,
                            Column: position.StartLinePosition.Character + 1,
                            SourceSymbol: ExceptionQueries.DescribeContainingMember(name, model),
                            TargetSymbol: target.ToDisplayString()));
                    }
                }
            }
        }

        var violations = groups
            .OrderBy(g => g.Key.RuleIndex)
            .ThenByDescending(g => g.Value.Count)
            .ThenBy(g => g.Key.Source, StringComparer.Ordinal)
            .ThenBy(g => g.Key.Target, StringComparer.Ordinal)
            .Select(g => new ArchitectureViolation(
                RuleIndex: g.Key.RuleIndex,
                RuleKind: rules[g.Key.RuleIndex].Kind,
                RuleDescription: rules[g.Key.RuleIndex].Description,
                FromPattern: rules[g.Key.RuleIndex].From,
                ToPattern: g.Value.ToPattern,
                SourceScope: g.Key.Source,
                TargetScope: g.Key.Target,
                ReferenceCount: g.Value.Count,
                Sites: g.Value.Sites))
            .ToList();

        // The references the scan walked cover the `to` patterns of a typical rule set. Only a
        // pattern still unmatched pays for a look at every scope the solution can reach.
        if (!coverage.AllToMatched)
        {
            if (byNamespace)
                ObserveNamespaceTargets(loaded, resolver, coverage, cancellationToken);
            else
                ObserveProjectTargets(loaded, resolver, coverage);
        }

        return new ArchitectureCheckResult(violations, coverage.Unmatched());
    }

    /// <summary>
    /// A multi-targeted project is loaded once per target framework, as <c>Demo(net10.0)</c>, so
    /// the plain project name <c>Demo</c> names each of them. The full name still selects one
    /// target framework.
    /// </summary>
    /// <remarks>
    /// The plain name is taken only from a name MSBuildWorkspace built that way: the file name of
    /// the project plus a target framework. A project file literally named <c>A(b).csproj</c>, or a
    /// project without a file, keeps its name whole, so the pattern <c>A</c> does not reach it. The plain names are worked out
    /// once here, since the scan matches patterns against project names for every reference.
    /// </remarks>
    private static Func<string, string, bool> ProjectPatternMatcher(Solution solution)
    {
        var plainNames = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var project in solution.Projects)
        {
            if (ProjectNames.SplitTargetFramework(project.Name) is var (name, _)
                && project.FilePath is { } filePath
                && string.Equals(Path.GetFileNameWithoutExtension(filePath), name, StringComparison.Ordinal))
            {
                plainNames.TryAdd(project.Name, name);
            }
        }

        return (pattern, scope) => ScopePattern.Matches(pattern, scope)
            || (plainNames.TryGetValue(scope, out var plain) && ScopePattern.Matches(pattern, plain));
    }

    /// <summary>
    /// Every namespace that holds a type, in the solution's own assemblies (generated code
    /// included, since <c>forbid</c> evaluates generated targets) and in every assembly they
    /// reference, whether or not anything uses it. A namespace that holds only other namespaces is
    /// left out: no type has it as its namespace, so an exact pattern for it never matches.
    /// </summary>
    private static void ObserveNamespaceTargets(
        LoadedSolution loaded, SymbolResolver resolver, PatternCoverage coverage, CancellationToken cancellationToken)
    {
        // Each project's own assembly is walked: the compilations of a multi-targeted project share
        // a name and version but not their content, since each target framework compiles its own
        // `#if` branches. A referenced project, seen through another compilation, is one of those.
        //
        // A metadata assembly is walked once per build, keyed by its module version id: neither
        // its identity, which two builds for different target frameworks can share, nor its
        // symbol, which Roslyn shares between compilations only when they bind their references
        // the same way, so a symbol key could walk the whole framework once per project.
        var walkedMetadata = new HashSet<(AssemblyIdentity Identity, Guid ModuleVersionId)>();
        var walkedOther = new HashSet<IAssemblySymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<INamespaceSymbol>();

        foreach (var compilation in loaded.Compilations.Values)
        {
            foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols.Prepend(compilation.Assembly))
            {
                if (!ShouldWalk(assembly, compilation, resolver, walkedMetadata, walkedOther))
                    continue;

                pending.Push(assembly.GlobalNamespace);
                while (pending.Count > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var ns = pending.Pop();
                    if (!ns.GetTypeMembers().IsEmpty)
                    {
                        coverage.ObserveTarget(ns.IsGlobalNamespace ? string.Empty : ns.ToDisplayString());
                        if (coverage.AllToMatched)
                            return;
                    }

                    foreach (var child in ns.GetNamespaceMembers())
                        pending.Push(child);
                }
            }
        }
    }

    private static bool ShouldWalk(
        IAssemblySymbol assembly,
        Compilation compilation,
        SymbolResolver resolver,
        HashSet<(AssemblyIdentity, Guid)> walkedMetadata,
        HashSet<IAssemblySymbol> walkedOther)
    {
        if (SymbolEqualityComparer.Default.Equals(assembly, compilation.Assembly))
            return true;

        if (assembly.GetMetadata()?.GetModules() is [var module, ..])
            return walkedMetadata.Add((assembly.Identity, module.GetModuleVersionId()));

        // A project reference whose project is loaded is walked as that project's own assembly.
        return resolver.GetDeclaringProjectName(assembly.GlobalNamespace).Length == 0
            && walkedOther.Add(assembly);
    }

    /// <summary>
    /// Every project, and every assembly a project references, named as <see cref="TargetProject"/>
    /// names a target: by its project when a loaded project declares it, otherwise by the
    /// assembly. A project whose assembly name differs from its project name is therefore not a
    /// scope under its assembly name, which no rule could ever match.
    /// </summary>
    private static void ObserveProjectTargets(LoadedSolution loaded, SymbolResolver resolver, PatternCoverage coverage)
    {
        foreach (var (projectId, compilation) in loaded.Compilations)
        {
            coverage.ObserveTarget(resolver.GetProjectName(projectId));
            foreach (var assembly in compilation.SourceModule.ReferencedAssemblySymbols)
            {
                var project = resolver.GetDeclaringProjectName(assembly.GlobalNamespace);
                coverage.ObserveTarget(project.Length > 0 ? project : assembly.Name);
            }

            if (coverage.AllToMatched)
                return;
        }
    }

    private static void Validate(IReadOnlyList<ArchitectureRule> rules, string scope, int maxSitesPerViolation)
    {
        // A violation with no sites is an accusation with no location — unactionable, and never
        // what the caller meant.
        if (maxSitesPerViolation <= 0)
        {
            throw new McpToolException(ToolErrorCode.InvalidArgument,
                $"maxSitesPerViolation must be at least 1 (got {maxSitesPerViolation}).");
        }

        if (!string.Equals(scope, NamespaceScope, StringComparison.Ordinal)
            && !string.Equals(scope, ProjectScope, StringComparison.Ordinal))
        {
            throw new McpToolException(ToolErrorCode.InvalidArgument,
                $"Unknown scope '{scope}'. Expected '{NamespaceScope}' or '{ProjectScope}'.");
        }

        if (rules is null || rules.Count == 0)
        {
            throw new McpToolException(ToolErrorCode.InvalidArgument,
                "At least one architecture rule is required.");
        }

        for (var i = 0; i < rules.Count; i++)
        {
            var rule = rules[i];

            if (!string.Equals(rule.Kind, ForbidKind, StringComparison.Ordinal)
                && !string.Equals(rule.Kind, AllowOnlyKind, StringComparison.Ordinal))
            {
                throw new McpToolException(ToolErrorCode.InvalidArgument,
                    $"rules[{i}]: unknown kind '{rule.Kind}'. Expected '{ForbidKind}' or '{AllowOnlyKind}'.",
                    new { ruleIndex = i });
            }

            if (rule.To is null || rule.To.Count == 0)
            {
                throw new McpToolException(ToolErrorCode.InvalidArgument,
                    $"rules[{i}]: '{rule.Kind}' requires a non-empty 'to'.",
                    new { ruleIndex = i });
            }

            if (!ScopePattern.IsValid(rule.From))
            {
                throw new McpToolException(ToolErrorCode.InvalidArgument,
                    $"rules[{i}]: malformed 'from' pattern '{rule.From}'. " +
                    "Use an exact scope, a prefix wildcard like 'Demo.Domain.*', or '*'.",
                    new { ruleIndex = i });
            }

            foreach (var pattern in rule.To)
            {
                if (!ScopePattern.IsValid(pattern))
                {
                    throw new McpToolException(ToolErrorCode.InvalidArgument,
                        $"rules[{i}]: malformed 'to' pattern '{pattern}'. " +
                        "Use an exact scope, a prefix wildcard like 'Demo.Domain.*', or '*'.",
                        new { ruleIndex = i });
                }
            }
        }
    }

    private static string ProjectKey(ProjectId projectId) => projectId.Id.ToString("N");

    /// <summary>
    /// Whether the tree holds an <c>#if</c> (every <c>#elif</c> follows one), so compilations with
    /// different preprocessor symbols see different code in it. A <c>#region</c>, <c>#pragma</c> or
    /// <c>#nullable</c> leaves the code the same.
    /// </summary>
    private static bool HasConditionalDirectives(SyntaxTree tree, CancellationToken cancellationToken)
    {
        var root = tree.GetRoot(cancellationToken);
        return root is CSharpSyntaxNode { ContainsDirectives: true } csharp
            && csharp.GetFirstDirective(d => d is IfDirectiveTriviaSyntax) is not null;
    }

    /// <summary>
    /// Every scope a tree could count as a source for. All namespace declarations (block and
    /// file-scoped, nested ones flattened), plus the global namespace when any member sits outside
    /// them — so a multi-namespace or partly-global file is never wrongly filtered out.
    /// </summary>
    private static IReadOnlyList<string> DeclaredScopes(SyntaxNode root)
    {
        var scopes = new List<string>();

        foreach (var declaration in root
                     .DescendantNodes(descendIntoChildren: n =>
                         n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                     .OfType<BaseNamespaceDeclarationSyntax>())
        {
            scopes.Add(FullNamespaceName(declaration));
        }

        if (scopes.Count == 0
            || (root is CompilationUnitSyntax unit
                && unit.Members.Any(m => m is not BaseNamespaceDeclarationSyntax)))
        {
            scopes.Add(string.Empty);
        }

        return scopes;
    }

    /// <summary>
    /// The scopes a tree's references can be attributed to: each namespace declaration that holds
    /// a type directly, plus the global namespace when the file holds a type or an attribute outside
    /// any namespace. Unlike <see cref="DeclaredScopes"/> this leaves
    /// out a namespace that only wraps other namespaces, such as <c>A</c> in
    /// <c>namespace A { namespace B { class C { } } }</c>: no reference is ever made from it, so
    /// a <c>from</c> pattern naming it can never fire.
    /// </summary>
    private static IEnumerable<string> SourceScopes(SyntaxNode root)
    {
        foreach (var declaration in root
                     .DescendantNodes(descendIntoChildren: n =>
                         n is CompilationUnitSyntax or BaseNamespaceDeclarationSyntax)
                     .OfType<BaseNamespaceDeclarationSyntax>())
        {
            if (declaration.Members.Any(m => m is not BaseNamespaceDeclarationSyntax))
                yield return FullNamespaceName(declaration);
        }

        // `[assembly: ...]` attributes are not members, but the names in them are references made
        // from the global namespace.
        if (root is CompilationUnitSyntax unit
            && (unit.AttributeLists.Count > 0 || unit.Members.Any(m => m is not BaseNamespaceDeclarationSyntax)))
        {
            yield return string.Empty;
        }
    }

    private static string FullNamespaceName(BaseNamespaceDeclarationSyntax declaration)
    {
        var parts = new List<string> { declaration.Name.ToString() };
        foreach (var outer in declaration.Ancestors().OfType<BaseNamespaceDeclarationSyntax>())
            parts.Insert(0, outer.Name.ToString());
        return string.Join('.', parts);
    }

    private static string EnclosingNamespace(SyntaxNode node)
    {
        var declaration = node.Ancestors().OfType<BaseNamespaceDeclarationSyntax>().FirstOrDefault();
        return declaration is null ? string.Empty : FullNamespaceName(declaration);
    }

    private static string NamespaceOf(ITypeSymbol type)
    {
        var ns = type.ContainingNamespace;
        return ns is null || ns.IsGlobalNamespace ? string.Empty : ns.ToDisplayString();
    }

    private static string TargetProject(ITypeSymbol type, SymbolResolver resolver)
    {
        var project = resolver.GetProjectName(type);
        return string.IsNullOrEmpty(project)
            ? type.ContainingAssembly?.Name ?? string.Empty
            : project;
    }

    /// <summary>
    /// The type a name node depends on, or null when the node expresses no type dependency.
    /// </summary>
    /// <remarks>
    /// <para><b>Why only <see cref="SimpleNameSyntax"/>, and why the qualifier check — the dedupe.</b>
    /// Resolving <i>every</i> descendant node double-counts: <c>Demo.Domain.Order</c> binds as a
    /// whole <c>QualifiedNameSyntax</c> AND again as its right-hand <c>Order</c> identifier, so one
    /// reference a human sees once would be counted twice (and three times once a member access is
    /// chained on). Restricting the walk to leaf name nodes counts each dotted name exactly once:
    /// the <c>Demo</c> and <c>Domain</c> parts bind to namespaces and drop out here, leaving only
    /// <c>Order</c>.</para>
    /// <para>The remaining duplicate is member access on a type — <c>Order.Zero</c> yields the type
    /// <c>Order</c> for the qualifier and, via <c>ContainingType</c>, <c>Order</c> again for
    /// <c>Zero</c>. When the qualifier already resolves to the same type, the member name is
    /// dropped. <c>local.Id</c> is unaffected: the qualifier is a local, not a type, so the member
    /// still counts — it is a genuine dependency on the field's declaring type.</para>
    /// <para>Measured on the <c>Grouping_CountsAllReferencesButLimitsSites</c> fixture, whose five
    /// cross-boundary references a human counts as five: the naive all-descendants walk reports 17;
    /// this one reports 5.</para>
    /// <para>Locals, parameters, range variables, labels and discards are skipped: a reference to a
    /// local is not a dependency on the type that happens to contain it.</para>
    /// <para><b><c>var</c> is skipped.</b> It is an <c>IdentifierNameSyntax</c> whose
    /// <c>GetSymbolInfo</c> returns the <i>inferred</i> type, so counting it reports a dependency
    /// the author never wrote and makes the count depend on whether the declaration was written
    /// explicitly. The intended count is <b>references a human reading the code would point at</b>:
    /// <c>var o = new Demo.Domain.Order(); return o.Id;</c> is two dependencies on <c>Order</c> —
    /// the construction and the member access — exactly what
    /// <c>Demo.Domain.Order o = new(); return o.Id;</c> yields. The check is syntactic, so a user
    /// type literally named <c>var</c> and referenced unqualified would also be skipped; that is
    /// accepted, since such a type cannot be written as a plain identifier without shadowing the
    /// contextual keyword anyway.</para>
    /// </remarks>
    private static ITypeSymbol? ResolveTargetType(SimpleNameSyntax name, SemanticModel model)
    {
        if (name is IdentifierNameSyntax { IsVar: true })
            return null;

        var symbol = model.GetSymbolInfo(name).Symbol;
        var target = TypeOf(symbol);
        if (target is null)
            return null;

        if (symbol is ITypeSymbol)
            return target;

        // Drop the trailing member of `SomeType.Member` — the qualifier already counted it.
        if (name.Parent is MemberAccessExpressionSyntax access && access.Name == name)
        {
            var qualifier = TypeOf(model.GetSymbolInfo(access.Expression).Symbol);
            if (qualifier is not null && SymbolEqualityComparer.Default.Equals(qualifier, target))
                return null;
        }

        // Drop an initializer's member name for the same reason: `new Demo.Domain.Order { Id = 1 }`
        // writes Order once, and `Id`'s ContainingType IS Order, so counting it would report one
        // dependency per assigned member. `other.Id = 1` is untouched — that is an assignment
        // through a local, not an initializer, and is a separately written reference.
        if (name.Parent is AssignmentExpressionSyntax { Parent: InitializerExpressionSyntax initializer } assignment
            && assignment.Left == name
            && initializer.Parent is ExpressionSyntax initialized)
        {
            // Covers `new T { ... }`, `new() { ... }`, `x with { ... }` and the nested
            // `P = { ... }` form — in every one of them the type of the expression the initializer
            // hangs off IS the type whose members are being assigned.
            var initializedType = model.GetTypeInfo(initialized).Type;
            if (initializedType is not null && SymbolEqualityComparer.Default.Equals(initializedType, target))
                return null;
        }

        return target;
    }

    private static ITypeSymbol? TypeOf(ISymbol? symbol)
    {
        var candidate = symbol switch
        {
            null => null,
            ILocalSymbol or IParameterSymbol or IRangeVariableSymbol or ILabelSymbol or IDiscardSymbol => null,
            ITypeSymbol type => type,
            _ => symbol.ContainingType,
        };

        // Unwrap arrays/pointers so `Order[]` is a dependency on Order, not on a namespace-less
        // synthesized type.
        while (candidate is IArrayTypeSymbol array)
            candidate = array.ElementType;
        while (candidate is IPointerTypeSymbol pointer)
            candidate = pointer.PointedAtType;

        return candidate switch
        {
            null => null,
            ITypeParameterSymbol => null,               // T is not a dependency on anything
            { TypeKind: TypeKind.Error or TypeKind.Dynamic or TypeKind.Submission } => null,
            _ => candidate,
        };
    }

    /// <summary>
    /// Every name an assembly produced by this solution can carry: each project's assembly name
    /// and its project name (they differ often enough that checking only one would miss).
    /// </summary>
    internal static IReadOnlySet<string> SolutionScopeNames(Solution solution)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var project in solution.Projects)
        {
            if (!string.IsNullOrEmpty(project.AssemblyName))
                names.Add(project.AssemblyName);
            if (!string.IsNullOrEmpty(project.Name))
                names.Add(project.Name);
        }

        return names;
    }

    /// <summary>
    /// Whether a target belongs to the solution — the question <c>allowOnly</c> turns on.
    /// </summary>
    /// <remarks>
    /// Asking the symbol whether it has a source location answers a different question: whether it
    /// happened to LOAD as source. When a ProjectReference resolves as a metadata reference
    /// instead — a real MSBuildWorkspace failure mode — every source location disappears and every
    /// <c>allowOnly</c> rule over that boundary silently returns empty, which reads exactly like
    /// clean architecture. Matching the containing assembly against the solution's own projects
    /// keeps the answer a property of the solution rather than of the load. The source-location
    /// check remains as a fallback, for a project whose assembly name we cannot see.
    /// </remarks>
    internal static bool IsSolutionInternal(ITypeSymbol target, IReadOnlySet<string> solutionScopeNames)
        => (target.ContainingAssembly is { Name.Length: > 0 } assembly
            && solutionScopeNames.Contains(assembly.Name))
           || target.Locations.Any(l => l.IsInSource);

    /// <summary>
    /// True when every syntax tree that declares the type is generated code — nothing the author
    /// could edit. A partial type with one hand-written part is NOT generated-only: that part is
    /// editable, so a dependency on it is actionable.
    /// </summary>
    /// <remarks>
    /// Cached: the same target type is re-resolved at every reference site, and
    /// <see cref="GeneratedCodeDetector.IsGenerated"/> reads tree text. Keyed by fully-qualified
    /// name rather than by symbol — the convention <see cref="ExceptionQueries.Fqn"/> already
    /// adopted — because symbols are compilation-scoped: the same logical type bound in two
    /// projects is not <c>SymbolEqualityComparer</c>-equal, so a symbol key re-reads the tree text
    /// once per compilation that references it.
    /// </remarks>
    private static bool IsGeneratedOnly(ITypeSymbol type, Dictionary<string, bool> cache)
    {
        var key = type.ToDisplayString(SymbolDisplayFormat.FullyQualifiedFormat);
        if (cache.TryGetValue(key, out var known))
            return known;

        var declarations = type.DeclaringSyntaxReferences;
        var generated = declarations.Length > 0
            && declarations.All(r => GeneratedCodeDetector.IsGenerated(r.SyntaxTree));

        cache[key] = generated;
        return generated;
    }
}
