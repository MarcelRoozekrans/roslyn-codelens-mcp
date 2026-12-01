namespace TestLib.LookalikeFixtures;

// An application's own attributes that share BenchmarkDotNet's names but not its namespace.
// They don't make anything a benchmark entry point.
internal class BenchmarkAttribute : Attribute { }

internal class ParamsAttribute : Attribute
{
    public ParamsAttribute(params object[] values) { }
}

internal class GlobalSetupAttribute : Attribute { }

// Nothing references this class, and its attribute is not BenchmarkDotNet's, so it is reported.
public class LookalikeRunner
{
    [Benchmark] public void Run() { }
}

// Create references the class, so its members are walked and the unused ones are reported.
public class LookalikeSettings
{
    public static LookalikeSettings Create() => new LookalikeSettings();

    [Params(1, 2)] public int UnusedLevel { get; set; }

    [GlobalSetup] public void UnusedPrepare() { }
}
