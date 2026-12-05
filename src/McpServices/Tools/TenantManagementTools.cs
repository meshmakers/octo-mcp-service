using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Sdk.ServiceClient.TenantLifecycle;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     Tenant lifecycle tools backed by the Asset Repository service.
///     Mirrors the octo-cli commands <c>GetTenants</c>, <c>Create</c> (CreateTenant) and <c>Delete</c> (DeleteTenant).
/// </summary>
[McpServerToolType]
public sealed class TenantManagementTools
{
    /// <summary>List child tenants of the resolved parent tenant.</summary>
    [McpServerTool(Name = "get_tenants")]
    [Description(
        "List all child tenants visible from the given parent tenant. Equivalent to the octo-cli GetTenants " +
        "command. Returns each child's tenant ID and database name. Requires access to the addressed parent " +
        "tenant itself (the token is exchanged for it).")]
    public static async Task<GetTenantsResponse> GetTenants(
        McpServer server,
        [Description("Parent tenant whose child tenants should be listed. If omitted, the tenant is resolved from the URL route.")]
        string? tenantId = null)
    {
        // AB#7282: the token is exchanged for the addressed (route/parent) tenant, never the home token.
        var target = await ResolveParentAndTokenAsync(server, tenantId);
        if (target.Error != null)
        {
            return new GetTenantsResponse
            {
                IsSuccess = false,
                ErrorMessage = target.Error
            };
        }

        var accessToken = target.AccessToken!;

        try
        {
            var resolvedParent = target.ParentTenantId!;

            var clientFactory = server.Services!.GetRequiredService<IOctoServiceClientFactory>();
            var assetClient = clientFactory.CreateAssetClient(resolvedParent, accessToken);

            var tenants = await assetClient.GetTenantsAsync();
            var list = tenants
                .Select(t => new TenantInfoDto { TenantId = t.TenantId, Database = t.Database })
                .ToList();

            return new GetTenantsResponse
            {
                IsSuccess = true,
                ParentTenantId = resolvedParent,
                Tenants = list,
                TotalCount = list.Count,
                Message = list.Count == 0
                    ? $"No child tenants found under '{resolvedParent}'."
                    : $"Found {list.Count} child tenant(s) under '{resolvedParent}'."
            };
        }
        catch (Exception ex)
        {
            return new GetTenantsResponse
            {
                IsSuccess = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>Read the aggregate feature-toggle status of the resolved tenant (AB#4884).</summary>
    [McpServerTool(Name = "get_tenant_features")]
    [Description(
        "Read the aggregate enabled-state of the four per-tenant capabilities: Stream Data (tenant flag plus the " +
        "instance-level kill switch), Communication, Reporting and AI Services. These are the same flags the " +
        "tenant delete/detach guard evaluates (AB#4255) - delete_tenant / detach_tenant are refused while any of " +
        "them is still enabled. Whether a capability's service is installed at all is NOT answered here (except " +
        "for Stream Data's instanceEnabled) - clients read that from the _configuration discovery document, where " +
        "an empty service URL means 'not installed'. Equivalent to GET {tenantId}/v1/features/status on the " +
        "asset repository.")]
    public static async Task<TenantFeaturesResponse> GetTenantFeatures(
        McpServer server,
        [Description("Tenant whose feature status should be read. Falls back to URL route.")]
        string? tenantId = null)
    {
        // The shared Services helper (not this class's private parent-scoped context): it exchanges the
        // session token for a tenant-scoped one (AB#4338), so a child tenant's flags are readable too.
        var ctx = await Services.AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new TenantFeaturesResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            // The tenant travels in the client's base URI; the SDK call itself takes no tenant argument.
            var features = await ctx.Client!.GetTenantFeaturesStatusAsync();

            static string State(bool? enabled) => enabled switch
            {
                true => "enabled",
                false => "disabled",
                null => "unreported"
            };

            return new TenantFeaturesResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Features = features,
                Message = $"Tenant '{ctx.TenantId}' features: " +
                          $"streamData tenant={State(features.StreamData?.TenantEnabled)} " +
                          $"(instance={State(features.StreamData?.InstanceEnabled)}), " +
                          $"communication={State(features.Communication?.TenantEnabled)}, " +
                          $"reporting={State(features.Reporting?.TenantEnabled)}, " +
                          $"aiServices={State(features.AiServices?.TenantEnabled)}."
            };
        }
        catch (Exception ex)
        {
            return new TenantFeaturesResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Create a new child tenant under the resolved parent tenant.</summary>
    [McpServerTool(Name = "create_tenant")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Create a new child tenant under the given parent tenant. Equivalent to the octo-cli CreateTenant command. " +
        "Note: unlike the CLI, this does NOT automatically provision the calling user as admin — call the identity " +
        "provisioning tools separately once those are exposed. With scratch=true (octo-cli Create --scratch) a " +
        "client-credentials caller becomes administrator of the tenant it creates. With starter=true (AB#9570) one call " +
        "leaves the tenant app-ready: create it, provision the calling user as its administrator, install_blueprint " +
        "System.Ai.Starter first (the newest in the catalogs; it brings System.Ai.Builder, the OctoMesh knowledge pages " +
        "and the builder agent), enable_communication (the platform enables it for the blueprint; the tool enables it " +
        "itself only when the platform did not in time), deploy_defaults (the default site and Mesh Adapter of a fresh " +
        "tenant, only what is Undeployed, never on a tenant whose Communication was on when this call installed the " +
        "starter), enable_ai, " +
        "default_spend_cap (AB#9572: the cluster's default monthly LLM cap, only when the parent is the system " +
        "tenant, else skipped with the reason and the tenant stays at key source None), then verify_ready checks that the builder agent, its mandate " +
        "and the knowledge page app-index are there (AB#9573). Every call returns within about 45 s (AB#10080): when the " +
        "steps need longer, the call returns success with inProgress=true, nextStep and the remaining steps pending - " +
        "call the tool again with the same childTenantId to continue. The tool waits only for Communication (bounded, " +
        "then enables it itself) and enables AI Services itself when the platform has not. starterSteps lists every " +
        "step with its outcome (done, skipped, failed, notRun, pending); on a " +
        "failure failedStep names the step, and calling the tool again with the same childTenantId completes the " +
        "remaining steps and skips the finished ones; an existing tenant is only resumed when an earlier starter call can " +
        "have left it so (the caller reaches it, and System.Ai.Starter is installed with no parked site, or it has no " +
        "blueprint installation besides the platform's five base blueprints and no deployment site), any other existing " +
        "tenant fails with 'exists'; after a failure at provision_admin run provision_current_user_as_admin with targetTenantId = the " +
        "child tenant, then call " +
        "again. A session token that would expire within 2 minutes is refreshed first; a request token the server " +
        "cannot refresh is refused before anything is created (re-authenticate). verify_ready " +
        "also reports the default site and adapter state and the LLM cap; without a cap the message says the tenant is " +
        "not app-ready for LLM use. starter=true needs a user " +
        "session: a client-credentials caller, or scratch=true, is refused before anything is created. Requires access to " +
        "the addressed parent tenant itself (the token is exchanged for it).")]
    public static async Task<CreateTenantResponse> CreateTenant(
        McpServer server,
        [Description("Identifier of the new child tenant (will be lower-cased).")]
        string childTenantId,
        [Description("Name of the MongoDB database backing the new tenant (will be lower-cased).")]
        string database,
        [Description("Parent tenant under which the child is created. If omitted, the tenant is resolved from the URL route.")]
        string? tenantId = null,
        [Description("Create the tenant as a scratch tenant (AB#7192): the client-credentials client of the parent that makes " +
                     "this call becomes administrator of the new tenant, so an agent can work in it and clean it up without a " +
                     "human login. Only accepted for a client-credentials token of the direct parent with TenantManagement " +
                     "(403 for a user session); the client must be flagged AutoProvisionInChildTenants. Default false.")]
        bool scratch = false,
        [Description("Make the tenant app-ready in the same call (AB#9570): administrator, Communication, AI Services and " +
                     "the starter blueprint System.Ai.Starter. Needs a user session; not with scratch. Default false.")]
        bool starter = false,
        [Description("With starter=true: the starter blueprint to install, e.g. 'System.Ai.Starter-1.0.0'. Default: the " +
                     "newest System.Ai.Starter in the tenant's blueprint catalogs.")]
        string? starterBlueprintId = null,
        CancellationToken cancellationToken = default)
    {
        // AB#10080: the starter's call budget counts from the start of the call.
        var callStartedAt = StarterTenantSequence.Clock.GetUtcNow();

        // AB#9570: refused before anything is created, so no half-provisioned tenant is left behind.
        if (starter && StarterTenantSequence.RefusalFor(server, scratch, starterBlueprintId) is { } starterRefusal)
        {
            return new CreateTenantResponse { IsSuccess = false, ErrorMessage = starterRefusal };
        }

        // AB#10080: the starter steps run for minutes with the caller's token; refresh it (or refuse) before anything is
        // created, so no tenant is left behind at provision_admin by a token that expires on the way.
        if (starter && await StarterTenantSequence.EnsureFreshSessionAsync(server, tenantId, cancellationToken) is
                { } staleToken)
        {
            return new CreateTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = $"starter=true: {staleToken}. Nothing was created."
            };
        }

        // AB#7282: the token is exchanged for the addressed (route/parent) tenant, never the home token.
        var target = await ResolveParentAndTokenAsync(server, tenantId);
        if (target.Error != null)
        {
            return new CreateTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = target.Error
            };
        }

        var accessToken = target.AccessToken!;

        if (string.IsNullOrWhiteSpace(childTenantId))
        {
            return new CreateTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = "childTenantId is required."
            };
        }

        if (string.IsNullOrWhiteSpace(database))
        {
            return new CreateTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = "database is required."
            };
        }

        try
        {
            var resolvedParent = target.ParentTenantId!;

            var clientFactory = server.Services!.GetRequiredService<IOctoServiceClientFactory>();
            var assetClient = clientFactory.CreateAssetClient(resolvedParent, accessToken);

            var normalizedChild = childTenantId.ToLowerInvariant();
            var normalizedDb = database.ToLowerInvariant();

            if (starter)
            {
                var starterResponse = new CreateTenantResponse();
                await StarterTenantSequence.RunAsync(server, assetClient, resolvedParent, normalizedChild, normalizedDb,
                    starterBlueprintId, starterResponse, cancellationToken, callStartedAt);
                return starterResponse;
            }

            if (scratch)
            {
                await assetClient.CreateTenantAsync(normalizedChild, normalizedDb, true);
            }
            else
            {
                await assetClient.CreateTenantAsync(normalizedChild, normalizedDb);
            }

            return new CreateTenantResponse
            {
                IsSuccess = true,
                ParentTenantId = resolvedParent,
                CreatedTenantId = normalizedChild,
                Database = normalizedDb,
                Message = $"Tenant '{normalizedChild}' (database '{normalizedDb}') created under '{resolvedParent}'" +
                          (scratch ? " as a scratch tenant: the calling client is its administrator once identity has set the " +
                                     "tenant up." : ".")
            };
        }
        catch (Exception ex)
        {
            return new CreateTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>Delete a child tenant. Destructive: requires <paramref name="confirm"/> to be true.</summary>
    [McpServerTool(Name = "delete_tenant")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Delete a child tenant. DESTRUCTIVE — requires confirm=true. Equivalent to the octo-cli DeleteTenant " +
        "command without the interactive confirmation prompt. Refused with a Conflict error while Stream Data, " +
        "Communication, Reporting or AI Services is still enabled for the child tenant; the error names them. " +
        "Check the current flags with get_tenant_features (tenantId=<child>). " +
        "Disable them first via disable_ai / disable_stream_data / disable_communication / disable_reporting " +
        "(tenantId=<child>, confirm=true) - or set disableFeatures=true (octo-cli Delete --disable-features, AB#7192), " +
        "which switches off every enabled capability with YOUR token for the child tenant and deletes the tenant " +
        "afterwards: the capability endpoints belong to the child's own administrator, so the session must hold (or be " +
        "able to exchange for) a token of the child with TenantManagement there. It works with a USER MCP session (provision " +
        "yourself as administrator of the child first, provision_current_user_as_admin); a client-credentials agent cannot " +
        "exchange its token and uses octo-cli Delete --disable-features instead. It reports what it disabled, never " +
        "deletes archives - activated archives keep Stream Data enabled, are listed in featuresStillEnabled and the " +
        "tenant is NOT deleted. Run dump_tenant beforehand if the data is still " +
        "needed. Answers a reason-free not-found error when the tenant is not a child of the parent. " +
        "Requires access to the addressed parent tenant itself (the token is exchanged for it).")]
    public static async Task<DeleteTenantResponse> DeleteTenant(
        McpServer server,
        [Description("Identifier of the child tenant to delete.")]
        string childTenantId,
        [Description("Must be set to true to actually perform the deletion. Without this, the call is rejected.")]
        bool confirm = false,
        [Description("Parent tenant under which the child lives. If omitted, the tenant is resolved from the URL route.")]
        string? tenantId = null,
        [Description("Switch off every capability the child has enabled (AI Services, Communication, Reporting, Stream Data) " +
                     "with the caller's token for the child, then delete it (AB#7192). Requires confirm=true. Default false.")]
        bool disableFeatures = false)
    {
        // AB#7282: the token is exchanged for the addressed (route/parent) tenant, never the home token.
        var target = await ResolveParentAndTokenAsync(server, tenantId);
        if (target.Error != null)
        {
            return new DeleteTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = target.Error
            };
        }

        var accessToken = target.AccessToken!;

        if (string.IsNullOrWhiteSpace(childTenantId))
        {
            return new DeleteTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = "childTenantId is required."
            };
        }

        if (!confirm)
        {
            return new DeleteTenantResponse
            {
                IsSuccess = false,
                ErrorMessage =
                    $"Refusing to delete tenant '{childTenantId}' without explicit confirmation. " +
                    "Call again with confirm=true to proceed."
            };
        }

        try
        {
            var resolvedParent = target.ParentTenantId!;

            var clientFactory = server.Services!.GetRequiredService<IOctoServiceClientFactory>();
            var assetClient = clientFactory.CreateAssetClient(resolvedParent, accessToken);

            var disabled = new List<string>();
            if (disableFeatures)
            {
                // Only a direct child of the resolved parent can be deleted from here; do not switch anything off in a
                // tenant that the delete below would refuse anyway.
                var children = await assetClient.GetTenantsAsync();
                if (children?.Any(t => string.Equals(t.TenantId, childTenantId, StringComparison.OrdinalIgnoreCase)) != true)
                {
                    return new DeleteTenantResponse
                    {
                        IsSuccess = false,
                        ParentTenantId = resolvedParent,
                        ErrorMessage = $"Tenant '{childTenantId}' was not found under '{resolvedParent}'. Nothing was disabled."
                    };
                }

                var refusal = await DisableChildFeaturesAsync(server, clientFactory, childTenantId, disabled);
                if (refusal != null)
                {
                    refusal.ParentTenantId = resolvedParent;
                    return refusal;
                }
            }

            await assetClient.DeleteTenantAsync(childTenantId);

            return new DeleteTenantResponse
            {
                IsSuccess = true,
                ParentTenantId = resolvedParent,
                DeletedTenantId = childTenantId,
                DisabledFeatures = disabled,
                Message = $"Tenant '{childTenantId}' deleted from '{resolvedParent}'." +
                          (disabled.Count > 0 ? $" Disabled before: {string.Join(", ", disabled)}." : string.Empty)
            };
        }
        catch (Exception ex)
        {
            return new DeleteTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = ex.Message
            };
        }
    }

    /// <summary>
    ///     <c>disableFeatures</c> of <c>delete_tenant</c> (AB#7192): reads which capabilities the child has enabled and
    ///     switches them off, all with the caller's token for the CHILD tenant - the capability endpoints belong to the
    ///     child's own administrator and refuse a token of the parent. Returns <c>null</c> when every enabled capability is
    ///     now disabled (the tenant can be deleted), otherwise the failure response; the names of what was disabled are
    ///     added to <paramref name="disabled" />.
    /// </summary>
    private static async Task<DeleteTenantResponse?> DisableChildFeaturesAsync(McpServer server,
        IOctoServiceClientFactory clientFactory, string childTenantId, List<string> disabled)
    {
        var session = await McpSessionContext.ResolveAccessTokenAsync(server, childTenantId);
        if (session.AccessToken == null)
        {
            return new DeleteTenantResponse
            {
                IsSuccess = false,
                ErrorMessage = $"disableFeatures needs a token for tenant '{childTenantId}': " +
                               (session.Error ?? Constants.NotAuthenticatedError) +
                               " The tenant was not deleted. A client-credentials session cannot exchange its token for a " +
                               "child tenant - disable the capabilities with a session of the child (a client-credentials " +
                               "token for the child, e.g. octo-cli Delete --disable-features) and delete again."
            };
        }

        var childToken = session.AccessToken;
        var status = await clientFactory.CreateAssetClient(childTenantId, childToken).GetTenantFeaturesStatusAsync();
        var report = await TenantFeatureDisabler.DisableEnabledAsync(status, new DelegateTenantFeatureSwitches(
            () => clientFactory.CreateAiClient(childTenantId, childToken).DisableAsync(childTenantId),
            () => clientFactory.CreateCommunicationClient(childTenantId, childToken).DisableAsync(childTenantId),
            () => clientFactory.CreateReportingClient(childTenantId, childToken).DisableAsync(childTenantId),
            () => clientFactory.CreateStreamDataClient(childTenantId, childToken).DisableAsync(childTenantId)));

        disabled.AddRange(report.Disabled.Select(TenantFeatureDisabler.DisplayName));
        if (report.AllDisabled)
        {
            return null;
        }

        var stillEnabled = report.Failed
            .Select(f => $"{TenantFeatureDisabler.DisplayName(f.Feature)}: {f.Error}")
            .ToList();
        return new DeleteTenantResponse
        {
            IsSuccess = false,
            DisabledFeatures = disabled,
            FeaturesStillEnabled = stillEnabled,
            ErrorMessage = $"Tenant '{childTenantId}' was not deleted: {string.Join("; ", stillEnabled)}. Activated " +
                           "archives are reported, never deleted by this tool - disable them with disable_archive (data is " +
                           "kept) or remove them with delete_archive (rollups before their source archive), then call " +
                           "delete_tenant again."
        };
    }

    /// <summary>Reset a child tenant to factory defaults. Destructive: requires confirm=true.</summary>
    [McpServerTool(Name = "clean_tenant")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Reset a child tenant to its initial state, deleting all data and resetting the construction kit to " +
        "system-only models. DESTRUCTIVE — requires confirm=true. " +
        "Requires access to the addressed parent tenant itself (the token is exchanged for it).")]
    public static Task<TenantOperationResponse> CleanTenant(
        McpServer server,
        [Description("Identifier of the child tenant to clean.")] string childTenantId,
        [Description("Must be true to actually clean. Without this, the call is rejected.")] bool confirm = false,
        [Description("Parent tenant context. Falls back to URL route.")] string? tenantId = null)
        => InvokeAsync(server, tenantId, childTenantId, confirm,
            requiredConfirm: true,
            confirmHint: "Refusing to clean tenant without confirm=true.",
            (client, child) => client.CleanTenantAsync(child),
            successMessage: child => $"Tenant '{child}' cleaned (reset to factory defaults).");

    /// <summary>Attach an existing database as a child tenant.</summary>
    [McpServerTool(Name = "attach_tenant")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Attach an existing database as a child tenant. The database must already exist; only the metadata " +
        "binding is created. Non-destructive. " +
        "Requires access to the addressed parent tenant itself (the token is exchanged for it).")]
    public static async Task<TenantOperationResponse> AttachTenant(
        McpServer server,
        [Description("Identifier of the child tenant to attach.")] string childTenantId,
        [Description("Name of the existing database to attach.")] string database,
        [Description("Parent tenant context. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await TryBuildContext(server, tenantId);
        if (ctx.Error != null)
        {
            return new TenantOperationResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        if (string.IsNullOrWhiteSpace(childTenantId) || string.IsNullOrWhiteSpace(database))
        {
            return new TenantOperationResponse
            {
                IsSuccess = false,
                ErrorMessage = "childTenantId and database are required."
            };
        }

        try
        {
            await ctx.Client!.AttachTenantAsync(childTenantId.ToLowerInvariant(), database.ToLowerInvariant());
            return new TenantOperationResponse
            {
                IsSuccess = true,
                ChildTenantId = childTenantId,
                ParentTenantId = ctx.ParentTenantId,
                Message = $"Tenant '{childTenantId}' attached to database '{database}' under '{ctx.ParentTenantId}'."
            };
        }
        catch (Exception ex)
        {
            return new TenantOperationResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Detach a child tenant without deleting its database.</summary>
    [McpServerTool(Name = "detach_tenant")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Detach a child tenant: removes the metadata binding but leaves the database intact. Non-destructive at " +
        "the data level; the tenant becomes invisible until re-attached. Refused with a Conflict error while " +
        "Stream Data, Communication, Reporting or AI Services is still enabled for the child tenant; the error " +
        "names them. Check the current flags with get_tenant_features (tenantId=<child>). " +
        "Disable them first via disable_stream_data / disable_communication / disable_reporting " +
        "(tenantId=<child>, confirm=true); AI Services has no MCP tool - run octo-cli DisableAi in a context of " +
        "the child tenant (UseContext or --context <name>). Run dump_tenant beforehand if the data is still " +
        "needed. Answers a reason-free not-found error when the tenant is not a child of the parent. " +
        "Requires access to the addressed parent tenant itself (the token is exchanged for it).")]
    public static Task<TenantOperationResponse> DetachTenant(
        McpServer server,
        [Description("Identifier of the child tenant to detach.")] string childTenantId,
        [Description("Parent tenant context. Falls back to URL route.")] string? tenantId = null)
        => InvokeAsync(server, tenantId, childTenantId, confirm: true,
            requiredConfirm: false,
            confirmHint: null,
            (client, child) => client.DetachTenantAsync(child),
            successMessage: child => $"Tenant '{child}' detached (database preserved).");

    /// <summary>Clear the cache of a child tenant. Destructive in performance terms; requires confirm.</summary>
    [McpServerTool(Name = "clear_tenant_cache")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Clear the in-memory caches of a child tenant. May cause temporary performance degradation while caches " +
        "re-warm. Requires confirm=true. " +
        "Requires access to the addressed parent tenant itself (the token is exchanged for it).")]
    public static Task<TenantOperationResponse> ClearTenantCache(
        McpServer server,
        [Description("Identifier of the child tenant whose cache should be cleared.")] string childTenantId,
        [Description("Must be true to actually clear. Without this, the call is rejected.")] bool confirm = false,
        [Description("Parent tenant context. Falls back to URL route.")] string? tenantId = null)
        => InvokeAsync(server, tenantId, childTenantId, confirm,
            requiredConfirm: true,
            confirmHint: "Refusing to clear tenant cache without confirm=true.",
            (client, child) => client.ClearTenantCacheAsync(child),
            successMessage: child => $"Cache cleared for tenant '{child}'.");

    /// <summary>Update the system construction-kit model of a child tenant.</summary>
    [McpServerTool(Name = "update_system_ck_model")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Update the system construction-kit model of a child tenant to the currently-published version. " +
        "Non-destructive but may affect entity validation behaviour. " +
        "Requires access to the addressed parent tenant itself (the token is exchanged for it).")]
    public static Task<TenantOperationResponse> UpdateSystemCkModel(
        McpServer server,
        [Description("Identifier of the child tenant to update.")] string childTenantId,
        [Description("Parent tenant context. Falls back to URL route.")] string? tenantId = null)
        => InvokeAsync(server, tenantId, childTenantId, confirm: true,
            requiredConfirm: false,
            confirmHint: null,
            (client, child) => client.UpdateSystemCkModelOfTenant(child),
            successMessage: child => $"System CK model updated for tenant '{child}'.");

    private record AssetClientContext(
        global::Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System.IAssetServicesClient? Client,
        string? ParentTenantId,
        string? Error);

    private static async Task<AssetClientContext> TryBuildContext(McpServer server, string? tenantId)
    {
        var target = await ResolveParentAndTokenAsync(server, tenantId);
        if (target.Error != null)
        {
            return new AssetClientContext(null, null, target.Error);
        }

        try
        {
            var factory = server.Services!.GetRequiredService<IOctoServiceClientFactory>();
            return new AssetClientContext(
                factory.CreateAssetClient(target.ParentTenantId!, target.AccessToken!), target.ParentTenantId, null);
        }
        catch (Exception ex)
        {
            return new AssetClientContext(null, null, ex.Message);
        }
    }

    private record ParentTarget(string? ParentTenantId, string? AccessToken, string? Error);

    /// <summary>
    ///     AB#7282: resolves the addressed (route/parent) tenant and the bearer for it. Under user-token
    ///     Enforce the asset-repo checks the token's tenant against the route tenant, so a caller whose home
    ///     is a different tenant needs the RFC 8693 exchange token for the parent (same path as octo-cli
    ///     AB#6836). A failed exchange surfaces the session error — it never falls back to the home token.
    /// </summary>
    private static async Task<ParentTarget> ResolveParentAndTokenAsync(McpServer server, string? tenantId)
    {
        string parent;
        try
        {
            var tenantResolver = server.Services!.GetRequiredService<ITenantResolutionService>();
            parent = tenantResolver.ResolveTenantId(tenantId);
        }
        catch (Exception ex)
        {
            return new ParentTarget(null, null, ex.Message);
        }

        // AB#5036: session.Error names the real reason (a stored token that is not the caller's, or a
        // failed exchange) instead of collapsing it into "Not authenticated".
        try
        {
            var session = await McpSessionContext.ResolveAccessTokenAsync(server, parent);
            if (session.AccessToken == null)
            {
                return new ParentTarget(parent, null, session.Error ?? Constants.NotAuthenticatedError);
            }

            return new ParentTarget(parent, session.AccessToken, null);
        }
        catch (Exception ex)
        {
            // Never throw out of a tool (e.g. identity unreachable during the exchange).
            return new ParentTarget(parent, null, ex.Message);
        }
    }

    private static async Task<TenantOperationResponse> InvokeAsync(
        McpServer server,
        string? tenantId,
        string childTenantId,
        bool confirm,
        bool requiredConfirm,
        string? confirmHint,
        Func<global::Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.System.IAssetServicesClient, string, Task> action,
        Func<string, string> successMessage)
    {
        if (string.IsNullOrWhiteSpace(childTenantId))
        {
            return new TenantOperationResponse { IsSuccess = false, ErrorMessage = "childTenantId is required." };
        }

        if (requiredConfirm && !confirm)
        {
            return new TenantOperationResponse { IsSuccess = false, ErrorMessage = confirmHint };
        }

        var ctx = await TryBuildContext(server, tenantId);
        if (ctx.Error != null)
        {
            return new TenantOperationResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            await action(ctx.Client!, childTenantId);
            return new TenantOperationResponse
            {
                IsSuccess = true,
                ChildTenantId = childTenantId,
                ParentTenantId = ctx.ParentTenantId,
                Message = successMessage(childTenantId)
            };
        }
        catch (Exception ex)
        {
            return new TenantOperationResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }
}
