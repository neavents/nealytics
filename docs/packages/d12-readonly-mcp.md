# Package D12: Built-In Scoped Read-Only MCP Server (`POST /api/v1/mcp`)

Status: locally qualified on `feat/developer-operator-tools-d12-readonly-mcp` (see [verification ledger](d12-readonly-mcp-verification.md)).

## User-visible outcome

- Opt-in HTTP Streamable / JSON-RPC 2.0 MCP endpoint mapped at `POST /api/v1/mcp` only when `TelemetryEngine:EnableMcpServer = true` (`false` by default).
- Strict read-only credential & transport boundary:
  - Always requires an authenticated read Bearer JWT with `project_id` and `tenant_id` or `tenant_set`.
  - Explicitly rejects write/admin credentials (`X-Project-Key`, `?k=`, `X-Admin-Reload-Key`) with `403` (`write_credential_rejected`), even when paired with a valid Bearer JWT.
  - Requires `Content-Type: application/json` (`415` otherwise) and bounds body size to `TelemetryEngine:McpMaxRequestBytes` (default `32768`, valid `4096..262144`, `413` otherwise).
  - Enforces per-project/per-tenant `TenantQueryGate` (`429 Retry-After: 1`), `AnalyticsResultCache` (`MISS`/`HIT`/`BYPASS`), and ClickHouse read budgets (`isError: true` with `query_budget_exceeded`).
- Exposes seven strictly read-only, project- and tenant-scoped analytics tools filtered by caller read scopes and `role=admin` (`explain_plan` only), with zero write, DDL, or arbitrary SQL surface:
  1. `describe_schema` (`schema`)
  2. `query_saved_report` (`reports`)
  3. `query_named_metric` (`metrics`)
  4. `query_breakdown` (`breakdown`)
  5. `query_timeseries` (`timeseries`)
  6. `query_funnel` (`funnel`)
  7. `explain_plan` (`role=admin` + `plans` + `metrics`|`reports`)
