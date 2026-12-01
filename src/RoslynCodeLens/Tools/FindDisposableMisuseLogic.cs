using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.TestDiscovery;

namespace RoslynCodeLens.Tools;

public static class FindDisposableMisuseLogic
{
    private const int SnippetMaxLength = 80;

    public static FindDisposableMisuseResult Execute(LoadedSolution loaded, SymbolResolver source)
    {
        // Both exclusions are made in the projectFilter, which drops a whole compilation before any
        // of its trees are touched — never inside the loop. The scanner's dedupe is first-one-wins,
        // so a tree rejected AFTER it has claimed its dedupe slot is lost from every other
        // compilation holding it too: a linked file shared with a test project would disappear from
        // the production one, and a file in a project whose references failed to load (a real
        // MSBuildWorkspace failure mode) would disappear from the healthy project that also has it.
        //
        // Test projects are excluded by ID, not name, because a name does not identify a project —
        // two in different folders can share one, and a name-based exclusion would drop both.
        var testProjectIds = TestProjectDetector.GetTestProjectIds(loaded.Solution).ToHashSet();

        // With neither disposable interface resolvable there is nothing this tool can recognise, so
        // such a compilation is skipped in full rather than per-tree.
        var projectsWithoutDisposable = loaded.Compilations
            .Where(p => p.Value.GetTypeByMetadataName("System.IDisposable") is null
                     && p.Value.GetTypeByMetadataName("System.IAsyncDisposable") is null)
            .Select(p => p.Key)
            .ToHashSet();

        var violations = new List<DisposableMisuseViolation>();

        // Which trees to walk — once each, generated ones skipped, project attribution
        // deterministic — is SolutionScanner's job; this loop only asks what each node is.
        // Before this, every tree present in more than one compilation (a linked file, or one
        // project multi-targeted across frameworks) was walked once per compilation and its
        // violations counted that many times.
        foreach (var scan in SolutionScanner.EnumerateTrees(
                     loaded, source,
                     projectFilter: (id, _) =>
                         !testProjectIds.Contains(id) && !projectsWithoutDisposable.Contains(id)))
        {
            var projectName = scan.ProjectName;
            // At least one of these is non-null by construction — the projectFilter above dropped
            // every compilation where both were missing. Either may still be null on its own
            // (System.IAsyncDisposable does not exist on older targets), which ImplementsDisposable
            // handles per-interface.
            var idisposable = scan.Compilation.GetTypeByMetadataName("System.IDisposable");
            var iasyncDisposable = scan.Compilation.GetTypeByMetadataName("System.IAsyncDisposable");
            var task = scan.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task");

            // The model must come from the tree's OWN compilation, which is what the scan hands
            // back; binding a tree against any other would resolve nothing.
            var semanticModel = scan.SemanticModel();

            foreach (var methodDecl in scan.Root.DescendantNodes().OfType<MethodDeclarationSyntax>())
            {
                var methodSymbol = semanticModel.GetDeclaredSymbol(methodDecl);
                if (methodSymbol is null || methodSymbol.IsImplicitlyDeclared) continue;

                var containingMethodName = methodSymbol.ContainingType is null
                    ? methodSymbol.Name
                    : $"{methodSymbol.ContainingType.Name}.{methodSymbol.Name}";

                var body = (SyntaxNode?)methodDecl.Body ?? methodDecl.ExpressionBody;
                if (body is null) continue;

                AnalyzeBody(body, semanticModel, idisposable, iasyncDisposable, task,
                    containingMethodName, projectName, violations);
            }
        }

        violations.Sort((a, b) =>
        {
            var bySeverity = ((int)a.Severity).CompareTo((int)b.Severity);
            if (bySeverity != 0) return bySeverity;
            var byPath = string.CompareOrdinal(a.FilePath, b.FilePath);
            if (byPath != 0) return byPath;
            return a.Line.CompareTo(b.Line);
        });

        var byPattern = violations
            .GroupBy(v => v.Pattern.ToString(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        var bySeverity = violations
            .GroupBy(v => v.Severity.ToString(), StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

        var summary = new DisposableMisuseSummary(
            TotalViolations: violations.Count,
            ByPattern: byPattern,
            BySeverity: bySeverity);

        return new FindDisposableMisuseResult(summary, violations);
    }

    private static void AnalyzeBody(
        SyntaxNode body,
        SemanticModel semanticModel,
        INamedTypeSymbol? idisposable,
        INamedTypeSymbol? iasyncDisposable,
        INamedTypeSymbol? task,
        string containingMethodName,
        string projectName,
        List<DisposableMisuseViolation> violations)
    {
        // Pattern 1: local declaration not disposed
        foreach (var localDecl in body.DescendantNodes().OfType<LocalDeclarationStatementSyntax>())
        {
            // Skip `using var x = ...;` declarations.
            if (!localDecl.UsingKeyword.IsKind(SyntaxKind.None))
                continue;

            foreach (var declarator in localDecl.Declaration.Variables)
            {
                if (declarator.Initializer is null) continue;

                var typeInfo = semanticModel.GetTypeInfo(declarator.Initializer.Value);
                if (!ImplementsDisposable(typeInfo.Type, idisposable, iasyncDisposable, task))
                    continue;

                var variableName = declarator.Identifier.Text;
                if (IsDisposalAcknowledged(body, variableName, semanticModel))
                    continue;

                violations.Add(BuildViolation(
                    DisposableMisusePattern.DisposableNotDisposed,
                    DisposableMisuseSeverity.Warning,
                    declarator.GetLocation(),
                    containingMethodName,
                    projectName,
                    Snippet(declarator.ToString())));
            }
        }

        // Pattern 2: bare-expression-statement discard
        foreach (var stmt in body.DescendantNodes().OfType<ExpressionStatementSyntax>())
        {
            if (stmt.Expression is not (ObjectCreationExpressionSyntax or InvocationExpressionSyntax)) continue;

            var typeInfo = semanticModel.GetTypeInfo(stmt.Expression);
            if (!ImplementsDisposable(typeInfo.Type, idisposable, iasyncDisposable, task))
                continue;

            violations.Add(BuildViolation(
                DisposableMisusePattern.DisposableDiscarded,
                DisposableMisuseSeverity.Error,
                stmt.GetLocation(),
                containingMethodName,
                projectName,
                Snippet(stmt.Expression.ToString())));
        }
    }

    // A null `task`, where the compilation has no Task, matches nothing.
    private static bool IsTask(ITypeSymbol type, INamedTypeSymbol? task)
    {
        // A type parameter is a task when one of its constraints is, even beside an IDisposable
        // constraint, `where T : Task, IDisposable`, or through another type parameter,
        // `where U : T`. The compiler drops the constraints that close a cycle, CS0454.
        if (type is ITypeParameterSymbol typeParameter)
        {
            foreach (var constraint in typeParameter.ConstraintTypes)
            {
                if (IsTask(constraint, task)) return true;
            }

            return false;
        }

        for (var current = type; current is not null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, task)) return true;
        }

        return false;
    }

    // Task implements IDisposable, but a task does not need disposing, so Task, Task<T> and any
    // type deriving from Task count as not disposable here, as CA2000 treats them.
    private static bool ImplementsDisposable(
        ITypeSymbol? type,
        INamedTypeSymbol? idisposable,
        INamedTypeSymbol? iasyncDisposable,
        INamedTypeSymbol? task)
    {
        if (type is null) return false;
        if (IsTask(type, task)) return false;

        // A type parameter's AllInterfaces is empty: the interfaces its constraints bring are not in
        // it. So a type parameter is disposable when one of its constraint types is, and a constraint
        // that is itself a type parameter, `where U : T`, is followed the same way. Overrides and
        // explicit implementations report the constraints they inherit. The compiler drops the
        // constraints that close a cycle, CS0454, so the walk ends.
        if (type is ITypeParameterSymbol typeParameter)
        {
            foreach (var constraint in typeParameter.ConstraintTypes)
            {
                if (ImplementsDisposable(constraint, idisposable, iasyncDisposable, task)) return true;
            }

            return false;
        }

        if (idisposable is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(type, idisposable)) return true;
            foreach (var iface in type.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(iface, idisposable)) return true;
            }
        }

        if (iasyncDisposable is not null)
        {
            if (SymbolEqualityComparer.Default.Equals(type, iasyncDisposable)) return true;
            foreach (var iface in type.AllInterfaces)
            {
                if (SymbolEqualityComparer.Default.Equals(iface, iasyncDisposable)) return true;
            }
        }

        return false;
    }

    private static bool IsDisposalAcknowledged(SyntaxNode body, string variableName, SemanticModel semanticModel)
    {
        foreach (var node in body.DescendantNodes())
        {
            // return x;  or  return (X)x;  or  return Wrap(x);
            if (node is ReturnStatementSyntax returnStmt && returnStmt.Expression is not null)
            {
                if (ContainsIdentifier(returnStmt.Expression, variableName))
                    return true;
            }

            if (node is AssignmentExpressionSyntax assignment &&
                assignment.IsKind(SyntaxKind.SimpleAssignmentExpression))
            {
                if (!ContainsIdentifier(assignment.Right, variableName))
                    continue;

                // LHS is `this.field` / `someInstance.field` — ownership transferred to instance.
                if (assignment.Left is MemberAccessExpressionSyntax)
                    return true;

                // LHS is a bare identifier — check if it resolves to an out/ref parameter or a field/property.
                if (assignment.Left is IdentifierNameSyntax leftId)
                {
                    var symbolInfo = semanticModel.GetSymbolInfo(leftId);
                    if (symbolInfo.Symbol is IParameterSymbol param &&
                        param.RefKind is RefKind.Out or RefKind.Ref)
                    {
                        return true;
                    }
                    if (symbolInfo.Symbol is IFieldSymbol or IPropertySymbol)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool ContainsIdentifier(SyntaxNode node, string name)
    {
        if (node is IdentifierNameSyntax id && id.Identifier.Text == name)
            return true;

        foreach (var descendant in node.DescendantNodes().OfType<IdentifierNameSyntax>())
        {
            if (descendant.Identifier.Text == name)
                return true;
        }

        return false;
    }

    private static string Snippet(string source)
    {
        if (source.Length <= SnippetMaxLength) return source;
        return source[..SnippetMaxLength] + "...";
    }

    private static DisposableMisuseViolation BuildViolation(
        DisposableMisusePattern pattern,
        DisposableMisuseSeverity severity,
        Location location,
        string containingMethod,
        string projectName,
        string snippet)
    {
        var span = location.GetLineSpan();
        return new DisposableMisuseViolation(
            Pattern: pattern,
            Severity: severity,
            FilePath: span.Path ?? string.Empty,
            Line: span.StartLinePosition.Line + 1,
            ContainingMethod: containingMethod,
            Project: projectName,
            Snippet: snippet);
    }
}
