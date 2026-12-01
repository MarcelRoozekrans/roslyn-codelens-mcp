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

    // BenchmarkDotNet. Unlike the lists above, these are matched by class name and namespace,
    // because an application can declare its own attribute with names as generic as Params.
    private const string BenchmarkNamespace = "BenchmarkDotNet.Attributes";

    private static readonly string[] BenchmarkAttributes =
    [
        "BenchmarkAttribute", "GlobalSetupAttribute", "GlobalCleanupAttribute",
        "IterationSetupAttribute", "IterationCleanupAttribute", "ParamsAttribute",
        "ParamsSourceAttribute", "ParamsAllValuesAttribute", "ArgumentsAttribute",
        "ArgumentsSourceAttribute", "BenchmarkCategoryAttribute",
    ];

    private static readonly string[] BenchmarkMethodAttributes =
    [
        "BenchmarkAttribute",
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
        if (symbol is not INamedTypeSymbol && HasBenchmarkAttribute(symbol, BenchmarkAttributes))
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
    /// True when the type, or a base type, declares a <c>[Benchmark]</c> method, or when a type
    /// nested in it, through public types only and at any depth, does. BenchmarkDotNet finds such
    /// a class by reflection, nested classes included, so nothing has to reference it, nor the
    /// class that groups it. A nested type counts only when every type containing it is public.
    /// </summary>
    public static bool IsBenchmarkType(INamedTypeSymbol type)
    {
        // BenchmarkDotNet v0.15.8 CompilationValidator rejects a benchmark in a non-visible class:
        // "all declaring types must be public". The type's own accessibility is left to the
        // caller's includeInternal setting, as for a top-level class.
        for (var container = type.ContainingType; container != null; container = container.ContainingType)
        {
            if (container.DeclaredAccessibility != Accessibility.Public)
                return false;
        }

        for (var current = type; current != null; current = current.BaseType)
        {
            foreach (var member in current.GetMembers())
            {
                if (member is IMethodSymbol m && HasBenchmarkAttribute(m, BenchmarkMethodAttributes))
                    return true;
            }
        }

        // Only the type's own nested types: one nested in a base type is grouped by the base. Only
        // public ones, for the same validator rule: a non-public one never runs.
        foreach (var nested in type.GetTypeMembers())
        {
            if (nested.DeclaredAccessibility == Accessibility.Public && IsBenchmarkType(nested))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Finds the members that BenchmarkDotNet's <c>[ArgumentsSource]</c> and <c>[ParamsSource]</c>
    /// attributes name. BenchmarkDotNet reads the name by reflection, from the type given by the
    /// <c>typeof</c> argument or else from the concrete benchmark type, so an attribute declared in
    /// a base class can name a member of the derived class. The attribute is recognised by its
    /// class or a base class, as BenchmarkDotNet also accepts a subclass, and read from its bound
    /// constructor arguments, so an alias, a named argument such as <c>Priority</c>, and named
    /// constructor arguments in any order are all handled.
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
                    ReadBenchmarkSource(attribute, ref sources);
            }

            var result = sources?.ToArray() ?? [];
            _declared[definition] = result;
            return result;
        }
    }

    /// <summary>
    /// Adds the member names that a source attribute gives to <paramref name="sources"/>.
    /// BenchmarkDotNet finds <c>ArgumentsSourceAttribute</c> and <c>ParamsSourceAttribute</c> with
    /// <c>GetCustomAttributes(typeof(T), false)</c>, which also returns a subclass, and neither class
    /// is sealed. It reads the name and the type from the <c>Name</c> and <c>Type</c> properties
    /// that the base constructor sets, and with no type it uses the concrete benchmark type.
    /// <para>
    /// On the attribute itself, the constructor's own arguments are the name and the type. For a
    /// subclass, the attribute data holds the arguments of the subclass constructor, and which of
    /// them it forwards to the base constructor is not recorded there. Each string argument, an
    /// element of a string array included, is therefore a candidate name, and each candidate is
    /// looked up in the concrete benchmark type, in every <c>typeof</c> type among the arguments,
    /// and in every type argument of the subclass, its base classes and the types that contain them,
    /// as in <c>SourceOf&lt;Other&gt;</c> and <c>Sources&lt;Other&gt;.From</c>. So a source member is not reported unused because of a label or
    /// a tag type next to its name.
    /// </para>
    /// <para>
    /// What a subclass constructor passes to the base constructor on its own is not in the
    /// attribute data and is not read: a fixed name, with no string argument at the use site,
    /// names no member, and a fixed <c>typeof</c> type is not looked in.
    /// </para>
    /// </summary>
    private static void ReadBenchmarkSource(
        AttributeData attribute, ref List<(string Name, INamedTypeSymbol? Type)>? sources)
    {
        if (!IsBenchmarkSourceAttribute(attribute.AttributeClass))
            return;

        var names = new List<string>();
        var types = new List<ITypeSymbol>();
        foreach (var argument in attribute.ConstructorArguments)
            CollectArgument(argument, names, types);

        if (IsBenchmarkSourceClass(attribute.AttributeClass))
        {
            // BenchmarkDotNet's own constructor: the typeof argument is the source type. Any type
            // but a class or struct, such as an array, has no member of that name.
            INamedTypeSymbol? sourceType = null;
            if (types.Count > 0 && (sourceType = types[0] as INamedTypeSymbol) is null)
                return;
            foreach (var name in names)
                (sources ??= []).Add((name, sourceType));
            return;
        }

        // IsBenchmarkSourceAttribute found a BenchmarkDotNet class in this chain, so the walk ends there.
        // A nested class can use its containing types' type parameters too, as in Sources<Other>.From.
        for (var cls = attribute.AttributeClass!; !IsBenchmarkSourceClass(cls); cls = cls.BaseType!)
        {
            for (var declaring = cls; declaring is not null; declaring = declaring.ContainingType)
            {
                foreach (var typeArgument in declaring.TypeArguments)
                    types.Add(typeArgument);
            }
        }

        foreach (var name in names)
        {
            (sources ??= []).Add((name, null));
            foreach (var type in types)
            {
                if (type is INamedTypeSymbol named)
                    sources.Add((name, named));
            }
        }
    }

    /// <summary>
    /// Adds a constructor argument's strings to <paramref name="names"/> and its types to
    /// <paramref name="types"/>, reading an array element by element. An array constant's
    /// <c>Value</c> throws, and a null array has no elements.
    /// </summary>
    private static void CollectArgument(TypedConstant argument, List<string> names, List<ITypeSymbol> types)
    {
        switch (argument.Kind)
        {
            case TypedConstantKind.Array when !argument.IsNull:
                foreach (var element in argument.Values)
                    CollectArgument(element, names, types);
                break;
            case TypedConstantKind.Primitive when argument.Value is string name:
                names.Add(name);
                break;
            case TypedConstantKind.Type when argument.Value is ITypeSymbol type:
                types.Add(type);
                break;
        }
    }

    private static bool IsBenchmarkSourceAttribute(INamedTypeSymbol? attributeClass)
    {
        for (var cls = attributeClass; cls != null; cls = cls.BaseType)
        {
            if (IsBenchmarkSourceClass(cls))
                return true;
        }
        return false;
    }

    private static bool IsBenchmarkSourceClass(INamedTypeSymbol? cls)
        => cls is { Name: "ArgumentsSourceAttribute" or "ParamsSourceAttribute" } && IsInBenchmarkNamespace(cls);

    // BenchmarkDotNet's attributes are top-level classes of that namespace, never nested ones.
    private static bool IsInBenchmarkNamespace(INamedTypeSymbol cls)
        => cls.ContainingType is null &&
           string.Equals(cls.ContainingNamespace.ToDisplayString(), BenchmarkNamespace, StringComparison.Ordinal);

    /// <summary>
    /// True when the symbol carries one of the named BenchmarkDotNet attribute classes, or a
    /// subclass of one. BenchmarkDotNet v0.15.8 reads each of them by its type, through
    /// <c>GetCustomAttributes</c>, <c>GetCustomAttribute</c>, <c>HasAttribute</c> or
    /// <c>ResolveAttribute</c>, in <c>BenchmarkConverter</c> and <c>DefaultCategoryDiscoverer</c>,
    /// and all of them return subclasses too. The resolved class
    /// is matched, so an alias works. An attribute that doesn't resolve, or a same-named one outside
    /// <c>BenchmarkDotNet.Attributes</c>, doesn't count.
    /// </summary>
    private static bool HasBenchmarkAttribute(ISymbol symbol, string[] classNames)
    {
        foreach (var attr in symbol.GetAttributes())
        {
            for (var cls = attr.AttributeClass; cls != null; cls = cls.BaseType)
            {
                // The name first: it is cheap, and rules out System.Attribute and most classes.
                if (HasAnyName(cls, classNames) && cls.TypeKind != TypeKind.Error && IsInBenchmarkNamespace(cls))
                    return true;
            }
        }
        return false;
    }

    private static bool HasAnyName(INamedTypeSymbol cls, string[] names)
    {
        foreach (var name in names)
        {
            if (string.Equals(cls.Name, name, StringComparison.Ordinal))
                return true;
        }
        return false;
    }

    /// <summary>
    /// Adds the member that BenchmarkDotNet reads for the source called <paramref name="name"/>.
    /// Its <c>GetValidValuesForParamsSource</c> takes the first public method with that name in
    /// <paramref name="target"/> or a base type, static or instance. Only when there is none does
    /// it take the first property with that name and a public getter, searched the same way. It
    /// never reads a field, and with neither it throws. So a public method of a base type wins
    /// over a property, a private method or a field of the same name in a derived type.
    /// <para>
    /// When the nearest type with such a method has several public overloads, all of them are
    /// added, because BenchmarkDotNet takes the first in reflection order.
    /// </para>
    /// </summary>
    private static void AddMemberByName(INamedTypeSymbol target, string name, HashSet<ISymbol> into)
    {
        if (!AddNearestProvider(target, name, into, methods: true))
            AddNearestProvider(target, name, into, methods: false);
    }

    private static bool AddNearestProvider(INamedTypeSymbol target, string name, HashSet<ISymbol> into, bool methods)
    {
        for (var type = target; type != null; type = type.BaseType)
        {
            var found = false;
            foreach (var member in type.GetMembers(name))
            {
                if (methods ? !IsPublicMethod(member) : !HasPublicGetter(member))
                    continue;

                into.Add(member);
                into.Add(member.OriginalDefinition);
                found = true;
            }
            if (found) return true;
        }
        return false;
    }

    private static bool IsPublicMethod(ISymbol member)
        => member is IMethodSymbol { DeclaredAccessibility: Accessibility.Public };

    private static bool HasPublicGetter(ISymbol member)
        => member is IPropertySymbol { GetMethod.DeclaredAccessibility: Accessibility.Public };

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
