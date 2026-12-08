using System.Text.Json.Nodes;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#8911: <c>validate_pipeline_definition</c> warns (never errors) for runtime-read nodes without take or with a
///     take above the page size, also nested in control nodes, and stays silent for bounded reads and interface reads.
/// </summary>
public class RuntimeReadTakeWarningsTests
{
    private static List<PipelineDefinitionWarning> Find(string json) => RuntimeReadTakeWarnings.Find(JsonNode.Parse(json));

    [Fact]
    public void ReadNodesWithoutTake_AreWarned_WithTheirPath()
    {
        var warnings = Find("""
            {"triggers":[{"type":"FromPipelineTriggerEvent@1"}],
             "transformations":[
               {"type":"GetRtEntitiesByType@1","ckTypeId":"Basic/Tree","targetPath":"$.a"},
               {"type":"GetRtEntitiesByWellKnownName@1","ckTypeId":"Basic/Tree"},
               {"type":"GetQueryById@1","queryRtId":"x"}]}
            """);

        // GetRtEntitiesByWellKnownName@1 is never capped (bounded by its names), so it is not warned.
        warnings.Select(w => w.Path).Should().Equal("/transformations/0", "/transformations/2");
        warnings.Should().OnlyContain(w => w.Code == "RUNTIME_READ_WITHOUT_TAKE");
        warnings[0].NodeType.Should().Be("GetRtEntitiesByType@1");
        warnings[0].Message.Should().Contain("without take").And.Contain("1000");
    }

    [Theory]
    [InlineData(1000, 0)]
    [InlineData(1001, 1)]
    [InlineData(50000, 1)]
    [InlineData(0, 0)]
    [InlineData(-1, 1)]
    public void TakeAbovePageSize_IsWarned(int take, int expected)
    {
        Find($$"""{"transformations":[{"type":"GetRtEntitiesByType@1","ckTypeId":"Basic/Tree","take":{{take}}}]}""")
            .Should().HaveCount(expected);
    }

    [Fact]
    public void NestedInForEachIfAndSwitch_AreFound()
    {
        var warnings = Find("""
            {"transformations":[
              {"type":"ForEach@1","transformations":[{"type":"GetQueryById@1"}]},
              {"type":"Switch@1","cases":[{"transformations":[{"type":"GetRtEntitiesByType@1"}]}],
               "default":[{"type":"GetRtEntitiesByWellKnownName@1","take":5}]}]}
            """);

        warnings.Select(w => w.Path).Should().Equal("/transformations/0/transformations/0",
            "/transformations/1/cases/0/transformations/0");
    }

    [Fact]
    public void InterfaceRead_AndOtherNodes_AreNotWarned()
    {
        Find("""
            {"transformations":[
              {"type":"GetRtEntitiesByType@1","ckInterfaceId":"System/Named","take":10},
              {"type":"GetRtEntitiesById@1"},
              {"type":"GetAssociationTargets@1"}]}
            """).Should().BeEmpty();
    }

    [Fact]
    public void NoObjectRoot_HasNoWarnings()
    {
        RuntimeReadTakeWarnings.Find(null).Should().BeEmpty();
        Find("[]").Should().BeEmpty();
    }
}
