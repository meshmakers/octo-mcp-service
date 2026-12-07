namespace Meshmakers.Octo.Backend.McpServices.Options;

/// <summary>
///     Configuration options for dynamic tool generation and caching
/// </summary>
public class DynamicToolOptions
{
    /// <summary>
    ///     Enable dynamic tool generation based on CK models
    /// </summary>
    public bool EnableDynamicToolGeneration { get; set; } = true;

    /// <summary>
    ///     Cache duration for CK type graphs in minutes
    /// </summary>
    public int CkTypeGraphCacheDurationMinutes { get; set; } = 30;

    /// <summary>
    ///     Hard page size limit of the query tools (MaxPageSize of Feature AB#8793). It cannot be raised by
    ///     configuration: a <see cref="MaxQueryResultLimit" /> above it takes no effect (the effective maximum stays
    ///     1000) and the health check reports the misconfiguration.
    /// </summary>
    public const int MaxPageSize = 1000;

    /// <summary>
    ///     Maximum number of entities a query tool returns in a single call (<c>query_entities</c>,
    ///     <c>query_entities_simple</c>, <c>navigate_associations</c>, <c>get_association_tree</c> roots and
    ///     <c>execute_runtime_query</c>). A larger requested limit is refused, never silently capped (AB#8904).
    ///     May be lowered; values above <see cref="MaxPageSize" /> (1000) are ignored (see
    ///     <see cref="GetEffectiveMaxQueryResultLimit" />).
    /// </summary>
    public int MaxQueryResultLimit { get; set; } = MaxPageSize;

    /// <summary>
    ///     Page size the query tools use when the caller passes no limit/take (AB#8904). Values above the effective
    ///     maximum are lowered to it.
    /// </summary>
    public int DefaultQueryLimit { get; set; } = 100;

    /// <summary>
    ///     The maximum the query tools enforce: <see cref="MaxQueryResultLimit" /> between 1 and
    ///     <see cref="MaxPageSize" />; a value of 0 or less falls back to <see cref="MaxPageSize" />.
    /// </summary>
    public int GetEffectiveMaxQueryResultLimit() =>
        MaxQueryResultLimit > 0 ? Math.Min(MaxQueryResultLimit, MaxPageSize) : MaxPageSize;

    /// <summary>
    ///     The page size the query tools use without a limit: <see cref="DefaultQueryLimit" />, at most
    ///     <see cref="GetEffectiveMaxQueryResultLimit" />; a value of 0 or less falls back to 100.
    /// </summary>
    public int GetEffectiveDefaultQueryLimit()
    {
        var max = GetEffectiveMaxQueryResultLimit();
        return Math.Min(DefaultQueryLimit > 0 ? DefaultQueryLimit : 100, max);
    }

    /// <summary>
    ///     Default of <see cref="MaxAssociationTreeDepth" /> (AB#9101).
    /// </summary>
    public const int DefaultMaxAssociationTreeDepth = 5;

    /// <summary>
    ///     Largest <c>maxDepth</c> that <c>get_association_tree</c> accepts (AB#9101); a larger value is refused before any
    ///     engine query runs. A value of 0 or less falls back to <see cref="DefaultMaxAssociationTreeDepth" /> (5).
    /// </summary>
    public int MaxAssociationTreeDepth { get; set; } = DefaultMaxAssociationTreeDepth;

    /// <summary>
    ///     The depth limit <c>get_association_tree</c> enforces: <see cref="MaxAssociationTreeDepth" />, or
    ///     <see cref="DefaultMaxAssociationTreeDepth" /> when it is 0 or less.
    /// </summary>
    public int GetEffectiveMaxAssociationTreeDepth() =>
        MaxAssociationTreeDepth > 0 ? MaxAssociationTreeDepth : DefaultMaxAssociationTreeDepth;

    /// <summary>
    ///     Default of <see cref="MaxAssociationTreeNodes" /> (AB#9101).
    /// </summary>
    public const int DefaultMaxAssociationTreeNodes = 5000;

    /// <summary>
    ///     Largest value <see cref="MaxAssociationTreeNodes" /> may take; a larger configured value is ignored (the default
    ///     applies, a warning is logged at startup).
    /// </summary>
    public const int MaxAssociationTreeNodesCeiling = 100_000;

    /// <summary>
    ///     Most nodes (roots and children of every depth) one <c>get_association_tree</c> call returns (AB#9101). The child
    ///     pages are bounded per node; this budget bounds the whole tree. When it is used up the tool stops reading
    ///     children, marks the result as truncated and leaves a continuation hint on every node it did not expand. A caller
    ///     can lower the budget with <c>maxNodes</c>, never raise it. A value of 0 or less, or above
    ///     <see cref="MaxAssociationTreeNodesCeiling" />, falls back to <see cref="DefaultMaxAssociationTreeNodes" />.
    /// </summary>
    public int MaxAssociationTreeNodes { get; set; } = DefaultMaxAssociationTreeNodes;

    /// <summary>
    ///     True when <see cref="MaxAssociationTreeNodes" /> is within 1 and <see cref="MaxAssociationTreeNodesCeiling" />.
    /// </summary>
    public bool IsMaxAssociationTreeNodesValid() =>
        MaxAssociationTreeNodes is > 0 and <= MaxAssociationTreeNodesCeiling;

    /// <summary>
    ///     The node budget <c>get_association_tree</c> enforces: <see cref="MaxAssociationTreeNodes" /> when valid, else
    ///     <see cref="DefaultMaxAssociationTreeNodes" />.
    /// </summary>
    public int GetEffectiveMaxAssociationTreeNodes() =>
        IsMaxAssociationTreeNodesValid() ? MaxAssociationTreeNodes : DefaultMaxAssociationTreeNodes;

    /// <summary>
    ///     Most entities an aggregation or grouping tool (<c>query_entities_aggregation</c>,
    ///     <c>query_entities_grouping</c>, the aggregation subtypes of <c>execute_runtime_query</c>) may aggregate in one
    ///     call (AB#10356). The engine still aggregates in memory over every matching entity document (until AB#8917), so
    ///     the tools count the matching entities first and refuse the call above this limit. A value of 0 or less falls
    ///     back to <see cref="GetEffectiveMaxQueryResultLimit" /> (1000).
    /// </summary>
    public int MaxAggregationEntityCount { get; set; }

    /// <summary>
    ///     The limit the aggregation tools enforce: <see cref="MaxAggregationEntityCount" />, or
    ///     <see cref="GetEffectiveMaxQueryResultLimit" /> when it is 0 or less.
    /// </summary>
    public int GetEffectiveMaxAggregationEntityCount() =>
        MaxAggregationEntityCount > 0 ? MaxAggregationEntityCount : GetEffectiveMaxQueryResultLimit();

    /// <summary>
    ///     Enable detailed error responses for debugging
    /// </summary>
    public bool EnableDetailedErrors { get; set; } = false;

    /// <summary>
    ///     Timeout for long-running analytics operations in seconds
    /// </summary>
    public int AnalyticsTimeoutSeconds { get; set; } = 300;

    /// <summary>
    ///     Enable tool usage statistics collection
    /// </summary>
    public bool EnableToolStatistics { get; set; } = true;

    /// <summary>
    ///     Models to preload for faster tool generation
    /// </summary>
    public string[] PreloadModels { get; set; } =
    [
        "System-1.0.0",
        "Basic-1.0.0",
        "EnergyCommunity-1.0.0",
        "Industry.Basic-1.0.0"
    ];

    /// <summary>
    ///     Types to exclude from dynamic tool generation
    /// </summary>
    public string[] ExcludedTypes { get; set; } =
    [
        "System-1.0.0/AutoIncrement-1.0.0",
        "System-1.0.0/Tenant-1.0.0"
    ];

    /// <summary>
    ///     Enable domain-specific tool categories
    /// </summary>
    public DomainToolOptions DomainTools { get; set; } = new();
}

/// <summary>
///     Configuration for domain-specific tools
/// </summary>
public class DomainToolOptions
{
    /// <summary>
    ///     Enable energy community specific tools
    /// </summary>
    public bool EnableEnergyTools { get; set; } = true;

    /// <summary>
    ///     Enable industrial IoT and maintenance tools
    /// </summary>
    public bool EnableIndustryTools { get; set; } = true;

    /// <summary>
    ///     Enable advanced analytics and reporting tools
    /// </summary>
    public bool EnableAnalyticsTools { get; set; } = true;

    /// <summary>
    ///     Enable environmental monitoring tools
    /// </summary>
    public bool EnableEnvironmentTools { get; set; } = false;

    /// <summary>
    ///     Maximum date range for analytics queries in days
    /// </summary>
    public int MaxAnalyticsDateRangeDays { get; set; } = 365;

    /// <summary>
    ///     Enable forecasting capabilities
    /// </summary>
    public bool EnableForecasting { get; set; } = true;
}