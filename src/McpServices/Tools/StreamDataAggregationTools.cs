using Meshmakers.Octo.Communication.Contracts.DataTransferObjects;
using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.Models.Aggregation;
using Meshmakers.Octo.Backend.McpServices.Models.Filters;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Models.System.Generated.System.v2;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.StreamData;
using Meshmakers.Octo.Runtime.Engine.CrateDb;
using Meshmakers.Octo.Runtime.Engine.StreamData;
using ModelContextProtocol.Server;
using System.Globalization;

// ReSharper disable UnusedMember.Global

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     Time-series stream-data query tools. Wraps <see cref="IStreamDataRepository"/> against a
///     CkArchive runtime id; the target CK type is resolved from the archive snapshot so callers
///     don't have to repeat it. Mirrors the four GraphQL StreamData.TransientStreamDataQuery
///     sub-queries (Simple, Aggregation, GroupingAggregation, Downsampling).
/// </summary>
[McpServerToolType]
public sealed class StreamDataAggregationTools
{
    /// <summary>Execute a persisted stream-data query (RtStreamDataQuery) by RtId.</summary>
    [McpServerTool(Name = "execute_stream_data_query")]
    [Description(
        "Execute a persisted stream-data query by RtId. Loads the RtStreamDataQuery entity, reads its " +
        "ArchiveRtId, and dispatches on the CK subtype: RtSimpleSdQuery returns raw time-series rows, " +
        "RtAggregationSdQuery / RtGroupingAggregationSdQuery return scalar / grouped aggregations, and " +
        "RtDownsamplingSdQuery returns time-bucketed rows. Optional from/to/limit/sourceRtIds and " +
        "extraFilters override the persisted defaults; extraFilters AND-combine. Mirrors GraphQL " +
        "StreamData.StreamDataQuery.")]
    public static async Task<PersistedStreamDataQueryResponse> ExecuteStreamDataQuery(
        McpServer server,
        [Description("Runtime id of the persisted RtStreamDataQuery entity to execute.")] string queryRtId,
        [Description("Optional override of start time (UTC).")] DateTime? fromOverride = null,
        [Description("Optional override of end time (UTC).")] DateTime? toOverride = null,
        [Description("Optional override of row / bucket limit.")] int? limitOverride = null,
        [Description("Optional override of source rtIds.")] List<string>? sourceRtIdsOverride = null,
        [Description("Optional additional field filters AND-combined with the persisted filters.")]
        FieldFilterCriteriaDto? extraFilters = null,
        [Description("Tenant id. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(queryRtId))
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = "queryRtId is required."
            };
        }

        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = security.Error,
                QueryRtId = queryRtId
            };
        }

        var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var tenantContext = await tenantResolution.GetTenantContextAsync(tenantId);
        var resolvedTenantId = tenantRepository.TenantId;

        var streamRepo = tenantContext.GetStreamDataRepository();
        if (streamRepo == null)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = "Stream data is not enabled for this tenant. Use enable_stream_data first.",
                QueryRtId = queryRtId,
                TenantId = resolvedTenantId
            };
        }

        using var session = await tenantRepository.GetSessionAsync(security.SecurityContext!);
        session.StartTransaction();

        try
        {
            var queryId = new OctoObjectId(queryRtId);
            // AB#8355: a deleted (archived) query is not found; the plain lookup by id returns archived entities too.
            var loaded = await tenantRepository.GetActiveRtEntityByRtIdAsync<RtStreamDataQuery>(session, queryId);
            if (loaded == null)
            {
                return new PersistedStreamDataQueryResponse
                {
                    IsSuccess = false,
                    ErrorMessage = $"Persisted stream-data query '{queryRtId}' not found.",
                    QueryRtId = queryRtId,
                    TenantId = resolvedTenantId
                };
            }

            if (string.IsNullOrWhiteSpace(loaded.ArchiveRtId))
            {
                return new PersistedStreamDataQueryResponse
                {
                    IsSuccess = false,
                    ErrorMessage = $"Persisted stream-data query '{queryRtId}' is missing ArchiveRtId.",
                    QueryRtId = queryRtId,
                    QuerySubtype = loaded.GetType().Name,
                    TenantId = resolvedTenantId
                };
            }

            var archiveRtId = new OctoObjectId(loaded.ArchiveRtId);
            var ckTypeId = loaded.QueryCkTypeId;

            // CK-type permission gate (AB#5038). Mirrors asset-repo's StreamDataQuery persisted-query
            // resolver, which guards on the persisted QueryCkTypeId — not on an archive snapshot.
            var denied = await DataPermissionStreamGuard.EnsureStreamReadAllowedAsync(
                server, tenantRepository, resolvedTenantId, ckTypeId, security.SecurityContext);
            if (denied != null)
            {
                return new PersistedStreamDataQueryResponse
                {
                    IsSuccess = false,
                    ErrorMessage = denied,
                    QueryRtId = queryRtId,
                    QuerySubtype = loaded.GetType().Name,
                    ArchiveRtId = loaded.ArchiveRtId,
                    TenantId = resolvedTenantId
                };
            }

            var extraMappedFilters = MapFieldFilters(extraFilters);
            var sourceRtIdOverrideList = MapRtIds(sourceRtIdsOverride);
            // The result keys of aggregation subtypes are the archive's storage names (AB#7919).
            StreamDataFieldResolver? fieldResolver = null;
            if (loaded is not RtSimpleSdQuery)
            {
                var archiveStore = tenantContext.GetArchiveRuntimeStore();
                var archiveSnapshot = archiveStore != null ? await archiveStore.GetAsync(archiveRtId) : null;
                fieldResolver = archiveSnapshot != null ? StreamDataFieldResolver.CreateForArchive(archiveSnapshot) : null;
            }

            return loaded switch
            {
                RtSimpleSdQuery simple => await ExecutePersistedSimpleAsync(
                    simple, streamRepo, archiveRtId, ckTypeId, fromOverride, toOverride, limitOverride,
                    sourceRtIdOverrideList, extraMappedFilters, queryRtId, resolvedTenantId),
                RtAggregationSdQuery aggregation => await ExecutePersistedAggregationAsync(
                    aggregation, streamRepo, archiveRtId, ckTypeId, fromOverride, toOverride,
                    sourceRtIdOverrideList, extraMappedFilters, queryRtId, resolvedTenantId, fieldResolver),
                RtGroupingAggregationSdQuery grouping => await ExecutePersistedGroupingAsync(
                    grouping, streamRepo, archiveRtId, ckTypeId, fromOverride, toOverride,
                    sourceRtIdOverrideList, extraMappedFilters, queryRtId, resolvedTenantId, fieldResolver),
                RtDownsamplingSdQuery downsampling => await ExecutePersistedDownsamplingAsync(
                    downsampling, streamRepo, archiveRtId, ckTypeId, fromOverride, toOverride,
                    limitOverride, sourceRtIdOverrideList, extraMappedFilters, queryRtId, resolvedTenantId,
                    fieldResolver),
                _ => new PersistedStreamDataQueryResponse
                {
                    IsSuccess = false,
                    ErrorMessage = $"Unknown persisted stream-data query subtype: {loaded.GetType().Name}",
                    QueryRtId = queryRtId,
                    QuerySubtype = loaded.GetType().Name,
                    ArchiveRtId = loaded.ArchiveRtId,
                    TenantId = resolvedTenantId
                }
            };
        }
        catch (Exception ex)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = SecretErrors.Describe(ex),
                QueryRtId = queryRtId,
                TenantId = resolvedTenantId
            };
        }
    }

    /// <summary>Raw time-series values from an archive — column projection + optional filters.</summary>
    [McpServerTool(Name = "query_stream_data_simple")]
    [Description(
        "Read raw time-series rows from an archive. Returns the requested column paths plus per-row " +
        "metadata (rtId, timestamp, etc.) for each point in [from, to). Use this for individual sensor " +
        "readings; use _aggregation / _downsampling for summary statistics. Equivalent to GraphQL " +
        "StreamData.TransientStreamDataQuery.Simple.")]
    public static async Task<StreamDataResultResponse> QuerySimple(
        McpServer server,
        [Description("Archive runtime id.")] string archiveRtId,
        [Description("Attribute paths (columns) to project from the archive.")]
        List<string> columnPaths,
        [Description("Optional start of time range (UTC).")] DateTime? from = null,
        [Description("Optional end of time range (UTC).")] DateTime? to = null,
        [Description("Optional cap on number of rows.")] int? limit = null,
        [Description("Optional sort columns.")] List<SortColumnDto>? sort = null,
        [Description("Optional filter (And/Or with nested support).")] FieldFilterCriteriaDto? filters = null,
        [Description("Optional list of source-entity rtIds to restrict to.")] List<string>? sourceRtIds = null,
        [Description("Tenant id. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(archiveRtId))
        {
            return new StreamDataResultResponse { IsSuccess = false, ErrorMessage = "archiveRtId is required." };
        }

        if (columnPaths == null || columnPaths.Count == 0)
        {
            return new StreamDataResultResponse
            {
                IsSuccess = false,
                ErrorMessage = "columnPaths must contain at least one path."
            };
        }

        var ctx = await StreamDataContext.TryResolveAsync(server, archiveRtId, tenantId);
        if (ctx.Error != null)
        {
            return new StreamDataResultResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var options = StreamDataQueryOptions.Create()
                .WithCkTypeId(ctx.CkTypeId!)
                .WithColumns(columnPaths)
                .WithRtIds(MapRtIds(sourceRtIds))
                .WithTimeRange(from, to)
                .WithLimit(limit)
                .WithSortOrders(MapSortOrders(sort))
                .WithFieldFilters(MapFieldFilters(filters));

            var result = await ctx.Repo!.ExecuteQueryAsync(new OctoObjectId(archiveRtId), options);

            return new StreamDataResultResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                ArchiveRtId = archiveRtId,
                Rows = result.Rows.Select(MapRow).ToList(),
                TotalCount = result.TotalCount
            };
        }
        catch (Exception ex)
        {
            return new StreamDataResultResponse { IsSuccess = false, ErrorMessage = SecretErrors.Describe(ex) };
        }
    }

    /// <summary>Aggregate over a time-series archive without grouping.</summary>
    [McpServerTool(Name = "query_stream_data_aggregation")]
    [Description(
        "Compute scalar aggregations over the rows in [from, to). Returns one row with the requested " +
        "aliases. Functions: count, sum, avg, min, max, integral. 'integral' is the step integral of a numeric " +
        "column over [from, to) in value unit x hours (a power column in W gives Wh; divide by 1000 for kWh): the " +
        "last value holds until the next row, the last row before 'from' carries in, gaps are not interpolated, " +
        "several rtIds are summed, an empty window gives null; from and to are REQUIRED with 'integral'; raw " +
        "archives only. Equivalent to GraphQL StreamData.TransientStreamDataQuery.Aggregation.")]
    public static async Task<AggregationResultResponse> QueryAggregation(
        McpServer server,
        string archiveRtId,
        List<AggregationColumnDto> aggregations,
        [Description("Optional start of time range (UTC).")] DateTime? from = null,
        [Description("Optional end of time range (UTC).")] DateTime? to = null,
        FieldFilterCriteriaDto? filters = null,
        List<string>? sourceRtIds = null,
        string? tenantId = null)
    {
        var validation = ValidateAggregationCall(archiveRtId, aggregations, groupByPaths: null)
                         ?? AggregationMapper.ValidateIntegralWindow(aggregations, from, to);
        if (validation != null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = validation };
        }

        var ctx = await StreamDataContext.TryResolveAsync(server, archiveRtId, tenantId);
        if (ctx.Error != null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var options = StreamDataAggregationQueryOptions.Create()
                .WithCkTypeId(ctx.CkTypeId!)
                .WithAggregationColumns(AggregationMapper.ToEngineColumns(aggregations))
                .WithRtIds(MapRtIds(sourceRtIds))
                .WithTimeRange(from, to)
                .WithFieldFilters(MapFieldFilters(filters));

            var result = await ctx.Repo!.ExecuteAggregationQueryAsync(
                new OctoObjectId(archiveRtId), options);

            var rows = ProjectStreamAggregationRows(result, aggregations, groupByPaths: null, ctx.FieldResolver);

            return new AggregationResultResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Rows = rows,
                RowCount = rows.Count
            };
        }
        catch (Exception ex)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = SecretErrors.Describe(ex) };
        }
    }

    /// <summary>Aggregate over a time-series archive, grouped by attribute paths.</summary>
    [McpServerTool(Name = "query_stream_data_grouping")]
    [Description(
        "Compute aggregations grouped by attribute paths. Returns one row per distinct group with the " +
        "group-key columns plus the aggregation aliases. Functions: count, sum, avg, min, max, integral. " +
        "'integral' is the step integral over [from, to) per group in value unit x hours (W -> Wh, /1000 for kWh); " +
        "from and to are REQUIRED with 'integral'. Equivalent to GraphQL " +
        "StreamData.TransientStreamDataQuery.GroupingAggregation.")]
    public static async Task<AggregationResultResponse> QueryGrouping(
        McpServer server,
        string archiveRtId,
        List<string> groupByAttributePaths,
        List<AggregationColumnDto> aggregations,
        DateTime? from = null,
        DateTime? to = null,
        FieldFilterCriteriaDto? filters = null,
        List<string>? sourceRtIds = null,
        string? tenantId = null)
    {
        var validation = ValidateAggregationCall(archiveRtId, aggregations, groupByAttributePaths)
                         ?? AggregationMapper.ValidateIntegralWindow(aggregations, from, to);
        if (validation != null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = validation };
        }

        var ctx = await StreamDataContext.TryResolveAsync(server, archiveRtId, tenantId);
        if (ctx.Error != null)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var options = StreamDataGroupedAggregationQueryOptions.Create()
                .WithCkTypeId(ctx.CkTypeId!)
                .WithGroupByColumns(groupByAttributePaths)
                .WithAggregationColumns(AggregationMapper.ToEngineColumns(aggregations))
                .WithRtIds(MapRtIds(sourceRtIds))
                .WithTimeRange(from, to)
                .WithFieldFilters(MapFieldFilters(filters));

            var result = await ctx.Repo!.ExecuteGroupedAggregationQueryAsync(
                new OctoObjectId(archiveRtId), options);

            var rows = ProjectStreamAggregationRows(result, aggregations, groupByAttributePaths, ctx.FieldResolver);

            return new AggregationResultResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Rows = rows,
                RowCount = rows.Count
            };
        }
        catch (Exception ex)
        {
            return new AggregationResultResponse { IsSuccess = false, ErrorMessage = SecretErrors.Describe(ex) };
        }
    }

    /// <summary>Time-bucketed aggregation over a time-series archive.</summary>
    [McpServerTool(Name = "query_stream_data_downsampling")]
    [Description(
        "Aggregate the [from, to) range into <= limit equally-spaced time buckets. Each output row " +
        "carries the aggregation aliases for that bucket — the server picks the bucket size. " +
        "Functions: count, sum, avg, min, max ('integral' is not supported per bucket; use " +
        "query_stream_data_aggregation or _grouping). " +
        "Local-day bins (AB#7362): with timeZone, binIntervalDays or binOrigin the bins are local calendar days " +
        "instead of equal-width UTC buckets - each bin starts at binOrigin (HH:mm, default 00:00) local time in " +
        "timeZone (IANA id, default UTC) and spans binIntervalDays days (default 1), so a bin is 23, 24 or 25 hours " +
        "across DST changes; limit is then ignored. Gas day example: timeZone 'Europe/Vienna', binOrigin '06:00', " +
        "binIntervalDays 1. A day without values is returned with count 0. " +
        "Equivalent to GraphQL StreamData.TransientStreamDataQuery.Downsampling.")]
    public static async Task<DownsamplingResultResponse> QueryDownsampling(
        McpServer server,
        string archiveRtId,
        List<AggregationColumnDto> aggregations,
        [Description("Start of time range (UTC), required.")] DateTime from,
        [Description("End of time range (UTC), required.")] DateTime to,
        [Description("Maximum number of output buckets; server picks bin size from this. Ignored with local-day bins.")] int limit = 100,
        FieldFilterCriteriaDto? filters = null,
        List<string>? sourceRtIds = null,
        [Description("Optional IANA time zone the bins are cut in, e.g. 'Europe/Vienna'. Turns on local-day bins (default UTC when only binIntervalDays or binOrigin is given).")]
        string? timeZone = null,
        [Description("Optional width of one local-day bin in whole days (1 to 10000, default 1). Turns on local-day bins.")]
        int? binIntervalDays = null,
        [Description("Optional local time of day at which a bin starts, HH:mm from 00:00 to 23:59 (e.g. '06:00' for a gas day, default 00:00). Turns on local-day bins.")]
        string? binOrigin = null,
        string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(archiveRtId))
        {
            return new DownsamplingResultResponse { IsSuccess = false, ErrorMessage = "archiveRtId is required." };
        }

        var bins = ParseLocalDayBins(timeZone, binIntervalDays, binOrigin);
        if (bins.Error != null)
        {
            return new DownsamplingResultResponse { IsSuccess = false, ErrorMessage = bins.Error };
        }

        var aggError = AggregationMapper.Validate(aggregations)
                       ?? AggregationMapper.ValidateStreamDataColumns(aggregations);
        if (aggError != null)
        {
            return new DownsamplingResultResponse { IsSuccess = false, ErrorMessage = aggError };
        }

        if (from >= to)
        {
            return new DownsamplingResultResponse
            {
                IsSuccess = false,
                ErrorMessage = $"Invalid time window: from ({from:O}) must be strictly less than to ({to:O})."
            };
        }

        // Local-day bins ignore limit (the engine sizes them from the range), so it is only checked without them.
        if (!bins.HasLocalDayBins && limit <= 0)
        {
            return new DownsamplingResultResponse
            {
                IsSuccess = false,
                ErrorMessage = "limit must be > 0."
            };
        }

        var ctx = await StreamDataContext.TryResolveAsync(server, archiveRtId, tenantId);
        if (ctx.Error != null)
        {
            return new DownsamplingResultResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            var options = StreamDataDownsamplingQueryOptions.Create()
                .WithCkTypeId(ctx.CkTypeId!)
                .WithAggregationColumns(AggregationMapper.ToEngineColumns(aggregations))
                .WithTimeRange(from, to)
                .WithLimit(limit)
                .WithRtIds(MapRtIds(sourceRtIds))
                .WithFieldFilters(MapFieldFilters(filters));
            if (bins.HasLocalDayBins)
            {
                // The engine sizes local-day bins from the range; limit does not decide their number (AB#7360).
                options.WithTimeZone(bins.TimeZone).WithBinInterval(bins.Interval).WithBinOrigin(bins.Origin)
                    .WithLimit(null);
            }

            var result = await ctx.Repo!.ExecuteDownsamplingQueryAsync(
                new OctoObjectId(archiveRtId), options);

            var rows = result.Rows.Select(r => BuildBucketRow(r, aggregations, ctx.FieldResolver)).ToList();

            return new DownsamplingResultResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                ArchiveRtId = archiveRtId,
                Rows = rows,
                RowCount = rows.Count
            };
        }
        catch (Exception ex)
        {
            return new DownsamplingResultResponse { IsSuccess = false, ErrorMessage = SecretErrors.Describe(ex) };
        }
    }

    // ── Local-day bins (AB#7362) ─────────────────────────────────────────────

    private static readonly string[] BinOriginFormats = [@"hh\:mm", @"h\:mm"];

    /// <summary>Parsed local-day bin arguments of <c>query_stream_data_downsampling</c>, or the validation error.</summary>
    internal sealed record LocalDayBinArgs(string? TimeZone, TimeSpan? Interval, TimeSpan? Origin, string? Error)
    {
        /// <summary>True when a time zone, an interval or an origin was given.</summary>
        public bool HasLocalDayBins => TimeZone != null || Interval != null || Origin != null;
    }

    /// <summary>
    ///     Parses and validates <c>timeZone</c>, <c>binIntervalDays</c> and <c>binOrigin</c> the way the GraphQL
    ///     downsampling arguments are (AB#7361): <c>binOrigin</c> is <c>HH:mm</c> in <c>[00:00, 23:59]</c>, the interval
    ///     is 1 to <see cref="DownsamplingBinAxis.MaxBins"/> whole days, and the engine's own rules (unknown time zone)
    ///     run through <see cref="DownsamplingBinAxis.Resolve"/> before any query. All null means no local-day bins.
    /// </summary>
    internal static LocalDayBinArgs ParseLocalDayBins(string? timeZone, int? binIntervalDays, string? binOrigin)
    {
        var zone = string.IsNullOrWhiteSpace(timeZone) ? null : timeZone.Trim();

        TimeSpan? interval = null;
        if (binIntervalDays is { } days)
        {
            if (days < 1 || days > DownsamplingBinAxis.MaxBins)
            {
                return new LocalDayBinArgs(null, null, null,
                    $"binIntervalDays {days} is invalid. It is the width of one bin in whole local days and must be " +
                    $"between 1 and {DownsamplingBinAxis.MaxBins}.");
            }

            interval = TimeSpan.FromDays(days);
        }

        TimeSpan? origin = null;
        if (!string.IsNullOrWhiteSpace(binOrigin))
        {
            if (!TimeSpan.TryParseExact(binOrigin.Trim(), BinOriginFormats, CultureInfo.InvariantCulture, out var parsed)
                || parsed < TimeSpan.Zero || parsed >= TimeSpan.FromDays(1))
            {
                return new LocalDayBinArgs(null, null, null,
                    $"binOrigin '{binOrigin}' is invalid. It is the local time of day at which a bin starts, written " +
                    "HH:mm from 00:00 to 23:59 (e.g. '06:00' for a gas day).");
            }

            origin = parsed;
        }

        var args = new LocalDayBinArgs(zone, interval, origin, null);
        if (!args.HasLocalDayBins)
        {
            return args;
        }

        try
        {
            DownsamplingBinAxis.Resolve(StreamDataDownsamplingQueryOptions.Create()
                .WithTimeZone(zone).WithBinInterval(interval).WithBinOrigin(origin));
        }
        catch (DownsamplingBinOptionsInvalidException ex)
        {
            return args with { Error = ex.Message };
        }

        return args;
    }

    // ── Shared validation + projection helpers ──────────────────────────────

    private static string? ValidateAggregationCall(string? archiveRtId,
        IReadOnlyList<AggregationColumnDto>? aggregations,
        IReadOnlyList<string>? groupByPaths)
    {
        if (string.IsNullOrWhiteSpace(archiveRtId))
        {
            return "archiveRtId is required.";
        }

        // Stream-data aggregation and grouping are where the engine serves 'integral' (AB#7919).
        var aggError = AggregationMapper.Validate(aggregations, allowIntegral: true)
                       ?? AggregationMapper.ValidateStreamDataColumns(aggregations!);
        if (aggError != null)
        {
            return aggError;
        }

        if (groupByPaths != null)
        {
            return AggregationMapper.ValidateGroupBy(groupByPaths);
        }

        return null;
    }

    private static List<Dictionary<string, object?>> ProjectStreamAggregationRows(
        StreamDataQueryResult result,
        IReadOnlyList<AggregationColumnDto> aggregations,
        IReadOnlyList<string>? groupByPaths,
        StreamDataFieldResolver? fieldResolver)
    {
        // For stream-data aggregations the engine returns one StreamDataRow per group (or one row
        // total for non-grouped). Group columns are keyed by their storage name (`obiscode`,
        // `amountunit`), aggregation values by `{column}_{token}` (`amountvalue_sum`), see EngineValue.
        // The MCP response keys them by the logical path and the MCP alias (AB#5346).

        return result.Rows.Select(row =>
        {
            var dict = new Dictionary<string, object?>();

            if (groupByPaths != null)
            {
                foreach (var path in groupByPaths)
                {
                    // The engine keys a group column by its storage name (lower-cased for data-stream
                    // attributes, camelCase for built-ins such as rtId).
                    var groupKey = fieldResolver?.Resolve(path)?.CrateDbName ?? EngineColumnName(path);
                    dict[path] = row.Values.TryGetValue(groupKey, out var v) || row.Values.TryGetValue(path, out v)
                        ? v
                        : null;
                }
            }

            foreach (var col in aggregations)
            {
                dict[AggregationMapper.DeriveAlias(col)] = EngineValue(row, col, fieldResolver);
            }

            return dict;
        }).ToList();
    }

    private static Dictionary<string, object?> BuildBucketRow(StreamDataRow row,
        IReadOnlyList<AggregationColumnDto> aggregations, StreamDataFieldResolver? fieldResolver)
    {
        var dict = new Dictionary<string, object?>
        {
            ["bucketStart"] = AsUtc(row.Timestamp)
        };

        foreach (var col in aggregations)
        {
            dict[AggregationMapper.DeriveAlias(col)] = EngineValue(row, col, fieldResolver);
        }

        return dict;
    }

    // The engine returns a fixed-width bucket (CrateDB DATE_BIN, no zone) as Unspecified; the instant is UTC.
    private static DateTime? AsUtc(DateTime? timestamp) => timestamp?.Kind switch
    {
        DateTimeKind.Unspecified => DateTime.SpecifyKind(timestamp.Value, DateTimeKind.Utc),
        DateTimeKind.Local => timestamp.Value.ToUniversalTime(),
        _ => timestamp
    };

    /// <summary>
    ///     Reads one aggregation value from an engine row. The CrateDB repository keys aggregation results
    ///     <c>{column}_{token}</c> (e.g. <c>power_avg</c>, <c>amountvalue_count</c>), where <c>column</c> is the
    ///     storage name the archive's field resolver gives (lower-cased concatenated path for a data-stream
    ///     attribute, the versioned physical name for a computed column); the rollup chain path writes the same
    ///     shape. AB#7919 / AB#5346: the tools used to look up <c>{Function}({path})</c>, a key the engine never
    ///     writes, so every value came back null. That key is no longer read: no engine version writes it.
    /// </summary>
    private static object? EngineValue(StreamDataRow row, AggregationColumnDto col,
        StreamDataFieldResolver? fieldResolver)
    {
        // Every caller validates the columns first (ValidateStreamDataColumns), ad-hoc and persisted queries
        // alike, so a column without a path does not reach this point; the guard only keeps the lookup safe.
        if (string.IsNullOrWhiteSpace(col.AttributePath))
        {
            return null;
        }

        var column = fieldResolver?.Resolve(col.AttributePath!)?.CrateDbName
                     ?? EngineColumnName(col.AttributePath!);
        return row.Values.TryGetValue($"{column}_{AggregationMapper.EngineResultToken(col.Function)}", out var value)
            ? value
            : null;
    }

    /// <summary>
    ///     Same rule as the engine's internal <c>ColumnNameMapper.PathToColumnName</c>: path segments concatenated
    ///     and lower-cased (<c>Sensor.Power</c> -> <c>sensorpower</c>). Used when no field resolver is at hand
    ///     (rollup chain reads use the logical path).
    /// </summary>
    internal static string EngineColumnName(string attributePath) =>
        attributePath.Replace(".", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    // ── Persisted stream-data executors ──────────────────────────────────────────────────────

    private static async Task<PersistedStreamDataQueryResponse> ExecutePersistedSimpleAsync(
        RtSimpleSdQuery query,
        IStreamDataRepository streamRepo,
        OctoObjectId archiveRtId,
        RtCkId<CkTypeId> ckTypeId,
        DateTime? fromOverride,
        DateTime? toOverride,
        int? limitOverride,
        IReadOnlyList<OctoObjectId>? sourceRtIdsOverride,
        IReadOnlyList<FieldFilter>? extraFilters,
        string queryRtId,
        string resolvedTenantId)
    {
        var columnPaths = query.Columns?.ToList() ?? [];
        var rtIds = sourceRtIdsOverride
                   ?? query.RtIds?.Select(id => new OctoObjectId(id)).ToList();
        var sortOrders = query.Sorting?
            .Select(s => new SortOrderItem(s.AttributePath, (SortOrders)(int)s.SortOrder))
            .ToList();

        var options = StreamDataQueryOptions.Create()
            .WithCkTypeId(ckTypeId)
            .WithColumns(columnPaths)
            .WithRtIds(rtIds)
            .WithTimeRange(fromOverride ?? query.From, toOverride ?? query.To)
            .WithLimit(limitOverride ?? (query.Limit.HasValue ? (int)query.Limit.Value : null))
            .WithSortOrders(sortOrders)
            .WithFieldFilters(MergePersistedAndExtraFilters(query.FieldFilter, extraFilters));

        var result = await streamRepo.ExecuteQueryAsync(archiveRtId, options);

        var streamRows = result.Rows.Select(MapRow).ToList();
        return new PersistedStreamDataQueryResponse
        {
            IsSuccess = true,
            TenantId = resolvedTenantId,
            QueryRtId = queryRtId,
            QuerySubtype = nameof(RtSimpleSdQuery),
            ArchiveRtId = archiveRtId.ToString(),
            CkTypeId = ckTypeId.ToString(),
            StreamRows = streamRows,
            RowCount = streamRows.Count,
            TotalCount = result.TotalCount
        };
    }

    private static async Task<PersistedStreamDataQueryResponse> ExecutePersistedAggregationAsync(
        RtAggregationSdQuery query,
        IStreamDataRepository streamRepo,
        OctoObjectId archiveRtId,
        RtCkId<CkTypeId> ckTypeId,
        DateTime? fromOverride,
        DateTime? toOverride,
        IReadOnlyList<OctoObjectId>? sourceRtIdsOverride,
        IReadOnlyList<FieldFilter>? extraFilters,
        string queryRtId,
        string resolvedTenantId,
        StreamDataFieldResolver? fieldResolver)
    {
        var columns = RuntimeAggregationTools.MapPersistedAggregationColumns(query.Columns);
        // A persisted query written via generic CRUD may carry a column without a path: refuse it here with
        // the actionable message instead of letting the engine fail on it.
        var columnError = AggregationMapper.ValidateStreamDataColumns(columns)
                          ?? AggregationMapper.ValidateIntegralWindow(
                              columns, fromOverride ?? query.From, toOverride ?? query.To);
        if (columnError != null)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = columnError,
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtAggregationSdQuery),
                ArchiveRtId = archiveRtId.ToString(),
                CkTypeId = ckTypeId.ToString(),
                TenantId = resolvedTenantId
            };
        }

        var rtIds = sourceRtIdsOverride
                   ?? query.RtIds?.Select(id => new OctoObjectId(id)).ToList();

        var options = StreamDataAggregationQueryOptions.Create()
            .WithCkTypeId(ckTypeId)
            .WithAggregationColumns(AggregationMapper.ToEngineColumns(columns))
            .WithRtIds(rtIds)
            .WithTimeRange(fromOverride ?? query.From, toOverride ?? query.To)
            .WithFieldFilters(MergePersistedAndExtraFilters(query.FieldFilter, extraFilters));

        var result = await streamRepo.ExecuteAggregationQueryAsync(archiveRtId, options);
        var rows = ProjectStreamAggregationRows(result, columns, groupByPaths: null, fieldResolver);

        return new PersistedStreamDataQueryResponse
        {
            IsSuccess = true,
            TenantId = resolvedTenantId,
            QueryRtId = queryRtId,
            QuerySubtype = nameof(RtAggregationSdQuery),
            ArchiveRtId = archiveRtId.ToString(),
            CkTypeId = ckTypeId.ToString(),
            Rows = rows,
            RowCount = rows.Count
        };
    }

    private static async Task<PersistedStreamDataQueryResponse> ExecutePersistedGroupingAsync(
        RtGroupingAggregationSdQuery query,
        IStreamDataRepository streamRepo,
        OctoObjectId archiveRtId,
        RtCkId<CkTypeId> ckTypeId,
        DateTime? fromOverride,
        DateTime? toOverride,
        IReadOnlyList<OctoObjectId>? sourceRtIdsOverride,
        IReadOnlyList<FieldFilter>? extraFilters,
        string queryRtId,
        string resolvedTenantId,
        StreamDataFieldResolver? fieldResolver)
    {
        var groupBy = query.GroupingColumns?.ToList() ?? [];
        if (groupBy.Count == 0)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = "Persisted grouping aggregation query has no GroupingColumns.",
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtGroupingAggregationSdQuery),
                ArchiveRtId = archiveRtId.ToString(),
                CkTypeId = ckTypeId.ToString(),
                TenantId = resolvedTenantId
            };
        }

        var columns = RuntimeAggregationTools.MapPersistedAggregationColumns(query.Columns);
        // A persisted query written via generic CRUD may carry a column without a path: refuse it here with
        // the actionable message instead of letting the engine fail on it.
        var columnError = AggregationMapper.ValidateStreamDataColumns(columns)
                          ?? AggregationMapper.ValidateIntegralWindow(
                              columns, fromOverride ?? query.From, toOverride ?? query.To);
        if (columnError != null)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = columnError,
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtGroupingAggregationSdQuery),
                ArchiveRtId = archiveRtId.ToString(),
                CkTypeId = ckTypeId.ToString(),
                TenantId = resolvedTenantId
            };
        }

        var rtIds = sourceRtIdsOverride
                   ?? query.RtIds?.Select(id => new OctoObjectId(id)).ToList();

        var options = StreamDataGroupedAggregationQueryOptions.Create()
            .WithCkTypeId(ckTypeId)
            .WithGroupByColumns(groupBy)
            .WithAggregationColumns(AggregationMapper.ToEngineColumns(columns))
            .WithRtIds(rtIds)
            .WithTimeRange(fromOverride ?? query.From, toOverride ?? query.To)
            .WithFieldFilters(MergePersistedAndExtraFilters(query.FieldFilter, extraFilters));

        var result = await streamRepo.ExecuteGroupedAggregationQueryAsync(archiveRtId, options);
        var rows = ProjectStreamAggregationRows(result, columns, groupBy, fieldResolver);

        return new PersistedStreamDataQueryResponse
        {
            IsSuccess = true,
            TenantId = resolvedTenantId,
            QueryRtId = queryRtId,
            QuerySubtype = nameof(RtGroupingAggregationSdQuery),
            ArchiveRtId = archiveRtId.ToString(),
            CkTypeId = ckTypeId.ToString(),
            Rows = rows,
            RowCount = rows.Count
        };
    }

    private static async Task<PersistedStreamDataQueryResponse> ExecutePersistedDownsamplingAsync(
        RtDownsamplingSdQuery query,
        IStreamDataRepository streamRepo,
        OctoObjectId archiveRtId,
        RtCkId<CkTypeId> ckTypeId,
        DateTime? fromOverride,
        DateTime? toOverride,
        int? limitOverride,
        IReadOnlyList<OctoObjectId>? sourceRtIdsOverride,
        IReadOnlyList<FieldFilter>? extraFilters,
        string queryRtId,
        string resolvedTenantId,
        StreamDataFieldResolver? fieldResolver)
    {
        var effectiveFrom = fromOverride ?? query.From;
        var effectiveTo = toOverride ?? query.To;
        var effectiveLimit = limitOverride
                              ?? (query.Limit.HasValue ? (int)query.Limit.Value : (int?)null);

        // Downsampling has strict input invariants — the engine enforces from < to and limit > 0.
        // Surface them upfront so the caller gets an actionable error rather than an engine exception.
        if (!effectiveFrom.HasValue || !effectiveTo.HasValue || effectiveFrom >= effectiveTo)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = "Downsampling requires from < to (either persisted or overridden).",
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtDownsamplingSdQuery),
                ArchiveRtId = archiveRtId.ToString(),
                CkTypeId = ckTypeId.ToString(),
                TenantId = resolvedTenantId
            };
        }

        if (!effectiveLimit.HasValue || effectiveLimit.Value <= 0)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = "Downsampling requires a positive bucket limit (either persisted or overridden).",
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtDownsamplingSdQuery),
                ArchiveRtId = archiveRtId.ToString(),
                CkTypeId = ckTypeId.ToString(),
                TenantId = resolvedTenantId
            };
        }

        var columns = RuntimeAggregationTools.MapPersistedAggregationColumns(query.Columns);
        // A column without a path is refused like in the ad-hoc tools; of the functions only the integral is
        // checked here, the others keep the engine's own validation.
        var columnError = AggregationMapper.ValidateStreamDataColumns(columns)
                          ?? (columns.Any(c => c.Function == AggregationFunctionDto.integral)
                              ? "'integral' is not supported in downsampling queries; use a persisted aggregation " +
                                "or grouping query with from and to."
                              : null);
        if (columnError != null)
        {
            return new PersistedStreamDataQueryResponse
            {
                IsSuccess = false,
                ErrorMessage = columnError,
                QueryRtId = queryRtId,
                QuerySubtype = nameof(RtDownsamplingSdQuery),
                ArchiveRtId = archiveRtId.ToString(),
                CkTypeId = ckTypeId.ToString(),
                TenantId = resolvedTenantId
            };
        }

        var rtIds = sourceRtIdsOverride
                   ?? query.RtIds?.Select(id => new OctoObjectId(id)).ToList();

        var options = StreamDataDownsamplingQueryOptions.Create()
            .WithCkTypeId(ckTypeId)
            .WithAggregationColumns(AggregationMapper.ToEngineColumns(columns))
            .WithTimeRange(effectiveFrom, effectiveTo)
            .WithLimit(effectiveLimit.Value)
            .WithRtIds(rtIds)
            .WithFieldFilters(MergePersistedAndExtraFilters(query.FieldFilter, extraFilters));

        var result = await streamRepo.ExecuteDownsamplingQueryAsync(archiveRtId, options);
        var rows = result.Rows.Select(r => BuildBucketRow(r, columns, fieldResolver)).ToList();

        return new PersistedStreamDataQueryResponse
        {
            IsSuccess = true,
            TenantId = resolvedTenantId,
            QueryRtId = queryRtId,
            QuerySubtype = nameof(RtDownsamplingSdQuery),
            ArchiveRtId = archiveRtId.ToString(),
            CkTypeId = ckTypeId.ToString(),
            Rows = rows,
            RowCount = rows.Count
        };
    }

    /// <summary>
    ///     Maps persisted CK field-filter records to engine <see cref="FieldFilter"/> records and concats
    ///     them with the runtime override filters (AND-combined per the persisted-query spec).
    /// </summary>
    private static IReadOnlyList<FieldFilter>? MergePersistedAndExtraFilters(
        IEnumerable<RtFieldFilterRecord>? persistedFilters,
        IReadOnlyList<FieldFilter>? extraFilters)
    {
        var mapped = persistedFilters?
            .Select(f => new FieldFilter(
                f.AttributePath,
                FieldFilterOperatorDtoExtensions.FromCkModelEnum(f.Operator),
                f.ComparisonValue,
                null))
            .ToList();

        if (mapped is null || mapped.Count == 0)
        {
            return extraFilters;
        }

        if (extraFilters is null || extraFilters.Count == 0)
        {
            return mapped;
        }

        return mapped.Concat(extraFilters).ToList();
    }

    private static StreamDataRowResponse MapRow(StreamDataRow row) => new()
    {
        RtId = row.RtId?.ToString(),
        CkTypeId = row.CkTypeId?.FullName,
        Timestamp = row.Timestamp,
        RtWellKnownName = row.RtWellKnownName,
        Values = new Dictionary<string, object?>(row.Values)
    };

    private static IReadOnlyList<OctoObjectId>? MapRtIds(IReadOnlyList<string>? ids) =>
        ids == null || ids.Count == 0
            ? null
            : ids.Select(s => new OctoObjectId(s)).ToList();

    private static IReadOnlyList<SortOrderItem>? MapSortOrders(IReadOnlyList<SortColumnDto>? sort) =>
        sort == null || sort.Count == 0
            ? null
            : sort.Select(s => new SortOrderItem(
                    s.AttributePath,
                    s.Direction == SortDirectionDto.desc ? SortOrders.Descending : SortOrders.Ascending))
                .ToList();

    private static IReadOnlyList<FieldFilter>? MapFieldFilters(FieldFilterCriteriaDto? criteria)
    {
        if (criteria == null || criteria.Fields == null || criteria.Fields.Count == 0)
        {
            return null;
        }

        return criteria.Fields.Select(f => new FieldFilter(
                f.AttributePath,
                MapFilterOperator(f.Operator),
                f.Value,
                f.SecondValue))
            .ToList();
    }

    /// <summary>
    ///     Maps the MCP-side <see cref="FilterOperatorDto"/> to the engine's <see cref="FieldFilterOperator"/>.
    ///     Throws on an unknown DTO value so a typo doesn't silently degrade to equality matching (the
    ///     previous behavior, which masked real filter bugs).
    /// </summary>
    internal static FieldFilterOperator MapFilterOperator(FilterOperatorDto op) => op switch
    {
        FilterOperatorDto.Equals => FieldFilterOperator.Equals,
        FilterOperatorDto.NotEquals => FieldFilterOperator.NotEquals,
        FilterOperatorDto.GreaterThan => FieldFilterOperator.GreaterThan,
        FilterOperatorDto.GreaterThanOrEqual => FieldFilterOperator.GreaterEqualThan,
        FilterOperatorDto.LessThan => FieldFilterOperator.LessThan,
        FilterOperatorDto.LessThanOrEqual => FieldFilterOperator.LessEqualThan,
        FilterOperatorDto.In => FieldFilterOperator.In,
        FilterOperatorDto.NotIn => FieldFilterOperator.NotIn,
        FilterOperatorDto.Between => FieldFilterOperator.Between,
        FilterOperatorDto.Contains => FieldFilterOperator.Contains,
        FilterOperatorDto.StartsWith => FieldFilterOperator.StartsWith,
        FilterOperatorDto.EndsWith => FieldFilterOperator.EndsWith,
        FilterOperatorDto.IsNull => FieldFilterOperator.IsNull,
        FilterOperatorDto.IsNotNull => FieldFilterOperator.IsNotNull,
        FilterOperatorDto.Regex => FieldFilterOperator.MatchRegEx,
        FilterOperatorDto.Like => FieldFilterOperator.Like,
        FilterOperatorDto.AnyEq => FieldFilterOperator.AnyEq,
        FilterOperatorDto.AnyLike => FieldFilterOperator.AnyLike,
        _ => throw new ArgumentOutOfRangeException(nameof(op), op,
            $"Unknown filter operator: {op}")
    };
}

/// <summary>
///     Resolves the <see cref="IStreamDataRepository" />, archive snapshot, and target CK type id for a
///     given archive runtime id and MCP session. Encapsulates the cascade of nullable accessors
///     (StreamData not enabled, archive doesn't exist, …) into a single result.
/// </summary>
internal sealed record StreamDataContext(
    IStreamDataRepository? Repo,
    RtCkId<CkTypeId>? CkTypeId,
    string? TenantId,
    string? Error,
    StreamDataFieldResolver? FieldResolver = null)
{
    public static async Task<StreamDataContext> TryResolveAsync(
        McpServer server, string archiveRtId, string? tenantIdParam)
    {
        try
        {
            var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();

            // Tenant-claim gate (AB#5030) + caller identity. The engine-side archive stores this context
            // hands out (GetStreamDataRepository / GetArchiveRuntimeStore) open their OWN system sessions
            // internally, so row-level data-permission enforcement does not reach the archive rows — a
            // known, documented gap. The tenant gate here and the CK-type gate below (AB#5038) are
            // therefore the whole barrier on this path.
            var access = await RuntimeSecurityContextResolver.ResolveAsync(
                server, tenantResolution, tenantIdParam);
            if (access.Error != null)
            {
                return new StreamDataContext(null, null, access.ResolvedTenantId, access.Error);
            }

            var ctx = await tenantResolution.GetTenantContextAsync(tenantIdParam);

            var streamRepo = ctx.GetStreamDataRepository();
            if (streamRepo == null)
            {
                return new StreamDataContext(null, null, null,
                    "Stream data is not enabled for this tenant. Use enable_stream_data first.");
            }

            var archiveStore = ctx.GetArchiveRuntimeStore();
            var snapshot = await archiveStore.GetAsync(new OctoObjectId(archiveRtId));
            if (snapshot == null)
            {
                return new StreamDataContext(null, null, null,
                    $"Archive '{archiveRtId}' not found.");
            }

            // CK-type permission gate (AB#5038) — same decision and same wording as the asset-repo
            // GraphQL DataPermissionStreamGuard, so a caller gets the identical answer on both surfaces.
            var tenantRepository = await tenantResolution.GetTenantRepositoryAsync(tenantIdParam);
            var denied = await DataPermissionStreamGuard.EnsureStreamReadAllowedAsync(
                server, tenantRepository, tenantRepository.TenantId, snapshot.TargetCkTypeId,
                access.SecurityContext);
            if (denied != null)
            {
                return new StreamDataContext(null, null, ctx.TenantId, denied);
            }

            return new StreamDataContext(streamRepo, snapshot.TargetCkTypeId, ctx.TenantId, null,
                StreamDataFieldResolver.CreateForArchive(snapshot));
        }
        catch (Exception ex)
        {
            return new StreamDataContext(null, null, null, ex.Message);
        }
    }
}
