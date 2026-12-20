# Liunium `v0.1.0` Integration Guide (Layer 2 & Layer 3)

Practical guide for connecting **Layer 2** (external tool hosts / MCP servers / runnable agents) and **Layer 3** (desktop/web apps, bots, IDEs) to the headless **Liunium** kernel.

---

## 1. Core HTTP / SSE Endpoints

> **Auth note:** `/api/v1/health` is always open. All other endpoints enforce trusted host authorization (`403 host_authorization_required`) when called without the host's configured request boundary/header (in standalone tests or trusted loopback hosts, configure your host auth middleware when embedding `Liunium.AspNetCore`).

| Area | Method & Path | Purpose |
|------|--------------|---------|
| Health | `GET /api/v1/health` | Liveness check (`status: "ok"`, `version: "0.1.0"`) |
| Model Providers | `GET /api/v1/model-providers` | List configured provider instances |
| | `POST /api/v1/model-providers` | Register an OpenAI-compatible or Anthropic provider |
| | `PUT /api/v1/model-providers/{id}` | Update provider (requires `If-Match` ETag) |
| | `DELETE /api/v1/model-providers/{id}` | Delete provider (requires `If-Match` ETag) |
| Model Routes | `GET /api/v1/model-routes` | List route purposes and candidate chains |
| | `PUT /api/v1/model-routes/{purpose}` | Bind ordered failover candidates for a `purpose` |
| | `POST /api/v1/model-resolution/preview` | Dry-run model resolution for a strategy |
| Projects & Sessions | `POST /api/v1/projects` | Register a workspace project (`{ "name", "path" }`) |
| | `POST /api/v1/sessions` | Create a session bound to a published `mode_version_id` |
| | `GET /api/v1/sessions` | List sessions |
| Run Control & SSE | `GET /api/v1/runs/{runId}/orchestration` | Inspect run status, tasks, `agent_instances`, supervision findings |
| | `GET /api/v1/runs/{runId}/stream?after_seq=N` | **SSE stream** with cursor-based resume (`after_seq`) |
| | `GET /api/v1/runs/{runId}/teammates` | List active teammate actors in a multi-agent run |
| | `GET /api/v1/runs/{runId}/replay` | Replay durable run history |
| Approvals | `GET /api/v1/approvals?status=pending&run_id={runId}` | List approval requests |
| | `GET /api/v1/approvals/{id}` | Inspect one approval request |
| | `POST /api/v1/approvals/{id}/decision` | Submit `{ "decision": "approved" \| "denied" }` |
| | `POST /api/v1/approvals/batch-decision` | Decide multiple pending approvals |
| TinaChat (Intent Handoff) | `POST /api/v1/tina-chat/participants` | Register human or agent participant (`can_interpret_intent`) |
| | `POST /api/v1/tina-chat/conversations` | Create a planning conversation |
| | `POST /api/v1/tina-chat/conversations/{id}/intents` | Propose a structured intent brief |
| | `POST /api/v1/tina-chat/conversations/{id}/intents/{intentId}/decision` | Accept/reject brief (with `expected_revision` CAS) |
| | `POST /api/v1/tina-chat/conversations/{id}/intents/{intentId}/execute` | Handoff accepted brief to an isolated execution session (`409 intent_requires_clarification` if `blocking_questions` is non-empty) |

---

## 2. Copy-Paste Walkthrough (Health → Provider → Route → Project → Session)

```bash
BASE="http://127.0.0.1:48731"

# 1. Start Liunium with the 10-role expert pack
mkdir -p /tmp/liunium-demo
ASPNETCORE_URLS="$BASE" \
TinadecPersistence__Enabled="true" \
TinadecPersistence__Provider="Sqlite" \
TinadecPersistence__DataRoot="/tmp/liunium-demo" \
TinadecPersistence__Sqlite__DatabasePath="/tmp/liunium-demo/liunium.db" \
TinadecAgent__BootstrapPackPath="$PWD/Configuration/experts-agent-pack.json" \
dotnet Api/bin/Release/net11.0/Liunium.Api.dll &

# 2. Verify health
curl -s "$BASE/api/v1/health" | jq .

# 3. Register an OpenAI-compatible provider (replace base_url and api_key in your environment)
PROVIDER_ID=$(curl -s -X POST "$BASE/api/v1/model-providers" \
  -H "Content-Type: application/json" \
  -d '{
    "driver": "openai",
    "protocol": "openai-chat",
    "display_name": "Primary OpenAI-Compatible",
    "connection_kind": "api-key",
    "base_url": "https://api.openai.com/v1",
    "model": "gpt-4o-mini",
    "api_key": "'"$OPENAI_API_KEY"'",
    "enabled": true
  }' | jq -r '.id')

# 4. Bind failover candidates to a route purpose
curl -s -X PUT "$BASE/api/v1/model-routes/experts-planning" \
  -H "Content-Type: application/json" \
  -d '{
    "candidates": [
      { "provider_instance_id": "'"$PROVIDER_ID"'", "model": "gpt-4o" },
      { "provider_instance_id": "'"$PROVIDER_ID"'", "model": "gpt-4o-mini" }
    ]
  }' | jq .

# 5. Preview resolution
curl -s -X POST "$BASE/api/v1/model-resolution/preview" \
  -H "Content-Type: application/json" \
  -d '{"strategy":{"kind":"route","route_purpose":"experts-planning"}}' | jq .

# 6. Create a workspace project
curl -s -X POST "$BASE/api/v1/projects" \
  -H "Content-Type: application/json" \
  -d '{"name":"demo-project","path":"/tmp/liunium-demo/workspace"}' | jq .
```

For the full `TinaChat` wish-planning → `409 intent_requires_clarification` → clarified handoff to `experts-core` flow, see the executable reference test `WishPlanner_BlockingBriefRejected_AcceptedBriefHandsOffToExpertsCore` in `tests/Liunium.Api.Tests/LiuniumV010EndToEndTests.cs`.

---

## 3. External Tool Host / MCP Server Contract (Layer 2)

Liunium never embeds concrete sandbox executors or product-specific tools. Layer 2 integrates in either of two ways:

### Option A: Implement `IToolProvider` in-process (when embedding `Liunium.Runtime`)

Required methods (`Liunium.Abstractions.Ports.IToolProvider`):

1. `EnsureStartedAsync(string workspaceRoot, CancellationToken ct)` → returns `ToolManifestDto`
2. `GetManifestAsync(string workspaceRoot, CancellationToken ct)` → returns `ToolManifestDto`
3. `CallAsync(string workspaceRoot, ToolWireRequestDto request, TimeSpan? timeout, CancellationToken ct)` → returns `ToolWireResponseDto`
4. `ShutdownAsync(CancellationToken ct)`

**Mandatory manifest v2 invariants for autonomous runs:**
- `ProtocolVersion = 2`
- `ManifestHash = ToolManifestHasher.Compute(entries)`
- Every tool ID declared in an agent's `tool_scope` (excluding core virtual tools such as `team_*`, `load_skill`, `tina_chat_*`, `tinadec_*`) **must** exist in `Tools`, otherwise run admission fails closed with `spawnable_template_tools_unauthorized`.
- Mark every workspace-mutating or external-world tool with `MutatesWorkspace = true` and `RequiresApproval = true` (and appropriate `Risk`: `"medium"` / `"high"`).

### Option B: Connect MCP Servers

Register HTTP (Streamable HTTP) or SSE MCP servers via `tool_mcp_resources`. Header credentials are stored as `ISecretStore` references and resolved only at call time (`MaterializeForCallAsync`).

---

## 4. Switching Between `experts-core` and `experts-full`

`Configuration/experts-agent-pack.json` ships two published modes:

| Mode Slug | Active Roster | Default Use Case |
|-----------|--------------|------------------|
| `experts-core` (default) | `wish-planner` → `coordinator` → `designer`, `coder`, `reviewer` (5 roles) | Everyday feature delivery with cross-review |
| `experts-full` | `wish-planner` → `coordinator` → `researcher`, `architect`, `designer`, `coder`, `refactorer`, `integrator`, `reviewer`, `doc-writer` (10 roles) | Complex refactors, architecture design, multi-worktree integration, docs |

To switch, bind a session to the published `mode_version_id` of `experts-full` (or update workspace defaults).

**`ModelRoutePurpose` mapping:** See `Configuration/model-routes.experts.example.json`. Key best practices:
- Configure **at least 2 candidates** for critical routes (`experts-planning`, `experts-orchestration`, `experts-coding`) so `ModelHealthRegistry` can fail over automatically on `rate_limited` / `provider_server_error` and cool down the unhealthy candidate.
- Point `experts-review` to a **different model family or provider** than `experts-coding` for independent cross-review.
- Enable `supports_image_input: true` on `experts-vision` (`designer`) if passing UI screenshots.

> **Note on `wish-planner`:** Uses `tool_scope: []` by default for server-driven `TinaChat` flows. If a downstream host wants `wish-planner` to proactively send chat messages or propose briefs inside a session tool loop, explicitly grant the relevant `tina_chat_*` virtual tools.

---

## 5. Preserved Compatibility Names & Future Breaking-Change Candidates

To keep `v0.1.0` non-breaking for existing hosts and migrations, the following names are intentionally preserved:

- Lowercase `tinadec` protocol headers, tool IDs (`tinadec_*`), SQLite table names, and migration IDs
- Configuration prefixes (`TinadecPersistence:*`, `TinadecAgent:*`, `TinadecModelHealth:*`, `TinadecTools:*`)
- DI / ASP.NET Core extension methods (`AddTinadecCore()`, `AddTinadecCoreHttp()`, `UseTinadecCoreExceptionHandler()`, `MapTinadecCore()`)
- Health endpoint name field (`"name": "tinadec-core"`)
- Optional extension ports retained in `Abstractions/Ports/` (`IPeerDelegationCoordinator`, `ICompanionSessionBackflow`, `IExplorationGraph`, `IPlanLedger`, `IUiPreferencesService`, `IMarketCatalogService`, `IExternalCliDiscoveryService`, `IVectorStore`) — all resolved optionally via `GetService<T>()` so they never break DI when unimplemented

Candidate breaking changes for a future `v0.2.0` / `v1.0.0` (not done in `v0.1.0`):
- Renaming `AddTinadecCore` / `MapTinadecCore` / `TinadecPersistence:*` to `Liunium*`
- Renaming the health payload `"name"` from `"tinadec-core"` to `"liunium"`
- Deciding whether to remove or relocate unused optional ports after Layer 2/3 requirements stabilize
