using System.Diagnostics.CodeAnalysis;
using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Tools;

internal static class DeadCodeFilters
{
    public enum Reason
    {
        None,
        TestMethod,
        TestContainer,
        McpTool,
        Generated,
        Composition,
        Interop,
        Benchmark,
    }

    private static readonly string[] TestMethodAttributes =
    [
        // xUnit
        "Fact", "Theory", "InlineData", "MemberData", "ClassData",
        // NUnit
        "Test", "TestCase", "TestCaseSource", "Values", "ValueSource", "Range",
        "Random", "Combinatorial", "Pairwise", "Sequential",
        "Datapoint", "DatapointSource",
        "SetUp", "TearDown", "OneTimeSetUp", "OneTimeTearDown",
        // MSTest
        "TestMethod", "DataTestMethod", "DataRow", "DynamicData",
        "TestInitialize", "TestCleanup",
        "ClassInitialize", "ClassCleanup",
        "AssemblyInitialize", "AssemblyCleanup",
    ];

    private static readonly string[] TestContainerAttributes =
    [
        "TestClass", "TestFixture", "TestFixtureSource",
        "Collection", "CollectionDefinition",
    ];

    private static readonly string[] McpAttributes =
    [
        "McpServerTool", "McpServerToolType",
    ];

    // BenchmarkDotNet, namespace BenchmarkDotNet.Attributes
    private static readonly string[] BenchmarkAttributes =
    [
        "Benchmark", "GlobalSetup", "GlobalCleanup", "IterationSetup", "IterationCleanup",
        "Params", "ParamsSource", "ParamsAllValues", "Arguments", "ArgumentsSource",
        "BenchmarkCategory",
    ];

    private static readonly string[] BenchmarkMethodAttributes =
    [
        "Benchmark",
    ];

    private static readonly string[] GeneratedAttributes =
    [
        "CompilerGenerated", "GeneratedCode", "DebuggerNonUserCode",
    ];

    private static readonly string[] CompositionAttributes =
    [
        "Export", "InheritedExport", "Import", "ImportMany", "ImportingConstructor",
    ];

    private static readonly string[] InteropFieldAttributes =
    [
        "FieldOffset", "MarshalAs",
    ];

    private static readonly string[] InteropStructAttributes =
    [
        "StructLayout", "InlineArray",
    ];

    public static Reason Classify(ISymbol symbol)
    {
        // MCP tools — check symbol itself and its containing type
        if (HasAnyAttribute(symbol, McpAttributes)) return Reason.McpTool;
        if (symbol.ContainingType != null && HasAnyAttribute(symbol.ContainingType, McpAttributes))
            return Reason.McpTool;

        // Generated code — check symbol and containing type
        if (HasAnyAttribute(symbol, GeneratedAttributes)) return Reason.Generated;
        if (symbol.ContainingType != null && HasAnyAttribute(symbol.ContainingType, GeneratedAttributes))
            return Reason.Generated;

        // Test method
        if (symbol is IMethodSymbol && HasAnyAttribute(symbol, TestMethodAttributes))
            return Reason.TestMethod;

        // BenchmarkDotNet members. A benchmark class itself is handled by IsBenchmarkType, so
        // that its members are still walked and a dead helper in it is still reported.
        if (symbol is not INamedTypeSymbol && HasAnyAttribute(symbol, BenchmarkAttributes))
            return Reason.Benchmark;

        // Test container — walk BaseType chain
        if (IsInTestContainer(symbol)) return Reason.TestContainer;

        // Composition (MEF)
        if (HasAnyAttribute(symbol, CompositionAttributes)) return Reason.Composition;
        if (symbol.ContainingType != null && HasAnyAttribute(symbol.ContainingType, CompositionAttributes))
            return Reason.Composition;

        // Interop (fields only)
        if (symbol is IFieldSymbol field)
        {
            if (HasAnyAttribute(field, InteropFieldAttributes)) return Reason.Interop;
            if (field.ContainingType != null && HasAnyAttribute(field.ContainingType, InteropStructAttributes))
                return Reason.Interop;
        }

        return Reason.None;
    }

    private static bool IsInTestContainer(ISymbol symbol)
    {
        for (var type = symbol as INamedTypeSymbol ?? symbol.ContainingType; type != null; type = type.BaseType)
        {
            if (HasAnyAttribute(type, TestContainerAttributes))
                return true;

            foreach (var member in type.GetMembers())
            {
                if (member is IMethodSymbol m && HasAnyAttribute(m, TestMethodAttributes))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when the type, or a base type, declares a <c>[Benchmark]</c> method. BenchmarkDotNet
    /// finds such a class by reflection, so nothing has to reference it.
    /// </summary>
    public static bool IsBenchmarkType(INamedTypeSymbol type)
    {
        for (var current = type; current != null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IMethodSymbol m && HasAnyAttribute(m, BenchmarkMethodAttributes))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Finds the members that BenchmarkDotNet's <c>[ArgumentsSource]</c> and <c>[ParamsSource]</c>
    /// attributes name. BenchmarkDotNet reads the name by reflection, from the type given by the
    /// <c>typeof</c> argument or else from the concrete benchmark type, so an attribute declared in
    /// a base class can name a member of the derived class. The attribute is recognised by its
    /// class and read from its bound constructor arguments, so an alias, a named argument such as
    /// <c>Priority</c>, and named constructor arguments in any order are all handled.
    /// <para>
    /// The attributes a type declares are read once per type and cached, so a base type that many
    /// types share, such as a framework base class, is not decoded again for each of them.
    /// </para>
    /// </summary>
    internal sealed class BenchmarkSources
    {
        private readonly Dictionary<INamedTypeSymbol, (string Name, INamedTypeSymbol? Type)[]> _declared =
            new(SymbolEqualityComparer.Default);

        /// <summary>
        /// Adds the members named by the source attributes that <paramref name="type"/> declares
        /// or inherits to <paramref name="into"/>.
        /// </summary>
        public void AddSourceMembers(INamedTypeSymbol type, HashSet<ISymbol> into)
        {
            for (var declaring = type; declaring != null; declaring = declaring.BaseType)
            {
                foreach (var (name, sourceType) in Declared(declaring))
                    AddMemberByName(sourceType ?? type, name, into);
            }
        }

        private (string Name, INamedTypeSymbol? Type)[] Declared(INamedTypeSymbol type)
        {
            // Attributes cannot depend on type arguments, so every construction of a generic
            // type shares the entry of its definition.
            var definition = type.OriginalDefinition;
            if (_declared.TryGetValue(definition, out var cached))
                return cached;

            List<(string Name, INamedTypeSymbol? Type)>? sources = null;
            foreach (var member in definition.GetMembers())
            {
                foreach (var attribute in member.GetAttributes())
                {
                    if (TryReadBenchmarkSource(attribute, out var name, out var sourceType))
                        (sources ??= []).Add((name, sourceType));
                }
            }

            var result = sources?.ToArray() ?? [];
            _declared[definition] = result;
            return result;
        }
    }

    private static bool TryReadBenchmarkSource(
        AttributeData attribute, [NotNullWhen(true)] out string? name, out INamedTypeSymbol? sourceType)
    {
        name = null;
        sourceType = null;

        if (attribute.AttributeClass is not { Name: "ArgumentsSourceAttribute" or "ParamsSourceAttribute" })
            return false;

        foreach (var argument in attribute.ConstructorArguments)
        {
            if (argument.Kind == TypedConstantKind.Type)
                sourceType = argument.Value as INamedTypeSymbol;
            else if (argument.Value is string value)
                name = value;
        }
        return name != null;
    }

    /// <summary>Adds the members called <paramref name="name"/> of the nearest type in the chain that has one.</summary>
    private static void AddMemberByName(INamedTypeSymbol target, string name, HashSet<ISymbol> into)
    {
        for (var type = target; type != null; type = type.BaseType)
        {
            var members = type.GetMembers(name);
            if (members.IsEmpty) continue;

            foreach (var member in members)
            {
                into.Add(member);
                into.Add(member.OriginalDefinition);
            }
            return;
        }
    }

    private static bool HasAnyAttribute(ISymbol symbol, string[] names)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            for (var cls = attr.AttributeClass; cls != null; cls = cls.BaseType)
            {
                var simple = cls.Name;
                var simpleNoSuffix = simple.EndsWith("Attribute", StringComparison.Ordinal)
                    ? simple[..^"Attribute".Length]
                    : simple;
                foreach (var name in names)
                {
                    if (string.Equals(simple, name, StringComparison.Ordinal)) return true;
                    if (string.Equals(simple, name + "Attribute", StringComparison.Ordinal)) return true;
                    if (string.Equals(simpleNoSuffix, name, StringComparison.Ordinal)) return true;
                }
            }
        }
        return false;
    }
}
