namespace TestLib;

// Calls that reach an implementation only through an interface or base member, for find_tests_for_symbol.
// The tests that make these calls are in XUnitFixture/ViaDispatchTests.cs.

public interface IDispatchStore
{
    void Put(int value);

    // A static member has no implementation in the types that implement the interface.
    static IDispatchStore CreateDefault() => new DispatchStore();
}

public class DispatchStore : IDispatchStore
{
    public void Put(int value) { }
}

public class OtherDispatchStore : IDispatchStore
{
    public void Put(int value) { }
}

// Hides Put instead of implementing it: a call through IDispatchStore runs DispatchStore.Put.
public class HidingDispatchStore : DispatchStore
{
    public new void Put(int value) { }
}

public class ExplicitDispatchStore : IDispatchStore, IDispatchFlusher
{
    void IDispatchStore.Put(int value) { }

    void IDispatchFlusher.Flush() { }
}

public interface IDispatchFlusher
{
    void Flush();
}

// The base type declares Flush, and only the derived type declares the interface it implements.
public class DispatchBufferBase
{
    public void Flush() { }
}

public class DispatchBuffer : DispatchBufferBase, IDispatchFlusher
{
}

public abstract class DispatchShape
{
    public abstract double Area();

    public virtual string Describe() => "shape";
}

public class DispatchSquare : DispatchShape
{
    public override double Area() => 1;

    public override string Describe() => "square";
}

public class DispatchUnitSquare : DispatchSquare
{
    public override string Describe() => "unit square";
}

public interface IDispatchRepository<T>
{
    void Save(T item);
}

public class DispatchOrderRepository : IDispatchRepository<string>
{
    public void Save(string item) { }
}

public class DispatchScore : IComparable<int>
{
    public int CompareTo(int other) => 0;
}
