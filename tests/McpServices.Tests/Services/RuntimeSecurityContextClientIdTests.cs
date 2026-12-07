using System.Security.Claims;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     The sessions the MCP tools open for a caller name the token's <c>client_id</c>
///     (<c>RtSecurityContext.ClientId</c>), so the engine's write-guard log lines name the client, never the
///     <c>sub</c>. A value that could forge a log line is dropped by the engine's shared rule.
/// </summary>
public class RuntimeSecurityContextClientIdTests : TestBase
{
    private const string UserSub = "65f0c0ffee65f0c0ffee1046";

    private void GivenUser(string? clientId)
    {
        var claims = new List<Claim>
        {
            new("sub", UserSub),
            new("tenant_id", DefaultTestTenantId),
            new("role", "Reader")
        };
        if (clientId != null)
        {
            claims.Add(new Claim("client_id", clientId));
        }

        GivenRequestPrincipal(new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer")));
    }

    [Fact]
    public async Task UserPrincipal_SessionNamesTheApplicationClient_NeverTheSub()
    {
        GivenUser("octo-mcp-device");

        var result = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, DefaultTestTenantId, TestContext.Current.CancellationToken);

        result.SecurityContext!.ClientId.Should().Be("octo-mcp-device");
        result.SecurityContext.SubjectId.Should().Be(UserSub);
    }

    [Fact]
    public async Task UserPrincipalWithoutClientId_NamesNoClient_AndNeverFallsBackToTheSub()
    {
        GivenUser(null);

        var result = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, DefaultTestTenantId, TestContext.Current.CancellationToken);

        result.SecurityContext!.ClientId.Should().BeNull();
    }

    [Theory]
    [InlineData("evil'\nDefault writer rule (AuditOnly, not blocked): client 'admin")]
    [InlineData("svc\u2028x")]
    public async Task UserPrincipal_ForgedClientId_IsDropped(string clientId)
    {
        GivenUser(clientId);

        var result = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, DefaultTestTenantId, TestContext.Current.CancellationToken);

        result.SecurityContext!.ClientId.Should().BeNull();
    }

    [Fact]
    public async Task TwoDifferentClientIds_OrACaseVariant_NameNoClient()
    {
        GivenRequestPrincipal(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", UserSub), new Claim("tenant_id", DefaultTestTenantId),
            new Claim("client_id", "real-client"), new Claim("client_id", "injected-client")
        ], "Bearer")));
        var twoValues = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, DefaultTestTenantId, TestContext.Current.CancellationToken);

        GivenRequestPrincipal(new ClaimsPrincipal(new ClaimsIdentity(
        [
            new Claim("sub", UserSub), new Claim("tenant_id", DefaultTestTenantId), new Claim("Client_Id", "spoofed")
        ], "Bearer")));
        var caseVariant = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, DefaultTestTenantId, TestContext.Current.CancellationToken);

        twoValues.SecurityContext!.ClientId.Should().BeNull("an ambiguous token names no client");
        caseVariant.SecurityContext!.ClientId.Should().BeNull("only the exact claim name counts");
    }

    [Fact]
    public async Task OversizedClientId_IsDropped()
    {
        GivenUser(new string('a', 129));

        var result = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, DefaultTestTenantId, TestContext.Current.CancellationToken);

        result.SecurityContext!.ClientId.Should().BeNull();
    }

    [Theory]
    [InlineData("octo-mcp-exchange", "octo-mcp-exchange")]
    [InlineData(null, null)]
    public async Task CrossTenant_SessionNamesTheExchangedTokensClient_NeverTheShadowSub(string? exchangedClient,
        string? expected)
    {
        GivenSuccessfulTenantExchangeWithClient(ForeignTenantId, "shadow-user-in-b", exchangedClient, "BReader");

        var result = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, ForeignTenantId, TestContext.Current.CancellationToken);

        result.Error.Should().BeNull();
        result.SecurityContext!.ClientId.Should().Be(expected);
        result.SecurityContext.SubjectId.Should().Be("shadow-user-in-b");
    }

    [Fact]
    public async Task ServicePrincipal_SessionNamesItsClientId()
    {
        GivenServicePrincipalCaller("octo-ai-worker", DefaultTestTenantId, "ServiceRole");

        var result = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, DefaultTestTenantId, TestContext.Current.CancellationToken);

        result.SecurityContext!.ClientId.Should().Be("octo-ai-worker");
    }
}
