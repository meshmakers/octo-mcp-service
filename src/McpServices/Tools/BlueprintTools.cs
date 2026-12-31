using System.ComponentModel;
using System.Net;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Sdk.ServiceClient;
using Meshmakers.Octo.Sdk.ServiceClient.AssetRepositoryServices.Blueprints;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     Tenant blueprint management tools. Mirrors octo-cli Blueprint commands (Phase 1 install + Phase 2a/3
///     update/uninstall lifecycle).
/// </summary>
[McpServerToolType]
public sealed class BlueprintTools
{
    /// <summary>Error code of refresh_blueprint_catalogs for an unknown catalog name (HTTP 404 of the service).</summary>
    public const string CatalogNotFoundCode = "CatalogNotFound";

    /// <summary>List blueprints available across configured catalogs.</summary>
    [McpServerTool(Name = "list_blueprints")]
    [Description(
        "List blueprints available across configured catalogs (paginated). Equivalent to octo-cli ListBlueprints.")]
    public static async Task<ListBlueprintsResponse> ListBlueprints(
        McpServer server,
        [Description("Skip offset for pagination.")] int skip = 0,
        [Description("Page size (default 100).")] int take = 100,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new ListBlueprintsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var result = await ctx.Client!.ListBlueprintsAsync(skip, take);
            return new ListBlueprintsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Catalog = result,
                Message = $"Returned {result.Items.Count} of {result.TotalCount} blueprint(s)."
            };
        }
        catch (Exception ex)
        {
            return new ListBlueprintsResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Apply a blueprint to the tenant.</summary>
    [McpServerTool(Name = "install_blueprint")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Apply a blueprint to the tenant for the first time. With force=true, re-applies seed data via upsert " +
        "(recovery path). The result lists the archives of the blueprint seed (activated, skipped with a reason, " +
        "failed, backfill job of new rollups) and the warnings. snapshots has one entry per installed blueprint the " +
        "install changed: its snapshot (get_blueprint_snapshot; the message says whether it holds the overwritten values) and " +
        "whether the change can be undone; snapshots null means NOT KNOWN, never yes. Empty: it changed none, or nothing is " +
        "saved here and there is no way back to values it overwrote. An install that cannot save the overwritten values stops with " +
        "ErrorCode BLUEPRINT_SNAPSHOT_FAILED or BLUEPRINT_SNAPSHOT_TOO_LARGE, a parallel update of the blueprint with " +
        "BLUEPRINT_UPDATE_RUNNING. Equivalent to octo-cli InstallBlueprint. " +
        "Requires the tenant role DataModelManagement (AB#8529); without it the call fails with ErrorCode " +
        "DataModelManagementRequired.")]
    public static async Task<InstallBlueprintResponse> InstallBlueprint(
        McpServer server,
        [Description("Blueprint ID (e.g. 'MyBlueprint-1.0.0').")] string blueprintId,
        [Description("Re-apply seed data via upsert. Effectively a recovery action.")] bool force = false,
        [Description("Run also when the overwritten values cannot be saved: there is then no way back to them. Set it only " +
                     "when the user has agreed to that.")]
        bool allowWithoutSnapshot = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(blueprintId))
        {
            return new InstallBlueprintResponse { IsSuccess = false, ErrorMessage = "blueprintId is required." };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new InstallBlueprintResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var result = allowWithoutSnapshot
                ? await ctx.Client!.ApplyBlueprintAsync(ctx.TenantId!, new BlueprintApplyRequestDto
                {
                    BlueprintId = blueprintId, Force = force, Snapshot = BlueprintSnapshotOptions.AllowWithout
                })
                : await ctx.Client!.ApplyBlueprintAsync(ctx.TenantId!, blueprintId, force);
            return new InstallBlueprintResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Result = result,
                Message = result.Success
                    ? $"Blueprint '{blueprintId}' applied (mode '{result.ApplicationMode}', " +
                      $"{result.SeedDataFilesApplied} seed file(s), {result.LoadedCkModels.Count} CK model(s))." +
                      DescribeSnapshots(result.Snapshots) +
                      DescribeOutcome(result.ArchiveActivations, result.Warnings)
                    : $"Blueprint '{blueprintId}' application reported Success=false."
            };
        }
        catch (BlueprintSnapshotException ex)
        {
            return new InstallBlueprintResponse
            {
                IsSuccess = false, TenantId = ctx.TenantId, ErrorCode = ex.Code, ErrorMessage = DescribeStopped(ex)
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            return new InstallBlueprintResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
        }
    }

    /// <summary>Return the application history of blueprints on this tenant.</summary>
    [McpServerTool(Name = "get_blueprint_history")]
    [Description(
        "Return the blueprint application history for the tenant in chronological order. Equivalent to octo-cli " +
        "GetBlueprintHistory.")]
    public static async Task<BlueprintHistoryResponse> GetBlueprintHistory(
        McpServer server,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new BlueprintHistoryResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var history = (await ctx.Client!.GetBlueprintHistoryAsync(ctx.TenantId!)).ToList();
            return new BlueprintHistoryResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                History = history,
                TotalCount = history.Count,
                Message = history.Count == 0
                    ? "No blueprint history yet."
                    : $"{history.Count} history item(s)."
            };
        }
        catch (Exception ex)
        {
            return new BlueprintHistoryResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Get available update info for the tenant's current blueprint.</summary>
    [McpServerTool(Name = "get_blueprint_update_info")]
    [Description(
        "Return update info for the tenant's current blueprint: available versions, recommended target, and " +
        "whether an update exists. No direct CLI equivalent (used by PreviewBlueprintUpdate/UpdateBlueprint).")]
    public static async Task<BlueprintUpdateInfoResponse> GetBlueprintUpdateInfo(
        McpServer server,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new BlueprintUpdateInfoResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var info = await ctx.Client!.GetBlueprintUpdateInfoAsync(ctx.TenantId!);
            return new BlueprintUpdateInfoResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                UpdateInfo = info,
                Message = info.HasUpdate
                    ? $"Update available: {info.CurrentVersion} → {info.RecommendedVersion}."
                    : "No updates available."
            };
        }
        catch (Exception ex)
        {
            return new BlueprintUpdateInfoResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Preview the changes a blueprint update would apply without applying them.</summary>
    [McpServerTool(Name = "preview_blueprint_update")]
    [Description(
        "Preview the changes a blueprint update would make without applying them. reversibility says whether the change can be undone, with one reason per cause; " +
        "null means NOT KNOWN, never yes. notRestorable lists the attributes whose old value is lost, " +
        "snapshotError why the overwritten values cannot be saved. Tell the user before update_blueprint when the update " +
        "cannot be undone or when that is not known. Equivalent to octo-cli PreviewBlueprintUpdate.")]
    public static async Task<BlueprintUpdatePreviewResponse> PreviewBlueprintUpdate(
        McpServer server,
        [Description("Target blueprint version (e.g. 'MyBlueprint-2.0.0').")] string targetVersion,
        [Description("Update mode: 'Merge' (default), 'Safe' or 'Full'.")] string updateMode = "Merge",
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(targetVersion))
        {
            return new BlueprintUpdatePreviewResponse { IsSuccess = false, ErrorMessage = "targetVersion is required." };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new BlueprintUpdatePreviewResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var preview = await ctx.Client!.PreviewBlueprintUpdateAsync(ctx.TenantId!, new BlueprintUpdateRequestDto
            {
                TargetVersion = targetVersion,
                UpdateMode = updateMode,
                DryRun = true
            });

            return new BlueprintUpdatePreviewResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Preview = preview,
                Message =
                    $"Preview to {targetVersion} ({updateMode}): " +
                    $"+{preview.EntitiesToAdd} / ~{preview.EntitiesToUpdate} / -{preview.EntitiesToDelete}, " +
                    $"{preview.Conflicts.Count} conflict(s), {preview.Warnings.Count} warning(s)." +
                    DescribeVerdict(preview.Reversibility, preview.NotRestorable) +
                    (string.IsNullOrWhiteSpace(preview.SnapshotError)
                        ? ""
                        : " The preview could not make sure that the overwritten values can be saved (snapshotError). If they " +
                          "cannot, the update is refused unless allowWithoutSnapshot is true; try it without that first.")
            };
        }
        catch (Exception ex)
        {
            return new BlueprintUpdatePreviewResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Apply a blueprint update. Destructive unless dryRun=true; otherwise requires confirm=true.</summary>
    [McpServerTool(Name = "update_blueprint")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Apply a blueprint update. DESTRUCTIVE — requires confirm=true unless dryRun is also true. The result lists " +
        "the archives the update activated or skipped (with backfill job ids of new rollups) and the warnings. " +
        "reversibility says whether the change can be undone, with one reason per cause; " +
        "null means NOT KNOWN, never yes. snapshotId names the snapshot (get_blueprint_snapshot); an id alone does not prove that " +
        "it holds the overwritten values, the message says it. An update that cannot save them stops with ErrorCode BLUEPRINT_SNAPSHOT_FAILED " +
        "or BLUEPRINT_SNAPSHOT_TOO_LARGE, a parallel update of the blueprint with BLUEPRINT_UPDATE_RUNNING. " +
        "Equivalent to octo-cli UpdateBlueprint. " +
        "Requires the tenant role DataModelManagement (AB#8529); without it the call fails with ErrorCode " +
        "DataModelManagementRequired.")]
    public static async Task<UpdateBlueprintResponse> UpdateBlueprint(
        McpServer server,
        [Description("Target blueprint version.")] string targetVersion,
        [Description("Update mode: 'Merge' (default), 'Safe' or 'Full'.")] string updateMode = "Merge",
        [Description("Dry run: no persistent changes. Useful for validation.")] bool dryRun = false,
        [Description("Required to actually apply changes (no-op for dryRun=true).")] bool confirm = false,
        [Description("Run also when the overwritten values cannot be saved: there is then no way back to them. Set it only " +
                     "when the user has agreed to that.")]
        bool allowWithoutSnapshot = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(targetVersion))
        {
            return new UpdateBlueprintResponse { IsSuccess = false, ErrorMessage = "targetVersion is required." };
        }

        if (!dryRun && !confirm)
        {
            return new UpdateBlueprintResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Refusing to apply blueprint update to '{targetVersion}' without confirm=true."
            };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new UpdateBlueprintResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var result = await ctx.Client!.ApplyBlueprintUpdateAsync(ctx.TenantId!, new BlueprintUpdateRequestDto
            {
                TargetVersion = targetVersion,
                UpdateMode = updateMode,
                DryRun = dryRun,
                Snapshot = allowWithoutSnapshot ? BlueprintSnapshotOptions.AllowWithout : null
            });

            return new UpdateBlueprintResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                TargetVersion = targetVersion,
                DryRun = dryRun,
                Result = result,
                Message = dryRun
                    ? $"Dry run completed for target '{targetVersion}' (mode '{updateMode}')." +
                      DescribeVerdict(result?.Reversibility, result?.NotRestorable)
                    : $"Blueprint updated to '{targetVersion}' (mode '{updateMode}')." +
                      DescribeVerdict(result?.Reversibility, result?.NotRestorable) +
                      DescribeSnapshot(result?.SnapshotId, result?.Reversibility,
                          result?.NotRestorable is { Count: > 0 } ? "the attributes in notRestorable" : null) +
                      DescribeOutcome(result?.ArchiveActivations, result?.Warnings)
            };
        }
        catch (BlueprintSnapshotException ex)
        {
            return new UpdateBlueprintResponse
            {
                IsSuccess = false, TenantId = ctx.TenantId, ErrorCode = ex.Code, ErrorMessage = DescribeStopped(ex)
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            return new UpdateBlueprintResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
        }
    }

    /// <summary>Whether a change can be undone, in words; a verdict the service did not give is "not known", never "yes".</summary>
    private static string DescribeVerdict(BlueprintReversibilityDto? verdict,
        IReadOnlyCollection<BlueprintNotRestorableAttributeDto>? notRestorable = null)
    {
        var text = verdict switch
        {
            null => " Can it be undone: NOT KNOWN, the asset service gave no verdict (it may be older than this check).",
            { IsReversible: true } => " Can it be undone: yes.",
            _ => $" Can it be undone: NO ({string.Join(", ", verdict.Reasons.Select(r => r.Cause).Distinct())})."
        };
        return notRestorable is { Count: > 0 }
            ? $"{text} The old value of {notRestorable.Count} attribute(s) cannot be restored (notRestorable)."
            : text;
    }

    // Causes that do not keep the blueprint's overwritten values out of the snapshot. Any other cause is one of the next list or new.
    private static readonly string[] CausesWithSavedValues =
        [CkMigration, "ArchiveChange", "PreviousVersionRejectsCkModel", "PreviousVersionUnavailable"];

    // Causes with which a snapshot holds none or only a part of the overwritten values, although it has an id.
    private static readonly string[] CausesWithoutSavedValues = ["NoSnapshot", "MigrationMode", "SnapshotTooLarge"];

    private const string CkMigration = "CkMigration";

    /// <summary>
    ///     Whether a snapshot with an id holds the overwritten values: true only when the verdict proves it, false when a
    ///     cause says that they are missing, null when the answer does not tell (no verdict, or a cause this version does
    ///     not know).
    /// </summary>
    private static bool? HoldsOverwrittenValues(BlueprintReversibilityDto? verdict)
    {
        if (verdict == null)
        {
            return null;
        }

        var causes = verdict.Reasons.Select(r => r.Cause).ToList();
        if (causes.Any(CausesWithoutSavedValues.Contains))
        {
            return false;
        }

        return causes.All(CausesWithSavedValues.Contains) && (verdict.IsReversible || causes.Count > 0) ? true : null;
    }

    /// <summary>What the answer proves about the overwritten values; <paramref name="except" /> names the ones not saved.</summary>
    private static string DescribeSnapshot(string? snapshotId, BlueprintReversibilityDto? verdict, string? except = null)
    {
        if (string.IsNullOrEmpty(snapshotId))
        {
            return verdict == null
                ? " Whether the overwritten values were saved is not known."
                : " The overwritten values were not saved; there is no way back to them.";
        }

        switch (HoldsOverwrittenValues(verdict))
        {
            case true:
                var missing = new[]
                {
                    verdict!.Reasons.Any(r => r.Cause == CkMigration) ? "what the CK model migration changed" : null, except
                }.OfType<string>().ToList();
                return $" The overwritten values are saved as snapshot {snapshotId}" +
                       (missing.Count == 0 ? "." : $", except {string.Join(" and ", missing)}.");
            case false:
                return $" Snapshot {snapshotId} was created, but holds none or only a part of the overwritten values; there is no " +
                       "way back to the others.";
            default:
                return $" Whether snapshot {snapshotId} holds the overwritten values is not known.";
        }
    }

    /// <summary>The snapshots of an install: null is not known, an empty list changed nothing or saves nothing.</summary>
    private static string DescribeSnapshots(IReadOnlyCollection<BlueprintSnapshotReferenceDto>? snapshots) =>
        snapshots == null
            ? DescribeVerdict(null) + DescribeSnapshot(null, null)
            : snapshots.Count == 0
            ? " No snapshot. If the install changed an installed blueprint, the overwritten values were not saved and there is " +
              "no way back to them."
            : string.Concat(snapshots.Select(s =>
                $" Change of installed blueprint '{s.BlueprintName}':{DescribeVerdict(s.Reversibility)}" +
                // The answer of an install names lost attributes only in the text of its warnings.
                DescribeSnapshot(s.SnapshotId, s.Reversibility, "values a warning names as not restorable")));

    /// <summary>What the service said about an operation it stopped because of its snapshot, and the next step.</summary>
    private static string DescribeStopped(BlueprintSnapshotException stopped) =>
        $"{stopped.Message.TrimEnd('.')}. " + (stopped.Code == BlueprintSnapshotException.UpdateRunning
            ? "Wait until the other update has finished, then call again."
            : "With allowWithoutSnapshot=true it runs without a way back to the overwritten values; ask the user first.");

    /// <summary>Error code when the asset service has no endpoints for blueprint snapshots yet.</summary>
    public const string SnapshotsUnsupported = "BlueprintSnapshotsUnsupported";

    /// <summary>Largest page of get_blueprint_snapshot.</summary>
    private const int MaxSnapshotPage = 1000;

    /// <summary>List the snapshots of the tenant: the values blueprint updates overwrote, without the values.</summary>
    [McpServerTool(Name = "list_blueprint_snapshots")]
    [McpRisk(McpRiskLevel.Low)]
    [Description(
        "List the snapshots of the tenant, newest first: one per blueprint update or install that saved the values it " +
        "overwrote, with id, blueprint, fromVersion, toVersion, mode, time, state (Pending: still running, or failed), " +
        "entityCount and reversibility (null means NOT KNOWN, never yes). It returns no attribute values; " +
        "get_blueprint_snapshot does. Snapshots exist only where the installation saves them (off by default), so an empty " +
        "list does not mean that no update ran. ErrorCode BlueprintSnapshotsUnsupported: the asset service is too old. " +
        "Requires the tenant role DataModelManagement. Read-only. Equivalent to octo-cli ListBlueprintSnapshots.")]
    public static async Task<ListBlueprintSnapshotsResponse> ListBlueprintSnapshots(
        McpServer server,
        [Description("Only snapshots of this blueprint, name without version, e.g. MyBlueprint.")]
        string? blueprintName = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new ListBlueprintSnapshotsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var snapshots = await ctx.Client!.ListBlueprintSnapshotsAsync(ctx.TenantId!, blueprintName);
            return new ListBlueprintSnapshotsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Snapshots = snapshots,
                TotalCount = snapshots.Count,
                Message = snapshots.Count == 0
                    ? "No blueprint snapshot. The installation may not save overwritten values."
                    : $"{snapshots.Count} snapshot(s)."
            };
        }
        catch (Exception ex)
        {
            var (code, message) = SnapshotReadError(ex);
            return new ListBlueprintSnapshotsResponse
            {
                IsSuccess = false, TenantId = ctx.TenantId, ErrorCode = code, ErrorMessage = message
            };
        }
    }

    /// <summary>Show one snapshot: per entity and attribute the value before the update and the value it wrote.</summary>
    [McpServerTool(Name = "get_blueprint_snapshot")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Show one blueprint snapshot: per entity and attribute the value before the update (before) and the value it wrote " +
        "(written), plus the changed associations. The values can be confidential. before missing does not mean that there " +
        "was no value: hadValue tells it, isWithheld means not shown (a Secret), isOmitted means not saved. isIncomplete true: " +
        "the caller may not read every type in the snapshot, also on other pages. reversibility null means NOT KNOWN, never " +
        "yes. Paged by entity: call again with skip=nextSkip while hasMore is true. ErrorCode BlueprintSnapshotsUnsupported: " +
        "the asset service is too old. Requires the tenant role DataModelManagement. Read-only. Equivalent to octo-cli " +
        "GetBlueprintSnapshot. An agent never runs it, whatever its mandate grants (ErrorCode ForbiddenForAgents).")]
    public static async Task<BlueprintSnapshotResponse> GetBlueprintSnapshot(
        McpServer server,
        [Description("Id of the snapshot (list_blueprint_snapshots, or snapshotId of update_blueprint).")] string snapshotId,
        [Description("Entities to skip (paging).")] int skip = 0,
        [Description("Entities per page (default 100, max 1000).")] int take = 100,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (!RouteSegment.IsSafe(snapshotId))
        {
            return new BlueprintSnapshotResponse
            {
                IsSuccess = false, ErrorCode = InvalidRouteSegment, ErrorMessage = RouteSegment.Refusal("snapshotId")
            };
        }

        if (skip < 0 || take is < 1 or > MaxSnapshotPage)
        {
            return new BlueprintSnapshotResponse
            {
                IsSuccess = false,
                ErrorMessage = $"skip must not be negative and take must be between 1 and {MaxSnapshotPage}."
            };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new BlueprintSnapshotResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var snapshot = await ctx.Client!.GetBlueprintSnapshotAsync(ctx.TenantId!, snapshotId, skip, take);
            var next = skip + (long)snapshot.Entities.Count;
            var hasMore = snapshot.Entities.Count > 0 && next < snapshot.EntityCount;
            return new BlueprintSnapshotResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Snapshot = snapshot,
                HasMore = hasMore,
                NextSkip = hasMore ? (int)next : null,
                Message = $"{snapshot.BlueprintName} {snapshot.FromVersion} to {snapshot.ToVersion}: {snapshot.Entities.Count} of " +
                          $"{snapshot.EntityCount} entity(ies)." + DescribeVerdict(snapshot.Reversibility) +
                          (snapshot.IsIncomplete
                              ? $" NOT SHOWN COMPLETELY: {snapshot.HiddenEntityCount} entity(ies) are hidden because the caller " +
                                "may not read their type; associations can be hidden too."
                              : "") +
                          (hasMore ? $" More: skip={next}." : "")
            };
        }
        catch (Exception ex)
        {
            var (code, message) = SnapshotReadError(ex);
            return new BlueprintSnapshotResponse
            {
                IsSuccess = false, TenantId = ctx.TenantId, ErrorCode = code, ErrorMessage = message
            };
        }
    }

    private static (string? Code, string Message) SnapshotReadError(Exception exception)
    {
        if (exception is BlueprintSnapshotsUnsupportedException)
        {
            return (SnapshotsUnsupported, exception.Message);
        }

        var problem = ServiceProblemMessage.From(exception);
        return (problem.Code, problem.Message);
    }

    /// <summary>
    ///     AB#7991: one-sentence summary of what an install or update did with the archives of the seed and how many
    ///     warnings it carries; empty when there is nothing to report. The full per-archive list is in <c>Result</c>.
    /// </summary>
    internal static string DescribeOutcome(
        IReadOnlyCollection<BlueprintArchiveActivationDto>? activations, IReadOnlyCollection<string>? warnings)
    {
        var parts = new List<string>();
        if (activations is { Count: > 0 })
        {
            var byOutcome = activations
                .GroupBy(a => a.Outcome)
                .Select(g => $"{g.Count()} {g.Key}")
                .ToList();
            var queued = activations
                .Where(a => a.Backfill == "Queued")
                .Select(a => $"{a.WellKnownName ?? a.ArchiveRtId}: job {a.BackfillJobRtId}")
                .ToList();
            var text = $"Archives: {string.Join(", ", byOutcome)}";
            if (queued.Count > 0)
            {
                text += $"; {queued.Count} rollup backfill(s) queued ({string.Join(", ", queued)})";
            }

            parts.Add(text + ".");
        }

        if (warnings is { Count: > 0 })
        {
            parts.Add($"{warnings.Count} warning(s), see Result.Warnings.");
        }

        return parts.Count == 0 ? string.Empty : " " + string.Join(" ", parts);
    }

    /// <summary>List blueprints currently installed on the tenant.</summary>
    [McpServerTool(Name = "list_blueprint_installations")]
    [Description(
        "List blueprints currently installed on the tenant (distinct from the catalog listing). Equivalent to " +
        "octo-cli ListBlueprintInstallations.")]
    public static async Task<ListBlueprintInstallationsResponse> ListBlueprintInstallations(
        McpServer server,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new ListBlueprintInstallationsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var installs = (await ctx.Client!.ListBlueprintInstallationsAsync(ctx.TenantId!)).ToList();
            return new ListBlueprintInstallationsResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Installations = installs,
                TotalCount = installs.Count,
                Message = installs.Count == 0 ? "No blueprints installed." : $"{installs.Count} installation(s)."
            };
        }
        catch (Exception ex)
        {
            return new ListBlueprintInstallationsResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Refresh the blueprint catalog caches of the asset repository (one catalog or all), AB#9182.</summary>
    [McpServerTool(Name = "refresh_blueprint_catalogs")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Refresh the blueprint catalog caches of the asset repository (always forced, no service restart), so newly " +
        "published blueprint versions become visible. Equivalent to octo-cli RefreshBlueprintCatalogs. Returns the " +
        "result per catalog (Refreshed, Skipped, Failed); one failed catalog does not stop the others but sets " +
        "IsSuccess=false. Unknown catalogName: ErrorCode CatalogNotFound. Limits: with several asset-repository " +
        "replicas only the answering one is refreshed, so repeat if the version stays missing (bug AB#9169); a " +
        "GitHub Pages catalog can serve its old index for up to 10 minutes after a deploy (CDN cache). The planned " +
        "per-tenant catalog (AB#9176) will need no refresh. Requires the tenant role DataModelManagement; without " +
        "it ErrorCode DataModelManagementRequired.")]
    public static async Task<RefreshBlueprintCatalogsResponse> RefreshBlueprintCatalogs(
        McpServer server,
        [Description("Optional blueprint catalog name (case-insensitive). If omitted, all catalogs are refreshed.")]
        string? catalogName = null,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        // Same convention as the SDK and octo-cli: a blank name means "all catalogs".
        if (string.IsNullOrWhiteSpace(catalogName))
        {
            catalogName = null;
        }
        else if (!RouteSegment.IsSafe(catalogName))
        {
            // The SDK puts the name into the request path unescaped; a name with '/', '?', '%' or a dot segment
            // could address another route (e.g. the all-catalogs refresh). Catalog names are type-like names.
            return new RefreshBlueprintCatalogsResponse
            {
                IsSuccess = false,
                CatalogName = catalogName,
                ErrorMessage = "catalogName may contain only ASCII letters, digits, '.', '-' and '_' (e.g. " +
                               "'PrivateGitHubBlueprintCatalog'). Omit it to refresh all catalogs."
            };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new RefreshBlueprintCatalogsResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var result = await ctx.Client!.RefreshBlueprintCatalogsAsync(catalogName);
            var results = result.Results;
            var refreshed = results.Count(r => r.Status == "Refreshed");
            var skipped = results.Count(r => r.Status == "Skipped");
            var failed = results.Count(r => r.Status == "Failed");
            var summary = $"{refreshed} refreshed, {skipped} skipped, {failed} failed.";

            return new RefreshBlueprintCatalogsResponse
            {
                IsSuccess = failed == 0,
                TenantId = ctx.TenantId,
                CatalogName = catalogName,
                Results = results,
                RefreshedCount = refreshed,
                SkippedCount = skipped,
                FailedCount = failed,
                ErrorMessage = failed == 0
                    ? null
                    : $"{failed} of {results.Count} blueprint catalog(s) failed to refresh: " +
                      string.Join("; ", results.Where(r => r.Status == "Failed")
                          .Select(r => $"'{r.CatalogName}': {r.Message}")),
                Message = catalogName == null
                    ? $"Blueprint catalog refresh finished: {summary}"
                    : $"Blueprint catalog '{catalogName}' refresh finished: {summary}"
            };
        }
        catch (ServiceClientResultException ex) when (ex.HttpStatusCode == HttpStatusCode.NotFound && catalogName != null)
        {
            return new RefreshBlueprintCatalogsResponse
            {
                IsSuccess = false,
                CatalogName = catalogName,
                ErrorCode = CatalogNotFoundCode,
                ErrorMessage = $"Blueprint catalog '{catalogName}' not found. Omit catalogName to refresh all " +
                               "catalogs; the result lists their names."
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            return new RefreshBlueprintCatalogsResponse
            {
                IsSuccess = false, CatalogName = catalogName, ErrorMessage = problem.Message, ErrorCode = problem.Code
            };
        }
    }

    /// <summary>Error code when a name that goes into a request path is not one safe path segment.</summary>
    public const string InvalidRouteSegment = "InvalidRouteSegment";

    /// <summary>Error code when the asset service has no uninstall preview route yet (404 without body).</summary>
    public const string UninstallPreviewUnsupported = "BlueprintUninstallPreviewUnsupported";

    /// <summary>Error code when the service answered without confirming a dry run.</summary>
    public const string UninstallPreviewNotDryRun = "BlueprintUninstallPreviewNotDryRun";

    /// <summary>Most entities listed per list (deleted, kept); the counts stay complete.</summary>
    public const int MaxPreviewEntities = 200;

    /// <summary>
    ///     AB#9034: dry run of a blueprint uninstall - which entities would be deleted and which tenant-owned ones would be
    ///     kept (with the reason). Never uninstalls: it calls only the preview route, and an answer that is not a dry run
    ///     is reported as an error.
    /// </summary>
    [McpServerTool(Name = "preview_blueprint_uninstall")]
    [McpRisk(McpRiskLevel.Low)]
    [Description(
        "Preview a blueprint uninstall WITHOUT uninstalling: lists the entities it would delete (DeletedEntities, " +
        "with TenantOwned) and the tenant-owned entities it would keep (TenantOwnedKept, with Reason Edited, " +
        "Referenced or Created and ReferencedBy), plus cascaded dependencies and blocking dependents. Show this to " +
        "the user before uninstall_blueprint. Nothing changes. Lists are cut at 200 entries each (counts stay " +
        "complete). Requires the tenant role DataModelManagement (AB#8529, ErrorCode DataModelManagementRequired). " +
        "ErrorCode BlueprintUninstallPreviewUnsupported: the asset service is too old for a preview - nothing was " +
        "uninstalled. Equivalent to octo-cli UninstallBlueprint --dry-run.")]
    public static async Task<PreviewBlueprintUninstallResponse> PreviewBlueprintUninstall(
        McpServer server,
        [Description("Blueprint name to preview the uninstall of.")] string blueprintName,
        [Description("Cascade: preview removing dependents and orphan deps too.")] bool cascade = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(blueprintName))
        {
            return new PreviewBlueprintUninstallResponse { IsSuccess = false, ErrorMessage = "blueprintName is required." };
        }

        // The SDK interpolates the name into the POST route unescaped; only one safe path segment may reach it.
        if (!RouteSegment.IsSafe(blueprintName))
        {
            return new PreviewBlueprintUninstallResponse
            {
                IsSuccess = false, ErrorCode = InvalidRouteSegment, ErrorMessage = RouteSegment.Refusal("blueprintName")
            };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new PreviewBlueprintUninstallResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var result = await ctx.Client!.PreviewUninstallBlueprintAsync(ctx.TenantId!, blueprintName, cascade);
            if (!result.DryRun)
            {
                return new PreviewBlueprintUninstallResponse
                {
                    IsSuccess = false,
                    TenantId = ctx.TenantId,
                    ErrorCode = UninstallPreviewNotDryRun,
                    ErrorMessage = "The asset service answered the preview without confirming a dry run; the result is " +
                                   "not shown. Update the platform before relying on the preview."
                };
            }

            var deleted = result.DeletedEntities.Count;
            var kept = result.TenantOwnedKept.Count;
            var truncated = deleted > MaxPreviewEntities || kept > MaxPreviewEntities;
            result.DeletedEntities = result.DeletedEntities.Take(MaxPreviewEntities).ToList();
            result.TenantOwnedKept = result.TenantOwnedKept.Take(MaxPreviewEntities).ToList();
            return new PreviewBlueprintUninstallResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Result = result,
                DeletedCount = deleted,
                KeptCount = kept,
                Truncated = truncated,
                Message = result.BlockingDependents.Count > 0
                    ? $"Preview: uninstall of '{blueprintName}' would be blocked by dependents: " +
                      $"{string.Join(", ", result.BlockingDependents)} (cascade=true removes them first). Nothing changed."
                    : $"Preview: uninstall of '{blueprintName}' would delete {deleted} entities and keep {kept} " +
                      $"tenant-owned entities ({result.CascadedDependencies.Count} cascaded). Nothing changed." +
                      (truncated ? $" Lists cut at {MaxPreviewEntities} entries." : "")
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            if (problem.Code == null
                && ex is ServiceClientResultException { HttpStatusCode: System.Net.HttpStatusCode.NotFound } notFound
                && string.IsNullOrWhiteSpace(notFound.ResponseContent))
            {
                return new PreviewBlueprintUninstallResponse
                {
                    IsSuccess = false,
                    ErrorCode = UninstallPreviewUnsupported,
                    ErrorMessage = "The asset service does not offer an uninstall preview (update the platform). " +
                                   "Nothing was uninstalled."
                };
            }

            return new PreviewBlueprintUninstallResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
        }
    }

    /// <summary>Uninstall a blueprint from the tenant. Destructive: requires confirm.</summary>
    [McpServerTool(Name = "uninstall_blueprint")]
    [McpRisk(McpRiskLevel.High)]
    [Description(
        "Remove a blueprint from the tenant. DESTRUCTIVE — locked owned entities are erased. With cascade=true, " +
        "dependents are uninstalled first and orphaned dependencies are auto-cleaned. Requires confirm=true. " +
        "Equivalent to octo-cli UninstallBlueprint. " +
        "Requires the tenant role DataModelManagement (AB#8529); without it the call fails with ErrorCode " +
        "DataModelManagementRequired.")]
    public static async Task<UninstallBlueprintResponse> UninstallBlueprint(
        McpServer server,
        [Description("Blueprint name to uninstall.")] string blueprintName,
        [Description("Cascade: also remove dependents and orphan deps.")] bool cascade = false,
        [Description("Must be true to actually uninstall.")] bool confirm = false,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(blueprintName))
        {
            return new UninstallBlueprintResponse { IsSuccess = false, ErrorMessage = "blueprintName is required." };
        }

        if (!confirm)
        {
            return new UninstallBlueprintResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Refusing to uninstall blueprint '{blueprintName}' without confirm=true."
            };
        }

        var ctx = await AssetClientContext.TryBuildAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new UninstallBlueprintResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var result = await ctx.Client!.UninstallBlueprintAsync(ctx.TenantId!, blueprintName, cascade);
            return new UninstallBlueprintResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Result = result,
                Message = result.Success
                    ? $"Blueprint '{blueprintName}' uninstalled ({result.EntitiesDeleted} entities deleted, " +
                      $"{result.CascadedDependencies.Count} cascaded)."
                    : result.BlockingDependents.Count > 0
                        ? $"Uninstall blocked by dependents: {string.Join(", ", result.BlockingDependents)}. " +
                          "Use cascade=true to remove them first."
                        : $"Uninstall of '{blueprintName}' reported Success=false."
            };
        }
        catch (Exception ex)
        {
            var problem = ServiceProblemMessage.From(ex);
            return new UninstallBlueprintResponse { IsSuccess = false, ErrorMessage = problem.Message, ErrorCode = problem.Code };
        }
    }
}
