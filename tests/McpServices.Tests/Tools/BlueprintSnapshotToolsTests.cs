using System.Net;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     The blueprint tools say whether a change can be undone and show the values it overwrote. A verdict the service did not
///     give is "not known", never "yes", and stays in the answer.
/// </summary>
public class BlueprintSnapshotToolsTests : ToolTestBase
{
    private const string SnapshotId = "6a0e000000000000000a0001";
    private const string Target = "Shop-2.0.0";

    public BlueprintSnapshotToolsTests() => GivenAuthenticated();

    private static BlueprintReversibilityDto No(params string[] causes) => new()
    {
        Reasons = [.. causes.Select(c => new BlueprintIrreversibleReasonDto { Cause = c, Subject = "s", Message = "m" })]
    };

    private static BlueprintReversibilityDto Yes => new() { IsReversible = true };

    /// <summary>The answer as the MCP transport writes it: nulls are left out unless a member asks for them.</summary>
    private static JsonElement Wire<T>(T response) => JsonSerializer.SerializeToElement(response, McpJsonUtilities.DefaultOptions);

    private void GivenPreview(BlueprintUpdatePreviewDto preview) =>
        MockAssetClient.Setup(c => c.PreviewBlueprintUpdateAsync(DefaultTenantId, It.IsAny<BlueprintUpdateRequestDto>()))
            .ReturnsAsync(preview);

    private void GivenUpdate(BlueprintUpdateResultDto result) =>
        MockAssetClient.Setup(c => c.ApplyBlueprintUpdateAsync(DefaultTenantId, It.IsAny<BlueprintUpdateRequestDto>()))
            .ReturnsAsync(result);

    [Fact]
    public async Task Preview_NotReversible_NamesTheCausesAndTheLostValues()
    {
        GivenPreview(new BlueprintUpdatePreviewDto
        {
            Reversibility = No("CkMigration", "SomethingNew"), SnapshotError = "too large",
            NotRestorable = [new BlueprintNotRestorableAttributeDto { EntityId = "e1", AttributeName = "password" }]
        });

        var result = await BlueprintTools.PreviewBlueprintUpdate(MockServer.Object, Target);

        result.Message.Should().Contain("Can it be undone: NO (CkMigration, SomethingNew)")
            .And.Contain("1 attribute(s) cannot be restored").And.Contain("allowWithoutSnapshot");
        var preview = Wire(result).GetProperty("preview");
        preview.GetProperty("reversibility").GetProperty("reasons")[1].GetProperty("cause").GetString().Should().Be("SomethingNew");
        preview.GetProperty("snapshotError").GetString().Should().Be("too large");
        preview.GetProperty("notRestorable")[0].GetProperty("attributeName").GetString().Should().Be("password");
    }

    [Fact]
    public async Task AnOlderService_IsNotKnown_AndTheNullIsInEveryAnswer()
    {
        GivenPreview(new BlueprintUpdatePreviewDto());
        GivenUpdate(new BlueprintUpdateResultDto { Success = true });
        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(DefaultTenantId, Target, false))
            .ReturnsAsync(new BlueprintApplyResultDto { Success = true });

        var preview = await BlueprintTools.PreviewBlueprintUpdate(MockServer.Object, Target);
        var update = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, confirm: true);
        var install = await BlueprintTools.InstallBlueprint(MockServer.Object, Target);

        foreach (var message in new[] { preview.Message, update.Message, install.Message })
        {
            message.Should().Contain("NOT KNOWN").And.NotContain("undone: yes");
        }

        foreach (var message in new[] { update.Message, install.Message })
        {
            message.Should().Contain("Whether the overwritten values were saved is not known");
        }

        Wire(preview).GetProperty("preview").GetProperty("reversibility").ValueKind.Should().Be(JsonValueKind.Null);
        Wire(update).GetProperty("result").GetProperty("reversibility").ValueKind.Should().Be(JsonValueKind.Null);
        Wire(install).GetProperty("result").GetProperty("snapshots").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task Update_NamesTheSnapshot_AndLeavesTheDecisionToTheServiceByDefault()
    {
        GivenUpdate(new BlueprintUpdateResultDto { Success = true, SnapshotId = SnapshotId, Reversibility = Yes });

        var result = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, confirm: true);

        result.Message.Should().Contain("Can it be undone: yes.")
            .And.Contain($"The overwritten values are saved as snapshot {SnapshotId}.");
        MockAssetClient.Verify(c => c.ApplyBlueprintUpdateAsync(DefaultTenantId,
            It.Is<BlueprintUpdateRequestDto>(r => r.Snapshot == null)), Times.Once);
    }

    /// <summary>Migration mode, and a snapshot that could not be completed without one allowed: the service answers with an id.</summary>
    [Theory]
    [InlineData("MigrationMode")]
    [InlineData("NoSnapshot")]
    [InlineData("SnapshotTooLarge", "NoSnapshot")]
    [InlineData("CkMigration", "NoSnapshot")]
    public async Task ASnapshotWithoutTheValues_IsNeverCalledSaved(params string[] causes)
    {
        GivenUpdate(new BlueprintUpdateResultDto { Success = true, SnapshotId = SnapshotId, Reversibility = No(causes) });
        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(DefaultTenantId, It.IsAny<BlueprintApplyRequestDto>()))
            .ReturnsAsync(new BlueprintApplyResultDto
            {
                Success = true,
                Snapshots = [new BlueprintSnapshotReferenceDto { BlueprintName = "Shop", SnapshotId = SnapshotId, Reversibility = No(causes) }]
            });

        var update = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, confirm: true, allowWithoutSnapshot: true);
        var install = await BlueprintTools.InstallBlueprint(MockServer.Object, Target, force: true, allowWithoutSnapshot: true);

        foreach (var message in new[] { update.Message, install.Message })
        {
            message.Should().Contain($"Snapshot {SnapshotId} was created, but holds none or only a part of the overwritten values")
                .And.NotContain("are saved");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASnapshotTheAnswerDoesNotJudge_IsNotKnown(bool newCause)
    {
        GivenUpdate(new BlueprintUpdateResultDto
        {
            Success = true, SnapshotId = SnapshotId, Reversibility = newCause ? No("CkMigration", "SomethingNew") : null
        });

        var result = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, confirm: true);

        result.Message.Should().Contain($"Whether snapshot {SnapshotId} holds the overwritten values is not known.")
            .And.NotContain("are saved");
    }

    [Fact]
    public async Task Update_NamesWhatIsMissingInASavedSnapshot()
    {
        GivenUpdate(new BlueprintUpdateResultDto
        {
            Success = true, SnapshotId = SnapshotId, Reversibility = No("CkMigration", "ArchiveChange"),
            NotRestorable = [new BlueprintNotRestorableAttributeDto { EntityId = "e1", AttributeName = "password" }]
        });

        var result = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, confirm: true);

        result.Message.Should().Contain(
            $"are saved as snapshot {SnapshotId}, except what the CK model migration changed and the attributes in notRestorable.");
    }

    [Fact]
    public async Task Update_AllowWithoutSnapshot_IsSent_ButReplacesNoConfirm()
    {
        GivenUpdate(new BlueprintUpdateResultDto { Success = true, Reversibility = No("NoSnapshot") });

        var refused = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, allowWithoutSnapshot: true);
        var result = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, confirm: true, allowWithoutSnapshot: true);

        refused.IsSuccess.Should().BeFalse();
        result.Message.Should().Contain("NO (NoSnapshot)").And.Contain("were not saved");
        MockAssetClient.Verify(c => c.ApplyBlueprintUpdateAsync(DefaultTenantId,
            It.Is<BlueprintUpdateRequestDto>(r => r.Snapshot == "AllowWithout")), Times.Once);
        MockAssetClient.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task DryRun_ShowsTheVerdict_ButClaimsNothingAboutASnapshot()
    {
        GivenUpdate(new BlueprintUpdateResultDto { Success = true, Reversibility = No("MigrationMode") });

        var result = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, dryRun: true);

        result.Message.Should().Contain("NO (MigrationMode)").And.NotContain("saved");
    }

    [Fact]
    public async Task Install_ReportsEveryChangedBlueprint()
    {
        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(DefaultTenantId,
                It.Is<BlueprintApplyRequestDto>(r => r.BlueprintId == Target && r.Force && r.Snapshot == "AllowWithout")))
            .ReturnsAsync(new BlueprintApplyResultDto
            {
                Success = true,
                Snapshots =
                [
                    new BlueprintSnapshotReferenceDto { BlueprintName = "Shop", SnapshotId = SnapshotId, Reversibility = Yes },
                    new BlueprintSnapshotReferenceDto { BlueprintName = "Base", Reversibility = No("NoSnapshot") }
                ]
            });

        var result = await BlueprintTools.InstallBlueprint(MockServer.Object, Target, force: true, allowWithoutSnapshot: true);

        result.IsSuccess.Should().BeTrue();
        result.Message.Should().Contain($"'Shop': Can it be undone: yes. The overwritten values are saved as snapshot {SnapshotId}, " +
                "except values a warning names as not restorable.")
            .And.Contain("'Base': Can it be undone: NO (NoSnapshot). The overwritten values were not saved; there is no way back");
    }

    /// <summary>An empty list is the answer of a first install and of an installation that saves nothing.</summary>
    [Fact]
    public async Task Install_WithoutASnapshot_SaysSo()
    {
        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(DefaultTenantId, Target, true))
            .ReturnsAsync(new BlueprintApplyResultDto { Success = true, Snapshots = [] });

        var result = await BlueprintTools.InstallBlueprint(MockServer.Object, Target, force: true);

        result.Message.Should().Contain("No snapshot. ")
            .And.Contain("If the install changed an installed blueprint, the overwritten values were not saved and there is no way back")
            .And.NotContain("NOT KNOWN");
    }

    [Theory]
    [InlineData(BlueprintSnapshotException.SnapshotTooLarge, true)]
    [InlineData(BlueprintSnapshotException.SnapshotFailed, true)]
    [InlineData(BlueprintSnapshotException.UpdateRunning, false)]
    public async Task AnOperationStoppedByItsSnapshot_ReportsCodeDetailAndNextStep(string code, bool offersTheOption)
    {
        var stopped = new BlueprintSnapshotException(code, Target, "the raised CK models stay.");
        MockAssetClient.Setup(c => c.ApplyBlueprintUpdateAsync(DefaultTenantId, It.IsAny<BlueprintUpdateRequestDto>()))
            .ThrowsAsync(stopped);
        MockAssetClient.Setup(c => c.ApplyBlueprintAsync(DefaultTenantId, Target, false)).ThrowsAsync(stopped);

        var update = await BlueprintTools.UpdateBlueprint(MockServer.Object, Target, confirm: true);
        var install = await BlueprintTools.InstallBlueprint(MockServer.Object, Target);

        foreach (var result in new AssetResponse[] { update, install })
        {
            result.IsSuccess.Should().BeFalse();
            result.ErrorCode.Should().Be(code);
            result.ErrorMessage.Should().Contain("the raised CK models stay. ");
            result.ErrorMessage!.Contains("allowWithoutSnapshot=true").Should().Be(offersTheOption);
        }
    }

    // ---- list_blueprint_snapshots ----

    [Fact]
    public async Task List_ReturnsTheSnapshots_AndKeepsAnUnknownVerdict()
    {
        MockAssetClient.Setup(c => c.ListBlueprintSnapshotsAsync(DefaultTenantId, "Shop", It.IsAny<CancellationToken>()))
            .ReturnsAsync([new BlueprintSnapshotDto { SnapshotId = SnapshotId, BlueprintName = "Shop" }]);

        var result = await BlueprintTools.ListBlueprintSnapshots(MockServer.Object, "Shop");

        result.IsSuccess.Should().BeTrue();
        result.TotalCount.Should().Be(1);
        var snapshot = Wire(result).GetProperty("snapshots")[0];
        snapshot.GetProperty("snapshotId").GetString().Should().Be(SnapshotId);
        snapshot.GetProperty("reversibility").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task List_Empty_DoesNotClaimThatNoUpdateRan()
    {
        MockAssetClient.Setup(c => c.ListBlueprintSnapshotsAsync(DefaultTenantId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync([]);

        var result = await BlueprintTools.ListBlueprintSnapshots(MockServer.Object);

        result.IsSuccess.Should().BeTrue();
        result.Message.Should().Contain("may not save overwritten values");
    }

    // ---- get_blueprint_snapshot ----

    private void GivenSnapshot(int skip, int take, BlueprintSnapshotDetailsDto snapshot) =>
        MockAssetClient.Setup(c => c.GetBlueprintSnapshotAsync(DefaultTenantId, SnapshotId, skip, take, It.IsAny<CancellationToken>()))
            .ReturnsAsync(snapshot);

    private static BlueprintSnapshotDetailsDto Page(int entityCount) => new()
    {
        SnapshotId = SnapshotId, BlueprintName = "Shop", FromVersion = "1.0.0", ToVersion = "2.0.0", EntityCount = entityCount,
        Reversibility = Yes,
        Entities =
        [
            new BlueprintSnapshotEntityDto
            {
                CkTypeId = "Demo/A", RtId = "e1", Action = "Changed",
                Attributes =
                [
                    new BlueprintSnapshotAttributeDto { Name = "text", HadValue = true, IsWritten = true, Before = "old", Written = "new" },
                    new BlueprintSnapshotAttributeDto { Name = "secret", HadValue = true, IsWritten = true, IsWithheld = true }
                ]
            }
        ]
    };

    [Fact]
    public async Task Get_ReturnsOldAndNewValues_AndThePaging()
    {
        GivenSnapshot(2, 1, Page(4));
        GivenSnapshot(3, 1, Page(4));

        var first = await BlueprintTools.GetBlueprintSnapshot(MockServer.Object, SnapshotId, 2, 1);
        var last = await BlueprintTools.GetBlueprintSnapshot(MockServer.Object, SnapshotId, 3, 1);

        first.IsSuccess.Should().BeTrue();
        (first.HasMore, first.NextSkip).Should().Be((true, 3));
        first.Message.Should().Contain("skip=3").And.NotContain("NOT SHOWN COMPLETELY");
        (last.HasMore, last.NextSkip).Should().Be((false, null));
        var attributes = Wire(first).GetProperty("snapshot").GetProperty("entities")[0].GetProperty("attributes");
        (attributes[0].GetProperty("before").GetString(), attributes[0].GetProperty("written").GetString()).Should().Be(("old", "new"));
        attributes[1].GetProperty("isWithheld").GetBoolean().Should().BeTrue();
        attributes[1].GetProperty("hadValue").GetBoolean().Should().BeTrue();
    }

    [Fact]
    public async Task Get_AnIncompleteSnapshot_IsNamed()
    {
        var snapshot = Page(1);
        snapshot.IsIncomplete = true;
        snapshot.HiddenEntityCount = 1;
        GivenSnapshot(0, 100, snapshot);

        var result = await BlueprintTools.GetBlueprintSnapshot(MockServer.Object, SnapshotId);

        result.Message.Should().Contain("NOT SHOWN COMPLETELY: 1 entity(ies)");
    }

    [Theory]
    [InlineData("", 0, 100)]
    [InlineData("..", 0, 100)]
    [InlineData("a/b", 0, 100)]
    [InlineData(SnapshotId, -1, 100)]
    [InlineData(SnapshotId, 0, 0)]
    [InlineData(SnapshotId, 0, 1001)]
    public async Task Get_AnInvalidArgument_IsRefusedWithoutACall(string snapshotId, int skip, int take)
    {
        var result = await BlueprintTools.GetBlueprintSnapshot(MockServer.Object, snapshotId, skip, take);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().NotBeNullOrEmpty();
        MockAssetClient.VerifyNoOtherCalls();
    }

    // ---- both reading tools ----

    private async Task<AssetResponse[]> ReadBothAsync() =>
    [
        await BlueprintTools.ListBlueprintSnapshots(MockServer.Object),
        await BlueprintTools.GetBlueprintSnapshot(MockServer.Object, SnapshotId)
    ];

    private void GivenBothThrow(Exception exception)
    {
        MockAssetClient.Setup(c => c.ListBlueprintSnapshotsAsync(DefaultTenantId, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(exception);
        MockAssetClient.Setup(c => c.GetBlueprintSnapshotAsync(DefaultTenantId, SnapshotId, 0, 100, It.IsAny<CancellationToken>()))
            .ThrowsAsync(exception);
    }

    [Fact]
    public async Task AnOlderAssetService_IsNamed()
    {
        GivenBothThrow(new BlueprintSnapshotsUnsupportedException());

        (await ReadBothAsync()).Should().AllSatisfy(r =>
        {
            r.IsSuccess.Should().BeFalse();
            r.ErrorCode.Should().Be(BlueprintTools.SnapshotsUnsupported);
        });
    }

    [Fact]
    public async Task ATokenOfAnotherTenant_ReportsTheCodeOfTheService()
    {
        GivenBothThrow(new ServiceClientResultException("Forbidden", HttpStatusCode.Forbidden)
        {
            ResponseContent = """{"message":"Access is denied.","code":"TenantMismatch"}"""
        });

        (await ReadBothAsync()).Should().AllSatisfy(r =>
        {
            r.IsSuccess.Should().BeFalse();
            r.ErrorCode.Should().Be("TenantMismatch");
        });
    }

    [Fact]
    public async Task Unauthenticated_ReturnsAuthError()
    {
        GivenUnauthenticated();

        (await ReadBothAsync()).Should().AllSatisfy(r => r.ErrorMessage.Should().Contain("Not authenticated"));
        MockAssetClient.VerifyNoOtherCalls();
    }

    /// <summary>The list carries no values; the single snapshot does.</summary>
    [Theory]
    [InlineData(nameof(BlueprintTools.ListBlueprintSnapshots), McpRiskLevel.Low)]
    [InlineData(nameof(BlueprintTools.GetBlueprintSnapshot), McpRiskLevel.Medium)]
    public void RiskLevel_FollowsWhatTheToolReturns(string method, McpRiskLevel expected) =>
        typeof(BlueprintTools).GetMethod(method)!.GetCustomAttribute<McpRiskAttribute>()!.Level.Should().Be(expected);
}
