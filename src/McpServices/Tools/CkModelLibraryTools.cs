using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     CK model library and catalog management tools. Mirrors octo-cli CkModelLibraries commands.
///     Import operations enqueue background jobs and return their IDs — poll separately for completion.
/// </summary>
[McpServerToolType]
public sealed class CkModelLibraryTools
{
    /// <summary>List the catalog sources configured for the asset service.</summary>
    [McpServerTool(Name = "list_ck_catalogs")]
    [Description("List CK model catalog sources configured for the asset service. Equivalent to octo-cli ListCatalogs.")]
    public static async Task<ListCkCatalogsResponse> ListCatalogs(
        McpServer server,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new ListCkCatalogsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var catalogs = await ctx.Client!.GetCkModelCatalogsAsync();
            return new ListCkCatalogsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Catalogs = catalogs,
                TotalCount = catalogs.Count,
                Message = catalogs.Count == 0 ? "No catalogs configured." : $"{catalogs.Count} catalog(s)."
            };
        }
        catch (Exception ex)
        {
            return new ListCkCatalogsResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>List models available in the catalog(s), with optional filter.</summary>
    [McpServerTool(Name = "list_ck_catalog_models")]
    [Description(
        "List models available in the catalog(s), optionally filtered by catalog name or search term. Paginated. " +
        "Equivalent to octo-cli ListCatalogModels.")]
    public static async Task<ListCkCatalogModelsResponse> ListCatalogModels(
        McpServer server,
        [Description("Optional catalog name filter.")] string? catalogName = null,
        [Description("Optional search term.")] string? searchTerm = null,
        [Description("Skip offset for pagination.")] int skip = 0,
        [Description("Page size (default 100).")] int take = 100,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new ListCkCatalogModelsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var result = await ctx.Client!.ListCkModelCatalogModelsAsync(catalogName, searchTerm, skip, take);
            return new ListCkCatalogModelsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Models = result,
                Message = $"Returned {result.Items.Count} of {result.TotalCount} model(s)."
            };
        }
        catch (Exception ex)
        {
            return new ListCkCatalogModelsResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Error code when the asset service has no catalog-types route yet (404 without problem code).</summary>
    public const string CatalogModelTypesUnsupported = "CkCatalogModelTypesUnsupported";

    /// <summary>
    ///     AB#9370: read the types, attributes, enums and association roles of a catalog CK model version without
    ///     importing it. Read-only; one bounded page.
    /// </summary>
    [McpServerTool(Name = "get_ck_catalog_model_types")]
    [McpRisk(McpRiskLevel.Low)]
    [Description(
        "Read the types (with attributes and outbound associations), the association roles and the enums of a CK " +
        "model version in a catalog WITHOUT importing it into the tenant - use it to check whether a public kit " +
        "(e.g. Basic-2.7.0) already has a fitting type before you build your own model. Nothing is written. " +
        "One page of types sorted by type id: 'filter' matches type id, description or attribute names " +
        "(case-insensitive); 'take' is capped at 50 by the server. Attributes defined in a dependency (e.g. System) " +
        "have no valueType here. Errors carry ErrorCode CkCatalogNotFound, CkCatalogModelNotFound, InvalidCkModelId, " +
        "or CkCatalogModelTypesUnsupported (the asset service is too old for this read). Find catalogs and model " +
        "versions with list_ck_catalogs and list_ck_catalog_models.")]
    public static async Task<CkCatalogModelTypesResponse> GetCatalogModelTypes(
        McpServer server,
        [Description("Catalog name, e.g. PublicGitHubCatalog (see list_ck_catalogs).")] string catalogName,
        [Description("Model id with version, e.g. Basic-2.7.0 (see list_ck_catalog_models).")] string modelId,
        [Description("Optional text the type id, description or an attribute name must contain, e.g. location.")]
        string? filter = null,
        [Description("Types to skip (paging).")] int skip = 0,
        [Description("Page size (default 20, max 50).")] int take = 20,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(catalogName) || string.IsNullOrWhiteSpace(modelId))
        {
            return new CkCatalogModelTypesResponse
            {
                IsSuccess = false, ErrorMessage = "catalogName and modelId are required."
            };
        }

        // The SDK escapes '/' in these route segments but lets '.' and '..' through; accept one safe segment only.
        foreach (var (name, value) in new[] { ("catalogName", catalogName), ("modelId", modelId) })
        {
            if (!RouteSegment.IsSafe(value))
            {
                return new CkCatalogModelTypesResponse
                {
                    IsSuccess = false, ErrorCode = BlueprintTools.InvalidRouteSegment,
                    ErrorMessage = RouteSegment.Refusal(name)
                };
            }
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new CkCatalogModelTypesResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var page = await ctx.Client!.GetCkCatalogModelTypesAsync(catalogName, modelId, filter, skip, take);
            var more = page.Skip + page.Types.Count < page.TotalCount;
            return new CkCatalogModelTypesResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Model = page,
                Message = $"Returned {page.Types.Count} of {page.TotalCount} matching type(s) " +
                          $"({page.ModelTypeCount} in {page.ModelId}); not imported." +
                          (more ? $" More: skip={page.Skip + page.Types.Count}." : "")
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            var code = problem.Code;
            if (code == null && ex is ServiceClientResultException { HttpStatusCode: System.Net.HttpStatusCode.NotFound })
            {
                code = CatalogModelTypesUnsupported;
            }

            return new CkCatalogModelTypesResponse
            {
                IsSuccess = false,
                ErrorCode = code,
                ErrorMessage = code == CatalogModelTypesUnsupported
                    ? "The asset service does not offer the catalog model types read (update the platform); nothing was imported."
                    : problem.Message
            };
        }
    }

    /// <summary>Refresh catalog caches (specific catalog or all).</summary>
    [McpServerTool(Name = "refresh_ck_catalogs")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description("Refresh CK model catalog caches. Equivalent to octo-cli RefreshCatalogs. " +
        "Requires the tenant role DataModelManagement (AB#8529); without it the call fails with ErrorCode " +
        "DataModelManagementRequired.")]
    public static async Task<RefreshCkCatalogsResponse> RefreshCatalogs(
        McpServer server,
        [Description("Optional catalog name. If omitted, all catalogs are refreshed.")] string? catalogName = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new RefreshCkCatalogsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            await ctx.Client!.RefreshCkModelCatalogsAsync(catalogName);
            return new RefreshCkCatalogsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                CatalogName = catalogName,
                Message = catalogName == null
                    ? "All catalogs refreshed."
                    : $"Catalog '{catalogName}' refreshed."
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            return new RefreshCkCatalogsResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
        }
    }

    /// <summary>Get the merged installed-vs-catalog library status for the tenant.</summary>
    [McpServerTool(Name = "get_ck_library_status")]
    [Description(
        "Get the merged library status for the tenant: installed CK models with their catalog availability and " +
        "update flags. failedIndexCount and missingIndexCount say how many indexes the installed model declares that " +
        "failed or are missing in the database (get_ck_index_states lists them); null means NOT KNOWN, never " +
        "none. They change neither modelState nor needsAction. Equivalent to octo-cli LibraryStatus.")]
    public static async Task<CkLibraryStatusResponse> GetLibraryStatus(
        McpServer server,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new CkLibraryStatusResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var status = await ctx.Client!.GetLibraryStatusAsync(ctx.TenantId!);
            return new CkLibraryStatusResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Status = status,
                Message =
                    $"{status.Items.Count} model(s), {status.ModelsNeedingActionCount} need action." + IndexSummary(status.Items)
            };
        }
        catch (Exception ex)
        {
            return new CkLibraryStatusResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>What the index counters of the installed, Available models say; empty when every index is applied.</summary>
    private static string IndexSummary(List<CkModelLibraryStatusItemDto> items)
    {
        var evaluated = items.Where(i => i is { InstalledVersion: not null, ModelState: "Available" }).ToList();
        var affected = evaluated.Count(i => i.FailedIndexCount > 0 || i.MissingIndexCount > 0);
        var unknown = evaluated.Count(i => i.FailedIndexCount == null || i.MissingIndexCount == null);
        return (affected > 0 ? $" {affected} with failed or missing indexes (get_ck_index_states lists them)." : "") +
               (unknown > 0
                   ? $" The indexes of {unknown} model(s) are not (all) known: they could not be read, or the asset " +
                     "repository is too old to report them."
                   : "");
    }

    /// <summary>Error code when the asset service has no route for the index states yet.</summary>
    public const string IndexStatesUnsupported = "CkIndexStatesUnsupported";

    /// <summary>Error code when no type matched, so nothing was checked.</summary>
    public const string NoTypeEvaluated = "NoTypeEvaluated";

    /// <summary>Largest page of get_ck_index_states.</summary>
    private const int MaxIndexStatePage = 1000;

    /// <summary>List the declared indexes of the tenant that failed, are missing or have no known state.</summary>
    [McpServerTool(Name = "get_ck_index_states")]
    [McpRisk(McpRiskLevel.Low)]
    [Description(
        "List which indexes the CK types of the tenant declare and whether the database holds them. A failed index " +
        "build does not fail a model import, so a unique index can be missing without anyone noticing. States: applied, " +
        "failed (with errorText), missing, unknown (the indexes of a collection could not be read), noCollection (no " +
        "collection stores the type yet). By default only failed, missing and unknown ones are listed. The indexes are " +
        "fine only when failedCount and missingCount are 0 AND allCollectionsRead is true. Errors carry ErrorCode " +
        "NoTypeEvaluated (misspelled name, a model name with a version, or a model that is not Available: nothing was " +
        "checked) or CkIndexStatesUnsupported (the asset service is too old). Repair: clean duplicates for a failed " +
        "unique index, then import a NEW version of the CK model; importing the installed version again builds no index. " +
        "Read-only. Equivalent to octo-cli GetIndexStates.")]
    public static async Task<CkIndexStatesResponse> GetIndexStates(
        McpServer server,
        [Description("Only types of this model, name without version, case-sensitive, e.g. Energy.")]
        string? modelName = null,
        [Description("Only this type, without the model version, e.g. Energy/MeteringPoint.")] string? ckTypeId = null,
        [Description("List every declared index, also the applied ones.")] bool includeAll = false,
        [Description("Listed indexes to skip (paging).")] int skip = 0,
        [Description("Page size (default 100, max 1000).")] int take = 100,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (skip < 0 || take is < 1 or > MaxIndexStatePage)
        {
            return new CkIndexStatesResponse
            {
                IsSuccess = false,
                ErrorMessage = $"skip must not be negative and take must be between 1 and {MaxIndexStatePage}."
            };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new CkIndexStatesResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            // Without a state filter: no filter value selects the indexes whose state is not known.
            var states = await ctx.Client!.GetIndexStatesAsync(ctx.TenantId!, modelName, ckTypeId);
            if (states.EvaluatedTypeCount == 0)
            {
                return new CkIndexStatesResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ErrorCode = NoTypeEvaluated,
                    ErrorMessage = "No type was checked: no type of an Available model matches. Names are case-sensitive, " +
                                   "and a model name carries no version; get_ck_library_status shows the state of the models."
                };
            }

            var allRead = states.UnknownCount == 0 && !states.Items.Exists(i => i.HasUnreadCollection);
            foreach (var item in states.Items)
            {
                item.State = item.EffectiveState;
                item.AffectedCollections.ForEach(c => c.State ??= CkIndexStateNames.Unknown);
            }

            int Count(string state) => states.Items.Count(i => i.State == state);
            var listed = includeAll
                ? states.Items
                : states.Items.Where(i => i.State is not (CkIndexStateNames.Applied or CkIndexStateNames.NoCollection))
                    .ToList();
            var page = listed.Skip(skip).Take(take).ToList();
            var hasMore = skip + (long)page.Count < listed.Count;
            return new CkIndexStatesResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                EvaluatedTypeCount = states.EvaluatedTypeCount,
                DeclaredIndexCount = states.Items.Count,
                AppliedCount = Count(CkIndexStateNames.Applied),
                FailedCount = states.FailedCount,
                MissingCount = states.MissingCount,
                UnknownCount = states.UnknownCount,
                NoCollectionCount = Count(CkIndexStateNames.NoCollection),
                AllCollectionsRead = allRead,
                Items = page,
                TotalCount = listed.Count,
                HasMore = hasMore,
                Message = $"{states.FailedCount} failed, {states.MissingCount} missing, {states.UnknownCount} unknown of " +
                          $"{states.Items.Count} index(es) declared by {states.EvaluatedTypeCount} type(s)." +
                          (allRead
                              ? ""
                              : " The indexes of at least one collection could not be read: more can be failed or missing.") +
                          (hasMore ? $" More: skip={skip + page.Count}." : "")
            };
        }
        catch (CkIndexStatesUnsupportedException ex)
        {
            return new CkIndexStatesResponse
            {
                IsSuccess = false, TenantId = ctx.TenantId, ErrorCode = IndexStatesUnsupported, ErrorMessage = ex.Message
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            return new CkIndexStatesResponse
            {
                IsSuccess = false, TenantId = ctx.TenantId, ErrorCode = problem.Code, ErrorMessage = problem.Message
            };
        }
    }

    /// <summary>Resolve dependencies for one catalog model.</summary>
    [McpServerTool(Name = "check_ck_dependencies")]
    [Description(
        "Resolve dependencies for a catalog model. Returns the ordered import list and dependency trees. " +
        "Equivalent to octo-cli CheckDependencies.")]
    public static async Task<CkDependenciesResponse> CheckDependencies(
        McpServer server,
        [Description("Catalog name.")] string catalogName,
        [Description("Model ID (e.g. 'Industry.Energy-2.0.0').")] string modelId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(catalogName) || string.IsNullOrWhiteSpace(modelId))
        {
            return new CkDependenciesResponse
            {
                IsSuccess = false,
                ErrorMessage = "catalogName and modelId are required."
            };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new CkDependenciesResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var result = await ctx.Client!.ResolveDependenciesBatchAsync(ctx.TenantId!,
                [new ImportFromCatalogRequestDto { CatalogName = catalogName, ModelId = modelId }]);

            return new CkDependenciesResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Resolution = result,
                Message =
                    $"Dependency resolution for '{modelId}': {result.ModelsToImport.Count} model(s) would be imported."
            };
        }
        catch (Exception ex)
        {
            return new CkDependenciesResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Pre-flight upgrade/migration check for a catalog model.</summary>
    [McpServerTool(Name = "check_ck_upgrade")]
    [Description(
        "Pre-flight check for upgrading/migrating an installed CK model from a catalog version. Reports whether " +
        "an upgrade is needed, whether a migration path exists, and whether breaking changes are involved. " +
        "Equivalent to octo-cli CheckUpgrade.")]
    public static async Task<CkUpgradeCheckResponse> CheckUpgrade(
        McpServer server,
        [Description("Catalog name.")] string catalogName,
        [Description("Model ID (target version).")] string modelId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(catalogName) || string.IsNullOrWhiteSpace(modelId))
        {
            return new CkUpgradeCheckResponse
            {
                IsSuccess = false,
                ErrorMessage = "catalogName and modelId are required."
            };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new CkUpgradeCheckResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var check = await ctx.Client!.CheckUpgradeAsync(ctx.TenantId!,
                new ImportFromCatalogRequestDto { CatalogName = catalogName, ModelId = modelId });

            return new CkUpgradeCheckResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Check = check,
                Message = check.UpgradeNeeded
                    ? $"Upgrade needed: {check.InstalledVersion ?? "(none)"} → {check.TargetVersion}" +
                      (check.HasBreakingChanges ? " (BREAKING CHANGES)" : string.Empty)
                    : "No upgrade required."
            };
        }
        catch (Exception ex)
        {
            return new CkUpgradeCheckResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Import a CK model with its dependencies from a catalog. Returns the job ID (no waiting).</summary>
    [McpServerTool(Name = "import_ck_from_catalog")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Import a CK model from a catalog including all dependencies (in dependency order). Returns the ID of the " +
        "enqueued batch import job — poll it separately to track completion. Equivalent to octo-cli ImportFromCatalog " +
        "without the -w wait flag. " +
        "Requires the tenant role DataModelManagement (AB#8529); without it the call fails with ErrorCode " +
        "DataModelManagementRequired.")]
    public static async Task<CkImportResponse> ImportFromCatalog(
        McpServer server,
        [Description("Catalog name.")] string catalogName,
        [Description("Model ID (e.g. 'Industry.Energy-2.0.0').")] string modelId,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(catalogName) || string.IsNullOrWhiteSpace(modelId))
        {
            return new CkImportResponse { IsSuccess = false, ErrorMessage = "catalogName and modelId are required." };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new CkImportResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var depResult = await ctx.Client!.ResolveDependenciesBatchAsync(ctx.TenantId!,
                [new ImportFromCatalogRequestDto { CatalogName = catalogName, ModelId = modelId }]);

            if (depResult.ModelsToImport.Count == 0)
            {
                return new CkImportResponse
                {
                    IsSuccess = true,
                    TenantId = ctx.TenantId,
                    Message = $"Nothing to import — '{modelId}' (with deps) is already up to date."
                };
            }

            var importResult = await ctx.Client.ImportFromCatalogBatchAsync(ctx.TenantId!,
                new ImportFromCatalogBatchRequestDto
                {
                    CatalogName = catalogName,
                    ModelIds = depResult.ModelsToImport
                });

            return new CkImportResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                ModelsToImport = depResult.ModelsToImport,
                JobId = importResult.JobId,
                Message =
                    $"Enqueued import job '{importResult.JobId}' for {depResult.ModelsToImport.Count} model(s)."
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            return new CkImportResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
        }
    }

    /// <summary>Import every CK model that needs update or fix. Destructive: requires confirm.</summary>
    [McpServerTool(Name = "fix_all_ck_models")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Find every installed CK model that needs an update or fix, resolve dependencies, and enqueue imports. " +
        "DESTRUCTIVE — modifies the installed model set. Requires confirm=true. Equivalent to octo-cli FixAll " +
        "without the -w wait flag. " +
        "Requires the tenant role DataModelManagement (AB#8529); without it the call fails with ErrorCode " +
        "DataModelManagementRequired.")]
    public static async Task<CkImportResponse> FixAllModels(
        McpServer server,
        [Description("Must be true to actually enqueue imports.")] bool confirm = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new CkImportResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var status = await ctx.Client!.GetLibraryStatusAsync(ctx.TenantId!);
            var actionModels = status.Items
                .Where(i => i.NeedsAction && !i.IsServiceManaged && i.IsCompatible &&
                            i.CatalogName != null && i.FullModelId != null)
                .ToList();

            if (actionModels.Count == 0)
            {
                return new CkImportResponse
                {
                    IsSuccess = true,
                    TenantId = ctx.TenantId,
                    Message = "All models are up to date. Nothing to do."
                };
            }

            var requests = actionModels
                .Select(m => new ImportFromCatalogRequestDto
                {
                    CatalogName = m.CatalogName!,
                    ModelId = m.FullModelId!
                })
                .ToList();

            var depResult = await ctx.Client.ResolveDependenciesBatchAsync(ctx.TenantId!, requests);

            if (depResult.ModelsToImport.Count == 0)
            {
                return new CkImportResponse
                {
                    IsSuccess = true,
                    TenantId = ctx.TenantId,
                    Message = "No models to import after dependency resolution."
                };
            }

            if (!confirm)
            {
                return new CkImportResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ModelsToImport = depResult.ModelsToImport,
                    ErrorMessage =
                        $"Refusing to import {depResult.ModelsToImport.Count} model(s) without confirm=true. " +
                        $"Models that would be imported: {string.Join(", ", depResult.ModelsToImport)}"
                };
            }

            var catalogName = requests[0].CatalogName;
            var importResult = await ctx.Client.ImportFromCatalogBatchAsync(ctx.TenantId!,
                new ImportFromCatalogBatchRequestDto
                {
                    CatalogName = catalogName,
                    ModelIds = depResult.ModelsToImport
                });

            return new CkImportResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                ModelsToImport = depResult.ModelsToImport,
                JobId = importResult.JobId,
                Message =
                    $"Enqueued fix-up import job '{importResult.JobId}' for " +
                    $"{depResult.ModelsToImport.Count} model(s) ({actionModels.Count} needed action)."
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            return new CkImportResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
        }
    }
}
