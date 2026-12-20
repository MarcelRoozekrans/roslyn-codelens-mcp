using System.Text.Json;
using System.Text.Json.Nodes;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using RoslynCodeLens.Models;

namespace RoslynCodeLens;

/// <summary>
/// Checks a tool call's argument names against the tool's input schema. The SDK binds arguments by exact name and
/// ignores the rest, so a misspelled or wrongly capitalised optional argument would silently fall back to its default.
/// </summary>
internal static class ToolArguments
{
    /// <summary>The argument names <paramref name="inputSchema"/> defines: the keys of its <c>properties</c>.</summary>
    public static IReadOnlySet<string> ParameterNames(JsonElement inputSchema)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);
        if (inputSchema.ValueKind == JsonValueKind.Object
            && inputSchema.TryGetProperty("properties", out var properties)
            && properties.ValueKind == JsonValueKind.Object)
        {
            foreach (var property in properties.EnumerateObject())
                names.Add(property.Name);
        }

        return names;
    }

    /// <summary>
    /// A copy of <paramref name="tool"/> whose input schema sets <c>additionalProperties: false</c>, so a client that
    /// validates arguments against the schema catches an unknown name too. <paramref name="tool"/> is not changed.
    /// </summary>
    public static Tool WithClosedInputSchema(Tool tool)
    {
        var options = McpJsonUtilities.DefaultOptions;
        var copy = JsonSerializer.Deserialize<Tool>(JsonSerializer.SerializeToElement(tool, options), options)!;

        var schema = JsonNode.Parse(tool.InputSchema.GetRawText())!.AsObject();
        schema["additionalProperties"] = false;
        copy.InputSchema = JsonSerializer.SerializeToElement(schema, options);
        return copy;
    }

    /// <summary>
    /// Throws <see cref="ToolErrorCode.InvalidArgument"/> naming every argument in <paramref name="arguments"/> that
    /// is not in <paramref name="parameterNames"/>; a name that differs only in case gets the defined name suggested.
    /// </summary>
    public static void Validate(IReadOnlySet<string> parameterNames, IDictionary<string, JsonElement>? arguments)
    {
        if (arguments is null)
            return;

        var unknown = arguments.Keys.Where(name => !parameterNames.Contains(name)).ToList();
        if (unknown.Count == 0)
            return;

        var described = unknown.Select(name =>
            parameterNames.FirstOrDefault(p => string.Equals(p, name, StringComparison.OrdinalIgnoreCase)) is { } match
                ? $"'{name}' (did you mean '{match}'?)"
                : $"'{name}'");

        throw new McpToolException(
            ToolErrorCode.InvalidArgument,
            $"Unknown argument(s): {string.Join(", ", described)}.",
            new
            {
                unknownArguments = unknown,
                validArguments = parameterNames.Order(StringComparer.Ordinal).ToArray(),
            });
    }
}
