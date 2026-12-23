using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.Backend.McpServices.MethodClients.DataTransferObjects.System.Communication.v4;
using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Nodes;
using Json.Schema;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Communication.Contracts.Serialization;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     Pipeline deployment, execution, and debug tools. Mirrors octo-cli Pipeline commands.
///     Difference vs CLI: deploy_pipeline takes the pipeline definition inline (string), not a file path.
/// </summary>
[McpServerToolType]
public sealed class PipelineTools
{
    /// <summary>Get the deployment state of a pipeline.</summary>
    [McpServerTool(Name = "get_pipeline_status")]
    [Description("Get the deployment state of a pipeline. Equivalent to octo-cli GetPipelineStatus.")]
    public static async Task<PipelineDeploymentResponse> GetPipelineStatus(
        McpServer server,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(pipelineId))
        {
            return new PipelineDeploymentResponse { IsSuccess = false, ErrorMessage = "pipelineId is required." };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new PipelineDeploymentResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var dr = await ctx.Client!.GetPipelineDeploymentStateAsync(pipelineId);
            return new PipelineDeploymentResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                DeploymentResult = dr
            };
        }
        catch (Exception ex)
        {
            return new PipelineDeploymentResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Deploy a pipeline definition (YAML/JSON string) to the corresponding adapter.</summary>
    [McpServerTool(Name = "deploy_pipeline")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Deploy a pipeline definition (YAML or JSON) to the given adapter. The definition is passed inline as " +
        "a string — unlike the CLI which reads from a file. Equivalent to octo-cli DeployPipeline. " +
        ToolFormatExamples.PipelineRules + ToolFormatExamples.PipelineDefinition)]
    public static async Task<PipelineDeploymentResponse> DeployPipeline(
        McpServer server,
        [Description("Adapter runtime ID the pipeline runs on.")] string adapterId,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description(CommunicationMethodCall.SensitiveParameterPrefix +
                     "Pipeline definition (YAML or JSON) as a string.")] string pipelineDefinition,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(adapterId) || string.IsNullOrWhiteSpace(pipelineId) ||
            string.IsNullOrWhiteSpace(pipelineDefinition))
        {
            return new PipelineDeploymentResponse
            {
                IsSuccess = false,
                ErrorMessage = "adapterId, pipelineId and pipelineDefinition are required."
            };
        }

        var invalidId = CommunicationMethodCall.InvalidIdError(("adapterId", adapterId), ("pipelineId", pipelineId));
        if (invalidId != null)
        {
            return new PipelineDeploymentResponse { IsSuccess = false, ErrorMessage = invalidId };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new PipelineDeploymentResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            // The definition is a sensitive method parameter (it can carry credentials); it is never echoed.
            var outcome = await CommunicationMethodCall.RunAsync(() =>
                new RtPipelineMethodClient(ctx.TenantClient!).DeployAsync(pipelineId, adapterId, pipelineDefinition));
            if (!outcome.IsSuccess)
            {
                return new PipelineDeploymentResponse
                {
                    IsSuccess = false,
                    ErrorMessage = WithAdapterReconnectHint(
                        CommunicationMethodCall.ScrubSensitive(outcome.Error, pipelineDefinition))
                };
            }

            return new PipelineDeploymentResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                Message = $"Pipeline '{pipelineId}' deployed to adapter '{adapterId}'."
            };
        }
        catch (Exception ex)
        {
            return new PipelineDeploymentResponse
            {
                IsSuccess = false,
                ErrorMessage = WithAdapterReconnectHint(CommunicationMethodCall.ScrubSensitive(ex.Message, pipelineDefinition))
            };
        }
    }

    /// <summary>Execute a pipeline and return the execution ID.</summary>
    [McpServerTool(Name = "execute_pipeline")]
    [McpRisk(McpRiskLevel.High)]
    [Description("Execute a pipeline and return the execution ID. Equivalent to octo-cli ExecutePipeline. " +
                 "A pipeline triggered only by an HTTP route (FromHttpRequest) is refused: it runs for real only " +
                 "through its route; use dry_run_pipeline to test it.")]
    public static async Task<ExecutePipelineResponse> ExecutePipeline(
        McpServer server,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description(CommunicationMethodCall.SensitiveParameterPrefix +
                     "Optional pipeline input (string — JSON, YAML, or plain).")] string? pipelineInput = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(pipelineId))
        {
            return new ExecutePipelineResponse { IsSuccess = false, ErrorMessage = "pipelineId is required." };
        }

        var invalidId = CommunicationMethodCall.InvalidIdError(("pipelineId", pipelineId));
        if (invalidId != null)
        {
            return new ExecutePipelineResponse { IsSuccess = false, ErrorMessage = invalidId };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new ExecutePipelineResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await CommunicationMethodCall.RunAsync(() =>
                new RtPipelineMethodClient(ctx.TenantClient!).ExecuteAsync(pipelineId, pipelineInput, isDryRun: false));
            if (!outcome.IsSuccess)
            {
                return new ExecutePipelineResponse
                {
                    IsSuccess = false, ErrorMessage = CommunicationMethodCall.ScrubSensitive(outcome.Error, pipelineInput)
                };
            }

            var executionId = outcome.Value?.ExecutionId;
            if (string.IsNullOrWhiteSpace(executionId))
            {
                return new ExecutePipelineResponse
                {
                    IsSuccess = false, ErrorMessage = CommunicationMethodCall.NoResultText("Pipeline.Execute-1")
                };
            }

            return new ExecutePipelineResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                ExecutionId = executionId,
                Message = $"Pipeline '{pipelineId}' execution started (id={executionId})."
            };
        }
        catch (Exception ex)
        {
            return new ExecutePipelineResponse
            {
                IsSuccess = false, ErrorMessage = CommunicationMethodCall.ScrubSensitive(ex.Message, pipelineInput)
            };
        }
    }

    /// <summary>
    /// SDK-side catalog of Load node types that honour <c>IPipelineExecutionMode.IsDryRun</c>.
    /// Kept in sync with <c>DryRunHonouredLoadNodes.All</c> in octo-mesh-adapter; the test in
    /// that repo pins the SDK-side catalog membership, so dropping a name here is caught at the
    /// MCP-side test below. Adapter-specific Load nodes (Modbus, IEC, OPC-UA) live in their own
    /// adapter's registry and are NOT listed here.
    /// </summary>
    internal static readonly string[] SdkHonouredLoadNodesCatalog =
    {
        "ApplyChanges@1",
        "ApplyChanges@2",
        "DeployPipeline@1",
        "SendEMail@1",
        "GrafanaProvisionTenant@1",
        "GrafanaDeprovisionTenant@1",
        "SaveStreamDataInArchive@1",
        "SaveTimeRangeStreamDataInArchive@1",
        "SftpUpload@1",
        "ToDiscord@1"
    };

    /// <summary>
    /// M4-B.2 — run an existing pipeline with every dry-run-honouring Load node's
    /// side effect suppressed. Honouring nodes record their would-have-written
    /// payload on the debug stream (read via <c>get_pipeline_debug_points</c> after
    /// the execution completes); non-honouring nodes (adapter-specific Loads that
    /// haven't opted in) run for real, so the agent should compare the deployed
    /// pipeline's Load-node types against <c>SdkHonouredLoadNodes</c> in the
    /// response to identify potential live side effects before authorising.
    /// </summary>
    [McpServerTool(Name = "dry_run_pipeline")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Execute a pipeline in DRY-RUN mode (M4-B.2): every SDK-shipped Load node that has been " +
        "retrofitted suppresses its real sink and records a 'would-have-written' payload on the " +
        "debug stream instead. Returns the execution id and the list of SDK-honoured Load node " +
        "types. The pipeline must be deployed first (use deploy_pipeline). Read the captured " +
        "intents via get_pipeline_debug_points after the execution completes. " +
        "A pipeline triggered only by FromHttpRequest@2 (no FromExecutePipelineCommand trigger) can be " +
        "dry-run: pipelineInput is the request body ($.body), the run carries you as $.principal, and you " +
        "must be allowed to call the route (a token of the adapter's tenant and one of its requiredRoles). " +
        "A pipeline that also has a FromExecutePipelineCommand trigger is dry-run through that trigger " +
        "(pipelineInput is the data root, no route check); FromHttpRequest@1-only pipelines are refused. " +
        "Query parameters and headers are not part of a dry run. " +
        "Risk: Medium — adapter-specific Load nodes (Modbus, IEC, OPC-UA, etc.) that have not " +
        "opted in will still fire their real side effect.")]
    public static async Task<DryRunPipelineResponse> DryRunPipeline(
        McpServer server,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description(CommunicationMethodCall.SensitiveParameterPrefix +
                     "Optional pipeline input (string — JSON, YAML, or plain).")] string? pipelineInput = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(pipelineId))
        {
            return new DryRunPipelineResponse { IsSuccess = false, ErrorMessage = "pipelineId is required." };
        }

        var invalidId = CommunicationMethodCall.InvalidIdError(("pipelineId", pipelineId));
        if (invalidId != null)
        {
            return new DryRunPipelineResponse { IsSuccess = false, ErrorMessage = invalidId };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new DryRunPipelineResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await CommunicationMethodCall.RunAsync(() =>
                new RtPipelineMethodClient(ctx.TenantClient!).ExecuteAsync(pipelineId, pipelineInput, isDryRun: true));
            if (!outcome.IsSuccess)
            {
                return new DryRunPipelineResponse
                {
                    IsSuccess = false,
                    ErrorMessage = WithAdapterReconnectHint(CommunicationMethodCall.ScrubSensitive(outcome.Error, pipelineInput))
                };
            }

            var executionId = outcome.Value?.ExecutionId;
            if (string.IsNullOrWhiteSpace(executionId))
            {
                return new DryRunPipelineResponse
                {
                    IsSuccess = false, ErrorMessage = CommunicationMethodCall.NoResultText("Pipeline.Execute-1")
                };
            }

            return new DryRunPipelineResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                ExecutionId = executionId,
                SdkHonouredLoadNodes = SdkHonouredLoadNodesCatalog,
                Message =
                    $"Pipeline '{pipelineId}' dry-run started (id={executionId}). " +
                    "Use get_pipeline_debug_points to read the captured 'would-have-written' intents " +
                    "once the execution completes."
            };
        }
        catch (Exception ex)
        {
            return new DryRunPipelineResponse
            {
                IsSuccess = false,
                ErrorMessage = WithAdapterReconnectHint(CommunicationMethodCall.ScrubSensitive(ex.Message, pipelineInput))
            };
        }
    }

    /// <summary>
    ///     AB#10015 (finding F7): a CK model import makes the controller relay a tenant update, and the adapter stops,
    ///     drops its hub connection and registers again (seconds locally, about a minute on a cluster). A deploy or a
    ///     dry run in that window fails with "no live SignalR connection" or "did not answer". The text is appended to
    ///     such an error so an agent retries instead of changing the pipeline; the restart itself is unchanged.
    /// </summary>
    internal static string? WithAdapterReconnectHint(string? error)
    {
        if (string.IsNullOrEmpty(error) ||
            (!error.Contains("no live SignalR connection", StringComparison.OrdinalIgnoreCase) &&
             !error.Contains("did not answer", StringComparison.OrdinalIgnoreCase)))
        {
            return error;
        }

        return error + " " + AdapterReconnectHint;
    }

    /// <summary>The hint <see cref="WithAdapterReconnectHint" /> appends.</summary>
    internal const string AdapterReconnectHint =
        "If a CK model was just imported, the adapter may be re-registering (it reconnects for up to about a " +
        "minute): retry in a moment before changing anything. After \"did not answer\" first check the " +
        "pipeline's executions (get_latest_pipeline_execution): the first start may have run.";

    /// <summary>Toggle debug capture on a pipeline.</summary>
    [McpServerTool(Name = "set_pipeline_debug")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Enable or disable debug capture for a pipeline. Re-pushes the adapter configuration so the change " +
        "takes effect immediately when the adapter is online. Equivalent to octo-cli SetPipelineDebug.")]
    public static async Task<SetPipelineDebugResponse> SetPipelineDebug(
        McpServer server,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description("True to enable debug capture, false to disable.")] bool enabled,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(pipelineId))
        {
            return new SetPipelineDebugResponse { IsSuccess = false, ErrorMessage = "pipelineId is required." };
        }

        var invalidId = CommunicationMethodCall.InvalidIdError(("pipelineId", pipelineId));
        if (invalidId != null)
        {
            return new SetPipelineDebugResponse { IsSuccess = false, ErrorMessage = invalidId };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId, withTenantClient: true);
        if (ctx.Error != null)
        {
            return new SetPipelineDebugResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var outcome = await CommunicationMethodCall.RunAsync(() =>
                new RtPipelineMethodClient(ctx.TenantClient!).SetDebuggingAsync(pipelineId, enabled));
            if (!outcome.IsSuccess)
            {
                return new SetPipelineDebugResponse { IsSuccess = false, ErrorMessage = outcome.Error };
            }

            if (outcome.Value == null)
            {
                return new SetPipelineDebugResponse
                {
                    IsSuccess = false, ErrorMessage = CommunicationMethodCall.NoResultText("Pipeline.SetDebugging-1")
                };
            }

            var dto = new SetPipelineDebugResultDto(outcome.Value.Enabled ?? enabled,
                outcome.Value.AppliedToRunningAdapter ?? false);
            return new SetPipelineDebugResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                Result = dto,
                Message = enabled
                    ? $"Debug enabled on pipeline '{pipelineId}' (applied to running adapter: {dto.AppliedToRunningAdapter})."
                    : $"Debug disabled on pipeline '{pipelineId}'."
            };
        }
        catch (Exception ex)
        {
            return new SetPipelineDebugResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Get the persisted debug state of a pipeline.</summary>
    [McpServerTool(Name = "get_pipeline_debug")]
    [Description("Get the persisted debug state of a pipeline. Equivalent to octo-cli GetPipelineDebug.")]
    public static async Task<GetPipelineDebugResponse> GetPipelineDebug(
        McpServer server,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(pipelineId))
        {
            return new GetPipelineDebugResponse { IsSuccess = false, ErrorMessage = "pipelineId is required." };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new GetPipelineDebugResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var state = await ctx.Client!.GetPipelineDebuggingAsync(pipelineId);
            return new GetPipelineDebugResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                State = state
            };
        }
        catch (Exception ex)
        {
            return new GetPipelineDebugResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Get pipeline execution history.</summary>
    [McpServerTool(Name = "get_pipeline_executions")]
    [Description("Return pipeline execution history. Equivalent to octo-cli GetPipelineExecutions.")]
    public static async Task<GetPipelineExecutionsResponse> GetPipelineExecutions(
        McpServer server,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(pipelineId))
        {
            return new GetPipelineExecutionsResponse { IsSuccess = false, ErrorMessage = "pipelineId is required." };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new GetPipelineExecutionsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var executions = (await ctx.Client!.GetPipelineExecutionsAsync(pipelineId)).ToList();
            return new GetPipelineExecutionsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                Executions = executions,
                TotalCount = executions.Count,
                Message = executions.Count == 0
                    ? $"No executions for pipeline '{pipelineId}'."
                    : $"{executions.Count} execution(s) for pipeline '{pipelineId}'."
            };
        }
        catch (Exception ex)
        {
            return new GetPipelineExecutionsResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Get the most recent pipeline execution.</summary>
    [McpServerTool(Name = "get_latest_pipeline_execution")]
    [Description("Return the most recent pipeline execution. Equivalent to octo-cli GetLatestPipelineExecution.")]
    public static async Task<GetLatestPipelineExecutionResponse> GetLatestPipelineExecution(
        McpServer server,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(pipelineId))
        {
            return new GetLatestPipelineExecutionResponse
            {
                IsSuccess = false,
                ErrorMessage = "pipelineId is required."
            };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new GetLatestPipelineExecutionResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var exec = await ctx.Client!.GetLatestPipelineExecutionAsync(pipelineId);
            return new GetLatestPipelineExecutionResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                Execution = exec
            };
        }
        catch (Exception ex)
        {
            return new GetLatestPipelineExecutionResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Get debug points for a specific pipeline execution.</summary>
    [McpServerTool(Name = "get_pipeline_debug_points")]
    [Description(
        "Return debug-point nodes for a specific pipeline execution (raw JSON). Equivalent to octo-cli " +
        "GetPipelineDebugPoints.")]
    public static async Task<GetPipelineDebugPointsResponse> GetPipelineDebugPoints(
        McpServer server,
        [Description("Pipeline runtime ID.")] string pipelineId,
        [Description("Execution ID (GUID) returned by execute_pipeline / get_pipeline_executions.")] Guid executionId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(pipelineId))
        {
            return new GetPipelineDebugPointsResponse
            {
                IsSuccess = false,
                ErrorMessage = "pipelineId is required."
            };
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new GetPipelineDebugPointsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var json = await ctx.Client!.GetPipelineExecutionDebugPointsAsync(pipelineId, executionId);
            return new GetPipelineDebugPointsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                PipelineId = pipelineId,
                ExecutionId = executionId,
                DebugPointsJson = json
            };
        }
        catch (Exception ex)
        {
            return new GetPipelineDebugPointsResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>
    ///     M4-B.1 — validate a pipeline-definition string against the adapter's composite
    ///     JSON Schema BEFORE handing it to <c>deploy_pipeline</c> (which only validates as
    ///     a side effect of deploy). Lets the agent lint a candidate definition without
    ///     leaving a half-deployed pipeline on the adapter if the definition is wrong.
    ///     Pure-read against the adapter's schema endpoint; no mutation.
    /// </summary>
    [McpServerTool(Name = "validate_pipeline_definition")]
    [McpRisk(McpRiskLevel.Low)]
    [Description(
        "Validate a pipeline definition (YAML or JSON) against the target adapter's " +
        "composite pipeline JSON Schema (M4-B.1). Returns the per-error list with JSON " +
        "pointers + node count. Use this BEFORE deploy_pipeline so the agent can iterate " +
        "on the definition without leaving a half-deployed pipeline behind on validation " +
        "failure. Read-only — never touches the adapter's deployed state. A definition above the size limits " +
        "(1,000,000 characters, 2,000 nodes, node lists nested 32 levels, 99 nested mappings and sequences and " +
        "200,000 YAML nodes after aliases) is refused with ErrorCode PIPELINE_DEFINITION_LIMIT_EXCEEDED instead of " +
        "being evaluated. Errors holds at most " +
        "50 entries; TotalErrorCount has the full count and ErrorsTruncated is true when entries were left out. " +
        "Warnings (never errors, the definition stays valid) name GetRtEntitiesByType@1 and GetQueryById@1 nodes " +
        "without take, with a negative take or with a take above 1000 (code RUNTIME_READ_WITHOUT_TAKE): the mesh " +
        "adapter's read cap may cut or refuse them; give them a take of at most 1000 and page with skip.")]
    public static async Task<ValidatePipelineDefinitionResponse> ValidatePipelineDefinition(
        McpServer server,
        [Description("Adapter runtime ID whose pipeline schema the definition is validated against.")]
        string adapterId,
        [Description("Pipeline definition (YAML or JSON) as a string. The tool auto-detects format from the leading non-whitespace character.")]
        string pipelineDefinition,
        [Description("Tenant to operate on. Falls back to URL route.")]
        string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(adapterId))
        {
            return new ValidatePipelineDefinitionResponse
            {
                IsSuccess = false, ErrorMessage = "adapterId is required."
            };
        }
        if (string.IsNullOrWhiteSpace(pipelineDefinition))
        {
            return new ValidatePipelineDefinitionResponse
            {
                IsSuccess = false, ErrorMessage = "pipelineDefinition is required."
            };
        }

        // Limits first (bounded memory and time per call): an oversized text or a YAML alias bomb is refused before
        // any parsing that would expand it, and before the schema is even fetched.
        if (PipelineDefinitionLimits.CheckText(pipelineDefinition) is { } textRefusal)
        {
            return RefusedByLimit(null, adapterId, textRefusal);
        }

        var ctx = await CommunicationClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new ValidatePipelineDefinitionResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        // 1. Pull the adapter's composite JSON Schema (same one deploy_pipeline validates against).
        string schemaJson;
        try
        {
            schemaJson = await ctx.Client!.GetPipelineSchemaAsync(adapterId);
        }
        catch (Exception ex)
        {
            return new ValidatePipelineDefinitionResponse
            {
                IsSuccess = false,
                TenantId = ctx.TenantId,
                AdapterId = adapterId,
                ErrorMessage = $"Failed to fetch pipeline schema for adapter {adapterId}: {ex.Message}",
            };
        }

        // 2. Parse the definition (auto-detect YAML vs JSON by leading non-whitespace char —
        //    `{` or `[` → JSON; anything else → YAML).
        JsonNode? definitionNode;
        try
        {
            // Shared with the Communication Controller's deploy-time PipelineSchemaValidator so a
            // definition gets the same verdict from either surface. Auto-detects YAML vs JSON and
            // preserves scalar types — the MCP-local conversion used to stringify every scalar,
            // failing the schema's number / integer / boolean types (AB#5240).
            definitionNode = YamlToJsonConverter.ToJsonNodeAutoDetect(pipelineDefinition);
        }
        catch (Exception ex)
        {
            return new ValidatePipelineDefinitionResponse
            {
                IsSuccess = true, // tool call itself succeeded; the definition just doesn't parse
                IsValid = false,
                TenantId = ctx.TenantId,
                AdapterId = adapterId,
                Message = "Definition does not parse as YAML or JSON — see Errors for the first parse failure.",
                Errors = { new ValidatePipelineDefinitionError { Path = "$", Message = ex.Message } },
            };
        }
        if (definitionNode is null)
        {
            return new ValidatePipelineDefinitionResponse
            {
                IsSuccess = true,
                IsValid = false,
                TenantId = ctx.TenantId,
                AdapterId = adapterId,
                Message = "Definition parsed to a null root — empty or whitespace-only input.",
                Errors = { new ValidatePipelineDefinitionError { Path = "$", Message = "empty definition" } },
            };
        }

        if (PipelineDefinitionLimits.CheckNodes(definitionNode) is { } nodeRefusal)
        {
            return RefusedByLimit(ctx.TenantId, adapterId, nodeRefusal);
        }

        // 3. JSON-Schema-validate the parsed definition.
        PipelineSchemaCompiler.CompiledPipelineSchema compiled;
        try
        {
            // AB#9015: never JsonSchema.FromText(schemaJson) with the default options - that registers the
            // schema in the process-wide SchemaRegistry.Global and leaks it on every call. The compiler also
            // rewrites the node unions into a dispatch on the node type, so nested control nodes cost linear time.
            compiled = PipelineSchemaCompiler.Compile(schemaJson);
        }
        catch (Exception ex)
        {
            return new ValidatePipelineDefinitionResponse
            {
                IsSuccess = false,
                TenantId = ctx.TenantId,
                AdapterId = adapterId,
                ErrorMessage =
                    $"The adapter's pipeline schema did not parse as a JSON Schema document: {ex.Message}. " +
                    "This is an adapter-side bug (the schema endpoint returned an invalid JSON Schema), not a " +
                    "problem with the supplied pipelineDefinition.",
            };
        }

        // JsonSchema.Net's Evaluate expects a JsonElement, not a JsonNode — round-trip via
        // JsonDocument so the schema evaluator sees the same representation it's built on. The YAML converter
        // allows deeper nesting than JsonDocument's default of 64, so the parse takes the converter's depth.
        var (_, nestingDepth) = PipelineDefinitionLimits.MeasureNodes(definitionNode,
            PipelineDefinitionLimits.MaxPipelineNodes, PipelineDefinitionLimits.MaxNestingDepth);
        PipelineSchemaEvaluator.Outcome outcome;
        try
        {
            using var definitionDoc = JsonDocument.Parse(definitionNode.ToJsonString(),
                new JsonDocumentOptions { MaxDepth = 512 });
            outcome = await PipelineSchemaEvaluator.EvaluateAsync(compiled, definitionDoc.RootElement, nestingDepth);
        }
        catch (Exception ex) when (ex is JsonException or InsufficientExecutionStackException)
        {
            return RefusedByLimit(ctx.TenantId, adapterId,
                $"The definition nests too deeply to be evaluated: {ex.Message}");
        }

        if (outcome.ErrorCode == PipelineDefinitionLimits.RefusedCode)
        {
            return RefusedByLimit(ctx.TenantId, adapterId, outcome.RefusalMessage!);
        }

        if (outcome.ErrorCode != null)
        {
            return new ValidatePipelineDefinitionResponse
            {
                IsSuccess = false,
                TenantId = ctx.TenantId,
                AdapterId = adapterId,
                ErrorCode = outcome.ErrorCode,
                ErrorMessage = outcome.ErrorCode == PipelineSchemaEvaluator.BusyCode
                    ? "The MCP server is validating other pipeline definitions right now; try again in a moment."
                    : $"The schema evaluation did not finish within {PipelineSchemaEvaluator.Budget.TotalSeconds:0} " +
                      "seconds and was abandoned. Split the pipeline or reduce its nesting.",
            };
        }

        // AB#9731: the returned list is capped, so an invalid draft with many findings cannot flood the caller's context;
        // the total count and the truncated flag tell the caller that more exist.
        var totalErrors = outcome.Findings.Count;
        var errors = outcome.Findings.Take(MaxReturnedValidationErrors).Select(f => new ValidatePipelineDefinitionError
        {
            Path = f.Path, SchemaPath = f.SchemaPath, Keyword = f.Keyword, Message = f.Message,
        }).ToList();
        var truncated = totalErrors > errors.Count;
        // 4. Node-count sanity (AB#9023): every node of the definition - triggers, transformations and the node lists
        //    nested in control nodes (ForEach, If, Switch cases, Group, ...) - not only a root nodes[] array.
        var nodeCount = CountPipelineNodes(definitionNode);
        // 5. AB#8911: warnings, never errors - runtime-read nodes without take (or above the page size) that the mesh
        //    adapter's read cap may cut or refuse. The definition stays valid and still deploys.
        var warnings = RuntimeReadTakeWarnings.Find(definitionNode);

        return new ValidatePipelineDefinitionResponse
        {
            IsSuccess = true,
            TenantId = ctx.TenantId,
            AdapterId = adapterId,
            IsValid = outcome.IsValid,
            NodeCount = nodeCount,
            Errors = errors,
            Warnings = warnings.Take(MaxReturnedValidationErrors).ToList(),
            TotalErrorCount = totalErrors,
            ErrorsTruncated = truncated,
            Message = outcome.IsValid
                ? warnings.Count == 0
                    ? $"Definition is valid against the adapter's composite schema ({nodeCount} node(s))."
                    : $"Definition is valid against the adapter's composite schema ({nodeCount} node(s)); " +
                      $"{warnings.Count} warning(s), see Warnings."
                : truncated
                    ? $"Definition has {totalErrors} schema error(s); Errors lists the first {errors.Count} " +
                      "(ErrorsTruncated). Fix those and validate again."
                    : $"Definition has {totalErrors} schema error(s); see Errors for details.",
        };
    }

    /// <summary>
    ///     Most schema errors <c>validate_pipeline_definition</c> returns (AB#9731); the rest is counted in
    ///     <see cref="ValidatePipelineDefinitionResponse.TotalErrorCount" /> and flagged with
    ///     <see cref="ValidatePipelineDefinitionResponse.ErrorsTruncated" />.
    /// </summary>
    internal const int MaxReturnedValidationErrors = 50;

    private static ValidatePipelineDefinitionResponse RefusedByLimit(string? tenantId, string adapterId,
        string message) =>
        new()
        {
            IsSuccess = true, // the tool call itself succeeded; the definition is refused, not evaluated
            IsValid = false,
            TotalErrorCount = 1,
            TenantId = tenantId,
            AdapterId = adapterId,
            ErrorCode = PipelineDefinitionLimits.RefusedCode,
            Message = "Definition refused before validation: " + message,
            Errors = { new ValidatePipelineDefinitionError { Path = "$", Keyword = "limit", Message = message } },
        };

    /// <summary>
    ///     Counts the nodes of a pipeline definition (AB#9023). The walk follows the node containers of the pipeline SDK
    ///     only, never arbitrary node properties (a node's data may hold an array named like a container): the root
    ///     <c>triggers</c>, <c>transformations</c> and the legacy <c>nodes</c> list, and inside a node its
    ///     <c>transformations</c> (ForEach, For, If, Group, Buffer, ObjectIterator, ...), the <c>cases[].transformations</c>
    ///     and the <c>default</c> list of a Switch.
    /// </summary>
    internal static int CountPipelineNodes(JsonNode? definition)
    {
        if (definition is not JsonObject root)
        {
            return 0;
        }

        return CountNodeList(Property(root, "triggers")) + CountNodeList(Property(root, "transformations")) +
               CountNodeList(Property(root, "nodes"));
    }

    private static int CountNodeList(JsonNode? list)
    {
        if (list is not JsonArray array)
        {
            return 0;
        }

        var count = 0;
        foreach (var item in array)
        {
            if (item is not JsonObject node)
            {
                continue;
            }

            count++;
            count += CountNodeList(Property(node, "transformations"));
            if (Property(node, "cases") is JsonArray cases)
            {
                foreach (var switchCase in cases.OfType<JsonObject>())
                {
                    count += CountNodeList(Property(switchCase, "transformations"));
                }

                count += CountNodeList(Property(node, "default"));
            }
        }

        return count;
    }

    private static JsonNode? Property(JsonObject obj, string name) =>
        obj.FirstOrDefault(p => string.Equals(p.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
}
