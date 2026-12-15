using System.IO.Pipelines;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Configuration;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using ModelContextProtocol;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using Moq;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#9729: the mandate check as a <c>tools/call</c> filter of the real server (same <see cref="McpServerSetup" /> as
///     the host, MCP over in-memory pipes). An agent's client gets an error result with the refusal code and the tool
///     never runs; a granted tool and every caller that is no agent reach the tool unchanged. "The tool ran" is observed
///     through the tenant resolution the <c>Echo</c> tool calls first.
/// </summary>
public sealed class AgentMandateFilterProtocolTests : IAsyncDisposable
{
    private const string Tenant = "tenant-a";
    private const string AgentClient = "agent-builder";

    private readonly Pipe _clientToServer = new();
    private readonly Pipe _serverToClient = new();
    private readonly CancellationTokenSource _stop = new();
    private readonly AgentMandateTestTenant _tenant = new(Tenant);
    private readonly Mock<ITenantResolutionService> _tenantResolution = new();
    private readonly DefaultHttpContext _httpContext = new();
    private readonly RecordingProposalStore _proposals = new();
    private readonly FakePipelineValidator _pipelineValidator = new();
    private ServiceProvider? _services;
    private Task? _serverRun;

    public AgentMandateFilterProtocolTests()
    {
        _tenantResolution.Setup(t => t.ResolveTenantId(It.IsAny<string?>())).Returns(Tenant);
        _tenantResolution.Setup(t => t.GetTenantRepositoryAsync(It.IsAny<string?>()))
            .ReturnsAsync(_tenant.Repository.Object);
    }

    private async Task<McpClient> ConnectAsync(ClaimsPrincipal caller)
    {
        _httpContext.User = caller;
        var systemContext = new Mock<ISystemContext>();
        systemContext.Setup(s => s.FindTenantRepositoryAsync(Tenant)).ReturnsAsync(_tenant.Repository.Object);
        var accessor = new Mock<IHttpContextAccessor>();
        accessor.Setup(a => a.HttpContext).Returns(_httpContext);

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(accessor.Object);
        services.AddSingleton(systemContext.Object);
        services.AddSingleton(_tenant.CkCache.Object);
        services.AddSingleton(_tenantResolution.Object);
        services.AddSingleton<IToolRiskRegistry, ToolRiskRegistry>();
        services.AddSingleton<IAgentProposalStore>(_proposals);
        services.AddSingleton<AgentProposalFlow>();
        services.AddSingleton<IAgentPipelineValidator>(_pipelineValidator);
        services.AddMcpServer(McpServerSetup.ConfigureOptions)
            .WithStreamServerTransport(_clientToServer.Reader.AsStream(), _serverToClient.Writer.AsStream())
            .WithOctoCapabilities();
        _services = services.BuildServiceProvider();

        _serverRun = _services.GetRequiredService<McpServer>().RunAsync(_stop.Token);
        var transport = new StreamClientTransport(_clientToServer.Writer.AsStream(), _serverToClient.Reader.AsStream());
        return await McpClient.CreateAsync(transport, cancellationToken: TestContext.Current.CancellationToken);
    }

    private static ClaimsPrincipal Principal(string? subject, string? clientId, params string[] roles)
    {
        var claims = new List<Claim> { new("tenant_id", Tenant) };
        if (subject != null)
        {
            claims.Add(new Claim(ClaimTypes.NameIdentifier, subject));
        }

        if (clientId != null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        // AB#9729: an agent client's token carries the agent scope only; the other callers carry octo_api.
        claims.Add(new Claim("scope", subject == null && clientId == AgentClient ? "octo_agent" : "octo_api"));
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static async Task<CallToolResult> EchoAsync(McpClient client) =>
        await client.CallToolAsync("Echo", new Dictionary<string, object?> { ["message"] = "ping" },
            cancellationToken: TestContext.Current.CancellationToken);

    private static JsonElement RefusalOf(CallToolResult result)
    {
        result.IsError.Should().BeTrue();
        var text = result.Content.OfType<TextContentBlock>().Should().ContainSingle().Subject.Text;
        return JsonDocument.Parse(text).RootElement;
    }

    private void ToolRan(bool expected) =>
        _tenantResolution.Invocations.Any().Should().Be(expected, expected ? "the tool must run" : "the tool must not run");

    [Fact]
    public async Task AgentClient_UngrantedTool_GetsToolNotGranted_AndTheToolDoesNotRun()
    {
        _tenant.AddAgent("Builder", AgentClient, 0, ("query_entities", 0));
        await using var client = await ConnectAsync(Principal(null, AgentClient, "TenantManagement"));

        var refusal = RefusalOf(await EchoAsync(client));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.ToolNotGranted);
        refusal.GetProperty("errorMessage").GetString().Should().Contain("Echo").And.Contain("Builder");
        refusal.GetProperty("tool").GetString().Should().Be("Echo");
        ToolRan(false);
    }

    [Fact]
    public async Task AgentClient_GrantedTool_Runs()
    {
        _tenant.AddAgent("Builder", AgentClient, 0, ("Echo", 0));
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var result = await EchoAsync(client);

        result.IsError.Should().NotBe(true);
        ToolRan(true);
    }

    /// <summary>
    ///     The filter order of the real server: the mandate check runs before the argument validation, so an agent whose
    ///     mandate does not grant a tool learns nothing about it - a call without its required argument gets the mandate
    ///     refusal, never MISSING_ARGUMENT with the tool's argument names.
    /// </summary>
    [Fact]
    public async Task AgentClient_UngrantedTool_WithoutItsRequiredArgument_GetsTheMandateRefusal_NotTheArgumentNames()
    {
        _tenant.AddAgent("Builder", AgentClient, 0, ("query_entities", 0));
        await using var client = await ConnectAsync(Principal(null, AgentClient, "TenantManagement"));

        var result = await client.CallToolAsync("Echo", new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken);

        var refusal = RefusalOf(result);
        refusal.GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.ToolNotGranted);
        refusal.TryGetProperty("missingArguments", out _).Should().BeFalse();
        result.Content.OfType<TextContentBlock>().Single().Text.Should()
            .NotContain(ToolArgumentValidationFilter.MissingArgumentCode);
        ToolRan(false);
    }

    /// <summary>The same server: a granted tool called without its required argument gets MISSING_ARGUMENT and does not run.</summary>
    [Fact]
    public async Task AgentClient_GrantedTool_WithoutItsRequiredArgument_GetsMissingArgument_AndTheToolDoesNotRun()
    {
        _tenant.AddAgent("Builder", AgentClient, 0, ("Echo", 0));
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var refusal = RefusalOf(await client.CallToolAsync("Echo", new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken));

        refusal.GetProperty("errorCode").GetString().Should().Be(ToolArgumentValidationFilter.MissingArgumentCode);
        refusal.GetProperty("missingArguments").EnumerateArray().Select(a => a.GetString()).Should()
            .BeEquivalentTo("message");
        ToolRan(false);
    }

    [Fact]
    public async Task DisabledAgent_GetsAgentDisabled_AndTheToolDoesNotRun()
    {
        var (agent, _) = _tenant.AddAgent("Builder", AgentClient, 0, ("Echo", 0));
        _tenant.SetEnabled(agent, false);
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        RefusalOf(await EchoAsync(client)).GetProperty("errorCode").GetString().Should()
            .Be(AgentMandateGuard.AgentDisabled);
        ToolRan(false);
    }

    [Fact]
    public async Task AgentClient_MediumToolWithLowGrant_GetsRiskAboveCeiling()
    {
        // update_agent is Medium; the grant admits Low only. The refusal comes before the tool's own admin check.
        _tenant.AddAgent("Builder", AgentClient, 2, ("update_agent", 0));
        await using var client = await ConnectAsync(Principal(null, AgentClient, "TenantManagement"));

        var result = await client.CallToolAsync("update_agent",
            new Dictionary<string, object?> { ["agent"] = "Builder", ["changeBudgetPerRun"] = 7 },
            cancellationToken: TestContext.Current.CancellationToken);

        RefusalOf(result).GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.RiskAboveCeiling);
        ToolRan(false);
    }

    [Fact]
    public async Task StoreUnavailable_AgentLookupFails_IsRefusedFailClosed()
    {
        _tenant.AddAgent("Builder", AgentClient, 0, ("Echo", 0));
        _tenant.ReadFails = true;
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        RefusalOf(await EchoAsync(client)).GetProperty("errorCode").GetString().Should()
            .Be(AgentMandateGuard.MandateUnavailable);
        ToolRan(false);
    }

    [Theory]
    [InlineData("user-1", null)] // a person (Claude Code, octo-cli device login) without client claim
    [InlineData("user-1", "octo-studio")] // a person signed in through Studio
    [InlineData(null, "octo-cli")] // a client-credentials client that is no agent
    public async Task CallerThatIsNoAgent_RunsTheToolUnchanged(string? subject, string? clientId)
    {
        _tenant.AddAgent("Builder", AgentClient, 0, ("query_entities", 0));
        await using var client = await ConnectAsync(Principal(subject, clientId));

        var result = await EchoAsync(client);

        result.IsError.Should().NotBe(true);
        result.Content.OfType<TextContentBlock>().Single().Text.Should().NotContain(AgentMandateGuard.ToolNotGranted);
        ToolRan(true);
    }

    [Theory]
    [InlineData("knowledge-page://tenant-a/getting-started")]
    [InlineData("ck-schema://tenant-a/domain")]
    public async Task AgentClient_ResourceRead_IsRefusedByTheRegisteredFilter_AndTheResourceDoesNotRun(string uri)
    {
        _tenant.AddAgent("Builder", AgentClient, 2, ("knowledge_*", 2));
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var act = () => client.ReadResourceAsync(uri, cancellationToken: TestContext.Current.CancellationToken).AsTask();

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should()
            .Contain(AgentMandateGuard.ForbiddenForAgents);
        ToolRan(false);
    }

    // ---- the seeded builder agent (AB#9730) ---------------------------------------------------------------------------

    /// <summary>
    ///     The mandate System.Ai.Builder 1.2.0 seeds (octo-ai-services, seed-data/builder-agent.yaml, AB#9004, AB#9371): 13 grants (validate_blueprint, no dry_run_pipeline),
    ///     risk ceiling High, write mode Propose. Kept in sync by hand; the seed test in octo-ai-services pins the same list.
    /// </summary>
    private static readonly (string Pattern, int? MaxRisk)[] BuilderGrants =
    [
        // Names and risk classes of System.Ai.Builder 1.4.3 (its argument constraints are tested elsewhere).
        ("get_type_schema", 0), ("search_types", 0), ("query_entities", 0), ("import_runtime_model", 1),
        ("deploy_workload", 2), ("validate_ck_model", 0), ("import_ck_model", 1), ("get_pipeline_schema", 0),
        ("validate_pipeline_definition", 0), ("deploy_pipeline", 2), ("list_blueprints", 0), ("validate_blueprint", 0),
        ("knowledge_search", 0), ("knowledge_get", 0)
    ];

    /// <summary>
    ///     AB#8480, abuse case A5 over the real MCP protocol: the run token of an interactive run (sub = user, act = the
    ///     builder, octo_run) calling a granted writing tool gets a proposal: the tool does not run, one ActionRecord is
    ///     stored, and the result names the proposal id the runner turns into a proposal event.
    /// </summary>
    [Fact]
    public async Task A5_RunToken_GrantedWritingTool_IsRecordedAsProposal_AndTheToolDoesNotRun()
    {
        GivenTheSeededBuilder();
        var claims = new List<Claim>
        {
            new("tenant_id", Tenant), new(ClaimTypes.NameIdentifier, "user-1"), new("client_id", "octo-ai-service"),
            new("act", AgentClient), new("octo_run", "6751a0c2a9e3b1d4c5f60789"), new("scope", "octo_agent")
        };
        await using var client = await ConnectAsync(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")));

        var result = await client.CallToolAsync("deploy_pipeline", new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true);
        var text = result.Content.OfType<TextContentBlock>().Should().ContainSingle().Subject.Text;
        JsonDocument.Parse(text).RootElement.GetProperty("proposalId").GetString().Should().Be("6751a0c2a9e3b1d4c5f60999");
        var created = _proposals.Created.Should().ContainSingle().Subject;
        created.ToolName.Should().Be("deploy_pipeline");
        created.UserId.Should().Be("user-1");
        created.AgentClientId.Should().Be(AgentClient);
        created.RunId.Should().Be("6751a0c2a9e3b1d4c5f60789");
        created.TenantId.Should().Be(Tenant);
        ToolRan(false);
    }

    /// <summary>A plain agent client token (no octo_run) keeps the ProposeRequired refusal and stores nothing.</summary>
    [Fact]
    public async Task AgentClientToken_WithoutRun_StoresNoProposal()
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var refusal = RefusalOf(await client.CallToolAsync("deploy_pipeline", new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.ProposeRequired);
        _proposals.Created.Should().BeEmpty();
    }

    private void GivenTheSeededBuilder()
    {
        _tenant.WriteMode = 0; // Propose
        _tenant.AddAgent("Builder", AgentClient, 2, BuilderGrants);
    }

    [Theory]
    [InlineData("delete_tenant")]
    [InlineData("create_tenant")]
    [InlineData("create_user")]
    [InlineData("add_client_to_role")]
    [InlineData("dry_run_pipeline")] // not granted until the proposal flow: a dry run executes the deployed pipeline
    public async Task SeededBuilder_IdentityOrTenantTool_GetsToolNotGranted_WithToolAndReason(string tool)
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var refusal = RefusalOf(await client.CallToolAsync(tool, new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.ToolNotGranted);
        refusal.GetProperty("tool").GetString().Should().Be(tool);
        refusal.GetProperty("errorMessage").GetString().Should().Contain(tool).And.Contain("Builder")
            .And.Contain("grants no such tool");
        ToolRan(false);
    }

    [Theory]
    [InlineData("import_ck_model")]
    [InlineData("deploy_pipeline")]
    public async Task SeededBuilder_GrantedWritingTool_GetsProposeRequired_AndChangesNothing(string tool)
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var refusal = RefusalOf(await client.CallToolAsync(tool, new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.ProposeRequired);
        refusal.GetProperty("errorMessage").GetString().Should().Contain("only an interactive run (octo_run) records it as a proposal");
        ToolRan(false);
    }

    [Fact]
    public async Task SeededBuilder_GrantedValidationTool_IsNotRefused()
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var result = await client.CallToolAsync("get_pipeline_schema", new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken);

        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? string.Empty;
        text.Should().NotContain(AgentMandateGuard.ToolNotGranted).And.NotContain(AgentMandateGuard.ProposeRequired)
            .And.NotContain(AgentMandateGuard.RiskAboveCeiling);
    }

    // ---- confirm tokens through the real filter and guard (AB#8480, review of PR 114) -----------------------------------

    private const string RunId = "6751a0c2a9e3b1d4c5f60789";
    private const string StoredProposalId = "6751a0c2a9e3b1d4c5f60aaa";

    private static ClaimsPrincipal DelegatedToken(string bindingClaim, string bindingValue, string tenant = Tenant)
    {
        var claims = new List<Claim>
        {
            new("tenant_id", tenant), new(ClaimTypes.NameIdentifier, "user-1"), new("client_id", "octo-ai-service"),
            new("act", AgentClient), new(bindingClaim, bindingValue), new("scope", "octo_agent")
        };
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
    }

    private static Dictionary<string, object?> EchoArgs(string message = "ping") => new() { ["message"] = message };

    /// <summary>Stores an open proposal of user-1 through the builder for <paramref name="tool" /> and returns its binding.</summary>
    private string GivenAStoredProposal(string tool, string argumentsJson)
    {
        var canonical = AgentProposals.Canonicalize(
            JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(argumentsJson));
        var hash = AgentProposals.Hash(Tenant, tool, canonical);
        var now = DateTimeOffset.UtcNow;
        _proposals.Seed(StoredProposalId, new ProposalPayload
        {
            ToolName = tool,
            Arguments = canonical,
            TenantId = Tenant,
            PayloadHash = hash,
            Title = $"Run {tool}",
            Description = "test",
            Affected = [],
            Changes = [],
            Risk = "Low",
            RunId = RunId,
            UserId = "user-1",
            AgentClientId = AgentClient,
            ProposedAt = now,
            ExpiresAt = now.AddHours(1)
        });
        return AgentProposals.Binding(StoredProposalId, hash);
    }

    private void GivenTheBuilderWith(int writeMode, params (string Pattern, int? MaxRisk)[] grants)
    {
        _tenant.WriteMode = writeMode;
        _tenant.AddAgent("Builder", AgentClient, 2, grants);
    }

    private int ToolRuns => _tenantResolution.Invocations.Count(i => i.Method.Name == "ResolveTenantId");

    /// <summary>
    ///     A confirm token with the matching call runs the tool once through the real filter and is recorded Executed;
    ///     the same token again runs nothing (single use).
    /// </summary>
    [Fact]
    public async Task ConfirmToken_MatchingCall_RunsOnce_AndIsRecordedExecuted()
    {
        GivenTheBuilderWith(0, ("Echo", 0));
        var binding = GivenAStoredProposal("Echo", """{"message":"ping"}""");
        await using var client = await ConnectAsync(DelegatedToken("octo_proposal", binding));

        var result = await client.CallToolAsync("Echo", EchoArgs(), cancellationToken: TestContext.Current.CancellationToken);
        var runsAfterFirst = ToolRuns;
        var replay = RefusalOf(await client.CallToolAsync("Echo", EchoArgs(),
            cancellationToken: TestContext.Current.CancellationToken));

        result.IsError.Should().NotBe(true);
        runsAfterFirst.Should().BeGreaterThan(0);
        _proposals.StatusOf(StoredProposalId).Should().Be(AgentProposals.StatusExecuted);
        replay.GetProperty("errorCode").GetString().Should().Be(AgentProposals.ProposalExpired);
        ToolRuns.Should().Be(runsAfterFirst, "a replayed confirm runs nothing");
    }

    /// <summary>
    ///     A confirm token runs only its pinned call: other arguments are refused and the tool does not run - under a
    ///     Propose mandate and under a Direct one, where the guard alone would allow the call.
    /// </summary>
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ConfirmToken_OtherArguments_AreRefused_AndTheToolDoesNotRun(int writeMode)
    {
        GivenTheBuilderWith(writeMode, ("Echo", 0));
        var binding = GivenAStoredProposal("Echo", """{"message":"ping"}""");
        await using var client = await ConnectAsync(DelegatedToken("octo_proposal", binding));

        var refusal = RefusalOf(await client.CallToolAsync("Echo", EchoArgs("pong"),
            cancellationToken: TestContext.Current.CancellationToken));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentProposals.ProposalMismatch);
        _proposals.StatusOf(StoredProposalId).Should().Be(AgentProposals.StatusProposed);
        ToolRan(false);
    }

    /// <summary>
    ///     A proposal of a tool forbidden for agents (stored by any means) never runs on confirm: the real guard refuses
    ///     it (ForbiddenForAgents), the confirm answers MissingRights, also under a Direct mandate whose grant matches.
    /// </summary>
    [Fact]
    public async Task ConfirmToken_ForbiddenTool_RealGuard_IsMissingRights_AndTheToolDoesNotRun()
    {
        GivenTheBuilderWith(1, ("get_*", 2));
        var binding = GivenAStoredProposal("get_clients", "{}");
        await using var client = await ConnectAsync(DelegatedToken("octo_proposal", binding));

        var refusal = RefusalOf(await client.CallToolAsync("get_clients", new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentProposals.MissingRights);
        refusal.GetProperty("errorMessage").GetString().Should().Contain(AgentMandateGuard.ForbiddenForAgents);
        _proposals.StatusOf(StoredProposalId).Should().Be(AgentProposals.StatusRefused);
        ToolRan(false);
    }

    /// <summary>
    ///     A13 through the filter: the run token (octo_run, no octo_proposal) sending exactly the call of an open
    ///     proposal never executes it - it is proposed again, the stored proposal stays open, the tool does not run.
    /// </summary>
    [Fact]
    public async Task A13_RunToken_SendingAProposalsCall_NeverExecutesIt()
    {
        GivenTheSeededBuilder();
        GivenAStoredProposal("deploy_pipeline", "{}");
        await using var client = await ConnectAsync(DelegatedToken("octo_run", RunId));

        var result = await client.CallToolAsync("deploy_pipeline", new Dictionary<string, object?>(),
            cancellationToken: TestContext.Current.CancellationToken);

        result.IsError.Should().NotBe(true);
        JsonDocument.Parse(result.Content.OfType<TextContentBlock>().Single().Text).RootElement
            .GetProperty("proposed").GetBoolean().Should().BeTrue();
        _proposals.StatusOf(StoredProposalId).Should().Be(AgentProposals.StatusProposed);
        ToolRan(false);
    }

    /// <summary>A token with both octo_run and octo_proposal is refused (InvalidActor); nothing runs or is stored.</summary>
    [Fact]
    public async Task TokenWithRunAndProposal_IsRefused_AndNothingRuns()
    {
        GivenTheBuilderWith(0, ("Echo", 0));
        var binding = GivenAStoredProposal("Echo", """{"message":"ping"}""");
        var claims = new List<Claim>
        {
            new("tenant_id", Tenant), new(ClaimTypes.NameIdentifier, "user-1"), new("client_id", "octo-ai-service"),
            new("act", AgentClient), new("octo_run", RunId), new("octo_proposal", binding), new("scope", "octo_agent")
        };
        await using var client = await ConnectAsync(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")));

        var refusal = RefusalOf(await client.CallToolAsync("Echo", EchoArgs(),
            cancellationToken: TestContext.Current.CancellationToken));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.InvalidActor);
        _proposals.StatusOf(StoredProposalId).Should().Be(AgentProposals.StatusProposed);
        _proposals.Created.Should().BeEmpty();
        ToolRan(false);
    }

    /// <summary>
    ///     A run token and a confirm token read no MCP resource: the resources/read filter refuses them like the agent's
    ///     own client (a confirm token is bound to its pinned call and reads nothing else).
    /// </summary>
    [Theory]
    [InlineData("octo_run", "knowledge-page://tenant-a/getting-started")]
    [InlineData("octo_run", "ck-schema://tenant-a/domain")]
    [InlineData("octo_proposal", "knowledge-page://tenant-a/getting-started")]
    [InlineData("octo_proposal", "ck-schema://tenant-a/domain")]
    public async Task RunAndConfirmTokens_ResourceRead_IsRefused_AndTheResourceDoesNotRun(string claim, string uri)
    {
        GivenTheBuilderWith(0, ("knowledge_*", 2));
        var value = claim == "octo_run" ? RunId : GivenAStoredProposal("Echo", """{"message":"ping"}""");
        await using var client = await ConnectAsync(DelegatedToken(claim, value));

        var act = () => client.ReadResourceAsync(uri, cancellationToken: TestContext.Current.CancellationToken).AsTask();

        (await act.Should().ThrowAsync<McpException>()).Which.Message.Should()
            .Contain(AgentMandateGuard.ForbiddenForAgents);
        ToolRan(false);
    }

    // ---- AB#11102: prompts/get team-context through the registered prompt filter ---------------------------------------

    private static readonly Dictionary<string, object?> TeamContextArgs = new() { ["repositories"] = "octo-ai-services" };

    private async Task<Exception?> GetTeamContextAsync(McpClient client)
    {
        try
        {
            await client.GetPromptAsync("team-context", TeamContextArgs,
                cancellationToken: TestContext.Current.CancellationToken);
            return null;
        }
        catch (McpException e)
        {
            return e;
        }
    }

    /// <summary>An agent without the knowledge_context grant is refused before the prompt reads anything.</summary>
    [Fact]
    public async Task AgentClient_TeamContextPrompt_WithoutTheGrant_GetsToolNotGranted_AndThePromptDoesNotRun()
    {
        _tenant.AddAgent("Builder", AgentClient, 2, ("knowledge_get", 2));
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var error = await GetTeamContextAsync(client);

        error.Should().NotBeNull();
        error!.Message.Should().Contain(AgentMandateGuard.ToolNotGranted);
        ToolRan(false);
    }

    /// <summary>A disabled agent is refused even with the grant (kill switch).</summary>
    [Fact]
    public async Task DisabledAgent_TeamContextPrompt_GetsAgentDisabled_AndThePromptDoesNotRun()
    {
        var (agent, _) = _tenant.AddAgent("Builder", AgentClient, 2, ("knowledge_context", 2));
        _tenant.SetEnabled(agent, false);
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var error = await GetTeamContextAsync(client);

        error.Should().NotBeNull();
        error!.Message.Should().Contain(AgentMandateGuard.AgentDisabled);
        ToolRan(false);
    }

    /// <summary>
    ///     With the grant the filter passes and the prompt runs (it opens the tenant; the test tenant has no knowledge
    ///     base, so the prompt itself ends with that error, not with a mandate refusal).
    /// </summary>
    [Fact]
    public async Task AgentClient_TeamContextPrompt_WithTheGrant_PassesTheFilter_AndThePromptRuns()
    {
        _tenant.AddAgent("Builder", AgentClient, 2, ("knowledge_context", 2));
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var error = await GetTeamContextAsync(client);

        error?.Message.Should().NotContain(AgentMandateGuard.ToolNotGranted)
            .And.NotContain(AgentMandateGuard.AgentDisabled).And.NotContain(AgentMandateGuard.ForbiddenForAgents);
        ToolRan(true);
    }

    /// <summary>
    ///     A confirm token (octo_proposal) is bound to its pinned call and reads nothing else: prompts/get team-context is
    ///     refused even when the agent holds the knowledge_context grant.
    /// </summary>
    [Fact]
    public async Task ConfirmToken_TeamContextPrompt_IsRefused_AndThePromptDoesNotRun()
    {
        GivenTheBuilderWith(0, ("knowledge_*", 2), ("Echo", 2));
        var binding = GivenAStoredProposal("Echo", """{"message":"ping"}""");
        await using var client = await ConnectAsync(DelegatedToken("octo_proposal", binding));

        var error = await GetTeamContextAsync(client);

        error.Should().NotBeNull();
        error!.Message.Should().Contain(AgentMandateGuard.ForbiddenForAgents);
        ToolRan(false);
    }

    /// <summary>
    ///     Product decision: a pipeline deploy with a definition stays proposable over the protocol (the secret
    ///     parameter refusals are in AgentProposalFlowTests and SecretParameters_OfTheRealTools).
    /// </summary>
    [Fact]
    public async Task RunToken_PipelineDefinition_IsProposed()
    {
        GivenTheBuilderWith(0, ("deploy_pipeline", 2));
        await using var client = await ConnectAsync(DelegatedToken("octo_run", RunId));

        var pipeline = await client.CallToolAsync("deploy_pipeline", new Dictionary<string, object?>
        {
            ["adapterId"] = "a1",
            ["pipelineId"] = "p1",
            ["pipelineDefinition"] = "triggers: []"
        }, cancellationToken: TestContext.Current.CancellationToken);

        pipeline.IsError.Should().NotBe(true);
        _proposals.Created.Should().ContainSingle().Which.ToolName.Should().Be("deploy_pipeline");
        ToolRan(false);
    }

    private static async Task<List<string>> ToolNamesAsync(McpClient client) =>
        (await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken)).Select(t => t.Name)
        .ToList();

    /// <summary>tools/list: a user who is no agent sees every tool of the server, as before.</summary>
    [Fact]
    public async Task ToolsList_UserCaller_SeesEveryTool()
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(Principal("user-1", null));

        var names = await ToolNamesAsync(client);

        names.Should().Contain(["Echo", "create_user", "delete_tenant", "deploy_pipeline", "get_tool_details"]);
        names.Count.Should().BeGreaterThan(100);
    }

    /// <summary>tools/list: the seeded builder, by its run token, sees exactly its grants.</summary>
    [Fact]
    public async Task ToolsList_SeededBuilder_SeesExactlyItsGrants()
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(DelegatedToken("octo_run", RunId));

        var names = await ToolNamesAsync(client);

        names.Should().BeEquivalentTo(BuilderGrants.Select(g => g.Pattern));
        names.Should().NotContain(["get_available_types", "get_tool_details", "get_tenant_features", "get_adapters"]);
    }

    /// <summary>
    ///     A client that is no agent, in a tenant that has agent types, sees every tool (the agent lookup ran and found
    ///     none) - also a user token with a client id.
    /// </summary>
    [Theory]
    [InlineData(null, "octo-studio")]
    [InlineData("user-1", "octo-studio")]
    public async Task ToolsList_NonAgentClient_InATenantWithAgents_SeesEveryTool(string? subject, string clientId)
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(Principal(subject, clientId));

        var names = await ToolNamesAsync(client);

        names.Should().Contain(["Echo", "create_user", "get_available_types"]);
        names.Count.Should().BeGreaterThan(100);
    }

    /// <summary>The agent's own client with a token without the agent scope (octo_api) sees no tool.</summary>
    [Fact]
    public async Task ToolsList_AgentTokenWithoutTheAgentScope_SeesNoTool()
    {
        GivenTheSeededBuilder();
        var claims = new List<Claim>
        {
            new("tenant_id", Tenant), new("client_id", AgentClient), new("scope", "octo_api")
        };
        await using var client = await ConnectAsync(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")));

        (await ToolNamesAsync(client)).Should().BeEmpty();
    }

    /// <summary>A1: a tool the list hides is still judged on call: refused with ToolNotGranted, it does not run.</summary>
    [Fact]
    public async Task ToolsList_A1_HiddenTool_IsStillRefusedOnCall()
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        (await ToolNamesAsync(client)).Should().NotContain("Echo");
        var refusal = RefusalOf(await EchoAsync(client));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.ToolNotGranted);
        ToolRan(false);
    }

    /// <summary>A2: an agent without a mandate, or with two, sees no tool (fail closed, never the full list).</summary>
    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public async Task ToolsList_A2_MissingOrAmbiguousMandate_SeesNoTool(int mandates)
    {
        var agent = _tenant.AddAgentOnly("Builder", AgentClient);
        for (var i = 0; i < mandates; i++)
        {
            _tenant.Govern(agent, _tenant.AddMandate(2, ("Echo", 0)));
        }

        await using var client = await ConnectAsync(Principal(null, AgentClient));

        (await ToolNamesAsync(client)).Should().BeEmpty();
    }

    /// <summary>A2: a mandate that cannot be read gives no tool.</summary>
    [Fact]
    public async Task ToolsList_A2_UnreadableMandate_SeesNoTool()
    {
        _tenant.AddAgent("Builder", AgentClient, 2, ("Echo", 0));
        _tenant.ReadFails = true;
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        (await ToolNamesAsync(client)).Should().BeEmpty();
    }

    /// <summary>A3: a token with the agent scope whose client is no agent sees no tool.</summary>
    [Fact]
    public async Task ToolsList_A3_AgentScopeOnANonAgentClient_SeesNoTool()
    {
        _tenant.AddAgent("Builder", "another-agent", 2, ("Echo", 0));
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        (await ToolNamesAsync(client)).Should().BeEmpty();
    }

    /// <summary>
    ///     A4: a prefix grant with '*' lists the tools it matches, but never a tool of the forbidden list (identity,
    ///     agents, secrets), whatever the grant admits.
    /// </summary>
    [Fact]
    public async Task ToolsList_A4_PrefixGrant_ListsMatches_ButNoForbiddenTool()
    {
        _tenant.AddAgent("Builder", AgentClient, 2, ("create_*", 2), ("get_*", 2));
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var names = await ToolNamesAsync(client);

        names.Should().Contain(["create_entity", "get_type_schema"]);
        names.Should().OnlyContain(n => n.StartsWith("create_", StringComparison.Ordinal) ||
                                        n.StartsWith("get_", StringComparison.Ordinal));
        names.Should().NotContain(["create_user", "create_agent", "get_users", "get_clients"]);
        names.Should().NotContain(n => AgentForbiddenTools.Contains(n));
    }

    /// <summary>A5: a disabled agent sees no tool.</summary>
    [Fact]
    public async Task ToolsList_A5_DisabledAgent_SeesNoTool()
    {
        var (agent, _) = _tenant.AddAgent("Builder", AgentClient, 2, ("Echo", 0));
        _tenant.SetEnabled(agent, false);
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        (await ToolNamesAsync(client)).Should().BeEmpty();
    }

    /// <summary>
    ///     A6: a grant whose MaxRisk is below the tool's risk, or a tool above the mandate's risk ceiling, is not listed.
    /// </summary>
    [Fact]
    public async Task ToolsList_A6_RiskAboveGrantOrCeiling_IsNotListed()
    {
        // deploy_pipeline is High (above the Medium ceiling), import_ck_model Medium (above its Low grant).
        _tenant.AddAgent("Builder", AgentClient, 1, ("deploy_pipeline", 2), ("import_ck_model", 0),
            ("delete_entity", 1), ("query_entities", 0));
        await using var client = await ConnectAsync(Principal(null, AgentClient));

        var names = await ToolNamesAsync(client);

        names.Should().BeEquivalentTo("delete_entity", "query_entities");
    }

    private const string MeshAdapter = "670000000000000000000002";

    private static ValidatePipelineDefinitionResponse SchemaErrors(params (string Path, string Message)[] errors) => new()
    {
        IsSuccess = true, IsValid = false, TotalErrorCount = errors.Length,
        Errors = errors.Select(e => new ValidatePipelineDefinitionError { Path = e.Path, Message = e.Message }).ToList()
    };

    private async Task<CallToolResult> ProposeDeployAsync(McpClient client, string definition) =>
        await client.CallToolAsync("deploy_pipeline", new Dictionary<string, object?>
        {
            ["adapterId"] = MeshAdapter, ["pipelineId"] = "6751a0c2a9e3b1d4c5f60111", ["pipelineDefinition"] = definition
        }, cancellationToken: TestContext.Current.CancellationToken);

    /// <summary>Schema check: a valid definition is checked against the adapter's schema and becomes a proposal.</summary>
    [Fact]
    public async Task Schema_ValidDeployDefinition_IsCheckedAndProposed()
    {
        GivenTheSeededBuilder();
        await using var client = await ConnectAsync(DelegatedToken("octo_run", RunId));

        var result = await ProposeDeployAsync(client, "triggers:\n  - type: FromHttpRequest@1\n");

        result.IsError.Should().NotBe(true);
        _pipelineValidator.Calls.Should().ContainSingle().Which.Should()
            .Be((MeshAdapter, "triggers:\n  - type: FromHttpRequest@1\n"));
        _proposals.Created.Should().ContainSingle().Which.ToolName.Should().Be("deploy_pipeline");
        ToolRan(false);
    }

    /// <summary>
    ///     P2: a definition the adapter schema refuses (the fake validator stands for it) is refused before the card: no proposal, the errors
    ///     are named, the code is PipelineDefinitionInvalid.
    /// </summary>
    [Fact]
    public async Task Schema_P2_InvalidProperty_IsRefusedBeforeTheCard()
    {
        GivenTheSeededBuilder();
        _pipelineValidator.Answer = _ =>
            SchemaErrors(("/transformations/0/insertMode", "Property 'insertMode' is not allowed"));
        await using var client = await ConnectAsync(DelegatedToken("octo_run", RunId));

        var refusal = RefusalOf(await ProposeDeployAsync(client, "transformations:\n  - type: ApplyChanges@1\n    insertMode: x\n"));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentPipelineSchemaCheck.PipelineDefinitionInvalid);
        refusal.GetProperty("errorMessage").GetString().Should().Contain("/transformations/0/insertMode")
            .And.Contain("not allowed").And.Contain("validate_pipeline_definition");
        _proposals.Created.Should().BeEmpty();
        ToolRan(false);
    }

    /// <summary>Fail closed: a definition that cannot be checked (schema not available) records no proposal.</summary>
    [Fact]
    public async Task Schema_ValidatorUnavailable_RefusesTheProposal()
    {
        GivenTheSeededBuilder();
        _pipelineValidator.Answer = _ => new ValidatePipelineDefinitionResponse
        {
            IsSuccess = false, ErrorMessage = "Failed to fetch pipeline schema"
        };
        await using var client = await ConnectAsync(DelegatedToken("octo_run", RunId));

        var refusal = RefusalOf(await ProposeDeployAsync(client, "triggers: []\n"));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentPipelineSchemaCheck.PipelineDefinitionInvalid);
        refusal.GetProperty("errorMessage").GetString().Should().Contain("fail closed");
        _proposals.Created.Should().BeEmpty();
    }

    /// <summary>
    ///     P1: a schema-valid definition with a forbidden node is still refused by the heuristic node check of the
    ///     mandate (the seeded grant's pipelineNodes constraint) - the schema check adds a refusal, never an admission.
    /// </summary>
    [Fact]
    public async Task Schema_P1_SchemaValidButForbiddenNode_IsStillRefusedByTheHeuristic()
    {
        _tenant.WriteMode = 0;
        _tenant.AddConstrainedAgent("Builder", AgentClient, 2, ("deploy_pipeline", 2,
            $$$"""{"arguments":{"adapterId":"{{{MeshAdapter}}}"},"pipelineNodes":{"definitionArgument":"pipelineDefinition"}}"""));
        await using var client = await ConnectAsync(DelegatedToken("octo_run", RunId));

        var refusal = RefusalOf(await ProposeDeployAsync(client,
            "triggers:\n  - type: FromHttpRequest@1\ntransformations:\n  - type: ExecuteCSharp@1\n"));

        refusal.GetProperty("errorCode").GetString().Should().Be(AgentMandateGuard.ArgumentConstraintViolated);
        _proposals.Created.Should().BeEmpty();
    }

    /// <summary>
    ///     The secret parameters of every tool of the real server: the identity, secret and password parameters are found,
    ///     the pipeline definition and input are not (they stay proposable).
    /// </summary>
    [Fact]
    public async Task SecretParameters_OfTheRealTools()
    {
        await using var client = await ConnectAsync(Principal("user-1", null));
        var tools = await client.ListToolsAsync(cancellationToken: TestContext.Current.CancellationToken);
        var secrets = tools.ToDictionary(t => t.Name, t => AgentProposals.SecretParametersOf(t.ProtocolTool.InputSchema));

        secrets["create_agent"].Should().Contain("clientSecret");
        secrets["add_client_credentials_client"].Should().Contain("clientSecret");
        secrets["add_oauth_identity_provider"].Should().Contain("clientSecret");
        secrets["add_azure_entra_id_identity_provider"].Should().Contain("clientSecret");
        secrets["update_client_secret"].Should().Contain("valueEncrypted");
        secrets["create_user"].Should().Contain("password");
        secrets["reset_user_password"].Should().NotBeEmpty();
        secrets["deploy_pipeline"].Should().BeEmpty();
        secrets["execute_pipeline"].Should().BeEmpty();
        secrets["update_entity"].Should().BeEmpty();
        secrets["import_ck_model"].Should().BeEmpty();
    }

    /// <summary>
    ///     A10 (AB#5550, MCP's part): a proposal stored from a run token holds neither the presented token nor any
    ///     bearer value of the request.
    /// </summary>
    [Fact]
    public async Task A10_StoredProposal_HoldsNoTokenOfTheRequest()
    {
        GivenTheSeededBuilder();
        const string presented = "eyJhbGciOiJSUzI1NiJ9.eyJzdWIiOiJ1c2VyLTEifQ.canary-signature";
        _httpContext.Request.Headers.Authorization = "Bearer " + presented;
        await using var client = await ConnectAsync(DelegatedToken("octo_run", RunId));

        await client.CallToolAsync("deploy_pipeline", new Dictionary<string, object?> { ["pipelineId"] = "p1" },
            cancellationToken: TestContext.Current.CancellationToken);

        var stored = JsonSerializer.Serialize(_proposals.Created.Should().ContainSingle().Subject);
        stored.Should().NotContain(presented).And.NotContain("canary-signature").And.NotContain("Bearer");
    }

    public async ValueTask DisposeAsync()
    {
        await _stop.CancelAsync();
        if (_serverRun != null)
        {
            try
            {
                await _serverRun;
            }
            catch (OperationCanceledException)
            {
                // expected on shutdown
            }
        }

        if (_services != null)
        {
            await _services.DisposeAsync();
        }

        _stop.Dispose();
    }

    /// <summary>Pipeline validator of the protocol tests: valid unless a test sets an answer; records the calls.</summary>
    private sealed class FakePipelineValidator : IAgentPipelineValidator
    {
        public List<(string AdapterId, string Definition)> Calls { get; } = [];

        public Func<string, ValidatePipelineDefinitionResponse> Answer { get; set; } =
            _ => new ValidatePipelineDefinitionResponse { IsSuccess = true, IsValid = true };

        public Task<ValidatePipelineDefinitionResponse> ValidateAsync(McpServer server, string adapterId,
            string definition)
        {
            Calls.Add((adapterId, definition));
            return Task.FromResult(Answer(definition));
        }
    }

    /// <summary>
    ///     Proposal store of the protocol tests: the run of user-1 through the builder is open; keeps creations and the
    ///     seeded records with a version for the atomic state change.
    /// </summary>
    private sealed class RecordingProposalStore : IAgentProposalStore
    {
        private readonly Dictionary<string, (int Status, ulong Version, ProposalPayload Payload)> _records = new();

        public List<ProposalPayload> Created { get; } = [];

        public void Seed(string id, ProposalPayload payload) => _records[id] = (AgentProposals.StatusProposed, 1, payload);

        public int? StatusOf(string id) => _records.TryGetValue(id, out var r) ? r.Status : null;

        public Task<ProposalRunCheck> CheckRunAsync(string tenantId, string runId, string userId, string agentClientId,
            CancellationToken cancellationToken) =>
            Task.FromResult(tenantId == Tenant && runId == "6751a0c2a9e3b1d4c5f60789" && userId == "user-1" &&
                            agentClientId == AgentClient
                ? new ProposalRunCheck(true, null)
                : new ProposalRunCheck(false, "no such run"));

        public Task<string> CreateAsync(string tenantId, ProposalPayload payload, ProposalBefore before,
            string? targetRef, CancellationToken cancellationToken)
        {
            Created.Add(payload);
            return Task.FromResult("6751a0c2a9e3b1d4c5f60999");
        }

        public Task<StoredProposal?> GetAsync(string tenantId, string proposalId, CancellationToken cancellationToken) =>
            Task.FromResult(tenantId == Tenant && _records.TryGetValue(proposalId, out var r)
                ? new StoredProposal(proposalId, r.Status, r.Version, r.Payload, new ProposalBefore([]))
                : null);

        public Task<bool> TryUpdateAsync(string tenantId, string proposalId, ulong expectedRtVersion, int status,
            ProposalPayload payload, string? decidedBy, CancellationToken cancellationToken)
        {
            if (tenantId != Tenant || !_records.TryGetValue(proposalId, out var r) || r.Version != expectedRtVersion)
            {
                return Task.FromResult(false);
            }

            _records[proposalId] = (status, r.Version + 1, payload);
            return Task.FromResult(true);
        }
    }
}
