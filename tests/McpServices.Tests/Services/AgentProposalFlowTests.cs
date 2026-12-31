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

    private ProposalBeforeReader Reader => (rtId, ckTypeId, _, _) =>
    {
        _beforeReads++;
        return Task.FromResult(new ProposalBeforeEntity(rtId, ckTypeId, true, _entityVersion,
            new Dictionary<string, JsonNode?> { ["name"] = JsonValue.Create(_entityName) }));
    };

    private static readonly IReadOnlyCollection<string> NoSecretParameters = [];

    private static readonly ProposalSecretPaths NoSecretPaths = (_, _, _) =>
        Task.FromResult<IReadOnlyList<string>?>([]);

    private int _beforeReads;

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
            ProposeRequired, Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None);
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
            ProposeRequired, Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None);

        Code(result).Should().Be(AgentMandateGuard.InvalidActor);
        _store.Records.Should().BeEmpty();
    }

    /// <summary>Security Office P5: a call carrying secret values is never stored.</summary>
    [Fact]
    public async Task SecretArgumentTool_IsRefused_AndNotStored()
    {
        var result = await Flow.ProposeAsync(RunToken(), "set_entity_secrets", McpRiskLevel.High, UpdateArgs(),
            ProposeRequired, Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None);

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

    /// <summary>A before-value recorded as isSet only: an unchanged entity passes the confirm, a changed one is stale.</summary>
    [Theory]
    [InlineData(7ul, true, null)]
    [InlineData(8ul, true, AgentProposals.ProposalStale)]
    [InlineData(7ul, false, AgentProposals.ProposalStale)]
    public async Task MaskedBeforeValue_ConfirmStillDetectsAChange(ulong versionAtConfirm, bool setAtConfirm,
        string? expectedCode)
    {
        ProposalBeforeReader Masked(ulong version, bool isSet) => (rtId, ckTypeId, _, _) =>
            Task.FromResult(new ProposalBeforeEntity(rtId, ckTypeId, true, version,
                new Dictionary<string, JsonNode?> { ["name"] = new JsonObject { ["isSet"] = isSet } }));

        var proposed = await Flow.ProposeAsync(RunToken(), "update_entity", McpRiskLevel.Medium, UpdateArgs(),
            ProposeRequired, Masked(7, true), NoSecretParameters, NoSecretPaths, CancellationToken.None);
        var id = JsonNode.Parse(Text(proposed))!["proposalId"]!.GetValue<string>();
        var payload = _store.Records[id].Payload!;
        payload.Changes[0].Before!.ToJsonString().Should().Be("{\"isSet\":true}");
        payload.Affected.Should().ContainSingle().Which.DisplayName.Should().Be(EntityId, "a masked name is not shown");

        var result = await Flow.ExecutePinnedAsync(ConfirmToken(AgentProposals.Binding(id, payload.PayloadHash)),
            "update_entity", UpdateArgs(), MandateAllowsPropose, Masked(versionAtConfirm, setAtConfirm), ExecuteOk,
            CancellationToken.None);

        Code(result).Should().Be(expectedCode);
        _executions.Should().Be(expectedCode == null ? 1 : 0);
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

    /// <summary>
    ///     A13: the runner presents its own run token (octo_run, no octo_proposal) on the pinned path with the exact call
    ///     of an open proposal: no confirm credential, so the execute delegate is never reached and the proposal stays
    ///     open.
    /// </summary>
    [Fact]
    public async Task A13_RunToken_OnThePinnedPath_NeverExecutes()
    {
        var (id, binding) = await ProposeAsync();

        var withoutBinding = await Flow.ExecutePinnedAsync(RunToken(), "update_entity", UpdateArgs(),
            MandateAllowsPropose, Reader, ExecuteOk, CancellationToken.None);
        var runTokenWithBinding = await Flow.ExecutePinnedAsync(RunToken() with { ProposalBinding = binding },
            "update_entity", UpdateArgs(), MandateAllowsPropose, Reader, ExecuteOk, CancellationToken.None);

        Code(withoutBinding).Should().Be(AgentProposals.ProposalMismatch);
        Code(runTokenWithBinding).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusProposed);
    }

    // ---- what a proposal never stores (Security Office P5, review of PR 114) -----------------------------------------

    private const string Canary = "canary-secret-6062";

    private Task<CallToolResult> ProposeWith(string tool, string argumentsJson,
        IReadOnlyCollection<string>? secretParameters = null, ProposalSecretPaths? secretPaths = null) =>
        Flow.ProposeAsync(RunToken(), tool, McpRiskLevel.Medium,
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argumentsJson), ProposeRequired, Reader,
            secretParameters ?? NoSecretParameters, secretPaths ?? NoSecretPaths, CancellationToken.None);

    private string StoredText() => JsonSerializer.Serialize(_store.Records.Values.Select(r => new { r.Payload, r.Before }));

    /// <summary>
    ///     A tool with a secret parameter (its schema description starts with SENSITIVE:) is never stored: the canary
    ///     value appears nowhere in the store.
    /// </summary>
    [Theory]
    [InlineData("add_client_credentials_client", "clientSecret")]
    [InlineData("add_oauth_identity_provider", "clientSecret")]
    [InlineData("create_user", "password")]
    [InlineData("update_client_secret", "valueEncrypted")]
    [InlineData("create_agent", "clientSecret")]
    public async Task P5_ToolWithASecretParameter_IsRefused_AndNothingIsStored(string tool, string parameter)
    {
        var result = await ProposeWith(tool, $$"""{"{{parameter}}":"{{Canary}}","name":"x"}""", [parameter]);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(result).Should().Contain(parameter).And.NotContain(Canary);
        _store.Records.Should().BeEmpty();
        StoredText().Should().NotContain(Canary);
    }

    /// <summary>A tool whose schema cannot be read (null) is refused, fail closed.</summary>
    [Fact]
    public async Task P5_ToolWithoutAReadableSchema_IsRefused()
    {
        var result = await Flow.ProposeAsync(RunToken(), "update_entity", McpRiskLevel.Medium, UpdateArgs(),
            ProposeRequired, Reader, null, NoSecretPaths, CancellationToken.None);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        _store.Records.Should().BeEmpty();
    }

    /// <summary>
    ///     A secret attribute written through a generic entity tool (update_entity, create_entity) is never stored; an
    ///     unresolvable type is refused too (its secret attributes are unknown).
    /// </summary>
    [Theory]
    [InlineData("update_entity", true)]
    [InlineData("create_entity", false)]
    public async Task P5_SecretAttributeInEntityData_IsRefused_AndNothingIsStored(string tool, bool withRtId)
    {
        var target = withRtId ? $"\"rtId\":\"{EntityId}\"," : string.Empty;
        var args = $$"""{{{target}}"ckTypeId":"Basic/Asset","entityData":[{"attributePath":"name","value":"Pump"},{"attributePath":"apiKey","value":"{{Canary}}"}]}""";
        IReadOnlyList<string>? asked = null;

        var result = await ProposeWith(tool, args, secretPaths: (type, attributes, _) =>
        {
            asked = attributes;
            return Task.FromResult<IReadOnlyList<string>?>(attributes.Where(a => a == "apiKey").ToList());
        });

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(result).Should().Contain("apiKey").And.NotContain(Canary);
        asked.Should().BeEquivalentTo("name", "apiKey");
        _store.Records.Should().BeEmpty();

        var unresolved = await ProposeWith(tool, args,
            secretPaths: (_, _, _) => Task.FromResult<IReadOnlyList<string>?>(null));
        Code(unresolved).Should().Be(AgentMandateGuard.ProposeRequired);
        _store.Records.Should().BeEmpty();
    }

    /// <summary>
    ///     Product decision (security rating Low): a pipeline definition (the weaker pipeline SENSITIVE prefix,
    ///     no secret parameter) stays proposable.
    /// </summary>
    [Fact]
    public async Task PipelineDefinition_StaysProposable()
    {
        var result = await ProposeWith("deploy_pipeline",
            """{"adapterId":"a1","pipelineId":"p1","pipelineDefinition":"triggers: []"}""");

        result.IsError.Should().NotBe(true, Text(result));
        _store.Records.Should().ContainSingle().Which.Value.Payload!.ToolName.Should().Be("deploy_pipeline");
    }

    // ---- key casing and ambiguous calls (Security Office, review of PR 114) ------------------------------------------

    /// <summary>
    ///     The target and the changes are read whatever the key casing, so the card shows the entity and the stale check
    ///     runs: a change of the entity after the proposal is ProposalStale.
    /// </summary>
    [Fact]
    public async Task KeyCasing_TargetAndChangesAreRead_AndTheStaleCheckRuns()
    {
        var args = $$"""{"CkTypeId":"Basic/Asset","RtId":"{{EntityId}}","EntityData":[{"AttributePath":"name","Value":"Pump 1b"}]}""";
        var result = await ProposeWith("update_entity", args);
        var id = JsonNode.Parse(Text(result))!["proposalId"]!.GetValue<string>();
        var payload = _store.Records[id].Payload!;

        payload.Affected.Should().ContainSingle().Which.RtId.Should().Be(EntityId);
        payload.Changes.Should().ContainSingle().Which.Attribute.Should().Be("name");
        _store.Records[id].Before!.Entities.Should().ContainSingle();

        _entityVersion = 8;
        var confirm = await Flow.ExecutePinnedAsync(ConfirmToken(AgentProposals.Binding(id, payload.PayloadHash)),
            "update_entity", JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(args), MandateAllowsPropose,
            Reader, ExecuteOk, CancellationToken.None);

        Code(confirm).Should().Be(AgentProposals.ProposalStale);
        _executions.Should().Be(0);
    }

    /// <summary>Keys that differ only in casing, or the same attribute twice, cannot be shown unambiguously: refused.</summary>
    [Theory]
    [InlineData("""{"ckTypeId":"Basic/Asset","rtId":"6751a0c2a9e3b1d4c5f60001","RtId":"6751a0c2a9e3b1d4c5f60002","entityData":[]}""")]
    [InlineData("""{"ckTypeId":"Basic/Asset","rtId":"6751a0c2a9e3b1d4c5f60001","entityData":[{"attributePath":"name","AttributePath":"state","value":1}]}""")]
    [InlineData("""{"ckTypeId":"Basic/Asset","rtId":"6751a0c2a9e3b1d4c5f60001","entityData":[{"attributePath":"name","value":"a"},{"attributePath":"Name","value":"b"}]}""")]
    [InlineData("""{"ckTypeId":"Basic/Asset","rtId":"6751a0c2a9e3b1d4c5f60001","entityData":[{"value":"no path"}]}""")]
    [InlineData("""{"ckTypeId":"Basic/Asset","rtId":"6751a0c2a9e3b1d4c5f60001","entityData":{"attributePath":"name"}}""")]
    [InlineData("""{"rtId":"6751a0c2a9e3b1d4c5f60001","entityData":[{"attributePath":"name","value":"a"}]}""")]
    [InlineData("""{"ckTypeId":7,"rtId":"6751a0c2a9e3b1d4c5f60001"}""")]
    public async Task AmbiguousCall_IsRefused_AndNothingIsStored(string args)
    {
        var result = await ProposeWith("update_entity", args);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(result).Should().Contain("cannot be shown unambiguously");
        _store.Records.Should().BeEmpty();
        _beforeReads.Should().Be(0);
    }

    /// <summary>
    ///     A call that clears secret attributes is never proposed: the card shows no secret, so it could not show that a
    ///     stored credential is cleared. An empty or null list is no clear and stays proposable.
    /// </summary>
    [Theory]
    [InlineData("""["password"]""", false)]
    [InlineData("""["Password","token"]""", false)]
    [InlineData("""[]""", true)]
    [InlineData("null", true)]
    public async Task ClearSecretAttributes_IsNeverProposed(string cleared, bool proposable)
    {
        var args = $$"""{"ckTypeId":"Basic/Asset","rtId":"{{EntityId}}","entityData":[],"clearSecretAttributes":{{cleared}}}""";

        var result = await ProposeWith("update_entity", args);

        if (proposable)
        {
            _store.Records.Should().ContainSingle();
            return;
        }

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(result).Should().Contain("clears secret attributes");
        _store.Records.Should().BeEmpty();
        _beforeReads.Should().Be(0);
    }

    /// <summary>A call naming another tenant than the run's is refused before any lookup in that tenant.</summary>
    [Theory]
    [InlineData("tenant-b", false)]
    [InlineData("Tenant-A", true)]
    public async Task CallNamingAnotherTenant_IsRefused_BeforeAnyLookup(string tenantId, bool proposable)
    {
        var args = $$"""{"tenantId":"{{tenantId}}","ckTypeId":"Basic/Asset","rtId":"{{EntityId}}","entityData":[{"attributePath":"name","value":"x"}]}""";
        var secretLookups = 0;

        var result = await ProposeWith("update_entity", args, secretPaths: (_, _, _) =>
        {
            secretLookups++;
            return Task.FromResult<IReadOnlyList<string>?>([]);
        });

        if (proposable)
        {
            _store.Records.Should().ContainSingle();
            return;
        }

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(result).Should().Contain("another tenant");
        _store.Records.Should().BeEmpty();
        _beforeReads.Should().Be(0);
        secretLookups.Should().Be(0);
    }

    // ---- confirm: tampering, tenants, outcome --------------------------------------------------------------------------

    /// <summary>
    ///     A stored record whose arguments were changed after it was recorded (a write through another API) no longer
    ///     matches its own hash: ProposalMismatch, nothing runs.
    /// </summary>
    [Fact]
    public async Task TamperedStoredArguments_AreRefused()
    {
        var (id, binding) = await ProposeAsync();
        var record = _store.Records[id];
        var tampered = AgentProposals.Canonicalize(UpdateArgs("Tampered"));
        _store.Records[id] = record with { Payload = record.Payload! with { Arguments = tampered } };

        var result = await ConfirmAsync(binding, UpdateArgs("Tampered"));
        var withOriginal = await ConfirmAsync(binding);

        Code(result).Should().Be(AgentProposals.ProposalMismatch);
        Code(withOriginal).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
    }

    /// <summary>A confirm token of tenant B for a proposal of tenant A runs nothing.</summary>
    [Fact]
    public async Task ConfirmTokenOfAnotherTenant_IsRefused()
    {
        var (id, binding) = await ProposeAsync();
        var otherTenant = ConfirmToken(binding) with { TenantId = "tenant-b" };
        var bindingForB = AgentProposals.Binding(id,
            AgentProposals.Hash("tenant-b", "update_entity", AgentProposals.Canonicalize(UpdateArgs())));

        var sameBinding = await Flow.ExecutePinnedAsync(otherTenant, "update_entity", UpdateArgs(), MandateAllowsPropose,
            Reader, ExecuteOk, CancellationToken.None);
        var rebound = await Flow.ExecutePinnedAsync(otherTenant with { ProposalBinding = bindingForB }, "update_entity",
            UpdateArgs(), MandateAllowsPropose, Reader, ExecuteOk, CancellationToken.None);

        Code(sameBinding).Should().Be(AgentProposals.ProposalMismatch);
        Code(rebound).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusProposed);
    }

    /// <summary>A stored payload naming another agent client or another tenant than the token is refused.</summary>
    [Theory]
    [InlineData("other-agent", Tenant)]
    [InlineData(AgentClient, "tenant-b")]
    public async Task StoredPayloadOfAnotherAgentOrTenant_IsRefused(string agentClient, string tenant)
    {
        var (id, binding) = await ProposeAsync();
        var record = _store.Records[id];
        _store.Records[id] = record with { Payload = record.Payload! with { AgentClientId = agentClient, TenantId = tenant } };

        var result = await ConfirmAsync(binding);

        Code(result).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
    }

    /// <summary>
    ///     L7: the stale check runs after the mandate check, right before the single-use claim: a change made while the
    ///     mandate is checked is still detected.
    /// </summary>
    [Fact]
    public async Task L7_ChangeDuringTheMandateCheck_IsStale()
    {
        var (_, binding) = await ProposeAsync();

        var result = await ConfirmAsync(binding, mandate: () =>
        {
            _entityVersion = 9;
            return MandateAllowsPropose();
        });

        Code(result).Should().Be(AgentProposals.ProposalStale);
        _executions.Should().Be(0);
    }

    /// <summary>
    ///     Known limitation (Security Office, low, AB#10157): a proposal of a tool that names no entity records no
    ///     before-values; a confirm runs exactly the pinned definition, once, and nothing else.
    /// </summary>
    [Fact]
    public async Task NonEntityProposal_RunsExactlyThePinnedDefinition_Once()
    {
        const string args = """{"adapterId":"a1","pipelineId":"p1","pipelineDefinition":"triggers: []"}""";
        var result = await ProposeWith("deploy_pipeline", args);
        var id = JsonNode.Parse(Text(result))!["proposalId"]!.GetValue<string>();
        var binding = AgentProposals.Binding(id, _store.Records[id].Payload!.PayloadHash);
        _store.Records[id].Before!.Entities.Should().BeEmpty();

        var other = await Flow.ExecutePinnedAsync(ConfirmToken(binding), "deploy_pipeline",
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(args.Replace("triggers: []", "triggers: [x]")),
            MandateAllowsPropose, Reader, ExecuteOk, CancellationToken.None);
        var pinned = await Flow.ExecutePinnedAsync(ConfirmToken(binding), "deploy_pipeline",
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(args), MandateAllowsPropose, Reader, ExecuteOk,
            CancellationToken.None);

        Code(other).Should().Be(AgentProposals.ProposalMismatch);
        pinned.IsError.Should().NotBe(true, Text(pinned));
        _executions.Should().Be(1);
    }

    /// <summary>
    ///     The call has run, so a failing outcome write never turns the result into an error; the record stays closed
    ///     (executingBy set) for every further confirm.
    /// </summary>
    [Fact]
    public async Task OutcomeWriteThrows_TheExecutedResultIsStillReturned_AndTheRecordStaysClosed()
    {
        var (id, binding) = await ProposeAsync();
        _store.ThrowAfterClaim = true;

        var result = await ConfirmAsync(binding);
        _store.ThrowAfterClaim = false;
        var again = await ConfirmAsync(binding);

        result.IsError.Should().NotBe(true, Text(result));
        _executions.Should().Be(1);
        _store.Records[id].Payload!.ExecutingBy.Should().Be(User);
        Code(again).Should().Be(AgentProposals.ProposalExpired);
        _executions.Should().Be(1);
    }

    /// <summary>
    ///     The caller disconnects (its request is cancelled) after the pinned call ran: the outcome is still saved, the
    ///     record ends Executed and is not left open.
    /// </summary>
    [Fact]
    public async Task CallerCancelsAfterTheCallRan_TheOutcomeIsStillSaved()
    {
        var (id, binding) = await ProposeAsync();
        using var request = new CancellationTokenSource();

        var result = await Flow.ExecutePinnedAsync(ConfirmToken(binding), "update_entity", UpdateArgs(),
            MandateAllowsPropose, Reader, async () =>
            {
                var ran = await ExecuteOk();
                await request.CancelAsync();
                return ran;
            }, request.Token);

        result.IsError.Should().NotBe(true, Text(result));
        _executions.Should().Be(1);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusExecuted);
    }

    /// <summary>A version conflict on the outcome write is retried once with the version read again.</summary>
    [Fact]
    public async Task OutcomeWriteVersionConflict_IsRetriedOnce()
    {
        var (id, binding) = await ProposeAsync();
        _store.FailUpdateAfterClaim = 1;

        var result = await ConfirmAsync(binding);

        result.IsError.Should().NotBe(true, Text(result));
        _store.Records[id].Status.Should().Be(AgentProposals.StatusExecuted);
    }

    /// <summary>
    ///     The outcome summary is a fixed marker on success (never the tool's result) and the redacted error text on
    ///     failure; a refused proposal keeps its hash, its arguments are emptied.
    /// </summary>
    [Fact]
    public async Task OutcomeSummary_IsFixedOnSuccess_RedactedOnFailure_AndRefusedArgumentsArePurged()
    {
        var (ok, okBinding) = await ProposeAsync();
        await ConfirmAsync(okBinding, execute: () =>
        {
            _executions++;
            return Task.FromResult(new CallToolResult
            { Content = [new TextContentBlock { Text = $$"""{"isSuccess":true,"token":"{{Canary}}"}""" }] });
        });
        _store.Records[ok].Payload!.OutcomeSummary.Should().Be(AgentProposals.ExecutedSummary);
        _store.Records[ok].Payload!.Arguments.Should().NotBe(AgentProposals.PurgedArguments, "an executed call is audited");

        _entityName = "Pump 2";
        var (failed, failedBinding) = await ProposeAsync();
        var result = await ConfirmAsync(failedBinding, execute: () => Task.FromResult(new CallToolResult
        {
            IsError = true,
            Content = [new TextContentBlock { Text = "Call failed. Authorization: Bearer " + Canary }]
        }));

        Code(result).Should().Be(AgentProposals.ExecutionFailed);
        Text(result).Should().NotContain(Canary);
        var payload = _store.Records[failed].Payload!;
        payload.OutcomeSummary.Should().NotContain(Canary);
        payload.Arguments.Should().Be(AgentProposals.PurgedArguments);
        payload.PayloadHash.Should().MatchRegex("^[0-9a-f]{64}$");
    }

    /// <summary>
    ///     A MissingRights outcome purges the stored arguments like every other refusal, on both paths: the mandate
    ///     refuses before the call (the agent lost the right) and the call itself refuses for a missing permission.
    ///     Hash and metadata stay.
    /// </summary>
    [Fact]
    public async Task MissingRightsProposals_ArePurged()
    {
        var (mandateRefused, mandateBinding) = await ProposeAsync();
        var mandateResult = await ConfirmAsync(mandateBinding, mandate: () => Task.FromResult(
            AgentMandateDecision.Refuse(AgentMandateGuard.ToolNotGranted, "not granted", "Builder")));

        _entityName = "Pump 2";
        var (toolRefused, toolBinding) = await ProposeAsync();
        var toolResult = await ConfirmAsync(toolBinding, execute: () => Task.FromResult(new CallToolResult
        {
            Content = [new TextContentBlock { Text = """{"isSuccess":false,"errorMessage":"Access denied: no permission to update Basic/Asset"}""" }]
        }));

        Code(mandateResult).Should().Be(AgentProposals.MissingRights);
        Code(toolResult).Should().Be(AgentProposals.MissingRights);
        foreach (var id in new[] { mandateRefused, toolRefused })
        {
            var payload = _store.Records[id].Payload!;
            _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
            payload.OutcomeCode.Should().Be(AgentProposals.MissingRights);
            payload.Arguments.Should().Be(AgentProposals.PurgedArguments);
            payload.PayloadHash.Should().MatchRegex("^[0-9a-f]{64}$");
            payload.Title.Should().NotBeNullOrEmpty();
        }
    }

    /// <summary>Expired and stale proposals keep their hash and metadata; their arguments are emptied.</summary>
    [Fact]
    public async Task ExpiredAndStaleProposals_ArePurged()
    {
        var (expired, expiredBinding) = await ProposeAsync();
        _time.Advance(AgentProposals.Lifetime + TimeSpan.FromMinutes(1));
        await ConfirmAsync(expiredBinding);

        var (stale, staleBinding) = await ProposeAsync();
        _entityVersion = 8;
        await ConfirmAsync(staleBinding);

        foreach (var id in new[] { expired, stale })
        {
            _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
            _store.Records[id].Payload!.Arguments.Should().Be(AgentProposals.PurgedArguments);
            _store.Records[id].Payload!.Title.Should().NotBeNullOrEmpty();
        }
    }

    /// <summary>
    ///     A10 (AB#5550, MCP's part): a proposal holds no token. The run token's raw value is not known to the flow; the
    ///     stored payload and before-values carry neither the canary token of the caller nor the confirm binding.
    /// </summary>
    [Fact]
    public async Task A10_StoredProposal_HoldsNoTokenOrBinding()
    {
        var (id, binding) = await ProposeAsync();
        await ConfirmAsync(binding);

        var stored = StoredText();
        stored.Should().NotContain(binding).And.NotContain("eyJ").And.NotContain("Bearer");
        _store.Records[id].Payload!.UserId.Should().Be(User);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("p1")]
    [InlineData("p1:abc")]
    [InlineData("p1:0123456789ABCDEF0123456789abcdef0123456789abcdef0123456789abcdef")]
    public void ParseBinding_RefusesMalformedValues(string? binding) =>
        AgentProposals.ParseBinding(binding).Should().BeNull();

    // ---- AB#10273: a call admitted by a grant that pins an entity ---------------------------------------------------

    private const string AppId = "68b200000000000000000001";

    private static Dictionary<string, JsonElement> DeployArgs(string workloadId = AppId) =>
        new() { ["workloadId"] = JsonSerializer.SerializeToElement(workloadId) };

    private static AgentMandateDecision PinnedDecision(string chartVersion = "3.5.90") =>
        AgentMandateDecision.Refuse(AgentMandateGuard.ProposeRequired, "propose", "System Builder") with
        {
            Pinned = new AgentPinnedEntity(AppId, "System.Communication/Application", "Data App",
                new Dictionary<string, string> { ["ChartName"] = "octo-mesh-demo-app", ["ChartVersion"] = chartVersion })
        };

    private async Task<(string Id, string Binding)> ProposeDeployAsync()
    {
        var result = await Flow.ProposeAsync(RunToken(), "deploy_workload", McpRiskLevel.High, DeployArgs(),
            PinnedDecision(), Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None);
        result.IsError.Should().NotBe(true, Text(result));
        var id = JsonNode.Parse(Text(result))!["proposalId"]!.GetValue<string>();
        return (id, AgentProposals.Binding(id, _store.Records[id].Payload!.PayloadHash));
    }

    /// <summary>
    ///     AB#10273 (Tyr condition 4): the card of a deploy of the pinned Application names the Application, the chart and
    ///     the version, and the Application is the proposal's affected entity (its version is recorded for the stale check).
    /// </summary>
    [Fact]
    public async Task PinnedDeploy_CardNamesApplicationChartAndVersion_AndRecordsTheEntity()
    {
        var (id, _) = await ProposeDeployAsync();

        var payload = _store.Records[id].Payload!;
        payload.Title.Should().Be("Deploy System.Communication/Application 'Data App' (chart octo-mesh-demo-app 3.5.90)");
        payload.Description.Should().Contain("ChartVersion = 3.5.90").And.Contain(AppId);
        payload.Affected.Should().ContainSingle()
            .Which.Should().Be(new ProposalAffected(AppId, "System.Communication/Application", "Data App"));
        payload.Risk.Should().Be("High");
        _store.Records[id].Before!.Entities.Should().ContainSingle().Which.RtId.Should().Be(AppId);
        _executions.Should().Be(0);
    }

    /// <summary>AB#10273: the Application changed after the proposal (new version): ProposalStale, nothing runs.</summary>
    [Fact]
    public async Task PinnedDeploy_ApplicationChangedSinceTheProposal_IsStale()
    {
        var (id, binding) = await ProposeDeployAsync();
        _entityVersion = 8;

        var result = await ConfirmAsync(binding, DeployArgs(), tool: "deploy_workload",
            mandate: () => Task.FromResult(PinnedDecision()));

        Code(result).Should().Be(AgentProposals.ProposalStale);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
    }

    /// <summary>
    ///     AB#10273 abuse case 2 and 4 at confirm: the real mandate guard runs again on the confirm token and re-reads the
    ///     Application; a ChartVersion changed after the proposal (also without a new entity version on the card) refuses
    ///     the confirm with MissingRights (ArgumentConstraintViolated), nothing runs.
    /// </summary>
    [Fact]
    public async Task PinnedDeploy_TamperedAtConfirm_IsRefusedByTheGuard()
    {
        var tenant = new AgentMandateTestTenant(Tenant) { WriteMode = 0 };
        var constraint = "{\"arguments\":{\"workloadId\":\"" + AppId + "\"},\"entity\":{\"idArgument\":\"workloadId\"," +
                         "\"ckTypeId\":\"System.Communication/Application\",\"attributes\":{\"ChartVersion\":\"3.5.90\"}}}";
        tenant.AddConstrainedAgent("System Builder", AgentClient, 2, ("deploy_workload", 2, constraint));
        var app = new Meshmakers.Octo.Runtime.Contracts.RepositoryEntities.RtEntity
        {
            RtId = Meshmakers.Octo.ConstructionKit.Contracts.OctoObjectId.Parse(AppId),
            CkTypeId = new Meshmakers.Octo.ConstructionKit.Contracts.RtCkId<Meshmakers.Octo.ConstructionKit.Contracts.CkTypeId>(
                "System.Communication/Application")
        };
        app.SetAttributeValue("ChartVersion", Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.AttributeValueTypesDto.String, "3.5.90");
        tenant.AddEntity(app);

        Task<AgentMandateDecision> Guard(McpCallerPrincipal caller) => AgentMandateGuard.CheckAsync(caller,
            "deploy_workload", McpRiskLevel.High, _ => Task.FromResult(tenant.Repository.Object),
            () => tenant.CkCache.Object, DeployArgs());

        (await Guard(RunToken())).Code.Should().Be(AgentMandateGuard.ProposeRequired, "untouched it is proposable");
        var (id, binding) = await ProposeDeployAsync();
        app.SetAttributeValue("ChartVersion", Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects.AttributeValueTypesDto.String, "");

        var result = await ConfirmAsync(binding, DeployArgs(), tool: "deploy_workload",
            mandate: () => Guard(ConfirmToken(binding)));

        Code(result).Should().Be(AgentProposals.MissingRights);
        Text(result).Should().Contain(AgentMandateGuard.ArgumentConstraintViolated);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
    }

    // ---- AB#10273: uploads and runtime model imports ------------------------------------------------------------------

    private ProposalUpload? _upload = new(new string('a', 64), DateTimeOffset.Parse("2026-11-30T08:30:00Z"));

    private ProposalUploadReader UploadReader => _ => Task.FromResult(_upload);

    private static Dictionary<string, JsonElement> UploadArgs() =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"transferId":"t-1"}""")!;

    private async Task<(string Id, string Binding)> ProposeUploadAsync()
    {
        var result = await Flow.ProposeAsync(RunToken(), "import_ck_model", McpRiskLevel.Medium, UploadArgs(),
            ProposeRequired, Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None, UploadReader);
        result.IsError.Should().NotBe(true, Text(result));
        var id = JsonNode.Parse(Text(result))!["proposalId"]!.GetValue<string>();
        return (id, AgentProposals.Binding(id, _store.Records[id].Payload!.PayloadHash));
    }

    private Task<CallToolResult> ConfirmUploadAsync(string binding) =>
        Flow.ExecutePinnedAsync(ConfirmToken(binding), "import_ck_model", UploadArgs(), MandateAllowsPropose, Reader,
            ExecuteOk, CancellationToken.None, UploadReader);

    /// <summary>AB#10273: a proposal of a call with a transferId records the upload's content hash and expiry.</summary>
    [Fact]
    public async Task Upload_ProposalRecordsHashAndExpiry_AndTheConfirmRunsWhileUnchanged()
    {
        var (id, binding) = await ProposeUploadAsync();

        _store.Records[id].Payload!.UploadSha256.Should().Be(new string('a', 64));
        _store.Records[id].Payload!.UploadExpiresAt.Should().Be(DateTimeOffset.Parse("2026-11-30T08:30:00Z"));
        Code(await ConfirmUploadAsync(binding)).Should().BeNull();
        _executions.Should().Be(1);
    }

    /// <summary>AB#10273: an upload whose content changed after the proposal is not run (the hash binds the file).</summary>
    [Fact]
    public async Task Upload_ChangedAtConfirm_IsStale()
    {
        var (id, binding) = await ProposeUploadAsync();
        _upload = _upload! with { Sha256 = new string('b', 64) };

        Code(await ConfirmUploadAsync(binding)).Should().Be(AgentProposals.ProposalStale);
        _executions.Should().Be(0);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
    }

    /// <summary>AB#10273: the upload lifetime is checked at confirm: an expired upload refuses before anything runs.</summary>
    [Fact]
    public async Task Upload_ExpiredAtConfirm_IsExpired()
    {
        var (_, binding) = await ProposeUploadAsync();
        _time.Advance(TimeSpan.FromMinutes(31));

        Code(await ConfirmUploadAsync(binding)).Should().Be(AgentProposals.ProposalExpired);
        _executions.Should().Be(0);
    }

    /// <summary>AB#10273: an upload that is gone at confirm (another session, swept) refuses with ProposalExpired.</summary>
    [Fact]
    public async Task Upload_GoneAtConfirm_IsExpired()
    {
        var (_, binding) = await ProposeUploadAsync();
        _upload = null;

        Code(await ConfirmUploadAsync(binding)).Should().Be(AgentProposals.ProposalExpired);
        _executions.Should().Be(0);
    }

    /// <summary>AB#10273: a call whose upload cannot be read is never stored as a proposal.</summary>
    [Fact]
    public async Task Upload_MissingAtPropose_IsNotProposable()
    {
        _upload = null;

        var result = await Flow.ProposeAsync(RunToken(), "import_ck_model", McpRiskLevel.Medium, UploadArgs(),
            ProposeRequired, Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None, UploadReader);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        _store.Records.Should().BeEmpty();
    }

    /// <summary>
    ///     AB#10273: the card of an import admitted by a runtimeModel constraint lists every entity (type, name, rtId) and
    ///     the pipeline count; the inline content is part of the hashed arguments, so a changed file is another call.
    /// </summary>
    [Fact]
    public async Task RuntimeModelImport_CardListsTypesNamesAndPipelineCount_AndTheHashBindsTheContent()
    {
        var summary = new AgentRuntimeModelSummary([
            new AgentRuntimeModelEntity("68c000000000000000000001", "System.Communication/DataFlow", "Readings"),
            new AgentRuntimeModelEntity("68c000000000000000000002", "System.Communication/Pipeline", "Store readings")
        ]);
        var args = AgentRuntimeModelGrantTests.ImportArgs(AgentRuntimeModelGrantTests.Model());

        var result = await Flow.ProposeAsync(RunToken(), "import_runtime_model", McpRiskLevel.Medium, args,
            ProposeRequired with { RuntimeModel = summary }, Reader, NoSecretParameters, NoSecretPaths,
            CancellationToken.None, UploadReader);
        var id = JsonNode.Parse(Text(result))!["proposalId"]!.GetValue<string>();
        var payload = _store.Records[id].Payload!;

        payload.Title.Should().Be("Import runtime model: 1 DataFlow, 1 Pipeline (1 pipeline(s))");
        payload.Description.Should().Contain("System.Communication/Pipeline 'Store readings' (68c000000000000000000002)");
        payload.Affected.Select(a => a.DisplayName).Should().Equal("Readings", "Store readings");
        payload.UploadSha256.Should().BeNull("inline content needs no upload binding");

        var tampered = AgentRuntimeModelGrantTests.ImportArgs(AgentRuntimeModelGrantTests.Model() + "\n# changed\n");
        var confirm = await Flow.ExecutePinnedAsync(ConfirmToken(AgentProposals.Binding(id, payload.PayloadHash)),
            "import_runtime_model", tampered, MandateAllowsPropose, Reader, ExecuteOk, CancellationToken.None,
            UploadReader);
        Code(confirm).Should().Be(AgentProposals.ProposalMismatch);
        _executions.Should().Be(0);
    }

    /// <summary>
    ///     AB#10273 (Kassandra round 1): inline runtime model content without a runtimeModel constraint could carry a
    ///     secret attribute, and the proposal stores the call as sent; such a call is refused and nothing is stored.
    /// </summary>
    [Fact]
    public async Task InlineRuntimeModel_WithoutRuntimeModelConstraint_IsRefused_AndNotStored()
    {
        var args = AgentRuntimeModelGrantTests.ImportArgs(AgentRuntimeModelGrantTests.Model());

        var result = await Flow.ProposeAsync(RunToken(), "import_runtime_model", McpRiskLevel.Medium, args,
            ProposeRequired, Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None, UploadReader);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(result).Should().Contain("runtimeModel constraint");
        _store.Records.Should().BeEmpty();
    }

    /// <summary>AB#10305 follow-up: decoy rtId/ckTypeId next to a pinned deploy cannot replace the pinned card.</summary>
    [Fact]
    public async Task PinnedDeploy_WithADecoyTarget_IsRefused_AndNotStored()
    {
        var args = DeployArgs();
        args["rtId"] = JsonSerializer.SerializeToElement("68c000000000000000000009");
        args["ckTypeId"] = JsonSerializer.SerializeToElement("Demo/Reading");

        var result = await Flow.ProposeAsync(RunToken(), "deploy_workload", McpRiskLevel.High, args,
            PinnedDecision(), Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(result).Should().Contain("another entity than the one its grant pins");
        _store.Records.Should().BeEmpty();
    }

    /// <summary>
    ///     AB#10305 follow-up (Kassandra): the pinned rtId with another type, or changes or a type without a target next to
    ///     a pinned deploy, are refused as well; the card is always the pinned one.
    /// </summary>
    [Theory]
    [InlineData("sameIdOtherType")]
    [InlineData("typeWithEntityData")]
    public async Task PinnedDeploy_WithTheSameIdButAnotherTypeOrWithChanges_IsRefused(string variant)
    {
        var args = DeployArgs();
        if (variant == "sameIdOtherType")
        {
            args["rtId"] = JsonSerializer.SerializeToElement(AppId);
            args["ckTypeId"] = JsonSerializer.SerializeToElement("System.Communication/Pipeline");
        }
        else
        {
            args["ckTypeId"] = JsonSerializer.SerializeToElement("System.Communication/Application");
            args["entityData"] = JsonSerializer.SerializeToElement(new[]
            {
                new { ckTypeId = "System.Communication/Application", attributes = new[] { new { attributeName = "Hostname", value = "x.example.test" } } }
            });
        }

        var result = await Flow.ProposeAsync(RunToken(), "deploy_workload", McpRiskLevel.High, args,
            PinnedDecision(), Reader, NoSecretParameters, NoSecretPaths, CancellationToken.None);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        _store.Records.Should().BeEmpty();
    }

    /// <summary>AB#10305 follow-up: decoy target arguments next to an admitted runtime model are refused.</summary>
    [Fact]
    public async Task RuntimeModelImport_WithADecoyTarget_IsRefused_AndNotStored()
    {
        var summary = new AgentRuntimeModelSummary([
            new AgentRuntimeModelEntity("68c000000000000000000001", "System.Communication/DataFlow", "Readings")
        ]);
        var args = AgentRuntimeModelGrantTests.ImportArgs(AgentRuntimeModelGrantTests.Model());
        args["rtId"] = JsonSerializer.SerializeToElement("68c000000000000000000009");
        args["ckTypeId"] = JsonSerializer.SerializeToElement("Demo/Reading");

        var result = await Flow.ProposeAsync(RunToken(), "import_runtime_model", McpRiskLevel.Medium, args,
            ProposeRequired with { RuntimeModel = summary }, Reader, NoSecretParameters, NoSecretPaths,
            CancellationToken.None, UploadReader);

        Code(result).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(result).Should().Contain("next to the runtime model its grant admitted");
        _store.Records.Should().BeEmpty();
    }

    /// <summary>
    ///     AB#10305 follow-up: an admitted inline runtime model that sets a secret attribute is refused, because the file
    ///     is stored as sent; an unresolved type refuses too (fail closed).
    /// </summary>
    [Fact]
    public async Task RuntimeModelImport_SettingASecretAttribute_IsRefused_AndNotStored()
    {
        var summary = new AgentRuntimeModelSummary([
            new AgentRuntimeModelEntity("68c000000000000000000001", "System.Communication/Pipeline", "Store readings",
                ["Name", "Password"])
        ]);
        var args = AgentRuntimeModelGrantTests.ImportArgs(AgentRuntimeModelGrantTests.Model());
        ProposalSecretPaths secretPassword = (_, attributes, _) =>
            Task.FromResult<IReadOnlyList<string>?>(attributes.Where(a => a == "Password").ToList());
        ProposalSecretPaths unresolved = (_, _, _) => Task.FromResult<IReadOnlyList<string>?>(null);

        var secret = await Flow.ProposeAsync(RunToken(), "import_runtime_model", McpRiskLevel.Medium, args,
            ProposeRequired with { RuntimeModel = summary }, Reader, NoSecretParameters, secretPassword,
            CancellationToken.None, UploadReader);
        var unknown = await Flow.ProposeAsync(RunToken(), "import_runtime_model", McpRiskLevel.Medium, args,
            ProposeRequired with { RuntimeModel = summary }, Reader, NoSecretParameters, unresolved,
            CancellationToken.None, UploadReader);

        Code(secret).Should().Be(AgentMandateGuard.ProposeRequired);
        Text(secret).Should().Contain("Password");
        Code(unknown).Should().Be(AgentMandateGuard.ProposeRequired);
        _store.Records.Should().BeEmpty();
    }

    // ---- fakes -----------------------------------------------------------------------------------------------------

    // ---- AB#10273 (Tyr's condition 2): the installed chart version goes into the ActionRecord -------------------------

    private sealed class RecordingRecorder : IAgentDeployOutcomeRecorder
    {
        public List<(string TenantId, string ProposalId, string RtId, string CkTypeId)> Tracked { get; } = [];

        public void Track(string tenantId, string proposalId, string workloadRtId, string workloadCkTypeId,
            DateTimeOffset confirmedAt) => Tracked.Add((tenantId, proposalId, workloadRtId, workloadCkTypeId));
    }

    [Fact]
    public async Task ConfirmedDeploy_IsTracked_ForTheInstalledChartVersion()
    {
        var recorder = new RecordingRecorder();
        var (id, binding) = await ProposeDeployAsync();

        var result = await new AgentProposalFlow(_store, _time, null, recorder).ExecutePinnedAsync(
            ConfirmToken(binding), "deploy_workload", DeployArgs(), MandateAllowsPropose, Reader, ExecuteOk,
            CancellationToken.None);

        result.IsError.Should().NotBe(true, Text(result));
        recorder.Tracked.Should().ContainSingle().Which.Should()
            .Be((Tenant, id, AppId, "System.Communication/Application"));
    }

    [Fact]
    public async Task ConfirmedDeploy_IsTracked_WithTheTimeBeforeTheCallRan()
    {
        var recorder = new RecordingTimedRecorder();
        var (_, binding) = await ProposeDeployAsync();
        var before = _time.GetUtcNow();

        await new AgentProposalFlow(_store, _time, null, recorder).ExecutePinnedAsync(ConfirmToken(binding),
            "deploy_workload", DeployArgs(), MandateAllowsPropose, Reader, () =>
            {
                _time.Advance(TimeSpan.FromSeconds(30)); // the call itself takes time; the operator may report meanwhile
                return ExecuteOk();
            }, CancellationToken.None);

        recorder.ConfirmedAt.Should().Be(before);
    }

    [Fact]
    public async Task PinnedDeployOfAnotherWorkloadType_IsNotTracked()
    {
        var recorder = new RecordingRecorder();
        var (id, binding) = await ProposeDeployAsync();
        var record = _store.Records[id];
        _store.Records[id] = record with
        {
            Payload = record.Payload! with
            {
                Affected = [new ProposalAffected(AppId, "System.Communication/Adapter", "Mesh Adapter")]
            }
        };

        await new AgentProposalFlow(_store, _time, null, recorder).ExecutePinnedAsync(ConfirmToken(binding),
            "deploy_workload", DeployArgs(), MandateAllowsPropose, Reader, ExecuteOk, CancellationToken.None);

        recorder.Tracked.Should().BeEmpty("only an Application's report carries the installed version");
    }

    private sealed class RecordingTimedRecorder : IAgentDeployOutcomeRecorder
    {
        public DateTimeOffset? ConfirmedAt { get; private set; }

        public void Track(string tenantId, string proposalId, string workloadRtId, string workloadCkTypeId,
            DateTimeOffset confirmedAt) => ConfirmedAt = confirmedAt;
    }

    [Fact]
    public async Task RefusedOrFailedDeploy_IsNotTracked()
    {
        var recorder = new RecordingRecorder();
        var (_, binding) = await ProposeDeployAsync();

        await new AgentProposalFlow(_store, _time, null, recorder).ExecutePinnedAsync(ConfirmToken(binding),
            "deploy_workload", DeployArgs(), MandateAllowsPropose, Reader,
            () => Task.FromResult(new CallToolResult
            {
                IsError = true, Content = [new TextContentBlock { Text = "deploy failed" }]
            }), CancellationToken.None);

        recorder.Tracked.Should().BeEmpty("only an executed deploy installs anything");
    }

    [Fact]
    public async Task Recorder_WritesTheInstalledVersion_OntoTheExecutedRecord()
    {
        var (id, binding) = await ProposeDeployAsync();
        (await ConfirmAsync(binding, DeployArgs(), tool: "deploy_workload")).IsError.Should().NotBe(true);
        var confirmed = _time.GetUtcNow();
        var recorder = new AgentDeployOutcomeRecorder(_store, (_, _, _, _) =>
                Task.FromResult<WorkloadDeployReport?>(new WorkloadDeployReport(2, confirmed.AddSeconds(11),
                    "0.1.261201005", "octo-mesh-demo-app", null)),
            _time);

        await recorder.RecordAsync(new AgentDeployOutcomeRecorder.TrackedDeploy(Tenant, id, AppId,
            "System.Communication/Application", confirmed), CancellationToken.None);

        var record = _store.Records[id];
        record.Status.Should().Be(AgentProposals.StatusExecuted);
        record.Payload!.InstalledChartVersion.Should().Be("0.1.261201005");
        record.Payload.OutcomeSummary.Should().Be("Executed; installed chart octo-mesh-demo-app 0.1.261201005");
    }

    [Fact]
    public async Task Recorder_WithoutAReportInTime_SaysSo_AndRecordsNoVersion()
    {
        var (id, binding) = await ProposeDeployAsync();
        (await ConfirmAsync(binding, DeployArgs(), tool: "deploy_workload")).IsError.Should().NotBe(true);
        // The confirm lies further back than the timeout, so the first Pending read ends the wait.
        var confirmed = _time.GetUtcNow() - AgentDeployOutcomeRecorder.Timeout - TimeSpan.FromSeconds(1);
        var recorder = new AgentDeployOutcomeRecorder(_store, (_, _, _, _) =>
                Task.FromResult<WorkloadDeployReport?>(new WorkloadDeployReport(1, null, null, "octo-mesh-demo-app",
                    null)),
            _time);

        await recorder.RecordAsync(new AgentDeployOutcomeRecorder.TrackedDeploy(Tenant, id, AppId,
            "System.Communication/Application", confirmed), CancellationToken.None);

        _store.Records[id].Payload!.InstalledChartVersion.Should().BeNull();
        _store.Records[id].Payload!.OutcomeSummary.Should().Contain("no installed chart version within 120 s");
    }

    // Kassandra round 1 (set 2): the record-side abuse cases of the recorder.

    private async Task<(string Id, DateTimeOffset Confirmed)> ExecutedDeployAsync()
    {
        var (id, binding) = await ProposeDeployAsync();
        (await ConfirmAsync(binding, DeployArgs(), tool: "deploy_workload")).IsError.Should().NotBe(true);
        return (id, _time.GetUtcNow());
    }

    private AgentDeployOutcomeRecorder RecorderReading(params WorkloadDeployReport?[] reports)
    {
        var next = 0;
        return new AgentDeployOutcomeRecorder(_store, (_, _, _, _) =>
                Task.FromResult(reports[Math.Min(next++, reports.Length - 1)]),
            _time, pollInterval: TimeSpan.Zero);
    }

    [Fact]
    public async Task Recorder_PollsUntilThisDeploysReport_SkippingPendingAndThePreviousDeploy()
    {
        var (id, confirmed) = await ExecutedDeployAsync();
        var recorder = RecorderReading(
            new WorkloadDeployReport(1, confirmed.AddMinutes(-5), "0.1.1", "octo-mesh-demo-app", null),
            new WorkloadDeployReport(2, confirmed.AddMinutes(-5), "0.1.1", "octo-mesh-demo-app", null),
            new WorkloadDeployReport(2, confirmed.AddSeconds(9), "0.1.2", "octo-mesh-demo-app", null));

        await recorder.RecordAsync(new AgentDeployOutcomeRecorder.TrackedDeploy(Tenant, id, AppId,
            AgentDeployOutcomeRecorder.ApplicationType, confirmed), CancellationToken.None);

        _store.Records[id].Payload!.InstalledChartVersion.Should().Be("0.1.2", "the previous deploy's 0.1.1 never counts");
    }

    [Fact]
    public async Task Recorder_LeavesStatusAndDecidedByAlone_AndRetriesAVersionConflict()
    {
        var (id, confirmed) = await ExecutedDeployAsync();
        var before = _store.Records[id];
        _store.FailNextUpdate = true;

        await RecorderReading(new WorkloadDeployReport(2, confirmed.AddSeconds(5), "0.1.2", "octo-mesh-demo-app", null))
            .RecordAsync(new AgentDeployOutcomeRecorder.TrackedDeploy(Tenant, id, AppId,
                AgentDeployOutcomeRecorder.ApplicationType, confirmed), CancellationToken.None);

        var after = _store.Records[id];
        after.Payload!.InstalledChartVersion.Should().Be("0.1.2", "a version conflict is retried");
        after.Status.Should().Be(AgentProposals.StatusExecuted);
        after.DecidedBy.Should().Be(before.DecidedBy);
        after.Payload.ExecutingBy.Should().Be(before.Payload!.ExecutingBy);
    }

    [Fact]
    public async Task Recorder_NeverWritesOntoARecordThatIsNotExecuted()
    {
        var (id, confirmed) = await ExecutedDeployAsync();
        _store.Records[id] = _store.Records[id] with { Status = AgentProposals.StatusRefused };
        var payload = _store.Records[id].Payload;

        await RecorderReading(new WorkloadDeployReport(2, confirmed.AddSeconds(5), "0.1.2", "octo-mesh-demo-app", null))
            .RecordAsync(new AgentDeployOutcomeRecorder.TrackedDeploy(Tenant, id, AppId,
                AgentDeployOutcomeRecorder.ApplicationType, confirmed), CancellationToken.None);

        _store.Records[id].Payload.Should().BeSameAs(payload);
        _store.Records[id].Status.Should().Be(AgentProposals.StatusRefused);
    }

    [Fact]
    public async Task Recorder_AFailedReadIsRetried_AndThisDeploysReportIsRecorded()
    {
        var (id, confirmed) = await ExecutedDeployAsync();
        var calls = 0;
        var recorder = new AgentDeployOutcomeRecorder(_store, (_, _, _, _) =>
                ++calls == 1
                    ? throw new InvalidOperationException("database hiccup")
                    : Task.FromResult<WorkloadDeployReport?>(new WorkloadDeployReport(2, confirmed.AddSeconds(7),
                        "0.1.2", "octo-mesh-demo-app", null)),
            _time, pollInterval: TimeSpan.Zero);

        await recorder.RecordAsync(new AgentDeployOutcomeRecorder.TrackedDeploy(Tenant, id, AppId,
            AgentDeployOutcomeRecorder.ApplicationType, confirmed), CancellationToken.None);

        calls.Should().Be(2);
        _store.Records[id].Payload!.InstalledChartVersion.Should().Be("0.1.2");
    }

    [Fact]
    public async Task Recorder_AFailedReadIsRetried_AndAPersistentFailureIsNamed()
    {
        var (id, _) = await ExecutedDeployAsync();
        var confirmed = _time.GetUtcNow() - AgentDeployOutcomeRecorder.Timeout - TimeSpan.FromSeconds(1);
        var recorder = new AgentDeployOutcomeRecorder(_store,
            (_, _, _, _) => throw new InvalidOperationException("database unavailable"), _time,
            pollInterval: TimeSpan.Zero);

        await recorder.RecordAsync(new AgentDeployOutcomeRecorder.TrackedDeploy(Tenant, id, AppId,
            AgentDeployOutcomeRecorder.ApplicationType, confirmed), CancellationToken.None);

        _store.Records[id].Payload!.InstalledChartVersion.Should().BeNull();
        _store.Records[id].Payload!.OutcomeSummary.Should().Contain("could not be read");
    }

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
        public bool ThrowAfterClaim { get; set; }
        public int FailUpdateAfterClaim { get; set; }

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

        public Task<StoredProposal?> GetAsync(string tenantId, string proposalId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (Records.TryGetValue(proposalId, out var claimed) && claimed.Payload?.ExecutingBy != null && ThrowAfterClaim)
            {
                throw new InvalidOperationException("store unavailable");
            }

            return Task.FromResult(Records.TryGetValue(proposalId, out var r)
                ? new StoredProposal(proposalId, r.Status, r.Version, r.Payload, r.Before)
                : null);
        }

        public Task<bool> TryUpdateAsync(string tenantId, string proposalId, ulong expectedRtVersion, int status,
            ProposalPayload payload, string? decidedBy, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (FailNextUpdate)
            {
                FailNextUpdate = false;
                return Task.FromResult(false);
            }

            var r = Records[proposalId];
            if (r.Payload?.ExecutingBy != null && FailUpdateAfterClaim > 0)
            {
                FailUpdateAfterClaim--;
                Records[proposalId] = r with { Version = r.Version + 1 };
                return Task.FromResult(false);
            }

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
