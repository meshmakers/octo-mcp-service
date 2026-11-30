using System.Text.Json;
using Meshmakers.Common.Shared;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Services.Infrastructure.Services;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>A stored proposal (a <c>System.Ai/ActionRecord</c>) as the proposal flow reads it.</summary>
/// <param name="Id">The ActionRecord's runtime id (the proposal id).</param>
/// <param name="Status">ActionStatus (0 Proposed, 1 Refused, 2 Executed, 3 Undone).</param>
/// <param name="RtVersion">The record's version, for the atomic state change.</param>
/// <param name="Payload">The stored payload, null when unreadable.</param>
/// <param name="Before">The stored before-values, null when none.</param>
internal sealed record StoredProposal(string Id, int Status, ulong RtVersion, ProposalPayload? Payload,
    ProposalBefore? Before);

/// <summary>The outcome of the run check of a proposing token (Security Office M2).</summary>
/// <param name="Ok">True when the run exists in the tenant, runs for this user through this agent and is open.</param>
/// <param name="Reason">Why not, for the refusal text.</param>
internal sealed record ProposalRunCheck(bool Ok, string? Reason);

/// <summary>
///     Persistence of the proposal flow (AB#8480) on system sessions of the token's own tenant: System.Ai 4.15.0 lets
///     only system sessions write <c>Run</c> and <c>ActionRecord</c>, and hides both from the generic data APIs. Mockable
///     seam of <see cref="AgentProposalFlow" />.
/// </summary>
internal interface IAgentProposalStore
{
    /// <summary>
    ///     Security Office M2: identity does not tie <c>octo_run</c> to a real run, so the run is checked here - it must
    ///     exist in the tenant, carry the user as <c>InitiatorUserId</c>, the agent client as <c>ActorClientId</c>, and be
    ///     Queued or Running.
    /// </summary>
    Task<ProposalRunCheck> CheckRunAsync(string tenantId, string runId, string userId, string agentClientId,
        CancellationToken cancellationToken);

    /// <summary>Inserts the ActionRecord Proposed linked to the run (RecordedIn); returns its runtime id.</summary>
    Task<string> CreateAsync(string tenantId, ProposalPayload payload, ProposalBefore before, string? targetRef,
        CancellationToken cancellationToken);

    /// <summary>Reads a proposal of the tenant; null when there is none with that id.</summary>
    Task<StoredProposal?> GetAsync(string tenantId, string proposalId, CancellationToken cancellationToken);

    /// <summary>
    ///     Writes a new status and payload only when the record still has <paramref name="expectedRtVersion" />
    ///     (one atomic statement); false when another writer came first.
    /// </summary>
    Task<bool> TryUpdateAsync(string tenantId, string proposalId, ulong expectedRtVersion, int status,
        ProposalPayload payload, string? decidedBy, CancellationToken cancellationToken);
}

/// <summary>The repository implementation of <see cref="IAgentProposalStore" />.</summary>
internal sealed class AgentProposalStore(ISystemContext systemContext) : IAgentProposalStore
{
    public const string ActionRecordType = "System.Ai/ActionRecord";
    public const string RunType = "System.Ai/Run";
    public const string RecordedInRole = "System.Ai/RecordedIn";

    private static RtCkId<CkTypeId> ActionRecordTypeId => new(ActionRecordType);
    private static RtCkId<CkTypeId> RunTypeId => new(RunType);

    /// <inheritdoc />
    public async Task<ProposalRunCheck> CheckRunAsync(string tenantId, string runId, string userId,
        string agentClientId, CancellationToken cancellationToken)
    {
        if (!OctoObjectId.TryParse(runId, out var runRtId))
        {
            return new ProposalRunCheck(false, $"octo_run '{runId}' names no run of tenant '{tenantId}'");
        }

        var repository = await systemContext.FindTenantRepositoryAsync(tenantId);
        using var session = await repository.GetSessionAsync(RtSecurityContext.System);
        var run = await repository.GetRtEntityByRtIdAsync(session, new RtEntityId(RunTypeId, runRtId));
        if (run == null)
        {
            return new ProposalRunCheck(false, $"octo_run '{runId}' names no run of tenant '{tenantId}'");
        }

        if (!string.Equals(run.GetAttributeValueOrDefault("InitiatorUserId")?.ToString(), userId, StringComparison.Ordinal))
        {
            return new ProposalRunCheck(false, $"run '{runId}' was not started by the token's user");
        }

        if (!string.Equals(run.GetAttributeValueOrDefault("ActorClientId")?.ToString(), agentClientId,
                StringComparison.Ordinal))
        {
            return new ProposalRunCheck(false, $"run '{runId}' does not run as agent client '{agentClientId}'");
        }

        var status = AgentModel.ToInt(run.GetAttributeValueOrDefault("RunStatus"));
        return status is 0 or 1
            ? new ProposalRunCheck(true, null)
            : new ProposalRunCheck(false, $"run '{runId}' is not running");
    }

    /// <inheritdoc />
    public async Task<string> CreateAsync(string tenantId, ProposalPayload payload, ProposalBefore before,
        string? targetRef, CancellationToken cancellationToken)
    {
        var repository = await systemContext.FindTenantRepositoryAsync(tenantId);
        var record = new RtEntity { RtId = OctoObjectId.GenerateNewId(), CkTypeId = ActionRecordTypeId };
        record.SetAttributeValue("ToolName", AttributeValueTypesDto.String, payload.ToolName);
        if (targetRef != null)
        {
            record.SetAttributeValue("TargetRef", AttributeValueTypesDto.String, targetRef);
        }

        record.SetAttributeValue("ChangeKind", AttributeValueTypesDto.Enum, AgentProposals.ChangeKindOf(payload.ToolName));
        record.SetAttributeValue("BeforeState", AttributeValueTypesDto.String,
            JsonSerializer.Serialize(before, AgentProposals.JsonOptions));
        record.SetAttributeValue("AfterState", AttributeValueTypesDto.String,
            JsonSerializer.Serialize(payload, AgentProposals.JsonOptions));
        record.SetAttributeValue("UndoKind", AttributeValueTypesDto.Enum, 1); // Manual
        record.SetAttributeValue("ActionReason", AttributeValueTypesDto.String, payload.Description);
        record.SetAttributeValue("ActionStatus", AttributeValueTypesDto.Enum, AgentProposals.StatusProposed);

        var association = AssociationUpdateInfo.CreateInsert(new RtEntityId(ActionRecordTypeId, record.RtId),
            new RtEntityId(RunTypeId, OctoObjectId.Parse(payload.RunId)),
            new RtCkId<CkAssociationRoleId>(RecordedInRole));

        using var session = await repository.GetSessionAsync(RtSecurityContext.System);
        await ApplyAsync(repository, session, [EntityUpdateInfo<RtEntity>.CreateInsert(ActionRecordTypeId, record)],
            [association]);
        return record.RtId.ToString();
    }

    /// <inheritdoc />
    public async Task<StoredProposal?> GetAsync(string tenantId, string proposalId, CancellationToken cancellationToken)
    {
        if (!OctoObjectId.TryParse(proposalId, out var rtId))
        {
            return null;
        }

        var repository = await systemContext.FindTenantRepositoryAsync(tenantId);
        using var session = await repository.GetSessionAsync(RtSecurityContext.System);
        var record = await repository.GetRtEntityByRtIdAsync(session, new RtEntityId(ActionRecordTypeId, rtId));
        if (record == null)
        {
            return null;
        }

        return new StoredProposal(proposalId, AgentModel.ToInt(record.GetAttributeValueOrDefault("ActionStatus")),
            record.RtVersion, Deserialize<ProposalPayload>(record.GetAttributeValueOrDefault("AfterState")),
            Deserialize<ProposalBefore>(record.GetAttributeValueOrDefault("BeforeState")));
    }

    /// <inheritdoc />
    public async Task<bool> TryUpdateAsync(string tenantId, string proposalId, ulong expectedRtVersion, int status,
        ProposalPayload payload, string? decidedBy, CancellationToken cancellationToken)
    {
        var repository = await systemContext.FindTenantRepositoryAsync(tenantId);
        var rtId = OctoObjectId.Parse(proposalId);
        var update = new RtEntity { RtId = rtId, CkTypeId = ActionRecordTypeId };
        update.SetAttributeValue("ActionStatus", AttributeValueTypesDto.Enum, status);
        update.SetAttributeValue("AfterState", AttributeValueTypesDto.String,
            JsonSerializer.Serialize(payload, AgentProposals.JsonOptions));
        if (decidedBy != null)
        {
            update.SetAttributeValue("DecidedBy", AttributeValueTypesDto.String, decidedBy);
        }

        using var session = await repository.GetSessionAsync(RtSecurityContext.System);
        try
        {
            await ApplyAsync(repository, session,
                [EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(ActionRecordTypeId, rtId), update, expectedRtVersion)],
                []);
            return true;
        }
        catch (Exception ex) when (ex is RtVersionConflictException or ProposalConflictException)
        {
            return false;
        }
    }

    private sealed class ProposalConflictException(string message) : Exception(message);

    private static T? Deserialize<T>(object? value) where T : class
    {
        if (value is not string text || string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<T>(text, AgentProposals.JsonOptions);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static async Task ApplyAsync(ITenantRepository repository, IOctoSession session,
        IReadOnlyList<IEntityUpdateInfo<RtEntity>> updates, IReadOnlyList<AssociationUpdateInfo> associations)
    {
        session.StartTransaction();
        var result = new OperationResult();
        try
        {
            await repository.ApplyChangesAsync(session, updates, associations, result);
            if (result.HasErrors || result.HasFatalErrors)
            {
                await session.AbortTransactionAsync();
                if (result.GetMessages().Contains("version", StringComparison.OrdinalIgnoreCase))
                {
                    throw new ProposalConflictException(result.GetMessages());
                }

                throw new InvalidOperationException($"The proposal write was refused: {result.GetMessages()}");
            }

            await session.CommitTransactionAsync();
        }
        catch
        {
            try
            {
                await session.AbortTransactionAsync();
            }
            catch (Exception)
            {
                // The original exception is the one to report.
            }

            throw;
        }
    }
}
