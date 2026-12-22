using System.Text;
using System.Text.Json;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts.Serialization;
using Meshmakers.Octo.Runtime.Contracts.TransportContainer.DTOs;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     Reads an inline runtime model the way the asset repository's import does (its own YAML or JSON serializer of the
///     runtime engine). Returns null, or throws, when the text cannot be read; the guard then refuses (fail closed).
/// </summary>
/// <param name="content">The inline runtime model.</param>
/// <param name="format"><c>yaml</c> or <c>json</c>.</param>
internal delegate Task<RtModelRootTcDto?> RuntimeModelReader(string content, string format);

/// <summary>One allowed association of a <c>runtimeModel</c> constraint (<see cref="AgentRuntimeModelCheck" />).</summary>
/// <param name="From">Type of the entity in the file that holds the association (runtime id, no version).</param>
/// <param name="Role">Association role (runtime id, no version).</param>
/// <param name="To">Type of the target (runtime id, no version).</param>
/// <param name="InFile">True: the target must be an entity of the same file.</param>
/// <param name="Targets">Otherwise the target must be one of these runtime ids.</param>
internal sealed record RuntimeModelAssociationRule(string From, string Role, string To, bool InFile,
    IReadOnlyList<string> Targets);

/// <summary>The <c>runtimeModel</c> part of a grant's constraint (<see cref="AgentArgumentConstraints" />).</summary>
/// <param name="ContentArgument">The argument that carries the inline runtime model.</param>
/// <param name="Types">The entity types the file may hold (runtime ids, no version).</param>
/// <param name="Associations">The associations the file may hold; every other one is refused.</param>
/// <param name="CheckPipelineDefinitions">Run <see cref="PipelineNodeHeuristic" /> on every Pipeline's definition.</param>
internal sealed record RuntimeModelSpec(string ContentArgument, IReadOnlySet<string> Types,
    IReadOnlyList<RuntimeModelAssociationRule> Associations, bool CheckPipelineDefinitions);

/// <summary>One entity of an admitted runtime model, as the proposal card names it.</summary>
/// <param name="RtId">The entity's runtime id.</param>
/// <param name="CkTypeId">Its type (runtime id).</param>
/// <param name="Name">Its display name.</param>
/// <param name="AttributeNames">The CK attribute ids (runtime ids, <c>Model/AttributeId</c>) the file sets on the entity
///     (AB#10305 follow-up: the proposal resolves them on the type and refuses a secret or an unknown one, because the
///     file is stored as sent).</param>
internal sealed record AgentRuntimeModelEntity(string RtId, string CkTypeId, string Name,
    IReadOnlyList<string>? AttributeNames = null);

/// <summary>What an admitted runtime model import writes: shown on the proposal card (types, names, pipeline count).</summary>
internal sealed record AgentRuntimeModelSummary(IReadOnlyList<AgentRuntimeModelEntity> Entities)
{
    /// <summary>The number of Pipeline entities.</summary>
    public int PipelineCount => Entities.Count(e => e.CkTypeId == AgentRuntimeModelCheck.PipelineType);
}

/// <summary>
///     AB#10273: the <c>runtimeModel</c> constraint of a grant on <c>import_runtime_model</c>. The runtime model must be
///     passed inline (its text is one of the call's arguments, so the proposal hash binds the file itself; an upload
///     (<c>transferId</c>) is refused) and is read with the importer's own serializer. Admitted only when every entity
///     has a runtime id of its own, unique in the file, and one of the allowed types (version suffix ignored, no derived
///     type), and every association is one of the allowed rules:
///     to an entity of the file of the rule's type, or to one of the rule's fixed runtime ids. With
///     <see cref="RuntimeModelSpec.CheckPipelineDefinitions" /> every Pipeline's definition passes
///     <see cref="PipelineNodeHeuristic" /> (a heuristic, defense in depth). The grant's <c>arguments</c> part pins the
///     import strategy (InsertOnly), so an import never overwrites an existing entity.
/// </summary>
internal static class AgentRuntimeModelCheck
{
    /// <summary>Inline content at most (UTF-8 bytes), as the inline CK model draft of import_ck_model.</summary>
    internal const int MaxContentBytes = 1024 * 1024;

    /// <summary>Entities in one admitted file at most.</summary>
    internal const int MaxEntities = 200;

    internal const string PipelineType = "System.Communication/Pipeline";

    private const string DefinitionAttribute = "System.Communication/PipelineDefinition";

    /// <summary>The argument that may name the format of the inline content (<c>yaml</c>, the default, or <c>json</c>).</summary>
    internal const string FormatArgument = "format";

    /// <summary>The argument of an uploaded file; never admitted under a runtimeModel constraint.</summary>
    internal const string TransferArgument = "transferId";

    private static readonly HashSet<string> SpecKeys = new(StringComparer.Ordinal)
    {
        "contentArgument", "types", "associations", "checkPipelineDefinitions"
    };

    private static readonly HashSet<string> RuleKeys = new(StringComparer.Ordinal) { "from", "role", "to", "targets" };

    /// <summary>Parses the constraint part; null with <paramref name="error" /> when it cannot be read.</summary>
    public static RuntimeModelSpec? Parse(JsonElement element, out string? error)
    {
        error = null;
        string? contentArgument = null;
        var types = new HashSet<string>(StringComparer.Ordinal);
        var rules = new List<RuntimeModelAssociationRule>();
        var checkDefinitions = false;
        foreach (var property in element.EnumerateObject())
        {
            if (!SpecKeys.Contains(property.Name))
            {
                error = $"the runtimeModel constraint names the unknown key '{property.Name}'";
                return null;
            }

            switch (property.Name)
            {
                case "contentArgument" when property.Value.ValueKind == JsonValueKind.String:
                    contentArgument = property.Value.GetString();
                    break;
                case "types" when property.Value.ValueKind == JsonValueKind.Array:
                    foreach (var type in property.Value.EnumerateArray())
                    {
                        if (type.ValueKind != JsonValueKind.String || !IsRuntimeId(type.GetString()))
                        {
                            error = "the runtimeModel types must be runtime ids of the form Model/Type";
                            return null;
                        }

                        types.Add(type.GetString()!);
                    }

                    break;
                case "associations" when property.Value.ValueKind == JsonValueKind.Array:
                    foreach (var rule in property.Value.EnumerateArray())
                    {
                        var parsed = ParseRule(rule, out error);
                        if (parsed == null)
                        {
                            return null;
                        }

                        rules.Add(parsed);
                    }

                    break;
                case "checkPipelineDefinitions" when property.Value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    checkDefinitions = property.Value.GetBoolean();
                    break;
                default:
                    error = $"the runtimeModel constraint key '{property.Name}' has the wrong kind of value";
                    return null;
            }
        }

        if (string.IsNullOrWhiteSpace(contentArgument) || types.Count == 0)
        {
            error = "the runtimeModel constraint needs contentArgument and at least one type";
            return null;
        }

        // Only the argument import_runtime_model really imports may be checked: a constraint naming another argument
        // would admit a call on a clean decoy while the tool imports (and the proposal stores) the real 'content'.
        if (!string.Equals(contentArgument, AgentProposalFlow.InlineContentArgument, StringComparison.Ordinal))
        {
            error = $"the runtimeModel constraint's contentArgument must be '{AgentProposalFlow.InlineContentArgument}'";
            return null;
        }

        return new RuntimeModelSpec(contentArgument, types, rules, checkDefinitions);
    }

    private static RuntimeModelAssociationRule? ParseRule(JsonElement rule, out string? error)
    {
        error = "a runtimeModel association rule needs from, role and to (runtime ids) and targets ('file' or a list of runtime ids)";
        if (rule.ValueKind != JsonValueKind.Object || rule.EnumerateObject().Any(p => !RuleKeys.Contains(p.Name)))
        {
            return null;
        }

        string? Text(string name) => rule.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString()
            : null;

        var from = Text("from");
        var role = Text("role");
        var to = Text("to");
        if (!IsRuntimeId(from) || !IsRuntimeId(role) || !IsRuntimeId(to) || !rule.TryGetProperty("targets", out var targets))
        {
            return null;
        }

        if (targets.ValueKind == JsonValueKind.String && targets.GetString() == "file")
        {
            error = null;
            return new RuntimeModelAssociationRule(from!, role!, to!, true, []);
        }

        if (targets.ValueKind != JsonValueKind.Array || targets.GetArrayLength() == 0 ||
            targets.EnumerateArray().Any(t => t.ValueKind != JsonValueKind.String || !OctoObjectId.TryParse(t.GetString()!, out _)))
        {
            return null;
        }

        error = null;
        return new RuntimeModelAssociationRule(from!, role!, to!, false,
            targets.EnumerateArray().Select(t => OctoObjectId.Parse(t.GetString()!).ToString()).ToList());
    }

    /// <summary>
    ///     Checks the call's inline runtime model. Returns the summary for the card, or the reason it is refused. A reader
    ///     that throws or returns null refuses (fail closed).
    /// </summary>
    public static async Task<(AgentRuntimeModelSummary? Summary, string? Error)> CheckAsync(RuntimeModelSpec spec,
        IReadOnlyDictionary<string, JsonElement>? arguments, RuntimeModelReader? reader)
    {
        if (arguments != null && arguments.TryGetValue(TransferArgument, out var transfer) &&
            transfer.ValueKind != JsonValueKind.Null)
        {
            return (null, "the runtime model must be passed inline, not as an upload (transferId), so the proposal binds it");
        }

        if (arguments == null || !arguments.TryGetValue(spec.ContentArgument, out var contentElement) ||
            contentElement.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(contentElement.GetString()))
        {
            return (null, $"the argument '{spec.ContentArgument}' (the inline runtime model) is missing");
        }

        var content = contentElement.GetString()!;
        if (Encoding.UTF8.GetByteCount(content) > MaxContentBytes)
        {
            return (null, $"the inline runtime model is larger than {MaxContentBytes} bytes");
        }

        var format = "yaml";
        if (arguments.TryGetValue(FormatArgument, out var formatElement) && formatElement.ValueKind != JsonValueKind.Null)
        {
            format = formatElement.ValueKind == JsonValueKind.String ? formatElement.GetString()!.Trim().ToLowerInvariant() : "?";
            if (format is not ("yaml" or "json"))
            {
                return (null, "the format of the inline runtime model must be yaml or json");
            }
        }

        if (reader == null)
        {
            return (null, "the runtime model cannot be read here (no reader); refused (fail closed)");
        }

        RtModelRootTcDto? model;
        string? readError = null;
        try
        {
            model = await reader(content, format);
        }
        catch (InvalidDataException ex)
        {
            // The serializer's own messages about the caller's file, so the agent can fix it.
            model = null;
            readError = ex.Message.Length > 300 ? ex.Message[..300] + "…" : ex.Message;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            model = null;
        }

        if (model?.Entities == null)
        {
            return (null, readError == null
                ? "the inline runtime model cannot be read"
                : $"the inline runtime model cannot be read ({readError.Trim()})");
        }

        return Check(spec, model);
    }

    /// <summary>The allow-list check of a read runtime model.</summary>
    internal static (AgentRuntimeModelSummary? Summary, string? Error) Check(RuntimeModelSpec spec, RtModelRootTcDto model)
    {
        var entities = model.Entities;
        if (entities.Count == 0)
        {
            return (null, "the runtime model holds no entity");
        }

        if (entities.Count > MaxEntities)
        {
            return (null, $"the runtime model holds more than {MaxEntities} entities");
        }

        var inFile = new Dictionary<string, string>(StringComparer.Ordinal); // rtId -> type
        foreach (var entity in entities)
        {
            var type = RuntimeIdOf(entity.CkTypeId?.ToString());
            if (type == null || !spec.Types.Contains(type))
            {
                return (null, $"the type '{entity.CkTypeId}' is not one the grant allows ({string.Join(", ", spec.Types)})");
            }

            var rtId = entity.RtId.ToString();
            if (entity.RtId == OctoObjectId.Empty || string.IsNullOrWhiteSpace(rtId))
            {
                return (null, $"an entity of type '{type}' has no rtId of its own");
            }

            if (!inFile.TryAdd(rtId, type))
            {
                return (null, $"the rtId '{rtId}' appears twice");
            }
        }

        var summary = new List<AgentRuntimeModelEntity>();
        foreach (var entity in entities)
        {
            var type = inFile[entity.RtId.ToString()];
            foreach (var association in entity.Associations ?? [])
            {
                var error = CheckAssociation(spec, type, association, inFile);
                if (error != null)
                {
                    return (null, error);
                }
            }

            if (spec.CheckPipelineDefinitions && type == PipelineType)
            {
                var definition = entity.Attributes?
                    .FirstOrDefault(a => RuntimeIdOf(a.Id?.ToString()) == DefinitionAttribute)?.Value as string;
                var refusal = PipelineNodeHeuristic.FindRefusal(definition);
                if (refusal != null)
                {
                    return (null, $"pipeline '{entity.RtId}': {refusal}");
                }
            }

            var attributeNames = (entity.Attributes ?? [])
                .Select(a => RuntimeIdOf(a.Id?.ToString()) ?? a.Id?.ToString() ?? string.Empty)
                .Where(id => id.Length > 0)
                .Distinct(StringComparer.Ordinal)
                .ToList();
            summary.Add(new AgentRuntimeModelEntity(entity.RtId.ToString(), type, NameOf(entity), attributeNames));
        }

        return (new AgentRuntimeModelSummary(summary), null);
    }

    private static string? CheckAssociation(RuntimeModelSpec spec, string fromType, RtAssociationTcDto association,
        IReadOnlyDictionary<string, string> inFile)
    {
        var role = RuntimeIdOf(association.RoleId?.ToString());
        var toType = RuntimeIdOf(association.TargetCkTypeId?.ToString());
        var target = association.TargetRtId.ToString();
        if (association.Attributes is { Count: > 0 } || association.TargetCkAttributeIds is { Count: > 0 })
        {
            return $"the association '{association.RoleId}' carries attributes, which the grant does not allow";
        }

        foreach (var rule in spec.Associations)
        {
            if (rule.From != fromType || rule.Role != role || rule.To != toType)
            {
                continue;
            }

            if (rule.InFile
                    ? inFile.TryGetValue(target, out var targetType) && targetType == toType
                    : rule.Targets.Contains(target, StringComparer.Ordinal))
            {
                return null;
            }
        }

        return $"the association {fromType} -{association.RoleId}-> {association.TargetCkTypeId} '{target}' is not one " +
               "the grant allows";
    }

    private static string NameOf(RtEntityTcDto entity)
    {
        var name = entity.Attributes?.FirstOrDefault(a =>
            RuntimeIdOf(a.Id?.ToString())?.EndsWith("/Name", StringComparison.Ordinal) == true)?.Value as string;
        return !string.IsNullOrWhiteSpace(name) ? name
            : !string.IsNullOrWhiteSpace(entity.RtWellKnownName) ? entity.RtWellKnownName
            : entity.RtId.ToString();
    }

    private static bool IsRuntimeId(string? id) => id != null && RuntimeIdOf(id) == id;

    /// <summary><c>Model-1.2.3/Type-1</c> → <c>Model/Type</c>; null when it is no id of that form.</summary>
    internal static string? RuntimeIdOf(string? id)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        var trimmed = id.Trim();
        var slash = trimmed.IndexOf('/');
        if (slash <= 0 || slash == trimmed.Length - 1 || trimmed.IndexOf('/', slash + 1) >= 0)
        {
            return null;
        }

        return $"{StripVersion(trimmed[..slash])}/{StripVersion(trimmed[(slash + 1)..])}";
    }

    // Model-1.2.3 -> Model, Type-1 -> Type (a dash followed by a digit starts the version).
    private static string StripVersion(string part)
    {
        var dash = part.LastIndexOf('-');
        while (dash > 0)
        {
            if (dash < part.Length - 1 && char.IsDigit(part[dash + 1]))
            {
                return part[..dash];
            }

            dash = part.LastIndexOf('-', dash - 1);
        }

        return part;
    }

    /// <summary>
    ///     The reader of the service: the runtime engine's YAML or JSON serializer, as the import uses them. YAML passes
    ///     <see cref="BoundedYamlLoader.Check" /> first, so every caller of the reader has the same limits.
    /// </summary>
    public static RuntimeModelReader ReaderFor(IServiceProvider? services) => async (content, format) =>
    {
        if (services == null)
        {
            return null;
        }

        if (format != "json")
        {
            var (text, refusal) = BoundedYamlLoader.Check(content);
            content = text ?? throw new InvalidDataException(refusal?.TrimEnd('.'));
        }

        IRtSerializer serializer = format == "json"
            ? services.GetRequiredService<IRtJsonSerializer>()
            : services.GetRequiredService<IRtYamlSerializer>();
        var result = new OperationResult();
        RtModelRootTcDto model;
        try
        {
            model = await serializer.DeserializeAsync(content, "inline", result);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Schema validation and YAML errors: the messages are about the caller's own file.
            throw new InvalidDataException(result.Messages.Count > 0 ? result.GetMessages() : ex.Message, ex);
        }

        return result.HasErrors || result.HasFatalErrors ? throw new InvalidDataException(result.GetMessages()) : model;
    };
}
