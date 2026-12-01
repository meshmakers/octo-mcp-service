using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Meshmakers.Octo.Runtime.Contracts;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     Derives the <see cref="RtPrincipalKind" /> of the MCP caller, which <see cref="RuntimeSecurityContextResolver" />
///     puts into every runtime session it opens. Construction kit types with a <c>writeAccess</c> block admit only the
///     principal kinds or the trusted write channels they list and refuse <see cref="RtPrincipalKind.Unknown" /> without
///     a listed channel (message 144); without the kind every write of such a type through the generic entity tools was
///     refused, also for people. The AI service client of the system tenant acting on another tenant keeps
///     <see cref="RtPrincipalKind.Unknown" /> (see the resolver).
///     <para>
///         The mapping is the asset repository's (<c>AssetRepositoryServices/Security/CallerPrincipalKind</c>), so the
///         same caller is the same kind through MCP and through GraphQL, with one addition for the agent scope:
///     </para>
///     <list type="number">
///         <item>A token with the agent scope (<see cref="Constants.AgentScope" />): <see cref="RtPrincipalKind.Unknown" />.
///         An agent never counts as a person or a service client for <c>writeAccess</c>; it may write a restricted type
///         only through a trusted channel of the service that implements its tool.</item>
///         <item>An <c>act</c> claim, or <c>amr</c> <c>delegation</c> / <c>impersonation</c>:
///         <see cref="RtPrincipalKind.Client" /> (an automated actor working on a person's behalf is a client).</item>
///         <item>A subject (<c>sub</c>): <see cref="RtPrincipalKind.Interactive" />.</item>
///         <item>No subject but a <c>client_id</c>: <see cref="RtPrincipalKind.Client" />.</item>
///         <item>Anything else: <see cref="RtPrincipalKind.Unknown" /> (fail closed).</item>
///     </list>
/// </summary>
internal static class RuntimeSecurityContextPrincipalKind
{
    /// <summary>The authentication method reference claim.</summary>
    internal const string AmrClaimType = "amr";

    /// <summary><c>amr</c> value of the on-behalf-of (delegation) grant.</summary>
    internal const string DelegationMethod = "delegation";

    /// <summary><c>amr</c> value of the impersonation grant.</summary>
    internal const string ImpersonationMethod = "impersonation";

    private const string MappedAmrClaimType = "http://schemas.microsoft.com/claims/authnmethodsreferences";

    /// <summary>
    ///     Returns the principal kind of the caller of the current request.
    /// </summary>
    /// <param name="server">MCP server instance — provides the request principal.</param>
    /// <param name="caller">The caller read off the same request principal.</param>
    public static RtPrincipalKind Resolve(McpServer server, McpCallerPrincipal caller)
    {
        var user = server.Services?.GetService<IHttpContextAccessor>()?.HttpContext?.User;
        return Resolve(caller, user);
    }

    /// <summary>
    ///     Returns the principal kind of <paramref name="caller" /> by the rules in the remarks of this class.
    /// </summary>
    /// <param name="caller">The caller.</param>
    /// <param name="user">The validated request principal the caller was read from, for the <c>amr</c> claim.</param>
    public static RtPrincipalKind Resolve(McpCallerPrincipal caller, ClaimsPrincipal? user)
    {
        if (caller.HasAgentScope)
        {
            return RtPrincipalKind.Unknown;
        }

        if (caller.HasAct || HasAuthenticationMethod(user, DelegationMethod) ||
            HasAuthenticationMethod(user, ImpersonationMethod))
        {
            return RtPrincipalKind.Client;
        }

        if (caller.IsUserPrincipal)
        {
            return RtPrincipalKind.Interactive;
        }

        return string.IsNullOrWhiteSpace(caller.ClientId) ? RtPrincipalKind.Unknown : RtPrincipalKind.Client;
    }

    private static bool HasAuthenticationMethod(ClaimsPrincipal? user, string method)
    {
        if (user == null)
        {
            return false;
        }

        return user.FindAll(AmrClaimType).Concat(user.FindAll(MappedAmrClaimType))
            .Any(c => string.Equals(c.Value, method, StringComparison.Ordinal));
    }
}
