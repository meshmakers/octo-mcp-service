using System.Security.Claims;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices.Services;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     AB#10592 — the sessions the MCP tools open for a caller name the token's <c>client_id</c>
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
    public async Task ServicePrincipal_SessionNamesItsClientId()
    {
        GivenServicePrincipalCaller("octo-ai-worker", DefaultTestTenantId, "ServiceRole");

        var result = await RuntimeSecurityContextResolver.ResolveAsync(
            MockServer.Object, MockTenantResolution.Object, DefaultTestTenantId, TestContext.Current.CancellationToken);

        result.SecurityContext!.ClientId.Should().Be("octo-ai-worker");
    }
}
