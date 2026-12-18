using Microsoft.CodeAnalysis;

namespace RoslynCodeLens.Tests.Fixtures;

/// <summary>
/// Metadata references for in-memory test compilations, each built once and shared by the whole suite.
/// <para>
/// <see cref="MetadataReference.CreateFromFile(string, MetadataReferenceProperties, DocumentationProvider?)"/>
/// copies the entire assembly into native memory, which only the reference's finalizer frees. The GC
/// cannot see that memory, so with a small managed heap it rarely runs the finalizers, and glibc keeps
/// the freed blocks resident. Creating references per test — System.Private.CoreLib alone is 17 MB —
/// grew the net11.0 test host past 8 GB and ran the 16 GB CI runner out of memory (#763). A reference
/// is immutable and safe to share between compilations, so every test takes these instead.
/// </para>
/// </summary>
internal static class TestReferences
{
    private static readonly Lazy<MetadataReference> CoreLibReference =
        new(() => CreateFromFile(typeof(object).Assembly.Location));

    private static readonly Lazy<IReadOnlyList<MetadataReference>> TrustedPlatformReferences =
        new(() => ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => p.EndsWith(".dll", StringComparison.Ordinal))
            .Select(CreateFromFile)
            .ToList());

    /// <summary>System.Private.CoreLib, enough for a compilation that needs only the core types.</summary>
    public static MetadataReference CoreLib => CoreLibReference.Value;

    /// <summary>
    /// The test host's trusted-platform-assemblies closure: the shared framework plus every assembly the
    /// test project deploys. A superset of what is loaded in the AppDomain at any moment, and stable,
    /// unlike <see cref="AppDomain.GetAssemblies"/>, whose result depends on which tests ran before.
    /// </summary>
    public static IReadOnlyList<MetadataReference> TrustedPlatformAssemblies => TrustedPlatformReferences.Value;

#pragma warning disable RS0030 // The one place that creates file references; see the class remarks.
    private static MetadataReference CreateFromFile(string path) => MetadataReference.CreateFromFile(path);
#pragma warning restore RS0030
}
