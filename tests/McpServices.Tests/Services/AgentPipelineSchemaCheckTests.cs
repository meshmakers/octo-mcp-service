using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     The schema check of a proposal that imports pipelines: every pipeline definition of an inline runtime model is
///     checked against the adapter its Executes link names; one invalid definition refuses the whole proposal.
/// </summary>
public sealed class AgentPipelineSchemaCheckTests
{
    private const string MeshAdapter = "670000000000000000000002";

    private static readonly IServiceProvider Engine =
        new ServiceCollection().AddRuntimeEngine().Services.BuildServiceProvider();

    private static string Pipeline(string rtId, string definition, string executes) => $$"""
          - rtId: {{rtId}}
            ckTypeId: System.Communication/Pipeline
            attributes:
              - id: System/Name
                value: P {{rtId}}
              - id: System.Communication/PipelineDefinition
                value: "{{definition}}"
            associations:
              - roleId: System/ParentChild
                targetRtId: 6751a0c2a9e3b1d4c5f60001
                targetCkTypeId: System.Communication/DataFlow
        {{executes}}
        """;

    private static string Executes(string adapter) => $$"""
              - roleId: System.Communication/Executes
                targetRtId: '{{adapter}}'
                targetCkTypeId: System.Communication/Adapter
        """;

    private static Dictionary<string, JsonElement> Model(params string[] pipelines) => new()
    {
        ["content"] = JsonSerializer.SerializeToElement($$"""
            $schema: https://schemas.meshmakers.cloud/runtime-model.schema.json
            dependencies:
              - System.Communication-[4.5,5.0)
            entities:
              - rtId: 6751a0c2a9e3b1d4c5f60001
                ckTypeId: System.Communication/DataFlow
                attributes:
                  - id: System/Name
                    value: Readings
            {{string.Join("\n", pipelines)}}
            """)
    };

    private readonly List<(string Adapter, string Definition)> _calls = [];

    private Task<ValidatePipelineDefinitionResponse> Validate(string adapter, string definition)
    {
        _calls.Add((adapter, definition));
        return Task.FromResult(definition.Contains("bad", StringComparison.Ordinal)
            ? new ValidatePipelineDefinitionResponse
            {
                IsSuccess = true, IsValid = false, TotalErrorCount = 1,
                Errors = [new ValidatePipelineDefinitionError { Path = "/triggers/0", Message = "unknown node type" }]
            }
            : new ValidatePipelineDefinitionResponse { IsSuccess = true, IsValid = true });
    }

    [Fact]
    public async Task ImportRuntimeModel_EveryPipelineIsChecked_AgainstItsAdapter()
    {
        var refusal = await AgentPipelineSchemaCheck.FindRefusalAsync("import_runtime_model",
            Model(Pipeline("6751a0c2a9e3b1d4c5f60002", @"triggers:\n  - type: FromHttpRequest@1\n", Executes(MeshAdapter)),
                Pipeline("6751a0c2a9e3b1d4c5f60003", @"triggers:\n  - type: FromPipelineDataEvent@1\n", Executes(MeshAdapter))),
            AgentRuntimeModelCheck.ReaderFor(Engine), Validate);

        refusal.Should().BeNull();
        _calls.Should().HaveCount(2).And.OnlyContain(c => c.Adapter == MeshAdapter);
        _calls[0].Definition.Should().Contain("FromHttpRequest@1");
    }

    [Fact]
    public async Task ImportRuntimeModel_OneInvalidDefinition_RefusesTheProposal_AndNamesThePipeline()
    {
        var refusal = await AgentPipelineSchemaCheck.FindRefusalAsync("import_runtime_model",
            Model(Pipeline("6751a0c2a9e3b1d4c5f60002", @"triggers:\n  - type: FromHttpRequest@1\n", Executes(MeshAdapter)),
                Pipeline("6751a0c2a9e3b1d4c5f60003", @"triggers:\n  - type: bad@1\n", Executes(MeshAdapter))),
            AgentRuntimeModelCheck.ReaderFor(Engine), Validate);

        refusal.Should().Contain("6751a0c2a9e3b1d4c5f60003").And.Contain("/triggers/0: unknown node type");
    }

    [Fact]
    public async Task ImportRuntimeModel_PipelineWithoutAnAdapter_IsRefused()
    {
        var refusal = await AgentPipelineSchemaCheck.FindRefusalAsync("import_runtime_model",
            Model(Pipeline("6751a0c2a9e3b1d4c5f60002", @"triggers:\n  - type: FromHttpRequest@1\n", string.Empty)),
            AgentRuntimeModelCheck.ReaderFor(Engine), Validate);

        refusal.Should().Contain("6751a0c2a9e3b1d4c5f60002").And.Contain("Executes");
        _calls.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(AgentRuntimeModelGrantTests.ModelsBeyondTheLimits), MemberType = typeof(AgentRuntimeModelGrantTests))]
    public async Task RuntimeModelBeyondTheLimits_IsRefused(string content, string expected)
    {
        foreach (var text in new[] { content, "\uFEFF" + content })
        {
            var refusal = await AgentPipelineSchemaCheck.FindRefusalAsync("import_runtime_model",
                new Dictionary<string, JsonElement> { ["content"] = JsonSerializer.SerializeToElement(text) },
                AgentRuntimeModelCheck.ReaderFor(Engine), Validate);

            refusal.Should().Contain("cannot be read").And.Contain(expected);
        }

        _calls.Should().BeEmpty();
    }

    [Fact]
    public async Task UnreadableRuntimeModel_IsRefused()
    {
        var refusal = await AgentPipelineSchemaCheck.FindRefusalAsync("import_runtime_model",
            new Dictionary<string, JsonElement> { ["content"] = JsonSerializer.SerializeToElement("entities: [ : ") },
            AgentRuntimeModelCheck.ReaderFor(Engine), Validate);

        refusal.Should().Contain("cannot be read");
    }

    [Fact]
    public async Task ValidatorThatThrows_RefusesTheProposal()
    {
        var refusal = await AgentPipelineSchemaCheck.FindRefusalAsync("deploy_pipeline",
            new Dictionary<string, JsonElement>
            {
                ["adapterId"] = JsonSerializer.SerializeToElement(MeshAdapter),
                ["pipelineDefinition"] = JsonSerializer.SerializeToElement("triggers: []")
            }, null, (_, _) => throw new HttpRequestException("down"));

        refusal.Should().Contain("fail closed");
    }

    [Theory]
    [InlineData("query_entities")]
    [InlineData("import_ck_model")]
    public async Task OtherTools_AreNotChecked(string tool)
    {
        var refusal = await AgentPipelineSchemaCheck.FindRefusalAsync(tool,
            new Dictionary<string, JsonElement> { ["pipelineDefinition"] = JsonSerializer.SerializeToElement("x") },
            null, Validate);

        refusal.Should().BeNull();
        _calls.Should().BeEmpty();
    }
}
