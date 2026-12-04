using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     Whether an entity the generic entity tools read by id is stored as the type the caller named, or one of its
///     derived types (AB#10492). Several types share one collection, so the raw read by id
///     (<c>GetRtEntityByRtIdAsync</c>) returns an entity of a sibling type too. For the caller such an entity does not
///     exist under the named type: the tools answer exactly as for an unknown id, so the answer tells nothing about
///     whether the id exists under another type (no existence oracle), and no read or write reaches it. Compared like
///     the engine's write funnel (AB#10489) by <c>SemanticVersionedFullName</c>; an entity without a stored type, or a
///     named type the CK cache does not know, does not match (fail closed).
/// </summary>
public static class StoredTypeCheck
{
    /// <summary>True when <paramref name="stored" /> is stored as <paramref name="namedTypeId" /> or a type derived from it.</summary>
    public static bool IsStoredAs(RtEntity stored, ICkCacheService ckCacheService, string tenantId,
        RtCkId<CkTypeId> namedTypeId)
    {
        if (stored.CkTypeId == null ||
            !ckCacheService.TryGetRtCkType(tenantId, namedTypeId, out var namedTypeGraph) || namedTypeGraph == null)
        {
            return false;
        }

        var storedName = RuntimeName(stored.CkTypeId);
        return namedTypeGraph.GetAllDerivedTypes(true)
            .Any(typeId => string.Equals(typeId.ToRtCkId().SemanticVersionedFullName, storedName, StringComparison.Ordinal));
    }

    /// <summary>
    ///     True when <paramref name="stored" /> is live (not archived) and stored as exactly <paramref name="typeId" />
    ///     (model versions ignored). For reads that must find one concrete type without the CK cache, such as the pinned
    ///     entities of a constrained agent grant (AB#10492).
    /// </summary>
    public static bool IsLiveAndExactly(RtEntity stored, RtCkId<CkTypeId> typeId) =>
        stored.RtArchivedDateTime == null && stored.RtState != RtState.Archived && stored.CkTypeId != null &&
        string.Equals(RuntimeName(stored.CkTypeId), RuntimeName(typeId), StringComparison.Ordinal);

    /// <summary>
    ///     True when <paramref name="stored" /> is stored as <paramref name="typeId" /> (model name and type name; model and
    ///     element versions ignored), archived or not. For by-id reads under a fixed, final type (Agent,
    ///     AiKnowledgeSource, SourceArtifact) that share a collection with other types: a record stored as a sibling type
    ///     is answered like a missing one (no existence oracle, no attribute of the sibling rendered).
    /// </summary>
    public static bool IsOfType(RtEntity stored, RtCkId<CkTypeId> typeId) =>
        stored.CkTypeId != null &&
        string.Equals(ModelName(stored.CkTypeId.ModelId ?? string.Empty), ModelName(typeId.ModelId ?? string.Empty),
            StringComparison.Ordinal) &&
        string.Equals(stored.CkTypeId.ElementId.Name, typeId.ElementId.Name, StringComparison.Ordinal);

    /// <summary>
    ///     The runtime spelling of a stored type id. Stored ids carry no model version; one that does
    ///     (<c>Model-1.0.0/Type-1</c>, <c>Model@1/Type-1</c>) is compared without it, so a model version never decides
    ///     the match. The model name is taken the way the engine parses a model id (<see cref="CkModelId" />: everything
    ///     before the first <c>-</c> or <c>@</c>), so a model name can never end in a version-like tail that collapses
    ///     onto another model's name (Tyr, AB#10492).
    /// </summary>
    internal static string RuntimeName(RtCkId<CkTypeId> storedTypeId)
    {
        return new RtCkId<CkTypeId>(ModelName(storedTypeId.ModelId ?? string.Empty), storedTypeId.ElementId)
            .SemanticVersionedFullName;
    }

    /// <summary>
    ///     The model name of a model id by the rule of <see cref="CkModelId" />: the part before the first <c>-</c>
    ///     (version) or, without one, before <c>@</c> (major qualifier). The version itself is not parsed, so a malformed
    ///     version never throws inside the check.
    /// </summary>
    private static string ModelName(string modelId)
    {
        var versionIndex = modelId.IndexOf('-', StringComparison.Ordinal);
        if (versionIndex > 0)
        {
            return modelId[..versionIndex];
        }

        var majorIndex = modelId.IndexOf(CkModelId.MajorQualifierSeparator, StringComparison.Ordinal);
        return majorIndex > 0 ? modelId[..majorIndex] : modelId;
    }
}
