using System.Runtime.InteropServices;
using Microsoft.CodeAnalysis.Text;

namespace RoslynCodeLens;

/// <summary>
/// The changes between two texts, computed from the texts alone, so that equal texts always give
/// equal changes. Roslyn's <c>Document.GetTextChangesAsync</c> compares syntax trees instead, and
/// takes two nodes for equal only when they are one object. Its result therefore depends on what
/// its process-wide caches happen to share (#809), and on the preprocessor symbols: a region that
/// one target framework leaves out is a single piece of disabled text there (#832).
/// </summary>
internal static class TextDiff
{
    /// <summary>
    /// The most insertions and deletions searched for in one direction before a stretch counts as
    /// rewritten. It bounds the time for texts that have next to nothing in common.
    /// </summary>
    private const int MaxSearchDepth = 4096;

    /// <summary>
    /// The changes that turn <paramref name="original"/> into <paramref name="changed"/>, in order.
    /// Each covers whole words, so two changes to one word always cover the same span; use
    /// <see cref="Shorten"/> to leave out the characters a change keeps. Lines are compared first,
    /// then the words of the lines that differ.
    /// <para>
    /// The shortest diff can place a change elsewhere: renaming the first of two equal lines is also
    /// an insertion above and a deletion below. The text is the same, but merged with another
    /// change it is wrong. Set <paramref name="inPlace"/> for changes that are merged: lines, or the
    /// words of a line, are then compared by position when there are as many as before, as after a
    /// rename.
    /// </para>
    /// </summary>
    public static List<TextChange> GetChanges(SourceText original, SourceText changed, bool inPlace = false)
    {
        var changes = new List<TextChange>();
        if (original.ContentEquals(changed))
            return changes;

        var oldText = original.ToString();
        var newText = changed.ToString();
        var oldLines = Split(oldText, 0, oldText.Length, LineEnd);
        var newLines = Split(newText, 0, newText.Length, LineEnd);

        foreach (var hunk in Compare(oldText, oldLines, newText, newLines, inPlace))
        {
            var oldCount = hunk.OldEnd - hunk.OldStart;
            if (oldCount == hunk.NewEnd - hunk.NewStart)
            {
                // Lines changed in place, which is what a rename does: pair them, so the cost
                // stays low however many there are.
                for (var i = 0; i < oldCount; i++)
                {
                    AddWordChanges(
                        changes,
                        oldText, oldLines[hunk.OldStart + i], oldLines[hunk.OldStart + i + 1],
                        newText, newLines[hunk.NewStart + i], newLines[hunk.NewStart + i + 1], inPlace);
                }
                continue;
            }

            AddWordChanges(
                changes,
                oldText, oldLines[hunk.OldStart], oldLines[hunk.OldEnd],
                newText, newLines[hunk.NewStart], newLines[hunk.NewEnd], inPlace);
        }

        return changes;
    }

    /// <summary>
    /// <paramref name="change"/> without the characters it keeps at its start and end. A surrogate
    /// pair is not split, because half of one is not valid text.
    /// </summary>
    public static TextChange Shorten(SourceText original, TextChange change)
    {
        var oldText = original.ToString(change.Span);
        var newText = change.NewText ?? "";
        var max = Math.Min(oldText.Length, newText.Length);

        var start = 0;
        while (start < max && oldText[start] == newText[start])
            start++;
        if (start > 0 && char.IsHighSurrogate(oldText[start - 1]))
            start--;

        var end = 0;
        while (end < max - start && oldText[oldText.Length - end - 1] == newText[newText.Length - end - 1])
            end++;
        if (end > 0 && char.IsLowSurrogate(oldText[oldText.Length - end]))
            end--;

        return new TextChange(
            TextSpan.FromBounds(change.Span.Start + start, change.Span.End - end),
            newText.Substring(start, newText.Length - start - end));
    }

    private static void AddWordChanges(
        List<TextChange> changes,
        string oldText, int oldStart, int oldEnd, string newText, int newStart, int newEnd, bool inPlace)
    {
        var oldWords = Split(oldText, oldStart, oldEnd, WordEnd);
        var newWords = Split(newText, newStart, newEnd, WordEnd);
        foreach (var hunk in Compare(oldText, oldWords, newText, newWords, inPlace))
        {
            changes.Add(new TextChange(
                TextSpan.FromBounds(oldWords[hunk.OldStart], oldWords[hunk.OldEnd]),
                newText[newWords[hunk.NewStart]..newWords[hunk.NewEnd]]));
        }
    }

    /// <summary>The start of every piece, followed by <paramref name="end"/>.</summary>
    private static List<int> Split(string text, int start, int end, Func<string, int, int, int> endOf)
    {
        var bounds = new List<int> { start };
        while (start < end)
        {
            start = endOf(text, start, end);
            bounds.Add(start);
        }

        return bounds;
    }

    private static int LineEnd(string text, int start, int end)
    {
        var newline = text.IndexOf('\n', start, end - start);
        return newline < 0 ? end : newline + 1;
    }

    /// <summary>A word is a run of identifier characters, a run of blanks, a line break, or one other character.</summary>
    private static int WordEnd(string text, int start, int end)
    {
        var first = text[start];
        var next = start + 1;
        if (IsIdentifierPart(first))
        {
            while (next < end && IsIdentifierPart(text[next]))
                next++;
        }
        else if (IsBlank(first))
        {
            while (next < end && IsBlank(text[next]))
                next++;
        }
        else if (next < end && (first == '\r' && text[next] == '\n' || char.IsSurrogatePair(first, text[next])))
        {
            next++;
        }

        return next;
    }

    private static bool IsIdentifierPart(char c) => c == '_' || char.IsLetterOrDigit(c);

    private static bool IsBlank(char c) => c is ' ' or '\t';

    /// <summary>Pieces <c>[OldStart, OldEnd)</c> of the one text became <c>[NewStart, NewEnd)</c> of the other.</summary>
    [StructLayout(LayoutKind.Auto)]
    private readonly record struct Hunk(int OldStart, int OldEnd, int NewStart, int NewEnd);

    private static List<Hunk> Compare(string oldText, List<int> oldBounds, string newText, List<int> newBounds, bool inPlace)
    {
        // Equal pieces get equal numbers, so the search below compares integers.
        var numbers = new Dictionary<string, int>(StringComparer.Ordinal);
        var search = new Search(Number(oldText, oldBounds, numbers), Number(newText, newBounds, numbers), inPlace);
        return search.Run();
    }

    private static int[] Number(string text, List<int> bounds, Dictionary<string, int> numbers)
    {
        var result = new int[bounds.Count - 1];
        for (var i = 0; i < result.Length; i++)
        {
            var piece = text[bounds[i]..bounds[i + 1]];
            if (!numbers.TryGetValue(piece, out var number))
                numbers[piece] = number = numbers.Count;
            result[i] = number;
        }

        return result;
    }

    /// <summary>
    /// Myers' O(ND) difference algorithm in its linear-space form: find a point halfway the
    /// shortest edit script by searching from both ends, then solve the two halves.
    /// </summary>
    private sealed class Search(int[] oldItems, int[] newItems, bool inPlace)
    {
        private readonly bool[] _deleted = new bool[oldItems.Length];
        private readonly bool[] _inserted = new bool[newItems.Length];

        // The furthest old position reached on each diagonal (old - new), from the start and from
        // the end. Diagonals run from -new.Length to old.Length, with one spare on each side.
        private readonly int[] _forward = new int[oldItems.Length + newItems.Length + 3];
        private readonly int[] _backward = new int[oldItems.Length + newItems.Length + 3];
        private readonly int _zero = newItems.Length + 1;

        public List<Hunk> Run()
        {
            if (inPlace && oldItems.Length == newItems.Length)
            {
                for (var i = 0; i < oldItems.Length; i++)
                    _deleted[i] = _inserted[i] = oldItems[i] != newItems[i];
            }
            else
            {
                Mark(0, oldItems.Length, 0, newItems.Length);
            }

            var hunks = new List<Hunk>();
            int o = 0, n = 0;
            while (o < oldItems.Length || n < newItems.Length)
            {
                int oldStart = o, newStart = n;
                while (o < oldItems.Length && _deleted[o])
                    o++;
                while (n < newItems.Length && _inserted[n])
                    n++;
                if (o > oldStart || n > newStart)
                {
                    var slide = SlideOf(oldStart, o, newStart, n);
                    o += slide;
                    n += slide;
                    hunks.Add(new Hunk(oldStart + slide, o, newStart + slide, n));
                    continue;
                }

                o++;
                n++;
            }

            return hunks;
        }

        /// <summary>
        /// How far a pure insertion or deletion can move down without changing the result. An added
        /// line then reads as <c>z = 2;\n</c> instead of <c>;\nz = 2</c>. It stays where it is when it
        /// would touch the next change, since those would no longer be two separate changes.
        /// </summary>
        private int SlideOf(int oldStart, int oldEnd, int newStart, int newEnd)
        {
            if (oldStart < oldEnd && newStart < newEnd)
                return 0;

            var (items, start) = oldStart < oldEnd ? (oldItems, oldStart) : (newItems, newStart);
            var end = oldStart < oldEnd ? oldEnd : newEnd;
            var slide = 0;
            while (true)
            {
                var atEnd = oldEnd + slide == oldItems.Length && newEnd + slide == newItems.Length;
                if (!atEnd && (oldEnd + slide == oldItems.Length || newEnd + slide == newItems.Length
                    || _deleted[oldEnd + slide] || _inserted[newEnd + slide]))
                {
                    return 0;
                }

                if (atEnd || items[start + slide] != items[end + slide])
                    return slide;

                slide++;
            }
        }

        private void Mark(int oldStart, int oldEnd, int newStart, int newEnd)
        {
            while (oldStart < oldEnd && newStart < newEnd && oldItems[oldStart] == newItems[newStart])
            {
                oldStart++;
                newStart++;
            }

            while (oldStart < oldEnd && newStart < newEnd && oldItems[oldEnd - 1] == newItems[newEnd - 1])
            {
                oldEnd--;
                newEnd--;
            }

            if (oldStart == oldEnd || newStart == newEnd
                || !TryFindMiddle(oldStart, oldEnd, newStart, newEnd, out var oldMiddle, out var newMiddle))
            {
                Array.Fill(_deleted, true, oldStart, oldEnd - oldStart);
                Array.Fill(_inserted, true, newStart, newEnd - newStart);
                return;
            }

            Mark(oldStart, oldMiddle, newStart, newMiddle);
            Mark(oldMiddle, oldEnd, newMiddle, newEnd);
        }

        /// <summary>
        /// A point on a shortest path from the start to the end of the two stretches, which are not
        /// empty and differ in their first and in their last item. False when the search gives up.
        /// </summary>
        private bool TryFindMiddle(
            int oldStart, int oldEnd, int newStart, int newEnd, out int oldMiddle, out int newMiddle)
        {
            var first = oldStart - newStart;
            var last = oldEnd - newEnd;
            var lowest = oldStart - newEnd;
            var highest = oldEnd - newStart;
            var meetsForward = ((last - first) & 1) != 0;

            _forward[_zero + first + 1] = oldStart;
            _backward[_zero + last - 1] = oldEnd;

            for (var depth = 0; depth <= MaxSearchDepth; depth++)
            {
                for (var k = first - depth; k <= first + depth; k += 2)
                {
                    if (k < lowest || k > highest)
                        continue;

                    var down = k == first - depth || k == lowest
                        || (k != first + depth && k != highest && _forward[_zero + k - 1] < _forward[_zero + k + 1]);
                    var o = down ? _forward[_zero + k + 1] : _forward[_zero + k - 1] + 1;
                    while (o < oldEnd && o - k < newEnd && oldItems[o] == newItems[o - k])
                        o++;
                    _forward[_zero + k] = o;

                    if (meetsForward && k > last - depth && k < last + depth && _backward[_zero + k] <= o)
                    {
                        oldMiddle = o;
                        newMiddle = o - k;
                        return true;
                    }
                }

                for (var k = last - depth; k <= last + depth; k += 2)
                {
                    if (k < lowest || k > highest)
                        continue;

                    var up = k == last + depth || k == highest
                        || (k != last - depth && k != lowest && _backward[_zero + k - 1] < _backward[_zero + k + 1]);
                    var o = up ? _backward[_zero + k - 1] : _backward[_zero + k + 1] - 1;
                    while (o > oldStart && o - k > newStart && oldItems[o - 1] == newItems[o - k - 1])
                        o--;
                    _backward[_zero + k] = o;

                    if (!meetsForward && k >= first - depth && k <= first + depth && o <= _forward[_zero + k])
                    {
                        oldMiddle = o;
                        newMiddle = o - k;
                        return true;
                    }
                }
            }

            oldMiddle = newMiddle = 0;
            return false;
        }
    }
}
