using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

internal static class NavigationGrapple
{
    internal readonly record struct Movement(Point Anchor, Vector2 Aim, int Type, int Flight, int PullFrames, int Direction);

    sealed class Pull
    {
        internal Player Player;
        internal Point Anchor;
        internal int Direction, Type;
        internal bool HoldJump;
        internal int PullFrames = 1, PullUpdates;
        internal bool Planned;
        internal ulong ShotAt, Deadline, ReleasedAt;
        internal int ProjectileIndex = -1, ProjectileIdentity;
    }

    static Pull active;
    static readonly HashSet<Point> attemptedAnchors = new();
    static ulong nextSearch;
    internal static bool Active => active != null;
    internal static bool PlannedActive => active?.Planned == true;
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
            NavigationHazards.Trap[] traps)
    {
        float range = JevariaCombat.GameMovement.GrappleState(player, findAnchors: false)["range_pixels"].GetValue<float>();
        if (range <= 0) yield break;
        var start = new PhysicsSimulator.State { Px = from.Px, Py = from.Py, Vx = from.Vx, Vy = from.Vy, Grounded = from.Grounded };
        var center = Position(start) + new Vector2(player.width / 2f, player.height / 2f);
        var neutral = new PhysicsSimulator.ControlInput();
        int flightLimit = (int)Math.Ceiling(range / item.shootSpeed);
        var flight = new List<PhysicsSimulator.ControlInput>();
        var air = start;
        for (int frame = 0; frame < flightLimit; frame++)
        {
            var next = PhysicsSimulator.Step(air, neutral, physics);
            if (!TravelSafe(player, traps, Position(air), Position(next))) break;
            flight.Add(Frame(neutral, next));
            air = next;
        }
        var tested = new HashSet<Point>();
        var startCell = StateSpacePlanner.StandCell(from.Px, from.Py);
        var landings = new Dictionary<((int, int) Cell, int Direction), (StateSpacePlanner.SSNode, List<PhysicsSimulator.ControlInput>)>();
        foreach (var (anchor, aim) in Anchors(center, range))
        {
            if (!tested.Add(anchor)) continue;
            var anchorCenter = new Vector2(anchor.X * 16 + 8, anchor.Y * 16 + 8);
            int time = Math.Max(1, (int)Math.Ceiling(Vector2.Distance(anchorCenter, center) / item.shootSpeed));
            if (time > flight.Count) continue;
            var last = flight[time - 1];
            var pulling = new PhysicsSimulator.State { Px = last.Px, Py = last.Py, Vx = last.Vx, Vy = last.Vy };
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
                if (!TravelSafe(player, traps, before, Position(nextPull))) break;
                bool atAnchor = Vector2.DistanceSquared(before, Position(nextPull)) < .01f || distance <= speed;
                pullFrames.Add(Frame(neutral, nextPull));
                if (hold == 1 || atAnchor || hold == pullLimit || Vector2.DistanceSquared(lastReleasePoint, Position(nextPull)) >= 16 * 16)
                {
                    lastReleasePoint = Position(nextPull);
                    bool wet = Collision.WetCollision(before, player.width, player.height);
                    var releaseForce = force;
                    releaseForce.Y = (force.Y == 0 || wet && MathF.Abs(force.Y) < .02f)
                        ? -(wet ? Player.jumpSpeed : physics.JumpSpeed) : force.Y + .01f;
                    var release = PhysicsSimulator.StepGrapple(pulling, physics, releaseForce);
                    if (!TravelSafe(player, traps, before, Position(release))) break;
                    for (int direction = -1; direction <= 1; direction++)
                    {
                        var movement = new Movement(anchor, aim, item.shoot, time, hold, direction);
                        var frames = flight.GetRange(0, time);
                        frames.AddRange(pullFrames);
                        frames[^1] = Frame(neutral, release);
                        var first = frames[0];
                        first.Grapple = movement;
                        frames[0] = first;
                        var coast = new PhysicsSimulator.ControlInput { Left = direction < 0, Right = direction > 0 };
                        var landing = release;
                        int fallStart = (int)(before.Y / 16f);
                        while (true)
                        {
                            if (landing.Grounded)
                            {
                                if (FallSafety.LandingDamage(player, Position(landing), fallStart) > 0) break;
                                var cell = StateSpacePlanner.StandCell(landing.Px, landing.Py);
                                var key = (cell, Math.Sign(landing.Vx));
                                if (cell != startCell && (!landings.TryGetValue(key, out var prior) || frames.Count < prior.Item2.Count))
                                    landings[key] = (new StateSpacePlanner.SSNode
                                    { Px = landing.Px, Py = landing.Py, Vx = landing.Vx, Vy = landing.Vy, Grounded = true }, frames);
                                break;
                            }
                            var next = PhysicsSimulator.Step(landing, coast, physics);
                            if (!TravelSafe(player, traps, Position(landing), Position(next))) break;
                            frames.Add(Frame(coast, next));
                            landing = next;
                            fallStart = FallSafety.ResetDistance(player, Position(landing), fallStart, landing.Vy, frames.Count);
                            if (frames.Count - time - hold >= flightLimit + pullLimit) break;
                        }
                    }
                }
                pulling = nextPull;
                if (atAnchor) break;
            }
        }
        foreach (var edge in landings.Values) yield return edge;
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

    internal static bool StartPlanned(Player player, Movement movement)
    {
        PlannedReleased = false;
        if (Active || player.grapCount != 0 || EquippedHook(player)?.shoot != movement.Type
            || FindHook(player) >= 0 || !Main.tile[movement.Anchor.X, movement.Anchor.Y].HasUnactuatedTile) return false;
        active = new Pull
        {
            Player = player, Anchor = movement.Anchor, Type = movement.Type, Direction = movement.Direction,
            Planned = true, PullFrames = movement.PullFrames, ShotAt = Main.GameUpdateCount,
            Deadline = Main.GameUpdateCount + (ulong)(movement.Flight + movement.PullFrames + 6)
        };
        Cursor.AimPx(movement.Aim.X, movement.Aim.Y);
        SetDirection(player, 0);
        player.controlHook = player.releaseHook = true;
        DiagLog.Write($"[nav-grapple] state=planned anchor={movement.Anchor} pull_frames={movement.PullFrames} coast_dir={movement.Direction}");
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
            anchored.JumpFramesLeft = 0; anchored.JumpHStart = 0;
            if (!TravelSafe(player, traps, beforePull, Position(anchored))) continue;
            var coast = input;
            coast.Jump = false;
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

    static Vector2 Position(PhysicsSimulator.State state) => new(state.Px, state.Py);

    static PhysicsSimulator.State Motion(Player p) => new()
    {
        Px = p.position.X, Py = p.position.Y, Vx = p.velocity.X, Vy = p.velocity.Y, WasWet = p.wet,
        JumpFramesLeft = p.jump, JumpHStart = p.jump
    };

    internal static bool Tick(Player player, NavigationHazards.Trap[] traps, bool planned = false)
    {
        if (active is not { } pull || pull.Planned != planned) return false;
        if (pull.Player != player || player.dead || player.mount.Active)
        { Stop(); return false; }
        ulong tick = Main.GameUpdateCount;
        if (pull.ReleasedAt != 0)
        {
            if (player.velocity.Y == 0 || !SafeNextMotion(player, traps, pull.Direction, holdJump: false))
            { Stop(); return false; }
            SetDirection(player, pull.Direction);
            return true;
        }

        int index = pull.ProjectileIndex < 0 ? FindHook(player, pull.Type) : -1;
        if (index >= 0)
        {
            pull.ProjectileIndex = index;
            pull.ProjectileIdentity = Main.projectile[index].identity;
        }
        var hook = OwnedProjectile(pull);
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

        if (++pull.PullUpdates < pull.PullFrames)
        {
            original(player);
            return;
        }
        player.controlJump = player.releaseJump = true;
        original(player);
        if (player.grapCount != 0) return;
        pull.ReleasedAt = Main.GameUpdateCount;
        if (pull.Planned) PlannedReleased = true;
        DiagLog.Write($"[nav-grapple] state=detached anchor={pull.Anchor} elapsed={pull.ReleasedAt - pull.ShotAt} vx={player.velocity.X:0.##} vy={player.velocity.Y:0.##}");
    }

    static bool SafeNextMotion(Player player, NavigationHazards.Trap[] traps, int direction, bool holdJump)
    {
        var next = PhysicsSimulator.Step(Motion(player), new PhysicsSimulator.ControlInput
        { Left = direction < 0, Right = direction > 0, Jump = holdJump }, PhysicsSimulator.Params.FromPlayer(player));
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
