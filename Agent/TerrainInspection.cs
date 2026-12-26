using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

public static class TerrainInspection
{
    internal static IEnumerable<Rectangle> CoverOccupants()
    {
        foreach (var player in Main.player)
            if (player is { active: true, dead: false }) yield return player.Hitbox;
        foreach (var npc in Main.npc)
            if (npc is { active: true, life: > 0 }) yield return npc.Hitbox;
    }

    internal static bool CoverCellOccupied(IEnumerable<Rectangle> occupants, int x, int y)
    {
        var cell = new Rectangle(x * 16, y * 16, 16, 16);
        return occupants.Any(actor => actor.Intersects(cell));
    }

    internal static JsonArray CoverDecisionOptions(JsonArray candidates, JsonObject scene)
    {
        const int horizon = 60;
        if (candidates.Count == 0) return candidates;
        var player = scene["player"];
        var size = player["size_pixels"];
        var start = new Vector2(Number(player["pos"], "x"), Number(player["pos"], "y")) / 16;
        var end = start + new Vector2(size["width"].GetValue<int>(), size["height"].GetValue<int>()) / 16;
        var center = (start + end) / 2;
        var playerVelocity = player["velocity"] is JsonNode v
            ? new Vector2(Number(v, "x"), Number(v, "y")) / 16 : Vector2.Zero;
        int firstUseTicks = 1 + Math.Max(0, Main.LocalPlayer.itemTime);
        var ranged = scene["targets"].AsArray()
            .Where(n => n["ranged_attack"] != null || n["observed_behavior"]?["confirmed_hit_projectile_type"] != null)
            .Select(n => (Id: n["who"].GetValue<int>(), Point: PointOf(n)))
            .Where(enemy => ClearLine(enemy.Point, center)).ToArray();
        var shots = scene["projectiles"].AsArray().Where(p => p["tile_collision"]?.GetValue<bool>() == true)
            .Select(p =>
            {
                var origin = PointOf(p);
                var velocity = new Vector2(Number(p, "vx_pixels_per_tick"), Number(p, "vy_pixels_per_tick")) / 16;
                var half = new Vector2(Number(p, "width_tiles"), Number(p, "height_tiles")) / 2;
                var hit = RayEntry(origin, velocity - playerVelocity, start - half, end + half, horizon);
                return (Source: p, Origin: origin, Velocity: velocity, Half: half, Hit: hit);
            }).Where(p => float.IsFinite(p.Hit) && ClearLine(p.Origin, p.Origin + p.Velocity * p.Hit)).ToArray();
        var distinct = candidates.AsArray().OfType<JsonObject>().GroupBy(Geometry)
            .Select(group => group.MinBy(c => c["estimated_use_ticks"].GetValue<int>()));
        var ranked = distinct.Select(cover =>
        {
            var action = cover["action"];
            var cells = action == null
                ? cover["cells"].AsArray().Select(p => new Vector2(p[0].GetValue<int>(), p[1].GetValue<int>())).ToArray()
                : Enumerable.Range(0, cover["cost"].GetValue<int>()).Select(i =>
                    new Vector2(action["x"].GetValue<int>(), action["y"].GetValue<int>() + i * action["step_y"].GetValue<int>())).ToArray();
            var lines = new JsonArray(ranged.Where(enemy => cells.Any(cell =>
                float.IsFinite(RayEntry(enemy.Point, center - enemy.Point, cell, cell + Vector2.One, 1))))
                .Select(enemy => (JsonNode)JsonValue.Create(enemy.Id)).ToArray());
            var intercepted = new JsonArray();
            int useTicks = cover["estimated_use_ticks"].GetValue<int>() / cells.Length;
            foreach (var shot in shots)
            {
                float wall = float.PositiveInfinity;
                int readyTicks = 0;
                for (int i = 0; i < cells.Length; i++)
                {
                    var cell = cells[i];
                    float contact = RayEntry(shot.Origin, shot.Velocity,
                        cell - shot.Half, cell + Vector2.One + shot.Half, shot.Hit);
                    int ready = firstUseTicks + i * useTicks;
                    if (ready >= contact || contact >= wall) continue;
                    wall = contact;
                    readyTicks = ready;
                }
                if (!float.IsFinite(wall)) continue;
                intercepted.Add(new JsonObject { ["type"] = shot.Source["type"].DeepClone(),
                    ["wall_contact_ticks"] = (int)wall, ["player_contact_ticks"] = (int)shot.Hit,
                    ["estimated_cell_ready_ticks"] = readyTicks,
                    ["damage"] = shot.Source["estimated_player_damage"].DeepClone() });
            }
            cover["cover_geometry"] = new JsonObject { ["ranged_lines"] = lines, ["incoming_shots"] = intercepted };
            return (Option: cover, Shots: intercepted.Count, Lines: lines.Count);
        }).OrderByDescending(c => c.Shots).ThenByDescending(c => c.Lines)
            .ThenByDescending(c => c.Option["kind"] != null)
            .ThenBy(c => c.Option["estimated_use_ticks"].GetValue<int>())
            .Take(63).Select(c => (JsonNode)c.Option).ToArray();
        candidates.Clear();
        return new JsonArray(ranked);

        static Vector2 PointOf(JsonNode point) => new(Number(point, "x"), Number(point, "y"));
        static float Number(JsonNode point, string key) => point[key].GetValue<float>();
        static bool ClearLine(Vector2 from, Vector2 to) => Collision.CanHitLine(from * 16, 1, 1, to * 16, 1, 1);
        static string Geometry(JsonObject cover) => cover["action"] is JsonNode a
            ? $"{a["x"]}:{a["y"]}:{a["n"]}:{a["step_y"]}"
            : $"{cover["kind"]}:{cover["target"]}:{cover["cells"].ToJsonString()}";
    }

    internal static float RayEntry(Vector2 start, Vector2 velocity, Vector2 low, Vector2 high, float until)
    {
        float enter = 0;
        return Clip(start.X, velocity.X, low.X, high.X, ref enter, ref until)
            && Clip(start.Y, velocity.Y, low.Y, high.Y, ref enter, ref until) ? enter : float.PositiveInfinity;

        static bool Clip(float origin, float velocity, float low, float high, ref float enter, ref float exit)
        {
            if (velocity == 0) return origin >= low && origin <= high;
            float a = (low - origin) / velocity, b = (high - origin) / velocity;
            enter = Math.Max(enter, Math.Min(a, b));
            exit = Math.Min(exit, Math.Max(a, b));
            return enter <= exit;
        }
    }

    internal static int FirstContactFrame(Vector2 playerCenter, Vector2 combinedHalfSize,
        Vector2 enemyCenter, Vector2 enemyVelocity, IEnumerable<Vector2> playerPath, int immuneFrames)
    {
        int frame = 0;
        var relative = playerCenter - enemyCenter;
        foreach (var position in playerPath)
        {
            var next = position - (enemyCenter + enemyVelocity * ++frame);
            if (frame > immuneFrames)
            {
                float entry = RayEntry(relative, next - relative, -combinedHalfSize, combinedHalfSize, 1);
                if (float.IsFinite(entry)) return frame;
            }
            relative = next;
        }
        return 0;
    }

    internal static JsonObject MovementExposure(JsonObject scene, JsonObject movement)
    {
        var player = scene["player"];
        var end = movement["end"];
        int frames = movement["observed_comparison_frames"].GetValue<int>();
        int width = player["size_pixels"]["width"].GetValue<int>(), height = player["size_pixels"]["height"].GetValue<int>();
        var start = new Vector2(player["pos"]["x"].GetValue<float>(), player["pos"]["y"].GetValue<float>());
        var finish = end == null ? start : new Vector2(end["x"].GetValue<float>(), end["y"].GetValue<float>());
        var center = new Vector2(width / 2f, height / 2f);
        var targets = new JsonArray();
        foreach (var enemy in scene["targets"].AsArray().Where(n => n["contact_damage"].GetValue<int>() > 0))
        {
            var position = new Vector2(enemy["x"].GetValue<float>() * 16, enemy["y"].GetValue<float>() * 16);
            var predicted = position + new Vector2(enemy["vx_pixels_per_tick"].GetValue<float>(), enemy["vy_pixels_per_tick"].GetValue<float>()) * frames;
            int ew = Math.Max(1, (int)(enemy["width_tiles"].GetValue<float>() * 16)),
                eh = Math.Max(1, (int)(enemy["height_tiles"].GetValue<float>() * 16));
            var halfEnemy = new Vector2(ew / 2f, eh / 2f);
            targets.Add(new JsonObject { ["who"] = enemy["who"].DeepClone(),
                ["start_distance_tiles"] = Vector2.Distance(start + center, position) / 16,
                ["end_distance_tiles"] = Vector2.Distance(finish + center, predicted) / 16,
                ["start_terrain_line_clear"] = Collision.CanHitLine(position - halfEnemy, ew, eh, start, width, height),
                ["end_terrain_line_clear"] = Collision.CanHitLine(predicted - halfEnemy, ew, eh, finish, width, height) });
        }
        return new JsonObject { ["frames"] = frames, ["targets"] = targets,
            ["assumption"] = "Current world terrain; enemy motion uses constant velocity. Distances use actor centers. A blocked terrain line is geometric occlusion; attack penetration and enemy navigation remain unknown." };
    }

    internal static int ContactDamage(Player player, int x, int y)
    {
        var tile = Main.tile[x, y];
        int damage = tile.HasUnactuatedTile ? TileID.Sets.TouchDamageImmediate[tile.TileType] : 0;
        return damage > 0 && Collision.CanTileHurt(tile.TileType, x, y, player) ? damage : 0;
    }

    internal static bool BurnsOnContact(Player player, int x, int y)
    {
        var tile = Main.tile[x, y];
        return tile.HasUnactuatedTile && TileID.Sets.TouchDamageHot[tile.TileType]
            && Collision.CanTileHurt(tile.TileType, x, y, player);
    }

    internal static bool UndergroundDesertWall(int x, int y) => WorldGen.InWorld(x, y, 1)
        && Main.tile[x, y].WallType is WallID.Sandstone or WallID.HardenedSand
            or WallID.CorruptSandstone or WallID.CorruptHardenedSand
            or WallID.CrimsonSandstone or WallID.CrimsonHardenedSand
            or WallID.HallowSandstone or WallID.HallowHardenedSand;

    internal static JsonObject DestinationSandRisk(int x, int y, bool following = false)
    {
        if (!WorldGen.InWorld(x, y, 1)) return null;
        bool desert = y >= Main.worldSurface && UndergroundDesertWall(x, y);
        int falling = 0, tallest = 0;
        bool overhead = false;
        for (int col = Math.Max(1, x - 4); col <= Math.Min(Main.maxTilesX - 2, x + 4); col++)
        {
            int column = 0;
            for (int row = Math.Max(1, y - 6); row <= Math.Min(Main.maxTilesY - 2, y + 2); row++)
            {
                var tile = Main.tile[col, row];
                if (tile.HasUnactuatedTile && TileID.Sets.Falling[tile.TileType])
                {
                    if (col == x && row <= y || Math.Abs(col - x) == 1 && row <= y - 2) overhead = true;
                    falling++;
                    tallest = Math.Max(tallest, ++column);
                }
                else column = 0;
            }
        }
        bool dense = falling >= 12 && tallest >= 3;
        if (following && !desert && !overhead && y < Main.worldSurface) return null;
        return desert || dense ? new JsonObject { ["underground_desert"] = desert,
            ["nearby_falling_tiles"] = falling, ["tallest_falling_column"] = tallest,
            ["dense_falling_terrain"] = dense } : null;
    }

    public static JsonObject Opportunity(int x, int y, JsonObject destination)
    {
        var clock = Stopwatch.StartNew();
        if (x < 1 || y < 1 || x >= Main.maxTilesX - 1 || y >= Main.maxTilesY - 1)
            throw new ArgumentException("目标须在世界边界内，坐标单位为格。");
        var player = Main.LocalPlayer;
        double sx = player.Center.X / 16, sy = player.Center.Y / 16;
        double tx = x + 0.5, ty = y + 0.5;
        double Distance(double ax, double ay, double bx, double by) => Math.Sqrt((ax - bx) * (ax - bx) + (ay - by) * (ay - by));
        double approach = Distance(sx, sy, tx, ty);
        if (approach > 60) return new JsonObject
        {
            ["ok"] = false,
            ["error"] = "target_out_of_observation_range",
            ["tick"] = (long)Main.GameUpdateCount, ["elapsed_ms"] = clock.Elapsed.TotalMilliseconds,
            ["target"] = new JsonObject { ["x"] = x, ["y"] = y },
            ["approach_direct_distance"] = approach, ["observation_radius_tiles"] = 60,
            ["sampled_cells"] = 0, ["hazards"] = null, ["liquids"] = null, ["reachable"] = null,
            ["detail"] = "未检查目标或沿途方块，危险与可达性未知；由Agent决定接近后重查、选择其他目标或跳过。"
        };
        var solids = new JsonArray(); var hazards = new JsonArray(); var liquids = new JsonArray();
        var sampled = new HashSet<(int, int)>();
        var approachCells = new HashSet<(int, int)>();
        double halfWidth = player.width / 32.0, halfHeight = player.height / 32.0;
        bool needsAir = !player.gills && !player.accMerman;
        bool submergedCorridor = false;
        int steps = Math.Max(1, (int)Math.Ceiling(approach * 2));
        for (int step = 0; step <= steps; step++)
        {
            double cx = sx + (tx - sx) * step / steps, cy = sy + (ty - sy) * step / steps;
            if (needsAir && !submergedCorridor)
            {
                var sample = new Vector2((float)((cx - halfWidth) * 16), (float)((cy - halfHeight) * 16));
                submergedCorridor = Collision.DrownCollision(sample, player.width, player.height, player.gravDir);
            }
            for (int ix = (int)Math.Floor(cx - halfWidth); ix <= (int)Math.Floor(cx + halfWidth - 0.001); ix++)
                for (int iy = (int)Math.Floor(cy - halfHeight); iy <= (int)Math.Floor(cy + halfHeight - 0.001); iy++)
                    if (ix >= 1 && iy >= 1 && ix < Main.maxTilesX - 1 && iy < Main.maxTilesY - 1)
                        approachCells.Add((ix, iy));
        }
        sampled.UnionWith(approachCells);
        for (int ix = Math.Max(1, x - 4); ix <= Math.Min(Main.maxTilesX - 2, x + 4); ix++)
            for (int iy = Math.Max(1, y - 4); iy <= Math.Min(Main.maxTilesY - 2, y + 4); iy++) sampled.Add((ix, iy));
        foreach (var (ix, iy) in sampled)
        {
            var tile = Main.tile[ix, iy];
            bool active = tile.HasUnactuatedTile;
            JsonObject Fact(string kind) => new() { ["x"] = ix, ["y"] = iy, ["kind"] = kind,
                ["tile_type"] = active ? (int)tile.TileType : null, ["on_direct_corridor"] = approachCells.Contains((ix, iy)) };
            if (active && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType] && approachCells.Contains((ix, iy)))
                solids.Add(Fact("solid"));
            if (active && TileID.Sets.Falling[tile.TileType]) hazards.Add(Fact("falling_block"));
            if (active && TileID.Sets.CrackedBricks[tile.TileType]) hazards.Add(Fact("breaks_on_contact"));
            if (ContactDamage(player, ix, iy) > 0) hazards.Add(Fact("contact_damage"));
            if (BurnsOnContact(player, ix, iy)) hazards.Add(Fact("burning_contact"));
            if (tile.LiquidAmount > 0)
            {
                var liquid = Fact(tile.LiquidType switch
                {
                    LiquidID.Water => "water", LiquidID.Lava => "lava",
                    LiquidID.Honey => "honey", LiquidID.Shimmer => "shimmer", _ => "unknown_liquid"
                });
                liquid["liquid_type"] = tile.LiquidType; liquid["amount"] = (int)tile.LiquidAmount;
                liquids.Add(liquid);
                if (tile.LiquidType == LiquidID.Lava) hazards.Add(liquid.DeepClone());
            }
            if (active && tile.TileType is TileID.PressurePlates or TileID.Traps or TileID.Boulder or TileID.Explosives
                or TileID.RollingCactus or TileID.BouncyBoulder or TileID.LifeCrystalBoulder)
                hazards.Add(Fact("trap_tile"));
        }
        JsonObject relation = null;
        if (destination != null)
        {
            int gx = destination["x"]?.GetValue<int>() ?? throw new ArgumentException("destination需要x/y。");
            int gy = destination["y"]?.GetValue<int>() ?? throw new ArgumentException("destination需要x/y。");
            if (gx < 0 || gy < 0 || gx >= Main.maxTilesX || gy >= Main.maxTilesY)
                throw new ArgumentException("destination须在世界内。");
            double dx = gx + 0.5 - sx, dy = gy + 0.5 - sy, lengthSquared = dx * dx + dy * dy;
            double projection = lengthSquared == 0 ? 0 : ((tx - sx) * dx + (ty - sy) * dy) / lengthSquared;
            double nearest = Math.Clamp(projection, 0, 1);
            double remaining = Distance(tx, ty, gx + 0.5, gy + 0.5);
            relation = new JsonObject { ["destination"] = destination.DeepClone(),
                ["original_direct_distance"] = Math.Sqrt(lengthSquared), ["target_to_destination_direct_distance"] = remaining,
                ["extra_direct_distance"] = Math.Max(0, approach + remaining - Math.Sqrt(lengthSquared)),
                ["distance_to_goal_segment"] = Distance(tx, ty, sx + nearest * dx, sy + nearest * dy),
                ["projection_fraction"] = projection, ["behind_player"] = projection < 0,
                ["basis"] = "straight_line_geometry_not_navigation_route" };
        }
        var target = Main.tile[x, y];
        var targetState = new JsonObject { ["x"] = x, ["y"] = y, ["has_tile"] = target.HasTile,
            ["tile_type"] = target.HasTile ? (int)target.TileType : null };
        if (target.HasUnactuatedTile && target.TileType == TileID.MinecartTrack)
        {
            targetState["frame_x"] = target.TileFrameX;
            targetState["frame_y"] = target.TileFrameY;
            targetState["front_bouncy"] = Minecart.DrawBouncyBumper(target.TileFrameX);
            targetState["back_bouncy"] = Minecart.DrawBouncyBumper(target.TileFrameY);
        }
        return new JsonObject { ["ok"] = true, ["tick"] = (long)Main.GameUpdateCount, ["elapsed_ms"] = clock.Elapsed.TotalMilliseconds,
            ["target"] = targetState,
            ["approach_direct_distance"] = approach, ["direct_corridor_solid_cells"] = solids,
            ["direct_corridor_needs_air"] = submergedCorridor,
            ["hazards"] = hazards, ["liquids"] = liquids, ["sampled_cells"] = sampled.Count, ["route_relation"] = relation,
            ["reachable"] = null, ["travel_time_ms"] = null, ["required_mining_cells"] = null,
            ["limitations"] = "只检查当前方块、直线人物扫掠范围及目标周边4格。direct_corridor_needs_air表示采样到头部浸没且角色无法水下呼吸。liquids报告种类及0..255水量。未估算呼吸余量或停留时长；挡路格数不是必挖数量；未模拟跳跃、落差、绕路、敌人、射出的机关或返程，不证明安全可达。由Agent/JS决定接近、跳过或进一步调查。" };
    }

    internal static JsonObject BlockRegion(int x, int y, int width, int height)
    {
        if (width is < 1 or > 8 || height is < 1 or > 8 || !WorldGen.InWorld(x, y)
            || !WorldGen.InWorld(x + width - 1, y + height - 1))
            return new JsonObject { ["error"] = "invalid_block_region" };
        var player = Main.LocalPlayer;
        if (Math.Abs((int)(player.Center.X / 16) - x) > 32 || Math.Abs((int)(player.Center.Y / 16) - y) > 32)
            return new JsonObject { ["error"] = "block_region_out_of_range" };
        var cells = new JsonArray();
        for (int dy = 0; dy < height; dy++)
        for (int dx = 0; dx < width; dx++)
        {
            var tile = Main.tile[x + dx, y + dy];
            if (!tile.HasTile) continue;
            int type = tile.TileType;
            bool supported = tile.HasUnactuatedTile && Main.tileSolid[type] && !Main.tileSolidTop[type]
                && !Main.tileFrameImportant[type] && (int)tile.Slope == 0;
            cells.Add(new JsonObject { ["dx"] = dx, ["dy"] = dy, ["type"] = type,
                ["shape"] = !supported ? "unsupported" : tile.IsHalfBlock ? "half" : "full" });
        }
        return new JsonObject { ["ok"] = true, ["width"] = width, ["height"] = height, ["cells"] = cells };
    }

    internal static JsonObject NavigationHazard(JsonArray acceptedTraps = null, bool pressureOnly = false, bool deferPressure = false)
    {
        var player = Main.LocalPlayer;
        int px = (int)player.Center.X / 16, py = (int)player.Bottom.Y / 16;
        var hazards = new JsonArray();
        int dx = pressureOnly ? (int)Math.Clamp(player.velocity.X * 6 / 16, -64, 64) : 0;
        int dy = pressureOnly ? (int)Math.Clamp(player.velocity.Y * 6 / 16, -64, 64) : 0;
        int side = pressureOnly ? 2 : 4;
        for (int x = Math.Max(1, px - side + Math.Min(dx, 0)); x <= Math.Min(Main.maxTilesX - 2, px + side + Math.Max(dx, 0)); x++)
        for (int y = Math.Max(1, py - 6 + Math.Min(dy, 0)); y <= Math.Min(Main.maxTilesY - 2, py + 2 + Math.Max(dy, 0)); y++)
        {
            var tile = Main.tile[x, y];
            if (!tile.HasUnactuatedTile) continue;
            bool trigger = tile.TileType == TileID.PressurePlates;
            if (pressureOnly && !trigger || deferPressure && trigger) continue;
            bool explosive = tile.TileType == TileID.Explosives;
            bool rollingCactus = tile.TileType == TileID.RollingCactus;
            bool overheadBoulder = tile.TileType is TileID.Boulder or TileID.BouncyBoulder or TileID.LifeCrystalBoulder
                && y < py && Math.Abs(x - px) <= 2;
            if (trigger || explosive || overheadBoulder || rollingCactus)
            {
                if (acceptedTraps?.Any(t => t?["x"]?.GetValue<int>() == x && t?["y"]?.GetValue<int>() == y
                    && t?["type"]?.GetValue<int>() == tile.TileType
                    && t?["frame_x"]?.GetValue<int>() == tile.TileFrameX
                    && t?["frame_y"]?.GetValue<int>() == tile.TileFrameY) == true) continue;
                hazards.Add(new JsonObject { ["x"] = x, ["y"] = y, ["type"] = tile.TileType,
                    ["frame_x"] = (int)tile.TileFrameX, ["frame_y"] = (int)tile.TileFrameY,
                    ["kind"] = trigger ? "pressure_plate" : explosive ? "explosive" : rollingCactus ? "rolling_cactus" : "overhead_boulder" });
            }
        }
        return hazards.Count == 0 ? null : new JsonObject { ["error"] = "navigation_near_trap", ["outcome"] = "unsafe",
            ["trap_tiles"] = hazards, ["detail"] = "附近存在机关，导航已停止；这不证明所有离开方向都危险。用inspect_terrain检查，选择绕行、拆除或换目标。若决定接受这些已观察机关的风险，可将其x/y/type/frame_x/frame_y放入本次nav_to的accepted_traps；只影响此次导航的附近机关检查，不关闭其他安全检查。不要原样重试或挖落头顶巨石。" };
    }

    public static JsonObject Read(int radius) => Read(radius, Main.LocalPlayer);

    internal static JsonObject Read(int radius, Player player, int reachX = 0)
    {
        if (radius is < 2 or > 12) throw new ArgumentException("radius须2..12格。");
        int cx = (int)player.Center.X / 16, cy = (int)player.Center.Y / 16;
        reachX = Math.Clamp(reachX, -60, 60);
        int left = Math.Max(1, cx + Math.Min(-radius, reachX)), top = Math.Max(1, cy - radius);
        int right = Math.Min(Main.maxTilesX - 2, cx + Math.Max(radius, reachX)), bottom = Math.Min(Main.maxTilesY - 2, cy + radius);
        int bodyLeft = (int)Math.Floor(player.position.X / 16), bodyTop = (int)Math.Floor(player.position.Y / 16);
        int bodyRight = (int)Math.Floor((player.position.X + player.width - 1) / 16);
        int bodyBottom = (int)Math.Floor((player.position.Y + player.height - 1) / 16);
        var rows = new JsonArray(); var nearby = new JsonArray(); var hazards = new JsonArray(); var shapes = new JsonArray();
        var unstable = new JsonArray(); var contacts = new JsonArray();
        for (int y = top; y <= bottom; y++)
        {
            var row = new StringBuilder();
            for (int x = left; x <= right; x++)
            {
                var tile = Main.tile[x, y];
                bool active = tile.HasUnactuatedTile;
                bool falling = active && TileID.Sets.Falling[tile.TileType];
                bool solid = active && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];
                int touchDamage = ContactDamage(player, x, y);
                bool burning = BurnsOnContact(player, x, y);
                bool fragile = active && TileID.Sets.CrackedBricks[tile.TileType];
                if (fragile) unstable.Add(new JsonObject { ["x"] = x, ["y"] = y, ["type"] = tile.TileType,
                    ["kind"] = "breaks_on_contact" });
                if (touchDamage > 0 || burning) contacts.Add(new JsonObject { ["x"] = x, ["y"] = y,
                    ["type"] = tile.TileType, ["damage"] = touchDamage, ["applies_burning"] = burning });
                if (active && ((int)tile.Slope != 0 || tile.IsHalfBlock))
                    shapes.Add(new JsonObject { ["x"] = x, ["y"] = y, ["type"] = tile.TileType,
                        ["solid"] = solid, ["slope"] = (int)tile.Slope, ["half_block"] = tile.IsHalfBlock });
                if (tile.HasTile && tile.TileType is TileID.PressurePlates or TileID.Traps or TileID.Boulder or TileID.Explosives
                    or TileID.RollingCactus or TileID.BouncyBoulder or TileID.LifeCrystalBoulder)
                    hazards.Add(new JsonObject { ["x"] = x, ["y"] = y, ["type"] = tile.TileType,
                        ["active"] = active, ["frame_x"] = tile.TileFrameX, ["frame_y"] = tile.TileFrameY,
                        ["red_wire"] = tile.RedWire, ["blue_wire"] = tile.BlueWire,
                        ["green_wire"] = tile.GreenWire, ["yellow_wire"] = tile.YellowWire });
                row.Append(touchDamage > 0 || burning ? 'H' : fragile ? 'C' : falling ? 'F' : solid ? '#' : active && Main.tileSolidTop[tile.TileType] ? '='
                    : tile.LiquidAmount > 0 ? tile.LiquidType == LiquidID.Lava ? 'L' : '~' : active ? '*' : '.');
                if (tile.HasTile && x >= bodyLeft - 1 && x <= bodyRight + 1 && y >= bodyTop - 1 && y <= bodyBottom + 1)
                    nearby.Add(new JsonObject { ["x"] = x, ["y"] = y, ["type"] = tile.TileType,
                        ["solid"] = solid, ["falling"] = falling, ["breaks_on_contact"] = fragile,
                        ["suffocates"] = TileID.Sets.Suffocate[tile.TileType], ["touch_damage"] = touchDamage, ["applies_burning"] = burning,
                        ["slope"] = (int)tile.Slope, ["half_block"] = tile.IsHalfBlock,
                        ["in_body"] = x >= bodyLeft && x <= bodyRight && y >= bodyTop && y <= bodyBottom });
            }
            rows.Add(row.ToString());
        }
        return new JsonObject { ["tick"] = (long)Main.GameUpdateCount, ["hp"] = player.statLife,
            ["suffocating"] = player.suffocating, ["origin"] = new JsonObject { ["x"] = left, ["y"] = top },
            ["player_bounds"] = new JsonObject { ["left"] = bodyLeft, ["top"] = bodyTop, ["right"] = bodyRight, ["bottom"] = bodyBottom },
            ["rows"] = rows, ["near_body_tiles"] = nearby, ["trap_tiles"] = hazards, ["shaped_tiles"] = shapes,
            ["unstable_tiles"] = unstable, ["contact_damage_tiles"] = contacts,
            ["legend"] = "rows从上往下，每行从左往右，坐标=origin+下标；H原生接触伤害方块，C接触后碎裂方块，F掉落方块，#实心，=平台/实心顶面，L岩浆，~其他液体，*非实心物件，.空气。#不保证完整平顶，整个观察范围的斜砖/半砖见shaped_tiles；slope是游戏原始枚举值，0无斜坡。人物范围见player_bounds；不是未来碰撞预测或家具放置许可。" };
    }
}
