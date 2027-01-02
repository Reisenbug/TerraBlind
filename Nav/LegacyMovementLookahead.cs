using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind;

internal static class LegacyMovementLookahead
{
    sealed class ActorState
    {
        public Task<JsonObject> Pending;
        public CancellationTokenSource Cancellation;
        public JsonObject Context;
        public long Started;
        public long IntentRevision;
        public int DashType;
        public int SpliceFrame;
        public (int, int) SpliceEnd;
        public bool DirectClimbPending;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);
    static Task<JsonObject> pending { get => BotState.Pending; set => BotState.Pending = value; }
    static ref CancellationTokenSource cancellation => ref BotState.Cancellation;
    static ref JsonObject context => ref BotState.Context;
    static ref long started => ref BotState.Started;
    static ref long intentRevision => ref BotState.IntentRevision;
    static ref int dashType => ref BotState.DashType;
    static ref int spliceFrame => ref BotState.SpliceFrame;
    static ref (int, int) spliceEnd => ref BotState.SpliceEnd;
    internal static bool DirectClimbPending { get => BotState.DirectClimbPending; private set => BotState.DirectClimbPending = value; }
    internal static bool Computing => pending is { IsCompleted: false } && cancellation?.IsCancellationRequested == false;
    internal static bool CanSplice => spliceFrame > 0 && pending is { IsCompletedSuccessfully: true }
        && StateSpacePlanner.AtReplayFrame(spliceFrame);

    static bool CanForecast(Player player) => Main.netMode == 0 && VanillaNavigationDemo.Instance?.WorkerReadyForLookahead == true
        && !player.mount.Active && player.grapCount == 0 && player.grappling[0] < 0
        && (player.itemAnimation <= 0 && player.itemTime <= 0 || player.HeldItem.pick > 0 || player.HeldItem.createTile >= 0);

    internal static void Reset()
    {
        cancellation?.Cancel();
        var source = cancellation;
        if (pending != null)
            _ = pending.ContinueWith(task => { _ = task.Exception; source?.Dispose(); }, TaskScheduler.Default);
        else source?.Dispose();
        pending = null; cancellation = null; context = null; dashType = 0; DirectClimbPending = false;
        spliceFrame = 0;
    }

    internal static void PrepareDirectClimb(Player player, int goalX, int goalY)
    {
        if (!CanForecast(player) || player.velocity != Vector2.Zero
            || !player.releaseJump || !player.AnyExtraJumpUsable() || player.wet || player.gravDir != 1f) return;
        var goal = new Vector2(goalX * 16 + 8 - player.width / 2f, (goalY + 1) * 16 - player.height);
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        float firstJumpRise = physics.JumpHeight * physics.JumpSpeed
            + physics.JumpSpeed * physics.JumpSpeed / (2 * Math.Max(physics.Gravity, .01f));
        float rise = player.position.Y - goal.Y;
        if (rise <= firstJumpRise || rise > firstJumpRise * 3
            || Math.Abs(goal.X - player.position.X) > player.accRunSpeed * VanillaLocalPlanner.Horizon
            || !VanillaContactRegion.Supported(goal, player.width, player.height)) return;

        try
        {
            intentRevision = AgentNavigationIntent.RevisionFor(goalX, goalY);
            if (intentRevision != 0) return;
            started = System.Diagnostics.Stopwatch.GetTimestamp();
            context = VanillaFrame.Capture(player, VanillaLocalPlanner.SnapshotArea(player, goal), true);
            cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            pending = VanillaNavigationDemo.Instance.Observe(new JsonObject {
                ["command"] = "plan", ["snapshot"] = context,
                ["prefix"] = new JsonArray(JsonValue.Create(0)), ["x"] = goal.X, ["y"] = goal.Y, ["terminal"] = true
            }, cancellation.Token, waitForSlot: false);
            DirectClimbPending = true;
            DiagLog.Trc($"[recede-climb-start] goal=({goalX},{goalY}) rise={rise:0.##}");
        }
        catch (Exception error) { Reset(); DiagLog.Write("[recede-climb-unavailable] " + error.Message); }
    }

    internal static void Start(Player player, StateSpacePlanner.SSResult current, int goalX, int goalY)
    {
        Reset();
        if (!CanForecast(player) || current.Steps.Count != 1 || current.Altered != 0) return;
        try { StartCore(player, current, goalX, goalY); }
        catch (Exception error) { Reset(); DiagLog.Write("[recede-lookahead-miss] " + error.Message); }
    }

    static void StartCore(Player player, StateSpacePlanner.SSResult current, int goalX, int goalY)
    {
        var frames = current.Steps[0].Frames;
        if (frames == null || frames.Count < 30 || frames[0].Grapple.HasValue || frames.Any(frame => frame.Place)) return;
        var field = MazeWand.PeekFieldOrNull(goalX, goalY, RecedingNav.BreathableRoute);
        if (field == null) return;
        spliceEnd = (current.GoalWx, current.GoalWy);
        bool priced = field.TryGetValue(spliceEnd, out int endCost);
        if (priced && endCost == 0 && StateSpacePlanner.StandCell(frames[^1].Px, frames[^1].Py) == spliceEnd)
        {
            if (Environment.GetEnvironmentVariable("TB_NAV_PROFILE") == "1")
                DiagLog.Write($"[lookahead-at-goal] end={spliceEnd} frames={frames.Count}");
            return;
        }
        var goal = new Vector2(goalX * 16 + 8 - player.width / 2f, (goalY + 1) * 16 - player.height);
        var end = new Vector2(frames[^1].Px, frames[^1].Py);
        var area = VanillaLocalPlanner.SnapshotArea(player, end);
        if (frames.Any(frame => !area.Contains((int)(frame.Px / 16), (int)(frame.Py / 16))
            || !area.Contains((int)((frame.Px + player.width) / 16), (int)((frame.Py + player.height) / 16)))) return;
        started = System.Diagnostics.Stopwatch.GetTimestamp();
        intentRevision = AgentNavigationIntent.RevisionFor(goalX, goalY);
        if (intentRevision != 0) return;
        context = VanillaFrame.Capture(player, area, true);
        long captured = Stopwatch.GetTimestamp();
        if (priced)
        {
            for (int i = frames.Count - 1; i >= 30 && frames[i - 1].Vy == 0; i--)
            {
                var before = frames[i - 1];
                float remaining = end.X - before.Px;
                if (Math.Abs(remaining) > player.width || before.Py != end.Y) break;
                if (remaining * before.Vx <= 0 || frames[i].Jump || frames[i].Down) continue;
                spliceFrame = i;
            }
        }
        int prefixLength = spliceFrame > 0 ? spliceFrame : frames.Count;
        if (prefixLength > 240)
        {
            DiagLog.Write($"[recede-lookahead-miss] prefix_frames={prefixLength} exceeds worker horizon");
            Reset();
            return;
        }
        var prefix = new JsonArray(frames.Take(prefixLength).Select(frame => JsonValue.Create(
            (frame.Left ? 1 : 0) | (frame.Right ? 2 : 0) | (frame.Jump ? 4 : 0) | (frame.Down ? 16 : 0))).ToArray());
        var request = new JsonObject { ["command"] = "plan", ["snapshot"] = context,
            ["prefix"] = prefix, ["x"] = goal.X, ["y"] = goal.Y,
            ["terminal"] = false };
        long routed = Stopwatch.GetTimestamp();
        float remainingX = goal.X - frames[^1].Px;
        if (spliceFrame == 0 && player.dashType > 0 && player.dashDelay >= 0 && player.dashDelay < frames.Count
            && Math.Sign(remainingX) == Math.Sign(frames[^1].Vx)
            && Math.Abs(remainingX) > Math.Max(player.maxRunSpeed, player.accRunSpeed) * 30
            && frames[^1].Vy == 0)
        {
            dashType = player.dashType;
            int direction = (int)(remainingX > 0 ? VanillaKeys.Right : VanillaKeys.Left);
            request["continuation"] = new JsonArray(JsonValue.Create(0), JsonValue.Create(direction),
                JsonValue.Create(0), JsonValue.Create(direction));
        }
        else if (RunToStop(player, frames[prefixLength - 1], goal) is { } run)
        {
            request["continuation"] = run;
            request["recover"] = true;
        }
        long prepared = Stopwatch.GetTimestamp();
        cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        bool profile = Environment.GetEnvironmentVariable("TB_NAV_PROFILE") == "1";
        pending = VanillaNavigationDemo.Instance.SubmitObservation(() =>
        {
            long packing = Stopwatch.GetTimestamp();
            request["guidance"] = VanillaNavBridge.PackGuidance(field, area, out int costs);
            if (profile)
                DiagLog.Write($"[lookahead-guidance] costs={costs} pack_ms={Stopwatch.GetElapsedTime(packing).TotalMilliseconds:0.###}");
            return request;
        }, cancellation.Token, waitForSlot: false);
        if (dashType != 0 || spliceFrame > 0) current.RequireFrameReplay = true;
        long dispatched = Stopwatch.GetTimestamp();
        if (profile)
            DiagLog.Write($"[lookahead-work] tiles={area.Width * area.Height} snapshot_ms={Stopwatch.GetElapsedTime(started, captured).TotalMilliseconds:0.###} route_ms={Stopwatch.GetElapsedTime(captured, routed).TotalMilliseconds:0.###} controls_ms={Stopwatch.GetElapsedTime(routed, prepared).TotalMilliseconds:0.###} submit_ms={Stopwatch.GetElapsedTime(prepared, dispatched).TotalMilliseconds:0.###}");
        DiagLog.Write($"[recede-lookahead-start] prefix={prefixLength} segment={frames.Count} capture_ms={Stopwatch.GetElapsedTime(started, dispatched).TotalMilliseconds:0.###}");
    }

    static JsonArray RunToStop(Player player, PhysicsSimulator.ControlInput start, Vector2 goal)
    {
        float distance = Math.Abs(goal.X - start.Px);
        if (start.Vy != 0 || Math.Abs(start.Py - goal.Y) > 16 || player.runSlowdown <= 0
            || distance == 0 || distance > Math.Max(Math.Abs(start.Vx), player.accRunSpeed) * VanillaLocalPlanner.Horizon)
            return null;
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        var state = new PhysicsSimulator.State { Px = start.Px, Py = start.Py, Vx = start.Vx, Grounded = true };
        int sign = Math.Sign(goal.X - start.Px);
        var input = new PhysicsSimulator.ControlInput { Left = sign < 0, Right = sign > 0 };
        var flags = (Collision.up, Collision.down, Collision.stair, Collision.stairFall, Collision.honey, Collision.shimmer);
        try
        {
            for (int i = 1; i < VanillaLocalPlanner.Horizon; i++)
            {
                state = PhysicsSimulator.Step(state, input, physics);
                if (!state.Grounded || state.Vx == 0) return null;
                float speed = sign * state.Vx;
                if (speed <= 0 || sign * (goal.X - state.Px) > speed * speed / (2 * player.runSlowdown)) continue;
                int key = (int)(sign < 0 ? VanillaKeys.Left : VanillaKeys.Right);
                return new JsonArray(Enumerable.Repeat(key, i).Append(0).Select(k => JsonValue.Create(k)).ToArray());
            }
        }
        finally
        {
            (Collision.up, Collision.down, Collision.stair, Collision.stairFall, Collision.honey, Collision.shimmer) = flags;
        }
        return null;
    }

    internal static StateSpacePlanner.SSResult Take(Player player, int goalX, int goalY)
    {
        if (pending == null) return null;
        bool splicing = CanSplice;
        if (spliceFrame > 0 && !splicing) { Reset(); return null; }
        try
        {
            if (intentRevision != AgentNavigationIntent.RevisionFor(goalX, goalY))
            { DiagLog.Write("[recede-lookahead-miss] navigation_intent_changed"); return null; }
            if (!pending.IsCompleted)
            { DiagLog.Write($"[recede-lookahead-miss] not_ready elapsed_ms={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###}"); return null; }
            var result = pending.GetAwaiter().GetResult();
            if (result?["status"]?.GetValue<string>() != "planned"
                || result["anchor"] is not JsonObject anchor)
            { DiagLog.Write("[recede-lookahead-miss] no_plan"); return null; }
            if (!VanillaAsyncMovement.StateMatches(player, anchor, true, out var reason, out var mismatch))
            { DiagLog.Write($"[recede-lookahead-miss] {reason} {mismatch}"); return null; }
            bool dash = dashType != 0 && result["selected"]?.GetValue<string>() == "continue";
            var samples = result["forecast"]?["frames"] as JsonArray;
            var controls = result["controls"] as JsonArray;
            if (result["forecast"]?["outcome"]?.GetValue<string>() != "complete"
                || samples == null || samples.Count == 0 || controls?.Count != samples.Count
                || player.velocity.Y != 0 || controls.Any(key => (key.GetValue<int>() & ~23) != 0)
                || !VanillaFrame.ContextMatches(context, player, out _, samples)
                || samples.Any(frame => frame["dead"].GetValue<bool>()
                    || frame["hp"].GetValue<int>() < anchor["hp"].GetValue<int>())) return null;
            if (dash && (player.dashType != dashType || player.dashDelay != 0
                || anchor["dash_delay"]?.GetValue<int>() != 0
                || !samples.Any(frame => frame["dash_delay"]?.GetValue<int>() < 0))) return null;
            int useful = DirectClimbPending ? ClimbLength(player, goalX, goalY, anchor, samples) : TrimSettledTail(samples, player);
            if (useful == 0) return null;
            var last = samples[useful - 1];
            var from = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
            var cell = StateSpacePlanner.StandCell(last["x"].GetValue<float>(), last["y"].GetValue<float>());
            var field = MazeWand.PeekFieldOrNull(goalX, goalY, RecedingNav.BreathableRoute);
            int before = 0, after = 0;
            if (!DirectClimbPending && (field == null || MazeWand.FieldEquipmentStale(field)
                || !field.TryGetValue(from, out before) || !field.TryGetValue(cell, out after) || after >= before)) return null;
            int spliceEndCost = 0;
            if (splicing && (field == null || !field.TryGetValue(spliceEnd, out spliceEndCost) || after >= spliceEndCost)) return null;
            var frames = new List<PhysicsSimulator.ControlInput>();
            for (int i = 0; i < useful; i++)
            {
                int keys = controls[i].GetValue<int>();
                frames.Add(new PhysicsSimulator.ControlInput { Left = (keys & 1) != 0, Right = (keys & 2) != 0,
                    Jump = (keys & 4) != 0, Down = (keys & 16) != 0,
                    Px = samples[i]["x"].GetValue<float>(), Py = samples[i]["y"].GetValue<float>(),
                    Vx = samples[i]["vx"].GetValue<float>(), Vy = samples[i]["vy"].GetValue<float>() });
            }
            var next = new StateSpacePlanner.SSResult { Found = true, NativeVerified = true,
                StartPx = player.position.X, StartPy = player.position.Y, CurH = before,
                GoalWx = cell.Item1, GoalWy = cell.Item2, CostFrames = frames.Count, ExecFrames = frames };
            if (Environment.GetEnvironmentVariable("TB_NAV_PROFILE") == "1")
            {
                int first = frames.FindIndex(frame => frame.Vy == 0 && StateSpacePlanner.StandCell(frame.Px, frame.Py) == cell);
                int landings = 0;
                for (int i = 1; i < frames.Count; i++)
                    if (frames[i].Vy == 0 && frames[i - 1].Vy > 0) landings++;
                DiagLog.Write($"[lookahead-landing] from={from} to={cell} first={first + 1} total={useful} landings={landings} end_v={frames[^1].Vx:0.##},{frames[^1].Vy:0.##} selected={result["selected"]}");
            }
            next.Steps.Add(new StateSpacePlanner.ExecStep { TargetCx = cell.Item1, TargetCy = cell.Item2,
                Frames = frames, LandPx = frames[^1].Px, LandPy = frames[^1].Py });
            if (dash)
                DiagLog.Write($"[recede-lookahead-dash] from={from} to={cell} frames={frames.Count} route_gain={before - after} peak_vx={frames.Max(frame => Math.Abs(frame.Vx)):0.##}");
            if (DirectClimbPending)
                DiagLog.Write($"[recede-climb] from={from} to={cell} frames={frames.Count} selected={result["selected"]}");
            if (splicing)
                DiagLog.Write($"[recede-splice] from={from} to={cell} prefix_frames={spliceFrame} cost={before}->{after} old_end={spliceEndCost}");
            DiagLog.Write($"[recede-lookahead-hit] frames={frames.Count} trimmed_idle_frames={samples.Count - useful} total_ms={System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds:0.###} compute_ms={result["request_compute_ms"]}");
            return next;
        }
        catch (Exception error) { DiagLog.Write("[recede-lookahead-miss] " + error.Message); return null; }
        finally { Reset(); }
    }

    static int ClimbLength(Player player, int goalX, int goalY, JsonObject anchor, JsonArray samples)
    {
        float targetX = goalX * 16 + 8 - player.width / 2f;
        float targetY = (goalY + 1) * 16 - player.height;
        int initialJumps = anchor["available_jumps"].GetValue<int>();
        bool usedExtra = false;
        for (int i = 0; i < samples.Count; i++)
        {
            var frame = samples[i];
            usedExtra |= frame["available_jumps"].GetValue<int>() < initialJumps;
            if (usedExtra && frame["grounded"].GetValue<bool>() && frame["vy"].GetValue<float>() == 0
                && Math.Abs(frame["x"].GetValue<float>() - targetX) < 8
                && Math.Abs(frame["y"].GetValue<float>() - targetY) < 1) return i + 1;
        }
        return 0;
    }

    internal static int UsefulLength(JsonArray samples) => TrimSettledTail(samples, null);

    static int TrimSettledTail(JsonArray samples, Player player)
    {
        bool? supported = null;
        bool Settled(JsonNode frame)
        {
            if (MathF.Abs(frame["vx"].GetValue<float>()) > SettleAt.VxDead || frame["vy"].GetValue<float>() != 0) return false;
            if (frame["grounded"]?.GetValue<bool>() == true) return true;
            if (player == null || player.gravDir != 1 || frame["x"].GetValue<float>() != samples[^1]["x"].GetValue<float>()
                || frame["y"].GetValue<float>() != samples[^1]["y"].GetValue<float>()) return false;
            return supported ??= VanillaContactRegion.Supported(
                new Vector2(frame["x"].GetValue<float>(), frame["y"].GetValue<float>()), player.width, player.height);
        }
        bool Same(JsonNode a, JsonNode b) => a["y"].GetValue<float>() == b["y"].GetValue<float>()
            && MathF.Abs(a["x"].GetValue<float>() - b["x"].GetValue<float>()) <= SettleAt.VxDead;
        int count = samples.Count;
        while (count > 2 && Settled(samples[count - 1]) && Settled(samples[count - 2]) && Settled(samples[count - 3])
            && Same(samples[^1], samples[count - 2]) && Same(samples[^1], samples[count - 3])) count--;
        return count;
    }
}
