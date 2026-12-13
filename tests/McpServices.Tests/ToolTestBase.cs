using FluentAssertions;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Sdk.ServiceClient.AiServices;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.StreamData;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using Meshmakers.Octo.Sdk.ServiceClient.CommunicationControllerServices;
using Meshmakers.Octo.Sdk.ServiceClient.IdentityServices;
using Meshmakers.Octo.Sdk.ServiceClient.ReportingServices;
using Moq;

namespace McpServices.Tests;

/// <summary>
///     Test base for tools that talk to OctoMesh backend services via SDK clients. Pre-registers
///     <see cref="IMcpSessionTokenStore"/> and <see cref="IOctoServiceClientFactory"/> mocks plus convenience
///     helpers to authenticate the current session and bind mocked SDK clients to specific tenants.
/// </summary>
public abstract class ToolTestBase : TestBase
{
    /// <summary>Default tenant used by helpers — matches the value <see cref="TestBase"/> sets up.</summary>
    protected const string DefaultTenantId = "test-tenant";

    /// <summary>Token store mock — by default returns no tokens (unauthenticated).</summary>
    protected Mock<IMcpSessionTokenStore> MockTokenStore { get; }

    /// <summary>Service-client factory mock — by default returns the per-tenant mocks below.</summary>
    protected Mock<IOctoServiceClientFactory> MockClientFactory { get; }

    /// <summary>Cross-tenant token exchanger mock (AB#4338) — by default returns null (exchange fails).</summary>
    protected Mock<ITenantTokenExchanger> MockTokenExchanger { get; }

    /// <summary>Mocked Identity SDK client returned by the factory for the current test.</summary>
    protected Mock<IIdentityServicesClient> MockIdentityClient { get; }

    /// <summary>Mocked Asset SDK client returned by the factory for the current test.</summary>
    protected Mock<IAssetServicesClient> MockAssetClient { get; }

    /// <summary>Mocked Communication SDK client returned by the factory for the current test.</summary>
    protected Mock<ICommunicationServicesClient> MockCommunicationClient { get; }

    /// <summary>Mocked Stream Data SDK client returned by the factory for the current test.</summary>
    protected Mock<IStreamDataServicesClient> MockStreamDataClient { get; }

    /// <summary>Mocked Reporting SDK client returned by the factory for the current test.</summary>
    protected Mock<IReportingServicesClient> MockReportingClient { get; }

    /// <summary>Mocked AI SDK client returned by the factory for the current test (AB#7192).</summary>
    protected Mock<IAiServicesClient> MockAiClient { get; }

    /// <summary>Mocked Bot SDK client returned by the factory for the current test.</summary>
    protected Mock<IBotServicesClient> MockBotClient { get; }

    /// <summary>
    ///     Mocked tenant GraphQL client returned by the factory for the current test; CK method clients (AB#8440) send
    ///     their mutations through it.
    /// </summary>
    protected Mock<ITenantClient> MockTenantClient { get; }

    private CkMethodFake? _ckMethods;

    /// <summary>
    ///     Answers the CK method calls of the identity tools on <see cref="MockTenantClient" /> (success by default) and
    ///     records their requests. Created on first use, so tests that set up the tenant client themselves are not affected.
    /// </summary>
    protected CkMethodFake CkMethods => _ckMethods ??= new CkMethodFake(MockTenantClient);

    /// <summary>File-transfer store — real instance, in-memory. Internal because the store type is internal.</summary>
    internal FileTransferStore FileTransferStore { get; }

    /// <summary>
    ///     The file-transfer owner label of the current test caller (AB#6989) — what the tools compare an
    ///     upload's stored session with. Evaluated lazily so it follows <c>GivenRequestPrincipal</c>.
    /// </summary>
    protected string CallerSession => McpSessionContext.GetCallerLabel(MockServer.Object);

    /// <summary>The owner tag (session label and principal) a tool stores for the current test caller.</summary>
    internal FileTransferOwner CallerOwner => McpSessionContext.GetFileTransferOwner(MockServer.Object);

    /// <summary>The principal the HTTP endpoints compare for the current test caller.</summary>
    internal string? CallerPrincipal => McpCallerPrincipal.FromServer(MockServer.Object)?.TransferOwnerKey;

    /// <summary>
    ///     Does what a successful PUT does: claims the slot for <paramref name="principal" /> (default: the current
    ///     caller) and commits it with <paramref name="sizeBytes" />. The bytes must already be at the target path.
    /// </summary>
    internal void CompleteStagedUpload(string transferId, long sizeBytes, string? principal = null)
    {
        var (status, _) = FileTransferStore.TryClaimUpload(transferId, principal ?? CallerPrincipal);
        if (status != UploadClaimStatus.Claimed || !FileTransferStore.CompleteUpload(transferId, sizeBytes))
        {
            throw new InvalidOperationException($"Staging the upload failed: {status}.");
        }
    }

    /// <summary>
    ///     Asserts the one-time key of a download-producing tool result: the header name, an opaque 256-bit key that is
    ///     not in the message, an expiry within the default lifetime, and that the key opens the download exactly once.
    /// </summary>
    internal void AssertOneTimeDownloadKey(string? transferId, string? transferKey, string? transferKeyHeader,
        DateTime? transferKeyExpiresAtUtc, string? message)
    {
        transferKeyHeader.Should().Be("X-Transfer-Key");
        transferKey.Should().MatchRegex("^[A-Za-z0-9_-]{43}$");
        transferKeyExpiresAtUtc.Should().NotBeNull()
            .And.BeAfter(DateTime.UtcNow).And.BeOnOrBefore(DateTime.UtcNow.AddMinutes(5));
        (message ?? "").Should().NotContain(transferKey!).And.Contain("X-Transfer-Key");
        FileTransferStore.ConsumeDownloadKey(transferId!, transferKey!, TransferKeyCaller.Anonymous)
            .Should().NotBeNull("the key opens this download");
        FileTransferStore.ConsumeDownloadKey(transferId!, transferKey!, TransferKeyCaller.Anonymous)
            .Should().BeNull("the key works once");
    }

    /// <summary>Claims the slot of a prepared upload for the current caller and returns the path to write to.</summary>
    internal string ClaimStagedUpload(string transferId)
    {
        var (status, target) = FileTransferStore.TryClaimUpload(transferId, CallerPrincipal);
        return status == UploadClaimStatus.Claimed ? target! : throw new InvalidOperationException(status.ToString());
    }

    protected ToolTestBase()
    {
        MockTokenStore = new Mock<IMcpSessionTokenStore>();
        MockClientFactory = new Mock<IOctoServiceClientFactory>();
        MockTokenExchanger = new Mock<ITenantTokenExchanger>();
        MockIdentityClient = new Mock<IIdentityServicesClient>();
        MockAssetClient = new Mock<IAssetServicesClient>();
        MockCommunicationClient = new Mock<ICommunicationServicesClient>();
        MockStreamDataClient = new Mock<IStreamDataServicesClient>();
        MockReportingClient = new Mock<IReportingServicesClient>();
        MockBotClient = new Mock<IBotServicesClient>();
        // AB#10950: the model imports take their REST path in other tests because the capability query finds no
        // System.Bot (SendQueryAsync returns null); this default upload failure only guards against an unexpected upload.
        // The method tests of import_ck_model / import_runtime_model set up the query and the upload themselves.
        MockBotClient.Setup(c => c.UploadModelFileWithTusAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<Action<double>?>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new Meshmakers.Octo.Sdk.ServiceClient.ServiceClientResultException("no tenant tus route",
                System.Net.HttpStatusCode.NotFound));
        MockAiClient = new Mock<IAiServicesClient>();
        MockTenantClient = new Mock<ITenantClient>();
        FileTransferStore = new FileTransferStore();

        // Factory hands out the per-test mocks regardless of which tenant the tool requests.
        MockClientFactory
            .Setup(f => f.CreateIdentityClient(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(MockIdentityClient.Object);
        MockClientFactory
            .Setup(f => f.CreateAssetClient(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(MockAssetClient.Object);
        MockClientFactory
            .Setup(f => f.CreateCommunicationClient(It.IsAny<string?>(), It.IsAny<string>()))
            .Returns(MockCommunicationClient.Object);
        MockClientFactory
            .Setup(f => f.CreateStreamDataClient(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(MockStreamDataClient.Object);
        MockClientFactory
            .Setup(f => f.CreateReportingClient(It.IsAny<string?>(), It.IsAny<string>()))
            .Returns(MockReportingClient.Object);
        MockClientFactory
            .Setup(f => f.CreateBotClient(It.IsAny<string>()))
            .Returns(MockBotClient.Object);
        MockClientFactory
            .Setup(f => f.CreateAiClient(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(MockAiClient.Object);
        MockClientFactory
            .Setup(f => f.CreateTenantClient(It.IsAny<string>(), It.IsAny<string>()))
            .Returns(MockTenantClient.Object);

        // Default cross-tenant exchange (AB#4338): hands back the SAME token for any target tenant. The
        // default session token is a JWT homed in DefaultTenantId (see GivenAuthenticated), so any test
        // that points a tool at another tenant now takes the exchange path — an identity-preserving
        // exchange keeps those tests asserting the token they arranged. Tests that care about the
        // exchange itself override this setup.
        MockTokenExchanger
            .Setup(e => e.ExchangeForTenantAsync(It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string subjectToken, string _, CancellationToken _) => new McpSessionTokens
            {
                AccessToken = subjectToken,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });

        TestServiceProvider.RegisterService(MockTokenStore.Object);
        TestServiceProvider.RegisterService(MockClientFactory.Object);
        TestServiceProvider.RegisterService(MockTokenExchanger.Object);
        TestServiceProvider.RegisterService<IFileTransferStore>(FileTransferStore);
        // AB#8568: the import_runtime_model precheck reads JSON with the importer's own reader (stateless, real instance).
        TestServiceProvider.RegisterService(new ServiceCollection().AddRuntimeEngine().Services.BuildServiceProvider()
            .GetRequiredService<IRtJsonSerializer>());
    }

    /// <summary>
    ///     Mark the current MCP session as authenticated and return the access token the store hands out.
    ///     <para>
    ///     The default token is a JWT bound to the request principal <see cref="TestBase" /> installs
    ///     (<c>sub</c> = <see cref="TestBase.DefaultCallerSubjectId" />, <c>tenant_id</c> =
    ///     <see cref="DefaultTenantId" />). Since AB#5036 the session store is only read for the caller it
    ///     belongs to and a stored token must bind back to that principal, so an opaque placeholder string
    ///     would be refused — pin the returned value instead of a literal when a test asserts which token
    ///     reached the SDK factory.
    ///     </para>
    /// </summary>
    /// <param name="accessToken">Explicit token to store; null uses the principal-bound default.</param>
    protected string GivenAuthenticated(string? accessToken = null)
    {
        var effectiveToken = accessToken ?? TestJwt.CreateFull(
            DefaultTenantId, DefaultCallerSubjectId, clientId: null, DefaultCallerRole);

        MockTokenStore
            .Setup(s => s.GetTokens(It.IsAny<string>()))
            .Returns(new McpSessionTokens
            {
                AccessToken = effectiveToken,
                ExpiresAtUtc = DateTime.UtcNow.AddHours(1)
            });

        return effectiveToken;
    }

    /// <summary>Mark the current MCP session as unauthenticated (default state).</summary>
    protected void GivenUnauthenticated()
    {
        MockTokenStore
            .Setup(s => s.GetTokens(It.IsAny<string>()))
            .Returns((McpSessionTokens?)null);
    }

    /// <summary>
    ///     The communication writes run as CK methods on the tenant client: no write (a method that is not a <c>Get…</c>
    ///     read or a property) reached the REST communication client.
    /// </summary>
    protected void AssertNoCommunicationRestWrite() =>
        MockCommunicationClient.Invocations
            .Where(i => !i.Method.IsSpecialName && !i.Method.Name.StartsWith("Get", StringComparison.Ordinal))
            .Select(i => i.Method.Name)
            .Should().BeEmpty();

    /// <summary>Mark the current MCP session token as expired.</summary>
    protected void GivenTokenExpired(string accessToken = "expired-token")
    {
        MockTokenStore
            .Setup(s => s.GetTokens(It.IsAny<string>()))
            .Returns(new McpSessionTokens
            {
                AccessToken = accessToken,
                ExpiresAtUtc = DateTime.UtcNow.AddMinutes(-1)
            });
    }
}
