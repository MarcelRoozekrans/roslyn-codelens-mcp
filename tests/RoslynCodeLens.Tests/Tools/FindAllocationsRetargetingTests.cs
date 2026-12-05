using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using RoslynCodeLens.Models;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// Issue 618: a netstandard2.0 library called from a net10.0 project. The library's methods reach the caller through a
/// retargeted assembly, a different symbol from the library compilation's own, and the walk must still enter them.
/// </summary>
[Collection("ForwardedTypesSolution")]
public class FindAllocationsRetargetingTests(ForwardedTypesSolutionFixture fixture)
{
    private const string LibrarySource = """
        namespace Lib
        {
            public sealed class Box { }
            public static class Factory { public static Box Make() { return new Box(); } }
            public class Base
            {
                public Base() { Factory.Make(); }
                protected Base(int n = 1) { _ = new int[n]; }
            }
            public sealed class Derived : Base { }
        }
        """;

    private const string AppSource = """
        namespace App
        {
            public static class Entry
            {
                public static object Run() { return Lib.Factory.Make(); }
                public static object Create() { return new Lib.Derived(); }
            }
        }
        """;

    // netstandard2.0 has no Span; these stand in for System.Memory's, which the compiler finds by name.
    private const string SpanLibrarySource = """
        namespace System
        {
            public readonly ref struct Span<T>
            {
                public Span(T[] array) { Length = array.Length; }
                public int Length { get; }
            }
            public readonly ref struct ReadOnlySpan<T>
            {
                public ReadOnlySpan(T[] array) { Length = array.Length; }
                public unsafe ReadOnlySpan(void* pointer, int length) { Length = length; }
                public int Length { get; }
            }
        }
        namespace Lib
        {
            using System;

            public static class Spans
            {
                public static int Make(int a, int b)
                {
                    Span<int> s = [a, b];
                    ReadOnlySpan<int> r = [a];
                    Span<int> e = [];
                    ReadOnlySpan<byte> c = [1, 2];
                    return s.Length + r.Length + e.Length + c.Length;
                }
            }
        }
        """;

    [Fact]
    public void SpanCollectionExpressionWithoutInlineArraysAllocates()
    {
        var netStandard = fixture.Loaded.Solution.Projects.Single(p => p.Name == "NetStdLib");
        var id = ProjectId.CreateNewId();
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(id, VersionStamp.Default, "Lib", "Lib", LanguageNames.CSharp,
                compilationOptions: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true),
                parseOptions: new CSharpParseOptions(LanguageVersion.Latest),
                metadataReferences: netStandard.MetadataReferences))
            .AddDocument(DocumentId.CreateNewId(id), "Spans.cs", SpanLibrarySource, filePath: "/src/Lib/Spans.cs");
        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        compilations[id] = solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };
        Assert.Empty(compilations[id].GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error));
        Assert.False(compilations[id].SupportsRuntimeCapability(RuntimeCapability.InlineArrayTypes));

        var result = FindAllocationsLogic.Execute(
            loaded, new SymbolResolver(loaded), new FindAllocationsOptions("Spans.Make", null, null, false, 5, false, 500))!;

        // The two non-constant ones become arrays; the empty one is default, the byte constants static data.
        Assert.Equal(["array", "array"], result.Sites.Select(s => s.Kind));
    }

    [Fact]
    public void CalleeInANetStandardLibraryIsFollowed()
    {
        var loaded = LoadLibraryAndApp();
        var result = FindAllocationsLogic.Execute(
            loaded, new SymbolResolver(loaded), new FindAllocationsOptions("Entry.Run", null, null, true, 5, false, 500))!;

        var site = Assert.Single(result.Sites);
        Assert.Equal("Lib.Box", site.Type);
        Assert.Equal("Lib", site.Project);
    }

    [Fact]
    public void ImplicitConstructorInANetStandardLibraryFollowsItsBaseConstructor()
    {
        // The implicit constructor is seen through the retargeted assembly; Base() wins over Base(int n = 1).
        var loaded = LoadLibraryAndApp();
        var result = FindAllocationsLogic.Execute(
            loaded, new SymbolResolver(loaded), new FindAllocationsOptions("Entry.Create", null, null, true, 5, false, 500))!;

        Assert.Equal(["Lib.Box", "Lib.Derived"], result.Sites.Select(s => s.Type).Order(StringComparer.Ordinal));
    }

    private LoadedSolution LoadLibraryAndApp()
    {
        var netStandard = fixture.Loaded.Solution.Projects.Single(p => p.Name == "NetStdLib");
        var framework = ((string)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")!)
            .Split(Path.PathSeparator)
            .Where(p => Path.GetFileName(p).StartsWith("System", StringComparison.Ordinal) || Path.GetFileName(p) == "netstandard.dll")
            .Select(p => (MetadataReference)MetadataReference.CreateFromFile(p));

        var libraryId = ProjectId.CreateNewId();
        var appId = ProjectId.CreateNewId();
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var solution = new AdhocWorkspace().CurrentSolution
            .AddProject(ProjectInfo.Create(libraryId, VersionStamp.Default, "Lib", "Lib", LanguageNames.CSharp,
                compilationOptions: options, metadataReferences: netStandard.MetadataReferences))
            .AddDocument(DocumentId.CreateNewId(libraryId), "Lib.cs", LibrarySource, filePath: "/src/Lib/Lib.cs")
            .AddProject(ProjectInfo.Create(appId, VersionStamp.Default, "App", "App", LanguageNames.CSharp,
                compilationOptions: options, metadataReferences: framework, projectReferences: [new ProjectReference(libraryId)]))
            .AddDocument(DocumentId.CreateNewId(appId), "App.cs", AppSource, filePath: "/src/App/App.cs");

        var compilations = new ConcurrentDictionary<ProjectId, Compilation>();
        foreach (var id in new[] { libraryId, appId })
            compilations[id] = solution.GetProject(id)!.GetCompilationAsync().GetAwaiter().GetResult()!;
        var loaded = new LoadedSolution { Solution = solution, Compilations = compilations };

        Assert.Empty(compilations.Values.SelectMany(c => c.GetDiagnostics()).Where(d => d.Severity == DiagnosticSeverity.Error));
        // The precondition: the app sees the library through another assembly symbol.
        var seenFromApp = compilations[appId].GetTypeByMetadataName("Lib.Factory")!.ContainingAssembly;
        Assert.False(SymbolEqualityComparer.Default.Equals(seenFromApp, compilations[libraryId].Assembly));
        return loaded;
    }
}
