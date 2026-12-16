using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.ContentGuard;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services.Knowledge;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#11101 (System.Ai 4.30.0, Feature AB#11017): team knowledge on knowledge pages - knowledge_upsert_page takes
///     scope (team, person, repositories, software part, Feature), reviewBy and evidence with validation; knowledge_search
///     filters by scope, combinable with kind and status. The scope never changes who reads a page.
/// </summary>
public partial class KnowledgeToolsTests
{
    /// <summary>The field filters of every page list query of knowledge_search, in call order.</summary>
    private readonly List<List<FieldFilter>> _pageListFieldFilters = [];

    /// <summary>When set, the mock database ignores the scope filters (the tool's own check must still hold).</summary>
    private bool _ignoreScopeFieldFilters;

    private static readonly string[] TeamAttributeNames =
    [
        KnowledgeTeamScope.TeamAttribute, KnowledgeTeamScope.PersonAttribute, KnowledgeTeamScope.RepositoriesAttribute,
        KnowledgeTeamScope.SoftwarePartAttribute, KnowledgeTeamScope.FeatureAttribute, KnowledgeTeamScope.ReviewByAttribute,
        KnowledgeTeamScope.CommitsAttribute, KnowledgeTeamScope.WorkItemsAttribute
    ];

    /// <summary>Page and version type of a tenant on System.Ai 4.30.0: BaseVersion and the team knowledge attributes.</summary>
    private static CkTypeGraph TeamScopeTenant() => CkGraphTestBuilder.BuildType("System.Ai-4.30.0/KnowledgePage-1",
        ("BaseVersion", AttributeValueTypesDto.Int, null),
        (KnowledgeTeamScope.TeamAttribute, AttributeValueTypesDto.String, null),
        (KnowledgeTeamScope.PersonAttribute, AttributeValueTypesDto.String, null),
        (KnowledgeTeamScope.RepositoriesAttribute, AttributeValueTypesDto.StringArray, null),
        (KnowledgeTeamScope.SoftwarePartAttribute, AttributeValueTypesDto.String, null),
        (KnowledgeTeamScope.FeatureAttribute, AttributeValueTypesDto.String, null),
        (KnowledgeTeamScope.ReviewByAttribute, AttributeValueTypesDto.DateTime, null),
        (KnowledgeTeamScope.CommitsAttribute, AttributeValueTypesDto.StringArray, null),
        (KnowledgeTeamScope.WorkItemsAttribute, AttributeValueTypesDto.StringArray, null));

    /// <summary>A tenant before System.Ai 4.30.0 (BaseVersion only).</summary>
    private void GivenTenantWithoutTeamScope()
    {
        CkTypeGraph? old = CkGraphTestBuilder.BuildType("System.Ai-4.11.0/KnowledgePage-1",
            ("BaseVersion", AttributeValueTypesDto.Int, null));
        MockCkCacheService.Setup(c => c.TryGetRtCkType(It.IsAny<string>(), It.IsAny<RtCkId<CkTypeId>>(), out old))
            .Returns(true);
    }

    /// <summary>The mock database's evaluation of the scope field filters of knowledge_search (Equals, AnyEq).</summary>
    private static bool MatchesScopeFieldFilters(RtEntity entity, RtEntityQueryOptions options)
    {
        foreach (var filter in options.FieldFilters ?? [])
        {
            if (!TeamAttributeNames.Contains(filter.AttributePath))
            {
                continue;
            }

            var value = entity.GetAttributeValueOrDefault(filter.AttributePath);
            var expected = filter.ComparisonValue?.ToString();
            var matches = filter.Operator switch
            {
                FieldFilterOperator.AnyEq => value is IEnumerable<object> list && list.Any(v => v?.ToString() == expected),
                FieldFilterOperator.Equals => value?.ToString() == expected,
                _ => true
            };
            if (!matches)
            {
                return false;
            }
        }

        return true;
    }

    private Task<KnowledgeWriteResponse> UpsertScopedAsync(string slug, string kind = "HowTo", string? team = null,
        string? person = null, List<string>? repositories = null, string? softwarePart = null, string? feature = null,
        string? reviewBy = null, List<string>? commits = null, List<string>? workItems = null) =>
        KnowledgeTools.KnowledgeUpsertPage(MockServer.Object, slug, "Page " + slug,
            [new KnowledgeSectionDto { Heading = "Steps", SectionContent = "Do the thing." }], kind: kind,
            scopeTeam: team, scopePerson: person, scopeRepositories: repositories, scopeSoftwarePart: softwarePart,
            scopeFeature: feature, reviewBy: reviewBy, evidenceCommits: commits, evidenceWorkItems: workItems,
            cancellationToken: Ct);

    private static List<string> StringList(RtEntity entity, string attribute) =>
        entity.GetAttributeValueOrDefault(attribute) is IEnumerable<object> values
            ? values.Select(v => v.ToString()!).ToList()
            : [];

    [Fact]
    public async Task TeamScope_Upsert_StoresNormalisedScopeAndEvidence_OnThePageAndItsVersion_ReviewByTodayPlus90()
    {
        var result = await UpsertScopedAsync("recipe-lane-build", team: "SBS TSS", person: " Gerald ",
            repositories: ["Octo-MCP-Service", "octo-ai-services", "octo-mcp-service"], softwarePart: "AI Platform",
            feature: "11017", commits: ["A3F9F62372996F214389235AE6D051C8EC71FBEB"], workItems: ["ab#11101", "11017"]);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        var expectedReview = DateTime.UtcNow.Date.AddDays(90);
        foreach (var entity in new[] { Page("recipe-lane-build"), Versions("recipe-lane-build").Single() })
        {
            entity.GetAttributeStringValueOrDefault("ScopeTeam").Should().Be("sbs-tss");
            entity.GetAttributeStringValueOrDefault("ScopePerson").Should().Be("gerald");
            StringList(entity, "ScopeRepositories").Should().Equal("octo-mcp-service", "octo-ai-services");
            entity.GetAttributeStringValueOrDefault("ScopeSoftwarePart").Should().Be("ai-platform");
            entity.GetAttributeStringValueOrDefault("ScopeFeature").Should().Be("AB#11017");
            StringList(entity, "EvidenceCommits").Should().Equal("a3f9f62372996f214389235ae6d051c8ec71fbeb");
            StringList(entity, "EvidenceWorkItems").Should().Equal("AB#11101", "AB#11017");
            entity.GetAttributeValueOrDefault("ReviewBy").Should().Be(expectedReview, "AC 2: no reviewBy = today + 90 days");
        }

        result.Page!.Scope.Should().NotBeNull();
        result.Page.Scope!.Team.Should().Be("sbs-tss");
        result.Page.Scope.ReviewBy.Should().Be(expectedReview.ToString("yyyy-MM-dd"));
        result.Page.Scope.EvidenceWorkItems.Should().Equal("AB#11101", "AB#11017");
    }

    [Theory]
    [InlineData("team")]
    [InlineData("person")]
    [InlineData("repository")]
    [InlineData("softwarePart")]
    [InlineData("feature")]
    public async Task TeamScope_Upsert_ScopeWithoutEvidence_IsRefused_NamingTheMissingField_AndNothingIsWritten(string scope)
    {
        var result = await UpsertScopedAsync("lesson-no-evidence", kind: "Feedback",
            team: scope == "team" ? "sbs-tss" : null, person: scope == "person" ? "gerald" : null,
            repositories: scope == "repository" ? ["octo-mcp-service"] : null,
            softwarePart: scope == "softwarePart" ? "ai-platform" : null, feature: scope == "feature" ? "AB#11017" : null);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("InvalidArgument");
        result.ErrorMessage.Should().Contain("evidence is missing").And.Contain("evidenceCommits")
            .And.Contain("evidenceWorkItems");
        _entities.Values.Should().NotContain(e => e.RtWellKnownName != null && e.RtWellKnownName.StartsWith("lesson-no-evidence"));
    }

    [Fact]
    public async Task TeamScope_Upsert_ExplicitReviewBy_IsKept_AndEvidenceWithoutScope_IsAllowed()
    {
        var review = DateTime.UtcNow.Date.AddDays(10).ToString("yyyy-MM-dd");
        var scoped = await UpsertScopedAsync("recipe-review", repositories: ["octo-sdk"], reviewBy: review,
            workItems: ["AB#1"]);
        var evidenceOnly = await UpsertScopedAsync("recipe-evidence-only", commits: ["abcdef1"]);

        scoped.IsSuccess.Should().BeTrue(scoped.ErrorMessage);
        scoped.Page!.Scope!.ReviewBy.Should().Be(review);
        evidenceOnly.IsSuccess.Should().BeTrue(evidenceOnly.ErrorMessage);
        evidenceOnly.Page!.Scope!.ReviewBy.Should().BeNull("only a scoped page gets the default review date");
    }

    [Theory]
    [InlineData("reviewBy", "2020-01-01", "in the past")]
    [InlineData("reviewBy", "14.12.2027", "YYYY-MM-DD")]
    [InlineData("reviewBy", "2099-01-01", "three years")]
    [InlineData("commit", "xyz1234", "evidenceCommits")]
    [InlineData("commit", "abc12", "evidenceCommits")]
    [InlineData("workItem", "Bug 123", "evidenceWorkItems")]
    [InlineData("workItem", "AB#0", "evidenceWorkItems")]
    [InlineData("repository", "bad repo!", "scopeRepositories")]
    [InlineData("repository", "../etc", "scopeRepositories")]
    [InlineData("feature", "Feature X", "scopeFeature")]
    [InlineData("person", "Gerald Lochner", "scopePerson")]
    [InlineData("team", "!!!", "scopeTeam")]
    public async Task TeamScope_Upsert_InvalidValue_IsRefused(string field, string value, string message)
    {
        var result = await UpsertScopedAsync("page-invalid", team: field == "team" ? value : "sbs-tss",
            person: field == "person" ? value : null, repositories: field == "repository" ? [value] : null,
            feature: field == "feature" ? value : null, reviewBy: field == "reviewBy" ? value : null,
            commits: field == "commit" ? [value] : ["abcdef1"], workItems: field == "workItem" ? [value] : null);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("InvalidArgument");
        result.ErrorMessage.Should().Contain(message);
        result.ErrorMessage.Should().NotContain(value, "a refused value is never echoed (docs, CHANGELOG)");
        _entities.Values.Should().NotContain(e => e.RtWellKnownName == "page-invalid");
    }

    /// <summary>
    ///     AB#11101 (Kassandra round 1): a fake secret planted in any scope, review or evidence field is refused and never
    ///     written or echoed. Fields whose format a secret can pass (team, person, repository, software part) are refused
    ///     by the content guard, which reads the value as given, before the lower-casing; the others by their format.
    /// </summary>
    [Theory]
    [InlineData("team", "sk-ant-api03-AbCdEf123456", true)]
    [InlineData("team", "ghp_FAKEfake0000FAKEfake0000FAKEfake0000", true)]
    [InlineData("person", "sk-ant-api03-AbCdEf123456", true)]
    [InlineData("person", "ghp_FAKEfake0000FAKEfake0000FAKEfake0000", true)]
    [InlineData("repository", "sk-ant-api03-AbCdEf123456", true)]
    [InlineData("repository", "ghp_FAKEfake0000FAKEfake0000FAKEfake0000", true)]
    [InlineData("softwarePart", "sk-ant-api03-AbCdEf123456", true)]
    [InlineData("softwarePart", "ghp_FAKEfake0000FAKEfake0000FAKEfake0000", true)]
    [InlineData("feature", "sk-ant-api03-AbCdEf123456", false)]
    [InlineData("reviewBy", "sk-ant-api03-AbCdEf123456", false)]
    [InlineData("commit", "sk-ant-api03-AbCdEf123456", false)]
    [InlineData("workItem", "sk-ant-api03-AbCdEf123456", false)]
    public async Task TeamScope_Upsert_PlantedFakeSecretInAScopeField_IsRefused_NeverWrittenOrEchoed(string field,
        string secret, bool byGuard)
    {
        var result = await UpsertScopedAsync("page-secret", team: field == "team" ? secret : "sbs-tss",
            person: field == "person" ? secret : null, repositories: field == "repository" ? ["octo-sdk", secret] : null,
            softwarePart: field == "softwarePart" ? secret : null, feature: field == "feature" ? secret : null,
            reviewBy: field == "reviewBy" ? secret : null, commits: field == "commit" ? ["abcdef1", secret] : ["abcdef1"],
            workItems: field == "workItem" ? ["AB#1", secret] : null);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be(byGuard ? ContentGuardResult.ErrorCode : "InvalidArgument");
        result.ErrorMessage.Should().NotContainEquivalentOf(secret[^12..]);
        _entities.Values.Should().NotContain(e => e.RtWellKnownName != null && e.RtWellKnownName.StartsWith("page-secret"));
    }

    [Fact]
    public void TeamScope_ScopeGuardFields_HoldEveryValueAsGiven_OneFieldPerListEntry()
    {
        var fields = KnowledgeTools.ScopeGuardFields(" SBS-TSS ", "Gerald", ["Octo-SDK", "x"], "AI Platform", "AB#7",
            "2027-01-01", ["ABCDEF1"], ["ab#9"]).ToList();

        fields.Select(f => (f.Name, f.Text)).Should().BeEquivalentTo(new (string, string?)[]
        {
            ("scopeTeam", " SBS-TSS "), ("scopePerson", "Gerald"), ("scopeSoftwarePart", "AI Platform"),
            ("scopeFeature", "AB#7"), ("reviewBy", "2027-01-01"), ("scopeRepositories[0]", "Octo-SDK"),
            ("scopeRepositories[1]", "x"), ("evidenceCommits[0]", "ABCDEF1"), ("evidenceWorkItems[0]", "ab#9")
        });
    }

    [Fact]
    public async Task TeamScope_Upsert_TooManyEntries_IsRefused()
    {
        var result = await UpsertScopedAsync("page-many", repositories: ["octo-sdk"],
            workItems: Enumerable.Range(1, 21).Select(i => "AB#" + i).ToList());

        result.ErrorMessage.Should().Contain("at most 20");
    }

    [Fact]
    public async Task TeamScope_Update_OmittedKeeps_EmptyClears_AndStatusAndRestoreKeepTheScopeOnTheNewVersion()
    {
        await UpsertScopedAsync("recipe-keep", team: "sbs-tss", repositories: ["octo-sdk"], workItems: ["AB#5"]);

        var kept = await UpsertAsync("recipe-keep", "Page recipe-keep", "second text");
        kept.Page!.Scope!.Team.Should().Be("sbs-tss");
        kept.Page.Scope.Repositories.Should().Equal("octo-sdk");

        var cleared = await UpsertScopedAsync("recipe-keep", team: "", repositories: []);
        cleared.IsSuccess.Should().BeTrue(cleared.ErrorMessage);
        cleared.Page!.Scope!.Team.Should().BeNull();
        cleared.Page.Scope.Repositories.Should().BeNull();
        cleared.Page.Scope.EvidenceWorkItems.Should().Equal(["AB#5"], "evidence is kept when not given");
        Page("recipe-keep").GetAttributeStringValueOrDefault("ScopeTeam").Should().BeEmpty();

        await UpsertScopedAsync("recipe-keep", person: "gerald");
        var status = await KnowledgeTools.KnowledgeSetStatus(MockServer.Object, "recipe-keep", "InReview",
            cancellationToken: Ct);
        var restored = await KnowledgeTools.KnowledgeRestoreVersion(MockServer.Object, "recipe-keep", 1,
            cancellationToken: Ct);

        status.IsSuccess.Should().BeTrue(status.ErrorMessage);
        restored.IsSuccess.Should().BeTrue(restored.ErrorMessage);
        Versions("recipe-keep").Should().HaveCount(6);
        foreach (var version in Versions("recipe-keep").Where(v => v.RtWellKnownName is "recipe-keep@t5" or "recipe-keep@t6"))
        {
            version.GetAttributeStringValueOrDefault("ScopePerson").Should().Be("gerald", version.RtWellKnownName);
            StringList(version, "EvidenceWorkItems").Should().Equal("AB#5");
        }
    }

    [Fact]
    public async Task TeamScope_ReviewByOnlyUpsert_OfAStaleVerifiedPage_IsNoRenewal_ThePageGoesBackToDraft()
    {
        // AB#11105 AC 2: an MCP session cannot renew - a write that only moves the review date of a stale Verified team
        // page leaves it Draft, so it drops out of knowledge_context until a curator verifies it again.
        await UpsertScopedAsync("recipe-stale", team: "sbs-tss", workItems: ["AB#5"]);
        var page = Page("recipe-stale");
        page.SetAttributeValue("VerificationStatus", AttributeValueTypesDto.Enum, KnowledgePages.StatusVerified);
        page.SetAttributeValue("ReviewBy", AttributeValueTypesDto.DateTime, DateTime.UtcNow.Date.AddDays(-10));

        var later = DateTime.UtcNow.Date.AddDays(200).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        var result = await UpsertScopedAsync("recipe-stale", reviewBy: later);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Page!.Status.Should().Be("Draft", "only the curator endpoint renews a Verified page");
        Convert.ToInt32(Page("recipe-stale").GetAttributeValueOrDefault("VerificationStatus"))
            .Should().NotBe(KnowledgePages.StatusVerified);
    }

    [Fact]
    public async Task TeamScope_Update_RemovingTheWholeScope_ClearsTheReviewDate_UnlessTheWriteGivesOne()
    {
        // AB#11105 (review-app minor on octo-ai-services#159): an unscoped page is no team page and is never reviewed.
        await UpsertScopedAsync("recipe-unscope", team: "sbs-tss", repositories: ["octo-sdk"], workItems: ["AB#5"]);
        Page("recipe-unscope").GetAttributeValueOrDefault("ReviewBy").Should().NotBeNull();

        var cleared = await UpsertScopedAsync("recipe-unscope", team: "", repositories: []);
        cleared.IsSuccess.Should().BeTrue(cleared.ErrorMessage);
        Page("recipe-unscope").GetAttributeValueOrDefault("ReviewBy").Should().BeNull();
        Versions("recipe-unscope").Single(v => v.RtWellKnownName == "recipe-unscope@t2")
            .GetAttributeValueOrDefault("ReviewBy").Should().BeNull();

        await UpsertScopedAsync("recipe-unscope-2", team: "sbs-tss", workItems: ["AB#5"]);
        var given = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        (await UpsertScopedAsync("recipe-unscope-2", team: "", reviewBy: given)).IsSuccess.Should().BeTrue();
        Page("recipe-unscope-2").GetAttributeValueOrDefault("ReviewBy").Should().NotBeNull("the write gave a date itself");
    }

    [Fact]
    public async Task TeamScope_Update_EmptyReviewBy_ClearsTheDateOfAnUnscopedPage_AndIsRefusedOnAScopedOne()
    {
        // AB#11105 (Odin): no silent keep - "" clears the review date of an unscoped page; omitted keeps it.
        await UpsertScopedAsync("recipe-clear", team: "sbs-tss", workItems: ["AB#5"]);
        var given = DateTime.UtcNow.Date.AddDays(20).ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
        (await UpsertScopedAsync("recipe-clear", team: "", reviewBy: given)).IsSuccess.Should().BeTrue();
        (await UpsertScopedAsync("recipe-clear")).IsSuccess.Should().BeTrue();
        Page("recipe-clear").GetAttributeValueOrDefault("ReviewBy").Should().NotBeNull("an omitted reviewBy keeps it");

        var cleared = await UpsertScopedAsync("recipe-clear", reviewBy: "");
        cleared.IsSuccess.Should().BeTrue(cleared.ErrorMessage);
        Page("recipe-clear").GetAttributeValueOrDefault("ReviewBy").Should().BeNull();

        await UpsertScopedAsync("recipe-clear-scoped", team: "sbs-tss", workItems: ["AB#5"]);
        var refused = await UpsertScopedAsync("recipe-clear-scoped", reviewBy: "");
        refused.IsSuccess.Should().BeFalse();
        refused.ErrorMessage.Should().Contain("reviewBy cannot be cleared on a scoped page");
        Page("recipe-clear-scoped").GetAttributeValueOrDefault("ReviewBy").Should().NotBeNull("a refused write changes nothing");
    }

    [Fact]
    public async Task TeamScope_PageWithoutScope_IsWrittenWithoutTeamAttributes()
    {
        await UpsertAsync("plain-page", "Plain", "text");

        foreach (var entity in new[] { Page("plain-page"), Versions("plain-page").Single() })
        {
            TeamAttributeNames.Should().OnlyContain(a => entity.GetAttributeValueOrDefault(a) == null);
        }

        (await KnowledgeTools.KnowledgeGet(MockServer.Object, "plain-page")).Page!.Scope.Should().BeNull();
    }

    private async Task GivenScopedPagesAsync()
    {
        (await UpsertScopedAsync("recipe-scoped", kind: "HowTo", team: "sbs-tss", repositories: ["octo-mcp-service"],
            softwarePart: "ai-platform", feature: "AB#11017", workItems: ["AB#11101"])).IsSuccess.Should().BeTrue();
        (await UpsertScopedAsync("lesson-scoped", kind: "Feedback", repositories: ["octo-mcp-service"],
            workItems: ["AB#11101"])).IsSuccess.Should().BeTrue();
        (await UpsertScopedAsync("preference-gerald", kind: "Feedback", person: "gerald", workItems: ["AB#11017"]))
            .IsSuccess.Should().BeTrue();
        (await UpsertScopedAsync("recipe-unscoped", kind: "HowTo")).IsSuccess.Should().BeTrue();
        (await UpsertScopedAsync("lesson-unscoped", kind: "Feedback", commits: ["abcdef1"])).IsSuccess.Should().BeTrue();
    }

    private async Task<List<string>> SearchSlugsAsync(string? kind = null, string? status = null, string? team = null,
        string? person = null, string? repository = null, string? softwarePart = null, string? feature = null,
        string? query = null)
    {
        var result = await KnowledgeTools.KnowledgeSearch(MockServer.Object, query, kind, status, 100, null, team,
            person, repository, softwarePart, feature);
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        return result.Pages.Select(p => p.Slug).Order().ToList();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeamScope_Search_EachScopeFilter_ReturnsOnlyMatchingPages_NeverAnUnscopedOne(bool databaseIgnoresFilters)
    {
        await GivenScopedPagesAsync();
        // true: the tool's own check of the pages it read must hold even when the database returned every page.
        _ignoreScopeFieldFilters = databaseIgnoresFilters;

        (await SearchSlugsAsync(repository: "octo-mcp-service")).Should().Equal("lesson-scoped", "recipe-scoped");
        (await SearchSlugsAsync(repository: "OCTO-MCP-SERVICE")).Should().Equal("lesson-scoped", "recipe-scoped");
        (await SearchSlugsAsync(repository: "octo-sdk")).Should().BeEmpty();
        (await SearchSlugsAsync(softwarePart: "AI Platform")).Should().Equal("recipe-scoped");
        (await SearchSlugsAsync(feature: "11017")).Should().Equal("recipe-scoped");
        (await SearchSlugsAsync(feature: "AB#1101")).Should().BeEmpty("a Feature matches exactly, never as a prefix");
        (await SearchSlugsAsync(team: "sbs-tss")).Should().Equal("recipe-scoped");
        (await SearchSlugsAsync(person: "Gerald")).Should().Equal("preference-gerald");
        (await SearchSlugsAsync(person: "reimar")).Should().BeEmpty();
        (await SearchSlugsAsync(team: "sbs-tss", repository: "octo-mcp-service", feature: "AB#11017"))
            .Should().Equal(["recipe-scoped"], "all given filters must match");
        (await SearchSlugsAsync(team: "sbs-tss", person: "gerald")).Should().BeEmpty();
    }

    /// <summary>
    ///     AB#11101 (review app): the hint probe searches only the pages of the scope, like the search itself - a word that
    ///     only a page outside the scope contains stays unmatched and gives the no-answer hint for the scoped search.
    /// </summary>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TeamScope_Search_HintProbeKeepsToTheScope_AWordOnlyOutsideTheScopeStaysUnmatched(
        bool databaseIgnoresFilters)
    {
        await GivenScopedPagesAsync();
        await UpsertAsync("lambda-unscoped", "Lambda functions", "What Lambda is.");
        _textIndexReturnsEveryPage = true;
        // true: the probe's own check of the pages it read must hold even when the database returned every page.
        _ignoreScopeFieldFilters = databaseIgnoresFilters;

        var scoped = await KnowledgeTools.KnowledgeSearch(MockServer.Object, "thing lambda",
            scopeRepository: "octo-mcp-service");
        var unscoped = await KnowledgeTools.KnowledgeSearch(MockServer.Object, "thing lambda");

        scoped.IsSuccess.Should().BeTrue(scoped.ErrorMessage);
        scoped.Pages.Select(p => p.Slug).Should().NotContain("lambda-unscoped");
        scoped.UnmatchedTerms.Should().Equal(["lambda"], "no page of the scope contains it");
        scoped.Message.Should().Contain("no knowledge page contains 'lambda'");
        unscoped.UnmatchedTerms.Should().BeEmpty("without a scope lambda-unscoped contains the word");
        unscoped.Message.Should().NotContain("no knowledge page contains");
    }

    [Fact]
    public async Task TeamScope_Search_ScopeCombinesWithKindAndStatus()
    {
        await GivenScopedPagesAsync();

        (await SearchSlugsAsync(kind: "HowTo", repository: "octo-mcp-service")).Should().Equal("recipe-scoped");
        (await SearchSlugsAsync(kind: "Feedback", repository: "octo-mcp-service")).Should().Equal("lesson-scoped");
        (await SearchSlugsAsync(kind: "Feedback")).Should().Equal("lesson-scoped", "lesson-unscoped", "preference-gerald");
        (await SearchSlugsAsync(status: "Verified", repository: "octo-mcp-service")).Should().BeEmpty();
        SetPageStatus("lesson-scoped", KnowledgePages.StatusVerified);
        (await SearchSlugsAsync(status: "Verified", repository: "octo-mcp-service")).Should().Equal("lesson-scoped");
        SetPageStatus("recipe-scoped", KnowledgePages.StatusRejected);
        (await SearchSlugsAsync(repository: "octo-mcp-service")).Should().Equal(["lesson-scoped"],
            "Rejected pages stay left out without status=Rejected");
        (await SearchSlugsAsync(query: "thing", repository: "octo-mcp-service")).Should().Equal("lesson-scoped");
    }

    [Fact]
    public async Task TeamScope_Search_PutsTheScopeIntoThePageQuery_AnyEqOnRepositories_EqualsOnTheKeys()
    {
        await GivenScopedPagesAsync();
        _pageListFieldFilters.Clear();

        await SearchSlugsAsync(team: "SBS TSS", person: "gerald", repository: "octo-mcp-service",
            softwarePart: "AI Platform", feature: "11017");
        await SearchSlugsAsync();

        _pageListFieldFilters.First().Select(f => (f.AttributePath, f.Operator, f.ComparisonValue?.ToString()))
            .Should().BeEquivalentTo(new[]
            {
                ("ScopeTeam", FieldFilterOperator.Equals, "sbs-tss"),
                ("ScopePerson", FieldFilterOperator.Equals, "gerald"),
                ("ScopeRepositories", FieldFilterOperator.AnyEq, "octo-mcp-service"),
                ("ScopeSoftwarePart", FieldFilterOperator.Equals, "ai-platform"),
                ("ScopeFeature", FieldFilterOperator.Equals, "AB#11017")
            });
        _pageListFieldFilters.Last().Should().BeEmpty("without a scope filter the page query is unchanged");
    }

    [Theory]
    [InlineData("repository", "bad repo!")]
    [InlineData("feature", "Feature X")]
    [InlineData("team", "!!!")]
    public async Task TeamScope_Search_InvalidFilter_IsAnError(string field, string value)
    {
        var result = await KnowledgeTools.KnowledgeSearch(MockServer.Object, null, null, null, 10, null,
            field == "team" ? value : null, null, field == "repository" ? value : null, null,
            field == "feature" ? value : null);

        result.IsSuccess.Should().BeFalse();
        result.ErrorMessage.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task TeamScope_TenantBeforeSystemAi430_RefusesScopeAndFilters_AndWritesPagesAsBefore()
    {
        GivenTenantWithoutTeamScope();

        var scoped = await UpsertScopedAsync("recipe-old", repositories: ["octo-sdk"], workItems: ["AB#1"]);
        var plain = await UpsertAsync("plain-old", "Plain", "text");
        var search = await KnowledgeTools.KnowledgeSearch(MockServer.Object, scopeRepository: "octo-sdk");

        scoped.IsSuccess.Should().BeFalse();
        scoped.ErrorMessage.Should().Be(KnowledgeTeamScope.UnsupportedMessage);
        plain.IsSuccess.Should().BeTrue(plain.ErrorMessage);
        TeamAttributeNames.Should().OnlyContain(a => Page("plain-old").GetAttributeValueOrDefault(a) == null);
        search.IsSuccess.Should().BeFalse();
        search.ErrorMessage.Should().Be(KnowledgeTeamScope.UnsupportedMessage);
    }
}
