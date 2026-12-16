---
description: Knowledge page writes and versions, status rules, search ranking, answering rules and conventions, knowledge-first instructions and prompt.
applies_to: **/Tools/KnowledgeTools.cs, **/Services/Knowledge/**, **/Resources/Knowledge*.cs, **/Prompts/**, **/Configuration/McpServerSetup.cs
---

# Knowledge base tools

`Tools/KnowledgeTools.cs` (family 2, caller session) + `Services/Knowledge/KnowledgePages.cs` (model ids, content read/write,
markdown rendering) + `Resources/KnowledgePageResources.cs`. Types: System.Ai 4.7.0 (`octo-ai-services/src/SystemAiCkModel/README.md`); a tenant without them gets a clear error naming System.Ai 4.7.0.

- **Every page write goes through `KnowledgePages.BuildWrite`** (one exception: `knowledge_adopt_platform_updates`
  writes no version, see `docs/knowledge-write-guards.md`): page insert/update plus a new `KnowledgePageVersion`
  (`rtWellKnownName` `<slug>@t<n>` - the tenant key namespace; `<slug>@<n>` is the blueprint's, read both with
  `KnowledgePages.VersionNames` / `FindVersionAsync`; full content, `Author` = `user:<sub>` or `client:<client_id>`, `AuthoredAt`, `ChangeNote`,
  run metadata) and the `VersionOf` association, in one transaction. The page's `CurrentVersion` points at it. A restore writes
  a new version with `RestoredFromVersion`; nothing is ever deleted. Links (`LinksTo`) are not content and make no version.
- **Write channel**: the write tools open their session with `OpenAsync(server, tenantId, write: true)`, which adds
  `RtSecurityContext.WithWriteChannel(KnowledgePages.WriteChannel)` = `System.Ai/KnowledgeTools`. Since System.Ai 4.23.0
  (AB#10849) `KnowledgePage` and `KnowledgePageVersion` declare `writeAccess { channels: [System.Ai/KnowledgeTools,
  System.Ai/KnowledgeCuration] }` (4.8.0 - 4.22: also `principals: [Interactive]`), so the engine admits these writes for
  every caller and refuses every direct GraphQL/REST/ImportRt write of a person or a client with message 144; the second
  channel belongs to the curator endpoint of the AI service (role `KnowledgeCurator`). The constant must equal the model's channel (a mismatch
  breaks every knowledge write of a client caller); read tools never get the channel; the channel is never taken from
  caller input. Only the knowledge write tools may set it: `knowledge_upsert_page`, `knowledge_link`, `knowledge_restore_version`, `knowledge_set_status`, the platform update tools `knowledge_adopt_platform_updates` / `knowledge_dismiss_platform_update`, and the read log of `knowledge_get` (below), which writes only `KnowledgePageRead`.
- **Content guard first** (`IContentGuard`): every tool that writes text (upsert, restore, set_status) checks title,
  summary, sections, citations (all four fields), flags, the slug and the free-text extras (`changeNote`, `promptName`, `modelId`, `runRef`) before anything
  is written; tenant secrets come in as fingerprints read with the caller's session. No guard registered = refusal.
  `knowledge_link` writes only an association between two existing, slug-validated pages and carries no text.
- **Team knowledge** (System.Ai 4.30.0, AB#11101, Feature AB#11017; `Services/Knowledge/KnowledgeTeamScope.cs`): a team
  recipe is a `HowTo` page, a team lesson a `Feedback` page, a person's working preference a `Feedback` page with
  `scopePerson` (no new kinds, Odin 2026-12-14). `knowledge_upsert_page` takes `scopeTeam`, `scopePerson`,
  `scopeRepositories`, `scopeSoftwarePart`, `scopeFeature`, `reviewBy` (YYYY-MM-DD, from today, at most three years ahead)
  and `evidenceCommits` / `evidenceWorkItems` (at most 20 each). Values are stored normalised: team and software part as
  lower-case keys (`AI Platform` = `ai-platform`), person and repositories lower-case, Feature and work items `AB#<id>`,
  commits lower-case hex (7-40). Omitted on update: kept; `""` or `[]` clears - except `reviewBy: ""`, which clears the
  review date only of a page that ends up without a scope and is refused (`InvalidArgument`) on a page that keeps one;
  a write that removes the last scope value also clears the review date unless it gives one (AB#11105). A scoped page without evidence is refused
  (`InvalidArgument`, "evidence is missing"); a scoped page without `reviewBy` gets today + 90 days. Page and new version
  carry the values; `knowledge_set_status` and `knowledge_restore_version` copy the page's values onto their version. A
  page without any team knowledge is written as before (no team attribute). Every scope, review and evidence value
  passes the content guard as given, before the normalisation, one field per parameter and list entry (e.g.
  `scopeRepositories[1]`); a validation message never repeats a value. `knowledge_search` filters with `scopeTeam`,
  `scopePerson`, `scopeRepository`, `scopeSoftwarePart`, `scopeFeature` (normalised the same way; all given filters must match; combinable with `kind`
  and `status`): the filters go into the page query (`Equals`, `AnyEq` on the repository list), so the candidate cap
  counts only pages of the scope, and every page read is checked again; a page without scope never matches. With a
  scope filter, `unmatchedTerms` and the no-answer hint refer to the pages of that scope (the hint probes search only
  the scope too). Every page summary carries `scope` (null without
  team knowledge). The scope never changes who reads a page: person-scoped pages are for non-sensitive working
  preferences only. A tenant before System.Ai 4.30.0 gets `UnsupportedMessage` for any scope parameter or filter.
- **Status**: every content write (upsert, restore) sets `Draft`; `knowledge_set_status` moves Draft/InReview/Rejected and
  refuses `Verified` for **every** caller, user token included (`VerifiedNotAllowedOverMcp`; MCP callers are always AI clients, also in a user's session). The check runs before the tenant is opened. A person
  sets `Verified` outside MCP through the curator endpoint of the AI service (`POST /{tenantId}/v1/knowledgePages/{slug}/status`,
  a person's own token with the role `KnowledgeCurator`, AB#10849): octo-cli `SetKnowledgePageStatus` in a context of the
  tenant, or Studio. Generic GraphQL writes of pages are refused since System.Ai 4.23.0. No knowledge tool path
  sets `Verified` on content the tenant wrote (upsert and restore write `Draft`; `knowledge_adopt_platform_updates` only copies the
  status of a seeded Blueprint version, which can be `Verified`, `docs/knowledge-write-guards.md`), and the generic tools are closed (`docs/knowledge-write-guards.md`).
- **Knowledge context** (AB#11102, Feature AB#11017; `Tools/KnowledgeContextTools.cs`,
  `Services/Knowledge/KnowledgeContextReader.cs`): `knowledge_context(repositories[], softwarePart?, featureId?,
  maxChars = 8000, tenantId?, team?)` loads the Verified team knowledge of a session's scope in one call (a team-scoped
  page only for its own `team`, a person-scoped page only for that person's own token - the AI service takes the person
  from the token, never from an argument); the prompt
  `team-context` takes the same arguments except `tenantId` (`repositories` comma-separated, `maxChars` as text; the
  tenant is the route's) and returns the same markdown as one user message. `maxChars` outside 1000 to 50000 is refused
  (`InvalidArgument`) before the AI service is asked, so the answer never exceeds the value given. A `prompts/get` of
  `team-context` is judged by the agent mandate as a `tools/call` of `knowledge_context` with the prompt's arguments
  (`AgentMandateFilter.GetPromptFilter`): an agent that is switched off or has no grant for `knowledge_context` gets
  no team knowledge through the prompt either; a confirm token (`octo_proposal`) runs only its pinned call and gets
  `ForbiddenForAgents` for the prompt. The selection is **not** implemented here: the tool calls the AI service's read
  `GET {tenantId}/v1/knowledgeContext` (`OctoServiceUrls:AiServiceUrl`) with the caller's own token for the tenant
  (session token, or the exchanged token of another tenant, AB#4338) - the one implementation Studio's preview uses too
  (rules and answer shape: section "Knowledge context" of the octo-ai-services knowledge base,
  <https://github.com/meshmakers/octo-ai-services/blob/main/docs/knowledge-base.md>) - and returns its answer
  unchanged: `markdown`, `pages`, `hints`, `omitted`, `omittedHints`, `maxChars`, plus `readsRecorded` and a `message`.
  A refusal of the AI service is an error with `ErrorCode` `InvalidArgument` (400), `Forbidden` (401/403),
  `Unsupported` (409, or 404 of an AI service without the read) or `Unavailable`; nothing is recorded then. After the
  read the tool records every returned page in the read log (below) with source `Context` and the version loaded, and
  every hint with `ContextHint` and the page's current version - best effort, a failure never changes the answer. Risk
  Low; it is in the agents' reading list (`AgentMandateGuard.ReadingTools`). Tests: `KnowledgeToolsTests.Context.cs` (also the HTTP read: token, status mapping, a body that is no context),
  `AgentMandateGuardTests` (prompt mandate), `AgentMandateFilterProtocolTests` (the registered prompt filter).
- **Verified read** (AB#10910): `knowledge_get verified: true` returns the newest Verified version instead of the
  current one (`KnowledgeConventions.NewestVerifiedVersionAsync(repo, session, slug, current)`, the rule of the
  answering conventions: tenant versions, Blueprint versions only in the ancestor chain, none after a newer Rejected
  version; a Rejected current version gives none) or `NotFound`; refused together with `version`. Every answer carries
  `VersionStatus` of the version shown (`Page.Status` is the current one's). Used for the agent memory index at
  session start (octo-claude-pm `agent_memory.py`): only text a person verified enters a session's start context.
- **Content hash contract**: `ContentHash` = SHA-256 (lower-case hex) of `Render(content, slug, 0)`. The curator endpoint of
  octo-ai-services (`KnowledgeCuration.Render`) recomputes it with a port of `Render` (octo-cli no longer does, AB#10849);
  both repos pin the same golden hash (`Services/Knowledge/KnowledgeContentHashGoldenTests` here,
  `KnowledgeCurationTests` there). Changing `Render` means changing the AI service port in the same step.
  `Render` ends every line with an explicit `\n` (never `AppendLine`/`Environment.NewLine`), so the hash is the same on Windows.
- **Update = omitted means unchanged**: on `knowledge_upsert_page` for an existing page, title and sections are
  required and replace; `kind`, `summary`, `citations`, `hallucinationFlags` keep the current value when omitted (null)
  and are cleared by an explicit empty value (`""` / `[]`). Deliberate exceptions, named in the tool description:
  `origin` applies to new pages only; `linksTo` / `sourceRtIds` only add links (removal is `knowledge_link remove=true`);
  `changeNote` and the run metadata belong to the new version only.
- **Run data** (write path W1: the pipeline node `McpToolCall@1` writes after the LLM run):
  `knowledge_upsert_page` takes `inputTokens`, `outputTokens`, `cost` (USD), `reviewerRounds`, `latencySeconds` and `runRef` besides
  `promptName` / `promptVersion` / `modelId`, carried by `KnowledgeRunMetadata` into `BuildWrite`, which writes only the
  non-null values to the version attributes `PromptTokens`, `CompletionTokens`, `CostUsd` (Double), `ReviewerIterations`,
  `RunRef`, `LatencySeconds` (Double). `KnowledgeTools.ValidateRunData` runs before the tenant is opened: negative numbers (all named in one message),
  NaN/infinite cost or latency, a blank or > 200 character `runRef` = `InvalidArgument`. `runRef` passes the content guard like
  `changeNote`. Cache read/creation tokens are not stored: System.Ai has no attribute for them yet.
- **Read log** (AB#10850, System.Ai 4.23.0, `Services/Knowledge/KnowledgeReadLog.cs`): every successful `knowledge_get`
  upserts one `System.Ai/KnowledgePageRead` per page, session and caller (`rtWellKnownName` = `read-` + hash of page rtId,
  session id and caller subject; `LastReadAt`, `ReadCount`, association `ReadOf` to the page) on the knowledge write
  channel in the caller's session. `OwnerUserIds` = the subject of the validated token (a person's sub, a client token's
  client id), never a request value. Session id, agent type and run target are claims of the MCP client from the headers
  `X-Octo-Agent-Session-Id` (UUID), `X-Octo-Agent-Type` (`[a-z0-9-]` with an optional `plugin:` prefix, at most 63 + 63)
  and `X-Octo-Agent-Run-Target` (`pod` | `machine`); a value that does not match, or a repeated header, is dropped and
  the read is recorded with the caller only. Recording is best effort: a failure is logged (exception type only) and
  never changes the answer. A tenant before System.Ai 4.23.0 records nothing. Visibility: owned-only through the session
  read policy of AB#10818 (only the owner reads its records). Retention: the AI service removes records older than
  the configured days (default 90).
  Since System.Ai 4.31.0 (AB#11102) the record also carries `Source` (`Get`, `Context`, `ContextHint`) and `PageVersion`
  (the version returned), set only when the tenant's type has them; a read of `knowledge_context` gets a key of its own
  (page, session, caller and source), so it never merges with the `knowledge_get` record of the same page and session;
  the key of a `knowledge_get` read is unchanged.
- **Content check** (AB#10855): `knowledge_check_content` runs the same `IContentGuard` (one pattern list, tenant secret
  fingerprints with the caller's session) over 1 to 5 named fields without writing; the AI service calls it before it
  stores a knowledge page proposal. The answer names detectors and fields, never the content. Risk Low; not in the
  mandate guard's reading list (a new tool is writing until reviewed).
- **Prototype JSON**: `KnowledgeSectionDto` / `KnowledgeCitationDto` / `KnowledgeHallucinationFlagDto` carry the JSON names of the
  KnowledgeCapture prompts (`heading`, `sectionContent`, `sortOrder`, `sectionRef`, `sourceQuote`, `sourceAnchor`, `sourceRtId`,
  `claim`, `reason`); cited `sourceRtId`s that are SourceArtifacts are linked with `GeneratedFrom`, others are reported in
  `UnresolvedSources`.
- **Search**: the engine text index (title, summary, section content) preselects up to 200 pages; the tool ranks them by
  term hits (title 3, summary 2, body 1, capped) and **drops pages with score 0** (the preselection returned
  pages without any query word, e.g. `knowledge-schema` for "Zebrafisch"); no match = 0 pages, `isSuccess: true` and the
  message "No knowledge page matches …", also with a kind/status filter. Without a `status` filter, pages whose current
  status is Rejected are left out (search and index); `status: Rejected` lists them, `knowledge_get` still serves them by
  slug (three rejected file-back Drafts still ranked #1/#2/#5 on a test tenant). The filter runs after the
  200-page text-index preselection, like the kind/status filters, so many Rejected pages can push matches out of it. The text index stems English words, so a term
  also scores on words with the same stem (`Services/Knowledge/KnowledgeStemmer.cs`: plural, -ing, -ed; "pipelines"
  scores on "pipeline"; a two-letter rest gets its "e" back only as vowel + consonant: using -> use, but being -> be,
  doing -> do, eyed -> ey) — otherwise the score-0 filter would drop real index matches. The repository API does not return
  MongoDB's `textScore` (the engine only sorts by it), which is why the tool scores itself. Words shorter than 3 characters are ignored; a
  query without a longer word is treated as no query (index of all pages, the message says it is not a match). Without
  a query it is the index of all pages.
- **Ranking and the no-answer hint** (`KnowledgeTools.Match`): field score (title 3, summary 2, sections 1
  capped at 5 per word) + slug 3 (one hit) + `TopicBonus` 15 per query word the title or slug names; `Terms` drops
  `StopWords` (function and filler words) unless the query has no other word; the stemmer reduces `apis`/`uris`/`kpis`
  (4-letter `-is`, not `this`). Each page carries `matchedTerms`, the response `unmatchedTerms`: query words no
  searchable page contains - any kind or status (Rejected only with `status: Rejected`), also beyond `limit`, so a
  filter never makes a word "missing". `HintTerms` drops `StopWords`, `MannerAdverbs` (a list, not the suffix -ly:
  "anomaly" must count) and typos (`TypoMinLength` 6+ letters, one edit from a page word; 5 would turn q12's "apple"
  into "apply"); `ProbeHintTermsAsync` then searches each remaining word on its own (`HintProbeCandidates` 20, at most
  `MaxHintProbes` 5 words, the rest give no hint), because the 200-page preselection can leave out the page with a rare
  word; a word it finds leaves `unmatchedTerms` too. A probe failure counts as found (no hint).
  From one confirmed word the message is `NoAnswerHint`: it keeps tool answers and answered parts, and says
  a name of the user's own app or tenant is no reason by itself. Limit: a question whose words are all on some page
  gets no hint (q23 "Refinery Studio Wi-Fi network"); slugs are not in the text index. `KnowledgeSearchRankingTests` pins,
  against the eval tenant's pages (`Tools/Fixtures/knowledge-search-eval-1.1.2.json`: builder pages + eval corpus,
  section text as `word:count`) and both forms of every eval question (recorded queries of the live eval 1.1.2 and
  the question texts): top 3 for all 38 answerable forms, 0 hints on them, the hint on every no-answer question text.
  Re-cut the fixture when the pages change much (provenance in its description). Cause: M1 live eval 2026-11-16
  (finding 3 ranking, finding 14 q20).
- **Answering rules** (`KnowledgeConventions.AnsweringRules`): every successful `knowledge_search` response
  also carries `answeringRules`, a code constant on top of the tenant's conventions that no schema page replaces: cite
  only pages opened with `knowledge_get` for this answer (a slug from a search result, index page or earlier answer is
  not enough); the description of one of this server's own tools is also a source when the answer recommends or uses
  that tool, cited as `[tool:<name>]` (`ToolRule`; an end-to-end test could not recommend
  `add_client_to_role`); and when neither an opened page nor a tool answers reply with exactly
  `No knowledge page answers this question.` and cite nothing. The server instructions and the prompt
  `octomesh-knowledge-first` carry the same three rules (`CitationRule`, `ToolRule`, `NoAnswerRule`), and the no-match
  message of the search names the sentence. Cause: the M1 evaluation of
  2026-11-16 (q7/q18 cited unopened pages, q20 listed gaps with citations instead of the sentence).
- **Answering conventions** (`Services/Knowledge/KnowledgeConventions.cs`): every successful `knowledge_search`
  response carries `answeringConventions`, the section "Answering questions" of the schema page `knowledge-schema`, and
  `answeringConventionsSource` (`knowledge-schema@<version>` or `default`). The page is read with the caller's session on
  every search (one lookup by well-known name), and only a **Verified** text counts (every MCP write sets Draft, so an AI
  client with write rights could otherwise inject instructions into every later response; review of PR #66). While the
  page is **Draft**, the newest Verified version the tenant approved or adopted applies (source
  `knowledge-schema@<that version>`, one more read of the versions): every tenant version (only a person verifies), and a
  Blueprint version only when it is in the ancestor chain of the current version - a seeded version the tenant never
  adopted (new or superseded) never replaces the approved text. A newer Rejected version of that set gives the default. A caller who cannot read it, a page that is
  InReview or Rejected, or a Draft page without a Verified version gets the built-in default
  (`KnowledgeConventions.DefaultText`), as does a tenant without the page or the section, or a failed read (the search
  never fails because of it). The section text is bounded to 2000 characters: cut at the last whitespace before the limit
  plus a fixed marker, deterministic, never inside a surrogate pair. `KnowledgeConventionsCache` (singleton) keeps the bounded text per tenant keyed by
  page rtId and `CurrentVersion`; a new page version is a miss. Clients therefore follow the conventions without opening
  the schema page first (draft evaluation runs scored 5/6 and 4/6 when the client never read it).
- **Optimistic locking**: `expectedVersion` (the page's `CurrentVersion`) on upsert and restore; stale = `VersionConflict`, nothing
  written. Independent of it, every page write re-reads the page inside its transaction (`ApplyAsync`): a page that moved on
  since the tool read it, or a MongoDB write conflict with a writer that commits later, is `VersionConflict` as well, so two
  writers never both write version `n + 1` of an existing page. Not covered: two concurrent **creates** of the same new slug
  (no unique index on `rtWellKnownName`); the second one leaves a duplicate page.
- **Risk**: `knowledge_upsert_page`, `knowledge_restore_version` and `knowledge_set_status` are Medium (audit matters, a status
  change decides what answers may use); `knowledge_search`, `knowledge_get` and `knowledge_link` are Low.
- **Only write path**: the generic entity tools and `import_runtime_model` refuse the knowledge types (see
  "Knowledge types are written only by the knowledge tools"). There is no knowledge delete tool; pages are set to `Rejected`.
- Tests: `Tools/KnowledgeToolsTests` (in-memory repository that applies inserts, updates and associations like the engine).

## Knowledge first: instructions, prompt, fallback

- The `initialize` result's `instructions` come from `KnowledgeFirst.ServerInstructions`
  (`Services/Knowledge/KnowledgeFirst.cs`), a `const` - never make it tenant-configurable (tenant text in every client
  session is an injection path; same reason as `KnowledgeConventions`). The five area index slugs live there too.
  Its last sentence, `KnowledgeFirst.ToolsUnavailableText` (AB#11110), is for sessions that get the instructions but
  not the tools (a client agent whose tool allowlist filters them): say once the tools are not available, never call
  the server broken. It is not part of the prompt.
- Tool names (AB#11110, `tests/McpServices.Tests/Tools/ToolNameRulesTests.cs`, over the real registration): unique,
  `^[a-zA-Z0-9_-]+$`, at most 37 characters, so a client prefix such as `mcp__octomesh-prod1-aidev__` (27) stays within
  64. Longer names that exist are listed in `KnownOverLongNames` (`add_active_directory_identity_provider`, 38) and are
  not renamed: a rename breaks clients and agent mandates. A new tool keeps to 37. octo-claude-pm ships no OctoMesh
  server: each developer registers this server in user scope as `octomesh-knowledge` (`claude mcp add --transport http
  -s user octomesh-knowledge <url>`, then `/mcp` login), and its agents name only `knowledge_search` and
  `knowledge_get`, with the 25-character prefix `mcp__octomesh-knowledge__`; the test
  `AgentKnowledgeTools_FitTheUserServerPrefix` checks these two names against it (39 characters left); a further tool
  named in an agent definition is added to that test.
- Server options and capabilities are registered only through `Configuration/McpServerSetup.cs`
  (`AddMcpServer(McpServerSetup.ConfigureOptions)...WithOctoCapabilities()`: tools, resources, prompts of the
  assembly). `tests/McpServices.Tests/Prompts/KnowledgeFirstProtocolTests.cs` registers the same setup over in-memory
  pipes and asserts the real `initialize`, `prompts/list` and `prompts/get` responses - use that pattern for any other
  protocol-level assertion.
- Prompts are `[McpServerPromptType]` classes in `src/McpServices/Prompts/` (`octomesh-knowledge-first`, argument
  `question`).
- `knowledge_search` sets `builderKnowledgeHint` when the tenant has no Skill page (kind 4; blueprint
  `System.Ai.Builder` missing). It decides from the read pages when possible, otherwise it reads one probe page list
  (`KnowledgeTools.SkillProbeCandidates`, no text search); the test mock counts the probe separately (`_skillProbes`).
