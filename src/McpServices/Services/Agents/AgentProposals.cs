using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Tools;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     The stored payload of a proposal (AB#8480): the pinned call (tool, canonical arguments, tenant, hash) and what a
///     person sees before confirming it. Serialized as JSON into the <c>After</c> attribute of the
///     <c>System.Ai/ActionRecord</c>; the before-values go into <c>Before</c> (<see cref="ProposalBefore" />).
///     The AI service reads the same JSON (octo-ai-services <c>docs/concepts/agent-conversations.md</c>).
/// </summary>
internal sealed record ProposalPayload
{
    /// <summary>Format version of the payload.</summary>
    public int Version { get; init; } = 1;

    /// <summary>The tool of the pinned call.</summary>
    public required string ToolName { get; init; }

    /// <summary>The canonical JSON text of the call's arguments (<see cref="AgentProposals.Canonicalize" />).</summary>
    public required string Arguments { get; init; }

    /// <summary>The tenant of the run token that proposed the call.</summary>
    public required string TenantId { get; init; }

    /// <summary>SHA-256 (lowercase hex) of tenant, tool and canonical arguments (<see cref="AgentProposals.Hash" />).</summary>
    public required string PayloadHash { get; init; }

    /// <summary>One-line title of the change.</summary>
    public required string Title { get; init; }

    /// <summary>One-line effect of the change.</summary>
    public required string Description { get; init; }

    /// <summary>Entities the change touches.</summary>
    public required IReadOnlyList<ProposalAffected> Affected { get; init; }

    /// <summary>Per-attribute before and after values.</summary>
    public required IReadOnlyList<ProposalChange> Changes { get; init; }

    /// <summary>Risk class of the tool: Low, Medium or High (High: Studio asks for typed confirmation).</summary>
    public required string Risk { get; init; }

    /// <summary>The run that proposed it (<c>octo_run</c>).</summary>
    public required string RunId { get; init; }

    /// <summary>The user the run acted for (<c>sub</c>).</summary>
    public required string UserId { get; init; }

    /// <summary>The agent client (<c>act</c>).</summary>
    public required string AgentClientId { get; init; }

    /// <summary>When the proposal was recorded (UTC).</summary>
    public required DateTimeOffset ProposedAt { get; init; }

    /// <summary>After this instant (UTC) a confirm answers ProposalExpired.</summary>
    public required DateTimeOffset ExpiresAt { get; init; }

    /// <summary>
    ///     AB#10273: SHA-256 (lowercase hex) of the uploaded file a call with a <c>transferId</c> argument consumes, read
    ///     when the proposal was recorded; the confirm runs only while the upload still exists with that content.
    /// </summary>
    public string? UploadSha256 { get; init; }

    /// <summary>AB#10273: when that upload expires (UTC); after it the confirm answers ProposalExpired.</summary>
    public DateTimeOffset? UploadExpiresAt { get; init; }

    /// <summary>Set while the pinned call executes: the confirming user (single use, AB#8480 P5).</summary>
    public string? ExecutingBy { get; init; }

    /// <summary>The outcome code of a decided proposal (MissingRights, ProposalStale, ProposalExpired, ...).</summary>
    public string? OutcomeCode { get; init; }

    /// <summary>
    ///     A short outcome summary: <c>Executed</c> on success, else the error text with secrets removed
    ///     (<see cref="ErrorTextRedactor" />), at most 500 characters; never the tool's result.
    /// </summary>
    public string? OutcomeSummary { get; init; }

    /// <summary>
    ///     AB#10273 (Tyr's condition 2): for an executed <c>deploy_workload</c>, the chart version the Communication
    ///     Operator actually installed with this deploy (<see cref="AgentDeployOutcomeRecorder" />); null until the
    ///     operator reported it, and when it reported Error or nothing in time.
    /// </summary>
    public string? InstalledChartVersion { get; init; }
}

/// <summary>One entity a proposal touches.</summary>
/// <param name="RtId">Runtime id; empty for an entity the call creates.</param>
/// <param name="CkTypeId">CK type of the entity.</param>
/// <param name="DisplayName">Name to show (the entity's <c>Name</c>, else the id).</param>
internal sealed record ProposalAffected(string RtId, string CkTypeId, string DisplayName);

/// <summary>One attribute change of a proposal.</summary>
/// <param name="Attribute">Attribute path.</param>
/// <param name="Before">The value read when the proposal was recorded; null when unknown or new.</param>
/// <param name="After">The value the call writes.</param>
internal sealed record ProposalChange(string Attribute, JsonNode? Before, JsonNode? After);

/// <summary>The shape of a call (<see cref="AgentProposals.ShapeOf" />).</summary>
/// <param name="Target">The entity the call changes (<c>rtId</c>, <c>ckTypeId</c>), when it names one.</param>
/// <param name="CkTypeId">The call's <c>ckTypeId</c>, also without an <c>rtId</c> (an entity the call creates).</param>
/// <param name="TenantId">The call's own <c>tenantId</c> argument.</param>
/// <param name="Changes">The attribute changes of <c>entityData</c>.</param>
internal sealed record ProposalShape((string RtId, string CkTypeId)? Target, string? CkTypeId, string? TenantId,
    IReadOnlyList<(string Attribute, JsonNode? After)> Changes);

/// <summary>
///     The before-values of a proposal (<c>BeforeState</c>): per affected entity its <c>RtVersion</c> and the values of
///     the attributes the call changes, read with the run's rights. A confirm whose entity changed since answers
///     ProposalStale.
/// </summary>
/// <param name="Entities">Before-values per entity.</param>
internal sealed record ProposalBefore(IReadOnlyList<ProposalBeforeEntity> Entities);

/// <summary>Before-values of one entity.</summary>
/// <param name="RtId">Runtime id.</param>
/// <param name="CkTypeId">CK type.</param>
/// <param name="Exists">Whether the entity existed.</param>
/// <param name="RtVersion">Its version when read.</param>
/// <param name="Values">Values of the attributes the call changes.</param>
internal sealed record ProposalBeforeEntity(string RtId, string CkTypeId, bool Exists, ulong? RtVersion,
    IReadOnlyDictionary<string, JsonNode?> Values);

/// <summary>Pure helpers of the proposal flow: canonical arguments, the pinned hash, the payload text.</summary>
internal static class AgentProposals
{
    /// <summary>The <c>octo_proposal</c> claim of a confirm token: <c>&lt;ActionRecord rtId&gt;:&lt;payload hash&gt;</c>.</summary>
    public const string ProposalClaimType = "octo_proposal";

    /// <summary>How long a proposal can be confirmed.</summary>
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    /// <summary>The ActionStatus values (System.Ai/ActionStatus).</summary>
    public const int StatusProposed = 0;

    /// <summary>ActionStatus Refused.</summary>
    public const int StatusRefused = 1;

    /// <summary>ActionStatus Executed.</summary>
    public const int StatusExecuted = 2;

    /// <summary>Outcome codes of a confirm (API contract v1).</summary>
    public const string MissingRights = "MissingRights";

    /// <summary>The entity changed since the proposal was recorded.</summary>
    public const string ProposalStale = "ProposalStale";

    /// <summary>The proposal is past its lifetime, or not open any more.</summary>
    public const string ProposalExpired = "ProposalExpired";

    /// <summary>The pinned call ran and failed for another reason than missing rights.</summary>
    public const string ExecutionFailed = "ExecutionFailed";

    /// <summary>The confirm token or the call does not match the stored proposal.</summary>
    public const string ProposalMismatch = "ProposalMismatch";

    /// <summary>
    ///     Tools whose arguments carry secret values; they are never recorded as a proposal (the payload holds no SECRET
    ///     value, Security Office P5) and keep the plain ProposeRequired refusal.
    /// </summary>
    public static readonly HashSet<string> SecretArgumentTools = new(StringComparer.Ordinal)
    {
        "create_entity_with_secrets", "set_entity_secrets"
    };

    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>
    ///     The canonical JSON text of a call's arguments: object keys sorted ordinally at every level, no whitespace,
    ///     numbers and strings as given. Equal argument sets give equal texts whatever order the caller sent.
    /// </summary>
    public static string Canonicalize(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        var root = new JsonObject();
        foreach (var (key, value) in (arguments ?? new Dictionary<string, JsonElement>()).OrderBy(p => p.Key,
                     StringComparer.Ordinal))
        {
            root[key] = Sort(JsonNode.Parse(value.GetRawText()));
        }

        return root.ToJsonString(JsonOptions);
    }

    /// <summary>
    ///     The pinned hash of a call: SHA-256 (lowercase hex) over <c>v1</c>, the tenant, the tool and the canonical
    ///     arguments, each on its own line.
    /// </summary>
    public static string Hash(string tenantId, string toolName, string canonicalArguments) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"v1\n{tenantId}\n{toolName}\n{canonicalArguments}"))).ToLowerInvariant();

    /// <summary>The claim value of a confirm token for a proposal.</summary>
    public static string Binding(string proposalId, string payloadHash) => $"{proposalId}:{payloadHash}";

    /// <summary>Splits a <c>octo_proposal</c> claim into proposal id and hash; null when malformed.</summary>
    public static (string ProposalId, string Hash)? ParseBinding(string? binding)
    {
        if (string.IsNullOrEmpty(binding))
        {
            return null;
        }

        var colon = binding.LastIndexOf(':');
        if (colon <= 0 || binding.Length - colon - 1 != 64)
        {
            return null;
        }

        var hash = binding[(colon + 1)..];
        return hash.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f') ? (binding[..colon], hash) : null;
    }

    /// <summary>The ActionChangeKind of a tool (System.Ai/ActionChangeKind: Create, Update, Delete, ...).</summary>
    public static int ChangeKindOf(string toolName) => toolName switch
    {
        _ when toolName.StartsWith("create_", StringComparison.Ordinal) => 0,
        _ when toolName.StartsWith("delete_", StringComparison.Ordinal) => 2,
        _ when toolName.Contains("pipeline", StringComparison.Ordinal) &&
               toolName.StartsWith("deploy", StringComparison.Ordinal) => 3,
        _ when toolName.Contains("ck_model", StringComparison.Ordinal) ||
               toolName.Contains("construction_kit", StringComparison.Ordinal) => 4,
        _ when toolName.Contains("blueprint", StringComparison.Ordinal) => 5,
        _ => 1
    };

    /// <summary>
    ///     The shape of a call as the proposal card and the stale check read it (Security Office, AB#6062 review of
    ///     PR 114): the keys <c>rtId</c>, <c>ckTypeId</c>, <c>entityData</c> and <c>tenantId</c> and, inside each
    ///     <c>entityData</c> item, <c>attributePath</c> and <c>value</c> are read whatever their casing, so a call that
    ///     spells <c>RtId</c> is not shown without its target and does not skip the stale check. A call is refused (null,
    ///     with <paramref name="error" />) when it cannot be read unambiguously: two keys that differ only in casing at the
    ///     top level or in an <c>entityData</c> item, a target or <c>entityData</c> of the wrong kind, <c>entityData</c>
    ///     without a <c>ckTypeId</c>, an item without an <c>attributePath</c>, the same attribute twice, or a
    ///     non-empty <c>clearSecretAttributes</c> (the card shows no secret, so it could not show that a stored
    ///     credential is cleared). A call with an
    ///     <c>rtId</c> but no <c>ckTypeId</c> (the rule and mapping tools) names no entity type, so it has no target.
    /// </summary>
    public static ProposalShape? ShapeOf(IReadOnlyDictionary<string, JsonElement>? arguments, out string? error)
    {
        error = null;
        var top = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in arguments ?? new Dictionary<string, JsonElement>())
        {
            if (!top.TryAdd(key, value))
            {
                error = $"the argument '{key}' is given twice in different casing";
                return null;
            }
        }

        string? StringOf(string name, out bool wrongKind)
        {
            wrongKind = false;
            if (!top.TryGetValue(name, out var element) || element.ValueKind is JsonValueKind.Null)
            {
                return null;
            }

            if (element.ValueKind != JsonValueKind.String)
            {
                wrongKind = true;
                return null;
            }

            return element.GetString();
        }

        var rtId = StringOf("rtId", out var rtIdWrong);
        var ckTypeId = StringOf("ckTypeId", out var ckTypeWrong);
        var tenantId = StringOf("tenantId", out var tenantWrong);
        if (rtIdWrong || ckTypeWrong || tenantWrong)
        {
            error = "rtId, ckTypeId and tenantId must be strings";
            return null;
        }

        if (top.TryGetValue("clearSecretAttributes", out var cleared) &&
            !(cleared.ValueKind is JsonValueKind.Null ||
              (cleared.ValueKind is JsonValueKind.Array && cleared.GetArrayLength() == 0)))
        {
            error = "it clears secret attributes, which a proposal cannot show";
            return null;
        }

        var changes = new List<(string Attribute, JsonNode? After)>();
        if (top.TryGetValue("entityData", out var data) && data.ValueKind != JsonValueKind.Null)
        {
            if (data.ValueKind != JsonValueKind.Array || ckTypeId == null)
            {
                error = "entityData must be a list and needs a ckTypeId";
                return null;
            }

            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var item in data.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    error = "every entityData item must be an object";
                    return null;
                }

                var fields = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in item.EnumerateObject())
                {
                    if (!fields.TryAdd(property.Name, property.Value))
                    {
                        error = $"an entityData item gives '{property.Name}' twice";
                        return null;
                    }
                }

                if (!fields.TryGetValue("attributePath", out var path) || path.ValueKind != JsonValueKind.String ||
                    string.IsNullOrWhiteSpace(path.GetString()))
                {
                    error = "every entityData item needs an attributePath";
                    return null;
                }

                if (!seen.Add(path.GetString()!))
                {
                    error = $"the attribute '{path.GetString()}' is changed twice";
                    return null;
                }

                changes.Add((path.GetString()!,
                    fields.TryGetValue("value", out var value) ? JsonNode.Parse(value.GetRawText()) : null));
            }
        }

        return new ProposalShape(rtId != null && ckTypeId != null ? (rtId, ckTypeId) : null, ckTypeId, tenantId, changes);
    }

    /// <summary>
    ///     The parameters of a tool that carry a secret (Security Office P5, AB#6062): every property of its input schema
    ///     whose description starts with <c>SENSITIVE:</c> (client and identity-provider secrets, passwords, API secret
    ///     values, an agent's client secret, and every such parameter added later), except the pipeline definition and
    ///     input (<see cref="CommunicationMethodCall.SensitiveParameterPrefix" />). Those stay proposable (a product
    ///     decision; the security rating is Low): a proposal is an ActionRecord the runtime-data
    ///     policy (AB#10115) hides from everyone but the session owner, and a deployed definition becomes tenant data
    ///     anyway. A call of a tool with a secret parameter is never recorded as a proposal.
    /// </summary>
    public static IReadOnlyList<string> SecretParametersOf(JsonElement inputSchema)
    {
        if (inputSchema.ValueKind != JsonValueKind.Object ||
            !inputSchema.TryGetProperty("properties", out var properties) ||
            properties.ValueKind != JsonValueKind.Object)
        {
            return [];
        }

        var secret = new List<string>();
        foreach (var property in properties.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object &&
                property.Value.TryGetProperty("description", out var description) &&
                description.ValueKind == JsonValueKind.String &&
                description.GetString() is { } text &&
                text.StartsWith(SensitiveMarker, StringComparison.Ordinal) &&
                !text.StartsWith(CommunicationMethodCall.SensitiveParameterPrefix, StringComparison.Ordinal))
            {
                secret.Add(property.Name);
            }
        }

        return secret;
    }

    /// <summary>The description marker of a parameter that carries a secret value.</summary>
    public const string SensitiveMarker = "SENSITIVE:";

    /// <summary>The outcome summary of an executed proposal; the tool's result is never stored.</summary>
    public const string ExecutedSummary = "Executed";

    /// <summary>The stored arguments of a refused or expired proposal: emptied, the hash and the metadata stay.</summary>
    public const string PurgedArguments = "{}";

    /// <summary>A one-line title for the proposal card.</summary>
    public static string TitleOf(string toolName, ProposalAffected? target) =>
        target == null
            ? $"Run {toolName}"
            : $"{Verb(ChangeKindOf(toolName))} {target.CkTypeId} '{target.DisplayName}'";

    /// <summary>A one-line effect for the proposal card.</summary>
    public static string DescriptionOf(string toolName, ProposalAffected? target, int changeCount) =>
        target == null
            ? $"The agent proposes to call {toolName}; nothing changes before you confirm."
            : changeCount > 0
                ? $"{Verb(ChangeKindOf(toolName))}s {changeCount} attribute(s) of {target.CkTypeId} '{target.DisplayName}' ({toolName})."
                : $"{Verb(ChangeKindOf(toolName))}s {target.CkTypeId} '{target.DisplayName}' ({toolName}).";

    /// <summary>
    ///     AB#10273: the card title of a call admitted by a grant that pins an entity: the action, the entity and, for a
    ///     workload, its chart and version (e.g. <c>Deploy System.Communication/Application 'Data App' (chart
    ///     octo-mesh-demo-app 3.5.90)</c>).
    /// </summary>
    public static string PinnedTitleOf(string toolName, AgentPinnedEntity pinned)
    {
        var verb = toolName.StartsWith("deploy", StringComparison.Ordinal) ? "Deploy" : Verb(ChangeKindOf(toolName));
        var chart = ChartOf(pinned);
        return $"{verb} {pinned.CkTypeId} '{pinned.DisplayName}'{(chart == null ? string.Empty : $" ({chart})")}";
    }

    /// <summary>AB#10273: the card effect of a call admitted by a grant that pins an entity, with every pinned value.</summary>
    public static string PinnedDescriptionOf(string toolName, AgentPinnedEntity pinned)
    {
        var values = pinned.PinnedValues.Count == 0
            ? string.Empty
            : " Pinned: " + string.Join(", ", pinned.PinnedValues.Select(p =>
                $"{p.Key} = {(p.Value.Length == 0 ? "(empty)" : p.Value)}")) + ".";
        return $"Runs {toolName} on {pinned.CkTypeId} '{pinned.DisplayName}' ({pinned.RtId}); the mandate admits only " +
               $"this entity with its pinned values.{values}";
    }

    /// <summary>
    ///     AB#10273: the card title of an import admitted by a <c>runtimeModel</c> constraint: the entity count per type
    ///     (e.g. <c>Import runtime model: 1 DataFlow, 2 Pipeline (2 pipelines)</c>).
    /// </summary>
    public static string RuntimeModelTitleOf(AgentRuntimeModelSummary model)
    {
        var counts = model.Entities.GroupBy(e => e.CkTypeId, StringComparer.Ordinal)
            .Select(g => $"{g.Count()} {g.Key[(g.Key.IndexOf('/') + 1)..]}");
        return $"Import runtime model: {string.Join(", ", counts)} ({model.PipelineCount} pipeline(s))";
    }

    /// <summary>AB#10273: the card effect of such an import: every entity with type and name, and the pipeline count.</summary>
    public static string RuntimeModelDescriptionOf(AgentRuntimeModelSummary model) =>
        $"Inserts {model.Entities.Count} new entities, among them {model.PipelineCount} pipeline(s); existing entities " +
        "are never overwritten (InsertOnly): " +
        string.Join("; ", model.Entities.Select(e => $"{e.CkTypeId} '{e.Name}' ({e.RtId})")) + ".";

    private static string? ChartOf(AgentPinnedEntity pinned) =>
        pinned.PinnedValues.TryGetValue("ChartName", out var name) && name.Length > 0
            ? pinned.PinnedValues.TryGetValue("ChartVersion", out var version) && version.Length > 0
                ? $"chart {name} {version}"
                : pinned.PinnedValues.ContainsKey("ChartVersion")
                    ? $"chart {name}, newest version"
                    : $"chart {name}"
            : null;

    /// <summary>The risk name of a risk level.</summary>
    public static string RiskName(McpRiskLevel risk) => risk switch
    {
        McpRiskLevel.Low => "Low",
        McpRiskLevel.Medium => "Medium",
        _ => "High"
    };

    /// <summary>The tool-result text the runner reads (<c>"proposalId"</c>) and the agent sees.</summary>
    public static string ProposalResultText(string proposalId, string title) =>
        JsonSerializer.Serialize(new
        {
            isSuccess = true,
            proposed = true,
            proposalId,
            status = "Proposed",
            message = $"Not executed: recorded as proposal '{title}'. A person confirms or rejects it; the tenant is " +
                      "unchanged until then. Do not call the tool again for the same change."
        }, JsonOptions);

    private static string Verb(int changeKind) => changeKind switch
    {
        0 => "Create",
        2 => "Delete",
        3 => "Deploy",
        4 => "Import",
        5 => "Install",
        _ => "Update"
    };

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sort(p.Value?.DeepClone())))),
        JsonArray array => new JsonArray(array.Select(item => Sort(item?.DeepClone())).ToArray()),
        _ => node?.DeepClone()
    };
}
