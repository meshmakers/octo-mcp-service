using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Tools;
using ModelContextProtocol.Protocol;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>Reads the before-values of one entity with the caller's rights (<see cref="AgentProposalFlow" />).</summary>
/// <param name="rtId">Runtime id of the entity.</param>
/// <param name="ckTypeId">CK type of the entity.</param>
/// <param name="attributes">The attributes the call changes.</param>
/// <param name="tenantArgument">The call's own <c>tenantId</c> argument, null when it has none.</param>
internal delegate Task<ProposalBeforeEntity> ProposalBeforeReader(string rtId, string ckTypeId,
    IReadOnlyList<string> attributes, string? tenantArgument);

/// <summary>
///     The secret attribute paths among <paramref name="attributes" /> of <paramref name="ckTypeId" />
///     (<see cref="AgentProposalFlow" />); null when the type cannot be resolved (the proposal is then refused).
/// </summary>
/// <param name="ckTypeId">CK type the call writes.</param>
/// <param name="attributes">The attribute paths the call writes.</param>
/// <param name="tenantArgument">The call's own <c>tenantId</c> argument, null when it has none.</param>
internal delegate Task<IReadOnlyList<string>?> ProposalSecretPaths(string ckTypeId, IReadOnlyList<string> attributes,
    string? tenantArgument);

/// <summary>An upload as a proposal binds it: its content hash and when it expires.</summary>
/// <param name="Sha256">SHA-256 of the uploaded bytes, lowercase hex.</param>
/// <param name="ExpiresAt">When the upload slot expires (UTC).</param>
internal sealed record ProposalUpload(string Sha256, DateTimeOffset ExpiresAt);

/// <summary>
///     AB#10273: reads the upload a call's <c>transferId</c> names, as the calling principal may see it; null when it is
///     missing, expired or not the caller's.
/// </summary>
internal delegate Task<ProposalUpload?> ProposalUploadReader(string transferId);

/// <summary>
///     The proposal flow of AB#8480 behind <see cref="AgentMandateFilter" />.
///     <para>
///     <b>Propose</b> (<see cref="ProposeAsync" />): a run token (<c>sub</c> = user, <c>act</c> = agent, one
///     <c>octo_run</c>) calling a writing tool under a Propose mandate gets no write: after the run check (the run exists,
///     was started by this user, runs as this agent and is open - identity does not tie <c>octo_run</c> to a run, Security
///     Office M2) the call is stored as a <c>System.Ai/ActionRecord</c> Proposed, linked to the run, with the canonical
///     arguments, their pinned hash and the before-values read with the run's rights. The tool result names the
///     <c>proposalId</c>; the tenant is unchanged.
///     </para>
///     <para>
///     <b>Execute</b> (<see cref="ExecutePinnedAsync" />): a confirm token (<c>octo_proposal</c> =
///     <c>&lt;proposal id&gt;:&lt;hash&gt;</c>, minted by the AI service in a confirm request of the proposal's owner) runs
///     exactly one call: the hash of the actual call (tenant, tool, canonical arguments) must equal the claim's hash
///     before anything else; the stored record must name the same hash, tenant, user and agent, be Proposed, not
///     executing and not expired; the agent's mandate still applies (a mandate refusal is MissingRights); the entity must
///     still be at its stored version (else ProposalStale); then one atomic state change (Proposed → executing, on the
///     record's version) makes it single use, the tool runs with the token's rights (agent ∩ confirming user) and the
///     record ends Executed or Refused (MissingRights, ExecutionFailed).
///     </para>
/// </summary>
internal sealed partial class AgentProposalFlow(
    IAgentProposalStore store,
    TimeProvider? timeProvider = null,
    ILogger<AgentProposalFlow>? logger = null,
    IAgentDeployOutcomeRecorder? deployRecorder = null)
{
    /// <summary>The tool whose confirmed execution gets the installed chart version recorded (AB#10273).</summary>
    internal const string DeployWorkloadTool = "deploy_workload";

    private readonly TimeProvider _time = timeProvider ?? TimeProvider.System;

    /// <summary>
    ///     Records the call as a proposal; returns the tool result for the runner. Never recorded (the ProposeRequired
    ///     refusal stays, Security Office P5): a tool with a secret parameter (<paramref name="secretParameters" />,
    ///     <see cref="AgentProposals.SecretParametersOf" />; null when the tool's schema is unknown), a write of a secret
    ///     attribute path (<paramref name="secretPaths" />), and a call whose shape cannot be read unambiguously
    ///     (<see cref="AgentProposals.ShapeOf" />).
    /// </summary>
    public async Task<CallToolResult> ProposeAsync(McpCallerPrincipal caller, string toolName, McpRiskLevel risk,
        IReadOnlyDictionary<string, JsonElement>? arguments, AgentMandateDecision decision,
        ProposalBeforeReader readBefore, IReadOnlyCollection<string>? secretParameters, ProposalSecretPaths secretPaths,
        CancellationToken cancellationToken, ProposalUploadReader? readUpload = null)
    {
        CallToolResult NotProposable(string reason) =>
            AgentMandateFilter.Refusal(toolName, AgentMandateDecision.Refuse(AgentMandateGuard.ProposeRequired,
                $"Agent '{decision.AgentName}' may not call '{toolName}': {reason}. The call is refused and nothing is " +
                "stored.", decision.AgentName));

        var agentClientId = caller.Actors is [var actor] ? actor : null;
        if (!caller.IsUserPrincipal || string.IsNullOrWhiteSpace(caller.RunId) || caller.ProposalBinding != null ||
            agentClientId == null || string.IsNullOrWhiteSpace(caller.TenantId))
        {
            return AgentMandateFilter.Refusal(toolName, decision);
        }

        if (AgentProposals.SecretArgumentTools.Contains(toolName))
        {
            return NotProposable("its arguments carry secret values, which are never stored in a proposal");
        }

        if (secretParameters == null)
        {
            return NotProposable("the tool's parameters cannot be read, so it cannot be shown that no secret is stored");
        }

        if (secretParameters.Count > 0)
        {
            return NotProposable(
                $"its parameter(s) {string.Join(", ", secretParameters)} carry secret values, which are never stored " +
                "in a proposal");
        }

        var shape = AgentProposals.ShapeOf(arguments, out var shapeError);
        if (shape == null)
        {
            return NotProposable($"the call cannot be shown unambiguously ({shapeError})");
        }

        // A run's confirm token is exchanged only in its own tenant, so a call naming another tenant could never run;
        // it is refused before any lookup in that tenant.
        if (shape.TenantId != null && !string.Equals(shape.TenantId, caller.TenantId, StringComparison.OrdinalIgnoreCase))
        {
            return NotProposable("it names another tenant than the run's");
        }

        // AB#10273: an inline runtime model is stored in the proposal as it was sent. The secret checks above see only
        // entityData, so inline content is proposable only when a runtimeModel constraint admitted it (type and role
        // allow-list, read and checked by the guard); without one, the file could carry a secret attribute in clear text.
        if (string.Equals(toolName, ImportRuntimeModelTool, StringComparison.Ordinal) && decision.RuntimeModel == null &&
            arguments != null && arguments.TryGetValue(InlineContentArgument, out var inline) &&
            inline.ValueKind != JsonValueKind.Null &&
            !(inline.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(inline.GetString())))
        {
            return NotProposable(
                "inline runtime model content is proposable only under a runtimeModel constraint, because the file " +
                "could carry secret values, which are never stored in a proposal");
        }

        // AB#10305 follow-up: a call admitted through a pinned entity or a runtime-model allow-list names exactly that
        // entity or that file on the card and in the stale binding. Extra arguments that name another target (a decoy
        // rtId/ckTypeId or entityData the tool ignores) would replace them, so such a call is refused.
        if (decision.Pinned is { } pin)
        {
            if (shape.Target is { } named &&
                !(string.Equals(named.RtId, pin.RtId, StringComparison.Ordinal) &&
                  string.Equals(AgentRuntimeModelCheck.RuntimeIdOf(named.CkTypeId) ?? named.CkTypeId,
                      AgentRuntimeModelCheck.RuntimeIdOf(pin.CkTypeId) ?? pin.CkTypeId, StringComparison.Ordinal)))
            {
                return NotProposable("it names another entity than the one its grant pins");
            }

            if (shape.Changes.Count > 0 || (shape.Target == null && shape.CkTypeId != null))
            {
                return NotProposable("it carries changes or a type next to the entity its grant pins");
            }
        }

        if (decision.RuntimeModel != null && (shape.Target != null || shape.Changes.Count > 0))
        {
            return NotProposable("it names an entity or changes next to the runtime model its grant admitted");
        }

        // AB#10305 follow-up: the inline runtime model is stored as sent, so every attribute it sets is checked for a
        // secret value type, per entity; an unresolved type refuses (fail closed).
        if (decision.RuntimeModel is { } model)
        {
            foreach (var entity in model.Entities.Where(e => e.AttributeNames is { Count: > 0 }))
            {
                var secret = await secretPaths(entity.CkTypeId, entity.AttributeNames!, shape.TenantId);
                if (secret == null)
                {
                    return NotProposable(
                        $"the type '{entity.CkTypeId}' cannot be resolved, so its secret attributes are unknown");
                }

                if (secret.Count > 0)
                {
                    return NotProposable(
                        $"the file sets the secret attribute(s) {string.Join(", ", secret)} on '{entity.Name}', and " +
                        "secret values are never stored in a proposal");
                }
            }
        }

        if (shape.Changes.Count > 0 && shape.CkTypeId != null)
        {
            var secretAttributes = await secretPaths(shape.CkTypeId, shape.Changes.Select(c => c.Attribute).ToList(),
                shape.TenantId);
            if (secretAttributes == null)
            {
                return NotProposable($"the type '{shape.CkTypeId}' cannot be resolved, so its secret attributes are unknown");
            }

            if (secretAttributes.Count > 0)
            {
                return NotProposable(
                    $"the attribute(s) {string.Join(", ", secretAttributes)} are secret, and secret values are never " +
                    "stored in a proposal");
            }
        }

        var runCheck = await store.CheckRunAsync(caller.TenantId, caller.RunId, caller.UserSubjectId!, agentClientId,
            cancellationToken);
        if (!runCheck.Ok)
        {
            return AgentMandateFilter.Refusal(toolName, AgentMandateDecision.Refuse(AgentMandateGuard.InvalidActor,
                $"The call cannot be proposed: {runCheck.Reason}. The call is refused.", decision.AgentName));
        }

        // AB#10273: the hash covers the arguments, and a transferId is only a name for a file. The proposal records the
        // upload's content hash and expiry, so the confirm runs only on the same, still existing file.
        ProposalUpload? upload = null;
        var transferId = TransferIdOf(arguments);
        if (transferId != null)
        {
            upload = readUpload == null ? null : await readUpload(transferId);
            if (upload == null)
            {
                return NotProposable("its uploaded file (transferId) is not found, expired or cannot be read, so the " +
                                     "proposal cannot bind it");
            }
        }

        var canonical = AgentProposals.Canonicalize(arguments);
        var hash = AgentProposals.Hash(caller.TenantId, toolName, canonical);
        var target = shape.Target;
        var changes = shape.Changes;
        var tenantArgument = shape.TenantId;

        // AB#10273: a call admitted by a grant that pins an entity (deploy_workload of the seeded Application) names that
        // entity on the card with its pinned values (chart and version), and the entity becomes the proposal's affected
        // entity, so the stale check at confirm refuses it when the entity changed in between.
        // A pinned call names exactly the pinned entity (checked above), so the pinned card is always built.
        var pinned = decision.Pinned;
        var runtimeModel = target == null && pinned == null ? decision.RuntimeModel : null;
        if (pinned != null)
        {
            target = (pinned.RtId, pinned.CkTypeId);
        }

        ProposalBeforeEntity? before = null;
        if (target is { } t)
        {
            var read = pinned != null ? pinned.PinnedValues.Keys.ToList() : changes.Select(c => c.Attribute).ToList();
            before = await readBefore(t.RtId, t.CkTypeId, read, tenantArgument);
        }

        ProposalAffected? affected = target is { } a
            ? new ProposalAffected(a.RtId, a.CkTypeId, pinned?.DisplayName ?? DisplayNameOf(before, a.RtId))
            : shape.CkTypeId != null
                ? new ProposalAffected(string.Empty, shape.CkTypeId, "new entity")
                : null;

        // AB#10273: an import admitted by a runtimeModel constraint lists every entity it inserts on the card.
        IReadOnlyList<ProposalAffected> affectedList = runtimeModel != null
            ? runtimeModel.Entities.Select(e => new ProposalAffected(e.RtId, e.CkTypeId, e.Name)).ToList()
            : affected == null ? [] : [affected];

        var now = _time.GetUtcNow();
        var payload = new ProposalPayload
        {
            ToolName = toolName,
            Arguments = canonical,
            TenantId = caller.TenantId,
            PayloadHash = hash,
            Title = pinned != null ? AgentProposals.PinnedTitleOf(toolName, pinned)
                : runtimeModel != null ? AgentProposals.RuntimeModelTitleOf(runtimeModel)
                : AgentProposals.TitleOf(toolName, affected),
            Description = pinned != null
                ? AgentProposals.PinnedDescriptionOf(toolName, pinned)
                : runtimeModel != null ? AgentProposals.RuntimeModelDescriptionOf(runtimeModel)
                : AgentProposals.DescriptionOf(toolName, affected, changes.Count),
            Affected = affectedList,
            Changes = changes.Select(c => new ProposalChange(c.Attribute,
                before != null && before.Values.TryGetValue(c.Attribute, out var b) ? b?.DeepClone() : null,
                c.After)).ToList(),
            Risk = AgentProposals.RiskName(risk),
            RunId = caller.RunId,
            UserId = caller.UserSubjectId!,
            AgentClientId = agentClientId,
            ProposedAt = now,
            ExpiresAt = now + AgentProposals.Lifetime,
            UploadSha256 = upload?.Sha256,
            UploadExpiresAt = upload?.ExpiresAt
        };

        var proposalId = await store.CreateAsync(caller.TenantId, payload,
            new ProposalBefore(before == null ? [] : [before]),
            target is { } r ? $"{r.CkTypeId}/{r.RtId}" : null, cancellationToken);

        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = AgentProposals.ProposalResultText(proposalId, payload.Title) }]
        };
    }

    /// <summary>Runs the pinned call of a confirm token, or refuses it.</summary>
    public async Task<CallToolResult> ExecutePinnedAsync(McpCallerPrincipal caller, string toolName,
        IReadOnlyDictionary<string, JsonElement>? arguments, Func<Task<AgentMandateDecision>> checkMandate,
        ProposalBeforeReader readBefore, Func<Task<CallToolResult>> execute, CancellationToken cancellationToken,
        ProposalUploadReader? readUpload = null)
    {
        CallToolResult Refuse(string code, string message) =>
            AgentMandateFilter.Refusal(toolName, AgentMandateDecision.Refuse(code, message));

        var binding = AgentProposals.ParseBinding(caller.ProposalBinding);
        var agentClientId = caller.Actors is [var actor] ? actor : null;
        if (binding == null || !caller.IsUserPrincipal || caller.RunId != null || agentClientId == null ||
            !caller.HasAgentScope || string.IsNullOrWhiteSpace(caller.TenantId))
        {
            return Refuse(AgentProposals.ProposalMismatch,
                "The confirm token is malformed (octo_proposal, sub, one act, no octo_run, scope octo_agent); refused.");
        }

        // Security Office P2: the actual call is compared with the claim before anything else.
        var actualHash = AgentProposals.Hash(caller.TenantId, toolName, AgentProposals.Canonicalize(arguments));
        if (!string.Equals(actualHash, binding.Value.Hash, StringComparison.Ordinal))
        {
            return Refuse(AgentProposals.ProposalMismatch,
                "A confirm token runs only the pinned call of its proposal; this call differs. Refused.");
        }

        var stored = await store.GetAsync(caller.TenantId, binding.Value.ProposalId, cancellationToken);
        var payload = stored?.Payload;
        if (stored == null || payload == null ||
            !string.Equals(payload.PayloadHash, binding.Value.Hash, StringComparison.Ordinal) ||
            !string.Equals(AgentProposals.Hash(payload.TenantId, payload.ToolName, payload.Arguments), payload.PayloadHash,
                StringComparison.Ordinal) ||
            !string.Equals(payload.TenantId, caller.TenantId, StringComparison.Ordinal) ||
            !string.Equals(payload.UserId, caller.UserSubjectId, StringComparison.Ordinal) ||
            !string.Equals(payload.AgentClientId, agentClientId, StringComparison.Ordinal) ||
            !string.Equals(payload.ToolName, toolName, StringComparison.Ordinal))
        {
            return Refuse(AgentProposals.ProposalMismatch,
                "The confirm token does not match a stored proposal of this tenant, user and agent. Refused.");
        }

        if (stored.Status != AgentProposals.StatusProposed || payload.ExecutingBy != null)
        {
            return Refuse(AgentProposals.ProposalExpired, "The proposal is not open any more (single use). Refused.");
        }

        if (_time.GetUtcNow() > payload.ExpiresAt)
        {
            await store.TryUpdateAsync(caller.TenantId, stored.Id, stored.RtVersion, AgentProposals.StatusRefused,
                Purged(payload) with { OutcomeCode = AgentProposals.ProposalExpired }, caller.UserSubjectId,
                cancellationToken);
            return Refuse(AgentProposals.ProposalExpired, "The proposal expired. Refused.");
        }

        var mandate = await checkMandate();
        if (!mandate.Allowed && mandate.Code != AgentMandateGuard.ProposeRequired)
        {
            await store.TryUpdateAsync(caller.TenantId, stored.Id, stored.RtVersion, AgentProposals.StatusRefused,
                Purged(payload) with { OutcomeCode = AgentProposals.MissingRights, OutcomeSummary = mandate.Code },
                caller.UserSubjectId, cancellationToken);
            return Refuse(AgentProposals.MissingRights,
                $"The agent may not run the pinned call any more ({mandate.Code}: {mandate.Message}). Refused.");
        }

        // AB#10273: a proposal that consumes an upload runs only while that upload exists, has not expired and still
        // holds the bytes the proposal recorded. A call with a transferId but no recorded hash is refused as well.
        var transferId = TransferIdOf(arguments);
        if (transferId != null || payload.UploadSha256 != null)
        {
            var upload = transferId == null || readUpload == null ? null : await readUpload(transferId);
            if (upload == null || payload.UploadSha256 == null || _time.GetUtcNow() > (payload.UploadExpiresAt ?? upload.ExpiresAt))
            {
                await store.TryUpdateAsync(caller.TenantId, stored.Id, stored.RtVersion, AgentProposals.StatusRefused,
                    Purged(payload) with { OutcomeCode = AgentProposals.ProposalExpired }, caller.UserSubjectId,
                    cancellationToken);
                return Refuse(AgentProposals.ProposalExpired,
                    "The uploaded file of the proposal expired or is gone; ask the agent to propose again. Refused.");
            }

            if (!string.Equals(upload.Sha256, payload.UploadSha256, StringComparison.Ordinal))
            {
                await store.TryUpdateAsync(caller.TenantId, stored.Id, stored.RtVersion, AgentProposals.StatusRefused,
                    Purged(payload) with { OutcomeCode = AgentProposals.ProposalStale }, caller.UserSubjectId,
                    cancellationToken);
                return Refuse(AgentProposals.ProposalStale,
                    "The uploaded file of the proposal changed since the proposal was recorded. Refused.");
            }
        }

        var parsed = ParseArguments(payload.Arguments);
        var storedBefore = stored.Before?.Entities ?? [];
        foreach (var entity in storedBefore)
        {
            var now = await readBefore(entity.RtId, entity.CkTypeId, entity.Values.Keys.ToList(),
                AgentProposals.ShapeOf(parsed, out _)?.TenantId);
            if (now.Exists != entity.Exists || now.RtVersion != entity.RtVersion || !SameValues(entity.Values, now.Values))
            {
                await store.TryUpdateAsync(caller.TenantId, stored.Id, stored.RtVersion, AgentProposals.StatusRefused,
                    Purged(payload) with { OutcomeCode = AgentProposals.ProposalStale }, caller.UserSubjectId,
                    cancellationToken);
                return Refuse(AgentProposals.ProposalStale,
                    $"{entity.CkTypeId} '{entity.RtId}' changed since the proposal was recorded. Refused.");
            }
        }

        // Single use: one atomic state change on the record's version; a second confirm loses here.
        var executing = payload with { ExecutingBy = caller.UserSubjectId };
        if (!await store.TryUpdateAsync(caller.TenantId, stored.Id, stored.RtVersion, AgentProposals.StatusProposed,
                executing, null, cancellationToken))
        {
            return Refuse(AgentProposals.ProposalExpired, "The proposal is being executed or was decided. Refused.");
        }

        CallToolResult result;
        // AB#10273: the time the deploy started; an operator report of this deploy can only be later.
        var executedAt = _time.GetUtcNow();
        try
        {
            result = await execute();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            result = Refuse(AgentProposals.ExecutionFailed, $"The pinned call failed ({ex.GetType().Name}).");
        }

        var (succeeded, summary) = Outcome(result);
        var redacted = Shorten(ErrorTextRedactor.Redact(summary));
        var code = succeeded ? null : IsMissingRights(summary) ? AgentProposals.MissingRights : AgentProposals.ExecutionFailed;
        var outcome = succeeded
            ? executing with { OutcomeSummary = AgentProposals.ExecutedSummary }
            : Purged(executing) with { OutcomeCode = code, OutcomeSummary = redacted };
        await SaveOutcomeAsync(caller, stored.Id, succeeded ? AgentProposals.StatusExecuted : AgentProposals.StatusRefused,
            outcome);

        // AB#10273 (Tyr's condition 2): the deploy runs asynchronously in the operator; the recorder writes the chart
        // version it actually installed onto this record once the operator reported it (or says that it did not).
        // Only the pinned deploy of an Application: its affected entity names the workload, and only an Application's
        // report carries the installed version (controller, DeployedChartVersion with LastSuccessfulStatusAt).
        if (succeeded && deployRecorder != null && toolName == DeployWorkloadTool &&
            payload.Affected is [{ RtId.Length: > 0, CkTypeId: AgentDeployOutcomeRecorder.ApplicationType } workload])
        {
            deployRecorder.Track(caller.TenantId!, stored.Id, workload.RtId, workload.CkTypeId, executedAt);
        }

        return succeeded ? result : Refuse(code!, $"The pinned call did not succeed: {redacted}");
    }

    /// <summary>
    ///     Saves the outcome of an executed call. The tenant has changed already, so a failed write never turns the
    ///     result into an error: it is retried once on a version conflict (with the version read again) and otherwise
    ///     logged; the record then keeps <c>ExecutingBy</c> set, which stays closed for every further confirm. It does not
    ///     follow the request's cancellation: a caller that disconnects after the call ran still gets its outcome saved.
    /// </summary>
    private async Task SaveOutcomeAsync(McpCallerPrincipal caller, string proposalId, int status,
        ProposalPayload outcome)
    {
        var cancellationToken = CancellationToken.None;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            try
            {
                var claimed = await store.GetAsync(caller.TenantId!, proposalId, cancellationToken);
                if (claimed == null)
                {
                    break;
                }

                if (await store.TryUpdateAsync(caller.TenantId!, proposalId, claimed.RtVersion, status, outcome,
                        caller.UserSubjectId, cancellationToken))
                {
                    return;
                }
            }
            catch (Exception ex)
            {
                logger?.LogError(ex,
                    "The outcome of confirmed proposal {ProposalId} (tenant {TenantId}) could not be saved; the call ran",
                    proposalId, caller.TenantId);
                return;
            }
        }

        logger?.LogError(
            "The outcome of confirmed proposal {ProposalId} (tenant {TenantId}) could not be saved after a retry; the call ran",
            proposalId, caller.TenantId);
    }

    /// <summary>
    ///     A refused or expired proposal keeps its hash and metadata; its arguments are emptied: the pinned call cannot
    ///     run any more, so nothing keeps the definition it carried. An executed proposal keeps its arguments as the
    ///     audit of the call that ran.
    /// </summary>
    private static ProposalPayload Purged(ProposalPayload payload) =>
        payload with { Arguments = AgentProposals.PurgedArguments };

    /// <summary>Whether a tool result reports success: no <c>isError</c> and no <c>isSuccess: false</c> in its JSON.</summary>
    internal static (bool Succeeded, string? Summary) Outcome(CallToolResult result)
    {
        var text = string.Join("\n", result.Content.OfType<TextContentBlock>().Select(c => c.Text));
        if (result.IsError == true)
        {
            return (false, text);
        }

        try
        {
            if (JsonNode.Parse(text) is JsonObject obj)
            {
                var isSuccess = obj["isSuccess"] ?? obj["IsSuccess"];
                if (isSuccess is JsonValue v && v.TryGetValue<bool>(out var ok) && !ok)
                {
                    // AB#5550: the stable error code goes in front of the message, so a role refusal of the platform
                    // (e.g. DataModelManagementRequired, AB#8529) is classified as MissingRights below.
                    var message = (obj["errorMessage"] ?? obj["ErrorMessage"])?.ToString() ?? text;
                    var code = (obj["errorCode"] ?? obj["ErrorCode"])?.ToString();
                    return (false, string.IsNullOrWhiteSpace(code) ? message : $"{code}: {message}");
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON: no isSuccess flag to read.
        }

        return (true, text);
    }

    /// <summary>
    ///     Whether a failure text says the caller lacked the rights: a permission or 403 wording, or a role requirement of
    ///     the platform - its error codes <c>...ManagementRequired</c>, <c>...AdminRequired</c>, <c>...RoleRequired</c>
    ///     (<c>TenantRoleRequirement</c>, AB#8529) or the message "requires the role".
    /// </summary>
    internal static bool IsMissingRights(string? text) => text != null && MissingRightsPattern().IsMatch(text);

    [GeneratedRegex(@"permission|not authori[sz]ed|unauthori[sz]ed|forbidden|access denied|missing right|no right|\b403\b|\b\w*(?:Management|Admin|Role)Required\b|requires? the (?:tenant )?role",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MissingRightsPattern();

    private static string Shorten(string text) => text.Length > 500 ? text[..500] : text;

    private static string DisplayNameOf(ProposalBeforeEntity? before, string rtId) =>
        before?.Values.TryGetValue("name", out var name) == true && name is JsonValue v && v.ToString() is { Length: > 0 } s
            ? s
            : rtId;

    /// <summary>The tool whose inline content needs a runtimeModel constraint to be proposable (AB#10273).</summary>
    internal const string ImportRuntimeModelTool = "import_runtime_model";

    /// <summary>The inline runtime model argument of <see cref="ImportRuntimeModelTool" />.</summary>
    internal const string InlineContentArgument = "content";

    /// <summary>The call's <c>transferId</c> argument (an uploaded file), or null.</summary>
    internal static string? TransferIdOf(IReadOnlyDictionary<string, JsonElement>? arguments) =>
        arguments != null && arguments.TryGetValue(AgentRuntimeModelCheck.TransferArgument, out var value) &&
        value.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(value.GetString())
            ? value.GetString()
            : null;

    private static Dictionary<string, JsonElement> ParseArguments(string canonical)
    {
        using var document = JsonDocument.Parse(canonical);
        return document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value.Clone());
    }

    private static bool SameValues(IReadOnlyDictionary<string, JsonNode?> stored, IReadOnlyDictionary<string, JsonNode?> now)
    {
        foreach (var (key, value) in stored)
        {
            now.TryGetValue(key, out var current);
            if (!JsonNode.DeepEquals(value, current))
            {
                return false;
            }
        }

        return true;
    }
}
