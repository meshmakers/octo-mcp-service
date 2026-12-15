using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.DataTransferObjects;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Microsoft.AspNetCore.Http;

namespace Meshmakers.Octo.Backend.McpServices.Services.Knowledge;

/// <summary>What the calling session declared about itself in its request headers, after the pattern check.</summary>
/// <param name="SessionId">The session id (a UUID), or null when the header was missing or invalid.</param>
/// <param name="AgentType">The agent type, or null when the header was missing or invalid.</param>
/// <param name="RunTarget">0 Unknown, 1 Pod, 2 Machine (System.Ai/KnowledgeReadRunTarget).</param>
public sealed record KnowledgeReadClaims(string? SessionId, string? AgentType, int RunTarget);

/// <summary>How a session read a page (System.Ai/KnowledgeReadSource, System.Ai 4.31.0, AB#11102).</summary>
public enum KnowledgeReadSource
{
    /// <summary>A read recorded before System.Ai 4.31.0.</summary>
    Unknown = 0,

    /// <summary><c>knowledge_get</c>, on demand.</summary>
    Get = 1,

    /// <summary><c>knowledge_search</c> (reserved; the search records no reads).</summary>
    Search = 2,

    /// <summary><c>knowledge_context</c> loaded the page text.</summary>
    Context = 3,

    /// <summary><c>knowledge_context</c> listed the page as an unverified hint (slug and title only).</summary>
    ContextHint = 4
}

/// <summary>
///     The knowledge read log (AB#10850, Feature AB#10091): every successful <c>knowledge_get</c> upserts one
///     <c>System.Ai/KnowledgePageRead</c> per page, session and caller (last read time, read count); since System.Ai
///     4.31.0 (AB#11102) also the read source and the page version, and <c>knowledge_context</c> upserts one record per
///     loaded page (source Context) and per unverified hint (ContextHint).
/// </summary>
/// <remarks>
///     <para>
///         <b>Invariant:</b> the record is written only here, on the channel <see cref="KnowledgePages.WriteChannel" />
///         (the type's <c>writeAccess</c> refuses every generic write); its owner (<c>OwnerUserIds</c>) is the subject of
///         the validated token (a person's sub, a client token's client id), never a value of the request; session id,
///         agent type and run target are claims of the MCP client, taken from the request headers only when they match
///         their closed patterns and dropped otherwise; the record holds no page content.
///     </para>
///     <para>
///         The owned-only read policy over the type (AB#10818's session read policy) lets only the owner read the
///         record. A failure to record never fails the read: <see cref="TryRecordAsync" /> catches everything.
///     </para>
/// </remarks>
public static class KnowledgeReadLog
{
    /// <summary>CK type of the read log (System.Ai 4.23.0).</summary>
    public const string ReadType = "System.Ai/KnowledgePageRead";

    /// <summary>Association from a read record to its page.</summary>
    public const string ReadOfRole = "System.Ai/ReadOf";

    /// <summary>Header with the id of the calling agent session (a UUID).</summary>
    public const string SessionIdHeader = "X-Octo-Agent-Session-Id";

    /// <summary>Header with the agent type of the calling session, e.g. <c>dev-builder</c> or <c>octo-claude-pm:dev-builder</c>.</summary>
    public const string AgentTypeHeader = "X-Octo-Agent-Type";

    /// <summary>Header with where the calling session runs: <c>pod</c> or <c>machine</c>.</summary>
    public const string RunTargetHeader = "X-Octo-Agent-Run-Target";

    /// <summary>Attribute name of the read source (System.Ai 4.31.0, AB#11102).</summary>
    public const string SourceAttribute = "Source";

    /// <summary>Attribute name of the page version read (System.Ai 4.31.0, AB#11102).</summary>
    public const string PageVersionAttribute = "PageVersion";

    /// <summary>Prefix of the rtWellKnownName of a read record (followed by a hash of page, session and caller).</summary>
    public const string KeyPrefix = "read-";

    private static readonly Regex SessionIdPattern = new(
        "^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(100));

    private static readonly Regex AgentTypePattern = new(
        "^[a-z0-9][a-z0-9-]{0,62}(:[a-z0-9][a-z0-9-]{0,62})?$",
        RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>The CK type id of <see cref="ReadType" />.</summary>
    public static RtCkId<CkTypeId> ReadTypeId => new(ReadType);

    /// <summary>
    ///     Reads the three headers of <paramref name="request" /> and keeps each value only when it matches its closed
    ///     pattern (one value per header; a repeated header counts as invalid).
    /// </summary>
    public static KnowledgeReadClaims ReadClaims(HttpRequest? request)
    {
        if (request == null)
        {
            return new KnowledgeReadClaims(null, null, 0);
        }

        var sessionId = Single(request, SessionIdHeader);
        var agentType = Single(request, AgentTypeHeader);
        var runTarget = Single(request, RunTargetHeader);
        return new KnowledgeReadClaims(
            sessionId != null && SessionIdPattern.IsMatch(sessionId) ? sessionId.ToLowerInvariant() : null,
            agentType != null && AgentTypePattern.IsMatch(agentType) ? agentType : null,
            runTarget?.ToLowerInvariant() switch
            {
                "pod" => 1,
                "machine" => 2,
                _ => 0
            });
    }

    /// <summary>
    ///     The rtWellKnownName of the read record of <paramref name="pageRtId" />, <paramref name="sessionId" /> and
    ///     <paramref name="ownerSubject" />: a hash, so the name reveals neither the session nor the caller.
    /// </summary>
    /// <remarks>
    ///     AB#11102: a read of <c>knowledge_context</c> (<see cref="KnowledgeReadSource.Context" />,
    ///     <see cref="KnowledgeReadSource.ContextHint" />) is a record of its own beside the <c>knowledge_get</c> record of
    ///     the same page and session, so the session shows what it loaded at its start apart from what it read on demand;
    ///     the key of a <c>knowledge_get</c> read is unchanged.
    /// </remarks>
    public static string Key(OctoObjectId pageRtId, string? sessionId, string ownerSubject,
        KnowledgeReadSource source = KnowledgeReadSource.Get)
    {
        var text = source is KnowledgeReadSource.Context or KnowledgeReadSource.ContextHint
            ? $"{pageRtId}\n{sessionId}\n{ownerSubject}\n{source}"
            : $"{pageRtId}\n{sessionId}\n{ownerSubject}";
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        return KeyPrefix + Convert.ToHexStringLower(bytes)[..32];
    }

    /// <summary>
    ///     Records that <paramref name="ownerSubject" /> read <paramref name="page" />, on the knowledge write channel in a
    ///     session of the caller (<paramref name="writeSecurity" />). Returns false and logs nothing sensitive when the
    ///     tenant has no read log type or the write fails; never throws.
    /// </summary>
    public static async Task<bool> TryRecordAsync(ITenantRepository repository, RtSecurityContext writeSecurity,
        ICkCacheService ckCache, KnowledgeReadPolicyGate? policyGate, RtEntity page, string? ownerSubject,
        KnowledgeReadClaims claims, DateTime now, ILogger? logger,
        KnowledgeReadSource source = KnowledgeReadSource.Get, int? pageVersion = null)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(ownerSubject) ||
                !ckCache.TryGetRtCkType(repository.TenantId, ReadTypeId, out var type) || type == null)
            {
                // A caller without subject cannot own a record; a tenant before System.Ai 4.23.0 has no read log.
                return false;
            }

            if (policyGate == null || !await policyGate.AllowsRecordingAsync(repository, now))
            {
                // The owned-only read policy is not (yet) in force everywhere: a record could be read by others.
                logger?.LogDebug("Knowledge read of page {PageRtId} in tenant {TenantId} was not recorded: the read " +
                                 "policy is not in force or not yet settled.", page.RtId, repository.TenantId);
                return false;
            }

            var key = Key(page.RtId, claims.SessionId, ownerSubject, source);
            using var session = await repository.GetSessionAsync(writeSecurity);
            session.StartTransaction();
            var options = RtEntityQueryOptions.Create();
            options.FieldEquals("rtWellKnownName", key);
            var existing = (await repository.GetRtEntitiesByTypeAsync(session, ReadTypeId, options, 0, 2)).Items
                .FirstOrDefault(e => e.RtWellKnownName == key);

            var record = new RtEntity
            {
                RtId = existing?.RtId ?? OctoObjectId.GenerateNewId(), CkTypeId = ReadTypeId, RtWellKnownName = key
            };
            record.SetAttributeValue("LastReadAt", AttributeValueTypesDto.DateTime, now);
            record.SetAttributeValue("ReadCount", AttributeValueTypesDto.Int,
                (existing == null ? 0 : KnowledgePages.ToInt(existing.GetAttributeValueOrDefault("ReadCount"))) + 1);
            record.SetAttributeValue("RunTarget", AttributeValueTypesDto.Enum, claims.RunTarget);
            // AB#11102 (System.Ai 4.31.0): how and which version was read - only on a tenant whose type has them.
            var attributes = type.AllAttributes.Values.Select(a => a.AttributeName).ToHashSet(StringComparer.Ordinal);
            if (attributes.Contains(SourceAttribute))
            {
                record.SetAttributeValue(SourceAttribute, AttributeValueTypesDto.Enum, (int)source);
            }

            if (pageVersion != null && attributes.Contains(PageVersionAttribute))
            {
                record.SetAttributeValue(PageVersionAttribute, AttributeValueTypesDto.Int, pageVersion.Value);
            }
            if (claims.AgentType != null)
            {
                record.SetAttributeValue("AgentType", AttributeValueTypesDto.String, claims.AgentType);
            }

            // The owner always comes from the token, also on an update (an update payload carrying it is checked by the
            // engine's owner-value rule under an owned-only write grant).
            record.SetAttributeValue("OwnerUserIds", AttributeValueTypesDto.StringArray, new List<string> { ownerSubject });
            List<AssociationUpdateInfo> associations = [];
            if (existing == null)
            {
                if (claims.SessionId != null)
                {
                    record.SetAttributeValue("SessionId", AttributeValueTypesDto.String, claims.SessionId);
                }

                associations.Add(AssociationUpdateInfo.CreateInsert(new RtEntityId(ReadTypeId, record.RtId),
                    new RtEntityId(KnowledgePages.PageTypeId, page.RtId), new RtCkId<CkAssociationRoleId>(ReadOfRole)));
            }

            var result = new OperationResult();
            await repository.ApplyChangesAsync(session,
                [
                    existing == null
                        ? EntityUpdateInfo<RtEntity>.CreateInsert(ReadTypeId, record)
                        : EntityUpdateInfo<RtEntity>.CreateUpdate(new RtEntityId(ReadTypeId, record.RtId), record)
                ], associations, result);
            if (result.HasErrors || result.HasFatalErrors)
            {
                await session.AbortTransactionAsync();
                logger?.LogWarning("Knowledge read of page {PageRtId} in tenant {TenantId} was not recorded: the write was refused.",
                    page.RtId, repository.TenantId);
                return false;
            }

            await session.CommitTransactionAsync();
            return true;
        }
        catch (Exception ex)
        {
            // Recording is best effort: knowledge_get answers the same with or without it.
            logger?.LogWarning("Knowledge read of page {PageRtId} in tenant {TenantId} was not recorded: {Error}",
                page.RtId, repository.TenantId, ex.GetType().Name);
            return false;
        }
    }

    private static string? Single(HttpRequest request, string name) =>
        request.Headers.TryGetValue(name, out var values) && values.Count == 1 && values[0] is { Length: > 0 and <= 200 } v
            ? v.Trim()
            : null;
}
