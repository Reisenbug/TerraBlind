using System;
using System.Buffers;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

internal static partial class NavigationGrapple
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

    readonly record struct Launch(PhysicsSimulator.State State, List<PhysicsSimulator.ControlInput> Prefix,
        int Direction = 0, int ExtraAt = 0);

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
        internal bool Corridor;
        internal bool Climb;
        internal bool FallCatch;
        internal bool HoldAnchor, Holding;
        internal bool ResetJumpInput;
        internal bool RecoveringPull;
        internal Vector2 HoldPosition;
        internal Vector2 Aim;
        internal Vector2? LastAttachedPosition;
        internal Movement? Next;
        internal ulong JumpStartedAt;
        internal Vector2 NextHoldPosition;
        internal ulong ShotAt, Deadline, ReleasedAt;
        internal int ProjectileIndex = -1, ProjectileIdentity;
        internal HookAttempt Attempt;
    }

    sealed class ActorState
    {
        public Pull active;
        public Pull interrupted;
        public Forecast Forecast;
        public readonly HashSet<Point> attemptedAnchors = new();
        public ulong nextSearch;
        public bool PlannedReleased;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static ref Pull active => ref BotState.active;
    readonly record struct HookAttempt(int Player, int Type, Point Launch, Point Anchor, int Direction, int Vertical);
    static readonly System.Collections.Concurrent.ConcurrentDictionary<HookAttempt, (object World, int Terrain)> failedShots = new();

    static HookAttempt AttemptAt(Player player, int type, Vector2 center, Point anchor, float vx, float vy)
        => new(player.whoAmI, type, center.ToTileCoordinates(), anchor, Math.Sign(vx), Math.Sign(vy));

    static bool FailedShot(Player player, int type, Vector2 center, Point anchor, float vx, float vy)
    {
        var attempt = AttemptAt(player, type, center, anchor, vx, vy);
        return failedShots.TryGetValue(attempt, out var failure)
            && ReferenceEquals(Main.ActiveWorldFileData, failure.World)
            && ShotTerrain(attempt) == failure.Terrain;
    }

    static int ShotTerrain(HookAttempt attempt)
    {
        var hash = new HashCode();
        var start = attempt.Launch.ToVector2() * 16 + new Vector2(8, 8);
        var end = AnchorCenter(attempt.Anchor);
        int samples = Math.Max(1, (int)Math.Ceiling(Vector2.Distance(start, end) / 8));
        for (int i = 0; i <= samples; i++)
        {
            var cell = Vector2.Lerp(start, end, i / (float)samples).ToTileCoordinates();
            for (int y = cell.Y - 1; y <= cell.Y + 1; y++)
            for (int x = cell.X - 1; x <= cell.X + 1; x++)
            {
                if (!WorldGen.InWorld(x, y)) continue;
                var tile = Main.tile[x, y];
                hash.Add(tile.HasUnactuatedTile);
                if (tile.HasUnactuatedTile) { hash.Add(tile.TileType); hash.Add(tile.Slope); hash.Add(tile.IsHalfBlock); }
            }
        }
        return hash.ToHashCode();
    }

    static void NoteFailedShot(Pull pull, string reason)
    {
        if (pull.FallCatch || Main.ActiveWorldFileData is not { } world) return;
        if (failedShots.Count >= 64)
            foreach (var key in failedShots.Keys) { failedShots.TryRemove(key, out _); break; }
        failedShots[pull.Attempt] = (world, ShotTerrain(pull.Attempt));
        DiagLog.Write($"[nav-grapple-feedback] reason={reason} launch={pull.Attempt.Launch} anchor={pull.Anchor}");
    }
    static HashSet<Point> attemptedAnchors => BotState.attemptedAnchors;
    static ref ulong nextSearch => ref BotState.nextSearch;
    sealed class BodySafetyMemo : IDisposable
    {
        readonly (Vector2 Point, byte Result)[] entries = ArrayPool<(Vector2, byte)>.Shared.Rent(1 << 15);

        internal BodySafetyMemo() => Array.Clear(entries);

        public void Dispose() => ArrayPool<(Vector2, byte)>.Shared.Return(entries);

        internal bool TryGet(Vector2 point, out bool safe)
        {
            var entry = entries[Slot(point)];
            safe = entry.Result == 2;
            return entry.Result != 0 && entry.Point == point;
        }

        internal void Set(Vector2 point, bool safe) => entries[Slot(point)] = (point, safe ? (byte)2 : (byte)1);

        int Slot(Vector2 point) => point.GetHashCode() & (entries.Length - 1);
    }
    internal static bool Active => active != null;
    internal static bool PlannedActive => active?.Planned == true;
    internal static bool Holding => active?.Holding == true;
    internal static bool PlannedReleased { get => BotState.PlannedReleased; private set => BotState.PlannedReleased = value; }

    internal static bool ReleaseForGroundAlignment(Player player)
    {
        if (active is not { ReleasedAt: 0 } pull || pull.Player != player || player.grapCount == 0
            || OwnedProjectile(pull)?.ai[0] != 2) return false;
        pull.HoldAnchor = false;
        pull.Holding = false;
        pull.PullFrames = 0;
        pull.Next = null;
        DiagLog.Write($"[nav-grapple] state=release_for_stand anchor={pull.Anchor}");
        return true;
    }

    internal static Item EquippedHook(Player player)
    {
        if (Main.netMode != NetmodeID.SinglePlayer || player.gravDir != 1 || player.mount.Active) return null;
        var item = player.QuickGrapple_GetItemToUse();
        return item != null && item.shootSpeed > 0 && item.shoot > 0 && item.shoot < ProjectileID.Count
            && Main.projHook[item.shoot] && item.shoot is not (446 or 652 or 865 or 935) ? item : null;
    }

    internal static IEnumerable<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)>
        PlanEdges(Player player, Item item, StateSpacePlanner.SSNode from, PhysicsSimulator.Params physics,
            NavigationHazards.Trap[] traps, bool allowHanging, Predicate<StateSpacePlanner.SSNode> escapeExit = null,
            IReadOnlyDictionary<(int, int), int> escapeField = null, Func<bool> yieldBetweenFrames = null,
            Vector2? preferredOpening = null, ShotSearch search = null)
    {
        // A null frame list lets a budgeted caller resume the same search on a later update.
        using var memo = MazeWand.OnMainThread ? new BodySafetyMemo() : null;
        foreach (var edge in PlanEdgesCore(player, item, from, physics, traps, allowHanging, memo, escapeExit, escapeField,
            hangOnly: false, yieldBetweenFrames, preferredOpening, search))
            yield return edge;
    }

    static IEnumerable<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)>
        PlanEdgesCore(Player player, Item item, StateSpacePlanner.SSNode from, PhysicsSimulator.Params physics,
            NavigationHazards.Trap[] traps, bool allowHanging, BodySafetyMemo bodySafety,
            Predicate<StateSpacePlanner.SSNode> escapeExit, IReadOnlyDictionary<(int, int), int> escapeField, bool hangOnly,
            Func<bool> yieldBetweenFrames = null, Vector2? preferredOpening = null, ShotSearch search = null)
    {
        if (from.HookAnchor is not { } attached)
        {
            var launches = Launches();
            if (search != null)
                launches = launches.OrderBy(l => search.LaunchCost(Position(l.State) + player.Size / 2, l.Prefix?.Count ?? 0));
            if (escapeField != null && from.Grounded)
            {
                float range = JevariaCombat.GameMovement.GrappleState(player, findAnchors: false)["range_pixels"].GetValue<float>();
                if (range <= 0) yield break;
                var offset = new Vector2(player.width / 2f, player.height / 2f);
                launches = launches.OrderBy(launch => PlannedAnchors(Position(launch.State) + offset, range, item.shootSpeed)
                    .Select(anchor => (long)AnchorRouteCost(anchor.Anchor, player.height, escapeField) + anchor.Flight
                        + (launch.Prefix?.Count ?? 0)).DefaultIfEmpty(long.MaxValue).Min());
            }
            foreach (var launch in launches)
            foreach (var (node, frames) in PlanShots(player, item, launch.State, physics, traps, allowHanging, null,
                launch.Prefix, launch.Direction, bodySafety, escapeExit, escapeField, hangOnly, yieldBetweenFrames, preferredOpening, search))
            {
                if (frames != null && launch.Prefix != null)
                {
                    var first = frames[0];
                    first.Grapple = first.Grapple.Value with { JumpFromGround = true, ExtraJumpBeforeShot = launch.ExtraAt };
                    frames[0] = first;
                }
                yield return (node, frames);
            }
            yield break;

            IEnumerable<Launch> Launches()
            {
                yield return new Launch(new PhysicsSimulator.State
                    { Px = from.Px, Py = from.Py, Vx = from.Vx, Vy = from.Vy, Grounded = from.Grounded }, null);
                if (!from.Grounded) yield break;
                float extraDuration = RefreshedJumpDuration(player);
                foreach (int direction in new[] { -1, 1 })
                {
                    var launch = new PhysicsSimulator.State { Px = from.Px, Py = from.Py, Vx = from.Vx, Grounded = true };
                    int jumpHeight = PhysicsSimulator.JumpHeightAt(launch, physics);
                    launch.JumpFramesLeft = jumpHeight;
                    var jump = new PhysicsSimulator.ControlInput { Jump = true, Left = direction < 0, Right = direction > 0 };
                    var prefix = new List<PhysicsSimulator.ControlInput>();
                    for (int frame = 0; frame < (jumpHeight + 1) / 2; frame++)
                    {
                        var next = PhysicsSimulator.Step(launch, jump, physics);
                        if (next.Vy >= 0 || !TravelSafe(player, traps, Position(launch), Position(next), bodySafety)) break;
                        prefix.Add(Frame(jump, next));
                        launch = next;
                    }
                    if (prefix.Count == 0) continue;
                    yield return new Launch(launch, prefix, direction);
                    if (extraDuration <= 0) continue;
                    var releaseInput = jump;
                    releaseInput.Jump = false;
                    var reset = PhysicsSimulator.Step(launch, releaseInput, physics);
                    if (reset.Grounded || !TravelSafe(player, traps, Position(launch), Position(reset), bodySafety)) continue;
                    prefix = new List<PhysicsSimulator.ControlInput>(prefix);
                    prefix.Add(Frame(releaseInput, reset));
                    int extraAt = prefix.Count;
                    int extraFrames = (int)(PhysicsSimulator.JumpHeightAt(reset, physics) * extraDuration);
                    launch = reset;
                    launch.JumpFramesLeft = launch.JumpHStart = extraFrames + 1;
                    for (int frame = 0; frame <= extraFrames; frame++)
                    {
                        var next = PhysicsSimulator.Step(launch, jump, physics);
                        if (next.Vy >= 0 || !TravelSafe(player, traps, Position(launch), Position(next), bodySafety)) break;
                        prefix.Add(Frame(jump, next));
                        launch = next;
                    }
                    if (prefix.Count > extraAt) yield return new Launch(launch, prefix, direction, extraAt);
                }
            }
        }
        var center = new Vector2(from.Px + player.width / 2f, from.Py + player.height / 2f);
        var force = AnchorCenter(attached) - center;
        float speed = PullSpeed(item.shoot);
        if (force.Length() > speed) force = Vector2.Normalize(force) * speed;
        bool wet = Collision.WetCollision(new Vector2(from.Px, from.Py), player.width, player.height);
        bool nativeJump = force.Y == 0 || wet && MathF.Abs(force.Y) < .02f;
        int jumpHold = nativeJump ? Math.Max(1, Player.jumpHeight / 2)
            : (int)(physics.JumpHeight * RefreshedJumpDuration(player));
        if (jumpHold <= 0) yield break;
        force.Y = nativeJump ? -Player.jumpSpeed : force.Y + .01f;
        var start = new PhysicsSimulator.State { Px = from.Px, Py = from.Py };
        var released = PhysicsSimulator.StepGrapple(start, physics, force);
        if (!TravelSafe(player, traps, Position(start), Position(released), bodySafety)) yield break;
        if (hangOnly)
        {
            if (nativeJump) released.JumpFramesLeft = released.JumpHStart = jumpHold;
            foreach (var edge in PlanClimbFromHold(player, item, released, attached, physics, traps, bodySafety))
                yield return edge;
            yield break;
        }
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
                if (state.Grounded || !TravelSafe(player, traps, Position(released), Position(state), bodySafety)) continue;
                prefix.Add(Frame(reset, state));
            }
            state.JumpFramesLeft = state.JumpHStart = nativeJump ? jumpHold : jumpHold + 1;
            int lead = nativeJump ? 0 : prefix.Count;
            while (prefix.Count - lead <= jumpHold)
            {
                int ticks = prefix.Count - lead;
                if (ticks == (jumpHold + 1) / 2 || ticks == jumpHold)
                {
                    foreach (var (node, frames) in PlanShots(player, item, state, physics, traps, allowHanging, attached,
                        prefix, direction, bodySafety, escapeExit, escapeField, hangOnly, yieldBetweenFrames, preferredOpening))
                    {
                        if (frames != null)
                        {
                            var first = frames[0];
                            first.Grapple = first.Grapple.Value with { JumpBeforeShot = ticks };
                            frames[0] = first;
                        }
                        yield return (node, frames);
                    }
                }
                var next = PhysicsSimulator.Step(state, jump, physics);
                if (!TravelSafe(player, traps, Position(state), Position(next), bodySafety)) break;
                state = next;
                prefix.Add(Frame(jump, state));
            }
        }
    }

    static IEnumerable<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)>
        PlanShots(Player player, Item item, PhysicsSimulator.State start, PhysicsSimulator.Params physics,
            NavigationHazards.Trap[] traps, bool allowHanging, Point? attached, List<PhysicsSimulator.ControlInput> prefix, int jumpDirection,
            BodySafetyMemo bodySafety, Predicate<StateSpacePlanner.SSNode> escapeExit,
            IReadOnlyDictionary<(int, int), int> escapeField, bool hangOnly, Func<bool> yieldBetweenFrames = null,
            Vector2? preferredOpening = null, ShotSearch search = null)
    {
        if (search?.AtGoal() == true) yield break;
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
            if (!TravelSafe(player, traps, Position(air), Position(next), bodySafety)) break;
            flight.Add(Frame(flightInput, next));
            flightStates.Add(next);
            air = next;
        }
        var tested = new HashSet<Point>();
        var startCell = StateSpacePlanner.StandCell(start.Px, start.Py);
        float extraJumpDuration = RefreshedJumpDuration(player);
        var landings = new Dictionary<((int, int) Cell, int Direction), (StateSpacePlanner.SSNode, List<PhysicsSimulator.ControlInput>)>();
        var coastFrames = new List<PhysicsSimulator.ControlInput>();
        var anchors = PlannedAnchors(center, range, item.shootSpeed, flightStates, Position(start));
        if (search != null)
            anchors = anchors.DistinctBy(candidate => candidate.Anchor).OrderBy(candidate => search.Score(candidate.Anchor, candidate.Flight));
        else if (preferredOpening is { } opening)
            anchors = anchors.DistinctBy(candidate => candidate.Anchor)
                .OrderBy(candidate => ApproachDistance(center, AnchorCenter(candidate.Anchor), opening))
                .ThenBy(candidate => candidate.Flight);
        else if (escapeField != null)
            anchors = anchors.DistinctBy(candidate => candidate.Anchor)
                .OrderBy(candidate => AnchorRouteCost(candidate.Anchor, player.height, escapeField));
        foreach (var (anchor, aim, time) in anchors)
        {
            if (yieldBetweenFrames?.Invoke() == true) yield return default;
            if (anchor == attached || !tested.Add(anchor) || FailedShot(player, item.shoot, center, anchor, start.Vx, start.Vy)) continue;
            var anchorCenter = AnchorCenter(anchor);
            if (hangOnly && anchorCenter.Y >= center.Y) continue;
            if (time > flight.Count) continue;
            var pulling = flightStates[time - 1];
            var pullFrames = new List<PhysicsSimulator.ControlInput>();
            var latchOffset = center - Position(start);
            float speed = PullSpeed(item.shoot);
            int pullLimit = (int)Math.Ceiling(Vector2.Distance(anchorCenter, Position(pulling) + latchOffset) / (speed * .25f)) + 1;
            var lastReleasePoint = Position(pulling);
            int suggested = search?.Release(anchor) ?? 0;
            for (int hold = 1; hold <= pullLimit; hold++)
            {
                if (yieldBetweenFrames?.Invoke() == true) yield return default;
                Vector2 before = Position(pulling);
                Vector2 force = anchorCenter - (before + latchOffset);
                float distance = force.Length();
                if (distance > speed) force *= speed / distance;
                var nextPull = PhysicsSimulator.StepGrapple(pulling, physics, force);
                nextPull.JumpFramesLeft = pulling.JumpFramesLeft;
                nextPull.JumpHStart = pulling.JumpHStart;
                if (!TravelSafe(player, traps, before, Position(nextPull), bodySafety)) break;
                bool stalled = Vector2.DistanceSquared(before, Position(nextPull)) < .01f;
                bool atAnchor = stalled || distance <= speed;
                pullFrames.Add(Frame(neutral, nextPull));
                if (allowHanging && stalled && nextPull.Py < start.Py - 1f)
                {
                    var frames = ShotFrames(flight, time, pullFrames, prefix,
                        new Movement(anchor, aim, item.shoot, time, hold, 0)
                        { HoldAnchor = true, JumpDirection = jumpDirection, ContinueJump = start.JumpFramesLeft > 0 });
                    yield return (new StateSpacePlanner.SSNode
                    { Px = nextPull.Px, Py = nextPull.Py, HookAnchor = anchor }, frames);
                }
                if (hangOnly)
                {
                    if (stalled) break;
                    pulling = nextPull;
                    continue;
                }
                if (atAnchor || hold == pullLimit || hold == suggested
                    || Vector2.DistanceSquared(lastReleasePoint, Position(nextPull)) >= 16 * 16)
                {
                    lastReleasePoint = Position(nextPull);
                    bool wet = Collision.WetCollision(before, player.width, player.height);
                    var releaseForce = force;
                    bool startsJump = force.Y == 0 || wet && MathF.Abs(force.Y) < .02f;
                    releaseForce.Y = startsJump
                        ? -(wet ? Player.jumpSpeed : physics.JumpSpeed) : force.Y + .01f;
                    var release = PhysicsSimulator.StepGrapple(pulling, physics, releaseForce);
                    release.JumpFramesLeft = startsJump ? Player.jumpHeight / 2 : pulling.JumpFramesLeft;
                    release.JumpHStart = release.JumpFramesLeft;
                    if (!TravelSafe(player, traps, before, Position(release), bodySafety)) break;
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
                            if (yieldBetweenFrames?.Invoke() == true) yield return default;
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
                                    var node = new StateSpacePlanner.SSNode
                                    { Px = landing.Px, Py = landing.Py, Vx = landing.Vx, Vy = landing.Vy, Grounded = true };
                                    if (search != null || escapeExit?.Invoke(node) == true) yield return (node, frames);
                                    landings[key] = (node, frames);
                                }
                                if (!TryExtraJump()) break;
                            }
                            coast.Jump = landing.JumpFramesLeft > 0;
                            if (!coast.Jump && !usedExtraJump && extraJumpDuration > 0)
                            {
                                if (resetJump && landing.Vy != 0)
                                {
                                    extraStart ??= (landing, fallStart, coastFrames.Count);
                                    if (AtJumpApex(landing.Vy, physics.Gravity) && coastFrames.Count > extraStart.Value.Frames)
                                        apexStart ??= (landing, fallStart, coastFrames.Count);
                                }
                                resetJump = true;
                            }
                            var next = PhysicsSimulator.Step(landing, coast, physics);
                            if (!TravelSafe(player, traps, Position(landing), Position(next), bodySafety))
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
                            int jumpFrames = (int)(PhysicsSimulator.JumpHeightAt(landing, physics) * extraJumpDuration);
                            landing.JumpFramesLeft = landing.JumpHStart = jumpFrames + 1;
                            return true;
                        }
                    }
                }
                pulling = nextPull;
                if (atAnchor && (!allowHanging || Vector2.DistanceSquared(before, Position(nextPull)) < .01f)) break;
            }
            if (search?.Progressed == true) yield break;
        }
        if (search == null)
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
            Aim = movement.Aim,
            Attempt = AttemptAt(player, movement.Type, player.Center, movement.Anchor, player.velocity.X, player.velocity.Y),
            Deadline = Main.GameUpdateCount + (ulong)(movement.Flight + movement.PullFrames + 6)
        };
        SetDirection(player, 0);
        player.controlJump = movement.ContinueJump && player.jump > 0;
        SendHook(player, active);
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
        bool knownStart = Cost(origin, out int startCost);
        var input = new PhysicsSimulator.ControlInput { Left = direction < 0, Right = direction > 0, Jump = player.jump > 0 };
        float pullSpeed = PullSpeed(item.shoot);
        int flightFrames = (int)Math.Ceiling(range / item.shootSpeed);
        const int CoastFrames = 24;
        var travel = new PhysicsSimulator.State[2 * flightFrames + CoastFrames + 1];
        travel[0] = origin;
        for (int i = 1; i < travel.Length; i++) travel[i] = PhysicsSimulator.Step(travel[i - 1], input, physics);
        var tested = new HashSet<Point>();
        Point best = default;
        Vector2 aim = default;
        float bestAdvance = 0;
        int bestGain = 0, bestFlight = 0, bestHold = 0;

        foreach (var (anchor, candidateAim, time) in PlannedAnchors(player.Center, range, item.shootSpeed))
        {
            if (!tested.Add(anchor) || attemptedAnchors.Contains(anchor)
                || FailedShot(player, item.shoot, player.Center, anchor, player.velocity.X, player.velocity.Y)) continue;
            var anchored = travel[time];
            var latch = Position(anchored);
            var target = AnchorCenter(anchor) - (player.Center - player.position);
            int hold = 0;
            while (hold < flightFrames)
            {
                var beforePull = Position(anchored);
                var pull = PullTowards(target, beforePull, pullSpeed);
                var pulled = PhysicsSimulator.StepGrapple(anchored, physics, pull);
                if (!TravelSafe(player, traps, beforePull, Position(pulled))
                    || Vector2.DistanceSquared(beforePull, Position(pulled)) < .01f) break;
                anchored = pulled;
                hold++;
                if (Vector2.DistanceSquared(latch, Position(anchored)) >= player.width * player.width) break;
            }
            if (hold == 0) continue;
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
            var walking = travel[time + CoastFrames + hold];
            float advance = (anchored.Px - walking.Px) * direction;
            if (advance <= 0 && (target.X - latch.X) * direction < 0 && AgentTools.FollowingHuman
                && !ExplorationOpportunities.TakingDetour && RecedingNav.DisplayGoal is { } goal)
            {
                var waypoint = new Vector2(goal.X * 16 + 8 - player.width * .5f, (goal.Y + 1) * 16 - player.height);
                if (Vector2.DistanceSquared(Position(anchored), waypoint) >= Vector2.DistanceSquared(Position(walking), waypoint))
                    continue;
            }
            if (!safe || !Cost(anchored, out int after) || !Cost(walking, out int ordinary)) continue;
            int gain = ordinary - after;
            if (knownStart && after >= startCost) continue;
            if (gain < bestGain || gain == bestGain && advance <= bestAdvance) continue;
            bestAdvance = advance; bestGain = gain; best = anchor; aim = candidateAim; bestFlight = time; bestHold = hold;
        }
        if (bestFlight == 0) return false;
        for (int i = 1; i <= bestFlight; i++)
            if (!TravelSafe(player, traps, Position(travel[i - 1]), Position(travel[i]))
                || travel[i].Grounded && FallSafety.LandingDamage(player, Position(travel[i]), player.fallStart) > 0) return false;

        active = new Pull { Player = player, Anchor = best, Direction = direction, Type = item.shoot, HoldJump = input.Jump, Aim = aim,
            Attempt = AttemptAt(player, item.shoot, player.Center, best, player.velocity.X, player.velocity.Y),
            ShotAt = Main.GameUpdateCount, PullFrames = bestHold, Deadline = Main.GameUpdateCount + (ulong)(bestFlight + bestHold + 6) };
        attemptedAnchors.Add(best);
        SetDirection(player, direction);
        SendHook(player, active);
        DiagLog.Write($"[nav-grapple] state=issued anchor={best} pull_frames={bestHold} gap_px={Vector2.Distance(player.Center, new Vector2(best.X * 16 + 8, best.Y * 16 + 8)):0.0} airborne={player.velocity.Y != 0} advance_px={bestAdvance:0.0} route_gain={bestGain}");
        return true;

        bool Cost(PhysicsSimulator.State state, out int h)
            => field.TryGetValue(StateSpacePlanner.StandCell(state.Px, state.Py), out h);
    }

    static Vector2 AnchorCenter(Point tile)
        => WorldGen.GetTileVisualHitbox(tile.X, tile.Y) is { } hitbox
            ? hitbox.Center.ToVector2() : new Vector2(tile.X * 16 + 8, tile.Y * 16 + 8);

    static float ApproachDistance(Vector2 origin, Vector2 anchor, Vector2 opening)
    {
        var pull = anchor - origin;
        float lengthSquared = pull.LengthSquared();
        if (lengthSquared == 0) return Vector2.DistanceSquared(origin, opening);
        float along = Math.Clamp(Vector2.Dot(opening - origin, pull) / lengthSquared, 0, 1);
        return Vector2.DistanceSquared(origin + pull * along, opening);
    }

    static Vector2 PullTowards(Vector2 target, Vector2 position, float speed)
    {
        var delta = target - position;
        float distance = delta.Length();
        return distance > speed ? delta * (speed / distance) : delta;
    }

    static IEnumerable<(Point Anchor, Vector2 Aim, int Flight)> PlannedAnchors(Vector2 center, float range, float shootSpeed,
        IReadOnlyList<PhysicsSimulator.State> playerFlight = null, Vector2 playerOrigin = default)
    {
        int rays = (int)Math.Ceiling(MathHelper.TwoPi * range / 16);
        int flight = (int)Math.Ceiling(range / shootSpeed);
        for (int i = 0; i < rays; i++)
        {
            float angle = MathHelper.TwoPi * i / rays;
            var ray = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
            for (int frame = 0; frame <= flight && (playerFlight == null || frame <= playerFlight.Count); frame++)
            {
                var projectile = center + ray * (frame * shootSpeed);
                if (frame > 0 && playerFlight != null && Vector2.DistanceSquared(projectile,
                    center + Position(playerFlight[frame - 1]) - playerOrigin) > range * range) break;
                var latch = HookContact(projectile);
                if (!latch.HasValue) continue;
                var anchor = latch.Value;
                if (!VanillaContactRegion.Hazard(anchor.X, anchor.Y))
                    yield return (anchor, center + ray * range, Math.Max(1, frame));
                break;
            }
        }
    }

    static int AnchorRouteCost(Point anchor, int playerHeight, IReadOnlyDictionary<(int, int), int> field)
    {
        int feet = anchor.Y + playerHeight / 32;
        int best = int.MaxValue;
        for (int x = anchor.X - 1; x <= anchor.X + 1; x++)
        for (int y = feet - 1; y <= feet + 1; y++)
            if (field.TryGetValue((x, y), out int cost)) best = Math.Min(best, cost);
        return best;
    }

    internal static Point? HookContact(Vector2 center)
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
        if (!planned && active == null && BotState.interrupted is { } previous)
        {
            var attached = OwnedProjectile(previous);
            if (previous.Player != player || player.dead || attached == null || attached.ai[0] == 1)
                BotState.interrupted = null;
            else if (attached.ai[0] == 2 && player.grapCount > 0)
            {
                bool stalled = previous.LastAttachedPosition is { } prior && Vector2.DistanceSquared(prior, player.position) < .01f;
                previous.LastAttachedPosition = player.position;
                if (!stalled) return true;
                player.releaseJump = player.controlJump = true;
                DiagLog.Write($"[nav-grapple] state=resume_jump actor={player.whoAmI} hook={previous.ProjectileIdentity} pos={player.position} anchor={attached.Center.ToTileCoordinates()}");
                return true;
            }
        }
        if (active is not { } pull || pull.Planned != planned) return false;
        if (pull.Player != player || player.dead || player.mount.Active)
        { Stop(); return false; }
        ulong tick = Main.GameUpdateCount;
        if (pull.Next is { } next)
        {
            ulong elapsed = pull.JumpStartedAt == 0 ? 0 : tick - pull.JumpStartedAt;
            bool releaseJump = next.ExtraJumpBeforeShot > 0 && elapsed + 1 == (ulong)next.ExtraJumpBeforeShot;
            bool extraJump = next.ExtraJumpBeforeShot > 0 && elapsed == (ulong)next.ExtraJumpBeforeShot;
            bool exactClimb = pull.Climb && !next.JumpFromGround;
            bool jumpInput = exactClimb ? player.jump > 0 || extraJump : !releaseJump;
            if (tick > pull.Deadline || pull.JumpStartedAt != 0
                && (extraJump && !player.AnyExtraJumpUsable() && player.velocity.Y != 0
                    || !SafeNextMotion(player, traps, next.JumpDirection, jumpInput, extraJump)))
            { Stop(); return false; }
            if (pull.JumpStartedAt != 0 && elapsed >= (ulong)next.JumpBeforeShot)
            {
                if (!FirePlanned(player, next, pull.NextHoldPosition)) return false;
                active.Climb = pull.Climb;
                return true;
            }
            SetDirection(player, next.JumpDirection);
            if (exactClimb)
            {
                player.controlJump = jumpInput;
                if (extraJump) player.releaseJump = true;
                return true;
            }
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
            if (AgentTools.FollowingHuman && !pull.FallCatch && !pull.Climb && !pull.Corridor
                && !pull.UseRefreshedJump && player.jump <= 0 && player.velocity.Y > 0
                && tick > pull.Deadline && (player.slowFall || player.wingTime > 0))
            {
                Stop();
                return false;
            }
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

        int flightDirection = pull.Planned || pull.Corridor ? 0 : pull.Direction;
        int index = pull.ProjectileIndex < 0 ? FindHook(player, pull.Type) : -1;
        if (index < 0 && pull.ProjectileIndex < 0 && tick == pull.ShotAt + 1
            && AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.ItemUse, delegated: true)
            && SafeNextMotion(player, traps, flightDirection, pull.HoldJump))
        {
            Cursor.AimPx(pull.Aim.X, pull.Aim.Y);
            player.QuickGrapple();
            index = FindHook(player, pull.Type);
            if (index >= 0)
            {
                pull.Deadline++;
                DiagLog.Write($"[nav-grapple] state=native_retry anchor={pull.Anchor}");
            }
        }
        if (index >= 0)
        {
            pull.ProjectileIndex = index;
            pull.ProjectileIdentity = Main.projectile[index].identity;
        }
        var hook = OwnedProjectile(pull);
        if (hook?.ai[0] == 0)
            pull.Deadline = Math.Max(pull.Deadline, tick + (ulong)pull.PullFrames + 2);
        if (pull.FallCatch && (hook?.ai[0] == 0 || hook?.ai[0] == 2 && player.grapCount > 0))
        {
            SetDirection(player, 0);
            player.controlJump = false;
            return true;
        }
        if (pull.Planned && !pull.RecoveringPull && hook?.ai[0] == 2 && player.grapCount > 0)
        {
            var actualAnchor = hook.Center.ToTileCoordinates();
            bool stalled = pull.LastAttachedPosition is { } last && Vector2.DistanceSquared(last, player.position) < .01f;
            pull.LastAttachedPosition = player.position;
            if (!pull.Climb && actualAnchor != pull.Anchor || stalled && (!pull.HoldAnchor
                || !pull.Climb && Vector2.DistanceSquared(player.position, pull.HoldPosition) > 16 * 16))
            {
                pull.RecoveringPull = true;
                pull.HoldAnchor = false;
                pull.Direction = 0;
                pull.Deadline = tick + 2;
                NoteFailedShot(pull, actualAnchor != pull.Anchor ? "wrong_anchor" : "blocked_pull");
                DiagLog.Write($"[nav-grapple] state=blocked_pull anchor={pull.Anchor} actual_anchor={actualAnchor} pos={player.position} expected_hold={pull.HoldPosition}; jump to release");
            }
            else if (stalled && pull.HoldAnchor)
            {
                pull.Anchor = actualAnchor;
                pull.Holding = true;
                SetDirection(player, 0);
                DiagLog.Write($"[nav-grapple] state=holding anchor={pull.Anchor} actual_anchor={actualAnchor} pos={player.position} latched={player.grapCount}");
                return false;
            }
        }
        string abort = hook?.ai[0] == 1 ? "retracting" : tick > pull.Deadline ? "deadline"
            : hook == null && tick - pull.ShotAt > 2 ? pull.ProjectileIndex < 0 ? "no_projectile" : "projectile_lost"
            : hook?.ai[0] != 2 && !SafeNextMotion(player, traps, flightDirection, pull.HoldJump)
                ? "unsafe_motion" : null;
        if (abort != null)
        {
            if (abort == "retracting" && pull.PullUpdates == 0) NoteFailedShot(pull, abort);
            if (abort == "unsafe_motion" && pull.Planned && hook?.ai[0] == 0)
            {
                pull.Planned = false;
                pull.FallCatch = true;
                pull.Direction = 0;
                SetDirection(player, 0);
                player.controlJump = false;
                DiagLog.Write($"[nav-grapple] state=flight_handoff anchor={pull.Anchor} reason={abort}");
                return false;
            }
            DiagLog.Write($"[nav-grapple] state=aborted anchor={pull.Anchor} elapsed={tick - pull.ShotAt} reason={abort}");
            Stop();
            return false;
        }
        SetDirection(player, flightDirection);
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

        pull.PullUpdates++;
        if (pull.FallCatch ? !CanReleaseFallCatch(player, pull, hook)
            : !pull.RecoveringPull && (pull.HoldAnchor || pull.Next == null && pull.PullUpdates < pull.PullFrames))
        {
            original(player);
            return;
        }
        player.controlJump = player.releaseJump = true;
        int jumpBefore = player.jump;
        original(player);
        if (player.grapCount != 0) return;
        pull.ReleasedAt = Main.GameUpdateCount;
        if (pull.Next != null && (player.jump > 0 || pull.Climb)) pull.JumpStartedAt = pull.ReleasedAt;
        if (pull.Planned) PlannedReleased = !pull.RecoveringPull;
        DiagLog.Write($"[nav-grapple] state=detached anchor={pull.Anchor} actual_anchor={hook.Center.ToTileCoordinates()} elapsed={pull.ReleasedAt - pull.ShotAt} attached_updates={pull.PullUpdates} fall_catch={pull.FallCatch} vx={player.velocity.X:0.##} vy={player.velocity.Y:0.##} jump_before={jumpBefore} jump_after={player.jump}");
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

    static bool TravelSafe(Player player, NavigationHazards.Trap[] traps, Vector2 start, Vector2 end,
        BodySafetyMemo bodySafety = null)
    {
        int samples = Math.Max(1, (int)Math.Ceiling(Vector2.Distance(start, end) / 4));
        for (int i = 0; i <= samples; i++)
        {
            var point = Vector2.Lerp(start, end, i / (float)samples);
            if (bodySafety == null || !bodySafety.TryGet(point, out bool safe))
            {
                safe = VanillaContactRegion.SafeBody(point, player.width, player.height)
                    && AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation, point.X / 16, point.Y / 16,
                        player.width / 16f, player.height / 16f);
                bodySafety?.Set(point, safe);
            }
            if (!safe) return false;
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

    static void SendHook(Player player, Pull pull)
    {
        Cursor.AimPx(pull.Aim.X, pull.Aim.Y);
        if (Main.myPlayer == player.whoAmI)
        {
            player.QuickGrapple();
            int index = FindHook(player, pull.Type);
            if (index >= 0)
            {
                pull.ProjectileIndex = index;
                pull.ProjectileIdentity = Main.projectile[index].identity;
                player.controlHook = false;
                return;
            }
        }
        player.controlHook = player.releaseHook = true;
    }

    internal static bool TickFallCatch(Player player, NavigationHazards.Trap[] traps)
    {
        if (active is not { FallCatch: true } pull || pull.Player != player) return false;
        if (pull.ReleasedAt == 0 || pull.Direction != 0 && !VanillaContactRegion.Supported(player.position, player.width, player.height))
            return Tick(player, traps);
        DiagLog.Write($"[nav-grapple] state=fall_catch_finished pos={player.position} fall_start={player.fallStart}");
        Stop();
        return false;
    }

    internal static void CancelFallCatch(Player player)
    {
        if (active is { FallCatch: true } pull && pull.Player == player) Stop();
    }

    internal static Movement? PlanFallCatch(Player player, NavigationHazards.Trap[] traps,
        IReadOnlyList<Vector2> falling, Vector2 landing)
    {
        if (EquippedHook(player) is not { } item || player.grapCount != 0) return null;
        if (FindHook(player) >= 0) return null;
        float range = JevariaCombat.GameMovement.GrappleState(player, findAnchors: false)["range_pixels"].GetValue<float>();
        if (range <= 0) return null;
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        var offset = player.Center - player.position;
        var motion = Motion(player);
        float speed = PullSpeed(item.shoot);
        int bestFlight = falling.Count - 1;
        Movement? best = null;
        foreach (var (anchor, aim, time) in PlannedAnchors(player.Center, range, item.shootSpeed).DistinctBy(c => c.Anchor))
        {
            if (time >= bestFlight) continue;
            Vector2 at = falling[time - 1];
            motion.Px = at.X; motion.Py = at.Y;
            var force = PullTowards(AnchorCenter(anchor) - offset, at, speed);
            var next = PhysicsSimulator.StepGrapple(motion, physics, force);
            var caught = Position(next);
            if (FallSafety.LandingDamage(player, landing, (int)(caught.Y / 16)) > 0
                || !TravelSafe(player, traps, at, caught)) continue;
            best = new Movement(anchor, aim, item.shoot, time, 1, 0);
            bestFlight = time;
        }
        return best;
    }

    internal static bool StartFallCatch(Player player, Movement movement)
    {
        if (!FirePlanned(player, movement, default)) return false;
        active.Planned = false;
        active.FallCatch = true;
        return true;
    }

    static bool CanReleaseFallCatch(Player player, Pull pull, Projectile hook)
    {
        if (pull.PullUpdates < 2) return false;
        var position = player.position;
        bool stalled = pull.LastAttachedPosition == position;
        pull.LastAttachedPosition = position;
        int fallStart = (int)(position.Y / 16);
        var force = PullTowards(hook.Center, player.Center, PullSpeed(pull.Type));
        bool nativeJump = force.Y == 0 || player.wet && MathF.Abs(force.Y) < .02f;
        force.Y = nativeJump ? -Player.jumpSpeed : force.Y + .01f;
        if (!stalled)
        {
            var prediction = NavigationSurvival.ProjectLanding(player, position, force, fallStart, 60);
            return prediction.Landed && prediction.Damage == 0;
        }

        var physics = PhysicsSimulator.Params.FromPlayer(player);
        var launch = PhysicsSimulator.StepGrapple(Motion(player), physics, force);
        if (nativeJump) launch.JumpFramesLeft = launch.JumpHStart = Player.jumpHeight / 2;
        var traps = RecedingNav.HazardSnapshot;
        if (!TravelSafe(player, traps, position, Position(launch))) return false;
        int toward = RecedingNav.DisplayGoal is { } goal ? Math.Sign(goal.X * 16 + 8 - player.Center.X) : 1;
        foreach (int direction in new[] { toward, -toward, 0 }.Distinct())
        {
            var pose = launch;
            int start = fallStart;
            for (int frame = 0; frame < 90; frame++)
            {
                var next = PhysicsSimulator.Step(pose, new PhysicsSimulator.ControlInput
                { Left = direction < 0, Right = direction > 0, Jump = pose.JumpFramesLeft > 0 }, physics);
                if (!TravelSafe(player, traps, Position(pose), Position(next))) break;
                if (next.Grounded)
                {
                    if (FallSafety.LandingDamage(player, Position(next), start) != 0) break;
                    pull.Direction = direction;
                    SetDirection(player, direction);
                    DiagLog.Write($"[nav-grapple] state=fall_catch_exit pos={position} landing={Position(next)} dir={direction}");
                    return true;
                }
                start = FallSafety.ResetDistance(player, Position(next), start, next.Vy, frame);
                pose = next;
            }
        }
        return false;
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
        if (active is { ReleasedAt: 0, FallCatch: false } pull && OwnedProjectile(pull) is { } hook && hook.ai[0] != 1)
        {
            pull.LastAttachedPosition = null;
            BotState.interrupted = pull;
            DiagLog.Write($"[nav-grapple] state=interrupted actor={pull.Player.whoAmI} hook={pull.ProjectileIdentity} phase={hook.ai[0]} pos={pull.Player.position}");
        }
        active = null;
    }

    internal static void Reset()
    {
        Stop();
        BotState.Forecast = null;
        climb = null;
        unreachableClimbAnchors.Clear();
        corridor = null;
        attemptedAnchors.Clear();
        nextSearch = 0;
    }
}

internal sealed class NavigationGrappleSystem : Terraria.ModLoader.ModSystem
{
    public override void Load() => On_Player.GrappleMovement += NavigationGrapple.ReleaseAtPull;
    public override void Unload() => On_Player.GrappleMovement -= NavigationGrapple.ReleaseAtPull;
}
