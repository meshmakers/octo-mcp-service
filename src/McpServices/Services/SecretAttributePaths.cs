using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;

namespace Meshmakers.Octo.Backend.McpServices.Services;

/// <summary>
///     Resolves attribute paths against the CK type graph to decide whether they address a
///     <c>Secret</c> attribute (AB#5528/AB#5543). The generic CRUD tools use it to route secret writes to
///     the high-risk <c>set_entity_secrets</c> tool and to map <c>clearSecretAttributes</c> names
///     (camelCase or PascalCase) to the PascalCase attribute names the engine expects.
/// </summary>
/// <remarks>
///     Paths use dot notation through records (<c>Endpoints.Token</c>); array indexes
///     (<c>Endpoints[0].Token</c>) are ignored for the type lookup. An unknown attribute is reported as "not a
///     secret" — the engine raises the authoritative error when the write runs. The CK type id is resolved with
///     <see cref="CkTypeIdResolver" /> (full or runtime id); an id that does not resolve throws
///     <see cref="ArgumentException" /> with the resolver's message, so callers resolve and report it first.
/// </remarks>
internal static class SecretAttributePaths
{
    /// <summary>
    ///     Returns true when <paramref name="path" /> resolves to an attribute whose value type is
    ///     <see cref="AttributeValueTypesDto.Secret" />.
    /// </summary>
    public static bool IsSecretPath(ICkCacheService ckCache, string tenantId, string ckTypeId,
        string path)
    {
        return TryResolve(ckCache, tenantId, ckTypeId, path, out var attribute, out _) &&
               attribute!.ValueType == AttributeValueTypesDto.Secret;
    }

    /// <summary>
    ///     Returns true when a value written at <paramref name="path" /> can carry a secret (AB#6062, agent proposals):
    ///     the attribute is <see cref="AttributeValueTypesDto.Secret" />, or a Record or RecordArray whose record type
    ///     graph holds a Secret attribute at any depth (a whole record value such as
    ///     <c>{ attributePath: "Endpoints", value: { Token: … } }</c>). A record type that cannot be read counts as
    ///     carrying a secret (fail closed); an unknown attribute does not (the engine rejects the write).
    /// </summary>
    public static bool MayCarrySecret(ICkCacheService ckCache, string tenantId, string ckTypeId, string path)
    {
        if (!TryResolve(ckCache, tenantId, ckTypeId, path, out var attribute, out _))
        {
            return false;
        }

        return HoldsSecret(ckCache, tenantId, attribute!, new HashSet<string>(StringComparer.Ordinal));
    }

    /// <summary>Returns true when <paramref name="path" /> resolves to an attribute of the type (through records).</summary>
    public static bool IsKnownPath(ICkCacheService ckCache, string tenantId, string ckTypeId, string path) =>
        TryResolve(ckCache, tenantId, ckTypeId, path, out _, out _);

    private static bool HoldsSecret(ICkCacheService ckCache, string tenantId, CkTypeAttributeGraph attribute,
        HashSet<string> visited)
    {
        if (attribute.ValueType == AttributeValueTypesDto.Secret)
        {
            return true;
        }

        if (attribute.ValueType is not (AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray))
        {
            return false;
        }

        if (attribute.ValueCkRecordId == null ||
            !ckCache.TryGetCkRecord(tenantId, attribute.ValueCkRecordId, out CkRecordGraph? record) || record == null)
        {
            return true;
        }

        if (!visited.Add(attribute.ValueCkRecordId.ToString()!))
        {
            return false;
        }

        return record.AllAttributesByName.Values.Any(member => HoldsSecret(ckCache, tenantId, member, visited));
    }

    /// <summary>
    ///     Resolves a top-level attribute name case-insensitively and returns its PascalCase name when it
    ///     exists on the type, otherwise the input unchanged (the engine reports unknown names).
    /// </summary>
    public static string NormaliseTopLevelName(ICkCacheService ckCache, string tenantId,
        string ckTypeId, string name)
    {
        return TryResolve(ckCache, tenantId, ckTypeId, name, out _, out var resolvedPath)
            ? resolvedPath!
            : name;
    }

    /// <summary>
    ///     Pre-validates query usages (filters, aggregations, group-by) before the engine runs: the first usage
    ///     that addresses a Secret attribute yields a <c>SecretAttributeNotQueryable</c> message, otherwise
    ///     <c>null</c>. The engine enforces the same rule; checking up front gives the AI client the error before
    ///     any database round-trip.
    /// </summary>
    /// <param name="ckCache">CK cache</param>
    /// <param name="tenantId">Tenant id</param>
    /// <param name="ckTypeId">The queried CK type</param>
    /// <param name="usages">Attribute paths and a description of how they are used (e.g. "aggregation 'sum'")</param>
    public static string? FindNotQueryableUsage(ICkCacheService ckCache, string tenantId, string ckTypeId,
        IEnumerable<(string? Path, string Operation)> usages)
    {
        foreach (var (path, operation) in usages)
        {
            if (string.IsNullOrWhiteSpace(path) || !IsSecretPath(ckCache, tenantId, ckTypeId, path))
            {
                continue;
            }

            return $"{SecretErrors.NotQueryableCode}: Attribute '{path}' of '{ckTypeId}' is a Secret attribute and " +
                   $"cannot be used for {operation}. Secret attributes only support the filter operators IsNull and " +
                   "IsNotNull; they cannot be sorted, searched, aggregated, grouped or used as query columns.";
        }

        return null;
    }

    /// <summary>
    ///     AB#10305 follow-up: the attribute name of the CK attribute <paramref name="attributeId" /> (runtime id
    ///     <c>Model/AttributeId</c>, any version) on <paramref name="ckTypeId" />, or null when the type has no such
    ///     attribute. An attribute's id and its name can differ (<c>SecretDefaultValue</c> is named <c>Value</c>).
    /// </summary>
    public static string? AttributeNameForId(ICkCacheService ckCache, string tenantId, string ckTypeId,
        string attributeId)
    {
        var resolution = CkTypeIdResolver.Resolve(ckCache, tenantId, ckTypeId);
        if (resolution.Type == null)
        {
            throw new ArgumentException(resolution.Error, nameof(ckTypeId));
        }

        var type = ckCache.GetRtCkType(tenantId, resolution.Type.CkTypeId.ToRtCkId());
        var wanted = Agents.AgentRuntimeModelCheck.RuntimeIdOf(attributeId) ?? attributeId;
        return type?.AllAttributesByName
            .FirstOrDefault(kv => string.Equals(
                Agents.AgentRuntimeModelCheck.RuntimeIdOf(kv.Value.CkAttributeId.ToString()) ?? kv.Value.CkAttributeId.ToString(),
                wanted, StringComparison.Ordinal))
            .Key;
    }

    private static bool TryResolve(ICkCacheService ckCache, string tenantId, string ckTypeId,
        string path, out CkTypeAttributeGraph? attribute, out string? resolvedPath)
    {
        attribute = null;
        resolvedPath = null;
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        // The id is resolved through CkTypeIdResolver (full id, runtime id, short spellings). An id that does not
        // resolve is an error that names it, never "not a secret" (AB#7553); the tools resolve first and report it.
        var resolution = CkTypeIdResolver.Resolve(ckCache, tenantId, ckTypeId);
        if (resolution.Type == null)
        {
            throw new ArgumentException(resolution.Error, nameof(ckTypeId));
        }

        CkTypeWithAttributesGraph? current = ckCache.GetRtCkType(tenantId, resolution.Type.CkTypeId.ToRtCkId());

        var resolvedSegments = new List<string>();
        var segments = path.Split('.', StringSplitOptions.RemoveEmptyEntries);
        for (var i = 0; i < segments.Length; i++)
        {
            if (current == null)
            {
                return false;
            }

            var segment = StripIndex(segments[i]);
            var match = current.AllAttributesByName
                .FirstOrDefault(kv => string.Equals(kv.Key, segment, StringComparison.OrdinalIgnoreCase));
            if (match.Value == null)
            {
                return false;
            }

            resolvedSegments.Add(match.Key);
            if (i == segments.Length - 1)
            {
                attribute = match.Value;
                resolvedPath = string.Join('.', resolvedSegments);
                return true;
            }

            if (match.Value.ValueType is not (AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray) ||
                match.Value.ValueCkRecordId == null ||
                !ckCache.TryGetCkRecord(tenantId, match.Value.ValueCkRecordId, out CkRecordGraph? record))
            {
                return false;
            }

            current = record;
        }

        return false;
    }

    private static string StripIndex(string segment)
    {
        var bracket = segment.IndexOf('[');
        return bracket >= 0 ? segment[..bracket] : segment;
    }
}
