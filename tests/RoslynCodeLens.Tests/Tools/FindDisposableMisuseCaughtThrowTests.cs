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

        public sealed class Renewer
        {
            public void Renew(ref Exception e) => e = new IOException();
        }

        public class CountedException : Exception
        {
            public static CountedException operator ++(CountedException e) => new LateException();
        }

        public sealed class LateException : CountedException { }

        public interface IMarker { }

        public class UnmarkedException : Exception { }

        public class CodedException<TCode> : Exception { }

        public class NumberedException : CodedException<int>, IComparable<int[]>
        {
            public int CompareTo(int[]? other) => 0;
        }

        public class ComparedException : Exception, IComparable<ComparedException>
        {
            public int CompareTo(ComparedException? other) => 0;
        }

        public sealed class MarkedException : Exception, IMarker { }

        public class Cases
        {
            private Stream? _f;

            private static bool Check() => DateTime.Now.Ticks % 2 == 0;
            private static void Log(Exception e) { }
            private static Exception Other() => new IOException();

            private static bool Replace(out Exception e) { e = Other(); return true; }
            private static void Renew(ref Exception e) => e = new IOException();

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

            // A local that is no catch variable, in the method and in a catch.
            public void LocalThrown()
            {
                Stream? s = null;
                var error = new IOException();
                try
                {
                    s = new MemoryStream(); // leak
                    throw error;
                }
                catch (IOException) { }
            }

            public void LocalThrownInCatch()
            {
                Stream? s = null;
                try
                {
                    try { Check(); }
                    catch (InvalidOperationException e2)
                    {
                        s = new MemoryStream(); // leak
                        var error = new IOException("", e2);
                        throw error;
                    }
                }
                catch (IOException) { }
            }

            // The object may be a T, or the conversion fails.
            public void TryCastToTypeParameterThrown<T>() where T : Exception
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw (new IOException() as T)!;
                }
                catch (IOException) { }
            }

            // The catch variable no longer holds what the catch took.
            public void ReplacedCatchVariableThrown()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    catch (Exception e2)
                    {
                        e2 = Other();
                        throw e2;
                    }
                }
                catch (IOException) { }
            }

            public void CatchVariableReplacedByRefThrown()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    catch (Exception e2)
                    {
                        Renew(ref e2);
                        throw e2;
                    }
                }
                catch (IOException) { }
            }

            public void CatchVariableReplacedInLambda()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    catch (Exception e2)
                    {
                        Action renew = () => e2 = Other(); renew();
                        throw e2;
                    }
                }
                catch (IOException) { }
            }

            public void CatchVariableReplacedInLocalFunction()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    catch (Exception e2)
                    {
                        Renew(); void Renew() => e2 = Other();
                        throw e2;
                    }
                }
                catch (IOException) { }
            }

            public void CatchVariableReplacedInTuple()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    catch (Exception e2)
                    {
                        int n; (e2, n) = (Other(), 1); Log(e2);
                        throw e2;
                    }
                }
                catch (IOException) { }
            }

            public void CatchVariableReplacedThroughAlias()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    catch (Exception e2)
                    {
                        ref var alias = ref e2; alias = Other();
                        throw e2;
                    }
                }
                catch (IOException) { }
            }

            public void CatchVariableReplacedByDynamicCall()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new InvalidOperationException();
                    }
                    catch (Exception e2)
                    {
                        dynamic renewer = new Renewer(); renewer.Renew(ref e2);
                        throw e2;
                    }
                }
                catch (IOException) { }
            }

            public void CatchVariableIncremented()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream(); // leak
                        throw new CountedException();
                    }
                    catch (CountedException e2) { e2++; throw e2; }
                }
                catch (LateException) { }
            }

            public void CatchVariableReplacedInFilter(bool k)
            {
                try
                {
                    try { Check(); }
                    catch (ArgumentException) { }
                    catch (Exception e2) when ((e2 = Other()) != null)
                    {
                        Stream s = new MemoryStream(); // leak
                        if (k) throw e2;
                        _f = s;
                    }
                }
                catch (ArgumentException) { }
            }

            public void CatchVariableReplacedThroughOutInFilter(bool k)
            {
                try
                {
                    try { Check(); }
                    catch (ArgumentException) { }
                    catch (Exception e2) when (Replace(out e2))
                    {
                        Stream s = new MemoryStream(); // leak
                        if (k) throw e2;
                        _f = s;
                    }
                }
                catch (ArgumentException) { }
            }

            // The filter declares the variable, so it is not what the catch took.
            public void FilterVariableThrown(Exception source)
            {
                Stream? s = null;
                try
                {
                    try { Check(); }
                    catch (ArgumentException) when (source is InvalidOperationException other)
                    {
                        s = new MemoryStream(); // leak
                        throw other;
                    }
                }
                catch (InvalidOperationException) { }
            }

            public void TryCastToInterfaceThrown()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw (Exception)(new MarkedException() as IMarker)!;
                }
                catch (MarkedException) { }
            }

            public void CatchVariableOfFilteredCatchThrown()
            {
                Stream? s = null;
                try
                {
                    try { Check(); }
                    catch (IOException e2) when (Check())
                    {
                        s = new MemoryStream(); // leak
                        throw e2;
                    }
                }
                catch (IOException) { }
            }

            public void TryCastThrown()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw (new FileNotFoundException() as IOException)!;
                }
                catch (IOException) { }
            }

            public void FailedTryCastCaught()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream(); // leak
                    throw (new IOException() as FileNotFoundException)!;
                }
                catch (NullReferenceException) { }
            }

            // The inner finally throws on one path only, so the return still gets past it.
            public void AssignedInFinallyAfterFinallyThatMayThrow()
            {
                Stream? s = null;
                try
                {
                    try { return; }
                    finally { if (Check()) throw new IOException(); }
                }
                finally
                {
                    s = new MemoryStream(); // leak
                }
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

            public void TypeParameterCaughtAsItself<T>(T e) where T : Exception
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream();
                        throw e;
                    }
                    catch (T) { s!.Dispose(); }
                }
                catch (Exception) { }
            }

            public void TypeParameterCaughtAsItsConstraint<T, TBase>(T e) where T : TBase where TBase : Exception
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream();
                        throw e;
                    }
                    catch (TBase) { s!.Dispose(); }
                }
                catch (Exception) { }
            }

            // What the inner catch let pass is no T.
            public void SameTypeParameterCaughtOutside<T>(Exception e) where T : Exception
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        s = new MemoryStream();
                        throw e;
                    }
                    catch (T) { s!.Dispose(); }
                }
                catch (T) { }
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

            // `throw e2;` of the catch variable throws what the catch took, as `throw;` does.
            public void CatchVariableThrownPastOtherCatch(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new InvalidOperationException();
                        _f = s;
                    }
                    catch (Exception e2) { Log(e2); throw e2; }
                }
                catch (IOException) { }
            }

            public void NewObjectCastBackMissesSibling(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (IOException)(Exception)new FileNotFoundException();
                    _f = s;
                }
                catch (DirectoryNotFoundException) { }
            }

            public void NewObjectCastBackKeepsItsType(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (IOException)(Exception)new FileNotFoundException();
                    _f = s;
                }
                catch (FileNotFoundException) { }
            }

            public void NewObjectAsItsTypeIsNotNull(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw ((Exception)new IOException() as IOException)!;
                    _f = s;
                }
                catch (NullReferenceException) { }
            }

            public void NewObjectAsItsTypeKeepsItsType(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw ((Exception)new IOException() as IOException)!;
                    _f = s;
                }
                catch (IOException) { }
            }

            public void NewObjectAsItsTypeMissesDerived(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw ((Exception)new IOException() as IOException)!;
                    _f = s;
                }
                catch (FileNotFoundException) { }
            }

            public void FailedAsThenCastThrowsNull(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (Exception)(new IOException() as FileNotFoundException)!;
                    _f = s;
                }
                catch (NullReferenceException) { }
            }

            public void FailedAsThenCastMissesItsType(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (Exception)(new IOException() as FileNotFoundException)!;
                    _f = s;
                }
                catch (IOException) { }
            }

            public void FailedCastThrowsInvalidCast(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (FileNotFoundException)(Exception)new IOException();
                    _f = s;
                }
                catch (InvalidCastException) { }
            }

            public void FailedCastMissesItsTarget(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (FileNotFoundException)(Exception)new IOException();
                    _f = s;
                }
                catch (FileNotFoundException) { }
            }

            public void CatchVariableCastBackKeepsWhatWasThrown(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new FileNotFoundException();
                        _f = s;
                    }
                    catch (IOException e2) { throw (IOException)(Exception)e2; }
                }
                catch (DirectoryNotFoundException) { }
            }

            public void FailedAsInterfaceMissesItsType(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (Exception)(new UnmarkedException() as IMarker)!;
                    _f = s;
                }
                catch (UnmarkedException) { }
            }

            public void FailedAsInterfaceThrowsNull(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (Exception)(new UnmarkedException() as IMarker)!;
                    _f = s;
                }
                catch (NullReferenceException) { }
            }

            public void FailedInterfaceCastMissesItsType(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (Exception)(IMarker)new UnmarkedException();
                    _f = s;
                }
                catch (UnmarkedException) { }
            }

            public void FailedInterfaceCastThrowsInvalidCast(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (Exception)(IMarker)new UnmarkedException();
                    _f = s;
                }
                catch (InvalidCastException) { }
            }

            public void InterfaceCastKeepsItsType(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (Exception)(IMarker)new MarkedException();
                    _f = s;
                }
                catch (MarkedException) { }
            }

            public void RethrowFromTypeParameterCatchEntersTheSame<T>(IOException e, bool k) where T : IOException
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw e;
                        _f = s;
                    }
                    catch (T) { throw; }
                    catch (IOException) { _f = s; }
                }
                catch (T) { _f = s; }
                catch (IOException) { }
            }

            public void RethrowOfNewObjectFromTypeParameterCatchEntersTheSame<T>(bool k) where T : IOException
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new FileNotFoundException();
                        _f = s;
                    }
                    catch (T) { throw; }
                    catch (IOException) { _f = s; }
                }
                catch (T) { _f = s; }
                catch (IOException) { }
            }

            public void RethrowFromTypeParameterCatchPassesAnother<T>(IOException e, bool k) where T : IOException
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    try
                    {
                        if (k) throw e;
                        _f = s;
                    }
                    catch (T) { throw; }
                    catch (IOException) { _f = s; }
                }
                catch (DirectoryNotFoundException) { _f = s; }
                catch (IOException) { }
            }

            public void RethrowFromNarrowerCatchEntersTypeParameterCatch<T>(IOException e, bool k) where T : IOException
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        try
                        {
                            if (k) throw e;
                            _f = s;
                        }
                        catch (T) { throw; }
                        catch (IOException) { _f = s; }
                    }
                    catch (FileNotFoundException) { throw; }
                }
                catch (T) { _f = s; }
                catch (IOException) { }
            }

            public void LostInFinallyBeforeFilteredCatch(bool k)
            {
                Stream? s = null;
                try
                {
                    try { throw new IOException(); }
                    finally
                    {
                        s = new MemoryStream(); // leak
                        s = null;
                    }
                }
                catch (IOException) when (k) { }
            }

            // Whether the filter takes the exception is not known, so nothing is reported.
            public void HeldInFinallyBeforeFilteredCatch(bool k)
            {
                Stream? s = null;
                try
                {
                    try { throw new IOException(); }
                    finally { s = new MemoryStream(); }
                }
                catch (IOException) when (k) { }
            }

            public void FailedAsTypeParameterMissesItsType<T>(bool k) where T : FileNotFoundException
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (new IOException() as T)!;
                    _f = s;
                }
                catch (IOException) { }
            }

            public void FailedAsTypeParameterThrowsNull<T>(bool k) where T : FileNotFoundException
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (new IOException() as T)!;
                    _f = s;
                }
                catch (NullReferenceException) { }
            }

            public void FailedTypeParameterCastMissesItsType<T>(bool k) where T : FileNotFoundException
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (T)(Exception)new IOException();
                    _f = s;
                }
                catch (IOException) { }
            }

            public void FailedTypeParameterCastThrowsInvalidCast<T>(bool k) where T : FileNotFoundException
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (T)(Exception)new IOException();
                    _f = s;
                }
                catch (InvalidCastException) { }
            }

            public void FailedCastThroughNestedConstraint<T, U>(bool k) where T : U where U : FileNotFoundException
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (new IOException() as T)!;
                    _f = s;
                }
                catch (IOException) { }
            }

            public void FailedCastToTypeParameterWithInterface<T>(bool k) where T : Exception, IMarker
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (T)(Exception)new UnmarkedException();
                    _f = s;
                }
                catch (UnmarkedException) { }
            }

            public void CastToTypeParameterMaySucceed<T>(bool k) where T : IOException
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (T)(Exception)new FileNotFoundException();
                    _f = s;
                }
                catch (FileNotFoundException) { }
            }

            public void CastToTypeParameterComparedToItselfMaySucceed<T>(bool k) where T : Exception, IComparable<T>
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (T)(Exception)new ComparedException();
                    _f = s;
                }
                catch (ComparedException) { }
            }

            public void CastToGenericInterfaceMaySucceed<T>(bool k) where T : class
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (Exception)(IComparable<T>)new ComparedException();
                    _f = s;
                }
                catch (ComparedException) { }
            }

            public void CastToGenericBaseClassMaySucceed<T>(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (CodedException<T>)(Exception)new NumberedException();
                    _f = s;
                }
                catch (NumberedException) { }
            }

            public void CastToOtherGenericBaseClassFails<T>(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    if (k) throw (CodedException<T>)(Exception)new UnmarkedException();
                    _f = s;
                }
                catch (UnmarkedException) { }
            }

            public void CastOfNewGenericObjectMaySucceed<T>(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (CodedException<int>)(Exception)new CodedException<T>();
                    _f = s;
                }
                catch (CodedException<T>) { }
            }

            public void CastToInterfaceOfArrayMaySucceed<T>(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (Exception)(IComparable<T[]>)new NumberedException();
                    _f = s;
                }
                catch (NumberedException) { }
            }

            public void CastThroughDynamicKeepsItsType<T>(bool k)
            {
                Stream s = new MemoryStream(); // leak
                try
                {
                    if (k) throw (Exception)(dynamic)new IOException();
                    _f = s;
                }
                catch (IOException) { }
            }

            public void CatchVariableThrownInTwoPlaces(bool k, bool other)
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new FileNotFoundException();
                        _f = s;
                    }
                    catch (IOException e2)
                    {
                        if (other) throw e2;
                        Check();
                        throw e2;
                    }
                }
                catch (DirectoryNotFoundException) { }
            }

            public void CatchVariableThrownAsBaseType(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new IOException();
                        _f = s;
                    }
                    catch (IOException e2) { throw (Exception)e2; }
                }
                catch (ArgumentException) { }
            }

            public void CatchVariableThrownFromNestedCatch(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new InvalidOperationException();
                        _f = s;
                    }
                    catch (Exception e2)
                    {
                        try { throw new ArgumentException(); }
                        catch (ArgumentException) { throw e2; }
                    }
                }
                catch (ArgumentException) { }
            }

            public void AssignedInCatchThatThrowsItsVariable()
            {
                Stream? s = null;
                try
                {
                    try { Check(); }
                    catch (IOException) { }
                    catch (Exception e2) { s = new MemoryStream(); throw e2; }
                }
                catch (IOException) { }
            }

            // The lambda and the tuple only read the variable, and the local function writes one of
            // its own with the same name.
            public void CatchVariableReadThenThrown(bool k)
            {
                Stream s = new MemoryStream();
                try
                {
                    try
                    {
                        if (k) throw new InvalidOperationException();
                        _f = s;
                    }
                    catch (Exception e2)
                    {
                        Func<string> message = () => e2.Message;
                        var pair = (e2, message());
                        Log(pair.e2);
                        Fail();
                        throw e2;
                        static void Fail() { Exception e2 = Other(); e2 = Other(); Log(e2); }
                    }
                }
                catch (IOException) { }
            }

            // The inner finally always throws, so only its exception gets to the outer one.
            public void AssignedInFinallyAfterReplacingFinally()
            {
                Stream? s = null;
                try
                {
                    try
                    {
                        try { throw new IOException(); }
                        finally { throw new InvalidOperationException(); }
                    }
                    finally { s = new MemoryStream(); }
                }
                catch (IOException) { }
                catch (InvalidOperationException) { s!.Dispose(); }
            }

            // The return never gets past the inner finally.
            public void AssignedInFinallyAfterThrowingFinally()
            {
                Stream? s = null;
                try
                {
                    try { return; }
                    finally { throw new IOException(); }
                }
                finally { s = new MemoryStream(); }
            }

            public void DefaultThrown()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    throw default(IOException)!;
                }
                catch (IOException) { }
            }

            public void CastNullThrown()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    throw (IOException)null!;
                }
                catch (IOException) { }
            }

            public void FailedTryCastThrown()
            {
                Stream? s = null;
                try
                {
                    s = new MemoryStream();
                    throw (new IOException() as FileNotFoundException)!;
                }
                catch (IOException) { }
            }

            public void FilterVariableThrownPastOtherCatch(Exception source)
            {
                Stream? s = null;
                try
                {
                    try { Check(); }
                    catch (Exception) when (source is IOException other) { s = new MemoryStream(); throw other; }
                }
                catch (ArgumentException) { }
                catch (IOException) { s!.Dispose(); }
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
