using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class CombatForecast : ModSystem
{
    readonly record struct PreviewProjectile(int Type, Vector2 Center, Vector2 Velocity, Vector2 Acceleration,
        Point Size, int RemainingFrames, int Damage);

    sealed record Forecast(long Id, long Tick, JsonObject Snapshot, JsonObject Scene, int[] Prefix,
        JsonObject Destination, Task<JsonObject> Work, JsonObject Anchor = null, int HandoffFrames = 0);
    sealed record MovementReplay(long Tick, JsonObject Snapshot, JsonObject Start, JsonArray[] Inputs, JsonArray Results);
    sealed record ActReplay(long Tick, JsonObject Snapshot, JsonArray Frames, int[] Tiles);
    sealed class ActorState
    {
        public readonly Dictionary<long, Forecast> retained = new();
        public CancellationTokenSource lifetime = new();
        public Forecast pending;
        public Forecast ready;
        public Forecast prepared;
        public Forecast executing;
        public JsonObject executingMovement;
        public JsonObject executionAbort;
        public string context;
        public long sequence;
        public long lastAttempt;
        public long completionVersion;
        public int refreshing;
        public long reservedUntilTick;
        public JsonObject unavailable;
        public JsonObject deferredArgs;
        public long deferredTick;
        public readonly Queue<MovementReplay> movementReplays = new();
        public ActReplay actReplay;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static Dictionary<long, Forecast> retained => BotState.retained;
    static ref CancellationTokenSource lifetime => ref BotState.lifetime;
    static ref Forecast pending => ref BotState.pending;
    static ref Forecast ready => ref BotState.ready;
    static ref Forecast prepared => ref BotState.prepared;
    static ref Forecast executing => ref BotState.executing;
    static ref JsonObject executingMovement => ref BotState.executingMovement;
    static ref JsonObject executionAbort => ref BotState.executionAbort;
    static ref string context => ref BotState.context;
    static ref long sequence => ref BotState.sequence;
    static ref long lastAttempt => ref BotState.lastAttempt;
    static ref long completionVersion => ref BotState.completionVersion;
    internal static long CompletionVersion => Interlocked.Read(ref completionVersion);
    static ref int refreshing => ref BotState.refreshing;
    static ref long reservedUntilTick => ref BotState.reservedUntilTick;
    internal static bool ReservesRoutePrefix => (long)Main.GameUpdateCount < reservedUntilTick
        || prepared != null && (long)Main.GameUpdateCount - prepared.Tick
            < (prepared.HandoffFrames > 0 ? prepared.HandoffFrames : prepared.Prefix.Length);
    static ref JsonObject unavailable => ref BotState.unavailable;
    static ref JsonObject deferredArgs => ref BotState.deferredArgs;
    static ref long deferredTick => ref BotState.deferredTick;

    public override void OnWorldUnload() => Close();
    public override void Unload() => Close();
    static void Close()
    {
        if (executing != null && ActExecutor.IsActive && AgentTools.ControlSession.OwnsDirectMovement) ActExecutor.Stop();
        FightCoordinator.ClearContactEscape();
        executing = null; executingMovement = null; executionAbort = null;
        Reset();
    }
    public static void Reset()
    {
        lifetime.Cancel(); lifetime.Dispose(); lifetime = new();
        pending = ready = prepared = null; retained.Clear(); context = null; unavailable = deferredArgs = null; lastAttempt = 0;
        reservedUntilTick = 0;
        BotState.movementReplays.Clear();
        BotState.actReplay = null;
    }

    public override void PostUpdateEverything() => NativeAgent.RunForTaskActors(UpdateActor);

    static void UpdateActor()
    {
        if (Main.LocalPlayer.dead)
        {
            if (executing != null || context != null || deferredArgs != null) Close();
            return;
        }
        if (deferredArgs != null && pending == null && Volatile.Read(ref refreshing) == 0 && !ActExecutor.IsActive
            && Main.LocalPlayer.itemAnimation == 0 && Main.LocalPlayer.itemTime == 0)
        {
            var args = deferredArgs; deferredArgs = null; lastAttempt = 0;
            var result = Poll(args, AgentTools.CombatAssessment(args["radius"]?.GetValue<int>() ?? 25));
            DiagLog.Write("[combat_capture_deferred] wait_frames=" + ((long)Main.GameUpdateCount - deferredTick)
                + " status=" + result["status"]);
        }
        if (executing == null) return;
        if (!AgentTools.ControlSession.OwnsDirectMovement)
        { executing = null; executingMovement = null; return; }
        int index = checked((int)((long)Main.GameUpdateCount - executing.Tick)) - 1;
        var trace = executingMovement["trajectory"].AsArray();
        if (index < 0 || index >= trace.Count) return;
        var player = Main.LocalPlayer;
        var contact = LiveLethalContact(player, trace, index + 1);
        if (contact != null)
            FightCoordinator.PreserveContactEscape(player, contact["npc"].GetValue<int>(), contact["type"].GetValue<int>());
        string reason = "lethal_npc_contact", mismatch = null;
        if (contact == null && VanillaAsyncMovement.StateMatches(player, trace[index].AsObject(), true, out reason, out mismatch)
            && VanillaFrame.ContextMatches(executing.Snapshot, player, out reason, trace, firstFrame: index, frameCount: 6))
        {
            if (!ActExecutor.IsActive) { executing = null; executingMovement = null; }
            return;
        }
        executionAbort = new JsonObject { ["forecast_id"] = executing.Id,
            ["frame"] = index, ["reason"] = reason, ["difference"] = mismatch,
            ["observed"] = VanillaPrediction.Observe(player, false), ["expected"] = trace[index].DeepClone(),
            ["contact"] = contact };
        DiagLog.Write("[combat_candidate_abort] " + executionAbort.ToJsonString());
        ActExecutor.Stop(); executing = null; executingMovement = null;
    }

    public static JsonObject Poll(JsonObject args, JsonObject scene)
    {
        if (Main.LocalPlayer.dead) return new JsonObject { ["status"] = "unavailable", ["reason"] = "player_dead" };
        string nextContext = args["context"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(nextContext) || args["destination"] is not JsonObject destination
            || destination["x"]?.GetValueKind() != System.Text.Json.JsonValueKind.Number
            || destination["y"]?.GetValueKind() != System.Text.Json.JsonValueKind.Number)
            return new JsonObject { ["status"] = "unavailable", ["reason"] = "missing_context_or_destination_coordinates" };
        if (context != nextContext) { Reset(); context = nextContext; }
        if (pending?.Work.IsCompleted == true)
        {
            try
            {
                var result = pending.Work.GetAwaiter().GetResult();
                result["plans"] = Plans(pending, result["movements"].AsArray());
                retained[pending.Id] = pending;
                foreach (long id in retained.Keys.Order().SkipLast(2).ToArray()) retained.Remove(id);
                ready = pending; unavailable = null;
                DiagLog.Write("[combat_forecast] " + result.ToJsonString());
            }
            catch (Exception error)
            {
                bool expired = error is OperationCanceledException && pending.HandoffFrames > 0 && !lifetime.IsCancellationRequested;
                unavailable = new JsonObject { ["status"] = "unavailable", ["reason"] = expired ? "handoff_deadline_elapsed" : error.GetBaseException().Message };
                if (expired) lastAttempt = 0;
                DiagLog.Write("[combat_forecast] " + unavailable.ToJsonString());
            }
            pending = null;
        }
        if (pending == null && Volatile.Read(ref refreshing) == 0 && Stopwatch.GetElapsedTime(lastAttempt).TotalMilliseconds >= 1000)
        {
            lastAttempt = Stopwatch.GetTimestamp();
            var player = Main.LocalPlayer;
            int requestedPrefix = args["route_handoff"]?.GetValue<bool>() == true ? 48 : 24;
            int[] prefix = StateSpacePlanner.PeekMovementControls(requestedPrefix);
            var walk = StateSpacePlanner.PeekWalkIntent();
            if (prefix.Length < 6 && walk != null)
                prefix = Enumerable.Repeat(walk.Value.Direction > 0 ? 2 : 1, requestedPrefix).ToArray();
            int recordedPrefixLength = prefix.Length;
            bool coastFallback = recordedPrefixLength < 6;
            if (coastFallback) Array.Resize(ref prefix, 24);
            if (!VanillaNavigationDemo.Instance.WorkerReady)
                unavailable = new JsonObject { ["status"] = "unavailable", ["reason"] = "worker_warming" };
            else if (player.mount.Active || player.grapCount > 0 || player.grappling[0] >= 0)
                unavailable = new JsonObject { ["status"] = "unavailable", ["reason"] = "active_mount_or_grapple" };
            else if ((player.itemAnimation > 0 || player.itemTime > 0) && player.HeldItem.pick <= 0 && player.HeldItem.createTile < 0)
            {
                deferredArgs = args.DeepClone().AsObject();
                deferredTick = (long)Main.GameUpdateCount;
                unavailable = new JsonObject { ["status"] = "pending", ["reason"] = "active_item_use", ["deferred"] = true };
            }
            else
            {
                try
                {
                    long started = Stopwatch.GetTimestamp();
                    int x = (int)player.Center.X / 16, y = (int)player.Center.Y / 16;
                    var area = Rectangle.Intersect(new Rectangle(x - 32, y - 16, 64, 96),
                        new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY));
                    var snapshot = VanillaFrame.Capture(player, area, true);
                    long id = ++sequence, tick = (long)Main.GameUpdateCount;
                    var frozen = scene.DeepClone().AsObject();
                    var goal = destination.DeepClone().AsObject();
                    int handoff = !coastFallback && args["route_handoff"]?.GetValue<bool>() == true ? Math.Min(16, prefix.Length) : 0;
                    unavailable = null;
                    pending = new Forecast(id, tick, snapshot, frozen, prefix, goal,
                        Generate(id, tick, snapshot, frozen, prefix, goal, walk, NeedsLavaCoastCheck(player),
                            Stopwatch.GetElapsedTime(started).TotalMilliseconds, lifetime.Token, handoffFrames: handoff,
                            fallbackKnownFrames: coastFallback ? recordedPrefixLength : null),
                        VanillaPrediction.Observe(player, false), handoff);
                    var submitted = pending;
                    _ = submitted.Work.ContinueWith(_ =>
                    {
                        if (ReferenceEquals(Volatile.Read(ref pending), submitted)) Interlocked.Increment(ref completionVersion);
                    }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    deferredArgs = null;
                }
                catch (NotSupportedException error)
                {
                    unavailable = new JsonObject { ["status"] = "unavailable", ["reason"] = error.Message };
                }
            }
            if (unavailable != null) DiagLog.Write("[combat_forecast_unavailable] " + new JsonObject {
                ["tick"] = Main.GameUpdateCount, ["reason"] = unavailable["reason"]?.DeepClone(),
                ["queued_frames"] = prefix.Length, ["held_type"] = player.HeldItem.type,
                ["item_animation"] = player.itemAnimation, ["item_time"] = player.itemTime });
        }
        if (ready != null && (long)Main.GameUpdateCount - ready.Tick < 120)
        {
            var source = ready.Work.Result;
            var result = new JsonObject();
            foreach (var field in source)
                if (field.Key != "movements") result[field.Key] = field.Value?.DeepClone();
            var movements = new JsonArray();
            foreach (var movement in source["movements"].AsArray())
            {
                var summary = new JsonObject();
                foreach (var field in movement.AsObject())
                {
                    if (field.Key is "trajectory" or "controls") continue;
                    summary[field.Key] = field.Key == "end" && field.Value is JsonObject end
                        ? new JsonObject { ["x"] = end["x"].DeepClone(), ["y"] = end["y"].DeepClone(),
                            ["vx"] = end["vx"].DeepClone(), ["vy"] = end["vy"].DeepClone(), ["grounded"] = end["grounded"].DeepClone() }
                        : field.Value?.DeepClone();
                }
                movements.Add(summary);
            }
            result["movements"] = movements;
            result["age_frames"] = (long)Main.GameUpdateCount - ready.Tick;
            result["in_flight"] = pending != null;
            return result;
        }
        return pending != null ? new JsonObject { ["status"] = "pending", ["in_flight"] = true }
            : unavailable?.DeepClone().AsObject() ?? new JsonObject { ["status"] = "unavailable", ["reason"] = "no_current_forecast" };
    }

    static bool NeedsLavaCoastCheck(Player player) => Collision.LavaCollision(
        player.position - new Vector2(24 * 16, 8 * 16), player.width + 48 * 16, player.height + 24 * 16);

    internal static async Task<JsonObject> CheckLavaAct(JsonObject args, CancellationToken token)
    {
        if (args["combat_candidate"] != null || args["repeat"] != null || args["steps"] is not JsonArray steps) return null;
        var controls = new List<int>();
        foreach (var entry in steps)
        {
            if (entry is not JsonObject step || step["until"]?["frames"] is not JsonValue length || !length.TryGetValue<int>(out int frames)
                || frames < 1 || frames > 48 - controls.Count || step["use"]?.GetValue<bool>() == true || step["slot"] != null
                || step["invariant"] != null) return null;
            VanillaKeys mask = VanillaKeys.None;
            if (step["keys"] is JsonArray keys)
            foreach (var key in keys)
            {
                var bit = key?.ToString() switch { "left" => VanillaKeys.Left, "right" => VanillaKeys.Right,
                    "jump" => VanillaKeys.Jump, "up" => VanillaKeys.Up, "down" => VanillaKeys.Down, _ => VanillaKeys.None };
                if (bit == VanillaKeys.None) return null;
                mask |= bit;
            }
            controls.AddRange(Enumerable.Repeat((int)mask, frames));
        }
        if (args["timeout_frames"] is JsonValue timeout && timeout.TryGetValue<int>(out int limit) && limit > 0 && controls.Count > limit)
            controls.RemoveRange(limit, controls.Count - limit);
        if (!controls.Any(mask => mask != 0)) return null;
        var snapshot = await NativeAgent.OnMain(() =>
        {
            var player = Main.LocalPlayer;
            if (player.dead || !VanillaNavigationDemo.Instance.WorkerReady || !NeedsLavaCoastCheck(player)) return null;
            int x = (int)player.Center.X / 16, y = (int)player.Center.Y / 16;
            try
            {
                return VanillaFrame.Capture(player, Rectangle.Intersect(new Rectangle(x - 32, y - 16, 64, 96),
                    new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY)), true);
            }
            catch (NotSupportedException) { return null; }
        }, token);
        if (snapshot == null) return null;
        int requested = controls.Count;
        controls.AddRange(Enumerable.Repeat(0, 32));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(120);
        JsonObject batch;
        try
        {
            batch = await VanillaNavigationDemo.Instance.Observe(new JsonObject { ["command"] = "combat_replays",
                ["snapshot"] = snapshot, ["trace_damage"] = true, ["branches"] = new JsonArray(new JsonObject
                { ["id"] = "act", ["controls"] = new JsonArray(controls.Select(key => (JsonNode)JsonValue.Create(key)).ToArray()) }) }, deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return null; }
        var hit = batch["branches"]?[0]?["hurt_events"]?.AsArray()
            .FirstOrDefault(e => e["other_source"]?.GetValue<int>() == 2);
        if (hit == null) return null;
        var frame = batch["branches"][0]["frames"][hit["frame"].GetValue<int>() - 1];
        var unsafeAct = new JsonObject { ["error"] = "act_lava_forecast", ["outcome"] = "unsafe",
            ["input_frames"] = requested, ["frame"] = hit["frame"].DeepClone(), ["damage"] = hit["damage"].DeepClone(),
            ["x"] = Number(frame["x"]) / 16, ["y"] = Number(frame["y"]) / 16 };
        DiagLog.Write("[agent_act_lava_veto] " + unsafeAct.ToJsonString());
        return unsafeAct;
    }

    internal static async Task<JsonObject> PreviewMovement(JsonObject args, CancellationToken token)
    {
        if (args["branches"] is not JsonArray { Count: >= 1 and <= 8 } branches)
            throw new ArgumentException("movement_preview requires 1 to 8 branches.");
        var sequences = branches.Select(ExpandMovementSequence).ToArray();
        var platforms = new HashSet<Point>();
        if (args["platforms"] is { } proposal)
        {
            if (proposal is not JsonArray { Count: <= 8 } cells)
                throw new ArgumentException("platforms requires up to 8 world tile coordinates.");
            foreach (var cell in cells)
            {
                if (cell is not JsonArray { Count: 2 } pair || pair[0] is not JsonValue column
                    || !column.TryGetValue<int>(out int x) || pair[1] is not JsonValue row
                    || !row.TryGetValue<int>(out int y) || !platforms.Add(new Point(x, y)))
                    throw new ArgumentException("platforms requires distinct [x,y] integer pairs.");
            }
        }
        var request = new JsonObject
        {
            ["command"] = "combat_replays",
            ["branches"] = new JsonArray(sequences.Select((inputs, index) => (JsonNode)new JsonObject
                { ["id"] = index, ["controls"] = inputs }).ToArray())
        };
        var captured = await NativeAgent.OnMain(() =>
        {
            static (Task<JsonObject> Work, JsonObject Start, uint Tick, int Width, int Height, PreviewProjectile[] Shots, JsonObject Failure)
                Unavailable(string reason, JsonArray blocked = null)
            {
                var failure = new JsonObject { ["status"] = "unavailable", ["reason"] = reason };
                if (blocked != null) failure["blocked_platforms"] = blocked;
                return (null, null, 0, 0, 0, null, failure);
            }
            var player = Main.LocalPlayer;
            if (player.dead || Main.netMode != Terraria.ID.NetmodeID.SinglePlayer || Main.ActiveWorldFileData?.IsCloudSave != false)
                return Unavailable(player.dead ? "player_dead" : "local_world_required");
            int x = (int)player.Center.X / 16, y = (int)player.Center.Y / 16;
            try
            {
                var area = Rectangle.Intersect(new Rectangle(x - 32, y - 24, 64, 80),
                    new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY));
                var blocked = new JsonArray();
                foreach (var cell in platforms)
                {
                    bool inSnapshot = area.Contains(cell);
                    bool hasTile = inSnapshot && Main.tile[cell.X, cell.Y].HasTile;
                    string cause = !inSnapshot ? "outside_snapshot" : hasTile ? "occupied_tile"
                        : player.Hitbox.Intersects(new Rectangle(cell.X * 16, cell.Y * 16, 16, 16)) ? "player_overlap" : null;
                    if (cause == null) continue;
                    var evidence = new JsonObject { ["x"] = cell.X, ["y"] = cell.Y, ["cause"] = cause };
                    if (hasTile) evidence["tile_type"] = Main.tile[cell.X, cell.Y].TileType;
                    blocked.Add(evidence);
                }
                if (blocked.Count > 0)
                    return Unavailable($"platform_target_outside_empty_snapshot: {blocked[0]["x"]},{blocked[0]["y"]}", blocked);
                var snapshot = VanillaFrame.Capture(player, area, true);
                if (platforms.Count > 0)
                {
                    var tiles = VanillaFrame.ReadTiles(snapshot);
                    foreach (var cell in platforms)
                    {
                        int offset = ((cell.Y - area.Y) * area.Width + cell.X - area.X) * 10;
                        tiles[offset] = 1;
                        tiles[offset + 1] = Terraria.ID.TileID.Platforms;
                        Array.Clear(tiles, offset + 3, 5);
                    }
                    snapshot["tiles"] = VanillaFrame.PackInts(tiles);
                }
                request["snapshot"] = snapshot;
                var start = VanillaPrediction.Observe(player, false);
                var shots = CapturePreviewProjectiles(player, area, sequences.Max(sequence => sequence.Count));
                return (Work: VanillaNavigationDemo.Instance.Observe(request, token), Start: start,
                    Tick: Main.GameUpdateCount, Width: player.width, Height: player.height, Shots: shots, Failure: (JsonObject)null);
            }
            catch (NotSupportedException error)
            {
                return Unavailable(error.Message);
            }
        }, token);
        if (captured.Work == null) return captured.Failure;
        JsonObject result;
        try { result = await captured.Work; }
        catch (Exception error) when (!token.IsCancellationRequested
            && error is System.IO.IOException or InvalidOperationException or TimeoutException or OperationCanceledException)
        {
            DiagLog.Write("[movement_preview_unavailable] " + error.GetBaseException().Message);
            return new JsonObject { ["status"] = "unavailable", ["reason"] = "worker_unavailable" };
        }
        int gravity = Number(captured.Start["grav_dir"]) < 0 ? -1 : 1;
        JsonObject Sample(JsonNode pose, int frame, bool supported = false) => new()
        {
            ["frame"] = frame, ["center_x"] = Number(pose["x"]) + captured.Width / 2d,
            ["feet_y"] = Number(pose["y"]) + (gravity > 0 ? captured.Height : 0),
            ["vx"] = pose["vx"]?.DeepClone(), ["vy"] = pose["vy"]?.DeepClone(),
            ["hp"] = pose["hp"]?.DeepClone(), ["grounded"] = supported || pose["grounded"]?.GetValue<bool>() == true
        };
        var previews = new JsonArray();
        foreach (var branch in result["branches"].AsArray())
        {
            var frames = branch["frames"].AsArray();
            int apex = 0, landing = -1;
            double? supportY = null;
            JsonNode previous = captured.Start;
            for (int i = 0; i < frames.Count; i++)
            {
                var frame = frames[i];
                if (Number(frame["y"]) * gravity < Number(frames[apex]["y"]) * gravity) apex = i;
                double height = Number(frame["y"]), speed = Number(frame["vy"]);
                if (supportY != height || speed != 0) supportY = null;
                if (Number(previous["vy"]) * gravity > 0 && speed == 0)
                {
                    if (landing < 0) landing = i;
                    supportY = height;
                }
                previous = frame;
            }
            previews.Add(new JsonObject { ["outcome"] = branch["outcome"]?.DeepClone(), ["frames"] = frames.Count,
                ["apex"] = frames.Count == 0 ? null : Sample(frames[apex], apex + 1),
                ["first_landing"] = landing < 0 ? null : Sample(frames[landing], landing + 1, supported: true),
                ["end"] = frames.Count == 0 ? null : Sample(frames[^1], frames.Count, supportY.HasValue),
                ["first_projectile_overlap"] = FirstPreviewProjectileOverlap(frames, captured.Shots, captured.Width, captured.Height) });
        }
        if (platforms.Count == 0)
            await NativeAgent.OnMain(() =>
            {
                var replays = BotState.movementReplays;
                replays.Enqueue(new MovementReplay(Main.GameUpdateCount, request["snapshot"].AsObject(),
                    captured.Start, sequences, result["branches"].AsArray()));
                while (replays.Count > 4 || Main.GameUpdateCount - replays.Peek().Tick > 120) replays.Dequeue();
                return true;
            }, token);
        return new JsonObject { ["status"] = "forecast", ["observed_tick"] = captured.Tick,
            ["start"] = Sample(captured.Start, 0), ["gravity_direction"] = gravity,
            ["assumed_platforms"] = args["platforms"]?.DeepClone(),
            ["observed_projectiles"] = captured.Shots.Length, ["branches"] = previews, ["worker_ms"] = result["total_ms"]?.DeepClone() };
    }

    internal static bool BindActReplay(JsonObject args)
    {
        BotState.actReplay = null;
        if (BotState.movementReplays.Count == 0 || args["repeat"] != null || args["steps"] is not JsonArray steps) return false;
        var inputs = new JsonArray();
        foreach (var step in steps)
        {
            if (step is not JsonObject entry || entry.Any(field => field.Key is not ("keys" or "until"))
                || entry["until"] is not JsonObject { Count: 1 } until || until["frames"] is not JsonValue length
                || !length.TryGetValue<int>(out int count) || count < 1 || count > 90 - inputs.Count) return false;
            int mask = 0;
            if (entry["keys"] is JsonArray keys)
                foreach (var key in keys)
                {
                    int bit = key?.ToString() switch { "left" => 1, "right" => 2, "jump" => 4, "up" => 8, "down" => 16, _ => 0 };
                    if (bit == 0) return false;
                    mask |= bit;
                }
            for (int i = 0; i < count; i++) inputs.Add(mask);
        }
        if (args["timeout_frames"] is JsonValue timeout && timeout.TryGetValue<int>(out int limit) && limit > 0 && limit < inputs.Count) return false;
        var player = Main.LocalPlayer;
        foreach (var replay in BotState.movementReplays.Reverse())
        {
            if (Main.GameUpdateCount - replay.Tick > 120 || !MatchesActPose(player, replay.Start)
                || replay.Start["release_jump"].GetValue<bool>() != player.releaseJump) continue;
            int index = Array.FindIndex(replay.Inputs, branch => JsonNode.DeepEquals(branch, inputs));
            if (index < 0) continue;
            var result = replay.Results[index];
            if (result["outcome"]?.ToString() != "complete"
                || result["frames"] is not JsonArray frames || frames.Count != inputs.Count) return false;
            var tiles = VanillaFrame.ReadTiles(replay.Snapshot);
            if (!ActTerrainMatches(replay.Snapshot, player, frames, tiles, 0, frames.Count)) continue;
            BotState.actReplay = new ActReplay(Main.GameUpdateCount, replay.Snapshot, frames, tiles);
            return true;
        }
        return false;
    }

    static bool MatchesActPose(Player player, JsonNode pose)
        => Math.Abs(player.position.X - Number(pose["x"])) < .1 && Math.Abs(player.position.Y - Number(pose["y"])) < .1
            && Math.Abs(player.velocity.X - Number(pose["vx"])) < .05 && Math.Abs(player.velocity.Y - Number(pose["vy"])) < .05
            && player.statLife == pose["hp"].GetValue<int>() && player.gravDir == pose["grav_dir"].GetValue<float>()
            && player.wet == pose["wet"].GetValue<bool>() && player.jump == pose["jump"].GetValue<int>();

    internal static bool CurrentActReplayMatches(Player player)
    {
        if (!ActExecutor.IsActive || BotState.actReplay is not { } replay) return false;
        long elapsed = Main.GameUpdateCount - replay.Tick;
        if (elapsed < 1 || elapsed >= replay.Frames.Count - 1) return false;
        int frame = (int)elapsed - 1;
        if (!MatchesActPose(player, replay.Frames[frame]) && !MatchesActPose(player, replay.Frames[frame + 1])) return false;
        return ActTerrainMatches(replay.Snapshot, player, replay.Frames, replay.Tiles, frame, 25);
    }

    static bool ActTerrainMatches(JsonObject snapshot, Player player, JsonArray frames, int[] tiles, int firstFrame, int count)
    {
        try { return VanillaFrame.ContextMatches(snapshot, player, out _, frames, tiles, firstFrame, count); }
        catch (NotSupportedException) { return false; }
    }

    internal static void ClearActReplay() => BotState.actReplay = null;

    static JsonArray ExpandMovementSequence(JsonNode branch)
    {
        if (branch is not JsonArray { Count: >= 1 and <= 90 } sequence)
            throw new ArgumentException("Each movement branch requires 1 to 90 ticks.");
        var controls = new JsonArray();
        foreach (var step in sequence)
        {
            var key = step;
            int frames = 1;
            if (step is JsonArray { Count: 2 } span)
            {
                key = span[0];
                if (span[1] is not JsonValue length || !length.TryGetValue<int>(out frames) || frames < 1)
                    throw new ArgumentException("Movement spans require a positive integer frame count.");
            }
            if (key is not JsonValue value || !value.TryGetValue<int>(out int mask)
                || mask is < 0 or > 31 || (mask & 3) == 3 || (mask & 24) == 24)
                throw new ArgumentException("Invalid movement mask.");
            if (frames > 90 - controls.Count)
                throw new ArgumentException("Each movement branch requires 1 to 90 ticks.");
            for (int i = 0; i < frames; i++) controls.Add(mask);
        }
        return controls;
    }

    static PreviewProjectile[] CapturePreviewProjectiles(Player player, Rectangle tileArea, int horizon)
    {
        var shots = new List<PreviewProjectile>();
        foreach (var shot in Main.projectile)
        {
            if (shot == null || !shot.active || !shot.hostile || shot.damage <= 0 || shot.timeLeft <= 0) continue;
            int updatesPerTick = shot.extraUpdates + 1;
            int remaining = Math.Min(horizon, (shot.timeLeft - 1) / updatesPerTick + 1);
            var velocity = shot.velocity * updatesPerTick;
            var acceleration = AgentProjectileEvidence.Acceleration(shot);
            var start = shot.Center;
            var linearEnd = start + velocity * remaining;
            var drift = AgentProjectileEvidence.Project(Vector2.Zero, Vector2.Zero, acceleration, remaining);
            var half = new Vector2(shot.width, shot.height) / 2;
            var min = Vector2.Min(start, linearEnd) + Vector2.Min(Vector2.Zero, drift) - half;
            var max = Vector2.Max(start, linearEnd) + Vector2.Max(Vector2.Zero, drift) + half;
            if (max.X <= tileArea.Left * 16 || min.X >= tileArea.Right * 16
                || max.Y <= tileArea.Top * 16 || min.Y >= tileArea.Bottom * 16) continue;
            shots.Add(new PreviewProjectile(shot.type, start, velocity, acceleration, new Point(shot.width, shot.height), remaining,
                FightCoordinator.EstimateProjectileDamage(player, shot)));
        }
        return shots.ToArray();
    }

    static JsonObject FirstPreviewProjectileOverlap(JsonArray frames, PreviewProjectile[] shots, int width, int height)
    {
        if (shots.Length == 0) return null;
        var half = new Vector2(width, height) / 2;
        for (int i = 0; i < frames.Count; i++)
        {
            int tick = i + 1;
            var center = new Vector2((float)Number(frames[i]["x"]), (float)Number(frames[i]["y"])) + half;
            PreviewProjectile? hit = null;
            foreach (var shot in shots)
            {
                if (tick > shot.RemainingFrames) continue;
                var delta = center - AgentProjectileEvidence.Project(shot.Center, shot.Velocity, shot.Acceleration, tick);
                if (Math.Abs(delta.X) < half.X + shot.Size.X / 2f && Math.Abs(delta.Y) < half.Y + shot.Size.Y / 2f
                    && (hit == null || shot.Damage > hit.Value.Damage)) hit = shot;
            }
            if (hit is { } overlap)
                return new JsonObject { ["frame"] = tick, ["projectile_type"] = overlap.Type, ["estimated_player_damage"] = overlap.Damage,
                    ["acceleration_pixels_per_tick2"] = new JsonArray(overlap.Acceleration.X, overlap.Acceleration.Y) };
        }
        return null;
    }

    static async Task<JsonObject> Generate(long id, long tick, JsonObject snapshot, JsonObject scene, int[] prefix,
        JsonObject destination, (int Direction, float TargetX, float ArrivalPixels)? walk, bool nearLava,
        double captureMs, CancellationToken token,
        string executionName = null, int handoffFrames = 0, int? fallbackKnownFrames = null)
    {
        var clock = Stopwatch.StartNew();
        var movements = new JsonArray();
        bool execution = executionName != null;
        int horizon = execution ? prefix.Length + 24 : Math.Min(handoffFrames + 24, prefix.Length);
        var definitions = new[] { ("follow_route", -1), ("left", 1), ("right", 2), ("jump_left", 5), ("jump_right", 6) }
            .Where(d => !execution || d.Item1 == executionName).ToArray();
        int[] lead = execution ? prefix : prefix.Take(handoffFrames).ToArray();
        int minimum = lead.Length + 24;
        var inputs = definitions.ToDictionary(d => d.Item1, d => d.Item2 < 0 ? prefix.Take(horizon).ToArray()
            : lead.Concat(Enumerable.Repeat(d.Item2, 24)).Concat(Enumerable.Repeat(0, 48)).ToArray());
        using var deadline = handoffFrames > 0 ? CancellationTokenSource.CreateLinkedTokenSource(token) : null;
        if (deadline != null) { deadline.CancelAfter(TimeSpan.FromSeconds(handoffFrames / 60d)); token = deadline.Token; }
        var batch = await VanillaNavigationDemo.Instance.Observe(new JsonObject { ["command"] = "combat_replays",
            ["snapshot"] = snapshot.DeepClone(), ["trace_damage"] = true,
            ["branches"] = new JsonArray(inputs.Select(pair => (JsonNode)new JsonObject {
                ["id"] = pair.Key, ["controls"] = new JsonArray(pair.Value.Select(k => (JsonNode)JsonValue.Create(k)).ToArray()),
                ["stop_grounded_after"] = pair.Key == "follow_route" || nearLava ? 0 : minimum }).ToArray()) }, token);
        if (!execution && walk != null)
        {
            double center = Number(scene["player"]["pos"]["x"]) + Number(scene["player"]["size_pixels"]["width"]) / 2;
            bool Arrived(double x) => walk.Value.Direction > 0 ? walk.Value.TargetX - x <= walk.Value.ArrivalPixels
                : walk.Value.TargetX - x >= -walk.Value.ArrivalPixels;
            if (Arrived(center)) throw new InvalidOperationException("walk_intent_already_arrived");
            var baseline = batch["branches"].AsArray().First(branch => branch["id"].ToString() == "follow_route")["frames"].AsArray();
            int reached = baseline.Select((f, i) => (f, i)).Where(e => Arrived(Number(e.f["x"])
                + Number(scene["player"]["size_pixels"]["width"]) / 2)).Select(e => e.i + 1).FirstOrDefault();
            if (reached > 0) horizon = Math.Min(horizon, reached);
        }
        foreach (var (name, keys) in definitions)
        {
            int[] controls = inputs[name];
            var response = batch["branches"].AsArray().First(branch => branch["id"].ToString() == name);
            var trace = response["frames"].AsArray();
            var landingCheck = keys < 0 ? (Frame: 0, Reason: (string)null)
                : ClassifyLanding(response.AsObject(), scene["player"]["hp"].GetValue<int>(), minimum, nearLava);
            int landing = landingCheck.Frame;
            int count = landing > 0 ? landing : trace.Count;
            int compared = Math.Min(horizon, trace.Count);
            var end = compared > 0 ? trace[compared - 1] : null;
            var player = scene["player"];
            double startDistance = Distance(Number(player["pos"]["x"]) / 16, Number(player["pos"]["y"]) / 16, destination);
            var movement = new JsonObject { ["id"] = name, ["safe_landing"] = keys < 0 ? (bool?)null : landing > 0,
                ["landing_reason"] = landingCheck.Reason,
                ["outcome"] = response["outcome"]?.DeepClone(), ["landing_frame"] = landing > 0 ? landing : null,
                ["execution_frames"] = keys < 0 ? (int?)null : count, ["end"] = end?.DeepClone(),
                ["comparison_frames"] = horizon, ["observed_comparison_frames"] = compared, ["comparison_complete"] = compared == horizon,
                ["target_sample_frame"] = Math.Min(12, compared),
                ["route_progress_tiles"] = end == null ? null : startDistance - Distance(Number(end["x"]) / 16, Number(end["y"]) / 16, destination),
                ["damage"] = compared == 0 ? null : scene["player"]["hp"].GetValue<int>() - trace.Take(compared).Min(f => f["hp"].GetValue<int>()),
                ["hurt_events"] = new JsonArray(response["hurt_events"].AsArray()
                    .Where(e => e["frame"].GetValue<int>() <= compared).Select(e => e.DeepClone()).ToArray()),
                ["engine_ms"] = response["elapsed_ms"]?.DeepClone(),
                ["controls"] = new JsonArray(controls.Take(count).Select(k => (JsonNode)JsonValue.Create(k)).ToArray()),
                ["trajectory"] = new JsonArray(trace.Take(count).Select(f => f.DeepClone()).ToArray()) };
            movement["linear_threat_overlap"] = ThreatOverlap(scene, trace, compared);
            movement["lethal_contact"] = ObservedLethalContact(scene, trace.Take(compared));
            movement["path_samples_pixels"] = new JsonArray(trace.Take(compared).Select((f, i) => (f, i))
                .Where(e => e.i % 6 == 0 || e.i + 1 == compared).Select(e => (JsonNode)new JsonArray(e.i + 1,
                    Number(e.f["x"]), Number(e.f["y"]))).ToArray());
            movements.Add(movement);
        }
        return new JsonObject { ["status"] = "ready", ["id"] = id, ["sample_tick"] = tick,
            ["sample_player"] = scene["player"].DeepClone(),
            ["sample_targets"] = new JsonArray(scene["targets"].AsArray().Select(n => {
                var target = n.DeepClone().AsObject(); target.Remove("weapons"); return (JsonNode)target; }).ToArray()),
            ["sample_projectiles"] = scene["projectiles"].DeepClone(),
            ["snapshot_area"] = snapshot["area"].DeepClone(),
            ["prefix_source"] = fallbackKnownFrames.HasValue ? "released_input_fallback" : walk != null ? "closed_loop_walk_intent"
                : prefix.All(k => k == 0) ? "idle_inputs" : "queued_controls",
            ["walk_intent"] = walk == null ? null : new JsonObject { ["direction"] = walk.Value.Direction,
                ["target_x_pixels"] = walk.Value.TargetX, ["arrival_pixels"] = walk.Value.ArrivalPixels },
            ["known_route_frames"] = fallbackKnownFrames ?? prefix.Length, ["capture_ms"] = captureMs, ["compute_ms"] = clock.Elapsed.TotalMilliseconds,
            ["handoff_frames"] = handoffFrames,
            ["lava_coast_check"] = nearLava,
            ["known_route_controls"] = new JsonArray(prefix.Select(k => (JsonNode)JsonValue.Create(k)).ToArray()),
            ["destination"] = destination.DeepClone(), ["progress_metric"] = "straight_line_distance_to_goal",
            ["comparison_frames"] = horizon, ["mode"] = execution ? "execution" : "comparison",
            ["batch_prepare_ms"] = batch["prepare_ms"]?.DeepClone(), ["batch_engine_ms"] = batch["total_ms"]?.DeepClone(),
            ["batch_roundtrip_ms"] = batch["roundtrip_ms"]?.DeepClone(), ["batch_queue_ms"] = batch["queue_ms"]?.DeepClone(),
            ["movements"] = movements,
            ["scope"] = execution ? "Movement replay: observed prefix, selected input for 24 frames, then release until landing or settling near lava. NPCs and projectiles are absent from the replay."
                : "Equal comparison windows bounded by known route inputs and handoff_frames+24. Baseline follows queued inputs; released-input fallback coasts after the known prefix. Alternatives use the shared prefix and then their own input. safe_landing also checks the landing continuation. damage and hurt_events come from terrain and status in a replay without NPCs or projectiles; contact estimates use observed entity hitboxes and constant velocity." };
    }

    internal static (int Frame, string Reason) EvaluateLanding(JsonObject branch, int initialHp, int minimum)
        => ClassifyLanding(branch, initialHp, minimum, false);

    static (int Frame, string Reason) ClassifyLanding(JsonObject branch, int initialHp, int minimum, bool nearLava)
    {
        var trace = branch["frames"].AsArray();
        var health = branch["health_frames"]?.AsArray() ?? throw new InvalidOperationException("combat_health_trace_missing");
        var hurts = branch["hurt_events"]?.AsArray() ?? throw new InvalidOperationException("combat_hurt_trace_missing");
        int firstHurt = hurts.Where(e => e["damage"].GetValue<int>() > 0).Select(e => e["frame"].GetValue<int>())
            .DefaultIfEmpty(int.MaxValue).Min();
        int previousHp = initialHp;
        for (int i = 0; i < trace.Count; i++)
        {
            int hp = trace[i]["hp"].GetValue<int>();
            if (trace[i]["dead"].GetValue<bool>() || hp <= 0) return (0, "predicted_death");
            if (i + 1 >= firstHurt) return (0, "new_hurt");
            if (i >= health.Count || health[i]["frame"].GetValue<int>() != i + 1 || health[i]["hp"].GetValue<int>() != hp)
                throw new InvalidOperationException("combat_health_trace_mismatch: frame=" + (i + 1));
            if (hp < previousHp)
            {
                if (health[i]["suffocating"].GetValue<bool>()) return (0, "suffocation");
                if (health[i]["breath"].GetValue<int>() <= 0) return (0, "drowning");
                if (health[i]["life_regen"].GetValue<int>() >= 0) return (0, "unattributed_health_loss");
            }
            previousHp = hp;
            if (i + 1 >= minimum && trace[i]["grounded"].GetValue<bool>()
                && (!nearLava || Number(trace[i]["vx"]) == 0)) return (i + 1, null);
        }
        return (0, nearLava ? "no_settled_landing_in_horizon" : "no_ground_contact_in_horizon");
    }

    static double Number(JsonNode value) => double.Parse(value.ToString(), System.Globalization.CultureInfo.InvariantCulture);

    static JsonObject ThreatOverlap(JsonObject scene, JsonArray trace, int count)
    {
        int contacts = 0, shots = 0, first = 0;
        double halfWidth = Number(scene["player"]["size_pixels"]["width"]) / 2,
            halfHeight = Number(scene["player"]["size_pixels"]["height"]) / 2;
        void Compare(JsonNode enemy, bool projectile)
        {
            double x = Number(enemy["x"]) * 16, y = Number(enemy["y"]) * 16,
                vx = Number(enemy["vx_pixels_per_tick"]), vy = Number(enemy["vy_pixels_per_tick"]),
                width = halfWidth + Number(enemy["width_tiles"]) * 8,
                height = halfHeight + Number(enemy["height_tiles"]) * 8;
            for (int i = 0; i < count; i++)
            {
                if (Math.Abs(Number(trace[i]["x"]) + halfWidth - x - vx * (i + 1)) >= width
                    || Math.Abs(Number(trace[i]["y"]) + halfHeight - y - vy * (i + 1)) >= height) continue;
                if (projectile) shots++; else contacts++;
                if (first == 0 || i + 1 < first) first = i + 1;
            }
        }
        foreach (var target in scene["targets"].AsArray().Where(n => Number(n["contact_damage"]) > 0)) Compare(target, false);
        foreach (var shot in scene["projectiles"].AsArray()) Compare(shot, true);
        return new JsonObject { ["npc_object_frames"] = contacts, ["projectile_object_frames"] = shots,
            ["evaluated_frames"] = count,
            ["first_frame"] = first > 0 ? first : null, ["assumption"] = "constant entity velocity; overlaps are not confirmed damage" };
    }

    static IEnumerable<Vector2> Centers(IEnumerable<JsonNode> frames, Vector2 half)
        => frames.Select(frame => new Vector2(frame["x"].GetValue<float>(), frame["y"].GetValue<float>()) + half);

    static JsonObject ObservedLethalContact(JsonObject scene, IEnumerable<JsonNode> frames)
    {
        var player = scene["player"];
        var half = new Vector2(player["size_pixels"]["width"].GetValue<int>(), player["size_pixels"]["height"].GetValue<int>()) / 2;
        var center = new Vector2(player["pos"]["x"].GetValue<float>(), player["pos"]["y"].GetValue<float>()) + half;
        foreach (var enemy in scene["targets"].AsArray())
        {
            int damage = enemy["estimated_contact_damage"].GetValue<int>();
            if (damage < player["hp"].GetValue<int>()) continue;
            var enemyCenter = new Vector2(enemy["x"].GetValue<float>(), enemy["y"].GetValue<float>()) * 16;
            var enemyHalf = new Vector2(enemy["width_tiles"].GetValue<float>(), enemy["height_tiles"].GetValue<float>()) * 8;
            var velocity = new Vector2(enemy["vx_pixels_per_tick"].GetValue<float>(), enemy["vy_pixels_per_tick"].GetValue<float>());
            int frame = TerrainInspection.FirstContactFrame(center, half + enemyHalf, enemyCenter, velocity, Centers(frames, half), 0);
            if (frame > 0) return ContactEvidence(enemy["who"].GetValue<int>(), enemy["type"].GetValue<int>(), damage, frame);
        }
        return null;
    }

    static JsonObject LiveLethalContact(Player player, JsonArray trace, int first)
    {
        const int forwardFrames = 6;
        int immune = player.immune ? player.immuneTime : 0;
        if (player.dead || immune >= forwardFrames || first >= trace.Count) return null;
        var half = new Vector2(player.width, player.height) / 2;
        var path = Centers(trace.Skip(first).Take(forwardFrames), half).ToArray();
        foreach (var npc in Main.npc)
        {
            if (npc == null || !npc.active || npc.friendly || npc.damage <= 0 || npc.life <= 0) continue;
            int damage = FightCoordinator.EstimateIncomingDamage(player, npc.damage);
            if (damage < player.statLife) continue;
            var combinedHalf = half + new Vector2(npc.width, npc.height) / 2;
            int frame = TerrainInspection.FirstContactFrame(player.Center, combinedHalf, npc.Center, npc.velocity, path, immune);
            if (frame > 0) return ContactEvidence(npc.whoAmI, npc.type, damage, frame);
        }
        return null;
    }

    static JsonObject ContactEvidence(int npc, int type, int damage, int frame)
        => new() { ["npc"] = npc, ["type"] = type, ["estimated_damage"] = damage, ["first_frame"] = frame };

    static double Distance(double x, double y, JsonObject goal)
        => Math.Sqrt(Math.Pow(x - Number(goal["x"]), 2) + Math.Pow(y - Number(goal["y"]), 2));

    static JsonArray Plans(Forecast forecast, JsonArray movements)
    {
        var player = Main.LocalPlayer;
        var weapons = player.inventory.Take(50).Where(w => CombatLoadout.CanUse(player, w))
            .GroupBy(w => w.type).Select(g => g.First()).ToArray();
        var plans = new JsonArray();
        foreach (var movement in movements)
        {
            movement["exposure"] = TerrainInspection.MovementExposure(forecast.Scene, movement.AsObject());
            var targets = forecast.Scene["targets"].AsArray().Take(3).ToArray();
            int frame = movement["target_sample_frame"].GetValue<int>() - 1;
            var targetPositions = new List<(JsonNode Target, Vector2 Position)>();
            var source = player.Center;
            if (frame >= 0)
            {
                var predicted = movement["trajectory"][frame];
                source = new Vector2(predicted["x"].GetValue<float>() + player.width / 2f,
                    predicted["y"].GetValue<float>() + player.height / 2f);
                var distances = new JsonObject();
                foreach (var target in targets)
                {
                    var position = new Vector2(target["x"].GetValue<float>() * 16, target["y"].GetValue<float>() * 16)
                        + new Vector2(target["vx_pixels_per_tick"].GetValue<float>(), target["vy_pixels_per_tick"].GetValue<float>()) * (frame + 1);
                    targetPositions.Add((target, position));
                    distances[target["who"].ToString()] = Vector2.Distance(source, position) / 16;
                }
                movement["target_distances_tiles"] = distances;
            }
            int previousCount = plans.Count;
            foreach (var weapon in weapons)
            {
                var hits = new JsonArray();
                foreach (var (target, position) in targetPositions)
                {
                    if (target["attackable"]?.GetValue<bool>() != true
                        || !FightCoordinator.CanHitTargetFrom(player, weapon, source, position, target["width_tiles"].GetValue<float>() * 8))
                        continue;
                    var estimate = target["weapons"].AsArray().FirstOrDefault(w =>
                        w["type"].GetValue<int>() == weapon.type && w["prefix"].GetValue<int>() == weapon.prefix);
                    if (estimate == null) continue;
                    hits.Add(new JsonObject { ["who"] = target["who"].DeepClone(), ["line_or_reach_passed"] = true,
                        ["estimated_damage_after_defense"] = estimate["estimated_damage_after_defense"].DeepClone(),
                        ["estimated_damage_per_second"] = estimate["estimated_damage_per_second"].DeepClone() });
                }
                if (hits.Count > 0) AddPlan(weapon, hits);
            }
            if (plans.Count == previousCount) AddPlan(null, new JsonArray());

            void AddPlan(Item weapon, JsonArray targetChecks)
            {
                int type = weapon?.type ?? 0;
                plans.Add(new JsonObject { ["id"] = movement["id"] + "_weapon_" + type,
                    ["movement"] = movement["id"].DeepClone(), ["weapon_type"] = type, ["weapon_name"] = weapon?.Name,
                    ["armor_penetration"] = weapon == null ? null : player.GetWeaponArmorPenetration(weapon),
                    ["movement_available"] = movement["id"].ToString() == "follow_route"
                        || movement["safe_landing"].GetValue<bool>() && movement["lethal_contact"] == null
                            && AgentPermissions.CanDodge(delegated: true),
                    ["target_checks"] = targetChecks, ["target_motion"] = "constant-velocity hypothesis" });
            }
        }
        return plans;
    }

    public static async Task<JsonObject> Refresh(JsonObject args, Func<JsonObject> observe, CancellationToken token)
    {
        Interlocked.Increment(ref refreshing);
        try
        {
            var reused = await NativeAgent.OnMain(() => PrepareHandoff(args), token);
            if (reused != null) return reused;
            var queued = await NativeAgent.OnMain(() =>
                prepared?.Id == args["combat_candidate"]?["forecast_id"]?.GetValue<long>() ? null : pending?.Work, token);
            if (queued != null && !queued.IsCompleted) await Task.WhenAny(queued).WaitAsync(token);
            return await RefreshReady(args, observe, token);
        }
        finally { Interlocked.Decrement(ref refreshing); }
    }

    static JsonObject PrepareHandoff(JsonObject args)
    {
        var reference = args["combat_candidate"].AsObject();
        if (reference["context"]?.ToString() != context || !retained.TryGetValue(reference["forecast_id"].GetValue<long>(), out var forecast)
            || forecast.HandoffFrames == 0) return null;
        int age = checked((int)((long)Main.GameUpdateCount - forecast.Tick));
        if (age < 0 || age >= forecast.HandoffFrames)
        {
            if (prepared?.Id == forecast.Id) prepared = null;
            return null;
        }
        var result = forecast.Work.Result;
        var plan = result["plans"].AsArray().FirstOrDefault(p => p["id"].ToString() == reference["plan_id"]?.ToString());
        if (plan == null || plan["movement"].ToString() == "follow_route") return new JsonObject { ["error"] = "combat_candidate_missing" };
        var movement = result["movements"].AsArray().First(m => m["id"].ToString() == plan["movement"].ToString()).AsObject();
        if (movement["safe_landing"]?.GetValue<bool>() != true) return new JsonObject { ["error"] = "combat_candidate_landing_unresolved" };
        var invalid = CheckState(forecast, movement, out _);
        if (invalid != null)
        {
            if (prepared?.Id == forecast.Id) prepared = null;
            DiagLog.Write("[combat_handoff_reforecast] " + invalid["reason"]?.ToString());
            return null;
        }
        prepared = forecast;
        DiagLog.Write("[combat_candidate_reuse] " + new JsonObject { ["forecast_id"] = forecast.Id, ["age_frames"] = age,
            ["handoff_frames"] = forecast.HandoffFrames, ["plan_id"] = reference["plan_id"].DeepClone() });
        return args;
    }

    static async Task<JsonObject> RefreshReady(JsonObject args, Func<JsonObject> observe, CancellationToken token)
    {
        long started = Stopwatch.GetTimestamp();
        string requestedContext = args["combat_candidate"]?["context"]?.ToString();
        CancellationTokenSource refreshLifetime = null;
        bool reserved = await NativeAgent.OnMain(() =>
        {
            if (requestedContext == context && prepared?.Id == args["combat_candidate"]?["forecast_id"]?.GetValue<long>()) return false;
            var player = Main.LocalPlayer;
            bool weaponAnimation = (player.itemAnimation > 0 || player.itemTime > 0)
                && CombatLoadout.CanUse(player, player.HeldItem) && !ItemUseCoordinator.IsActive;
            if (!(FightCoordinator.IsActive || FightCoordinator.IsIdleDefending || weaponAnimation)
                || FightCoordinator.NavigationSnapshotPending) return false;
            FightCoordinator.NavigationSnapshotPending = true;
            DiagLog.Write("[combat_capture_boundary] waiting tick=" + Main.GameUpdateCount + " animation=" + player.itemAnimation
                + " item_time=" + player.itemTime + " weapon=" + player.HeldItem.type);
            return true;
        }, token);
        (Forecast Job, JsonObject Error) request;
        try
        {
            while (reserved && !await NativeAgent.OnMain(() => Main.LocalPlayer.dead
                || Main.LocalPlayer.itemAnimation == 0 && Main.LocalPlayer.itemTime == 0, token))
                await NativeAgent.NextUpdate(token);
            request = await NativeAgent.OnMain(() =>
            {
                var reference = args["combat_candidate"].AsObject();
                long id = reference["forecast_id"].GetValue<long>();
                if (requestedContext == context && prepared?.Id == id) return (Job: (Forecast)null, Error: (JsonObject)null);
                if (requestedContext != context || !retained.TryGetValue(id, out var original))
                    return (Job: (Forecast)null, Error: new JsonObject { ["error"] = "combat_forecast_replaced" });
                var plan = original.Work.Result["plans"].AsArray().FirstOrDefault(p => p["id"].ToString() == reference["plan_id"]?.ToString());
                if (plan == null || plan["movement"].ToString() == "follow_route")
                    return (Job: (Forecast)null, Error: new JsonObject { ["error"] = "combat_candidate_missing" });
                var player = Main.LocalPlayer;
                if (player.dead) return (Job: (Forecast)null, Error: new JsonObject { ["error"] = "combat_candidate_player_dead" });
                var walk = StateSpacePlanner.PeekWalkIntent();
                int[] prefix = StateSpacePlanner.PeekMovementControls(12);
                if (prefix.Length < 6 && walk != null) prefix = Enumerable.Repeat(walk.Value.Direction > 0 ? 2 : 1, 12).ToArray();
                int recordedPrefixLength = prefix.Length;
                if (recordedPrefixLength < 6) Array.Resize(ref prefix, 12);
                try
                {
                    long captureStarted = Stopwatch.GetTimestamp();
                    int x = (int)player.Center.X / 16, y = (int)player.Center.Y / 16;
                    var snapshot = VanillaFrame.Capture(player, Rectangle.Intersect(new Rectangle(x - 32, y - 16, 64, 96),
                        new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY)), true);
                    var anchor = VanillaPrediction.Observe(player, false);
                    long freshId = ++sequence, tick = (long)Main.GameUpdateCount;
                    var scene = observe();
                    refreshLifetime = CancellationTokenSource.CreateLinkedTokenSource(token, lifetime.Token);
                    var job = new Forecast(freshId, tick, snapshot, scene, prefix, original.Destination,
                        Generate(freshId, tick, snapshot, scene, prefix, original.Destination, walk, NeedsLavaCoastCheck(player),
                            Stopwatch.GetElapsedTime(captureStarted).TotalMilliseconds, refreshLifetime.Token, plan["movement"].ToString(),
                            fallbackKnownFrames: recordedPrefixLength < 6 ? recordedPrefixLength : null), anchor);
                    reservedUntilTick = tick + prefix.Length;
                    return (Job: job, Error: (JsonObject)null);
                }
                catch (NotSupportedException error)
                { return (Job: (Forecast)null, Error: new JsonObject { ["error"] = "combat_candidate_capture_unavailable", ["reason"] = error.Message,
                    ["attack_boundary_reserved"] = reserved, ["item_animation"] = player.itemAnimation,
                    ["item_time"] = player.itemTime, ["weapon_type"] = player.HeldItem.type,
                    ["primary_item_use"] = ItemUseCoordinator.IsActive }); }
            }, token);
        }
        finally
        {
            if (reserved) await NativeAgent.OnMain(() =>
            {
                FightCoordinator.NavigationSnapshotPending = false;
                DiagLog.Write("[combat_capture_boundary] released tick=" + Main.GameUpdateCount
                    + " elapsed_ms=" + Stopwatch.GetElapsedTime(started).TotalMilliseconds);
                return true;
            }, default);
        }
        if (request.Error != null) return request.Error;
        if (request.Job == null) return args;
        try
        {
            var result = await request.Job.Work;
            return await NativeAgent.OnMain(() =>
            {
                if (requestedContext != context) return new JsonObject { ["error"] = "combat_forecast_replaced" };
                var movement = result["movements"][0].AsObject();
                if (movement["safe_landing"]?.GetValue<bool>() != true)
                {
                    var trace = movement["trajectory"].AsArray();
                    int grounded = trace.Skip(request.Job.Prefix.Length + 23).Count(f => f["grounded"]?.GetValue<bool>() == true);
                    var rejection = new JsonObject { ["error"] = "combat_candidate_landing_unresolved",
                        ["reason"] = movement["landing_reason"]?.DeepClone(),
                        ["execution_forecast_id"] = request.Job.Id, ["observed_frames"] = trace.Count,
                        ["requested_frames"] = request.Job.Prefix.Length + 72, ["grounded_frames_after_input"] = grounded,
                        ["start_hp"] = request.Job.Scene["player"]["hp"].DeepClone(),
                        ["min_hp"] = trace.Count == 0 ? null : trace.Min(f => f["hp"].GetValue<int>()) };
                    DiagLog.Write("[combat_candidate_landing_rejected] " + rejection.ToJsonString());
                    return rejection;
                }
                var invalid = CheckState(request.Job, movement, out int offset);
                if (invalid != null)
                {
                    invalid["execution_forecast_id"] = request.Job.Id;
                    invalid["age_frames"] = offset; invalid["lead_frames"] = request.Job.Prefix.Length;
                    invalid["elapsed_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    invalid["batch_queue_ms"] = result["batch_queue_ms"]?.DeepClone();
                    invalid["batch_engine_ms"] = result["batch_engine_ms"]?.DeepClone();
                    DiagLog.Write("[combat_candidate_refresh_rejected] " + invalid.ToJsonString());
                    return invalid;
                }
                var reference = args["combat_candidate"].AsObject();
                if (!retained.TryGetValue(reference["forecast_id"].GetValue<long>(), out var original))
                    return new JsonObject { ["error"] = "combat_forecast_replaced" };
                var plan = original.Work.Result["plans"].AsArray().First(p => p["id"].ToString() == reference["plan_id"].ToString());
                result["plans"] = new JsonArray(plan.DeepClone());
                prepared = request.Job;
                var refreshed = args.DeepClone().AsObject();
                refreshed["combat_candidate"]["decision_forecast_id"] = reference["forecast_id"].DeepClone();
                refreshed["combat_candidate"]["forecast_id"] = prepared.Id;
                refreshed["combat_candidate"]["lead_frames"] = prepared.Prefix.Length;
                DiagLog.Write("[combat_candidate_refresh] " + new JsonObject { ["decision_forecast_id"] = reference["forecast_id"].DeepClone(),
                    ["execution_forecast_id"] = prepared.Id, ["lead_frames"] = prepared.Prefix.Length,
                    ["age_frames"] = offset, ["elapsed_ms"] = Stopwatch.GetElapsedTime(started).TotalMilliseconds }.ToJsonString());
                return refreshed;
            }, token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return new JsonObject { ["error"] = "combat_forecast_replaced" }; }
        finally { reservedUntilTick = 0; refreshLifetime?.Dispose(); }
    }

    static JsonObject CheckState(Forecast forecast, JsonObject movement, out int offset)
    {
        offset = checked((int)((long)Main.GameUpdateCount - forecast.Tick));
        var trajectory = movement["trajectory"].AsArray();
        if (offset < 0 || offset >= Math.Min(trajectory.Count, forecast.Prefix.Length + 24))
            return new JsonObject { ["error"] = "combat_candidate_expired", ["age_frames"] = offset };
        var expected = offset == 0 ? forecast.Anchor : trajectory[offset - 1].AsObject();
        var player = Main.LocalPlayer;
        string reason = null, mismatch = null;
        if (expected == null || !VanillaAsyncMovement.StateMatches(player, expected, true, out reason, out mismatch))
            return new JsonObject { ["error"] = "combat_candidate_changed", ["reason"] = expected == null ? "missing_anchor" : reason,
                ["difference"] = expected == null ? null : mismatch,
                ["observed"] = VanillaPrediction.Observe(player, false), ["expected"] = expected?.DeepClone() };
        if (!VanillaFrame.ContextMatches(forecast.Snapshot, player, out reason, trajectory, firstFrame: offset))
            return new JsonObject { ["error"] = "combat_candidate_changed", ["reason"] = reason };
        if (LiveLethalContact(player, trajectory, offset) is JsonObject contact)
        {
            FightCoordinator.PreserveContactEscape(player, contact["npc"].GetValue<int>(), contact["type"].GetValue<int>());
            return new JsonObject { ["error"] = "combat_candidate_lethal_contact", ["contact"] = contact };
        }
        return null;
    }

    internal static JsonObject ValidatePrepared(JsonObject args) => ValidatePrepared(args, out _);

    static JsonObject ValidatePrepared(JsonObject args,
        out (Forecast Forecast, JsonNode Plan, JsonObject Movement, int Offset, int WeaponType) input)
    {
        input = default;
        var reference = args["combat_candidate"].AsObject();
        if (reference["context"]?.ToString() != context || prepared?.Id != reference["forecast_id"].GetValue<long>())
            return new JsonObject { ["error"] = "combat_forecast_replaced" };
        var forecast = prepared;
        var result = forecast.Work.Result;
        var plan = result["plans"].AsArray().FirstOrDefault(p => p["id"].ToString() == reference["plan_id"]?.ToString());
        if (plan == null || plan["movement"].ToString() == "follow_route") return new JsonObject { ["error"] = "combat_candidate_missing" };
        var movement = result["movements"].AsArray().First(m => m["id"].ToString() == plan["movement"].ToString()).AsObject();
        if (!movement["safe_landing"].GetValue<bool>()) return new JsonObject { ["error"] = "combat_candidate_landing_unresolved" };
        var invalid = CheckState(forecast, movement, out int offset);
        if (invalid != null) return invalid;
        if (forecast.HandoffFrames > 0 && offset >= forecast.HandoffFrames)
            return new JsonObject { ["error"] = "combat_handoff_window_closed", ["age_frames"] = offset, ["handoff_frames"] = forecast.HandoffFrames };
        var player = Main.LocalPlayer;
        int type = plan["weapon_type"].GetValue<int>();
        if (type > 0 && !player.inventory.Take(50).Any(w => w.type == type && CombatLoadout.CanUse(player, w)))
            return new JsonObject { ["error"] = "combat_candidate_weapon_unavailable" };
        input = (forecast, plan, movement, offset, type);
        return null;
    }

    public static JsonObject Prepare(JsonObject args)
    {
        var invalid = ValidatePrepared(args, out var input);
        if (invalid != null) return invalid;
        var (forecast, plan, movement, offset, type) = input;
        var trajectory = movement["trajectory"].AsArray();
        var steps = new JsonArray();
        foreach (int keys in movement["controls"].AsArray().Skip(offset).Select(k => k.GetValue<int>()))
        {
            var names = new JsonArray();
            foreach (var (mask, name) in new[] { (1, "left"), (2, "right"), (4, "jump"), (8, "up"), (16, "down") })
                if ((keys & mask) != 0) names.Add(name);
            if (steps.Count > 0 && JsonNode.DeepEquals(steps[^1]["keys"], names))
                steps[^1]["until"]["frames"] = steps[^1]["until"]["frames"].GetValue<int>() + 1;
            else steps.Add(new JsonObject { ["keys"] = names, ["until"] = new JsonObject { ["frames"] = 1 } });
        }
        CombatLoadout.ChooseContextually(type);
        executing = forecast; executingMovement = movement; executionAbort = null;
        prepared = null;
        var payload = args.DeepClone().AsObject(); payload["steps"] = steps;
        DiagLog.Write("[combat_candidate_apply] " + new JsonObject { ["forecast_id"] = forecast.Id,
            ["plan_id"] = plan["id"].DeepClone(), ["age_frames"] = offset, ["remaining_frames"] = trajectory.Count - offset,
            ["start_hp"] = forecast.Scene["player"]["hp"].DeepClone(),
            ["life_regen_raw"] = forecast.Scene["player"]["life_regen_raw"]?.DeepClone(),
            ["predicted_end_hp"] = trajectory[^1]["hp"].DeepClone() });
        return payload;
    }

    public static JsonObject Receipt(JsonObject args, JsonObject result)
    {
        result["decision_forecast_id"] = args["combat_candidate"]?["decision_forecast_id"]?.DeepClone();
        result["execution_forecast_id"] = args["combat_candidate"]?["forecast_id"]?.DeepClone();
        if (executionAbort?["forecast_id"]?.ToString() != args["combat_candidate"]?["forecast_id"]?.ToString()) return result;
        result["error"] = "combat_candidate_changed_during_execution";
        result["forecast_abort"] = executionAbort.DeepClone();
        return result;
    }
}
