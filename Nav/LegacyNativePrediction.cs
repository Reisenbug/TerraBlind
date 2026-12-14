using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

internal static class LegacyNativePrediction
{
    internal const int MaxReplayFrames = 240;
    static readonly bool Profile = Environment.GetEnvironmentVariable("TB_NAV_PROFILE") == "1";
    sealed class ActorState
    {
        public Task<JsonObject> pending;
        public CancellationTokenSource cancellation;
        public StateSpacePlanner.SSResult plan;
        public JsonObject snapshot;
        public JsonObject anchor;
        public long requestedAt;
        public bool searchingPlacement;
        public int fieldGoalX;
        public int fieldGoalY;
        public StateSpacePlanner.SSResult deferred;
        public Vector2 deferredPosition;
        public long deferredTick;
        public bool deferredItemCooldown;
        public bool Rejected;
        public bool UnsupportedPlacement;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static ref Task<JsonObject> pending => ref BotState.pending;
    internal static bool Computing => pending is { IsCompleted: false };
    internal static bool PredictingWalkToward(Player player, int x)
    {
        if (!Computing || searchingPlacement || plan?.Steps[0].Frames is not { Count: > 0 } frames
            || player.position.X != plan.StartPx || player.position.Y != plan.StartPy) return false;
        var first = frames[0];
        return first.Right != first.Left && (first.Right ? 1 : -1) == Math.Sign(x * 16 + 8 - player.Center.X)
            && !frames.Exists(f => f.Jump || f.Down || f.Place || f.Grapple.HasValue);
    }
    internal static bool HoldingAnchor => pending != null || deferred != null;
    static ref CancellationTokenSource cancellation => ref BotState.cancellation;
    static ref StateSpacePlanner.SSResult plan => ref BotState.plan;
    static ref JsonObject snapshot => ref BotState.snapshot;
    static ref JsonObject anchor => ref BotState.anchor;
    static ref long requestedAt => ref BotState.requestedAt;
    static ref bool searchingPlacement => ref BotState.searchingPlacement;
    static ref int fieldGoalX => ref BotState.fieldGoalX;
    static ref int fieldGoalY => ref BotState.fieldGoalY;
    static ref StateSpacePlanner.SSResult deferred => ref BotState.deferred;
    static ref Vector2 deferredPosition => ref BotState.deferredPosition;
    static ref long deferredTick => ref BotState.deferredTick;
    static ref bool deferredItemCooldown => ref BotState.deferredItemCooldown;
    internal static bool Rejected { get => BotState.Rejected; private set => BotState.Rejected = value; }
    internal static bool UnsupportedPlacement { get => BotState.UnsupportedPlacement; private set => BotState.UnsupportedPlacement = value; }

    internal static void Reset()
    {
        cancellation?.Cancel();
        var source = cancellation;
        if (pending != null)
            _ = pending.ContinueWith(task => { _ = task.Exception; source?.Dispose(); }, TaskScheduler.Default);
        else source?.Dispose();
        pending = null; cancellation = null; plan = null; snapshot = anchor = null;
        searchingPlacement = false; deferred = null;
    }

    static bool DeferCapture(Player player, StateSpacePlanner.SSResult candidate, int goalX, int goalY, bool allowItemCooldown)
    {
        if (deferred != null || player.fallStart == (int)(player.position.Y / 16f)) return false;
        deferred = candidate; deferredPosition = player.position; deferredTick = Main.GameUpdateCount;
        deferredItemCooldown = allowItemCooldown; fieldGoalX = goalX; fieldGoalY = goalY;
        DiagLog.Write($"[legacy-native-defer] reason=landing_refresh fall_start={player.fallStart} y={player.position.Y:0.###} tick={deferredTick}");
        return true;
    }

    static bool CanCapture(Player player, bool allowItemCooldown)
        => Main.netMode == 0 && player.velocity == Vector2.Zero && player.releaseJump
            && (allowItemCooldown || player.itemAnimation <= 0 && player.itemTime <= 0);

    internal static bool CanVerify(Player player)
        => CanCapture(player, allowItemCooldown: false) && VanillaNavigationDemo.Instance.WorkerReady;

    internal static bool Start(Player player, StateSpacePlanner.SSResult candidate, int goalX, int goalY, bool allowItemCooldown = false)
    {
        if (!CanCapture(player, allowItemCooldown) || candidate.Steps.Count != 1) return false;
        if (!VanillaNavigationDemo.Instance.WorkerReady)
        {
            DiagLog.Write("[legacy-native-skip] worker_starting; execute_existing_candidate");
            return false;
        }
        var step = candidate.Steps[0];
        if (player.AnyExtraJumpUsable() && candidate.GoalWy < ActExecutor.OriginCy(player)
            && step.Frames?.Exists(frame => frame.Jump) == true)
            return StartPillar(player, candidate, goalX, goalY, allowItemCooldown);
        if (step.Pillar && step.MineTiles?.Count is not > 0
            && step.TargetCy < ActExecutor.OriginCy(player))
        {
            if (step.TargetCx == goalX && step.TargetCy == goalY && ActExecutor.OriginCx(player) == goalX
                && player.Bottom.Y == (goalY + 2) * 16f && !Main.tile[goalX, goalY + 1].HasTile
                && Predicates.IsGround(goalX, goalY + 2))
                return false;
            return StartPillar(player, candidate, goalX, goalY, allowItemCooldown);
        }
        var frames = step.Frames;
        if (step.Dig || step.Pillar || step.Bridge || frames == null || frames.Count is < 1 or > MaxReplayFrames) return false;
        if (!FallSafety.SafeTrajectory(player, player.position, frames) && NavigationSurvival.CanMitigateFall(player))
            return false;
        var placements = frames.Where(frame => frame.Place).Select(frame => new Point(frame.PlaceCx, frame.PlaceCy)).Distinct().ToArray();
        if (placements.Length > 1) return false;
        if (placements.Length == 1 && frames[0].Place) return false;
        int placeSlot = placements.Length == 0 ? -1 : NavCoordinator.FindPlatformSlot(player);
        if (placements.Length > 0 && placeSlot < 0) return false;
        if (DeferCapture(player, candidate, goalX, goalY, allowItemCooldown)) return true;
        try
        {
            requestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            float minX = Math.Min(player.position.X, frames.Min(frame => frame.Px));
            float minY = Math.Min(player.position.Y, frames.Min(frame => frame.Py));
            float maxX = Math.Max(player.Right.X, frames.Max(frame => frame.Px) + player.width);
            float maxY = Math.Max(player.Bottom.Y, frames.Max(frame => frame.Py) + player.height);
            var area = Rectangle.Intersect(new Rectangle((int)Math.Floor(minX / 16) - 8,
                (int)Math.Floor(minY / 16) - 8, (int)Math.Ceiling((maxX - minX) / 16) + 18,
                (int)Math.Ceiling((maxY - minY) / 16) + 18), new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY));
            if (area.Width > 256 || area.Height > 256) return false;
            long start = Profile ? GC.GetAllocatedBytesForCurrentThread() : 0;
            snapshot = VanillaFrame.Capture(player, area, true);
            long captured = Profile ? GC.GetAllocatedBytesForCurrentThread() : 0;
            anchor = VanillaPrediction.Observe(player, false);
            plan = candidate;
            fieldGoalX = goalX; fieldGoalY = goalY;
            cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            long anchored = Profile ? GC.GetAllocatedBytesForCurrentThread() : 0;
            var request = new JsonObject {
                ["command"] = "replay", ["snapshot"] = snapshot, ["detailed"] = false,
                ["stop_on_damage"] = DamageBudget(candidate, player.statLife) == 0,
                ["controls"] = new JsonArray(frames.Select(frame => JsonValue.Create(
                    (frame.Left ? 1 : 0) | (frame.Right ? 2 : 0) | (frame.Jump ? 4 : 0) | (frame.Down ? 16 : 0))).ToArray())
            };
            if (placements.Length == 1)
            {
                request["command"] = "placement_sequence";
                request["native_use"] = true; request["legacy_use"] = true;
                request["place_after"] = frames.FindIndex(frame => frame.Place);
                request["place_slot"] = placeSlot;
                request["tile_x"] = placements[0].X; request["tile_y"] = placements[0].Y;
            }
            long composed = Profile ? GC.GetAllocatedBytesForCurrentThread() : 0;
            pending = placements.Length == 0 && player.HasBuff(BuffID.Poisoned)
                ? ReplayPoisonedTravel(request, player.statLife, cancellation.Token)
                : placements.Length > 0 ? ReplayPlacementThroughLanding(request, frames[^1], cancellation.Token)
                : VanillaNavigationDemo.Instance.Observe(request, cancellation.Token);
            if (Profile)
                DiagLog.Write($"[native-bytes] capture={captured-start} anchor={anchored-captured} request={composed-anchored} dispatch={GC.GetAllocatedBytesForCurrentThread()-composed}");
            DiagLog.Write($"[legacy-native-start] frames={frames.Count} placement={placements.Length == 1} target=({candidate.GoalWx},{candidate.GoalWy})");
            return true;
        }
        catch (Exception error)
        {
            DiagLog.Write("[legacy-native-unavailable] " + error.Message);
            Reset(); return false;
        }
    }

    static async Task<JsonObject> ReplayPlacementThroughLanding(JsonObject request, PhysicsSimulator.ControlInput expected,
        CancellationToken token)
    {
        var forecast = VanillaNavigationDemo.Instance;
        var result = await forecast.Observe(request, token);
        var controls = request["controls"].AsArray();
        if (result["status"]?.GetValue<string>() != "complete" || result["placed"]?.GetValue<bool>() != true
            || result["supported"]?.GetValue<bool>() != false || result["frames"] is not JsonArray { Count: > 0 } samples)
            return result;
        var last = samples[^1];
        if (last["y"].GetValue<float>() >= expected.Py || Math.Abs(last["x"].GetValue<float>() - expected.Px) > 16f)
            return result;
        int originalLength = controls.Count;
        int extension = Math.Min(originalLength, MaxReplayFrames - originalLength);
        if (extension == 0) return result;
        for (int i = 0; i < extension; i++) controls.Add(0);
        var extended = await forecast.Observe(request, token);
        if (extended["status"]?.GetValue<string>() != "complete" || extended["placed"]?.GetValue<bool>() != true
            || extended["supported"]?.GetValue<bool>() != true || extended["frames"] is not JsonArray landed
            || landed.Count != controls.Count) return result;
        int length = Math.Max(originalLength, SettledPlacementLength(landed, controls, request["place_after"].GetValue<int>()));
        while (landed.Count > length) landed.RemoveAt(landed.Count - 1);
        extended["settling_frames"] = length - originalLength;
        return extended;
    }

    static async Task<JsonObject> ReplayPoisonedTravel(JsonObject replay, int startingHealth, CancellationToken token)
    {
        var controls = replay["controls"].AsArray();
        var batch = await VanillaNavigationDemo.Instance.Observe(new JsonObject {
            ["command"] = "combat_replays", ["snapshot"] = replay["snapshot"].DeepClone(), ["trace_damage"] = true,
            ["branches"] = new JsonArray(
                new JsonObject { ["id"] = "travel", ["controls"] = controls.DeepClone() },
                new JsonObject { ["id"] = "stay", ["controls"] = new JsonArray(Enumerable.Range(0, controls.Count)
                    .Select(_ => (JsonNode)JsonValue.Create(0)).ToArray()) })
        }, token);
        var branches = batch["branches"].AsArray();
        var travel = branches.First(branch => branch["id"].ToString() == "travel").AsObject();
        var stay = branches.First(branch => branch["id"].ToString() == "stay").AsObject();
        if (travel["outcome"]?.ToString() == "complete" && stay["outcome"]?.ToString() == "complete"
            && travel["hurt_events"] is JsonArray { Count: 0 } && stay["hurt_events"] is JsonArray { Count: 0 }
            && travel["health_frames"] is JsonArray routeHealth && routeHealth.Count == controls.Count
            && stay["health_frames"] is JsonArray stayHealth && stayHealth.Count == controls.Count
            && routeHealth.Zip(stayHealth).All(pair => Breathes(pair.First) && Breathes(pair.Second)
                && pair.First["hp"].GetValue<int>() >= pair.Second["hp"].GetValue<int>()))
            travel["verified_passive_loss"] = Math.Max(0, startingHealth - routeHealth.Min(frame => frame["hp"].GetValue<int>()));
        return travel;

        static bool Breathes(JsonNode frame) => frame["breath"].GetValue<int>() > 0 && !frame["suffocating"].GetValue<bool>();
    }

    static bool StartPillar(Player player, StateSpacePlanner.SSResult candidate, int goalX, int goalY, bool allowItemCooldown)
    {
        int slot = NavCoordinator.FindPlatformSlot(player);
        if (slot < 0 && !player.AnyExtraJumpUsable() || !VanillaTerrainPlan.HasSupport(player)) return false;
        if (DeferCapture(player, candidate, goalX, goalY, allowItemCooldown)) return true;
        try
        {
            requestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            int x = (int)(player.Center.X / 16), y = (int)(player.Bottom.Y / 16);
            var area = Rectangle.Intersect(new Rectangle(x - 32, y - 64, 65, 81),
                new Rectangle(0, 0, Main.maxTilesX, Main.maxTilesY));
            snapshot = VanillaFrame.Capture(player, area, true);
            anchor = VanillaPrediction.Observe(player, false);
            plan = candidate; searchingPlacement = true; fieldGoalX = goalX; fieldGoalY = goalY;
            cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            pending = SearchPlacement(snapshot, slot, x, y,
                Math.Sign(candidate.Steps[0].TargetCx - x), player.AnyExtraJumpUsable(), cancellation.Token);
            DiagLog.Write($"[legacy-native-pillar] target=({candidate.GoalWx},{candidate.GoalWy})");
            return true;
        }
        catch (Exception error)
        {
            DiagLog.Write("[legacy-native-unavailable] " + error.Message);
            Reset(); return false;
        }
    }

    static async Task<JsonObject> SearchPlacement(JsonObject state, int slot, int x, int y, int direction, bool extraJump, CancellationToken token)
    {
        var forecast = VanillaNavigationDemo.Instance;
        var proposal = await forecast.Observe(new JsonObject { ["command"] = "terrain_plan", ["snapshot"] = state.DeepClone(),
            ["jump_place"] = true, ["search_jump_place"] = true, ["tile_x"] = x, ["tile_y"] = y - 1,
            ["tile_type"] = Terraria.ID.TileID.Platforms, ["route_direction"] = direction,
            ["allow_natural_landing"] = extraJump, ["allow_placement"] = slot >= 0 }, token);
        if (proposal["status"]?.GetValue<string>() != "planned") return proposal;
        if (proposal["native_frames"] is JsonArray nativeFrames)
        {
            var result = new JsonObject { ["status"] = "complete", ["placed"] = true, ["supported"] = true,
                ["frames"] = nativeFrames.DeepClone(), ["consumed"] = proposal["consumed"].DeepClone() };
            proposal.Remove("native_frames");
            result["proposal"] = proposal;
            return result;
        }
        if (proposal["jump_place"]?.GetValue<bool>() == false)
        {
            var movement = await forecast.Observe(new JsonObject { ["command"] = "replay", ["snapshot"] = state,
                ["controls"] = proposal["controls"].DeepClone(), ["detailed"] = false, ["stop_on_damage"] = true }, token);
            movement["status"] = movement["outcome"]?.DeepClone();
            movement["proposal"] = proposal;
            return movement;
        }
        var replay = await forecast.Observe(new JsonObject { ["command"] = "placement_sequence", ["snapshot"] = state,
            ["native_use"] = true, ["legacy_use"] = true, ["place_slot"] = slot,
            ["tile_x"] = proposal["tile_x"].DeepClone(), ["tile_y"] = proposal["tile_y"].DeepClone(),
            ["place_after"] = proposal["place_after"].DeepClone(), ["controls"] = proposal["controls"].DeepClone() }, token);
        replay["proposal"] = proposal;
        return replay;
    }

    static StateSpacePlanner.SSResult PlacementResult(JsonObject result)
    {
        bool placement = result["proposal"]?["jump_place"]?.GetValue<bool>() != false;
        if (result["status"]?.GetValue<string>() != "complete"
            || placement && (result["placed"]?.GetValue<bool>() != true || result["supported"]?.GetValue<bool>() != true)) return null;
        var samples = result["frames"].AsArray();
        if (samples.Count == 0 || samples.Any(frame => frame["dead"].GetValue<bool>()
            || frame["hp"].GetValue<int>() < anchor["hp"].GetValue<int>())) return null;
        var last = samples[^1];
        var cell = StateSpacePlanner.StandCell(last["x"].GetValue<float>(), last["y"].GetValue<float>());
        var field = MazeWand.PeekFieldOrNull(fieldGoalX, fieldGoalY, RecedingNav.BreathableRoute);
        if (field == null || !field.TryGetValue(cell, out int cost) || cost >= plan.CurH) return null;
        var proposal = result["proposal"];
        int placeAt = placement ? proposal["place_after"].GetValue<int>() : -1;
        var placements = proposal["placements"] as JsonArray;
        var controls = proposal["controls"].AsArray();
        if (controls.Count != samples.Count) return null;
        var frames = new System.Collections.Generic.List<PhysicsSimulator.ControlInput>();
        int frameCount = SettledPlacementLength(samples, controls, placements?[^1]["frame"].GetValue<int>() ?? placeAt);
        bool ordinaryPillar = plan.Steps[0].Pillar && placement && cell.Item1 == plan.GoalWx
            && Main.LocalPlayer is { gravDir: 1f, wet: false, honeyWet: false }
            && !Main.LocalPlayer.AnyExtraJumpUsable();
        if ((!plan.Steps[0].Pillar || ordinaryPillar)
            && field.TryGetValue((plan.GoalWx, plan.GoalWy), out int previousCost)
            && (plan.CurH - cost) / (float)frameCount
                <= (plan.CurH - previousCost) / Math.Max(1f, plan.CostFrames)) return null;
        for (int i = 0; i < frameCount; i++)
        {
            int keys = controls[i].GetValue<int>();
            var placed = placements?.FirstOrDefault(item => item["frame"].GetValue<int>() == i);
            frames.Add(new PhysicsSimulator.ControlInput { Left = (keys & 1) != 0, Right = (keys & 2) != 0,
                Jump = (keys & 4) != 0, Down = (keys & 16) != 0,
                Px = samples[i]["x"].GetValue<float>(), Py = samples[i]["y"].GetValue<float>(),
                Vx = samples[i]["vx"].GetValue<float>(), Vy = samples[i]["vy"].GetValue<float>(),
                Place = placements != null ? placed != null : i == placeAt,
                PlaceCx = placed?["x"].GetValue<int>() ?? (placement ? proposal["tile_x"].GetValue<int>() : 0),
                PlaceCy = placed?["y"].GetValue<int>() ?? (placement ? proposal["tile_y"].GetValue<int>() : 0) });
        }
        var replacement = new StateSpacePlanner.SSResult { Found = true, StartPx = anchor["x"].GetValue<float>(),
            StartPy = anchor["y"].GetValue<float>(), GoalWx = cell.Item1, GoalWy = cell.Item2,
            CurH = plan.CurH, Altered = placements?.Count ?? (placement ? 1 : 0), CostFrames = frames.Count, ExecFrames = frames, NativeVerified = true };
        replacement.Steps.Add(new StateSpacePlanner.ExecStep { TargetCx = cell.Item1, TargetCy = cell.Item2,
            Frames = frames, LandPx = frames[^1].Px, LandPy = frames[^1].Py });
        return replacement;
    }

    static int SettledPlacementLength(JsonArray samples, JsonArray controls, int placeAt)
    {
        int count = samples.Count;
        while (count > placeAt + 2 && (controls[count - 1].GetValue<int>() & ~4) == 0
            && (controls[count - 2].GetValue<int>() & ~4) == 0)
        {
            var last = samples[count - 1];
            var previous = samples[count - 2];
            if (last["vx"].GetValue<float>() != 0 || last["vy"].GetValue<float>() != 0
                || previous["vx"].GetValue<float>() != 0 || previous["vy"].GetValue<float>() != 0
                || last["x"].GetValue<float>() != previous["x"].GetValue<float>()
                || last["y"].GetValue<float>() != previous["y"].GetValue<float>()) break;
            count--;
        }
        return count;
    }

    internal static bool Poll(Player player, out StateSpacePlanner.SSResult ready)
    {
        ready = null;
        Rejected = false;
        UnsupportedPlacement = false;
        if (deferred != null)
        {
            if (deferredTick == Main.GameUpdateCount) return true;
            try
            {
                if (player.position != deferredPosition)
                {
                    DiagLog.Write($"[legacy-native-defer-cancel] reason=position_changed from={deferredPosition} actual={player.position}");
                    return false;
                }
                return Start(player, deferred, fieldGoalX, fieldGoalY, deferredItemCooldown);
            }
            finally { deferred = null; }
        }
        if (pending == null) return false;
        if (!pending.IsCompleted && !cancellation.IsCancellationRequested) return true;
        try
        {
            bool stateMatches = VanillaAsyncMovement.StateMatches(player, anchor, true, out var reason, out var mismatch);
            JsonArray trajectory = null;
            JsonObject completed = pending.IsCompletedSuccessfully ? pending.Result : null;
            if (searchingPlacement && completed?["status"]?.ToString() == "complete"
                && completed["frames"] is JsonArray { Count: > 0 } placementFrames
                && completed["proposal"] is JsonObject proposal)
            {
                trajectory = new JsonArray(new JsonObject { ["x"] = anchor["x"].DeepClone(), ["y"] = anchor["y"].DeepClone() });
                foreach (var frame in placementFrames) trajectory.Add(frame.DeepClone());
                if (proposal["placements"] is JsonArray placements)
                    foreach (var placement in placements)
                        trajectory.Add(new JsonObject { ["x"] = 16f * placement["x"].GetValue<int>(),
                            ["y"] = 16f * placement["y"].GetValue<int>() });
                else if (proposal["jump_place"]?.GetValue<bool>() != false && proposal["tile_x"] != null && proposal["tile_y"] != null)
                    trajectory.Add(new JsonObject { ["x"] = 16f * proposal["tile_x"].GetValue<int>(),
                        ["y"] = 16f * proposal["tile_y"].GetValue<int>() });
            }
            else if (!searchingPlacement && plan.Steps.Count == 1 && plan.Steps[0].Frames is { Count: > 0 } controls
                && !controls.Exists(frame => frame.Place))
            {
                trajectory = new JsonArray(new JsonObject { ["x"] = plan.StartPx, ["y"] = plan.StartPy });
                foreach (var frame in controls)
                    trajectory.Add(new JsonObject { ["x"] = frame.Px, ["y"] = frame.Py });
                if (completed?["frames"] is JsonArray nativeFrames)
                    foreach (var frame in nativeFrames) trajectory.Add(frame.DeepClone());
            }
            bool terrainMatches = VanillaFrame.ContextMatches(snapshot, player, out var terrainDifference, trajectory);
            if (!stateMatches || !terrainMatches)
            {
                DiagLog.Write($"[legacy-native-discard] state={reason} detail={mismatch} terrain={(terrainMatches ? "unchanged" : terrainDifference)} worker_status={completed?["status"]} path_scoped={trajectory != null} total_ms={System.Diagnostics.Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds:0.###}");
                return true;
            }
            cancellation.Token.ThrowIfCancellationRequested();
            var result = pending.GetAwaiter().GetResult();
            if (searchingPlacement)
            {
                var replacement = PlacementResult(result);
                if (replacement != null && DiagLog.Trace)
                {
                    string directory = System.IO.Path.Combine(Main.SavePath, "NavSnapshots");
                    System.IO.Directory.CreateDirectory(directory);
                    System.IO.File.WriteAllText(System.IO.Path.Combine(directory, $"native-placement-{Main.GameUpdateCount}.json"),
                        new JsonObject { ["snapshot"] = snapshot.DeepClone(), ["result"] = result.DeepClone(),
                            ["goal_x"] = fieldGoalX, ["goal_y"] = fieldGoalY }.ToJsonString());
                }
                ready = replacement ?? plan;
                if (replacement != null)
                {
                    int available = anchor["available_jumps"]?.GetValue<int>() ?? 0, used = 0;
                    foreach (var frame in result["frames"].AsArray())
                    {
                        int current = frame["available_jumps"]?.GetValue<int>() ?? available;
                        used += Math.Max(0, available - current);
                        available = current;
                    }
                    DiagLog.Write($"[legacy-native-mobility] extra_used={used} frames={replacement.ExecFrames.Count} from_y={anchor["y"]} to_y={replacement.Steps[0].LandPy}");
                }
                DiagLog.Write($"[legacy-native-pillar-result] replaced={replacement != null} status={result["status"]} total_ms={System.Diagnostics.Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds:0.###}");
                return true;
            }
            var samples = result["frames"].AsArray();
            var frames = plan.Steps[0].Frames;
            var last = samples.Count > 0 ? samples[^1] : null;
            string outcome = (result["outcome"] ?? result["status"])?.GetValue<string>();
            int startingHealth = anchor["hp"].GetValue<int>();
            int passiveLoss = result["verified_passive_loss"]?.GetValue<int>() ?? 0;
            int healthFloor = startingHealth - Math.Max(passiveLoss, DamageBudget(plan, startingHealth));
            int settlingFrames = result["settling_frames"]?.GetValue<int>() ?? 0;
            bool validReplay = outcome == "complete" && samples.Count == frames.Count + settlingFrames
                && (result["placed"] == null || result["placed"].GetValue<bool>() && result["supported"].GetValue<bool>())
                && samples.All(frame => frame["hp"].GetValue<int>() >= healthFloor)
                && !last["dead"].GetValue<bool>()
                && (samples.All(frame => frame["hp"].GetValue<int>() >= startingHealth - passiveLoss)
                    || last["grounded"]?.GetValue<bool>() == true);
            bool agrees = validReplay && Math.Abs(last["x"].GetValue<float>() - frames[^1].Px) <= 16
                && Math.Abs(last["y"].GetValue<float>() - frames[^1].Py) <= 16;
            if (validReplay && !agrees && result["placed"] == null)
            {
                var landing = new Vector2(last["x"].GetValue<float>(), last["y"].GetValue<float>());
                var from = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
                var to = StateSpacePlanner.StandCell(landing.X, landing.Y);
                var field = MazeWand.PeekFieldOrNull(fieldGoalX, fieldGoalY, RecedingNav.BreathableRoute);
                if (last["vy"].GetValue<float>() == 0
                    && VanillaContactRegion.Supported(landing, player.width, player.height)
                    && field != null && field.TryGetValue(from, out int startCost)
                    && field.TryGetValue(to, out int endCost) && endCost < startCost
                    && !RecedingNav.BlocksCycleEdge(player, from, to))
                {
                    DiagLog.Write($"[legacy-native-corrected-landing] from={from} planned=({plan.GoalWx},{plan.GoalWy}) actual={to} cost={startCost}->{endCost}");
                    (plan.GoalWx, plan.GoalWy) = to;
                    (plan.Steps[0].TargetCx, plan.Steps[0].TargetCy) = to;
                    agrees = true;
                }
            }
            if (!agrees)
            {
                Rejected = true;
                UnsupportedPlacement = outcome == "complete" && result["placed"]?.GetValue<bool>() == true
                    && result["supported"]?.GetValue<bool>() == false;
                var from = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
                if (UnsupportedPlacement) RecedingNav.RejectUnsupportedLanding(player, from, (plan.GoalWx, plan.GoalWy));
                StateSpacePlanner.PenalizeEdges(new[] { (from.Item1, from.Item2, plan.GoalWx, plan.GoalWy) }, 200f);
                int minHp = samples.Count > 0 ? samples.Min(frame => frame["hp"].GetValue<int>()) : -1;
                DiagLog.Write($"[legacy-native-rejected] outcome={outcome} frames={samples.Count}/{frames.Count} hp={anchor["hp"]}->{minHp} dead={last?["dead"]} actual=({last?["x"]},{last?["y"]}) expected=({frames[^1].Px},{frames[^1].Py}) from=({from.Item1},{from.Item2}) goal=({plan.GoalWx},{plan.GoalWy}) placed={result["placed"]} supported={result["supported"]}");
                return true;
            }
            int originalLength = frames.Count;
            for (int i = 0; i < samples.Count; i++)
            {
                var frame = i < originalLength ? frames[i] : new PhysicsSimulator.ControlInput();
                frame.Px = samples[i]["x"].GetValue<float>(); frame.Py = samples[i]["y"].GetValue<float>();
                frame.Vx = samples[i]["vx"].GetValue<float>(); frame.Vy = samples[i]["vy"].GetValue<float>();
                if (i < originalLength) frames[i] = frame;
                else frames.Add(frame);
            }
            if (settlingFrames > 0)
            {
                plan.ExecFrames = frames;
                plan.CostFrames += settlingFrames;
                DiagLog.Write($"[legacy-native-placement-landing] planned={originalLength} verified={frames.Count} target=({plan.GoalWx},{plan.GoalWy})");
            }
            plan.StartPx = player.position.X; plan.StartPy = player.position.Y;
            plan.NativeVerified = true;
            plan.Steps[0].LandPx = frames[^1].Px; plan.Steps[0].LandPy = frames[^1].Py;
            ready = plan;
            if (passiveLoss > 0)
                DiagLog.Write($"[legacy-native-passive-loss] hp={startingHealth}->{last["hp"]} shared_loss={passiveLoss} target=({plan.GoalWx},{plan.GoalWy})");
            else if (last["hp"].GetValue<int>() < startingHealth)
                DiagLog.Write($"[legacy-native-escape-health] hp={startingHealth}->{last["hp"]} floor={healthFloor} target=({plan.GoalWx},{plan.GoalWy})");
            DiagLog.Write($"[legacy-native-accepted] frames={frames.Count} compute_ms={result["elapsed_ms"]} queue_ms={result["queue_ms"]} write_ms={result["write_ms"]} response_wait_ms={result["response_wait_ms"]} total_ms={System.Diagnostics.Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds:0.###}");
        }
        catch (Exception error)
        {
            DiagLog.Write($"[legacy-native-fallback] total_ms={System.Diagnostics.Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds:0.###} worker_ready={VanillaNavigationDemo.Instance.WorkerReady} error={error.Message}");
            ready = plan;
        }
        finally { Reset(); }
        return true;
    }

    static int DamageBudget(StateSpacePlanner.SSResult candidate, int health) => candidate.EscapeSegment ? health / 10 : 0;
}
