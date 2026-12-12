using System.Collections.Concurrent;
using System.Globalization;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;

namespace Meshmakers.Octo.Backend.McpServices.Services.Knowledge;

/// <summary>
///     AB#10850: the knowledge read log is written only while the owned-only read policy that hides a caller's reads from
///     everyone else is in force on the tenant - the AI service's <c>AgentSessionReadPolicy</c> (put in force by its
///     <c>AgentSessionDataPolicyGuard</c>), enforced, scope owned-only, action Read, targeting
///     <c>System.Ai/KnowledgePageRead</c>.
///     <para>
///         <b>Invariant:</b> no read record exists that another caller could read through the generic APIs (GraphQL). The
///         engine caches a tenant's data policies per process for up to 60 s and a policy write does not invalidate the
///         other processes (AB#10883), so a record is written only after this service has seen the policy in force and
///         unchanged for <see cref="DefaultSettleTime" /> - the same mitigation the AI service's proposal API uses
///         (AB#10855). Until then, and whenever the policy is missing or weakened, reads are not recorded (fail closed;
///         <c>knowledge_get</c> answers the same).
///     </para>
/// </summary>
public sealed class KnowledgeReadPolicyGate(TimeSpan settleTime)
{
    /// <summary>Longer than the engine's 60 s policy cache.</summary>
    public static readonly TimeSpan DefaultSettleTime = TimeSpan.FromSeconds(90);

    /// <summary>Well-known name of the read policy (octo-ai-services <c>AgentSessionDataPolicyGuard.Read</c>).</summary>
    public const string ReadPolicyName = "AgentSessionReadPolicy";

    private const int Enforce = 0;
    private const int ScopeOwnedOnly = 1;
    private static readonly RtCkId<CkTypeId> DataPolicyTypeId = new("System.Identity/DataPolicy");

    private readonly ConcurrentDictionary<string, (string Fingerprint, DateTime FirstSeenUtc)> _seen = new();

    /// <summary>A gate with the <see cref="DefaultSettleTime" />.</summary>
    public KnowledgeReadPolicyGate() : this(DefaultSettleTime)
    {
    }

    /// <summary>
    ///     True when the read policy is in force on the tenant of <paramref name="repository" /> and was seen unchanged for
    ///     the settle time. Reads the policy on a system session (the caller may not read identity data).
    /// </summary>
    public async Task<bool> AllowsRecordingAsync(ITenantRepository repository, DateTime now)
    {
        // A server-side check (as AgentMandateGuard): the policy entity is read as the system and nothing of it reaches
        // the caller; the caller's own session may not read identity data (AB#5030 forbids only the implicit form).
        using var session = await repository.GetSessionAsync(RtSecurityContext.System);
        var options = RtEntityQueryOptions.Create();
        options.FieldEquals("rtWellKnownName", ReadPolicyName);
        var policy = (await repository.GetRtEntitiesByTypeAsync(session, DataPolicyTypeId, options, 0, 2)).Items
            .FirstOrDefault(p => p.RtWellKnownName == ReadPolicyName);

        var targets = Strings(policy?.GetAttributeValueOrDefault("TargetCkTypeIds"));
        var actions = Strings(policy?.GetAttributeValueOrDefault("Actions"));
        var mode = KnowledgePages.ToInt(policy?.GetAttributeValueOrDefault("EnforcementMode"));
        var scope = KnowledgePages.ToInt(policy?.GetAttributeValueOrDefault("Scope"));
        if (policy == null || mode != Enforce || scope != ScopeOwnedOnly ||
            !targets.Contains(KnowledgeReadLog.ReadType, StringComparer.Ordinal) ||
            !actions.Contains("Read", StringComparer.Ordinal))
        {
            _seen.TryRemove(repository.TenantId, out _);
            return false;
        }

        var fingerprint = string.Join("|", policy.RtId.ToString(),
            policy.RtChangedDateTime?.ToUniversalTime().Ticks.ToString(CultureInfo.InvariantCulture) ?? "-",
            string.Join(",", targets.Order(StringComparer.Ordinal)), string.Join(",", actions.Order(StringComparer.Ordinal)));
        var seen = _seen.AddOrUpdate(repository.TenantId, (fingerprint, now),
            (_, previous) => previous.Fingerprint == fingerprint ? previous : (fingerprint, now));
        return now - seen.FirstSeenUtc >= settleTime;
    }

    private static List<string> Strings(object? value) =>
        value is IEnumerable<object> items ? items.Select(i => i?.ToString() ?? string.Empty).ToList() : [];
}
