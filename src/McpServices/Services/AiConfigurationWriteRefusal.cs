using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     The generic entity tools never write the AI configuration types of System.Ai that steer quotas and agent
///     behaviour (<c>AiAgentConfig</c>, <c>AiQuotaLimit</c>, and types derived from them). Their <c>writeAccess</c>
///     admits <c>Interactive</c> (the Studio settings form); since the generic tools pass the caller's principal kind,
///     an LLM host acting with a person's token would otherwise get a new route to raise quotas or change agent
///     configuration through <c>create_entity</c>, <c>update_entity</c>, <c>set_entity_secrets</c> or
///     <c>delete_entity</c>. A person changes them in Studio or through GraphQL. Same shape as
///     <see cref="KnowledgeWriteRefusal" />: a machine-readable code <see cref="Code" />, the parameter
///     <see cref="CkTypeIdParameter" />, a message with ids only (never entity data). Checked on the requested type
///     before a session is opened and again on the actual type of the stored entity.
/// </summary>
internal static class AiConfigurationWriteRefusal
{
    /// <summary>Error code of the refusal.</summary>
    public const string Code = "GENERIC_WRITE_REFUSED_AI_CONFIGURATION";

    /// <summary>Parameter with the CK type the caller tried to write.</summary>
    public const string CkTypeIdParameter = "ckTypeId";

    /// <summary>The runtime ids of the protected types.</summary>
    public static readonly IReadOnlyList<RtCkId<CkTypeId>> ProtectedTypes =
    [
        new("System.Ai/AiAgentConfig"),
        new("System.Ai/AiQuotaLimit")
    ];

    /// <summary>
    ///     The refusal for a generic write on <paramref name="ckTypeId" /> (runtime or full id), or <c>null</c> when the
    ///     type is none of the protected types and derives from none of them.
    /// </summary>
    public static (string Message, IReadOnlyDictionary<string, string> Parameters)? TryGetRefusal(
        ICkCacheService ckCache, string tenantId, string? ckTypeId)
    {
        if (string.IsNullOrWhiteSpace(ckTypeId))
        {
            return null;
        }

        var runtimeId = AttributeAccessGuard.ToRuntimeId(ckTypeId);
        if (runtimeId == null || !IsProtectedType(ckCache, tenantId, runtimeId))
        {
            return null;
        }

        var typeId = runtimeId.ToString();
        return ($"'{typeId}' is not written over the generic MCP entity tools: it steers AI quotas and agent behaviour. " +
                "Change it in Refinery Studio (Settings > AI) or through GraphQL. Nothing was written.",
            new Dictionary<string, string>(StringComparer.Ordinal) { [CkTypeIdParameter] = typeId });
    }

    /// <summary>A protected type, or a type the CK cache knows that derives from one.</summary>
    internal static bool IsProtectedType(ICkCacheService ckCache, string tenantId, RtCkId<CkTypeId> runtimeId)
    {
        if (ProtectedTypes.Contains(runtimeId))
        {
            return true;
        }

        return ckCache.TryGetRtCkType(tenantId, runtimeId, out var graph) && graph != null &&
               graph.GetBaseTypes(true).Any(t => ProtectedTypes.Contains(t.ToRtCkId()));
    }
}
