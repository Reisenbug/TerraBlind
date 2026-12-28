using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria.ID;

namespace TerraBlind.JevariaCombat;

internal sealed class FeatherfallMotion
{
    ulong lastTick;
    float lastVy, sample, downScale = 1;

    internal void Observe(ulong tick, float vy, float gravity, bool heldDown)
    {
        float scale = heldDown && tick == lastTick + 1 ? (vy - lastVy) / gravity : 0;
        if (scale is < .5f or > 3f) scale = 0;
        if (scale > 0 && Math.Abs(scale - sample) < .02f) downScale = scale;
        sample = scale;
        lastTick = tick;
        lastVy = vy;
    }

    internal (float Gravity, float MaxFall) Step(float gravity, float maxFall, float vy, bool up, bool down)
    {
        if (down) return (gravity * downScale, maxFall);
        if (!up) return (gravity / 3f, maxFall / 3f);
        float drift = gravity / 10f;
        return (drift, vy + drift > maxFall / 5f ? maxFall / 10f : maxFall / 5f);
    }
}

internal sealed class BattleOrders
{
    int issued, applied;
    string order, mode;
    Vector2 origin;
    ulong start;

    internal int Next() => ++issued;

    internal bool Apply(int serial, string choice, string message, Vector2 tiles, ulong tick)
    {
        if (serial <= applied) return false;
        applied = serial;
        order = choice == "clear" ? null : message;
        mode = choice;
        origin = tiles;
        start = tick;
        return true;
    }

    internal float? Altitude(float y, ulong tick)
    {
        if (order == null || mode is not ("lower" or "higher")) return null;
        int direction = mode == "lower" ? 1 : -1;
        float target = origin.Y + 8 * direction;
        if (tick - start < 360 && direction * (target - y) > 0) return target;
        order = null;
        return null;
    }

    internal bool CloseIn(bool targeted) => mode == "near" || mode == "lure" && targeted;

    internal string Guidance(Vector2 tiles, ulong tick)
    {
        var target = Altitude(tiles.Y, tick);
        if (mode == "shift" && tick - start >= 360) order = null;
        if (order == null) return null;
        if (mode is "tactic" or "near" or "lure") return "For this fight, while applicable: " + order;
        string goal = target is float y ? $" Move {Math.Abs(y - tiles.Y):F1} tiles {(y > tiles.Y ? "DOWN" : "UP")} from here." : "";
        return $"One adjustment from original x={origin.X:F1}, y={origin.Y:F1}: {order}.{goal}";
    }
}

internal readonly record struct BeamSweep(Vector2 Origin, Vector2 Drift, Vector2 Direction, float Turn, float Length, float Radius)
{
    internal (Vector2 Start, Vector2 End) Segment(int tick)
    {
        var start = Origin + Drift * tick;
        var (sin, cos) = MathF.SinCos(tick * Turn);
        var aim = Direction * cos + new Vector2(-Direction.Y, Direction.X) * sin;
        return (start, start + aim * Length);
    }

    internal float Gap(Vector2 center, Vector2 size, int tick)
    {
        var (a, b) = Segment(tick);
        var unit = (b - a) / Length;
        var normal = new Vector2(-unit.Y, unit.X);
        var relative = center - a;
        float extent(Vector2 axis) => .5f * (Math.Abs(axis.X) * size.X + Math.Abs(axis.Y) * size.Y);
        float along = Vector2.Dot(relative, unit);
        return Math.Max(MathF.Abs(Vector2.Dot(relative, normal)) - extent(normal),
            Math.Max(-along, along - Length) - extent(unit)) - Radius;
    }

    internal int Contact(Vector2 center, Vector2 velocity, Vector2 size, int horizon, Vector2[] path = null)
    {
        for (int t = 0; t <= horizon; t++)
            if (Gap(t > 0 && path != null && t <= path.Length ? path[t - 1] : center + t * velocity, size, t) <= 0)
                return t;
        return -1;
    }
}

internal static class ShotMotion
{
    internal static Vector2 PerTick(Vector2 velocity, int updates, Vector2 step)
    {
        float speed2 = velocity.LengthSquared();
        if (updates > 1 && speed2 > 0 && Vector2.DistanceSquared(step, velocity) < .16f * speed2)
            return velocity;
        return velocity * updates;
    }
}

internal sealed class RingTrack(bool rendered = false)
{
    SafeCircle? last;
    ulong start;
    bool confirmed;
    ulong MaxAge => rendered ? 24UL : 6UL;

    internal SafeCircle? Current(ulong tick)
    {
        if (!confirmed || last is not { } sample || tick < sample.Tick || tick - sample.Tick > MaxAge) return null;
        float dt = Math.Min(4UL, tick - sample.Tick);
        return sample with { Center = sample.Center + dt * sample.Velocity, Radius = Math.Max(0, sample.Radius + dt * sample.RadiusDelta) };
    }

    internal SafeCircle? Update(Vector2 center, float radius, ulong tick)
    {
        if (!float.IsFinite(center.X) || !float.IsFinite(center.Y) || !float.IsFinite(radius) || radius < 96)
        {
            last = null;
            return null;
        }
        if (last is { } same && tick == same.Tick) return confirmed ? same : null;
        var next = new SafeCircle(center, radius, tick);
        if (last is { } previous && tick > previous.Tick && tick - previous.Tick <= MaxAge)
        {
            float elapsed = tick - previous.Tick;
            var velocity = (center - previous.Center) / elapsed;
            float change = (radius - previous.Radius) / elapsed;
            if (velocity.Length() <= 64 && Math.Abs(change) <= (rendered || confirmed ? 32 : 1))
            {
                last = next with { Velocity = velocity, RadiusDelta = change };
                confirmed |= tick - start >= (rendered ? 3UL : 36UL);
                return confirmed ? last : null;
            }
        }
        start = tick;
        confirmed = false;
        last = next;
        return null;
    }

    // Fit in local coordinates so world position does not dominate the normal equations.
    internal static (Vector2 Center, float Radius)? Fit(List<Vector2> points)
    {
        if (points.Count < 12) return null;
        var mean = Vector2.Zero;
        foreach (var point in points) mean += point;
        mean /= points.Count;
        double xx = 0, yy = 0, xy = 0, xr = 0, yr = 0;
        foreach (var point in points)
        {
            var offset = point - mean;
            double x = offset.X, y = offset.Y, r = x * x + y * y;
            xx += x * x; yy += y * y; xy += x * y; xr += x * r; yr += y * r;
        }
        double det = 2 * (xx * yy - xy * xy);
        if (det <= 0) return null;
        var center = mean + new Vector2((float)((yy * xr - xy * yr) / det), (float)((xx * yr - xy * xr) / det));
        float radius = MathF.Sqrt((float)((xx + yy) / points.Count) + Vector2.DistanceSquared(mean, center));
        if (!float.IsFinite(radius) || radius < 96) return null;
        int sectors = 0;
        foreach (var point in points)
        {
            var d = point - center;
            if (Math.Abs(d.Length() - radius) > Math.Max(4, radius * .025f)) return null;
            sectors |= 1 << ((int)MathF.Round(MathF.Atan2(d.Y, d.X) * 4 / MathF.PI) & 7);
        }
        return sectors == 255 ? (center, radius) : null;
    }
}

internal readonly record struct SafeCircle(Vector2 Center, float Radius, ulong Tick, Vector2 Velocity = default, float RadiusDelta = 0)
{
    internal readonly record struct Exposure(int First, int Ticks, float Minimum, float End)
    {
        internal int CompareRisk(Exposure other) => Ticks != other.Ticks ? Ticks.CompareTo(other.Ticks)
            : Ticks == 0 ? 0 : other.End.CompareTo(End);
    }

    internal Exposure Trace(ReadOnlySpan<Vector2> path)
    {
        int first = 0, ticks = 0;
        float minimum = float.MaxValue, margin = 0;
        for (int i = 0; i < path.Length; i++)
        {
            int tick = i + 1;
            margin = Math.Max(0, Radius + RadiusDelta * tick) - Vector2.Distance(path[i], Center + Velocity * tick);
            minimum = Math.Min(minimum, margin);
            if (margin > 0) continue;
            if (ticks++ == 0) first = tick;
        }
        return new(first, ticks, minimum, margin);
    }
}

internal readonly record struct ExitThreat(Vector2 AtExposure, Vector2 Velocity, Vector2 HalfSize, int Remaining)
{
    internal int Contact(Vector2 landing, int horizon, ReadOnlySpan<Vector2> path = default)
    {
        int end = Math.Min(Remaining, horizon);
        if (end < 0) return -1;
        var offset = AtExposure - landing;
        if (path.IsEmpty) return DecisionFacts.FramesUntilContact(offset, Velocity, HalfSize, end);
        if (DecisionFacts.FramesUntilContact(offset, Velocity, HalfSize, 0) == 0) return 0;
        for (int i = 0; i < Math.Min(end, path.Length); i++)
        {
            var next = AtExposure + Velocity * (i + 1) - path[i];
            if (DecisionFacts.FramesUntilContact(offset, next - offset, HalfSize, 1) >= 0) return i + 1;
            offset = next;
        }
        return -1;
    }
}

public static class DecisionFacts
{
    internal const int ImmediateTicks = 12;
    internal const int DodgeForecastTicks = 36;
    internal const int AdvisoryTicks = 60;

    internal static int ContactBand(int tick) => tick <= ImmediateTicks ? 0 :
        tick <= DodgeForecastTicks ? 1 : tick <= AdvisoryTicks ? 2 : 3;

    internal static int? ExitContact(Vector2 landing, Vector2 size, int arrival, int exposed,
        ReadOnlySpan<Vector2> path, List<ExitThreat> threats, List<BeamSweep> beams)
    {
        int skip = exposed - arrival;
        Vector2 start = skip == 0 ? landing : path[skip - 1];
        var remaining = path[skip..];
        int first = remaining.Length + 1;
        foreach (var threat in threats)
        {
            int eta = threat.Contact(start, first - 1, remaining);
            if (eta >= 0) first = eta;
        }
        foreach (var beam in beams)
        for (int t = 0; t < first; t++)
            if (beam.Gap(t == 0 ? start : remaining[t - 1], size, exposed + t) <= 0)
                first = t;
        return first > remaining.Length ? null : exposed + first;
    }

    public static string State(CombatSnapshot snapshot, string bossNotes) => State(snapshot, bossNotes, null);

    public static string State(CombatSnapshot snapshot, string bossNotes, System.Text.Json.Nodes.JsonObject agentConstraints)
        => State(snapshot, bossNotes, agentConstraints, null);

    internal static string State(CombatSnapshot snapshot, string bossNotes, System.Text.Json.Nodes.JsonObject agentConstraints, string attackState,
        (CombatEntity Entity, int Health)[] contactThreats = null)
    {
        bool pillion = snapshot.MountType == MountID.QueenSlime;
        string mountName = pillion ? "Gelatinous Pillion" : "Slimy Saddle";
        string mountSteering = pillion
            ? "It has faster horizontal steering and a short flight time"
            : "It has poor horizontal steering";
        var state = new
        {
            hp_percent = snapshot.Health * 100 / Math.Max(1, snapshot.MaxHealth),
            i_am_losing_health_over_time = snapshot.LosingHealthOverTime,
            my_speed_to_the_right = (int)(snapshot.Player.Velocity.X * (snapshot.HoneyWet ? .25f : 1f) * 60f / 16f),
            my_speed_upward = (int)(-snapshot.Player.Velocity.Y * (snapshot.HoneyWet ? .25f : 1f) * 60f / 16f),
            honey = new { touching = snapshot.HoneyWet, surface_below_feet_tiles = snapshot.HoneyBelowPixels / 16,
                effect = "Honey slows movement to a quarter speed. Escape upward. A lower platform can stop a drop before the pool." },
            movement = new
            {
                can_double_jump = snapshot.CanDoubleJump,
                can_fly = snapshot.CanFly,
                has_hook = snapshot.HasHook,
                vertical_mount = snapshot.HasMount ? mountName : "none"
            },
            threats = snapshot.Bosses.Concat(snapshot.Parts)
                .DistinctBy(entity => entity.Id)
                .Where(entity => (Math.Abs(entity.Center.X - snapshot.Player.Center.X) +
                    Math.Abs(entity.Center.Y - snapshot.Player.Center.Y)) / 16f <= 200f)
                .Select(entity => BossThreat(entity, snapshot)).ToArray(),
            nearby_contact_enemies = contactThreats?.Select(threat => new
            {
                id = threat.Entity.Id,
                contact = ProjectileThreat(threat.Entity, snapshot),
                hp = threat.Health
            }).ToArray(),
            incoming_projectiles = snapshot.Projectiles
                .Select(entity => (Entity: entity, Frames: FramesUntilContact(entity, snapshot.Player)))
                .Where(item => item.Frames >= 0 || Vector2.DistanceSquared(item.Entity.Center, snapshot.Player.Center) <= 30f * 30f * 16f * 16f)
                .Where(item => item.Frames >= 0 || Vector2.DistanceSquared(item.Entity.Center, snapshot.Player.Center) <= 96f * 96f ||
                    (item.Entity.Center.X < snapshot.Player.Center.X && item.Entity.Velocity.X > 0.1f) ||
                    (item.Entity.Center.X > snapshot.Player.Center.X && item.Entity.Velocity.X < -0.1f) ||
                    (item.Entity.Center.Y < snapshot.Player.Center.Y && item.Entity.Velocity.Y > 0.1f) ||
                    (item.Entity.Center.Y > snapshot.Player.Center.Y && item.Entity.Velocity.Y < -0.1f))
                .OrderBy(item => item.Frames < 0 ? int.MaxValue : item.Frames)
                .Take(12)
                .Select(item => ProjectileThreat(item.Entity, snapshot, item.Frames)).ToArray(),
            room = new
            {
                left = Room(snapshot.SolidDistances.Left, snapshot.WorldDistances.Left),
                right = Room(snapshot.SolidDistances.Right, snapshot.WorldDistances.Right),
                above = Room(snapshot.SolidDistances.Up, snapshot.WorldDistances.Up),
                below = Room(snapshot.SolidDistances.Down, snapshot.WorldDistances.Down)
            },
            boss_notes = bossNotes,
            attack = attackState == null ? null : new { weapon = snapshot.WeaponName, last_state = attackState },
            agent_constraints = agentConstraints == null ? null : new
            {
                units = "world tiles, y increases downward",
                meaning = "confine: player body stays inside region; deny: listed behaviors blocked inside region",
                player_bounds = new { x = (snapshot.Player.Center.X - snapshot.Player.Size.X / 2) / 16,
                    y = (snapshot.Player.Center.Y - snapshot.Player.Size.Y / 2) / 16,
                    width = snapshot.Player.Size.X / 16, height = snapshot.Player.Size.Y / 16 },
                policy = agentConstraints
            }
        };
        return JsonSerializer.Serialize(state);
    }

    public static string Describe(DodgeOption option, CombatSnapshot snapshot, bool pvp = false)
        => Describe(option, snapshot, null, pvp);

    internal static string Describe(DodgeOption option, CombatSnapshot snapshot,
        (CombatEntity Entity, int Health)[] contactThreats, bool pvp = false, Vector2[] trajectory = null,
        IReadOnlyList<BeamSweep> beams = null, bool glide = false)
    {
        string drift = glide ? "Featherfall: hold W without jumping or using wings. Slow descent or coast upward on momentum. " : "";
        if (option.Intent.Direction == DodgeDirection.Stay)
        {
            string motion = glide ? drift : pvp ? $"Hold position. {OpponentDistance(snapshot, snapshot.Player.Center)}" : DirectionDescription(DodgeDirection.Stay);
            if (!pvp && trajectory is { Length: > 0 })
                motion += $" Simulated displacement over {trajectory.Length} ticks: {(trajectory[^1].Y - snapshot.Player.Center.Y) / 16:0.#} cells down.";
            return motion + " " + DescribeContact(snapshot, Vector2.Zero, contactThreats, trajectory, pvp, beams);
        }
        bool pillion = snapshot.MountType == MountID.QueenSlime;
        return drift + RouteDescription(option.Intent.Direction, snapshot, option.Intent.HorizontalSize,
            option.Intent.VerticalSize == Magnitude.Large, pvp, contactThreats, trajectory, option.Intent.Dash, beams) + " " + ActionDescription(option,
            pillion ? "Gelatinous Pillion" : "Slimy Saddle",
            pillion ? "It has faster horizontal steering and a short flight time" : "It has poor horizontal steering");
    }

    private static string ActionName(DodgeIntent intent)
    {
        if (intent.Direction == DodgeDirection.Stay) return "Stay";
        (int x, int y) = Components(intent.Direction);
        string horizontal = x == 0 ? "" : $"{(x < 0 ? "Left" : "Right")}{intent.HorizontalSize}";
        string vertical = y == 0 ? "" : $"{(y < 0 ? "Up" : "Down")}{intent.VerticalSize}";
        return intent.Dash ? intent.Direction + "Dash" : horizontal + vertical;
    }

    private static string DirectionDescription(DodgeDirection direction)
    {
        if (direction == DodgeDirection.Stay)
            return "Stay only if no approaching threat requires movement and I have room to escape later.";
        (int x, int y) = Components(direction);
        string horizontal = x == 0 ? "" : x < 0 ? "left" : "right";
        string vertical = y == 0 ? "" : y < 0 ? "up" : "down";
        return x == 0 ? $"Move {vertical}." : y == 0 ? $"Move {horizontal}." :
            $"Move {vertical} and {horizontal}.";
    }

    private static string OpponentDistance(CombatSnapshot snapshot, Vector2 playerAfter)
    {
        var opponent = snapshot.Boss;
        float current = Vector2.Distance(opponent.Center, snapshot.Player.Center) / 16f;
        float after = Vector2.Distance(opponent.Center + opponent.Velocity * DodgeForecastTicks, playerAfter) / 16f;
        return $"Opponent distance in {DodgeForecastTicks} ticks if their velocity holds: {current:0.#} -> ~{after:0.#} tiles.";
    }

    private static Vector2 Travel(DodgeDirection direction, CombatSnapshot snapshot, Magnitude horizontalSize,
        bool burst, out float horizontalRoom, out float verticalRoom)
    {
        (int x, int y) = Components(direction);
        horizontalRoom = x < 0
            ? Room(snapshot.SolidDistances.Left, snapshot.WorldDistances.Left)
            : Room(snapshot.SolidDistances.Right, snapshot.WorldDistances.Right);
        verticalRoom = y < 0
            ? Room(snapshot.SolidDistances.Up, snapshot.WorldDistances.Up)
            : Room(snapshot.SolidDistances.Down, snapshot.WorldDistances.Down);
        float mobility = snapshot.HoneyWet ? .25f : 1f;
        float horizontal = x * Math.Min((horizontalSize == Magnitude.Medium ? 20f : 12f) * mobility, horizontalRoom);
        float travelEstimate = burst ? (y < 0 ? 18f : 22f) : (y < 0 ? 10f : 18f);
        float vertical = y * Math.Min(travelEstimate * mobility, verticalRoom);
        return new(horizontal * 16f, vertical * 16f);
    }

    internal static Vector2 EstimatedStep(CombatSnapshot snapshot, DodgeOption option)
    {
        var intent = option.Intent;
        return option.HookTarget is Vector2 anchor ? anchor - snapshot.Player.Center
            : Travel(intent.Direction, snapshot, intent.HorizontalSize, intent.VerticalSize == Magnitude.Large, out _, out _);
    }

    internal static IReadOnlyList<DodgeOption> SpacingOptions(CombatSnapshot snapshot, float goalTiles)
    {
        var all = snapshot.AvailableActions;
        bool Threatened(CombatEntity player) => snapshot.Projectiles.Any(shot =>
            shot.Damage > 0 && FramesUntilContact(shot, player, DodgeForecastTicks) >= 0);
        if (Threatened(snapshot.Player)) return all;
        Vector2 offset = snapshot.Boss.Center + snapshot.Boss.Velocity * DodgeForecastTicks - snapshot.Player.Center;
        float gap = Math.Abs(offset.Length() - goalTiles * 16);
        var progress = new List<DodgeOption>();
        foreach (var option in all)
        {
            var step = EstimatedStep(snapshot, option);
            if (Math.Abs((offset - step).Length() - goalTiles * 16) >= gap) continue;
            if (!Threatened(snapshot.Player with { Velocity = step / DodgeForecastTicks })) progress.Add(option);
        }
        return progress.Count >= 2 ? progress : all;
    }

    private static string RouteDescription(DodgeDirection direction, CombatSnapshot snapshot,
        Magnitude horizontalSize, bool burst, bool pvp, (CombatEntity Entity, int Health)[] contactThreats, Vector2[] trajectory, bool dash,
        IReadOnlyList<BeamSweep> beams)
    {
        (int x, int y) = Components(direction);
        var displacement = Travel(direction, snapshot, horizontalSize, burst, out float horizontalRoom, out float verticalRoom);
        if (trajectory != null) displacement = trajectory[^1] - snapshot.Player.Center;
        float horizontal = displacement.X / 16f, vertical = displacement.Y / 16f;
        Vector2 playerAfter = snapshot.Player.Center + displacement;
        string bossClearance = pvp ? "" : string.Join("; ", snapshot.Bosses.Concat(snapshot.Parts)
            .Where(boss => Vector2.Distance(boss.Center, snapshot.Player.Center) < 70f * 16f)
            .Select(boss =>
            {
                float current = Vector2.Distance(boss.Center, snapshot.Player.Center);
                float after = Vector2.Distance(boss.Center + boss.Velocity * DodgeForecastTicks, playerAfter);
                return $"{boss.Name}: {(after - current > 5f * 16f ? "opens space" :
                    after - current < -5f * 16f ? "closes space" : "little separation change")}";
            }));
        return $"{DirectionDescription(direction)} {(trajectory == null ? "Approximate" : "Simulated")} displacement over {DodgeForecastTicks} ticks: " +
            $"{horizontal:0.#} cells right, {vertical:0.#} cells down. " +
            (dash ? "Accessory dash, estimated speed and timing. " : burst ? "Mount for faster vertical travel while holding W or S. " :
                y == 0 ? "Ordinary horizontal travel. " : "Ordinary vertical travel. ") +
            (pvp ? OpponentDistance(snapshot, playerAfter) : $"Boss clearance trend if current motion continues: {(bossClearance.Length == 0 ? "no nearby boss" : bossClearance)}.") + " " +
            DescribeContact(snapshot, displacement, contactThreats, trajectory, pvp, beams) + " " +
            $"Room to obstacle: horizontal {(x == 0 ? 0f : horizontalRoom):0}, " +
            $"vertical {(y == 0 ? 0f : verticalRoom):0} cells.";
    }

    private static string DescribeContact(CombatSnapshot snapshot, Vector2 displacement,
        (CombatEntity Entity, int Health)[] contactThreats, Vector2[] trajectory, bool pvp, IReadOnlyList<BeamSweep> beams)
    {
        var projectedPlayer = snapshot.Player with { Velocity = displacement / DodgeForecastTicks };
        int earliest = DodgeForecastTicks + 1;
        string first = "";
        void Check(CombatEntity entity, string kind)
        {
            int ticks = trajectory == null ? FramesUntilContact(entity, projectedPlayer, DodgeForecastTicks)
                : TraceContact(entity, snapshot.Player, trajectory, earliest);
            if (ticks < 0 || ticks >= earliest || entity.Damage <= 0) return;
            earliest = ticks;
            first = $"{kind} in {ticks} ticks (~{entity.Damage} damage before immunity)";
        }
        foreach (var entity in snapshot.Projectiles) Check(entity, "projectile");
        if (beams != null)
            foreach (var beam in beams)
            {
                int tick = beam.Contact(projectedPlayer.Center, projectedPlayer.Velocity, projectedPlayer.Size, earliest - 1, trajectory);
                if (tick < 0) continue;
                earliest = tick;
                first = $"sweeping beam in {tick} ticks";
            }
        if (!pvp)
            foreach (var entity in snapshot.Bosses) Check(entity, "enemy body");
        foreach (var entity in snapshot.Parts) Check(entity, "enemy body");
        if (contactThreats != null)
            foreach (var (entity, _) in contactThreats) Check(entity, entity.Name + " contact");
        return earliest <= DodgeForecastTicks ? $"Projected contact: {first}."
            : $"{(trajectory == null ? "Linear estimate" : "Simulated movement")}: no predicted contact in {DodgeForecastTicks} ticks.";
    }

    internal static int TraceContact(CombatEntity entity, CombatEntity player, Vector2[] trajectory, int earliest)
    {
        var extent = (entity.Size + player.Size) * .5f;
        for (int tick = 0; tick < earliest && tick <= trajectory.Length; tick++)
        {
            var center = tick == 0 ? player.Center : trajectory[tick - 1];
            var delta = entity.Center + entity.Velocity * tick - center;
            if (MathF.Abs(delta.X) < extent.X && MathF.Abs(delta.Y) < extent.Y) return tick;
        }
        return -1;
    }

    private static string ActionDescription(DodgeOption option, string mountName,
        string mountSteering)
    {
        DodgeIntent intent = option.Intent;
        if (intent.Direction == DodgeDirection.Stay)
            return "Stay only if no approaching threat requires movement and I have room to escape later.";
        (int x, int y) = Components(intent.Direction);
        string horizontal = x == 0 ? "" : $"Move {(x < 0 ? "left" : "right")}. ";
        string hook = option.HookDistanceCells is float distance
            ? $"Grapple toward a surface {distance:0.#} cells away, then jump free one or two frames after latching. " : "";
        string vertical = y switch
        {
            < 0 when intent.VerticalSize == Magnitude.Large =>
                $"Jump while holding W and mount {mountName} during the rise. {mountSteering} and may hit a ceiling; dismount at the apex. ",
            < 0 => "Jump or use an extra jump while holding W. ",
            > 0 when intent.VerticalSize == Magnitude.Large =>
                $"Mount {mountName} and hold S for a fast descent. {mountSteering}; dismount when the descent ends. ",
            > 0 => "Hold S to descend or pass through a platform. ",
            _ => ""
        };
        return horizontal + hook + vertical;
    }

    private static (int X, int Y) Components(DodgeDirection direction) => direction switch
    {
        DodgeDirection.Up => (0, -1), DodgeDirection.UpRight => (1, -1),
        DodgeDirection.Right => (1, 0), DodgeDirection.DownRight => (1, 1),
        DodgeDirection.Down => (0, 1), DodgeDirection.DownLeft => (-1, 1),
        DodgeDirection.Left => (-1, 0), DodgeDirection.UpLeft => (-1, -1),
        _ => (0, 0)
    };

    private static int Room(float solid, float world)
        => (int)Math.Clamp(Math.Min(solid, world - GameSensor.WorldEdgeCells * 16f) / 16f, 0f, 60f);

    private static object BossThreat(CombatEntity entity, CombatSnapshot snapshot)
        => new
        {
            id = entity.Id, name = entity.Name,
            health_percent = snapshot.BossMotion.FirstOrDefault(motion => motion.Id == entity.Id) is { MaxHealth: > 0 } motion
                ? motion.Health * 100 / motion.MaxHealth : 100,
            contact_damage_percent_of_my_hp = entity.Damage * 100 / Math.Max(1, snapshot.Health),
            cells_to_my_right = (int)((entity.Center.X - snapshot.Player.Center.X) / 16f),
            cells_above_me = (int)((snapshot.Player.Center.Y - entity.Center.Y) / 16f),
            speed_to_the_right = (int)(entity.Velocity.X * 60f / 16f),
            speed_upward = (int)(-entity.Velocity.Y * 60f / 16f),
            speed_cells_per_second = (int)((Math.Abs(entity.Velocity.X) + Math.Abs(entity.Velocity.Y)) * 60f / 16f),
            top_speed_in_the_last_second = (int)snapshot.BossMotion.FirstOrDefault(motion => motion.Id == entity.Id).BossFastestInTheLastSecond,
            frames_until_it_hits_me = ContactTime(FramesUntilContact(entity, snapshot.Player))
        };

    private static object ProjectileThreat(CombatEntity entity, CombatSnapshot snapshot, int? frames = null) => new
    {
        name = entity.Name,
        damage_percent_of_my_hp = entity.Damage * 100 / Math.Max(1, snapshot.Health),
        cells_to_my_right = (int)((entity.Center.X - snapshot.Player.Center.X) / 16f),
        cells_above_me = (int)((snapshot.Player.Center.Y - entity.Center.Y) / 16f),
        speed_to_the_right = (int)(entity.Velocity.X * 60f / 16f),
        speed_upward = (int)(-entity.Velocity.Y * 60f / 16f),
        frames_until_it_hits_me = ContactTime(frames ?? FramesUntilContact(entity, snapshot.Player))
    };

    private static object ContactTime(int frames) => frames >= 0 ? frames : "not heading at me";

    private static int FramesUntilContact(CombatEntity entity, CombatEntity player, int horizon = 600)
        => FramesUntilContact(entity.Center - player.Center, entity.Velocity - player.Velocity,
            (entity.Size + player.Size) * .5f, horizon);

    internal static int FramesUntilContact(Vector2 offset, Vector2 velocity, Vector2 halfSize, int horizon)
    {
        float enter = 0f, leave = horizon;
        if (!ClipContactAxis(offset.X, velocity.X, halfSize.X, ref enter, ref leave)
            || !ClipContactAxis(offset.Y, velocity.Y, halfSize.Y, ref enter, ref leave)) return -1;
        return (int)MathF.Ceiling(enter);
    }

    private static bool ClipContactAxis(float offset, float velocity, float extent, ref float enter, ref float leave)
    {
        if (velocity == 0f) return MathF.Abs(offset) <= extent;
        float near = (-extent - offset) / velocity;
        float far = (extent - offset) / velocity;
        enter = MathF.Max(enter, MathF.Min(near, far));
        leave = MathF.Min(leave, MathF.Max(near, far));
        return enter <= leave;
    }
}

