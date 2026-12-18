using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models.Aggregation;
using Meshmakers.Octo.Backend.McpServices.Models.Filters;
using Meshmakers.Octo.Backend.McpServices.Options;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#11256: the aggregation tools run inside the engine's <see cref="RuntimeAggregationBound" /> (always Enforce) and
///     issue no pre-count query. <see cref="EngineAggregationFake" /> runs the engine's own check under the ambient
///     limits, so a tool that opens no scope loads everything and is not refused.
/// </summary>
public class RuntimeAggregationLimitTests : TestBase
{
    private const string CkTypeId = "EnergyCommunity-1/Sensor-1";
    private const string RuntimeTypeId = "EnergyCommunity/Sensor";
    private const string QueryRtId = "507f1f77bcf86cd799439011";

    private const string Scalar = "query_entities_aggregation";
    private const string Grouped = "query_entities_grouping";
    private const string PersistedScalar = "execute_runtime_query/RtAggregationRtQuery";
    private const string PersistedGrouped = "execute_runtime_query/RtGroupingAggregationRtQuery";

    private readonly EngineAggregationFake _engine;
    private AggregationResult? _scalar = ScalarResult(1);
    private IReadOnlyList<FieldAggregationResult> _groups = Groups(2);
    private RtEntityQueryOptions? _aggregatedOptions;
    private int _engineCalls;

    public RuntimeAggregationLimitTests()
    {
        // The engine's group count resolves the group-by path on the CK type.
        var type = CkGraphTestBuilder.BuildType(CkTypeId, ("FacilityId", AttributeValueTypesDto.String, null),
            ("Power", AttributeValueTypesDto.Double, null));
        MockCkCacheService.Setup(c => c.GetRtCkType(It.IsAny<string>(), It.IsAny<RtCkId<CkTypeId>>())).Returns(type);
        CkGraphTestBuilder.SetupTryGetRtCkType(MockCkCacheService, type);
        _engine = new EngineAggregationFake(MockCkCacheService.Object, DefaultTestTenantId);
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), null, null))
            .ReturnsAsync((IOctoSession _, RtCkId<CkTypeId> type, RtEntityQueryOptions options, int? _, int? _) =>
            {
                _engineCalls++;
                _aggregatedOptions = options;
                return _engine.Run(type, options, _scalar, _groups);
            });
    }

    /// <summary>Every tool path that aggregates runtime entities.</summary>
    public static TheoryData<string> Tools => new() { Scalar, Grouped, PersistedScalar, PersistedGrouped };

    /// <summary>The paths that group.</summary>
    public static TheoryData<string> GroupingTools => new() { Grouped, PersistedGrouped };

    private static AggregationResult ScalarResult(double sum) =>
        new(7, [], [], [], [], [new StatisticsResult { AttributePath = "Power", Value = sum }]);

    private static List<FieldAggregationResult> Groups(int n) =>
        Enumerable.Range(0, n)
            .Select(i => new FieldAggregationResult(["FacilityId"], [$"F{i:D3}"], i + 1, [], [], [], [], []))
            .ToList();

    /// <summary><paramref name="count" /> entities with <paramref name="groups" /> distinct values of FacilityId.</summary>
    private static List<RtEntity> Entities(int count, int groups = 2) =>
        Enumerable.Range(0, count).Select(i =>
        {
            var entity = new RtEntity
            {
                RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>(RuntimeTypeId)
            };
            entity.SetAttributeValue("FacilityId", AttributeValueTypesDto.String, $"F{i % groups}");
            return entity;
        }).ToList();

    private void GivenOptions(DynamicToolOptions options) =>
        TestServiceProvider.RegisterService(Options.Create(options));

    private static DynamicToolOptions Bound(int maxEntities = 0, int maxGroups = 0) =>
        new() { AggregationBound = new AggregationBoundOptions { MaxEntities = maxEntities, MaxGroups = maxGroups } };

    private async Task<(AggregationResponse Response, List<Dictionary<string, object?>>? Rows, AggregationLimitInfo? Limit)>
        Call(string tool, FieldFilterCriteriaDto? filters = null)
    {
        switch (tool)
        {
            case Scalar:
            {
                var r = await RuntimeAggregationTools.QueryEntitiesAggregation(MockServer.Object, CkTypeId,
                    [new AggregationColumnDto { Function = AggregationFunctionDto.sum, AttributePath = "Power" }], filters);
                return (r, r.Rows, r.AggregationLimit);
            }
            case Grouped:
            {
                var r = await Grouping(filters: filters);
                return (r, r.Rows, r.AggregationLimit);
            }
            default:
            {
                GivenPersistedQuery(tool);
                var r = await RuntimeAggregationTools.ExecuteRuntimeQuery(MockServer.Object, QueryRtId, filters);
                return (r, r.Rows, r.AggregationLimit);
            }
        }
    }

    private Task<AggregationResultResponse> Grouping(int? skip = null, int? take = null,
        FieldFilterCriteriaDto? filters = null) =>
        RuntimeAggregationTools.QueryEntitiesGrouping(MockServer.Object, CkTypeId, ["FacilityId"],
            [new AggregationColumnDto { Function = AggregationFunctionDto.count }], filters, skip, take);

    private void GivenPersistedQuery(string tool)
    {
        var column = new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power", AggregationType = RtAggregationTypesEnum.Sum
        };
        RtPersistentQuery query;
        if (tool == PersistedScalar)
        {
            var aggregation = new RtAggregationRtQuery { QueryCkTypeId = RuntimeTypeId };
            aggregation.Columns.Add(column);
            query = aggregation;
        }
        else
        {
            var grouping = new RtGroupingAggregationRtQuery
            {
                QueryCkTypeId = RuntimeTypeId, GroupingColumns = new AttributeStringValueList(["FacilityId"])
            };
            grouping.Columns.Add(column);
            query = grouping;
        }

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(query);
    }

    private void VerifyNoPreCount() =>
        MockTenantRepository.Verify(r => r.CountRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntityQueryOptions>()), Times.Never);

    // ── Entities bounded by the engine ──────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task OverMoreEntitiesThanTheLimit_IsRefusedByTheEngineBound_WithoutAPreCount(string tool)
    {
        _engine.Matching = Entities(1500);

        var (response, rows, limit) = await Call(tool);

        response.IsSuccess.Should().BeFalse();
        rows.Should().BeNullOrEmpty();
        limit.Should().NotBeNull();
        limit!.Code.Should().Be("ASSET1009");
        limit.CkTypeId.Should().Be(RuntimeTypeId);
        limit.LimitKind.Should().Be(nameof(RuntimeAggregationLimitKind.Entities));
        limit.Limit.Should().Be(1000);
        limit.FoundAtLeast.Should().Be(1001);
        limit.Setting.Should().Be("DynamicTools:AggregationBound:MaxEntities");
        // The text is the one of the engine's exception.
        var engineError = new RuntimeAggregationLimitExceededException(RuntimeTypeId,
            RuntimeAggregationLimitKind.Entities, 1000);
        response.ErrorMessage.Should().StartWith("ASSET1009: " + engineError.Message).And.Contain("at least 1001");
        _engine.SeenLimits!.Enforce.Should().BeTrue();
        _engine.Loaded.Should().Be(1001, "the engine loads the limit + 1 documents, not all 1500");
        _engineCalls.Should().Be(1);
        VerifyNoPreCount();
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task AtTheLimit_TheRowsAreTheEngineResult_WithoutAPreCount(string tool)
    {
        _scalar = ScalarResult(1234.5);
        _engine.Matching = Entities(1000);

        var (response, rows, limit) = await Call(tool);

        response.IsSuccess.Should().BeTrue(response.ErrorMessage);
        limit.Should().BeNull();
        if (tool is Scalar or PersistedScalar)
        {
            rows.Should().ContainSingle().Which["sum_Power"].Should().Be(1234.5);
        }
        else
        {
            rows!.Select(r => r["FacilityId"]).Should().Equal("F000", "F001");
        }

        _engine.Loaded.Should().Be(1000);
        _engineCalls.Should().Be(1);
        VerifyNoPreCount();
    }

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task ConfiguredLimit_DecidesTheSameQuery(string tool)
    {
        _engine.Matching = Entities(11);

        GivenOptions(Bound(maxEntities: 10));
        var refused = await Call(tool);
        GivenOptions(Bound(maxEntities: 11));
        var accepted = await Call(tool);

        refused.Response.IsSuccess.Should().BeFalse();
        refused.Limit!.Limit.Should().Be(10);
        accepted.Response.IsSuccess.Should().BeTrue(accepted.Response.ErrorMessage);
    }

    [Fact]
    public async Task DeprecatedLimit_StillRefuses()
    {
        GivenOptions(new DynamicToolOptions { MaxAggregationEntityCount = 10 });
        _engine.Matching = Entities(11);

        var refused = await Call(Scalar);
        _engine.Matching = Entities(10);
        var accepted = await Call(Scalar);

        refused.Limit!.Limit.Should().Be(10);
        accepted.Response.IsSuccess.Should().BeTrue(accepted.Response.ErrorMessage);
    }

    [Fact]
    public async Task TheCallersFilter_ReachesTheBoundedQuery()
    {
        _engine.Matching = Entities(3);

        var (response, _, _) = await Call(Scalar, new FieldFilterCriteriaDto
        {
            Fields =
            [
                new FieldFilterDto { AttributePath = "Power", Operator = FilterOperatorDto.GreaterThan, Value = 10d }
            ]
        });

        response.IsSuccess.Should().BeTrue(response.ErrorMessage);
        _aggregatedOptions!.FieldFilters.Should().ContainSingle().Which.AttributePath.Should().Be("Power");
    }

    // ── Groups bounded by the engine ────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(GroupingTools))]
    public async Task MoreGroupsThanTheLimit_AreRefusedByTheEngineBound(string tool)
    {
        _engine.Matching = Entities(20, groups: 5);

        GivenOptions(Bound(maxGroups: 4));
        var refused = await Call(tool);
        GivenOptions(Bound(maxGroups: 5));
        var accepted = await Call(tool);

        refused.Response.IsSuccess.Should().BeFalse();
        refused.Limit!.LimitKind.Should().Be(nameof(RuntimeAggregationLimitKind.Groups));
        refused.Limit.Limit.Should().Be(4);
        refused.Limit.FoundAtLeast.Should().Be(5);
        refused.Limit.Setting.Should().Be("DynamicTools:AggregationBound:MaxGroups");
        accepted.Response.IsSuccess.Should().BeTrue(accepted.Response.ErrorMessage);
        VerifyNoPreCount();
    }

    // ── The scope ends with the call and is not shared ──────────────────────────

    [Theory]
    [MemberData(nameof(Tools))]
    public async Task TheBound_DoesNotLeakIntoTheCaller(string tool)
    {
        _engine.Matching = Entities(1001);
        (await Call(tool)).Response.IsSuccess.Should().BeFalse();
        RuntimeAggregationBound.Current.Should().BeNull("after a refused call");

        _engine.Matching = Entities(1);
        (await Call(tool)).Response.IsSuccess.Should().BeTrue();
        RuntimeAggregationBound.Current.Should().BeNull("after an accepted call");
    }

    [Fact]
    public async Task ParallelCalls_EachSeeOnlyTheirOwnBound()
    {
        // Every call waits inside the engine until all are there, then reads the ambient bound.
        const int calls = 8;
        var entered = 0;
        var allEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), null, null))
            .Returns(async (IOctoSession _, RtCkId<CkTypeId> type, RtEntityQueryOptions options, int? _, int? _) =>
            {
                if (Interlocked.Increment(ref entered) == calls)
                {
                    allEntered.SetResult();
                }

                await allEntered.Task.WaitAsync(TimeSpan.FromSeconds(30));
                var engine = new EngineAggregationFake(MockCkCacheService.Object, DefaultTestTenantId)
                {
                    Matching = Entities(5)
                };
                return engine.Run(type, options, _scalar, _groups);
            });

        // Limits 1..8 over 5 matching entities: 1-4 are refused with their own limit, 5-8 run.
        var running = new List<Task<(AggregationResponse Response, List<Dictionary<string, object?>>? Rows,
            AggregationLimitInfo? Limit)>>();
        for (var i = 1; i <= calls; i++)
        {
            GivenOptions(Bound(maxEntities: i));
            running.Add(Call(i % 2 == 0 ? Scalar : Grouped));
            RuntimeAggregationBound.Current.Should().BeNull("a running call sets nothing in its caller's flow");
        }

        var results = await Task.WhenAll(running);

        results.Select(r => r.Limit?.Limit).Should().Equal(1, 2, 3, 4, null, null, null, null);
        results.Select(r => r.Response.IsSuccess).Should()
            .Equal(false, false, false, false, true, true, true, true);
    }

    // ── Effective limits ────────────────────────────────────────────────────────

    [Fact]
    public void EffectiveLimits_AreNeverUnbounded()
    {
        new DynamicToolOptions().GetEffectiveMaxAggregationEntities().Should().Be(1000);
        new DynamicToolOptions().GetEffectiveMaxAggregationGroups().Should().Be(1000);
        new DynamicToolOptions { MaxQueryResultLimit = 200 }.GetEffectiveMaxAggregationEntities().Should().Be(200);
        Bound(-1, -1).GetEffectiveMaxAggregationEntities().Should().Be(1000);
        Bound(-1, -1).GetEffectiveMaxAggregationGroups().Should().Be(1000);
        new DynamicToolOptions { MaxAggregationEntityCount = -1 }.GetEffectiveMaxAggregationEntities().Should().Be(1000);
    }

    [Fact]
    public void DeprecatedLimit_AppliesUntilTheNewOneIsSet()
    {
        new DynamicToolOptions { MaxAggregationEntityCount = 5000 }.GetEffectiveMaxAggregationEntities().Should()
            .Be(5000);
        var both = Bound(maxEntities: 300);
        both.MaxAggregationEntityCount = 5000;
        both.GetEffectiveMaxAggregationEntities().Should().Be(300);
    }

    [Fact]
    public async Task ALimitOfIntMaxValue_DoesNotOverflowTheEnginesLoadLimit()
    {
        GivenOptions(Bound(int.MaxValue, int.MaxValue));
        _engine.Matching = Entities(3);

        var (response, _, _) = await Call(Grouped);

        response.IsSuccess.Should().BeTrue(response.ErrorMessage);
        _engine.Loaded.Should().Be(3);
    }

    // ── Groups are paged ────────────────────────────────────────────────────────

    [Fact]
    public async Task Groups_WithoutTake_ReturnTheDefaultPage_AndSayHowToFetchTheNext()
    {
        _groups = Groups(250);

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
        _groups = Groups(250);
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
        _engineCalls.Should().Be(0);
    }
}
