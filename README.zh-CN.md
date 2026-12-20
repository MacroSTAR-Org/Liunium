# Liunium

**轻量、无头、MIT 开源的 .NET 11 多智能体编排内核（`v0.1.0`）。**

[English](README.md) · [简体中文](README.zh-CN.md) · [接入指南](docs/integration-guide.md)

Liunium 是从 [TinadecCore](https://github.com/Tinadec/TinadecCore) 裁剪重命名而来的**第 1 层通用内核**。完整保留双层多智能体编排（`DmaEA`）、意图澄清与交接（`TinaChat`）、多模型路由故障转移与熔断冷却（`Models`）、治理与审批门禁（`Governance`）、SQLite 持久化检查点（`Lifecycle` + `Storage.Migrations.Sqlite`）、本地技能与可挂载的 ASP.NET Core 接口——**不含任何界面、具体业务或父仓依赖**。

---

## 三层架构定位

| 层级 | 职责 | 示例 |
|------|------|------|
| **第 1 层：`Liunium`（本仓库）** | 无头编排内核：`DmaEA`、`TinaChat`、`Models`、`Governance`、`Lifecycle`、`Memory`、`Tools` 契约、本地 `Skills`、SQLite 持久化、`/api/v1` HTTP/SSE 接口 | `Liunium.Runtime`、`Liunium.AspNetCore`、`Liunium.Api` |
| **第 2 层：外部工具宿主 / 可运行 Agent** | 沙箱文件/命令/Git/浏览器执行器、MCP Server、领域运行包 | 自定义 `IToolProvider` / MCP 宿主 |
| **第 3 层：上层软件** | 产品界面、桌面端/Web、Bot、IDE 插件、具体业务流 | 桌面客户端、控制台、机器人 |

---

## 与上游 `TinadecCore` 的裁剪对比

基于 `main`（`285bcf2`）裁剪，净删约 **68,464 行**非内核代码（未计后续新增专家包与 E2E 测试）：

- **保留（核心内核）：**
  - `DmaEA` 双层编排（含 `team_plan`、`team_spawn`、`team_message`、`team_wait`、`team_integrate` 与异步 Actor 邮箱）
  - `TinaChat`（意图简报、`blocking_questions` 拦截返回 `409 intent_requires_clarification`、采纳后交接隔离执行会话）
  - `Models`（Provider 实例、多候选路由链、故障转移、`ModelHealthRegistry` 持久化冷却熔断）
  - `Governance`、`Lifecycle`、`LoopGuard`、`Context`、`Memory`、`Prompts`、`Strategies`（F#）、`Tenancy`、`AgentConfiguration`、`AgentGraph`
  - `Tools` 契约与 MCP 连接池、本地 `Skills`
  - `Storage.Migrations.Sqlite`（13 个 EF Core 上下文）
- **移除（非内核模块）：**
  - `AcpServer`、`VectorStore`、`Storage.Migrations.PostgreSql`（若误配 PostgreSQL 会直接抛出清晰的 `NotSupportedException`）
  - `Peers`、`Companion`、`Exploration`、`ProjectBoard`、`SpatialBoard`、`LiveExplainer`
  - `Auth` / OIDC、`AgentEvaluation*`、`UiPreferencesService`
  - `Skills` 远程市场 / APM / CLI 发现
  - 僵尸残留：`LiveExplainerModelSlot`、`PeerProxy` 死分支、零消费的 `IMarketInstallService`
- **`v0.1.0` 新增：**
  - `Configuration/experts-agent-pack.json` —— 10 人通用专家包（默认 `experts-core` 5 人班底 + `experts-full` 10 人全量班底）
  - `Configuration/model-routes.experts.example.json` —— 10 个 `ModelRoutePurpose` 槽位映射占位模板
  - 4 条零外部 Key 本地 Mock 闭环 E2E 测试（`tests/Liunium.Api.Tests/LiuniumV010EndToEndTests.cs`）

> **兼容说明：** `v0.1.0` 刻意保留小写 `tinadec` 协议头、工具名、表名、迁移 ID 及公开扩展方法名（`AddTinadecCore` / `MapTinadecCore`），以确保与下游兼容。

---

## 环境要求

- **.NET SDK 11.0**（`global.json` 指定 `11.0.100`）
- 本地启动与测试无需外部数据库、Docker、真实 API Key 或父仓目录（内置 SQLite）。

---

## 快速上手

### 1. 构建与测试

```bash
dotnet restore Liunium.slnx
dotnet build Liunium.slnx -c Release --no-restore
dotnet test tests/Liunium.Architecture.Tests/Liunium.Architecture.Tests.csproj -c Release --no-build
dotnet test tests/Liunium.Governance.Tests/Liunium.Governance.Tests.csproj -c Release --no-build
dotnet test tests/Liunium.Context.Tests/Liunium.Context.Tests.csproj -c Release --no-build
dotnet test tests/Liunium.Harness.Tests/Liunium.Harness.Tests.csproj -c Release --no-build
dotnet test tests/Liunium.Api.Tests/Liunium.Api.Tests.csproj -c Release --no-build
```

### 2. 独立启动（自动加载 10 人专家包）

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

健康检查：

```bash
curl http://127.0.0.1:48731/api/v1/health
# {"name":"tinadec-core","status":"ok","version":"0.1.0","time":"..."}
```

### 3. 打包 NuGet

```bash
dotnet pack Liunium.slnx -c Release --no-build
# 产物目录：artifacts/packages/Liunium.*.0.1.0.nupkg（共 21 个可打包内核包）
```

核心公开入口包：`Liunium.Contracts`、`Liunium.Abstractions`、`Liunium.Runtime`、`Liunium.AspNetCore`。

完整接口表、可复制执行的 curl 演练、外部工具宿主/MCP 接入契约与专家包配置建议见 [docs/integration-guide.md](docs/integration-guide.md)。

---

## 许可证与署名

MIT License，详见 [LICENSE](LICENSE)。源自 `TinadecCore`（`Copyright (c) 2026 Lincube`），完整保留原版 MIT 版权署名。
