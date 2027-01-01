using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.ID;

namespace TerraBlind;

public static partial class AgentTools
{
    sealed class ActorState
    {
        public (int Type, int Prefix)? cursorWorldItem;
        public RailBoost railBoost;
        public FollowMeasurements Follow;
        public bool Guiding;
        public volatile TaskPolicyInstance taskPolicy;
        public readonly object combatPreparationGate = new();
        public CombatPreparation combatPreparation;
        public long combatPreparationVersion;
        public int taskPolicyRevision;
        public int taskPolicyEpoch;
        public readonly HashSet<string> continuedActions = new();
        public readonly Dictionary<string, string> recoveredActions = new();
        public readonly Dictionary<string, int> deferredNodes = new();
        public Task continuation = Task.CompletedTask;
        public int executingScripts;
        public int actionScripts;
        public string pendingNode;
        public (JsonObject Report, JsonObject Args, int Revision, CancellationToken Token)? recoveryReplacement;
        public JsonObject LastContinuation;
        public PreparedFollowup preparedFollowup;
        public (string Attempt, bool CleanHandoff, bool RecoverableFailure) lastInlineHandoff;
        public int uncoveredActionFrames;
        public int consecutiveUncoveredActionFrames;
        public int longestUncoveredActionRun;
        public ulong? lastAuditedActionFrame;
        public long? lastActionFrameAt;
        public bool lastActionFrameOpening;
        public long? actionGapStartedAt;
        public bool actionGapOverOneSecond;
        public bool actionGapOverBudget;
        public int actionGapsOverOneSecond;
        public int actionGapsOverTwoSeconds;
        public double longestActionGapMs;
        public long gapPreviousEnd;
        public long gapNextReady;
        public long gapNextDispatch;
        public long gapNextStart;
        public bool previousFrameComputingRoute;
        public bool previousFrameAwaitingModel;
        public long gapModelTicks;
        public long gapRouteTicks;
        public long gapMissingFrameTicks;
        public long closedGapModelTicks;
        public long closedGapRouteTicks;
        public long closedGapMissingFrameTicks;
        public double totalLongActionGapMs;
        public readonly HashSet<(int, int)> routeChests = new();
        public readonly Dictionary<(int, int), long> routeChestRetries = new();
        public bool routeLootEnabled;
        public JsonObject LastRouteLoot;
        public JsonObject ExecutionContinuity;
        public ulong? gapStarted;
        public long gapTimestamp;
        public bool gapReported;
        public bool gapLimitExceeded;
        public bool primaryObserved;
        public long emptyIdleGap;
        public readonly HashSet<(string Node, int X, int Y)> idleWalks = new();
        public readonly HashSet<(int X, int Y)> idleCrystalAttempts = new();
        public readonly HashSet<(string Node, int Health, int Inventory)> idleCrystalUses = new();
        public ulong nextIdleCrystalScan;
        public JsonObject LastDamage;
        public JsonObject LastProjectileDamage;
        public JsonObject LastDeath;
        public JsonObject LastContactEscape;
        public JsonObject LastAutomaticHeal;
        public bool ContactEscapeActive;
        public volatile bool AllowTaskRecall = true;
        public bool PlayerForbidsRecall;
        public bool PreserveSelfDefense;
        public (bool Attack, bool Dodge, float Reserve)? bossBefore;
        public bool? requestedBossControl;
        public (long Invocation, bool? Requested, bool Attack, bool Dodge, bool AutoDodge, bool AutoAttack)? scriptBossOverride;
        public (int Actor, string Node, string Notes)? bossTactics;
        public (int Boss, int Weapon, ulong Since, bool Reported)? bossAttackBlocked;
        public readonly Dictionary<string, int> Tracking = new();
        public readonly Dictionary<string, HashSet<int>> PreparationMaterials = new();
        public int WorldFramesRequired;
        public int QueriesInFlight;
        public readonly object idleInputGate = new();
        public TaskCompletionSource<bool> idleInput;
        public int pendingPrimaryActions;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static ref (int Type, int Prefix)? cursorWorldItem => ref BotState.cursorWorldItem;
    internal static bool CursorWorldInput => cursorWorldItem is { } expected && Main.playerInventory
        && !Main.mouseItem.IsAir && Main.mouseItem.type == expected.Type && Main.mouseItem.prefix == expected.Prefix;
    internal static bool AutonomyActive => NativeAgent.Processing || NativeAgent.GuardingWait || Actions.HasPrimaryControl || ControlSession.Active
        || Volatile.Read(ref actionScripts) > 0;
    internal static readonly System.Text.Json.JsonSerializerOptions ModelJson = new(System.Text.Json.JsonSerializerOptions.Default)
    { Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal const int ApiRevision = 2;
    internal static Func<JsonObject> BeginActObservation, EndActObservation;
    internal static Func<string> HeldWeaponKey;
    sealed class RailBoost(int world, int direction, float beforeSpeed, ulong started)
    {
        internal readonly TaskCompletionSource<JsonObject> Result = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal ulong? JumpTick;
        internal int World { get; } = world;
        internal int Direction { get; } = direction;
        internal float BeforeSpeed { get; } = beforeSpeed;
        internal ulong Started { get; } = started;
    }
    static ref RailBoost railBoost => ref BotState.railBoost;

    internal static void ApplyRailBoost(Player player)
    {
        var attempt = railBoost;
        if (attempt == null || attempt.Result.Task.IsCompleted) return;
        ulong now = Main.GameUpdateCount;
        int index = player.grappling[0];
        var hook = index >= 0 && index < Main.projectile.Length ? Main.projectile[index] : null;
        bool attached = hook is { active: true, type: Terraria.ID.ProjectileID.TrackHook } && hook.owner == player.whoAmI;
        string outcome = null;
        if (player.dead || Main.worldID != attempt.World || !ControlAllows(ControlBehavior.Direct, ControlChannels.Movement, delegated: true))
            outcome = "rail_boost_interrupted";
        else if (player.mount.Active && player.mount.Cart) outcome = "rail_boost_already_boarded";
        else if (attempt.JumpTick is ulong jumped && now > jumped)
        {
            float gained = (player.velocity.X - attempt.BeforeSpeed) * attempt.Direction;
            outcome = !attached && gained > .25f ? "rail_boost_observed" : "rail_boost_not_observed";
        }
        else if (now - attempt.Started >= 60) outcome = "rail_boost_hook_not_observed";
        else if (attempt.JumpTick == null && attached && player.releaseJump && !player.Hitbox.Intersects(hook.Hitbox))
        {
            player.controlJump = true;
            attempt.JumpTick = now;
        }
        if (outcome == null) return;
        bool ok = outcome == "rail_boost_observed";
        if (ok && BotState.Follow is { Active: true } follow) follow.Boosts++;
        var result = new JsonObject { ["outcome"] = outcome, ["verified"] = ok,
            ["error"] = ok ? null : outcome, ["interact_tick"] = attempt.Started, ["jump_tick"] = attempt.JumpTick,
            ["vx_before"] = attempt.BeforeSpeed, ["vx_after"] = player.velocity.X };
        DiagLog.Write("[agent_rail_boost] " + result);
        attempt.Result.TrySetResult(result);
    }

    static async Task<JsonObject> InteractRailBoost(int x, int y, CancellationToken token)
    {
        var setup = await NativeAgent.OnMain<(JsonObject Receipt, RailBoost Attempt)>(() =>
        {
            var p = Main.LocalPlayer;
            if (!WorldGen.InWorld(x, y) || Main.tile[x, y].TileType != Terraria.ID.TileID.MinecartTrack
                || !Main.tile[x, y].HasUnactuatedTile || p.dead || p.mount.Active
                || !ControlAllows(ControlBehavior.Direct, ControlChannels.Movement, delegated: true))
                return (Receipt: new JsonObject { ["error"] = "rail_boost_unavailable" }, Attempt: (RailBoost)null);
            int direction = Math.Sign(x * 16f + 8f - p.Center.X);
            if (direction == 0 || railBoost is { Result.Task.IsCompleted: false })
                return (new JsonObject { ["error"] = "rail_boost_unavailable" }, (RailBoost)null);
            float vx = p.velocity.X;
            var receipt = HttpServerSystem.InteractAt(x, y);
            if (Text(receipt, "outcome") != "pending_minecart") return (receipt, (RailBoost)null);
            WorldFramesRequired = Math.Max(WorldFramesRequired, 2);
            return (receipt, railBoost = new RailBoost(Main.worldID, direction, vx, Main.GameUpdateCount));
        }, token);
        if (setup.Attempt == null) return setup.Receipt;
        using var registration = token.Register(() => setup.Attempt.Result.TrySetCanceled(token));
        try { return await setup.Attempt.Result.Task.WaitAsync(TimeSpan.FromSeconds(3), token); }
        catch (TimeoutException)
        {
            var timeout = new JsonObject { ["error"] = "rail_boost_input_timeout" };
            setup.Attempt.Result.TrySetResult(timeout);
            return timeout;
        }
    }
    sealed class TaskPolicyInstance
    {
        public readonly Guid Id = Guid.NewGuid();
        public readonly CancellationTokenSource Lifetime = new();
        public readonly TaskCompletionSource<bool> Ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Code;
        public JsonArray Programs;
        public AgentScript.Reactions Reactions;
        public JsonObject Watch, Report;
        public bool KeepAlive;
        public volatile JsonObject LastReaction, LastTick, LastIdleAction;
        public Task Worker;
        int retired;
        public void Retire()
        {
            if (Interlocked.Exchange(ref retired, 1) != 0) return;
            void Finish()
            {
                Lifetime.Cancel();
                _ = Worker.ContinueWith(_ => Lifetime.Dispose(), TaskScheduler.Default);
            }
            if (Reactions == null) Finish(); else Reactions.Retire(Finish);
        }
    }
    static TaskPolicyInstance taskPolicy { get => BotState.taskPolicy; set => BotState.taskPolicy = value; }
    sealed record CombatPreparation(string Key, CancellationTokenSource Lifetime, Task<JsonObject> Work, AgentScript.Reactions Owner);
    static object combatPreparationGate => BotState.combatPreparationGate;
    static ref CombatPreparation combatPreparation => ref BotState.combatPreparation;
    static ref long combatPreparationVersion => ref BotState.combatPreparationVersion;
    internal static ScriptDecisionChannels DecisionChannels => Execution.Decisions;
    static ref int taskPolicyRevision => ref BotState.taskPolicyRevision;
    static ref int taskPolicyEpoch => ref BotState.taskPolicyEpoch;
    internal static bool TaskPolicyKeepsAlive
        => taskPolicy is { KeepAlive: true, Reactions: { Active: true } reactions } && reactions.Has("tick");

    internal static JsonObject TaskPolicyStatus(bool includeCode = false, bool includeSkills = false)
    {
        var policy = taskPolicy;
        var result = new JsonObject { ["revision"] = taskPolicyRevision, ["active"] = policy?.Reactions?.Active == true,
            ["keep_alive"] = policy?.KeepAlive == true,
            ["events"] = new JsonArray((policy?.Reactions?.Kinds ?? Array.Empty<string>()).Select(k => (JsonNode)JsonValue.Create(k)).ToArray()),
            ["watch"] = policy?.Watch?.DeepClone(), ["last_reaction"] = policy?.LastReaction?.DeepClone(),
            ["last_tick"] = policy?.LastTick?.DeepClone(), ["last_idle_action"] = policy?.LastIdleAction?.DeepClone() };
        if (includeCode) result["code"] = policy?.Code;
        if ((includeCode || includeSkills) && policy?.Programs != null)
        {
            var revisions = new JsonObject();
            foreach (var program in policy.Programs)
                if (program["revision"].GetValue<int>() > 0)
                    revisions[program["name"].ToString()] = program["revision"].DeepClone();
            result["loaded_skill_revisions"] = revisions;
        }
        return result;
    }

    internal static ScriptDecisionChannels.Display LatestDecision => DecisionChannels.Latest;

    static readonly System.Collections.Concurrent.ConcurrentDictionary<(Player Actor, int X, int Y),
        (string Choice, string Reason, long Tick)> chestDecisions = new();

    internal static bool TryGetChestDecision(Player actor, int x, int y, out string choice, out string reason)
    {
        choice = reason = null;
        if (!chestDecisions.TryGetValue((actor, x, y), out var decision)
            || Main.GameUpdateCount < decision.Tick || Main.GameUpdateCount - decision.Tick > 600) return false;
        (choice, reason) = (decision.Choice, decision.Reason);
        return true;
    }

    internal static void RecordDecisionExecution(string diagnostic)
    {
        if (!diagnostic.StartsWith("{\"decision\":", StringComparison.Ordinal)) return;
        try
        {
            if (JsonNode.Parse(diagnostic) is not JsonObject record) return;
            string channel = record["decision"]?.ToString();
            if (channel == "chest" && NativeAgent.TaskActor is Player actor
                && record["x"] is JsonValue tileX && tileX.TryGetValue<int>(out int x)
                && record["y"] is JsonValue tileY && tileY.TryGetValue<int>(out int y)
                && record["choice"]?.ToString() is ("take" or "pass") and var choice)
            {
                string reason = record["reason"]?.ToString() ?? "";
                chestDecisions[(actor, x, y)] = (choice, reason[..Math.Min(reason.Length, 120)], Main.GameUpdateCount);
                return;
            }
            if (record["request"] is not JsonValue request
                || !request.TryGetValue<long>(out long id) || record["applied"] is not JsonValue applied
                || !applied.TryGetValue<bool>(out bool success)) return;
            if (channel is "combat" or "loadout" or "follow_motion")
                DecisionChannels.RecordExecution(channel, id, success ? "applied" : "rejected");
        }
        catch (System.Text.Json.JsonException) { }
    }

    static void RestoreTaskPolicyWatch()
    {
        var policy = taskPolicy;
        Watches.SetPolicyWatch(policy?.Watch);
        if (policy?.Reactions == null) return;
        foreach (string kind in policy.Reactions.Kinds) Watches.RegisterHandler(policy.Id, kind);
    }

    internal static void InvalidateScene()
    {
        ClearCombatPreparation();
        AgentNavigationIntent.Reset();
        CombatForecast.Reset();
        DecisionChannels.Reset();
    }

    internal static void ClearTaskPolicy(bool resetRevision = false)
    {
        FeedbackControl.Clear();
        FrameProgram.Clear();
        InvalidateScene();
        if (resetRevision) AgentScript.ResetIntents();
        var previous = taskPolicy; taskPolicy = null;
        taskPolicyEpoch++;
        taskPolicyRevision = resetRevision ? 0 : taskPolicyRevision + 1;
        if (previous != null) Watches.EndHandlers(previous.Id);
        Watches.SetPolicyWatch(null);
        previous?.Retire();
    }

    static void ClearCombatPreparation(AgentScript.Reactions owner = null)
    {
        lock (combatPreparationGate)
        {
            var previous = combatPreparation;
            if (previous == null || owner != null && !ReferenceEquals(previous.Owner, owner)) return;
            combatPreparation = null;
            previous.Lifetime.Cancel();
            _ = previous.Work.ContinueWith(_ => previous.Lifetime.Dispose(), TaskScheduler.Default);
        }
    }

    internal static JsonObject PrepareCombatReaction(JsonObject args, CancellationToken root)
    {
        root.ThrowIfCancellationRequested();
        string key = ActionTasks.NodeContext.Value + ":" + args["combat_candidate"]?["context"]
            + ":" + args["combat_candidate"]?["plan_id"];
        lock (combatPreparationGate)
        {
            var previous = combatPreparation;
            if (previous != null)
            {
                if (!previous.Work.IsCompleted)
                {
                    if (previous.Key != key) previous.Lifetime.Cancel();
                    return new JsonObject { ["status"] = "combat_preparing" };
                }
                combatPreparation = null;
                try
                {
                    if (previous.Key == key)
                    {
                        var result = previous.Work.GetAwaiter().GetResult();
                        DiagLog.Write($"[combat_preparation] status=ready key={key} error={result["error"]}");
                        return result;
                    }
                }
                catch (OperationCanceledException)
                { return new JsonObject { ["error"] = "combat_forecast_replaced" }; }
                finally { previous.Lifetime.Dispose(); }
            }
            var lifetime = CancellationTokenSource.CreateLinkedTokenSource(root, AgentScript.ReactionCancellation.Value);
            var work = CombatForecast.Refresh(args.DeepClone().AsObject(), () => CombatAssessment(25), lifetime.Token);
            combatPreparation = new CombatPreparation(key, lifetime, work, AgentScript.CurrentReactions.Value);
            DiagLog.Write($"[combat_preparation] status=pending key={key}");
            _ = work.ContinueWith(_ => Interlocked.Increment(ref combatPreparationVersion),
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new JsonObject { ["status"] = "combat_preparing" };
        }
    }

    static async Task RunTaskPolicy(TaskPolicyInstance policy)
    {
        string savePath = Main.SavePath, world = Main.worldName + ":" + Main.worldID;
        var library = new ScriptLibrary(System.IO.Path.Combine(savePath, "TerraBlindAgent", "programs"));
        try
        {
            policy.Report = await AgentScript.Run("(function(){\n" + policy.Code + "\n})();return tool('__task_policy_wait');", 120,
                (name, args) =>
                {
                    if (name is not ("__task_policy_wait" or "__inventory_maintenance" or "__exploration_opportunity" or "__follow_experience"))
                        NativeAgent.ValidateTool(name, args);
                },
                async (name, args, token) =>
                {
                    using var dispatch = CancellationTokenSource.CreateLinkedTokenSource(token, AgentScript.ReactionCancellation.Value);
                    token = dispatch.Token;
                    var scope = AgentScript.CurrentReactions.Value;
                    if (name == "__task_policy_wait")
                    {
                        if (scope.Kinds.Length == 0) throw new InvalidOperationException("任务策略需要通过on注册事件处理。");
                        policy.Reactions = scope; policy.Ready.TrySetResult(true);
                        await Task.Delay(Timeout.Infinite, token);
                        return "{}";
                    }
                    if (name == "__inventory_maintenance")
                        return "{}";
                    if (name == "__exploration_opportunity")
                    {
                        if (!scope.Handling) throw new InvalidOperationException("Opportunity execution requires an active task policy event.");
                        return await NativeAgent.OnMain(() => !ReferenceEquals(taskPolicy, policy) ? "{}"
                            : (args["id"]?.ToString() is string id ? ExplorationOpportunities.Finish(id, args["result"])
                                : ExplorationOpportunities.Take(scope)).ToJsonString(), token);
                    }
                    if (name == "watch")
                    {
                        var validation = new AgentWatch(); validation.Configure(args);
                        policy.Watch = (JsonObject)args.DeepClone();
                        if (ReferenceEquals(taskPolicy, policy))
                            await NativeAgent.OnMain(() => { RestoreTaskPolicyWatch(); return true; }, token);
                        return validation.Snapshot().ToJsonString();
                    }
                    if (!scope.Handling)
                    {
                        if (!AgentScript.PreparationOnly("tool(" + JsonValue.Create(name).ToJsonString() + ",{});"))
                            throw new InvalidOperationException("策略初始化阶段只注册on、设置watch和读取资料；动作写在事件处理函数中。");
                        return await Execute(name, args, token);
                    }
                    if (name == "__follow_experience")
                    {
                        try { return library.FollowExperience(args).ToJsonString(); }
                        catch (Exception error) { DiagLog.Write("[follow_motion] experience unavailable: " + error.Message); }
                        return "{}";
                    }
                    return await ExecuteScriptTool(name, args, token, token);
                }, _ => Task.CompletedTask, policy.Lifetime.Token, programs: policy.Programs,
                onResult: report =>
                {
                    policy.Report = report;
                    if (report["skill_calls"] is not JsonArray { Count: > 0 } calls) return;
                    var remaining = calls.Where(c => c["motion_replay"] == null && c["motion"] == null || c["status"]?.ToString() != "returned");
                    library.RecordCalls(new JsonArray(remaining.Select(c => c.DeepClone()).ToArray()), world);
                },
                onMotionReturn: call =>
                {
                    try { library.RecordCalls(new JsonArray(call.DeepClone()), world); }
                    catch (Exception error) { DiagLog.Write("[follow_motion] save failed: " + error.Message); }
                });
        }
        catch (OperationCanceledException) when (policy.Lifetime.IsCancellationRequested) { }
        catch (Exception error)
        {
            policy.Report = new JsonObject { ["error"] = "task_policy_failed", ["detail"] = error.Message };
            if (!ReferenceEquals(taskPolicy, policy)) return;
            await NativeAgent.OnMain(() =>
            {
                if (ReferenceEquals(taskPolicy, policy))
                {
                    Watches.EndHandlers(policy.Id); Watches.SetPolicyWatch(null);
                    Watches.Request("task_policy_failed", policy.Report);
                }
                return true;
            }, policy.Lifetime.Token);
        }
    }

    static async Task<JsonObject> ManageTaskPolicy(JsonObject args, CancellationToken token)
    {
        string operation = Text(args, "operation");
        if (operation == "get") return await NativeAgent.OnMain(() => TaskPolicyStatus(true), token);
        int expected = Int(args, "expected_revision", -1);
        int epoch = await NativeAgent.OnMain(() =>
        {
            if (expected != taskPolicyRevision) throw new InvalidOperationException("任务策略版本已改变，请先读取task_policy get。");
            return taskPolicyEpoch;
        }, token);
        if (operation == "clear") return await NativeAgent.OnMain(() =>
        {
            if (expected != taskPolicyRevision || epoch != taskPolicyEpoch)
                throw new InvalidOperationException("任务或策略版本已改变，请重新读取。");
            ClearTaskPolicy(); return TaskPolicyStatus();
        }, token);
        if (operation is not ("set" or "patch" or "reload")) throw new ArgumentException("operation需要get/set/patch/reload/clear。");
        bool reload = operation == "reload";
        bool keepAlive = args["keep_alive"]?.GetValue<bool>() ?? false;
        string code = Text(args, "code");
        if (reload)
        {
            if (args.ContainsKey("code") || args.ContainsKey("keep_alive") || args.ContainsKey("old_text") || args.ContainsKey("new_text"))
                throw new ArgumentException("reload只接受expected_revision，修改源码请用set或patch。");
            (code, keepAlive) = await NativeAgent.OnMain(() =>
            {
                var current = taskPolicy ?? throw new InvalidOperationException("没有可重载的任务策略。");
                return (current.Code, current.KeepAlive);
            }, token);
        }
        if (operation == "patch")
        {
            keepAlive = args["keep_alive"]?.GetValue<bool>() ?? await NativeAgent.OnMain(() => taskPolicy?.KeepAlive == true, token);
            string oldText = Text(args, "old_text"), newText = args["new_text"]?.GetValue<string>();
            if (oldText.Length == 0 || newText == null) throw new ArgumentException("patch需要非空old_text和new_text。");
            code = await NativeAgent.OnMain(() =>
            {
                if (expected != taskPolicyRevision || epoch != taskPolicyEpoch)
                    throw new InvalidOperationException("任务或策略版本已改变，请重新读取。");
                string previous = taskPolicy?.Code;
                int start = previous?.IndexOf(oldText, StringComparison.Ordinal) ?? -1;
                if (start < 0 || previous.IndexOf(oldText, start + 1, StringComparison.Ordinal) >= 0)
                    throw new ArgumentException("task_policy_patch_not_unique：old_text须在当前源码中恰好匹配一次。");
                return previous[..start] + newText + previous[(start + oldText.Length)..];
            }, token);
        }
        if (string.IsNullOrWhiteSpace(code) || code.Length > 15000) throw new ArgumentException("策略code需要1..15000字符。");
        string savePath = await NativeAgent.OnMain(() => Main.SavePath, token);
        var programs = new ScriptLibrary(System.IO.Path.Combine(savePath, "TerraBlindAgent", "programs")).Callable();
        var unchanged = await NativeAgent.OnMain(() =>
        {
            if (expected != taskPolicyRevision || epoch != taskPolicyEpoch)
                throw new InvalidOperationException("任务或策略版本已改变，请重新读取。");
            var current = taskPolicy;
            if (current?.Code != code || current.Reactions?.Active != true || current.KeepAlive != keepAlive
                || !JsonNode.DeepEquals(current.Programs, programs)) return null;
            var status = TaskPolicyStatus(includeSkills: reload); status["unchanged"] = true; return status;
        }, token);
        if (unchanged != null) return unchanged;
        var candidate = new TaskPolicyInstance { Code = code, KeepAlive = keepAlive, Programs = programs };
        candidate.Worker = RunTaskPolicy(candidate);
        try
        {
            await Task.WhenAny(candidate.Ready.Task, candidate.Worker).WaitAsync(token);
            if (!candidate.Ready.Task.IsCompletedSuccessfully)
            {
                await candidate.Worker;
                throw new InvalidOperationException("任务策略初始化失败：" + candidate.Report?.ToJsonString());
            }
            return await NativeAgent.OnMain(() =>
            {
                if (expected != taskPolicyRevision || epoch != taskPolicyEpoch)
                    throw new InvalidOperationException("任务或策略版本已改变，候选策略未启用。");
                if (keepAlive && !candidate.Reactions.Has("tick"))
                    throw new InvalidOperationException("keep_alive需要注册tick处理器。");
                var previous = taskPolicy;
                if (previous != null) Watches.EndHandlers(previous.Id);
                taskPolicy = candidate; taskPolicyRevision++;
                RestoreTaskPolicyWatch();
                previous?.Retire();
                return TaskPolicyStatus(includeSkills: reload);
            }, token);
        }
        catch { candidate.Retire(); throw; }
    }
    sealed class ActorExecution
    {
        public readonly AgentTaskPlan Plan = new();
        public readonly Dictionary<string, ScriptProgress> Workflows = new();
        public readonly AgentWatch Watches = new(AssessNotice);
        public readonly AgentRecovery Recovery = new();
        public readonly AgentControlPolicy Control = new(() => housingAreas);
        public readonly AgentControlSession ControlSession;
        public readonly ActionTasks Actions = CreateActions();
        public readonly ScriptDecisionChannels Decisions = new();

        public ActorExecution() => ControlSession = new(Control);
    }

    static readonly HostedAgentState<ActorExecution> executions = new();
    static ActorExecution Execution => executions.For(NativeAgent.TaskActor);
    internal static AgentTaskPlan Plan => Execution.Plan;
    internal static Dictionary<string, ScriptProgress> Workflows => Execution.Workflows;
    static HashSet<string> continuedActions => BotState.continuedActions;
    static Dictionary<string, string> recoveredActions => BotState.recoveredActions;
    static Dictionary<string, int> deferredNodes => BotState.deferredNodes;
    static ref Task continuation => ref BotState.continuation;
    static ref int executingScripts => ref BotState.executingScripts;
    static ref int actionScripts => ref BotState.actionScripts;
    internal static bool HasRunningScriptOrAction => Actions.HasActive || ControlSession.PrimaryActive
        || !continuation.IsCompleted || Volatile.Read(ref executingScripts) > 0;
    static readonly AsyncLocal<(string Id, ScriptProgress Progress)?> recoveryContext = new();
    static readonly AsyncLocal<bool> preparedDispatch = new();
    static ref string pendingNode => ref BotState.pendingNode;
    static ref (JsonObject Report, JsonObject Args, int Revision, CancellationToken Token)? recoveryReplacement => ref BotState.recoveryReplacement;
    internal static ref JsonObject LastContinuation => ref BotState.LastContinuation;
    sealed record PreparedFollowup(string ActionKey, string Node, string Revision, string Code, string OnFailure, long PublishedAt);
    static ref PreparedFollowup preparedFollowup => ref BotState.preparedFollowup;
    static ref (string Attempt, bool CleanHandoff, bool RecoverableFailure) lastInlineHandoff => ref BotState.lastInlineHandoff;
    static ref int uncoveredActionFrames => ref BotState.uncoveredActionFrames;
    static ref int consecutiveUncoveredActionFrames => ref BotState.consecutiveUncoveredActionFrames;
    static ref int longestUncoveredActionRun => ref BotState.longestUncoveredActionRun;
    static ref ulong? lastAuditedActionFrame => ref BotState.lastAuditedActionFrame;
    static ref long? lastActionFrameAt => ref BotState.lastActionFrameAt;
    static ref bool lastActionFrameOpening => ref BotState.lastActionFrameOpening;
    static ref long? actionGapStartedAt => ref BotState.actionGapStartedAt;
    static ref bool actionGapOverOneSecond => ref BotState.actionGapOverOneSecond;
    static ref bool actionGapOverBudget => ref BotState.actionGapOverBudget;
    static ref int actionGapsOverOneSecond => ref BotState.actionGapsOverOneSecond;
    static ref int actionGapsOverTwoSeconds => ref BotState.actionGapsOverTwoSeconds;
    static ref double longestActionGapMs => ref BotState.longestActionGapMs;
    static ref long gapPreviousEnd => ref BotState.gapPreviousEnd;
    static ref long gapNextReady => ref BotState.gapNextReady;
    static ref long gapNextDispatch => ref BotState.gapNextDispatch;
    static ref long gapNextStart => ref BotState.gapNextStart;
    static ref bool previousFrameComputingRoute => ref BotState.previousFrameComputingRoute;
    static ref bool previousFrameAwaitingModel => ref BotState.previousFrameAwaitingModel;
    static ref long gapModelTicks => ref BotState.gapModelTicks;
    static ref long gapRouteTicks => ref BotState.gapRouteTicks;
    static ref long gapMissingFrameTicks => ref BotState.gapMissingFrameTicks;
    static ref long closedGapModelTicks => ref BotState.closedGapModelTicks;
    static ref long closedGapRouteTicks => ref BotState.closedGapRouteTicks;
    static ref long closedGapMissingFrameTicks => ref BotState.closedGapMissingFrameTicks;
    static ref double totalLongActionGapMs => ref BotState.totalLongActionGapMs;
    static HashSet<(int, int)> routeChests => BotState.routeChests;
    static Dictionary<(int, int), long> routeChestRetries => BotState.routeChestRetries;
    static ref bool routeLootEnabled => ref BotState.routeLootEnabled;
    internal static ref JsonObject LastRouteLoot => ref BotState.LastRouteLoot;
    const int ChestSurveyTravelTiles = 32;
    const int ChestSurveyInterval = 30;
    static readonly Dictionary<Player, (int Budget, long Tick, List<(Chest Chest, int Cost)> Chests)> chestSurveys = new();

    internal static bool PassingChestEligible(Chest chest)
        => chest != null && WorldGen.InWorld(chest.x, chest.y) && chest.item.Any(i => !i.IsAir)
            && chest != HumanOpenChest()
            && !ControlSession.TargetsChest(chest.x, chest.y) && !Control.InHousing(chest.x, chest.y)
            && !Chest.IsLocked(chest.x, chest.y) && !TreasureGrab.TrapConnected(chest.x, chest.y)
            && Main.tile[chest.x, chest.y].TileType is not (TileID.FakeContainers or TileID.FakeContainers2);

    internal static List<(Chest Chest, int Cost)> SurveyChests(Player player, int travelTiles = ChestSurveyTravelTiles)
    {
        long now = Main.GameUpdateCount;
        int budget = MazeWand.FlatTripH(Math.Max(travelTiles, ChestSurveyTravelTiles));
        if (chestSurveys.TryGetValue(player, out var cached) && cached.Budget == budget
            && now >= cached.Tick && now - cached.Tick < ChestSurveyInterval) return cached.Chests;
        var origin = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
        int radius = budget + Math.Max(Player.tileRangeX, Player.tileRangeY) + 2;
        var nearby = Main.chest.Where(chest => chest != null && WorldGen.InWorld(chest.x, chest.y, 2)
            && Math.Abs(chest.x - origin.Item1) <= radius && Math.Abs(chest.y - origin.Item2) <= radius);
        var reached = new List<(Chest Chest, int Cost)>();
        var approaches = new List<(Chest Chest, (int x, int y) Stand)>();
        foreach (var chest in nearby)
        {
            if (Reach.CanInteract(player, chest.x, chest.y))
            {
                reached.Add((chest, 0));
                continue;
            }
            for (int x = chest.x - Player.tileRangeX; x <= chest.x + Player.tileRangeX + 1; x++)
            for (int y = chest.y - Player.tileRangeY; y <= chest.y + Player.tileRangeY + 1; y++)
            {
                int feetY = (int)MathF.Ceiling(((y + .5f) * 16 + player.height * .5f) / 16) - 1;
                if (Math.Abs(x - origin.Item1) + Math.Abs(feetY - origin.Item2) <= budget)
                    approaches.Add((chest, (x, feetY)));
            }
        }
        if (approaches.Count != 0)
        {
            var stands = MazeWand.OpenResourceApproaches(new[] { origin }, budget,
                approaches.Select(approach => approach.Stand).ToHashSet());
            foreach (var group in approaches.GroupBy(approach => approach.Chest))
            {
                var chest = group.Key;
                var target = new Microsoft.Xna.Framework.Vector2(chest.x * 16 + 16, chest.y * 16 + 16);
                int best = int.MaxValue;
                foreach (var (_, cell) in group)
                    if (stands.TryGetValue(cell, out var route) && route.cost < best
                        && Collision.CanHitLine(new Microsoft.Xna.Framework.Vector2(cell.x * 16 + 8,
                            (cell.y + 1) * 16 - player.height * .5f), 1, 1, target, 1, 1))
                        best = route.cost;
                if (best != int.MaxValue) reached.Add((chest, best));
            }
        }
        reached.Sort((a, b) => a.Cost.CompareTo(b.Cost));
        chestSurveys[player] = (budget, now, reached);
        return reached;
    }

    static JsonArray PassingChestCandidates(Player player, int radius)
    {
        var result = new JsonArray();
        if (!player.active || Main.netMode != Terraria.ID.NetmodeID.SinglePlayer) return result;
        foreach (var (chest, cost) in SurveyChests(player, radius))
            if (PassingChestEligible(chest))
                result.Add(new JsonObject { ["x"] = chest.x, ["y"] = chest.y, ["route_cost"] = cost,
                    ["in_reach"] = Reach.CanInteract(player, chest.x, chest.y) });
        return result;
    }

    internal static void LootPassingChest(bool allowIdle = false)
    {
        if (!Watches.LootChestsInReach)
        { routeLootEnabled = false; return; }
        if (!routeLootEnabled) { routeChests.Clear(); routeChestRetries.Clear(); routeLootEnabled = true; }
        if (!CanLootPassingChest(allowIdle)) return;
        var p = Main.LocalPlayer;
        foreach (var chest in Main.chest)
        {
            if (!PassingChestEligible(chest) || !Reach.CanInteract(p, chest.x, chest.y)
                || routeChests.Contains((chest.x, chest.y))
                || routeChestRetries.TryGetValue((chest.x, chest.y), out long retry) && Main.GameUpdateCount < retry) continue;
            routeChestRetries[(chest.x, chest.y)] = Main.GameUpdateCount + 120L;
            TransferPassingChest(chest);
            return;
        }
    }

    static bool CanLootPassingChest(bool allowIdle)
    {
        var p = Main.LocalPlayer;
        bool canLootWhileIdle = allowIdle && !ControlSession.PrimaryActive && !ActExecutor.IsActive && !RecedingNav.Active
            && !Watches.HasRecoveryBlocker && !Actions.CurrentNodeWork().Paused && p.itemAnimation == 0;
        bool navigating = ControlSession.PrimaryActive && ControlSession.Tool == "nav_to";
        return (Actions.HasPrimaryControl || navigating || canLootWhileIdle) && (Plan.Incomplete || FollowingHuman)
            && Main.netMode == Terraria.ID.NetmodeID.SinglePlayer && !p.dead && !Manual.On
            && p.chest < 0 && !TreasureGrab.IsRunning && !ContactEscapeActive
            && !ControlSession.ProtectFishingSpot(p)
            && ControlAllows(ControlBehavior.Workflow, ControlChannels.ItemUse, delegated: true);
    }

    internal static JsonObject TryLootObservedChest(int x, int y)
    {
        var player = Main.LocalPlayer;
        if (!CanLootPassingChest(allowIdle: true) || player.itemAnimation > 0 || player.itemTime > 0 || player.chest != -1
            || ItemUseCoordinator.IsActive || CombatForecast.ReservesRoutePrefix || StateSpacePlanner.ReservesItemUse
            || ControlSession.OwnsItemUse && ControlSession.Tool != "nav_to"
            || AxisLock.Held(Ax.Use).Length != 0 || !Reach.CanInteract(player, x, y)) return null;
        var chest = Main.chest.FirstOrDefault(c => c != null && c.x == x && c.y == y);
        return PassingChestEligible(chest) ? TransferPassingChest(chest) : null;
    }

    static JsonObject TransferPassingChest(Chest chest)
    {
        var p = Main.LocalPlayer;
        var before = AgentTaskEvidence.ObserveChest(chest.x, chest.y);
        bool inventoryOpen = Main.playerInventory;
        int opened = TreasureGrab.OpenAt(chest.x, chest.y, out string reason);
        bool verified = false;
        try
        {
            if (opened >= 0)
            {
                Terraria.UI.ChestUI.LootAll();
                verified = AgentTaskEvidence.VerifyChest(before);
                reason = !verified ? "no_inventory_transfer" : chest.item.Any(i => !i.IsAir) ? "partial" : "looted";
            }
        }
        finally
        {
            if (opened >= 0) TreasureGrab.CloseChest();
            Main.playerInventory = inventoryOpen;
        }
        LastRouteLoot = new JsonObject { ["x"] = chest.x, ["y"] = chest.y,
            ["outcome"] = reason, ["verified_transfer"] = verified, ["tick"] = (ulong)Main.GameUpdateCount,
            ["route_handle"] = Actions.ActiveHandle };
        if (verified) chestDecisions[(p, chest.x, chest.y)] = ("looted", "verified_transfer", Main.GameUpdateCount);
        DiagLog.Write("[route_loot] " + LastRouteLoot.ToJsonString());
        if (verified && reason == "looted") routeChests.Add((chest.x, chest.y));
        return LastRouteLoot;
    }
    internal static ref JsonObject ExecutionContinuity => ref BotState.ExecutionContinuity;
    static ref ulong? gapStarted => ref BotState.gapStarted;
    static ref long gapTimestamp => ref BotState.gapTimestamp;
    static ref bool gapReported => ref BotState.gapReported;
    static ref bool gapLimitExceeded => ref BotState.gapLimitExceeded;
    static ref bool primaryObserved => ref BotState.primaryObserved;
    const int ExecutionGapLimitMs = 2000;
    internal static bool BossMovementHasControl => Dodge.Enabled && AgentPermissions.Dodge
        && Dodge.OwnsMovement;
    sealed record IdleOption(string Node, string Description, Action<CancellationToken> Start);
    static ref long emptyIdleGap => ref BotState.emptyIdleGap;
    static HashSet<(string Node, int X, int Y)> idleWalks => BotState.idleWalks;
    static HashSet<(int X, int Y)> idleCrystalAttempts => BotState.idleCrystalAttempts;
    static HashSet<(string Node, int Health, int Inventory)> idleCrystalUses => BotState.idleCrystalUses;
    static ref ulong nextIdleCrystalScan => ref BotState.nextIdleCrystalScan;

    internal static void ContinueActionFrame(CancellationToken token, bool allowIdleAction)
    {
        var player = Main.LocalPlayer;
        Watches.ResolveSurvivalNotices(player.dead, player.suffocating);
        ContinuePreparedNode(token);
        if (allowIdleAction) ContinueIdleAction(token);
        ObserveContinuity();
    }

    internal static void AuditActionFrame(bool actionApplied, bool computingRoute, bool firstModelCall, long? timestamp = null,
        bool awaitingModel = false)
    {
        ulong tick = Main.GameUpdateCount;
        if (lastAuditedActionFrame == tick) return;
        lastAuditedActionFrame = tick;
        long now = timestamp ?? Stopwatch.GetTimestamp();
        if (lastActionFrameAt is long previous && !lastActionFrameOpening && !firstModelCall
            && Stopwatch.GetElapsedTime(previous, now).TotalMilliseconds > 1000)
            actionGapStartedAt ??= previous;
        if (actionGapStartedAt is long start && lastActionFrameAt is long last && now > last)
        {
            long span = now - Math.Max(start, last);
            if (now - last > Stopwatch.Frequency) gapMissingFrameTicks += span;
            else if (previousFrameComputingRoute) gapRouteTicks += span;
            else if (previousFrameAwaitingModel) gapModelTicks += span;
        }
        lastActionFrameAt = now;
        lastActionFrameOpening = firstModelCall;
        previousFrameComputingRoute = computingRoute;
        previousFrameAwaitingModel = awaitingModel;
        if (actionGapStartedAt is long started)
        {
            double elapsed = Stopwatch.GetElapsedTime(started, now).TotalMilliseconds;
            longestActionGapMs = Math.Max(longestActionGapMs, elapsed);
            if (!actionGapOverOneSecond && elapsed > 1000)
            {
                actionGapOverOneSecond = true;
                actionGapsOverOneSecond++;
            }
            if (!actionGapOverBudget && elapsed > ExecutionGapLimitMs)
            {
                actionGapOverBudget = true;
                actionGapsOverTwoSeconds++;
                DiagLog.Write($"[action_gap_over_2s] tick={tick} elapsed_ms={elapsed:0} node={Plan.Snapshot()["current_step"]}"
                    + $" handle={Actions.PrimaryHandle} route_computing={computingRoute} status={NativeAgent.Status} model_phase={NativeAgent.ModelPhase}");
            }
        }
        if (actionApplied || firstModelCall)
        {
            if (actionGapOverBudget && actionGapStartedAt is long gapStart)
            {
                double duration = Stopwatch.GetElapsedTime(gapStart, now).TotalMilliseconds;
                totalLongActionGapMs += duration;
                closedGapModelTicks += gapModelTicks;
                closedGapRouteTicks += gapRouteTicks;
                closedGapMissingFrameTicks += gapMissingFrameTicks;
                RecordGapHandoff();
                DiagLog.Write("[action_gap_handoff] " + new JsonObject
                {
                    ["tick"] = tick, ["elapsed_ms"] = Math.Round(duration),
                    ["awaiting_model_ms"] = Math.Round(GapMilliseconds(gapModelTicks)),
                    ["computing_route_ms"] = Math.Round(GapMilliseconds(gapRouteTicks)),
                    ["frame_sample_gap_ms"] = Math.Round(GapMilliseconds(gapMissingFrameTicks)),
                    ["other_ms"] = Math.Round(Math.Max(0, duration - GapMilliseconds(gapModelTicks + gapRouteTicks + gapMissingFrameTicks))),
                    ["previous_action_end_at"] = TimePoint(gapPreviousEnd),
                    ["successor_ready_at"] = TimePoint(gapNextReady),
                    ["successor_dispatched_at"] = TimePoint(gapNextDispatch),
                    ["successor_execution_started_at"] = TimePoint(gapNextStart),
                    ["first_effect_at"] = actionApplied ? TimePoint(now) : null,
                    ["clock_ticks_per_second"] = Stopwatch.Frequency,
                    ["node"] = Plan.CurrentNodeId, ["handle"] = Actions.PrimaryHandle,
                    ["outcome"] = actionApplied ? "action_applied" : "opening_model_call"
                });
                DiagLog.Write($"[action_gap_end] tick={tick} elapsed_ms={duration:0}"
                    + $" node={Plan.CurrentNodeId} handle={Actions.PrimaryHandle} status={NativeAgent.Status}");
            }
            actionGapStartedAt = null;
            gapModelTicks = gapRouteTicks = gapMissingFrameTicks = 0;
            gapPreviousEnd = gapNextReady = gapNextDispatch = gapNextStart = 0;
            actionGapOverOneSecond = actionGapOverBudget = false;
            consecutiveUncoveredActionFrames = 0;
            return;
        }
        actionGapStartedAt ??= now;
        uncoveredActionFrames++;
        if (++consecutiveUncoveredActionFrames == 1)
        {
            gapPreviousEnd = Actions.LastPrimaryEnd();
            DiagLog.Write($"[action_frame_gap] tick={tick} node={Plan.Snapshot()["current_step"]} "
                + $"handle={Actions.PrimaryHandle} reason={ExecutionContinuity?["reason"] ?? ExecutionContinuity?["status"] ?? "no_executable_action"}"
                + $" continuation={LastContinuation?["status"]} nav_stop={RecedingNav.LastStop} route_computing={computingRoute}");
        }
        RecordGapHandoff();
        longestUncoveredActionRun = Math.Max(longestUncoveredActionRun, consecutiveUncoveredActionFrames);
    }

    static JsonNode TimePoint(long timestamp) => timestamp > 0 ? JsonValue.Create(timestamp) : null;
    static double GapMilliseconds(long ticks) => 1000.0 * ticks / Stopwatch.Frequency;

    static void RecordGapHandoff()
    {
        var (ready, dispatched, started) = Actions.PrimaryTiming();
        if (dispatched == 0 || dispatched < actionGapStartedAt) return;
        if (dispatched != gapNextDispatch)
        {
            gapNextReady = ready;
            gapNextStart = 0;
        }
        gapNextDispatch = dispatched;
        if (ready > 0) gapNextReady = ready;
        if (started > 0) gapNextStart = started;
    }

    internal static JsonObject ActionFrameAudit() => new()
    {
        ["uncovered_frames"] = uncoveredActionFrames, ["longest_gap_frames"] = longestUncoveredActionRun,
        ["gaps_over_1s"] = actionGapsOverOneSecond, ["gaps_over_2s"] = actionGapsOverTwoSeconds,
        ["longest_gap_ms"] = Math.Round(longestActionGapMs),
        ["long_gaps_total_ms"] = Math.Round(totalLongActionGapMs
            + (actionGapOverBudget && actionGapStartedAt is long start && lastActionFrameAt is long end
                ? GapMilliseconds(end - start) : 0)),
        ["closed_long_gaps_total_ms"] = Math.Round(totalLongActionGapMs),
        ["closed_long_gaps_awaiting_model_ms"] = Math.Round(GapMilliseconds(closedGapModelTicks)),
        ["closed_long_gaps_computing_route_ms"] = Math.Round(GapMilliseconds(closedGapRouteTicks)),
        ["closed_long_gaps_frame_sample_gap_ms"] = Math.Round(GapMilliseconds(closedGapMissingFrameTicks)),
        ["closed_long_gaps_other_ms"] = Math.Round(Math.Max(0, totalLongActionGapMs
            - GapMilliseconds(closedGapModelTicks + closedGapRouteTicks + closedGapMissingFrameTicks)))
    };

    internal static bool CanPrepareDuringAction()
    {
        if (!ControlSession.PrimaryActive) return false;
        if (!RecedingNav.Active && ControlSession.Tool != "nav_to") return true;
        var velocity = Main.LocalPlayer.velocity;
        return Math.Abs(velocity.X) + Math.Abs(velocity.Y) >= .15f;
    }

    internal static string PreparationContext(string attempt, string node)
    {
        if (attempt == null || string.IsNullOrEmpty(node)) return attempt;
        var preparing = Plan.PreparationNodes(node, AgentTaskEvidence.Measure);
        return "node:" + node + ":" + Plan.ExecutionRevision(node) + ":"
            + string.Join(",", preparing.Select(id => id + ":" + Plan.ExecutionRevision(id.ToString())));
    }

    internal static string ActionAttempt(JsonNode action) => action?["handle"]?.ToString() is string handle
        ? handle + ":" + action["attempt"] : null;

    internal static string FollowupKey(JsonNode action) => action?["script_invocation"]?.GetValue<long>() is > 0 and var invocation
        ? "script:" + invocation : ActionAttempt(action);

    internal static string StepVersion(JsonNode step) => step == null ? null
        : step["workflow"] + ":" + Plan.ExecutionRevision(step["id"].ToString()) + ":"
            + ((step["condition_corrections"] as JsonArray)?.Count ?? 0);

    internal static JsonObject StageActionFollowup(string actionKey, string node, string revision, JsonObject answer)
    {
        string ReadScript(string key) => answer?[key] is JsonValue value && value.TryGetValue<string>(out var source)
            && source.Length <= 10000 && AgentScript.ContainsInput(source) ? source : null;
        string code = ReadScript("script"), onFailure = ReadScript("on_failure");
        if (code == null && onFailure == null) return new JsonObject();
        var action = Actions.HasPrimaryControl ? Actions.RunningPrimary() : Actions.LatestFinishedPrimary();
        if (FollowupKey(action) != actionKey || action?["task_node"]?.ToString() != node || Actions.HasQueuedSuccessor)
            return new JsonObject();
        var step = Plan.Snapshot()["steps"].AsArray().FirstOrDefault(n => n["id"].ToString() == node);
        if (step == null || step["status"]?.ToString() == "completed" || StepVersion(step) != revision)
            return new JsonObject();
        if (step["script"]?.ToString().Trim() == code?.Trim()) code = null;
        if (code == null && onFailure == null) return new JsonObject();
        preparedFollowup = new PreparedFollowup(actionKey, node, revision, code, onFailure, Stopwatch.GetTimestamp());
        return new JsonObject { ["prepared_followup"] = node, ["after_attempt"] = ActionAttempt(action),
            ["has_failure_branch"] = onFailure != null };
    }

    static bool RecordInlineHandoff(long invocation, JsonObject receipt)
    {
        var action = Actions.LatestFinishedPrimary(invocation);
        if (action == null) return false;
        var value = receipt["value"] as JsonObject;
        lastInlineHandoff = (ActionAttempt(action), action["status"]?.ToString() == "completed"
            && Bool(receipt, "ok") && Bool(receipt, "input_effects") && receipt["failure"] == null
            && (PlainHandoff(value) || ExplicitContinuation(value) || FinishedActionNeedsContinuation(receipt)),
            action["status"]?.ToString() == "failed" && RecoverableFollowupFailure(receipt));
        return preparedFollowup is { } staged && staged.ActionKey == FollowupKey(action)
            && (lastInlineHandoff.CleanHandoff && staged.Code != null
                || lastInlineHandoff.RecoverableFailure && staged.OnFailure != null);
    }

    static bool RecoverableFollowupFailure(JsonNode result)
    {
        if (result is not JsonObject receipt || (receipt["value"] as JsonObject)?["wake"] != null
            || receipt["error"]?.ToString() is "interrupted_by_death" or "script_interrupted")
            return false;
        var evidence = (receipt["failure"] as JsonObject)?["evidence"] as JsonObject ?? receipt;
        var lastResult = (evidence["last_result"] as JsonObject)?["result"] as JsonObject;
        var navigation = evidence["navigation"] as JsonObject ?? lastResult?["navigation"] as JsonObject ?? evidence;
        return ActionTasks.SourceExhausted(evidence?["outcome"]?.ToString())
            || navigation?["outcome"]?.ToString() is "no_route" or "no_progress" or "navigation_no_progress"
            || navigation?["error"]?.ToString() == "early_underground_desert_destination"
            || navigation?["error"]?.ToString() == "navigation_near_trap"
                && navigation["trap_tiles"] is JsonArray { Count: > 0 } traps
                && traps.All(tile => tile?["kind"]?.ToString() == "overhead_boulder");
    }

    static bool PlainHandoff(JsonObject value) => value?["status"]?.ToString() == "yield"
        && (value["wake"] == null || value["wake"] is JsonObject wake && Bool(wake, "host_yield")
            && wake["reason"]?.ToString() == "timed_wait_without_action"
            && wake["events"] is null or JsonArray { Count: 0 })
        && (value["blocked"] == null || value["completed"] != null
            && value["blocked"] is JsonValue blocked && blocked.TryGetValue<string>(out string outcome) && outcome == "done")
        && value["reason"] == null && value["error"] == null
        && (value["outcome"] == null || value["outcome"]?.ToString() == "done")
        && value["ok"] == null && value["done"] == null && value["continue_after"] == null && value["handle"] == null;

    static bool ReturnedToolCompletion(JsonObject value)
    {
        if (value == null || !UnblockedHandoff(value)) return false;
        string outcome = value["outcome"]?.ToString();
        bool done = value["done"] is JsonValue flag && flag.TryGetValue<bool>(out bool reached) && reached;
        return (done || outcome == "done") && outcome is null or "done"
            && value["status"]?.ToString() is null or "done" or "completed"
            && value["done"]?.ToString() != "false" && value["ok"]?.ToString() != "false";
    }

    internal static bool FinishedActionNeedsContinuation(JsonObject receipt)
    {
        var value = receipt?["value"] as JsonObject;
        if (value == null || !Bool(receipt, "input_effects") || receipt["failure"] != null) return false;
        if (ReturnedToolCompletion(value)) return true;
        if (!UnblockedHandoff(value) || value["status"]?.ToString() is not (null or "done" or "completed")
            || value["ok"]?.ToString() == "false" || value["done"]?.ToString() == "false") return false;
        bool Called(string tool) => receipt["tool_counts"]?[tool]?.GetValue<int>() > 0;
        bool Positive(string field) => value[field] is JsonValue quantity
            && quantity.TryGetValue<int>(out int count) && count > 0;
        string outcome = Text(value, "outcome");
        if (outcome == "removed" && (Called("mine") || Called("use_item"))) return true;
        if (Called("use_item") && Bool(value, "verified")
            && (outcome == "shaped" || outcome == "consumed" && Positive("consumed"))) return true;
        if (value["ok"] is not JsonValue success || !success.TryGetValue<bool>(out bool ok) || !ok) return false;
        return (Called("gather") && outcome == "enough")
            || (Called("craft_to_slot") && Positive("deposited"))
            || (Called("craft_into_inventory") && Positive("crafted"));
    }

    static bool ExplicitContinuation(JsonObject value) => value?["status"]?.ToString() == "continue"
        && UnblockedHandoff(value) && value["ok"]?.ToString() != "false"
        && value["done"]?.ToString() != "false"
        && value["outcome"]?.ToString() is null or "done";

    static bool RequiresContinuousGoal => NativeAgent.ContinuousGoalActive;

    static JsonObject WithUpcomingPreparation(JsonObject receipt, string owner = null)
    {
        if (!RequiresContinuousGoal || !Plan.RequiresNodeExecution) return receipt;
        var nodes = Plan.PreparationNodes(owner ?? Actions.ActiveNode ?? Plan.CurrentNodeId,
            AgentTaskEvidence.Measure, prefetchFollowing: true);
        if (nodes.Count > 0)
            receipt["prepare_before_handoff"] = new JsonObject
            {
                ["nodes"] = nodes,
                ["needs_primary"] = new JsonArray(nodes.Where(node => Plan.NeedsPreparation(node.ToString(), AgentTaskEvidence.Measure))
                    .Select(node => node.DeepClone()).ToArray()),
                ["expected_revision"] = Plan.Revision,
                ["instruction"] = "Keep the current action running. First publish missing conditions or primary scripts for needs_primary. Other listed nodes only need optional recovery. A prepared primary can hand off after verified prerequisites."
            };
        return receipt;
    }

    internal static void ValidateGoalActionNode(JsonObject node, JsonObject previous = null)
    {
        if (!AgentScript.ContainsInput((node["script"] ?? previous?["script"])?.ToString()))
            throw new ArgumentException($"action_handoff_required: 节点 {node["id"]} 需要可执行的 script。");
    }

    internal static bool HasGoalActionPolicy(JsonObject node, JsonObject previous = null)
    {
        string script = (node["script"] ?? previous?["script"])?.ToString();
        string fallback = (node["on_failure"] ?? previous?["on_failure"])?.ToString();
        return !string.IsNullOrWhiteSpace(script) && AgentScript.ContainsInput(script)
            && !string.IsNullOrWhiteSpace(fallback) && AgentScript.ContainsInput(fallback);
    }

    static bool UnblockedHandoff(JsonObject value) => value?["wake"] == null && value?["blocked"] == null && value?["error"] == null
        && (value?["reason"] == null || value["outcome"]?.ToString() == "done") && value?["continue_after"] == null && value?["handle"] == null;


    internal static void ObserveContinuity(long? timestamp = null)
    {
        var last = Actions.LatestPrimary();
        if (last == null) return;
        long now = timestamp ?? Stopwatch.GetTimestamp();
        bool scriptOwnsInput = Actions.HasPrimaryControl && last["tool"]?.ToString() == "run_script";
        var p = Main.LocalPlayer;
        bool bossMoving = BossMovementHasControl && !Manual.On && Math.Abs(p.velocity.X) + Math.Abs(p.velocity.Y) > .15f;
        bool localRecoveryMoving = ActExecutor.IsActive && !Manual.On && Math.Abs(p.velocity.X) + Math.Abs(p.velocity.Y) > .15f;
        if (ControlSession.PrimaryActive || Actions.HasPrimaryControl && !scriptOwnsInput || bossMoving || localRecoveryMoving || !Plan.Incomplete || p.dead)
        {
            if (!Main.LocalPlayer.dead && (gapStarted != null || LastContinuation?["status"]?.ToString() == "execution_gap"))
            {
                string resolved = Plan.Incomplete ? "execution_resumed" : "task_completed";
                Watches.ResolveExecutionGap(resolved, Actions.ActiveNode ?? (localRecoveryMoving ? LastContinuation?["task_node"]?.ToString() : null));
                if (LastContinuation?["status"]?.ToString() == "execution_gap")
                {
                    LastContinuation["status"] = resolved;
                    LastContinuation["resolved_tick"] = Main.GameUpdateCount;
                }
            }
            if (gapStarted is ulong began && Stopwatch.GetElapsedTime(gapTimestamp, now).TotalMilliseconds > ExecutionGapLimitMs)
                DiagLog.Write($"[execution_gap_end] frames={Main.GameUpdateCount - began} elapsed_ms={Stopwatch.GetElapsedTime(gapTimestamp, now).TotalMilliseconds:0} handle={Actions.ActiveHandle}");
            gapStarted = null;
            gapReported = gapLimitExceeded = false;
            primaryObserved |= ControlSession.PrimaryActive || Actions.HasPrimaryControl && !scriptOwnsInput || bossMoving || localRecoveryMoving;
            ExecutionContinuity = new JsonObject { ["status"] = Main.LocalPlayer.dead ? "waiting_respawn"
                : !Plan.Incomplete ? "completed" : "executing", ["active_handle"] = Actions.ActiveHandle };
            if (bossMoving) ExecutionContinuity["movement_owner"] = "boss_dodge";
            if (localRecoveryMoving && !bossMoving && !ControlSession.PrimaryActive) ExecutionContinuity["movement_owner"] = "native_act";
            return;
        }
        if (gapStarted == null)
        {
            gapStarted = Main.GameUpdateCount;
            gapTimestamp = now;
        }
        double elapsedMs = Stopwatch.GetElapsedTime(gapTimestamp, now).TotalMilliseconds;
        bool awaitingPreparation = pendingNode != null && Plan.NeedsPreparation(pendingNode, AgentTaskEvidence.Measure);
        bool dispatching = !continuation.IsCompleted || pendingNode != null && !awaitingPreparation;
        bool scriptRunning = Volatile.Read(ref executingScripts) > 0 || Workflows.Values.Any(w => w.Running);
        bool reviewBlocks = Plan.RequiresNodeExecution ? Watches.BlocksPreparedHandoffFor(Plan.CurrentNodeId) : Watches.HasInterrupting;
        string reason = awaitingPreparation ? "awaiting_preparation"
            : dispatching ? "dispatching_prepared_script" : scriptRunning ? "script_running_without_background_action"
            : reviewBlocks ? "event_review_without_action" : "no_executable_action";
        ExecutionContinuity = new JsonObject { ["status"] = "execution_gap", ["reason"] = reason,
            ["started_tick"] = gapStarted.Value, ["gap_frames"] = Main.GameUpdateCount - gapStarted.Value,
            ["elapsed_ms"] = Math.Round(elapsedMs), ["before_first_action"] = !primaryObserved,
            ["last_handle"] = last["handle"]?.DeepClone(), ["last_tool"] = last["tool"]?.DeepClone(),
            ["last_status"] = last["status"]?.DeepClone(), ["task_node"] = last["task_node"]?.DeepClone(),
            ["current_node"] = Plan.Snapshot()["current_step"]?.DeepClone() };
        bool failed = last["status"]?.ToString() == "failed";
        if (primaryObserved && !gapLimitExceeded && elapsedMs > ExecutionGapLimitMs)
        {
            gapLimitExceeded = true;
            DiagLog.Write("[execution_gap_over_2s] " + ExecutionContinuity.ToJsonString());
        }
        if (!gapReported && !dispatching && !scriptRunning && (failed || elapsedMs > ExecutionGapLimitMs))
        {
            gapReported = true;
            DiagLog.Write("[execution_gap] " + ExecutionContinuity.ToJsonString());
            if (!reviewBlocks) Watches.ExecutionFault(ExecutionContinuity);
        }
    }
    internal static void ContinuePreparedNode(CancellationToken token, bool startReadyWhileIdle = false)
    {
        if (token.IsCancellationRequested || !continuation.IsCompleted || Actions.HasPrimaryControl || ControlSession.PrimaryActive || ActExecutor.IsActive || Volatile.Read(ref actionScripts) > 0
            || !Plan.RequiresNodeExecution || Main.LocalPlayer.dead || ContactEscapeActive) return;
        if (pendingNode != null)
        {
            var pendingPlan = Plan.Snapshot();
            string ready = pendingNode;
            if (recoveryReplacement is { } replacement && ReferenceEquals(replacement.Report, LastContinuation)
                && Text(replacement.Args, "task_node") == ready && Text(replacement.Report, "status") == "replacement_ready")
            {
                if (replacement.Token.IsCancellationRequested || replacement.Revision != Plan.ExecutionRevision(ready)
                    || !pendingPlan["ready_steps"].AsArray().Any(id => id?.ToString() == ready))
                {
                    replacement.Report["status"] = "replacement_superseded";
                    recoveryReplacement = null;
                    pendingNode = null;
                }
                else if (!Manual.On && !Main.gamePaused && !Main.LocalPlayer.suffocating
                    && !Watches.BlocksPreparedHandoffFor(ready) && !Actions.CurrentNodeWork().Paused
                    && Volatile.Read(ref pendingPrimaryActions) == 0)
                {
                    var started = StartBackgroundNode(replacement.Args, replacement.Token);
                    replacement.Report["status"] = "replacement_started";
                    replacement.Report["started_handle"] = started["handle"]?.DeepClone();
                    recoveryReplacement = null;
                    pendingNode = null;
                }
                return;
            }
            var pendingStep = pendingPlan["steps"].AsArray().FirstOrDefault(step => step["id"]?.ToString() == ready);
            if (pendingStep == null || !CanRunPreparedNode(pendingStep) || DeferredNode(pendingStep)
                || Watches.BlocksPreparedHandoffFor(ready) || Plan.NeedsPreparation(ready, AgentTaskEvidence.Measure))
                ready = NextPreparedNode(pendingPlan, allowPreparation: false);
            if (ready == null)
            {
                if (startReadyWhileIdle) StartUntriedReadyNode(token);
                return;
            }
            pendingNode = null;
            if (pendingPlan["ready_steps"].AsArray().Any(n => n?.ToString() == ready))
                StartPreparedNode(ready, LastContinuation?["after_handle"]?.ToString(), token);
            return;
        }
        var action = Actions.LatestFinishedPrimary();
        string handle = action?["handle"]?.ToString(), owner = action?["task_node"]?.ToString();
        string execution = ActionAttempt(action);
        string attempt = execution + ":" + Plan.ExecutionRevision(owner);
        bool followupArrived = preparedFollowup is { } staged && staged.ActionKey == FollowupKey(action) && staged.Node == owner;
        if (handle == null || string.IsNullOrEmpty(owner) || !followupArrived && continuedActions.Contains(attempt))
        {
            if (startReadyWhileIdle) StartUntriedReadyNode(token);
            return;
        }
        var plan = Plan.Snapshot();
        var previous = plan["steps"].AsArray().FirstOrDefault(s => s["id"]?.ToString() == owner);
        if (previous == null) return;
        Workflows.TryGetValue(previous["workflow"]?.ToString() ?? "", out var workflow);
        if (workflow?.Running == true) return;
        if (previous["status"]?.ToString() != "completed" && !plan["ready_steps"].AsArray().Any(n => n?.ToString() == owner)) return;
        bool verified = previous["status"]?.ToString() == "completed"
            || Plan.Advance(owner, AgentTaskEvidence.Measure, preparingHandoff: true)["verified"]?.GetValue<bool>() == true;
        if (!verified && workflow?.HasRevisedDeferredContinuation(previous["script"].ToString()) == true)
        {
            StartUntriedReadyNode(token);
            return;
        }
        if (!verified && DeferredNode(previous))
        {
            if (startReadyWhileIdle) StartUntriedReadyNode(token);
            return;
        }
        bool prepared = !verified && (workflow?.HasPreparedContinuation(previous["script"]?.ToString(), action) == true
            || action["result"]?["resume_saved_node"] is JsonValue resumeSaved && resumeSaved.TryGetValue<bool>(out bool resume) && resume);
        if (followupArrived)
        {
            var nextAction = preparedFollowup;
            if (!verified && !prepared && action["script_invocation"]?.GetValue<long>() > 0 && lastInlineHandoff.Attempt != execution) return;
            bool currentRevision = !verified && (!prepared || FinishedActionNeedsContinuation(action["result"] as JsonObject))
                && nextAction.Revision == StepVersion(previous);
            bool compatible = currentRevision && nextAction.Code != null && FollowupCanRun(action, workflow);
            bool recover = currentRevision && nextAction.OnFailure != null
                && (action["tool"]?.ToString() == "run_script" || action["script_invocation"]?.GetValue<long>() is not > 0
                    ? RecoverableFollowupFailure(action["result"]) : lastInlineHandoff.RecoverableFailure);
            if ((compatible || recover) && (Watches.BlocksPreparedHandoffFor(owner) || Main.LocalPlayer.suffocating))
            {
                StartUntriedReadyNode(token);
                return;
            }
            preparedFollowup = null;
            if (recover)
            {
                continuedActions.Add(attempt);
                Watches.AcknowledgeResult(action);
                StartPreparedNode(owner, handle, token, nextAction.OnFailure, followup: true, preparedAt: nextAction.PublishedAt);
                return;
            }
            if (compatible)
            {
                Plan.Revise(new JsonObject { ["expected_revision"] = plan["revision"].DeepClone(),
                    ["reason"] = "Action completed; use prepared follow-up", ["nodes"] = new JsonArray(new JsonObject
                    { ["id"] = owner, ["script"] = nextAction.Code }) }, AgentTaskEvidence.Measure);
                continuedActions.Add(execution + ":" + Plan.ExecutionRevision(owner));
                Watches.AcknowledgeResult(action);
                StartPreparedNode(owner, handle, token, followup: true, preparedAt: nextAction.PublishedAt);
                return;
            }
            if (continuedActions.Contains(attempt)) return;
        }
        string recovery = previous["on_failure"]?.ToString();
        bool recoveryNeeded = Text(action, "status") == "failed"
            || (action["result"]?["value"] as JsonObject)?["status"]?.ToString() == "review_queued"
            || Text(action, "tool") == "run_script" && action["result"]?["failure"] is JsonObject
                && RecoverableFollowupFailure(action["result"]);
        string recoveryKey = recoveryNeeded ? RecoveryKey(action, owner) : null;
        if (!verified && recoveryNeeded && !string.IsNullOrWhiteSpace(recovery)
            && (!recoveredActions.TryGetValue(recoveryKey, out string recovered) || recovered != recovery))
        {
            if (Watches.BlocksPreparedHandoffFor(owner) || Main.LocalPlayer.suffocating)
            {
                StartUntriedReadyNode(token);
                return;
            }
            recoveredActions[recoveryKey] = recovery;
            continuedActions.Add(attempt);
            StartPreparedNode(owner, handle, token, recovery);
            return;
        }
        continuedActions.Add(attempt);
        bool completedChild = action["tool"]?.ToString() != "run_script" && action["status"]?.ToString() == "completed"
            && workflow is { Yielded: false, ReviewRequested: false };
        if (!verified && !prepared && !completedChild)
        {
            if ((ExplicitContinuation(action["result"]?["value"] as JsonObject)
                    || FinishedActionNeedsContinuation(action["result"] as JsonObject)) && StartUntriedReadyNode(token))
                return;
            if (TryDeferNode(owner, action["result"]) is string sibling)
                StartPreparedNode(sibling, handle, token);
            return;
        }
        if (prepared) Watches.AcknowledgeExecutionStart(owner, Main.LocalPlayer.dead, Main.LocalPlayer.suffocating, Actions.Summary());
        Watches.AcknowledgeCompletion(action, nodeVerified: verified);
        plan = Plan.Snapshot();
        string next = verified ? NextPreparedNode(plan) : owner;
        if (next == null || !plan["ready_steps"].AsArray().Any(n => n?.ToString() == next)) return;
        bool needsPreparation = Plan.NeedsPreparation(next, AgentTaskEvidence.Measure);
        if (Watches.BlocksPreparedHandoffFor(next) || needsPreparation)
        {
            pendingNode = next;
            LastContinuation = new JsonObject { ["after_handle"] = handle, ["task_node"] = next,
                ["status"] = needsPreparation ? "awaiting_preparation" : "waiting_event_review", ["tick"] = Main.GameUpdateCount };
            return;
        }
        StartPreparedNode(next, handle, token);
    }

    static string RecoveryKey(JsonObject action, string node)
    {
        var result = action["result"] as JsonObject;
        var child = result?["failure"] as JsonObject;
        var failure = child?["evidence"] as JsonObject ?? result;
        var player = Main.LocalPlayer;
        return new JsonArray(JsonValue.Create(node), JsonValue.Create(Plan.Progress),
            JsonValue.Create(ActExecutor.OriginCx(player)), JsonValue.Create(ActExecutor.OriginCy(player)),
            (child?["tool"] ?? action["tool"])?.DeepClone(), (child?["args"] ?? action["args"])?.DeepClone(),
            failure?["error"]?.DeepClone(), failure?["outcome"]?.DeepClone(), failure?["reason"]?.DeepClone()).ToJsonString();
    }
    static bool StartUntriedReadyNode(CancellationToken token)
    {
        if (Manual.On || Main.LocalPlayer.suffocating
            || Volatile.Read(ref pendingPrimaryActions) > 0) return false;
        var step = UntriedReadySteps(Plan.Snapshot()).FirstOrDefault();
        if (step == null) return false;
        string id = step["id"].ToString();
        continuedActions.Add("idle:" + id + ":" + StepVersion(step));
        DiagLog.Write($"[dag-ready-dispatch] node={id} revision={Plan.ExecutionRevision(id)}");
        StartPreparedNode(id, null, token, background: true);
        return true;
    }

    static IEnumerable<JsonNode> UntriedReadySteps(JsonObject plan)
    {
        var ready = plan["ready_steps"].AsArray().Select(id => id.ToString()).ToHashSet();
        var actions = Actions.CurrentNodeWork();
        if (actions.Paused) yield break;
        foreach (var step in plan["steps"].AsArray())
        {
            string id = step["id"].ToString(), workflowId = step["workflow"].ToString();
            if (!ready.Contains(id) || Watches.BlocksPreparedHandoffFor(id) || DeferredNode(step) || Plan.NeedsPreparation(id, AgentTaskEvidence.Measure)
                || !AgentScript.ContainsInput(step["script"].ToString())) continue;
            Workflows.TryGetValue(workflowId, out var workflow);
            string source = step["script"].ToString();
            if (workflow?.CanResumeReconciledScript(source) != true
                && (continuedActions.Contains("idle:" + id + ":" + StepVersion(step))
                    || (actions.Started.Contains(id) || workflow != null)
                        && workflow?.HasRevisedDeferredContinuation(source) != true)) continue;
            yield return step;
        }
    }

    internal static void ContinueIdleAction(CancellationToken token)
    {
        var p = Main.LocalPlayer;
        if (token.IsCancellationRequested || !Plan.RequiresNodeExecution || !continuation.IsCompleted
            || Manual.On || !p.active || p.dead || p.suffocating || Main.gamePaused || PvpDuel.Active
            || Actions.HasPrimaryControl || ControlSession.PrimaryActive || Volatile.Read(ref pendingPrimaryActions) > 0
            || Volatile.Read(ref idleInput) != null
            || Volatile.Read(ref actionScripts) > 0 || ContactEscapeActive
            || RecedingNav.Active || ActExecutor.IsActive || FrameProgram.Active || Actions.CurrentNodeWork().Paused
            || BossMovementHasControl || Combat.Enabled && Combat.AimTarget != null) return;
        if (StartUntriedReadyNode(token)) return;
        var plan = Plan.Snapshot();
        var healthNodes = plan["ready_steps"].AsArray().Select(step => step.ToString())
            .OrderByDescending(node => Plan.PassingHealthTarget(node, AgentTaskEvidence.Measure) > p.statLifeMax);
        var option = healthNodes.Select(node => IdleHealthOption(node, p)).FirstOrDefault(candidate => candidate != null)
            ?? IdleWalkOptions(plan, p).FirstOrDefault();
        if (option == null)
        {
            if (gapStarted != null && emptyIdleGap != gapTimestamp)
            {
                emptyIdleGap = gapTimestamp;
                DiagLog.Write($"[idle_action] outcome=no_executable_option gap_tick={gapStarted} node={plan["current_step"]}"
                    + $" last_tool={ExecutionContinuity?["last_tool"]} last_status={ExecutionContinuity?["last_status"]}");
                var work = Actions.CurrentNodeWork();
                foreach (var step in plan["steps"].AsArray().Where(step =>
                    plan["ready_steps"].AsArray().Any(id => id?.ToString() == step["id"]?.ToString())))
                {
                    string id = step["id"].ToString(), workflow = step["workflow"].ToString();
                    var blockers = Watches.PendingForNode(id, recoveryOnly: true)["events"].AsArray()
                        .Select(notice => notice?["kind"]?.ToString());
                    DiagLog.Write($"[idle_node] node={id} paused={work.Paused} started={work.Started.Contains(id)}"
                        + $" workflow={Workflows.ContainsKey(workflow)} deferred={DeferredNode(step)}"
                        + $" needs_preparation={Plan.NeedsPreparation(id, AgentTaskEvidence.Measure)}"
                        + $" contains_input={AgentScript.ContainsInput(step["script"].ToString())}"
                        + $" blockers={string.Join(",", blockers)}");
                }
            }
            return;
        }
        DiagLog.Write($"[idle_action] outcome=dispatched node={option.Node} action={option.Description}");
        option.Start(token);
    }

    static IdleOption IdleHealthOption(string node, Player player)
    {
        if (Watches.BlocksPreparedHandoffFor(node)) return null;
        int goal = Plan.PassingHealthTarget(node, AgentTaskEvidence.Measure);
        if (player.statLifeMax >= 400 || goal <= player.statLifeMax && Plan.ReservesItem(ItemID.LifeCrystal)) return null;
        int targetHealth = Math.Min(400, goal > player.statLifeMax ? goal : player.statLifeMax + 20);
        int inBag = player.inventory.Take(50).Where(i => !i.IsAir && i.type == ItemID.LifeCrystal).Sum(i => i.stack);
        var useKey = (node, player.statLifeMax, inBag);
        PassingCrystal crystal = null;
        if (inBag > 0)
        {
            if (idleCrystalUses.Contains(useKey)) return null;
        }
        else
        {
            if (Main.GameUpdateCount < nextIdleCrystalScan) return null;
            nextIdleCrystalScan = Main.GameUpdateCount + 15;
            bool blocked = false;
            crystal = FindPassingCrystal(player, node, idleCrystalAttempts, arrived: false, ref blocked, idle: true);
            if (crystal == null) return null;
        }
        var config = new JsonObject { ["target_health"] = crystal == null ? targetHealth : Math.Min(targetHealth, player.statLifeMax + 20) };
        if (crystal != null)
            config["gather_args"] = new JsonObject
            {
                ["targets"] = new JsonArray(new JsonObject { ["item_type"] = ItemID.LifeCrystal, ["count"] = 1,
                    ["tile_names"] = new JsonArray("Heart") }),
                ["source_area"] = new JsonObject { ["x"] = crystal.X, ["y"] = crystal.Y, ["width"] = 2, ["height"] = 2 }
            };
        return new IdleOption(node, crystal == null ? "use held life crystals" : $"collect reachable crystal at ({crystal.X},{crystal.Y})", ct =>
        {
            if (crystal == null) idleCrystalUses.Add(useKey);
            else idleCrystalAttempts.Add((crystal.X, crystal.Y));
            string previous = ActionTasks.NodeContext.Value;
            ActionTasks.NodeContext.Value = node;
            try
            {
                string code;
                if (crystal == null)
                {
                    int slot = Array.FindIndex(player.inventory, 0, 50, item => !item.IsAir && item.type == ItemID.LifeCrystal);
                    code = "return tool('use_item'," + new JsonObject { ["slot"] = slot, ["x"] = ActExecutor.OriginCx(player),
                        ["y"] = ActExecutor.OriginCy(player) }.ToJsonString() + ");";
                }
                else code = "return skill('use_life_crystals',0," + config.ToJsonString() + ");";
                Actions.Start("run_script", new JsonObject { ["task_node"] = node, ["workflow"] = "temporary-idle-health-" + Guid.NewGuid().ToString("N"),
                    ["code"] = code }, ct);
            }
            finally { ActionTasks.NodeContext.Value = previous; }
        });
    }

    static IEnumerable<IdleOption> IdleWalkOptions(JsonObject plan, Player player)
    {
        var navigation = Actions.LastFailedApproach();
        if (navigation?["args"] is not JsonObject args || navigation["task_node"]?.ToString() is not string node
            || Watches.BlocksPreparedHandoffFor(node) || !plan["ready_steps"].AsArray().Any(step => step.ToString() == node)) yield break;
        var result = navigation["result"];
        bool gathering = navigation["tool"].ToString() == "gather";
        if (gathering)
        {
            if (result?["outcome"]?.ToString() != "navigation_no_progress"
                || Actions.LatestPrimary()?["handle"]?.ToString() != navigation["handle"].ToString()) yield break;
            var last = result["last_result"];
            result = last?["result"]?["navigation"];
            if ((result?["target"] ?? last?["candidate"]) is not JsonObject destination) yield break;
            args = destination;
        }
        string reason = result?["reason"]?.ToString();
        if (reason is not ("agent_region_forbidden" or "local_escape_search_budget" or "no_progress")
            && result?["outcome"]?.ToString() is not ("no_route" or "no_progress" or "navigation_no_progress")) yield break;
        var target = (Node: node, X: Int(args, "x", -1), Y: Int(args, "y", -1));
        if (!WorldGen.InWorld(target.X, target.Y) || idleWalks.Contains(target)) yield break;
        var from = new Microsoft.Xna.Framework.Vector2(player.position.X, player.position.Y);
        float dx = target.X * 16f + 8 - player.Center.X;
        int heading = dx < 0 ? -1 : 1;
        var foot = (x: ActExecutor.OriginCx(player), y: ActExecutor.OriginCy(player));
        var field = MazeWand.PeekFieldOrNull(target.X, target.Y);
        foreach (int tiles in new[] { heading * 4, heading * 2, -heading * 4, -heading * 2 })
        {
            int distance = Math.Abs(tiles);
            bool progresses = !gathering && Math.Sign(dx) == Math.Sign(tiles) && Math.Abs(dx) >= distance * 16;
            string evidence = $"toward ({target.X},{target.Y})";
            if (field != null && field.TryGetValue(foot, out int before) && field.TryGetValue((foot.x + tiles, foot.y), out int after))
            {
                progresses = after < before;
                evidence += $" with remaining route cost {before} to {after}";
            }
            if (!progresses || !CanWalk()) continue;
            string direction = tiles < 0 ? "left" : "right";
            var input = new JsonObject { ["timeout_frames"] = 75,
                ["steps"] = new JsonArray(new JsonObject { ["keys"] = new JsonArray(direction),
                    ["invariant"] = new JsonObject { ["on_ground"] = true },
                    ["until"] = new JsonObject { ["moved"] = new JsonObject { ["dx"] = tiles, ["dy"] = 0 } } }) };
            yield return new IdleOption(node, $"Walk {distance} tiles {direction} on supported open ground {evidence} after {reason ?? "the blocked route"}.",
                ct =>
                {
                    idleWalks.Add(target);
                    if (gathering)
                    {
                        continuation = WalkAndResumeGather(node, navigation, input, from, tiles, ct);
                        return;
                    }
                    var started = CallOnMain("/act", input, ct);
                    LastContinuation = new JsonObject { ["after_handle"] = navigation["handle"].DeepClone(),
                        ["task_node"] = node, ["status"] = Rejected(started) ? "rejected" : "dispatched",
                        ["tick"] = Main.GameUpdateCount, ["result"] = started };
                });

            bool CanWalk()
            {
                if (Math.Abs(player.position.X - from.X) > 2 || Math.Abs(player.position.Y - from.Y) > 1
                    || Math.Abs(player.velocity.X) > .5f || player.runSlowdown <= 0 || player.itemAnimation > 0
                    || !ControlAllows(ControlBehavior.Navigation, ControlChannels.Movement, delegated: true)
                    || !ControlAllows(ControlBehavior.Direct, ControlChannels.Movement, delegated: true)) return false;
                float speed = player.maxRunSpeed;
                float runway = Math.Max(32, speed * speed / player.runSlowdown + speed * 2) + 4;
                var end = from + new Microsoft.Xna.Framework.Vector2(tiles * 16 + Math.Sign(tiles) * runway, 0);
                if (!VanillaContactRegion.TryWalk(player, end, out _)
                    || !VanillaContactRegion.ConnectedSupport(from, end, player.width, player.height)) return false;
                for (int x = (int)(Math.Min(from.X, end.X) / 16); x <= (int)((Math.Max(from.X, end.X) + player.width) / 16); x++)
                for (int y = (int)(from.Y / 16); y <= (int)((from.Y + player.height) / 16); y++)
                {
                    if (!WorldGen.InWorld(x, y) || Control.ForbiddenAt(ControlBehavior.Navigation, x, y)
                        || Control.ForbiddenAt(ControlBehavior.Direct, x, y)) return false;
                    var tile = Main.tile[x, y];
                    if (tile.LiquidAmount > 0 || tile.HasUnactuatedTile
                        && tile.TileType is TileID.PressurePlates or TileID.WeightedPressurePlate) return false;
                }
                return true;
            }
        }
    }

    static async Task WalkAndResumeGather(string node, JsonObject failure, JsonObject input,
        Microsoft.Xna.Framework.Vector2 start, int tiles, CancellationToken token)
    {
        string handle = failure["handle"].ToString();
        int attempt = Int(failure, "attempt"), revision = Plan.ExecutionRevision(node);
        var report = LastContinuation = new JsonObject { ["after_handle"] = handle, ["task_node"] = node,
            ["status"] = "starting", ["mode"] = "gather_approach_recovery", ["tick"] = Main.GameUpdateCount };
        string caller = ActionTasks.NodeContext.Value;
        ActionTasks.NodeContext.Value = node;
        try
        {
            var result = JsonNode.Parse(await Execute("act", input, token));
            var retry = await NativeAgent.OnMain(() =>
            {
                var player = Main.LocalPlayer;
                var current = Actions.LatestPrimary();
                report["result"] = result;
                float advanced = (player.position.X - start.X) * Math.Sign(tiles);
                if (!ReferenceEquals(LastContinuation, report) || current?["handle"]?.ToString() != handle
                    || current["status"]?.ToString() != "failed" || Int(current, "attempt") != attempt
                    || Plan.ExecutionRevision(node) != revision || Actions.HasPrimaryControl || ControlSession.PrimaryActive)
                { report["status"] = "superseded"; return null; }
                if (result?["outcome"]?.ToString() != "done" || advanced <= (Math.Abs(tiles) - 1) * 16
                    || Math.Abs(player.position.Y - start.Y) > 2 || player.dead || player.suffocating || Manual.On || Main.gamePaused
                    || Watches.BlocksPreparedHandoffFor(node) || !Plan.Snapshot()["ready_steps"].AsArray().Any(id => id?.ToString() == node))
                { ReportExecutionGap(report, "gather_approach_not_verified"); return null; }
                return Actions.Control(handle, "resume", null, token);
            }, token);
            if (retry == null) return;
            var resumed = await retry;
            await NativeAgent.OnMain(() =>
            {
                Watches.Resumed(handle, Int(resumed, "attempt"));
                report["status"] = "resumed";
                return true;
            }, token);
        }
        catch (OperationCanceledException) { }
        catch (Exception error)
        {
            await NativeAgent.OnMain(() =>
            {
                report["error"] = error.Message;
                if (ReferenceEquals(LastContinuation, report)) ReportExecutionGap(report, "gather_approach_recovery_failed");
                return true;
            }, default);
        }
        finally { ActionTasks.NodeContext.Value = caller; }
    }

    static bool FollowupCanRun(JsonObject action, ScriptProgress workflow)
    {
        if (workflow?.Snapshot()["steps"].AsArray().Any(s => s["status"]?.ToString() == "uncertain") == true) return false;
        if (action["tool"]?.ToString() != "run_script")
            return action["script_invocation"]?.GetValue<long>() > 0
                ? lastInlineHandoff.CleanHandoff && lastInlineHandoff.Attempt == ActionAttempt(action)
                : workflow == null && action["status"]?.ToString() == "completed";
        var receipt = action["result"] as JsonObject;
        if (receipt == null || !Bool(receipt, "ok") || !Bool(receipt, "input_effects") || receipt["failure"] != null) return false;
        if (PlainHandoff(receipt["value"] as JsonObject)) return true;
        return UnblockedHandoff(receipt["value"] as JsonObject) && action["status"]?.ToString() == "completed";
    }

    static bool DeferredNode(JsonNode node)
    {
        string workflowId = node["workflow"].ToString();
        Workflows.TryGetValue(workflowId, out var workflow);
        if (workflow?.BlocksAutomaticReplay(node["script"].ToString()) == true) return true;
        if (!deferredNodes.TryGetValue(workflowId, out int deferredRevision)) return false;
        if (workflow?.AwaitingReview == true)
            return !workflow.HasRevisedDeferredContinuation(node["script"].ToString());
        return deferredRevision == Plan.ExecutionRevision(node["id"].ToString());
    }

    internal static JsonObject DeferredRepairEvidence(JsonObject node) => DeferredNode(node)
        && Workflows.TryGetValue(node["workflow"].ToString(), out var workflow) ? workflow.DeferredRepairEvidence() : null;

    static bool CanRunPreparedNode(JsonNode node) => AgentScript.ContainsInput(node["script"].ToString())
        || AgentTaskPlan.ConditionsMet(node.AsObject(), AgentTaskEvidence.Measure);

    static string NextPreparedNode(JsonObject plan, bool allowPreparation = true)
    {
        string current = plan["current_step"]?.ToString();
        var steps = plan["steps"].AsArray();
        if (current == null) return null;
        var currentStep = steps.First(node => node["id"]?.ToString() == current);
        bool deferred = DeferredNode(currentStep);
        if (!deferred && !Watches.BlocksPreparedHandoffFor(current) && !Plan.NeedsPreparation(current, AgentTaskEvidence.Measure)
            && CanRunPreparedNode(currentStep)) return current;
        var ready = plan["ready_steps"].AsArray().Select(node => node.ToString()).ToHashSet();
        string executable = steps.FirstOrDefault(node => ready.Contains(node["id"].ToString())
            && !Watches.BlocksPreparedHandoffFor(node["id"].ToString())
            && !Plan.NeedsPreparation(node["id"].ToString(), AgentTaskEvidence.Measure) && !DeferredNode(node)
            && CanRunPreparedNode(node)
            && (!Workflows.TryGetValue(node["workflow"].ToString(), out var workflow)
                || workflow.HasPreparedContinuation(node["script"].ToString())
                || workflow.CanResumeReconciledScript(node["script"].ToString())
                || workflow.HasRevisedDeferredContinuation(node["script"].ToString())))?["id"]?.ToString();
        return executable ?? (allowPreparation && !deferred ? current : null);
    }

    static string TryDeferNode(string node, JsonNode result)
    {
        if (Main.LocalPlayer.dead || Main.LocalPlayer.suffocating || ContactEscapeActive || Watches.BlocksPreparedHandoffFor(node)
            || result is not JsonObject receipt) return null;
        var value = receipt["value"] as JsonObject ?? receipt;
        bool repeatedFailure = Text(value, "error") == "repeated_failure_blocked";
        bool backgroundReview = ScriptProgress.BackgroundReview(value)
            && (receipt["error"] == null || Text(receipt, "error") == "action_handoff_required");
        bool typed = ScriptProgress.TypedDeferral(value);
        bool deferredHandoff = typed && (ReferenceEquals(receipt, value) || Text(receipt, "error") == "action_handoff_required");
        if (value["wake"] != null || !repeatedFailure
            && (!typed && value["error"] != null || receipt["error"] != null && !backgroundReview && !deferredHandoff)) return null;
        var outcome = ScriptProgress.DeferredPayload(value)["outcome"]?.ToString();
        bool needsReview = outcome == null && Text(value, "status") == "needs_review";
        bool reviewQueued = backgroundReview || Text(value, "status") == "review_queued" && !Bool(receipt, "input_effects");
        if (!repeatedFailure && !needsReview && !reviewQueued && !typed) return null;
        var plan = Plan.Snapshot();
        var blocked = plan["steps"].AsArray().FirstOrDefault(step => step["id"]?.ToString() == node);
        if (blocked == null) return null;
        deferredNodes[blocked["workflow"].ToString()] = Plan.ExecutionRevision(node);
        if (needsReview)
            Watches.ExecutionFault(new JsonObject { ["task_node"] = node, ["reason"] = value["reason"]?.DeepClone() ?? JsonValue.Create("script_requires_review") });
        string next = NextPreparedNode(plan, allowPreparation: false);
        if (next != null && next != node)
            DiagLog.Write($"[dag-node-deferred] node={node} next={next} outcome={outcome}");
        return next == node ? null : next;
    }

    static void StartPreparedNode(string next, string handle, CancellationToken token, string recovery = null,
        bool followup = false, bool background = false, long preparedAt = 0, JsonObject recoveryReceipt = null)
    {
        long selectedAt = Stopwatch.GetTimestamp();
        LastContinuation = new JsonObject { ["after_handle"] = handle, ["task_node"] = next,
            ["status"] = "starting", ["tick"] = Main.GameUpdateCount,
            ["ready_at"] = preparedAt > 0 ? preparedAt : selectedAt, ["selected_at"] = selectedAt };
        var report = LastContinuation;
        if (recovery != null) report["mode"] = "recovery";
        if (followup) report["mode"] = recovery == null ? "prepared_followup" : "prepared_failure";
        if (recovery == null && (followup || background) && !Actions.HasPrimaryControl)
        {
            try
            {
                var started = StartBackgroundNode(new JsonObject { ["task_node"] = next }, token);
                report["status"] = "returned";
                report["started_handle"] = started["handle"]?.DeepClone();
                DiagLog.Write($"[dag-continuation] after={handle} node={next} result={started}");
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { }
            catch (InvalidOperationException error)
            {
                report["error"] = error.Message;
                ReportExecutionGap(report, "prepared_action_could_not_start");
            }
            return;
        }
        continuation = Task.Run(async () =>
        {
            preparedDispatch.Value = true;
            ScriptProgress recoveryProgress = null;
            try
            {
                var args = new JsonObject { ["task_node"] = next };
                if (followup || background) args["background"] = true;
                JsonObject failedAction = null;
                if (recovery != null)
                {
                    failedAction = await Actions.Query(handle, 0, token);
                    if (recoveryReceipt != null)
                    {
                        failedAction["tool"] = "run_script";
                        failedAction["status"] = "failed";
                        failedAction["result"] = recoveryReceipt.DeepClone();
                    }
                    string recoveryWorkflow = await NativeAgent.OnMain(() =>
                    {
                        string id = Plan.Script(next)["workflow"] + "-recovery";
                        report["failed_attempt"] = failedAction["attempt"]?.DeepClone();
                        return id;
                    }, token);
                    recoveryProgress = new ScriptProgress();
                    recoveryContext.Value = (recoveryWorkflow, recoveryProgress);
                    args["code"] = "const failure=" + RecoveryScriptFailure(failedAction).ToJsonString(ModelJson) + ";\n" + recovery;
                    args["workflow"] = recoveryWorkflow;
                }
                string result = await Execute("run_script", args, token);
                var returned = JsonNode.Parse(result) as JsonObject;
                if (recovery != null && returned?["value"] is JsonObject review
                    && (review["status"]?.ToString() == "needs_review"
                        || Text(review, "status") == "review_queued" && !Bool(returned, "input_effects")
                        || review["status"]?.ToString() == "yield" && review["wake"] == null
                        && review["handle"]?.ToString() == handle
                        && review["blocked"]?.ToString() is "combat_obstructed" or "combat_out_of_range" or "combat_no_progress" or "navigation_near_trap"))
                {
                        var failure = failedAction;
                    var fallback = await NativeAgent.OnMain(() =>
                    {
                        var source = PrepareLocalRecovery(failure, (review["reason"] ?? review["blocked"])?.ToString());
                        if (source != null) report["strategy"] = "local_recovery";
                        return source;
                    }, token);
                    if (fallback != null)
                    {
                        recoveryProgress = new ScriptProgress();
                        recoveryContext.Value = (args["workflow"].ToString(), recoveryProgress);
                        args["code"] = fallback;
                        result = await Execute("run_script", args, token);
                        returned = JsonNode.Parse(result) as JsonObject;
                    }
                }
                if (failedAction != null && RequiresContinuousGoal
                    && returned?["error"]?.ToString() is "script_failed" or "script_timeout"
                    && taskPolicy?.Reactions is { } repairPolicy && repairPolicy.Has("action_failed"))
                {
                    string detail = Text(returned, "detail");
                    await DispatchActionFailure(repairPolicy, next, "run_script",
                        new JsonObject { ["phase"] = "saved_recovery" }, new JsonObject
                        {
                            ["error"] = returned["error"].DeepClone(), ["detail"] = detail[..Math.Min(detail.Length, 700)],
                            ["original_failure"] = RecoveryScriptFailure(failedAction)
                        }, token, waitForHandler: true);
                }
                await NativeAgent.OnMain(() =>
                {
                    report["status"] = "returned"; report["ok"] = returned?["ok"]?.DeepClone();
                    report["error"] = returned?["error"]?.DeepClone();
                    if (followup && returned?["handle"]?.ToString() is string started)
                    {
                        report["started_handle"] = started;
                        if (Actions.PrimaryHandle == started) Watches.ResolveExecutionGap("execution_resumed", next);
                    }
                    if (recovery != null && returned?["value"] is JsonObject recoveryValue)
                        report["recovery_reason"] = recoveryValue["reason"]?.DeepClone();
                    if (recovery != null && Bool(report, "queued_replacement") && ReferenceEquals(LastContinuation, report))
                    {
                        var plan = Plan.Snapshot();
                        var step = plan["steps"].AsArray().FirstOrDefault(item => item["id"]?.ToString() == next);
                        bool temporary = recoveryReplacement is { } queued && ReferenceEquals(queued.Report, report);
                        if (!Manual.On && !Main.LocalPlayer.dead && !Main.LocalPlayer.suffocating
                            && !Watches.BlocksPreparedHandoffFor(next) && !Actions.CurrentNodeWork().Paused
                            && plan["ready_steps"].AsArray().Any(id => id?.ToString() == next)
                            && (temporary || !Plan.NeedsPreparation(next, AgentTaskEvidence.Measure) && CanRunPreparedNode(step))
                            && (!Workflows.TryGetValue(step["workflow"].ToString(), out var savedWorkflow)
                                || !savedWorkflow.Snapshot()["steps"].AsArray().Any(saved => saved["status"]?.ToString() == "uncertain")))
                        {
                            pendingNode = next;
                            report["status"] = "replacement_ready";
                            DiagLog.Write($"[dag-recovery-handoff] node={next} after={handle} revision={Plan.ExecutionRevision(next)}");
                            return true;
                        }
                    }
                    var value = returned?["value"] as JsonObject;
                    bool reviewRequired = returned?["ok"]?.ToString() == "false" || value != null
                        && (value["status"]?.ToString() is "yield" or "needs_review" || value["wake"] != null || value["error"] != null
                            || Text(value, "status") == "review_queued" && !Bool(returned, "input_effects"));
                    if (reviewRequired && recovery == null && !Actions.HasPrimaryControl && !Watches.BlocksPreparedHandoffFor(next)
                        && returned?["ok"]?.ToString() == "true" && returned["failure"] == null
                        && value?["status"]?.ToString() == "yield" && value["wake"] == null
                        && value["error"] == null && value["continue_after"] == null && value["blocked"] == null
                        && value["reason"] == null && value["next"] is JsonValue)
                    {
                        var plan = Plan.Snapshot();
                        if (plan["ready_steps"].AsArray().Any(n => n?.ToString() == next))
                            plan = Plan.Advance(next, AgentTaskEvidence.Measure);
                        reviewRequired = !plan["steps"].AsArray().Any(n => n["id"]?.ToString() == next && n["status"]?.ToString() == "completed");
                    }
                    if (recovery == null && (returned?["handoff"]?["next_node"] != null
                        || reviewRequired && returned?["handoff"]?["status"]?.ToString() == "prepared_handoff"))
                        report["status"] = "prepared_handoff";
                    else if (reviewRequired)
                    {
                        if (recovery == null && returned?["error"]?.ToString() == "action_handoff_required"
                            && (PlainHandoff(value) || FinishedActionNeedsContinuation(returned)
                                || value?["status"]?.ToString() == "review_queued" && Bool(value, "continue_script"))
                            && !Actions.HasPrimaryControl && !Main.LocalPlayer.dead && !Main.LocalPlayer.suffocating
                            && !Watches.BlocksPreparedHandoffFor(next))
                        {
                            var plan = Plan.Snapshot();
                            var step = plan["steps"].AsArray().FirstOrDefault(item => item["id"]?.ToString() == next);
                            string fallback = step?["on_failure"]?.ToString();
                            var predecessor = Actions.LatestFinishedPrimary();
                            if (!string.IsNullOrWhiteSpace(fallback)
                                && predecessor?["task_node"]?.ToString() == next
                                && predecessor["handle"]?.ToString() is string failedHandle
                                && plan["ready_steps"].AsArray().Any(id => id?.ToString() == next)
                                && recoveredActions.TryAdd("idle_wait:" + next + ":" + StepVersion(step), fallback))
                            {
                                report["status"] = "dispatching_saved_recovery";
                                StartPreparedNode(next, failedHandle, token, fallback, recoveryReceipt: returned);
                                return true;
                            }
                        }
                        var localFailure = returned?["value"] is JsonObject uncovered && uncovered["reason"]?.ToString() == "uncovered_failure"
                            && uncovered["status"]?.ToString() == "needs_review" && uncovered["wake"] == null && uncovered["error"] == null
                            ? failedAction?["result"] : returned;
                        if (!Actions.HasPrimaryControl && TryDeferNode(next, localFailure) is string sibling)
                        {
                            pendingNode = sibling;
                            report["status"] = "deferred_to_ready_node";
                            report["next_node"] = sibling;
                        }
                        else ReportExecutionGap(report, "script_requires_review");
                    }
                    else if (!Actions.HasPrimaryControl)
                    {
                        var plan = Plan.Snapshot();
                        var step = plan["steps"].AsArray().FirstOrDefault(n => n["id"]?.ToString() == next);
                        bool continuing = step != null && Workflows.TryGetValue(step["workflow"].ToString(), out var workflow)
                            && workflow.IntentContinuationReady(step["script"].ToString());
                        if (plan["ready_steps"].AsArray().Any(n => n?.ToString() == next)) plan = Plan.Advance(next, AgentTaskEvidence.Measure, preparingHandoff: true);
                        if (plan["steps"].AsArray().Any(n => n["id"]?.ToString() == next && n["status"]?.ToString() == "completed"))
                            pendingNode = NextPreparedNode(plan);
                        else if (Bool(returned, "resume_saved_node") && step?["workflow"] is JsonValue verifiedWorkflow)
                        {
                            deferredNodes.Remove(verifiedWorkflow.ToString());
                            pendingNode = next;
                        }
                        else if (ExplicitContinuation(value) && !continuing
                            && UntriedReadySteps(plan).FirstOrDefault(node => node["id"]?.ToString() != next) is JsonNode parallel)
                        {
                            pendingNode = parallel["id"].ToString();
                            report["status"] = "yielded_to_ready_node";
                            report["next_node"] = pendingNode;
                        }
                        else if (recovery != null && Bool(returned, "ok") && Bool(returned, "input_effects")
                            && FinishedActionNeedsContinuation(returned)
                            && step?["script"] is JsonValue && !Main.LocalPlayer.dead && !Main.LocalPlayer.suffocating
                            && !Watches.BlocksPreparedHandoffFor(next)
                            && (!Workflows.TryGetValue(step["workflow"].ToString(), out var saved)
                                || !saved.Snapshot()["steps"].AsArray().Any(s => s["status"]?.ToString() == "uncertain")))
                        {
                            deferredNodes.Remove(step["workflow"].ToString());
                            pendingNode = next;
                        }
                        else if (!continuing)
                        {
                            if (TryDeferNode(next, returned) is string sibling)
                            {
                                pendingNode = sibling;
                                report["status"] = "deferred_to_ready_node";
                                report["next_node"] = sibling;
                            }
                            else ReportExecutionGap(report, "script_returned_without_action_or_completion");
                        }
                    }
                    DiagLog.Write($"[dag-continuation] after={handle} node={next} result={result}");
                    return true;
                }, token);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                await NativeAgent.OnMain(() =>
                {
                    report["status"] = "failed"; report["error"] = error.Message;
                    ReportExecutionGap(report, "script_failed");
                    return true;
                }, default);
            }
            finally
            {
                if (recoveryProgress != null)
                    await NativeAgent.OnMain(() =>
                    {
                        report["recovery_execution"] = recoveryProgress.Summary()["last_execution"]?.DeepClone();
                        return true;
                    }, default);
                recoveryContext.Value = null;
            }
        }, token);
    }

    internal static JsonObject RecoveryScriptFailure(JsonObject action)
    {
        const int maximum = 5800;
        const int budget = maximum - 64;
        var failure = new JsonObject();
        foreach (string key in new[] { "handle", "tool", "status", "attempt", "task_node" })
            failure[key] = action[key]?.DeepClone();
        var result = action["result"] as JsonObject;
        var child = Text(action, "tool") == "run_script" ? result?["failure"] as JsonObject : null;
        var evidence = child?["evidence"] as JsonObject;
        bool wrapped = evidence != null && evidence["executed"]?.ToString() != "false"
            && child?["args"] is JsonObject;
        JsonNode originalArgs = action["args"];
        if (wrapped)
        {
            failure["script_action"] = failure.DeepClone();
            failure["tool"] = child["tool"]?.DeepClone();
            originalArgs = child["args"];
            result = evidence;
        }
        bool truncated = false;
        void Add(string key, JsonNode value, int allowance)
        {
            if (value == null) return;
            int available = Math.Min(allowance, budget - failure.ToJsonString(ModelJson).Length - key.Length - 5);
            var copy = CopyRecoveryEvidence(value, available, key, ref truncated);
            if (copy != null) failure[key] = copy;
        }
        Add("args", originalArgs, 1000);
        Add("result", result, 4900);
        Add("observation", action["observation"], 600);
        if (truncated || wrapped)
            failure["evidence_truncated"] = true;
        return failure;
    }

    static JsonNode CopyRecoveryEvidence(JsonNode source, int available, string key, ref bool truncated)
    {
        if (available < 4) { truncated = true; return null; }
        if (source is JsonObject obj)
        {
            var result = new JsonObject();
            foreach (var (name, value) in obj.OrderBy(pair => pair.Key switch
            {
                "error" or "reason" or "outcome" or "accepted" or "status" or "done" or "tool" or "target"
                    or "columns" or "origin" or "rows" or "pos" => 0,
                "navigation" or "movement_trace" or "trace" or "terrain" or "trap_tiles" or "contact_escape" or "value"
                    or "last_result" or "result" or "candidate" or "recovery_skill" => 1,
                _ => 2
            }))
            {
                if (name is "reactions" or "skill_calls" or "task_plan" or "combat_after_action"
                    || name == "trace" && value is JsonArray)
                { truncated = true; continue; }
                if (value == null) continue;
                int remaining = available - result.ToJsonString(ModelJson).Length - JsonValue.Create(name).ToJsonString(ModelJson).Length - 2;
                if (name is "movement_trace" or "trace") remaining = Math.Min(remaining, 2400);
                if (name == "terrain") remaining = Math.Min(remaining, 1300);
                var copy = CopyRecoveryEvidence(value, remaining, name, ref truncated);
                if (copy != null) result[name] = copy;
            }
            return result;
        }
        if (source is JsonArray array)
        {
            if (array.ToJsonString(ModelJson).Length <= available) return array.DeepClone();
            var result = new JsonArray();
            bool recent = key == "samples";
            foreach (var element in recent ? array.Reverse() : array)
            {
                int remaining = available - result.ToJsonString(ModelJson).Length - 1;
                if (element == null || element.ToJsonString(ModelJson).Length > remaining) break;
                if (recent) result.Insert(0, element.DeepClone());
                else result.Add(element.DeepClone());
            }
            truncated = true;
            return result;
        }
        int length = source.ToJsonString(ModelJson).Length;
        if (source is JsonValue valueNode && valueNode.TryGetValue<string>(out string text)
            && (key == "detail" && text.Length > 500 || length > available))
        {
            truncated = true;
            int count = Math.Min(text.Length, Math.Min(key == "detail" ? 500 : available, available - 3));
            while (count > 0)
            {
                if (char.IsHighSurrogate(text[count - 1])) count--;
                var shortened = JsonValue.Create(text[..count] + "…");
                if (shortened.ToJsonString(ModelJson).Length <= available) return shortened;
                count /= 2;
            }
            return null;
        }
        if (length <= available) return source.DeepClone();
        truncated = true;
        return null;
    }

    static JsonObject StartBackgroundNode(JsonObject args, CancellationToken token)
    {
        string node = Text(args, "task_node");
        Plan.Select(node);
        Watches.EnsureDefaults();
        string previous = ActionTasks.NodeContext.Value;
        ActionTasks.NodeContext.Value = node;
        try
        {
            var scriptArgs = args.DeepClone().AsObject();
            scriptArgs.Remove("background");
            var started = Actions.Start("run_script", scriptArgs, token);
            if (scriptArgs["workflow"] != null) started["workflow_id"] = scriptArgs["workflow"].DeepClone();
            return started;
        }
        finally { ActionTasks.NodeContext.Value = previous; }
    }

    static string PrepareLocalRecovery(JsonObject failure, string reviewReason)
    {
        if (Main.LocalPlayer.dead || Main.LocalPlayer.suffocating || Watches.BlocksPreparedHandoffFor(failure?["task_node"]?.ToString())
            || Actions.HasPrimaryControl || ControlSession.PrimaryActive || ContactEscapeActive) return null;
        var root = failure["result"];
        var evidence = root?["failure"]?["evidence"] ?? root;
        string handle = failure["handle"].ToString();
        string resume = "return tool('action_control',{command:'resume',handle:" + JsonValue.Create(handle).ToJsonString() + "});";
        var navigation = evidence?["last_result"]?["result"]?["navigation"] ?? evidence?["navigation"] ?? evidence;
        if (navigation?["error"]?.ToString() == "navigation_near_trap"
            && navigation["trap_tiles"] is JsonArray { Count: > 0 } traps
            && reviewReason is not ("trigger_removal_policy_required" or "mining_forbidden")
            && traps.All(t => t?["kind"]?.ToString() == "pressure_plate"
                && Control.CheckAt(ControlBehavior.Mining, Int(t.AsObject(), "x"), Int(t.AsObject(), "y")) == null)
            && ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true))
        {
            var input = new JsonObject { ["error"] = "navigation_near_trap", ["allow_trigger_removal"] = true,
                ["traps"] = traps.DeepClone() };
            if (!recoveredActions.TryAdd("trap:" + handle + ":" + traps.ToJsonString(), "recover_navigation")) return null;
            return "const r=skill('recover_navigation',0," + input.ToJsonString() + ");"
                + "if(!r.retry)return {status:'needs_review',reason:r.reason};" + resume;
        }
        if (!AgentPermissions.CanAttack(delegated: true)
            || evidence?["outcome"]?.ToString() is not ("combat_obstructed" or "combat_out_of_range" or "combat_no_progress")
            || evidence["recovery_skill"]?["input"] is not JsonObject combat || combat["npc"] == null || combat["npc_type"] == null
            || !recoveredActions.TryAdd("combat:" + handle + ":" + combat["npc"] + ":" + combat["npc_type"], "combat_approach")) return null;
        return "const r=skill('combat_approach',0," + combat.ToJsonString() + ");"
            + (failure["tool"]?.ToString() == "gather"
                ? "if(r.reason==='target_changed'){" + resume + "}" : "")
            + "if(r.status!=='ready')return {status:'needs_review',reason:r.reason,approach:r};" + resume;
    }

    static void ReportExecutionGap(JsonObject report, string reason)
    {
        report["status"] = "execution_gap";
        report["reason"] = reason;
        report["detected_tick"] = Main.GameUpdateCount;
        report["active_handle"] = Actions.ActiveHandle;
        report["plan_revision"] = Plan.Snapshot()["revision"]?.DeepClone();
        Watches.ExecutionFault(report);
        DiagLog.Write("[execution_gap] " + report.ToJsonString());
    }
    internal static AgentWatch Watches => Execution.Watches;
    static JsonObject AssessNotice(JsonObject notice)
    {
        if (notice["evidence"]?["x"] is not JsonValue xv || !xv.TryGetValue<int>(out int x)
            || notice["evidence"]?["y"] is not JsonValue yv || !yv.TryGetValue<int>(out int y)
            || x < 1 || y < 1 || x >= Main.maxTilesX - 1 || y >= Main.maxTilesY - 1)
            return new JsonObject { ["ok"] = false, ["error"] = "invalid_opportunity_coordinates", ["reachable"] = null };
        var destination = notice["navigation"]?["destination"] as JsonObject;
        var assessment = TerrainInspection.Opportunity(x, y, destination);
        foreach (string field in new[] { "hazards", "liquids", "direct_corridor_solid_cells" })
            if (assessment[field] is JsonArray facts)
            {
                assessment[field + "_count"] = facts.Count;
                if (facts.Count <= 8) continue;
                assessment[field] = new JsonArray(facts.Take(8).Select(f => f.DeepClone()).ToArray());
                assessment[field + "_truncated"] = true;
                assessment["detail_request"] = new JsonObject { ["tool"] = "opportunity_assess",
                    ["args"] = new JsonObject { ["x"] = x, ["y"] = y, ["destination"] = destination?.DeepClone() } };
            }
        return assessment;
    }
    internal static AgentRecovery Recovery => Execution.Recovery;
    internal static AgentControlPolicy Control => Execution.Control;
    internal static AgentControlSession ControlSession => Execution.ControlSession;
    internal static ref JsonObject LastDamage => ref BotState.LastDamage;
    internal static ref JsonObject LastProjectileDamage => ref BotState.LastProjectileDamage;
    internal static ref JsonObject LastDeath => ref BotState.LastDeath;
    internal static ref JsonObject LastContactEscape => ref BotState.LastContactEscape;
    internal static ref JsonObject LastAutomaticHeal => ref BotState.LastAutomaticHeal;
    internal static ref bool ContactEscapeActive => ref BotState.ContactEscapeActive;
    internal static bool AllowTaskRecall { get => BotState.AllowTaskRecall; private set => BotState.AllowTaskRecall = value; }

    internal static bool IsRecallItem(int type) => type is Terraria.ID.ItemID.RecallPotion or Terraria.ID.ItemID.MagicMirror
        or Terraria.ID.ItemID.IceMirror or Terraria.ID.ItemID.CellPhone or Terraria.ID.ItemID.Shellphone
        or Terraria.ID.ItemID.ShellphoneSpawn or Terraria.ID.ItemID.PotionOfReturn;
    internal static bool NearRecallDestination(Player player)
    {
        bool hasBed = player.SpawnX >= 0 && player.SpawnY >= 0;
        var destination = new Microsoft.Xna.Framework.Vector2(
            (hasBed ? player.SpawnX : Main.spawnTileX) * 16f, (hasBed ? player.SpawnY : Main.spawnTileY) * 16f);
        return Microsoft.Xna.Framework.Vector2.DistanceSquared(player.Center, destination) <= 256f * 256f;
    }
    internal static JsonObject RecentContactDamage(long tick)
    {
        var damage = LastDamage;
        if (damage?["kind"]?.ToString() != "hurt" || damage["other_source"]?.GetValue<int>() != 3
            || (damage["damage"]?.GetValue<double>() ?? 0) <= 0) return null;
        long age = tick - damage["tick"].GetValue<long>();
        return age is >= 0 and <= 2 ? damage : null;
    }
    static ref (bool Attack, bool Dodge, float Reserve)? bossBefore => ref BotState.bossBefore;
    static ref bool? requestedBossControl => ref BotState.requestedBossControl;
    static ref (long Invocation, bool? Requested, bool Attack, bool Dodge, bool AutoDodge, bool AutoAttack)? scriptBossOverride => ref BotState.scriptBossOverride;
    static ref (int Actor, string Node, string Notes)? bossTactics => ref BotState.bossTactics;
    internal static string BossTactics => bossTactics is { } tactics && tactics.Actor == Main.LocalPlayer.whoAmI
        && (string.IsNullOrEmpty(tactics.Node) || tactics.Node == Plan.CurrentNodeId) ? tactics.Notes : null;

    static void RestoreScriptBossControl(long invocation)
    {
        if (scriptBossOverride is not { } saved || saved.Invocation != invocation) return;
        scriptBossOverride = null;
        requestedBossControl = saved.Requested;
        Combat.Enabled = saved.Attack;
        Dodge.Enabled = saved.Dodge;
        AgentPermissions.Dodge = saved.AutoDodge;
        AgentPermissions.Attack = saved.AutoAttack;
    }
    static ref (int Boss, int Weapon, ulong Since, bool Reported)? bossAttackBlocked => ref BotState.bossAttackBlocked;
    internal static bool HasBossControlOverride => bossBefore != null;
    static NPC NearbyBoss(Player player) => Main.npc.FirstOrDefault(npc => npc is { active: true, boss: true, life: > 0 }
        && Math.Abs(npc.Center.X - player.Center.X) + Math.Abs(npc.Center.Y - player.Center.Y) <= 200 * 16);
    static bool PreserveActiveBoss() => RequiresContinuousGoal && Main.LocalPlayer is { active: true, dead: false } player
        && NearbyBoss(player) != null;

    internal static bool ContinueDelegatedBossFight()
    {
        if (Main.gameMenu || Manual.On || !Dodge.Enabled || !Combat.Enabled ||
            !AgentPermissions.CanAttack(delegated: true) || Main.LocalPlayer is not { active: true, dead: false } player ||
            Plan.CurrentNodeId is not string nodeId) return false;
        var step = Plan.Snapshot()["steps"].AsArray().FirstOrDefault(node => Text(node.AsObject(), "id") == nodeId);
        if (step?["conditions"] is not JsonArray conditions) return false;
        var pendingKills = conditions.Where(condition => condition["kind"]?.ToString() == "npc_kills" &&
            AgentTaskEvidence.Measure(condition.AsObject()) - condition["baseline"].GetValue<int>() < condition["count"].GetValue<int>())
            .Select(condition => condition["type"].GetValue<int>()).ToArray();
        if (pendingKills.Length == 0)
        {
            if (conditions.Any(condition => condition["kind"]?.ToString() == "npc_kills") && !Actions.HasActive)
                Plan.Advance(nodeId, AgentTaskEvidence.Measure);
            return false;
        }
        return Main.npc.Any(npc => npc is { active: true, boss: true, life: > 0 } && pendingKills.Contains(npc.type)
            && Math.Abs(npc.Center.X - player.Center.X) + Math.Abs(npc.Center.Y - player.Center.Y) <= 200 * 16);
    }
    internal static void ObserveBossControl(bool processing, bool following = false)
    {
        var player = Main.LocalPlayer;
        if (!processing && !following || Main.gameMenu || Manual.On || player == null || !player.active || player.dead
            || requestedBossControl == false || PvpDuel.Active || PlayerCombat.Active
            || !AgentPermissions.CanAttack(delegated: true) && !AgentPermissions.CanDodge(delegated: true))
        { bossAttackBlocked = null; return; }
        var boss = NearbyBoss(player);
        if (boss == null || !Combat.Enabled || !AgentPermissions.Attack
            || Combat.Last is not ("no firing solution" or "flail out of reach" or "no usable boss weapon")) bossAttackBlocked = null;
        else
        {
            int weapon = CombatLoadout.PreferredType > 0 ? CombatLoadout.PreferredType : player.HeldItem.type;
            if (bossAttackBlocked is not { } prior || prior.Boss != boss.whoAmI || prior.Weapon != weapon)
                bossAttackBlocked = (boss.whoAmI, weapon, Main.GameUpdateCount, false);
            else if (!prior.Reported && Main.GameUpdateCount - prior.Since >= 180)
            {
                bossAttackBlocked = prior with { Reported = true };
                Watches.RequestTacticalReview($"boss_attack:{boss.whoAmI}:{weapon}", "Boss attack has had no viable shot for 3 seconds.",
                    new JsonObject { ["boss_type"] = boss.type, ["boss_hp"] = boss.life, ["weapon_type"] = weapon,
                        ["attack_state"] = Combat.Last, ["distance_tiles"] = Microsoft.Xna.Framework.Vector2.Distance(player.Center, boss.Center) / 16f });
            }
        }
        if (boss == null)
        {
            if (following && !processing && requestedBossControl == null && scriptBossOverride == null
                && bossBefore is { } previous)
            {
                Combat.Enabled = previous.Attack;
                Dodge.Enabled = previous.Dodge;
                Dodge.MovementReserveScale = previous.Reserve;
                bossBefore = null;
            }
            return;
        }
        if (Combat.Enabled && Dodge.Enabled) return;
        SetBossControl(true);
        DiagLog.Write("[agent_boss_handoff] controller=enabled source=nearby_boss");
    }

    static void SetBossControl(bool enabled)
    {
        bossBefore ??= (Combat.Enabled, Dodge.Enabled, Dodge.MovementReserveScale);
        Combat.Enabled = Dodge.Enabled = enabled;
        if (enabled) { TreasureGrab.CloseChest(); if (!NativeAgent.Processing) Main.playerInventory = false; }
        else Combat.Stop();
    }
    internal static ActionTasks Actions => Execution.Actions;

    static ActionTasks CreateActions() => new(ExecuteWithTaskPolicy, ObserveAction,
        owns => NativeAgent.OnMain(() => { if (owns() && !ContactEscapeActive) StopInputs(); return true; }, default),
        (handle, owns) => NativeAgent.OnMain(() => { if (owns()) Control.EndAction(handle); return true; }, default),
        (tool, owns) => NativeAgent.OnMain(() =>
        {
            if (owns() && !ContactEscapeActive)
            {
                if (tool == "fight") FightCoordinator.Stop();
                else StopInputs(preserveAttack: Actions.HasAttack, preserveBoss: PreserveActiveBoss());
            }
            return true;
        }, default),
        (previous, next, token) => NativeAgent.OnMain(() =>
        {
            if (!Plan.RequiresNodeExecution) return true;
            if (string.IsNullOrEmpty(next)) throw new InvalidOperationException("待执行动作需要所属DAG节点。");
            if (previous != next && !string.IsNullOrEmpty(previous))
            {
                var predecessor = Plan.Snapshot()["steps"].AsArray().First(s => s["id"]?.ToString() == previous);
                if (predecessor["status"]?.ToString() != "completed"
                    && Plan.Advance(previous, AgentTaskEvidence.Measure)["verified"]?.GetValue<bool>() != true
                    && !Plan.Snapshot()["ready_steps"].AsArray().Any(id => id?.ToString() == next))
                    throw new InvalidOperationException("前置动作结束，但DAG节点的实际完成条件尚未满足。");
            }
            Plan.Script(next);
            Plan.Select(next);
            return true;
        }, token));
    static Dictionary<string, int> Tracking => BotState.Tracking;
    static Dictionary<string, HashSet<int>> PreparationMaterials => BotState.PreparationMaterials;
    internal static IReadOnlyCollection<int> MaterialsFor(string node) => PreparationMaterials.TryGetValue(node, out var items)
        ? items : Array.Empty<int>();
    internal static void RememberPreparationMaterials(string node, JsonArray recipes)
    {
        if (!PreparationMaterials.TryGetValue(node, out var items)) PreparationMaterials[node] = items = new HashSet<int>();
        foreach (var recipe in recipes)
            if (recipe?["ingredients"] is JsonArray ingredients)
                foreach (var ingredient in ingredients)
                    if (ingredient?["type"] is JsonValue type && type.TryGetValue<int>(out int id) && id > 0) items.Add(id);
    }
    static JsonObject TaskLootNeeds(Player player)
    {
        var needs = new Dictionary<int, int>();
        var held = player.inventory.Concat(player.bank4.item).Where(item => !item.IsAir)
            .GroupBy(item => item.type).ToDictionary(group => group.Key, group => group.Sum(item => item.stack));
        void Need(int type, int count)
        {
            if (type > 0 && count > held.GetValueOrDefault(type))
                needs[type] = Math.Max(needs.GetValueOrDefault(type), count);
        }
        foreach (var step in Plan.Snapshot()["steps"].AsArray().OfType<JsonObject>())
        {
            if (step["status"]?.ToString() == "completed") continue;
            foreach (var condition in step["conditions"].AsArray().OfType<JsonObject>())
            {
                if (Text(condition, "kind") != "item") continue;
                int type = Int(condition, "type", 0), count = Int(condition, "count", 1);
                int missing = count - held.GetValueOrDefault(type);
                if (type <= 0 || missing <= 0) continue;
                Need(type, count);
                int Batches(Recipe recipe) => (missing + recipe.createItem.stack - 1) / recipe.createItem.stack;
                var recipe = Main.recipe.Take(Recipe.numRecipes)
                    .Where(candidate => candidate is { Disabled: false } && candidate.createItem.type == type && candidate.createItem.stack > 0)
                    .OrderBy(candidate => candidate.requiredItem.Sum(item => Math.Max(0, item.stack * Batches(candidate) - held.GetValueOrDefault(item.type))))
                    .FirstOrDefault();
                if (recipe == null) continue;
                foreach (var item in recipe.requiredItem) Need(item.type, item.stack * Batches(recipe));
            }
        }
        return new JsonObject(needs.Select(pair => new KeyValuePair<string, JsonNode>(pair.Key.ToString(), JsonValue.Create(pair.Value))));
    }

    static readonly HashSet<string> Discoveries = new();
    internal static int DiscoveryRevision => Discoveries.Count;
    static readonly HttpClient Wiki = new() { Timeout = TimeSpan.FromSeconds(20) };
    static readonly Dictionary<string, (long FetchedAt, string Text)> wikiResponses = new();
    static readonly HttpClient HarvestHttp = new() { Timeout = TimeSpan.FromSeconds(8) };
    public static void NewTask(string instruction = null) => NewTask(instruction, allowPassingChestLoot: false);

    public static void NewTask(string instruction, bool allowPassingChestLoot)
    {
        bossTactics = null;
        AllowTaskRecall = !BotState.PlayerForbidsRecall && !ForbidsRecall(instruction);
        ClearTaskPolicy(true); AgentModelOutput.Clear(); Tracking.Clear(); PreparationMaterials.Clear(); Discoveries.Clear(); continuedActions.Clear();
        recoveredActions.Clear(); deferredNodes.Clear(); pendingNode = null; recoveryReplacement = null;
        preparedFollowup = null;
        lastInlineHandoff = default;
        lastAuditedActionFrame = null;
        lastActionFrameAt = null;
        previousFrameComputingRoute = previousFrameAwaitingModel = false;
        gapModelTicks = gapRouteTicks = gapMissingFrameTicks = 0;
        closedGapModelTicks = closedGapRouteTicks = closedGapMissingFrameTicks = 0;
        lastActionFrameOpening = false;
        actionGapStartedAt = null;
        actionGapOverOneSecond = actionGapOverBudget = false;
        actionGapsOverOneSecond = actionGapsOverTwoSeconds = 0;
        longestActionGapMs = 0;
        gapPreviousEnd = gapNextReady = gapNextDispatch = gapNextStart = 0;
        totalLongActionGapMs = 0;
        uncoveredActionFrames = consecutiveUncoveredActionFrames = longestUncoveredActionRun = 0;
        emptyIdleGap = 0;
        idleWalks.Clear();
        idleCrystalAttempts.Clear(); idleCrystalUses.Clear(); nextIdleCrystalScan = 0;
        LastContinuation = ExecutionContinuity = LastRouteLoot = null;
        chestDecisions.Clear();
        chestSurveys.Clear();
        routeChests.Clear(); routeChestRetries.Clear(); routeLootEnabled = false; gapStarted = null;
        gapReported = gapLimitExceeded = primaryObserved = false; Watches.Reset();
        Watches.DefaultRouteLoot = allowPassingChestLoot;
        Watches.EnsureDefaults(); Watches.IgnorePriorActions(Actions.Summary()); Recovery.Reset(); Actions.BeginTask(); Control.BeginTask();
    }
    public static void Stop()
    {
        if (recoveryReplacement is { } replacement && ReferenceEquals(replacement.Report, LastContinuation)
            && Text(replacement.Report, "status") == "replacement_ready") pendingNode = null;
        recoveryReplacement = null;
        ClearCombatPreparation();
        AgentScript.ResetIntents();
        AgentNavigationIntent.Reset();
        DecisionChannels.Reset();
        Actions.CancelAll();
        Watches.Reset();
        RestoreTaskPolicyWatch();
        if (scriptBossOverride is { } scoped) RestoreScriptBossControl(scoped.Invocation);
        if (bossBefore is { } previous)
        {
            Combat.Enabled = previous.Attack; Dodge.Enabled = previous.Dodge; Dodge.MovementReserveScale = previous.Reserve; bossBefore = null;
        }
        requestedBossControl = null;
        bossTactics = null;
        bossAttackBlocked = null;
        StopInputs();
    }

    internal static void StopInputs(bool preserveAttack = false, bool suspendHellConstruction = false, bool preserveBoss = false)
    {
        var interrupted = suspendHellConstruction && ControlSession.Tool == "hell_run"
            ? StateSnapshotPlayer.CaptureHellConstruction() : null;
        Halt.All();
        StateSnapshotPlayer.StopRemoteTask();
        if (interrupted != null) StateSnapshotPlayer.RetainHellConstruction(interrupted);
        if (!preserveAttack) FightCoordinator.Stop();
        ReplaySystem.Stop(); KeyPress.Clear();
        if (!preserveBoss) { Combat.Stop(); Dodge.Stop(); }
        PlayerCombat.Stop();
        PvpDuel.Stop();
        StateSpacePlanner.PreserveTerrain = false;
        HttpServerSystem.PendingControl = null;
        if (ContactEscapeActive && LastContactEscape != null) LastContactEscape["status"] = "cancelled";
        ContactEscapeActive = false;
        var player = Main.LocalPlayer;
        player.controlLeft = player.controlRight = player.controlUp = player.controlDown = false;
        player.controlJump = player.controlHook = player.controlMount = false;
        player.controlUseItem = player.controlUseTile = player.controlThrow = false;
        player.releaseUseItem = true;
    }

    static int Int(JsonObject args, string key, int fallback = 0)
    {
        var node = args[key];
        return node is JsonValue value && value.TryGetValue<int>(out int number) ? number : node?.Deserialize<int>() ?? fallback;
    }
    static string Text(JsonObject args, string key) => args[key]?.GetValue<string>() ?? "";
    static bool Bool(JsonObject args, string key) => args[key]?.GetValue<bool>() ?? false;
    internal static JsonObject ApplyGameInput(JsonObject args)
    {
        var player = Main.LocalPlayer;
        if (Main.gameMenu || !player.active || player.dead)
            return new JsonObject { ["error"] = "player_input_busy" };
        string action = Text(args, "action");
        if (action == "quick_mount" && args["enabled"] != null)
        {
            bool mounted = Bool(args, "enabled");
            if (player.mount.Active != mounted) player.QuickMount();
            if (player.mount.Active != mounted) return new JsonObject { ["error"] = "mount_state_unchanged" };
            return new JsonObject { ["ok"] = true, ["action"] = action, ["mounted"] = mounted, ["minecart"] = mounted && player.mount.Cart };
        }
        if (action is not ("quick_heal" or "quick_mana" or "quick_buff")
            && (player.itemAnimation != 0 || player.itemTime != 0))
            return new JsonObject { ["error"] = "player_input_busy" };
        int index = Int(args, "index", -1);
        int healthBefore = player.statLife, manaBefore = player.statMana;
        switch (action)
        {
            case "hotbar" when index is >= 0 and < 10 && Main.mouseItem.IsAir: player.selectedItem = index; break;
            case "loadout" when index is >= 0 and < 3: player.TrySwitchingLoadout(index); break;
            case "inventory" when args["enabled"] != null:
                bool open = Bool(args, "enabled");
                if (Main.playerInventory != open) player.ToggleInv();
                if (Main.playerInventory != open) return new JsonObject { ["error"] = "inventory_toggle_intercepted" };
                break;
            case "smart_cursor" when args["enabled"] != null: Main.SmartCursorWanted_Mouse = Bool(args, "enabled"); break;
            case "journey_powers" when player.difficulty == 3: player.ToggleCreativeMenu(); break;
            case "zoom" when args["zoom"] is JsonValue value && value.TryGetValue<float>(out var zoom) && zoom is >= 1 and <= 2:
                Main.GameZoomTarget = zoom; break;
            case "quick_heal": player.QuickHeal(); break;
            case "quick_mana": player.QuickMana(); break;
            case "quick_buff": player.QuickBuff(); break;
            default: return new JsonObject { ["error"] = "invalid_or_blocked_game_input" };
        }
        return new JsonObject { ["ok"] = true, ["action"] = action, ["selected_slot"] = player.selectedItem,
            ["loadout"] = player.CurrentLoadoutIndex, ["inventory_open"] = Main.playerInventory,
            ["smart_cursor"] = Main.SmartCursorWanted_Mouse, ["zoom"] = Main.GameZoomTarget, ["health_delta"] = player.statLife - healthBefore,
            ["mana_delta"] = player.statMana - manaBefore };
    }

    static JsonObject CraftAtCursor(JsonObject args, bool execute)
    {
        var player = Main.LocalPlayer;
        if (Main.gameMenu || !player.active || player.dead || execute && (player.itemAnimation != 0 || player.itemTime != 0))
            return new JsonObject { ["error"] = "craft_player_busy" };
        if (execute && !Main.playerInventory) return new JsonObject { ["error"] = "inventory_closed" };
        player.AdjTiles();
        Recipe.FindRecipes();
        int expectedType = Int(args, execute ? "expected_type" : "item_type", -1);
        var indices = Main.availableRecipe.Take(Main.numAvailableRecipes);
        if (!execute)
        {
            int offset = Math.Max(0, Int(args, "offset"));
            var matches = indices.Where(id => expectedType < 0 || Main.recipe[id].createItem.type == expectedType).ToArray();
            return new JsonObject { ["total"] = matches.Length, ["offset"] = offset,
                ["recipes"] = new JsonArray(matches.Skip(offset).Take(40).Select(id =>
                {
                    var item = Main.recipe[id].createItem;
                    return (JsonNode)new JsonObject { ["index"] = id, ["type"] = item.type, ["name"] = item.Name, ["stack"] = item.stack };
                }).ToArray()) };
        }
        int index = Int(args, "index", -1);
        if (index < 0 || !indices.Contains(index) || Main.recipe[index].createItem.type != expectedType)
            return new JsonObject { ["error"] = "recipe_unavailable" };
        var output = Main.recipe[index].createItem;
        var cursor = Main.mouseItem;
        if (!cursor.IsAir && (!Terraria.ModLoader.ItemLoader.CanStack(cursor, output) || cursor.stack + output.stack > cursor.maxStack))
            return new JsonObject { ["error"] = "craft_cursor_occupied" };
        int before = cursor.IsAir ? 0 : cursor.stack;
        Main.CraftItem(Main.recipe[index]);
        cursor = Main.mouseItem;
        int produced = cursor.type == expectedType ? Math.Max(0, cursor.stack - before) : 0;
        BotSettings.For(Main.LocalPlayer).RememberCraft(expectedType, produced);
        return new JsonObject { ["ok"] = produced > 0, ["outcome"] = produced > 0 ? "crafted" : "craft_not_observed",
            ["produced"] = produced, ["cursor"] = new JsonObject { ["type"] = cursor.type, ["prefix"] = cursor.prefix, ["stack"] = cursor.stack } };
    }

    static JsonObject CraftToSlot(JsonObject args)
    {
        var p = Main.LocalPlayer;
        int type = Int(args, "item_type", -1), slot = Int(args, "slot", -1), count = Int(args, "crafts", 1);
        if (type < 1 || slot is < 0 or >= 50 || count is < 1 or > 20)
            return new JsonObject { ["error"] = "invalid_craft_destination" };
        if (!Main.playerInventory || !Main.mouseItem.IsAir || p.itemAnimation != 0 || p.itemTime != 0
            || ItemUseCoordinator.IsActive || PlaceAnywhere.IsRunning)
            return new JsonObject { ["error"] = "craft_inventory_unavailable" };
        int finished = 0, deposited = 0;
        string error = null;
        var address = new JsonObject { ["section"] = "inventory", ["slot"] = slot };
        for (; finished < count; finished++)
        {
            var recipes = CraftAtCursor(new JsonObject { ["item_type"] = type }, execute: false)["recipes"] as JsonArray;
            if (recipes == null || recipes.Count == 0) { error = "recipe_unavailable"; break; }
            int index = recipes[0]["index"].GetValue<int>();
            var output = Main.recipe[index].createItem;
            var destination = p.inventory[slot];
            int before = destination.IsAir ? 0 : destination.stack;
            bool Fits(Item item) => destination.IsAir || destination.type == item.type
                && Terraria.ModLoader.ItemLoader.CanStack(destination, item) && destination.maxStack - before >= item.stack;
            if (!Fits(output)) { error = "craft_destination_conflict"; break; }
            var crafted = CraftAtCursor(new JsonObject { ["index"] = index, ["expected_type"] = type }, execute: true);
            if (!Bool(crafted, "ok") || !Fits(Main.mouseItem))
            {
                error = !Main.mouseItem.IsAir ? "crafted_item_on_cursor" : "craft_not_observed";
                break;
            }
            var observed = PvpInventory.Slot(address, click: false);
            var click = (JsonObject)address.DeepClone();
            click["button"] = "left";
            click["expected_item"] = observed["item"].DeepClone();
            click["expected_cursor"] = observed["cursor"].DeepClone();
            int produced = Int(crafted, "produced");
            PvpInventory.Slot(click, click: true);
            var after = p.inventory[slot];
            int actual = after.type == type ? Math.Max(0, after.stack - before) : 0;
            deposited += actual;
            if (!Main.mouseItem.IsAir || actual != produced) { error = "craft_deposit_incomplete"; break; }
        }
        return new JsonObject { ["ok"] = finished == count, ["error"] = error, ["slot"] = slot,
            ["completed_crafts"] = finished, ["deposited"] = deposited, ["requested_crafts"] = count,
            ["cursor"] = new JsonObject { ["type"] = Main.mouseItem.type, ["stack"] = Main.mouseItem.stack } };
    }

    static string HousingPath => Path.Combine(Main.SavePath, "TerraBlindAgent", "housing", Main.worldID + ".json");

    static HashSet<(int x, int y)> KnownRooms()
    {
        if (!File.Exists(HousingPath)) return new();
        return JsonSerializer.Deserialize<int[][]>(File.ReadAllText(HousingPath))
            .Where(point => point.Length == 2 && WorldGen.InWorld(point[0], point[1], 10))
            .Select(point => (point[0], point[1])).ToHashSet();
    }

    static void RememberRooms(IEnumerable<(int x, int y)> points)
    {
        var rooms = KnownRooms();
        int before = rooms.Count;
        rooms.UnionWith(points.Where(point => WorldGen.InWorld(point.x, point.y, 10)));
        if (before == rooms.Count) return;
        string path = HousingPath, pending = path + ".tmp";
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        File.WriteAllText(pending, JsonSerializer.Serialize(rooms.Select(room => new[] { room.x, room.y })));
        File.Move(pending, path, overwrite: true);
        RefreshHousingProtection();
    }

    static (int World, int Left, int Top, int Right, int Bottom)? housingConstruction;
    static volatile (int Left, int Top, int Right, int Bottom)[] housingAreas = Array.Empty<(int, int, int, int)>();

    internal static void ReserveHousingConstruction(int x, int y, int endX, int roof)
        => housingConstruction = (Main.worldID, Math.Min(x, endX), roof, Math.Max(x, endX), y);

    internal static void ClearHousingConstruction() => housingConstruction = null;
    internal static void ClearHousingProtection() => housingAreas = Array.Empty<(int, int, int, int)>();

    static bool TacticalCoverProtected(int x, int y)
        => Control.InHousing(x, y) || housingConstruction is { } site && site.World == Main.worldID
            && x >= site.Left && x <= site.Right && y >= site.Top && y <= site.Bottom;

    internal static void RefreshHousingProtection()
    {
        housingAreas = KnownRooms().Select(point => WorldGen.StartRoomCheck(point.x, point.y)
            ? (WorldGen.roomX1 - 1, WorldGen.roomY1 - 1, WorldGen.roomX2 + 1, WorldGen.roomY2 + 1)
            : (point.x - 3, point.y - 5, point.x + 3, point.y + 4)).Distinct().ToArray();
    }

    static JsonObject RoomFacts(int x, int y, IEnumerable<NPC> residents)
    {
        bool closed = WorldGen.StartRoomCheck(x, y);
        int left = WorldGen.roomX1, right = WorldGen.roomX2, top = WorldGen.roomY1, bottom = WorldGen.roomY2;
        bool Contains(int column, int row)
        {
            for (int i = 0; i < WorldGen.numRoomTiles; i++)
                if (WorldGen.roomX[i] == column && WorldGen.roomY[i] == row) return true;
            return false;
        }
        var occupants = closed ? residents.Where(npc => !npc.homeless && npc.homeTileX > left && npc.homeTileX < right
            && npc.homeTileY - 1 >= top && npc.homeTileY - 1 <= bottom
            && Contains(npc.homeTileX, npc.homeTileY) && Contains(npc.homeTileX, npc.homeTileY - 1)).ToArray() : Array.Empty<NPC>();
        bool suitable = closed && WorldGen.RoomNeeds(0)
            && !WorldGen.houseTile[Terraria.ID.TileID.StinkbugHousingBlocker]
            && !WorldGen.houseTile[Terraria.ID.TileID.StinkbugHousingBlockerEcho];
        if (suitable)
        {
            var resident = occupants.FirstOrDefault();
            WorldGen.ScoreRoom(resident?.whoAmI ?? -1, resident?.type ?? 0);
            suitable = WorldGen.hiScore > 0;
        }
        return new JsonObject { ["x"] = x, ["y"] = y, ["closed"] = closed, ["suitable"] = suitable, ["surface"] = y < Main.worldSurface,
            ["left"] = left, ["right"] = right, ["top"] = top, ["bottom"] = bottom,
            ["occupants"] = new JsonArray(occupants.Select(npc => (JsonNode)new JsonObject {
                ["npc"] = npc.whoAmI, ["npc_type"] = npc.type }).ToArray()),
            ["reason"] = !closed ? WorldGen.roomCheckFailureReason.ToString() : suitable ? null : "native_room_requirements" };
    }

    static JsonObject HousingList()
    {
        var residents = Main.npc.Where(npc => npc is { active: true, townNPC: true }).ToArray();
        var remembered = KnownRooms();
        var observed = remembered.Concat(residents.Where(npc => !npc.homeless && WorldGen.InWorld(npc.homeTileX, npc.homeTileY - 1, 10))
            .Select(npc => (x: npc.homeTileX, y: npc.homeTileY - 1))).Distinct();
        var bounds = new HashSet<(int, int, int, int)>();
        var rooms = new JsonArray();
        foreach (var point in observed)
        {
            var room = RoomFacts(point.x, point.y, residents);
            if (Bool(room, "closed") && !bounds.Add((Int(room, "left"), Int(room, "right"), Int(room, "top"), Int(room, "bottom")))) continue;
            room["remembered"] = remembered.Contains(point);
            rooms.Add(room);
        }
        int pending = WorldGen.prioritizedTownNPCType;
        return new JsonObject { ["ok"] = true, ["rooms"] = rooms,
            ["eligible_npc_type"] = pending > 0 && !residents.Any(npc => npc.type == pending) ? JsonValue.Create(pending) : null,
            ["homeless"] = new JsonArray(residents.Where(npc => npc.homeless).Select(npc => (JsonNode)new JsonObject {
                ["npc"] = npc.whoAmI, ["npc_type"] = npc.type }).ToArray()) };
    }

    internal static int HousingCount(JsonObject condition)
    {
        int x = Int(condition, "x"), y = Int(condition, "y"), radius = Int(condition, "radius", 60);
        return HousingList()["rooms"].AsArray().Count(node => node is JsonObject room && Bool(room, "surface")
            && Bool(room, "suitable") && Math.Abs(Int(room, "x") - x) <= radius && Math.Abs(Int(room, "y") - y) <= radius);
    }

    internal static JsonObject InvasionStatus(bool targets = true)
    {
        int type = Main.invasionType, remaining = Main.invasionSize;
        bool active = type > 0 && remaining > 0;
        var nearby = new JsonArray();
        if (active && targets)
        {
            var player = Main.LocalPlayer;
            foreach (var npc in Main.npc.Where(npc => npc is { active: true, type: > 0 }
                && NPC.GetNPCInvasionGroup(npc.type) == type && npc.CanBeChasedBy(player))
                .OrderBy(npc => Microsoft.Xna.Framework.Vector2.DistanceSquared(npc.Center, player.Center)).Take(10))
                nearby.Add(new JsonObject { ["npc"] = npc.whoAmI, ["type"] = npc.type, ["name"] = Lang.GetNPCNameValue(npc.type),
                    ["x"] = (int)(npc.Center.X / 16), ["y"] = (int)(npc.Center.Y / 16),
                    ["distance_tiles"] = Microsoft.Xna.Framework.Vector2.Distance(npc.Center, player.Center) / 16, ["boss"] = npc.boss });
        }
        return new JsonObject { ["active"] = active, ["type"] = type,
            ["kind"] = type switch { 1 => "goblin_army", 2 => "frost_legion", 3 => "pirate_invasion", 4 => "martian_madness", _ => null },
            ["remaining"] = Math.Max(0, remaining), ["start_size"] = Main.invasionSizeStart, ["arrival_delay"] = Main.invasionDelay,
            ["x"] = active ? JsonValue.Create((int)Main.invasionX) : null, ["targets"] = nearby };
    }

    static JsonObject Housing(JsonObject args)
    {
        string action = Text(args, "action");
        int x = Int(args, "x", -1), y = Int(args, "y", -1), who = Int(args, "npc", -1);
        if (action == "list") return HousingList();
        if (action == "remember")
        {
            if (!WorldGen.InWorld(x, y, 10)) return new JsonObject { ["error"] = "invalid_housing_target" };
            RememberRooms(new[] { (x, y) });
            return RoomFacts(x, y, Main.npc.Where(npc => npc is { active: true, townNPC: true }));
        }
        NPC npc = null;
        if (action is "assign" or "evict")
        {
            if (who < 0 || who >= Main.maxNPCs || Main.npc[who] is not { active: true, townNPC: true } resident
                || resident.type != Int(args, "npc_type", -1))
                return new JsonObject { ["error"] = "housing_npc_changed" };
            npc = resident;
        }
        if (action == "evict")
        {
            if (npc.homeless || !WorldGen.IsNPCEvictable(who)) return new JsonObject { ["error"] = "housing_banner_unreachable" };
            WorldGen.kickOut(who);
        }
        else
        {
            if (action is not ("check" or "assign") || !WorldGen.InWorld(x, y, 10))
                return new JsonObject { ["error"] = "invalid_housing_target" };
            bool suitable = WorldGen.MoveTownNPC(x, y, action == "check" ? -1 : who);
            if (action == "check" || !suitable)
                return new JsonObject { ["ok"] = true, ["suitable"] = suitable, ["x"] = x, ["y"] = y,
                    ["room_check"] = WorldGen.roomCheckFailureReason.ToString() };
            WorldGen.moveRoom(x, y, who);
        }
        bool requested = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient;
        return new JsonObject { ["ok"] = true, ["outcome"] = requested ? "requested" : "applied",
            ["npc"] = who, ["homeless"] = npc.homeless, ["home_x"] = npc.homeTileX, ["home_y"] = npc.homeTileY };
    }

    internal static bool Rejected(JsonObject result) => result != null && (result["error"] != null ||
        result["ok"]?.ToString() == "false" || result["accepted"]?.ToString() == "false");

    readonly record struct TrailPoint(ulong Tick, float X, float Y, float Vy);
    static readonly Queue<TrailPoint> teammateTrail = new();
    static Player trailPlayer;
    internal static Player BoundLeader
    {
        get
        {
            int owner = AgentNetwork.OwnerPlayer;
            return CharacterControl.AsAI && (uint)owner < Main.maxPlayers
                && owner != Main.myPlayer && Main.player[owner] is { active: true } leader ? leader : null;
        }
    }
    static bool CanFollowTeammate => Main.netMode == NetmodeID.SinglePlayer
        ? HostedBot.IsActor && trailPlayer != Main.LocalPlayer
        : BoundLeader is { } owner && owner == trailPlayer;

    static (Player Leader, int X, int Y, int Type, ulong Tick) leaderPick;
    internal static void RecordLeaderPick(Player leader, int x, int y, bool damaged)
    {
        leaderPick = damaged && Main.tile[x, y].HasTile
            ? (leader, x, y, Main.tile[x, y].TileType, Main.GameUpdateCount) : default;
    }

    internal static bool LeaderMining(Player leader) => leader != null && leaderPick.Leader == leader
        && leader.HeldItem.pick > 0 && (leader.controlUseItem || leader.itemAnimation > 0)
        && Main.GameUpdateCount - leaderPick.Tick <= (ulong)Math.Max(leader.HeldItem.useTime, leader.HeldItem.useAnimation);

    internal static Player MiningPartner(Player bot, int x, int y) =>
        Actions.HelpMining && leaderPick.X == x && leaderPick.Y == y && LeaderMining(trailPlayer)
        && HostedBot.CanAssistHuman(bot, trailPlayer) && Main.tile[x, y].HasUnactuatedTile
        && Main.tile[x, y].TileType == leaderPick.Type ? trailPlayer : null;
    static TrailPoint lastTrailObservation, lastTrailPoint;
    static TrailPoint horizontalStart;
    static int horizontalInput;
    static readonly Queue<(int Direction, ulong Ticks, float Dx)> recentRuns = new();
    static List<(float Vx, float X)> braking = new(), lastBrake = new();
    static float brakeEndX;
    static int trailRevision;
    readonly record struct TeammateHit(Player Victim, NPC Attacker, int NpcType, double Damage, ulong Tick, bool Projectile);
    static readonly List<TeammateHit> teammateHits = new();
    readonly record struct DemonstrationFrame(ulong Tick, float X, float Y, float Vx, float Vy,
        int AimX, int AimY, int Item, int Input, int Hook, bool Cart);
    static readonly Queue<DemonstrationFrame> teammateDemonstration = new();
    static DemonstrationFrame lastDemonstrationFrame;

    static bool leaderAirWarningSent;

    internal static void ResetTeammateTrail()
    {
        leaderAirWarningSent = false;
        teammateTrail.Clear();
        horizontalInput = 0;
        recentRuns.Clear();
        braking.Clear();
        lastBrake.Clear();
        teammateDemonstration.Clear();
        teammateHits.Clear();
        lastDemonstrationFrame = default;
        trailPlayer = null;
        leaderPick = default;
        trailRevision++;
    }

    internal static void ObserveTeammateTrail(Player player)
    {
        if (player is not { active: true, dead: false })
        {
            if (trailPlayer != null) ResetTeammateTrail();
            return;
        }
        var next = new TrailPoint(Main.GameUpdateCount, player.position.X, player.position.Y, player.velocity.Y);
        if (trailPlayer == player && next.Tick == lastTrailObservation.Tick) return;
        if (player.breath >= player.breathMax) leaderAirWarningSent = false;
        static float DistanceSquared(TrailPoint a, TrailPoint b)
            => (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y);
        if (trailPlayer != player || next.Tick < lastTrailObservation.Tick
            || DistanceSquared(next, lastTrailObservation) > 192 * 192)
        {
            ResetTeammateTrail();
            trailPlayer = player;
        }
        int direction = (player.controlRight ? 1 : 0) - (player.controlLeft ? 1 : 0);
        var prev = lastDemonstrationFrame;
        float vx = player.velocity.X;
        if (direction == 0 && next.Tick == prev.Tick + 1 && prev.Vy == 0 && next.Vy == 0
            && (horizontalInput != 0 || braking.Count > 0) && prev.Vx * vx >= 0 && Math.Abs(vx) < Math.Abs(prev.Vx))
        {
            braking.Add((prev.Vx, prev.X));
            if (vx == 0)
            {
                (lastBrake, braking) = (braking, lastBrake);
                brakeEndX = next.X;
                braking.Clear();
            }
        }
        else braking.Clear();
        if (direction != horizontalInput || next.Tick != lastTrailObservation.Tick + 1)
        {
            if (horizontalInput != 0 && next.Tick == lastTrailObservation.Tick + 1)
            {
                recentRuns.Enqueue((horizontalInput, next.Tick - horizontalStart.Tick, lastTrailObservation.X - horizontalStart.X));
                if (recentRuns.Count > 8) recentRuns.Dequeue();
            }
            horizontalInput = direction;
            horizontalStart = next;
        }
        int hookIndex = player.grappling[0];
        var hook = hookIndex >= 0 && hookIndex < Main.projectile.Length ? Main.projectile[hookIndex] : null;
        int hookType = hook is { active: true } && hook.owner == player.whoAmI ? hook.type : 0;
        int input = (player.controlJump ? 1 : 0) | (player.controlUseTile ? 2 : 0) | (player.controlUseItem ? 4 : 0)
            | (player.controlLeft ? 8 : 0) | (player.controlRight ? 16 : 0)
            | (player.controlUp ? 32 : 0) | (player.controlDown ? 64 : 0)
            | (player.controlHook ? 128 : 0) | (player.controlMount ? 256 : 0);
        var demo = new DemonstrationFrame(next.Tick, next.X, next.Y, player.velocity.X, next.Vy,
            Player.tileTargetX, Player.tileTargetY, player.HeldItem.type, input, hookType, player.mount.Active && player.mount.Cart);
        if (teammateDemonstration.Count == 0 || demo.Tick != prev.Tick + 1 || demo.Input != prev.Input
            || demo.Hook != prev.Hook || demo.Cart != prev.Cart || demo.Item != prev.Item
            || Math.Sign(demo.Vx) != Math.Sign(prev.Vx) || Math.Sign(demo.Vy) != Math.Sign(prev.Vy))
        {
            teammateDemonstration.Enqueue(demo);
            if (teammateDemonstration.Count > 48) teammateDemonstration.Dequeue();
        }
        lastDemonstrationFrame = demo;
        bool sample = teammateTrail.Count == 0 || DistanceSquared(next, lastTrailPoint) >= 24 * 24
            || (next.Vy == 0) != (lastTrailObservation.Vy == 0);
        lastTrailObservation = next;
        if (!sample) return;
        teammateTrail.Enqueue(next);
        lastTrailPoint = next;
        if (teammateTrail.Count > 256) teammateTrail.Dequeue();
    }

    static JsonObject TeammateTrailState() => new()
    {
        ["player_id"] = trailPlayer == null ? null : JsonValue.Create(trailPlayer.whoAmI),
        ["revision"] = trailRevision,
        ["latest"] = trailPlayer == null ? null : SerializePoint(lastTrailObservation),
        ["points"] = new JsonArray(teammateTrail.Select(point => (JsonNode)SerializePoint(point)).ToArray())
    };

    internal static JsonObject TeammateDemonstrationState()
    {
        if (Main.netMode == NetmodeID.MultiplayerClient) return null;
        var samples = new JsonArray();
        void Add(DemonstrationFrame frame) => samples.Add(new JsonArray(
            frame.Tick, frame.X, frame.Y, frame.Vx, frame.Vy, frame.AimX, frame.AimY,
            frame.Item, frame.Input, frame.Hook, frame.Cart));
        foreach (var frame in teammateDemonstration) Add(frame);
        if (samples.Count > 0 && teammateDemonstration.Last().Tick != lastDemonstrationFrame.Tick)
            Add(lastDemonstrationFrame);
        return new JsonObject
        {
            ["player_id"] = trailPlayer?.whoAmI,
            ["columns"] = "tick,x_px,y_px,vx_px_per_tick,vy_px_per_tick,aim_tile_x,aim_tile_y,held_item_type,input_mask,latched_projectile_type,minecart",
            ["input_mask"] = "bitwise OR: 1=jump, 2=right click, 4=left click, 8=left, 16=right, 32=up, 64=down, 128=grapple, 256=mount",
            ["sampling"] = "Post-update changes in controls, held item, velocity sign, latched hook or cart, plus latest tick. Keys may be held across rows.",
            ["learning"] = "Infer which inputs cause the effect. Keep necessary releases and timing. For travel, hand control back with momentum once the effect is achieved. Use observed state for variable phases. Don't replay the demonstrator's final idle or braking unless stopping is part of the requested skill.",
            ["interaction"] = "For a right click on a world tile inspect game_api({names:['interact']}) including optional modes. use_tile records a button, not a confirmed tile interaction. Follow supplies a reachable existing anchor as input.x and input.y in world tiles. Test your saved skill with exactly those two arguments on a live anchor before relying on automatic reuse.",
            ["verification"] = "Compare the demonstrated change in velocity or position against the interaction receipt or act({observe:true,steps}) motion_delta and observation.apex. Completed inputs alone prove nothing. If the effect is absent, inspect what happened and retry with a corrected method before returning to follow. Return the measurements and verify each revision.",
            ["track_hook_type"] = ProjectileID.TrackHook,
            ["samples"] = samples
        };
    }

    internal static bool FollowingHuman => BotState.Follow != null && CanFollowTeammate;

    static Chest HumanOpenChest() => HostedBot.IsActor && trailPlayer is { active: true, dead: false } leader
        && (uint)leader.chest < Main.chest.Length ? Main.chest[leader.chest] : null;

    internal static JsonObject HorizontalRunHistory()
    {
        if (horizontalInput == 0) return null;
        var previous = new JsonArray();
        foreach (var run in recentRuns)
            previous.Add(new JsonArray(run.Direction, run.Ticks, Math.Round(run.Dx)));
        return new JsonObject
        {
            ["direction"] = horizontalInput,
            ["held_ticks"] = lastTrailObservation.Tick - horizontalStart.Tick + 1,
            ["dx_since_first_sample"] = Math.Round(lastTrailObservation.X - horizontalStart.X),
            ["past_columns"] = new JsonArray("direction", "held_ticks", "dx_since_first_sample"),
            ["past"] = previous
        };
    }

    static (int Ticks, float Speed, float Dx)? BrakeSample(float vx)
    {
        if (vx == 0 || lastBrake.Count == 0) return null;
        int index = 0;
        float speed = Math.Abs(vx);
        while (index + 1 < lastBrake.Count && Math.Abs(lastBrake[index + 1].Vx) >= speed) index++;
        var sample = lastBrake[index];
        return (lastBrake.Count - index, Math.Abs(sample.Vx), (brakeEndX - sample.X) * Math.Clamp(vx / sample.Vx, -1f, 1f));
    }

    internal static JsonObject ObservedBraking(float vx) => BrakeSample(vx) is { } sample
        ? new JsonObject { ["ticks"] = sample.Ticks, ["speed"] = Math.Round(sample.Speed, 2),
            ["dx"] = Math.Round(sample.Dx, 1) } : null;

    static bool HeadUnderWater(Player p) => Collision.DrownCollision(
        new Microsoft.Xna.Framework.Vector2(p.position.X, p.position.Y), p.width, p.height, p.gravDir);

    internal static JsonObject LeaderVitals(Player p, JsonObject state = null)
    {
        state ??= new JsonObject();
        state["hp"] = p.statLife;
        state["max_hp"] = p.statLifeMax2;
        state["breath"] = p.breath;
        state["max_breath"] = p.breathMax;
        state["head_submerged"] = HeadUnderWater(p);
        state["can_breathe_submerged"] = p.gills || p.accMerman;
        state["suffocating"] = p.suffocating;
        state["potion_delay_ticks"] = p.potionDelay;
        return state;
    }

    internal static bool TakeLeaderAirWarning()
    {
        if (leaderAirWarningSent || trailPlayer is not { active: true, dead: false } p
            || p.gills || p.accMerman || p.breath >= p.breathMax
            || NavigationAirPocket.BreathBudget(p) > NavigationAirPocket.EscapeReserveFrames
            || !HeadUnderWater(p)) return false;
        leaderAirWarningSent = true;
        return true;
    }

    static JsonObject CarriedItems(Player player)
    {
        if (player == null) return null;
        static JsonArray Slots(IEnumerable<Item> items) => new(items
            .Select((item, slot) => (item, slot))
            .Where(entry => !entry.item.IsAir)
            .Select(entry => (JsonNode)new JsonObject
            {
                ["slot"] = entry.slot, ["type"] = entry.item.type, ["prefix"] = entry.item.prefix,
                ["name"] = entry.item.AffixName(), ["stack"] = entry.item.stack,
                ["favorited"] = entry.item.favorited, ["tag"] = $"[i:{entry.item.type}]"
            }).ToArray());
        return new JsonObject
        {
            ["player_id"] = player.whoAmI, ["name"] = player.name,
            ["inventory"] = Slots(player.inventory.Take(58)),
            ["armor"] = Slots(player.armor), ["misc_equips"] = Slots(player.miscEquips)
        };
    }

    internal static JsonObject TeammateState()
    {
        var bot = Main.LocalPlayer;
        if (!CanFollowTeammate || trailPlayer is not { active: true } leader || leader == bot) return null;
        var delta = leader.Center - bot.Center;
        var hits = new JsonArray();
        for (int i = teammateHits.Count - 1; i >= 0; i--)
        {
            var hit = teammateHits[i];
            if (!ValidTeammateHit(bot, hit)) continue;
            hits.Add(new JsonObject
            {
                ["tick"] = hit.Tick, ["damage"] = hit.Damage, ["npc_index"] = hit.Attacker.whoAmI,
                ["npc_type"] = hit.NpcType, ["via"] = hit.Projectile ? "projectile" : "contact"
            });
        }
        return LeaderVitals(leader, new JsonObject
        {
            ["id"] = leader.whoAmI, ["name"] = leader.name,
            ["held"] = leader.HeldItem?.Name, ["using_item"] = leader.controlUseItem || leader.itemAnimation > 0,
            ["pick_target"] = LeaderMining(leader) ? new JsonArray(leaderPick.X, leaderPick.Y) : null,
            ["assisting_mining"] = Actions.HelpMining,
            ["open_chest_tile"] = HumanOpenChest() is { } chest ? new JsonArray(chest.x, chest.y) : null,
            ["x"] = leader.position.X, ["y"] = leader.position.Y,
            ["vx"] = leader.velocity.X, ["vy"] = leader.velocity.Y,
            ["input_x"] = (leader.controlRight ? 1 : 0) - (leader.controlLeft ? 1 : 0),
            ["horizontal_run"] = FollowingHuman ? HorizontalRunHistory() : null,
            ["observed_braking"] = FollowingHuman ? ObservedBraking(leader.velocity.X) : null,
            ["dx"] = delta.X, ["dy"] = delta.Y, ["trace_revision"] = trailRevision,
            ["within_follow_range"] = AtTeammate(bot),
            ["recent_hit"] = hits.Count > 0 ? hits[0].DeepClone() : null,
            ["recent_hits"] = hits
        });
    }

    internal static void RecordTeammateHit(Player victim, NPC attacker, double damage, bool projectile)
    {
        if (victim != trailPlayer || attacker is not { active: true, friendly: false, townNPC: false } || damage <= 0) return;
        teammateHits.RemoveAll(hit => hit.Attacker.whoAmI == attacker.whoAmI || Main.GameUpdateCount - hit.Tick > 300);
        teammateHits.Add(new(victim, attacker, attacker.type, damage, Main.GameUpdateCount, projectile));
    }

    static bool ValidTeammateHit(Player bot, TeammateHit hit)
    {
        if (Main.GameUpdateCount - hit.Tick > 300
            || hit.Victim != trailPlayer || hit.Victim == bot || !hit.Victim.active || hit.Victim.dead
            || bot.hostile && PlayerCombat.TargetReason(bot, hit.Victim.whoAmI) == "") return false;
        var attacker = hit.Attacker;
        return attacker.active && attacker.type == hit.NpcType
            && (uint)attacker.whoAmI < (uint)Main.maxNPCs && Main.npc[attacker.whoAmI] == attacker
            && attacker.CanBeChasedBy(bot);
    }

    internal static Player DefenseLeader(Player bot) =>
        trailPlayer != null && HostedBot.CanAssistHuman(bot, trailPlayer) ? trailPlayer : null;

    internal static bool RecentlyHitTeammate(Player bot, NPC npc)
    {
        foreach (var hit in teammateHits)
            if (hit.Attacker == npc) return ValidTeammateHit(bot, hit);
        return false;
    }

    static JsonObject SerializePoint(TrailPoint point) => new()
    {
        ["tick"] = point.Tick, ["x"] = point.X, ["y"] = point.Y, ["vy"] = point.Vy
    };

    internal static Task<JsonObject> Call(string path, JsonObject args, CancellationToken token)
        => NativeAgent.OnMain(() => CallOnMain(path, args, token), token);

    static JsonObject CallOnMain(string path, JsonObject args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (path == "/act" && args?["combat_candidate"] != null)
        {
            args = CombatForecast.Prepare(args);
            if (args["error"] != null) return args;
        }
        var response = HttpServerSystem.Dispatch(path, args?.ToJsonString(ModelJson) ?? "{}");
        var result = JsonNode.Parse(response.Body) as JsonObject
            ?? throw new InvalidOperationException($"{path} 未返回 JSON 对象。");
        if (response.Status >= 400 && result["error"] == null) result["error"] = $"status {response.Status}";
        if (response.Status < 400 && path is "/swap" or "/quick_heal")
            WorldFramesRequired = Math.Max(WorldFramesRequired, 2);
        return result;
    }

    internal static ref int WorldFramesRequired => ref BotState.WorldFramesRequired;

    public static Task<string> State(CancellationToken token, bool includeTiles = false, bool includeWatchHistory = false) =>
        State(token, includeTiles, includeWatchHistory, null);

    public static Task<string> State(CancellationToken token, bool includeTiles, bool includeWatchHistory,
        JsonArray fields) => State(token, includeTiles, includeWatchHistory, fields, OpeningAction.Value);

    static Task<string> State(CancellationToken token, bool includeTiles, bool includeWatchHistory,
        JsonArray fields, JsonObject openingAction) => NativeAgent.OnMain(() =>
    {
        string[] selected = fields?.Select(field => field.GetValue<string>()).Distinct().ToArray();
        if (selected is { Length: 0 } || selected?.Any(string.IsNullOrWhiteSpace) == true)
            throw new ArgumentException("fields需要至少一个顶层状态字段名。");
        if (selected is ["teammate"])
            return new JsonObject { ["teammate"] = TeammateState(), ["snapshot_tick"] = Main.GameUpdateCount }.ToJsonString(ModelJson);
        Plan.Observe(AgentTaskEvidence.Measure);
        if (selected is ["codex_goal"])
            return new JsonObject { ["codex_goal"] = NativeAgent.GoalState, ["snapshot_tick"] = Main.GameUpdateCount }.ToJsonString(ModelJson);
        if (selected is ["teammate_trail"])
            return new JsonObject { ["teammate_trail"] = TeammateTrailState(), ["snapshot_tick"] = Main.GameUpdateCount }.ToJsonString(ModelJson);
        if (selected is ["teammate_demonstration"])
            return new JsonObject { ["teammate_demonstration"] = TeammateDemonstrationState(), ["snapshot_tick"] = Main.GameUpdateCount }.ToJsonString(ModelJson);
        bool Includes(string field) => selected == null || selected.Contains(field);
        JsonObject snapshot = null;
        JsonObject ReadSnapshot()
        {
            if (snapshot != null) return snapshot;
            snapshot = JsonNode.Parse(StateSerializer.ToJson(StateSnapshotPlayer.ReadSnapshotOnMain())) as JsonObject ?? new();
            if (!includeTiles && Includes("tiles") && snapshot["tiles"] is JsonObject tiles)
            {
                tiles.Remove("rows");
                tiles["deferred"] = true;
                tiles["detail_request"] = new JsonObject { ["tool"] = "get_state", ["args"] = new JsonObject { ["include_tiles"] = true } };
            }
            return snapshot;
        }
        var state = selected == null ? ReadSnapshot() : new JsonObject();
        if (Includes("world"))
        {
            var world = (ReadSnapshot()["world"] ??= new JsonObject()).AsObject();
            world["name"] = Main.worldName;
            world["id"] = NativeAgent.WorldKey;
            world["size_tiles"] = new JsonArray(Main.maxTilesX, Main.maxTilesY);
            world["spawn_tile"] = new JsonArray(Main.spawnTileX, Main.spawnTileY);
            world["difficulty"] = Main.GameMode switch { 0 => "classic", 1 => "expert", 2 => "master", 3 => "journey", _ => Main.GameMode.ToString() };
            world["primary_evil"] = WorldGen.crimson ? "crimson" : "corruption";
            if (world["downed"] is JsonObject downed)
            {
                downed["queen_bee"] = NPC.downedQueenBee;
                downed["destroyer"] = NPC.downedMechBoss1;
                downed["twins"] = NPC.downedMechBoss2;
                downed["skeletron_prime"] = NPC.downedMechBoss3;
                downed["plantera"] = NPC.downedPlantBoss;
                downed["golem"] = NPC.downedGolemBoss;
                downed["moon_lord"] = NPC.downedMoonlord;
            }
        }
        if (Includes("terrain")) state["terrain"] = TerrainInspection.Read(6);
        if (Includes("invasion")) state["invasion"] = InvasionStatus();
        var healthPlayer = Main.LocalPlayer;
        if (selected?.Contains("opportunities") == true)
            state["opportunities"] = ExplorationOpportunities.Snapshot(healthPlayer);
        if (Includes("upcoming_boss")) state["upcoming_boss"] = NativeAgent.UpcomingBoss(healthPlayer);
        if (Includes("enemies") && ReadSnapshot()["enemies"] is JsonArray enemies)
            foreach (var enemy in enemies.OfType<JsonObject>())
            {
                int who = Int(enemy, "who", -1);
                if (who < 0 || who >= Main.maxNPCs) continue;
                var npc = Main.npc[who];
                if (!npc.active || npc.type != Int(enemy, "type", -1)) { enemy["observation_stale"] = true; continue; }
                enemy["attackable"] = npc.CanBeChasedBy(healthPlayer);
                enemy["contact_damage"] = npc.damage;
                enemy["defense"] = npc.defense;
                enemy["dont_take_damage"] = npc.dontTakeDamage;
                enemy["immortal"] = npc.immortal;
            }
        if (Includes("movement_capabilities")) state["movement_capabilities"] = new JsonObject
        {
            ["no_fall_damage"] = healthPlayer.noFallDmg, ["fall_start_tile_y"] = healthPlayer.fallStart,
            ["extra_fall_tiles"] = healthPlayer.extraFall, ["extra_jump_usable"] = healthPlayer.AnyExtraJumpUsable(),
            ["wing_time_frames"] = healthPlayer.wingTime, ["water_walk"] = healthPlayer.waterWalk || healthPlayer.waterWalk2,
            ["featherfall"] = healthPlayer.slowFall, ["gravity_control"] = healthPlayer.gravControl || healthPlayer.gravControl2,
            ["breath"] = healthPlayer.breath, ["max_breath"] = healthPlayer.breathMax,
            ["fall_forecast"] = NavigationSurvival.AssessFall(healthPlayer),
            ["grapple"] = JevariaCombat.GameMovement.GrappleState(healthPlayer, selected != null)
        };
        if (Includes("health_dynamics")) state["health_dynamics"] = new JsonObject
        {
            ["tick"] = Main.GameUpdateCount, ["hp"] = healthPlayer.statLife, ["dead"] = healthPlayer.dead,
            ["life_regen_raw"] = healthPlayer.lifeRegen, ["life_regen_count_raw"] = healthPlayer.lifeRegenCount,
            ["regen_direction"] = healthPlayer.lifeRegen < 0 ? "damage" : healthPlayer.lifeRegen > 0 ? "healing" : "neutral"
        };
        if (selected?.Contains("player") == true)
            state["player"] = JsonNode.Parse(StateSnapshotPlayer.ReadPlayerJsonOnMain()) ?? new JsonObject();
        if (state["player"] is JsonObject observedPlayer)
        {
            observedPlayer["tick"] = Main.GameUpdateCount;
            observedPlayer["hp"] = healthPlayer.statLife;
            observedPlayer["max_hp"] = healthPlayer.statLifeMax2;
            observedPlayer["breath"] = healthPlayer.breath;
            observedPlayer["max_breath"] = healthPlayer.breathMax;
            observedPlayer["coins"] = Math.Min(int.MaxValue, Terraria.Utils.CoinsCount(out _, healthPlayer.inventory));
            observedPlayer["pos"] = new JsonObject { ["x"] = healthPlayer.position.X, ["y"] = healthPlayer.position.Y };
            observedPlayer["vel"] = new JsonObject { ["x"] = healthPlayer.velocity.X, ["y"] = healthPlayer.velocity.Y };
            observedPlayer["dash"] = DashState(healthPlayer);
            observedPlayer["dead"] = Main.LocalPlayer.dead;
            observedPlayer["suffocating"] = Main.LocalPlayer.suffocating;
            observedPlayer["minecart"] = healthPlayer.mount.Active && healthPlayer.mount.Cart;
            observedPlayer["honey_slowed"] = healthPlayer.honeyWet && !healthPlayer.ignoreWater;
            observedPlayer["potion_delay_ticks"] = Main.LocalPlayer.potionDelay;
            AddMovementEvasion(observedPlayer);
            observedPlayer["biome_flags"] = new JsonObject { ["jungle"] = healthPlayer.ZoneJungle,
                ["crimson"] = healthPlayer.ZoneCrimson, ["corruption"] = healthPlayer.ZoneCorrupt,
                ["hallow"] = healthPlayer.ZoneHallow, ["dungeon"] = healthPlayer.ZoneDungeon,
                ["desert"] = healthPlayer.ZoneDesert, ["snow"] = healthPlayer.ZoneSnow, ["ocean"] = healthPlayer.ZoneBeach,
                ["underground_desert"] = healthPlayer.ZoneUndergroundDesert };
            int wallType = Main.tile[(int)healthPlayer.Center.X / 16, (int)healthPlayer.Center.Y / 16].WallType;
            observedPlayer["background_wall"] = new JsonObject { ["type"] = wallType,
                ["spider"] = wallType == Terraria.ID.WallID.SpiderUnsafe };
            var ground = new JsonArray();
            int groundY = (int)(healthPlayer.position.Y + healthPlayer.height + 1) / 16;
            for (int x = (int)healthPlayer.position.X / 16; x <= (int)(healthPlayer.position.X + healthPlayer.width - 1) / 16; x++)
                if (WorldGen.InWorld(x, groundY)) ground.Add(new JsonObject { ["x"] = x, ["y"] = groundY,
                    ["type"] = Main.tile[x, groundY].HasTile ? (int)Main.tile[x, groundY].TileType : -1 });
            observedPlayer["ground_tiles"] = ground;
        }
        if (Includes("depth")) state["depth"] = new JsonObject
        {
            ["tick"] = Main.GameUpdateCount, ["player_center_y_tiles"] = healthPlayer.Center.Y / 16,
            ["world_surface_y_tiles"] = Main.worldSurface, ["rock_layer_y_tiles"] = Main.rockLayer,
            ["sky"] = healthPlayer.ZoneSkyHeight, ["surface"] = healthPlayer.ZoneOverworldHeight,
            ["underground"] = healthPlayer.ZoneDirtLayerHeight, ["cavern"] = healthPlayer.ZoneRockLayerHeight,
            ["underworld"] = healthPlayer.ZoneUnderworldHeight
        };
        if (Includes("agent")) state["agent"] = new JsonObject
        {
            ["status"] = NativeAgent.Status, ["auto_dodge"] = AgentPermissions.Dodge,
            ["auto_attack"] = AgentPermissions.Attack, ["player_id"] = Main.LocalPlayer.whoAmI,
            ["pvp"] = Main.LocalPlayer.hostile, ["team"] = Main.LocalPlayer.team,
            ["instruction_player_id"] = AgentNetwork.OwnerPlayer,
            ["api_revision"] = ApiRevision,
            ["combat_weapon_type"] = CombatLoadout.PreferredType,
            ["navigation_arrivals"] = Actions.NavigationArrivals,
            ["contact_escape_active"] = ContactEscapeActive,
            ["pvp_target"] = PvpDuel.Active ? PvpDuel.Target : PlayerCombat.Target
        };
        if (Includes("agent") && HostedBot.IsActor)
        {
            state["agent"]["bot_inbox_unread"] = NativeAgent.HostedUnread(healthPlayer);
            state["agent"]["bot_updates"] = NativeAgent.HostedUpdates(healthPlayer);
        }
        if (Includes("other_players")) state["other_players"] = OtherPlayers();
        if (selected?.Contains("teammate") == true) state["teammate"] = TeammateState();
        if (selected?.Contains("teammate_inventory") == true)
            state["teammate_inventory"] = CarriedItems(DefenseLeader(healthPlayer));
        if (selected?.Contains("self_inventory") == true) state["self_inventory"] = CarriedItems(healthPlayer);
        if (selected?.Contains("decision_first_action") == true) state["decision_first_action"] = openingAction?.DeepClone();
        if (selected?.Contains("teammate_trail") == true) state["teammate_trail"] = TeammateTrailState();
        if (selected?.Contains("teammate_demonstration") == true) state["teammate_demonstration"] = TeammateDemonstrationState();
        if (Includes("combat")) state["combat"] = PvpDuel.Report();
        if (Includes("inventory_slots")) state["inventory_slots"] = PvpInventory.Snapshot();
        if (selected?.Contains("return_travel") == true)
        {
            bool bed = healthPlayer.SpawnX >= 0 && healthPlayer.SpawnY >= 0;
            state["return_travel"] = new JsonObject
            {
                ["allow_recall"] = AllowTaskRecall,
                ["world_spawn_tile"] = new JsonArray(Main.spawnTileX, Main.spawnTileY),
                ["bed_spawn_tile"] = bed ? new JsonArray(healthPlayer.SpawnX, healthPlayer.SpawnY) : null,
                ["recall_items"] = new JsonArray(healthPlayer.inventory.Take(50).Select((item, slot) => (item, slot))
                    .Where(e => !e.item.IsAir && IsRecallItem(e.item.type)).Select(e => (JsonNode)new JsonObject
                    {
                        ["slot"] = e.slot, ["type"] = e.item.type, ["name"] = e.item.Name,
                        ["stack"] = e.item.stack, ["consumable"] = e.item.consumable
                    }).ToArray())
            };
        }
        JsonObject StorageSlots(int start)
        {
            var slots = new JsonObject();
            for (int slot = 0; slot < 4 && start + slot < healthPlayer.inventory.Length; slot++)
            {
                var item = healthPlayer.inventory[start + slot];
                if (item == null || item.IsAir) continue;
                slots[slot.ToString()] = new JsonObject { ["type"] = item.type, ["prefix"] = item.prefix,
                    ["stack"] = item.stack, ["name"] = item.Name };
            }
            return slots;
        }
        if (Includes("ammo_slots")) state["ammo_slots"] = StorageSlots(54);
        if (Includes("coin_slots")) state["coin_slots"] = StorageSlots(50);
        if (selected?.Contains("inventory_counts") == true)
            state["inventory_counts"] = new JsonObject(healthPlayer.inventory.Take(58)
                .Where((item, slot) => (slot < 50 || slot >= 54) && !item.IsAir && item.stack > 0)
                .GroupBy(item => item.type).Select(group => new KeyValuePair<string, JsonNode>(group.Key.ToString(), JsonValue.Create(group.Sum(item => item.stack)))));
        if (Includes("healing_items")) state["healing_items"] = new JsonArray(Main.LocalPlayer.inventory.Take(50)
            .Select((item, slot) => (item, slot)).Where(entry => !entry.item.IsAir && entry.item.healLife > 0)
            .Select(entry => (JsonNode)new JsonObject { ["slot"] = entry.slot, ["type"] = entry.item.type,
                ["stack"] = entry.item.stack, ["base_heal_life"] = entry.item.healLife,
                ["consumable"] = entry.item.consumable }).ToArray());
        if (Includes("task_plan")) state["task_plan"] = Plan.Summary();
        if (selected?.Contains("task_loot_needs") == true)
            state["task_loot_needs"] = TaskLootNeeds(healthPlayer);
        if (Includes("permanent_max_health")) state["permanent_max_health"] = healthPlayer.statLifeMax;
        if (Includes("last_damage")) state["last_damage"] = LastDamage?.DeepClone();
        if (Includes("last_death")) state["last_death"] = LastDeath?.DeepClone();
        if (Includes("last_automatic_heal")) state["last_automatic_heal"] = LastAutomaticHeal?.DeepClone();
        if (Includes("contact_escape")) state["contact_escape"] = LastContactEscape?.DeepClone();
        if (Includes("script_workflows")) state["script_workflows"] = new JsonObject(Workflows.Select(workflow =>
            KeyValuePair.Create(workflow.Key, (JsonNode)workflow.Value.Summary())));
        if (Includes("action_tasks")) state["action_tasks"] = Actions.Summary();
        if (Includes("dag_continuation")) state["dag_continuation"] = LastContinuation?.DeepClone();
        if (Includes("local_intents")) state["local_intents"] = AgentScript.IntentStatus;
        if (Includes("execution_continuity")) state["execution_continuity"] = ExecutionContinuity?.DeepClone();
        if (Includes("action_frame_audit")) state["action_frame_audit"] = ActionFrameAudit();
        if (Includes("parallel_agent_receipts")) state["parallel_agent_receipts"] = NativeAgent.ParallelReceipts;
        if (Includes("last_route_loot")) state["last_route_loot"] = LastRouteLoot?.DeepClone();
        if (Includes("control_overrides")) state["control_overrides"] = Control.Snapshot();
        if (Includes("control_execution")) state["control_execution"] = ControlSession.Snapshot();
        if (Includes("idle_defense_active")) state["idle_defense_active"] = FightCoordinator.IsIdleDefending;
        if (Includes("ammo_supply")) state["ammo_supply"] = CombatLoadout.AmmoSupply(healthPlayer);
        if (Includes("watch")) state["watch"] = includeWatchHistory ? Watches.Snapshot() : Watches.Summary();
        if (Includes("task_policy")) state["task_policy"] = TaskPolicyStatus();
        if (Includes("recovery")) state["recovery"] = Recovery.Snapshot();
        if (Includes("codex_goal")) state["codex_goal"] = NativeAgent.GoalState;
        if (Includes("goal_verification"))
        {
            var verification = Plan.VerifyFinal(AgentTaskEvidence.Measure);
            verification.Remove("plan");
            state["goal_verification"] = verification;
        }
        if (Includes("boss_control")) state["boss_control"] = BossStatus();
        if (Includes("equipment_slots")) state["equipment_slots"] = Equipment.Snapshot();
        if (selected != null)
        {
            var projected = new JsonObject();
            var unknown = new List<string>();
            foreach (string field in selected)
            {
                if (field.StartsWith("watch_event/", StringComparison.Ordinal) && int.TryParse(field["watch_event/".Length..], out int id))
                {
                    projected[field] = Watches.EventById(id);
                    continue;
                }
                if (!state.TryGetPropertyValue(field, out var value) && !ReadSnapshot().TryGetPropertyValue(field, out value))
                    unknown.Add(field);
                else projected[field] = value?.DeepClone();
            }
            if (unknown.Count > 0)
            {
                projected["error"] = "unknown_state_fields";
                projected["detail"] = "未知状态字段：" + string.Join(",", unknown);
                projected["unknown_fields"] = JsonSerializer.SerializeToNode(unknown);
                projected["hint"] = "Request only state fields. Call separate tools by name instead of passing tool names as fields.";
            }
            state = projected;
            state["snapshot_tick"] = Main.GameUpdateCount;
        }
        return state.ToJsonString(ModelJson);
    }, token);

    static JsonArray OtherPlayers()
    {
        var players = new JsonArray();
        var local = Main.LocalPlayer;
        for (int id = 0; id < Main.maxPlayers; id++)
        {
            var other = Main.player[id];
            if (other == null || !other.active || id == local.whoAmI) continue;
            var entry = new JsonObject
            {
                ["id"] = id, ["name"] = other.name, ["hp"] = other.statLife, ["dead"] = other.dead,
                ["pvp"] = other.hostile, ["team"] = other.team,
                ["pos"] = new JsonObject { ["x"] = other.position.X, ["y"] = other.position.Y },
                ["pvp_block_reason"] = PlayerCombat.TargetReason(local, id)
            };
            if (HostedBot.GetPlayer(id) != null) entry["hosted_bot"] = true;
            players.Add(entry);
        }
        return players;
    }

    static JsonObject BossStatus(bool fresh = false)
    {
        var backend = DecisionBackend.Select();
        var movement = fresh ? new JevariaCombat.GameSensor { MovementReserveScale = Dodge.MovementReserveScale }
            .Capture(Main.LocalPlayer, 0, JevariaCombat.DodgeIntent.Idle, 0) : Dodge.Snapshot;
        return new JsonObject
        {
            ["attack_enabled"] = Combat.Enabled, ["movement_enabled"] = Dodge.Enabled,
            ["attack_permitted"] = AgentPermissions.Attack, ["movement_permitted"] = AgentPermissions.Dodge,
            ["manual_control"] = Manual.On, ["pvp_active"] = PvpDuel.Active,
            ["inventory_open"] = Main.playerInventory,
            ["input_gate"] = Manual.On ? "manual" : Main.gameMenu ? "game_menu" : Main.playerInventory && !NativeAgent.Processing ? "inventory_open" : null,
            ["movement_reserve_scale"] = Dodge.MovementReserveScale,
            ["tactical_notes"] = BossTactics,
            ["honey_slowed"] = Main.LocalPlayer.honeyWet && !Main.LocalPlayer.ignoreWater,
            ["movement_snapshot"] = movement != null ? new JsonObject
            {
                ["source"] = fresh ? "live_preview" : "jev_request",
                ["captured_tick"] = movement.Tick, ["reserve_scale"] = movement.MovementReserveScale,
                ["velocity_pixels_per_tick"] = new JsonObject { ["x"] = movement.Player.Velocity.X, ["y"] = movement.Player.Velocity.Y },
                ["extra_jump_available"] = movement.CanDoubleJump, ["wing_time_available"] = movement.CanFly,
                ["hook_equipped"] = movement.HasHook, ["vertical_mount_equipped"] = movement.HasMount,
                ["solid_room_tiles"] = new JsonObject { ["left"] = movement.SolidDistances.Left / 16,
                    ["right"] = movement.SolidDistances.Right / 16, ["up"] = movement.SolidDistances.Up / 16, ["down"] = movement.SolidDistances.Down / 16 },
                ["options"] = new JsonArray(movement.AvailableActions.Select(option => (JsonNode)new JsonObject
                    { ["direction"] = option.Intent.Direction.ToString(), ["horizontal"] = option.Intent.HorizontalSize.ToString(),
                        ["vertical"] = option.Intent.VerticalSize.ToString() }).ToArray())
            } : null,
            ["attack_state"] = Combat.Last, ["movement_state"] = Dodge.Last,
            ["preferred_weapon_type"] = CombatLoadout.PreferredType, ["held_weapon_type"] = Main.LocalPlayer.HeldItem.type,
            ["recent_boss_damage_per_second"] = Dodge.BossDps,
            ["decision_provider"] = backend.Provider, ["requires_typesafe_key"] = !backend.UsesOpenAi,
            ["config_key_present"] = !string.IsNullOrWhiteSpace(Config.I.TypeSafeKey),
            ["key_available"] = !string.IsNullOrWhiteSpace(backend.Key),
            ["active_bosses"] = new JsonArray(Main.npc.Where(n => n != null && n.active && n.boss && n.life > 0)
                .Select(n => (JsonNode)new JsonObject { ["type"] = n.type, ["hp"] = n.life,
                    ["x"] = n.Center.X, ["y"] = n.Center.Y }).ToArray())
        };
    }

    static void AddMovementEvasion(JsonObject player)
    {
        uint revision = FightCoordinator.EvasionRevision;
        if (revision != 0)
            player["movement_evasion"] = new JsonObject
            {
                ["revision"] = revision, ["active"] = FightCoordinator.OwnsEvadeInput
            };
    }

    static Task<JsonObject> ObserveAction(CancellationToken token) => NativeAgent.OnMain(() =>
    {
        var player = Main.LocalPlayer;
        return new JsonObject { ["hp"] = player.statLife, ["max_hp"] = player.statLifeMax2, ["dead"] = player.dead,
            ["pos"] = new JsonObject { ["x"] = player.position.X, ["y"] = player.position.Y },
            ["inventory_slots"] = new JsonArray(PvpInventory.Snapshot().Where(item => item["type"].GetValue<int>() > 0 && item["stack"].GetValue<int>() > 0)
                .Select(item => item.DeepClone()).ToArray()), ["inventory_empty_slots_omitted"] = true,
            ["permanent_max_health"] = player.statLifeMax };
    }, token);

    static Dictionary<string, int> Inventory()
    {
        var items = new Dictionary<string, int>();
        foreach (var item in Main.LocalPlayer.inventory)
            if (item != null && !item.IsAir) items[item.Name] = items.GetValueOrDefault(item.Name) + item.stack;
        return items;
    }

    static Task<string> Result(JsonObject result, Dictionary<string, int> before, CancellationToken token,
        (JsonObject EscapeBefore, bool Started) act) => NativeAgent.OnMain(() =>
    {
        Plan.Observe(AgentTaskEvidence.Measure);
        var player = Main.LocalPlayer;
        if (act.Started && LastContactEscape is { } escape && !ReferenceEquals(act.EscapeBefore, escape)
            && Text(result, "outcome") != "interrupted_by_death")
        {
            result["error"] = "act_contact_escape";
            result["outcome"] = "interrupted";
            result["contact_escape"] = escape.DeepClone();
        }
        var now = Inventory();
        var got = new JsonObject(); var lost = new JsonObject(); var progress = new JsonObject();
        foreach (var item in now)
            if (item.Value > before.GetValueOrDefault(item.Key)) got[item.Key] = item.Value - before.GetValueOrDefault(item.Key);
        foreach (var item in before)
            if (item.Value > now.GetValueOrDefault(item.Key)) lost[item.Key] = item.Value - now.GetValueOrDefault(item.Key);
        foreach (var item in Tracking) progress[item.Key] = $"{now.GetValueOrDefault(item.Key)}/{item.Value}";
        result["state"] = new JsonObject
        {
            ["pos"] = new JsonObject { ["x"] = ActExecutor.OriginCx(player), ["y"] = ActExecutor.OriginCy(player) },
            ["hp"] = player.statLife, ["on_ground"] = player.velocity.Y == 0f
        };
        if (act.Started) AddMovementEvasion(result["state"].AsObject());
        result["got"] = got; result["lost"] = lost;
        result["task_plan"] = Plan.Summary();
        if (NativeAgent.GoalState?["host_wall_elapsed_seconds"] is JsonNode elapsed)
            result["goal_elapsed_seconds"] = elapsed.DeepClone();
        if (progress.Count > 0) result["进度"] = progress;
        return result.ToJsonString();
    }, token);

    internal static async Task<JsonObject> Wait(string path, string active, string stop, int seconds, CancellationToken token,
        Func<double, Task<JsonObject>> navigationProgress = null, JsonObject reactionContext = null,
        Func<JsonObject, Task> onCompleted = null, Func<CancellationToken, Task> restart = null)
    {
        bool fighting = stop == "/fight";
        var pursuit = path == "/act_status" ? AgentScript.CurrentReactions.Value?.MotionLeader : null;
        var stopArgs = fighting ? new JsonObject { ["active"] = false } : null;
        async Task StopAction()
        {
            var result = await Call(stop, stopArgs, token);
            if (Rejected(result)) throw new InvalidOperationException($"{stop} 停止动作被拒绝：{result}");
        }
        try
        {
            var timer = Stopwatch.StartNew();
            var frozenAtStart = NativeAgent.FrozenTime();
            double Elapsed() => (timer.Elapsed - (NativeAgent.FrozenTime() - frozenAtStart)).TotalSeconds;
            while (seconds <= 0 || Elapsed() < seconds)
            {
                var (dead, status) = await NativeAgent.OnNextUpdate(() =>
                {
                    var player = Main.LocalPlayer;
                    if (player.dead) return (true, (JsonObject)null);
                    var state = CallOnMain(path, null, token);
                    if (pursuit != null && FollowingHuman && Bool(state, active)
                        && PursuitPassedStop(pursuit, player, trailPlayer, trailRevision))
                    {
                        var stopped = CallOnMain(stop, stopArgs, token);
                        if (Rejected(stopped)) return (false, stopped);
                        state[active] = false;
                        state["outcome"] = "follow_interrupted";
                        DiagLog.Write($"[follow-motion-release] gap={trailPlayer.Center.X - player.Center.X:F1} vx={player.velocity.X:F2} leader_vx={trailPlayer.velocity.X:F2}");
                    }
                    return (false, state);
                }, token);
                if (dead)
                {
                    await StopAction();
                    return new JsonObject { ["outcome"] = "interrupted_by_death" };
                }
                if (Rejected(status)) throw new InvalidOperationException($"{path} 状态查询被拒绝：{status}");
                if (active == "nav" ? Bool(status, "done") || Text(status, "status") == "failed" : !Bool(status, active))
                {
                    if (onCompleted != null) await onCompleted(status);
                    if (reactionContext != null && !fighting)
                        await ReactAtBoundary(token, context: reactionContext, includeTick: false);
                    return status;
                }
                if (reactionContext != null && fighting)
                    await ReactAtBoundary(token, context: reactionContext);
                else if (reactionContext != null)
                {
                    JsonObject completed = null;
                    await ReactAtBoundary(token, pause: async ct =>
                    {
                        if (restart != null)
                        {
                            await StopAction();
                            await NativeAgent.OnMain(() => { Halt.All(); return true; }, ct);
                            return;
                        }
                        if (completed != null) return;
                        int remaining = seconds <= 0 ? 0 : Math.Max(1, (int)Math.Ceiling(seconds - Elapsed()));
                        completed = await Wait(path, active, stop, remaining, ct, navigationProgress, onCompleted: onCompleted);
                    }, resume: restart, context: reactionContext);
                    if (completed != null) return completed;
                }
                if (navigationProgress != null)
                {
                    var stalled = await navigationProgress(Elapsed());
                    if (stalled != null)
                    {
                        await StopAction();
                        await NativeAgent.OnMain(() => { DiagLog.Write("[agent_navigation_interrupted] " + stalled.ToJsonString()); return true; }, token);
                        return stalled;
                    }
                }
            }
            await StopAction();
            var final = await Call(path, null, token);
            final["outcome"] = "timeout";
            if (onCompleted != null) await onCompleted(final);
            return final;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception failure)
        {
            try { await StopAction(); }
            catch (OperationCanceledException) { throw; }
            catch (Exception cleanup) { throw new AggregateException("读取执行状态失败，停止动作也失败。", failure, cleanup); }
            throw;
        }
    }

    static long invocationSequence;
    internal static ref int QueriesInFlight => ref BotState.QueriesInFlight;
    static readonly AsyncLocal<long> scriptInvocation = new();
    static bool ReadsHousing(string name, JsonObject args) => name == "housing" && Text(args, "action") is "list" or "check";
    static bool ObservationTool(string name, JsonObject args = null) => name is "get_state" or "game_api" or "game_catalog" or "find_tiles" or "inspect_terrain" or "block_region"
        or "pylon_list" or "fishing_status" or "shop_list" or "npc_dialogue_status"
        or "find_descent" or "find_biome" or "find_pyramids" or "early_descent" or "invasion_status"
        or "terrain_map" or "ui_snapshot" or "opportunity_assess" or "nearby_drops" or "combat_assess" or "movement_preview" or "jev_judge" or "item_info" or "wiki_search" or "wiki_page"
        or "recipe" or "script_program" or "script_report" or "gather_observe" or "equipment_list" or "inventory_review" or "boss_status" or "action_query"
        or "find_descent" or "descent_route" or "slot_state" or "craft_recipes" or "mod_input_list"
        || name == "task_policy" && args?["operation"] is JsonValue operation
            && operation.TryGetValue<string>(out string requested) && requested == "get";
    internal static readonly AsyncLocal<JsonObject> OpeningAction = new();

    public static async Task<string> Execute(string name, JsonObject args, CancellationToken token)
    {
        if (name == "follow_teammate" && Text(args, "mode") is "teleport" or "teleport_and_follow"
            && OpeningAction.Value is { } first && first["teleported_to_player"]?.GetValue<bool>() == true)
        {
            DiagLog.Write("[bot-rendezvous] already performed by Decision for this instruction");
            if (Text(args, "mode") == "teleport" || first["action"]?.ToString() == "teleport_and_follow")
                return new JsonObject { ["already_teleported"] = true, ["original_handle"] = first["handle"]?.DeepClone() }.ToJsonString();
            args = new JsonObject { ["mode"] = "follow" };
        }
        long id = Interlocked.Increment(ref invocationSequence);
        long started = Stopwatch.GetTimestamp();
        bool query = ObservationTool(name, args) || ReadsHousing(name, args);
        if (query) Interlocked.Increment(ref QueriesInFlight);
        DiagLog.Write($"[agent_tool_begin] id={id} name={name} timestamp={started} node={ActionTasks.NodeContext.Value}");
        try { return await ExecuteObserved(name, args, token); }
        finally
        {
            if (query) Interlocked.Decrement(ref QueriesInFlight);
            DiagLog.Write($"[agent_tool_end] id={id} name={name} elapsed_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
        }
    }

    static JsonObject BusyAction(string handle) => new()
    {
        ["error"] = "action_busy", ["detail"] = "已有动作持有输入；可用 action_queue 排队后继，或用 action_control 暂停或取消。",
        ["active_handle"] = handle, ["action_tasks"] = Actions.Summary(),
    };

    static async Task<string> ExecuteObserved(string name, JsonObject args, CancellationToken token)
    {
        if (name == "bot_message")
            return (await NativeAgent.OnMain(() => NativeAgent.HostedMessage(Text(args, "operation"),
                Int(args, "player_id", -1), Text(args, "text")), token)).ToJsonString();
        if (name == "script_report") return AgentModelOutput.Read(Text(args, "id")).ToJsonString(ModelJson);
        string taskNode = ActionTasks.NodeContext.Value;
        if (name == "action_control" && Text(args, "command") == "resume")
        {
            var completed = Actions.Summary().FirstOrDefault(a => a["handle"]?.ToString() == Text(args, "handle")
                && a["status"]?.ToString() == "completed");
            if (completed != null && (args["args"] == null || JsonNode.DeepEquals(args["args"], completed["args"])))
            {
                var observed = await Actions.Query(Text(args, "handle"), 0, token);
                observed["no_action"] = "already_completed";
                await NativeAgent.OnMain(() =>
                {
                    Watches.AcknowledgeCompletion(observed);
                    Recovery.Record(name, args, observed.ToJsonString());
                    return true;
                }, token);
                return observed.ToJsonString();
            }
        }
        bool readsHousing = ReadsHousing(name, args);
        (int X, int Y)? surveyOrigin = name == "gather" && args["source_area"] == null
            ? await NativeAgent.OnMain(() => (ActExecutor.OriginCx(Main.LocalPlayer), ActExecutor.OriginCy(Main.LocalPlayer)), token)
            : null;
        if (!ObservationTool(name, args) && !readsHousing && Recovery.Revision > 0
            && await NativeAgent.OnMain(() => Recovery.Denied(name, args, surveyOrigin,
                (x, y) => Reach.CanInteract(Main.LocalPlayer, x, y)), token))
            return new JsonObject { ["error"] = "repeated_failure_blocked", ["detail"] = "相同参数已失败3次，必须修正方案。",
                ["recovery"] = await NativeAgent.OnMain(Recovery.Snapshot, token) }.ToJsonString();
        bool needsLivingPlayer = AgentControlSession.ActionTool(name) && !readsHousing
            || name is "combat_start" or "duel_player" or "set_combat"
            || name == "action_control" && Text(args, "command") == "resume";
        if (needsLivingPlayer
            && await NativeAgent.OnMain(() => Main.LocalPlayer.dead, token))
        {
            while (await NativeAgent.OnMain(() => Main.LocalPlayer.dead, token)) await Task.Delay(250, token);
            return new JsonObject { ["outcome"] = "interrupted_by_death",
                ["detail"] = "Respawned; re-evaluate this action against fresh state instead of replaying its old arguments.",
                ["state_after_respawn"] = JsonNode.Parse(await State(token, false, false,
                    new JsonArray("player"))) }.ToJsonString();
        }
        bool external = name is "nav_to" or "mine" or "mine_vein" or "chop_wood" or "use_item"
            or "place_at" or "build_bridge" or "act" or "interact" or "loot_all" or "craft_into_inventory" or "inventory_swap" or "combat_reposition"
            or "gather" or "collect_treasure" or "build_house" or "hell_run" or "equip_item" or "open_item" or "inventory_give" or "inventory_drop" or "inventory_trash" or "npc_chat"
            or "slot_click" or "container_action" or "game_input" or "craft_recipe" or "mod_input" or "ui_click"
            or "pylon_use" or "reforge" or "fish" or "container_transfer" or "craft_to_slot" or "shop_buy" or "shop_sell" || name == "housing" && !readsHousing;
        bool action = external || name is "fight" or "fight_player";
        bool startsPrimary = name == "follow_teammate" || name == "action_start" && Text(args, "tool") != "fight";
        if ((external || startsPrimary) && string.IsNullOrEmpty(taskNode)
            && await NativeAgent.OnMain(() => Plan.RequiresNodeExecution, token))
            return new JsonObject { ["error"] = "dag_node_required",
                ["detail"] = "动作需要所属DAG节点。执行原脚本用run_script({task_node:id})；临时恢复用run_script({task_node:id,workflow:'独立恢复名称',code:'恢复代码'})，原节点脚本保留。修改原脚本用task_plan_patch nodes。",
                ["task_plan"] = await NativeAgent.OnMain(Plan.Summary, token) }.ToJsonString();
        if (action && ContactEscapeActive)
        {
            while (ContactEscapeActive) await Task.Delay(33, token);
            return new JsonObject { ["error"] = "survival_escape_reobserve", ["outcome"] = "unsafe",
                ["detail"] = "短程脱离接触伤害已结束，原动作尚未执行；依据最新位置和危险状态重新决策。",
                ["state"] = JsonNode.Parse(await State(token)) }.ToJsonString();
        }
        string requestedTool = name == "action_start" ? Text(args, "tool")
            : name == "action_control" && Text(args, "command") == "resume"
                ? Actions.Summary().FirstOrDefault(a => a["handle"]?.ToString() == Text(args, "handle"))?["tool"]?.ToString() : name;
        if (name == "follow_teammate" && Main.netMode == NetmodeID.MultiplayerClient && Text(args, "mode") is not ("" or "follow"))
            return "{\"error\":\"multiplayer_follow_only\"}";
        if (name == "follow_teammate" && Text(args, "mode") is "assist_mining" or "follow" && Actions.PersistentlyFollowing)
            return Actions.SetMiningHelp(Text(args, "mode") == "assist_mining").ToJsonString();
        if (external && name is not ("nav_to" or "combat_reposition" or "hell_run") && Actions.PersistentlyFollowing
            && Actions.ConflictsWith(name) && AgentScript.CurrentReactions.Value?.Handling != true)
        {
            var result = await Actions.DuringFollow(() => ExecuteObserved(name, args, token), token, name);
            if (result != null) return result;
        }
        if ((action || name is "action_start" or "follow_teammate" or "combat_start" or "combat_reposition"
            || name == "action_control" && Text(args, "command") == "resume"
            || name == "set_combat" && Bool(args, "boss_control")) && Actions.ConflictsWith(requestedTool))
            return BusyAction(Actions.ActiveHandle).ToJsonString();
        long lease = 0;
        long controlTicket = 0;
        long script = scriptInvocation.Value;
        try
        {
            if (name == "act" && args["combat_candidate"] != null)
            {
                args = await CombatForecast.Refresh(args, () => CombatAssessment(25), token);
                if (Rejected(args)) return args.ToJsonString();
            }
            if (action)
            {
                var denied = await NativeAgent.OnMain(() =>
                {
                    if (external) lease = PvpDuel.BeginAction(name);
                    FightCoordinator.StopIdleDefense();
                    return ControlSession.Begin(name, args["control_claim"]?.ToString(), out controlTicket,
                        AgentControlSession.RequiredChannels(name, args), script);
                }, token);
                if (denied != null) return denied.ToJsonString();
            }
            string output = await ExecuteCore(name, args, token);
            if (name is "task_plan" or "task_step" or "task_plan_patch")
                output = await NativeAgent.OnMain(() =>
                {
                    var result = JsonNode.Parse(output).AsObject();
                    var summary = Plan.Summary();
                    if (name == "task_step")
                        foreach (var step in summary["steps"].AsArray().OfType<JsonObject>()) step.Remove("script");
                    foreach (string field in new[] { "verified", "corrected" })
                        if (result[field] != null) summary[field] = result[field].DeepClone();
                    return WithUpcomingPreparation(summary).ToJsonString();
                }, token);
            if (name is "run_script" or "game_api" && !Actions.RunningScript)
                output = await NativeAgent.OnMain(() =>
                {
                    var notices = Watches.Advisories();
                    if (notices.Count == 0 || JsonNode.Parse(output) is not JsonObject response) return output;
                    response["along_route_opportunities"] = notices;
                    response["opportunity_delivery"] = "沿途新发现，当前动作未暂停。本轮评估并落实值得处理的机会；通知不代表已处理，完整事件仍可用script_events读取。";
                    return response.ToJsonString();
                }, token);
            if (name is not ("get_state" or "say" or "ask" or "task_plan" or "task_step" or "action_query" or "run_script" or "watch"))
                output = await NativeAgent.OnMain(() =>
                {
                    Plan.Record(name, output, action, taskNode);
                    Recovery.Record(name, args, output, surveyOrigin);
                    try
                    {
                        var facts = JsonNode.Parse(output);
                        if (name is "game_api" or "game_catalog" or "item_info" or "recipe" or "wiki_search" or "wiki_page" or "find_biome" or "find_pyramids"
                            or "find_tiles" or "tile_names" or "find_descent" or "descent_route" or "equipment_list" or "inventory_review" or "inspect_terrain")
                            if (!Rejected(facts as JsonObject)) Discoveries.Add(name + ":" + args.ToJsonString());
                        if (facts is JsonObject result && result.ContainsKey("task_plan"))
                        {
                            result["task_plan"] = Plan.Summary();
                            return result.ToJsonString();
                        }
                    }
                    catch (System.Text.Json.JsonException) { }
                    return output;
                }, token);
            if (name is not ("get_state" or "say") && JsonNode.Parse(output) is JsonObject response
                && response["task_plan"] is JsonObject plan)
            {
                var brief = new JsonObject { ["detail_tool"] = "get_state" };
                foreach (string field in new[] { "status", "cursor", "revision", "progress_revision", "current_step", "ready_steps", "mode" })
                    brief[field] = plan[field]?.DeepClone();
                response["task_plan"] = brief;
                output = response.ToJsonString();
            }
            if (lease != 0)
                return await NativeAgent.OnMain(() =>
                {
                    PvpDuel.EndAction(lease);
                    var result = JsonNode.Parse(output) as JsonObject ?? new JsonObject { ["action_result"] = output };
                    result["combat_after_action"] = PvpDuel.Report();
                    return result.ToJsonString();
                }, token);
            return output;
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            return await NativeAgent.OnMain(() =>
            {
                var result = new JsonObject { ["error"] = "tool_exception", ["tool"] = name, ["detail"] = ex.Message };
                Plan.Record(name, result.ToJsonString(), action, taskNode);
                Recovery.Record(name, args, result.ToJsonString());
                result["task_plan"] = Plan.Summary();
                DiagLog.Write($"[agent] tool_exception {name}: {ex.Message}");
                NativeAgent.Progress("Failed " + name, "waiting for decision", visible: false);
                return result.ToJsonString();
            }, token);
        }
        finally
        {
            if (controlTicket != 0)
                await NativeAgent.OnMain(() => { ControlSession.End(controlTicket); return true; }, default);
            if (lease != 0 && !token.IsCancellationRequested)
                await NativeAgent.OnMain(() => { PvpDuel.EndAction(lease); return true; }, token);
        }
    }

    static async Task<string> ExecuteScriptTool(string name, JsonObject args, CancellationToken root, CancellationToken token, bool scriptEvents = false)
    {
        var reactions = AgentScript.CurrentReactions.Value;
        if (reactions?.Handling == true && name == "use_item")
        {
            var deferred = await NativeAgent.OnMain(() =>
            {
                int slot = Int(args, "slot", -1);
                if (slot < 0 || slot >= Main.LocalPlayer.inventory.Length) return null;
                var item = Main.LocalPlayer.inventory[slot];
                return item.stack > 0 && item.consumable && ControlSession.Gathering(item.type)
                    ? new JsonObject { ["outcome"] = "deferred_consumption", ["item_type"] = item.type,
                        ["detail"] = "当前采集先验收实际库存；采集结束后可使用目标物品。" } : null;
            }, token);
            if (deferred != null) return deferred.ToJsonString();
        }
        if (reactions?.Handling == true && name is "action_control" or "action_start" or "action_queue" or "control" or "task_policy")
            return new JsonObject { ["error"] = "reaction_action_lifecycle",
                ["detail"] = "事件中直接调用nav_to/gather/use_item等，宿主交接并恢复原动作。任务句柄控制交回Agent执行。" }.ToJsonString();
        if (name == "act" && args["combat_candidate"] != null)
        {
            args = reactions?.Handling == true && reactions.Kind == "tick"
                ? PrepareCombatReaction(args, ReferenceEquals(reactions, taskPolicy?.Reactions) ? taskPolicy.Lifetime.Token : root)
                : await CombatForecast.Refresh(args, () => CombatAssessment(25), token);
            if (Text(args, "status") == "combat_preparing") return args.ToJsonString();
            if (Rejected(args)) return args.ToJsonString();
        }
        if (reactions?.Handling == true)
        {
            if (!AgentControlSession.ActionTool(name) || ReadsHousing(name, args)) return await Execute(name, args, token);
            if (!idlePolicy.Value)
            {
                if (reactions.BeforeAction != null)
                {
                    var stale = await reactions.BeforeAction(name, args, token);
                    if (stale != null) return stale.ToJsonString();
                }
                return await Execute(name, args, token);
            }
            var claim = await NativeAgent.OnMain(() =>
            {
                lock (idleInputGate)
                {
                    if (pendingPrimaryActions != 0 || idleInput != null || Main.LocalPlayer.dead
                        || Manual.On || ContactEscapeActive || ControlSession.PrimaryActive || Actions.HasPrimaryControl
                        || RecedingNav.Active || ActExecutor.IsActive || FrameProgram.Active) return null;
                    return idleInput = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }, token);
            if (claim == null) return "{\"outcome\":\"input_yielded_to_primary\"}";
            var observer = taskPolicy;
            if (!ReferenceEquals(observer?.Reactions, reactions)) observer = null;
            long started = Stopwatch.GetTimestamp();
            void ReportIdleAction(string phase, JsonNode receipt = null)
            {
                if (observer == null) return;
                observer.LastIdleAction = new JsonObject
                {
                    ["tool"] = name, ["phase"] = phase, ["task_node"] = ActionTasks.NodeContext.Value,
                    ["at_utc"] = DateTimeOffset.UtcNow.ToString("O"),
                    ["elapsed_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds,
                    ["outcome"] = receipt?["outcome"]?.DeepClone(), ["status"] = receipt?["status"]?.DeepClone(),
                    ["done"] = receipt?["done"]?.DeepClone(), ["error"] = receipt?["error"]?.DeepClone(),
                    ["handle"] = receipt?["handle"]?.DeepClone(), ["reason"] = receipt?["reason"]?.DeepClone()
                };
            }
            try
            {
                ReportIdleAction("executing");
                string result = await Execute(name, args, token);
                JsonObject receipt = null;
                if (observer != null)
                {
                    try { receipt = JsonNode.Parse(result) as JsonObject; }
                    catch (JsonException) { }
                }
                ReportIdleAction("returned", receipt);
                if (observer != null && name == "act" && receipt?["outcome"]?.ToString() == "done")
                    reactions.IdleActionCompleted();
                return result;
            }
            catch (OperationCanceledException)
            {
                ReportIdleAction("cancelled");
                throw;
            }
            catch (Exception)
            {
                ReportIdleAction("faulted");
                throw;
            }
            finally
            {
                lock (idleInputGate)
                {
                    idleInput = null;
                    claim.TrySetResult(true);
                }
            }
        }
        if (!ActionTasks.Supports(name))
            return await ExecuteWithTaskPolicy(name, args, name is "action_start" or "action_queue" || name == "action_control" && Text(args, "command") == "resume" ? root : token);
        if (name != "fight" && string.IsNullOrEmpty(ActionTasks.NodeContext.Value)
            && await NativeAgent.OnMain(() => Plan.RequiresNodeExecution, token))
            return await Execute(name, args, token);
        if (name == "fight" && !AgentPermissions.Attack) return await Execute(name, args, token);
        if (Actions.RunningScript) return await ExecuteWithTaskPolicy(name, args, token);
        await NativeAgent.OnMain(() => { Watches.EnsureDefaults(); return true; }, token);
        string handle = Actions.Start(name, args, root, inline: true, scriptInvocation: scriptInvocation.Value)["handle"].ToString();
        while (true)
        {
            var current = await Actions.Query(handle, 250, token);
            string node = current["task_node"]?.ToString();
            bool pending = await NativeAgent.OnMain(() => Watches.InterruptsAction(node, scriptEvents, handle), token);
            if (current["status"]?.ToString() == "running" && pending)
            {
                if (scriptEvents)
                    return new JsonObject { ["outcome"] = "event_observed", ["handle"] = handle, ["action"] = current,
                        ["events"] = await NativeAgent.OnMain(() => Watches.TakeForNode(node, int.MaxValue), token) }.ToJsonString();
                return new JsonObject { ["host_yield"] = true, ["handle"] = handle,
                    ["continue_action"] = handle, ["action"] = current }.ToJsonString();
            }
            if (current["status"]?.ToString() == "running") continue;
            var result = current["result"] as JsonObject ?? new JsonObject { ["outcome"] = current["status"]?.DeepClone() };
            result["managed_handle"] = handle;
            if (current["status"]?.ToString() == "failed")
            {
                await NativeAgent.OnMain(() =>
                {
                    Watches.Observe(new JsonObject { ["hp"] = Main.LocalPlayer.statLife, ["max_hp"] = Main.LocalPlayer.statLifeMax2,
                        ["dead"] = Main.LocalPlayer.dead,
                        ["actions"] = new JsonArray(current.DeepClone()) });
                    return true;
                }, token);
                if (scriptEvents) result["events"] = await NativeAgent.OnMain(Watches.Take, token);
            }
            await NativeAgent.OnMain(() => { Watches.AcknowledgeResult(current); return true; }, token);
            return result.ToJsonString();
        }
    }

    static object idleInputGate => BotState.idleInputGate;
    static readonly AsyncLocal<bool> idlePolicy = new();
    static ref TaskCompletionSource<bool> idleInput => ref BotState.idleInput;
    static ref int pendingPrimaryActions => ref BotState.pendingPrimaryActions;
    static async Task<string> ExecuteWithTaskPolicy(string name, JsonObject args, CancellationToken token)
    {
        bool primary = name != "fight" && AgentControlSession.ActionTool(name) && !ReadsHousing(name, args)
            && AgentScript.CurrentReactions.Value?.Handling != true;
        Task release = null;
        if (primary)
            lock (idleInputGate)
            {
                pendingPrimaryActions++;
                release = idleInput?.Task;
            }
        try
        {
            if (release != null) await release.WaitAsync(token);
            if (primary && name != "gather" && !RequiresContinuousGoal)
                await ReactAtBoundary(token, context: new JsonObject { ["tool"] = name, ["args"] = args.DeepClone() });
            string output = await Execute(name, args, token);
            var local = AgentScript.CurrentReactions.Value;
            var policy = taskPolicy?.Reactions;
            if (!AgentControlSession.ActionTool(name) || local?.Handling == true) return output;
            var inventoryPolicy = local?.Active == true && local.Has("inventory_full") ? local : policy;
            if (name == "gather" && inventoryPolicy?.Has("inventory_full") == true
                && JsonNode.Parse(output) is JsonObject capacity && Text(capacity, "outcome") == "inventory_full"
                && capacity["item_space"] is JsonObject itemSpace)
            {
                var blocked = itemSpace.Where(pair => pair.Value?.ToString() == "false").Select(pair => int.Parse(pair.Key)).ToArray();
                Task<bool> HasSpace() => NativeAgent.OnMain(() => !Main.LocalPlayer.dead && blocked.Length > 0
                    && blocked.All(type =>
                    {
                        var sample = new Item(); sample.SetDefaults(type);
                        return Main.LocalPlayer.ItemSpace(sample).CanTakeItem;
                    }), token);
                string owner = ActionTasks.NodeContext.Value;
                if (blocked.Length > 0 && !await HasSpace())
                    await ServiceReaction(inventoryPolicy, () => NativeAgent.OnMain(() =>
                    {
                        Watches.Emit("inventory_full", "task", capacity);
                        var notice = Watches.TakeForScript(new[] { "inventory_full" }).FirstOrDefault()?.AsObject();
                        if (notice != null)
                        {
                            notice["execution"] = new JsonObject { ["tool"] = name, ["args"] = args.DeepClone(), ["phase"] = "capacity_blocked" };
                            notice["task_node"] = owner;
                        }
                        return notice;
                    }, token), token);
                if (await HasSpace()) return await Execute(name, args, token);
            }
            if (policy?.Has("action_failed") != true || local?.Active == true && local.Has("action_failed")) return output;
            if (JsonNode.Parse(output) is not JsonObject failed || !ScriptProgress.Failed(failed)
                || failed["task_policy_recovery"] != null) return output;
            var decision = await DispatchActionFailure(policy, ActionTasks.NodeContext.Value, name, args, failed, token);
            if (decision?["retry"]?.GetValue<bool>() == true)
            {
                output = await Execute(name, args, token);
                if (JsonNode.Parse(output) is JsonObject retried)
                { retried["task_policy_recovery"] = true; output = retried.ToJsonString(); }
            }
            return output;
        }
        finally { if (primary) lock (idleInputGate) pendingPrimaryActions--; }
    }

    static Task<JsonObject> DispatchActionFailure(AgentScript.Reactions policy, string node, string tool,
        JsonObject args, JsonObject result, CancellationToken token, bool waitForHandler = false)
        => ServiceReaction(policy, () => NativeAgent.OnMain(() => new JsonObject { ["kind"] = "action_failed",
            ["tool"] = tool, ["args"] = args.DeepClone(), ["result"] = result.DeepClone(), ["task_node"] = node,
            ["task_revision"] = node == null ? null : JsonValue.Create(Plan.ExecutionRevision(node)) }, token), token,
            waitForHandler: waitForHandler);

    internal static async Task ReactWhileIdle(CancellationToken token)
    {
        try
        {
            string node = await NativeAgent.OnMain(() =>
            {
                if (Volatile.Read(ref pendingPrimaryActions) > 0
                    || taskPolicy?.Reactions?.Active != true || Main.LocalPlayer.dead || Manual.On || ContactEscapeActive
                    || ControlSession.PrimaryActive || Actions.HasPrimaryControl) return null;
                return Plan.RequiresNodeExecution ? Plan.Snapshot()["current_step"]?.ToString() : "";
            }, token);
            if (node == null) return;
            string previous = ActionTasks.NodeContext.Value;
            ActionTasks.NodeContext.Value = node;
            idlePolicy.Value = true;
            try { await ReactAtBoundary(token, context: new JsonObject { ["tool"] = "idle" }); }
            finally { idlePolicy.Value = false; ActionTasks.NodeContext.Value = previous; }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception error)
        {
            DiagLog.Write("[task_policy_idle_failed] " + error.Message);
            await NativeAgent.OnMain(() => { Watches.Request("task_policy_idle_failed",
                new JsonObject { ["detail"] = error.Message }); return true; }, default);
        }
    }

    internal static bool YieldFollowLanding(Player player)
    {
        if (player.velocity.Y != 0f || taskPolicy?.Reactions is not { Active: true } policy
            || policy.PendingMotionState is not { } guard || !guard.StartsWith("0:", StringComparison.Ordinal)
            || (long)Main.GameUpdateCount > policy.MotionUntil || !Actions.PersistentlyFollowing) return false;
        if (DecisionChannels.ChoiceRevised("follow_motion", "movement")) return false;
        DiagLog.Write($"[follow-landing] actor={player.whoAmI} until={policy.MotionUntil}");
        return true;
    }

    internal static async Task ReactAtBoundary(CancellationToken token,
        Func<CancellationToken, Task> pause = null, Func<CancellationToken, Task> resume = null,
        JsonObject context = null, Func<bool> stillRelevant = null, bool includeTick = true)
    {
        var local = AgentScript.CurrentReactions.Value;
        if (local?.Handling == true) return;
        if (local?.Active != true) local = null;
        var global = taskPolicy?.Reactions;
        foreach (var reactions in new[] { local, global }.Where(r => r != null).Distinct())
        {
            if (ReferenceEquals(reactions, global) && context?["tool"]?.ToString() == "fight"
                && (Bool(context, "background_attack") || await NativeAgent.OnMain(() => ControlSession.Tool is not (null or "fight")
                    && !(ControlSession.Tool == "gather" && context["owner_tool"]?.ToString() == "gather"), token))) continue;
            string[] kinds = reactions.Kinds.Except(ReferenceEquals(reactions, global) ? local?.PolicyOverrides ?? Array.Empty<string>() : Array.Empty<string>()).ToArray();
            if (!includeTick && kinds.All(kind => kind == "tick")) continue;
            JsonObject playerMessage = null;
            JsonObject decision = null;
            try
            {
                decision = await ServiceReaction(reactions, async () =>
                {
                    bool ready = false;
                    long opportunityVersion = 0;
                    bool motionChanged = false;
                    JsonObject motionLeader = null;
                    long motionTick = 0;
                    var notices = await NativeAgent.OnMain(() =>
                    {
                        if (stillRelevant?.Invoke() == false) return null;
                        if (reactions.PendingMotionState != null)
                        {
                            var p = Main.LocalPlayer;
                            motionChanged = reactions.PendingMotionState != $"{(p.velocity.Y == 0f ? 1 : 0)}:{Math.Sign(p.dashDelay)}";
                            if (HostedBot.IsActor)
                            {
                                motionLeader = TeammateState();
                                motionTick = (long)Main.GameUpdateCount;
                            }
                        }
                        if (ReferenceEquals(reactions, global) && ExplorationOpportunities.Active)
                        {
                            opportunityVersion = ExplorationOpportunities.ActionVersion;
                            ready = ExplorationOpportunities.HasPendingAction;
                        }
                        var watched = Watches.TakeForScript(kinds);
                        if (watched.Count == 0 && kinds.Contains("player_message")
                            && (playerMessage = NativeAgent.ClaimPlayerFollowup()) != null)
                            watched.Add(playerMessage);
                        return watched;
                    }, token);
                    if (notices == null) return null;
                    var notice = notices.FirstOrDefault()?.AsObject();
                    if (notice == null && includeTick && kinds.Contains("tick") && reactions.TickDue(DecisionChannels.CompletionVersion
                        + CombatForecast.CompletionVersion + Interlocked.Read(ref combatPreparationVersion) + opportunityVersion,
                        motionChanged, idle: context?["tool"]?.ToString() == "idle")) notice = new JsonObject { ["kind"] = "tick" };
                    if (notice != null)
                    {
                        if (motionLeader != null)
                        {
                            notice["motion_leader"] = motionLeader;
                            if (DecisionChannels.ChoiceRevised("follow_motion", "movement")) notice["motion_revised"] = true;
                            else if (!motionChanged) notice["motion_unchanged_tick"] = motionTick;
                        }
                        notice["execution"] = context?.DeepClone();
                        notice["task_node"] = ActionTasks.NodeContext.Value;
                        if (ReferenceEquals(reactions, global) && ExplorationOpportunities.Active)
                        {
                            notice["exploration_opportunities"] = true;
                            if (ready) notice["opportunity_ready"] = true;
                        }
                    }
                    return notice;
                }, token, pause, resume);
            }
            finally
            {
                if (playerMessage != null) await NativeAgent.OnMain(() =>
                {
                    NativeAgent.FinishPlayerFollowup(playerMessage["message_id"].GetValue<long>(), decision?["handled"]?.GetValue<bool>() == true);
                    return true;
                }, default);
            }
            if (local?.NavigationConditionMet == true) break;
        }
    }

    static async Task<JsonObject> ServiceReaction(AgentScript.Reactions reactions, Func<Task<JsonObject>> read,
        CancellationToken token, Func<CancellationToken, Task> pause = null, Func<CancellationToken, Task> resume = null,
        bool waitForHandler = false)
    {
        while (!reactions.TryEnter())
        {
            if (!waitForHandler || !reactions.Active) return null;
            await NativeAgent.NextUpdate(token);
        }
        bool paused = false;
        bool construction = false;
        bool navigating = false;
        bool following = false;
        Action restore = null;
        var previous = reactions.BeforeAction;
        reactions.BeforeAction = async (name, args, ct) =>
        {
            if (name == "fight") return null;
            bool changesRoute = name is "nav_to" or "gather" or "mine" or "mine_vein" or "chop_wood" or "use_item"
                or "place_at" or "build_bridge" or "act" or "collect_treasure" or "build_house" or "hell_run" or "combat_reposition";
            changesRoute |= name == "interact" && Text(args, "track_mode") is "ride" or "boost";
            bool needsItem = (AgentControlSession.RequiredChannels(name, args) & ControlChannels.ItemUse) != 0;
            if (reactions.OnRouteOnly)
            {
                string skip = await NativeAgent.OnMain(() => reactions.DetourSafe?.Invoke() != true ? "detour_yielded"
                    : Main.LocalPlayer.itemAnimation > 0 ? "input_yielded_to_primary" : null, ct);
                if (skip != null) return new JsonObject { ["outcome"] = skip };
            }
            if (navigating && changesRoute && needsItem && !paused && pause != null)
                while (await NativeAgent.OnMain(() => !Main.LocalPlayer.dead && Main.LocalPlayer.itemAnimation > 0, ct))
                    await NativeAgent.NextUpdate(ct);
            if (!paused && pause != null && name == "act" && args["combat_candidate"] != null)
            {
                var stale = await NativeAgent.OnMain(() => CombatForecast.ValidatePrepared(args), ct);
                if (stale != null)
                {
                    DiagLog.Write("[combat_handoff_rejected] " + stale.ToJsonString());
                    return stale;
                }
            }
            if (!paused && pause != null && following && name == "interact" && Text(args, "track_mode") == "boost")
            {
                string skip = await NativeAgent.OnMain(() =>
                    FollowTarget() is not { } target ? "teammate_trail_unavailable"
                        : Reach.CanInteract(Main.LocalPlayer, target.X, target.Y) ? "follow_already_in_range"
                        : !CanInteractWithRail(Main.LocalPlayer, Int(args, "x"), Int(args, "y")) ? "rail_anchor_out_of_reach"
                        : null, ct);
                if (skip != null) return new JsonObject { ["outcome"] = skip };
            }
            if (changesRoute && !paused && pause != null) { await pause(ct); paused = true; }
            if (needsItem || construction && paused)
                while (await NativeAgent.OnMain(() => !Main.LocalPlayer.dead
                    && (Main.LocalPlayer.itemAnimation > 0 || construction && paused && Main.LocalPlayer.itemTime > 0), ct)) await NativeAgent.NextUpdate(ct);
            if (restore == null) restore = await NativeAgent.OnMain(ControlSession.SuspendPrimary, ct);
            return null;
        };
        try
        {
            var notice = await read();
            if (notice == null) return null;
            construction = notice["execution"]?["tool"]?.ToString() == "place_at";
            navigating = notice["execution"]?["tool"]?.ToString() == "nav_to";
            following = navigating && notice["execution"]?["args"] is JsonObject route && Bool(route, "follow_teammate");
            if (NativeAgent.GoalState is JsonObject goal)
                notice["goal"] = new JsonObject { ["status"] = goal["native"]?["status"]?.DeepClone(),
                    ["objective"] = goal["native"]?["objective"]?.DeepClone(),
                    ["elapsed_seconds"] = goal["host_wall_elapsed_seconds"]?.DeepClone() };
            long started = Stopwatch.GetTimestamp();
            var decision = await reactions.Dispatch(notice, token);
            if (Text(notice, "kind") == "tick")
            {
                reactions.MotionUntil = decision?["motion_until"]?.GetValue<long>() ?? 0;
                reactions.PendingMotionState = following ? decision?["await_motion_change"]?.ToString() : null;
            }
            JsonObject review = null;
            if (decision?["agent_review"] is JsonObject request)
                review = await NativeAgent.OnMain(() =>
                {
                    string node = notice["task_node"]?.ToString();
                    string key = Text(request, "key"), reason = Text(request, "reason");
                    var evidence = request["evidence"] as JsonObject;
                    bool blockedGoal = node != null && notice["execution"]?["tool"]?.ToString() == "idle"
                        && RequiresContinuousGoal && node == Plan.CurrentNodeId
                        && !Actions.HasPrimaryControl && !ControlSession.PrimaryActive
                        && Plan.Snapshot()["steps"].AsArray().FirstOrDefault(step => step["id"]?.ToString() == node) is JsonObject step
                        && (DeferredNode(step) || ExecutionContinuity?["reason"]?.ToString() == "no_executable_action"
                            && ExecutionContinuity["current_node"]?.ToString() == node
                            && ExecutionContinuity["before_first_action"]?.GetValue<bool>() == false);
                    if (node != null && (Text(notice, "kind") == "action_failed" || blockedGoal))
                        return Watches.RequestActionRepair(key, reason, evidence, node);
                    return Watches.RequestTacticalReview(key, reason, evidence, scriptReview: true);
                }, token);
            if (notice["kind"]?.ToString() is not ("action_failed" or "player_message") && decision?["handled"]?.GetValue<bool>() != true)
            {
                reactions.Remove(notice["kind"].ToString());
                await NativeAgent.OnMain(() =>
                {
                    if (notice["kind"]?.ToString() == "tick") Watches.Request("script_tick_requires_review", decision);
                    else Watches.ReturnToAgent(notice);
                    return true;
                }, token);
            }
            var record = new JsonObject { ["kind"] = notice["kind"]?.DeepClone(),
                ["execution_tool"] = notice["execution"]?["tool"]?.DeepClone(),
                ["execution_phase"] = notice["execution"]?["phase"]?.DeepClone(),
                ["at_utc"] = DateTimeOffset.UtcNow.ToString("O"),
                ["elapsed_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds, ["took_control"] = paused,
                ["handled"] = decision?["handled"]?.DeepClone(), ["retry"] = decision?["retry"]?.DeepClone(),
                ["outcome"] = decision?["outcome"]?.DeepClone(), ["reason"] = decision?["reason"]?.DeepClone(),
                ["task_node"] = notice["task_node"]?.DeepClone() };
            if (review != null) record["agent_review"] = review;
            if (decision?["recovery_failure"] is JsonObject failure) record["recovery_failure"] = failure.DeepClone();
            var observer = taskPolicy;
            if (ReferenceEquals(observer?.Reactions, reactions))
            {
                observer.LastReaction = record;
                if (Text(notice, "kind") == "tick") observer.LastTick = record;
            }
            DiagLog.Write("[script-reaction] " + record);
            return decision;
        }
        finally
        {
            reactions.BeforeAction = previous;
            try
            {
                if (restore != null) await NativeAgent.OnMain(() => { restore(); return true; }, default);
                if (paused && resume != null && !token.IsCancellationRequested
                    && !await NativeAgent.OnMain(() => Main.LocalPlayer.dead, token)) await resume(token);
            }
            finally { reactions.Exit(); }
        }
    }

    static async Task<string> ExecuteCore(string name, JsonObject args, CancellationToken token)
    {
        Dictionary<string, int> before = null;
        if (name is "get_state" or "combat_assess" or "nearby_drops" or "jev_judge")
            DiagLog.Write($"[agent] tool {name} {args}");
        else before = await NativeAgent.OnMain(() =>
        {
            DiagLog.Write($"[agent] tool {name} {args}");
            if (!ObservationTool(name, args) && name is not ("say" or "ask" or "nav_intent")
                && (name != "run_script" || !Actions.HasPrimaryControl))
                NativeAgent.Progress("Starting " + name, "running " + name, visible: false);
            return name is "say" or "ask" or "wiki_search" or "wiki_page" ? null : Inventory();
        }, token);
        if (name == "get_state") return await State(token, Bool(args, "include_tiles"), Bool(args, "include_watch_history"), args["fields"] as JsonArray);
        if (name == "say")
        {
            await NativeAgent.OnMain(() =>
            {
                AgentChat.Say(AgentConversation.VisibleText(Text(args, "text")), attention: Bool(args, "attention"));
                return true;
            }, token);
            return "{\"ok\":true}";
        }
        if (name == "ask") return new JsonObject { ["player_answer"] = await NativeAgent.Ask(AgentConversation.VisibleText(Text(args, "question")), token) }.ToJsonString();
        if (name is "wiki_search" or "wiki_page") return await ToolFinished(name, await ReadWiki(name, args, token), token);
        JsonObject result;
        (JsonObject EscapeBefore, bool Started) act = default;
        switch (name)
        {
            case "game_api":
                return NativeAgent.DescribeApi(args).ToJsonString(ModelJson);
            case "task_policy":
                return await ToolFinished(name, (await ManageTaskPolicy(args, token)).ToJsonString(), token, args);
            case "movement_preview":
                return (await CombatForecast.PreviewMovement(args, token)).ToJsonString(ModelJson);
            case "nearby_drops":
                return new JsonObject { ["drops"] = await NativeAgent.OnMain(() => NearbyDrops.Read(Int(args, "radius", 25)), token) }.ToJsonString();
            case "combat_assess":
                return (await NativeAgent.OnMain(() =>
                {
                    if (args["fields"] is JsonArray fields)
                    {
                        if (fields.Count == 0 || Bool(args, "forecast") || Bool(args, "passing_chests") || args["terrain_radius"] != null)
                            throw new ArgumentException("combat_assess fields不能与forecast、passing_chests或terrain_radius一起使用。");
                        int radius = Int(args, "radius", 25);
                        if (radius is < 1 or > 60) throw new ArgumentException("radius需要1..60格。");
                        var player = Main.LocalPlayer;
                        var observation = new JsonObject();
                        foreach (string field in fields.Select(field => field.GetValue<string>()).Distinct())
                            observation[field] = field switch
                            {
                                "tick" => JsonValue.Create(Main.GameUpdateCount),
                                "player" => CombatPlayer(player),
                                "cover_candidates" => CoverCandidates(player),
                                "rail_boost_targets" => RailBoostTargets(player),
                                "follow_travel" => FollowTravel(player, radius),
                                _ => throw new ArgumentException("未知combat_assess字段：" + field)
                            };
                        return observation;
                    }
                    int sceneRadius = Int(args, "radius", 25);
                    var scene = CombatAssessment(sceneRadius);
                    if (Bool(args, "movement_loadout"))
                    {
                        scene["player"]["dead"] = Main.LocalPlayer.dead;
                        scene["player"]["dash"] = DashState(Main.LocalPlayer);
                        scene["player"]["equipped"] = new JsonArray(Equipment.Snapshot()
                            .Where(i => i["unlocked"].GetValue<bool>() && i["type"].GetValue<int>() > 0)
                            .Select(i => (JsonNode)new JsonObject { ["name"] = i["name"].ToString(), ["type"] = i["type"].GetValue<int>() }).ToArray());
                    }
                    if (Bool(args, "passing_chests")) scene["passing_chests"] = PassingChestCandidates(Main.LocalPlayer, sceneRadius);
                    if (args["terrain_radius"] != null)
                    {
                        scene["terrain"] = TerrainInspection.Read(Int(args, "terrain_radius"), Main.LocalPlayer, Int(args, "terrain_reach_x", 0));
                        if (CanFollowTeammate) scene["teammate"] = TeammateState();
                    }
                    if (Bool(args, "forecast"))
                    {
                        scene["forecast"] = CombatForecast.Poll(args, scene);
                        scene["cover_candidates"] = TerrainInspection.CoverDecisionOptions(CoverCandidates(Main.LocalPlayer), scene);
                    }
                    return scene;
                }, token)).ToJsonString();
            case "nav_intent":
                return (await NativeAgent.OnMain(() => AgentNavigationIntent.Update(args), token)).ToJsonString();
            case "jev_judge":
                DecisionBackend backend = await NativeAgent.OnMain(DecisionBackend.Select, token);
                if (args["channel"] != null)
                    return DecisionChannels.Poll(args, (request, ct) => ScriptDecision.Judge(HarvestHttp, backend, request, ct)).ToJsonString();
                return (await ScriptDecision.Judge(HarvestHttp, backend, args, token)).ToJsonString();
            case "script_program":
                var library = new ScriptLibrary(System.IO.Path.Combine(Main.SavePath, "TerraBlindAgent", "programs"));
                return (Text(args, "operation") switch
                {
                    "list" => (JsonNode)library.List(),
                    "weapon_profile" => library.WeaponProfile(args["weapon"]?.ToString() ??
                        await NativeAgent.OnMain(HeldWeaponKey, token), args),
                    "combat" when Text(args, "source") is "accessory" or "armor_set" =>
                        library.BindEquipment(args, await NativeAgent.OnMain(BossSkills.Loadout, token)),
                    "combat" => library.BindCombat(Text(args, "name"), Int(args, "expected_revision", -1),
                        Text(args, "observation_id"), Int(args, "cooldown_ticks", -1), Text(args, "usage"), args["travel"]?.GetValue<bool>() == true),
                    "example" => ScriptLibrary.Example(Text(args, "name")),
                    "get" => args["revision"] == null ? library.Get(Text(args, "name"))
                        : library.GetRevision(Text(args, "name"), Int(args, "revision", -1)),
                    "save" => library.Save(Text(args, "name"), Text(args, "code"), Int(args, "expected_revision", -1), usage: args["usage"]?.GetValue<string>()),
                    "restore" => library.Restore(Text(args, "name"), Int(args, "revision", -1), Int(args, "expected_revision", -1)),
                    "patch" => library.Patch(Text(args, "name"), Text(args, "old_text"), args["new_text"]?.GetValue<string>(), Int(args, "expected_revision", -1), args["usage"]?.GetValue<string>()),
                    _ => throw new ArgumentException("operation需要list/get/save/patch/restore/example。")
                }).ToJsonString();
            case "control":
                return (await ManageControl(args, token)).ToJsonString();
            case "inspect_terrain":
                return (await NativeAgent.OnMain(() => TerrainInspection.Read(Int(args, "radius", 6)), token)).ToJsonString();
            case "block_region":
                return (await NativeAgent.OnMain(() => TerrainInspection.BlockRegion(Int(args, "x", -1), Int(args, "y", -1),
                    Int(args, "width"), Int(args, "height")), token)).ToJsonString();
            case "terrain_map":
                return (await NativeAgent.OnMain(() => TerrainMap.ReadAsync(args), token).Unwrap()).ToJsonString(ModelJson);
            case "ui_snapshot":
                return (await AgentUi.Capture(token)).ToJsonString(ModelJson);
            case "ui_click":
                result = await AgentUi.ClickAt(Text(args, "snapshot_id"), Int(args, "panel_id", -1), Int(args, "x", -1), Int(args, "y", -1), token);
                break;
            case "opportunity_assess":
                return (await NativeAgent.OnMain(() => TerrainInspection.Opportunity(Int(args, "x", -1), Int(args, "y", -1),
                    args["destination"] as JsonObject), token)).ToJsonString();
            case "run_script":
                string singleToolSource = null;
                if (Text(args, "tool") is { Length: > 0 } singleTool)
                {
                    if (args["code"] != null || args["program"] != null)
                        throw new ArgumentException("tool与code/program不能同时提供。");
                    if (args["args"] != null && args["args"] is not JsonObject)
                        throw new ArgumentException("args必须为JSON对象。");
                    singleToolSource = "return tool(" + JsonValue.Create(singleTool).ToJsonString()
                        + "," + (args["args"] ?? new JsonObject()).ToJsonString() + ");";
                }
                if (Text(args, "task_node") == "" && args["code"] != null
                    && (Text(args, "workflow") != "" || AgentScript.ContainsInput(Text(args, "code"))))
                {
                    string owner = await NativeAgent.OnMain(() =>
                    {
                        if (!Plan.RequiresNodeExecution) return null;
                        var ready = Plan.Snapshot()["ready_steps"].AsArray();
                        return ready.Count == 1 ? ready[0].ToString() : null;
                    }, token);
                    if (owner != null)
                    {
                        args = (JsonObject)args.DeepClone();
                        args["task_node"] = owner;
                    }
                }
                if (Text(args, "task_node") != "" && args["code"] != null && Text(args, "workflow") == "")
                {
                    args = (JsonObject)args.DeepClone();
                    args["workflow"] = "temporary-" + Guid.NewGuid().ToString("N");
                }
                string temporarySource = singleToolSource ?? Text(args, "code");
                bool temporaryAction = temporarySource.Length > 0 && !AgentScript.PreparationOnly(temporarySource);
                bool savedScript = args["code"] == null && args["tool"] == null && args["program"] == null && args["workflow"] == null;
                if (!Actions.RunningScript && !preparedDispatch.Value && Text(args, "task_node") != ""
                    && (savedScript || temporaryAction))
                {
                    while (true)
                    {
                        var joined = await NativeAgent.OnMain(() =>
                        {
                            string node = Text(args, "task_node");
                            string workflowId = Plan.Script(node)["workflow"].ToString();
                            bool dispatching = !continuation.IsCompleted && LastContinuation?["task_node"]?.ToString() == node
                                && LastContinuation?["status"]?.ToString() == "starting";
                            if (dispatching && Text(LastContinuation, "mode") is "recovery" or "prepared_failure")
                            {
                                bool runInBackground = args.ContainsKey("background") ? Bool(args, "background") : RequiresContinuousGoal;
                                if (!runInBackground) return (Report: (JsonObject)null, Recovery: continuation);
                                if (temporaryAction)
                                {
                                    if (recoveryReplacement is { } prior && ReferenceEquals(prior.Report, LastContinuation)
                                        && !prior.Token.IsCancellationRequested && !JsonNode.DeepEquals(prior.Args, args))
                                        return (Report: BusyAction(Actions.PrimaryHandle), Recovery: (Task)null);
                                    if (Text(args, "workflow") == workflowId)
                                        throw new ArgumentException("临时恢复workflow须与原节点workflow不同，保留原步骤进度。");
                                    recoveryReplacement = (LastContinuation, args.DeepClone().AsObject(), Plan.ExecutionRevision(node), token);
                                }
                                LastContinuation["queued_replacement"] = true;
                                return (Report: new JsonObject { ["ok"] = true, ["input_effects"] = false,
                                    ["task_node"] = node, ["workflow"] = args["workflow"]?.DeepClone() ?? JsonValue.Create(workflowId),
                                    ["status"] = "queued_after_recovery" }, Recovery: (Task)null);
                            }
                            if (!savedScript) return (Report: (JsonObject)null, Recovery: (Task)null);
                            bool running = Workflows.TryGetValue(workflowId, out var existing) && existing.Running;
                            var active = Actions.Summary().FirstOrDefault(action => action["task_node"]?.ToString() == node
                                && action["tool"]?.ToString() != "fight" && action["status"]?.ToString() == "running");
                            if (!running && !dispatching && active?["tool"]?.ToString() != "run_script") return (Report: (JsonObject)null, Recovery: (Task)null);
                            return (Report: new JsonObject { ["ok"] = true, ["already_running"] = true, ["input_effects"] = false,
                                ["task_node"] = node, ["workflow"] = workflowId, ["handle"] = active?["handle"]?.DeepClone(),
                                ["status"] = active != null || running ? "running" : "starting" }, Recovery: (Task)null);
                        }, token);
                        if (joined.Recovery != null) { await joined.Recovery.WaitAsync(token); continue; }
                        if (joined.Report == null) break;
                        DiagLog.Write("[agent_script_join] " + joined.Report.ToJsonString());
                        return joined.Report.ToJsonString();
                    }
                }
                bool singleToolObservation = singleToolSource != null && !temporaryAction;
                bool goalBackground = !Actions.RunningScript && !preparedDispatch.Value && !args.ContainsKey("background")
                    && Text(args, "task_node") != "" && RequiresContinuousGoal
                    && !singleToolObservation && (args["code"] == null || temporaryAction);
                if (Bool(args, "background") || goalBackground)
                {
                    string node = Text(args, "task_node");
                    if (node == "" || args["program"] != null || args["code"] != null && Text(args, "workflow") == "")
                        return new JsonObject { ["ok"] = false, ["error"] = "invalid_background_request",
                            ["input_effects"] = false, ["detail"] = "Omit background for a standalone tool, program or script. Only a DAG node can run in the background. Supply its task_node and omit program." }.ToJsonString();
                    if (Actions.RunningScript)
                        return new JsonObject { ["ok"] = false, ["error"] = "nested_background_request",
                            ["input_effects"] = false, ["detail"] = "A running script cannot start a second background script." }.ToJsonString();
                    return (await NativeAgent.OnMain(() =>
                    {
                        Plan.Script(node);
                        if (Actions.HasPrimaryControl)
                        {
                            if (RequiresContinuousGoal && args["code"] is JsonValue source
                                && NativeAgent.CheckProposalScript(new JsonObject { ["script"] = source.DeepClone() }) == null)
                            {
                                var replacement = args.DeepClone().AsObject();
                                replacement.Remove("background");
                                if (Actions.ReplaceForNode(node, replacement, token) is JsonObject accepted) return accepted;
                            }
                            return BusyAction(Actions.PrimaryHandle);
                        }
                        var started = WithUpcomingPreparation(StartBackgroundNode(args, token), node);
                        started["default_background"] = goalBackground;
                        return started;
                    }, token)).ToJsonString();
                }
                bool transientWorkflow = Text(args, "task_node") != "" && args["code"] != null;
                bool queuedScript = Actions.RunningScript;
                string eventDelivery = Text(args, "event_delivery");
                if (eventDelivery is not ("" or "agent" or "script")) throw new ArgumentException("event_delivery需要agent/script。");
                bool localEvents = eventDelivery == "script";
                var localRecovery = recoveryContext.Value;
                ScriptProgress ResolveWorkflow(string id)
                {
                    if (id.Length > 80) throw new ArgumentException("workflow需要1..80字符。");
                    if (localRecovery is { } scoped && id == scoped.Id) return scoped.Progress;
                    if (!Workflows.TryGetValue(id, out var saved))
                    {
                        if (Workflows.Count >= 32) throw new InvalidOperationException("本世界最多32个workflow。");
                        Workflows[id] = saved = new ScriptProgress();
                    }
                    return saved;
                }
                ScriptProgress workflow = null;
                JsonArray recoveryBaseline = null;
                int recoveryRevision = -1;
                if (Text(args, "task_node") != "")
                {
                    bool temporary = args["code"] != null || args["tool"] != null;
                    if (args["program"] != null || !temporary && args["workflow"] != null
                        || args["code"] != null && Text(args, "workflow") == "")
                        throw new ArgumentException("task_node执行原脚本或tool/args单工具；代码恢复须同时提供code和独立workflow，不支持program。");
                    string nodeId = Text(args, "task_node");
                    var nodeScript = await NativeAgent.OnMain(() =>
                    {
                        var script = Plan.Script(nodeId);
                        if (!temporary && RequiresContinuousGoal && Plan.NeedsPreparation(nodeId, AgentTaskEvidence.Measure))
                            throw new InvalidOperationException("node_awaiting_preparation: 先补齐节点的执行脚本和验收条件。");
                        if (temporary && Text(args, "workflow") == script["workflow"]?.ToString())
                            throw new ArgumentException("临时恢复workflow须与原节点workflow不同，保留原步骤进度。");
                        if (singleToolObservation) return script;
                        if (Plan.Snapshot()["current_step"]?.ToString() != nodeId
                            && Actions.Summary().Any(a => a["tool"]?.ToString() != "fight"
                                && a["status"]?.ToString() == "running"
                                && !(queuedScript && a["task_node"]?.ToString() == nodeId)))
                            throw new InvalidOperationException("切换节点前须暂停原动作并保留句柄；独立防身攻击不阻止切换。");
                        Plan.Select(nodeId);
                        string workflowId = script["workflow"].ToString();
                        if (!temporary && Workflows.TryGetValue(workflowId, out var reviewed)
                            && reviewed.HasRevisedDeferredContinuation(script["code"].ToString()))
                            deferredNodes.Remove(workflowId);
                        Watches.AcknowledgeExecutionStart(nodeId, Main.LocalPlayer.dead, Main.LocalPlayer.suffocating, Actions.Summary());
                        if (!transientWorkflow || queuedScript)
                        {
                            Plan.Observe(AgentTaskEvidence.Measure);
                            recoveryBaseline = Plan.Snapshot()["steps"].AsArray().First(step => Text(step.AsObject(), "id") == nodeId)
                                ["best_actual"].AsArray();
                            recoveryRevision = Plan.ExecutionRevision(nodeId);
                        }
                        if (!temporary) workflow = ResolveWorkflow(workflowId);
                        return script;
                    }, token);
                    args = (JsonObject)args.DeepClone();
                    if (!temporary)
                    {
                        args["code"] = nodeScript["code"].DeepClone();
                        args["workflow"] = nodeScript["workflow"].DeepClone();
                    }
                }
                string source = singleToolSource ?? Text(args, "code");
                JsonObject program = null;
                if (Text(args, "program") != "")
                {
                    if (source != "") throw new ArgumentException("code与program不能同时提供。");
                    if (args["args"] != null && args["args"] is not JsonObject)
                        throw new ArgumentException("program的args必须为JSON对象。");
                    program = new ScriptLibrary(System.IO.Path.Combine(Main.SavePath, "TerraBlindAgent", "programs")).Get(Text(args, "program"));
                    if (program["found"]?.GetValue<bool>() != true) throw new ArgumentException("未知program。");
                    if (program["revision"].GetValue<int>() != Int(args, "expected_revision", -1))
                        return new JsonObject { ["error"] = "program_revision_conflict", ["revision"] = program["revision"].DeepClone() }.ToJsonString();
                    source = program["code"].GetValue<string>();
                }
                string motionHash = Text(args, "motion_hash");
                string sourceHash = program == null ? null : Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(source)));
                if (motionHash.Length > 0 && sourceHash != motionHash)
                    throw new ArgumentException("Saved movement changed.");
                bool movementOnly = program?["usage"] != null;
                JsonObject motion = null;
                string skillSavePath = Main.SavePath, skillWorld = Main.worldName + ":" + Main.worldID;
                void RecordSkills(JsonObject report)
                {
                    var records = (JsonArray)report["skill_calls"].DeepClone();
                    if (program != null)
                    {
                        var record = new JsonObject { ["name"] = program["name"].DeepClone(), ["revision"] = program["revision"].DeepClone(),
                            ["source_sha256"] = sourceHash,
                            ["input"] = args["args"]?.DeepClone() ?? new JsonObject(),
                            ["status"] = report["ok"]?.GetValue<bool>() == true ? "returned" : "interrupted",
                            ["elapsed_ms"] = report["elapsed_ms"].DeepClone(), ["tool_calls"] = report["tool_calls"].DeepClone(),
                            ["result"] = new JsonObject { ["error"] = report["error"]?.DeepClone() } };
                        if (motionHash.Length > 0)
                        {
                            record["motion_replay"] = true;
                            record["motion_attempted"] = report["tool_counts"]?["act"] != null;
                        }
                        if (report["rail_boost_evidence"] is JsonObject evidence)
                            record["rail_boost_evidence"] = evidence.DeepClone();
                        if (report["value"] is JsonObject returned)
                        {
                            foreach (string field in new[] { "status", "reason", "error", "outcome" })
                                if (returned[field] is JsonValue value && value.TryGetValue<string>(out string text))
                                    record["result"][field] = text[..Math.Min(text.Length, 192)];
                            foreach (string field in new[] { "ok", "progress", "done" })
                                if (returned[field] is JsonValue value && value.TryGetValue<bool>(out bool flag))
                                    record["result"][field] = flag;
                        }
                        if (report["failure"] is JsonObject failure)
                            record["last_failure"] = new JsonObject { ["tool"] = failure["tool"]?.DeepClone(),
                                ["error"] = failure["evidence"]?["error"]?.DeepClone(), ["reason"] = failure["evidence"]?["reason"]?.DeepClone(),
                                ["outcome"] = failure["evidence"]?["outcome"]?.DeepClone() };
                        if (movementOnly && motion != null && ScriptLibrary.SuccessfulCall(record)
                            && report["tool_counts"]?["act"]?.GetValue<int>() == 1)
                            record["motion"] = motion;
                        records.Add(record);
                    }
                    if (records.Count == 0) return;
                    try { new ScriptLibrary(System.IO.Path.Combine(skillSavePath, "TerraBlindAgent", "programs")).RecordCalls(records, skillWorld); }
                    catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException)
                    { DiagLog.Write("[agent_skill_evidence] " + error.Message); }
                }
                string requestedWorkflow = Text(args, "workflow");
                if (workflow == null && requestedWorkflow != "")
                    workflow = await NativeAgent.OnMain(() => ResolveWorkflow(requestedWorkflow), token);
                bool managedNode = RequiresContinuousGoal && Text(args, "task_node") != "";
                Guid eventReader = localEvents || managedNode ? await NativeAgent.OnMain(Watches.BeginScriptDelivery, token) : Guid.Empty;
                Guid handlerReader = Guid.NewGuid();
                bool referencesPrograms = false;
                bool mayAct = singleToolSource != null ? !singleToolObservation
                    : !AgentScript.PreparationOnly(source, out referencesPrograms);
                Interlocked.Increment(ref executingScripts);
                if (mayAct) Interlocked.Increment(ref actionScripts);
                long currentInvocation = Interlocked.Increment(ref invocationSequence);
                string scriptOwner = Text(args, "task_node");
                if (scriptOwner.Length == 0) scriptOwner = ActionTasks.NodeContext.Value;
                AgentScript.Reactions scriptReactions = null;
                try
                {
                    result = await AgentScript.Run(source, Int(args, "seconds", 120), (child, childArgs) =>
                        {
                            if (!string.IsNullOrEmpty(scriptOwner) && child == "task_step" && childArgs["id"] == null
                                && Text(childArgs, "action") == "verify")
                                childArgs["id"] = scriptOwner;
                            NativeAgent.ValidateTool(child, childArgs);
                            if (!ScriptLibrary.MovementOnly(child, childArgs))
                            {
                                movementOnly = false;
                                if (motionHash.Length > 0) throw new ArgumentException("Quick movement only allows movement keys and state reads.");
                            }
                        },
                        async (child, childArgs, childToken) =>
                        {
                            string previousNode = ActionTasks.NodeContext.Value;
                            long previousInvocation = scriptInvocation.Value;
                            scriptInvocation.Value = currentInvocation;
                            ActionTasks.NodeContext.Value = scriptOwner;
                            try
                            {
                                if (!movementOnly || child != "act")
                                    return await ExecuteScriptTool(child, childArgs, token, childToken, localEvents);
                                AgentScript.CurrentReactions.Value.MeasuringMotion = true;
                                string output = await ExecuteScriptTool(child, childArgs, token, childToken, localEvents);
                                motion = ScriptLibrary.MeasuredMotion(JsonNode.Parse(output) as JsonObject, args["args"]);
                                return output;
                            }
                            finally { ActionTasks.NodeContext.Value = previousNode; scriptInvocation.Value = previousInvocation; }
                        },
                        async cleanupToken => await NativeAgent.OnMain(() =>
                        {
                            if (!mayAct || ContactEscapeActive
                                || !queuedScript && (Actions.HasPrimaryControl || ControlSession.PrimaryActive)) return true;
                            StopInputs(preserveAttack: Actions.HasAttack, preserveBoss: PreserveActiveBoss());
                            return true;
                        }, cleanupToken), token, workflow,
                        localEvents || singleToolObservation ? null : checkToken => Watches.PendingKnownEmpty
                            ? Task.FromResult<JsonObject>(null)
                            : NativeAgent.OnMain(() => Watches.ScriptBlocker(scriptOwner, queuedScript || managedNode), checkToken),
                        referencesPrograms ? new ScriptLibrary(System.IO.Path.Combine(Main.SavePath, "TerraBlindAgent", "programs")).Callable() : null,
                        RecordSkills,
                        kind =>
                        {
                            scriptReactions = AgentScript.CurrentReactions.Value;
                            NativeAgent.OnMain(() => { Watches.RegisterHandler(handlerReader, kind); return true; }, token).GetAwaiter().GetResult();
                        }, programInput: program == null ? null : args["args"] as JsonObject ?? new JsonObject());
                }
                finally
                {
                    if (scriptReactions != null) ClearCombatPreparation(scriptReactions);
                    Interlocked.Decrement(ref executingScripts);
                    if (mayAct) Interlocked.Decrement(ref actionScripts);
                    await NativeAgent.OnMain(() =>
                    {
                        RestoreScriptBossControl(currentInvocation);
                        Control.EndAction(ScriptControlScope(currentInvocation));
                        Watches.EndHandlers(handlerReader);
                        return true;
                    }, default);
                    if (eventReader != Guid.Empty)
                        await NativeAgent.OnMain(() => { Watches.EndScriptDelivery(eventReader); return true; }, default);
                }
                if (transientWorkflow && workflow != null)
                    await NativeAgent.OnMain(() =>
                    {
                        string id = Text(args, "workflow");
                        bool retained = Workflows.TryGetValue(id, out var saved) && ReferenceEquals(saved, workflow);
                        if (retained && !workflow.Running && workflow.Snapshot()["steps"].AsArray().Count == 0)
                        { Workflows.Remove(id); retained = false; }
                        result["workflow_retained"] = retained;
                        result["workflow_id"] = id;
                        return true;
                    }, token);
                if (program != null)
                    result["program"] = new JsonObject { ["name"] = program["name"].DeepClone(), ["revision"] = program["revision"].DeepClone() };
                if (Text(args, "task_node") != "") result["task_node"] = args["task_node"].DeepClone();
                bool ordinaryPlan = HostedAgentContext.Actor != null && Plan.Incomplete && !NativeAgent.ExplicitGoal;
                if (ordinaryPlan && string.IsNullOrEmpty(scriptOwner)) scriptOwner = Plan.CurrentNodeId;
                if (ordinaryPlan && localRecovery == null && !Watches.HasScriptReviews
                    && result["value"] is JsonObject returned && ScriptProgress.Failed(returned)
                    && taskPolicy?.Reactions is { } reviewPolicy && reviewPolicy.Has("action_failed"))
                    await DispatchActionFailure(reviewPolicy, scriptOwner, "run_script",
                        new JsonObject { ["phase"] = "node_script" }, returned, token, waitForHandler: true);
                if ((managedNode || ordinaryPlan) && localRecovery == null
                    && Text(result, "error") is "script_failed" or "script_timeout"
                    && taskPolicy?.Reactions is { } failurePolicy && failurePolicy.Has("action_failed"))
                {
                    var receipt = new JsonObject { ["error"] = result["error"].DeepClone(),
                        ["detail"] = result["detail"]?.DeepClone(), ["tool_calls"] = result["tool_calls"]?.DeepClone(),
                        ["input_effects"] = result["input_effects"]?.DeepClone() };
                    if (result["failure"] is JsonObject childFailure)
                        receipt["original_failure"] = RecoveryScriptFailure(new JsonObject
                        { ["tool"] = "run_script", ["result"] = new JsonObject { ["failure"] = childFailure.DeepClone() } });
                    await DispatchActionFailure(failurePolicy, scriptOwner, "run_script",
                        new JsonObject { ["phase"] = "node_script" }, receipt, token, waitForHandler: true);
                }
                if (result["workflow"]?["blocked_checkpoint"] is JsonValue checkpoint)
                    result["reconciliation"] = new JsonObject { ["workflow"] = Text(args, "workflow"),
                        ["step"] = checkpoint.DeepClone(), ["expected_revision"] = result["workflow"]["revision"].DeepClone(),
                        ["tool"] = "script_progress" };
                if (recoveryBaseline != null && Bool(result, "ok") && Bool(result, "input_effects") && result["failure"] == null
                    && (FinishedActionNeedsContinuation(result) && (transientWorkflow || workflow?.CanResumeCompletedSegment == true)
                        || !transientWorkflow && result["value"] == null
                        || result["value"] is JsonObject handoff
                        && (Text(handoff, "status") == "continue" || transientWorkflow && Text(handoff, "status") == "yield")
                        && handoff["wake"] == null && handoff["blocked"] == null && handoff["error"] == null
                        && handoff["reason"] == null && handoff["outcome"] == null && handoff["ok"] == null && handoff["done"] == null
                        && handoff["continue_after"] == null && handoff["handle"] == null))
                    await NativeAgent.OnMain(() =>
                    {
                        string nodeId = Text(args, "task_node");
                        if (Plan.ExecutionRevision(nodeId) != recoveryRevision || Main.LocalPlayer.dead || Main.LocalPlayer.suffocating) return false;
                        Plan.Observe(AgentTaskEvidence.Measure);
                        var step = Plan.Snapshot()["steps"].AsArray().FirstOrDefault(s => s["id"]?.ToString() == nodeId);
                        if (step?["best_actual"] is not JsonArray actual || actual.Count != recoveryBaseline.Count
                            || !step["conditions"].AsArray().Select(c => c.AsObject()).Where((condition, i) =>
                                recoveryBaseline[i].GetValue<int>() < condition["count"].GetValue<int>()
                                && AgentTaskEvidence.Measure(condition) - (condition["baseline"]?.GetValue<int>() ?? 0)
                                    >= (transientWorkflow && (result["value"] as JsonObject)?["status"]?.ToString() == "yield"
                                        ? condition["count"].GetValue<int>() : recoveryBaseline[i].GetValue<int>() + 1)).Any()) return false;
                        if (Workflows.TryGetValue(step["workflow"].ToString(), out var saved)
                            && saved.Snapshot()["steps"].AsArray().Any(s => s["status"]?.ToString() == "uncertain")) return false;
                        result["resume_saved_node"] = true;
                        return true;
                    }, token);
                if (result["value"] is JsonObject returnedValue && returnedValue["wake"] is JsonObject deliveredWake)
                {
                    string activeHandle = await NativeAgent.OnMain(() =>
                        string.IsNullOrEmpty(scriptOwner) || Actions.ActiveNode == scriptOwner ? Actions.ActiveHandle : null, token);
                    if (!queuedScript && activeHandle != null)
                        deliveredWake["continue_action"] = activeHandle;
                    if (!queuedScript || deliveredWake["event"]?["task_node"] == null)
                    {
                        var deliveredEvents = await NativeAgent.OnMain(() => Watches.TakeForNode(scriptOwner, 8, recoveryOnly: true), token);
                        if (deliveredEvents.Count > 0) deliveredWake["events"] = deliveredEvents;
                    }
                }
                if (mayAct)
                {
                    string scriptHandle = queuedScript ? Actions.ActiveHandle : null;
                    result["handoff"] = await NativeAgent.OnMain(() =>
                    {
                        string active = Actions.ActiveHandle;
                        if (active == scriptHandle) active = null;
                        bool hasFollowup = !queuedScript && active == null && RecordInlineHandoff(currentInvocation, result);
                        bool scheduled = Actions.HasQueuedSuccessor || Bool(result, "resume_saved_node");
                        string readySuccessor = null;
                        var value = result["value"] as JsonObject;
                        bool cleanYield = Bool(result, "input_effects") && result["failure"] == null && PlainHandoff(value);
                        bool review = !Bool(result, "ok") || !cleanYield && value?["wake"] is JsonObject
                            || value?["status"]?.ToString() == "needs_review";
                        bool verifyQueuedYield = queuedScript && cleanYield && !review && Actions.HasQueuedSuccessor
                            && Plan.RequiresNodeExecution && !Manual.On && !Main.LocalPlayer.dead && !Main.LocalPlayer.suffocating
                            && workflow?.RequiresReconciliationFor(source) != true && !Watches.BlocksPreparedHandoffFor(scriptOwner);
                        bool chooseSuccessor = RequiresContinuousGoal && !transientWorkflow && !hasFollowup && !scheduled;
                        if (!string.IsNullOrEmpty(scriptOwner) && active == null && (verifyQueuedYield || chooseSuccessor))
                        {
                            var plan = Plan.Snapshot();
                            bool ready = plan["ready_steps"].AsArray().Any(id => id?.ToString() == scriptOwner);
                            bool verified = plan["steps"].AsArray().Any(step => Text(step.AsObject(), "id") == scriptOwner
                                && Text(step.AsObject(), "status") == "completed")
                                || ready && Bool(Plan.Advance(scriptOwner, AgentTaskEvidence.Measure, preparingHandoff: chooseSuccessor && !review), "verified");
                            if (verifyQueuedYield) result["verified_yield"] = verified;
                            if (chooseSuccessor && !Manual.On && !Main.LocalPlayer.dead && !Main.LocalPlayer.suffocating)
                            {
                                if (workflow?.RequiresReconciliationFor(source) == true || verified && !review)
                                    readySuccessor = NextPreparedNode(Plan.Snapshot(), allowPreparation: false);
                                else if (!review && ready && workflow?.IntentContinuationReady(source) == true
                                    && Plan.ExecutionRevision(scriptOwner) == recoveryRevision && !Watches.BlocksPreparedHandoffFor(scriptOwner))
                                    readySuccessor = scriptOwner;
                                else if (!review && ready && (ScriptProgress.BackgroundReview(value) || ScriptProgress.TypedDeferral(value))
                                    && UntriedReadySteps(plan).Any(step => step["id"]?.ToString() != scriptOwner))
                                    readySuccessor = TryDeferNode(scriptOwner, result);
                                else if (!review && (cleanYield || FinishedActionNeedsContinuation(result) || ExplicitContinuation(value)))
                                    readySuccessor = UntriedReadySteps(plan).FirstOrDefault(step => step["id"]?.ToString() != scriptOwner)?["id"]?.ToString();
                                if (readySuccessor != null)
                                {
                                    pendingNode = readySuccessor;
                                    scheduled = true;
                                }
                            }
                            if (!verified && !scheduled)
                            {
                                result["ok"] = false;
                                result["error"] ??= JsonValue.Create("action_handoff_required");
                                result["continuity_error"] = "节点未验收且没有运行中的动作或已排队接班动作，先执行已准备的 on_failure。";
                                review = true;
                            }
                        }
                        var handoff = new JsonObject { ["status"] = active != null ? "action_running" : hasFollowup || scheduled ? "prepared_handoff"
                            : review ? "review_requested"
                            : Text(args, "task_node") != "" ? "verify_and_continue" : "returned_to_caller",
                            ["active_handle"] = active };
                        if (readySuccessor != null) handoff["next_node"] = readySuccessor;
                        if (active == null && !queuedScript && Plan.Incomplete && !hasFollowup && !scheduled
                            && RequiresContinuousGoal)
                            Watches.ExecutionFault(new JsonObject { ["reason"] = "foreground_script_returned_without_action",
                                ["task_node"] = result["task_node"]?.DeepClone(), ["handoff"] = handoff.DeepClone() });
                        return handoff;
                    }, token);
                    if (managedNode && transientWorkflow && localRecovery == null
                        && Text(result["handoff"].AsObject(), "status") == "verify_and_continue"
                        && FinishedActionNeedsContinuation(result) && taskPolicy?.Reactions is { } handoffPolicy
                        && handoffPolicy.Has("action_failed") && await NativeAgent.OnMain(() =>
                            Plan.Snapshot()["ready_steps"].AsArray().Any(step => step?.ToString() == scriptOwner)
                            && !Watches.HasScriptReviews, token))
                    {
                        await DispatchActionFailure(handoffPolicy, scriptOwner, "run_script",
                            new JsonObject { ["phase"] = "node_handoff", ["position"] = result["value"]?["state"]?["pos"]?.DeepClone(),
                                ["tool_counts"] = result["tool_counts"]?.DeepClone() },
                            new JsonObject { ["error"] = "unverified_node_without_successor",
                                ["detail"] = "The last action succeeded. This goal node is still unfinished and has no successor running." },
                            token, waitForHandler: true);
                    }
                }
                break;
            case "watch":
                return (await NativeAgent.OnMain(() =>
                {
                    Watches.Configure(args);
                    if (Actions.HasActive) Watches.EnsureDefaults();
                    return Watches.Summary(configurationOnly: true);
                }, token)).ToJsonString();
            case "opportunity_reconsider":
                return (await NativeAgent.OnMain(() => Watches.Reconsider(Text(args, "kind"), Text(args, "key"), Text(args, "reason")), token)).ToJsonString();
            case "script_events":
                int eventWait = Int(args, "wait_ms", 1000);
                int eventLimit = Int(args, "max_events", 4);
                if (eventLimit is < 1 or > 16) throw new ArgumentException("max_events需要1..16。");
                if (eventWait < 0 || eventWait > 1000) throw new ArgumentException("wait_ms需要0..1000。");
                string eventNode = ActionTasks.NodeContext.Value;
                var eventClock = Stopwatch.StartNew();
                while (eventClock.ElapsedMilliseconds < eventWait)
                {
                    var (pending, uncovered) = await NativeAgent.OnMain(() => (Watches.PendingCountFor(eventNode) > 0,
                        Plan.RequiresNodeExecution && Plan.Incomplete && !ControlSession.PrimaryActive
                        && !(Actions.HasPrimaryControl && Actions.PrimaryTool != "run_script")
                        && !BossMovementHasControl && !Main.LocalPlayer.sleeping.isSleeping), token);
                    if (pending) break;
                    if (uncovered)
                        return new JsonObject { ["wait_skipped"] = "no_active_action",
                            ["events"] = new JsonArray(), ["remaining_events"] = 0,
                            ["paused_action"] = null, ["action"] = null }.ToJsonString();
                    await Task.Delay((int)Math.Clamp(eventWait - eventClock.ElapsedMilliseconds, 1, 25), token);
                }
                if (!await NativeAgent.OnMain(() => Watches.PendingCountFor(eventNode) > 0, token))
                    return new JsonObject { ["events"] = new JsonArray(), ["remaining_events"] = 0, ["paused_action"] = null, ["action"] = null }.ToJsonString();
                return (await NativeAgent.OnMain(() => new JsonObject { ["events"] = Watches.TakeForNode(eventNode, eventLimit),
                    ["remaining_events"] = Watches.PendingCountFor(eventNode),
                    ["paused_action"] = null, ["action"] = null }, token)).ToJsonString();
            case "decision_point":
                string continueAction = Text(args, "continue_action");
                if (continueAction.Length > 0 && Actions.ActiveHandle != continueAction)
                    return new JsonObject { ["error"] = "continue_action_not_active", ["handle"] = continueAction }.ToJsonString();
                if (scriptInvocation.Value == 0)
                    return new JsonObject { ["error"] = "decision_point_requires_script" }.ToJsonString();
                string reviewNode = ActionTasks.NodeContext.Value;
                return (await NativeAgent.OnMain(() =>
                    {
                        bool backgroundReview = RequiresContinuousGoal && !string.IsNullOrEmpty(reviewNode);
                        var review = Watches.RequestForNode(Text(args, "reason"), args["evidence"] as JsonObject, reviewNode,
                            continueAction, backgroundReview: backgroundReview);
                        if (backgroundReview)
                            return new JsonObject { ["status"] = "review_queued", ["continue_script"] = true, ["event"] = review };
                        if (!string.IsNullOrEmpty(reviewNode) && Plan.RequiresNodeExecution
                            && Plan.Snapshot()["steps"].AsArray().FirstOrDefault(step => step["id"]?.ToString() == reviewNode) is JsonObject current)
                            deferredNodes[current["workflow"].ToString()] = Plan.ExecutionRevision(reviewNode);
                        return new JsonObject { ["status"] = "yield",
                            ["continue_action"] = continueAction.Length > 0 ? continueAction : null, ["event"] = review };
                    }, token)).ToJsonString();
            case "action_queue":
                string queuedTool = Text(args, "tool");
                var queuedArgs = args["args"] as JsonObject ?? throw new ArgumentException("需要动作args对象。");
                if (queuedTool == "run_script" && (Text(queuedArgs, "task_node") != Text(args, "task_node")
                    || Text(args, "task_node") == "" || queuedArgs.Any(p => p.Key is not ("task_node" or "seconds" or "event_delivery"))))
                    throw new ArgumentException("排队脚本须引用同一task_node保存的源码；args仅支持task_node、seconds、event_delivery。");
                NativeAgent.ValidateTool(queuedTool, queuedArgs);
                return (await NativeAgent.OnMain(() =>
                {
                    string node = Text(args, "task_node");
                    if (Plan.RequiresNodeExecution && !Plan.Snapshot()["steps"].AsArray().Any(s =>
                        s["id"]?.ToString() == node && s["status"]?.ToString() != "completed"))
                        throw new InvalidOperationException("排队需要现有的未完成DAG节点。");
                    Watches.EnsureDefaults();
                    return Actions.Enqueue(Text(args, "after_handle"), queuedTool, queuedArgs, node, token);
                }, token)).ToJsonString();
            case "follow_teammate":
                if (Actions.RunningScript)
                    return "{\"error\":\"background_action_already_owned\"}";
                if (!await NativeAgent.OnMain(() => CanFollowTeammate, token))
                    return Main.netMode == NetmodeID.MultiplayerClient
                        ? "{\"error\":\"bound_teammate_unavailable\"}" : "{\"error\":\"follow_requires_local_hosted_bot\"}";
                var meeting = Text(args, "mode");
                if (meeting is "teleport" or "teleport_and_follow")
                {
                    if (!await NativeAgent.OnMain(() => !PvpDuel.Active && !Manual.On && !Actions.HasPrimaryControl
                        && !ControlSession.Active && !RecedingNav.Active && JoinTeammate(), token))
                        return "{\"error\":\"teammate_teleport_unavailable\"}";
                    if (meeting == "teleport") return "{\"arrived\":true}";
                }
                else if (!string.IsNullOrEmpty(meeting) && meeting is not ("follow" or "assist_mining"))
                    return "{\"error\":\"invalid_follow_mode\"}";
                return Actions.Start("nav_to", new JsonObject { ["persistent_follow"] = true,
                    ["assist_mining"] = meeting == "assist_mining" }, token).ToJsonString();
            case "action_start":
                if (Actions.RunningScript)
                    throw new InvalidOperationException("排队节点脚本已持有后台动作句柄；脚本内直接tool('nav_to',args)等顺序执行，不再嵌套action_start。");
                string actionTool = Text(args, "tool");
                var actionArgs = args["args"] as JsonObject ?? throw new ArgumentException("需要动作args对象。");
                NativeAgent.ValidateTool(actionTool, actionArgs);
                await NativeAgent.OnMain(() => { Watches.EnsureDefaults(); return true; }, token);
                result = Actions.Start(actionTool, actionArgs, token);
                return result.ToJsonString();
            case "action_query":
                var reviewWatch = Watches;
                result = await Actions.Query(Text(args, "handle"), Int(args, "wait_ms", 0), token,
                    AgentScript.CurrentReactions.Value == null ? () => reviewWatch.HasScriptReviews : null);
                await NativeAgent.OnMain(() => { Watches.AcknowledgeCompletion(result); return true; }, token);
                return result.ToJsonString();
            case "action_control":
                if (Text(args, "command") == "pause" && RequiresContinuousGoal
                    && Actions.DeferPause(Text(args, "handle")) is JsonObject retained)
                    return retained.ToJsonString();
                if (Text(args, "command") == "resume")
                {
                    string ownerNode = Actions.Summary().FirstOrDefault(a => a["handle"]?.ToString() == Text(args, "handle"))?["task_node"]?.ToString();
                    if (!string.IsNullOrEmpty(ownerNode))
                    {
                        string callerNode = ActionTasks.NodeContext.Value;
                        await NativeAgent.OnMain(() =>
                        {
                            Plan.Script(ownerNode);
                            if (!string.IsNullOrEmpty(callerNode) && callerNode != ownerNode
                                && Plan.Snapshot()["ready_steps"].AsArray().Any(node => node?.ToString() == callerNode))
                                Plan.Advance(callerNode, AgentTaskEvidence.Measure);
                            Plan.Select(ownerNode);
                            return true;
                        }, token);
                    }
                }
                if (args["args"] is JsonObject resumeArgs)
                {
                    string resumeTool = Actions.Snapshot().FirstOrDefault(a => a["handle"]?.ToString() == Text(args, "handle"))?["tool"]?.ToString()
                        ?? throw new ArgumentException("未知动作句柄。");
                    NativeAgent.ValidateTool(resumeTool, resumeArgs);
                }
                if (Text(args, "command") == "resume")
                    await NativeAgent.OnMain(() => { Watches.EnsureDefaults(); return true; }, token);
                result = await Actions.Control(Text(args, "handle"), Text(args, "command"), args["args"] as JsonObject, token);
                if (Text(args, "command") == "resume" && result["status"]?.ToString() == "running")
                    await NativeAgent.OnMain(() =>
                    { Watches.Resumed(Text(args, "handle"), Int(result, "attempt")); return true; }, token);
                return result.ToJsonString();
            case "script_progress":
                var savedProgress = await NativeAgent.OnMain(() => Workflows.TryGetValue(Text(args, "workflow"), out var saved)
                    ? saved : null, token);
                string resolution = Text(args, "action");
                if (savedProgress == null && resolution is "" or "get")
                    return new JsonObject { ["found"] = false, ["workflow"] = Text(args, "workflow"), ["steps"] = new JsonArray(),
                        ["detail"] = "没有已保存的workflow；首次执行请在run_script指定workflow，勿假定存在进度。" }.ToJsonString();
                if (savedProgress == null) throw new ArgumentException("未知workflow，不能核对不存在的步骤。");
                if (resolution is "retry" or "complete")
                {
                    var observed = JsonNode.Parse(await State(token, false, false,
                        new JsonArray("inventory_slots", "permanent_max_health"))).AsObject();
                    var evidence = new JsonObject { ["inventory_slots"] = observed["inventory_slots"]?.DeepClone(),
                        ["permanent_max_health"] = observed["permanent_max_health"]?.DeepClone() };
                    var resolved = savedProgress.Resolve(Text(args, "step"), Int(args, "expected_revision", -1), resolution == "complete",
                        args["value"], evidence);
                    result = new JsonObject { ["workflow"] = Text(args, "workflow"), ["revision"] = resolved["revision"]?.DeepClone(),
                        ["step"] = Text(args, "step"), ["status"] = resolution == "complete" ? "completed" : "ready_to_retry",
                        ["observed"] = evidence };
                }
                else if (resolution is "" or "get") result = savedProgress.Snapshot();
                else throw new ArgumentException("action需要get/retry/complete。");
                break;
            case "task_plan_patch":
                if (args["nodes"] != null || args["add_nodes"] != null)
                {
                    if (args["changes"] != null) throw new ArgumentException("nodes和changes不能同时提供。");
                    result = await NativeAgent.OnMain(() =>
                    {
                        var edited = (args["nodes"] as JsonArray ?? new JsonArray())
                            .Where(n => n["script"] != null || n["depends_on"] != null).Select(n => n["id"]?.ToString()).ToHashSet();
                        var dependencies = (args["nodes"] as JsonArray ?? new JsonArray())
                            .Where(n => n["depends_on"] != null).Select(n => n["id"]?.ToString()).ToHashSet();
                        if (Actions.Summary().Any(a => a["tool"]?.ToString() != "fight"
                            && (a["status"]?.ToString() == "running" && dependencies.Contains(a["task_node"]?.ToString())
                                || a["status"]?.ToString() == "queued" && edited.Contains(a["task_node"]?.ToString()))))
                            throw new InvalidOperationException("执行中节点的依赖修改须先暂停；已排队节点须先取消待执行句柄。script更新保留当前执行，从下次续接生效。");
                        if (RequiresContinuousGoal)
                        {
                            foreach (var added in (args["add_nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                                if (added["depends_on"] is not JsonArray { Count: > 0 })
                                    ValidateGoalActionNode(added);
                            var existing = Plan.Snapshot()["steps"].AsArray();
                            foreach (var change in (args["nodes"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                                .Where(n => n["script"] != null || n["on_failure"] != null || n["depends_on"] != null))
                            {
                                var prior = existing.OfType<JsonObject>().FirstOrDefault(n => Text(n, "id") == Text(change, "id"));
                                var prerequisites = change["depends_on"] ?? prior?["depends_on"];
                                if (prerequisites is not JsonArray { Count: > 0 } || prior == null || !Bool(prior, "preparation_only"))
                                    ValidateGoalActionNode(change, prior);
                            }
                        }
                        Plan.Revise(AgentCatalog.ResolvePlanTypes(args), AgentTaskEvidence.Measure);
                        return Plan.Summary();
                    }, token);
                    break;
                }
                result = await NativeAgent.OnMain(() => Plan.Patch(args, AgentTaskEvidence.Measure), token);
                break;
            case "gather_observe":
            case "gather":
                foreach (string field in new[] { "item_type", "count", "tile_names", "npc_types", "tile_frame_x", "tile_frame_y" })
                    if (args[field] != null)
                        throw new ArgumentException(field + "必须放在targets数组的对应目标对象内；放在顶层不会配置该目标来源，请按工具定义修正。");
                var targets = (args["targets"] as JsonArray ?? throw new ArgumentException("需要targets数组。"))
                    .Select(t => new GatherTarget(t["item_type"].GetValue<int>(), t["count"].GetValue<int>(),
                        t["tile_names"]?.AsArray().Select(n => n.GetValue<string>()).ToArray() ?? Array.Empty<string>(),
                        t["npc_types"]?.AsArray().Select(n => n.GetValue<int>()).ToArray() ?? Array.Empty<int>(),
                        t["tile_frame_x"]?.GetValue<int>(), t["tile_frame_y"]?.GetValue<int>())).ToArray();
                var sourceArea = GatherArea.Parse(args["source_area"] as JsonObject);
                if (sourceArea != null && ((long)sourceArea.X + sourceArea.Width > Main.maxTilesX
                    || (long)sourceArea.Y + sourceArea.Height > Main.maxTilesY)) throw new ArgumentException("source_area超出世界边界。");
                Gather.Validate(targets, sourceArea);
                bool passingPickup = AgentScript.CurrentReactions.Value is { Kind: "tick", ExecutionTool: "nav_to" };
                bool approachEnemies = args["approach_observed_enemies"]?.GetValue<bool>() ?? targets.Any(target => target.Npcs.Length > 0);
                var gatherWorld = new GameGather(targets, sourceArea, approachEnemies, passingPickup,
                    Int(args, "crystal_route_count", 0), Bool(args, "natural_crystal_routes"));
                if (name == "gather_observe")
                {
                    result = await gatherWorld.Observe(token, reactive: false);
                    if (sourceArea != null)
                        result["candidates"] = new JsonArray(result["candidates"].AsArray().OfType<JsonObject>()
                            .Where(sourceArea.Contains).Select(c => c.DeepClone()).ToArray());
                    result["source_area"] = sourceArea?.Snapshot();
                }
                else
                {
                    await NativeAgent.OnMain(() => { ControlSession.BindGatherTargets(targets); return true; }, token);
                    result = await Gather.Run(targets, Int(args, "seconds", 120), gatherWorld, token, sourceArea);
                }
                break;
            case "npc_find":
                result = await Call("/npc_find", args, token);
                break;
            case "collect_treasure":
                int targetChestX = Int(args, "x"), targetChestY = Int(args, "y");
                bool passingChest = Bool(args, "passing");
                result = await NativeAgent.OnMain(() => AgentTaskEvidence.PriorCollection(targetChestX, targetChestY), token);
                if (result != null) break;
                if (passingChest && !await NativeAgent.OnMain(() => PassingChestEligible(
                    Main.chest.FirstOrDefault(chest => chest != null && chest.x == targetChestX && chest.y == targetChestY)), token))
                    return "{\"error\":\"chest_not_available_for_detour\"}";
                await NativeAgent.OnMain(() => { ControlSession.BindChestTarget(targetChestX, targetChestY); return true; }, token);
                result = await NavigateTreasure(new JsonObject { ["x"] = targetChestX, ["y"] = targetChestY, ["reach"] = true,
                    ["avoid_pressure_plates"] = passingChest }, token, local: passingChest,
                    excavation: !passingChest && Bool(args, "allow_excavation"));
                if (result["done"]?.GetValue<bool>() != true) break;
                var chestBefore = await NativeAgent.OnMain(() => AgentTaskEvidence.ObserveChest(targetChestX, targetChestY), token);
                bool inventoryWasOpen = await NativeAgent.OnMain(() => Main.playerInventory, token);
                try
                {
                    result = await Call("/collect_treasure", args, token);
                    if (!Rejected(result)) result = await Wait("/collect_treasure_status", "running", "/collect_treasure_stop", 35, token);
                    result["new_chest_loot_verified"] = await NativeAgent.OnMain(() => AgentTaskEvidence.VerifyChest(chestBefore), token);
                    result["chest_was_locked"] = chestBefore?.Locked;
                }
                finally
                {
                    await NativeAgent.OnMain(() =>
                    { TreasureGrab.CloseChest(); Main.playerInventory = inventoryWasOpen; return true; }, CancellationToken.None);
                }
                break;
            case "npc_drop_sources":
                result = await NativeAgent.OnMain(() => AgentCatalog.NpcDropSources(Int(args, "item_type"), Int(args, "limit", 40)), token);
                break;
            case "game_catalog":
                string kind = Text(args, "kind");
                Type constants = kind switch
                {
                    "item" => typeof(Terraria.ID.ItemID), "npc" => typeof(Terraria.ID.NPCID), "tile" => typeof(Terraria.ID.TileID),
                    _ => throw new ArgumentException("kind 必须是 item、npc 或 tile。")
                };
                result = kind == "tile" ? await NativeAgent.OnMain(() => TileCatalog(Text(args, "name")), token)
                    : kind == "item" ? await NativeAgent.OnMain(() => ItemCatalog(Text(args, "name")), token)
                    : AgentCatalog.Query(constants, Text(args, "name"));
                result["kind"] = kind;
                if (kind == "tile" && result["found"]?.GetValue<bool>() == false)
                {
                    result["source_guidance"] = "方块目录没有匹配名称，不代表该物品无来源。物品名可能不同于来源方块名；不要猜相似方块名或frame。先查物品编号，NPC来源用npc_drop_sources，方块来源与变体用wiki_search/wiki_page查证。以下只是查询建议，不是来源证据。";
                    result["suggested_queries"] = new JsonArray(
                        new JsonObject { ["tool"] = "game_catalog", ["args"] = new JsonObject { ["kind"] = "item", ["name"] = Text(args, "name") } },
                        new JsonObject { ["tool"] = "wiki_search", ["args"] = new JsonObject { ["query"] = Text(args, "name") } });
                }
                if (kind == "item") await NativeAgent.OnMain(() =>
                {
                    foreach (var match in result["matches"].AsArray())
                    {
                        var item = new Item();
                        item.SetDefaults(match["type"].GetValue<int>());
                        match["places_tile"] = item.createTile < 0 ? null : new JsonObject
                        {
                            ["type"] = item.createTile,
                            ["names"] = AgentCatalog.Query(typeof(Terraria.ID.TileID), item.createTile.ToString())["matches"].DeepClone(),
                            ["detail"] = "Item placement definition only; not proof of harvesting drops or an existing world tile."
                        };
                    }
                    return true;
                }, token);
                break;
            case "task_plan":
                result = await NativeAgent.OnMain(() =>
                {
                    bool continuous = RequiresContinuousGoal;
                    if (continuous && Text(args, "mode") != "dag") throw new ArgumentException("active_goal_requires_dag");
                    return Plan.Create(AgentCatalog.ResolvePlanTypes(args), AgentTaskEvidence.Measure, continuous);
                }, token);
                break;
            case "task_step":
                if (Text(args, "action") == "block" && RequiresContinuousGoal)
                    throw new InvalidOperationException("action_handoff_required: 活动目标不能以 blocked 结束。继续执行已经准备好的备用动作。");
                result = await NativeAgent.OnMain(() => Text(args, "action") switch
                {
                    "verify" => Plan.Advance(Text(args, "id"), AgentTaskEvidence.Measure),
                    "block" => Plan.Block(Text(args, "id"), Text(args, "reason")),
                    _ => throw new InvalidOperationException("action 必须是 verify 或 block。")
                }, token);
                if (Text(args, "action") == "verify" && result["verified"]?.GetValue<bool>() == true)
                    await NativeAgent.OnMain(() =>
                    {
                        foreach (var actionState in Actions.Summary().OfType<JsonObject>())
                            if (actionState["task_node"]?.ToString() == Text(args, "id")) Watches.AcknowledgeCompletion(actionState);
                        if (result["status"]?.ToString() == "completed") ClearTaskPolicy();
                        return true;
                    }, token);
                break;
            case "combat_reposition":
                var destination = await NativeAgent.OnMain(() =>
                {
                    if (!PvpDuel.Active || args["session"]?.GetValue<long>() != PvpDuel.Session)
                        return new JsonObject { ["error"] = "session_mismatch" };
                    var report = PvpDuel.Report();
                    float x = args["x"].GetValue<float>(), y = args["y"].GetValue<float>();
                    if (!PvpTerrain.ValidStance(Main.LocalPlayer, x, y))
                        return new JsonObject { ["error"] = "stance_no_longer_valid", ["current_probes"] = report["perception"]["terrain"]["stance_probes"].DeepClone() };
                    return new JsonObject { ["x"] = (int)(x / 16),
                        ["y"] = (int)(y / 16),
                        ["before_x"] = Main.LocalPlayer.Center.X, ["before_y"] = Main.LocalPlayer.Center.Y,
                        ["before_line_clear"] = report["perception"]["terrain"]["direct_line"]["clear"].DeepClone() };
                }, token);
                if (destination["error"] != null) { result = destination; break; }
                result = await Navigate(destination, token, 8);
                result["requested_destination"] = destination;
                result["displacement_pixels"] = await NativeAgent.OnMain(() => Microsoft.Xna.Framework.Vector2.Distance(
                    Main.LocalPlayer.Center, new Microsoft.Xna.Framework.Vector2(destination["before_x"].GetValue<float>(),
                        destination["before_y"].GetValue<float>())), token);
                break;
            case "inventory_swap":
            case "open_item":
            case "inventory_give":
            case "inventory_drop":
            case "inventory_trash":
                var idleClock = Stopwatch.StartNew();
                while (idleClock.Elapsed.TotalSeconds < 2 && !await NativeAgent.OnMain(() => Main.LocalPlayer.dead
                    || Main.LocalPlayer.itemAnimation == 0 && Main.LocalPlayer.itemTime == 0, token))
                    await NativeAgent.NextUpdate(token);
                NativeAgent.GiftFlight flight = null;
                result = await NativeAgent.OnMain(() => name switch
                {
                    "open_item" => PvpInventory.Open(args),
                    "inventory_give" => PvpInventory.Give(args, out flight),
                    "inventory_drop" => PvpInventory.Drop(args),
                    "inventory_trash" => PvpInventory.Trash(args),
                    _ => PvpInventory.Swap(args)
                }, token);
                if (flight != null)
                {
                    while (!await NativeAgent.OnNextUpdate(flight.Finished, token))
                        await NativeAgent.NextUpdate(token, worldFrame: true);
                    result["delivered"] = flight.Received;
                    result["ok"] = flight.Received == flight.Count;
                    if (flight.Received != flight.Count) result["error"] = "pickup_unconfirmed";
                }
                break;
            case "equipment_list":
                return (await NativeAgent.OnMain(Equipment.Snapshot, token)).ToJsonString();
            case "inventory_review":
                return (await NativeAgent.OnMain(PvpInventory.Review, token)).ToJsonString();
            case "slot_state":
                return (await NativeAgent.OnMain(() => PvpInventory.Slot(args, click: false), token)).ToJsonString();
            case "slot_click":
                result = await NativeAgent.OnMain(() => PvpInventory.Slot(args, click: true), token);
                break;
            case "container_action":
                result = await NativeAgent.OnMain(() => PvpInventory.ContainerAction(Text(args, "action"), args), token);
                break;
            case "container_transfer":
                result = await NativeAgent.OnMain(() => PvpInventory.TransferContainer(args), token);
                break;
            case "reforge":
                result = await NativeAgent.OnMain(() => PvpInventory.Reforge(args), token);
                break;
            case "pylon_list":
                return (await NativeAgent.OnMain(PylonList, token)).ToJsonString();
            case "pylon_use":
                result = await UsePylon(Int(args, "x", -1), Int(args, "y", -1), token);
                break;
            case "fishing_status":
                return (await NativeAgent.OnMain(FishingStatus, token)).ToJsonString();
            case "fish":
                result = await Fish(args, token);
                break;
            case "game_input":
                result = await NativeAgent.OnMain(() => ApplyGameInput(args), token);
                break;
            case "mod_input_list":
                return (await NativeAgent.OnMain(() => ModInputSystem.List(Text(args, "mod"), Int(args, "offset")), token)).ToJsonString();
            case "mod_input":
                result = await ModInputSystem.Press(Text(args, "key"), Int(args, "frames", 1), token,
                    args["when"], args["release_when"], Int(args, "wait_frames", 120));
                break;
            case "craft_recipes":
                return (await NativeAgent.OnMain(() => CraftAtCursor(args, execute: false), token)).ToJsonString();
            case "craft_recipe":
                result = await NativeAgent.OnMain(() => CraftAtCursor(args, execute: true), token);
                break;
            case "craft_to_slot":
                result = await NativeAgent.OnMain(() => CraftToSlot(args), token);
                break;
            case "housing":
                result = await NativeAgent.OnMain(() => Housing(args), token);
                break;
            case "equip_item":
                while (!await NativeAgent.OnMain(() => Main.LocalPlayer.dead
                    || Main.LocalPlayer.itemAnimation == 0 && Main.LocalPlayer.itemTime == 0, token))
                    await NativeAgent.NextUpdate(token);
                result = await NativeAgent.OnMain(() => Equipment.Swap(args), token);
                break;
            case "npc_dialogue_status":
                return (await NativeAgent.OnMain(NpcDialogue.Snapshot, token)).ToJsonString();
            case "shop_list":
                return (await NativeAgent.OnMain(() => PvpInventory.OpenShop(args, buy: false), token)).ToJsonString();
            case "shop_buy":
                result = await NativeAgent.OnMain(() => PvpInventory.OpenShop(args, buy: true), token);
                break;
            case "shop_sell":
                result = await NativeAgent.OnMain(() => PvpInventory.SellFromShop(args), token);
                break;
            case "npc_chat":
                string chatAction = Text(args, "action");
                if (chatAction == "close")
                    result = await NativeAgent.OnMain(() => { NpcDialogue.Close(); return NpcDialogue.Snapshot(); }, token);
                else if (chatAction == "choose") result = await NpcDialogue.Choose(Int(args, "npc", -1), Int(args, "npc_type", -1),
                    Int(args, "button"), Text(args, "expected_text"), token);
                else if (chatAction == "open")
                {
                    result = await NativeAgent.OnMain(() => NpcDialogue.Open(Int(args, "npc", -1), Int(args, "npc_type", -1)), token);
                    var chatClock = Stopwatch.StartNew();
                    while (result["error"] == null && result["open"]?.GetValue<bool>() == true
                        && result["buttons_ready"]?.GetValue<bool>() != true && chatClock.Elapsed.TotalSeconds < 3)
                    {
                        await Task.Delay(50, token);
                        result = await NativeAgent.OnMain(NpcDialogue.Snapshot, token);
                    }
                    if (result["open"]?.GetValue<bool>() == true && result["buttons_ready"]?.GetValue<bool>() != true)
                        result["error"] = "dialogue_ui_not_ready";
                }
                else throw new ArgumentException("npc_chat.action需要open/choose/close。");
                break;
            case "combat_observe":
                result = new JsonObject { ["error"] = "polling_disabled",
                    ["detail"] = "End this turn. Jev continues combat; code waits for player instructions or a bounded recovery request." };
                break;
            case "npc_combat_observe":
                result = await NativeAgent.OnMain(() =>
                {
                    int who = Int(args, "npc", -1), expected = Int(args, "npc_type", -1);
                    if (who < 0 || who >= Main.maxNPCs || !Main.npc[who].active || Main.npc[who].type != expected
                        || Main.npc[who].friendly || Main.npc[who].townNPC)
                        return new JsonObject { ["error"] = "target_changed" };
                    var npc = Main.npc[who]; var player = Main.LocalPlayer;
                    if (Microsoft.Xna.Framework.Vector2.Distance(player.Center, npc.Center) > 1280)
                        return new JsonObject { ["error"] = "target_out_of_observation_range" };
                    var requestedStances = new JsonArray();
                    if (args["stance_cells"] is JsonArray cells)
                    {
                        if (cells.Count is < 1 or > 12) throw new ArgumentException("stance_cells需要1..12个支撑格坐标。");
                        foreach (var cell in cells)
                            requestedStances.Add(PvpTerrain.ProbeStance(player, npc.Center,
                                cell["x"].GetValue<int>(), cell["y"].GetValue<int>()));
                    }
                    var terrain = PvpTerrain.Observe(player, npc.Center);
                    var probes = terrain["stance_probes"].AsArray();
                    var seen = probes.OfType<JsonObject>().Select(p => (Int(p, "support_x"), Int(p, "support_y"))).ToHashSet();
                    foreach (float fraction in new[] { .25f, .5f, .75f, 1f })
                    foreach (int dx in new[] { -6, 0, 6 })
                    foreach (int dy in new[] { -8, 0, 8 })
                    {
                        var sample = Microsoft.Xna.Framework.Vector2.Lerp(player.Center, npc.Center, fraction);
                        int x = (int)(sample.X / 16) + dx;
                        int firstY = (int)((sample.Y + player.height / 2f) / 16) + dy;
                        for (int y = firstY; y <= firstY + 8; y++)
                        {
                            if (!seen.Add((x, y))) continue;
                            var probe = PvpTerrain.ProbeStance(player, npc.Center, x, y);
                            if (probe["supported"]?.GetValue<bool>() != true) continue;
                            if (probe["body_fits"]?.GetValue<bool>() == true) probes.Add(probe);
                            break;
                        }
                    }
                    var weapons = player.inventory.Take(50).Where(item => CombatLoadout.Usable(item)
                        && (CombatLoadout.PreferredType == 0 || CombatLoadout.ContextualPreference || item.type == CombatLoadout.PreferredType)
                        && (item.useAmmo == 0 || player.HasAmmo(item)) && item.mana * player.manaCost <= player.statMana).ToArray();
                    JsonArray HittingWeapons(Microsoft.Xna.Framework.Vector2 source) => new(weapons
                        .Where(item => FightCoordinator.CanHitTargetFrom(player, item, source, npc.Center, npc.width / 2f))
                        .Select(item => (JsonNode)JsonValue.Create(item.type)).DistinctBy(item => item.ToString()).ToArray());
                    foreach (var stance in terrain["stance_probes"].AsArray().Concat(requestedStances).OfType<JsonObject>())
                    {
                        if (stance["x"] == null) continue;
                        var center = new Microsoft.Xna.Framework.Vector2(stance["x"].GetValue<float>(), stance["y"].GetValue<float>());
                        stance["target_distance_tiles"] = Microsoft.Xna.Framework.Vector2.Distance(center, npc.Center) / 16;
                        stance["player_distance_tiles"] = Microsoft.Xna.Framework.Vector2.Distance(center, player.Center) / 16;
                        stance["weapon_types"] = stance["body_fits"]?.GetValue<bool>() == true ? HittingWeapons(center) : new JsonArray();
                    }
                    return new JsonObject { ["npc"] = who, ["npc_type"] = npc.type, ["hp"] = npc.life,
                        ["distance_tiles"] = Microsoft.Xna.Framework.Vector2.Distance(player.Center, npc.Center) / 16,
                        ["attackable"] = npc.CanBeChasedBy(player), ["contact_damage"] = npc.damage,
                        ["dont_take_damage"] = npc.dontTakeDamage, ["immortal"] = npc.immortal,
                        ["clear_line"] = terrain["direct_line"]["clear"].DeepClone(),
                        ["current_weapon_types"] = HittingWeapons(player.Center),
                        ["requested_stances"] = requestedStances,
                        ["target_pos"] = new JsonObject { ["x"] = npc.Center.X, ["y"] = npc.Center.Y },
                        ["terrain"] = terrain,
                        ["limitations"] = "只读瞬时快照；NPC槽位可能复用。站位仅检查支撑和身体空间，未验证路径、落差、液体、陷阱或弹幕。选择后需检查危险，移动后刷新射界。" };
                }, token);
                break;
            case "combat_update":
                result = await NativeAgent.OnMain(() => PvpDuel.UpdateDirective(args), token);
                break;
            case "combat_stop":
                result = await NativeAgent.OnMain(() =>
                {
                    if (args["session"]?.GetValue<long>() != PvpDuel.Session) return new JsonObject { ["error"] = "session_mismatch" };
                    PvpDuel.Stop("agent_stopped"); return PvpDuel.Report();
                }, token);
                break;
            case "set_combat":
                string weaponNode = ActionTasks.NodeContext.Value;
                long combatScript = scriptInvocation.Value;
                result = await NativeAgent.OnMain(() =>
                {
                    if (BotState.PreserveSelfDefense && (args["auto_dodge"]?.GetValue<bool>() == false
                        || args["auto_attack"]?.GetValue<bool>() == false || args["boss_control"]?.GetValue<bool>() == false))
                        return new JsonObject { ["error"] = "waiting_requires_self_defense" };
                    double? reserve = args["movement_reserve_scale"]?.GetValue<double>();
                    if (reserve is double scale && (!double.IsFinite(scale) || scale < .05 || scale > 1))
                        return new JsonObject { ["error"] = "movement_reserve_scale_needs_0_05_to_1" };
                    string tactics = args["boss_tactics"]?.GetValue<string>()?.Trim();
                    if (tactics?.Length > 1200) return new JsonObject { ["error"] = "boss_tactics_exceeds_1200_characters" };
                    if (args["weapon_type"] != null || args["ammo_fallback_type"] != null)
                    {
                        var player = Main.LocalPlayer;
                        int weaponType = Int(args, "weapon_type", CombatLoadout.PreferredType);
                        int fallbackType = Int(args, "ammo_fallback_type", weaponType == CombatLoadout.PreferredType ? CombatLoadout.AmmoFallbackType : 0);
                        var weapon = weaponType > 0 ? player.inventory.Take(50).FirstOrDefault(item =>
                            item.type == weaponType && CombatLoadout.Usable(item)) : null;
                        if (weaponType < 0 || args["weapon_type"] != null && weaponType > 0 && weapon == null)
                            return new JsonObject { ["error"] = "weapon_type_must_be_usable_in_inventory" };
                        if (args["ammo_fallback_type"] != null && (fallbackType < 0 || fallbackType > 0
                            && (weaponType == 0 || fallbackType == weaponType || !player.inventory.Take(50)
                                .Any(item => item.type == fallbackType && CombatLoadout.CanUse(player, item)))))
                            return new JsonObject { ["error"] = "ammo_fallback_must_be_an_available_backup" };
                        if (weapon != null && weapon.useAmmo > 0 && !player.HasAmmo(weapon) && fallbackType == 0)
                            return new JsonObject { ["error"] = "weapon_missing_ammo", ["requested_weapon_type"] = weaponType,
                                ["use_ammo"] = weapon.useAmmo, ["weapon_type"] = CombatLoadout.PreferredType,
                                ["detail"] = "未修改战斗设置；补充匹配弹药或选择当前可用武器。" };
                        if (args["weapon_type"] != null)
                            CombatLoadout.SetPreference(weaponType, fallbackType, Bool(args, "contextual_weapon"), weaponNode);
                        else CombatLoadout.AmmoFallbackType = fallbackType;
                    }
                    if (args["boss_control"] != null || args["auto_dodge"] != null || args["auto_attack"] != null)
                    {
                        if (scriptBossOverride is { } scoped && scoped.Invocation != combatScript)
                            RestoreScriptBossControl(scoped.Invocation);
                        if (scriptBossOverride == null && combatScript != 0 && RequiresContinuousGoal
                            && (args["boss_control"]?.GetValue<bool>() == false || args["auto_dodge"]?.GetValue<bool>() == false
                                || args["auto_attack"]?.GetValue<bool>() == false))
                            scriptBossOverride = (combatScript, requestedBossControl, Combat.Enabled, Dodge.Enabled,
                                AgentPermissions.Dodge, AgentPermissions.Attack);
                    }
                    if (args["boss_control"] != null)
                    {
                        requestedBossControl = Bool(args, "boss_control");
                        SetBossControl(requestedBossControl.Value);
                    }
                    if (reserve is double requestedReserve)
                    {
                        bossBefore ??= (Combat.Enabled, Dodge.Enabled, Dodge.MovementReserveScale);
                        Dodge.MovementReserveScale = (float)requestedReserve;
                    }
                    if (tactics != null)
                        bossTactics = tactics.Length == 0 ? null : (Main.LocalPlayer.whoAmI, weaponNode, tactics);
                    if (args["auto_dodge"] != null) AgentPermissions.Dodge = Bool(args, "auto_dodge");
                    if (args["auto_attack"] != null) AgentPermissions.Attack = Bool(args, "auto_attack");
                    if (!AgentPermissions.Attack) { Combat.Stop(); FightCoordinator.Stop(); PlayerCombat.Stop(); }
                    if (args["movement_intent"] is JsonObject movementIntent)
                    {
                        var applied = FeedbackControl.Set(movementIntent);
                        if (applied["error"] != null) return applied;
                    }
                    if (args["frame_program"] is JsonObject frameProgram) FrameProgram.Set(frameProgram);
                    return new JsonObject { ["auto_dodge"] = AgentPermissions.Dodge, ["auto_attack"] = AgentPermissions.Attack,
                        ["frame_program"] = FrameProgram.Snapshot(),
                        ["movement_intent"] = FeedbackControl.Snapshot(),
                        ["weapon_type"] = CombatLoadout.PreferredType,
                        ["ammo_fallback_type"] = CombatLoadout.AmmoFallbackType,
                        ["contextual_weapon"] = CombatLoadout.ContextualPreference,
                        ["boss_control"] = BossStatus(fresh: true) };
                }, token);
                break;
            case "boss_status":
                return (await NativeAgent.OnMain(() => BossStatus(fresh: true), token)).ToJsonString();
            case "invasion_status":
                return (await NativeAgent.OnMain(() => InvasionStatus(), token)).ToJsonString();
            case "track":
                result = await NativeAgent.OnMain(() =>
                {
                    Tracking.Clear();
                    foreach (var item in args["items"].AsObject()) Tracking[item.Key] = item.Value.GetValue<int>();
                    return new JsonObject { ["outcome"] = "tracking" };
                }, token);
                break;
            case "descent_route":
                result = await DescentRoute(args, token);
                break;
            case "early_descent":
                result = await EarlyDescent(args, token);
                break;
            case "find_descent":
                result = await QueryDescent("/find_descent", args, token);
                break;
            case "item_info": case "find_biome":
            case "tile_names":
                result = await Call("/" + name, args, token);
                break;
            case "recipe":
                string recipeNode = ActionTasks.NodeContext.Value;
                result = await Call("/recipe", args, token);
                if (!string.IsNullOrEmpty(recipeNode) && result["recipes"] is JsonArray recipes)
                    await NativeAgent.OnMain(() => { RememberPreparationMaterials(recipeNode, recipes); return true; }, token);
                break;
            case "find_pyramids":
                return (await NativeAgent.OnMain(FindPyramids, token)).ToJsonString(ModelJson);
            case "find_tiles":
                result = await FindTiles(args, token);
                break;
            case "nav_to":
                if (Bool(args, "persistent_follow"))
                    return (await FollowTeammate(token)).ToJsonString(ModelJson);
                if (Text(args, "mode") == "stand" && !Bool(args, "open_only") && args["collect_target"] is JsonObject resource)
                {
                    int tx = Int(resource, "x", -1), ty = Int(resource, "y", -1), type = Int(resource, "type", -1);
                    JsonObject Ready()
                    {
                        var p = Main.LocalPlayer;
                        if (p.dead || p.suffocating || !WorldGen.InWorld(tx, ty)) return null;
                        var tile = Main.tile[tx, ty];
                        return tile.HasUnactuatedTile && tile.TileType == type
                            && CanCollect(p, tx, ty, MiningTool(p))
                            ? new JsonObject { ["condition_met"] = true, ["outcome"] = "collect_target_in_reach" } : null;
                    }
                    result = await NativeAgent.OnMain(Ready, token) ?? await Navigate(args, token, interruption: Ready);
                    break;
                }
                result = Bool(args, "open_only") ? await NavigateOpenDescent(args, token)
                    : await Navigate(args, token, useTaskArrival: true);
                break;
            case "mine_vein":
                result = await MineVein(args, token);
                break;
            case "chop_wood":
                int wantedWood = Int(args, "count");
                int wantedTrees = Int(args, "trees");
                if (args.ContainsKey("trees"))
                {
                    if (wantedTrees is < 1 or > 16) return "{\"error\":\"trees must be between 1 and 16\"}";
                    wantedWood = 0;
                }
                else if (wantedWood < 1 || wantedWood > 9999) return "{\"error\":\"count 必须在 1 到 9999 之间。\"}";
                string constraints = Text(args, "constraints");
                Func<JsonObject, CancellationToken, Task<string>> chooseTree = null;
                if (!string.IsNullOrWhiteSpace(constraints))
                {
                    var harvestBackend = await NativeAgent.OnMain(DecisionBackend.Select, token);
                    if (string.IsNullOrWhiteSpace(harvestBackend.Key))
                        return new JsonObject { ["error"] = "jev_key_missing", ["provider"] = harvestBackend.Provider }.ToJsonString();
                    var decision = new WoodHarvestDecision(HarvestHttp, harvestBackend);
                    chooseTree = async (scene, ct) =>
                    {
                        var clock = Stopwatch.StartNew();
                        string choice = await decision.Choose(scene, ct);
                        await NativeAgent.OnMain(() => { DiagLog.Write($"[harvest] jev choice={choice} ms={clock.ElapsedMilliseconds} scene={scene}"); return true; }, ct);
                        return choice;
                    };
                }
                await NativeAgent.OnMain(() => { StateSpacePlanner.PreserveTerrain = true; return true; }, token);
                try
                {
                    result = await WoodHarvest.Run(wantedWood, constraints, new GameWoodHarvest(), chooseTree, token, wantedTrees);
                }
                finally
                {
                    await NativeAgent.OnMain(() => { StateSpacePlanner.PreserveTerrain = false; return true; }, token);
                }
                break;
            case "mine":
                bool tunnel = args["dir"] != null;
                result = await CollectTarget(Int(args, "target_x"), Int(args, "target_y"), token, nonSolidOnly: tunnel);
                if (result != null) break;
                if (!tunnel)
                {
                    result = new JsonObject { ["outcome"] = "target_gone", ["mined"] = 0 };
                    break;
                }
                result = await Call("/mine", new JsonObject { ["dir"] = Text(args, "dir"),
                    ["target_wx"] = Int(args, "target_x"), ["target_wy"] = Int(args, "target_y") }, token);
                if (!Rejected(result)) result = await Wait("/mine_status", "running", "/mine_stop", 120, token,
                    reactionContext: new JsonObject { ["tool"] = name, ["args"] = args.DeepClone() });
                if (Text(result, "outcome") == "out_of_box"
                    || Text(result, "outcome") == "out_of_reach" && Int(result, "mined") > 0)
                {
                    var mining = result;
                    var navigation = await Navigate(new JsonObject { ["x"] = args["target_x"].DeepClone(),
                        ["y"] = args["target_y"].DeepClone(), ["mode"] = "mine" }, token);
                    if (Bool(navigation, "done"))
                        result = new JsonObject { ["outcome"] = "done", ["mined"] = mining["mined"]?.DeepClone(),
                            ["mining_attempt"] = mining.DeepClone(), ["mode_adjustment"] = "replanned_after_mining_drift" };
                    result["navigation"] = navigation;
                }
                if (!Rejected(result) && Text(result, "outcome") != "done")
                {
                    result["ok"] = false;
                    result["error"] = "mining_incomplete";
                }
                break;
            case "use_item":
                bool shapeHalf = Text(args, "target_shape") == "half";
                int shapeX = Int(args, "x"), shapeY = Int(args, "y");
                var usedItem = await NativeAgent.OnMain(() =>
                {
                    var player = Main.LocalPlayer;
                    int slot = Int(args, "slot", -1);
                    if (slot < 0 || slot >= player.inventory.Length) return null;
                    var item = player.inventory[slot];
                    if (item.IsAir || args["expected_type"] != null && Int(args, "expected_type") != item.type)
                        return new JsonObject { ["error"] = item.IsAir ? "empty_slot" : "stale_inventory",
                            ["slot"] = slot, ["actual_type"] = item.type, ["verified"] = false };
                    return new JsonObject { ["type"] = item.type, ["consumable"] = item.consumable, ["heal_life"] = item.healLife,
                        ["started_tick"] = (ulong)Main.GameUpdateCount,
                        ["hammer"] = item.hammer > 0 && item.pick == 0,
                        ["exact_pick"] = item.pick > 0,
                        ["target_present"] = item.pick > 0 && WorldGen.InWorld(shapeX, shapeY)
                            && Main.tile[shapeX, shapeY].HasUnactuatedTile,
                        ["collect_tool"] = item.pick > 0 || item.axe > 0 || item.hammer > 0,
                        ["count"] = player.inventory.Where(i => i.type == item.type).Sum(i => i.stack) };
                }, token);
                if (usedItem?["error"] != null) { result = usedItem; break; }
                if (!AllowTaskRecall && usedItem?["type"]?.GetValue<int>() is int usedType && IsRecallItem(usedType))
                    return "{\"error\":\"recall_forbidden_by_task\"}";
                if (shapeHalf && (usedItem?["hammer"]?.GetValue<bool>() != true
                    || !Bool(args, "strict") || Int(args, "duration_ticks") is < 1 or > 120))
                    return "{\"error\":\"half_block_needs_bounded_strict_hammer\"}";
                JsonObject ObservedShape()
                {
                    if (!shapeHalf || !WorldGen.InWorld(shapeX, shapeY)) return null;
                    var tile = Main.tile[shapeX, shapeY];
                    return tile.HasUnactuatedTile && tile.IsHalfBlock
                        ? new JsonObject { ["outcome"] = "shaped", ["verified"] = true } : null;
                }
                if (shapeHalf)
                {
                    var alreadyShaped = await NativeAgent.OnMain(ObservedShape, token);
                    if (alreadyShaped != null) { result = alreadyShaped; break; }
                }
                bool boundedCollect = usedItem?["collect_tool"]?.GetValue<bool>() == true && Int(args, "duration_ticks") > 0;
                bool exactPick = usedItem?["exact_pick"]?.GetValue<bool>() == true;
                if (usedItem?["collect_tool"]?.GetValue<bool>() == true && !boundedCollect)
                {
                    var collection = await CollectTarget(Int(args, "x"), Int(args, "y"), token, requestedSlot: Int(args, "slot", -1));
                    if (collection != null) { result = collection; break; }
                }
                result = await Call("/item_use", new JsonObject
                {
                    ["target_wx"] = Int(args, "x"), ["target_wy"] = Int(args, "y"), ["slot"] = Int(args, "slot", -1),
                    ["duration_ticks"] = Int(args, "duration_ticks", 30), ["strict"] = exactPick || Bool(args, "strict")
                }, token);
                if (!Rejected(result)) result = await Wait("/item_use_status", "active", "/item_use_stop", 60, token,
                    navigationProgress: boundedCollect ? _ => NativeAgent.OnMain(() =>
                    {
                        if (ObservedShape() is { } shaped) return shaped;
                        int duration = Int(args, "duration_ticks");
                        if (Main.GameUpdateCount - usedItem["started_tick"].GetValue<ulong>() < (ulong)duration) return null;
                        if (exactPick && usedItem["target_present"].GetValue<bool>() && !Main.tile[shapeX, shapeY].HasUnactuatedTile)
                        {
                            var finished = CallOnMain("/item_use_status", null, token);
                            if (!Rejected(finished) && !Bool(finished, "active")) return finished;
                        }
                        return new JsonObject { ["outcome"] = "time_elapsed", ["duration_ticks"] = duration, ["verified"] = false,
                            ["x"] = shapeX, ["y"] = shapeY };
                    }, token) : null,
                    reactionContext: new JsonObject { ["tool"] = name, ["args"] = args.DeepClone() },
                    onCompleted: async receipt =>
                    {
                        if (Text(receipt, "outcome") != "n/a" || usedItem?["consumable"]?.GetValue<bool>() != true) return;
                        await NativeAgent.OnMain(() =>
                        {
                            var player = Main.LocalPlayer;
                            int itemType = usedItem["type"].GetValue<int>();
                            int remaining = player.inventory.Where(i => i.type == itemType).Sum(i => i.stack);
                            int nextSlot = Array.FindIndex(player.inventory, 0, Math.Min(50, player.inventory.Length),
                                i => !i.IsAir && i.type == itemType);
                            receipt["item_type"] = itemType;
                            if (nextSlot >= 0) receipt["next_slot"] = nextSlot;
                            int consumed = usedItem["count"].GetValue<int>() - remaining;
                            receipt["consumed"] = Math.Max(0, consumed); receipt["verified"] = consumed > 0;
                            if (consumed > 0) receipt["outcome"] = "consumed";
                            else
                            {
                                receipt["error"] = "item_use_not_observed"; receipt["outcome"] = "no_progress";
                                receipt["reason"] = usedItem["heal_life"].GetValue<int>() > 0 && player.potionDelay > 0
                                    ? "potion_sickness" : "consumable_count_unchanged";
                            }
                            receipt["potion_delay_ticks"] = player.potionDelay;
                            return true;
                        }, token);
                    });
                if (exactPick && Text(result, "outcome") == "target_gone")
                {
                    result["error"] = "mining_target_missing";
                    result["x"] = shapeX; result["y"] = shapeY;
                }
                if (shapeHalf && !Rejected(result))
                    result = await NativeAgent.OnMain(ObservedShape, token)
                        ?? new JsonObject { ["error"] = "half_block_not_observed", ["use"] = result };
                break;
            case "place_at":
                result = await Place(args, token);
                break;
            case "build_bridge":
                result = await BuildBridge(args, token);
                break;
            case "house_site":
                int rooms = Int(args, "rooms", 1), direction = Int(args, "dir", 1);
                var site = new JsonObject { ["w"] = rooms * 5 + 1, ["h"] = 10, ["range"] = Int(args, "range", 100) };
                foreach (string field in new[] { "from_x", "from_y", "min_x", "max_x", "max_ladder" })
                    if (args[field] != null) site[field] = args[field].DeepClone();
                result = await Call("/scan_house", site, token);
                if (Bool(result, "found"))
                    result["build_args"] = new JsonObject { ["rooms"] = rooms, ["dir"] = direction,
                        ["x"] = result["at"][0].GetValue<int>() + (direction < 0 ? rooms * 5 : 0),
                        ["y"] = result["at"][1].GetValue<int>() };
                break;
            case "build_house":
                result = await BuildHouse(args, token);
                if (!Rejected(result) && result["accepted"]?.GetValue<bool>() == true)
                {
                    result = await Wait("/build_house_status", "running", "/build_house_stop", 0, token);
                    if (Text(result, "outcome") == "done")
                    {
                        var built = result;
                        await NativeAgent.OnMain(() =>
                        {
                            RememberRooms(Enumerable.Range(0, Int(built, "rooms"))
                                .Select(i => (Int(built, "x0") + Int(built, "dir") * (2 + 5 * i), Int(built, "floor_row") - 2)));
                            return true;
                        }, token);
                    }
                }
                break;
            case "hell_run":
            {
                var started = await NativeAgent.OnMain(() =>
                {
                    var escape = LastContactEscape;
                    var response = new JsonObject
                    {
                        ["accepted"] = StateSnapshotPlayer.StartHellRun(out string reason), ["reason"] = reason
                    };
                    return (Result: response, Escape: escape);
                }, token);
                result = started.Result;
                if (!Rejected(result))
                {
                    var ended = await Wait("/hell_run_status", "running", "/hell_run_stop", 0, token,
                        navigationProgress: _ => NativeAgent.OnMain<JsonObject>(() =>
                        {
                            StateSnapshotPlayer.ResumeHellConstruction();
                            return null;
                        }, token));
                    result = await NativeAgent.OnMain(() =>
                    {
                        if (Text(ended, "phase") != "idle") return ended;
                        ended["hardmode"] = Main.hardMode;
                        if (Main.hardMode) return ended;
                        if (StateSnapshotPlayer.HellRecoveryFailure is string recoveryFailure)
                            ended["construction_recovery_failure"] = recoveryFailure;
                        if (LastContactEscape != null && !ReferenceEquals(started.Escape, LastContactEscape)
                            && (!StateSnapshotPlayer.HellConstructionResumed || StateSnapshotPlayer.HellRecoveryFailure != null))
                        {
                            ended["error"] = "hell_run_contact_escape";
                            ended["outcome"] = "interrupted";
                            ended["contact_escape"] = LastContactEscape.DeepClone();
                        }
                        else
                        {
                            ended["error"] = "hell_run_ended_before_hardmode";
                            ended["outcome"] = "incomplete";
                            ended["bridge_outcome"] = BridgeStart.Outcome;
                            ended["bridge_reason"] = BridgeStart.Reason;
                        }
                        return ended;
                    }, token);
                }
                break;
            }
            case "interact":
                if (Text(args, "track_mode") == "boost")
                {
                    result = await InteractRailBoost(Int(args, "x"), Int(args, "y"), token);
                    break;
                }
                result = await NativeAgent.OnMain(() => HttpServerSystem.InteractAt(Int(args, "x"), Int(args, "y")), token);
                if (Text(result, "outcome") == "pending")
                {
                    int x = Int(result, "x"), y = Int(result, "y");
                    int world = Int(result, "world_id");
                    JsonObject confirmed = null;
                    for (int frame = 0; frame < 300 && confirmed == null; frame++)
                    {
                        await NativeAgent.NextUpdate(token);
                        confirmed = await NativeAgent.OnMain(() =>
                        {
                            var p = Main.LocalPlayer;
                            if (Main.gameMenu || Main.worldID != world || !p.active || p.dead)
                                return new JsonObject { ["error"] = "chest_open_interrupted", ["x"] = x, ["y"] = y };
                            if (p.chest < 0 || p.chest >= Main.chest.Length || Main.chest[p.chest] == null) return null;
                            var chest = Main.chest[p.chest];
                            bool opened = chest.x == x && chest.y == y;
                            HttpServerSystem.LastInteract = opened ? "opened" : "chest_changed";
                            return new JsonObject { ["outcome"] = opened ? "opened" : "chest_changed",
                                ["error"] = opened ? null : "chest_changed", ["chest"] = p.chest, ["x"] = chest.x, ["y"] = chest.y };
                        }, token);
                    }
                    result = confirmed ?? new JsonObject { ["error"] = "chest_open_not_confirmed", ["x"] = x, ["y"] = y };
                }
                else if (Text(result, "outcome") == "pending_minecart")
                {
                    int world = Int(result, "world_id");
                    var elapsed = Stopwatch.StartNew();
                    while (elapsed.Elapsed.TotalSeconds < 3)
                    {
                        string state = await NativeAgent.OnMain(() =>
                        {
                            var p = Main.LocalPlayer;
                            if (Main.gameMenu || Main.worldID != world || !p.active || p.dead || Manual.On) return "minecart_interrupted";
                            return p.mount.Active && p.mount.Cart ? "minecart_mounted" : null;
                        }, token);
                        if (state != null)
                        {
                            result["outcome"] = state;
                            result["verified"] = state == "minecart_mounted";
                            if (state != "minecart_mounted") result["error"] = state;
                            break;
                        }
                        await Task.Delay(20, token);
                    }
                    if (Text(result, "outcome") == "pending_minecart")
                    {
                        result["outcome"] = "unconfirmed";
                        result["error"] = "minecart_boarding_not_confirmed";
                    }
                    HttpServerSystem.LastInteract = Text(result, "outcome");
                }
                break;
            case "loot_all":
                result = await NativeAgent.OnMain(() =>
                {
                    int chest = Main.LocalPlayer.chest;
                    if (args["expected_container"] != null && Int(args, "expected_container") != chest)
                        return new JsonObject { ["error"] = "container_changed", ["container"] = chest };
                    var before = Main.netMode == NetmodeID.SinglePlayer && chest >= 0 && chest < Main.chest.Length
                        && Main.chest[chest] is { } source ? AgentTaskEvidence.ObserveChest(source.x, source.y) : null;
                    var revision = AgentTaskEvidence.ChestRevision;
                    var loot = HttpServerSystem.LootOpenChest();
                    if (chest >= 0 && Int(loot, "transferred_items") > 0)
                    {
                        loot["new_chest_loot_verified"] = AgentTaskEvidence.VerifyChest(before);
                        if (revision == AgentTaskEvidence.ChestRevision) AgentTaskEvidence.NoteChestTransfer();
                    }
                    return loot;
                }, token);
                break;
            case "craft_into_inventory":
                result = await NativeAgent.OnMain(() =>
                {
                    int amount = Int(args, "amount", 1);
                    if (amount is < 1 or > 9999) return new JsonObject { ["error"] = "invalid_craft_amount" };
                    int type = Int(args, "item_type");
                    if (type == 0)
                    {
                        var matches = ItemCatalog(Text(args, "name"));
                        var ids = matches["matches"].AsArray().Where(m => m["exact"]?.GetValue<bool>() == true)
                            .Select(m => m["type"].GetValue<int>()).Distinct().ToArray();
                        if (ids.Length != 1) return new JsonObject { ["error"] = "craft_item_unresolved", ["matches"] = matches["matches"].DeepClone() };
                        type = ids[0];
                    }
                    if (type < 1 || type >= Terraria.ModLoader.ItemLoader.ItemCount)
                        return new JsonObject { ["error"] = "invalid_craft_item" };
                    int crafted = CraftCoordinator.Craft(type, amount);
                    BotSettings.For(Main.LocalPlayer).RememberCraft(type, crafted);
                    if (crafted > 0) WorldFramesRequired = Math.Max(WorldFramesRequired, 2);
                    return new JsonObject { ["ok"] = crafted >= amount, ["crafted"] = crafted, ["wanted"] = amount,
                        ["item_type"] = type, ["name"] = Terraria.Lang.GetItemNameValue(type),
                        ["cursor_remainder"] = CraftCoordinator.LastOverflow, ["stop"] = CraftCoordinator.LastStop,
                        ["error"] = crafted >= amount ? null : crafted > 0 ? "partial" : CraftCoordinator.LastStop };
                }, token);
                break;
            case "act":
                if (args["steps"] is JsonArray { Count: > 0 } waitSteps && waitSteps.All(step => step is JsonObject wait
                    && wait.All(pair => pair.Key is "keys" or "until") && wait["keys"] is null or JsonArray { Count: 0 }
                    && wait["until"] is JsonObject { Count: 1 } until && until["frames"] is JsonValue)
                    && waitSteps.Sum(step => (long)Int(step["until"].AsObject(), "frames")) > 60
                    && await NativeAgent.OnMain(() => Plan.RequiresNodeExecution && Plan.Incomplete
                        && !FightCoordinator.IsActive && !BossMovementHasControl && !Main.LocalPlayer.sleeping.isSleeping, token))
                    return new JsonObject { ["host_yield"] = true, ["reason"] = "timed_wait_without_action",
                        ["detail"] = "Continue a prepared movement or other task action. For physics transitions use an observed condition such as landing." }.ToJsonString();
                bool cursorInput = args["expected_cursor"] is JsonObject;
                if (cursorInput && (args["steps"] is not JsonArray { Count: 1 } cursorSteps || cursorSteps[0] is not JsonObject cursorStep
                    || !Bool(cursorStep, "use") || Int(cursorStep["until"] as JsonObject ?? new JsonObject(), "frames") != 1
                    || cursorStep["when"] != null
                    || cursorStep["slot"] != null || cursorStep["at"] == null && cursorStep["rel"] == null
                    || args["repeat"] != null || args["combat_candidate"] != null))
                    return "{\"error\":\"cursor_use_needs_one_aimed_frame\"}";
                result = await CombatForecast.CheckLavaAct(args, token);
                if (result != null) break;
                if (!cursorInput && args["steps"] is JsonArray { Count: 1 } directSteps && directSteps[0] is JsonObject direct
                    && direct["at"] is JsonArray { Count: 2 } tileOffset && Bool(direct, "use")
                    && direct["until"]?["frames"] is JsonValue && direct["rel"] == null
                    && direct["when"] == null
                    && (direct["keys"] is null or JsonArray { Count: 0 }) && args["repeat"] == null)
                {
                    result = await NativeAgent.OnMain(() =>
                    {
                        var player = Main.LocalPlayer;
                        int slot = Int(direct, "slot", player.selectedItem);
                        if (player.dead || player.velocity != Microsoft.Xna.Framework.Vector2.Zero
                            || slot < 0 || slot >= player.inventory.Length) return null;
                        var item = player.inventory[slot];
                        if (item == null || item.IsAir || item.pick <= 0 && item.axe <= 0 && item.hammer <= 0) return null;
                        int x = ActExecutor.OriginCx(player) + tileOffset[0].GetValue<int>();
                        int y = ActExecutor.OriginCy(player) + tileOffset[1].GetValue<int>();
                        if (Reach.CanMine(player, x, y, item)) return null;
                        return new JsonObject { ["outcome"] = "no_progress", ["reason"] = "cursor_out_of_reach",
                            ["target"] = new JsonObject { ["x"] = x, ["y"] = y }, ["slot"] = slot };
                    }, token);
                    if (result != null) break;
                }
                JsonObject observation = null;
                bool observe = Bool(args, "observe");
                bool boundActReplay = false;
                if (observe)
                {
                    if (BeginActObservation == null || EndActObservation == null)
                        return "{\"error\":\"observation_unavailable\"}";
                    observation = await NativeAgent.OnMain(BeginActObservation, token);
                    if (Rejected(observation)) return observation.ToJsonString();
                }
                try
                {
                    if (cursorInput && !await NativeAgent.OnMain(() =>
                    {
                        var cursor = Main.mouseItem;
                        var expected = args["expected_cursor"].AsObject();
                        if (!Main.playerInventory || cursor.IsAir || Int(expected, "type", -1) != cursor.type
                            || Int(expected, "prefix", -1) != cursor.prefix || Int(expected, "stack", -1) != cursor.stack) return false;
                        cursorWorldItem = (cursor.type, cursor.prefix);
                        return true;
                    }, token))
                        return "{\"error\":\"cursor_changed_or_inventory_closed\"}";
                    bool measureMotion = AgentScript.CurrentReactions.Value?.MeasuringMotion == true;
                    var expectedLeader = AgentScript.CurrentReactions.Value?.MotionLeader;
                    var pursuitDecisions = expectedLeader == null ? null : DecisionChannels;
                    JsonObject movementTerrain = null;
                    JsonObject movementLeader = null;
                    Microsoft.Xna.Framework.Vector2 movementStart = default;
                    Microsoft.Xna.Framework.Vector2 movementVelocity = default;
                    JsonObject DispatchAct()
                    {
                        var escape = LastContactEscape;
                        if (pursuitDecisions != null && FollowingHuman && pursuitDecisions.ChoiceRevised("follow_motion", "movement"))
                        {
                            DiagLog.Write("[follow-launch-changed] newer movement choice");
                            return new JsonObject { ["outcome"] = "input_yielded_to_primary", ["reason"] = "movement_choice_revised" };
                        }
                        if (expectedLeader != null && FollowingHuman && FollowLaunchChanged(expectedLeader, Main.LocalPlayer, trailPlayer, trailRevision))
                        {
                            DiagLog.Write($"[follow-launch-changed] expected_input={expectedLeader["input_x"]} leader_velocity={trailPlayer?.velocity}");
                            return new JsonObject { ["outcome"] = "input_yielded_to_primary", ["reason"] = "leader_changed" };
                        }
                        if (measureMotion)
                        {
                            movementStart = new(Main.LocalPlayer.position.X, Main.LocalPlayer.position.Y);
                            movementVelocity = new(Main.LocalPlayer.velocity.X, Main.LocalPlayer.velocity.Y);
                            movementTerrain = TerrainInspection.Read(8);
                            if (FollowingHuman && trailPlayer is { active: true, dead: false } leader)
                                movementLeader = new JsonObject
                                {
                                    ["tick"] = Main.GameUpdateCount,
                                    ["dx"] = leader.Center.X - Main.LocalPlayer.Center.X,
                                    ["vx"] = leader.velocity.X,
                                    ["input_x"] = (leader.controlRight ? 1 : 0) - (leader.controlLeft ? 1 : 0)
                                };
                        }
                        var started = CallOnMain("/act", args, token);
                        act = (escape, !Rejected(started));
                        if (act.Item2) boundActReplay = CombatForecast.BindActReplay(args);
                        return started;
                    }
                    result = await NativeAgent.OnMain(DispatchAct, token);
                    if (result["error"]?.ToString() == "combat_candidate_changed"
                        && result["reason"]?.ToString().StartsWith("state_changed:", StringComparison.Ordinal) == true
                        && args["combat_candidate"]?["decision_forecast_id"] is JsonValue original)
                    {
                        DiagLog.Write($"[combat_dispatch_refresh] reason={result["reason"]} decision={original}");
                        var retry = args.DeepClone().AsObject();
                        retry["combat_candidate"]["forecast_id"] = original.DeepClone();
                        var refreshed = await CombatForecast.Refresh(retry, () => CombatAssessment(25), token);
                        if (Rejected(refreshed)) result = refreshed;
                        else
                        {
                            args = refreshed;
                            result = await NativeAgent.OnMain(DispatchAct, token);
                        }
                    }
                    if (!Rejected(result) && Text(result, "outcome") != "input_yielded_to_primary")
                        result = await Wait("/act_status", "active", "/act_stop", 120, token,
                        reactionContext: new JsonObject { ["tool"] = name, ["args"] = args.DeepClone() });
                    if (measureMotion && Text(result, "outcome") is "done" or "timeout" or "follow_interrupted" && result["player"]?["pos"] is JsonArray { Count: 2 } end)
                    {
                        result["entry_terrain"] = new JsonObject
                        {
                            ["origin"] = movementTerrain["origin"].DeepClone(),
                            ["player_bounds"] = movementTerrain["player_bounds"].DeepClone(),
                            ["rows"] = movementTerrain["rows"].DeepClone()
                        };
                        result["motion_delta"] = new JsonObject
                        {
                            ["leader_at_launch"] = movementLeader,
                            ["entry_velocity"] = new JsonArray(movementVelocity.X, movementVelocity.Y),
                            ["dx"] = end[0].GetValue<double>() - Math.Round(movementStart.X, 2),
                            ["dy"] = end[1].GetValue<double>() - Math.Round(movementStart.Y, 2)
                        };
                    }
                }
                finally
                {
                    if (boundActReplay) await NativeAgent.OnMain(() => { CombatForecast.ClearActReplay(); return true; }, default);
                    if (cursorInput)
                        await NativeAgent.OnMain(() => { cursorWorldItem = null; return true; }, default);
                    if (observe) observation = await NativeAgent.OnMain(EndActObservation, default);
                }
                if (observation != null) result["observation"] = observation;
                if (args["combat_candidate"] != null)
                    result = await NativeAgent.OnMain(() => CombatForecast.Receipt(args, result), token);
                break;
            case "fight":
                if (!await NativeAgent.OnMain(() => AgentPermissions.Attack, token))
                    return "{\"error\":\"玩家禁止自动攻击，请先确认是否修改许可。\"}";
                int[] types = (args["npc_types"] as JsonArray)?.Select(n => n.GetValue<int>()).ToArray();
                if (types != null && (types.Length == 0 || types.Any(t => t <= 0))) throw new ArgumentException("npc_types 不能为空且编号必须为正数。");
                string movement = args["movement"]?.GetValue<string>() ?? "auto";
                bool backgroundFight = Actions.RunningBackgroundFight;
                bool filteredFight = types != null || args.ContainsKey("movement");
                if (backgroundFight && !filteredFight) result = await Call("/fight", args, token);
                else result = await NativeAgent.OnMain(() =>
                {
                    float maxDist = args["max_dist"]?.Deserialize<float>() ?? (filteredFight ? 40f : 20f);
                    if (backgroundFight) FightCoordinator.Start(maxDist, types, movement);
                    else FightCoordinator.StartAction(maxDist, types, movement);
                    return new JsonObject { ["ok"] = true };
                }, token);
                if (!Rejected(result))
                {
                    result = await Wait("/fight_active", "active", "/fight", Math.Clamp((int)Math.Ceiling(args["seconds"]?.GetValue<double>() ?? 10), 1, 120), token,
                        reactionContext: new JsonObject { ["tool"] = name, ["args"] = args.DeepClone(), ["background_attack"] = backgroundFight });
                    if (!backgroundFight && result["outcome"] == null && await NativeAgent.OnMain(() => FightCoordinator.EndedWithoutTarget, token))
                        result["outcome"] = "no_actionable_target";
                    await Call("/fight", new JsonObject { ["active"] = false }, token);
                    if (Text(result, "outcome") == "timeout")
                        result = new JsonObject { ["outcome"] = "duration_elapsed",
                            ["detail"] = "本次攻击时段结束，不代表敌怪已击杀；导航继续，按实际需要决定是否再次攻击。" };
                }
                break;
            case "combat_start":
            case "duel_player":
                int duelTarget = Int(args, "player_id", -1);
                int? duelSeconds = args["seconds"] is JsonNode duration ? (int)Math.Ceiling(duration.GetValue<double>()) : null;
                result = await NativeAgent.OnMain(() =>
                {
                    int weaponSlot = Int(args, "slot", Main.LocalPlayer.selectedItem);
                    if (!PvpDuel.Start(duelTarget, duelSeconds, weaponSlot, Math.Clamp(Int(args, "max_dist", 300), 1, 600), Text(args, "strategy"), out string reason,
                        untilStopped: Bool(args, "until_stopped")))
                        return new JsonObject { ["error"] = reason };
                    if (args["constraints"] != null || args["instructions"] != null)
                    {
                        var patch = new JsonObject { ["session"] = PvpDuel.Session, ["expected_revision"] = PvpDuel.Directive.Revision,
                            ["constraints"] = args["constraints"]?.DeepClone(), ["instructions"] = args["instructions"]?.DeepClone() };
                        var updated = PvpDuel.UpdateDirective(patch);
                        if (updated["error"] != null) { PvpDuel.Stop("invalid_directive"); return updated; }
                    }
                    return PvpDuel.Report();
                }, token);
                break;
            case "fight_player":
                int target = Int(args, "player_id", -1);
                int seconds = Math.Clamp((int)Math.Ceiling(args["seconds"]?.GetValue<double>() ?? 10), 1, 120);
                float range = Math.Clamp(Int(args, "max_dist", 80), 1, 200);
                result = await NativeAgent.OnMain(() =>
                {
                    if (!PlayerCombat.Start(target, seconds, range, out string reason))
                        return new JsonObject { ["error"] = reason };
                    return new JsonObject { ["target_player"] = target, ["target_hp_before"] = Main.player[target].statLife,
                        ["self_pvp_enabled"] = Main.LocalPlayer.hostile };
                }, token);
                if (!Rejected(result))
                {
                    var timer = Stopwatch.StartNew();
                    while (await NativeAgent.OnMain(() => PlayerCombat.Active, token) && timer.Elapsed.TotalSeconds < seconds + 3)
                        await Task.Delay(150, token);
                    await NativeAgent.OnMain(() =>
                    {
                        if (PlayerCombat.Active) PlayerCombat.Stop("timeout");
                        result["outcome"] = PlayerCombat.Outcome;
                        result["target_hp_after"] = Main.player[target].statLife;
                        return true;
                    }, token);
                }
                break;
            default: throw new InvalidOperationException($"未知工具: {name}");
        }
        string output = await Result(result, before, token, act);
        return await ToolFinished(name, output, token);
    }

    static JsonObject ItemCatalog(string name) => AgentCatalog.Query(typeof(Terraria.ID.ItemID), name, type =>
        Terraria.ID.ContentSamples.ItemsByType.TryGetValue(type, out var item) ? new[] { item.Name } : Array.Empty<string>());

    static JsonObject TileCatalog(string name) => AgentCatalog.Query(typeof(Terraria.ID.TileID), name, type =>
        type < 0 || type >= Terraria.Map.MapHelper.tileOptionCounts.Length ? Array.Empty<string>() :
        Enumerable.Range(0, Terraria.Map.MapHelper.tileOptionCounts[type])
            .Select(option => Lang.GetMapObjectName(Terraria.Map.MapHelper.TileToLookup(type, option)))
            .Where(label => !string.IsNullOrWhiteSpace(label)).Distinct().ToArray());

    delegate void TileLight(Terraria.Tile tile, int x, int y, ref Terraria.Utilities.FastRandom random,
        ref Microsoft.Xna.Framework.Vector3 color);
    static readonly TileLight ReadTileLight = typeof(Terraria.Graphics.Light.TileLightScanner)
        .GetMethod("ApplyTileLight", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
        .CreateDelegate<TileLight>(new Terraria.Graphics.Light.TileLightScanner());

    static JsonObject TileEmission(int x, int y)
    {
        var random = new Terraria.Utilities.FastRandom(0);
        var color = Microsoft.Xna.Framework.Vector3.Zero;
        ReadTileLight(Main.tile[x, y], x, y, ref random, ref color);
        return new JsonObject { ["r"] = color.X, ["g"] = color.Y, ["b"] = color.Z,
            ["emits_light"] = color.X > 0 || color.Y > 0 || color.Z > 0 };
    }

    internal static JsonObject FindPyramids()
    {
        var player = Main.LocalPlayer.Center / 16;
        var candidates = new List<(int Index, int X, int Y, float Distance)>();
        for (int i = 0; i < Main.chest.Length; i++)
        {
            if (Main.chest[i] is not { } chest) continue;
            int x = chest.x, y = chest.y;
            if (x < 1 || x >= Main.maxTilesX - 1 || y < 1 || y >= Main.maxTilesY - 2) continue;
            var tile = Main.tile[x, y];
            if (!tile.HasTile || tile.TileType != Terraria.ID.TileID.Containers || tile.TileFrameX != 36 || tile.TileFrameY != 0
                || tile.WallType != Terraria.ID.WallID.SandstoneBrick) continue;
            var floor = Main.tile[x, y + 2];
            if (!floor.HasTile || floor.TileType != Terraria.ID.TileID.SandstoneBrick) continue;
            float distance = Microsoft.Xna.Framework.Vector2.Distance(player, new Microsoft.Xna.Framework.Vector2(x + 1, y + 1));
            candidates.Add((i, x, y, distance));
        }
        return new JsonObject { ["pyramids"] = new JsonArray(candidates.OrderBy(entry => entry.Distance)
            .Select(entry => (JsonNode)new JsonObject { ["chest_x"] = entry.X, ["chest_y"] = entry.Y,
                ["chest_id"] = entry.Index, ["distance_tiles"] = MathF.Round(entry.Distance, 1) }).ToArray()) };
    }

    internal static async Task<JsonObject> FindTiles(JsonObject args, CancellationToken token)
    {
        var catalog = await NativeAgent.OnMain(() => TileCatalog(Text(args, "name")), token);
        var exact = catalog["matches"].AsArray().Where(m => m["exact"].GetValue<bool>()).ToArray();
        int types = exact.Select(m => m["type"].GetValue<int>()).Distinct().Count();
        var area = GatherArea.Parse(args["source_area"] as JsonObject);
        const string unknownSourceDetail = "find_tiles查询方块类型，不是物品获取来源。若输入的是材料名，先game_catalog(kind:item)查物品编号，再用npc_drop_sources查NPC掉落或wiki_search/wiki_page查方块来源与变体；不要猜方块、NPC或frame编号。";
        if (area == null && args["emits_light"] != null)
            throw new ArgumentException("按emits_light筛选find_tiles需要source_area，不能忽略筛选条件。");
        if (area != null && types == 0)
            return new JsonObject { ["error"] = "unknown_tile_name", ["name_candidates"] = catalog["matches"].DeepClone(),
                ["detail"] = unknownSourceDetail };
        if (catalog["truncated"].GetValue<bool>() || types > 1)
            return new JsonObject { ["error"] = "ambiguous_tile_name", ["requested_name"] = Text(args, "name"),
                ["name_candidates"] = catalog["matches"].DeepClone() };
        if (types == 0)
        {
            var unresolved = await Call("/find_tiles", args, token);
            if (Text(unresolved, "error") is "unknown_tile_name" or "bad_params")
            {
                unresolved["name_candidates"] = catalog["matches"].DeepClone();
                unresolved["detail"] = unknownSourceDetail;
            }
            return unresolved;
        }
        var resolved = (JsonObject)args.DeepClone();
        resolved["name"] = exact[0]["internal"].GetValue<string>();
        if (area != null)
            return await NativeAgent.OnMain(() =>
            {
                if ((long)area.X + area.Width > Main.maxTilesX || (long)area.Y + area.Height > Main.maxTilesY)
                    throw new ArgumentException("source_area超出世界边界。");
                int type = exact[0]["type"].GetValue<int>();
                var matches = new List<JsonObject>();
                for (int x = area.X; x < area.X + area.Width; x++)
                    for (int y = area.Y; y < area.Y + area.Height; y++)
                        if (Main.tile[x, y].HasTile && Main.tile[x, y].TileType == type
                            && (args["frame_x"] == null || Main.tile[x, y].TileFrameX == Int(args, "frame_x"))
                            && (args["frame_y"] == null || Main.tile[x, y].TileFrameY == Int(args, "frame_y")))
                        {
                            var emission = TileEmission(x, y);
                            if (args["emits_light"] != null && Bool(args, "emits_light") != emission["emits_light"].GetValue<bool>()) continue;
                            double dx = x - Main.LocalPlayer.Center.X / 16, dy = y - Main.LocalPlayer.Center.Y / 16;
                            var match = new JsonObject { ["x"] = x, ["y"] = y, ["dist"] = (float)Math.Sqrt(dx * dx + dy * dy),
                                ["emission"] = emission,
                                ["tile_type"] = type, ["frame_x"] = (int)Main.tile[x, y].TileFrameX, ["frame_y"] = (int)Main.tile[x, y].TileFrameY };
                            if (type is Terraria.ID.TileID.Containers or Terraria.ID.TileID.Containers2)
                                match["locked"] = Chest.IsLocked(x, y);
                            matches.Add(match);
                        }
                int limit = Math.Clamp(Int(args, "n", 12), 1, 100);
                var ordered = matches.OrderBy(m => m["dist"].GetValue<float>()).ToArray();
                var selected = ordered.Take(limit).ToArray();
                foreach (var match in selected)
                    if (TerrainInspection.DestinationSandRisk(Int(match, "x"), Int(match, "y")) is { } risk)
                        match["destination_risk"] = risk;
                var variants = ordered.GroupBy(m => (X: m["frame_x"].GetValue<int>(), Y: m["frame_y"].GetValue<int>())).ToArray();
                return new JsonObject { ["tiles"] = new JsonArray(selected),
                    ["variants"] = new JsonArray(variants.Take(32).Select(group => (JsonNode)new JsonObject
                    { ["frame_x"] = group.Key.X, ["frame_y"] = group.Key.Y, ["count"] = group.Count(),
                        ["nearest"] = group.First().DeepClone() }).ToArray()),
                    ["variants_truncated"] = variants.Length > 32,
                    ["variants_detail"] = "汇总本次source_area和frame筛选下全部匹配格，独立于n截取；最多32种，按最近样本距离排序。frame不是Wiki样式号，不证明掉落物。由Agent选择进一步观察或试采，并核实所得。",
                    ["total_matches"] = matches.Count, ["truncated"] = matches.Count > limit,
                    ["source_area"] = area.Snapshot(), ["resolved_name"] = resolved["name"].DeepClone() };
            }, token);
        var result = await Call("/find_tiles", resolved, token);
        if (result["tiles"] is JsonArray tiles)
            await NativeAgent.OnMain(() =>
            {
                int stale = 0;
                for (int i = tiles.Count - 1; i >= 0; i--)
                {
                    int x = tiles[i]["x"].GetValue<int>(), y = tiles[i]["y"].GetValue<int>();
                    if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY
                        || !Main.tile[x, y].HasTile || Main.tile[x, y].TileType != exact[0]["type"].GetValue<int>()
                        || args["frame_x"] != null && Main.tile[x, y].TileFrameX != Int(args, "frame_x")
                        || args["frame_y"] != null && Main.tile[x, y].TileFrameY != Int(args, "frame_y"))
                    { tiles.RemoveAt(i); stale++; continue; }
                    tiles[i]["tile_type"] = (int)Main.tile[x, y].TileType;
                    tiles[i]["frame_x"] = (int)Main.tile[x, y].TileFrameX;
                    tiles[i]["frame_y"] = (int)Main.tile[x, y].TileFrameY;
                    tiles[i]["emission"] = TileEmission(x, y);
                    if (TerrainInspection.DestinationSandRisk(x, y) is { } risk)
                        tiles[i]["destination_risk"] = risk;
                }
                result["stale_candidates_removed"] = stale;
                return true;
            }, token);
        result["requested_name"] = Text(args, "name");
        result["resolved_name"] = resolved["name"].DeepClone();
        return result;
    }

    static async Task<string> ToolFinished(string name, string output, CancellationToken token, JsonObject args = null)
    {
        bool localIntent = AgentScript.CurrentIntent.Value != null;
        return await NativeAgent.OnMain(() =>
        {
            DiagLog.Write($"[agent] result {name} {output}");
            if (!ObservationTool(name, args))
                NativeAgent.Progress("Finished " + name, localIntent ? "continuing locally" : "waiting for decision", visible: false);
            return output;
        }, token);
    }

    internal static int BestMiningSlot(int x, int y)
    {
        var player = Main.LocalPlayer;
        int type = Main.tile[x, y].TileType;
        bool axe = Main.tileAxe[type], hammer = Main.tileHammer[type];
        int best = -1;
        (bool Workable, bool Reached, int Range, int Speed, int Power) rank = default;
        for (int i = 0; i < 50; i++)
        {
            var item = player.inventory[i];
            if (item == null || item.IsAir) continue;
            int power = axe ? item.axe : hammer ? item.hammer : item.pick;
            if (power <= 0) continue;
            int interval = Terraria.ModLoader.CombinedHooks.TotalUseTime(item.useTime, player, item);
            int frames = axe || hammer
                ? ((100 + power - 1) / power) * interval
                : DigTable.NominalMineFrames(x, y, power, interval);
            bool reached = Reach.CanMine(player, x, y, item);
            var candidate = (frames < DigTable.Unmineable, reached, reached ? 0 : item.tileBoost, -frames, power);
            if (best >= 0 && candidate.CompareTo(rank) <= 0) continue;
            rank = candidate;
            best = i;
        }
        return best;
    }

    internal static Task<JsonObject> CollectTarget(int x, int y, CancellationToken token, bool nonSolidOnly = true, int requestedSlot = -1,
        Func<JsonObject> completion = null, bool localOnly = false) => CollectTargetAttempt(x, y, token, nonSolidOnly, requestedSlot, completion, expected: null, localOnly);

    static async Task<JsonObject> CollectTargetAttempt(int x, int y, CancellationToken token, bool nonSolidOnly, int requestedSlot,
        Func<JsonObject> completion, (int Type, int FrameX, int FrameY)? expected, bool localOnly = false)
    {
        (int Type, int FrameX, int FrameY) Identity() =>
            (Main.tile[x, y].TileType, Main.tile[x, y].TileFrameX, Main.tile[x, y].TileFrameY);
        (int Type, int FrameX, int FrameY) original = default;
        bool CanReacquire((int Type, int FrameX, int FrameY) identity) => !Main.LocalPlayer.dead && !Main.LocalPlayer.suffocating
            && Main.tile[x, y].HasUnactuatedTile && Identity() == identity && Control.CheckAt(ControlBehavior.Mining, x, y) == null;
        bool InMiningRange(int slot)
        {
            var player = Main.LocalPlayer;
            return Reach.CanMine(player, x, y, player.inventory[slot]);
        }
        int CollectSlot() => requestedSlot >= 0 ? requestedSlot : BestMiningSlot(x, y);
        var target = await NativeAgent.OnMain(() =>
        {
            if (!WorldGen.InWorld(x, y)) return null;
            if (expected is { } prior && !CanReacquire(prior)) return null;
            var tile = Main.tile[x, y];
            if (!tile.HasUnactuatedTile || nonSolidOnly && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType]) return null;
            original = Identity();
            int Power(Item item) => Main.tileAxe[tile.TileType] ? item.axe : Main.tileHammer[tile.TileType] ? item.hammer : item.pick;
            int slot = CollectSlot();
            return new JsonObject { ["slot"] = slot, ["in_reach"] = slot >= 0 && InMiningRange(slot),
                ["tool_boost"] = slot >= 0 ? Main.LocalPlayer.inventory[slot].tileBoost : 0,
                ["solid"] = Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType],
                ["accepted_traps"] = tile.TileType == Terraria.ID.TileID.PressurePlates && slot >= 0
                    && Power(Main.LocalPlayer.inventory[slot]) > 0 ? new JsonArray(new JsonObject {
                        ["x"] = x, ["y"] = y, ["type"] = (int)tile.TileType,
                        ["frame_x"] = (int)tile.TileFrameX, ["frame_y"] = (int)tile.TileFrameY }) : null };
        }, token);
        if (AgentScript.CurrentReactions.Value?.OnRouteOnly == true && (target == null || !Bool(target, "in_reach")))
            return new JsonObject { ["outcome"] = "detour_yielded" };
        if (target == null) return null;
        int collectSlot = Int(target, "slot", -1);
        if (collectSlot < 0) return new JsonObject { ["error"] = "no_collect_tool" };
        if (!Bool(target, "in_reach"))
        {
            if (localOnly) return new JsonObject { ["outcome"] = "out_of_reach" };
            bool CanReachCurrentTool()
            {
                int slot = CollectSlot();
                return slot >= 0 && InMiningRange(slot);
            }
            JsonObject ReadyToCollect() => completion?.Invoke()
                ?? (!Main.LocalPlayer.suffocating && CanReachCurrentTool()
                    ? new JsonObject { ["outcome"] = "collect_target_in_reach", ["condition_met"] = true } : null);
            bool Arrived(JsonObject result) => Bool(result, "done") || Text(result, "outcome") == "collect_target_in_reach";
            JsonObject Approach(string mode) => new() { ["x"] = x, ["y"] = y, ["mode"] = mode,
                ["tool_slot"] = mode == "use" ? JsonValue.Create(collectSlot) : null,
                ["accepted_traps"] = target["accepted_traps"]?.DeepClone() };
            Task<JsonObject> ReachTarget(string mode) => Bool(target, "solid") && expected == null
                ? Navigate(Approach(mode), token, interruption: ReadyToCollect)
                : NavigateTreasure(Approach(mode), token, ReadyToCollect);
            var approach = await ReachTarget(expected != null || Int(target, "tool_boost") != 0
                ? "use" : Bool(target, "solid") ? "mine" : "interact");
            var completed = completion == null ? null : await NativeAgent.OnMain(completion, token);
            if (completed != null) return completed;
            if (!Arrived(approach))
                return new JsonObject { ["error"] = "cannot_reach_collect_target", ["navigation"] = approach };
            if (await NativeAgent.OnMain(() => !Main.tile[x, y].HasUnactuatedTile, token))
                return new JsonObject { ["outcome"] = "removed", ["mode_adjustment"] = "navigation_mined_target" };
            bool reachable = await NativeAgent.OnMain(CanReachCurrentTool, token);
            if (!reachable && expected == null && !Bool(target, "solid"))
            {
                approach = await ReachTarget("stand");
                completed = completion == null ? null : await NativeAgent.OnMain(completion, token);
                if (completed != null) return completed;
                if (!Arrived(approach))
                    return new JsonObject { ["error"] = "cannot_reach_collect_target", ["navigation"] = approach };
                reachable = await NativeAgent.OnMain(CanReachCurrentTool, token);
            }
            if (!reachable) return new JsonObject { ["error"] = "collect_target_out_of_mining_range",
                ["x"] = x, ["y"] = y, ["navigation"] = approach };
        }
        var result = await NativeAgent.OnMain(() =>
        {
            if (localOnly && completion?.Invoke() is { } changed) return changed;
            if (expected is { } prior && !CanReacquire(prior)) return new JsonObject { ["error"] = "collection_target_changed" };
            collectSlot = CollectSlot();
            if (collectSlot < 0) return new JsonObject { ["error"] = "no_collect_tool" };
            return CallOnMain("/item_use", new JsonObject { ["target_wx"] = x, ["target_wy"] = y,
                ["slot"] = collectSlot, ["strict"] = true }, token);
        }, token);
        if (localOnly && result["outcome"] != null) return result;
        if (!Rejected(result)) result = await Wait("/item_use_status", "active", "/item_use_stop", 15, token,
            navigationProgress: completion == null ? null : _ => NativeAgent.OnMain(completion, token),
            reactionContext: new JsonObject { ["tool"] = "use_item", ["args"] = new JsonObject {
                ["slot"] = collectSlot, ["x"] = x, ["y"] = y, ["strict"] = true } });
        result["mode_adjustment"] = "target_use_collect_tool";
        if (!localOnly && expected == null && Text(result, "reason") == "out_of_reach")
        {
            var retried = await CollectTargetAttempt(x, y, token, nonSolidOnly, requestedSlot, completion, expected: original);
            if (retried != null)
            {
                retried["range_recovery"] = result;
                return retried;
            }
        }
        return result;
    }

    static async Task<JsonObject> QueryDescent(string path, JsonObject args, CancellationToken token)
    {
        var tool = await NativeAgent.OnMain(() => MazeWand.ReadMiningTool(), token);
        var query = args.DeepClone().AsObject();
        query["pick_power"] = tool.power;
        query["pick_swing_frames"] = tool.swingFrames;
        return await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var response = HttpServerSystem.Dispatch(path, query.ToJsonString(ModelJson));
            var result = JsonNode.Parse(response.Body).AsObject();
            if (response.Status >= 400 && result["error"] == null) result["error"] = $"status {response.Status}";
            return result;
        }, token);
    }

    static async Task<JsonObject> EarlyDescent(JsonObject args, CancellationToken token)
    {
        if (Bool(args, "local_only")) return await LocalDescent(Bool(args, "survey_alternatives"), token);
        string biome = Text(args, "biome");
        string[] candidates = biome == "" ? new[] { "forest", "snow", "jungle" } : new[] { biome };
        if (candidates.Any(name => name is not ("forest" or "snow" or "jungle")))
            return new JsonObject { ["error"] = "invalid_early_descent_biome" };
        var (origin, miningTool, bodyWidth) = await NativeAgent.OnMain(() =>
            (DescentOrigin(), MazeWand.ReadMiningTool(), Main.LocalPlayer.width), token);
        int originX = Int(origin, "x"), originY = Int(origin, "y");
        bool underground = Bool(origin, "below_surface");
        var searches = candidates.Select(name => (name, nearby: false));
        if (!underground) searches = searches.Concat(candidates.Select(name => (name, nearby: true)));
        var routes = await Task.WhenAll(searches.Select(async search => (search.name, search.nearby,
            route: await QueryDescent("/descent_main_route", new JsonObject { ["name"] = search.name,
                ["nearby"] = search.nearby, ["limit"] = 512, ["cavern"] = true, ["origin"] = origin.DeepClone() }, token))));
        return await Task.Run(() =>
        {
            static bool BlocksBody(int x, int y)
            {
                var tile = Main.tile[x, y];
                return tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];
            }
            var findings = new List<JsonObject>();
            var entrances = new HashSet<(int, int)>();
            foreach (var (name, nearby, route) in routes)
            {
                token.ThrowIfCancellationRequested();
                if (route["line"] is not JsonArray { Count: > 0 } line)
                {
                    if (nearby) continue;
                    findings.Add(new JsonObject { ["biome"] = name, ["reason"] = route["reason"]?.DeepClone() ?? route["error"]?.DeepClone() });
                    continue;
                }
                var entrance = line[0];
                int ex = entrance[0].GetValue<int>(), ey = entrance[1].GetValue<int>();
                if (!entrances.Add((ex, ey))) continue;
                var join = route["resume"]?["local_join"] as JsonObject;
                if (underground)
                {
                    int offset = join == null ? -1 : Int(join, "offset");
                    if (offset < 0 || offset >= line.Count)
                    {
                        findings.Add(new JsonObject { ["biome"] = name, ["reason"] = "no_open_descent_join",
                            ["resume"] = route["resume"]?.DeepClone() });
                        continue;
                    }
                    line = new JsonArray(line.Skip(offset).Select(point => point.DeepClone()).ToArray());
                }
                int targetDepth = Math.Min((int)Main.rockLayer, ey + 72);
                int surveyDepth = Math.Min((int)Main.rockLayer + 64, ey + 144);
                var dig = new HashSet<(int, int)>();
                var digOrder = new List<(int, int)>();
                string reason = null;
                JsonObject obstruction = null;
                var waypoints = new JsonArray();
                var spine = new List<(int x, int y)>();
                bool reached = false;
                bool reachesCavity = false;
                int index = 0;
                for (; index < line.Count; index++)
                {
                    int x = line[index][0].GetValue<int>(), y = line[index][1].GetValue<int>();
                    if (!WorldGen.InWorld(x, y, 4)) { if (!reached) reason = "world_edge"; break; }
                    int arrivalY = BlocksBody(x, y) && !BlocksBody(x, y - 1)
                        && !BlocksBody(x, y - 2) && !BlocksBody(x, y - 3) ? y - 1 : y;
                    int beforeDig = digOrder.Count;
                    for (int dy = 0; dy < 3 && reason == null; dy++)
                    for (int dx = -1; dx <= 1 && reason == null; dx++)
                    {
                        int bodyY = arrivalY - dy;
                        if (TerrainInspection.UndergroundDesertWall(x + dx, bodyY)) { reason = "underground_desert"; continue; }
                        if (dx != 0 || !BlocksBody(x, bodyY) || dig.Contains((x, bodyY))) continue;
                        if (DigTable.NominalMineFrames(x, bodyY, miningTool.power, miningTool.swingFrames) >= DigTable.Unmineable)
                        {
                            reason = "unmineable_excavation";
                            obstruction = new JsonObject { ["x"] = x, ["y"] = bodyY, ["type"] = Main.tile[x, bodyY].TileType };
                            continue;
                        }
                        dig.Add((x, bodyY));
                        digOrder.Add((x, bodyY));
                    }
                    if (reason != null)
                    {
                        if (reached)
                        {
                            reason = null;
                            for (int i = beforeDig; i < digOrder.Count; i++) dig.Remove(digOrder[i]);
                        }
                        break;
                    }
                    spine.Add((x, arrivalY));
                    if (dig.Count > 0 && !BlocksBody(x, arrivalY) && !BlocksBody(x, arrivalY - 1) && !BlocksBody(x, arrivalY - 2))
                        reachesCavity = true;
                    reached |= y >= targetDepth;
                    if (index % 20 == 0 || y >= surveyDepth)
                        waypoints.Add(new JsonObject { ["x"] = x, ["y"] = arrivalY, ["junction"] = index });
                    if (y >= surveyDepth) break;
                }
                if (dig.Count > 0 && !reachesCavity) reason ??= "surface_excavation";
                if (!reached) reason ??= "short_descent";
                if (spine.Count > 0 && Int(waypoints[^1].AsObject(), "junction") < spine.Count - 1)
                    waypoints.Add(new JsonObject { ["x"] = spine[^1].x, ["y"] = spine[^1].y, ["junction"] = spine.Count - 1 });
                int approach = underground ? Math.Abs(Int(join, "x") - originX) + Math.Abs(Int(join, "y") - originY)
                    : Math.Abs(ex - originX) + Math.Abs(ey - originY);
                int approachCost = underground ? Int(join, "open_path_cost") : approach * 3;
                if (bodyWidth > 16 && reason == null)
                {
                    foreach (var (x, y) in digOrder)
                    {
                        if (!BlocksBody(x - 1, y) || !BlocksBody(x + 1, y)
                            || dig.Contains((x - 1, y)) || dig.Contains((x + 1, y))) continue;
                        int left = DigTable.NominalMineFrames(x - 1, y, miningTool.power, miningTool.swingFrames);
                        int right = DigTable.NominalMineFrames(x + 1, y, miningTool.power, miningTool.swingFrames);
                        if (Math.Min(left, right) >= DigTable.Unmineable)
                        {
                            reason = "unmineable_excavation";
                            obstruction = new JsonObject { ["x"] = x, ["y"] = y, ["reason"] = "no_body_clearance" };
                            break;
                        }
                        dig.Add((left <= right ? x - 1 : x + 1, y));
                    }
                }
                int digFrames = dig.Sum(tile => DigTable.NominalMineFrames(tile.Item1, tile.Item2, miningTool.power, miningTool.swingFrames));
                var findingsForRoute = new JsonObject { ["biome"] = name, ["reason"] = reason, ["estimated_dig_tiles"] = dig.Count,
                    ["approach_tiles"] = approach, ["depth_target"] = targetDepth,
                    ["score"] = approachCost + index * 3 + digFrames, ["nominal_dig_frames"] = digFrames,
                    ["waypoints"] = waypoints };
                if (reason == "unmineable_excavation") findingsForRoute["obstruction"] = obstruction;
                if (reason == null) AddEarlyResourceStops(findingsForRoute, spine);
                findings.Add(findingsForRoute);
            }
            var best = findings.Where(candidate => candidate["reason"] == null)
                .OrderByDescending(candidate => candidate["resource_yield"].GetValue<double>())
                .ThenBy(candidate => Int(candidate, "score")).FirstOrDefault();
            return new JsonObject { ["found"] = best != null, ["route"] = best?.DeepClone(),
                ["origin"] = origin,
                ["candidates"] = new JsonArray(findings.Select(candidate => (JsonNode)candidate).ToArray()) };
        }, token);
    }

    internal static async Task<JsonObject> LocalDescent(bool surveyAlternatives, CancellationToken token)
    {
        var origin = await NativeAgent.OnMain(() =>
        {
            var observed = DescentOrigin();
            if (surveyAlternatives)
            {
                var player = Main.LocalPlayer;
                observed["in_liquid"] = player.wet || player.honeyWet || player.lavaWet;
                observed["breath"] = player.breath;
                observed["max_breath"] = player.breathMax;
            }
            return observed;
        }, token);
        var start = (x: Int(origin, "x"), y: Int(origin, "y"));
        var local = await Task.Run(() => MazeWand.OpenResourceApproaches(new[] { start },
            MazeWand.FlatTripH(Int(origin, "radius")), token: token, dry: true), token);
        var candidate = local.Where(entry => entry.Key.y > start.y).DefaultIfEmpty()
            .MaxBy(entry => (entry.Key.y, -entry.Value.cost, -Math.Abs(entry.Key.x - start.x)));
        var result = candidate.Key.y > start.y
            ? new JsonObject { ["found"] = true, ["origin"] = origin, ["target"] = new JsonObject
                { ["x"] = candidate.Key.x, ["y"] = candidate.Key.y, ["open_path_cost"] = candidate.Value.cost } }
            : new JsonObject { ["found"] = false, ["reason"] = "no_lower_dry_approach", ["origin"] = origin };
        if (!surveyAlternatives) return result;

        var pick = await NativeAgent.OnMain(() => MazeWand.ReadMiningTool(), token);
        result["alternatives"] = await Task.Run(() =>
        {
            int openBudget = MazeWand.FlatTripH(300), editBudget = MazeWand.FlatTripH(120);
            var dry = MazeWand.OpenResourceApproaches(new[] { start }, openBudget, token: token, dry: true);
            var wet = MazeWand.OpenResourceApproaches(new[] { start }, editBudget, token: token);
            var excavated = pick.power > 0 ? MazeWand.ExcavatedResourceApproaches(start, editBudget, pick, token) : null;
            JsonArray Summarize(Dictionary<(int x, int y), (int junction, int cost)> cells)
                => new(cells.Where(cell => cell.Key.y > start.y).OrderBy(cell => cell.Value.cost)
                    .ThenByDescending(cell => cell.Key.y).Take(6).Select(cell => (JsonNode)new JsonObject
                    { ["x"] = cell.Key.x, ["y"] = cell.Key.y, ["cost"] = cell.Value.cost,
                        ["falling_terrain"] = TerrainInspection.DestinationSandRisk(cell.Key.x, cell.Key.y) }).ToArray());
            foreach (var (cell, dryPath) in dry)
            {
                if (wet.TryGetValue(cell, out var wetPath) && dryPath.cost <= wetPath.cost) wet.Remove(cell);
                if (excavated != null && excavated.TryGetValue(cell, out var dugPath) && dryPath.cost <= dugPath.cost) excavated.Remove(cell);
            }
            var retreat = new JsonArray();
            if (dry.Count > 0)
            {
                var edges = new[] { dry.MinBy(cell => (cell.Key.x, cell.Value.cost)), dry.MaxBy(cell => (cell.Key.x, -cell.Value.cost)),
                    dry.MinBy(cell => (cell.Key.y, cell.Value.cost)) };
                foreach (var edge in edges.DistinctBy(cell => cell.Key))
                    if (edge.Key != start)
                        retreat.Add(new JsonObject { ["x"] = edge.Key.x, ["y"] = edge.Key.y, ["cost"] = edge.Value.cost });
            }
            return new JsonObject { ["dry_path_budget"] = openBudget, ["alternative_path_budget"] = editBudget,
                ["dry"] = Summarize(dry), ["dry_retreat"] = retreat, ["through_water"] = Summarize(wet),
                ["with_excavation"] = excavated == null ? new JsonArray() : Summarize(excavated) };
        }, token);
        return result;
    }

    static void AddEarlyResourceStops(JsonObject route, IReadOnlyList<(int x, int y)> spine)
    {
        const int detourBudget = 72;
        var watch = Stopwatch.StartNew();
        var approaches = MazeWand.OpenResourceApproaches(spine, detourBudget);
        var nonemptyChests = Main.chest.Where(chest => chest != null && chest.item.Any(item => !item.IsAir))
            .Select(chest => (chest.x, chest.y)).ToHashSet();
        var stops = new Dictionary<(int x, int y), (string kind, int junction, int cost, int approachX, int approachY)>();
        foreach (var (spot, path) in approaches)
        for (int dy = -3; dy <= 0; dy++)
        for (int dx = -2; dx <= 2; dx++)
        {
            int x = spot.x + dx, y = spot.y + dy;
            var tile = Main.tile[x, y];
            if (!tile.HasUnactuatedTile || tile.TileFrameX % 36 != 0 || tile.TileFrameY % 36 != 0) continue;
            string kind = tile.TileType switch
            {
                TileID.Heart => "heart",
                TileID.Containers or TileID.Containers2 => "chest",
                _ => null
            };
            if (kind == null || Control.ForbiddenAt(kind == "heart" ? ControlBehavior.Mining : ControlBehavior.Direct, x, y)) continue;
            if (stops.TryGetValue((x, y), out var previous) && previous.cost <= path.cost) continue;
            if (kind == "chest" && (!nonemptyChests.Contains((x, y)) || Chest.IsLocked(x, y))) continue;
            stops[(x, y)] = (kind, path.junction, path.cost, spot.x, spot.y);
        }
        var ordered = stops.OrderBy(pair => pair.Value.cost).ThenBy(pair => pair.Value.junction)
            .ThenBy(pair => pair.Key.x).ThenBy(pair => pair.Key.y).Take(8).OrderBy(pair => pair.Value.junction).ToArray();
        int cost = Int(route, "score") + ordered.Sum(pair => pair.Value.cost * 2);
        int units = ordered.Sum(pair => pair.Value.kind == "heart" ? 2 : 1);
        route["resource_yield"] = units * 1000.0 / Math.Max(1, cost);
        route["estimated_cost"] = cost;
        route["stops"] = new JsonArray(ordered.Select(pair =>
        {
            var junction = spine[pair.Value.junction];
            return (JsonNode)new JsonObject { ["x"] = pair.Key.x, ["y"] = pair.Key.y, ["kind"] = pair.Value.kind,
                ["line_x"] = junction.x, ["line_y"] = junction.y, ["junction"] = pair.Value.junction,
                ["approach_x"] = pair.Value.approachX, ["approach_y"] = pair.Value.approachY,
                ["detour_cost"] = pair.Value.cost };
        }).ToArray());
        DiagLog.Write($"[early-resource-route] biome={route["biome"]} cells={approaches.Count} stops={ordered.Length} cost={cost} elapsed_ms={watch.ElapsedMilliseconds}");
    }

    static JsonObject DescentOrigin()
    {
        var player = Main.LocalPlayer;
        var (x, y) = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
        return new JsonObject { ["x"] = x, ["y"] = y,
            ["below_surface"] = player.ZoneDirtLayerHeight || player.ZoneRockLayerHeight || player.ZoneUnderworldHeight,
            ["radius"] = Watches.Radius };
    }

    static async Task<JsonObject> DescentRoute(JsonObject args, CancellationToken token)
    {
        if (Bool(args, "prefetch"))
            return await QueryDescent("/descent_main_route", new JsonObject { ["name"] = Text(args, "name"),
                ["dry"] = Bool(args, "dry"), ["prefetch"] = true }, token);
        int treasureOffset = Int(args, "treasure_offset", 0), treasureLimit = Int(args, "treasure_limit", 16);
        if (treasureOffset < 0 || treasureLimit is < 1 or > 32) throw new ArgumentException("宝藏分页需要非负offset和1..32的limit。");
        var origin = await NativeAgent.OnMain(DescentOrigin, token);
        var route = await QueryDescent("/descent_main_route", new JsonObject { ["name"] = Text(args, "name"),
            ["offset"] = Int(args, "offset", 0), ["limit"] = Int(args, "limit", 256), ["dry"] = Bool(args, "dry"),
            ["origin"] = origin }, token);
        if (Rejected(route) || route["found"]?.GetValue<bool>() != true) return route;
        if (Bool(args, "dry") || Text(route, "line_kind") == "cavern_descent")
        {
            route["treasures_status"] = "requires_local_survey";
            return route;
        }
        var query = new JsonObject { ["name"] = Text(args, "name") };
        foreach (string field in new[] { "dig_max", "walk_max", "dig_max2", "walk_max2" })
            if (args[field] != null) query[field] = args[field].DeepClone();
        var background = await Call("/descent_route_status", query, token);
        string status = background["status"]?.ToString();
        if (status == "not_started")
        {
            var started = await Call("/descent_route_async", query, token);
            status = Rejected(started) ? "failed" : "running";
            if (Rejected(started)) route["treasures_error"] = started;
        }
        route["treasures_status"] = status;
        route["treasure_offset"] = treasureOffset;
        if (status == "ready" && background["result"]?["treasures"] is JsonArray treasures)
        {
            route["treasures"] = new JsonArray(treasures.Skip(treasureOffset).Take(treasureLimit).Select(t => t.DeepClone()).ToArray());
            route["treasures_total"] = treasures.Count;
            route["treasures_next_offset"] = treasureOffset + treasureLimit < treasures.Count
                ? JsonValue.Create(treasureOffset + treasureLimit) : null;
        }
        return route;
    }

    sealed record PassingCrystal(int X, int Y, int StandX, int StandY, int Cost, int Slot);

    static PassingCrystal FindPassingCrystal(Player player, string owner, HashSet<(int, int)> attempted, bool arrived,
        ref bool reportedBlocked, bool idle = false, (int x, int y)? destination = null)
    {
        if (player.dead || player.suffocating || Manual.On || ContactEscapeActive || player.wet
            || player.velocity.Y != 0
            || Main.netMode != NetmodeID.SinglePlayer || !idle && ControlSession.Tool != "nav_to"
            || !ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true)) return null;
        int goal = Plan.PassingHealthTarget(owner, AgentTaskEvidence.Measure);
        if (player.statLifeMax >= 400 || goal == 0 && !Plan.Incomplete) return null;
        bool inReachOnly = arrived || goal <= player.statLifeMax;
        int slot = Enumerable.Range(0, 50).Where(i => !player.inventory[i].IsAir && player.inventory[i].pick > 0)
            .OrderByDescending(i => player.inventory[i].pick).FirstOrDefault(-1);
        if (slot < 0) return null;

        var origin = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
        const int radius = 12;
        var targets = new List<(int X, int Y)>();
        for (int x = Math.Max(4, origin.Item1 - radius); x <= Math.Min(Main.maxTilesX - 5, origin.Item1 + radius); x++)
        for (int y = Math.Max(4, origin.Item2 - radius); y <= Math.Min(Main.maxTilesY - 5, origin.Item2 + radius); y++)
        {
            var tile = Main.tile[x, y];
            if (tile.HasUnactuatedTile && tile.TileType == TileID.Heart && tile.TileFrameX % 36 == 0 && tile.TileFrameY % 36 == 0
                && !attempted.Contains((x, y)) && !Control.ForbiddenAt(ControlBehavior.Mining, x, y)) targets.Add((x, y));
        }
        if (targets.Count == 0) return null;
        var crystal = new Item(); crystal.SetDefaults(ItemID.LifeCrystal);
        if (!player.ItemSpace(crystal).CanTakeItem) return null;

        long started = Stopwatch.GetTimestamp();
        var currentPosition = player.position;
        bool CanMineFrom((int x, int y) stand, (int X, int Y) target)
        {
            if (stand != origin)
                player.position = new(stand.x * 16 + 8 - player.width / 2f,
                    (stand.y + 1) * 16 - player.height);
            try
            {
                return Reach.CanMine(player, target.X, target.Y, player.inventory[slot])
                    && CrystalSight(player.Center, target.X, target.Y);
            }
            finally { player.position = currentPosition; }
        }
        if (destination is { } finish && finish != origin)
        {
            targets.RemoveAll(target => CanMineFrom(finish, target) && !CanMineFrom(origin, target));
            if (targets.Count == 0) return null;
        }
        var stands = inReachOnly ? new Dictionary<(int x, int y), (int junction, int cost)> { [origin] = (0, 0) }
            : MazeWand.OpenResourceApproaches(new[] { origin }, budget: MazeWand.FlatTripH(radius));
        stands.TryAdd(origin, (0, 0));
        var choice = (from target in targets
                      from stand in stands
                      where CanMineFrom(stand.Key, target)
                      orderby stand.Value.cost, Math.Abs(target.X - stand.Key.x) + Math.Abs(target.Y - stand.Key.y)
                      select new PassingCrystal(target.X, target.Y, stand.Key.x, stand.Key.y, stand.Value.cost, slot)).FirstOrDefault();
        if (choice == null && !reportedBlocked)
        {
            reportedBlocked = true;
            DiagLog.Write($"[passing-crystal] decision=continue reason=no_short_open_stand candidates={targets.Count} search_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
        }
        else if (choice != null)
            DiagLog.Write($"[passing-crystal] decision=collect target=({choice.X},{choice.Y}) stand=({choice.StandX},{choice.StandY}) path_cost={choice.Cost} search_ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}");
        return choice;
    }

    internal static Item MiningTool(Player player)
    {
        Item pick = null;
        for (int i = 0; i < 50; i++)
        {
            var item = player.inventory[i];
            if (!item.IsAir && item.pick > (pick?.pick ?? 0)) pick = item;
        }
        return pick;
    }

    internal static bool CanCollect(Player player, int x, int y, Item pick) =>
        pick != null && Reach.CanMine(player, x, y, pick) && CrystalSight(player.Center, x, y);

    internal static bool CrystalSight(Microsoft.Xna.Framework.Vector2 from, int x, int y) => Collision.CanHitLine(from, 1, 1,
        new Microsoft.Xna.Framework.Vector2(x * 16 + 8, y * 16 + 8), 1, 1);

    static async Task CollectPassingCrystal(PassingCrystal crystal, CancellationToken token, Func<Task> pause = null)
    {
        int x = crystal.X, y = crystal.Y;
        bool InReach()
        {
            var player = Main.LocalPlayer;
            return !player.dead && !player.suffocating && Main.tile[x, y].HasUnactuatedTile && Main.tile[x, y].TileType == TileID.Heart
                && !Control.ForbiddenAt(ControlBehavior.Mining, x, y) && player.inventory[crystal.Slot].pick > 0
                && Reach.CanMine(player, x, y, player.inventory[crystal.Slot]) && CrystalSight(player.Center, x, y);
        }
        Action<bool> finish = null;
        bool collected = false;
        if (!await NativeAgent.OnMain(() => ExplorationOpportunities.TryClaimTile(x, y, TileID.Heart, out finish), token)) return;
        Action restore = null;
        try
        {
            if (pause != null) await pause();
            restore = await NativeAgent.OnMain(ControlSession.SuspendPrimary, token);
            if (!await NativeAgent.OnMain(InReach, token))
            {
                var approach = await NavigateTreasure(new JsonObject { ["x"] = crystal.StandX, ["y"] = crystal.StandY,
                    ["mode"] = "stand", ["avoid_pressure_plates"] = true }, token, () => InReach()
                        ? new JsonObject { ["outcome"] = "crystal_in_reach" } : null, local: true);
                if (!await NativeAgent.OnMain(InReach, token))
                {
                    DiagLog.Write($"[passing-crystal] target=({x},{y}) stand=({crystal.StandX},{crystal.StandY}) outcome=approach_failed "
                        + $"error={approach["error"]} reason={approach["reason"] ?? approach["outcome"]} arrival={approach["arrival"]}");
                    return;
                }
            }
            var before = await NativeAgent.OnMain(() => (Health: Main.LocalPlayer.statLifeMax,
                Count: Main.LocalPlayer.inventory.Where(item => item.type == ItemID.LifeCrystal).Sum(item => item.stack)), token);
            var targets = new[] { new GatherTarget(ItemID.LifeCrystal, before.Count + 1, new[] { "Heart" }, Array.Empty<int>()) };
            var area = new GatherArea(x, y, 2, 2);
            var gathered = await Gather.Run(targets, 0, new GameGather(targets, area), token, area);
            if (Text(gathered, "outcome") != "enough")
            {
                DiagLog.Write($"[passing-crystal] target=({x},{y}) outcome={gathered["outcome"]}");
                return;
            }
            collected = true;
            var use = await NativeAgent.OnMain(() =>
            {
                var player = Main.LocalPlayer;
                int slot = Array.FindIndex(player.inventory, item => item.type == ItemID.LifeCrystal && !item.IsAir);
                return slot < 0 || player.dead || player.statLifeMax >= 400 || Plan.ReservesItem(ItemID.LifeCrystal)
                    ? null : new JsonObject { ["target_wx"] = (int)(player.Center.X / 16), ["target_wy"] = (int)(player.Center.Y / 16),
                        ["slot"] = slot, ["duration_ticks"] = 30 };
            }, token);
            if (use != null && !Rejected(await Call("/item_use", use, token)))
                await Wait("/item_use_status", "active", "/item_use_stop", 2, token);
            int health = await NativeAgent.OnMain(() => Main.LocalPlayer.statLifeMax, token);
            DiagLog.Write($"[passing-crystal] target=({x},{y}) outcome={(health > before.Health ? "used" : "collected")} health_before={before.Health} health_after={health}");
        }
        finally { await NativeAgent.OnMain(() => { finish?.Invoke(collected); restore?.Invoke(); return true; }, default); }
    }

    static async Task<JsonObject> NavigateOpenDescent(JsonObject args, CancellationToken token)
    {
        var request = args.DeepClone().AsObject();
        request["mode"] = "stand";
        async Task<JsonObject> Approach()
        {
            string rule = await NativeAgent.OnMain(() => Control.DenyRouteEdits(new[] { ControlBehavior.Mining, ControlBehavior.Placement },
                "Follow breathable open terrain", (0, 0, Main.maxTilesX, Main.maxTilesY),
                pressurePlateHandoff: Bool(request, "avoid_pressure_plates")), token);
            try { return await Navigate(request, token, openTreasureRoute: true, dryField: true); }
            finally { await NativeAgent.OnMain(() => { if (Control.Contains(rule)) Control.Release(rule); return true; }, default); }
        }
        return await DisarmRoutePlateAndResume(request, Approach, token);
    }

    internal static async Task<JsonObject> NavigateTreasure(JsonObject args, CancellationToken token, Func<JsonObject> interruption = null,
        bool local = false, int seconds = 0, bool excavation = false, bool dryField = false,
        Dictionary<(int, int), int> surveyField = null)
    {
        var restrictions = local ? new[] { ControlBehavior.Mining, ControlBehavior.Placement } : new[] { ControlBehavior.Mining };
        async Task<JsonObject> Approach()
        {
            if (excavation) return await Navigate(args, token, seconds: seconds, interruption: interruption,
                dryField: dryField, surveyField: surveyField);
            string rule = await NativeAgent.OnMain(() => Control.DenyRouteEdits(restrictions,
                "Use open terrain to approach treasure", (0, 0, Main.maxTilesX, Main.maxTilesY),
                pressurePlateHandoff: !local && Bool(args, "avoid_pressure_plates")), token);
            try { return await Navigate(args, token, seconds: local ? 3 : seconds, interruption: interruption, openTreasureRoute: true); }
            finally { await NativeAgent.OnMain(() => { if (Control.Contains(rule)) Control.Release(rule); return true; }, default); }
        }
        return local ? await Approach() : await DisarmRoutePlateAndResume(args, Approach, token);
    }

    static async Task<JsonObject> DisarmRoutePlateAndResume(JsonObject args, Func<Task<JsonObject>> approach, CancellationToken token)
    {
        var arrival = await approach();
        if (!Bool(args, "avoid_pressure_plates") || Text(arrival, "error") != "navigation_near_trap"
            || arrival["trap_tiles"] is not JsonArray traps) return arrival;

        JsonObject started;
        float previousBottom = float.NegativeInfinity;
        while (true)
        {
            var attempt = await NativeAgent.OnNextUpdate(() =>
            {
                var player = Main.LocalPlayer;
                if (player.dead || player.suffocating) return (Start: (JsonObject)null, Descending: false);
                var hazards = new NavigationHazards(null);
                hazards.Observe(player);
                bool descending = false;
                float bottom = player.Bottom.Y;
                foreach (var evidence in traps.OfType<JsonObject>())
                {
                    if (Int(evidence, "type") != TileID.PressurePlates) continue;
                    var trap = new NavigationHazards.Trap(Int(evidence, "x"), Int(evidence, "y"),
                        TileID.PressurePlates, Int(evidence, "frame_x"), Int(evidence, "frame_y"));
                    if (hazards.TryDisarm(player, out _, out int slot, required: trap))
                    {
                        DiagLog.Write($"[treasure-route] disarm tile=({trap.X},{trap.Y}) position={player.position} velocity={player.velocity}");
                        return (Start: CallOnMain("/item_use", new JsonObject { ["target_wx"] = trap.X, ["target_wy"] = trap.Y,
                            ["slot"] = slot, ["strict"] = true }, token), Descending: false);
                    }
                    descending |= player.velocity.Y > 0 && bottom > previousBottom && bottom < trap.Y * 16
                        && player.inventory.Take(10).Any(pick => !pick.IsAir && pick.pick > 0
                            && Reach.CanMine(player, trap.X, (int)(player.Center.Y / 16), pick)
                            && !Reach.CanMine(player, trap.X, trap.Y, pick));
                }
                previousBottom = bottom;
                return (Start: (JsonObject)null, Descending: descending);
            }, token);
            started = attempt.Start;
            if (!attempt.Descending) break;
        }
        if (started == null || Rejected(started)) return arrival;
        var disarmed = await Wait("/item_use_status", "active", "/item_use_stop", 2, token);
        if (Text(disarmed, "outcome") != "removed") return arrival;
        var resumed = await approach();
        resumed["verified_pressure_plate_removal"] = disarmed;
        return resumed;
    }

    internal static bool CanJoinTeammate(Player bot) => HostedBot.CanJoinHuman(bot, trailPlayer);
    internal static bool JoinTeammate() => !NativeAgent.WalkingOnly && HostedBot.JoinHuman(trailPlayer);

    internal static (int X, int Y)? FollowTarget()
    {
        if (Main.netMode == NetmodeID.MultiplayerClient && !CanFollowTeammate) return null;
        if (trailPlayer is not { active: true, dead: false } leader || leader == Main.LocalPlayer) return null;
        int x = (int)((leader.position.X + leader.width * .5f) / 16f);
        int y = (int)((leader.Bottom.Y - 1f) / 16f);
        return WorldGen.InWorld(x, y) ? (x, y) : null;
    }

    const int FollowLookaheadTiles = 24;
    internal static bool Guiding { get => BotState.Guiding; set => BotState.Guiding = value; }

    internal static (int X, int Y)? FollowRouteTarget(Player bot)
    {
        bool shortRoute = BotState.Follow is { } follow && (follow.Progress.ShortRoute || follow.RetryShort);
        int lookahead = (shortRoute ? 8 : FollowLookaheadTiles) * 16;
        var live = FollowTarget();
        if (live == null) return null;
        var feet = bot.Bottom;
        var leader = trailPlayer.Bottom;
        float gap = (leader - feet).LengthSquared();
        if (gap <= lookahead * lookahead) return live;

        Microsoft.Xna.Framework.Vector2? ahead = null;
        foreach (var point in teammateTrail)
        {
            var next = new Microsoft.Xna.Framework.Vector2(point.X + trailPlayer.width * .5f, point.Y + trailPlayer.height);
            if ((next - feet).LengthSquared() <= lookahead * lookahead) ahead = next;
        }
        if (ahead is not { } target || (leader - target).LengthSquared() >= gap
            || (target - feet).LengthSquared() < (shortRoute ? 5 * 16 * 5 * 16 : 8 * 16 * 8 * 16)) return live;
        var position = target - new Microsoft.Xna.Framework.Vector2(bot.width * .5f, bot.height);
        if (!VanillaContactRegion.SafeBody(position, bot.width, bot.height)) return live;
        return ((int)(target.X / 16f), (int)((target.Y - 1f) / 16f));
    }

    static bool AtTeammate(Player player)
    {
        if (FollowTarget() == null || !NativeAgent.WithinReach(player, trailPlayer)) return false;
        var (_, x, y, _, _) = leaderPick;
        if (MiningPartner(player, x, y) == null || player.Hitbox.Intersects(trailPlayer.Hitbox)) return true;
        int slot = BestMiningSlot(x, y);
        return slot < 0 || Reach.CanMine(player, x, y, player.inventory[slot]);
    }

    internal static float? FollowStopX => trailPlayer is { controlLeft: false, controlRight: false } leader
        ? leader.Center.X + (BrakeSample(leader.velocity.X)?.Dx ?? 0) : null;

    internal static bool TryFollowStride(Player player, out VanillaKeys keys, out Microsoft.Xna.Framework.Vector2 destination, bool reachedWaypoint = false)
    {
        keys = VanillaKeys.None;
        destination = new Microsoft.Xna.Framework.Vector2(player.position.X, player.position.Y);
        if (!FollowingHuman || ExplorationOpportunities.TakingDetour || trailPlayer is not { active: true, dead: false } leader || player == leader
            || FollowTarget() == null) return false;
        bool nearby = AtTeammate(player);
        if (!nearby && !reachedWaypoint) return false;
        if (!nearby) destination.Y = leader.Bottom.Y - player.height;
        float dx = leader.Center.X - player.Center.X;
        int input = (leader.controlRight ? 1 : 0) - (leader.controlLeft ? 1 : 0);
        if (input != 0 && (input * dx <= 0 || input * leader.velocity.X <= 0)) return false;
        if (nearby && input == 0)
        {
            if (!reachedWaypoint || player.velocity.X * dx <= 0 || leader.velocity.Y != 0) return false;
            dx += BrakeSample(leader.velocity.X)?.Dx ?? 0;
            if (player.velocity.X * dx <= 0) return false;
        }
        destination.X += dx;
        bool walk = VanillaContactRegion.TryWalk(player, destination, out keys)
            && Control.BoundsAllowed(ControlBehavior.Navigation, Math.Min(player.position.X, destination.X) / 16,
                player.position.Y / 16, (Math.Abs(dx) + player.width) / 16, player.height / 16f);
        if (nearby && input == 0 && walk && BotState.Follow is { Active: true, Closing: false } leg)
        {
            leg.Closing = true;
            DiagLog.Write($"[follow-coast] gap={leader.Center.X - player.Center.X:F1} projected={dx:F1} vx={player.velocity.X:F2}");
        }
        return walk;
    }

    sealed class FollowMeasurements
    {
        public readonly FollowProgress Progress = new();
        public readonly JsonArray Recent = new();
        public bool Active, Cart, Closing, RefreshRequested, RetryShort;
        public int Boosts, Life;
        public int Opposing, Diverging;
        public float PeakGap;
        public ulong LastSample;
        public ulong Tick;
        public Microsoft.Xna.Framework.Vector2 Start, LeaderStart;
        public Player Leader;
    }

    internal sealed class FollowProgress
    {
        ulong? since;
        Microsoft.Xna.Framework.Vector2 origin;
        internal bool ShortRoute { get; private set; }
        internal bool NeedsHelp { get; private set; }

        internal bool Sample(ulong tick, Microsoft.Xna.Framework.Vector2 position, float gapPixels)
        {
            if (gapPixels < 12 * 16 || since == null || (position - origin).LengthSquared() >= 32 * 32)
            {
                origin = position;
                since = gapPixels < 12 * 16 ? null : tick;
                ShortRoute = NeedsHelp = false;
                return false;
            }
            NeedsHelp = tick - since.Value >= 90 && gapPixels >= FollowLookaheadTiles * 16;
            if (ShortRoute || tick - since.Value < 60) return false;
            ShortRoute = true;
            return true;
        }
    }

    internal static bool FollowNeedsHelp => BotState.Follow is { Active: true, Progress.NeedsHelp: true };

    internal static void ObserveFollowArrival(Player player)
    {
        if (BotState.Follow is not { Active: true } leg) return;
        if (player.dead || trailPlayer != leg.Leader || FollowTarget() == null)
        {
            leg.Active = false;
            return;
        }
        leg.Cart |= player.mount.Active && player.mount.Cart;
        if (leg.LastSample != Main.GameUpdateCount)
        {
            leg.LastSample = Main.GameUpdateCount;
            var delta = leg.Leader.Center - player.Center;
            bool busy = RecedingNav.HazardRecoveryActive || ExplorationOpportunities.TakingDetour || FightCoordinator.OwnsUseInput;
            if (leg.Progress.Sample(Main.GameUpdateCount, player.Center, busy ? 0 : delta.Length()))
            {
                leg.RefreshRequested = true;
                DiagLog.Write($"[follow-refresh] tick={Main.GameUpdateCount} gap={delta.Length()/16:F1} stalled=60");
            }
            leg.PeakGap = Math.Max(leg.PeakGap, delta.Length());
            if (leg.Leader.velocity.X * player.velocity.X < 0)
            {
                if (leg.Opposing++ == 0)
                    DiagLog.Write($"[follow-opposed] dx={delta.X:F1} dy={delta.Y:F1} bot={player.velocity} leader={leg.Leader.velocity}");
                if (delta.X * player.velocity.X < 0) leg.Diverging++;
            }
        }
        if (player.velocity != Microsoft.Xna.Framework.Vector2.Zero || !AtTeammate(player)
            || leg.Leader.velocity != Microsoft.Xna.Framework.Vector2.Zero || Main.GameUpdateCount == leg.Tick) return;
        leg.Active = false;
        var gap = leg.LeaderStart - leg.Start;
        var leaderMove = leg.Leader.Center - leg.LeaderStart;
        var result = new JsonObject {
            ["start_dx"] = gap.X, ["start_dy"] = gap.Y,
            ["leader_dx"] = leaderMove.X, ["leader_dy"] = leaderMove.Y,
            ["end_dx"] = leg.Leader.Center.X - player.Center.X, ["end_dy"] = leg.Leader.Center.Y - player.Center.Y,
            ["stop_ticks"] = Main.GameUpdateCount - leg.Tick, ["hp_delta"] = player.statLife - leg.Life,
            ["opposing_ticks"] = leg.Opposing, ["diverging_ticks"] = leg.Diverging, ["peak_gap_px"] = leg.PeakGap,
            ["boosts"] = leg.Boosts, ["rode_cart"] = leg.Cart
        };
        leg.Recent.Add(result);
        if (leg.Recent.Count > 4) leg.Recent.RemoveAt(0);
        DiagLog.Write("[follow_arrival] " + result.ToJsonString());
    }

    static async Task<JsonObject> FollowTeammate(CancellationToken token)
    {
        var state = BotState;
        state.Guiding = false;
        var measurements = new FollowMeasurements();
        state.Follow = measurements;
        try { return await FollowTeammate(measurements, token); }
        finally { Interlocked.CompareExchange(ref state.Follow, null, measurements); }
    }

    internal static bool FollowLaunchChanged(JsonObject expected, Player player, Player leader, int revision)
    {
        if (leader is not { active: true, dead: false } || leader.whoAmI != Int(expected, "id")
            || revision != Int(expected, "trace_revision")) return true;
        int input = (leader.controlRight ? 1 : 0) - (leader.controlLeft ? 1 : 0);
        return input != Int(expected, "input_x")
            || (leader.Center.X - player.Center.X) * expected["dx"].Deserialize<double>() <= 0;
    }

    internal static bool PursuitPassedStop(JsonObject expected, Player player, Player leader, int revision)
    {
        if (leader is not { active: true, dead: false } || leader.whoAmI != Int(expected, "id")
            || revision != Int(expected, "trace_revision") || leader.velocity.Y != 0 || player.runSlowdown <= 0) return false;
        int direction = Math.Sign(expected["dx"].Deserialize<double>());
        int input = (leader.controlRight ? 1 : 0) - (leader.controlLeft ? 1 : 0);
        float speed = direction * player.velocity.X;
        if (speed <= 0 || input == direction) return false;
        float remaining = direction * (leader.Center.X - player.Center.X + (BrakeSample(leader.velocity.X)?.Dx ?? 0));
        if (input == 0 && Int(expected, "input_x") == 0 && leader.velocity.X == 0
            && expected["x"]?.Deserialize<float>() == leader.position.X && remaining > 0)
            return Reach.CanInteract(player, (int)(leader.Center.X / 16), (int)(leader.Bottom.Y / 16) - 1);
        return remaining <= speed * speed / (2 * player.runSlowdown);
    }

    internal static bool CrossingOver(Player player, Player leader)
    {
        float dx = leader.Center.X - player.Center.X;
        int input = (leader.controlRight ? 1 : 0) - (leader.controlLeft ? 1 : 0);
        return input * dx < 0 && input * leader.velocity.X > 0 && leader.velocity.Y != 0
            && (leader.Center.Y - player.Center.Y) * leader.gravDir < 0;
    }

    internal static void RefreshFollow()
    {
        if (BotState.Follow is { } leg) leg.RefreshRequested = true;
    }

    internal static bool SeparatesFromLeader(Player bot, int x, int y)
    {
        if (FollowTarget() is not { } leader) return false;
        double dx = (double)x - leader.X, dy = (double)y - leader.Y;
        double distance = dx * dx + dy * dy;
        return distance > FollowLookaheadTiles * FollowLookaheadTiles
            && distance >= (bot.Bottom - trailPlayer.Bottom).LengthSquared() / (16 * 16);
    }

    internal static bool ContinueFollow(JsonObject result, ref bool retried)
    {
        if (Bool(result, "done") || Text(result, "error") is "teammate_trail_unavailable" or "teammate_moved")
        {
            retried = false;
            return true;
        }
        if (retried || Text(result, "outcome") == "unsafe") return false;
        if (Text(result, "error") != "navigation_goal_isolated"
            && (Text(result, "error") != "navigation_incomplete" || (Text(result, "status") != "stopped_short"
                && Text(result, "outcome") is not ("no_route" or "navigation_no_progress" or "no_progress"))))
            return false;
        retried = true;
        return true;
    }

    static async Task<JsonObject> FollowTeammate(FollowMeasurements leg, CancellationToken token)
    {
        int? nearbyRevision = null;
        bool crossing = false;
        bool retried = false;
        while (true)
        {
            var (dead, waypoint, opportunity, pick) = await NativeAgent.OnMain(() =>
            {
                leg.RefreshRequested = false;
                leg.RetryShort = retried;
                var target = FollowTarget();
                var player = Main.LocalPlayer;
                bool nearby = AtTeammate(player);
                bool passing = !nearby && nearbyRevision == trailRevision && target is { } live
                    && Reach.CanInteract(player, live.X, (int)(player.Center.Y / 16))
                    && CrossingOver(player, trailPlayer);
                if (passing && !crossing)
                    DiagLog.Write($"[follow-crossing] offset={trailPlayer.Center - player.Center} velocity={trailPlayer.velocity}");
                crossing = passing;
                nearbyRevision = nearby || passing ? trailRevision : null;
                var waypoint = !passing && (!nearby || TryFollowStride(player, out _, out _)) ? FollowRouteTarget(player) : null;
                if (!player.dead && !leg.Active && (waypoint != null || passing))
                {
                    leg.Active = true;
                    leg.Closing = false;
                    leg.Tick = Main.GameUpdateCount;
                    leg.Start = player.Center;
                    leg.Leader = trailPlayer;
                    leg.LeaderStart = trailPlayer.Center;
                    leg.Life = player.statLife;
                    leg.Boosts = 0;
                    leg.Opposing = leg.Diverging = 0;
                    leg.PeakGap = 0;
                    leg.Cart = false;
                }
                var (_, x, y, _, _) = leaderPick;
                int slot = nearby && MiningPartner(player, x, y) != null && !player.dead
                    && !FightCoordinator.OwnsUseInput && Control.CheckAt(ControlBehavior.Mining, x, y) == null
                    ? BestMiningSlot(x, y) : -1;
                bool assist = slot >= 0 && player.inventory[slot].pick > 0 && Reach.CanMine(player, x, y, player.inventory[slot]);
                return (player.dead, waypoint, waypoint == null && nearby
                    && player.velocity == Microsoft.Xna.Framework.Vector2.Zero && ExplorationOpportunities.HasPendingAction,
                    assist ? (x, y, slot) : ((int x, int y, int slot)?)null);
            }, token);
            if (dead) return new JsonObject { ["done"] = false, ["outcome"] = "interrupted_by_death" };
            if (pick is { } hit)
            {
                JsonObject Changed() => MiningPartner(Main.LocalPlayer, hit.x, hit.y) == null || FightCoordinator.OwnsUseInput
                    ? new JsonObject { ["outcome"] = "teammate_target_changed" } : null;
                await CollectTarget(hit.x, hit.y, token, nonSolidOnly: false, requestedSlot: hit.slot, completion: Changed,
                    localOnly: true);
            }
            else if (waypoint is { } goal)
            {
                var result = await Navigate(new JsonObject { ["x"] = goal.X, ["y"] = goal.Y,
                    ["follow_teammate"] = true }, token, interruption: () => leg.RefreshRequested
                        ? new JsonObject { ["error"] = "teammate_moved", ["reason"] = "follow_refresh_requested" } : null);
                token.ThrowIfCancellationRequested();
                bool resume = ContinueFollow(result, ref retried);
                if (!Bool(result, "done"))
                    DiagLog.Write($"[follow-leg] goal={goal} resume={resume} error={Text(result, "error")} reason={Text(result, "reason")} arrival={result["arrival"]}");
                if (!resume) return result;
            }
            else if (opportunity)
                await ReactAtBoundary(token, context: new JsonObject { ["tool"] = "idle" },
                    stillRelevant: () => AtTeammate(Main.LocalPlayer)
                        && !TryFollowStride(Main.LocalPlayer, out _, out _));
            await NativeAgent.NextUpdate(token, worldFrame: true);
        }
    }

    internal static bool NeedsDesertPermission(int x, int y) =>
        !Main.hardMode && y >= Main.worldSurface && TerrainInspection.UndergroundDesertWall(x, y);

    internal static async Task<JsonObject> Navigate(JsonObject args, CancellationToken token, int seconds = 0,
        Func<JsonObject> interruption = null, bool openTreasureRoute = false, bool useTaskArrival = false, bool dryField = false,
        Dictionary<(int, int), int> surveyField = null)
    {
        string owner = ActionTasks.NodeContext.Value;
        bool followTeammate = Bool(args, "follow_teammate");
        bool travel = useTaskArrival && !followTeammate && Text(args, "mode") is "" or "travel"
            && !Bool(args, "exact") && !Bool(args, "stand") && !Bool(args, "reach");
        Player guidePartner = null;
        JsonObject Regroup(int x, int y) => travel && !Guiding && Plan.RequireJointArrival && SeparatesFromLeader(Main.LocalPlayer, x, y)
            ? new JsonObject { ["error"] = "regroup_required", ["x"] = x, ["y"] = y,
                ["recovery"] = "Keep the destination as a shared goal. Use follow_teammate with mode follow and let the player lead." }
            : null;
        if (AgentScript.CurrentReactions.Value?.OnRouteOnly == true)
            return new JsonObject { ["outcome"] = "detour_yielded" };
        if (followTeammate && (Text(args, "mode") is not ("" or "travel") || Bool(args, "exact") || Bool(args, "stand")))
            return new JsonObject { ["error"] = "follow_requires_travel" };
        var region = await NativeAgent.OnMain(() =>
        {
            int x = Int(args, "x"), y = Int(args, "y");
            if (followTeammate && FollowTarget() == null) return new JsonObject { ["error"] = "teammate_trail_unavailable" };
            if (travel && Guiding)
            {
                guidePartner = trailPlayer ?? BoundLeader;
                if (guidePartner == null || guidePartner == Main.LocalPlayer)
                    return new JsonObject { ["error"] = "teammate_trail_unavailable" };
            }
            var denied = Control.CheckAt(ControlBehavior.Navigation, x, y);
            if (denied != null) return denied;
            if (!Bool(args, "allow_underground_desert") && NeedsDesertPermission(x, y))
                return new JsonObject { ["error"] = "early_underground_desert_destination", ["x"] = x, ["y"] = y,
                    ["recovery"] = "Choose a target through an observed forest, snow, or jungle descent, or allow the underground desert if required by the task." };
            var player = Main.LocalPlayer;
            if (!Bool(args, "allow_dense_falling_terrain") && Text(args, "mode") != "stand"
                && Math.Max(Math.Abs((long)x - ActExecutor.OriginCx(player)), Math.Abs((long)y - ActExecutor.OriginCy(player))) > 8
                && TerrainInspection.DestinationSandRisk(x, y, followTeammate) is { } risk && Bool(risk, "dense_falling_terrain"))
                return new JsonObject { ["error"] = "dense_falling_terrain_destination", ["x"] = x, ["y"] = y,
                    ["destination_risk"] = risk,
                    ["recovery"] = "Compare equivalent sources outside the falling terrain. If this destination is necessary, inspect its approach and set allow_dense_falling_terrain for the selected leg." };
            return Regroup(x, y);
        }, token);
        if (region != null) return region;
        if (!openTreasureRoute && Text(args, "mode") == "use" && await NativeAgent.OnMain(() =>
        {
            int x = Int(args, "x"), y = Int(args, "y");
            return WorldGen.InWorld(x, y) && Main.tile[x, y].HasUnactuatedTile
                && Main.tile[x, y].TileType == TileID.Heart;
        }, token))
            return await NavigateTreasure(args, token, interruption, seconds: seconds);
        JsonObject escapeBefore = null;
        bool avoidPlates = Bool(args, "avoid_pressure_plates");
        var acceptedTraps = avoidPlates ? null : args["accepted_traps"]?.AsArray();
        var (motionSince, startDeaths) = await NativeAgent.OnMain(() =>
        {
            escapeBefore = LastContactEscape;
            return (Main.GameUpdateCount, Main.LocalPlayer.numberOfDeathsPVE);
        }, token);
        bool DiedSinceRouteStart() => Main.LocalPlayer.dead || Main.LocalPlayer.numberOfDeathsPVE != startDeaths;
        JsonObject InterruptedByDeath() => new() { ["error"] = "navigation_interrupted_by_death", ["outcome"] = "interrupted_by_death" };
        var request = await NativeAgent.OnMain(() =>
        {
            int x = Int(args, "x"), y = Int(args, "y");
            bool reach = Bool(args, "reach"), exact = Bool(args, "exact"), stand = Bool(args, "stand");
            string mode = Text(args, "mode");
            int? toolReachBoost = null;
            if (mode.Length > 0)
            {
                if (mode is not ("travel" or "mine" or "interact" or "stand" or "use"))
                    throw new ArgumentException("mode must be travel, mine, interact, stand, or use");
                reach = mode is "travel" or "interact" or "use"; exact = mode == "mine"; stand = mode == "stand";
                if (mode == "use")
                {
                    int slot = Int(args, "tool_slot", -1);
                    var item = slot is >= 0 and < 50 ? Main.LocalPlayer.inventory[slot] : null;
                    if (item == null || item.IsAir || item.pick <= 0 && item.axe <= 0 && item.hammer <= 0)
                        return new JsonObject { ["error"] = "nav_use_needs_collect_tool_slot" };
                    toolReachBoost = item.tileBoost;
                }
            }
            else if (!exact && !stand) reach = true;
            int? radius = useTaskArrival && !followTeammate && (mode == "travel" || mode.Length == 0 && !exact && !stand && !Bool(args, "reach"))
                ? Plan.NavigationArrivalRadius(owner, x, y) : null;
            if (exact && WorldGen.InWorld(x, y))
            {
                var tile = Main.tile[x, y];
                if (tile.HasTile && (!tile.HasUnactuatedTile || !Main.tileSolid[tile.TileType] || Main.tileSolidTop[tile.TileType]))
                    reach = true;
            }
            return new JsonObject { ["gx"] = x, ["gy"] = y, ["exact"] = exact && !reach, ["reach"] = reach,
                ["stand"] = stand, ["avoid_pressure_plates"] = avoidPlates, ["tool_reach_boost"] = toolReachBoost,
                ["arrival_radius"] = radius };
        }, token);
        if (Rejected(request)) return request;
        int gx = Int(request, "gx"), gy = Int(request, "gy");
        int? boost = request["tool_reach_boost"]?.GetValue<int>();
        int? arrivalRadius = request["arrival_radius"]?.GetValue<int>();
        bool CanReach(Player player) => (!arrivalRadius.HasValue
                || AgentTaskEvidence.PositionMatches(player, gx, gy, arrivalRadius.Value))
            && (boost is int range ? Reach.CanMine(player, gx, gy, range) : Reach.CanInteract(player, gx, gy));
        Task<JsonObject> StartRoute(CancellationToken ct) => NativeAgent.OnMain(() =>
        {
            if (DiedSinceRouteStart()) return InterruptedByDeath();
            if (followTeammate && !RefreshFollowTarget(starting: true))
                return new JsonObject { ["error"] = "teammate_trail_unavailable" };
            if (followTeammate || boost.HasValue || arrivalRadius.HasValue || dryField)
            {
                if (!ControlAllows(ControlBehavior.Navigation, ControlChannels.All, delegated: true))
                    return new JsonObject { ["error"] = "agent_navigation_forbidden" };
                if (followTeammate)
                    arrivalRadius = Reach.CanInteract(Main.LocalPlayer, gx, gy) && !AtTeammate(Main.LocalPlayer) ? 2 : null;
                RecedingNav.Start(gx, gy, dryField ? RecedingNav.Mode.Stand : RecedingNav.Mode.Reach,
                    avoidPlates, boost, arrivalRadius, dryField: dryField, surveyField: surveyField);
                RecedingNav.TrackHazards(acceptedTraps);
                if (followTeammate && RecedingNav.Active)
                    RecedingNav.TrackLeader(() => { if (!ct.IsCancellationRequested) RefreshFollowTarget(starting: false); });
                return new JsonObject { ["ok"] = true };
            }
            var started = CallOnMain("/nav_recede", request, ct);
            if (!Rejected(started)) RecedingNav.TrackHazards(acceptedTraps);
            return started;
        }, ct);
        bool RefreshFollowTarget(bool starting)
        {
            if (FollowRouteTarget(Main.LocalPlayer) is not { } next) return false;
            var (x, y) = next;
            var player = Main.LocalPlayer;
            if (x == gx && y == gy) return true;
            if (!starting && Math.Max(Math.Abs(x - gx), Math.Abs(y - gy)) < 4
                && (!CanReach(player) || Reach.CanInteract(player, x, y))) return true;
            if (Control.CheckAt(ControlBehavior.Navigation, x, y) != null
                || !Bool(args, "allow_underground_desert") && NeedsDesertPermission(x, y)
                || !Bool(args, "allow_dense_falling_terrain") && Math.Max(Math.Abs(x - ActExecutor.OriginCx(player)), Math.Abs(y - ActExecutor.OriginCy(player))) > 8
                    && TerrainInspection.DestinationSandRisk(x, y, following: true) is { } risk && Bool(risk, "dense_falling_terrain"))
                return false;
            if (!starting && !RecedingNav.RetargetFollow(x, y)) return true;
            if (starting) DiagLog.Write($"[follow-start] previous=({gx},{gy}) leader=({x},{y})");
            request["gx"] = gx = x;
            request["gy"] = gy = y;
            return true;
        }
        var clearances = new JsonArray();
        var clearedSites = new HashSet<string>();
        var displacedArrivals = new HashSet<(int, int)>();
        var clock = Stopwatch.StartNew();
        var crystalAttempts = new HashSet<(int, int)>();
        ulong nextCrystalScan = 0;
        bool reportedBlockedCrystal = false;
        async Task<PassingCrystal> ProbeCrystal(bool arrived)
        {
            if (owner == null || openTreasureRoute || seconds > 0 || interruption != null || boost != null) return null;
            return await NativeAgent.OnMain(() =>
            {
                var player = Main.LocalPlayer;
                if (player.velocity.Y != 0 || !arrived && Main.GameUpdateCount < nextCrystalScan) return null;
                nextCrystalScan = Main.GameUpdateCount + 15;
                var crystal = FindPassingCrystal(player, owner, crystalAttempts, arrived, ref reportedBlockedCrystal,
                    destination: !arrived && Bool(request, "stand") ? (gx, gy) : null);
                if (crystal != null) crystalAttempts.Add((crystal.X, crystal.Y));
                return crystal;
            }, token);
        }
        var firstCrystal = await ProbeCrystal(arrived: false);
        if (firstCrystal != null) await CollectPassingCrystal(firstCrystal, token);
        var progress = new NavigationProgress(requireApproach: true);
        var progressClock = Stopwatch.StartNew();
        var progressFrozenAtStart = NativeAgent.FrozenTime();
        double ProgressSeconds() => (progressClock.Elapsed - (NativeAgent.FrozenTime() - progressFrozenAtStart)).TotalSeconds;
        bool waiting = false;
        const int waitRange = FollowLookaheadTiles * 16, resumeRange = waitRange / 2;
        ulong waitSince = 0;
        (int X, int Y)? regroup = null;
        var guideWait = guidePartner == null ? null : new JsonObject { ["outcome"] = "waiting_for_player" };
        JsonObject CheckGuide()
        {
            if (DiedSinceRouteStart()) return InterruptedByDeath();
            if (!Guiding || !guidePartner.active || trailPlayer != null && trailPlayer != guidePartner)
                return new JsonObject { ["error"] = "guide_ended" };
            var bot = Main.LocalPlayer.Bottom;
            var human = guidePartner.Bottom;
            var goal = new Microsoft.Xna.Framework.Vector2(gx * 16f + 8, gy * 16f + 16);
            float gap = (human - bot).LengthSquared();
            int limit = waiting ? resumeRange : waitRange;
            if (!waiting || guidePartner.dead) waitSince = Main.GameUpdateCount;
            waiting = guidePartner.dead || gap > limit * limit
                && (human - goal).LengthSquared() >= (bot - goal).LengthSquared();
            regroup = waiting && !guidePartner.dead
                && Main.GameUpdateCount - waitSince >= 120 ? FollowRouteTarget(Main.LocalPlayer) : null;
            return waiting ? guideWait : null;
        }
        JsonObject CheckRegroup()
        {
            if (interruption?.Invoke() is { } interrupted) return interrupted;
            if (!Guiding || !guidePartner.active || guidePartner != trailPlayer)
                return new JsonObject { ["error"] = "guide_ended" };
            return guidePartner.dead || (guidePartner.Bottom - Main.LocalPlayer.Bottom).LengthSquared()
                <= resumeRange * resumeRange ? guideWait : null;
        }
        JsonObject result;
        while (true)
        {
            if (guidePartner != null)
            {
                var state = await NativeAgent.OnMain(CheckGuide, token);
                if (state == guideWait)
                {
                    clock.Stop();
                    progress.Pause(ProgressSeconds());
                    DiagLog.Write($"[guide-wait] target=({gx},{gy})");
                    var idle = new JsonObject { ["tool"] = "idle", ["phase"] = "waiting_for_player" };
                    do
                    {
                        await ReactAtBoundary(token, context: idle);
                        state = await NativeAgent.OnNextUpdate(() => interruption?.Invoke() ?? CheckGuide(), token);
                    } while (state == guideWait && regroup == null);
                    if (state == guideWait && regroup is { } waypoint)
                    {
                        DiagLog.Write($"[guide-regroup] waypoint={waypoint} destination=({gx},{gy})");
                        var leg = await Navigate(new JsonObject { ["x"] = waypoint.X, ["y"] = waypoint.Y,
                            ["follow_teammate"] = true, ["avoid_pressure_plates"] = avoidPlates }, token, seconds: 6,
                            interruption: CheckRegroup);
                        if (leg != guideWait && !Bool(leg, "done") && Text(leg, "error") != "teammate_moved")
                            return leg;
                        waitSince = await NativeAgent.OnMain(() => (ulong)Main.GameUpdateCount, token);
                        clock.Start();
                        continue;
                    }
                    clock.Start();
                    if (state == null) DiagLog.Write($"[guide-resume] target=({gx},{gy})");
                }
                if (state != null) return state;
            }
            uint evasionBeforeRoute = await NativeAgent.OnMain(() => FightCoordinator.EvasionRevision, token);
            bool reserve = await NativeAgent.OnMain(() =>
            {
                if (!VanillaNavBridge.Enabled) return false;
                FightCoordinator.NavigationSnapshotPending = true;
                return true;
            }, token);
            JsonObject start;
            try
            {
                while (reserve && !await NativeAgent.OnMain(() =>
                {
                    var player = Main.LocalPlayer;
                    return player.dead || player.itemAnimation == 0 && player.itemTime == 0
                        || player.HeldItem.pick > 0 || player.HeldItem.createTile >= 0;
                }, token)) await Task.Delay(16, token);
                start = await StartRoute(token);
            }
            finally
            {
                if (reserve) await NativeAgent.OnMain(() => { FightCoordinator.NavigationSnapshotPending = false; return true; }, default);
            }
            if (Rejected(start))
            {
                if (clearances.Count > 0) start["verified_clearances"] = clearances;
                return start;
            }
            var reactions = AgentScript.CurrentReactions.Value;
            bool? lastPlanning = null;
            async Task PauseRoute(CancellationToken ct)
            {
                var stopped = await Call("/nav_recede_stop", null, ct);
                if (Rejected(stopped)) throw new InvalidOperationException(stopped.ToJsonString());
                progress.Pause(ProgressSeconds());
            }
            async Task ResumeRoute(CancellationToken ct)
            {
                var restarted = await StartRoute(ct);
                if (Rejected(restarted) && Text(restarted, "outcome") != "interrupted_by_death")
                    throw new InvalidOperationException(restarted.ToJsonString());
            }
            async Task TryPassingCrystal(bool arrived)
            {
                var crystal = await ProbeCrystal(arrived);
                if (crystal == null) return;
                bool paused = false;
                try
                {
                    await CollectPassingCrystal(crystal, token, async () =>
                    {
                        await PauseRoute(token);
                        paused = true;
                    });
                }
                finally
                {
                    if (paused && !arrived && !token.IsCancellationRequested && !await NativeAgent.OnMain(() => Main.LocalPlayer.dead, token))
                        await ResumeRoute(token);
                }
            }
            int remaining = seconds <= 0 ? 0 : Math.Max(1, (int)Math.Ceiling(seconds - clock.Elapsed.TotalSeconds));
            result = await Wait("/nav_recede_done", "nav", "/nav_recede_stop", remaining, token,
            async elapsed =>
            {
                long sampleStarted = Stopwatch.GetTimestamp();
                var frozenAtSample = NativeAgent.FrozenTime();
                if (!await NativeAgent.OnMain(() => RecedingNav.HazardRecoveryActive, token))
                {
                    await ReactAtBoundary(token, PauseRoute, ResumeRoute, new JsonObject { ["tool"] = "nav_to", ["args"] = args.DeepClone() });
                    await TryPassingCrystal(arrived: false);
                }
                if (reactions?.NavigationConditionMet == true)
                    return new JsonObject { ["outcome"] = "condition_met", ["condition_met"] = true };
                return await NativeAgent.OnMain(() =>
            {
                elapsed += (Stopwatch.GetElapsedTime(sampleStarted) - (NativeAgent.FrozenTime() - frozenAtSample)).TotalSeconds;
                var interrupted = interruption?.Invoke() ?? Regroup(gx, gy);
                if (interrupted != null) return interrupted;
                if (reactions?.DetourSafe?.Invoke() == false)
                    return new JsonObject { ["outcome"] = "detour_yielded" };
                var player = Main.LocalPlayer;
                if (followTeammate && !RefreshFollowTarget(starting: false))
                    return new JsonObject { ["error"] = "teammate_trail_unavailable" };
                bool planning = !RecedingNav.FieldReady;
                if (lastPlanning != planning)
                {
                    lastPlanning = planning;
                    DiagLog.Write($"[agent_navigation_phase] phase={(planning ? "building_field" : "executing")} elapsed_seconds={elapsed:0.###}");
                }
                var field = planning ? null : MazeWand.PeekFieldOrNull(gx, gy);
                if (player.suffocating)
                    return new JsonObject { ["error"] = "navigation_suffocating", ["outcome"] = "unsafe",
                        ["hp"] = player.statLife, ["pos"] = new JsonObject { ["x"] = player.position.X, ["y"] = player.position.Y },
                        ["detail"] = "原生人物已窒息；停止路线，先脱困再恢复。" };
                if (RecedingNav.HazardRecoveryActive)
                {
                    progress.Pause(ProgressSeconds());
                    return null;
                }
                if (guidePartner != null && CheckGuide() is { } guideState) return guideState;
                if (!planning && !CanReach(player))
                {
                    var cell = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
                    if (openTreasureRoute && field != null
                        && !field.ContainsKey(cell) && !RecedingNav.ExecutingSegmentInto(field))
                        return new JsonObject { ["error"] = "no_open_treasure_route", ["outcome"] = "no_progress",
                            ["reason"] = "no_open_route_from_current_cell",
                            ["current_cell"] = new JsonObject { ["x"] = cell.Item1, ["y"] = cell.Item2 },
                            ["target"] = new JsonObject { ["x"] = gx, ["y"] = gy } };
                    if (field?.Count == 1 && field.ContainsKey((gx, gy)))
                        return new JsonObject { ["error"] = "navigation_goal_isolated", ["outcome"] = "no_route",
                            ["reason"] = "goal_has_no_traversable_neighbor", ["field_cells"] = field.Count,
                            ["target"] = new JsonObject { ["x"] = gx, ["y"] = gy }, ["elapsed_seconds"] = elapsed };
                }
                int px = (int)player.Center.X / 16, py = (int)player.Center.Y / 16;
                var terrain = new Dictionary<int, long>();
                for (int x = px - 4; x <= px + 4; x++)
                for (int y = py - 4; y <= py + 4; y++)
                    if (WorldGen.InWorld(x, y))
                    {
                        var tile = Main.tile[x, y];
                        terrain[x * Main.maxTilesY + y] = tile.HasTile
                            ? 1L + ((long)tile.TileType << 8) + ((long)tile.Slope << 4) + (tile.IsHalfBlock ? 2 : 0) : 0;
                    }
                double distance = NavigationDistance(player, gx, gy, Bool(request, "stand"));
                int? routeCost = field != null && field.TryGetValue(
                    StateSpacePlanner.StandCell(player.position.X, player.position.Y), out int cost) ? cost : null;
                return progress.Observe(ProgressSeconds(), player.position.X, player.position.Y, distance, terrain, planning, routeCost);
                }, token);
            }, onCompleted: receipt => Bool(receipt, "done") ? TryPassingCrystal(arrived: true) : Task.CompletedTask);
            if (guideWait != null && result == guideWait) continue;
            if (Bool(result, "done") && Bool(request, "reach") && Text(result, "outcome") != "timeout")
            {
                bool displaced = await NativeAgent.OnMain(() => !DiedSinceRouteStart() && !CanReach(Main.LocalPlayer)
                    && FightCoordinator.EvasionRevision != evasionBeforeRoute, token);
                if (displaced)
                {
                    progress.Pause(ProgressSeconds());
                    while (await NativeAgent.OnMain(() => !DiedSinceRouteStart() && FightCoordinator.OwnsEvadeInput, token))
                        await NativeAgent.NextUpdate(token, worldFrame: true);
                    var rejoin = await NativeAgent.OnMain(() =>
                    {
                        var player = Main.LocalPlayer;
                        var foot = (ActExecutor.OriginCx(player), ActExecutor.OriginCy(player));
                        return !DiedSinceRouteStart() && !CanReach(player)
                            && (seconds <= 0 || clock.Elapsed.TotalSeconds < seconds) && displacedArrivals.Add(foot);
                    }, token);
                    if (rejoin)
                    {
                        DiagLog.Write($"[agent_navigation_resume] reason=evasion_displaced_arrival target=({gx},{gy})");
                        continue;
                    }
                }
            }
            bool escaped = await NativeAgent.OnMain(() => Text(result, "status") == "failed" && Text(result, "reason") == "stopped" && LastContactEscape != null
                && !ReferenceEquals(escapeBefore, LastContactEscape), token);
            if (!escaped) break;
            progress.Pause(ProgressSeconds());
            while (await NativeAgent.OnMain(() => ContactEscapeActive && !Main.LocalPlayer.dead, token))
                await NativeAgent.NextUpdate(token);
            var clearance = await NativeAgent.OnMain(() =>
            {
                var escape = LastContactEscape;
                var player = Main.LocalPlayer;
                if (!player.dead && !player.suffocating && player.gills && Text(escape, "status") == "air_protected")
                {
                    if (!clearedSites.Add("gills")) return null;
                    escapeBefore = escape;
                    var air = (JsonObject)escape.DeepClone();
                    air["resume_reason"] = "gills_active";
                    return air;
                }
                if (player.dead || player.suffocating || Text(escape, "status") != "controls_released"
                    || !Bool(escape, "contact_clear") || Collision.HurtTiles(player.position, player.width, player.height, player).type >= 0) return null;
                var hazards = (escape["hazard_tiles"] as JsonArray)?.OfType<JsonObject>().ToList() ?? new List<JsonObject>();
                if (escape["predicted_tile"] is JsonObject predicted && !hazards.Any(tile =>
                    Int(tile, "x") == Int(predicted, "x") && Int(tile, "y") == Int(predicted, "y") && Int(tile, "type") == Int(predicted, "type")))
                    hazards.Add(predicted);
                bool removed = hazards.Any(tile =>
                {
                    int x = Int(tile, "x"), y = Int(tile, "y");
                    return WorldGen.InWorld(x, y) && (!Main.tile[x, y].HasTile || Main.tile[x, y].TileType != Int(tile, "type"));
                });
                bool relocated = escape["start_pos"] is JsonObject origin
                    && (Math.Abs(player.position.X - origin["x"].Deserialize<double>()) >= player.width
                        || Math.Abs(player.position.Y - origin["y"].Deserialize<double>()) >= player.height);
                if (!relocated && Bool(escape, "grounded") && Text(escape, "reason") == "contact_damage"
                    && escape["start_pos"] is JsonObject from && escape["predicted_tile"] is JsonObject contact)
                {
                    double startX = from["x"].Deserialize<double>();
                    int left = Int(contact, "x") * 16;
                    relocated = startX < left + 16 && startX + player.width > left
                        && (player.position.X + player.width <= left || player.position.X >= left + 16);
                }
                if (!removed && !relocated) return null;
                string reason = removed ? "hazard_removed" : "relocated_clear";
                string site = reason + ":" + string.Join(";", hazards.Select(tile => tile["x"] + "," + tile["y"] + ":" + tile["type"]));
                if (!clearedSites.Add(site)) return null;
                escapeBefore = escape;
                var verified = (JsonObject)escape.DeepClone();
                verified["resume_reason"] = reason;
                return verified;
            }, token);
            if (clearance == null || seconds > 0 && clock.Elapsed.TotalSeconds >= seconds)
            {
                break;
            }
            clearances.Add(clearance);
            DiagLog.Write("[agent_navigation_resume] " + new JsonObject { ["target"] = args.DeepClone(),
                ["clearance"] = clearance.DeepClone(), ["elapsed_ms"] = clock.ElapsedMilliseconds });
        }
        return await NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            if (DiedSinceRouteStart()) result = InterruptedByDeath();
            if (followTeammate && Bool(result, "done") && FollowTarget() is { } leader
                && !Reach.CanInteract(p, leader.X, leader.Y))
                return new JsonObject { ["done"] = false, ["error"] = "teammate_moved", ["x"] = leader.X, ["y"] = leader.Y };
            if (Text(result, "reason") is "pressure_plate_guard" or "hazard_route_blocked"
                && RecedingNav.PressurePlateStop is JsonObject plateStop) result = (JsonObject)plateStop.DeepClone();
            if (clearances.Count > 0) result["verified_clearances"] = clearances;
            if (!Bool(result, "done") && LastContactEscape != null && !ReferenceEquals(escapeBefore, LastContactEscape))
            {
                result["outcome"] = "unsafe";
                if (result["error"] == null) result["error"] = "navigation_contact_escape";
                result["contact_escape"] = LastContactEscape.DeepClone();
            }
            if (result["outcome"] == null && Text(result, "reason") is
                "local_escape_search_budget" or "repeated_action_failure" or "local_cycle_no_stable_start" or "walled_in")
                result["outcome"] = "no_progress";
            int footX = ActExecutor.OriginCx(p), footY = ActExecutor.OriginCy(p);
            int distance = Math.Max(Math.Abs(footX - gx), Math.Abs(footY - gy));
            bool reachMode = Bool(request, "reach");
            bool standMode = Bool(request, "stand");
            bool standingAtTarget = standMode && RecedingNav.IsStandingAt(p, gx, gy);
            string requestedMode = Text(args, "mode");
            string mode = requestedMode.Length > 0 ? requestedMode
                : Bool(args, "stand") ? "stand" : Bool(args, "exact") ? "mine" : "reach";
            bool arrived = standMode ? standingAtTarget : reachMode ? CanReach(p) : distance <= 6;
            if (reachMode && (Bool(args, "exact") || requestedMode == "mine"))
                result["mode_adjustment"] = "non_solid_target_use_reach_then_use_tool";
            if (Bool(result, "done") && !arrived)
            { result["done"] = false; result["status"] = "stopped_short"; result["dist"] = distance; }
            result["arrival"] = new JsonObject
            {
                ["mode"] = mode,
                ["check"] = standMode ? "stand_position"
                    : reachMode ? boost.HasValue ? "tool_reach" : "interaction_reach" : "endpoint_distance",
                ["target"] = new JsonObject { ["x"] = gx, ["y"] = gy },
                ["feet"] = new JsonObject { ["x"] = footX, ["y"] = footY },
                ["distance_tiles"] = distance,
                ["at_target_tile"] = distance == 0
            };
            if (reachMode && !standMode) result["arrival"]["in_reach"] = arrived;
            if (standMode) result["arrival"]["at_requested_stand"] = standingAtTarget;
            if (!Bool(result, "done") && !Bool(result, "condition_met"))
            {
                result["done"] = false;
                if (!Rejected(result)) result["error"] = "navigation_incomplete";
                if (NavigationMotionTrace.Read(p, motionSince) is { } motion) result["movement_trace"] = motion;
            }
            return result;
        }, token);
    }

    internal static double NavigationDistance(Player player, int gx, int gy, bool stand) =>
        Math.Abs(player.Center.X - (gx * 16 + 8))
        + Math.Abs((stand ? player.position.Y + player.height : player.Center.Y) - (gy * 16 + (stand ? 16 : 8)));

    static async Task<JsonObject> BuildHouse(JsonObject args, CancellationToken token)
    {
        int x = Int(args, "x"), y = Int(args, "y");
        int outside = x + (Int(args, "dir", 1) < 0 ? 1 : -1);
        bool AtSite(int footingRow)
        {
            var p = Main.LocalPlayer;
            return !p.dead && !p.suffocating && !p.lavaWet && p.velocity.Y == 0
                && Math.Abs((int)(p.Center.X / 16) - x) <= 5
                && Math.Abs((int)((p.Bottom.Y - 1) / 16) - footingRow) <= 3;
        }
        var approach = await NativeAgent.OnMain(() =>
        {
            if (!WorldGen.InWorld(outside, y, 1) || !WorldGen.InWorld(x, y, 1))
                return new JsonObject { ["error"] = "invalid_house_site" };
            int ladder = Predicates.LadderLen(x, y);
            if (ladder < 0)
                return new JsonObject { ["error"] = "house_site_has_no_construction_footing", ["x"] = x, ["y"] = y };
            int footing = y + ladder;
            if (AtSite(footing)) return null;
            if (!HouseBuilder.PrepareSiteTorches(x, y, Int(args, "dir", 1), Int(args, "rooms", 4), out string why))
                return new JsonObject { ["accepted"] = false, ["reason"] = why };
            return new JsonObject { ["x"] = outside, ["y"] = footing, ["mode"] = "stand" };
        }, token);
        if (approach != null)
        {
            if (Rejected(approach) || approach["accepted"] != null) return approach;
            var route = await Navigate(approach, token);
            if (!Bool(route, "done") || !await NativeAgent.OnMain(() => AtSite(Int(approach, "y")), token))
                return new JsonObject { ["error"] = "house_site_approach_failed", ["navigation"] = route,
                    ["corner"] = new JsonArray(x, y), ["approach"] = approach };
        }
        return await Call("/build_house", args, token);
    }

    static JsonObject PylonList()
    {
        var entries = new JsonArray();
        foreach (var pylon in Main.PylonSystem.Pylons)
        {
            var p = pylon.PositionInTiles;
            int required = pylon.TypeOfPylon == TeleportPylonType.Victory ? 0 : 2;
            entries.Add(new JsonObject { ["x"] = p.X, ["y"] = p.Y, ["type"] = pylon.TypeOfPylon.ToString(),
                ["vanilla_residency_ok"] = pylon.ModPylon == null
                    ? TeleportPylonsSystem.DoesPositionHaveEnoughNPCs(required, p) : null,
                ["modded"] = pylon.ModPylon != null });
        }
        return new JsonObject { ["near_pylon"] = TeleportPylonsSystem.IsPlayerNearAPylon(Main.LocalPlayer), ["pylons"] = entries };
    }

    static async Task<JsonObject> UsePylon(int x, int y, CancellationToken token)
    {
        bool NearDestination(Player p) => Math.Abs(p.Center.X - x * 16f) <= 96 && Math.Abs(p.Center.Y - y * 16f) <= 96;
        var request = await NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            if (Main.gameMenu || !p.active || p.dead) return (Error: "pylon_not_available", World: Main.worldID);
            var matches = Main.PylonSystem.Pylons.Where(info => info.PositionInTiles.X == x && info.PositionInTiles.Y == y).ToArray();
            if (matches.Length != 1) return (Error: "pylon_not_found", World: Main.worldID);
            if (NearDestination(p)) return (Error: "already_near_destination_pylon", World: Main.worldID);
            Main.PylonSystem.RequestTeleportation(matches[0], p);
            return (Error: (string)null, World: Main.worldID);
        }, token);
        if (request.Error != null) return new JsonObject { ["error"] = request.Error };
        var clock = Stopwatch.StartNew();
        while (clock.Elapsed.TotalSeconds < 4)
        {
            var result = await NativeAgent.OnMain(() =>
            {
                var p = Main.LocalPlayer;
                if (Main.gameMenu || request.World != Main.worldID || !p.active || p.dead)
                    return new JsonObject { ["error"] = "pylon_interrupted" };
                return NearDestination(p) ? new JsonObject { ["ok"] = true, ["outcome"] = "arrived",
                    ["x"] = (int)(p.Center.X / 16), ["y"] = (int)(p.Center.Y / 16) } : null;
            }, token);
            if (result != null) return result;
            await Task.Delay(30, token);
        }
        var state = await NativeAgent.OnMain(PylonList, token);
        return new JsonObject { ["error"] = "pylon_arrival_not_confirmed", ["state"] = state };
    }

    static IEnumerable<Projectile> FishingBobbers(Player p) => Main.projectile
        .Where(projectile => projectile.active && projectile.owner == p.whoAmI && projectile.bobber);

    static bool FishingBite(Projectile bobber) => bobber.ai[0] == 0 && bobber.ai[1] < 0 && bobber.localAI[1] != 0;

    static bool AboveWetAngler(Player player, Projectile bobber) =>
        player.wet && bobber.Center.Y < player.RotatedRelativePoint(player.MountedCenter).Y;

    static JsonObject FishingStatus()
    {
        var p = Main.LocalPlayer;
        return new JsonObject { ["blood_moon"] = Main.bloodMoon, ["angler_wet"] = p.wet,
            ["angler_center_y_px"] = p.RotatedRelativePoint(p.MountedCenter).Y,
            ["bobbers"] = new JsonArray(FishingBobbers(p).Select(b => (JsonNode)new JsonObject
            {
                ["id"] = b.identity, ["x"] = (int)(b.Center.X / 16), ["y"] = (int)(b.Center.Y / 16),
                ["center_y_px"] = b.Center.Y, ["above_wet_angler"] = AboveWetAngler(p, b),
                ["wet"] = b.wet || b.lavaWet || b.honeyWet, ["bite"] = FishingBite(b), ["reeling"] = b.ai[0] != 0
            }).ToArray()) };
    }

    static async Task<JsonObject> Fish(JsonObject args, CancellationToken token)
    {
        string action = Text(args, "action");
        int slot = Int(args, "slot", -1), x = Int(args, "x", -1), y = Int(args, "y", -1);
        if (action is not ("cast" or "wait_reel" or "reel") || slot is < 0 or > 9)
            return new JsonObject { ["error"] = "invalid_fishing_action" };
        int world = await NativeAgent.OnMain(() => Main.worldID, token);
        int rod = await NativeAgent.OnMain(() => Main.LocalPlayer.inventory[slot] is { IsAir: false, fishingPole: > 0 } item
            ? item.type : 0, token);
        if (rod == 0) return new JsonObject { ["error"] = "no_fishing_rod_in_slot" };
        bool cast = action == "cast";
        var deadline = Stopwatch.StartNew();
        JsonObject input;
        do
        {
            input = await NativeAgent.OnMain(() =>
            {
                var p = Main.LocalPlayer;
                if (Main.gameMenu || world != Main.worldID || !p.active || p.dead || Manual.On)
                    return new JsonObject { ["error"] = "fishing_interrupted" };
                if (p.inventory[slot].type != rod || !Main.mouseItem.IsAir)
                    return new JsonObject { ["error"] = "fishing_input_changed" };
                var bobbers = FishingBobbers(p).ToArray();
                if (cast && bobbers.Length > 0) return new JsonObject { ["error"] = "fishing_line_already_cast" };
                if (!cast && (bobbers.Length == 0 || bobbers.All(b => b.ai[0] != 0)))
                    return new JsonObject { ["error"] = "no_waiting_fishing_line" };
                if (cast && !WorldGen.InWorld(x, y)) return new JsonObject { ["error"] = "invalid_fishing_target" };
                if (p.itemAnimation > 0 || p.itemTime > 0) return null;
                if (action == "wait_reel" && !bobbers.Any(FishingBite))
                {
                    if (p.velocity.Y == 0 && bobbers.All(b => b.ai[0] != 0 ||
                        b.wet && b.velocity.Y == 0 && AboveWetAngler(p, b)))
                        return new JsonObject { ["error"] = "bobber_above_wet_angler", ["fishing"] = FishingStatus(),
                            ["detail"] = "Vanilla skips bites in this position. Reel in, move to dry footing and recast. 浮漂高于浸水角色，原版不判咬钩。收竿后换到干燥落脚点再抛。" };
                    return null;
                }
                var step = new JsonObject { ["slot"] = slot, ["use"] = true, ["until"] = new JsonObject { ["times"] = 1 } };
                if (cast) step["at"] = new JsonArray(x - ActExecutor.OriginCx(p), y - ActExecutor.OriginCy(p));
                return new JsonObject { ["steps"] = new JsonArray(step), ["timeout_frames"] = 120 };
            }, token);
            if (input != null) break;
            await NativeAgent.NextUpdate(token);
        } while (deadline.Elapsed.TotalSeconds < (action == "wait_reel" ? Math.Clamp(Int(args, "wait_seconds", 45), 1, 120) : 2));
        if (input == null) return new JsonObject { ["error"] = action == "wait_reel" ? "fishing_bite_timeout" : "fishing_rod_busy" };
        if (Rejected(input)) return input;
        var started = await Call("/act", input, token);
        if (Rejected(started)) return started;
        var acted = await Wait("/act_status", "active", "/act_stop", 4, token);
        if (Text(acted, "outcome") != "done") return acted;
        deadline.Restart();
        do
        {
            var state = await NativeAgent.OnMain(FishingStatus, token);
            if (state["bobbers"] is JsonArray lines && (cast ? lines.Count > 0 : lines.Count == 0))
            {
                state["ok"] = true;
                state["outcome"] = cast ? "cast" : "reeled";
                return state;
            }
            await NativeAgent.NextUpdate(token);
        } while (deadline.Elapsed.TotalSeconds < (cast ? 2 : 8));
        return new JsonObject { ["error"] = "fishing_input_not_confirmed", ["state"] = await NativeAgent.OnMain(FishingStatus, token) };
    }

    static JsonObject DashState(Player p) => new()
    {
        ["type"] = p.dashType, ["active"] = p.dashDelay < 0, ["cooldown_ticks"] = Math.Max(0, p.dashDelay)
    };

    static JsonObject CombatPlayer(Player p) => new()
    {
        ["hp"] = p.statLife, ["max_hp"] = p.statLifeMax2,
        ["fishing"] = ControlSession.ProtectFishingSpot(p),
        ["potion_delay_ticks"] = p.potionDelay,
        ["near_recall_destination"] = NearRecallDestination(p),
        ["allow_recall"] = AllowTaskRecall,
        ["life_regen_raw"] = p.lifeRegen, ["suffocating"] = p.suffocating,
        ["breath"] = p.breath, ["max_breath"] = p.breathMax,
        ["head_submerged"] = HeadUnderWater(p),
        ["can_breathe_submerged"] = p.gills || p.accMerman,
        ["pos"] = new JsonObject { ["x"] = p.position.X, ["y"] = p.position.Y },
        ["velocity"] = new JsonObject { ["x"] = p.velocity.X, ["y"] = p.velocity.Y },
        ["on_ground"] = p.velocity.Y == 0f,
        ["size_pixels"] = new JsonObject { ["width"] = p.width, ["height"] = p.height },
        ["controls"] = new JsonObject { ["left"] = p.controlLeft, ["right"] = p.controlRight, ["jump"] = p.controlJump },
        ["extra_jump_available"] = p.AnyExtraJumpUsable(), ["wing_time"] = p.wingTime
    };

    sealed class EnemyObservation
    {
        internal ulong LastTick;
        internal int Samples;
        internal int AscentSamples;
        internal float MaxHorizontalSpeed, MaxAscentSpeed;
        internal int HitProjectileType;
    }

    static int enemyObservationWorld;
    static readonly Dictionary<int, EnemyObservation> enemyObservations = new();

    internal static string SaveEnemyObservations()
    {
        lock (enemyObservations)
        {
            if (enemyObservationWorld != Main.worldID || enemyObservations.Count == 0) return "";
            var entries = enemyObservations.Select(entry => new JsonObject {
                ["type"] = entry.Key, ["samples"] = entry.Value.Samples, ["ascent_samples"] = entry.Value.AscentSamples,
                ["horizontal"] = entry.Value.MaxHorizontalSpeed, ["ascent"] = entry.Value.MaxAscentSpeed,
                ["projectile"] = entry.Value.HitProjectileType
            });
            return new JsonArray(entries.ToArray()).ToJsonString();
        }
    }

    internal static void RestoreEnemyObservations(string saved)
    {
        lock (enemyObservations)
        {
            enemyObservationWorld = Main.worldID;
            enemyObservations.Clear();
            if (string.IsNullOrEmpty(saved)) return;
            try
            {
                if (JsonNode.Parse(saved) is not JsonArray entries) return;
                foreach (var entry in entries.OfType<JsonObject>())
                {
                    int type = Int(entry, "type", -1);
                    int samples = Int(entry, "samples");
                    if (type < 0 || samples <= 0) continue;
                    enemyObservations[type] = new EnemyObservation {
                        LastTick = ulong.MaxValue, Samples = samples, AscentSamples = Int(entry, "ascent_samples"),
                        MaxHorizontalSpeed = entry["horizontal"]?.GetValue<float>() ?? 0,
                        MaxAscentSpeed = entry["ascent"]?.GetValue<float>() ?? 0,
                        HitProjectileType = Int(entry, "projectile")
                    };
                }
            }
            catch (JsonException) { enemyObservations.Clear(); }
            catch (InvalidOperationException) { enemyObservations.Clear(); }
        }
    }

    static JsonObject ObserveEnemyBehavior(NPC enemy)
    {
        lock (enemyObservations)
        {
            if (enemyObservationWorld != Main.worldID) RestoreEnemyObservations("");
            if (!enemyObservations.TryGetValue(enemy.type, out var observed))
                enemyObservations[enemy.type] = observed = new EnemyObservation();
            if (observed.Samples == 0 || observed.LastTick != Main.GameUpdateCount)
            {
                observed.Samples++;
                if (enemy.velocity.Y < 0) observed.AscentSamples++;
                observed.LastTick = Main.GameUpdateCount;
            }
            observed.MaxHorizontalSpeed = Math.Max(observed.MaxHorizontalSpeed, Math.Abs(enemy.velocity.X));
            observed.MaxAscentSpeed = Math.Max(observed.MaxAscentSpeed, -enemy.velocity.Y);
            if (LastProjectileDamage?["attacker"] is JsonObject attacker && Int(attacker, "npc_type", -1) == enemy.type)
                observed.HitProjectileType = Int(LastProjectileDamage, "projectile_type", observed.HitProjectileType);
            return new JsonObject {
                ["engine_ai_style"] = enemy.aiStyle, ["sample_ticks"] = observed.Samples, ["ascent_samples"] = observed.AscentSamples,
                ["max_observed_horizontal_speed"] = observed.MaxHorizontalSpeed,
                ["max_observed_ascent_speed"] = observed.MaxAscentSpeed,
                ["confirmed_hit_projectile_type"] = observed.HitProjectileType > 0 ? observed.HitProjectileType : (int?)null
            };
        }
    }

    internal static JsonObject CombatAssessment(int radius)
    {
        if (radius is < 1 or > 60) throw new ArgumentException("radius需要1..60格。");
        var p = Main.LocalPlayer;
        float jungleSpikePoisonChance = p.buffImmune[BuffID.Poisoned] ? 0f : .625f;
        JsonArray SelfBlast(Item weapon)
        {
            int type = weapon.shoot;
            if (weapon.useAmmo > 0 && !p.PickAmmo(weapon, out type, out _, out _, out _, out _, true)) return null;
            var size = FightCoordinator.SelfBlastSize(type);
            return new JsonArray(size.X, size.Y);
        }
        var targets = Main.npc.Where(n => n != null && n.active && !n.friendly && !n.townNPC && n.life > 0
            && Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center) <= radius * 16)
            .OrderBy(n => Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center)).Take(8);
        return new JsonObject { ["tick"] = Main.GameUpdateCount, ["recent_damage"] = LastDamage?.DeepClone(),
            ["defense_permitted"] = AgentPermissions.CanAttack(delegated: true),
            ["rail_routes"] = ReachableRailRoutes(p),
            ["movement_intent"] = FeedbackControl.Snapshot(),
            ["navigation_controls"] = new JsonObject {
                ["next_frames"] = new JsonArray(StateSpacePlanner.PeekMovementControls(12, traceUnavailable: false)
                    .Select(keys => (JsonNode)JsonValue.Create(keys)).ToArray()),
                ["walk_direction"] = StateSpacePlanner.PeekWalkIntent()?.Direction,
                ["keys"] = "Bitmask: 1=left, 2=right, 4=jump, 8=up, 16=down. These are queued route inputs, not newly simulated predictions." },
            ["fall_forecast"] = NavigationSurvival.AssessFall(p),
            ["preferred_weapon_type"] = CombatLoadout.PreferredType,
            ["contextual_weapon"] = CombatLoadout.ContextualPreference,
            ["navigation_options"] = AgentNavigationIntent.Options(),
            ["boss_present"] = Main.npc.Any(n => n != null && n.active && n.boss
                && Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center) < 3200),
            ["player"] = CombatPlayer(p),
            ["projectiles"] = new JsonArray(Main.projectile.Where(shot => shot != null && shot.active && shot.hostile && shot.damage > 0
                && Microsoft.Xna.Framework.Vector2.Distance(shot.Center, p.Center) <= radius * 16)
                .OrderBy(shot => Microsoft.Xna.Framework.Vector2.Distance(shot.Center, p.Center)).Take(12)
                .Select(shot => (JsonNode)new JsonObject { ["type"] = shot.type, ["damage"] = shot.damage,
                    ["tile_collision"] = shot.tileCollide,
                    ["estimated_player_damage"] = FightCoordinator.EstimateProjectileDamage(p, shot),
                    ["poison_on_hit_chance"] = shot.type == ProjectileID.JungleSpike ? jungleSpikePoisonChance : (float?)null,
                    ["x"] = shot.Center.X / 16, ["y"] = shot.Center.Y / 16,
                    ["width_tiles"] = shot.width / 16f, ["height_tiles"] = shot.height / 16f,
                    ["vx_pixels_per_tick"] = shot.velocity.X * (shot.extraUpdates + 1),
                    ["vy_pixels_per_tick"] = shot.velocity.Y * (shot.extraUpdates + 1) }).ToArray()),
            ["targets"] = new JsonArray(targets.Select(n => (JsonNode)new JsonObject
            {
                ["who"] = n.whoAmI, ["type"] = n.type, ["hp"] = n.life, ["max_hp"] = n.lifeMax,
                ["contact_damage"] = n.damage, ["defense"] = n.defense,
                ["estimated_contact_damage"] = FightCoordinator.EstimateIncomingDamage(p, n.damage),
                ["ranged_attack"] = n.type == NPCID.SpikedJungleSlime ? new JsonObject
                {
                    ["projectile_type"] = ProjectileID.JungleSpike,
                    ["estimated_player_damage"] = FightCoordinator.EstimateIncomingDamage(p, 13 * 2),
                    ["poison_on_hit_chance"] = jungleSpikePoisonChance
                } : null,
                ["ignores_tiles"] = n.noTileCollide, ["ignores_gravity"] = n.noGravity,
                ["observed_behavior"] = ObserveEnemyBehavior(n),
                ["name"] = Lang.GetNPCNameValue(n.type),
                ["x"] = n.Center.X / 16, ["y"] = n.Center.Y / 16,
                ["width_tiles"] = n.width / 16f, ["height_tiles"] = n.height / 16f,
                ["vx_pixels_per_tick"] = n.velocity.X, ["vy_pixels_per_tick"] = n.velocity.Y,
                ["distance_tiles"] = Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center) / 16,
                ["attackable"] = n.CanBeChasedBy(p) && FightCoordinator.TempleTargetAllowed(p, n),
                ["weapons"] = new JsonArray(p.inventory.Take(50).Select((item, slot) => (item, slot))
                    .Where(entry => CombatLoadout.Usable(entry.item)).Select(entry =>
                    {
                        var damage = CombatLoadout.EstimateDamage(p, entry.item, n);
                        return (JsonNode)new JsonObject {
                        ["slot"] = entry.slot, ["type"] = entry.item.type, ["name"] = entry.item.Name,
                        ["prefix"] = entry.item.prefix, ["stack"] = entry.item.stack,
                        ["damage"] = p.GetWeaponDamage(entry.item), ["use_time_ticks"] = entry.item.useTime,
                        ["estimated_damage_after_defense"] = damage.PerHit,
                        ["estimated_damage_per_second"] = MathF.Round(damage.PerSecond, 1),
                        ["projectile_type"] = entry.item.shoot, ["shoot_speed"] = entry.item.shootSpeed,
                        ["self_blast_size_pixels"] = SelfBlast(entry.item),
                        ["consumable"] = entry.item.consumable, ["mana_cost"] = entry.item.mana,
                        ["needs_clear_line"] = FightCoordinator.NeedsClearLine(entry.item),
                        ["has_ammo"] = entry.item.useAmmo <= 0 || p.HasAmmo(entry.item),
                        ["mana_available"] = entry.item.mana * p.manaCost <= p.statMana,
                        ["line_or_reach_passed"] = FightCoordinator.CanHitTarget(p, entry.item, n.Center, n.width / 2f) };
                    }).ToArray())
            }).ToArray()) };
    }

    static JsonObject FollowTravel(Player player, int radius)
    {
        var teammate = TeammateState();
        var snapshot = new JsonObject { ["teammate"] = teammate, ["tick"] = Main.GameUpdateCount };
        if (teammate == null || Bool(teammate, "within_follow_range")) return snapshot;
        var anchors = RailBoostTargets(player);
        snapshot["rail_boost_targets"] = anchors;
        if (anchors.Count == 0) return snapshot;
        if (BotState.Follow?.Recent is { Count: > 0 } recent) snapshot["recent_arrivals"] = recent.DeepClone();
        var scene = CombatAssessment(radius);
        foreach (var field in new[] { "player", "rail_routes", "fall_forecast", "targets", "projectiles" })
        {
            var value = scene[field];
            scene.Remove(field);
            snapshot[field] = value;
        }
        snapshot["running"] = new JsonObject {
            ["max_run_speed"] = player.maxRunSpeed, ["acc_run_speed"] = player.accRunSpeed,
            ["acceleration"] = player.runAcceleration, ["slowdown"] = player.runSlowdown,
            ["interaction_range_tiles"] = new JsonArray(Player.tileRangeX, Player.tileRangeY)
        };
        return snapshot;
    }

    static bool CanInteractWithRail(Player player, int x, int y) =>
        player.IsInTileInteractionRange(x, y, TileReachCheckSettings.Simple);

    internal static JsonArray RailBoostTargets(Player player)
    {
        var targets = new JsonArray();
        if (player.dead || player.mount.Active || railBoost is { Result.Task.IsCompleted: false }) return targets;
        var center = player.Center;
        int cx = (int)(center.X / 16f), cy = (int)(center.Y / 16f);
        var rails = new List<(int X, int Y, int Direction, float DistanceSquared)>();
        for (int x = cx - Player.tileRangeX - 1; x <= cx + Player.tileRangeX; x++)
        for (int y = cy - Player.tileRangeY - 1; y <= cy + Player.tileRangeY; y++)
        {
            if (!WorldGen.InWorld(x, y) || !CanInteractWithRail(player, x, y)) continue;
            var tile = Main.tile[x, y];
            if (!tile.HasUnactuatedTile || tile.TileType != TileID.MinecartTrack
                || Control.ForbiddenAt(ControlBehavior.Navigation, x, y)) continue;
            var delta = new Microsoft.Xna.Framework.Vector2(x * 16f + 8f, y * 16f + 8f) - center;
            int direction = Math.Sign(delta.X);
            if (direction != 0 && !player.Hitbox.Contains(x * 16 + 8, y * 16 + 8))
                rails.Add((x, y, direction, delta.LengthSquared()));
        }
        var runs = new List<(int Y, int Start, int End)>();
        foreach (var rail in rails.OrderBy(rail => rail.DistanceSquared))
        {
            var run = runs.FindIndex(run => run.Y == rail.Y && rail.X >= run.Start && rail.X <= run.End);
            if (run < 0)
            {
                bool TrackAt(int x) => WorldGen.InWorld(x, rail.Y)
                    && Main.tile[x, rail.Y].HasUnactuatedTile && Main.tile[x, rail.Y].TileType == TileID.MinecartTrack;
                int start = rail.X, end = rail.X;
                while (TrackAt(start - 1)) start--;
                while (TrackAt(end + 1)) end++;
                run = runs.Count;
                runs.Add((rail.Y, start, end));
            }
            targets.Add(new JsonObject { ["x"] = rail.X, ["y"] = rail.Y, ["direction"] = rail.Direction,
                ["run_start_x"] = runs[run].Start, ["run_end_x"] = runs[run].End });
        }
        return targets;
    }

    internal static JsonArray ReachableRailRoutes(Player player)
    {
        var routes = new JsonArray();
        int feetX = ActExecutor.OriginCx(player), feetY = ActExecutor.OriginCy(player);
        if (feetY <= Main.worldSurface || player.dead || player.mount.Active || player.wet
            || player.gravDir != 1f || player.velocity.Y != 0 || !player.releaseJump) return routes;
        bool FlatTrack(int x, int y)
        {
            var tile = Main.tile[x, y];
            return tile.HasUnactuatedTile && tile.TileType == Terraria.ID.TileID.MinecartTrack
                && tile.TileFrameX == 1 && tile.TileFrameY == -1;
        }
        bool Clear(int x, int y)
        {
            if (!WorldGen.InWorld(x, y, 5) || !FlatTrack(x, y)
                || Control.ForbiddenAt(ControlBehavior.Navigation, x, y)) return false;
            for (int row = y - 3; row <= y + 1; row++)
            {
                var tile = Main.tile[x, row];
                if (tile.LiquidAmount > 0 || TerrainInspection.ContactDamage(player, x, row) > 0
                    || tile.HasUnactuatedTile && (tile.TileType is Terraria.ID.TileID.PressurePlates or Terraria.ID.TileID.Explosives
                        or Terraria.ID.TileID.Boulder or Terraria.ID.TileID.RollingCactus
                        || row < y && Main.tileSolid[tile.TileType])) return false;
            }
            return true;
        }
        foreach (int direction in new[] { -1, 1 })
        {
            for (int dx = 0; dx <= 3; dx++)
            {
                int x = feetX + dx * direction;
                for (int y = feetY - 1; y <= feetY + 1; y++)
                {
                    if (!Clear(x, y) || !CanInteractWithRail(player, x, y)) continue;
                    int span = 1;
                    while (span < 24 && Clear(x + span * direction, y)) span++;
                    if (span < 16) continue;
                    routes.Add(new JsonObject { ["x"] = x, ["y"] = y, ["direction"] = direction,
                        ["ride_tiles"] = Math.Min(span - 8, 12) });
                    break;
                }
                if (routes.Count > 0 && Int(routes[^1].AsObject(), "direction") == direction) break;
            }
        }
        return routes;
    }

    static JsonArray CoverCandidates(Player player)
    {
        if (player.dead || !ControlAllows(ControlBehavior.Placement, ControlChannels.ItemUse, delegated: true))
            return new JsonArray();

        var candidates = new List<(JsonObject Option, float Distance, int Count)>();
        var enclosures = new List<JsonObject>();
        var occupants = TerrainInspection.CoverOccupants().ToArray();
        var nearby = Main.npc.Where(n => n != null && n.active && !n.friendly && !n.townNPC && n.life > 0
            && Microsoft.Xna.Framework.Vector2.DistanceSquared(n.Center, player.Center) <= 25 * 16 * 25 * 16).ToArray();
        var materials = player.inventory.Take(58).Select((item, slot) => (item, slot))
            .Where(v => !v.item.IsAir && v.item.stack > 0 && v.item.createTile >= 0
                && Main.tileSolid[v.item.createTile] && !Main.tileSolidTop[v.item.createTile])
            .DistinctBy(v => v.item.type);
        int previous = player.selectedItem;
        try
        {
            foreach (var (item, slot) in materials)
            {
                player.selectedItem = slot;
                int rx = Player.tileRangeX + item.tileBoost + player.blockRange;
                int ry = Player.tileRangeY + item.tileBoost + player.blockRange;
                int left = (int)Math.Ceiling(player.position.X / 16f - rx);
                int right = (int)Math.Floor((player.position.X + player.width) / 16f + rx - 1f);
                int top = (int)Math.Ceiling(player.position.Y / 16f - ry);
                int bottom = (int)Math.Floor((player.position.Y + player.height) / 16f + ry - 2f);
                bool Fits(int x, int y) => WorldGen.InWorld(x, y) && !Main.tile[x, y].HasTile
                    && !TacticalCoverProtected(x, y) && !Control.ForbiddenAt(ControlBehavior.Placement, x, y)
                    && !TerrainInspection.CoverCellOccupied(occupants, x, y);
                bool CanFill(int x, int y) => x >= left && x <= right && y >= top && y <= bottom && Fits(x, y);
                if (player.gravDir == 1 && player.velocity.Y == 0
                    && CoverEnclosure(item, player.Hitbox, null, nearby, CanFill) is { } shelter)
                    enclosures.Add(shelter);
                foreach (var enemy in nearby.Where(n => !n.boss && !n.noGravity && !n.noTileCollide
                    && n.aiStyle == NPCAIStyleID.Slime && n.velocity.Y == 0))
                    if (CoverEnclosure(item, enemy.Hitbox, enemy, nearby, CanFill) is { } trap)
                        enclosures.Add(trap);

                for (int x = left; x <= right; x++)
                for (int y = top; y <= bottom; y++)
                {
                    if (!Fits(x, y) || !MazeWand.BlockAnchor(x, y)) continue;
                    float distance = Microsoft.Xna.Framework.Vector2.DistanceSquared(player.Center, new(x * 16 + 8, y * 16 + 8));
                    int limit = Math.Min(item.stack, Math.Min(200, y - top + 1));
                    for (int count = 1; count <= limit && Fits(x, y - count + 1); count++)
                    {
                        var option = new JsonObject {
                            ["id"] = $"cover_{x}_{y}_{count}_{item.type}",
                            ["item_name"] = item.Name, ["cost"] = count,
                            ["estimated_use_ticks"] = Math.Max(1, item.useTime) * count,
                            ["action"] = new JsonObject { ["item"] = item.type.ToString(), ["x"] = x, ["y"] = y,
                                ["n"] = count, ["step_y"] = -1, ["preserve_for_action"] = true, ["local"] = true, ["combat_cover"] = true }
                        };
                        candidates.Add((option, distance, count));
                    }
                }
            }
        }
        finally { player.selectedItem = previous; }
        return new JsonArray(enclosures.OrderBy(v => Int(v, "cost")).Select(v => (JsonNode)v)
            .Concat(candidates.OrderBy(v => v.Distance).ThenBy(v => v.Count).Select(v => v.Option)).ToArray());
    }

    static JsonObject CoverEnclosure(Item material, Microsoft.Xna.Framework.Rectangle body, NPC target, NPC[] nearby,
        Func<int, int, bool> canFill)
    {
        int nearLeft = body.Left / 16 - 1, nearRight = (body.Right - 1) / 16 + 1;
        int nearTop = body.Top / 16 - 1, baseRow = (body.Bottom - 1) / 16 + 1;
        bool Solid(int x, int y)
        {
            if (!WorldGen.InWorld(x, y)) return false;
            var tile = Main.tile[x, y];
            return tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType]
                && !tile.IsHalfBlock && (int)tile.Slope == 0;
        }
        bool HasFloor(int x)
        {
            if (!WorldGen.InWorld(x, baseRow)) return false;
            var tile = Main.tile[x, baseRow];
            return tile.HasUnactuatedTile && (Main.tileSolid[tile.TileType] || Main.tileSolidTop[tile.TileType]);
        }
        if (!Enumerable.Range(nearLeft + 1, nearRight - nearLeft - 1).Any(HasFloor)) return null;

        var frames = from left in Enumerable.Range(nearLeft - 2, 3)
                     from right in Enumerable.Range(nearRight, 3)
                     from top in Enumerable.Range(nearTop - 2, 3)
                     from bottom in Enumerable.Range(baseRow, 3)
                     orderby (right - left) + (bottom - top)
                     select (left, right, top, bottom);
        JsonObject best = null;
        int bestCount = int.MaxValue;
        bool bestHasExit = false;
        foreach (var (left, right, top, bottom) in frames)
        {
            var perimeter = new List<(int X, int Y)>();
            for (int y = bottom; y >= top; y--)
            for (int x = left; x <= right; x++)
                if ((x == left || x == right || y == top || y == bottom) && !Solid(x, y))
                    perimeter.Add((x, y));
            if (perimeter.Count == 0 || perimeter.Count > material.stack
                || (target != null || bestHasExit) && perimeter.Count >= bestCount
                || perimeter.Any(cell => !canFill(cell.X, cell.Y))) continue;
            var interior = new Microsoft.Xna.Framework.Rectangle((left + 1) * 16, (top + 1) * 16,
                (right - left - 1) * 16, (bottom - top - 1) * 16);
            if (target != null && interior.Intersects(Main.LocalPlayer.Hitbox)
                || nearby.Any(n => n != target && !n.noTileCollide && interior.Intersects(n.Hitbox))) continue;

            if (target != null)
            {
                int nearWall = Main.LocalPlayer.Center.X < body.Center.X ? left : right;
                perimeter = perimeter.OrderBy(cell => cell.Y == top ? 0 : cell.X == nearWall ? 1 : 2).ToList();
            }
            var ordered = new List<(int X, int Y)>();
            while (perimeter.Count > 0)
            {
                int next = perimeter.FindIndex(cell => MazeWand.BlockAnchor(cell.X, cell.Y)
                    || ordered.Any(built => Math.Abs(built.X - cell.X) + Math.Abs(built.Y - cell.Y) == 1));
                if (next < 0) break;
                ordered.Add(perimeter[next]);
                perimeter.RemoveAt(next);
            }
            if (perimeter.Count != 0) continue;
            string kind = target == null ? "shelter" : "trap";
            var exits = new JsonArray();
            if (target == null)
            {
                int feet = (body.Bottom - 1) / 16;
                var openingRows = Enumerable.Range(body.Top / 16, feet - body.Top / 16 + 1).ToArray();
                foreach (int side in new[] { -1, 1 })
                {
                    int x = side < 0 ? left : right;
                    int outer = x + side;
                    if (openingRows.All(y => ordered.Contains((x, y)) && WorldGen.InWorld(outer, y)
                        && (!Main.tile[outer, y].HasUnactuatedTile || !Main.tileSolid[Main.tile[outer, y].TileType]))
                        && Solid(outer, feet + 1))
                        exits.Add(new JsonObject { ["direction"] = side,
                            ["cells"] = new JsonArray(openingRows.Select(y => (JsonNode)new JsonArray(x, y)).ToArray()) });
                }
            }
            bool hasExit = exits.Count > 0;
            if (!hasExit && bestHasExit || hasExit == bestHasExit && ordered.Count >= bestCount) continue;
            best = new JsonObject {
                ["id"] = $"{kind}_{left}_{top}_{right}_{bottom}_{material.type}_{target?.whoAmI ?? -1}",
                ["kind"] = kind, ["target"] = target?.whoAmI, ["target_type"] = target?.type,
                ["item_name"] = material.Name, ["item"] = material.type.ToString(),
                ["tile_type"] = material.createTile, ["exits"] = exits,
                ["cost"] = ordered.Count, ["estimated_use_ticks"] = Math.Max(1, material.useTime) * ordered.Count,
                ["bounds"] = new JsonArray(left, top, right, bottom),
                ["cells"] = new JsonArray(ordered.Select(cell => (JsonNode)new JsonArray(cell.X, cell.Y)).ToArray())
            };
            bestCount = ordered.Count;
            bestHasExit = hasExit;
            if (bestCount == 1 && (target != null || bestHasExit)) break;
        }
        return best;
    }

    static async Task<JsonObject> BuildBridge(JsonObject args, CancellationToken token)
    {
        var allowed = args["clear_tile_types"]?.AsArray().Select(type => type.GetValue<int>()).ToHashSet();
        var segment = args.DeepClone().AsObject();
        var cleared = new JsonArray();
        int placed = 0, already = 0;
        int from = Int(args, "from_x"), to = Int(args, "to_x"), row = Int(args, "y");
        while (true)
        {
            var attemptedEntries = new HashSet<int>();
            var result = await NativeAgent.OnMain(() => StartBridgeSegment(segment, attemptedEntries), token);
            while (result["approach"] is JsonObject entry)
            {
                attemptedEntries.Add(Int(entry, "x"));
                var arrival = await NavigateTreasure(entry, token);
                result = await NativeAgent.OnMain(() => StartBridgeSegment(segment, attemptedEntries,
                    requireAnotherEntry: !Bool(arrival, "done")), token);
                if (Text(result, "error") == "bridge_entry_not_reached")
                {
                    result["last_entry"] = entry.DeepClone();
                    result["navigation"] = arrival;
                }
            }
            if (Bool(result, "accepted")) result = await Wait("/bridge_status", "running", "/bridge_stop", 0, token);
            bool canClear = allowed is { Count: > 0 };
            int covered = Int(result, "placed") + Int(result, "already_there");
            int start = Int(segment, "from_x");
            bool reposition = Text(result, "reason") == "bridge_footing_changed"
                && covered > 0 && covered <= Math.Abs((long)to - start);
            if (!canClear && !reposition && start == from) return result;
            placed += Int(result, "placed");
            already += Int(result, "already_there");
            result["placed"] = placed; result["already_there"] = already;
            result["wanted"] = Math.Abs((long)from - to) + 1;
            result["cleared"] = cleared.DeepClone();
            if (reposition)
            {
                segment["from_x"] = start + Math.Sign(to - start) * covered;
                continue;
            }
            if (!canClear || Text(result, "outcome") != "blocked" || Text(result, "reason") is not ("occupied" or "bridge_cell_unavailable")
                || result["target_cell"] is not JsonArray { Count: 2 } cell || cell[1].GetValue<int>() != row)
                return result;
            int x = cell[0].GetValue<int>();
            if (x < Math.Min(from, to) || x > Math.Max(from, to)
                || cleared.Any(previous => previous["x"].GetValue<int>() == x)) return result;

            var target = await NativeAgent.OnMain(() =>
            {
                var tile = Main.tile[x, row];
                int type = tile.TileType, tx = x, ty = row;
                if (!tile.HasUnactuatedTile || !allowed.Contains(type)
                    || Control.CheckAt(ControlBehavior.Placement, x, row) != null
                    || Control.CheckAt(ControlBehavior.Mining, x, row) != null
                    || Predicates.IsLava(x, row) || TileID.Sets.Falling[type]) return (Valid: false, X: tx, Y: ty, Type: type);
                if (TileID.Sets.IsATreeTrunk[type])
                {
                    if (!ItemUseCoordinator.TrySnapTree(ref tx, ref ty) || Main.tile[tx, ty].TileType != type
                        || Control.CheckAt(ControlBehavior.Mining, tx, ty) != null)
                        return (Valid: false, X: tx, Y: ty, Type: type);
                }
                else if (Main.tileFrameImportant[type] || !WorldGen.CanKillTile(x, row)
                    || !Main.LocalPlayer.inventory.Take(50).Any(item => item.pick > 0 && Reach.CanMine(Main.LocalPlayer, x, row, item)))
                    return (Valid: false, X: tx, Y: ty, Type: type);
                bool valid = LavaSafety.CanMine(tx, ty);
                return (Valid: valid, X: tx, Y: ty, Type: type);
            }, token);
            if (!target.Valid) return result;
            var removed = await CollectTarget(target.X, target.Y, token, nonSolidOnly: false);
            bool open = await NativeAgent.OnMain(() => !Main.tile[x, row].HasUnactuatedTile, token);
            if (!open)
            {
                result["clearance"] = removed;
                return result;
            }
            cleared.Add(new JsonObject { ["x"] = x, ["y"] = row, ["tile_type"] = target.Type,
                ["tool_target"] = new JsonArray(target.X, target.Y) });
            segment["from_x"] = x;
        }
    }

    static JsonObject StartBridgeSegment(JsonObject args, HashSet<int> attemptedEntries, bool requireAnotherEntry = false)
    {
        int from = Int(args, "from_x"), to = Int(args, "to_x"), row = Int(args, "y"), itemType = Int(args, "item_type");
        if (!WorldGen.InWorld(from, row, 1) || !WorldGen.InWorld(to, row, 1) || Math.Abs(to - from) >= 512)
            return new JsonObject { ["error"] = "invalid_bridge_segment" };
        if (BridgeBuilder.IsRunning) return new JsonObject { ["error"] = "bridge_busy" };
        int slot = PlaceAction.FindSlotById(itemType);
        if (slot < 0) return new JsonObject { ["error"] = "bridge_material_unavailable" };
        int tile = Main.LocalPlayer.inventory[slot].createTile;
        if (tile < 0 || !Main.tileSolid[tile] || Terraria.ID.TileID.Sets.TouchDamageHot[tile]
            || Terraria.ID.TileID.Sets.Falling[tile] || Main.tileFrameImportant[tile] && !Main.tileSolidTop[tile])
            return new JsonObject { ["error"] = "bridge_material_not_safe_support", ["item_type"] = itemType };
        var player = Main.LocalPlayer;
        int direction = from <= to ? 1 : -1;
        int wanted = Math.Abs(to - from) + 1;
        int already = 0;
        int first = from;
        for (; already < wanted; already++, first += direction)
        {
            var existing = Main.tile[first, row];
            if (!existing.HasUnactuatedTile || existing.TileType != tile) break;
        }
        if (already == wanted || ItemUseCoordinator.PlatformPlacementBlocker(player.inventory[slot], first, row) == "no_anchor")
        {
            bool complete = already == wanted;
            if (!complete) DiagLog.Write($"[bridge] preflight no_anchor at ({first},{row}) before approach");
            return new JsonObject { ["outcome"] = complete ? "done" : "blocked", ["running"] = false, ["phase"] = "done",
                ["item"] = itemType.ToString(), ["dir"] = direction, ["placed"] = 0, ["already_there"] = already,
                ["wanted"] = wanted, ["reason"] = complete ? "" : "no_anchor", ["target_cell"] = new JsonArray(first, row),
                ["origin"] = new JsonArray(ActExecutor.OriginCx(player), ActExecutor.OriginCy(player)),
                ["on_ground"] = player.velocity.Y == 0f, ["vel_x"] = player.velocity.X };
        }
        if (requireAnotherEntry || ActExecutor.OriginCy(player) != row - 1)
        {
            int? entry = Enumerable.Range(-3, 7).Select(dx => from + dx).Where(x =>
                !attemptedEntries.Contains(x) && WorldGen.InWorld(x, row, 4) && Predicates.CanStand(x, row - 1)
                && !Predicates.IsLava(x, row) && Control.CheckAt(ControlBehavior.Navigation, x, row - 1) == null)
                .OrderBy(x => Math.Abs(x - ActExecutor.OriginCx(player))).Select(x => (int?)x).FirstOrDefault();
            if (entry is int x)
                return new JsonObject { ["approach"] = new JsonObject { ["x"] = x, ["y"] = row - 1, ["mode"] = "stand" } };
            return new JsonObject { ["error"] = "bridge_entry_not_reached", ["required_stand_row"] = row - 1,
                ["current_stand_row"] = ActExecutor.OriginCy(player), ["attempted_entries"] = attemptedEntries.Count };
        }
        bool started = BridgeBuilder.Start(itemType.ToString(), to < from ? "left" : "right", Math.Abs(to - from) + 1,
            from, row, out string reason, exactSegment: true);
        return started ? new JsonObject { ["accepted"] = true }
            : new JsonObject { ["error"] = "bridge_start_rejected", ["reason"] = reason };
    }

    static async Task<JsonObject> Place(JsonObject args, CancellationToken token)
    {
        string protectAction = Bool(args, "preserve_for_action") ? Actions.ActiveHandle : null;
        bool local = Bool(args, "local");
        bool cover = local && Bool(args, "combat_cover");
        if (local && (args["x"] == null || args["y"] == null)) throw new ArgumentException("local放置需要明确世界格坐标x/y。");
        int count = Math.Clamp(Int(args, "n", 1), 1, 200);
        int placed = 0;
        var cells = new JsonArray();
        for (int i = 0; i < count; i++)
        {
            var payload = new JsonObject { ["item"] = Text(args, "item") };
            if (args["x"] != null && args["y"] != null)
                payload["world"] = new JsonArray(Int(args, "x") + i * Int(args, "step_x"), Int(args, "y") + i * Int(args, "step_y"));
            var result = await NativeAgent.OnMain(() =>
            {
                if (cover && payload["world"] is JsonArray cell)
                {
                    int x = cell[0].GetValue<int>(), y = cell[1].GetValue<int>();
                    string error = TacticalCoverProtected(x, y) ? "cover_cell_protected_housing"
                        : TerrainInspection.CoverCellOccupied(TerrainInspection.CoverOccupants(), x, y) ? "cover_cell_actor_overlap" : null;
                    if (error != null)
                        return new JsonObject { ["error"] = error, ["outcome"] = "blocked", ["world"] = cell.DeepClone(), ["verified"] = false };
                }
                if (local && payload["world"] is JsonArray target
                    && PlaceAction.BlockedByStationaryActor(Text(payload, "item"), target[0].GetValue<int>(), target[1].GetValue<int>()))
                    return new JsonObject { ["error"] = "placement_player_overlap", ["outcome"] = "blocked", ["reason"] = "player_overlap",
                        ["world"] = target.DeepClone(), ["stopped_at"] = target.DeepClone(), ["verified"] = false,
                        ["detail"] = "The stationary player overlaps the target. Move clear and retry the same cell." };
                return CallOnMain(local ? "/place_at" : "/place_anywhere", payload, token);
            }, token);
            var placement = (JsonObject)result.DeepClone();
            var progress = new NavigationProgress();
            if (!Rejected(result)) result = await Wait(local ? "/place_at_status" : "/place_anywhere_status", "running",
                local ? "/place_at_stop" : "/place_anywhere_stop", local ? 0 : 120, token,
                local ? null : elapsed => NativeAgent.OnMain(() => PlacementProgress(progress, elapsed, placement), token),
                new JsonObject { ["tool"] = "place_at", ["args"] = args.DeepClone() },
                restart: local ? null : async ct =>
                {
                    var resumed = await Call("/place_anywhere", new JsonObject { ["item"] = payload["item"]?.DeepClone(),
                        ["world"] = placement["world"]?.DeepClone() }, ct);
                    if (Rejected(resumed)) throw new InvalidOperationException(resumed.ToJsonString());
                    progress = new NavigationProgress();
                });
            if (local)
            {
                placement["world"] = payload["world"]?.DeepClone();
                placement["expected_tile"] = result["cells"]?.AsArray().FirstOrDefault()?["type"]?.DeepClone();
                placement["expected_wall"] = result["cells"]?.AsArray().FirstOrDefault()?["wall_type"]?.DeepClone();
            }
            if (Text(result, "error") == "placement_no_progress")
                await NativeAgent.OnMain(() => { StopInputs(preserveAttack: Actions.HasAttack); return true; }, token);
            if (Text(result, "outcome") == "done")
                result = await NativeAgent.OnMain(() =>
                {
                    int x = placement["world"]?[0]?.GetValue<int>() ?? -1, y = placement["world"]?[1]?.GetValue<int>() ?? -1;
                    int expectedTile = Int(placement, "expected_tile", -1), expectedWall = Int(placement, "expected_wall", -1);
                    bool inWorld = x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;
                    bool verified = inWorld && (expectedTile >= 0 && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == expectedTile
                        || expectedWall > 0 && Main.tile[x, y].WallType == expectedWall);
                    result["world"] = placement["world"]?.DeepClone(); result["verified"] = verified;
                    if (verified && expectedTile >= 0 && protectAction != null && Actions.Summary().Any(a =>
                        a["handle"]?.ToString() == protectAction && a["status"]?.ToString() is "running" or "paused"))
                        result["mining_protection"] = Control.Deny(new[] { ControlBehavior.Mining }, ControlLifetime.Action,
                            protectAction, "Preserve verified construction during its current action", (x, y, 1, 1));
                    if (!verified)
                    {
                        bool occupied = inWorld && Main.tile[x, y].HasTile;
                        result["outcome"] = "stuck";
                        result["error"] = occupied ? "placement_target_occupied" : "placement_not_verified";
                        result["expected_tile"] = expectedTile; result["expected_wall"] = expectedWall;
                        result["actual_tile"] = occupied ? new JsonObject { ["type"] = (int)Main.tile[x, y].TileType,
                            ["frame_x"] = (int)Main.tile[x, y].TileFrameX, ["frame_y"] = (int)Main.tile[x, y].TileFrameY,
                            ["solid"] = Main.tileSolid[Main.tile[x, y].TileType] } : null;
                        result["actual_wall"] = inWorld ? Main.tile[x, y].WallType : -1;
                        result["detail"] = occupied ? "目标格已有其他方块或物件，actual_tile记录现场；按建造方案处理占位物或改选坐标后继续。"
                            : "放置执行器已结束，目标格尚未出现所需方块；结合实际坐标及地形重新检查。";
                    }
                    return result;
                }, token);
            cells.Add(result);
            if (Text(result, "outcome") != "done") break;
            placed++;
        }
        var response = new JsonObject { ["ok"] = placed == count, ["outcome"] = placed == count ? "done" : placed > 0 ? "partial" : "stuck",
            ["placed"] = placed, ["wanted"] = count, ["cells"] = cells };
        if (placed != count && cells.LastOrDefault() is JsonObject failed)
        {
            string reason = Text(failed, "reason");
            if (string.IsNullOrEmpty(reason)) reason = Text(failed, "error");
            if (!string.IsNullOrEmpty(reason)) response["reason"] = reason;
            if ((failed["stopped_at"] ?? failed["world"]) is JsonNode target) response["stopped_at"] = target.DeepClone();
            else if (args["x"] != null && args["y"] != null)
                response["stopped_at"] = new JsonArray(Int(args, "x") + placed * Int(args, "step_x"), Int(args, "y") + placed * Int(args, "step_y"));
            if (cover && failed["error"] is JsonNode error) response["error"] = error.DeepClone();
        }
        return response;
    }

    internal static JsonObject PlacementProgress(NavigationProgress progress, double elapsed, JsonObject placement)
    {
        var p = Main.LocalPlayer;
        int px = (int)p.Center.X / 16, py = (int)p.Center.Y / 16;
        var terrain = new Dictionary<int, long>();
        for (int x = px - 4; x <= px + 4; x++)
        for (int y = py - 4; y <= py + 4; y++)
            if (WorldGen.InWorld(x, y))
            {
                var tile = Main.tile[x, y];
                terrain[x * Main.maxTilesY + y] = ((long)tile.WallType << 24)
                    + (tile.HasTile ? 1L + ((long)tile.TileType << 8) + ((long)tile.Slope << 4) + (tile.IsHalfBlock ? 2 : 0) : 0);
            }
        int gx = placement["world"]?[0]?.GetValue<int>() ?? px, gy = placement["world"]?[1]?.GetValue<int>() ?? py;
        double distance = Math.Abs(p.Center.X - gx * 16) + Math.Abs(p.Center.Y - gy * 16);
        var stalled = progress.Observe(elapsed, p.position.X, p.position.Y, distance, terrain,
            RecedingNav.Active && !RecedingNav.FieldReady);
        if (stalled != null)
        {
            stalled["error"] = "placement_no_progress";
            stalled["target"] = placement.DeepClone();
        }
        return stalled;
    }

    static async Task<JsonObject> MineVein(JsonObject args, CancellationToken token)
    {
        string name = Text(args, "name");
        int wanted = Int(args, "count", 1);
        if (wanted is < 1 or > 9999) throw new ArgumentException("count需要1..9999。");
        var source = await NativeAgent.OnMain(() =>
        {
            var catalog = TileCatalog(name);
            var exact = catalog["matches"].AsArray().Where(match => Bool(match.AsObject(), "exact")).ToArray();
            if (catalog["truncated"]?.GetValue<bool>() == true || exact.Select(match => Int(match.AsObject(), "type")).Distinct().Count() != 1)
                return new JsonObject { ["error"] = "ambiguous_tile_name", ["name_candidates"] = catalog["matches"].DeepClone() };
            int tile = Int(exact[0].AsObject(), "type");
            var items = Terraria.ID.ContentSamples.ItemsByType.Values.Where(item => item.createTile == tile).ToArray();
            if (args["item_type"] == null && items.Length != 1)
                return new JsonObject { ["error"] = "item_type_required", ["tile_type"] = tile,
                    ["item_candidates"] = new JsonArray(items.Select(item => (JsonNode)new JsonObject { ["type"] = item.type, ["name"] = item.Name }).ToArray()) };
            int type = args["item_type"] == null ? items[0].type : Int(args, "item_type");
            return new JsonObject { ["item_type"] = type, ["tile_name"] = exact[0]["internal"].DeepClone(),
                ["item_inference"] = args["item_type"] == null ? "unique_placing_item" : "caller" };
        }, token);
        if (source["error"] != null) return source;
        var targets = new[] { new GatherTarget(Int(source, "item_type"), wanted,
            new[] { Text(source, "tile_name") }, Array.Empty<int>()) };
        var gathered = await Gather.Run(targets, 0, new GameGather(targets), token);
        gathered["requested_count"] = wanted;
        gathered["item_inference"] = source["item_inference"].DeepClone();
        return gathered;
    }

    internal static async Task<string> ReadWiki(string name, JsonObject args, CancellationToken token, HttpClient client = null)
    {
        bool search = name == "wiki_search";
        async Task<JsonNode> Fetch(string query)
        {
            token.ThrowIfCancellationRequested();
            lock (wikiResponses)
                if (wikiResponses.TryGetValue(query, out var cached) && Stopwatch.GetElapsedTime(cached.FetchedAt).TotalMinutes < 5)
                    return JsonNode.Parse(cached.Text);
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://terraria.wiki.gg/api.php?format=json&" + query);
            request.Headers.UserAgent.ParseAdd("TerraBlind/1.0");
            using var response = await (client ?? Wiki).SendAsync(request, token);
            response.EnsureSuccessStatusCode();
            string text = await response.Content.ReadAsStringAsync(token);
            var data = JsonNode.Parse(text);
            if (text.Length <= 512_000 && (data?["query"]?["search"] is JsonArray || data?["parse"]?["text"]?["*"] != null))
                lock (wikiResponses)
                {
                    if (wikiResponses.Count >= 32 && !wikiResponses.ContainsKey(query))
                        wikiResponses.Remove(wikiResponses.MinBy(pair => pair.Value.FetchedAt).Key);
                    wikiResponses[query] = (Stopwatch.GetTimestamp(), text);
                }
            return data;
        }

        if (search)
        {
            var matches = await Fetch("action=query&list=search&srsearch=" + Uri.EscapeDataString(Text(args, "query")) + "&srlimit=5");
            return (matches?["query"]?["search"] ?? matches).ToJsonString();
        }

        string title = Text(args, "title");
        string requestedSection = Text(args, "section").Trim();
        int offset = Int(args, "offset");
        const string parse = "action=parse&disablelimitreport=1&redirects=1";
        string pageQuery = "&page=" + Uri.EscapeDataString(title);
        string articleQuery = parse + "&prop=text%7Csections%7Crevid" + pageQuery;
        var article = (await Fetch(articleQuery))?["parse"];
        string html = article?["text"]?["*"]?.GetValue<string>();
        if (html == null) return new JsonObject { ["error"] = "wiki_not_found", ["title"] = title }.ToJsonString();
        var sections = (article["sections"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
            .Where(entry => entry["index"] != null)
            .Select(entry => new JsonObject
            {
                ["index"] = entry["index"].ToString(),
                ["title"] = WikiPlainText(entry["line"]?.ToString() ?? "").Trim(),
                ["anchor"] = entry["anchor"]?.DeepClone()
            }).ToArray();
        const int sectionLimit = 32;
        JsonArray SectionList(IEnumerable<JsonObject> entries) => new(entries.Take(sectionLimit)
            .Select(entry => entry.DeepClone()).ToArray());
        JsonObject section = null;
        if (requestedSection.Length > 0)
        {
            var matching = sections.Where(entry => string.Equals(entry["index"].ToString(), requestedSection, StringComparison.Ordinal)).ToArray();
            if (matching.Length == 0)
                matching = sections.Where(entry => string.Equals(entry["title"].ToString(), requestedSection, StringComparison.OrdinalIgnoreCase)
                    || string.Equals(entry["anchor"]?.ToString(), requestedSection, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (matching.Length != 1)
                return new JsonObject { ["error"] = matching.Length == 0 ? "wiki_section_not_found" : "wiki_section_ambiguous",
                    ["title"] = title, ["requested_section"] = requestedSection,
                    ["sections"] = SectionList(matching.Length == 0 ? sections : matching) }.ToJsonString();
            section = matching[0];
            string sectionQuery = parse + "&prop=text%7Crevid" + pageQuery + "&section=" + Uri.EscapeDataString(section["index"].ToString());
            var content = (await Fetch(sectionQuery))?["parse"];
            html = content?["text"]?["*"]?.GetValue<string>();
            if (html == null)
                return new JsonObject { ["error"] = "wiki_section_unavailable", ["title"] = title, ["section"] = section.DeepClone() }.ToJsonString();
            if (article["revid"] != null && content["revid"] != null && !JsonNode.DeepEquals(article["revid"], content["revid"]))
            {
                lock (wikiResponses)
                {
                    wikiResponses.Remove(articleQuery);
                    wikiResponses.Remove(sectionQuery);
                }
                return new JsonObject { ["error"] = "wiki_revision_changed", ["title"] = title, ["section"] = section.DeepClone() }.ToJsonString();
            }
        }
        var page = WikiPage(title, html, offset);
        string canonicalTitle = article["title"]?.ToString() ?? title;
        page["url"] = "https://terraria.wiki.gg/wiki/" + Uri.EscapeDataString(canonicalTitle.Replace(' ', '_'))
            + (section?["anchor"] is JsonValue anchor ? "#" + Uri.EscapeDataString(anchor.ToString()) : "");
        page["revision"] = article["revid"]?.DeepClone();
        page["section"] = section?.DeepClone();
        page["sections"] = SectionList(sections);
        page["sections_truncated"] = sections.Length > sectionLimit;
        if (offset == 0 && page["error"] == null) await ObserveWikiTiles(page, token);
        return page.ToJsonString();
    }

    internal static async Task<JsonObject> ObserveWikiTiles(JsonObject page, CancellationToken token)
    {
        var listed = page["listed_ids"].AsArray().Where(id => Text(id.AsObject(), "kind") == "tile")
            .GroupBy(id => id["type"].GetValue<int>()).Select(group => group.First()).ToArray();
        if (listed.Length == 0) return page;
        var area = await NativeAgent.OnMain(() =>
        {
            int x = Math.Max(0, (int)Main.LocalPlayer.Center.X / 16 - 60);
            int y = Math.Max(0, (int)Main.LocalPlayer.Center.Y / 16 - 60);
            return new GatherArea(x, y, Math.Min(120, Main.maxTilesX - x), Math.Min(120, Main.maxTilesY - y));
        }, token);
        var observations = new JsonArray();
        foreach (var id in listed.Take(4))
        {
            var match = id["catalog_matches"].AsArray().FirstOrDefault();
            if (match == null) continue;
            var found = await FindTiles(new JsonObject { ["name"] = match["internal"].DeepClone(),
                ["n"] = 3, ["source_area"] = area.Snapshot() }, token);
            observations.Add(new JsonObject { ["wiki_tile_id"] = id["type"].DeepClone(),
                ["wiki_style"] = id["wiki_style"]?.DeepClone(), ["observed"] = found });
        }
        page["nearby_listed_tiles"] = observations;
        page["nearby_listed_tiles_truncated"] = listed.Length > 4;
        page["nearby_listed_tiles_detail"] = "按本页明确列出的Tile ID查询玩家附近120×120格，不从正文中的生长基底猜来源。variants包含每种现场帧的最近样本及自身发光emission，可结合正文描述选择；wiki_style不直接转成frame。空结果仅表示这个局部没有匹配。仅观察，未采集，不证明掉落或安全可达。";
        var lines = new List<string> { "【当前游戏现场，非Wiki原文】以下仅为本页明确列出类型的附近候选，不证明掉落或可达；格坐标。每类最多展示8种变体，发光样本优先；完整列表见nearby_listed_tiles。" };
        foreach (var observation in observations)
        {
            var found = observation["observed"];
            lines.Add($"TileID={observation["wiki_tile_id"]} {found["resolved_name"]}，本区域匹配={found["total_matches"]}。");
            foreach (var variant in (found["variants"] as JsonArray ?? new JsonArray())
                .OrderByDescending(v => v["nearest"]?["emission"]?["emits_light"]?.GetValue<bool>() == true).Take(8))
            {
                var cell = variant["nearest"];
                lines.Add($"({cell["x"]},{cell["y"]}) frame=({cell["frame_x"]},{cell["frame_y"]}) emission={cell["emission"]?.ToJsonString()}。");
            }
        }
        page["text"] = string.Join("\n", lines) + "\n【Wiki正文】\n" + page["text"]?.GetValue<string>();
        return page;
    }

    static string WikiPlainText(string value) => System.Net.WebUtility.HtmlDecode(
        System.Text.RegularExpressions.Regex.Replace(value, "<[^>]+>", " "));

    internal static JsonObject WikiPage(string title, string html, int offset = 0)
    {
        string plain = WikiPlainText(html);
        if (offset < 0 || offset > plain.Length || offset < plain.Length && char.IsLowSurrogate(plain[offset]))
            return new JsonObject { ["title"] = title, ["error"] = "wiki_offset_out_of_range", ["text_length"] = plain.Length };
        int end = offset + Math.Min(plain.Length - offset, 6000);
        if (end < plain.Length && char.IsLowSurrogate(plain[end])) end--;
        var ids = new JsonArray();
        int total = 0;
        foreach (System.Text.RegularExpressions.Match entry in System.Text.RegularExpressions.Regex.Matches(html, @"<li\b[^>]*>(.*?)</li>", System.Text.RegularExpressions.RegexOptions.Singleline))
        {
            string label = System.Text.RegularExpressions.Regex.Replace(WikiPlainText(entry.Groups[1].Value), @"\s+", " ").Trim();
            var match = System.Text.RegularExpressions.Regex.Match(label, @"^Internal (Item|Tile|NPC|Projectile) ID\s*:\s*(\d+)(?:\s*\((\d+)\))?$");
            if (!match.Success || !int.TryParse(match.Groups[2].Value, out int type)) continue;
            int? style = null;
            if (match.Groups[3].Success)
            {
                if (!int.TryParse(match.Groups[3].Value, out int parsedStyle)) continue;
                style = parsedStyle;
            }
            if (++total > 32) continue;
            string kind = match.Groups[1].Value.ToLowerInvariant();
            Type constants = kind switch { "item" => typeof(Terraria.ID.ItemID), "tile" => typeof(Terraria.ID.TileID),
                "npc" => typeof(Terraria.ID.NPCID), _ => typeof(Terraria.ID.ProjectileID) };
            ids.Add(new JsonObject { ["kind"] = kind, ["type"] = type,
                ["catalog_matches"] = AgentCatalog.Query(constants, type.ToString())["matches"].DeepClone(),
                ["wiki_style"] = style, ["label"] = label });
        }
        return new JsonObject { ["title"] = title, ["listed_ids"] = ids, ["listed_ids_truncated"] = total > 32,
            ["listed_ids_detail"] = "仅提取页面明确列出的Internal ID，catalog_matches是本机原版编号目录对应名称，不是运行时掉落验证；wiki_style不是frame_x/frame_y。来源条件仍需阅读正文，变体需现场查证。未匹配的格式不会猜测，空列表不证明没有编号。",
            ["text"] = plain[offset..end], ["offset"] = offset, ["text_length"] = plain.Length,
            ["text_truncated"] = end < plain.Length, ["next_offset"] = end < plain.Length ? end : null };
    }
}

internal sealed class AgentContext
{
    internal static JsonArray NoteFields() => new("player", "world", "permanent_max_health", "agent", "other_players",
        "task_plan", "action_tasks", "inventory_slots", "ammo_slots", "equipment_slots", "last_damage", "opportunities");

    internal static JsonObject WorkNote(JsonObject state)
    {
        var note = new JsonObject
        {
            ["snapshot_tick"] = (state["snapshot_tick"] ?? state["tick"])?.DeepClone(),
            ["world"] = state["world"]?.DeepClone(),
            ["player"] = Pick(state["player"], "hp", "max_hp", "dead", "mana", "defense", "pos", "biome",
                "in_liquid", "breath", "max_breath", "suffocating", "potion_delay_ticks"),
            ["permanent_max_health"] = state["permanent_max_health"]?.DeepClone(),
            ["agent"] = Pick(state["agent"], "player_id", "instruction_player_id", "auto_attack", "auto_dodge",
                "pvp_target", "bot_inbox_unread", "status")
        };
        if (state["task_plan"] is JsonObject plan)
        {
            var progress = Pick(plan, "mode", "revision", "status", "current_step", "ready_steps");
            if (plan["steps"] is JsonArray steps)
                progress["steps"] = new JsonArray(steps.Select(s => (JsonNode)Pick(s, "id", "description", "status")).ToArray());
            note["task_plan"] = progress;
        }
        if (state["action_tasks"] is JsonArray actions)
        {
            var live = actions.Where(a => a["status"]?.ToString() is "running" or "queued" or "paused").ToArray();
            var current = live.Length > 0 ? live : actions.TakeLast(1);
            note["action_tasks"] = new JsonArray(current.Select(a =>
            {
                var action = Pick(a, "handle", "tool", "status", "task_node", "after_handle");
                if (a["args"] is JsonObject args) action["args"] = Pick(args, "x", "y", "target", "type", "count", "slot");
                if (a["result"] is JsonObject result) action["result"] = Pick(result, "done", "status", "reason", "error");
                return (JsonNode)action;
            }).ToArray());
        }
        if (state["inventory_slots"] is JsonArray bag)
            note["bag_slot_type_stack_name"] = new JsonArray(bag.Where(s => s["type"]?.GetValue<int>() > 0)
                .Select(s => (JsonNode)new JsonArray(s["slot"]?.DeepClone(), s["type"].DeepClone(),
                    s["stack"]?.DeepClone(), s["name"]?.DeepClone())).ToArray());
        if (state["equipment_slots"] is JsonArray equipment)
            note["equipment_slots"] = new JsonArray(equipment.Where(s => s["type"]?.GetValue<int>() > 0)
                .Select(s => (JsonNode)Pick(s, "slot", "kind", "type", "name")).ToArray());
        if (state["ammo_slots"] is JsonObject { Count: > 0 } ammo) note["ammo_slots"] = ammo.DeepClone();
        if (state["other_players"] is JsonArray { Count: > 0 } players)
            note["other_players"] = new JsonArray(players.Select(p => (JsonNode)Pick(p, "id", "name", "hp", "dead", "pos", "team", "pvp", "hosted_bot")).ToArray());
        if (state["last_damage"] is JsonObject damage)
            note["last_damage"] = Pick(damage, "tick", "damage", "npc_type", "projectile_type");
        if (state["opportunities"] is JsonArray { Count: > 0 } opportunities)
        {
            note["opportunity_count"] = opportunities.Count;
            note["selected"] = new JsonArray(opportunities.Where(o => o["status"]?.ToString() is "take" or "executing")
                .Select(o => (JsonNode)Pick(o, "name", "x", "y", "status", "reason")).ToArray());
        }
        return note;
    }

    internal static void BriefReviews(JsonArray reviews)
    {
        foreach (var review in reviews.OfType<JsonObject>())
        {
            if (review["kind"]?.ToString() != "tactical_review" || review["evidence"] is not JsonObject evidence
                || evidence["observed"] is not JsonObject observed || observed["tick"] == null) continue;
            if (observed["choice"] != null)
                evidence["observed"] = Pick(observed, "tick", "choice", "request_id", "outcome", "reason");
            evidence["historical_detail"] = $"触发时记录，非当前现场。原始证据用get_state({{fields:['watch_event/{review["id"]}']}})。";
        }
    }

    JsonObject previous;
    internal void Reset() => previous = null;

    static JsonObject Pick(JsonNode value, params string[] fields)
    {
        var result = new JsonObject();
        foreach (string field in fields)
            if (value?[field] != null) result[field] = value[field].DeepClone();
        return result;
    }

    static JsonObject Index(IEnumerable<JsonNode> items, string key)
    {
        var result = new JsonObject();
        foreach (var item in items) result[item[key].ToString()] = item.DeepClone();
        return result;
    }

    static JsonObject Changes(JsonObject current, JsonObject previous, string path, JsonArray removed)
    {
        var result = new JsonObject();
        string Path(string key) => path + "/" + key.Replace("~", "~0").Replace("/", "~1");
        foreach (var field in current)
        {
            if (previous.TryGetPropertyValue(field.Key, out var before) && JsonNode.DeepEquals(before, field.Value)) continue;
            if (field.Value is JsonObject nested && before is JsonObject old)
            {
                var changed = Changes(nested, old, Path(field.Key), removed);
                if (changed.Count > 0) result[field.Key] = changed;
            }
            else result[field.Key] = field.Value?.DeepClone();
        }
        foreach (var field in previous.Where(field => !current.ContainsKey(field.Key))) removed.Add(Path(field.Key));
        return result;
    }

    internal JsonObject Capture(JsonObject state)
    {
        var current = (JsonObject)state.DeepClone();
        foreach (string field in new[] { "equipment", "camera", "tiles", "objects", "detected_tiles", "available_recipes", "codex_goal" })
            current.Remove(field);
        if (state["inventory_slots"] is JsonArray inventory)
            current["inventory_slots"] = Index(inventory.Where(item => item["type"]?.GetValue<int>() > 0), "slot");
        if (current["terrain"]?["near_body_tiles"] is JsonArray { Count: > 1 } tiles)
        {
            var shared = new JsonObject();
            foreach (var field in tiles[0].AsObject().ToArray())
            {
                if (field.Key is "x" or "y" or "type" || field.Value == null
                    || !tiles.All(tile => JsonNode.DeepEquals(tile[field.Key], field.Value))) continue;
                shared[field.Key] = field.Value.DeepClone();
                foreach (var tile in tiles) tile.AsObject().Remove(field.Key);
            }
            if (shared.Count > 0) current["terrain"]["common_to_all_near_body_tiles"] = shared;
        }
        foreach (string field in new[] { "town_npcs", "enemies" })
            if (state[field] is JsonArray entities) current[field] = Index(entities, "who");
        if (state["combat"]?["active"]?.GetValue<bool>() == false)
            current["combat"] = Pick(state["combat"], "session", "active", "outcome", "directive", "target", "until_stopped");
        if (state["task_plan"] is JsonObject plan)
        {
            var brief = Pick(plan, "status", "mode", "revision", "progress_revision", "current_step", "ready_steps");
            brief["steps"] = new JsonArray((plan["steps"] as JsonArray ?? new JsonArray()).Select(step =>
            {
                var item = Pick(step, "id", "description", "status", "depends_on", "conditions", "workflow");
                item["script_present"] = !string.IsNullOrWhiteSpace(step["script"]?.ToString());
                item["on_failure_present"] = !string.IsNullOrWhiteSpace(step["on_failure"]?.ToString());
                return (JsonNode)item;
            }).ToArray());
            current["task_plan"] = brief;
        }
        if (state["script_workflows"] is JsonObject workflows)
        {
            var brief = new JsonObject();
            foreach (var workflow in workflows)
            {
                var item = Pick(workflow.Value, "revision", "segment", "running", "last_error", "blocked_checkpoint");
                item["steps"] = new JsonArray((workflow.Value?["steps"] as JsonArray ?? new JsonArray())
                    .Select(step => (JsonNode)Pick(step, "id", "status")).ToArray());
                item["detail_tool"] = "script_progress";
                brief[workflow.Key] = item;
            }
            current["script_workflows"] = brief;
        }
        if (state["action_tasks"] is JsonArray actions)
        {
            var live = actions.Where(action => action["status"]?.ToString() is "running" or "paused" or "queued").ToArray();
            current["action_tasks"] = Index((live.Length > 0 ? live : actions.TakeLast(1)).Select(action =>
            {
                var item = Pick(action, "handle", "tool", "status", "attempt", "task_node", "after_handle", "result");
                if (action["args"] is JsonObject args)
                {
                    item["args"] = args.DeepClone();
                    item["args"].AsObject().Remove("code");
                }
                return (JsonNode)item;
            }), "handle");
        }
        if (state["watch"] is JsonObject watch)
            current["watch"] = Pick(watch, "pending_count", "events", "passive_events", "radius", "health_below");
        var removed = new JsonArray();
        var result = new JsonObject { ["mode"] = previous == null ? "snapshot" : "delta", ["format"] = "host_state_v2",
            ["state"] = previous == null ? current.DeepClone() : Changes(current, previous, "", removed), ["removed"] = removed };
        if (previous == null)
            result["detail"] = "自动现场state递归合并对象，数组整体替换，null表示清空值；removed按JSON Pointer删除路径，~1还原/，~0还原~。inventory_slots按slot、town_npcs/enemies按who、action_tasks按handle索引。get_state仍返回原始数组。完整现场用get_state，动作详情用action_query，脚本进度用script_progress。";
        previous = current;
        return result;
    }
}
