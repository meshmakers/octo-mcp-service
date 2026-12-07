using Meshmakers.Octo.Runtime.Contracts;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Meshmakers.Octo.Services.Infrastructure;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     The authenticated caller of the current MCP request, read off the principal the JWT bearer handler
///     produced <b>after</b> it verified the token's signature, issuer and lifetime.
///     <para>
///     This is the single definition of "who is calling" for the whole service. It was extracted from
///     <see cref="RuntimeSecurityContextResolver" /> (AB#5030) when the session token store had to be
///     bound to the caller as well (AB#5036) — two copies of the claim reading would have been free to
///     drift, and the two features must agree on what a "service token" is or the client-credentials
///     rules would apply on one path and not the other.
///     </para>
///     <para>
///     Claim reading mirrors <c>AssetRepositoryServices/GraphQL/Helpers.GetSecurityContext</c> one-for-one:
///     <c>ConfigureJwtBearerOptions</c> leaves <c>MapInboundClaims</c> at its ASP.NET default of
///     <c>true</c>, so a JWT <c>sub</c> reaches the principal as <see cref="ClaimTypes.NameIdentifier" />
///     and <c>role</c> as <see cref="ClaimTypes.Role" />, while <c>tenant_id</c> and <c>client_id</c> keep
///     their JWT names. Probing only the JWT short names would misclassify every user token as a service
///     token and act as its client instead of its user.
///     </para>
/// </summary>
/// <param name="UserSubjectId">The end-user subject, or null for a client-credentials service token.</param>
/// <param name="ClientId">The OAuth client id, when the token carries one.</param>
/// <param name="TenantId">The <c>tenant_id</c> claim, i.e. the tenant the caller is homed in.</param>
/// <param name="Roles">Role claim values, de-duplicated across both claim spellings.</param>
/// <param name="Scopes">Scope values of the token (both wire forms, AB#9729); empty when unknown.</param>
/// <param name="Actors">
///     AB#5550: the client ids named by the token's <c>act</c> claim, outermost actor first (the flat string identity
///     issues, or every <c>client_id</c>/<c>sub</c> of a nested RFC 8693 object); empty when the token has no
///     <c>act</c>. See <see cref="ActorChain" />.
/// </param>
/// <param name="ActMalformed">AB#5550: the token carries an <c>act</c> claim that cannot be read (fail closed).</param>
/// <param name="RunId">AB#5550: the <c>octo_run</c> claim of a run-scoped agent token, null when absent.</param>
/// <param name="ProposalBinding">
///     AB#8480: the <c>octo_proposal</c> claim of a confirm token (<c>&lt;proposal id&gt;:&lt;hash&gt;</c>), null when
///     absent or repeated.
/// </param>
/// <param name="RunClaimCount">AB#8480: how many <c>octo_run</c> claims the token carries (a repeated one is refused).</param>
/// <param name="ProposalClaimCount">AB#8480: how many <c>octo_proposal</c> claims the token carries.</param>
internal sealed record McpCallerPrincipal(
    string? UserSubjectId,
    string? ClientId,
    string? TenantId,
    string[] Roles,
    string[]? Scopes = null,
    string[]? Actors = null,
    bool ActMalformed = false,
    string? RunId = null,
    string? ProposalBinding = null,
    int RunClaimCount = 0,
    int ProposalClaimCount = 0)
{
    /// <summary>
    ///     The client id the sessions of this caller name in the engine's write-guard log lines: the engine's shared rule
    ///     <see cref="RtLoggableCaller.ClientIdFrom" /> (only the claim named exactly <c>client_id</c>, authenticated
    ///     identities, one value, the allow-list), else null. Set only by <see cref="FromHttpContext" />; grants nothing.
    ///     <see cref="ClientId" /> stays as it is, because the agent mandate and the AI trust pair decide by it.
    /// </summary>
    public string? LoggableClientId { get; private init; }

    /// <summary>AB#8480: the token carries both <c>octo_run</c> and <c>octo_proposal</c>, or one of them repeated.</summary>
    public bool BindingClaimsInvalid =>
        RunClaimCount > 1 || ProposalClaimCount > 1 || (RunClaimCount > 0 && ProposalClaimCount > 0);

    /// <summary>AB#5550: the token carries an <c>act</c> claim (readable or not).</summary>
    public bool HasAct => ActMalformed || Actors is { Length: > 0 };

    /// <summary>
    ///     AB#9729: the token carries the agent scope <see cref="Constants.AgentScope" />. Such a token opens no platform
    ///     API: MCP admits it only when its client is an agent of the token's tenant (<c>AgentMandateGuard</c>) and
    ///     exchanges it for an <c>octo_api</c> token before any downstream call (<c>McpSessionContext</c>).
    /// </summary>
    public bool HasAgentScope => Scopes?.Contains(Constants.AgentScope, StringComparer.Ordinal) == true;

    /// <summary>
    ///     Whether this is an end-user principal. A client-credentials (service) token carries no subject
    ///     at all — only a client id — and that absence is the marker both the tenant gate (AB#5030, service
    ///     tokens tenant-bound since AB#9189) and the session-token binding (AB#5036) branch on.
    /// </summary>
    public bool IsUserPrincipal => UserSubjectId != null;

    /// <summary>
    ///     The caller as a service log line names it (AB#10636): the token kind and the client id through the engine's
    ///     shared rule (<see cref="RtLoggableCaller.ClientName" />, <c>none</c> when unknown) - never the
    ///     <see cref="UserSubjectId" /> (<c>sub</c>).
    /// </summary>
    public string LogName =>
        $"{(IsUserPrincipal ? "user" : "service")} token of client '{RtLoggableCaller.ClientName(LoggableClientId ?? ClientId)}'";

    /// <summary>
    ///     Identity a runtime session acts as: the end user when there is one, else the calling client.
    /// </summary>
    public string? SubjectId => UserSubjectId ?? ClientId;

    /// <summary>
    ///     Caller-scoped prefix for every <see cref="IMcpSessionTokenStore" /> key (AB#5036).
    ///     <para>
    ///     Before AB#5036 the store key was the client-supplied <c>Mcp-Session-Id</c> header alone, with a
    ///     shared constant fallback when the header was absent — and because the Streamable HTTP transport
    ///     defaults to <c>HttpServerSessionMode.Stateless</c> it never mints that header, so in practice
    ///     every caller on the pod shared one process-wide slot. Deriving the key from the validated
    ///     principal makes the slot unreachable for anyone else: a caller can still name any session id
    ///     they like, but it only ever partitions <i>within</i> their own namespace.
    ///     </para>
    ///     Null when the principal carries neither a subject nor a client id — such a caller gets no store
    ///     access at all rather than a shared one.
    /// </summary>
    public string? StoreKeyPrefix => IsUserPrincipal
        ? $"u:{TenantId ?? "-"}:{UserSubjectId}"
        : ClientId != null
            ? $"c:{ClientId}"
            : null;

    /// <summary>
    ///     Owner key of a file transfer: who may PUT or GET it over HTTP. A user is <see cref="StoreKeyPrefix" />
    ///     (<c>u:&lt;tenant&gt;:&lt;sub&gt;</c>, tenant included); a client-credentials caller is
    ///     <c>c:&lt;client_id&gt;:&lt;tenant&gt;</c>, so the same client id with a token of another tenant (a mirrored
    ///     client, a per-tenant service token) is another owner. Kept apart from <see cref="StoreKeyPrefix" />, whose
    ///     format the session token store depends on. Null when the caller has neither subject nor client id, and for a
    ///     client-credentials token without <c>tenant_id</c> (fail closed): such a token can neither create nor
    ///     fetch a transfer.
    /// </summary>
    public string? TransferOwnerKey => IsUserPrincipal
        ? StoreKeyPrefix
        : ClientId != null && !string.IsNullOrEmpty(TenantId)
            ? $"c:{ClientId}:{TenantId}"
            : null;

    /// <summary>
    ///     Reads the caller off the request principal reachable through the server's
    ///     <see cref="IHttpContextAccessor" />. Returns null when the caller is not authenticated, or when
    ///     the host never registered an accessor — resolved with <c>GetService</c> so such a host degrades
    ///     into a denial rather than an exception thrown out of a tool.
    /// </summary>
    /// <param name="server">MCP server instance — provides DI access to the request context.</param>
    public static McpCallerPrincipal? FromServer(McpServer server)
    {
        return FromHttpContext(server.Services?.GetService<IHttpContextAccessor>()?.HttpContext);
    }

    /// <summary>
    ///     Reads the caller off <paramref name="httpContext" />'s principal, or null when there is no
    ///     authenticated principal.
    /// </summary>
    /// <param name="httpContext">The current request, may be null.</param>
    public static McpCallerPrincipal? FromHttpContext(HttpContext? httpContext)
    {
        var user = httpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var userSubjectId = user.FindFirst("sub")?.Value
                            ?? user.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        var clientId = user.FindFirst("client_id")?.Value;
        var tenantId = user.FindFirst("tenant_id")?.Value;

        // Role claims may arrive under the identity's RoleClaimType (inbound mapping on) or under the
        // JWT short name "role" (mapping off) — read both, like the subject above.
        var roles = user.Identities
            .SelectMany(i => i.FindAll(i.RoleClaimType).Concat(i.FindAll("role")))
            .Select(c => c.Value)
            .Distinct()
            .ToArray();

        var scopes = user.FindAll(InfrastructureCommon.ClaimScope)
            .SelectMany(c => c.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var (actors, actMalformed) = ActorChain.Parse(user.FindAll(ActorChain.ActClaimType).ToList());
        var runClaims = user.FindAll(ActorChain.RunClaimType).Select(c => c.Value).ToList();
        var proposalClaims = user.FindAll(ActorChain.ProposalClaimType).Select(c => c.Value).ToList();

        return new McpCallerPrincipal(userSubjectId, clientId, tenantId, roles, scopes, actors, actMalformed,
            runClaims.Count == 1 ? runClaims[0] : null, proposalClaims.Count == 1 ? proposalClaims[0] : null,
            runClaims.Count, proposalClaims.Count)
        {
            LoggableClientId = RtLoggableCaller.ClientIdFrom(user)
        };
    }
}
