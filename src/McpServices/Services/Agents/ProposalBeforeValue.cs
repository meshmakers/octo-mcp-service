using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts.Geospatial.Geometry;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     What a proposal records as the before-value of one attribute path. The stored value is recorded only when it is
///     proven readable: every attribute on the path and every member of a record value, at any depth, is known to the CK
///     model, is no Secret and is readable outside a method (<see cref="CkTypeAttributeGraph.IsReadableOutsideMethod" />),
///     and every stored record has exactly the record type its attribute declares. In every other case only
///     <c>{ "isSet": true|false }</c> is recorded, or <c>{ "isSet": null }</c> (not known) when the path cannot be followed.
/// </summary>
internal static partial class ProposalBeforeValue
{
    /// <summary>Whether record values are shown at all. False records <c>isSet</c> for every record and every path into one.</summary>
    private static bool ShowsRecords => true;

    /// <summary>The before-value of <paramref name="path" />; null when nothing is stored under a readable or unknown attribute.</summary>
    public static JsonNode? Of(ICkCacheService ckCache, string tenantId, RtEntity entity, string path)
    {
        try
        {
            var segments = path.Split('.').Select(s => Segment().Match(s)).ToList();
            CkTypeWithAttributesGraph? graph =
                ckCache.TryGetRtCkType(tenantId, new RtCkId<CkTypeId>(StoredTypeCheck.RuntimeName(entity.CkTypeId!)), out var type)
                    ? type
                    : null;
            RtTypeWithAttributes? owner = entity;
            CkTypeAttributeGraph? member = null;
            object? value = null;
            var isReadablePath = segments.Count == 1 || ShowsRecords;
            for (var i = 0; i < segments.Count; i++)
            {
                if (!segments[i].Success)
                {
                    return Marker(null);
                }

                var name = segments[i].Groups["name"].Value;
                member = graph == null ? null : Member(graph, name);
                isReadablePath &= member is { IsReadableOutsideMethod: true };
                value = owner?.Attributes
                    .FirstOrDefault(a => a.Value != null && string.Equals(a.Key, name, StringComparison.OrdinalIgnoreCase)).Value;
                if (value != null && segments[i].Groups["index"] is { Success: true } index)
                {
                    if (value is string or not IEnumerable ||
                        !int.TryParse(index.Value, NumberStyles.None, CultureInfo.InvariantCulture, out var position))
                    {
                        return Marker(null);
                    }

                    value = ((IEnumerable)value).Cast<object?>().ElementAtOrDefault(position);
                }

                if (i == segments.Count - 1)
                {
                    break;
                }

                if (value is not (null or RtRecord))
                {
                    return Marker(null);
                }

                owner = value as RtRecord;
                graph = member == null || (owner != null && !IsOfDeclaredType(member, (RtRecord)owner))
                    ? null
                    : DeclaredRecord(ckCache, tenantId, member);
            }

            if (value != null)
            {
                return isReadablePath && MayShow(ckCache, tenantId, member!, value) ? ToNode(value) : Marker(true);
            }

            return (member == null && segments.Count == 1) ||
                   (isReadablePath && IsReadable(ckCache, tenantId, member!, new HashSet<string>(StringComparer.Ordinal)))
                ? null
                : Marker(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Marker(null);
        }
    }

    // A plain attribute name with an optional position. A wildcard, a selector, a navigation or an attribute id is not followed.
    [GeneratedRegex(@"^(?<name>\w+)(?:\[(?<index>\d+)\])?$", RegexOptions.CultureInvariant)]
    private static partial Regex Segment();

    private static JsonObject Marker(bool? isSet) => new() { ["isSet"] = isSet };

    private static CkTypeAttributeGraph? Member(CkTypeWithAttributesGraph graph, string name) =>
        graph.AllAttributesByName.FirstOrDefault(a => string.Equals(a.Key, name, StringComparison.OrdinalIgnoreCase)).Value;

    private static bool IsRecord(CkTypeAttributeGraph member) =>
        member.ValueType is AttributeValueTypesDto.Record or AttributeValueTypesDto.RecordArray;

    private static CkRecordGraph? DeclaredRecord(ICkCacheService ckCache, string tenantId, CkTypeAttributeGraph member) =>
        member.ValueCkRecordId != null && ckCache.TryGetCkRecord(tenantId, member.ValueCkRecordId, out var record) ? record : null;

    private static bool IsOfDeclaredType(CkTypeAttributeGraph member, RtRecord record) =>
        member.ValueCkRecordId != null && record.CkRecordId is { IsEmpty: false } &&
        string.Equals(record.CkRecordId.SemanticVersionedFullName, member.ValueCkRecordId.ToRtCkId().SemanticVersionedFullName,
            StringComparison.Ordinal);

    /// <summary>Whether the model lets the generic read tools return the attribute and everything its declared record type has.</summary>
    private static bool IsReadable(ICkCacheService ckCache, string tenantId, CkTypeAttributeGraph member, HashSet<string> visited)
    {
        if (!member.IsReadableOutsideMethod || member.ValueType == AttributeValueTypesDto.Secret)
        {
            return false;
        }

        if (!IsRecord(member))
        {
            return true;
        }

        return ShowsRecords && DeclaredRecord(ckCache, tenantId, member) is { } record &&
               (!visited.Add(record.CkRecordId.ToString()!) ||
                record.AllAttributesByName.Values.All(m => IsReadable(ckCache, tenantId, m, visited)));
    }

    /// <summary>Whether the stored value holds nothing but what the model declares for the attribute, all of it readable.</summary>
    private static bool MayShow(ICkCacheService ckCache, string tenantId, CkTypeAttributeGraph member, object value)
    {
        if (!IsReadable(ckCache, tenantId, member, new HashSet<string>(StringComparer.Ordinal)))
        {
            return false;
        }

        if (!IsRecord(member))
        {
            return IsPlain(value) || (value is IEnumerable items && items.Cast<object?>().All(i => i == null || IsPlain(i)));
        }

        var graph = DeclaredRecord(ckCache, tenantId, member)!;
        return value switch
        {
            RtRecord record => IsOfDeclaredType(member, record) && record.Attributes.All(a =>
                Member(graph, a.Key) is { } inner && (a.Value == null || MayShow(ckCache, tenantId, inner, a.Value))),
            string => false,
            IEnumerable records => records.Cast<object?>().All(r => r is RtRecord && MayShow(ckCache, tenantId, member, r)),
            _ => false
        };
    }

    private static bool IsPlain(object value) =>
        Type.GetTypeCode(value.GetType()) != TypeCode.Object ||
        value is DateTimeOffset or TimeSpan or Guid or OctoObjectId or Point or EntityBinaryInfo;

    private static JsonNode? ToNode(object value)
    {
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
