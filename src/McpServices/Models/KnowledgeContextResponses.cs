namespace Meshmakers.Octo.Backend.McpServices.Models;

/// <summary>A Verified page the knowledge context loaded (AB#11102).</summary>
public class KnowledgeContextPageDto
{
    /// <summary>Runtime id of the page.</summary>
    public string RtId { get; set; } = string.Empty;

    /// <summary>Slug of the page; read it in full with knowledge_get.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>Title of the version shown.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Kind (Feedback, HowTo, Reference, Project, ...).</summary>
    public string Kind { get; set; } = string.Empty;

    /// <summary>The Verified version whose text the context carries.</summary>
    public int Version { get; set; }

    /// <summary>The scope values that selected the page, e.g. <c>repository:octo-ai-services</c>.</summary>
    public List<string> MatchedBy { get; set; } = [];

    /// <summary>The passed review date (YYYY-MM-DD) of a stale page, else null.</summary>
    public string? StaleSince { get; set; }
}

/// <summary>A page in scope that no person verified: slug and title only (AB#11102).</summary>
public class KnowledgeContextHintDto
{
    /// <summary>Runtime id of the page.</summary>
    public string RtId { get; set; } = string.Empty;

    /// <summary>Slug of the page.</summary>
    public string Slug { get; set; } = string.Empty;

    /// <summary>Title of the page.</summary>
    public string Title { get; set; } = string.Empty;

    /// <summary>Draft or InReview.</summary>
    public string Status { get; set; } = string.Empty;

    /// <summary>The page's current version.</summary>
    public int Version { get; set; }

    /// <summary>The scope values that selected the page.</summary>
    public List<string> MatchedBy { get; set; } = [];
}

/// <summary>
///     Result of <c>knowledge_context</c> (AB#11102): the same answer as the AI service's REST read
///     <c>GET {tenantId}/v1/knowledgeContext</c>, which composes it, plus the number of reads recorded.
/// </summary>
public class KnowledgeContextResponse : KnowledgeResponse
{
    /// <summary>The composed context (at most <see cref="MaxChars" /> characters): pages wrapped as data, hints, omitted.</summary>
    public string Markdown { get; set; } = string.Empty;

    /// <summary>The Verified pages the markdown carries, in its order.</summary>
    public List<KnowledgeContextPageDto> Pages { get; set; } = [];

    /// <summary>The unverified pages listed as hints.</summary>
    public List<KnowledgeContextHintDto> Hints { get; set; } = [];

    /// <summary>Verified pages in scope that did not fit; read each with knowledge_get (verified: true).</summary>
    public List<KnowledgeContextPageDto> Omitted { get; set; } = [];

    /// <summary>Number of unverified hints that did not fit either.</summary>
    public int OmittedHints { get; set; }

    /// <summary>The limit applied.</summary>
    public int MaxChars { get; set; }

    /// <summary>Reads recorded in the knowledge read log (pages and hints; 0 when the tenant has no read log).</summary>
    public int ReadsRecorded { get; set; }
}
