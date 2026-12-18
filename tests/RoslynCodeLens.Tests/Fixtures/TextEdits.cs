using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Tests.Fixtures;

/// <summary>
/// Applies the <see cref="TextEdit"/>s a rewriting tool returns, so a test checks the text they
/// produce instead of how the change was split into edits. Edits use 1-based lines and columns
/// against the original text, as the tools report them.
/// </summary>
internal static class TextEdits
{
    public static string Apply(string original, IEnumerable<TextEdit> edits)
    {
        var text = SourceText.From(original);
        var changes = edits
            .Select(e => new TextChange(
                TextSpan.FromBounds(
                    text.Lines[e.StartLine - 1].Start + e.StartColumn - 1,
                    text.Lines[e.EndLine - 1].Start + e.EndColumn - 1),
                e.NewText))
            .OrderBy(c => c.Span.Start);
        return text.WithChanges(changes).ToString();
    }

    /// <summary>The text of each changed file after its edits, ordered by path.</summary>
    public static IEnumerable<(string FilePath, string Text)> ApplyPerFile(
        IEnumerable<TextEdit> edits, Func<string, string> originalOf)
        => edits
            .GroupBy(e => e.FilePath, StringComparer.Ordinal)
            .OrderBy(g => g.Key, StringComparer.Ordinal)
            .Select(g => (g.Key, Apply(originalOf(g.Key), g)));
}
