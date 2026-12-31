using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;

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
        // The key is the position of the member's name: an attribute or modifier under `#if` moves
        // the start of the declaration.
        var rows = new Dictionary<(string Identity, int Position), ComplexityMetric>();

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

                var key = (scanTree.Identity, NamePosition(member));
                if (rows.TryGetValue(key, out var earlier) && Score(earlier, metric) >= selected)
                    continue;

                // Memoised by the scanner, so asking per member builds exactly one model per tree
                // — and none at all for a tree whose members are all filtered out by threshold.
                var symbol = scanTree.SemanticModel().GetDeclaredSymbol(member);
                var lineSpan = member.GetLocation().GetLineSpan();

                rows[key] = new ComplexityMetric(
                    MemberName(member, symbol),
                    symbol?.ContainingType?.Name ?? "Unknown",
                    complexity,
                    cognitive,
                    maxNesting,
                    lineSpan.Path ?? "",
                    lineSpan.StartLinePosition.Line + 1,
                    scanTree.ProjectName);
            }
        }

        return rows.Values.OrderByDescending(r => Score(r, metric)).ToList();
    }

    /// <summary>The selected metric's value for one row.</summary>
    internal static int Score(ComplexityMetric metric, ComplexityMetricKind kind)
        => kind == ComplexityMetricKind.Cognitive ? metric.Cognitive : metric.Complexity;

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
