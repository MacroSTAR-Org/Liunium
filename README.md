# Liunium

**A lean, headless, MIT-licensed .NET 11 multi-agent orchestration kernel (`v0.1.0`).**

[English](README.md) · [简体中文](README.zh-CN.md) · [Integration Guide](docs/integration-guide.md)

Liunium is the **Layer 1 kernel** extracted and slimmed from [TinadecCore](https://github.com/Tinadec/TinadecCore). It provides dual-layer multi-agent orchestration (`DmaEA`), intent clarification & handoff (`TinaChat`), model routing with failover & circuit-breaker cooldown (`Models`), governance & approval gates (`Governance`), durable SQLite checkpoints (`Lifecycle` + `Storage.Migrations.Sqlite`), local skills, and mountable ASP.NET Core endpoints—with **zero UI, zero product-specific business logic, and zero monorepo dependencies**.

---

## Three-Layer Architecture

| Layer | Responsibility | Examples |
|-------|---------------|----------|
| **Layer 1: `Liunium` (this repo)** | Headless orchestration kernel: `DmaEA`, `TinaChat`, `Models`, `Governance`, `Lifecycle`, `Memory`, `Tools` contracts, local `Skills`, SQLite persistence, `/api/v1` HTTP/SSE surface | `Liunium.Runtime`, `Liunium.AspNetCore`, `Liunium.Api` |
| **Layer 2: External Tool Host / Runnable Agents** | Concrete sandboxed file/shell/git/browser execution, MCP servers, specialized runtime packs | Custom `IToolProvider` / MCP server hosts |
| **Layer 3: Upper-Level Applications** | Product UI, desktop/web clients, bots, IDE plugins, domain workflows | Desktop apps, web consoles, Slack/Discord bots |

---

## What Changed vs. Upstream `TinadecCore`

Slimmed from `main` (`285bcf2`) — **net reduction of ~68,464 lines** before adding the 10-role expert pack and E2E tests:

- **Kept (core kernel):**
  - `DmaEA` dual-layer orchestration (including `team_plan`, `team_spawn`, `team_message`, `team_wait`, `team_integrate`, and async Actor mailbox)
  - `TinaChat` (intent briefs, `blocking_questions` interception with `409 intent_requires_clarification`, accepted handoff to isolated execution sessions)
  - `Models` (provider instances, multi-candidate route chains, failover, `ModelHealthRegistry` durable cooldown)
  - `Governance`, `Lifecycle`, `LoopGuard`, `Context`, `Memory`, `Prompts`, `Strategies` (F#), `Tenancy`, `AgentConfiguration`, `AgentGraph`
  - `Tools` contracts & MCP client pool, local `Skills`
  - `Storage.Migrations.Sqlite` (13 EF Core contexts)
- **Removed (non-kernel slices):**
  - `AcpServer`, `VectorStore`, `Storage.Migrations.PostgreSql` (configuring PostgreSQL now fails fast with a clear `NotSupportedException`)
  - `Peers`, `Companion`, `Exploration`, `ProjectBoard`, `SpatialBoard`, `LiveExplainer`
  - `Auth` / OIDC, `AgentEvaluation*`, `UiPreferencesService`
  - `Skills` remote market / APM / CLI discovery
  - Dead leftovers: `LiveExplainerModelSlot`, `PeerProxy` resolver branches, unused `IMarketInstallService`
- **Added in `v0.1.0`:**
  - `Configuration/experts-agent-pack.json` — 10-role general expert pack (`experts-core` 5-role default + `experts-full` 10-role roster)
  - `Configuration/model-routes.experts.example.json` — placeholder mapping for all 10 `ModelRoutePurpose` slots
  - Local mock closed-loop E2E tests (`tests/Liunium.Api.Tests/LiuniumV010EndToEndTests.cs`)

> **Compatibility note:** Lowercase `tinadec` protocol headers, tool IDs, database table names, migration IDs, and public extension names (`AddTinadecCore` / `MapTinadecCore`) are intentionally preserved for backward compatibility in `v0.1.0`.

---

## Requirements

- **.NET SDK 11.0** (`11.0.100` in `global.json`)
- No external database, Docker, API key, or monorepo directory is required for local startup or tests (SQLite is built in).

---

## Quick Start

### 1. Build & Test

```bash
dotnet restore Liunium.slnx
dotnet build Liunium.slnx -c Release --no-restore
dotnet test tests/Liunium.Architecture.Tests/Liunium.Architecture.Tests.csproj -c Release --no-build
dotnet test tests/Liunium.Governance.Tests/Liunium.Governance.Tests.csproj -c Release --no-build
dotnet test tests/Liunium.Context.Tests/Liunium.Context.Tests.csproj -c Release --no-build
dotnet test tests/Liunium.Harness.Tests/Liunium.Harness.Tests.csproj -c Release --no-build
dotnet test tests/Liunium.Api.Tests/Liunium.Api.Tests.csproj -c Release --no-build
```

### 2. Run Standalone API Server (with the 10-Role Expert Pack)

```bash
mkdir -p /tmp/liunium-data
ASPNETCORE_URLS="http://127.0.0.1:48731" \
TinadecPersistence__Enabled="true" \
TinadecPersistence__Provider="Sqlite" \
TinadecPersistence__DataRoot="/tmp/liunium-data" \
TinadecPersistence__Sqlite__DatabasePath="/tmp/liunium-data/liunium.db" \
TinadecAgent__BootstrapPackPath="$PWD/Configuration/experts-agent-pack.json" \
dotnet Api/bin/Release/net11.0/Liunium.Api.dll
```

Check health:

```bash
curl http://127.0.0.1:48731/api/v1/health
# {"name":"tinadec-core","status":"ok","version":"0.1.0","time":"..."}
```

### 3. Pack NuGet Packages

```bash
dotnet pack Liunium.slnx -c Release --no-build
# Output: artifacts/packages/Liunium.*.0.1.0.nupkg (21 packable kernel projects)
```

Primary public entry packages: `Liunium.Contracts`, `Liunium.Abstractions`, `Liunium.Runtime`, `Liunium.AspNetCore`.

For full HTTP/SSE API tables, copy-paste walkthroughs, MCP/tool-host contracts, and expert-pack routing guidance, see [docs/integration-guide.md](docs/integration-guide.md).

---

## License & Attribution

MIT License — see [LICENSE](LICENSE). Derived from `TinadecCore` (`Copyright (c) 2026 Lincube`). All original MIT attribution is preserved.
