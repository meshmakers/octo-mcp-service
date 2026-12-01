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

    private RtEntity GivenApplication(string rtId = AppId, Action<RtEntity>? change = null)
    {
        var app = new RtEntity { RtId = OctoObjectId.Parse(rtId), CkTypeId = new RtCkId<CkTypeId>(ApplicationType) };
        app.SetAttributeValue("Name", AttributeValueTypesDto.String, "Data App");
        app.SetAttributeValue("ChartName", AttributeValueTypesDto.String, "octo-mesh-demo-app");
        app.SetAttributeValue("ChartVersion", AttributeValueTypesDto.String, "3.5.90");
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
    public async Task ImageKeyInValuesYaml_IsRefused(string yaml)
    {
        GivenBuilder();
        GivenApplication(change: a => a.SetAttributeValue("ValuesYaml", AttributeValueTypesDto.String, yaml));

        ShouldBeRefused(await DeployAsync(AppId), "ValuesYaml may name no image, and must be readable");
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
            RtId = OctoObjectId.Parse(StarterRepo), CkTypeId = new RtCkId<CkTypeId>(RepositoryType)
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
