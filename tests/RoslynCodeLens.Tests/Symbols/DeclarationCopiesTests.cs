using Microsoft.CodeAnalysis;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Symbols;

public class DeclarationCopiesTests
{
    // Types of one name with parts in several files, some of which two frameworks combine differently. A connection can rule
    // out a later one, so the order of the connections decides the groups, and copies of the same places tie.
    [Fact]
    public void Groups_DoNotDependOnTheOrderInWhichCopiesAreAdded()
    {
        var (_, resolver) = RenameTestWorkspace.CreateCompilations(("Demo", "Demo", [], [("Demo/Code.cs", "public class C { }")]));
        ProjectInstance a = Framework("A"), b = Framework("B"), c = Framework("C");
        (ProjectInstance Project, int[] Places)[] copies = [(a, [0, 3]), (b, [0, 2, 5]), (b, [1, 3]), (c, [4, 5]), (c, [2]), (c, [1, 3])];

        var results = Permutations(copies).Select(Describe).Distinct(StringComparer.Ordinal).ToList();

        Assert.Single(results);

        static ProjectInstance Framework(string name) => new(ProjectId.CreateNewId(), "Demo/Demo.csproj", name);

        string Describe(IEnumerable<(ProjectInstance Project, int[] Places)> added)
        {
            var declarations = new DeclarationCopies<string>(resolver);
            foreach (var (project, places) in added)
                declarations.Add(project, places.Select(p => ("bad", p)), signature: null, $"{project.Name}:{string.Join(',', places)}");
            return string.Join(" | ", declarations.Groups().Select(g => string.Join(' ', g.Order(StringComparer.Ordinal))).Order(StringComparer.Ordinal));
        }
    }

    private static IEnumerable<IReadOnlyList<T>> Permutations<T>(IReadOnlyList<T> items)
        => items.Count == 0
            ? [[]]
            : items.SelectMany((item, i) => Permutations(items.Where((_, j) => j != i).ToList()).Select(rest => (IReadOnlyList<T>)[item, .. rest]));
}
