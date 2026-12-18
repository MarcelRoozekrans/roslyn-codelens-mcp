using System.Collections;
using System.Collections.Generic;

namespace TestLib;

// Issue #747: find_callers and find_references on Bag.GetEnumerator must keep a foreach over IEnumerable<int>, which a
// Bag can be behind, and drop a foreach over IEnumerable<string>, which no Bag can reach.
public sealed class CallerBag : IEnumerable<int>
{
    private readonly List<int> items = new() { 1, 2, 3 };

    public IEnumerator<int> GetEnumerator() => items.GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public static class CallerBagUsers
{
    public static int SumBag(CallerBag bag)
    {
        var total = 0;
        foreach (var i in bag)
        {
            total += i;
        }

        return total;
    }

    public static int CountSequence(IEnumerable<string> seq)
    {
        var n = 0;
        foreach (var s in seq) n += s.Length;
        return n;
    }

    public static int CountInts(IEnumerable<int> seq)
    {
        var n = 0;
        foreach (var s in seq) n += s;
        return n;
    }
}
