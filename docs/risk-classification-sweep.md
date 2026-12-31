---
description: Domain-owner checklist of the risk annotation of every MCP tool, per family, with the rules that produced it.
background: true
---

# MCP Tool Risk-Classification Sweep — Domain-Owner Checklist

**Source-of-truth sweep**: `88a2072` (Phase A) shipped the infrastructure;
this sweep annotated 101 tools across 25 files based on a pattern-deterministic
classifier. Run `dotnet test -c DebugL` — 510/510 pass with the annotations on.

**Scope of this doc**: every tool, every family, its current annotation. Owner
review per family below; flip any annotation that doesn't match the family's
operational reality. Edit the source file + the table in the same PR.

## Summary

Not maintained: the counts of the original sweep (176 tools) drifted as tools were added. The `[McpRisk]`
attributes in `src/McpServices/Tools/` are the source of truth; count them there when you need current numbers.

## Classification convention

- **Low** — read-only, single-instance writes with narrow blast radius. Worker runs without prompting.
- **Medium** — single-instance deletes, schema introspection, audit-worthy writes. Worker logs + UI status, no approval pause.
- **High** — bulk delete, schema/CK destruction, production deploy, force-push. Worker pauses + approval flow.

See `Models/McpRiskLevel.cs` for the enum docstrings.

## Per-family review

### AdapterTools (4 tools)

_Low=4_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_adapters` | **L** | |
| `get_adapter` | **L** | |
| `get_adapter_nodes` | **L** | |
| `get_pipeline_schema` | **L** | |

### AdminProvisioningTools (4 tools)

_High=2 · Low=1 · Medium=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_admin_provisioning_mappings` | **L** | |
| `create_admin_provisioning_mapping` | **H** | |
| `provision_current_user_as_admin` | **H** | |
| `delete_admin_provisioning_mapping` | **M** | |

### ApiResourceTools (4 tools)

_High=3 · Low=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_api_resources` | **L** | |
| `create_api_resource` | **H** | |
| `update_api_resource` | **H** | |
| `delete_api_resource` | **H** | |

### ApiScopeTools (4 tools)

_High=3 · Low=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_api_scopes` | **L** | |
| `create_api_scope` | **H** | |
| `update_api_scope` | **H** | |
| `delete_api_scope` | **H** | |

### ApiSecretTools (8 tools)

_High=6 · Low=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_client_secrets` | **L** | |
| `create_client_secret` | **H** | |
| `update_client_secret` | **H** | |
| `delete_client_secret` | **H** | |
| `get_api_resource_secrets` | **L** | |
| `create_api_resource_secret` | **H** | |
| `update_api_resource_secret` | **H** | |
| `delete_api_resource_secret` | **H** | |

### AuthenticationTools (2 tools)

_Low=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `authenticate` | **L** | |
| `check_auth_status` | **L** — owner: confirm | |

### BlueprintTools (12 tools)

_High=2 · Low=7 · Medium=3_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `list_blueprints` | **L** | |
| `install_blueprint` | **H** | |
| `get_blueprint_history` | **L** | |
| `get_blueprint_update_info` | **L** | |
| `preview_blueprint_update` | **L** | |
| `update_blueprint` | **M** | |
| `list_blueprint_snapshots` | **L** | metadata and verdict only, no attribute values; in the agents' reading list |
| `get_blueprint_snapshot` | **M** | read-only, but returns overwritten attribute values; always refused for agents (`ForbiddenForAgents`); paged, take ≤ 1000 |
| `list_blueprint_installations` | **L** | |
| `preview_blueprint_uninstall` | **L** | AB#9034: dry run via the preview route only (deleted vs. kept entities); an old server gives ErrorCode BlueprintUninstallPreviewUnsupported, never an uninstall |
| `uninstall_blueprint` | **H** | |
| `refresh_blueprint_catalogs` | **M** | same level as `refresh_ck_catalogs` |

### CkModelFileTools (4 tools)

_Low=2 · Medium=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `import_ck_model` | **M** | |
| `import_runtime_model` | **M** | |
| `export_runtime_model_by_query` | **L** | |
| `export_runtime_model_by_deep_graph` | **L** | |

### CkModelValidationTools (1 tool)

_Low=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `validate_ck_model` | **L** | read-only validation of a CK model draft, nothing imported or written |
| `validate_blueprint` | **L** | read-only validation of a blueprint draft (AB#9371), nothing installed or written |

### CkModelLibraryTools (10 tools)

_High=1 · Low=7 · Medium=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `list_ck_catalogs` | **L** | |
| `list_ck_catalog_models` | **L** | |
| `get_ck_catalog_model_types` | **L** | AB#9370: reads a catalog model version (types, attributes, roles, enums) without importing; paged, take ≤ 50 |
| `refresh_ck_catalogs` | **M** — owner: confirm | |
| `get_ck_library_status` | **L** | |
| `get_ck_index_states` | **L** | reads which declared indexes failed or are missing; paged, take ≤ 1000 |
| `check_ck_dependencies` | **L** — owner: confirm | |
| `check_ck_upgrade` | **L** — owner: confirm | |
| `import_ck_from_catalog` | **M** | |
| `fix_all_ck_models` | **H** — owner: confirm | |

### ClientManagementTools (14 tools)

_High=5 · Low=4 · Medium=5_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_clients` | **L** | |
| `get_client` | **L** | |
| `add_client_credentials_client` | **M** | |
| `add_device_code_client` | **M** | |
| `add_authorization_code_client` | **M** | |
| `delete_client` | **H** | |
| `get_client_mirrors` | **L** | |
| `provision_client_in_existing_tenants` | **H** | |
| `provision_client_in_tenant` | **H** | |
| `unprovision_client_from_tenant` | **H** | |
| `set_client_auto_provision` | **M** | |
| `set_client_mirror_roles` | **H** | dry run by default; the list reaches every child tenant, also future ones (AB#9926) |
| `get_client_mirror_roles` | **L** | |
| `add_scope_to_client` | **M** | |

### CommunicationLifecycleTools (2 tools)

_High=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `enable_communication` | **H** | |
| `disable_communication` | **H** | |

### DataFlowTriggerDeploymentSiteTools (9 tools)

_High=6 · Low=3_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `deploy_data_flow` | **H** | |
| `undeploy_data_flow` | **H** | |
| `get_data_flow_status` | **L** | |
| `deploy_triggers` | **H** | |
| `undeploy_triggers` | **H** | |
| `get_deployment_sites` | **L** | |
| `undeploy_deployment_site` | **H** | Removes the deployment site's operator resources; remediation for the `disable_communication` refusal |
| `get_adapter_pool_queue` | **L** | Read-only view of an adapter pool's queue |
| `cancel_queued_execution` | **H** | Destroys one queued work item — it becomes `Cancelled` and never runs. Deliberately **not** Medium: the taxonomy would read it as a single-instance delete, but every destructive verb in this family pauses the worker, and discarding a tenant's queued run unannounced is what the approval gate is for. Refuses an execution that already holds a lease (409) — interrupting a running pipeline is a different operation |

### DiagnosticsTools (1 tool)

_Medium=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `reconfigure_log_level` | **M** | |

### EmailDomainGroupRuleTools (5 tools)

_Low=2 · Medium=3_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_email_domain_group_rules` | **L** | |
| `get_email_domain_group_rule` | **L** | |
| `create_email_domain_group_rule` | **M** | |
| `update_email_domain_group_rule` | **M** | |
| `delete_email_domain_group_rule` | **M** | |

### ExternalTenantUserMappingTools (6 tools)

_High=3 · Low=2 · Medium=1_  ·  **Owner reviewed:** ☑

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_external_tenant_user_mappings` | **L** | |
| `get_external_tenant_user_mapping` | **L** | |
| `lookup_source_tenant_user` | **M** | reveals that an identity exists in another tenant (exact match only, rate-limited, audited) |
| `create_external_tenant_user_mapping` | **H** | grants a user of another tenant (sibling tenants included) access with groups; raised from M |
| `update_external_tenant_user_mapping` | **H** | changes the roles a user of another tenant holds (privilege change, same blast radius as create/delete); raised from M |
| `delete_external_tenant_user_mapping` | **H** | removes a grant (revocation at the next exchange); raised from M, keeps `confirm=true` |

### CrossTenantGrantPermissionTools (2 tools)

_High=1 · Low=1_  ·  **Owner reviewed:** ☑

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_cross_tenant_grant_permissions` | **L** | read-only; only the tenant's own administrators may read it |
| `set_cross_tenant_grant_permissions` | **H** | decides which tenants may look up and grant this tenant's users; `confirm=true` |

### FileTransferTools (3 tools)

_High=1 · Low=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `prepare_file_upload` | **L** | |
| `cancel_file_transfer` | **L** | |
| `run_fixup_scripts` | **H** | |

### GroupManagementTools (10 tools)

_Low=2 · Medium=8_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_groups` | **L** | |
| `get_group` | **L** | |
| `create_group` | **M** | |
| `update_group` | **M** | |
| `delete_group` | **M** | |
| `update_group_roles` | **M** | |
| `add_user_to_group` | **M** | |
| `remove_user_from_group` | **M** | |
| `add_group_to_group` | **M** | |
| `remove_group_from_group` | **M** | |

### IdentityProviderTools (8 tools)

_High=2 · Low=1 · Medium=5_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_identity_providers` | **L** | |
| `delete_identity_provider` | **H** | |
| `add_oauth_identity_provider` | **H** | sets a client secret |
| `add_azure_entra_id_identity_provider` | **H** | sets a client secret |
| `add_open_ldap_identity_provider` | **M** | |
| `add_active_directory_identity_provider` | **M** | |
| `add_octo_tenant_identity_provider` | **M** | |
| `update_identity_provider` | **H** | |

### IdentityTools (2 tools)

_Low=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `whoami` | **L** — owner: confirm | |
| `list_tenants` | **L** | |

### PipelineTools (8 tools)

_High=2 · Low=5 · Medium=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_pipeline_status` | **L** | |
| `deploy_pipeline` | **H** | |
| `execute_pipeline` | **H** — owner: confirm | |
| `set_pipeline_debug` | **M** | |
| `get_pipeline_debug` | **L** | |
| `get_pipeline_executions` | **L** | |
| `get_latest_pipeline_execution` | **L** | |
| `get_pipeline_debug_points` | **L** | |

### ReportingTools (2 tools)

_High=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `enable_reporting` | **H** | |
| `disable_reporting` | **H** | Reversible flag flip, report data is kept; precondition for `delete_tenant` / `detach_tenant` |

### AiLifecycleTools (2 tools)

_High=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `enable_ai` | **H** | needs Communication enabled on the tenant |
| `disable_ai` | **H** | reversible flag flip, AI data is kept; precondition for `delete_tenant` / `detach_tenant` |

### AiSpendTools (2 tools)

_Low=1, High=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_ai_spend` | **L** | read-only: cap and spend of the own tenant, or of another tenant for `AiBudgetAdmin` of the system tenant (AB#8690) |
| `set_ai_spend_cap` | **H** | decides the central-key LLM spend of a tenant; `confirm=true`, reason; `AiBudgetAdmin` of the system tenant only, audited (AB#8690) |

### RiskMetadataTools (1 tool)

_Low=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_tool_risk_metadata` | **L** | |

### RoleManagementTools (4 tools)

_Low=1 · Medium=3_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_roles` | **L** | |
| `create_role` | **M** | |
| `update_role` | **M** | |
| `delete_role` | **M** | |

### RuntimeAggregationTools (3 tools)

_Low=3_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `execute_runtime_query` | **L** — owner: confirm | |
| `query_entities_aggregation` | **L** | |
| `query_entities_grouping` | **L** | |

### RuntimeEntityCrudTools (9 tools)

_High=2 · Low=5 · Medium=3_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `query_entities` | **L** | |
| `query_entities_simple` | **L** | |
| `get_entity_by_id` | **L** | |
| `create_entity` | **M** | refuses Secret values |
| `update_entity` | **M** | refuses Secret values; `clearSecretAttributes` |
| `delete_entity` | **M** | |
| `set_entity_secrets` | **H** | sets/rotates/clears Secret values of an existing entity |
| `create_entity_with_secrets` | **H** | creates an entity with its Secret values (required secrets) |
| `navigate_associations` | **L** — owner: confirm | |
| `get_association_tree` | **L** | |

### CkMethodTools (1 tool)

_Medium=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `invoke_ck_method` | **M** | generic write like `create_entity`; the asset repository's method gateway authorizes with the caller's token; System model methods (dedicated High tools with confirm gates), knowledge page types and methods with a sensitive result or parameter are refused, so the tool cannot bypass their approval or the content guard |

### SecretMaintenanceTools (3 tools)

_High=1 · Low=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_secret_status` | **L** | environment status, sweep runs, report — never values |
| `get_secret_inventory` | **L** | asset-repo secrets overview (inventory + optional summary/usedBy) — never values |
| `start_secret_sweep` | **H** | static level; Verify needs no confirm, writing modes need `confirm=true`; no Decrypt |
| `restore_secret_sweep_dump` | **H** | replaces the tenant database with a pre-sweep dump (may bring plaintext secrets back); `confirm=true` required |

### SchemaDiscoveryTools (5 tools)

_Low=5_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_available_archive_paths` | **L** | |
| `get_available_models` | **L** | |
| `get_available_types` | **L** | |
| `get_type_schema` | **L** | |
| `search_types` | **L** | |

### StreamDataAggregationTools (5 tools)

_Low=5_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `execute_stream_data_query` | **L** — owner: confirm | |
| `query_stream_data_simple` | **L** | |
| `query_stream_data_aggregation` | **L** | |
| `query_stream_data_grouping` | **L** | |
| `query_stream_data_downsampling` | **L** | |

### StreamDataMetadataTools (2 tools)

_Low=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_archive_storage_stats` | **L** | |
| `get_rollup_query_metadata` | **L** | |

### TenantBackupTools (2 tools)

_Medium=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `dump_tenant` | **M** | |
| `restore_tenant` | **M** | |

### TenantManagementTools (8 tools)

_High=5 · Low=1 · Medium=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_tenants` | **L** | |
| `create_tenant` | **H** | |
| `delete_tenant` | **M** | |
| `clean_tenant` | **H** | |
| `attach_tenant` | **H** | |
| `detach_tenant` | **H** | |
| `clear_tenant_cache` | **H** | |
| `update_system_ck_model` | **M** | |

### TimeSeriesTools (12 tools)

_High=10 · Low=1 · Medium=1_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `enable_stream_data` | **H** | |
| `disable_stream_data` | **H** | Reversible flag flip; refused (Conflict) while archives are activated; precondition for delete_tenant / detach_tenant |
| `activate_archive` | **H** — owner: confirm | |
| `add_archive_column` | **H** | Additive schema change of an activated archive (nullable column, history kept); idempotent |
| `disable_archive` | **H** | |
| `enable_archive` | **H** | |
| `retry_archive_activation` | **H** — owner: confirm | |
| `delete_archive` | **M** | |
| `list_rollups_for_archive` | **L** | |
| `freeze_rollup_archive` | **H** — owner: confirm | |
| `unfreeze_rollup_archive` | **H** | |
| `rewind_rollup_watermark` | **H** — owner: confirm | |

### ToolManagementTools (4 tools)

_Low=4_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `list_available_tools` | **L** | |
| `get_tool_details` | **L** | |
| `get_tool_statistics` | **L** | |
| `validate_tool_parameters` | **L** — owner: confirm | |

### UserManagementTools (7 tools)

_High=1 · Low=1 · Medium=5_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_users` | **L** | |
| `create_user` | **M** | |
| `update_user` | **M** | |
| `delete_user` | **M** | |
| `reset_user_password` | **H** | |
| `add_user_to_role` | **M** | |
| `remove_user_from_role` | **M** | |

### WorkloadTools (7 tools)

_High=3 · Low=2 · Medium=2_  ·  **Owner reviewed:** ☐

| Tool | Current | Notes for review |
|------|---------|------------------|
| `get_workloads_by_chart` | **L** | |
| `update_workload_chart_version` | **M** | |
| `get_workload_resources` | **L** | read-only |
| `update_workload_resources` | **M** | writes runtime state (sizing), does not deploy; same level as `update_workload_chart_version` |
| `deploy_workload` | **H** | |
| `undeploy_workload` | **H** | |
| `move_pipelines` | **H** | |

## Secret attributes

Concept §4.7 says "tools that set secrets are classified high risk". `ToolRiskRegistry` is static — one level
per tool, reflected once at startup — so a tool cannot become high risk only when its payload targets a
`SECRET` attribute. Instead of raising every generic write to High (which would gate every ordinary entity
update behind an approval), secret writes were split out:

- `create_entity` / `update_entity` stay **Medium** and **refuse** a non-empty value for a Secret attribute
  (the error names `set_entity_secrets`). `null`, `""` and an echoed `{ "isSet": … }` marker mean
  "unchanged". `update_entity` gained `clearSecretAttributes` (clearing loses a credential but exposes
  nothing; the engine refuses clearing a required secret).
- `set_entity_secrets` (**High**) and `create_entity_with_secrets` (**High**) are the only entity tools that
  write a secret value; their `secrets` argument refuses non-secret attributes and empty values (placeholder-looking
  strings are ordinary values since 2026-10-06).
  `create_entity_with_secrets` exists because the engine refuses to insert an entity whose type has a
  required secret without a value (rule message 2), so `create_entity` + `set_entity_secrets` cannot create it.
- Identity providers: `add_oauth_identity_provider` and `add_azure_entra_id_identity_provider` were raised
  from Medium to **High** because they hand a client secret to the platform; `update_identity_provider` was
  already High.
- `start_secret_sweep` is **High** as a whole (three of its four modes — Encrypt, Reprotect, CleanupUnreadable —
  rewrite or remove stored secrets and need `confirm=true`, which is forwarded to the bot service);
  `get_secret_status` is Low (environment status, run list and report: counts and references, never values).
- `get_secret_inventory` is Low: it reads the asset-repo secrets overview (slot metadata and counts, never values)
  through a small typed GraphQL client (`RuntimeSecretInventoryClient`) with the caller's token.

Pinned by `tests/McpServices.Tests/Services/SecretToolRiskClassificationTests.cs`.
