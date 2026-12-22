using System.Globalization;
using System.Text.Json;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using YamlDotNet.RepresentationModel;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     The pinned state of the entity a constrained grant names (<see cref="AgentArgumentConstraints" />), as the guard
///     read it: shown on the proposal card (Application, chart and version, AB#10273) and re-checked at confirm.
/// </summary>
/// <param name="RtId">Runtime id of the entity.</param>
/// <param name="CkTypeId">CK type of the entity.</param>
/// <param name="DisplayName">The entity's <c>Name</c>, or its runtime id.</param>
/// <param name="PinnedValues">The pinned attributes as the guard read them (attribute name → text).</param>
internal sealed record AgentPinnedEntity(string RtId, string CkTypeId, string DisplayName,
    IReadOnlyDictionary<string, string> PinnedValues);

/// <summary>
///     AB#10273: the <c>ArgumentConstraints</c> of a mandate's tool grant (System.Ai/AgentToolGrant), enforced by
///     <see cref="AgentMandateGuard" /> at call time and again when a confirm token runs a proposal. A grant with
///     constraints admits a call only when every constraint holds; a constraint that cannot be read admits nothing
///     (fail closed). The JSON object has two optional parts and nothing else:
///     <code>
///     {
///       "arguments": { "workloadId": "68b200000000000000000001" },
///       "entity": {
///         "idArgument": "workloadId",
///         "ckTypeId": "System.Communication/Application",
///         "attributes": { "ChartName": "octo-mesh-demo-app", "ChartVersion": "3.5.90", "ReceivesClusterSecrets": false,
///                         "SecretDefaults": null },
///         "associations": { "System.Communication/HelmRepository": [ "670000000000000000000005" ] },
///         "forbidImageValues": true
///       }
///     }
///     </code>
///     <list type="bullet">
///         <item><c>arguments</c>: every named argument must be present and equal the JSON value (strings ordinal).</item>
///         <item>
///             <c>entity</c>: the entity whose runtime id is the argument <c>idArgument</c> is read as the system and must
///             exist, unarchived, stored as exactly the type <c>ckTypeId</c> (AB#10492; also its linked targets); each attribute must equal its value (<c>null</c>: absent or empty); each
///             association role must link exactly the listed targets (outbound); with <c>forbidImageValues</c> neither
///             <c>ValuesYaml</c> nor a <c>Values</c> override may name an image key (<see cref="ImageKeys" />) at any
///             depth, and a <c>ValuesYaml</c> that does not parse is refused.
///         </item>
///         <item>
///             <c>entity.linkedAttributes</c> (optional): <c>{ "&lt;role&gt;": { "ckTypeId": "Model/Type", "attributes": {
///             "RepositoryUrl": "https://..." } } }</c> - every target of a pinned association role (the role must be in
///             <c>associations</c> too) must exist with that type and hold those attribute values, e.g. the URL of the
///             Helm repository the pinned Application links (a tenant entity an admin or a pipeline could rewrite).
///         </item>
///         <item>
///             <c>entity.chartChannel</c> (optional, AB#10273 dev channel): <c>"System.Communication/HelmRepository"</c> -
///             the role (pinned in <c>associations</c> to exactly one target, and <c>ChartVersion</c> not pinned as an
///             attribute) whose repository must name the dev or the release channel (<see cref="AgentChartChannel" />,
///             normalised URL, exact comparison); an empty <c>ChartVersion</c> is admitted only on the dev channel, a
///             pinned one must be one exact version.
///         </item>
///     </list>
///     Two more parts (AB#10273, import and deploy of the builder's pipelines):
///     <list type="bullet">
///         <item><c>pipelineNodes</c>: <c>{ "definitionArgument": "pipelineDefinition" }</c> - the definition in that
///         argument must pass the heuristic node check <see cref="PipelineNodeHeuristic" />.</item>
///         <item><c>runtimeModel</c>: the inline runtime model of <c>import_runtime_model</c> must hold only the allowed
///         types and associations (<see cref="AgentRuntimeModelCheck" />).</item>
///     </list>
///     Unknown keys, a non-object part, an <c>entity</c> without <c>idArgument</c> or <c>ckTypeId</c> make the whole
///     constraint unreadable. The expected values live in the seed that holds the grant, in one place.
/// </summary>
internal static class AgentArgumentConstraints
{
    /// <summary>Helm value keys that select an image; none of them may appear in a pinned workload's own values.</summary>
    internal static readonly HashSet<string> ImageKeys = new(StringComparer.OrdinalIgnoreCase)
    {
        "image", "images", "imageRegistry", "privateRegistry", "registry", "repository", "tag", "digest"
    };

    private const string StringTag = "tag:yaml.org,2002:str";

    private static readonly HashSet<string> TopLevelKeys = new(StringComparer.Ordinal)
    {
        "arguments", "entity", "pipelineNodes", "runtimeModel"
    };

    private static readonly HashSet<string> EntityKeys = new(StringComparer.Ordinal)
    {
        "idArgument", "ckTypeId", "attributes", "associations", "forbidImageValues", "linkedAttributes", "chartChannel"
    };

    /// <summary>A parsed constraint; <see cref="Error" /> is set when it cannot be read.</summary>
    internal sealed record Parsed(
        IReadOnlyDictionary<string, JsonElement> Arguments,
        EntityPin? Entity,
        string? Error)
    {
        /// <summary>The <c>pipelineNodes</c> part: the argument holding a pipeline definition for the heuristic.</summary>
        public string? PipelineDefinitionArgument { get; init; }

        /// <summary>The <c>runtimeModel</c> part (<see cref="AgentRuntimeModelCheck" />).</summary>
        public RuntimeModelSpec? RuntimeModel { get; init; }

        /// <summary>True when the constraint needs a check beyond the call's arguments (entity read, runtime model).</summary>
        public bool NeedsDeferredCheck => Entity != null || RuntimeModel != null;
    }

    /// <summary>The <c>entity</c> part of a constraint.</summary>
    internal sealed record EntityPin(
        string IdArgument,
        string CkTypeId,
        IReadOnlyDictionary<string, JsonElement> Attributes,
        IReadOnlyDictionary<string, IReadOnlyList<string>> Associations,
        bool ForbidImageValues)
    {
        /// <summary>
        ///     AB#10273: the <c>linkedAttributes</c> part - per pinned association role the CK type of its targets and the
        ///     attributes every target must hold (e.g. the <c>RepositoryUrl</c> of the linked Helm repository). Empty when
        ///     the constraint pins none.
        /// </summary>
        public IReadOnlyDictionary<string, LinkedPin> LinkedAttributes { get; init; } =
            new Dictionary<string, LinkedPin>(StringComparer.Ordinal);

        /// <summary>
        ///     AB#10273 (dev channel): the <c>chartChannel</c> part - the association role whose single target is the Helm
        ///     repository of the pinned workload, checked by <see cref="AgentChartChannel" />. Null when not pinned.
        /// </summary>
        public string? ChartChannelRole { get; init; }
    }

    /// <summary>The attributes every target of one pinned association must hold, and the targets' CK type.</summary>
    internal sealed record LinkedPin(string CkTypeId, IReadOnlyDictionary<string, JsonElement> Attributes);

    /// <summary>Parses the stored constraint text. Never throws; a text that cannot be read carries an error.</summary>
    public static Parsed Parse(string text)
    {
        static Parsed Fail(string error) => new(new Dictionary<string, JsonElement>(), null, error);

        JsonElement root;
        try
        {
            using var document = JsonDocument.Parse(text);
            root = document.RootElement.Clone();
        }
        catch (JsonException)
        {
            return Fail("the argument constraints are not valid JSON");
        }

        if (root.ValueKind != JsonValueKind.Object)
        {
            return Fail("the argument constraints are not a JSON object");
        }

        var arguments = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        EntityPin? entity = null;
        string? definitionArgument = null;
        RuntimeModelSpec? runtimeModel = null;
        foreach (var part in root.EnumerateObject())
        {
            if (!TopLevelKeys.Contains(part.Name))
            {
                return Fail($"the argument constraints name the unknown part '{part.Name}'");
            }

            if (part.Value.ValueKind != JsonValueKind.Object)
            {
                return Fail($"the argument constraint part '{part.Name}' is not a JSON object");
            }

            if (part.Name == "arguments")
            {
                foreach (var argument in part.Value.EnumerateObject())
                {
                    if (argument.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                    {
                        return Fail($"the argument constraint of '{argument.Name}' must be a single value");
                    }

                    arguments[argument.Name] = argument.Value;
                }
            }
            else if (part.Name == "pipelineNodes")
            {
                if (part.Value.EnumerateObject().Any(p => p.Name != "definitionArgument") ||
                    !part.Value.TryGetProperty("definitionArgument", out var argument) ||
                    argument.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(argument.GetString()))
                {
                    return Fail("the pipelineNodes constraint needs exactly definitionArgument");
                }

                definitionArgument = argument.GetString();
            }
            else if (part.Name == "runtimeModel")
            {
                runtimeModel = AgentRuntimeModelCheck.Parse(part.Value, out var error);
                if (runtimeModel == null)
                {
                    return Fail(error!);
                }
            }
            else
            {
                var parsed = ParseEntity(part.Value, out var error);
                if (parsed == null)
                {
                    return Fail(error!);
                }

                entity = parsed;
            }
        }

        if (arguments.Count == 0 && entity == null && definitionArgument == null && runtimeModel == null)
        {
            return Fail("the argument constraints are empty");
        }

        return new Parsed(arguments, entity, null)
        {
            PipelineDefinitionArgument = definitionArgument,
            RuntimeModel = runtimeModel
        };
    }

    private static EntityPin? ParseEntity(JsonElement element, out string? error)
    {
        error = null;
        string? idArgument = null;
        string? ckTypeId = null;
        var attributes = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        var associations = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        var forbidImages = false;
        var linked = new Dictionary<string, LinkedPin>(StringComparer.Ordinal);
        string? chartChannelRole = null;
        foreach (var property in element.EnumerateObject())
        {
            if (!EntityKeys.Contains(property.Name))
            {
                error = $"the entity constraint names the unknown key '{property.Name}'";
                return null;
            }

            switch (property.Name)
            {
                case "idArgument" when property.Value.ValueKind == JsonValueKind.String:
                    idArgument = property.Value.GetString();
                    break;
                case "ckTypeId" when property.Value.ValueKind == JsonValueKind.String:
                    ckTypeId = property.Value.GetString();
                    break;
                case "attributes" when property.Value.ValueKind == JsonValueKind.Object:
                    foreach (var attribute in property.Value.EnumerateObject())
                    {
                        if (attribute.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                        {
                            error = $"the pinned attribute '{attribute.Name}' must be a single value or null";
                            return null;
                        }

                        attributes[attribute.Name] = attribute.Value.Clone();
                    }

                    break;
                case "associations" when property.Value.ValueKind == JsonValueKind.Object:
                    foreach (var role in property.Value.EnumerateObject())
                    {
                        if (role.Value.ValueKind != JsonValueKind.Array ||
                            role.Value.EnumerateArray().Any(t => t.ValueKind != JsonValueKind.String))
                        {
                            error = $"the pinned association '{role.Name}' must be a list of runtime ids";
                            return null;
                        }

                        associations[role.Name] = role.Value.EnumerateArray().Select(t => t.GetString()!).ToList();
                    }

                    break;
                case "forbidImageValues" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    forbidImages = property.Value.GetBoolean();
                    break;
                case "linkedAttributes" when property.Value.ValueKind == JsonValueKind.Object:
                    foreach (var role in property.Value.EnumerateObject())
                    {
                        var linkedPin = ParseLinkedPin(role, out error);
                        if (linkedPin == null)
                        {
                            return null;
                        }

                        linked[role.Name] = linkedPin;
                    }

                    break;
                case "chartChannel" when property.Value.ValueKind == JsonValueKind.String &&
                                         (property.Value.GetString() ?? string.Empty).Contains('/'):
                    chartChannelRole = property.Value.GetString();
                    break;
                default:
                    error = $"the entity constraint key '{property.Name}' has the wrong kind of value";
                    return null;
            }
        }

        if (string.IsNullOrWhiteSpace(idArgument) || string.IsNullOrWhiteSpace(ckTypeId) || !ckTypeId.Contains('/'))
        {
            error = "the entity constraint needs idArgument and a ckTypeId of the form Model/Type";
            return null;
        }

        // A linked pin reads the targets the association pin names, so its role must be pinned too: otherwise an
        // unpinned extra link would go unchecked.
        var unpinnedRole = linked.Keys.FirstOrDefault(role => !associations.ContainsKey(role));
        if (unpinnedRole != null)
        {
            error = $"the linked attributes of '{unpinnedRole}' need the association pinned as well";
            return null;
        }

        // The channel check reads the one repository the association pin names, so the role must be pinned to exactly one
        // target: the channel of the deploy is then the channel of that repository and nothing else.
        if (chartChannelRole != null &&
            (!associations.TryGetValue(chartChannelRole, out var channelTargets) || channelTargets.Count != 1))
        {
            error = $"the chart channel of '{chartChannelRole}' needs the association pinned to exactly one target";
            return null;
        }

        // The channel decides the version: a pinned ChartVersion attribute next to it would contradict it.
        if (chartChannelRole != null && attributes.ContainsKey(ChartVersionAttribute))
        {
            error = "the chart channel decides the ChartVersion; it cannot be pinned as an attribute as well";
            return null;
        }

        return new EntityPin(idArgument, ckTypeId, attributes, associations, forbidImages)
        {
            LinkedAttributes = linked,
            ChartChannelRole = chartChannelRole
        };
    }

    private static LinkedPin? ParseLinkedPin(JsonProperty role, out string? error)
    {
        error = $"the linked attributes of '{role.Name}' need exactly a ckTypeId of the form Model/Type and attributes";
        if (role.Value.ValueKind != JsonValueKind.Object ||
            role.Value.EnumerateObject().Any(p => p.Name is not ("ckTypeId" or "attributes")) ||
            !role.Value.TryGetProperty("ckTypeId", out var type) || type.ValueKind != JsonValueKind.String ||
            !(type.GetString() ?? string.Empty).Contains('/') ||
            !role.Value.TryGetProperty("attributes", out var attributes) || attributes.ValueKind != JsonValueKind.Object ||
            !attributes.EnumerateObject().Any())
        {
            return null;
        }

        var values = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (var attribute in attributes.EnumerateObject())
        {
            if (attribute.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
            {
                error = $"the linked attribute '{attribute.Name}' of '{role.Name}' must be a single value or null";
                return null;
            }

            values[attribute.Name] = attribute.Value.Clone();
        }

        error = null;
        return new LinkedPin(type.GetString()!, values);
    }

    /// <summary>
    ///     Checks the <c>arguments</c> part against the call's arguments. Returns null when it holds, else the reason.
    /// </summary>
    public static string? CheckArguments(Parsed constraint, IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        foreach (var (name, expected) in constraint.Arguments)
        {
            if (arguments == null || !arguments.TryGetValue(name, out var actual))
            {
                return $"the argument '{name}' is missing";
            }

            if (!JsonEquals(expected, actual))
            {
                return $"the argument '{name}' is not the one the grant allows";
            }
        }

        if (constraint.Entity is { } entity &&
            (arguments == null || !arguments.TryGetValue(entity.IdArgument, out var id) ||
             id.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(id.GetString())))
        {
            return $"the argument '{constraint.Entity.IdArgument}' is missing";
        }

        // AB#10273: the heuristic node check (defense in depth) on the definition the call deploys.
        if (constraint.PipelineDefinitionArgument is { } definitionArgument)
        {
            if (arguments == null || !arguments.TryGetValue(definitionArgument, out var definition) ||
                definition.ValueKind != JsonValueKind.String)
            {
                return $"the argument '{definitionArgument}' is missing";
            }

            var refusal = PipelineNodeHeuristic.FindRefusal(definition.GetString());
            if (refusal != null)
            {
                return refusal;
            }
        }

        return null;
    }

    /// <summary>
    ///     Reads the entity of the <c>entity</c> part as the system and checks its pins. Returns the pinned entity, or the
    ///     reason it does not hold. Never throws for a check that fails; a read that throws is the caller's fail-closed.
    /// </summary>
    public static async Task<(AgentPinnedEntity? Entity, string? Error)> CheckEntityAsync(EntityPin pin,
        IReadOnlyDictionary<string, JsonElement> arguments, ITenantRepository repository, IOctoSession session)
    {
        var idText = arguments[pin.IdArgument].GetString()!;
        if (!OctoObjectId.TryParse(idText, out var rtId))
        {
            return (null, $"'{idText}' is no runtime id");
        }

        var typeId = new RtCkId<CkTypeId>(pin.CkTypeId);
        var entity = await repository.GetRtEntityByRtIdAsync(session, new RtEntityId(typeId, rtId));
        // AB#10492: the raw read by id also returns a sibling type of the collection or an archived entity; neither is
        // the pinned entity.
        if (entity == null || !StoredTypeCheck.IsLiveAndExactly(entity, typeId))
        {
            return (null, $"the {pin.CkTypeId} '{idText}' does not exist");
        }

        var pinned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (attribute, expected) in pin.Attributes)
        {
            var actual = entity.GetAttributeValueOrDefault(attribute);
            if (!AttributeEquals(expected, actual))
            {
                return (null, $"its attribute '{attribute}' is not the pinned value");
            }

            pinned[attribute] = TextOf(actual);
        }

        foreach (var (role, expectedTargets) in pin.Associations)
        {
            var links = await repository.GetRtAssociationsAsync(session, new RtEntityId(typeId, rtId),
                RtAssociationExtendedQueryOptions.Create(GraphDirections.Outbound, new RtCkId<CkAssociationRoleId>(role)));
            var actualTargets = links.Items.Select(a => a.TargetRtId.ToString()).OrderBy(t => t, StringComparer.Ordinal)
                .ToList();
            if (!actualTargets.SequenceEqual(expectedTargets.OrderBy(t => t, StringComparer.Ordinal),
                    StringComparer.Ordinal))
            {
                return (null, $"its association '{role}' does not link exactly the pinned target(s)");
            }

            // AB#10273: the linked entity is tenant data as well (e.g. the Helm repository's URL), so its pinned
            // attributes are read at call time and at confirm like the entity's own.
            if (pin.LinkedAttributes.TryGetValue(role, out var linkedPin))
            {
                var linkedError = await CheckLinkedAsync(role, linkedPin, actualTargets, repository, session);
                if (linkedError != null)
                {
                    return (null, linkedError);
                }
            }
        }

        // AB#10273 (dev channel): the linked repository's URL names a channel, and the version fits it. Read at call time
        // and at confirm, like every other pin. ChartVersion goes onto the card (and into the stale check of the proposal).
        if (pin.ChartChannelRole is { } channelRole)
        {
            var (version, channelError) = await CheckChartChannelAsync(entity, typeId, rtId, channelRole, repository,
                session);
            if (channelError != null)
            {
                return (null, channelError);
            }

            pinned[ChartVersionAttribute] = version;
        }

        if (pin.ForbidImageValues)
        {
            var imageError = ImageKeyIn(entity);
            if (imageError != null)
            {
                return (null, imageError);
            }
        }

        var name = entity.GetAttributeValueOrDefault("Name")?.ToString();
        return (new AgentPinnedEntity(idText, pin.CkTypeId, string.IsNullOrWhiteSpace(name) ? idText : name, pinned),
            null);
    }

    private static async Task<string?> CheckLinkedAsync(string role, LinkedPin pin, IEnumerable<string> targets,
        ITenantRepository repository, IOctoSession session)
    {
        var targetType = new RtCkId<CkTypeId>(pin.CkTypeId);
        foreach (var target in targets)
        {
            if (!OctoObjectId.TryParse(target, out var targetId))
            {
                return $"the target '{target}' of its association '{role}' is no runtime id";
            }

            var linked = await repository.GetRtEntityByRtIdAsync(session, new RtEntityId(targetType, targetId));
            if (linked == null || !StoredTypeCheck.IsLiveAndExactly(linked, targetType))
            {
                return $"the {pin.CkTypeId} '{target}' its association '{role}' links does not exist";
            }

            foreach (var (attribute, expected) in pin.Attributes)
            {
                // Not added to the entity's PinnedValues: those name attributes of the pinned entity itself, which the
                // proposal reads as its before state. The confirm runs this check again.
                if (!AttributeEquals(expected, linked.GetAttributeValueOrDefault(attribute)))
                {
                    return $"the attribute '{attribute}' of the {pin.CkTypeId} its association '{role}' links is not " +
                           "the pinned value";
                }
            }
        }

        return null;
    }

    private const string ChartVersionAttribute = "ChartVersion";
    private const string RepositoryUrlAttribute = "RepositoryUrl";
    private const string HelmRepositoryType = "System.Communication/HelmRepositoryConfiguration";

    /// <summary>
    ///     The <c>chartChannel</c> check: exactly one linked repository of type HelmRepositoryConfiguration, its
    ///     <c>RepositoryUrl</c> one of the two channel URLs after normalisation (<see cref="AgentChartChannel" />), and the
    ///     workload's <c>ChartVersion</c> fitting that channel. Returns the version text for the card, or the reason.
    /// </summary>
    private static async Task<(string Version, string? Error)> CheckChartChannelAsync(RtEntity entity,
        RtCkId<CkTypeId> typeId, OctoObjectId rtId, string role, ITenantRepository repository, IOctoSession session)
    {
        var links = await repository.GetRtAssociationsAsync(session, new RtEntityId(typeId, rtId),
            RtAssociationExtendedQueryOptions.Create(GraphDirections.Outbound, new RtCkId<CkAssociationRoleId>(role)));
        var targets = links.Items.Select(a => a.TargetRtId).ToList();
        if (targets.Count != 1)
        {
            return (string.Empty, $"its association '{role}' does not link exactly one Helm repository");
        }

        var helmRepositoryTypeId = new RtCkId<CkTypeId>(HelmRepositoryType);
        var linked = await repository.GetRtEntityByRtIdAsync(session, new RtEntityId(helmRepositoryTypeId, targets[0]));
        if (linked == null || !StoredTypeCheck.IsLiveAndExactly(linked, helmRepositoryTypeId))
        {
            return (string.Empty, $"the {HelmRepositoryType} its association '{role}' links does not exist");
        }

        var channel = AgentChartChannel.ChannelOf(linked.GetAttributeValueOrDefault(RepositoryUrlAttribute) as string);
        if (channel == null)
        {
            return (string.Empty,
                $"the RepositoryUrl of the Helm repository its association '{role}' links is neither the dev channel " +
                $"{AgentChartChannel.DevRepositoryUrl} nor the release channel {AgentChartChannel.ReleaseRepositoryUrl}");
        }

        var versionValue = entity.GetAttributeValueOrDefault(ChartVersionAttribute);
        if (versionValue != null && versionValue is not string)
        {
            return (string.Empty, "its ChartVersion is not a text");
        }

        var version = versionValue as string;
        var versionError = AgentChartChannel.CheckVersion(channel, version);
        return versionError != null ? (string.Empty, versionError) : (version?.Trim() ?? string.Empty, null);
    }

    /// <summary>The reason a workload's own values name an image key, or null when they do not.</summary>
    internal static string? ImageKeyIn(RtEntity entity)
    {
        var yaml = entity.GetAttributeValueOrDefault("ValuesYaml")?.ToString();
        if (!string.IsNullOrWhiteSpace(yaml))
        {
            var key = ImageKeyInYaml(yaml, out var unreadable);
            if (unreadable)
            {
                return "its ValuesYaml cannot be read, so it cannot be shown that it names no image";
            }

            if (key != null)
            {
                return $"its ValuesYaml names the image key '{key}'";
            }
        }

        var overrides = entity.GetAttributeValueOrDefault("Values") is IEnumerable<RtRecord> list
            ? list
            : (IEnumerable<RtRecord>?)entity.GetRtRecordAttributeValuesOrDefault<RtRecord>("Values") ?? [];
        foreach (var record in overrides)
        {
            var path = record.Attributes.TryGetValue("Path", out var value) ? value?.ToString() : null;
            var segment = path?.Split('.', '[', ']').FirstOrDefault(s => ImageKeys.Contains(s));
            if (segment != null)
            {
                return $"its value override '{path}' names the image key '{segment}'";
            }
        }

        return null;
    }

    /// <summary>
    ///     The first image key at any depth of a YAML document, or null. <paramref name="unreadable" /> is set when the
    ///     document cannot be parsed, exceeds a limit of <see cref="BoundedYamlLoader" /> or has a key that is no plain text
    ///     (a collection, or an explicit tag other than a string); the caller must refuse then.
    /// </summary>
    internal static string? ImageKeyInYaml(string yaml, out bool unreadable)
    {
        var (stream, _) = BoundedYamlLoader.Load(yaml);
        unreadable = stream == null;
        if (stream == null)
        {
            return null;
        }

        var keysReadable = true;
        foreach (var document in stream.Documents)
        {
            var key = Find(document.RootNode);
            if (key != null)
            {
                return key;
            }
        }

        unreadable = !keysReadable;
        return null;

        string? Find(YamlNode node)
        {
            switch (node)
            {
                case YamlMappingNode mapping:
                    foreach (var (key, value) in mapping.Children)
                    {
                        keysReadable &= key is YamlScalarNode &&
                                        (key.Tag.IsEmpty || key.Tag.IsNonSpecific || key.Tag.Value == StringTag);
                        if (key is YamlScalarNode { Value: { } name } && ImageKeys.Contains(name))
                        {
                            return name;
                        }

                        var nested = Find(value);
                        if (nested != null)
                        {
                            return nested;
                        }
                    }

                    return null;
                case YamlSequenceNode sequence:
                    return sequence.Children.Select(Find).FirstOrDefault(k => k != null);
                default:
                    return null;
            }
        }
    }

    private static bool AttributeEquals(JsonElement expected, object? actual)
    {
        if (expected.ValueKind == JsonValueKind.Null)
        {
            return actual switch
            {
                null => true,
                string s => s.Length == 0,
                System.Collections.IEnumerable e => !e.Cast<object?>().Any(),
                _ => false
            };
        }

        return expected.ValueKind switch
        {
            JsonValueKind.String => actual is string s &&
                                    string.Equals(NormalizeText(s), NormalizeText(expected.GetString()!),
                                        StringComparison.Ordinal),
            JsonValueKind.True or JsonValueKind.False => actual is bool b && b == expected.GetBoolean(),
            JsonValueKind.Number => actual != null && !(actual is bool) &&
                                    decimal.TryParse(Convert.ToString(actual, CultureInfo.InvariantCulture),
                                        NumberStyles.Number, CultureInfo.InvariantCulture, out var n) &&
                                    expected.TryGetDecimal(out var e) && n == e,
            _ => false
        };
    }

    /// <summary>
    ///     AB#10273: a pinned text compares exactly except for line endings: CRLF becomes LF and the trailing newlines
    ///     are dropped on both sides. The platform stores a seeded YAML block without its trailing newline, so a pin
    ///     written as a <c>|</c> block ("...\n") refused the untouched seeded value. Every other character, leading and
    ///     inner whitespace included, still counts.
    /// </summary>
    internal static string NormalizeText(string text) => text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n');

    private static bool JsonEquals(JsonElement expected, JsonElement actual) =>
        expected.ValueKind == actual.ValueKind && expected.ValueKind switch
        {
            JsonValueKind.String => string.Equals(expected.GetString(), actual.GetString(), StringComparison.Ordinal),
            JsonValueKind.Number => expected.TryGetDecimal(out var a) && actual.TryGetDecimal(out var b) && a == b,
            JsonValueKind.True or JsonValueKind.False or JsonValueKind.Null => true,
            _ => false
        };

    private static string TextOf(object? value) => value switch
    {
        null => string.Empty,
        bool b => b ? "true" : "false",
        string s => s,
        System.Collections.IEnumerable e when value is not string => e.Cast<object?>().Any() ? "(set)" : string.Empty,
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };
}
