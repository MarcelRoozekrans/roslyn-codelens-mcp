using RoslynCodeLens.Tests.Fixtures;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 837: an explicit throw that a catch in the same method takes does not end the path, so a
/// value still held there and never released is lost. <see cref="MarkedDisposableCases"/> explains
/// the markers.
/// </summary>
public class FindDisposableMisuseCaughtThrowTests
{
    private const string Source = """
        using System;
        using System.IO;

        namespace CaughtThrows;

        public sealed class Wrap(Stream inner) : MemoryStream
        {
            public Stream Inner { get; } = inner;
        }

        public class Cases
        {
            private Stream? _f;

            private static bool Check() => DateTime.Now.Ticks % 2 == 0;
            private static void Log(Exception e) { }

            // ============ REPORTED ============

            public void Declared(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) { _f = s; return; }
                    throw new IOException();
                }
                catch (IOException) { }
            }

            public void Assigned()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw new IOException();
                }
                catch (IOException) { }
            }

            public void AssignedInFinally()
            {
                Stream? s = null;
                try
                {
                    try { throw new IOException(); }
                    finally
                    {
                        s = new MemoryStream(); // leak
                    }
                }
                catch (IOException) { }
            }

            public void AssignedInFinallyThroughOuterFinally()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        try { throw new IOException(); }
                        finally
                        {
                            s = new MemoryStream(); // leak
                        }
                    }
                    finally { Check(); }
                }
                catch (IOException) { }
            }

            public void ThroughFinallyThatDoesNotRelease()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new IOException();
                    }
                    finally { Check(); }
                }
                catch (IOException) { }
            }

            // The finally replaces the value, so the disposal in the catch is of another one.
            public void ReplacedInFinallyBeforeTheCatch(Stream other)
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new IOException();
                    }
                    finally { s = other; }
                }
                catch (IOException) { s.Dispose(); }
            }

            public void ThrowExpression(string? name)
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    name = name ?? throw new IOException();
                    s.Dispose();
                }
                catch (IOException) { }
            }

            public void RethrownIntoOuterCatch()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new IOException();
                    }
                    catch (IOException) { throw; }
                }
                catch (Exception) { }
            }

            public void AssignedInCatchThatRethrows()
            {
                Stream? s = null;
                try
                {
                    try { Check(); }
                    catch (IOException)
                    {
                        s = new MemoryStream(); // leak
                        throw;
                    }
                }
                catch (IOException) { }
            }

            // The rethrow is of the exception the outer catch took, not of the one inside it.
            public void RethrownAfterNestedCatch()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new IOException();
                    }
                    catch (Exception)
                    {
                        try { throw new InvalidOperationException(); }
                        catch (InvalidOperationException) { }
                        throw;
                    }
                }
                catch (IOException) { }
            }

            // The type of `e` says no more than that the first catch may take it.
            public void MayPassTheInnerCatch(Exception e)
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw e;
                    }
                    catch (IOException) { s!.Dispose(); }
                }
                catch (Exception) { }
            }

            public void ThrownInFinally()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                    }
                    finally { if (Check()) throw new IOException(); }
                    s.Dispose();
                }
                catch (IOException) { }
            }

            // The exception of the finally takes the place of the one that entered it.
            public void ThrownInFinallyEnteredByThrow()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    finally { throw new IOException(); }
                }
                catch (IOException) { }
                catch (InvalidOperationException) { s!.Dispose(); }
            }

            // Nothing here takes the first exception, but the one that replaces it is taken.
            public void UncaughtThrowReplacedInFinally()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    finally { if (Check()) throw new IOException(); }
                }
                catch (IOException) { }
            }

            public void ThrownAndCaughtInFinally()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                }
                finally
                {
                    try { if (Check()) throw new IOException(); s?.Dispose(); }
                    catch (IOException) { }
                }
            }

            public void ThrownInUsing(Stream other)
            {
                Stream? s = null;
                try
                {
                    using (other)
                    {
                        s = new MemoryStream(); // leak
                        throw new IOException();
                    }
                }
                catch (IOException) { }
            }

            public void RetriedInLoop()
            {
                while (Check())
                {
                    try
                    {
                        Stream s = new MemoryStream(); // leak
                        if (Check()) throw new IOException();
                        _f = s;
                        return;
                    }
                    catch (IOException) { }
                }
            }

            public void ThrownTypeParameter<T>(T e) where T : IOException
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw e;
                }
                catch (IOException) { }
            }

            public void NullThrownAndCaught()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw null!;
                }
                catch (NullReferenceException) { }
            }

            // The cast of a variable says what it is, unlike its declared type.
            public void CastVariableSurelyCaught(Exception e)
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw (IOException)e;
                    }
                    catch (IOException) { }
                }
                catch (Exception) { s!.Dispose(); }
            }

            public void CaughtTypeParameter<T>() where T : Exception
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw new IOException();
                }
                catch (T) { }
            }

            // A filter of another exception type does not take part.
            public void PastFilterOfOtherType()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw new IOException();
                }
                catch (ArgumentException) when (Check()) { }
                catch (IOException) { }
            }

            public void WrapperDisposedThenThrown()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // handed
                    var w = new Wrap(s);
                    w.Dispose();
                    throw new IOException();
                }
                catch (IOException) { }
            }

            // ============ NOT REPORTED ============

            public void DisposedInCatch(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) { _f = s; return; }
                    throw new IOException();
                }
                catch (IOException) { s.Dispose(); }
            }

            public void DisposedAfterTheTry()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    throw new IOException();
                }
                catch (IOException) { }
                s?.Dispose();
            }

            public void DisposedInFinallyOfTheSameTry()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    throw new IOException();
                }
                catch (IOException) { }
                finally { s?.Dispose(); }
            }

            public void DisposedInFinallyBeforeTheCatch()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream();
                        throw new IOException();
                    }
                    finally { s?.Dispose(); }
                }
                catch (IOException) { }
            }

            public void AssignedInFinallyDisposedInCatch()
            {
                Stream? s = null;
                try
                {
                    try { throw new IOException(); }
                    finally { s = new MemoryStream(); }
                }
                catch (IOException) { s!.Dispose(); }
            }

            public void AssignedInFinallyThrowLeaves()
            {
                Stream? s = null;
                try { throw new IOException(); }
                finally { s = new MemoryStream(); }
            }

            public void ThrowLeaves(bool k)
            {
                Stream s = new MemoryStream();
                if (k) throw new IOException();
                _f = s;
            }

            // A new object has exactly the created type, so a catch of a derived type or of
            // another type cannot take it.
            public void CreatedExceptionPastOtherCatches(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw new InvalidOperationException();
                    _f = s;
                }
                catch (ObjectDisposedException) { }
                catch (ArgumentException) { }
            }

            // The exact type stays known through a catch that logs and throws it again.
            public void RethrownPastOtherCatch(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new InvalidOperationException();
                        _f = s;
                    }
                    catch (Exception e) { Log(e); throw; }
                }
                catch (IOException) { }
            }

            // `throw null` throws a NullReferenceException.
            public void NullThrownPastOtherCatch()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    throw null!;
                }
                catch (IOException) { }
            }

            public void CastExceptionPastOtherCatch()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    throw (Exception)new IOException();
                }
                catch (ArgumentException) { }
            }

            public void ConstrainedTypeSurelyCaught<T>(T e) where T : IOException
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream();
                        throw e;
                    }
                    catch (IOException) { s!.Dispose(); }
                }
                catch (Exception) { }
            }

            // Whatever `e` is, the outer catch cannot take what the inner one of its type lets pass.
            public void SameTypeCaughtOutside(Exception e)
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream();
                        throw e;
                    }
                    catch (IOException) { s!.Dispose(); }
                }
                catch (FileNotFoundException) { }
            }

            // The inner catch took an IOException, so that is what it throws again, past the outer
            // catch. An ArgumentException gets there with the value still held.
            public void RethrownAsTheCaughtType(Exception e)
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream();
                        throw e;
                    }
                    catch (IOException) { s = null; throw; }
                }
                catch (ArgumentException) { s?.Dispose(); }
            }

            // What the innermost catch let pass is no IOException, also after the middle one threw
            // it again.
            public void RethrownPastTypeCaughtBefore(Exception e)
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        try
                        {
                            s = new MemoryStream();
                            throw e;
                        }
                        catch (IOException) { s!.Dispose(); }
                    }
                    catch (Exception) { throw; }
                }
                catch (IOException) { }
            }

            // The nested catch does not change what the catch around it throws again.
            public void RethrownPastOtherCatchAfterNestedCatch(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new InvalidOperationException();
                        _f = s;
                    }
                    catch (Exception)
                    {
                        try { throw new ArgumentException(); }
                        catch (ArgumentException) { }
                        throw;
                    }
                }
                catch (IOException) { }
            }

            // The catch before it takes every IOException, so this one throws something else.
            public void AssignedInCatchAfterCatchOfOuterType()
            {
                Stream? s = null;
                try
                {
                    try { Check(); }
                    catch (IOException) { }
                    catch (Exception) { s = new MemoryStream(); throw; }
                }
                catch (IOException) { }
            }

            public void ClearedThenRethrown(bool k)
            {
                Stream? s = new MemoryStream();
                try
                {
                    if (k) throw new IOException();
                    _f = s;
                }
                catch (IOException) { s = null; throw; }
            }

            public void DisposedThenRethrownIntoOuterCatch()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream();
                        throw new IOException();
                    }
                    catch { s?.Dispose(); throw; }
                }
                catch (IOException) { }
            }

            // Known limit: a filter runs before the catch, and what it does is not followed.
            public void CaughtWithFilter()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    throw new IOException();
                }
                catch (IOException) when (Check()) { }
            }

            public void StoredOrThrownFromHelper(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    Check();
                    _f = s;
                }
                catch (IOException) { }
            }
        }
        """;

    private static readonly MarkedDisposableCases Marked = new(Source);

    [Fact]
    public void SourceCompiles() => Assert.Empty(Marked.CompileErrors());

    public static TheoryData<string> CaseNames() => new(Marked.Names);

    [Theory]
    [MemberData(nameof(CaseNames))]
    public void ReportsExactlyTheMarkedLines(string method)
        => Assert.Equal(Marked.Expected(method), Marked.Actual(method));
}
