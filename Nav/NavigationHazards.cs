using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

internal sealed class NavigationHazards
{
    internal readonly record struct Trap(int X, int Y, int Type, int FrameX, int FrameY)
    {
        internal string Kind => Type == TileID.PressurePlates ? "pressure_plate"
            : Type == TileID.RollingCactus ? "rolling_cactus"
            : Type == TileID.Explosives || Type == TileID.LandMine ? "explosive" : "overhead_boulder";
        internal JsonObject Evidence() => new()
        {
            ["x"] = X, ["y"] = Y, ["type"] = Type, ["frame_x"] = FrameX, ["frame_y"] = FrameY, ["kind"] = Kind
        };
    }

    readonly HashSet<Trap> accepted = new();
    readonly HashSet<Point> disarmAttempts = new();
    readonly HashSet<Point> retreatAttempts = new();
    readonly HashSet<Point> approachAttempts = new();
    readonly List<Trap> scan = new();
    internal Trap[] Known { get; private set; } = Array.Empty<Trap>();
    internal Trap[] Nearby { get; private set; } = Array.Empty<Trap>();
    public NavigationHazards(JsonArray acceptedTraps)
    {
        if (acceptedTraps == null) return;
        foreach (var trap in acceptedTraps.OfType<JsonObject>())
            if (Value(trap, "x") is int x && Value(trap, "y") is int y && Value(trap, "type") is int type
                && Value(trap, "frame_x") is int fx && Value(trap, "frame_y") is int fy)
                accepted.Add(new Trap(x, y, type, fx, fy));

        static int? Value(JsonObject json, string key) => json[key] is JsonValue value && value.TryGetValue<int>(out int n) ? n : null;
    }

    static Trap At(int x, int y)
    {
        var tile = Main.tile[x, y];
        if (tile.HasUnactuatedTile && tile.TileType is TileID.PressurePlates or TileID.LandMine or TileID.Explosives
            or TileID.RollingCactus or TileID.Boulder or TileID.BouncyBoulder or TileID.LifeCrystalBoulder)
            return new Trap(x, y, tile.TileType, tile.TileFrameX, tile.TileFrameY);
        return default;
    }

    internal void Observe(Player player)
    {
        int cx = (int)(player.Center.X / 16), feet = (int)(player.Bottom.Y / 16);
        int ahead = Math.Clamp((int)(player.velocity.X * .75f), -10, 10);
        scan.Clear();
        for (int x = Math.Max(1, cx - 8 + Math.Min(ahead, 0)); x <= Math.Min(Main.maxTilesX - 2, cx + 8 + Math.Max(ahead, 0)); x++)
        for (int y = Math.Max(1, feet - 12); y <= Math.Min(Main.maxTilesY - 2, feet + 6); y++)
        {
            var trap = At(x, y);
            if (trap.Type != 0 && !accepted.Contains(trap)) scan.Add(trap);
        }
        if (!Nearby.SequenceEqual(scan)) Nearby = scan.ToArray();
        if (Known.Length > 0 || Nearby.Length > 0)
        {
            if (Known.Any(t => At(t.X, t.Y) != t) || Nearby.Any(t => !Known.Contains(t)))
                Known = Known.Where(t => At(t.X, t.Y) == t).Concat(Nearby).Distinct().ToArray();
        }
    }

    internal static bool BodySafe(Trap[] traps, Vector2 previous, Vector2 next, int width, int height, bool requireClear = false)
    {
        foreach (var trap in traps)
        {
            float left = trap.X * 16, top = trap.Y * 16, right = left + 16;
            if (trap.Type == TileID.PressurePlates) { left -= 3; right += 3; }
            if (trap.Type == TileID.PressurePlates) top += 12;
            float bottom = top + (trap.Type == TileID.PressurePlates ? 4.01f : 16f);
            if (trap.Type == TileID.RollingCactus) { left -= 3; right += 3; top -= 3; bottom += 3; }
            if (trap.Type is TileID.Boulder or TileID.BouncyBoulder or TileID.LifeCrystalBoulder)
                bottom += 7 * 16;
            if (trap.Type == TileID.Explosives) continue;
            if (Overlaps(next))
            {
                if (requireClear) return false;
                bool leaving = Overlaps(previous) && Depth(next) <= Depth(previous) + .01f;
                bool alreadyPressed = trap.Type == TileID.PressurePlates && previous.X + width > left + 3
                    && previous.X < right - 3 && previous.Y + height > top && previous.Y < bottom;
                if (!alreadyPressed && !leaving) return false;
            }
            bool Overlaps(Vector2 p) => p.X + width > left && p.X < right && p.Y + height > top && p.Y < bottom;
            float Depth(Vector2 p) => Math.Min(Math.Min(p.X + width - left, right - p.X), Math.Min(p.Y + height - top, bottom - p.Y));
        }
        return true;
    }

    internal static bool EdgeSafe(Trap[] traps, Vector2 start, Vector2 end, List<PhysicsSimulator.ControlInput> frames,
        List<(int, int)> edits, float endVx = 0)
    {
        if (traps == null || traps.Length == 0) return true;
        if (edits != null && edits.Any(edit => !EditSafe(traps, edit.Item1, edit.Item2))) return false;
        Vector2 previous = start;
        if (frames != null)
            foreach (var frame in frames)
            {
                var current = new Vector2(frame.Px, frame.Py);
                if (frame.Place && current == Vector2.Zero) current = previous;
                if (!BodySafe(traps, previous, current, PhysicsSimulator.PlayerW, PhysicsSimulator.PlayerH)) return false;
                previous = current;
            }
        var lastFrame = previous;
        for (int i = 1, steps = Math.Max(1, (int)MathF.Ceiling(Vector2.Distance(lastFrame, end) / 4)); i <= steps; i++)
        {
            var current = Vector2.Lerp(lastFrame, end, i / (float)steps);
            if (!BodySafe(traps, previous, current, PhysicsSimulator.PlayerW, PhysicsSimulator.PlayerH)) return false;
            previous = current;
        }
        return CoastSafe(traps, end, endVx, PhysicsSimulator.PlayerW, PhysicsSimulator.PlayerH);
    }

    internal static bool CoastSafe(Trap[] traps, Vector2 at, float vx, int width, int height)
    {
        // A replay can hand off with speed left over even though the planner has reached its landing cell.
        const float slowdown = .2f;
        float distance = vx + vx * Math.Abs(vx) / (2 * slowdown);
        Vector2 previous = at;
        for (int i = 1, steps = Math.Max(1, (int)MathF.Ceiling(Math.Abs(distance) / 4)); i <= steps; i++)
        {
            var next = at + new Vector2(distance * i / steps, 0);
            if (!BodySafe(traps, previous, next, width, height)) return false;
            previous = next;
        }
        return true;
    }

    internal static bool StepSafe(Trap[] traps, Vector2 start, StateSpacePlanner.ExecStep step)
    {
        var end = step.LandPx != 0 || step.LandPy != 0 ? new Vector2(step.LandPx, step.LandPy)
            : new Vector2(step.TargetCx * 16 + 8 - PhysicsSimulator.PlayerW / 2, (step.TargetCy + 1) * 16 - PhysicsSimulator.PlayerH);
        return EdgeSafe(traps, start, end, step.Frames, step.MineTiles, step.Frames is { Count: > 0 } ? step.Frames[^1].Vx : 0);
    }

    internal static bool ReleasesFallingBlock(int x, int y)
    {
        if (!WorldGen.InWorld(x, y, 1)) return false;
        var above = Main.tile[x, y - 1];
        return above.HasUnactuatedTile && TileID.Sets.Falling[above.TileType]
            && Main.tile[x, y].HasUnactuatedTile;
    }

    internal static bool EditSafe(Trap[] traps, int x, int y)
        => !traps.Any(t => t.Type != TileID.PressurePlates && Math.Abs(x - t.X) <= 1 && y >= t.Y - 1 && y <= t.Y + 1);

    internal bool TryDisarm(Player player, out Trap plate, out int slot, Trap? required = null)
    {
        plate = default; slot = -1;
        if (StateSpacePlanner.PreserveTerrain
            || !AgentTools.ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true)) return false;
        foreach (var trap in Nearby)
        {
            if (required.HasValue && required.Value != trap || !CanDisarm(trap)) continue;
            int budget = DigTable.Unmineable;
            for (int i = 0; i < 10; i++)
            {
                var item = player.inventory[i];
                if (item.pick <= 0 || item.IsAir || !Reach.CanMine(player, trap.X, trap.Y, item)) continue;
                int frames = DigTable.CostFrames(trap.X, trap.Y, player, item);
                if (frames < budget) { budget = frames; slot = i; }
            }
            if (slot < 0) continue;
            plate = trap;
            disarmAttempts.Add(new Point(trap.X, trap.Y));
            return true;
        }
        return false;
    }

    bool CanDisarm(Trap trap) => trap.Type == TileID.PressurePlates
        && !disarmAttempts.Contains(new Point(trap.X, trap.Y))
        && !AgentTools.Control.PressurePlateDisarmForbiddenAt(trap.X, trap.Y) && EditSafe(Nearby, trap.X, trap.Y);

    internal (Trap Plate, Func<Vector2, bool> CanReach)? PlanDisarmApproach(Player player)
    {
        if (StateSpacePlanner.PreserveTerrain
            || !AgentTools.ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true)) return null;
        foreach (var plate in Nearby.Where(CanDisarm).OrderBy(trap => Vector2.DistanceSquared(player.Center,
            new Vector2(trap.X * 16 + 8, trap.Y * 16 + 8))))
        {
            var pick = player.inventory.Take(10).Where(item => !item.IsAir && item.pick > 0
                && DigTable.CostFrames(plate.X, plate.Y, player, item) < DigTable.Unmineable).MaxBy(item => item.tileBoost);
            if (pick == null) continue;
            int width = player.width, height = player.height, boost = pick.tileBoost;
            var traps = Known;
            return (plate, position => Reach.CanMineFrom(position, width, height, plate.X, plate.Y, boost)
                && BodySafe(traps, position, position, width, height, requireClear: true));
        }
        return null;
    }

    internal bool TryRetreat(Player player, out StateSpacePlanner.SSResult result)
    {
        result = null;
        if (Nearby.Length == 0) return false;
        var closest = Nearby.MinBy(t => Vector2.DistanceSquared(player.Bottom, new Vector2(t.X * 16 + 8, t.Y * 16 + 8)));
        int away = player.Center.X > closest.X * 16 + 8 ? 1 : -1;
        float origin = player.position.X;
        return PlanWalk(player, origin + away * 80, retreatAttempts, out result)
            || PlanWalk(player, origin + away * 48, retreatAttempts, out result)
            || PlanWalk(player, origin + away * 24, retreatAttempts, out result);
    }

    internal bool TryApproachPlate(Player player, out StateSpacePlanner.SSResult result)
    {
        result = null;
        if (StateSpacePlanner.PreserveTerrain || !AgentTools.ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true)
            || !player.inventory.Take(10).Any(item => item.pick > 0)) return false;
        foreach (var trap in Nearby)
        {
            if (!CanDisarm(trap) || Math.Abs(player.Bottom.Y - (trap.Y + 1) * 16) > 16) continue;
            float stopAt = player.Center.X < trap.X * 16 + 8 ? trap.X * 16 - player.width - 24 : (trap.X + 1) * 16 + 24;
            if (Math.Abs(player.position.X - stopAt) >= 12 && PlanWalk(player, stopAt, approachAttempts, out result)) return true;
        }
        return false;
    }

    bool PlanWalk(Player player, float stopAt, HashSet<Point> attempts, out StateSpacePlanner.SSResult result)
    {
        return TryPlanShortWalk(player, stopAt, Known, out result) && attempts.Add(new Point(result.GoalWx, result.GoalWy));
    }

    internal static bool TryPlanShortWalk(Player player, float stopAt, Trap[] traps, out StateSpacePlanner.SSResult result)
    {
        result = null;
        if (player.wet || player.velocity.Y != 0 || player.gravDir != 1 || player.mount.Active
            || player.grapCount > 0 || player.dashDelay < 0) return false;
        Vector2 start = player.position;
        int direction = Math.Sign(stopAt - start.X);
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        var state = new PhysicsSimulator.State { Px = start.X, Py = start.Y, Vx = player.velocity.X, Grounded = true };
        var frames = new List<PhysicsSimulator.ControlInput>();
        bool braking = false;
        for (int i = 0; i < 64; i++)
        {
            float momentum = Math.Max(0, state.Vx * direction);
            braking |= (stopAt - state.Px) * direction <= momentum * momentum / (2 * physics.RunSlowdown) + momentum + 1;
            if (braking && Math.Abs(state.Vx) < .01f) break;
            var input = new PhysicsSimulator.ControlInput { Left = !braking && direction < 0, Right = !braking && direction > 0 };
            var next = PhysicsSimulator.Step(state, input, physics);
            var from = new Vector2(state.Px, state.Py);
            var to = new Vector2(next.Px, next.Py);
            if (!BodySafe(traps, from, to, player.width, player.height)
                || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation, to.X / 16, to.Y / 16, player.width / 16f, player.height / 16f)
                || Math.Abs(to.Y - start.Y) > 4 || !VanillaContactRegion.Supported(to, player.width, player.height)) return false;
            input.Px = next.Px; input.Py = next.Py; input.Vx = next.Vx; input.Vy = next.Vy;
            frames.Add(input); state = next;
        }
        if ((state.Px - start.X) * direction < 12 || Math.Abs(state.Vx) > .2f) return false;
        var (x, y) = StateSpacePlanner.StandCell(state.Px, state.Py);
        result = new StateSpacePlanner.SSResult { Found = true, StartPx = start.X, StartPy = start.Y, GoalWx = x, GoalWy = y, RequireFrameReplay = true };
        result.Steps.Add(new StateSpacePlanner.ExecStep { Frames = frames, TargetCx = x, TargetCy = y, LandPx = state.Px, LandPy = state.Py });
        return true;
    }

    internal bool StillPresent(Trap trap) => At(trap.X, trap.Y) == trap;

    internal JsonObject Blocked(string reason) => new()
    {
        ["error"] = "navigation_near_trap", ["outcome"] = "unsafe", ["reason"] = reason,
        ["trap_tiles"] = new JsonArray((Nearby.Length > 0 ? Nearby : Known).Select(t => (JsonNode)t.Evidence()).ToArray())
    };
}
