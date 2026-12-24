using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RoslynCodeLens;

/// <summary>
/// Wraps every tool: a thrown exception becomes a <see cref="CallToolResult"/> with <c>IsError</c> and structured
/// JSON, and an argument name the tool does not define fails the call (<see cref="ToolArguments"/>). A call that runs
/// holds back the memory release, which would pause it.
/// </summary>
internal sealed class StructuredErrorToolWrapper : DelegatingMcpServerTool
{
    private readonly Tool _protocolTool;
    private readonly IReadOnlySet<string> _parameterNames;

    public StructuredErrorToolWrapper(McpServerTool inner)
        : base(inner)
    {
        _protocolTool = ToolArguments.WithClosedInputSchema(inner.ProtocolTool);
        _parameterNames = ToolArguments.ParameterNames(inner.ProtocolTool.InputSchema);
    }

    internal IdleMemoryRelease IdleRelease { get; init; } = IdleMemoryRelease.Shared;

    public override Tool ProtocolTool => _protocolTool;

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
        using var work = IdleRelease.BeginWork();
        try
        {
            ToolArguments.Validate(_parameterNames, request.Params?.Arguments);
            return await base.InvokeAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Let MCP framework handle cancellation natively.
            throw;
        }
        catch (Exception ex)
        {
            return new CallToolResult
            {
                IsError = true,
                Content = [new TextContentBlock { Text = McpToolExceptionFormatter.FormatAsContentText(ex) }],
            };
        }
    }
}
