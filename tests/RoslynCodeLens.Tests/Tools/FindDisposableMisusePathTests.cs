using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issues 675 and 658: a disposable handed on through a call whose result is kept in a local,
/// and which paths of a method count for a hand-off. Each method of <see cref="Source"/> is one
/// case, and every rule has a "still reported" control beside it.
/// </summary>
public class FindDisposableMisusePathTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Runtime.InteropServices;
        using System.Threading.Tasks;

        namespace Paths;

        public sealed class Widget : IDisposable { public void Dispose() { } }

        public sealed class Pack : IDisposable
        {
            public Pack(Widget w) { W = w; }
            public Widget W { get; }
            public void Dispose() { }
        }

        public sealed class Holder : IDisposable
        {
            public Holder(Stream s) { S = s; }
            public Stream S { get; }
            public void Dispose() { }
        }

        public sealed class Resource : IDisposable
        {
            public bool Ok { get; set; }
            public void Dispose() { }
        }

        public sealed class Ticket
        {
            private Ticket(Resource r) { R = r; }
            public Resource R { get; }
            public static implicit operator Ticket?(Resource r) => r.Ok ? new Ticket(r) : null;
        }

        public sealed class Cases
        {
            private Stream[]? _items;
            private Ticket? _ticket;
            private HashSet<Stream>? _set;
            private Holder?[]? _holders;
            private List<Widget> _widgets = new();
            private List<Stream> _streams = new();
            private Pack? _pack;
            private bool _ok;
            private Stream? _stream;
            private Stream? _other;
            private Holder? _h;
            private Action? _cleanup;

            // 675: the result of a call that can hold the value, kept in a local and then stored.
            public void CallResultInLocalStored()
            {
                var current = _widgets;
                var widget = new Widget();
                var next = With(current, widget);
                _widgets = next;
            }

            // 675: the same, then returned.
            public List<Widget> CallResultInLocalReturned()
            {
                var widget = new Widget();
                var next = With(_widgets, widget);
                return next;
            }

            // Control: a bool computed from the value cannot hold it.
            public void KeptInBoolLocal()
            {
                var w = new Widget();
                var ok = Validate(w);
                _ok = ok;
            }

            // Control: a using local initialised by the call disposes the pack, not the widget it
            // holds, so storing the pack does not hand the widget on.
            public void CallResultInUsingLocalStored()
            {
                var w = new Widget();
                using var r = Wrap(w);
                _pack = r;
            }

            // Control: the result stays in a local that never leaves the method.
            public void CallResultInLocalNotLeaving()
            {
                var w = new Widget();
                var next = With(_widgets, w);
                next = null;
            }

            // 658: the issue's two methods. Both leak `s` when `keep` is false.
            void Load(string path, bool keep)
            {
                var s = File.OpenRead(path);
                if (keep) _stream = s;   // keep == false: the file stays open
            }

            Stream Open(string path, bool keep)
            {
                var s = File.OpenRead(path);
                return keep ? new BufferedStream(s) : Stream.Null;   // keep == false: s leaks
            }

            // 658: no section stores the value when `k` is neither 1 nor 2.
            public void StoredInOneSwitchSection(int k)
            {
                var s = new MemoryStream();
                switch (k)
                {
                    case 1:
                        _stream = s;
                        break;
                    case 2:
                        break;
                }
            }

            // 658: the value goes into another local, which is stored on one path only.
            public void AliasStoredConditionally(bool k)
            {
                var s = new MemoryStream();
                var t = s;
                if (k) _stream = t;
            }

            // 658: the loop body may not run at all.
            public void StoredInLoopThatMaySkip(int n)
            {
                var s = new MemoryStream();
                for (var i = 0; i < n; i++)
                    _stream = s;
            }

            // 658: conditions are not correlated, so the path with both false is a leak.
            public void CorrelatedConditions(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s;
                if (!k) s.Dispose();
            }

            // 658: an await splits the method, and the store after it is still on one branch.
            public async Task StoredAfterAwaitOnOneBranch(bool k)
            {
                var s = new MemoryStream();
                await Task.Yield();
                if (k) _stream = s;
            }

            // 658: the local is declared in a local function, which has its own paths.
            public void LocalFunctionConditionalStore(bool k)
            {
                Store();

                void Store()
                {
                    var s = new MemoryStream();
                    if (k) _stream = s;
                }
            }

            // 658: the wrapper exists on one switch arm, and the other arm drops the value.
            public void WrapperInOneSwitchArmStored(int k)
            {
                var s = new MemoryStream();
                _h = k switch { 1 => new Holder(s), _ => null };
            }

            // 658 with 675: the call result kept in a local is stored on one path only.
            public void CallResultInLocalStoredConditionally(bool k)
            {
                var s = new MemoryStream();
                var next = With(_streams, s);
                if (k) _streams = next;
            }

            // The first pass stores the declared value, but each pass then writes a new one, and
            // the value written by the last pass is never released. Only declarations are
            // classified, so the declaration stands for the values its local takes in the loop.
            public void StoredThenReplacedInDoLoop(int n)
            {
                var s = new MemoryStream();
                do
                {
                    _stream = s;
                    s = new MemoryStream();
                }
                while (--n > 0);
            }

            // 658: the alias gets the value on one arm only, so storing the alias does not store
            // the value when `k` is false.
            public void AliasThroughConditionalStored(bool k)
            {
                var s = new MemoryStream();
                var t = k ? s : null;
                _stream = t;
            }

            // Control: the early return hands the value on, and the other path disposes it.
            public Stream? EarlyReturnThenDispose(bool k)
            {
                var s = new MemoryStream();
                if (k) return s;
                s.Dispose();
                return null;
            }

            // Control: a factory that disposes the value when it fails and rethrows.
            public Stream TryReturnCatchDisposeRethrow()
            {
                var s = new MemoryStream();
                try
                {
                    s.WriteByte(1);
                    return s;
                }
                catch
                {
                    s.Dispose();
                    throw;
                }
            }

            // Control: each branch stores the value.
            public void StoredOnBothBranches(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else _other = s;
            }

            // Control: one branch stores the value and the other disposes it.
            public void StoredOrDisposed(bool k)
            {
                var s = new MemoryStream();
                if (k) _stream = s; else s.Dispose();
            }

            // Control: the store clears the local, and the finally disposes what is left.
            public void StoredThenNullConditionalDisposeInFinally(bool k)
            {
                Stream? s = new MemoryStream();
                try
                {
                    if (k)
                    {
                        _stream = s;
                        s = null;
                    }
                }
                finally
                {
                    s?.Dispose();
                }
            }

            // Control: an await before an unconditional store.
            public async Task StoredAfterAwait()
            {
                var s = new MemoryStream();
                await Task.Yield();
                _stream = s;
            }

            // Control: a loop after the store does not touch the local.
            public void StoredThenUnrelatedLoop(int n)
            {
                var s = new MemoryStream();
                _stream = s;
                for (var i = 0; i < n; i++)
                    Console.WriteLine(i);
            }

            // Control: the store clears the local, and a null-guarded disposal in the finally
            // disposes what is left.
            public void StoredThenNullGuardedDisposeInFinally(bool k)
            {
                Stream? s = new MemoryStream();
                try
                {
                    if (k)
                    {
                        _stream = s;
                        s = null;
                    }
                }
                finally
                {
                    if (s != null) s.Dispose();
                }
            }

            // Control: an alias stored on one branch, and the value disposed on the other.
            public void AliasStoredOrValueDisposed(bool k)
            {
                var s = new MemoryStream();
                var t = s;
                if (k) _stream = t; else s.Dispose();
            }

            // The same with the alias initialised from a parenthesized read.
            public void ParenthesizedAliasStoredOrNullGuardedAliasDisposed(bool k)
            {
                var s = new MemoryStream();
                Stream? t = (s);
                if (k) _stream = s; else if (t != null) t.Dispose();
            }

            // Control: the same with the alias assigned, not initialised.
            public void AliasAssignedThenStoredOrValueDisposed(bool k)
            {
                var s = new MemoryStream();
                Stream t;
                t = s;
                if (k) _stream = t; else s.Dispose();
            }

            // Control: clearing the alias does not drop the value, which `s` still holds.
            public void AliasClearedThenStoredOrValueDisposed(bool k)
            {
                var s = new MemoryStream();
                Stream? t = s;
                t = null;
                if (k) _stream = s; else s.Dispose();
            }

            // Control: the alias keeps the first value after the local gets a new one, and the
            // alias is stored.
            public void AliasStoredAfterValueReplaced()
            {
                Stream s = new MemoryStream();
                var t = s;
                s = new MemoryStream();
                _stream = t;
                s.Dispose();
            }

            // Control: the alias is cleared only after one branch stored it and the other
            // disposed the value.
            public void AliasStoredOrValueDisposedThenCleared(bool k)
            {
                var s = new MemoryStream();
                Stream? t = s;
                if (k) _stream = t; else s.Dispose();
                t = null;
            }

            // Control: the local is cleared only after one branch stored the alias and the other
            // disposed the value.
            public void AliasStoredOrValueDisposedThenLocalCleared(bool k)
            {
                Stream? s = new MemoryStream();
                var t = s;
                if (k) _stream = t; else s.Dispose();
                s = null;
            }

            // Control: the alias is stored and the local cleared, and the finally disposes what
            // the local still holds.
            public void AliasStoredThenLocalClearedNullConditionalDisposeInFinally(bool k)
            {
                Stream? s = new MemoryStream();
                var t = s;
                try
                {
                    if (k)
                    {
                        _stream = t;
                        s = null;
                    }
                }
                finally
                {
                    s?.Dispose();
                }
            }

            // An alias that is only made hands nothing on, and the throw skips the disposal.
            public void AliasMadeThenThrowBeforeDispose(bool bad)
            {
                var s = new MemoryStream();
                var t = s;
                if (bad) throw new InvalidOperationException();
                s.Dispose();
            }

            // The alias gets the value on one branch only, so storing it does not store the
            // value when `k` is false.
            public void AliasAssignedOnOneBranchThenStored(bool k, Stream other)
            {
                var s = new MemoryStream();
                Stream t = other;
                if (k) t = s;
                _stream = t;
            }

            // 690 shape 4: the early return releases the value, and on the other path the wrapper
            // that replaces it is returned, which hands the value on inside the wrapper.
            public Stream ReturnedThenWrappedInItselfAndReturned(bool k)
            {
                Stream s = new MemoryStream();
                if (k) return s;
                s = new BufferedStream(s);
                return s;
            }

            // A wrapper kept in a local and returned on one path, and the value disposed on the
            // other. The reader itself is dropped on the path that disposes the value.
            public StreamReader? WrapperReturnedOrValueDisposed(bool k)
            {
                var s = new MemoryStream();
                var r = new StreamReader(s);
                if (!k)
                {
                    s.Dispose();
                    return null;
                }

                return r;
            }

            // A wrapper kept in a local and stored on one branch, and the value disposed on the
            // other, where the holder is dropped.
            public void WrapperInLocalStoredOrValueDisposed(bool k)
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                if (k) _h = h; else s.Dispose();
            }

            // A wrapper that is stored on every path: the wrapper may leave the value open.
            public void WrapperStored()
            {
                var s = new MemoryStream();
                _h = new Holder(s);
            }

            // A wrapper on one branch and a disposal on the other.
            public void WrapperOnOneBranchDisposedOnOther(bool k)
            {
                var s = new MemoryStream();
                if (k) _h = new Holder(s); else s.Dispose();
            }

            // Control: one path stores the value, and the other hands it to an alias that is
            // returned after the local is cleared.
            public Stream? StoredOrAliasReturnedAfterLocalCleared(bool k)
            {
                Stream? s = new MemoryStream();
                if (k)
                {
                    _stream = s;
                    return null;
                }

                var r = s;
                s = null;
                return r;
            }

            // Control: the same inside a try whose finally disposes what the local still holds.
            public Stream? StoredOrAliasReturnedAfterLocalClearedInTry(bool k)
            {
                Stream? s = new MemoryStream();
                try
                {
                    Init(s);
                    if (k)
                    {
                        _stream = s;
                        s = null;
                        return null;
                    }

                    var result = s;
                    s = null;
                    return result;
                }
                finally
                {
                    s?.Dispose();
                }
            }

            // Control: one path returns the value, and the other returns an alias of it after
            // the local gets a new value, which is disposed.
            public Stream ReturnedOrAliasReturnedAfterLocalReplaced(bool k)
            {
                Stream s = new MemoryStream();
                if (k) return s;
                var r = s;
                s = new MemoryStream();
                s.Dispose();
                return r;
            }

            // Control: the value goes through two aliases, and the second is returned after the
            // local is cleared.
            public Stream? AliasOfAliasReturnedAfterLocalCleared(bool k)
            {
                Stream? s = new MemoryStream();
                if (k)
                {
                    _stream = s;
                    return null;
                }

                var t = s;
                var u = t;
                s = null;
                return u;
            }

            // 658: the delegate that disposes the value is stored on one path only.
            public void DisposingDelegateStoredConditionally(bool k)
            {
                var s = new MemoryStream();
                if (k) _cleanup = () => s.Dispose();
            }

            // 658: the other path makes a disposing delegate, but never runs or stores it.
            public void StoredOrDisposingDelegateDropped(bool k)
            {
                var s = new MemoryStream();
                if (k)
                {
                    _stream = s;
                }
                else
                {
                    Action a = () => s.Dispose();
                }
            }

            // Control: one path stores a disposing delegate, and the other disposes the value.
            public void DisposingDelegateStoredOrDisposed(bool k)
            {
                var s = new MemoryStream();
                if (k) _cleanup = () => s.Dispose(); else s.Dispose();
            }

            // Control: an alias stored on one branch and disposed under a null test of the alias
            // on the other.
            public void AliasStoredOrNullGuardedAliasDisposed(bool k)
            {
                var s = new MemoryStream();
                var t = s;
                if (k) _stream = t;
                else if (t != null) t.Dispose();
            }

            // Control: the alias still holds the value on the path that skips its write, and
            // both paths return the value.
            public Stream AliasReplacedOnOneBranchOrReturned(bool replace, Stream other)
            {
                var s = new MemoryStream();
                Stream t = s;
                if (replace)
                {
                    t = other;
                    return s;
                }

                return t;
            }

            // The alias is replaced on one branch before it is returned, so that branch drops
            // the value.
            public Stream AliasReplacedOnOneBranchThenReturned(bool replace, Stream other)
            {
                var s = new MemoryStream();
                Stream t = s;
                if (replace) t = other;
                return t;
            }

            // The store comes before the alias's write in source order, but runs only after a
            // jump back past the write, so it stores the other stream.
            public void AliasStoredAfterJumpBackPastItsWrite(Stream other)
            {
                var s = new MemoryStream();
                Stream t = s;
                goto Replace;
            Publish:
                _stream = t;
                return;
            Replace:
                t = other;
                goto Publish;
            }

            // The conversion may give null for a live value, so a null test of the ticket is no
            // null test of the value, and the path where it is null drops the value.
            public void ConvertedStoredUnderNullTest()
            {
                var s = new Resource();
                Ticket? t = s;
                if (t != null) _ticket = t;
            }

            // A copy of the converted value is null exactly when the conversion gave null, so its
            // null test is no null test of the value either.
            public void CopyOfConvertedStoredUnderNullTest()
            {
                var s = new Resource();
                Ticket? t = s;
                var u = t;
                if (u != null) _ticket = u;
            }

            // Control: the converted value is stored on every path.
            public void ConvertedStored()
            {
                var s = new Resource();
                Ticket? t = s;
                _ticket = t;
            }

            // Control: the array that holds the value is stored on one branch, and the value
            // disposed on the other.
            public void ArrayStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                if (keep) _items = items; else s.Dispose();
            }

            // The array that holds the value is stored on one branch only.
            public void ArrayStoredConditionally(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                if (keep) _items = items;
            }

            // Control: the same with a collection initializer.
            public void ListStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var list = new List<Stream> { s };
                if (keep) _streams = list; else s.Dispose();
            }

            // The local is declared in a finally and stored on one branch only: the other branch
            // leaves its scope at the end of the finally.
            public void DeclaredInFinallyStoredConditionally(bool keep)
            {
                try
                {
                    Init(Stream.Null);
                }
                finally
                {
                    var s = new MemoryStream();
                    if (keep) _stream = s;
                }
            }

            // Control: declared in a finally and stored on every path.
            public void DeclaredInFinallyStored()
            {
                try
                {
                    Init(Stream.Null);
                }
                finally
                {
                    var s = new MemoryStream();
                    _stream = s;
                }
            }

            // Control: the path that clears the local throws, so only the store completes
            // normally.
            public void ClearedThenThrowOrStored(bool abort)
            {
                Stream? s = new MemoryStream();
                if (abort)
                {
                    s = null;
                    throw new InvalidOperationException();
                }

                _stream = s;
            }

            // The path that clears the local returns normally.
            public void ClearedThenReturnOrStored(bool abort)
            {
                Stream? s = new MemoryStream();
                if (abort)
                {
                    s = null;
                    return;
                }

                _stream = s;
            }

            // Disposing the value that replaced the local does not release the first one.
            public void ReplacedThenDisposedOrStored(bool k)
            {
                Stream s = new MemoryStream();
                if (k)
                {
                    s = Stream.Null;
                    s.Dispose();
                    return;
                }

                _stream = s;
            }

            // The throw after the clear is caught in the method, which then returns normally
            // without the value.
            public void ClearedThenCaughtThrowOrStored(bool k)
            {
                Stream? s = new MemoryStream();
                if (k)
                {
                    try
                    {
                        s = null;
                        throw new InvalidOperationException();
                    }
                    catch (InvalidOperationException)
                    {
                    }

                    return;
                }

                _stream = s;
            }

            // The goto inside the loop jumps back past the alias's write, so the store can run
            // after the write and store the other stream.
            public void AliasStoredAfterJumpFromLoopPastItsWrite(bool k, bool j, Stream other)
            {
                var s = new MemoryStream();
                Stream t = s;
                goto Start;
            Publish:
                _stream = t;
                return;
            Start:
                while (k)
                {
                    if (j) goto Publish;
                    t = other;
                }

                s.Dispose();
            }

            // Known limit: the store inside the local function cannot be placed on the method's
            // graph, so the source order decides and takes the conditional store.
            public void ConditionalStoreBesideStoreInUncalledLocalFunction(bool keep)
            {
                var s = new MemoryStream();
                if (keep) _stream = s;
                void Inner() { _stream = s; }
            }

            // The goto and label of an uncalled local function do not move the alias's write.
            public void ConditionalStoreBesideLabelledLocalFunction(bool keep)
            {
                void Inner() { L: goto L; }
                var s = new MemoryStream();
                if (keep) _stream = s;
                Stream? t = s;
                t = null;
            }

            // The array's element is replaced before the array is stored.
            public void ArrayElementReplacedThenStoredOrValueDisposed(bool replace, bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                if (replace) items[0] = Stream.Null;
                if (keep) _items = items; else s.Dispose();
            }

            // The list is cleared before it is stored.
            public void ListClearedThenStoredOrValueDisposed(bool clear, bool keep)
            {
                var s = new MemoryStream();
                var list = new List<Stream> { s };
                if (clear) list.Clear();
                if (keep) _streams = list; else s.Dispose();
            }

            // The catch takes the throw after the clear and completes normally without the value.
            public void StoredOrClearedThenCaughtThrow(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                }
                else
                {
                    try
                    {
                        s = null;
                        throw new InvalidOperationException();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }

            // Control: the catch rethrows, so the clear is on an exception path only.
            public void StoredOrClearedThenCaughtAndRethrown(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                }
                else
                {
                    try
                    {
                        s = null;
                        throw new InvalidOperationException();
                    }
                    catch (InvalidOperationException)
                    {
                        throw;
                    }
                }
            }

            // Control: the catch is for another exception type, so the throw escapes.
            public void StoredOrClearedThenThrowPastOtherCatch(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                }
                else
                {
                    try
                    {
                        s = null;
                        throw new InvalidOperationException();
                    }
                    catch (ArgumentException)
                    {
                    }
                }
            }

            // The same caught throw inside a finally that the try's normal exit runs.
            public void StoredOrClearedThenCaughtThrowInFinally(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                try
                {
                    Init(Stream.Null);
                }
                finally
                {
                    try
                    {
                        s = null;
                        throw new InvalidOperationException();
                    }
                    catch (InvalidOperationException)
                    {
                    }
                }
            }

            // Control: after the clear the local is null, so the null test throws.
            public void StoredOrClearedThenNullTestedThrow(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                s = null;
                if (s is null) throw new InvalidOperationException();
            }

            // After the clear the local is null, so the test for not null does not throw.
            public void StoredOrClearedThenNotNullTestedThrow(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                s = null;
                if (s != null) throw new InvalidOperationException();
            }

            // Known limit: the array goes to a method that replaces its element before it is
            // stored. The change is not visible in this method, so the fold still counts the
            // store and the leak on the replacing path goes unreported, as before the path search.
            public void ArrayPassedOnThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new[] { s };
                Mutate(items);
                if (keep) _items = items; else s.Dispose();
            }

            private static void Mutate(Stream[] a) => a[0] = Stream.Null;

            // Control: the array goes to a method that only reads it.
            public void ArrayReadByCallThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                Touch(items);
                if (keep) _items = items; else s.Dispose();
            }

            private static void Touch(Stream[] a) { }

            // Control: the element goes to an `in` parameter, which can only read it.
            public void ArrayElementPassedInThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                Inspect(in items[0]);
                if (keep) _items = items; else s.Dispose();
            }

            // Control: the element goes to a `ref readonly` parameter.
            public void ArrayElementPassedRefReadonlyThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                Peek(ref items[0]);
                if (keep) _items = items; else s.Dispose();
            }

            // Control: a `ref readonly` local over the element can only read it.
            public void ArrayElementInRefReadonlyLocalThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                ref readonly var first = ref items[0];
                if (keep) _items = items; else s.Dispose();
            }

            // The element goes to a `ref` parameter, which can replace it.
            public void ArrayElementPassedByRefThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                Replace(ref items[0]);
                if (keep) _items = items; else s.Dispose();
            }

            private static void Inspect(in Stream s) { }

            private static void Peek(ref readonly Stream s) { }

            private static void Replace(ref Stream s) => s = Stream.Null;

            private (Stream?, int) _pair;

            // The tuple's item is cleared before the tuple is stored.
            public void TupleItemClearedThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var pair = ((Stream?)s, 0);
                pair.Item1 = null;
                if (keep) _pair = pair; else s.Dispose();
            }

            // The array local goes to a `ref` parameter, which can replace the array.
            public void ArrayResetByRefThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                Reset(ref items);
                if (keep) _items = items; else s.Dispose();
            }

            private static void Reset(ref Stream[] a) => a = [];

            // A writable ref local over the array local can replace the array.
            public void ArrayInRefLocalThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                ref var alias = ref items;
                if (keep) _items = items; else s.Dispose();
            }

            // A `ref readonly` local over the array local cannot replace the array, but it can
            // still replace its elements, `alias[0] = Stream.Null;`.
            public void ArrayInRefReadonlyLocalThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                ref readonly var alias = ref items;
                alias[0] = Stream.Null;
                if (keep) _items = items; else s.Dispose();
            }

            // Control: a `ref readonly` local over the tuple local can only read it.
            public void TupleInRefReadonlyLocalThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var pair = ((Stream?)s, 0);
                ref readonly var alias = ref pair;
                if (keep) _pair = pair; else s.Dispose();
            }

            // The alias is assigned in a switch section and stored later in the same section.
            public void AliasAssignedInSwitchSectionThenStoredOrValueDisposed(int n)
            {
                var s = new MemoryStream();
                switch (n)
                {
                    case 0:
                        Stream t;
                        t = s;
                        _stream = t;
                        break;
                    default:
                        s.Dispose();
                        break;
                }
            }

            // A span over the list can replace its elements before the list is stored.
            public void ListSpannedThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var list = new List<Stream> { s };
                CollectionsMarshal.AsSpan(list)[0] = Stream.Null;
                if (keep) _streams = list; else s.Dispose();
            }

            // The first catch surely takes the throw and throws again, so the empty catch after
            // it never runs and no path completes normally without the value.
            public void StoredOrClearedThenThrowPastCatchThatThrowsBeforeEmptyCatch(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                try
                {
                    s = null;
                    throw new InvalidOperationException();
                }
                catch (InvalidOperationException)
                {
                    throw new InvalidOperationException();
                }
                catch (Exception)
                {
                }
            }

            // Control: the first catch that surely takes the throw is the empty one, so the path
            // completes normally without the value.
            public void StoredOrClearedThenThrowIntoEmptyCatchBeforeThrowingCatch(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                try
                {
                    s = null;
                    throw new InvalidOperationException();
                }
                catch (InvalidOperationException)
                {
                }
                catch (Exception)
                {
                    throw;
                }
            }

            // The inner try has no catch for the throw, so it goes on to the outer catch, which
            // completes normally without the value.
            public void StoredOrClearedThenThrowPastInnerToOuterCatch(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                try
                {
                    try
                    {
                        s = null;
                        throw new InvalidOperationException();
                    }
                    catch (ArgumentException)
                    {
                    }
                }
                catch (InvalidOperationException)
                {
                }
            }

            // The holder of the value is put in an array, the array's element is cleared, and the
            // array is stored on one branch only: the clear must not count as a hand-off.
            public void WrapperInArrayClearedThenStoredConditionally(bool k)
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                var arr = new Holder?[] { h };
                arr[0] = null;
                if (k) _holders = arr;
            }

            // The wrap after the clear makes the local non-null again, so the null test does not
            // throw and the path that lost the value completes normally.
            public void StoredOrClearedThenWrappedThenNullTestedThrow(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                s = null;
                s = new BufferedStream(s!);
                if (s is null) throw new InvalidOperationException();
            }

            // Control: the array is cleared and stored, and the value is stored through its own
            // local, so the clear drops the value from the array only.
            public void ArrayClearedThenStoredAndValueStored()
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                Array.Clear(items);
                _items = items;
                _stream = s;
            }

            // Control: the element is replaced only after the value is disposed.
            public void ArrayStoredOrValueDisposedThenElementReplaced(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                if (keep)
                {
                    _items = items;
                }
                else
                {
                    s.Dispose();
                    items[0] = Stream.Null;
                }
            }

            // Control, a known limit: the throw runs a finally before its catch, so the search
            // falls back to the source order.
            public void StoredOrReplacedThenThrowThroughFinally(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                try
                {
                    try
                    {
                        s = Stream.Null;
                        throw new InvalidOperationException();
                    }
                    finally
                    {
                        s = null;
                    }
                }
                catch (InvalidOperationException)
                {
                    if (s is null) throw;
                }
            }

            // Control, a known limit: a rethrow falls back to the source order.
            public void StoredOrClearedThenRethrownPastOtherCatch(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                try
                {
                    try
                    {
                        s = null;
                        throw new InvalidOperationException();
                    }
                    catch (InvalidOperationException)
                    {
                        throw;
                    }
                }
                catch (ArgumentException)
                {
                }
            }

            // Control, a known limit: a catch with a filter falls back to the source order.
            public void StoredOrClearedThenThrowPastFilter(bool keep)
            {
                Stream? s = new MemoryStream();
                if (keep)
                {
                    _stream = s;
                    return;
                }

                try
                {
                    s = null;
                    throw new InvalidOperationException();
                }
                catch (InvalidOperationException) when (s is not null)
                {
                }
            }

            // Control: adding to the list cannot drop the value.
            public void ListAddedToThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var list = new List<Stream> { s };
                list.Add(Stream.Null);
                if (keep) _streams = list; else s.Dispose();
            }

            // The set may drop the value before it is stored.
            public void SetFilteredThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var set = new HashSet<Stream> { s };
                set.RemoveWhere(x => x.CanRead);
                if (keep) _set = set; else s.Dispose();
            }

            // Array.Copy overwrites the value in the array before it is stored.
            public void ArrayCopiedIntoThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var items = new Stream[] { s };
                Array.Copy(new[] { Stream.Null }, items, 1);
                if (keep) _items = items; else s.Dispose();
            }

            // Control: the list is only searched before it is stored.
            public void ListSearchedThenStoredOrValueDisposed(bool keep)
            {
                var s = new MemoryStream();
                var list = new List<Stream> { s };
                if (list.Contains(s) && keep) _streams = list; else s.Dispose();
            }

            private static void Init(Stream s) { }

            private static Pack Wrap(Widget w) => new(w);

            private static List<Stream> With(List<Stream> current, Stream s) => new(current) { s };

            private static List<Widget> With(List<Widget> current, Widget w) => new(current) { w };

            private static bool Validate(Widget w) => true;
        }
        """;

    private static readonly Lazy<(LoadedSolution Loaded, FindDisposableMisuseResult Result)> Analysis = new(() =>
    {
        var loaded = Load(Source);
        return (loaded, FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)));
    });

    private static LoadedSolution Load(string source)
        => WithoutTestFrameworks(RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Paths.cs", source)).Loaded);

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
    [InlineData("CallResultInLocalStored")]
    [InlineData("CallResultInLocalReturned")]
    [InlineData("EarlyReturnThenDispose")]
    [InlineData("TryReturnCatchDisposeRethrow")]
    [InlineData("StoredOnBothBranches")]
    [InlineData("StoredOrDisposed")]
    [InlineData("StoredThenNullConditionalDisposeInFinally")]
    [InlineData("StoredAfterAwait")]
    [InlineData("StoredThenUnrelatedLoop")]
    [InlineData("StoredThenNullGuardedDisposeInFinally")]
    [InlineData("AliasStoredOrValueDisposed")]
    [InlineData("AliasAssignedThenStoredOrValueDisposed")]
    [InlineData("AliasClearedThenStoredOrValueDisposed")]
    [InlineData("AliasStoredAfterValueReplaced")]
    [InlineData("AliasStoredOrValueDisposedThenCleared")]
    [InlineData("AliasStoredOrValueDisposedThenLocalCleared")]
    [InlineData("AliasStoredThenLocalClearedNullConditionalDisposeInFinally")]
    [InlineData("StoredOrAliasReturnedAfterLocalCleared")]
    [InlineData("StoredOrAliasReturnedAfterLocalClearedInTry")]
    [InlineData("ReturnedOrAliasReturnedAfterLocalReplaced")]
    [InlineData("AliasOfAliasReturnedAfterLocalCleared")]
    [InlineData("DisposingDelegateStoredOrDisposed")]
    [InlineData("AliasStoredOrNullGuardedAliasDisposed")]
    [InlineData("ParenthesizedAliasStoredOrNullGuardedAliasDisposed")]
    [InlineData("AliasAssignedInSwitchSectionThenStoredOrValueDisposed")]
    public void Released_IsNotReported(string method) => Assert.Empty(HitsIn(method));

    [Theory]
    [InlineData("KeptInBoolLocal", "w = new Widget()")]
    [InlineData("CallResultInUsingLocalStored", "w = new Widget()")]
    [InlineData("CallResultInLocalNotLeaving", "w = new Widget()")]
    [InlineData("Load", "s = File.OpenRead(path)")]
    [InlineData("Open", "s = File.OpenRead(path)")]
    [InlineData("StoredInOneSwitchSection", "s = new MemoryStream()")]
    [InlineData("AliasStoredConditionally", "s = new MemoryStream()")]
    [InlineData("StoredInLoopThatMaySkip", "s = new MemoryStream()")]
    [InlineData("CorrelatedConditions", "s = new MemoryStream()")]
    [InlineData("StoredAfterAwaitOnOneBranch", "s = new MemoryStream()")]
    [InlineData("LocalFunctionConditionalStore", "s = new MemoryStream()")]
    [InlineData("WrapperInOneSwitchArmStored", "s = new MemoryStream()")]
    [InlineData("CallResultInLocalStoredConditionally", "s = new MemoryStream()")]
    [InlineData("StoredThenReplacedInDoLoop", "s = new MemoryStream()")]
    [InlineData("AliasThroughConditionalStored", "s = new MemoryStream()")]
    [InlineData("AliasMadeThenThrowBeforeDispose", "s = new MemoryStream()")]
    [InlineData("AliasAssignedOnOneBranchThenStored", "s = new MemoryStream()")]
    [InlineData("DisposingDelegateStoredConditionally", "s = new MemoryStream()")]
    [InlineData("StoredOrDisposingDelegateDropped", "s = new MemoryStream()")]
    public void Kept_IsReportedAsNotDisposed(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    // `hits` counts every hit in the method, so the result for a wrapper kept in a local is
    // pinned too, see WrapperInLocal_IsJudgedOnItsOwnPaths.
    [Theory]
    [InlineData("WrapperStored", 1)]
    [InlineData("WrapperOnOneBranchDisposedOnOther", 1)]
    [InlineData("WrapperReturnedOrValueDisposed", 2)]
    [InlineData("WrapperInLocalStoredOrValueDisposed", 2)]
    [InlineData("ReturnedThenWrappedInItselfAndReturned", 1)]
    public void HandedToAWrapper_IsTransferred(string method, int hits)
    {
        var all = HitsIn(method);
        Assert.Equal(hits, all.Count);
        var hit = Assert.Single(all, h => string.Equals(h.Snippet, "s = new MemoryStream()", StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.OwnershipTransferred, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Info, hit.Severity);
    }

    // The wrapper itself is dropped on the path that disposes the value, so it is reported.
    [Theory]
    [InlineData("WrapperReturnedOrValueDisposed", "r = new StreamReader(s)")]
    [InlineData("WrapperInLocalStoredOrValueDisposed", "h = new Holder(s)")]
    public void WrapperInLocal_IsJudgedOnItsOwnPaths(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method), h => string.Equals(h.Snippet, snippet, StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
    }

    // Shapes from the review of #691 that the path search must not report.
    [Theory]
    [InlineData("AliasReplacedOnOneBranchOrReturned")]
    [InlineData("ConvertedStored")]
    [InlineData("ArrayStoredOrValueDisposed")]
    [InlineData("ListStoredOrValueDisposed")]
    [InlineData("DeclaredInFinallyStored")]
    [InlineData("ClearedThenThrowOrStored")]
    [InlineData("StoredOrClearedThenCaughtAndRethrown")]
    [InlineData("StoredOrClearedThenThrowPastOtherCatch")]
    [InlineData("StoredOrClearedThenNullTestedThrow")]
    [InlineData("ArrayReadByCallThenStoredOrValueDisposed")]
    [InlineData("ListSearchedThenStoredOrValueDisposed")]
    [InlineData("ArrayPassedOnThenStoredOrValueDisposed")]
    [InlineData("ListAddedToThenStoredOrValueDisposed")]
    [InlineData("ArrayStoredOrValueDisposedThenElementReplaced")]
    [InlineData("ArrayClearedThenStoredAndValueStored")]
    [InlineData("StoredOrReplacedThenThrowThroughFinally")]
    [InlineData("StoredOrClearedThenRethrownPastOtherCatch")]
    [InlineData("StoredOrClearedThenThrowPastFilter")]
    [InlineData("ArrayElementPassedInThenStoredOrValueDisposed")]
    [InlineData("ArrayElementPassedRefReadonlyThenStoredOrValueDisposed")]
    [InlineData("ArrayElementInRefReadonlyLocalThenStoredOrValueDisposed")]
    [InlineData("StoredOrClearedThenThrowPastCatchThatThrowsBeforeEmptyCatch")]
    [InlineData("TupleInRefReadonlyLocalThenStoredOrValueDisposed")]
    public void ReviewShape_Released_IsNotReported(string method) => Assert.Empty(HitsIn(method));

    // Shapes from the review of #691 that leak the value on one normal path.
    [Theory]
    [InlineData("AliasReplacedOnOneBranchThenReturned", "s = new MemoryStream()")]
    [InlineData("AliasStoredAfterJumpBackPastItsWrite", "s = new MemoryStream()")]
    [InlineData("ConvertedStoredUnderNullTest", "s = new Resource()")]
    [InlineData("CopyOfConvertedStoredUnderNullTest", "s = new Resource()")]
    [InlineData("ArrayStoredConditionally", "s = new MemoryStream()")]
    [InlineData("DeclaredInFinallyStoredConditionally", "s = new MemoryStream()")]
    [InlineData("ClearedThenReturnOrStored", "s = new MemoryStream()")]
    [InlineData("ReplacedThenDisposedOrStored", "s = new MemoryStream()")]
    [InlineData("ClearedThenCaughtThrowOrStored", "s = new MemoryStream()")]
    [InlineData("AliasStoredAfterJumpFromLoopPastItsWrite", "s = new MemoryStream()")]
    [InlineData("ConditionalStoreBesideLabelledLocalFunction", "s = new MemoryStream()")]
    [InlineData("ArrayElementReplacedThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("ListClearedThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("SetFilteredThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("ArrayCopiedIntoThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("StoredOrClearedThenCaughtThrow", "s = new MemoryStream()")]
    [InlineData("StoredOrClearedThenCaughtThrowInFinally", "s = new MemoryStream()")]
    [InlineData("StoredOrClearedThenNotNullTestedThrow", "s = new MemoryStream()")]
    [InlineData("ArrayElementPassedByRefThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("StoredOrClearedThenThrowPastInnerToOuterCatch", "s = new MemoryStream()")]
    [InlineData("StoredOrClearedThenThrowIntoEmptyCatchBeforeThrowingCatch", "s = new MemoryStream()")]
    [InlineData("TupleItemClearedThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("ArrayResetByRefThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("ListSpannedThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("ArrayInRefLocalThenStoredOrValueDisposed", "s = new MemoryStream()")]
    [InlineData("ArrayInRefReadonlyLocalThenStoredOrValueDisposed", "s = new MemoryStream()")]
    public void ReviewShape_Kept_IsReportedAsNotDisposed(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    // A release the graph cannot place, here inside a local function, leaves the local to the
    // source order, which takes the first release. README.md and SKILL.md state this limit.
    [Fact]
    public void ReleaseInLocalFunction_LeavesTheSourceOrderToDecide()
        => Assert.Empty(HitsIn("ConditionalStoreBesideStoreInUncalledLocalFunction"));

    // Only the first value is asserted: the wrapper the method also makes is judged on its own.
    [Fact]
    public void StoredOrClearedThenWrapped_LostPathIsReported()
    {
        var hit = Assert.Single(HitsIn("StoredOrClearedThenWrappedThenNullTestedThrow"),
            h => string.Equals(h.Snippet, "s = new MemoryStream()", StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
    }

    // Only the value is asserted: the holder is judged on its own.
    [Fact]
    public void WrapperInArrayCleared_ValueIsReported()
    {
        var hit = Assert.Single(HitsIn("WrapperInArrayClearedThenStoredConditionally"),
            h => string.Equals(h.Snippet, "s = new MemoryStream()", StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
    }

    private static List<DisposableMisuseViolation> HitsIn(string method)
        => Analysis.Value.Result.Violations
            .Where(v => string.Equals(v.ContainingMethod, $"Cases.{method}", StringComparison.Ordinal))
            .ToList();
}
