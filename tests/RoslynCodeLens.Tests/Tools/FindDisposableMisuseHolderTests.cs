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

            // Control: `last` still refers to the array of an earlier pass, and its clear counts.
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

            // Known limit: `items` refers to another array when it is cleared, and `view` stores
            // the untouched first one, so nothing leaks. The approved conservative rule clears
            // every array a local was bound to, see StaleReferenceClearedAfterRefill.
            public void ArrayClearedAfterLocalRebound()
            {
                var s = new MemoryStream();
                var items = new Stream?[] { s };
                var view = items;
                items = new Stream?[1];
                items[0] = null;
                _items = view;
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
    public void Released_IsNotReported(string method) => Assert.Empty(HitsIn(method));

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
    [InlineData("StaleReferenceClearedAfterRefill", "s = new MemoryStream()")]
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
    [InlineData("ArrayClearedAfterLocalRebound", "s = new MemoryStream()")]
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
