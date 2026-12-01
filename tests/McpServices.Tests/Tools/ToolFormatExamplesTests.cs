using System.ComponentModel;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     The format examples in the descriptions of import_runtime_model and deploy_pipeline are complete and correct: the
///     runtime model reads with the importer's serializer and is admitted by the builder's runtimeModel grant, its
///     pipeline definition is the deploy example, and both pass the heuristic node check.
/// </summary>
public sealed class ToolFormatExamplesTests
{
    private static readonly IServiceProvider Engine =
        new ServiceCollection().AddRuntimeEngine().Services.BuildServiceProvider();

    // The runtimeModel constraint of the builder's import_runtime_model grant (System.Ai.Builder seed).
    private const string BuilderRuntimeModelGrant =
        """{"contentArgument":"content","types":["System.Communication/DataFlow","System.Communication/Pipeline","System.Communication/PipelineTrigger"],"associations":[{"from":"System.Communication/Pipeline","role":"System/ParentChild","to":"System.Communication/DataFlow","targets":"file"},{"from":"System.Communication/PipelineTrigger","role":"System/ParentChild","to":"System.Communication/DataFlow","targets":"file"},{"from":"System.Communication/Pipeline","role":"System.Communication/Executes","to":"System.Communication/Adapter","targets":["670000000000000000000002"]},{"from":"System.Communication/Pipeline","role":"System.Communication/SendsDataTo","to":"System.Communication/Pipeline","targets":"file"},{"from":"System.Communication/PipelineTrigger","role":"System.Communication/Triggers","to":"System.Communication/Pipeline","targets":"file"}],"checkPipelineDefinitions":true}""";

    private static string DescriptionOf(Type type, string method) =>
        type.GetMethod(method, BindingFlags.Public | BindingFlags.Static)!.GetCustomAttribute<DescriptionAttribute>()!
            .Description;

    [Fact]
    public async Task RuntimeModelExample_IsReadByTheImporter_AndAdmittedByTheBuilderGrant()
    {
        var spec = AgentRuntimeModelCheck.Parse(JsonDocument.Parse(BuilderRuntimeModelGrant).RootElement, out var error);
        error.Should().BeNull();

        var (summary, refusal) = await AgentRuntimeModelCheck.CheckAsync(spec!,
            new Dictionary<string, JsonElement>
            {
                ["content"] = JsonSerializer.SerializeToElement(ToolFormatExamples.RuntimeModel)
            }, AgentRuntimeModelCheck.ReaderFor(Engine));

        refusal.Should().BeNull();
        summary!.PipelineCount.Should().Be(1);
        summary.Entities.Select(e => e.CkTypeId).Should()
            .Equal("System.Communication/DataFlow", "System.Communication/Pipeline");
    }

    [Fact]
    public async Task RuntimeModelExample_CarriesTheDeployExampleAsItsPipelineDefinition()
    {
        var (pipelines, error) = await AgentPipelineSchemaCheck.PipelinesOfAsync("import_runtime_model",
            new Dictionary<string, JsonElement>
            {
                ["content"] = JsonSerializer.SerializeToElement(ToolFormatExamples.RuntimeModel)
            }, AgentRuntimeModelCheck.ReaderFor(Engine));

        error.Should().BeNull();
        var pipeline = pipelines.Should().ContainSingle().Subject;
        pipeline.AdapterId.Should().Be("670000000000000000000002");
        pipeline.Definition.Should().Be(ToolFormatExamples.PipelineDefinition);
    }

    [Fact]
    public void PipelineExample_PassesTheHeuristicNodeCheck_AndParses()
    {
        PipelineNodeHeuristic.FindRefusal(ToolFormatExamples.PipelineDefinition).Should().BeNull();
        var node = Meshmakers.Octo.Communication.Contracts.Serialization.YamlToJsonConverter
            .ToJsonNodeAutoDetect(ToolFormatExamples.PipelineDefinition);
        node!["triggers"]![0]!["type"]!.GetValue<string>().Should().Be("FromHttpRequest@2");
        node["transformations"]!.AsArray().Should().HaveCount(4);
    }

    [Fact]
    public void ToolDescriptions_CarryTheFormatsAndExamples()
    {
        DescriptionOf(typeof(CkModelFileTools), nameof(CkModelFileTools.ImportRuntimeModel)).Should()
            .Contain("attributes as a LIST of {id, value}").And.Contain(ToolFormatExamples.RuntimeModel);
        DescriptionOf(typeof(PipelineTools), nameof(PipelineTools.DeployPipeline)).Should()
            .Contain("get_pipeline_schema").And.Contain(ToolFormatExamples.PipelineDefinition);
    }
}
