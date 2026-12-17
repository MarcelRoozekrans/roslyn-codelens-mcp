namespace TestLib;

// Issue #746: find_callers on a constructor must return its creation sites, for every overload,
// a target-typed `new(...)` included.
public sealed class CallerWidget
{
    public CallerWidget(int size) { Size = size; }

    public CallerWidget(string label) : this(label.Length) { }

    public int Size { get; }
}

public sealed class CallerBox<T>
{
    public CallerBox(T value) { Value = value; }

    public T Value { get; }
}

public static class CallerWidgetFactory
{
    public static CallerWidget Make() => new CallerWidget(1);

    public static CallerWidget MakeTargetTyped()
    {
        CallerWidget w = new(2);
        return w;
    }

    public static CallerWidget MakeFromLabel() => new CallerWidget("label");

    public static CallerBox<int> Box() => new CallerBox<int>(3);

    // A constructor defined in metadata: resolved through the metadata fallback.
    public static string Describe() => new System.Text.StringBuilder("widget").ToString();
}
