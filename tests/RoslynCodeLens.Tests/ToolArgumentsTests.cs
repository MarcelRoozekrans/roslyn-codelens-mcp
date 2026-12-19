using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using RoslynCodeLens.BackgroundTasks;
using RoslynCodeLens.Models;
using RoslynCodeLens.Security;

namespace RoslynCodeLens.Tests;

/// <summary>
/// An argument name a tool does not define fails the call instead of being ignored (#767), and every tool's input
/// schema says so with <c>additionalProperties: false</c>.
/// </summary>
public class ToolArgumentsTests
{
    private static IReadOnlyList<McpServerTool> RegisteredTools()
    {
        // The services Program registers: the SDK leaves a parameter of a registered service type out of the schema.
        // The factories never run; only the registrations matter.
        var services = new ServiceCollection();
        services.AddSingleton<MultiSolutionManager>(_ => throw new InvalidOperationException());
        services.AddSingleton<TrustStore>(_ => throw new InvalidOperationException());
        services.AddSingleton<AnalyzerAllowlist>(_ => throw new InvalidOperationException());
        services.AddSingleton<BackgroundTaskStore>(_ => throw new InvalidOperationException());
        services.AddMcpServer().WithToolsFromAssembly(typeof(ToolSelection).Assembly);
        var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!.ToList();
    }

    private static McpServerTool Tool(string name) => RegisteredTools().Single(t => t.ProtocolTool.Name == name);

    private static Dictionary<string, JsonElement> Arguments(params (string Name, object Value)[] arguments)
        => arguments.ToDictionary(a => a.Name, a => JsonSerializer.SerializeToElement(a.Value), StringComparer.Ordinal);

    [Fact]
    public void WrappedTools_InputSchemasRejectAdditionalProperties()
    {
        foreach (var tool in RegisteredTools())
        {
            var schema = new StructuredErrorToolWrapper(tool).ProtocolTool.InputSchema;

            Assert.True(schema.TryGetProperty("additionalProperties", out var additional), tool.ProtocolTool.Name);
            Assert.Equal(JsonValueKind.False, additional.ValueKind);
        }
    }

    [Fact]
    public void WrappedTool_KeepsTheRestOfTheSchemaAndTool()
    {
        var tool = Tool("find_references");

        var wrapped = new StructuredErrorToolWrapper(tool).ProtocolTool;

        Assert.Equal(tool.ProtocolTool.Name, wrapped.Name);
        Assert.Equal(tool.ProtocolTool.Description, wrapped.Description);
        Assert.Equal(
            ToolArguments.ParameterNames(tool.ProtocolTool.InputSchema),
            ToolArguments.ParameterNames(wrapped.InputSchema));
        Assert.Equal(
            tool.ProtocolTool.InputSchema.GetProperty("required").ToString(),
            wrapped.InputSchema.GetProperty("required").ToString());
        Assert.False(tool.ProtocolTool.InputSchema.TryGetProperty("additionalProperties", out _),
            "wrapping must not change the inner tool's schema");
    }

    [Fact]
    public void ParameterNames_AreTheSchemaProperties()
    {
        var names = ToolArguments.ParameterNames(Tool("find_references").ProtocolTool.InputSchema);

        Assert.Equal(["kinds", "limit", "solution", "symbol"], names.Order(StringComparer.Ordinal));
    }

    [Theory]
    [InlineData("limt")]
    [InlineData("Limit")]
    public void Validate_UnknownArgument_ThrowsInvalidArgumentNamingIt(string misspelled)
    {
        var names = ToolArguments.ParameterNames(Tool("find_references").ProtocolTool.InputSchema);

        var ex = Assert.Throws<McpToolException>(() =>
            ToolArguments.Validate(names, Arguments(("symbol", "IWorker"), (misspelled, 1))));

        Assert.Equal(ToolErrorCode.InvalidArgument, ex.Code);
        Assert.Contains($"'{misspelled}'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_WrongCase_SuggestsTheDefinedName()
    {
        var names = ToolArguments.ParameterNames(Tool("find_references").ProtocolTool.InputSchema);

        var ex = Assert.Throws<McpToolException>(() =>
            ToolArguments.Validate(names, Arguments(("symbol", "IWorker"), ("Limit", 1))));

        Assert.Contains("did you mean 'limit'", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_SeveralUnknownArguments_NamesEachAndListsTheValidOnes()
    {
        var names = ToolArguments.ParameterNames(Tool("find_implementations").ProtocolTool.InputSchema);

        var ex = Assert.Throws<McpToolException>(() =>
            ToolArguments.Validate(names, Arguments(("symbol", "IWorker"), ("projct", "Nope"), ("limt", 1))));

        Assert.Contains("'projct'", ex.Message, StringComparison.Ordinal);
        Assert.Contains("'limt'", ex.Message, StringComparison.Ordinal);
        var details = JsonSerializer.Serialize(ex.Details);
        Assert.Contains("\"validArguments\":[\"limit\",\"solution\",\"symbol\"]", details, StringComparison.Ordinal);
    }

    [Fact]
    public void Validate_DefinedArgumentsOrNone_Passes()
    {
        var names = ToolArguments.ParameterNames(Tool("find_references").ProtocolTool.InputSchema);

        ToolArguments.Validate(names, Arguments(("symbol", "IWorker"), ("limit", 1), ("kinds", new[] { "read" })));
        ToolArguments.Validate(names, arguments: null);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"type\":\"object\",\"properties\":true}")]
    [InlineData("[]")]
    public void ParameterNames_SchemaWithoutAPropertiesObject_IsEmpty(string schema)
    {
        Assert.Empty(ToolArguments.ParameterNames(JsonDocument.Parse(schema).RootElement));
    }

    [Fact]
    public async Task InvokeAsync_UnknownArgument_ReturnsAnInvalidArgumentErrorWithoutCallingTheTool()
    {
        var called = false;
        var tool = McpServerTool.Create((string symbol) => { called = true; return symbol; },
            new McpServerToolCreateOptions { Name = "probe" });
        await using var transport = new StreamServerTransport(new MemoryStream(), new MemoryStream());
        await using var server = McpServer.Create(transport, new McpServerOptions());
        var request = new RequestContext<CallToolRequestParams>(server, new JsonRpcRequest { Method = "tools/call" })
        {
            Params = new CallToolRequestParams { Name = "probe", Arguments = Arguments(("symbol", "x"), ("limt", 1)) },
        };

        var result = await new StructuredErrorToolWrapper(tool).InvokeAsync(request, CancellationToken.None);

        Assert.True(result.IsError);
        var text = Assert.IsType<TextContentBlock>(Assert.Single(result.Content)).Text;
        Assert.Contains("InvalidArgument", text, StringComparison.Ordinal);
        Assert.Contains("'limt'", text, StringComparison.Ordinal);
        Assert.False(called);
    }
}
