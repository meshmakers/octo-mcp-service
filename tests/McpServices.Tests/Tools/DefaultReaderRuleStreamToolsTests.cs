using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models.Aggregation;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     The default reader rule on the stream-data tools (AB#11219, MCP part of S2 AB#11227). Stream rows are read by
///     the engine's stream stores with their own system sessions, so the caller's read filter never reaches them: the
///     <c>DataPermissionStreamGuard</c> is the whole barrier. In Enforce it must refuse a caller the default reader
///     rule denies the type - also in a tenant without any data policy - and let a reader through. The fake filter
///     factory below answers like the engine's in Enforce: a caller without the reader role gets a default-deny
///     filter, a reader gets none. The factory itself is tested in the engine.
/// </summary>
public class DefaultReaderRuleStreamToolsTests : TestBase
{
    private const string ArchiveRtId = "507f1f77bcf86cd799439011";
    private const string QueryRtId = "507f1f77bcf86cd799439014";
    private const string ReaderRole = "TenantReader";
    private const string CallerSubject = "stream-read-gate-caller";

    private static readonly RtCkId<CkTypeId> SensorCkType = new("EnergyCommunity-1/Sensor-1");

    /// <summary>
    ///     The exact refusal, worded like the GraphQL guard's. The type is named the way the read filter keys it: the
    ///     runtime id of the CK cache's type graph (<c>CkId.ToRtCkId</c> keeps only the model name, runtime ids carry no
    ///     model version) in its <c>SemanticVersionedFullName</c>, which appends the type version only from version 2
    ///     on. So <c>EnergyCommunity-1/Sensor-1</c> is named <c>EnergyCommunity/Sensor</c>, the key
    ///     <c>IsFullyReadable</c> was asked for.
    /// </summary>
    private const string Refusal = "Access denied: missing read permission on 'EnergyCommunity/Sensor' for stream data.";

    private static readonly DateTime RowTimestamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    private readonly Mock<ITenantContext> _tenantCtx = new();
    private readonly Mock<IStreamDataRepository> _streamRepo = new();
    private readonly Mock<IArchiveRuntimeStore> _archiveStore = new();
    private readonly EnforcingDefaultReadFilterFactory _filterFactory = new();

    public DefaultReaderRuleStreamToolsTests()
    {
        MockTenantResolution
            .Setup(t => t.GetTenantContextAsync(It.IsAny<string?>()))
            .ReturnsAsync(_tenantCtx.Object);
        _tenantCtx.Setup(c => c.TenantId).Returns(DefaultTestTenantId);
        _tenantCtx.Setup(c => c.GetStreamDataRepository()).Returns(_streamRepo.Object);
        _tenantCtx.Setup(c => c.GetArchiveRuntimeStore()).Returns(_archiveStore.Object);

        _archiveStore
            .Setup(s => s.GetAsync(It.IsAny<OctoObjectId>()))
            .ReturnsAsync(new ArchiveSnapshot(
                new OctoObjectId(ArchiveRtId), SensorCkType, CkArchiveStatus.Activated,
                "TestArchive", Columns: []));

        // The stream store answers with real rows, so a caller the guard lets through must get them back.
        _streamRepo
            .Setup(r => r.ExecuteQueryAsync(It.IsAny<OctoObjectId>(), It.IsAny<StreamDataQueryOptions>()))
            .ReturnsAsync(new StreamDataQueryResult
            {
                Rows =
                [
                    new StreamDataRow
                    {
                        Timestamp = RowTimestamp,
                        Values = new Dictionary<string, object?> { ["Power"] = 100.0 }
                    }
                ],
                TotalCount = 1
            });
        _streamRepo
            .Setup(r => r.ExecuteAggregationQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataAggregationQueryOptions>()))
            .ReturnsAsync(new StreamDataQueryResult
            {
                // The CrateDB repository keys aggregation results "{column}_{token}" (AB#7919).
                Rows = [new StreamDataRow { Values = new Dictionary<string, object?> { ["power_sum"] = 500.0 } }],
                TotalCount = 1
            });
        _streamRepo
            .Setup(r => r.ExecuteGroupedAggregationQueryAsync(It.IsAny<OctoObjectId>(),
                It.IsAny<StreamDataGroupedAggregationQueryOptions>()))
            .ReturnsAsync(new StreamDataQueryResult
            {
                Rows =
                [
                    new StreamDataRow
                    {
                        Values = new Dictionary<string, object?> { ["facilityid"] = "F1", ["power_sum"] = 750.0 }
                    }
                ],
                TotalCount = 1
            });
        _streamRepo
            .Setup(r => r.GetArchiveStatsAsync(It.IsAny<IReadOnlyList<OctoObjectId>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<OctoObjectId, ArchiveStorageStats>
            {
                [new OctoObjectId(ArchiveRtId)] = new(new OctoObjectId(ArchiveRtId), TableExists: true,
                    RecordCount: 42, SizeBytes: 4096, ArchiveStorageHealth.Good)
            });

        // A tenant without any data policy: only the default reader rule restricts.
        TestServiceProvider.RegisterService<IDataPermissionResolver>(
            new StubDataPermissionResolver(RtDataPolicyTable.Empty));
        TestServiceProvider.RegisterService<IDataSecurityFilterFactory>(_filterFactory);
    }

    public static TheoryData<string[], bool> Callers => new()
    {
        { Array.Empty<string>(), false },
        { new[] { "FileViewer" }, false },
        { new[] { ReaderRole }, true }
    };

    private void GivenCaller(params string[] roles)
    {
        GivenRequestPrincipal(BuildPrincipal(DefaultTestTenantId, CallerSubject, clientId: null, roles));
        GivenRuntimeCallerToken(TestJwt.CreateFull(DefaultTestTenantId, CallerSubject, clientId: null, roles));
    }

    private void VerifyRefused(bool success, string? errorMessage)
    {
        success.Should().BeFalse();
        errorMessage.Should().Be(Refusal);
        // Refused before any CrateDB SQL is built.
        _streamRepo.Verify(r => r.ExecuteQueryAsync(It.IsAny<OctoObjectId>(),
            It.IsAny<StreamDataQueryOptions>()), Times.Never);
        _streamRepo.Verify(r => r.ExecuteAggregationQueryAsync(It.IsAny<OctoObjectId>(),
            It.IsAny<StreamDataAggregationQueryOptions>()), Times.Never);
        _streamRepo.Verify(r => r.ExecuteGroupedAggregationQueryAsync(It.IsAny<OctoObjectId>(),
            It.IsAny<StreamDataGroupedAggregationQueryOptions>()), Times.Never);
        _streamRepo.Verify(r => r.GetArchiveStatsAsync(It.IsAny<IReadOnlyList<OctoObjectId>>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    private void VerifyTheCallerWasJudged(params string[] roles)
    {
        _filterFactory.Contexts.Should().NotBeEmpty();
        _filterFactory.Contexts.Should().OnlyContain(c => !c.IsSystem && c.SubjectId == CallerSubject &&
                                                          c.Roles.Count == roles.Length &&
                                                          roles.All(r => c.Roles.Contains(r)));
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task QueryStreamDataSimple_FollowsTheDefaultReaderRule(string[] roles, bool allowed)
    {
        GivenCaller(roles);

        var result = await StreamDataAggregationTools.QuerySimple(MockServer.Object, ArchiveRtId, ["Power"]);

        if (allowed)
        {
            result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
            result.Rows.Should().ContainSingle();
            result.Rows[0].Timestamp.Should().Be(RowTimestamp);
            result.Rows[0].Values["Power"].Should().Be(100.0);
            result.TotalCount.Should().Be(1);
        }
        else
        {
            VerifyRefused(result.IsSuccess, result.ErrorMessage);
        }

        VerifyTheCallerWasJudged(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task QueryStreamDataAggregation_FollowsTheDefaultReaderRule(string[] roles, bool allowed)
    {
        GivenCaller(roles);

        var result = await StreamDataAggregationTools.QueryAggregation(MockServer.Object, ArchiveRtId,
            [new() { Function = AggregationFunctionDto.sum, AttributePath = "Power" }]);

        if (allowed)
        {
            result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
            result.Rows.Should().ContainSingle();
            result.Rows.Single()["sum_Power"].Should().Be(500.0);
        }
        else
        {
            VerifyRefused(result.IsSuccess, result.ErrorMessage);
        }

        VerifyTheCallerWasJudged(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task QueryStreamDataGrouping_FollowsTheDefaultReaderRule(string[] roles, bool allowed)
    {
        GivenCaller(roles);

        var result = await StreamDataAggregationTools.QueryGrouping(MockServer.Object, ArchiveRtId,
            groupByAttributePaths: ["FacilityId"],
            aggregations: [new() { Function = AggregationFunctionDto.sum, AttributePath = "Power" }]);

        if (allowed)
        {
            result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
            result.Rows.Should().ContainSingle();
            result.Rows[0]["FacilityId"].Should().Be("F1");
            result.Rows[0]["sum_Power"].Should().Be(750.0);
        }
        else
        {
            VerifyRefused(result.IsSuccess, result.ErrorMessage);
        }

        VerifyTheCallerWasJudged(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task ExecuteStreamDataQuery_FollowsTheDefaultReaderRule(string[] roles, bool allowed)
    {
        GivenCaller(roles);
        var query = new RtSimpleSdQuery { ArchiveRtId = ArchiveRtId, QueryCkTypeId = SensorCkType.ToString() };
        query.Columns.Add("Power");
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtStreamDataQuery>(It.IsAny<IOctoSession>(),
                It.IsAny<OctoObjectId>()))
            .ReturnsAsync(query);

        var result = await StreamDataAggregationTools.ExecuteStreamDataQuery(MockServer.Object, QueryRtId);

        if (allowed)
        {
            result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
            result.StreamRows.Should().NotBeNull().And.ContainSingle();
            result.StreamRows![0].Values["Power"].Should().Be(100.0);
            result.TotalCount.Should().Be(1);
        }
        else
        {
            VerifyRefused(result.IsSuccess, result.ErrorMessage);
        }

        VerifyTheCallerWasJudged(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task ArchiveStorageStats_FollowsTheDefaultReaderRuleInATenantWithoutPolicies(string[] roles,
        bool allowed)
    {
        // get_archive_storage_stats asks IsEnforcingAsync before it looks up the archive's type; with no policy in
        // the tenant only the default reader rule can make it enforcing.
        GivenCaller(roles);

        var result = await StreamDataMetadataTools.GetArchiveStorageStats(MockServer.Object, [ArchiveRtId]);

        if (allowed)
        {
            result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
            result.Stats.Should().ContainSingle();
            result.Stats[0].ArchiveRtId.Should().Be(ArchiveRtId);
            result.Stats[0].TableExists.Should().BeTrue();
            result.Stats[0].RecordCount.Should().Be(42);
            result.Stats[0].Health.Should().Be(nameof(ArchiveStorageHealth.Good));
        }
        else
        {
            VerifyRefused(result.IsSuccess, result.ErrorMessage);
        }

        VerifyTheCallerWasJudged(roles);
    }

    [Fact]
    public async Task AuditOnly_FilterWithoutEnforcement_LetsTheRoleLessCallerThrough()
    {
        // In AuditOnly the engine's filter only audits (HasEnforcement false): the read passes.
        _filterFactory.AuditOnly = true;
        GivenCaller();

        var result = await StreamDataAggregationTools.QuerySimple(MockServer.Object, ArchiveRtId, ["Power"]);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Rows.Should().ContainSingle();
        result.Rows[0].Values["Power"].Should().Be(100.0);
    }

    /// <summary>
    ///     Answers like the engine's filter factory with the default reader rule in Enforce (or AuditOnly): a caller
    ///     outside the reader set gets a default-deny filter that admits no type, a reader gets no filter.
    /// </summary>
    private sealed class EnforcingDefaultReadFilterFactory : IDataSecurityFilterFactory
    {
        public List<RtSecurityContext> Contexts { get; } = [];

        public bool AuditOnly { get; set; }

        public Task<RtDataSecurityQueryFilter?> CreateAsync(IRuntimeRepository runtimeRepository,
            RtSecurityContext securityContext)
        {
            Contexts.Add(securityContext);
            if (securityContext.IsSystem || securityContext.Roles.Contains(ReaderRole))
            {
                return Task.FromResult<RtDataSecurityQueryFilter?>(null);
            }

            var filter = AuditOnly
                ? new RtDataSecurityQueryFilter([], [], [], securityContext.SubjectId, [],
                    DefaultReadAudit: new RtDefaultReadScope(true, new HashSet<string>(), new HashSet<string>(),
                        new HashSet<string>()))
                : new RtDataSecurityQueryFilter([], [], [], securityContext.SubjectId, [], DefaultDeny: true);
            return Task.FromResult<RtDataSecurityQueryFilter?>(filter);
        }
    }

    private sealed class StubDataPermissionResolver(RtDataPolicyTable table) : IDataPermissionResolver
    {
        public Task<RtDataPolicyTable> GetPolicyTableAsync(IRuntimeRepository runtimeRepository) =>
            Task.FromResult(table);

        public void Invalidate(string tenantId)
        {
        }
    }
}
