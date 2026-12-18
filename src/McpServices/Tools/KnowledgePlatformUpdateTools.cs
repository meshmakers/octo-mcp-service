using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.ContentGuard;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.Knowledge;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     AB#8780: platform updates of Blueprint knowledge pages. A blueprint update (System.Ai.Builder, System.Ai.Default)
///     brings new <c>KnowledgePageVersion</c> entities but never refreshes an existing page (AB#8778). The knowledge
///     maintenance completes the rule with these tools:
///     <list type="bullet">
///         <item><c>knowledge_list_platform_updates</c> (read) — what the lint reports as <c>PlatformUpdateAvailable</c>;</item>
///         <item>
///             <c>knowledge_adopt_platform_updates</c> (write) — switches every unedited page to its newest Blueprint
///             version, without a new version, keeping the status that version brings;
///         </item>
///         <item><c>knowledge_dismiss_platform_update</c> (write) — a person keeps the edited page as it is.</item>
///     </list>
///     Adopting an update for an edited page is the existing restore (<c>knowledge_restore_version</c>, octo-cli). All
///     writes carry the write channel <see cref="KnowledgePages.WriteChannel" /> (AB#8575). No tool here sets Verified on
///     anything the tenant wrote (AB#8565): the adopt copies the status of a seeded Blueprint version onto a page whose
///     current version is itself a seeded Blueprint version, and refuses every other page.
///     <para>
///     AB#11293: the AI service's 15-minute pass (<c>KnowledgePlatformUpdateRunner</c>) calls the adopt with the trusted
///     pair (<see cref="AiServiceClientTrust" />), a client without any role in the tenant. With the default reader rule
///     in Enforce its own session reads no page, so for exactly this tool and exactly this caller the reads of the adopt
///     (scan, links, content guard fingerprints, re-read) run on a read-only system session; every write stays on the
///     caller's session with the knowledge write channel (audit actor: the AI service client) and names the RtVersion
///     of the page it read. Every other caller, and every other tool of the same caller, reads under its own rules.
///     </para>
/// </summary>
[McpServerToolType]
public static class KnowledgePlatformUpdateTools
{
    /// <summary>Lists the pages with a newer Blueprint version.</summary>
    [McpServerTool(Name = "knowledge_list_platform_updates")]
    [Description(
        "List knowledge pages for which a blueprint update brought a newer Blueprint version (System.Ai.Builder, " +
        "System.Ai.Default). state Adoptable: the page was never edited in the tenant (its current version is a Blueprint " +
        "version); knowledge_adopt_platform_updates switches it. state Available: the page was edited in the tenant and " +
        "keeps its content (the knowledge lint reports PlatformUpdateAvailable); a person adopts the newer version with " +
        "knowledge_restore_version or dismisses it with knowledge_dismiss_platform_update. Deleted pages are not listed. " +
        "The AI service adopts Adoptable pages by itself every 15 minutes, so this list shows what is still pending now. " +
        "Changes nothing. CLI: octo-cli -c ListKnowledgePlatformUpdates.")]
    public static async Task<KnowledgePlatformUpdatesResponse> KnowledgeListPlatformUpdates(
        McpServer server,
        [Description("Tenant to read from. Falls back to URL route.")] string? tenantId = null)
    {
        var ctx = await KnowledgeTools.OpenAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new KnowledgePlatformUpdatesResponse { ErrorMessage = ctx.Error };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            var scan = await KnowledgePlatformUpdates.FindAsync(ctx.Repo, session);
            var response = new KnowledgePlatformUpdatesResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Updates = scan.Updates.Select(Dto).ToList(),
                Truncated = scan.Truncated
            };
            response.Message = $"{response.Updates.Count(u => u.State == nameof(PlatformUpdateState.Adoptable))} " +
                               "unedited page(s) to adopt, " +
                               $"{response.Updates.Count(u => u.State == nameof(PlatformUpdateState.Available))} edited " +
                               "page(s) with a newer Blueprint version.";
            return response;
        }
        catch (Exception ex)
        {
            return new KnowledgePlatformUpdatesResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Switches every unedited Blueprint page to its newest Blueprint version.</summary>
    [McpServerTool(Name = "knowledge_adopt_platform_updates")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Adopt platform updates of knowledge pages: every page whose current version is a Blueprint version (never " +
        "edited in the tenant) and that has a newer Blueprint version is switched to the newest one. The page takes " +
        "title, kind, summary, sections, citations and status from that version, CurrentVersion points to it (no new " +
        "version is written), LinksTo follows the links the version declares, and AdoptedByRun records runRef. Edited " +
        "pages are never changed (see knowledge_list_platform_updates). The content guard checks every page before it " +
        "is written. A second call without a new blueprint version writes nothing. The AI service already does this by " +
        "itself every 15 minutes for every AI tenant; call this tool only to adopt immediately (e.g. right after a " +
        "blueprint update). Needs System.Ai 4.10.0. CLI: octo-cli -c AdoptKnowledgePlatformUpdates (--dryRun lists only).")]
    public static async Task<KnowledgeAdoptPlatformUpdatesResponse> KnowledgeAdoptPlatformUpdates(
        McpServer server,
        [Description("Reference of whoever adopts, up to 200 characters, e.g. a rollout, change or ticket id; stored on " +
                     "every switched page as AdoptedByRun. The AI service's own 15-minute pass uses its own reference.")]
        string runRef,
        [Description("Tenant to write to. Falls back to URL route.")] string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        var runError = KnowledgeTools.ValidateRunData(null, null, null, null, runRef);
        if (runRef == null || runError != null)
        {
            return new KnowledgeAdoptPlatformUpdatesResponse
            {
                ErrorCode = "InvalidArgument",
                ErrorMessage = runError ?? "runRef is required: the reference of the run that adopts."
            };
        }

        var ctx = await KnowledgeTools.OpenAsync(server, tenantId, write: true);
        if (ctx.Error != null)
        {
            return new KnowledgeAdoptPlatformUpdatesResponse { ErrorMessage = ctx.Error };
        }

        var modelError = RequireModel(server, ctx.TenantId!);
        if (modelError != null)
        {
            return new KnowledgeAdoptPlatformUpdatesResponse { TenantId = ctx.TenantId, ErrorMessage = modelError };
        }

        // AB#11293: platform maintenance of the trusted pair reads on a system session; everyone else under own rules
        var platformRead = RuntimeSecurityContextResolver.IsAiServiceClientOfSystemTenant(server);
        var readSecurity = platformRead ? PlatformMaintenanceReadContext : ctx.Security!;

        // Built before the run: when it fails part-way, the pages already switched (committed) stay in the answer.
        var response = new KnowledgeAdoptPlatformUpdatesResponse { TenantId = ctx.TenantId, RunRef = runRef };
        try
        {
            PlatformUpdateScan scan;
            using (var scanSession = await ctx.Repo.GetSessionAsync(readSecurity))
            {
                scan = await KnowledgePlatformUpdates.FindAsync(ctx.Repo, scanSession);
            }

            response.Truncated = scan.Truncated;
            foreach (var update in scan.Updates)
            {
                if (update.State == PlatformUpdateState.Available)
                {
                    response.Available.Add(Dto(update));
                    continue;
                }

                // One transaction per page: a failure of one page is reported with it, the pages already switched
                // in this run stay in the answer. An IOctoSession carries exactly one transaction (a second
                // StartTransaction fails with "Session already started", AB#9114), so every page gets its own
                // session. Opening it stays outside the per-page catch: a session that cannot be opened is an
                // infrastructure failure of the run, not a skipped page.
                using var pageSession = await ctx.Repo.GetSessionAsync(ctx.Security!);
                using var readSession = platformRead ? await ctx.Repo.GetSessionAsync(readSecurity) : null;
                KnowledgePlatformAdoptionDto outcome;
                try
                {
                    outcome = await AdoptAsync(server, ctx, pageSession, readSession, update, runRef, cancellationToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    outcome = new KnowledgePlatformAdoptionDto
                    {
                        Slug = update.Slug,
                        FromVersion = update.CurrentVersion,
                        ToVersion = update.Target.Number,
                        Blueprint = update.Target.Blueprint,
                        Reason = $"Failed: {ex.Message}"
                    };
                }

                if (outcome.IsSuccess)
                {
                    response.Adopted.Add(outcome);
                }
                else
                {
                    response.Skipped.Add(outcome);
                }
            }

            response.IsSuccess = true;
            response.Message = $"Adopted {response.Adopted.Count} page(s), skipped {response.Skipped.Count}; " +
                               $"{response.Available.Count} edited page(s) keep their content (PlatformUpdateAvailable)." +
                               (scan.Truncated ? " Not every Blueprint version was read (safety cap); run again." : "");
            return response;
        }
        catch (Exception ex)
        {
            response.IsSuccess = false;
            response.ErrorMessage = ex.Message;
            return response;
        }
    }

    /// <summary>Keeps an edited page and suppresses the finding until a newer Blueprint version arrives.</summary>
    [McpServerTool(Name = "knowledge_dismiss_platform_update")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Dismiss a platform update of an edited knowledge page: the page keeps its content and the knowledge lint stops " +
        "reporting PlatformUpdateAvailable until a Blueprint version with a higher number arrives. version is the Blueprint " +
        "version to dismiss (from knowledge_list_platform_updates or the lint finding). Changes no content, writes no " +
        "version and no status. To take the update instead, restore that version with knowledge_restore_version. Needs " +
        "System.Ai 4.10.0.")]
    public static async Task<KnowledgeWriteResponse> KnowledgeDismissPlatformUpdate(
        McpServer server,
        [Description("Slug of the page.")] string slug,
        [Description("The Blueprint version to dismiss.")] int version,
        [Description("Tenant to write to. Falls back to URL route.")] string? tenantId = null)
    {
        if (!KnowledgePages.IsValidSlug(slug) || version < 1)
        {
            return Invalid("A valid slug and a version of at least 1 are required.");
        }

        var ctx = await KnowledgeTools.OpenAsync(server, tenantId, write: true);
        if (ctx.Error != null)
        {
            return new KnowledgeWriteResponse { ErrorMessage = ctx.Error };
        }

        var modelError = RequireModel(server, ctx.TenantId!);
        if (modelError != null)
        {
            return new KnowledgeWriteResponse { TenantId = ctx.TenantId, ErrorMessage = modelError };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            var page = await KnowledgePages.FindBySlugAsync(ctx.Repo, session, KnowledgePages.PageType, slug);
            if (page == null)
            {
                return new KnowledgeWriteResponse
                {
                    TenantId = ctx.TenantId, ErrorCode = "NotFound", ErrorMessage = $"Knowledge page '{slug}' not found."
                };
            }

            var versions = await KnowledgePlatformUpdates.ListVersionsAsync(ctx.Repo, session, slug);
            if (!versions.Any(v => v.IsBlueprint && v.Number == version))
            {
                return new KnowledgeWriteResponse
                {
                    TenantId = ctx.TenantId,
                    ErrorCode = "NotFound",
                    ErrorMessage = $"'{slug}' has no Blueprint version {version}; only a version a blueprint brought can be dismissed."
                };
            }

            var current = KnowledgePages.CurrentVersion(page);
            var decision = KnowledgePlatformUpdates.Decide(page, slug, current, versions, null);
            if (decision?.State == PlatformUpdateState.Adoptable)
            {
                return new KnowledgeWriteResponse
                {
                    TenantId = ctx.TenantId,
                    ErrorCode = "NotEdited",
                    ErrorMessage = $"'{slug}' was never edited in this tenant: its Blueprint versions are adopted " +
                                   "automatically (knowledge_adopt_platform_updates). Only an edited page's update can be dismissed."
                };
            }

            var dismissed = KnowledgePlatformUpdates.Dismissed(page);
            if (dismissed >= version)
            {
                return new KnowledgeWriteResponse
                {
                    IsSuccess = true,
                    TenantId = ctx.TenantId,
                    Page = KnowledgePages.Summarize(ctx.TenantId!, page),
                    Message = $"Blueprint version {dismissed} of '{slug}' is already dismissed."
                };
            }

            var update = new RtEntity { RtId = page.RtId, CkTypeId = KnowledgePages.PageTypeId, RtWellKnownName = slug };
            update.SetAttributeValue(KnowledgePlatformUpdates.DismissedAttribute, AttributeValueTypesDto.Int, version);
            // Monotonic: re-read inside the transaction; a concurrent dismissal of a higher version wins.
            var failure = await KnowledgeTools.ApplyAsync(ctx.Repo, session, ctx.TenantId!,
                [EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(KnowledgePages.PageTypeId, page.RtId), update)],
                [], slug, page,
                stored => KnowledgePlatformUpdates.Dismissed(stored) >= version
                    ? $"Blueprint version {KnowledgePlatformUpdates.Dismissed(stored)} of '{slug}' was dismissed meanwhile."
                    : null);
            return failure ?? new KnowledgeWriteResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Page = KnowledgePages.Summarize(ctx.TenantId!, page),
                Message = $"Dismissed Blueprint version {version} of '{slug}'; the page stays at version " +
                          $"{KnowledgePages.CurrentVersion(page)}."
            };
        }
        catch (Exception ex)
        {
            return new KnowledgeWriteResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>
    ///     AB#11293: the read-only context of the trusted pair's platform maintenance read (no write channel, never used
    ///     for a write).
    /// </summary>
    internal static RtSecurityContext PlatformMaintenanceReadContext => RtSecurityContext.System;

    /// <summary>
    ///     Switches one unedited page to its target Blueprint version (one transaction per page). Writes go through
    ///     <paramref name="session" /> (the caller's, with the knowledge write channel); <paramref name="readSession" />,
    ///     set only for the trusted pair's platform maintenance (AB#11293), takes every read.
    /// </summary>
    private static async Task<KnowledgePlatformAdoptionDto> AdoptAsync(McpServer server,
        KnowledgeTools.KnowledgeContext ctx, IOctoSession session, IOctoSession? readSession, PlatformUpdate update,
        string runRef, CancellationToken ct)
    {
        var reads = readSession ?? session;
        // the version the scan read: a page write of the platform maintenance read lands only on exactly this version
        var scannedVersion = update.Page.RtVersion;
        var target = update.Target;
        var result = new KnowledgePlatformAdoptionDto
        {
            Slug = update.Slug,
            FromVersion = update.CurrentVersion,
            ToVersion = target.Number,
            Blueprint = target.Blueprint
        };

        // The content of the seeded version, its status included: a Blueprint version is reviewed with the product, and
        // the page it replaces is a Blueprint version as well (Decide only returns Adoptable then).
        var content = KnowledgePages.ReadContent(target.Entity);
        var refusal = await KnowledgeTools.GuardAsync(server, ctx, reads, content, update.Slug,
            "knowledge_adopt_platform_updates", ct, new ContentGuardField("runRef", runRef));
        if (refusal != null)
        {
            result.Reason = $"{refusal.ErrorCode}: {refusal.ErrorMessage}";
            return result;
        }

        var page = new RtEntity { RtId = update.Page.RtId, CkTypeId = KnowledgePages.PageTypeId, RtWellKnownName = update.Slug };
        KnowledgePages.SetContent(page, content);
        // The hash of the knowledge tools (BuildWrite), so octo-cli's recomputation matches the adopted page.
        page.SetAttributeValue("ContentHash", AttributeValueTypesDto.String,
            KnowledgePages.Hash(KnowledgePages.Render(content, update.Slug, 0)));

        if (target.Entity.GetAttributeValueOrDefault("AuthoredAt") is DateTime authoredAt)
        {
            page.SetAttributeValue("CompiledAt", AttributeValueTypesDto.DateTime, authoredAt.ToUniversalTime());
        }

        page.SetAttributeValue("CurrentVersion", AttributeValueTypesDto.Int, target.Number);
        if (target.Blueprint != null)
        {
            page.SetAttributeValue("BlueprintVersion", AttributeValueTypesDto.String, target.Blueprint);
        }

        page.SetAttributeValue(KnowledgePlatformUpdates.AdoptedByRunAttribute, AttributeValueTypesDto.String, runRef);

        var associations = new List<AssociationUpdateInfo>();
        var declared = KnowledgePlatformUpdates.DeclaredLinks(target.Entity);
        if (declared != null)
        {
            await FollowLinksAsync(ctx.Repo, reads, update.Page, declared, associations, result);
        }

        // A direct page edit by a signed-in user in between keeps CurrentVersion; compare the content as well.
        var readContent = KnowledgePages.Render(KnowledgePages.ReadContent(update.Page), update.Slug, 0);
        var pageId = new RtEntityId(KnowledgePages.PageTypeId, update.Page.RtId);
        // AB#11293: with the reads outside the write's transaction the page update names the version it read
        var pageUpdate = readSession == null
            ? EntityUpdateInfo<RtEntity>.CreateUpdate(pageId, page)
            : EntityUpdateInfo<RtEntity>.CreateUpdate(pageId, page, scannedVersion);
        var failure = await KnowledgeTools.ApplyAsync(ctx.Repo, session, ctx.TenantId!, [pageUpdate],
            associations, update.Slug, update.Page,
            stored => KnowledgePages.Render(KnowledgePages.ReadContent(stored), update.Slug, 0) == readContent
                ? null
                : $"'{update.Slug}' was edited while the adopt ran.", readSession);
        if (failure != null)
        {
            result.Reason = $"{failure.ErrorCode ?? "WriteFailed"}: {failure.ErrorMessage}";
            return result;
        }

        result.IsSuccess = true;
        return result;
    }

    /// <summary>Makes the LinksTo associations of a page equal the declared slugs (unknown slugs are reported, not linked).</summary>
    private static async Task FollowLinksAsync(ITenantRepository repository, IOctoSession session, RtEntity page,
        IReadOnlyList<string> declared, List<AssociationUpdateInfo> associations, KnowledgePlatformAdoptionDto result)
    {
        var role = new RtCkId<CkAssociationRoleId>(KnowledgePages.LinksToRole);
        var origin = new RtEntityId(KnowledgePages.PageTypeId, page.RtId);
        var wanted = new HashSet<OctoObjectId>();
        foreach (var slug in declared.Where(s => s != page.RtWellKnownName))
        {
            var target = await KnowledgePages.FindBySlugAsync(repository, session, KnowledgePages.PageType, slug);
            if (target == null)
            {
                result.UnresolvedLinks.Add(slug);
                continue;
            }

            wanted.Add(target.RtId);
        }

        var linked = (await KnowledgePages.OutboundTargetsAsync(repository, session, page.RtId,
            KnowledgePages.LinksToRole)).ToHashSet();
        foreach (var id in wanted.Where(id => !linked.Contains(id)))
        {
            associations.Add(AssociationUpdateInfo.CreateInsert(origin, new RtEntityId(KnowledgePages.PageTypeId, id), role));
            result.LinksAdded++;
        }

        foreach (var id in linked.Where(id => !wanted.Contains(id)))
        {
            associations.Add(AssociationUpdateInfo.CreateDelete(origin, new RtEntityId(KnowledgePages.PageTypeId, id), role));
            result.LinksRemoved++;
        }
    }

    /// <summary>The adopt and dismiss writes need the System.Ai 4.10.0 page attributes.</summary>
    private static string? RequireModel(McpServer server, string tenantId)
    {
        var ckCache = server.Services!.GetRequiredService<ICkCacheService>();
        return ckCache.TryGetRtCkType(tenantId, KnowledgePages.PageTypeId, out var pageType) && pageType != null &&
               pageType.AllAttributes.Values.Any(a => a.AttributeName == KnowledgePlatformUpdates.DismissedAttribute)
            ? null
            : $"Tenant '{tenantId}' cannot record platform updates of knowledge pages: it needs System.Ai 4.10.0 " +
              $"(KnowledgePage.{KnowledgePlatformUpdates.DismissedAttribute}, AB#8780).";
    }

    private static KnowledgePlatformUpdateDto Dto(PlatformUpdate u) => new()
    {
        Slug = u.Slug,
        State = u.State.ToString(),
        CurrentVersion = u.CurrentVersion,
        NewerVersion = u.Target.Number,
        Blueprint = u.Target.Blueprint,
        DismissedVersion = u.DismissedVersion
    };

    private static KnowledgeWriteResponse Invalid(string message) =>
        new() { ErrorCode = "InvalidArgument", ErrorMessage = message };
}
