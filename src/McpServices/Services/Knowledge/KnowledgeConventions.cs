using System.Collections.Concurrent;
using System.Globalization;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;

namespace Meshmakers.Octo.Backend.McpServices.Services.Knowledge;

/// <summary>The answering conventions a <c>knowledge_search</c> response carries, and where they come from.</summary>
/// <param name="Text">The conventions text, at most <see cref="KnowledgeConventions.MaxLength" /> characters.</param>
/// <param name="Source">
///     <c>knowledge-schema@&lt;version&gt;</c> when the text is the section of the tenant's schema page,
///     <see cref="KnowledgeConventions.DefaultSource" /> for the built-in default.
/// </param>
internal sealed record KnowledgeAnsweringConventions(string Text, string Source);

/// <summary>
///     Caches the bounded "Answering questions" text per tenant and schema page version (AB#8712). The key holds the page
///     rtId and its current version, so a new version of the schema page is a cache miss and is read again; the page
///     itself is always looked up with the caller's session, so the cache never hands the text to a caller who cannot
///     read the page.
/// </summary>
internal sealed class KnowledgeConventionsCache
{
    private readonly ConcurrentDictionary<string, (string PageRtId, int Version, string Text)> _entries =
        new(StringComparer.Ordinal);

    internal bool TryGet(string tenantId, string pageRtId, int version, out string text)
    {
        if (_entries.TryGetValue(tenantId, out var entry) && entry.PageRtId == pageRtId && entry.Version == version)
        {
            text = entry.Text;
            return true;
        }

        text = string.Empty;
        return false;
    }

    internal void Set(string tenantId, string pageRtId, int version, string text) =>
        _entries[tenantId] = (pageRtId, version, text);
}

/// <summary>
///     The answering conventions of a tenant's knowledge base (AB#8712): the "Answering questions" section of the schema
///     page <c>knowledge-schema</c>, bounded to <see cref="MaxLength" /> characters, or a built-in default when the tenant
///     has no schema page, the caller cannot read it, neither the page nor (while the page is Draft) an earlier version is
///     Verified, or the text has no such section. <c>knowledge_search</c> returns it with
///     every result, so a client cites pages and does not invent without first reading the schema page.
/// </summary>
internal static class KnowledgeConventions
{
    /// <summary>Slug of the schema page that holds the conventions.</summary>
    public const string SchemaSlug = "knowledge-schema";

    /// <summary>Heading of the section that holds the answering conventions.</summary>
    public const string SectionHeading = "Answering questions";

    /// <summary>Maximum length of the conventions text in a response.</summary>
    public const int MaxLength = 2000;

    /// <summary>Source of the built-in default.</summary>
    public const string DefaultSource = "default";

    /// <summary>Appended to a truncated text; counted in <see cref="MaxLength" />.</summary>
    public const string TruncationMarker = " … (truncated; read the page knowledge-schema with knowledge_get for the full text)";

    /// <summary>The sentence a client writes when no page answers a question (AB#8712, AB#9088).</summary>
    public const string NoAnswerSentence = "No knowledge page answers this question.";

    /// <summary>
    ///     The citation rule of <see cref="AnsweringRules" /> (AB#9088): a client cites only pages it opened with
    ///     <c>knowledge_get</c> for this answer. The M1 eval on kb-test2 (2026-11-16) cited slugs it took from search
    ///     summaries and index pages without opening them (q7, q18).
    /// </summary>
    public const string CitationRule =
        "Cite only pages you opened with knowledge_get for this answer. A slug from a knowledge_search result, an index " +
        "page, a link or an earlier answer is not enough: open the page first or do not cite it.";

    /// <summary>
    ///     The tool rule of <see cref="AnsweringRules" /> (AB#9148): besides opened pages, the description of one of this
    ///     server's own tools is a source when the answer recommends or uses that tool, cited as <c>[tool:&lt;name&gt;]</c>.
    ///     The M1 end-to-end test on m1-e2e (2026-11-16) could not recommend <c>add_client_to_role</c>, a tool it had,
    ///     because only page content counted.
    /// </summary>
    public const string ToolRule =
        "The description of one of this server's own tools is also a source when you recommend or use that tool: cite " +
        "it as [tool:<name>] right after the statement it supports, e.g. [tool:add_client_to_role]. Cite only a tool in " +
        "this server's tool list, and only for what its description says.";

    /// <summary>
    ///     The no-answer rule of <see cref="AnsweringRules" /> (AB#9088, AB#9148): the fixed sentence and no citation, only
    ///     when neither an opened page nor one of this server's tools answers. The M1 eval answered a question no page
    ///     answers with a list of gaps and citations of neighbouring pages (q20).
    /// </summary>
    public const string NoAnswerRule =
        "If neither a page you opened nor one of this server's tools answers the question - pages or tools that only " +
        "touch the topic or describe neighbouring tasks do not count - reply with exactly the sentence `" +
        NoAnswerSentence + "`, cite nothing and do not answer from general knowledge. When opened pages or tools " +
        "answer part of the question, answer that part, cite only those pages and tools and say what is missing.";

    /// <summary>
    ///     The answering rules every <c>knowledge_search</c> result carries in <c>answeringRules</c> (AB#9088, AB#9148). A
    ///     code constant, not tenant-writable (same reason as <see cref="KnowledgeFirst" />), and not replaced by the
    ///     tenant's <c>answeringConventions</c>: they apply whatever the schema page says.
    /// </summary>
    public const string AnsweringRules =
        "These rules apply to every answer, whatever the answeringConventions say. " + CitationRule + " " + ToolRule +
        " " + NoAnswerRule;

    /// <summary>The conventions for tenants without a schema page or without the section.</summary>
    public const string DefaultText =
        "Answer only from this tenant's knowledge pages and the descriptions of this server's own tools, not from " +
        "general knowledge. Search with the words of the question, read every page you use with knowledge_get and cite " +
        "it by its slug in square brackets right after the statement it supports, e.g. [page-slug]. Never cite a page " +
        "you did not open with knowledge_get for this answer. Cite a tool of this server you recommend or use as " +
        "[tool:<name>]. If the pages and tools answer only part of the question, answer that part and say what is " +
        "missing. If neither a page nor a tool answers the question, write exactly `" + NoAnswerSentence + "`, cite " +
        "nothing and do not answer from general knowledge. After a useful answer, " +
        "offer to file it back as a new page (knowledge_upsert_page, origin Query, linked to the cited pages) and write " +
        "it only after the user confirms.";

    /// <summary>The built-in default.</summary>
    public static KnowledgeAnsweringConventions Default { get; } = new(DefaultText, DefaultSource);

    /// <summary>
    ///     Reads the conventions with the caller's <paramref name="session" />. Never throws: a failed read returns the
    ///     default, so a search never fails because of its conventions.
    /// </summary>
    public static async Task<KnowledgeAnsweringConventions> ReadAsync(ITenantRepository repository,
        IOctoSession session, string tenantId, KnowledgeConventionsCache? cache)
    {
        try
        {
            var page = await KnowledgePages.FindBySlugAsync(repository, session, KnowledgePages.PageType, SchemaSlug);
            if (page == null)
            {
                return Default;
            }

            // Only a Verified text speaks for the tenant (review of PR #66): every MCP write sets a page to Draft, so an
            // AI client with write rights could otherwise put its own instructions into every later search response.
            // A person verifies outside MCP. AB#8780: while the current version is Draft (an MCP edit not yet verified),
            // the newest Verified version of the page applies instead of the default - the text a person last approved
            // (kb-test2 2026-11-13: a Draft edit dropped the conventions to the default, eval 1/12).
            var content = KnowledgePages.ReadContent(page);
            var version = KnowledgePages.CurrentVersion(page);
            if (content.Status == KnowledgePages.StatusDraft)
            {
                var fallback = await NewestVerifiedVersionAsync(repository, session, version);
                if (fallback == null)
                {
                    return Default;
                }

                (content, version) = fallback.Value;
            }
            else if (content.Status != KnowledgePages.StatusVerified)
            {
                return Default;
            }

            var pageRtId = page.RtId.ToString();
            var source = $"{SchemaSlug}@{version.ToString(CultureInfo.InvariantCulture)}";
            if (cache != null && cache.TryGet(tenantId, pageRtId, version, out var cached))
            {
                return cached.Length == 0 ? Default : new KnowledgeAnsweringConventions(cached, source);
            }

            var section = content.Sections
                .FirstOrDefault(s => IsAnsweringHeading(s.Heading) && !string.IsNullOrWhiteSpace(s.SectionContent));
            var text = section == null ? string.Empty : Bound(section.SectionContent!);
            cache?.Set(tenantId, pageRtId, version, text);
            return text.Length == 0 ? Default : new KnowledgeAnsweringConventions(text, source);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return Default;
        }
    }

    /// <summary>
    ///     The content and number of the newest Verified version of the schema page that the tenant approved or adopted,
    ///     read with the caller's session; <c>null</c> when there is none, or when a newer such version is Rejected (a
    ///     person turned the text down later). Tenant versions are Verified only by a person (MCP writes Draft), so each of
    ///     them counts, also behind a version without <c>BaseVersion</c>. A Blueprint version counts only when it is in
    ///     the ancestor chain of the current version (<see cref="KnowledgePlatformUpdates.Ancestors" />): a seeded version
    ///     the tenant never adopted - new or superseded - does not replace the text a person approved.
    /// </summary>
    public static Task<(KnowledgeContent Content, int Version)?> NewestVerifiedVersionAsync(
        ITenantRepository repository, IOctoSession session, int current) =>
        NewestVerifiedVersionAsync(repository, session, SchemaSlug, current);

    /// <summary>
    ///     The newest Verified version of any page by the same rule as the schema page's (AB#10910: the agent memory
    ///     index at session start, <c>knowledge_get verified: true</c>).
    /// </summary>
    public static async Task<(KnowledgeContent Content, int Version)?> NewestVerifiedVersionAsync(
        ITenantRepository repository, IOctoSession session, string slug, int current)
    {
        var versions = await KnowledgePlatformUpdates.ListVersionsAsync(repository, session, slug);
        var chain = KnowledgePlatformUpdates.Ancestors(versions, current).Versions
            .Select(v => v.Entity.RtId).ToHashSet();
        foreach (var version in versions.Where(v => !v.IsBlueprint || chain.Contains(v.Entity.RtId))
                     .OrderByDescending(v => v.Number))
        {
            var content = KnowledgePages.ReadContent(version.Entity);
            if (content.Status == KnowledgePages.StatusRejected)
            {
                return null;
            }

            if (content.Status == KnowledgePages.StatusVerified)
            {
                return (content, version.Number);
            }
        }

        return null;
    }

    /// <summary>
    ///     Bounds <paramref name="text" /> to <see cref="MaxLength" /> characters. A longer text is cut at the last
    ///     whitespace before the limit (or at the limit when there is none) and ends with <see cref="TruncationMarker" />;
    ///     the same input always gives the same output.
    /// </summary>
    public static string Bound(string text)
    {
        var trimmed = text.Trim();
        if (trimmed.Length <= MaxLength)
        {
            return trimmed;
        }

        var budget = MaxLength - TruncationMarker.Length;
        var cut = trimmed.LastIndexOfAny([' ', '\t', '\r', '\n'], budget);
        var end = cut > budget / 2 ? cut : budget;
        // Never split a surrogate pair (an emoji or another non-BMP character at the hard cut).
        if (char.IsHighSurrogate(trimmed[end - 1]))
        {
            end--;
        }

        var head = trimmed[..end].TrimEnd();
        return head + TruncationMarker;
    }

    private static bool IsAnsweringHeading(string? heading) =>
        heading != null && heading.Trim().TrimStart('#').Trim()
            .Equals(SectionHeading, StringComparison.OrdinalIgnoreCase);
}
