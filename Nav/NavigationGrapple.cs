using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

internal static class NavigationGrapple
{
    internal readonly record struct Movement(Point Anchor, Vector2 Aim, int Type, int Flight, int PullFrames, int Direction)
    {
        internal bool HoldAnchor { get; init; }
        internal bool JumpFromGround { get; init; }
        internal int JumpBeforeShot { get; init; }
        internal int ExtraJumpBeforeShot { get; init; }
        internal int JumpDirection { get; init; }
        internal bool ContinueJump { get; init; }
        internal bool UseRefreshedJump { get; init; }
        internal bool WaitForApex { get; init; }
    }

    sealed class Pull
    {
        internal Player Player;
        internal Point Anchor;
        internal int Direction, Type;
        internal bool HoldJump;
        internal bool UseRefreshedJump;
        internal bool WaitForApex;
        internal int PullFrames = 1, PullUpdates;
        internal bool Planned;
        internal bool HoldAnchor, Holding;
        internal bool ResetJumpInput;
        internal bool RecoveringPull;
        internal Vector2 HoldPosition;
        internal Vector2? LastAttachedPosition;
        internal Movement? Next;
        internal ulong JumpStartedAt;
        internal Vector2 NextHoldPosition;
        internal ulong ShotAt, Deadline, ReleasedAt;
        internal int ProjectileIndex = -1, ProjectileIdentity;
    }

    static Pull active;
    static readonly HashSet<Point> attemptedAnchors = new();
    static ulong nextSearch;
    sealed record GroundSearch(Player Actor, int ProjectileType, Vector2 Position, float Velocity, long Revision,
        CancellationTokenSource Cancel, Task<List<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)>> Work);

    static GroundSearch groundSearch;

    internal static void PrepareGroundEdges(Player player, Vector2 position, float velocity, NavigationHazards.Trap[] traps)
    {
        ClearGroundSearch();
        var hook = EquippedHook(player);
        if (hook == null) return;
        float extraJumpDuration = RefreshedJumpDuration(player);
        var start = new StateSpacePlanner.SSNode { Px = position.X, Py = position.Y, Vx = velocity, Grounded = true };
        var source = new CancellationTokenSource();
        var cancellation = source.Token;
        long revision = AgentTools.Control.Revision;
        groundSearch = new(player, hook.shoot, position, velocity, revision, source, Task.Run(() =>
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            var edges = new List<(StateSpacePlanner.SSNode, List<PhysicsSimulator.ControlInput>)>();
            var physics = PhysicsSimulator.Params.FromPlayer(player);
            foreach (var edge in PlanEdges(player, hook, start, physics, traps, allowHanging: false, extraJumpDuration))
            {
                cancellation.ThrowIfCancellationRequested();
                edges.Add(edge);
            }
            DiagLog.Trc($"[nav-grapple] ground_search_ms={timer.Elapsed.TotalMilliseconds:0.#} edges={edges.Count} extra_duration={extraJumpDuration:0.##} pos={position}");
            return edges;
        }, cancellation));
    }

    internal static bool TryTakeGroundEdges(Player player, NavigationHazards.Trap[] traps,
        out List<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)> edges)
    {
        edges = null;
        var hook = EquippedHook(player);
        if (hook == null) { ClearGroundSearch(); return true; }
        if (groundSearch is { Work.IsCompleted: false } ongoing && ongoing.Actor == player) return false;
        if (groundSearch is { } search && search.Actor == player && search.ProjectileType == hook.shoot
            && search.Revision == AgentTools.Control.Revision
            && Vector2.DistanceSquared(search.Position, player.position) <= .25f
            && MathF.Abs(search.Velocity - player.velocity.X) <= .125f)
        {
            if (search.Work.IsCompletedSuccessfully) edges = search.Work.Result;
            else DiagLog.Write($"[nav-grapple] ground_search_failed error={search.Work.Exception?.GetBaseException().Message}");
            ClearGroundSearch();
            return true;
        }
        PrepareGroundEdges(player, player.position, player.velocity.X, traps);
        return false;
    }

    static void ClearGroundSearch()
    {
        if (groundSearch is not { } search) return;
        groundSearch = null;
        search.Cancel.Cancel();
        _ = search.Work.ContinueWith(task =>
        {
            _ = task.Exception;
            search.Cancel.Dispose();
        }, TaskScheduler.Default);
    }

    internal static bool Active => active != null;
    internal static bool PlannedActive => active?.Planned == true;
    internal static bool Holding => active?.Holding == true;
    internal static bool PlannedReleased { get; private set; }

    internal static Item EquippedHook(Player player)
    {
        if (Main.netMode != NetmodeID.SinglePlayer || player.gravDir != 1 || player.mount.Active) return null;
        var item = player.QuickGrapple_GetItemToUse();
        return item != null && item.shootSpeed > 0 && item.shoot > 0 && item.shoot < ProjectileID.Count
            && Main.projHook[item.shoot] && item.shoot is not (446 or 652 or 865 or 935) ? item : null;
    }

    internal static IEnumerable<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)>
        PlanEdges(Player player, Item item, StateSpacePlanner.SSNode from, PhysicsSimulator.Params physics,
            NavigationHazards.Trap[] traps, bool allowHanging, float? capturedExtraDuration = null)
    {
        float extraDuration = capturedExtraDuration ?? RefreshedJumpDuration(player);
        if (from.HookAnchor is not { } attached)
        {
            var origin = new PhysicsSimulator.State
            { Px = from.Px, Py = from.Py, Vx = from.Vx, Vy = from.Vy, Grounded = from.Grounded };
            foreach (var edge in PlanShots(player, item, origin, physics, traps, allowHanging, null, null, 0, extraDuration)) yield return edge;
            if (from.Grounded)
            {
                foreach (int direction in new[] { -1, 1 })
                {
                    var launch = new PhysicsSimulator.State { Px = from.Px, Py = from.Py, Vx = from.Vx, Grounded = true,
                        JumpFramesLeft = physics.JumpHeight };
                    var jump = new PhysicsSimulator.ControlInput { Jump = true, Left = direction < 0, Right = direction > 0 };
                    var prefix = new List<PhysicsSimulator.ControlInput>();
                    for (int frame = 0; frame < (physics.JumpHeight + 1) / 2; frame++)
                    {
                        var next = PhysicsSimulator.Step(launch, jump, physics);
                        if (next.Vy >= 0 || !TravelSafe(player, traps, Position(launch), Position(next))) break;
                        prefix.Add(Frame(jump, next));
                        launch = next;
                    }
                    if (prefix.Count == 0) continue;
                    foreach (var (node, frames) in PlanShots(player, item, launch, physics, traps, allowHanging, null, prefix, direction, extraDuration))
                    {
                        var first = frames[0];
                        first.Grapple = first.Grapple.Value with { JumpFromGround = true };
                        frames[0] = first;
                        yield return (node, frames);
                    }
                    if (extraDuration <= 0) continue;
                    var releaseInput = jump;
                    releaseInput.Jump = false;
                    var reset = PhysicsSimulator.Step(launch, releaseInput, physics);
                    if (reset.Grounded || !TravelSafe(player, traps, Position(launch), Position(reset))) continue;
                    prefix.Add(Frame(releaseInput, reset));
                    int extraAt = prefix.Count;
                    int extraFrames = (int)(PhysicsSimulator.AtPosition(physics, Position(reset), out _).JumpHeight * extraDuration);
                    launch = reset;
                    launch.JumpFramesLeft = launch.JumpHStart = extraFrames + 1;
                    for (int frame = 0; frame <= extraFrames; frame++)
                    {
                        var next = PhysicsSimulator.Step(launch, jump, physics);
                        if (next.Vy >= 0 || !TravelSafe(player, traps, Position(launch), Position(next))) break;
                        prefix.Add(Frame(jump, next));
                        launch = next;
                    }
                    if (prefix.Count == extraAt) continue;
                    foreach (var (node, frames) in PlanShots(player, item, launch, physics, traps, allowHanging, null, prefix, direction, extraDuration))
                    {
                        var first = frames[0];
                        first.Grapple = first.Grapple.Value with { JumpFromGround = true, ExtraJumpBeforeShot = extraAt };
                        frames[0] = first;
                        yield return (node, frames);
                    }
                }
            }
            yield break;
        }
        var center = new Vector2(from.Px + player.width / 2f, from.Py + player.height / 2f);
        var force = AnchorCenter(attached) - center;
        float speed = PullSpeed(item.shoot);
        if (force.Length() > speed) force = Vector2.Normalize(force) * speed;
        var releasePhysics = PhysicsSimulator.AtPosition(physics, new Vector2(from.Px, from.Py), out bool wet);
        bool nativeJump = force.Y == 0 || wet && MathF.Abs(force.Y) < .02f;
        float extraDurationFromHold = nativeJump ? 0 : extraDuration;
        if (!nativeJump && extraDurationFromHold <= 0) yield break;
        force.Y = nativeJump ? -releasePhysics.JumpSpeed : force.Y + .01f;
        var start = new PhysicsSimulator.State { Px = from.Px, Py = from.Py };
        var released = PhysicsSimulator.StepGrapple(start, physics, force);
        if (!TravelSafe(player, traps, Position(start), Position(released))) yield break;
        foreach (int direction in new[] { 0, -1, 1 })
        {
            var jump = new PhysicsSimulator.ControlInput { Jump = true, Left = direction < 0, Right = direction > 0 };
            var state = released;
            var prefix = new List<PhysicsSimulator.ControlInput> { Frame(jump, state) };
            if (!nativeJump)
            {
                var reset = jump;
                reset.Jump = false;
                state = PhysicsSimulator.Step(state, reset, physics);
                if (state.Grounded || !TravelSafe(player, traps, Position(released), Position(state))) continue;
                prefix.Add(Frame(reset, state));
            }
            int jumpHold = nativeJump ? Math.Max(1, releasePhysics.JumpHeight / 2)
                : (int)(PhysicsSimulator.AtPosition(physics, Position(state), out _).JumpHeight * extraDurationFromHold);
            if (jumpHold <= 0) continue;
            state.JumpFramesLeft = state.JumpHStart = nativeJump ? jumpHold : jumpHold + 1;
            int lead = nativeJump ? 0 : prefix.Count;
            while (prefix.Count - lead <= jumpHold)
            {
                int ticks = prefix.Count - lead;
                if (ticks == (jumpHold + 1) / 2 || ticks == jumpHold)
                {
                    foreach (var (node, frames) in PlanShots(player, item, state, physics, traps, allowHanging, attached, prefix, direction, extraDuration))
                    {
                        var first = frames[0];
                        first.Grapple = first.Grapple.Value with { JumpBeforeShot = ticks };
                        frames[0] = first;
                        yield return (node, frames);
                    }
                }
                var next = PhysicsSimulator.Step(state, jump, physics);
                if (!TravelSafe(player, traps, Position(state), Position(next))) break;
                state = next;
                prefix.Add(Frame(jump, state));
            }
        }
    }

    static IEnumerable<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)>
        PlanShots(Player player, Item item, PhysicsSimulator.State start, PhysicsSimulator.Params physics,
            NavigationHazards.Trap[] traps, bool allowHanging, Point? attached, List<PhysicsSimulator.ControlInput> prefix, int jumpDirection,
            float extraJumpDuration)
    {
        float range = JevariaCombat.GameMovement.GrappleState(player, findAnchors: false)["range_pixels"].GetValue<float>();
        if (range <= 0) yield break;
        var center = Position(start) + new Vector2(player.width / 2f, player.height / 2f);
        var neutral = new PhysicsSimulator.ControlInput();
        var flightInput = new PhysicsSimulator.ControlInput();
        int flightLimit = (int)Math.Ceiling(range / item.shootSpeed);
        var flight = new List<PhysicsSimulator.ControlInput>();
        var flightStates = new List<PhysicsSimulator.State>();
        var air = start;
        for (int frame = 0; frame < flightLimit; frame++)
        {
            flightInput.Jump = air.JumpFramesLeft > 0;
            var next = PhysicsSimulator.Step(air, flightInput, physics);
            if (!TravelSafe(player, traps, Position(air), Position(next))) break;
            flight.Add(Frame(flightInput, next));
            flightStates.Add(next);
            air = next;
        }
        var tested = new HashSet<Point>();
        var startCell = StateSpacePlanner.StandCell(start.Px, start.Py);
        var landings = new Dictionary<((int, int) Cell, int Direction), (StateSpacePlanner.SSNode, List<PhysicsSimulator.ControlInput>)>();
        var coastFrames = new List<PhysicsSimulator.ControlInput>();
        foreach (var (anchor, aim, time) in PlannedAnchors(center, range, item.shootSpeed))
        {
            if (anchor == attached || !tested.Add(anchor)) continue;
            var anchorCenter = AnchorCenter(anchor);
            if (time > flight.Count) continue;
            var pulling = flightStates[time - 1];
            var pullFrames = new List<PhysicsSimulator.ControlInput>();
            var latchOffset = center - Position(start);
            float speed = PullSpeed(item.shoot);
            int pullLimit = (int)Math.Ceiling(Vector2.Distance(anchorCenter, Position(pulling) + latchOffset) / (speed * .25f)) + 1;
            var lastReleasePoint = Position(pulling);
            for (int hold = 1; hold <= pullLimit; hold++)
            {
                Vector2 before = Position(pulling);
                Vector2 force = anchorCenter - (before + latchOffset);
                float distance = force.Length();
                if (distance > speed) force *= speed / distance;
                var nextPull = PhysicsSimulator.StepGrapple(pulling, physics, force);
                nextPull.JumpFramesLeft = pulling.JumpFramesLeft;
                nextPull.JumpHStart = pulling.JumpHStart;
                if (!TravelSafe(player, traps, before, Position(nextPull))) break;
                bool atAnchor = Vector2.DistanceSquared(before, Position(nextPull)) < .01f || distance <= speed;
                pullFrames.Add(Frame(neutral, nextPull));
                if (allowHanging && Vector2.DistanceSquared(before, Position(nextPull)) < .01f && nextPull.Py < start.Py - 1f)
                {
                    var frames = ShotFrames(flight, time, pullFrames, prefix,
                        new Movement(anchor, aim, item.shoot, time, hold, 0)
                        { HoldAnchor = true, JumpDirection = jumpDirection, ContinueJump = start.JumpFramesLeft > 0 });
                    yield return (new StateSpacePlanner.SSNode
                    { Px = nextPull.Px, Py = nextPull.Py, HookAnchor = anchor }, frames);
                }
                if (hold == 1 || atAnchor || hold == pullLimit || Vector2.DistanceSquared(lastReleasePoint, Position(nextPull)) >= 16 * 16)
                {
                    lastReleasePoint = Position(nextPull);
                    var releasePhysics = PhysicsSimulator.AtPosition(physics, before, out bool wet);
                    var releaseForce = force;
                    bool startsJump = force.Y == 0 || wet && MathF.Abs(force.Y) < .02f;
                    releaseForce.Y = startsJump
                        ? -releasePhysics.JumpSpeed : force.Y + .01f;
                    var release = PhysicsSimulator.StepGrapple(pulling, physics, releaseForce);
                    release.JumpFramesLeft = startsJump ? releasePhysics.JumpHeight / 2 : pulling.JumpFramesLeft;
                    release.JumpHStart = release.JumpFramesLeft;
                    if (!TravelSafe(player, traps, before, Position(release))) break;
                    for (int direction = -1; direction <= 1; direction++)
                    {
                        var coast = new PhysicsSimulator.ControlInput { Left = direction < 0, Right = direction > 0 };
                        var landing = release;
                        bool resetJump = false, usedExtraJump = false;
                        bool waitForApex = false;
                        int fallStart = (int)(before.Y / 16f);
                        (PhysicsSimulator.State State, int FallStart, int Frames)? extraStart = null;
                        (PhysicsSimulator.State State, int FallStart, int Frames)? apexStart = null;
                        coastFrames.Clear();
                        while (true)
                        {
                            if (landing.Grounded)
                            {
                                if (FallSafety.LandingDamage(player, Position(landing), fallStart) > 0)
                                {
                                    if (!TryExtraJump()) break;
                                    continue;
                                }
                                var cell = StateSpacePlanner.StandCell(landing.Px, landing.Py);
                                var key = (cell, Math.Sign(landing.Vx));
                                int cost = (prefix?.Count ?? 0) + time + hold + coastFrames.Count;
                                if (cell != startCell && (!landings.TryGetValue(key, out var prior) || cost < prior.Item2.Count))
                                {
                                    var movement = new Movement(anchor, aim, item.shoot, time, hold, direction)
                                    {
                                        JumpDirection = jumpDirection, ContinueJump = start.JumpFramesLeft > 0,
                                        UseRefreshedJump = usedExtraJump, WaitForApex = waitForApex
                                    };
                                    var frames = ShotFrames(flight, time, pullFrames, prefix, movement);
                                    frames[^1] = Frame(neutral, release);
                                    frames.AddRange(coastFrames);
                                    landings[key] = (new StateSpacePlanner.SSNode
                                    { Px = landing.Px, Py = landing.Py, Vx = landing.Vx, Vy = landing.Vy, Grounded = true }, frames);
                                }
                                if (!TryExtraJump()) break;
                            }
                            coast.Jump = landing.JumpFramesLeft > 0;
                            if (!coast.Jump && !usedExtraJump && extraJumpDuration > 0)
                            {
                                if (resetJump && landing.Vy != 0)
                                {
                                    extraStart ??= (landing, fallStart, coastFrames.Count);
                                    if (!apexStart.HasValue && coastFrames.Count > extraStart.Value.Frames
                                        && AtJumpApex(landing.Vy, PhysicsSimulator.AtPosition(physics, Position(landing), out _).Gravity))
                                        apexStart = (landing, fallStart, coastFrames.Count);
                                }
                                resetJump = true;
                            }
                            var next = PhysicsSimulator.Step(landing, coast, physics);
                            if (!TravelSafe(player, traps, Position(landing), Position(next)))
                            {
                                if (!TryExtraJump()) break;
                                continue;
                            }
                            coastFrames.Add(Frame(coast, next));
                            landing = next;
                            fallStart = FallSafety.ResetDistance(player, Position(landing), fallStart, landing.Vy,
                                (prefix?.Count ?? 0) + time + hold + coastFrames.Count);
                            if (coastFrames.Count >= flightLimit + pullLimit && !TryExtraJump()) break;
                        }

                        bool TryExtraJump()
                        {
                            if ((apexStart ?? extraStart) is not { } branch) return false;
                            waitForApex = apexStart.HasValue;
                            if (waitForApex) apexStart = null;
                            else extraStart = null;
                            usedExtraJump = true;
                            landing = branch.State;
                            fallStart = branch.FallStart;
                            coastFrames.RemoveRange(branch.Frames, coastFrames.Count - branch.Frames);
                            int jumpFrames = (int)(PhysicsSimulator.AtPosition(physics, Position(landing), out _).JumpHeight * extraJumpDuration);
                            landing.JumpFramesLeft = landing.JumpHStart = jumpFrames + 1;
                            return true;
                        }
                    }
                }
                pulling = nextPull;
                if (atAnchor && (!allowHanging || Vector2.DistanceSquared(before, Position(nextPull)) < .01f)) break;
            }
        }
        foreach (var edge in landings.Values) yield return edge;
    }

    static List<PhysicsSimulator.ControlInput> ShotFrames(List<PhysicsSimulator.ControlInput> flight, int time,
        List<PhysicsSimulator.ControlInput> pullFrames, List<PhysicsSimulator.ControlInput> prefix, Movement movement)
    {
        var frames = prefix != null ? new List<PhysicsSimulator.ControlInput>(prefix) : new List<PhysicsSimulator.ControlInput>();
        for (int i = 0; i < time; i++) frames.Add(flight[i]);
        frames.AddRange(pullFrames);
        var first = frames[0];
        first.Grapple = movement with { JumpBeforeShot = prefix?.Count ?? 0 };
        frames[0] = first;
        return frames;
    }

    static PhysicsSimulator.ControlInput Frame(PhysicsSimulator.ControlInput input, PhysicsSimulator.State state)
    {
        input.Px = state.Px;
        input.Py = state.Py;
        input.Vx = state.Vx;
        input.Vy = state.Vy;
        return input;
    }

    static float PullSpeed(int type) => type switch
    {
        315 => 14f,
        487 => 12f,
        >= 646 and <= 649 => 16f,
        _ => 11f
    };

    internal static bool StartPlanned(Player player, Movement movement, Vector2 holdPosition)
    {
        PlannedReleased = false;
        if (movement.JumpFromGround)
        {
            if (Active || player.velocity.Y != 0 || player.grapCount != 0 || FindHook(player) >= 0) return false;
            active = new Pull { Player = player, Planned = true, Next = movement, NextHoldPosition = holdPosition,
                JumpStartedAt = Main.GameUpdateCount, Deadline = Main.GameUpdateCount + (ulong)movement.JumpBeforeShot + 6 };
            SetDirection(player, movement.JumpDirection);
            player.releaseJump = player.controlJump = true;
            DiagLog.Write($"[nav-grapple] state=jump_preparation pos={player.position} aim_anchor={movement.Anchor} frames={movement.JumpBeforeShot}");
            return true;
        }
        if (movement.JumpBeforeShot > 0)
        {
            if (active is not { Holding: true } held || held.Player != player || OwnedProjectile(held)?.ai[0] != 2)
                return false;
            held.Holding = false;
            held.HoldAnchor = false;
            held.Next = movement;
            held.NextHoldPosition = holdPosition;
            held.Deadline = Main.GameUpdateCount + (ulong)movement.JumpBeforeShot + 6;
            SetDirection(player, movement.JumpDirection);
            return true;
        }
        if (Active || player.grapCount != 0 || EquippedHook(player)?.shoot != movement.Type
            || FindHook(player) >= 0 || !Main.tile[movement.Anchor.X, movement.Anchor.Y].HasUnactuatedTile) return false;
        return FirePlanned(player, movement, holdPosition);
    }

    static bool FirePlanned(Player player, Movement movement, Vector2 holdPosition)
    {
        if (EquippedHook(player)?.shoot != movement.Type || !Main.tile[movement.Anchor.X, movement.Anchor.Y].HasUnactuatedTile)
        { Stop(); return false; }
        active = new Pull
        {
            Player = player, Anchor = movement.Anchor, Type = movement.Type, Direction = movement.Direction,
            Planned = true, HoldAnchor = movement.HoldAnchor, PullFrames = movement.PullFrames, ShotAt = Main.GameUpdateCount,
            HoldJump = movement.ContinueJump, UseRefreshedJump = movement.UseRefreshedJump,
            WaitForApex = movement.WaitForApex,
            HoldPosition = holdPosition,
            Deadline = Main.GameUpdateCount + (ulong)(movement.Flight + movement.PullFrames + 6)
        };
        Cursor.AimPx(movement.Aim.X, movement.Aim.Y);
        SetDirection(player, 0);
        player.controlJump = movement.ContinueJump && player.jump > 0;
        player.controlHook = player.releaseHook = true;
        DiagLog.Write($"[nav-grapple] state=planned anchor={movement.Anchor} pull_frames={movement.PullFrames} coast_dir={movement.Direction} hold_anchor={movement.HoldAnchor} jump_before_shot={movement.JumpBeforeShot}");
        return true;
    }

    internal static bool TryStart(Player player, Dictionary<(int, int), int> field, int goalX, int approachMargin,
        NavigationHazards.Trap[] traps)
    {
        if (Active || Main.GameUpdateCount < nextSearch || Main.netMode != NetmodeID.SinglePlayer || player.dead
            || player.gravDir != 1 || player.mount.Active || player.grapCount != 0 || player.controlHook) return false;
        var item = EquippedHook(player);
        if (item == null || FindHook(player) >= 0) return false;
        float distanceToGoal = goalX * 16 + 8 - player.Center.X;
        int direction = Math.Sign(distanceToGoal);
        if (direction == 0 || Math.Abs(distanceToGoal) <= approachMargin) return false;
        nextSearch = Main.GameUpdateCount + 6;
        float range = JevariaCombat.GameMovement.GrappleState(player, findAnchors: false)["range_pixels"].GetValue<float>();
        if (range <= 0) return false;
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        var origin = Motion(player);
        var input = new PhysicsSimulator.ControlInput { Left = direction < 0, Right = direction > 0, Jump = player.jump > 0 };
        float pullSpeed = PullSpeed(item.shoot);
        int flightFrames = (int)Math.Ceiling(range / item.shootSpeed);
        const int CoastFrames = 24;
        var travel = new PhysicsSimulator.State[flightFrames + CoastFrames + 2];
        travel[0] = origin;
        for (int i = 1; i < travel.Length; i++) travel[i] = PhysicsSimulator.Step(travel[i - 1], input, physics);
        var tested = new HashSet<Point>();
        Point best = default;
        Vector2 aim = default;
        float bestAdvance = 0;
        int bestGain = 0, bestFlight = 0;

        foreach (var candidate in Anchors(player.Center, range))
        {
            var anchor = candidate.Anchor;
            if (!tested.Add(anchor) || attemptedAnchors.Contains(anchor)) continue;
            Vector2 offset = new Vector2(anchor.X * 16 + 8, anchor.Y * 16 + 8) - player.Center;
            int time = Math.Clamp((int)Math.Ceiling(offset.Length() / item.shootSpeed), 1, flightFrames);
            var anchored = travel[time];
            Vector2 pull = player.position + offset - Position(anchored);
            float length = pull.Length();
            if (length <= 0) continue;
            pull *= Math.Min(1, pullSpeed / length);
            var beforePull = Position(anchored);
            anchored.Px += pull.X; anchored.Py += pull.Y;
            anchored.Vx = pull.X; anchored.Vy = pull.Y;
            if (!TravelSafe(player, traps, beforePull, Position(anchored))) continue;
            var coast = input;
            int fallStart = (int)(anchored.Py / 16);
            bool safe = true;
            for (int i = 0; i < CoastFrames; i++)
            {
                var next = PhysicsSimulator.Step(anchored, coast, physics);
                if (!TravelSafe(player, traps, Position(anchored), Position(next))
                    || next.Grounded && FallSafety.LandingDamage(player, Position(next), fallStart) > 0)
                { safe = false; break; }
                fallStart = FallSafety.ResetDistance(player, Position(next), fallStart, next.Vy, time + i);
                anchored = next;
            }
            var walking = travel[time + CoastFrames + 1];
            float advance = (anchored.Px - walking.Px) * direction;
            if (!safe || !Cost(anchored, out int after) || !Cost(walking, out int ordinary)) continue;
            int gain = ordinary - after;
            if (gain < 0 || (advance > 0 ? advance <= bestAdvance
                : bestAdvance > 0 || gain <= bestGain)) continue;
            bestAdvance = advance; bestGain = gain; best = anchor; aim = candidate.Aim; bestFlight = time;
        }
        if (bestFlight == 0) return false;
        for (int i = 1; i <= bestFlight; i++)
            if (!TravelSafe(player, traps, Position(travel[i - 1]), Position(travel[i]))
                || travel[i].Grounded && FallSafety.LandingDamage(player, Position(travel[i]), player.fallStart) > 0) return false;

        active = new Pull { Player = player, Anchor = best, Direction = direction, Type = item.shoot, HoldJump = input.Jump,
            ShotAt = Main.GameUpdateCount, Deadline = Main.GameUpdateCount + (ulong)bestFlight + 6 };
        attemptedAnchors.Add(best);
        SetDirection(player, direction);
        Cursor.AimPx(aim.X, aim.Y);
        player.controlHook = player.releaseHook = true;
        DiagLog.Write($"[nav-grapple] state=issued anchor={best} gap_px={Vector2.Distance(player.Center, new Vector2(best.X * 16 + 8, best.Y * 16 + 8)):0.0} airborne={player.velocity.Y != 0} advance_px={bestAdvance:0.0} route_gain={bestGain}");
        return true;

        bool Cost(PhysicsSimulator.State state, out int h)
            => field.TryGetValue(StateSpacePlanner.StandCell(state.Px, state.Py), out h);
    }

    static IEnumerable<(Point Anchor, Vector2 Aim)> Anchors(Vector2 center, float range)
    {
        int steps = (int)Math.Ceiling(MathHelper.TwoPi * range / 16);
        for (int i = 0; i < steps; i++)
        {
            float angle = MathHelper.TwoPi * i / steps;
            var ray = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            for (float distance = 4; distance <= range; distance += 4)
            {
                Vector2 point = center + ray * distance;
                var tileAt = new Point((int)(point.X / 16), (int)(point.Y / 16));
                if (!WorldGen.InWorld(tileAt.X, tileAt.Y, 2)) break;
                var tile = Main.tile[tileAt.X, tileAt.Y];
                if (!tile.HasUnactuatedTile || !Main.tileSolid[tile.TileType] && tile.TileType != TileID.MinecartTrack) continue;
                if (!VanillaContactRegion.Hazard(tileAt.X, tileAt.Y)) yield return (tileAt, center + ray * range);
                break;
            }
        }
    }

    static Vector2 AnchorCenter(Point tile)
        => WorldGen.GetTileVisualHitbox(tile.X, tile.Y) is { } hitbox
            ? hitbox.Center.ToVector2() : new Vector2(tile.X * 16 + 8, tile.Y * 16 + 8);

    static IEnumerable<(Point Anchor, Vector2 Aim, int Flight)> PlannedAnchors(Vector2 center, float range, float shootSpeed)
    {
        int rays = (int)Math.Ceiling(MathHelper.TwoPi * range / 16);
        int flight = (int)Math.Ceiling(range / shootSpeed);
        for (int i = 0; i < rays; i++)
        {
            float angle = MathHelper.TwoPi * i / rays;
            var ray = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            for (int frame = 0; frame <= flight; frame++)
            {
                var projectile = center + ray * (frame * shootSpeed);
                var latch = HookContact(projectile);
                if (!latch.HasValue) continue;
                var anchor = latch.Value;
                if (!VanillaContactRegion.Hazard(anchor.X, anchor.Y))
                    yield return (anchor, center + ray * range, Math.Max(1, frame));
                break;
            }
        }
    }

    static Point? HookContact(Vector2 center)
    {
        const float half = 5f;
        int left = (int)((center.X - half) / 16), right = (int)Math.Ceiling((center.X + half) / 16);
        int top = (int)((center.Y - half) / 16), bottom = (int)Math.Ceiling((center.Y + half) / 16);
        for (int x = left; x < right; x++)
        for (int y = top; y < bottom; y++)
        {
            if (!WorldGen.InWorld(x, y, 2)) continue;
            var tile = Main.tile[x, y];
            if (tile.HasUnactuatedTile && (Main.tileSolid[tile.TileType] || tile.TileType == TileID.MinecartTrack))
                return new Point(x, y);
        }
        return null;
    }

    static Vector2 Position(PhysicsSimulator.State state) => new(state.Px, state.Py);

    static bool AtJumpApex(float verticalSpeed, float gravity)
        => verticalSpeed != 0 && verticalSpeed >= -gravity;

    static PhysicsSimulator.State Motion(Player p) => new()
    {
        Px = p.position.X, Py = p.position.Y, Vx = p.velocity.X, Vy = p.velocity.Y, WasWet = p.wet,
        JumpFramesLeft = p.jump, JumpHStart = p.jump
    };

    static float RefreshedJumpDuration(Player player)
    {
        foreach (var jump in ExtraJumpLoader.OrderedJumps)
        {
            if (!player.GetJumpState(jump).Enabled || !jump.CanStart(player)
                || !PlayerLoader.CanStartExtraJump(jump, player)) continue;
            float duration = jump.GetDurationMultiplier(player);
            PlayerLoader.ModifyExtraJumpDurationMultiplier(jump, player, ref duration);
            return duration;
        }
        return 0;
    }

    internal static bool Tick(Player player, NavigationHazards.Trap[] traps, bool planned = false)
    {
        if (active is not { } pull || pull.Planned != planned) return false;
        if (pull.Player != player || player.dead || player.mount.Active)
        { Stop(); return false; }
        ulong tick = Main.GameUpdateCount;
        if (pull.Next is { } next)
        {
            ulong elapsed = pull.JumpStartedAt == 0 ? 0 : tick - pull.JumpStartedAt;
            bool releaseJump = next.ExtraJumpBeforeShot > 0 && elapsed + 1 == (ulong)next.ExtraJumpBeforeShot;
            bool extraJump = next.ExtraJumpBeforeShot > 0 && elapsed == (ulong)next.ExtraJumpBeforeShot;
            if (tick > pull.Deadline || pull.JumpStartedAt != 0
                && (extraJump && !player.AnyExtraJumpUsable()
                    || !SafeNextMotion(player, traps, next.JumpDirection, !releaseJump, extraJump)))
            { Stop(); return false; }
            if (pull.JumpStartedAt != 0 && elapsed >= (ulong)next.JumpBeforeShot)
                return FirePlanned(player, next, pull.NextHoldPosition);
            SetDirection(player, next.JumpDirection);
            if (pull.ReleasedAt != 0 && pull.JumpStartedAt == 0)
            {
                if (!pull.ResetJumpInput)
                {
                    pull.ResetJumpInput = true;
                    player.controlJump = false;
                    return true;
                }
                if (!player.AnyExtraJumpUsable()) { Stop(); return false; }
                player.releaseJump = true;
                pull.JumpStartedAt = tick;
                DiagLog.Write($"[nav-grapple] state=extra_jump_from_hold anchor={pull.Anchor}");
            }
            player.controlJump = !releaseJump;
            if (extraJump) DiagLog.Write($"[nav-grapple] state=extra_jump_before_shot anchor={next.Anchor} pos={player.position}");
            return true;
        }
        if (pull.ReleasedAt != 0)
        {
            bool holdJump = !pull.RecoveringPull && player.jump > 0;
            bool extraJump = !holdJump && pull.UseRefreshedJump && pull.ResetJumpInput
                && (!pull.WaitForApex || AtJumpApex(player.velocity.Y, player.gravity)) && player.AnyExtraJumpUsable();
            if (player.velocity.Y == 0 || !SafeNextMotion(player, traps, pull.Direction, holdJump || extraJump, extraJump))
            { Stop(); return false; }
            SetDirection(player, pull.Direction);
            player.controlJump = holdJump || extraJump;
            pull.ResetJumpInput = !player.controlJump;
            if (extraJump)
            {
                pull.UseRefreshedJump = false;
                DiagLog.Write($"[nav-grapple] state=refreshed_jump anchor={pull.Anchor} pos={player.position} elapsed={tick - pull.ReleasedAt} vy={player.velocity.Y:0.##}");
            }
            return true;
        }

        int index = pull.ProjectileIndex < 0 ? FindHook(player, pull.Type) : -1;
        if (index >= 0)
        {
            pull.ProjectileIndex = index;
            pull.ProjectileIdentity = Main.projectile[index].identity;
        }
        var hook = OwnedProjectile(pull);
        if (pull.Planned && !pull.RecoveringPull && hook?.ai[0] == 2 && player.grapCount > 0)
        {
            var actualAnchor = hook.Center.ToTileCoordinates();
            bool stalled = pull.LastAttachedPosition is { } last && Vector2.DistanceSquared(last, player.position) < .01f;
            pull.LastAttachedPosition = player.position;
            if (actualAnchor != pull.Anchor || stalled && (!pull.HoldAnchor
                || Vector2.DistanceSquared(player.position, pull.HoldPosition) > 16 * 16))
            {
                pull.RecoveringPull = true;
                pull.HoldAnchor = false;
                pull.Direction = 0;
                pull.Deadline = tick + 2;
                DiagLog.Write($"[nav-grapple] state=blocked_pull anchor={pull.Anchor} actual_anchor={actualAnchor} pos={player.position} expected_hold={pull.HoldPosition}; jump to release");
            }
            else if (stalled && pull.HoldAnchor)
            {
                pull.Holding = true;
                SetDirection(player, 0);
                DiagLog.Write($"[nav-grapple] state=holding anchor={pull.Anchor} actual_anchor={actualAnchor} pos={player.position} latched={player.grapCount}");
                return false;
            }
        }
        if (tick > pull.Deadline || hook?.ai[0] == 1
            || (hook == null && tick - pull.ShotAt > 2)
            || hook?.ai[0] != 2 && !SafeNextMotion(player, traps, pull.Planned ? 0 : pull.Direction, pull.HoldJump))
        {
            DiagLog.Write($"[nav-grapple] state=aborted anchor={pull.Anchor} elapsed={tick - pull.ShotAt}");
            Stop();
            return false;
        }
        SetDirection(player, pull.Planned ? 0 : pull.Direction);
        if (pull.HoldJump && player.jump > 0) player.controlJump = true;
        return true;
    }

    internal static void ReleaseAtPull(On_Player.orig_GrappleMovement original, Player player)
    {
        if (active is not { ReleasedAt: 0 } pull || pull.Player != player
            || OwnedProjectile(pull) is not { } hook || hook.ai[0] != 2 || player.grapCount == 0)
        {
            original(player);
            return;
        }

        if (!pull.RecoveringPull && (pull.HoldAnchor || pull.Next == null && ++pull.PullUpdates < pull.PullFrames))
        {
            original(player);
            return;
        }
        player.controlJump = player.releaseJump = true;
        int jumpBefore = player.jump;
        original(player);
        if (player.grapCount != 0) return;
        pull.ReleasedAt = Main.GameUpdateCount;
        if (pull.Next != null && player.jump > 0) pull.JumpStartedAt = pull.ReleasedAt;
        if (pull.Planned) PlannedReleased = !pull.RecoveringPull;
        DiagLog.Write($"[nav-grapple] state=detached anchor={pull.Anchor} actual_anchor={hook.Center.ToTileCoordinates()} elapsed={pull.ReleasedAt - pull.ShotAt} vx={player.velocity.X:0.##} vy={player.velocity.Y:0.##} jump_before={jumpBefore} jump_after={player.jump}");
    }

    static bool SafeNextMotion(Player player, NavigationHazards.Trap[] traps, int direction, bool holdJump, bool extraJump = false)
    {
        var motion = Motion(player);
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        if (extraJump) motion.JumpFramesLeft = motion.JumpHStart = 1;
        var next = PhysicsSimulator.Step(motion, new PhysicsSimulator.ControlInput
        { Left = direction < 0, Right = direction > 0, Jump = holdJump }, physics);
        return TravelSafe(player, traps, player.position, Position(next));
    }

    static bool TravelSafe(Player player, NavigationHazards.Trap[] traps, Vector2 start, Vector2 end)
    {
        int samples = Math.Max(1, (int)Math.Ceiling(Vector2.Distance(start, end) / 4));
        for (int i = 0; i <= samples; i++)
        {
            var point = Vector2.Lerp(start, end, i / (float)samples);
            if (!VanillaContactRegion.SafeBody(point, player.width, player.height)
                || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation, point.X / 16, point.Y / 16,
                    player.width / 16f, player.height / 16f)) return false;
        }
        return NavigationHazards.EdgeSafe(traps, start, end, null, null);
    }

    static void SetDirection(Player player, int direction)
    {
        player.controlLeft = direction < 0;
        player.controlRight = direction > 0;
    }

    static int FindHook(Player player, int type = 0)
    {
        for (int i = 0; i < Main.projectile.Length; i++)
            if (Main.projectile[i] is { active: true } hook && hook.owner == player.whoAmI && hook.ai[0] != 1
                && (type == 0 ? Main.projHook[hook.type] : hook.type == type))
                return i;
        return -1;
    }

    static Projectile OwnedProjectile(Pull pull)
    {
        if (pull.ProjectileIndex < 0) return null;
        var hook = Main.projectile[pull.ProjectileIndex];
        return hook.active && hook.owner == pull.Player.whoAmI && hook.type == pull.Type
            && hook.identity == pull.ProjectileIdentity ? hook : null;
    }

    internal static void Stop()
    {
        if (active is not { } pull) return;
        if (OwnedProjectile(pull) is { } hook)
        {
            hook.ai[0] = 1;
            hook.netUpdate = true;
        }
        active = null;
    }

    internal static void Reset()
    {
        ClearGroundSearch();
        Stop();
        attemptedAnchors.Clear();
        nextSearch = 0;
    }
}

internal sealed class NavigationGrappleSystem : Terraria.ModLoader.ModSystem
{
    public override void Load() => On_Player.GrappleMovement += NavigationGrapple.ReleaseAtPull;
    public override void Unload() => On_Player.GrappleMovement -= NavigationGrapple.ReleaseAtPull;
}
