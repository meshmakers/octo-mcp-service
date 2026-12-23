using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#10273 (Odin 6711826, Tyr 6711821): the System Builder creates its data flow and pipelines with
///     <c>import_runtime_model</c> and deploys them with <c>deploy_pipeline</c>, both bound by ArgumentConstraints the
///     mandate guard enforces at call time and again at confirm. Invariant: an admitted import is InsertOnly, inline (the
///     proposal hash binds the file), holds only DataFlow, Pipeline and PipelineTrigger with ParentChild, Executes (to the
///     MeshAdapter 670...002 only), SendsDataTo and Triggers inside the file, and every pipeline definition passes the
///     heuristic node check; a deploy goes only to the MeshAdapter with a definition that passes the same heuristic. One
///     test per abuse case. The constraints are the ones of the System.Ai.Builder 1.4.0 seed.
/// </summary>
public class AgentRuntimeModelGrantTests
{
    private const string Tenant = "tenant-a";
    private const string AgentClient = "system-ai-builder-agent";
    private const string MeshAdapter = "670000000000000000000002";
    private const string OtherAdapter = "6700000000000000000000aa";
    private const string FlowId = "68c000000000000000000001";
    private const string PipelineId = "68c000000000000000000002";
    private const string Pipeline2Id = "68c000000000000000000003";
    private const string TriggerId = "68c000000000000000000004";

    /// <summary>The import grant's constraint as System.Ai.Builder 1.4.0 seeds it.</summary>
    internal const string ImportConstraint =
        """{"arguments":{"importStrategy":"InsertOnly"},"runtimeModel":{"contentArgument":"content","types":["System.Communication/DataFlow","System.Communication/Pipeline","System.Communication/PipelineTrigger"],"associations":[{"from":"System.Communication/Pipeline","role":"System/ParentChild","to":"System.Communication/DataFlow","targets":"file"},{"from":"System.Communication/PipelineTrigger","role":"System/ParentChild","to":"System.Communication/DataFlow","targets":"file"},{"from":"System.Communication/Pipeline","role":"System.Communication/Executes","to":"System.Communication/Adapter","targets":["670000000000000000000002"]},{"from":"System.Communication/Pipeline","role":"System.Communication/SendsDataTo","to":"System.Communication/Pipeline","targets":"file"},{"from":"System.Communication/PipelineTrigger","role":"System.Communication/Triggers","to":"System.Communication/Pipeline","targets":"file"}],"checkPipelineDefinitions":true}}""";

    /// <summary>The deploy_pipeline grant's constraint as System.Ai.Builder 1.4.0 seeds it.</summary>
    internal const string DeployPipelineConstraint =
        """{"arguments":{"adapterId":"670000000000000000000002"},"pipelineNodes":{"definitionArgument":"pipelineDefinition"}}""";

    internal const string GoodDefinition = """
        triggers:
          - type: FromHttpRequest@1
            path: readings
        transformations:
          - type: CreateUpdateInfo@1
            ckTypeId: Demo/Reading
            attributeUpdates:
              - attributeName: Value
                valuePath: $.body.value
          - type: ApplyChanges@2
            entityUpdatesPath: $.updates
        """;

    private static readonly IServiceProvider Engine = new ServiceCollection().AddRuntimeEngine().Services.BuildServiceProvider();

    private readonly AgentMandateTestTenant _tenant = new(Tenant);

    public AgentRuntimeModelGrantTests()
    {
        _tenant.WriteMode = 0; // Propose, as the seeded builder mandate
        _tenant.AddConstrainedAgent("System Builder", AgentClient, 2,
            ("import_runtime_model", 1, ImportConstraint), ("deploy_pipeline", 2, DeployPipelineConstraint));
    }

    private static McpCallerPrincipal Agent() => new(null, AgentClient, Tenant, [], ["octo_agent"]);

    private Task<AgentMandateDecision> CheckAsync(string tool, McpRiskLevel risk, Dictionary<string, JsonElement> args,
        RuntimeModelReader? reader = null) =>
        AgentMandateGuard.CheckAsync(Agent(), tool, risk, _ => Task.FromResult(_tenant.Repository.Object),
            () => _tenant.CkCache.Object, args, reader ?? AgentRuntimeModelCheck.ReaderFor(Engine));

    internal static Dictionary<string, JsonElement> ImportArgs(string content, string? strategy = "InsertOnly",
        string? transferId = null)
    {
        var args = new Dictionary<string, JsonElement> { ["content"] = JsonSerializer.SerializeToElement(content) };
        if (strategy != null)
        {
            args["importStrategy"] = JsonSerializer.SerializeToElement(strategy);
        }

        if (transferId != null)
        {
            args["transferId"] = JsonSerializer.SerializeToElement(transferId);
        }

        return args;
    }

    private Task<AgentMandateDecision> ImportAsync(string content, string? strategy = "InsertOnly",
        string? transferId = null) =>
        CheckAsync("import_runtime_model", McpRiskLevel.Medium, ImportArgs(content, strategy, transferId));

    private Task<AgentMandateDecision> DeployAsync(string adapterId, string definition) =>
        CheckAsync("deploy_pipeline", McpRiskLevel.High, new Dictionary<string, JsonElement>
        {
            ["adapterId"] = JsonSerializer.SerializeToElement(adapterId),
            ["pipelineId"] = JsonSerializer.SerializeToElement(PipelineId),
            ["pipelineDefinition"] = JsonSerializer.SerializeToElement(definition)
        });

    private static string Indent(string text, int spaces) =>
        string.Join("\n", text.Split('\n').Select(l => new string(' ', spaces) + l));

    /// <summary>A runtime model: one data flow, one pipeline on the MeshAdapter, plus the extra entity/association text.</summary>
    internal static string Model(string definition = GoodDefinition, string pipelineAssociations = "",
        string extraEntities = "") => $$"""
        $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
        dependencies:
          - System.Communication-[4.5,5.0)
        entities:
          - rtId: '{{FlowId}}'
            ckTypeId: System.Communication/DataFlow
            attributes:
              - id: System/Name
                value: Readings
          - rtId: '{{PipelineId}}'
            ckTypeId: System.Communication/Pipeline
            attributes:
              - id: System/Name
                value: Store readings
              - id: System.Communication/PipelineDefinition
                value: |
        {{Indent(definition, 10)}}
            associations:
              - roleId: System/ParentChild
                targetRtId: '{{FlowId}}'
                targetCkTypeId: System.Communication/DataFlow
              - roleId: System.Communication/Executes
                targetRtId: '{{MeshAdapter}}'
                targetCkTypeId: System.Communication/Adapter
        {{pipelineAssociations}}
        {{extraEntities}}
        """;

    private static void ShouldBeRefused(AgentMandateDecision decision, string because)
    {
        decision.Allowed.Should().BeFalse(because);
        decision.Code.Should().Be(AgentMandateGuard.ArgumentConstraintViolated, because);
    }

    // ---- admitted ----------------------------------------------------------------------------------------------------

    [Fact]
    public async Task Import_SummaryCarriesTheAttributeIdsTheFileSets()
    {
        // AB#10305 follow-up: the proposal checks the file's attributes for secrets by CK attribute id (an id can differ
        // from the name), so the summary carries the ids exactly as the file names them (runtime ids).
        var decision = await ImportAsync(Model());

        var pipeline = decision.RuntimeModel!.Entities.Single(e => e.RtId == PipelineId);
        pipeline.AttributeNames.Should().BeEquivalentTo("System/Name", "System.Communication/PipelineDefinition");
        decision.RuntimeModel.Entities.Single(e => e.RtId == FlowId).AttributeNames.Should().Equal("System/Name");
    }

    [Fact]
    public async Task Import_OfTheBuildersPipelines_IsAdmittedAsProposal_WithTheCardSummary()
    {
        var trigger = $$"""
              - rtId: '{{TriggerId}}'
                ckTypeId: System.Communication/PipelineTrigger
                attributes:
                  - id: System/Name
                    value: Every hour
                associations:
                  - roleId: System/ParentChild
                    targetRtId: '{{FlowId}}'
                    targetCkTypeId: System.Communication/DataFlow
                  - roleId: System.Communication/Triggers
                    targetRtId: '{{PipelineId}}'
                    targetCkTypeId: System.Communication/Pipeline
            """;

        var decision = await ImportAsync(Model(extraEntities: trigger));

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired, decision.Message);
        decision.RuntimeModel.Should().NotBeNull();
        decision.RuntimeModel!.PipelineCount.Should().Be(1);
        decision.RuntimeModel.Entities.Select(e => (e.CkTypeId, e.Name)).Should().Equal(
            ("System.Communication/DataFlow", "Readings"), ("System.Communication/Pipeline", "Store readings"),
            ("System.Communication/PipelineTrigger", "Every hour"));
        AgentProposals.RuntimeModelTitleOf(decision.RuntimeModel).Should()
            .Be("Import runtime model: 1 DataFlow, 1 Pipeline, 1 PipelineTrigger (1 pipeline(s))");
        AgentProposals.RuntimeModelDescriptionOf(decision.RuntimeModel).Should()
            .Contain("InsertOnly").And.Contain($"System.Communication/Pipeline 'Store readings' ({PipelineId})");
    }

    [Fact]
    public async Task Import_PipelineSendingDataToAPipelineOfTheFile_IsAdmitted()
    {
        var second = $$"""
              - rtId: '{{Pipeline2Id}}'
                ckTypeId: System.Communication/Pipeline
                attributes:
                  - id: System.Communication/PipelineDefinition
                    value: "triggers:\n  - type: FromPipelineDataEvent@1\n"
                associations:
                  - roleId: System/ParentChild
                    targetRtId: '{{FlowId}}'
                    targetCkTypeId: System.Communication/DataFlow
            """;
        var link = $$"""
                  - roleId: System.Communication/SendsDataTo
                    targetRtId: '{{Pipeline2Id}}'
                    targetCkTypeId: System.Communication/Pipeline
            """;

        var decision = await ImportAsync(Model(pipelineAssociations: link, extraEntities: second));

        decision.Code.Should().Be(AgentMandateGuard.ProposeRequired, decision.Message);
        decision.RuntimeModel!.PipelineCount.Should().Be(2);
    }

    // ---- abuse cases: import_runtime_model ---------------------------------------------------------------------------

    [Fact]
    public async Task Import_Upsert_IsRefused() =>
        ShouldBeRefused(await ImportAsync(Model(), "Upsert"), "Upsert could overwrite the seeded Application");

    [Fact]
    public async Task Import_WithoutImportStrategy_IsRefused() =>
        ShouldBeRefused(await ImportAsync(Model(), strategy: null), "the default is not written into the call");

    [Fact]
    public async Task Import_AsUpload_IsRefused() =>
        ShouldBeRefused(await ImportAsync(Model(), transferId: "t-1"), "a transferId does not bind the file's content");

    [Fact]
    public async Task Import_UnreadableContent_IsRefused() =>
        ShouldBeRefused(await ImportAsync("entities: [ { rtId: "), "fail closed");

    [Fact]
    public async Task Import_ReaderThatThrows_IsRefused() =>
        ShouldBeRefused(await CheckAsync("import_runtime_model", McpRiskLevel.Medium, ImportArgs(Model()),
            (_, _) => throw new InvalidOperationException("boom")), "fail closed");

    [Fact]
    public async Task Import_OfAnApplication_IsRefused()
    {
        var app = """
              - rtId: '68b200000000000000000001'
                ckTypeId: System.Communication/Application
                attributes:
                  - id: System.Communication/ChartVersion
                    value: ''
            """;

        ShouldBeRefused(await ImportAsync(Model(extraEntities: app)), "the Application is no allowed type");
    }

    [Fact]
    public async Task Import_OfAConfiguration_IsRefused()
    {
        var configuration = """
              - rtId: '68c0000000000000000000aa'
                ckTypeId: System.Communication/ServiceAccountConfiguration
            """;

        ShouldBeRefused(await ImportAsync(Model(extraEntities: configuration)), "no configuration of its own");
    }

    [Fact]
    public async Task Import_PipelineUsingAConfiguration_IsRefused()
    {
        var uses = """
                  - roleId: System.Communication/Uses
                    targetRtId: '670000000000000000000010'
                    targetCkTypeId: System.Communication/ServiceAccountConfiguration
            """;

        ShouldBeRefused(await ImportAsync(Model(pipelineAssociations: uses)), "no Uses -> Configuration");
    }

    [Fact]
    public async Task Import_PipelineOnAnotherAdapter_IsRefused()
    {
        var executes = $$"""
                  - roleId: System.Communication/Executes
                    targetRtId: '{{OtherAdapter}}'
                    targetCkTypeId: System.Communication/Adapter
            """;

        ShouldBeRefused(await ImportAsync(Model(pipelineAssociations: executes)), "Executes only to the MeshAdapter");
    }

    [Fact]
    public async Task Import_PipelineInAnExistingDataFlow_IsRefused()
    {
        var parent = """
                  - roleId: System/ParentChild
                    targetRtId: '68c0000000000000000000bb'
                    targetCkTypeId: System.Communication/DataFlow
            """;

        ShouldBeRefused(await ImportAsync(Model(pipelineAssociations: parent)), "ParentChild only inside the file");
    }

    [Fact]
    public async Task Import_SendsDataToAPipelineOutsideTheFile_IsRefused()
    {
        var link = """
                  - roleId: System.Communication/SendsDataTo
                    targetRtId: '68c0000000000000000000cc'
                    targetCkTypeId: System.Communication/Pipeline
            """;

        ShouldBeRefused(await ImportAsync(Model(pipelineAssociations: link)), "SendsDataTo only inside the file");
    }

    [Fact]
    public async Task Import_TriggerOfAPipelineOutsideTheFile_IsRefused()
    {
        var trigger = $$"""
              - rtId: '{{TriggerId}}'
                ckTypeId: System.Communication/PipelineTrigger
                associations:
                  - roleId: System.Communication/Triggers
                    targetRtId: '68c0000000000000000000dd'
                    targetCkTypeId: System.Communication/Pipeline
            """;

        ShouldBeRefused(await ImportAsync(Model(extraEntities: trigger)), "Triggers only inside the file");
    }

    [Fact]
    public async Task Import_AssociationWithATypeTheRuleDoesNotName_IsRefused()
    {
        var parent = $$"""
                  - roleId: System/ParentChild
                    targetRtId: '{{MeshAdapter}}'
                    targetCkTypeId: System.Communication/Adapter
            """;

        ShouldBeRefused(await ImportAsync(Model(pipelineAssociations: parent)), "the rule names DataFlow as target type");
    }

    [Fact]
    public async Task Import_EntityWithoutRtId_IsRefused()
    {
        var noId = """
              - ckTypeId: System.Communication/DataFlow
                attributes:
                  - id: System/Name
                    value: Anonymous
            """;

        ShouldBeRefused(await ImportAsync(Model(extraEntities: noId)), "every entity needs an rtId of its own");
    }

    [Fact]
    public async Task Import_DuplicateRtId_IsRefused()
    {
        var duplicate = $$"""
              - rtId: '{{FlowId}}'
                ckTypeId: System.Communication/DataFlow
            """;

        ShouldBeRefused(await ImportAsync(Model(extraEntities: duplicate)), "the same rtId twice");
    }

    [Fact]
    public async Task Import_PipelineWithACommunicationWrite_IsRefusedByTheHeuristic()
    {
        var definition = """
            transformations:
              - type: CreateUpdateInfo@1
                ckTypeId: System.Communication/Application
              - type: ApplyChanges@2
                entityUpdatesPath: $.updates
            """;

        var decision = await ImportAsync(Model(definition));

        ShouldBeRefused(decision, "a pipeline that names System.Communication types");
        decision.Message.Should().Contain("heuristic");
    }

    // ---- abuse cases: deploy_pipeline --------------------------------------------------------------------------------

    [Fact]
    public async Task DeployPipeline_OfAGoodDefinitionOnTheMeshAdapter_IsAdmitted() =>
        (await DeployAsync(MeshAdapter, GoodDefinition)).Code.Should().Be(AgentMandateGuard.ProposeRequired);

    [Fact]
    public async Task DeployPipeline_OnAnotherAdapter_IsRefused() =>
        ShouldBeRefused(await DeployAsync(OtherAdapter, GoodDefinition), "deploy only to the MeshAdapter");

    [Fact]
    public async Task DeployPipeline_WithACrossTenantWrite_IsRefused()
    {
        var definition = """
            transformations:
              - type: ApplyChanges@2
                entityUpdatesPath: $.updates
                targetTenant:
                  tenantId: other
            """;

        ShouldBeRefused(await DeployAsync(MeshAdapter, definition), "cross-tenant target");
    }

    [Fact]
    public async Task DeployPipeline_WithADynamicType_IsRefused()
    {
        var definition = """
            transformations:
              - type: CreateUpdateInfo@1
                ckTypeIdPath: $.body.type
            """;

        ShouldBeRefused(await DeployAsync(MeshAdapter, definition), "type from the data");
    }

    [Fact]
    public async Task DeployPipeline_WithAForbiddenNode_IsRefused()
    {
        var definition = """
            transformations:
              - type: DeployPipeline@1
            """;

        ShouldBeRefused(await DeployAsync(MeshAdapter, definition), "DeployPipeline is not for an agent's pipeline");
    }

    [Fact]
    public async Task DeployPipeline_WithAnEscapedCommunicationReference_IsRefused()
    {
        // JSON (a YAML subset) with an escaped 'S' (\u0053): the parser decodes it, so the heuristic sees the real name.
        var definition = """{"transformations":[{"type":"CreateUpdateInfo@1","ckTypeId":"\u0053ystem.Communication-4.20.0/Application-1"}]}""";
        definition.Should().NotContain("System.Communication", "the test must hold a real escape");

        var decision = await DeployAsync(MeshAdapter, definition);
        ShouldBeRefused(decision, "the escape is decoded before the check");
        decision.Message.Should().Contain("System.Communication", "refused for the decoded name, not as unreadable");
    }

    [Fact]
    public async Task DeployPipeline_WithAYamlEscapedCommunicationReference_IsRefused()
    {
        // YAML double-quoted \x53 and an escaped slash decode to System.Communication/Application.
        var definition = "transformations:\n  - type: CreateUpdateInfo@1\n    ckTypeId: \"\\x53ystem.Communication\\/Application\"\n";
        definition.Should().NotContain("System.Communication", "the test must hold a real escape");

        var decision = await DeployAsync(MeshAdapter, definition);
        ShouldBeRefused(decision, "the YAML escape is decoded before the check");
        decision.Message.Should().Contain("System.Communication", "refused for the decoded name, not as unreadable");
    }

    [Fact]
    public async Task DeployPipeline_WithAnUnreadableDefinition_IsRefused() =>
        ShouldBeRefused(await DeployAsync(MeshAdapter, "triggers: [ {"), "fail closed");

    /// <summary>One document per limit of the YAML scan, with a part of the expected refusal.</summary>
    public static TheoryData<string, string> ModelsBeyondTheLimits() => new()
    {
        { "a: &a [*a ]\n", "recursive" },
        { "&a {? *a : x}\n", "recursive" },
        { NestedYaml.Build("block-map", 100, "x"), "the limit is 99" },
        { NestedYaml.Build("flow-seq", 50_000, "x"), "the limit is 99" },
        { NestedYaml.AliasChain(99, 1), "the limit is 99" },
        { NestedYaml.AliasBomb(), "the limit is 200000" }
    };

    [Theory]
    [MemberData(nameof(ModelsBeyondTheLimits))]
    public async Task Import_WithADocumentBeyondTheLimits_IsRefused(string content, string expected)
    {
        foreach (var text in new[] { content, "\uFEFF" + content })
        {
            var decision = await CheckAsync("import_runtime_model", McpRiskLevel.Medium, ImportArgs(text));

            ShouldBeRefused(decision, "the limits are checked first");
            decision.Message.Should().Contain(expected);
        }
    }

    [Fact]
    public async Task Import_WithADocumentAtTheDepthLimit_IsJudgedByItsContent()
    {
        var decision = await CheckAsync("import_runtime_model", McpRiskLevel.Medium,
            ImportArgs(NestedYaml.AliasChain(98, 1))); // 99 levels once expanded

        ShouldBeRefused(decision, "it is no runtime model");
        decision.Message.Should().NotContain("the limit is");
    }

    [Fact]
    public async Task Import_WithALeadingByteOrderMark_IsReadLikeWithout() =>
        (await CheckAsync("import_runtime_model", McpRiskLevel.Medium, ImportArgs("\uFEFF" + Model()))).Code.Should()
            .Be((await CheckAsync("import_runtime_model", McpRiskLevel.Medium, ImportArgs(Model()))).Code)
            .And.NotBe(AgentMandateGuard.ArgumentConstraintViolated);

    [Theory]
    [InlineData("flow-map", 100)]
    [InlineData("flow-seq", 100)]
    [InlineData("block-map", 100)]
    [InlineData("block-mixed", 1_000)]
    public async Task DeployPipeline_WithAForbiddenNodeBelowTheDepthLimit_IsRefused(string form, int levels)
    {
        // Deeper than the YAML library reads: still a refusal of the check, not an unreadable mandate.
        var decision = await DeployAsync(MeshAdapter, NestedYaml.Build(form, levels, "{type: ExecuteCSharp@1}"));

        ShouldBeRefused(decision, "the heuristic refuses what it cannot read");
        decision.Message.Should().Contain(PipelineNodeHeuristic.Prefix).And.Contain("the limit is 99");
    }

    [Theory]
    [InlineData("\uFEFF\"x: 1\ntransformations:\n  - type: ExecuteCSharp@1\ny: z\"")]
    [InlineData("\uFEFFtransformations: []\n")]
    public async Task DeployPipeline_WithAByteOrderMark_IsRefused(string definition)
    {
        // The definition is read later with the mark still there, and then it can mean something else.
        var decision = await DeployAsync(MeshAdapter, definition);

        ShouldBeRefused(decision, "the check would judge another text than the later reader");
        decision.Message.Should().Contain("byte order mark");
    }

    [Theory]
    [InlineData("a: &a [*a ]\n")]
    [InlineData("&a {? *a : x}\n")]
    public void Heuristic_RefusesARecursiveAlias(string definition) =>
        PipelineNodeHeuristic.FindRefusal(definition).Should().StartWith(PipelineNodeHeuristic.Prefix)
            .And.Contain("recursive");

    [Theory]
    [InlineData(98, true)] // 99 levels once expanded
    [InlineData(99, false)] // 100
    public void Heuristic_CountsAnAliasChainExpanded(int links, bool admitted)
    {
        var refusal = PipelineNodeHeuristic.FindRefusal(NestedYaml.AliasChain(links, 1));

        if (admitted)
        {
            refusal.Should().BeNull();
        }
        else
        {
            refusal.Should().Contain("the limit is 99");
        }
    }

    [Fact]
    public void Heuristic_FollowsAnAliasOnce_AndRefusesDeepNesting()
    {
        PipelineNodeHeuristic.FindRefusal("a: &x {b: 1}\nc: *x\nd: *x\n").Should().BeNull();
        var deep = string.Concat(Enumerable.Repeat("[", PipelineNodeHeuristic.MaxDepth + 1)) +
                   string.Concat(Enumerable.Repeat("]", PipelineNodeHeuristic.MaxDepth + 1));
        PipelineNodeHeuristic.FindRefusal(deep).Should().Contain("nested deeper");
    }

    [Fact]
    public void Heuristic_ChecksAnAliasedScalarUnderEveryKey()
    {
        // The forbidden node name is first seen under 'description', then aliased into 'type'.
        PipelineNodeHeuristic.FindRefusal("description: &n ExecuteCSharp@1\ntransformations:\n  - type: *n\n")
            .Should().NotBeNull("an aliased scalar is checked under the key it is used under");
    }

    [Fact]
    public void Constraint_RuntimeModelNamingAnotherContentArgument_IsUnreadable() =>
        AgentArgumentConstraints.Parse("""{"runtimeModel":{"contentArgument":"model","types":["A/B"]}}""")
            .Error.Should().NotBeNull("only 'content' is what import_runtime_model imports");

    [Fact]
    public void Constraint_RuntimeModelWithUnknownKey_IsUnreadable() =>
        AgentArgumentConstraints.Parse("""{"runtimeModel":{"contentArgument":"content","types":["A/B"],"x":1}}""")
            .Error.Should().NotBeNull();
}
