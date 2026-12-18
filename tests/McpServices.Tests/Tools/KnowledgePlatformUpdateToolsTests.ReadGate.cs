using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.ContentGuard;
using Meshmakers.Octo.Backend.McpServices.Options;
using Meshmakers.Octo.Backend.McpServices.Services.Knowledge;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Configuration;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#11293 (Feature AB#11219): the AI service's platform pass calls <c>knowledge_adopt_platform_updates</c> with the
///     trusted pair (the system tenant's <c>octo-ai-adapter</c> service token), a client without any role in the tenant.
///     The fake engine of this class answers like the default reader rule in Enforce: a session of a caller without the
///     reader role reads no knowledge row, a system session reads everything. Invariant: only that tool, called by exactly
///     that pair, reads beyond the caller's roles; it writes only what it writes today, on the caller's session.
/// </summary>
public partial class KnowledgePlatformUpdateToolsTests
{
    private const string SystemTenant = "octosystem";
    private const string AiServiceClient = "octo-ai-adapter";
    private const string TenantReaderRole = "TenantReader";

    private readonly List<RtSecurityContext> _writeContexts = [];
    private bool _enforce;

    /// <summary>What the fake engine lets the session's caller read (the default reader rule).</summary>
    private bool Readable(IOctoSession session)
    {
        if (!_enforce)
        {
            return true;
        }

        var context = session.GetSecurityContext();
        return context.IsSystem || context.Roles.Contains(TenantReaderRole);
    }

    private void GivenEnforce() => _enforce = true;

    private void GivenTrustedPairOptions()
    {
        TestServiceProvider.RegisterService(Microsoft.Extensions.Options.Options.Create(
            new OctoSystemConfiguration { SystemTenantId = SystemTenant }));
        TestServiceProvider.RegisterService(Microsoft.Extensions.Options.Options.Create(new McpServiceOptions()));
    }

    /// <summary>The AI service's own service token of the system tenant (no roles), acting on the test tenant.</summary>
    private void GivenTheTrustedPair()
    {
        GivenTrustedPairOptions();
        GivenServicePrincipalCaller(AiServiceClient, SystemTenant);
    }

    /// <summary>Two unedited pages with a newer Blueprint version and one edited page (written as a person).</summary>
    private async Task<(RtEntity A, RtEntity B, RtEntity Edited)> SeedThreePagesAsync()
    {
        var a = SeedPage("page-a");
        SeedVersion(a, 2, "a v2");
        var b = SeedPage("page-b");
        SeedVersion(b, 2, "b v2");
        var edited = SeedPage("page-edited");
        await EditAsync("page-edited");
        SeedVersion(edited, 3, "edited v3");
        _writes.Clear();
        _writeContexts.Clear();
        return (a, b, edited);
    }

    [Fact]
    public async Task TrustedPair_InEnforce_AdoptsEveryUneditedPage_AsToday_AndNeverAnEditedOne()
    {
        var (a, b, edited) = await SeedThreePagesAsync();
        var editedVersion = Current(edited);
        GivenEnforce();
        GivenTheTrustedPair();

        var result = await AdoptAsync();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Adopted.Select(x => x.Slug).Should().BeEquivalentTo("page-a", "page-b");
        result.Available.Should().ContainSingle(x => x.Slug == "page-edited");
        Current(a).Should().Be(2);
        Current(b).Should().Be(2);
        Current(edited).Should().Be(editedVersion, "an edited page is never switched");
    }

    [Fact]
    public async Task TrustedPair_WritesOnItsOwnSession_WithTheKnowledgeChannel_AndTheVersionItRead()
    {
        await SeedThreePagesAsync();
        GivenEnforce();
        GivenTheTrustedPair();

        var result = await AdoptAsync();

        result.Adopted.Should().HaveCount(2);
        _writeContexts.Should().HaveCount(2);
        _writeContexts.Should().OnlyContain(c => !c.IsSystem && c.ClientId == AiServiceClient &&
                                                 c.WriteChannel == KnowledgePages.WriteChannel && c.Roles.Count == 0,
            "the audit actor of every page write is the AI service client, never the system");
        _writes.Should().OnlyContain(w => w.ExpectedRtVersion != null,
            "the reads ran outside the write's transaction, so each write names the version it read");
    }

    [Fact]
    public async Task TrustedPair_APageChangedAfterTheScan_IsNotOverwritten()
    {
        var page = SeedPage("page-raced");
        SeedVersion(page, 2, "raced v2");
        GivenEnforce();
        GivenTheTrustedPair();
        // a writer that commits while the adopt runs: the content guard is the last step before the write
        TestServiceProvider.RegisterService<IContentGuard>(new RacingGuard(() => page.RtVersion++));

        var result = await AdoptAsync();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Adopted.Should().BeEmpty();
        result.Skipped.Should().ContainSingle(s => s.Slug == "page-raced" && s.Reason!.Contains("VersionConflict"));
        Current(page).Should().Be(1);
    }

    [Fact]
    public async Task WithoutTheExemption_TheTrustedPairWouldReadNothing_InEnforce()
    {
        // Mutation check of the exemption itself: the same token through the list tool (no exemption) sees nothing.
        await SeedThreePagesAsync();
        GivenEnforce();
        GivenTheTrustedPair();

        var list = await ListAsync();

        list.IsSuccess.Should().BeTrue(list.ErrorMessage);
        list.Updates.Should().BeEmpty();
    }

    [Fact]
    public async Task TrustedPair_EveryOtherReadTool_ReadsNothing_InEnforce()
    {
        var (a, _, _) = await SeedThreePagesAsync();
        GivenEnforce();
        GivenTheTrustedPair();

        var search = await KnowledgeTools.KnowledgeSearch(MockServer.Object);
        var get = await KnowledgeTools.KnowledgeGet(MockServer.Object, "page-a");
        var query = await RuntimeEntityCrudTools.QueryEntities(MockServer.Object, KnowledgePages.PageType);
        var byId = await RuntimeEntityCrudTools.GetEntityById(MockServer.Object, KnowledgePages.PageType,
            a.RtId.ToString());

        search.Pages.Should().BeEmpty();
        get.Page.Should().BeNull();
        query.Entities.Should().BeEmpty();
        byId.Entity.Should().BeNull();
        _writes.Should().BeEmpty();
    }

    [Fact]
    public async Task AClientNamedOctoAiAdapter_InAnotherTenant_IsRefusedForAForeignTenant_AsToday()
    {
        await SeedThreePagesAsync();
        GivenEnforce();
        GivenTrustedPairOptions();
        MockTenantResolution.Setup(t => t.ResolveTenantId(ForeignTenantId)).Returns(ForeignTenantId);
        GivenServicePrincipalCaller(AiServiceClient, DefaultTestTenantId);

        var result = await KnowledgePlatformUpdateTools.KnowledgeAdoptPlatformUpdates(MockServer.Object, RunRef,
            ForeignTenantId, Ct);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain("denied");
        _writes.Should().BeEmpty();
    }

    [Fact]
    public async Task AClientNamedOctoAiAdapter_OfTheTenantItself_GetsNoSystemRead()
    {
        var (a, _, _) = await SeedThreePagesAsync();
        GivenEnforce();
        GivenTrustedPairOptions();
        GivenServicePrincipalCaller(AiServiceClient, DefaultTestTenantId);

        var result = await AdoptAsync();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Adopted.Should().BeEmpty("a tenant's own octo-ai-adapter reads under its own roles: none");
        Current(a).Should().Be(1);
        _writes.Should().BeEmpty();
    }

    [Fact]
    public async Task ATenantUserWithKnowledgeCurator_RunsTheToolUnderItsOwnRules()
    {
        var (a, _, _) = await SeedThreePagesAsync();
        GivenEnforce();
        GivenTrustedPairOptions();
        GivenAuthenticatedCaller(roles: "KnowledgeCurator");

        var refused = await AdoptAsync();

        refused.Adopted.Should().BeEmpty("without a reader role the curator reads no page in Enforce");
        Current(a).Should().Be(1);

        GivenAuthenticatedCaller(roles: ["KnowledgeCurator", TenantReaderRole]);
        var adopted = await AdoptAsync();

        adopted.Adopted.Select(x => x.Slug).Should().BeEquivalentTo("page-a", "page-b");
        _writes.Should().OnlyContain(w => w.ExpectedRtVersion == null, "a person's adopt keeps today's write");
    }

    /// <summary>The real guard, after it ran the action once (a writer committing during the adopt).</summary>
    private sealed class RacingGuard(Action race) : IContentGuard
    {
        private readonly ContentGuard _inner = new(NullLogger<ContentGuard>.Instance);

        public Task<ContentGuardResult> CheckAsync(ContentGuardContext context,
            IReadOnlyCollection<ContentGuardField> fields, CancellationToken cancellationToken = default)
        {
            race();
            return _inner.CheckAsync(context, fields, cancellationToken);
        }
    }
}
