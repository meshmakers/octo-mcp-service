using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.CkModelCatalog;

namespace Meshmakers.Octo.Backend.McpServices.Models;

/// <summary>Common envelope for asset-management tool responses.</summary>
public class AssetResponse
{
    /// <summary>True when the underlying service call succeeded.</summary>
    public bool IsSuccess { get; set; }

    /// <summary>Error message when <see cref="IsSuccess"/> is false.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>
    ///     Stable error code of the service answer when <see cref="IsSuccess"/> is false, e.g.
    ///     <c>DataModelManagementRequired</c> (AB#8529: the caller lacks the tenant role <c>DataModelManagement</c>).
    /// </summary>
    public string? ErrorCode { get; set; }

    /// <summary>Optional human-readable status message.</summary>
    public string? Message { get; set; }

    /// <summary>Tenant the operation was executed against.</summary>
    public string? TenantId { get; set; }
}

/// <summary>Response of list_blueprints.</summary>
public class ListBlueprintsResponse : AssetResponse
{
    /// <summary>Catalog list page returned by the asset service.</summary>
    public BlueprintCatalogListResponseDto? Catalog { get; set; }
}

/// <summary>Response of install_blueprint.</summary>
public class InstallBlueprintResponse : AssetResponse
{
    /// <summary>Apply result returned by the asset service.</summary>
    public BlueprintApplyResultDto? Result { get; set; }
}

/// <summary>Response of get_blueprint_history.</summary>
public class BlueprintHistoryResponse : AssetResponse
{
    /// <summary>Chronological history items.</summary>
    public List<BlueprintHistoryItemDto> History { get; set; } = [];

    /// <summary>Total number of history items.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Response of get_blueprint_update_info.</summary>
public class BlueprintUpdateInfoResponse : AssetResponse
{
    /// <summary>Update info payload.</summary>
    public BlueprintUpdateInfoDto? UpdateInfo { get; set; }
}

/// <summary>Response of preview_blueprint_update.</summary>
public class BlueprintUpdatePreviewResponse : AssetResponse
{
    /// <summary>Preview payload.</summary>
    public BlueprintUpdatePreviewDto? Preview { get; set; }
}

/// <summary>Response of update_blueprint.</summary>
public class UpdateBlueprintResponse : AssetResponse
{
    /// <summary>Target version that was applied.</summary>
    public string? TargetVersion { get; set; }

    /// <summary>Whether the call was a dry run.</summary>
    public bool DryRun { get; set; }

    /// <summary>
    ///     Update result returned by the asset service (AB#7991): counts, warnings and the archive activations
    ///     (activated, skipped with a reason, failed, backfill job per new rollup). Null when the call failed.
    /// </summary>
    public BlueprintUpdateResultDto? Result { get; set; }
}

/// <summary>Response of list_blueprint_snapshots.</summary>
public class ListBlueprintSnapshotsResponse : AssetResponse
{
    /// <summary>The snapshots, newest first, without their entities.</summary>
    public List<BlueprintSnapshotDto> Snapshots { get; set; } = [];

    /// <summary>Number of snapshots.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Response of get_blueprint_snapshot.</summary>
public class BlueprintSnapshotResponse : AssetResponse
{
    /// <summary>The snapshot with one page of its entities.</summary>
    public BlueprintSnapshotDetailsDto? Snapshot { get; set; }

    /// <summary>True when more entities follow this page.</summary>
    public bool HasMore { get; set; }

    /// <summary>The <c>skip</c> of the next page; null on the last one.</summary>
    public int? NextSkip { get; set; }
}

/// <summary>Response of list_blueprint_installations.</summary>
public class ListBlueprintInstallationsResponse : AssetResponse
{
    /// <summary>Blueprints currently installed on the tenant.</summary>
    public List<BlueprintInstallationDto> Installations { get; set; } = [];

    /// <summary>Total number of installations.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Response of uninstall_blueprint.</summary>
public class UninstallBlueprintResponse : AssetResponse
{
    /// <summary>Uninstall result.</summary>
    public BlueprintUninstallResultDto? Result { get; set; }
}

/// <summary>Response of preview_blueprint_uninstall (AB#9034).</summary>
public class PreviewBlueprintUninstallResponse : AssetResponse
{
    /// <summary>Dry-run result; its entity lists are cut at <c>MaxPreviewEntities</c>.</summary>
    public BlueprintUninstallResultDto? Result { get; set; }

    /// <summary>Entities the uninstall would delete (complete count).</summary>
    public int DeletedCount { get; set; }

    /// <summary>Tenant-owned entities the uninstall would keep (complete count).</summary>
    public int KeptCount { get; set; }

    /// <summary>True when a list in <see cref="Result" /> was cut.</summary>
    public bool Truncated { get; set; }
}

/// <summary>Response of list_ck_catalogs.</summary>
public class ListCkCatalogsResponse : AssetResponse
{
    /// <summary>Catalog sources configured for the asset service.</summary>
    public List<CkModelCatalogDto> Catalogs { get; set; } = [];

    /// <summary>Total number of catalogs.</summary>
    public int TotalCount { get; set; }
}

/// <summary>Response of list_ck_catalog_models.</summary>
public class ListCkCatalogModelsResponse : AssetResponse
{
    /// <summary>Catalog model list page returned by the asset service.</summary>
    public CkModelCatalogListResponseDto? Models { get; set; }
}

/// <summary>Response of get_ck_catalog_model_types (AB#9370).</summary>
public class CkCatalogModelTypesResponse : AssetResponse
{
    /// <summary>One page of the catalog model's types, with the association roles and enums the page uses.</summary>
    public CkCatalogModelTypesResponseDto? Model { get; set; }
}

/// <summary>Response of get_ck_library_status.</summary>
public class CkLibraryStatusResponse : AssetResponse
{
    /// <summary>Merged installed-vs-catalog status payload.</summary>
    public CkModelLibraryStatusResponseDto? Status { get; set; }
}

/// <summary>Response of get_ck_index_states. The counts cover the whole selection, not only the returned page.</summary>
public class CkIndexStatesResponse : AssetResponse
{
    /// <summary>Number of selected CK types that were checked (types of Available models).</summary>
    public int EvaluatedTypeCount { get; set; }

    /// <summary>Number of indexes these types declare.</summary>
    public int DeclaredIndexCount { get; set; }

    /// <summary>Number of declared indexes the database holds.</summary>
    public int AppliedCount { get; set; }

    /// <summary>Number of declared indexes whose last build failed.</summary>
    public int FailedCount { get; set; }

    /// <summary>Number of declared indexes the database does not hold, without a recorded failure.</summary>
    public int MissingCount { get; set; }

    /// <summary>Number of declared indexes without a known state because the indexes of a collection could not be read.</summary>
    public int UnknownCount { get; set; }

    /// <summary>Number of declared indexes no collection needs yet.</summary>
    public int NoCollectionCount { get; set; }

    /// <summary>
    ///     False when the indexes of a collection could not be read: more can be failed or missing than reported, also when
    ///     <see cref="UnknownCount" /> is 0.
    /// </summary>
    public bool AllCollectionsRead { get; set; }

    /// <summary>One page of the listed indexes; <c>state</c> is never null here (<c>unknown</c>, <c>noCollection</c>).</summary>
    public List<CkIndexStateItemDto> Items { get; set; } = [];

    /// <summary>Number of listed indexes over all pages.</summary>
    public int TotalCount { get; set; }

    /// <summary>True when more indexes follow this page.</summary>
    public bool HasMore { get; set; }
}

/// <summary>Response of check_ck_dependencies.</summary>
public class CkDependenciesResponse : AssetResponse
{
    /// <summary>Resolved dependency tree.</summary>
    public BatchDependencyResolutionResponseDto? Resolution { get; set; }
}

/// <summary>Response of check_ck_upgrade.</summary>
public class CkUpgradeCheckResponse : AssetResponse
{
    /// <summary>Pre-flight check payload.</summary>
    public UpgradeCheckResponseDto? Check { get; set; }
}

/// <summary>Response of import_ck_from_catalog and fix_all_ck_models.</summary>
public class CkImportResponse : AssetResponse
{
    /// <summary>Models that will be imported (resolved including dependencies).</summary>
    public List<string> ModelsToImport { get; set; } = [];

    /// <summary>Job ID of the batch import that imports all models. Poll separately to track completion.</summary>
    public string? JobId { get; set; }
}

/// <summary>Response of refresh_blueprint_catalogs (AB#9182).</summary>
public class RefreshBlueprintCatalogsResponse : AssetResponse
{
    /// <summary>Name of the catalog that was refreshed, or null for "all".</summary>
    public string? CatalogName { get; set; }

    /// <summary>
    ///     Per-catalog result as the asset repository reports it (<c>Refreshed</c>, <c>Skipped</c> or <c>Failed</c>,
    ///     with a message). Also set when <see cref="AssetResponse.IsSuccess" /> is false because a catalog failed.
    /// </summary>
    public List<BlueprintCatalogRefreshResultDto>? Results { get; set; }

    /// <summary>Number of catalogs with status <c>Refreshed</c>.</summary>
    public int RefreshedCount { get; set; }

    /// <summary>Number of catalogs with status <c>Skipped</c>.</summary>
    public int SkippedCount { get; set; }

    /// <summary>Number of catalogs with status <c>Failed</c>.</summary>
    public int FailedCount { get; set; }
}

/// <summary>Response of refresh_ck_catalogs.</summary>
public class RefreshCkCatalogsResponse : AssetResponse
{
    /// <summary>Name of the catalog that was refreshed, or null for "all".</summary>
    public string? CatalogName { get; set; }
}
