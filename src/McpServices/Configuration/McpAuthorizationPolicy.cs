using System.Security.Claims;
using Meshmakers.Octo.Backend.McpServices.Options;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Services.Infrastructure;
using Microsoft.AspNetCore.Authorization;

namespace Meshmakers.Octo.Backend.McpServices.Configuration;

/// <summary>
///     Scope policies of this service (AB#5032): <see cref="PolicyName" /> (platform scope, the REST
///     controllers) and <see cref="EndpointPolicyName" /> (the two <c>MapMcp</c> endpoints: the same, or a
///     client token with the agent scope <c>octo_agent</c>, which then passes the mandate guard, AB#9729).
///     <para>
///     Before this, both <c>MapMcp</c> endpoints carried a bare <c>RequireAuthorization()</c>: <b>any</b>
///     token the authority issued got in, including one carrying no Octo API scope at all (a pure
///     <c>openid profile</c> front-end token, for instance). The backend services all gate on the
///     <c>scope</c> claim — read endpoints accept <c>octo_api</c> or <c>octo_api.read_only</c>, write
///     endpoints accept <c>octo_api</c> — and the MCP surface must not be the one door that does not.
///     </para>
///     <para>
///     <b>Why one uniform requirement and not a read/write split.</b> MCP multiplexes every tool over a
///     single JSON-RPC <c>POST</c> to <c>/mcp</c> (or <c>/{tenantId}/mcp</c>); which tool is being called
///     lives in the request <i>body</i>, and ASP.NET authorization runs on the endpoint before the body
///     is read. There is no second endpoint to attach a stricter policy to, and
///     <c>WithHttpTransport()</c>'s session mode is explicitly out of scope here. So the endpoint can
///     only ask one question, and the honest answer for a surface that contains
///     <c>delete_tenant</c> and <c>uninstall_blueprint</c> next to <c>get_entity_by_id</c> is the
///     <b>write</b> requirement: <c>octo_api</c>. Accepting <c>octo_api.read_only</c> here would hand a
///     read-only token the whole write surface, which is strictly worse than refusing it.
///     </para>
///     <para>
///     This is not a breaking change for any provisioned consumer: the two seeded MCP clients
///     (<c>octo-mcpServices-swagger</c> / <c>octo-mcpServices-device</c>, System.Identity.Bootstrap
///     entities 660…33 / 660…34) allow <c>octo_api</c> and not <c>octo_api.read_only</c>; the device
///     flow in <c>AuthenticationTools</c> and the RFC 8693 exchange in <c>TenantTokenExchanger</c> both
///     request <c>octo_api</c>; and the mesh-adapter service account requests
///     <c>ApiScopes.OctoApiFullAccess</c>. The set is nevertheless configurable via
///     <see cref="McpServiceOptions.RequiredApiScopes" /> so an operator can widen it for a service
///     account provisioned differently, without a code change.
///     </para>
///     <para>
///     A per-tool read/write distinction remains possible <i>in band</i> (at tool dispatch, where the
///     tool name is known) and is the right place for it; that is a separate change from the endpoint
///     policy this work item asks for.
///     </para>
/// </summary>
internal static class McpAuthorizationPolicy
{
    /// <summary>
    ///     Name of the platform-scope policy: the configured scopes only. The REST controllers of this service
    ///     (<c>DiagnosticsController</c>, <c>FileTransferController</c>) require it; an agent token does not pass it.
    /// </summary>
    public const string PolicyName = "McpTransportPolicy";

    /// <summary>
    ///     AB#9729: name of the policy of the two <c>MapMcp</c> endpoints: <see cref="PolicyName" /> or an agent client
    ///     token (<see cref="IsAgentClientToken" />). Only the MCP endpoints admit agent tokens, because only there the
    ///     mandate filters (<c>tools/call</c>, <c>resources/read</c>) and the token exchange run; the REST controllers
    ///     keep <see cref="PolicyName" />, so an agent token never reaches them.
    /// </summary>
    public const string EndpointPolicyName = "McpEndpointPolicy";

    /// <summary>
    ///     Registers <see cref="PolicyName" /> and <see cref="EndpointPolicyName" /> against the configured required
    ///     scopes.
    /// </summary>
    /// <param name="options">Authorization options being built.</param>
    /// <param name="requiredScopes">Scopes of which the caller must carry at least one.</param>
    public static void AddMcpTransportPolicy(
        AuthorizationOptions options, IReadOnlyCollection<string> requiredScopes)
    {
        options.AddPolicy(PolicyName, policy =>
        {
            policy.RequireAuthenticatedUser();
            if (requiredScopes.Count > 0)
            {
                policy.RequireAssertion(ctx => HasRequiredScope(ctx.User, requiredScopes));
            }
        });

        options.AddPolicy(EndpointPolicyName, policy =>
        {
            policy.RequireAuthenticatedUser();
            if (requiredScopes.Count > 0)
            {
                policy.RequireAssertion(ctx =>
                    HasRequiredScope(ctx.User, requiredScopes) || IsAgentClientToken(ctx.User));
            }
        });
    }

    /// <summary>
    ///     AB#9729: a client token (no <c>sub</c>) with the agent scope <see cref="Constants.AgentScope" /> also passes the
    ///     MCP endpoints (<see cref="EndpointPolicyName" />), never the REST controllers. It opens nothing by itself: <c>AgentMandateFilter</c> refuses every tool call of it unless its client
    ///     is an enabled agent of the token's tenant whose mandate grants the tool, and every downstream call uses the
    ///     <c>octo_api</c> token MCP obtains by exchanging it. A user token with the agent scope does not pass here -
    ///     except, AB#5550, a run-scoped delegated token (a <c>sub</c>, a <c>client_id</c>, an <c>act</c> and an
    ///     <c>octo_run</c> claim): <c>AgentMandateGuard</c> applies the mandate of the agent named in <c>act</c> and
    ///     identity's agent exchange recomputes its roles (agent ∩ user).
    /// </summary>
    /// <param name="principal">The validated request principal.</param>
    public static bool IsAgentClientToken(ClaimsPrincipal? principal)
    {
        if (principal == null || principal.FindFirst("client_id") == null)
        {
            return false;
        }

        var hasSubject = principal.FindFirst("sub") != null || principal.FindFirst(ClaimTypes.NameIdentifier) != null;
        // AB#8480: a confirm token (octo_proposal instead of octo_run) is the same shape; a token with both claims is
        // neither and is refused here already (the mandate check refuses it too, InvalidActor).
        var hasRun = principal.FindFirst(ActorChain.RunClaimType) != null;
        var hasProposal = principal.FindFirst(ActorChain.ProposalClaimType) != null;
        if (hasSubject && (principal.FindFirst(ActorChain.ActClaimType) == null || hasRun == hasProposal))
        {
            return false;
        }

        return HasRequiredScope(principal, [Constants.AgentScope]);
    }

    /// <summary>
    ///     True when <paramref name="principal" /> carries at least one of
    ///     <paramref name="requiredScopes" /> in its <c>scope</c> claims.
    ///     <para>
    ///     Both wire encodings are accepted: one claim per scope (what Duende's JWTs produce, and what
    ///     the backend services' <c>RequireClaim</c> policies rely on) and a single space-delimited
    ///     claim value (the raw OAuth form some handlers leave intact). Accepting both is never more
    ///     permissive than the backend rule — it only stops a correctly-scoped token from being refused
    ///     because of how the handler split the claim.
    ///     </para>
    /// </summary>
    /// <param name="principal">The validated request principal.</param>
    /// <param name="requiredScopes">Scopes of which one must be present.</param>
    public static bool HasRequiredScope(
        ClaimsPrincipal? principal, IReadOnlyCollection<string> requiredScopes)
    {
        if (principal == null)
        {
            return false;
        }

        foreach (var claim in principal.FindAll(InfrastructureCommon.ClaimScope))
        {
            foreach (var value in claim.Value.Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                if (requiredScopes.Contains(value, StringComparer.Ordinal))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
