using System.Reflection;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Server;

namespace RoslynCodeLens.Tests;

/// <summary>
/// Clients use the <c>readOnlyHint</c> annotation to decide which calls need the user's approval (#757).
/// </summary>
public class ToolReadOnlyHintTests
{
    // These write source files or the trust store, except load_solution: it opens a path the caller chooses, and
    // that runs the solution's MSBuild files and source generators. The other tools work on solutions that are
    // already loaded, and switching, rebuilding and unloading those changes only the memory of the server.
    private static readonly string[] ToolsThatNeedApproval =
        ["apply_code_action", "change_signature", "load_solution", "rename_symbol", "revoke_trust", "trust_solution"];

    [Fact]
    public void EveryTool_DeclaresWhetherItIsReadOnly()
    {
        // The SDK leaves the hint out when the attribute does not set it, and clients then assume a write.
        var tools = typeof(ToolSelection).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Public | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            .SelectMany(m => m.GetCustomAttributesData())
            .Where(a => a.AttributeType == typeof(McpServerToolAttribute))
            .ToList();

        var undeclared = tools
            .Where(a => !a.NamedArguments.Any(n => n.MemberName == nameof(McpServerToolAttribute.ReadOnly)))
            .Select(a => a.NamedArguments.Single(n => n.MemberName == nameof(McpServerToolAttribute.Name)).TypedValue.Value)
            .ToList();

        Assert.NotEmpty(tools);
        Assert.True(undeclared.Count == 0, $"Tools that do not set ReadOnly on [McpServerTool]: {string.Join(", ", undeclared)}");
    }

    [Fact]
    public void OnlyTheToolsThatNeedApproval_AreListedAsNotReadOnly()
    {
        var services = new ServiceCollection();
        services.AddMcpServer().WithToolsFromAssembly(typeof(ToolSelection).Assembly);
        using var provider = services.BuildServiceProvider();

        var notReadOnly = provider.GetRequiredService<IOptions<McpServerOptions>>().Value.ToolCollection!
            .Select(t => new StructuredErrorToolWrapper(t).ProtocolTool)
            .Where(t => t.Annotations?.ReadOnlyHint is not true)
            .Select(t => t.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(ToolsThatNeedApproval, notReadOnly, StringComparer.Ordinal);
    }
}
