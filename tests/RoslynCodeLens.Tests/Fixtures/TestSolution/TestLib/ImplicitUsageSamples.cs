using System.Collections;
using System.Runtime.CompilerServices;

namespace TestLib.ImplicitUsage;

// Members that only a language construct calls. The compiler binds each one by pattern, so no
// identifier at the use site names it, and find_unused_symbols must still count it as used.
// NeverUsed members are controls: nothing calls them, so they must stay reported.
// ImplicitUsageConsumer below, and TestLib2's ImplicitUsageCrossProject, are the only code that
// touches these types.

// foreach over a pattern-based enumerable.
public readonly struct PatternItems
{
    public PatternEnumerator GetEnumerator() => new();

    public void NeverUsed() { }
}

public readonly struct PatternEnumerator
{
    public int Current => 0;

    public bool MoveNext() => false;
}

// A ref struct enumerator may expose Dispose by pattern instead of implementing IDisposable.
public readonly struct RefItems
{
    public RefEnumerator GetEnumerator() => new();
}

public readonly ref struct RefEnumerator
{
    public int Current => 0;

    public bool MoveNext() => false;

    public void Dispose() { }
}

// A generic type: the foreach binds the members of GenericItems<int>, not of GenericItems<T>.
public sealed class GenericItems<T>
{
    public Enumerator GetEnumerator() => new();

    public readonly struct Enumerator
    {
        public T Current => default!;

        public bool MoveNext() => false;
    }
}

// GetEnumerator declared on the base type of the enumerated type.
public class ItemsBase
{
    public PatternEnumerator GetEnumerator() => new();
}

public sealed class DerivedItems : ItemsBase;

// Enumerated only by TestLib2, so the foreach binds it from another compilation.
public sealed class CrossProjectItems
{
    public PatternEnumerator GetEnumerator() => new();
}

// An extension GetEnumerator. Its static class is never reported, but the enumerator is.
public sealed class Countdown;

public readonly struct CountdownEnumerator
{
    public int Current => 0;

    public bool MoveNext() => false;
}

public static class CountdownExtensions
{
    public static CountdownEnumerator GetEnumerator(this Countdown countdown) => new();
}

// await foreach over a pattern-based async enumerable.
public sealed class AsyncItems
{
    public AsyncItemsEnumerator GetAsyncEnumerator() => new();
}

public sealed class AsyncItemsEnumerator
{
    public int Current => 0;

    public ValueTask<bool> MoveNextAsync() => ValueTask.FromResult(false);

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

// await on a custom awaitable.
public sealed class CustomAwaitable
{
    public CustomAwaiter GetAwaiter() => new();

    public void NeverUsed() { }
}

public sealed class CustomAwaiter : INotifyCompletion
{
    public bool IsCompleted => true;

    public int GetResult() => 0;

    public void OnCompleted(Action continuation) => continuation();
}

// using with pattern-based Dispose and DisposeAsync.
public readonly ref struct PooledBuffer
{
    public void Dispose() { }
}

public sealed class AsyncResource
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;

    public void NeverUsed() { }
}

public class AsyncScopeBase
{
    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}

public sealed class AsyncScope : AsyncScopeBase;

public sealed class Session : IDisposable
{
    public void Dispose() { }
}

// Deconstruction: declaration, assignment to existing variables, nested, foreach, positional pattern.
public sealed class Pair
{
    public void Deconstruct(out int first, out int second) => (first, second) = (1, 2);

    public void NeverUsed() { }
}

public sealed class Coordinates
{
    public void Deconstruct(out int x, out int y) => (x, y) = (3, 4);
}

public sealed class Segment
{
    public void Deconstruct(out int length, out Point end) => (length, end) = (5, new Point());
}

public sealed class Point
{
    public void Deconstruct(out int x, out int y) => (x, y) = (6, 7);
}

public sealed class Entry
{
    public void Deconstruct(out string key, out int value) => (key, value) = ("k", 8);
}

public sealed class Shape
{
    public void Deconstruct(out int sides, out int size) => (sides, size) = (3, 9);
}

// Collection initializer, including a complex element initializer that binds the second Add.
public sealed class Bag : IEnumerable<int>
{
    public void Add(int item) { }

    public void Add(string key, int value) { }

    public void NeverUsed() { }

    public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

// LINQ query syntax over a type with instance query methods.
public sealed class Query<T>
{
    public Query<TResult> Cast<TResult>() => new();

    public Query<T> Where(Func<T, bool> predicate) => this;

    public Query<TResult> Select<TResult>(Func<T, TResult> selector) => new();

    public Query<TResult> SelectMany<TCollection, TResult>(
        Func<T, Query<TCollection>> collectionSelector, Func<T, TCollection, TResult> resultSelector) => new();

    public Query<TResult> Join<TInner, TKey, TResult>(
        Query<TInner> inner, Func<T, TKey> outerKeySelector, Func<TInner, TKey> innerKeySelector,
        Func<T, TInner, TResult> resultSelector) => new();

    public Query<T> OrderBy<TKey>(Func<T, TKey> keySelector) => this;

    public Query<T> ThenByDescending<TKey>(Func<T, TKey> keySelector) => this;

    public Query<Query<T>> GroupBy<TKey>(Func<T, TKey> keySelector) => new();

    public void NeverUsed() { }
}

// fixed over a type that exposes GetPinnableReference.
public sealed class PinnableBuffer
{
    private readonly int[] _items = new int[1];

    public ref int GetPinnableReference() => ref _items[0];

    public void NeverUsed() { }
}

// x[i], x?[i] and an indexer in an object initializer bind the indexer. x[^1] binds this[int]
// and Length, x[1..] binds Slice and Count.
public sealed class Row
{
    public int this[int index] => index;

    public void NeverUsed() { }
}

public sealed class Table
{
    public int this[int row, int column] => row + column;
}

public sealed class Labels
{
    public string this[string key]
    {
        get => key;
        set { }
    }
}

public sealed class Ring
{
    public int Length => 1;

    public int this[int index] => index;
}

public sealed class Ribbon
{
    public int Count => 1;

    public Ribbon Slice(int start, int length) => this;
}

// An interpolated string passed to a handler parameter binds the handler's constructor,
// AppendLiteral and AppendFormatted.
[InterpolatedStringHandler]
public ref struct TraceHandler
{
    public TraceHandler(int literalLength, int formattedCount) { }

    public void AppendLiteral(string value) { }

    public void AppendFormatted<T>(T value) { }

    public void NeverUsed() { }
}

public static class Tracer
{
    public static void Write(TraceHandler handler) { }
}

// A collection expression binds Add for each element of a collection type, and the create
// method of a CollectionBuilder type. The builder names its method with a string, because a
// nameof would count as a use by name.
public sealed class Shelf : IEnumerable<int>
{
    public void Add(int item) { }

    public void NeverUsed() { }

    public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

[CollectionBuilder(typeof(StackBuilder), "Create")]
public sealed class BuiltStack : IEnumerable<int>
{
    public IEnumerator<int> GetEnumerator() => Enumerable.Empty<int>().GetEnumerator();

    IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
}

public static class StackBuilder
{
    public static BuiltStack Create(ReadOnlySpan<int> items) => new();

    public static void NeverUsed() { }
}

public static class ImplicitUsageConsumer
{
    public static async Task RunAsync(AsyncScope scope)
    {
        await foreach (var item in new AsyncItems()) { }

        _ = await new CustomAwaitable();

        await using (var resource = new AsyncResource()) { }
        await using (scope) { }
    }

    public static void Run(object shape)
    {
        foreach (var item in new PatternItems()) { }
        foreach (var item in new RefItems()) { }
        foreach (var item in new GenericItems<int>()) { }
        foreach (var item in new DerivedItems()) { }
        foreach (var item in new Countdown()) { }

        using var buffer = new PooledBuffer();
        using (new Session()) { }

        var (first, second) = new Pair();
        int x, y;
        (x, y) = new Coordinates();
        var (length, (endX, endY)) = new Segment();
        foreach (var (key, value) in new List<Entry>()) { }
        _ = shape is Shape(3, _);

        _ = new Bag { 1, { "two", 2 } };

        var numbers = new Query<object>();
        var others = new Query<int>();
        _ = from int a in numbers
            from b in others
            join c in others on a equals c
            let d = a + b + c
            where d > 0
            orderby a, d descending
            select d;
        _ = from n in others group n by n % 2;

        var row = new Row();
        _ = row[0];
        Table? table = new();
        _ = table?[1, 2];
        _ = new Labels { ["key"] = "value" };
        _ = new Ring()[^1];
        _ = new Ribbon()[1..];

        Tracer.Write($"row {row} done");

        int[] more = [3];
        Shelf shelf = [1, 2, .. more];
        BuiltStack stack = [1, 2];
    }

    public static unsafe void Pin(PinnableBuffer buffer)
    {
        fixed (int* pointer = buffer) { }
    }
}
