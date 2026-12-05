using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

public class HandOffPathsTests
{
    private const string Source = """
        using System;
        using System.IO;

        namespace Paths;

        public sealed class Holder(Stream inner) : IDisposable
        {
            public void Dispose() => inner.Dispose();
        }

        public sealed class Owner
        {
            private Stream? _f;
            private Stream? _g;
            private Holder? _h;
            private readonly object _gate = new();

            private static Stream Make() => new MemoryStream();
            private static Stream Other() => new MemoryStream();
            private static void Init(Stream s) { }

            private static Stream? _sf;

            private static readonly Action FieldInitializer = () => { var s = Make(); _sf = s; };

            private static Action PropertyInitializer { get; } = () => { var s = Make(); _sf = s; };

            public void NotNullPatternDispose()
            {
                var s = Make();
                if (s is not null) s.Dispose();
            }

            public void EmptyPropertyPatternDispose()
            {
                var s = Make();
                if (s is { }) s.Dispose();
            }

            public void TypePatternDispose()
            {
                var s = Make();
                if (s is MemoryStream _) s.Dispose();
            }

            public void StoreInFinally()
            {
                var s = Make();
                try { Init(s); }
                finally { _f = s; }
            }

            public void ThrowInFinallyBeforeStore(bool k)
            {
                var s = Make();
                try { Init(s); }
                finally
                {
                    if (k) throw new InvalidOperationException();
                    _f = s;
                }
            }

            public void StoreInNestedFinally()
            {
                var s = Make();
                try { Init(s); }
                finally
                {
                    try { Init(Other()); }
                    finally { _f = s; }
                }
            }

            public void FinallyClearsThenThrowsIntoFilteredCatch(bool k)
            {
                Stream? s = Make();
                try { Init(s); }
                finally
                {
                    try { s = null; throw new InvalidOperationException(); }
                    catch (InvalidOperationException) when (k) { }
                }

                _f = s;
            }

            public void FinallyClearsThenThrowsOutOfIt()
            {
                Stream? s = Make();
                try
                {
                    try { Init(s); }
                    finally { s = null; throw new InvalidOperationException(); }
                }
                catch (InvalidOperationException)
                {
                }

                _f = s;
            }

            public void StraightLineStore()
            {
                var s = Make();
                _f = s;
            }

            public void ElselessIfStore(bool k)
            {
                var s = Make();
                if (k) _f = s;
            }

            public void StoreOnBothBranches(bool k)
            {
                var s = Make();
                if (k) _f = s; else _g = s;
            }

            public Stream? EarlyReturnThenDispose(bool k)
            {
                var s = Make();
                if (k) return s;
                s.Dispose();
                return null;
            }

            public Stream TryReturnCatchDisposeRethrow()
            {
                var s = Make();
                try { Init(s); return s; } catch { s.Dispose(); throw; }
            }

            public void ThrowOnSkippedPath(bool k)
            {
                var s = Make();
                if (!k) throw new InvalidOperationException();
                _f = s;
            }

            public void NullConditionalDisposeInFinally(bool k)
            {
                Stream? s = Make();
                try { if (k) { _f = s; s = null; } } finally { s?.Dispose(); }
            }

            public void NullGuardedDisposeOnOtherPath(bool k)
            {
                var s = Make();
                if (k) _f = s; else if (s != null) s.Dispose();
            }

            public void NullGuardedAliasDisposeOnOtherPath(bool k)
            {
                var s = Make();
                var t = s;
                if (k) _f = t; else if (t != null) t.Dispose();
            }

            public void StoreInsideLockBody()
            {
                var s = Make();
                lock (_gate) { _f = s; }
            }

            public void StoreInLoopBodyThatMaySkip(bool k)
            {
                var s = Make();
                while (k) { _f = s; k = false; }
            }

            public void DeclaredInLoop(bool k)
            {
                while (k) { var s = Make(); if (k) continue; _f = s; }
            }

            public void ReleasedByItsOwnWrite()
            {
                var s = Make();
                s = Keep(s);
                _f = s;
            }

            private static Stream Keep(Stream s) => s;

            public Stream WriteBeforeRelease(bool k)
            {
                var s = Make();
                if (k) return s;
                s = Other();
                return s;
            }

            public void WrapperOnly()
            {
                var s = Make();
                _h = new Holder(s);
            }

            public void WrapperOnOneBranchReleaseOnOther(bool k)
            {
                var s = Make();
                if (k) _h = new Holder(s); else s.Dispose();
            }

            public void WrapperThenFullRelease()
            {
                var s = Make();
                var h = new Holder(s);
                s.Dispose();
            }

            public void WriteInFinallyThenDispose(bool k)
            {
                Stream? s = Make();
                try { if (k) _f = s; } finally { s = null; }
                s?.Dispose();
            }

            public void ReleasingFinallyOnOneBranchWriteOnOther(bool k)
            {
                var s = Make();
                try { if (k) s = Other(); } finally { s.Dispose(); }
            }

            public void DeclaredInEndlessLoop(bool k)
            {
                for (;;) { var s = Make(); if (k) continue; _f = s; break; }
            }

            public void StoreInsideUsingBody()
            {
                var s = Make();
                using (var t = Make()) { _f = s; }
            }

            public void ConditionalStoreInsideUsingBody(bool k)
            {
                var s = Make();
                using (var t = Make()) { if (k) _f = s; }
            }

            public void StoreInsideForeachBody()
            {
                var s = Make();
                foreach (var c in "ab") { _f = s; }
            }

            public void WrapperInFinally()
            {
                var s = Make();
                try { Init(s); } finally { _h = new Holder(s); }
            }

            public void AssignedInsideCall()
            {
                Stream s;
                Init(s = Make());
                _f = s;
            }

            public Action LocalInLambdaStore()
            {
                Action a = () => { var s = Make(); _f = s; };
                return a;
            }

            public void LocalInLocalFunctionStore()
            {
                Inner();
                void Inner() { var s = Make(); _f = s; }
            }

            public void LocalInLocalFunctionConditionalStore(bool k)
            {
                Inner();
                void Inner() { var s = Make(); if (k) _f = s; }
            }

            public Action LocalInLambda(bool k)
            {
                Action a = () => { var s = Make(); if (k) _f = s; };
                return a;
            }

            public void DeclaredInFinallyWriteOrSkippedStore(bool k, bool j)
            {
                try { Init(Other()); }
                finally { var s = Make(); if (k) s = Other(); else if (j) _f = s; }
            }

            public void DeclaredInFinallySkippedStoreOrWrite(bool k, bool j)
            {
                try { Init(Other()); }
                finally { var s = Make(); if (!k) { if (j) _f = s; } else s = Other(); }
            }

            public void DeclaredInFinallyConditionalStore(bool k)
            {
                try { Init(Other()); }
                finally { var s = Make(); if (k) _f = s; }
            }

            public void DeclaredInFinallyStore()
            {
                try { Init(Other()); }
                finally { var s = Make(); _f = s; }
            }

            public void WriteThenThrow(bool k)
            {
                Stream? s = Make();
                if (k) { s = null; throw new InvalidOperationException(); }
                _f = s;
            }

            public void WriteThenCaughtThrow(bool k)
            {
                Stream? s = Make();
                if (k)
                {
                    try { s = null; throw new InvalidOperationException(); } catch (InvalidOperationException) { }
                    return;
                }

                _f = s;
            }

            public void ManyContainersClearedThenStore(bool[] c)
            {
                var s = Make();
                var items = new[] { s };
                if (c[0]) Array.Clear(items, 0, 1);
                if (c[1]) Array.Clear(items, 1, 1);
                if (c[2]) Array.Clear(items, 2, 1);
                if (c[3]) Array.Clear(items, 3, 1);
                if (c[4]) Array.Clear(items, 4, 1);
                if (c[5]) Array.Clear(items, 5, 1);
                if (c[6]) Array.Clear(items, 6, 1);
                if (c[7]) Array.Clear(items, 7, 1);
                if (c[8]) Array.Clear(items, 8, 1);
                if (c[9]) Array.Clear(items, 9, 1);
                if (c[10]) Array.Clear(items, 10, 1);
                if (c[11]) Array.Clear(items, 11, 1);
                _f = s;
            }

            public void ManyContainersClearedThenStoreOrReturn(bool[] c, bool k)
            {
                var s = Make();
                var items = new[] { s };
                if (c[0]) Array.Clear(items, 0, 1);
                if (c[1]) Array.Clear(items, 1, 1);
                if (c[2]) Array.Clear(items, 2, 1);
                if (c[3]) Array.Clear(items, 3, 1);
                if (c[4]) Array.Clear(items, 4, 1);
                if (c[5]) Array.Clear(items, 5, 1);
                if (c[6]) Array.Clear(items, 6, 1);
                if (c[7]) Array.Clear(items, 7, 1);
                if (c[8]) Array.Clear(items, 8, 1);
                if (c[9]) Array.Clear(items, 9, 1);
                if (c[10]) Array.Clear(items, 10, 1);
                if (c[11]) Array.Clear(items, 11, 1);
                if (k) return;
                _f = s;
            }

            public void ContainerClearedThenOwnOrContainerStore(bool k)
            {
                var s = Make();
                var items = new[] { s };
                Array.Clear(items);
                if (k) _f = s; else _g = items[0];
            }

            public void WriteNullThenNullTestedThrow(bool k)
            {
                Stream? s = Make();
                if (k) { _f = s; return; }
                s = null;
                if (s is null) throw new InvalidOperationException();
            }

            public void WriteNullThenOtherThenNullTestedThrow(bool k)
            {
                Stream? s = Make();
                if (k) { _f = s; return; }
                s = null;
                s = Other();
                if (s is null) throw new InvalidOperationException();
            }

            public void CaughtThrowAfterWriteOrSkippedStore(bool k, bool j)
            {
                Stream? s = Make();
                if (k)
                {
                    try { s = null; throw new InvalidOperationException(); } catch (InvalidOperationException) { }
                }
                else if (j)
                {
                    _f = s;
                }
            }

            public void SkippedStoreOrCaughtThrowAfterWrite(bool k, bool j)
            {
                Stream? s = Make();
                if (!k)
                {
                    if (j) _f = s;
                }
                else
                {
                    try { s = null; throw new InvalidOperationException(); } catch (InvalidOperationException) { }
                }
            }

            public void WriteThenNullTestedThrow(bool k)
            {
                Stream? s = Make();
                if (k) { _f = s; return; }
                s = null;
                if (s != null) throw new InvalidOperationException();
            }
        }

        public sealed class Built
        {
            private Stream? _f;

            public Built()
            {
                var s = new MemoryStream();
                _f = s;
            }
        }

        public sealed class Finalized
        {
            private static Stream? _f;

            ~Finalized()
            {
                var s = new MemoryStream();
                _f = s;
            }
        }
        """;

    private static readonly Lazy<(Compilation Compilation, SyntaxTree Tree)> Compiled = new(() =>
    {
        var loaded = RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Paths.cs", Source)).Loaded;
        var compilation = loaded.Compilations.Values.Single();
        return (compilation, compilation.SyntaxTrees.Single());
    });

    [Fact]
    public void SourceCompiles()
        => Assert.Empty(Compiled.Value.Compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));

    [Fact]
    public void StraightLineStore_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("StraightLineStore", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void ElselessIfStore_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("ElselessIfStore", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void StoreOnBothBranches_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("StoreOnBothBranches",
            ("_f = s", PathMarkKind.FullRelease), ("_g = s", PathMarkKind.FullRelease)));

    [Fact]
    public void EarlyReturnThenDispose_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("EarlyReturnThenDispose",
            ("return s;", PathMarkKind.FullRelease), ("s.Dispose()", PathMarkKind.FullRelease)));

    [Fact]
    public void TryReturnCatchDisposeRethrow_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("TryReturnCatchDisposeRethrow",
            ("return s;", PathMarkKind.FullRelease), ("s.Dispose()", PathMarkKind.FullRelease)));

    [Fact]
    public void ThrowOnSkippedPath_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("ThrowOnSkippedPath", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void NullConditionalDisposeInFinally_AfterConditionalStore_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("NullConditionalDisposeInFinally",
            ("_f = s", PathMarkKind.FullRelease), ("s = null", PathMarkKind.Write), ("s?.Dispose()", PathMarkKind.FullRelease)));

    [Fact]
    public void NullGuardedDisposeOnOtherPath_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("NullGuardedDisposeOnOtherPath",
            ("_f = s", PathMarkKind.FullRelease), ("s.Dispose()", PathMarkKind.FullRelease)));

    // A null test of an alias is a null test of the value only when the alias is named as one.
    [Fact]
    public void NullGuardedAliasDispose_WithoutTheAlias_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, AliasOutcome("NullGuardedAliasDisposeOnOtherPath", aliased: false));

    [Fact]
    public void NullGuardedAliasDispose_WithTheAlias_IsReleased()
        => Assert.Equal(PathOutcome.Released, AliasOutcome("NullGuardedAliasDisposeOnOtherPath", aliased: true));

    [Fact]
    public void StoreInsideLockBody_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("StoreInsideLockBody", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void StoreInLoopBodyThatMaySkip_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("StoreInLoopBodyThatMaySkip", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void DeclaredInLoop_ReachedAgainWithoutRelease_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("DeclaredInLoop", ("_f = s", PathMarkKind.FullRelease)));

    // The write takes effect when its right-hand side has run, so the read in `Keep(s)` comes
    // first, although both map to the same operation and the write starts earlier.
    [Fact]
    public void ReleaseInsideTheWriteOfTheLocal_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("ReleasedByItsOwnWrite",
            ("s = Keep(s)", PathMarkKind.Write), ("Keep(s)", PathMarkKind.FullRelease)));

    [Fact]
    public void WriteBeforeRelease_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("WriteBeforeRelease",
            ("return s;", PathMarkKind.FullRelease), ("s = Other()", PathMarkKind.Write)));

    [Fact]
    public void WrapperOnly_IsTransferred()
        => Assert.Equal(PathOutcome.Transferred, Outcome("WrapperOnly", ("new Holder(s)", PathMarkKind.WrapperHandOff)));

    [Fact]
    public void WrapperOnOneBranchReleaseOnOther_IsTransferred()
        => Assert.Equal(PathOutcome.Transferred, Outcome("WrapperOnOneBranchReleaseOnOther",
            ("new Holder(s)", PathMarkKind.WrapperHandOff), ("s.Dispose()", PathMarkKind.FullRelease)));

    [Fact]
    public void WrapperThenFullRelease_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("WrapperThenFullRelease",
            ("new Holder(s)", PathMarkKind.WrapperHandOff), ("s.Dispose()", PathMarkKind.FullRelease)));

    [Fact]
    public void LocalInLambda_ConditionalStore_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("LocalInLambda", ("_f = s", PathMarkKind.FullRelease)));

    // The write in the finally replaces the value on the path that skipped the store, so the
    // later disposal releases the new value, not the old one.
    [Fact]
    public void WriteInFinally_BeforeLaterDispose_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("WriteInFinallyThenDispose",
            ("_f = s", PathMarkKind.FullRelease), ("s = null", PathMarkKind.Write), ("s?.Dispose()", PathMarkKind.FullRelease)));

    // The condition block has two branches: one leaves the try through the releasing finally,
    // the other goes on to the write. The released branch must not end the other one.
    [Fact]
    public void ReleasingFinallyOnOneBranch_DoesNotEndTheOther_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("ReleasingFinallyOnOneBranchWriteOnOther",
            ("s = Other()", PathMarkKind.Write), ("s.Dispose()", PathMarkKind.FullRelease)));

    // Only the back edge can reach the declaration again here: `for (;;)` has no condition, so
    // no false edge, and the other path stores the value and leaves. `while (true)` would not do:
    // the graph keeps its condition and a false edge to the exit, which leaks on its own.
    [Fact]
    public void DeclaredInEndlessLoop_ReachedAgainWithoutRelease_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("DeclaredInEndlessLoop", ("_f = s", PathMarkKind.FullRelease)));

    // A constructor without `: base(...)` starts with an implicit base call whose syntax is the
    // whole constructor; nothing may map to it.
    [Fact]
    public void StoreInConstructor_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome(".ctor Built", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void StoreInFinalizer_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("~Finalized", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void StoreInsideUsingBody_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("StoreInsideUsingBody", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void ConditionalStoreInsideUsingBody_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("ConditionalStoreInsideUsingBody", ("_f = s", PathMarkKind.FullRelease)));

    // MoveNext can be false on the first call, and that exit leaks.
    [Fact]
    public void StoreInsideForeachBody_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("StoreInsideForeachBody", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void WrapperInFinally_IsTransferred()
        => Assert.Equal(PathOutcome.Transferred, Outcome("WrapperInFinally", ("new Holder(s)", PathMarkKind.WrapperHandOff)));

    [Fact]
    public void LocalInLambda_Store_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("LocalInLambdaStore", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void LocalInLocalFunction_Store_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("LocalInLocalFunctionStore", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void LocalInLocalFunction_ConditionalStore_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("LocalInLocalFunctionConditionalStore", ("_f = s", PathMarkKind.FullRelease)));

    // The verdict must not depend on which path end the search reaches first: these two put
    // the write and the skipped store in opposite branch order.
    [Theory]
    [InlineData("DeclaredInFinallyWriteOrSkippedStore")]
    [InlineData("DeclaredInFinallySkippedStoreOrWrite")]
    public void DeclaredInFinally_WriteOnOneBranch_IsLeakedInEitherOrder(string method)
        => Assert.Equal(PathOutcome.Leaked, Outcome(method, ("s = Other()", PathMarkKind.Write), ("_f = s", PathMarkKind.FullRelease)));

    // The normal end of the finally that declares the local leaves the local's scope.
    [Fact]
    public void DeclaredInFinally_ConditionalStore_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("DeclaredInFinallyConditionalStore", ("_f = s", PathMarkKind.FullRelease)));

    [Fact]
    public void DeclaredInFinally_Store_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("DeclaredInFinallyStore", ("_f = s", PathMarkKind.FullRelease)));

    // A path that writes the local and then throws is an exception path, not a leak.
    [Fact]
    public void WriteThenThrow_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("WriteThenThrow",
            ("s = null", PathMarkKind.Write), ("_f = s", PathMarkKind.FullRelease)));

    // A throw the method catches does not end the path: it goes on in the catch, which here
    // completes normally without the value.
    [Fact]
    public void WriteThenCaughtThrow_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("WriteThenCaughtThrow",
            ("s = null", PathMarkKind.Write), ("_f = s", PathMarkKind.FullRelease)));

    // The verdict must not depend on the order: one branch writes and throws into a catch that
    // completes, the other skips the store.
    [Theory]
    [InlineData("CaughtThrowAfterWriteOrSkippedStore")]
    [InlineData("SkippedStoreOrCaughtThrowAfterWrite")]
    public void CaughtThrowAfterWrite_AndSkippedStore_IsLeakedInEitherOrder(string method)
        => Assert.Equal(PathOutcome.Leaked, Outcome(method, ("s = null", PathMarkKind.Write), ("_f = s", PathMarkKind.FullRelease)));

    // A drop stops only the marks of its own group: the container's store after the clear no
    // longer releases the value, while the local's own store still does.
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DropStopsOnlyItsGroup(bool dropped)
    {
        var expected = dropped ? PathOutcome.Leaked : PathOutcome.Released;
        var (model, declarator, local) = Declaration("ContainerClearedThenOwnOrContainerStore");
        var body = Method("ContainerClearedThenOwnOrContainerStore");
        var marks = new List<PathMark>
        {
            new(Node(body, "_f = s"), PathMarkKind.FullRelease),
            new(Node(body, "_g = items[0]"), PathMarkKind.FullRelease, Groups: 1),
        };
        if (dropped)
            marks.Add(new PathMark(Node(body, "Array.Clear(items)"), PathMarkKind.Drop, Groups: 1));

        Assert.Equal(expected, new HandOffPaths(model).WorstPath(local, declarator, marks));
    }

    // Each independent drop group doubles the states a join can reach: twelve give 4096 masks
    // before the store. A search that runs out of budget gives up with null, the answer for a
    // path it cannot model, so the caller keeps its own answer.
    [Fact]
    public void ManyDropGroups_WithinBudget_IsReleased()
        => Assert.Equal(PathOutcome.Released, ManyDropsOutcome("ManyContainersClearedThenStore", HandOffPaths.DefaultBudget));

    [Fact]
    public void ManyDropGroups_OverBudget_IsNull()
        => Assert.Null(ManyDropsOutcome("ManyContainersClearedThenStore", 1000));

    // A leak the search proves before it runs out still counts.
    [Theory]
    [InlineData(HandOffPaths.DefaultBudget)]
    [InlineData(1000)]
    public void ManyDropGroups_LeakProvenWithinBudget_IsLeaked(int budget)
        => Assert.Equal(PathOutcome.Leaked, ManyDropsOutcome("ManyContainersClearedThenStoreOrReturn", budget));

    private static PathOutcome? ManyDropsOutcome(string method, int budget)
    {
        var (model, declarator, local) = Declaration(method);
        var body = Method(method);
        var marks = new List<PathMark> { new(Node(body, "_f = s"), PathMarkKind.FullRelease) };
        for (var i = 0; i < 12; i++)
            marks.Add(new PathMark(Node(body, $"Array.Clear(items, {i}, 1)"), PathMarkKind.Drop, Groups: 1UL << i));

        return new HandOffPaths(model, budget).WorstPath(local, declarator, marks);
    }

    // `s is not null` and `s is { }` are null tests: the edge where the local is null holds
    // nothing, so it needs no release.
    [Theory]
    [InlineData("NotNullPatternDispose")]
    [InlineData("EmptyPropertyPatternDispose")]
    public void NullTestPattern_GuardedDispose_IsReleased(string method)
        => Assert.Equal(PathOutcome.Released, Outcome(method, ("s.Dispose()", PathMarkKind.FullRelease)));

    // A declaration pattern is not a null test, so the edge where it fails is followed and
    // loses the value.
    [Fact]
    public void TypePattern_GuardedDispose_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("TypePatternDispose", ("s.Dispose()", PathMarkKind.FullRelease)));

    [Fact]
    public void StoreInFinally_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("StoreInFinally", ("_f = s", PathMarkKind.FullRelease)));

    // The budget runs out in the walk through the finally, which then gives the search no answer.
    [Fact]
    public void StoreInFinally_BudgetSpentInFinally_IsNull()
    {
        var (model, declarator, local) = Declaration("StoreInFinally");
        var marks = new List<PathMark> { new(Node(Method("StoreInFinally"), "_f = s"), PathMarkKind.FullRelease) };

        Assert.Null(new HandOffPaths(model, budget: 2).WorstPath(local, declarator, marks));
    }

    // A throw in the finally while the local still holds the value is an exception path, which
    // the search does not follow; the other path stores.
    [Fact]
    public void ThrowInFinallyBeforeStore_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("ThrowInFinallyBeforeStore", ("_f = s", PathMarkKind.FullRelease)));

    // The release in a finally nested in a finally ends the path through the outer one.
    [Fact]
    public void StoreInNestedFinally_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("StoreInNestedFinally", ("_f = s", PathMarkKind.FullRelease)));

    // A throw after a write in a finally, into a try whose catch has a filter, is not modelled.
    [Fact]
    public void FinallyThrowAfterWriteIntoFilteredCatch_IsNull()
        => Assert.Null(Outcome("FinallyClearsThenThrowsIntoFilteredCatch", ("s = null", PathMarkKind.Write), ("_f = s", PathMarkKind.FullRelease)));

    // A throw after a write in a finally that a catch outside the finally takes has already
    // dropped the value.
    [Fact]
    public void FinallyThrowAfterWriteOutOfTheFinally_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("FinallyClearsThenThrowsOutOfIt", ("s = null", PathMarkKind.Write), ("_f = s", PathMarkKind.FullRelease)));

    // A local in a lambda that initializes a field or property gets its graph from the
    // initializer's graph.
    [Theory]
    [InlineData("FieldInitializer")]
    [InlineData("PropertyInitializer")]
    public void LocalInInitializerLambda_Store_IsReleased(string member)
    {
        var model = Compiled.Value.Compilation.GetSemanticModel(Compiled.Value.Tree);
        var declaration = Compiled.Value.Tree.GetRoot().DescendantNodes().OfType<MemberDeclarationSyntax>()
            .Single(m => m switch
            {
                FieldDeclarationSyntax field => field.Declaration.Variables.Any(v => string.Equals(v.Identifier.Text, member, StringComparison.Ordinal)),
                PropertyDeclarationSyntax property => string.Equals(property.Identifier.Text, member, StringComparison.Ordinal),
                _ => false,
            });
        var declarator = declaration.DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(d => string.Equals(d.Identifier.Text, "s", StringComparison.Ordinal));
        var local = (ILocalSymbol)model.GetDeclaredSymbol(declarator)!;

        Assert.Equal(PathOutcome.Released, new HandOffPaths(model).WorstPath(local, declarator, [new PathMark(Node(declaration, "_sf = s"), PathMarkKind.FullRelease)]));
    }

    // After `s = null` the local is known to be null, so the null test takes the throw.
    [Fact]
    public void WriteNullThenNullTestedThrow_IsReleased()
        => Assert.Equal(PathOutcome.Released, Outcome("WriteNullThenNullTestedThrow",
            ("_f = s", PathMarkKind.FullRelease), ("s = null", PathMarkKind.Write)));

    // A later write of another value ends what was known of the null.
    [Fact]
    public void WriteNullThenOtherThenNullTestedThrow_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("WriteNullThenOtherThenNullTestedThrow",
            ("_f = s", PathMarkKind.FullRelease), ("s = null", PathMarkKind.Write), ("s = Other()", PathMarkKind.Write)));

    // After the write, a null test of the local tests the new value, so the edge where it is
    // null is still followed.
    [Fact]
    public void WriteThenNullTestedThrow_IsLeaked()
        => Assert.Equal(PathOutcome.Leaked, Outcome("WriteThenNullTestedThrow",
            ("_f = s", PathMarkKind.FullRelease), ("s = null", PathMarkKind.Write)));

    // The mark is the call that holds the origin's assignment, so both map to one operation and
    // the mark cannot be ordered after the origin.
    [Fact]
    public void MarkAtTheOriginsOperation_IsNull()
    {
        var model = Compiled.Value.Compilation.GetSemanticModel(Compiled.Value.Tree);
        var body = Method("AssignedInsideCall");
        var start = body.DescendantNodes().OfType<AssignmentExpressionSyntax>().First();
        var local = (ILocalSymbol)model.GetSymbolInfo(start.Left).Symbol!;

        Assert.Null(new HandOffPaths(model).WorstPath(local, start, [new PathMark(Node(body, "Init(s = Make())"), PathMarkKind.FullRelease)]));
    }

    [Fact]
    public void UnmappableMark_IsNull()
    {
        var (model, declarator, local) = Declaration("ElselessIfStore");
        var elsewhere = Node(Method("StraightLineStore"), "_f = s");

        Assert.Null(new HandOffPaths(model).WorstPath(local, declarator, [new PathMark(elsewhere, PathMarkKind.FullRelease)]));
    }

    // The worst outcome for the method's first declarator of `s`, with each mark at the smallest
    // node of the method whose text is the mark's text, the first one when several match.
    private static PathOutcome? Outcome(string method, params (string Text, PathMarkKind Kind)[] marks)
    {
        var (model, declarator, local) = Declaration(method);
        var body = Method(method);
        var pathMarks = marks.Select(m => new PathMark(Node(body, m.Text), m.Kind)).ToList();
        return new HandOffPaths(model).WorstPath(local, declarator, pathMarks);
    }

    // The outcome for `s` with the store and the disposal of its alias `t` as full releases,
    // and `t` named as an alias of `s` or not.
    private static PathOutcome? AliasOutcome(string method, bool aliased)
    {
        var (model, declarator, local) = Declaration(method);
        var body = Method(method);
        var alias = body.DescendantNodes().OfType<VariableDeclaratorSyntax>().Single(d => string.Equals(d.Identifier.Text, "t", StringComparison.Ordinal));
        var marks = new List<PathMark>
        {
            new(Node(body, "_f = t"), PathMarkKind.FullRelease),
            new(Node(body, "t.Dispose()"), PathMarkKind.FullRelease),
        };
        return new HandOffPaths(model).WorstPath(
            local, declarator, marks, aliased ? [(ILocalSymbol)model.GetDeclaredSymbol(alias)!] : null);
    }

    private static (SemanticModel Model, VariableDeclaratorSyntax Declarator, ILocalSymbol Local) Declaration(string method)
    {
        var model = Compiled.Value.Compilation.GetSemanticModel(Compiled.Value.Tree);
        var declarator = Method(method).DescendantNodes().OfType<VariableDeclaratorSyntax>().First(d => string.Equals(d.Identifier.Text, "s", StringComparison.Ordinal));
        return (model, declarator, (ILocalSymbol)model.GetDeclaredSymbol(declarator)!);
    }

    // A method by name, a constructor as `.ctor Type` and a finalizer as `~Type`.
    private static BaseMethodDeclarationSyntax Method(string name)
        => Compiled.Value.Tree.GetRoot().DescendantNodes().OfType<BaseMethodDeclarationSyntax>().Single(m => string.Equals(Name(m), name, StringComparison.Ordinal));

    private static string Name(BaseMethodDeclarationSyntax method) => method switch
    {
        MethodDeclarationSyntax named => named.Identifier.Text,
        ConstructorDeclarationSyntax constructor => ".ctor " + constructor.Identifier.Text,
        DestructorDeclarationSyntax finalizer => "~" + finalizer.Identifier.Text,
        _ => "",
    };

    private static SyntaxNode Node(SyntaxNode within, string text)
        => within.DescendantNodes()
            .Where(n => string.Equals(n.ToString(), text, StringComparison.Ordinal))
            .OrderBy(n => n.Span.Length)
            .ThenBy(n => n.SpanStart)
            .First();
}
