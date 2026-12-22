using System.Collections.Concurrent;
using System.Data.Common;
using System.Reflection;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Liunium.Abstractions;
using Liunium.Abstractions.Ports;
using Liunium.Contracts.Dtos;
using Liunium.DmaEA;
using Liunium.Persistence;
using Liunium.TinaChat;
using ChatMessage = Microsoft.Extensions.AI.ChatMessage;

namespace Liunium.Api.Tests;

/// <summary>
/// Regression tests verifying the 4 upstream behaviors restored from Tinadec/TinadecOffice@main
/// (commits 3381bc8e and 3336ab6d):
/// 1) TinaChatMemberTurnRunner contiguous read-only tool concurrency via Task.WhenAll.
/// 2) TinaChatService AsNoTracking + BuildReadCacheAsync N+1 elimination on ListIntentsAsync / ReadMessagesAsync.
/// 3) SideQuestionService no longer gates on SideQuestionFeature and attaches parent sub-agent context patch.
/// 4) FullDuplexRunEngine Steer/Pause/Resume semantics for terminated ephemeral teammates.
/// </summary>
public sealed class UpstreamParityRegressionTests
{
    [Fact]
    public async Task TinaChatMemberTurnRunner_RunsContiguousReadOnlyToolsConcurrentlyAndMutatingToolsSequentially()
    {
        var active = 0;
        var maxReadOnlyConcurrency = 0;
        var maxMutatingConcurrency = 0;
        var activeDuringMutation = 0;
        var firstReadBatchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstReadBatchCount = 0;
        var secondReadBatchGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReadBatchCount = 0;

        var round = 0;
        var chatClient = new ScriptedChatClient((_, _) =>
        {
            round++;
            if (round == 1)
            {
                return new ChatResponse(new ChatMessage(ChatRole.Assistant,
                [
                    new FunctionCallContent("c1", "org_directory", new Dictionary<string, object?> { ["idx"] = 1 }),
                    new FunctionCallContent("c2", "org_read", new Dictionary<string, object?> { ["idx"] = 2 }),
                    new FunctionCallContent("c3", "org_send", new Dictionary<string, object?> { ["idx"] = 3 }),
                    new FunctionCallContent("c4", "org_read", new Dictionary<string, object?> { ["idx"] = 4 }),
                    new FunctionCallContent("c5", "org_directory", new Dictionary<string, object?> { ["idx"] = 5 }),
                ]));
            }
            return new ChatResponse(new ChatMessage(ChatRole.Assistant, "done"));
        });

        IReadOnlyList<FunctionResultContent>? observedResults = null;
        var capturingClient = new ScriptedChatClient((messages, _) =>
        {
            if (round == 1)
            {
                observedResults = messages
                    .SelectMany(m => m.Contents)
                    .OfType<FunctionResultContent>()
                    .ToList();
            }
            return chatClient.Respond(messages, null);
        });

        var emptySchema = JsonDocument.Parse("{}").RootElement.Clone();
        var toolbox = new ScriptedMemberToolbox(
            [
                new TinaChatToolDeclaration("org_directory", "list", emptySchema),
                new TinaChatToolDeclaration("org_read", "read", emptySchema),
                new TinaChatToolDeclaration("org_send", "send", emptySchema),
            ],
            async (toolId, args, _, ct) =>
            {
                var idx = args!.Value.GetProperty("idx").GetInt32();
                var current = Interlocked.Increment(ref active);
                try
                {
                    if (toolId == "org_send")
                    {
                        Interlocked.Exchange(ref activeDuringMutation, current);
                        UpdateMax(ref maxMutatingConcurrency, current);
                        await Task.Delay(25, ct);
                    }
                    else
                    {
                        UpdateMax(ref maxReadOnlyConcurrency, current);
                        if (idx <= 2)
                        {
                            if (Interlocked.Increment(ref firstReadBatchCount) == 2)
                                firstReadBatchGate.TrySetResult();
                            await firstReadBatchGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        }
                        else
                        {
                            if (Interlocked.Increment(ref secondReadBatchCount) == 2)
                                secondReadBatchGate.TrySetResult();
                            await secondReadBatchGate.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);
                        }
                    }
                    return new TinaChatToolOutcome(true, JsonSerializer.Serialize(new { idx, tool = toolId }));
                }
                finally
                {
                    Interlocked.Decrement(ref active);
                }
            });

        var lifecycle = CallbackProxy.Create<ILifecycleManager>((_, _) => null);
        var services = new ServiceCollection().BuildServiceProvider();
        var runner = new TinaChatMemberTurnRunner(lifecycle, new FixedChatClientFactory(capturingClient), services);
        var turn = new TinaChatMemberTurn(
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
            Guid.NewGuid(), Guid.NewGuid(), "Reviewer", "reviewer", "Check board", null, "turn-1");

        var outcome = await runner.RunAsync(turn, toolbox);

        Assert.Equal(2, outcome.Rounds);
        Assert.Equal(5, outcome.ToolCalls);
        Assert.Equal("done", outcome.FinalText);
        Assert.True(maxReadOnlyConcurrency >= 2, $"Expected parallel read-only batching (peak >= 2), got {maxReadOnlyConcurrency}.");
        Assert.Equal(1, maxMutatingConcurrency);
        Assert.Equal(1, activeDuringMutation);
        Assert.NotNull(observedResults);
        Assert.Equal(["c1", "c2", "c3", "c4", "c5"], observedResults!.Select(r => r.CallId).ToArray());
    }

    [Fact]
    public async Task TinaChatService_ListIntentsAndReadMessages_AvoidNPlusOneQueries()
    {
        await using var connection = new SqliteConnection("Data Source=:memory:");
        await connection.OpenAsync();
        var counter = new SqlSelectCounter();
        var options = new DbContextOptionsBuilder<TinaChatDbContext>()
            .UseSqlite(connection)
            .AddInterceptors(counter)
            .Options;

        await using (var initDb = new TinaChatDbContext(options))
        {
            await DbContextSchemaBootstrapper.EnsureTablesAsync(initDb);
        }

        var scope = new TenantContext(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "test");
        var service = new TinaChatService(
            new OpenConnectionDbContextFactory(options),
            new FixedTenantAccessor(scope),
            new AllowAllIdentityBoundary(),
            new InMemoryContentStore(),
            new StubIntentInterpreter(),
            new AllowAllObserverAuthority(scope.WorkspaceId));

        var human = await service.RegisterAsync(new TinaChatRegisterParticipantRequest("human", "Human", "human"));
        var interpreter = await service.RegisterAsync(new TinaChatRegisterParticipantRequest(
            "planner", "Planner", "agent", ReceiveHumanMessages: true, CanInterpretIntent: true));
        var conversation = await service.CreateConversationAsync(new TinaChatCreateConversationRequest(
            human.Id, "Perf Room", [interpreter.Id]));
        conversation = await service.ChangeMemberAsync(conversation.Id,
            new TinaChatMemberRequest(interpreter.Id, interpreter.Id, "accept", conversation.Revision));

        const int intentCount = 12;
        Guid? previousMsgId = null;
        for (var i = 0; i < intentCount; i++)
        {
            var msg = await service.SendAsync(conversation.Id, new TinaChatSendMessageRequest(
                human.Id,
                $"Requirement #{i}",
                $"msg-{i}",
                SourceMessageIds: previousMsgId is { } prev ? [prev] : null));
            previousMsgId = msg.Id;
            conversation = await service.GetConversationAsync(conversation.Id, interpreter.Id);
            await service.ProposeIntentAsync(conversation.Id, new TinaChatProposeIntentRequest(
                interpreter.Id,
                $"intent-{i}",
                conversation.Revision,
                [msg.Id],
                [human.Id, interpreter.Id],
                new TinaChatIntentContent($"Goal #{i}", [$"Claim {i}"], [], [], [], [], ["Done"])));
        }

        counter.Reset();
        var intents = await service.ListIntentsAsync(conversation.Id, interpreter.Id);
        var listIntentsSelects = counter.Count;

        Assert.Equal(intentCount, intents.Length);
        Assert.True(listIntentsSelects <= 12,
            $"Expected batched O(1) SELECTs for ListIntentsAsync({intentCount} intents), got {listIntentsSelects}.");

        counter.Reset();
        var page = await service.ReadMessagesAsync(conversation.Id, interpreter.Id, afterSequence: 0, limit: 50);
        var readMessagesSelects = counter.Count;

        Assert.Equal(intentCount * 2, page.Items.Length);
        Assert.True(readMessagesSelects <= 12,
            $"Expected batched O(1) SELECTs for ReadMessagesAsync({page.Items.Length} messages), got {readMessagesSelects}.");
    }

    [Fact]
    public async Task SideQuestionService_AskAsync_AllowsNullRuntimePolicyAndAttachesParentSubAgentSnapshot()
    {
        var sessionId = Guid.NewGuid();
        var parentRunId = Guid.NewGuid();
        var sideRunId = Guid.NewGuid();
        var messageId = Guid.NewGuid();
        var turnId = Guid.NewGuid();
        var principalId = Guid.NewGuid();
        var parentConfig = CreateMinimalFrozenConfig(runtimePolicy: null);
        var parentFrozen = new FrozenRunConfiguration(
            parentRunId.ToString(),
            FrozenRunConfigurationV1.CurrentSchemaVersion,
            JsonSerializer.Serialize(parentConfig, FrozenRunConfigurationV1.JsonOptions),
            "ref://parent", "hash", 128, DateTimeOffset.UtcNow, []);

        ContextPatchRequest? capturedPatch = null;
        FrozenRunConfigurationWrite? frozenSideConfig = null;
        Guid? enqueuedRunId = null;

        var lifecycle = CallbackProxy.Create<ILifecycleManager>((method, args) => method.Name switch
        {
            nameof(ILifecycleManager.GetRunStateAsync) => new RunState
            {
                RunId = parentRunId.ToString(),
                SessionId = sessionId.ToString(),
                Status = RunStatus.Executing,
                InitiatedByPrincipalId = principalId.ToString()
            },
            nameof(ILifecycleManager.GetFrozenRunConfigurationAsync) => parentFrozen,
            nameof(ILifecycleManager.StartOrGetRunAsync) => new RunStartResult(sideRunId.ToString(), Existing: false),
            nameof(ILifecycleManager.FreezeRunConfigurationAsync) => CaptureFreeze((FrozenRunConfigurationWrite)args![1]!, sideRunId, w => frozenSideConfig = w),
            nameof(ILifecycleManager.AppendEventAsync) => 1L,
            _ => null
        });

        var conversations = CallbackProxy.Create<IConversationStore>((method, args) => method.Name switch
        {
            nameof(IConversationStore.FindMessageByClientMessageIdAsync) => null,
            nameof(IConversationStore.GetContextRevisionAsync) => 5L,
            nameof(IConversationStore.AppendMessageAsync) => new ConversationMessage(
                messageId, sessionId, null, null, (string?)args![5], 1, "user", (string)args[2]!, DateTimeOffset.UtcNow),
            nameof(IConversationStore.CreateTurnAsync) => new ConversationTurn(
                turnId, sessionId, messageId, null, null, "new_task", "open", 5L, 5L,
                DateTimeOffset.UtcNow, DateTimeOffset.UtcNow, null),
            nameof(IConversationStore.ApplyContextPatchAsync) => CapturePatch((ContextPatchRequest)args![0]!, p => capturedPatch = p),
            _ => null
        });

        var engine = new FakeEngineWithTeammates(
            new TeammateListResponseDto
            {
                RunId = parentRunId,
                SessionId = sessionId,
                RunStatus = "executing",
                Teammates =
                [
                    new TeammateSnapshotDto
                    {
                        Handle = "researcher",
                        AgentSlug = "search",
                        Status = "working",
                        CurrentTaskTitle = "Inspect parser edge cases"
                    },
                    new TeammateSnapshotDto
                    {
                        Handle = "reviewer",
                        AgentSlug = "review",
                        Status = "waiting",
                        Paused = true,
                        LatestSummary = "Waiting on diff"
                    }
                ]
            },
            id => enqueuedRunId = id);

        var service = new SideQuestionService(lifecycle, conversations, engine);
        var result = await service.AskAsync(new SideQuestionRequest(parentRunId, "How are the sub-agents doing?"));

        Assert.False(result.Existing);
        Assert.Equal(sideRunId, result.RunId);
        Assert.Equal(sideRunId, enqueuedRunId);
        Assert.NotNull(frozenSideConfig);
        Assert.NotNull(capturedPatch);
        Assert.Equal(sideRunId, capturedPatch!.RunId);
        Assert.Equal("supplement", capturedPatch.Kind);
        Assert.Equal(5L, capturedPatch.BaseRevision);
        Assert.Contains("@researcher (search) [working]: Inspect parser edge cases", capturedPatch.Content);
        Assert.Contains("@reviewer (review) [paused]: Waiting on diff", capturedPatch.Content);
    }

    [Fact]
    public async Task FullDuplexRunEngine_TerminatedEphemeralTeammate_CanBeSteeredPausedAndResumedWithQueuedSteers()
    {
        var runId = Guid.NewGuid();
        var sessionId = Guid.NewGuid();
        var coordinatorTaskId = Guid.NewGuid();
        var initialCheckpoint = new FullDuplexCheckpointV1
        {
            RunId = runId,
            SessionId = sessionId,
            TurnId = Guid.NewGuid(),
            TriggerMessageId = Guid.NewGuid(),
            UserGoal = "Verify terminated ephemeral control semantics",
            Phase = "executing",
            CheckpointRevision = 1,
            Tasks =
            [
                new DurableTaskNode
                {
                    TaskId = coordinatorTaskId,
                    TaskKey = "coordinator",
                    Title = "Coordinator",
                    IsCoordinatorTask = true,
                    Status = "waiting"
                }
            ],
            Teammates =
            [
                new DurableTeammateState
                {
                    Handle = "ephemeral-steer",
                    AgentSlug = "search",
                    Mode = "ephemeral",
                    Status = "terminated"
                },
                new DurableTeammateState
                {
                    Handle = "ephemeral-pause",
                    AgentSlug = "search",
                    Mode = "ephemeral",
                    Status = "terminated"
                }
            ]
        };

        var storedCheckpoint = new RunCheckpoint(
            Guid.NewGuid(), runId.ToString(), 1, "executing",
            JsonSerializer.Serialize(initialCheckpoint, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            "ref://cp-1", "hash", 128, 0, "init", DateTimeOffset.UtcNow);

        var lifecycle = CallbackProxy.Create<ILifecycleManager>((method, args) => method.Name switch
        {
            nameof(ILifecycleManager.GetRunStateAsync) => new RunState
            {
                RunId = runId.ToString(),
                SessionId = sessionId.ToString(),
                Status = RunStatus.Executing
            },
            nameof(ILifecycleManager.GetCurrentRunCheckpointAsync) => storedCheckpoint,
            nameof(ILifecycleManager.SaveRunCheckpointAsync) => SaveCp((RunCheckpointWrite)args![1]!, runId, cp => storedCheckpoint = cp),
            nameof(ILifecycleManager.AppendEventAsync) => 1L,
            _ => null
        });

        var engine = new FullDuplexRunEngine(
            lifecycle,
            CallbackProxy.Create<IConversationStore>((_, _) => null),
            CallbackProxy.Create<IAgentInstanceService>((_, _) => null),
            CallbackProxy.Create<IContextProvider>((_, _) => null),
            CallbackProxy.Create<IPromptAssembler>((_, _) => null),
            CallbackProxy.Create<IAgentChatClientFactory>((_, _) => null),
            new ServiceCollection().BuildServiceProvider(),
            NullLogger<FullDuplexRunEngine>.Instance);

        // 1. Steering a terminated ephemeral teammate promotes it to teammate mode and wakes it.
        var steerReceipt = await engine.SteerTeammateAsync(
            runId,
            "ephemeral-steer",
            new TeammateSteerRequestDto { Message = "Re-open and verify one more edge case", Urgent = true });
        Assert.True(steerReceipt.Accepted);
        Assert.True(steerReceipt.Woken);
        Assert.Equal("woken", steerReceipt.DeliveryMode);

        var afterSteer = JsonSerializer.Deserialize<FullDuplexCheckpointV1>(
            storedCheckpoint.Content, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var steered = Assert.Single(afterSteer.Teammates, t => t.Handle == "ephemeral-steer");
        Assert.Equal("teammate", steered.Mode);
        Assert.Equal("working", steered.Status);

        // 2. Pausing a terminated ephemeral teammate succeeds, queues a steer while paused, and
        //    resuming promotes it to teammate mode and drains/wakes it instead of returning to terminated.
        var pauseReceipt = await engine.PauseTeammateAsync(runId, "ephemeral-pause", "Hold before follow-up");
        Assert.True(pauseReceipt.Accepted);
        Assert.True(pauseReceipt.Paused);
        Assert.Equal("paused", pauseReceipt.Status);

        var queuedSteer = await engine.SteerTeammateAsync(
            runId,
            "ephemeral-pause",
            new TeammateSteerRequestDto { Message = "Follow up once resumed", Urgent = false });
        Assert.False(queuedSteer.Woken);
        Assert.Equal("queued_while_paused", queuedSteer.DeliveryMode);
        Assert.Equal(1, queuedSteer.PendingSteerCount);

        var resumeReceipt = await engine.ResumeTeammateAsync(runId, "ephemeral-pause");
        Assert.True(resumeReceipt.Accepted);
        Assert.False(resumeReceipt.Paused);
        Assert.NotEqual("terminated", resumeReceipt.Status);

        var afterResume = JsonSerializer.Deserialize<FullDuplexCheckpointV1>(
            storedCheckpoint.Content, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        var resumed = Assert.Single(afterResume.Teammates, t => t.Handle == "ephemeral-pause");
        Assert.Equal("teammate", resumed.Mode);
        Assert.Null(resumed.PendingSteers);
        Assert.Equal("working", resumed.Status);
    }

    private static void UpdateMax(ref int target, int candidate)
    {
        while (true)
        {
            var current = Volatile.Read(ref target);
            if (candidate <= current) return;
            if (Interlocked.CompareExchange(ref target, candidate, current) == current) return;
        }
    }

    private static FrozenRunConfiguration CaptureFreeze(
        FrozenRunConfigurationWrite write, Guid runId, Action<FrozenRunConfigurationWrite> sink)
    {
        sink(write);
        return new FrozenRunConfiguration(runId.ToString(), write.SchemaVersion, write.Content,
            "ref://side", "hash", write.Content.Length, DateTimeOffset.UtcNow, write.Bindings);
    }

    private static ContextPatchApplyResult CapturePatch(
        ContextPatchRequest request, Action<ContextPatchRequest> sink)
    {
        sink(request);
        return new ContextPatchApplyResult(Guid.NewGuid(), "applied", request.BaseRevision + 1, request.BaseRevision + 1);
    }

    private static RunCheckpoint SaveCp(RunCheckpointWrite write, Guid runId, Action<RunCheckpoint> sink)
    {
        var cp = new RunCheckpoint(
            Guid.NewGuid(), runId.ToString(), write.ExpectedRevision + 1, write.Phase,
            write.Content, $"ref://cp-{write.ExpectedRevision + 1}", "hash", write.Content.Length,
            write.AppliedThroughEventSequence, write.IdempotencyKey ?? "key", DateTimeOffset.UtcNow);
        sink(cp);
        return cp;
    }

    private static FrozenRunConfigurationV1 CreateMinimalFrozenConfig(ModeRuntimePolicyDto? runtimePolicy) =>
        new(
            FrozenRunConfigurationV1.CurrentSchemaVersion,
            "baseline-hash",
            1,
            Guid.NewGuid(),
            "mode:test:1",
            "default",
            new SpawnPolicy(2, 8, 4),
            new SchedulingPolicy(1, 1, true),
            new SupervisionPolicy(false, 1),
            new ContextPolicy(32000, 20, true),
            new MemoryPolicy(true, 5, [], []),
            new ToolRuntimePolicy("local", true, true, 30, 8),
            [],
            [],
            [])
        {
            RuntimePolicy = runtimePolicy
        };

    public class CallbackProxy : DispatchProxy
    {
        private Func<MethodInfo, object?[]?, object?> _handler = (_, _) => null;

        public static T Create<T>(Func<MethodInfo, object?[]?, object?> handler) where T : class
        {
            var proxy = DispatchProxy.Create<T, CallbackProxy>();
            ((CallbackProxy)(object)proxy)._handler = handler;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            ArgumentNullException.ThrowIfNull(targetMethod);
            var result = _handler(targetMethod, args);
            var returnType = targetMethod.ReturnType;
            if (returnType == typeof(Task))
                return result as Task ?? Task.CompletedTask;
            if (returnType == typeof(ValueTask))
                return result is ValueTask vt ? vt : ValueTask.CompletedTask;
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(Task<>))
            {
                var valueType = returnType.GetGenericArguments()[0];
                if (result is not null && returnType.IsInstanceOfType(result)) return result;
                var value = result ?? (valueType.IsValueType ? Activator.CreateInstance(valueType) : null);
                return typeof(Task).GetMethod(nameof(Task.FromResult))!.MakeGenericMethod(valueType).Invoke(null, [value]);
            }
            if (returnType.IsGenericType && returnType.GetGenericTypeDefinition() == typeof(ValueTask<>))
            {
                var valueType = returnType.GetGenericArguments()[0];
                if (result is not null && returnType.IsInstanceOfType(result)) return result;
                var value = result ?? (valueType.IsValueType ? Activator.CreateInstance(valueType) : null);
                return Activator.CreateInstance(returnType, value);
            }
            return result ?? (returnType.IsValueType ? Activator.CreateInstance(returnType) : null);
        }
    }

    private sealed class FakeEngineWithTeammates(TeammateListResponseDto roster, Action<Guid> onEnqueue)
        : IFullDuplexRunEngine, ITeammateControlPort
    {
        public ValueTask EnqueueAsync(Guid runId, CancellationToken cancellationToken = default)
        {
            onEnqueue(runId);
            return ValueTask.CompletedTask;
        }
        public Task FinalizeCancelledRunAsync(Guid runId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task FinalizeFailedRunAsync(Guid runId, string? errorCategory = null, string? safeErrorMessage = null, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task ReconcileTerminalRunAsync(Guid runId, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<TeammateListResponseDto> ListTeammatesAsync(Guid runId, CancellationToken cancellationToken = default) => Task.FromResult(roster);
        public Task<TeammateSteerReceiptDto> SteerTeammateAsync(Guid runId, string handle, TeammateSteerRequestDto request, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TeammateControlReceiptDto> PauseTeammateAsync(Guid runId, string handle, string? reason = null, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<TeammateControlReceiptDto> ResumeTeammateAsync(Guid runId, string handle, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class SqlSelectCounter : DbCommandInterceptor
    {
        private int _count;
        public int Count => Volatile.Read(ref _count);
        public void Reset() => Interlocked.Exchange(ref _count, 0);

        private void Record(DbCommand command)
        {
            if (command.CommandText.TrimStart().StartsWith("SELECT", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _count);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Record(command);
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        {
            Record(command);
            return base.ReaderExecuting(command, eventData, result);
        }
    }

    private sealed class OpenConnectionDbContextFactory(DbContextOptions<TinaChatDbContext> options)
        : IDbContextFactory<TinaChatDbContext>
    {
        public TinaChatDbContext CreateDbContext() => new(options);
    }

    private sealed class FixedTenantAccessor(TenantContext context) : ITenantContextAccessor
    {
        public TenantContext Current => context;
    }

    private sealed class AllowAllIdentityBoundary : ITinaChatIdentityBoundary
    {
        public Task<bool> IsWorkspaceMemberAsync(Guid tenantId, Guid workspaceId, Guid principalId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> IsWorkspaceAdministratorAsync(Guid tenantId, Guid workspaceId, Guid principalId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> IsAgentDefinitionAvailableAsync(Guid tenantId, Guid workspaceId, Guid definitionId, CancellationToken ct) => Task.FromResult(true);
        public Task<bool> IsCompanionAvailableAsync(Guid tenantId, Guid workspaceId, Guid companionId, CancellationToken ct) => Task.FromResult(true);
    }

    private sealed class AllowAllObserverAuthority(Guid workspaceId) : ITinaChatObserverAuthority
    {
        public Task<TinaChatObserverAccessDto?> ResolveObserverAccessAsync(Guid tenantId, Guid principalId, CancellationToken ct) =>
            Task.FromResult<TinaChatObserverAccessDto?>(new TinaChatObserverAccessDto(
                "tenant", [new TinaChatObserverWorkspaceDto(workspaceId, "test")]));
    }

    private sealed class StubIntentInterpreter : ITinaChatIntentInterpreter
    {
        public Task<TinaChatIntentContent> InterpretAsync(TinaChatInterpretationInput input, CancellationToken ct) =>
            Task.FromResult(new TinaChatIntentContent("stub", [], [], [], [], [], []));
    }

    private sealed class InMemoryContentStore : IContentStore
    {
        private readonly ConcurrentDictionary<string, byte[]> _items = new();

        public async Task<ContentReference> PutAsync(ContentWriteRequest request, CancellationToken cancellationToken = default)
        {
            using var ms = new MemoryStream();
            await request.Content.CopyToAsync(ms, cancellationToken);
            var bytes = ms.ToArray();
            var key = $"mem://{Guid.NewGuid():N}";
            _items[key] = bytes;
            var hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));
            return new ContentReference(key, hash, bytes.Length, request.MediaType);
        }

        public Task<Stream> OpenReadAsync(ContentReference reference, CancellationToken cancellationToken = default) =>
            Task.FromResult<Stream>(new MemoryStream(_items[reference.Value]));

        public Task<bool> ExistsAsync(ContentReference reference, CancellationToken cancellationToken = default) =>
            Task.FromResult(_items.ContainsKey(reference.Value));

        public Task DeleteAsync(ContentReference reference, CancellationToken cancellationToken = default)
        {
            _items.TryRemove(reference.Value, out _);
            return Task.CompletedTask;
        }
    }

    private sealed class ScriptedChatClient(Func<IReadOnlyList<ChatMessage>, ChatOptions?, ChatResponse> respond) : IChatClient
    {
        public ChatResponse Respond(IReadOnlyList<ChatMessage> messages, ChatOptions? options) => respond(messages, options);
        public Task<ChatResponse> GetResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            Task.FromResult(respond(messages.ToList(), options));
        public IAsyncEnumerable<ChatResponseUpdate> GetStreamingResponseAsync(IEnumerable<ChatMessage> messages, ChatOptions? options = null, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
        public object? GetService(Type serviceType, object? serviceKey = null) => null;
        public void Dispose() { }
    }

    private sealed class FixedChatClientFactory(IChatClient client) : IAgentChatClientFactory
    {
        public Task<ChatResolution> ResolveChatAsync(string purpose, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ChatResolution { IsAvailable = true, Model = "fake-model", Protocol = "fake" });
        public Task<IChatClient> CreateAsync(ChatResolution resolution, CancellationToken cancellationToken = default) =>
            Task.FromResult(client);
    }

    private sealed class ScriptedMemberToolbox(
        IReadOnlyList<TinaChatToolDeclaration> tools,
        Func<string, JsonElement?, string, CancellationToken, Task<TinaChatToolOutcome>> handler)
        : ITinaChatMemberToolbox
    {
        public IReadOnlyList<TinaChatToolDeclaration> Tools => tools;
        public Task<TinaChatToolOutcome> ExecuteAsync(string toolId, JsonElement? arguments, string callKey, CancellationToken cancellationToken = default) =>
            handler(toolId, arguments, callKey, cancellationToken);
    }
}
