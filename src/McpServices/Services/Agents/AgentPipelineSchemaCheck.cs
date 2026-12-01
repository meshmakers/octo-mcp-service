using System.Text.Json;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     Validates the pipeline definitions of a proposal against the adapter's pipeline schema; the default calls the same
///     code as the tool <c>validate_pipeline_definition</c> with the caller's token. Registered as a service so tests can
///     replace it.
/// </summary>
internal interface IAgentPipelineValidator
{
    /// <summary>Validates <paramref name="definition" /> against the schema of the adapter <paramref name="adapterId" />.</summary>
    Task<ValidatePipelineDefinitionResponse> ValidateAsync(McpServer server, string adapterId, string definition);
}

/// <summary>The validator of the service: <see cref="PipelineTools.ValidatePipelineDefinition" />.</summary>
internal sealed class AgentPipelineValidator : IAgentPipelineValidator
{
    /// <inheritdoc />
    public Task<ValidatePipelineDefinitionResponse> ValidateAsync(McpServer server, string adapterId, string definition) =>
        PipelineTools.ValidatePipelineDefinition(server, adapterId, definition);
}

/// <summary>
///     The schema check of a proposal that deploys or imports pipelines: before a proposal of <c>deploy_pipeline</c> or
///     <c>import_runtime_model</c> is recorded, every pipeline definition it carries passes the adapter's pipeline schema
///     (the same validation as <c>validate_pipeline_definition</c>), so an invalid definition never reaches a proposal card
///     and its confirm cannot fail on the schema. It runs after the mandate check (grants, argument constraints and the
///     heuristic node check all passed) and adds a refusal, never an admission. A definition that cannot be validated
///     (the schema cannot be fetched, a validation error of the tool) refuses the proposal (fail closed).
/// </summary>
internal static class AgentPipelineSchemaCheck
{
    /// <summary>Refusal code of a proposal whose pipeline definition does not pass, or cannot be checked against, the schema.</summary>
    public const string PipelineDefinitionInvalid = "PipelineDefinitionInvalid";

    /// <summary>The most schema errors a refusal names.</summary>
    internal const int MaxErrorsNamed = 5;

    private const string ExecutesRole = "System.Communication/Executes";
    private const string DefinitionAttribute = "System.Communication/PipelineDefinition";

    /// <summary>
    ///     Returns the reason the proposal is refused, or null when every pipeline definition it carries is valid (or the
    ///     tool carries none).
    /// </summary>
    public static async Task<string?> FindRefusalAsync(string toolName, IReadOnlyDictionary<string, JsonElement>? arguments,
        RuntimeModelReader? readRuntimeModel, Func<string, string, Task<ValidatePipelineDefinitionResponse>> validate)
    {
        var (pipelines, error) = await PipelinesOfAsync(toolName, arguments, readRuntimeModel);
        if (error != null)
        {
            return error;
        }

        foreach (var (label, adapterId, definition) in pipelines)
        {
            ValidatePipelineDefinitionResponse response;
            try
            {
                response = await validate(adapterId, definition);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return $"{label} could not be checked against the pipeline schema of adapter '{adapterId}' " +
                       $"({ex.GetType().Name}); the proposal is refused (fail closed). Validate it with " +
                       "validate_pipeline_definition and try again.";
            }

            if (!response.IsSuccess)
            {
                return $"{label} could not be checked against the pipeline schema of adapter '{adapterId}' " +
                       $"({ErrorTextRedactor.Redact(response.ErrorMessage ?? response.ErrorCode ?? "no reason given")}); the proposal is refused " +
                       "(fail closed). Validate it with validate_pipeline_definition and try again.";
            }

            if (!response.IsValid)
            {
                var errors = response.Errors.Take(MaxErrorsNamed).Select(e => $"{e.Path}: {e.Message}").ToList();
                var total = Math.Max(response.TotalErrorCount, response.Errors.Count);
                return $"{label} does not pass the pipeline schema of adapter '{adapterId}' ({total} error(s): " +
                       $"{string.Join("; ", errors)}{(total > errors.Count ? "; …" : string.Empty)}). Fix the " +
                       "definition, validate it with validate_pipeline_definition and propose again.";
            }
        }

        return null;
    }

    /// <summary>The pipelines a call deploys (<c>deploy_pipeline</c>) or imports (<c>import_runtime_model</c>).</summary>
    internal static async Task<(IReadOnlyList<(string Label, string AdapterId, string Definition)> Pipelines, string? Error)>
        PipelinesOfAsync(string toolName, IReadOnlyDictionary<string, JsonElement>? arguments,
            RuntimeModelReader? readRuntimeModel)
    {
        switch (toolName)
        {
            case "deploy_pipeline":
            {
                var adapterId = StringArgument(arguments, "adapterId");
                var definition = StringArgument(arguments, "pipelineDefinition");
                if (definition == null)
                {
                    // No definition, nothing to check: the tool itself refuses the call without one.
                    return ([], null);
                }

                if (adapterId == null)
                {
                    return ([], "deploy_pipeline needs the adapterId whose pipeline schema the definition is checked " +
                                "against; the proposal is refused.");
                }

                return ([("The pipeline definition", adapterId, definition)], null);
            }
            case "import_runtime_model":
                return await PipelinesOfRuntimeModelAsync(arguments, readRuntimeModel);
            default:
                return ([], null);
        }
    }

    private static async Task<(IReadOnlyList<(string Label, string AdapterId, string Definition)> Pipelines, string? Error)>
        PipelinesOfRuntimeModelAsync(IReadOnlyDictionary<string, JsonElement>? arguments,
            RuntimeModelReader? readRuntimeModel)
    {
        // Only an inline runtime model can be read here; the mandate's runtimeModel constraint refuses an upload before
        // this point. Without inline content there is nothing to check.
        var content = StringArgument(arguments, "content");
        if (content == null)
        {
            return ([], null);
        }

        if (readRuntimeModel == null)
        {
            return ([], "the runtime model cannot be read here (no reader); the proposal is refused (fail closed).");
        }

        var format = StringArgument(arguments, AgentRuntimeModelCheck.FormatArgument)?.Trim().ToLowerInvariant() ?? "yaml";
        RtModelRootTcDto? model;
        string? readError = null;
        try
        {
            model = await readRuntimeModel(content, format);
        }
        catch (InvalidDataException ex)
        {
            // The serializer's own messages about the caller's file, so the agent can fix it.
            model = null;
            readError = ex.Message.Length > 300 ? ex.Message[..300] + "…" : ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            model = null;
        }

        if (model?.Entities == null)
        {
            return ([], readError == null
                ? "the inline runtime model cannot be read; the proposal is refused."
                : $"the inline runtime model cannot be read ({readError.Trim()}); the proposal is refused.");
        }

        var pipelines = new List<(string, string, string)>();
        foreach (var entity in model.Entities)
        {
            if (AgentRuntimeModelCheck.RuntimeIdOf(entity.CkTypeId?.ToString()) != AgentRuntimeModelCheck.PipelineType)
            {
                continue;
            }

            var definition = entity.Attributes?
                .FirstOrDefault(a => AgentRuntimeModelCheck.RuntimeIdOf(a.Id?.ToString()) == DefinitionAttribute)?.Value as string;
            if (string.IsNullOrWhiteSpace(definition))
            {
                // A pipeline without a definition deploys nothing; deploy_pipeline checks the definition it deploys.
                continue;
            }

            var adapters = (entity.Associations ?? [])
                .Where(a => AgentRuntimeModelCheck.RuntimeIdOf(a.RoleId?.ToString()) == ExecutesRole)
                .Select(a => a.TargetRtId.ToString())
                .Distinct(StringComparer.Ordinal)
                .ToList();
            if (adapters.Count != 1)
            {
                return ([], $"pipeline '{entity.RtId}' must link exactly one adapter with {ExecutesRole} so its " +
                            "definition can be checked against that adapter's pipeline schema; the proposal is refused.");
            }

            pipelines.Add(($"The definition of pipeline '{entity.RtId}'", adapters[0], definition));
        }

        return (pipelines, null);
    }

    private static string? StringArgument(IReadOnlyDictionary<string, JsonElement>? arguments, string name) =>
        arguments != null && arguments.TryGetValue(name, out var value) && value.ValueKind == JsonValueKind.String &&
        !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;
}
