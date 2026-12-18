using System.ComponentModel;
using Meshmakers.Octo.Backend.McpServices.ContentGuard;
using Meshmakers.Octo.Backend.McpServices.Models;
using Meshmakers.Octo.Backend.McpServices.Services;
using Meshmakers.Octo.Backend.McpServices.Services.ContentGuard;
using Meshmakers.Octo.Backend.McpServices.Services.Knowledge;
using Meshmakers.Octo.ConstructionKit.Contracts;
using Meshmakers.Octo.ConstructionKit.Contracts.Services;
using Meshmakers.Octo.Runtime.Contracts;
using Meshmakers.Octo.Runtime.Contracts.MongoDb.Repositories;
using Meshmakers.Octo.Runtime.Contracts.Repositories.Query;
using Meshmakers.Octo.Runtime.Contracts.RepositoryEntities;
using Meshmakers.Octo.Runtime.Contracts.Secrets;
using ModelContextProtocol.Server;

namespace Meshmakers.Octo.Backend.McpServices.Tools;

/// <summary>
///     The tenant knowledge base over MCP (AB#8484, Feature AB#8450): search, read, write, link, restore and review
///     knowledge pages (System.Ai 4.7.0 <c>KnowledgePage</c>). Family 2: the engine directly, with the caller's own
///     session, so the caller's CK roles and data permissions decide what may be read and written. Every write runs the
///     content guard (AB#8475) and appends a <c>KnowledgePageVersion</c>; pages are written only through these tools.
/// </summary>
[McpServerToolType]
public static class KnowledgeTools
{
    internal const int MaxSearchCandidates = 200;

    /// <summary>
    ///     AB#9165: pages read per hint word to confirm that no page contains it. The search reads at most
    ///     <see cref="MaxSearchCandidates" /> pages, so a page with a rare word can be left out when common words fill the
    ///     preselection; a text-index query for the word alone finds it.
    /// </summary>
    internal const int HintProbeCandidates = 20;

    /// <summary>AB#9165: at most this many hint words are confirmed with a query of their own.</summary>
    internal const int MaxHintProbes = 5;

    /// <summary>
    ///     Take of the Skill page probe (AB#9087): one page of kind Skill, found by a field filter, decides whether the
    ///     tenant has the builder knowledge when the matched pages hold none.
    /// </summary>
    internal const int SkillProbeCandidates = 1;

    /// <summary>
    ///     AB#9165: bonus per query word that the page's title or slug names. A page whose title or slug names a query
    ///     word is about it; that must outweigh a long page that only mentions the word often (section hits count at most
    ///     5 per word), or broad overview pages rank above the specific page.
    /// </summary>
    internal const double TopicBonus = 15;

    /// <summary>
    ///     AB#9165: a search whose result leaves at least this many content words of the query unmatched (no listed or
    ///     unlisted match contains them, <see cref="HintTerms" />) tells the caller that the pages may not answer the
    ///     question. One is enough: the eval's no-answer questions q12 ("Apple") and q23 ("laptop") miss a single word.
    ///     Function and filler words (<see cref="StopWords" />), manner adverbs and typos never count (<see cref="HintTerms" />).
    /// </summary>
    internal const int NoAnswerHintMinUnmatchedTerms = 1;

    /// <summary>Searches the knowledge pages of the tenant, best match first.</summary>
    [McpServerTool(Name = "knowledge_search")]
    [Description(
        "Search the tenant's knowledge base (knowledge pages). Returns pages best first with slug, title, kind, " +
        "verification status, summary, current version and the resource URI. Rejected pages are left out unless " +
        "status is Rejected (knowledge_get still reads them). With a query only pages that contain at least " +
        "one of its words or an inflected form of it (plural, -ing, -ed) are returned; no match is an empty result with " +
        "the message to say so. Words shorter than 3 " +
        "characters are ignored; a query without a longer word returns the index of all pages, like no query (sorted by " +
        "title). Function words (for, how, the, ...) are ignored when the query has other words. A page whose title or " +
        "slug names a query word ranks above one that only mentions it. Each page lists its matchedTerms; " +
        "unmatchedTerms are the query words no page contains - when one of them is a content word, the message says " +
        "the pages may answer a neighbouring question, not this one. Every result carries answeringConventions: the 'Answering questions' section of the tenant's schema page " +
        "'knowledge-schema' (its newest Verified version while the page is Draft, or a built-in default, see " +
        "answeringConventionsSource). Follow them when you answer: answer " +
        "only from pages and the descriptions of this server's tools, cite each page that supports the answer by its " +
        "slug (only pages opened with knowledge_get), " +
        "and do not invent. " +
        "Every result also carries answeringRules, fixed rules on top of the conventions: cite only pages you opened " +
        "with knowledge_get for this answer, cite a tool of this server whose description you rely on as " +
        "[tool:<name>], and when neither a page nor a tool answers reply with exactly 'No knowledge page answers " +
        "this question.' and cite nothing. " +
        "When the tenant has no Skill pages (the OctoMesh builder knowledge, blueprint System.Ai.Builder, is not " +
        "installed), builderKnowledgeHint says how a tenant administrator installs it. " +
        "Team knowledge (System.Ai 4.30.0): scopeTeam, scopePerson, scopeRepository, scopeSoftwarePart and scopeFeature " +
        "return only pages scoped to that team, person, repository, software part or Feature (all given filters must " +
        "match; combinable with kind and status); a page without a scope is never returned by a scope filter. Each page " +
        "lists its scope, review date and evidence. With a scope filter, unmatchedTerms are the query words no page of " +
        "that scope contains.")]
    public static async Task<KnowledgeSearchResponse> KnowledgeSearch(
        McpServer server,
        [Description("Words to search for (title, summary and section content; words of 3 or more characters). Empty: " +
                     "list all pages.")]
        string? query = null,
        [Description("Only pages of this kind: Concept, Entity, HowTo, Summary, Skill, Schema, Feedback (a rule or preference given to agents), Project (state and decisions of one piece of work), Reference (where something is and how to reach it).")]
        string? kind = null,
        [Description("Only pages with this verification status: Draft, InReview, Verified, Rejected. Without it, " +
                     "Rejected pages are left out.")]
        string? status = null,
        [Description("Maximum number of pages (default 10, max 100).")]
        int limit = 10,
        [Description("Tenant to search. Falls back to URL route.")]
        string? tenantId = null,
        [Description("Only pages scoped to this team, e.g. 'sbs-tss'.")]
        string? scopeTeam = null,
        [Description("Only pages scoped to this person (user name), e.g. a person's working preferences.")]
        string? scopePerson = null,
        [Description("Only pages scoped to this repository, e.g. 'octo-mcp-service'.")]
        string? scopeRepository = null,
        [Description("Only pages scoped to this software part, e.g. 'AI Platform' or 'ai-platform'.")]
        string? scopeSoftwarePart = null,
        [Description("Only pages scoped to this Feature: AB#<id> or the id.")]
        string? scopeFeature = null)
    {
        if (limit is < 1 or > 100)
        {
            return new KnowledgeSearchResponse { ErrorMessage = "limit must be between 1 and 100." };
        }

        var scopeFilter = ParseScopeFilter(scopeTeam, scopePerson, scopeRepository, scopeSoftwarePart, scopeFeature,
            out var scopeError);
        if (scopeError != null)
        {
            return new KnowledgeSearchResponse { ErrorMessage = scopeError };
        }

        int? kindFilter = null, statusFilter = null;
        if (kind != null && (kindFilter = KnowledgePages.ParseEnum(kind, KnowledgePages.KindNames)) == null)
        {
            return new KnowledgeSearchResponse { ErrorMessage = $"Unknown kind '{kind}'." };
        }

        if (status != null && (statusFilter = KnowledgePages.ParseEnum(status, KnowledgePages.StatusNames)) == null)
        {
            return new KnowledgeSearchResponse { ErrorMessage = $"Unknown status '{status}'." };
        }

        var ctx = await OpenAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new KnowledgeSearchResponse { ErrorMessage = ctx.Error };
        }

        if (!scopeFilter.IsEmpty && !ctx.SupportsTeamScope)
        {
            return new KnowledgeSearchResponse
            {
                TenantId = ctx.TenantId,
                ErrorMessage = KnowledgeTeamScope.UnsupportedMessage
            };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            // AB#8566: a query searches only when it has a word of 3+ characters; otherwise it is the index (no query).
            var terms = Terms(query);
            var isSearch = terms.Length > 0;
            // AB#11101: a scope filter goes into the page query, so the candidate cap counts only pages of the scope; the
            // pages read are checked again, so a page outside the scope never passes.
            var candidates = await KnowledgePages.ListPagesAsync(ctx.Repo, session, isSearch ? query : null,
                MaxSearchCandidates, scopeFilter.IsEmpty ? null : scopeFilter);
            var contents = candidates
                .Where(p => scopeFilter.IsEmpty || scopeFilter.Matches(KnowledgeTeamScope.Read(p)))
                .Select(p => (Page: p, Content: KnowledgePages.ReadContent(p)))
                .ToList();
            // AB#9088: without a status filter, Rejected pages are left out - a person turned them down, yet on kb-test2
            // three rejected file-back Drafts still ranked first. status=Rejected lists them; knowledge_get still serves
            // them by slug.
            var searchable = contents
                .Where(x => statusFilter == KnowledgePages.StatusRejected ||
                            x.Content.Status != KnowledgePages.StatusRejected)
                .Select(x => (x.Page, x.Content, Match: Match(x.Content, x.Page.RtWellKnownName, terms)))
                .ToList();
            var matches = searchable
                .Where(x => kindFilter == null || x.Content.Kind == kindFilter)
                .Where(x => statusFilter == null || x.Content.Status == statusFilter)
                .Select(x =>
                {
                    var summary = KnowledgePages.Summarize(ctx.TenantId!, x.Page, x.Match.Score);
                    summary.MatchedTerms = isSearch ? x.Match.MatchedTerms.ToList() : null;
                    return summary;
                })
                // A page without any query word or its English stem (score 0) does not match, whatever the text index
                // preselected.
                .Where(p => !isSearch || p.Score > 0)
                .OrderByDescending(p => p.Score).ThenBy(p => p.Title, StringComparer.OrdinalIgnoreCase)
                .ToList();
            // AB#9165: the query words no searchable page contains - of any kind and status (Rejected only when asked
            // for), also beyond the limit; they say what the knowledge base lacks, not what a filter left out.
            var unmatchedTerms = isSearch
                ? terms.Where(t => !searchable.Any(x => x.Match.MatchedTerms.Contains(t))).ToList()
                : null;
            var hintTerms = unmatchedTerms == null
                ? []
                : HintTerms(unmatchedTerms, searchable.SelectMany(x => PageWords(x.Content, x.Page.RtWellKnownName)));
            var foundByProbe = await ProbeHintTermsAsync(ctx.Repo, session, hintTerms, statusFilter, scopeFilter);
            unmatchedTerms?.RemoveAll(foundByProbe.Contains);
            hintTerms = hintTerms.Take(MaxHintProbes).Where(t => !foundByProbe.Contains(t)).ToList();
            var pages = matches.Take(limit).ToList();

            var ignoredQuery = !isSearch && !string.IsNullOrWhiteSpace(query);
            // AB#9087: without a Skill page the tenant lacks the builder knowledge (System.Ai.Builder); say how to get it.
            var hasSkillPages = await HasSkillPagesAsync(ctx.Repo, session, contents.Select(x => x.Content));
            // AB#8712: the answering conventions with every result, read with the caller's own session.
            var conventions = await KnowledgeConventions.ReadAsync(ctx.Repo, session, ctx.TenantId!,
                server.Services?.GetService<KnowledgeConventionsCache>());
            return new KnowledgeSearchResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Pages = pages,
                AnsweringConventions = conventions.Text,
                AnsweringConventionsSource = conventions.Source,
                AnsweringRules = KnowledgeConventions.AnsweringRules,
                BuilderKnowledgeHint = hasSkillPages ? null : KnowledgeFirst.BuilderKnowledgeHint,
                UnmatchedTerms = unmatchedTerms,
                Message = pages.Count == 0
                    ? "No knowledge page matches. If neither a page you opened for this answer nor one of this server's " +
                      "tools supports any part of the question and a search with other words (or without a filter) finds " +
                      "no page either, reply with exactly the sentence `" + KnowledgeConventions.NoAnswerSentence +
                      "`, cite nothing and do not answer from general knowledge. A part that opened pages or tools " +
                      "support stays answered."
                    : ignoredQuery
                        ? $"The query has no word of 3 or more characters, so this is the index of all pages, not a match: {pages.Count} page(s)."
                        : hintTerms.Count >= NoAnswerHintMinUnmatchedTerms
                            ? NoAnswerHint(pages.Count, hintTerms)
                            : $"{pages.Count} page(s)."
            };
        }
        catch (Exception ex)
        {
            return new KnowledgeSearchResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>AB#11101: the scope filters of knowledge_search, normalised like the values knowledge_upsert_page stores.</summary>
    internal static KnowledgeScopeFilter ParseScopeFilter(string? scopeTeam, string? scopePerson, string? scopeRepository,
        string? scopeSoftwarePart, string? scopeFeature, out string? error)
    {
        static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

        var team = KnowledgeTeamScope.Key(Blank(scopeTeam), "scopeTeam", out error);
        string? person = null, repository = null, softwarePart = null, feature = null;
        if (error == null)
        {
            person = KnowledgeTeamScope.Person(Blank(scopePerson), out error);
        }

        if (error == null)
        {
            repository = KnowledgeTeamScope.Repository(Blank(scopeRepository), "scopeRepository", out error);
        }

        if (error == null)
        {
            softwarePart = KnowledgeTeamScope.Key(Blank(scopeSoftwarePart), "scopeSoftwarePart", out error);
        }

        if (error == null)
        {
            feature = KnowledgeTeamScope.WorkItem(Blank(scopeFeature), "scopeFeature", out error);
        }

        return new KnowledgeScopeFilter(team, person, repository, softwarePart, feature);
    }

    /// <summary>
    ///     AB#9165: the hint words a page contains outside the preselected candidates: each of the first
    ///     <see cref="MaxHintProbes" /> words is searched on its own (<see cref="HintProbeCandidates" /> pages); a searchable
    ///     page (Rejected only when asked for) that contains it marks it found. Words beyond the first five are not
    ///     searched and give no hint (absence not confirmed). Limit: when all pages a probe reads are Rejected, the word
    ///     counts as absent. AB#11101: a probe searches only the pages of the scope filter (in the query and checked again
    ///     on the pages read), like the search itself, so a page outside the scope never marks a word found.
    /// </summary>
    private static async Task<HashSet<string>> ProbeHintTermsAsync(ITenantRepository repository, IOctoSession session,
        List<string> hintTerms, int? statusFilter, KnowledgeScopeFilter scopeFilter)
    {
        var found = new HashSet<string>(StringComparer.Ordinal);
        foreach (var term in hintTerms.Take(MaxHintProbes))
        {
            IReadOnlyList<RtEntity> pages;
            try
            {
                pages = await KnowledgePages.ListPagesAsync(repository, session, term, HintProbeCandidates,
                    scopeFilter.IsEmpty ? null : scopeFilter);
            }
            catch (Exception)
            {
                // Absence not confirmed: treat the word as found (no hint), and the search does not fail because of it.
                found.Add(term);
                continue;
            }

            if (pages
                .Where(p => scopeFilter.IsEmpty || scopeFilter.Matches(KnowledgeTeamScope.Read(p)))
                .Select(p => (Page: p, Content: KnowledgePages.ReadContent(p)))
                .Where(x => statusFilter == KnowledgePages.StatusRejected ||
                            x.Content.Status != KnowledgePages.StatusRejected)
                .Any(x => Match(x.Content, x.Page.RtWellKnownName, [term]).MatchedTerms.Count > 0))
            {
                found.Add(term);
            }
        }

        return found;
    }

    /// <summary>
    ///     True when the tenant has a Skill page the caller can read (AB#9087). The pages already read decide when one of
    ///     them is a Skill page; otherwise one query for a single page of kind Skill (field filter, no text search, the
    ///     caller's session) decides - independent of how many other pages the tenant has. Never fails the search: a
    ///     failed probe counts as "has Skill pages" (no hint), since a wrong install hint is worse than a missing one.
    /// </summary>
    private static async Task<bool> HasSkillPagesAsync(ITenantRepository repository, IOctoSession session,
        IEnumerable<KnowledgeContent> read)
    {
        if (read.Any(c => c.Kind == KnowledgeFirst.SkillKind))
        {
            return true;
        }

        try
        {
            var options = RtEntityQueryOptions.Create();
            options.Field("Kind", FieldFilterOperator.Equals, KnowledgeFirst.SkillKind);
            var probe = await repository.GetRtEntitiesByTypeAsync(session, KnowledgePages.PageTypeId, options, 0, 1);
            return probe.Items.Any();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return true;
        }
    }

    /// <summary>Default most characters of markdown <c>knowledge_get</c> returns (about 3,000 tokens).</summary>
    internal const int DefaultMaxPageLength = 12000;

    /// <summary>Lower bound of the <c>maxLength</c> of <c>knowledge_get</c>.</summary>
    internal const int MinPageLength = 1000;

    /// <summary>Upper bound of the <c>maxLength</c> of <c>knowledge_get</c>.</summary>
    internal const int MaxPageLength = 50000;

    /// <summary>Reads a knowledge page (or one of its versions) with its markdown, links and sources.</summary>
    [McpServerTool(Name = "knowledge_get")]
    [Description(
        "Read a knowledge page by slug: the page rendered as markdown plus its sections, citations, flagged claims, the " +
        "slugs it links to and the source artifacts it was generated from. Pass version to read an older version. The " +
        "markdown is at most maxLength characters (default 12000, at most 50000); a longer page is cut, Truncated is true, " +
        "TotalLength has its full length and the sections carry their headings only - read one of them in full with " +
        "section (its heading). Each read is recorded for the page's 'Used by' list (page, caller, and the session id, " +
        "agent type and run target the client sends in the X-Octo-Agent-* headers; only the caller sees its own reads).")]
    public static async Task<KnowledgePageResponse> KnowledgeGet(
        McpServer server,
        [Description("Slug of the page, e.g. 'knowledge-schema'.")] string slug,
        [Description("Version to read; omit for the current version.")] int? version = null,
        [Description("Tenant to read from. Falls back to URL route.")] string? tenantId = null,
        [Description("When a version number is used by a tenant version and a later Blueprint version, read the tenant " +
                     "version instead of the Blueprint one (default false).")]
        bool tenantVersion = false,
        [Description("Heading of one section to read instead of the whole page (case-insensitive).")]
        string? section = null,
        [Description("Most characters of markdown to return (default 12000, 1000 to 50000).")]
        int? maxLength = null,
        [Description("Read the newest Verified version instead of the current one: the current version when it is " +
                     "Verified, else the newest version a person verified (none when a newer version was Rejected or " +
                     "the current one is Rejected). Not found when there is none. Not with version.")]
        bool verified = false)
    {
        if (!KnowledgePages.IsValidSlug(slug))
        {
            return new KnowledgePageResponse { ErrorMessage = $"Invalid slug '{slug}'.", ErrorCode = "InvalidArgument" };
        }

        if (verified && version != null)
        {
            return new KnowledgePageResponse
            {
                ErrorMessage = "Pass either version or verified, not both.", ErrorCode = "InvalidArgument"
            };
        }

        var ctx = await OpenAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new KnowledgePageResponse { ErrorMessage = ctx.Error };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            var page = await KnowledgePages.FindBySlugAsync(ctx.Repo, session, KnowledgePages.PageType, slug);
            if (page == null)
            {
                return NotFound<KnowledgePageResponse>(ctx.TenantId!, $"Knowledge page '{slug}' not found.");
            }

            var shownVersion = version ?? KnowledgePages.CurrentVersion(page);
            var source = page;
            if (version != null)
            {
                // AB#9103: an explicit version is always resolved by number, also when it equals CurrentVersion - a
                // tenant version and a later Blueprint version can share it. Only a current version without a version
                // entity (pages written before versioning) falls back to the page itself.
                source = await KnowledgePages.FindVersionAsync(ctx.Repo, session, slug, version.Value, tenantVersion);
                if (source == null && version == KnowledgePages.CurrentVersion(page))
                {
                    source = page;
                }

                if (source == null)
                {
                    return NotFound<KnowledgePageResponse>(ctx.TenantId!, $"Version {version} of '{slug}' not found.");
                }
            }

            var content = KnowledgePages.ReadContent(source);
            if (verified && content.Status != KnowledgePages.StatusVerified)
            {
                // AB#10910: only text a person verified (the agent memory index enters a session's start context).
                var newest = content.Status == KnowledgePages.StatusRejected
                    ? null
                    : await KnowledgeConventions.NewestVerifiedVersionAsync(ctx.Repo, session, slug, shownVersion);
                if (newest == null)
                {
                    return NotFound<KnowledgePageResponse>(ctx.TenantId!,
                        $"Page '{slug}' has no Verified version.");
                }

                (content, shownVersion) = newest.Value;
            }

            var linkTargets = await KnowledgePages.OutboundTargetsAsync(ctx.Repo, session, page.RtId,
                KnowledgePages.LinksToRole);
            var linkedSlugs = new List<string>();
            foreach (var target in linkTargets)
            {
                var linked = await ctx.Repo.GetRtEntityByRtIdAsync(session,
                    new RtEntityId(KnowledgePages.PageTypeId, target));
                if (linked?.RtWellKnownName != null)
                {
                    linkedSlugs.Add(linked.RtWellKnownName);
                }
            }

            var sources = await KnowledgePages.OutboundTargetsAsync(ctx.Repo, session, page.RtId,
                KnowledgePages.GeneratedFromRole);

            var sections = content.Sections.ToList();
            string markdown;
            if (section != null)
            {
                var chosen = sections.FirstOrDefault(x =>
                    string.Equals(x.Heading.Trim(), section.Trim(), StringComparison.OrdinalIgnoreCase));
                if (chosen == null)
                {
                    return new KnowledgePageResponse
                    {
                        TenantId = ctx.TenantId, ErrorCode = "NotFound",
                        ErrorMessage = $"Page '{slug}' has no section '{section}'. Its sections: " +
                                       string.Join(", ", sections.OrderBy(x => x.SortOrder).Select(x => $"'{x.Heading}'"))
                    };
                }

                sections = [chosen];
                markdown = $"## {chosen.Heading}\n\n{chosen.SectionContent}\n";
            }
            else
            {
                markdown = KnowledgePages.Render(content, slug, shownVersion);
            }

            var limit = Math.Clamp(maxLength ?? DefaultMaxPageLength, MinPageLength, MaxPageLength);
            var truncated = markdown.Length > limit;
            if (truncated)
            {
                // The sections would repeat the cut text: headings only, a section is read in full by its heading.
                sections = sections.Select(x => new KnowledgeSectionDto { Heading = x.Heading, SortOrder = x.SortOrder })
                    .ToList();
            }

            await RecordReadAsync(server, ctx, page, KnowledgeReadSource.Get, shownVersion);
            return new KnowledgePageResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Page = KnowledgePages.Summarize(ctx.TenantId!, page),
                Version = shownVersion,
                VersionStatus = KnowledgePages.Name(KnowledgePages.StatusNames, content.Status),
                Markdown = truncated
                    ? markdown[..limit] + $"\n\n… (cut at {limit} of {markdown.Length} characters; " +
                      (section == null
                          ? "read a section in full with the parameter section)"
                          : $"raise maxLength, at most {MaxPageLength}, to read more of this section)")
                    : markdown,
                Truncated = truncated,
                TotalLength = markdown.Length,
                Sections = sections,
                Citations = content.Citations.ToList(),
                HallucinationFlags = content.HallucinationFlags.ToList(),
                LinksTo = linkedSlugs.Order().ToList(),
                GeneratedFrom = sources.Select(s => s.ToString()).ToList()
            };
        }
        catch (Exception ex)
        {
            return new KnowledgePageResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Creates or updates a knowledge page; every write is a new version.</summary>
    [McpServerTool(Name = "knowledge_upsert_page")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Create or update a knowledge page. Takes the generation JSON of the knowledge prompts unchanged: title, sections " +
        "[{heading, sectionContent, sortOrder}], citations [{sectionRef, sourceQuote, sourceAnchor, sourceRtId}] and " +
        "optional hallucinationFlags [{claim, reason}]. Every write is a new version (the page keeps its history); the page " +
        "becomes Draft again until a person verifies it. Cited SourceArtifacts are linked with GeneratedFrom. Content that " +
        "looks like a credential or a secret value of the tenant is refused with ContentRejected. Pass expectedVersion " +
        "(the version you read) to refuse the write when someone changed the page in between. On an update, title and " +
        "sections are replaced; an omitted kind, summary, citations or hallucinationFlags keeps the current value, an " +
        "explicit empty value (\"\" or []) clears it. origin applies to new pages only; linksTo and sourceRtIds only add " +
        "links (knowledge_link removes one); changeNote and the run metadata belong to the new version only. Run metadata " +
        "(all optional): promptName, promptVersion, modelId, inputTokens, outputTokens, cost (USD), reviewerRounds, " +
        "latencySeconds and runRef (the pipeline execution id); an omitted value is not stored, a negative number is " +
        "refused. Team knowledge (System.Ai 4.30.0): a team recipe is a HowTo page, a team lesson a Feedback page, a " +
        "person's working preference a Feedback page with scopePerson. scopeTeam, scopePerson, scopeRepositories, " +
        "scopeSoftwarePart and scopeFeature scope the page (keys and names are stored lower-case, 'AI Platform' as " +
        "'ai-platform', features and work items as AB#<id>); a scoped page needs evidence (evidenceCommits or " +
        "evidenceWorkItems) and is refused without it; a scoped page without reviewBy (YYYY-MM-DD, from today on) gets " +
        "today + 90 days. Omitted on update: kept; \"\" or [] clears it. The scope only selects where a page is found; " +
        "every page stays readable by the whole tenant, so a person-scoped page holds only non-sensitive working " +
        "preferences.")]
    public static async Task<KnowledgeWriteResponse> KnowledgeUpsertPage(
        McpServer server,
        [Description("Slug of the page: lower-case words joined by hyphens, e.g. 'rollout-seed-change'.")] string slug,
        [Description("Title of the page.")] string title,
        [Description("Sections in order: heading, sectionContent (markdown), sortOrder.")]
        List<KnowledgeSectionDto> sections,
        [Description("Quote-level citations: sectionRef, sourceQuote, sourceAnchor, sourceRtId. Omitted on update: " +
                     "kept; [] clears them.")]
        List<KnowledgeCitationDto>? citations = null,
        [Description("Claims the verification pass could not ground: claim, reason. Omitted on update: kept; [] " +
                     "clears them.")]
        List<KnowledgeHallucinationFlagDto>? hallucinationFlags = null,
        [Description("One or two sentences that say what the page is about (shown in search and the index). Omitted " +
                     "on update: kept; \"\" clears it.")]
        string? summary = null,
        [Description("Kind: Concept (default), Entity, HowTo, Summary, Skill, Schema, Feedback (a rule or preference given to agents), Project (state and decisions of one piece of work), Reference (where something is and how to reach it). Unchanged on update when omitted.")]
        string? kind = null,
        [Description("Origin of a new page: Manual (default), Query (an answer filed back on the user's confirmation), Ingest.")]
        string? origin = null,
        [Description("Further SourceArtifact rtIds to link with GeneratedFrom (cited sourceRtIds are linked anyway).")]
        List<string>? sourceRtIds = null,
        [Description("Slugs of pages this page links to (LinksTo), e.g. the pages an answer cites.")]
        List<string>? linksTo = null,
        [Description("Why this version is written, e.g. 'filed back from a question'.")] string? changeNote = null,
        [Description("The current version you read; the write is refused when the page has moved on.")]
        int? expectedVersion = null,
        [Description("Name of the prompt template that generated the content (run metadata).")] string? promptName = null,
        [Description("Version of that prompt template.")] int? promptVersion = null,
        [Description("Model id that generated the content.")] string? modelId = null,
        [Description("Input (prompt) tokens of the generation run, 0 or more; stored as PromptTokens.")]
        int? inputTokens = null,
        [Description("Output (completion) tokens of the generation run, 0 or more; stored as CompletionTokens.")]
        int? outputTokens = null,
        [Description("Cost of the generation run in USD, 0 or more; stored as CostUsd.")] double? cost = null,
        [Description("Number of reviewer (self-correction) rounds of the run, 0 or more; stored as ReviewerIterations.")]
        int? reviewerRounds = null,
        [Description("End-to-end generation latency of the run in seconds, 0 or more; stored as LatencySeconds.")]
        double? latencySeconds = null,
        [Description("Reference of the run that wrote this version: the pipeline execution id (up to " +
                     "200 characters).")]
        string? runRef = null,
        [Description("Tenant to write to. Falls back to URL route.")] string? tenantId = null,
        [Description("Team the page applies to, e.g. 'sbs-tss' (stored as a lower-case key). Omitted on update: kept; \"\" clears it.")]
        string? scopeTeam = null,
        [Description("Person the page applies to (user name), for a non-sensitive working preference that person wrote " +
                     "on purpose. Omitted on update: kept; \"\" clears it.")]
        string? scopePerson = null,
        [Description("Repositories the page applies to, e.g. ['octo-mcp-service'] (at most 20). Omitted on update: " +
                     "kept; [] clears them.")]
        List<string>? scopeRepositories = null,
        [Description("Software part the page applies to, e.g. 'AI Platform' (stored as 'ai-platform'). Omitted on " +
                     "update: kept; \"\" clears it.")]
        string? scopeSoftwarePart = null,
        [Description("Feature the page applies to: AB#<id> or the id. Omitted on update: kept; \"\" clears it.")]
        string? scopeFeature = null,
        [Description("Review date YYYY-MM-DD (from today, at most three years ahead). A scoped page without one gets " +
                     "today + 90 days. Omitted on update: kept; \"\" clears it, refused on a page that keeps a scope.")]
        string? reviewBy = null,
        [Description("Evidence: commit SHAs (7-40 hex characters, at most 20) that show the page is true. Omitted on " +
                     "update: kept; [] clears them.")]
        List<string>? evidenceCommits = null,
        [Description("Evidence: work items (AB#<id>, at most 20) that show the page is true. Omitted on update: kept; " +
                     "[] clears them.")]
        List<string>? evidenceWorkItems = null,
        CancellationToken cancellationToken = default)
    {
        if (!KnowledgePages.IsValidSlug(slug))
        {
            return Invalid($"Invalid slug '{slug}': lower-case letters, digits, '-', '.', '_' (2-120 characters).");
        }

        var teamInput = ParseTeamInput(scopeTeam, scopePerson, scopeRepositories, scopeSoftwarePart, scopeFeature,
            reviewBy, evidenceCommits, evidenceWorkItems, DateTime.UtcNow, out var teamError);
        if (teamError != null)
        {
            return Invalid(teamError);
        }

        var runDataError = ValidateRunData(inputTokens, outputTokens, cost, reviewerRounds, runRef, latencySeconds);
        if (runDataError != null)
        {
            return Invalid(runDataError);
        }

        if (string.IsNullOrWhiteSpace(title))
        {
            return Invalid("title is required.");
        }

        if (sections == null || sections.Count == 0 || sections.Any(s => string.IsNullOrWhiteSpace(s.Heading)))
        {
            return Invalid("sections must hold at least one section, each with a heading.");
        }

        int? kindValue = null;
        if (kind != null && (kindValue = KnowledgePages.ParseEnum(kind, KnowledgePages.KindNames)) == null)
        {
            return Invalid($"Unknown kind '{kind}'.");
        }

        var originValue = origin == null ? 2 : KnowledgePages.ParseEnum(origin, KnowledgePages.OriginNames);
        if (originValue == null || originValue == 3)
        {
            return Invalid($"Origin '{origin}' is not allowed: use Manual, Query or Ingest (Blueprint pages come from blueprints).");
        }

        var ctx = await OpenAsync(server, tenantId, write: true);
        if (ctx.Error != null)
        {
            return new KnowledgeWriteResponse { ErrorMessage = ctx.Error };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            var existing = await KnowledgePages.FindBySlugAsync(ctx.Repo, session, KnowledgePages.PageType, slug);
            var conflict = CheckVersion(existing, expectedVersion, ctx.TenantId!);
            if (conflict != null)
            {
                return conflict;
            }

            // AB#8567: an omitted optional content parameter (null) keeps the current value on update; an explicit
            // empty value ("" or []) clears it. Title and sections are required and always replace.
            var current = existing == null ? null : KnowledgePages.ReadContent(existing);
            var content = new KnowledgeContent(title.Trim(),
                kindValue ?? current?.Kind ?? 0,
                summary ?? current?.Summary,
                sections.OrderBy(s => s.SortOrder).ToList(),
                citations ?? current?.Citations ?? [],
                hallucinationFlags ?? current?.HallucinationFlags ?? [],
                KnowledgePages.StatusDraft);

            // AB#11101: the team knowledge of the write - the page's current one with the given values over it.
            KnowledgeTeamMeta? team = null;
            if (!teamInput.IsEmpty && !ctx.SupportsTeamScope)
            {
                return Invalid(KnowledgeTeamScope.UnsupportedMessage);
            }

            if (ctx.SupportsTeamScope)
            {
                var currentTeam = existing == null ? KnowledgeTeamMeta.Empty : KnowledgeTeamScope.Read(existing);
                var merged = teamInput.MergeInto(currentTeam);
                // AB#11105: a write that removes the scope also removes the review date (an unscoped page is no team
                // page), unless the write gives a review date itself - an explicit date on an unscoped page is kept
                // and the lint then reports it as stale once it passes.
                if (currentTeam.HasScope && !merged.HasScope && teamInput.ReviewBy == null)
                {
                    merged = merged with { ReviewBy = null };
                }

                // AB#11105: reviewBy "" clears the date of a page that ends up unscoped; a scoped page keeps needing one.
                if (teamInput.ClearReviewBy && merged.HasScope)
                {
                    return Invalid(ReviewByRequiredMessage);
                }

                if (merged.HasScope && !merged.HasEvidence)
                {
                    return Invalid("evidence is missing: a page with a scope needs evidenceCommits (commit SHAs) or " +
                                   "evidenceWorkItems (AB#<id>) that show it is true.");
                }

                if (merged.HasScope && merged.ReviewBy == null)
                {
                    merged = merged with
                    {
                        ReviewBy = DateTime.UtcNow.Date.AddDays(KnowledgeTeamScope.DefaultReviewDays)
                    };
                }

                team = merged.IsEmpty && currentTeam.IsEmpty ? null : merged;
            }

            // AB#11101: the guard reads the scope, review date and evidence as the caller gave them, before the
            // normalisation lower-cases them, so a secret is found in its original spelling.
            var refusal = await GuardAsync(server, ctx, session, content, slug, "knowledge_upsert_page", cancellationToken,
                [
                    new ContentGuardField("changeNote", changeNote), new ContentGuardField("promptName", promptName),
                    new ContentGuardField("modelId", modelId), new ContentGuardField("runRef", runRef),
                    ..ScopeGuardFields(scopeTeam, scopePerson, scopeRepositories, scopeSoftwarePart, scopeFeature,
                        reviewBy, evidenceCommits, evidenceWorkItems)
                ]);
            if (refusal != null)
            {
                return refusal;
            }

            var write = KnowledgePages.BuildWrite(existing, slug, content, originValue.Value, ctx.Author!,
                changeNote ?? (existing == null ? "created" : "updated"), null,
                new KnowledgeRunMetadata(promptName, promptVersion, modelId, runRef, inputTokens, outputTokens, cost,
                    reviewerRounds, latencySeconds), DateTime.UtcNow,
                await KnowledgePlatformUpdates.HighestVersionAsync(ctx.Repo, session, slug), ctx.RecordsBase, team);

            var associations = new List<AssociationUpdateInfo> { KnowledgePages.VersionOf(write.Version, write.Page) };
            var response = new KnowledgeWriteResponse();
            await AddSourceLinksAsync(ctx.Repo, session, write.Page, existing,
                content.Citations.Select(c => c.SourceRtId).Concat(sourceRtIds ?? []), associations, response);
            var missingLinks = await AddPageLinksAsync(ctx.Repo, session, write.Page, existing, linksTo ?? [],
                associations);
            if (missingLinks.Count > 0)
            {
                return Invalid($"Linked page(s) not found: {string.Join(", ", missingLinks)}.");
            }

            var failure = await ApplyAsync(ctx.Repo, session, ctx.TenantId!, write.Updates, associations, slug, existing);
            if (failure != null)
            {
                return failure;
            }

            response.IsSuccess = true;
            response.TenantId = ctx.TenantId;
            response.Created = existing == null;
            response.Page = KnowledgePages.Summarize(ctx.TenantId!, write.Page);
            response.Message = $"{(existing == null ? "Created" : "Updated")} '{slug}' as version {write.VersionNumber} (Draft).";
            return response;
        }
        catch (Exception ex)
        {
            return new KnowledgeWriteResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Links (or unlinks) two knowledge pages.</summary>
    [McpServerTool(Name = "knowledge_link")]
    [Description(
        "Link a knowledge page to another one (LinksTo), e.g. a page to the pages it mentions. remove=true removes the " +
        "link. Links are not page content and create no version.")]
    public static async Task<KnowledgeWriteResponse> KnowledgeLink(
        McpServer server,
        [Description("Slug of the page the link starts at.")] string fromSlug,
        [Description("Slug of the linked page.")] string toSlug,
        [Description("true removes the link.")] bool remove = false,
        [Description("Tenant to write to. Falls back to URL route.")] string? tenantId = null)
    {
        if (!KnowledgePages.IsValidSlug(fromSlug) || !KnowledgePages.IsValidSlug(toSlug) || fromSlug == toSlug)
        {
            return Invalid("fromSlug and toSlug must be two different valid slugs.");
        }

        var ctx = await OpenAsync(server, tenantId, write: true);
        if (ctx.Error != null)
        {
            return new KnowledgeWriteResponse { ErrorMessage = ctx.Error };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            var from = await KnowledgePages.FindBySlugAsync(ctx.Repo, session, KnowledgePages.PageType, fromSlug);
            var to = await KnowledgePages.FindBySlugAsync(ctx.Repo, session, KnowledgePages.PageType, toSlug);
            if (from == null || to == null)
            {
                return NotFound<KnowledgeWriteResponse>(ctx.TenantId!,
                    $"Knowledge page '{(from == null ? fromSlug : toSlug)}' not found.");
            }

            var existing = await KnowledgePages.OutboundTargetsAsync(ctx.Repo, session, from.RtId,
                KnowledgePages.LinksToRole);
            var linked = existing.Contains(to.RtId);
            if (linked != remove)
            {
                return new KnowledgeWriteResponse
                {
                    IsSuccess = true,
                    TenantId = ctx.TenantId,
                    Page = KnowledgePages.Summarize(ctx.TenantId!, from),
                    Message = remove ? $"'{fromSlug}' does not link to '{toSlug}'." : $"'{fromSlug}' already links to '{toSlug}'."
                };
            }

            var origin = new RtEntityId(KnowledgePages.PageTypeId, from.RtId);
            var target = new RtEntityId(KnowledgePages.PageTypeId, to.RtId);
            var role = new RtCkId<CkAssociationRoleId>(KnowledgePages.LinksToRole);
            var failure = await ApplyAsync(ctx.Repo, session, ctx.TenantId!, [],
                [remove ? AssociationUpdateInfo.CreateDelete(origin, target, role) : AssociationUpdateInfo.CreateInsert(origin, target, role)]);
            return failure ?? new KnowledgeWriteResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Page = KnowledgePages.Summarize(ctx.TenantId!, from),
                Message = remove ? $"Removed link '{fromSlug}' -> '{toSlug}'." : $"Linked '{fromSlug}' -> '{toSlug}'."
            };
        }
        catch (Exception ex)
        {
            return new KnowledgeWriteResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Makes an older version current again by writing it as a new version.</summary>
    [McpServerTool(Name = "knowledge_restore_version")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Restore an older version of a knowledge page: its content becomes current as a new version (nothing is deleted, " +
        "the history stays complete). The restored page is Draft until a person verifies it.")]
    public static async Task<KnowledgeWriteResponse> KnowledgeRestoreVersion(
        McpServer server,
        [Description("Slug of the page.")] string slug,
        [Description("The version to restore.")] int version,
        [Description("The current version you read; the restore is refused when the page has moved on.")]
        int? expectedVersion = null,
        [Description("Tenant to write to. Falls back to URL route.")] string? tenantId = null,
        [Description("When the version number is used by a tenant version and a later Blueprint version, restore the " +
                     "tenant version instead of the Blueprint one (default false: the Blueprint version a " +
                     "PlatformUpdateAvailable finding names).")]
        bool tenantVersion = false,
        CancellationToken cancellationToken = default)
    {
        if (!KnowledgePages.IsValidSlug(slug) || version < 1)
        {
            return Invalid("A valid slug and a version of at least 1 are required.");
        }

        var ctx = await OpenAsync(server, tenantId, write: true);
        if (ctx.Error != null)
        {
            return new KnowledgeWriteResponse { ErrorMessage = ctx.Error };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            var page = await KnowledgePages.FindBySlugAsync(ctx.Repo, session, KnowledgePages.PageType, slug);
            if (page == null)
            {
                return NotFound<KnowledgeWriteResponse>(ctx.TenantId!, $"Knowledge page '{slug}' not found.");
            }

            var conflict = CheckVersion(page, expectedVersion, ctx.TenantId!);
            if (conflict != null)
            {
                return conflict;
            }

            var old = await KnowledgePages.FindVersionAsync(ctx.Repo, session, slug, version, tenantVersion);
            if (old == null)
            {
                return NotFound<KnowledgeWriteResponse>(ctx.TenantId!, $"Version {version} of '{slug}' not found.");
            }

            var content = KnowledgePages.ReadContent(old) with { Status = KnowledgePages.StatusDraft };
            var refusal = await GuardAsync(server, ctx, session, content, slug, "knowledge_restore_version",
                cancellationToken);
            if (refusal != null)
            {
                return refusal;
            }

            var write = KnowledgePages.BuildWrite(page, slug, content, 0, ctx.Author!, $"restore of version {version}",
                version, null, DateTime.UtcNow, await KnowledgePlatformUpdates.HighestVersionAsync(ctx.Repo, session, slug),
                ctx.RecordsBase, KeptTeam(ctx, page));
            var failure = await ApplyAsync(ctx.Repo, session, ctx.TenantId!, write.Updates,
                [KnowledgePages.VersionOf(write.Version, write.Page)], slug, page);
            return failure ?? new KnowledgeWriteResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Page = KnowledgePages.Summarize(ctx.TenantId!, write.Page),
                Message = $"Restored version {version} of '{slug}' as version {write.VersionNumber} (Draft)."
            };
        }
        catch (Exception ex)
        {
            return new KnowledgeWriteResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>The octo-cli command a person uses to set a status outside MCP (named in descriptions and refusals).</summary>
    // AB#10849: octo-cli works on the tenant of its context (no -tid) and the AI service curator endpoint needs the role
    // KnowledgeCurator; a generic GraphQL write of a page is refused since System.Ai 4.23.0.
    internal const string HumanStatusCommand =
        "octo-cli -c SetKnowledgePageStatus -s <slug> -st Verified in an octo-cli context of tenant <tenant>, as a KnowledgeCurator";

    /// <summary>
    ///     AB#8580: the octo-cli command of the Verified refusal with the page and the tenant of the call filled in, so a
    ///     person following it verifies the page in the right tenant and not in whatever tenant octo-cli is set to.
    ///     The tenant is resolved like the tool resolves it (parameter, then URL route) without opening it; when it
    ///     cannot be resolved, or is not a plain tenant id (ASCII letters, digits, '-', '_'), the placeholder stays, so
    ///     no caller-supplied text ends up in a command a person copies into a shell.
    /// </summary>
    internal static string HumanStatusCommandFor(McpServer server, string slug, string? tenantId)
    {
        string? tenant;
        try
        {
            tenant = server.Services?.GetService<ITenantResolutionService>()?.ResolveTenantId(tenantId);
        }
        catch (Exception)
        {
            tenant = null;
        }

        return HumanStatusCommand.Replace("<slug>", slug, StringComparison.Ordinal)
            .Replace("<tenant>", IsPlainTenantId(tenant) ? tenant : "<tenant>", StringComparison.Ordinal);

        static bool IsPlainTenantId([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] string? value) =>
            !string.IsNullOrEmpty(value) && value.Length <= 64 &&
            value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
    }

    /// <summary>
    ///     Moves a page through the review states Draft, InReview and Rejected. Verified is never set over MCP (decision
    ///     G2a, AB#8565): MCP callers are always AI clients, also with a user's token; a person sets Verified outside MCP.
    /// </summary>
    [McpServerTool(Name = "knowledge_set_status")]
    [McpRisk(McpRiskLevel.Medium)]
    [Description(
        "Set the verification status of a knowledge page: Draft, InReview or Rejected. Verified is never set over MCP, " +
        "for any caller (error VerifiedNotAllowedOverMcp): a person verifies a page outside MCP with octo-cli " +
        "(SetKnowledgePageStatus -s <slug> -st Verified, in a context of the tenant, role KnowledgeCurator) or in Studio. Each change is a new version with the same content. " +
        "Pages are not deleted over MCP: set an unwanted page to Rejected.")]
    public static async Task<KnowledgeWriteResponse> KnowledgeSetStatus(
        McpServer server,
        [Description("Slug of the page.")] string slug,
        [Description("Draft, InReview or Rejected. Verified is refused over MCP; a person sets it with octo-cli " +
                     "SetKnowledgePageStatus (role KnowledgeCurator).")]
        string status,
        [Description("Why, e.g. 'checked against the runbook'.")] string? changeNote = null,
        [Description("Tenant to write to. Falls back to URL route.")] string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        var statusValue = KnowledgePages.ParseEnum(status, KnowledgePages.StatusNames);
        if (!KnowledgePages.IsValidSlug(slug) || statusValue == null)
        {
            return Invalid("A valid slug and a status (Draft, InReview, Rejected) are required.");
        }

        // G2a: refused for every caller (user token, client token, no principal), before the tenant is opened.
        if (statusValue == KnowledgePages.StatusVerified)
        {
            return new KnowledgeWriteResponse
            {
                ErrorCode = "VerifiedNotAllowedOverMcp",
                ErrorMessage = "Verified is never set over MCP: MCP callers are AI clients, also in a user's session. " +
                               "Leave the page in Draft or InReview; a person verifies it outside MCP with " +
                               $"'{HumanStatusCommandFor(server, slug, tenantId)}' or in Studio."
            };
        }

        var ctx = await OpenAsync(server, tenantId, write: true);
        if (ctx.Error != null)
        {
            return new KnowledgeWriteResponse { ErrorMessage = ctx.Error };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            var page = await KnowledgePages.FindBySlugAsync(ctx.Repo, session, KnowledgePages.PageType, slug);
            if (page == null)
            {
                return NotFound<KnowledgeWriteResponse>(ctx.TenantId!, $"Knowledge page '{slug}' not found.");
            }

            var content = KnowledgePages.ReadContent(page) with { Status = statusValue.Value };
            var refusal = await GuardAsync(server, ctx, session, content, slug, "knowledge_set_status", cancellationToken,
                new ContentGuardField("changeNote", changeNote));
            if (refusal != null)
            {
                return refusal;
            }

            var write = KnowledgePages.BuildWrite(page, slug, content, 0, ctx.Author!,
                changeNote ?? $"status {KnowledgePages.Name(KnowledgePages.StatusNames, statusValue.Value)}", null, null,
                DateTime.UtcNow, await KnowledgePlatformUpdates.HighestVersionAsync(ctx.Repo, session, slug),
                ctx.RecordsBase, KeptTeam(ctx, page));
            var failure = await ApplyAsync(ctx.Repo, session, ctx.TenantId!, write.Updates,
                [KnowledgePages.VersionOf(write.Version, write.Page)], slug, page);
            return failure ?? new KnowledgeWriteResponse
            {
                IsSuccess = true,
                TenantId = ctx.TenantId,
                Page = KnowledgePages.Summarize(ctx.TenantId!, write.Page),
                Message = $"'{slug}' is {KnowledgePages.Name(KnowledgePages.StatusNames, statusValue.Value)} (version {write.VersionNumber})."
            };
        }
        catch (Exception ex)
        {
            return new KnowledgeWriteResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>Most characters <c>knowledge_check_content</c> checks per field.</summary>
    internal const int MaxCheckFieldLength = 20000;

    /// <summary>
    ///     AB#10855: runs the content guard of the knowledge write tools over a text without writing anything, so the AI
    ///     service checks a knowledge page proposal with the same guard (one pattern list, no copy). The answer names the
    ///     detectors and fields, never the content.
    /// </summary>
    [McpServerTool(Name = "knowledge_check_content")]
    [McpRisk(McpRiskLevel.Low)]
    [Description(
        "Check a text with the content guard of the knowledge write tools (credentials, tokens, keys, secret values of the " +
        "tenant) without writing anything. Used by the AI service for knowledge page proposals. IsSuccess true = accepted; " +
        "ErrorCode ContentRejected = refused, ErrorMessage names the detectors and fields (never the content).")]
    public static async Task<KnowledgeResponse> KnowledgeCheckContent(
        McpServer server,
        [Description("Field name to text, e.g. {\"text\": \"...\", \"source\": \"...\", \"title\": \"...\"}; at most 5 fields.")]
        Dictionary<string, string?> fields,
        [Description("What the text is for, e.g. 'knowledge proposal' (logged with the result).")]
        string? operation = null,
        [Description("Tenant to check against. Falls back to URL route.")] string? tenantId = null,
        CancellationToken cancellationToken = default)
    {
        if (fields == null || fields.Count is 0 or > 5 ||
            fields.Any(f => string.IsNullOrWhiteSpace(f.Key) || f.Key.Length > 40 || f.Value is { Length: > MaxCheckFieldLength }))
        {
            return new KnowledgeResponse
            {
                ErrorCode = "InvalidArgument",
                ErrorMessage = $"Pass 1 to 5 fields with a name of at most 40 characters and at most {MaxCheckFieldLength} characters each."
            };
        }

        var ctx = await OpenAsync(server, tenantId);
        if (ctx.Error != null)
        {
            return new KnowledgeResponse { ErrorMessage = ctx.Error };
        }

        var guard = server.Services!.GetService<IContentGuard>();
        if (guard == null)
        {
            return new KnowledgeResponse
            {
                TenantId = ctx.TenantId, ErrorCode = ContentGuardResult.ErrorCode,
                ErrorMessage = "The content guard is not configured; the text is refused."
            };
        }

        try
        {
            using var session = await ctx.Repo.GetSessionAsync(ctx.Security!);
            var ckCache = server.Services!.GetRequiredService<ICkCacheService>();
            var protector = server.Services!.GetService<ISecretAttributeProtector>();
            var context = new ContentGuardContext(ctx.TenantId!,
                McpCallerPrincipal.FromServer(server)?.LogName ?? "unknown caller",
                string.IsNullOrWhiteSpace(operation) ? "knowledge_check_content" : $"knowledge_check_content ({operation.Trim()})",
                token => TenantSecretFingerprints.ReadAsync(ctx.Repo, session, ckCache, protector, token));
            var result = await guard.CheckAsync(context,
                fields.Where(f => f.Value != null).Select(f => new ContentGuardField(f.Key.Trim(), f.Value)).ToList(),
                cancellationToken);
            return result.IsRejected
                ? new KnowledgeResponse
                {
                    TenantId = ctx.TenantId, ErrorCode = ContentGuardResult.ErrorCode, ErrorMessage = result.Message
                }
                : new KnowledgeResponse { IsSuccess = true, TenantId = ctx.TenantId, Message = "accepted" };
        }
        catch (Exception ex)
        {
            return new KnowledgeResponse { TenantId = ctx.TenantId, ErrorMessage = ex.Message };
        }
    }

    /// <summary>
    ///     AB#10850: records the read of <paramref name="page" /> in the knowledge read log (one record per page, session and
    ///     caller) on the knowledge write channel, as the caller. Best effort: a failure is logged and never changes the
    ///     answer of <c>knowledge_get</c>.
    /// </summary>
    internal static async Task<bool> RecordReadAsync(McpServer server, KnowledgeContext ctx, RtEntity page,
        KnowledgeReadSource source = KnowledgeReadSource.Get, int? pageVersion = null)
    {
        try
        {
            var services = server.Services!;
            var principal = McpCallerPrincipal.FromServer(server);
            var request = services.GetService<IHttpContextAccessor>()?.HttpContext?.Request;
            var writeSecurity = ctx.Security?.WithWriteChannel(KnowledgePages.WriteChannel);
            if (writeSecurity == null)
            {
                return false;
            }

            var now = (services.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            return await KnowledgeReadLog.TryRecordAsync(ctx.Repo, writeSecurity, services.GetRequiredService<ICkCacheService>(),
                services.GetService<KnowledgeReadPolicyGate>(), page, principal?.SubjectId, KnowledgeReadLog.ReadClaims(request), now,
                services.GetService<ILoggerFactory>()?.CreateLogger(typeof(KnowledgeReadLog)), source, pageVersion);
        }
        catch
        {
            // Never fail the read because of its log (AB#10850).
            return false;
        }
    }

    /// <summary>
    ///     AB#11101: the team knowledge parameters of knowledge_upsert_page, validated and normalised. A null field keeps
    ///     the page's value, "" or [] clears it; reviewBy "" clears the review date (refused on a scoped page, AB#11105).
    /// </summary>
    internal sealed record TeamInput(
        string? Team,
        string? Person,
        List<string>? Repositories,
        string? SoftwarePart,
        string? Feature,
        DateTime? ReviewBy,
        List<string>? Commits,
        List<string>? WorkItems)
    {
        /// <summary>AB#11105: the write clears the stored review date (reviewBy "").</summary>
        public bool ClearReviewBy { get; init; }

        public bool IsEmpty => Team == null && Person == null && Repositories == null && SoftwarePart == null &&
                               Feature == null && ReviewBy == null && !ClearReviewBy && Commits == null &&
                               WorkItems == null;

        public KnowledgeTeamMeta MergeInto(KnowledgeTeamMeta current) => new(
            Team == null ? current.Team : EmptyToNull(Team),
            Person == null ? current.Person : EmptyToNull(Person),
            Repositories ?? current.Repositories,
            SoftwarePart == null ? current.SoftwarePart : EmptyToNull(SoftwarePart),
            Feature == null ? current.Feature : EmptyToNull(Feature),
            ClearReviewBy ? null : ReviewBy ?? current.ReviewBy,
            Commits ?? current.Commits,
            WorkItems ?? current.WorkItems);

        private static string? EmptyToNull(string value) => value.Length == 0 ? null : value;
    }

    /// <summary>AB#11105: the refusal of reviewBy "" on a page that keeps a scope (the text of the curator page write).</summary>
    internal const string ReviewByRequiredMessage =
        "reviewBy cannot be cleared on a scoped page: give a review date (YYYY-MM-DD) or remove the scope.";

    internal static TeamInput ParseTeamInput(string? scopeTeam, string? scopePerson, List<string>? scopeRepositories,
        string? scopeSoftwarePart, string? scopeFeature, string? reviewBy, List<string>? evidenceCommits,
        List<string>? evidenceWorkItems, DateTime now, out string? error)
    {
        var team = KnowledgeTeamScope.Key(scopeTeam, "scopeTeam", out error);
        string? person = null, softwarePart = null, feature = null;
        List<string>? repositories = null, commits = null, workItems = null;
        DateTime? review = null;
        if (error == null)
        {
            person = KnowledgeTeamScope.Person(scopePerson, out error);
        }

        if (error == null)
        {
            softwarePart = KnowledgeTeamScope.Key(scopeSoftwarePart, "scopeSoftwarePart", out error);
        }

        if (error == null)
        {
            feature = KnowledgeTeamScope.WorkItem(scopeFeature, "scopeFeature", out error);
        }

        if (error == null)
        {
            repositories = KnowledgeTeamScope.List(scopeRepositories, "scopeRepositories",
                v => KnowledgeTeamScope.Repository(v, "scopeRepositories", out var e) is { } r && e == null ? r : null,
                out error);
        }

        if (error == null)
        {
            commits = KnowledgeTeamScope.List(evidenceCommits, "evidenceCommits", KnowledgeTeamScope.Commit, out error);
        }

        if (error == null)
        {
            workItems = KnowledgeTeamScope.List(evidenceWorkItems, "evidenceWorkItems",
                v => KnowledgeTeamScope.WorkItem(v, "evidenceWorkItems", out var e) is { } w && e == null ? w : null,
                out error);
        }

        var clearReview = reviewBy != null && reviewBy.Trim().Length == 0;
        if (error == null && !clearReview)
        {
            review = KnowledgeTeamScope.ReviewBy(reviewBy, now, out error);
        }

        return new TeamInput(team, person, repositories, softwarePart, feature, review, commits, workItems)
        {
            ClearReviewBy = clearReview
        };
    }

    /// <summary>
    ///     AB#11101: the scope, review date and evidence parameters of knowledge_upsert_page as content guard fields, with
    ///     the values exactly as given (before trimming and lower-casing), one field per parameter and list entry, so no
    ///     secret is hidden by the normalisation. Omitted parameters give no field.
    /// </summary>
    internal static IEnumerable<ContentGuardField> ScopeGuardFields(string? scopeTeam, string? scopePerson,
        List<string>? scopeRepositories, string? scopeSoftwarePart, string? scopeFeature, string? reviewBy,
        List<string>? evidenceCommits, List<string>? evidenceWorkItems)
    {
        var single = new[]
        {
            new ContentGuardField("scopeTeam", scopeTeam), new ContentGuardField("scopePerson", scopePerson),
            new ContentGuardField("scopeSoftwarePart", scopeSoftwarePart),
            new ContentGuardField("scopeFeature", scopeFeature), new ContentGuardField("reviewBy", reviewBy)
        };
        return single
            .Concat(ListFields("scopeRepositories", scopeRepositories))
            .Concat(ListFields("evidenceCommits", evidenceCommits))
            .Concat(ListFields("evidenceWorkItems", evidenceWorkItems));

        static IEnumerable<ContentGuardField> ListFields(string name, List<string>? values) =>
            (values ?? []).Select((value, index) => new ContentGuardField($"{name}[{index}]", value));
    }

    /// <summary>
    ///     AB#11101: a write that does not change the team knowledge (status change, restore) copies the page's scope,
    ///     review date and evidence onto the new version, so every version carries them; none for a page without any.
    /// </summary>
    private static KnowledgeTeamMeta? KeptTeam(KnowledgeContext ctx, RtEntity page)
    {
        if (!ctx.SupportsTeamScope)
        {
            return null;
        }

        var team = KnowledgeTeamScope.Read(page);
        return team.IsEmpty ? null : team;
    }

    internal sealed record KnowledgeContext(
        ITenantRepository? Repository,
        RtSecurityContext? Security,
        string? TenantId,
        string? Author,
        string? Error,
        bool RecordsBase = false,
        bool SupportsTeamScope = false)
    {
        /// <summary>The repository of a context without error.</summary>
        public ITenantRepository Repo => Repository ?? throw new InvalidOperationException("No repository.");
    }

    /// <summary>
    ///     Resolves the caller's security context, the tenant repository and the author for a knowledge tool call. With
    ///     <paramref name="write" /> the session context carries the trusted write channel
    ///     <see cref="KnowledgePages.WriteChannel" /> (AB#8575): System.Ai 4.8.0 restricts writes of <c>KnowledgePage</c>
    ///     and <c>KnowledgePageVersion</c> to signed-in users and this channel (<c>writeAccess</c>, engine AB#8574), so the
    ///     write tools — which apply the content guard, append a version and never set Verified — may write for every
    ///     caller, while the same caller's direct GraphQL, REST or ImportRt writes are refused by the engine (message 144)
    ///     unless it is a signed-in user. The read tools never get the channel. The channel is set here, in service code,
    ///     and never from caller input.
    /// </summary>
    internal static async Task<KnowledgeContext> OpenAsync(McpServer server, string? tenantId, bool write = false)
    {
        var tenantResolution = server.Services!.GetRequiredService<ITenantResolutionService>();
        var security = await RuntimeSecurityContextResolver.ResolveAsync(server, tenantResolution, tenantId);
        if (security.Error != null)
        {
            return new KnowledgeContext(null, null, security.ResolvedTenantId, null, security.Error);
        }

        var repository = await tenantResolution.GetTenantRepositoryAsync(tenantId);
        var ckCache = server.Services!.GetRequiredService<ICkCacheService>();
        await repository.LoadCacheForTenantAsync(ckCache);
        if (!ckCache.TryGetRtCkType(repository.TenantId, KnowledgePages.PageTypeId, out _))
        {
            return new KnowledgeContext(null, null, repository.TenantId, null,
                $"Tenant '{repository.TenantId}' has no knowledge base: it needs System.Ai 4.7.0 or later (blueprint " +
                "System.Ai.Default 2.1.0, applied on EnableAi).");
        }

        var principal = McpCallerPrincipal.FromServer(server);
        var author = principal == null
            ? "unknown"
            : principal.IsUserPrincipal ? $"user:{principal.UserSubjectId}" : $"client:{principal.ClientId}";
        var securityContext = write
            ? security.SecurityContext?.WithWriteChannel(KnowledgePages.WriteChannel)
            : security.SecurityContext;
        // AB#8780: System.Ai 4.11.0 adds KnowledgePageVersion.BaseVersion; older tenants get versions without it.
        var recordsBase = ckCache.TryGetRtCkType(repository.TenantId, KnowledgePages.VersionTypeId, out var versionType) &&
                          versionType != null &&
                          versionType.AllAttributes.Values.Any(a =>
                              a.AttributeName == KnowledgePlatformUpdates.BaseVersionAttribute);
        // AB#11101: System.Ai 4.30.0 adds the team knowledge (scope, review date, evidence) to pages and versions.
        var pageAttributes = ckCache.TryGetRtCkType(repository.TenantId, KnowledgePages.PageTypeId, out var pageType) &&
                             pageType != null
            ? pageType.AllAttributes.Values.Select(a => a.AttributeName)
            : [];
        return new KnowledgeContext(repository, securityContext, repository.TenantId, author, null, recordsBase,
            KnowledgeTeamScope.IsSupported(pageAttributes));
    }

    internal static async Task<KnowledgeWriteResponse?> GuardAsync(McpServer server, KnowledgeContext ctx,
        IOctoSession session, KnowledgeContent content, string slug, string operation, CancellationToken ct,
        params ContentGuardField[] extraFields)
    {
        var guard = server.Services!.GetService<IContentGuard>();
        if (guard == null)
        {
            // Fail closed: the knowledge tools never write without the guard.
            return new KnowledgeWriteResponse
            {
                TenantId = ctx.TenantId,
                ErrorCode = ContentGuardResult.ErrorCode,
                ErrorMessage = "The content guard is not configured; knowledge writes are refused."
            };
        }

        var ckCache = server.Services!.GetRequiredService<ICkCacheService>();
        var protector = server.Services!.GetService<ISecretAttributeProtector>();
        // AB#10636: the guard's log lines name the caller's client, never the author's sub.
        var context = new ContentGuardContext(ctx.TenantId!,
            McpCallerPrincipal.FromServer(server)?.LogName ?? "unknown caller", operation,
            token => TenantSecretFingerprints.ReadAsync(ctx.Repo, session, ckCache, protector, token));
        var fields = KnowledgePages.GuardFields(content, slug).Concat(extraFields.Where(f => f.Text != null)).ToList();
        var result = await guard.CheckAsync(context, fields, ct);
        return result.IsRejected
            ? new KnowledgeWriteResponse
            {
                TenantId = ctx.TenantId,
                ErrorCode = ContentGuardResult.ErrorCode,
                ErrorMessage = result.Message
            }
            : null;
    }

    internal static KnowledgeWriteResponse? CheckVersion(RtEntity? existing, int? expectedVersion, string tenantId)
    {
        if (expectedVersion == null)
        {
            return null;
        }

        var current = existing == null ? 0 : KnowledgePages.CurrentVersion(existing);
        return current == expectedVersion
            ? null
            : new KnowledgeWriteResponse
            {
                TenantId = tenantId,
                IsConflict = true,
                ErrorCode = "VersionConflict",
                Page = existing == null ? null : KnowledgePages.Summarize(tenantId, existing),
                ErrorMessage = $"The page is at version {current}, not {expectedVersion}; read it again and rebase the change."
            };
    }

    private static async Task AddSourceLinksAsync(ITenantRepository repository, IOctoSession session, RtEntity page,
        RtEntity? existing, IEnumerable<string?> rtIds, List<AssociationUpdateInfo> associations,
        KnowledgeWriteResponse response)
    {
        var linked = existing == null
            ? []
            : await KnowledgePages.OutboundTargetsAsync(repository, session, page.RtId, KnowledgePages.GeneratedFromRole);
        foreach (var rtId in rtIds.Where(r => !string.IsNullOrWhiteSpace(r)).Select(r => r!.Trim()).Distinct())
        {
            var sourceTypeId = new RtCkId<CkTypeId>(KnowledgePages.SourceArtifactType);
            var source = OctoObjectId.TryParse(rtId, out var id)
                ? await repository.GetRtEntityByRtIdAsync(session, new RtEntityId(sourceTypeId, id))
                : null;
            // A record stored as another type under this id is no source: unresolved, like a missing id, and not linked.
            if (source == null || !StoredTypeCheck.IsOfType(source, sourceTypeId))
            {
                response.UnresolvedSources.Add(rtId);
                continue;
            }

            response.LinkedSources.Add(rtId);
            if (!linked.Contains(id))
            {
                associations.Add(AssociationUpdateInfo.CreateInsert(new RtEntityId(KnowledgePages.PageTypeId, page.RtId),
                    new RtEntityId(sourceTypeId, id), new RtCkId<CkAssociationRoleId>(KnowledgePages.GeneratedFromRole)));
            }
        }
    }

    private static async Task<List<string>> AddPageLinksAsync(ITenantRepository repository, IOctoSession session,
        RtEntity page, RtEntity? existing, IEnumerable<string> slugs, List<AssociationUpdateInfo> associations)
    {
        var missing = new List<string>();
        var linked = existing == null
            ? []
            : await KnowledgePages.OutboundTargetsAsync(repository, session, page.RtId, KnowledgePages.LinksToRole);
        foreach (var slug in slugs.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct())
        {
            var target = await KnowledgePages.FindBySlugAsync(repository, session, KnowledgePages.PageType, slug);
            if (target == null)
            {
                missing.Add(slug);
                continue;
            }

            if (!linked.Contains(target.RtId) && target.RtId != page.RtId)
            {
                associations.Add(AssociationUpdateInfo.CreateInsert(new RtEntityId(KnowledgePages.PageTypeId, page.RtId),
                    new RtEntityId(KnowledgePages.PageTypeId, target.RtId),
                    new RtCkId<CkAssociationRoleId>(KnowledgePages.LinksToRole)));
            }
        }

        return missing;
    }

    /// <summary>
    ///     Applies one write in a transaction. For a page write (<paramref name="slug" /> set) the page is read again
    ///     inside the transaction first: when it moved on since <paramref name="readPage" /> was read (another writer
    ///     committed in between) nothing is written and the result is <c>VersionConflict</c>. A writer that commits
    ///     after that re-read makes this transaction's page update a MongoDB write conflict, which maps to
    ///     <c>VersionConflict</c> as well, so two writers can never both write version <c>n + 1</c> of an existing page.
    ///     The transaction is started on <paramref name="session" />, and a session carries exactly one transaction:
    ///     a caller that writes several times (one transaction per page) opens a session per write (AB#9114).
    ///     AB#11293: <paramref name="readSession" /> (only the platform update adoption of the trusted pair) re-reads the
    ///     page on its own session instead; that re-read is outside the transaction, so such a caller's page update names
    ///     the RtVersion it read and a change in between is a <c>VersionConflict</c> as well.
    /// </summary>
    /// <returns>The failure response, or <c>null</c> when the write was committed.</returns>
    internal static async Task<KnowledgeWriteResponse?> ApplyAsync(ITenantRepository repository, IOctoSession session,
        string tenantId, IReadOnlyList<IEntityUpdateInfo<RtEntity>> updates,
        IReadOnlyList<AssociationUpdateInfo> associations, string? slug = null, RtEntity? readPage = null,
        Func<RtEntity, string?>? recheck = null, IOctoSession? readSession = null)
    {
        var readVersion = readPage == null ? 0 : KnowledgePages.CurrentVersion(readPage);
        session.StartTransaction();
        var result = new OperationResult();
        try
        {
            if (slug != null)
            {
                var current = await KnowledgePages.FindBySlugAsync(repository, readSession ?? session,
                    KnowledgePages.PageType, slug);
                var currentVersion = current == null ? 0 : KnowledgePages.CurrentVersion(current);
                if ((current == null) != (readPage == null) || currentVersion != readVersion)
                {
                    await session.AbortTransactionAsync();
                    return Conflict(tenantId, current, readVersion);
                }

                // AB#8780: a caller-specific condition on the page as stored inside the transaction.
                if (current != null && recheck?.Invoke(current) is { } reason)
                {
                    await session.AbortTransactionAsync();
                    return new KnowledgeWriteResponse
                    {
                        TenantId = tenantId,
                        IsConflict = true,
                        ErrorCode = "VersionConflict",
                        Page = KnowledgePages.Summarize(tenantId, current),
                        ErrorMessage = reason + " Nothing was written."
                    };
                }
            }

            await repository.ApplyChangesAsync(session, updates, associations, result);
            if (result.HasErrors || result.HasFatalErrors)
            {
                await session.AbortTransactionAsync();
                var messages = result.GetMessages();
                return IsWriteConflict(messages)
                    ? Conflict(tenantId, null, readVersion)
                    : new KnowledgeWriteResponse { TenantId = tenantId, ErrorMessage = $"The write failed: {messages}" };
            }

            await session.CommitTransactionAsync();
            return null;
        }
        catch (Exception ex) when (IsWriteConflict(ex) || ex is RtVersionConflictException)
        {
            await TryAbortAsync(session);
            return Conflict(tenantId, null, readVersion);
        }
        catch
        {
            await TryAbortAsync(session);
            throw;
        }
    }

    private static KnowledgeWriteResponse Conflict(string tenantId, RtEntity? current, int readVersion) => new()
    {
        TenantId = tenantId,
        IsConflict = true,
        ErrorCode = "VersionConflict",
        Page = current == null ? null : KnowledgePages.Summarize(tenantId, current),
        ErrorMessage = $"The page changed while this write ran (it was at version {readVersion}); nothing was written. " +
                       "Read it again and rebase the change."
    };

    /// <summary>
    ///     A MongoDB write conflict (server error 112, label <c>TransientTransactionError</c>). The engine passes the
    ///     driver exception through (or wraps it), and the driver message names the error.
    /// </summary>
    internal static bool IsWriteConflict(Exception? ex)
    {
        for (var e = ex; e != null; e = e.InnerException)
        {
            if (IsWriteConflict(e.Message))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsWriteConflict(string? message) =>
        message != null && (message.Contains("WriteConflict", StringComparison.OrdinalIgnoreCase) ||
                            message.Contains("TransientTransactionError", StringComparison.Ordinal));

    private static async Task TryAbortAsync(IOctoSession session)
    {
        try
        {
            await session.AbortTransactionAsync();
        }
        catch (Exception)
        {
            // Already committed or aborted (e.g. a commit that failed with a write conflict); the caller reports the
            // original failure, an abort error must not replace it.
        }
    }

    /// <summary>
    ///     AB#9165: English function and filler words of 3+ characters ("for", "how", "the", "ago", "something", "three",
    ///     ...). They occur on nearly every page or say nothing about the subject of a question, so as query words they
    ///     only add noise to the score and are never a sign of what a page lacks (a whole question sent as the query is
    ///     full of them).
    /// </summary>
    internal static readonly IReadOnlySet<string> StopWords = new HashSet<string>(StringComparer.Ordinal)
    {
        "the", "and", "for", "are", "but", "not", "you", "your", "with", "this", "that", "these", "those", "from",
        "into", "onto", "over", "how", "what", "when", "where", "which", "who", "whom", "why", "can", "could", "should",
        "would", "will", "shall", "may", "might", "must", "does", "did", "has", "have", "had", "was", "were", "been",
        "being", "its", "our", "ours", "out", "off", "all", "any", "some", "such", "than", "then", "them", "they",
        "their", "there", "here", "about", "after", "before", "also", "just", "only", "very", "too", "get", "got",
        "via", "mine", "his", "her", "hers", "him", "she", "yes",
        // Filler: indefinite pronouns, adverbs of time and degree, quantifiers, number words.
        "ago", "something", "anything", "nothing", "everything", "someone", "anyone", "everyone", "somebody", "anybody",
        "almost", "always", "never", "still", "already", "again", "really", "quite", "rather", "often", "sometimes",
        "soon", "now", "today", "yesterday", "tomorrow", "maybe", "perhaps", "please", "thanks", "since", "until",
        "while", "because", "though", "although", "whether", "each", "every", "other", "another", "same", "more", "most",
        "less", "much", "many", "few", "own", "even", "ever", "else", "instead", "one", "two", "three", "four", "five",
        "six", "seven", "eight", "nine", "ten", "first", "second", "last", "next"
    };

    /// <summary>
    ///     AB#9165: adverbs that describe how something happens ("instantly", "quickly"), not what a question is about. A
    ///     list, not the suffix -ly: nouns and verbs such as "family", "anomaly" or "supply" must still count.
    /// </summary>
    internal static readonly IReadOnlySet<string> MannerAdverbs = new HashSet<string>(StringComparer.Ordinal)
    {
        "instantly", "quickly", "immediately", "directly", "suddenly", "finally", "usually", "actually", "basically",
        "simply", "easily", "properly", "correctly", "automatically", "manually", "recently", "currently", "completely",
        "exactly", "probably", "possibly", "slowly", "randomly", "constantly", "repeatedly", "silently", "successfully",
        "safely", "fully", "partly", "mostly", "nearly", "hardly", "briefly", "regularly", "occasionally"
    };

    /// <summary>
    ///     AB#9165: an unmatched word of at least this length that is one edit away from a word of the searched pages is
    ///     taken as a typo of it ("pipline" -> "pipeline") and does not count for the no-answer hint. Five letters is too
    ///     short: "apple" (eval q12, a no-answer question) is one edit away from "apply".
    /// </summary>
    internal const int TypoMinLength = 6;

    /// <summary>
    ///     AB#9165: the unmatched words that count for the no-answer hint. <see cref="StopWords" /> (kept as query words
    ///     when a query has no other word) and <see cref="MannerAdverbs" /> say nothing about the subject; a word of
    ///     <see cref="TypoMinLength" />+ letters one edit (insert, delete, replace) away from a word of
    ///     <paramref name="pageWords" /> is a typo of it. All are left out.
    /// </summary>
    internal static List<string> HintTerms(IEnumerable<string> unmatchedTerms, IEnumerable<string> pageWords)
    {
        var content = unmatchedTerms
            .Where(t => !StopWords.Contains(t) && !MannerAdverbs.Contains(t))
            .ToList();
        if (!content.Any(t => t.Length >= TypoMinLength))
        {
            return content;
        }

        var vocabulary = pageWords.Where(w => w.Length >= TypoMinLength - 1).ToHashSet(StringComparer.Ordinal);
        return content
            .Where(t => t.Length < TypoMinLength || !vocabulary.Any(w => IsOneEditAway(t, w)))
            .ToList();
    }

    /// <summary>The words of the title, summary, sections and slug of a page.</summary>
    internal static IEnumerable<string> PageWords(KnowledgeContent content, string? slug) =>
        KnowledgeStemmer.Words(content.Title)
            .Concat(KnowledgeStemmer.Words(content.Summary ?? string.Empty))
            .Concat(content.Sections.SelectMany(s =>
                KnowledgeStemmer.Words(s.Heading + " " + s.SectionContent)))
            .Concat(KnowledgeStemmer.Words(slug ?? string.Empty));

    /// <summary>True when <paramref name="a" /> becomes <paramref name="b" /> by one insert, delete or replace.</summary>
    internal static bool IsOneEditAway(string a, string b)
    {
        if (a == b || Math.Abs(a.Length - b.Length) > 1)
        {
            return false;
        }

        if (a.Length > b.Length)
        {
            (a, b) = (b, a);
        }

        var i = 0;
        while (i < a.Length && a[i] == b[i])
        {
            i++;
        }

        // Same length: the rest after one replaced character must agree; otherwise b has one extra character at i.
        return a.Length == b.Length
            ? a.AsSpan(i + 1).SequenceEqual(b.AsSpan(i + 1))
            : a.AsSpan(i).SequenceEqual(b.AsSpan(i + 1));
    }

    /// <summary>
    ///     The query words of 3+ characters, split like the page text (<see cref="KnowledgeStemmer.Words" />): a term such
    ///     as "zebrafisch-pipelines" or "(pipelines)" is tokenized as the text index does, not stemmed as one token.
    ///     AB#9165: <see cref="StopWords" /> are left out unless the query has no other word.
    /// </summary>
    internal static string[] Terms(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var words = KnowledgeStemmer.Words(query).Where(t => t.Length > 2).Distinct().ToArray();
        var content = words.Where(t => !StopWords.Contains(t)).ToArray();
        return content.Length > 0 ? content : words;
    }

    /// <summary>
    ///     AB#9165: the message of a search whose pages leave at least <see cref="NoAnswerHintMinUnmatchedTerms" /> content
    ///     words of the query unmatched: the pages match only the other words, so they may answer a neighbouring question,
    ///     not this one.
    /// </summary>
    internal static string NoAnswerHint(int pageCount, IEnumerable<string> unmatchedTerms) =>
        $"{pageCount} page(s), but no knowledge page contains " +
        string.Join(", ", unmatchedTerms.Select(t => $"'{t}'")) +
        " (nor an inflected form); the pages match only the other words of the query. If the question is about what " +
        "these words name and neither a page you opened nor one of this server's tools answers it, reply with exactly " +
        "the sentence `" + KnowledgeConventions.NoAnswerSentence + "` and cite nothing. A part of the question that " +
        "pages or tools do answer stays answered, but do not answer a neighbouring question from these pages instead " +
        "(for example the general procedure without the thing asked about). A name of the user's own app, tenant or " +
        "entity that no page mentions is no reason by itself: the pages may still explain how to do it.";

    /// <summary>The rank of a page for a search (AB#9165): its score and the query words it contains.</summary>
    internal sealed record KnowledgeMatch(double Score, IReadOnlyList<string> MatchedTerms);

    /// <summary>
    ///     AB#9165: ranks a page for the query words. <see cref="Score" /> (title, summary, sections) plus the slug as a
    ///     field of weight 3 (one hit per word) plus <see cref="TopicBonus" /> for every query word the title or the slug
    ///     names. <see cref="KnowledgeMatch.MatchedTerms" /> are the query words the page contains in any field.
    /// </summary>
    internal static KnowledgeMatch Match(KnowledgeContent content, string? slug, IReadOnlyCollection<string> terms)
    {
        if (terms.Count == 0)
        {
            return new KnowledgeMatch(0, []);
        }

        var fields = KnowledgeFields.Of(content);
        var slugField = KnowledgeFields.Field(slug ?? string.Empty);
        var score = 0d;
        var matched = new List<string>();
        foreach (var term in terms)
        {
            var stem = KnowledgeStemmer.Stem(term);
            var titleHits = KnowledgeFields.Hits(fields.Title, term, stem);
            var slugHit = Math.Min(KnowledgeFields.Hits(slugField, term, stem), 1);
            var termScore = fields.TermScore(term, stem) + 3 * slugHit;
            if (termScore <= 0)
            {
                continue;
            }

            matched.Add(term);
            score += termScore + (titleHits > 0 || slugHit > 0 ? TopicBonus : 0);
        }

        return new KnowledgeMatch(score, matched);
    }

    /// <summary>
    ///     Title matches weigh 3, summary 2, section text 1 (same weights as the text index). A term counts its literal
    ///     occurrences; where it has none, it counts the words with the same English stem (AB#8566: the text index stems,
    ///     so "pipelines" matches "pipeline" there and must not score 0 here).
    /// </summary>
    internal static double Score(KnowledgeContent content, IReadOnlyCollection<string> terms)
    {
        if (terms.Count == 0)
        {
            return 0;
        }

        var fields = KnowledgeFields.Of(content);
        return terms.Sum(t => fields.TermScore(t, KnowledgeStemmer.Stem(t)));
    }

    /// <summary>The words and stems of the scored fields of a page.</summary>
    private sealed record KnowledgeFields(
        (string[] Words, string[] Stems) Title,
        (string[] Words, string[] Stems) Summary,
        (string[] Words, string[] Stems) Body)
    {
        public static KnowledgeFields Of(KnowledgeContent content) => new(Field(content.Title),
            Field(content.Summary ?? string.Empty),
            Field(string.Join("\n", content.Sections.Select(s => s.Heading + " " + s.SectionContent))));

        /// <summary>Title matches weigh 3, summary 2, section text 1 (at most 5 per word).</summary>
        public int TermScore(string term, string stem) =>
            3 * Hits(Title, term, stem) + 2 * Hits(Summary, term, stem) + Math.Min(Hits(Body, term, stem), 5);

        public static (string[] Words, string[] Stems) Field(string text)
        {
            var words = KnowledgeStemmer.Words(text).ToArray();
            return (words, words.Select(KnowledgeStemmer.Stem).ToArray());
        }

        // AB#8580: a literal hit is a whole word ("use" is not a hit in "because"), split like the query terms.
        public static int Hits((string[] Words, string[] Stems) field, string term, string stem)
        {
            var literal = field.Words.Count(w => w == term);
            return literal > 0 ? literal : field.Stems.Count(s => s == stem);
        }
    }

    /// <summary>
    ///     AB#8657: checks the run data of a write; returns the error message or <c>null</c>. AB#8719 adds
    ///     <paramref name="latencySeconds" />.
    /// </summary>
    internal static string? ValidateRunData(int? inputTokens, int? outputTokens, double? cost, int? reviewerRounds,
        string? runRef, double? latencySeconds = null)
    {
        var negative = new List<string>();
        if (inputTokens < 0)
        {
            negative.Add($"inputTokens ({inputTokens})");
        }

        if (outputTokens < 0)
        {
            negative.Add($"outputTokens ({outputTokens})");
        }

        if (reviewerRounds < 0)
        {
            negative.Add($"reviewerRounds ({reviewerRounds})");
        }

        if (cost != null && (double.IsNaN(cost.Value) || double.IsInfinity(cost.Value)))
        {
            return "cost must be a finite number of USD.";
        }

        if (cost < 0)
        {
            negative.Add(FormattableString.Invariant($"cost ({cost})"));
        }

        if (latencySeconds != null && (double.IsNaN(latencySeconds.Value) || double.IsInfinity(latencySeconds.Value)))
        {
            return "latencySeconds must be a finite number of seconds.";
        }

        if (latencySeconds < 0)
        {
            negative.Add(FormattableString.Invariant($"latencySeconds ({latencySeconds})"));
        }

        if (negative.Count > 0)
        {
            return $"Run data must not be negative: {string.Join(", ", negative)}.";
        }

        if (runRef != null && (string.IsNullOrWhiteSpace(runRef) || runRef.Length > 200))
        {
            return "runRef must be a non-empty execution id of up to 200 characters.";
        }

        return null;
    }

    private static KnowledgeWriteResponse Invalid(string message) =>
        new() { ErrorCode = "InvalidArgument", ErrorMessage = message };

    private static T NotFound<T>(string tenantId, string message) where T : KnowledgeResponse, new() =>
        new() { TenantId = tenantId, ErrorCode = "NotFound", ErrorMessage = message };
}
