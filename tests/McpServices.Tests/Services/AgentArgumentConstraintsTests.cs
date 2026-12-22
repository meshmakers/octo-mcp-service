using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#10273: the mandate guard enforces a grant's <c>ArgumentConstraints</c>. Invariant: the System Builder can cause
///     exactly one workload effect, Deploy-1 of the seeded Application, and only while that Application carries its pinned
///     values; a constraint that cannot be read admits nothing. One test per abuse case of the story (another workloadId,
///     a malformed constraint, a missing argument, each tampered attribute of the Application, a missing entity), plus
///     the cases that keep unconstrained grants unchanged.
/// </summary>
public class AgentArgumentConstraintsTests
{
    private const string Tenant = "tenant-a";
    private const string AgentClient = "system-ai-builder-agent";
    private const string AppId = "68b200000000000000000001";
    private const string OtherAppId = "68b2000000000000000000ff";
    private const string AppsRepo = "670000000000000000000005";
    private const string DevRepo = "670000000000000000000003";
    private const string ApplicationType = "System.Communication/Application";
    private const string HelmRepositoryRole = "System.Communication/HelmRepository";
    private const int High = 2;

    private static readonly string DeployConstraint = JsonSerializer.Serialize(new
    {
        arguments = new { workloadId = AppId },
        entity = new
        {
            idArgument = "workloadId",
            ckTypeId = ApplicationType,
            attributes = new Dictionary<string, object?>
            {
                ["ChartName"] = "octo-mesh-demo-app",
                ["ChartVersion"] = "3.5.90",
                ["ReceivesClusterSecrets"] = false,
                ["SecretDefaults"] = null
            },
            associations = new Dictionary<string, string[]> { [HelmRepositoryRole] = [AppsRepo] },
            forbidImageValues = true
        }
    });

    private readonly AgentMandateTestTenant _tenant = new(Tenant);
    private RtEntity _app = null!;

    private static McpCallerPrincipal Agent() => new(null, AgentClient, Tenant, [], ["octo_agent"]);

    private static Dictionary<string, JsonElement> Args(string workloadId) =>
        new() { ["workloadId"] = JsonSerializer.SerializeToElement(workloadId) };

    private Task<AgentMandateDecision> DeployAsync(string workloadId) => CheckAsync(Args(workloadId));

    private Task<AgentMandateDecision> CheckAsync(IReadOnlyDictionary<string, JsonElement>? arguments,
        string tool = "deploy_workload", McpRiskLevel risk = McpRiskLevel.High) =>
        AgentMandateGuard.CheckAsync(Agent(), tool, risk,
            _ => Task.FromResult(_tenant.Repository.Object), () => _tenant.CkCache.Object, arguments);

    private void GivenBuilder(string? constraints = null, params (string Pattern, int? MaxRisk, string? Constraints)[] more)
    {
        _tenant.WriteMode = 0; // Propose, as the seeded builder mandate
        var grants = new List<(string, int?, string?)> { ("deploy_workload", High, constraints ?? DeployConstraint) };
        grants.AddRange(more);
        _tenant.AddConstrainedAgent("System Builder", AgentClient, High, grants.ToArray());
    }

    private RtEntity GivenApplication(string rtId = AppId, Action<RtEntity>? change = null,
        string? chartVersion = "3.5.90")
    {
        var app = new RtEntity { RtId = OctoObjectId.Parse(rtId), CkTypeId = new RtCkId<CkTypeId>(ApplicationType) };
        app.SetAttributeValue("Name", AttributeValueTypesDto.String, "Data App");
        app.SetAttributeValue("ChartName", AttributeValueTypesDto.String, "octo-mesh-demo-app");
        if (chartVersion != null)
        {
            app.SetAttributeValue("ChartVersion", AttributeValueTypesDto.String, chartVersion);
        }

        app.SetAttributeValue("ReceivesClusterSecrets", AttributeValueTypesDto.Boolean, false);
        app.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String,
            "clientId: octo-data-app\nadminPanelUri: '{{service.platformServices}}'\n");
        change?.Invoke(app);
        _tenant.AddEntity(app);
        _tenant.Link(app.RtId, HelmRepositoryRole, OctoObjectId.Parse(AppsRepo));
        return app;
    }

    private static void ShouldBeRefused(AgentMandateDecision decision, string because)
    {
        decision.Allowed.Should().BeFalse(because);
        decision.Code.Should().Be(AgentMandateGuard.ArgumentConstraintViolated, because);
    }

    // ---- Tyr condition 5: the builder cannot change the chart version or write the entity -------------------------------

    [Theory]
    [InlineData("update_workload_chart_version", "workloadId")]
    [InlineData("update_entity", "rtId")]
    [InlineData("create_entity", "ckTypeId")]
    public async Task ToolsThatWriteTheApplication_AreNotGranted_ToTheBuilder(string tool, string argument)
    {
        // The builder's grants as seeded (System.Ai.Builder 1.4.0): deploy_workload pinned, import_runtime_model and
        // deploy_pipeline constrained; no tool that writes the Application, its version or its links.
        GivenBuilder(null, ("import_ck_model", High, null), ("import_runtime_model", 1, null), ("deploy_pipeline", High, null));
        _app = GivenApplication();

        var decision = await CheckAsync(new Dictionary<string, JsonElement>
        {
            [argument] = JsonSerializer.SerializeToElement(AppId)
        }, tool, McpRiskLevel.High);

        decision.Allowed.Should().BeFalse();
        decision.Code.Should().Be(AgentMandateGuard.ToolNotGranted);
    }

    // ---- the seeded Application, untouched -----------------------------------------------------------------------------

    [Fact]
    public async Task DeployOfTheSeededApplication_IsAdmitted_AsAProposal_WithThePinnedEntity()
    {
        GivenBuilder();
        _app = GivenApplication();

        var decision = await DeployAsync(AppId);

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired, "the mandate's write mode is Propose");
        decision.Pinned.Should().NotBeNull();
        decision.Pinned!.RtId.Should().Be(AppId);
        decision.Pinned.CkTypeId.Should().Be(ApplicationType);
        decision.Pinned.DisplayName.Should().Be("Data App");
        decision.Pinned.PinnedValues.Should().Contain("ChartName", "octo-mesh-demo-app")
            .And.Contain("ChartVersion", "3.5.90");
    }

    // ---- abuse case 1: another workload ------------------------------------------------------------------------------

    [Fact]
    public async Task DeployOfAnotherWorkload_IsRefused()
    {
        GivenBuilder();
        GivenApplication();
        GivenApplication(OtherAppId);

        ShouldBeRefused(await DeployAsync(OtherAppId), "the grant admits the seeded Application only");
    }

    [Fact]
    public async Task DeployWithoutWorkloadId_IsRefused()
    {
        GivenBuilder();
        GivenApplication();

        ShouldBeRefused(await CheckAsync(new Dictionary<string, JsonElement>()), "a missing argument never matches");
        ShouldBeRefused(await CheckAsync(null), "no arguments at all never match");
    }

    [Fact]
    public async Task WorkloadIdOfAnotherKind_IsRefused()
    {
        GivenBuilder();
        GivenApplication();

        ShouldBeRefused(await CheckAsync(new Dictionary<string, JsonElement>
        {
            ["workloadId"] = JsonSerializer.SerializeToElement(new[] { AppId })
        }), "a list is not the pinned id");
    }

    // ---- abuse case 3: constraints that cannot be read ----------------------------------------------------------------

    [Theory]
    [InlineData("not json")]
    [InlineData("[1]")]
    [InlineData("{}")]
    [InlineData("{\"arguments\":{\"workloadId\":\"68b200000000000000000001\"},\"extra\":{}}")]
    [InlineData("{\"arguments\":[\"workloadId\"]}")]
    [InlineData("{\"arguments\":{\"workloadId\":{\"in\":[\"68b200000000000000000001\"]}}}")]
    [InlineData("{\"entity\":{\"ckTypeId\":\"System.Communication/Application\"}}")]
    [InlineData("{\"entity\":{\"idArgument\":\"workloadId\",\"ckTypeId\":\"Application\"}}")]
    [InlineData("{\"entity\":{\"idArgument\":\"workloadId\",\"ckTypeId\":\"System.Communication/Application\",\"unknown\":1}}")]
    [InlineData("{\"entity\":{\"idArgument\":\"workloadId\",\"ckTypeId\":\"System.Communication/Application\",\"associations\":{\"r\":\"x\"}}}")]
    public async Task UnreadableConstraint_AdmitsNothing(string constraints)
    {
        GivenBuilder(constraints);
        GivenApplication();

        ShouldBeRefused(await DeployAsync(AppId), "a constraint that cannot be read fails closed");
    }

    [Fact]
    public async Task UnconstrainedGrantOfAnotherTool_IsUnchanged()
    {
        GivenBuilder(null, ("query_entities", 0, null));

        var decision = await CheckAsync(null, "query_entities", McpRiskLevel.Low);

        decision.Allowed.Should().BeTrue("a grant without ArgumentConstraints works as before");
        decision.Pinned.Should().BeNull();
    }

    [Fact]
    public async Task ArgumentsOnlyConstraint_AdmitsWithoutEntityRead()
    {
        GivenBuilder("{\"arguments\":{\"workloadId\":\"" + AppId + "\"}}");

        var decision = await DeployAsync(AppId);

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired);
        decision.Pinned.Should().BeNull("an arguments-only constraint pins no entity");
        (await DeployAsync(OtherAppId)).Code.Should().Be(AgentMandateGuard.ArgumentConstraintViolated);
    }

    // ---- abuse case 4: the pinned Application was changed or removed --------------------------------------------------

    // ---- AB#10492: the raw read by id must not accept a sibling type or an archived entity ---------------------------

    [Fact]
    public async Task PinnedEntityStoredAsAnotherType_IsRefused()
    {
        _tenant.RawReadById = true;
        GivenBuilder();
        GivenApplication(change: a => a.CkTypeId = new RtCkId<CkTypeId>("System.Communication/Adapter"));

        ShouldBeRefused(await DeployAsync(AppId), "an entity of another type under the pinned id is not the pinned entity");
    }

    [Fact]
    public async Task ArchivedPinnedEntity_IsRefused()
    {
        GivenBuilder();
        GivenApplication(change: a =>
        {
            a.RtArchivedDateTime = DateTime.UtcNow;
            a.RtState = RtState.Archived;
        });

        ShouldBeRefused(await DeployAsync(AppId), "an archived entity no longer exists for the pin");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task PinnedEntityArchivedByOneConditionOnly_IsRefused(bool archiveDate, bool archiveState)
    {
        // Tyr (round 2): IsLiveAndExactly refuses on the archive date or the archive state, each on its own.
        GivenBuilder();
        GivenApplication(change: a =>
        {
            a.RtArchivedDateTime = archiveDate ? DateTime.UtcNow : null;
            if (archiveState)
            {
                a.RtState = RtState.Archived;
            }
        });

        ShouldBeRefused(await DeployAsync(AppId), "an archived entity no longer exists for the pin");
    }

    [Fact]
    public async Task ChannelRepositoryStoredAsAnotherType_IsRefused()
    {
        // Tyr (round 2): only the archived channel repository was tested. An entity of another type under the linked
        // id (the raw read returns any type of the collection) names no channel, even when it carries the channel URL.
        _tenant.RawReadById = true;
        GivenBuilder(ChannelConstraint());
        var repository = GivenChannel(DevUrl, string.Empty);
        repository.CkTypeId = new RtCkId<CkTypeId>("System.Communication/MqttConfiguration");

        ShouldBeRefused(await DeployAsync(AppId), "a linked target of another type names no channel");
    }

    [Fact]
    public async Task LinkedRepositoryStoredAsAnotherType_IsRefused()
    {
        _tenant.RawReadById = true;
        GivenBuilder(LinkedRepositoryConstraint());
        var repository = GivenStarterRepositoryLink();
        repository.CkTypeId = new RtCkId<CkTypeId>("System.Communication/MqttConfiguration");

        ShouldBeRefused(await DeployAsync(AppId), "a linked target of another type cannot hold the pinned URL");
    }

    [Fact]
    public async Task ChannelRepositoryArchived_IsRefused()
    {
        GivenBuilder(ChannelConstraint());
        var repository = GivenChannel(DevUrl, string.Empty);
        repository.RtArchivedDateTime = DateTime.UtcNow;

        ShouldBeRefused(await DeployAsync(AppId), "an archived repository names no channel");
    }

    [Fact]
    public async Task PinnedEntity_WithEngineLikeRawRead_IsStillAdmitted()
    {
        // Control for the tests above.
        _tenant.RawReadById = true;
        GivenBuilder();
        GivenApplication();

        (await DeployAsync(AppId)).Code.Should().Be(AgentMandateGuard.ProposeRequired);
    }

    [Fact]
    public async Task MissingApplication_IsRefused()
    {
        GivenBuilder();

        ShouldBeRefused(await DeployAsync(AppId), "the pinned entity must exist");
    }

    [Fact]
    public async Task ChangedChartName_IsRefused()
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ChartName", AttributeValueTypesDto.String, "evil-chart"));

        ShouldBeRefused(await DeployAsync(AppId), "ChartName is pinned");
    }

    [Theory]
    [InlineData("3.5.91")]
    [InlineData("")]
    public async Task ChangedOrEmptyChartVersion_IsRefused(string version)
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ChartVersion", AttributeValueTypesDto.String, version));

        ShouldBeRefused(await DeployAsync(AppId), "ChartVersion is pinned; empty would mean the newest chart");
    }

    [Fact]
    public async Task ReceivesClusterSecrets_IsRefused()
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ReceivesClusterSecrets", AttributeValueTypesDto.Boolean, true));

        ShouldBeRefused(await DeployAsync(AppId), "ReceivesClusterSecrets is pinned to false");
    }

    [Fact]
    public async Task SecretDefaults_AreRefused()
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("SecretDefaults", AttributeValueTypesDto.StringArray,
            new List<string> { "x" }));

        ShouldBeRefused(await DeployAsync(AppId), "SecretDefaults is pinned to empty");
    }

    [Fact]
    public async Task HelmRepositoryLinkRemoved_IsRefused()
    {
        GivenBuilder();
        var app = GivenApplication();
        _tenant.Unlink(app.RtId, HelmRepositoryRole);

        ShouldBeRefused(await DeployAsync(AppId), "without the explicit link the purpose fallback would pick a repository");
    }

    [Fact]
    public async Task HelmRepositoryLinkedElsewhere_IsRefused()
    {
        GivenBuilder();
        var app = GivenApplication();
        _tenant.Unlink(app.RtId, HelmRepositoryRole);
        _tenant.Link(app.RtId, HelmRepositoryRole, OctoObjectId.Parse(DevRepo));

        ShouldBeRefused(await DeployAsync(AppId), "the link must name exactly the pinned repository");
    }

    [Fact]
    public async Task SecondHelmRepositoryLink_IsRefused()
    {
        GivenBuilder();
        var app = GivenApplication();
        _tenant.Link(app.RtId, HelmRepositoryRole, OctoObjectId.Parse(DevRepo));

        ShouldBeRefused(await DeployAsync(AppId), "an extra link is a change");
    }

    [Theory]
    [InlineData("image:\n  repository: attacker/img\n  tag: x\n")]
    [InlineData("image:\n  privateRegistry: ''\n")]
    [InlineData("clientId: a\nsub:\n  image:\n    tag: x\n")]
    [InlineData("containers:\n  - name: a\n    image: attacker/img:1\n")]
    [InlineData("global:\n  imageRegistry: evil.io\n")]
    [InlineData("clientId: [unclosed\n")]
    [InlineData("\uFEFFimage: attacker/img\n")]
    [InlineData("clientId: a\n\uFEFFimage: attacker/img\n")]
    [InlineData("clientId: a\n---\nimage: attacker/img\n")]
    [InlineData("clientId: a #\u0085image: attacker/img\n")]
    [InlineData("!!binary aW1hZ2U=: attacker/img\n")]
    [InlineData("a:\n  - !other key: attacker/img\n")]
    [InlineData("? [image]\n: attacker/img\n")]
    public async Task ImageKeyInValuesYaml_IsRefused(string yaml)
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String, yaml));

        ShouldBeRefused(await DeployAsync(AppId), "ValuesYaml may name no image, and must be readable");
    }

    [Theory]
    [InlineData("flow-map", 100)]
    [InlineData("flow-seq", 100)]
    [InlineData("flow-mixed", 101)]
    [InlineData("block-map", 100)]
    [InlineData("block-seq", 100)]
    [InlineData("block-mixed", 1_000)]
    public async Task ImageKeyBelowTheDepthLimitOfValuesYaml_IsRefused(string form, int levels)
    {
        // The abuse case: an image key nested so deep that the check cannot read down to it must not pass as "no image".
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String,
            NestedYaml.Build(form, levels, "{image: attacker/img}")));

        var decision = await DeployAsync(AppId);

        ShouldBeRefused(decision, "what the check cannot read is refused by the check itself");
        decision.Message.Should().Contain("ValuesYaml cannot be read");
    }

    [Theory]
    [InlineData("a: &a {b: *a , image: attacker/img}\n")]
    [InlineData("&a {? *a : x, image: attacker/img}\n")]
    public async Task ImageKeyBesideARecursiveAliasInValuesYaml_IsRefused(string yaml)
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String, yaml));

        var decision = await DeployAsync(AppId);

        ShouldBeRefused(decision, "a recursive document is not readable");
        decision.Message.Should().Contain("ValuesYaml cannot be read");
    }

    [Theory]
    [InlineData(98, true)] // 99 levels once expanded
    [InlineData(99, false)] // 100
    [InlineData(3_000, false)]
    public async Task ValuesYamlWithAnAliasChain_IsAdmittedOnlyWithinTheDepthLimit(int links, bool admitted)
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String,
            NestedYaml.AliasChain(links, 1)));

        (await DeployAsync(AppId)).Code.Should()
            .Be(admitted ? AgentMandateGuard.ProposeRequired : AgentMandateGuard.ArgumentConstraintViolated);
    }

    [Theory]
    [InlineData("flow-map")]
    [InlineData("flow-seq")]
    [InlineData("block-map")]
    [InlineData("block-mixed")]
    public async Task ValuesYamlAtTheDepthLimit_IsReadToTheInnermostKey(string form)
    {
        GivenBuilder();
        var app = GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String,
            NestedYaml.Build(form, 98, "{image: attacker/img}")));

        var decision = await DeployAsync(AppId);
        ShouldBeRefused(decision, "the innermost key names an image");
        decision.Message.Should().Contain("names the image key 'image'");

        app.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String, NestedYaml.Build(form, 98, "{clientId: a}"));
        (await DeployAsync(AppId)).Code.Should().Be(AgentMandateGuard.ProposeRequired, "no image, and readable");
    }

    [Theory]
    [InlineData("!!str clientId: a\n")]
    [InlineData("\"clientId\": a\nother: !!str b\n")]
    public async Task ValuesYamlWithStringKeys_IsAdmitted(string yaml)
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String, yaml));

        (await DeployAsync(AppId)).Code.Should().Be(AgentMandateGuard.ProposeRequired);
    }

    [Theory]
    [InlineData("image.repository")]
    [InlineData("image.tag")]
    [InlineData("sidecar.image")]
    [InlineData("containers[0].image")]
    public async Task ImageKeyInValueOverride_IsRefused(string path)
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("Values", AttributeValueTypesDto.RecordArray,
            new List<RtRecord>
            {
                new(new RtCkId<CkRecordId>("System.Communication/ValueOverride"),
                    new Dictionary<string, object?> { ["Path"] = path, ["Value"] = "x", ["IsSecret"] = false })
            }));

        ShouldBeRefused(await DeployAsync(AppId), "a Values override may name no image");
    }

    [Fact]
    public async Task HarmlessValueOverride_IsAdmitted()
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("Values", AttributeValueTypesDto.RecordArray,
            new List<RtRecord>
            {
                new(new RtCkId<CkRecordId>("System.Communication/ValueOverride"),
                    new Dictionary<string, object?> { ["Path"] = "clientId", ["Value"] = "x", ["IsSecret"] = false })
            }));

        (await DeployAsync(AppId)).Code.Should().Be(AgentMandateGuard.ProposeRequired);
    }

    // ---- the linked Helm repository's URL is pinned too (AB#10273 finish) ----------------------------------------------

    private const string StarterRepo = "68b200000000000000000003";
    private const string RepositoryType = "System.Communication/HelmRepositoryConfiguration";
    private const string ReleaseAppsUrl = "https://meshmakers.github.io/apps";

    private static string LinkedRepositoryConstraint(object? linkedAttributes = null, string repository = StarterRepo) =>
        JsonSerializer.Serialize(new
        {
            arguments = new { workloadId = AppId },
            entity = new
            {
                idArgument = "workloadId",
                ckTypeId = ApplicationType,
                attributes = new Dictionary<string, object?> { ["ChartVersion"] = "3.5.90" },
                associations = new Dictionary<string, string[]> { [HelmRepositoryRole] = [repository] },
                linkedAttributes = linkedAttributes ?? new Dictionary<string, object>
                {
                    [HelmRepositoryRole] = new
                    {
                        ckTypeId = RepositoryType,
                        attributes = new Dictionary<string, object?> { ["RepositoryUrl"] = ReleaseAppsUrl }
                    }
                },
                forbidImageValues = true
            }
        });

    private RtEntity GivenStarterRepositoryLink(string? url = ReleaseAppsUrl, bool addEntity = true)
    {
        var app = GivenApplication();
        _tenant.Unlink(app.RtId, HelmRepositoryRole);
        _tenant.Link(app.RtId, HelmRepositoryRole, OctoObjectId.Parse(StarterRepo));
        var repository = new RtEntity
        {
            RtId = OctoObjectId.Parse(StarterRepo),
            CkTypeId = new RtCkId<CkTypeId>(RepositoryType)
        };
        if (url != null)
        {
            repository.SetAttributeValue("RepositoryUrl", AttributeValueTypesDto.String, url);
        }

        if (addEntity)
        {
            _tenant.AddEntity(repository);
        }

        return repository;
    }

    [Fact]
    public async Task LinkedRepositoryWithThePinnedUrl_IsAdmitted()
    {
        GivenBuilder(LinkedRepositoryConstraint());
        GivenStarterRepositoryLink();

        var decision = await DeployAsync(AppId);

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired);
        decision.Pinned!.RtId.Should().Be(AppId);
    }

    [Theory]
    [InlineData("https://attacker.example/charts")]
    [InlineData("https://meshmakers.github.io/helm-chart-build/")]
    [InlineData("")]
    [InlineData(null)]
    public async Task LinkedRepositoryWithAnotherUrl_IsRefused(string? url)
    {
        GivenBuilder(LinkedRepositoryConstraint());
        GivenStarterRepositoryLink(url);

        ShouldBeRefused(await DeployAsync(AppId),
            "the repository is tenant data: a rewritten URL would pull another chart under the pinned name and version");
    }

    [Fact]
    public async Task LinkedRepositoryUrlChangedAfterTheProposal_IsRefusedAtTheNextCheck()
    {
        GivenBuilder(LinkedRepositoryConstraint());
        var repository = GivenStarterRepositoryLink();
        (await DeployAsync(AppId)).Code.Should().Be(AgentMandateGuard.ProposeRequired);

        repository.SetAttributeValue("RepositoryUrl", AttributeValueTypesDto.String, "https://attacker.example/charts");

        ShouldBeRefused(await DeployAsync(AppId), "the confirm runs the same check on the current repository");
    }

    [Fact]
    public async Task LinkedRepositoryMissing_IsRefused()
    {
        GivenBuilder(LinkedRepositoryConstraint());
        GivenStarterRepositoryLink(addEntity: false);

        ShouldBeRefused(await DeployAsync(AppId), "a link to an entity that does not exist cannot hold the pinned URL");
    }

    [Theory]
    [InlineData("{\"System.Communication/Hosts\":{\"ckTypeId\":\"System.Communication/DeploymentSite\",\"attributes\":{\"Name\":\"x\"}}}")]
    [InlineData("{\"System.Communication/HelmRepository\":{\"attributes\":{\"RepositoryUrl\":\"x\"}}}")]
    [InlineData("{\"System.Communication/HelmRepository\":{\"ckTypeId\":\"HelmRepositoryConfiguration\",\"attributes\":{\"RepositoryUrl\":\"x\"}}}")]
    [InlineData("{\"System.Communication/HelmRepository\":{\"ckTypeId\":\"System.Communication/HelmRepositoryConfiguration\",\"attributes\":{}}}")]
    [InlineData("{\"System.Communication/HelmRepository\":{\"ckTypeId\":\"System.Communication/HelmRepositoryConfiguration\",\"attributes\":{\"RepositoryUrl\":[\"x\"]}}}")]
    [InlineData("{\"System.Communication/HelmRepository\":{\"ckTypeId\":\"System.Communication/HelmRepositoryConfiguration\",\"attributes\":{\"RepositoryUrl\":\"x\"},\"extra\":1}}")]
    [InlineData("{\"System.Communication/HelmRepository\":\"x\"}")]
    public async Task UnreadableLinkedAttributes_AdmitNothing(string linked)
    {
        // The first case names a role the constraint does not pin in associations: its targets would go unchecked.
        GivenBuilder(LinkedRepositoryConstraint(JsonDocument.Parse(linked).RootElement));
        GivenStarterRepositoryLink();

        ShouldBeRefused(await DeployAsync(AppId), "a linked pin that cannot be read fails closed");
    }

    // ---- the chart channel: dev channel follows main, release channel needs a pinned version (AB#10273 dev channel) ----
    // Invariant: the builder deploys only a chart of the dev channel https://meshmakers.github.io/helm-chart-build/ or the
    // release channel https://meshmakers.github.io/apps/ of the one pinned repository 670...005; an empty ChartVersion
    // ("the newest chart") only on the dev channel. One test per abuse case of Tyr's conditions.

    private const string DevUrl = "https://meshmakers.github.io/helm-chart-build/";
    private const string ReleaseUrl = "https://meshmakers.github.io/apps/";

    private static string ChannelConstraint(Action<Dictionary<string, object?>>? change = null)
    {
        var entity = new Dictionary<string, object?>
        {
            ["idArgument"] = "workloadId",
            ["ckTypeId"] = ApplicationType,
            ["attributes"] = new Dictionary<string, object?>
            {
                ["ChartName"] = "octo-mesh-demo-app",
                ["ReceivesClusterSecrets"] = false,
                ["SecretDefaults"] = null
            },
            ["associations"] = new Dictionary<string, string[]> { [HelmRepositoryRole] = [AppsRepo] },
            ["chartChannel"] = HelmRepositoryRole,
            ["forbidImageValues"] = true
        };
        change?.Invoke(entity);
        return JsonSerializer.Serialize(new { arguments = new { workloadId = AppId }, entity });
    }

    private RtEntity GivenChannel(string? url, string? version, string repositoryId = AppsRepo)
    {
        var app = GivenApplication(chartVersion: version);
        if (repositoryId != AppsRepo)
        {
            _tenant.Unlink(app.RtId, HelmRepositoryRole);
            _tenant.Link(app.RtId, HelmRepositoryRole, OctoObjectId.Parse(repositoryId));
        }

        var repository = new RtEntity
        {
            RtId = OctoObjectId.Parse(repositoryId),
            CkTypeId = new RtCkId<CkTypeId>(RepositoryType)
        };
        if (url != null)
        {
            repository.SetAttributeValue("RepositoryUrl", AttributeValueTypesDto.String, url);
        }

        _tenant.AddEntity(repository);
        return repository;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task DevChannel_WithEmptyVersion_IsAdmitted_AsTheNewestChart(string? version)
    {
        GivenBuilder(ChannelConstraint());
        GivenChannel(DevUrl, version);

        var decision = await DeployAsync(AppId);

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired, "test-2 follows the newest main chart");
        decision.Pinned!.PinnedValues["ChartVersion"].Should().BeEmpty();
        AgentProposals.PinnedTitleOf("deploy_workload", decision.Pinned).Should()
            .Contain("chart octo-mesh-demo-app, newest version");
    }

    [Theory]
    [InlineData(DevUrl, "0.1.261201002")]
    [InlineData(ReleaseUrl, "3.5.91")]
    [InlineData("https://meshmakers.github.io/apps", "3.5.91")]
    [InlineData("https://MeshMakers.GitHub.io/apps/", "3.5.91")]
    [InlineData("HTTPS://meshmakers.github.io/helm-chart-build", "1.2.3-rc.1+build.5")]
    public async Task PinnedVersion_OnEitherChannel_IsAdmitted(string url, string version)
    {
        GivenBuilder(ChannelConstraint());
        GivenChannel(url, version);

        var decision = await DeployAsync(AppId);

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired, "scheme and host case and the trailing slash normalise");
        decision.Pinned!.PinnedValues["ChartVersion"].Should().Be(version);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task ReleaseChannel_WithEmptyVersion_IsRefused(string? version)
    {
        GivenBuilder(ChannelConstraint());
        GivenChannel(ReleaseUrl, version);

        ShouldBeRefused(await DeployAsync(AppId),
            "Tyr's condition 3: a release tenant needs a fixed version, never the newest chart (fail closed)");
    }

    [Theory]
    [InlineData(">=3.5.0")]
    [InlineData("~3.5")]
    [InlineData("3.5")]
    [InlineData("v3.5.91")]
    [InlineData("3.5.91 || 9.9.9")]
    [InlineData("3.5.x")]
    [InlineData("*")]
    [InlineData("03.5.91")]
    public async Task VersionRangeOrConstraint_IsRefused(string version)
    {
        GivenBuilder(ChannelConstraint());
        GivenChannel(ReleaseUrl, version);

        ShouldBeRefused(await DeployAsync(AppId), "helm resolves a range to a chart nobody pinned");
    }

    [Theory]
    // http
    [InlineData("http://meshmakers.github.io/helm-chart-build/")]
    [InlineData("http://meshmakers.github.io/apps/")]
    // another host
    [InlineData("https://attacker.example/helm-chart-build/")]
    [InlineData("https://meshmakers.github.io.attacker.example/apps/")]
    [InlineData("https://attacker.github.io/apps/")]
    [InlineData("https://meshmakers.github.io./apps/")]
    [InlineData("https://raw.githubusercontent.com/meshmakers/apps/")]
    // userinfo
    [InlineData("https://user@meshmakers.github.io/apps/")]
    [InlineData("https://user:secret@meshmakers.github.io/helm-chart-build/")]
    [InlineData("https://meshmakers.github.io@attacker.example/apps/")]
    // query or fragment, also empty ones
    [InlineData("https://meshmakers.github.io/apps/?ref=x")]
    [InlineData("https://meshmakers.github.io/apps/?")]
    [InlineData("https://meshmakers.github.io/helm-chart-build/#frag")]
    // port
    [InlineData("https://meshmakers.github.io:443/apps/")]
    [InlineData("https://meshmakers.github.io:8443/apps/")]
    // path variants
    [InlineData("https://meshmakers.github.io/")]
    [InlineData("https://meshmakers.github.io")]
    [InlineData("https://meshmakers.github.io/apps/charts/")]
    [InlineData("https://meshmakers.github.io/APPS/")]
    [InlineData("https://meshmakers.github.io//apps/")]
    [InlineData("https://meshmakers.github.io/apps//")]
    [InlineData("https://meshmakers.github.io/x/../apps/")]
    [InlineData("https://meshmakers.github.io/apps/./")]
    [InlineData("https://meshmakers.github.io/%61pps/")]
    [InlineData("https://meshmakers.github.io/apps%2F")]
    [InlineData("https://meshmakers.github.io\\apps\\")]
    [InlineData("https://meshmakers.github.io/helm-chart-build-evil/")]
    [InlineData("")]
    [InlineData(null)]
    public async Task RepositoryUrlOutsideTheTwoChannels_IsRefused(string? url)
    {
        GivenBuilder(ChannelConstraint());
        GivenChannel(url, "3.5.91");

        ShouldBeRefused(await DeployAsync(AppId),
            "only https://meshmakers.github.io with the path /helm-chart-build/ or /apps/ is a channel");
    }

    [Fact]
    public async Task LinkToAnotherRepositoryEntity_IsRefused_EvenWithAChannelUrl()
    {
        GivenBuilder(ChannelConstraint());
        GivenChannel(DevUrl, string.Empty, repositoryId: DevRepo);

        ShouldBeRefused(await DeployAsync(AppId), "the explicit link must point to 670...005");
    }

    [Fact]
    public async Task SecondRepositoryLink_IsRefused()
    {
        GivenBuilder(ChannelConstraint());
        GivenChannel(DevUrl, string.Empty);
        _tenant.Link(OctoObjectId.Parse(AppId), HelmRepositoryRole, OctoObjectId.Parse(DevRepo));

        ShouldBeRefused(await DeployAsync(AppId), "a second repository would make the channel ambiguous");
    }

    [Fact]
    public async Task LinkedRepositoryMissing_IsRefused_ByTheChannelCheck()
    {
        GivenBuilder(ChannelConstraint());
        GivenApplication(change: a => a.SetAttributeValue("ChartVersion", AttributeValueTypesDto.String, ""));

        ShouldBeRefused(await DeployAsync(AppId), "a link to a repository that does not exist names no channel");
    }

    [Fact]
    public async Task RepositoryUrlChangedAfterTheProposal_IsRefusedAtTheNextCheck()
    {
        GivenBuilder(ChannelConstraint());
        var repository = GivenChannel(DevUrl, string.Empty);
        (await DeployAsync(AppId)).Code.Should().Be(AgentMandateGuard.ProposeRequired);

        repository.SetAttributeValue("RepositoryUrl", AttributeValueTypesDto.String, "https://attacker.example/helm-chart-build/");

        ShouldBeRefused(await DeployAsync(AppId), "the confirm runs the same check on the current repository");
    }

    [Fact]
    public async Task DevToReleaseSwitchAfterTheProposal_WithEmptyVersion_IsRefusedAtTheNextCheck()
    {
        GivenBuilder(ChannelConstraint());
        var repository = GivenChannel(DevUrl, string.Empty);
        (await DeployAsync(AppId)).Code.Should().Be(AgentMandateGuard.ProposeRequired);

        repository.SetAttributeValue("RepositoryUrl", AttributeValueTypesDto.String, ReleaseUrl);

        ShouldBeRefused(await DeployAsync(AppId), "the empty version is admitted only while the repository is the dev channel");
    }

    [Theory]
    [InlineData("missing-association")]
    [InlineData("two-targets")]
    [InlineData("version-pinned-too")]
    [InlineData("not-a-role")]
    [InlineData("not-a-string")]
    public async Task UnreadableChartChannel_AdmitsNothing(string variant)
    {
        GivenBuilder(ChannelConstraint(entity =>
        {
            switch (variant)
            {
                case "missing-association":
                    entity["associations"] = new Dictionary<string, string[]>();
                    break;
                case "two-targets":
                    entity["associations"] = new Dictionary<string, string[]> { [HelmRepositoryRole] = [AppsRepo, DevRepo] };
                    break;
                case "version-pinned-too":
                    ((Dictionary<string, object?>)entity["attributes"]!)["ChartVersion"] = "";
                    break;
                case "not-a-role":
                    entity["chartChannel"] = "HelmRepository";
                    break;
                default:
                    entity["chartChannel"] = true;
                    break;
            }
        }));
        GivenChannel(DevUrl, string.Empty);

        ShouldBeRefused(await DeployAsync(AppId), "a chart channel constraint that cannot be read fails closed");
    }

    [Theory]
    [InlineData("https://meshmakers.github.io/helm-chart-build/", DevUrl)]
    [InlineData("https://meshmakers.github.io/helm-chart-build", DevUrl)]
    [InlineData("HTTPS://MESHMAKERS.GITHUB.IO/apps", ReleaseUrl)]
    [InlineData("https://meshmakers.github.io/Apps/", "https://meshmakers.github.io/Apps/")]
    public void NormalizeRepositoryUrl_NormalisesOnlySchemeHostCaseAndTrailingSlash(string url, string expected) =>
        AgentChartChannel.NormalizeRepositoryUrl(url).Should().Be(expected);

    // RtEntity trims a stored string, so surrounding whitespace never reaches the guard through an entity; the normaliser
    // refuses it anyway, and every inner whitespace or control character.
    [Theory]
    [InlineData(" https://meshmakers.github.io/apps/")]
    [InlineData("https://meshmakers.github.io/apps/ ")]
    [InlineData("https://meshmakers.github.io/ap ps/")]
    [InlineData("https://meshmakers.github.io/apps/\t")]
    [InlineData("https://meshmakers.github.io/apps/\n")]
    [InlineData("https:/meshmakers.github.io/apps/")]
    [InlineData("https://[::1]/apps/")]
    [InlineData("https://127.0.0.1/apps/")]
    [InlineData("https://meshma\u212Aers.github.io/apps/")]
    [InlineData("https://meshmakers.github.io/\u00E4pps/")]
    public void NormalizeRepositoryUrl_RefusesWhitespaceControlAndNonDnsHosts(string url) =>
        AgentChartChannel.NormalizeRepositoryUrl(System.Text.RegularExpressions.Regex.Unescape(url)).Should().BeNull();

    // ---- pinned text: only line endings are normalised (AB#10273, lane check of the 1.4.1 ValuesYaml pin) ------------

    private const string SeededValues = "clientId: octo-data-app\nadminPanelUri: '{{service.platformServices}}'";

    private static string ValuesPin(string pinned) => JsonSerializer.Serialize(new
    {
        arguments = new { workloadId = AppId },
        entity = new
        {
            idArgument = "workloadId",
            ckTypeId = ApplicationType,
            attributes = new Dictionary<string, object?> { ["ValuesYaml"] = pinned }
        }
    });

    [Theory]
    // The 1.4.1 pin was a YAML `|` block ("...\n"); the platform stores the seeded text without the trailing newline.
    [InlineData(SeededValues + "\n", SeededValues)]
    [InlineData(SeededValues, SeededValues + "\n\n")]
    [InlineData(SeededValues, "clientId: octo-data-app\r\nadminPanelUri: '{{service.platformServices}}'\r\n")]
    [InlineData(SeededValues + "\r\n", SeededValues)]
    public async Task PinnedText_DiffersOnlyInLineEndings_IsAdmitted(string pinned, string stored)
    {
        GivenBuilder(ValuesPin(pinned));
        GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String, stored));

        (await DeployAsync(AppId)).Code.Should().Be(AgentMandateGuard.ProposeRequired);
    }

    // Leading or trailing whitespace of a stored text cannot differ: RtEntity trims a string attribute when it is set
    // (that is also why the stored ValuesYaml lost the seed's trailing newline). Inner differences must refuse.
    [Theory]
    [InlineData("clientId: octo-data-app\n\nadminPanelUri: '{{service.platformServices}}'")]
    [InlineData("clientId:  octo-data-app\nadminPanelUri: '{{service.platformServices}}'")]
    [InlineData("clientId: octo-data-app \nadminPanelUri: '{{service.platformServices}}'")]
    [InlineData("clientId: octo-data-app\nadminPanelUri: '{{service.platformServices}}'\nextra: 1")]
    [InlineData("clientId: octo-data-app\radminPanelUri: '{{service.platformServices}}'")]
    public async Task PinnedText_WithAnyOtherDifference_IsRefused(string stored)
    {
        GivenBuilder(ValuesPin(SeededValues + "\n"));
        GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String, stored));

        ShouldBeRefused(await DeployAsync(AppId), "only CRLF and trailing newlines are normalised, nothing else");
    }

    // ---- an unconstrained grant of the same tool is not narrowed ------------------------------------------------------

    [Fact]
    public async Task UnconstrainedGrantOfTheSameTool_AdmitsWithoutPin()
    {
        GivenBuilder(null, ("deploy_workload", High, null));

        var decision = await DeployAsync(OtherAppId);

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired,
            "a mandate that grants the tool without constraints admits every call (the seeded mandate has none)");
        decision.Pinned.Should().BeNull();
    }

    // ---- the proposal card -------------------------------------------------------------------------------------------

    [Fact]
    public void PinnedCard_NamesApplicationChartAndVersion()
    {
        var pinned = new AgentPinnedEntity(AppId, ApplicationType, "Data App",
            new Dictionary<string, string> { ["ChartName"] = "octo-mesh-demo-app", ["ChartVersion"] = "3.5.90" });

        AgentProposals.PinnedTitleOf("deploy_workload", pinned).Should()
            .Be("Deploy System.Communication/Application 'Data App' (chart octo-mesh-demo-app 3.5.90)");
        AgentProposals.PinnedDescriptionOf("deploy_workload", pinned).Should()
            .Contain(AppId).And.Contain("ChartVersion = 3.5.90");
    }
}
