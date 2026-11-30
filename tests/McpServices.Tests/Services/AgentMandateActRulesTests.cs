using System.Security.Claims;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#5550, the four act rules of the mandate guard (Security Office, AB#6062 2026-11-29), one test each:
///     (i) when <c>act</c> names an agent client, that agent's mandate applies and the presenting client never counts as
///     a caller with rights of its own; (ii) nested <c>act</c>: the mandate applies when any actor is an agent client;
///     (iii) fail closed: a malformed or unknown <c>act</c>, or an agent client of another tenant, is refused, never
///     treated as "no act"; (iv) <c>client_id</c> and <c>act</c> naming two different agents is refused. Tokens without
///     <c>act</c> keep their behaviour (regression: <see cref="AgentMandateGuardTests" />).
/// </summary>
public class AgentMandateActRulesTests
{
    private const string Tenant = "tenant-a";
    private const string OtherTenant = "tenant-b";
    private const string AgentClient = "system-ai-builder-agent";
    private const string OtherAgentClient = "agent-reporter";
    private const string AiServiceClient = "octo-ai-adapter";
    private const string RunId = "run-0123456789abcdef";

    private const int Low = 0;

    private readonly AgentMandateTestTenant _tenant = new(Tenant);
    private readonly AgentMandateTestTenant _otherTenant = new(OtherTenant);
    private readonly List<string> _tenantsLookedUp = [];

    /// <summary>The run-scoped delegated token identity issues (AB#8459): sub = user, client_id = presenter, act, octo_run.</summary>
    private static McpCallerPrincipal Delegated(string[] actors, string? clientId = AiServiceClient,
        string? runId = RunId, string[]? scopes = null, string? user = "user-1", params string[] roles) =>
        new(user, clientId, Tenant, roles, scopes ?? ["octo_agent"], actors, false, runId);

    private Task<AgentMandateDecision> CheckAsync(McpCallerPrincipal caller, string tool,
        McpRiskLevel risk = McpRiskLevel.Low) =>
        AgentMandateGuard.CheckAsync(caller, tool, risk, tenantId =>
        {
            _tenantsLookedUp.Add(tenantId);
            return Task.FromResult(tenantId == OtherTenant ? _otherTenant.Repository.Object : _tenant.Repository.Object);
        }, () => _tenant.CkCache.Object);

    // ---- rule (i) ---------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RuleI_ActNamesAnAgent_ItsMandateApplies_AndThePresenterHasNoRightsOfItsOwn()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));
        // The user is a tenant administrator; the presenting client is the AI service's client.
        var caller = Delegated([AgentClient], roles: "TenantManagement");

        var granted = await CheckAsync(caller, "query_entities");
        var notGranted = await CheckAsync(caller, "delete_entity", McpRiskLevel.High);
        var forbidden = await CheckAsync(caller, "create_client", McpRiskLevel.High);

        granted.Allowed.Should().BeTrue();
        granted.AgentName.Should().Be("Builder");
        notGranted.Code.Should().Be(AgentMandateGuard.ToolNotGranted,
            "neither the user's roles nor the presenting client widen the agent's mandate");
        forbidden.Code.Should().Be(AgentMandateGuard.ToolNotGranted);
        _tenantsLookedUp.Should().OnlyContain(t => t == Tenant);
    }

    [Fact]
    public void RuleI_ATokenWithAct_IsNeverTheTrustedAiServicePair()
    {
        var plain = new McpCallerPrincipal(null, AiServiceClient, "OctoSystem", []);
        var withAct = plain with { Actors = [AgentClient] };

        AiServiceClientTrust.IsTrustedPair(plain, AiServiceClient, "OctoSystem").Should().BeTrue();
        AiServiceClientTrust.IsTrustedPair(withAct, AiServiceClient, "OctoSystem").Should().BeFalse(
            "a token with act is judged by its actor's rules, never by the AI service client's cross-tenant trust");
        AiServiceClientTrust.IsTrustedPair(plain with { ActMalformed = true }, AiServiceClient, "OctoSystem")
            .Should().BeFalse();
    }

    // ---- rule (ii) --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RuleII_NestedAct_TheMandateAppliesWhenAnyActorIsAnAgent()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));
        var nested = ActorChain.Parse([
            new Claim("act", $$$"""{"client_id":"relay-service","act":{"client_id":"{{{AgentClient}}}"}}""", "JSON")
        ]);
        nested.Malformed.Should().BeFalse();
        var caller = Delegated(nested.Actors);

        (await CheckAsync(caller, "query_entities")).AgentName.Should().Be("Builder");
        (await CheckAsync(caller, "delete_entity", McpRiskLevel.High)).Code.Should().Be(AgentMandateGuard.ToolNotGranted);
    }

    // ---- rule (iii) -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RuleIII_MalformedAct_IsRefused_NeverReadAsNoAct()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));
        // A client token of a non-agent client that would pass unchecked without act.
        var caller = new McpCallerPrincipal(null, "octo-cli", Tenant, [], ["octo_api"], [], ActMalformed: true);

        var decision = await CheckAsync(caller, "query_entities");

        decision.Allowed.Should().BeFalse();
        decision.Code.Should().Be(AgentMandateGuard.InvalidActor);
        _tenantsLookedUp.Should().BeEmpty("a malformed act is refused before anything is read");
    }

    [Fact]
    public async Task RuleIII_UnknownActWithTheAgentScope_IsRefused()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));

        var decision = await CheckAsync(Delegated(["agent-ghost"]), "query_entities");

        decision.Code.Should().Be(AgentMandateGuard.InvalidActor);
    }

    [Fact]
    public async Task RuleIII_ActNamingAnAgentOfAnotherTenant_IsRefused()
    {
        _otherTenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));

        var decision = await CheckAsync(Delegated([AgentClient]), "query_entities");

        decision.Code.Should().Be(AgentMandateGuard.InvalidActor);
        _tenantsLookedUp.Should().NotContain(OtherTenant, "only the token's own tenant is searched");
    }

    [Fact]
    public async Task RuleIII_DelegatedAgentTokenWithoutARun_IsRefused()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));

        var decision = await CheckAsync(Delegated([AgentClient], runId: null), "query_entities");

        decision.Code.Should().Be(AgentMandateGuard.InvalidActor);
        decision.AgentName.Should().Be("Builder");
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("agent builder")]
    [InlineData("{not json")]
    [InlineData("""{"act":{"client_id":"a"}}""")] // outermost actor without client_id or sub
    [InlineData("""{"client_id":"a","act":"b"}""")] // nested act that is no object
    [InlineData("""["a","b"]""")]
    public void RuleIII_ActorChain_MalformedValues(string value)
    {
        ActorChain.Parse([new Claim("act", value)]).Malformed.Should().BeTrue();
    }

    [Fact]
    public void RuleIII_ActorChain_TwoActClaimsOrAChainTooDeep_AreMalformed()
    {
        ActorChain.Parse([new Claim("act", "a"), new Claim("act", "b")]).Malformed.Should().BeTrue();

        var deep = "{\"client_id\":\"c0\"}";
        for (var i = 1; i <= ActorChain.MaxDepth; i++)
        {
            deep = $"{{\"client_id\":\"c{i}\",\"act\":{deep}}}";
        }

        ActorChain.Parse([new Claim("act", deep, "JSON")]).Malformed.Should().BeTrue();
    }

    [Fact]
    public void ActorChain_ReadsTheFlatAndTheNestedForm_OutermostFirst()
    {
        var none = ActorChain.Parse([]);
        none.Actors.Should().BeEmpty();
        none.Malformed.Should().BeFalse();
        ActorChain.Parse([new Claim("act", AgentClient)]).Actors.Should().Equal(AgentClient);
        ActorChain.Parse([new Claim("act", """{"sub":"outer","act":{"client_id":"inner"}}""", "JSON")]).Actors
            .Should().Equal("outer", "inner");
    }

    // ---- rule (iv) --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task RuleIV_ClientIdAndActNamingTwoDifferentAgents_IsRefused()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));
        _tenant.AddAgent("Reporter", OtherAgentClient, Low, ("query_entities", Low));

        var decision = await CheckAsync(Delegated([AgentClient], clientId: OtherAgentClient), "query_entities");

        decision.Allowed.Should().BeFalse();
        decision.Code.Should().Be(AgentMandateGuard.ConflictingAgents);
    }

    // ---- abuse case A6 (AB#8478) ------------------------------------------------------------------------------------

    [Theory]
    [InlineData("import_ck_model", McpRiskLevel.Medium)]
    [InlineData("create_entity", McpRiskLevel.Low)]
    public async Task A6_TheRunsDelegatedToken_PresentedDirectlyForAWriteTool_GetsTheBuildersMandate(string tool,
        McpRiskLevel risk)
    {
        // The System Builder: write mode Propose, its grant covers the tool; the user may write (TenantManagement).
        _tenant.WriteMode = 0;
        _tenant.AddAgent("Builder", AgentClient, 2, (tool, 2));

        var decision = await CheckAsync(Delegated([AgentClient], roles: "TenantManagement"), tool, risk);

        decision.Allowed.Should().BeFalse("the run token never writes directly; a Propose mandate yields a proposal");
        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired);
        decision.AgentName.Should().Be("Builder");
    }

    // ---- regressions --------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Regression_OnBehalfOfDelegationOfAServiceAccount_WithoutTheAgentScope_IsUnchanged()
    {
        // AB#5026: a pipeline service account acts for a user (mesh adapter LlmMcpSession); act names no agent.
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));
        var caller = new McpCallerPrincipal("user-1", "octo-pipeline-sa-1", Tenant, ["DataModelManagement"],
            ["octo_api"], ["octo-pipeline-sa-1"]);

        var decision = await CheckAsync(caller, "delete_entity", McpRiskLevel.High);

        decision.Should().Be(AgentMandateDecision.NotAnAgent);
    }

    [Fact]
    public async Task Regression_ATokenOfMcpsAgentExchange_NeverComesBackIn()
    {
        // The exchanged token: client_id = agent, act = agent, scope octo_api.
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));
        var caller = new McpCallerPrincipal(null, AgentClient, Tenant, [], ["octo_api"], [AgentClient]);

        (await CheckAsync(caller, "query_entities")).Code.Should().Be(AgentMandateGuard.AgentScopeMissing);
    }

    [Fact]
    public async Task Regression_UserTokenWithTheAgentScopeButNoAct_IsStillNotAnAgent()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));

        var decision = await CheckAsync(Delegated([], clientId: AgentClient), "query_entities");

        decision.Code.Should().Be(AgentMandateGuard.NotAnAgent);
    }

    // ---- AB#8480: confirm tokens and the log line ----------------------------------------------------------------

    private const string Binding = "6751a0c2a9e3b1d4c5f60789:0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    /// <summary>P7: a token carrying octo_run and octo_proposal is refused before anything else.</summary>
    [Fact]
    public async Task P7_RunAndProposalClaims_AreRefused()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("update_entity", 1));
        var caller = Delegated([AgentClient]) with { ProposalBinding = Binding, RunClaimCount = 1, ProposalClaimCount = 1 };

        var decision = await CheckAsync(caller, "update_entity", McpRiskLevel.Medium);

        decision.Code.Should().Be(AgentMandateGuard.InvalidActor);
        _tenantsLookedUp.Should().BeEmpty("the token is refused before any lookup");
    }

    /// <summary>A confirm token (octo_proposal, no octo_run) is judged by the agent's mandate like a run token.</summary>
    [Fact]
    public async Task ConfirmToken_IsJudgedByTheAgentsMandate()
    {
        _tenant.WriteMode = 0; // Propose
        _tenant.AddAgent("Builder", AgentClient, 1, ("update_entity", 1));
        var caller = Delegated([AgentClient], runId: null) with { ProposalBinding = Binding, ProposalClaimCount = 1 };

        var decision = await CheckAsync(caller, "update_entity", McpRiskLevel.Medium);

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired,
            "the filter then runs the pinned call; the guard itself never lets a Propose write through");
        decision.AgentClientId.Should().Be(AgentClient);
    }

    /// <summary>L4: the log names the agent from act, never the presenting client, as the agent's client.</summary>
    [Fact]
    public async Task L4_TheLoggedAgentClient_IsTheActor_NotThePresenter()
    {
        _tenant.AddAgent("Builder", AgentClient, Low, ("query_entities", Low));
        var caller = Delegated([AgentClient]);

        var decision = await CheckAsync(caller, "query_entities");
        var refusedEarly = AgentMandateDecision.Refuse(AgentMandateGuard.AgentDisabled, "off", "Builder");

        AgentMandateFilter.AgentClientOf(caller, decision).Should().Be(AgentClient);
        AgentMandateFilter.AgentClientOf(caller, refusedEarly).Should().Be(AgentClient);
        AgentMandateFilter.AgentClientOf(caller, refusedEarly).Should().NotBe(AiServiceClient);
    }
}
