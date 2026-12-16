using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// The size of a class or struct as <c>find_large_classes</c>, <c>find_god_objects</c> and <c>get_project_health</c>
/// report it, so that the tools give one type the same member and line counts.
/// </summary>
public static class TypeSizeMetrics
{
    /// <summary>
    /// Counts the members a type declares. A property, indexer or event counts once, together with its accessors, and
    /// the members of a C# 14 extension block count as members of the static class that holds it.
    /// </summary>
    public static int CountMembers(INamedTypeSymbol type)
    {
        var count = 0;
        foreach (var m in type.GetMembers())
        {
            // An accessor written as `get;`, `set;`, `init;`, `add`, `remove` or as an expression body is declared, but
            // it is part of its property, indexer or event, which counts once.
            if (m.IsImplicitlyDeclared || m is IMethodSymbol { AssociatedSymbol: not null })
                continue;

            // A C# 14 extension block groups members of its static class. It is not a class or struct, so it is never
            // reported on its own: its members count here, and the block itself doesn't.
            count += m is INamedTypeSymbol { IsExtension: true } block ? CountMembers(block) : 1;
        }
        return count;
    }

    /// <summary>
    /// Counts the lines of every declaration of a type. A 400-line partial split into two 200-line files is just as
    /// much code to maintain as a single 400-line file.
    /// </summary>
    public static int CountLines(INamedTypeSymbol type)
    {
        var total = 0;
        foreach (var syntaxRef in type.DeclaringSyntaxReferences)
        {
            var lineSpan = syntaxRef.SyntaxTree.GetLineSpan(syntaxRef.Span);
            total += lineSpan.EndLinePosition.Line - lineSpan.StartLinePosition.Line + 1;
        }
        return total;
    }
}
