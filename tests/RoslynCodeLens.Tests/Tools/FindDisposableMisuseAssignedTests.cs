using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tools;
using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 740: a value the method creates and assigns to an existing local is judged on its own and
/// reported at the assignment. In <see cref="Source"/> a line ending in <c>// leak</c> must be
/// reported as not disposed, one ending in <c>// leak twice</c> for two values, and one ending in
/// <c>// handed</c> as transferred; every other line of a case must not be reported.
/// </summary>
public class FindDisposableMisuseAssignedTests
{
    private const string Source = """
        using System;
        using System.Collections.Generic;
        using System.IO;
        using System.Security.Cryptography;
        using System.Security.Cryptography.X509Certificates;
        using System.Threading.Tasks;

        namespace Assigned;

        public sealed class Wrap(Stream inner) : MemoryStream
        {
            public Stream Inner { get; } = inner;
        }

        public sealed class Builder : IDisposable
        {
            public Builder With(int n) => this;
            public Builder Copy() => new Builder();
            public void Dispose() { }
        }

        public class OpenBuilder : IDisposable
        {
            public virtual OpenBuilder With(int n) => this;
            public void Dispose() { }
        }

        public sealed class ClosedBuilder : OpenBuilder
        {
            public override ClosedBuilder With(int n) => this;
        }

        public class DerivedBuilder : OpenBuilder
        {
            public override OpenBuilder With(int n) => n > 0 ? new DerivedBuilder() : this;
        }

        public static class BuilderExtensions
        {
            public static Builder Named(this Builder value) => value;

            public static Builder Replaced(this Builder value)
            {
                value = new Builder();
                return value;
            }

            public static Builder ReplacedByRef(this Builder value)
            {
                Renew(ref value);
                return value;
            }

            public static Builder ReplacedThroughAlias(this Builder value)
            {
                ref var alias = ref value;
                alias = new Builder();
                return value;
            }

            public static Builder ReplacedInLambda(this Builder value)
            {
                Action renew = () => value = new Builder();
                renew();
                return value;
            }

            public static Builder ReplacedInTuple(this Builder value)
            {
                int n;
                (value, n) = (new Builder(), 1);
                return value;
            }

            private static void Renew(ref Builder value) => value = new Builder();
        }

        public class Cases : OpenBuilder
        {
            private Stream? _stream;
            private Action? _act;
            private (Stream, Stream) _pair;
            private Stream[]? _items;
            private Stream _slot = Stream.Null;

            private static Stream? Next() => null;
            private static bool Check(Stream s) => s.CanRead;
            private static Task<Stream> OpenAsync() => Task.FromResult<Stream>(new MemoryStream());
            private static void Run(Action action) => action();
            private static (Stream, int) Pair() => (Stream.Null, 0);

            // ============ REPORTED ============

            public void ReplacedAfterStore()
            {
                var s = new MemoryStream();
                _stream = s;
                s = new MemoryStream(); // leak
            }

            public void DeclaredWithoutValue()
            {
                Stream s;
                s = new MemoryStream(); // leak
            }

            public void ReplacedByNextAssignment()
            {
                Stream s;
                s = new MemoryStream(); // leak
                s = new MemoryStream();
                s.Dispose();
            }

            public void OnlyTheLastPassLeaks(int n)
            {
                var s = new MemoryStream();
                do { _stream = s;
                    s = new MemoryStream(); // leak
                } while (--n > 0);
            }

            public void DisposedOnOneBranch(bool k)
            {
                Stream? s = null;
                s = new MemoryStream(); // leak
                if (k) s.Dispose();
            }

            public async Task Awaited()
            {
                Stream s;
                s = await OpenAsync(); // leak
                Check(s);
            }

            public void Deconstructed(int n)
            {
                Stream s, t;
                (s, t, n) = (new MemoryStream(), new MemoryStream(), n); // leak
                t.Dispose();
            }

            public void WrappedInItselfThenDropped()
            {
                Stream s = _slot;
                s = new Wrap(s); // leak
            }

            public void AssignedInLambdaNeverReleased()
            {
                Stream? s = null;
                Run(() =>
                {
                    s = new MemoryStream(); // leak
                });
                Check(s!);
            }

            public void AssignedToLocalOfLambda()
            {
                Run(() =>
                {
                    Stream s;
                    s = new MemoryStream(); // leak
                });
            }

            public void HandedToWrapper()
            {
                Stream s;
                s = new MemoryStream(); // handed
                _stream = new Wrap(s);
            }

            public void HandedToWrapperInPlace()
            {
                Stream s;
                _stream = new Wrap(
                    s = new MemoryStream()); // handed
            }

            public void CopyOfItselfLeaks()
            {
                var b = new Builder();
                b.Dispose();
                b = b.Copy(); // leak
            }

            public void ConditionLeavesValueOnOneBranch()
            {
                Stream? s;
                if ((s = Next()) != null) // leak
                {
                    if (Check(s)) s.Dispose();
                }
            }

            // The method group is bound to the first value, and the callback has already run.
            public void DelegatesMadeBeforeDoNotRelease()
            {
                Stream s = _slot;
                _act = s.Dispose;
                new List<int> { 1 }.ForEach(_ => s.Dispose());
                s = new MemoryStream(); // leak
            }

            public void ReplacedInEachPass(int n)
            {
                Stream? s = null;
                for (var i = 0; i < n; i++)
                    s = new MemoryStream(); // leak
                s?.Dispose();
            }

            // The alias releases the declared value on one branch only.
            public void DeclaredValueReachesDisposedAliasOnOneBranch(bool k)
            {
                Stream? h = null;
                var t = new MemoryStream(); // leak
                if (k) h = t;
                h?.Dispose();
            }

            // The finally never runs, so its alias releases nothing.
            public void DeclaredValueAliasedInDeadFinally(bool k)
            {
                Stream? h = null;
                var t = new MemoryStream(); // leak
                while (k)
                {
                    break;
                    try { Check(_slot); }
                    finally { h = t; }
                }
                while (k) h = t;
            }

            public void AssignedInFinallyThenReplaced()
            {
                Stream? s = null;
                try { Check(_slot); }
                finally
                {
                    s = new MemoryStream(); // leak
                }
                s = new MemoryStream();
                s.Dispose();
            }

            public void AssignedInFinallyOfEachPass(int n)
            {
                Stream? s = null;
                for (var i = 0; i < n; i++)
                {
                    try { Check(_slot); }
                    finally
                    {
                        s = new MemoryStream(); // leak
                    }
                }
                s?.Dispose();
            }

            public void AssignedInNestedFinallyThenDropped()
            {
                Stream? s;
                try { Check(_slot); }
                finally
                {
                    try { Check(_slot); }
                    finally
                    {
                        s = new MemoryStream(); // leak
                    }
                }
                Check(s);
            }

            public void DeclaredAndAssignedInFinally()
            {
                try { Check(_slot); }
                finally
                {
                    Stream s;
                    s = new MemoryStream(); // leak
                    Check(s);
                }
            }

            // Without the lambda nothing disposes the value.
            public void DisposedByLambdaMadeOnOneBranchBefore(bool keep)
            {
                Stream? s = null;
                if (keep) _act = () => s?.Dispose();
                s = new MemoryStream(); // leak
            }

            public void DisposedByLambdaMadeInOneArmBefore(bool keep)
            {
                Stream? s = null;
                _act = keep ? () => s?.Dispose() : null;
                s = new MemoryStream(); // leak
            }

            public void DisposedByLambdaMadeInSkippedLoopBefore(int n)
            {
                Stream? s = null;
                while (n-- > 0) _act = () => s?.Dispose();
                s = new MemoryStream(); // leak
            }

            public void AssignedInFinallyThatSkipsTheLambda(bool k)
            {
                Stream? s = null;
                try
                {
                    if (k) return;
                    _act = () => s?.Dispose();
                }
                finally
                {
                    s = new MemoryStream(); // leak
                }
            }

            public void AssignedInCatchBeforeTheLambda()
            {
                Stream? s = null;
                try
                {
                    Check(_slot);
                    if (_slot.CanRead) Check(_slot);
                    _act = () => s?.Dispose();
                }
                catch (IOException)
                {
                    s = new MemoryStream(); // leak
                }
            }

            // The task has read the local before it gets the value.
            public async Task DisposedByAwaitedTaskBefore()
            {
                Stream? s = null;
                await Task.Run(() => s?.Dispose());
                s = new MemoryStream(); // leak
            }

            public async Task DisposedByConfiguredAwaitedTaskBefore()
            {
                Stream? s = null;
                await Task.Run(() => s?.Dispose()).ConfigureAwait(false);
                s = new MemoryStream(); // leak
            }

            public void DisposedByWaitedTaskBefore()
            {
                Stream? s = null;
                Task.Run(() => s?.Dispose()).Wait();
                s = new MemoryStream(); // leak
            }

            public async Task DisposedByAwaitedParallelForEachBefore(int[] xs)
            {
                Stream? s = null;
                await Parallel.ForEachAsync(xs, async (_, _) => s?.Dispose());
                s = new MemoryStream(); // leak
            }

            // A library method that returns its receiver's type may create a new value.
            public void CopyOfGivenCertificateLeaks(X509Certificate2 given, RSA key)
            {
                X509Certificate2 c;
                c = given.CopyWithPrivateKey(key); // leak
                Check(_slot);
            }

            public void DeclaredCopyOfGivenCertificateLeaks(X509Certificate2 given, RSA key)
            {
                var c = given.CopyWithPrivateKey(key); // leak
                Check(_slot);
            }

            public void FluentCallOnNewValueLeaks()
            {
                Builder b;
                b = new Builder().With(1); // leak
                var d = new Builder().With(1); // leak
            }

            // Each element creates a value, and the second replaces the first.
            public void AssignedTwiceInOneDeconstruction()
            {
                Stream s;
                (s, s) = (new MemoryStream(), new MemoryStream()); // leak
                s.Dispose();
            }

            public void DeconstructionResultDropped()
            {
                Stream s, t;
                var kept = (s, t) = (new MemoryStream(), Stream.Null); // leak
            }

            // The tuple loses the first value before it is returned. Once an element is written, the
            // returned tuple proves nothing for the other one either, so both are reported.
            public (Stream, Stream) DeconstructionResultChangedThenReturned()
            {
                Stream s;
                var pair = (s, s) = (new MemoryStream(), new MemoryStream()); // leak twice
                pair.Item1 = null!;
                return pair;
            }

            public (Stream, Stream) DeconstructionResultChangedByDeconstructionThenReturned()
            {
                Stream s;
                int n, m;
                var pair = (s, s) = (new MemoryStream(), new MemoryStream()); // leak twice
                ((pair.Item1, n), m) = ((null!, 0), 0);
                return pair;
            }

            public void ArrayClearedByDeconstructionThenStored()
            {
                int n;
                var s = new MemoryStream(); // leak
                var items = new Stream[] { s };
                (items[0], n) = (null!, 0);
                _items = items;
            }

            public (Stream, Stream) DeconstructionResultCopiedChangedThenReturned()
            {
                Stream s;
                var pair = (s, s) = (new MemoryStream(), new MemoryStream()); // leak twice
                var copy = pair;
                copy.Item1 = null!;
                return copy;
            }

            public void FluentCallOnThisLeaks()
            {
                var b = this.With(1); // leak
            }

            // An override may return a new value.
            public void VirtualFluentCallLeaks(OpenBuilder given)
            {
                OpenBuilder b;
                b = given.With(1); // leak
                var d = given.With(1); // leak
            }

            public void ExtensionThatReplacesItsReceiverLeaks(Builder given)
            {
                var a = given.Replaced(); // leak
                var b = given.ReplacedByRef(); // leak
                var c = given.ReplacedThroughAlias(); // leak
                var d = given.ReplacedInLambda(); // leak
                var e = given.ReplacedInTuple(); // leak
            }

            // Check may throw before the lambda is made.
            public void AssignedInCatchAfterThrowBeforeTheLambda()
            {
                Stream? s = null;
                try
                {
                    Check(_slot);
                    _act = () => s?.Dispose();
                }
                catch (IOException)
                {
                    s = new MemoryStream(); // leak
                }
            }

            public void DisposedByBlockingTaskBefore()
            {
                Stream? s = null;
                Task.Run(() => s?.Dispose()).GetAwaiter().GetResult();
                s = new MemoryStream(); // leak
            }

            public async Task DisposedByAwaitedConvertedTaskBefore()
            {
                Stream? s = null;
                await (Task)Task.Run(() => { s?.Dispose(); return 1; });
                s = new MemoryStream(); // leak
            }

            public void WrappedThenDisposedByEarlierLambda()
            {
                Stream? s = null;
                _act = () => s?.Dispose();
                s = new MemoryStream(); // handed
                s = new Wrap(s);
            }

            public void AliasClearedByTheSameDeconstruction(int n)
            {
                Stream? s = null;
                Stream? t = null;
                while (n-- > 0)
                {
                    t = s;
                    (s, t) = (new MemoryStream(), null); // leak
                }
                s?.Dispose();
                t?.Dispose();
            }

            public void AssignedInFinallyBeforeAnotherFinally()
            {
                Stream? s = null;
                try { Check(_slot); }
                finally
                {
                    s = new MemoryStream(); // leak
                    try { Check(_slot); }
                    finally { Check(_slot); }
                }
            }

            // The lambda disposes the value of the last pass only.
            public void DisposedByEarlierLambdaButReplacedPerPass(int n)
            {
                Stream? s = null;
                _act = () => s?.Dispose();
                for (var i = 0; i < n; i++)
                    s = new MemoryStream(); // leak
            }

            public Stream WrappedThroughCoalescePerPass(int n)
            {
                Stream? s = null;
                for (var i = 0; i < n; i++)
                    s = new Wrap(s ?? _slot); // handed
                return s ?? _slot;
            }

            // ============ NOT REPORTED ============

            public void DisposedInFinally()
            {
                Stream? s = null;
                try { s = new MemoryStream(); Check(s); }
                finally { s?.Dispose(); }
            }

            public void NullGuardedDisposalInFinally()
            {
                Stream? s = null;
                try { s = new MemoryStream(); Check(s); }
                finally { if (s != null) s.Dispose(); }
            }

            public void AssignedInBranchDisposedAfter(bool k)
            {
                Stream? s = null;
                if (k) { s = new MemoryStream(); }
                s?.Dispose();
            }

            public Stream AssignedPerBranchReturned(bool k)
            {
                Stream s;
                if (k) s = new MemoryStream();
                else s = File.OpenRead("x");
                return s;
            }

            public void DisposedBeforeEachReplacement(int n)
            {
                Stream? s = null;
                for (var i = 0; i < n; i++) { s?.Dispose(); s = new MemoryStream(); }
                s?.Dispose();
            }

            public void ReadUntilNull()
            {
                Stream? s;
                while ((s = Next()) != null) { Check(s); s.Dispose(); }
            }

            public void TestedInCondition()
            {
                Stream? s;
                if ((s = Next()) is not null) s.Dispose();
            }

            public void NullOnLeftOfCondition()
            {
                Stream? s;
                if (null == (s = Next())) return;
                s.Dispose();
            }

            public void ResourceOfUsing()
            {
                Stream s;
                using (s = new MemoryStream()) Check(s);
            }

            public Stream ReturnedInPlace()
            {
                Stream s;
                return s = new MemoryStream();
            }

            public void StoredInPlace()
            {
                Stream s;
                _stream = s = new MemoryStream();
                Check(s);
            }

            public void NeverRuns()
            {
                Stream s;
                while (false) { s = new MemoryStream(); }
            }

            public void AssignedThroughRefLocalToField()
            {
                ref var slot = ref _slot;
                slot = new MemoryStream();
            }

            public void WrappedInItselfInTryDisposed()
            {
                Stream s = _slot;
                try { s = new Wrap(s); }
                finally { s.Dispose(); }
            }

            public void FluentCallCreatesNothing(Builder given)
            {
                var b = given;
                b = b.With(1);
            }

            public void AssignedInLambdaDisposedOutside()
            {
                Stream? s = null;
                Run(() => { s = new MemoryStream(); });
                s?.Dispose();
            }

            public void DisposedByLambdaStoredBefore()
            {
                Stream? s = null;
                _act = () => s?.Dispose();
                s = new MemoryStream();
            }

            public void DisposedByLambdaStoredBeforeOnBothBranches(bool k)
            {
                Stream? s = null;
                if (k) _act = () => s?.Dispose();
                else _act = () => s?.Dispose();
                s = new MemoryStream();
            }

            public void DisposedByLambdaStoredBeforeInTheSameBranch(bool k)
            {
                Stream? s = null;
                if (k)
                {
                    _act = () => s?.Dispose();
                    s = new MemoryStream();
                }
            }

            public void DisposedByLambdaStoredBeforeInFinally()
            {
                Stream? s = null;
                try { Check(_slot); }
                finally { _act = () => s?.Dispose(); }
                s = new MemoryStream();
            }

            public void DisposedByLambdaStoredBeforeTheTry()
            {
                Stream? s = null;
                _act = () => s?.Dispose();
                try { s = new MemoryStream(); }
                catch (IOException) { s = new MemoryStream(); }
                finally { Check(_slot); }
            }

            public void FluentCallOnGivenValue(Builder given, ClosedBuilder closed)
            {
                Builder b;
                b = given.With(1).With(2);
                var d = given.With(1);
                var e = given.Named();
                var f = closed.With(1);
            }

            // `base` runs no override.
            public void FluentCallOnBase()
            {
                var b = base.With(1);
                OpenBuilder c;
                c = base.With(1);
            }

            public void DeconstructionResultStored()
            {
                Stream s, t;
                _pair = (s, t) = (new MemoryStream(), new MemoryStream());
                _pair = (s, s) = (new MemoryStream(), new MemoryStream());
            }

            public (Stream, Stream) DeconstructionResultReturned()
            {
                Stream s, t;
                return (s, t) = (new MemoryStream(), new MemoryStream());
            }

            public void ArrayElementReadIntoTupleThenStored()
            {
                Stream first;
                int n;
                var s = new MemoryStream();
                var items = new Stream[] { s };
                (first, n) = (items[0], 0);
                _items = items;
            }

            public (Stream, Stream) DeconstructionResultReturnedThroughLocal()
            {
                Stream s, t;
                var pair = (s, t) = (new MemoryStream(), new MemoryStream());
                return pair;
            }

            // On the local itself the shape is enough.
            public void VirtualFluentCallOnItself(OpenBuilder given)
            {
                var b = given;
                b = b.With(1).With(2);
            }

            public void AssignedTwiceInDeadCode()
            {
                Stream s;
                while (false) { (s, s) = (new MemoryStream(), new MemoryStream()); }
            }

            public void DeconstructedFromCall()
            {
                Stream s;
                int n;
                (s, n) = Pair();
            }

            public void DisposedByLambdaStoredTwiceBefore()
            {
                Stream? s = null;
                _act = () => s?.Dispose();
                _act = () => s?.Dispose();
                s = new MemoryStream();
            }

            public void AssignedInCatchAfterTheLambda()
            {
                Stream? s = null;
                try
                {
                    _act = () => s?.Dispose();
                    Check(_slot);
                }
                catch (IOException) { s = new MemoryStream(); }
            }

            public void DisposedByRunningTaskBefore()
            {
                Stream? s = null;
                Task.Run(() => s?.Dispose());
                s = new MemoryStream();
            }

            public void DisposedByAsyncCallbackBefore()
            {
                Stream? s = null;
                Parallel.Invoke(async () => { await Task.Yield(); s?.Dispose(); });
                s = new MemoryStream();
            }

            public void AssignedInLambdaAndDisposedByEarlierLambda()
            {
                Stream? s = null;
                _act = () => s?.Dispose();
                Run(() => { s = new MemoryStream(); });
            }

            public void AssignedOutsideReplacedInLambda()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    Run(() => { s?.Dispose(); s = new MemoryStream(); });
                }
                finally { s?.Dispose(); }
            }

            public void AssignedInFinallyDisposedAfter()
            {
                Stream? s = null;
                try { Run(() => { }); }
                finally { s = new MemoryStream(); }
                s.Dispose();
            }

            public void AssignedInNestedFinallyDisposedAfter()
            {
                Stream? s;
                try { Check(_slot); }
                finally
                {
                    try { Check(_slot); }
                    finally { s = new MemoryStream(); }
                }
                s.Dispose();
            }

            public void AssignedInFinallyDisposedInOuterFinally(bool k)
            {
                Stream? s = null;
                try
                {
                    try { if (k) return; }
                    finally { s = new MemoryStream(); }
                }
                finally { s?.Dispose(); }
            }

            public void DisposedPerPassAndByEarlierLambda(int n)
            {
                Stream? s = null;
                _act = () => s?.Dispose();
                for (var i = 0; i < n; i++) { s?.Dispose(); s = new MemoryStream(); }
            }

            public Stream ReturnedByTheLambdaThatAssigns()
            {
                Stream? s = null;
                Func<Stream> open = () => { s = new MemoryStream(); return s; };
                return open();
            }

            public Func<Stream> ResultOfTheLambdaThatAssigns()
            {
                Stream? s = null;
                return () => s = new MemoryStream();
            }

            public Stream AssignedInLambdaReturnedOutside()
            {
                Stream? s = null;
                Run(() => { s = new MemoryStream(); });
                return s!;
            }

            public void Rotated(int n)
            {
                Stream? current = null;
                for (var i = 0; i < n; i++)
                {
                    var previous = current;
                    current = new MemoryStream();
                    previous?.Dispose();
                }
                current?.Dispose();
            }

            // Not judged: the value is created only when the local holds none.
            public void AssignedWhenNull(Stream? given)
            {
                var s = given;
                s ??= new MemoryStream();
            }

            public void ExistingValue(Stream given)
            {
                Stream s;
                s = given;
                s = _slot;
            }

            // The pass after wraps the value, and the outermost wrapper is returned.
            public Stream WrappedByLaterPass(int n)
            {
                Stream s = _slot;
                for (var i = 0; i < n; i++)
                    s = new Wrap(s); // handed
                return s;
            }

            public void WrappedByLaterPassDropped(int n)
            {
                Stream s = _slot;
                for (var i = 0; i < n; i++)
                    s = new Wrap(s); // leak
            }
        }
        """;

    private static readonly Lazy<(LoadedSolution Loaded, FindDisposableMisuseResult Result)> Analysis = new(() =>
    {
        var loaded = Load(Source);
        return (loaded, FindDisposableMisuseLogic.Execute(loaded, new SymbolResolver(loaded)));
    });

    // The framework closure of the test host holds xunit, which would make the project a test
    // project, and the tool skips those. Only the BCL is kept.
    private static LoadedSolution Load(string source)
    {
        var loaded = RenameTestWorkspace.Create(
            RenameTestWorkspaceOptions.FrameworkReferences, ("Assigned.cs", source)).Loaded;
        var project = loaded.Solution.Projects.Single();
        var bcl = project.MetadataReferences.Where(r =>
        {
            var name = Path.GetFileNameWithoutExtension(((PortableExecutableReference)r).FilePath!);
            return name.StartsWith("System", StringComparison.Ordinal) || name is "mscorlib" or "netstandard";
        });
        var solution = project.WithMetadataReferences(bcl).Solution;
        var compilations = new System.Collections.Concurrent.ConcurrentDictionary<ProjectId, Compilation>();
        compilations[project.Id] = solution.GetProject(project.Id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        return new LoadedSolution { Solution = solution, Compilations = compilations };
    }

    [Fact]
    public void SourceCompiles()
        => Assert.Empty(Analysis.Value.Loaded.Compilations.Values
            .SelectMany(c => c.GetDiagnostics())
            .Where(d => d.Severity == DiagnosticSeverity.Error)
            .Select(d => d.ToString()));

    public static TheoryData<string> CaseNames()
    {
        var names = new TheoryData<string>();
        foreach (var name in ExpectedByCase().Keys)
            names.Add(name);
        return names;
    }

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void ReportsExactlyTheMarkedLines(string method)
    {
        var actual = Analysis.Value.Result.Violations
            .Where(v => string.Equals(v.ContainingMethod, $"Cases.{method}", StringComparison.Ordinal))
            .OrderBy(v => v.Line)
            .Select(v => $"{v.Line}: {v.Pattern} {v.Severity}")
            .ToList();

        Assert.Equal(ExpectedByCase()[method], actual);
    }

    [Fact]
    public void Violation_ShowsTheAssignment()
    {
        var hit = Assert.Single(Analysis.Value.Result.Violations,
            v => string.Equals(v.ContainingMethod, "Cases.ReplacedAfterStore", StringComparison.Ordinal));

        Assert.Equal("s = new MemoryStream()", hit.Snippet);
    }

    // The marked lines of each public method of `Cases`, in source order.
    private static Dictionary<string, List<string>> ExpectedByCase()
    {
        var cases = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var lines = Source.Split('\n');
        List<string>? current = null;
        for (var i = Array.FindIndex(lines, l => l.Contains("class Cases", StringComparison.Ordinal)); i < lines.Length; i++)
        {
            var line = lines[i].TrimEnd();
            if (line.StartsWith("    public ", StringComparison.Ordinal))
                cases.Add(MethodNameIn(line), current = []);
            else if (line.EndsWith("// leak", StringComparison.Ordinal))
                current!.Add($"{i + 1}: DisposableNotDisposed Warning");
            else if (line.EndsWith("// leak twice", StringComparison.Ordinal))
                current!.AddRange(Enumerable.Repeat($"{i + 1}: DisposableNotDisposed Warning", 2));
            else if (line.EndsWith("// handed", StringComparison.Ordinal))
                current!.Add($"{i + 1}: OwnershipTransferred Info");
        }

        return cases;
    }

    // The word before the parameter list; a tuple return type has a parenthesis of its own.
    private static string MethodNameIn(string line)
    {
        var match = Regex.Match(line, @" \w+\(", RegexOptions.None, TimeSpan.FromSeconds(1));
        Assert.True(match.Success, $"No method name in: {line}");
        return match.Value.Trim(' ', '(');
    }
}
