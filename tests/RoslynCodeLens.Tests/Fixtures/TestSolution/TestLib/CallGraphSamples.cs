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
