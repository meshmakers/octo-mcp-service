using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>One deployment site or workload of a starter tenant, as the tenant repository stores it.</summary>
/// <param name="RtId">Runtime id.</param>
/// <param name="Name">Name attribute (empty when it has none).</param>
/// <param name="DeploymentState"><c>System.Communication/DeploymentState</c> as its number; null when unreadable.</param>
internal sealed record StarterDefaultsEntity(string RtId, string Name, int? DeploymentState)
{
    /// <summary><c>System.Communication/DeploymentState</c> Undeployed.</summary>
    internal const int Undeployed = 0;

    private static readonly string[] StateNames = ["Undeployed", "Pending", "Deployed", "Error", "Disabled"];

    internal bool IsUndeployed => DeploymentState == Undeployed;

    /// <summary>Pending (the operator rolls it out) or Deployed; Undeployed, Error, Disabled and unknown are not.</summary>
    internal bool IsPendingOrDeployed => DeploymentState is 1 or 2;

    /// <summary>The state as its CK enum name, "unknown" when it cannot be read.</summary>
    internal string StateName => DeploymentState is { } s && s >= 0 && s < StateNames.Length ? StateNames[s] : "unknown";
}

/// <summary>
///     The deployment sites and workloads of a tenant, read the way the communication controller reads them
///     (<c>StarterDeploymentService</c>, AB#8452), so <c>create_tenant starter=true</c> applies the same rule.
/// </summary>
/// <param name="SiteCount">Number of deployment sites of the tenant (0 when it has no System.Communication model).</param>
/// <param name="Site">The only site, null unless <paramref name="SiteCount" /> is 1.</param>
/// <param name="SiteIsCloud">Whether the only site has Environment Cloud.</param>
/// <param name="WorkloadCount">Number of workloads the only site hosts (role Hosts), 0 without exactly one site.</param>
/// <param name="Adapter">The only Adapter among the workloads when there is exactly one and every other workload is an
/// Undeployed Application seeded by a platform blueprint (<see cref="StarterDefaults.IsSeededIdleApplication" />, AB#10273);
/// else null.</param>
internal sealed record StarterDefaultsState(
    int SiteCount,
    StarterDefaultsEntity? Site,
    bool SiteIsCloud,
    int WorkloadCount,
    StarterDefaultsEntity? Adapter)
{
    /// <summary>No deployment site at all: Communication was never enabled for the tenant.</summary>
    internal static StarterDefaultsState None { get; } = new(0, null, false, 0, null);

    /// <summary>
    ///     The controller's rule for a fresh tenant (<c>StarterDeploymentService.IsFreshWorkloadSet</c>): exactly one Cloud
    ///     site, exactly one adapter on it, and since AB#10273 any number of Undeployed Applications seeded by a platform
    ///     blueprint (the data app of System.Ai.Starter 1.3.0), which stay Undeployed.
    /// </summary>
    internal bool IsFreshShape => SiteCount == 1 && Site != null && SiteIsCloud && Adapter != null;

    /// <summary>Why the tenant does not have the fresh shape, for the step details.</summary>
    internal string ShapeText => SiteCount != 1
        ? $"{SiteCount} deployment site(s), expected exactly one Cloud site"
        : !SiteIsCloud
            ? $"site '{Site?.Name}' is not a Cloud site"
            : Adapter == null
                ? $"site '{Site?.Name}' hosts {WorkloadCount} workload(s), expected exactly one adapter and otherwise " +
                  "only undeployed applications seeded by a platform blueprint"
                : "one Cloud site with one adapter";
}

/// <summary>Reads <see cref="StarterDefaultsState" /> from the tenant repository with the caller's rights.</summary>
internal static class StarterDefaults
{
    internal const string SiteType = "System.Communication/DeploymentSite";
    internal const string WorkloadType = "System.Communication/DeployableWorkload";
    internal const string AdapterType = "System.Communication/Adapter";
    internal const string HostsRole = "System.Communication/Hosts";
    internal const string ApplicationType = "System.Communication/Application";

    /// <summary>The prefix of the platform's own blueprints; the same rule as the communication controller.</summary>
    internal const string PlatformBlueprintPrefix = "System.";

    /// <summary>The blueprint bookkeeping attribute naming the blueprint that seeded an entity (never set by an import).</summary>
    internal const string BlueprintSourceAttribute = "RtBlueprintSource";

    /// <summary>Workloads of the site read at most; more cannot be the shape of a fresh tenant.</summary>
    internal const int MaxWorkloads = 20;

    /// <summary><c>System.Communication/Environment</c> Cloud.</summary>
    internal const int EnvironmentCloud = 1;

    /// <summary>
    ///     Opens the tenant with the caller's rights and reads its sites and the workloads of the only site. A tenant
    ///     without the System.Communication model has no sites (<see cref="StarterDefaultsState.None" />). Throws when the
    ///     tenant cannot be opened, so callers fail closed.
    /// </summary>
    internal static async Task<StarterDefaultsState> ReadAsync(McpServer server, string tenantId,
        CancellationToken cancellationToken)
    {
        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId,
            cancellationToken);
        if (security.Error != null)
        {
            throw new InvalidOperationException(security.Error);
        }

        var repository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var ckCache = server.Services!.GetRequiredService<ICkCacheService>();
        await repository.LoadCacheForTenantAsync(ckCache);
        if (!ckCache.TryGetRtCkType(repository.TenantId, new RtCkId<CkTypeId>(SiteType), out _))
        {
            return StarterDefaultsState.None;
        }

        using var session = await repository.GetSessionAsync(security.SecurityContext!);
        return await ReadAsync(repository, session);
    }

    /// <summary>Reads the sites and the workloads of the only site; see <see cref="StarterDefaultsState" />.</summary>
    internal static async Task<StarterDefaultsState> ReadAsync(ITenantRepository repository, IOctoSession session)
    {
        var siteTypeId = new RtCkId<CkTypeId>(SiteType);
        var sites = await repository.GetRtEntitiesByTypeAsync(session, siteTypeId, RtEntityQueryOptions.Create(), 0, 3);
        var siteCount = sites.Items.Count();
        if (siteCount != 1)
        {
            return new StarterDefaultsState(siteCount, null, false, 0, null);
        }

        var site = sites.Items.First();
        var siteIsCloud = EnumValue(site.GetAttributeValueOrDefault("Environment")) == EnvironmentCloud;

        // Workloads point to their site with the role Hosts, so from the site the association is inbound; the target
        // type is abstract and the repository returns the concrete adapters and applications (as in the controller).
        var workloads = (await repository.GetRtAssociationTargetsAsync(session, site.RtId, siteTypeId,
            new RtCkId<CkAssociationRoleId>(HostsRole), new RtCkId<CkTypeId>(WorkloadType), GraphDirections.Inbound,
            null, RtEntityQueryOptions.Create(), 0, MaxWorkloads + 1)).Items.ToList();
        var adapterType = new RtCkId<CkTypeId>(AdapterType);
        var adapters = workloads.Where(w => Equals(w.CkTypeId, adapterType)).ToList();
        // A full page (more than MaxWorkloads) is never fresh: an unread workload could be a second adapter or a
        // tenant-made application the controller sees (it reads all) - judge only a complete list.
        var adapter = workloads.Count <= MaxWorkloads && adapters.Count == 1 &&
                      workloads.Where(w => !Equals(w.CkTypeId, adapterType)).All(IsSeededIdleApplication)
            ? ToEntity(adapters[0])
            : null;

        return new StarterDefaultsState(1, ToEntity(site), siteIsCloud, workloads.Count, adapter);
    }

    /// <summary>
    ///     AB#10273: an Application that is Undeployed and was seeded by a platform blueprint (its
    ///     <see cref="BlueprintSourceAttribute" /> starts with <see cref="PlatformBlueprintPrefix" />). Same rule as the
    ///     communication controller's <c>StarterDeploymentService.IsSeededIdleApplication</c>.
    /// </summary>
    internal static bool IsSeededIdleApplication(RtEntity workload) =>
        Equals(workload.CkTypeId, new RtCkId<CkTypeId>(ApplicationType)) &&
        EnumValue(workload.GetAttributeValueOrDefault("DeploymentState")) == StarterDefaultsEntity.Undeployed &&
        workload.GetAttributeValueOrDefault(BlueprintSourceAttribute)?.ToString() is { } source &&
        source.StartsWith(PlatformBlueprintPrefix, StringComparison.Ordinal);

    private static StarterDefaultsEntity ToEntity(RtEntity entity) => new(entity.RtId.ToString(),
        entity.GetAttributeStringValueOrDefault("Name") ?? string.Empty,
        EnumValue(entity.GetAttributeValueOrDefault("DeploymentState")));

    /// <summary>An enum attribute as its number; null when it is missing or not a number.</summary>
    internal static int? EnumValue(object? value) => value switch
    {
        int i => i,
        long l => (int)l,
        Enum e => Convert.ToInt32(e, System.Globalization.CultureInfo.InvariantCulture),
        string s when int.TryParse(s, System.Globalization.NumberStyles.Integer,
            System.Globalization.CultureInfo.InvariantCulture, out var n) => n,
        _ => null
    };
}
