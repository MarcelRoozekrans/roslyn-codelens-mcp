using System;
using System.CodeDom.Compiler;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace System.ComponentModel.Composition
{
    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method | AttributeTargets.Property | AttributeTargets.Field)]
    internal class ExportAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    internal class ImportAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Constructor)]
    internal class ImportingConstructorAttribute : Attribute { }
}

namespace ModelContextProtocol.Server
{
    [AttributeUsage(AttributeTargets.Class)]
    internal class McpServerToolTypeAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    internal class McpServerToolAttribute : Attribute
    {
        public string? Name { get; set; }
    }
}

// Stand-ins for the BenchmarkDotNet attributes, so the fixture needs no NuGet package.
namespace BenchmarkDotNet.Attributes
{
    [AttributeUsage(AttributeTargets.Method)]
    internal class BenchmarkAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    internal class GlobalSetupAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    internal class GlobalCleanupAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    internal class IterationSetupAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method)]
    internal class IterationCleanupAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    internal class ParamsAttribute : Attribute
    {
        public ParamsAttribute(params object[] values) { }
    }

    internal abstract class PriorityAttribute : Attribute
    {
        public int Priority { get; set; }
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    internal class ParamsSourceAttribute : PriorityAttribute
    {
        public ParamsSourceAttribute(string name) { }
    }

    [AttributeUsage(AttributeTargets.Property | AttributeTargets.Field)]
    internal class ParamsAllValuesAttribute : Attribute { }

    [AttributeUsage(AttributeTargets.Method, AllowMultiple = true)]
    internal class ArgumentsAttribute : Attribute
    {
        public ArgumentsAttribute(params object[] values) { }
    }

    [AttributeUsage(AttributeTargets.Method)]
    internal class ArgumentsSourceAttribute : PriorityAttribute
    {
        public ArgumentsSourceAttribute(string name) { }
        public ArgumentsSourceAttribute(Type type, string name) { }
    }

    [AttributeUsage(AttributeTargets.Class | AttributeTargets.Method)]
    internal class BenchmarkCategoryAttribute : Attribute
    {
        public BenchmarkCategoryAttribute(params string[] categories) { }
    }
}

namespace TestLib.FilterFixtures
{
    using System.Collections.Generic;
    using System.ComponentModel.Composition;
    using BenchmarkDotNet.Attributes;
    using ModelContextProtocol.Server;
    using ArgumentsFrom = BenchmarkDotNet.Attributes.ArgumentsSourceAttribute;
    using ParamsFrom = BenchmarkDotNet.Attributes.ParamsSourceAttribute;

    // --- Generated-code filter targets ---

    [CompilerGenerated]
    public class GeneratedClass
    {
        public void NeverReferenced() { }
    }

    public class HostClass
    {
        [GeneratedCode("MyGen", "1.0")]
        public void GeneratedMember() { }
    }

    // --- MEF composition filter targets ---

    [Export]
    public class ExportedService
    {
        [ImportingConstructor]
        public ExportedService() { }
    }

    public class ImportHost
    {
        [Import] public ExportedService? Service { get; set; }
    }

    // --- Interop filter targets ---

    [StructLayout(LayoutKind.Sequential)]
    public struct InteropStruct
    {
        [MarshalAs(UnmanagedType.I4)] public int Header;
        public int PlainFieldInLaidOutStruct;
    }

    // Reference InteropStruct so the type is not flagged as an unused type
    // and its fields are walked by the filter (which only acts on fields).
    public class InteropConsumer
    {
        public InteropStruct CreateDefault() => default;
    }

    // --- MCP filter targets ---

    [McpServerToolType]
    public static class SyntheticMcpTool
    {
        [McpServerTool(Name = "synthetic")]
        public static string Execute() => "ok";
    }

    // --- BenchmarkDotNet filter targets ---

    // Nothing references this class: BenchmarkDotNet discovers it by reflection,
    // for example through BenchmarkSwitcher.FromAssembly.
    public class DiscoveredBenchmarks
    {
        [Benchmark] public void Discovered() { }

        public void UnusedBenchmarkHelper() { }
    }

    public interface IBenchmarkWorkload
    {
        void Execute();
    }

    // Nothing references this class, so its members are walked through the benchmark-type path.
    // Execute implements IBenchmarkWorkload.Execute and is not reported; the helper still is.
    public class WorkloadBenchmarks : IBenchmarkWorkload
    {
        [Benchmark] public void Run() { }

        public void Execute() { }

        public void UnusedWorkloadHelper() { }
    }

    public class SyntheticBenchmarks
    {
        [Params(1, 2)] public int Size { get; set; }

        [ParamsAllValues] public bool Flag;

        [ParamsSource(nameof(NameofParamValues))] public int FromNameofParams { get; set; }

        [ParamsSource("StringParamValues")] public int FromStringParams { get; set; }

        public IEnumerable<int> NameofParamValues => new[] { 1 };

        public IEnumerable<int> StringParamValues => new[] { 1 };

        [GlobalSetup] public void Setup() { }

        [GlobalCleanup] public void Cleanup() { }

        [IterationSetup] public void IterSetup() { }

        [IterationCleanup] public void IterCleanup() { }

        [Benchmark, BenchmarkCategory("fast")] public void Run() { }

        [Benchmark, Arguments(1), Arguments(2)] public void WithArguments(int value) { }

        [Benchmark, ArgumentsSource(nameof(NameofArgs))] public void FromNameofArgs(int value) { }

        [Benchmark, ArgumentsSource("StringArgs")] public void FromStringArgs(int value) { }

        [Benchmark, ArgumentsSource(typeof(ExternalBenchmarkArgs), "Values")] public void FromOtherType(int value) { }

        public IEnumerable<int> NameofArgs() => new[] { 1 };

        public IEnumerable<int> StringArgs() => new[] { 1 };
    }

    public class ExternalBenchmarkArgs
    {
        public static IEnumerable<int> Values() => new[] { 1 };

        public static IEnumerable<int> ReorderedValues() => new[] { 1 };
    }

    // Source attributes through an alias, with the Priority named argument, and with
    // reordered named constructor arguments. The names are strings, not nameof.
    public class SourceFormBenchmarks
    {
        [ParamsFrom("AliasParamValues")] public int FromAliasParams { get; set; }

        [ParamsSource("PriorityParamValues", Priority = 1)] public int FromPriorityParams { get; set; }

        public IEnumerable<int> AliasParamValues => new[] { 1 };

        public IEnumerable<int> PriorityParamValues => new[] { 1 };

        [Benchmark, ArgumentsFrom("AliasArgs")] public void FromAliasArgs(int value) { }

        [Benchmark, ArgumentsSource("PriorityArgs", Priority = 1)] public void FromPriorityArgs(int value) { }

        [Benchmark, ArgumentsSource(name: "ReorderedValues", type: typeof(ExternalBenchmarkArgs))]
        public void FromReorderedArgs(int value) { }

        public IEnumerable<int> AliasArgs() => new[] { 1 };

        public IEnumerable<int> PriorityArgs() => new[] { 1 };
    }

    // BenchmarkDotNet resolves an inherited source attribute in the concrete benchmark type.
    public abstract class InheritedSourceBenchmarksBase
    {
        [ParamsSource("InheritedParamValues")] public int FromInheritedParams { get; set; }

        [Benchmark, ArgumentsSource("InheritedArgs")] public void RunInherited(int value) { }
    }

    public class InheritedSourceBenchmarks : InheritedSourceBenchmarksBase
    {
        public IEnumerable<int> InheritedParamValues => new[] { 1 };

        public IEnumerable<int> InheritedArgs() => new[] { 1 };
    }

    // BenchmarkDotNet accepts a subclass of a source attribute, at any depth.
    internal class CustomArgumentsSourceAttribute : ArgumentsSourceAttribute
    {
        public CustomArgumentsSourceAttribute(string name) : base(name) { }
    }

    internal class DeeperArgumentsSourceAttribute : CustomArgumentsSourceAttribute
    {
        public DeeperArgumentsSourceAttribute(string name) : base(name) { }
    }

    internal class CustomParamsSourceAttribute : ParamsSourceAttribute
    {
        public CustomParamsSourceAttribute(string name) : base(name) { }
    }

    public class SubclassSourceBenchmarks
    {
        [CustomParamsSource("SubclassParamValues")] public int FromSubclassParams { get; set; }

        public IEnumerable<int> SubclassParamValues => new[] { 1 };

        [Benchmark, CustomArgumentsSource("SubclassArgs")] public void FromSubclassArgs(int value) { }

        [Benchmark, DeeperArgumentsSource("DeeperArgs")] public void FromDeeperArgs(int value) { }

        public IEnumerable<int> SubclassArgs() => new[] { 1 };

        public IEnumerable<int> DeeperArgs() => new[] { 1 };
    }

    // BenchmarkDotNet takes a public method of a base type before a member of the concrete type
    // that is not a public method, so the field that hides Data is not the source.
    public class ShadowedSourceBenchmarksBase
    {
        public IEnumerable<int> ShadowedArgs() => new[] { 1 };
    }

    public class ShadowedSourceBenchmarks : ShadowedSourceBenchmarksBase
    {
        private new readonly int[] ShadowedArgs = { 1 };

        [Benchmark, ArgumentsSource("ShadowedArgs")] public void FromShadowedArgs(int value) { }

        public int CountShadowed() => ShadowedArgs.Length;
    }

    // Benchmark classes grouped as public nested classes. BenchmarkDotNet discovers each nested
    // class by reflection, so neither it nor a class that only groups such classes is unused.
    // Nothing references OuterBenchmarks, so its members are walked through the benchmark-type path.
    public class OuterBenchmarks
    {
        [Benchmark] public void OuterRun() { }

        public void UnusedOuterHelper() { }

        public class InnerBenchmarks
        {
            [Benchmark] public void InnerRun() { }

            public void UnusedInnerHelper() { }
        }

        // Control: an ordinary nested class that nothing references is still reported.
        public class UnusedNestedType { }
    }

    // Its nested benchmark references it, so its members are walked through the ordinary path.
    public class ReferencedBenchmarkHost
    {
        public class HostedBenchmarks
        {
            [Benchmark] public Type HostedRun() => typeof(ReferencedBenchmarkHost);
        }
    }

    // Nothing references this class. It only groups benchmark classes, one of them two levels down.
    public class BenchmarkGroup
    {
        public void UnusedGroupHelper() { }

        public class GroupedBenchmarks
        {
            [Benchmark] public void GroupedRun() { }
        }

        public class Deeper
        {
            public class DeepBenchmarks
            {
                [Benchmark] public void DeepRun() { }
            }
        }
    }

    // Its factory references it, so its members are walked. The unused nested class is reported
    // once, as a type, and not a second time as a member of the host.
    public class ReferencedNestedHost
    {
        public static ReferencedNestedHost Create() => new ReferencedNestedHost();

        public class UnusedNested { }
    }

    // Control: a class that groups only ordinary nested classes is still reported.
    public class PlainGroup
    {
        public class PlainNested { }
    }

    // Control: BenchmarkDotNet rejects a benchmark in a non-public class, so this one never runs
    // and the class containing it is still reported.
    public class PrivateBenchmarkHost
    {
        private class HiddenBenchmarks
        {
            [Benchmark] public void HiddenRun() { }
        }

        // Public itself, but inside a private class, so BenchmarkDotNet rejects it as well.
        private class HiddenGroup
        {
            public class ExposedBenchmarks
            {
                [Benchmark] public void ExposedRun() { }
            }
        }
    }
}
