using System.Text.Json;
using RoslynCodeLens.Models;
using RoslynCodeLens.Symbols;
using RoslynCodeLens.Tests.Fixtures;
using RoslynCodeLens.Tools;

namespace RoslynCodeLens.Tests.Tools;

/// <summary>
/// A name that resolves to nothing must not read as a symbol without results (#766): find_references and
/// find_implementations report <c>status: notFound</c> in the summary, as find_callers does.
/// </summary>
public class LookupNotFoundTests
{
    private const string Source = """
        namespace Demo;

        public interface IWorker
        {
            int Run(int count);
        }

        public class Fast : IWorker
        {
            public int Run(int count) => count;
        }
        """;

    private static (LoadedSolution Loaded, SymbolResolver Resolver, MetadataSymbolResolver Metadata) Create()
    {
        var (loaded, resolver) = RenameTestWorkspace.Create(("Worker.cs", Source));
        return (loaded, resolver, new MetadataSymbolResolver(loaded, resolver));
    }

    private static string Status(object? summary)
        => JsonDocument.Parse(JsonSerializer.Serialize(summary)).RootElement.GetProperty("status").GetString()!;

    [Theory]
    [InlineData("Demo.Nope")]
    [InlineData("IWorker.Nope")]
    [InlineData("Fast.Run(string)")]
    public void FindReferences_UnknownName_IsNotFound(string symbol)
    {
        var (loaded, resolver, metadata) = Create();

        var result = FindReferencesLogic.Execute(loaded, resolver, metadata, symbol);

        Assert.False(result.Found);
        Assert.Empty(result.References);
        Assert.Equal("notFound", Status(FindReferencesTool.BuildResult(result, kinds: null, limit: 500).Summary));
    }

    [Fact]
    public void FindReferences_SymbolWithoutReferences_IsFoundAndEmpty()
    {
        var (loaded, resolver, metadata) = Create();

        var result = FindReferencesLogic.Execute(loaded, resolver, metadata, "Fast.Run");

        Assert.True(result.Found);
        Assert.Empty(result.References);
        Assert.Equal("ok", Status(FindReferencesTool.BuildResult(result, kinds: null, limit: 500).Summary));
    }

    [Fact]
    public void FindReferences_KindFilterRemovingEverything_StaysFound()
    {
        var (loaded, resolver, metadata) = Create();

        var result = FindReferencesLogic.Execute(loaded, resolver, metadata, "IWorker");
        var envelope = FindReferencesTool.BuildResult(result, kinds: ["write"], limit: 500);

        Assert.Empty(envelope.Items);
        Assert.Equal("ok", Status(envelope.Summary));
    }

    [Theory]
    [InlineData("Demo.Nope")]
    [InlineData("IWorker.Nope")]
    [InlineData("IWorker.Run(string)")]
    public void FindImplementations_UnknownName_IsNotFound(string symbol)
    {
        var (loaded, resolver, metadata) = Create();

        var result = FindImplementationsLogic.Execute(loaded, resolver, metadata, symbol);

        Assert.False(result.Found);
        Assert.Empty(result.Implementations);
        Assert.Equal("notFound", Status(FindImplementationsTool.BuildResult(result, limit: 200).Summary));
    }

    [Fact]
    public void FindImplementations_TypeWithoutDerivedTypes_IsFoundAndEmpty()
    {
        var (loaded, resolver, metadata) = Create();

        var result = FindImplementationsLogic.Execute(loaded, resolver, metadata, "Fast");

        Assert.True(result.Found);
        Assert.Empty(result.Implementations);
        Assert.Equal("ok", Status(FindImplementationsTool.BuildResult(result, limit: 200).Summary));
    }

    [Fact]
    public void FindImplementations_Interface_ListsImplementorWithStatusOk()
    {
        var (loaded, resolver, metadata) = Create();

        var envelope = FindImplementationsTool.BuildResult(
            FindImplementationsLogic.Execute(loaded, resolver, metadata, "IWorker"), limit: 200);

        Assert.Equal("Demo.Fast", Assert.Single(envelope.Items).FullName);
        Assert.Equal("ok", Status(envelope.Summary));
    }
}
