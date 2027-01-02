using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests;

/// <summary>
/// The actions inside a group can be applied by their title (#905), and the actions that need a dialog of the IDE are
/// neither listed nor tried (#911).
/// </summary>
public class NestedCodeActionTests
{
    private static readonly string OrderPath = Path.GetFullPath("Demo/Order.cs");

    private readonly LoadedSolution _loaded = RenameTestWorkspace.Create(RenameTestWorkspaceOptions.FrameworkReferences, (OrderPath, """
        namespace Demo;

        public class Order
        {
            public int Add(int line)
            {
                int extra = 5;
                return line + extra;
            }

            public int Count(int line, int count) => line + count;
        }
        """)).Loaded;

    private Task<IReadOnlyList<CodeActionInfo>> ListAsync(int line, int column)
        => GetCodeActionsLogic.ExecuteAsync(_loaded, OrderPath, line, column, endLine: null, endColumn: null, CancellationToken.None);

    private Task<CodeActionResult> PreviewAsync(string title, int line = 7, int column = 21)
        => ApplyCodeActionLogic.ExecuteAsync(
            _loaded, OrderPath, line, column, endLine: null, endColumn: null, title,
            preview: true, force: false, commitToMemory: null, CancellationToken.None);

    private static IEnumerable<CodeActionInfo> Flatten(IEnumerable<CodeActionInfo> actions)
        => actions.SelectMany(a => Flatten(a.NestedActions ?? []).Prepend(a));

    [Theory]
    [InlineData("Convert to hex", "0x")]
    [InlineData("convert to HEX", "0x")]
    [InlineData("Convert number > Convert to binary", "0b101")]
    [InlineData("Introduce constant for '5'", "const int")]
    public async Task NestedAction_IsAppliedByItsTitle(string title, string expected)
    {
        var result = await PreviewAsync(title);

        Assert.True(result.Success, result.ErrorMessage);
        Assert.Contains(result.Edits, e => e.NewText.Contains(expected, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Group_IsRefused_AndNamesItsActions()
    {
        var result = await PreviewAsync("Convert number");

        Assert.False(result.Success);
        Assert.Contains("'Convert number' is a group of actions", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Contains("'Convert number > Convert to binary', 'Convert number > Convert to hex'", result.ErrorMessage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TitleInSeveralGroups_IsRefused_AndTheGroupChoosesOne()
    {
        var ambiguous = await PreviewAsync("into new overload");

        Assert.False(ambiguous.Success);
        Assert.Contains("matches 2 actions", ambiguous.ErrorMessage, StringComparison.Ordinal);

        foreach (var group in new[] { "Introduce parameter for '5'", "Introduce parameter for all occurrences of '5'" })
        {
            Assert.Contains($"'{group} > into new overload'", ambiguous.ErrorMessage, StringComparison.Ordinal);
            var chosen = await PreviewAsync($"{group} > into new overload");
            Assert.True(chosen.Success, chosen.ErrorMessage);
        }
    }

    // Every listed action can be found again by its path, whatever its title.
    [Fact]
    public async Task EveryListedNestedAction_CanBeApplied()
    {
        var groups = (await ListAsync(7, 21)).Where(a => a.NestedActions is not null).ToList();

        Assert.NotEmpty(groups);
        foreach (var group in groups)
        {
            foreach (var action in group.NestedActions!)
            {
                var result = await PreviewAsync($"{group.Title} > {action.Title}");
                Assert.True(result.Success, $"{group.Title} > {action.Title}: {result.ErrorMessage}");
            }
        }
    }

    [Theory]
    [InlineData(3, 1, "Extract interface...")]
    [InlineData(3, 1, "extract interface")]
    [InlineData(3, 1, "Generate overrides...")]
    [InlineData(11, 16, "Change signature...")]
    public async Task ActionThatNeedsADialog_IsNotListed_AndRefused(int line, int column, string title)
    {
        var listed = await ListAsync(line, column);
        var result = await PreviewAsync(title, line, column);

        Assert.NotEmpty(listed);
        Assert.DoesNotContain(Flatten(listed), a => a.Title.Contains(title, StringComparison.OrdinalIgnoreCase));
        Assert.False(result.Success);
        Assert.Contains("dialog of the IDE", result.ErrorMessage, StringComparison.Ordinal);
        Assert.Equal(
            title.StartsWith("Change", StringComparison.Ordinal),
            result.ErrorMessage!.Contains("change_signature", StringComparison.Ordinal));
    }

    [Fact]
    public async Task UnknownTitle_IsNotFound()
    {
        var result = await PreviewAsync("No such action");

        Assert.Equal("No action found matching title 'No such action'", result.ErrorMessage);
    }
}
