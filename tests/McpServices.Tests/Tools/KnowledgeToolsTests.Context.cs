using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services.Knowledge;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using ModelContextProtocol;
using ModelContextProtocol.Server;
using Moq;
using Xunit;

namespace McpServices.Tests.Tools;

/// <summary>
///     AB#11102 (Feature AB#11017): <c>knowledge_context</c> and the prompt <c>team-context</c>. The selection lives in the
///     AI service (its own tests, <c>KnowledgeContextTests</c> of octo-ai-services); here the reader is a fake, and the
///     tests show that the tool returns its answer unchanged, passes the arguments through, and records every returned
///     page (source Context, the version loaded) and hint (ContextHint) in the read log as the caller - a record of its
///     own beside the knowledge_get record of the same page and session.
/// </summary>
public partial class KnowledgeToolsTests
{
    private sealed class FakeContextReader : IKnowledgeContextReader
    {
        public KnowledgeContextQuery? LastQuery { get; private set; }
        public string? LastTenantId { get; private set; }
        public KnowledgeContextResponse Answer { get; set; } = new();
        public KnowledgeContextReadException? Refusal { get; set; }

        public Task<KnowledgeContextResponse> ReadAsync(McpServer server, string tenantId, KnowledgeContextQuery query,
            CancellationToken cancellationToken)
        {
            LastQuery = query;
            LastTenantId = tenantId;
            return Refusal != null ? Task.FromException<KnowledgeContextResponse>(Refusal) : Task.FromResult(Answer);
        }
    }

    private FakeContextReader GivenContextReader()
    {
        var reader = new FakeContextReader();
        TestServiceProvider.RegisterService<IKnowledgeContextReader>(reader);
        return reader;
    }

    /// <summary>The read log type of a tenant on System.Ai 4.31.0: Source and PageVersion.</summary>
    private void GivenReadLogWithSourceAndVersion()
    {
        CkTypeGraph? readType = CkGraphTestBuilder.BuildType("System.Ai-4.31.0/KnowledgePageRead-1",
            (KnowledgeReadLog.SourceAttribute, AttributeValueTypesDto.Enum, null),
            (KnowledgeReadLog.PageVersionAttribute, AttributeValueTypesDto.Int, null));
        MockCkCacheService.Setup(c => c.TryGetRtCkType(It.IsAny<string>(),
                It.Is<RtCkId<CkTypeId>>(t => Equals(t, KnowledgeReadLog.ReadTypeId)), out readType))
            .Returns(true);
    }

    private RtEntity PageEntity(string slug) =>
        _entities.Values.Single(e => Equals(e.CkTypeId, KnowledgePages.PageTypeId) && e.RtWellKnownName == slug);

    private static KnowledgeContextPageDto ContextPage(RtEntity page, int version) => new()
    {
        RtId = page.RtId.ToString(), Slug = page.RtWellKnownName!, Title = "T", Kind = "HowTo", Version = version,
        MatchedBy = ["repository:octo-ai-services"]
    };

    [Fact]
    public async Task Context_ReturnsTheAnswerOfTheAiService_AndPassesTheArgumentsThrough()
    {
        await UpsertAsync("page-a", "Page A", "first text");
        var reader = GivenContextReader();
        reader.Answer = new KnowledgeContextResponse
        {
            Markdown = "# Team knowledge\n<knowledge-page slug=\"page-a\">…</knowledge-page>\n", MaxChars = 8000,
            Pages = [ContextPage(PageEntity("page-a"), 1)],
            Omitted = [new KnowledgeContextPageDto { Slug = "page-z", Title = "Z", Version = 4 }]
        };

        var result = await KnowledgeTools_Context(["octo-ai-services", "octo-mcp-service"], "AI Platform", "AB#11017", 2000,
            "SBS TSS");

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Markdown.Should().Be(reader.Answer.Markdown);
        result.Pages.Select(p => p.Slug).Should().Equal("page-a");
        result.Omitted.Select(p => p.Slug).Should().Equal("page-z");
        result.Message.Should().Contain("1 Verified page(s) loaded").And.Contain("1 page(s) not loaded");
        reader.LastQuery!.Repositories.Should().Equal("octo-ai-services", "octo-mcp-service");
        reader.LastQuery.SoftwarePart.Should().Be("AI Platform", "the AI service normalises, the tool passes through");
        reader.LastQuery.FeatureId.Should().Be("AB#11017");
        reader.LastQuery.MaxChars.Should().Be(2000);
        reader.LastQuery.Team.Should().Be("SBS TSS", "the AI service normalises the team, the tool passes it through");
        reader.LastTenantId.Should().Be(result.TenantId);
    }

    [Fact]
    public async Task Ac5_EveryReturnedPageAndHint_IsRecordedInTheReadLog_WithSourceAndVersion_AsTheCaller()
    {
        await UpsertAsync("page-a", "Page A", "first text");
        await UpsertAsync("page-b", "Page B", "draft text");
        GivenReadLogWithSourceAndVersion();
        GivenReadHeaders(ReadSessionId, "octo-claude-pm:dev-builder", "machine");
        var reader = GivenContextReader();
        reader.Answer = new KnowledgeContextResponse
        {
            Markdown = "md", Pages = [ContextPage(PageEntity("page-a"), 3)],
            Hints = [new KnowledgeContextHintDto { RtId = PageEntity("page-b").RtId.ToString(), Slug = "page-b", Version = 1 }]
        };

        var result = await KnowledgeTools_Context(["octo-ai-services"]);

        result.ReadsRecorded.Should().Be(2);
        var reads = Reads().ToList();
        reads.Should().HaveCount(2);
        var pageRead = reads.Single(r => (int)r.GetAttributeValueOrDefault(KnowledgeReadLog.SourceAttribute)! ==
                                         (int)KnowledgeReadSource.Context);
        pageRead.GetAttributeValueOrDefault(KnowledgeReadLog.PageVersionAttribute).Should().Be(3);
        pageRead.GetAttributeValueOrDefault("SessionId").Should().Be(ReadSessionId);
        pageRead.GetAttributeValueOrDefault("AgentType").Should().Be("octo-claude-pm:dev-builder");
        pageRead.GetAttributeValueOrDefault("OwnerUserIds").Should().BeEquivalentTo(new List<string> { DefaultCallerSubjectId });
        var hintRead = reads.Single(r => (int)r.GetAttributeValueOrDefault(KnowledgeReadLog.SourceAttribute)! ==
                                         (int)KnowledgeReadSource.ContextHint);
        hintRead.GetAttributeValueOrDefault(KnowledgeReadLog.PageVersionAttribute).Should().Be(1);
        _associations.Where(a => a.Role == KnowledgeReadLog.ReadOfRole).Select(a => a.Target.RtId)
            .Should().BeEquivalentTo([PageEntity("page-a").RtId, PageEntity("page-b").RtId]);
    }

    [Fact]
    public async Task Ac5_AContextReadAndAKnowledgeGetOfTheSamePage_AreTwoRecords()
    {
        await UpsertAsync("page-a", "Page A", "first text");
        GivenReadLogWithSourceAndVersion();
        GivenReadHeaders(ReadSessionId, "dev-builder", "pod");
        var reader = GivenContextReader();
        reader.Answer = new KnowledgeContextResponse { Markdown = "md", Pages = [ContextPage(PageEntity("page-a"), 1)] };

        await KnowledgeTools_Context(["octo-ai-services"]);
        await KnowledgeTools_Context(["octo-ai-services"]);
        (await KnowledgeTools.KnowledgeGet(MockServer.Object, "page-a")).IsSuccess.Should().BeTrue();

        var reads = Reads().ToList();
        reads.Should().HaveCount(2, "the session shows what it loaded at start apart from what it read on demand");
        reads.Single(r => (int)r.GetAttributeValueOrDefault(KnowledgeReadLog.SourceAttribute)! == (int)KnowledgeReadSource.Context)
            .GetAttributeValueOrDefault("ReadCount").Should().Be(2);
        reads.Single(r => (int)r.GetAttributeValueOrDefault(KnowledgeReadLog.SourceAttribute)! == (int)KnowledgeReadSource.Get)
            .GetAttributeValueOrDefault(KnowledgeReadLog.PageVersionAttribute).Should().Be(1);
        reads.Select(r => r.RtWellKnownName).Should().OnlyHaveUniqueItems();
    }

    [Fact]
    public async Task ATenantBefore431_StillRecordsTheRead_WithoutSourceAndVersion()
    {
        await UpsertAsync("page-a", "Page A", "first text");
        var reader = GivenContextReader();
        reader.Answer = new KnowledgeContextResponse { Markdown = "md", Pages = [ContextPage(PageEntity("page-a"), 1)] };

        (await KnowledgeTools_Context(["octo-ai-services"])).ReadsRecorded.Should().Be(1);

        var read = Reads().Should().ContainSingle().Subject;
        read.Attributes.Should().NotContainKey(KnowledgeReadLog.SourceAttribute)
            .And.NotContainKey(KnowledgeReadLog.PageVersionAttribute);
    }

    [Fact]
    public async Task ARefusalOfTheAiService_IsAnError_AndRecordsNothing()
    {
        await UpsertAsync("page-a", "Page A", "first text");
        var reader = GivenContextReader();
        reader.Refusal = new KnowledgeContextReadException("Give at least one scope value.", "InvalidArgument");

        var result = await KnowledgeTools_Context([]);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("InvalidArgument");
        result.ErrorMessage.Should().Be("Give at least one scope value.");
        Reads().Should().BeEmpty();
    }

    [Fact]
    public async Task Ac6_PromptTeamContext_ReturnsTheSameMarkdown_WithTheSameArguments()
    {
        await UpsertAsync("page-a", "Page A", "first text");
        var reader = GivenContextReader();
        reader.Answer = new KnowledgeContextResponse { Markdown = "# Team knowledge\nsame", Pages = [ContextPage(PageEntity("page-a"), 1)] };

        var prompt = await KnowledgeContextTools.TeamContext(MockServer.Object, " octo-ai-services , octo-mcp-service ",
            "ai-platform", "AB#11017", "3000", cancellationToken: Ct);
        var tool = await KnowledgeTools_Context(["octo-ai-services", "octo-mcp-service"], "ai-platform", "AB#11017", 3000);

        prompt.Should().Be(tool.Markdown);
        reader.LastQuery!.Repositories.Should().Equal("octo-ai-services", "octo-mcp-service");
        reader.LastQuery.MaxChars.Should().Be(3000);
    }

    [Fact]
    public async Task Ac4_PromptTeamContext_AtTheSmallestLimit_ReturnsTheLoadedPageAndTheWholeOmittedList()
    {
        // Ariadne's case (AB#11102 comment 6764947): the prompt is the AI service's markdown unchanged - one page loaded,
        // the omitted list opened, its slugs listed, closed.
        await UpsertAsync("ctx-a-feature", "A", "first text");
        var reader = GivenContextReader();
        const string markdown = "# Team knowledge\n\nScope: repositories octo-ai-services\n\n" +
                                "<knowledge-page slug=\"ctx-a-feature\" version=\"1\">small</knowledge-page>\n" +
                                "\n## Not loaded (size limit)\n\n<knowledge-omitted>\n- `ctx-big`\n- `ctx-stale`\n" +
                                "</knowledge-omitted>\n";
        reader.Answer = new KnowledgeContextResponse
        {
            Markdown = markdown, MaxChars = 1000, Pages = [ContextPage(PageEntity("ctx-a-feature"), 1)],
            Omitted =
            [
                new KnowledgeContextPageDto { Slug = "ctx-big", Title = "B", Version = 1 },
                new KnowledgeContextPageDto { Slug = "ctx-stale", Title = "S", Version = 1 }
            ]
        };

        var prompt = await KnowledgeContextTools.TeamContext(MockServer.Object, "octo-ai-services", null, null, "1000",
            cancellationToken: Ct);
        var tool = await KnowledgeTools_Context(["octo-ai-services"], maxChars: 1000);

        prompt.Should().Be(markdown).And.Be(tool.Markdown);
        prompt.IndexOf("<knowledge-omitted>", StringComparison.Ordinal)
            .Should().BeLessThan(prompt.IndexOf("</knowledge-omitted>", StringComparison.Ordinal));
        reader.LastQuery!.MaxChars.Should().Be(1000);
    }

    [Fact]
    public async Task PromptTeamContext_ARefusal_IsAnMcpError()
    {
        var reader = GivenContextReader();
        reader.Refusal = new KnowledgeContextReadException("Give at least one scope value.", "InvalidArgument");

        var call = () => KnowledgeContextTools.TeamContext(MockServer.Object, null, null, null, null, cancellationToken: Ct);

        (await call.Should().ThrowAsync<McpException>()).WithMessage("Give at least one scope value.");
        var notANumber = () => KnowledgeContextTools.TeamContext(MockServer.Object, "r", null, null, "many",
            cancellationToken: Ct);
        await notANumber.Should().ThrowAsync<McpException>();
    }

    [Fact]
    public void ReaderUri_EscapesEveryValue_AndRepeatsRepositories()
    {
        var uri = HttpKnowledgeContextReader.Uri("https://ai.example/", "tenant-a",
            new KnowledgeContextQuery(["repo-a", "x&maxChars=50000"], "AI Platform", "AB#11017", 2000, "SBS TSS&x=1"));

        uri.AbsoluteUri.Should().Be(
            "https://ai.example/tenant-a/v1/knowledgeContext?repositories=repo-a&repositories=x%26maxChars%3D50000" +
            "&softwarePart=AI%20Platform&featureId=AB%2311017&team=SBS%20TSS%26x%3D1&maxChars=2000");
    }

    [Fact]
    public void KnowledgeContext_IsAReadingTool()
    {
        Meshmakers.Octo.Backend.McpServices.Services.Agents.AgentMandateGuard.ReadingTools.Should()
            .Contain("knowledge_context");
        typeof(KnowledgeContextTools).GetMethod(nameof(KnowledgeContextTools.KnowledgeContext))!
            .GetCustomAttributes(typeof(Meshmakers.Octo.Backend.McpServices.Models.McpRiskAttribute), false)
            .Should().BeEmpty("a read tool carries the default risk Low");
    }

    [Theory]
    [InlineData(999)]
    [InlineData(0)]
    [InlineData(50001)]
    public async Task Ac4_AMaxCharsOutsideTheRange_IsRefused_BeforeTheAiServiceIsAsked(int maxChars)
    {
        var reader = GivenContextReader();

        var result = await KnowledgeTools_Context(["octo-ai-services"], maxChars: maxChars);

        result.IsSuccess.Should().BeFalse();
        result.ErrorCode.Should().Be("InvalidArgument");
        reader.LastQuery.Should().BeNull("a value the AI service would raise or cut never reaches it");
        Reads().Should().BeEmpty();
    }

    [Fact]
    public void PromptArguments_AreJudgedInTheShapeOfTheToolArguments()
    {
        var arguments = KnowledgeContextTools.ToolArgumentsOfPrompt(new Dictionary<string, JsonElement>
        {
            ["repositories"] = JsonSerializer.SerializeToElement(" repo-a , repo-b "),
            ["maxChars"] = JsonSerializer.SerializeToElement("3000"),
            ["featureId"] = JsonSerializer.SerializeToElement("AB#11017")
        });

        arguments["repositories"].EnumerateArray().Select(e => e.GetString()).Should().Equal("repo-a", "repo-b");
        arguments["maxChars"].GetInt32().Should().Be(3000);
        arguments["featureId"].GetString().Should().Be("AB#11017");
        KnowledgeContextTools.ToolArgumentsOfPrompt(null).Should().BeEmpty();
    }

    [Fact]
    public void PromptArguments_ThePromptDoesNotBind_AreNotJudged_SoACallerSuppliedTenantNeverPassesTheMandateCheck()
    {
        // The prompt always reads the route tenant: a tenantId in prompts/get must not satisfy a grant that pins tenantId
        // while the prompt reads another tenant (AB#11102 review).
        var arguments = KnowledgeContextTools.ToolArgumentsOfPrompt(new Dictionary<string, JsonElement>
        {
            ["tenantId"] = JsonSerializer.SerializeToElement("pinned-tenant"),
            ["somethingElse"] = JsonSerializer.SerializeToElement("x"),
            ["team"] = JsonSerializer.SerializeToElement("sbs-tss"),
            ["softwarePart"] = JsonSerializer.SerializeToElement("ai-platform")
        });

        arguments.Keys.Should().BeEquivalentTo("team", "softwarePart");
    }

    [Fact]
    public async Task PromptTeamContext_WithoutAnAuthenticatedCaller_IsAnMcpError_AndTheAiServiceIsNotAsked()
    {
        var reader = GivenContextReader();
        GivenUnauthenticatedCaller();

        var call = () => KnowledgeContextTools.TeamContext(MockServer.Object, "octo-ai-services", null, null, null,
            cancellationToken: Ct);

        (await call.Should().ThrowAsync<McpException>()).Which.Message.Should().Contain("Not authenticated");
        reader.LastQuery.Should().BeNull();
        Reads().Should().BeEmpty();
    }

    private static HttpKnowledgeContextReader Reader(string? aiServiceUrl, HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(HttpKnowledgeContextReader.HttpClientName)).Returns(() => new HttpClient(handler));
        return new HttpKnowledgeContextReader(factory.Object,
            Microsoft.Extensions.Options.Options.Create(
                new Meshmakers.Octo.Backend.McpServices.Options.OctoServiceUrlOptions { AiServiceUrl = aiServiceUrl! }));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task Reader_WithoutAnAiServiceUrl_IsUnavailable_AndSendsNothing(string? aiServiceUrl)
    {
        var handler = new StubHandler(_ => Answer(HttpStatusCode.OK, "{}"));

        var call = () => Reader(aiServiceUrl, handler).ReadAsync(MockServer.Object, DefaultTestTenantId,
            new KnowledgeContextQuery(["r"], null, null, null), Ct);

        (await call.Should().ThrowAsync<KnowledgeContextReadException>()).Which.ErrorCode.Should().Be("Unavailable");
        handler.Last.Should().BeNull();
    }

    [Fact]
    public async Task Reader_WhenTheTokenLookupFails_IsForbidden_AndSendsNothing()
    {
        GivenUnauthenticatedCaller();
        var handler = new StubHandler(_ => Answer(HttpStatusCode.OK, "{}"));

        var call = () => Reader("https://ai.example", handler).ReadAsync(MockServer.Object, DefaultTestTenantId,
            new KnowledgeContextQuery(["r"], null, null, null), Ct);

        (await call.Should().ThrowAsync<KnowledgeContextReadException>()).Which.ErrorCode.Should().Be("Forbidden");
        handler.Last.Should().BeNull();
    }

    // ---- the HTTP read of the AI service (HttpKnowledgeContextReader.SendAsync) ----------------------------------------

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Last = request;
            return Task.FromResult(answer(request));
        }
    }

    private static readonly Uri ReadUri = new("https://ai.example/tenant-a/v1/knowledgeContext?repositories=r");

    private static HttpResponseMessage Answer(HttpStatusCode status, string body, string mediaType = "application/json") =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, mediaType) };

    [Fact]
    public async Task Reader_SendsTheCallersTokenForTheTenant_AndReturnsTheContext()
    {
        var handler = new StubHandler(_ => Answer(HttpStatusCode.OK,
            "{\"markdown\":\"# Team knowledge\",\"maxChars\":8000,\"pages\":[{\"slug\":\"page-a\",\"version\":2}]}"));

        var answer = await HttpKnowledgeContextReader.SendAsync(new HttpClient(handler), ReadUri, "caller-token", Ct);

        answer.Markdown.Should().Be("# Team knowledge");
        answer.Pages.Single().Slug.Should().Be("page-a");
        handler.Last!.RequestUri.Should().Be(ReadUri);
        handler.Last.Headers.Authorization!.Scheme.Should().Be("Bearer");
        handler.Last.Headers.Authorization.Parameter.Should().Be("caller-token");
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "InvalidArgument")]
    [InlineData(HttpStatusCode.Unauthorized, "Forbidden")]
    [InlineData(HttpStatusCode.Forbidden, "Forbidden")]
    [InlineData(HttpStatusCode.NotFound, "Unsupported")]
    [InlineData(HttpStatusCode.Conflict, "Unsupported")]
    [InlineData(HttpStatusCode.BadGateway, "Unavailable")]
    public async Task Reader_MapsEveryRefusal_ToAnErrorCode(HttpStatusCode status, string code)
    {
        var handler = new StubHandler(_ => Answer(status,
            "{\"detail\":\"upstream-secret-value\",\"title\":\"Bearer eyJleak\"}"));

        var call = () => HttpKnowledgeContextReader.SendAsync(new HttpClient(handler), ReadUri, "t", Ct);

        var refusal = (await call.Should().ThrowAsync<KnowledgeContextReadException>()).Which;
        refusal.ErrorCode.Should().Be(code);
        refusal.Message.Should().NotContain("upstream-secret-value", "the AI service's body is never echoed")
            .And.NotContain("eyJleak");
        if (status != HttpStatusCode.NotFound)
        {
            refusal.Message.Should().Contain(((int)status).ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
    }

    [Fact]
    public async Task Reader_ABodyThatIsNoContext_OrATransportFailure_IsUnavailable_NeverAnotherException()
    {
        var html = new StubHandler(_ => Answer(HttpStatusCode.OK, "<html>proxy</html>", "text/html"));
        var down = new StubHandler(_ => throw new HttpRequestException("refused"));

        foreach (var handler in new[] { html, down })
        {
            var call = () => HttpKnowledgeContextReader.SendAsync(new HttpClient(handler), ReadUri, "t", Ct);
            (await call.Should().ThrowAsync<KnowledgeContextReadException>()).Which.ErrorCode.Should().Be("Unavailable");
        }
    }

    private Task<KnowledgeContextResponse> KnowledgeTools_Context(string[] repositories, string? softwarePart = null,
        string? featureId = null, int? maxChars = null, string? team = null) =>
        KnowledgeContextTools.KnowledgeContext(MockServer.Object, repositories, softwarePart, featureId, maxChars,
            team: team, cancellationToken: Ct);
}
