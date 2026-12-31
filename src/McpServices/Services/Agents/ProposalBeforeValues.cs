using System.Text.Json;
using System.Text.Json.Nodes;
using Meshmakers.Octo.Backend.McpServices.Tools;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     The <see cref="ProposalBeforeReader" /> of a live request (AB#8480): reads the entity with the caller's own rights
///     (<see cref="RuntimeSecurityContextResolver" />, the same context the entity tools use), so a proposal never shows
///     a value the run could not read. Secret attributes, and attributes the generic read tools do not return (Hidden or
///     withheld, also inside a record), are recorded as <c>{ "isSet": … }</c> only, never their value.
///     Besides the changed attributes it records <c>name</c> (for the proposal card) and the entity's version.
/// </summary>
internal static class ProposalBeforeValues
{
    /// <summary>The reader bound to <paramref name="server" />'s current request.</summary>
    public static ProposalBeforeReader For(McpServer server) => async (rtId, ckTypeId, attributes, tenantArgument) =>
    {
        var none = new ProposalBeforeEntity(rtId, ckTypeId, false, null, new Dictionary<string, JsonNode?>());
        var services = server.Services!;
        var tenantResolution = services.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantArgument);
        if (security.Error != null || !OctoObjectId.TryParse(rtId, out var objectId))
        {
            return none;
        }

        var repository = await tenantResolution.GetTenantRepositoryAsync(tenantArgument);
        var ckCache = services.GetRequiredService<ICkCacheService>();
        var type = await RuntimeEntityCrudTools.ResolveCkTypeAsync(ckCache, repository, ckTypeId);
        if (type.Error != null)
        {
            return none;
        }

        using var session = await repository.GetSessionAsync(security.SecurityContext!);
        RtEntity? entity;
        try
        {
            entity = await repository.GetRtEntityByRtIdAsync(session,
                new RtEntityId(new RtCkId<CkTypeId>(type.RtCkId), objectId));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return none;
        }

        // AB#10492: an entity stored as another type, or archived, is no entity of this type: the proposal answers like
        // an unknown id and shows nothing of it (no existence oracle, no Name of a type the caller may not read).
        if (entity == null || entity.RtArchivedDateTime != null || entity.RtState == RtState.Archived ||
            !StoredTypeCheck.IsStoredAs(entity, ckCache, repository.TenantId, new RtCkId<CkTypeId>(type.RtCkId)))
        {
            return none;
        }

        // The stored type decides what may be shown: the call may name a base type that does not have the attribute.
        var storedTypeId = StoredTypeCheck.RuntimeName(entity.CkTypeId!);
        var values = new Dictionary<string, JsonNode?>(StringComparer.Ordinal);
        foreach (var attribute in attributes.Append("name").Distinct(StringComparer.Ordinal))
        {
            var raw = Read(entity, attribute);
            values[attribute] = IsMasked(ckCache, repository.TenantId, storedTypeId, attribute, raw != null)
                ? new JsonObject { ["isSet"] = raw != null }
                : ToNode(raw);
        }

        return new ProposalBeforeEntity(rtId, ckTypeId, true, entity.RtVersion, values);
    };

    /// <summary>
    ///     The <see cref="ProposalSecretPaths" /> of <paramref name="server" />'s current request: the secret attribute
    ///     paths among the written ones, from the CK model of the tenant the call writes; null when the type cannot be
    ///     resolved.
    /// </summary>
    public static ProposalSecretPaths SecretPathsFor(McpServer server) => async (ckTypeId, attributes, tenantArgument) =>
    {
        var services = server.Services!;
        var tenantResolution = services.GetRequiredService<ITenantResolutionService>();
        var repository = await tenantResolution.GetTenantRepositoryAsync(tenantArgument);
        var ckCache = services.GetRequiredService<ICkCacheService>();
        var type = await RuntimeEntityCrudTools.ResolveCkTypeAsync(ckCache, repository, ckTypeId);
        if (type.Error != null)
        {
            return null;
        }

        // AB#10305 follow-up: an entry with a '/' is a CK attribute id (an inline runtime model sets attributes by id,
        // and an id can differ from the name); it is resolved to its name first, and an id the type does not have makes
        // the whole answer unknown (null, fail closed). Plain entries are attribute paths by name, as before.
        var paths = new List<string>();
        foreach (var attribute in attributes)
        {
            if (!attribute.Contains('/'))
            {
                paths.Add(attribute);
                continue;
            }

            var name = SecretAttributePaths.AttributeNameForId(ckCache, repository.TenantId, type.FullId, attribute);
            if (name == null)
            {
                return null;
            }

            paths.Add(name);
        }

        return paths
            .Where(attribute => SecretAttributePaths.MayCarrySecret(ckCache, repository.TenantId, type.FullId, attribute))
            .ToList();
    };

    /// <summary>
    ///     Whether only <c>isSet</c> of <paramref name="attribute" /> is recorded: it can carry a secret, it reaches an
    ///     attribute that is not readable outside a method (<see cref="CkTypeAttributeGraph.IsReadableOutsideMethod" />,
    ///     also as a member of a record), or a value is stored under a name the type does not know (fail closed).
    /// </summary>
    private static bool IsMasked(ICkCacheService ckCache, string tenantId, string storedTypeId, string attribute,
        bool hasValue) =>
        SecretAttributePaths.MayCarrySecret(ckCache, tenantId, storedTypeId, attribute) ||
        AttributeAccessGuard.FindHiddenUsage(ckCache, tenantId, storedTypeId, [(attribute, "a before-value")]) != null ||
        (hasValue && !SecretAttributePaths.IsKnownPath(ckCache, tenantId, storedTypeId, attribute));

    private static object? Read(RtEntity entity, string attribute)
    {
        var value = entity.GetAttributeValueOrDefault(attribute);
        if (value == null && attribute.Length > 0)
        {
            value = entity.GetAttributeValueOrDefault(char.ToUpperInvariant(attribute[0]) + attribute[1..]);
        }

        return value;
    }

    private static JsonNode? ToNode(object? value)
    {
        if (value == null)
        {
            return null;
        }

        try
        {
            return JsonSerializer.SerializeToNode(value, AgentProposals.JsonOptions);
        }
        catch (Exception ex) when (ex is NotSupportedException or JsonException or InvalidOperationException)
        {
            return JsonValue.Create(value.ToString());
        }
    }
}
