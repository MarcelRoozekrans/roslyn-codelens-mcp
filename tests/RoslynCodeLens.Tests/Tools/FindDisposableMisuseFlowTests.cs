using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 614, review of PR 626: which initializers create a value, which disposals run on every
/// path, which forms hand a value to an owner, and how reassignment cuts the link between a local
/// and the value it was initialized with. Each method of <see cref="Source"/> is one case, and
/// every rule has a "still reported" control beside it.
/// </summary>
public class FindDisposableMisuseFlowTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.IO.Compression;
        using System.Linq;
        using System.Threading;
        using System.Threading.Tasks;

        namespace Flow;

        public sealed class Holder : IDisposable
        {
            public Holder(Stream s) { S = s; }
            public Stream S { get; }
            public Holder Twin() => new Holder(S);
            public void Dispose() => S.Dispose();
        }

        public sealed class Res : IDisposable
        {
            public Res Clone() => new Res();
            public void Dispose() { }
        }

        public sealed class Outer
        {
            public Holder? Inner { get; set; }
        }

        public sealed class Outer3
        {
            public Outer Child { get; } = new();
        }

        public sealed class Bag
        {
            public List<Holder> Items { get; } = new();
        }

        public interface IHolderSlot
        {
            Holder? H { get; set; }
        }

        public sealed class PlainSlot : IHolderSlot
        {
            public Holder? H { get; set; }
        }

        public sealed class NoopAsync : IAsyncDisposable
        {
            public ValueTask DisposeAsync() => default;
        }

        public static class LookAlikeConfigure
        {
            public static NoopAsync ConfigureAwait(this Res res, bool continueOnCapturedContext) => new NoopAsync();
        }

        public struct HolderBox
        {
            public Holder? H;
        }

        public struct DisposableBox : IDisposable
        {
            public Holder? H;
            public void Dispose() => H?.Dispose();
        }

        public sealed record HolderRecord(Holder? H);

        public sealed class Pair
        {
            public Pair? Other { get; set; }
            public Holder? H { get; set; }
        }

        public sealed class Wrap : IDisposable
        {
            public Wrap(IDisposable inner) { Inner = inner; }
            public IDisposable Inner { get; }
            public void Dispose() => Inner.Dispose();
        }

        public sealed class ArrBox
        {
            public Holder?[] Arr { get; } = new Holder?[1];
        }

        public sealed class HolderTask
        {
            public HolderTask(Holder holder) { H = holder; }
            public Holder H { get; }
            public Holder ConfigureAwait(bool continueOnCapturedContext) => H;
        }

        public sealed class Slot : IDisposable
        {
            public Holder? H { get; set; }
            public void Dispose() => H?.Dispose();
        }

        public sealed class AsyncSlot : IAsyncDisposable
        {
            public Holder? H { get; set; }
            public ValueTask DisposeAsync() { H?.Dispose(); return default; }
        }

        public sealed class Swapper
        {
            public Swapper(ref MemoryStream s, object o) { s = new MemoryStream(); }
            public Swapper(MemoryStream s, object o) { }
        }

        public sealed class Bin : IDisposable
        {
            public IDisposable? Item { get; set; }
            public void Dispose() => Item?.Dispose();
        }

        public sealed class OuterView
        {
            public static explicit operator OuterView(Outer o) => new OuterView();
        }

        public sealed class HolderView
        {
            public static explicit operator HolderView(Holder h) => new HolderView();
        }

        public struct HolderToken
        {
            public static explicit operator HolderToken(Holder h) => default;
        }

        public sealed class StreamView
        {
            public StreamView(Stream s) { S = s; }
            public Stream S { get; }
            public static implicit operator StreamView(Stream s) => new StreamView(s);
        }

        public sealed class FluentRes : IDisposable
        {
            public FluentRes WithSize(int size) => this;
            public void Dispose() { }
        }

        #pragma warning disable CS0660, CS0661
        public sealed class Token : IDisposable
        {
            public static bool operator ==(Token? a, Token? b) => ReferenceEquals(a, b);
            public static bool operator !=(Token? a, Token? b) => !ReferenceEquals(a, b);
            public void Dispose() { }
        }
        #pragma warning restore CS0660, CS0661

        public sealed class Factory
        {
            public MemoryStream Create() => new MemoryStream();
        }

        public sealed class Owner
        {
            public Stream Stream { get; } = Stream.Null;
        }

        public class Cases
        {
            private readonly Holder?[] _items = new Holder?[4];
            private readonly Dictionary<string, Holder> _byKey = new();
            private readonly Factory? _factory = new();
            private readonly Owner? _owner = new();
            private readonly Stream _field = Stream.Null;
            private Holder? _holderField;
            private List<Holder>? _list;
            private MemoryStream? _cached;
            private int _count;
            private readonly List<Outer> _outers = new();
            private readonly Outer[] _outerArray = { new Outer() };
            private readonly HolderBox[] _boxes = new HolderBox[1];
            private Outer? _current;
            private static Outer? s_shared;
            private Action? _act;
            private OuterView? _view;
            private Stream? _stream;
            private Token? _token;
            private Func<Stream>? _getter;
            private readonly MemoryStream?[] _items2 = new MemoryStream?[1];

            // ============ 1a. NULL-CONDITIONAL DISPOSAL ============

            public void NullConditionalDispose() { var s = new MemoryStream(); s.WriteByte(1); s?.Dispose(); }

            public void NullConditionalDisposeInFinally()
            {
                var s = Make();
                try { s!.WriteByte(1); }
                finally { s?.Dispose(); }
            }

            public async Task NullConditionalDisposeAsync() { var s = new MemoryStream(); await (s?.DisposeAsync() ?? default); }

            public void NullConditionalDisposeThroughAs() { var s = new MemoryStream(); (s as IDisposable)?.Dispose(); }

            public void NullConditionalDisposeOfAnotherValue() { var r = new Res(); r?.Clone().Dispose(); }

            // Round 13: a disposal that is the whole branch of an `if` with no else, under a null
            // check of the same local, disposes the value on every path that holds one.
            public void NullGuardedDisposeInFinally()
            {
                var s = Make();
                try { s!.WriteByte(1); }
                finally { if (s != null) s.Dispose(); }
            }

            public void NullGuardedDisposeBraced() { var s = Make(); s?.WriteByte(1); if (s is not null) { s.Dispose(); } }

            public void NullGuardedDisposeByPropertyPattern() { var s = Make(); s?.WriteByte(1); if (s is { }) s.Dispose(); }

            public void NullGuardedDisposeNullOnLeft() { var s = Make(); s?.WriteByte(1); if (null != s) s.Dispose(); }

            public async Task NullGuardedDisposeAsync() { var s = Make(); s?.WriteByte(1); if (s != null) await s.DisposeAsync(); }

            // Controls: the guard is not a null check of the disposed local alone.
            public void GuardedByAnotherValue() { var s = new MemoryStream(); s.WriteByte(1); if (_field != null) s.Dispose(); }

            public void NullGuardedDisposeWithElse() { var s = new MemoryStream(); s.WriteByte(1); if (s != null) s.Dispose(); else s.WriteByte(2); }

            public void NullGuardedDisposeAmongOtherStatements(bool flag)
            {
                var s = new MemoryStream();
                if (s != null) { if (flag) return; s.Dispose(); }
            }

            public void NullGuardedDisposeAndFlag(bool flag) { var s = new MemoryStream(); s.WriteByte(1); if (s != null && flag) s.Dispose(); }

            public void GuardedByIsNull() { var s = new MemoryStream(); s.WriteByte(1); if (s == null) s.Dispose(); }

            // Round 14: each branch of an if with an else disposes the local as a whole.
            public void DisposedOnBothBranches(bool flag) { var s = new MemoryStream(); s.WriteByte(1); if (flag) s.Dispose(); else s.Dispose(); }

            public async Task DisposedOnBothBranchesAsyncOrNot(bool flag) { var s = new MemoryStream(); s.WriteByte(1); if (flag) await s.DisposeAsync(); else s.Dispose(); }

            public void DisposedOnBothBracedBranchesInFinally(bool flag)
            {
                var s = new MemoryStream();
                try { s.WriteByte(1); }
                finally { if (flag) { s.Dispose(); } else { s.Dispose(); } }
            }

            public void DisposedOnEveryBranchOfElseIf(bool a, bool b)
            {
                var s = new MemoryStream();
                if (a) s.Dispose(); else if (b) s.Dispose(); else s.Dispose();
            }

            public void DisposedOnOneBranchOrNullGuarded(bool flag)
            {
                var s = Make();
                if (flag) s?.Dispose(); else if (s != null) s.Dispose();
            }

            // Controls: some branch does not dispose the local alone.
            public void DisposedOnOneBranchOfIfElse(bool flag) { var s = new MemoryStream(); if (flag) s.Dispose(); else s.WriteByte(2); }

            public void DisposedOnOneBranchOfElseIf(bool a, bool b) { var s = new MemoryStream(); if (a) s.Dispose(); else if (b) s.Dispose(); }

            public void ElseDisposesAnotherValue(bool flag) { var s = new MemoryStream(); if (flag) s.Dispose(); else _field.Dispose(); }

            public void ThenDisposesAnotherValue(bool flag) { var s = new MemoryStream(); if (flag) _field.Dispose(); else s.Dispose(); }

            public void BranchDisposesAfterAnotherStatement(bool flag)
            {
                var s = new MemoryStream();
                if (flag) s.Dispose(); else { if (_count > 0) return; s.Dispose(); }
            }

            // Round 14: a call result that is an array of scalars, at any depth, cannot hold the local.
            public string[] PassedToStringArrayReturningCallReturned() { var s = new MemoryStream(); return Names(s); }

            public int[][] PassedToJaggedIntArrayReturningCallReturned() { var s = new MemoryStream(); return Jagged(s); }

            public Stream[] PassedToStreamArrayReturningCallReturned() { var s = new MemoryStream(); return AllOf(s); }

            public object[] PassedToObjectArrayReturningCallReturned() { var s = new MemoryStream(); return Boxed(s); }

            private static string[] Names(Stream stream) => new[] { stream.CanRead ? "r" : "-" };

            private static int[][] Jagged(Stream stream) => new[] { new[] { stream.CanRead ? 1 : 0 } };

            private static Stream[] AllOf(Stream stream) => new[] { stream };

            private static object[] Boxed(Stream stream) => new object[] { stream };

            // Round 15: a nullable scalar cannot hold the local either.
            public int? PassedToNullableIntReturningCallReturned() { var s = new MemoryStream(); return Count(s); }

            public int?[] PassedToNullableIntArrayReturningCallReturned() { var s = new MemoryStream(); return Counts(s); }

            private static int? Count(Stream stream) => stream.CanRead ? 1 : null;

            private static int?[] Counts(Stream stream) => new int?[] { stream.CanRead ? 1 : null };

            // Round 14: a conversion that can turn a held value into null hides whether the
            // exchange failed.
            private object? _sentinelSlot;

            public void StoredByCompareExchangeResultAsStream()
            {
                var s = new MemoryStream();
                if ((Interlocked.CompareExchange(ref _sentinelSlot, s, null) as Stream) != null) s.Dispose();
            }

            public void StoredByCompareExchangeResultCastToStream()
            {
                var s = new MemoryStream();
                if ((Stream?)Interlocked.CompareExchange(ref _sentinelSlot, s, null) is not null) s.Dispose();
            }

            public void StoredByCompareExchangeResultCastToObject()
            {
                var s = new MemoryStream();
                if ((object?)Interlocked.CompareExchange(ref _cached, s, null) != null) s.Dispose();
            }

            // Round 14: a using of the holder that is still open at the store disposes what it holds.
            public void StoredInSlotInsideUsingOfIt()
            {
                var slot = new Slot();
                var s = new MemoryStream();
                using (slot) { slot.H = new Holder(s); }
            }

            public async Task StoredInSlotInsideAwaitUsingOfIt()
            {
                var slot = new AsyncSlot();
                var s = new MemoryStream();
                await using (slot) { slot.H = new Holder(s); }
            }

            // Controls: the using ended before the store, holds another object, or the store is
            // in a lambda or after a write to the local.
            public void StoredInSlotAfterUsingOfIt()
            {
                var slot = new Slot();
                var s = new MemoryStream();
                using (slot) { }
                slot.H = new Holder(s);
            }

            public void StoredInSlotInsideUsingOfAnother()
            {
                var slot = new Slot();
                var s = new MemoryStream();
                using (new Slot()) { slot.H = new Holder(s); }
            }

            public void StoredInSlotByLambdaInsideUsingOfIt()
            {
                var slot = new Slot();
                var s = new MemoryStream();
                using (slot) { Run(() => slot.H = new Holder(s)); }
            }

            // Round 15: a using of a struct local disposes a copy taken before the store.
            public void StoredInStructSlotInsideUsingOfIt()
            {
                var box = new DisposableBox();
                var s = new MemoryStream();
                using (box) { box.H = new Holder(s); }
            }

            public void StoredInStructSlotInsideUsingAliasOfIt()
            {
                var box = new DisposableBox();
                var s = new MemoryStream();
                using (var copy = box) { box.H = new Holder(s); }
            }

            // Controls: the struct local itself is disposed, or copied by a using after the store.
            public void StoredInStructSlotDisposedAfter()
            {
                var box = new DisposableBox();
                var s = new MemoryStream();
                box.H = new Holder(s);
                box.Dispose();
            }

            public void StoredInStructSlotThenUsingOfIt()
            {
                var box = new DisposableBox();
                var s = new MemoryStream();
                box.H = new Holder(s);
                using (box) { }
            }

            public void StoredInSlotReplacedInsideUsingOfIt()
            {
                var slot = new Slot();
                var s = new MemoryStream();
                using (slot) { slot = new Slot(); slot.H = new Holder(s); }
            }

            public void HandedToNullConditionallyDisposedWrapper()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                h?.Dispose();
            }

            public void HandedToInlineNullConditionallyDisposedCreation() { var s = new MemoryStream(); new Holder(s)?.Dispose(); }

            public void HandedToWrapperWhoseTwinIsDisposed()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                h?.Twin().Dispose();
            }

            // ============ 1b. CONDITIONAL WRAPPER RESULTS ============

            public Holder HandedToConditionalWrapperReturned(bool flag)
            {
                var s = new MemoryStream();
                var h = flag ? new Holder(s) : new Holder(s);
                return h;
            }

            public Holder? HandedToConditionalWrapperOrNullReturned(bool flag)
            {
                var s = new MemoryStream();
                var h = flag ? new Holder(s) : null;
                return h;
            }

            public Holder HandedToCoalescedWrapperReturned() { var s = new MemoryStream(); return Existing() ?? new Holder(s); }

            public Holder HandedToSwitchWrapperReturned(int kind)
            {
                var s = new MemoryStream();
                return kind switch { 0 => new Holder(s), _ => throw new ArgumentException("kind") };
            }

            public void HandedToConditionalWrapperInUsing(bool flag)
            {
                var s = new MemoryStream();
                using var h = flag ? new Holder(s) : new Holder(Stream.Null);
                h.S.WriteByte(1);
            }

            public void HandedToConditionalWrapperDropped(bool flag)
            {
                var s = new MemoryStream();
                var h = flag ? new Holder(s) : new Holder(Stream.Null);
                h.GetHashCode();
            }

            public void HandedToConditionalWrapperUsedAsReceiver(bool flag)
            {
                var s = new MemoryStream();
                (flag ? new Holder(s) : new Holder(Stream.Null)).GetHashCode();
            }

            // ============ 1c. REASSIGNMENT ============

            public void WrapperReassignedThenDisposed()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                h = new Holder(Stream.Null);
                h.Dispose();
            }

            public Holder WrapperReassignedThenReturned()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                h = new Holder(Stream.Null);
                return h;
            }

            public Holder WrapperReassignedOnOnePathThenReturned(bool flag)
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                if (flag) h = new Holder(Stream.Null);
                return h;
            }

            public void WrapperReassignedAfterDispose()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                h.Dispose();
                h = null!;
                h?.GetHashCode();
            }

            public void LocalReassignedThenDisposed()
            {
                var s = new MemoryStream();
                s = new MemoryStream();
                s.Dispose();
            }

            public Holder LocalReassignedThenHandedToReturnedWrapper()
            {
                var s = new MemoryStream();
                s = new MemoryStream();
                return new Holder(s);
            }

            public void LocalDisposedThenCleared()
            {
                var s = new MemoryStream();
                s.Dispose();
                s = null!;
                s?.GetHashCode();
            }

            public void WrapperReassignedByDeconstruction()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                int n;
                (h, n) = (new Holder(Stream.Null), 1);
                h.Dispose();
            }

            public void WrapperReassignedByOutArgument()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                Reopen(out h);
                h.Dispose();
            }

            // The first value is handed to the wrapper on one path and returned on the other.
            public Stream ReassignedToWrapperOfItselfThenReturned(bool flag)
            {
                Stream s = new MemoryStream();
                if (flag) s = new BufferedStream(s);
                return s;
            }

            // ============ CREATING INITIALIZERS ============

            public void CoalesceWithThrow() { var s = Make() ?? throw new InvalidOperationException(); s.WriteByte(1); }

            public void ConditionalCreationOrThrow(bool flag) { var s = flag ? new MemoryStream() : throw new ArgumentException("flag"); s.WriteByte(1); }

            public void ConditionalCreationOrNull(bool flag) { MemoryStream? s = flag ? new MemoryStream() : null; s?.WriteByte(1); }

            public void ConditionalCreationOrDefault(bool flag) { MemoryStream? s = flag ? new MemoryStream() : default; s?.WriteByte(1); }

            public void SwitchExpressionOfCreations(int kind)
            {
                var s = kind switch { 0 => new MemoryStream(), 1 => Make()!, _ => throw new ArgumentException("kind") };
                s.WriteByte(1);
            }

            public void ConditionalAccessFactory() { var s = _factory?.Create(); s?.WriteByte(1); }

            public void DynamicArgumentCreation(dynamic bytes) { var s = new MemoryStream(bytes); s.WriteByte(1); }

            public void NullForgivingFactory() { var s = Make()!; s.WriteByte(1); }

            public void ParenthesizedNullForgivingFactory() { var s = (Make()!); s.WriteByte(1); }

            public async Task AwaitedConditionalFactory(bool flag) { var s = await (flag ? MakeAsync() : MakeAsync()); s.WriteByte(1); }

            // Controls: nothing here is created by the method.
            public void SwitchExpressionWithExistingArm(int kind) { var s = kind switch { 0 => new MemoryStream(), _ => _field }; s.WriteByte(1); }

            public void ConditionalNullOrExisting(bool flag) { var s = flag ? null : _field; s?.WriteByte(1); }

            public void CoalesceExistingWithThrow() { var s = _field ?? throw new InvalidOperationException(); s.WriteByte(1); }

            public void ConditionalAccessProperty() { var s = _owner?.Stream; s?.WriteByte(1); }

            // ============ WRAPPER INSIDE A RETURN OR A STORE ============

            public int WrapperUsedInReturnedExpression() { var s = new MemoryStream(); return new Holder(s).GetHashCode(); }

            public long WrapperLocalUsedInReturnedExpression()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                return h.S.Length;
            }

            public void WrapperUsedInStoredExpression() { var s = new MemoryStream(); _count = new Holder(s).GetHashCode(); }

            public int WrapperPassedToCallUsedInReturnedExpression() { var s = new MemoryStream(); return Keep(new Holder(s)).GetHashCode(); }

            // Kept from the old rule for `return Wrap(x);`: a method may hand the value on.
            public Holder WrapperPassedToReturnedCall() { var s = new MemoryStream(); return Keep(new Holder(s)); }

            // ============ OTHER FORMS OF STORE AND RETURN ============

            public void HandedToCreationStoredInElement(int i) { var s = new MemoryStream(); _items[i] = new Holder(s); }

            public void HandedToCreationStoredInIndexer(string key) { var s = new MemoryStream(); _byKey[key] = new Holder(s); }

            public void HandedToCreationCoalesceAssigned() { var s = new MemoryStream(); _holderField ??= new Holder(s); }

            public Holder HandedToCreationAssignedToLocalThenReturned()
            {
                var s = new MemoryStream();
                Holder h;
                h = new Holder(s);
                return h;
            }

            public IEnumerable<Holder> HandedToYieldedCreation() { var s = new MemoryStream(); yield return new Holder(s); }

            public Holder HandedToAliasedWrapperReturned()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                var g = h;
                return g;
            }

            public Outer HandedToInitializerWrapperReturned() { var s = new MemoryStream(); return new Outer { Inner = new Holder(s) }; }

            public void HandedToCreationStoredInOutParameter(out Holder h) { var s = new MemoryStream(); h = new Holder(s); }

            public void WrapperPassedToStoredCall() { var s = new MemoryStream(); _holderField = Keep(new Holder(s)); }

            public Holder WrapperPassedToNestedReturnedCall() { var s = new MemoryStream(); return Keep(Keep(new Holder(s))); }

            public async Task<Holder> WrapperPassedToAwaitedReturnedCall() { var s = new MemoryStream(); return await Task.FromResult(new Holder(s)); }

            public Holder[] HandedToCreationInReturnedArray() { var s = new MemoryStream(); return new[] { new Holder(s) }; }

            public Holder[,] HandedToCreationInReturnedMultidimensionalArray() { var s = new MemoryStream(); return new Holder[,] { { new Holder(s) } }; }

            public void HandedToCreationInStoredCollectionInitializer() { var s = new MemoryStream(); _list = new List<Holder> { new Holder(s) }; }

            public List<Holder> HandedToCreationInReturnedCollectionExpression() { var s = new MemoryStream(); return [new Holder(s)]; }

            public (Holder, int) HandedToCreationInReturnedTuple() { var s = new MemoryStream(); return (new Holder(s), 1); }

            // Controls.
            public void HandedToCreationAssignedToLocalThenDropped()
            {
                var s = new MemoryStream();
                Holder h;
                h = new Holder(s);
                h.GetHashCode();
            }

            public void HandedToCreationAssignedToParameter(Holder h)
            {
                var s = new MemoryStream();
                h = new Holder(s);
                h.GetHashCode();
            }

            public void HandedToCreationInDroppedArray()
            {
                var s = new MemoryStream();
                var a = new[] { new Holder(s) };
                a.GetHashCode();
            }

            public void HandedToCreationInDroppedCollectionInitializer()
            {
                var s = new MemoryStream();
                var list = new List<Holder> { new Holder(s) };
                list.GetHashCode();
            }

            public void HandedToInitializerWrapperDropped()
            {
                var s = new MemoryStream();
                var o = new Outer { Inner = new Holder(s) };
                o.GetHashCode();
            }

            // ============ DISPOSAL ON EVERY PATH ============

            public void DisposedStraightLine() { var s = new MemoryStream(); s.WriteByte(1); s.Dispose(); }

            public void DisposedInFinally(bool flag)
            {
                var s = new MemoryStream();
                try
                {
                    if (flag) return;
                    s.WriteByte(1);
                }
                finally
                {
                    s.Dispose();
                }
            }

            public async Task DisposedAsyncConfigured() { var s = new MemoryStream(); s.WriteByte(1); await s.DisposeAsync().ConfigureAwait(false); }

            public void DisposedAfterLoopWithBreak(byte[] bytes)
            {
                var s = new MemoryStream();
                foreach (var b in bytes)
                {
                    if (b == 0) break;
                    s.WriteByte(b);
                }
                s.Dispose();
            }

            public void DisposedAfterLocalFunctionThatReturns()
            {
                var s = new MemoryStream();
                int Local() { return 1; }
                s.WriteByte((byte)Local());
                Func<int> f = () => { return 2; };
                f();
                s.Dispose();
            }

            public void DisposedInSwitchSection(int kind)
            {
                switch (kind)
                {
                    case 1:
                        var s = new MemoryStream();
                        s.Dispose();
                        break;
                }
            }

            public void UsingStatementStraightLine() { var s = new MemoryStream(); using (s) { s.WriteByte(1); } }

            public void HandedToWrapperDisposedInFinally()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                try { h.S.WriteByte(1); }
                finally { h.Dispose(); }
            }

            // Controls: some path skips the disposal.
            public void DisposedOnOnePathOnly(bool flag) { var s = new MemoryStream(); s.WriteByte(1); if (flag) s.Dispose(); }

            public void DisposeAsyncNotAwaited() { var s = new MemoryStream(); var pending = s.DisposeAsync(); pending.GetHashCode(); }

            public bool DisposedAfterEarlyReturn()
            {
                var s = new MemoryStream();
                if (s.Length == 0) return false;
                s.Dispose();
                return true;
            }

            public void DisposedAfterThrow(bool bad)
            {
                var s = new MemoryStream();
                if (bad) throw new InvalidOperationException();
                s.Dispose();
            }

            public void DisposedAfterGoto(bool flag)
            {
                var s = new MemoryStream();
                if (flag) goto done;
                s.Dispose();
                done:
                s.GetHashCode();
            }

            public void DisposedAfterBreakOutOfTheLoop(bool flag)
            {
                while (true)
                {
                    var s = new MemoryStream();
                    if (flag) break;
                    s.Dispose();
                }
            }

            public IEnumerable<int> DisposedAfterYieldReturn()
            {
                var s = new MemoryStream();
                yield return 1;
                s.Dispose();
            }

            public void DisposedOnlyInCatch()
            {
                var s = new MemoryStream();
                try { s.WriteByte(1); }
                catch { s.Dispose(); throw; }
            }

            public void DisposedOnlyInLambda() { var s = new MemoryStream(); Action cleanup = () => s.Dispose(); s.WriteByte(1); cleanup.GetHashCode(); }

            public void DisposedInLambdaPassedToCall() { var s = new MemoryStream(); Run(() => s.Dispose()); }

            public void DisposedInLoop(int n)
            {
                var s = new MemoryStream();
                for (var i = 0; i < n; i++) s.Dispose();
            }

            public void DisposedInFinallyAfterEarlyReturn(bool flag)
            {
                var s = new MemoryStream();
                if (flag) return;
                try { s.WriteByte(1); }
                finally { s.Dispose(); }
            }

            public void DisposedInNestedFinally(bool flag)
            {
                var s = new MemoryStream();
                if (flag)
                {
                    try { s.WriteByte(1); }
                    finally { s.Dispose(); }
                }
            }

            public void DisposedInFinallyOnOnePath(bool flag)
            {
                var s = new MemoryStream();
                try { s.WriteByte(1); }
                finally { if (flag) s.Dispose(); }
            }

            public void DisposedInFinallyAfterThrow(bool bad)
            {
                var s = new MemoryStream();
                try { s.WriteByte(1); }
                finally
                {
                    if (bad) throw new InvalidOperationException();
                    s.Dispose();
                }
            }

            public void DisposedAfterContinue(int[] items)
            {
                foreach (var item in items)
                {
                    var s = new MemoryStream();
                    if (item == 0) continue;
                    s.Dispose();
                }
            }

            public void UsingStatementOnOnePath(bool flag)
            {
                var s = new MemoryStream();
                if (flag)
                {
                    using (s) { s.WriteByte(1); }
                }
            }

            public void HandedToWrapperDisposedOnOnePath(bool flag)
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                if (flag) h.Dispose();
            }

            // ============ ROUND 4: F1. STORE INTO A LOCAL ============

            public void StoredInLocalArrayElement()
            {
                var s = new MemoryStream();
                var arr = new Holder[1];
                arr[0] = new Holder(s);
                arr.GetHashCode();
            }

            public void StoredInLocalDictionaryIndexer()
            {
                var s = new MemoryStream();
                var map = new Dictionary<string, Holder>();
                map["a"] = new Holder(s);
                map.GetHashCode();
            }

            public void StoredInLocalObjectProperty()
            {
                var s = new MemoryStream();
                var o = new Outer();
                o.Inner = new Holder(s);
                o.GetHashCode();
            }

            public void StoredInMemberOfLocalObject()
            {
                var s = new MemoryStream();
                var o = new Outer3();
                o.Child.Inner = new Holder(s);
                o.GetHashCode();
            }

            public HolderBox StoredInStructLocalField()
            {
                var s = new MemoryStream();
                var box = new HolderBox();
                box.H = new Holder(s);
                return box;
            }

            public void StoredInStructParameterField(HolderBox box) { var s = new MemoryStream(); box.H = new Holder(s); box.GetHashCode(); }

            public Holder[] StoredInLocalArrayElementReturned()
            {
                var s = new MemoryStream();
                var arr = new Holder[1];
                arr[0] = new Holder(s);
                return arr;
            }

            public Dictionary<string, Holder> StoredInLocalDictionaryIndexerReturned()
            {
                var s = new MemoryStream();
                var map = new Dictionary<string, Holder>();
                map["a"] = new Holder(s);
                return map;
            }

            public Outer StoredInLocalObjectPropertyReturned()
            {
                var s = new MemoryStream();
                var o = new Outer();
                o.Inner = new Holder(s);
                return o;
            }

            public void StoredInArrayParameterElement(Holder[] items) { var s = new MemoryStream(); items[0] = new Holder(s); }

            // ============ ROUND 4: F2. RETURNED BY A LAMBDA OR LOCAL FUNCTION ============

            public void HandedToCreationReturnedByItsOwnLambda()
            {
                Func<Holder> open = () =>
                {
                    var s = new MemoryStream();
                    return new Holder(s);
                };
                open.GetHashCode();
            }

            public void ReturnedByExpressionLambda() { var s = new MemoryStream(); Func<Holder> open = () => new Holder(s); open.GetHashCode(); }

            public void ReturnedByBlockLambda() { var s = new MemoryStream(); Func<Holder> open = () => { return new Holder(s); }; open.GetHashCode(); }

            public void ReturnedByLocalFunction()
            {
                var s = new MemoryStream();
                Open().GetHashCode();
                Holder Open() => new Holder(s);
            }

            public void PassedToCallReturnedByLambda() { var s = new MemoryStream(); Func<Holder> open = () => Keep(new Holder(s)); open.GetHashCode(); }

            public void WrapperReturnedByLambda()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                Func<Holder> get = () => h;
                get.GetHashCode();
            }

            // ============ ROUND 4: F3. THE REST OF THE STATEMENT THAT HANDS OFF ============

            public void AssignedInConditionThenDisposed()
            {
                var s = new MemoryStream();
                Holder h;
                if ((h = new Holder(s)).S.Length == 0) return;
                h.Dispose();
            }

            public Stream DisposedAfterLaterDeclaratorThrows()
            {
                MemoryStream s = new(), t = Make() ?? throw new InvalidOperationException();
                s.Dispose();
                return t;
            }

            public void DisposedAfterLaterDeclarator()
            {
                MemoryStream s = new(), t = new();
                s.Dispose();
                t.Dispose();
            }

            public void AssignedInStatementThenDisposed()
            {
                var s = new MemoryStream();
                Holder h;
                h = new Holder(s);
                h.Dispose();
            }

            // ============ ROUND 4: F6. A WRITE COMES AFTER ITS RIGHT-HAND SIDE ============

            public void ConditionallyWrappedInItselfThenUsing(bool gz)
            {
                Stream s = new MemoryStream();
                if (gz) s = new GZipStream(s, CompressionMode.Compress);
                using (s) { s.WriteByte(1); }
            }

            public void WrappedInItselfThenDisposed()
            {
                Stream s = new MemoryStream();
                s = new BufferedStream(s);
                s.Dispose();
            }

            public void WrappedInItselfThenDropped()
            {
                Stream s = new MemoryStream();
                s = new BufferedStream(s);
                s.WriteByte(1);
            }

            public void ExchangedIntoFieldThenDisposed()
            {
                var next = new MemoryStream();
                next = Interlocked.Exchange(ref _cached, next);
                next?.Dispose();
            }

            public void WrapperWrappedInItselfThenDisposed()
            {
                var s = new MemoryStream();
                IDisposable h = new Holder(s);
                h = new Wrap(h);
                h.Dispose();
            }

            public void WrapperConditionallyWrappedInItselfThenUsing(bool flag)
            {
                var s = new MemoryStream();
                IDisposable h = new Holder(s);
                if (flag) h = new Wrap(h);
                using (h) { }
            }

            // ============ ROUND 4: F7. OTHER INITIALIZERS ============

            public object HandedToAnonymousObjectReturned() { var s = new MemoryStream(); return new { H = new Holder(s) }; }

            public HolderRecord HandedToWithExpressionReturned(HolderRecord b) { var s = new MemoryStream(); return b with { H = new Holder(s) }; }

            public Outer3 HandedToNestedMemberInitializerReturned() { var s = new MemoryStream(); return new Outer3 { Child = { Inner = new Holder(s) } }; }

            public Bag HandedToNestedCollectionInitializerReturned() { var s = new MemoryStream(); return new Bag { Items = { new Holder(s) } }; }

            public T HandedToTypeParameterInitializerReturned<T>() where T : IHolderSlot, new()
            {
                var s = new MemoryStream();
                return new T { H = new Holder(s) };
            }

            public void HandedToNestedMemberInitializerDropped()
            {
                var s = new MemoryStream();
                var o = new Outer3 { Child = { Inner = new Holder(s) } };
                o.GetHashCode();
            }

            // ============ ROUND 4: F8. AWAITED CONSTRUCTED TASKS ============

            public async Task AwaitedConstructedTask() { var s = await new ValueTask<Stream>(_field); s.WriteByte(1); }

            public async Task<Holder> HandedToAwaitedConstructedTaskReturned() { var s = new MemoryStream(); return await new ValueTask<Holder>(new Holder(s)); }

            // ============ ROUND 4: WRITES OUT OF SOURCE ORDER ============

            public void WrapperReassignedInLocalFunction()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                Swap();
                h.Dispose();
                void Swap() { h = new Holder(Stream.Null); }
            }

            public void LocalReassignedInLambda()
            {
                var s = new MemoryStream();
                Action swap = () => s = new MemoryStream();
                swap();
                s.Dispose();
            }

            public void WrapperReassignedOnLoopBackEdge()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                for (var i = 0; i < 2; i++)
                {
                    if (i > 0) _holderField = h;
                    h = new Holder(Stream.Null);
                }
            }

            public void LocalReassignedOnLoopBackEdge()
            {
                var s = new MemoryStream();
                for (var i = 0; i < 2; i++)
                {
                    if (i > 0) Interlocked.Exchange(ref _cached, s);
                    s = new MemoryStream();
                }
            }

            public void LocalReassignedThroughRefAlias()
            {
                var s = new MemoryStream();
                ref var r = ref s;
                r = new MemoryStream();
                s.Dispose();
            }

            // ============ ROUND 4: CALLS THAT CANNOT RETURN THE ARGUMENT ============

            public bool PassedToBoolReturningCallReturned() { var s = new MemoryStream(); return Validate(new Holder(s)); }

            // ============ ROUND 5: R1. A STORE THROUGH A LOCAL THAT POINTS AT AN EXISTING OBJECT ============

            public void StoredInElementOfLocalAliasingField()
            {
                var s = new MemoryStream();
                var map = _byKey;
                map["k"] = new Holder(s);
            }

            public void StoredInMemberOfForeachVariable()
            {
                var s = new MemoryStream();
                foreach (var o in _outers) o.Inner = new Holder(s);
            }

            public void StoredInMemberOfCallResultLocal()
            {
                var s = new MemoryStream();
                var o = GetOuter();
                o.Inner = new Holder(s);
            }

            public void StoredInMemberOfLocalStoredBefore()
            {
                var s = new MemoryStream();
                var o = new Outer();
                _current = o;
                o.Inner = new Holder(s);
            }

            public void StoredInMemberOfRefLocal()
            {
                var s = new MemoryStream();
                ref Outer o = ref _outerArray[0];
                o.Inner = new Holder(s);
            }

            public void StoredInMemberOfLocalReassignedFresh()
            {
                var s = new MemoryStream();
                var o = new Outer();
                _current = o;
                o = new Outer();
                o.Inner = new Holder(s);
                o.GetHashCode();
            }

            public void StoredInMembersOfLocalsHoldingEachOther()
            {
                var s = new MemoryStream();
                var a = new Pair();
                var b = new Pair();
                a.Other = b;
                b.Other = a;
                a.H = new Holder(s);
            }

            public void StoredInMemberOfLocalReassignedExisting()
            {
                var s = new MemoryStream();
                var o = new Outer();
                o = GetOuter();
                o.Inner = new Holder(s);
            }

            public void StoredInMemberOfLocalWrittenThroughRefAlias()
            {
                var s = new MemoryStream();
                var o = new Outer();
                ref var r = ref o;
                r = GetOuter();
                o.Inner = new Holder(s);
            }

            // ============ ROUND 5: R2. A STRUCT THAT WRITES THROUGH TO OTHER STORAGE ============

            public void StoredInSpanParameterElement(Span<Holder> slots) { var s = new MemoryStream(); slots[0] = new Holder(s); }

            public void StoredInArraySegmentParameterElement(ArraySegment<Holder> slots) { var s = new MemoryStream(); slots[0] = new Holder(s); }

            public void StoredInSpanLocalOverField()
            {
                var s = new MemoryStream();
                Span<Holder?> span = _items;
                span[0] = new Holder(s);
            }

            public void StoredInFieldOfStructRefLocal()
            {
                var s = new MemoryStream();
                ref HolderBox box = ref _boxes[0];
                box.H = new Holder(s);
            }

            public void StoredInSpanLocalOverDroppedArray()
            {
                var s = new MemoryStream();
                Span<Holder?> span = new Holder?[1];
                span[0] = new Holder(s);
            }

            // ============ ROUND 5: C1. WRAPPED IN ITSELF, THEN RETURNED OR STORED ============

            public Stream WrappedInItselfThenReturned()
            {
                Stream s = new MemoryStream();
                s = new BufferedStream(s);
                return s;
            }

            public void WrappedInItselfThenStored()
            {
                Stream s = new MemoryStream();
                s = new BufferedStream(s);
                _stream = s;
            }

            // ============ ROUND 5: C2. A HOLDER THAT DOES NOT OUTLIVE THE METHOD ============

            public void StoredInMemberOfNullConditionalLocal()
            {
                var s = new MemoryStream();
                var o = new Outer();
                o?.Inner = new Holder(s);
            }

            public void StoredInMemberOfDroppedCreation() { var s = new MemoryStream(); new Outer().Inner = new Holder(s); }

            public void StoredInMemberOfConditionalOfDroppedLocals(bool flag)
            {
                var s = new MemoryStream();
                var a = new Outer();
                var b = new Outer();
                (flag ? a : b).Inner = new Holder(s);
            }

            public void StoredInMemberOfCoalesceOfDroppedLocals()
            {
                var s = new MemoryStream();
                Outer? a = new Outer();
                var b = new Outer();
                (a ?? b).Inner = new Holder(s);
            }

            // ============ ROUND 5: C3. QUERY CLAUSES ARE LAMBDAS ============

            public void ReturnedByQuerySelect(int[] xs)
            {
                var s = new MemoryStream();
                var q = from i in xs select new Holder(s);
                q.GetHashCode();
            }

            public void ReassignedInQueryClauseAfterDispose(int[] xs)
            {
                var s = new MemoryStream();
                s.Dispose();
                var q = from i in xs select (s = new MemoryStream());
                q.Count();
            }

            // ============ ROUND 5: C4 AND C5. AWAITED CALLS ============

            public async Task<bool> PassedToAwaitedBoolTaskReturned() { var s = new MemoryStream(); return await ValidateAsync(new Holder(s)); }

            public async Task<Holder> PassedToCallReturnedThroughConfigureAwait() { var s = new MemoryStream(); return await KeepAsync(new Holder(s)).ConfigureAwait(false); }

            public Holder PassedToCallReturnedThroughOtherConfigureAwait() { var s = new MemoryStream(); return Defer(new Holder(s)).ConfigureAwait(false); }

            // ============ ROUND 5: LOW ============

            public async Task AwaitedConstructedTaskOfCreation() { var s = await new ValueTask<Stream>(new MemoryStream()); s.WriteByte(1); }

            public async Task AwaitedFromResultOfField() { var s = await ValueTask.FromResult(_field); s.WriteByte(1); }

            public void HandedToNestedArrayIndexInitializerDropped()
            {
                var s = new MemoryStream();
                var box = new ArrBox { Arr = { [0] = new Holder(s) } };
                box.GetHashCode();
            }

            public void ReassignedByDynamicRefArgument(dynamic dyn)
            {
                var s = new MemoryStream();
                dyn.Swap(ref s);
                s.Dispose();
            }

            // ============ ROUND 6: A DYNAMIC LOCAL INVOKED, AND A DYNAMIC CONSTRUCTOR'S REF ARGUMENT ============

            public void InvokedDynamicLocal()
            {
                var s = new MemoryStream();
                dynamic d = new Holder(s);
                d();
            }

            public void InvokedDynamicLocalPassedToItself()
            {
                var s = new MemoryStream();
                dynamic d = new Holder(s);
                d(d);
            }

            public void ReassignedByDynamicConstructorRefArgument(dynamic dyn)
            {
                var s = new MemoryStream();
                new Swapper(ref s, dyn);
                s.Dispose();
            }

            public void HandedToDroppedDynamicCreation(dynamic dyn)
            {
                var s = new MemoryStream();
                new Swapper(s, dyn);
            }

            // ============ ROUND 6: A HOLDER LOCAL THAT IS GIVEN NULL OR DEFAULT ============

            public void StoredInLocalDeclaredWithoutInitializer()
            {
                var s = new MemoryStream();
                Outer o;
                o = new Outer();
                o.Inner = new Holder(s);
                o.GetHashCode();
            }

            public void StoredInNullInitializedLocal()
            {
                var s = new MemoryStream();
                Outer? o = null;
                o = new Outer();
                o.Inner = new Holder(s);
                o.GetHashCode();
            }

            public void StoredInDefaultInitializedLocal()
            {
                var s = new MemoryStream();
                Outer? o = default;
                o = new Outer();
                o.Inner = new Holder(s);
                o.GetHashCode();
            }

            public void StoredInLocalClearedAfterTheStore()
            {
                var s = new MemoryStream();
                Outer? o = new Outer();
                o.Inner = new Holder(s);
                o = null;
                o.GetHashCode();
            }

            public void StoredInMemberOfNullLocalConditionally()
            {
                var s = new MemoryStream();
                Outer? o = null;
                o?.Inner = new Holder(s);
            }

            public void StoredInNullInitializedLocalGivenExisting()
            {
                var s = new MemoryStream();
                Outer? o = null;
                o = GetOuter();
                o.Inner = new Holder(s);
            }

            // ============ ROUND 6: A HOLDER DISPOSED AFTER THE STORE, PAST A GUARD ============

            public void StoredInSlotDisposedAfterGuard(bool flag)
            {
                var slot = new Slot();
                if (flag) return;
                var s = new MemoryStream();
                slot.H = new Holder(s);
                slot.Dispose();
            }

            public void StoredInSlotDisposedAfterThrowGuard(bool flag)
            {
                var slot = new Slot();
                if (flag) throw new InvalidOperationException();
                var s = new MemoryStream();
                slot.H = new Holder(s);
                slot.Dispose();
            }

            public void StoredInSlotDisposedOnOnePathAfterTheStore(bool flag)
            {
                var slot = new Slot();
                var s = new MemoryStream();
                slot.H = new Holder(s);
                if (flag) return;
                slot.Dispose();
            }

            public void StoredInSlotDisposedBeforeTheStore()
            {
                var slot = new Slot();
                slot.Dispose();
                var s = new MemoryStream();
                slot.H = new Holder(s);
            }

            // ============ ROUND 7: A HAND-OFF BEFORE THE STORE ============

            public void InvokedDynamicLocalWithRefArgument()
            {
                var s = new MemoryStream();
                dynamic d = new Holder(s);
                MemoryStream? t = null;
                d(ref t);
            }

            public void StoredInSlotDisposedThroughWrapperBeforeTheStore()
            {
                var slot = new Slot();
                new Wrap(slot).Dispose();
                var s = new MemoryStream();
                slot.H = new Holder(s);
            }

            public void StoredInSlotDisposedThroughAliasBeforeTheStore()
            {
                var slot = new Slot();
                var alias = slot;
                alias.Dispose();
                var s = new MemoryStream();
                slot.H = new Holder(s);
            }

            public void StoredInSlotUsedInUsingBeforeTheStore()
            {
                var slot = new Slot();
                using (var alias = slot) { }
                var s = new MemoryStream();
                slot.H = new Holder(s);
            }

            public Outer? StoredInLocalReturnedEarlyBeforeTheStore(bool flag)
            {
                var o = new Outer();
                if (flag) return o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
                return null;
            }

            public Outer? StoredInLocalReturnedEarlyThroughAliasBeforeTheStore(bool flag)
            {
                var o = new Outer();
                var alias = o;
                if (flag) return alias;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
                return null;
            }

            public void StoredInHolderCreatedOnOneBranchStoredOnTheOther(bool flag)
            {
                Outer o;
                if (flag) o = new Outer();
                else { o = new Outer(); _current = o; }
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInHolderStoredBeforeALoopThatReplacesIt(bool flag)
            {
                var o = new Outer();
                _current = o;
                while (flag)
                {
                    var s = new MemoryStream();
                    o.Inner = new Holder(s);
                    o = new Outer();
                }
            }

            public void StoredInLocalStoredBeforeOnOnePath(bool flag)
            {
                var o = new Outer();
                if (flag) _current = o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInLocalStoredBeforeOnlyInALambda()
            {
                var o = new Outer();
                Run(() => _current = o);
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInLocalStoredBeforeAsAConditionalOperand(bool flag)
            {
                var o = new Outer();
                _current = flag ? o : null;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInMemberOfLocalStoredBeforeInASwitchSection(int kind)
            {
                switch (kind)
                {
                    case 0:
                        var o = new Outer();
                        _current = o;
                        var s = new MemoryStream();
                        o.Inner = new Holder(s);
                        break;
                }
            }

            public void StoredInLocalCreatedInAConditionStoredOnOnePath(bool flag)
            {
                Outer o;
                if ((o = new Outer()) is not null && flag) _current = o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInLocalCreatedInTheConditionThatHoldsTheStore()
            {
                Outer o;
                if ((o = new Outer()) is not null)
                {
                    _current = o;
                    var s = new MemoryStream();
                    o.Inner = new Holder(s);
                }
            }

            public IEnumerable<Outer> StoredInMemberOfLocalYieldedBefore()
            {
                var o = new Outer();
                yield return o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInMemberOfLocalStoredBeforeInALoop(bool flag)
            {
                while (flag)
                {
                    var o = new Outer();
                    _current = o;
                    var s = new MemoryStream();
                    o.Inner = new Holder(s);
                }
            }

            public void StoredInMemberOfLocalStoredBeforeInAnIf(bool flag)
            {
                var o = new Outer();
                if (flag)
                {
                    _current = o;
                    return;
                }

                _current = o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            // ============ ROUND 8: A DISPOSAL AFTER A NESTED STORE ============

            public void StoredInSlotInsideTryDisposedInFinally()
            {
                var slot = new Slot();
                try
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                    slot.GetHashCode();
                }
                finally { slot.Dispose(); }
            }

            public void StoredInSlotInsideIfDisposedAfter(bool flag)
            {
                var slot = new Slot();
                if (flag)
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                }

                slot.Dispose();
            }

            public void StoredInSlotInsideLoopDisposedAfter(int n)
            {
                var slot = new Slot();
                for (var i = 0; i < n; i++)
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                }

                slot.Dispose();
            }

            public void StoredInSlotInsideIfThatReturnsDisposedAfter(bool flag)
            {
                var slot = new Slot();
                if (flag)
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                    return;
                }

                slot.Dispose();
            }

            public void StoredInSlotInsideTryReassignedThenDisposedInFinally()
            {
                var slot = new Slot();
                try
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                    slot = new Slot();
                }
                finally { slot.Dispose(); }
            }

            public void StoredInSlotInsideIfDisposedInALaterFinally(bool flag)
            {
                var slot = new Slot();
                if (flag)
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                }

                try { slot.GetHashCode(); }
                finally { slot.Dispose(); }
            }

            public void StoredInSlotInsideIfInASwitchSectionDisposedAfter(int kind, bool flag)
            {
                switch (kind)
                {
                    case 0:
                        var slot = new Slot();
                        if (flag)
                        {
                            var s = new MemoryStream();
                            slot.H = new Holder(s);
                        }

                        slot.Dispose();
                        break;
                }
            }

            public void StoredInSlotInsideIfDisposedInAnotherIf(bool a, bool b)
            {
                var slot = new Slot();
                if (a)
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                }

                if (b) slot.Dispose();
            }

            public void StoredInSlotInALambdaDisposedAfter()
            {
                var slot = new Slot();
                Run(() =>
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                });
                slot.Dispose();
            }

            // ============ ROUND 8: A HAND-OFF BEFORE THE STORE THAT DOES NOT HOLD ============

            public Pair? StoredInHolderHandedToLocalReturnedEarly(bool flag)
            {
                var p = new Pair();
                var q = new Pair();
                q.Other = p;
                if (flag) return q;
                var s = new MemoryStream();
                p.H = new Holder(s);
                return null;
            }

            public void StoredInHolderHandedToLocalDisposedBeforeTheStore()
            {
                var slot = new Slot();
                var bin = new Bin();
                bin.Item = slot;
                bin.Dispose();
                var s = new MemoryStream();
                slot.H = new Holder(s);
            }

            public void StoredInHolderHandedToInitializedObjectDisposedBeforeTheStore()
            {
                var slot = new Slot();
                var bin = new Bin { Item = slot };
                bin.Dispose();
                var s = new MemoryStream();
                slot.H = new Holder(s);
            }

            public void StoredInLocalHandedOnByNullConditionalAssignment(Pair? parent)
            {
                var p = new Pair();
                parent?.Other = p;
                var s = new MemoryStream();
                p.H = new Holder(s);
            }

            public void StoredInLocalHandedOnInShortCircuitCondition(bool flag)
            {
                var o = new Outer();
                if (flag && (_current = o) != null) { }
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInLocalHandedOnSkippedByGoto(bool flag)
            {
                var o = new Outer();
                var s = new MemoryStream();
                if (flag) goto Store;
                _current = o;
            Store:
                o.Inner = new Holder(s);
            }

            public void StoredInLocalRecreatedInTheStore()
            {
                var o = new Outer();
                _current = o;
                var s = new MemoryStream();
                (o = new Outer()).Inner = new Holder(s);
            }

            public void StoredInDeferredLambdaAfterReassignment()
            {
                var o = new Outer();
                _current = o;
                _act = () =>
                {
                    var s = new MemoryStream();
                    o.Inner = new Holder(s);
                };
                o = new Outer();
            }

            public void StoredInLocalHandedOnThroughUserConversion()
            {
                var o = new Outer();
                _view = (OuterView)o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInLocalHandedToOutParameter(out Outer result)
            {
                var o = new Outer();
                result = o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInLocalHandedToStaticField()
            {
                var o = new Outer();
                s_shared = o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
            }

            public void StoredInLocalHandedToParameterMember(Pair parent)
            {
                var p = new Pair();
                parent.Other = p;
                var s = new MemoryStream();
                p.H = new Holder(s);
            }

            // ============ ROUND 9: second CodeRabbit review ============

            // A known-null left operand of ?? yields nothing, so the right one decides.
            public void CoalesceOfNullAndFactory() { var s = (MemoryStream?)null ?? Make(); s?.WriteByte(1); }

            public void CoalesceOfDefaultAndCreation() { var s = default(MemoryStream) ?? new MemoryStream(); s.WriteByte(1); }

            public void CoalesceOfFieldAndCreation() { var s = _cached ?? new MemoryStream(); s.WriteByte(1); }

            // new T() through a new() constraint creates the value.
            public void TypeParameterCreation<T>() where T : IDisposable, new() { var v = new T(); v.GetHashCode(); }

            public void TypeParameterCreationDisposed<T>() where T : IDisposable, new() { var v = new T(); v.Dispose(); }

            // ConfigureAwait yields what awaiting the task does.
            public async Task AwaitedFromResultOfFieldConfigured() { var s = await Task.FromResult(_cached).ConfigureAwait(false); s?.WriteByte(1); }

            public async Task AwaitedFactoryConfigured() { var s = await MakeAsync().ConfigureAwait(false); s.WriteByte(1); }

            // CompareExchange stores the value only when the comparison succeeds.
            public void StoredByCompareExchangeThatMayFail() { var s = new MemoryStream(); Interlocked.CompareExchange(ref _cached, s, null); }

            public void StoredByCompareExchangeDisposedOnFailure()
            {
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, null) != null) s.Dispose();
            }

            public void StoredByCompareExchangeDisposedOnFailureInBlock()
            {
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, null) is not null)
                {
                    s.Dispose();
                }
            }

            public void StoredByCompareExchangeOfExpectedDisposedOnFailure(MemoryStream expected)
            {
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, expected) != expected) s.Dispose();
            }

            public void StoredByCompareExchangeOfLocalExpectedDisposedOnFailure()
            {
                var expected = _cached;
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, expected) != expected) s.Dispose();
            }

            public void StoredByCompareExchangeDisposedOnSuccess()
            {
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, null) == null) s.Dispose();
            }

            public void StoredByCompareExchangeComparedWithAnother(MemoryStream expected)
            {
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, expected) != null) s.Dispose();
            }

            public void StoredByCompareExchangeDisposedAfterAnotherStatement()
            {
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, null) != null)
                {
                    if (_count > 0) return;
                    s.Dispose();
                }
            }

            public void HandedToCallResultStoredByExchange() { var s = new MemoryStream(); Interlocked.Exchange(ref _holderField, Keep(new Holder(s))); }

            public void HandedToCallResultStoredByCompareExchange() { var s = new MemoryStream(); Interlocked.CompareExchange(ref _holderField, Keep(new Holder(s)), null); }

            public void HandedToCreationStoredByCompareExchange() { var s = new MemoryStream(); Interlocked.CompareExchange(ref _holderField, new Holder(s), null); }

            public void HandedToWrapperStoredByCompareExchangeDisposedOnFailure()
            {
                var s = new MemoryStream();
                var h = new Holder(s);
                if (Interlocked.CompareExchange(ref _holderField, h, null) != null) h.Dispose();
            }

            // An exchange into an array the method drops does not leave the method.
            public void ExchangedIntoLocalArray()
            {
                var arr = new MemoryStream?[1];
                var s = new MemoryStream();
                Interlocked.Exchange(ref arr[0], s);
            }

            public MemoryStream?[] ExchangedIntoLocalArrayReturned()
            {
                var arr = new MemoryStream?[1];
                var s = new MemoryStream();
                Interlocked.Exchange(ref arr[0], s);
                return arr;
            }

            // A user-defined conversion makes another object; the wrapper is not handed on.
            public HolderView HandedToWrapperReturnedThroughUserConversion() { var s = new MemoryStream(); return (HolderView)new Holder(s); }

            public HolderView HandedToWrapperConvertedToLocalReturned()
            {
                var s = new MemoryStream();
                var v = (HolderView)new Holder(s);
                return v;
            }

            public object HandedToWrapperReturnedThroughBuiltInConversion() { var s = new MemoryStream(); return (object)new Holder(s); }

            // An Interlocked call returns the location's old value, not its arguments.
            public Holder? HandedToComparandReturned() { var s = new MemoryStream(); return Interlocked.CompareExchange(ref _holderField, null, new Holder(s)); }

            public Holder? HandedToCompareExchangeValueReturned() { var s = new MemoryStream(); return Interlocked.CompareExchange(ref _holderField, new Holder(s), null); }

            // A later store to the same member replaces the wrapper before the holder is released.
            public void StoredInSlotOverwrittenThenDisposed()
            {
                var slot = new Slot();
                var s = new MemoryStream();
                slot.H = new Holder(s);
                slot.H = new Holder(Stream.Null);
                slot.Dispose();
            }

            public void StoredInSlotDisposedThenOverwritten()
            {
                var slot = new Slot();
                var s = new MemoryStream();
                slot.H = new Holder(s);
                slot.Dispose();
                slot.H = null;
            }

            public void StoredInSlotInsideLoopThatRenewsTheSlot(int n)
            {
                for (var i = 0; i < n; i++)
                {
                    var slot = new Slot();
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                    slot.Dispose();
                }
            }

            public Outer StoredInLocalThenClearedThenReturned()
            {
                var o = new Outer();
                var s = new MemoryStream();
                o.Inner = new Holder(s);
                o.Inner = null;
                return o;
            }

            public void StoredInLocalHandedOnBeforeThenCleared()
            {
                var o = new Outer();
                _current = o;
                var s = new MemoryStream();
                o.Inner = new Holder(s);
                o.Inner = null;
            }

            public Pair StoredInLocalThenOtherMemberSet()
            {
                var p = new Pair();
                var s = new MemoryStream();
                p.H = new Holder(s);
                p.Other = new Pair();
                return p;
            }

            // A write after the store does not change the object the store went into.
            public void StoredInLocalReplacedAfterTheStore(Outer existing)
            {
                var s = new MemoryStream();
                var o = new Outer();
                o.Inner = new Holder(s);
                o = existing;
                _current = o;
            }

            // Only the value itself leaves: a scalar computed from it, a return from a lambda
            // that may never run, or a later value of the local does not take it along.
            public long ScalarOfLocalReturned() { var s = new MemoryStream(); return s.Length; }

            public void ScalarOfLocalStored() { var s = new MemoryStream(); _count = (int)s.Length; }

            public void LocalReturnedByDroppedLambda() { var s = new MemoryStream(); Func<Stream> get = () => { return s; }; get.GetHashCode(); }

            public void LocalReturnedByItsOwnLambda() { Func<Stream> get = () => { var s = new MemoryStream(); return s; }; get.GetHashCode(); }

            public Stream LocalReassignedThenReturned(Stream replacement) { Stream s = new MemoryStream(); s = replacement; return s; }

            public void LocalReassignedThenStored(MemoryStream replacement) { var s = new MemoryStream(); s = replacement; _cached = s; }

            public Stream LocalReturnedBeforeReassignment(bool flag, MemoryStream other)
            {
                var s = new MemoryStream();
                if (flag) return s;
                s = other;
                return s;
            }

            public Stream LocalAliasedThenReturned() { var s = new MemoryStream(); var t = s; return t; }

            // ============ ROUND 9b: review of round 9 ============

            // An indexer stores at a key, not in one member, and a loop stores at another key.
            public Dictionary<string, Stream> StoredInLocalDictionaryIndexerTwoKeysReturned()
            {
                var map = new Dictionary<string, Stream>();
                var a = new MemoryStream();
                map["a"] = a;
                var b = new MemoryStream();
                map["b"] = b;
                return map;
            }

            public Dictionary<string, Holder> HandedToWrapperStoredInLocalDictionaryInLoopReturned(string[] keys)
            {
                var map = new Dictionary<string, Holder>();
                foreach (var key in keys)
                {
                    var s = new MemoryStream();
                    map[key] = new Holder(s);
                }

                return map;
            }

            // A loop pass that leaves after the store never stores again.
            public void StoredInSlotInsideLoopThenBreak(int n)
            {
                var slot = new Slot();
                for (var i = 0; i < n; i++)
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                    break;
                }

                slot.Dispose();
            }

            public Slot StoredInSlotInsideLoopThenReturn(int n)
            {
                var slot = new Slot();
                while (n-- > 0)
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                    return slot;
                }

                return slot;
            }

            // A replacement on some paths only leaves the store on the others.
            public Outer StoredInLocalClearedOnlyInCatchThenReturned()
            {
                var o = new Outer();
                var s = new MemoryStream();
                o.Inner = new Holder(s);
                try { s.WriteByte(1); }
                catch (IOException) { o.Inner = null; throw; }
                return o;
            }

            public Outer StoredInLocalReplacedOnOnePathThenReturned(bool flag)
            {
                var o = new Outer();
                var s = new MemoryStream();
                o.Inner = new Holder(s);
                if (flag) o.Inner = null;
                return o;
            }

            // A delegate that disposes or returns the local, itself returned or stored.
            public Action DisposedInLambdaReturned() { var s = new MemoryStream(); return () => s.Dispose(); }

            public void DisposedInLambdaStoredInField() { var s = new MemoryStream(); _act = () => s.Dispose(); }

            public void DisposeMethodGroupStoredInField() { var s = new MemoryStream(); _act = s.Dispose; }

            public Func<Stream> LocalReturnedByReturnedLambda() { var s = new MemoryStream(); return () => s; }

            public void LocalReturnedByLambdaStoredInField() { var s = new MemoryStream(); _getter = () => s; }

            public void DisposedInLambdaStoredThenReassigned()
            {
                var s = new MemoryStream();
                _act = () => s.Dispose();
                s = new MemoryStream();
            }

            public void DisposedInLambdaDropped() { var s = new MemoryStream(); Action a = () => s.Dispose(); a.GetHashCode(); }

            // A fluent call hands back its receiver.
            public FluentRes FluentInstanceCallReturned() { var w = new FluentRes(); return w.WithSize(3); }

            // A string or an array of a scalar cannot hold the value.
            public string PassedToStringReturningCallReturned() { var s = new MemoryStream(); return Describe(s); }

            public byte[] PassedToByteArrayReturningCallReturned() { var s = new MemoryStream(); return Bytes(s); }

            // CompareExchange: the disposal after other statements of the failure branch, the result
            // kept in a local, and a user-defined != that decides when the branch runs.
            public void StoredByCompareExchangeDisposedAfterLogging()
            {
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, null) != null)
                {
                    _count++;
                    s.Dispose();
                }
            }

            public void StoredByCompareExchangeResultInLocalDisposedOnFailure()
            {
                var s = new MemoryStream();
                var prior = Interlocked.CompareExchange(ref _cached, s, null);
                if (prior != null) s.Dispose();
            }

            public void StoredByCompareExchangeComparedByUserOperator()
            {
                var t = new Token();
                if (Interlocked.CompareExchange(ref _token, t, null) != null) t.Dispose();
            }

            // A user-defined conversion is a call: it hands the value on when its result can hold it.
            public StreamView ReturnedThroughUserImplicitConversion() { var s = new MemoryStream(); return s; }

            public HolderToken HandedToWrapperReturnedThroughUserConversionToStruct() { var s = new MemoryStream(); return (HolderToken)new Holder(s); }

            public void DisposedInUncalledLocalFunction()
            {
                var s = new MemoryStream();
                void Cleanup() => s.Dispose();
                _count++;
            }

            public HolderView HandedToCallResultReturnedThroughUserConversion() { var s = new MemoryStream(); return (HolderView)Keep(new Holder(s)); }

            public void StoredByCompareExchangeReassignedBeforeDisposal()
            {
                var s = new MemoryStream();
                if (Interlocked.CompareExchange(ref _cached, s, null) != null)
                {
                    s = new MemoryStream();
                    s.Dispose();
                }
            }

            public void StoredInSlotInsideDoLoopDisposedAfter(int n)
            {
                var slot = new Slot();
                do
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                }
                while (--n > 0);

                slot.Dispose();
            }

            public void StoredInSlotInsideForeachDisposedAfter(int[] items)
            {
                var slot = new Slot();
                foreach (var item in items)
                {
                    var s = new MemoryStream(item);
                    slot.H = new Holder(s);
                }

                slot.Dispose();
            }

            // ============ ROUND 9c: CodeRabbit's replies ============

            // The comparand is written between its two reads, so the comparison does not tell
            // whether the exchange failed.
            public void StoredByCompareExchangeOfExpectedWrittenInTheCondition()
            {
                var expected = _items2[0];
                var s = new MemoryStream();
                if (expected != Interlocked.CompareExchange(ref _items2[Reset(ref expected)], s, expected)) s.Dispose();
            }

            public void StoredByCompareExchangeOfExpectedParameterWrittenInTheCondition(MemoryStream? expected)
            {
                var s = new MemoryStream();
                if (expected != Interlocked.CompareExchange(ref _items2[Reset(ref expected)], s, expected)) s.Dispose();
            }

            // The slot is disposed on each pass, after the store and before the next one.
            public void StoredInSlotInsideLoopDisposedEachPass(int n)
            {
                var slot = new Slot();
                for (var i = 0; i < n; i++)
                {
                    var s = new MemoryStream();
                    slot.H = new Holder(s);
                    slot.Dispose();
                }
            }

            // ============ ROUND 10: the comparand written by a local function, a holder alias, a struct local ============

            // A local function writes the comparand between its two reads.
            public void StoredByCompareExchangeOfExpectedWrittenByALocalFunction()
            {
                var expected = _items2[0];
                int Clear() { expected = null; return 0; }
                var s = new MemoryStream();
                if (expected != Interlocked.CompareExchange(ref _items2[Clear()], s, expected)) s.Dispose();
            }

            public void StoredByCompareExchangeOfExpectedParameterWrittenByALocalFunction(MemoryStream? expected)
            {
                int Clear() { expected = null; return 0; }
                var s = new MemoryStream();
                if (expected != Interlocked.CompareExchange(ref _items2[Clear()], s, expected)) s.Dispose();
            }

            // Control: a local function that only reads the comparand.
            public void StoredByCompareExchangeOfExpectedReadByALocalFunction()
            {
                var expected = _items2[0];
                int Index() => expected is null ? 0 : 0;
                var s = new MemoryStream();
                if (expected != Interlocked.CompareExchange(ref _items2[Index()], s, expected)) s.Dispose();
            }

            // The holder is an alias of an object the method creates and drops.
            public void StoredInMemberOfAliasOfDroppedLocal()
            {
                var s = new MemoryStream();
                var a = new Outer();
                var b = a;
                b.Inner = new Holder(s);
            }

            // The alias goes through a reference conversion, which keeps the object.
            public void StoredInMemberOfAliasThroughInterfaceOfDroppedLocal()
            {
                var s = new MemoryStream();
                var a = new PlainSlot();
                IHolderSlot b = a;
                b.H = new Holder(s);
            }

            // Not covered: the aliased local is written before the store, so the alias is not
            // followed, and the holder may hold an object from anywhere. This errs toward Info.
            public void StoredInMemberOfAliasOfLocalWrittenBefore()
            {
                var s = new MemoryStream();
                var a = new Outer();
                var b = a;
                a = new Outer();
                b.Inner = new Holder(s);
                a.GetHashCode();
            }

            // Controls: the aliased object leaves through either local, or is not the method's.
            public Outer StoredInMemberOfAliasOfReturnedLocal()
            {
                var s = new MemoryStream();
                var a = new Outer();
                var b = a;
                b.Inner = new Holder(s);
                return a;
            }

            public Outer StoredInMemberOfAliasReturned()
            {
                var s = new MemoryStream();
                var a = new Outer();
                var b = a;
                b.Inner = new Holder(s);
                return b;
            }

            public void StoredInMemberOfAliasOfParameter(Outer o)
            {
                var s = new MemoryStream();
                var b = o;
                b.Inner = new Holder(s);
            }

            // A struct local dropped, or copied out only before the store.
            public void StoredInStructLocalFieldDropped()
            {
                var s = new MemoryStream();
                var box = new HolderBox();
                box.H = new Holder(s);
                box.GetHashCode();
            }

            public void StoredInStructLocalFieldCopiedOutBefore()
            {
                var s = new MemoryStream();
                var box = new HolderBox();
                _boxes[0] = box;
                box.H = new Holder(s);
            }

            // Controls: the struct local is copied out after the store, or returned from default.
            public void StoredInStructLocalFieldCopiedOutAfter()
            {
                var s = new MemoryStream();
                var box = new HolderBox();
                box.H = new Holder(s);
                _boxes[0] = box;
            }

            public HolderBox StoredInDefaultStructLocalFieldReturned()
            {
                var s = new MemoryStream();
                HolderBox box = default;
                box.H = new Holder(s);
                return box;
            }

            // ============ ROUND 11: a configured await using ============

            // `await using` of the ConfiguredAsyncDisposable that ConfigureAwait makes of the local
            // disposes the local.
            public async Task DisposedByConfiguredAwaitUsing()
            {
                var s = new MemoryStream();
                await using (s.ConfigureAwait(false))
                {
                    s.WriteByte(1);
                }
            }

            public async Task DisposedByConfiguredAwaitUsingDeclaration()
            {
                var s = new MemoryStream();
                await using var configured = s.ConfigureAwait(false);
                s.WriteByte(1);
            }

            // Controls: the configured value is never disposed, the using is on one path only, or
            // the ConfigureAwait is a look-alike that does not dispose its receiver.
            public void ConfiguredButNotDisposed()
            {
                var s = new MemoryStream();
                var configured = s.ConfigureAwait(false);
                s.WriteByte(1);
            }

            public async Task DisposedByConfiguredAwaitUsingOnOnePath(bool flag)
            {
                var s = new MemoryStream();
                if (flag)
                {
                    await using (s.ConfigureAwait(false)) { }
                }
            }

            public async Task DisposedByLookAlikeConfiguredAwaitUsing()
            {
                var res = new Res();
                await using (res.ConfigureAwait(false)) { }
            }

            // ============ ROUND 12: a task-backed ValueTask, a using alias on one path, ??=, a self-wrap on one arm ============

            // `new ValueTask<T>(task)` yields what the task does.
            public async Task AwaitedValueTaskOfFactoryTask() { var s = await new ValueTask<MemoryStream>(MakeAsync()); s.WriteByte(1); }

            // Control: the task is made from a field's value.
            public async Task AwaitedValueTaskOfFieldTask() { var s = await new ValueTask<Stream>(Task.FromResult(_field)); s.WriteByte(1); }

            // A using alias disposes the local only on the path that reaches it.
            public void UsingAliasOnOnePath(bool enabled)
            {
                var s = new MemoryStream();
                if (enabled)
                {
                    using (var owned = s) { owned.WriteByte(1); }
                }
            }

            public void UsingDeclarationAliasOnOnePath(bool enabled)
            {
                var s = new MemoryStream();
                if (enabled)
                {
                    using var owned = s;
                    owned.WriteByte(1);
                }
            }

            // Controls: the using alias runs on every path.
            public void UsingAliasStraightLine()
            {
                var s = new MemoryStream();
                using (var owned = s) { owned.WriteByte(1); }
            }

            public void UsingDeclarationAliasStraightLine()
            {
                var s = new MemoryStream();
                using var owned = s;
                owned.WriteByte(1);
            }

            // `??=` stores nothing when the target is already set.
            public void StoredByCoalesceAssignment() { var s = new MemoryStream(); _cached ??= s; }

            // The other arm replaces the local without keeping its value.
            public void WrappedInItselfOnOneArmOnly(bool compress, string fallback)
            {
                Stream s = new MemoryStream();
                s = compress ? new GZipStream(s, CompressionMode.Compress) : File.OpenRead(fallback);
                s.Dispose();
            }

            public void KeptOnOneArmOnly(bool keep, string fallback)
            {
                Stream s = new MemoryStream();
                s = keep ? s : File.OpenRead(fallback);
                s.Dispose();
            }

            public void WrappedInItselfOnlyWhenNull()
            {
                Stream s = new MemoryStream();
                s = (Stream?)_cached ?? new BufferedStream(s);
                s.Dispose();
            }

            // Controls: the other arm keeps the local's value, or every switch arm wraps it.
            public void WrappedInItselfOnEverySwitchArm(int mode)
            {
                Stream s = new MemoryStream();
                s = mode switch
                {
                    0 => new BufferedStream(s),
                    _ => new GZipStream(s, CompressionMode.Compress),
                };
                s.Dispose();
            }

            public void WrappedInItselfOrKept(bool compress)
            {
                Stream s = new MemoryStream();
                s = compress ? new GZipStream(s, CompressionMode.Compress) : s;
                s.Dispose();
            }

            private static int Reset(ref MemoryStream? stream)
            {
                stream = null;
                return 0;
            }

            private static string Describe(Stream stream) => stream.CanRead ? "r" : "-";

            private static byte[] Bytes(Stream stream) => new byte[stream.CanRead ? 1 : 0];

            private static MemoryStream? Make() => new MemoryStream();

            private static Task<MemoryStream> MakeAsync() => Task.FromResult(new MemoryStream());

            private static Holder? Existing() => null;

            private static Holder Keep(Holder holder) => holder;

            private static void Reopen(out Holder holder) => holder = new Holder(Stream.Null);

            private static void Run(Action action) => action();

            private static bool Validate(Holder holder) => holder.S.CanRead;

            private static Task<bool> ValidateAsync(Holder holder) => Task.FromResult(holder.S.CanRead);

            private static Task<Holder> KeepAsync(Holder holder) => Task.FromResult(holder);

            private Outer GetOuter() => _outerArray[0];

            private static HolderTask Defer(Holder holder) => new HolderTask(holder);
        }
        """;

    private static readonly Lazy<(LoadedSolution Loaded, FindDisposableMisuseResult Result)> Analysis = new(() =>
    {
        var loaded = Load(Source);
        return (loaded, FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)));
    });

    private static LoadedSolution Load(string source)
        => WithoutTestFrameworks(RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Flow.cs", source)).Loaded);

    private static FindDisposableMisuseResult Analyze(string source)
    {
        var loaded = Load(source);
        return FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded));
    }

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
    public void SourceCompiles()
    {
        Assert.Empty(Errors(Analysis.Value.Loaded));
        Assert.Empty(Errors(Load(NonBlockParentSource)));
    }

    private static List<string> Errors(LoadedSolution loaded)
        => loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString())
            .ToList();

    [Theory]
    // 1a: `x?.Dispose()` is a disposal of x.
    [InlineData("NullConditionalDispose")]
    [InlineData("NullConditionalDisposeInFinally")]
    [InlineData("NullConditionalDisposeAsync")]
    [InlineData("NullConditionalDisposeThroughAs")]
    // Round 13: a disposal guarded only by a null check of the same local.
    [InlineData("NullGuardedDisposeInFinally")]
    [InlineData("NullGuardedDisposeBraced")]
    [InlineData("NullGuardedDisposeByPropertyPattern")]
    [InlineData("NullGuardedDisposeNullOnLeft")]
    [InlineData("NullGuardedDisposeAsync")]
    // Round 14: each branch disposes the local, a call result cannot hold it, or the exchange
    // result is only converted to object.
    [InlineData("DisposedOnBothBranches")]
    [InlineData("DisposedOnBothBranchesAsyncOrNot")]
    [InlineData("DisposedOnBothBracedBranchesInFinally")]
    [InlineData("DisposedOnEveryBranchOfElseIf")]
    [InlineData("DisposedOnOneBranchOrNullGuarded")]
    [InlineData("StoredByCompareExchangeResultCastToObject")]
    [InlineData("PassedToStreamArrayReturningCallReturned")]
    [InlineData("PassedToObjectArrayReturningCallReturned")]
    // Disposal that runs on every path from the declaration.
    [InlineData("DisposedStraightLine")]
    [InlineData("DisposedInFinally")]
    [InlineData("DisposedAsyncConfigured")]
    [InlineData("DisposedAfterLoopWithBreak")]
    [InlineData("DisposedAfterLocalFunctionThatReturns")]
    [InlineData("DisposedInSwitchSection")]
    [InlineData("UsingStatementStraightLine")]
    // A write after the disposal does not undo it.
    [InlineData("LocalDisposedThenCleared")]
    // Initializers that create nothing.
    [InlineData("SwitchExpressionWithExistingArm")]
    [InlineData("ConditionalNullOrExisting")]
    [InlineData("CoalesceExistingWithThrow")]
    [InlineData("ConditionalAccessProperty")]
    [InlineData("DisposedAfterLaterDeclarator")]
    [InlineData("ExchangedIntoFieldThenDisposed")]
    [InlineData("AwaitedConstructedTask")]
    [InlineData("AwaitedFromResultOfField")]
    // Round 9: the right operand of ?? decides only when the left yields nothing; a disposed new
    // T(); ConfigureAwait of a task of a field; CompareExchange disposing on failure; an exchange
    // into a returned array; a return before the local is written again; an alias returned.
    [InlineData("CoalesceOfFieldAndCreation")]
    [InlineData("TypeParameterCreationDisposed")]
    [InlineData("AwaitedFromResultOfFieldConfigured")]
    [InlineData("StoredByCompareExchangeDisposedOnFailure")]
    [InlineData("StoredByCompareExchangeDisposedOnFailureInBlock")]
    [InlineData("StoredByCompareExchangeOfExpectedDisposedOnFailure")]
    [InlineData("StoredByCompareExchangeOfLocalExpectedDisposedOnFailure")]
    [InlineData("ExchangedIntoLocalArrayReturned")]
    [InlineData("LocalReturnedByItsOwnLambda")]
    [InlineData("LocalAliasedThenReturned")]
    // Round 9b: indexer keys, delegates that take the local along, a fluent call, an implicit
    // user-defined conversion, and a CompareExchange disposal after other statements.
    [InlineData("StoredInLocalDictionaryIndexerTwoKeysReturned")]
    [InlineData("DisposedInLambdaReturned")]
    [InlineData("DisposedInLambdaStoredInField")]
    [InlineData("DisposeMethodGroupStoredInField")]
    [InlineData("LocalReturnedByReturnedLambda")]
    [InlineData("LocalReturnedByLambdaStoredInField")]
    [InlineData("FluentInstanceCallReturned")]
    [InlineData("ReturnedThroughUserImplicitConversion")]
    [InlineData("StoredByCompareExchangeDisposedAfterLogging")]
    [InlineData("StoredByCompareExchangeOfExpectedReadByALocalFunction")]
    // Round 11: `await using` of the local's ConfigureAwait.
    [InlineData("DisposedByConfiguredAwaitUsing")]
    [InlineData("DisposedByConfiguredAwaitUsingDeclaration")]
    // Round 12: a task made from a field's value; a using alias on every path.
    [InlineData("AwaitedValueTaskOfFieldTask")]
    [InlineData("UsingAliasStraightLine")]
    [InlineData("UsingDeclarationAliasStraightLine")]
    // Round 12: each arm of the reassignment keeps the value, which the disposal then releases.
    [InlineData("WrappedInItselfOrKept")]
    public void Released_IsNotReported(string method)
    {
        Assert.Empty(HitsIn(method));
    }

    [Theory]
    // 1a control: the disposed value is the clone, not r.
    [InlineData("NullConditionalDisposeOfAnotherValue", "r = new Res()")]
    // Round 13 controls: a guard other than a null check of the disposed local alone.
    [InlineData("GuardedByAnotherValue", "s = new MemoryStream()")]
    [InlineData("NullGuardedDisposeWithElse", "s = new MemoryStream()")]
    [InlineData("NullGuardedDisposeAmongOtherStatements", "s = new MemoryStream()")]
    [InlineData("NullGuardedDisposeAndFlag", "s = new MemoryStream()")]
    [InlineData("GuardedByIsNull", "s = new MemoryStream()")]
    // Round 14 controls and cases.
    [InlineData("DisposedOnOneBranchOfIfElse", "s = new MemoryStream()")]
    [InlineData("DisposedOnOneBranchOfElseIf", "s = new MemoryStream()")]
    [InlineData("ElseDisposesAnotherValue", "s = new MemoryStream()")]
    [InlineData("ThenDisposesAnotherValue", "s = new MemoryStream()")]
    [InlineData("BranchDisposesAfterAnotherStatement", "s = new MemoryStream()")]
    [InlineData("PassedToStringArrayReturningCallReturned", "s = new MemoryStream()")]
    [InlineData("PassedToJaggedIntArrayReturningCallReturned", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeResultAsStream", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeResultCastToStream", "s = new MemoryStream()")]
    [InlineData("StoredInSlotAfterUsingOfIt", "s = new MemoryStream()")]
    [InlineData("StoredInSlotByLambdaInsideUsingOfIt", "s = new MemoryStream()")]
    // Round 15: a nullable scalar result, or a using of a struct local copied before the store.
    [InlineData("PassedToNullableIntReturningCallReturned", "s = new MemoryStream()")]
    [InlineData("PassedToNullableIntArrayReturningCallReturned", "s = new MemoryStream()")]
    [InlineData("StoredInStructSlotInsideUsingOfIt", "s = new MemoryStream()")]
    [InlineData("StoredInStructSlotInsideUsingAliasOfIt", "s = new MemoryStream()")]
    // Disposal on some paths only.
    [InlineData("DisposedOnOnePathOnly", "s = new MemoryStream()")]
    [InlineData("DisposeAsyncNotAwaited", "s = new MemoryStream()")]
    [InlineData("DisposedAfterEarlyReturn", "s = new MemoryStream()")]
    [InlineData("DisposedAfterThrow", "s = new MemoryStream()")]
    [InlineData("DisposedAfterGoto", "s = new MemoryStream()")]
    [InlineData("DisposedAfterBreakOutOfTheLoop", "s = new MemoryStream()")]
    [InlineData("DisposedAfterYieldReturn", "s = new MemoryStream()")]
    [InlineData("DisposedOnlyInCatch", "s = new MemoryStream()")]
    [InlineData("DisposedOnlyInLambda", "s = new MemoryStream()")]
    [InlineData("DisposedInLambdaPassedToCall", "s = new MemoryStream()")]
    [InlineData("DisposedInLoop", "s = new MemoryStream()")]
    [InlineData("DisposedInFinallyAfterEarlyReturn", "s = new MemoryStream()")]
    [InlineData("DisposedInNestedFinally", "s = new MemoryStream()")]
    [InlineData("DisposedInFinallyOnOnePath", "s = new MemoryStream()")]
    [InlineData("UsingStatementOnOnePath", "s = new MemoryStream()")]
    // 1b control: the wrapper is only a receiver.
    [InlineData("HandedToConditionalWrapperUsedAsReceiver", "s = new MemoryStream()")]
    // 1c: the release is of a later value.
    [InlineData("LocalReassignedThenDisposed", "s = new MemoryStream()")]
    [InlineData("DisposedInFinallyAfterThrow", "s = new MemoryStream()")]
    [InlineData("DisposedAfterContinue", "s = new MemoryStream()")]
    [InlineData("HandedToCreationAssignedToParameter", "s = new MemoryStream()")]
    [InlineData("HandedToCreationInDroppedArray", "s = new MemoryStream()")]
    [InlineData("HandedToCreationInDroppedCollectionInitializer", "s = new MemoryStream()")]
    // Initializers that create the value.
    [InlineData("CoalesceWithThrow", "s = Make() ?? throw new InvalidOperationException()")]
    [InlineData("ConditionalCreationOrThrow", "s = flag ? new MemoryStream() : throw new ArgumentException(\"flag\")")]
    [InlineData("ConditionalCreationOrNull", "s = flag ? new MemoryStream() : null")]
    [InlineData("ConditionalCreationOrDefault", "s = flag ? new MemoryStream() : default")]
    [InlineData("SwitchExpressionOfCreations", "s = kind switch { 0 => new MemoryStream(), 1 => Make()!, _ => throw new Argument...")]
    [InlineData("ConditionalAccessFactory", "s = _factory?.Create()")]
    [InlineData("DynamicArgumentCreation", "s = new MemoryStream(bytes)")]
    [InlineData("NullForgivingFactory", "s = Make()!")]
    [InlineData("ParenthesizedNullForgivingFactory", "s = (Make()!)")]
    [InlineData("AwaitedConditionalFactory", "s = await (flag ? MakeAsync() : MakeAsync())")]
    // A wrapper used inside a return or a store, not returned or stored itself.
    [InlineData("WrapperUsedInReturnedExpression", "s = new MemoryStream()")]
    [InlineData("WrapperUsedInStoredExpression", "s = new MemoryStream()")]
    [InlineData("WrapperPassedToCallUsedInReturnedExpression", "s = new MemoryStream()")]
    // The wrapper is assigned to a local that is dropped.
    [InlineData("HandedToInitializerWrapperDropped", "s = new MemoryStream()")]
    [InlineData("StoredInLocalArrayElement", "s = new MemoryStream()")]
    [InlineData("StoredInLocalDictionaryIndexer", "s = new MemoryStream()")]
    [InlineData("StoredInLocalObjectProperty", "s = new MemoryStream()")]
    [InlineData("StoredInMemberOfLocalObject", "s = new MemoryStream()")]
    [InlineData("StoredInStructParameterField", "s = new MemoryStream()")]
    [InlineData("ReturnedByExpressionLambda", "s = new MemoryStream()")]
    [InlineData("ReturnedByBlockLambda", "s = new MemoryStream()")]
    [InlineData("ReturnedByLocalFunction", "s = new MemoryStream()")]
    [InlineData("PassedToCallReturnedByLambda", "s = new MemoryStream()")]
    [InlineData("DisposedAfterLaterDeclaratorThrows", "s = new()")]
    [InlineData("HandedToNestedMemberInitializerDropped", "s = new MemoryStream()")]
    [InlineData("LocalReassignedInLambda", "s = new MemoryStream()")]
    [InlineData("LocalReassignedThroughRefAlias", "s = new MemoryStream()")]
    [InlineData("PassedToBoolReturningCallReturned", "s = new MemoryStream()")]
    // Round 5: the object a member is stored in does not outlive the method.
    [InlineData("StoredInMemberOfLocalReassignedFresh", "s = new MemoryStream()")]
    [InlineData("StoredInMembersOfLocalsHoldingEachOther", "s = new MemoryStream()")]
    [InlineData("StoredInSpanLocalOverDroppedArray", "s = new MemoryStream()")]
    [InlineData("StoredInMemberOfNullConditionalLocal", "s = new MemoryStream()")]
    [InlineData("StoredInMemberOfDroppedCreation", "s = new MemoryStream()")]
    [InlineData("StoredInMemberOfConditionalOfDroppedLocals", "s = new MemoryStream()")]
    [InlineData("StoredInMemberOfCoalesceOfDroppedLocals", "s = new MemoryStream()")]
    [InlineData("HandedToNestedArrayIndexInitializerDropped", "s = new MemoryStream()")]
    // Round 5: a query clause is a lambda.
    [InlineData("ReturnedByQuerySelect", "s = new MemoryStream()")]
    [InlineData("ReassignedInQueryClauseAfterDispose", "s = new MemoryStream()")]
    // Round 5: an awaited result that cannot hold the value.
    [InlineData("PassedToAwaitedBoolTaskReturned", "s = new MemoryStream()")]
    // Round 5: an awaited task made from a created value yields it.
    [InlineData("AwaitedConstructedTaskOfCreation", "s = await new ValueTask<Stream>(new MemoryStream())")]
    // Round 5: a ref argument of a dynamic call writes the local.
    [InlineData("ReassignedByDynamicRefArgument", "s = new MemoryStream()")]
    // Round 5 control: a ConfigureAwait of another type is an ordinary call.
    [InlineData("PassedToCallReturnedThroughOtherConfigureAwait", "s = new MemoryStream()")]
    // Round 6: a ref argument of a dynamic constructor writes the local.
    [InlineData("ReassignedByDynamicConstructorRefArgument", "s = new MemoryStream()")]
    [InlineData("HandedToDroppedDynamicCreation", "s = new MemoryStream()")]
    // Round 6: null or default gives a local no object that outlives the method.
    [InlineData("StoredInLocalDeclaredWithoutInitializer", "s = new MemoryStream()")]
    [InlineData("StoredInNullInitializedLocal", "s = new MemoryStream()")]
    [InlineData("StoredInDefaultInitializedLocal", "s = new MemoryStream()")]
    [InlineData("StoredInLocalClearedAfterTheStore", "s = new MemoryStream()")]
    [InlineData("StoredInMemberOfNullLocalConditionally", "s = new MemoryStream()")]
    // Round 6: a disposal before the store does not dispose what is stored after it.
    [InlineData("StoredInSlotDisposedBeforeTheStore", "s = new MemoryStream()")]
    // Round 9: creations through a known-null ??, new T() and ConfigureAwait.
    [InlineData("CoalesceOfNullAndFactory", "s = (MemoryStream?)null ?? Make()")]
    [InlineData("CoalesceOfDefaultAndCreation", "s = default(MemoryStream) ?? new MemoryStream()")]
    [InlineData("TypeParameterCreation", "v = new T()")]
    [InlineData("AwaitedFactoryConfigured", "s = await MakeAsync().ConfigureAwait(false)")]
    // Round 9: CompareExchange may not store the value, and its result is the old value.
    [InlineData("StoredByCompareExchangeThatMayFail", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeDisposedOnSuccess", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeComparedWithAnother", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeDisposedAfterAnotherStatement", "s = new MemoryStream()")]
    [InlineData("HandedToCreationStoredByCompareExchange", "s = new MemoryStream()")]
    [InlineData("HandedToCallResultStoredByCompareExchange", "s = new MemoryStream()")]
    [InlineData("HandedToComparandReturned", "s = new MemoryStream()")]
    [InlineData("HandedToCompareExchangeValueReturned", "s = new MemoryStream()")]
    // Round 9: an exchange into a dropped array; a user-defined conversion of the wrapper.
    [InlineData("ExchangedIntoLocalArray", "s = new MemoryStream()")]
    [InlineData("HandedToWrapperReturnedThroughUserConversionToStruct", "s = new MemoryStream()")]
    // Round 9b: a delegate that sees a later value, or is dropped; a string or byte[] result;
    // a CompareExchange result kept in a local, or compared by a user-defined operator.
    [InlineData("DisposedInLambdaStoredThenReassigned", "s = new MemoryStream()")]
    [InlineData("DisposedInLambdaDropped", "s = new MemoryStream()")]
    [InlineData("PassedToStringReturningCallReturned", "s = new MemoryStream()")]
    [InlineData("PassedToByteArrayReturningCallReturned", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeResultInLocalDisposedOnFailure", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeComparedByUserOperator", "t = new Token()")]
    [InlineData("DisposedInUncalledLocalFunction", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeReassignedBeforeDisposal", "s = new MemoryStream()")]
    [InlineData("StoredInSlotInsideDoLoopDisposedAfter", "s = new MemoryStream()")]
    [InlineData("StoredInSlotInsideForeachDisposedAfter", "s = new MemoryStream(item)")]
    // Round 9c: the comparand is written inside the condition.
    [InlineData("StoredByCompareExchangeOfExpectedParameterWrittenInTheCondition", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeOfExpectedWrittenInTheCondition", "s = new MemoryStream()")]
    // Round 10: a local function writes the comparand; the holder is an alias of a dropped
    // object; a struct local is dropped, or copied out only before the store.
    [InlineData("StoredByCompareExchangeOfExpectedWrittenByALocalFunction", "s = new MemoryStream()")]
    [InlineData("StoredByCompareExchangeOfExpectedParameterWrittenByALocalFunction", "s = new MemoryStream()")]
    [InlineData("StoredInMemberOfAliasOfDroppedLocal", "s = new MemoryStream()")]
    [InlineData("StoredInMemberOfAliasThroughInterfaceOfDroppedLocal", "s = new MemoryStream()")]
    [InlineData("StoredInStructLocalFieldDropped", "s = new MemoryStream()")]
    [InlineData("StoredInStructLocalFieldCopiedOutBefore", "s = new MemoryStream()")]
    // Round 11 controls: the configured value is not disposed on every path, or is a look-alike's.
    [InlineData("ConfiguredButNotDisposed", "s = new MemoryStream()")]
    [InlineData("DisposedByConfiguredAwaitUsingOnOnePath", "s = new MemoryStream()")]
    [InlineData("DisposedByLookAlikeConfiguredAwaitUsing", "res = new Res()")]
    // Round 12: a task-backed ValueTask; a using alias on one path; `??=`, which may store
    // nothing; a self-wrap on one arm only.
    [InlineData("AwaitedValueTaskOfFactoryTask", "s = await new ValueTask<MemoryStream>(MakeAsync())")]
    [InlineData("UsingAliasOnOnePath", "s = new MemoryStream()")]
    [InlineData("UsingDeclarationAliasOnOnePath", "s = new MemoryStream()")]
    [InlineData("StoredByCoalesceAssignment", "s = new MemoryStream()")]
    [InlineData("HandedToCreationCoalesceAssigned", "s = new MemoryStream()")]
    [InlineData("WrappedInItselfOnOneArmOnly", "s = new MemoryStream()")]
    [InlineData("KeptOnOneArmOnly", "s = new MemoryStream()")]
    [InlineData("WrappedInItselfOnlyWhenNull", "s = new MemoryStream()")]
    // Round 9: the stored wrapper is replaced before the holder is released, or the store goes
    // into an object the method drops.
    [InlineData("StoredInSlotInsideLoopDisposedAfter", "s = new MemoryStream()")]
    [InlineData("StoredInSlotOverwrittenThenDisposed", "s = new MemoryStream()")]
    [InlineData("StoredInLocalThenClearedThenReturned", "s = new MemoryStream()")]
    [InlineData("StoredInLocalHandedOnBeforeThenCleared", "s = new MemoryStream()")]
    [InlineData("StoredInLocalReplacedAfterTheStore", "s = new MemoryStream()")]
    // Round 9: a scalar of the value, a lambda's return, or a later value of the local.
    [InlineData("ScalarOfLocalReturned", "s = new MemoryStream()")]
    [InlineData("ScalarOfLocalStored", "s = new MemoryStream()")]
    [InlineData("LocalReturnedByDroppedLambda", "s = new MemoryStream()")]
    [InlineData("LocalReassignedThenReturned", "s = new MemoryStream()")]
    [InlineData("LocalReassignedThenStored", "s = new MemoryStream()")]
    // 658: when `flag` is false the first value is overwritten without being released.
    [InlineData("LocalReturnedBeforeReassignment", "s = new MemoryStream()")]
    // 658: a wrapper takes the value on one path only, and the other path drops it.
    [InlineData("HandedToConditionalWrapperOrNullReturned", "s = new MemoryStream()")]
    [InlineData("HandedToCoalescedWrapperReturned", "s = new MemoryStream()")]
    [InlineData("HandedToConditionalWrapperInUsing", "s = new MemoryStream()")]
    // 658: the loop body that stores the wrapper does not run for an empty collection.
    [InlineData("StoredInMemberOfForeachVariable", "s = new MemoryStream()")]
    public void Kept_IsReportedAsNotDisposed(string method, string snippet)
    {
        var hit = Assert.Single(HitsIn(method));

        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, hit.Severity);
        Assert.Equal(snippet, hit.Snippet);
    }

    // Issue 740: each value is judged on its own, the declared one at the declaration and one
    // assigned to an existing local at its assignment.
    [Theory]
    [InlineData("AssignedInConditionThenDisposed", "DisposableNotDisposed: s = new MemoryStream()", "DisposableNotDisposed: h = new Holder(s)")]
    [InlineData("HandedToCreationAssignedToLocalThenDropped", "DisposableNotDisposed: s = new MemoryStream()", "DisposableNotDisposed: h = new Holder(s)")]
    [InlineData("LocalReassignedOnLoopBackEdge", "DisposableNotDisposed: s = new MemoryStream()", "DisposableNotDisposed: s = new MemoryStream()")]
    [InlineData("LocalReassignedThenHandedToReturnedWrapper", "DisposableNotDisposed: s = new MemoryStream()", "OwnershipTransferred: s = new MemoryStream()")]
    [InlineData("StoredInSlotReplacedInsideUsingOfIt", "DisposableNotDisposed: s = new MemoryStream()", "DisposableNotDisposed: slot = new Slot()")]
    [InlineData("WrappedInItselfThenDropped", "DisposableNotDisposed: s = new MemoryStream()", "DisposableNotDisposed: s = new BufferedStream(s)")]
    [InlineData("WrapperReassignedOnLoopBackEdge", "DisposableNotDisposed: s = new MemoryStream()", "DisposableNotDisposed: h = new Holder(s)", "DisposableNotDisposed: h = new Holder(Stream.Null)")]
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
    // 1a controls: the twin is disposed, not h; or h is disposed on one path only.
    [InlineData("HandedToWrapperWhoseTwinIsDisposed", "h = new Holder(s)")]
    [InlineData("HandedToWrapperDisposedOnOnePath", "h = new Holder(s)")]
    // 1b control: the conditional wrapper is dropped.
    [InlineData("HandedToConditionalWrapperDropped", "h = flag ? new Holder(s) : new Holder(Stream.Null)")]
    // 1c: the wrapper's first value is never disposed.
    [InlineData("WrapperReassignedThenDisposed", "h = new Holder(s)")]
    [InlineData("WrapperReassignedByDeconstruction", "h = new Holder(s)")]
    [InlineData("WrapperReassignedByOutArgument", "h = new Holder(s)")]
    [InlineData("WrapperReturnedByLambda", "h = new Holder(s)")]
    [InlineData("WrapperReassignedInLocalFunction", "h = new Holder(s)")]
    // Round 6: a dynamic local that is invoked, or passed to its own invocation, is only read.
    [InlineData("InvokedDynamicLocal", "d = new Holder(s)")]
    [InlineData("InvokedDynamicLocalPassedToItself", "d = new Holder(s)")]
    [InlineData("InvokedDynamicLocalWithRefArgument", "d = new Holder(s)")]
    // Round 6 control: the slot is disposed on one path from the store only.
    [InlineData("StoredInSlotDisposedOnOnePathAfterTheStore", "slot = new Slot()")]
    // Round 14 control: the using holds another object.
    [InlineData("StoredInSlotInsideUsingOfAnother", "slot = new Slot()")]
    // Round 9: the wrapper's first value is replaced before the return, or only read in it.
    [InlineData("WrapperReassignedThenReturned", "h = new Holder(s)")]
    [InlineData("WrapperReassignedOnOnePathThenReturned", "h = new Holder(s)")]
    [InlineData("WrapperLocalUsedInReturnedExpression", "h = new Holder(s)")]
    public void WrapperKept_ReportsBothLocals(string method, string other)
    {
        var hits = HitsIn(method);

        Assert.All(hits, h =>
        {
            Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, h.Pattern);
            Assert.Equal(DisposableMisuseSeverity.Warning, h.Severity);
        });
        Assert.Equal(
            new[] { "s = new MemoryStream()", other }.Order(StringComparer.Ordinal),
            hits.Select(h => h.Snippet).Order(StringComparer.Ordinal));
    }

    [Theory]
    // 1a
    [InlineData("HandedToNullConditionallyDisposedWrapper")]
    [InlineData("HandedToInlineNullConditionallyDisposedCreation")]
    // 1b
    [InlineData("HandedToConditionalWrapperReturned")]
    [InlineData("HandedToSwitchWrapperReturned")]
    // 1c: a write after the disposal does not undo it.
    [InlineData("WrapperReassignedAfterDispose")]
    // Other forms of store and return.
    [InlineData("WrapperPassedToReturnedCall")]
    [InlineData("HandedToCreationStoredInElement")]
    [InlineData("HandedToCreationStoredInIndexer")]
    [InlineData("HandedToCreationAssignedToLocalThenReturned")]
    [InlineData("HandedToYieldedCreation")]
    [InlineData("HandedToInitializerWrapperReturned")]
    [InlineData("HandedToCreationStoredInOutParameter")]
    [InlineData("WrapperPassedToStoredCall")]
    [InlineData("WrapperPassedToNestedReturnedCall")]
    [InlineData("WrapperPassedToAwaitedReturnedCall")]
    [InlineData("HandedToCreationInReturnedArray")]
    [InlineData("HandedToCreationInReturnedMultidimensionalArray")]
    [InlineData("HandedToCreationInStoredCollectionInitializer")]
    [InlineData("HandedToCreationInReturnedCollectionExpression")]
    [InlineData("HandedToCreationInReturnedTuple")]
    [InlineData("HandedToWrapperDisposedInFinally")]
    [InlineData("StoredInLocalArrayElementReturned")]
    [InlineData("StoredInLocalDictionaryIndexerReturned")]
    [InlineData("StoredInLocalObjectPropertyReturned")]
    [InlineData("StoredInArrayParameterElement")]
    [InlineData("AssignedInStatementThenDisposed")]
    [InlineData("ConditionallyWrappedInItselfThenUsing")]
    [InlineData("WrappedInItselfOnEverySwitchArm")]
    [InlineData("WrappedInItselfThenDisposed")]
    [InlineData("HandedToAnonymousObjectReturned")]
    [InlineData("HandedToWithExpressionReturned")]
    [InlineData("HandedToNestedMemberInitializerReturned")]
    [InlineData("HandedToNestedCollectionInitializerReturned")]
    [InlineData("HandedToAwaitedConstructedTaskReturned")]
    [InlineData("HandedToCreationReturnedByItsOwnLambda")]
    [InlineData("HandedToTypeParameterInitializerReturned")]
    // Round 5: the local a member is stored through may point at an object that outlives the method.
    [InlineData("StoredInElementOfLocalAliasingField")]
    [InlineData("StoredInMemberOfCallResultLocal")]
    [InlineData("StoredInMemberOfLocalStoredBefore")]
    [InlineData("StoredInMemberOfRefLocal")]
    [InlineData("StoredInMemberOfLocalReassignedExisting")]
    [InlineData("StoredInMemberOfLocalWrittenThroughRefAlias")]
    // Round 5: a struct that writes through to other storage.
    [InlineData("StoredInSpanParameterElement")]
    [InlineData("StoredInArraySegmentParameterElement")]
    [InlineData("StoredInSpanLocalOverField")]
    [InlineData("StoredInFieldOfStructRefLocal")]
    // Round 5: wrapped in itself, then returned or stored; on one path only, too.
    [InlineData("WrappedInItselfThenReturned")]
    [InlineData("WrappedInItselfThenStored")]
    [InlineData("ReassignedToWrapperOfItselfThenReturned")]
    // Round 5: ConfigureAwait passes the task's result through.
    [InlineData("PassedToCallReturnedThroughConfigureAwait")]
    // Round 7 controls: the holder is stored or yielded before the store, on every path to it.
    [InlineData("StoredInMemberOfLocalStoredBeforeInASwitchSection")]
    [InlineData("StoredInMemberOfLocalYieldedBefore")]
    [InlineData("StoredInMemberOfLocalStoredBeforeInALoop")]
    [InlineData("StoredInMemberOfLocalStoredBeforeInAnIf")]
    // Round 8: the holder is disposed on every path after the statement that holds the store.
    [InlineData("StoredInSlotInsideTryDisposedInFinally")]
    [InlineData("StoredInSlotInsideIfDisposedAfter")]
    [InlineData("StoredInSlotInsideIfDisposedInALaterFinally")]
    [InlineData("StoredInSlotInsideIfInASwitchSectionDisposedAfter")]
    [InlineData("StoredInLocalHandedToOutParameter")]
    [InlineData("StoredInLocalHandedToStaticField")]
    // Round 8 control: a hand-off into a member of a parameter.
    [InlineData("StoredInLocalHandedToParameterMember")]
    // Round 6 control: a local first given null, then an existing object.
    [InlineData("StoredInNullInitializedLocalGivenExisting")]
    // Round 9 controls: the wrapper is disposed when the exchange fails; a built-in conversion;
    // the slot is released before the overwrite, renewed in the loop, or another member is set.
    [InlineData("HandedToWrapperStoredByCompareExchangeDisposedOnFailure")]
    [InlineData("HandedToCallResultStoredByExchange")]
    // Round 9b: a user-defined conversion is a call whose result can hold the wrapper; an indexer
    // key per pass; a loop pass that leaves after the store; a replacement on one path only.
    [InlineData("HandedToWrapperReturnedThroughUserConversion")]
    [InlineData("HandedToWrapperConvertedToLocalReturned")]
    [InlineData("HandedToCallResultReturnedThroughUserConversion")]
    [InlineData("HandedToWrapperStoredInLocalDictionaryInLoopReturned")]
    [InlineData("StoredInSlotInsideLoopThenBreak")]
    [InlineData("StoredInSlotInsideLoopThenReturn")]
    [InlineData("StoredInLocalClearedOnlyInCatchThenReturned")]
    [InlineData("StoredInLocalReplacedOnOnePathThenReturned")]
    [InlineData("HandedToWrapperReturnedThroughBuiltInConversion")]
    [InlineData("StoredInSlotDisposedThenOverwritten")]
    [InlineData("StoredInSlotInsideLoopThatRenewsTheSlot")]
    [InlineData("StoredInLocalThenOtherMemberSet")]
    // Round 10: the aliased holder leaves, or is not the method's; the struct local holding the
    // wrapper is returned or copied out after the store.
    [InlineData("StoredInMemberOfAliasOfReturnedLocal")]
    [InlineData("StoredInMemberOfAliasReturned")]
    [InlineData("StoredInMemberOfAliasOfParameter")]
    // Not covered: an alias of a local written before the store is not followed.
    [InlineData("StoredInMemberOfAliasOfLocalWrittenBefore")]
    [InlineData("StoredInStructLocalField")]
    [InlineData("StoredInStructLocalFieldCopiedOutAfter")]
    [InlineData("StoredInDefaultStructLocalFieldReturned")]
    // Round 14: a using of the holder is open at the store, and a call result that can hold it.
    [InlineData("StoredInSlotInsideUsingOfIt")]
    [InlineData("StoredInSlotInsideAwaitUsingOfIt")]
    // Round 15 controls: the struct local holds the object when it is disposed.
    [InlineData("StoredInStructSlotDisposedAfter")]
    [InlineData("StoredInStructSlotThenUsingOfIt")]
    public void HandedToAnOwner_IsReportedAsTransferredAtInfo(string method)
    {
        var hit = Assert.Single(HitsIn(method));

        Assert.Equal(DisposableMisusePattern.OwnershipTransferred, hit.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Info, hit.Severity);
        Assert.Equal("s = new MemoryStream()", hit.Snippet);
    }

    [Fact]
    public void HandedToAWrapperReturnedThroughAnAlias_IsTransferred_TheAliasedLocalIsReleased()
    {
        // The wrapper's references are followed into the alias, both for `s`, which is handed on,
        // and for the wrapper local itself, which the alias returns.
        var hit = Assert.Single(HitsIn("HandedToAliasedWrapperReturned"));

        Assert.Equal("s = new MemoryStream()", hit.Snippet);
        Assert.Equal(DisposableMisuseSeverity.Info, hit.Severity);
    }

    [Theory]
    [InlineData("StoredInSlotDisposedAfterGuard")]
    [InlineData("StoredInSlotDisposedAfterThrowGuard")]
    // Round 9c: the slot is disposed on each pass, so no pass replaces an undisposed wrapper. The
    // loop may not run, so the slot itself is still reported.
    [InlineData("StoredInSlotInsideLoopDisposedEachPass")]
    public void StoredInAHolderDisposedOnEveryPathFromTheStore_IsTransferred(string method)
    {
        // The guard leaves before the store, so every path that stores `s` in the slot disposes
        // the slot. The slot itself is not disposed on the guard's path, and is still reported.
        var hits = HitsIn(method);

        Assert.Equal(2, hits.Count);
        var s = Assert.Single(hits, h => string.Equals(h.Snippet, "s = new MemoryStream()", StringComparison.Ordinal));
        Assert.Equal(DisposableMisusePattern.OwnershipTransferred, s.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Info, s.Severity);
        var slot = Assert.Single(hits, h => string.Equals(h.Snippet, "slot = new Slot()", StringComparison.Ordinal));
        Assert.Equal(DisposableMisuseSeverity.Warning, slot.Severity);
    }

    [Theory]
    // Round 7: a disposal before the store, through an alias, a wrapper or a using statement.
    [InlineData("StoredInSlotDisposedThroughWrapperBeforeTheStore")]
    [InlineData("StoredInSlotDisposedThroughAliasBeforeTheStore")]
    [InlineData("StoredInSlotUsedInUsingBeforeTheStore")]
    // Round 7: a return before the store leaves on a path that never reaches it.
    [InlineData("StoredInLocalReturnedEarlyBeforeTheStore")]
    [InlineData("StoredInLocalReturnedEarlyThroughAliasBeforeTheStore")]
    // Round 7: the hand-off is of an object the store does not always see.
    [InlineData("StoredInHolderCreatedOnOneBranchStoredOnTheOther")]
    [InlineData("StoredInLocalStoredBeforeOnOnePath")]
    [InlineData("StoredInLocalStoredBeforeOnlyInALambda")]
    [InlineData("StoredInLocalStoredBeforeAsAConditionalOperand")]
    [InlineData("StoredInHolderStoredBeforeALoopThatReplacesIt")]
    [InlineData("StoredInLocalCreatedInAConditionStoredOnOnePath")]
    // Not covered: the creation's statement also holds the store, so the hand-off between them is
    // not placed on every path, and the value is reported. This errs toward reporting.
    [InlineData("StoredInLocalCreatedInTheConditionThatHoldsTheStore")]
    // Round 8: the statement that holds the store can leave, or writes the holder after it.
    [InlineData("StoredInSlotInsideIfThatReturnsDisposedAfter")]
    [InlineData("StoredInSlotInsideTryReassignedThenDisposedInFinally")]
    [InlineData("StoredInSlotInsideIfDisposedInAnotherIf")]
    [InlineData("StoredInSlotInALambdaDisposedAfter")]
    // Round 8: the hand-off before the store is to a local that leaves, or is not on every path.
    [InlineData("StoredInHolderHandedToLocalReturnedEarly")]
    [InlineData("StoredInHolderHandedToLocalDisposedBeforeTheStore")]
    [InlineData("StoredInHolderHandedToInitializedObjectDisposedBeforeTheStore")]
    [InlineData("StoredInLocalHandedOnByNullConditionalAssignment")]
    [InlineData("StoredInLocalHandedOnInShortCircuitCondition")]
    [InlineData("StoredInLocalHandedOnSkippedByGoto")]
    // Round 8: the store sees another object than the one handed on.
    [InlineData("StoredInLocalRecreatedInTheStore")]
    [InlineData("StoredInDeferredLambdaAfterReassignment")]
    [InlineData("StoredInLocalHandedOnThroughUserConversion")]
    public void StoredInAHolderHandedOnOnlyBeforeTheStore_IsKept(string method)
    {
        // Only `s` is asserted: the holder itself may be released, handed on or kept.
        var s = Assert.Single(HitsIn(method), h => string.Equals(h.Snippet, "s = new MemoryStream()", StringComparison.Ordinal));

        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, s.Pattern);
        Assert.Equal(DisposableMisuseSeverity.Warning, s.Severity);
    }

    [Theory]
    [InlineData("WrapperWrappedInItselfThenDisposed")]
    [InlineData("WrapperConditionallyWrappedInItselfThenUsing")]
    public void WrapperWrappedInItself_BothAreTransferred(string method)
    {
        // `h = new Wrap(h)` hands the first wrapper to the second, and whichever h holds is
        // disposed, so `s` is handed on, and so is the first value of `h`.
        var hits = HitsIn(method);

        Assert.Equal(2, hits.Count);
        Assert.All(hits, h => Assert.Equal(DisposableMisusePattern.OwnershipTransferred, h.Pattern));
        Assert.Contains(hits, h => string.Equals(h.Snippet, "s = new MemoryStream()", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("InIf")]
    [InlineData("InElse")]
    [InlineData("InWhile")]
    [InlineData("InLock")]
    [InlineData("UnderLabel")]
    public void DisposalBesideAHandOffInOneStatement_DoesNotThrow(string method)
    {
        // The hand-off is in a catch filter and the disposal in the finally of the same try
        // statement, which is the only statement of an if, else, while, lock or label.
        var hit = Assert.Single(Analyze(NonBlockParentSource).Violations,
            v => string.Equals(v.ContainingMethod, $"Cases.{method}", StringComparison.Ordinal));

        Assert.Equal(DisposableMisusePattern.DisposableNotDisposed, hit.Pattern);
        Assert.Equal("s = new MemoryStream()", hit.Snippet);
    }

    private const string NonBlockParentSource = """
        using System;
        using System.IO;

        namespace Flow;

        public sealed class Holder : IDisposable
        {
            public Holder(Stream s) { S = s; }
            public Stream S { get; }
            public void Dispose() => S.Dispose();
        }

        public class Cases
        {
            private readonly object _gate = new();

            public void InIf(bool x)
            {
                var s = new MemoryStream();
                Holder? h = null;
                if (x)
                    try { s.WriteByte(1); }
                    catch (IOException) when ((h = new Holder(s)) != null) { }
                    finally { h?.Dispose(); }
            }

            public void InElse(bool x)
            {
                var s = new MemoryStream();
                Holder? h = null;
                if (x) { }
                else
                    try { s.WriteByte(1); }
                    catch (IOException) when ((h = new Holder(s)) != null) { }
                    finally { h?.Dispose(); }
            }

            public void InWhile(bool x)
            {
                var s = new MemoryStream();
                Holder? h = null;
                while (x)
                    try { s.WriteByte(1); x = false; }
                    catch (IOException) when ((h = new Holder(s)) != null) { }
                    finally { h?.Dispose(); }
            }

            public void InLock()
            {
                var s = new MemoryStream();
                Holder? h = null;
                lock (_gate)
                    try { s.WriteByte(1); }
                    catch (IOException) when ((h = new Holder(s)) != null) { }
                    finally { h?.Dispose(); }
            }

            public void UnderLabel()
            {
                var s = new MemoryStream();
                Holder? h = null;
                done:
                try { s.WriteByte(1); }
                catch (IOException) when ((h = new Holder(s)) != null) { }
                finally { h?.Dispose(); }
                if (s.Length == 0) goto done;
            }
        }
        """;

    private static List<DisposableMisuseViolation> HitsIn(string method)
        => Analysis.Value.Result.Violations
            .Where(v => string.Equals(v.ContainingMethod, $"Cases.{method}", StringComparison.Ordinal))
            .ToList();
}
