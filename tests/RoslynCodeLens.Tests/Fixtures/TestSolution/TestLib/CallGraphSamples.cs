using System;

namespace TestLib;

public class CallGraphSamples
{
    public string Root() => Level1A() + Level1B();

    public string Level1A() => Level2();
    public string Level1B() => Level2();
    public string Level2() => Level3();
    public string Level3() => "leaf";

    public string CallsExternal() => string.Format("{0}", "x");

    public void CycleA() => CycleB();
    public void CycleB() => CycleA();

    public string PropertyAndCtor()
    {
        var holder = new SampleHolder();
        var read = holder.Value;
        holder.Value = read + "x";
        return read;
    }

    public CallGraphMoney UseOperator(CallGraphMoney a, CallGraphMoney b) => a + b;
}

public class SampleHolder
{
    public string Value { get; set; } = "";
}

public readonly record struct CallGraphMoney(int Cents)
{
    public static CallGraphMoney operator +(CallGraphMoney a, CallGraphMoney b) => new(a.Cents + b.Cents);
}

public class CtorInitSamples
{
    public CtorInitSamples() : this(0) { }
    public CtorInitSamples(int x) { _x = x; }
    private int _x;

    public string ImplicitNew()
    {
        SampleHolder h = new();
        h.Value = "y";
        return h.Value;
    }
}

// #680: a record whose user-written member calls a marker. The synthesized members
// (ToString, Equals, GetHashCode, PrintMembers) call none of the user-written ones.
public record CallGraphRecord(int X)
{
    public string Helper() => CallGraphRecordMarker.Mark();
}

public static class CallGraphRecordMarker
{
    public static string Mark() => "mark";
}

public static class CallGraphRecordUse
{
    public static string CallsToString(CallGraphRecord r) => r.ToString();
    public static bool CallsEquals(CallGraphRecord a, CallGraphRecord b) => a.Equals(b);
}

// A constructor runs the instance field and property initializers of its type, but none of
// its other members. Covers an implicitly declared and a primary constructor.
public class CallGraphImplicitCtor
{
    private readonly string _field = CallGraphInitMarker.FromField();
    public string Prop { get; } = CallGraphInitMarker.FromProperty();
    public static string Shared { get; } = CallGraphInitMarker.FromStatic();
    public string Other() => CallGraphRecordMarker.Mark() + _field;
}

public class CallGraphPrimaryCtor(int x)
{
    private readonly string _field = CallGraphInitMarker.FromField();
    public string Prop { get; } = CallGraphInitMarker.FromProperty();
    public static string Shared { get; } = CallGraphInitMarker.FromStatic();
    public string Other() => CallGraphRecordMarker.Mark() + _field + x;
}

// A primary constructor with a base-type call: the walk records the base constructor and the
// calls in its arguments, and skips a const field, which has no runtime initializer.
public class CallGraphPrimaryBase(string seed)
{
    public string Seed => seed;
}

public class CallGraphPrimaryDerived(int x) : CallGraphPrimaryBase(CallGraphInitMarker.FromBaseArgument())
{
    private const string Label = "derived";
    public string Other() => CallGraphRecordMarker.Mark() + Label + x;
}

// A record copy constructor copies fields and runs no initializers, synthesized or written.
public record CallGraphCopiedRecord(int X)
{
    private readonly string _field = CallGraphInitMarker.FromField();
    public string Field => _field;
}

public record CallGraphExplicitCopyRecord(int X, int Y) : CallGraphCopiedRecord(X)
{
    private readonly string _own = CallGraphInitMarker.FromProperty();
    public string Own => _own;
    protected CallGraphExplicitCopyRecord(CallGraphExplicitCopyRecord original) : base(original) => Y = original.Y;
    public CallGraphExplicitCopyRecord Copy() => new(this);
}

// A constructor that takes another instantiation of a generic record is not a copy
// constructor, so it runs the initializers.
public record CallGraphGenericRecord<T>
{
    private readonly string _field = CallGraphInitMarker.FromField();
    public string Field => _field;
    public CallGraphGenericRecord() { }
    public CallGraphGenericRecord(CallGraphGenericRecord<int> other) => Seed = other.Field;
    public CallGraphGenericRecord(ref CallGraphGenericRecord<T> other) => Seed = other.Field;
    public string Seed { get; } = "";
}

// A struct constructor that chains to the implicit parameterless constructor with this()
// still runs the field initializers.
public struct CallGraphStructChain
{
    private readonly string _field = CallGraphInitMarker.FromField();
    public CallGraphStructChain(int x) : this() => Value = _field + x;
    public string Value { get; }
}

public static class CallGraphInitMarker
{
    public static string FromBaseArgument() => "base";
    public static string FromField() => "field";
    public static string FromProperty() => "property";
    public static string FromStatic() => "static";
}

// An explicit constructor runs the initializers, unless it chains with this(...): the
// constructor it chains to runs them instead.
public class CallGraphExplicitCtor
{
    private readonly string _field = CallGraphInitMarker.FromField();
    public static string Shared { get; } = CallGraphInitMarker.FromStatic();
    public CallGraphExplicitCtor() : this(0) { }
    public CallGraphExplicitCtor(int x) => Value = _field + x;
    public string Value { get; }
}

public static class CallGraphCtorUse
{
    public static CallGraphImplicitCtor MakeImplicit() => new();
    public static CallGraphPrimaryCtor MakePrimary() => new(1);
    public static CallGraphExplicitCtor MakeExplicit() => new();
    public static CallGraphPrimaryDerived MakeDerived() => new(1);
    public static CallGraphRecord MakeRecord() => new(1);
    public static CallGraphExplicitCopyRecord CopyExplicit(CallGraphExplicitCopyRecord r) => r.Copy();
    public static CallGraphStructChain MakeStruct() => new(1);
    public static CallGraphGenericRecord<string> MakeGeneric(CallGraphGenericRecord<int> other) => new(other);
    public static CallGraphGenericRecord<string> MakeGenericByRef(CallGraphGenericRecord<string> other) => new(ref other);
}
