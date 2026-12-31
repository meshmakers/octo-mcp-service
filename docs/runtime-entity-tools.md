---
description: Generic CK tools (family 2 and 3), covering create replaced by a method, CK attribute access guards, hidden attributes, paging limits of the query tools.
applies_to: **/Tools/{RuntimeEntity,SchemaDiscovery}*.cs, **/Services/{Attribute,AccessAware,GenericCreate,QueryPaging,CkTypeId}*.cs, **/Architecture/**
---

# Generic runtime entity tools

## Generic create replaced by a CK method

`create_entity` and `create_entity_with_secrets` (both go through `CreateCoreAsync`) refuse a CK type that has a
static method with `replacesGenericCreate: true` (declared on the type or inherited), exactly like the GraphQL
create of `octo-asset-repo-services` (`GenericCreateReplacedByMethodGraphQlError`). The lookup is the shared engine helper
`GenericCreateReplacement` (`Meshmakers.Octo.ConstructionKit.Contracts.DependencyGraph`; the same helper
serves the asset repository and blueprint apply — never keep a private copy). It reads the type graph from the
tenant's CK cache by the version-less `RtCkId` and uses `AllMethods` (inherited methods included); `GenericCreateRefusal`
(`Services/`) only shapes the MCP response around it. The refusal runs **before** any secret handling or write, so no entity and
no secret is written, and the response carries ids only (no entity data, no secret value):
`IsSuccess = false`, `ErrorCode = GENERIC_CREATE_REPLACED_BY_METHOD`, `ErrorParameters` = `ckTypeId` (the type the
caller tried to create) and `methodId` (version-less qualified method id of the replacing method). A type that is
not in the CK cache is not refused (the create fails on its own). Tool names, inputs and the happy path are
unchanged; no type sets the flag today. Tests: `RuntimeEntityCrudToolsGenericCreateTests` (builds type graphs with
methods via `CkGraphTestBuilder.BuildTypeWithMethods`).

## CK attribute access in the generic tools

Family-2/3 tools read and write the tenant repository directly, and **the repository does not know CK `access`**
(CK v2). The asset-repo GraphQL enforces it in its own guards (`AccessQueryGuard`, `IdentityOwnedWriteGuard`,
`StoredQueryWriteGuard`), so this server must enforce the same rules itself. Earlier it did not: `get_entity_by_id`
on a `System.Identity/User` returned `passwordHash`, `securityStamp` and `userTokens`, a filter on `passwordHash` was an
equality oracle, and `update_entity` wrote `securityStamp` / `twoFactorEnabled`.

- **Output — `Services/AccessAwareRtEntityToDtoMapper`.** The only `IRtEntityToDtoMapper` (Program.cs). It maps with the
  SDK `RtEntityToDtoMapper` and removes every attribute the graph reports as not readable outside a method
  (`CkTypeAttributeGraph.IsReadableOutsideMethod`): `Hidden` assignments and the withheld values of the engine's
  `WithheldAttributeValues` (the stored client and API resource secret values `ClientSecrets[].Value` /
  `ApiSecrets[].Value`, declared ReadWrite), on the entity and inside records / record arrays. The SDK mapper hands
  record arrays out as a lazy projection, so the wrapper materialises the list before stripping. Every tool that maps an
  entity is covered at once (CRUD, query, associations, `execute_runtime_query`, conflict payloads, knowledge resources).
  🔴 Never register or construct the bare SDK mapper — `Architecture/HiddenAttributeOutputArchitectureTests` pins it.
- **Queries — `Services/AttributeAccessGuard.FindHiddenUsage`.** A withheld value counts like a Hidden attribute:
  on a known type through the engine's `ArchiveHiddenColumnGuard`, on an unknown type by name as the pair
  `container.member` (`ClientSecrets.Value`, never the common name `Value` alone), and a path that ends on the whole
  record (`clientSecrets`) is refused like any record that reaches a hidden member. Filters (every operator,
  `IsNull`/`IsNotNull` too: they tell whether a value is set), aggregations and group-by of `query_entities`, `query_entities_simple`,
  `navigate_associations`, `get_association_tree`, `query_entities_aggregation`, `query_entities_grouping` and the extra
  filters of `execute_runtime_query` are refused with `ATTRIBUTE_NOT_QUERYABLE: Attribute '<path>' of '<type>' is hidden
  and cannot be used for <operation>.` before a session is opened. A path reaches Hidden through any segment or by ending
  at a record that holds a Hidden sub-attribute (engine `ArchiveHiddenColumnGuard.FindHiddenAttribute`); it is checked
  against the queried type and every derived type (a full id is converted to the runtime id the cache keys by,
  `AttributeAccessGuard.ToRuntimeId`); an unknown type is checked by name against all Hidden assignments of the tenant
  and against record-valued attributes whose record reaches Hidden (fail closed). The Hidden check runs before the Secret
  check, so an attribute that is both gets `ATTRIBUTE_NOT_QUERYABLE`. Projection paths (`attributePaths`) are not refused — the output mapper removes Hidden values.
- **Stored queries — `FindHiddenStoredQueryPath`.** A `System/PersistentQuery` (or derived) entity whose `FieldFilter`,
  `Sorting`, `Columns`, `GroupingColumns` or `AttributeSearchFilter` reach a Hidden attribute of its `QueryCkTypeId` is not
  stored by `create_entity` / `update_entity` (checked on the effective entity after the assignment, transaction aborted)
  and not run by `execute_runtime_query` (parity with the asset repository, which applies a stored filter as it is).
- **Deleted stored queries.** `execute_runtime_query` and `execute_stream_data_query` load the query with the
  engine's `GetActiveRtEntityByRtIdAsync`: a deleted (archived) query answers "not found" like a missing one.
- **Writes — `FindNotWritable`.** `create_entity`, `create_entity_with_secrets`, `update_entity` and `set_entity_secrets`
  (entity data, secrets and `clearSecretAttributes`) refuse `Hidden` and `MethodOnly`, and `ReadOnly` on update
  (`AttributeAccess.IsGenericallyWritable(access, isCreate)`; every path segment counts), with `ATTRIBUTE_NOT_WRITABLE`.
  The identity-owned `System.Identity/User` fields are `MethodOnly` in System.Identity 3.0.0 and refused by this rule (the
  engine list `IdentityOwnedWrites` holds only the identity associations now, which these tools cannot write; a tenant on 2.x has no
  protection until the identity service has imported 3.0.0). `update_entity` judges the write again against the entity's actual type after loading it
  (the caller may name a base type of a derived entity, e.g. a User). No association write exists in these tools, so the
  identity association list does not apply.
- **New users.** `create_entity` of a new `System.Identity/User` is refused by the generic-create refusal above (engine
  runtime rule: `User.CreateUser-1` replaces the generic create). That refusal used to look the type up with its full id,
  which the CK cache (keyed by the version-less runtime id) never matched — it now looks up the runtime id.
- **No own lists.** All rules come from the engine (`AttributeAccess`, `IdentityOwnedWrites`, `GenericCreateReplacement`,
  `ArchiveHiddenColumnGuard`). Messages carry paths and type ids, never a value.
- **Not affected:** family-1 tools (they go through the backend APIs, which guard themselves — e.g. `export_runtime_model_*`
  runs the asset/bot export, which never emits Hidden values), stream-data tools (archives cannot hold a Hidden column,
  engine guard on activation). `get_type_schema` still lists Hidden attributes by name (no values).
- Tests: `Tools/RuntimeEntityAccessGuardTests` (a User-shaped model with Hidden / MethodOnly / ReadOnly attributes, a
  record with a Hidden sub-attribute, a derived-type case; the cache mock resolves ids like the real cache, by runtime id
  only) and `Architecture/HiddenAttributeOutputArchitectureTests`.

## An id stored as another type is not found (AB#10492)

Several CK types share one MongoDB collection, so the raw read by id (`GetRtEntityByRtIdAsync`) returns an entity of a
sibling type too. `get_entity_by_id`, `update_entity`, `delete_entity` and `navigate_associations` therefore check the
stored type of what they read (`Services/StoredTypeCheck.cs`): it must be the named type or a type derived from it (the
base-type case of AB#8043 stays open). Anything else, and an entity without a stored type, gets exactly the answer of an
unknown id, `Entity with ID '<id>' not found in type '<named type>'`, and nothing is returned, written or deleted. Before,
a sibling id passed the pre-read and was answered by the engine's different "is not existing" refusal (AB#10489), so a
caller could tell that the id exists under another type (an existence oracle).

The before-values of an agent's proposal (`ProposalBeforeValues`) apply the same check and skip archived entities, so a
proposal for a sibling id shows nothing of it. A value is recorded only when it is proven readable (`ProposalBeforeValue`, the
one place that decides): every attribute on the path and every member of a record value, at any depth, is known to the CK model
of the stored type, is no Secret and is not `Hidden` or withheld, and every stored record has exactly the declared record type.
Everything else is recorded as `{ "isSet": true|false }`, or `{ "isSet": null }` (not known) when the path cannot be followed.
The pinned entities of a constrained agent grant (`AgentArgumentConstraints`) and the agent's mandate
(`AgentModel.GetMandateAsync`) must be live and stored as exactly the pinned type (`StoredTypeCheck.IsLiveAndExactly`): an
archive date or the archive state each count as archived on their own. A model version on a stored type id (`Model-1.0.0/Type`) is ignored; the model name is read by the rule the
engine parses a model id (`CkModelId`, the name ends at the first `-`), so no look-alike model name matches another.

The agent and knowledge reads by id apply the same rule with `StoredTypeCheck.IsOfType` (model and type
name, versions ignored; Agent, AiKnowledgeSource and SourceArtifact are final types): finding an agent by runtime id
(`AgentModel.FindAgentAsync`, used by `get_agent`, `update_agent`, `set_agent_enabled` and the other agent tools), the
agent read-back of `AgentTools`, the `AiKnowledgeSource` resource and the source links of `knowledge_upsert_page`. A
record of another type under the id is answered like a missing one: no agent data built from it, no knowledge rendering
and no fetch of its `Path`, the source stays in `UnresolvedSources` and is not linked. Tests: `AgentToolsTests`
(`*ByAnIdStoredAsAnotherType*` for `get_agent`, `update_agent` and `set_agent_enabled`; the two writing tools
also check that nothing is written, `set_agent_enabled` that no client is switched;
`AgentTools_ByAMalformedOrRespelledId_AnswerLikeAMissingId_AndWriteNothing` for free text, an over-long id and the
sibling's id padded or in upper-case hex, for the same three tools; `CreateAgent_ReadBackOfAnIdStoredAsAnotherType_ShowsNoAgentData`),
`KnowledgeResourcesTests.GetKnowledgeSourceAsync_IdStoredAsAnotherType_AnswersLikeAMissingId_AndFetchesNothing`,
`KnowledgeToolsTests.Upsert_SourceIdStoredAsAnotherType_IsUnresolvedLikeAMissingId_AndNotLinked`.

Known limitations: the other raw reads by id (`AgentProposalStore`, the page and version reads of the knowledge tools,
which follow association targets) do not check the stored type yet (AB#10495); writes without a pre-read (`set_entity_secrets`,
association writes) rely on the engine's stored-type check (AB#10489). The generic get, update and delete tools do not
check the archive state of an entity of the named type.

Tests: `RuntimeEntityAccessGuardTests` (`*_IdStoredAsAnotherType_AnswersLikeAnUnknownId*` compare the whole response
with the one for an unknown id, for get, update, delete, navigate and the proposal reader; a base-type read stays found;
an untyped record and an unresolved named type do not match) and `AgentArgumentConstraintsTests` (sibling and archived
pinned entity, linked repository and channel repository).

## Paging of the entity query tools

The family-2/3 tools read the engine directly, so the asset-repo API guard against unbounded queries (`RuntimeQueryGuard`, MaxPageSize 1000) never sees them. They bound themselves through `Services/QueryPaging.cs`:

- **Tools**: `query_entities`, `query_entities_simple` (`limit`/`offset`), `navigate_associations` (`take`/`skip`),
  `get_association_tree` (`rootTake`/`rootSkip` for the roots, `childTake` for the children of every node, AB#9101),
  `execute_runtime_query` (`take`/`skip`, applied to `RtSimpleRtQuery` entities and `RtGroupingAggregationRtQuery`
  groups) and `query_entities_grouping` (`take`/`skip` of the groups, AB#10356).
- **Rules**: no page size = `DynamicToolOptions.GetEffectiveDefaultQueryLimit()` (100); a page size above
  `GetEffectiveMaxQueryResultLimit()` (1000) is **refused, never capped** , with the message
  `<arg> <n> exceeds the maximum of <max>; page with <skipArg> (...)`; a page size below 1, a negative skip and a
  skip above `int.MaxValue - max` (the next page's skip must fit an int) are refused.
  `QueryPaging.Resolve` runs **before** the session is opened or anything is loaded (`execute_runtime_query`: before the
  persisted query is read), so a refused call never reaches the engine.
- **Config**: `MaxQueryResultLimit` can be lowered, never raised: `DynamicToolOptions.MaxPageSize` (1000) is a constant,
  a higher configured value is ignored, logged at startup and reported by `DynamicToolHealthCheck` (Degraded). There is
  no override flag on purpose.
- **Response**: every result carries `Paging` (`QueryPagingInfo`: `skip`, `take`, `defaultTakeApplied`, `maxTake`,
  `returnedCount`, `hasMore`, `nextSkip`, `hint`). `hasMore` comes from the engine's `TotalCount`.
- **Children of `get_association_tree`** (AB#9101): every association-target query (each node, each target type of the
  role, every depth) runs with `childTake` (`QueryPaging.ResolveChildren`: default 100, maximum 1000, refused above
  with `childTake <n> exceeds the maximum of <max>; fetch further children of a node with navigate_associations ...`).
  Every node whose children were loaded carries `childPaging`, one `AssociationChildPaging` (`targetCkTypeId` +
  `QueryPagingInfo`) per target type; its hint is built by `QueryPaging.ToChildInfo` and names the
  `navigate_associations` call (node type and id, role, direction, target type, `skip = nextSkip`, the resolved `tenantId`) that returns the next
  page of exactly those children. `maxDepth` is between 0 and `DynamicTools:MaxAssociationTreeDepth` (default 5;
  `GetEffectiveMaxAssociationTreeDepth`), refused otherwise before any engine query. A node budget bounds the whole
  tree (`DynamicTools:MaxAssociationTreeNodes`, default 5000, valid 1..100000, `GetEffectiveMaxAssociationTreeNodes`;
  the caller's `maxNodes` can only lower it, `TreeNodeBudget`): roots and children of every depth count, a child
  query takes at most the remaining budget, and once it is used up no further engine query runs - the node gets
  `childrenNotLoaded: true` and one `QueryPaging.ToNotLoadedChildInfo` block per target type (`nextSkip` 0 and the
  `navigate_associations` call), the response `truncated: true`, `nodeBudget`, `nodeCount` and a `truncationHint`. Tests:
  `Tools/AssociationTreeChildPagingTests`.
- **Aggregation and grouping** (AB#11256): the engine aggregates in memory over every matching entity document and needs
  `skip`/`take` = null (AB#4562), so paging is no bound there. `query_entities_aggregation`, `query_entities_grouping`
  and the aggregation subtypes of `execute_runtime_query` therefore read only through
  `Services/RuntimeAggregationReader.ReadAsync`, which runs the query inside a `RuntimeAggregationBound` scope of the
  engine, the same bound the asset repository sets per GraphQL request. There is no separate count query: the engine
  loads at most the entity limit + 1 documents (after the caller's filters and data permissions) and refuses before it
  computes anything.
  - **Always enforced**: the bound has no Off or Warn mode here, unlike `RuntimeQueryGuard:Mode` of the asset repository.
  - **Limits**: `DynamicTools:AggregationBound:MaxEntities` (not set: the deprecated alias
    `DynamicTools:MaxAggregationEntityCount`, then the effective `MaxQueryResultLimit`, 1000) and
    `DynamicTools:AggregationBound:MaxGroups` (default 1000). 0 or less counts as not set, never as unbounded.
  - **Error**: `ErrorMessage` starts with `ASSET1009` (the code of the GraphQL API) and `aggregationLimit` carries `code`,
    `ckTypeId`, `limitKind` (`Entities` or `Groups`), `limit`, `foundAtLeast` (a lower bound: the engine stops at the
    limit + 1) and `setting`.
  - **Scope**: the bound is an `AsyncLocal` set inside `ReadAsync`; it ends with the call, and parallel calls do not see
    each other's.
  - For the transient tools (`RunQuery`) the Hidden and Secret checks run before the engine call; for the persisted
    subtypes only the Hidden check does, the Secret check of the columns and group-by paths runs in the engine when the
    aggregation is added (no value is returned either way). The groups are paged in memory (`QueryPaging.Apply`, engine
    order) with the `paging` block; the scalar aggregation returns one row and no paging block.
  - **Callers without a scope**: the engine has no default of its own. An engine-direct aggregation without a scope is
    bounded by the host's runtime read guard (`AddRuntimeReadGuard`) when there is one, else **not bounded**. This
    service registers no read guard, so a new tool that aggregates must use `RuntimeAggregationReader`; calling
    `GetRtEntitiesByTypeAsync` with an aggregation directly is unbounded. Outside this service the mesh adapter's
    `GetQueryById` node aggregates engine-direct under its read guard: with the guard's defaults (`Mode` Warn,
    `MaxResultTake` not set) the entities it loads are not bounded and too many groups are only reported. This gap is
    open; AB#11308 closes it in the mesh adapter.
  - Tests: `Tools/RuntimeAggregationLimitTests`.
- A new tool that returns runtime entities must use `QueryPaging` and append `RuntimeEntityCrudTools.PagingDescription`
  (or an equivalent sentence) to its description. Tests: `Tools/RuntimeQueryPagingTests` (one theory per rule over all
  five tools).

## ckTypeId format of the type tools

`search_types` / `get_available_types` return the canonical full id
in `ckTypeId` (`Industry.Basic-2.6.0/Machine-1`, the same as `get_type_schema` returns) and the runtime id in
`rtCkTypeId` (`Industry.Basic/Machine`; model without version, element version `1` is not spelled). `TypeId` /
`TypeName` stay the display names. `get_type_schema`, `get_available_archive_paths`, `get_association_tree` and the aggregation tools
(`query_entities_aggregation`, `query_entities_grouping`) resolve their `ckTypeId` through `CkTypeIdResolver`: the full
id, the runtime id and unambiguous short spellings (`Industry.Basic-2/Machine`, `Industry.Basic-2.6.0/Machine`) all
find the installed type; an unknown or ambiguous id returns an error that lists the full candidate ids ("Did you
mean ..."). A major-only spelling is ambiguous when two minors of the model are installed - then use the full id.
The generic CRUD and query tools (`query_entities`, `query_entities_simple`, `get_entity_by_id`,
`create_entity`, `create_entity_with_secrets`, `update_entity`, `set_entity_secrets`, `delete_entity`) resolve their
`ckTypeId` through the same resolver (`RuntimeEntityCrudTools.ResolveCkTypeAsync`): they take the runtime id for
the RtCkId/RtEntityId engine calls and the full id for `CreateTransientRtEntityAsync`. `SecretAttributePaths` resolves
through the resolver too and throws for an id that does not resolve (no swallowed catch, so an unknown type is never
reported as "not a Secret attribute"). Not yet routed: `navigate_associations` and `export_..._by_deep_graph`
(`CkModelFileTools`); they still parse the strict runtime id. Tests: `CkTypeIdRoundTripTests`,
`RuntimeEntityCrudToolsCkTypeIdTests` (cache and repository behave like the real ones: the id spelling matters).
