using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

public class DeadCodeFiltersTests
{
    [Fact]
    public void Classify_PlainMethod_ReturnsNone()
    {
        var method = GetMethod("class C { public void M() {} }", "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    private const string XunitNs = "Xunit";
    private const string NUnitNs = "NUnit.Framework";
    private const string MSTestNs = "Microsoft.VisualStudio.TestTools.UnitTesting";
    private const string TUnitNs = "TUnit.Core";
    private const string McpNs = "ModelContextProtocol.Server";
    private const string Mef1Ns = "System.ComponentModel.Composition";
    private const string Mef2Ns = "System.Composition";

    [Theory]
    [InlineData(XunitNs, "Fact")]
    [InlineData(XunitNs, "Theory")]
    [InlineData(XunitNs, "InlineData")]
    [InlineData(NUnitNs, "Test")]
    [InlineData(NUnitNs, "Theory")]
    [InlineData(NUnitNs, "TestCase")]
    [InlineData(NUnitNs, "SetUp")]
    [InlineData(NUnitNs, "OneTimeSetUp")]
    [InlineData(MSTestNs, "TestMethod")]
    [InlineData(MSTestNs, "DataRow")]
    [InlineData(MSTestNs, "TestInitialize")]
    [InlineData(MSTestNs, "ClassCleanup")]
    [InlineData(TUnitNs, "Test")]
    [InlineData(TUnitNs, "Arguments")]
    [InlineData(TUnitNs, "MethodDataSource")]
    [InlineData(TUnitNs, "InstanceMethodDataSource")]
    [InlineData(TUnitNs, "ClassDataSource")]
    [InlineData(TUnitNs, "Before")]
    [InlineData(TUnitNs, "After")]
    [InlineData(TUnitNs, "BeforeEvery")]
    [InlineData(TUnitNs, "AfterEvery")]
    public void Classify_TestMethodAttribute_ReturnsTestMethod(string ns, string attrName)
    {
        var src = $$"""
            {{Stub(ns, attrName)}}
            class C { [{{ns}}.{{attrName}}] public void M() {} }
            """;
        var method = GetMethod(src, "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.TestMethod, DeadCodeFilters.Classify(method));
    }

    [Theory]
    [InlineData(MSTestNs, "TestClass")]
    [InlineData(NUnitNs, "TestFixture")]
    [InlineData(NUnitNs, "TestFixtureSource")]
    [InlineData(XunitNs, "Collection")]
    [InlineData(XunitNs, "CollectionDefinition")]
    public void Classify_TestContainerType_ReturnsTestContainer(string ns, string attrName)
    {
        var src = $$"""
            {{Stub(ns, attrName)}}
            [{{ns}}.{{attrName}}("x")] class C { public void M() {} }
            """;
        var type = GetType(src, "C");
        Assert.Equal(DeadCodeFilters.Reason.TestContainer, DeadCodeFilters.Classify(type));
    }

    // An NUnit class needs no [TestFixture]: a [Theory] method makes it a test container.
    [Fact]
    public void Classify_MemberOfClassWithNUnitTheory_ReturnsTestContainer()
    {
        var src = $$"""
            {{Stub(NUnitNs, "Theory")}}
            class C { [{{NUnitNs}}.Theory] public void M(bool value) {} public void Helper() {} }
            """;
        var helper = GetMethod(src, "C", "Helper");
        Assert.Equal(DeadCodeFilters.Reason.TestContainer, DeadCodeFilters.Classify(helper));
    }

    [Fact]
    public void Classify_MethodInTestContainer_ReturnsTestContainer()
    {
        var src = $$"""
            {{Stub(MSTestNs, "TestClass")}}
            [{{MSTestNs}}.TestClass] class C { public void M() {} }
            """;
        var method = GetMethod(src, "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.TestContainer, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_MethodInBaseTestClass_ReturnsTestContainer()
    {
        var src = $$"""
            {{Stub(MSTestNs, "TestClass")}}
            [{{MSTestNs}}.TestClass] class Base { public void M() {} }
            class Derived : Base {}
            """;
        var method = GetMethod(src, "Base", "M");
        Assert.Equal(DeadCodeFilters.Reason.TestContainer, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_MethodInheritsTestContainerViaBaseChain_ReturnsTestContainer()
    {
        var src = $$"""
            {{Stub(MSTestNs, "TestClass")}}
            [{{MSTestNs}}.TestClass] class Base { public virtual void Helper() {} }
            class Derived : Base { public void OwnHelper() {} }
            """;
        var method = GetMethod(src, "Derived", "OwnHelper");
        Assert.Equal(DeadCodeFilters.Reason.TestContainer, DeadCodeFilters.Classify(method));
    }

    [Theory]
    [InlineData("McpServerTool")]
    [InlineData("McpServerToolType")]
    public void Classify_McpAttribute_ReturnsMcpTool(string attrName)
    {
        var src = $$"""
            {{Stub(McpNs, attrName)}}
            class C { [{{McpNs}}.{{attrName}}] public void Execute() {} }
            """;
        var method = GetMethod(src, "C", "Execute");
        Assert.Equal(DeadCodeFilters.Reason.McpTool, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_McpServerToolTypeOnClass_FiltersClassAndMembers()
    {
        var src = $$"""
            {{Stub(McpNs, "McpServerToolType")}}
            {{Stub(McpNs, "McpServerTool")}}
            [{{McpNs}}.McpServerToolType] class MyTool {
                [{{McpNs}}.McpServerTool] public void Execute() {}
            }
            """;
        var type = GetType(src, "MyTool");
        var method = GetMethod(src, "MyTool", "Execute");
        Assert.Equal(DeadCodeFilters.Reason.McpTool, DeadCodeFilters.Classify(type));
        Assert.Equal(DeadCodeFilters.Reason.McpTool, DeadCodeFilters.Classify(method));
    }

    // The real BCL attributes, from the referenced runtime assemblies.
    [Theory]
    [InlineData("System.Runtime.CompilerServices.CompilerGenerated")]
    [InlineData("System.CodeDom.Compiler.GeneratedCode(\"gen\", \"1.0\")")]
    [InlineData("System.Diagnostics.DebuggerNonUserCode")]
    public void Classify_GeneratedAttribute_ReturnsGenerated(string attribute)
    {
        var src = $$"""
            class C { [{{attribute}}] public void M() {} }
            """;
        var method = GetMethod(src, "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.Generated, DeadCodeFilters.Classify(method));
    }

    [Theory]
    [InlineData(Mef1Ns, "Export")]
    [InlineData(Mef1Ns, "InheritedExport")]
    [InlineData(Mef1Ns, "Import")]
    [InlineData(Mef1Ns, "ImportMany")]
    [InlineData(Mef1Ns, "ImportingConstructor")]
    [InlineData(Mef2Ns, "Export")]
    [InlineData(Mef2Ns, "Import")]
    [InlineData(Mef2Ns, "ImportMany")]
    [InlineData(Mef2Ns, "ImportingConstructor")]
    public void Classify_CompositionAttribute_ReturnsComposition(string ns, string attrName)
    {
        var src = $$"""
            {{Stub(ns, attrName)}}
            class C { [{{ns}}.{{attrName}}] public void M() {} }
            """;
        var method = GetMethod(src, "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.Composition, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_FieldOffsetAttribute_ReturnsInterop()
    {
        var src = """
            namespace System.Runtime.InteropServices {
                class FieldOffsetAttribute : System.Attribute { public FieldOffsetAttribute(int o) {} }
                class StructLayoutAttribute : System.Attribute { public StructLayoutAttribute(int l) {} }
            }
            [System.Runtime.InteropServices.StructLayout(0)]
            struct S { [System.Runtime.InteropServices.FieldOffset(0)] public int X; }
            """;
        var field = GetField(src, "S", "X");
        Assert.Equal(DeadCodeFilters.Reason.Interop, DeadCodeFilters.Classify(field));
    }

    [Fact]
    public void Classify_FieldInStructLayout_ReturnsInterop()
    {
        var src = """
            namespace System.Runtime.InteropServices {
                class StructLayoutAttribute : System.Attribute { public StructLayoutAttribute(int l) {} }
            }
            [System.Runtime.InteropServices.StructLayout(0)]
            struct S { public int Plain; }
            """;
        var field = GetField(src, "S", "Plain");
        Assert.Equal(DeadCodeFilters.Reason.Interop, DeadCodeFilters.Classify(field));
    }

    // The real BCL attributes, from the referenced runtime assemblies.
    [Theory]
    [InlineData("[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]")]
    [InlineData("[System.Runtime.CompilerServices.InlineArray(4)]")]
    public void Classify_FieldInStructWithRealBclAttribute_ReturnsInterop(string attribute)
    {
        var src = $$"""
            {{attribute}} struct S { public int Element; }
            """;
        var field = GetField(src, "S", "Element");
        Assert.Equal(DeadCodeFilters.Reason.Interop, DeadCodeFilters.Classify(field));
    }

    [Fact]
    public void Classify_AttributeMatchesWithoutSuffix()
    {
        var src = $$"""
            {{Stub(XunitNs, "Fact")}}
            class C { [Xunit.Fact] public void M() {} }
            """;
        var method = GetMethod(src, "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.TestMethod, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_CustomAttributeInheritingFromKnown_ReturnsTestMethod()
    {
        var src = $$"""
            {{Stub(XunitNs, "Fact")}}
            namespace App { class MyFactAttribute : Xunit.FactAttribute {} }
            class C { [App.MyFact] public void M() {} }
            """;
        var method = GetMethod(src, "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.TestMethod, DeadCodeFilters.Classify(method));
    }

    // #649: the repro from the issue. An application's own attributes that share a framework
    // attribute's name hide nothing.
    [Theory]
    [InlineData("Acme.Jobs", "Unused")]
    [InlineData("Acme.Jobs", "AlsoUnused")]
    [InlineData("Acme.Orders", "Unused")]
    [InlineData("Acme.Plugin", "Unused")]
    [InlineData("Acme.Plain", "Unused")]
    public void Classify_ApplicationAttributesWithFrameworkNames_ReturnsNone(string typeName, string member)
    {
        var src = """
            namespace Acme
            {
                class TestAttribute : System.Attribute {}
                class CollectionAttribute : System.Attribute { public CollectionAttribute(string name) {} }
                class ExportAttribute : System.Attribute {}

                public class Jobs
                {
                    [Test] public void Unused() {}
                    public void AlsoUnused() {}
                }

                [Collection("orders")] public class Orders { public void Unused() {} }

                [Export] public class Plugin { public void Unused() {} }

                public class Plain { public void Unused() {} }
            }
            """;
        var method = GetMethod(src, typeName, member);
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    // Each filter's names, in a namespace that isn't the framework's: the global namespace, an
    // application namespace, and another framework's namespace that doesn't declare the name.
    [Theory]
    [InlineData("", "Fact")]
    [InlineData("App", "Test")]
    [InlineData("App", "Theory")]
    [InlineData("App", "SetUp")]
    [InlineData("App", "TestMethod")]
    [InlineData(XunitNs, "Test")]
    [InlineData(TUnitNs, "SetUp")]
    [InlineData("App", "Collection")]
    [InlineData("App", "TestFixture")]
    [InlineData("App", "McpServerTool")]
    [InlineData("App", "GeneratedCode")]
    [InlineData("App", "Export")]
    [InlineData("App", "Import")]
    [InlineData(Mef2Ns, "InheritedExport")]
    public void Classify_SameNamedAttributeOutsideItsFramework_ReturnsNone(string ns, string attrName)
    {
        var decl = $$"""class {{attrName}}Attribute : System.Attribute { public {{attrName}}Attribute(params object[] a) {} }""";
        var declared = ns.Length == 0 ? decl : "namespace " + ns + " { " + decl + " }";
        var usage = ns.Length == 0 ? attrName : ns + "." + attrName;
        var src = $$"""
            {{declared}}
            [{{usage}}] class C { [{{usage}}] public void M() {} }
            """;
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(GetType(src, "C")));
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(GetMethod(src, "C", "M")));
    }

    [Fact]
    public void Classify_SameNamedInteropAttributesOutsideInteropServices_ReturnsNone()
    {
        var src = """
            namespace App {
                class FieldOffsetAttribute : System.Attribute { public FieldOffsetAttribute(int o) {} }
                class StructLayoutAttribute : System.Attribute { public StructLayoutAttribute(int l) {} }
                class InlineArrayAttribute : System.Attribute { public InlineArrayAttribute(int l) {} }
                [StructLayout(0), InlineArray(2)] struct S { [FieldOffset(0)] public int X; }
            }
            """;
        var field = GetField(src, "App.S", "X");
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(field));
    }

    [Fact]
    public void Classify_AttributeNestedInClassOfFrameworkNamespace_ReturnsNone()
    {
        var src = """
            namespace Xunit
            {
                class Outer { public class FactAttribute : System.Attribute {} }
                class C { [Outer.Fact] public void M() {} }
            }
            """;
        var method = GetMethod(src, "Xunit.C", "M");
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_SubclassOfSameNamedAttributeOutsideItsFramework_ReturnsNone()
    {
        var src = """
            namespace App
            {
                class TestAttribute : System.Attribute {}
                class SlowTestAttribute : TestAttribute {}
                class C { [SlowTest] public void M() {} }
            }
            """;
        var method = GetMethod(src, "App.C", "M");
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_UnresolvedTestAttribute_ReturnsNone()
    {
        var method = GetMethod("class C { [Test] public void M() {} }", "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    /// <summary>A stand-in for a framework attribute class, so a test needs no package.</summary>
    private static string Stub(string ns, string name)
        => $$"""namespace {{ns}} { class {{name}}Attribute : System.Attribute { public {{name}}Attribute(params object[] a) {} } }""";

    [Theory]
    [InlineData("Benchmark")]
    [InlineData("GlobalSetup")]
    [InlineData("GlobalCleanup")]
    [InlineData("IterationSetup")]
    [InlineData("IterationCleanup")]
    [InlineData("Arguments")]
    [InlineData("ArgumentsSource")]
    [InlineData("BenchmarkCategory")]
    public void Classify_BenchmarkMethodAttribute_ReturnsBenchmark(string attrName)
    {
        var src = $$"""
            namespace BenchmarkDotNet.Attributes { class {{attrName}}Attribute : System.Attribute {} }
            class C { [BenchmarkDotNet.Attributes.{{attrName}}] public void M() {} }
            """;
        var method = GetMethod(src, "C", "M");
        Assert.Equal(DeadCodeFilters.Reason.Benchmark, DeadCodeFilters.Classify(method));
    }

    [Theory]
    [InlineData("Params")]
    [InlineData("ParamsSource")]
    [InlineData("ParamsAllValues")]
    public void Classify_BenchmarkParameterAttribute_ReturnsBenchmark(string attrName)
    {
        var src = $$"""
            namespace BenchmarkDotNet.Attributes { class {{attrName}}Attribute : System.Attribute {} }
            class C { [BenchmarkDotNet.Attributes.{{attrName}}] public int P { get; set; } }
            """;
        var property = GetType(src, "C").GetMembers("P").Single();
        Assert.Equal(DeadCodeFilters.Reason.Benchmark, DeadCodeFilters.Classify(property));
    }

    [Fact]
    public void Classify_BenchmarkCategoryOnClass_LeavesTheClassToIsBenchmarkType()
    {
        var src = """
            using BenchmarkDotNet.Attributes;
            namespace BenchmarkDotNet.Attributes { class BenchmarkCategoryAttribute : System.Attribute {} }
            [BenchmarkCategory] class C { public void M() {} }
            """;
        Assert.Equal("BenchmarkDotNet.Attributes.BenchmarkCategoryAttribute", GetType(src, "C").GetAttributes().Single().AttributeClass!.ToDisplayString());
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(GetType(src, "C")));
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(GetMethod(src, "C", "M")));
    }

    [Theory]
    [InlineData("Benchmark", "public void M() {}")]
    [InlineData("GlobalSetup", "public void M() {}")]
    [InlineData("GlobalCleanup", "public void M() {}")]
    [InlineData("IterationSetup", "public void M() {}")]
    [InlineData("IterationCleanup", "public void M() {}")]
    [InlineData("Arguments", "public void M() {}")]
    [InlineData("ArgumentsSource", "public void M() {}")]
    [InlineData("BenchmarkCategory", "public void M() {}")]
    [InlineData("Params", "public int M { get; set; }")]
    [InlineData("ParamsSource", "public int M { get; set; }")]
    [InlineData("ParamsAllValues", "public int M;")]
    public void Classify_SameNamedAttributeOutsideBenchmarkDotNet_ReturnsNone(string attrName, string member)
    {
        // An application can declare its own attribute with a BenchmarkDotNet name.
        var src = $$"""
            namespace Acme
            {
                class {{attrName}}Attribute : System.Attribute {}
                class C { [{{attrName}}] {{member}} }
            }
            """;
        var symbol = GetType(src, "Acme.C").GetMembers("M").Single();
        Assert.Equal("Acme." + attrName + "Attribute", symbol.GetAttributes().Single().AttributeClass!.ToDisplayString());
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(symbol));
    }

    [Theory]
    [InlineData("")]
    [InlineData("BenchmarkDotNet")]
    [InlineData("BenchmarkDotNet.Attributes.Custom")]
    [InlineData("Acme.BenchmarkDotNet.Attributes")]
    public void Classify_BenchmarkAttributeInOtherNamespace_ReturnsNone(string ns)
    {
        // Only the exact namespace counts, not one that contains it or ends with it.
        var decl = "class BenchmarkAttribute : System.Attribute {} class C { [Benchmark] public void M() {} }";
        var src = ns.Length == 0 ? decl : $"namespace {ns} {{ {decl} }}";
        var prefix = ns.Length == 0 ? "" : ns + ".";
        var method = GetMethod(src, prefix + "C", "M");
        Assert.Equal(prefix + "BenchmarkAttribute", method.GetAttributes().Single().AttributeClass!.ToDisplayString());
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_BenchmarkAttributeNestedInClassOfBenchmarkNamespace_ReturnsNone()
    {
        // BenchmarkDotNet's attributes are top-level classes; a nested one of the same name isn't one.
        var src = """
            namespace BenchmarkDotNet.Attributes
            {
                class Outer { public class BenchmarkAttribute : System.Attribute {} }
                class C { [Outer.Benchmark] public void M() {} }
            }
            """;
        var method = GetMethod(src, "BenchmarkDotNet.Attributes.C", "M");
        Assert.Equal("BenchmarkDotNet.Attributes.Outer.BenchmarkAttribute", method.GetAttributes().Single().AttributeClass!.ToDisplayString());
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_SubclassOfSameNamedAttributeOutsideBenchmarkDotNet_ReturnsNone()
    {
        var src = """
            namespace Acme
            {
                class BenchmarkAttribute : System.Attribute {}
                class FastBenchmarkAttribute : BenchmarkAttribute {}
                class C { [FastBenchmark] public void M() {} }
            }
            """;
        var method = GetMethod(src, "Acme.C", "M");
        Assert.Equal("Acme.FastBenchmarkAttribute", method.GetAttributes().Single().AttributeClass!.ToDisplayString());
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_UnresolvedBenchmarkAttribute_ReturnsNone()
    {
        // Without a reference that declares it, the attribute can't be shown to be BenchmarkDotNet's.
        var src = """
            using BenchmarkDotNet.Attributes;
            class C { [Benchmark] public void M() {} }
            """;
        var method = GetMethod(src, "C", "M");
        Assert.Equal(TypeKind.Error, method.GetAttributes().Single().AttributeClass!.TypeKind);
        Assert.Equal(DeadCodeFilters.Reason.None, DeadCodeFilters.Classify(method));
    }

    [Fact]
    public void Classify_AliasOrSubclassOfBenchmarkDotNetAttribute_ReturnsBenchmark()
    {
        var src = """
            using B = BenchmarkDotNet.Attributes.BenchmarkAttribute;
            namespace BenchmarkDotNet.Attributes
            {
                class BenchmarkAttribute : System.Attribute {}
                class ParamsAttribute : System.Attribute {}
            }
            namespace Acme
            {
                class MyBenchmarkAttribute : BenchmarkDotNet.Attributes.BenchmarkAttribute {}
                class MyParamsAttribute : BenchmarkDotNet.Attributes.ParamsAttribute {}
                class C
                {
                    [B] public void Aliased() {}
                    [MyBenchmark] public void Subclassed() {}
                    [MyParams] public int P { get; set; }
                }
            }
            """;
        var type = GetType(src, "Acme.C");
        Assert.Equal(DeadCodeFilters.Reason.Benchmark, DeadCodeFilters.Classify(type.GetMembers("Aliased").Single()));
        Assert.Equal(DeadCodeFilters.Reason.Benchmark, DeadCodeFilters.Classify(type.GetMembers("Subclassed").Single()));
        Assert.Equal(DeadCodeFilters.Reason.Benchmark, DeadCodeFilters.Classify(type.GetMembers("P").Single()));
    }

    [Fact]
    public void IsBenchmarkType_SameNamedAttributeOutsideBenchmarkDotNet_ReturnsFalse()
    {
        var src = """
            namespace Acme
            {
                class BenchmarkAttribute : System.Attribute {}
                public class Runner { [Benchmark] public void Run() {} }
                public class Group { public class Inner { [Benchmark] public void Run() {} } }
            }
            """;
        var runner = GetType(src, "Acme.Runner");
        Assert.Equal("Acme.BenchmarkAttribute", runner.GetMembers("Run").Single().GetAttributes().Single().AttributeClass!.ToDisplayString());
        Assert.False(DeadCodeFilters.IsBenchmarkType(runner));
        Assert.False(DeadCodeFilters.IsBenchmarkType(GetType(src, "Acme.Group")));
    }

    [Fact]
    public void IsBenchmarkType_AliasOrSubclassOfBenchmarkAttribute_ReturnsTrue()
    {
        var src = """
            using B = BenchmarkDotNet.Attributes.BenchmarkAttribute;
            namespace BenchmarkDotNet.Attributes { class BenchmarkAttribute : System.Attribute {} }
            namespace Acme
            {
                class MyBenchmarkAttribute : BenchmarkDotNet.Attributes.BenchmarkAttribute {}
                public class Aliased { [B] public void Run() {} }
                public class Subclassed { [MyBenchmark] public void Run() {} }
            }
            """;
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "Acme.Aliased")));
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "Acme.Subclassed")));
    }

    [Fact]
    public void IsBenchmarkType_TypeWithBenchmarkMethodOrDerivedFromOne_ReturnsTrue()
    {
        var src = """
            using BenchmarkDotNet.Attributes;
            namespace BenchmarkDotNet.Attributes { class BenchmarkAttribute : System.Attribute {} }
            abstract class BaseBenchmarks { [Benchmark] public void Run() {} }
            class DerivedBenchmarks : BaseBenchmarks {}
            class Plain { public void M() {} }
            """;
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "BaseBenchmarks")));
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "DerivedBenchmarks")));
        Assert.False(DeadCodeFilters.IsBenchmarkType(GetType(src, "Plain")));
    }

    [Fact]
    public void IsBenchmarkType_TypeGroupingPublicNestedBenchmarks_ReturnsTrue()
    {
        var src = """
            using BenchmarkDotNet.Attributes;
            namespace BenchmarkDotNet.Attributes { class BenchmarkAttribute : System.Attribute {} }
            public class Group { public class Inner { [Benchmark] public void Run() {} } }
            public class Outer { public class Middle { public class Inner { [Benchmark] public void Run() {} } } }
            """;
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "Group")));
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "Outer")));
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "Outer+Middle")));
    }

    [Theory]
    [InlineData("private")]
    [InlineData("protected")]
    [InlineData("internal")]
    [InlineData("protected internal")]
    [InlineData("private protected")]
    public void IsBenchmarkType_TypeWhoseOnlyNestedBenchmarkIsNotPublic_ReturnsFalse(string accessibility)
    {
        // BenchmarkDotNet v0.15.8 CompilationValidator rejects a benchmark in a non-visible class:
        // "all declaring types must be public". So the nested class never runs, and Host doesn't
        // count as grouping it. Inner's own accessibility is left to includeInternal, as for a
        // top-level class, so Inner itself is still a benchmark type here.
        var src = $$"""
            using BenchmarkDotNet.Attributes;
            namespace BenchmarkDotNet.Attributes { class BenchmarkAttribute : System.Attribute {} }
            public class Host { {{accessibility}} class Inner { [Benchmark] public void Run() {} } }
            """;
        Assert.False(DeadCodeFilters.IsBenchmarkType(GetType(src, "Host")));
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "Host+Inner")));
    }

    [Fact]
    public void IsBenchmarkType_BenchmarkInsideNonPublicClass_ReturnsFalse()
    {
        // Inner is public, but a containing type isn't, so BenchmarkDotNet rejects it too.
        var src = """
            using BenchmarkDotNet.Attributes;
            namespace BenchmarkDotNet.Attributes { class BenchmarkAttribute : System.Attribute {} }
            public class Host { private class Mid { public class Inner { [Benchmark] public void Run() {} } } }
            public class Visible { [Benchmark] public void Run() {} }
            """;
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "Visible")));
        Assert.False(DeadCodeFilters.IsBenchmarkType(GetType(src, "Host")));
        Assert.False(DeadCodeFilters.IsBenchmarkType(GetType(src, "Host+Mid")));
        Assert.False(DeadCodeFilters.IsBenchmarkType(GetType(src, "Host+Mid+Inner")));
    }

    [Fact]
    public void IsBenchmarkType_DerivedFromTypeGroupingBenchmarks_ReturnsFalse()
    {
        // The nested benchmark class belongs to the base type that declares it, not to the derived one.
        var src = """
            using BenchmarkDotNet.Attributes;
            namespace BenchmarkDotNet.Attributes { class BenchmarkAttribute : System.Attribute {} }
            public class BaseGroup { public class Inner { [Benchmark] public void Run() {} } }
            public class Derived : BaseGroup {}
            """;
        Assert.True(DeadCodeFilters.IsBenchmarkType(GetType(src, "BaseGroup")));
        Assert.False(DeadCodeFilters.IsBenchmarkType(GetType(src, "Derived")));
    }

    [Theory]
    [InlineData("[ArgumentsSource(\"Data\")]", "C.Data")]
    [InlineData("[ArgumentsSource(nameof(Data))]", "C.Data")]
    [InlineData("[ArgumentsSourceAttribute(\"Data\")]", "C.Data")]
    [InlineData("[BenchmarkDotNet.Attributes.ArgumentsSource(\"Data\")]", "C.Data")]
    [InlineData("[global::BenchmarkDotNet.Attributes.ArgumentsSource(\"Data\")]", "C.Data")]
    [InlineData("[ArgumentsSource(DataName)]", "C.Data")]
    [InlineData("[ArgumentsSource(\"Inherited\")]", "Base.Inherited")]
    [InlineData("[ArgumentsSource(typeof(Other), \"Values\")]", "Other.Values")]
    [InlineData("[Source(\"Data\")]", "C.Data")]
    [InlineData("[ArgumentsSource(\"Data\", Priority = 1)]", "C.Data")]
    [InlineData("[ArgumentsSource(name: \"Values\", type: typeof(Other))]", "Other.Values")]
    [InlineData("[ArgumentsSource(typeof(Other), \"Values\", Priority = 1)]", "Other.Values")]
    [InlineData("[MySource(\"Data\")]", "C.Data")]
    [InlineData("[MySourceAttribute(\"Data\")]", "C.Data")]
    [InlineData("[MySource(typeof(Other), \"Values\")]", "Other.Values")]
    [InlineData("[DeeperSource(\"Data\")]", "C.Data")]
    [InlineData("[MySource(\"Data\", Priority = 1)]", "C.Data")]
    [InlineData("[TaggedSource(\"Data\", \"tag\")]", "C.Data")]
    [InlineData("[TaggedSource(\"Data\")]", "C.Data")]
    [InlineData("[TaggedSource(\"Data\", null)]", "C.Data")]
    [InlineData("[TypeTaggedSource(typeof(Other), \"Data\")]", "C.Data")]
    [InlineData("[TypeTaggedSource(typeof(Other), \"Values\")]", "Other.Values")]
    [InlineData("[SourceOf<Other>(\"Values\")]", "Other.Values")]
    [InlineData("[OtherSource(\"Values\")]", "Other.Values")]
    [InlineData("[Sources<Other>.From(\"Values\")]", "Other.Values")]
    [InlineData("[NestedOtherSource(\"Values\")]", "Other.Values")]
    [InlineData("[SourceOf<Other>(\"Data\")]", "C.Data")]
    [InlineData("[OrderedSource(\"Data\", 1, Order.First)]", "C.Data")]
    [InlineData("[ArgumentsSource(null, \"Data\")]", "C.Data")]
    public void AddBenchmarkSourceMembers_ResolvesTheNamedMember(string attribute, string expected)
    {
        var referenced = CollectSourceMembers(attribute);
        Assert.Equal([expected], referenced);
    }

    [Fact]
    public void AddBenchmarkSourceMembers_SubclassWithSeveralStrings_TakesEachAsACandidateName()
    {
        // Which argument the subclass forwards to the base constructor is not in the attribute data.
        var referenced = CollectSourceMembers("[LabeledSource(\"Data\", \"Inherited\")]");
        Assert.Equal(["Base.Inherited", "C.Data"], referenced.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    [Fact]
    public void AddBenchmarkSourceMembers_SubclassStringArray_TakesEachElementAsACandidateName()
    {
        // A params array is read element by element: reading an array constant's Value throws.
        var referenced = CollectSourceMembers("[TaggedSource(\"Data\", \"Inherited\", \"tag\")]");
        Assert.Equal(["Base.Inherited", "C.Data"], referenced.Order(StringComparer.Ordinal), StringComparer.Ordinal);
    }

    [Fact]
    public void AddBenchmarkSourceMembers_DirectAttributeWithType_LooksOnlyInThatType()
    {
        // BenchmarkDotNet's own constructor stores the typeof type, so C.Data is not the source here.
        Assert.Empty(CollectSourceMembers("[ArgumentsSource(typeof(Other), \"Data\")]"));
    }

    [Fact]
    public void AddBenchmarkSourceMembers_DirectAttributeWithArrayType_NamesNoMember()
    {
        // BenchmarkDotNet looks in int[] and finds no Data there, so C.Data is not the source.
        Assert.Empty(CollectSourceMembers("[ArgumentsSource(typeof(int[]), \"Data\")]"));
    }

    [Fact]
    public void AddBenchmarkSourceMembers_UnresolvedAttribute_NamesNoMember()
    {
        var src = """
            class C
            {
                [Missing("Data")] public void M(int value) {}
                public int[] Data() => new int[0];
            }
            """;
        Assert.Empty(CollectSourceMembersOf(src));
    }

    [Fact]
    public void AddBenchmarkSourceMembers_SameNamedAttributeOutsideBenchmarkDotNet_NamesNoMember()
    {
        var src = """
            namespace Other.Attributes
            {
                class ArgumentsSourceAttribute : System.Attribute { public ArgumentsSourceAttribute(string name) {} }
                class ParamsSourceAttribute : System.Attribute { public ParamsSourceAttribute(string name) {} }
            }
            namespace N
            {
                using Other.Attributes;
                class C
                {
                    [ParamsSource("Values")] public int Size { get; set; }
                    public int[] Values => new int[0];
                    [ArgumentsSource("Data")] public void M(int value) {}
                    public int[] Data() => new int[0];
                }
            }
            """;
        Assert.Empty(CollectSourceMembersOf(src));
    }

    [Fact]
    public void AddBenchmarkSourceMembers_ParamsSourceSubclass_ResolvesTheNamedMember()
    {
        var src = """
            namespace BenchmarkDotNet.Attributes
            {
                abstract class PriorityAttribute : System.Attribute { public int Priority { get; set; } }
                class ParamsSourceAttribute : PriorityAttribute { public ParamsSourceAttribute(string name) {} }
            }
            namespace N
            {
                class SizesAttribute : BenchmarkDotNet.Attributes.ParamsSourceAttribute
                {
                    public SizesAttribute(string name) : base(name) {}
                }
                class C
                {
                    [Sizes("Values")] public int Size { get; set; }
                    public int[] Values => new int[0];
                }
            }
            """;
        Assert.Equal(["C.Values"], CollectSourceMembersOf(src));
    }

    // BenchmarkDotNet's GetValidValuesForParamsSource takes the first public method with the name
    // in the type and then its base types, and only then the first property with a public getter.
    // It never reads a field. Each case declares Data in Base, in Derived, or in both.
    [Theory]
    [InlineData("public int[] Data() => new int[0];", "private new int[] Data = new int[0];", "Base.Data")]
    [InlineData("public int[] Data() => new int[0];", "public new int[] Data => new int[0];", "Base.Data")]
    [InlineData("public int[] Data => new int[0];", "private new int[] Data() => new int[0];", "Base.Data")]
    [InlineData("public int[] Data => new int[0];", "public new int[] Data { private get => new int[0]; set {} }", "Base.Data")]
    [InlineData("public virtual int[] Data() => new int[0];", "public override int[] Data() => new int[0];", "Derived.Data")]
    [InlineData("", "public static int[] Data() => new int[0];", "Derived.Data")]
    [InlineData("", "public static int[] Data => new int[0];", "Derived.Data")]
    [InlineData("public int[] Data() => new int[0];", "", "Base.Data")]
    [InlineData("", "public int[] Data { get => new int[0]; private set {} }", "Derived.Data")]
    public void AddBenchmarkSourceMembers_PicksTheProviderBenchmarkDotNetPicks(string baseBody, string derivedBody, string expected)
    {
        Assert.Equal([expected], CollectProviders(baseBody, derivedBody));
    }

    [Theory]
    [InlineData("public int[] Data = new int[0];")]
    [InlineData("public static int[] Data = new int[0];")]
    [InlineData("private int[] Data() => new int[0];")]
    [InlineData("internal int[] Data() => new int[0];")]
    [InlineData("protected int[] Data() => new int[0];")]
    [InlineData("protected internal int[] Data() => new int[0];")]
    [InlineData("private int[] Data => new int[0];")]
    [InlineData("internal int[] Data => new int[0];")]
    [InlineData("public int[] Data { protected get => new int[0]; set {} }")]
    [InlineData("public int[] Data { set {} }")]
    public void AddBenchmarkSourceMembers_NoPublicMethodOrGetter_AddsNothing(string derivedBody)
    {
        Assert.Empty(CollectProviders("", derivedBody));
    }

    [Theory]
    [InlineData("[ArgumentsSource(\"Missing\")]")]
    [InlineData("[ArgumentsSource]")]
    [InlineData("[ArgumentsSource(NotConstant)]")]
    [InlineData("[Arguments(\"Data\")]")]
    public void AddBenchmarkSourceMembers_NamesNoMember_AddsNothing(string attribute)
    {
        Assert.Empty(CollectSourceMembers(attribute));
    }

    [Fact]
    public void AddBenchmarkSourceMembers_InheritedSource_ResolvesInTheConcreteType()
    {
        var src = """
            namespace BenchmarkDotNet.Attributes
            {
                abstract class PriorityAttribute : System.Attribute { public int Priority { get; set; } }
                class ArgumentsSourceAttribute : PriorityAttribute { public ArgumentsSourceAttribute(string name) {} }
                class ParamsSourceAttribute : PriorityAttribute { public ParamsSourceAttribute(string name) {} }
            }
            namespace N
            {
                using BenchmarkDotNet.Attributes;
                abstract class Base
                {
                    [ParamsSource("Sizes")] public int Size { get; set; }
                    [ArgumentsSource("Data")] public void Run(int value) {}
                }
                class Derived : Base
                {
                    public int[] Sizes => new int[0];
                    public int[] Data() => new int[0];
                }
            }
            """;
        Assert.Equal(
            ["Derived.Data", "Derived.Sizes"],
            CollectSourceMembersOf(src).Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    [Fact]
    public void AddBenchmarkSourceMembers_SourceInGenericBase_ResolvesInEachConcreteType()
    {
        var src = """
            namespace BenchmarkDotNet.Attributes
            {
                class ArgumentsSourceAttribute : System.Attribute { public ArgumentsSourceAttribute(string name) {} }
            }
            namespace N
            {
                using BenchmarkDotNet.Attributes;
                abstract class Base<T> { [ArgumentsSource("Data")] public void Run(T value) {} }
                class IntBenchmarks : Base<int> { public int[] Data() => new int[0]; }
                class StringBenchmarks : Base<string> { public string[] Data() => new string[0]; }
            }
            """;
        Assert.Equal(
            ["IntBenchmarks.Data", "StringBenchmarks.Data"],
            CollectSourceMembersOf(src).Order(StringComparer.Ordinal),
            StringComparer.Ordinal);
    }

    // --- TUnit data sources and hooks (issue 656) ---

    private const string TUnitStubs = """
        namespace TUnit.Core
        {
            public enum HookType { Test, Class, Assembly }
            public class BeforeAttribute : System.Attribute { public BeforeAttribute(HookType t) {} }
            public class AfterEveryAttribute : System.Attribute { public AfterEveryAttribute(HookType t) {} }
            public class ClassDataSourceAttribute<T> : System.Attribute {}
            public class MethodDataSourceAttribute : System.Attribute
            {
                public MethodDataSourceAttribute(string methodNameProvidingDataSource) {}
                public MethodDataSourceAttribute(System.Type classProvidingDataSource, string methodNameProvidingDataSource) {}
                public object[] Arguments { get; set; }
            }
            public class MethodDataSourceAttribute<T> : MethodDataSourceAttribute
            {
                public MethodDataSourceAttribute(string methodNameProvidingDataSource) : base(typeof(T), methodNameProvidingDataSource) {}
            }
            public class InstanceMethodDataSourceAttribute : MethodDataSourceAttribute
            {
                public InstanceMethodDataSourceAttribute(string methodNameProvidingDataSource) : base(methodNameProvidingDataSource) {}
            }
        }
        """;

    // A global hook class holds hooks only, and no [Test]: TUnit still runs them.
    [Fact]
    public void Classify_TUnitHookInClassWithoutTests_ReturnsTestMethod()
    {
        var src = TUnitStubs + """
            namespace N
            {
                using TUnit.Core;
                static class GlobalHooks
                {
                    [Before(HookType.Assembly)] public static void Start() {}
                    [AfterEvery(HookType.Test)] public static void Each() {}
                }
            }
            """;
        Assert.Equal(DeadCodeFilters.Reason.TestMethod, DeadCodeFilters.Classify(GetMethod(src, "N.GlobalHooks", "Start")));
        Assert.Equal(DeadCodeFilters.Reason.TestMethod, DeadCodeFilters.Classify(GetMethod(src, "N.GlobalHooks", "Each")));
    }

    [Fact]
    public void Classify_TUnitGenericClassDataSource_ReturnsTestMethod()
    {
        var src = TUnitStubs + """
            namespace N { class Db {} class C { [TUnit.Core.ClassDataSource<Db>] public void M(Db db) {} } }
            """;
        Assert.Equal(DeadCodeFilters.Reason.TestMethod, DeadCodeFilters.Classify(GetMethod(src, "N.C", "M")));
    }

    [Theory]
    [InlineData("""[MethodDataSource("Data")]""", "Tests.Data")]
    [InlineData("""[InstanceMethodDataSource("Data")]""", "Tests.Data")]
    [InlineData("""[MethodDataSource(typeof(Shared), "Rows")]""", "Shared.Rows")]
    [InlineData("""[MethodDataSource<Shared>("Rows")]""", "Shared.Rows")]
    [InlineData("""[MethodDataSource(typeof(Shared), "Cases", Arguments = new object[] { "label" })]""", "Shared.Cases")]
    public void AddSourceMembers_TUnitMethodDataSource_NamesTheMember(string attribute, string expected)
    {
        var src = TUnitStubs + $$"""
            namespace N
            {
                using TUnit.Core;
                class Shared
                {
                    public static int[] Rows() => new int[0];
                    public static int[] Cases => new int[0];
                    public static int[] Unused() => new int[0];
                }
                class Tests
                {
                    public int[] Data() => new int[0];
                    {{attribute}} public void Run(int value) {}
                }
            }
            """;
        Assert.Contains(expected, CollectSourceMembersOf(src));
        Assert.DoesNotContain("Shared.Unused", CollectSourceMembersOf(src));
    }

    // TUnit's source generator calls the member itself, so any member kind and accessibility counts,
    // on the class for its constructor, on a property and on a parameter too.
    [Fact]
    public void AddSourceMembers_TUnitMethodDataSourceOnClassPropertyAndParameter_NamesEveryKindOfMember()
    {
        var src = TUnitStubs + """
            namespace N
            {
                using TUnit.Core;
                class Shared
                {
                    internal static int[] ForClass() => new int[0];
                    private static readonly int[] ForProperty = new int[0];
                    internal static int[] ForParameter { get; } = new int[0];
                }
                [MethodDataSource(typeof(Shared), "ForClass")]
                class Tests
                {
                    public Tests(int value) {}
                    [MethodDataSource(typeof(Shared), "ForProperty")] public int Injected { get; set; }
                    public void Run([MethodDataSource(typeof(Shared), "ForParameter")] int value) {}
                }
            }
            """;
        Assert.Equal(
            ["Shared.ForClass", "Shared.ForParameter", "Shared.ForProperty"],
            CollectSourceMembersOf(src).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AddSourceMembers_TUnitMethodDataSourceInBaseClass_NamesTheMemberOfTheDerivedClass()
    {
        var src = TUnitStubs + """
            namespace N
            {
                using TUnit.Core;
                abstract class Base { [MethodDataSource("Data")] public void Run(int value) {} }
                class Derived : Base { public static int[] Data() => new int[0]; }
            }
            """;
        Assert.Equal(["Derived.Data"], CollectSourceMembersOf(src));
    }

    // TUnit's own attribute with a source type searches that type only, not the test class.
    [Theory]
    [InlineData("""[MethodDataSource(typeof(Shared), "Data")]""")]
    [InlineData("""[MethodDataSource<Shared>("Data")]""")]
    public void AddSourceMembers_TUnitMethodDataSourceWithSourceType_DoesNotNameTheTestClassMember(string attribute)
    {
        var src = TUnitStubs + $$"""
            namespace N
            {
                using TUnit.Core;
                class Shared { public static int[] Data() => new int[0]; }
                class C
                {
                    public static int[] Data() => new int[0];
                    {{attribute}} public void Run(int value) {}
                }
            }
            """;
        Assert.Equal(["Shared.Data"], CollectSourceMembersOf(src));
    }

    // TUnit resolves an overload by its argument types through inherited members, so a derived
    // overload doesn't hide the base one it may pick.
    [Fact]
    public void AddSourceMembers_TUnitMethodDataSource_NamesBaseOverloadsBehindADerivedOne()
    {
        var src = TUnitStubs + """
            namespace N
            {
                using TUnit.Core;
                class SharedBase { public static int[] Data() => new int[0]; }
                class SharedDerived : SharedBase { public static int[] Data(int seed) => new int[0]; }
                class C { [MethodDataSource(typeof(SharedDerived), "Data")] public void Run(int value) {} }
            }
            """;
        Assert.Equal(
            ["SharedBase.Data", "SharedDerived.Data"],
            CollectSourceMembersOf(src).Order(StringComparer.Ordinal));
    }

    // A subclass may forward any argument, so its strings are looked up in the test class and in
    // every type argument of the attribute class, its base classes and the classes it is nested in.
    [Theory]
    [InlineData("""[FromSource<Shared>("Rows")]""")]
    [InlineData("""[Outer<Shared>.Source("Rows")]""")]
    public void AddSourceMembers_TUnitMethodDataSourceSubclass_NamesTheMemberInEveryCandidateType(string attribute)
    {
        var src = TUnitStubs + $$"""
            namespace N
            {
                using TUnit.Core;
                class FromSource<T> : MethodDataSourceAttribute<T> { public FromSource(string name) : base(name) {} }
                class Outer<T>
                {
                    public class Source : MethodDataSourceAttribute { public Source(string name) : base(typeof(T), name) {} }
                }
                class Shared { public static int[] Rows() => new int[0]; }
                class Tests
                {
                    public static int[] Rows() => new int[0];
                    {{attribute}} public void Run(int value) {}
                }
            }
            """;
        Assert.Equal(
            ["Shared.Rows", "Tests.Rows"],
            CollectSourceMembersOf(src).Order(StringComparer.Ordinal));
    }

    // A source type that is not a named type, such as an array, has no members to call, and TUnit's
    // own attribute does not fall back to the test class then.
    [Fact]
    public void AddSourceMembers_TUnitMethodDataSourceWithArraySourceType_NamesNoMember()
    {
        var src = TUnitStubs + """
            namespace N
            {
                using TUnit.Core;
                class Tests
                {
                    public static int[] Data() => new int[0];
                    [MethodDataSource(typeof(int[]), "Data")] public void Run(int value) {}
                }
            }
            """;
        Assert.Empty(CollectSourceMembersOf(src));
    }

    [Fact]
    public void AddSourceMembers_TUnitMethodDataSourceNamingANestedType_NamesNoMember()
    {
        var src = TUnitStubs + """
            namespace N
            {
                using TUnit.Core;
                class Shared { public class Data {} }
                class Tests { [MethodDataSource(typeof(Shared), "Data")] public void Run(int value) {} }
            }
            """;
        Assert.Empty(CollectSourceMembersOf(src));
    }

    [Fact]
    public void AddSourceMembers_SameNamedMethodDataSourceOutsideTUnit_NamesNoMember()
    {
        var src = """
            namespace App
            {
                class MethodDataSourceAttribute : System.Attribute { public MethodDataSourceAttribute(string name) {} }
                class Tests
                {
                    public static int[] Data() => new int[0];
                    [MethodDataSource("Data")] public void Run(int value) {}
                }
            }
            """;
        Assert.Empty(CollectSourceMembersOf(src));
    }

    // --- Helpers ---

    private static List<string> CollectSourceMembers(string attribute)
    {
        var src = $$"""
            namespace BenchmarkDotNet.Attributes
            {
                abstract class PriorityAttribute : System.Attribute { public int Priority { get; set; } }
                class ArgumentsSourceAttribute : PriorityAttribute
                {
                    public ArgumentsSourceAttribute() {}
                    public ArgumentsSourceAttribute(string name) {}
                    public ArgumentsSourceAttribute(System.Type type, string name) {}
                }
                class ArgumentsAttribute : System.Attribute { public ArgumentsAttribute(params object[] values) {} }
            }
            namespace N
            {
                using BenchmarkDotNet.Attributes;
                using Source = BenchmarkDotNet.Attributes.ArgumentsSourceAttribute;
                class MySourceAttribute : ArgumentsSourceAttribute
                {
                    public MySourceAttribute(string name) : base(name) {}
                    public MySourceAttribute(System.Type type, string name) : base(type, name) {}
                }
                class DeeperSourceAttribute : MySourceAttribute { public DeeperSourceAttribute(string name) : base(name) {} }
                class LabeledSourceAttribute : ArgumentsSourceAttribute
                {
                    public LabeledSourceAttribute(string name, string label) : base(name) {}
                }
                class TaggedSourceAttribute : ArgumentsSourceAttribute
                {
                    public TaggedSourceAttribute(string name, params string[] tags) : base(name) {}
                }
                class TypeTaggedSourceAttribute : ArgumentsSourceAttribute
                {
                    public TypeTaggedSourceAttribute(System.Type tag, string name) : base(name) {}
                }
                class SourceOfAttribute<T> : ArgumentsSourceAttribute
                {
                    public SourceOfAttribute(string name) : base(typeof(T), name) {}
                }
                class OtherSourceAttribute : SourceOfAttribute<Other>
                {
                    public OtherSourceAttribute(string name) : base(name) {}
                }
                class Sources<T>
                {
                    public class FromAttribute : ArgumentsSourceAttribute
                    {
                        public FromAttribute(string name) : base(typeof(T), name) {}
                    }
                }
                class NestedOtherSourceAttribute : Sources<Other>.FromAttribute
                {
                    public NestedOtherSourceAttribute(string name) : base(name) {}
                }
                enum Order { First }
                class OrderedSourceAttribute : ArgumentsSourceAttribute
                {
                    public OrderedSourceAttribute(string name, int rank, Order order) : base(name) {}
                }
                class Base { public int[] Inherited() => new int[0]; }
                class Other { public static int[] Values() => new int[0]; }
                class C : Base
                {
                    const string DataName = "Data";
                    public static string NotConstant = "Data";
                    public int[] Data() => new int[0];
                    {{attribute}} public void M(int value) {}
                }
            }
            """;
        return CollectSourceMembersOf(src);
    }

    private static List<string> CollectProviders(string baseBody, string derivedBody)
    {
        var src = $$"""
            namespace BenchmarkDotNet.Attributes
            {
                class ArgumentsSourceAttribute : System.Attribute { public ArgumentsSourceAttribute(string name) {} }
            }
            namespace N
            {
                using BenchmarkDotNet.Attributes;
                class Base { {{baseBody}} }
                class Derived : Base
                {
                    {{derivedBody}}
                    [ArgumentsSource("Data")] public void Run(int value) {}
                }
            }
            """;
        return CollectSourceMembersOf(src);
    }

    [Fact]
    public void AddSourceMembers_SourceAttributeNestedInClassOfBenchmarkNamespace_NamesNoMember()
    {
        // Only the top-level ArgumentsSourceAttribute is BenchmarkDotNet's; the nested one names nothing.
        var src = """
            namespace BenchmarkDotNet.Attributes
            {
                class ArgumentsSourceAttribute : System.Attribute { public ArgumentsSourceAttribute(string name) {} }
                class Outer { public class ArgumentsSourceAttribute : System.Attribute { public ArgumentsSourceAttribute(string name) {} } }
                class C
                {
                    [Outer.ArgumentsSource("Nested")] public void FromNested(int v) {}
                    [ArgumentsSource("TopLevel")] public void FromTopLevel(int v) {}
                    public int[] Nested() => new int[0];
                    public int[] TopLevel() => new int[0];
                }
            }
            """;
        Assert.Equal(["C.TopLevel"], CollectSourceMembersOf(src));
    }

    private static List<string> CollectSourceMembersOf(string src)
    {
        var compilation = Compile(src);
        var into = new HashSet<ISymbol>(SymbolEqualityComparer.Default);
        var sources = new DeadCodeFilters.SourceMembers();

        foreach (var type in SymbolResolver.GetAllTypes(compilation.Assembly.GlobalNamespace))
            sources.AddSourceMembers(type, into);

        return into
            .Select(s => $"{s.ContainingType.Name}.{s.Name}")
            .Distinct(StringComparer.Ordinal)
            .ToList();
    }

    private static INamedTypeSymbol GetType(string source, string typeName)
    {
        var compilation = Compile(source);
        return compilation.GetTypeByMetadataName(typeName)
            ?? throw new InvalidOperationException($"Type {typeName} not found");
    }

    private static IMethodSymbol GetMethod(string source, string typeName, string methodName)
    {
        var type = GetType(source, typeName);
        return type.GetMembers(methodName).OfType<IMethodSymbol>().First();
    }

    private static IFieldSymbol GetField(string source, string typeName, string fieldName)
    {
        var type = GetType(source, typeName);
        return type.GetMembers(fieldName).OfType<IFieldSymbol>().First();
    }

    private static CSharpCompilation Compile(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var refs = AppDomain.CurrentDomain.GetAssemblies()
            .Where(a => !a.IsDynamic && !string.IsNullOrEmpty(a.Location))
            .Select(a => MetadataReference.CreateFromFile(a.Location))
            .Cast<MetadataReference>()
            .ToList();
        return CSharpCompilation.Create("Test", new[] { tree }, refs);
    }
}
