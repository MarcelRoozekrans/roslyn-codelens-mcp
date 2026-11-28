using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Analyzers;

namespace RoslynCodeLens.Tests.Analyzers;

/// <summary>
/// Issue #630: an analyzer's dependencies must resolve from its own directory, not from the first
/// file-name match among the dependency locations of every analyzer in the solution. The layout
/// mirrors two SDK targeting packs, or two worktrees: each directory ships an analyzer of the same
/// file name and its own version of a dependency, and each analyzer uses a type only its version has.
/// </summary>
public class AnalyzerDependencyResolutionTests : IDisposable
{
    private readonly string _tmp = Path.Combine(Path.GetTempPath(), "rcl-dep-test", Guid.NewGuid().ToString("N"));

    public AnalyzerDependencyResolutionTests() => Directory.CreateDirectory(_tmp);
    public void Dispose() { try { Directory.Delete(_tmp, recursive: true); } catch { /* best effort */ } }

    [Fact]
    public void Acquire_ResolvesDependencyFromAnalyzersOwnDirectory_WhateverTheRegistrationOrder()
    {
        var (analyzerV1, depV1) = BuildAnalyzerWithDependency("pack-v1", "1.0.0.0", "OnlyInV1");
        var (analyzerV2, depV2) = BuildAnalyzerWithDependency("pack-v2", "2.0.0.0", "OnlyInV2");

        using var cache = new SharedAnalyzerAssemblyCache();
        // Each analyzer sees the other directory's dependency first, which is what broke #630.
        var (asmV1, _) = cache.Acquire(analyzerV1, [depV2, analyzerV2, depV1, analyzerV1]);
        var (asmV2, _) = cache.Acquire(analyzerV2, [depV1, analyzerV1, depV2, analyzerV2]);

        Assert.Equal("OnlyInV1", RunProbe(asmV1));
        Assert.Equal("OnlyInV2", RunProbe(asmV2));
    }

    [Fact]
    public void Acquire_DependencyNotNextToAnalyzer_FallsBackToCompatibleVersionOnly()
    {
        var depV1 = BuildDependency(Path.Combine(_tmp, "elsewhere-v1"), "1.0.0.0", "OnlyInV1");
        var depV2 = BuildDependency(Path.Combine(_tmp, "elsewhere-v2"), "2.0.0.0", "OnlyInV2");
        var analyzer = BuildAnalyzer(Path.Combine(_tmp, "lonely"), depV2, "OnlyInV2");

        using var cache = new SharedAnalyzerAssemblyCache();
        // The lower, incompatible version comes first and must be skipped.
        var (asm, _) = cache.Acquire(analyzer, [depV1, depV2]);

        Assert.Equal("OnlyInV2", RunProbe(asm));
    }

    [Fact]
    public void Acquire_OnlyIncompatibleFallbackVersion_DoesNotLoadIt()
    {
        var depV1 = BuildDependency(Path.Combine(_tmp, "elsewhere-v1"), "1.0.0.0", "OnlyInV1");
        var depV2 = BuildDependency(Path.Combine(_tmp, "build-v2"), "2.0.0.0", "OnlyInV2");
        var analyzer = BuildAnalyzer(Path.Combine(_tmp, "lonely"), depV2, "OnlyInV2");

        using var cache = new SharedAnalyzerAssemblyCache();
        var (asm, _) = cache.Acquire(analyzer, [depV1]);

        // Unresolved, not a version mismatch: the v1 file is never loaded into the analyzer's ALC.
        Assert.Throws<FileNotFoundException>(() => RunProbe(asm));
        var loaded = System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(asm)!.Assemblies;
        Assert.DoesNotContain(loaded, a => string.Equals(a.GetName().Name, "Dep", StringComparison.Ordinal));
    }

    private (string Analyzer, string Dependency) BuildAnalyzerWithDependency(string dirName, string version, string typeName)
    {
        var dir = Path.Combine(_tmp, dirName);
        var dep = BuildDependency(dir, version, typeName);
        return (BuildAnalyzer(dir, dep, typeName), dep);
    }

    private static string BuildDependency(string dir, string version, string typeName) =>
        Emit(dir, "Dep", $$"""
            [assembly: System.Reflection.AssemblyVersion("{{version}}")]
            namespace Dep { public static class {{typeName}} { public static string Id => "{{typeName}}"; } }
            """, []);

    // Same assembly and file name in every directory, as in two targeting packs or two worktrees.
    private static string BuildAnalyzer(string dir, string dependencyPath, string typeName) =>
        Emit(dir, "Analyzer", $$"""
            public static class Probe { public static string Run() => Dep.{{typeName}}.Id; }
            """, [MetadataReference.CreateFromFile(dependencyPath)]);

    private static string Emit(string dir, string assemblyName, string source, MetadataReference[] extra)
    {
        Directory.CreateDirectory(dir);
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source)],
            [MetadataReference.CreateFromFile(typeof(object).Assembly.Location), .. extra],
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var path = Path.Combine(dir, assemblyName + ".dll");
        var emit = compilation.Emit(path);
        Assert.True(emit.Success, $"{assemblyName} failed to compile:\n" + string.Join("\n", emit.Diagnostics.Select(d => d.ToString())));
        return path;
    }

    private static string RunProbe(System.Reflection.Assembly analyzer)
    {
        try
        {
            return (string)analyzer.GetType("Probe", throwOnError: true)!.GetMethod("Run")!.Invoke(null, null)!;
        }
        catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is not null)
        {
            throw tie.InnerException;
        }
    }
}
