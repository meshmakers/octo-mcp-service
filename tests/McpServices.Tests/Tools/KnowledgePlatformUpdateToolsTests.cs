using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.ContentGuard;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services.Knowledge;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#8780: platform updates of Blueprint knowledge pages. Fixtures of the story: unedited (switched), edited (kept,
///     PlatformUpdateAvailable), deleted (nothing), link change (LinksTo follows the declared links), already current
///     (nothing, idempotent); plus adopt by restore, dismiss, the run reference and the Verified rule of AB#8565. The
///     repository is in memory and behaves like the engine for what the tools use; a blueprint update is simulated by
///     inserting seeded version entities (author <c>blueprint:…</c>, <c>rtBlueprintSource</c> stamp) the way the engine
///     inserts them (AB#8778: new versions arrive, the page is not refreshed).
/// </summary>
public partial class KnowledgePlatformUpdateToolsTests : TestBase
{
    private const string RunRef = "knowledge-platform-updates/2026-11-12T02:15:00Z";

    private readonly Dictionary<OctoObjectId, RtEntity> _entities = new();
    private readonly List<(RtEntityId Origin, RtEntityId Target, string Role)> _associations = [];
    private readonly List<IEntityUpdateInfo<RtEntity>> _writes = [];
    private DateTime _clock = new(2026, 11, 1, 0, 0, 0, DateTimeKind.Utc);
    private bool _modelHasPlatformUpdates = true;
    private bool _modelRecordsBase = true;

    public KnowledgePlatformUpdateToolsTests()
    {
        TestServiceProvider.RegisterService<IContentGuard>(new ContentGuard(NullLogger<ContentGuard>.Instance));
        // AB#9114: like the engine's OctoSession, every session carries exactly one transaction. A shared mock session
        // that accepts any number of StartTransaction calls hid that the adopt run reused one session for all pages.
        MockSecureSessionFactory
            .Setup(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()))
            .ReturnsAsync((RtSecurityContext context) => OneTransactionSession(context));
        MockCkCacheService.Setup(c => c.GetCkTypes(It.IsAny<string>())).Returns([]);
        MockCkCacheService
            .Setup(c => c.TryGetRtCkType(It.IsAny<string>(), It.IsAny<RtCkId<CkTypeId>>(), out It.Ref<CkTypeGraph?>.IsAny))
            .Returns(new TryGetType((string _, RtCkId<CkTypeId> _, out CkTypeGraph? graph) =>
            {
                // One graph for page and version type: 4.11.0 adds KnowledgePageVersion.BaseVersion (AB#8780 reopen).
                graph = !_modelHasPlatformUpdates
                    ? CkGraphTestBuilder.BuildType("System.Ai-4.9.0/KnowledgePage-1")
                    : _modelRecordsBase
                        ? CkGraphTestBuilder.BuildType("System.Ai-4.11.0/KnowledgePage-1",
                            ("DismissedBlueprintVersion", AttributeValueTypesDto.Int, null),
                            ("BaseVersion", AttributeValueTypesDto.Int, null))
                        : CkGraphTestBuilder.BuildType("System.Ai-4.10.0/KnowledgePage-1",
                            ("DismissedBlueprintVersion", AttributeValueTypesDto.Int, null));
                return true;
            }));
        MockTenantRepository
            .Setup(r => r.GetRtEntitiesByTypeAsync(It.IsAny<IOctoSession>(), It.IsAny<RtCkId<CkTypeId>>(),
                It.IsAny<RtEntityQueryOptions>(), It.IsAny<int?>(), It.IsAny<int?>()))
            .ReturnsAsync((IOctoSession session, RtCkId<CkTypeId> type, RtEntityQueryOptions options, int? skip, int? take) =>
            {
                // Like the engine: field filters (StartsWith, In), then skip / take over a stable order.
                _queries++;
                var items = _entities.Values.Where(e => Equals(e.CkTypeId, type) && Readable(session) &&
                                                         TypeReadable(session, type))
                    .Where(e => (options.FieldFilters ?? []).All(f => Matches(e, f)))
                    .OrderBy(e => e.RtId.ToString(), StringComparer.Ordinal)
                    .ToList();
                var total = items.Count;
                var window = items.Skip(skip ?? 0).Take(take ?? int.MaxValue).ToList();
                return new ResultSet<RtEntity>(window, total, null, null);
            });
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync((IOctoSession session, RtEntityId id) =>
                _entities.TryGetValue(id.RtId, out var e) && Equals(e.CkTypeId, id.CkTypeId) && Readable(session) &&
                TypeReadable(session, id.CkTypeId)
                    ? e
                    : null);
        MockTenantRepository
            .Setup(r => r.GetRtAssociationsAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>(),
                It.IsAny<RtAssociationExtendedQueryOptions>()))
            .ReturnsAsync((IOctoSession session, RtEntityId origin, RtAssociationExtendedQueryOptions o) =>
            {
                var items = _associations.Where(a => Readable(session) && TypeReadable(session, a.Origin.CkTypeId) &&
                                                     TypeReadable(session, a.Target.CkTypeId) &&
                                                     a.Origin.RtId == origin.RtId &&
                                                     a.Role == o.RoleId!.ToString())
                    .Select(a => new RtAssociation { OriginRtId = a.Origin.RtId, TargetRtId = a.Target.RtId }).ToList();
                return new ResultSet<RtAssociation>(items, items.Count, null, null);
            });
        MockTenantRepository
            .Setup(r => r.ApplyChangesAsync(It.IsAny<IOctoSession>(), It.IsAny<IReadOnlyList<IEntityUpdateInfo<RtEntity>>>(),
                It.IsAny<IReadOnlyList<AssociationUpdateInfo>>(), It.IsAny<OperationResult>()))
            .Returns((IOctoSession session, IReadOnlyList<IEntityUpdateInfo<RtEntity>> updates,
                IReadOnlyList<AssociationUpdateInfo> associations, OperationResult _) =>
            {
                _writes.AddRange(updates);
                _writeContexts.Add(session.GetSecurityContext());
                foreach (var update in updates)
                {
                    var entity = update.RtEntity!;
                    // Like the engine (AB#7769): an expected RtVersion that no longer matches writes nothing.
                    if (update.ExpectedRtVersion is { } expected && _entities.TryGetValue(entity.RtId, out var current) &&
                        current.RtVersion != expected)
                    {
                        throw new RtVersionConflictException(new RtEntityId(entity.CkTypeId!, entity.RtId), expected);
                    }

                    if (update.ModOption == EntityModOptions.Insert || !_entities.TryGetValue(entity.RtId, out var stored))
                    {
                        entity.RtCreationDateTime ??= Tick();
                        _entities[entity.RtId] = entity;
                        continue;
                    }

                    foreach (var attribute in entity.Attributes)
                    {
                        stored.SetAttributeRawValue(attribute.Key, attribute.Value);
                    }

                    stored.RtVersion++;
                }

                foreach (var a in associations)
                {
                    if (a.ModOption == AssociationModOptionsDto.Delete)
                    {
                        _associations.RemoveAll(x => x.Origin.RtId == a.Origin.RtId && x.Target.RtId == a.Target.RtId &&
                                                     x.Role == a.RoleId.ToString());
                    }
                    else
                    {
                        _associations.Add((a.Origin, a.Target, a.RoleId.ToString()));
                    }
                }

                return Task.CompletedTask;
            });
    }

    private int _queries;
    private int _transactionsStarted;
    private readonly List<Mock<IOctoSession>> _sessions = [];

    private int _sessionsOpened;
    private int? _failSessionNumber;

    private IOctoSession OneTransactionSession(RtSecurityContext context)
    {
        if (++_sessionsOpened == _failSessionNumber)
        {
            throw new InvalidOperationException("database unreachable");
        }

        var started = false;
        var session = new Mock<IOctoSession>();
        // AB#11293: the session carries the context it was opened with, as the engine's sessions do
        session.As<IOctoSecureSession>().Setup(x => x.SecurityContext).Returns(context);
        _sessions.Add(session);
        session.Setup(x => x.StartTransaction()).Callback(() =>
        {
            if (started)
            {
                throw new InvalidOperationException("Session already started.");
            }

            started = true;
            _transactionsStarted++;
        });
        return session.Object;
    }

    private static bool Matches(RtEntity e, FieldFilter f)
    {
        var value = f.AttributePath == "rtWellKnownName" ? e.RtWellKnownName : e.GetAttributeStringValueOrDefault(f.AttributePath);
        return f.Operator switch
        {
            FieldFilterOperator.StartsWith => value != null && value.StartsWith((string)f.ComparisonValue!, StringComparison.Ordinal),
            FieldFilterOperator.In => value != null && ((IEnumerable<object>)f.ComparisonValue!).Select(x => x.ToString()).Contains(value),
            FieldFilterOperator.Equals => value == f.ComparisonValue?.ToString(),
            _ => true
        };
    }

    private delegate bool TryGetType(string tenantId, RtCkId<CkTypeId> ckTypeId, out CkTypeGraph? graph);

    private CancellationToken Ct => TestContext.Current.CancellationToken;

    private DateTime Tick() => _clock = _clock.AddMinutes(1);

    // ---- fixtures ----

    private static string Blueprint(int n) => $"System.Ai.Builder-1.{n}.0";

    private static KnowledgeContent Content(string title, int status = KnowledgePages.StatusVerified) =>
        new(title, 4, $"Summary of {title}.", [new KnowledgeSectionDto { Heading = "Steps", SectionContent = $"Text of {title}." }],
            [], [], status);

    /// <summary>A version as a blueprint seeds it (or, with <paramref name="blueprint" /> false, as the tenant wrote it).</summary>
    private RtEntity SeedVersion(RtEntity page, int number, string title, bool blueprint = true,
        int status = KnowledgePages.StatusVerified, string[]? declaredLinks = null, bool stamped = true)
    {
        var slug = page.RtWellKnownName!;
        var version = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(),
            CkTypeId = KnowledgePages.VersionTypeId,
            RtWellKnownName = KnowledgePages.VersionName(slug, number),
            RtCreationDateTime = Tick()
        };
        KnowledgePages.SetContent(version, Content(title, status));
        version.SetAttributeValue("VersionNumber", AttributeValueTypesDto.Int, number);
        version.SetAttributeValue("Author", AttributeValueTypesDto.String, blueprint ? "blueprint:" + Blueprint(number) : "user:alice");
        version.SetAttributeValue("AuthoredAt", AttributeValueTypesDto.DateTime, _clock.AddDays(-3));
        if (blueprint && stamped)
        {
            version.SetAttributeValue("RtBlueprintSource", AttributeValueTypesDto.String, Blueprint(number));
        }

        if (declaredLinks != null)
        {
            version.SetAttributeValue("DeclaredLinks", AttributeValueTypesDto.StringArray, declaredLinks.ToList());
        }

        _entities[version.RtId] = version;
        _associations.Add((new RtEntityId(KnowledgePages.VersionTypeId, version.RtId),
            new RtEntityId(KnowledgePages.PageTypeId, page.RtId), KnowledgePages.VersionOfRole));
        return version;
    }

    /// <summary>A Blueprint page at version 1 as the first install seeds it (page + version 1).</summary>
    private RtEntity SeedPage(string slug, string title = "Build sequence", string[]? links = null)
    {
        var page = new RtEntity { RtId = OctoObjectId.GenerateNewId(), CkTypeId = KnowledgePages.PageTypeId, RtWellKnownName = slug };
        KnowledgePages.SetContent(page, Content(title));
        page.SetAttributeValue("Origin", AttributeValueTypesDto.Enum, 3);
        page.SetAttributeValue("CurrentVersion", AttributeValueTypesDto.Int, 1);
        page.SetAttributeValue("BlueprintVersion", AttributeValueTypesDto.String, Blueprint(1));
        page.RtCreationDateTime = Tick();
        _entities[page.RtId] = page;
        SeedVersion(page, 1, title);
        foreach (var target in links ?? [])
        {
            Link(page, Page(target));
        }

        return page;
    }

    private RtEntity Page(string slug) => _entities.Values.Single(e =>
        Equals(e.CkTypeId, KnowledgePages.PageTypeId) && e.RtWellKnownName == slug);

    private void Link(RtEntity from, RtEntity to) => _associations.Add((new RtEntityId(KnowledgePages.PageTypeId, from.RtId),
        new RtEntityId(KnowledgePages.PageTypeId, to.RtId), KnowledgePages.LinksToRole));

    private IEnumerable<string> LinksOf(RtEntity page) => _associations
        .Where(a => a.Origin.RtId == page.RtId && a.Role == KnowledgePages.LinksToRole)
        .Select(a => _entities[a.Target.RtId].RtWellKnownName!).OrderBy(s => s, StringComparer.Ordinal);

    /// <summary>A tenant edit of the page through the knowledge tools (writes a new, non-Blueprint version).</summary>
    private async Task EditAsync(string slug, string text = "Our own steps.")
    {
        var result = await KnowledgeTools.KnowledgeUpsertPage(MockServer.Object, slug, "Build sequence (ours)",
            [new KnowledgeSectionDto { Heading = "Steps", SectionContent = text }], cancellationToken: Ct);
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
    }

    private Task<KnowledgeAdoptPlatformUpdatesResponse> AdoptAsync(string runRef = RunRef) =>
        KnowledgePlatformUpdateTools.KnowledgeAdoptPlatformUpdates(MockServer.Object, runRef, cancellationToken: Ct);

    private Task<KnowledgePlatformUpdatesResponse> ListAsync() =>
        KnowledgePlatformUpdateTools.KnowledgeListPlatformUpdates(MockServer.Object);

    private static int Current(RtEntity page) => KnowledgePages.CurrentVersion(page);

    // ---- AC: unedited page switched ----

    [Fact]
    public async Task Unedited_IsSwitchedToTheNewestBlueprintVersion_WithItsFields_AndNoNewVersion()
    {
        var page = SeedPage("app-build-sequence");
        SeedVersion(page, 2, "Build sequence v2");
        SeedVersion(page, 3, "Build sequence v3");
        var versionsBefore = _entities.Values.Count(e => Equals(e.CkTypeId, KnowledgePages.VersionTypeId));

        var result = await AdoptAsync();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Adopted.Should().ContainSingle(a => a.Slug == "app-build-sequence" && a.FromVersion == 1 && a.ToVersion == 3 &&
                                                   a.Blueprint == Blueprint(3));
        Current(page).Should().Be(3);
        var shown = KnowledgePages.ReadContent(page);
        var v3 = KnowledgePages.ReadContent(_entities.Values.Single(e => e.RtWellKnownName == "app-build-sequence@3"));
        shown.Title.Should().Be(v3.Title);
        shown.Summary.Should().Be(v3.Summary);
        shown.Sections.Select(s => s.SectionContent).Should().Equal(v3.Sections.Select(s => s.SectionContent));
        shown.Citations.Should().BeEquivalentTo(v3.Citations);
        page.GetAttributeStringValueOrDefault("BlueprintVersion").Should().Be(Blueprint(3));
        _entities.Values.Count(e => Equals(e.CkTypeId, KnowledgePages.VersionTypeId)).Should().Be(versionsBefore,
            "an adopt points the page at the seeded version; it writes no copy");
    }

    [Fact]
    public async Task Unedited_KeepsTheVerifiedStatusTheBlueprintVersionBrings_AndADraftOneStaysDraft()
    {
        var verified = SeedPage("verified-page");
        SeedVersion(verified, 2, "Verified v2");
        var draft = SeedPage("draft-page");
        SeedVersion(draft, 2, "Draft v2", status: KnowledgePages.StatusDraft);

        (await AdoptAsync()).Adopted.Should().HaveCount(2);

        KnowledgePages.ReadContent(verified).Status.Should().Be(KnowledgePages.StatusVerified);
        KnowledgePages.ReadContent(draft).Status.Should().Be(KnowledgePages.StatusDraft,
            "the status comes from the version, the tool chooses none");
    }

    // ---- AC: edited page kept + PlatformUpdateAvailable ----

    [Fact]
    public async Task Edited_KeepsItsVersionAndContent_AndIsListedAsAvailable()
    {
        SeedPage("app-build-sequence");
        await EditAsync("app-build-sequence");
        var page = Page("app-build-sequence");
        var before = KnowledgePages.ReadContent(page);
        SeedVersion(page, 3, "Build sequence v3");

        var adopt = await AdoptAsync();
        var list = await ListAsync();

        adopt.Adopted.Should().BeEmpty();
        Current(page).Should().Be(2);
        KnowledgePages.ReadContent(page).Should().BeEquivalentTo(before);
        KnowledgePages.ReadContent(page).Status.Should().Be(KnowledgePages.StatusDraft, "never Verified on an edited page");
        var available = list.Updates.Should().ContainSingle().Subject;
        available.Should().BeEquivalentTo(new KnowledgePlatformUpdateDto
        {
            Slug = "app-build-sequence", State = "Available", CurrentVersion = 2, NewerVersion = 3, Blueprint = Blueprint(3)
        });
        adopt.Available.Should().ContainSingle(a => a.Slug == "app-build-sequence");
    }

    [Fact]
    public async Task Edited_ABlueprintVersionWithAHigherNumber_IsAvailable()
    {
        SeedPage("page-a");
        await EditAsync("page-a", "edit one");
        await EditAsync("page-a", "edit two");
        var page = Page("page-a");
        Current(page).Should().Be(3);
        SeedVersion(page, 4, "v4 from the blueprint");

        (await ListAsync()).Updates.Should().ContainSingle(u => u.State == "Available" && u.NewerVersion == 4);
    }

    [Fact]
    public async Task Edited_ABlueprintVersionThatArrivedAfterTheEdit_IsAvailable_EvenWithALowerNumber()
    {
        // The blueprint's version 2 arrives after the tenant already wrote its own versions 2 and 3 (arrival branch).
        SeedPage("page-a");
        await EditAsync("page-a", "edit one");
        await EditAsync("page-a", "edit two");
        var page = Page("page-a");
        Current(page).Should().Be(3);
        SeedVersion(page, 2, "v2 from the blueprint");

        (await ListAsync()).Updates.Should().ContainSingle(u => u.State == "Available" && u.NewerVersion == 2 &&
                                                                u.CurrentVersion == 3);
    }

    [Fact]
    public async Task Edited_ABlueprintVersionWithTheCurrentNumberThatArrivedLater_IsAvailable()
    {
        // Tenant wrote version 2 (current); the blueprint's version 2 arrives later with the same number.
        SeedPage("page-a");
        await EditAsync("page-a");
        var page = Page("page-a");
        SeedVersion(page, 2, "v2 from the blueprint");

        var result = await AdoptAsync();

        result.Adopted.Should().BeEmpty();
        result.Available.Should().ContainSingle(u => u.NewerVersion == 2 && u.CurrentVersion == 2);
    }

    [Fact]
    public async Task EditBeforeUpdate_TakesTheTenantKey_SoTheBlueprintsVersionWithTheSameNumberArrives_AndIsAvailable()
    {
        // AB#9103 (local M1 verification, 2026-11-16): the tenant's edit took <slug>@2, the blueprint update shipped its
        // own <slug>@2, and UpdateBlueprint kept the tenant entity under that key - the platform update was lost
        // silently. Tenant versions now use <slug>@t<n>, so the seed key stays free for the blueprint.
        SeedPage("nodes-sdk-values-strings");
        await EditAsync("nodes-sdk-values-strings");
        var page = Page("nodes-sdk-values-strings");
        var edit = Version("nodes-sdk-values-strings", 2);
        edit.RtWellKnownName.Should().Be("nodes-sdk-values-strings@t2");
        _entities.Values.Should().NotContain(e => e.RtWellKnownName == "nodes-sdk-values-strings@2",
            "the key of the blueprint's next version is not taken by the tenant");

        var seeded = SeedVersion(page, 2, "Moved to pipeline-nodes-sdk-values-strings");
        seeded.RtWellKnownName.Should().Be("nodes-sdk-values-strings@2");

        var list = await ListAsync();
        list.Updates.Should().ContainSingle(u => u.Slug == "nodes-sdk-values-strings" && u.State == "Available" &&
                                                 u.CurrentVersion == 2 && u.NewerVersion == 2);
        (await AdoptAsync()).Adopted.Should().BeEmpty("an edited page is never switched");

        // CodeRabbit (mcp#78): an explicit version equal to CurrentVersion is resolved by number too.
        (await KnowledgeTools.KnowledgeGet(MockServer.Object, "nodes-sdk-values-strings", 2))
            .Markdown.Should().StartWith("# Moved to pipeline-nodes-sdk-values-strings");
        (await KnowledgeTools.KnowledgeGet(MockServer.Object, "nodes-sdk-values-strings", 2, tenantVersion: true))
            .Markdown.Should().StartWith("# " + edit.GetAttributeStringValueOrDefault("Title"));
        KnowledgePages.ReadContent(page).Title.Should().NotBe("Moved to pipeline-nodes-sdk-values-strings");

        // A person adopts the finding: version 2 now names the Blueprint version, the restore copies it as a tenant version.
        var restored = await KnowledgeTools.KnowledgeRestoreVersion(MockServer.Object, "nodes-sdk-values-strings", 2,
            cancellationToken: Ct);
        restored.IsSuccess.Should().BeTrue();
        Current(page).Should().Be(3);
        KnowledgePages.ReadContent(page).Title.Should().Be("Moved to pipeline-nodes-sdk-values-strings");
        Version("nodes-sdk-values-strings", 3).RtWellKnownName.Should().Be("nodes-sdk-values-strings@t3");
        (await ListAsync()).Updates.Should().BeEmpty("the restore of @2 put the Blueprint version into the chain");

        // The tenant's own @t2 stays reachable by number with tenantVersion.
        (await KnowledgeTools.KnowledgeGet(MockServer.Object, "nodes-sdk-values-strings", 2, tenantVersion: true))
            .Markdown.Should().StartWith("# " + edit.GetAttributeStringValueOrDefault("Title"));
        (await KnowledgeTools.KnowledgeGet(MockServer.Object, "nodes-sdk-values-strings", 2))
            .Markdown.Should().StartWith("# Moved to pipeline-nodes-sdk-values-strings");
    }

    [Fact]
    public async Task TenantVersionsWithThePlainKey_WrittenBeforeAB9103_StillCountInTheChain()
    {
        // No migration: an existing tenant version keyed <slug>@2 (before AB#9103) is read like before.
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "an old tenant edit", blueprint: false).SetAttributeValue("BaseVersion", AttributeValueTypesDto.Int, 1);
        page.SetAttributeValue("CurrentVersion", AttributeValueTypesDto.Int, 2);
        KnowledgePages.SetContent(page, Content("an old tenant edit"));
        SeedVersion(page, 3, "v3 from the blueprint");

        (await ListAsync()).Updates.Should().ContainSingle(u => u.Slug == "page-a" && u.State == "Available" && u.NewerVersion == 3);
    }

    [Fact]
    public async Task APageEditedDirectlyWithoutAVersion_CountsAsEdited_AndIsNotOverwritten()
    {
        // A signed-in user may write the page directly (writeAccess Interactive): CurrentVersion stays on the seed.
        var page = SeedPage("page-a");
        KnowledgePages.SetContent(page, Content("Edited directly in Studio", KnowledgePages.StatusDraft));
        SeedVersion(page, 2, "v2");

        var result = await AdoptAsync();

        result.Adopted.Should().BeEmpty();
        Current(page).Should().Be(1);
        KnowledgePages.ReadContent(page).Title.Should().Be("Edited directly in Studio");
        result.Available.Should().ContainSingle(u => u.Slug == "page-a" && u.NewerVersion == 2);
    }

    [Fact]
    public async Task ManyPages_AreFoundWithBatchedQueries_NotOneQueryPerPage()
    {
        for (var i = 0; i < 450; i++)
        {
            var page = SeedPage($"page-{i:D3}", $"Page {i}");
            if (i % 3 == 0)
            {
                SeedVersion(page, 2, $"Page {i} v2");
            }
        }

        _queries = 0;
        var list = await ListAsync();

        list.Updates.Should().HaveCount(150).And.OnlyContain(u => u.State == "Adoptable");
        list.Truncated.Should().BeFalse();
        _queries.Should().BeLessThan(12, "Blueprint versions page by page, pages and current versions in batches of 200");
    }

    [Fact]
    public async Task SeveralAdoptablePages_AreAllAdoptedInOneCall_EachInItsOwnTransaction()
    {
        // AB#9114: test-2 adopted one page per run, every further page failed with "Session already started.".
        var pages = new[] { "nodes-mesh-query", "nodes-mesh-update", "nodes-sdk-values-strings" }
            .Select(slug =>
            {
                var page = SeedPage(slug);
                SeedVersion(page, 2, slug + " v2");
                return page;
            })
            .ToList();
        _transactionsStarted = 0;
        _sessions.Clear();

        var result = await AdoptAsync();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Skipped.Should().BeEmpty();
        result.Adopted.Select(a => a.Slug).Should()
            .BeEquivalentTo("nodes-mesh-query", "nodes-mesh-update", "nodes-sdk-values-strings");
        pages.Should().OnlyContain(p => Current(p) == 2);
        _transactionsStarted.Should().Be(3, "one transaction per adopted page");
        _sessions.Should().HaveCount(4, "one read-only scan session plus one session per page");
        foreach (var session in _sessions)
        {
            session.Verify(x => x.Dispose(), Times.Once(), "every session is closed again");
        }

        _sessions.Count(m => m.Invocations.Any(i => i.Method.Name == nameof(IOctoSession.CommitTransactionAsync)))
            .Should().Be(3, "each page commits on the session that started its transaction");
        (await ListAsync()).Updates.Should().NotContain(u => u.State == "Adoptable");
    }

    [Fact]
    public async Task ASessionThatCannotBeOpened_FailsTheRun_AndKeepsThePagesAlreadyAdopted()
    {
        var first = SeedPage("page-a");
        SeedVersion(first, 2, "a v2");
        var second = SeedPage("page-b");
        SeedVersion(second, 2, "b v2");
        _sessionsOpened = 0;
        _failSessionNumber = 3; // scan session, page-a, then page-b fails

        var result = await AdoptAsync();

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Be("database unreachable");
        result.RunRef.Should().Be(RunRef);
        result.Adopted.Should().ContainSingle(a => a.Slug == "page-a", "page-a was committed before the failure");
        Current(first).Should().Be(2);
        Current(second).Should().Be(1);
    }

    [Fact]
    public async Task AFailureOnOnePage_IsReportedWithIt_AndTheOtherPagesStayAdopted()
    {
        TestServiceProvider.RegisterService<IContentGuard>(new ThrowingGuard("page-boom"));
        var ok = SeedPage("page-ok");
        SeedVersion(ok, 2, "ok v2");
        var boom = SeedPage("page-boom");
        SeedVersion(boom, 2, "boom v2");

        var result = await AdoptAsync();

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Adopted.Should().ContainSingle(a => a.Slug == "page-ok");
        result.Skipped.Should().ContainSingle(s => s.Slug == "page-boom" && s.Reason!.Contains("guard exploded"));
        Current(ok).Should().Be(2);
        Current(boom).Should().Be(1);
    }

    [Fact]
    public async Task Dismiss_OfAnUneditedPage_IsRefused_BecauseItsUpdateIsAdopted()
    {
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2");

        var result = await KnowledgePlatformUpdateTools.KnowledgeDismissPlatformUpdate(MockServer.Object, "page-a", 2);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("NotEdited");
        _writes.Should().BeEmpty();
        (await AdoptAsync()).Adopted.Should().ContainSingle();
    }

    private sealed class ThrowingGuard(string slug) : IContentGuard
    {
        private readonly ContentGuard _inner = new(NullLogger<ContentGuard>.Instance);

        public Task<ContentGuardResult> CheckAsync(ContentGuardContext context, IReadOnlyCollection<ContentGuardField> fields,
            CancellationToken cancellationToken = default) =>
            fields.Any(f => f.Text == slug)
                ? throw new InvalidOperationException("guard exploded")
                : _inner.CheckAsync(context, fields, cancellationToken);
    }

    // ---- AB#8780 reopen: ancestor chain instead of version numbers / arrival times ----

    private RtEntity Version(string slug, int number) => _entities.Values.Single(e =>
        Equals(e.CkTypeId, KnowledgePages.VersionTypeId) && KnowledgePages.VersionNames(slug, number).Contains(e.RtWellKnownName) &&
        !KnowledgePlatformUpdates.IsBlueprintVersion(e));

    [Fact]
    public async Task Edited_OnTheFirstVersion_AfterANewerBlueprintVersionArrived_IsAvailable()
    {
        // kb-test2 2026-11-12: @2 arrived 06:47Z, the edit @3 at 07:11Z was written on @1 (@2 was never adopted).
        var page = SeedPage("knowledge-schema");
        SeedVersion(page, 2, "v2 from the blueprint");
        await EditAsync("knowledge-schema");

        Current(page).Should().Be(3, "the edit takes the next free number, not the number of the seeded version 2");
        Version("knowledge-schema", 3).GetAttributeValueOrDefault("BaseVersion").Should().Be(1);
        var result = await AdoptAsync();
        result.Adopted.Should().BeEmpty("an edited page is never switched");
        result.Available.Should().ContainSingle(u => u.Slug == "knowledge-schema" && u.CurrentVersion == 3 &&
                                                     u.NewerVersion == 2,
            "the edit never saw version 2, so its content would be lost silently");
    }

    [Fact]
    public async Task Edited_OnTheNewerBlueprintVersion_IsNotListed()
    {
        // Restore of @2 (= adopt), then an edit on top of it: @2 is in the chain of the current version.
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2 from the blueprint");
        await EditAsync("page-a", "edit on v1");
        (await KnowledgeTools.KnowledgeRestoreVersion(MockServer.Object, "page-a", 2, cancellationToken: Ct))
            .IsSuccess.Should().BeTrue();
        await EditAsync("page-a", "edit on v2");

        Current(page).Should().Be(5);
        (await ListAsync()).Updates.Should().BeEmpty("@5 was written on @4, which restored @2");
    }

    [Fact]
    public async Task Edited_TheChainSupersedesOlderBlueprintVersions_ButNotNewerOnes()
    {
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2");
        (await KnowledgeTools.KnowledgeRestoreVersion(MockServer.Object, "page-a", 2, cancellationToken: Ct))
            .IsSuccess.Should().BeTrue();
        await EditAsync("page-a");
        SeedVersion(page, 5, "v5");

        (await ListAsync()).Updates.Should().ContainSingle(u => u.State == "Available" && u.NewerVersion == 5);
    }

    [Fact]
    public async Task Legacy_ATenantVersionWithoutBaseVersion_OnlyReportsBlueprintVersionsAboveTheFirstOne()
    {
        // Versions written before System.Ai 4.11.0 carry no BaseVersion: the chain ends there, @1 is still the root.
        _modelRecordsBase = false;
        var page = SeedPage("page-a");
        await EditAsync("page-a");
        Version("page-a", 2).GetAttributeValueOrDefault("BaseVersion").Should().BeNull();

        (await ListAsync()).Updates.Should().BeEmpty("no false 'edited' finding for the page's own first version");

        SeedVersion(page, 3, "v3");
        (await ListAsync()).Updates.Should().ContainSingle(u => u.State == "Available" && u.NewerVersion == 3);
    }

    [Fact]
    public async Task Legacy_AnEditWrittenAfterANewerBlueprintVersionArrived_IsAvailable()
    {
        // The kb-test2 history as it is stored today (no BaseVersion): @1 seed, @2 seed, @3 tenant edit.
        _modelRecordsBase = false;
        var page = SeedPage("knowledge-schema");
        SeedVersion(page, 2, "v2 from the blueprint");
        await EditAsync("knowledge-schema");

        (await ListAsync()).Updates.Should().ContainSingle(u => u.State == "Available" && u.NewerVersion == 2);
    }

    [Fact]
    public async Task Legacy_AnUneditedBlueprintPage_IsStillAdopted()
    {
        _modelRecordsBase = false;
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2");

        (await AdoptAsync()).Adopted.Should().ContainSingle(a => a.Slug == "page-a" && a.ToVersion == 2);
        Current(page).Should().Be(2);
    }

    [Fact]
    public async Task Legacy_ARestoreWithoutBaseVersion_StillCountsTheRestoredBlueprintVersion()
    {
        _modelRecordsBase = false;
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2");
        await EditAsync("page-a");
        (await KnowledgeTools.KnowledgeRestoreVersion(MockServer.Object, "page-a", 2, cancellationToken: Ct))
            .IsSuccess.Should().BeTrue();

        (await ListAsync()).Updates.Should().BeEmpty("the restore names @2 in RestoredFromVersion");
    }

    [Fact]
    public async Task AChainLongerThanTheRoundLimit_MarksTheScanTruncated()
    {
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2");
        var last = KnowledgePlatformUpdates.MaxChainRounds + 5;
        for (var n = 3; n <= last; n++)
        {
            SeedVersion(page, n, $"edit {n}", blueprint: false, status: KnowledgePages.StatusDraft)
                .SetAttributeValue("BaseVersion", AttributeValueTypesDto.Int, n - 1);
        }

        page.SetAttributeValue("CurrentVersion", AttributeValueTypesDto.Int, last);

        var list = await ListAsync();

        list.Truncated.Should().BeTrue("the chain was cut before it reached @2");
        list.Updates.Should().ContainSingle(u => u.State == "Available" && u.NewerVersion == 2, "safe direction");
    }

    [Fact]
    public async Task VersionHistories_AreReadPageByPage_BeyondOneQueryPage()
    {
        var page = SeedPage("page-a");
        var last = KnowledgePlatformUpdates.QueryPageSize + 205;
        for (var n = 2; n <= last; n++)
        {
            SeedVersion(page, n, $"edit {n}", blueprint: false, status: KnowledgePages.StatusDraft);
        }

        (await KnowledgePlatformUpdates.HighestVersionAsync(MockTenantRepository.Object, Mock.Of<IOctoSession>(), "page-a"))
            .Should().Be(last);
    }

    [Fact]
    public async Task ConventionsFallback_FindsAVerifiedVersion_BeyondTheFirstQueryPage()
    {
        // The mock honours skip/take: the Verified @1105 is on the second page of the history.
        var page = SeedPage(KnowledgeConventions.SchemaSlug);
        var last = KnowledgePlatformUpdates.QueryPageSize + 205;
        for (var n = 2; n <= last; n++)
        {
            SeedVersion(page, n, $"edit {n}", blueprint: false,
                    status: n == last - 100 ? KnowledgePages.StatusVerified : KnowledgePages.StatusDraft)
                .SetAttributeValue("BaseVersion", AttributeValueTypesDto.Int, n - 1);
        }

        var fallback = await KnowledgeConventions.NewestVerifiedVersionAsync(MockTenantRepository.Object,
            Mock.Of<IOctoSession>(), last);

        fallback.Should().NotBeNull();
        fallback!.Value.Version.Should().Be(last - 100);
    }

    [Fact]
    public void Decide_FollowsTheChain_AcrossAMissingVersion_InTheSafeDirection()
    {
        // @3 was written on @2, but @2 is not readable: the chain ends, @1 stays the root, Blueprint @2 is pending.
        var page = SeedPage("page-a");
        var bp2 = SeedVersion(page, 2, "v2");
        var tenant = SeedVersion(page, 3, "tenant", blueprint: false, status: KnowledgePages.StatusDraft);
        tenant.SetAttributeValue("BaseVersion", AttributeValueTypesDto.Int, 4);
        page.SetAttributeValue("CurrentVersion", AttributeValueTypesDto.Int, 3);
        var v1 = _entities.Values.Single(e => e.RtWellKnownName == "page-a@1");
        KnowledgeVersionInfo Info(RtEntity e, int n, bool bp, int? b = null) => new(e, n, bp, b, null);

        var update = KnowledgePlatformUpdates.Decide(page, "page-a", 3,
            [Info(v1, 1, true), Info(bp2, 2, true), Info(tenant, 3, false, 4)], null);

        update.Should().NotBeNull();
        update!.State.Should().Be(PlatformUpdateState.Available);
        update.Target.Number.Should().Be(2);
    }

    [Fact]
    public async Task ATenantVersionWithTheNumberOfABlueprintVersion_CountsAsEdited_AndIsNeverSwitched()
    {
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "tenant text", blueprint: false, status: KnowledgePages.StatusDraft);
        page.SetAttributeValue("CurrentVersion", AttributeValueTypesDto.Int, 2);
        SeedVersion(page, 2, "seeded text with the same number");
        SeedVersion(page, 3, "v3");

        var result = await AdoptAsync();

        result.Adopted.Should().BeEmpty();
        Current(page).Should().Be(2);
        result.Available.Should().ContainSingle(a => a.NewerVersion == 3);
    }

    [Fact]
    public async Task AVersionWithABlueprintAuthorButWithoutTheEngineStamp_IsNoBlueprintVersion()
    {
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "forged", stamped: false);

        (await AdoptAsync()).Adopted.Should().BeEmpty();
        Current(page).Should().Be(1);
    }

    // ---- AC: adopt (restore) and dismiss ----

    [Fact]
    public async Task Adopt_RestoringTheNewerVersion_RemovesTheFinding()
    {
        SeedPage("page-a");
        await EditAsync("page-a");
        var page = Page("page-a");
        SeedVersion(page, 3, "v3");
        (await ListAsync()).Updates.Should().ContainSingle();

        var restore = await KnowledgeTools.KnowledgeRestoreVersion(MockServer.Object, "page-a", 3, cancellationToken: Ct);

        restore.IsSuccess.Should().BeTrue(restore.ErrorMessage);
        Current(page).Should().Be(4, "the restore is a new version with the next free number");
        KnowledgePages.ReadContent(page).Title.Should().Be("v3");
        KnowledgePages.ReadContent(page).Status.Should().Be(KnowledgePages.StatusDraft, "a person verifies outside MCP");
        (await ListAsync()).Updates.Should().BeEmpty();
    }

    [Fact]
    public async Task Dismiss_StoresTheVersion_AndSuppressesTheFinding_UntilANewerBlueprintVersionArrives()
    {
        SeedPage("page-a");
        await EditAsync("page-a");
        var page = Page("page-a");
        SeedVersion(page, 3, "v3");

        var dismiss = await KnowledgePlatformUpdateTools.KnowledgeDismissPlatformUpdate(MockServer.Object, "page-a", 3);

        dismiss.IsSuccess.Should().BeTrue(dismiss.ErrorMessage);
        page.GetAttributeValueOrDefault("DismissedBlueprintVersion").Should().Be(3);
        Current(page).Should().Be(2);
        (await ListAsync()).Updates.Should().BeEmpty();

        SeedVersion(page, 4, "v4");
        var again = (await ListAsync()).Updates.Should().ContainSingle().Subject;
        again.NewerVersion.Should().Be(4);
        again.DismissedVersion.Should().Be(3);
    }

    [Fact]
    public async Task Dismiss_WritesNoVersionAndNoStatus_AndIsIdempotent()
    {
        SeedPage("page-a");
        await EditAsync("page-a");
        var page = Page("page-a");
        SeedVersion(page, 3, "v3");
        _writes.Clear();

        await KnowledgePlatformUpdateTools.KnowledgeDismissPlatformUpdate(MockServer.Object, "page-a", 3);
        var second = await KnowledgePlatformUpdateTools.KnowledgeDismissPlatformUpdate(MockServer.Object, "page-a", 3);

        second.IsSuccess.Should().BeTrue();
        second.Message.Should().Contain("already dismissed");
        _writes.Should().ContainSingle();
        _writes[0].RtEntity!.Attributes.Keys.Should().Equal("DismissedBlueprintVersion");
    }

    [Theory]
    [InlineData(2, "no Blueprint version 2")]
    [InlineData(9, "no Blueprint version 9")]
    public async Task Dismiss_OfAVersionThatIsNoBlueprintVersion_IsRefused(int version, string message)
    {
        SeedPage("page-a");
        await EditAsync("page-a"); // version 2 is the tenant's own

        var result = await KnowledgePlatformUpdateTools.KnowledgeDismissPlatformUpdate(MockServer.Object, "page-a", version);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().Contain(message);
    }

    // ---- AC: deleted page ----

    [Fact]
    public async Task Deleted_StaysDeleted_NoSwitch_NoFinding()
    {
        var page = SeedPage("retired-page");
        SeedVersion(page, 2, "v2");
        _entities.Remove(page.RtId); // a person deleted the page; its versions stay, the update brought v2

        var adopt = await AdoptAsync();
        var list = await ListAsync();

        adopt.Adopted.Should().BeEmpty();
        adopt.Available.Should().BeEmpty();
        list.Updates.Should().BeEmpty();
        _entities.Values.Should().NotContain(e => Equals(e.CkTypeId, KnowledgePages.PageTypeId));
        _writes.Should().BeEmpty();
    }

    // ---- AC: links ----

    [Fact]
    public async Task LinkChange_LinksToFollowsTheDeclaredLinksOfTheAdoptedVersion_AddedAndRemoved()
    {
        SeedPage("page-b", "B");
        SeedPage("page-c", "C");
        SeedPage("page-d", "D");
        var page = SeedPage("page-a", "A", links: ["page-b", "page-c"]);
        SeedVersion(page, 2, "A v2", declaredLinks: ["page-c", "page-d", "page-missing"]);

        var result = await AdoptAsync();

        var adopted = result.Adopted.Should().ContainSingle(a => a.Slug == "page-a").Subject;
        LinksOf(page).Should().Equal("page-c", "page-d");
        adopted.LinksAdded.Should().Be(1);
        adopted.LinksRemoved.Should().Be(1);
        adopted.UnresolvedLinks.Should().Equal("page-missing");
    }

    [Fact]
    public async Task AVersionWithoutDeclaredLinks_LeavesTheLinksUnchanged()
    {
        SeedPage("page-b", "B");
        var page = SeedPage("page-a", "A", links: ["page-b"]);
        SeedVersion(page, 2, "A v2");

        (await AdoptAsync()).Adopted.Should().ContainSingle();
        LinksOf(page).Should().Equal("page-b");
    }

    [Fact]
    public async Task AnEmptyDeclaredLinksList_RemovesEveryLink()
    {
        SeedPage("page-b", "B");
        var page = SeedPage("page-a", "A", links: ["page-b"]);
        SeedVersion(page, 2, "A v2", declaredLinks: []);

        (await AdoptAsync()).Adopted.Should().ContainSingle();
        LinksOf(page).Should().BeEmpty();
    }

    // ---- AC: audit ----

    [Fact]
    public async Task EverySwitch_IsAPageWriteOfTheKnowledgeTools_WithTheRunReference()
    {
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2");

        await AdoptAsync();

        page.GetAttributeStringValueOrDefault("AdoptedByRun").Should().Be(RunRef);
        _writes.Should().ContainSingle(w => w.ModOption == EntityModOptions.Update &&
                                            Equals(w.RtEntity!.CkTypeId, KnowledgePages.PageTypeId));
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.Is<RtSecurityContext>(c =>
            c != RtSecurityContext.System && c.WriteChannel == KnowledgePages.WriteChannel)), Times.AtLeastOnce);
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Adopt_WithoutARunReference_IsRefused_BeforeAnySession(string runRef)
    {
        var result = await AdoptAsync(runRef);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("InvalidArgument");
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()), Times.Never);
    }

    [Fact]
    public async Task Adopt_RunsTheContentGuard_AndSkipsARejectedPage()
    {
        var page = SeedPage("page-a");
        var v2 = SeedVersion(page, 2, "v2");
        KnowledgePages.SetContent(v2, Content("v2") with
        {
            Sections = [new KnowledgeSectionDto { Heading = "Steps", SectionContent = "password=Sup3rS3cretValue!" }]
        });

        var result = await AdoptAsync();

        result.Adopted.Should().BeEmpty();
        result.Skipped.Should().ContainSingle(s => s.Slug == "page-a" && s.Reason!.Contains(ContentGuardResult.ErrorCode));
        Current(page).Should().Be(1);
    }

    // ---- AC: idempotent / already current ----

    [Fact]
    public async Task SecondRun_WithoutANewBlueprintVersion_ChangesNothing()
    {
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2");
        (await AdoptAsync()).Adopted.Should().ContainSingle();
        _writes.Clear();

        var second = await AdoptAsync(RunRef + "-2");

        second.IsSuccess.Should().BeTrue();
        second.Adopted.Should().BeEmpty();
        second.Skipped.Should().BeEmpty();
        _writes.Should().BeEmpty();
        page.GetAttributeStringValueOrDefault("AdoptedByRun").Should().Be(RunRef);
    }

    [Fact]
    public async Task AlreadyCurrent_NothingIsAdoptedOrListed()
    {
        SeedPage("page-a");

        (await AdoptAsync()).Adopted.Should().BeEmpty();
        (await ListAsync()).Updates.Should().BeEmpty();
        _writes.Should().BeEmpty();
    }

    // ---- model, authentication, arguments ----

    [Fact]
    public async Task OnATenantBeforeSystemAi4100_AdoptAndDismissAreRefused_ListStillWorks()
    {
        var page = SeedPage("page-a");
        SeedVersion(page, 2, "v2");
        _modelHasPlatformUpdates = false;

        var adopt = await AdoptAsync();
        var dismiss = await KnowledgePlatformUpdateTools.KnowledgeDismissPlatformUpdate(MockServer.Object, "page-a", 2);
        var list = await ListAsync();

        adopt.ErrorMessage.Should().Contain("System.Ai 4.10.0");
        dismiss.ErrorMessage.Should().Contain("System.Ai 4.10.0");
        list.IsSuccess.Should().BeTrue();
        _writes.Should().BeEmpty();
    }

    [Fact]
    public async Task Unauthenticated_IsRefused_ByEveryTool()
    {
        GivenUnauthenticatedCaller();

        (await AdoptAsync()).ErrorMessage.Should().Contain("Not authenticated");
        (await ListAsync()).ErrorMessage.Should().Contain("Not authenticated");
        (await KnowledgePlatformUpdateTools.KnowledgeDismissPlatformUpdate(MockServer.Object, "page-a", 2)).ErrorMessage
            .Should().Contain("Not authenticated");
        _writes.Should().BeEmpty();
    }

    [Theory]
    [InlineData("Bad Slug", 2)]
    [InlineData("page-a", 0)]
    public async Task Dismiss_WithInvalidArguments_IsRefused_BeforeAnySession(string slug, int version)
    {
        var result = await KnowledgePlatformUpdateTools.KnowledgeDismissPlatformUpdate(MockServer.Object, slug, version);

        result.ErrorCode.Should().Be("InvalidArgument");
        MockSecureSessionFactory.Verify(f => f.GetSessionAsync(It.IsAny<RtSecurityContext>()), Times.Never);
    }

    [Fact]
    public void Risk_WritesAreMedium()
    {
        var registry = new Meshmakers.Octo.Backend.McpServices.Services.ToolRiskRegistry();
        registry.GetRiskLevel("knowledge_adopt_platform_updates").Should().Be(McpRiskLevel.Medium);
        registry.GetRiskLevel("knowledge_dismiss_platform_update").Should().Be(McpRiskLevel.Medium);
    }

    [Fact]
    public void Descriptions_StateTheAiServicePassEvery15Minutes_AndTheCliCommand_NoMaintenancePipelineRun()
    {
        // The descriptions are what an agent or operator reads: they must say that the AI service adopts unedited pages by
        // itself every 15 minutes, that the tool is for adopting immediately, and name the octo-cli command.
        static string Describe(string method) =>
            typeof(KnowledgePlatformUpdateTools).GetMethod(method)!
                .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)
                .Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;

        var adopt = Describe(nameof(KnowledgePlatformUpdateTools.KnowledgeAdoptPlatformUpdates));
        var list = Describe(nameof(KnowledgePlatformUpdateTools.KnowledgeListPlatformUpdates));
        var runRef = typeof(KnowledgePlatformUpdateTools).GetMethod(nameof(KnowledgePlatformUpdateTools.KnowledgeAdoptPlatformUpdates))!
            .GetParameters().Single(p => p.Name == "runRef")
            .GetCustomAttributes(typeof(System.ComponentModel.DescriptionAttribute), false)
            .Cast<System.ComponentModel.DescriptionAttribute>().Single().Description;

        adopt.Should().Contain("every 15 minutes").And.Contain("immediately").And.Contain("AdoptKnowledgePlatformUpdates");
        list.Should().Contain("every 15 minutes").And.Contain("ListKnowledgePlatformUpdates");
        foreach (var text in new[] { adopt, list, runRef })
        {
            text.Should().NotContainEquivalentOf("maintenance pipeline");
        }
    }
}
