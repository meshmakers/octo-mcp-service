using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     AB#10573: a <c>tools/call</c> request filter that checks the call's arguments against the <c>required</c> list of the
///     tool's input schema before the tool runs. A missing (or JSON <c>null</c>) required argument returns a structured
///     error result naming it (<c>errorCode</c> <see cref="MissingArgumentCode" />, <c>missingArguments</c>, and the given
///     arguments the tool does not know), instead of the binder's unhandled <see cref="ArgumentException" /> ("missing
///     required parameter ...") that reached the logs as an error. Registered after the agent mandate filter, so a caller
///     learns nothing about a tool it may not call. A tool that is not found is passed on unchanged.
/// </summary>
internal static class ToolArgumentValidationFilter
{
    /// <summary>The error code of a call without a required argument.</summary>
    public const string MissingArgumentCode = "MISSING_ARGUMENT";

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The filter, registered by <c>McpServerSetup.WithOctoCapabilities</c>.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        (context, cancellationToken) =>
        {
            var toolName = context.Params?.Name ?? string.Empty;
            var tool = FindTool(context.Server, toolName);
            if (tool != null &&
                Check(tool.ProtocolTool.InputSchema, context.Params?.Arguments) is { } refusal)
            {
                return ValueTask.FromResult(ErrorResult(toolName, refusal));
            }

            return next(context, cancellationToken);
        };

    /// <summary>
    ///     The outcome of the check: <c>null</c> when every required argument is present and not <c>null</c>; else the
    ///     missing names (schema order) and the given names the schema does not declare.
    /// </summary>
    internal static ArgumentCheck? Check(JsonElement inputSchema, IDictionary<string, JsonElement>? arguments)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object ||
            !inputSchema.TryGetProperty("required", out var required) || required.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        var missing = required.EnumerateArray()
            .Where(r => r.ValueKind == JsonValueKind.String)
            .Select(r => r.GetString()!)
            .Where(name => arguments == null || !arguments.TryGetValue(name, out var value) ||
                           value.ValueKind is JsonValueKind.Null or JsonValueKind.Undefined)
            .ToList();
        if (missing.Count == 0)
        {
            return null;
        }

        var declared = inputSchema.TryGetProperty("properties", out var properties) &&
                       properties.ValueKind == JsonValueKind.Object
            ? properties.EnumerateObject().Select(p => p.Name).ToHashSet(StringComparer.Ordinal)
            : [];
        var unknown = (arguments?.Keys ?? Enumerable.Empty<string>())
            .Where(name => !declared.Contains(name))
            .Order(StringComparer.Ordinal)
            .ToList();
        return new ArgumentCheck(missing, unknown);
    }

    /// <summary>The error result: <c>isError</c> set, the code, a message naming the arguments, as JSON text.</summary>
    internal static CallToolResult ErrorResult(string toolName, ArgumentCheck check)
    {
        var message = $"Missing required argument(s) of tool '{toolName}': {string.Join(", ", check.Missing)}.";
        if (check.Unknown.Count > 0)
        {
            message += $" The tool does not know the argument(s) {string.Join(", ", check.Unknown)}.";
        }

        return new CallToolResult
        {
            IsError = true,
            Content =
            [
                new TextContentBlock
                {
                    Text = JsonSerializer.Serialize(new
                    {
                        isSuccess = false,
                        errorCode = MissingArgumentCode,
                        errorMessage = message,
                        tool = toolName,
                        missingArguments = check.Missing,
                        unknownArguments = check.Unknown
                    }, JsonOptions)
                }
            ]
        };
    }

    private static McpServerTool? FindTool(McpServer server, string toolName)
    {
        McpServerTool? tool = null;
        if (server.ServerOptions.ToolCollection is { } collection)
        {
            collection.TryGetPrimitive(toolName, out tool);
        }

        return tool ?? server.Services?.GetServices<McpServerTool>()
            .FirstOrDefault(t => string.Equals(t.ProtocolTool.Name, toolName, StringComparison.Ordinal));
    }
}

/// <summary>Result of <see cref="ToolArgumentValidationFilter.Check" />.</summary>
internal sealed record ArgumentCheck(IReadOnlyList<string> Missing, IReadOnlyList<string> Unknown);
