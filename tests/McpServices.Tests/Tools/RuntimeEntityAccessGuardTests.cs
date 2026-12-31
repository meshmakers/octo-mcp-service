using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using RtRecordDto = Meshmakers.Octo.Communication.Contracts.DataTransferObjects.RtRecordDto;
using Meshmakers.Octo.Backend.McpServices.Models.Aggregation;
using Meshmakers.Octo.Backend.McpServices.Models.Filters;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Moq;
using Xunit;
using CkTypeAssociationDirectionDto = Meshmakers.Octo.Backend.McpServices.Models.CkTypeAssociationDirectionDto;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#8043: the generic CRUD, query and aggregation tools read and write the tenant repository directly, so they enforce
///     the CK attribute access rules themselves: Hidden values never leave the server, Hidden attributes are never queried,
///     Hidden / MethodOnly (and, on update, ReadOnly) attributes and the identity-owned User fields are never written, and a
///     new System.Identity/User is refused (User.CreateUser-1 replaces the generic create). The model mirrors System.Identity
///     User; every value is a fixed dummy string.
/// </summary>
public class RuntimeEntityAccessGuardTests : TestBase
{
    private const string UserFullId = "System.Identity-2.30.0/User-1";
    private const string UserRtId = "System.Identity/User";
    private const string DeviceFullId = "TestModule-1.0.0/Device-1";
    private const string BaseFullId = "TestModule-1.0.0/Principal-1";

    private const string DummyPasswordHash = "dummy-password-hash-value";
    private const string DummySecurityStamp = "dummy-security-stamp-value";
    private const string DummyTokenValue = "dummy-authenticator-token-value";
    private const string DummyRecoveryCode = "dummy-recovery-code-value";
    private const string DummyProviderKey = "dummy-provider-key-value";

    private static readonly CkId<CkRecordId> UserTokenRecordId = new("System.Identity-2.30.0/UserToken-1");
    private static readonly CkId<CkRecordId> ProfileRecordId = new("System.Identity-2.30.0/Profile-1");
    private static readonly CkId<CkRecordId> LoginRecordId = new("System.Identity-2.30.0/Login-1");

    // System.Identity/Client with the record array ClientSecrets of the record Secret, whose member Value
    // (System.Identity/Value, the stored secret hash) is withheld from every read path although it is ReadWrite.
    private const string ClientFullId = "System.Identity-3.10.0/Client-1";
    private const string DummySecretHash = "dummy-stored-secret-hash";
    private static readonly CkId<CkRecordId> SecretRecordId = new("System.Identity-3.10.0/Secret-1");

    private readonly List<CkTypeGraph> _types = [];
    private readonly List<CkRecordGraph> _records = [];

    public RuntimeEntityAccessGuardTests()
    {
        _records.Add(CkGraphTestBuilder.BuildRecordWithAccess(UserTokenRecordId,
            ("Name", AttributeValueTypesDto.String, null, null),
            ("Value", AttributeValueTypesDto.String, null, null)));
        _records.Add(CkGraphTestBuilder.BuildRecordWithAccess(ProfileRecordId,
            ("Nickname", AttributeValueTypesDto.String, null, null),
            ("RecoveryCode", AttributeValueTypesDto.String, null, CkAttributeAccessDto.Hidden)));
        _records.Add(CkGraphTestBuilder.BuildRecordWithAccess(LoginRecordId,
            ("Provider", AttributeValueTypesDto.String, null, null),
            ("ProviderKey", AttributeValueTypesDto.String, null, CkAttributeAccessDto.Hidden)));

        _types.Add(BuildUserType([]));
        _records.Add(BuildSecretRecord());
        _types.Add(CkGraphTestBuilder.BuildTypeWithAccess(ClientFullId, [], [], [],
            ("ClientId", AttributeValueTypesDto.String, null, null),
            ("ClientSecrets", AttributeValueTypesDto.RecordArray, SecretRecordId, null)));
        _types.Add(CkGraphTestBuilder.BuildTypeWithAccess(DeviceFullId, [], [], [],
            ("Name", AttributeValueTypesDto.String, null, null),
            ("SerialNumber", AttributeValueTypesDto.String, null, CkAttributeAccessDto.ReadOnly),
            ("Firmware", AttributeValueTypesDto.String, null, CkAttributeAccessDto.MethodOnly),
            ("PairingKey", AttributeValueTypesDto.String, null, CkAttributeAccessDto.Hidden),
            ("Passcode", AttributeValueTypesDto.Secret, null, CkAttributeAccessDto.Hidden),
            ("SecurityStamp", AttributeValueTypesDto.String, null, null)));
        _types.Add(CkGraphTestBuilder.BuildTypeWithAccess(BaseFullId, [], [], [UserFullId],
            ("Name", AttributeValueTypesDto.String, null, null)));

        MockCkCacheService.Setup(c => c.GetCkTypes(It.IsAny<string>())).Returns(() => _types);
        MockCkCacheService.Setup(c => c.GetCkRecords(It.IsAny<string>())).Returns(() => _records);
        MockCkCacheService.Setup(c => c.GetRtCkType(It.IsAny<string>(), It.IsAny<RtCkId<CkTypeId>>()))
            .Returns((string _, RtCkId<CkTypeId> id) =>
                FindType(id) ?? throw new InvalidOperationException($"unknown type {id}"));
        MockCkCacheService.Setup(c => c.GetCkType(It.IsAny<string>(), It.IsAny<CkId<CkTypeId>>()))
            .Returns((string _, CkId<CkTypeId> id) =>
                FindType(id.ToRtCkId()) ?? throw new InvalidOperationException($"unknown type {id}"));
        MockCkCacheService
            .Setup(c => c.TryGetRtCkType(It.IsAny<string>(), It.IsAny<RtCkId<CkTypeId>>(),
                out It.Ref<CkTypeGraph?>.IsAny))
            .Returns(new TryGetRtCkTypeCallback((string _, RtCkId<CkTypeId> id, out CkTypeGraph? graph) =>
            {
                graph = FindType(id);
                return graph != null;
            }));
        MockCkCacheService
            .Setup(c => c.TryGetCkType(It.IsAny<string>(), It.IsAny<CkId<CkTypeId>>(), out It.Ref<CkTypeGraph?>.IsAny))
            .Returns(new TryGetCkTypeCallback((string _, CkId<CkTypeId> id, out CkTypeGraph? graph) =>
            {
                graph = FindType(id.ToRtCkId());
                return graph != null;
            }));
        MockCkCacheService.Setup(c => c.GetRtCkRecord(It.IsAny<string>(), It.IsAny<RtCkId<CkRecordId>>()))
            .Returns((string _, RtCkId<CkRecordId> id) =>
                _records.Single(r => r.CkRecordId.ToRtCkId().ToString() == id.ToString()));
        MockCkCacheService
            .Setup(c => c.TryGetCkRecord(It.IsAny<string>(), It.IsAny<CkId<CkRecordId>>(),
                out It.Ref<CkRecordGraph?>.IsAny))
            .Returns(new TryGetCkRecordCallback((string _, CkId<CkRecordId> id, out CkRecordGraph? graph) =>
            {
                graph = _records.FirstOrDefault(r => r.CkRecordId.ToRtCkId().ToString() == id.ToRtCkId().ToString());
                return graph != null;
            }));
    }

    private delegate bool TryGetRtCkTypeCallback(string tenantId, RtCkId<CkTypeId> id, out CkTypeGraph? graph);

    private delegate bool TryGetCkTypeCallback(string tenantId, CkId<CkTypeId> id, out CkTypeGraph? graph);

    private delegate bool TryGetCkRecordCallback(string tenantId, CkId<CkRecordId> id, out CkRecordGraph? graph);

    // Like the real cache (CkCache.TryGetRtCkType: a dictionary keyed by the version-less runtime id): an RtCkId that
    // spells a model version does not match.
    private CkTypeGraph? FindType(RtCkId<CkTypeId> id) =>
        _types.FirstOrDefault(t => t.CkTypeId.ToRtCkId().ToString() == id.ToString());

    private static CkTypeGraph BuildUserType(IReadOnlyCollection<(string, CkMethodDto)> methods) =>
        CkGraphTestBuilder.BuildTypeWithAccess(UserFullId, methods, [BaseFullId], [],
            ("Name", AttributeValueTypesDto.String, null, null),
            ("UserName", AttributeValueTypesDto.String, null, CkAttributeAccessDto.MethodOnly),
            ("Email", AttributeValueTypesDto.String, null, CkAttributeAccessDto.MethodOnly),
            ("PasswordHash", AttributeValueTypesDto.String, null, CkAttributeAccessDto.Hidden),
            ("SecurityStamp", AttributeValueTypesDto.String, null, CkAttributeAccessDto.Hidden),
            ("UserTokens", AttributeValueTypesDto.RecordArray, UserTokenRecordId, CkAttributeAccessDto.Hidden),
            // System.Identity 3.0.0 (AB#8053): the identity-owned user fields are MethodOnly in the model.
            ("LockoutEnd", AttributeValueTypesDto.DateTime, null, CkAttributeAccessDto.MethodOnly),
            ("TwoFactorEnabled", AttributeValueTypesDto.Boolean, null, CkAttributeAccessDto.MethodOnly),
            ("NormalizedUserName", AttributeValueTypesDto.String, null, CkAttributeAccessDto.MethodOnly),
            ("EmailConfirmed", AttributeValueTypesDto.Boolean, null, CkAttributeAccessDto.MethodOnly),
            ("Profile", AttributeValueTypesDto.Record, ProfileRecordId, null),
            ("Logins", AttributeValueTypesDto.RecordArray, LoginRecordId, null));

    private RtEntity GivenStoredUser()
    {
        var user = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = new RtCkId<CkTypeId>(UserRtId),
            RtVersion = 4
        };
        user.SetAttributeValue("Name", AttributeValueTypesDto.String, "Test User");
        user.SetAttributeValue("Email", AttributeValueTypesDto.String, "user@example.test");
        user.SetAttributeValue("PasswordHash", AttributeValueTypesDto.String, DummyPasswordHash);
        user.SetAttributeValue("SecurityStamp", AttributeValueTypesDto.String, DummySecurityStamp);
        user.SetAttributeValue("UserTokens", AttributeValueTypesDto.RecordArray, new List<object>
        {
            NewRecord(UserTokenRecordId, ("Name", "authenticator"), ("Value", DummyTokenValue))
        });
        user.SetAttributeValue("Profile", AttributeValueTypesDto.Record, NewRecord(ProfileRecordId, ("Nickname", "tester"), ("RecoveryCode", DummyRecoveryCode)));
        user.SetAttributeValue("Logins", AttributeValueTypesDto.RecordArray, new List<object>
        {
            NewRecord(LoginRecordId, ("Provider", "dummy-idp"), ("ProviderKey", DummyProviderKey))
        });

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync(user);
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync(new ResultSet<RtEntity>([user], 1, null, null));
        return user;
    }

    private static RtRecord NewRecord(CkId<CkRecordId> recordId, params (string Name, object Value)[] values)
    {
        var record = new RtRecord { CkRecordId = recordId.ToRtCkId() };
        foreach (var (name, value) in values)
        {
            record.SetAttributeValue(name, AttributeValueTypesDto.String, value);
        }

        return record;
    }

    private static string Json(object response) => JsonSerializer.Serialize(response);

    private static void ShouldNotLeakHiddenValues(object response)
    {
        var json = Json(response);
        json.Should().NotContain(DummyPasswordHash).And.NotContain(DummySecurityStamp)
            .And.NotContain(DummyTokenValue).And.NotContain(DummyRecoveryCode).And.NotContain(DummyProviderKey);
        json.Should().NotContainEquivalentOf("passwordHash").And.NotContainEquivalentOf("securityStamp")
            .And.NotContainEquivalentOf("userTokens").And.NotContainEquivalentOf("recoveryCode")
            .And.NotContainEquivalentOf("providerKey");
    }

    private void VerifyNoSessionOpened() =>
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()), Times.Never);

    private void VerifyNoWrite()
    {
        MockTenantRepository.Verify(r => r.UpdateOneRtEntityByIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(), It.IsAny<RtEntity>()), Times.Never);
        MockTenantRepository.Verify(r => r.ApplyChangesAsync(It.IsAny<IOctoSession>(),
            It.IsAny<IReadOnlyList<IEntityUpdateInfo<RtEntity>>>(), It.IsAny<OperationResult>()), Times.Never);
        MockTenantRepository.Verify(r => r.InsertOneRtEntityAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntity>()), Times.Never);
    }

    private static AttributeUpdateItem Item(string path, string json) =>
        new() { AttributePath = path, Value = JsonDocument.Parse(json).RootElement.Clone() };

    private static FieldFilterCriteriaDto Filter(string path, FilterOperatorDto op, object? value = null) =>
        new() { Fields = [new FieldFilterDto { AttributePath = path, Operator = op, Value = value }] };

    // ── reads: Hidden values never leave the server ─────────────────────────────────────────

    [Fact]
    public async Task GetEntityById_User_ReturnsVisibleAttributesButNoHiddenValue()
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.GetEntityById(MockServer.Object, UserFullId, user.RtId.ToString());

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Entity!.Attributes!.Select(a => a.AttributeName).Should()
            .BeEquivalentTo("name", "email", "profile", "logins");
        var profile = (RtRecordDto)result.Entity.Attributes!.Single(a => a.AttributeName == "profile").Value!;
        profile.Attributes!.Select(a => a.AttributeName).Should().BeEquivalentTo("nickname");
        ShouldNotLeakHiddenValues(result);
    }

    [Fact]
    public async Task GetEntityById_VisibleRecordArrayWithAHiddenChild_ReturnsTheElementsWithoutTheChild()
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.GetEntityById(MockServer.Object, UserFullId, user.RtId.ToString());

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var logins = ((IEnumerable<object>)result.Entity!.Attributes!.Single(a => a.AttributeName == "logins").Value!)
            .Cast<RtRecordDto>().ToList();
        logins.Should().HaveCount(1);
        logins[0].Attributes!.Select(a => a.AttributeName).Should().BeEquivalentTo("provider");
        Json(result).Should().NotContain(DummyProviderKey).And.Contain("dummy-idp");
    }

    [Fact]
    public async Task QueryEntities_User_ReturnsNoHiddenValue()
    {
        GivenStoredUser();

        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, UserFullId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Entities.Should().HaveCount(1);
        ShouldNotLeakHiddenValues(result);
    }

    [Fact]
    public async Task QueryEntitiesSimple_RequestingAHiddenAttributePath_ReturnsNoValue()
    {
        GivenStoredUser();

        var result = await RuntimeEntityCrudTools.QueryEntitiesSimple(MockServer.Object, UserFullId,
            attributePaths: ["passwordHash", "userTokens.value", "name"]);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Entities!.Single().Attributes!.Select(a => a.AttributeName).Should().BeEquivalentTo("name");
        ShouldNotLeakHiddenValues(result);
    }

    [Fact]
    public async Task UpdateEntity_StaleVersionConflictPayload_ReturnsNoHiddenValue()
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), UserFullId,
            [Item("Name", "\"renamed\"")], expectedVersion: 1);

        result.IsConflict.Should().BeTrue();
        result.Entity.Should().NotBeNull();
        ShouldNotLeakHiddenValues(result);
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_SimpleQueryOverUsers_ReturnsNoHiddenValue()
    {
        GivenStoredUser();
        var query = new RtSimpleRtQuery { QueryCkTypeId = UserRtId };
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(query);

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(MockServer.Object, "507f1f77bcf86cd799439011");

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Entities.Should().HaveCount(1);
        ShouldNotLeakHiddenValues(result);
    }

    // ── queries: Hidden attributes are never filtered, aggregated or grouped ────────────────

    [Theory]
    [InlineData("passwordHash", FilterOperatorDto.Equals)]
    [InlineData("PasswordHash", FilterOperatorDto.StartsWith)]
    [InlineData("securityStamp", FilterOperatorDto.IsNull)]
    [InlineData("userTokens.value", FilterOperatorDto.Like)]
    [InlineData("userTokens[0].value", FilterOperatorDto.Equals)]
    [InlineData("profile.recoveryCode", FilterOperatorDto.Equals)]
    [InlineData("profile", FilterOperatorDto.IsNotNull)]
    public async Task QueryEntities_FilterOnAHiddenPath_IsRefusedBeforeAnySession(string path, FilterOperatorDto op)
    {
        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, UserFullId,
            Filter(path, op, DummyPasswordHash));

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode).And.Contain(path)
            .And.NotContain(DummyPasswordHash);
        VerifyNoSessionOpened();
    }

    [Fact]
    public async Task QueryEntities_NestedFilterOnAHiddenAttribute_IsRefused()
    {
        var filters = new FieldFilterCriteriaDto
        {
            Fields = [new FieldFilterDto { AttributePath = "name", Operator = FilterOperatorDto.Equals, Value = "x" }],
            NestedFilters = [Filter("passwordHash", FilterOperatorDto.Equals, DummyPasswordHash)]
        };

        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, UserFullId, filters);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode);
        VerifyNoSessionOpened();
    }

    [Fact]
    public async Task QueryEntities_OnABaseType_FilterOnAHiddenAttributeOfADerivedType_IsRefused()
    {
        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, BaseFullId,
            Filter("passwordHash", FilterOperatorDto.Equals, DummyPasswordHash));

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode);
        VerifyNoSessionOpened();
    }

    [Fact]
    public async Task QueryEntities_FilterOnAVisibleAttribute_IsNotRefused()
    {
        GivenStoredUser();

        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, UserFullId,
            Filter("profile.nickname", FilterOperatorDto.Equals, "tester"));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
    }

    [Fact]
    public async Task QueryEntitiesSimple_FilterOnAHiddenAttribute_IsRefused()
    {
        var result = await RuntimeEntityCrudTools.QueryEntitiesSimple(MockServer.Object, UserFullId,
            [new SimpleFilterDto { AttributePath = "securityStamp", Value = DummySecurityStamp }]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode).And.NotContain(DummySecurityStamp);
        VerifyNoSessionOpened();
    }

    [Fact]
    public async Task NavigateAssociations_FilterOnAHiddenAttributeOfTheTarget_IsRefused()
    {
        var result = await RuntimeEntityCrudTools.NavigateAssociations(MockServer.Object, "System.Identity/Group",
            "507f1f77bcf86cd799439011", "System.Identity/GroupMember", CkTypeAssociationDirectionDto.Outbound,
            UserRtId, [new SimpleFilterDto { AttributePath = "passwordHash", Value = DummyPasswordHash }]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode);
        VerifyNoSessionOpened();
    }

    [Fact]
    public async Task GetAssociationTree_RootFilterOnAHiddenAttribute_IsRefused()
    {
        var result = await RuntimeEntityCrudTools.GetAssociationTree(MockServer.Object, UserFullId,
            "System/ParentChild", CkTypeAssociationDirectionDto.Inbound,
            rootFilters: [new SimpleFilterDto { AttributePath = "passwordHash", Value = DummyPasswordHash }]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode);
        VerifyNoSessionOpened();
    }

    [Theory]
    [InlineData(AggregationFunctionDto.min, "passwordHash")]
    [InlineData(AggregationFunctionDto.max, "securityStamp")]
    [InlineData(AggregationFunctionDto.count, "userTokens.value")]
    public async Task QueryEntitiesAggregation_OnAHiddenAttribute_IsRefused(AggregationFunctionDto function, string path)
    {
        var result = await RuntimeAggregationTools.QueryEntitiesAggregation(MockServer.Object, UserFullId,
            [new AggregationColumnDto { Function = function, AttributePath = path }]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode).And.Contain("aggregation");
        VerifyNoSessionOpened();
    }

    [Fact]
    public async Task QueryEntitiesGrouping_GroupByAHiddenAttribute_IsRefused()
    {
        var result = await RuntimeAggregationTools.QueryEntitiesGrouping(MockServer.Object, UserFullId,
            ["passwordHash"], [new AggregationColumnDto { Function = AggregationFunctionDto.count }]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode).And.Contain("group-by");
        VerifyNoSessionOpened();
        // The Hidden check runs before any engine query; a refusal of the aggregation bound is no oracle either.
        MockTenantRepository.Verify(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()),
            Times.Never);
    }

    [Fact]
    public async Task QueryEntitiesAggregation_FilterOnAHiddenAttribute_IsRefused()
    {
        var result = await RuntimeAggregationTools.QueryEntitiesAggregation(MockServer.Object, UserFullId,
            [new AggregationColumnDto { Function = AggregationFunctionDto.count }],
            Filter("passwordHash", FilterOperatorDto.StartsWith, "dummy"));

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode);
        VerifyNoSessionOpened();
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_StoredFilterOnAHiddenAttribute_IsRefusedAndNotRun()
    {
        var query = new RtSimpleRtQuery { QueryCkTypeId = UserRtId };
        query.FieldFilter = new AttributeRecordValueList<RtFieldFilterRecord>
        {
            new RtFieldFilterRecord { AttributePath = "PasswordHash", ComparisonValue = DummyPasswordHash }
        };
        GivenQueryType(query, "SimpleRtQuery");
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(query);

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(MockServer.Object, "507f1f77bcf86cd799439011");

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode)
            .And.Contain(AttributeAccessGuard.StoredFilterOperation).And.NotContain(DummyPasswordHash);
        MockTenantRepository.Verify(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()),
            Times.Never);
    }

    [Fact]
    public async Task ExecuteRuntimeQuery_ExtraFilterOnAHiddenAttribute_IsRefused()
    {
        var query = new RtSimpleRtQuery { QueryCkTypeId = UserRtId };
        GivenQueryType(query, "SimpleRtQuery");
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync<RtPersistentQuery>(It.IsAny<IOctoSession>(), It.IsAny<OctoObjectId>()))
            .ReturnsAsync(query);

        var result = await RuntimeAggregationTools.ExecuteRuntimeQuery(MockServer.Object, "507f1f77bcf86cd799439011",
            Filter("securityStamp", FilterOperatorDto.Equals, DummySecurityStamp));

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode);
    }

    [Fact]
    public async Task CreateEntity_StoredQueryWithAHiddenGroupingColumn_IsRefusedAndNotInserted()
    {
        var created = new RtEntity();
        var queryTypeId = GivenQueryType(created, "GroupingAggregationRtQuery");
        created.SetAttributeValue("QueryCkTypeId", AttributeValueTypesDto.String, UserRtId);
        created.SetAttributeValue("GroupingColumns", AttributeValueTypesDto.StringArray, new List<object> { "SecurityStamp" });
        MockTenantRepository.Setup(r => r.CreateTransientRtEntityAsync(It.IsAny<CkId<CkTypeId>>()))
            .ReturnsAsync(created);

        var result = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, queryTypeId.ToString(),
            [Item("Name", "\"oracle\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(AttributeAccessGuard.NotQueryableCode);
        result.ErrorMessage.Should().Contain(AttributeAccessGuard.StoredGroupByOperation);
        VerifyNoWrite();
    }

    [Fact]
    public async Task UpdateEntity_StoredQueryWithAHiddenFilterPath_IsRefusedAndNotWritten()
    {
        var stored = new RtEntity { RtId = OctoObjectId.GenerateNewId(), RtVersion = 2 };
        GivenQueryType(stored, "SimpleRtQuery");
        stored.SetAttributeValue("QueryCkTypeId", AttributeValueTypesDto.String, UserRtId);
        stored.SetAttributeValue("FieldFilter", AttributeValueTypesDto.RecordArray, new List<object>
        {
            NewRecord(new CkId<CkRecordId>("System-2.0.0/FieldFilter-1"), ("AttributePath", "PasswordHash"))
        });
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync(stored);

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, stored.RtId.ToString(),
            stored.CkTypeId!.ToString(), [Item("Name", "\"renamed\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode)
            .And.Contain(AttributeAccessGuard.StoredFilterOperation);
        VerifyNoWrite();
    }

    [Fact]
    public async Task CreateEntity_StoredQueryOnAnUnknownType_GroupingByARecordWithAHiddenChild_IsRefused()
    {
        var created = new RtEntity();
        var queryTypeId = GivenQueryType(created, "GroupingAggregationRtQuery");
        created.SetAttributeValue("QueryCkTypeId", AttributeValueTypesDto.String, "TestModule/Missing");
        created.SetAttributeValue("GroupingColumns", AttributeValueTypesDto.StringArray, new List<object> { "profile" });
        MockTenantRepository.Setup(r => r.CreateTransientRtEntityAsync(It.IsAny<CkId<CkTypeId>>()))
            .ReturnsAsync(created);

        var result = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, queryTypeId.ToString(),
            [Item("Name", "\"oracle\"")]);

        result.IsSuccess.Should().BeFalse("an unknown query type is checked by name, fail closed");
        result.ErrorCode.Should().Be(AttributeAccessGuard.NotQueryableCode);
        VerifyNoWrite();
    }

    [Fact]
    public async Task QueryEntities_FilterOnAnAttributeThatIsHiddenAndSecret_ReportsTheHiddenCode()
    {
        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, DeviceFullId,
            Filter("passcode", FilterOperatorDto.Equals, "dummy"));

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode);
    }

    [Fact]
    public async Task NavigateAssociations_TargetGivenByFullId_IsCheckedAgainstThatTypeOnly()
    {
        // Device declares a visible SecurityStamp; it is Hidden only on User. With the full id the target resolves, so
        // the filter is allowed (a by-name fallback would refuse it).
        var result = await RuntimeEntityCrudTools.NavigateAssociations(MockServer.Object, UserRtId,
            "507f1f77bcf86cd799439011", "System/ParentChild", CkTypeAssociationDirectionDto.Outbound,
            DeviceFullId, [new SimpleFilterDto { AttributePath = "securityStamp", Value = "x" }]);

        (result.ErrorMessage ?? string.Empty).Should().NotStartWith(AttributeAccessGuard.NotQueryableCode);
    }

    [Fact]
    public async Task UpdateEntity_ViaABaseTypeId_OfADerivedUser_RefusesTheDerivedHiddenAttribute()
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), BaseFullId,
            [Item("passwordHash", "\"dummy-new-value\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotWritableCode).And.Contain("access: Hidden");
        VerifyNoWrite();
    }

    [Fact]
    public async Task UpdateEntity_ViaABaseTypeId_OfADerivedUser_RefusesAnIdentityOwnedField()
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), BaseFullId,
            [Item("twoFactorEnabled", "false")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotWritableCode)
            .And.Contain("access: MethodOnly");
        VerifyNoWrite();
    }

    // Registers the CK type of the given stored-query entity as a type derived from System/PersistentQuery and sets the
    // entity's CkTypeId as the repository does when it loads it.
    private CkId<CkTypeId> GivenQueryType(RtEntity query, string elementName)
    {
        var fullId = new CkId<CkTypeId>($"System-2.0.0/{elementName}-1");
        query.CkTypeId = fullId.ToRtCkId();
        if (FindType(fullId.ToRtCkId()) == null)
        {
            _types.Add(CkGraphTestBuilder.BuildTypeWithAccess(fullId.ToString(), [],
                [$"System-2.0.0/{SystemCkIds.RtCkPersistentQueryTypeId.ElementId.FullName}"], [],
                ("Name", AttributeValueTypesDto.String, null, null)));
        }

        return fullId;
    }

    // ── writes: Hidden / MethodOnly / ReadOnly-on-update / identity-owned are refused ──────

    [Theory]
    [InlineData("passwordHash", "Hidden")]
    [InlineData("SecurityStamp", "Hidden")]
    [InlineData("userTokens[0].value", "Hidden")]
    [InlineData("email", "MethodOnly")]
    [InlineData("lockoutEnd", "MethodOnly")] // ReadOnly until System.Identity 2.30.0 (AB#8053)
    public async Task UpdateEntity_ProtectedAttribute_IsRefusedWithoutWrite(string path, string access)
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), UserFullId,
            [Item(path, "\"dummy-new-value\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotWritableCode).And.Contain(path)
            .And.Contain($"access: {access}").And.NotContain("dummy-new-value");
        VerifyNoSessionOpened();
        VerifyNoWrite();
    }

    [Fact]
    public async Task UpdateEntity_HiddenSubAttributeOfAVisibleRecord_IsRefused()
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), UserFullId,
            [Item("profile.recoveryCode", "\"dummy-new-value\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotWritableCode).And.Contain("access: Hidden");
        VerifyNoWrite();
    }

    [Theory]
    [InlineData("twoFactorEnabled", "false")]
    [InlineData("NormalizedUserName", "\"dummy\"")]
    [InlineData("EmailConfirmed", "true")]
    public async Task UpdateEntity_IdentityOwnedUserField_IsRefused(string path, string json)
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), UserFullId,
            [Item(path, json)]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotWritableCode)
            .And.Contain("access: MethodOnly");
        VerifyNoWrite();
    }

    [Fact]
    public async Task UpdateEntity_ClearingAHiddenAttribute_IsRefused()
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), UserFullId,
            [], clearSecretAttributes: ["passwordHash"]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotWritableCode);
        VerifyNoWrite();
    }

    [Fact]
    public async Task UpdateEntity_VisibleAttributeOfAUser_IsWrittenAndHiddenValuesStayUntouched()
    {
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), UserFullId,
            [Item("Name", "\"renamed\"")]);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        MockTenantRepository.Verify(r => r.UpdateOneRtEntityByIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(),
            It.Is<RtEntity>(e => (string?)e.Attributes["Name"] == "renamed" &&
                                 (string?)e.Attributes["PasswordHash"] == DummyPasswordHash)), Times.Once);
        ShouldNotLeakHiddenValues(result);
    }

    [Fact]
    public async Task CreateEntity_ReadOnlyAttribute_IsAllowedOnCreate()
    {
        MockTenantRepository.Setup(r => r.CreateTransientRtEntityAsync(It.IsAny<CkId<CkTypeId>>()))
            .ReturnsAsync(new RtEntity { CkTypeId = new RtCkId<CkTypeId>("TestModule/Device") });

        var result = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, DeviceFullId,
            [Item("Name", "\"sensor\""), Item("SerialNumber", "\"SN-0001\"")]);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        MockTenantRepository.Verify(r => r.InsertOneRtEntityAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.Is<RtEntity>(e => (string?)e.Attributes["SerialNumber"] == "SN-0001")),
            Times.Once);
    }

    [Theory]
    [InlineData("Firmware", "MethodOnly")]
    [InlineData("pairingKey", "Hidden")]
    public async Task CreateEntity_MethodOnlyOrHiddenAttribute_IsRefused(string path, string access)
    {
        var result = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, DeviceFullId,
            [Item(path, "\"dummy-new-value\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(AttributeAccessGuard.NotWritableCode);
        result.ErrorMessage.Should().Contain($"access: {access}").And.NotContain("dummy-new-value");
        VerifyNoSessionOpened();
        VerifyNoWrite();
    }

    [Fact]
    public async Task CreateEntityWithSecrets_HiddenAttributeInSecrets_IsRefused()
    {
        var result = await RuntimeEntityCrudTools.CreateEntityWithSecrets(MockServer.Object, DeviceFullId,
            [Item("Name", "\"sensor\"")], [Item("pairingKey", "\"dummy-new-value\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(AttributeAccessGuard.NotWritableCode);
        VerifyNoWrite();
    }

    [Fact]
    public async Task CreateEntity_NewSystemIdentityUser_IsRefusedPointingToCreateUser()
    {
        // System.Identity 3.0.0 declares the static User.CreateUser-1 with replacesGenericCreate (AB#8053; before, the
        // engine stood in with a runtime rule).
        _types.RemoveAll(t => t.CkTypeId.ToString() == UserFullId);
        _types.Add(BuildUserType([(UserFullId, new CkMethodDto
        {
            MethodId = "CreateUser-1",
            Kind = CkMethodKindDto.Static,
            ReplacesGenericCreate = true
        })]));

        var result = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, UserFullId,
            [Item("Name", "\"new user\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(GenericCreateRefusal.Code);
        result.ErrorParameters!["methodId"].Should().Contain("CreateUser-1");
        VerifyNoSessionOpened();
        VerifyNoWrite();
    }

    // ── AB#10492: an id stored as another type answers exactly like an unknown id ─────────────────────────────

    // The raw read by id returns any type of the collection (here: a User read as Device). The tools must not reveal
    // that the id exists under another type, and must neither return nor change it.

    [Fact]
    public async Task GetEntityById_IdStoredAsAnotherType_AnswersLikeAnUnknownId()
    {
        var user = GivenStoredUser();

        var sibling = await RuntimeEntityCrudTools.GetEntityById(MockServer.Object, DeviceFullId, user.RtId.ToString());
        GivenNothingStored();
        var unknown = await RuntimeEntityCrudTools.GetEntityById(MockServer.Object, DeviceFullId, user.RtId.ToString());

        sibling.IsSuccess.Should().BeFalse();
        sibling.ErrorMessage.Should().Contain("not found in type").And.Be(unknown.ErrorMessage);
        Json(sibling).Should().Be(Json(unknown));
    }

    [Fact]
    public async Task UpdateEntity_IdStoredAsAnotherType_AnswersLikeAnUnknownId_AndWritesNothing()
    {
        var user = GivenStoredUser();

        var sibling = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), DeviceFullId,
            [Item("Name", "\"renamed\"")]);
        GivenNothingStored();
        var unknown = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, user.RtId.ToString(), DeviceFullId,
            [Item("Name", "\"renamed\"")]);

        sibling.IsSuccess.Should().BeFalse();
        sibling.ErrorMessage.Should().Contain("not found in type").And.Be(unknown.ErrorMessage);
        Json(sibling).Should().Be(Json(unknown));
        VerifyNoWrite();
    }

    [Fact]
    public async Task DeleteEntity_IdStoredAsAnotherType_AnswersLikeAnUnknownId_AndDeletesNothing()
    {
        var user = GivenStoredUser();

        var sibling = await RuntimeEntityCrudTools.DeleteEntity(MockServer.Object, DeviceFullId, user.RtId.ToString());
        GivenNothingStored();
        var unknown = await RuntimeEntityCrudTools.DeleteEntity(MockServer.Object, DeviceFullId, user.RtId.ToString());

        sibling.IsSuccess.Should().BeFalse();
        sibling.ErrorMessage.Should().Contain("not found in type").And.Be(unknown.ErrorMessage);
        Json(sibling).Should().Be(Json(unknown));
        MockTenantRepository.Verify(r => r.DeleteOneRtEntityByRtIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(), It.IsAny<DeleteOptions>()), Times.Never);
        VerifyNoWrite();
    }

    [Fact]
    public async Task GetEntityById_ViaABaseTypeId_OfADerivedUser_StillFindsIt()
    {
        // Control: a derived type stays found under its base type (AB#8043); only types outside the subtree are refused.
        var user = GivenStoredUser();

        var result = await RuntimeEntityCrudTools.GetEntityById(MockServer.Object, BaseFullId, user.RtId.ToString());

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
    }

    [Fact]
    public async Task NavigateAssociations_IdStoredAsAnotherType_AnswersLikeAnUnknownId()
    {
        var user = GivenStoredUser();

        var sibling = await RuntimeEntityCrudTools.NavigateAssociations(MockServer.Object, DeviceFullId,
            user.RtId.ToString(), "System/ParentChild", CkTypeAssociationDirectionDto.Outbound, DeviceFullId);
        GivenNothingStored();
        var unknown = await RuntimeEntityCrudTools.NavigateAssociations(MockServer.Object, DeviceFullId,
            user.RtId.ToString(), "System/ParentChild", CkTypeAssociationDirectionDto.Outbound, DeviceFullId);

        sibling.IsSuccess.Should().BeFalse();
        sibling.ErrorMessage.Should().Contain("not found in type").And.Be(unknown.ErrorMessage);
        Json(sibling).Should().Be(Json(unknown));
    }

    [Fact]
    public async Task ProposalBeforeReader_IdStoredAsAnotherType_ShowsNothing_LikeAnUnknownId()
    {
        // Kassandra round 1: an agent in Propose mode reached the raw read through the proposal's before-values; the
        // sibling's Name went into the proposal title.
        var user = GivenStoredUser();
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var sibling = await reader(user.RtId.ToString(), DeviceFullId, ["Name"], null);
        GivenNothingStored();
        var unknown = await reader(user.RtId.ToString(), DeviceFullId, ["Name"], null);

        sibling.Exists.Should().BeFalse();
        Json(sibling).Should().Be(Json(unknown)).And.NotContain("Test User");
    }

    [Fact]
    public async Task ProposalBeforeReader_StoredTypeOrBaseType_ReadsTheEntity()
    {
        // Control for the reader tests (Kassandra round 2): with the stored type or its base the reader finds the entity,
        // so the sibling and archived tests fail on the type and archive checks, not on an early exit.
        var user = GivenStoredUser();
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        foreach (var typeId in new[] { UserFullId, BaseFullId })
        {
            var before = await reader(user.RtId.ToString(), typeId, ["Name"], null);

            before.Exists.Should().BeTrue(typeId);
            Json(before).Should().Contain("Test User");
        }
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ProposalBeforeReader_ArchivedEntity_ShowsNothing_LikeAnUnknownId(bool archivedDate, bool archivedState)
    {
        var user = GivenStoredUser();
        if (archivedDate)
        {
            user.RtArchivedDateTime = DateTime.UtcNow;
        }

        if (archivedState)
        {
            user.RtState = RtState.Archived;
        }

        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var archived = await reader(user.RtId.ToString(), UserFullId, ["Name"], null);
        GivenNothingStored();
        var unknown = await reader(user.RtId.ToString(), UserFullId, ["Name"], null);

        archived.Exists.Should().BeFalse();
        Json(archived).Should().Be(Json(unknown)).And.NotContain("Test User");
    }

    [Theory]
    [InlineData("PasswordHash", UserFullId)]
    [InlineData("passwordHash", UserFullId)]
    [InlineData("PasswordHash", UserRtId)]
    [InlineData("PasswordHash", BaseFullId)] // named by the base type, Hidden on the stored derived type
    [InlineData("UserTokens", UserFullId)]
    [InlineData("Profile", UserFullId)] // a readable record with a Hidden member
    [InlineData("Logins", UserFullId)] // a readable record array with a Hidden member
    [InlineData("Logins", BaseFullId)]
    public async Task ProposalBeforeReader_HiddenAttribute_IsRecordedAsSetOnly(string attribute, string typeId)
    {
        var user = GivenStoredUser();
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(user.RtId.ToString(), typeId, [attribute, "Email"], null);

        before.Exists.Should().BeTrue();
        before.Values[attribute]!.ToJsonString().Should().Be("{\"isSet\":true}");
        before.Values["Email"]!.ToString().Should().Be("user@example.test", "a readable attribute is still shown");
        Json(before).Should().NotContain(DummyPasswordHash).And.NotContain(DummyTokenValue)
            .And.NotContain(DummyRecoveryCode).And.NotContain(DummyProviderKey);
    }

    [Fact]
    public async Task ProposalBeforeReader_HiddenAttributeWithoutAValue_IsRecordedAsNotSet()
    {
        var user = GivenStoredUser();
        user.SetAttributeValue("PasswordHash", AttributeValueTypesDto.String, null);
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(user.RtId.ToString(), UserFullId, ["PasswordHash"], null);

        before.Values["PasswordHash"]!.ToJsonString().Should().Be("{\"isSet\":false}");
    }

    [Theory]
    [InlineData("SnapshotJson")]
    [InlineData("snapshotJson")]
    public async Task ProposalBeforeReader_BlueprintSnapshotContent_IsRecordedAsSetOnly(string attribute)
    {
        const string content = "dummy-overwritten-value";
        _types.Add(BuildBackupType());
        var stored = GivenStored("System/BlueprintBackup", ("BlueprintName", "Demo"), ("SnapshotJson", content));
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(stored.RtId.ToString(), "System/BlueprintBackup", [attribute, "BlueprintName"], null);

        before.Exists.Should().BeTrue();
        before.Values[attribute]!.ToJsonString().Should().Be("{\"isSet\":true}");
        before.Values["BlueprintName"]!.ToString().Should().Be("Demo");
        Json(before).Should().NotContain(content);
    }

    /// <summary>A path is followed like the write follows it; one that cannot be followed is not known, never "not set".</summary>
    [Theory]
    [InlineData("Profile.RecoveryCode", "{\"isSet\":true}")]
    [InlineData("profile.recoveryCode", "{\"isSet\":true}")]
    [InlineData("Logins[0].ProviderKey", "{\"isSet\":true}")]
    [InlineData("Logins[0]", "{\"isSet\":true}")]
    [InlineData("Logins[1].ProviderKey", "{\"isSet\":false}")]
    [InlineData("UserTokens[0].Name", "{\"isSet\":true}")] // a readable member of a Hidden record
    [InlineData("PASSWORDHASH", "{\"isSet\":true}")]
    [InlineData("Profile.Unknown", "{\"isSet\":false}")]
    [InlineData("Logins[*].ProviderKey", "{\"isSet\":null}")]
    [InlineData("Logins[-1].ProviderKey", "{\"isSet\":null}")]
    [InlineData("Logins[Provider=dummy-idp].ProviderKey", "{\"isSet\":null}")]
    [InlineData("Logins[99999999999].ProviderKey", "{\"isSet\":null}")]
    [InlineData("Logins.ProviderKey", "{\"isSet\":null}")]
    [InlineData("Email.Part", "{\"isSet\":null}")]
    [InlineData("System.Identity/PasswordHash", "{\"isSet\":null}")] // an attribute id, not a path
    [InlineData("Profile.Nickname", "\"tester\"")]
    [InlineData("Logins[0].Provider", "\"dummy-idp\"")]
    public async Task ProposalBeforeReader_Path_ShowsAReadableValue_OrWhetherItIsSet(string path, string expected)
    {
        var user = GivenStoredUser();
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(user.RtId.ToString(), UserFullId, [path], null);

        Assert.Equal(expected, before.Values[path]?.ToJsonString());
    }

    private const string Canary = "dummy-canary-value";
    private static readonly CkId<CkRecordId> EntryId = new("TestModule-1.0.0/Entry-1");
    private static readonly CkId<CkRecordId> SpecialEntryId = new("TestModule-1.0.0/SpecialEntry-1");
    private static readonly CkId<CkRecordId> PartId = new("TestModule-1.0.0/Part-1");

    private static RtRecord Raw(CkId<CkRecordId>? id, params (string Name, object? Value)[] values)
    {
        var record = new RtRecord { CkRecordId = id?.ToRtCkId()! };
        foreach (var (name, value) in values)
        {
            record.SetAttributeRawValue(name, value);
        }

        return record;
    }

    /// <summary>A stored record value and whether it may be shown: only the declared types with known, readable members.</summary>
    public static TheoryData<string, bool> StoredRecords => new()
    {
        { "declared type", true }, { "nested declared types", true }, { "empty array", true }, { "unset member", true },
        { "derived type", false }, { "derived type without extra members", false }, { "unknown type", false }, { "no type", false },
        { "unknown member", false }, { "mixed types", false }, { "a null element", false }, { "a text element", false },
        { "a text instead of the array", false }, { "nested unknown member", false }, { "nested derived type", false },
        { "nested unknown type", false }, { "a record in a text member", false }, { "a list of records in a text member", false },
        { "a dictionary in a text member", false }, { "a secret in a text member", false }
    };

    private static object StoredRecordValue(string value)
    {
        var plain = Raw(EntryId, ("Title", "Readable"));
        RtRecord Entry(string name, object? member) => Raw(EntryId, ("Title", "Readable"), (name, member));
        return value switch
        {
            "declared type" => new List<object> { plain, plain },
            "nested declared types" => new List<object> { Entry("Part", Raw(PartId, ("Note", "n"), ("Sizes", new List<int> { 1, 2 }))) },
            "empty array" => new List<object>(),
            "unset member" => new List<object> { Entry("Part", null) },
            "derived type" => new List<object> { Raw(SpecialEntryId, ("Title", "Readable"), ("Key", Canary)) },
            "derived type without extra members" => new List<object> { Raw(SpecialEntryId, ("Title", Canary)) },
            "unknown type" => new List<object> { Raw(new CkId<CkRecordId>("TestModule-1.0.0/Gone-1"), ("Title", Canary)) },
            "no type" => new List<object> { Raw(null, ("Title", Canary)) },
            "unknown member" => new List<object> { Entry("Retired", Canary) },
            "mixed types" => new List<object> { plain, Raw(SpecialEntryId, ("Title", "Readable"), ("Key", Canary)) },
            "a null element" => new List<object?> { plain, null },
            "a text element" => new List<object> { plain, Canary },
            "a text instead of the array" => Canary,
            "nested unknown member" => new List<object> { Entry("Part", Raw(PartId, ("Retired", Canary))) },
            "nested derived type" => new List<object> { Entry("Part", Raw(SpecialEntryId, ("Key", Canary))) },
            "nested unknown type" => new List<object> { Entry("Part", Raw(new CkId<CkRecordId>("TestModule-1.0.0/Gone-1"), ("Note", Canary))) },
            "a record in a text member" => new List<object> { Raw(EntryId, ("Title", Raw(SpecialEntryId, ("Key", Canary)))) },
            "a list of records in a text member" =>
                new List<object> { Raw(EntryId, ("Title", new List<object> { Raw(SpecialEntryId, ("Key", Canary)) })) },
            "a dictionary in a text member" =>
                new List<object> { Raw(EntryId, ("Title", new Dictionary<string, object> { ["Key"] = Canary })) },
            "a secret in a text member" => new List<object> { Raw(EntryId, ("Title", RtSecretValue.LegacyPlaintext(Canary))) },
            _ => throw new ArgumentOutOfRangeException(nameof(value), value, null)
        };
    }

    private RtEntity GivenStoredBox(object entries)
    {
        _records.Add(CkGraphTestBuilder.BuildRecordWithAccess(EntryId,
            ("Title", AttributeValueTypesDto.String, null, null), ("Part", AttributeValueTypesDto.Record, PartId, null)));
        _records.Add(CkGraphTestBuilder.BuildRecordWithAccess(SpecialEntryId,
            ("Title", AttributeValueTypesDto.String, null, null), ("Part", AttributeValueTypesDto.Record, PartId, null),
            ("Key", AttributeValueTypesDto.String, null, CkAttributeAccessDto.Hidden)));
        _records.Add(CkGraphTestBuilder.BuildRecordWithAccess(PartId,
            ("Note", AttributeValueTypesDto.String, null, null), ("Sizes", AttributeValueTypesDto.IntegerArray, null, null)));
        _types.Add(CkGraphTestBuilder.BuildTypeWithAccess("TestModule-1.0.0/Box-1", [], [], [],
            ("Entries", AttributeValueTypesDto.RecordArray, EntryId, null)));
        var stored = GivenStored("TestModule/Box");
        stored.SetAttributeRawValue("Entries", entries);
        return stored;
    }

    [Theory]
    [MemberData(nameof(StoredRecords))]
    public async Task ProposalBeforeReader_RecordValue_IsShownOnlyWhenEveryStoredPartIsKnownAndReadable(string value, bool isShown)
    {
        var stored = GivenStoredBox(StoredRecordValue(value));
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(stored.RtId.ToString(), "TestModule/Box", ["Entries"], null);

        if (isShown)
        {
            before.Values["Entries"].Should().BeOfType<System.Text.Json.Nodes.JsonArray>();
        }
        else
        {
            Assert.Equal("{\"isSet\":true}", before.Values["Entries"]?.ToJsonString());
        }

        Json(before).Should().NotContain(Canary);
    }

    [Theory]
    [InlineData(true, "{\"isSet\":null}")]
    [InlineData(false, "{\"isSet\":true}")]
    public async Task ProposalBeforeReader_RecordTypeThatDoesNotResolve_ShowsNoValue(bool throws, string expected)
    {
        var stored = GivenStoredBox(new List<object> { Raw(EntryId, ("Title", Canary)) });
        var setup = MockCkCacheService
            .Setup(c => c.TryGetCkRecord(It.IsAny<string>(), It.IsAny<CkId<CkRecordId>>(), out It.Ref<CkRecordGraph?>.IsAny));
        if (throws)
        {
            setup.Throws(new InvalidOperationException("model not loaded"));
        }
        else
        {
            setup.Returns(false);
        }

        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(stored.RtId.ToString(), "TestModule/Box", ["Entries"], null);

        Assert.Equal(expected, before.Values["Entries"]?.ToJsonString());
        Json(before).Should().NotContain(Canary);
    }

    [Fact]
    public async Task ProposalBeforeReader_WithheldRecordMember_IsRecordedAsSetOnly()
    {
        var client = GivenStoredClient();
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(client.RtId.ToString(), ClientFullId, ["ClientSecrets", "ClientId"], null);

        before.Values["ClientSecrets"]!.ToJsonString().Should().Be("{\"isSet\":true}");
        before.Values["ClientId"]!.ToString().Should().Be("withheld-client");
        Json(before).Should().NotContain(DummySecretHash);
    }

    [Fact]
    public async Task ProposalBeforeReader_HiddenName_IsRecordedAsSetOnly()
    {
        _types.Add(CkGraphTestBuilder.BuildTypeWithAccess("TestModule-1.0.0/Vault-1", [], [], [],
            ("Name", AttributeValueTypesDto.String, null, CkAttributeAccessDto.Hidden),
            ("Description", AttributeValueTypesDto.String, null, null)));
        var stored = GivenStored("TestModule/Vault", ("Name", "dummy-hidden-name"), ("Description", "Cellar"));
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(stored.RtId.ToString(), "TestModule/Vault", ["Description"], null);

        before.Values["name"]!.ToJsonString().Should().Be("{\"isSet\":true}");
        before.Values["Description"]!.ToString().Should().Be("Cellar");
        Json(before).Should().NotContain("dummy-hidden-name");
    }

    [Fact]
    public async Task ProposalBeforeReader_AttributeTheStoredTypeDoesNotKnow_IsRecordedAsSetOnly()
    {
        var stored = GivenStored("TestModule/Device", ("Name", "Device 1"), ("Retired", "dummy-unknown-value"));
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(stored.RtId.ToString(), DeviceFullId, ["Retired", "Missing"], null);

        before.Values["Retired"]!.ToJsonString().Should().Be("{\"isSet\":true}");
        before.Values["Missing"].Should().BeNull();
        before.Values["name"]!.ToString().Should().Be("Device 1");
        Json(before).Should().NotContain("dummy-unknown-value");
    }

    [Fact]
    public async Task ProposalBeforeReader_SecretAttribute_IsRecordedAsSetOnly()
    {
        const string gateway = "TestModule-1.0.0/Gateway-1";
        _types.Add(CkGraphTestBuilder.BuildTypeWithAccess(gateway, [], [], [],
            ("Name", AttributeValueTypesDto.String, null, null),
            ("Token", AttributeValueTypesDto.Secret, null, null)));
        var stored = GivenStored("TestModule/Gateway", ("Name", "Gateway 1"), ("Token", DummyTokenValue));
        var reader = Meshmakers.Octo.Backend.McpServices.Services.Agents.ProposalBeforeValues.For(MockServer.Object);

        var before = await reader(stored.RtId.ToString(), gateway, ["Token", "Name"], null);

        before.Values["Token"]!.ToJsonString().Should().Be("{\"isSet\":true}");
        before.Values["Name"]!.ToString().Should().Be("Gateway 1");
        Json(before).Should().NotContain(DummyTokenValue);
    }

    private RtEntity GivenStored(string rtCkTypeId, params (string Name, string Value)[] values)
    {
        var stored = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>(rtCkTypeId), RtVersion = 1
        };
        foreach (var (name, value) in values)
        {
            stored.SetAttributeValue(name, AttributeValueTypesDto.String, value);
        }

        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync(stored);
        return stored;
    }

    // System/BlueprintBackup: SnapshotJson has no access in the model; its attribute id makes the engine withhold it.
    private static CkTypeGraph BuildBackupType()
    {
        var plain = CkGraphTestBuilder.BuildTypeWithAccess("System-2.5.0/BlueprintBackup-1", [], [], [],
            ("BlueprintName", AttributeValueTypesDto.String, null, null));
        var id = new CkId<CkAttributeId>("System-2.5.0/BlueprintBackup.SnapshotJson");
        var snapshotJson = new CkTypeAttributeGraph(id,
            new CkTypeAttributeDto { CkAttributeId = id, AttributeName = "SnapshotJson" },
            new CkAttributeGraph(id, new CkAttributeDto
            {
                AttributeId = "BlueprintBackup.SnapshotJson", ValueType = AttributeValueTypesDto.String
            }));
        return new CkTypeGraph(
            ckTypeId: plain.CkTypeId,
            isAbstract: false,
            isFinal: false,
            isCollectionRoot: true,
            baseTypes: plain.BaseTypes,
            derivedFromCkTypeId: null,
            definingCollectionRootCkTypeId: null,
            derivedTypes: plain.DerivedTypes,
            definedAttributes: plain.DefinedAttributes,
            allAttributes: new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(plain.AllAttributes)
            {
                [id] = snapshotJson
            },
            indexes: plain.Indexes,
            associations: plain.Associations,
            description: string.Empty,
            enableChangeStreamPreAndPostImages: false,
            allMethods: plain.AllMethods);
    }

    [Fact]
    public void StoredTypeCheck_StoredRecordWithoutAType_DoesNotMatch()
    {
        var entity = new RtEntity { RtId = OctoObjectId.GenerateNewId(), CkTypeId = null! };

        StoredTypeCheck.IsStoredAs(entity, MockCkCacheService.Object, "tenant", new RtCkId<CkTypeId>("TestModule/Device"))
            .Should().BeFalse("an untyped record cannot be judged (fail closed)");
    }

    [Fact]
    public void StoredTypeCheck_NamedTypeTheCacheDoesNotKnow_DoesNotMatch()
    {
        var entity = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>("TestModule/Unknown")
        };

        StoredTypeCheck.IsStoredAs(entity, MockCkCacheService.Object, "tenant", new RtCkId<CkTypeId>("TestModule/Unknown"))
            .Should().BeFalse("a named type the cache does not resolve cannot be judged (fail closed)");
    }

    [Theory]
    [InlineData("TestModule/Device", true)]
    [InlineData("TestModule-1.0.0/Device", true)]
    [InlineData("TestModule-2.3.4-beta.1/Device", true)]
    [InlineData("TestModule2/Device", false)]
    [InlineData("TestModule.Evil-1.0.0/Device", false)]
    [InlineData("Evil.TestModule-1.0.0/Device", false)]
    [InlineData("TestModule-1.0.0/Device2", false)]
    public void StoredTypeCheck_VersionedOrLookAlikeStoredId_MatchesOnlyTheSameModelAndType(string storedTypeId,
        bool matches)
    {
        // Tyr (round 2): a model version on the stored id never decides the match, and a model name is read the way
        // the engine parses a model id (CkModelId: the name ends at the first '-'), so no look-alike model collapses
        // onto the named one.
        var entity = new RtEntity { RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>(storedTypeId) };

        StoredTypeCheck.IsLiveAndExactly(entity, new RtCkId<CkTypeId>("TestModule/Device")).Should().Be(matches);
    }

    private void GivenNothingStored() =>
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync((RtEntity?)null);

    // ── The stored client secret value is withheld, the metadata stays ─────────────

    private static CkRecordGraph BuildSecretRecord()
    {
        var withType = CkGraphTestBuilder.BuildRecordWithAccess(SecretRecordId,
            ("Type", AttributeValueTypesDto.String, null, null),
            ("Description", AttributeValueTypesDto.String, null, null));
        var valueId = new CkId<CkAttributeId>("System.Identity-3.10.0/Value");
        var value = new CkTypeAttributeGraph(valueId,
            new CkTypeAttributeDto { CkAttributeId = valueId, AttributeName = "Value" },
            new CkAttributeGraph(valueId, new CkAttributeDto { AttributeId = "Value", ValueType = AttributeValueTypesDto.String }));
        var all = new Dictionary<CkId<CkAttributeId>, CkTypeAttributeGraph>(withType.AllAttributes) { [valueId] = value };
        return new CkRecordGraph(SecretRecordId, false, true, withType.BaseRecords, null, withType.DerivedRecords,
            withType.DefinedAttributes, all, string.Empty);
    }

    private RtEntity GivenStoredClient()
    {
        var client = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = new RtCkId<CkTypeId>("System.Identity/Client"),
            RtVersion = 2
        };
        client.SetAttributeValue("ClientId", AttributeValueTypesDto.String, "withheld-client");
        client.SetAttributeValue("ClientSecrets", AttributeValueTypesDto.RecordArray, new List<object>
        {
            NewRecord(SecretRecordId, ("Value", DummySecretHash), ("Type", "SharedSecret"), ("Description", "d"))
        });
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync(client);
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync(new ResultSet<RtEntity>([client], 1, null, null));
        return client;
    }

    [Fact]
    public async Task GetEntityById_Client_ReturnsTheSecretMetadataButNotTheStoredValue()
    {
        var client = GivenStoredClient();

        var result = await RuntimeEntityCrudTools.GetEntityById(MockServer.Object, ClientFullId, client.RtId.ToString());

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var secrets = ((IEnumerable<object>)result.Entity!.Attributes!.Single(a => a.AttributeName == "clientSecrets").Value!)
            .Cast<RtRecordDto>().ToList();
        secrets.Should().HaveCount(1);
        secrets[0].Attributes!.Select(a => a.AttributeName).Should().BeEquivalentTo("type", "description");
        Json(result).Should().NotContain(DummySecretHash).And.Contain("SharedSecret");
    }

    [Fact]
    public async Task QueryEntities_Client_ReturnsNoStoredSecretValue()
    {
        GivenStoredClient();

        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, ClientFullId);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Entities.Should().HaveCount(1);
        Json(result).Should().NotContain(DummySecretHash);
    }

    [Theory]
    [InlineData("clientSecrets.value", FilterOperatorDto.Like)]
    [InlineData("clientSecrets.value", FilterOperatorDto.IsNotNull)]
    [InlineData("ClientSecrets[0].Value", FilterOperatorDto.Equals)]
    [InlineData("clientSecrets", FilterOperatorDto.IsNotNull)]
    public async Task QueryEntities_FilterOnTheStoredSecretValue_IsRefused(string path, FilterOperatorDto op)
    {
        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, ClientFullId,
            Filter(path, op, DummySecretHash));

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().StartWith(AttributeAccessGuard.NotQueryableCode).And.NotContain(DummySecretHash);
        VerifyNoSessionOpened();
    }

    [Fact]
    public async Task QueryEntities_FilterOnTheSecretType_IsAllowed()
    {
        GivenStoredClient();

        var result = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, ClientFullId,
            Filter("clientSecrets.type", FilterOperatorDto.Equals, "SharedSecret"));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
    }

    [Theory]
    [InlineData("clientSecrets.value", true)]
    [InlineData("ClientSecrets[1].Value", true)]
    [InlineData("clientSecrets", true)]
    [InlineData("value", false)]
    [InlineData("configuration.value", false)]
    [InlineData("clientSecrets.type", false)]
    public void FindHiddenUsage_UnknownType_MatchesTheWithheldValueAsContainerAndMember(string path, bool refused)
    {
        var message = AttributeAccessGuard.FindHiddenUsage(MockCkCacheService.Object, "tenant", null,
            [(path, "filter")]);

        (message != null).Should().Be(refused);
    }
}
