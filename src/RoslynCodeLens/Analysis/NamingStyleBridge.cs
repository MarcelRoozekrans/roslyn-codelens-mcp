using System.Reflection;
using System.Xml.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using RoslynCodeLens.Models;

namespace RoslynCodeLens.Analysis;

/// <summary>
/// The ONLY place that touches Roslyn's internal naming-style API: the IDE1006 analyzer, which reads the
/// <c>dotnet_naming_*</c> rules from a file's analyzer config, and <c>NamingStyle</c>, which names a compliant
/// replacement. Everything reflective is resolved once and cached; <see cref="Probe"/> reports anything missing so
/// a Roslyn upgrade fails loudly instead of silently dropping the configured rules.
/// </summary>
public static class NamingStyleBridge
{
    /// <summary>The diagnostic ID of Roslyn's naming-rule analyzer.</summary>
    public const string DiagnosticId = "IDE1006";

    /// <summary>The diagnostic property that holds the violated rule's naming style as XML.</summary>
    public const string NamingStyleProperty = "NamingStyle";

    private const string CSharpFeaturesAssembly = "Microsoft.CodeAnalysis.CSharp.Features";
    private const string AnalyzerType = "Microsoft.CodeAnalysis.CSharp.Diagnostics.NamingStyles.CSharpNamingStyleDiagnosticAnalyzer";
    private const string NamingStyleType = "Microsoft.CodeAnalysis.NamingStyles.NamingStyle";

    private static readonly Lazy<Members> Cached = new(
        () => Members.Resolve(CSharpFeaturesAssembly, AnalyzerType, NamingStyleType), LazyThreadSafetyMode.ExecutionAndPublication);

    /// <summary>Names of every required internal Roslyn member that failed to resolve. Empty means healthy.</summary>
    public static IReadOnlyList<string> Probe() => Cached.Value.Missing;

    /// <summary>Every member the probe checked, whether or not it resolved.</summary>
    public static IReadOnlyList<string> ProbedMembers() => Cached.Value.Checked;

    /// <summary>
    /// What <see cref="Probe"/> would report if the members had these names: lets tests see the bridge's handling of a
    /// Roslyn build without them, which the real names can't produce.
    /// </summary>
    internal static IReadOnlyList<string> ProbeWith(string csharpFeaturesAssembly, string analyzerType, string namingStyleType)
        => Members.Resolve(csharpFeaturesAssembly, analyzerType, namingStyleType).Missing;

    /// <summary>A new instance of Roslyn's C# naming-rule analyzer, which reports <see cref="DiagnosticId"/>.</summary>
    public static DiagnosticAnalyzer CreateAnalyzer()
    {
        var m = EnsureHealthy();
        return (DiagnosticAnalyzer)m.AnalyzerCtor!.Invoke(null);
    }

    /// <summary>
    /// Roslyn's first compliant replacement for <paramref name="name"/> under the naming style serialized in
    /// <paramref name="namingStyleXml"/>, the <see cref="NamingStyleProperty"/> of an IDE1006 diagnostic. The name
    /// itself when Roslyn offers none.
    /// </summary>
    public static string MakeCompliant(string namingStyleXml, string name)
    {
        var m = EnsureHealthy();
        var style = m.FromXElement!.Invoke(null, [XElement.Parse(namingStyleXml)]);
        var candidates = (IEnumerable<string>)m.MakeCompliant!.Invoke(style, [name])!;
        return candidates.FirstOrDefault() ?? name;
    }

    private static Members EnsureHealthy()
    {
        var m = Cached.Value;
        ThrowIfMissing(m.Missing);
        return m;
    }

    /// <summary>Fails the tool, naming every member in <paramref name="missing"/>, when there is any.</summary>
    internal static void ThrowIfMissing(IReadOnlyList<string> missing)
    {
        if (missing.Count > 0)
        {
            throw new McpToolException(
                ToolErrorCode.Internal,
                "Roslyn's internal naming-style API is not available in this build: " + string.Join(", ", missing),
                new { missing });
        }
    }

    private sealed class Members
    {
        public List<string> Missing { get; } = [];
        public List<string> Checked { get; } = [];
        public ConstructorInfo? AnalyzerCtor { get; private set; }
        public MethodInfo? FromXElement { get; private set; }
        public MethodInfo? MakeCompliant { get; private set; }

        public static Members Resolve(string csharpFeaturesAssembly, string analyzerType, string namingStyleType)
        {
            var m = new Members();
            const BindingFlags anyStatic = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static;
            const BindingFlags anyInstance = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;

            var csharpFeatures = m.LoadAssembly(csharpFeaturesAssembly);
            var analyzer = csharpFeatures is null ? null : m.FindType(csharpFeatures, analyzerType);
            m.AnalyzerCtor = m.Record(
                $"{analyzerType}..ctor()",
                analyzer?.GetConstructor(anyInstance, binder: null, Type.EmptyTypes, modifiers: null));

            // NamingStyle lives in the Workspaces assembly, which the server references directly.
            var namingStyle = m.FindType(typeof(Workspace).Assembly, namingStyleType);
            m.FromXElement = m.Record(
                $"{namingStyleType}.FromXElement(XElement) returning NamingStyle",
                namingStyle?.GetMethod("FromXElement", anyStatic, binder: null, [typeof(XElement)], modifiers: null) is { } from
                    && from.ReturnType == namingStyle ? from : null);
            m.MakeCompliant = m.Record(
                $"{namingStyleType}.MakeCompliant(String) returning IEnumerable<String>",
                namingStyle?.GetMethod("MakeCompliant", anyInstance, binder: null, [typeof(string)], modifiers: null) is { } make
                    && typeof(IEnumerable<string>).IsAssignableFrom(make.ReturnType) ? make : null);

            return m;
        }

        private T? Record<T>(string display, T? member) where T : class
        {
            Checked.Add(display);
            if (member is null)
                Missing.Add(display);
            return member;
        }

        private Assembly? LoadAssembly(string name)
        {
            Checked.Add($"assembly {name}");
            try
            {
                return Assembly.Load(name);
            }
            catch (Exception ex) when (ex is FileNotFoundException or BadImageFormatException or FileLoadException)
            {
                Missing.Add($"assembly {name}");
                return null;
            }
        }

        private Type? FindType(Assembly assembly, string fullName)
            => Record(fullName, assembly.GetType(fullName, throwOnError: false));
    }
}
