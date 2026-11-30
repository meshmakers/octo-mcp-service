using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services.Agents;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     The attribute names the proposal store writes and reads (AB#8480). Entities are keyed by each attribute's
///     <c>name</c> in the type, not by the attribute definition id: System.Ai 4.15 ActionRecord stores ActionStatus as
///     <c>Status</c>, ToolName as <c>Tool</c>, BeforeState/AfterState as <c>Before</c>/<c>After</c>, ActionReason as
///     <c>Reason</c>; Run stores RunStatus as <c>Status</c>. The first version used the definition ids, which a real
///     tenant refuses or never reads (found in the lane end-to-end of AB#6062).
/// </summary>
public class AgentProposalStoreTests
{
    // octo-ai-services src/SystemAiCkModel/ConstructionKit/types/actionRecord.yaml (System.Ai 4.15.0), attribute names.
    private static readonly string[] ActionRecordAttributeNames =
        ["Tool", "TargetRef", "ChangeKind", "Before", "After", "UndoKind", "UndoInstruction", "Reason", "Status", "DecidedBy"];

    private static ProposalPayload Payload() => new()
    {
        ToolName = "import_ck_model",
        Arguments = "{}",
        TenantId = "t1",
        PayloadHash = new string('a', 64),
        Title = "t",
        Description = "d",
        Affected = [],
        Changes = [],
        Risk = "Low",
        RunId = OctoObjectId.GenerateNewId().ToString(),
        UserId = "u",
        AgentClientId = "a",
        ProposedAt = DateTimeOffset.UtcNow,
        ExpiresAt = DateTimeOffset.UtcNow.AddHours(1)
    };

    [Fact]
    public void BuildRecord_WritesOnlyAttributeNamesOfTheActionRecordType()
    {
        var record = AgentProposalStore.BuildRecord(Payload(), new ProposalBefore([]), "ref");

        record.Attributes.Keys.Should().BeSubsetOf(ActionRecordAttributeNames);
        record.Attributes.Keys.Should().Contain(["Tool", "Before", "After", "Reason", "Status"]);
        record.GetAttributeValueOrDefault("Status").Should().Be(AgentProposals.StatusProposed);
        JsonDocument.Parse((string)record.GetAttributeValueOrDefault("After")!).RootElement
            .GetProperty("toolName").GetString().Should().Be("import_ck_model");
    }

    [Theory]
    [InlineData("u", "a", 1, true)]
    [InlineData("u", "a", 0, true)]
    [InlineData("other", "a", 1, false)]
    [InlineData("u", "other-agent", 1, false)]
    [InlineData("u", "a", 2, false)]
    public void EvaluateRun_ReadsTheRunByItsAttributeNames(string initiator, string actor, int status, bool ok)
    {
        var run = new RtEntity { RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>("System.Ai/Run") };
        run.SetAttributeValue("InitiatorUserId", AttributeValueTypesDto.String, initiator);
        run.SetAttributeValue("ActorClientId", AttributeValueTypesDto.String, actor);
        run.SetAttributeValue("Status", AttributeValueTypesDto.Enum, status);

        AgentProposalStore.EvaluateRun(run, run.RtId.ToString(), "u", "a").Ok.Should().Be(ok);
    }
}
