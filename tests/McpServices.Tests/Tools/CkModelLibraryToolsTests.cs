using System.Net;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using ModelContextProtocol;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

public class CkModelLibraryToolsTests : ToolTestBase
{
    public CkModelLibraryToolsTests()
    {
        GivenAuthenticated();
    }

    [Fact]
    public async Task ListCatalogs_HappyPath_ReturnsList()
    {
        MockAssetClient.Setup(c => c.GetCkModelCatalogsAsync())
            .ReturnsAsync([new CkModelCatalogDto { Name = "PublicGitHubCatalog" }]);

        var result = await CkModelLibraryTools.ListCatalogs(MockServer.Object);

        result.IsSuccess.Should().BeTrue();
        result.Catalogs.Should().HaveCount(1);
    }

    [Fact]
    public async Task ListCatalogs_Unauthenticated_ReturnsAuthError()
    {
        GivenUnauthenticated();
        var result = await CkModelLibraryTools.ListCatalogs(MockServer.Object);
        result.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task ListCatalogModels_HappyPath_PassesFilters()
    {
        MockAssetClient.Setup(c => c.ListCkModelCatalogModelsAsync("cat", "energy", 0, 50))
            .ReturnsAsync(new CkModelCatalogListResponseDto
            {
                Items = [new CkModelCatalogItemDto { Id = "Energy-1", Name = "Energy" }],
                TotalCount = 1
            });

        var result = await CkModelLibraryTools.ListCatalogModels(MockServer.Object, "cat", "energy", 0, 50);

        result.IsSuccess.Should().BeTrue();
        result.Models!.Items.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetCatalogModelTypes_HappyPath_ReturnsThePageAndImportsNothing()
    {
        MockAssetClient.Setup(c => c.GetCkCatalogModelTypesAsync("PublicGitHubCatalog", "Basic-2.7.0", "location", 0, 20))
            .ReturnsAsync(new CkCatalogModelTypesResponseDto
            {
                ModelId = "Basic-2.7.0", TotalCount = 30, ModelTypeCount = 80, Skip = 0, Take = 20,
                Types = Enumerable.Range(0, 20).Select(i => new CkCatalogTypeDto { TypeId = $"Basic/T{i}" }).ToList()
            });

        var result = await CkModelLibraryTools.GetCatalogModelTypes(MockServer.Object, "PublicGitHubCatalog",
            "Basic-2.7.0", "location");

        result.IsSuccess.Should().BeTrue();
        result.Model!.Types.Should().HaveCount(20);
        result.Message.Should().Contain("20 of 30").And.Contain("not imported").And.Contain("skip=20");
        MockAssetClient.Verify(c => c.ImportFromCatalogAsync(It.IsAny<string>(), It.IsAny<ImportFromCatalogRequestDto>()),
            Times.Never);
    }

    [Theory]
    [InlineData("CkCatalogNotFound")]
    [InlineData("CkCatalogModelNotFound")]
    [InlineData("InvalidCkModelId")]
    public async Task GetCatalogModelTypes_Refusal_PassesTheStableCode(string code)
    {
        MockAssetClient.Setup(c => c.GetCkCatalogModelTypesAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>()))
            .ThrowsAsync(new ServiceClientResultException($$"""{"title":"t","status":404,"detail":"d","code":"{{code}}"}""",
                HttpStatusCode.NotFound) { ResponseContent = $$"""{"title":"t","status":404,"detail":"d","code":"{{code}}"}""" });

        var result = await CkModelLibraryTools.GetCatalogModelTypes(MockServer.Object, "cat", "Basic-9.9.9");

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(code);
    }

    [Fact]
    public async Task GetCatalogModelTypes_OldServerWithoutTheRoute_SaysUnsupported()
    {
        MockAssetClient.Setup(c => c.GetCkCatalogModelTypesAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>()))
            .ThrowsAsync(new ServiceClientResultException("The call was not successful", HttpStatusCode.NotFound));

        var result = await CkModelLibraryTools.GetCatalogModelTypes(MockServer.Object, "cat", "Basic-2.7.0");

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(CkModelLibraryTools.CatalogModelTypesUnsupported);
    }

    [Theory]
    [InlineData("", "Basic-2.7.0")]
    [InlineData("cat", " ")]
    public async Task GetCatalogModelTypes_MissingArgument_IsRefusedBeforeAnyCall(string catalogName, string modelId)
    {
        var result = await CkModelLibraryTools.GetCatalogModelTypes(MockServer.Object, catalogName, modelId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("catalogName and modelId are required");
        MockAssetClient.Verify(c => c.GetCkCatalogModelTypesAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Theory]
    [InlineData("..", "Basic-2.7.0", "catalogName")]
    [InlineData("cat/x", "Basic-2.7.0", "catalogName")]
    [InlineData("cat", "..", "modelId")]
    [InlineData("cat", "Basic-2.7.0/../x", "modelId")]
    public async Task GetCatalogModelTypes_ValueThatIsNoSinglePathSegment_IsRefused(string catalogName, string modelId,
        string named)
    {
        var result = await CkModelLibraryTools.GetCatalogModelTypes(MockServer.Object, catalogName, modelId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(BlueprintTools.InvalidRouteSegment);
        result.ErrorMessage.Should().Contain(named);
        MockAssetClient.Verify(c => c.GetCkCatalogModelTypesAsync(It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>()), Times.Never);
    }

    [Fact]
    public async Task GetCatalogModelTypes_Unauthenticated_ReturnsAuthError()
    {
        GivenUnauthenticated();
        var result = await CkModelLibraryTools.GetCatalogModelTypes(MockServer.Object, "cat", "Basic-2.7.0");
        result.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task RefreshCatalogs_NoCatalogName_CallsSdkWithNull()
    {
        var result = await CkModelLibraryTools.RefreshCatalogs(MockServer.Object);

        result.IsSuccess.Should().BeTrue();
        MockAssetClient.Verify(c => c.RefreshCkModelCatalogsAsync(null), Times.Once);
    }

    [Fact]
    public async Task RefreshCatalogs_SpecificCatalog_CallsSdk()
    {
        var result = await CkModelLibraryTools.RefreshCatalogs(MockServer.Object, "myCat");

        result.IsSuccess.Should().BeTrue();
        result.CatalogName.Should().Be("myCat");
        MockAssetClient.Verify(c => c.RefreshCkModelCatalogsAsync("myCat"), Times.Once);
    }

    [Fact]
    public async Task GetLibraryStatus_HappyPath_ReturnsStatus()
    {
        MockAssetClient.Setup(c => c.GetLibraryStatusAsync(DefaultTenantId))
            .ReturnsAsync(new CkModelLibraryStatusResponseDto
            {
                Items = [new CkModelLibraryStatusItemDto { Name = "Industry.Energy" }],
                ModelsNeedingActionCount = 0
            });

        var result = await CkModelLibraryTools.GetLibraryStatus(MockServer.Object);

        result.IsSuccess.Should().BeTrue();
        result.Status!.Items.Should().HaveCount(1);
    }

    [Fact]
    public async Task GetLibraryStatus_NamesIndexProblems_AndUnknownCounts_ButNotModelsThatAreNotAvailable()
    {
        static CkModelLibraryStatusItemDto Item(int? failed, int? missing, string state = "Available") => new()
        {
            Name = "M", InstalledVersion = "1.0.0", ModelState = state, FailedIndexCount = failed, MissingIndexCount = missing
        };
        MockAssetClient.Setup(c => c.GetLibraryStatusAsync(DefaultTenantId))
            .ReturnsAsync(new CkModelLibraryStatusResponseDto
            {
                Items = [Item(1, 0), Item(0, 2), Item(0, 0), Item(null, null), Item(null, null, "ResolveFailed")]
            });

        var result = await CkModelLibraryTools.GetLibraryStatus(MockServer.Object);

        result.Message.Should().Contain("2 with failed or missing indexes").And.Contain("The indexes of 1 model(s) are not (all) known");
    }

    /// <summary>The MCP serializer leaves out nulls; a counter that is not known must still be in the answer.</summary>
    [Fact]
    public async Task GetLibraryStatus_WritesAnUnknownIndexCountAsNull()
    {
        MockAssetClient.Setup(c => c.GetLibraryStatusAsync(DefaultTenantId))
            .ReturnsAsync(new CkModelLibraryStatusResponseDto
            {
                Items = [new CkModelLibraryStatusItemDto { Name = "M", FailedIndexCount = 1, MissingIndexCount = null }]
            });

        var result = await CkModelLibraryTools.GetLibraryStatus(MockServer.Object);

        var item = JsonSerializer.SerializeToElement(result, McpJsonUtilities.DefaultOptions)
            .GetProperty("status").GetProperty("items")[0];
        item.GetProperty("failedIndexCount").GetInt32().Should().Be(1);
        item.GetProperty("missingIndexCount").ValueKind.Should().Be(JsonValueKind.Null);
    }

    private static CkIndexStatesResponseDto IndexStates()
    {
        static CkIndexStateItemDto Item(string type, string? state, int collections, params string?[] affected) => new()
        {
            CkModelId = "Demo-1.0.0", CkTypeId = type, IndexType = "unique", Fields = ["serial"], IsUnique = true,
            State = state, CollectionCount = collections,
            ErrorText = state == "failed" ? "E11000 duplicate key error" : null,
            AffectedCollections = affected.Select((s, i) => new CkIndexStateCollectionDto { CollectionName = $"C{i}", State = s })
                .ToList()
        };
        return new CkIndexStatesResponseDto
        {
            EvaluatedTypeCount = 5, FailedCount = 1, MissingCount = 1, UnknownCount = 1,
            Items =
            [
                Item("Demo/A", "applied", 1), Item("Demo/F", "failed", 1, "failed"), Item("Demo/M", "missing", 1, "missing"),
                Item("Demo/N", null, 0), Item("Demo/U", null, 1, (string?)null)
            ]
        };
    }

    private void GivenIndexStates(CkIndexStatesResponseDto states, string? modelName = null, string? ckTypeId = null) =>
        MockAssetClient.Setup(c => c.GetIndexStatesAsync(DefaultTenantId, modelName, ckTypeId, null, It.IsAny<CancellationToken>()))
            .ReturnsAsync(states);

    [Fact]
    public async Task GetIndexStates_ListsFailedMissingAndUnknown_WithTheCountsOfTheWholeSelection()
    {
        GivenIndexStates(IndexStates(), "Demo", "Demo/F");

        var result = await CkModelLibraryTools.GetIndexStates(MockServer.Object, "Demo", "Demo/F");

        result.IsSuccess.Should().BeTrue();
        result.TenantId.Should().Be(DefaultTenantId);
        result.Items.Select(i => i.State).Should().Equal("failed", "missing", "unknown");
        result.Items[0].ErrorText.Should().Be("E11000 duplicate key error");
        result.Items[2].AffectedCollections.Should().ContainSingle().Which.State.Should().Be("unknown");
        new[]
        {
            result.EvaluatedTypeCount, result.DeclaredIndexCount, result.AppliedCount, result.FailedCount, result.MissingCount,
            result.UnknownCount, result.NoCollectionCount, result.TotalCount
        }.Should().Equal(5, 5, 1, 1, 1, 1, 1, 3);
        result.AllCollectionsRead.Should().BeFalse();
        result.HasMore.Should().BeFalse();
        result.Message.Should().Contain("1 failed, 1 missing, 1 unknown").And.Contain("could not be read");
    }

    /// <summary>The service counts such an index as failed only, so its unknown count is 0.</summary>
    [Fact]
    public async Task GetIndexStates_AFailedIndexWithAnUnreadCollection_IsNotReportedAsComplete()
    {
        var states = IndexStates();
        states.UnknownCount = 0;
        states.Items = [states.Items[1]];
        states.Items[0].CollectionCount = 2;
        states.Items[0].AffectedCollections.Add(new CkIndexStateCollectionDto { CollectionName = "Other" });
        GivenIndexStates(states);

        var result = await CkModelLibraryTools.GetIndexStates(MockServer.Object);

        result.UnknownCount.Should().Be(0);
        result.AllCollectionsRead.Should().BeFalse();
    }

    [Fact]
    public async Task GetIndexStates_IncludeAll_IsPaged()
    {
        GivenIndexStates(IndexStates());
        var first = await CkModelLibraryTools.GetIndexStates(MockServer.Object, includeAll: true, take: 4);
        GivenIndexStates(IndexStates());
        var second = await CkModelLibraryTools.GetIndexStates(MockServer.Object, includeAll: true, skip: 4, take: 4);

        first.Items.Select(i => i.State).Should().Equal("applied", "failed", "missing", "noCollection");
        first.TotalCount.Should().Be(5);
        first.HasMore.Should().BeTrue();
        first.Message.Should().Contain("skip=4");
        second.Items.Should().ContainSingle();
        second.HasMore.Should().BeFalse();
    }

    [Fact]
    public async Task GetIndexStates_EveryIndexApplied_ListsNothing()
    {
        var states = IndexStates();
        states.FailedCount = states.MissingCount = states.UnknownCount = 0;
        states.Items = [states.Items[0], states.Items[3]];
        GivenIndexStates(states);

        var result = await CkModelLibraryTools.GetIndexStates(MockServer.Object);

        result.Items.Should().BeEmpty();
        result.AllCollectionsRead.Should().BeTrue();
        result.Message.Should().NotContain("could not be read");
    }

    [Fact]
    public async Task GetIndexStates_NoCheckedType_IsAnError_NotAHealthyTenant()
    {
        GivenIndexStates(new CkIndexStatesResponseDto(), "Demo-1.0.0");

        var result = await CkModelLibraryTools.GetIndexStates(MockServer.Object, "Demo-1.0.0");

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(CkModelLibraryTools.NoTypeEvaluated);
    }

    [Fact]
    public async Task GetIndexStates_AnOlderAssetService_IsNamed()
    {
        MockAssetClient.Setup(c => c.GetIndexStatesAsync(DefaultTenantId, null, null, null, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new CkIndexStatesUnsupportedException());

        var result = await CkModelLibraryTools.GetIndexStates(MockServer.Object);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(CkModelLibraryTools.IndexStatesUnsupported);
        result.ErrorMessage.Should().Contain("does not offer the index states");
    }

    [Theory]
    [InlineData(-1, 100)]
    [InlineData(0, 0)]
    [InlineData(0, 1001)]
    public async Task GetIndexStates_APageOutsideTheBounds_IsRefusedWithoutACall(int skip, int take)
    {
        var result = await CkModelLibraryTools.GetIndexStates(MockServer.Object, skip: skip, take: take);

        result.IsSuccess.Should().BeFalse();
        MockAssetClient.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetIndexStates_Unauthenticated_ReturnsAuthError()
    {
        GivenUnauthenticated();

        var result = await CkModelLibraryTools.GetIndexStates(MockServer.Object);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Not authenticated");
        MockAssetClient.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task CheckDependencies_MissingFields_ReturnsValidationError()
    {
        var result = await CkModelLibraryTools.CheckDependencies(MockServer.Object, "", "");
        result.IsSuccess.Should().BeFalse();
    }

    [Fact]
    public async Task CheckDependencies_HappyPath_PassesBatchOfOne()
    {
        MockAssetClient.Setup(c => c.ResolveDependenciesBatchAsync(DefaultTenantId,
                It.Is<List<ImportFromCatalogRequestDto>>(l =>
                    l.Count == 1 && l[0].CatalogName == "cat" && l[0].ModelId == "Industry.Energy-2.0.0")))
            .ReturnsAsync(new BatchDependencyResolutionResponseDto
            {
                ModelsToImport = ["Industry.Energy-2.0.0", "Industry.Basic-2.0.0"]
            });

        var result = await CkModelLibraryTools.CheckDependencies(MockServer.Object,
            "cat", "Industry.Energy-2.0.0");

        result.IsSuccess.Should().BeTrue();
        result.Resolution!.ModelsToImport.Should().HaveCount(2);
    }

    [Fact]
    public async Task CheckUpgrade_BreakingChanges_FormatsBreakingNotice()
    {
        MockAssetClient.Setup(c => c.CheckUpgradeAsync(DefaultTenantId,
                It.Is<ImportFromCatalogRequestDto>(r => r.ModelId == "Energy-3.0.0")))
            .ReturnsAsync(new UpgradeCheckResponseDto
            {
                UpgradeNeeded = true,
                InstalledVersion = "Energy-2.0.0",
                TargetVersion = "Energy-3.0.0",
                HasBreakingChanges = true
            });

        var result = await CkModelLibraryTools.CheckUpgrade(MockServer.Object, "cat", "Energy-3.0.0");

        result.IsSuccess.Should().BeTrue();
        result.Message.Should().Contain("BREAKING CHANGES");
    }

    [Fact]
    public async Task ImportFromCatalog_NothingToDo_ReturnsSuccessWithoutJobs()
    {
        MockAssetClient.Setup(c => c.ResolveDependenciesBatchAsync(DefaultTenantId,
                It.IsAny<List<ImportFromCatalogRequestDto>>()))
            .ReturnsAsync(new BatchDependencyResolutionResponseDto { ModelsToImport = [] });

        var result = await CkModelLibraryTools.ImportFromCatalog(MockServer.Object, "cat", "Energy-1");

        result.IsSuccess.Should().BeTrue();
        result.JobId.Should().BeNull();
        result.Message.Should().Contain("already up to date");
        MockAssetClient.Verify(c => c.ImportFromCatalogBatchAsync(
            It.IsAny<string>(), It.IsAny<ImportFromCatalogBatchRequestDto>()), Times.Never);
    }

    [Fact]
    public async Task ImportFromCatalog_HappyPath_ResolvesDepsThenImports()
    {
        MockAssetClient.Setup(c => c.ResolveDependenciesBatchAsync(DefaultTenantId,
                It.IsAny<List<ImportFromCatalogRequestDto>>()))
            .ReturnsAsync(new BatchDependencyResolutionResponseDto
            {
                ModelsToImport = ["Energy-2.0.0", "Basic-2.0.0"]
            });
        MockAssetClient.Setup(c => c.ImportFromCatalogBatchAsync(DefaultTenantId,
                It.Is<ImportFromCatalogBatchRequestDto>(r =>
                    r.CatalogName == "cat" && r.ModelIds.Count == 2)))
            .ReturnsAsync(new BatchImportResponseDto { JobId = "job1" });

        var result = await CkModelLibraryTools.ImportFromCatalog(MockServer.Object, "cat", "Energy-2.0.0");

        result.IsSuccess.Should().BeTrue();
        result.JobId.Should().Be("job1");
        result.Message.Should().Contain("job1");
        result.ModelsToImport.Should().HaveCount(2);
    }

    [Fact]
    public async Task FixAllModels_NothingNeedsAction_ReturnsEarly()
    {
        MockAssetClient.Setup(c => c.GetLibraryStatusAsync(DefaultTenantId))
            .ReturnsAsync(new CkModelLibraryStatusResponseDto { Items = [], ModelsNeedingActionCount = 0 });

        var result = await CkModelLibraryTools.FixAllModels(MockServer.Object, confirm: false);

        result.IsSuccess.Should().BeTrue();
        result.Message.Should().Contain("up to date");
        MockAssetClient.Verify(c => c.ResolveDependenciesBatchAsync(
            It.IsAny<string>(), It.IsAny<List<ImportFromCatalogRequestDto>>()), Times.Never);
    }

    [Fact]
    public async Task FixAllModels_NeedsConfirm_ReturnsModelList()
    {
        MockAssetClient.Setup(c => c.GetLibraryStatusAsync(DefaultTenantId))
            .ReturnsAsync(new CkModelLibraryStatusResponseDto
            {
                Items =
                [
                    new CkModelLibraryStatusItemDto
                    {
                        Name = "Energy",
                        NeedsAction = true,
                        IsServiceManaged = false,
                        IsCompatible = true,
                        CatalogName = "cat",
                        FullModelId = "Energy-2.0.0"
                    }
                ],
                ModelsNeedingActionCount = 1
            });
        MockAssetClient.Setup(c => c.ResolveDependenciesBatchAsync(DefaultTenantId,
                It.IsAny<List<ImportFromCatalogRequestDto>>()))
            .ReturnsAsync(new BatchDependencyResolutionResponseDto { ModelsToImport = ["Energy-2.0.0"] });

        var result = await CkModelLibraryTools.FixAllModels(MockServer.Object, confirm: false);

        result.IsSuccess.Should().BeFalse();
        result.ModelsToImport.Should().Contain("Energy-2.0.0");
        result.ErrorMessage.Should().Contain("confirm=true").And.Contain("Energy-2.0.0");
        MockAssetClient.Verify(c => c.ImportFromCatalogBatchAsync(
            It.IsAny<string>(), It.IsAny<ImportFromCatalogBatchRequestDto>()), Times.Never);
    }

    [Fact]
    public async Task FixAllModels_WithConfirm_EnqueuesImports()
    {
        MockAssetClient.Setup(c => c.GetLibraryStatusAsync(DefaultTenantId))
            .ReturnsAsync(new CkModelLibraryStatusResponseDto
            {
                Items =
                [
                    new CkModelLibraryStatusItemDto
                    {
                        Name = "Energy",
                        NeedsAction = true,
                        IsServiceManaged = false,
                        IsCompatible = true,
                        CatalogName = "cat",
                        FullModelId = "Energy-2.0.0"
                    }
                ],
                ModelsNeedingActionCount = 1
            });
        MockAssetClient.Setup(c => c.ResolveDependenciesBatchAsync(DefaultTenantId,
                It.IsAny<List<ImportFromCatalogRequestDto>>()))
            .ReturnsAsync(new BatchDependencyResolutionResponseDto { ModelsToImport = ["Energy-2.0.0"] });
        MockAssetClient.Setup(c => c.ImportFromCatalogBatchAsync(DefaultTenantId,
                It.IsAny<ImportFromCatalogBatchRequestDto>()))
            .ReturnsAsync(new BatchImportResponseDto { JobId = "job1" });

        var result = await CkModelLibraryTools.FixAllModels(MockServer.Object, confirm: true);

        result.IsSuccess.Should().BeTrue();
        result.JobId.Should().Be("job1");
        result.Message.Should().Contain("job1");
    }
}
