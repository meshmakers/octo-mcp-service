using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Tenants;
using Meshmakers.Octo.Sdk.ServiceClient.BotServices;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     Shared bootstrapping for tools that talk to the Bot service. The resolved tenantId travels as an
///     SDK call parameter; since AB#5060 the SDK turns it into a route segment for the five job verbs,
///     while job status and the log-level call stay system-scoped; the download is tenant-routed since AB#10948.
/// </summary>
/// <param name="Client">The bot client (home token).</param>
/// <param name="TenantId">The resolved tenant of the tool call.</param>
/// <param name="Error">Why no client could be built.</param>
/// <param name="HomeTenantClient">
///     AB#10948: the GraphQL client of the job's target tenant with the same home token, built only when the target is the
///     caller's home tenant (<c>tenant_id</c> of the token). The asynchronous <c>System.Bot/TenantRepository</c> methods
///     run only with a token of their own tenant, so a job of another tenant (a parent administering a child) keeps the
///     job API, deliberately without a token exchange (see <see cref="TryBuildAsync(McpServer,string?)" />).
/// </param>
internal sealed record BotClientContext(
    IBotServicesClient? Client,
    string? TenantId,
    string? Error,
    ITenantClient? HomeTenantClient = null)
{
    /// <summary>
    ///     Resolves the access token (including lazy refresh) and builds a Bot client.
    /// </summary>
    public static async Task<BotClientContext> TryBuildAsync(McpServer server, string? tenantIdParam) =>
        await TryBuildAsync(server, tenantIdParam, null);

    /// <summary>
    ///     As <see cref="TryBuildAsync(McpServer,string?)" />; with <paramref name="methodTargetTenantId" /> (or, with
    ///     <paramref name="methodsForResolvedTenant" />, the resolved tenant of the call) also the
    ///     <see cref="HomeTenantClient" /> when that tenant is the caller's home tenant (AB#10948).
    /// </summary>
    public static async Task<BotClientContext> TryBuildAsync(McpServer server, string? tenantIdParam,
        string? methodTargetTenantId, bool methodsForResolvedTenant = false)
    {
        try
        {
            var tenantResolver = server.Services!.GetRequiredService<ITenantResolutionService>();
            var tenantId = tenantResolver.ResolveTenantId(tenantIdParam);

            // AB#9729: an agent acts only in its own tenant. The home token below would carry the agent's exchanged
            // token to {tenantId}/v1/jobs/… of any tenant, so the MCP side refuses a foreign tenant here as well.
            var caller = McpCallerPrincipal.FromServer(server);
            if (caller?.HasAgentScope == true &&
                !string.Equals(tenantId, caller.TenantId, StringComparison.OrdinalIgnoreCase))
            {
                return new BotClientContext(null, null, Constants.AgentOtherTenantError(tenantId));
            }

            // Use the home/session token; the resolved tenantId travels as an SDK call parameter.
            // Deliberately no cross-tenant exchange here (AB#4338) — but note the reason changed with
            // AB#5060. It used to be that bot was not tenant-routed at all, so the middleware had no
            // route tenant and nothing gated the call. That is no longer true: the five job verbs
            // (dump, fixup, archive export/import, restore) now post to {tenantId}/v1/jobs/… and the
            // gate does check them. The home token is still the right one anyway, because the case
            // these routes were added for — an administrator acting on a child tenant — is exactly
            // what [AllowParentTenantAdministration] admits for a *user* token bearing the parent's
            // tenant_id. Exchanging to the target tenant would present the call as native to it and
            // route around that design, and it would still fail for a tenant the user has no claim
            // on. What legitimately changes is that a cross-tenant call with no ancestor relation is
            // now refused instead of silently executed. Everything else on this client (job status,
            // download, log level) stays on system/v1 and remains ungated.
            // AB#5036: a stored session token that does not belong to the request principal is refused
            // with its own message instead of being silently swapped for the request's bearer.
            var token = await McpSessionContext.ResolveAccessTokenAsync(server);
            if (token.Error != null || token.AccessToken == null)
            {
                return new BotClientContext(null, null, token.Error ?? Constants.NotAuthenticatedError);
            }

            var accessToken = token.AccessToken;

            var factory = server.Services!.GetRequiredService<IOctoServiceClientFactory>();
            if (methodsForResolvedTenant)
            {
                methodTargetTenantId = tenantId;
            }

            var homeTenantClient = !string.IsNullOrWhiteSpace(methodTargetTenantId) &&
                                   string.Equals(JwtClaimReader.TryReadTenantId(accessToken), methodTargetTenantId,
                                       StringComparison.OrdinalIgnoreCase)
                ? factory.CreateTenantClient(methodTargetTenantId!, accessToken)
                : null;
            return new BotClientContext(WithDeprecationLog(server, factory.CreateBotClient(accessToken)), tenantId,
                null, homeTenantClient);
        }
        catch (Exception ex)
        {
            return new BotClientContext(null, null, ErrorTextRedactor.Redact(ex.Message));
        }
    }

    /// <summary>
    ///     Builds a Bot client for system-scoped calls (<c>system/v1/…</c>) that do not need a tenant, e.g.
    ///     the all-tenant secret sweep (AB#5543). Skips tenant resolution, so it also works on the tenantless
    ///     <c>/mcp</c> endpoint; the service itself enforces the system-tenant gate. <see cref="TenantId" />
    ///     is <c>null</c>.
    /// </summary>
    public static async Task<BotClientContext> TryBuildSystemAsync(McpServer server)
    {
        try
        {
            var token = await McpSessionContext.ResolveAccessTokenAsync(server);
            if (token.Error != null || token.AccessToken == null)
            {
                return new BotClientContext(null, null, token.Error ?? Constants.NotAuthenticatedError);
            }

            var factory = server.Services!.GetRequiredService<IOctoServiceClientFactory>();
            return new BotClientContext(WithDeprecationLog(server, factory.CreateBotClient(token.AccessToken)), null,
                null);
        }
        catch (Exception ex)
        {
            return new BotClientContext(null, null, ErrorTextRedactor.Redact(ex.Message));
        }
    }

    /// <summary>
    ///     AB#10948: logs one warning per deprecated bot endpoint a tool call uses (the job status
    ///     <c>GET system/v1/jobs</c> of a job without an operation handle, or a download that fell back to
    ///     <c>system/v1/jobs/download</c>). The client is created per tool call, so the warning comes once per call; it names
    ///     the endpoint and the reason, never a tenant, job id or token.
    /// </summary>
    internal static IBotServicesClient WithDeprecationLog(McpServer server, IBotServicesClient client)
    {
        var logger = server.Services?.GetService<ILoggerFactory>()?.CreateLogger<BotClientContext>();
        if (logger == null)
        {
            return client;
        }

        var reported = new HashSet<string>(StringComparer.Ordinal);
        client.DeprecatedEndpointUsed += (_, e) =>
        {
            lock (reported)
            {
                if (!reported.Add(e.Endpoint))
                {
                    return;
                }
            }

            logger.LogWarning("{Deprecation}", e.ToString());
        };
        return client;
    }
}
