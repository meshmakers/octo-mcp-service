using System.Security.Claims;
using FluentAssertions;
using Meshmakers.Octo.Backend.McpServices;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Microsoft.AspNetCore.Http;
using Xunit;

namespace McpServices.Tests.Services;

/// <summary>
///     The principal kind the generic entity tools put into their runtime sessions. Construction kit types with a
///     writeAccess block (System.Communication workloads and Helm repositories since 4.22.0) refuse a session whose
///     kind they do not list, and every session without a kind. The mapping is the asset repository's, plus: an agent
///     token is never a person or a client.
/// </summary>
public class RuntimeSecurityContextPrincipalKindTests
{
    private static RtPrincipalKind KindOf(params Claim[] claims)
    {
        var user = new ClaimsPrincipal(new ClaimsIdentity(claims, "Bearer"));
        var caller = McpCallerPrincipal.FromHttpContext(new DefaultHttpContext { User = user })!;
        return RuntimeSecurityContextPrincipalKind.Resolve(caller, user);
    }

    [Fact]
    public void APersonsToken_IsInteractive()
    {
        KindOf(new Claim(ClaimTypes.NameIdentifier, "user-42"), new Claim("tenant_id", "t"))
            .Should().Be(RtPrincipalKind.Interactive);
    }

    [Fact]
    public void APersonsTokenWithTheShortSubjectClaim_IsInteractive()
    {
        KindOf(new Claim("sub", "user-42"), new Claim("client_id", "octo-studio"))
            .Should().Be(RtPrincipalKind.Interactive);
    }

    [Fact]
    public void AClientCredentialsToken_IsClient()
    {
        KindOf(new Claim("client_id", "octo-cli"), new Claim("tenant_id", "t"))
            .Should().Be(RtPrincipalKind.Client);
    }

    [Theory]
    [InlineData("amr", "delegation")]
    [InlineData("amr", "impersonation")]
    [InlineData("http://schemas.microsoft.com/claims/authnmethodsreferences", "delegation")]
    [InlineData("http://schemas.microsoft.com/claims/authnmethodsreferences", "impersonation")]
    public void ADelegatedOrImpersonatedPersonToken_IsClient(string claimType, string method)
    {
        KindOf(new Claim("sub", "user-42"), new Claim(claimType, method))
            .Should().Be(RtPrincipalKind.Client);
    }

    [Fact]
    public void APersonTokenWithAnActor_IsClient()
    {
        KindOf(new Claim("sub", "user-42"), new Claim("act", "{\"client_id\":\"pipeline-sa\"}"))
            .Should().Be(RtPrincipalKind.Client);
    }

    [Fact]
    public void APersonTokenWithAMalformedActor_IsClient()
    {
        KindOf(new Claim("sub", "user-42"), new Claim("act", "not a client id!"))
            .Should().Be(RtPrincipalKind.Client);
    }

    [Fact]
    public void AnAgentToken_IsUnknown_EvenWithASubject()
    {
        KindOf(new Claim("client_id", "agent-client"), new Claim("scope", Constants.AgentScope))
            .Should().Be(RtPrincipalKind.Unknown);
        KindOf(new Claim("sub", "user-42"), new Claim("scope", "octo_api " + Constants.AgentScope))
            .Should().Be(RtPrincipalKind.Unknown);
    }

    [Fact]
    public void ATokenWithNeitherSubjectNorClient_IsUnknown()
    {
        KindOf(new Claim("tenant_id", "t")).Should().Be(RtPrincipalKind.Unknown);
    }
}
