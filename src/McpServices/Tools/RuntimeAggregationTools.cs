using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Models.Aggregation;
using Meshmakers.Octo.Backend.McpServices.Models.Filters;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using ModelContextProtocol.Server;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     Runtime entity aggregation tools — transient aggregation + grouped aggregation.
///     Mirrors GraphQL <c>Runtime.TransientQuery.Aggregation</c> + <c>.GroupingAggregation</c>.
/// </summary>
[McpServerToolType]
public sealed class RuntimeAggregationTools
{
    /// <summary>Execute a persisted runtime query by its RtId.</summary>
    [McpServerTool(Name = "execute_runtime_query")]
    [Description(
        "Execute a persisted runtime query (RtPersistentQuery) by its RtId. Loads the entity and " +
        "dispatches on its CK subtype: RtSimpleRtQuery returns entity DTOs filtered to the configured " +
        "columns; RtAggregationRtQuery returns one row with the persisted aggregation columns; " +
        "RtGroupingAggregationRtQuery returns one row per distinct group. Optional extraFilters are " +
        "AND-combined with the persisted query's field filters. Mirrors GraphQL Runtime.RuntimeQuery. " +
        "RtSimpleRtQuery results are paged: without take the default page size is 100, the maximum is 1000 (lower " +
        "if configured; see paging.maxTake) and a " +
        "larger take is refused (never silently capped). The result's paging block says whether more entities may " +
        "exist (hasMore) and gives nextSkip; pass it as skip to fetch the next page. RtGroupingAggregationRtQuery " +
        "results page their groups the same way (skip/take, paging block). The aggregation subtypes count the matching " +
        "entities first and refuse the query above the aggregation limit (default 1000, configurable; see " +
        "DynamicTools:MaxAggregationEntityCount): the error names the CK type, the count and the limit; narrow the " +
        "query with extraFilters.")]
    public static async Task<PersistedRuntimeQueryResponse> ExecuteRuntimeQuery(
        McpServer server,
        [Description("Runtime id of the persisted RtPersistentQuery entity to execute.")] string queryRtId,
        [Description("Optional additional field filters AND-combined with the persisted query's filters.")]
        FieldFilterCriteriaDto? extraFilters = null,
        [Description("Number of entities (RtSimpleRtQuery) or groups (RtGroupingAggregationRtQuery) to skip " +
                     "(default 0). Use nextSkip of the previous result's paging block.")]
        int? skip = null,
        [Description("Page size (default 100, maximum 1000 unless configured lower; a larger value is refused for every subtype). Applies to " +
                     "RtSimpleRtQuery (entities) and RtGroupingAggregationRtQuery (groups); RtAggregationRtQuery " +
                     "returns one row and ignores it.")]
        int? take = null,
        [Description("Tenant id. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(queryRtId))
        {
            return new PersistedRuntimeQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = "queryRtId is required."
            };
        }

        // AB#8904: default page size 100, a take above the maximum (1000) is refused before any engine query —
        // also before the persisted query is loaded, so the subtype does not matter.
        var (paging, pagingError) = QueryPaging.Resolve(server, take, skip, "take", "skip");
        if (paging == null)
        {
            return new PersistedRuntimeQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = pagingError,
                QueryRtId = queryRtId
            };
        }

        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new PersistedRuntimeQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                QueryRtId = queryRtId
            };
        }

        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var resolvedTenantId = tenantRepository.TenantId;
        var rtEntityToDtoMapper = server.Services!.GetRequiredService<IRtEntityToDtoMapper>();

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            var queryId = new OctoObjectId(queryRtId);
            // AB#8355: a deleted (archived) query is not found; the plain lookup by id returns archived entities too.
            var rtQuery = await tenantRepository.GetActiveRtEntityByRtIdAsync<RtPersistentQuery>(session, queryId);
            if (rtQuery == null)
            {
                return new PersistedRuntimeQueryResponse
                {
                    IsSuccess = false,
                    ErrorMessage = $"Persisted query '{queryRtId}' not found.",
                    QueryRtId = queryRtId,
                    TenantId = resolvedTenantId
                };
            }

            // AB#8043 (AB#8049 for MCP): a stored query whose filter, sort, columns or group-by reach a Hidden attribute is
            // not run (it would be an oracle for the hidden value), and neither is an extra filter on one.
            var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();
            await tenantRepository.LoadCacheForTenantAsync(ckCacheService);
            var hiddenUsage = AttributeAccessGuard.FindHiddenStoredQueryPath(ckCacheService, resolvedTenantId, rtQuery)
                              ?? AttributeAccessGuard.FindHiddenUsage(ckCacheService, resolvedTenantId,
                                  rtQuery.QueryCkTypeId?.ToString(), RuntimeEntityCrudTools.AllFilterUsages(extraFilters));
            if (hiddenUsage != null)
            {
                return new PersistedRuntimeQueryResponse
                {
                    IsSuccess = false,
                    ErrorMessage = hiddenUsage,
                    QueryRtId = queryRtId,
                    QuerySubtype = rtQuery.GetType().Name,
                    TenantId = resolvedTenantId
                };
            }

            return rtQuery switch
            {
                RtSimpleRtQuery simple => await ExecutePersistedSimpleAsync(
                    simple, tenantRepository, session, rtEntityToDtoMapper,
                    extraFilters, paging, queryRtId, resolvedTenantId),
                RtAggregationRtQuery aggregation => await ExecutePersistedAggregationAsync(
                    aggregation, tenantRepository, session, extraFilters, queryRtId, resolvedTenantId,
                    AggregationLimitOf(server)),
                RtGroupingAggregationRtQuery grouping => await ExecutePersistedGroupingAsync(
                    grouping, tenantRepository, session, extraFilters, paging, queryRtId, resolvedTenantId,
                    AggregationLimitOf(server)),
                _ => new PersistedRuntimeQueryResponse
                {
                    IsSuccess = false,
                    ErrorMessage = $"Unknown persisted query subtype: {rtQuery.GetType().Name}",
                    QueryRtId = queryRtId,
                    QuerySubtype = rtQuery.GetType().Name,
                    TenantId = resolvedTenantId
                }
            };
        }
        catch (Exception ex)
        {
            return new PersistedRuntimeQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = SecretErrors.Describe(ex),
                QueryRtId = queryRtId,
                TenantId = resolvedTenantId
            };
        }
    }

    /// <summary>Execute a transient aggregation query over runtime entities of a CK type.</summary>
    [McpServerTool(Name = "query_entities_aggregation")]
    [Description(
        "Execute a transient aggregation query over runtime entities of the given CK type. Returns a single " +
        "row with the requested aggregations under their aliases (or default names like 'sum_Power'). Use " +
        "query_entities_grouping if you want groups. Equivalent to GraphQL Runtime.TransientQuery.Aggregation. " +
        "The tool counts the matching entities first and refuses the call when the filter matches more than the " +
        "aggregation limit (default 1000, configurable; see DynamicTools:MaxAggregationEntityCount): the error names " +
        "the CK type, the count and the limit; narrow the filter.")]
    public static async Task<AggregationResultResponse> QueryEntitiesAggregation(
        McpServer server,
        [Description("CK type id, preferably the full id from search_types, e.g. 'EnergyCommunity-1.0.0/Sensor-1'.")] string ckTypeId,
        [Description("Aggregation columns to compute. At least one required.")]
        List<AggregationColumnDto> aggregations,
        [Description("Optional filter (And/Or with nested support).")] FieldFilterCriteriaDto? filters = null,
        [Description("Tenant id. Falls back to URL route.")] string? tenantId = null)
        => await RunQuery(server, ckTypeId, aggregations, filters, groupByAttributePaths: null, groupPaging: null,
            tenantId);

    /// <summary>Execute a transient grouped aggregation query.</summary>
    [McpServerTool(Name = "query_entities_grouping")]
    [Description(
        "Execute a transient grouped-aggregation query. Returns one row per distinct combination of " +
        "groupByAttributePaths values; each row carries the group-key columns plus the aggregation aliases. " +
        "Equivalent to GraphQL Runtime.TransientQuery.GroupingAggregation. The groups are paged: without take the " +
        "default page size is 100, the maximum is 1000 (lower if configured; see paging.maxTake) and a larger take is " +
        "refused (never silently capped). The result's paging block says whether more groups exist (hasMore) and " +
        "gives nextSkip; pass it as skip to fetch the next page. Like query_entities_aggregation the tool counts the " +
        "matching entities first and refuses the call above the aggregation limit (default 1000, configurable); " +
        "narrow the filter.")]
    public static async Task<AggregationResultResponse> QueryEntitiesGrouping(
        McpServer server,
        [Description("CK type id.")] string ckTypeId,
        [Description("Attribute paths to group by (e.g. ['FacilityId', 'Region']).")]
        List<string> groupByAttributePaths,
        [Description("Aggregation columns to compute. At least one required.")]
        List<AggregationColumnDto> aggregations,
        [Description("Optional filter (And/Or with nested support).")] FieldFilterCriteriaDto? filters = null,
        [Description("Number of groups to skip (default 0). Use nextSkip of the previous result's paging block.")]
        int? skip = null,
        [Description("Page size: maximum number of groups to return (default 100, maximum 1000 unless configured " +
                     "lower; a larger value is refused).")]
        int? take = null,
        [Description("Tenant id. Falls back to URL route.")] string? tenantId = null)
    {
        // AB#10356: the groups are paged like entity queries (default 100, maximum 1000, refused above).
        var (paging, pagingError) = QueryPaging.Resolve(server, take, skip, "take", "skip");
        if (paging == null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = pagingError };
        }

        return await RunQuery(server, ckTypeId, aggregations, filters, groupByAttributePaths, paging, tenantId);
    }

    private static async Task<AggregationResultResponse> RunQuery(
        McpServer server,
        string ckTypeId,
        List<AggregationColumnDto>? aggregations,
        FieldFilterCriteriaDto? filters,
        List<string>? groupByAttributePaths,
        QueryPaging? groupPaging,
        string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(ckTypeId))
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = "ckTypeId is required." };
        }

        var aggError = AggregationMapper.Validate(aggregations);
        if (aggError != null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = aggError };
        }

        if (groupByAttributePaths != null)
        {
            var grpError = AggregationMapper.ValidateGroupBy(groupByAttributePaths);
            if (grpError != null)
            {
                return new AggregationResultResponse { IsSuccess = false, ErrorMessage = grpError };
            }
        }

        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = security.Error };
        }

        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var resolvedTenantId = tenantRepository.TenantId;

        // AB#5543: Secret attributes can be neither aggregated nor grouped, and filtered only with IsNull /
        // IsNotNull. Refuse before the engine round-trip with the same error code the engine uses.
        var ckCacheService = server.Services!.GetRequiredService<ICkCacheService>();

        // AB#6998: accept the full id that search_types returns as well as the runtime form; unknown or ambiguous ids
        // get an error that names the full ids of the candidates.
        await tenantRepository.LoadCacheForTenantAsync(ckCacheService);
        var typeResolution = CkTypeIdResolver.Resolve(ckCacheService, resolvedTenantId, ckTypeId);
        if (typeResolution.Type == null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = typeResolution.Error };
        }

        ckTypeId = CkTypeIdResolver.ToRtCkId(typeResolution.Type);
        // AB#8043: a Hidden attribute is neither aggregated, grouped nor filtered on (group keys and min/max would
        // return its value, a filter would test it). Checked before the Secret rule, which covers fewer operators.
        var secretUsage = AttributeAccessGuard.FindHiddenUsage(ckCacheService, resolvedTenantId, ckTypeId,
                              aggregations!.Select(a => (a.AttributePath, $"aggregation '{a.Function}'"))
                                  .Concat((groupByAttributePaths ?? []).Select(g => ((string?)g, "group-by")))
                                  .Concat(RuntimeEntityCrudTools.AllFilterUsages(filters)))
                          ?? SecretAttributePaths.FindNotQueryableUsage(ckCacheService, resolvedTenantId, ckTypeId,
                              aggregations!.Select(a => (a.AttributePath, $"aggregation '{a.Function}'"))
                                  .Concat((groupByAttributePaths ?? []).Select(g => ((string?)g, "group-by")))
                                  .Concat(RuntimeEntityCrudTools.SecretRelevantFilterUsages(filters)));
        if (secretUsage != null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = secretUsage };
        }

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            await tenantRepository.GetCkTypeGraphAsync(new RtCkId<CkTypeId>(ckTypeId));

            var queryOperation = RtEntityQueryOptions.Create();

            if (filters != null)
            {
                BuildTypedFilters(filters, queryOperation);
            }

            // AB#10356 (interim until AB#8917): the engine aggregates in memory over every matching entity document,
            // so count first (no document is loaded) and refuse above the limit.
            var tooMany = await CheckAggregationSizeAsync(tenantRepository, session, new RtCkId<CkTypeId>(ckTypeId),
                queryOperation, AggregationLimitOf(server));
            if (tooMany != null)
            {
                return new AggregationResultResponse { IsSuccess = false, ErrorMessage = tooMany, TenantId = resolvedTenantId };
            }

            // Either grouped (Field aggregation) or scalar (Result aggregation), exclusive.
            AggregationInput aggregationInput = groupByAttributePaths != null
                ? queryOperation.AggregateFieldGroupBy(groupByAttributePaths.ToArray())
                : queryOperation.AggregateResult();

            AggregationMapper.ApplyToAggregationInput(aggregationInput, aggregations!);

            // Engine call. skip/take MUST be null (no paging), matching the GraphQL resolvers
            // (RuntimeModelQuery passes offset/first, both null for aggregation queries):
            // - take: 0 builds a MongoDB $limit(0) stage, which the driver rejects with
            //   "Value is not greater than 0: 0. (Parameter 'limit')" (AB#4562).
            // - The engine computes the aggregation result in memory over the returned entity
            //   page (SingleOriginRtQuery.CalculateAggregations), so any page smaller than the
            //   full filtered set would silently produce wrong aggregates.
            var results = await tenantRepository.GetRtEntitiesByTypeAsync(
                session,
                new RtCkId<CkTypeId>(ckTypeId),
                queryOperation,
                skip: null,
                take: null);

            var rows = groupByAttributePaths != null
                ? ProjectGroupedResults(results.FieldAggregationResult, aggregations!)
                : ProjectScalarResult(results.AggregationResult, aggregations!);

            // AB#10356: one page of groups.
            QueryPagingInfo? pagingInfo = null;
            if (groupPaging != null)
            {
                (rows, pagingInfo) = groupPaging.Apply(rows);
            }

            return new AggregationResultResponse
            {
                IsSuccess = true,
                TenantId = resolvedTenantId,
                Rows = rows,
                RowCount = rows.Count,
                Paging = pagingInfo,
                Message = rows.Count == 0
                    ? "No rows produced (possibly no entities matched the filters)."
                    : $"{rows.Count} row(s) produced."
            };
        }
        catch (Exception ex)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = SecretErrors.Describe(ex) };
        }
    }

    private static List<Dictionary<string, object?>> ProjectScalarResult(
        AggregationResult? scalar,
        IReadOnlyList<AggregationColumnDto> columns)
    {
        if (scalar == null)
        {
            return [];
        }

        var row = BuildAggregationRow(scalar, columns);
        return [row];
    }

    private static List<Dictionary<string, object?>> ProjectGroupedResults(
        IEnumerable<FieldAggregationResult>? groups,
        IReadOnlyList<AggregationColumnDto> columns)
    {
        if (groups == null)
        {
            return [];
        }

        var rows = new List<Dictionary<string, object?>>();
        foreach (var group in groups)
        {
            var row = BuildAggregationRow(group, columns);

            // Prepend the group-by key columns.
            var keys = group.Keys.ToList();
            var paths = group.GroupByAttributePaths.ToList();
            for (var i = 0; i < paths.Count; i++)
            {
                var key = paths[i];
                var value = i < keys.Count ? keys[i] : null;
                row[key] = value;
            }

            rows.Add(row);
        }

        return rows;
    }

    private static Dictionary<string, object?> BuildAggregationRow(
        AggregationResult source,
        IReadOnlyList<AggregationColumnDto> columns)
    {
        var row = new Dictionary<string, object?>();

        foreach (var col in columns)
        {
            var alias = AggregationMapper.DeriveAlias(col);
            object? value = col.Function switch
            {
                AggregationFunctionDto.count when string.IsNullOrWhiteSpace(col.AttributePath) =>
                    source.Count,
                AggregationFunctionDto.count => FindStat(source.CountStatistics, col.AttributePath!),
                AggregationFunctionDto.sum => FindStat(source.SumStatistics, col.AttributePath!),
                AggregationFunctionDto.avg => FindStat(source.AvgStatistics, col.AttributePath!),
                AggregationFunctionDto.min => FindStat(source.MinStatistics, col.AttributePath!),
                AggregationFunctionDto.max => FindStat(source.MaxStatistics, col.AttributePath!),
                _ => null
            };

            row[alias] = value;
        }

        return row;
    }

    private static object? FindStat(IEnumerable<StatisticsResult> stats, string attributePath) =>
        stats.FirstOrDefault(s =>
            string.Equals(s.AttributePath, attributePath, StringComparison.OrdinalIgnoreCase))
            ?.Value;

    // ── Persisted-query executors ────────────────────────────────────────────────────────────

    private static async Task<PersistedRuntimeQueryResponse> ExecutePersistedSimpleAsync(
        RtSimpleRtQuery query,
        ITenantRepository tenantRepository,
        IOctoSession session,
        IRtEntityToDtoMapper rtEntityToDtoMapper,
        FieldFilterCriteriaDto? extraFilters,
        QueryPaging paging,
        string queryRtId,
        string resolvedTenantId)
    {
        var ckTypeId = query.QueryCkTypeId;
        var queryOptions = RtEntityQueryOptions.Create();

        ApplyPersistedFieldFilters(query.FieldFilter, queryOptions);
        if (extraFilters != null)
        {
            BuildTypedFilters(extraFilters, queryOptions);
        }

        var results = await tenantRepository.GetRtEntitiesByTypeAsync(
            session, ckTypeId, queryOptions, paging.Skip, paging.Take);

        var entities = results.Items
            .Select(e => rtEntityToDtoMapper.ConvertToDto(
                resolvedTenantId, e, AttributeValueResolveFlags.ResolveEnumsToNames))
            .ToList();

        // Filter projected attributes to the persisted column list — keeps response shape tight.
        var columnPaths = query.Columns?.ToList() ?? [];
        if (columnPaths.Count > 0)
        {
            var pathSet = new HashSet<string>(columnPaths, StringComparer.OrdinalIgnoreCase);
            foreach (var entity in entities)
            {
                RuntimeEntityCrudTools.FilterAttributes(entity, pathSet);
            }
        }

        return new PersistedRuntimeQueryResponse
        {
            IsSuccess = true,
            TenantId = resolvedTenantId,
            QueryRtId = queryRtId,
            QuerySubtype = nameof(RtSimpleRtQuery),
            CkTypeId = ckTypeId.ToString(),
            Entities = entities,
            RowCount = entities.Count,
            TotalCount = results.TotalCount,
            Paging = paging.ToInfo(entities.Count, results.TotalCount)
        };
    }

    private static async Task<PersistedRuntimeQueryResponse> ExecutePersistedAggregationAsync(
        RtAggregationRtQuery query,
        ITenantRepository tenantRepository,
        IOctoSession session,
        FieldFilterCriteriaDto? extraFilters,
        string queryRtId,
        string resolvedTenantId,
        int aggregationLimit)
    {
        var ckTypeId = query.QueryCkTypeId;
        var columns = MapPersistedAggregationColumns(query.Columns);

        var queryOptions = RtEntityQueryOptions.Create();
        ApplyPersistedFieldFilters(query.FieldFilter, queryOptions);
        if (extraFilters != null)
        {
            BuildTypedFilters(extraFilters, queryOptions);
        }

        // AB#10356: count first, refuse above the limit (see RunQuery).
        var tooMany = await CheckAggregationSizeAsync(tenantRepository, session, ckTypeId, queryOptions,
            aggregationLimit);
        if (tooMany != null)
        {
            return new PersistedRuntimeQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = tooMany,
                TenantId = resolvedTenantId,
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtAggregationRtQuery),
                CkTypeId = ckTypeId.ToString()
            };
        }

        var aggregationInput = queryOptions.AggregateResult();
        AggregationMapper.ApplyToAggregationInput(aggregationInput, columns);

        // skip/take must be null — see the AB#4562 note in RunQuery.
        var results = await tenantRepository.GetRtEntitiesByTypeAsync(
            session, ckTypeId, queryOptions, skip: null, take: null);

        var rows = ProjectScalarResult(results.AggregationResult, columns);

        return new PersistedRuntimeQueryResponse
        {
            IsSuccess = true,
            TenantId = resolvedTenantId,
            QueryRtId = queryRtId,
            QuerySubtype = nameof(RtAggregationRtQuery),
            CkTypeId = ckTypeId.ToString(),
            Rows = rows,
            RowCount = rows.Count
        };
    }

    private static async Task<PersistedRuntimeQueryResponse> ExecutePersistedGroupingAsync(
        RtGroupingAggregationRtQuery query,
        ITenantRepository tenantRepository,
        IOctoSession session,
        FieldFilterCriteriaDto? extraFilters,
        QueryPaging paging,
        string queryRtId,
        string resolvedTenantId,
        int aggregationLimit)
    {
        var ckTypeId = query.QueryCkTypeId;
        var groupBy = query.GroupingColumns?.ToArray() ?? [];
        if (groupBy.Length == 0)
        {
            return new PersistedRuntimeQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = "Persisted grouping aggregation query has no GroupingColumns.",
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtGroupingAggregationRtQuery),
                CkTypeId = ckTypeId.ToString(),
                TenantId = resolvedTenantId
            };
        }

        var columns = MapPersistedAggregationColumns(query.Columns);

        var queryOptions = RtEntityQueryOptions.Create();
        ApplyPersistedFieldFilters(query.FieldFilter, queryOptions);
        if (extraFilters != null)
        {
            BuildTypedFilters(extraFilters, queryOptions);
        }

        // AB#10356: count first, refuse above the limit (see RunQuery).
        var tooMany = await CheckAggregationSizeAsync(tenantRepository, session, ckTypeId, queryOptions,
            aggregationLimit);
        if (tooMany != null)
        {
            return new PersistedRuntimeQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = tooMany,
                TenantId = resolvedTenantId,
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtGroupingAggregationRtQuery),
                CkTypeId = ckTypeId.ToString()
            };
        }

        var aggregationInput = queryOptions.AggregateFieldGroupBy(groupBy);
        AggregationMapper.ApplyToAggregationInput(aggregationInput, columns);

        // skip/take must be null — see the AB#4562 note in RunQuery.
        var results = await tenantRepository.GetRtEntitiesByTypeAsync(
            session, ckTypeId, queryOptions, skip: null, take: null);

        // AB#10356: one page of groups.
        var (rows, pagingInfo) = paging.Apply(ProjectGroupedResults(results.FieldAggregationResult, columns));

        return new PersistedRuntimeQueryResponse
        {
            IsSuccess = true,
            TenantId = resolvedTenantId,
            QueryRtId = queryRtId,
            QuerySubtype = nameof(RtGroupingAggregationRtQuery),
            CkTypeId = ckTypeId.ToString(),
            Rows = rows,
            RowCount = rows.Count,
            Paging = pagingInfo
        };
    }

    /// <summary>The aggregation limit of AB#10356 (<see cref="Options.DynamicToolOptions.GetEffectiveMaxAggregationEntityCount" />).</summary>
    private static int AggregationLimitOf(McpServer server) =>
        QueryPaging.OptionsOf(server).GetEffectiveMaxAggregationEntityCount();

    /// <summary>
    ///     AB#10356, interim until AB#8917 pushes the aggregation into MongoDB: counts the entities the aggregation would
    ///     load (<see cref="ITenantRepository.CountRtEntitiesByTypeAsync" /> builds the same query with the same security,
    ///     type and field filters and loads no document, AB#8895) and returns the error when there are more than
    ///     <paramref name="limit" />, else null. Call it before the aggregation is added to <paramref name="queryOptions" />.
    /// </summary>
    private static async Task<string?> CheckAggregationSizeAsync(ITenantRepository tenantRepository,
        IOctoSession session, RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions queryOptions, int limit)
    {
        var matching = await tenantRepository.CountRtEntitiesByTypeAsync(session, ckTypeId, queryOptions);
        return matching > limit
            ? $"The filter matches {matching} entities of CK type '{ckTypeId}', more than the aggregation limit of " +
              $"{limit}: an aggregation still reads every matching entity (AB#8917). Narrow the filter so that at most " +
              $"{limit} entities match."
            : null;
    }

    /// <summary>Maps the persisted AggregationQueryColumn list to the MCP-side DTO shape.</summary>
    internal static List<AggregationColumnDto> MapPersistedAggregationColumns(
        IEnumerable<RtAggregationQueryColumnRecord>? persistedColumns)
    {
        if (persistedColumns == null)
        {
            return [];
        }

        return persistedColumns
            .Select(c => new AggregationColumnDto
            {
                AttributePath = c.AttributePath,
                Function = AggregationMapper.MapCkAggregationName(c.AggregationType.ToString())
            })
            .ToList();
    }

    /// <summary>
    ///     Applies the persisted query's FieldFilter (a CK-encoded list of comparisons) onto the engine-side
    ///     <see cref="RtEntityQueryOptions"/>. The persisted operator enum aligns numerically with the engine
    ///     <see cref="FieldFilterOperator"/> — mirroring the cast pattern used in the GraphQL resolvers
    ///     (RtQueryDtoType.CreateRtQueryDto).
    /// </summary>
    private static void ApplyPersistedFieldFilters(
        IEnumerable<RtFieldFilterRecord>? persistedFilter,
        RtEntityQueryOptions queryOptions)
    {
        if (persistedFilter == null)
        {
            return;
        }

        foreach (var f in persistedFilter)
        {
            queryOptions.FieldFilter(f.AttributePath, FieldFilterOperatorDtoExtensions.FromCkModelEnum(f.Operator),
                f.ComparisonValue);
        }
    }

    // ── Filter binding — copied from RuntimeEntityCrudTools to avoid coupling ────────────────

    private static void BuildTypedFilters(FieldFilterCriteriaDto filterCriteriaDto,
        FieldFilterCriteria fieldFilterCriteria)
    {
        foreach (var filter in filterCriteriaDto.Fields)
        {
            switch (filter.Operator)
            {
                case FilterOperatorDto.Equals:
                    fieldFilterCriteria.FieldEquals(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.NotEquals:
                    fieldFilterCriteria.FieldNotEquals(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.GreaterThan:
                    fieldFilterCriteria.FieldGreaterThan(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.GreaterThanOrEqual:
                    fieldFilterCriteria.FieldGreaterThanOrEqual(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.LessThan:
                    fieldFilterCriteria.FieldLessThan(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.LessThanOrEqual:
                    fieldFilterCriteria.FieldLessThanOrEqual(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.Between:
                    fieldFilterCriteria.FieldBetween(filter.AttributePath, filter.Value, filter.SecondValue);
                    break;
                case FilterOperatorDto.In when filter.Value is IEnumerable<object> values:
                    fieldFilterCriteria.FieldIn(filter.AttributePath, values);
                    break;
                case FilterOperatorDto.NotIn when filter.Value is IEnumerable<object> notInValues:
                    fieldFilterCriteria.FieldNotIn(filter.AttributePath, notInValues);
                    break;
                case FilterOperatorDto.Contains:
                    fieldFilterCriteria.FieldContains(filter.AttributePath, filter.Value?.ToString());
                    break;
                case FilterOperatorDto.StartsWith:
                    fieldFilterCriteria.FieldStartsWith(filter.AttributePath, filter.Value?.ToString());
                    break;
                case FilterOperatorDto.EndsWith:
                    fieldFilterCriteria.FieldEndsWith(filter.AttributePath, filter.Value?.ToString());
                    break;
                case FilterOperatorDto.IsNull:
                    fieldFilterCriteria.FieldIsNull(filter.AttributePath);
                    break;
                case FilterOperatorDto.IsNotNull:
                    fieldFilterCriteria.FieldIsNotNull(filter.AttributePath);
                    break;
                case FilterOperatorDto.Regex:
                    fieldFilterCriteria.FieldMatchRegex(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.Like:
                    fieldFilterCriteria.FieldLike(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.AnyEq:
                    fieldFilterCriteria.FieldAnyEq(filter.AttributePath, filter.Value);
                    break;
                case FilterOperatorDto.AnyLike:
                    fieldFilterCriteria.FieldAnyLike(filter.AttributePath, filter.Value);
                    break;
                // In/NotIn already handled above when filter.Value is an IEnumerable<object>.
                // Anything not matched at this point is a value-shape mismatch on In/NotIn
                // (caller passed a non-collection) — fall through silently to preserve the
                // legacy behavior of skipping that filter entry rather than failing the whole call.
                case FilterOperatorDto.In:
                case FilterOperatorDto.NotIn:
                    break;
                default:
                    throw new ArgumentOutOfRangeException(nameof(filter.Operator), filter.Operator,
                        $"Unknown filter operator: {filter.Operator}");
            }
        }

        if (filterCriteriaDto.NestedFilters?.Any() == true)
        {
            foreach (var nestedDto in filterCriteriaDto.NestedFilters)
            {
                var nested = FieldFilterCriteria.Create((LogicalOperators)nestedDto.Operator);
                BuildTypedFilters(nestedDto, nested);
                fieldFilterCriteria.AddNestedFilter(nested);
            }
        }
    }
}
