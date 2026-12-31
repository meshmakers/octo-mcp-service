---
description: Adapter pool queue, blueprint catalog refresh and snapshots, scratch tenants with AI toggles, delete_tenant disableFeatures, API secret write errors.
applies_to: **/Tools/{DataFlowTriggerDeploymentSite,TenantManagement,AiLifecycle,ApiSecret,Blueprint}Tools.cs, **/Services/{IdentityForbiddenMessage,AiClientContext}.cs
---

# Administration tools

## Adapter pool queue tools

`get_adapter_pool_queue` and `cancel_queued_execution` (in `DataFlowTriggerDeploymentSiteTools`) are the MCP
third of the queue surface the leasing concept asks for — the same view Refinery Studio and
`octo-cli` show, all three read one endpoint (`GET {tenantId}/v1/adapterPool/{id}/queue`); the cancel runs the CK method
`AdapterPool.CancelQueuedExecution-1` (role `CommunicationManagement`, see `ck-method-clients.md`). Three properties are design
decisions, not implementation detail, and a future "improvement" is most likely to undo exactly
these:

- **Never summarise position into one number.** The pool serves borrowing tenants round-robin, so an
  entry carries `positionInTenant` *and* `tenantsAheadInRotation`; item 1 of the tenant whose turn is
  next runs before item 2 of the tenant being served now. The tool description says so explicitly,
  because the AI reading it is precisely the consumer that would otherwise compute a helpful,
  wrong rank. `AdapterPoolQueueToolsTests` pins that no response property is rank-shaped.
- **`AlreadyLeased` (declared error `EXECUTION_ALREADY_LEASED`, REST 409) and `NotFound`
  (`QUEUED_EXECUTION_NOT_FOUND`, REST 404) are outcomes of a call that worked**, so `IsSuccess`
  stays `true` and the distinction travels in `Outcome`/`WasCancelled`. Reporting the 409 as a
  failure invites a retry, and retrying is not what the caller should do — interrupting the running
  pipeline is a **different operation** on a different path.
- **`cancel_queued_execution` is `High`, not `Medium`.** The risk taxonomy of `tool-conventions.md` would read one queue
  entry as a "single-instance delete", but the work item is destroyed rather than archived and every
  other destructive verb in this family pauses the worker. An AI discarding a tenant's queued nightly
  run without the user seeing the proposal is the case the approval gate exists for. It also requires
  `confirm=true`, as every destructive tool does.

An empty queue is an idle pool and answers `IsSuccess = true`. Manual (non-pooled) adapters have no
queue at all and therefore no tool — that asymmetry is intended.

## Scratch tenants, AI toggles and `delete_tenant disableFeatures`

An agent can work in and clean up the scratch tenants it creates without a human login (`octo-identity-services/docs/tenant-provisioning.md`, "Scratch tenants").

- `create_tenant` takes `scratch` (SDK `CreateTenantAsync(.., scratch: true)`): the client-credentials client of the parent that makes the call becomes
  administrator (`TenantOwners`) of the new tenant. The asset repository answers 403 for a user session or another tenant's token - a plain user
  MCP session cannot create a scratch tenant.  `restore_tenant` has no scratch flag: restore into a tenant created with `create_tenant scratch=true` using the child token - the scratch record survives the restore.
- `enable_ai` / `disable_ai` (`AiLifecycleTools`, High) close the gap of the fourth tenant capability: a tenant with AI Services enabled used to need
  octo-cli `DisableAi` before `delete_tenant`. They use the new `OctoServiceUrls:AiServiceUrl` (default `https://localhost:5019/`; **deployments must set
  `OctoServiceUrls__AiServiceUrl`** or the AI tools fail with the missing-configuration message) and `IOctoServiceClientFactory.CreateAiClient`.
- `get_ai_spend` (Low) / `set_ai_spend_cap` (High, `confirm=true`, reason required) (`AiSpendTools`, AB#8690) read and set the monthly LLM
  spend cap of the central-key LLM gateway, like octo-cli `GetAiSpend` / `SetAiSpendCap`. `get_ai_spend` without `targetTenantId` reads the
  resolved tenant itself; with it, and for `set_ai_spend_cap`, the session must be of the system tenant with the role `AiBudgetAdmin` - the AI
  service refuses everybody else (403), the tool adds no permission of its own. Every change is audited by the AI service. Without `keySource`
  the tenant keeps its stored key source (`CentralKey` when it has none yet).
- `delete_tenant` takes `disableFeatures` (requires `confirm=true`): reads the child's capability status, switches off every enabled one - AI Services,
  Communication, Reporting, Stream Data - through the SDK `TenantFeatureDisabler`, then deletes. All of it with **the session's token for the child tenant**
  (`McpSessionContext.ResolveAccessTokenAsync(server, child)`: the home token when the session is the child's, else an RFC 8693 exchange): the capability
  endpoints belong to the child's own administrator and refuse the parent's token. The response lists `disabledFeatures`; a capability that stays enabled
  (Stream Data with activated archives answers 409 naming them) lands in `featuresStillEnabled` and the tenant is **not** deleted - archives are reported,
  never deleted. A client-credentials session cannot exchange its token for a child (the exchange needs a user); it gets a clear error and uses the child's
  own session (a client-credentials token for the child) or octo-cli `Delete --disable-features`.
- Tests: `ScratchTenantToolsTests` (create flag, disableFeatures order, archives, no child token, enable/disable AI).

## Starter tenant: `create_tenant starter=true`

`create_tenant starter=true` (`StarterTenantSequence`) leaves a new child tenant app-ready, in one call or - when the steps need longer
than one call's budget - in a few calls (see *Call budget* below):

1. `create_tenant` - create the child. An existing child is resumed (`skipped`) only when an earlier starter call can have left it so:
   the caller already reaches it (the tool never provisions the caller into a tenant it did not just create), and either `System.Ai.Starter`
   is installed and no site is parked (Communication on, no deployment site yet, or the starter's setup window: the only site is Pending or
   Deployed, or the starter was installed less than `StarterSetupWindow` = 5 min ago, because the platform's enable creates the default site
   before the features show Communication on, AB#10256), or the tenant has no blueprint installation besides
   the platform's base blueprints and no deployment site at all. The base blueprints are the five the platform's services apply to every
   new child tenant on their own (AB#10080): `System.UI.TenantCockpit`, `System.UI.EntityForms`, `System.TenantMode`,
   `System.Identity.Bootstrap`, `System.Notification.Bootstrap` (exact names, any version; `StarterTenantSequence.BaseBlueprintNames`).
   Every other existing tenant, also one parked with `disable_communication` (sites kept Undeployed, Communication off, outside the setup
   window; a tenant parked within the window is not told apart and its starter setup continues) or one with any further
   blueprint, fails here with "exists" (naming the blueprints) and nothing is changed; this refusal promises no resume. Any read error
   refuses too. Installations recorded only as a dependency (e.g. System.Ai.Builder of a failed starter install) count as none. When a
   first call created the tenant but failed at `provision_admin`, the caller has no access yet - run `provision_current_user_as_admin` with
   `targetTenantId` set to the tenant, then call again: the call resumes from `install_blueprint` (the error text of the failed call and the refusal say so);
2. `provision_admin` - provision the calling user as the child's administrator, unless the session's token exchange for the child already works
   (identity sets a new tenant up asynchronously, so the provisioning and the exchange are retried). The session token (AB#10080): before
   anything is created and again before this step, the caller's tokens (the session token and the token for the parent) must stay valid for
   2 minutes. A stored session token (`authenticate`) that does not is refreshed with its refresh token, also when the local clock still
   holds it valid; a token that came with the request (the MCP client's bearer) cannot be renewed by the server, so the call is refused
   before anything is created ("Re-authenticate ... Nothing was created"). When identity refuses the provisioning as expired
   (`METHOD_FORBIDDEN`, reason `token-expired`), the stored token is refreshed once and the provisioning retried at once; a token that
   cannot be refreshed, or is still refused after the refresh, fails the step at once with a re-login message instead of 15 retries;
3. `install_blueprint` - the newest `System.Ai.Starter` of the tenant's blueprint catalogs (or `starterBlueprintId`), which brings
   `System.Ai.Builder` (the knowledge pages and, from Starter 1.1 / Builder 1.2, the builder agent) as a dependency; skipped when a starter
   is already installed. It runs **before** any enable (AB#8452): the platform then enables Communication for the blueprint itself
   (AB#9578; AI Services only on some clusters, not on test-2), and only in that case does the communication controller deploy the default site and Mesh Adapter
   (`StarterDeploymentService`);
4. `enable_communication` - the tool reads the tenant's features until the platform enabled Communication (only Communication: the tool
   never waits for AI Services, which one of its own later steps enables, AB#10080). The wait ends after 15 reads 3 s apart, 45 s after the
   starter's install time (`InstalledAt`, so the wait is bounded across calls) or when the call budget runs low. `done` "enabled by the
   platform"; when the platform's time is over the tool enables it itself (`done`, "fallback"); when only the budget ended the wait, the
   call returns its progress and the next call continues the wait; `skipped` when it was on when the call started - before the starter
   install, or (a resumed starter tenant) after it, by the platform or an earlier call's fallback;
5. `deploy_defaults` (AB#8452) - makes sure the default site and adapter are deployed, also on the fallback path where the controller deploys
   nothing. Invariant: only the shape of a fresh tenant by the controller's rule (exactly one Cloud site hosting exactly one adapter and,
   since AB#10273, otherwise only Undeployed Applications seeded by a platform blueprint, which stay Undeployed; read from the tenant repository with the caller's rights, `StarterDefaults`), only what is `Undeployed`, never an
   undeploy, and never a tenant whose Communication was on when the starter went in during this call (`skipped`, its sites are left as
   they are). The tool cannot see the order otherwise (the features carry no enable time): a tenant whose starter was installed before
   this call - by an earlier starter call, or by hand on a tenant the resume guard admits - counts as a resumed starter tenant. On
   the platform path - also a resumed starter tenant whose Communication is on (AB#10080) - it first waits for the controller: up to 20
   reads 3 s apart, until 45 s + 60 s after the starter's `InstalledAt` (`PlatformEnableGrace` + `ControllerDeployGrace`, bounded across
   calls), and only while 5 s of the call budget are left. When only the budget ends the wait, the call returns its progress (it never
   deploys beside a controller that still has time); afterwards it deploys only what is still `Undeployed`. On the fallback
   path it deploys at once (`RtDeploymentSite.Deploy`, then `RtAdapter.Deploy`). The adapter comes Online once the operator rolled it out;
6. `enable_ai` - `done` "by the platform" when the platform enabled AI Services meanwhile, else enabled by this call at once (no wait: not
   every cluster enables AI for the starter - test-2 does not - and `enable_ai` is idempotent); `skipped` when it was enabled when the call
   started;
7. `default_spend_cap` (AB#9572) - only when the parent is the system tenant (the platform operator's starter path): asks the AI service
   (`IAiServicesClient.ApplyStarterDefaultSpendCapAsync`, `POST system/v1/aiSpendCaps/{tenantId}/starterDefault`, caller's token for the
   system tenant, role `TenantManagement`) for the cluster's default monthly LLM cap on the central key. The request has no amount; the AI
   service takes it from `StarterSpendCap:DefaultTenantSpendCapEur` and never changes an existing entry. `done` = created, `skipped` = the
   tenant had an entry (`exists`), no default is configured (`notConfigured`), the parent is not the system tenant, or the AI service refused
   the caller (401/403); in all skipped cases without a new entry the tenant stays at key source None and the LLM gateway stays closed for it.
   Other errors fail the step;
8. `verify_ready` (AB#9573) - reads, with the caller's own rights in the child (the read path of `knowledge_search`), the ready state: Agent
   `builder-agent` enabled, Mandate `builder-mandate` with write mode Propose, Client `builder-agent-client` (the agent's service account) and
   the knowledge page `app-index`; then the default site and adapter: it fails unless both are `Pending` or `Deployed` (Undeployed, Error,
   Disabled or an unreadable state: no pipeline would run) and names how to deploy them by hand. Its detail names the adapter state and the LLM cap of step 7. It changes nothing and is never
   skipped; a starter without the builder agent (System.Ai.Starter 1.0.0) installs but fails here, naming what is missing.

When no step failed but step 7 left the tenant without a cap, the message says the tenant is set up but **not app-ready for LLM use** (LLM
gateway closed until an `AiBudgetAdmin` sets a cap); "app-ready" is only claimed with a central-key cap above 0: a kept entry with key source None or a cap of 0
keeps the gateway closed and the message says so.

**Call budget** (AB#10080). MCP clients give up on a tool call after 60 s, and the server cancels the handler with it. So one call spends at
most `CallBudget` (35 s) on its steps and returns within about 45 s: a step starts only while its reserve is left (`install_blueprint`
20 s, every other step 10 s; a started step is never cut off). When the next step cannot start, the call returns **progress, not an error**:
`isSuccess=true`, `inProgress=true`, `nextStep` (the step the next call starts with), the finished steps as they are and the rest
`pending`, and a message saying to call again. Call `create_tenant starter=true` again with the same `childTenantId` until `inProgress`
is false. Where a call stops depends on the platform's timing: before `install_blueprint` when create and provision took more than 15 s,
in the wait for Communication when the platform is slow to enable it, in the controller wait of `deploy_defaults`, or before a later step.
A budget stop only falls where the resume guard lets the next call continue, and neither the budget nor a client cancel splits two units:
`create_tenant` with `provision_admin` (a created but unprovisioned tenant would need `provision_current_user_as_admin`; its attempts may
run past the 35 s budget up to 40 s after the call started, so the call stays within 45 s), and the fallback
enable of `enable_communication` with `deploy_defaults`. Both ignore the request's cancellation and are bounded by their attempts and the
budget (so does the controller wait); the wait for Communication and the gaps between the other steps stop on a cancel, and the step that
would come next is reported as failed ("cancelled").

`starterSteps` lists every step with `done`, `skipped`, `failed`, `notRun` or `pending`; on a failure `failedStep` names the step and the steps
after it are `notRun`. Calling the tool again with the same `childTenantId` completes the remaining steps and skips the finished ones (each step detects
by the tenant's state whether it is done: the caller's access, the installed starter, the enabled capabilities, the deployed site and adapter);
the error text says so only where the resume guard allows it: nothing after a refused `create_tenant`, "run `provision_current_user_as_admin`
with targetTenantId, then call again" after `provision_admin` and after a `create_tenant` that was cancelled or timed out (the tenant may exist), "call again"
after every later step. A tenant token that runs out within the margin is first exchanged again from the home token; the home token is
refreshed only when that does not help. When `deploy_defaults` itself failed, a repeated call takes the platform path on the resumed
starter tenant and deploys what is still `Undeployed` once the controller's time is over (AB#10080; before, it left them alone and
`verify_ready` failed). A tenant whose Communication was on when this call installed the starter keeps its sites as they are; if `verify_ready`
fails there, deploy them by hand (octo-cli `DeployDeploymentSite`, then `DeployWorkload`; MCP `deploy_workload` for the adapter). `starterBlueprintId` must name a `System.Ai.Starter` blueprint; another id is refused before anything is created.

The steps in the child run with the caller's token for the child (RFC 8693 exchange), and identity issues that only for a user. So `starter=true`
is **refused before anything is created** for a client-credentials caller and together with `scratch=true`; no half-provisioned tenant is left.
Tests: `StarterTenantToolsTests`, `StarterReadyCheckTests`, `StarterDefaultsTests`.

## Blueprint catalog refresh

`refresh_blueprint_catalogs` (`BlueprintTools`, Medium) mirrors octo-cli `RefreshBlueprintCatalogs`: SDK
`IAssetServicesClient.RefreshBlueprintCatalogsAsync(catalogName)` (`POST system/v1/blueprints/catalogs[/{name}]/refresh`,
always forced, `DataModelManagementPolicy`). A blank name means all catalogs (same rule as SDK and CLI); a name with other characters than ASCII letters, digits,
`.`, `-`, `_` (or `.`/`..`) is refused before the call, because the SDK puts it into the path unescaped. The per-catalog
`Results` go on the wire as-is; any `Failed` entry makes `IsSuccess = false` (the CLI exits non-zero) while `Results` and
the counts stay set. A 404 for a named catalog becomes `ErrorCode = CatalogNotFound` (`BlueprintTools.CatalogNotFoundCode`);
everything else goes through `ServiceProblemMessage` (403 becomes `DataModelManagementRequired`). The refresh reaches only the
asset-repository replica that answers; the tool description says so - drop that sentence once the asset repository
refreshes every replica.
Tests: `BlueprintToolsTests` (refresh section), `DataModelManagementRequiredTests`.

## Blueprint snapshots: can a change be undone, which values did it overwrite

- `preview_blueprint_update`, `update_blueprint` (also `dryRun`) and `install_blueprint` return the verdict of the asset repository
  (`reversibility`; the install one per changed blueprint in `snapshots`), the attributes whose old value is lost (`notRestorable`),
  `snapshotError` in the preview and `snapshotId` in the result. `Message` says the verdict in words.
- **A null verdict means not known, never yes.** The MCP serializer leaves out nulls; the SDK DTOs write `reversibility` and
  `snapshots` always, so the answer still carries the null. Keep that: a missing member reads like "no problem".
- `allowWithoutSnapshot` (default false) sends `snapshot: AllowWithout`. An asset repository older than the snapshots ignores it: the
  operation runs and `Message` says that it is not known whether the values were saved.
- `Message` of an update and an install names the backup state: saved as snapshot `<id>`, not saved, or not known. "Saved" needs a
  proof (`HoldsOverwrittenValues`), an id alone is none: with the causes `NoSnapshot`, `MigrationMode` and `SnapshotTooLarge` the
  snapshot holds none or only a part of the values; without a verdict, or with a cause this version does not know, it is not known.
- For an install with an empty `snapshots` it is one sentence for both reasons (no installed blueprint changed, or nothing is saved
  here), because the answer does not tell them apart: if one changed, there is no way back.
- An operation stopped because of its snapshot fails with `ErrorCode` `BLUEPRINT_UPDATE_RUNNING`, `BLUEPRINT_SNAPSHOT_TOO_LARGE` or
  `BLUEPRINT_SNAPSHOT_FAILED`. The text is the detail of the service, which says whether something was changed; add no such claim.
- `list_blueprint_snapshots` (Low, agents may call it) returns no values. `get_blueprint_snapshot` (Medium; an agent is
  always refused with `ForbiddenForAgents`, whatever its mandate grants) returns the overwritten values, paged by entity
  (`take` 100, at most 1000, larger refused); the asset repository withholds what the caller may not read (`isWithheld`, `isIncomplete`). An asset repository without the endpoints:
  `ErrorCode = BlueprintSnapshotsUnsupported`.

Tests: `BlueprintSnapshotToolsTests`.

## API secret writes: 403 names the missing role

The write tools of `ApiSecretTools` (create/update/delete for client and API resource) return `IdentityForbiddenMessage.Describe(ex)` as
`errorMessage`: for a `403` the `message` of the identity body verbatim (`{"message": "...requires the role 'SecretManagement'..."}`;
the SDK keeps the body in the exception text), for a 403 without body or `message` a generic access-denied text that names
`SecretManagement`, for every other error the exception text. The tool descriptions state that writes need the tenant role `SecretManagement`
(`TenantManagement`/`UserManagement` only while the cluster runs `SecretManagementRoleEnforcement=Warn`). Tests: `ApiSecretToolsTests`.
