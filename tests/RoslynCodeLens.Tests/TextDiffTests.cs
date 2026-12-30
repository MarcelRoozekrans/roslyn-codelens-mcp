using System.Text;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens;

namespace RoslynCodeLens.Tests;

public class TextDiffTests
{
    private static List<string> Shortened(string original, string changed)
    {
        var text = SourceText.From(original);
        return TextDiff.GetChanges(text, SourceText.From(changed))
            .Select(c => TextDiff.Shorten(text, c))
            .Select(c => $"{c.Span.Start}-{c.Span.End}:{c.NewText}")
            .ToList();
    }

    private static string Applied(string original, string changed, bool shorten)
    {
        var text = SourceText.From(original);
        var changes = TextDiff.GetChanges(text, SourceText.From(changed));
        return text.WithChanges(shorten ? changes.Select(c => TextDiff.Shorten(text, c)) : changes).ToString();
    }

    [Theory]
    [InlineData("a b", "a b")]
    [InlineData("", "")]
    [InlineData("", "x", "0-0:x")]
    [InlineData("x", "", "0-1:")]
    [InlineData("F + F", "G + G", "0-1:G", "4-5:G")]
    [InlineData("a\nb\nc\n", "a\nc\n", "2-4:")]
    [InlineData("a\nc\n", "a\nb\nc\n", "2-2:b\n")]
    [InlineData("a\nx = 1;\n", "a\ny = 1;\nz = 2;\n", "2-3:y", "9-9:z = 2;\n")]
    [InlineData("a;\nb;\nb;\nc;\n", "a;\nb;\nc;\n", "6-9:")]
    [InlineData("a\r\nb\r\n", "a\nb\n", "1-2:", "4-5:")]
    [InlineData("Run(1)", "Run(12)", "5-5:2")]
    [InlineData("no newline", "no newline\n", "10-10:\n")]
    public void GetChanges_CoversOnlyWhatChanged(string original, string changed, params string[] expected)
        => Assert.Equal(expected, Shortened(original, changed));

    [Fact]
    public void GetChanges_CoversWholeWords()
    {
        var change = Assert.Single(TextDiff.GetChanges(SourceText.From("int Both;"), SourceText.From("int Both1;")));

        Assert.Equal(new TextChange(new TextSpan(4, 4), "Both1"), change);
    }

    [Theory]
    [InlineData("\"\U0001F600\"", "\"\U0001F601\"")] // the first half of the pair is the same
    [InlineData("\"\U0001F600\"", "\"\U0001FA00\"")] // the second half is the same
    public void Shorten_KeepsSurrogatePairsWhole(string original, string changed)
    {
        var text = SourceText.From(original);
        var change = TextDiff.Shorten(text, new TextChange(new TextSpan(0, original.Length), changed));

        Assert.Equal(new TextChange(new TextSpan(1, 2), changed.Substring(1, 2)), change);
    }

    [Fact]
    public void GetChanges_RandomTexts_GiveTheChangedTextWithAsFewWordsAsPossible()
    {
        var random = new Random(832);
        for (var run = 0; run < 3000; run++)
        {
            var original = RandomWords(random);
            var changed = RandomWords(random);

            Assert.Equal(changed, Applied(original, changed, shorten: false));
            Assert.Equal(changed, Applied(original, changed, shorten: true));

            AssertSeparate(TextDiff.GetChanges(SourceText.From(original), SourceText.From(changed)));

            // On one line the search runs over the words alone, so its result has to be minimal.
            var changes = TextDiff.GetChanges(SourceText.From(original), SourceText.From(changed));
            Assert.Equal(
                original.Length + changed.Length - 2 * LongestCommonSubsequence(original, changed),
                changes.Sum(c => c.Span.Length + c.NewText!.Length));
        }
    }

    [Fact]
    public void GetChanges_RandomLines_GiveTheChangedText()
    {
        var random = new Random(809);
        for (var run = 0; run < 1000; run++)
        {
            var original = string.Join("\n", Enumerable.Range(0, random.Next(8)).Select(_ => RandomWords(random)));
            var changed = string.Join("\r\n", Enumerable.Range(0, random.Next(8)).Select(_ => RandomWords(random)));

            Assert.Equal(changed, Applied(original, changed, shorten: false));
            Assert.Equal(changed, Applied(original, changed, shorten: true));
            AssertSeparate(TextDiff.GetChanges(SourceText.From(original), SourceText.From(changed)));
        }
    }

    /// <summary>The merge of several target frameworks takes two changes that start together for a conflict.</summary>
    private static void AssertSeparate(IReadOnlyList<TextChange> changes)
    {
        for (var i = 1; i < changes.Count; i++)
        {
            Assert.True(changes[i].Span.Start >= changes[i - 1].Span.End);
            Assert.NotEqual(changes[i - 1].Span.Start, changes[i].Span.Start);
        }
    }

    [Fact]
    public void GetChanges_InPlace_KeepsEveryRenameWhereItIs()
    {
        // Equal lines and words, some renamed to a name that may be in the text already. Moving a
        // change to an equal neighbour gives the same text, but merges wrongly with the change
        // another target framework makes there.
        var random = new Random(801);
        for (var run = 0; run < 3000; run++)
        {
            var original = string.Concat(Enumerable.Range(0, random.Next(1, 9)).Select(_ => $"{"yz"[random.Next(2)]}{"+\n"[random.Next(2)]}"));
            var changed = original.ToCharArray();
            var expected = new List<TextChange>();
            for (var i = 0; i < changed.Length; i++)
            {
                if (changed[i] != 'y' || random.Next(2) == 0)
                    continue;

                changed[i] = 'z';
                expected.Add(new TextChange(new TextSpan(i, 1), "z"));
            }

            Assert.Equal(expected, TextDiff.GetChanges(
                SourceText.From(original), SourceText.From(new string(changed)), inPlace: true));
        }
    }

    [Fact]
    public void GetChanges_TextsWithNothingInCommon_AreOneChange()
    {
        // More differences than the search looks for: the result is still right, as one change.
        var original = string.Concat(Enumerable.Range(0, 6000).Select(i => $"a{i}\n"));
        var changed = string.Concat(Enumerable.Range(0, 6001).Select(i => $"b{i};"));

        Assert.Equal(changed, Applied(original, changed, shorten: true));
        Assert.Single(TextDiff.GetChanges(SourceText.From(original), SourceText.From(changed)));
    }

    [Fact]
    public void GetChanges_EveryLineOfALargeFileChanged_KeepsOneChangePerLine()
    {
        var original = new StringBuilder();
        for (var i = 0; i < 20000; i++)
            original.Append("    int M").Append(i).Append("() => Run();\n");
        var changed = original.ToString().Replace("Run", "Execute", StringComparison.Ordinal);

        var changes = TextDiff.GetChanges(SourceText.From(original.ToString()), SourceText.From(changed));

        Assert.Equal(20000, changes.Count);
        Assert.All(changes, c => Assert.Equal("Execute", c.NewText));
    }

    /// <summary>One-character pieces, so that lengths count words.</summary>
    private static string RandomWords(Random random)
        => string.Concat(Enumerable.Range(0, random.Next(14)).Select(_ => "+-*"[random.Next(3)]));

    private static int LongestCommonSubsequence(string a, string b)
    {
        var lengths = new int[a.Length + 1, b.Length + 1];
        for (var i = 1; i <= a.Length; i++)
        {
            for (var j = 1; j <= b.Length; j++)
            {
                lengths[i, j] = a[i - 1] == b[j - 1]
                    ? lengths[i - 1, j - 1] + 1
                    : Math.Max(lengths[i - 1, j], lengths[i, j - 1]);
            }
        }

        return lengths[a.Length, b.Length];
    }
}
