using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 690: a disposable that moves between locals, loop passes and containers, and delegates
/// that run at once. Each method of <see cref="Source"/> is one case, and every rule has a
/// "still reported" control beside it.
/// </summary>
public class FindDisposableMisuseHolderTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.IO.Compression;
        using System.Threading.Tasks;

        namespace Holders;

        public sealed class Cases
        {
            private Stream? _stream;
            private Stream?[]? _items;
            private Stream?[]?[]? _outer;
            private (Stream?, int) _pair;
            private (Stream?, int)[]? _pairs;
            private List<List<Stream?>>? _lists;
            private (Stream?[], int) _arrayPair;
            private (Stream?, string) _namedPair;
            private object?[]? _objects;
            private IDisposable? _disposable;

            public sealed class Bag : List<IDisposable>, IDisposable
            {
                public void Dispose() => ForEach(d => d.Dispose());
            }
            private (Stream?, Stream?) _twoStreams;
            private Duo? _duo;

            public sealed class Duo(Stream first, Stream second) : IDisposable
            {
                public void Dispose() { first.Dispose(); second.Dispose(); }
            }

            private static bool Init(Stream s) => s.CanRead;
            private static bool Retry() => DateTime.Now.Ticks % 2 == 0;
            private static MemoryStream? Pass(MemoryStream m) => m.CanRead ? m : null;
            private static void Reset(ref Stream?[] items) => items[0] = null;
            private static void Renew(out Stream?[] items) => items = new Stream?[1];
            private static void Touch(ref Stream?[][] items) => items[0] ??= [];
            private static Stream?[] Same(Stream?[] items) => items;
            private static Stream?[] First((Stream?[], Stream?[]) pair) => pair.Item1;

            // 690 shape 1: the previous value is disposed in each pass, the last one stored.
            public void RotatedThenStored(int n)
            {
                var current = new MemoryStream();
                for (var i = 0; i < n; i++) { var previous = current; current = new MemoryStream(); previous.Dispose(); }
                _stream = current;
            }

            // Control: without the disposal each pass drops the previous value.
            public void RotatedWithoutDisposeThenStored(int n)
            {
                var current = new MemoryStream();
                for (var i = 0; i < n; i++) { var previous = current; current = new MemoryStream(); }
                _stream = current;
            }

            // 690 shape 10: the rotation with no hand-off, the last value disposed.
            public void RotatedThenDisposed(int n)
            {
                var current = new MemoryStream();
                for (var i = 0; i < n; i++) { var previous = current; current = new MemoryStream(); previous.Dispose(); }
                current.Dispose();
            }

            // Control: without the disposal in the loop each pass drops the previous value.
            public void RotatedWithoutDisposeThenDisposed(int n)
            {
                var current = new MemoryStream();
                for (var i = 0; i < n; i++) { var previous = current; current = new MemoryStream(); }
                current.Dispose();
            }

            // 690 shape 2: stored on success, disposed and replaced on failure.
            public void RetriedUntilStored()
            {
                var s = new MemoryStream();
                while (true) { if (Init(s)) { _stream = s; return; } s.Dispose(); s = new MemoryStream(); }
            }

            // Control: the failed value is replaced without a disposal.
            public void RetriedWithoutDispose()
            {
                var s = new MemoryStream();
                while (true) { if (Init(s)) { _stream = s; return; } s = new MemoryStream(); }
            }

            // 690 shape 3: the copy is cleared on the branch that disposes the value.
            public void CopyClearedOnDisposingBranch(bool k)
            {
                var s = new MemoryStream();
                Stream? t = s;
                if (k) { t = null; s.Dispose(); } else { _stream = t; }
            }

            // Control: the copy is cleared and nothing disposes the value.
            public void CopyClearedWithoutDispose(bool k)
            {
                var s = new MemoryStream();
                Stream? t = s;
                if (k) { t = null; } else { _stream = t; }
            }

            // The value is wrapped in itself on one arm and kept as it is on the other, and
            // either way returned: the wrapper hands it on.
            public Stream CompressedOrPlainReturned(bool compress)
            {
                Stream s = new MemoryStream();
                s = compress ? new BufferedStream(s) : s;
                return s;
            }

            public Stream GZippedOrPlainReturned(bool compress)
            {
                Stream s = new MemoryStream();
                s = compress ? new GZipStream(s, CompressionMode.Compress) : s;
                return s;
            }

            public Stream WrappedBySwitchReturned(int mode)
            {
                Stream s = new MemoryStream();
                s = mode switch { 0 => new BufferedStream(s), _ => s };
                return s;
            }

            // Control: the call may give null, so `s` may lose the value it was filled from at
            // the null test, and the path that returns drops it.
            public void OriginRefilledThroughCallUnderNullTest()
            {
                var s = new MemoryStream();
                var t = s;
                s = Pass(t);
                if (s == null) return;
                _stream = s;
            }

            // Control: a callee that takes the array by `ref` may empty it, and `view` still
            // refers to that array.
            public void AliasStoredAfterRefReset()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                Reset(ref items);
                _items = view;
            }

            // Control: the lambda returns the value into a task nobody keeps.
            public void ReturnedFromTaskRunLambda()
            {
                var s = new MemoryStream();
                Task.Run(() => s);
            }

            // Control: each pass drops the value of the pass before through a deconstruction.
            public void StoredThenReplacedByDeconstructionInLoop(int n)
            {
                var s = new MemoryStream();
                do { _stream = s; (s, n) = (new MemoryStream(), n - 1); } while (n > 0);
            }

            // 690 shape 6: the jump bypasses the write to the alias, which still holds the value.
            public void AliasStoredPastBypassedWrite(bool k, Stream other)
            {
                var s = new MemoryStream();
                Stream t = s;
                if (k) goto Publish;
                t = other;
                s.Dispose();
                Publish: _stream = t;
            }

            // Control: the path through the write stores another value and drops `s`.
            public void AliasBypassWithoutDispose(bool k, Stream other)
            {
                var s = new MemoryStream();
                Stream t = s;
                if (k) goto Publish;
                t = other;
                Publish: _stream = t;
            }

            // 690 shape 7: clearing `outer` drops `items` from it, not `s` from `items`.
            public void NestedArrayStoredThenCleared(bool j, bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new Stream?[]?[] { items };
                if (j) _outer = outer;
                outer[0] = null;
                if (keep) _items = items; else { s.Dispose(); items[0] = null; }
            }

            // Control: the path that does not keep `items` clears it without a disposal.
            public void NestedArrayClearedWithoutDispose(bool j, bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new Stream?[]?[] { items };
                if (j) _outer = outer;
                outer[0] = null;
                if (keep) _items = items; else { items[0] = null; }
            }

            // 690 shape 8: the copy is a value of its own, so clearing the original leaves it.
            public void TupleCopyStoredAfterOriginalCleared()
            {
                var s = new MemoryStream();
                var pair = ((Stream?)s, 0);
                var copy = pair;
                pair.Item1 = null;
                _pair = copy;
            }

            // Control: cleared before the copy, so the copy holds nothing.
            public void TupleClearedBeforeCopy()
            {
                var s = new MemoryStream();
                var pair = ((Stream?)s, 0);
                pair.Item1 = null;
                var copy = pair;
                _pair = copy;
            }

            // 690 shape 9: the next pass fills a new array, which is stored.
            public void ArrayRefilledInLaterPass()
            {
                var s = new MemoryStream();
                for (;;)
                {
                    var items = new[] { s };
                    if (Retry()) { Array.Clear(items); continue; }
                    _items = items;
                    break;
                }
            }

            // Control: the array is cleared and then stored in the same pass.
            public void ArrayClearedThenStoredInSamePass()
            {
                var s = new MemoryStream();
                for (;;) { var items = new[] { s }; Array.Clear(items); _items = items; break; }
            }

            // Control: `view` refers to the same array, so its clear empties `items` too.
            public void ArrayClearedThroughOtherReference(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                view[0] = null;
                if (keep) _items = items; else s.Dispose();
            }

            // Control: on one branch `items` refers to another array.
            public void ArrayLocalReplacedOnOneBranch(bool k, Stream other)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                if (k) items = new[] { other };
                _items = items;
            }

            // Control: the next pass declares `t` again, so the disposal there finds it null and
            // the value the first pass copied into it is lost.
            public void CopyRedeclaredInLaterPass()
            {
                var s = new MemoryStream();
                for (;;)
                {
                    Stream? t = null;
                    t?.Dispose();
                    t = s;
                    s = null!;
                    if (Retry()) { _stream = t; break; }
                }
            }

            // Control: the second pass makes a new array, but `view` still refers to the first
            // one, which the first pass cleared, so the store through it stores an empty array.
            public void StaleViewStoredAfterRefill()
            {
                var s = new MemoryStream();
                Stream?[]? view;
                view = null;
                for (;;)
                {
                    var items = new Stream?[] { s };
                    if (view == null) view = items;
                    if (Retry()) { _items = view; break; }
                    Array.Clear(view);
                }
            }

            // Control: when `k` holds, `t` is rebound from `a` to `b`, whose clear empties it.
            public void ArrayCopyRebound(bool k)
            {
                var s = new MemoryStream();
                var a = new Stream?[] { s };
                var b = new Stream?[] { s };
                var t = a;
                if (k) t = b;
                Array.Clear(b);
                _items = t;
            }

            // Control: the lambda may clear the stored array after the store, so `items` is not
            // a place, and the store on one branch decides alone.
            public void ArrayClearedInLambdaStoredOrDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                if (keep) _items = items; else s.Dispose();
                Action clear = () => items[0] = null;
                clear();
            }

            // A wrapper kept in a local hands the value on when the local itself is disposed,
            // even with no store anywhere.
            public void WrapperInLocalDisposedOrValueDisposed(bool k)
            {
                var s = new MemoryStream();
                var h = new BufferedStream(s);
                if (k) s.Dispose(); else h.Dispose();
            }

            // 743: `last` refers to the array of an earlier pass, and the one of this pass is stored.
            public void StaleReferenceClearedAfterRefill()
            {
                var s = new MemoryStream();
                Stream[]? last = null;
                for (;;)
                {
                    var items = new[] { s };
                    if (Retry()) { last = items; continue; }
                    if (last != null) Array.Clear(last);
                    _items = items;
                    break;
                }
            }

            // A delegate passed straight to Task.Run, List<T>.ForEach, Array.ForEach or a
            // Parallel method runs, so the disposal in it releases the value at that call.
            public void StoredOrDisposedByTaskRun(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Task.Run(() => s.Dispose());
            }

            public void StoredOrDisposedByListForEach(bool k, List<int> xs)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else xs.ForEach(_ => s.Dispose());
            }

            public void StoredOrDisposedByArrayForEach(bool k, int[] xs)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Array.ForEach(xs, _ => s.Dispose());
            }

            public void StoredOrDisposedByParallelInvokeGroup(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Parallel.Invoke(s.Dispose);
            }

            // ForEach runs the delegate before it returns, so a later write does not matter.
            public void DisposedByForEachThenCleared(List<int> xs)
            {
                var s = new MemoryStream();
                xs.ForEach(_ => s.Dispose());
                s = null!;
            }

            // Control: Task.Run runs the delegate later, when `s` may already be null.
            public void StoredOrDisposedByTaskRunThenCleared(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Task.Run(() => s.Dispose());
                s = null!;
            }

            // Control: a delegate kept in a local is neither run at once nor stored.
            public void StoredOrDisposedByInvokedLocalDelegate(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else { Action a = () => s.Dispose(); a(); }
            }

            // Review of 690: the loop never runs, so the declared value, disposed, is the only one.
            public void DisposedThenReplacedInLoopThatNeverRuns()
            {
                var s = new MemoryStream();
                s.Dispose();
                while (false) { s = new MemoryStream(); }
            }

            // Control: the nested deconstruction replaces the disposed value with one nobody
            // releases.
            public void DisposedThenReplacedByNestedDeconstructionInLoop(int n)
            {
                var s = new MemoryStream();
                int x, y;
                do { s.Dispose(); ((s, x), y) = ((new MemoryStream(), 0), n--); } while (n > 0);
            }

            // 743: `items` refers to another array when it is cleared, and `view` stores the
            // untouched first one, so nothing leaks.
            public void ArrayClearedAfterLocalRebound()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                items = new Stream?[1];
                items[0] = null;
                _items = view;
            }

            // 743: the copy refers to another array when it is cleared.
            public void CopyClearedAfterRebound()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                view = new Stream?[1];
                Array.Clear(view);
                _items = items;
            }

            // 743: the alias refers to `other` alone when it is cleared.
            public void ArmAliasClearedAfterRebound(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                b = other;
                b[0] = null;
                _items = items;
            }

            // 743: `outer` no longer holds `items` when its element is cleared.
            public void NestedElementClearedAfterOuterRebound()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new[] { items };
                outer = new[] { new Stream?[1] };
                outer[0][0] = null;
                _items = items;
            }

            // 743: the swap leaves `items` with the other array.
            public void ArrayClearedAfterSwap()
            {
                var other = new Stream?[1];
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                (items, other) = (other, items);
                items[0] = null;
                _items = view;
            }

            // 743: an `out` argument gives `items` another array, and leaves the first.
            public void ArrayClearedAfterOutArgument()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                Renew(out items);
                items[0] = null;
                _items = view;
            }

            // 743: reading the length of the old array does not keep it.
            public void ArrayClearedAfterCopyOfLength()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                items = new Stream?[items.Length];
                items[0] = null;
                _items = view;
            }

            // 743: the new array holds the element, but is not the old array.
            public void ArrayClearedAfterElementsMoved()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                items = new[] { items[0] };
                items[0] = null;
                _items = view;
            }

            // 743: the write replaces the array in the tuple, and `items` keeps `s`.
            public void TupleArrayReplacedInnerStored()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var pair = (items, 0);
                pair.Item1 = new Stream?[1];
                _items = items;
            }

            // Control: `items` still refers to the first array when `k` does not hold.
            public void ArrayClearedAfterReboundOnOneBranch(bool k)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                if (k) items = new Stream?[1];
                items[0] = null;
                _items = view;
            }

            // Control: `items` refers to the first array again.
            public void ArrayClearedAfterReboundBack()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                items = new Stream?[1];
                items = view;
                items[0] = null;
                _items = view;
            }

            // Control: the swap gives `other` the array.
            public void ArrayClearedThroughSwappedLocal()
            {
                var other = new Stream?[1];
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                (items, other) = (other, items);
                other[0] = null;
                _items = view;
            }

            // Control: `b` gets the array from a nested tuple.
            public void ArrayClearedThroughNestedDeconstruction()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                (var n, (var b, _)) = (0, (items, 1));
                b[0] = null;
                _items = items;
            }

            // Control: the call may return the array it gets.
            public void ArmAliasClearedAfterCall(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                b = Same(b);
                b[0] = null;
                _items = items;
            }

            // Control: the new outer array still holds the `items` array.
            public void ArmAliasClearedAfterFreshOuter(bool k, Stream?[][] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new[] { items };
                var b = k ? outer : other;
                b = new[] { b[0] };
                b[0][0] = null;
                _items = items;
            }

            // Control: `??=` leaves `items` as it was when it is not null.
            public void ArrayClearedAfterCoalesceAssignment(Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                items ??= other;
                items[0] = null;
                _items = view;
            }

            // Control: `b` may get the array.
            public void CoalesceAssignedAliasClearedThenStored(Stream?[]? b)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var c = b;
                c ??= items;
                c[0] = null;
                _items = items;
            }

            // Control: both locals get the array.
            public void ChainedAliasClearedThenStored(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                Stream?[] b, c;
                b = c = k ? items : other;
                b[0] = null;
                _items = items;
            }

            // Control: `b` gets the array before `items` is rebound in the same statement.
            public void AliasReadBeforeSourceRebound(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                var b = k ? items : items = other;
                b[0] = null;
                _items = view;
            }

            // Control: the lambda may never run, so `b` may still refer to the array.
            public void AliasWrittenInLambdaCleared(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                Action rebind = () => b = other;
                b[0] = null;
                _items = items;
            }

            // Control: `last` refers to an older outer array, which holds the same `items`.
            public void StaleOuterClearedAfterRefill()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                Stream?[][]? last = null;
                for (;;)
                {
                    var outer = new[] { items };
                    if (last != null) { last[0][0] = null; _items = items; break; }
                    last = outer;
                }
            }

            // Control: the call may leave `outer` with the array.
            public void NestedElementClearedAfterRefArgument()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new[] { items };
                Touch(ref outer);
                outer[0][0] = null;
                _items = items;
            }

            // 743: the second pass gives `bag` a new value, so the clear leaves the stored one alone.
            public void AliasClearedAfterOriginRunsAgain(bool k, Bag other)
            {
                Bag? stored = null;
                for (;;)
                {
                    Bag bag;
                    bag = new Bag();
                    bag.Clear();
                    _disposable = stored;
                    stored = new Bag { bag };
                    bag = k ? stored : other;
                }
            }

            // Control: the new array holds the old one, so the nested write empties it.
            public void AliasWrappedInNewArrayCleared(bool k, object?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                b = new object?[] { b };
                ((Stream?[])b[0]!)[0] = null;
                _items = items;
            }

            // 743: the last write of `b` counts, which gives it the other array.
            public void AliasWrittenTwiceInDeconstruction()
            {
                var other = new Stream?[1];
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                Stream?[] b;
                (b, b) = (items, other);
                b[0] = null;
                _items = items;
            }

            // Control: `b` gets the array that `items` held before the same statement rebinds it.
            public void ArrayTakenBeforeSourceRebound(Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                var b = view;
                b = new[] { items, items = other }[0];
                b[0] = null;
                _items = view;
            }

            // Control: the call takes the array out of the tuple again.
            public void ArrayTakenOutOfTupleByCallCleared()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var inner = First((items, items));
                inner[0] = null;
                _items = items;
            }

            // Known limit: the lambda empties the array, but the change in it cannot be placed, see
            // VisibleChangeAt, so the leak is missed.
            public void ArmAliasClearedInLambda(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                Action clear = () => b[0] = null;
                clear();
                _items = items;
            }

            // Control: the callback disposes only when `dispose` holds.
            public void StoredOrGuardedDisposalInArrayForEach(bool k, bool dispose)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Array.ForEach(new[] { 1 }, _ => { if (dispose) s.Dispose(); });
            }

            // The callback's block disposes on every path.
            public void StoredOrDisposedInBlockByArrayForEach(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else Array.ForEach(new[] { 1 }, _ => { s.Flush(); s.Dispose(); });
            }

            // Control: the unawaited loop may read `s` after it is cleared.
            public void StoredOrDisposedByUnawaitedParallelForEachAsyncThenCleared(bool k)
            {
                MemoryStream? s = new MemoryStream();
                if (k) _stream = s;
                else _ = Parallel.ForEachAsync(new[] { 1 }, (_, _) => { s?.Dispose(); return ValueTask.CompletedTask; });
                s = null;
            }

            // Review of 690: the array keeps the first value before the second element replaces it.
            public void ArrayKeepsValueReplacedByLaterElement()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s, s = new MemoryStream() };
                _items = items;
            }

            // Review of 690: the tuple keeps the value through `s`, though `t` was rebound.
            public void TupleKeepsValueThroughEitherElement()
            {
                var s = new MemoryStream();
                var t = s;
                t = new MemoryStream();
                var pair = (s, t);
                _twoStreams = pair;
            }

            // The second element writes `s` after the first read it: the tuple holds both values.
            public void TupleKeepsValueReplacedByLaterElement()
            {
                var s = new MemoryStream();
                var pair = (s, s = new MemoryStream());
                _twoStreams = pair;
            }

            // The wrapper holds the value through its first argument, though `t` was rebound.
            public void WrapperKeepsValueThroughEitherArgument()
            {
                var s = new MemoryStream();
                var t = s;
                t = new MemoryStream();
                var duo = new Duo(s, t);
                _duo = duo;
            }

            // Review of 690: the incrementor of a loop whose condition is false never runs.
            public void DisposedThenReplacedInIncrementorThatNeverRuns()
            {
                var s = new MemoryStream();
                s.Dispose();
                for (; false; s = new MemoryStream()) { }
            }

            // Control: the async callback returns at the await, before it disposes, and `s` is
            // cleared by then.
            public void StoredOrDisposedByAsyncForEachCallbackThenCleared(bool k, Task gate)
            {
                MemoryStream? s = new MemoryStream();
                if (k) _stream = s;
                else Array.ForEach(new[] { 1 }, async _ => { await gate; s?.Dispose(); });
                s = null;
            }

            // Review of 690: the last element reads `s` after it got the value back, and the
            // array is stored.
            public void ArrayKeepsValueFromRepeatedRead()
            {
                Stream? s = new MemoryStream();
                var t = s;
                s = null;
                var items = new Stream?[] { s, s = t, s };
                _items = items;
            }

            // 741: the nested write empties the inner array, so the stored array holds nothing.
            public void NestedElementClearedThenStored()
            {
                var s = new MemoryStream();
                var outer = new[] { new Stream?[] { s } };
                outer[0][0] = null;
                _outer = outer;
            }

            // 741: Array.Clear on an element empties the inner array.
            public void NestedElementArrayClearedThenStored()
            {
                var s = new MemoryStream();
                var outer = new[] { new Stream?[] { s } };
                Array.Clear(outer[0]);
                _outer = outer;
            }

            // 741: the nested write through `outer` empties the array `items` refers to.
            public void NestedElementClearedThenInnerStored()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new[] { items };
                outer[0][0] = null;
                _items = items;
            }

            // 741: a tuple element of the array is changed in place.
            public void NestedTupleElementClearedThenStored()
            {
                var s = new MemoryStream();
                var outer = new[] { ((Stream?)s, 0) };
                outer[0].Item1 = null;
                _pairs = outer;
            }

            // 741: `b` may refer to `items`, so its write may empty it.
            public void ArmAliasClearedThenStored(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                b[0] = null;
                _items = items;
            }

            // 741: as above through `??`.
            public void CoalesceAliasClearedThenStored(Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = items ?? other;
                Array.Clear(b);
                _items = items;
            }

            // 741: as above through a switch arm, and a copy of the alias.
            public void SwitchAliasCopyClearedThenStored(int k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k switch { 0 => items, _ => other };
                var c = b;
                c[0] = null;
                _items = items;
            }

            // 741: `inner` refers to the array `outer` holds.
            public void ElementAliasClearedThenStored()
            {
                var s = new MemoryStream();
                var outer = new[] { new Stream?[] { s } };
                var inner = outer[0];
                inner[0] = null;
                _outer = outer;
            }

            // 741: `inner` refers to the array `items` refers to.
            public void ElementAliasClearedThenInnerStored()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new[] { items };
                var inner = outer[0];
                inner[0] = null;
                _items = items;
            }

            // 741: Clear on a list the outer list holds empties it.
            public void NestedListClearedThenStored()
            {
                var s = new MemoryStream();
                var lists = new List<List<Stream?>> { new List<Stream?> { s } };
                lists[0].Clear();
                _lists = lists;
            }

            // 741: a release through the alias does not count, since `b` may be `other`.
            public void ArmAliasStoredOrDisposed(bool k, bool keep, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                if (keep) _items = b; else s.Dispose();
            }

            // Control: the array is stored before the alias changes it.
            public void ArmAliasClearedAfterStore(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                _items = items;
                b[0] = null;
            }

            // 741: the cast does not hide the nested write.
            public void CastNestedElementClearedThenStored()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new object[] { items };
                ((Stream?[])outer[0])[0] = null;
                _items = items;
            }

            // 741: nor an alias taken through a cast.
            public void CastElementAliasClearedThenStored()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var outer = new object[] { items };
                var inner = (Stream?[])outer[0];
                inner[0] = null;
                _items = items;
            }

            // 741: the array in the tuple is shared with the alias.
            public void TupleArrayAliasClearedThenStored()
            {
                var s = new MemoryStream();
                var pair = (new Stream?[] { s }, 0);
                var inner = pair.Item1;
                inner[0] = null;
                _arrayPair = pair;
            }

            // 741: a copy of the tuple shares the array too.
            public void TupleArrayCopyClearedThenStored()
            {
                var s = new MemoryStream();
                var pair = (new Stream?[] { s }, 0);
                var copy = pair;
                copy.Item1[0] = null;
                _arrayPair = pair;
            }

            // Control: the write replaces the slot of `mid` that holds `items`; `items` keeps `s`.
            public void DeepSlotReplacedInnerStored()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var mid = new[] { items };
                var outer = new[] { mid };
                outer[0][0] = null;
                _items = items;
            }

            // Control: the alias replaces a slot above `items`.
            public void ElementAliasSlotReplacedInnerStored()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var mid = new[] { items };
                var outer = new[] { mid };
                var inner = outer[0];
                inner[0] = null;
                _items = items;
            }

            // Control: the tuple that holds the array is stored.
            public void TupleArrayStored()
            {
                var s = new MemoryStream();
                var pair = (new Stream?[] { s }, 0);
                _arrayPair = pair;
            }

            // 741: both arms bind `b` to the array, the second time to nothing new.
            public void ArmAliasRebound(bool k, bool j, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                b = j ? items : other;
                b[0] = null;
                _items = items;
            }

            // Control: an alias in a lambda is not followed, the known limit of VisibleChangeAt.
            public void ArmAliasInLambda(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                Action clear = () => { var b = k ? items : other; b[0] = null; };
                _items = items;
            }

            // Control: a string element holds nothing, so reading it changes nothing.
            public void TupleTextReadThenStored()
            {
                var s = new MemoryStream();
                var pair = ((Stream?)s, "name");
                var first = pair.Item2[0];
                _namedPair = pair;
            }

            // 741: `items` is 2 reads into `outer` and also 1 read in, so the write empties it.
            public void ReusedPlaceShallowerReadCleared()
            {
                var s = new MemoryStream();
                var items = new object?[] { s };
                var outer = new object?[][] { new object?[] { items }, items };
                outer[1][0] = null;
                _objects = items;
            }

            // 741: the alias refers to itself one read deeper, which must not loop.
            public void AliasCycleClearedThenStored(bool flag)
            {
                var s = new MemoryStream();
                var items = new object?[] { s };
                var outer = new object?[][] { items };
                var b = outer[0];
                if (flag) b = (object?[])b[0]!;
                b[0] = null;
                _objects = items;
            }

            // Control: the cycling alias is only read.
            public void AliasCycleReadThenStored(bool flag)
            {
                var s = new MemoryStream();
                var items = new object?[] { s };
                var outer = new object?[][] { items };
                var b = outer[0];
                if (flag) b = (object?[])b[0]!;
                _objects = items;
            }

            // Control: the nested element is only read.
            public void NestedElementReadThenStored()
            {
                var s = new MemoryStream();
                var outer = new[] { new Stream?[] { s } };
                var read = outer[0][0];
                _outer = outer;
            }

            // Control: the alias is only read.
            public void ArmAliasReadThenStored(bool k, Stream?[] other)
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var b = k ? items : other;
                var n = b.Length;
                _items = items;
            }

            // Control: the element alias is only read.
            public void ElementAliasReadThenStored()
            {
                var s = new MemoryStream();
                var outer = new[] { new Stream?[] { s } };
                var inner = outer[0];
                var n = inner.Length;
                _outer = outer;
            }

            // Control: a member of the stream changes, not the array that holds it.
            public void ElementMemberChangedThenStored()
            {
                var s = new MemoryStream();
                var outer = new[] { new Stream?[] { s } };
                outer[0][0]!.Position = 0;
                _outer = outer;
            }

            // Control: when the cast fails `f` is null and the value is neither stored nor disposed.
            public void StoredOnlyThroughTryCast()
            {
                Stream s = new MemoryStream();
                var f = s as FileStream;
                if (f != null) _stream = f;
            }
        }
        """;

    private static readonly Lazy<(LoadedSolution Loaded, FindDisposableMisuseResult Result)> Analysis = new(() =>
    {
        var loaded = Load(Source);
        return (loaded, FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)));
    });

    private static LoadedSolution Load(string source)
        => WithoutTestFrameworks(RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Holders.cs", source)).Loaded);

    // The framework closure of the test host holds xunit, which would make the project a test
    // project, and the tool skips those. Only the BCL is kept.
    private static LoadedSolution WithoutTestFrameworks(LoadedSolution loaded)
    {
        var project = loaded.Solution.Projects.Single();
        var bcl = project.MetadataReferences.Where(r =>
        {
            var name = Path.GetFileNameWithoutExtension(((PortableExecutableReference)r).FilePath!);
            return name.StartsWith("System", StringComparison.Ordinal)
                || name is "mscorlib" or "netstandard" or "Microsoft.CSharp";
        });
        var solution = project.WithMetadataReferences(bcl).Solution;
        var compilations = new System.Collections.Concurrent.ConcurrentDictionary<ProjectId, Compilation>();
        compilations[project.Id] = solution.GetProject(project.Id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        return new LoadedSolution { Solution = solution, Compilations = compilations };
    }

    [Fact]
    public void SourceCompiles() => Assert.Empty(Errors(Analysis.Value.Loaded));

    private static List<string> Errors(LoadedSolution loaded)
        => loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();

    [Theory]
    [InlineData("StoredOrDisposedByTaskRun")]
    [InlineData("StoredOrDisposedByListForEach")]
    [InlineData("StoredOrDisposedByArrayForEach")]
    [InlineData("StoredOrDisposedByParallelInvokeGroup")]
    [InlineData("DisposedByForEachThenCleared")]
    [InlineData("RotatedThenStored")]
    [InlineData("RetriedUntilStored")]
    [InlineData("CopyClearedOnDisposingBranch")]
    [InlineData("AliasStoredPastBypassedWrite")]
    [InlineData("NestedArrayStoredThenCleared")]
    [InlineData("TupleCopyStoredAfterOriginalCleared")]
    [InlineData("ArrayRefilledInLaterPass")]
    [InlineData("RotatedThenDisposed")]
    [InlineData("DisposedThenReplacedInLoopThatNeverRuns")]
    [InlineData("ArrayKeepsValueReplacedByLaterElement")]
    [InlineData("TupleKeepsValueThroughEitherElement")]
    [InlineData("TupleKeepsValueReplacedByLaterElement")]
    [InlineData("StoredOrDisposedInBlockByArrayForEach")]
    [InlineData("DisposedThenReplacedInIncrementorThatNeverRuns")]
    [InlineData("ArrayKeepsValueFromRepeatedRead")]
    [InlineData("NestedElementReadThenStored")]
    [InlineData("ArmAliasReadThenStored")]
    [InlineData("ElementAliasReadThenStored")]
    [InlineData("ElementMemberChangedThenStored")]
    [InlineData("ArmAliasClearedAfterStore")]
    [InlineData("DeepSlotReplacedInnerStored")]
    [InlineData("ElementAliasSlotReplacedInnerStored")]
    [InlineData("TupleArrayStored")]
    [InlineData("ArmAliasInLambda")]
    [InlineData("TupleTextReadThenStored")]
    [InlineData("AliasCycleReadThenStored")]
    [InlineData("StaleReferenceClearedAfterRefill")]
    [InlineData("ArrayClearedAfterLocalRebound")]
    [InlineData("CopyClearedAfterRebound")]
    [InlineData("ArmAliasClearedAfterRebound")]
    [InlineData("NestedElementClearedAfterOuterRebound")]
    [InlineData("ArrayClearedAfterSwap")]
    [InlineData("ArrayClearedAfterOutArgument")]
    [InlineData("ArrayClearedAfterCopyOfLength")]
    [InlineData("ArrayClearedAfterElementsMoved")]
    [InlineData("TupleArrayReplacedInnerStored")]
    [InlineData("AliasClearedAfterOriginRunsAgain")]
    [InlineData("AliasWrittenTwiceInDeconstruction")]
    public void Released_IsNotReported(string method) => Assert.Empty(HitsIn(method));

    [Fact]
    public void ChangeInInvokedLambda_IsMissed() => Assert.Empty(HitsIn("ArmAliasClearedInLambda"));

    [Theory]
    [InlineData("StoredOrDisposedByTaskRunThenCleared", "s = new MemoryStream()")]
    [InlineData("StoredOrDisposedByInvokedLocalDelegate", "s = new MemoryStream()")]
    [InlineData("CopyClearedWithoutDispose", "s = new MemoryStream()")]
    [InlineData("AliasBypassWithoutDispose", "s = new MemoryStream()")]
    [InlineData("NestedArrayClearedWithoutDispose", "s = new MemoryStream()")]
    [InlineData("TupleClearedBeforeCopy", "s = new MemoryStream()")]
    [InlineData("ArrayClearedThenStoredInSamePass", "s = new MemoryStream()")]
    [InlineData("ArrayClearedThroughOtherReference", "s = new MemoryStream()")]
    [InlineData("ArrayLocalReplacedOnOneBranch", "s = new MemoryStream()")]
    [InlineData("CopyRedeclaredInLaterPass", "s = new MemoryStream()")]
    [InlineData("StaleViewStoredAfterRefill", "s = new MemoryStream()")]
    [InlineData("ArrayCopyRebound", "s = new MemoryStream()")]
    [InlineData("ArrayClearedInLambdaStoredOrDisposed", "s = new MemoryStream()")]
    [InlineData("OriginRefilledThroughCallUnderNullTest", "s = new MemoryStream()")]
    [InlineData("AliasStoredAfterRefReset", "s = new MemoryStream()")]
    [InlineData("ReturnedFromTaskRunLambda", "s = new MemoryStream()")]
    [InlineData("StoredOrGuardedDisposalInArrayForEach", "s = new MemoryStream()")]
    [InlineData("StoredOrDisposedByUnawaitedParallelForEachAsyncThenCleared", "s = new MemoryStream()")]
    [InlineData("StoredOnlyThroughTryCast", "s = new MemoryStream()")]
    [InlineData("StoredOrDisposedByAsyncForEachCallbackThenCleared", "s = new MemoryStream()")]
    [InlineData("NestedElementClearedThenStored", "s = new MemoryStream()")]
    [InlineData("NestedElementArrayClearedThenStored", "s = new MemoryStream()")]
    [InlineData("NestedElementClearedThenInnerStored", "s = new MemoryStream()")]
    [InlineData("NestedTupleElementClearedThenStored", "s = new MemoryStream()")]
    [InlineData("ArmAliasClearedThenStored", "s = new MemoryStream()")]
    [InlineData("CoalesceAliasClearedThenStored", "s = new MemoryStream()")]
    [InlineData("SwitchAliasCopyClearedThenStored", "s = new MemoryStream()")]
    [InlineData("ElementAliasClearedThenStored", "s = new MemoryStream()")]
    [InlineData("ElementAliasClearedThenInnerStored", "s = new MemoryStream()")]
    [InlineData("NestedListClearedThenStored", "s = new MemoryStream()")]
    [InlineData("ArmAliasStoredOrDisposed", "s = new MemoryStream()")]
    [InlineData("CastNestedElementClearedThenStored", "s = new MemoryStream()")]
    [InlineData("CastElementAliasClearedThenStored", "s = new MemoryStream()")]
    [InlineData("TupleArrayAliasClearedThenStored", "s = new MemoryStream()")]
    [InlineData("TupleArrayCopyClearedThenStored", "s = new MemoryStream()")]
    [InlineData("ArmAliasRebound", "s = new MemoryStream()")]
    [InlineData("ReusedPlaceShallowerReadCleared", "s = new MemoryStream()")]
    [InlineData("AliasCycleClearedThenStored", "s = new MemoryStream()")]
    [InlineData("ArrayClearedAfterReboundOnOneBranch", "s = new MemoryStream()")]
    [InlineData("ArrayClearedAfterReboundBack", "s = new MemoryStream()")]
    [InlineData("ArrayClearedThroughSwappedLocal", "s = new MemoryStream()")]
    [InlineData("ArrayClearedThroughNestedDeconstruction", "s = new MemoryStream()")]
    [InlineData("ArmAliasClearedAfterCall", "s = new MemoryStream()")]
    [InlineData("ArmAliasClearedAfterFreshOuter", "s = new MemoryStream()")]
    [InlineData("ArrayClearedAfterCoalesceAssignment", "s = new MemoryStream()")]
    [InlineData("CoalesceAssignedAliasClearedThenStored", "s = new MemoryStream()")]
    [InlineData("ChainedAliasClearedThenStored", "s = new MemoryStream()")]
    [InlineData("AliasReadBeforeSourceRebound", "s = new MemoryStream()")]
    [InlineData("AliasWrittenInLambdaCleared", "s = new MemoryStream()")]
    [InlineData("StaleOuterClearedAfterRefill", "s = new MemoryStream()")]
    [InlineData("NestedElementClearedAfterRefArgument", "s = new MemoryStream()")]
    [InlineData("ArrayTakenBeforeSourceRebound", "s = new MemoryStream()")]
    [InlineData("ArrayTakenOutOfTupleByCallCleared", "s = new MemoryStream()")]
    [InlineData("AliasWrappedInNewArrayCleared", "s = new MemoryStream()")]
    public void Kept_IsReportedAsNotDisposed(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    // Issue 740: each value is judged on its own, the declared one at the declaration and one
    // assigned to an existing local at its assignment, which alone is reported when the declared
    // value is released.
    [Theory]
    [InlineData("RotatedWithoutDisposeThenStored", "DisposableNotDisposed: current = new MemoryStream()", "DisposableNotDisposed: current = new MemoryStream()")]
    [InlineData("RotatedWithoutDisposeThenDisposed", "DisposableNotDisposed: current = new MemoryStream()", "DisposableNotDisposed: current = new MemoryStream()")]
    [InlineData("RetriedWithoutDispose", "DisposableNotDisposed: s = new MemoryStream()", "DisposableNotDisposed: s = new MemoryStream()")]
    [InlineData("StoredThenReplacedByDeconstructionInLoop", "DisposableNotDisposed: (s, n) = (new MemoryStream(), n - 1)")]
    [InlineData("DisposedThenReplacedByNestedDeconstructionInLoop", "DisposableNotDisposed: ((s, x), y) = ((new MemoryStream(), 0), n--)")]
    public void AssignedValue_IsReportedBesideTheDeclaredOne(string method, params string[] expected)
    {
        var hits = HitsIn(method).OrderBy(h => h.Line).ToList();

        Assert.Equal(expected, hits.Select(h => $"{h.Pattern}: {h.Snippet}"));
        Assert.All(hits, h => Assert.Equal(
            h.Pattern == DisposableMisusePattern.OwnershipTransferred ? DisposableMisuseSeverity.Info : DisposableMisuseSeverity.Warning,
            h.Severity));
        // Two values with the same text must not both be reported at the declaration.
        Assert.Equal(hits.Count, hits.Select(h => h.Line).Distinct().Count());
    }

    [Theory]
    [InlineData("CompressedOrPlainReturned", "s = new MemoryStream()")]
    [InlineData("GZippedOrPlainReturned", "s = new MemoryStream()")]
    [InlineData("WrappedBySwitchReturned", "s = new MemoryStream()")]
    public void Transferred_IsReportedAsInfo(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));
        Assert.Equal(DisposableMisusePattern.OwnershipTransferred, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Info, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    // The disposal of `h` hands the value on inside the wrapper. The wrapper itself is not
    // released on the path that disposes `s`, so it is reported on its own.
    [Fact]
    public void WrapperInLocalDisposed_IsTransferred()
    {
        var hit = Assert.Single(HitsIn("WrapperInLocalDisposedOrValueDisposed"), h => string.Equals(h.Snippet, "s = new MemoryStream()", StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.OwnershipTransferred, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Info, hit.Severity);
    }

    // Each argument hands the value it holds to the wrapper, which is stored: neither value is
    // left behind, see the review of 690.
    [Fact]
    public void WrapperFilledThroughEitherArgument_IsNotReportedAsNotDisposed()
        => Assert.DoesNotContain(HitsIn("WrapperKeepsValueThroughEitherArgument"), h => h.Pattern == DisposableMisusePattern.DisposableNotDisposed);

    // 743: `items` was given another array, and the statement may give it back the one `view`
    // refers to, by a way the search does not follow, also through a place outside the method
    // that `view` went to before. Then the clear counts. A value that `view` takes no part in is
    // another array.
    [Theory]
    [InlineData("Set(ref items, view);", true)]
    [InlineData("TryGet(out items, view);", true)]
    [InlineData("TryGet(out var x, view); items = x;", true)]
    [InlineData("foreach (var x in new[] { view }) items = x;", true)]
    [InlineData("object o = view; if (o is Stream?[] z) items = z;", true)]
    [InlineData("if (view is { } z) items = z;", true)]
    [InlineData("if (view is [_, ..] z) items = z;", true)]
    [InlineData("switch (view) { case Stream?[] z: items = z; break; }", true)]
    [InlineData("items = view switch { Stream?[] z => z };", true)]
    [InlineData("Func<Stream?[]> get = () => view; items = get();", true)]
    [InlineData("Stream?[] Get() => view; items = Get();", true)]
    [InlineData("Stream?[] Get() => view; Func<Stream?[]> get = Get; items = get();", true)]
    [InlineData("var box = new Box { Items = view }; items = box.Items;", true)]
    [InlineData("items = new Box { Items = view }.Items;", true)]
    [InlineData("var map = new Dictionary<int, Stream?[]> { [0] = view }; items = map[0];", true)]
    [InlineData("var map = new Dictionary<int, Stream?[]>(); map[0] = view; items = map[0];", true)]
    [InlineData("var map = new Dictionary<int, Stream?[]>(); map.Add(0, view); items = map[0];", true)]
    [InlineData("var box = new Box(); box.Inner.Items = view; Stream?[] x; (x, _) = (box.Inner.Items, 0); items = x;", true)]
    [InlineData("items = new[] { view }[0];", true)]
    [InlineData("(Stream?[], int) pair; (pair, _) = ((view, 1), 2); items = pair.Item1;", true)]
    [InlineData("var spare = new Stream?[] { s }; spare = new Box { Items = view }.Items; items = spare;", true)]
    [InlineData("foreach (var x in new List<Stream?[]> { view }) items = x;", true)]
    [InlineData("var list = new List<Stream?[]> { view }; foreach (var x in list) items = x;", true)]
    [InlineData("void Restore(out Stream?[] to) => TryGet(out to, view); Restore(out items);", true)]
    [InlineData("var box = new Box(); Link(box, view); items = box.Items;", true)]
    [InlineData("(items, items) = (items, view);", true)]
    [InlineData("(items, items) = (view, items = Make());", false)]
    [InlineData("var ((a, b), c) = ((view, Make()), Make()); items = b;", false)]
    [InlineData("(_, items) = (view, Make());", false)]
    [InlineData("Stream?[] x = Make(); (x, items) = (items, new Stream?[1]);", false)]
    [InlineData("_ = Count(view); items = Make();", true)]
    [InlineData("var n = Count(view); items = new Stream?[n];", false)]
    [InlineData("dynamic restore = this; restore.Restore(out items, view);", true)]
    [InlineData("dynamic from = view; _ = new Box(out items, from);", true)]
    [InlineData("dynamic box = new Box(); box.Put(view); items = box.Items;", true)]
    [InlineData("dynamic restore = this; restore.Restore(out items, Make());", false)]
    [InlineData("Stream?[] Get() => view; Stream?[] Again() => Get(); items = Again();", true)]
    [InlineData("Stream?[] Get() => view; Func<Stream?[]> again = () => Get(); items = again();", true)]
    [InlineData("Stream?[] Get() => Retry() ? view : Again(); Stream?[] Again() => Get(); items = Again();", true)]
    [InlineData("var map = new Dictionary<int, Stream?[]> { [0] = view }; map.TryGetValue(0, out items!);", true)]
    [InlineData("var weak = new WeakReference<Stream?[]>(view); weak.TryGetTarget(out var x); items = x!;", true)]
    [InlineData("var map = new Dictionary<int, Stream?[]> { [0] = Make() }; map.TryGetValue(0, out items!);", false)]
    [InlineData("items = (view, 1).Item1;", true)]
    [InlineData("items = Make();", false)]
    [InlineData("var map = new Dictionary<int, Stream?[]> { [0] = Make() }; items = map[0];", false)]
    [InlineData("TryGet(out items, Make());", false)]
    [InlineData("Func<int> get = () => view.Length; items = new Stream?[get()];", false)]
    [InlineData("items = new Box { Items = Make() }.Items;", false)]
    [InlineData("if (view.Length is int n) items = new Stream?[n];", false)]
    [InlineData("kept.Add(view); items = kept[0];", true)]
    [InlineData("kept.Add(view); if (kept[0] is { } z) items = z;", true)]
    [InlineData("kept.Add(view); foreach (var x in kept) items = x;", true)]
    [InlineData("kept.Add(view); var copy = new List<Stream?[]>(); copy.AddRange(kept); items = copy[0];", true)]
    [InlineData("argument = view; items = argument;", true)]
    [InlineData("save(view); items = load();", true)]
    [InlineData("dynamic unseen = kept; unseen.Add(view); items = unseen[0];", true)]
    [InlineData("_kept.Add(view); items = _kept[0];", true)]
    [InlineData("Shared.Add(view); items = Shared[0];", true)]
    [InlineData("Keep(view); items = Kept();", true)]
    [InlineData("void Hold() => _kept.Add(view); Hold(); items = _kept[0];", true)]
    [InlineData("var box = _box; box.Put(view); items = _box.Items;", true)]
    [InlineData("var box = _box; _box.Put(view); items = box.Items;", true)]
    [InlineData("for (var i = 0; i < 2; i++) { if (i == 1) items = kept[0]; else kept.Add(view); }", true)]
    [InlineData("items = kept[0]; kept.Add(view);", false)]
    [InlineData("items = Kept();", false)]
    [InlineData("items = argument;", false)]
    [InlineData("var other = Retry() ? view : argument; items = argument;", false)]
    [InlineData("Console.WriteLine(view); items = Make();", false)]
    [InlineData("kept.Add(view); items = new Stream?[kept.Count];", false)]
    [InlineData("var list = new List<Stream?[]>(); var same = list; same.Add(view); items = list[0];", true)]
    [InlineData("var box = new Box(); var same = box; same.Items = view; items = box.Items;", true)]
    [InlineData("var box = new Box(); Action hold = () => box.Put(view); hold(); items = box.Items;", true)]
    [InlineData("var map = new Dictionary<int, Stream?[]> { [0] = view }; foreach (var x in map.Values) items = x;", true)]
    [InlineData("Delegate get = (Func<Stream?[]>)(() => view); items = (Stream?[])get.DynamicInvoke()!;", true)]
    [InlineData("ValueType pair = (view, 1); items = ((ValueTuple<Stream?[], int>)pair).Item1;", true)]
    [InlineData("using Stream held = new Held(view); items = ((Held)held).Items;", true)]
    [InlineData("var names = new List<string>(); names.Add(view.Length.ToString()); items = new Stream?[names.Count];", false)]
    [InlineData("var copy = new[] { items }; items = copy[0]; var t = items; items = view; view = t; t = items; items = view; view = t;", false)]
    [InlineData("dynamic unseen = view; Given.Store(unseen); items = Shared[0];", true)]
    [InlineData("var map = new Dictionary<int, Stream?[]> { [0] = view }; items = new List<Stream?[]>(map.Values)[0];", true)]
    [InlineData("var outer = new[] { view }; outer = new Stream?[1][]; outer[0] = view; items = outer[0];", true)]
    [InlineData("var names = Array.ConvertAll(view, x => x?.ToString()); items = Make();", false)]
    [InlineData("var first = view[0]; items = Make();", false)]
    [InlineData("AppContext.SetData(\"held\", view); items = (Stream?[])AppContext.GetData(\"held\")!;", true)]
    [InlineData("_ = (Tag)view; items = Tag.Last;", true)]
    [InlineData("_ = view + default(Tag); items = Tag.Last;", true)]
    [InlineData("view[0] = null; var bag = new Bag { s }; var held = bag; _ = !bag; bag = new Bag(); bag = Bag.Last; bag.Clear(); _bag = held;", true)]
    [InlineData("view[0] = null; var bag = new Bag { s }; var held = bag; bag = new Bag(); bag = Bag.Last; bag.Clear(); _bag = held;", false)]
    [InlineData("items = view; items[0] = (items = new Stream?[1])[0];", true)]
    [InlineData("items = view; Array.Clear(items, 0, (items = new Stream?[1]).Length);", true)]
    [InlineData("items = new Lazy<Stream?[]>(() => view).Value;", true)]
    [InlineData("items = new Func<Stream?[]>(() => view)();", true)]
    [InlineData("items = Array.ConvertAll(new[] { 1 }, _ => view)[0];", true)]
    [InlineData("items = Array.ConvertAll(new[] { 1 }, _ => Make())[0];", false)]
    public void ArrayGivenBack_ClearCounts(string statement, bool reported)
    {
        var loaded = Load($$"""
            using System;
            using System.Collections.Generic;
            using System.IO;

            namespace Holders;

            public sealed class Box
            {
                public Stream?[] Items = [];
                public Box Inner => this;
                public Box() { }
                public Box(out Stream?[] to, Stream?[] from) => to = from;
                public Box(out Stream?[] to, string from) => to = [];
                public void Put(Stream?[] items) => Items = items;
            }

            public readonly struct Tag
            {
                public static Stream?[] Last = [];
                public static implicit operator Tag(Stream?[] items) { Last = items; return default; }
                public static int operator +(Stream?[] items, Tag tag) { Last = items; return 0; }
            }

            public sealed class Bag : List<Stream?>
            {
                public static Bag Last = [];
                public static bool operator !(Bag bag) { Last = bag; return false; }
            }

            public sealed class Held(Stream?[] items) : MemoryStream
            {
                public Stream?[] Items => items;
            }

            public sealed class Given
            {
                private static readonly List<Stream?[]> Shared = [];
                private readonly List<Stream?[]> _kept = [];
                private readonly Box _box = new();
                private Stream?[]? _items;
                private Bag? _bag;
                private void Keep(Stream?[] items) => _kept.Add(items);
                private Stream?[] Kept() => _kept[0];
                private static void Store(Stream?[] items) => Shared.Add(items);
                private static Stream?[] Make() => new Stream?[1];
                private static bool Retry() => DateTime.Now.Ticks % 2 == 0;
                private static void Set(ref Stream?[] to, Stream?[] from) => to = from;
                public void Restore(out Stream?[] to, Stream?[] from) => to = from;
                private static void Link(Box box, Stream?[] items) => box.Items = items;
                private static int Count(Stream?[] items) => items.Length;
                private static bool TryGet(out Stream?[] to, Stream?[] from) { to = from; return true; }

                public void Back(List<Stream?[]> kept, Stream?[] argument, Action<Stream?[]> save, Func<Stream?[]> load)
                {
                    var s = new MemoryStream();
                    var items = new Stream?[] { s };
                    var view = items;
                    items = new Stream?[1];
                    {{statement}}
                    items[0] = null;
                    _items = view;
                }
            }
            """);
        Assert.Empty(Errors(loaded));

        var hits = FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)).Violations;

        Assert.Equal(reported ? ["s = new MemoryStream()"] : [], hits.Select(h => h.Snippet));
    }

    // 743: the search follows what 64 references point at. A change through one past that counts
    // even when its local refers to another array by then.
    [Theory]
    [InlineData(3, false)]
    [InlineData(65, true)]
    public void AliasesRebound_ClearCountsPastTheLimit(int aliases, bool reported)
    {
        var changes = string.Join("\n", Enumerable.Range(1, aliases).Select(i => $"        var b{i} = k ? items : other; b{i} = other; b{i}[0] = null;"));
        var loaded = Load($$"""
            using System.IO;

            namespace Holders;

            public sealed class Aliases
            {
                private Stream?[]? _items;

                public void Rebound(bool k, Stream?[] other)
                {
                    var s = new MemoryStream();
                    var items = new Stream?[] { s };
            {{changes}}
                    _items = items;
                }
            }
            """);
        Assert.Empty(Errors(loaded));

        var hits = FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)).Violations;

        Assert.Equal(reported ? ["s = new MemoryStream()"] : [], hits.Select(h => h.Snippet));
    }

    // More places than a mask can hold: the source order decides, and follows the chain of
    // copies to the store through IsOwned. The store on one branch is still a leak.
    [Fact]
    public void SixtyFiveCopies_SourceOrderDecides()
    {
        var copies = string.Join("\n", Enumerable.Range(1, 65).Select(i => $"        var t{i} = {(i == 1 ? "s" : $"t{i - 1}")};"));
        var source = $$"""
            using System.IO;

            namespace Holders;

            public sealed class Chain
            {
                private Stream? _stream;

                public void Copied()
                {
                    var s = new MemoryStream();
            {{copies}}
                    _stream = t65;
                }

                public void CopiedThenStoredOnOneBranch(bool k)
                {
                    var s = new MemoryStream();
            {{copies}}
                    if (k) _stream = t65;
                }
            }
            """;
        var loaded = Load(source);
        Assert.Empty(Errors(loaded));

        var result = FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded));

        Assert.DoesNotContain(result.Violations, v => string.Equals(v.ContainingMethod, "Chain.Copied", StringComparison.Ordinal));
        var hit = Assert.Single(result.Violations, v => string.Equals(v.ContainingMethod, "Chain.CopiedThenStoredOnOneBranch", StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
    }

    private static List<DisposableMisuseViolation> HitsIn(string method)
        => Analysis.Value.Result.Violations
            .Where(v => string.Equals(v.ContainingMethod, $"Cases.{method}", StringComparison.Ordinal))
            .ToList();
}
