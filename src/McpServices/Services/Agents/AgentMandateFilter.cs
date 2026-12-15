using System.Text.Json;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Services.Infrastructure.Services;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     The policy enforcement point of AB#9729: a <c>tools/call</c> request filter in front of every tool of this server
///     (static, dynamic and future ones alike). It runs <see cref="AgentMandateGuard" /> for the validated request
///     principal; a refusal returns an error result with the code and reason and the tool never runs. Callers that are
///     no agent go straight to the tool. Every decision about an agent caller is logged (the agent and its client from
///     <c>client_id</c> or <c>act</c>, the presenting client, the run, tenant, tool, outcome, code; refusals at Warning; no
///     token content, no arguments).
///     <para>
///     AB#8480: a run token's ProposeRequired becomes a stored proposal, and a confirm token (<c>octo_proposal</c>) runs
///     only its pinned call (<see cref="AgentProposalFlow" />).
///     </para>
/// </summary>
internal static class AgentMandateFilter
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };

    /// <summary>The filter, registered by <c>McpServerSetup.WithOctoCapabilities</c>.</summary>
    public static McpRequestHandler<CallToolRequestParams, CallToolResult> Filter(
        McpRequestHandler<CallToolRequestParams, CallToolResult> next) =>
        async (context, cancellationToken) =>
        {
            var toolName = context.Params?.Name ?? string.Empty;
            var services = context.Server.Services;
            var caller = McpCallerPrincipal.FromServer(context.Server);
            var risk = RiskOf(services, toolName);
            var flow = services?.GetService<AgentProposalFlow>();
            IReadOnlyDictionary<string, JsonElement>? arguments = context.Params?.Arguments is { } args
                ? new Dictionary<string, JsonElement>(args)
                : null;

            // AB#10273: the arguments go into the check, so a grant's ArgumentConstraints (and the entity it pins) are
            // judged at call time and, for a confirm token, again at confirm on the pinned call's arguments.
            Task<AgentMandateDecision> CheckMandateAsync() => AgentMandateGuard.CheckAsync(caller, toolName, risk,
                tenantId => FindTenantRepositoryAsync(services, tenantId), () => CkCache(services), arguments,
                AgentRuntimeModelCheck.ReaderFor(services));

            // AB#8480: a confirm token runs only the pinned call of its proposal; the hash of the call is compared before
            // the mandate (AgentProposalFlow.ExecutePinnedAsync).
            if (caller?.ProposalBinding != null || caller?.ProposalClaimCount > 0)
            {
                if (flow == null || caller.BindingClaimsInvalid)
                {
                    var refused = AgentMandateDecision.Refuse(AgentMandateGuard.InvalidActor,
                        "The confirm token cannot be judged (octo_proposal repeated or with octo_run, or no proposal " +
                        "flow); the call is refused (fail closed).");
                    Log(services, caller, toolName, refused);
                    return Refusal(toolName, refused);
                }

                var pinned = await flow.ExecutePinnedAsync(caller, toolName, arguments, async () =>
                    {
                        var mandate = await CheckMandateAsync();
                        Log(services, caller, toolName, mandate);
                        return mandate;
                    }, ProposalBeforeValues.For(context.Server), () => next(context, cancellationToken).AsTask(),
                    cancellationToken, UploadReaderFor(context.Server));
                LogPinned(services, caller, toolName, pinned);
                return pinned;
            }

            var decision = await CheckMandateAsync();

            if (decision.AgentName != null || !decision.Allowed)
            {
                Log(services, caller, toolName, decision);
            }

            if (decision.Allowed)
            {
                return await next(context, cancellationToken);
            }

            // AB#8480: an interactive run (octo_run) records a Propose-mode write as a proposal instead of a refusal.
            if (decision.Code == AgentMandateGuard.ProposeRequired && flow != null && caller is { RunId: not null })
            {
                // A proposal that deploys or imports pipelines is recorded only when every definition passes the
                // adapter's pipeline schema, so an invalid definition never reaches a card (fail closed).
                var validator = services?.GetService<IAgentPipelineValidator>() ?? new AgentPipelineValidator();
                var schemaRefusal = await AgentPipelineSchemaCheck.FindRefusalAsync(toolName, arguments,
                    AgentRuntimeModelCheck.ReaderFor(services),
                    (adapterId, definition) => validator.ValidateAsync(context.Server, adapterId, definition));
                if (schemaRefusal != null)
                {
                    var refused = AgentMandateDecision.Refuse(AgentPipelineSchemaCheck.PipelineDefinitionInvalid,
                        schemaRefusal, decision.AgentName) with { AgentClientId = decision.AgentClientId };
                    Log(services, caller, toolName, refused);
                    return Refusal(toolName, refused);
                }

                return await flow.ProposeAsync(caller, toolName, risk, arguments, decision,
                    ProposalBeforeValues.For(context.Server), SecretParametersOfTool(context.Server, toolName),
                    ProposalBeforeValues.SecretPathsFor(context.Server), cancellationToken,
                    UploadReaderFor(context.Server));
            }

            return Refusal(toolName, decision);
        };

    /// <summary>
    ///     AB#10273: reads an upload as the calling principal may see it (the same owner check as the consuming tools) and
    ///     hashes its bytes, so a proposal binds the file and the confirm sees whether it is gone, expired or changed.
    /// </summary>
    internal static ProposalUploadReader UploadReaderFor(McpServer server) => async transferId =>
    {
        var store = server.Services?.GetService<IFileTransferStore>();
        var upload = store?.GetUpload(transferId, McpSessionContext.GetFileTransferOwner(server));
        if (upload == null || !File.Exists(upload.FilePath))
        {
            return null;
        }

        await using var stream = File.OpenRead(upload.FilePath);
        var hash = Convert.ToHexStringLower(await System.Security.Cryptography.SHA256.HashDataAsync(stream));
        return new ProposalUpload(hash, new DateTimeOffset(DateTime.SpecifyKind(upload.ExpiresAtUtc, DateTimeKind.Utc)));
    };

    /// <summary>
    ///     the <c>tools/list</c> filter, registered by <c>McpServerSetup.WithOctoCapabilities</c>. An agent
    ///     sees only the tools its mandate grants (<see cref="AgentMandateGuard.VisibleToolsAsync" />); a caller that is no
    ///     agent sees the list unchanged. When the mandate cannot be judged the agent sees no tool (fail closed). Hiding is
    ///     visibility only - <see cref="Filter" /> still judges every <c>tools/call</c>, also of a tool that is not listed.
    /// </summary>
    public static McpRequestHandler<ListToolsRequestParams, ListToolsResult> ListToolsFilter(
        McpRequestHandler<ListToolsRequestParams, ListToolsResult> next) =>
        async (context, cancellationToken) =>
        {
            var result = await next(context, cancellationToken);
            var services = context.Server.Services;
            var caller = McpCallerPrincipal.FromServer(context.Server);
            var visible = await AgentMandateGuard.VisibleToolsAsync(caller,
                result.Tools.Select(t => (t.Name, RiskOf(services, t.Name))),
                tenantId => FindTenantRepositoryAsync(services, tenantId), () => CkCache(services));
            if (visible == null)
            {
                return result;
            }

            var total = result.Tools.Count;
            result.Tools = result.Tools.Where(t => visible.Contains(t.Name)).ToList();
            services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(AgentMandateFilter).FullName!).LogInformation(
                "Agent tool list: {Listed} of {Total} tools listed for the agent caller (client {ClientId}, run {RunId}, tenant {TenantId})",
                result.Tools.Count, total, RtLoggableCaller.ClientName(caller?.ClientId), caller?.RunId, caller?.TenantId);
            return result;
        };

    /// <summary>
    ///     The name under which a <c>resources/read</c> is judged. No mandate grants resources: an agent's client and every
    ///     token with the agent scope are refused, whatever the mandate grants (AB#9729). The resources read tenant data
    ///     (knowledge pages, CK schema) with the caller's roles; an agent reads knowledge through the tools its mandate
    ///     grants (<c>knowledge_get</c>, ...), so the kill switch and the grants hold for every read.
    /// </summary>
    internal const string ReadResourceName = "resources/read";

    /// <summary>The <c>resources/read</c> filter, registered by <c>McpServerSetup.WithOctoCapabilities</c>.</summary>
    public static McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> ReadResourceFilter(
        McpRequestHandler<ReadResourceRequestParams, ReadResourceResult> next) =>
        async (context, cancellationToken) =>
        {
            var services = context.Server.Services;
            var caller = McpCallerPrincipal.FromServer(context.Server);

            var decision = await JudgeResourceReadAsync(caller,
                tenantId => FindTenantRepositoryAsync(services, tenantId), () => CkCache(services));
            if (!decision.Allowed)
            {
                Log(services, caller, ReadResourceName, decision);
                throw new McpProtocolException($"{decision.Code}: {decision.Message}", McpErrorCode.InvalidRequest);
            }

            return await next(context, cancellationToken);
        };

    /// <summary>
    ///     Judges a <c>resources/read</c>: refused for every caller the mandate check knows as an agent (enabled or not)
    ///     and for every refusal of the check itself (agent scope on a non-agent, fail closed); others pass.
    /// </summary>
    internal static async Task<AgentMandateDecision> JudgeResourceReadAsync(McpCallerPrincipal? caller,
        Func<string, Task<ITenantRepository>> tenantRepository, Func<ICkCacheService> ckCache)
    {
        var decision = await AgentMandateGuard.CheckAsync(caller, ReadResourceName, McpRiskLevel.High, tenantRepository,
            ckCache);
        // A refusal before the grants are judged (AgentDisabled, AgentScopeMissing, NotAnAgent, MandateUnavailable) keeps
        // its code; past that point no grant can admit a resource read.
        if (!decision.Allowed && decision.Code is not (AgentMandateGuard.ToolNotGranted or AgentMandateGuard.RiskAboveCeiling))
        {
            return decision;
        }

        return decision.AgentName == null
            ? decision
            : AgentMandateDecision.Refuse(AgentMandateGuard.ForbiddenForAgents,
                $"Agent '{decision.AgentName}' reads no MCP resources; it reads knowledge through the tools its mandate " +
                "grants. The read is refused.", decision.AgentName);
    }

    /// <summary>
    ///     AB#11102: the prompts that read tenant data, each with the tool whose content it returns. A <c>prompts/get</c> of
    ///     such a prompt is judged as a <c>tools/call</c> of that tool (kill switch, grants, ArgumentConstraints), so an
    ///     agent reads knowledge only through what its mandate grants. A prompt not listed here reads no tenant data.
    /// </summary>
    internal static readonly IReadOnlyDictionary<string, string> DataPromptTools = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [Tools.KnowledgeContextTools.PromptName] = Tools.KnowledgeContextTools.ToolName
    };

    /// <summary>The <c>prompts/get</c> filter, registered by <c>McpServerSetup.WithOctoCapabilities</c>.</summary>
    public static McpRequestHandler<GetPromptRequestParams, GetPromptResult> GetPromptFilter(
        McpRequestHandler<GetPromptRequestParams, GetPromptResult> next) =>
        async (context, cancellationToken) =>
        {
            var services = context.Server.Services;
            var caller = McpCallerPrincipal.FromServer(context.Server);
            var promptName = context.Params?.Name ?? string.Empty;

            var decision = await JudgePromptAsync(caller, promptName, context.Params?.Arguments,
                tenantId => FindTenantRepositoryAsync(services, tenantId), () => CkCache(services),
                toolName => RiskOf(services, toolName));
            if (decision.AgentName != null || !decision.Allowed)
            {
                Log(services, caller, $"prompts/get:{promptName}", decision);
            }

            if (!decision.Allowed)
            {
                throw new McpProtocolException($"{decision.Code}: {decision.Message}", McpErrorCode.InvalidRequest);
            }

            return await next(context, cancellationToken);
        };

    /// <summary>
    ///     Judges a <c>prompts/get</c>: a prompt of <see cref="DataPromptTools" /> as a call of its tool with the prompt's
    ///     arguments in the tool's shape; every other prompt passes for every caller (it reads no tenant data).
    /// </summary>
    internal static async Task<AgentMandateDecision> JudgePromptAsync(McpCallerPrincipal? caller, string promptName,
        IDictionary<string, JsonElement>? promptArguments, Func<string, Task<ITenantRepository>> tenantRepository,
        Func<ICkCacheService> ckCache, Func<string, McpRiskLevel> riskOf)
    {
        if (!DataPromptTools.TryGetValue(promptName, out var toolName))
        {
            return AgentMandateDecision.NotAnAgent;
        }

        // AB#8480: a confirm token (octo_proposal) runs only the pinned call of its proposal (tools/call through
        // AgentProposalFlow.ExecutePinnedAsync) and reads nothing else, so it reads no data prompt either - as
        // resources/read refuses it.
        if (caller?.ProposalBinding != null || caller?.ProposalClaimCount > 0)
        {
            return AgentMandateDecision.Refuse(AgentMandateGuard.ForbiddenForAgents,
                $"A confirm token runs only the pinned call of its proposal; it reads no prompt such as '{promptName}'. " +
                "The read is refused.");
        }

        return await AgentMandateGuard.CheckAsync(caller, toolName, riskOf(toolName), tenantRepository, ckCache,
            Tools.KnowledgeContextTools.ToolArgumentsOfPrompt(promptArguments));
    }

    /// <summary>The error result of a refused call: the code and reason as JSON text, <c>isError</c> set.</summary>
    internal static CallToolResult Refusal(string toolName, AgentMandateDecision decision) => new()
    {
        IsError = true,
        Content =
        [
            new TextContentBlock
            {
                Text = JsonSerializer.Serialize(new
                {
                    isSuccess = false,
                    errorCode = decision.Code,
                    errorMessage = decision.Message,
                    tool = toolName,
                    agent = decision.AgentName
                }, JsonOptions)
            }
        ]
    };

    /// <summary>
    ///     The secret parameters of a tool of this server (<see cref="AgentProposals.SecretParametersOf" />), read from its
    ///     input schema; null when the tool is not found (the proposal is then refused, fail closed).
    /// </summary>
    internal static IReadOnlyList<string>? SecretParametersOfTool(McpServer server, string toolName)
    {
        McpServerTool? tool = null;
        if (server.ServerOptions.ToolCollection is { } collection)
        {
            collection.TryGetPrimitive(toolName, out tool);
        }

        tool ??= server.Services?.GetServices<McpServerTool>()
            .FirstOrDefault(t => string.Equals(t.ProtocolTool.Name, toolName, StringComparison.Ordinal));
        return tool == null ? null : AgentProposals.SecretParametersOf(tool.ProtocolTool.InputSchema);
    }

    /// <summary>The tool's risk class; High (fail closed) when the risk registry is not available.</summary>
    private static McpRiskLevel RiskOf(IServiceProvider? services, string toolName) =>
        services?.GetService<IToolRiskRegistry>()?.GetRiskLevel(toolName) ?? McpRiskLevel.High;

    private static ICkCacheService CkCache(IServiceProvider? services) =>
        services?.GetService<ICkCacheService>() ??
        throw new InvalidOperationException("No CK cache service registered.");

    private static async Task<ITenantRepository> FindTenantRepositoryAsync(IServiceProvider? services, string tenantId)
    {
        var systemContext = services?.GetService<ISystemContext>() ??
                            throw new InvalidOperationException("No system context registered.");
        return await systemContext.FindTenantRepositoryAsync(tenantId);
    }

    internal static void Log(IServiceProvider? services, McpCallerPrincipal? caller, string toolName,
        AgentMandateDecision decision)
    {
        var logger = services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(AgentMandateFilter).FullName!);
        if (logger == null)
        {
            return;
        }

        // AB#5550 (Security Office L4): the agent is named by its own client (client_id, or act for a delegated token);
        // the presenting client is logged apart, never as the agent.
        var agentClient = AgentClientOf(caller, decision);
        if (decision.Allowed)
        {
            logger.LogInformation(
                "Agent mandate check: allowed tool {Tool} for agent {Agent} (agent client {AgentClientId}, presenting client {PresentingClientId}, on behalf of a user {OnBehalfOfUser}, run {RunId}, tenant {TenantId})",
                toolName, decision.AgentName, RtLoggableCaller.ClientName(agentClient), RtLoggableCaller.ClientName(caller?.ClientId), caller?.IsUserPrincipal == true,
                caller?.RunId, caller?.TenantId);
        }
        else
        {
            logger.LogWarning(
                "Agent mandate check: refused tool {Tool} with {Code} for agent {Agent} (agent client {AgentClientId}, presenting client {PresentingClientId}, on behalf of a user {OnBehalfOfUser}, run {RunId}, tenant {TenantId})",
                toolName, decision.Code, decision.AgentName, RtLoggableCaller.ClientName(agentClient), RtLoggableCaller.ClientName(caller?.ClientId),
                caller?.IsUserPrincipal == true, caller?.RunId, caller?.TenantId);
        }
    }

    /// <summary>
    ///     The agent's own client: the decision's, else the single actor of a delegated token, else <c>client_id</c>.
    /// </summary>
    internal static string? AgentClientOf(McpCallerPrincipal? caller, AgentMandateDecision decision) =>
        decision.AgentClientId ?? (caller?.Actors is [var actor] ? actor : caller?.ClientId);

    internal static void LogPinned(IServiceProvider? services, McpCallerPrincipal? caller, string toolName,
        CallToolResult result)
    {
        var logger = services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(AgentMandateFilter).FullName!);
        var (succeeded, _) = AgentProposalFlow.Outcome(result);
        logger?.Log(succeeded ? LogLevel.Information : LogLevel.Warning,
            "Confirmed proposal {ProposalBinding}: tool {Tool} {Outcome} on behalf of a user {OnBehalfOfUser} through agent client {AgentClientId} (presenting client {PresentingClientId}, tenant {TenantId})",
            caller?.ProposalBinding, toolName, succeeded ? "executed" : "refused", caller?.IsUserPrincipal == true,
            RtLoggableCaller.ClientName(caller?.Actors is [var actor] ? actor : null),
            RtLoggableCaller.ClientName(caller?.ClientId), caller?.TenantId);
    }
}
