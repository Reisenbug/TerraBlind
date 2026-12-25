using System;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind;

public static class PvpTerrain
{
    public static (Vector2 Point, float Frames)? Landing(Player target, float? acceleration)
    {
        if (acceleration == null || target.velocity.Y <= 0) return null;
        Vector2 point = target.Center, velocity = target.velocity;
        for (int frame = 1; frame <= 30; frame++)
        {
            Vector2 previous = point;
            velocity.Y += acceleration.Value;
            point += velocity;
            int steps = Math.Max(1, (int)Math.Ceiling(Vector2.Distance(previous, point) / 4));
            for (int step = 1; step <= steps; step++)
            {
                Vector2 sample = Vector2.Lerp(previous, point, step / (float)steps);
                int x = (int)(sample.X / 16), y = (int)((sample.Y + target.height / 2f) / 16);
                if (Support(x, y) && previous.Y + target.height / 2f <= y * 16)
                {
                    var landing = new Vector2(sample.X, y * 16 - target.height / 2f);
                    if (!Collision.SolidCollision(landing - new Vector2(target.width / 2f, target.height / 2f), target.width, target.height))
                        return (landing, frame);
                }
                if (Collision.SolidCollision(sample - new Vector2(target.width / 2f, target.height / 2f), target.width, target.height)) return null;
            }
        }
        return null;
    }

    public static Vector2? PlatformExit(Player target)
    {
        if (Math.Abs(target.velocity.X) < .5f) return null;
        int x = (int)(target.Center.X / 16), y = (int)(target.Bottom.Y / 16), direction = Math.Sign(target.velocity.X);
        if (!Support(x, y) && !Support(x, ++y)) return null;
        for (int step = 1; step <= 12; step++)
            if (!Support(x + step * direction, y))
                return new Vector2((x + (step - 1) * direction) * 16 + 8, y * 16 - target.height / 2f);
        return null;
    }

    static bool InWorld(int x, int y) => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;
    static bool Support(int x, int y)
    {
        if (!InWorld(x, y)) return false;
        var tile = Main.tile[x, y];
        return tile.HasTile && !tile.IsActuated && (Main.tileSolid[tile.TileType] || Main.tileSolidTop[tile.TileType]);
    }

    public static JsonObject Trace(Vector2 from, Vector2 to)
    {
        if (Collision.CanHitLine(from, 4, 4, to, 4, 4))
            return new JsonObject { ["clear"] = true, ["collision_model"] = "engine_line_probe" };
        var result = new JsonObject { ["clear"] = false, ["collision_model"] = "engine_line_probe" };
        if (Collision.TupleHitLine((int)((from.X + 2) / 16), (int)((from.Y + 2) / 16),
            (int)((to.X + 2) / 16), (int)((to.Y + 2) / 16), 0, 0, new(), out var hit)
            && InWorld(hit.Item1, hit.Item2))
        {
            var tile = Main.tile[hit.Item1, hit.Item2];
            if (tile.HasTile && !tile.IsActuated && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType])
            {
                result["blocker"] = new JsonObject { ["x"] = hit.Item1, ["y"] = hit.Item2,
                    ["type"] = (int)tile.TileType, ["slope"] = (int)tile.Slope, ["half_block"] = tile.IsHalfBlock,
                    ["location_precision"] = "engine_tuple_hit_line" };
                return result;
            }
        }
        result["blocker_unknown"] = "engine_tile_probe_did_not_identify_a_solid_blocker";
        return result;
    }

    internal static bool ProjectileClear(Vector2 from, Vector2 to, int width, int height)
    {
        if (!WorldGen.InWorld((int)(to.X / 16), (int)(to.Y / 16), 1)) return false;
        Vector2 half = new(width * .5f, height * .5f);
        Vector2 motion = to - from;
        return ClipMotion(from - half, motion, width, height, fallThrough: true) == motion;
    }

    internal static bool DirectShotClear(Vector2 from, Vector2 to)
    {
        int steps = Math.Max(1, (int)Math.Ceiling(Vector2.Distance(from, to) / 8));
        for (int step = 1; step <= steps; step++)
        {
            Vector2 next = Vector2.Lerp(from, to, 1f / (steps - step + 1));
            if (!ProjectileClear(from, next, 4, 4)) return false;
            from = next;
        }
        return true;
    }

    internal readonly record struct Screen(int X, int Y, bool SlopedPlatform);

    internal readonly record struct FiringSlit(int X, int Y, int Direction)
    {
        public bool Intact()
        {
            if (!InWorld(X, Y) || !InWorld(X - Direction, Y)) return false;
            var wall = Main.tile[X, Y];
            var slope = Main.tile[X - Direction, Y];
            return wall.HasUnactuatedTile && Main.tileSolid[wall.TileType] && !Main.tileSolidTop[wall.TileType]
                && !wall.IsHalfBlock && (int)wall.Slope == 0 && slope.HasUnactuatedTile
                && Main.tileSolidTop[slope.TileType] && (int)slope.Slope != 0;
        }
    }

    internal static FiringSlit? CrossedSlit(Vector2 from, Vector2 to)
    {
        float dx = to.X - from.X;
        if (Math.Abs(dx) < .01f || Math.Abs(dx) > 16 * 8) return null;
        int direction = Math.Sign(dx);
        for (int x = (int)(from.X / 16); x != (int)(to.X / 16) + direction; x += direction)
        {
            float t = (x * 16 + 8 - from.X) / dx;
            if (t < 0 || t > 1) continue;
            var slit = new FiringSlit(x, (int)((from.Y + t * (to.Y - from.Y)) / 16), direction);
            if (slit.Intact()) return slit;
        }
        return null;
    }

    internal static Vector2? NearestFiringAngle(Player self, Player target)
    {
        Vector2? best = null;
        float nearest = float.PositiveInfinity;
        var half = new Vector2(self.width * .5f, self.height * .5f);
        for (int dx = -1; dx <= 1; dx++)
        for (int dy = -1; dy <= 1; dy++)
        {
            if (dx == 0 && dy == 0) continue;
            var point = target.Center + new Vector2(dx, dy) * (8 * 16);
            float distance = Vector2.Distance(self.Center, point);
            if (distance >= nearest || !WorldGen.InWorld((int)(point.X / 16), (int)(point.Y / 16), 2)
                || Collision.SolidCollision(point - half, self.width, self.height)
                || !DirectShotClear(point, target.Center)) continue;
            best = point;
            nearest = distance;
        }
        return best;
    }

    internal static Vector2 ApproachPoint(Player self, Vector2 angle)
    {
        float left = Math.Min(self.Center.X, angle.X) - self.width * .5f;
        int width = (int)Math.Ceiling(Math.Abs(angle.X - self.Center.X)) + self.width;
        if (width > 96 * 16) return angle;
        for (int row = 0; row <= 12; row++)
        for (int direction = -1; direction <= 1; direction += 2)
        {
            float y = angle.Y + row * direction * 16;
            if (!Collision.SolidCollision(new Vector2(left, y - self.height * .5f), width, self.height))
                return new Vector2(angle.X, y);
        }
        return angle;
    }

    internal static Screen? TargetScreen(Player self, Player target)
        => Math.Abs(self.Center.X - target.Center.X) < target.width ? null
            : FirstBarrier(target, self, 6 * 16, target.Bottom.Y);

    internal static Screen? BreachFace(Player self, Player target)
        => FirstBarrier(self, target, float.PositiveInfinity, Math.Max(self.Bottom.Y, target.Bottom.Y));

    static Screen? FirstBarrier(Player from, Player to, float limit, float bottom)
    {
        Vector2 delta = to.Center - from.Center;
        float distance = delta.Length();
        bool slope = false;
        for (float step = 0; step < Math.Min(distance, limit); step += 4)
        {
            var point = from.Center + delta * (step / distance);
            int x = (int)(point.X / 16), y = (int)(point.Y / 16);
            if (!InWorld(x, y)) return null;
            var tile = Main.tile[x, y];
            if (!tile.HasUnactuatedTile) continue;
            if (Main.tileSolidTop[tile.TileType]) slope |= (int)tile.Slope != 0;
            else if (Main.tileSolid[tile.TileType] && y * 16 < bottom)
                return new Screen(x, y, slope);
        }
        return null;
    }

    static Vector2 ClipMotion(Vector2 position, Vector2 motion, int width, int height, bool fallThrough)
    {
        bool up = Collision.up, down = Collision.down;
        try { return Collision.TileCollision(position, motion, width, height, fallThrough, fallThrough); }
        finally { Collision.up = up; Collision.down = down; }
    }

    internal static Vector2? WalkProbe(Player self, int direction)
    {
        if (direction == 0 || Math.Abs(self.velocity.Y) > .1f || self.gravDir != 1f || self.wet) return null;
        Vector2 position = self.Center - new Vector2(self.width * .5f, self.height * .5f);
        if (ClipMotion(position, new(0, 2), self.width, self.height, false).Y >= 2) return null;
        Vector2 stride = new(direction * 4, 0);
        for (int step = 0; step < 12; step++)
        {
            if (ClipMotion(position, stride, self.width, self.height, false) != stride) return null;
            position += stride;
            if (ClipMotion(position, new(0, 2), self.width, self.height, false).Y >= 2
                || !VanillaContactRegion.SafeBody(position, self.width, self.height)) return null;
        }
        return self.Center + new Vector2(direction * 48, 0);
    }

    internal static (int X, int Y, int Frames)? IncomingLine(Player self, Player target)
    {
        (int X, int Y, int Frames)? nearest = null;
        foreach (var shot in Main.projectile)
        {
            if (!shot.active || shot.owner != target.whoAmI || !shot.tileCollide || shot.damage <= 0
                || shot.aiStyle is not (0 or 1) || Math.Abs(shot.velocity.X) < .01f) continue;
            var velocity = shot.velocity * (1 + shot.extraUpdates);
            float t = (self.Center.X - shot.Center.X) / velocity.X;
            if (t <= 0 || t > 60 || t * (1 + shot.extraUpdates) > shot.timeLeft
                || Math.Abs(shot.Center.Y + t * velocity.Y - self.Center.Y) >= (self.height + shot.height) * .5f) continue;
            int x = (int)(self.Center.X / 16) - 2 * Math.Sign(velocity.X);
            float crossing = (x * 16 + 8 - shot.Center.X) / velocity.X;
            if (crossing <= 0 || nearest.HasValue && crossing >= nearest.Value.Frames) continue;
            var point = shot.Center + velocity * crossing;
            if (DirectShotClear(shot.Center, shot.Center + velocity * t))
                nearest = (x, (int)(point.Y / 16), (int)Math.Ceiling(crossing));
        }
        return nearest;
    }

    internal static bool OpenCell(Player self, Player target, int x, int y)
    {
        if (!InWorld(x - 1, y - 1) || !InWorld(x + 1, y + 1) || Main.tile[x, y].HasTile
            || Main.tile[x, y].LiquidAmount != 0) return false;
        var cell = new Rectangle(x * 16, y * 16, 16, 16);
        return !cell.Intersects(self.Hitbox) && !cell.Intersects(target.Hitbox);
    }

    internal static bool CanExtend(Player self, Player target, int x, int y) =>
        OpenCell(self, target, x, y) && (Support(x - 1, y) || Support(x + 1, y)
            || Support(x, y - 1) || Support(x, y + 1));

    internal static bool CanCoverCell(Player self, Player target, int x, int y, bool foundation = false, int baseTile = -1)
    {
        if (!OpenCell(self, target, x, y)) return false;
        var origin = self.Center;
        if (baseTile >= 0)
        {
            if (!Support(x, y + 1) || Main.tile[x, y + 1].TileType != baseTile) return false;
            float grounded = (y + 2) * 16 - self.height * .5f;
            if (Math.Abs(origin.Y - grounded) > 16 || !ValidStance(self, origin.X, grounded)) return false;
            origin.Y = grounded;
        }
        else if (foundation)
        {
            if (!Support(x, y + 1) || !OpenCell(self, target, x, y - 1)) return false;
            y--;
        }
        else if (!Support(x - 1, y) && !Support(x + 1, y) && !Support(x, y - 1) && !Support(x, y + 1)) return false;
        var cell = new Rectangle(x * 16, y * 16, 16, 16);
        var delta = target.Center - origin;
        float length = delta.Length();
        for (float distance = 4; distance < Math.Min(length, 80); distance += 4)
        {
            var point = origin + delta * (distance / length);
            if (point.X >= cell.Left && point.X < cell.Right && point.Y >= cell.Top && point.Y < cell.Bottom) return true;
        }
        return false;
    }

    internal static (int X, int Y)? FindCoverCell(Player self, Player target, Func<int, int, bool> allowed,
        bool foundation = false, bool incomingThroughScreen = false)
    {
        if (!incomingThroughScreen && !DirectShotClear(self.Center, target.Center)
            || !WalkProbe(self, Math.Sign(self.Center.X - target.Center.X)).HasValue) return null;
        Vector2 delta = target.Center - self.Center;
        float length = delta.Length();
        for (float distance = 24; distance < Math.Min(length, 80); distance += 8)
        {
            Vector2 point = self.Center + delta * (distance / length);
            int x = (int)(point.X / 16), y = (int)(point.Y / 16) + (foundation ? 1 : 0);
            if (CanCoverCell(self, target, x, y, foundation) && allowed(x, y)
                && (!foundation || allowed(x, y - 1))) return (x, y);
        }
        return null;
    }

    public static bool ValidStance(Player self, float x, float y)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y) || Vector2.Distance(self.Center, new Vector2(x, y)) > 512) return false;
        int cellX = (int)(x / 16), supportY = (int)((y + self.height / 2f) / 16);
        return Support(cellX, supportY) && !Collision.SolidCollision(
            new Vector2(x - self.width / 2f, y - self.height / 2f), self.width, self.height);
    }

    public static JsonObject Observe(Player self, Player target, bool detailed = false)
        => Observe(self, target.Center, detailed);

    internal static JsonObject ProbeStance(Player self, Vector2 target, int x, int y)
    {
        Vector2 center = new(x * 16 + 8, y * 16 - self.height / 2f);
        if (!InWorld(x, y) || Vector2.Distance(self.Center, center) > 960)
            return new JsonObject { ["support_x"] = x, ["support_y"] = y, ["error"] = "stance_out_of_observation_range" };
        var topLeft = center - new Vector2(self.width / 2f, self.height / 2f);
        bool fits = topLeft.X >= 0 && topLeft.Y >= 0 && topLeft.X + self.width <= Main.maxTilesX * 16
            && topLeft.Y + self.height <= Main.maxTilesY * 16 && !Collision.SolidCollision(topLeft, self.width, self.height);
        var tile = Main.tile[x, y];
        return new JsonObject { ["x"] = center.X, ["y"] = center.Y, ["support_x"] = x, ["support_y"] = y,
            ["supported"] = Support(x, y), ["body_fits"] = fits,
            ["support_slope"] = (int)tile.Slope, ["support_half_block"] = tile.IsHalfBlock,
            ["shot_line"] = fits ? Trace(center, target) : null, ["reachability"] = "unknown_not_a_computed_path" };
    }

    internal static JsonObject Observe(Player self, Vector2 targetCenter, bool detailed = false)
    {
        var probes = new JsonArray();
        foreach (int dx in new[] { -12, -6, 0, 6, 12 })
        foreach (int dy in new[] { -8, -4, 0, 4, 8 })
        {
            Vector2 start = self.Center + new Vector2(dx * 16, dy * 16);
            int x = (int)(start.X / 16), firstY = (int)((start.Y + self.height / 2f) / 16);
            for (int y = firstY; y <= firstY + 8; y++)
            {
                if (!Support(x, y)) continue;
                Vector2 center = new(start.X, y * 16 - self.height / 2f);
                Vector2 topLeft = center - new Vector2(self.width / 2f, self.height / 2f);
                if (!Collision.SolidCollision(topLeft, self.width, self.height))
                    probes.Add(new JsonObject { ["x"] = center.X, ["y"] = center.Y, ["support_x"] = x, ["support_y"] = y,
                        ["body_fits"] = true, ["shot_line"] = Trace(center, targetCenter),
                        ["reachability"] = "unknown_not_a_computed_path" });
                break;
            }
        }
        var result = new JsonObject { ["captured_tick"] = Main.GameUpdateCount,
            ["direct_line"] = Trace(self.Center, targetCenter), ["stance_probes"] = probes,
            ["warning"] = "A clear line is not a valid curved projectile trajectory or proof of reachability." };
        if (detailed)
            result["tile_windows"] = new JsonArray(Window(self.Center, 32, 20), Window(targetCenter, 16, 12));
        return result;
    }

    static JsonObject Window(Vector2 center, int radiusX, int radiusY)
    {
        int originX = (int)(center.X / 16) - radiusX, originY = (int)(center.Y / 16) - radiusY;
        var rows = new JsonArray();
        for (int dy = 0; dy <= radiusY * 2; dy++)
        {
            var row = new JsonArray();
            string last = null;
            JsonArray run = null;
            for (int dx = 0; dx <= radiusX * 2; dx++)
            {
                int x = originX + dx, y = originY + dy;
                int flags = 16, type = 0, shape = 0, liquidType = 0, liquid = 0;
                if (InWorld(x, y))
                {
                    var tile = Main.tile[x, y]; type = tile.TileType;
                    flags = (tile.HasTile ? 1 : 0) | (Main.tileSolid[type] ? 2 : 0)
                        | (Main.tileSolidTop[type] ? 4 : 0) | (tile.IsActuated ? 8 : 0);
                    shape = tile.IsHalfBlock ? 1 : tile.Slope == 0 ? 0 : (int)tile.Slope + 1;
                    liquidType = tile.LiquidType; liquid = tile.LiquidAmount;
                }
                string signature = $"{flags},{type},{shape},{liquidType},{liquid}";
                if (signature == last) run[0] = run[0].GetValue<int>() + 1;
                else { run = new JsonArray(1, flags, type, shape, liquidType, liquid); row.Add(run); last = signature; }
            }
            rows.Add(row);
        }
        return new JsonObject { ["origin_x"] = originX, ["origin_y"] = originY,
            ["width"] = radiusX * 2 + 1, ["height"] = radiusY * 2 + 1, ["rows"] = rows,
            ["encoding"] = "runs:[length,flags,type,shape,liquid_type,liquid_amount]; flags:1=tile,2=solid,4=platform,8=actuated,16=unknown; shape:0=full,1=half,2..5=slope" };
    }
}
