using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     Abuse case 7 (MCP part) of the default writer rule: a role-less client (or one with an unrelated role) that calls
///     <c>create_entity</c>, <c>update_entity</c> or <c>delete_entity</c> on a configuration type no data policy and no
///     <c>writeAccess</c> governs reaches the engine only with its own security context - not a system session, its
///     roles as they are - so the engine's default writer rule judges it; the engine's refusal (message 178) comes back
///     as a failed tool call and nothing is committed. A broad writer (DataModelManagement) on a deploy-deciding
///     communication type is refused by the engine's per-type writer set instead (message 179). The engine side of both
///     rules is tested in the engine (<c>DefaultWriteRepositoryTests</c>, <c>DefaultWriteTypeWriterSetRepositoryTests</c>).
/// </summary>
public class DefaultWriterRoleLessWriteTests : TestBase
{
    private const string AdapterFullId = "System.Communication-3.0.0/Adapter-1";
    private const string AdapterRtId = "System.Communication/Adapter";
    private const string EngineRefusal =
        "Operation result contains errors.\n178: Write refused: the create of entity 'new' of type " +
        "'System.Communication/Adapter' needs a role that may write it.";

    private static AttributeUpdateItem Item(string path, string json) =>
        new() { AttributePath = path, Value = JsonDocument.Parse(json).RootElement.Clone() };

    public DefaultWriterRoleLessWriteTests()
    {
        var type = CkGraphTestBuilder.BuildTypeWithAccess(AdapterFullId, [], [], [],
            ("Name", AttributeValueTypesDto.String, null, null));
        CkGraphTestBuilder.SetupTryGetRtCkType(MockCkCacheService, type);
        MockCkCacheService
            .Setup(c => c.GetRtCkType(It.IsAny<string>(), It.IsAny<RtCkId<CkTypeId>>()))
            .Returns(type);

        MockTenantRepository.Setup(r => r.CreateTransientRtEntityAsync(It.IsAny<CkId<CkTypeId>>()))
            .ReturnsAsync(() => new RtEntity
            {
                RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>(AdapterRtId)
            });

        // The engine refuses every write of this caller (what the default writer rule answers in Enforce).
        var refusal = new InvalidOperationException(EngineRefusal);
        MockTenantRepository.Setup(r => r.InsertOneRtEntityAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntity>())).ThrowsAsync(refusal);
        MockTenantRepository.Setup(r => r.UpdateOneRtEntityByIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(), It.IsAny<RtEntity>())).ThrowsAsync(refusal);
        MockTenantRepository.Setup(r => r.ApplyChangesAsync(It.IsAny<IOctoSession>(),
            It.IsAny<IReadOnlyList<IEntityUpdateInfo<RtEntity>>>(), It.IsAny<OperationResult>())).ThrowsAsync(refusal);
        MockTenantRepository.Setup(r => r.DeleteOneRtEntityByRtIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(), It.IsAny<DeleteOptions>())).ThrowsAsync(refusal);
    }

    private RtEntity GivenStoredAdapter()
    {
        var entity = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = new RtCkId<CkTypeId>(AdapterRtId),
            RtVersion = 1
        };
        entity.SetAttributeValue("Name", AttributeValueTypesDto.String, "edge-adapter");
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync(entity);
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync(new ResultSet<RtEntity>([entity], 1, null, null));
        return entity;
    }

    private void VerifyCallerContextWithItsOwnRoles(params string[] roles)
    {
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.Is<RtSecurityContext>(c =>
            !c.IsSystem && c.SubjectId == "role-less-client" && c.Roles.Count == roles.Length &&
            roles.All(r => c.Roles.Contains(r)) &&
            // No write channel and the caller's own kind: a channel or another kind could admit the write through a
            // writeAccess block, past the default writer rule.
            c.WriteChannel == null && c.PrincipalKind == RtPrincipalKind.Client)), Times.AtLeastOnce);
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.Is<RtSecurityContext>(c => c.IsSystem)),
            Times.Never);
        MockSession.Verify(s => s.CommitTransactionAsync(), Times.Never);
    }

    public static TheoryData<string[]> Callers => new() { Array.Empty<string>(), new[] { "FileViewer", "Reader" } };

    /// <summary>
    ///     The engine's refusal of a broad writer (DataModelManagement) on a deploy-deciding communication type: the
    ///     per-type writer set (message 179) needs CommunicationManagement or TenantManagement.
    /// </summary>
    private void GivenTheTypeWriterSetRefusal()
    {
        var refusal = new InvalidOperationException(
            "Operation result contains errors.\n179: Write refused: the update of entity 'x' of type " +
            "'System.Communication/Adapter' needs one of the roles [CommunicationManagement, TenantManagement].");
        MockTenantRepository.Setup(r => r.InsertOneRtEntityAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntity>())).ThrowsAsync(refusal);
        MockTenantRepository.Setup(r => r.UpdateOneRtEntityByIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(), It.IsAny<RtEntity>())).ThrowsAsync(refusal);
        MockTenantRepository.Setup(r => r.DeleteOneRtEntityByRtIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(), It.IsAny<DeleteOptions>())).ThrowsAsync(refusal);
    }

    // A broad writer (DataModelManagement) reaches the engine with its own roles; the engine's per-type writer set of
    // the deploy-deciding communication types refuses it (179) and the refusal comes back, nothing is committed.
    [Fact]
    public async Task BroadWriter_OnAnAdapter_ReachesTheEngineAsTheCaller_AndTheTypeWriterSetRefusalIsReturned()
    {
        GivenServicePrincipalCaller("role-less-client", DefaultTestTenantId, "DataModelManagement");
        GivenTheTypeWriterSetRefusal();
        var stored = GivenStoredAdapter();

        var create = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, AdapterFullId,
            [Item("Name", "\"rogue-adapter\"")]);
        var update = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, stored.RtId.ToString(),
            AdapterFullId, [Item("Name", "\"rerouted\"")]);
        var delete = await RuntimeEntityCrudTools.DeleteEntity(MockServer.Object, AdapterFullId,
            stored.RtId.ToString());

        create.IsSuccess.Should().BeFalse();
        create.ErrorMessage.Should().Contain("179");
        update.IsSuccess.Should().BeFalse();
        update.ErrorMessage.Should().Contain("179");
        delete.IsSuccess.Should().BeFalse();
        delete.ErrorMessage.Should().Contain("179");
        VerifyCallerContextWithItsOwnRoles("DataModelManagement");
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task CreateEntity_ReachesTheEngineAsTheCaller_AndTheRefusalIsReturned(string[] roles)
    {
        GivenServicePrincipalCaller("role-less-client", DefaultTestTenantId, roles);

        var result = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, AdapterFullId,
            [Item("Name", "\"rogue-adapter\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("178");
        result.RtId.Should().BeNull();
        VerifyCallerContextWithItsOwnRoles(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task UpdateEntity_ReachesTheEngineAsTheCaller_AndTheRefusalIsReturned(string[] roles)
    {
        GivenServicePrincipalCaller("role-less-client", DefaultTestTenantId, roles);
        var stored = GivenStoredAdapter();

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, stored.RtId.ToString(),
            AdapterFullId, [Item("Name", "\"rerouted\"")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("178");
        VerifyCallerContextWithItsOwnRoles(roles);
    }

    [Theory]
    [MemberData(nameof(Callers))]
    public async Task DeleteEntity_ReachesTheEngineAsTheCaller_AndTheRefusalIsReturned(string[] roles)
    {
        GivenServicePrincipalCaller("role-less-client", DefaultTestTenantId, roles);
        var stored = GivenStoredAdapter();

        var result = await RuntimeEntityCrudTools.DeleteEntity(MockServer.Object, AdapterFullId,
            stored.RtId.ToString());

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("178");
        VerifyCallerContextWithItsOwnRoles(roles);
    }
}
