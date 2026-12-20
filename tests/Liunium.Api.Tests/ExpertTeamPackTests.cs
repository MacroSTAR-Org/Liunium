using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Liunium.Abstractions.Ports;
using Liunium.AgentConfiguration;
using Liunium.Contracts.Dtos;
using Liunium.Runtime;
using Liunium.Tenancy;
using Liunium.TinaChat;
using Xunit;

namespace Liunium.Api.Tests;

public sealed class ExpertTeamPackTests
{
    private static readonly string[] AllTenSlugs =
    [
        "wish-planner",
        "coordinator",
        "researcher",
        "architect",
        "designer",
        "coder",
        "refactorer",
        "integrator",
        "reviewer",
        "doc-writer"
    ];

    private static readonly string[] CoreDispatchTargets = ["designer", "coder", "reviewer"];

    private static readonly string[] FullDispatchTargets =
    [
        "researcher", "architect", "designer", "coder",
        "refactorer", "integrator", "reviewer", "doc-writer"
    ];

    private static readonly string[] WriteTools = ["write_file", "edit_file"];
    private static readonly string[] TeamTools =
    [
        CoreVirtualToolPolicy.TeamPlanToolId,
        CoreVirtualToolPolicy.TeamSpawnToolId,
        CoreVirtualToolPolicy.TeamMessageToolId,
        CoreVirtualToolPolicy.TeamWaitToolId,
        CoreVirtualToolPolicy.TeamIntegrateToolId
    ];

    private static string FindRepoFile(params string[] segments)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine([dir.FullName, .. segments]);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"Could not locate '{Path.Combine(segments)}' from '{AppContext.BaseDirectory}'.");
    }

    [Fact]
    public async Task ExpertsPack_InstallsViaBootstrapPackPipeline_AndValidatesAllTenRolesAndRosters()
    {
        var packPath = FindRepoFile("Configuration", "experts-agent-pack.json");
        var root = Path.Combine(Path.GetTempPath(), $"liunium-experts-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var factory = new PackFactory(root, packPath);
            using var _ = factory.CreateClient();

            // Startup already installed the configured BootstrapPack through DevSeed, so a second call is an idempotent no-op.
            var reinstalled = await BootstrapPack.InstallIfConfiguredAsync(factory.Services, CancellationToken.None);
            Assert.False(reinstalled);

            var manifest = JsonSerializer.Deserialize<AgentPackManifestDto>(
                await File.ReadAllTextAsync(packPath),
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;

            // 10 unique agents with clean privilege boundaries
            var agentSlugs = manifest.Resources.Agents.Select(a => a.Slug!).ToList();
            Assert.Equal(10, agentSlugs.Count);
            Assert.Equal(10, agentSlugs.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            foreach (var slug in AllTenSlugs)
                Assert.Contains(slug, agentSlugs, StringComparer.Ordinal);

            var agentsBySlug = manifest.Resources.Agents.ToDictionary(a => a.Slug!, StringComparer.Ordinal);

            // wish-planner: operation layer, user.respond, zero tools for server-driven TinaChat flows.
            // If a downstream host needs the planner to actively send messages or propose briefs inside
            // a session tool loop, grant the required tina_chat_* virtual tools explicitly.
            var planner = agentsBySlug["wish-planner"];
            Assert.Equal("operation", planner.Layer);
            Assert.Contains("user.respond", planner.Capabilities);
            Assert.Empty(planner.ToolScope);

            // coordinator: holds ONLY the 5 team_* tools
            var coordinator = agentsBySlug["coordinator"];
            Assert.Equal("execution", coordinator.Layer);
            Assert.Equal(TeamTools.OrderBy(x => x), coordinator.ToolScope.OrderBy(x => x));

            // Read-only roles: never hold write_file/edit_file/run_command
            foreach (var roSlug in new[] { "researcher", "architect" })
            {
                var scope = agentsBySlug[roSlug].ToolScope;
                Assert.DoesNotContain(scope, t => WriteTools.Contains(t, StringComparer.OrdinalIgnoreCase));
                Assert.DoesNotContain("run_command", scope, StringComparer.OrdinalIgnoreCase);
            }

            // reviewer: never holds write_file/edit_file, and uses a different route_purpose than coder
            var reviewer = agentsBySlug["reviewer"];
            Assert.DoesNotContain(reviewer.ToolScope, t => WriteTools.Contains(t, StringComparer.OrdinalIgnoreCase));
            var reviewerRoute = reviewer.ModelStrategy.GetProperty("route_purpose").GetString();
            var coderRoute = agentsBySlug["coder"].ModelStrategy.GetProperty("route_purpose").GetString();
            Assert.NotEqual(coderRoute, reviewerRoute);

            // Verify persisted published agents & modes in AgentConfigurationDbContext
            var cfgFactory = factory.Services.GetRequiredService<IDbContextFactory<AgentConfigurationDbContext>>();
            await using var db = await cfgFactory.CreateDbContextAsync();

            var publishedAgents = await db.AgentDefinitions.AsNoTracking()
                .Where(a => a.Status == "published")
                .Select(a => a.Slug)
                .ToListAsync();
            foreach (var slug in AllTenSlugs)
                Assert.Contains(slug, publishedAgents, StringComparer.Ordinal);

            // Verify both modes exist and dispatch rosters match bindings
            var modesBySlug = manifest.Resources.Modes.ToDictionary(m => m.Slug!, StringComparer.Ordinal);
            Assert.Equal(CoreDispatchTargets, GetCoordinatorDispatchTargets(modesBySlug["experts-core"]));
            Assert.Equal(CoreDispatchTargets, GetBindingAgentSlugs(modesBySlug["experts-core"]));
            Assert.Equal(FullDispatchTargets, GetCoordinatorDispatchTargets(modesBySlug["experts-full"]));
            Assert.Equal(FullDispatchTargets, GetBindingAgentSlugs(modesBySlug["experts-full"]));

            var publishedModes = await db.AgentModes.AsNoTracking()
                .Where(m => m.Status == "published")
                .Select(m => m.Slug)
                .ToListAsync();
            Assert.Contains("experts-core", publishedModes);
            Assert.Contains("experts-full", publishedModes);
        }
        finally
        {
            if (Directory.Exists(root))
                try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public async Task ExpertsPack_WishPlanner_InTinaChat_BlocksExecutionWhileBlockingQuestionsRemain()
    {
        var packPath = FindRepoFile("Configuration", "experts-agent-pack.json");
        var root = Path.Combine(Path.GetTempPath(), $"liunium-experts-chat-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var factory = new PackFactory(root, packPath);
            using var _ = factory.CreateClient();
            // Startup installs the configured BootstrapPack automatically via DevSeed.

            var cfgFactory = factory.Services.GetRequiredService<IDbContextFactory<AgentConfigurationDbContext>>();
            Guid plannerDefId;
            Guid coreModeVersionId;
            await using (var db = await cfgFactory.CreateDbContextAsync())
            {
                plannerDefId = (await db.AgentDefinitions.AsNoTracking().SingleAsync(a => a.Slug == "wish-planner")).Id;
                var coreMode = await db.AgentModes.AsNoTracking().SingleAsync(m => m.Slug == "experts-core");
                var latestVersion = await db.ModeVersions.AsNoTracking()
                    .Where(v => v.AgentModeId == coreMode.Id && v.Status == "published")
                    .OrderByDescending(v => v.Version)
                    .FirstAsync();
                coreModeVersionId = latestVersion.Id;
            }

            var chat = factory.Services.GetRequiredService<ITinaChatService>();
            var runService = factory.Services.GetRequiredService<ITinaChatRunService>();

            var human = await chat.RegisterAsync(new TinaChatRegisterParticipantRequest(
                Handle: "owner",
                DisplayName: "Owner",
                Kind: "human"));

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
                Title: "Wish planning smoke",
                ParticipantIds: [planner.Id]));

            // Agent accepts its conversation invitation before interpreting intent.
            conversation = await chat.ChangeMemberAsync(conversation.Id, new TinaChatMemberRequest(
                ActorId: planner.Id,
                ParticipantId: planner.Id,
                Action: "accept",
                ExpectedRevision: conversation.Revision));

            var msg = await chat.SendAsync(conversation.Id, new TinaChatSendMessageRequest(
                ActorId: human.Id,
                Content: "帮我做一个通用的任务调度组件",
                ClientMessageId: "wish-1"));

            var currentRev = (await chat.GetConversationAsync(conversation.Id, planner.Id)).Revision;

            // Revision 1: has an unresolved blocking question -> execution handoff MUST be blocked (409 intent_requires_clarification).
            var blockedBrief = await chat.ProposeIntentAsync(conversation.Id, new TinaChatProposeIntentRequest(
                ActorId: planner.Id,
                ClientRequestId: "brief-1",
                ExpectedRevision: currentRev,
                SourceMessageIds: [msg.Id],
                AudienceParticipantIds: [human.Id],
                Content: new TinaChatIntentContent(
                    Goal: "构建通用任务调度组件",
                    UserStatements: ["需要通用任务调度组件"],
                    Constraints: ["保持零外部业务耦合"],
                    Assumptions: [],
                    OpenQuestions: [],
                    BlockingQuestions: ["并发上限与重试退避策略是什么？"],
                    AcceptanceCriteria: ["单元测试覆盖并发与重试"])));

            currentRev = (await chat.GetConversationAsync(conversation.Id, human.Id)).Revision;
            await chat.DecideIntentAsync(conversation.Id, blockedBrief.Id, new TinaChatIntentDecisionRequest(
                ActorId: human.Id,
                Decision: "accepted",
                ExpectedRevision: currentRev));

            var ex = await Assert.ThrowsAsync<TinaChatException>(() => runService.ExecuteAsync(
                conversation.Id,
                blockedBrief.Id,
                new TinaChatExecuteIntentRequest(
                    ActorId: planner.Id,
                    ModeVersionId: coreModeVersionId)));
            Assert.True(ex.StatusCode == 409 && ex.Code == "intent_requires_clarification",
                $"Expected 409 intent_requires_clarification but got {ex.StatusCode} {ex.Code}: {ex.Message}");
        }
        finally
        {
            if (Directory.Exists(root))
                try { Directory.Delete(root, recursive: true); } catch { }
        }
    }

    [Fact]
    public void ExpertsPack_ModelRoutesExample_CoversEveryAgentRouteWithoutSecrets()
    {
        var packPath = FindRepoFile("Configuration", "experts-agent-pack.json");
        var routesPath = FindRepoFile("Configuration", "model-routes.experts.example.json");

        var manifest = JsonSerializer.Deserialize<AgentPackManifestDto>(
            File.ReadAllText(packPath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var requiredPurposes = manifest.Resources.Agents
            .Select(a => a.ModelStrategy.GetProperty("route_purpose").GetString()!)
            .Distinct(StringComparer.Ordinal)
            .ToHashSet(StringComparer.Ordinal);

        using var doc = JsonDocument.Parse(File.ReadAllText(routesPath));
        var documentedPurposes = doc.RootElement.GetProperty("routes").EnumerateArray()
            .Select(r => r.GetProperty("purpose").GetString()!)
            .ToHashSet(StringComparer.Ordinal);

        Assert.Equal(requiredPurposes.OrderBy(x => x), documentedPurposes.OrderBy(x => x));

        var raw = File.ReadAllText(routesPath);
        Assert.DoesNotContain("sk-", raw, StringComparison.OrdinalIgnoreCase);
    }

    private static string[] GetCoordinatorDispatchTargets(AgentPackModeResourceDto mode)
    {
        var coordinator = mode.Nodes.Single(n => string.Equals(n.AgentRef, "agent:coordinator", StringComparison.Ordinal));
        return coordinator.Relationship!.Value
            .GetProperty("allowed_dispatch_targets")
            .EnumerateArray()
            .Select(x => x.GetString()!)
            .ToArray();
    }

    private static string[] GetBindingAgentSlugs(AgentPackModeResourceDto mode) =>
        (mode.Bindings ?? [])
            .Select(b => b.AgentRef!.StartsWith("agent:", StringComparison.Ordinal) ? b.AgentRef["agent:".Length..] : b.AgentRef)
            .ToArray();

    private sealed class PackFactory(string root, string packPath) : IsolatedApiFactory
    {
        protected override void ConfigureIsolatedWebHost(IWebHostBuilder builder)
        {
            var dataDir = Path.Combine(root, "data");
            Directory.CreateDirectory(dataDir);
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["TinadecPersistence:Enabled"] = "true",
                ["TinadecPersistence:Provider"] = "Sqlite",
                ["TinadecPersistence:DataRoot"] = dataDir,
                ["TinadecPersistence:Sqlite:DatabasePath"] = Path.Combine(dataDir, "liunium.db"),
                ["TinadecAgent:BootstrapPackPath"] = packPath
            }));
        }
    }
}
