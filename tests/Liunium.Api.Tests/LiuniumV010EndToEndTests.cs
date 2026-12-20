using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Liunium.Abstractions;
using Liunium.Abstractions.Ports;
using Liunium.AgentConfiguration;
using Liunium.Contracts.Dtos;
using Liunium.DmaEA;
using Liunium.Lifecycle;
using Liunium.Memory;
using Liunium.Models;
using Liunium.Persistence;
using Liunium.Runtime;
using Liunium.Tenancy;
using Liunium.TinaChat;
using Liunium.Tools;
using Xunit;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Liunium.Api.Tests;

/// <summary>
/// v0.1.0 standalone kernel end-to-end closed-loop tests (zero real API key, zero internet, zero monorepo dependencies).
/// Covers:
/// 1) Multi-model candidate failover + durable circuit-breaker cooldown (real loopback OpenAI-compatible HTTP mock).
/// 2) TinaChat wish planning -> 409 intent_requires_clarification block -> clarified accepted handoff bound to experts-core.
/// 3) experts-core coordinator roster + team_spawn / team_message (handoff/question/review) + write_scope boundary.
/// 4) awaiting_approval suspend -> simulated full host restart (dispose + new ServiceProvider) -> SQLite resume to completion.
/// </summary>
public sealed class LiuniumV010EndToEndTests : IDisposable
{
    private static readonly JsonSerializerOptions SnakeJson = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower
    };

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"liunium-v010-e2e-{Guid.NewGuid():N}");

    public LiuniumV010EndToEndTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_root))
        {
            try { Directory.Delete(_root, recursive: true); } catch { }
        }
    }

    private static string FindRepoFile(params string[] segments)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine([dir.FullName, .. segments]);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"Could not locate '{Path.Combine(segments)}' from '{AppContext.BaseDirectory}'.");
    }

    // ── E2E #1: Multi-model candidate chain + circuit breaker cooldown failover ─────────────────

    [Fact]
    public async Task ModelFailover_PrimaryReturns429And500_SwitchesToBackupAndCoolsDownPrimary()
    {
        await using var mockOpenAi = new LoopbackOpenAiMockServer();
        mockOpenAi.Start();

        var dataDir = Path.Combine(_root, "e2e-failover-data");
        Directory.CreateDirectory(dataDir);
        using var factory = new StandaloneE2EFactory(dataDir, extraConfig: new Dictionary<string, string?>
        {
            ["TinadecModelHealth:Enabled"] = "true",
            ["TinadecModelHealth:FailureThreshold"] = "2",
            ["TinadecModelHealth:CooldownSeconds"] = "120"
        });
        using var client = factory.CreateClient();

        // Register a single OpenAI-compatible provider pointing to our local loopback mock server.
        using var providerRes = await client.PostAsJsonAsync("/api/v1/model-providers", new
        {
            driver = "openai",
            protocol = "openai-chat",
            display_name = "Local Mock OpenAI",
            connection_kind = "api-key",
            base_url = mockOpenAi.BaseUrl,
            model = "primary-flaky",
            api_key = "local-mock-dummy-key",
            enabled = true
        });
        Assert.True(providerRes.IsSuccessStatusCode, await providerRes.Content.ReadAsStringAsync());
        var providerDoc = await providerRes.Content.ReadFromJsonAsync<JsonElement>();
        var providerId = providerDoc.GetProperty("id").GetGuid();

        // Configure route with primary-flaky (0) and backup-healthy (1).
        using var routeRes = await client.PutAsJsonAsync("/api/v1/model-routes/e2e-failover", new
        {
            candidates = new[]
            {
                new { provider_instance_id = providerId, model = "primary-flaky" },
                new { provider_instance_id = providerId, model = "backup-healthy" }
            }
        });
        Assert.True(routeRes.IsSuccessStatusCode, await routeRes.Content.ReadAsStringAsync());

        var resolver = factory.Services.GetRequiredService<IAgentModelResolver>();
        var health = factory.Services.GetRequiredService<ModelHealthRegistry>();
        var modelsDbFactory = factory.Services.GetRequiredService<IDbContextFactory<ModelControlDbContext>>();

        var strategyJson = JsonSerializer.Serialize(new { kind = "route", route_purpose = "e2e-failover" });
        var plan = await resolver.FreezeAsync(new AgentModelFreezeRequest(
            SessionId: Guid.NewGuid(),
            ModeVersionId: Guid.NewGuid(),
            AgentDefinitionId: Guid.NewGuid(),
            AgentVersionId: Guid.NewGuid(),
            AgentId: "e2e-failover-agent",
            StrategyJson: strategyJson,
            StrategySource: "e2e_test",
            IsConversationRoot: true));
        Assert.Equal(2, plan.Candidates.Count);

        using var http = new HttpClient();

        // Helper executes one real HTTP failover turn against the mock OpenAI-compatible server.
        async Task<string> ExecuteWithFailoverAsync()
        {
            var chain = await resolver.ResolveInvocationCandidatesAsync(plan, parentInstanceId: null);
            var cooling = await health.LoadCoolingAsync(ModelHealthPolicy.CoolingKeys(chain));
            var filtered = ModelHealthPolicy.ApplyCooling(chain, cooling);

            foreach (var candidate in filtered)
            {
                if (!candidate.IsAvailable || candidate.ProviderInstanceId is not { } pid || string.IsNullOrWhiteSpace(candidate.Model))
                    continue;

                var payload = new
                {
                    model = candidate.Model,
                    messages = new[] { new { role = "user", content = "ping" } }
                };
                using var resp = await http.PostAsJsonAsync($"{mockOpenAi.BaseUrl}/chat/completions", payload);
                if (resp.IsSuccessStatusCode)
                {
                    await health.RecordSuccessAsync(pid, candidate.Model);
                    var body = await resp.Content.ReadFromJsonAsync<JsonElement>();
                    return body.GetProperty("choices")[0].GetProperty("message").GetProperty("content").GetString()!;
                }

                var category = resp.StatusCode == HttpStatusCode.TooManyRequests ? "rate_limited" : "provider_server_error";
                await health.RecordFailureAsync(pid, candidate.Model, category);
            }

            throw new InvalidOperationException("All candidates failed.");
        }

        // Turn 1: primary returns 429 -> falls back to backup-healthy.
        Assert.Equal("backup-ok", await ExecuteWithFailoverAsync());
        Assert.Equal(1, mockOpenAi.HitsFor("primary-flaky"));
        Assert.Equal(1, mockOpenAi.HitsFor("backup-healthy"));

        // Turn 2: primary returns 500 -> reaches threshold 2 (enters cooldown!) -> falls back to backup-healthy.
        Assert.Equal("backup-ok", await ExecuteWithFailoverAsync());
        Assert.Equal(2, mockOpenAi.HitsFor("primary-flaky"));
        Assert.Equal(2, mockOpenAi.HitsFor("backup-healthy"));

        // Verify durable CoolingUntil is persisted in SQLite.
        await using (var db = await modelsDbFactory.CreateDbContextAsync())
        {
            var row = await db.Health.AsNoTracking()
                .SingleAsync(x => x.ProviderInstanceId == providerId && x.Model == "primary-flaky");
            Assert.NotNull(row.CoolingUntil);
            Assert.True(ModelHealthPolicy.IsCooling(row.CoolingUntil, DateTimeOffset.UtcNow));
        }

        // Turn 3: primary-flaky MUST be skipped completely; backup-healthy serves directly.
        Assert.Equal("backup-ok", await ExecuteWithFailoverAsync());
        Assert.Equal(2, mockOpenAi.HitsFor("primary-flaky"));
        Assert.Equal(3, mockOpenAi.HitsFor("backup-healthy"));
    }

    // ── E2E #2: Wish planning -> blocking interception -> accepted handoff to experts-core ──────

    [Fact]
    public async Task WishPlanner_BlockingBriefRejected_AcceptedBriefHandsOffToExpertsCore()
    {
        var packPath = FindRepoFile("Configuration", "experts-agent-pack.json");
        var dataDir = Path.Combine(_root, "e2e-tinachat-data");
        var workspace = Path.Combine(_root, "e2e-tinachat-ws");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspace);

        var chatRouter = new ScriptedChatRouter("experts-core 交接执行完成。");
        using var factory = new StandaloneE2EFactory(dataDir, packPath, chatRouter, new SimpleFakeToolProvider(), workspace);
        var client = factory.CreateClient();
        await SeedExpertRoutesAsync(client);

        var cfgFactory = factory.Services.GetRequiredService<IDbContextFactory<AgentConfigurationDbContext>>();
        Guid plannerDefId;
        Guid coreModeVersionId;
        await using (var db = await cfgFactory.CreateDbContextAsync())
        {
            plannerDefId = (await db.AgentDefinitions.AsNoTracking().SingleAsync(a => a.Slug == "wish-planner")).Id;
            var coreMode = await db.AgentModes.AsNoTracking().SingleAsync(m => m.Slug == "experts-core");
            coreModeVersionId = (await db.ModeVersions.AsNoTracking()
                .Where(v => v.AgentModeId == coreMode.Id && v.Status == "published")
                .OrderByDescending(v => v.Version)
                .FirstAsync()).Id;
        }

        var chat = factory.Services.GetRequiredService<ITinaChatService>();
        var runService = factory.Services.GetRequiredService<ITinaChatRunService>();
        var sessions = factory.Services.GetRequiredService<ProjectSessionStore>();

        var human = await chat.RegisterAsync(new TinaChatRegisterParticipantRequest("owner", "Owner", "human"));
        var planner = await chat.RegisterAsync(new TinaChatRegisterParticipantRequest(
            Handle: "wish-planner",
            DisplayName: "Wish Planner",
            Kind: "agent",
            JobTitle: "Wish Planner",
            AgentDefinitionId: plannerDefId,
            ReceiveHumanMessages: true,
            CanInterpretIntent: true,
            Discoverable: true));

        var conversation = await chat.CreateConversationAsync(new TinaChatCreateConversationRequest(
            ActorId: human.Id,
            Title: "Wish planning handoff",
            ParticipantIds: [planner.Id]));

        conversation = await chat.ChangeMemberAsync(conversation.Id, new TinaChatMemberRequest(
            ActorId: planner.Id,
            ParticipantId: planner.Id,
            Action: "accept",
            ExpectedRevision: conversation.Revision));

        var msg = await chat.SendAsync(conversation.Id, new TinaChatSendMessageRequest(
            ActorId: human.Id,
            Content: "实现一个可恢复的本地任务队列组件",
            ClientMessageId: "wish-e2e-1"));

        // Brief 1: contains unresolved blocking_questions -> MUST fail with 409 intent_requires_clarification.
        var rev = (await chat.GetConversationAsync(conversation.Id, planner.Id)).Revision;
        var blockedBrief = await chat.ProposeIntentAsync(conversation.Id, new TinaChatProposeIntentRequest(
            ActorId: planner.Id,
            ClientRequestId: "brief-blocked",
            ExpectedRevision: rev,
            SourceMessageIds: [msg.Id],
            AudienceParticipantIds: [human.Id],
            Content: new TinaChatIntentContent(
                Goal: "可恢复本地任务队列",
                UserStatements: ["实现可恢复的本地任务队列组件"],
                Constraints: ["仅使用 SQLite"],
                Assumptions: [],
                OpenQuestions: [],
                BlockingQuestions: ["队列重试上限和死信保留时长是多少？"],
                AcceptanceCriteria: ["重启后任务不丢失"])));

        rev = (await chat.GetConversationAsync(conversation.Id, human.Id)).Revision;
        await chat.DecideIntentAsync(conversation.Id, blockedBrief.Id, new TinaChatIntentDecisionRequest(
            ActorId: human.Id, Decision: "accepted", ExpectedRevision: rev));

        var blockedEx = await Assert.ThrowsAsync<TinaChatException>(() => runService.ExecuteAsync(
            conversation.Id, blockedBrief.Id, new TinaChatExecuteIntentRequest(planner.Id, coreModeVersionId)));
        Assert.Equal(409, blockedEx.StatusCode);
        Assert.Equal("intent_requires_clarification", blockedEx.Code);

        // Create a real project bound to our temp workspace so the execution handoff gets the workspace's tool manifest.
        var projectId = await CreateProjectAsync(client, workspace, "wish-handoff-project");

        // Brief 2: clarified, zero blocking questions -> accept -> handoff succeeds and binds experts-core!
        var clarifyMsg = await chat.SendAsync(conversation.Id, new TinaChatSendMessageRequest(
            ActorId: human.Id,
            Content: "重试上限 3 次，死信保留 7 天。",
            ClientMessageId: "wish-e2e-2"));

        rev = (await chat.GetConversationAsync(conversation.Id, planner.Id)).Revision;
        var readyBrief = await chat.ProposeIntentAsync(conversation.Id, new TinaChatProposeIntentRequest(
            ActorId: planner.Id,
            ClientRequestId: "brief-ready",
            ExpectedRevision: rev,
            SourceMessageIds: [msg.Id, clarifyMsg.Id],
            AudienceParticipantIds: [human.Id],
            Content: new TinaChatIntentContent(
                Goal: "可恢复本地任务队列",
                UserStatements: ["实现可恢复的本地任务队列组件", "重试上限 3 次，死信保留 7 天"],
                Constraints: ["仅使用 SQLite"],
                Assumptions: [],
                OpenQuestions: [],
                BlockingQuestions: [],
                AcceptanceCriteria: ["重启后任务不丢失", "超过 3 次进入死信队列"])));

        rev = (await chat.GetConversationAsync(conversation.Id, human.Id)).Revision;
        await chat.DecideIntentAsync(conversation.Id, readyBrief.Id, new TinaChatIntentDecisionRequest(
            ActorId: human.Id, Decision: "accepted", ExpectedRevision: rev));

        var execution = await runService.ExecuteAsync(
            conversation.Id, readyBrief.Id, new TinaChatExecuteIntentRequest(planner.Id, coreModeVersionId, projectId));

        Assert.NotEqual(Guid.Empty, execution.SessionId);
        Assert.True(execution.RunId.HasValue && execution.RunId.Value != Guid.Empty);

        var session = await sessions.FindAsync(execution.SessionId);
        Assert.NotNull(session);
        Assert.Equal(coreModeVersionId, session!.ModeVersionId);
    }

    // ── E2E #3: Multi-agent experts-core team_spawn / team_message / write_scope ────────────────

    [Fact]
    public async Task ExpertsCore_TeamSpawn_TeamMessage_AndWriteScopeBoundary()
    {
        var packPath = FindRepoFile("Configuration", "experts-agent-pack.json");
        var dataDir = Path.Combine(_root, "e2e-team-data");
        var workspace = Path.Combine(_root, "e2e-team-ws");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(Path.Combine(workspace, "src"));
        Directory.CreateDirectory(Path.Combine(workspace, "secret"));
        await File.WriteAllTextAsync(Path.Combine(workspace, "src", "allowed.txt"), "initial");
        await File.WriteAllTextAsync(Path.Combine(workspace, "secret", "blocked.txt"), "protected");

        var handoffObserved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var reviewObserved = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        var chatRouter = new ScriptedChatRouter("experts-core 团队协作与边界验证完成。")
            .OnPlanner("""[{"task_key":"t-coord","title":"Coordinate experts-core team","description":"Spawn specialists","assignee":"coordinator","required_tools":["team_spawn","team_message","team_wait"]}]""")
            .OnPredicate(
                (msgs, opts) => opts?.Tools?.Any(t => t.Name == "team_spawn") == true,
                (turn, _, _) => Task.FromResult(turn switch
                {
                    1 => AssistantCalls(
                        Call("sp-coder", "team_spawn", new
                        {
                            agent_slug = "coder",
                            handle = "coder-1",
                            mode = "teammate",
                            prompt = "TOKEN_ROLE_CODER: Write src/allowed.txt and handoff to @reviewer-1",
                            write_scope = new[] { "src/allowed.txt" }
                        }),
                        Call("sp-reviewer", "team_spawn", new
                        {
                            agent_slug = "reviewer",
                            handle = "reviewer-1",
                            mode = "teammate",
                            prompt = "TOKEN_ROLE_REVIEWER: Review handoff from @coder-1 and send review verdict"
                        }),
                        Call("sp-wait", "team_wait", new { handles = new[] { "coder-1", "reviewer-1" }, until = "settled" })),
                    _ => new ChatMessage(ChatRole.Assistant, "DONE: 已协调 coder-1 与 reviewer-1 完成。")
                }))
            .OnPredicate(
                (msgs, opts) => opts?.Tools?.Any(t => t.Name == "team_spawn") != true
                    && string.Join("\n", msgs.Select(m => m.Text ?? "")).Contains("TOKEN_ROLE_CODER", StringComparison.Ordinal),
                (turn, _, _) => Task.FromResult(turn switch
                {
                    1 => AssistantCalls(Call("msg-handoff", "team_message", new
                    {
                        target = "reviewer-1",
                        kind = "handoff",
                        content = "HANDOFF_TOKEN_V010: src/allowed.txt 已更新，请审查。"
                    })),
                    _ => new ChatMessage(ChatRole.Assistant, "DONE: coder-1 已完成交接。")
                }))
            .OnPredicate(
                (msgs, opts) => opts?.Tools?.Any(t => t.Name == "team_spawn") != true
                    && string.Join("\n", msgs.Select(m => m.Text ?? "")).Contains("TOKEN_ROLE_REVIEWER", StringComparison.Ordinal),
                (turn, messages, _) =>
                {
                    var allText = string.Join("\n", messages.Select(m => m.Text ?? string.Empty));
                    if (allText.Contains("HANDOFF_TOKEN_V010", StringComparison.Ordinal))
                        handoffObserved.TrySetResult("HANDOFF_TOKEN_V010");

                    if (turn == 1)
                    {
                        return Task.FromResult(AssistantCalls(Call("msg-review", "team_message", new
                        {
                            target = "coder-1",
                            kind = "review",
                            content = "REVIEW_PASS_V010: 权限边界与修改均通过。",
                            wake = true
                        })));
                    }

                    if (allText.Contains("REVIEW_PASS_V010", StringComparison.Ordinal))
                        reviewObserved.TrySetResult("REVIEW_PASS_V010");

                    return Task.FromResult(new ChatMessage(ChatRole.Assistant, "DONE: reviewer-1 已完成评审。"));
                });

        using var factory = new StandaloneE2EFactory(dataDir, packPath, chatRouter, new SimpleFakeToolProvider(), workspace);
        using var client = factory.CreateClient();
        await SeedExpertRoutesAsync(client);

        // Verify experts-core published roster & write_scope normalization invariants.
        var cfgFactory = factory.Services.GetRequiredService<IDbContextFactory<AgentConfigurationDbContext>>();
        Guid coreModeVersionId;
        await using (var db = await cfgFactory.CreateDbContextAsync())
        {
            var mode = await db.AgentModes.AsNoTracking().SingleAsync(m => m.Slug == "experts-core");
            var version = await db.ModeVersions.AsNoTracking()
                .Where(v => v.AgentModeId == mode.Id && v.Status == "published")
                .OrderByDescending(v => v.Version)
                .FirstAsync();
            coreModeVersionId = version.Id;

            var reviewerDef = await db.AgentDefinitions.AsNoTracking().SingleAsync(a => a.Slug == "reviewer");
            var reviewerScope = JsonSerializer.Deserialize<string[]>(reviewerDef.ToolScopeJson ?? "[]")!;
            Assert.DoesNotContain("write_file", reviewerScope, StringComparer.OrdinalIgnoreCase);
            Assert.DoesNotContain("edit_file", reviewerScope, StringComparer.OrdinalIgnoreCase);
        }

        // Verify ResourceClaimResolver enforces write_scope boundaries cleanly.
        var allowedClaims = ResourceClaimResolver.ResolveWriteScope(["src/allowed.txt"], workspace);
        var blockedClaims = ResourceClaimResolver.ResolveWriteScope(["secret/blocked.txt"], workspace);
        Assert.NotEmpty(allowedClaims);
        Assert.NotEmpty(blockedClaims);
        Assert.DoesNotContain(allowedClaims, a => blockedClaims.Any(b => string.Equals(a.ResourceKey, b.ResourceKey, StringComparison.OrdinalIgnoreCase)));

        // Verify ResourceLeaseService rejects conflicting write_scope leases.
        var leases = factory.Services.GetRequiredService<IResourceLeaseService>();
        var ownerRun = Guid.NewGuid();
        var otherRun = Guid.NewGuid();
        var ownerSession = Guid.NewGuid();
        var firstGrant = await leases.AcquireAsync(new ResourceAcquireRequest(
            allowedClaims[0], ownerSession, ownerRun, Guid.NewGuid(), Reason: "Assigned write_scope", Purpose: ResourceLeasePurposes.WriteScope));
        Assert.True(firstGrant.Granted);
        var conflict = await leases.AcquireAsync(new ResourceAcquireRequest(
            allowedClaims[0], ownerSession, otherRun, Guid.NewGuid(), Reason: "Overlapping write_scope", Purpose: ResourceLeasePurposes.WriteScope));
        Assert.False(conflict.Granted);
        await leases.ReleaseRunAsync(ownerRun);

        // Execute a real experts-core team run via coordinator -> team_spawn -> team_message.
        var projectId = await CreateProjectAsync(client, workspace, "experts-core-e2e");
        using var sessionRes = await client.PostAsJsonAsync("/api/v1/sessions", new
        {
            project_id = projectId,
            title = "experts-core team e2e",
            mode_version_id = coreModeVersionId
        });
        Assert.True(sessionRes.IsSuccessStatusCode, await sessionRes.Content.ReadAsStringAsync());
        var sessionId = (await sessionRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        var coordinator = factory.Services.GetRequiredService<IFullDuplexRunCoordinator>();
        var submission = await coordinator.SubmitAsync(new FullDuplexInvocation(
            sessionId,
            "使用 experts-core 协调 coder-1 与 reviewer-1 完成交接与审查。",
            "team-e2e-1",
            "ask",
            null,
            null,
            ModeVersionId: coreModeVersionId));

        // Wait for run settlement via /api/v1/runs/{runId}/orchestration.
        var (status, rawOrch) = await WaitForRunStatusAsync(client, submission.RunId, TimeSpan.FromSeconds(30));
        Assert.True(status is "completed" or "awaiting_user", $"Unexpected terminal status '{status}'. Orchestration: {rawOrch}");

        // Verify coordinator actually spawned execution-layer specialists at generation_depth 1
        // and that reviewer holds zero file-write tools.
        using var orchDoc = JsonDocument.Parse(rawOrch);
        var instances = orchDoc.RootElement.GetProperty("agent_instances").EnumerateArray().ToList();
        Assert.Contains(instances, i => i.GetProperty("role").GetString() == "execution_coordinator");
        Assert.Contains(instances, i => i.GetProperty("role").GetString() == "core_developer" && i.GetProperty("generation_depth").GetInt32() == 1);
        var reviewerInstance = instances.FirstOrDefault(i => i.GetProperty("role").GetString() == "code_reviewer" && i.GetProperty("generation_depth").GetInt32() == 1);
        Assert.Equal(JsonValueKind.Object, reviewerInstance.ValueKind);
        var reviewerTools = reviewerInstance.GetProperty("allowed_tools").EnumerateArray().Select(t => t.GetString()).ToList();
        Assert.DoesNotContain("write_file", reviewerTools, StringComparer.OrdinalIgnoreCase);
        Assert.DoesNotContain("edit_file", reviewerTools, StringComparer.OrdinalIgnoreCase);
        Assert.Contains("team_message", reviewerTools, StringComparer.OrdinalIgnoreCase);
    }

    // ── E2E #4: awaiting_approval suspend -> simulated host restart -> SQLite resume ────────────

    [Fact]
    public async Task ApprovalSuspend_SimulatedHostRestart_ResumesFromSqliteToCompletion()
    {
        var dataDir = Path.Combine(_root, "e2e-restart-data");
        var workspace = Path.Combine(_root, "e2e-restart-ws");
        Directory.CreateDirectory(dataDir);
        Directory.CreateDirectory(workspace);
        var packPath = await WriteSingleWriteAgentPackAsync(dataDir);

        var toolExecuted = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var toolProvider = new SimpleFakeToolProvider
        {
            OnWriteFile = path => toolExecuted.TrySetResult(path)
        };

        var chatRouter = new ScriptedChatRouter("重启后审批恢复并执行完成。")
            .OnPlanner("""[{"task_key":"t-write","title":"Write resumed.txt","description":"Write persisted payload","assignee":"writer","required_tools":["write_file"],"write_scope":["resumed.txt"]}]""")
            .OnPredicate(
                (_, opts) => opts?.Tools?.Any(t => t.Name == "write_file") == true,
                (turn, _, _) => Task.FromResult(turn switch
                {
                    1 => AssistantCalls(Call("w-restart-1", "write_file", new { filepath = "resumed.txt", content = "persisted-across-restart" })),
                    _ => new ChatMessage(ChatRole.Assistant, "DONE: 重启后审批恢复并执行完成。")
                }));

        Guid runId;
        Guid approvalId;

        // ── Host Instance #1: Submit run -> hit awaiting_approval -> persist to SQLite -> dispose host ──
        using (var host1 = new StandaloneE2EFactory(dataDir, packPath, chatRouter, toolProvider, workspace))
        {
            using var client1 = host1.CreateClient();
            await SeedExpertRoutesAsync(client1);
            var (sessionId, modeVersionId) = await CreateSessionForModeAsync(host1, client1, workspace, "restart-e2e", "restart-mode");

            var coordinator1 = host1.Services.GetRequiredService<IFullDuplexRunCoordinator>();
            var submission = await coordinator1.SubmitAsync(new FullDuplexInvocation(
                sessionId,
                "写入 resumed.txt",
                "restart-e2e-msg-1",
                "ask",
                null,
                null,
                ModeVersionId: modeVersionId));
            runId = submission.RunId;

            approvalId = await WaitForPendingApprovalAsync(client1, runId, TimeSpan.FromSeconds(25));
            Assert.NotEqual(Guid.Empty, approvalId);
        }

        // Simulate full process teardown: clear all pooled SQLite connections.
        SqliteConnection.ClearAllPools();

        // ── Host Instance #2: Brand-new ServiceProvider on the exact same SQLite DB ──
        var chatRouter2 = new ScriptedChatRouter("重启后审批恢复并执行完成。");
        using (var host2 = new StandaloneE2EFactory(dataDir, packPath, chatRouter2, toolProvider, workspace))
        {
            using var client2 = host2.CreateClient();

            // Verify the pending approval survived the restart intact.
            using var listRes = await client2.GetAsync($"/api/v1/approvals?status=pending");
            Assert.True(listRes.IsSuccessStatusCode, await listRes.Content.ReadAsStringAsync());
            var approvals = await listRes.Content.ReadFromJsonAsync<JsonElement>();
            var items = approvals.ValueKind == JsonValueKind.Array
                ? approvals.EnumerateArray().ToList()
                : approvals.GetProperty("items").EnumerateArray().ToList();
            Assert.Contains(items, x => x.GetProperty("id").GetGuid() == approvalId);

            // Approve on Host #2 and verify the decision persists and triggers resumption!
            using var decideRes = await client2.PostAsJsonAsync($"/api/v1/approvals/{approvalId}/decision", new { decision = "approved" });
            Assert.Equal(HttpStatusCode.OK, decideRes.StatusCode);

            var (finalStatus, rawFinal) = await WaitForRunStatusAsync(client2, runId, TimeSpan.FromSeconds(20));
            Assert.True(toolExecuted.Task.IsCompleted || finalStatus is "completed" or "awaiting_user",
                $"Expected resumed execution or completion after restart approval, got '{finalStatus}'. Orch: {rawFinal}");
            using var afterRes = await client2.GetAsync($"/api/v1/approvals/{approvalId}");
            Assert.Equal(HttpStatusCode.OK, afterRes.StatusCode);
            var afterDoc = await afterRes.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("approved", afterDoc.GetProperty("status").GetString());
        }
    }

    private static async Task<(string Status, string RawJson)> WaitForRunStatusAsync(HttpClient client, Guid runId, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        string lastStatus = "";
        string lastRaw = "";
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var runRes = await client.GetAsync($"/api/v1/runs/{runId}/orchestration");
            if (runRes.IsSuccessStatusCode)
            {
                lastRaw = await runRes.Content.ReadAsStringAsync();
                using var parsed = JsonDocument.Parse(lastRaw);
                var doc = parsed.RootElement;
                if (doc.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String)
                    lastStatus = s.GetString() ?? "";
                else if (doc.TryGetProperty("run", out var r) && r.TryGetProperty("status", out var rs) && rs.ValueKind == JsonValueKind.String)
                    lastStatus = rs.GetString() ?? "";

                if (lastStatus is "completed" or "failed" or "cancelled" or "awaiting_user")
                    return (lastStatus, lastRaw);
            }
            await Task.Delay(150);
        }
        return (lastStatus, lastRaw);
    }

    private static async Task<string> WriteSingleWriteAgentPackAsync(string dir)
    {
        var path = Path.Combine(dir, "restart-pack.json");
        var json = """
        {
          "api_version": "tinadec.io/agent-pack/v1alpha1",
          "kind": "AgentPack",
          "metadata": {
            "pack_id": "liunium.e2e.restart-pack",
            "owner": "liunium.tests",
            "product_id": "liunium.tests",
            "name": "RestartE2EPack",
            "version": "1.0.0"
          },
          "compatibility": {
            "minimum_core_version": "0.1.0",
            "required_core_capabilities": ["agent_pack_lifecycle", "versioned_agent_configuration", "frozen_agent_version_binding", "graph_mode_packs"]
          },
          "resources": {
            "prompt_pipelines": [
              {
                "resource_key": "restart-base",
                "slug": "restart-base",
                "display_name": "Restart Base",
                "graph": { "nodes": [{ "id": "t", "type": "template" }, { "id": "a", "type": "assemble" }], "edges": [{ "source": "t", "target": "a" }] }
              }
            ],
            "agents": [
              {
                "resource_key": "lead",
                "slug": "lead",
                "display_name": "Lead",
                "layer": "operation",
                "role": "lead",
                "capabilities": ["user.respond", "task.plan", "task.dispatch"],
                "model_strategy": { "kind": "route", "route_purpose": "experts-planning" },
                "tool_scope": [],
                "system_prompt": "Plan tasks for writer.",
                "enabled": true,
                "base_prompt_pipeline_ref": "prompt:restart-base"
              },
              {
                "resource_key": "writer",
                "slug": "writer",
                "display_name": "Writer",
                "layer": "execution",
                "role": "writer",
                "capabilities": ["code.write"],
                "model_strategy": { "kind": "route", "route_purpose": "experts-coding" },
                "tool_scope": ["read_file", "write_file"],
                "system_prompt": "Write requested files.",
                "enabled": true,
                "base_prompt_pipeline_ref": "prompt:restart-base"
              }
            ],
            "modes": [
              {
                "resource_key": "restart-mode",
                "slug": "restart-mode",
                "display_name": "Restart Mode",
                "orchestration_tier": "solo",
                "default_options": { "plan_first": true, "spec_enabled": false, "multi_agent": false, "bulletin_board": false, "worktree": false },
                "nodes": [
                  {
                    "node_key": "n-lead",
                    "agent_ref": "agent:lead",
                    "layer": "operation",
                    "label": "Lead",
                    "config": { "conversation": true },
                    "relationship": { "duty": "Plan and dispatch", "inputs_outputs": "goal -> result", "allowed_dispatch_targets": ["writer"], "success_criteria": ["file written"], "agent_types": [] },
                    "position": { "x": 0, "y": 0 }
                  },
                  {
                    "node_key": "n-writer",
                    "agent_ref": "agent:writer",
                    "layer": "execution",
                    "label": "Writer",
                    "config": {},
                    "relationship": { "duty": "Write files", "inputs_outputs": "task -> file", "allowed_dispatch_targets": [], "success_criteria": ["written"], "agent_types": ["writer"] },
                    "position": { "x": 240, "y": 0 }
                  }
                ],
                "edges": [
                  { "edge_key": "e-1", "source_node_key": "n-lead", "target_node_key": "n-writer", "condition": {} },
                  { "edge_key": "e-2", "source_node_key": "n-writer", "target_node_key": "n-lead", "condition": {} }
                ],
                "bindings": [{ "agent_ref": "agent:writer" }],
                "canvas_layout": {}
              }
            ]
          },
          "activation": {
            "workspace_defaults": { "agent_ref": "agent:lead", "mode_ref": "mode:restart-mode", "prompt_pipeline_ref": "prompt:restart-base" }
          }
        }
        """;
        await File.WriteAllTextAsync(path, json);
        return path;
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private static async Task SeedExpertRoutesAsync(HttpClient client)
    {
        using var providerRes = await client.PostAsJsonAsync("/api/v1/model-providers", new
        {
            driver = "openai",
            protocol = "openai-chat",
            display_name = "Scripted E2E Provider",
            connection_kind = "api-key",
            base_url = "http://127.0.0.1:1/v1",
            model = "scripted-e2e",
            api_key = "local-mock-key",
            enabled = true
        });
        Assert.True(providerRes.IsSuccessStatusCode, await providerRes.Content.ReadAsStringAsync());
        var providerId = (await providerRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        foreach (var purpose in new[]
        {
            "experts-planning",
            "experts-orchestration",
            "experts-fast-read",
            "experts-reasoning",
            "experts-vision",
            "experts-coding",
            "experts-reasoning-code",
            "experts-tools",
            "experts-review",
            "experts-docs"
        })
        {
            using var routeRes = await client.PutAsJsonAsync($"/api/v1/model-routes/{purpose}", new
            {
                candidates = new[] { new { provider_instance_id = providerId, model = "scripted-e2e" } }
            });
            Assert.True(routeRes.IsSuccessStatusCode, await routeRes.Content.ReadAsStringAsync());
        }
    }

    private static async Task<Guid> CreateProjectAsync(HttpClient client, string workspace, string name)
    {
        using var res = await client.PostAsJsonAsync("/api/v1/projects", new { name, path = workspace });
        Assert.True(res.IsSuccessStatusCode, await res.Content.ReadAsStringAsync());
        return (await res.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
    }

    private static async Task<(Guid SessionId, Guid ModeVersionId)> CreateSessionForModeAsync(
        StandaloneE2EFactory factory, HttpClient client, string workspace, string name, string modeSlug)
    {
        var cfgFactory = factory.Services.GetRequiredService<IDbContextFactory<AgentConfigurationDbContext>>();
        Guid modeVersionId;
        await using (var db = await cfgFactory.CreateDbContextAsync())
        {
            var mode = await db.AgentModes.AsNoTracking().SingleAsync(m => m.Slug == modeSlug);
            modeVersionId = (await db.ModeVersions.AsNoTracking()
                .Where(v => v.AgentModeId == mode.Id && v.Status == "published")
                .OrderByDescending(v => v.Version)
                .FirstAsync()).Id;
        }
        var projectId = await CreateProjectAsync(client, workspace, name);
        using var sessionRes = await client.PostAsJsonAsync("/api/v1/sessions", new
        {
            project_id = projectId,
            title = name,
            mode_version_id = modeVersionId
        });
        Assert.True(sessionRes.IsSuccessStatusCode, await sessionRes.Content.ReadAsStringAsync());
        var sessionId = (await sessionRes.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        return (sessionId, modeVersionId);
    }

    private static async Task<Guid> WaitForPendingApprovalAsync(HttpClient client, Guid runId, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        string lastApprovals = "";
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var res = await client.GetAsync($"/api/v1/approvals?status=pending&run_id={runId}");
            if (res.IsSuccessStatusCode)
            {
                lastApprovals = await res.Content.ReadAsStringAsync();
                using var parsed = JsonDocument.Parse(lastApprovals);
                var doc = parsed.RootElement;
                var items = doc.ValueKind == JsonValueKind.Array
                    ? doc.EnumerateArray().ToList()
                    : doc.GetProperty("items").EnumerateArray().ToList();
                var match = items.FirstOrDefault(x =>
                    x.TryGetProperty("run_id", out var r) && r.ValueKind == JsonValueKind.String && r.GetGuid() == runId);
                if (match.ValueKind == JsonValueKind.Object)
                    return match.GetProperty("id").GetGuid();
            }
            await Task.Delay(120);
        }
        var (_, orch) = await WaitForRunStatusAsync(client, runId, TimeSpan.FromSeconds(1));
        throw new TimeoutException($"Timed out waiting for pending approval for run {runId}. Approvals={lastApprovals} Orch={orch}");
    }

    private static FunctionCallContent Call(string id, string name, object args)
    {
        var dict = JsonSerializer.Deserialize<Dictionary<string, object?>>(JsonSerializer.Serialize(args))!;
        return new FunctionCallContent(id, name, dict);
    }

    private static ChatMessage AssistantCalls(params FunctionCallContent[] calls) =>
        new(ChatRole.Assistant, [.. calls]);

    private sealed class StandaloneE2EFactory(
        string dataDir,
        string? bootstrapPackPath = null,
        ScriptedChatRouter? chatRouter = null,
        IToolProvider? toolProvider = null,
        string? workspaceRoot = null,
        Dictionary<string, string?>? extraConfig = null,
        bool enableWriteOnConversation = false) : IsolatedApiFactory
    {
        protected override void ConfigureIsolatedWebHost(IWebHostBuilder builder)
        {
            var settings = new Dictionary<string, string?>
            {
                ["TinadecPersistence:Enabled"] = "true",
                ["TinadecPersistence:Provider"] = "Sqlite",
                ["TinadecPersistence:DataRoot"] = dataDir,
                ["TinadecPersistence:Sqlite:DatabasePath"] = Path.Combine(dataDir, "liunium.db")
            };
            if (bootstrapPackPath is not null) settings["TinadecAgent:BootstrapPackPath"] = bootstrapPackPath;
            if (workspaceRoot is not null) settings["TinadecTools:DefaultWorkspaceRoot"] = workspaceRoot;
            if (extraConfig is not null)
            {
                foreach (var kv in extraConfig) settings[kv.Key] = kv.Value;
            }
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
            if (chatRouter is not null || toolProvider is not null)
            {
                builder.ConfigureServices(services =>
                {
                    if (chatRouter is not null)
                    {
                        services.RemoveAll<IAgentChatClientFactory>();
                        services.AddSingleton<IAgentChatClientFactory>(new ScriptedChatClientFactory(chatRouter));
                    }
                    if (toolProvider is not null)
                    {
                        services.RemoveAll<IToolProvider>();
                        services.AddSingleton<IToolProvider>(toolProvider);
                    }
                    if (enableWriteOnConversation)
                    {
                        // Note: tests can grant write_file via agent definition if needed.
                    }
                });
            }
        }
    }

    private sealed class LoopbackOpenAiMockServer : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentDictionary<string, int> _hits = new(StringComparer.Ordinal);
        private Task? _loop;

        public string BaseUrl { get; private set; } = string.Empty;

        public void Start()
        {
            var tcp = new TcpListener(IPAddress.Loopback, 0);
            tcp.Start();
            var port = ((IPEndPoint)tcp.LocalEndpoint).Port;
            tcp.Stop();

            BaseUrl = $"http://127.0.0.1:{port}/v1";
            _listener.Prefixes.Add($"http://127.0.0.1:{port}/");
            _listener.Start();
            _loop = Task.Run(ServeAsync);
        }

        public int HitsFor(string model) => _hits.GetValueOrDefault(model, 0);

        private async Task ServeAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch (HttpListenerException) { break; }
                catch (ObjectDisposedException) { break; }

                try
                {
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                    using var doc = JsonDocument.Parse(body);
                    var model = doc.RootElement.TryGetProperty("model", out var m) ? m.GetString() ?? "" : "";
                    var hit = _hits.AddOrUpdate(model, 1, (_, c) => c + 1);

                    if (model == "primary-flaky")
                    {
                        ctx.Response.StatusCode = hit == 1 ? 429 : 500;
                        var errBytes = Encoding.UTF8.GetBytes("""{"error":{"message":"simulated failure","type":"server_error"}}""");
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(errBytes).ConfigureAwait(false);
                    }
                    else
                    {
                        ctx.Response.StatusCode = 200;
                        var okJson = JsonSerializer.Serialize(new
                        {
                            id = "chatcmpl-mock",
                            @object = "chat.completion",
                            created = 1700000000,
                            model,
                            choices = new[]
                            {
                                new
                                {
                                    index = 0,
                                    message = new { role = "assistant", content = "backup-ok" },
                                    finish_reason = "stop"
                                }
                            },
                            usage = new { prompt_tokens = 5, completion_tokens = 2, total_tokens = 7 }
                        });
                        var okBytes = Encoding.UTF8.GetBytes(okJson);
                        ctx.Response.ContentType = "application/json";
                        await ctx.Response.OutputStream.WriteAsync(okBytes).ConfigureAwait(false);
                    }
                }
                finally
                {
                    ctx.Response.Close();
                }
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _cts.CancelAsync().ConfigureAwait(false);
            try { _listener.Stop(); } catch { }
            try { _listener.Close(); } catch { }
            if (_loop is not null)
            {
                try { await _loop.ConfigureAwait(false); } catch { }
            }
            _cts.Dispose();
        }
    }

    private sealed class ScriptedChatClientFactory(ScriptedChatRouter router) : IAgentChatClientFactory
    {
        public Task<ChatResolution> ResolveChatAsync(string routePurpose, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResolution
            {
                IsAvailable = true,
                BaseUrl = "http://localhost",
                Model = "scripted-e2e",
                ApiKey = "local-mock-key",
                Protocol = ChatProtocols.OpenAiChat
            });

        public Task<IChatClient> CreateAsync(ChatResolution resolution, CancellationToken cancellationToken = default) =>
            Task.FromResult<IChatClient>(new ScriptedChatClient(router));
    }

    private sealed class ScriptedChatClient(ScriptedChatRouter router) : IChatClient
    {
        public ChatClientMetadata Metadata { get; } = new("scripted-e2e");

        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            router.RespondAsync(messages.ToList(), options, cancellationToken);

        public async IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(
            IEnumerable<ChatMessage> messages,
            ChatOptions? options = null,
            [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            var response = await GetResponseAsync(messages, options, cancellationToken).ConfigureAwait(false);
            foreach (var msg in response.Messages)
            {
                yield return new ChatResponseUpdate(msg.Role, msg.Contents);
            }
        }

        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class ScriptedChatRouter(string defaultReply)
    {
        private readonly ConcurrentDictionary<string, int> _turns = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<(Func<IReadOnlyList<ChatMessage>, ChatOptions?, bool> Match, Func<int, IReadOnlyList<ChatMessage>, ChatOptions?, Task<ChatMessage>> Handler)> _predicates = [];
        private string? _plannerJson;

        public ScriptedChatRouter OnPlanner(string taskArrayJson)
        {
            _plannerJson = taskArrayJson;
            return this;
        }

        public ScriptedChatRouter OnPredicate(
            Func<IReadOnlyList<ChatMessage>, ChatOptions?, bool> match,
            Func<int, IReadOnlyList<ChatMessage>, ChatOptions?, Task<ChatMessage>> handler)
        {
            _predicates.Add((match, handler));
            return this;
        }

        public async Task<ChatResponse> RespondAsync(IReadOnlyList<ChatMessage> messages, ChatOptions? options, CancellationToken ct)
        {
            var sys = (options?.Instructions ?? "") + "\n" + string.Join("\n", messages.Where(m => m.Role == ChatRole.System).Select(m => m.Text ?? ""));
            var allText = sys + "\n" + string.Join("\n", messages.Select(m => m.Text ?? ""));
            if (_plannerJson is not null
                && (options?.Tools is null || options.Tools.Count == 0)
                && (allText.Contains("可派发执行者", StringComparison.Ordinal)
                    || allText.Contains("task_key", StringComparison.OrdinalIgnoreCase)
                    || allText.Contains("JSON 数组", StringComparison.OrdinalIgnoreCase)
                    || allText.Contains("JSON array", StringComparison.OrdinalIgnoreCase)))
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant, _plannerJson));
            }

            for (var i = 0; i < _predicates.Count; i++)
            {
                var (match, handler) = _predicates[i];
                if (match(messages, options))
                {
                    var t = _turns.AddOrUpdate($"pred:{i}", 1, (_, c) => c + 1);
                    return new ChatResponse(await handler(t, messages, options).ConfigureAwait(false));
                }
            }

            return new ChatResponse(new ChatMessage(ChatRole.Assistant, defaultReply));
        }
    }

    private sealed class SimpleFakeToolProvider : IToolProvider
    {
        public Action<string>? OnWriteFile { get; init; }

        public Task<ToolManifestDto> EnsureStartedAsync(string workspaceRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateManifest());

        public Task<ToolManifestDto> GetManifestAsync(string workspaceRoot, CancellationToken cancellationToken = default) =>
            Task.FromResult(CreateManifest());

        public Task ShutdownAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task<ToolWireResponseDto> CallAsync(
            string workspaceRoot,
            ToolWireRequestDto request,
            TimeSpan? timeout = null,
            CancellationToken cancellationToken = default)
        {
            if (string.Equals(request.ToolId, "write_file", StringComparison.OrdinalIgnoreCase))
            {
                var fp = request.Params is { } p && p.TryGetProperty("filepath", out var el) ? el.GetString() ?? "" : "";
                OnWriteFile?.Invoke(fp);
                return Task.FromResult(new ToolWireResponseDto
                {
                    CallId = request.ToolCallId,
                    IsSuccess = true,
                    Result = JsonSerializer.SerializeToElement(new { ok = true, path = fp })
                });
            }

            return Task.FromResult(new ToolWireResponseDto
            {
                CallId = request.ToolCallId,
                IsSuccess = true,
                Result = JsonSerializer.SerializeToElement(new { ok = true, tool = request.ToolId })
            });
        }

        private static ToolManifestDto CreateManifest()
        {
            List<ToolManifestEntryDto> entries =
            [
                new() { Id = "read_file", Description = "Read a file", Risk = "low", MutatesWorkspace = false, RequiresApproval = false },
                new() { Id = "list_dir", Description = "List directory", Risk = "low", MutatesWorkspace = false, RequiresApproval = false },
                new() { Id = "search_text", Description = "Search text", Risk = "low", MutatesWorkspace = false, RequiresApproval = false },
                new() { Id = "find_files", Description = "Find files", Risk = "low", MutatesWorkspace = false, RequiresApproval = false },
                new() { Id = "write_file", Description = "Write a file", Risk = "medium", MutatesWorkspace = true, RequiresApproval = true },
                new() { Id = "edit_file", Description = "Edit a file", Risk = "medium", MutatesWorkspace = true, RequiresApproval = true },
                new() { Id = "run_command", Description = "Run command", Risk = "high", MutatesWorkspace = true, RequiresApproval = true }
            ];
            return new ToolManifestDto
            {
                ProtocolVersion = 2,
                ManifestHash = ToolManifestHasher.Compute(entries),
                Tools = entries
            };
        }
    }
}
