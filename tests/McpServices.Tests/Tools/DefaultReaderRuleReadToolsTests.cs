using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models.Aggregation;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     The default reader rule (AB#11219, MCP part of S2 AB#11227): the read and aggregation tools reach the engine only
///     with the caller's own security context - its roles as they are, never a system session - so the engine's read
///     filter decides what the caller sees. The fake engine below answers like the read filter in Enforce: a caller
///     without the reader role gets no rows, a reader gets every row. The engine side of the rule is tested in the
///     engine and in engine-mongodb (<c>DefaultReaderRuleSubscriptionTests</c> and the read filter tests).
/// </summary>
public class DefaultReaderRuleReadToolsTests : TestBase
{
    private const string CkTypeId = "TestModule-1.0.0/Customer-1";
    private const string ReaderRole = "TenantReader";
    private const string CallerSubject = "read-gate-caller";
    private const int StoredRows = 3;

    private readonly List<RtSecurityContext> _contexts = [];

    public DefaultReaderRuleReadToolsTests()
    {
        MockSecureSessionFactory
            .Setup(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()))
            .Callback<RtSecurityContext>(c => _contexts.Add(c))
            .ReturnsAsync(MockSession.Object);

        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync(() => EngineAnswer());
    }

    /// <summary>What the engine's read filter returns for the context of the open session.</summary>
    private IResultSet<RtEntity> EngineAnswer()
    {
        var context = _contexts.Last();
        var readable = !context.IsSystem && context.Roles.Contains(ReaderRole);
        var count = readable ? StoredRows : 0;
        var rows = Enumerable.Range(0, count)
            .Select(_ => new RtEntity
            {
                RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>(CkTypeId)
            })
            .ToList();
        // Grouped: one group holding every row the caller may read, none when it may read nothing.
        List<FieldAggregationResult> groups = readable
            ? [new FieldAggregationResult(["FacilityId"], ["F1"], count, [], [], [], [], [])]
            : [];
        return new ResultSet<RtEntity>(rows, count,
            new AggregationResult(count, [], [], [], [], []), groups);
    }

    private void GivenCaller(params string[] roles)
    {
        GivenRequestPrincipal(BuildPrincipal(DefaultTestTenantId, CallerSubject, clientId: null, roles));
        GivenRuntimeCallerToken(TestJwt.CreateFull(DefaultTestTenantId, CallerSubject, clientId: null, roles));
    }

    private void VerifyOnlyTheCallersOwnContext(params string[] roles)
    {
        _contexts.Should().NotBeEmpty();
        _contexts.Should().OnlyContain(c => !c.IsSystem && c.SubjectId == CallerSubject &&
                                            c.Roles.Count == roles.Length && roles.All(r => c.Roles.Contains(r)),
            "the engine judges the caller only when the tool passes the caller's own roles, unchanged");
        MockTenantRepository.Verify(r => r.GetSessionAsync(), Times.Never);
    }

    public static TheoryData<string[], int> Callers => new()
    {
        { Array.Empty<string>(), 0 },
        { new[] { "FileViewer" }, 0 },
        { new[] { ReaderRole }, StoredRows }
    };

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task QueryEntities_ReturnsOnlyWhatTheReadRuleAllowsTheCaller(string[] roles, int expectedRows)
    {
        GivenCaller(roles);

        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, CkTypeId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Entities.Should().HaveCount(expectedRows);
        result.TotalCount.Should().Be(expectedRows);
        VerifyOnlyTheCallersOwnContext(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task QueryEntitiesSimple_ReturnsOnlyWhatTheReadRuleAllowsTheCaller(string[] roles, int expectedRows)
    {
        GivenCaller(roles);

        var result = await RuntimeEntityCrudTools.QueryEntitiesSimple(MockServer.Object, CkTypeId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Entities.Should().HaveCount(expectedRows);
        VerifyOnlyTheCallersOwnContext(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task QueryEntitiesAggregation_CountsOnlyWhatTheReadRuleAllowsTheCaller(string[] roles,
        int expectedRows)
    {
        GivenCaller(roles);

        var result = await RuntimeAggregationTools.QueryEntitiesAggregation(MockServer.Object, CkTypeId,
            aggregations: [new() { Function = AggregationFunctionDto.count, Alias = "n" }]);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        result.Rows.Single()["n"].Should().Be((long)expectedRows);
        VerifyOnlyTheCallersOwnContext(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task QueryEntitiesGrouping_GroupsOnlyWhatTheReadRuleAllowsTheCaller(string[] roles, int expectedRows)
    {
        GivenCaller(roles);

        var result = await RuntimeAggregationTools.QueryEntitiesGrouping(MockServer.Object, CkTypeId,
            groupByAttributePaths: ["FacilityId"],
            aggregations: [new() { Function = AggregationFunctionDto.count, Alias = "n" }]);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage ?? "");
        if (expectedRows == 0)
        {
            result.Rows.Should().BeEmpty();
        }
        else
        {
            result.Rows.Should().ContainSingle();
            result.Rows[0]["FacilityId"].Should().Be("F1");
            result.Rows[0]["n"].Should().Be((long)expectedRows);
        }

        VerifyOnlyTheCallersOwnContext(roles);
    }
}
