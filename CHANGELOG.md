# Changelog

## Unreleased

### Added

- AB#11302: `preview_blueprint_update`, `update_blueprint` and `install_blueprint` say whether the change can be undone, with one
  reason per cause (null: not known, never yes), name the attributes whose old value is lost and the snapshot with the
  overwritten values. `allowWithoutSnapshot` runs also when these values cannot be saved. New tools
  `list_blueprint_snapshots(blueprintName?)` (Low, in the agents' reading list) and
  `get_blueprint_snapshot(snapshotId, skip?, take?)` (Medium, never for agents: `ForbiddenForAgents`): old and new value per
  entity and attribute. Error codes `BLUEPRINT_UPDATE_RUNNING`, `BLUEPRINT_SNAPSHOT_TOO_LARGE`, `BLUEPRINT_SNAPSHOT_FAILED` and `BlueprintSnapshotsUnsupported`
  (older asset repository).
- AB#5373: `get_ck_index_states(modelName?, ckTypeId?, includeAll?, skip?, take?)` lists the indexes the CK types of the
  tenant declare that failed, are missing or have no known state, with the counts of the whole selection, as octo-cli
  `GetIndexStates` does. `allCollectionsRead` is false when the indexes of a collection could not be read. Error codes
  `NoTypeEvaluated` and `CkIndexStatesUnsupported` (older asset repository). Risk Low, in the agents' reading list.
  `get_ck_library_status` returns `failedIndexCount` and `missingIndexCount` per model (null: not known) and names them in
  its message.
- AB#11118: `deploy_workload`, `undeploy_workload` and `update_workload_chart_version` handle an `AgentHostWorkload`
  (System.Communication 4.29.0) through its own CK method client; before, it was refused as no Adapter, AdapterPool or
  Application. The descriptions of `deploy_workload` and `undeploy_workload` name AgentHost (host client rotated on
  deploy, `enable_ai` first; revoked on undeploy) and all four kinds (Adapter, AdapterPool, Application, AgentHost). The
  method clients import `System.Communication-[4.29,5.0)`, the first range with `AgentHostWorkload`
  (`docs/ck-method-clients.md` names the range and the 4.19 wave-3 minimum).
- AB#11102: `knowledge_context(repositories[], softwarePart?, featureId?, maxChars = 8000, team?)` and the prompt
  `team-context` load the Verified team knowledge of a session's scope in one call, for any agent engine (Claude Code,
  Codex, the AI service's own sessions). The selection lives in the AI service (`GET {tenantId}/v1/knowledgeContext`,
  also Studio's preview), called with the caller's token: only text a person verified, Drafts only as slug and title
  under "unverified hints", pages past `ReviewBy` marked "stale since YYYY-MM-DD", page text, hints and the omitted list
  wrapped as data, Verified pages first within `maxChars` with the pages that did not fit listed by slug, person-scoped
  pages only for that person's own token and team-scoped pages only for their own `team`. Every returned page is recorded in the knowledge read
  log with source `Context` and the version loaded, every hint with `ContextHint`; `knowledge_get` now records source
  `Get` and the version (System.Ai 4.31.0, set only on tenants that have the attributes). Risk Low, in the agents'
  reading list. `maxChars` outside 1000 to 50000 is refused. New `prompts/get` filter: a prompt that reads tenant data
  (`team-context`) is judged by the agent mandate as a call of the tool it mirrors, with only the arguments the prompt
  binds (a `tenantId` in `prompts/get` is not judged: the prompt reads the route tenant); a confirm token
  (`octo_proposal`) reads no such prompt. A refusal of the AI service is a fixed message with its status, never the
  service's response body.

### Changed

- AB#11256: the aggregation tools (`query_entities_aggregation`, `query_entities_grouping`, the aggregation subtypes of
  `execute_runtime_query`) are bounded by the engine's `RuntimeAggregationBound`, like the GraphQL API, and no longer
  count the matching entities with a query of their own first. The bound is always enforced and the default stays 1000
  entities. A refused call answers with code `ASSET1009` and the new `aggregationLimit` block (CK type, limit kind, limit,
  found at least, setting); the number found is a lower bound, because the engine stops at the limit + 1. New settings
  `DynamicTools:AggregationBound:MaxEntities` and `DynamicTools:AggregationBound:MaxGroups` (default 1000; a grouping with
  more groups is refused, which can only happen when the entity limit was raised above it).
  `DynamicTools:MaxAggregationEntityCount` is deprecated: a configured value keeps working as alias of `MaxEntities` while
  that is not set, and a warning is logged at startup. Results within the limits are unchanged.
- AB#11227: the stream-data tools (`query_stream_data_*`, `execute_stream_data_query`, the archive and rollup
  metadata tools) follow the default reader rule (AB#10501). `DataPermissionStreamGuard` judges the caller with the
  engine's read filter, like the asset-repo GraphQL guard: in Enforce a caller without a role of the type's reader set
  (role-less or an unrelated role) is refused with `Access denied: missing read permission on '<type>' for stream data.`,
  also in a tenant without any data policy; a reader passes, AuditOnly refuses nothing. Before, the guard judged only
  the policy table and returned rows to role-less callers in Enforce.
- AB#11227: breaking change in Enforce (`dataPermissions.defaultReadMode`), who may read: a caller needs a role of
  the type's reader set (or a data policy that grants Read). The entity query tools (`query_entities`,
  `query_entities_simple`, `query_entities_aggregation`, `query_entities_grouping`, `execute_runtime_query`) return
  0 rows of a type the caller may not read; the by-id tools (get, update, delete, copy of runtime entities), the
  knowledge tools and resources and the agent reads answer NotFound for such an entity, as for a missing id. The tools
  always read with the caller's own roles, never with a system session; in AuditOnly nothing changes.
- AB#11105: `knowledge_write_lint_report` answers `staleTeamPages`, the number of team pages past their review date
  (Stale findings whose detail starts with `Review date passed`, counted once per page; the lint rule of
  System.Ai.Knowledge 1.6.0). The count is part of the tool's answer and message, not a stored attribute of the
  `KnowledgeLintReport`; it counts every Verified page past its review date (an unscoped page with an explicit review
  date too). A `knowledge_upsert_page` that removes a page's last scope value also clears its review date, unless the
  write gives one. `reviewBy: ""` clears the review date of a page that ends up unscoped and is refused on a page that
  keeps a scope; an omitted `reviewBy` keeps it. Renewing a stale page is a curator action of the AI service (Refinery
  Studio, octo-cli): MCP has no path to it, every `knowledge_upsert_page` and `knowledge_restore_version` puts a Verified page back to Draft (and
  `knowledge_adopt_platform_updates` never touches the review date) and
  `knowledge_set_status` never sets Verified. Retiring is the curator's `POST …/retire`; `knowledge_set_status` can
  still set a page `Rejected` (unchanged MCP design, AB#8565), which also takes it out of `knowledge_context` and
  `knowledge_search`, and its version then names the MCP caller as author.

### Fixed

- AB#11302: the before-values of an agent's proposal record only what the generic read tools return; everything else, also inside
  records, is `{ "isSet": true|false }`, or `{ "isSet": null }` when it is not known. A proposal stored by an older version can end as `ProposalStale` and is
  then proposed again.
- AB#11700: one set of YAML limits, checked before a document is loaded, with every YamlDotNet version: 99 nested
  mappings and sequences (was 256) and 200,000 nodes with aliases expanded, no recursive or forward alias. It applies to
  `validate_pipeline_definition`, to the agent mandate checks (`forbidImageValues`, `pipelineNodes`, `runtimeModel`; a
  refusal is `ArgumentConstraintViolated`) and to the pipeline schema check of an `import_runtime_model` proposal.
- AB#11293: `knowledge_adopt_platform_updates` keeps working for the AI service's platform update pass when the default
  reader rule is in Enforce. For the trusted pair only (the AI service client's own token of the system tenant, no
  actor) the adopt reads on a read-only system session (scan, links, guard fingerprints, re-read); the page write stays
  on the caller's session with the knowledge write channel and names the `RtVersion` the scan read (a change in between
  is skipped as `VersionConflict`). Every other caller, including a tenant's own `octo-ai-adapter`, and every other
  tool read under their own rules (`docs/knowledge-write-guards.md`). Known limitation until AB#11294: an agent worker
  that holds the `octo-ai-adapter` token can call this tool and see the Blueprint page slugs of a tenant; its write is
  the same adoption the pass performs.
- AB#11110: the knowledge-first server instructions end with a fallback for sessions that receive them without this
  server's tools (a Claude Code agent whose `tools:` list filters them out): say once that the OctoMesh knowledge tools
  are not available in this session and continue, without claiming the server is broken. A new test over the real tool
  registration keeps every tool name unique, `^[a-zA-Z0-9_-]+$` and at most 37 characters; the one longer name today,
  `add_active_directory_identity_provider` (38), is listed, not renamed. The tools octo-claude-pm agents name
  (`knowledge_search`, `knowledge_get`) fit 64 characters with the prefix of the user-scope server each developer
  registers, `mcp__octomesh-knowledge__` (25; the plugin ships no OctoMesh server).
- AB#10950: `import_ck_model` and `import_runtime_model` choose the import methods by capability before the upload: only a
  home tenant whose `System.Bot` is 3.10.0 or newer uses `ImportCk-1` / `ImportRt-1`; an older one uses the REST import
  (no more fallback on a 404/405 of the upload). When the method exists, a refused upload or call is returned and REST
  is not tried; an upload 403 and `METHOD_FORBIDDEN` return `ErrorCode` `DataModelManagementRequired`, like the REST
  403. Any failure of the capability query (GraphQL error, HTTP 401/403/5xx, network) takes the REST path; REST
  enforces its own role gate. The method clients are generated from `System.Bot-[3.10,4.0)`.
- AB#10950: `restore_tenant` keeps its 404/405 fallback on the restore upload (an older bot without the tenant tus
  route); a 403 or any other failed upload is shown and never retried through the job API.

### Added

- AB#11101 (Feature AB#11017): team knowledge on knowledge pages (System.Ai 4.30.0). `knowledge_upsert_page` takes
  `scopeTeam`, `scopePerson`, `scopeRepositories`, `scopeSoftwarePart`, `scopeFeature`, `reviewBy`, `evidenceCommits`
  and `evidenceWorkItems` (validated and normalised; a scoped page without evidence is refused, without `reviewBy` it
  gets today + 90 days); `knowledge_search` filters by `scopeTeam`, `scopePerson`, `scopeRepository`,
  `scopeSoftwarePart` and `scopeFeature`, combinable with `kind` and `status`; page summaries carry `scope`. The scope
  never changes who reads a page. The content guard reads every scope, review and evidence value as given, before
  the normalisation; validation messages never repeat a value.
- AB#10950 (Feature AB#5706): `restore_tenant` restores the caller's home tenant through the asynchronous bot method
  `System.Bot/TenantRepository.Restore-1` (tus upload, operation wait) and no longer polls the deprecated job status
  there. The answer adds `operationId` and names failed archives, not-checked rollups and warnings. The HTTP 404
  `Tenant '<id>' does not exist.` of the restore window is read through for at most 10 minutes; the end comes only from
  the operation. The job API stays for another tenant, an older bot service (no tenant tus route) or a missing method,
  then from the same upload. **Requires octo-sdk and bot services with AB#10950 for the method path.**
- AB#10950 (Feature AB#5706): `import_ck_model` and `import_runtime_model` import through the asynchronous bot methods
  `System.Bot/TenantRepository.ImportCk-1` / `ImportRt-1` in the caller's home tenant (tus upload, operation wait) and no
  longer poll the deprecated job status there. A compile refusal returns the same `errors`/`warnings` as the REST
  refusal. The REST imports stay for another tenant, a `System.Bot` older than 3.10.0 (or a failed capability query) or a missing method.
- AB#10910 (Feature AB#10899): `knowledge_get` takes `verified: true` and returns the newest Verified version of a page
  instead of the current one - the current version when it is Verified, else the newest version a person verified by
  the same rule as the answering conventions of `knowledge-schema` (none after a newer Rejected version, or when the
  current one is Rejected: `NotFound`); not together with `version`. Every answer carries `versionStatus`, the status of
  the version shown (`page.status` stays the current one's). The agent memory index enters a session's start context
  only this way, so an MCP edit (Draft) never replaces the text a curator verified. Tests: `KnowledgeToolsTests`
  (`Get_Verified_*`, `Get_CarriesTheStatusOfTheVersionShown`).

- AB#10849 (Feature AB#10091): the knowledge tools know the agent-knowledge page kinds of System.Ai 4.23.0 -
  `Feedback` (a rule or preference given to agents), `Project` (state and decisions of one piece of work) and
  `Reference` (where something is and how to reach it). `knowledge_upsert_page` writes them, `knowledge_get` and
  `knowledge_search` return them, and `knowledge_search kind=Feedback` returns only feedback pages; an unknown kind keeps
  its error. Since System.Ai 4.23.0 the knowledge tools and the AI service's curator endpoint are the only writers of
  knowledge pages (no generic person write any more); nothing changes in the tools' own write path. Tests:
  `KnowledgeToolsTests` (`UpsertSearchAndGet_AgentKnowledgeKind_RoundTripsAndFilters`, `Search_UnknownKind_KeepsTheError`).

- AB#10850 (Feature AB#10091): knowledge read log. Every successful `knowledge_get` records one
  `System.Ai/KnowledgePageRead` per page, session and caller (last read time, read count; System.Ai 4.23.0) on the
  knowledge write channel. The owner is the caller's subject from the token; session id, agent type and run target come
  from the headers `X-Octo-Agent-Session-Id`, `X-Octo-Agent-Type` and `X-Octo-Agent-Run-Target` only when they match their
  patterns. A failure to record never fails the read. Studio shows the reads as "Used by" and "Knowledge read".
  Reads are recorded only while the owned-only read policy of the AI service (`AgentSessionReadPolicy`, Read, OwnedOnly,
  Enforce, targeting `KnowledgePageRead`) is in force and was seen unchanged for 90 s (`KnowledgeReadPolicyGate`): the
  engine caches data policies for up to 60 s per process (AB#10883), so a record written earlier could be read by others.
- AB#10855 (Feature AB#10091): `knowledge_check_content` runs the content guard of the knowledge write tools over a text
  without writing (used by the AI service for knowledge page proposals; one pattern list).

### Changed

- AB#10948 (Feature AB#5706): `dump_tenant`, `export_archive_data` and `import_archive_data` run, in the caller's home
  tenant, through the asynchronous CK methods `System.Bot/TenantRepository.Dump-1`, `ExportArchiveData-1` and
  `ImportArchiveData-1` and no longer poll the deprecated bot job API `system/v1/jobs`; the job API stays for a service
  without the method and for another tenant (no token exchange). The import uploads once; downloads use the tenant
  route `{tenantId}/v1/jobs/download` (octo-sdk). `restore_tenant` followed with AB#10950. Every tool call
  that still uses the deprecated job API logs one warning per endpoint. Every error text of these tools (refusal or
  transport error of the method start, failure of the wait, the tool's own catch) passes `ErrorTextRedactor.Redact`.
  **Requires octo-sdk with AB#10948.** Docs: `docs/ck-method-clients.md`.

- AB#10849: the Verified refusal of `knowledge_set_status` and the tool descriptions name octo-cli
  `SetKnowledgePageStatus` without `-tid` (it works on the tenant of its context) and the role `KnowledgeCurator`; a
  generic GraphQL write of a page is no longer offered (System.Ai 4.23.0 refuses it).

- AB#8911 (Feature AB#8793): `validate_pipeline_definition` returns `Warnings` (at most 50, code
  `RUNTIME_READ_WITHOUT_TAKE`, JSON pointer of the node) for `GetRtEntitiesByType@1` (not an interface read) and
  `GetQueryById@1` without `take`, with a negative `take` or with a `take` above 1000, also nested in control nodes
  (`GetRtEntitiesByWellKnownName@1` is not capped by the adapter and gets no warning). They never make a definition invalid and change nothing at deploy: the mesh adapter's new read cap
  (`RuntimeReadGuard:DefaultTake` / `MaxResultTake`, mode `Enforce`) may cut or refuse such reads once an operator
  switches it on. Tests: `RuntimeReadTakeWarningsTests`.

### Fixed

- AB#9633: `invoke_ck_method` accepts the short method id its description promises. A method id without version
  (`Book`) resolves to the one version the type declares (`Book-1`); when the type declares several (`Book-1` and
  `Book-2`) the call is refused before any call, naming the versions. Declared keys and qualified ids resolve as before.
  Tests: `CkMethodToolsTests` (`ShortMethodId_*`, `VersionedAndQualifiedMethodIds_ResolveAsBefore`).
- AB#10636 Fix (security): the agent mandate lines and the confirmed-proposal line say whether the call is on behalf of a
  user instead of naming the user's subject (`sub`), and name the agent and presenting clients through the engine's
  `RtLoggableCaller` (sanitized, `none` when missing). The content guard's lines name the caller as
  `McpCallerPrincipal.LogName` (`user|service token of client '<id>'`), never the knowledge author's `user:<sub>`.
  Tests: `NoSubjectLogLineTests`.
- **AB#10592** (security) — the sessions the tools open for a caller carry the token's client id
  (`RtSecurityContext.WithClientId`; for the cross-tenant exchange the exchanged token's), so the engine's write-guard
  log lines name the client, never the `sub`.

- **`get_association_tree` reads the children of every node in bounded pages (AB#9101).** Per node and target type of
  the role at most `childTake` children (new argument; default `DynamicTools:DefaultQueryLimit` 100, maximum
  `MaxQueryResultLimit` 1000; a larger value is refused before any engine query: `childTake 5000 exceeds the maximum of
  1000; ...`). Every node whose children were loaded carries `childPaging`, one paging block per target type
  (`targetCkTypeId` + `skip`, `take`, `maxTake`, `returnedCount`, `hasMore`, `nextSkip`, `hint`); the hint names the
  `navigate_associations` call (with the resolved tenant) for the next page of that node's children. `maxDepth` is bounded by the new option
  `DynamicTools:MaxAssociationTreeDepth` (default 5); a larger or negative value is refused. Behaviour change: a node
  with more children than the page returns the first page and a paging block instead of all children. The whole tree
  is bounded by a node budget (new option `DynamicTools:MaxAssociationTreeNodes`, default 5000, valid 1..100000, new
  argument `maxNodes` can only lower it): when it is used up the tool reads no more children and returns
  `truncated: true` with `nodeBudget`, `nodeCount` and a `truncationHint`; every node it did not expand carries
  `childrenNotLoaded: true` and a `childPaging` hint (`navigate_associations`, `skip=0`).
- **`get_association_tree` with `direction: Inbound` finds the children again, and `get_type_schema` names the type at
  the other end of an inbound association (AB#9101).** The engine stores an inbound association on its target type
  (`TargetCkTypeId` = that type itself, the child type is the origin). The tree read the children of the parent's own
  type and returned none whenever the children are of another type; `get_type_schema` listed the type itself as
  `targetCkTypeId` of every inbound association. Both now use the origin type.
- **AI agents cannot load an unbounded entity set through the aggregation tools (AB#10356).** `query_entities_aggregation`,
  `query_entities_grouping` and the aggregation subtypes of `execute_runtime_query` count the matching entities first
  (`CountRtEntitiesByTypeAsync`, same filters and data permissions, no document loaded) and refuse the call when more
  than `DynamicTools:MaxAggregationEntityCount` entities match (new option; default the query maximum, 1000), naming the
  CK type, the count and the limit. Interim until the engine aggregates in MongoDB (AB#8917). The groups of
  `query_entities_grouping` (new `skip`/`take`) and of a persisted grouping query (the tool's `skip`/`take`) are paged
  with the AB#8904 paging block (default 100, maximum 1000, larger refused). Results below the limits are unchanged.

- **A tool call without a required argument is a structured error, not an unhandled exception (AB#10573).** E.g.
  `provision_current_user_as_admin` called with `tenantId` instead of `targetTenantId`: a `tools/call` filter
  (`ToolArgumentValidationFilter`, after the agent mandate check) compares the arguments with the tool's input schema
  and answers `isError` with `errorCode` `MISSING_ARGUMENT`, `missingArguments` and the given arguments the tool does
  not know; the tool does not run. The `create_tenant` starter hints now name `provision_current_user_as_admin` with
  `targetTenantId`.
- **The AiKnowledgeSource resource works on every System.Ai major (AB#10548).** It looked the type up by the pinned id
  `System.Ai-3/AiKnowledgeSource-1` and answered "not found in CkCache" for every id on System.Ai 4 tenants; it now
  uses the version-less `System.Ai/AiKnowledgeSource`. No other versioned CK id lookup exists in the service.

### Security

- **Agent and knowledge reads by id judge the stored type (AB#10545).** `get_agent`, `update_agent`,
  `set_agent_enabled` and the other tools that find an agent by runtime id (`AgentModel.FindAgentAsync`), the
  create_agent read-back, the `AiKnowledgeSource` resource and the source links of `knowledge_upsert_page` accept a
  record only when it is stored as Agent, AiKnowledgeSource or SourceArtifact. These types share their collection with
  other types and the read by id returns whatever is stored under the id; a record of another type is now answered
  exactly like a missing id: none of its attributes is rendered, the knowledge resource never fetches its `Path`, and
  a source link stays unresolved (`StoredTypeCheck.IsOfType`).
- **The CRUD tools are judged by the engine's per-type writer sets (AB#10487).** `create_entity`, `update_entity` and
  `delete_entity` on DeployableWorkload (and derived types), DeploymentSite, HelmRepositoryConfiguration and
  ServiceAccountConfiguration need `CommunicationManagement` or `TenantManagement` once the host sets
  `DataPermissions:DefaultWriters:TypeRolesMode=Enforce` (default `AuditOnly`); a refusal comes back as a failed tool
  call with engine message 179. The tools pass the caller's roles unchanged (tested for a `DataModelManagement` caller).

### Changed

- **Security: the MCP read tools no longer return stored client or API resource secret values (AB#10520).** The entity
  mapper of every CRUD, query, association and stored-query tool removes `ClientSecrets[].Value` and `ApiSecrets[].Value`
  (`WithheldAttributeValues` of the engine) like a Hidden attribute, for every caller and role; type, description and
  expiration stay. A filter, aggregation or stored query path that reaches the value (`clientSecrets.value`, or the whole
  `clientSecrets` record) is refused with `ATTRIBUTE_NOT_QUERYABLE`; by name the value is matched as `container.value`,
  so other `value` attributes stay queryable. The CK method planner leaves the value out of result selections, as the
  asset repository schema does. Not changed: `get_client_secrets` / `get_api_resource_secrets` read the identity REST API
  (`apiSecrets`), which still lists the stored value as the reference for update and delete (open point of AB#10520).
- **Security: lost guardrail entities fail closed; no existence oracle for sibling ids (AB#10492).** An archived
  Mandate (what `delete_entity` does) or an entity of another type under the mandate id now counts as missing, so the
  agent mandate guard refuses with `MandateUnavailable` instead of judging with a mandate GraphQL no longer shows.
  `get_entity_by_id`, `update_entity`, `delete_entity` and `navigate_associations` answer an id stored as another type
  exactly like an unknown id ("not found in type") and neither return nor change it. The same holds for the
  before-values of an agent's proposal, which also skip archived entities (an agent in Propose mode saw the sibling's
  Name in the proposal title), and for
  the pinned entity, its linked targets and the Helm repository of a constrained agent grant, which must be live and
  stored as exactly the pinned type. `update_agent` unlinks an archived mandate when it creates the new one, so one
  mandate governs; the new mandate starts from the empty default (no grant, risk ceiling Low), never from the archived
  content. The mandate read and the pinned-entity reads share one rule (`StoredTypeCheck.IsLiveAndExactly`: neither
  archive date nor archive state, exactly the type), and a model version on a stored type id is removed the way the
  engine parses a model id (`CkModelId`), not by a pattern. Tests in `AgentMandateGuardTests`,
  `AgentArgumentConstraintsTests`, `AgentToolsTests` and `RuntimeEntityAccessGuardTests`.

- **Breaking (in Enforce): `create_entity`, `update_entity`, `delete_entity` need a writer role (AB#10093).** The tools
  write with the caller's own security context, so the engine's default writer rule judges them: a principal without a
  role of the type's writer set gets the engine's refusal (message 178) for types without an enforced data policy; channel
  writes of the specialised tools (knowledge, agent hosts, decisions) are unchanged. Mode in
  `DataPermissions:DefaultWriters:Mode` (`AuditOnly` by default in this release). Test `DefaultWriterRoleLessWriteTests`.

- **The generic entity tools act with the caller's principal kind (AB#10274).** `RuntimeSecurityContextResolver`
  puts `Interactive` (a person), `Client` (a client-credentials, delegated or impersonated token) or `Unknown` (an agent
  token, or a token with neither subject nor client) into every runtime session, by the asset repository's mapping.
  Construction kit types with a `writeAccess` block refuse a session without a listed kind (message 144); without this,
  System.Communication 4.22.0 (workloads and Helm repositories `[Interactive, Client]`) refused every `create_entity`,
  `update_entity`, `delete_entity` and association write of an Adapter, Application, AdapterPool or Helm repository,
  also for people. An agent token stays `Unknown` and is refused for such types. The same mapping opens the generic
  tools for the System.Ai quality types that admit `Client` (`AgentDefinitionRelease`, `AgentEvalResult`,
  `AgentIncident`, `AgentQualityMetric`, `AgentQualityPublication`), as GraphQL already does for the same token (no new
  privilege). `AiAgentConfig` and `AiQuotaLimit` (`Interactive`) stay closed to the generic tools: a new
  `AiConfigurationWriteRefusal` (code `GENERIC_WRITE_REFUSED_AI_CONFIGURATION`) refuses their create, update, secret
  write and delete, so an LLM host acting with a person's token gets no new route to raise a quota or change agent
  configuration while AB#10140 (every signed-in user can raise the AI quota) is open. The knowledge types stay refused
  by the knowledge write refusal. Merge before
  octo-communication-controller-services `AB#10274` (System.Communication 4.22.0).
- **An agent sees only the tools its mandate grants (AB#10275).** A `tools/list` filter (`AgentMandateFilter.ListToolsFilter`)
  returns to an agent's client exactly the tools whose call the mandate check would not refuse on grant, risk or the
  forbidden list (a writing tool under Propose stays listed; its call becomes a proposal). A caller that is no agent sees
  the full list. When the mandate cannot be judged (disabled agent, none or several mandates, unreadable mandate, agent
  scope on a client that is no agent) the list is empty, never the full list. Visibility only: `tools/call` still judges
  every call, listed or not. For the System Builder this cuts the tool definitions from 251 to its grants.
- **A pipeline proposal is schema-checked before it becomes a card (AB#10330).** A proposal of `deploy_pipeline`, or of
  an inline `import_runtime_model` file with pipelines, is recorded only when every pipeline definition passes the adapter's pipeline
  schema (the same validation as `validate_pipeline_definition`, against the adapter the call or the pipeline's
  `Executes` link names). An invalid definition is refused with `PipelineDefinitionInvalid` and the first five schema
  errors; a definition that cannot be checked (schema not available) is refused too (fail closed). It runs after the
  mandate check (grants, argument constraints, heuristic node check) and adds a refusal, never an admission.
- **`knowledge_get` is bounded (AB#10275).** The markdown is at most `maxLength` characters (default 12000, 1000 to
  50000); a longer page is cut (`Truncated`, `TotalLength`) and its sections carry their headings only. `section` reads
  one section by its heading.
- **`import_runtime_model` and `deploy_pipeline` describe their formats (AB#10330).** Both descriptions carry the exact
  format with one complete example (runtime model: attributes as a list of `{id, value}` with CK attribute ids; pipeline:
  node types with versions, only the node schema's properties); a test reads the runtime model with the importer's
  serializer and checks it against the builder's grant.

### Fixed
- **`bucketStart` of a downsampling query is UTC with `Z` in every mode (AB#8278).** Fixed-width buckets came back
  without an offset (`2026-03-27T05:00:00`), because the engine returns the CrateDB bucket time without a kind, while
  local-day bins ended in `Z`; a client read the first as local time. `query_stream_data_downsampling` and a persisted
  downsampling query (`execute_stream_data_query`) now return every `bucketStart` as ISO 8601 UTC with `Z`. Values and
  bucket counts are unchanged.
- **A starter resume no longer refuses a tenant in its setup window (AB#10256, Feature AB#8452).** The platform's enable
  creates the default site before the tenant's features show Communication on (on test-2 about a minute apart), so a
  resume in between was refused as "parked". The resume guard now treats a starter tenant with sites and Communication
  off as still being set up when its only site is Pending or Deployed (a parked site is Undeployed) or the starter was
  installed less than `StarterSetupWindow` (5 min) ago; the resume then waits for the platform's enable as before. A
  tenant parked with `disable_communication` later than that, or without a usable install time, stays refused.
- **`enable_ai` of the starter does not fail when the platform enables AI at the same moment (AB#10245).** When the AI
  service refuses the step's own enable but AI is on afterwards (the blueprint capability reconciler enabled it in
  between), the step is done and names both answers.
- **Agent proposals bind exactly what the grant admitted (AB#10305 follow-up).** A call admitted through a pinned
  entity (`deploy_workload` of the seeded data app) or a `runtimeModel` allow-list is refused when extra arguments name
  another target (a decoy `rtId`, the pinned `rtId` with another `ckTypeId`, or changes or a type the tool ignores), so
  the card and the stale check always show the pinned Application or the imported entities. An admitted inline runtime
  model that sets a Secret attribute on any entity is refused; its attributes are resolved by CK attribute id (an id can
  differ from the name), and an unknown id or a type that cannot be resolved refuses too (the file is stored as sent). The pipeline-node
  tests now hold real JSON and YAML escapes.

### Added

- **A confirmed deploy records the chart version the operator installed (AB#10273, Tyr's condition 2).** After an
  executed pinned `deploy_workload` of an Application the background `AgentDeployOutcomeRecorder` waits (at most 120 s, the confirm does not
  wait) for the operator's report of this deploy - the workload `Deployed` with `LastSuccessfulStatusAt` after the
  confirm - and writes `installedChartVersion` and `Executed; installed chart <name> <version>` onto the ActionRecord,
  taken from `DeployedChartVersion` (communication controller, System.Communication 4.23). An older report never counts;
  Error, a missing version or no report in time are recorded as such.
- **A pinned workload follows its chart channel (AB#10273 dev channel).** The `entity` part of a grant's argument
  constraints takes `chartChannel`: the pinned association role (exactly one target) whose Helm repository must name
  the dev channel `https://meshmakers.github.io/helm-chart-build/` or the release channel
  `https://meshmakers.github.io/apps/`, compared exactly after normalisation (https only, host exactly
  `meshmakers.github.io`, no userinfo, port, query, fragment, percent-encoding, non-ASCII character or dot segments; trailing slash
  normalised). An empty `ChartVersion` (the newest chart) is admitted only on the dev channel; a pinned version must be
  one exact SemVer version, and on the release channel it is required (Tyr's condition 3, fail closed). Checked at call
  time and at confirm; the card names `newest version` for an empty one. System.Ai.Builder 1.4.4 uses it so that test-2
  deploys the newest main data app.
- **A pinned entity's linked repository is pinned too (AB#10273).** The `entity` part of a grant's argument
  constraints takes `linkedAttributes`: per association role pinned in `associations`, the CK type of its targets and
  the attributes each target must hold. The guard reads them at call time and at confirm like the entity's own pins, so
  the System Builder's `deploy_workload` (System.Ai.Builder 1.4.2) is refused when the URL of the Helm repository the
  data app links was rewritten (the repository is a tenant entity, writable until AB#10274 A). An unreadable linked
  pin admits nothing.
- **A pinned text ignores only line-ending differences (AB#10273).** The platform stores a string attribute trimmed,
  so a pin written as a YAML `|` block ("...\n", System.Ai.Builder 1.4.1's ValuesYaml) refused the untouched seeded
  data app on every fresh tenant. Pinned and stored text now compare with CRLF as LF and without trailing newlines on
  both sides; every other difference still refuses.
- **Argument constraints of a tool grant are enforced (AB#10273).** `AgentMandateGuard` checks a grant's
  `argumentConstraints` at call time and when a confirm token runs a proposal: an `arguments` part (each named argument
  must equal its value) and an `entity` part (the entity named by an argument is re-read as the system; pinned
  attributes, exact outbound associations and, with `forbidImageValues`, no image key in `ValuesYaml` or a `Values`
  override). A constraint that cannot be read admits nothing; a refusal is `ArgumentConstraintViolated`. A grant without
  constraints works as before. The proposal card of a call admitted through a pinned entity names that entity with its
  pinned values (Application, chart and version), and the entity is the proposal's affected entity for the stale check.
  Used by the System Builder's `deploy_workload` grant (System.Ai.Builder 1.4.0). Remaining risk, closed in AB#10274: a
  confirmed builder pipeline running without a caller could still write the Application; the pin prevents deploying it
  while a pinned attribute (chart, version, repository link, image keys, cluster secrets) is changed. Other attributes
  (Hostname, IngressEnabled, a Values override without an image key) are not pinned; the controller refuses a hostname
  of another tenant (AB#10305).
- **The builder creates and deploys its pipelines (AB#10273).** `import_runtime_model` takes the runtime model inline as
  `content` (YAML, or JSON with `format: json`, at most 1 MiB) next to an upload; the inline file passes the same
  knowledge-page check. Two more constraint parts: `runtimeModel` (an allow-list of entity types and associations of an
  inline runtime model, read with the runtime engine's serializer; an upload is refused so the proposal hash binds the
  file; the card lists the types, names and pipeline count) and `pipelineNodes` (a **heuristic** node check of a
  pipeline definition: no System.Communication reference, no cross-tenant or data-path target, no DeployPipeline,
  ExecuteCSharp, McpToolCall, RevealSecret, Grafana provisioning or WriteVerifiedCaller node). Defense in depth, not a
  closure: a confirmed pipeline still writes what the adapter's service account may write until AB#10274 criterion A.
- **The starter's fresh shape admits the seeded data app (AB#10273).** `create_tenant starter=true` (`StarterDefaults`)
  judges a tenant fresh with exactly one Cloud site, exactly one Adapter and otherwise only Applications that are
  Undeployed and seeded by a platform blueprint (`RtBlueprintSource` starting with `System.`), the same rule as the
  communication controller's `StarterDeploymentService`. Before, the data app of System.Ai.Starter 1.3.0 kept a new
  starter tenant's site and Mesh Adapter undeployed.
- **A proposal binds its uploaded file (AB#10273).** A proposal of a call with a `transferId` records the upload's
  SHA-256 and expiry; the confirm refuses an upload that is gone or expired (`ProposalExpired`) or changed
  (`ProposalStale`).

- **Proposals of interactive agent runs and confirm tokens (AB#8480).** A run token's Propose-mode write is stored as a
  `System.Ai/ActionRecord` Proposed (system session, `RecordedIn` the run) with the canonical arguments, a SHA-256 pin
  and the before-values read with the run's rights, after a run check (the run exists, was started by the token's user,
  runs as the agent and is open); the tool result names the `proposalId` and the tenant is unchanged. A confirm token
  (`octo_proposal`) runs only the pinned call: hash of the call checked before the mandate, owner, agent and tenant
  matched, open and unexpired, mandate still admitting it, entity not changed (ProposalStale), one atomic state change
  (single use), then Executed or Refused (MissingRights, ExecutionFailed). Its exchanged token is never cached. The
  mandate log line names the agent's own client (from `act`) apart from the presenting client. Never stored (the
  `ProposeRequired` refusal stays): a tool with a secret parameter (read from its schema: every parameter whose
  description starts with `SENSITIVE:`, so new tools are covered; the pipeline definition and input stay proposable,
  decided 2026-11-30), a write of a Secret attribute path in `entityData`, and a call that cannot be shown unambiguously
  (keys read whatever their casing, so `RtId` does not skip the stale check; keys differing only in casing refused), a
  call with a non-empty `clearSecretAttributes`, a call naming another tenant than the run's, and (AB#10273) an
  `import_runtime_model` call with inline `content` that no `runtimeModel` constraint admitted. A
  refused or expired proposal keeps its hash and metadata, its arguments are emptied (an executed one keeps them as audit); `outcomeSummary` is `Executed` or
  the redacted error text, never the tool's result; a failed outcome write after the call ran is retried once and
  logged, the result stays the call's. The transport refuses a token with both `octo_run` and `octo_proposal`. Docs:
  `docs/agent-tools.md`, "Proposals of interactive runs and confirm tokens".

- **The mandate guard keys on `act` (AB#5550, AB#6062).** A token whose `act` names an agent client of the token's
  tenant is judged by that agent's mandate, also a run-scoped delegated token (sub = user, `client_id` = the AI service's
  client, `act` = agent, `octo_run`): (i) the presenting client never counts as a caller with rights of its own (the AI
  service's cross-tenant trust never applies to a token with `act`); (ii) in a nested RFC 8693 chain the mandate applies
  when any actor is an agent; (iii) a malformed `act`, an `act` that names no agent of the tenant on a token with
  `octo_agent` (unknown actor or an agent of another tenant), and a delegated agent token without one `octo_run` are
  refused with `InvalidActor`, never read as "no act"; (iv) `client_id` and `act` naming different agents are refused
  with `ConflictingAgents`. The MCP endpoints admit the run-scoped delegated token, and `McpSessionContext` exchanges it
  through identity's agent exchange (roles = agent ∩ user, recomputed). Tokens without `act` and on-behalf-of tokens of
  service accounts that are no agent are unchanged. Needs octo-identity-services with AB#5550 (agent exchange of a
  run-scoped delegated token). Tests: `AgentMandateActRulesTests`, `AgentTokenExchangeTests`.

- **`set_client_mirror_roles` and `get_client_mirror_roles` (AB#9926).** The roles a client hands to its mirrors in every
  child tenant (`Client.SetMirrorRoles-1`, System.Identity 3.9.0). `set_client_mirror_roles` (McpRisk High) is a dry run
  unless `dryRun` is false; the response has one row per child tenant (outcome, markers such as `WOULD-ADD` / `ADDED`,
  `HAND-SET`, `ROLE-MISSING`, `DECLINED`, roles before and after) and a message naming the number of child tenants
  affected; a failed mirror and every refusal (`MIRROR_ROLE_NOT_ALLOWED`, `CLIENT_NOT_CONFIDENTIAL`,
  `MIRROR_ROLE_NOT_FOUND`, `CONCURRENT_CHANGE`, `METHOD_FORBIDDEN`, unknown client) come back as a failure.
  `get_client_mirror_roles` reads `Client.MirrorRoleNames`. A blank entry in `roleNames` is refused (never read as the
  clearing `[]`), a client id that is no path segment (`.`, `..`, `/`, `\`) is refused before any call, and an identity
  service without the method or the attribute is answered with "System.Identity 3.9 (the mirror role list)" on every
  path (`IdentityMethodCall.RunAsync(method, requirement)`). The method clients import `System.Identity-[3.9,4.0)`.
  **Requires identity services with System.Identity 3.9.0.** Tests: `ClientMirrorRolesToolsTests`.

### Fixed

- **`create_tenant starter=true` stays within the MCP call budget and resumes across calls (AB#10080, Feature
  AB#8452).** MCP clients cancel a tool call after 60 s; the starter waited up to 90 s for Communication and AI Services,
  and test-2 never enables AI by itself, so every call was cancelled before `enable_ai`. One call now spends at most 35 s
  on its steps (a step starts only while its reserve is left: `install_blueprint` 20 s, others 10 s) and otherwise
  returns progress, not an error: `isSuccess=true`, the new fields `inProgress` and `nextStep`, the remaining steps
  `pending`; the next call continues there. The tool waits only for the platform's Communication enable - bounded by 15
  reads, 45 s after the starter's `InstalledAt` (so across calls) and the budget - and enables AI Services itself at once
  when the platform has not. `create_tenant` + `provision_admin` and `enable_communication` + `deploy_defaults` run as
  units that a client cancel does not split. A resumed starter tenant whose Communication is on takes the platform path
  of `deploy_defaults` (wait for the controller up to 105 s after `InstalledAt`, a budget stop there is progress, then
  deploy what is still Undeployed), which replaces the earlier known limit for starter tenants; this includes a tenant
  the guard admits with a starter installed by hand (the order of Communication and starter is not visible). Only a
  tenant whose Communication was on when this call installed the starter keeps its sites as they are. The resume
  guard is unchanged.

- **`create_tenant starter=true` survives an expiring session token and resumes a tenant stopped at `provision_admin`
  (AB#10080, Feature AB#8452).** Before anything is created and again before `provision_admin` the caller's tokens must
  stay valid for 2 minutes: a stored session token is refreshed (`McpSessionContext.ForceRefreshSessionAsync`, also when
  the local clock still holds it valid), a request token the server cannot renew is refused before the tenant is created.
  A `METHOD_FORBIDDEN` `token-expired` answer of the provisioning refreshes the stored token once and retries at once;
  without a refreshable token it fails at once with a re-login message instead of 15 retries with the same token. The
  resume guard counts the platform's five base blueprints of every new tenant (`System.UI.TenantCockpit`,
  `System.UI.EntityForms`, `System.TenantMode`, `System.Identity.Bootstrap`, `System.Notification.Bootstrap`) as no
  installation, so a tenant left at `provision_admin` resumes after `provision_current_user_as_admin`; any further
  blueprint is still refused. The error text promises a resume only where the guard allows one.

- **`dry_run_pipeline` of an HTTP-triggered pipeline (AB#10015).** The tool description now says how a
  `FromHttpRequest@2` pipeline is dry-run (input = request body, the caller must be allowed to call the route) and
  `execute_pipeline` says such a pipeline runs only through its route; the run itself is fixed in the communication
  controller and the mesh adapter (AB#10015). `deploy_pipeline` and `dry_run_pipeline` append "the adapter may be
  re-registering after a CK model change, retry in a moment" to a "no live SignalR connection" / "did not answer" error
  (finding F7 of AB#8493); the adapter's restart itself is unchanged.

### Added

- **`create_tenant starter=true` (AB#9570, Feature AB#8452).** One call leaves a new child tenant app-ready: create, provision the calling user as administrator, install the newest `System.Ai.Starter` blueprint (brings `System.Ai.Builder`), then Communication and AI Services (order and steps: see the Feature AB#8452 entries below). `starterSteps` reports each step; a repeated call completes the remaining ones. Needs a user session: client-credentials callers and `scratch=true` are refused before the tenant is created. Requires `System.Ai.Starter` in the blueprint catalogs (octo-ai-services).
- **`create_tenant starter=true` gives the platform operator's starter tenant the default LLM cap (AB#9572).** New step `default_spend_cap` after `enable_ai`: when the parent is the system tenant it calls `IAiServicesClient.ApplyStarterDefaultSpendCapAsync` (the AI service sets the cluster's default cap once, from configuration, never changing an existing entry); for any other parent, or when the AI service refuses the caller, it is skipped with the reason and the tenant stays at key source None. Needs octo-sdk with AB#9572 (merge order: AB#8695 branch, then AB#8452).
- **`create_tenant starter=true` installs the starter first and lets the platform enable and deploy (Feature AB#8452).** New order: `install_blueprint`, then `enable_communication` waits for the platform's enable (AB#9578), `deploy_defaults`, `enable_ai`, `default_spend_cap`, `verify_ready`. The platform's enable makes the communication controller deploy the default site and Mesh Adapter; when the platform does not enable within the wait the tool enables itself (fallback) and the new step `deploy_defaults` deploys the site and adapter (only a fresh tenant's one site and one adapter, only what is Undeployed, never on a tenant that had Communication before the call).
- **`create_tenant starter=true` resumes only its own tenants and reports honestly (Feature AB#8452).** An existing `childTenantId` goes on only when an earlier starter call can have left it so: the caller already reaches it, and `System.Ai.Starter` is installed with no parked site (Communication on, or no site), or the tenant has no blueprint installation and no deployment site; any other existing tenant (also one parked with `disable_communication`) fails at `create_tenant` with "exists" and nothing is changed. `deploy_defaults` applies the controller's rule (exactly one Cloud site hosting exactly one workload, an adapter), read from the tenant repository. `verify_ready` also fails when the default site or adapter is Undeployed or in Error and names the adapter and LLM cap state; without a cap the message says the tenant is not app-ready for LLM use. The waits take the request's cancellation token. `starterBlueprintId` must name a `System.Ai.Starter` blueprint.
- **`create_tenant starter=true` claims app-ready only with an open LLM gateway (Feature AB#8452).** When the AI service
  answers `exists` for the default cap, the tool now reads the kept entry: only a central-key cap above 0 counts as open; an
  explicit None or a cap of 0 makes the message say "NOT app-ready for LLM use".
- **`create_tenant starter=true` checks the ready state (AB#9573).** New last step `verify_ready`: the builder agent (`builder-agent`, enabled), its mandate (write mode Propose), its client `builder-agent-client` and the knowledge page `app-index` are there and readable for the caller in the new tenant. Needs System.Ai.Starter 1.1 (System.Ai.Builder 1.2).

- **Only the MCP endpoints accept agent tokens (AB#6054, security).** Both `MapMcp` routes are mapped by
  `MapOctoMcpEndpoints()` with `.AllowAgentTokens()` (octo-common-services); every other endpoint of this service and of
  every OctoMesh API refuses a token with `octo_agent` (`403 AgentTokenNotAccepted` where the token authenticates,
  `401` on hosts that validate the audience `octoAPI`). `Program.cs` calls `UseOctoAgentTokenRefusal()` before
  `UseAuthorization()`, so a controller policy (diagnostics) cannot answer first with a plain `403`. Needs the octo-common-services
  package of AB#6054. Docs: `docs/agent-tools.md`.
- **`get_ai_spend` and `set_ai_spend_cap` (AB#8690, new file `Tools/AiSpendTools.cs`).** Read (risk Low) and set (risk High,
  `confirm=true`, reason) the monthly LLM spend cap of the central-key LLM gateway through the AI service
  (`{tenant}/v1/aiSpend`, `system/v1/aiSpendCaps`). Setting and reading another tenant need a system-tenant session with the
  role `AiBudgetAdmin`; the AI service enforces it. Without `keySource` the tenant keeps its stored key source (`CentralKey` when it has none yet); `targetTenantId` must be one route segment (no `.`, `..`, `/`). Equivalent to octo-cli `GetAiSpend` / `SetAiSpendCap`.
- **Agent tokens reach the platform only through MCP (AB#9729 option A, Feature AB#6054, security).** `create_agent`
  gives the agent client the scope `octo_agent` instead of `octo_api` (System.Identity.Bootstrap 1.12.0), so its token
  opens no platform API. The transport admits `octo_agent` only on client tokens; `AgentMandateGuard` refuses it for a
  caller that is no agent of the token's tenant (`NotAnAgent`) and refuses an agent whose token lacks it
  (`AgentScopeMissing`: agent clients created earlier or seeded with `octo_api` must be switched to `octo_agent`). For every downstream call
  `McpSessionContext.ResolveAccessTokenAsync` exchanges the agent token for a five-minute `octo_api` token with `act` =
  the agent client id, through the new confidential client `octo-mcpServices-agent-exchange` (registered in every tenant
  with `Mcp:AgentExchangeClientSecret`, fingerprint for rotation; identity data version 4). No secret means no client,
  no exchange and every downstream call of an agent refused. An agent never acts in another tenant. Needs
  octo-identity-services with the agent exchange (same Feature). The exchange validates the identity service's TLS
  certificate (development override `Mcp:AgentExchangeAcceptAnyServerCertificate`); only the two MCP endpoints admit
  agent tokens, the diagnostics and file-transfer controllers do not. Details: `docs/agent-tools.md`.
- **Agents never administer identity and read no MCP resources (AB#9729, Feature AB#6054, security).**
  `AgentMandateGuard` refuses every tool of the identity administration (clients, secrets, API scopes and resources,
  roles, users, groups, identity providers, mappings, rules, cross-tenant grants, overlays, admin provisioning), the
  agent tools, the tenant dump/restore and secret maintenance tools and the LLM spend cap tools for an agent caller with `ForbiddenForAgents`, whatever its grants or roles, so an agent cannot add
  `octo_api` or roles to its own client, take over the exchange client or create a client outside the check. A new
  `resources/read` filter refuses agents (enabled or not) and `octo_agent` tokens of non-agents; users and other
  clients are unaffected. The Bot helper refuses a foreign tenant for an agent caller as well (`AgentOtherTenantError`).
- **System.Ai 4.13.0 for the agent runtime (Feature AB#6054).** The agent tools need System.Ai 4.13.0 or later: it adds
  the channel-only `writeAccess` of `Agent` and `Mandate` to `AgentTrigger`, `Run` and `ActionRecord` (octo-ai-services#88);
  4.12.0 leaves these three types writable by every tenant administrator. `docs/agent-tools.md`.
- **`validate_blueprint` validates a blueprint draft without installing it (AB#9371, Feature AB#8451).** Inline
  `files` (blueprint.yaml and the seed files, 1 MiB / 2000 files like `validate_ck_model`) or a `transferId`; staged as a
  zip and sent to the asset repository's `POST {tenantId}/v1/blueprints/validate` (SDK `ValidateBlueprintAsync`), which
  runs the engine's shared validator of `octo-bpm validate` and the install path, including the CK dependency ranges
  against the CK model catalogs. Findings with stable codes 149-167 (`code`, `level`, `file`, `modelId`, `message`),
  bounded to 100 (`totalFindings`, `truncated`). Risk Low, on the reading allow list (a Propose agent may run it). Needs
  an asset repository with AB#9371.
- **`preview_blueprint_uninstall` shows what an uninstall would delete and keep (AB#9034, Feature AB#8451).** Dry run
  over the SDK preview of AB#8966: DeletedEntities (with TenantOwned), TenantOwnedKept (with Reason and ReferencedBy),
  cascaded dependencies and blocking dependents; lists cut at 200 entries (DeletedCount/KeptCount stay complete). Risk
  Low, on the reading allow list. It never calls the uninstall: an asset repository without the preview route gives
  ErrorCode `BlueprintUninstallPreviewUnsupported`, an answer that is not a dry run `BlueprintUninstallPreviewNotDryRun`.
  Needs the tenant role DataModelManagement like the preview route. `blueprintName` must be one path segment (ASCII
  letters, digits, `.`, `-`, `_`, not `.`/`..`), else ErrorCode `InvalidRouteSegment` before any call: the SDK puts
  it into the POST route unescaped.
- **`validate_ck_model` and `import_ck_model` refuse only with engine catalog numbers (AB#8502).** An inline draft over
  the limit is message 148 (`CkModelInlineDraftTooLarge`, parameter `detail`) instead of 9005; the asset repository and
  the engine report an unreadable draft as 147, a dependency that cannot be resolved as 146 and a system reference
  mismatch as 145 instead of 8492 with a `reason` parameter. README and `docs/file-transfer.md` list the numbers.
- **`validate_pipeline_definition` caps its error list (AB#9731).** At most 50 entries in `Errors`; `TotalErrorCount`
  has the full count and `ErrorsTruncated` says when entries were left out, so an invalid draft with hundreds of findings
  cannot flood the caller's context. Keywords and codes unchanged.
- **`get_ck_catalog_model_types` reads a catalog model version without importing it (AB#9370, Feature AB#8451).** Types
  with attributes and associations, association roles and enums of e.g. `Basic-2.7.0`, filtered and paged (take ≤ 50),
  so an agent reuses public kits before it builds its own model. Risk Low, on the reading allow list of the mandate
  check (Propose agents may call it). ErrorCodes `CkCatalogNotFound`, `CkCatalogModelNotFound`, `InvalidCkModelId`,
  `CkCatalogModelTypesUnsupported` (asset repository without the route). Needs octo-sdk and octo-asset-repo-services
  with AB#9370. `catalogName` and `modelId` are required and must each be one path segment (`InvalidRouteSegment`).
- **Write mode `Propose` enforced as "no change without a proposal" (AB#9730, Feature AB#8451, security).** Until the
  proposal flow exists (AB#8461/AB#8480), the mandate check refuses every tool that is no reading tool (exact allow
  list `AgentMandateGuard.ReadingTools`, Low risk) for a mandate whose `WriteMode` is not `Direct` (Propose or no value)
  with `ProposeRequired`. The seeded builder agent keeps its read and validation tools; `import_ck_model`,
  `dry_run_pipeline` and `deploy_pipeline` are refused. Protocol tests with the builder's seeded mandate prove
  `ToolNotGranted` for identity and tenant tools. `docs/agent-tools.md`.
- **Static mandate check of agent tool calls (AB#9729, Feature AB#6054, security).** A `tools/call` filter
  (`AgentMandateFilter`) refuses a call of an agent's client (its `ServiceAccountClientId`, token tenant only) that its
  mandate does not cover: `AgentDisabled`, `ToolNotGranted`, `RiskAboveCeiling` (grant `MaxRisk`, absent = Low, or the
  mandate's ceiling) and `MandateUnavailable` (fail closed: lookup error, ambiguous agent or mandate, missing tenant). The
  tool does not run; other callers are not affected; no cache. The writing agent tools refuse every agent caller
  (`AgentCaller`, replaces `SelfModification`) and write on the channel `System.Ai/AgentAdministration`, the only way
  System.Ai 4.12.0 admits writes of `Agent` and `Mandate` (generic entity tools and GraphQL are refused by the engine).
  `docs/agent-tools.md`.
- **Agent tools (AB#8454, Feature AB#6054).** `create_agent`, `update_agent`, `set_agent_enabled` (Medium risk),
  `list_agents` and `get_agent` (Low) manage the System.Ai `Agent` and `Mandate` (System.Ai 4.12.0) of a tenant and the
  agent's service-account client in the tenant identity (System.Identity CK methods). Grants must name tools of this
  server (`UnknownTool`), stay at or below the risk ceiling and default to a narrow mandate (no grants, Low, budget 0,
  Propose). The writing tools need a tenant administrator (`TenantManagement` or `UserManagement`, else
  `NotTenantAdministrator`) and refuse agent callers (`AgentCaller`, AB#9729). Entities are written with the
  caller's session before the client is created; a failed identity step removes them again. The client secret is never returned. `docs/agent-tools.md`.

### Changed

- **AB#9060 — archive write tools run the System.StreamData methods.** `activate_archive`, `disable_archive`,
  `enable_archive`, `retry_archive_activation`, `delete_archive`, `add_archive_column`, `freeze_rollup_archive`,
  `unfreeze_rollup_archive`, `rewind_rollup_watermark` and `backfill_rollup_archive` call the CK methods of
  `System.StreamData` (generated from `System.StreamData-[1.30,2.0)`) on the tenant client instead of the REST endpoints;
  names and parameters are unchanged. The lifecycle and column tools run on the client of the archive's
  concrete type (one GraphQL read of its type first). `backfill_rollup_archive` starts `BackfillFromSource-2`, waits up to 30 s
  and returns the job the operation names (Pending or Running, or the final job) or the no-op; its response gains
  `isNoOp` and `operationId` (a null `job` alone no longer means no-op: with `isNoOp=false` the backfill runs in the
  background without a job id yet). A refusal comes back as `CODE: message (params)`. **Requires a tenant with
  System.StreamData 1.30** (no REST fallback) and the role `StreamDataAdmin`, as the REST endpoints did. The reads, the
  rollup check/repair and the stream data switches stay REST.

- **No routed `ExecutePipelineRequest` command client (AB#7465).** The service no longer registers it: only the
  communication controller publishes that request, and `execute_pipeline` runs the controller's `Pipeline.Execute`
  method. An architecture test keeps the registration out. No behaviour change.
- **Dependency pass (AB#9613, Feature AB#9579).** Third-party NuGet packages raised to their newest version on the .NET 10 line: ModelContextProtocol.AspNetCore 2.4.0, NLog.Web.AspNetCore 6.3.0, OpenTelemetry.Exporter.InMemory 1.21.0 (test), Moq 4.21.0, FluentAssertions 8.11.0, xunit.v3 4.0.3, xunit.runner.visualstudio 4.0.1, Microsoft.NET.Test.Sdk 18.12.0, coverlet.collector 10.1.1. Runtime-aligned packages stay on 10.0.15; the 11.0.x line moves with AB#9580. No behaviour change.
- **Communication wave 3: the communication write tools run a CK method of System.Communication.** `deploy_pipeline`,
  `execute_pipeline`, `dry_run_pipeline`, `set_pipeline_debug`, `move_pipelines`, `deploy_data_flow`, `undeploy_data_flow`,
  `deploy_triggers`, `undeploy_triggers`, `undeploy_deployment_site`, `deploy_workload`, `undeploy_workload`,
  `update_workload_chart_version` and `cancel_queued_execution` call the generated method clients
  (`construction-kits.yaml`: `System.Communication-[4.19,5.0)`) instead of the REST methods of
  `ICommunicationServicesClient`; the reads stay on REST. Tool names, parameters and response fields are unchanged.
  - **Requires communication controller services with System.Communication 4.19; roll them out before this MCP version.**
    There is no REST fallback: a method the controller does not offer is reported as `IsSuccess=false` with the needed
    version; nothing is changed.
  - **The tools need the role `CommunicationManagement`** (the REST endpoints accepted every `octo_api` caller); a caller
    without it gets `METHOD_FORBIDDEN`.
  - Refusals are reported as `CODE: message (params)`; a malformed runtime id is refused before any call. A workload is
    addressed through the client of its concrete type (`ckTypeId` read first, element version ignored).
- **Identity wave 2: every identity write tool runs a CK method of System.Identity.** Groups, roles, clients (create,
  update, delete, roles, groups, overlays, mirrors), API scopes, API resources, client and API resource secrets, identity
  providers, e-mail domain group rules, external tenant user mappings and admin provisioning call the generated method
  clients (`construction-kits.yaml`: `System.Identity-[3.8,4.0)`) instead of the REST methods of `IIdentityServicesClient`;
  the reads stay on REST. Tool names, parameters and response fields are unchanged.
  - **Requires octo-identity-services with the wave 2 methods (System.Identity 3.8); roll out identity before this MCP
    version.** There is no REST fallback: a method the identity service does not offer is reported as
    `IsSuccess=false` with the needed identity version (and, for the secret-carrying tools, the bus switch
    `Methods:Identity:EnablePasswordMethods`); nothing is changed.
  - Refusals are reported as `CODE: message (params)` (`METHOD_FORBIDDEN`, `METHOD_VALIDATION_FAILED`, declared errors such
    as `GROUP_CYCLE`); `create_external_tenant_user_mapping` keeps its `errorCode` values. Declared errors the REST
    endpoints treated as done (member already in / not in the group, child group already in / not in the group, removing a
    role a client does not have) stay a success.
  - Secrets: the secret generated by `create_client_secret` / `create_api_resource_secret` appears only in
    `clearTextSecret`; `secretValue` is the stored value as before. `clientSecret` and `valueEncrypted` are sent in the
    method call and are redacted from every error text; the update and delete secret tools still echo the given
    `valueEncrypted` in `secretValue`, as before.
  - **Breaking: `create_client_secret` and `create_api_resource_secret` require `confirm=true`** (decided for this
    change: a tool whose result carries a secret asks for confirmation, as `reset_user_password`). A call without it is
    refused before anything is created.

### Security

- **AB#8454** — A failed `create_agent` keeps nothing: when any step after the entity write fails or throws (identity
  error, transport error of `SetRoles`, failed read-back) the created client, agent and mandate are removed again.
  `enabled: false` now also creates the service-account client disabled (before, the client was always enabled).
- **AB#6988** — The file-transfer endpoints are no longer anonymous and the transfer id is out of the URL. **Breaking for
  HTTP clients of `/file-transfer/*`.**
  - `PUT /file-transfer/upload` and `GET /file-transfer/download` require the creator's bearer token (same policy as
    the MCP transport: no or invalid token 401, missing platform API scope 403) or the one-time transfer key below.
  - The id travels in the request header `X-Transfer-Id`; the routes `/file-transfer/{upload,download}/{id}` are removed
    (404) and the query is not read, so access logs and span attributes (`url.*`, `http.route`) no longer carry it.
    Error responses and log lines do not echo it.
  - An entry is served only to the principal that created it (`McpCallerPrincipal.TransferOwnerKey`: same user and
    tenant, or same client id and tenant, so a mirrored client of another tenant is refused); anyone else gets 404, like an unknown id. An entry or caller without a principal matches
    nobody. The tool side keeps its session binding and checks the same owner key, so a mirrored client of another
    tenant cannot consume or cancel the upload through a tool either.
  - The first PUT claims the upload slot atomically: a concurrent second PUT gets 409; a failed or aborted PUT ends the
    reservation and deletes the partial file (a new `prepare_file_upload` is needed).
  - `prepare_file_upload` and every download-producing tool (`dump_tenant`, `export_archive_data`,
    `export_runtime_model_by_query`, `export_runtime_model_by_deep_graph`, `export_runtime_graphql_sdl`, `download_file`)
    return the path without the id plus the new field `transferIdHeader`; their messages name both headers.
  - **One-time transfer key** for clients without the raw access token of their MCP connection: `prepare_file_upload`
    and every download-producing tool also return `transferKey`, `transferKeyHeader` (`X-Transfer-Key`) and
    `transferKeyExpiresAtUtc`. The endpoints accept the creator's bearer token **or** the key. The key is 256 random
    bits, stored only as a hash, bound to the transfer, its direction, the creator's principal and tenant, valid
    `Mcp:FileTransferKeyLifetime` (default 5 minutes, at most 10, checked at start) and spent atomically on first use.
    A missing, wrong, expired, used, foreign or wrong-direction key, or a key presented with the token of another
    principal, gets 401 with one identical body.
  - A client-credentials token without `tenant_id` can no longer own a transfer: the tools refuse to create one and the
    endpoints refuse it (fail closed).
  - Fixed: under load an aborted download could be deleted as if it had been delivered (Kestrel discards writes after
    an abort and cancels `RequestAborted` late); the delivery is now also checked on the response pipe's flush result.
  - Known limitation: no per-caller disk quota yet.

### Added

- **`import_ck_model` accepts the draft inline, the same way `validate_ck_model` does.** Pass exactly one of `transferId`
  (upload, unchanged) or `files` (name/content pairs relative to `ConstructionKit/`, the source folder or one compiled model;
  1 MiB / 2000 files, over the limit `InlineDraftTooLarge` / message 9005). An MCP-only client without an HTTP client can now
  validate and import a draft without the upload PUT. A source draft is compiled by the asset repository's `ImportCk` as an
  uploaded source zip is; on `CK_MODEL_COMPILE_FAILED` the response now carries the findings in `errors`/`warnings`
  (`messageNumber`, `level`, `file`, `elementPath`, `message`), also for an uploaded source zip, and nothing is queued. Risk
  level stays Medium; the upload remains the path for larger drafts. The response type is `CkModelImportResponse`
  (`JobStartedResponse` plus `errors`/`warnings`).

- **New tool `invoke_ck_method(ckTypeId, methodId, rtId?, parameters?, idempotencyKey?, tenantId?)`**: calls one method of a
  CK type (an app method such as a booking) through the tenant's GraphQL endpoint with the caller's own token, so the
  method gateway of the asset repository (method roles, `allowSelf`, scopes, target, parameter validation) decides exactly
  as for a GraphQL caller. A refused call returns `methodError` with the same `code`, `parameters` and `details` a GraphQL
  caller reads from `errors[].extensions` (e.g. a declared `CONCURRENT_CHANGE`, or `METHOD_FORBIDDEN`), plus `declared`.
  Risk **Medium** (write), like the generic CRUD write tools. Refused before any call: methods of System models (they have
  dedicated tools), knowledge page types, methods with a sensitive result or parameter, an abstract or unknown type or
  method, malformed or oversized (256 KiB) parameters, a malformed `rtId` or idempotency key. Known limitation: no MCP
  tool reads CK operation results yet (asynchronous methods return the operation handle). See
  `docs/ck-method-clients.md`.

- **AB#9182** — New tool `refresh_blueprint_catalogs(catalogName?)`, the MCP mirror of octo-cli `RefreshBlueprintCatalogs`:
  forces a refresh of all blueprint catalog caches of the asset repository, or of one catalog, and returns the result per
  catalog (`Refreshed`, `Skipped`, `Failed` with message) plus the three counts. A failed catalog does not stop the others
  but makes the call report `isSuccess: false`; an unknown catalog name answers `errorCode: CatalogNotFound`, a name with characters other than ASCII letters, digits,
  `.`, `-`, `_` is refused before the call (the SDK puts it into the path unescaped); without the
  tenant role `DataModelManagement` the call fails with `DataModelManagementRequired`. Risk Medium (like
  `refresh_ck_catalogs`). The description names what a refresh does not fix: the per-replica cache (bug AB#9169, a
  second refresh may be needed on multi-replica installations) and the CDN delay of up to 10 minutes after a GitHub Pages
  deploy. Agents no longer need a pod restart to see a freshly published blueprint.
- **AB#9188** — The AI service's MCP service client is trusted for cross-tenant service calls by default. New option
  `Mcp:AiServiceClientId` (`OCTO_MCP__AISERVICECLIENTID`, default `octo-ai-adapter`); `ConfigureTenantAuthorizationOptions`
  appends it to `TenantAuthorization:CrossTenantServiceClientIds` after the section is bound (operator entries stay, no
  duplicate, a `*` pattern is refused at startup, empty switches it off). The AI service's system-tenant token now
  reaches `/{tenantId}/mcp` of every AI tenant without a per-cluster value; any other client's foreign-tenant token is
  still refused with 403. `AiServiceClientTenantGuard` binds the entry to the system tenant: a client of the same id
  created in another tenant gets 403 on foreign tenant routes (client ids are unique per tenant only).
- **AB#9148** — Knowledge clients may rely on the descriptions of this server's own tools. `answeringRules` gains a
  third rule (`KnowledgeConventions.ToolRule`): the description of one of this server's tools is a source when the
  answer recommends or uses that tool, cited as `[tool:<name>]` (e.g. `[tool:add_client_to_role]`). Page citations still
  need `knowledge_get`; the sentence `No knowledge page answers this question.` is unchanged and applies only when
  neither a page nor a tool answers (then nothing is cited). The server instructions, the prompt
  `octomesh-knowledge-first`, the built-in default conventions, the no-match message and the `knowledge_search`
  description say the same.
- **AB#9088** — Stricter answering rules for knowledge clients. `knowledge_search` results carry the new field
  `answeringRules` (a code constant, not tenant-writable, applies whatever the schema page's conventions say): cite only
  pages opened with `knowledge_get` for this answer, and when no opened page answers reply with exactly
  `No knowledge page answers this question.` and cite no page. The server instructions, the prompt
  `octomesh-knowledge-first`, the built-in default conventions and the no-match message carry the same rules. Existing
  fields are unchanged.
- **AB#9087** — Knowledge first. The MCP `initialize` result carries `instructions` (a code constant, not tenant-writable):
  for questions on how to build, administer, deploy or diagnose on OctoMesh call `knowledge_search` first, read pages with
  `knowledge_get`, cite `[slug]`, follow the returned answering conventions; it lists the area index pages `admin-index`,
  `app-index`, `pipeline-index`, `deploy-index` and `diagnose-index`. New MCP prompt `octomesh-knowledge-first` (argument
  `question`) wraps a question with these steps. `knowledge_search` gets the new field `builderKnowledgeHint` when the
  tenant has no Skill page (blueprint `System.Ai.Builder` not installed; opt-in via `InstallBlueprint -b
  System.Ai.Builder-<version>` or `install_blueprint`); existing fields are unchanged. When the listed or matched pages
  hold no Skill page, one query for a single page of kind Skill decides (independent of the tenant's page count). Server options and capabilities are
  registered through `McpServerSetup` (host and protocol tests).

### Fixed

- **AB#9189 (security, P1)** — A client-credentials token of one tenant can no longer read or write another tenant's
  runtime data through the direct-engine tools. The in-tool tenant gate (`RuntimeSecurityContextResolver`) exempted every
  service token (no `sub`) and acted for whatever tenant the tool parameter `tenantId` named, on `/{tenantId}/mcp` (the
  parameter wins over the route) and on the tenantless `/mcp`. A service token now needs the exact tenant match
  (`tenant_id` = target tenant) like a user token; a token without `tenant_id` is denied. The only cross-tenant pair is
  the AI service client (new option `Mcp:AiServiceClientId`, `OCTO_MCP__AISERVICECLIENTID`, default `octo-ai-adapter`,
  exact id) with a token of the system tenant (`System:SystemTenantId`); the same id from any other tenant is denied.
  Every service-token decision is logged (client id, token tenant, target tenant, outcome, reason; denials at Warning)
  and counted in `octo.tenant_auth.mcp_service_token_decisions{outcome,reason}`. Tenant-bound callers (AI worker,
  mesh-adapter node, per-tenant agent clients) are unaffected.

- **AB#9165** — `knowledge_search` ranked broad overview pages above the specific page and gave no sign when the pages
  missed what a question was about (M1 live eval 1.1.2 on m1-e2e: "build an HTTP API for my app" listed
  `app-http-api-pipelines` 13th; q20 "AWS Lambda" cited `deploy-index` and `deploy-promotion`).
  Ranking: function and filler words (for, how, the, ago, something, number words, ...) are no longer query words
  when the query has others, the slug counts as a field (weight 3), every query word the title or slug names adds a
  bonus of 15, and the stemmer reduces the plural of three-letter acronyms (APIs -> api). Each listed page now carries
  `matchedTerms`; the response carries `unmatchedTerms`, the query words no searchable page contains (any kind or
  status, Rejected only when asked for). When one of them is a content word, the message says the pages match only
  the other words and, if the question is about the missing ones, to reply with exactly
  `No knowledge page answers this question.` - unless a page or one of this server's tools answers it; a part they
  answer stays answered, a name of the user's own app or tenant is no reason by itself. Stop words, manner adverbs
  ("instantly") and typos (6+ letters, one edit away from a page word) do not count, and each counted word is searched
  on its own first, so a page outside the 200-page preselection that contains it removes it. `answeringRules` is
  unchanged.
  Offline evidence against the eval tenant's pages (builder blueprint + eval corpus) and two forms of every eval
  question - the queries the model sent in the live eval 1.1.2 and the whole question text (fixture in the tests):
  an expected page in the top 3 for 38 of 38 answerable forms (was 34), top 1 for 31 (was 21); 0 no-answer hints on
  the 38 answerable forms; the hint on all 5 no-answer question texts and on 8 of 9 recorded no-answer queries (not on
  "Refinery Studio Wi-Fi network", q23, whose words are all on some page).

- **AB#9114** — `knowledge_adopt_platform_updates` (and the `knowledge-platform-updates` pipeline that calls it) adopted
  only one page per run: every further page was skipped with `Failed: Session already started.`, because all pages
  shared one session and a session carries exactly one transaction. Each page is now adopted in its own session and
  transaction, so one run switches every unedited page. A run that fails part-way (a session cannot be opened) answers
  with the error and still lists the pages it already switched.

- **AB#9103** — An edited knowledge page lost its platform update silently: the tenant's edit took the key `<slug>@2`,
  the blueprint update shipped its own `<slug>@2`, and UpdateBlueprint kept the tenant entity under the shared key
  (found by the local M1 verification, System.Ai.Builder 1.0.0 -> 1.1.0). Versions written by the knowledge tools are
  now keyed `<slug>@t<n>` (decision Odin 2026-11-16); `<slug>@<n>` belongs to the blueprint. `VersionNumber` stays one
  sequence; version lookups by number read both keys (`KnowledgePages.VersionNames`, `FindVersionAsync`); a shared
  number names the Blueprint version for `knowledge_get` / `knowledge_restore_version` and in `RestoredFromVersion`
  chains, the tenant version for the current version and `BaseVersion`; `knowledge_get` and `knowledge_restore_version`
  take `tenantVersion: true` to name the tenant one. Existing tenant versions keep their plain key (no migration), so a
  blueprint version with the number of such an old tenant version is still held back - only test tenants have them.

- **AB#9023** — `validate_pipeline_definition` reported `nodeCount: 0` for pipelines without a root `nodes` array. It now
  counts every node: the root `triggers`, `transformations` and legacy `nodes` lists and the node lists nested in control
  nodes (`transformations` of ForEach, If, Group, ...; `cases[].transformations` and `default` of Switch). Arrays inside a
  node's own data are not counted. The rest of the result is unchanged.

- **AB#9015** — `validate_pipeline_definition` leaked the adapter's composite pipeline schema on every call. JsonSchema.Net
  registers each schema it builds in the process-wide `SchemaRegistry.Global`; the composite schema has no `$id`, so every
  build got a new random base URI and stayed there for the life of the pod (measured in a test: 100 calls with a 0.7 MB
  schema retained ~680 MB). The MCP pod on test-2 was OOM-killed at its 512 MiB limit during agent runs. The schema is now
  built into a per-call registry (`PipelineSchemaCompiler`) and is collected after the call; `PipelineSchemaCompilerTests`
  guards it (no global registration, 40 repeated calls retain < 20 MB).

### Changed

- **AB#9088** — `knowledge_search` leaves pages whose current status is Rejected out of results and the index unless the
  `status` filter is `Rejected`; `knowledge_get` still reads them by slug. Cause: three file-back Drafts set to Rejected
  on kb-test2 still ranked #1, #2 and #5.
- **AB#8418** — `create_user` and `reset_user_password` call the CK methods `System.Identity/User.CreateUser-1` /
  `User.ResetPassword-1` through the generated `RtUserMethodClient` instead of the REST endpoints. Names, parameters and the
  response shape are unchanged; `reset_user_password` still needs `confirm=true`. Refusals come from the server as
  `"{Code}: {message} [detail codes]"` — the failed rules of a `PASSWORD_POLICY_VIOLATION` arrive only as detail codes (`USER_ALREADY_EXISTS`, `USER_NAME_RESERVED`, `PASSWORD_POLICY_VIOLATION`,
  `SHADOW_USER_PASSWORD_NOT_ALLOWED`, `METHOD_FORBIDDEN`, `METHOD_TARGET_NOT_FOUND`). No REST fallback: a server without the
  method gets a message naming the needed identity version (3.5.57 / 3.5.52 with `Methods:Identity:EnablePasswordMethods`).
  The password parameters are described as `SENSITIVE`, never echoed (error texts are scrubbed), and the new
  `McpPayloadLogFilter` keeps the SDK's Trace-level JSON-RPC payload logging (tool arguments) out of the service log.
  The error texts of the user tools (`get_users`, `create_user`, `update_user`, `delete_user`, `reset_user_password`,
  `add_user_to_role`, `remove_user_from_role`) also pass the new `ErrorTextRedactor`: a developer exception page a service
  answered with (header section with `Authorization`), bearer tokens and JWTs are removed before the text reaches the client.
  `AddMcpPayloadLogFilter` also adds its rule per logging provider, because the provider rule `UseNLog()` adds for
  `NLogLoggerProvider` would otherwise win over the category rule and let the Trace payloads reach NLog.

- **AB#8904** — the entity query tools page and refuse unbounded loads (Feature AB#8793). They read the tenant database
  directly, so the asset-repo API guard (AB#8898) never sees them. `query_entities`, `query_entities_simple`,
  `navigate_associations`, `get_association_tree` (root entities) and `execute_runtime_query` (`RtSimpleRtQuery`) used to
  load every matching entity when no limit was given. Now: without a page size the engine gets take = 100
  (`DynamicTools:DefaultQueryLimit`); a page size above 1000 (`DynamicTools:MaxQueryResultLimit`) is refused with an error
  that names the limit, before any engine query runs (never silently capped); a page size below 1, a negative skip or a
  skip whose next page would overflow an int is refused too. New arguments: `skip`/`take` on `navigate_associations`,
  `rootSkip`/`rootTake` on `get_association_tree`.
  Every result carries a `paging` block (`skip`, `take`, `defaultTakeApplied`, `maxTake`, `returnedCount`, `hasMore`,
  `nextSkip`, `hint`); the tool descriptions state default, maximum and how to page. `MaxQueryResultLimit` can be lowered
  but not raised above 1000 (`DynamicToolOptions.MaxPageSize`): a higher value is ignored, logged at startup and reported
  by the health check (Degraded). Behaviour change for MCP clients: a call without a limit returns at most 100 items plus
  the paging hint. Unchanged: `query_entities_aggregation` / `query_entities_grouping` (aggregates, no entities; pinned by
  their `PassesNullPagingToEngine` tests) and the children per level of `get_association_tree`. Tests:
  `Tools/RuntimeQueryPagingTests`.

### Added

- **AB#9005** — `validate_ck_model` accepts the CK model draft inline, so an MCP-only client (e.g. a `claude -p` builder
  agent) validates it in one call without `prepare_file_upload` and an HTTP PUT: `files` (name/content pairs relative to
  `ConstructionKit/`), up to 1 MiB of UTF-8 content and 2000 files. Exactly one of `transferId` and `files` is given; the
  result contract (AB#8492) is unchanged. Over the limit the call is refused with `errorCode` `InlineDraftTooLarge` and an
  error with `messageNumber` 9005 that points to the upload path. No base64 zip parameter: binary payloads stay on the
  file-transfer endpoints. Authentication is checked before the draft is staged; the draft becomes an owner-only temporary
  zip that is deleted when the call ends (no process-wide state, AB#9015); file names with `..` or absolute paths and
  duplicates are rejected. Risk stays Low.

- **AB#8780** — platform updates of Blueprint knowledge pages (System.Ai 4.10.0). A blueprint update brings new
  `KnowledgePageVersion` entities but never refreshes an existing page (AB#8778). New tools:
  `knowledge_list_platform_updates` (read), `knowledge_adopt_platform_updates` (medium risk, `runRef` required) and
  `knowledge_dismiss_platform_update` (medium risk). Unedited pages (current version is a Blueprint version: author
  `blueprint:…` and the engine's `rtBlueprintSource` stamp) are switched to the newest Blueprint version without a new
  version: content and status from that version, `CurrentVersion`, `BlueprintVersion`, `AdoptedByRun` = `runRef`,
  `LinksTo` follows the version's `DeclaredLinks` (absent = unchanged). Edited pages are never changed; they are listed as
  `Available` (the lint's `PlatformUpdateAvailable`) until a person restores the version or dismisses it
  (`DismissedBlueprintVersion`). `knowledge_write_lint_report` accepts the kind `PlatformUpdateAvailable` (key 6) on
  tenants with System.Ai 4.10.0. A page whose content differs from its current Blueprint version (direct edit by a
  signed-in user) counts as edited; discovery is paged and batched. Tests in `Tools/KnowledgePlatformUpdateToolsTests`
  and `Tools/KnowledgeLintToolsTests`.

### Fixed

- **AB#8860** — The test build compiles again against an SDK that marks `IIdentityServicesClient.CreateUser(UserDto)` and
  `ResetPassword(string, string)` `[Obsolete]` (octo-sdk #113): the assertions in `UserManagementToolsTests` that check the REST
  methods are *not* called suppress CS0618 locally with `#pragma warning disable/restore`. No product code changed.

- **AB#8780** (reopen, kb-test2 2026-11-12) — an edited page no longer hides a Blueprint version it never saw. The rule
  compared version numbers and arrival times, so an edit written on `@1` after `@2` arrived reported nothing and the
  `@2` content was lost silently. `KnowledgePlatformUpdates.Decide` now walks the ancestor chain of the current version
  (`BaseVersion`, `RestoredFromVersion`, root `@1`); every Blueprint version outside it (and above the dismissed one) is
  reported as `Available`. Page writes record `BaseVersion` on tenants with System.Ai 4.11.0; older versions without it
  end their chain (safe direction: a finding). Unedited pages are adopted as before.
- **AB#8780** — the answering conventions of `knowledge_search` fall back to the newest Verified version of
  `knowledge-schema` the tenant approved or adopted while the page is Draft (an MCP edit not yet verified), instead of
  the built-in default; a Blueprint version counts only in the ancestor chain of the current version (never an unadopted
  or superseded seed), a newer Rejected version still gives the default. Version histories are read page by page; a chain longer than 200 steps marks the scan `Truncated`.
- **AB#8780** — a page write (`knowledge_upsert_page`, `knowledge_restore_version`, `knowledge_set_status`) takes the next
  free version number of the page instead of `CurrentVersion + 1`. A blueprint update brings versions above the current
  one (`<slug>@<n>`), and the versions of a deleted page stay; the old rule wrote a second version with the same name.

### Security

- **AB#8575** — the knowledge write tools (`knowledge_upsert_page`, `knowledge_link`, `knowledge_set_status`,
  `knowledge_restore_version`) open their caller session on the trusted write channel `System.Ai/KnowledgeTools`
  (`KnowledgePages.WriteChannel`, `RtSecurityContext.WithWriteChannel`). System.Ai 4.8.0 restricts writes of
  `KnowledgePage` and `KnowledgePageVersion` to signed-in users and this channel (`writeAccess`, engine AB#8574), so the
  tools keep writing for every caller (content guard, versioning, no Verified), while a client-credentials token that
  writes those types directly via GraphQL, REST or ImportRt is refused by the engine with message 144. The read tools
  get no channel; the session still acts for the caller (roles, data permissions, author). Tests in
  `Tools/KnowledgeToolsTests` (`WriteTools_OpenTheirSessionOnTheKnowledgeToolsChannel_ForTheCallerItself`,
  `ReadTools_NeverOpenTheirSessionOnTheChannel`, `WriteChannel_IsTheChannelOfTheSystemAiWriteAccessBlock`).

### Fixed

- **AB#8580** — the `VerifiedNotAllowedOverMcp` refusal of `knowledge_set_status` names the page and the tenant of the
  call in its octo-cli command (`octo-cli -c SetKnowledgePageStatus -s <slug> -st Verified -tid <tenant>`, tenant
  resolved like the tool resolves it, without opening it; the placeholder stays when it cannot be resolved or is not a
  plain tenant id, so no caller text reaches the copy-paste command), so a person
  following it no longer verifies the page in whatever tenant octo-cli is set to. `knowledge_search` scoring counts
  literal hits only on whole words: a query word inside another word ("use" in "because", "run" in "truncate") is no
  hit, so a page the text index preselected without the word is dropped. Tests in `Tools/KnowledgeToolsTests`.
- **AB#8717** — the build failed with CS0419 (ambiguous cref) after the engine added a second
  `RtSecurityContext.ForUser` overload (AB#8574); the XML doc comment in `RuntimeSecurityContextResolver` now names the
  two-parameter overload it means.

### Security

- **AB#8702** — the content guard of knowledge writes also refuses GitHub tokens (`ghp_`, `gho_`, `ghu_`, `ghs_`, `ghr_`,
  `github_pat_`), AWS access key ids (`AKIA…`, `ASIA…`) and credential assignments (`password=…`, `DB_PASSWORD="…"`,
  `"client_secret": "…"`, `api_key: …`, `access_token = …`) with `ContentRejected`, nothing written (new detectors
  `GitHubToken`, `AwsAccessKey`, `CredentialAssignment`). Prose that names a credential without a value, placeholders
  (`$VAR`, `<your-password>`, `${{ secrets.X }}`, `***`), type names and code pass. The local AB#8486 run had stored a page
  with `password=…` and a `ghp_` token. Tests in `Services/ContentGuardTests` and `Tools/KnowledgeToolsTests`.

### Added

- **AB#8719** — `knowledge_upsert_page` takes the optional run data `latencySeconds` (end-to-end generation latency of the
  ingest run) and stores it on the new `KnowledgePageVersion` as `LatencySeconds`. Omitted = not stored; a negative or
  non-finite value is refused with `InvalidArgument`. The live ingest on kb-test (AB#8486) left `LatencySeconds` empty on every
  version because the tool had no such parameter. Tests in `Tools/KnowledgeToolsTests`.

- **AB#8488** — new tool `knowledge_write_lint_report` (medium risk): writes one System.Ai `KnowledgeLintReport` per
  call for the nightly knowledge lint (findings Contradiction, Orphan, Stale, MissingLink, UnsupportedClaim,
  CitationNotInSource; run data tokens, cost, `verifiedThrough`, `runRef`). Content guard over every text, always
  `IsValidated` false, no page changed. The generic write tools refuse the report type
  (`GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL`, `tool` `knowledge_write_lint_report`). Tests in
  `Tools/KnowledgeLintToolsTests`.

- **AB#8712** — every successful `knowledge_search` response carries `answeringConventions`: the "Answering questions"
  section of the tenant's schema page `knowledge-schema` (read with the caller's session, only from a Verified page, at most 2000
  characters, longer text cut deterministically at a word boundary with a marker), or a built-in default when the tenant
  has no such page or section or the page is not Verified, and `answeringConventionsSource` (`knowledge-schema@<version>` or `default`). The bounded text is cached per
  tenant and page version (`KnowledgeConventionsCache`); a new version of the schema page is read again. The tool
  description says so. Clients cite pages and do not invent without reading the schema page first.
  Tests in `Tools/KnowledgeToolsTests`.

- **AB#8657** — `knowledge_upsert_page` takes the run data of the ingest pipeline as optional parameters and stores them on
  the new `KnowledgePageVersion`: `inputTokens` (`PromptTokens`), `outputTokens` (`CompletionTokens`), `cost` in USD
  (`CostUsd`), `reviewerRounds` (`ReviewerIterations`) and `runRef`, the pipeline execution id (`RunRef`). Omitted values are
  not stored, existing callers are unchanged; negative or non-finite numbers and a blank `runRef` are refused with
  `InvalidArgument`; `runRef` passes the content guard. Cache read/creation tokens wait for System.Ai attributes.
  Tests in `Tools/KnowledgeToolsTests`.

- **AB#8529** — the model-changing tools `import_ck_model`, `install_blueprint`, `update_blueprint`, `uninstall_blueprint`,
  `refresh_ck_catalogs`, `import_ck_from_catalog` and `fix_all_ck_models` name the required tenant role `DataModelManagement` in
  their descriptions and return the service's problem code in the new `errorCode` member (all asset and file-transfer tool
  responses), e.g. `DataModelManagementRequired` when the asset repository refuses the caller (r3.5.67). The error message
  is the service's reason plus status and code. Test `Tools/DataModelManagementRequiredTests`.

- AB#8484: knowledge base tools `knowledge_search`, `knowledge_get`, `knowledge_upsert_page`, `knowledge_link`,
  `knowledge_restore_version`, `knowledge_set_status` and the resource template `knowledge-page://{tenantId}/{slug}` over
  the System.Ai 4.7.0 knowledge types (needs octo-ai-services AB#8483). Every page write appends a `KnowledgePageVersion`
  (author, time, change note, run metadata) and runs the content guard; `knowledge_upsert_page` takes the generation JSON
  of the KnowledgeCapture prototype unchanged and links cited SourceArtifacts with `GeneratedFrom`; content writes set the
  page back to Draft; only a user principal may set Verified. The guard also checks the change note and run metadata,
  and `knowledge_set_status` runs it as well.
- AB#8475: content guard for knowledge writes (new library `src/McpServices.ContentGuard`, registered as `IContentGuard`).
  It refuses text with an Anthropic API key (`sk-ant-<type>-`), a PEM block, a JWT, a high-entropy token or a value
  equal to a Secret attribute value the caller could reveal in the tenant, with the error code `ContentRejected`; the
  refusal names detectors and fields, never the content, and is logged with tenant, caller and operation. Tenant
  secrets reach the guard only as SHA-256 fingerprints (`Services/ContentGuard/TenantSecretFingerprints`, read with the
  caller's session from every entity, paged without a cap, needs the key ring). The knowledge tools of AB#8484 are its first caller.
- AB#8346: sibling-tenant grants. `lookup_source_tenant_user` (Medium) finds one user of a source tenant by exact user
  name or e-mail (identity AB#8341); the identifier is passed to the service only and never echoed; every miss answers
  `errorCode: SourceUserNotFound`, a rate-limited call `SourceUserLookupRateLimited` with `retryAfterSeconds`.
  `create_external_tenant_user_mapping` takes `groupIds` (target-tenant groups, AB#8343) and returns the mapping as
  stored (user name from the source tenant, group names) with its `rtId`; refusals carry `errorCode`
  (`SourceTenantNotPermitted`, `UnknownGroup`, `ExternalTenantUserMappingAlreadyExists`) and one readable message.
  `get_cross_tenant_grant_permissions` (Low) and `set_cross_tenant_grant_permissions` (High, `confirm=true`, reports
  added/removed tenants) manage the source tenant's allow-list (AB#8345). Needs octo-sdk with AB#8346.

### Changed

- AB#8346: `create_external_tenant_user_mapping`, `update_external_tenant_user_mapping` and
  `delete_external_tenant_user_mapping` are **High** risk (were Medium): they grant, change the roles of and remove
  access of users of other tenants. Workers that cached the risk registry pick it up at
  the next session start.
- AB#8440: `add_user_to_role` and `remove_user_from_role` call the CK methods `System.Identity/User.AddRole-1` and
  `User.RemoveRole-1` through the generated `RtUserMethodClient` instead of the REST methods `AddRoleToUser` /
  `RemoveRoleFromUser`, which octo-sdk marks `[Obsolete]` (AB#8416). Tool names, parameters and success output are
  unchanged. The client is generated in the new project `src/McpServices.MethodClients` from
  `System.Identity-[3.2,4.0)` (`construction-kits.yaml`); the tools resolve the user name or e-mail to the user's rtId
  first (so an e-mail address now works for both tools). Error texts: `Role with name '…' not found.`,
  `User '…' already has role '…'.`, `User '…' doesn't have role '…' as a direct role.` (a role held only through a group
  is reported, before the REST call answered success without a change), platform errors as `{Code}: {message}`
  (e.g. `METHOD_FORBIDDEN: …`). `create_user` and `reset_user_password` stay on REST until AB#8418. Needs octo-sdk with
  AB#8416 (ee83237) and an asset repository and identity service with the User role methods (System.Identity 3.2.0).

### Fixed

- **AB#8567** — `knowledge_upsert_page` keeps the summary when it is omitted on an update (it was cleared, while `kind` was
  kept). Same rule for every optional content parameter: an omitted `kind`, `summary`, `citations` or `hallucinationFlags`
  keeps the current value, an explicit `""` / `[]` clears it; before, omitted citations and flags were cleared as well.
  The tool description names the exceptions (`origin` only for new pages, `linksTo` / `sourceRtIds` only add,
  `changeNote` and run metadata per version).
- **AB#8566** — `knowledge_search` with a query no longer returns pages that contain none of its words (score 0). A query
  that matches nothing returns 0 pages, `isSuccess: true` and the "No knowledge page matches" message, also with a status
  or kind filter (the hand test returned `knowledge-schema` for "Zebrafisch" + Verified). Words shorter than 3 characters
  are ignored; a query without a longer word returns the index of all pages, and the message says it is not a match.
  The score also counts words with the same English stem as a query word (plural, -ing, -ed), like the stemming text
  index does, so "pipelines" still finds a page that says "pipeline", and "using" a page that says "use". Query words are
  split like the page text (hyphens, brackets, apostrophes), so "zebrafisch-pipelines" counts both words.
- AB#8355: `execute_runtime_query` and `execute_stream_data_query` answer "not found" for a deleted persisted query.
  The default delete archives the query (`rtState = Archived`) and the lookup by id still returned it, so a deleted
  query kept running. Both tools now load the query with the engine's `GetActiveRtEntityByRtIdAsync`.

### Security

- **AB#8565** — `knowledge_set_status` refuses `Verified` for every MCP caller (user token, client-credentials token, no
  principal) with `errorCode` `VerifiedNotAllowedOverMcp`, before the tenant is opened; nothing is written (decision G2a:
  MCP callers are always AI clients, also in a user's session). Draft, InReview and Rejected work as before. The tool and
  `status` parameter descriptions list only those three and name the human path: octo-cli `SetKnowledgePageStatus`
  (octo-cli AB#8565) or GraphQL. Replaces the user-principal check and its code `VerifiedRequiresPerson`. New test
  `Services/Knowledge/KnowledgeContentHashGoldenTests` pins the content hash octo-cli recomputes; `KnowledgePages.Render`
  ends lines with an explicit `\n` instead of `AppendLine`, so the hash no longer depends on the OS (unchanged on Linux).
- **AB#8568** — the generic entity tools no longer write System.Ai knowledge pages past versioning and the content
  guard. `create_entity`, `create_entity_with_secrets`, `update_entity`, `set_entity_secrets` and `delete_entity` refuse
  `System.Ai/KnowledgePage`, `System.Ai/KnowledgePageVersion` and types derived from them with `errorCode`
  `GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL` (`errorParameters` `ckTypeId`, `tool`), checked on the requested type before
  a session is opened and again on the actual type of the stored entity; `import_runtime_model` refuses a file (YAML,
  JSON or zip) that writes a knowledge type (also a derived one, judged through the CK type hierarchy of the target tenant)
  or the knowledge associations `LinksTo`, `GeneratedFrom`, `VersionOf` before it reaches the asset repository. The check
  reads the decoded ids (the importer's streaming JSON reader, YAML parser events, zip entries streamed and capped), so
  escapes, quoting, aliases and casing do not hide a reference; a file it cannot read, or with an extension other than `.zip`, `.json`, `.yaml` or `.yml` (`.yml` is read as YAML), is refused with a generic message; in a zip every `.json`, `.yaml` and `.yml` entry is checked. Nothing is written. Delete is refused too (CPO decision 2026-11-08): agents set
  an unwanted page to `Rejected` with `knowledge_set_status`; a person deletes pages outside MCP (GraphQL or octo-cli).
  Reads are unchanged. The check and the import run on one private snapshot of the upload, in a fresh owner-only
  directory with an unpredictable name per import (created atomically and so owned by the service user, verified on Unix
  with managed APIs only to be a real directory closed to group and others - no native `lstat` check, deleted with its content on every exit path), so a delayed PUT to the upload slot
  cannot swap the file after the check (CWE-367) and a directory another user prepared in `/tmp` is never used. The YAML
  check refuses files nested deeper than 64 levels or retaining more than 16 MiB of anchored values (DoS). Tests `Tools/KnowledgeGenericWriteRefusalTests`.
- AB#8043: the generic CRUD, query and aggregation tools enforce the CK attribute access rules, like the asset-repo
  GraphQL guards. Before, they returned `Hidden` values (password hash, security stamp, authenticator tokens of
  `System.Identity/User`), accepted filters and group-by on them and wrote `Hidden` / `MethodOnly` / `ReadOnly` and
  identity-owned User fields. Now: every entity is mapped by `AccessAwareRtEntityToDtoMapper` (Hidden attributes
  removed, records included); filters, aggregations, group-by and stored-query paths on Hidden attributes are refused
  with `ATTRIBUTE_NOT_QUERYABLE` (also by `execute_runtime_query` and when storing a query); writes of Hidden /
  MethodOnly attributes, of ReadOnly ones on update and of the identity-owned User fields (`IdentityOwnedWrites`) are
  refused with `ATTRIBUTE_NOT_WRITABLE`. Rules come from the engine helpers (`AttributeAccess`, `IdentityOwnedWrites`,
  `ArchiveHiddenColumnGuard.FindHiddenAttribute`).

### Changed

- AB#7362: `query_stream_data_downsampling` cuts local-day bins: optional `timeZone` (IANA id), `binIntervalDays`
  (1 to 10,000 whole days) and `binOrigin` (`HH:mm`, local time a bin starts). With any of them the bins are local
  calendar days of the zone (UTC when only interval or origin is given), 23, 24 or 25 hours across DST changes, and
  `limit` is ignored; a day without values comes back with count 0 (engine AB#7360). Gas day: `Europe/Vienna`,
  `06:00`, 1 day. An invalid origin, interval or time zone returns `IsSuccess=false` with the validation message
  before any query; calls without the new parameters send the same engine options as before.
  `get_rollup_query_metadata` returns `bucketAlignment`, `referenceTimeZone` (as stored, like GraphQL
  `rollupsForArchive`; only effective with a calendar alignment), `dayStartOffset` (`HH:mm`) and `dayStartOffsetMs`
  (both null for midnight days).

- AB#7991: `install_blueprint` and `update_blueprint` return the archive activations of the blueprint seed
  (`Result.ArchiveActivations`: per archive `Outcome` `Activated` / `SkippedPreExisting` / `SkippedOptOut` /
  `SkippedStreamDataDisabled` / `Failed`, `Reason`, and for new rollups `Backfill` and `BackfillJobRtId`) and the
  warnings, and the `Message` summarises them. Before, the SDK result dropped the field; `update_blueprint` also returned
  no result at all (new `Result` property, the update counts and warnings included). Needs the SDK with
  `BlueprintArchiveActivationDto` (octo-sdk, AB#7991).

- AB#7119: `create_entity` and `create_entity_with_secrets` refuse a CK type whose static method replaces the
  generic create (`replacesGenericCreate`, own or inherited) with `ErrorCode = GENERIC_CREATE_REPLACED_BY_METHOD`
  and `ErrorParameters` `ckTypeId` / `methodId`, the same contract as the GraphQL create. The check runs before
  any write, so no entity and no secret is written; the error contains no entity data. Tool descriptions mention
  that such types are created through their method. Other types are unaffected.

- AB#7448: the generic-create lookup uses the shared engine helper `GenericCreateReplacement` (ConstructionKit.Contracts)
  instead of an own copy (fixes the ambiguous-reference build break on main); behaviour unchanged.

### Fixed

- AB#8277: `KnowledgeUrlFetcherTests.Fetch_AbsoluteLocalPath_RefusedAsFileScheme` passes on Windows. `/etc/passwd` is
  refused by the scheme check on Linux/macOS (parses as `file://`) and by the absolute-URL check on Windows; the test
  now accepts either refusal message and still asserts that no body is returned and no HTTP request is sent. Test-only,
  `KnowledgeUrlPolicy` is unchanged.

- AB#5346: the stream-data aggregation tools (`query_stream_data_aggregation`, `_grouping`, `_downsampling` and
  `execute_stream_data_query`) read only the engine's real result keys: group columns by storage name (`obiscode`,
  `amountunit`), aggregations as `{column}_{function}` (`amountvalue_sum`, `amountvalue_count`). The values themselves
  were fixed with AB#7919; the `{Function}({path})` fallback, a key no engine version writes, is removed. A stream-data
  `count` without `attributePath` is refused up front with a message naming the alternative (count the measured
  attribute, or `rtId` for raw rows); before, the engine refused it as the unknown column `'*'`. Runtime aggregations
  keep `count` without a path. Tests mock the real engine keys, including COUNT on the dotted mixed-case path
  `Amount.Value`.

- AB#8043: the generic-create refusal (AB#7119) looked the type up with its full id (`Model-x.y.z/Type-n`), which
  the CK cache does not key by, so it never fired; it now looks up the runtime id. With it, `create_entity` refuses a
  new `System.Identity/User` (`GENERIC_CREATE_REPLACED_BY_METHOD`, method `User.CreateUser-1`).

- AB#8017: `provision_current_user_as_admin` names the identity the mapping was written for (`SourceTenantId`,
  `SourceUserId`, `SourceUserName` and the message). From a session scoped to an intermediate tenant the identity
  service now provisions the home identity of the user (the identity later tool calls exchange from) instead of
  the cross-tenant shadow user, so a nested (grandchild) tenant is reachable after the call. Needs octo-sdk with
  the mapping returned by `ProvisionCurrentUser` and identity with AB#8017.

- AB#7282: tenant-management tools (`get_tenants`, `create_tenant`, `delete_tenant`, `clean_tenant`,
  `attach_tenant`, `detach_tenant`, `clear_tenant_cache`, `update_system_ck_model`) and
  `export_runtime_graphql_sdl` now exchange the caller's token for the addressed (route/parent) tenant via
  the RFC 8693 path instead of sending the home token. This makes them work on a non-home parent tenant under
  user-token Enforce (the caller needs access to that parent tenant). A failed exchange returns
  `IsSuccess = false` with a "token exchange for tenant" error and makes no backend call; the home token is
  never used as a fallback.
