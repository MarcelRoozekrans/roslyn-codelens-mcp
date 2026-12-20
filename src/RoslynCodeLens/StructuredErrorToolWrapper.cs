using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace RoslynCodeLens;

/// <summary>
/// Wraps every tool: a thrown exception becomes a <see cref="CallToolResult"/> with <c>IsError</c> and structured
/// JSON, and an argument name the tool does not define fails the call (<see cref="ToolArguments"/>).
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

    public override Tool ProtocolTool => _protocolTool;

    public override async ValueTask<CallToolResult> InvokeAsync(
        RequestContext<CallToolRequestParams> request,
        CancellationToken cancellationToken)
    {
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
