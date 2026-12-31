---
description: Agent tools (create/update/list/get agent, set_agent_enabled), mandates, the service-account client, write channel and the per-call mandate check.
applies_to: **/Tools/AgentTools.cs, **/Services/Agents/**, **/Models/AgentResponses.cs
---

# Agent tools

Five tools manage the agents of a tenant: the System.Ai types `Agent` and `Mandate` (System.Ai 4.13.0 or later; a
tenant without them gets `NoAgentTypes`) and the agent's service-account client in the tenant identity.

| Tool | Risk | What it does |
|---|---|---|
| `create_agent` | Medium | Writes the `Agent`, a new `Mandate` (or links an existing one with `mandateRtId`) and the `GovernedBy` association, then creates the service-account client with the roles of the call |
| `update_agent` | Medium | Changes agent fields, the agent's own mandate, or switches to another mandate; `roles` replaces the client's roles |
| `set_agent_enabled` | Medium | Kill switch: the agent's `Enabled` and the client's `IsEnabled` together |
| `list_agents` | Low | All agents with their mandates (no identity call) |
| `get_agent` | Low | One agent by runtime id or name, with mandate and the client's enabled state |

An agent is addressed by its runtime id or its name (case-insensitive; names are unique per tenant).

## Who may write

The three writing tools are for **tenant administrators**: the caller needs the role `TenantManagement` or
`UserManagement` in the tenant (the roles the identity requires for its client methods). Everyone else is refused with
`NotTenantAdministrator` before anything is written, also a client that holds only `octo_api`. In addition, a caller
whose client id is the service account of **any** agent of the tenant is refused with `AgentCaller` by all three
writing tools, whatever roles it holds (client-credentials and on-behalf-of tokens alike): agents never manage agents,
their own included, so an agent cannot raise its own or a shared mandate, switch a kill switch or create a wider agent.
When the agents cannot be read, the writing tools refuse (`AgentCaller`, fail closed). `list_agents` and `get_agent`
need no admin role.

## Agent administration goes through the agent API (AB#9729)

System.Ai 4.12.0 declares `writeAccess { channels: [System.Ai/AgentAdministration] }` on `Agent` and `Mandate`. No
principal kind is admitted by itself, so the engine refuses every write of these types (create, update, delete, the
`AgentToolGrant` records and the `GovernedBy`/`WakesOn` edges) with message 144 unless the session carries the channel:
GraphQL and REST of the asset repository, ImportRt and the generic entity tools of this server (`create_entity`,
`update_entity`, `delete_entity`, ...) are refused for every caller, a signed-in tenant administrator included. Only the
three writing agent tools put the channel on their session (`AgentModel.WriteChannel`), after the admin check and the
agent-caller refusal; the caller's identity and roles stay on the session. Blueprint seeds (System.Ai.Builder) and system
sessions are not restricted. A later Studio UI for agents builds on this API, not on generic entity writes.

System.Ai 4.13.0 (octo-ai-services#88) declares the same channel-only `writeAccess` on `AgentTrigger`, `Run` and
`ActionRecord`, so no caller writes them through GraphQL, REST, ImportRt or the generic entity tools either. Use System.Ai
4.13.0 or later: 4.12.0 leaves these three types writable by every tenant administrator.

## Two paths, caller's rights on both

- **Agent and mandate** are written directly in the engine with the caller's own session (family 2,
  `RuntimeSecurityContextResolver`) plus the write channel, so the caller's CK roles and data permissions still decide;
  a refused write comes back as `WriteRefused`.
- **The client** is created, switched and given roles through the System.Identity CK methods (`CreateClient`,
  `UpdateClient`, `SetRoles`, `DeleteClient`), which check the caller's identity roles (`METHOD_FORBIDDEN`).

`create_agent` writes the entities first, so a caller who may not write them changes nothing in the identity. When the
identity step fails, the tool deletes the client it created and the agent and mandate it wrote (`IdentityFailed`; the
message names anything that could not be removed). The same clean-up runs when any later step throws (a transport error
of `SetRoles`, a failed read-back: `Failed` with "Nothing was kept"), so a failed `create_agent` leaves no orphaned agent,
mandate or client. `enabled: false` creates the agent disabled **and** its client disabled, so it cannot obtain a token
before `set_agent_enabled true`. `set_agent_enabled false` switches the agent off first and the
client second, so the kill switch holds even when the identity call fails (the response says the client is still
enabled); `true` switches the client on first and turns it off again when the agent write fails.

## Tool list of an agent (AB#10275)

`AgentMandateFilter.ListToolsFilter` is a `tools/list` request filter (registered next to the call filter in
`McpServerSetup.WithOctoCapabilities`). For a caller the mandate check knows as an agent, the list holds exactly the
tools whose call the check would not refuse on grant, risk or the forbidden list (`AgentMandateGuard.VisibleToolsAsync`,
`IsVisible`): a grant matches the tool with a `MaxRisk` at or above the tool's risk and readable argument constraints,
the tool's risk is at or below the mandate's risk ceiling, and the tool is not in `AgentForbiddenTools`. The write mode
hides nothing (a writing tool under Propose is listed; its call becomes a proposal), and a grant with argument
constraints lists its tool (the arguments are judged on the call). A caller that is no agent sees the full list. Every
refusal of the agent itself (disabled, no or several mandates, an unreadable mandate, the agent scope on a client that
is no agent, a malformed `act`, a token without the agent scope) gives an empty list, never the full one. The list is
visibility only: the call filter below judges every `tools/call`, also of a tool that is not listed.

## Pipeline schema check of a proposal (AB#10330)

Before a run token's `ProposeRequired` call becomes a stored proposal, `AgentPipelineSchemaCheck` validates every
pipeline definition the call carries against the adapter's pipeline schema, with the same code as
`validate_pipeline_definition` (`IAgentPipelineValidator`, the caller's token): `deploy_pipeline`'s
`pipelineDefinition` against its `adapterId`, and each Pipeline of an inline `import_runtime_model` file against the
adapter of its `System.Communication/Executes` link (exactly one). A definition that fails is refused with
`PipelineDefinitionInvalid` and the first five errors (path and message); one that cannot be checked (the schema cannot
be fetched, the validator fails) is refused as well (fail closed). The check runs after the mandate check, so the grant,
the argument constraints and the heuristic node check still decide first; it only adds a refusal.

## Static mandate check of every tool call (AB#9729)

`AgentMandateFilter` is a `tools/call` request filter in front of every tool of this server (registered in
`McpServerSetup.WithOctoCapabilities`); `AgentMandateGuard` decides. A caller whose `client_id` is the
`ServiceAccountClientId` of an agent in the token's own tenant (`tenant_id`), or a token whose `act` names such an agent
(AB#5550: the run token and the confirm token of an interactive run, which the AI service's client presents; `act` rules
below), runs a tool only when the agent is enabled and its mandate grants the tool at the tool's risk
(`IToolRiskRegistry`). This covers client-credentials and on-behalf-of tokens of the agent's client. Every other caller
(people, octo-cli, Studio, other clients) is not affected. There is no policy decision point yet (concept §3.4,
AB#8461): no change budget is enforced here; a grant's `argumentConstraints` are, since AB#10273
([Argument constraints of a grant](#argument-constraints-of-a-grant-ab10273)). Write mode `Propose` means "no change without a
proposal" (AB#9730, AB#8480): under a mandate whose `WriteMode` is not `Direct` (Propose, or no value) a tool that is
no reading tool gets `ProposeRequired`. A run token's call then becomes a stored proposal, and a confirm token runs only
the pinned call of its proposal ([Proposals of interactive runs and confirm tokens](#proposals-of-interactive-runs-and-confirm-tokens-ab8480));
every other agent token keeps the `ProposeRequired` refusal, and so does a call that may never be stored (secret
parameters or attributes, an ambiguous call, an `import_runtime_model` call with inline `content` that no `runtimeModel`
constraint admitted - the file could carry secret attributes, AB#10273 -, an admitted inline file that sets a Secret
attribute on any entity, and a pinned or runtime-model call whose extra arguments name another target, AB#10305).

Checks, in order: exactly one agent with the client id → `Enabled` is true → exactly one readable `GovernedBy` mandate → a
grant matches the tool (exact name, or a prefix ending in one `*`; a bare `*`, a `*` elsewhere or an unknown `MaxRisk`
grants nothing) → tool risk ≤ the highest `MaxRisk` of the matching grants (a grant without `MaxRisk` admits Low) and ≤ the
mandate's `RiskCeiling` → under write mode `Propose` the tool is a reading tool. A grant with `argumentConstraints` counts
only for a call whose arguments meet them, and when only such grants admit the tool, the entity they pin must hold
(next section).

### Argument constraints of a grant (AB#10273)

A grant's `argumentConstraints` (`AgentArgumentConstraints`) narrows it to certain calls. The guard enforces them on
every call and again when a confirm token runs a proposal (the filter passes the call's arguments to the same check), and
fails closed: a constraint that is not valid JSON, has an unknown part or key, a part of the wrong kind, or is empty
admits nothing (`ArgumentConstraintViolated`). The JSON object has four optional parts:

| Part | Rule |
|---|---|
| `arguments` | `{ "<argument>": <value> }`: each named argument must be present and equal the value (strings ordinal, numbers by value); lists and objects are refused |
| `pipelineNodes` | `{ "definitionArgument": "<argument>" }`: the pipeline definition in that argument must pass the **heuristic** node check (below) |
| `runtimeModel` | `contentArgument` (the argument with the inline runtime model), `types` (allowed entity types, `Model/Type`), `associations` (rules `{ "from", "role", "to", "targets" }` with `targets` either `"file"` - an entity of the same file of type `to` - or a list of runtime ids) and `checkPipelineDefinitions` (run the heuristic node check on every Pipeline's `PipelineDefinition`). Read with the runtime engine's own YAML or JSON serializer (argument `format`, default `yaml`); every entity needs an rtId of its own, unique in the file, of an allowed type (version suffix ignored, no derived type); every association must match a rule and carry no attributes; a `transferId` is refused (the runtime model must be inline, so the proposal hash binds it); at most 1 MiB and 200 entities, and for YAML the limits of `BoundedYamlLoader` (99 nested levels and 200,000 nodes with aliases expanded, no recursive or forward alias, a byte order mark only at the start) |
| `entity` | `idArgument` (the argument holding the entity's runtime id), `ckTypeId` (`Model/Type`), optional `attributes` (`{ "<attribute>": <value or null> }`, `null` = absent or empty; a text compares exactly except that CRLF counts as LF and trailing newlines are ignored on both sides, because the platform stores a string attribute trimmed), `associations` (`{ "<role>": ["<target rtId>", ...] }`, the outbound links must be exactly these) and `forbidImageValues` (true: neither `ValuesYaml`, at any depth, nor a `Values` override path may name `image`, `images`, `imageRegistry`, `privateRegistry`, `registry`, `repository`, `tag` or `digest`; a `ValuesYaml` that does not parse, exceeds a limit of `BoundedYamlLoader` or has a key that is no plain text is refused) and `linkedAttributes` (`{ "<role>": { "ckTypeId": "Model/Type", "attributes": { "<attribute>": <value or null> } } }`: every target of a role pinned in `associations` must exist with that type and hold those values, e.g. the `RepositoryUrl` of the linked Helm repository, which is tenant data; a role not pinned in `associations`, a missing `ckTypeId`, or empty or nested `attributes` make the constraint unreadable) and `chartChannel` (`"<role>"`, AB#10273 dev channel: the role must be pinned in `associations` to exactly one target, and `ChartVersion` must not be pinned in `attributes`; that repository's `RepositoryUrl` must be the dev channel `https://meshmakers.github.io/helm-chart-build/` or the release channel `https://meshmakers.github.io/apps/` after normalisation - https only, host exactly `meshmakers.github.io`, no userinfo, port, query, fragment, percent-encoding, backslash, non-ASCII character or empty, `.` or `..` path segment; scheme and host case and a missing trailing slash normalise, the path compares exactly. An empty `ChartVersion` (the newest chart) is admitted only on the dev channel; a pinned one must be one exact SemVer version, never a range; on the release channel a pinned version is required) |

A matching grant without constraints admits the call as before. When the tool is admitted only by constrained grants
with an `entity` part, the guard reads that entity as the system and refuses the call when it is missing or any pinned
value differs. The checked entity goes on the proposal: the card's title and description name it with its pinned values
(`Deploy System.Communication/Application 'Data App' (chart octo-mesh-demo-app 3.5.90)`), and it becomes the proposal's
affected entity, so a change of the entity between proposal and confirm refuses the confirm (`ProposalStale`), and a
changed pinned value refuses it in the guard (`MissingRights` with `ArgumentConstraintViolated`).

The System Builder's `deploy_workload` grant uses it: only the Application System.Ai.Starter seeds, with its pinned
chart name, the Helm repository `meshmakers-apps` (670...005), no image values, `ReceivesClusterSecrets` false and no
`SecretDefaults`. Since System.Ai.Builder 1.4.4 (AB#10273 dev channel) the version is decided by `chartChannel`: on a
main-latest tenant such as test-2, 670...005 is the dev channel and the empty `ChartVersion` of the seed deploys the
newest main chart; on a release tenant it is the release channel and the deploy is refused until a person pins a
version. The card then reads `(chart octo-mesh-demo-app, newest version)`.

A call admitted by a `runtimeModel` part gets a card that lists what it inserts: `Import runtime model: 1 DataFlow,
2 Pipeline (2 pipeline(s))`, every entity with type, name and rtId as an affected entity, and the note that existing
entities are never overwritten. The builder's `import_runtime_model` grant pins `importStrategy` to `InsertOnly` in its
`arguments` part and admits only `System.Communication/DataFlow`, `Pipeline` and `PipelineTrigger` with `System/ParentChild`
(to a data flow of the file), `System.Communication/Executes` (pipeline to the MeshAdapter `670000000000000000000002`
only), `SendsDataTo` (to a pipeline of the file) and `Triggers` (trigger to a pipeline of the file) - no `Uses`, so no
pipeline brings its own service account. Its `deploy_pipeline` grant pins `adapterId` to the MeshAdapter and checks the
definition with `pipelineNodes`.

**The heuristic node check** (`PipelineNodeHeuristic`) is defense in depth, not a closure. It refuses a definition that
does not parse, exceeds a limit of the shared YAML load (`BoundedYamlLoader`: 99 levels with aliases expanded, node
count, recursive or forward alias), nests deeper than 64 levels, uses one of the nodes `DeployPipeline`,
`ExecuteCSharp`, `McpToolCall`, `RevealSecret`, `GrafanaProvisionTenant`, `GrafanaDeprovisionTenant` or `WriteVerifiedCaller`, names the
System.Communication model anywhere (`System.Communication/…` or with a version, any casing, after the YAML/JSON escapes
are decoded - a read too, it does not tell reads from writes), has a cross-tenant key (`targetTenant`, `targetTenants`,
`targetTenantId`) or takes a type or role from the data (`ckTypeIdPath`, `originCkTypeIdPath`, `targetCkTypeIdPath`,
`associationRoleIdPath`). It cannot bind what a pipeline writes: `ApplyChanges@2` applies update infos built at runtime
from data paths. A confirmed pipeline still writes what the adapter's service account may write; AB#10274 criterion A
(`writeAccess` on the System.Communication workload types) closes that.

**Uploads in proposals.** The proposal hash covers the call's arguments, and a `transferId` is only a name for a file.
A proposal of a call with a `transferId` therefore records the upload's SHA-256 and its expiry (`ProposalPayload`
`UploadSha256`, `UploadExpiresAt`); a call whose upload cannot be read is not proposable. At confirm the upload must
still exist for the confirming principal, not be expired (`ProposalExpired`) and hold the same bytes (`ProposalStale`),
else nothing runs.

**Reading tool** (interim rule, AB#9730): the tools of this server carry no read-only or destructive flag, and Low risk also
holds single-instance writes (`create_entity`, `update_entity`). A tool therefore counts as reading only when it is named
in the exact allow list `AgentMandateGuard.ReadingTools` (reviewed one by one: the Low `get_`, `list_`, `query_`,
`search_`, `validate_`, `check_` and `preview_` tools, `knowledge_search`, `knowledge_get`,
`knowledge_context`, `knowledge_list_platform_updates` and `whoami`; not `check_auth_status`, which completes a login) **and** its risk is Low.
Every other tool counts as writing, also every tool added later until it is reviewed and listed; a test fails when a
listed tool is renamed, removed or classified above Low. `dry_run_pipeline` stays writing: it executes the deployed
pipeline and records an execution, and load nodes that are not retrofitted still fire their real side effect. So until
AB#8461 the builder validates with `validate_ck_model`, `validate_blueprint` (AB#9371) and `validate_pipeline_definition`, without a dry run. The
long-term fix is read-only metadata on the tools themselves. For the seeded builder agent (System.Ai.Builder, Propose) this means: the
read and validation tools run; `import_ck_model` and `deploy_pipeline` become proposals for the run token of an
interactive run and are refused with `ProposeRequired` for the agent's own client token; `dry_run_pipeline` and the
identity and tenant tools are refused with `ToolNotGranted`.

**`act` rules (AB#5550).** A token with an `act` claim (`ActorChain`: the flat client id identity issues, or a nested
RFC 8693 object whose `client_id`/`sub` entries form the chain) is judged by the agents named in `client_id` and in every
actor of the chain, in the token's tenant only:

1. When `act` names an agent client, that agent's mandate applies, exactly as for its own client token. The presenting
   client in `client_id` (for an interactive run: the AI service's client) never counts as a caller with rights of its
   own, and the AI service's cross-tenant trust (`AiServiceClientTrust`) never applies to a token with `act`.
2. Nested `act`: the mandate applies when any actor of the chain is an agent client.
3. Fail closed (`InvalidActor`): several `act` claims, an empty value, a value with characters a client id does not have,
   a JSON value that is no object, a chain without a `client_id`/`sub` or deeper than eight actors; an `act` that names no
   agent of the token's tenant on a token with `octo_agent` (an unknown actor, or an agent of another tenant); a delegated
   agent token (a `sub` and an agent in `act`) without exactly one `octo_run`.
4. `client_id` and `act`, or two actors, naming different agents: refused (`ConflictingAgents`).

A token without `act` is judged as before. An on-behalf-of token whose `act` names a service account that is no agent
and that carries no `octo_agent` (AB#5026, for example the mesh adapter's `LlmMcpSession`) passes unchanged. A token of
MCP's own agent exchange (`client_id` = `act` = agent, scope `octo_api`) is refused with `AgentScopeMissing`, so it never
comes back in. The run-scoped delegated token passes the MCP endpoints (`McpAuthorizationPolicy.IsAgentClientToken`: a
`sub` only together with `act` and either `octo_run` or, for a confirm token, `octo_proposal`) and is exchanged like an agent's client token; identity re-checks it and
issues sub = user, `act` = agent, roles = agent ∩ user recomputed at the exchange
(`octo-identity-services/docs/cross-tenant-authentication.md`, "Agent exchange of a run-scoped delegated token").

| Code | When |
|---|---|
| `InvalidActor` | AB#5550 rule (iii): the `act` claim cannot be read, names no agent of the token's tenant although the token carries `octo_agent`, or a delegated agent token carries no single `octo_run` |
| `ConflictingAgents` | AB#5550 rule (iv): `client_id` and `act` (or two actors of the chain) name different agents |
| `AgentDisabled` | The agent's `Enabled` is not `true` (kill switch; an absent value counts as disabled) |
| `ToolNotGranted` | No grant of the mandate matches the tool |
| `RiskAboveCeiling` | The tool's risk is above the matching grant's `MaxRisk` or above the mandate's `RiskCeiling` (the message says which) |
| `NotAnAgent` | The token carries the agent scope `octo_agent`, but the caller is no agent of the token's tenant (user token, client that is no agent, tenant without agent types) |
| `AgentScopeMissing` | The caller is an agent, but its token does not carry `octo_agent` (an agent client created before AB#9729 option A, or seeded with `octo_api`): such a token would reach the platform unexchanged and without `act`. Give the client the scope `octo_agent` only |
| `ForbiddenForAgents` | The tool is `get_blueprint_snapshot`, which returns attribute values of the tenant that a blueprint update overwrote (`list_blueprint_snapshots` returns none and stays allowed), or it administers identity, agents, tenant backups, secrets or the LLM spend cap (every tool of the client, client secret, API scope and resource, role, user, group, identity provider, external user mapping, e-mail domain rule, cross-tenant grant, client overlay and admin provisioning tools, the agent tools, the tenant dump/restore and secret maintenance tools, and `get_ai_spend`/`set_ai_spend_cap`; `AgentForbiddenTools`). An agent never runs them, whatever its mandate grants or its client's roles: otherwise it could add `octo_api` or roles to its own client, take over `octo-mcpServices-agent-exchange` or create a client outside this check, restore an older, broader mandate or raise its own budget, and so raise its own mandate. This holds under a `Propose` mandate too: such a call never becomes a proposal, so no confirm can run it with the confirming user's rights |
| `ProposeRequired` | The mandate's write mode is `Propose` (or has no value) and the tool is no reading tool, and either the token is no run token (no `octo_run`) or the call may never be stored as a proposal: a tool with a secret parameter (every parameter whose description starts with `SENSITIVE:`, read from the tool's input schema, so a tool added later is covered too; and `create_entity_with_secrets`, `set_entity_secrets`), a tool whose schema cannot be read, a write of a Secret attribute path in `entityData`, a `ckTypeId` that cannot be resolved, or arguments that cannot be shown unambiguously (below). Otherwise a run token's call becomes a proposal (below) |
| `MandateUnavailable` | Fail closed: no `tenant_id` on a token with a client id, the agents or the mandate cannot be read (store error), several agents with the same client id, the agent list at its read limit (`AgentModel.MaxAgents`), no or several mandates, a mandate that does not exist, an archived mandate (MCP `delete_entity` archives) or an entity of another type under the mandate id (AB#10492, `AgentModel.GetMandateAsync`), a risk ceiling outside Low..High |

A refusal is an error result (`isError: true`) whose text is JSON: `isSuccess` false, `errorCode`, `errorMessage` (the
reason), `tool`, `agent`. The tool does not run. Each decision about an agent caller is logged: tool, agent, the agent's
own client (`client_id`, or `act` for a delegated token), the presenting client apart from it, whether it acts on behalf
of a user (never the user's `sub`), run, tenant and code;
refusals at Warning; no token content or arguments.

## Proposals of interactive runs and confirm tokens (AB#8480)

**Propose.** A run token (`sub` = user, one `act` = agent, one `octo_run`) whose call the guard refuses with
`ProposeRequired` does not get a refusal: `AgentProposalFlow.ProposeAsync` stores the call as a `System.Ai/ActionRecord`
with status Proposed and returns a successful tool result with `proposalId` (the runner turns it into a `proposal`
event). The tenant is unchanged. First the run is checked (Security Office M2: identity does not tie `octo_run` to a
run): the `System.Ai/Run` with that runtime id must exist in the token's tenant, carry the user as `InitiatorUserId` and
the agent client as `ActorClientId`, and be Queued or Running; otherwise `InvalidActor` and nothing is stored. The record
is written on a system session (System.Ai 4.15.0 admits no other writer), linked to the run with `RecordedIn`:

| Attribute | Content |
|---|---|
| `Tool`, `ChangeKind`, `TargetRef` | the tool, its kind of change (`create_` Create, `delete_` Delete, pipeline deploy, CK import, blueprint, else Update), `<ckTypeId>/<rtId>` of an entity call |
| `After` | the payload JSON (`ProposalPayload`): tool, canonical arguments, tenant, `payloadHash`, title, description, affected entities, per-attribute changes (before/after), risk, run, user, agent client, `proposedAt`, `expiresAt` (24 h), and while or after it runs `executingBy`, `outcomeCode`, `outcomeSummary`, and for an executed `deploy_workload` `installedChartVersion` (step 9) |
| `Before` | per affected entity its `RtVersion` and the values of the changed attributes and `name`, read with the run's own rights; what the generic read tools do not return only as `{ "isSet": … }` (`runtime-entity-tools.md`) |
| `Status` | Proposed → Executed or Refused; `DecidedBy` the confirming user |

(System.Ai 4.15 names; the CK model's definition ids are `ActionRecord.Tool`, `.After`, `.Before`, `.Status`.)

**What a proposal never stores** (Security Office P5, AB#6062 review of PR 114). A call is refused with
`ProposeRequired` and nothing is stored when the tool has a secret parameter (every input-schema property whose
description starts with `SENSITIVE:`: client, identity-provider and API secrets, passwords, an agent's client secret;
`AgentProposals.SecretParametersOf`), when its schema cannot be read, when `entityData` writes an attribute whose CK value
type is Secret or a Record/RecordArray whose record type holds a Secret member at any depth
(`SecretAttributePaths.MayCarrySecret`; an unreadable record type counts as secret), or the `ckTypeId` cannot be resolved
to tell, and when the call cannot be shown unambiguously
(`AgentProposals.ShapeOf`): the keys `rtId`, `ckTypeId`, `entityData`, `tenantId`, `attributePath` and `value` are read
whatever their casing, so a call spelling `RtId` is shown with its target and its stale check runs; two keys that differ
only in casing, an `entityData` that is no list or has no `ckTypeId`, an item without `attributePath`, or the same
attribute twice are refused, and so is a call with a non-empty `clearSecretAttributes` (the card shows no secret, so it
could not show that a stored credential is cleared). A call whose `tenantId` names another tenant than the token's is
refused before any lookup. The pipeline definition and input of `deploy_pipeline` and `execute_pipeline` carry the
weaker prefix `SENSITIVE: sent only in the CK method call` and stay proposable (a product decision; the security rating
is Low): a proposal is an ActionRecord the runtime-data policy (AB#10115) hides from
everyone but the session owner, read only through the AI service's owner-checked session API, and a deployed definition
becomes tenant data anyway, so no new reader gains access. Known limitation: a definition with inline credentials is
stored in the proposal until it is decided, and an executed proposal keeps its arguments as the audit of the call that
ran (also such a definition); the builder is to use secret references (AB#10157). The arguments of a
proposal that ends Refused or expired here (`ProposalExpired`, `ProposalStale`, `MissingRights`, `ExecutionFailed`) are
emptied (`{}`); its hash, title, changes and outcome stay. `outcomeSummary` is `Executed` on success and otherwise the
error text with secrets removed (`ErrorTextRedactor`), at most 500 characters; a tool's result is never stored.

The canonical arguments sort object keys at every level; `payloadHash` = SHA-256 (lowercase hex) of
`v1\n<tenant>\n<tool>\n<canonical arguments>`.

**Execute.** The AI service confirms a proposal by minting a confirm token for the proposal's owner (identity: on-behalf-of
through the agent client with `octo_proposal=<proposal id>:<payloadHash>`, 5 minutes, no `octo_run`) and calling the stored
tool with the stored arguments. `AgentProposalFlow.ExecutePinnedAsync` runs for every call of such a token, in this order:

1. The token is a confirm token (`sub`, one `act`, `octo_agent`, no `octo_run`; a token with both claims or a repeated
   one is refused by the guard with `InvalidActor`).
2. The hash of the actual call (tenant, tool, canonical arguments) equals the claim's hash - before the mandate
   (Security Office P2); else `ProposalMismatch`.
3. The stored record exists in the tenant, its payload names the same hash (and the hash of its own tool and arguments
   still matches), tenant, user and agent client; else `ProposalMismatch`.
4. It is Proposed and not executing (else `ProposalExpired`, single use), and not past `expiresAt` (`ProposalExpired`,
   recorded Refused).
5. The agent's mandate still admits the tool (enabled, granted, risk); `ProposeRequired` is expected here. Any other
   refusal is `MissingRights` (recorded Refused).
6. Every affected entity is still at its stored `RtVersion` with the stored values (read with the token's rights); else
   `ProposalStale` (recorded Refused).
7. One atomic state change on the record's version (`executingBy` = the user) makes it single use; a second confirm
   loses here and runs nothing.
8. The tool runs with the token's rights (agent ∩ confirming user, exchanged without cache, see below). Success records
   Executed; a failure records Refused with `MissingRights` (the tool's message names a missing permission or 403, or
   its error code is a role requirement of the platform such as `DataModelManagementRequired`, `...AdminRequired`,
   `...RoleRequired`, or the message says "requires the role") or `ExecutionFailed`. The call has run at this point, so a
   failed write of the outcome never turns the result into an error: it is retried once with the version read again and
   otherwise logged; the record then keeps `executingBy` and stays closed for every further confirm. The outcome is saved
   also when the caller disconnects after the call ran (the write does not follow the request's cancellation).
9. AB#10273 (Tyr's condition 2): after an executed pinned `deploy_workload` of an Application (the call admitted through
   a constraint that pins it, e.g. the starter Data App) the `AgentDeployOutcomeRecorder` (a background service, the
   confirm does not wait; at most 32 waits at a time) reads the workload as the system every 5 s, at most 120 s from the
   start of the call (a failed read is retried until then), and
   writes onto the Executed record `installedChartVersion` and `outcomeSummary`: `Executed; installed chart <name>
   <version>` from the communication controller's `DeployedChartVersion` (the version helm installed, System.Communication
   4.23) once the workload is `Deployed` with a `LastSuccessfulStatusAt` after the confirm. A Deployed report older than
   the confirm is the previous deploy and never counts; `Error`, a missing version or no report in time are recorded as
   such, with no version. For the data app with an empty `ChartVersion` this is the only record of what was installed.

Known limitation (v1, Security Office L7): steps 6 and 8 are two reads, not one transaction. A write of another caller
between the stale check and the tool's own write is not detected, because the generic write tools take no expected
version and the pinned arguments cannot get one added (the hash pins them). The knowledge tools that accept
`expectedVersion` honour it when the proposal's arguments carry it. The window is the few milliseconds between the
check and the write.

The exchanger (`AgentTokenExchanger`) never caches the downstream token of a confirm token and never serves one from the
cache, so a replayed confirm token reaches identity again; the record's state still refuses it. The proposal record is
read by people only through the AI service's owner-checked conversation API. The transport
(`McpAuthorizationPolicy.IsAgentClientToken`) admits a token with a `sub` only with `act` and exactly one of `octo_run`
and `octo_proposal`; a token with both, or neither, is refused before any filter runs.

Known limitation (Security Office, low): a proposal of a tool that names no entity (`deploy_pipeline`,
`import_ck_model`, the blueprint tools) records no before-values, so a confirm within the 24 h runs the pinned
definition also when the pipeline, model or blueprint changed in between; the person confirms the definition the card
shows. Tracked in AB#10157.

`resources/read` gets the same check (`AgentMandateFilter.ReadResourceFilter`): an agent's client, and a run or confirm
token whose `act` names an agent, reads no MCP resource
(`knowledge-page://`, `knowledge://`, `ck-schema://`), enabled or not (`ForbiddenForAgents`, `AgentDisabled`), and a
token with `octo_agent` whose caller is no agent is refused (`NotAnAgent`); the refusal is a JSON-RPC error
(`InvalidRequest`) with code and reason. An agent reads knowledge through the tools its mandate grants. Users and
clients that are no agent are unaffected.

The lookup runs as the system, because an agent's client usually cannot read the agent types, and only in the token's own
tenant: an agent of another tenant with the same client id is never consulted. There is **no cache**: every call reads the
agent and its mandate, so a disable or a grant change takes effect on the next call. The dynamic CK method tools have no
risk annotation and count as Low.

## Mandate

| Value | Default | Rule |
|---|---|---|
| `toolGrants` | none (grants nothing) | Each `toolPattern` is a tool name of this server or a prefix ending in `*` that matches at least one; a bare `*` is refused. An unknown name is refused with `UnknownTool` and a message naming it; nothing is written |
| `maxRisk` of a grant | Low | At most the mandate's `riskCeiling` (`RiskAboveCeiling`); always written explicitly |
| `riskCeiling` | Low | Low, Medium, High. Lowering it below a kept grant is refused |
| `changeBudgetPerRun` | 0 | 0 or more |
| `writeMode` | Propose | Propose or Direct |
| `allowedCkTypes` | absent | `Model/Type` ids; `[]` on update clears the list |
| `argumentConstraints` of a grant | absent | A JSON object; enforced by the guard (AB#10273, see above) |

The tool names come from the risk registry (`IToolRiskRegistry`), i.e. the static tools of this assembly; the dynamic
CK method tools cannot be granted yet.

The engine materialises no defaults inside records, so a stored grant without `MaxRisk` reads as Low
(`AgentModel.ReadMandate`). A mandate may govern several agents (a blueprint can share one); `update_agent` refuses to
change such a shared mandate (`SharedMandate`) and offers `mandateRtId` to switch the agent instead.

A change of instructions, model or mandate raises the agent's `Version`; name, autonomy, runner, sponsor and roles do
not.

## Service-account client and its secret

The client gets the id `agent-<name in lower-case words>` (or `serviceAccountClientId`), grant type
`client_credentials`, scope `octo_agent` (never `octo_api`, see below), a required secret and exactly the roles of `roles` (none by default). The secret
is never in a response, an error message, a log line or the `Agent` entity: `clientSecret` is passed to `CreateClient`
only (the secret-carrying identity methods need `Methods:Identity:EnablePasswordMethods`), and without it a random secret
is generated and discarded. The agent runtime does not use that secret: it obtains the agent's credential through its
own path (run-scoped agent tokens and the key reveal at run start in octo-ai-services). Until then a person who needs
to run as the agent sets a new secret with `update_client_secret`.

## Agent tokens reach the platform only through MCP (AB#9729, option A)

Invariant: a token of an agent's client is usable only through the MCP service and only for tools its mandate grants.

- **Scope `octo_agent`.** The agent client holds the API scope `octo_agent` (System.Identity.Bootstrap 1.12.0), which is
  attached to the MCP resource indicator only. Identity issues it on every token of an agent client (also when the
  request names no scope) and gives an agent client tokens only through `client_credentials` with no other scope.
- **Refused everywhere but here (AB#6054, deny by default).** Not every platform API requires `octo_api` (GraphQL queries
  of the asset repository require no scope), so the services refuse the agent scope instead: `UseOctoTenantAuthorization()`
  of octo-common-services answers a token whose scope contains `octo_agent` with **`403`, error code
  `AgentTokenNotAccepted`** (`{"statusCode":403,"statusDescription":"Forbidden","code":"AgentTokenNotAccepted","message":…}`)
  on every endpoint that is not marked `.AllowAgentTokens()`. Only the two `MapMcp` routes of this service carry the
  marker (`OctoMcpEndpoints.MapOctoMcpEndpoints`). The same rule holds in the SignalR hubs of the
  communication controller and the AI service (`HubException` `AgentTokenNotAccepted`), the inbound routes of the Mesh
  Adapter (`403`, `error_code="agent_token_not_accepted"`), the platform services and CK method calls on the bus
  (`METHOD_FORBIDDEN`, reason `agent-token-not-accepted`).
- **Transport.** `McpAuthorizationPolicy` admits `octo_agent` only on a client token (no `sub`) or a run-scoped delegated
  token (a `sub` with `act` and `octo_run`, AB#5550) or a confirm token (a `sub` with `act` and `octo_proposal` instead of
  `octo_run`); any other user token with `octo_agent` only is refused at the endpoint, a user token that also carries `octo_api` passes the transport and is
  refused by the agent check (`NotAnAgent`). Only the two MCP endpoints admit agent tokens (policy
  `McpEndpointPolicy`); the REST controllers of this service (system diagnostics, file transfer) keep the platform-scope
  policy `McpTransportPolicy`, so an agent token never reaches them.
- **Agent check.** `AgentMandateGuard` refuses a token with `octo_agent` whose caller is no agent of the token's tenant
  (`NotAnAgent`: a user token, a client that is no agent, a tenant without agent types, an agent of another tenant with
  the same client id). An agent is then checked against its mandate as above.
- **One exchange point.** For every downstream call `McpSessionContext.ResolveAccessTokenAsync` exchanges the agent token
  (`IAgentTokenExchanger`, RFC 8693) for a five-minute `octo_api` token of the agent client with `act` = the agent client
  id, presented by MCP's confidential client `octo-mcpServices-agent-exchange` in the agent's own tenant. The result is
  kept per agent token until 30 seconds before it expires. Because of this cache, a role removed from the agent client (`update_agent` roles) reaches its downstream calls only when the cached token expires (at most about four and a half minutes); disabling the agent or changing its grants takes effect on the next call (the mandate check reads them every time), so switch the agent off first when it must stop at once. The exchange uses its own HTTP client that validates the identity service's TLS certificate (`Mcp:AgentExchangeAcceptAnyServerCertificate` turns that off, development only). The agent token itself is never sent downstream: when no
  exchange is possible the tool gets the error "the agent token could not be exchanged". An agent never acts in another
  tenant ("an agent acts only in its own tenant"), and the public device client never exchanges an agent token.
- **Exchange client.** MCP registers `octo-mcpServices-agent-exchange` in every tenant through its identity data
  (token-exchange grant only, scope `octo_api`, confidential) with the secret `Mcp:AgentExchangeClientSecret`
  (`OCTO_MCP__AGENTEXCHANGECLIENTSECRET`, Vault in cluster deployments). A changed secret is registered again on the next
  start (fingerprint `McpAgentExchangeClientFingerprint` in the system tenant configuration; child tenants receive the
  identity data on every start). **Without a secret** nothing is registered and every downstream call of an agent is
  refused (fail closed); MCP logs a warning per tenant at start.

Identity's side (who may exchange, what the issued token carries):
`octo-identity-services/docs/cross-tenant-authentication.md`, "Agent token exchange".

## Tests

`tests/McpServices.Tests/Tools/AgentToolsTests.cs`: an in-memory repository plus the CK method fake of the identity
client. Covered: tenant-admin gate (the agent's own role-less client, another role-less client, a user without an admin
role; reads still work), agent callers (own and other agent's client, on-behalf-of token, failed lookup), the write
channel on the writing sessions only, the generic entity tools without channel, narrow defaults, unknown tool (name in the message, nothing written), prefix grants, ceiling, a caller
without write rights (refused, identity untouched), identity failure (entities removed, secret not echoed), roles, shared
mandate, version raise, kill-switch order in both directions, list/get, risk classification.

`tests/McpServices.Tests/Services/AgentMandateGuardTests.cs`: every refusal code, grant patterns, `MaxRisk` absent and
unknown, the kill switch and grant changes on the next call (no cache), every fail-closed path, the tenant boundary and
on-behalf-of tokens. `AgentMandateFilterProtocolTests.cs`: the filter in the real server over in-memory MCP pipes (refused
calls never run the tool; callers that are no agent are unaffected; a run token's write becomes a proposal; a confirm
token runs its pinned call once and nothing else, also under a `Direct` mandate and for a forbidden tool with the real
guard; `resources/read` refuses run and confirm tokens; secret parameters of every tool of the server are found).

`AgentMandateActRulesTests.cs`: the `act` rules (i)-(iv) and abuse case A6, one test per variant.
`AgentProposalFlowTests.cs`: propose (A5, M2, secret parameters and attributes, key casing and ambiguous keys) and
confirm (P2-P8, A9, A13, tampered record, another tenant, outcome write failures, purged arguments).
`AgentProposalStoreTests.cs`: the ActionRecord and Run attribute names the store reads and writes.
`AgentTokenExchangeTests.cs`: the transport shapes of run and confirm tokens, the one exchange point (also for a
confirm token, never sent itself, never cached) and the exchange client registration.
