using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     Tests for the two persisted-query MCP tools — <c>execute_runtime_query</c> and
///     <c>execute_stream_data_query</c>. Covers the polymorphic dispatch path for each CK subtype plus the
///     validation and not-found responses.
/// </summary>
public class PersistedQueryToolsTests : TestBase
{
    private const string QueryRtId = "507f1f77bcf86cd799439011";
    private const string ArchiveRtId = "507f1f77bcf86cd799439012";

    // CkTypeId format is Name-VersionUint, not SemVer.
    private static readonly RtCkId<CkTypeId> SensorCkType = new("EnergyCommunity-1/Sensor-1");

    // ── execute_runtime_query ─────────────────────────────────────────────────

    [Fact]
    public async Task ExecuteRuntimeQuery_MissingRtId_ReturnsValidationError()
    {
        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(
            MockServer.Object, queryRtId: "");

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("required");
        MockTenantRepository.Verify(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(
            It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_NotFound_ReturnsNotFoundError()
    {
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync((RtPersistentQuery?)null);

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
        result.QueryRtId.Should().Be(QueryRtId);
    }

    /// <summary>
    ///     AB#8355: the default delete archives a query (rtState = Archived); the lookup by id still returns it.
    ///     The tool must report it as not found and must not execute it.
    /// </summary>
    [Fact]
    public async Task ExecuteRuntimeQuery_DeletedQuery_ReturnsNotFound_AndDoesNotExecuteIt()
    {
        var deleted = new RtSimpleRtQuery { QueryCkTypeId = SensorCkType.ToString(), RtState = RtState.Archived };
        deleted.Columns.Add("Power");
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(deleted);

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Be($"Persisted query '{QueryRtId}' not found.");
        MockTenantRepository.Verify(r => r.GetRtEntitiesByTypeAsync(
            It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(),
            It.IsAny<RtEntityQueryOptions>(),
            It.IsAny<int?>(),
            It.IsAny<int?>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_SimpleSubtype_ReturnsEntitiesProjectedToColumns()
    {
        var simple = new RtSimpleRtQuery { QueryCkTypeId = SensorCkType.ToString() };
        simple.Columns.Add("Power");
        simple.Columns.Add("Temperature");

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(simple);

        // Repo returns 0 entities — we only verify the dispatch + response envelope.
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(
                It.IsAny<IOctoSession>(),
                It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(),
                It.IsAny<int?>(),
                It.IsAny<int?>()))
            .ReturnsAsync(new ResultSet<RtEntity>([], 0, null, null));

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.QuerySubtype.Should().Be(nameof(RtSimpleRtQuery));
        result.CkTypeId.Should().Be(SensorCkType.ToString());
        result.Entities.Should().NotBeNull();
        result.Entities!.Count.Should().Be(0);
        result.RowCount.Should().Be(0);
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_AggregationSubtype_ReturnsScalarRow()
    {
        var aggregation = new RtAggregationRtQuery { QueryCkTypeId = SensorCkType.ToString() };
        aggregation.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Sum
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(aggregation);

        var scalar = new AggregationResult(
            count: 0,
            countStatistics: [],
            minStatistics: [],
            maxStatistics: [],
            avgStatistics: [],
            sumStatistics: [new StatisticsResult { AttributePath = "Power", Value = 250.0 }]);

        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(
                It.IsAny<IOctoSession>(),
                It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(),
                It.IsAny<int?>(),
                It.IsAny<int?>()))
            .ReturnsAsync(new ResultSet<RtEntity>([], 0, scalar, null));

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.QuerySubtype.Should().Be(nameof(RtAggregationRtQuery));
        result.Rows.Should().NotBeNull().And.HaveCount(1);
        result.Rows![0]["sum_Power"].Should().Be(250.0);
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_AggregationSubtype_PassesNullPagingToEngine()
    {
        // AB#4562: the aggregation executors passed skip/take = 0, which the MongoDB driver rejects
        // ($limit(0) → "Value is not greater than 0: 0. (Parameter 'limit')"). Aggregations must run
        // unpaged (skip/take = null) because the engine aggregates over the returned entity set.
        var aggregation = new RtAggregationRtQuery { QueryCkTypeId = SensorCkType.ToString() };
        aggregation.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Sum
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(aggregation);

        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(
                It.IsAny<IOctoSession>(),
                It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(),
                It.IsAny<int?>(),
                It.IsAny<int?>()))
            .ReturnsAsync(new ResultSet<RtEntity>([], 0, null, null));

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockTenantRepository.Verify(r => r.GetRtEntitiesByTypeAsync(
            It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
            It.IsAny<RtEntityQueryOptions>(), null, null), Times.Once);
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_GroupingSubtype_PassesNullPagingToEngine()
    {
        // AB#4562 — see ExecuteRuntimeQuery_AggregationSubtype_PassesNullPagingToEngine.
        var grouping = new RtGroupingAggregationRtQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            GroupingColumns = new AttributeStringValueList(["FacilityId"])
        };
        grouping.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Sum
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(grouping);

        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(
                It.IsAny<IOctoSession>(),
                It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(),
                It.IsAny<int?>(),
                It.IsAny<int?>()))
            .ReturnsAsync(new ResultSet<RtEntity>([], 0, null, null));

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        MockTenantRepository.Verify(r => r.GetRtEntitiesByTypeAsync(
            It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
            It.IsAny<RtEntityQueryOptions>(), null, null), Times.Once);
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_GroupingSubtype_RejectsEmptyGroupingColumns()
    {
        var grouping = new RtGroupingAggregationRtQuery { QueryCkTypeId = SensorCkType.ToString() };
        // No GroupingColumns added — should be rejected before the engine call.
        grouping.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Sum
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(grouping);

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("GroupingColumns");
        result.QuerySubtype.Should().Be(nameof(RtGroupingAggregationRtQuery));
        MockTenantRepository.Verify(r => r.GetRtEntitiesByTypeAsync(
            It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
            It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()),
            Times.Never);
    }

    // ── execute_stream_data_query ─────────────────────────────────────────────

    private readonly Mock<ITenantContext> _tenantCtx = new();
    private readonly Mock<IStreamDataRepository> _streamRepo = new();

    private void WireStreamDataMocks()
    {
        MockTenantResolution
            .Setup(t => t.GetTenantContextAsync(It.IsAny<string?>()))
            .ReturnsAsync(_tenantCtx.Object);
        _tenantCtx.Setup(c => c.TenantId).Returns("test-tenant");
        _tenantCtx.Setup(c => c.GetStreamDataRepository()).Returns(_streamRepo.Object);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_MissingRtId_ReturnsValidationError()
    {
        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, queryRtId: "");

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("required");
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_StreamDataNotEnabled_ReturnsError()
    {
        WireStreamDataMocks();
        _tenantCtx.Setup(c => c.GetStreamDataRepository()).Returns((IStreamDataRepository?)null);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not enabled");
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_NotFound_ReturnsNotFoundError()
    {
        WireStreamDataMocks();
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync((RtStreamDataQuery?)null);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("not found");
    }

    /// <summary>
    ///     AB#8355: a deleted (archived) stream-data query is not found and the archive is never queried.
    /// </summary>
    [Fact]
    public async Task ExecuteStreamDataQuery_DeletedQuery_ReturnsNotFound_AndDoesNotQueryTheArchive()
    {
        WireStreamDataMocks();
        var deleted = new RtSimpleSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId,
            RtState = RtState.Archived
        };
        deleted.Columns.Add("Power");
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(deleted);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Be($"Persisted stream-data query '{QueryRtId}' not found.");
        _streamRepo.Verify(r => r.ExecuteQueryAsync(It.IsAny<OctoObjectId>(),
            It.IsAny<StreamDataQueryOptions>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_MissingArchiveRtId_ReturnsValidationError()
    {
        WireStreamDataMocks();
        var simple = new RtSimpleSdQuery { QueryCkTypeId = SensorCkType.ToString() };
        // No ArchiveRtId set.
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(simple);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("ArchiveRtId");
        result.QuerySubtype.Should().Be(nameof(RtSimpleSdQuery));
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_SimpleSubtype_ReturnsRows()
    {
        WireStreamDataMocks();
        var simple = new RtSimpleSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        simple.Columns.Add("Power");

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(simple);

        var queryResult = new StreamDataQueryResult
        {
            Rows =
            [
                new StreamDataRow
                {
                    Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    Values = new Dictionary<string, object?> { ["Power"] = 100.0 }
                }
            ],
            TotalCount = 1
        };

        _streamRepo
            .Setup(r => r.ExecuteQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataQueryOptions>()))
            .ReturnsAsync(queryResult);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.QuerySubtype.Should().Be(nameof(RtSimpleSdQuery));
        result.ArchiveRtId.Should().Be(ArchiveRtId);
        result.StreamRows.Should().NotBeNull().And.HaveCount(1);
        result.StreamRows![0].Values["Power"].Should().Be(100.0);
        result.TotalCount.Should().Be(1);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_AggregationSubtype_ReturnsScalarRow()
    {
        WireStreamDataMocks();
        var aggregation = new RtAggregationSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        aggregation.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Sum
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(aggregation);

        var queryResult = new StreamDataQueryResult
        {
            Rows =
            [
                new StreamDataRow
                {
                    Values = new Dictionary<string, object?> { ["power_sum"] = 500.0 }
                }
            ],
            TotalCount = 1
        };

        _streamRepo
            .Setup(r => r.ExecuteAggregationQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataAggregationQueryOptions>()))
            .ReturnsAsync(queryResult);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.QuerySubtype.Should().Be(nameof(RtAggregationSdQuery));
        result.Rows.Should().NotBeNull().And.HaveCount(1);
        result.Rows![0]["sum_Power"].Should().Be(500.0);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_AggregationSubtype_IntegralWithoutWindow_IsRefusedBeforeTheEngine()
    {
        WireStreamDataMocks();
        var aggregation = new RtAggregationSdQuery { QueryCkTypeId = SensorCkType.ToString(), ArchiveRtId = ArchiveRtId };
        aggregation.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Integral
        });
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(aggregation);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("from and to");
        _streamRepo.Verify(r => r.ExecuteAggregationQueryAsync(It.IsAny<OctoObjectId>(),
            It.IsAny<StreamDataAggregationQueryOptions>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_AggregationSubtype_Integral_PassesIntegralAndReadsTheEngineKey()
    {
        // AB#7919: a persisted System/AggregationSdQuery with AggregationType = Integral (System 2.8.0).
        WireStreamDataMocks();
        var aggregation = new RtAggregationSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId,
            From = new DateTime(2026, 6, 1, 10, 0, 0, DateTimeKind.Utc),
            To = new DateTime(2026, 6, 1, 11, 0, 0, DateTimeKind.Utc)
        };
        aggregation.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Integral
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(aggregation);

        StreamDataAggregationQueryOptions? captured = null;
        _streamRepo
            .Setup(r => r.ExecuteAggregationQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataAggregationQueryOptions>()))
            .Callback<OctoObjectId, StreamDataAggregationQueryOptions>((_, o) => captured = o)
            .ReturnsAsync(new StreamDataQueryResult
            {
                Rows = [new StreamDataRow { Values = new Dictionary<string, object?> { ["power_integral"] = 1650.0 } }],
                TotalCount = 1
            });

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Rows![0]["integral_Power"].Should().Be(1650.0);
        captured!.AggregationColumns.Single().Function
            .Should().Be(Meshmakers.Octo.Runtime.Contracts.Repositories.Query.AggregationFunction.Integral);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_GroupingSubtype_RejectsEmptyGroupingColumns()
    {
        WireStreamDataMocks();
        var grouping = new RtGroupingAggregationSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        // No grouping columns set.
        grouping.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Sum
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(grouping);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("GroupingColumns");
        result.QuerySubtype.Should().Be(nameof(RtGroupingAggregationSdQuery));
        _streamRepo.Verify(r => r.ExecuteGroupedAggregationQueryAsync(
            It.IsAny<OctoObjectId>(), It.IsAny<StreamDataGroupedAggregationQueryOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_DownsamplingSubtype_RejectsMissingTimeRange()
    {
        WireStreamDataMocks();
        var downsampling = new RtDownsamplingSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        downsampling.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Average
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(downsampling);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("from < to");
        _streamRepo.Verify(r => r.ExecuteDownsamplingQueryAsync(
            It.IsAny<OctoObjectId>(), It.IsAny<StreamDataDownsamplingQueryOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_DownsamplingSubtype_RejectsMissingLimit()
    {
        WireStreamDataMocks();
        var downsampling = new RtDownsamplingSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        downsampling.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Average
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(downsampling);

        // From/To via overrides, but limit absent → error.
        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId,
            fromOverride: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            toOverride: new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc));

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("bucket limit");
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_DownsamplingSubtype_OverridesEnableExecution()
    {
        WireStreamDataMocks();
        var downsampling = new RtDownsamplingSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        downsampling.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Average
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(downsampling);

        var queryResult = new StreamDataQueryResult
        {
            Rows =
            [
                new StreamDataRow
                {
                    Timestamp = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                    Values = new Dictionary<string, object?> { ["power_avg"] = 50.0 }
                }
            ],
            TotalCount = 1
        };

        _streamRepo
            .Setup(r => r.ExecuteDownsamplingQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataDownsamplingQueryOptions>()))
            .ReturnsAsync(queryResult);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId,
            fromOverride: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            toOverride: new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            limitOverride: 24);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.QuerySubtype.Should().Be(nameof(RtDownsamplingSdQuery));
        result.Rows.Should().NotBeNull().And.HaveCount(1);
        result.Rows![0]["avg_Power"].Should().Be(50.0);
    }

    [Fact]
    public async Task ExecuteStreamDataQuery_DownsamplingSubtype_ReturnsBucketStartAsUtcWithZ()
    {
        WireStreamDataMocks();
        var downsampling = new RtDownsamplingSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        downsampling.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Power",
            AggregationType = RtAggregationTypesEnum.Average
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(downsampling);

        _streamRepo
            .Setup(r => r.ExecuteDownsamplingQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataDownsamplingQueryOptions>()))
            .ReturnsAsync(new StreamDataQueryResult
            {
                Rows =
                [
                    new StreamDataRow
                    {
                        Timestamp = new DateTime(2026, 3, 27, 5, 0, 0, DateTimeKind.Unspecified),
                        Values = new Dictionary<string, object?> { ["power_avg"] = 50.0 }
                    }
                ],
                TotalCount = 1
            });

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId,
            fromOverride: new DateTime(2026, 3, 27, 5, 0, 0, DateTimeKind.Utc),
            toOverride: new DateTime(2026, 3, 27, 6, 0, 0, DateTimeKind.Utc),
            limitOverride: 1);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Rows.Should().NotBeNull().And.HaveCount(1);
        System.Text.Json.JsonSerializer.Serialize(result.Rows![0]["bucketStart"])
            .Should().Be("\"2026-03-27T05:00:00Z\"");
        result.Rows[0]["avg_Power"].Should().Be(50.0);
    }

    // AB#5346 repro shape (h24, GroupingAggregationSdQuery ec0000000000000000000a22): group by obisCode and
    // amount.unit, SUM amount.value. The engine keys group columns by storage name and the sum by
    // "{column}_sum"; the response keys them by the logical paths and the alias.
    [Fact]
    public async Task ExecuteStreamDataQuery_GroupingSubtype_ReadsTheEngineKeys()
    {
        WireStreamDataMocks();
        var grouping = new RtGroupingAggregationSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        grouping.GroupingColumns = new AttributeStringValueList(["obisCode", "amount.unit"]);
        grouping.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "amount.value",
            AggregationType = RtAggregationTypesEnum.Sum
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(grouping);

        _streamRepo
            .Setup(r => r.ExecuteGroupedAggregationQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataGroupedAggregationQueryOptions>()))
            .ReturnsAsync(new StreamDataQueryResult
            {
                Rows =
                [
                    new StreamDataRow
                    {
                        Values = new Dictionary<string, object?>
                        {
                            ["obiscode"] = "1-1:2.9.0 G.01T",
                            ["amountunit"] = "KWh",
                            ["amountvalue_sum"] = 3341.56
                        }
                    }
                ],
                TotalCount = 1
            });

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Rows.Should().NotBeNull().And.HaveCount(1);
        result.Rows![0]["obisCode"].Should().Be("1-1:2.9.0 G.01T");
        result.Rows[0]["amount.unit"].Should().Be("KWh");
        result.Rows[0]["sum_amount_value"].Should().Be(3341.56);
    }

    // CodeRabbit on #44: without an archive snapshot (a persisted query on a rollup) the tool has no field
    // resolver. The engine's storage name of the built-in rtId is lower-case (Constants.RtId = "rtid"), so the
    // fallback's lower-casing matches and COUNT on rtId is read from "rtid_count".
    [Fact]
    public async Task ExecuteStreamDataQuery_AggregationSubtype_WithoutResolver_ReadsBuiltInFieldKey()
    {
        WireStreamDataMocks();
        var aggregation = new RtAggregationSdQuery
        {
            QueryCkTypeId = SensorCkType.ToString(),
            ArchiveRtId = ArchiveRtId
        };
        aggregation.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "rtId",
            AggregationType = RtAggregationTypesEnum.Count
        });
        aggregation.Columns.Add(new RtAggregationQueryColumnRecord
        {
            AttributePath = "Amount.Value",
            AggregationType = RtAggregationTypesEnum.Sum
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(aggregation);
        _streamRepo
            .Setup(r => r.ExecuteAggregationQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataAggregationQueryOptions>()))
            .ReturnsAsync(new StreamDataQueryResult
            {
                Rows =
                [
                    new StreamDataRow
                    {
                        Values = new Dictionary<string, object?> { ["rtid_count"] = 96L, ["amountvalue_sum"] = 12.5 }
                    }
                ],
                TotalCount = 1
            });

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(MockServer.Object, QueryRtId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Rows![0]["count_rtId"].Should().Be(96L);
        result.Rows[0]["sum_Amount_Value"].Should().Be(12.5);
    }

    // CodeRabbit on #44: a persisted query written via generic CRUD can carry a column without a path. Every
    // persisted stream-data executor refuses it with the attributePath message before the engine is called.
    [Theory]
    [InlineData(nameof(RtAggregationSdQuery))]
    [InlineData(nameof(RtGroupingAggregationSdQuery))]
    [InlineData(nameof(RtDownsamplingSdQuery))]
    public async Task ExecuteStreamDataQuery_PathlessCountColumn_IsRejectedBeforeTheEngine(string subtype)
    {
        WireStreamDataMocks();
        // COUNT with an empty path: what generic CRUD can persist (the CK record refuses null, not ""); the
        // ad-hoc tools refuse the same shape.
        var pathless = new RtAggregationQueryColumnRecord
        {
            AttributePath = "",
            AggregationType = RtAggregationTypesEnum.Count
        };
        RtStreamDataQuery query = subtype switch
        {
            nameof(RtAggregationSdQuery) => new RtAggregationSdQuery
            {
                QueryCkTypeId = SensorCkType.ToString(), ArchiveRtId = ArchiveRtId, Columns = { pathless }
            },
            nameof(RtGroupingAggregationSdQuery) => new RtGroupingAggregationSdQuery
            {
                QueryCkTypeId = SensorCkType.ToString(), ArchiveRtId = ArchiveRtId, Columns = { pathless },
                GroupingColumns = new AttributeStringValueList(["obisCode"])
            },
            _ => new RtDownsamplingSdQuery
            {
                QueryCkTypeId = SensorCkType.ToString(), ArchiveRtId = ArchiveRtId, Columns = { pathless }
            }
        };

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(
                It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(query);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(
            MockServer.Object, QueryRtId,
            fromOverride: new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            toOverride: new DateTime(2026, 1, 2, 0, 0, 0, DateTimeKind.Utc),
            limitOverride: 24);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("aggregations[0].attributePath is required");
        result.QuerySubtype.Should().Be(subtype);
        _streamRepo.Verify(r => r.ExecuteAggregationQueryAsync(
            It.IsAny<OctoObjectId>(), It.IsAny<StreamDataAggregationQueryOptions>()), Times.Never);
        _streamRepo.Verify(r => r.ExecuteGroupedAggregationQueryAsync(
            It.IsAny<OctoObjectId>(), It.IsAny<StreamDataGroupedAggregationQueryOptions>()), Times.Never);
        _streamRepo.Verify(r => r.ExecuteDownsamplingQueryAsync(
            It.IsAny<OctoObjectId>(), It.IsAny<StreamDataDownsamplingQueryOptions>()), Times.Never);
    }
}
