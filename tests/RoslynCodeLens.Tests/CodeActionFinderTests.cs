using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;

namespace RoslynCodeLens.Tests;

/// <summary>The matching of a title, on actions that Roslyn does not offer together in one small file (#905, #911).</summary>
public class CodeActionFinderTests
{
    private sealed class DialogAction(string title) : CodeActionWithOptions
    {
        public override string Title => title;
        public override object? GetOptions(CancellationToken cancellationToken) => null;
        protected override Task<IEnumerable<CodeActionOperation>> ComputeOperationsAsync(object options, CancellationToken cancellationToken)
            => Task.FromResult(Enumerable.Empty<CodeActionOperation>());
    }

    private static CodeAction Action(string title) => CodeAction.Create(title, _ => Task.FromResult<Solution>(null!));

    private static CodeAction Group(string title, params CodeAction[] nested)
        => CodeAction.Create(title, ImmutableArray.Create(nested), isInlinable: false);

    private static readonly CodeAction[] Actions =
    [
        Action("Use block body"),
        Group("Parameter", Group("All", Action("into overload"), Action("here")), Group("One", Action("into overload"))),
        Group("Extract", new DialogAction("Extract interface..."), new DialogAction("Extract base...")),
        Group("Move", new DialogAction("Move to..."), Action("Move up")),
    ];

    [Theory]
    [InlineData("All > into overload", "into overload")]
    [InlineData("Parameter > One > into overload", "into overload")]
    [InlineData("parameter > all > HERE", "here")]
    [InlineData("her", "here")]
    [InlineData("please Use block body here", "Use block body")]
    public void Find_MatchesAPathAndAPartOfATitle(string title, string expected)
    {
        var (action, error) = CodeActionFinder.Find(Actions, title);

        Assert.Null(error);
        Assert.Equal(expected, action!.Title);
    }

    [Theory]
    [InlineData("into overload", "'Parameter > All > into overload', 'Parameter > One > into overload'")]
    [InlineData("Extract", "'Extract' asks for its options in a dialog")]
    [InlineData("Extract base", "'Extract base...' asks for its options in a dialog")]
    [InlineData("Move", "Pass the title of one of its actions: 'Move > Move up'.")]
    [InlineData("run into overload now", "No action found")]
    public void Find_RefusesWithTheReason(string title, string expected)
    {
        var (action, error) = CodeActionFinder.Find(Actions, title);

        Assert.Null(action);
        Assert.Contains(expected, error, StringComparison.Ordinal);
    }
}
