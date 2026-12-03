using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     The generic entity tools never write the System.Ai types that steer AI quotas and agent behaviour
///     (<c>AiAgentConfig</c>, <c>AiQuotaLimit</c>, and types derived from them). Their writeAccess admits Interactive, and
///     the generic tools pass the caller's principal kind, so without this refusal an LLM host acting with a person's
///     token would get a new route to raise a quota or change agent configuration. Create, update and delete are
///     refused before a session is opened, and nothing is written; an update through a base type is refused by the
///     actual type of the stored entity.
/// </summary>
public class AiConfigurationGenericWriteRefusalTests : TestBase
{
    private const string Code = AiConfigurationWriteRefusal.Code;
    private const string BaseFullId = "System-2.0.0/Entity-1";

    public static TheoryData<string, string> ProtectedTypes => new()
    {
        { "System.Ai-4.16.0/AiQuotaLimit-1", "System.Ai/AiQuotaLimit" },
        { "System.Ai-4.16.0/AiAgentConfig-1", "System.Ai/AiAgentConfig" }
    };

    private static AttributeUpdateItem Item(string path, string json) =>
        new() { AttributePath = path, Value = JsonDocument.Parse(json).RootElement.Clone() };

    // AB#10492: the base type lists the stored type as derived, as the real CK graph does; the generic tools find a
    // stored entity under a named type only when it is that type or derived from it.
    private void GivenBaseTypeOf(string derivedFullId) => GivenType(BaseFullId, [], [derivedFullId]);

    private void GivenType(string fullId, params string[] baseTypeIds) => GivenType(fullId, baseTypeIds, []);

    private void GivenType(string fullId, string[] baseTypeIds, string[] derivedTypeIds)
    {
        var type = CkGraphTestBuilder.BuildTypeWithAccess(fullId, [], baseTypeIds, derivedTypeIds,
            ("Limit", AttributeValueTypesDto.Int, null, null));
        CkGraphTestBuilder.SetupTryGetRtCkType(MockCkCacheService, type);
        MockCkCacheService
            .Setup(c => c.GetRtCkType(It.IsAny<string>(), It.IsAny<RtCkId<CkTypeId>>()))
            .Returns(type);
    }

    private RtEntity GivenStoredEntity(string runtimeTypeId)
    {
        var entity = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = new RtCkId<CkTypeId>(runtimeTypeId),
            RtVersion = 1
        };
        entity.SetAttributeValue("Limit", AttributeValueTypesDto.Int, 10);
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync(entity);
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync(new ResultSet<RtEntity>([entity], 1, null, null));
        return entity;
    }

    private void VerifyNothingWritten()
    {
        MockTenantRepository.Verify(r => r.InsertOneRtEntityAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<RtEntity>()), Times.Never);
        MockTenantRepository.Verify(r => r.UpdateOneRtEntityByIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(), It.IsAny<RtEntity>()), Times.Never);
        MockTenantRepository.Verify(r => r.ApplyChangesAsync(It.IsAny<IOctoSession>(),
            It.IsAny<IReadOnlyList<IEntityUpdateInfo<RtEntity>>>(), It.IsAny<OperationResult>()), Times.Never);
        MockTenantRepository.Verify(r => r.DeleteOneRtEntityByRtIdAsync(It.IsAny<IOctoSession>(),
            It.IsAny<RtCkId<CkTypeId>>(), It.IsAny<OctoObjectId>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    private void VerifyNoSessionOpened() =>
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()), Times.Never);

    [Theory]
    [MemberData(nameof(ProtectedTypes))]
    public async Task CreateEntity_AiConfigurationType_IsRefused(string fullId, string runtimeId)
    {
        GivenType(fullId);

        var result = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, fullId, [Item("Limit", "1000000")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(Code);
        result.ErrorParameters!["ckTypeId"].Should().Be(runtimeId);
        VerifyNothingWritten();
        VerifyNoSessionOpened();
    }

    [Theory]
    [MemberData(nameof(ProtectedTypes))]
    public async Task UpdateEntity_AiConfigurationType_IsRefusedBeforeASessionIsOpened(string fullId, string runtimeId)
    {
        GivenType(fullId);
        var stored = GivenStoredEntity(runtimeId);

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, stored.RtId.ToString(), fullId,
            [Item("Limit", "1000000")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(Code);
        result.ErrorParameters!["ckTypeId"].Should().Be(runtimeId);
        stored.GetAttributeValueOrDefault("Limit").Should().Be(10);
        VerifyNothingWritten();
        VerifyNoSessionOpened();
    }

    [Theory]
    [MemberData(nameof(ProtectedTypes))]
    public async Task DeleteEntity_AiConfigurationType_IsRefused(string fullId, string runtimeId)
    {
        GivenType(fullId);
        var stored = GivenStoredEntity(runtimeId);

        var result = await RuntimeEntityCrudTools.DeleteEntity(MockServer.Object, fullId, stored.RtId.ToString());

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(Code);
        VerifyNothingWritten();
        VerifyNoSessionOpened();
    }

    [Theory]
    [MemberData(nameof(ProtectedTypes))]
    public async Task CreateEntityWithSecrets_AiConfigurationType_IsRefused(string fullId, string runtimeId)
    {
        GivenType(fullId);

        var result = await RuntimeEntityCrudTools.CreateEntityWithSecrets(MockServer.Object, fullId,
            [Item("Limit", "1000000")], [Item("Limit", "1000000")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(Code);
        result.ErrorParameters!["ckTypeId"].Should().Be(runtimeId);
        VerifyNothingWritten();
        VerifyNoSessionOpened();
    }

    [Theory]
    [MemberData(nameof(ProtectedTypes))]
    public async Task SetEntitySecrets_AiConfigurationType_IsRefused(string fullId, string runtimeId)
    {
        GivenType(fullId);
        var stored = GivenStoredEntity(runtimeId);

        var result = await RuntimeEntityCrudTools.SetEntitySecrets(MockServer.Object, stored.RtId.ToString(), fullId,
            [Item("Limit", "1000000")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(Code);
        VerifyNothingWritten();
        VerifyNoSessionOpened();
    }

    [Theory]
    [InlineData("System.Ai-4.16.0/AiQuotaLimit-1")]
    [InlineData("System.Ai-4.16.0/AiAgentConfig-1")]
    public async Task CreateEntity_TypeDerivedFromAnAiConfigurationType_IsRefused(string baseFullId)
    {
        const string derivedFullId = "Custom-1.0.0/SpecialQuota-1";
        GivenType(derivedFullId, baseFullId);

        var result = await RuntimeEntityCrudTools.CreateEntity(MockServer.Object, derivedFullId,
            [Item("Limit", "1000000")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(Code);
        result.ErrorParameters!["ckTypeId"].Should().Be("Custom/SpecialQuota");
        VerifyNothingWritten();
    }

    [Fact]
    public async Task DeleteEntity_ThroughABaseTypeOnAStoredAgentConfig_IsRefusedByTheActualType()
    {
        GivenBaseTypeOf("System.Ai-4.16.0/AiAgentConfig-1");
        var stored = GivenStoredEntity("System.Ai/AiAgentConfig");

        var result = await RuntimeEntityCrudTools.DeleteEntity(MockServer.Object, BaseFullId, stored.RtId.ToString());

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(Code);
        VerifyNothingWritten();
    }

    [Fact]
    public async Task UpdateEntity_ThroughABaseTypeOnAStoredQuotaLimit_IsRefusedByTheActualType()
    {
        GivenBaseTypeOf("System.Ai-4.16.0/AiQuotaLimit-1");
        var stored = GivenStoredEntity("System.Ai/AiQuotaLimit");

        var result = await RuntimeEntityCrudTools.UpdateEntity(MockServer.Object, stored.RtId.ToString(), BaseFullId,
            [Item("Limit", "1000000")]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(Code);
        VerifyNothingWritten();
    }
}
