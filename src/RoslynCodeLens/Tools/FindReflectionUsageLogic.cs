using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Analysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;

namespace RoslynCodeLens.Tools;

public static class FindReflectionUsageLogic
{
    private static readonly Dictionary<string, string> ReflectionMethodsMap = new(StringComparer.Ordinal)
    {
        ["GetType"] = "dynamic_instantiation",
        ["CreateInstance"] = "dynamic_instantiation",
        ["Invoke"] = "method_invoke",
        ["GetMethod"] = "method_invoke",
        ["GetTypes"] = "assembly_scan",
        ["GetExportedTypes"] = "assembly_scan",
        ["GetCustomAttributes"] = "attribute_discovery",
        ["GetCustomAttribute"] = "attribute_discovery"
    };

    private static readonly HashSet<string> ReflectionNamespaces = new(StringComparer.Ordinal)
    {
        "System.Type",
        "System.Activator"
    };

    public static IReadOnlyList<ReflectionUsage> Execute(LoadedSolution loaded, SymbolResolver resolver, string? symbol)
    {
        var results = new List<ReflectionUsage>();
        var projectFiles = loaded.Solution.Projects.ToDictionary(p => p.Id, p => ProjectInstance.Of(p).File);
        // A file with `#if` is scanned once per compilation, and a linked file once per project. What the copies share is
        // one finding. The place is that of the method name, because the calls of a chain all start at the same one. The
        // code is part of it, because `#if` can give one call another argument or receiver.
        var seen = new HashSet<(string Owner, string File, LinePosition Place, string Code)>();

        // Generated code is read too: reflection in it is as real as in any other code. Two projects, or two target
        // frameworks of one, can each generate their own document at the same path, so each version is scanned.
        foreach (var scan in SolutionScanner.EnumerateTrees(
                     loaded, resolver,
                     scopeDiscriminator: (id, _, tree) => IsProjectDocument(id, tree)
                         ? projectFiles[id]
                         : $"{projectFiles[id]}\0{Convert.ToBase64String(tree.GetText().GetContentHash().AsSpan())}",
                     includeGenerated: true))
        {
            // A path names one file for all projects, except that of a generated document.
            var owner = IsProjectDocument(scan.ProjectId, scan.Tree) ? "" : projectFiles[scan.ProjectId];
            foreach (var invocation in scan.Root.DescendantNodes().OfType<InvocationExpressionSyntax>())
            {
                if (invocation.Expression is not MemberAccessExpressionSyntax memberAccess)
                    continue;

                var methodName = memberAccess.Name.Identifier.Text;
                if (!ReflectionMethodsMap.TryGetValue(methodName, out var kind))
                    continue;

                if (scan.SemanticModel().GetSymbolInfo(invocation).Symbol is not IMethodSymbol methodSymbol)
                    continue;

                var containingType = methodSymbol.ContainingType?.ToDisplayString();
                if (containingType == null || !IsReflectionType(containingType))
                    continue;

                var compiled = WithoutOtherBranches(invocation);
                var target = ExtractTarget(compiled);
                var snippet = compiled.ToString();
                if (symbol != null && !snippet.Contains(symbol, StringComparison.Ordinal) && !target.Contains(symbol, StringComparison.Ordinal))
                    continue;

                var place = scan.Tree.GetLineSpan(memberAccess.Name.Span).StartLinePosition;
                if (!seen.Add((owner, scan.Identity, place, snippet)))
                    continue;

                var lineSpan = scan.Tree.GetLineSpan(invocation.Span);
                var file = lineSpan.Path;
                results.Add(new ReflectionUsage(
                    kind, target, file, lineSpan.StartLinePosition.Line + 1, snippet, resolver.IsGenerated(file)));
            }
        }

        return results;

        bool IsProjectDocument(ProjectId id, SyntaxTree tree)
            => resolver.IsProjectDocument(loaded.Compilations[id].Assembly, tree.FilePath);
    }

    // The call as the framework compiles it. When a branch begins or ends inside it, only its code is left: no directives, no
    // comments and nothing of the branches that the framework leaves out, so that versions with the same code are equal.
    private static InvocationExpressionSyntax WithoutOtherBranches(InvocationExpressionSyntax invocation)
    {
        if (!invocation.ContainsDirectives
            || !invocation.WithoutTrivia().DescendantTrivia().Any(t => t.Kind()
                is SyntaxKind.IfDirectiveTrivia or SyntaxKind.ElifDirectiveTrivia or SyntaxKind.ElseDirectiveTrivia
                or SyntaxKind.EndIfDirectiveTrivia))
        {
            return invocation;
        }

        return invocation
            .ReplaceTrivia(invocation.DescendantTrivia(), static (_, _) => default)
            .NormalizeWhitespace();
    }

    private static bool IsReflectionType(string containingType)
    {
        if (ReflectionNamespaces.Contains(containingType))
            return true;

        if (containingType.StartsWith("System.Reflection.", StringComparison.Ordinal))
            return true;

        return false;
    }

    private static string ExtractTarget(InvocationExpressionSyntax invocation)
    {
        var args = invocation.ArgumentList.Arguments;
        if (args.Count > 0)
        {
            var firstArg = args[0].Expression;
            if (firstArg is LiteralExpressionSyntax literal)
                return literal.Token.ValueText;

            return firstArg.ToString();
        }

        return "";
    }
}
