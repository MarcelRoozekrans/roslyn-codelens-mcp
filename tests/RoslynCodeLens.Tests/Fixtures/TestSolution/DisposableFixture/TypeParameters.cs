using System;
using System.IO;

namespace DisposableFixture;

public interface IResource : IDisposable
{
}

public class TypeParameters
{
    // ============ DISPOSABLE THROUGH A CONSTRAINT: reported ============

    public void ConstrainedLocal<T>(Func<T> create) where T : IDisposable
    {
        var resource = create();
        resource.GetHashCode();
    }

    public void DiscardedConstrained<T>(Func<T> create) where T : IDisposable
    {
        create();
    }

    public void AsyncDisposableConstrainedLocal<T>(Func<T> create) where T : IAsyncDisposable
    {
        var resource = create();
        resource.GetHashCode();
    }

    public void ClassConstrainedLocal<T>(Func<T> create) where T : Stream
    {
        var stream = create();
        stream.WriteByte(1);
    }

    public void DerivedInterfaceConstrainedLocal<T>(Func<T> create) where T : IResource
    {
        var resource = create();
        resource.GetHashCode();
    }

    public void ReferenceTypeConstrainedLocal<T>(Func<T> create) where T : class, IDisposable
    {
        var resource = create();
        resource.GetHashCode();
    }

    public void ValueTypeConstrainedLocal<T>(Func<T> create) where T : struct, IDisposable
    {
        var resource = create();
        resource.GetHashCode();
    }

    public void NullableAnnotatedLocal<T>(Func<T?> create) where T : class, IDisposable
    {
        T? resource = create();
        resource?.GetHashCode();
    }

    public void IndirectlyConstrainedLocal<T, U>(Func<U> create) where T : IDisposable where U : T
    {
        var resource = create();
        resource.GetHashCode();
    }

    public void RefStructAllowedLocal<T>(Func<T> create) where T : IDisposable, allows ref struct
    {
        var resource = create();
    }

    public void NewConstrainedLocal<T>() where T : IDisposable, new()
    {
        var resource = new T();
        resource.GetHashCode();
    }

    public void DiscardedNewConstrained<T>() where T : IDisposable, new()
    {
        new T();
    }

    // ============ NOT DISPOSABLE, OR DISPOSED: not reported ============

    public void UnconstrainedLocal<T>(Func<T> create)
    {
        var value = create();
        value?.GetHashCode();
    }

    public void DiscardedUnconstrained<T>(Func<T> create)
    {
        create();
    }

    public void ReferenceTypeOnlyLocal<T>(Func<T> create) where T : class
    {
        var value = create();
        value.GetHashCode();
    }

    public void OtherInterfaceConstrainedLocal<T>(Func<T> create) where T : IComparable<T>
    {
        var value = create();
        value.GetHashCode();
    }

    public void NewOnlyLocal<T>() where T : new()
    {
        var value = new T();
        value?.GetHashCode();
    }

    public void ConstrainedDisposedByUsing<T>(Func<T> create) where T : IDisposable
    {
        using var resource = create();
        resource.GetHashCode();
    }

    public T ConstrainedReturned<T>(Func<T> create) where T : IDisposable
    {
        var resource = create();
        return resource;
    }

    // ============ CONCRETE DISPOSABLE IN A GENERIC METHOD: still reported ============

    public void StreamLocalInGenericMethod<T>(Func<T> create)
    {
        var stream = new MemoryStream();
        stream.WriteByte(1);
        create();
    }
}

// A type parameter of the containing type, and a method type parameter bounded by it.
public class Pool<T> where T : IDisposable
{
    public void Rent(Func<T> create)
    {
        var item = create();
        item.GetHashCode();
    }

    public void RentDerived<U>(Func<U> create) where U : T
    {
        var item = create();
        item.GetHashCode();
    }
}

// An override and an explicit interface implementation declare no constraints of their own;
// they inherit them from the method they override or implement.
public abstract class FactoryBase
{
    public abstract void Make<T>(Func<T> create) where T : IDisposable;
}

public class OverridingFactory : FactoryBase
{
    public override void Make<T>(Func<T> create)
    {
        var made = create();
        made.GetHashCode();
    }
}

public interface IMaker
{
    void Make<T>(Func<T> create) where T : IDisposable;
}

public class ExplicitMaker : IMaker
{
    void IMaker.Make<T>(Func<T> create)
    {
        var made = create();
        made.GetHashCode();
    }
}
