using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Meshmakers.Octo.Backend.McpServices.Models;

/// <summary>
///     One section of a knowledge page. The property names are those of the KnowledgeCapture prototype's generation
///     JSON (<c>heading</c>, <c>sectionContent</c>, <c>sortOrder</c>), so its prompts keep working (AB#8484).
/// </summary>
public class KnowledgeSectionDto
{
    /// <summary>Section heading.</summary>
    [Description("Section heading, e.g. 'Summary', 'Steps', 'Pitfalls'.")]
    [JsonPropertyName("heading")]
    public string Heading { get; set; } = string.Empty;

    /// <summary>Section content (markdown).</summary>
    [Description("Section content in markdown.")]
    [JsonPropertyName("sectionContent")]
    public string SectionContent { get; set; } = string.Empty;

    /// <summary>Order of the section in the page.</summary>
    [Description("Order of the section in the page (0 first).")]
    [JsonPropertyName("sortOrder")]
    public int SortOrder { get; set; }
}

/// <summary>A quote-level source attribution (prototype <c>Citation</c>).</summary>
public class KnowledgeCitationDto
{
    /// <summary>Heading of the section the citation supports.</summary>
    [Description("Heading of the section this citation supports.")]
    [JsonPropertyName("sectionRef")]
    public string SectionRef { get; set; } = string.Empty;

    /// <summary>Word-for-word quote from the source.</summary>
    [Description("Word-for-word quote from the source.")]
    [JsonPropertyName("sourceQuote")]
    public string SourceQuote { get; set; } = string.Empty;

    /// <summary>Optional anchor in the source (commit, work item, page, timestamp).</summary>
    [Description("Optional anchor in the source: commit hash, work item id, page number, timestamp.")]
    [JsonPropertyName("sourceAnchor")]
    public string? SourceAnchor { get; set; }

    /// <summary>RtId of the cited SourceArtifact or KnowledgePage.</summary>
    [Description("RtId of the cited SourceArtifact (or knowledge page). SourceArtifacts are linked with GeneratedFrom.")]
    [JsonPropertyName("sourceRtId")]
    public string? SourceRtId { get; set; }
}

/// <summary>A claim the verification pass could not ground (prototype <c>HallucinationFlag</c>).</summary>
public class KnowledgeHallucinationFlagDto
{
    /// <summary>The unsupported claim.</summary>
    [Description("The claim that could not be grounded in the sources.")]
    [JsonPropertyName("claim")]
    public string Claim { get; set; } = string.Empty;

    /// <summary>Why it was flagged.</summary>
    [Description("One-sentence reason why the claim was flagged.")]
    [JsonPropertyName("reason")]
    public string Reason { get; set; } = string.Empty;
}

/// <summary>A page in a search result or the index.</summary>
public class KnowledgePageSummaryDto
{
    /// <summary>Slug (well-known name) of the page; cite pages by it.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>Runtime id of the page.</summary>
    public string RtId { get; set; } = string.Empty;

    /// <summary>Title.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Kind (Concept, Entity, HowTo, Summary, Skill, Schema, Feedback, Project, Reference).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>Verification status (Draft, InReview, Verified, Rejected).</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>Summary sentence.</summary>
    public string? Summary { get; set; }

    /// <summary>Current version number.</summary>
    public int CurrentVersion { get; set; }

    /// <summary>
    ///     Relevance score of a search (higher first); 0 in the index. Title, summary, section and slug hits of the query
    ///     words, plus a bonus for every query word the title or slug names (AB#9165).
    /// </summary>
    public double Score { get; set; }

    /// <summary>
    ///     The query words this page contains (or an inflected form of them), AB#9165; <c>null</c> in the index. A page
    ///     that lacks the words a question is about does not answer it, however high its score.
    /// </summary>
    public List<string>? MatchedTerms { get; set; }

    /// <summary>The MCP resource URI of the page (<c>knowledge-page://{tenantId}/{slug}</c>).</summary>
    public string Uri { get; set; } = string.Empty;

    /// <summary>
    ///     AB#11101: the team knowledge of the page - scope, review date and evidence; <c>null</c> when the page has none
    ///     (or the tenant's System.Ai is older than 4.30.0).
    /// </summary>
    public KnowledgeScopeDto? Scope { get; set; }
}

/// <summary>
///     AB#11101: the team knowledge of a page. The scope selects where the page is found (knowledge_search filters); it
///     never changes who reads the page.
/// </summary>
public class KnowledgeScopeDto
{
    /// <summary>Team key, e.g. <c>sbs-tss</c>.</summary>
    public string? Team { get; set; }

    /// <summary>Person (user name or subject id) of a working preference.</summary>
    public string? Person { get; set; }

    /// <summary>Repositories, lower-case names.</summary>
    public List<string>? Repositories { get; set; }

    /// <summary>Software part key, e.g. <c>ai-platform</c>.</summary>
    public string? SoftwarePart { get; set; }

    /// <summary>Feature reference, e.g. <c>AB#11017</c>.</summary>
    public string? Feature { get; set; }

    /// <summary>Review date (YYYY-MM-DD).</summary>
    public string? ReviewBy { get; set; }

    /// <summary>Evidence: commit SHAs.</summary>
    public List<string>? EvidenceCommits { get; set; }

    /// <summary>Evidence: work item references (AB#&lt;id&gt;).</summary>
    public List<string>? EvidenceWorkItems { get; set; }

    internal static KnowledgeScopeDto? From(Meshmakers.Octo.Backend.McpServices.Services.Knowledge.KnowledgeTeamMeta meta) =>
        meta.IsEmpty
            ? null
            : new KnowledgeScopeDto
            {
                Team = meta.Team,
                Person = meta.Person,
                Repositories = meta.Repositories.Count == 0 ? null : meta.Repositories.ToList(),
                SoftwarePart = meta.SoftwarePart,
                Feature = meta.Feature,
                ReviewBy = meta.ReviewBy?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                EvidenceCommits = meta.Commits.Count == 0 ? null : meta.Commits.ToList(),
                EvidenceWorkItems = meta.WorkItems.Count == 0 ? null : meta.WorkItems.ToList()
            };
}

/// <summary>Base envelope of the knowledge tools.</summary>
public class KnowledgeResponse
{
    /// <summary>True on success.</summary>
    public bool IsSuccess { get; set; }

    /// <summary>Error message when the call failed.</summary>
    public string? ErrorMessage { get; set; }

    /// <summary>Machine-readable error code, e.g. <c>ContentRejected</c>, <c>VersionConflict</c>, <c>NotFound</c>.</summary>
    public string? ErrorCode { get; set; }

    /// <summary>Human-readable outcome.</summary>
    public string? Message { get; set; }

    /// <summary>Tenant the call ran in.</summary>
    public string? TenantId { get; set; }
}

/// <summary>Result of <c>knowledge_search</c>.</summary>
public class KnowledgeSearchResponse : KnowledgeResponse
{
    /// <summary>Matching pages, best first.</summary>
    public List<KnowledgePageSummaryDto> Pages { get; set; } = [];

    /// <summary>
    ///     How to answer from these pages (AB#8712): the "Answering questions" section of the tenant's schema page
    ///     <c>knowledge-schema</c> (at most 2000 characters, longer text is truncated), or a built-in default when the
    ///     tenant has no such page or section. Set on every successful search.
    /// </summary>
    public string? AnsweringConventions { get; set; }

    /// <summary>
    ///     Where <see cref="AnsweringConventions" /> comes from: <c>knowledge-schema@&lt;version&gt;</c>, or <c>default</c>
    ///     for the built-in text.
    /// </summary>
    public string? AnsweringConventionsSource { get; set; }

    /// <summary>
    ///     The fixed answering rules (AB#9088, AB#9148): cite only pages opened with <c>knowledge_get</c> for this answer,
    ///     cite a tool of this server whose description the answer relies on as <c>[tool:&lt;name&gt;]</c>, and when
    ///     neither a page nor a tool answers reply with exactly <c>No knowledge page answers this question.</c> and cite
    ///     nothing. A server
    ///     constant that applies on top of <see cref="AnsweringConventions" />, which a tenant cannot replace. Set on every
    ///     successful search.
    /// </summary>
    public string? AnsweringRules { get; set; }

    /// <summary>
    ///     Set when the tenant has no Skill page (AB#9087): the OctoMesh builder knowledge (blueprint
    ///     <c>System.Ai.Builder</c>) is not installed, and the hint says how a tenant administrator installs it (opt-in,
    ///     <c>InstallBlueprint -b System.Ai.Builder-&lt;version&gt;</c> or the MCP tool <c>install_blueprint</c>).
    ///     <c>null</c> when the tenant has Skill pages.
    /// </summary>
    public string? BuilderKnowledgeHint { get; set; }

    /// <summary>
    ///     The query words no matching page contains, not even beyond the limit (AB#9165); <c>null</c> in the index. When
    ///     one of them is a content word (not a stop word, manner adverb or typo) the message says that the pages may answer a neighbouring
    ///     question, not this one.
    /// </summary>
    public List<string>? UnmatchedTerms { get; set; }
}

/// <summary>Result of <c>knowledge_get</c>.</summary>
public class KnowledgePageResponse : KnowledgeResponse
{
    /// <summary>The page.</summary>
    public KnowledgePageSummaryDto? Page { get; set; }

    /// <summary>The version shown (the current one unless a version was asked for).</summary>
    public int Version { get; set; }

    /// <summary>
    ///     Verification status of the version shown (Draft, InReview, Verified, Rejected); <see cref="Page" /> carries
    ///     the status of the current version. With <c>verified: true</c> it is always Verified (AB#10910).
    /// </summary>
    public string? VersionStatus { get; set; }

    /// <summary>The page (or the asked version) rendered as markdown.</summary>
    public string? Markdown { get; set; }

    /// <summary>Slugs of the pages this page links to.</summary>
    public List<string> LinksTo { get; set; } = [];

    /// <summary>RtIds of the source artifacts the page was generated from.</summary>
    public List<string> GeneratedFrom { get; set; } = [];

    /// <summary>The sections.</summary>
    public List<KnowledgeSectionDto> Sections { get; set; } = [];

    /// <summary>The citations.</summary>
    public List<KnowledgeCitationDto> Citations { get; set; } = [];

    /// <summary>Claims flagged by a verification pass.</summary>
    public List<KnowledgeHallucinationFlagDto> HallucinationFlags { get; set; } = [];

    /// <summary>
    ///     True when <see cref="Markdown" /> was cut at the length limit of <c>knowledge_get</c>; the sections then carry
    ///     their headings only, and one section is read in full with the <c>section</c> parameter.
    /// </summary>
    public bool Truncated { get; set; }

    /// <summary>Length in characters of the whole rendered page (or of the section asked for), also when it was cut.</summary>
    public int TotalLength { get; set; }
}

/// <summary>Result of the knowledge write tools.</summary>
public class KnowledgeWriteResponse : KnowledgeResponse
{
    /// <summary>The page after the write.</summary>
    public KnowledgePageSummaryDto? Page { get; set; }

    /// <summary>True when the page was created by this call.</summary>
    public bool Created { get; set; }

    /// <summary>True when <c>expectedVersion</c> was stale; nothing was written.</summary>
    public bool IsConflict { get; set; }

    /// <summary>Cited or named source artifacts that were linked with GeneratedFrom.</summary>
    public List<string> LinkedSources { get; set; } = [];

    /// <summary>Cited rtIds that are not SourceArtifacts of the tenant (kept as citations, not linked).</summary>
    public List<string> UnresolvedSources { get; set; } = [];
}
