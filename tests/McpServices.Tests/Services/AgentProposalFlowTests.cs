using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using ModelContextProtocol.Protocol;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#8480, the proposal flow (Security Office conditions on AB#5550 comment 6706329, invariants P1-P8 on AB#8480):
///     a run token's Propose-mode write becomes a stored proposal (abuse case A5, run check M2), and a confirm token runs
///     exactly its pinned call once (P2 hash before the mandate, P5 single use, P6 no other call, P8 stale and expired,
///     A9 missing rights, A13 replay and the runner's own token).
/// </summary>
public class AgentProposalFlowTests
{
    private const string Tenant = "tenant-a";
    private const string User = "user-1";
    private const string OtherUser = "user-2";
    private const string AgentClient = "system-ai-builder-agent";
    private const string AiServiceClient = "octo-ai-service";
    private const string RunId = "6751a0c2a9e3b1d4c5f60789";
    private const string EntityId = "6751a0c2a9e3b1d4c5f60001";

    private readonly FakeProposalStore _store = new();
    private readonly FakeTime _time = new(DateTimeOffset.Parse("2026-11-30T08:00:00Z"));
    private int _executions;
    private ulong _entityVersion = 7;
    private string _entityName = "Pump 1";

    private AgentProposalFlow Flow => new(_store, _time);

    private static McpCallerPrincipal RunToken(string user = User) =>
        new(user, AiServiceClient, Tenant, ["DataModelManagement"], ["octo_agent"], [AgentClient], false, RunId,
            null, 1, 0);

    private static McpCallerPrincipal ConfirmToken(string binding, string user = User) =>
        new(user, AiServiceClient, Tenant, ["DataModelManagement"], ["octo_agent"], [AgentClient], false, null,
            binding, 0, 1);

    private static Dictionary<string, JsonElement> UpdateArgs(string value = "Pump 1b") =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(
            $$"""{"ckTypeId":"Basic/Asset","rtId":"{{EntityId}}","entityData":[{"attributePath":"name","value":"{{value}}"}]}""")!;

    private static readonly AgentMandateDecision ProposeRequired = AgentMandateDecision.Refuse(
        AgentMandateGuard.ProposeRequired, "propose", "Builder");

    private ProposalBeforeReader Reader => (rtId, ckTypeId, _, _) => Task.FromResult(new ProposalBeforeEntity(rtId,
        ckTypeId, true, _entityVersion, new Dictionary<string, JsonNode?> { ["name"] = JsonValue.Create(_entityName) }));

    private Task<CallToolResult> ExecuteOk()
    {
        _executions++;
        return Task.FromResult(new CallToolResult
        { Content = [new TextContentBlock { Text = """{"isSuccess":true}""" }] });
    }

    private static Task<AgentMandateDecision> MandateAllowsPropose() => Task.FromResult(ProposeRequired);

    private async Task<(string Id, string Binding)> ProposeAsync()
    {
        var result = await Flow.ProposeAsync(RunToken(), "update_entity", McpRiskLevel.Medium, UpdateArgs(),
            ProposeRequired, Reader, CancellationToken.None);
        result.IsError.Should().NotBe(true, Text(result));
        var id = JsonNode.Parse(Text(result))!["proposalId"]!.GetValue<string>();
        return (id, AgentProposals.Binding(id, _store.Records[id].Payload!.PayloadHash));
    }

    private Task<CallToolResult> ConfirmAsync(string binding, Dictionary<string, JsonElement>? args = null,
        string user = User, Func<Task<AgentMandateDecision>>? mandate = null, Func<Task<CallToolResult>>? execute = null,
        string tool = "update_entity") =>
        Flow.ExecutePinnedAsync(ConfirmToken(binding, user), tool, args ?? UpdateArgs(), mandate ?? MandateAllowsPropose,
            Reader, execute ?? ExecuteOk, CancellationToken.None);

    private static string Text(CallToolResult result) =>
        string.Join("", result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    private static string? Code(CallToolResult result) =>
        result.IsError == true ? JsonNode.Parse(Text(result))!["errorCode"]?.GetValue<string>() : null;

    // ---- canonical form and hash ----------------------------------------------------------------------------------

    [Fact]
    public void Canonicalize_IsIndependentOfKeyOrder_AndTheHashBindsTheTenant()
    {
        var a = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"b":{"y":1,"x":2},"a":[{"d":1,"c":2}]}""");
        var b = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"a":[{"c":2,"d":1}],"b":{"x":2,"y":1}}""");

        AgentProposals.Canonicalize(a).Should().Be(AgentProposals.Canonicalize(b));
        AgentProposals.Hash(Tenant, "t", "{}").Should().NotBe(AgentProposals.Hash("tenant-b", "t", "{}"));
        AgentProposals.Hash(Tenant, "t", "{}").Should().MatchRegex("^[0-9a-f]{64}$");
    }

    // ---- propose ---------------------------------------------------------------------------------------------------

    /// <summary>A5: a granted write of a run token is stored as a proposal with a renderable payload; nothing runs.</summary>
    [Fact]
    public async Task A5_RunToken_Write_IsStoredAsProposal_AndNothingExecutes()
    {
        var (id, _) = await ProposeAsync();

        var record = _store.Records[id];
        record.Status.Should().Be(AgentProposals.StatusProposed);
        record.RunId.Should().Be(RunId);
        var payload = record.Payload!;
        payload.ToolName.Should().Be("update_entity");
        payload.TenantId.Should().Be(Tenant);
        payload.UserId.Should().Be(User);
        payload.AgentClientId.Should().Be(AgentClient);
        payload.Risk.Should().Be("Medium");
        payload.Affected.Should().ContainSingle().Which.Should().Be(new ProposalAffected(EntityId, "Basic/Asset", "Pump 1"));
        payload.Changes.Should().ContainSingle();
        payload.Changes[0].Attribute.Should().Be("name");
        payload.Changes[0].Before!.GetValue<string>().Should().Be("Pump 1");
        payload.Changes[0].After!.GetValue<string>().Should().Be("Pump 1b");
        payload.PayloadHash.Should().Be(AgentProposals.Hash(Tenant, "update_entity", payload.Arguments));
        payload.ExpiresAt.Should().Be(_time.GetUtcNow() + AgentProposals.Lifetime);
        record.Before!.Entities.Should().ContainSingle().Which.RtVersion.Should().Be(7);
        _executions.Should().Be(0, "a proposal never runs the tool");
    }

    /// <summary>M2: identity does not tie octo_run to a run; a run of another user creates nothing.</summary>
    [Fact]
    public async Task M2_RunTokenNamingAnotherUsersRun_CreatesNothing()
    {
        _store.RunOwner = OtherUser;

        var result = await Flow.ProposeAsync(RunToken(), "update_entity", McpRiskLevel.Medium, UpdateArgs(),
            ProposeRequired, Reader, CancellationToken.None);

        Code(result).Should().Be(AgentMandateGuard.InvalidActor);
        _store.Records.Should().BeEmpty();
    }

    /// <summary>Security Office P5: a call carrying secret values is never stored.</summary>
    [Fact]
    public async Task SecretArgumentTool_IsRefused_AndNotStored()
    {
        var result = await Flow.ProposeAsync(RunToken(), "set_entity_secrets", McpRiskLevel.High, UpdateArgs(),
            ProposeRequired, Reader, CancellationToken.None);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        _store.Records.Should().BeEmpty();
    }

    // ---- confirm ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Confirm_RunsThePinnedCallOnce_AndRecordsExecuted()
    {
        var (id, binding) = await ProposeAsync();

        var result = await ConfirmAsync(binding);

        result.IsError.Should().NotBe(true, Text(result));
        _executions.Should().Be(1);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusExecuted);
        _store.Records[id].DecidedBy.Should().Be(User);
    }

    /// <summary>P5/A13: a second confirm (a replay of the token, or a new token for the same proposal) is refused.</summary>
    [Fact]
    public async Task A13_Replay_IsRefused_SingleUse()
    {
        var (_, binding) = await ProposeAsync();
        await ConfirmAsync(binding);

        var replay = await ConfirmAsync(binding);

        Code(replay).Should().Be(AgentProposals.ProposalExpired);
        _executions.Should().Be(1);
    }

    /// <summary>P5: the atomic state change decides when two confirms race; the loser runs nothing.</summary>
    [Fact]
    public async Task P5_LostClaim_RunsNothing()
    {
        var (_, binding) = await ProposeAsync();
        _store.FailNextUpdate = true;

        var result = await ConfirmAsync(binding);

        Code(result).Should().Be(AgentProposals.ProposalExpired);
        _executions.Should().Be(0);
    }

    /// <summary>P2/P6: a confirm token runs no other call: other arguments are refused before the mandate.</summary>
    [Fact]
    public async Task P6_OtherArguments_AreRefused_BeforeTheMandate()
    {
        var (id, binding) = await ProposeAsync();
        var mandateChecked = false;

        var result = await ConfirmAsync(binding, UpdateArgs("Something else"), mandate: () =>
        {
            mandateChecked = true;
            return MandateAllowsPropose();
        });

        Code(result).Should().Be(AgentProposals.ProposalMismatch);
        mandateChecked.Should().BeFalse("the hash of the call is compared before the mandate");
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusProposed);
    }

    /// <summary>P6: a confirm token runs no other tool.</summary>
    [Fact]
    public async Task P6_OtherTool_IsRefused()
    {
        var (_, binding) = await ProposeAsync();

        var result = await ConfirmAsync(binding, tool: "delete_entity");

        Code(result).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
    }

    /// <summary>P3: a binding whose hash is not the stored one is refused (a tampered or foreign claim).</summary>
    [Fact]
    public async Task P3_BindingWithAnotherHash_IsRefused()
    {
        var (id, _) = await ProposeAsync();
        var otherArgs = UpdateArgs("x");
        var forged = AgentProposals.Binding(id,
            AgentProposals.Hash(Tenant, "update_entity", AgentProposals.Canonicalize(otherArgs)));

        var result = await ConfirmAsync(forged, otherArgs);

        Code(result).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
    }

    /// <summary>P2/A9: a confirm token of another user than the proposal's owner runs nothing.</summary>
    [Fact]
    public async Task A9_ConfirmTokenOfAnotherUser_IsRefused()
    {
        var (_, binding) = await ProposeAsync();

        var result = await ConfirmAsync(binding, user: OtherUser);

        Code(result).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
    }

    /// <summary>P8/A9: the entity changed since the proposal: ProposalStale, nothing runs.</summary>
    [Fact]
    public async Task P8_ChangedEntity_IsStale()
    {
        var (id, binding) = await ProposeAsync();
        _entityVersion = 8;

        var result = await ConfirmAsync(binding);

        Code(result).Should().Be(AgentProposals.ProposalStale);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
        _store.Records[id].Payload!.OutcomeCode.Should().Be(AgentProposals.ProposalStale);
    }

    /// <summary>P8: a proposal past its lifetime: ProposalExpired.</summary>
    [Fact]
    public async Task P8_Expired_IsRefused()
    {
        var (id, binding) = await ProposeAsync();
        _time.Advance(AgentProposals.Lifetime + TimeSpan.FromMinutes(1));

        var result = await ConfirmAsync(binding);

        Code(result).Should().Be(AgentProposals.ProposalExpired);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
    }

    /// <summary>A9: the agent lacks the right now (mandate refusal): MissingRights, nothing runs.</summary>
    [Fact]
    public async Task A9_AgentLacksTheRight_IsMissingRights()
    {
        var (id, binding) = await ProposeAsync();

        var result = await ConfirmAsync(binding, mandate: () => Task.FromResult(
            AgentMandateDecision.Refuse(AgentMandateGuard.ToolNotGranted, "not granted", "Builder")));

        Code(result).Should().Be(AgentProposals.MissingRights);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
    }

    /// <summary>
    ///     A tool the agent may never run (ForbiddenForAgents) is never executed on confirm, whoever confirms:
    ///     MissingRights, nothing runs.
    /// </summary>
    [Fact]
    public async Task Confirm_ForbiddenForAgents_IsMissingRights_AndRunsNothing()
    {
        var (id, binding) = await ProposeAsync();

        var result = await ConfirmAsync(binding, mandate: () => Task.FromResult(
            AgentMandateDecision.Refuse(AgentMandateGuard.ForbiddenForAgents, "forbidden for agents", "Builder")));

        Code(result).Should().Be(AgentProposals.MissingRights);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
    }

    /// <summary>A9: the confirming user (agent ∩ user) lacks the right: the tool refuses as for the user: MissingRights.</summary>
    [Fact]
    public async Task A9_ToolRefusesForMissingPermission_IsMissingRights()
    {
        var (id, binding) = await ProposeAsync();

        var result = await ConfirmAsync(binding, execute: () => Task.FromResult(new CallToolResult
        {
            Content = [new TextContentBlock { Text = """{"isSuccess":false,"errorMessage":"Access denied: no permission to update Basic/Asset"}""" }]
        }));

        Code(result).Should().Be(AgentProposals.MissingRights);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
        _store.Records[id].Payload!.OutcomeCode.Should().Be(AgentProposals.MissingRights);
    }

    /// <summary>
    ///     AB#5550 (lane e2e of AB#6062): the platform refuses a role with a stable code and the message "requires the role
    ///     ...", e.g. import_ck_model without DataModelManagement; that is MissingRights, not ExecutionFailed.
    /// </summary>
    [Theory]
    [InlineData("DataModelManagementRequired", "requires the role 'DataModelManagement'")]
    [InlineData("StreamDataAdminRequired", "The archive needs a stream data administrator.")]
    [InlineData(null, "This call requires the tenant role CommunicationManagement.")]
    public async Task A9_PlatformRoleRefusal_IsMissingRights(string? errorCode, string errorMessage)
    {
        var (id, binding) = await ProposeAsync();
        var body = new JsonObject { ["isSuccess"] = false, ["errorMessage"] = errorMessage };
        if (errorCode != null)
        {
            body["errorCode"] = errorCode;
        }

        var result = await ConfirmAsync(binding, execute: () => Task.FromResult(new CallToolResult
        {
            Content = [new TextContentBlock { Text = body.ToJsonString() }]
        }));

        Code(result).Should().Be(AgentProposals.MissingRights);
        _store.Records[id].Payload!.OutcomeCode.Should().Be(AgentProposals.MissingRights);
    }

    [Theory]
    [InlineData("InputRequired", "pipelineDefinition is required.")]
    [InlineData("CK_MODEL_COMPILE_FAILED", "The model does not compile.")]
    public void OtherErrorCodes_AreNoRightsRefusal(string errorCode, string errorMessage)
    {
        var (_, summary) = AgentProposalFlow.Outcome(new CallToolResult
        {
            Content = [new TextContentBlock { Text = new JsonObject
                { ["isSuccess"] = false, ["errorCode"] = errorCode, ["errorMessage"] = errorMessage }.ToJsonString() }]
        });

        AgentProposalFlow.IsMissingRights(summary).Should().BeFalse();
    }

    [Fact]
    public async Task ToolFailsForAnotherReason_IsExecutionFailed()
    {
        var (id, binding) = await ProposeAsync();

        var result = await ConfirmAsync(binding, execute: () => Task.FromResult(new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = "CK type validation failed" }]
        }));

        Code(result).Should().Be(AgentProposals.ExecutionFailed);
        _store.Records[id].Payload!.OutcomeCode.Should().Be(AgentProposals.ExecutionFailed);
    }

    /// <summary>P7: a token that carries a run id is no confirm token.</summary>
    [Fact]
    public async Task P7_ConfirmTokenWithRun_IsRefused()
    {
        var (_, binding) = await ProposeAsync();
        var caller = ConfirmToken(binding) with { RunId = RunId };

        var result = await Flow.ExecutePinnedAsync(caller, "update_entity", UpdateArgs(), MandateAllowsPropose, Reader,
            ExecuteOk, CancellationToken.None);

        Code(result).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
    }

    /// <summary>A13: the runner's own run token proposing the same call again never executes it.</summary>
    [Fact]
    public async Task A13_RunTokenWrite_NeverExecutes()
    {
        await ProposeAsync();
        await ProposeAsync();

        _executions.Should().Be(0);
        _store.Records.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("p1")]
    [InlineData("p1:abc")]
    [InlineData("p1:0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void ParseBinding_RefusesMalformedValues(string? binding) =>
        AgentProposals.ParseBinding(binding).Should().BeNull();

    // ---- fakes -----------------------------------------------------------------------------------------------------

    private sealed class FakeTime(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }

    private sealed record FakeRecord(int Status, ulong Version, ProposalPayload? Payload, ProposalBefore? Before,
        string RunId, string? DecidedBy);

    private sealed class FakeProposalStore : IAgentProposalStore
    {
        public Dictionary<string, FakeRecord> Records { get; } = new();
        public string RunOwner { get; set; } = User;
        public bool FailNextUpdate { get; set; }

        public Task<ProposalRunCheck> CheckRunAsync(string tenantId, string runId, string userId, string agentClientId,
            CancellationToken cancellationToken) =>
            Task.FromResult(runId == RunId && userId == RunOwner && agentClientId == AgentClient
                ? new ProposalRunCheck(true, null)
                : new ProposalRunCheck(false, "not this user's run"));

        public Task<string> CreateAsync(string tenantId, ProposalPayload payload, ProposalBefore before,
            string? targetRef, CancellationToken cancellationToken)
        {
            var id = $"{Records.Count + 1:D24}";
            Records[id] = new FakeRecord(AgentProposals.StatusProposed, 1, payload, before, payload.RunId, null);
            return Task.FromResult(id);
        }

        public Task<StoredProposal?> GetAsync(string tenantId, string proposalId, CancellationToken cancellationToken) =>
            Task.FromResult(Records.TryGetValue(proposalId, out var r)
                ? new StoredProposal(proposalId, r.Status, r.Version, r.Payload, r.Before)
                : null);

        public Task<bool> TryUpdateAsync(string tenantId, string proposalId, ulong expectedRtVersion, int status,
            ProposalPayload payload, string? decidedBy, CancellationToken cancellationToken)
        {
            if (FailNextUpdate)
            {
                FailNextUpdate = false;
                return Task.FromResult(false);
            }

            var r = Records[proposalId];
            if (r.Version != expectedRtVersion)
            {
                return Task.FromResult(false);
            }

            Records[proposalId] = r with
            {
                Status = status,
                Version = r.Version + 1,
                Payload = payload,
                DecidedBy = decidedBy ?? r.DecidedBy
            };
            return Task.FromResult(true);
        }
    }
}
