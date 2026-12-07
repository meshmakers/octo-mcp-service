using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models.Aggregation;
using Meshmakers.Octo.Backend.McpServices.Models.Filters;
using Meshmakers.Octo.Backend.McpServices.Options;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#10356: the aggregation tools read the engine directly and the engine aggregates in memory over every matching
///     entity document (until AB#8917). So they count the matching entities first (no document loaded) and refuse the
///     call above the limit; below it the result is unchanged. The groups of a grouping are paged like entity queries.
/// </summary>
public class RuntimeAggregationLimitTests : TestBase
{
    private const string CkTypeId = "EnergyCommunity-1/Sensor-1";

    private long _matching;
    private RtEntityQueryOptions? _countedOptions;
    private IOctoSession? _countedSession;
    private RtEntityQueryOptions? _aggregatedOptions;
    private IOctoSession? _aggregatedSession;

    public RuntimeAggregationLimitTests()
    {
        MockTenantRepository
            .Setup(r => r.CountRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>()))
            .ReturnsAsync((IOctoSession session, RtCkId<CkTypeId> _, RtEntityQueryOptions options) =>
            {
                _countedSession = session;
                _countedOptions = options;
                return _matching;
            });
    }

    private void EngineReturns(AggregationResult? scalar, IEnumerable<FieldAggregationResult>? grouped = null) =>
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync((IOctoSession session, RtCkId<CkTypeId> _, RtEntityQueryOptions options, int? _, int? _) =>
            {
                _aggregatedSession = session;
                _aggregatedOptions = options;
                return new ResultSet<RtEntity>([], 0, scalar, grouped);
            });

    private static AggregationResult Scalar(double sum) =>
        new(7, [], [], [], [], [new StatisticsResult { AttributePath = "Power", Value = sum }]);

    private static FieldAggregationResult Group(string key, long count) =>
        new(["FacilityId"], [key], count, [], [], [], [], []);

    private static List<FieldAggregationResult> Groups(int n) =>
        Enumerable.Range(0, n).Select(i => Group($"F{i:D3}", i + 1)).ToList();

    private static FieldFilterCriteriaDto PowerAbove(double value) => new()
    {
        Fields = [new FieldFilterDto { AttributePath = "Power", Operator = FilterOperatorDto.GreaterThan, Value = value }]
    };

    private Task<AggregationResultResponse> Aggregation(FieldFilterCriteriaDto? filters = null) =>
        RuntimeAggregationTools.QueryEntitiesAggregation(MockServer.Object, CkTypeId,
            [new AggregationColumnDto { Function = AggregationFunctionDto.sum, AttributePath = "Power" }], filters);

    private Task<AggregationResultResponse> Grouping(int? skip = null, int? take = null) =>
        RuntimeAggregationTools.QueryEntitiesGrouping(MockServer.Object, CkTypeId, ["FacilityId"],
            [new AggregationColumnDto { Function = AggregationFunctionDto.count }], skip: skip, take: take);

    private void VerifyNoUnboundedRead() =>
        MockTenantRepository.Verify(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()),
            Times.Never);

    // ── AC 1: no unbounded load ────────────────────────────────────────────────

    [Fact]
    public async Task Aggregation_OverMoreEntitiesThanTheLimit_IsRefused_WithTypeCountAndLimit_AndOnlyACountRuns()
    {
        EngineReturns(Scalar(1));
        _matching = 1001;

        var result = await Aggregation();

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("1001 entities").And.Contain("EnergyCommunity/Sensor")
            .And.Contain("limit of 1000");
        MockTenantRepository.Verify(r => r.CountRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntityQueryOptions>()), Times.Once);
        VerifyNoUnboundedRead();
    }

    [Fact]
    public async Task Grouping_OverMoreEntitiesThanTheLimit_IsRefused_AndOnlyACountRuns()
    {
        EngineReturns(null, Groups(2));
        _matching = 5000;

        var result = await Grouping();

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("5000 entities").And.Contain("limit of 1000");
        VerifyNoUnboundedRead();
    }

    [Fact]
    public async Task TheCount_UsesTheSameFiltersAndSessionAsTheAggregation()
    {
        EngineReturns(Scalar(1));
        _matching = 3;

        var result = await Aggregation(PowerAbove(10));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        _countedOptions.Should().NotBeNull().And.BeSameAs(_aggregatedOptions,
            "the count and the aggregation run on one RtEntityQueryOptions with the caller's filters");
        _countedSession.Should().NotBeNull().And.BeSameAs(_aggregatedSession,
            "both run in the caller's session, so the same data permissions apply");
    }

    [Fact]
    public async Task ConfiguredLimit_IsEnforced()
    {
        TestServiceProvider.RegisterService(Options.Create(new DynamicToolOptions { MaxAggregationEntityCount = 10 }));
        EngineReturns(Scalar(1));
        _matching = 11;

        var refused = await Aggregation();
        _matching = 10;
        var accepted = await Aggregation();

        refused.ErrorMessage.Should().Contain("11 entities").And.Contain("limit of 10");
        accepted.IsSuccess.Should().BeTrue(accepted.ErrorMessage);
    }

    [Fact]
    public void EffectiveAggregationLimit_FallsBackToTheQueryMaximum()
    {
        new DynamicToolOptions().GetEffectiveMaxAggregationEntityCount().Should().Be(1000);
        new DynamicToolOptions { MaxQueryResultLimit = 200 }.GetEffectiveMaxAggregationEntityCount().Should().Be(200);
        new DynamicToolOptions { MaxAggregationEntityCount = 5000 }.GetEffectiveMaxAggregationEntityCount().Should()
            .Be(5000);
    }

    // ── AC 2: below the limit unchanged ─────────────────────────────────────────

    [Fact]
    public async Task AtTheLimit_TheRowsAreTheEngineResult_AsBefore()
    {
        EngineReturns(Scalar(1234.5));
        _matching = 1000;

        var result = await Aggregation();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Rows.Should().ContainSingle().Which["sum_Power"].Should().Be(1234.5);
        result.Paging.Should().BeNull("a scalar aggregation returns one row");
        MockTenantRepository.Verify(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntityQueryOptions>(), null, null), Times.Once);
    }

    // ── AC 3: groups bounded ────────────────────────────────────────────────────

    [Fact]
    public async Task Groups_WithoutTake_ReturnTheDefaultPage_AndSayHowToFetchTheNext()
    {
        EngineReturns(null, Groups(250));
        _matching = 900;

        var result = await Grouping();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Rows.Should().HaveCount(100);
        result.RowCount.Should().Be(100);
        result.Rows[0]["FacilityId"].Should().Be("F000");
        result.Paging!.Take.Should().Be(100);
        result.Paging.DefaultTakeApplied.Should().BeTrue();
        result.Paging.ReturnedCount.Should().Be(100);
        result.Paging.HasMore.Should().BeTrue();
        result.Paging.NextSkip.Should().Be(100);
        result.Paging.Hint.Should().Contain("skip=100");
    }

    [Fact]
    public async Task Groups_PagedToTheEnd_ReturnEveryGroupExactlyOnce()
    {
        EngineReturns(null, Groups(250));
        _matching = 900;
        var keys = new List<object?>();

        int? skip = 0;
        while (skip != null)
        {
            var page = await Grouping(skip, 100);
            page.IsSuccess.Should().BeTrue(page.ErrorMessage);
            keys.AddRange(page.Rows.Select(r => r["FacilityId"]));
            skip = page.Paging!.NextSkip;
        }

        keys.Should().HaveCount(250).And.OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task Groups_TakeAboveTheMaximum_IsRefused_BeforeAnyEngineCall()
    {
        var result = await Grouping(take: 1001);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith("take 1001 exceeds the maximum of 1000; page with skip");
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()), Times.Never);
        MockTenantRepository.Verify(r => r.CountRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntityQueryOptions>()), Times.Never);
    }
}
