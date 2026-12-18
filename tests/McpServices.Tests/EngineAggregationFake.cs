using System.Reflection;
using System.Runtime.ExceptionServices;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Engine.MongoDb.RuntimeQueries;
using Meshmakers.Octo.Runtime.Engine.Repositories.Query;

namespace McpServices.Tests;

/// <summary>
///     A stand-in for the engine's runtime query that bounds an aggregation like the real one: it takes the limits from
///     the ambient <see cref="RuntimeAggregationBound.Current" />, "loads" at most the engine's own load limit and runs
///     the engine's own <c>RuntimeAggregationBound.Check</c> over the loaded entities. So a refusal in a test is raised by
///     <see cref="RuntimeAggregationBound" />, and without a scope nothing is refused and everything is loaded.
/// </summary>
internal sealed class EngineAggregationFake(ICkCacheService ckCacheService, string tenantId)
{
    private static readonly MethodInfo CheckMethod =
        (typeof(RuntimeAggregationBound).GetMethod("Check", BindingFlags.NonPublic | BindingFlags.Static)
         ?? throw new InvalidOperationException("RuntimeAggregationBound.Check not found; adapt this fake to the engine."))
        .MakeGenericMethod(typeof(RtEntity));

    private static readonly PropertyInfo LoadLimitProperty =
        typeof(RuntimeAggregationLimits).GetProperty("LoadLimit", BindingFlags.NonPublic | BindingFlags.Instance)
        ?? throw new InvalidOperationException("RuntimeAggregationLimits.LoadLimit not found; adapt this fake.");

    /// <summary>The entities that match the filter.</summary>
    public IReadOnlyList<RtEntity> Matching { get; set; } = [];

    /// <summary>Documents the last query loaded.</summary>
    public int Loaded { get; private set; }

    /// <summary>The limits the last query ran under.</summary>
    public RuntimeAggregationLimits? SeenLimits { get; private set; }

    public ResultSet<RtEntity> Run(RtCkId<CkTypeId> ckTypeId, RtEntityQueryOptions options, AggregationResult? scalar,
        IEnumerable<FieldAggregationResult>? grouped)
    {
        var limits = RuntimeAggregationBound.Current;
        SeenLimits = limits;
        var loadLimit = limits == null ? null : (int?)LoadLimitProperty.GetValue(limits);
        var loaded = Matching.Take(loadLimit ?? int.MaxValue).ToList();
        Loaded = loaded.Count;
        try
        {
            CheckMethod.Invoke(null,
                [limits, ckTypeId.ToString(), loaded, options.FieldAggregation, ckCacheService, tenantId]);
        }
        catch (TargetInvocationException e) when (e.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(e.InnerException).Throw();
        }

        return new ResultSet<RtEntity>([], loaded.Count, scalar, grouped);
    }
}
