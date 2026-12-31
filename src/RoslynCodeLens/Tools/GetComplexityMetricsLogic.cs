using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class GetComplexityMetricsLogic
{
    /// <param name="threshold">
    /// Minimum score to report, applied to whichever metric <paramref name="metric"/> selects.
    /// </param>
    /// <param name="metric">
    /// Which number <paramref name="threshold"/> filters on and the results are sorted by. Both
    /// numbers are reported either way. Defaults to cyclomatic so existing callers are unaffected.
    /// </param>
    /// <param name="excludedProjects">
    /// Projects to leave out. A file linked into several projects gives one row, so a caller that drops the rows of a
    /// project afterwards would lose the member from the other projects too.
    /// </param>
    public static IReadOnlyList<ComplexityMetric> Execute(
        LoadedSolution loaded,
        SymbolResolver resolver,
        string? project,
        int threshold,
        ComplexityMetricKind metric = ComplexityMetricKind.Cyclomatic,
        IReadOnlySet<ProjectId>? excludedProjects = null)
    {
        var filter = ProjectSelector.Create(loaded.Solution, project);

        // One row per member. A file with `#if` is scanned once per compilation and its copies can
        // score differently, so the copy that scores highest gives the row, with all its numbers.
        var rows = new MemberRows(loaded.Solution, resolver, metric);

        // The project filter belongs HERE, not as a `continue` in the loop body. The scanner's
        // dedupe is first-one-wins, so a file linked into an unwanted project could claim its
        // dedupe slot there and then be discarded — losing it from the wanted project entirely.
        // Dropping the whole compilation up front cannot do that.
        //
        // No scopeDiscriminator: complexity is a per-FILE fact, so a file linked into two projects
        // is the same code and must be reported ONCE. (Contrast DiRegistrationScanner, where a
        // registration is a per-project fact and the discriminator is required.) Measured, not
        // reasoned: with `scopeDiscriminator: (_, p, _) => p` added,
        // Two_projects_sharing_a_file_path_are_reported_once reports 2 rows instead of 1.
        //
        // Generated code stays excluded (the scanner default): nobody refactors a generated file.
        foreach (var scanTree in SolutionScanner.EnumerateTrees(
                     loaded, resolver,
                     projectFilter: (id, name) => filter.Matches(name) && excludedProjects?.Contains(id) != true))
        {
            foreach (var member in scanTree.Root.DescendantNodes().OfType<MemberDeclarationSyntax>())
            {
                var bodies = ScoredBodies(member);
                if (bodies.Count == 0)
                    continue;

                // Max across a property's accessors, per metric: the property is one row and
                // the worst accessor is what a reader has to deal with.
                var complexity = bodies.Max(ComplexityCalculator.Calculate);
                var cognitive = 0;
                var maxNesting = 0;
                foreach (var body in bodies)
                {
                    var analysis = CognitiveComplexityCalculator.Analyze(body);
                    cognitive = Math.Max(cognitive, analysis.Cognitive);
                    maxNesting = Math.Max(maxNesting, analysis.MaxNesting);
                }

                var selected = metric == ComplexityMetricKind.Cognitive ? cognitive : complexity;
                if (selected < threshold)
                    continue;

                // Memoised by the scanner, so asking per member builds exactly one model per tree
                // — and none at all for a tree whose members are all filtered out by threshold.
                var symbol = scanTree.SemanticModel().GetDeclaredSymbol(member);
                var lineSpan = member.GetLocation().GetLineSpan();

                rows.Add(scanTree.ProjectId, (scanTree.Identity, NamePosition(member)), symbol, new ComplexityMetric(
                    MemberName(member, symbol),
                    symbol?.ContainingType?.Name ?? "Unknown",
                    complexity,
                    cognitive,
                    maxNesting,
                    lineSpan.Path ?? "",
                    lineSpan.StartLinePosition.Line + 1,
                    scanTree.ProjectName));
            }
        }

        return rows.ToList().OrderByDescending(r => Score(r, metric)).ToList();
    }

    /// <summary>The selected metric's value for one row.</summary>
    internal static int Score(ComplexityMetric metric, ComplexityMetricKind kind)
        => kind == ComplexityMetricKind.Cognitive ? metric.Cognitive : metric.Complexity;

    /// <summary>
    /// One row per member, with the numbers of the compilation where it scores highest. A member of another compilation
    /// is the same one at the same place, by the position of its name, because an attribute or modifier under <c>#if</c>
    /// moves the start of the declaration. It also is with the same signature in another target framework of the project,
    /// which can write it itself, under <c>#if</c> or in a file of its own. Those share the project file; the assembly
    /// name does not tell, because unrelated projects can have the same one. Two members of one compilation are never the
    /// same one, though the comparer takes the members of two extension blocks for it.
    /// </summary>
    private sealed class MemberRows(Solution solution, SymbolResolver resolver, ComplexityMetricKind metric)
    {
        private readonly List<Row> _rows = [];
        private readonly Dictionary<(string Identity, int Position), Row> _byPlace = [];
        private readonly Dictionary<ISymbol, List<Row>> _bySignature = new(new StaticAwareComparer(resolver.SymbolComparer));

        public void Add(ProjectId projectId, (string Identity, int Position) place, ISymbol? symbol, ComplexityMetric measured)
        {
            var projectFile = solution.GetProject(projectId)?.FilePath;

            // The definition part of a partial member has the signature of its implementation, which is a row of its own.
            List<Row> namesakes = [];
            if (symbol is not (null or IMethodSymbol { IsPartialDefinition: true } or IPropertySymbol { IsPartialDefinition: true })
                && !_bySignature.TryGetValue(symbol, out namesakes!))
            {
                _bySignature[symbol] = namesakes = [];
            }

            if (!_byPlace.TryGetValue(place, out var row)
                && (row = namesakes.Find(r => r.IsOfAnotherFramework(projectId, projectFile))) is null)
            {
                _rows.Add(row = new Row(measured));
            }

            row.AddProject(projectId, projectFile);
            _byPlace[place] = row;
            if (!namesakes.Contains(row))
                namesakes.Add(row);
            if (Score(measured, metric) > Score(row.Metric, metric))
                row.Metric = measured;
        }

        public List<ComplexityMetric> ToList() => _rows.ConvertAll(r => r.Metric);

        private sealed class Row(ComplexityMetric metric)
        {
            public ComplexityMetric Metric { get; set; } = metric;

            private readonly HashSet<ProjectId> _projects = [];
            private readonly HashSet<string> _projectFiles = new(StringComparer.Ordinal);

            public void AddProject(ProjectId projectId, string? projectFile)
            {
                _projects.Add(projectId);
                if (projectFile is not null)
                    _projectFiles.Add(projectFile);
            }

            public bool IsOfAnotherFramework(ProjectId projectId, string? projectFile)
                => projectFile is not null && _projectFiles.Contains(projectFile) && !_projects.Contains(projectId);
        }
    }

    /// <summary>Where the name of a member with <see cref="ScoredBodies"/> is, or the keyword or operator in its place.</summary>
    private static int NamePosition(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax method => method.Identifier.SpanStart,
        ConstructorDeclarationSyntax ctor => ctor.Identifier.SpanStart,
        DestructorDeclarationSyntax dtor => dtor.Identifier.SpanStart,
        PropertyDeclarationSyntax property => property.Identifier.SpanStart,
        IndexerDeclarationSyntax indexer => indexer.ThisKeyword.SpanStart,
        OperatorDeclarationSyntax @operator => @operator.OperatorToken.SpanStart,
        ConversionOperatorDeclarationSyntax conversion => conversion.OperatorKeyword.SpanStart,
        _ => member.SpanStart,
    };

    /// <summary>
    /// The syntax to score for a member, or an empty list for members that hold no code (fields,
    /// type declarations, using directives...). Lambdas and local functions are not members, so
    /// they are scored as part of the member that contains them rather than becoming their own
    /// rows — the question this tool answers is "which member do I refactor".
    /// </summary>
    private static IReadOnlyList<SyntaxNode> ScoredBodies(MemberDeclarationSyntax member) => member switch
    {
        MethodDeclarationSyntax
            or ConstructorDeclarationSyntax
            or DestructorDeclarationSyntax
            or OperatorDeclarationSyntax
            or ConversionOperatorDeclarationSyntax => [member],

        // A property or indexer is one row scored by its worst accessor. Accessors without a body
        // (an auto-property) hold no code, so such a member yields nothing rather than a row of 1.
        PropertyDeclarationSyntax { ExpressionBody: { } body } => [body],
        IndexerDeclarationSyntax { ExpressionBody: { } body } => [body],
        BasePropertyDeclarationSyntax { AccessorList: { } accessors } and (PropertyDeclarationSyntax or IndexerDeclarationSyntax) =>
            [.. accessors.Accessors.Where(a => a.Body is not null || a.ExpressionBody is not null)],

        _ => [],
    };

    /// <summary>
    /// A constructor's symbol is named <c>.ctor</c>, which is not what a caller wants to read; the
    /// other tools render one as its type name, so this does too.
    /// </summary>
    private static string MemberName(MemberDeclarationSyntax member, ISymbol? symbol) => member switch
    {
        ConstructorDeclarationSyntax ctor => ctor.Identifier.Text,
        DestructorDeclarationSyntax dtor => $"~{dtor.Identifier.Text}",
        _ => symbol?.Name ?? (member as MethodDeclarationSyntax)?.Identifier.Text ?? "Unknown",
    };
}
