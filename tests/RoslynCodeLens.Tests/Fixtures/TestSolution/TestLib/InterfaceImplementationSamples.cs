namespace TestLib;

// Every call below binds to the interface member, never to the implementing class member,
// so the implementations are only reachable through the interface.
public interface IShape
{
    double Area { get; }

    double Scale(double factor);

    event EventHandler? Changed;

    // Nothing implements a static interface member.
    static double Unit() => 1;
}

public sealed class Square : IShape
{
    public double Area => 1;

    public double Scale(double factor) => factor;

    public event EventHandler? Changed { add { } remove { } }

    public double NotPartOfTheShapeContract() => 0;
}

// Implements an interface from metadata; nothing calls Dispose in the solution.
public sealed class SquareResource : IDisposable
{
    public void Dispose() { }
}

// The base type declares Dispose, but only the derived type declares IDisposable.
public class SquareResourceBase
{
    public void Dispose() { }

    public virtual string Label => "base";
}

public sealed class DerivedSquareResource : SquareResourceBase, IDisposable
{
    public override string Label => "derived";
}

// The same through a generic base: the implementation is the constructed member GenericSquareResourceBase<int>.Dispose.
public class GenericSquareResourceBase<T>
{
    public void Dispose() { }
}

public sealed class DerivedGenericSquareResource : GenericSquareResourceBase<int>, IDisposable
{
}

// Through SquareSinkBase<int>, the instance Accept(T) and the static Accept(int) have the same parameter list.
// Only the instance method implements ISquareSink<int>.Accept; nothing calls the static one.
public interface ISquareSink<T>
{
    void Accept(T value);
}

public class SquareSinkBase<T>
{
    public void Accept(T value) { }

    public static void Accept(int value) { }
}

public sealed class IntSquareSink : SquareSinkBase<int>, ISquareSink<int>
{
}

public static class ShapeConsumer
{
    public static double Measure(IShape shape)
    {
        shape.Changed += (_, _) => { };
        return shape.Area + shape.Scale(2) + IShape.Unit();
    }

    public static double MeasureSquare() => Measure(new Square());

    public static void Release() => new SquareResource().ToString();

    // Dispose runs only through IDisposable, and Label is only read through the base type.
    public static void ReleaseDerived()
    {
        using IDisposable derived = new DerivedSquareResource();
        using IDisposable generic = new DerivedGenericSquareResource();
    }

    public static void FillSink()
    {
        ISquareSink<int> sink = new IntSquareSink();
        sink.Accept(1);
    }

    public static string LabelOf(SquareResourceBase resource) => resource.Label;
}
