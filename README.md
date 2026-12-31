# OctoMesh MCP Service

A comprehensive Model Context Protocol (MCP) server for OctoMesh Construction Kit operations, exposing **213 tools** that mirror the full surface of `octo-cli`, the asset-repo GraphQL transient + persisted query APIs (including the `availableArchivePaths` studio introspection), plus generic CK-type CRUD. AI assistants get direct access to tenant administration, identity management, communication-controller, blueprints, time-series queries + aggregations, reporting, and large-file transfers — without ever invoking the CLI or sending GraphQL.

## 🚀 Features

### **Platform Administration (~140 tools)**
- **Tenant lifecycle**: create, attach, detach, clean, clear cache, dump, restore
- **Identity** (Users, Roles, Groups, Clients, Identity Providers): full CRUD + cross-tenant mappings + admin provisioning
- **API access control**: API resources, API scopes, API secrets (client and resource variants)
- **OAuth client mirroring**: auto-provision flagged ClientCredentials clients into sub-tenants

### **Asset Repository (~26 tools)**
- **Blueprints**: install, history, preview/apply update, uninstall with cascade
- **CK model libraries**: catalog browse, dependency resolution, fix-all
- **Runtime CK model + entity import/export** (file-based, via streaming upload/download endpoints)

### **Communication Controller (25 tools)**
- **Adapters + pipelines**: deploy, execute, debug capture, schema discovery
- **Data flows + triggers + pools**: deploy/undeploy + status
- **Workload CI/CD rollout** (Epic 3054): chart-version staging, deploy, bulk pipeline reassignment

### **Time Series, Reporting, Diagnostics (19 tools)**
- **Stream data + archives**: enable/disable, activate, freeze + rewind rollups
- **Reporting service**: enable/disable
- **Runtime log-level reconfiguration**: dispatches to all 6 backend services

### **File transfers (9 tools + 2 HTTP endpoints)**
- Multi-GB streaming uploads + range-enabled downloads, disk-backed buffers, 30 min TTL
- Tenant dump → downloadId, tenant restore via TUS-resumable upload
- CK model + runtime model import (with job polling) and export (with download URL)

### **Runtime + Stream Data Aggregations (12 tools)**
- **Runtime aggregations**: scalar + grouped (`avg(Power) group by Region`, `count(*)` …)
- **Stream-data queries**: raw rows, scalar aggregation, grouped aggregation, time-bucket downsampling
- **Archive metadata**: bulk storage stats (row count / on-disk size / health), rollup query metadata incl. sources, resolution-aware series query and measured archive coverage per ladder rung
- Mirrors the asset-repo GraphQL transient-query surface so AI clients don't need GraphQL at all

### **Generic CK CRUD + Schema Discovery (15 tools)**
- **Universal entity management**: query/create/update/delete for any CK type
- **Schema discovery**: list types/models, get type schema, navigate associations
- **Tool monitoring**: usage statistics, parameter validation, health endpoints

## 🔧 Installation & Setup

### **Prerequisites**
- .NET 8.0 or later
- MongoDB instance
- OctoMesh Runtime Services

### **Configuration**

1. **Update appsettings.json**:
```json
{
  "DynamicTools": {
    "EnableDynamicToolGeneration": true,
    "MaxQueryResultLimit": 1000,
    "EnableToolStatistics": true,
    "CkTypeGraphCacheDurationMinutes": 30,
    "PreloadModels": ["System-1.0.0", "Basic-1.0.0"]
  },
  "Runtime": {
    "MongoDB": {
      "ConnectionString": "mongodb://localhost:27017",
      "DatabaseNamePrefix": "octo_"
    }
  },
  "OctoServiceUrls": {
    "AssetServiceUrl": "https://localhost:5001/",
    "IdentityServiceUrl": "https://localhost:5003/",
    "CommunicationServiceUrl": "https://localhost:5005/",
    "BotServiceUrl": "https://localhost:5007/",
    "ReportingServiceUrl": "https://localhost:5009/"
  }
}
```

`OctoServiceUrls` configures the backend service endpoints reached by the SDK-based platform-admin tools. Override per-environment via env vars: `OCTO_OCTOSERVICEURLS__ASSETSERVICEURL=https://asset.prod.example.com/` etc.

**AI service client (AB#9188).** The AI service calls the knowledge tools on every AI tenant's route with one token of
the system tenant (client `octo-ai-adapter`, which the AI service registers itself). This service trusts exactly that
client for cross-tenant service calls by default: `Mcp:AiServiceClientId` (`OCTO_MCP__AISERVICECLIENTID`, default
`octo-ai-adapter`) is appended to `TenantAuthorization:CrossTenantServiceClientIds`. No per-cluster value is needed; an
empty value switches the default entry off, a `*` pattern is refused at startup, entries set under
`OCTO_TENANTAUTHORIZATION__CROSSTENANTSERVICECLIENTIDS__<n>` stay. The trust counts only for a token of the system
tenant: a client of the same id created in another tenant is refused on foreign tenant routes.

2. **Start the Service**:
```bash
cd src/McpServices
dotnet run
```

3. **Register with Claude Code (recommended)**

   The MCP service speaks HTTP+SSE natively — register it directly with the `claude mcp add` CLI. No stdio shim needed.

   **Local dev** (against `dotnet run` on port 5016):
   ```bash
   claude mcp add --transport http --scope user octomesh http://localhost:5016/mcp
   ```

   **Remote environment** (e.g. `test-2`):
   ```bash
   claude mcp add --transport http --scope user octomesh-test-2 https://mcp.test-2.mm.cloud/mcp
   ```

   Verify both are reachable:
   ```bash
   claude mcp list
   # octomesh:         http://localhost:5016/mcp (HTTP) - ✓ Connected
   # octomesh-test-2:  https://mcp.test-2.mm.cloud/mcp (HTTP) - ✓ Connected
   ```

   Then restart your Claude Code session so the tool catalogue is enumerated. First call against the server should be `authenticate(tenantId="<your-tenant>")` to start the OAuth Device Flow; `check_auth_status` confirms once you've completed the browser login.

   Scope options:
   - `--scope user` — available in every project (recommended for remote endpoints)
   - `--scope local` — current project only (recommended when the URL is checkout-relative)
   - `--scope project` — committed to a `.mcp.json` in the repo (recommended when teams need a shared remote MCP)

4. **Configure Claude Desktop** (alternative)

   Claude Desktop also supports HTTP transport via its `claude_desktop_config.json`:

   - macOS: `~/Library/Application Support/Claude/claude_desktop_config.json`
   - Windows: `%APPDATA%\Claude\claude_desktop_config.json`

   ```json
   {
     "mcpServers": {
       "octomesh-local": {
         "type": "http",
         "url": "http://localhost:5016/mcp"
       },
       "octomesh-test-2": {
         "type": "http",
         "url": "https://mcp.test-2.mm.cloud/mcp"
       }
     }
   }
   ```

   Multiple environments register as siblings — each gets its own tool namespace (`mcp__octomesh-local__*`, `mcp__octomesh-test-2__*`). The local-dev HTTPS port `5017` works the same way — point the URL at `https://localhost:5017/<tenantId>/mcp` if your dev profile binds HTTPS instead of HTTP.

   **Note on legacy stdio bridge:** earlier versions of this repo shipped `src/mcp-bridge.js`, a Node-based stdio→HTTPS shim that was required when Claude Code only spoke stdio. That shim is removed — Claude Code 1.0+ and recent Claude Desktop both speak HTTP MCP directly, which is simpler, supports per-call tenant routing via the tool parameter (instead of being baked into the bridge URL), and doesn't need `NODE_TLS_REJECT_UNAUTHORIZED=0`.

## 🛠️ Available Tools

> **219 tools total.** Most tools mirror the corresponding `octo-cli` command (snake_case naming); the aggregation + persisted-query + archive-path-introspection tools mirror the asset-repo GraphQL transient + persisted query surface. All platform-admin tools accept an optional `tenantId` parameter that falls back to the URL route. Destructive operations require an explicit `confirm: true` parameter (no silent state changes).

### **Authentication & Identity Bootstrap** (4)
`authenticate` · `check_auth_status` · `whoami` · `list_tenants`

### **Tenant Lifecycle** (11)
`get_tenants` · `get_tenant_features` · `create_tenant` (`scratch`, `starter`) · `delete_tenant`<sup>‡</sup> (`disableFeatures`) · `clean_tenant`<sup>‡</sup> · `attach_tenant` · `detach_tenant` · `clear_tenant_cache`<sup>‡</sup> · `update_system_ck_model` · `dump_tenant`<sup>📁</sup> · `restore_tenant`<sup>‡📁</sup>

### **Identity — Users / Roles / Groups** (21)
- Users (7): `get_users` · `create_user` · `update_user` · `delete_user`<sup>‡</sup> · `reset_user_password`<sup>‡</sup> · `add_user_to_role` · `remove_user_from_role`<sup>‡</sup>
- Roles (4): `get_roles` · `create_role` · `update_role` · `delete_role`<sup>‡</sup>
- Groups (10): `get_groups` · `get_group` · `create_group` · `update_group` · `delete_group`<sup>‡</sup> · `update_group_roles` · `add_user_to_group` · `remove_user_from_group`<sup>‡</sup> · `add_group_to_group` · `remove_group_from_group`<sup>‡</sup>

### **Identity — OAuth Clients + Identity Providers** (24)
- Clients (15): `get_clients` · `get_client` · `add_client_credentials_client` · `add_device_code_client` · `add_authorization_code_client` · `delete_client`<sup>‡</sup> · `add_scope_to_client` · `get_client_mirrors` · `provision_client_in_existing_tenants` · `provision_client_in_tenant` · `unprovision_client_from_tenant`<sup>‡</sup> · `set_client_auto_provision` · `set_client_mirror_roles` (dry run by default, AB#9926) · `get_client_mirror_roles`
- Client Overlays (2, AB#4209): `apply_client_overlay` · `clean_client_overlays`<sup>‡</sup>
- Identity Providers (7): `get_identity_providers` · `delete_identity_provider`<sup>‡</sup> · `update_identity_provider` · `add_oauth_identity_provider` · `add_azure_entra_id_identity_provider` · `add_open_ldap_identity_provider` · `add_active_directory_identity_provider` · `add_octo_tenant_identity_provider`

### **Identity — API Resources / Scopes / Secrets** (16)
- API Resources (4): `get_api_resources` · `create_api_resource` · `update_api_resource` · `delete_api_resource`<sup>‡</sup>
- API Scopes (4): `get_api_scopes` · `create_api_scope` · `update_api_scope` · `delete_api_scope`<sup>‡</sup>
- API Secrets (8): `get_client_secrets` · `create_client_secret` · `update_client_secret` · `delete_client_secret`<sup>‡</sup> · `get_api_resource_secrets` · `create_api_resource_secret` · `update_api_resource_secret` · `delete_api_resource_secret`<sup>‡</sup>

### **Identity — Cross-Tenant Mappings + Admin Provisioning** (17)
- Email-Domain Group Rules (5): `get_email_domain_group_rules` · `get_email_domain_group_rule` · `create_email_domain_group_rule` · `update_email_domain_group_rule` · `delete_email_domain_group_rule`<sup>‡</sup>
- External-Tenant User Mappings (6): `get_external_tenant_user_mappings` · `get_external_tenant_user_mapping` · `lookup_source_tenant_user` · `create_external_tenant_user_mapping` (`groupIds`) · `update_external_tenant_user_mapping` · `delete_external_tenant_user_mapping`<sup>‡</sup>
- Cross-Tenant Grant Permissions (2, AB#8346): `get_cross_tenant_grant_permissions` · `set_cross_tenant_grant_permissions`<sup>‡</sup>
- Sibling-tenant grants (AB#8346, identity AB#8341/8343/8345): `lookup_source_tenant_user` finds one user of a source tenant by exact user name or e-mail (no e-mail in the result; every miss is `errorCode: SourceUserNotFound`; `SourceUserLookupRateLimited` with `retryAfterSeconds`), `create_external_tenant_user_mapping` grants it with `groupIds` of the target tenant and returns the stored mapping; refusals carry `errorCode` (`SourceTenantNotPermitted`, `UnknownGroup`, `ExternalTenantUserMappingAlreadyExists`). The source tenant's administrators manage which tenants may do this with the two permission tools. Guide: octo-documentation, "Cross-tenant access".
- Admin Provisioning (4): `get_admin_provisioning_mappings` · `create_admin_provisioning_mapping` · `provision_current_user_as_admin` · `delete_admin_provisioning_mapping`<sup>‡</sup>

### **Asset Repository — Blueprints** (12)
`list_blueprints` · `refresh_blueprint_catalogs` · `install_blueprint` · `get_blueprint_history` · `get_blueprint_update_info` · `preview_blueprint_update` · `update_blueprint`<sup>‡</sup> · `list_blueprint_snapshots` · `get_blueprint_snapshot` · `list_blueprint_installations` · `preview_blueprint_uninstall` · `uninstall_blueprint`<sup>‡</sup>

### **Asset Repository — CK Model Libraries** (10)
`list_ck_catalogs` · `list_ck_catalog_models` · `get_ck_catalog_model_types` · `refresh_ck_catalogs` · `get_ck_library_status` · `get_ck_index_states` · `check_ck_dependencies` · `check_ck_upgrade` · `import_ck_from_catalog` · `fix_all_ck_models`<sup>‡</sup>

### **Communication Controller** (25)
- Lifecycle (2): `enable_communication` · `disable_communication`<sup>‡</sup>
- Adapters (4): `get_adapters` · `get_adapter` · `get_adapter_nodes` · `get_pipeline_schema`
- Pipelines (8): `get_pipeline_status` · `deploy_pipeline` · `execute_pipeline` · `set_pipeline_debug` · `get_pipeline_debug` · `get_pipeline_executions` · `get_latest_pipeline_execution` · `get_pipeline_debug_points`
- Data Flows / Triggers / Pools (7): `deploy_data_flow` · `undeploy_data_flow`<sup>‡</sup> · `get_data_flow_status` · `deploy_triggers` · `undeploy_triggers`<sup>‡</sup> · `get_pools` · `undeploy_pool`<sup>‡</sup>
- Workloads + CI/CD (7): `get_workloads_by_chart` · `update_workload_chart_version` · `get_workload_resources` · `update_workload_resources` (typed CPU/memory requests and limits, System.Communication 4.10.0; does not deploy) · `deploy_workload` · `undeploy_workload`<sup>‡</sup> · `move_pipelines`<sup>‡</sup>

### **Time Series + Reporting + AI + Diagnostics** (22)
- Stream Data + Archives (17): `enable_stream_data` · `disable_stream_data`<sup>‡</sup> · `activate_archive` · `add_archive_column` · `disable_archive` · `enable_archive` · `retry_archive_activation` · `delete_archive`<sup>‡</sup> · `list_rollups_for_archive` · `backfill_rollup_archive`<sup>‡</sup> · `list_recompute_jobs` · `freeze_rollup_archive` · `unfreeze_rollup_archive` · `rewind_rollup_watermark`<sup>‡</sup> · `validate_rollups` · `repair_rollups`<sup>‡</sup> · `get_rollup_repair_status`
- Reporting (2): `enable_reporting` · `disable_reporting`<sup>‡</sup>
- AI Services (2): `enable_ai` · `disable_ai`<sup>‡</sup> (AB#7192)
- Diagnostics (1): `reconfigure_log_level` (dispatches to Identity/AssetRepository/Communication/Reporting/Bot)

### **File I/O** (17 tools + 2 HTTP endpoints)
- Foundation: `prepare_file_upload` · `cancel_file_transfer`
- CK Model Imports: `import_ck_model` (a compiled model — json, yaml or a zip of one — or a zip of the source `ConstructionKit/` folder, compiled by the asset repository like `validate_ck_model` does; compile errors fail the call before anything is queued and return the findings in `errors`/`warnings`; the draft can also be passed inline as `files` name/content pairs, the same form and limit as `validate_ck_model`, so an MCP-only client needs no HTTP PUT) · `import_runtime_model`
- CK Model Validation: `validate_ck_model` (AB#8492, Risk Low: a zipped source `ConstructionKit/` folder or a compiled model is compiled and checked against the tenant's installed models; returns `isValid` or errors with `messageNumber` (engine catalog numbers: 91, 126, 145 system reference mismatch, 146 dependency not resolvable, 147 unreadable draft, 148 inline draft too large, plus the compiler's), `file`, `elementPath`; nothing is imported, the upload is kept; AB#9005: the draft can also be passed inline as `files` name/content pairs, up to 1 MiB and 2000 files, over the limit refused with `InlineDraftTooLarge` / message 148)
- Blueprint Validation: `validate_blueprint` (AB#9371, Risk Low: a blueprint draft inline as `files` or as a `transferId` is checked by the asset repository with the shared validator of `octo-bpm validate` and the install path - manifest, seed files, Secret seed lint, CK dependency ranges against the catalogs; returns `isValid` and findings with stable codes 149-167; nothing is installed)
- CK Model Exports: `export_runtime_model_by_query` · `export_runtime_model_by_deep_graph`
- Tenant Backup: `dump_tenant` · `restore_tenant`<sup>‡</sup>
- Archive Data: `export_archive_data` · `import_archive_data`
- Fixup Scripts: `run_fixup_scripts`<sup>‡</sup> (create via generic `create_entity` with `RtFixup` CK type)
- Platform file system (5): `list_files` · `upload_file` · `download_file` · `create_folder` · `delete_file`<sup>‡</sup> (System.Files; bytes via the file-transfer endpoints, no `enable_*` needed)
- HTTP: `PUT /file-transfer/upload` · `GET /file-transfer/download` with the transfer id in the `X-Transfer-Id` header and either the one-time key of the tool result in `X-Transfer-Key` or the bearer token of the MCP connection (range-enabled, 5 GiB cap; bound to the principal that created the transfer, one PUT per upload, downloads are single-use, the key works once and expires after 5 minutes by default)

### **Runtime + Stream Data Aggregations** (12)
- Runtime aggregation (2): `query_entities_aggregation` · `query_entities_grouping`
- Stream data (4): `query_stream_data_simple` · `query_stream_data_aggregation` · `query_stream_data_grouping` · `query_stream_data_downsampling`
- Persisted queries (2): `execute_runtime_query` · `execute_stream_data_query`
- Archive metadata (4): `get_archive_storage_stats` · `get_rollup_query_metadata` · `resolve_series_query` · `get_archive_coverage`

### **Generic Runtime CRUD + Schema Discovery** (18)
- CRUD (8): `query_entities` · `query_entities_simple` · `get_entity_by_id` · `create_entity` · `update_entity` · `delete_entity`<sup>‡</sup> · `set_entity_secrets` · `create_entity_with_secrets`
- CK methods (1): `invoke_ck_method` (medium risk) — calls a CK method with the caller's identity; a refusal carries the GraphQL `extensions` code and parameters
- Schema (7): `get_available_types` · `get_type_schema` · `get_available_models` · `search_types` · `get_association_tree` · `navigate_associations` · `get_available_archive_paths`
- Tool Management (4): `list_available_tools` · `get_tool_details` · `get_tool_statistics` · `validate_tool_parameters`
- Echo (1): `Echo`

### **Secret attributes + maintenance** (AB#5543)
- Secret maintenance (4): `get_secret_status` (environment status — key ring, active/known key ids, strict mode, recurring Verify, last Verify, `requiredKeyIds` of the encrypted dumps and the `DumpKeyMissing` warning —, recent sweep runs with the pre-sweep dump state, last report incl. the list of unreadable secrets to re-enter) · `start_secret_sweep`<sup>‡</sup> (modes Verify / Encrypt / Reprotect / CleanupUnreadable; the writing modes need `confirm: true`, which is passed on to the bot service; Verify does not; Decrypt is not offered) · `restore_secret_sweep_dump`<sup>‡</sup> (AB#5559: `tenantId`, `runId`, `confirm` required; restores a run's pre-sweep dump into the same tenant — drops and replaces the tenant database, Verify afterwards; refused with `DumpDeleted`, not found or `DumpKeyMissing`; 🔴 a dump taken before the first Encrypt brings plaintext secrets back — run Encrypt afterwards; needs role `SecretManagement`)
- `get_secret_inventory` (read-only, low risk): the asset-repo secrets overview (`secrets { inventory, summary }`, handover §7) with the caller's token — per slot entity, `attributePath`, `form` (NOT_SET / PLAINTEXT / ENC_V1 / ENC_V2 / KEY_MISSING / CORRUPT), `keyId`, `setAt`, `needsReEntry`; filters `ckTypeId`, `forms`, `needsReEntry`, `search`; paging `first` (default 50, max 200) / `after`; `summary: true` adds the counts, `usedBy: true` the revealing pipelines (heavier). Needs role `AdminPanelManagement` in the tenant (otherwise a clear Forbidden message). Never returns values.
- Attributes with value type `SECRET` are write-only. Every tool that returns entities shows `value: null` plus `secretIsSet: true|false` — never the value or the ciphertext (an architecture test forbids decryption in this assembly).
- `create_entity` / `update_entity` (medium risk) refuse non-empty secret values; `null`, `""` or an echoed `{ "isSet": … }` leave the stored secret unchanged. `update_entity` takes `clearSecretAttributes` (camelCase or PascalCase names) to clear optional secrets.
- `create_entity` / `create_entity_with_secrets` refuse a CK type whose static method replaces the generic create (`replacesGenericCreate`) with `errorCode` `GENERIC_CREATE_REPLACED_BY_METHOD` and `errorParameters` `ckTypeId` / `methodId`; nothing is written. Create such entities by calling that method. System.Ai knowledge pages and versions are refused by every generic write tool with `GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL` (see *Knowledge base*), System.Ai `AiAgentConfig` and `AiQuotaLimit` with `GENERIC_WRITE_REFUSED_AI_CONFIGURATION` (`errorParameters` `ckTypeId`; change them in Studio or through GraphQL).
- `set_entity_secrets` (**high risk**) sets, rotates or clears secrets of an existing entity; `create_entity_with_secrets` (**high risk**) creates an entity together with its secrets (needed for types with a required secret, which `create_entity` cannot create). These are the only entity tools that write a secret value; an empty value is refused, any non-empty string (including `<…>` or `TODO_SET_*`) is an ordinary value.
- Filters on a secret: only `IsNull` / `IsNotNull`. Other filter operators, aggregations and group-by on a secret are refused with `SecretAttributeNotQueryable`; `get_available_archive_paths` never lists secrets.
- Identity providers: `clientSecret` is write-only (`clientSecretIsSet` instead; `get_identity_providers` also drops a client secret an older identity service might still return). `update_identity_provider` sends no secret unless a new one is passed. Risk classification and its rationale: `docs/risk-classification-sweep.md`.

### **Agents** (5 tools, AB#8454)
`create_agent` · `update_agent` · `set_agent_enabled` · `list_agents` · `get_agent` — System.Ai `Agent` +
`Mandate` (System.Ai 4.13.0 or later) and the agent's service-account client (`agent-<name>`, client_credentials, roles only as
passed, none by default). Mandate grants are validated against the tools of this server (`UnknownTool` names the tool;
`RiskAboveCeiling`); defaults are narrow (no grants, risk Low, change budget 0, write mode Propose). The client secret is
never returned. `set_agent_enabled false` switches the agent off and disables its client. The writing tools need a
tenant administrator (`TenantManagement` or `UserManagement`); agents never manage agents (`AgentCaller`). Every tool call of an agent's client is checked against its mandate (`AgentDisabled`, `ToolNotGranted`, `RiskAboveCeiling`, `NotAnAgent`, `AgentScopeMissing`, `ForbiddenForAgents`, `MandateUnavailable`, AB#9729); identity and agent administration tools and `resources/read` are refused for agents (`ForbiddenForAgents`); a `prompts/get` of `team-context` is judged as a call of `knowledge_context` (AB#11102). An agent client holds the scope `octo_agent` only; MCP exchanges its token for an `octo_api` token through the confidential client `octo-mcpServices-agent-exchange` (secret `Mcp:AgentExchangeClientSecret`, `OCTO_MCP__AGENTEXCHANGECLIENTSECRET`; without it every downstream call of an agent is refused). Details: `docs/agent-tools.md`.

### **Knowledge base** (11 tools + 1 prompt + 1 resource template, AB#8484)
`knowledge_search`, `knowledge_get`, `knowledge_context` with the prompt `team-context` (AB#11102), `knowledge_upsert_page`, `knowledge_link`, `knowledge_restore_version`, `knowledge_set_status`,
`knowledge_write_lint_report` (AB#8488), `knowledge_list_platform_updates`, `knowledge_adopt_platform_updates`,
`knowledge_dismiss_platform_update` (AB#8780)
and the resource template `knowledge-page://{tenantId}/{slug}`. Pages are System.Ai `KnowledgePage` entities (System.Ai 4.7.0);
every content or status write is a new `KnowledgePageVersion` and passes the content guard (credentials and tenant secret values are refused with
`ContentRejected`; AB#8702 adds GitHub tokens, AWS access key ids and `password=`/`secret:`/`token=`-style assignments, while
prose that names a credential without a value passes). Every `knowledge_search` result carries `answeringConventions`, the
"Answering questions" section of the conventions page `knowledge-schema` (Verified page only; while the page is Draft the newest Verified version in its history (AB#8780); max. 2000 characters, otherwise a built-in default),
with `answeringConventionsSource` (AB#8712), and `answeringRules`, fixed rules a tenant cannot replace (AB#9088): cite only
pages opened with `knowledge_get` for this answer; the description of one of this server's own tools is also a source
when the answer recommends or uses that tool, cited as `[tool:<name>]` (AB#9148); and when neither a page nor a tool
answers reply with exactly `No knowledge page answers this question.` and cite nothing.
- `knowledge_upsert_page` on an existing page: title and sections replace; an omitted `kind`, `summary`, `citations` or
  `hallucinationFlags` keeps the current value, an explicit `""` / `[]` clears it (AB#8567). `origin` applies to new pages only,
  `linksTo` / `sourceRtIds` only add links, `changeNote` and run metadata belong to the new version.
- Run metadata on `knowledge_upsert_page` (all optional, stored on the new `KnowledgePageVersion`): `promptName`, `promptVersion`,
  `modelId` and, for the ingest pipeline (AB#8657), `inputTokens` (→ `PromptTokens`), `outputTokens` (→ `CompletionTokens`),
  `cost` in USD (→ `CostUsd`), `reviewerRounds` (→ `ReviewerIterations`), `latencySeconds` (→ `LatencySeconds`, AB#8719) and
  `runRef`, the pipeline execution id (→ `RunRef`, up to 200 characters). An omitted value is not stored; a negative or non-finite number or a blank `runRef` is refused with
  `InvalidArgument` and nothing is written.
- `knowledge_search` with a query returns only pages that contain at least one of its words (3+ characters) or an inflected
  form of it ("pipelines" finds "pipeline"); no match is an empty
  result with the message to say so (AB#8566). A query without such a word returns the index of all pages, like no query.
  Pages whose status is **Rejected** are left out of results and the index unless `status` is `Rejected`; `knowledge_get`
  still reads them by slug (AB#9088).
  Ranking (AB#9165): title 3, summary 2, sections 1 (at most 5 per word), slug 3, plus 15 for every query word the title
  or slug names; function and filler words are ignored when the query has other words. Each page lists `matchedTerms`,
  the result lists `unmatchedTerms` (query words no page contains); when one of them is a content word (not a stop word
  or manner adverb, not a typo one edit away from a page word, and not on any page when searched on its own) the message
  tells the client that the pages may answer a neighbouring question and when to give the no-answer sentence.
- The knowledge tools are the **only** write path (AB#8568): `create_entity`, `create_entity_with_secrets`, `update_entity`,
  `set_entity_secrets`, `delete_entity` and `import_runtime_model` refuse `System.Ai/KnowledgePage`, `System.Ai/KnowledgePageVersion`
  (and derived types; for the import also the associations `LinksTo`, `GeneratedFrom`, `VersionOf`, judged on the decoded ids, so
  escapes and casing do not get past it) with `errorCode`
  `GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL`; the entity tools also return `errorParameters` `ckTypeId` and `tool`, the import
  names the reference in the message (a file it cannot read, or of another type than `.zip`, `.json`, `.yaml`/`.yml`, is refused too). Nothing is written. Generic reads work as before.
- **Verified is never set over MCP** (AB#8565, decision G2a): `knowledge_set_status` accepts Draft, InReview and Rejected and refuses
  Verified for every caller with `VerifiedNotAllowedOverMcp`. A person verifies a page outside MCP:
  `octo-cli -c SetKnowledgePageStatus -s <slug> -st Verified -n "<why>"` in an octo-cli context of the tenant, or Studio, as a
  person with the role `KnowledgeCurator` (curator endpoint of the AI service, AB#10849; generic GraphQL writes are refused).
- **Write channel** (AB#8575, System.Ai 4.8.0; narrowed in 4.23.0, AB#10849): pages and versions may be written only by
  these knowledge tools and the curator endpoint of the AI service; the tools write on the channel `System.Ai/KnowledgeTools`, so an agent with a client-credentials token
  writes pages through them, while its direct GraphQL, REST or ImportRt writes of those types are refused (message 144).
- **No delete over MCP**: pages and versions keep their history. Set an unwanted page to `Rejected` with `knowledge_set_status`;
  a person deletes pages outside MCP (GraphQL `runtimeEntities.delete` or octo-cli).
- **Lint reports** (AB#8488): `knowledge_write_lint_report` (medium risk) writes one System.Ai `KnowledgeLintReport` per call -
  `startedAt`, `pagesChecked`, optional `completedAt`, `name`, findings (`kind` = Contradiction, Orphan, Stale, MissingLink,
  UnsupportedClaim or CitationNotInSource, `pageRef` and optional `relatedPageRef` as page slugs, `detail` up to 2000 characters,
  at most 500 findings) and run data (`inputTokens`, `outputTokens`, `cost` in USD, `verifiedThrough` = the cursor of the
  incremental LLM check, not after `completedAt` or in the future, `runRef`). Every text passes the content guard; the report is always written with `IsValidated`
  false (the lint's precision is not measured yet, nothing may act on it automatically) and no page is changed. The caller
  is the lint pipeline of the System.Ai.Knowledge blueprint (`McpToolCall@1` as service account `knowledge-linter`). The
  generic write tools refuse `System.Ai/KnowledgeLintReport` with `GENERIC_WRITE_REPLACED_BY_KNOWLEDGE_TOOL` (`tool`
  `knowledge_write_lint_report`; delete: `none`, a person deletes old reports outside MCP). Needs the System.Ai version
  with `KnowledgeLintReport.IsValidated`; the kind `PlatformUpdateAvailable` (AB#8780) needs System.Ai 4.10.0.
  The answer also holds `staleTeamPages` (AB#11105): the number of pages with a `Stale` finding whose detail starts with
  `Review date passed` (a Verified page past its `ReviewBy`, the lint rule of System.Ai.Knowledge 1.6.0), counted once
  per page; it is derived from the findings, not stored on the report. A knowledge curator renews or retires such a
  page through the AI service; MCP has no renew path.
- **Platform updates** (AB#8780, System.Ai 4.10.0): a blueprint update (System.Ai.Builder, System.Ai.Default) brings new
  `KnowledgePageVersion` entities but never refreshes an existing page (AB#8778). A *Blueprint version* has the author
  `blueprint:<id>-<version>` and the engine's `rtBlueprintSource` stamp. `knowledge_list_platform_updates` (read) lists
  the pages with a newer Blueprint version: `Adoptable` (unedited - the current version is a Blueprint version) or
  `Available` (edited - the current version was written in the tenant, or the page content differs from its current
  Blueprint version after a direct edit; a Blueprint version is newer when it is not in the ancestor chain of the current
  version - `BaseVersion` (System.Ai 4.11.0) and `RestoredFromVersion`, with `@1` as root - so an edit written on `@1`
  after `@2` arrived still reports `@2`; only a version above `DismissedBlueprintVersion` counts). Page writes record
  `BaseVersion` (the version the write was based on) on tenants with System.Ai 4.11.0. `knowledge_adopt_platform_updates` (medium risk,
  `runRef` required; caller: the `knowledge-platform-updates` pipeline of System.Ai.Knowledge) switches every Adoptable
  page to the newest Blueprint version **without writing a version**: title, kind, summary, sections, citations and
  status from that version, `CurrentVersion`, `BlueprintVersion`, `AdoptedByRun` = `runRef`, and `LinksTo` = the
  version's `DeclaredLinks` (added and removed; no attribute = links unchanged; unknown slugs are reported). Content guard
  per page; a failure of one page is reported in `skipped`, the others stay adopted; the discovery reads the Blueprint
  versions page by page and pages / current versions in batches (`truncated` above 100,000 Blueprint versions); a
  second call without a new Blueprint version writes nothing. Edited pages are never switched: a person
  adopts with `knowledge_restore_version` (a new Draft version) or keeps the page with `knowledge_dismiss_platform_update`
  (stores the version, never lowers it; the finding returns only for a higher Blueprint version; no version, no status;
  refused with `NotEdited` for an unedited page, whose update is adopted). Verified
  (AB#8565): the adopt copies the status of a seeded Blueprint version onto a page whose current version is itself a
  seeded Blueprint version; no caller chooses it, and edited pages never get it. Page writes take the next free version
  number. **Version keys** (AB#9103): a version written in the tenant is keyed `<slug>@t<n>`; `<slug>@<n>` belongs to the
  blueprint seed. So an edit made before a platform update never takes the key of the blueprint's next version (before,
  UpdateBlueprint kept the tenant entity under the shared key and the update was lost without a finding). The number
  (`VersionNumber`) stays one sequence; when a tenant version and a later Blueprint version share it, `knowledge_get` /
  `knowledge_restore_version` with that number name the Blueprint version (the one a PlatformUpdateAvailable finding
  reports; `tenantVersion: true` names the tenant one), while the page's current version and `BaseVersion` name the tenant one. Tenant versions written before
  AB#9103 keep their plain key (no migration).

### **Knowledge first: server instructions, prompt and fallback** (AB#9087)
Every MCP client connected to OctoMesh is told to consult the knowledge base first.
- **Server instructions.** The `initialize` result carries `instructions`: for questions on how to build, administer,
  deploy or diagnose something on OctoMesh, call `knowledge_search` first, read the pages used with `knowledge_get`, cite
  each by `[slug]` and follow the `answeringRules` and `answeringConventions` of the search; it also carries the fixed
  rules (cite only pages opened with `knowledge_get` for this answer; cite a tool of this server whose description the
  answer relies on as `[tool:<name>]`, AB#9148; no page and no tool answers = exactly
  `No knowledge page answers this question.` and no citation, AB#9088). The text lists the five area index pages
  `admin-index` (Administer a tenant), `app-index` (Build an app), `pipeline-index` (Build data pipelines),
  `deploy-index` (Deploy and promote) and `diagnose-index` (Diagnose and fix). It is a code constant
  (`KnowledgeFirst.ServerInstructions`), not tenant data, so no tenant can put instructions into client sessions (same
  reason as the built-in answering conventions). Host and tests register the server through `McpServerSetup`.
- **Sessions without the tools** (AB#11110). Some clients put every connected server's instructions into a session even
  when they filter its tools out (a Claude Code agent whose `tools:` list does not name them). The instructions end with
  a fallback: if `knowledge_search` cannot be called, neither from the tool list nor after loading it as a deferred tool
  through a tool search, say once that the OctoMesh knowledge tools are not available
  in this session and continue without them, without claiming the server is broken. The prompt does not carry it.
- **Prompt `octomesh-knowledge-first`** (argument `question`, required). `prompts/get` returns one user message: the same
  steps and index pages, then `Question: <question>`. An empty question is an error.
- **Fallback for tenants without System.Ai.Builder.** The builder knowledge (Skill pages) comes with the opt-in blueprint
  `System.Ai.Builder`. When the tenant has no Skill page the caller can read, `knowledge_search` adds
  `builderKnowledgeHint`: how a tenant administrator installs it (`octo-cli InstallBlueprint -b System.Ai.Builder-<version>`
  or the MCP tool `install_blueprint`, versions from `list_blueprints`); it is `null` otherwise. The other fields of the
  result are unchanged. The search decides from the pages it read when one is a Skill page or when it listed the index;
  otherwise it reads one page list (without text search, at most 100 pages) with the caller's session.

### **CK attribute access in the generic tools** (AB#8043)
- The generic CRUD, query and aggregation tools read and write the tenant database directly, so they apply the CK `access` rules themselves, with the same error codes as the asset-repo GraphQL API.
- `Hidden` attributes (e.g. `passwordHash`, `securityStamp`, `userTokens` of `System.Identity/User`) are never returned — not by `get_entity_by_id`, `query_entities*`, `navigate_associations`, `get_association_tree`, `execute_runtime_query`, a write response or a conflict payload — and cannot be filtered on (any operator, `IsNull` included), aggregated or grouped by: `ATTRIBUTE_NOT_QUERYABLE`. A stored query whose filter, sort, columns or group-by reach a Hidden attribute is neither stored by `create_entity` / `update_entity` nor run by `execute_runtime_query`.
- `create_entity` / `update_entity` / `set_entity_secrets` refuse `Hidden` and `MethodOnly` attributes, and `ReadOnly` ones on update (allowed on create): `ATTRIBUTE_NOT_WRITABLE`. The identity-owned fields of `System.Identity/User` (`twoFactorEnabled`, `normalizedUserName`, `emailConfirmed`, lockout fields, …) are refused too (they are `MethodOnly` in System.Identity 3.0.0); use the identity tools. A new `System.Identity/User` is refused with `GENERIC_CREATE_REPLACED_BY_METHOD` (create users with the user tools or `User.CreateUser`).

### **Paging of the entity query tools** (AB#8904)
- `query_entities`, `query_entities_simple`, `navigate_associations`, `get_association_tree` (root entities) and `execute_runtime_query` (`RtSimpleRtQuery`) return one page per call. They read the tenant database directly, so the asset-repo API guard never sees them; they bound themselves.
- Without a page size the default is **100** (`DynamicTools:DefaultQueryLimit`). The maximum is **1000** (`DynamicTools:MaxQueryResultLimit`, can be lowered, never raised above 1000). A larger page size is **refused** before any query runs, never silently capped: `limit 5000 exceeds the maximum of 1000; page with offset (...)`.
- Page with the tool's skip argument: `offset` (`query_entities*`), `skip` (`navigate_associations`, `execute_runtime_query`), `rootSkip` (`get_association_tree`); the page size is `limit`, `take` or `rootTake`.
- Every result carries a `paging` block: `skip`, `take`, `defaultTakeApplied`, `maxTake`, `returnedCount`, `hasMore`, `nextSkip` and a `hint`. Call again with `nextSkip` until `hasMore` is false.
- `get_association_tree` also pages the children of every node (AB#9101): per node and target type of the role at most `childTake` children (default 100, maximum 1000, larger refused). Each node whose children were loaded carries `childPaging` (one block per target type); fetch further children of a node with `navigate_associations` as its hint says (`skip = nextSkip`). `maxDepth` is at most 5 (`DynamicTools:MaxAssociationTreeDepth`), larger is refused. The whole tree is bounded by a node budget (`DynamicTools:MaxAssociationTreeNodes`, default 5000; `maxNodes` can only lower it): once it is used up, `truncated` is true and every node not expanded has `childrenNotLoaded: true` and a `childPaging` hint with `skip=0`.
- The aggregation tools (`query_entities_aggregation`, `query_entities_grouping`, aggregation subtypes of `execute_runtime_query`) run inside the engine's aggregation bound, like the GraphQL API: a call that matches more than `DynamicTools:AggregationBound:MaxEntities` entities (default: the query maximum, 1000) or yields more than `DynamicTools:AggregationBound:MaxGroups` groups (default 1000) is refused with code `ASSET1009`; `aggregationLimit` names the CK type, the limit and how many were found at least (the engine stops at the limit + 1). The groups of a grouping are paged with `take`/`skip` and the `paging` block.

<sup>‡</sup> Destructive — requires `confirm: true`.
<sup>📁</sup> Uses file-transfer endpoints (see Section *File I/O Flow* below).

## 📂 File I/O Flow

Large-file operations use out-of-band streaming endpoints alongside the JSON-RPC channel.

### Upload flow (import / restore)
```
1. Tool call: prepare_file_upload(fileName)
   → { transferId, uploadUrlPath: "/file-transfer/upload", transferIdHeader: "X-Transfer-Id",
       transferKey, transferKeyHeader: "X-Transfer-Key", transferKeyExpiresAtUtc }
2. HTTP PUT the file body to <publicUrl> + uploadUrlPath
   with headers  X-Transfer-Id: <transferId>
                 X-Transfer-Key: <transferKey>   (one use; or Authorization: Bearer <the token of the MCP connection>)
                 Content-Type: application/octet-stream (any type; the header is required)
   → { transferId, sizeBytes }
3. Tool call: import_ck_model(transferId, tenantId)
   or:        restore_tenant(transferId, targetTenantId, databaseName, confirm: true)
   → waits for the asset / bot job to finish (default timeout 10 / 30 min)
```

### Download flow (export / dump)
```
1. Tool call: dump_tenant(targetTenantId)
   or:        export_runtime_model_by_query(queryId)
   → { transferId, downloadUrlPath: "/file-transfer/download", transferIdHeader: "X-Transfer-Id",
       transferKey, transferKeyHeader: "X-Transfer-Key", transferKeyExpiresAtUtc }
2. HTTP GET <publicUrl> + downloadUrlPath
   with headers  X-Transfer-Id: <transferId>
                 X-Transfer-Key: <transferKey>   (one use; or Authorization: Bearer <the token of the MCP connection>)
   → Streams the bytes with Content-Disposition + range support
```

Reservations and downloads expire after **30 minutes**; a background sweeper purges them. The transfer id is a secret
while it lives: it travels only in the `X-Transfer-Id` header, never in the URL. A transfer can be PUT or fetched only
with the bearer token of the principal that created it (same user and tenant, or same client id and tenant; any other
token gets 404) or with its one-time key from the tool result (`X-Transfer-Key`, one use, 5 minutes by default; any key
failure gets 401). The key is a secret too. An upload takes one PUT
(a concurrent second PUT gets 409, a failed PUT ends the reservation); a download is deleted after the first complete GET.

## 📖 Usage Examples

### **List child tenants**
```json
{
  "tool": "get_tenants",
  "parameters": { "tenantId": "octosystem" }
}
```

### **Create a sub-tenant + provision the calling user as admin**
```json
{ "tool": "create_tenant", "parameters": { "childTenantId": "acme", "database": "acme_db" } }
{ "tool": "provision_current_user_as_admin", "parameters": { "targetTenantId": "acme" } }
```

### **Roll out a new chart version across all matching workloads (CI/CD)**
```json
{ "tool": "get_workloads_by_chart", "parameters": { "chartName": "octo-mesh-adapter" } }
{ "tool": "update_workload_chart_version", "parameters": { "workloadId": "wl-123", "chartVersion": "1.2.4" } }
{ "tool": "deploy_workload", "parameters": { "workloadId": "wl-123" } }
```

### **Install a blueprint and inspect the resulting installation**
```json
{ "tool": "install_blueprint", "parameters": { "blueprintId": "EnergyCommunity-1.0.0" } }
{ "tool": "list_blueprint_installations" }
```

### **Generic CK entity query**
```json
{
  "tool": "query_entities",
  "parameters": {
    "ckTypeId": "EnergyCommunity-1.0.0/Customer-1.0.0",
    "filters": { "Operator": "And", "Fields": [{ "Path": "State", "Operator": "Equals", "Value": "Active" }] },
    "limit": 50
  }
}
// Response: { totalCount: 180, returnedCount: 50, entities: [...],
//             paging: { skip: 0, take: 50, hasMore: true, nextSkip: 50, ... } }
// Next page: same call with "offset": 50
```

### **Dump a tenant and download the .tar.gz**
```json
{ "tool": "dump_tenant", "parameters": { "targetTenantId": "acme" } }
// Response: { transferId: "abc123", downloadUrlPath: "/file-transfer/download", transferIdHeader: "X-Transfer-Id",
//             transferKey: "<one-time key>", transferKeyHeader: "X-Transfer-Key", ... }
// Then: curl -H "X-Transfer-Id: abc123" -H "X-Transfer-Key: $TRANSFER_KEY" -o acme.tar.gz \
//         https://mcp.example.com/file-transfer/download
```

### **Aggregate sensor readings grouped by facility**
```json
{
  "tool": "query_entities_grouping",
  "parameters": {
    "ckTypeId": "Industry.Energy-1/Sensor-1",
    "groupByAttributePaths": ["FacilityId", "Region"],
    "aggregations": [
      { "function": "count" },
      { "function": "avg", "attributePath": "Power", "alias": "avgPower" },
      { "function": "max", "attributePath": "Power", "alias": "peakPower" }
    ]
  }
}
// Response: { rows: [{ FacilityId: "F1", Region: "EU", count: 12, avgPower: 5.2, peakPower: 11 }, …] }
```

### **Replay a persisted runtime query authored in the studio**
```json
{
  "tool": "execute_runtime_query",
  "parameters": {
    "queryRtId": "70a3e9c1d28b8a0f5c1c79bd",
    "extraFilters": {
      "operator": "And",
      "fields": [{ "attributePath": "Region", "operator": "Equals", "value": "EU" }]
    }
  }
}
// The tool loads the persisted RtPersistentQuery, dispatches on its CK subtype
// (RtSimpleRtQuery → entity DTOs; RtAggregationRtQuery / RtGroupingAggregationRtQuery → rows),
// and AND-combines extraFilters with the persisted filter.
```

### **Replay a persisted stream-data query with a runtime time-range override**
```json
{
  "tool": "execute_stream_data_query",
  "parameters": {
    "queryRtId": "70a3e9c1d28b8a0f5c1c79be",
    "fromOverride": "2026-06-01T00:00:00Z",
    "toOverride":   "2026-06-08T00:00:00Z",
    "limitOverride": 168
  }
}
// The tool reads ArchiveRtId from the persisted query, dispatches on subtype
// (Simple / Aggregation / GroupingAggregation / Downsampling), and applies the overrides.
```

### **Downsample a sensor archive into hourly buckets**
```json
{
  "tool": "query_stream_data_downsampling",
  "parameters": {
    "archiveRtId": "69fda707d47638c68edc7fea",
    "aggregations": [
      { "function": "avg", "attributePath": "Power" },
      { "function": "max", "attributePath": "Power", "alias": "peak" }
    ],
    "from": "2026-06-01T00:00:00Z",
    "to":   "2026-06-08T00:00:00Z",
    "limit": 168
  }
}
// Response: rows = one bucket per hour, columns: bucketStart (UTC with Z, e.g. 2026-06-01T00:00:00Z), avg_Power, peak
```

### **Count gas days (06:00 to 06:00 Vienna, local-day bins)**
```json
{
  "tool": "query_stream_data_downsampling",
  "parameters": {
    "archiveRtId": "69fda707d47638c68edc7fea",
    "aggregations": [ { "function": "count", "attributePath": "Amount.Value", "alias": "n" } ],
    "from": "2026-03-27T05:00:00Z",
    "to":   "2026-03-30T04:00:00Z",
    "timeZone": "Europe/Vienna",
    "binOrigin": "06:00",
    "binIntervalDays": 1
  }
}
// Response: one row per gas day, bucketStart 2026-03-27T05:00Z, 2026-03-28T05:00Z, 2026-03-29T04:00Z;
// with complete hourly data n = 24, 23 (DST change), 24. A day without values has n = 0. limit is ignored.
```

## 🏗️ Architecture

### **Service Architecture**
```
┌─────────────────────┐
│   Claude Desktop    │
├─────────────────────┤
│   MCP Bridge        │
├─────────────────────┤
│   MCP Server        │
│   - Tool Discovery  │
│   - Execution       │
│   - Validation      │
├─────────────────────┤
│   Domain Services   │
│   - Dynamic CRUD    │
│   - Analytics       │
│   - Monitoring      │
├─────────────────────┤
│   OctoMesh Runtime  │
│   - CK Engine       │
│   - MongoDB Repo    │
└─────────────────────┘
```

### **Tool Categories**
- **Platform Admin Tools**: thin wrappers over the SDK service clients (Identity, Asset, Communication, Reporting, StreamData, Bot) — equivalent surface to `octo-cli`
- **Generic CRUD Tools**: universal entity operations for any CK type, talking directly to the runtime engine
- **Schema Tools**: discovery and exploration of data models
- **File Transfer Tools**: out-of-band streaming endpoints for import/export/dump/restore
- **Management Tools**: tool monitoring and administration (`get_tool_statistics`, `validate_tool_parameters`, etc.)

### **Caching Strategy**
- **CK Type Graphs**: Cached for 30 minutes (configurable)
- **Available Types**: Per-tenant caching
- **Tool Statistics**: In-memory aggregation
- **Performance Metrics**: Real-time collection

## 🔧 Configuration Options

### **Dynamic Tool Options**
| Setting | Default | Description |
|---------|---------|-------------|
| `EnableDynamicToolGeneration` | `true` | Enable automatic tool generation |
| `MaxQueryResultLimit` | `1000` | Maximum page size of the entity query tools; a larger requested page is refused. Can be lowered; values above 1000 are ignored (the health check reports them) |
| `DefaultQueryLimit` | `100` | Page size when a query tool call passes none (lowered to the maximum if larger) |
| `MaxAssociationTreeDepth` | `5` | Largest `maxDepth` of `get_association_tree`; a larger value is refused (0 or less = 5) |
| `MaxAssociationTreeNodes` | `5000` | Node budget of one `get_association_tree` call (roots and children of every depth); when used up the tree is returned truncated with continuation hints. The caller's `maxNodes` can only lower it. Valid 1..100000; outside, the default applies and a warning is logged at startup |
| `AggregationBound:MaxEntities` | `0` | Most matching entities an aggregation or grouping may load; more is refused (0 or less = `MaxAggregationEntityCount` if set, else `MaxQueryResultLimit`) |
| `AggregationBound:MaxGroups` | `1000` | Most groups a grouping may yield; more is refused (0 or less = 1000) |
| `MaxAggregationEntityCount` | `0` | **Deprecated** alias of `AggregationBound:MaxEntities`; applies while that is not set, a warning is logged at startup |
| `AnalyticsTimeoutSeconds` | `300` | Timeout for long operations |
| `EnableToolStatistics` | `true` | Collect usage statistics |
| `CkTypeGraphCacheDurationMinutes` | `30` | Cache duration for schemas |

### **OctoServiceUrls (Backend Endpoints)**
| Setting | Used By |
|---------|---------|
| `AssetServiceUrl` | Tenant lifecycle, Blueprints, CK Model Libraries, Models, Stream Data tools |
| `IdentityServiceUrl` | All Identity tools (Users, Roles, Groups, Clients, Providers, API resources/scopes/secrets) |
| `CommunicationServiceUrl` | Communication Controller tools (adapters, pipelines, workloads, data flows, triggers, pools) |
| `BotServiceUrl` | File-IO downloads, fixup scripts, tenant dump/restore, log-level dispatch |
| `ReportingServiceUrl` | Reporting service tools |

Each URL may be empty if you don't use the matching tools — the factory throws `ServiceConfigurationMissingException` on the first call into an unconfigured client.

## 📊 Monitoring & Health Checks

### **Health Endpoints**
- `/health` - Overall service health
- `/health/ready` - Readiness probe
- `/health/live` - Liveness probe

### **Tool Statistics**
Access real-time tool usage statistics:
```json
{
  "tool": "get_tool_statistics",
  "parameters": {
    "timeRange": "day"
  }
}
```

### **Performance Metrics**
- Execution times per tool
- Success/failure rates
- Cache hit ratios
- Error categorization

## 🔐 Authentication & Multi-Tenant Access

### **OAuth2 Device Authorization Flow**

The MCP server supports authentication via the OAuth2 Device Authorization Flow, ideal for CLI and AI clients (e.g., Claude Code). No browser redirect required on the client side.

**Flow:**
1. Client calls `authenticate` tool
2. Server returns a user code and verification URL
3. User opens the URL in a browser, enters the code, and logs in
4. Client calls `check_auth_status` to complete authentication
5. Server stores tokens per MCP session (automatic refresh)

**Identity Server Client:** `octo-mcpServices-device` (registered automatically on startup)

### **Tenant Resolution (Stateless)**

Tenants are resolved per-request using this priority:
1. **Tool parameter `tenantId`** (explicit, from any endpoint)
2. **Route parameter `{tenantId}`** (from `/{tenantId}/mcp` endpoint)
3. Error if no tenant can be resolved

This is fully stateless — no tenant is stored in session state. The AI client remembers the tenant in its conversation context.

### **Endpoints**

| Endpoint | Description |
|----------|-------------|
| `/{tenantId}/mcp` | Tenant-scoped MCP endpoint (backwards compatible) |
| `/mcp` | Tenantless MCP endpoint (tenant via tool parameter) |

### **Claude Code Configuration (single entry)**

```json
{
  "mcpServers": {
    "octomesh": {
      "type": "http",
      "url": "https://mcp.example.com/mcp"
    }
  }
}
```

### **Authentication & Identity Tools**

| Tool | Auth Required | Description |
|------|---------------|-------------|
| `authenticate` | No | Start Device Authorization Flow |
| `check_auth_status` | No | Check if user completed browser authentication |
| `whoami` | Yes | User info (name, email, roles, tenants) |
| `list_tenants` | Yes | List all tenants the user has access to |

## 🔒 Security & Permissions

### **Tenant Isolation**
- All operations are tenant-scoped
- Tenant resolution from tool parameter or URL path
- Isolated data access per tenant
- `allowed_tenants` JWT claim validation

### **Parameter Validation**
- Type-safe parameter validation
- Schema-based entity validation
- SQL injection prevention
- Input sanitization

### **Error Handling**
- Detailed errors in development
- Sanitized errors in production
- Structured error responses
- Error correlation IDs

## 🚀 Development

### **Adding New Tools**

Tools follow a strict pattern — see [`docs/tool-conventions.md`](docs/tool-conventions.md) for the full conventions. The short version:

1. Pick the right SDK Client Context (`IdentityClientContext`, `AssetClientContext`, `CommunicationClientContext`, `StreamDataClientContext`, `ReportingClientContext`, or `BotClientContext`) — these handle auth + tenant resolution + factory call.
2. Use the standard response envelope (`*Response` with `IsSuccess`/`ErrorMessage`/`Message`/`TenantId`).
3. Destructive operations MUST require an explicit `confirm: true` bool parameter — no interactive prompts.
4. Add at least four tests per tool: happy path, unauthenticated, missing required args, destructive without confirm (where applicable).
5. An operation that is a CK method (e.g. `add_user_to_role` → `System.Identity/User.AddRole-1`) is called through the generated method client of `src/McpServices.MethodClients` (`construction-kits.yaml`), not through an `[Obsolete]` REST method — see [`docs/ck-method-clients.md`](docs/ck-method-clients.md).

```csharp
[McpServerToolType]
public sealed class MyTools
{
    [McpServerTool(Name = "my_tool")]
    [Description("Equivalent to octo-cli MyCommand.")]
    public static async Task<MyResponse> MyTool(
        McpServer server,
        [Description("Some required arg.")] string requiredArg,
        [Description("Tenant to operate on. Falls back to URL route.")] string? tenantId = null)
    {
        if (string.IsNullOrWhiteSpace(requiredArg))
        {
            return new MyResponse { IsSuccess = false, ErrorMessage = "requiredArg is required." };
        }

        var ctx = IdentityClientContext.TryBuild(server, tenantId);
        if (ctx.Error != null)
        {
            return new MyResponse { IsSuccess = false, ErrorMessage = ctx.Error };
        }

        try
        {
            await ctx.Client!.DoSomething(requiredArg);
            return new MyResponse { IsSuccess = true, TenantId = ctx.TenantId, Message = "..." };
        }
        catch (Exception ex)
        {
            return new MyResponse { IsSuccess = false, ErrorMessage = ex.Message };
        }
    }
}
```

### **Testing**
```bash
# Run all tests (400 tests, ~250 ms)
dotnet test Octo.McpServices.sln -c DebugL

# Run tests for a specific tool class
dotnet test --filter "FullyQualifiedName~TenantManagementToolsTests"

# Build the MCP server
dotnet build src/McpServices/McpServices.csproj -c DebugL

# Start dev server
cd src/McpServices && dotnet run --environment Development
```

## 📝 Changelog

### **Unreleased** — ckTypeId round trip (AB#6998)
- `search_types` / `get_available_types` now return the full `ckTypeId` (`Industry.Basic-2.6.0/Machine-1`, as `get_type_schema` does) plus `rtCkTypeId` (`Industry.Basic/Machine`); previously a major-only id (`Industry.Basic-2/Machine`) that `get_type_schema` rejected
- `get_type_schema`, `get_available_archive_paths`, `get_association_tree`, `query_entities_aggregation` and `query_entities_grouping` accept the full id, the runtime id and unambiguous short spellings; unknown/ambiguous ids list the full candidate ids

### **Version 1.5.3** — Studio archive-path introspection
- New `get_available_archive_paths(ckTypeId, maxDepth=5)` tool walks the CK type/record graph and returns one `{ Path, PrimitiveType, IsRecord, IsArray, RecordTypeId }` row per reachable attribute path — the studio's column-picker behavior when composing a new CkArchive
- `AvailableArchivePathsResolver` reproduces the asset-repo GraphQL `availableArchivePaths` resolver in MCP-side code; depth-bounded (clamped to ≥1), visited-record cycle guard, array-flag propagates into nested record attributes
- Lives in `SchemaDiscoveryTools.cs` to stay with the family-2 generic-CRUD tools (uses `ICkCacheService` directly, no SDK call)
- 9 new tests covering primitive walks, record recursion, RecordArray array-flag propagation, depth cap, self-referential record cycle guard, missing-record fallback, and `maxDepth=0` clamping; suite at 501/501

### **Version 1.5.2** — Cascade-rollup logical-path back-resolution
- `get_rollup_query_metadata` now walks the rollup chain via `RollupLogicalPathResolver` (from `Meshmakers.Octo.Runtime.Engine.CrateDb`, added as a direct package reference): single-step rollups return their `SourcePath` as-is; cascade rollups (rollup over rollup) collapse the intermediate `_sum`/`_count` storage columns back to the original CK attribute paths — matches the studio's column-picker behavior
- `ITenantContext.GetArchiveRuntimeStore()` accessor wired into `StreamDataMetadataTools` for the resolver's `getArchive` callback
- 1 new test (`GetRollupMetadata_CascadeRollup_BackResolvesPhysicalColumnsToLogicalPaths`) plus the existing happy-path test now seeds a raw source archive into the new archive-store mock; suite at 492/492

### **Version 1.5.1** — Full filter operator coverage
- `FilterOperatorDto` gains `Like` (SQL-style wildcard), `AnyEq` and `AnyLike` (scalar-array element predicates)
- Stream-data mapping (`StreamDataAggregationTools.MapFilterOperator`) now wires every DTO value to its engine counterpart — previously `Contains` / `StartsWith` / `EndsWith` / `IsNull` / `IsNotNull` / `Regex` silently degraded to `Equals`
- Runtime aggregation mapping (`RuntimeAggregationTools.BuildTypedFilters`) gains the missing `IsNull` / `IsNotNull` / `Regex` / `Like` / `AnyEq` / `AnyLike` cases — they used to drop silently
- Both filter mappers now throw `ArgumentOutOfRangeException` on an unknown DTO value rather than degrading to `Equals`, so a typo surfaces as an actionable error instead of returning the wrong rows
- 25 new tests (`FilterOperatorMappingTests` theory matrices); suite at 491/491

### **Version 1.5.0** — Persisted-query execution
- Two new tools execute studio-authored persisted queries by RtId, with optional runtime overrides:
  - `execute_runtime_query` — loads `RtPersistentQuery`, dispatches on CK subtype
    (`RtSimpleRtQuery` → entity DTOs filtered to the persisted column list;
    `RtAggregationRtQuery` → one scalar row; `RtGroupingAggregationRtQuery` → one row per group)
  - `execute_stream_data_query` — loads `RtStreamDataQuery`, reads `ArchiveRtId` from the entity, dispatches on
    `RtSimpleSdQuery` / `RtAggregationSdQuery` / `RtGroupingAggregationSdQuery` / `RtDownsamplingSdQuery`
- Runtime overrides: `extraFilters` (AND-combined with persisted FieldFilter) for both tools; plus
  `fromOverride`/`toOverride`/`limitOverride`/`sourceRtIdsOverride` for stream-data
- `AggregationMapper.MapCkAggregationName` bridges the CK `AggregationTypes` enum names to the MCP-side
  `AggregationFunctionDto`; persisted columns reuse the same projection logic as transient aggregation
- `RuntimeEntityCrudTools.FilterAttributes` promoted to `internal static` so persisted simple queries can
  project entity DTOs to the persisted column list (mirrors the studio's column-picker behavior)
- 15 new tests; suite now passes 466/466

### **Version 1.4.0** — Runtime + Stream Data Aggregations
- Eight new tools mirror the asset-repo GraphQL transient-query surface:
  - Runtime: `query_entities_aggregation`, `query_entities_grouping`
  - Stream data: `query_stream_data_simple`, `query_stream_data_aggregation`, `query_stream_data_grouping`, `query_stream_data_downsampling`
  - Bonus reads: `get_archive_storage_stats`, `get_rollup_query_metadata`
- Lowercase aggregation function strings (`sum`/`avg`/`min`/`max`/`count`) — AI-ergonomic, mirrors SQL conventions
- Default response-column aliases (`avg_Power`, `count`, …) with optional explicit override per column
- Pre-SDK validation: at-least-one rule, attribute-path required for non-count, alias uniqueness, group-by duplicate check
- `ITenantResolutionService.GetTenantContextAsync` added — unlocks `ITenantContext.GetStreamDataRepository`/`GetArchiveRuntimeStore`/`GetRollupArchiveRuntimeStore`
- `StreamDataContext` helper encapsulates the four-stage resolution cascade (Tenant → Context → StreamRepo → Archive snapshot)
- 51 new tests; suite now passes 451/451

### **Version 1.3.0** — File I/O
- `prepare_file_upload` + `cancel_file_transfer` plus `PUT /file-transfer/upload/{id}` and `GET /file-transfer/download/{id}` HTTP endpoints (disk-backed, 5 GiB cap, 30 min TTL)
- `import_ck_model`, `import_runtime_model`, `export_runtime_model_by_query`, `export_runtime_model_by_deep_graph` — synchronous job polling, returns downloadId for exports
- `dump_tenant` + `restore_tenant` — multi-GB streaming, TUS resumable upload for restore
- `run_fixup_scripts` (Bot service)
- `BotClientContext` + `JobPollingHelper` infrastructure

### **Version 1.2.0** — Full octo-cli command coverage
- Phase 1: tenant lifecycle + identity (users / roles / groups / clients / providers) — 48 tools
- Phase 2: asset (blueprints + CK model libraries) — 18 tools
- Phase 3: communication controller (adapters / pipelines / workloads / data flows / triggers / pools) — 25 tools
- Phase 4: time series + reporting + diagnostics — 14 tools
- Phase 5: identity long-tail (API resources / scopes / secrets, email-domain rules, external tenant mappings, admin provisioning, polymorphic `update_identity_provider`) — 32 tools
- `OctoServiceClientFactory` builds per-tenant SDK clients; each request gets a fresh client with the session's access token
- Destructive operations require explicit `confirm: true` (no interactive prompts)
- 364 unit tests covering all new tools

### **Version 1.1.0**
- OAuth2 Device Authorization Flow for CLI/AI client authentication
- Tenantless `/mcp` endpoint with per-tool `tenantId` parameter
- `authenticate`, `check_auth_status`, `whoami`, `list_tenants` tools
- Identity Server client registration (`octo-mcpServices-device`, `octo-mcpServices-swagger`)
- Session-based token management with automatic refresh
- `ITenantResolutionService` for stateless multi-tenant tool access
- All existing tools extended with optional `tenantId` parameter

### **Version 1.0.0**
- ✅ Dynamic CRUD operations for all CK types
- ✅ Schema discovery and exploration tools
- ✅ Energy community analytics
- ✅ Industrial IoT monitoring
- ✅ Maintenance management tools
- ✅ Advanced analytics and reporting
- ✅ Tool management and statistics
- ✅ Health monitoring and validation
- ✅ Comprehensive configuration options
- ✅ Multi-tenant support

## 🤝 Contributing

1. Fork the repository
2. Create a feature branch
3. Implement changes with tests
4. Update documentation
5. Submit a pull request

## 📄 License

This project is licensed under the MIT License - see the LICENSE file for details.

## 🆘 Support

For support and questions:
- Check the tool documentation: `get_tool_details`
- Monitor tool statistics: `get_tool_statistics`
- Review health status: `/health`
- Contact the development team

---

**Built with ❤️ for the OctoMesh ecosystem**
