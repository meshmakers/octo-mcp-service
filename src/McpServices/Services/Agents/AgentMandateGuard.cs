using System.Text.Json;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>The outcome of the static mandate check of one tool call.</summary>
/// <param name="Allowed">True when the tool may run.</param>
/// <param name="Code">Refusal code (<see cref="AgentMandateGuard" /> constants), null when allowed.</param>
/// <param name="Message">Refusal reason for the caller, null when allowed.</param>
/// <param name="AgentName">The name of the calling agent, null when the caller is no agent.</param>
/// <param name="AgentClientId">AB#8480: the service-account client of the agent the decision is about (from
/// <c>client_id</c> or <c>act</c>), null when the caller is no agent.</param>
/// <param name="Pinned">AB#10273: the entity a constrained grant pinned and the guard checked, null otherwise; the
/// proposal card names it.</param>
/// <param name="RuntimeModel">AB#10273: what an import admitted by a <c>runtimeModel</c> constraint writes (types, names,
/// pipeline count), null otherwise; the proposal card lists it.</param>
internal sealed record AgentMandateDecision(bool Allowed, string? Code, string? Message, string? AgentName,
    string? AgentClientId = null, AgentPinnedEntity? Pinned = null, AgentRuntimeModelSummary? RuntimeModel = null)
{
    public static readonly AgentMandateDecision NotAnAgent = new(true, null, null, null);

    public static AgentMandateDecision Refuse(string code, string message, string? agentName = null) =>
        new(false, code, message, agentName);
}

/// <summary>
///     The static mandate check of AB#9729 (concept <c>tenant-builder-agent-concept.md</c> §3.4, without run token and
///     policy decision point): a caller whose <c>client_id</c> is the <c>ServiceAccountClientId</c> of an agent of its
///     own tenant (the token's <c>tenant_id</c>) may call a tool only when that agent is enabled and its mandate grants
///     the tool at the tool's risk. Callers that are no agent pass unchanged. AB#5550: the same holds when the token's
///     <c>act</c> names the agent (run-scoped delegated token); the four act rules are on <c>CheckActorsAsync</c>.
///     <para>
///     Order of the checks: agent found exactly once → <c>Enabled</c> is true (<see cref="AgentDisabled" />) → exactly one
///     readable <c>GovernedBy</c> mandate → a grant matches the tool (<see cref="ToolNotGranted" />) → tool risk ≤ the
///     highest <c>MaxRisk</c> of the matching grants and ≤ the mandate's <c>RiskCeiling</c>
///     (<see cref="RiskAboveCeiling" />) → a writing tool under write mode <c>Propose</c> (<see cref="ProposeRequired" />).
///     A grant without <c>MaxRisk</c> admits Low (the engine stores no record defaults).
///     </para>
///     <para>
///     Write-mode rule (AB#9730, AB#8480): under a mandate whose <c>WriteMode</c> is not <c>Direct</c> (Propose, or no
///     value) a tool that writes gets <see cref="ProposeRequired" />. <see cref="AgentMandateFilter" /> turns that into a
///     stored proposal for a run token (<c>octo_run</c>, <see cref="AgentProposalFlow.ProposeAsync" />) and lets a
///     confirm token (<c>octo_proposal</c>) run only its pinned call (<see cref="AgentProposalFlow.ExecutePinnedAsync" />);
///     every other agent token keeps the refusal. Which tools write: the tools of
///     this server carry no read-only or destructive flag, and Low also holds single-instance writes
///     (<c>create_entity</c>, <c>update_entity</c>). So a tool counts as reading only when it is named in the exact
///     allow list <see cref="ReadingTools" /> and its risk class is Low (<see cref="IToolRiskRegistry" />); every other
///     tool, also every tool added later, counts as writing until it is reviewed and listed. <c>dry_run_pipeline</c> is
///     not listed: it executes the deployed pipeline, records an execution, and load nodes that are not retrofitted
///     still fire their real side effect. The long-term fix is read-only metadata on the tools themselves.
///     </para>
///     <para>
///     Fail closed (<see cref="MandateUnavailable" />): a caller with a client id but no <c>tenant_id</c>, a lookup that
///     throws, more than one agent with the same client id, the agent list at its read limit, a missing, unreadable or
///     ambiguous mandate, a risk ceiling outside Low..High. A grant with an invalid pattern or an unknown
///     <c>MaxRisk</c> grants nothing. No cache: every call reads the agent and its mandate, so a disable or a grant change
///     takes effect on the next call.
///     </para>
///     <para>
///     The lookup runs as the system: an agent's own client usually has no read rights on the agent types, and the
///     check must not depend on what the caller may read. Only the token's own tenant is searched, so an agent of another
///     tenant with the same client id is never consulted.
///     </para>
/// </summary>
internal static class AgentMandateGuard
{
    public const string AgentDisabled = "AgentDisabled";
    public const string ToolNotGranted = "ToolNotGranted";
    public const string RiskAboveCeiling = "RiskAboveCeiling";
    public const string MandateUnavailable = "MandateUnavailable";
    public const string ProposeRequired = "ProposeRequired";

    /// <summary>The <c>WriteMode</c> enum value <c>Direct</c> (System.Ai/WriteMode: 0 Propose, 1 Direct).</summary>
    private const int WriteModeDirect = 1;

    /// <summary>
    ///     The exact names of the tools that only read or validate (interim write-mode rule, AB#9730), reviewed one by one:
    ///     every Low tool of this server whose name reads (get_, list_, query_, search_, validate_, check_, preview_,
    ///     knowledge_search/get/context/list_platform_updates, whoami), without <c>check_auth_status</c> (completes a login).
    ///     A new tool is writing until it is added here.
    /// </summary>
    internal static readonly HashSet<string> ReadingTools = new(StringComparer.Ordinal)
    {
        "check_ck_dependencies", "check_ck_upgrade", "get_adapter", "get_adapter_nodes", "get_adapter_pool_queue",
        "get_adapters", "get_admin_provisioning_mappings", "get_agent", "get_api_resource_secrets",
        "get_api_resources", "get_api_scopes", "get_archive_coverage", "get_archive_storage_stats",
        "get_association_tree", "get_available_archive_paths", "get_available_models", "get_available_types",
        "get_blueprint_history", "get_blueprint_update_info", "get_ck_catalog_model_types", "get_ck_index_states",
        "get_ck_library_status",
        "get_client",
        "get_client_mirrors", "get_client_roles", "get_client_secrets", "get_clients",
        "get_cross_tenant_grant_permissions", "get_custom_app_template_manifest", "get_data_flow_status",
        "get_deployment_sites", "get_email_domain_group_rule", "get_email_domain_group_rules", "get_entity_by_id",
        "get_external_tenant_user_mapping", "get_external_tenant_user_mappings", "get_group", "get_groups",
        "get_identity_providers", "get_latest_pipeline_execution", "get_pipeline_debug", "get_pipeline_debug_points",
        "get_pipeline_executions", "get_pipeline_schema", "get_pipeline_status", "get_roles",
        "get_rollup_query_metadata", "get_rollup_repair_status", "get_secret_inventory", "get_secret_status",
        "get_tenant_features", "get_tenants", "get_tool_details", "get_tool_risk_metadata", "get_tool_statistics",
        "get_type_schema", "get_users", "get_workload_resources", "get_workloads_by_chart", "knowledge_context", "knowledge_get",
        "knowledge_list_platform_updates", "knowledge_search", "list_agents", "list_available_tools",
        "list_blueprint_installations", "list_blueprint_snapshots", "list_blueprints", "list_ck_catalog_models", "list_ck_catalogs", "list_files",
        "list_kendo_components", "list_recompute_jobs", "list_rollups_for_archive", "list_tenants",
        "preview_blueprint_uninstall", "preview_blueprint_update", "query_entities", "query_entities_aggregation", "query_entities_grouping",
        "query_entities_simple", "query_stream_data_aggregation", "query_stream_data_downsampling",
        "query_stream_data_grouping", "query_stream_data_simple", "search_types", "validate_blueprint", "validate_ck_model",
        "validate_pipeline_definition", "validate_rollups", "validate_tool_parameters", "whoami"
    };

    /// <summary>
    ///     AB#9729: a token with the agent scope <c>octo_agent</c> whose caller is no agent of the token's tenant (a user
    ///     token, a client that is no agent, a tenant without agent types).
    /// </summary>
    public const string NotAnAgent = "NotAnAgent";

    /// <summary>AB#9729: the caller is an agent, but its token does not carry the agent scope <c>octo_agent</c>.</summary>
    public const string AgentScopeMissing = "AgentScopeMissing";

    /// <summary>
    ///     AB#9729: the tool administers identity, agents, tenant backups, secrets or the LLM spend cap, or returns the
    ///     values a blueprint update overwrote
    ///     (<see cref="AgentForbiddenTools" />), which an agent never runs, whatever its mandate grants.
    /// </summary>
    public const string ForbiddenForAgents = "ForbiddenForAgents";

    /// <summary>
    ///     AB#5550 rule (iii): the token's <c>act</c> cannot be read, names no agent of the token's tenant although the
    ///     token carries the agent scope (unknown actor, or an agent of another tenant), or a delegated agent token
    ///     carries no single <c>octo_run</c>. Never treated as "no act".
    /// </summary>
    public const string InvalidActor = "InvalidActor";

    /// <summary>AB#5550 rule (iv): <c>client_id</c> and <c>act</c> (or two actors of the chain) name different agents.</summary>
    public const string ConflictingAgents = "ConflictingAgents";

    /// <summary>
    ///     AB#10273: every grant that matches the tool carries <c>ArgumentConstraints</c> and none holds for this call (an
    ///     argument outside the constraint, a constraint that cannot be read, or the pinned entity is missing or changed).
    /// </summary>
    public const string ArgumentConstraintViolated = "ArgumentConstraintViolated";

    /// <summary>Checks one tool call of <paramref name="caller" />.</summary>
    /// <param name="caller">The validated request principal, null when unauthenticated.</param>
    /// <param name="toolName">The tool the caller wants to run.</param>
    /// <param name="toolRisk">The risk class of the tool.</param>
    /// <param name="tenantRepository">Returns the repository of a tenant id.</param>
    /// <param name="ckCache">Returns the CK cache, to tell whether the tenant has the agent types at all.</param>
    /// <param name="arguments">AB#10273: the call's arguments, judged against the grants' ArgumentConstraints; null
    /// when the call has none (a constrained grant then admits nothing that needs an argument).</param>
    /// <param name="readRuntimeModel">AB#10273: reads an inline runtime model for a <c>runtimeModel</c> constraint; null
    /// refuses every call such a constraint admits (fail closed).</param>
    public static async Task<AgentMandateDecision> CheckAsync(McpCallerPrincipal? caller, string toolName,
        McpRiskLevel toolRisk, Func<string, Task<ITenantRepository>> tenantRepository, Func<ICkCacheService> ckCache,
        IReadOnlyDictionary<string, JsonElement>? arguments = null, RuntimeModelReader? readRuntimeModel = null) =>
        await CheckAsync(caller, toolName, toolRisk, tenantRepository, ckCache, arguments, readRuntimeModel, null);

    private static async Task<AgentMandateDecision> CheckAsync(McpCallerPrincipal? caller, string toolName,
        McpRiskLevel toolRisk, Func<string, Task<ITenantRepository>> tenantRepository, Func<ICkCacheService> ckCache,
        IReadOnlyDictionary<string, JsonElement>? arguments, RuntimeModelReader? readRuntimeModel,
        MandateCapture? capture)
    {
        // AB#5550 rule (iii): an act that cannot be read is refused, whatever else the token carries.
        if (caller?.ActMalformed == true)
        {
            return AgentMandateDecision.Refuse(InvalidActor,
                "The token's act claim cannot be read (several act claims, an empty value or a malformed actor chain); " +
                "the call is refused (fail closed).");
        }

        // AB#8480: a token carries at most one octo_run or one octo_proposal, never both (identity issues neither so).
        if (caller?.BindingClaimsInvalid == true)
        {
            return AgentMandateDecision.Refuse(InvalidActor,
                "The token carries octo_run and octo_proposal, or one of them repeated; the call is refused (fail closed).");
        }

        var hasAct = caller?.Actors is { Length: > 0 };

        // AB#9729: the agent scope is valid only for a client token whose client is an agent of the token's tenant. A
        // user token never acts as an agent, and a non-agent client with octo_agent is refused instead of passing as an
        // ordinary caller. AB#5550: the one exception is a run-scoped delegated token (sub = user, act = agent), judged
        // by the act rules below.
        if (caller?.HasAgentScope == true && caller.IsUserPrincipal && !hasAct)
        {
            return AgentMandateDecision.Refuse(NotAnAgent,
                "A user token with the agent scope octo_agent is refused; the scope belongs to agent clients only.");
        }

        if (hasAct)
        {
            var actDecision = await CheckActorsAsync(caller!, toolName, toolRisk, tenantRepository, ckCache, arguments,
                readRuntimeModel, capture);
            if (!ReferenceEquals(actDecision, AgentMandateDecision.NotAnAgent))
            {
                return Finish(caller, toolName, actDecision);
            }

            // No agent in client_id or act. With the agent scope that is an unknown actor or an agent of another tenant
            // (rule iii); without it an ordinary on-behalf-of delegation of a service account (AB#5026), unchanged.
            if (caller!.HasAgentScope)
            {
                return AgentMandateDecision.Refuse(InvalidActor,
                    $"The token's act names no agent of tenant '{caller.TenantId}' although it carries the agent scope " +
                    "octo_agent (unknown actor, or an agent of another tenant); the call is refused.");
            }

            return actDecision;
        }

        var decision = await CheckClientAsync(caller, toolName, toolRisk, tenantRepository, ckCache, arguments,
            readRuntimeModel, capture);
        if (ReferenceEquals(decision, AgentMandateDecision.NotAnAgent) && caller?.HasAgentScope == true)
        {
            return AgentMandateDecision.Refuse(NotAnAgent,
                $"Client '{caller.ClientId}' carries the agent scope octo_agent but is no agent of tenant " +
                $"'{caller.TenantId}'; the call is refused.");
        }

        return Finish(caller, toolName, decision);
    }

    /// <summary>The checks that hold for every decision about an agent, whichever claim named it.</summary>
    private static AgentMandateDecision Finish(McpCallerPrincipal? caller, string toolName, AgentMandateDecision decision)
    {
        // AB#9729: an agent's token must carry octo_agent. A token of an agent client with octo_api (a client created
        // before option A, or seeded with octo_api) would otherwise reach the platform APIs unexchanged and without act.
        // The same holds for a token MCP's agent exchange issued (octo_api, act = agent): it never comes back in.
        if (decision.AgentName != null && caller?.HasAgentScope != true)
        {
            return AgentMandateDecision.Refuse(AgentScopeMissing,
                $"The token of agent '{decision.AgentName}' (client '{caller?.ClientId}') does not carry the agent scope " +
                "octo_agent; an agent client must hold octo_agent only (update its allowed scopes). The call is refused.",
                decision.AgentName);
        }

        // AB#5550: a delegated agent token (sub = user, act = agent) is valid only run-scoped. Identity issues it only
        // with one octo_run; without it the token is refused here as well as by the agent exchange.
        // AB#8480: a confirm token (one octo_proposal instead of octo_run) is the other admitted shape.
        if (decision.AgentName != null && caller is { IsUserPrincipal: true } &&
            string.IsNullOrWhiteSpace(caller.RunId) && string.IsNullOrWhiteSpace(caller.ProposalBinding))
        {
            return AgentMandateDecision.Refuse(InvalidActor,
                $"The delegated token of agent '{decision.AgentName}' carries no single octo_run; a user's token acts " +
                "through an agent only run-scoped. The call is refused.", decision.AgentName);
        }

        // AB#9729: an agent never administers identity, agents, tenant backups, secrets or the LLM spend cap, so it can
        // never widen its own client, roles, scopes, mandate or budget, nor take over the exchange client - even when a
        // (prefix) grant covers the tool. Nor does it read the values a blueprint update overwrote.
        if (decision.AgentName != null && (decision.Allowed || decision.Code == ProposeRequired) &&
            AgentForbiddenTools.Contains(toolName))
        {
            return AgentMandateDecision.Refuse(ForbiddenForAgents,
                $"Tool '{toolName}' administers identity, agents, tenant backups, secrets or the LLM spend cap, or returns " +
                "values a blueprint update overwrote; agent " +
                $"'{decision.AgentName}' never runs it, whatever " +
                "its mandate grants. The call is refused.", decision.AgentName);
        }

        return decision;
    }

    /// <summary>
    ///     AB#5550, the act rules: (i) when <c>act</c> names an agent client of the token's tenant, that agent's mandate
    ///     applies, and the presenting client in <c>client_id</c> (e.g. the AI service's client) never counts as a caller
    ///     with rights of its own; (ii) in a nested chain the mandate applies when any actor is an agent client; (iv)
    ///     <c>client_id</c> and an actor, or two actors, naming different agents are refused. Returns
    ///     <see cref="AgentMandateDecision.NotAnAgent" /> when neither <c>client_id</c> nor any actor is an agent.
    /// </summary>
    private static Task<AgentMandateDecision> CheckActorsAsync(McpCallerPrincipal caller, string toolName,
        McpRiskLevel toolRisk, Func<string, Task<ITenantRepository>> tenantRepository, Func<ICkCacheService> ckCache,
        IReadOnlyDictionary<string, JsonElement>? arguments, RuntimeModelReader? readRuntimeModel,
        MandateCapture? capture)
    {
        var candidates = caller.Actors!.ToList();
        if (!string.IsNullOrEmpty(caller.ClientId))
        {
            candidates.Add(caller.ClientId);
        }

        return JudgeCandidatesAsync(caller, candidates, $"act '{string.Join(" > ", caller.Actors!)}'", toolName,
            toolRisk, tenantRepository, ckCache, arguments, readRuntimeModel, capture);
    }

    private static Task<AgentMandateDecision> CheckClientAsync(McpCallerPrincipal? caller, string toolName,
        McpRiskLevel toolRisk, Func<string, Task<ITenantRepository>> tenantRepository, Func<ICkCacheService> ckCache,
        IReadOnlyDictionary<string, JsonElement>? arguments, RuntimeModelReader? readRuntimeModel,
        MandateCapture? capture)
    {
        var clientId = caller?.ClientId;
        if (string.IsNullOrEmpty(clientId))
        {
            // No client: no agent. Unauthenticated calls are refused by the tools themselves.
            return Task.FromResult(AgentMandateDecision.NotAnAgent);
        }

        return JudgeCandidatesAsync(caller!, [clientId], $"client '{clientId}'", toolName, toolRisk, tenantRepository,
            ckCache, arguments, readRuntimeModel, capture);
    }

    /// <summary>
    ///     Finds the agents of the token's tenant whose service-account client is one of <paramref name="clientIds" />
    ///     and judges the call against the mandate of the one agent found. Several distinct agents: refused
    ///     (<see cref="ConflictingAgents" />); none: <see cref="AgentMandateDecision.NotAnAgent" />.
    /// </summary>
    private static async Task<AgentMandateDecision> JudgeCandidatesAsync(McpCallerPrincipal caller,
        IReadOnlyList<string> clientIds, string subject, string toolName, McpRiskLevel toolRisk,
        Func<string, Task<ITenantRepository>> tenantRepository, Func<ICkCacheService> ckCache,
        IReadOnlyDictionary<string, JsonElement>? arguments, RuntimeModelReader? readRuntimeModel,
        MandateCapture? capture)
    {
        if (string.IsNullOrWhiteSpace(caller.TenantId))
        {
            return AgentMandateDecision.Refuse(MandateUnavailable,
                $"The token of {subject} carries no tenant_id, so it cannot be told whether it is an agent; " +
                "the call is refused (fail closed).");
        }

        RtEntity agent;
        RtEntity mandate;
        try
        {
            var repository = await tenantRepository(caller.TenantId);
            var cache = ckCache();
            await repository.LoadCacheForTenantAsync(cache);
            if (!cache.TryGetRtCkType(repository.TenantId, AgentModel.AgentTypeId, out _))
            {
                // The tenant has no agent types (System.Ai below 4.12.0 or not enabled), hence no agents.
                return AgentMandateDecision.NotAnAgent;
            }

            using var session = await repository.GetSessionAsync(RtSecurityContext.System);
            var agents = await AgentModel.ListAgentsAsync(repository, session);
            var found = new Dictionary<string, RtEntity>(StringComparer.Ordinal);
            foreach (var clientId in clientIds.Distinct(StringComparer.Ordinal))
            {
                var matches = agents
                    .Where(a => string.Equals(AgentModel.ClientIdOf(a), clientId, StringComparison.Ordinal))
                    .ToList();
                if (matches.Count > 1)
                {
                    return AgentMandateDecision.Refuse(MandateUnavailable,
                        $"Client '{clientId}' is the service account of {matches.Count} agents; the mandate is ambiguous " +
                        "and the call is refused (fail closed).");
                }

                if (matches.Count == 1)
                {
                    found[matches[0].RtId.ToString()] = matches[0];
                }
            }

            if (found.Count == 0)
            {
                if (agents.Count >= AgentModel.MaxAgents)
                {
                    return AgentMandateDecision.Refuse(MandateUnavailable,
                        $"Tenant '{caller.TenantId}' holds more agents than the mandate check reads ({AgentModel.MaxAgents}); " +
                        "the call is refused (fail closed).");
                }

                return AgentMandateDecision.NotAnAgent;
            }

            if (found.Count > 1)
            {
                return AgentMandateDecision.Refuse(ConflictingAgents,
                    $"The token names {found.Count} different agents ({string.Join(", ", found.Values.Select(NameOf))}) " +
                    "in client_id and act; the call is refused.");
            }

            agent = found.Values.Single();
            var agentName = NameOf(agent);
            if (agent.GetAttributeValueOrDefault("Enabled") is not true)
            {
                return AgentMandateDecision.Refuse(AgentDisabled,
                    $"Agent '{agentName}' is disabled (kill switch); it may not call any tool.", agentName);
            }

            var mandateIds = await AgentModel.GoverningMandateIdsAsync(repository, session, agent.RtId);
            if (mandateIds.Count != 1)
            {
                return AgentMandateDecision.Refuse(MandateUnavailable,
                    mandateIds.Count == 0
                        ? $"Agent '{agentName}' has no mandate; the call is refused (fail closed)."
                        : $"Agent '{agentName}' is governed by {mandateIds.Count} mandates; the call is refused (fail closed).",
                    agentName);
            }

            var stored = await AgentModel.GetMandateAsync(repository, session, mandateIds[0]);
            if (stored == null)
            {
                return AgentMandateDecision.Refuse(MandateUnavailable,
                    $"The mandate of agent '{agentName}' cannot be read; the call is refused (fail closed).", agentName);
            }

            mandate = stored;

            if (capture != null)
            {
                // tools/list: the caller is this agent, enabled, with exactly one readable mandate; the visibility of
                // every tool is judged against that mandate by VisibleToolsAsync, after Finish's checks of the token.
                capture.Mandate = mandate;
                return new AgentMandateDecision(true, null, null, agentName, AgentModel.ClientIdOf(agent));
            }

            var judged = Judge(agentName, mandate, toolName, toolRisk, arguments, out var deferred);
            judged = judged with { AgentClientId = AgentModel.ClientIdOf(agent) };
            if (deferred.Count == 0 || !(judged.Allowed || judged.Code == ProposeRequired))
            {
                return judged;
            }

            // AB#10273: the call is admitted only through constrained grants that pin an entity or check an inline
            // runtime model. One of them must hold as things are now (call time and, for a confirm token, at confirm),
            // else the call is refused.
            string? lastError = null;
            foreach (var constraint in deferred)
            {
                AgentPinnedEntity? pinned = null;
                if (constraint.Entity is { } pin)
                {
                    (pinned, lastError) = await AgentArgumentConstraints.CheckEntityAsync(pin, arguments!, repository,
                        session);
                    if (pinned == null)
                    {
                        lastError = $"the entity its grant pins does not hold ({lastError})";
                        continue;
                    }
                }

                AgentRuntimeModelSummary? model = null;
                if (constraint.RuntimeModel is { } spec)
                {
                    (model, lastError) = await AgentRuntimeModelCheck.CheckAsync(spec, arguments, readRuntimeModel);
                    if (model == null)
                    {
                        continue;
                    }
                }

                return judged with { Pinned = pinned, RuntimeModel = model };
            }

            return AgentMandateDecision.Refuse(ArgumentConstraintViolated,
                $"Agent '{agentName}' may not call '{toolName}': {lastError}. The call is refused.", agentName) with
            {
                AgentClientId = judged.AgentClientId
            };
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AgentMandateDecision.Refuse(MandateUnavailable,
                $"The mandate of {subject} cannot be read ({ex.GetType().Name}); the call is refused (fail closed).");
        }
    }

    /// <summary>The grant and risk part of the check against one stored mandate.</summary>
    internal static AgentMandateDecision Judge(string agentName, RtEntity mandate, string toolName, McpRiskLevel toolRisk,
        IReadOnlyDictionary<string, JsonElement>? arguments = null) =>
        Judge(agentName, mandate, toolName, toolRisk, arguments, out _);

    /// <summary>
    ///     The grant and risk part of the check against one stored mandate. AB#10273: a grant with
    ///     <c>ArgumentConstraints</c> (<see cref="AgentArgumentConstraints" />) counts only when its <c>arguments</c> part
    ///     holds; one that cannot be read counts never. When the tool is admitted only by constrained grants that need a
    ///     further check (an entity part, a runtimeModel part), <paramref name="deferred" /> lists those constraints (the
    ///     caller checks them); a grant without constraints, or one whose constraint is only on the arguments, admits the
    ///     call without one.
    /// </summary>
    internal static AgentMandateDecision Judge(string agentName, RtEntity mandate, string toolName, McpRiskLevel toolRisk,
        IReadOnlyDictionary<string, JsonElement>? arguments, out IReadOnlyList<AgentArgumentConstraints.Parsed> deferred)
    {
        deferred = [];
        var ceiling = AgentModel.ToInt(mandate.GetAttributeValueOrDefault("RiskCeiling"));
        if (ceiling is < 0 or > 2)
        {
            return AgentMandateDecision.Refuse(MandateUnavailable,
                $"The mandate of agent '{agentName}' has an unknown risk ceiling ({ceiling}); the call is refused (fail closed).",
                agentName);
        }

        var risk = (int)toolRisk;
        int? grantedRisk = null;
        var unpinnedAdmits = false;
        var pins = new List<AgentArgumentConstraints.Parsed>();
        string? constraintError = null;
        foreach (var grant in AgentModel.ReadRawGrants(mandate))
        {
            if (!Matches(grant.Pattern, toolName) || grant.MaxRisk is < 0 or > 2)
            {
                continue;
            }

            if (grant.ArgumentConstraints != null)
            {
                var parsed = AgentArgumentConstraints.Parse(grant.ArgumentConstraints);
                var error = parsed.Error ?? AgentArgumentConstraints.CheckArguments(parsed, arguments);
                if (error != null)
                {
                    constraintError ??= error;
                    continue;
                }

                if (parsed.NeedsDeferredCheck)
                {
                    grantedRisk = Math.Max(grantedRisk ?? 0, grant.MaxRisk);
                    if (grant.MaxRisk >= risk)
                    {
                        pins.Add(parsed);
                    }

                    continue;
                }
            }

            grantedRisk = Math.Max(grantedRisk ?? 0, grant.MaxRisk);
            if (grant.MaxRisk >= risk)
            {
                unpinnedAdmits = true;
            }
        }

        if (grantedRisk == null && constraintError != null)
        {
            return AgentMandateDecision.Refuse(ArgumentConstraintViolated,
                $"Agent '{agentName}' may not call '{toolName}' with these arguments: {constraintError}. The call is refused.",
                agentName);
        }

        if (!unpinnedAdmits)
        {
            deferred = pins;
        }

        if (grantedRisk == null)
        {
            return AgentMandateDecision.Refuse(ToolNotGranted,
                $"Agent '{agentName}' may not call '{toolName}': its mandate grants no such tool.", agentName);
        }

        if (risk > grantedRisk.Value)
        {
            return AgentMandateDecision.Refuse(RiskAboveCeiling,
                $"Agent '{agentName}' may not call '{toolName}': the tool is {AgentModel.RiskNames[risk]} risk, its grant " +
                $"admits {AgentModel.RiskNames[grantedRisk.Value]} at most.", agentName);
        }

        if (risk > ceiling)
        {
            return AgentMandateDecision.Refuse(RiskAboveCeiling,
                $"Agent '{agentName}' may not call '{toolName}': the tool is {AgentModel.RiskNames[risk]} risk, above the " +
                $"mandate's risk ceiling {AgentModel.RiskNames[ceiling]}.", agentName);
        }

        // Fail safe: only an explicit Direct lets a writing tool through; Propose, no value or an unknown value do not.
        var writeMode = mandate.GetAttributeValueOrDefault("WriteMode");
        if (!IsReading(toolName, toolRisk) && (writeMode == null || AgentModel.ToInt(writeMode) != WriteModeDirect))
        {
            // AB#8480: for a run token the filter turns this refusal into a stored proposal (AgentProposalFlow).
            return AgentMandateDecision.Refuse(ProposeRequired,
                $"Agent '{agentName}' may not call '{toolName}': its mandate's write mode is Propose and the tool can " +
                "change the tenant; only an interactive run (octo_run) records it as a proposal, so the call is refused.",
                agentName);
        }

        return new AgentMandateDecision(true, null, null, agentName);
    }

    /// <summary>The name under which a <c>tools/list</c> is judged (the probe of <see cref="VisibleToolsAsync" />).</summary>
    internal const string ListToolsName = "tools/list";

    /// <summary>Holds the mandate the check found for a <c>tools/list</c> probe.</summary>
    private sealed class MandateCapture
    {
        public RtEntity? Mandate { get; set; }
    }

    /// <summary>
    ///     the tools of <paramref name="tools" /> a caller may see in <c>tools/list</c>. Null when the caller
    ///     is no agent (it sees every tool, as before). For an agent: exactly the tools whose call the check would not
    ///     refuse on grant, risk or the forbidden list (<see cref="IsVisible" />); the arguments of a call are not known
    ///     here, so a grant with argument constraints makes its tool visible and the call is judged in full later. Every
    ///     refusal of the agent itself (disabled, no or several mandates, unreadable mandate, agent scope on a non-agent,
    ///     a malformed act, a token without the agent scope) gives the empty set, never the full list (fail closed). The
    ///     list is visibility only: <c>tools/call</c> runs the full check for every call, listed or not.
    /// </summary>
    internal static async Task<IReadOnlySet<string>?> VisibleToolsAsync(McpCallerPrincipal? caller,
        IEnumerable<(string Name, McpRiskLevel Risk)> tools, Func<string, Task<ITenantRepository>> tenantRepository,
        Func<ICkCacheService> ckCache)
    {
        var capture = new MandateCapture();
        var decision = await CheckAsync(caller, ListToolsName, McpRiskLevel.Low, tenantRepository, ckCache, null, null,
            capture);
        if (decision is { Allowed: true, AgentName: null })
        {
            return null;
        }

        var visible = new HashSet<string>(StringComparer.Ordinal);
        if (!decision.Allowed || capture.Mandate == null)
        {
            return visible;
        }

        foreach (var (name, risk) in tools)
        {
            if (IsVisible(capture.Mandate, name, risk))
            {
                visible.Add(name);
            }
        }

        return visible;
    }

    /// <summary>
    ///     True when <paramref name="mandate" /> lets an agent see <paramref name="toolName" />: the tool is not on the
    ///     forbidden list, a grant matches it with a <c>MaxRisk</c> at or above the tool's risk and readable argument
    ///     constraints (if any), and the tool's risk is at or below the mandate's risk ceiling. The write mode does not
    ///     hide a tool: under Propose a writing tool is shown and its call becomes a proposal.
    /// </summary>
    internal static bool IsVisible(RtEntity mandate, string toolName, McpRiskLevel toolRisk)
    {
        if (AgentForbiddenTools.Contains(toolName))
        {
            return false;
        }

        var ceiling = AgentModel.ToInt(mandate.GetAttributeValueOrDefault("RiskCeiling"));
        var risk = (int)toolRisk;
        if (ceiling is < 0 or > 2 || risk > ceiling)
        {
            return false;
        }

        return AgentModel.ReadRawGrants(mandate).Any(grant =>
            Matches(grant.Pattern, toolName) && grant.MaxRisk is >= 0 and <= 2 && grant.MaxRisk >= risk &&
            (grant.ArgumentConstraints == null || AgentArgumentConstraints.Parse(grant.ArgumentConstraints).Error == null));
    }

    /// <summary>True when the tool only reads or validates: listed in <see cref="ReadingTools" /> and Low risk (AB#9730).</summary>
    internal static bool IsReading(string toolName, McpRiskLevel toolRisk) =>
        toolRisk == McpRiskLevel.Low && ReadingTools.Contains(toolName);

    /// <summary>
    ///     True when <paramref name="pattern" /> grants <paramref name="toolName" />: an exact name (ordinal), or a prefix
    ///     ending in a single trailing '*' with at least one character before it. Anything else grants nothing.
    /// </summary>
    internal static bool Matches(string? pattern, string toolName)
    {
        if (string.IsNullOrEmpty(pattern) || string.IsNullOrEmpty(toolName))
        {
            return false;
        }

        var star = pattern.IndexOf('*', StringComparison.Ordinal);
        if (star < 0)
        {
            return string.Equals(pattern, toolName, StringComparison.Ordinal);
        }

        return star == pattern.Length - 1 && star > 0 &&
               toolName.StartsWith(pattern[..star], StringComparison.Ordinal);
    }

    private static string NameOf(RtEntity agent) =>
        agent.GetAttributeValueOrDefault("Name")?.ToString() ?? agent.RtId.ToString();
}
