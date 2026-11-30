using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Meshmakers.Octo.Backend.McpServices.Models;

namespace Meshmakers.Octo.Backend.McpServices.Services.Agents;

/// <summary>
///     The stored payload of a proposal (AB#8480): the pinned call (tool, canonical arguments, tenant, hash) and what a
///     person sees before confirming it. Serialized as JSON into the <c>AfterState</c> attribute of the
///     <c>System.Ai/ActionRecord</c>; the before-values go into <c>BeforeState</c> (<see cref="ProposalBefore" />).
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

    /// <summary>Set while the pinned call executes: the confirming user (single use, AB#8480 P5).</summary>
    public string? ExecutingBy { get; init; }

    /// <summary>The outcome code of a decided proposal (MissingRights, ProposalStale, ProposalExpired, ...).</summary>
    public string? OutcomeCode { get; init; }

    /// <summary>A short outcome summary (never a secret, at most 4 KB).</summary>
    public string? OutcomeSummary { get; init; }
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

    /// <summary>The <c>rtId</c> and <c>ckTypeId</c> arguments of an entity call, when it has both.</summary>
    public static (string RtId, string CkTypeId)? TargetOf(IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        if (arguments == null || !arguments.TryGetValue("rtId", out var rtId) ||
            !arguments.TryGetValue("ckTypeId", out var ckTypeId) || rtId.ValueKind != JsonValueKind.String ||
            ckTypeId.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return (rtId.GetString()!, ckTypeId.GetString()!);
    }

    /// <summary>
    ///     The attribute changes of an entity call (<c>entityData: [{ attributePath, value }]</c>); empty for other
    ///     calls.
    /// </summary>
    public static IReadOnlyList<(string Attribute, JsonNode? After)> AttributeChangesOf(
        IReadOnlyDictionary<string, JsonElement>? arguments)
    {
        if (arguments == null || !arguments.TryGetValue("entityData", out var data) ||
            data.ValueKind != JsonValueKind.Array)
        {
            return [];
        }

        var changes = new List<(string, JsonNode?)>();
        foreach (var item in data.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.Object &&
                TryGetCaseInsensitive(item, "attributePath", out var path) && path.ValueKind == JsonValueKind.String)
            {
                changes.Add((path.GetString()!,
                    TryGetCaseInsensitive(item, "value", out var value) ? JsonNode.Parse(value.GetRawText()) : null));
            }
        }

        return changes;
    }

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

    private static bool TryGetCaseInsensitive(JsonElement element, string name, out JsonElement value)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = property.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static JsonNode? Sort(JsonNode? node) => node switch
    {
        JsonObject obj => new JsonObject(obj.OrderBy(p => p.Key, StringComparer.Ordinal)
            .Select(p => KeyValuePair.Create(p.Key, Sort(p.Value?.DeepClone())))),
        JsonArray array => new JsonArray(array.Select(item => Sort(item?.DeepClone())).ToArray()),
        _ => node?.DeepClone()
    };
}
