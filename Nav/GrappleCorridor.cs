using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

internal static partial class NavigationGrapple
{
    sealed class Corridor(Vector2 origin, int radius, int[] distance, int exit, int approach, float turnX)
    {
        internal readonly HashSet<((int, int) Cell, Point Anchor)> Tried = new();
        internal int Side => radius * 2 + 1;
        internal int Exit => exit;
        internal ulong NextSearch;
        internal int Direction;
        internal bool ReachedTurn;

        internal float TurnDistance(Vector2 point) => Math.Max(0, (point.X - turnX) * approach) / 8;

        internal int Distance(Player player, NavigationHazards.Trap[] traps, Vector2 point, BodySafetyMemo memo = null)
        {
            int x = radius + (int)MathF.Round((point.X - origin.X) / 8f);
            int y = radius + (int)MathF.Round((point.Y - origin.Y) / 8f);
            if ((uint)x >= (uint)Side || (uint)y >= (uint)Side) return int.MaxValue;
            int index = y * Side + x;
            if (distance[index] >= 0 && Connects(x, y)) return distance[index];
            int best = int.MaxValue;
            for (int row = Math.Max(0, y - 2); row <= Math.Min(Side - 1, y + 2); row++)
                for (int col = Math.Max(0, x - 2); col <= Math.Min(Side - 1, x + 2); col++)
                {
                    int cost = distance[row * Side + col];
                    if (cost < 0) continue;
                    cost += Math.Abs(x - col) + Math.Abs(y - row);
                    if (cost < best && Connects(col, row)) best = cost;
                }
            return best;

            bool Connects(int col, int row) => TravelSafe(player, traps, point,
                origin + new Vector2((col - radius) * 8, (row - radius) * 8), memo);
        }
    }

    sealed class ActorStateCorridor
    {
        public Corridor corridor;
    }

    static readonly HostedAgentState<ActorStateCorridor> actorStatesCorridor = new();
    static ActorStateCorridor BotStateCorridor => actorStatesCorridor.For(NativeAgent.TaskActor);

    static ref Corridor corridor => ref BotStateCorridor.corridor;
    readonly record struct CorridorAction(Movement? Shot, int Direction, bool Jump);
    readonly record struct CorridorSetup(PhysicsSimulator.State Pose, CorridorAction First, int Frames,
        int FallStart, bool ExtraJump, float Score);

    internal static bool StartCorridor(Player player, int goalX, int goalY, NavigationHazards.Trap[] traps)
    {
        if (Active || corridor != null || Main.netMode != NetmodeID.SinglePlayer || player.dead || player.gravDir != 1
            || player.mount.Active || player.grapCount > 0 || EquippedHook(player) == null) return false;
        float range = JevariaCombat.GameMovement.GrappleState(player, findAnchors: false)["range_pixels"].GetValue<float>();
        var goal = new Vector2(goalX * 16 + 8 - player.width / 2f, (goalY + 1) * 16 - player.height);
        var origin = player.position;
        var delta = goal - origin;
        int direction = Math.Sign(delta.X);
        if (range <= 0 || direction == 0 || Math.Max(Math.Abs(delta.X), Math.Abs(delta.Y)) >= range * 2) return false;

        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        int radius = (int)Math.Ceiling(range / 4) + 1, side = radius * 2 + 1;
        int start = radius * side + radius;
        int finish = (radius + (int)MathF.Round(delta.Y / 8)) * side + radius + (int)MathF.Round(delta.X / 8);
        if (!Clear(Position(finish))) finish -= side;
        if (!Clear(Position(finish))) return false;
        var distance = new int[side * side];
        Array.Fill(distance, -1);
        var next = new int[distance.Length];
        var open = new PriorityQueue<(int Cell, int Cost), (int Total, int Remaining)>();
        distance[finish] = 0;
        Enqueue(finish, 0);
        while (open.TryDequeue(out var node, out _))
        {
            if (distance[node.Cell] != node.Cost) continue;
            if (node.Cell == start) break;
            int x = node.Cell % side, y = node.Cell / side;
            if (x > 0) Visit(node.Cell - 1);
            if (x < side - 1) Visit(node.Cell + 1);
            if (y > 0) Visit(node.Cell - side);
            if (y < side - 1) Visit(node.Cell + side);

            void Visit(int neighbor)
            {
                int cost = node.Cost + 1;
                if (distance[neighbor] >= 0 && distance[neighbor] <= cost) return;
                var position = Position(neighbor);
                if (!Clear(position) || !Clear((position + Position(node.Cell)) * .5f)) return;
                distance[neighbor] = cost;
                next[neighbor] = node.Cell;
                Enqueue(neighbor, cost);
            }
        }
        if (distance[start] < 0) return false;
        bool wentAround = false;
        int exit = -1, turn = start;
        for (int cell = start; cell != finish; cell = next[cell])
        {
            int travel = (cell % side - radius) * direction;
            if (travel < 0)
            {
                if (travel < (turn % side - radius) * direction) turn = cell;
                wentAround = true;
                exit = -1;
            }
            if (wentAround && travel > 0 && exit < 0) exit = distance[cell];
        }
        if (exit < 0) return false;
        corridor = new Corridor(origin, radius, distance, exit, direction, Position(turn).X);
        DiagLog.Write($"[grapple-corridor] begin={origin} goal={goal} turn={Position(turn)} length={distance[start]} exit={exit} compute_ms={System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds:0.0}");
        return TickCorridor(player, traps);

        Vector2 Position(int index) => origin + new Vector2((index % side - radius) * 8, (index / side - radius) * 8);
        bool Clear(Vector2 point) => TravelSafe(player, traps, point, point);
        void Enqueue(int index, int cost)
        {
            int remaining = Math.Abs(index % side - radius) + Math.Abs(index / side - radius);
            open.Enqueue((index, cost), (cost + remaining, remaining));
        }
    }

    internal static bool TickCorridor(Player player, NavigationHazards.Trap[] traps)
    {
        if (corridor is not { } route) return false;
        if (player.dead || EquippedHook(player) is not { } item)
        { ResetCorridor(); return false; }
        if (active is { Corridor: true, ReleasedAt: 0 } && Tick(player, traps)) return true;
        if (active is { Corridor: true, ReleasedAt: > 0 }) active = null;
        if (active != null || player.grapCount != 0) { corridor = null; return false; }
        if (Main.GameUpdateCount < route.NextSearch)
        {
            if (!SafeNextMotion(player, traps, route.Direction, player.jump > 0)) { corridor = null; return false; }
            SetDirection(player, route.Direction);
            player.controlJump = player.jump > 0;
            return true;
        }
        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        route.NextSearch = Main.GameUpdateCount + 6;
        using var memo = new BodySafetyMemo();
        var origin = Motion(player);
        var ph = PhysicsSimulator.Params.FromPlayer(player);
        var cell = StateSpacePlanner.RawCell(origin.Px, origin.Py);
        int initial = route.Distance(player, traps, player.position, memo);
        if (initial <= route.Exit) { ResetCorridor(); return false; }
        route.ReachedTurn |= route.TurnDistance(player.position) == 0;
        float initialScore = Score(player.position, initial, 0);
        float best = initialScore;
        CorridorAction action = default;
        bool chained = false;
        var setups = new List<CorridorSetup>(4);
        float extraDuration = RefreshedJumpDuration(player);

        float range = JevariaCombat.GameMovement.GrappleState(player, findAnchors: false)["range_pixels"].GetValue<float>();
        var offset = player.Center - player.position;
        int flightLimit = (int)Math.Ceiling(range / item.shootSpeed);
        float speed = PullSpeed(item.shoot);
        bool canFire = FindHook(player) < 0 && AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.ItemUse, delegated: true);
        var start = new CorridorSetup(origin, default, 0, player.fallStart, player.AnyExtraJumpUsable(), initialScore);
        Explore(start, second: false);
        foreach (var setup in setups)
            Explore(setup, second: true);

        if (action.Shot is { } movement && FirePlanned(player, movement, default))
        {
            active.Planned = false;
            active.Corridor = true;
            route.Direction = action.Direction;
            route.Tried.Add((cell, movement.Anchor));
        }
        else if (best < initialScore && SafeNextMotion(player, traps, action.Direction,
            action.Jump || player.jump > 0, action.Jump))
        {
            route.Direction = action.Direction;
            SetDirection(player, action.Direction);
            player.controlJump = action.Jump || player.jump > 0;
        }
        else
        {
            corridor = null;
            return false;
        }
        DiagLog.Write($"[grapple-corridor] pos={player.position} from_cost={initialScore:0.0} to_cost={best:0.0} hook={action.Shot?.Anchor} dir={action.Direction} jump={action.Jump} chained={chained} compute_ms={System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds:0.0}");
        return true;

        float Score(Vector2 position, int remaining, int frames) => remaining == int.MaxValue ? float.PositiveInfinity
            : remaining + frames / 8f + (route.ReachedTurn ? 0 : 2 * route.TurnDistance(position));

        void Explore(CorridorSetup setup, bool second)
        {
            var pose = setup.Pose;
            bool grounded = second ? pose.Grounded : player.velocity.Y == 0;
            for (int dir = -1; dir <= 1; dir++)
            {
                Consider(pose, setup, new(null, dir, false), 0, false, second);
                if ((second ? pose.JumpFramesLeft == 0 : player.releaseJump) && (grounded || setup.ExtraJump))
                {
                    var jumping = pose;
                    int height = PhysicsSimulator.JumpHeightAt(jumping, ph);
                    jumping.JumpFramesLeft = grounded ? height : (int)(height * extraDuration) + 1;
                    jumping.JumpHStart = grounded ? 0 : jumping.JumpFramesLeft;
                    Consider(jumping, setup, new(null, dir, true), 0, false, second);
                }
            }

            if (!canFire) return;
            var flight = new List<PhysicsSimulator.State>(flightLimit);
            var flying = pose;
            for (int i = 0; i < flightLimit; i++)
            {
                var next = PhysicsSimulator.Step(flying, new() { Jump = flying.JumpFramesLeft > 0 }, ph);
                if (!TravelSafe(player, traps, Position(flying), Position(next), memo)) break;
                flight.Add(next);
                flying = next;
            }
            foreach (var (anchor, aim, time) in PlannedAnchors(Position(pose) + offset, range, item.shootSpeed).DistinctBy(c => c.Anchor))
            {
                if (time > flight.Count || (second ? setup.First.Shot?.Anchor == anchor : route.Tried.Contains((cell, anchor)))
                    || FailedShot(player, item.shoot, Position(pose) + offset, anchor, pose.Vx, pose.Vy)) continue;
                var pulling = flight[time - 1];
                var target = AnchorCenter(anchor);
                for (int hold = 1; hold <= flightLimit; hold++)
                {
                    var force = target - Position(pulling) - offset;
                    float length = force.Length();
                    if (length > speed) force *= speed / length;
                    var next = PhysicsSimulator.StepGrapple(pulling, ph, force);
                    if (!TravelSafe(player, traps, Position(pulling), Position(next), memo)) break;
                    bool stalled = Vector2.DistanceSquared(Position(pulling), Position(next)) < .01f;
                    if (hold == 1 || hold % 4 == 0 || stalled)
                    {
                        var released = next;
                        released.Vx = force.X; released.Vy = force.Y + .01f;
                        int dir = Math.Sign(force.X);
                        var move = new Movement(anchor, aim, item.shoot, time, hold, dir) { ContinueJump = pose.JumpFramesLeft > 0 };
                        Consider(released, setup, new(move, dir, false), time + hold, true, second);
                    }
                    if (stalled) break;
                    pulling = next;
                }
            }
        }

        void Consider(PhysicsSimulator.State pose, CorridorSetup setup, CorridorAction candidate, int prefix, bool latched, bool second)
        {
            int fallStart = latched ? (int)(pose.Py / 16) : setup.FallStart;
            for (int frame = 0; frame < 12; frame++)
            {
                var input = new PhysicsSimulator.ControlInput
                { Left = candidate.Direction < 0, Right = candidate.Direction > 0, Jump = pose.JumpFramesLeft > 0 };
                var next = PhysicsSimulator.Step(pose, input, ph);
                if (!TravelSafe(player, traps, Position(pose), Position(next), memo)
                    || next.Grounded && FallSafety.LandingDamage(player, Position(next), fallStart) > 0) return;
                fallStart = FallSafety.ResetDistance(player, Position(next), fallStart, next.Vy, prefix + frame);
                pose = next;
            }
            int frames = setup.Frames + prefix + 12;
            float score = Score(Position(pose), route.Distance(player, traps, Position(pose), memo), frames);
            if (score < best)
            {
                best = score;
                action = second ? setup.First : candidate;
                chained = second;
            }
            if (second || float.IsPositiveInfinity(score)) return;
            bool extraJump = pose.Grounded || latched && extraDuration > 0 || setup.ExtraJump && !candidate.Jump;
            var nextSetup = new CorridorSetup(pose, candidate, frames, fallStart, extraJump, score);
            int same = setups.FindIndex(other => Vector2.DistanceSquared(Position(other.Pose), Position(pose)) < 16 * 16
                && Math.Sign(other.Pose.Vy) == Math.Sign(pose.Vy));
            if (same >= 0)
            {
                if (setups[same].Score <= score) return;
                setups.RemoveAt(same);
            }
            int index = setups.FindIndex(other => other.Score > score);
            if (index < 0) index = setups.Count;
            if (index == 3) return;
            setups.Insert(index, nextSetup);
            if (setups.Count > 3) setups.RemoveAt(3);
        }
    }

    internal static void ResetCorridor()
    {
        corridor = null;
        if (active is { Corridor: true }) Stop();
    }
}
