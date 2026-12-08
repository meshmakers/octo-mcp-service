using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;

namespace Meshmakers.Octo.Backend.McpServices.Models;

/// <summary>Common envelope for communication-controller tool responses.</summary>
public class CommunicationResponse
{
    /// <summary>True when the underlying service call succeeded.</summary>
    public bool IsSuccess { get; set; }

    /// <summary>Error message when <see cref="IsSuccess"/> is false.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Optional human-readable status message.</summary>
    public string? Message { get; set; }

    /// <summary>Tenant the operation was executed against.</summary>
    public string? TenantId { get; set; }
}

/// <summary>Response for enable_communication / disable_communication.</summary>
public class CommunicationLifecycleResponse : CommunicationResponse
{
    /// <summary>Tenant whose communication controller was toggled.</summary>
    public string? TargetTenantId { get; set; }
}

/// <summary>Response for get_adapters.</summary>
public class GetAdaptersResponse : CommunicationResponse
{
    /// <summary>Adapters configured for the tenant.</summary>
    public List<AdapterSummaryDto> Adapters { get; set; } = [];

    /// <summary>Total number of adapters.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Response for get_adapter.</summary>
public class GetAdapterResponse : CommunicationResponse
{
    /// <summary>Full adapter configuration.</summary>
    public AdapterConfigurationDto? Adapter { get; set; }

    /// <summary>Adapter runtime ID that was queried.</summary>
    public string? AdapterId { get; set; }

    /// <summary>
    ///     Typed CPU/memory settings and the last deployment warning (AB#7429). <c>null</c> when the tenant's
    ///     System.Communication model is older than 4.10.0.
    /// </summary>
    public WorkloadResourcesInfo? Resources { get; set; }
}

/// <summary>
///     Typed sizing of an adapter or application (System.Communication 4.10.0). A <c>null</c> value is not set: the
///     chart default applies.
/// </summary>
public class WorkloadResourcesInfo
{
    /// <summary>CPU request, a Kubernetes quantity such as <c>250m</c>.</summary>
    public string? CpuRequest { get; set; }

    /// <summary>CPU limit, a Kubernetes quantity such as <c>1</c>.</summary>
    public string? CpuLimit { get; set; }

    /// <summary>Memory request, a Kubernetes quantity such as <c>512Mi</c>.</summary>
    public string? MemoryRequest { get; set; }

    /// <summary>Memory limit, a Kubernetes quantity such as <c>1Gi</c>.</summary>
    public string? MemoryLimit { get; set; }

    /// <summary>
    ///     Warning of the last deploy, e.g. that a typed value is overridden by an explicit Helm value; <c>null</c>
    ///     when there is none.
    /// </summary>
    public string? LastDeploymentWarning { get; set; }
}

/// <summary>Response for get_workload_resources / update_workload_resources.</summary>
public class WorkloadResourcesResponse : CommunicationResponse
{
    /// <summary>Runtime ID of the adapter or application.</summary>
    public string? WorkloadId { get; set; }

    /// <summary>Name of the workload.</summary>
    public string? WorkloadName { get; set; }

    /// <summary><c>Adapter</c> or <c>Application</c>.</summary>
    public string? WorkloadKind { get; set; }

    /// <summary>Current sizing (after the write for update_workload_resources).</summary>
    public WorkloadResourcesInfo? Resources { get; set; }
}

/// <summary>Response for get_adapter_nodes.</summary>
public class GetAdapterNodesResponse : CommunicationResponse
{
    /// <summary>Aggregated node descriptors from connected adapters (raw JSON).</summary>
    public string? NodesJson { get; set; }
}

/// <summary>Response for get_pipeline_schema.</summary>
public class GetPipelineSchemaResponse : CommunicationResponse
{
    /// <summary>Adapter runtime ID the schema applies to.</summary>
    public string? AdapterId { get; set; }

    /// <summary>Composite pipeline JSON Schema (raw JSON string).</summary>
    public string? SchemaJson { get; set; }
}

/// <summary>Response for get_pipeline_status / deploy_pipeline.</summary>
public class PipelineDeploymentResponse : CommunicationResponse
{
    /// <summary>Pipeline runtime ID.</summary>
    public string? PipelineId { get; set; }

    /// <summary>Deployment result payload.</summary>
    public DeploymentResultDto? DeploymentResult { get; set; }
}

/// <summary>Response for execute_pipeline.</summary>
public class ExecutePipelineResponse : CommunicationResponse
{
    /// <summary>Pipeline runtime ID.</summary>
    public string? PipelineId { get; set; }

    /// <summary>ID of the started execution.</summary>
    public string? ExecutionId { get; set; }
}

/// <summary>
/// Response for dry_run_pipeline (M4-B.2). Carries the execution id and the
/// SDK-side catalog of Load nodes that DO honour the dry-run flag so the agent
/// can compare against the debug stream and reason about which side effects
/// (if any) might have fired despite the dry-run setting.
/// </summary>
public class DryRunPipelineResponse : CommunicationResponse
{
    /// <summary>Pipeline runtime ID.</summary>
    public string? PipelineId { get; set; }

    /// <summary>ID of the started dry-run execution.</summary>
    public string? ExecutionId { get; set; }

    /// <summary>
    /// NodeName@Version keys of every SDK-shipped Load node that honours
    /// <c>IPipelineExecutionMode.IsDryRun</c>. The agent compares this set against
    /// the actual Load nodes in the pipeline definition (read via
    /// <c>get_pipeline_schema</c>) to populate the converse —
    /// <c>LoadNodesNotHonouringDryRun</c> — locally. Adapter-specific Load nodes
    /// (Modbus, IEC, OPC-UA, etc.) opt in via their own catalog and are NOT
    /// listed here.
    /// </summary>
    public string[]? SdkHonouredLoadNodes { get; set; }
}

/// <summary>Response for set_pipeline_debug.</summary>
public class SetPipelineDebugResponse : CommunicationResponse
{
    /// <summary>Pipeline runtime ID.</summary>
    public string? PipelineId { get; set; }

    /// <summary>Resulting debug state from the server.</summary>
    public SetPipelineDebugResultDto? Result { get; set; }
}

/// <summary>Response for get_pipeline_debug.</summary>
public class GetPipelineDebugResponse : CommunicationResponse
{
    /// <summary>Pipeline runtime ID.</summary>
    public string? PipelineId { get; set; }

    /// <summary>Persisted debug state.</summary>
    public PipelineDebugStateDto? State { get; set; }
}

/// <summary>Response for get_pipeline_executions.</summary>
public class GetPipelineExecutionsResponse : CommunicationResponse
{
    /// <summary>Pipeline runtime ID.</summary>
    public string? PipelineId { get; set; }

    /// <summary>Execution history.</summary>
    public List<PipelineExecutionDataDto> Executions { get; set; } = [];

    /// <summary>Total number of executions.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Response for get_latest_pipeline_execution.</summary>
public class GetLatestPipelineExecutionResponse : CommunicationResponse
{
    /// <summary>Pipeline runtime ID.</summary>
    public string? PipelineId { get; set; }

    /// <summary>Latest execution payload.</summary>
    public PipelineExecutionDataDto? Execution { get; set; }
}

/// <summary>Response for get_pipeline_debug_points.</summary>
public class GetPipelineDebugPointsResponse : CommunicationResponse
{
    /// <summary>Pipeline runtime ID.</summary>
    public string? PipelineId { get; set; }

    /// <summary>Execution ID that was queried.</summary>
    public Guid ExecutionId { get; set; }

    /// <summary>Raw JSON of debug point nodes for the execution.</summary>
    public string? DebugPointsJson { get; set; }
}

/// <summary>Generic response when a single named resource is acted on (triggers, data flows, workloads).</summary>
public class CommunicationActionResponse : CommunicationResponse
{
    /// <summary>Runtime ID of the resource that was acted on.</summary>
    public string? ResourceId { get; set; }
}

/// <summary>Response for get_deployment_sites.</summary>
public class GetDeploymentSitesResponse : CommunicationResponse
{
    /// <summary>DeploymentSites configured for the tenant.</summary>
    public List<DeploymentSiteSummaryDto> DeploymentSites { get; set; } = [];

    /// <summary>Total number of deploymentSites.</summary>
    public int TotalCount { get; set; }
}

/// <summary>
///     Response for <c>get_adapter_pool_queue</c> (AB#4924 §10).
/// </summary>
/// <remarks>
///     🔴 <b>There is no global queue position in here, and adding one would be a lie.</b> The deploymentSite
///     serves borrowing tenants round-robin, so each entry reports its position inside its own
///     tenant plus the number of tenants ahead in the rotation — see
///     <see cref="AdapterPoolQueueEntryDto" />. Summarising the pair into one number for the AI's
///     convenience would describe an order the deploymentSite does not run in.
/// </remarks>
public class GetAdapterPoolQueueResponse : CommunicationResponse
{
    /// <summary>The adapter pool that was queried (its runtime object ID in the lending tenant).</summary>
    public string? AdapterPoolId { get; set; }

    /// <summary>Entries waiting for a lease plus the entries the deploymentSite currently has leased out.</summary>
    public List<AdapterPoolQueueEntryDto> Entries { get; set; } = [];

    /// <summary>How many entries are still waiting.</summary>
    public int WaitingCount { get; set; }

    /// <summary>How many entries already hold a lease. Those cannot be cancelled through the queue verb.</summary>
    public int LeasedCount { get; set; }
}

/// <summary>Response for <c>cancel_queued_execution</c> (AB#4924 §10).</summary>
public class CancelQueuedExecutionResponse : CommunicationResponse
{
    /// <summary>The adapter pool whose queue was addressed.</summary>
    public string? AdapterPoolId { get; set; }

    /// <summary>The execution the caller asked to cancel.</summary>
    public string? ExecutionId { get; set; }

    /// <summary>
    ///     What the server did. <c>AlreadyLeased</c> means nothing was cancelled because the
    ///     execution is already running on a pool member — stopping it is a different operation.
    /// </summary>
    public AdapterPoolQueueCancellationOutcome Outcome { get; set; }

    /// <summary>
    ///     Whether the entry really was cancelled. False for both <c>AlreadyLeased</c> and
    ///     <c>NotFound</c>, which are reported with <see cref="CommunicationResponse.IsSuccess" />
    ///     true — the call worked, it just did not cancel anything.
    /// </summary>
    public bool WasCancelled { get; set; }
}

/// <summary>Response for get_data_flow_status.</summary>
public class GetDataFlowStatusResponse : CommunicationResponse
{
    /// <summary>Data flow runtime ID.</summary>
    public string? DataFlowId { get; set; }

    /// <summary>Aggregated execution status payload.</summary>
    public DataFlowStatusDto? Status { get; set; }
}

/// <summary>Response for get_workloads_by_chart.</summary>
public class GetWorkloadsByChartResponse : CommunicationResponse
{
    /// <summary>Chart name that was queried.</summary>
    public string? ChartName { get; set; }

    /// <summary>Workloads referencing that chart.</summary>
    public List<WorkloadSummaryDto> Workloads { get; set; } = [];

    /// <summary>Total number of workloads.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Response for move_pipelines.</summary>
public class MovePipelinesResponse : CommunicationResponse
{
    /// <summary>Target adapter the pipelines were moved to.</summary>
    public string? TargetAdapterId { get; set; }

    /// <summary>Per-pipeline outcome list from the bulk move.</summary>
    public MovePipelinesToAdapterResponseDto? Result { get; set; }

    /// <summary>How many of the requested moves succeeded.</summary>
    public int SuccessCount { get; set; }

    /// <summary>How many failed (atomic per-pipeline, batch does not abort).</summary>
    public int FailureCount { get; set; }
}

/// <summary>
///     Response for <c>validate_pipeline_definition</c> (M4-B.1). Distinguishes "tool
///     call succeeded but the definition has schema errors" (<see cref="IsValid"/>=false,
///     <see cref="CommunicationResponse.IsSuccess"/>=true, <see cref="Errors"/> populated) from
///     "tool call itself failed" (<see cref="CommunicationResponse.IsSuccess"/>=false).
/// </summary>
public class ValidatePipelineDefinitionResponse : CommunicationResponse
{
    /// <summary>
    ///     Machine-readable reason when the definition was refused or not evaluated:
    ///     <c>PIPELINE_DEFINITION_LIMIT_EXCEEDED</c> (a size, node-count or nesting limit; <see cref="IsValid" /> is
    ///     false and <see cref="Errors" /> names the limit), <c>PIPELINE_VALIDATION_BUSY</c> or
    ///     <c>PIPELINE_VALIDATION_BUDGET_EXCEEDED</c> (<see cref="CommunicationResponse.IsSuccess" /> is false).
    ///     Null otherwise.
    /// </summary>
    public string? ErrorCode { get; set; }

    /// <summary>Adapter runtime ID the schema validation ran against.</summary>
    public string? AdapterId { get; set; }

    /// <summary>
    ///     Whether the pipeline definition satisfies the adapter's composite JSON Schema.
    ///     Distinct from <see cref="CommunicationResponse.IsSuccess"/> — a successful tool call
    ///     can still report an invalid definition with errors.
    /// </summary>
    public bool IsValid { get; set; }

    /// <summary>
    ///     Number of nodes in the definition: every entry of a <c>triggers</c>, <c>transformations</c> or <c>nodes</c>
    ///     list, nested node lists of control nodes included (AB#9023).
    ///     Sanity gauge — an empty pipeline can pass schema but is rarely intended.
    /// </summary>
    public int NodeCount { get; set; }

    /// <summary>
    ///     Per-error list, at most 50 entries (AB#9731); see <see cref="TotalErrorCount" /> and
    ///     <see cref="ErrorsTruncated" />. Empty when <see cref="IsValid"/> is true.
    /// </summary>
    public List<ValidatePipelineDefinitionError> Errors { get; set; } = new();

    /// <summary>Number of errors the validation found, also those left out of <see cref="Errors" />.</summary>
    public int TotalErrorCount { get; set; }

    /// <summary>True when <see cref="Errors" /> holds fewer entries than <see cref="TotalErrorCount" /> (AB#9731).</summary>
    public bool ErrorsTruncated { get; set; }

    /// <summary>
    ///     AB#8911: warnings that do not make the definition invalid (at most 50), e.g. <c>RUNTIME_READ_WITHOUT_TAKE</c>
    ///     for a <c>GetRtEntitiesByType@1</c>, <c>GetRtEntitiesByWellKnownName@1</c> or <c>GetQueryById@1</c> without
    ///     <c>take</c> or with a take above 1000, whose result the mesh adapter's read cap may cut or refuse.
    /// </summary>
    public List<PipelineDefinitionWarning> Warnings { get; set; } = new();
}

/// <summary>One validation error from <c>validate_pipeline_definition</c>.</summary>
public class ValidatePipelineDefinitionError
{
    /// <summary>JSON pointer into the pipeline definition where the error occurred.</summary>
    public required string Path { get; set; }

    /// <summary>JSON pointer into the schema document that triggered the error.</summary>
    public string? SchemaPath { get; set; }

    /// <summary>Schema keyword that fired (e.g. <c>required</c>, <c>type</c>, <c>enum</c>).</summary>
    public string? Keyword { get; set; }

    /// <summary>Human-readable error message from the schema evaluator.</summary>
    public required string Message { get; set; }
}
