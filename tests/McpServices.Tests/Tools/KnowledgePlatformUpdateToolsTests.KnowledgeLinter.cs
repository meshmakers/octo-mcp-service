using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services.Knowledge;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.DataPermissions;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#11295 (Feature AB#11219): the service account <c>knowledge-linter</c> of System.Ai.Knowledge holds only the
///     role <c>KnowledgeLinter</c> and calls <c>knowledge_list_platform_updates</c> (lint) and
///     <c>knowledge_adopt_platform_updates</c> (nightly pipeline) on its own session. The fake engine of this file decides
///     reads with the engine's real default reader rule (<see cref="RtDefaultReadPolicy" /> in Enforce, with its default
///     per-type entries) the way <c>DataSecurityFilterFactory.IsAdmitted</c> applies it: a system session reads
///     everything; otherwise a role of the broad set or of the type's model roles, or a role of the per-type entry of
///     exactly the stored type. Invariant: knowledge-linter reads KnowledgePage and KnowledgePageVersion of its tenant
///     and no other type; readers of the two types before the change read them unchanged.
/// </summary>
public partial class KnowledgePlatformUpdateToolsTests
{
    private const string LinterClient = "knowledge-linter";
    private const string LinterRole = "KnowledgeLinter";

    private static readonly string[] OtherTypes =
        ["System.Ai/AgentHost", "System.Ai/SessionCommand", "EnergyCommunity/Sensor"];

    private RtDefaultReadPolicy? _engineReadRule;

    /// <summary>
    ///     The engine's admission of an open type (no replacement set applies to System.Ai or the domain type). True
    ///     while no engine rule is set, so the other tests of the class keep their own fake rule.
    /// </summary>
    private bool TypeReadable(IOctoSession session, RtCkId<CkTypeId>? type)
    {
        if (_engineReadRule == null)
        {
            return true;
        }

        var context = session.GetSecurityContext();
        if (context.IsSystem)
        {
            return true;
        }

        var typeId = type!.ToString();
        var model = typeId[..typeId.IndexOf('/')];
        return _engineReadRule.Admits([model], context.Roles) || _engineReadRule.AdmitsType(typeId, context.Roles);
    }

    private void GivenTheEngineReadRuleInEnforce(bool withPerTypeEntries = true) =>
        _engineReadRule = new RtDefaultReadPolicy(RtDefaultReadMode.Enforce, RtDefaultReadPolicy.DefaultRoles,
            RtDefaultReadPolicy.DefaultRolesByModel, RtDefaultReadPolicy.DefaultReplacementRolesByModel,
            withPerTypeEntries ? RtDefaultReadPolicy.DefaultRolesByType : null);

    private void GivenTheLinter(params string[] roles) =>
        GivenServicePrincipalCaller(LinterClient, DefaultTestTenantId, roles.Length > 0 ? roles : [LinterRole]);

    private Dictionary<string, RtEntity> SeedOtherTypes() => OtherTypes.ToDictionary(t => t, t =>
    {
        var entity = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>(t), RtWellKnownName = "other"
        };
        _entities[entity.RtId] = entity;
        return entity;
    });

    [Fact]
    public async Task Linter_InEnforce_ListsTheUpdatesOfEveryPage()
    {
        await SeedThreePagesAsync();
        GivenTheEngineReadRuleInEnforce();
        GivenTheLinter();

        var list = await ListAsync();

        list.IsSuccess.Should().BeTrue(list.ErrorMessage);
        list.Updates.Select(u => u.Slug).Should().BeEquivalentTo("page-a", "page-b", "page-edited");
    }

    [Fact]
    public async Task Linter_InEnforce_AdoptsEveryUneditedPage_AndNeverAnEditedOne()
    {
        var (a, b, edited) = await SeedThreePagesAsync();
        var editedVersion = Current(edited);
        GivenTheEngineReadRuleInEnforce();
        GivenTheLinter();

        var result = await AdoptAsync();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Adopted.Select(x => x.Slug).Should().BeEquivalentTo("page-a", "page-b");
        result.Available.Should().ContainSingle(x => x.Slug == "page-edited");
        Current(a).Should().Be(2);
        Current(b).Should().Be(2);
        Current(edited).Should().Be(editedVersion);
        _writeContexts.Should().OnlyContain(c => !c.IsSystem && c.ClientId == LinterClient,
            "the linter reads and writes on its own session, no system session");
    }

    [Theory]
    [InlineData("System.Ai/AgentHost")]
    [InlineData("System.Ai/SessionCommand")]
    [InlineData("EnergyCommunity/Sensor")]
    public async Task Linter_InEnforce_ReadsNoRowOfAnotherType(string type)
    {
        var others = SeedOtherTypes();
        GivenTheEngineReadRuleInEnforce();
        GivenTheLinter();

        var query = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, type);
        var byId = await RuntimeEntityCrudTools.GetEntityById(MockServer.Object, type, others[type].RtId.ToString());

        query.Entities.Should().BeEmpty();
        byId.Entity.Should().BeNull();
    }

    [Fact]
    public async Task TheOtherTypes_AreReadable_ForATenantReader_SoTheRefusalIsTheRule()
    {
        // Positive control of the theory above: the rows exist and the tool returns them to a reader.
        var others = SeedOtherTypes();
        GivenTheEngineReadRuleInEnforce();
        GivenTheLinter("TenantReader");

        foreach (var type in OtherTypes)
        {
            var query = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, type);
            query.Entities.Should().ContainSingle(e => e.RtId == others[type].RtId, type);
        }
    }

    [Fact]
    public async Task WithoutThePerTypeEntries_TheLinterReadsNoPage()
    {
        // Mutation check: the per-type entry is what admits the linter, nothing else in the rule.
        var (a, _, _) = await SeedThreePagesAsync();
        GivenTheEngineReadRuleInEnforce(withPerTypeEntries: false);
        GivenTheLinter();

        var list = await ListAsync();
        var adopt = await AdoptAsync();

        list.Updates.Should().BeEmpty();
        adopt.Adopted.Should().BeEmpty();
        Current(a).Should().Be(1);
        _writes.Should().BeEmpty();
    }

    [Fact]
    public async Task TheLinterClient_WithoutTheRole_ReadsNoPage()
    {
        // The admission is the role, never the client name.
        await SeedThreePagesAsync();
        GivenTheEngineReadRuleInEnforce();
        GivenTheLinter("StreamDataReader");

        var list = await ListAsync();

        list.Updates.Should().BeEmpty();
    }

    [Theory]
    [InlineData("TenantReader")]
    [InlineData("TenantManagement")]
    [InlineData("Development")]
    public async Task AReaderOfThePagesBeforeTheChange_ReadsThemUnchanged(string role)
    {
        await SeedThreePagesAsync();
        GivenTheEngineReadRuleInEnforce();
        GivenAuthenticatedCaller(roles: role);

        var list = await ListAsync();

        list.IsSuccess.Should().BeTrue(list.ErrorMessage);
        list.Updates.Select(u => u.Slug).Should().BeEquivalentTo("page-a", "page-b", "page-edited");
    }

    [Fact]
    public void KnowledgePageEntries_AreTheOnlyPerTypeEntries_OfTheEngineDefault()
    {
        // The engine default the clusters run with: exactly the two knowledge types, exactly the one role.
        RtDefaultReadPolicy.DefaultRolesByType.Should().BeEquivalentTo(new Dictionary<string, string[]>
        {
            [KnowledgePages.PageType] = [LinterRole],
            ["System.Ai/KnowledgePageVersion"] = [LinterRole]
        });
    }
}
