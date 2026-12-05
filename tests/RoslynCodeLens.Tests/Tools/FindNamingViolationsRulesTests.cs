using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Text;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Which naming rules apply: a file with <c>dotnet_naming_rule.*</c> keys in its analyzer config gets Roslyn's
/// own IDE1006 analysis with those rules, every other file gets the built-in rules.
/// </summary>
public class FindNamingViolationsRulesTests
{
    private static readonly string Root = Path.Combine(Path.GetTempPath(), "naming-rules-tests");

    private const string ConstantsPascalPrivateFieldsCamel = """
        root = true
        [*.cs]
        dotnet_naming_rule.constants.symbols = constants
        dotnet_naming_rule.constants.style = pascal
        dotnet_naming_rule.constants.severity = warning
        dotnet_naming_symbols.constants.applicable_kinds = field
        dotnet_naming_symbols.constants.required_modifiers = const
        dotnet_naming_style.pascal.capitalization = pascal_case

        dotnet_naming_rule.private_fields.symbols = private_fields
        dotnet_naming_rule.private_fields.style = camel
        dotnet_naming_rule.private_fields.severity = warning
        dotnet_naming_symbols.private_fields.applicable_kinds = field
        dotnet_naming_symbols.private_fields.applicable_accessibilities = private
        dotnet_naming_style.camel.capitalization = camel_case
        """;

    private const string PrivateFieldsCamelOnly = """
        root = true
        [*.cs]
        dotnet_naming_rule.private_fields.symbols = private_fields
        dotnet_naming_rule.private_fields.style = camel
        dotnet_naming_rule.private_fields.severity = warning
        dotnet_naming_symbols.private_fields.applicable_kinds = field
        dotnet_naming_symbols.private_fields.applicable_accessibilities = private
        dotnet_naming_style.camel.capitalization = camel_case
        """;

    // ---- .editorconfig rules -------------------------------------------------------------------------------------

    [Fact]
    public void EditorConfig_CamelCaseWithoutPrefix_ReportsOnlyFieldsThatBreakIt()
    {
        var (loaded, resolver) = Build(
            files: [("configured/Holder.cs", """
                namespace Demo;
                public class Holder
                {
                    private const int MaxLength = 4;
                    private int count;
                    private int _count;
                    private object m_Inner = new();
                    public int Use() => count + _count + MaxLength + m_Inner.GetHashCode();
                }
                """)],
            configs: [("configured/.editorconfig", ConstantsPascalPrivateFieldsCamel)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(["_count", "m_Inner"], results.Select(r => r.SymbolName).Order(StringComparer.Ordinal));
        Assert.All(results, r =>
        {
            Assert.Equal("editorconfig", r.Source);
            Assert.Equal("Field", r.SymbolKind);
            Assert.Equal("Names must match the naming style 'camel'", r.Rule);
        });
        Assert.Equal("count", results.Single(r => r.SymbolName == "_count").Suggestion);
        Assert.Equal("inner", results.Single(r => r.SymbolName == "m_Inner").Suggestion);
    }

    [Fact]
    public void EditorConfig_RulesReplaceRoslynDefaults_KindsWithoutARuleAreNotReported()
    {
        // Roslyn's own defaults (PascalCase types and methods) apply only when no rule is configured.
        var (loaded, resolver) = Build(
            files: [("configured/foo.cs", """
                namespace Demo;
                public class foo
                {
                    private int _x;
                    public void bar() { }
                    public int Get() => _x;
                }
                """)],
            configs: [("configured/.editorconfig", PrivateFieldsCamelOnly)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        var only = Assert.Single(results);
        Assert.Equal("_x", only.SymbolName);
        Assert.Equal("editorconfig", only.Source);
    }

    [Fact]
    public void EditorConfig_OnlyAppliesToFilesItConfigures()
    {
        var (loaded, resolver) = Build(
            files:
            [
                ("configured/A.cs", "namespace Demo; public class A { private int count; private int _y; public int G() => count + _y; }"),
                ("plain/B.cs", "namespace Demo; public class B { private int count; public int G() => count; }"),
            ],
            configs: [("configured/.editorconfig", PrivateFieldsCamelOnly)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(2, results.Count);
        var configured = Assert.Single(results, r => r.File.EndsWith("A.cs", StringComparison.Ordinal));
        Assert.Equal(("_y", "editorconfig"), (configured.SymbolName, configured.Source));
        var plain = Assert.Single(results, r => r.File.EndsWith("B.cs", StringComparison.Ordinal));
        Assert.Equal(("count", "built-in", "_count"), (plain.SymbolName, plain.Source, plain.Suggestion));
    }

    [Fact]
    public void EditorConfig_PartialType_EachMemberIsJudgedByItsOwnFile()
    {
        var (loaded, resolver) = Build(
            files:
            [
                ("configured/Part.A.cs", "namespace Demo; public partial class Part { private int count; private int _z; public int G() => count + _z; }"),
                ("plain/Part.B.cs", "namespace Demo; public partial class Part { private int other; public int H() => other; }"),
            ],
            configs: [("configured/.editorconfig", PrivateFieldsCamelOnly)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(
            [("_z", "editorconfig"), ("other", "built-in")],
            results.Select(r => (r.SymbolName, r.Source)).OrderBy(r => r.SymbolName, StringComparer.Ordinal));
    }

    [Fact]
    public void EditorConfig_IDE1006SeverityNone_ReportsNothingForTheFile()
    {
        const string source = "namespace Demo; public class S { private int _count; public int G() => _count; }";

        var (enabled, enabledResolver) = Build(
            files: [("configured/S.cs", source)],
            configs: [("configured/.editorconfig", PrivateFieldsCamelOnly)]);
        var (disabled, disabledResolver) = Build(
            files: [("configured/S.cs", source)],
            configs: [("configured/.editorconfig", PrivateFieldsCamelOnly + "\ndotnet_diagnostic.IDE1006.severity = none\n")]);

        Assert.Single(FindNamingViolationsLogic.Execute(enabled, enabledResolver, null));
        Assert.Empty(FindNamingViolationsLogic.Execute(disabled, disabledResolver, null));
    }

    [Fact]
    public void EditorConfig_PragmaSuppressedViolation_IsNotReported()
    {
        var (loaded, resolver) = Build(
            files: [("configured/P.cs", """
                namespace Demo;
                public class P
                {
                #pragma warning disable IDE1006
                    private int _a;
                #pragma warning restore IDE1006
                    private int _b;
                    public int G() => _a + _b;
                }
                """)],
            configs: [("configured/.editorconfig", PrivateFieldsCamelOnly)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal("_b", Assert.Single(results).SymbolName);
    }

    [Fact]
    public void EditorConfig_ReportsEverySymbolKindItsRulesCover()
    {
        var (loaded, resolver) = Build(
            files: [("configured/K.cs", """
                namespace Demo;
                public interface shape { }
                public class widget
                {
                    private int _f;
                    public int value { get; set; }
                    public int run(int Count)
                    {
                        int Total = Count + _f;
                        foreach (var Item in new int[1])
                            Total += Item;
                        if ((object)Total is int Boxed)
                            Total += Boxed;
                        return Total;
                    }
                }
                """)],
            configs: [("configured/.editorconfig", """
                root = true
                [*.cs]
                dotnet_naming_rule.interfaces.symbols = interfaces
                dotnet_naming_rule.interfaces.style = begins_with_i
                dotnet_naming_rule.interfaces.severity = warning
                dotnet_naming_symbols.interfaces.applicable_kinds = interface
                dotnet_naming_style.begins_with_i.required_prefix = I
                dotnet_naming_style.begins_with_i.capitalization = pascal_case

                dotnet_naming_rule.members.symbols = members
                dotnet_naming_rule.members.style = pascal
                dotnet_naming_rule.members.severity = warning
                dotnet_naming_symbols.members.applicable_kinds = class, method, property
                dotnet_naming_style.pascal.capitalization = pascal_case

                dotnet_naming_rule.locals.symbols = locals
                dotnet_naming_rule.locals.style = camel
                dotnet_naming_rule.locals.severity = suggestion
                dotnet_naming_symbols.locals.applicable_kinds = local, parameter, field
                dotnet_naming_style.camel.capitalization = camel_case
                """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(
            [
                ("Boxed", "Local", "boxed"),
                ("Count", "Parameter", "count"),
                ("Item", "Local", "item"),
                ("Total", "Local", "total"),
                ("_f", "Field", "f"),
                ("run", "Method", "Run"),
                ("shape", "Interface", "IShape"),
                ("value", "Property", "Value"),
                ("widget", "Type", "Widget"),
            ],
            results.Select(r => (r.SymbolName, r.SymbolKind, r.Suggestion)).OrderBy(r => r.SymbolName, StringComparer.Ordinal));
        Assert.All(results, r => Assert.Equal("editorconfig", r.Source));
    }

    [Fact]
    public void EditorConfig_NamespaceRule_ReportsTheNamespace()
    {
        // A namespace's identifier sits under a name node, not directly under its declaration.
        var (loaded, resolver) = Build(
            files: [("configured/N.cs", "namespace demo.utils { public class N { } }")],
            configs: [("configured/.editorconfig", """
                root = true
                [*.cs]
                dotnet_naming_rule.namespaces.symbols = namespaces
                dotnet_naming_rule.namespaces.style = pascal
                dotnet_naming_rule.namespaces.severity = warning
                dotnet_naming_symbols.namespaces.applicable_kinds = namespace
                dotnet_naming_style.pascal.capitalization = pascal_case
                """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.NotEmpty(results);
        Assert.All(results, r => Assert.Equal("Namespace", r.SymbolKind));
    }

    [Fact]
    public void EditorConfig_GlobalConfigWithNamingRules_CountsAsConfigured()
    {
        var (loaded, resolver) = Build(
            files: [("any/G.cs", "namespace Demo; public class G { private int count; private int _g; public int H() => count + _g; }")],
            configs: [(".globalconfig", """
                is_global = true
                dotnet_naming_rule.private_fields.symbols = private_fields
                dotnet_naming_rule.private_fields.style = camel
                dotnet_naming_rule.private_fields.severity = warning
                dotnet_naming_symbols.private_fields.applicable_kinds = field
                dotnet_naming_symbols.private_fields.applicable_accessibilities = private
                dotnet_naming_style.camel.capitalization = camel_case
                """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        var only = Assert.Single(results);
        Assert.Equal(("_g", "editorconfig"), (only.SymbolName, only.Source));
    }

    [Fact]
    public void EditorConfig_ProjectFilter_KeepsOnlyThatProjectsResults()
    {
        var (loaded, resolver) = BuildProjects(
            [
                ("Alpha", [("alpha/A.cs", "namespace Alpha; public class A { private int _a; public int G() => _a; }")]),
                ("Beta", [("beta/B.cs", "namespace Beta; public class B { private int _b; public int G() => _b; }")]),
            ],
            configs: [("Alpha", "alpha/.editorconfig", PrivateFieldsCamelOnly), ("Beta", "beta/.editorconfig", PrivateFieldsCamelOnly)]);

        Assert.Equal(2, FindNamingViolationsLogic.Execute(loaded, resolver, null).Count);
        var only = Assert.Single(FindNamingViolationsLogic.Execute(loaded, resolver, "Alpha"));
        Assert.Equal(("_a", "Alpha"), (only.SymbolName, only.Project));
    }

    [Fact]
    public void EditorConfig_SameFileInTwoProjects_IsReportedOnce()
    {
        // A multi-targeted project, or a linked file, compiles one file in several compilations.
        const string shared = "namespace Demo; public class Twice { private int _t; public int G() => _t; }";
        var (loaded, resolver) = BuildProjects(
            [
                ("Lib(net8.0)", [("lib/Twice.cs", shared)]),
                ("Lib(net10.0)", [("lib/Twice.cs", shared)]),
            ],
            configs: [("Lib(net8.0)", "lib/.editorconfig", PrivateFieldsCamelOnly), ("Lib(net10.0)", "lib/.editorconfig", PrivateFieldsCamelOnly)],
            referenceEarlier: false);

        var only = Assert.Single(FindNamingViolationsLogic.Execute(loaded, resolver, null));
        // The project is the first in path, then name, order: it doesn't depend on the load.
        Assert.Equal(("_t", "editorconfig", "Lib(net10.0)"), (only.SymbolName, only.Source, only.Project));
    }

    [Fact]
    public void EditorConfig_SameFileInTwoProjects_StylesOfOneNameWithDifferentPrefixes_AreEachReported()
    {
        // A style's name doesn't identify it: two projects can each define `camel`, with different prefixes. The two
        // diagnostics on one field are different constraints, so neither may be dropped as the other's duplicate.
        const string shared = "namespace Demo; public class Twice { private int count; public int G() => count; }";
        static string Config(string prefix) => "is_global = true\n"
            + PrivateFieldsCamelOnly.Replace("root = true\n[*.cs]\n", "", StringComparison.Ordinal)
            + $"\ndotnet_naming_style.camel.required_prefix = {prefix}\n";
        var (loaded, resolver) = BuildProjects(
            [
                ("Alpha", [("shared/Twice.cs", shared)]),
                ("Beta", [("shared/Twice.cs", shared)]),
            ],
            configs: [("Alpha", "alpha/.globalconfig", Config("a_")), ("Beta", "beta/.globalconfig", Config("b_"))],
            referenceEarlier: false);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(
            [("Alpha", "a_count"), ("Beta", "b_count")],
            results.Select(r => (r.Project, r.Suggestion)).OrderBy(r => r.Project, StringComparer.Ordinal));
        Assert.All(results, r => Assert.Equal(("count", "editorconfig", "Names must match the naming style 'camel'"), (r.SymbolName, r.Source, r.Rule)));
    }

    [Fact]
    public void AnalyzerFailure_FailsTheToolInsteadOfReturningNoViolations()
    {
        // IDE1006 crashing comes back as AD0001. Without the check its configured files would silently be clean.
        var crash = Diagnostic.Create(
            new DiagnosticDescriptor("AD0001", "Analyzer failed", "Analyzer '{0}' threw", "Compiler", DiagnosticSeverity.Warning, isEnabledByDefault: true),
            Location.None, "NamingStyleAnalyzer");
        var naming = Diagnostic.Create(
            new DiagnosticDescriptor("IDE1006", "Naming", "Naming rule violation", "Style", DiagnosticSeverity.Warning, isEnabledByDefault: true),
            Location.None);

        FindNamingViolationsLogic.ThrowIfAnalyzerFailed([naming]);
        var ex = Assert.Throws<McpToolException>(() => FindNamingViolationsLogic.ThrowIfAnalyzerFailed([naming, crash]));

        Assert.Equal(ToolErrorCode.Internal, ex.Code);
        Assert.Contains("NamingStyleAnalyzer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EditorConfig_SilentRule_IsNotReported()
    {
        // `silent` asks the IDE to apply the style without flagging names that break it.
        var (loaded, resolver) = Build(
            files: [("configured/S.cs", "namespace Demo; public class S { private int _quiet; public string loud() => \"\"; public int G() => _quiet; }")],
            configs: [("configured/.editorconfig", PrivateFieldsCamelOnly.Replace("severity = warning", "severity = silent", StringComparison.Ordinal) + """

                dotnet_naming_rule.methods.symbols = methods
                dotnet_naming_rule.methods.style = pascal
                dotnet_naming_rule.methods.severity = suggestion
                dotnet_naming_symbols.methods.applicable_kinds = method
                dotnet_naming_style.pascal.capitalization = pascal_case
                """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal("loud", Assert.Single(results).SymbolName);
    }

    [Fact]
    public void EditorConfig_ByRule_GroupsTheViolationsOfOneStyle()
    {
        var (loaded, resolver) = Build(
            files: [("configured/Two.cs", "namespace Demo; public class first { } public class second { }")],
            configs: [("configured/.editorconfig", """
                root = true
                [*.cs]
                dotnet_naming_rule.types.symbols = types
                dotnet_naming_rule.types.style = pascal
                dotnet_naming_rule.types.severity = warning
                dotnet_naming_symbols.types.applicable_kinds = class
                dotnet_naming_style.pascal.capitalization = pascal_case
                """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(2, results.Count);
        Assert.All(results, r => Assert.Equal("Names must match the naming style 'pascal'", r.Rule));
        var json = System.Text.Json.JsonSerializer.Serialize(FindNamingViolationsTool.BuildSummary(results));
        Assert.Contains("pascal\\u0027\":2", json, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Alpha", "Beta", false)]
    [InlineData("Beta", "Alpha", false)]
    [InlineData("Alpha", "Beta", true)]
    [InlineData("Beta", "Alpha", true)]
    public void EditorConfig_LinkedFileConfiguredInOneProjectOnly_EachProjectGetsItsOwnRules(
        string configured, string unconfigured, bool alphaReferencesBeta)
    {
        // The same file in two projects; only one project's global config sets naming rules. Its compilation of the
        // file gets those rules, the other's gets the built-in rules, which stand in for Roslyn's defaults and report
        // the lowercase class. Each result names the project whose compilation produced it, whichever project the
        // file's path is mapped to. When Alpha, which sorts first, references Beta, the type index reaches Beta's
        // type through Alpha's compilation; that must not change which rules it gets either.
        const string linked = "namespace Demo; public class foo { private int _x; public int G() => _x; }";
        (string, (string, string)[]) alpha = ("Alpha", [("shared/Linked.cs", linked)]);
        (string, (string, string)[]) beta = ("Beta", [("shared/Linked.cs", linked)]);
        var (loaded, resolver) = BuildProjects(
            alphaReferencesBeta ? [beta, alpha] : [alpha, beta],
            configs: [(configured, "config/.globalconfig", "is_global = true\n" + PrivateFieldsCamelOnly.Replace("root = true\n[*.cs]\n", "", StringComparison.Ordinal))],
            referenceEarlier: alphaReferencesBeta);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(
            [("_x", "editorconfig", configured), ("foo", "built-in", unconfigured)],
            results.Select(r => (r.SymbolName, r.Source, r.Project)).OrderBy(r => r.SymbolName, StringComparer.Ordinal));

        // Filtered to one project, only that project's rules apply.
        Assert.Equal(
            [("_x", "editorconfig", configured)],
            FindNamingViolationsLogic.Execute(loaded, resolver, configured).Select(r => (r.SymbolName, r.Source, r.Project)));
        Assert.Equal(
            [("foo", "built-in", unconfigured)],
            FindNamingViolationsLogic.Execute(loaded, resolver, unconfigured).Select(r => (r.SymbolName, r.Source, r.Project)));
    }

    // ---- built-in rules ------------------------------------------------------------------------------------------

    [Fact]
    public void BuiltIn_PrivateFields_ConstantsExemptStaticsTakeSPrefixSuggestionsDropOldPrefix()
    {
        var (loaded, resolver) = Build(files: [("plain/Fields.cs", """
            namespace Demo;
            public class Fields
            {
                private const int MaxLength = 4;
                private const int lowerConst = 5;
                private static int s_ok;
                private static int _alsoOk;
                private static int counter;
                private int count;
                private int Count2;
                private object m_Inner = new();
                private int m_;
                private int _fine;
                private static int t_cache;
                private int t_instance;
                private int s_wrong;
                private int ab;
                private int x_y;
                public int Use() => MaxLength + lowerConst + s_ok + _alsoOk + counter + count + Count2 + m_Inner.GetHashCode() + m_ + _fine
                    + t_cache + t_instance + s_wrong + ab + x_y;
            }
            """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(
            [
                ("Count2", "_count2"),
                ("ab", "_ab"),
                ("count", "_count"),
                ("counter", "s_counter"),
                ("m_", "_m_"),
                ("m_Inner", "_inner"),
                ("s_wrong", "_wrong"),
                ("t_instance", "_instance"),
                ("x_y", "_x_y"),
            ],
            results.Select(r => (r.SymbolName, r.Suggestion)).OrderBy(r => r.SymbolName, StringComparer.Ordinal));
        Assert.All(results, r => Assert.Equal("built-in", r.Source));
        Assert.Equal("Private static fields should start with 's_', 't_' or '_'", results.Single(r => r.SymbolName == "counter").Rule);
        Assert.Equal("Private fields should start with '_'", results.Single(r => r.SymbolName == "count").Rule);
    }

    [Fact]
    public void BuiltIn_InterfaceWithoutIPrefix_IsReported()
    {
        var (loaded, resolver) = Build(files: [("plain/Shapes.cs", """
            namespace Demo;
            public interface IShape { }
            public interface shape { }
            public interface I { }
            public interface Identity { }
            """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(
            [("I", "II"), ("Identity", "IIdentity"), ("shape", "Ishape")],
            results.Select(r => (r.SymbolName, r.Suggestion)).OrderBy(r => r.SymbolName, StringComparer.Ordinal));
        Assert.All(results, r => Assert.Equal(("Interface", "Interfaces must start with 'I'"), (r.SymbolKind, r.Rule)));
    }

    [Fact]
    public void BuiltIn_ParameterWithoutAName_IsSkipped()
    {
        // Code being edited: `int` without a name is CS1001, and the parameter's name is empty.
        var (loaded, resolver) = Build(
            files: [("plain/Edit.cs", "namespace Demo; public class Edit { public void Run(int, int Second) { } }")],
            allowErrors: true);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(("Second", "Parameter"), (Assert.Single(results).SymbolName, results[0].SymbolKind));
    }

    [Fact]
    public void BuiltIn_Indexer_IsNotReportedAsAProperty()
    {
        // An indexer's symbol name is "this[]", which can't be referenced by name.
        var (loaded, resolver) = Build(files: [("plain/Bag.cs", """
            namespace Demo;
            public class Bag
            {
                public int this[int index] => index;
                public int size => 0;
            }
            """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal(("size", "Property"), (Assert.Single(results).SymbolName, results[0].SymbolKind));
    }

    [Fact]
    public void BuiltIn_ExternMethod_IsNotChecked()
    {
        // A P/Invoke method's name is the native entry point's, so it can't follow .NET conventions. IDE1006 skips it too.
        var (loaded, resolver) = Build(files: [("plain/Native.cs", """
            namespace Demo;
            public static class Native
            {
                [System.Runtime.InteropServices.DllImport("libc")]
                public static extern int getpid();

                public static int current() => getpid();
            }
            """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal("current", Assert.Single(results).SymbolName);
    }

    [Fact]
    public void BuiltIn_ExtensionBlockMembers_AreStillChecked()
    {
        // The extension block's container type has no name that can be referenced; its members do.
        var (loaded, resolver) = Build(files: [("plain/Ext.cs", """
            namespace Demo;
            public static class IntExtensions
            {
                extension(int number)
                {
                    public int doubled => number * 2;
                    public int Tripled() => number * 3;
                }
            }
            """)]);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        var only = Assert.Single(results);
        Assert.Equal(("doubled", "Property", "Doubled"), (only.SymbolName, only.SymbolKind, only.Suggestion));
    }

    [Fact]
    public void BuiltIn_TopLevelStatementsEntryPoint_IsNotReported()
    {
        var (loaded, resolver) = Build(
            files: [("plain/Program.cs", """
                int x = 1;
                System.GC.KeepAlive(x);

                class helper { }
                """)],
            outputKind: OutputKind.ConsoleApplication);

        // The synthesized entry point exists, so the check below has something to skip.
        var entryPoint = loaded.Compilations.Values.Single().GetEntryPoint(CancellationToken.None);
        Assert.Equal("<Main>$", entryPoint?.Name);

        var results = FindNamingViolationsLogic.Execute(loaded, resolver, null);

        Assert.Equal("helper", Assert.Single(results).SymbolName);
    }

    [Fact]
    public void BuildSummary_CountsBySource()
    {
        var input = new List<NamingViolation>
        {
            new("x", "Field", "r", "fix", "a.cs", 1, "P", "editorconfig"),
            new("y", "Field", "r", "fix", "a.cs", 2, "P"),
        };

        var json = System.Text.Json.JsonSerializer.Serialize(FindNamingViolationsTool.BuildSummary(input));

        Assert.Contains("\"bySource\":{", json, StringComparison.Ordinal);
        Assert.Contains("\"editorconfig\":1", json, StringComparison.Ordinal);
        Assert.Contains("\"built-in\":1", json, StringComparison.Ordinal);
    }

    // ---- workspace -----------------------------------------------------------------------------------------------

    private static (LoadedSolution, SymbolResolver) Build(
        (string Path, string Source)[] files,
        (string Path, string Text)[]? configs = null,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        bool allowErrors = false)
        => BuildProjects(
            [("Naming", files)],
            (configs ?? []).Select(c => ("Naming", c.Path, c.Text)).ToArray(),
            outputKind: outputKind,
            allowErrors: allowErrors);

    private static (LoadedSolution, SymbolResolver) BuildProjects(
        (string Name, (string Path, string Source)[] Files)[] projects,
        (string Project, string Path, string Text)[] configs,
        OutputKind outputKind = OutputKind.DynamicallyLinkedLibrary,
        bool referenceEarlier = true,
        bool allowErrors = false)
    {
        var solution = new AdhocWorkspace().CurrentSolution;
        var ids = new List<ProjectId>();

        foreach (var (name, files) in projects)
        {
            var id = ProjectId.CreateNewId();
            solution = solution.AddProject(ProjectInfo.Create(
                    id, VersionStamp.Create(), name, name, LanguageNames.CSharp,
                    filePath: Path.Combine(Root, name + ".csproj"),
                    compilationOptions: new CSharpCompilationOptions(outputKind))
                .WithMetadataReferences([MetadataReference.CreateFromFile(typeof(object).Assembly.Location)])
                .WithProjectReferences(referenceEarlier ? ids.Select(p => new ProjectReference(p)) : []));

            foreach (var (path, source) in files)
                solution = solution.AddDocument(DocumentId.CreateNewId(id), Path.GetFileName(path), source, filePath: Path.Combine(Root, path));

            foreach (var (_, path, text) in configs.Where(c => c.Project == name))
            {
                solution = solution.AddAnalyzerConfigDocument(
                    DocumentId.CreateNewId(id), Path.GetFileName(path), SourceText.From(text), filePath: Path.Combine(Root, path));
            }

            ids.Add(id);
        }

        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var id in ids)
        {
            var compilation = solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
            var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error);
            if (allowErrors)
                Assert.NotEmpty(errors);
            else
                Assert.Empty(errors);
            compilations[id] = compilation;
        }

        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        return (loaded, new SymbolResolver(loaded));
    }
}
