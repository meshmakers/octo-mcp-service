using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Resources;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using Xunit;

namespace McpServices.Tests.Resources;

/// <summary>
///     Surface tests for <see cref="KnowledgeResources" /> — covers URI dispatch and the
///     pre-DB validation paths (blank rtId, malformed ObjectId). End-to-end content rendering
///     for ClaudeMd / Url / McpResource / RagDoc is exercised in the worker integration tests
///     against real AiKnowledgeSource entities; here we keep the surface narrow and
///     mock-driven.
/// </summary>
public class KnowledgeResourcesTests : TestBase
{
    public KnowledgeResourcesTests()
    {
        // The fixture base does not register ILoggerFactory by default — the knowledge path needs it.
        // The Url-kind branch resolves IKnowledgeUrlFetcher with GetService (AB#5037: no unguarded
        // fallback), so leaving it unregistered here is a valid host shape, not a broken fixture.
        TestServiceProvider.RegisterService<ILoggerFactory>(NullLoggerFactory.Instance);
    }

    [Fact]
    public async Task GetKnowledgeSourceAsync_BlankRtId_RendersError()
    {
        var markdown = await KnowledgeResources.GetKnowledgeSourceAsync(
            MockServer.Object, "test-tenant", "   ", TestContext.Current.CancellationToken);

        markdown.Should().Contain("_Error: rtId is required._");
        // No tenant resolution should happen — short-circuit before any DI lookup.
        MockTenantResolution.Verify(t => t.GetTenantRepositoryAsync(It.IsAny<string?>()), Times.Never);
    }

    [Fact]
    public async Task GetKnowledgeSourceAsync_MalformedRtId_RendersValidationError()
    {
        // The URI template hands us the rtId segment verbatim; 24-char hex is the Mongo
        // ObjectId invariant the runtime engine enforces. Anything else must not reach the
        // repository — render a clean validation error instead.
        var markdown = await KnowledgeResources.GetKnowledgeSourceAsync(
            MockServer.Object, "test-tenant", "not-a-valid-object-id", TestContext.Current.CancellationToken);

        markdown.Should().Contain("Invalid rtId");
        markdown.Should().Contain("not-a-valid-object-id");
    }

    // AiKnowledgeSource shares its collection with every configuration type, and the read by id returns whatever is
    // stored under the id. A record of another type is answered like a missing one: nothing of it is rendered and its
    // Path is never fetched.
    [Fact]
    public async Task GetKnowledgeSourceAsync_IdStoredAsAnotherType_AnswersLikeAMissingId_AndFetchesNothing()
    {
        var fetcher = new RecordingFetcher();
        TestServiceProvider.RegisterService<IKnowledgeUrlFetcher>(fetcher);
        var sibling = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>("System.Communication/MqttConfiguration")
        };
        sibling.SetAttributeValue("Title", AttributeValueTypesDto.String, "sibling-title");
        sibling.SetAttributeValue("Kind", AttributeValueTypesDto.String, "Url");
        sibling.SetAttributeValue("Path", AttributeValueTypesDto.String, "https://sibling.example.invalid/secret");
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync((IOctoSession _, RtEntityId id) => id.RtId == sibling.RtId ? sibling : null);
        var missing = OctoObjectId.GenerateNewId().ToString();

        var siblingAnswer = await KnowledgeResources.GetKnowledgeSourceAsync(MockServer.Object, DefaultTestTenantId,
            sibling.RtId.ToString(), TestContext.Current.CancellationToken);
        var missingAnswer = await KnowledgeResources.GetKnowledgeSourceAsync(MockServer.Object, DefaultTestTenantId,
            missing, TestContext.Current.CancellationToken);

        siblingAnswer.Replace(sibling.RtId.ToString(), "<id>").Should().Be(missingAnswer.Replace(missing, "<id>"));
        siblingAnswer.Should().NotContain("sibling-title").And.NotContain("sibling.example.invalid");
        fetcher.Urls.Should().BeEmpty("the Path of a record of another type is never fetched");
    }

    // The resource reads by the version-less type id (any System.Ai major) and accepts a real knowledge source.
    [Fact]
    public async Task GetKnowledgeSourceAsync_ReadsARealSourceByTheVersionLessTypeId()
    {
        var fetcher = new RecordingFetcher();
        TestServiceProvider.RegisterService<IKnowledgeUrlFetcher>(fetcher);
        var source = new RtEntity
        {
            RtId = OctoObjectId.GenerateNewId(), CkTypeId = new RtCkId<CkTypeId>("System.Ai/AiKnowledgeSource")
        };
        source.SetAttributeValue("Title", AttributeValueTypesDto.String, "Runbook");
        source.SetAttributeValue("Kind", AttributeValueTypesDto.String, "Url");
        source.SetAttributeValue("Path", AttributeValueTypesDto.String, "https://docs.example.invalid/runbook");
        var readIds = new List<RtEntityId>();
        MockTenantRepository
            .Setup(r => r.GetRtEntityByRtIdAsync(It.IsAny<IOctoSession>(), It.IsAny<RtEntityId>()))
            .ReturnsAsync((IOctoSession _, RtEntityId id) =>
            {
                readIds.Add(id);
                return id.RtId == source.RtId ? source : null;
            });

        var markdown = await KnowledgeResources.GetKnowledgeSourceAsync(MockServer.Object, DefaultTestTenantId,
            source.RtId.ToString(), TestContext.Current.CancellationToken);

        readIds.Should().ContainSingle().Which.CkTypeId.SemanticVersionedFullName
            .Should().Be("System.Ai/AiKnowledgeSource");
        // Rendering the attributes needs the tenant's CK type graph (verified on a lane stack); here: found, not refused.
        markdown.Should().NotContain("not found").And.NotContain("CkCache");
    }

    private sealed class RecordingFetcher : IKnowledgeUrlFetcher
    {
        public List<string> Urls { get; } = [];

        public Task<KnowledgeFetchResult> FetchAsync(string url, CancellationToken cancellationToken)
        {
            Urls.Add(url);
            return Task.FromResult(new KnowledgeFetchResult("fetched-body", false, null));
        }
    }

}
