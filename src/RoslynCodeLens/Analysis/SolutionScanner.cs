using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// One scannable syntax tree, with everything a solution-wide walk needs to interpret it.
/// </summary>
/// <param name="SemanticModel">
/// Deliberately a factory, not a model. Callers filter trees on purely syntactic grounds — declared
/// namespaces, say — and binding a tree that is about to be discarded is the single most expensive
/// thing such a scan can do. Creating the model on demand keeps that filtering worth having.
/// <para>
/// The factory is MEMOISED: the first call builds the model, every later call on the same
/// <see cref="ScanTree"/> hands back that same instance. A caller that reaches for the model in two
/// places in its loop body wants one model, not two — and building a second would quietly cost as
/// much as the filtering saves.
/// </para>
/// </param>
/// <param name="Identity">
/// The file the tree is a copy of, see <see cref="SolutionScanner.TreeIdentity"/>. A file with <c>#if</c> is scanned
/// once per compilation, so a caller reports a finding once by its identity and position, not by its tree.
/// </param>
public sealed record ScanTree(
    ProjectId ProjectId,
    string ProjectName,
    Compilation Compilation,
    SyntaxTree Tree,
    SyntaxNode Root,
    string Identity,
    Func<SemanticModel> SemanticModel);

/// <summary>
/// The enumeration half — and only the enumeration half — of a solution-wide syntax scan:
/// which trees a tool should look at, each distinct one once. What to ask of each node stays with the
/// caller, because the tools that use this ask genuinely different questions.
/// </summary>
public static class SolutionScanner
{
    /// <summary>
    /// Every non-generated tree in the solution, deduped: a file that several compilations share is walked once.
    /// <para>
    /// A file with <c>#if</c> is the exception. Each compilation parses it with its own preprocessor symbols, so its
    /// copies differ, and walking only the first would miss the code in the branch of another target framework. Such a
    /// file is walked once per compilation, so the caller meets the code outside the branches several times and MUST
    /// report a finding there once, by <see cref="ScanTree.Identity"/> and position.
    /// </para>
    /// <para>
    /// A shared file without <c>#if</c> is walked once even where the compilations bind a name in it differently, say
    /// through their own global using aliases: that is rare enough that walking every shared file per compilation is
    /// not worth its cost.
    /// </para>
    /// </summary>
    /// <param name="projectFilter">
    /// Receives a project's id AND name; returning false skips the whole compilation before any of
    /// its trees are touched. Null means every project.
    /// <para>
    /// The id is there because a name does not identify a project: two in different folders can
    /// share one, which is the same reason the ordering below cannot tie-break on name alone. A
    /// filter seeing only names would skip both when just one of them is, say, a test project.
    /// Callers matching user-supplied patterns use the name; callers excluding specific projects
    /// use the id.
    /// </para>
    /// <para>
    /// Filtering belongs HERE rather than in a caller's loop body. The dedupe is first-one-wins, so
    /// a file linked into an excluded project and a wanted one could claim its dedupe slot under
    /// the excluded project and then be discarded by the caller — losing it from the wanted project
    /// entirely. Dropping the whole compilation up front cannot do that. Any <c>continue</c> whose
    /// condition depends only on the compilation (a missing well-known symbol, say) belongs here
    /// for the same reason.
    /// </para>
    /// </param>
    /// <param name="scopeDiscriminator">
    /// An extra dimension on the dedupe key, computed from the project's id and name and the tree alone —
    /// deliberately NOT from a <see cref="ScanTree"/>, because the key is decided before a
    /// <see cref="ScanTree"/> exists (see the dedupe-before-parse note below). "Walk once" means
    /// different things per caller: a linked file has one namespace across compilations but a
    /// DIFFERENT project per compilation, so a caller working in project terms must see it once per
    /// project or it silently loses every project after the first. Null — the common case — dedupes
    /// on tree identity, and walks a file with <c>#if</c> per compilation.
    /// <para>
    /// The id is there for the same reason as in <paramref name="projectFilter"/>: two projects in
    /// different folders can share a name, and a key built from the name alone walks a file they
    /// share in only one of them.
    /// </para>
    /// </param>
    /// <param name="modelFactory">
    /// Test observability seam ONLY; production callers leave it null and get
    /// <see cref="Compilation.GetSemanticModel"/>. It exists so a test can COUNT how many semantic
    /// models a scan creates — the lazy-model design's whole payoff is a count, and a count is not
    /// otherwise observable from outside.
    /// </param>
    /// <param name="rootFactory">
    /// Test observability seam ONLY; production callers leave it null and get
    /// <see cref="SyntaxTree.GetRoot"/>. It exists so a test can COUNT how many roots a scan
    /// realises, which is how "duplicates are never parsed" is pinned.
    /// </param>
    /// <param name="includeGenerated">
    /// Generated trees are skipped by default: most callers report findings a human is expected to
    /// go and fix, and a finding in generated code is noise at best.
    /// <para>
    /// Callers reporting what the program DOES rather than what someone should change must opt in.
    /// DI registration is the motivating case — a registration emitted by a source generator is
    /// every bit as real as a hand-written one, and omitting it makes the answer wrong rather than
    /// merely quieter.
    /// </para>
    /// </param>
    public static IEnumerable<ScanTree> EnumerateTrees(
        LoadedSolution loaded,
        SymbolResolver resolver,
        Func<ProjectId, string, bool>? projectFilter = null,
        Func<ProjectId, string, SyntaxTree, string>? scopeDiscriminator = null,
        Func<Compilation, SyntaxTree, SemanticModel>? modelFactory = null,
        Func<SyntaxTree, CancellationToken, SyntaxNode>? rootFactory = null,
        bool includeGenerated = false,
        CancellationToken cancellationToken = default)
    {
        var walked = new Dictionary<(string Scope, string Identity), Walked>();
        modelFactory ??= static (compilation, tree) => compilation.GetSemanticModel(tree);
        rootFactory ??= static (tree, ct) => tree.GetRoot(ct);

        // Compilations live in a ConcurrentDictionary, whose enumeration order is an implementation
        // detail. Since dedupe is first-one-wins, that order DECIDES which project a linked or
        // multi-targeted file is attributed to — so the same query could report different projects
        // on different runs. Ordering here makes attribution a property of the solution instead.
        //
        // The tiebreak must be stable ACROSS LOADS, which rules out ProjectId.Id: that Guid is
        // minted afresh every time a workspace is opened, so ordering two same-named projects by it
        // is exactly as arbitrary as the dictionary order it replaced. The .csproj path is unique
        // within a solution and survives reloads; assembly name, then the Guid, cover the
        // in-memory workspaces that have no path.
        foreach (var (projectId, compilation) in loaded.Compilations
                     .OrderBy(p => resolver.GetProjectName(p.Key), StringComparer.Ordinal)
                     .ThenBy(p => loaded.Solution.GetProject(p.Key)?.FilePath ?? string.Empty, StringComparer.Ordinal)
                     .ThenBy(p => loaded.Solution.GetProject(p.Key)?.AssemblyName ?? string.Empty, StringComparer.Ordinal)
                     .ThenBy(p => p.Key.Id))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var projectName = resolver.GetProjectName(projectId);
            if (projectFilter is not null && !projectFilter(projectId, projectName))
                continue;

            foreach (var tree in compilation.SyntaxTrees)
            {
                if (!includeGenerated && GeneratedCodeDetector.IsGenerated(tree))
                    continue;

                cancellationToken.ThrowIfCancellationRequested();

                // Dedupe BEFORE parsing. Every input the key needs — project id and name and tree
                // identity — is available without a root (a discriminator that reads the tree pays
                // for that itself), and realising a root is the expensive part: a
                // project multi-targeted across four frameworks presents the same file in four
                // compilations, and deciding the duplicate after building a ScanTree would parse it
                // four times to throw three away.
                var scope = scopeDiscriminator?.Invoke(projectId, projectName, tree) ?? string.Empty;
                var identity = TreeIdentity(tree, cancellationToken);
                if (!walked.TryGetValue((scope, identity), out var earlier))
                    walked[(scope, identity)] = new Walked(tree, projectId);
                else if (!earlier.IsWalkedAgainIn(projectId, cancellationToken))
                    continue;

                var compilationForModel = compilation;
                var treeForModel = tree;
                var model = new Lazy<SemanticModel>(
                    () => modelFactory(compilationForModel, treeForModel));

                yield return new ScanTree(
                    projectId,
                    projectName,
                    compilation,
                    tree,
                    rootFactory(tree, cancellationToken),
                    identity,
                    () => model.Value);
            }
        }
    }

    /// <summary>The compilations that have walked one file, and whether another one has to walk it too.</summary>
    private sealed class Walked(SyntaxTree first, ProjectId firstProject)
    {
        private readonly HashSet<ProjectId> _projects = [firstProject];
        private bool? _isConditional;

        /// <summary>
        /// Asked of the FIRST copy, which is parsed already, and only once a second one turns up: an <c>#if</c> is in
        /// every copy of its file, so a copy that is not going to be walked need not be parsed to find that out.
        /// </summary>
        public bool IsWalkedAgainIn(ProjectId projectId, CancellationToken cancellationToken)
            => (_isConditional ??= HasConditionalDirectives(first, cancellationToken)) && _projects.Add(projectId);
    }

    /// <summary>
    /// Whether the tree holds an <c>#if</c> (every <c>#elif</c> follows one), so compilations with
    /// different preprocessor symbols see different code in it. A <c>#region</c>, <c>#pragma</c> or
    /// <c>#nullable</c> leaves the code the same.
    /// </summary>
    internal static bool HasConditionalDirectives(SyntaxTree tree, CancellationToken cancellationToken)
        => tree.GetRoot(cancellationToken) is CSharpSyntaxNode { ContainsDirectives: true } root
            && root.GetFirstDirective(d => d is IfDirectiveTriviaSyntax) is not null;

    /// <summary>
    /// A stable per-tree key for the walk dedupe. File path when there is one; otherwise a hash of
    /// the tree's own text, because a pathless tree (in-memory documents, some generators) is a
    /// different object in every compilation and would otherwise be walked — and counted — once per
    /// compilation it appears in.
    /// </summary>
    internal static string TreeIdentity(SyntaxTree tree, CancellationToken cancellationToken)
        => string.IsNullOrEmpty(tree.FilePath)
            ? "\0content:" + Convert.ToBase64String(tree.GetText(cancellationToken).GetContentHash().AsSpan())
            : tree.FilePath;
}
