using Meshmakers.Octo.Backend.McpServices.Models.Aggregation;
using Meshmakers.Octo.Backend.McpServices.Options;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     The one way a tool runs a runtime-entity aggregation or grouping (AB#11256). The engine computes it in memory from
///     the loaded entities, so every such read runs inside a <see cref="RuntimeAggregationBound" /> scope that always
///     refuses (Enforce): the engine loads at most the entity limit + 1 documents and throws before it computes anything.
///     No separate count query runs. The limits come from <see cref="DynamicToolOptions" />.
/// </summary>
internal static class RuntimeAggregationReader
{
    /// <summary>The error code of a refused aggregation, the same as in the asset repository's GraphQL API.</summary>
    public const string LimitExceededCode = "ASSET1009";

    /// <summary>A refusal of the engine's bound: the error message and its structured form.</summary>
    public sealed record Refusal(string Message, AggregationLimitInfo Limit);

    /// <summary>
    ///     Runs the aggregation of <paramref name="queryOptions" />, or returns the refusal of the engine's bound. Every
    ///     other exception propagates.
    /// </summary>
    public static async Task<(IResultSet<RtEntity>? Results, Refusal? Refusal)> ReadAsync(
        McpServer server, ITenantRepository tenantRepository, IOctoSession session, RtCkId<CkTypeId> ckTypeId,
        RtEntityQueryOptions queryOptions)
    {
        var options = QueryPaging.OptionsOf(server);
        long found = 0;
        var limits = new RuntimeAggregationLimits(options.GetEffectiveMaxAggregationEntities(),
            options.GetEffectiveMaxAggregationGroups(), Enforce: true)
        {
            OnExceeded = exceeded => found = exceeded.Found
        };

        // The scope is an AsyncLocal set inside this async method: it ends with the call and no parallel call sees it.
        using var bound = RuntimeAggregationBound.Use(limits);
        try
        {
            // skip/take MUST be null (no paging), matching the GraphQL resolvers:
            // - take: 0 builds a MongoDB $limit(0) stage, which the driver rejects with
            //   "Value is not greater than 0: 0. (Parameter 'limit')" (AB#4562).
            // - The engine computes the aggregation in memory over the returned entities, so any page smaller than the
            //   full filtered set would silently produce wrong aggregates.
            return (await tenantRepository.GetRtEntitiesByTypeAsync(session, ckTypeId, queryOptions, skip: null,
                take: null), null);
        }
        catch (RuntimeAggregationLimitExceededException exceeded)
        {
            var refusal = CreateRefusal(exceeded, found);
            server.Services?.GetService<ILoggerFactory>()?.CreateLogger(typeof(RuntimeAggregationReader).FullName!)
                .LogWarning(
                    "Runtime aggregation refused on CK type {CkTypeId} in tenant {TenantId}: {LimitKind} limit {Limit}, found at least {Found}",
                    exceeded.CkTypeId, tenantRepository.TenantId, exceeded.Kind, exceeded.Limit, found);
            return (null, refusal);
        }
    }

    private static Refusal CreateRefusal(RuntimeAggregationLimitExceededException exceeded, long found)
    {
        var setting = exceeded.Kind == RuntimeAggregationLimitKind.Groups
            ? DynamicToolOptions.MaxAggregationGroupsKey
            : DynamicToolOptions.MaxAggregationEntitiesKey;
        var message = $"{LimitExceededCode}: {exceeded.Message} Found at least {found} (the engine stops there); " +
                      $"setting {setting}.";
        return new Refusal(message, new AggregationLimitInfo
        {
            Code = LimitExceededCode,
            CkTypeId = exceeded.CkTypeId,
            LimitKind = exceeded.Kind.ToString(),
            Limit = exceeded.Limit,
            FoundAtLeast = found,
            Setting = setting
        });
    }
}
