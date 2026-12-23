using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

public sealed class GameGather : IGatherWorld
{
    readonly GatherTarget[] _targets;
    readonly GatherArea _area;
    readonly bool _approachObservedEnemies;
    readonly bool _passingPickup;
    readonly int _crystalRouteCount;
    readonly bool _naturalCrystalRoutes;
    readonly Dictionary<int, (NPC Entity, int Generation)> observedNpcs = new();
    readonly Dictionary<int, (Item Entity, int Generation)> observedDrops = new();
    readonly HashSet<(int x, int y, bool excavation)> failedTileRoutes = new();
    readonly Dictionary<(int, int), Dictionary<(int, int), int>> dryFields = new();
    int dropGeneration;
    int npcGeneration;
    bool observedSources;
    public GameGather(GatherTarget[] targets, GatherArea area = null, bool approachObservedEnemies = false,
        bool passingPickup = false, int crystalRouteCount = 0, bool naturalCrystalRoutes = false)
    {
        _targets = targets;
        _area = area;
        _approachObservedEnemies = approachObservedEnemies;
        _passingPickup = passingPickup;
        _crystalRouteCount = crystalRouteCount;
        _naturalCrystalRoutes = naturalCrystalRoutes;
    }

    public Task<JsonObject> Observe(CancellationToken token) => Observe(token, reactive: true);

    static int InventoryCount(Player player, int itemType) =>
        player.inventory.Where(i => !i.IsAir && i.type == itemType).Sum(i => i.stack);

    internal async Task<JsonObject> Observe(CancellationToken token, bool reactive, Func<JsonObject, bool> takeDrop = null)
    {
        if (reactive) await AgentTools.ReactAtBoundary(token, context: new JsonObject {
            ["tool"] = "gather", ["phase"] = "observe_sources" },
            stillRelevant: () => !observedSources || _targets.Any(t => InventoryCount(Main.LocalPlayer, t.ItemType) < t.Count));
        observedSources |= reactive;
        dryFields.Clear();
        var scene = await NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            var counts = new JsonObject(); var candidates = new JsonArray(); var itemSpace = new JsonObject();
            foreach (var target in _targets)
            {
                counts[target.ItemType.ToString()] = InventoryCount(p, target.ItemType);
                var sample = new Item(); sample.SetDefaults(target.ItemType);
                itemSpace[target.ItemType.ToString()] = p.ItemSpace(sample).CanTakeItem;
                for (int i = 0; i < Main.maxItems; i++)
                {
                    var item = Main.item[i];
                    if (item.active && item.type == target.ItemType && Microsoft.Xna.Framework.Vector2.Distance(item.Center, p.Center) < 1600)
                        candidates.Add(TrackDrop(i, item, p));
                }
                for (int i = 0; i < Main.maxNPCs; i++)
                {
                    var npc = Main.npc[i];
                    if (npc.active && !npc.friendly && !npc.townNPC && target.Npcs.Contains(npc.type)
                        && FightCoordinator.TempleTargetAllowed(p, npc)
                        && Microsoft.Xna.Framework.Vector2.Distance(npc.Center, p.Center) < 1280)
                    {
                        var candidate = Candidate(target.ItemType, "npc", i, npc.Center.X / 16, npc.Center.Y / 16, p);
                        if (!observedNpcs.TryGetValue(i, out var identity) || !ReferenceEquals(identity.Entity, npc))
                            observedNpcs[i] = identity = (npc, ++npcGeneration);
                        candidate["npc_generation"] = identity.Generation;
                        candidate["id"] = $"{target.ItemType}:npc:{i}:{identity.Generation}";
                        candidate["npc_type"] = npc.type;
                        candidate["source_verified"] = false;
                        candidate["hp"] = npc.life;
                        candidate["clear_line"] = Collision.CanHitLine(p.Center, 4, 4, npc.Center, 4, 4);
                        if (!_approachObservedEnemies && candidate["distance"].GetValue<float>() > 40)
                        {
                            candidate["blocked_reason"] = "combat_out_of_range";
                            candidate["combat_range_tiles"] = 40;
                        }
                        candidates.Add(candidate);
                    }
                }
            }
            return new JsonObject { ["counts"] = counts, ["candidates"] = candidates, ["item_space"] = itemSpace,
                ["source_rules"] = Gather.DescribeSources(_targets),
                ["error"] = p.dead ? "interrupted_by_death" : null };
        }, token);
        if (scene["error"] != null) return scene;
        if (takeDrop != null && scene["candidates"].AsArray().OfType<JsonObject>().Any(c =>
                c["kind"].ToString() == "drop" && c["can_pickup"].GetValue<bool>() && takeDrop(c)
                && _targets.Any(t => t.ItemType == c["item_type"].GetValue<int>()
                    && scene["counts"][t.ItemType.ToString()].GetValue<int>() < t.Count)))
            return scene;
        foreach (var target in _targets.Where(t => scene["counts"][t.ItemType.ToString()].GetValue<int>() < t.Count))
        foreach (string tile in target.Tiles)
        {
            if (target.ItemType == ItemID.LifeCrystal && tile.Equals("Heart", StringComparison.OrdinalIgnoreCase))
            {
                int needed = target.Count - scene["counts"][target.ItemType.ToString()].GetValue<int>();
                await AddCrystalCandidates(scene["candidates"].AsArray(), target, Math.Max(needed, _crystalRouteCount), token);
                continue;
            }
            var found = await AgentTools.FindTiles(new JsonObject { ["name"] = tile, ["n"] = 12, ["max_dist"] = 2000,
                ["source_area"] = _area?.Snapshot(), ["frame_x"] = target.TileFrameX, ["frame_y"] = target.TileFrameY }, token);
            if (found["error"] != null)
            { scene["error"] = found["error"].DeepClone(); scene["source_error"] = found.DeepClone(); return scene; }
            foreach (var cell in found["tiles"]?.AsArray() ?? new JsonArray())
                scene["candidates"].AsArray().Add(new JsonObject { ["item_type"] = target.ItemType, ["kind"] = "tile",
                    ["source_verified"] = false,
                    ["id"] = $"{target.ItemType}:tile:{cell["x"]}:{cell["y"]}", ["x"] = cell["x"].DeepClone(),
                    ["y"] = cell["y"].DeepClone(), ["distance"] = cell["dist"]?.DeepClone() ?? JsonValue.Create(0),
                    ["tile_type"] = cell["tile_type"]?.DeepClone(), ["frame_x"] = cell["frame_x"]?.DeepClone(), ["frame_y"] = cell["frame_y"]?.DeepClone() });
        }
        await SurveyTileRoutes(scene["candidates"].AsArray(), token);
        return scene;
    }

    async Task SurveyTileRoutes(JsonArray candidates, CancellationToken token)
    {
        var cells = candidates.OfType<JsonObject>().Where(c => c["kind"]?.ToString() == "tile"
            && c["approach_id"] == null && c["tile_type"] != null).ToList();
        if (cells.Count == 0) return;
        var (origin, tool) = await NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            cells.RemoveAll(c =>
            {
                int type = c["tile_type"].GetValue<int>();
                return Main.tileSolid[type] && !Main.tileSolidTop[type] || Main.tileAxe[type] || Main.tileHammer[type];
            });
            return (StateSpacePlanner.StandCell(p.position.X, p.position.Y), MazeWand.ReadMiningTool());
        }, token);
        if (cells.Count == 0 || tool.power <= 0) return;
        var open = await WorldNavigationWork.Run(world =>
        {
            using var cancel = CancellationTokenSource.CreateLinkedTokenSource(token, world);
            return MazeWand.OpenResourceApproaches(new[] { origin }, MazeWand.FlatTripH(300), token: cancel.Token);
        });
        open.TryAdd(origin, (0, 0));
        if (await Match(open, false) || _passingPickup) return;
        var targets = cells.Select(c => (x: c["x"].GetValue<int>(), y: c["y"].GetValue<int>()))
            .Where(t => Math.Max(Math.Abs(t.x - origin.Item1), Math.Abs(t.y - origin.Item2)) <= 300).ToArray();
        if (targets.Length > 0 && await FindDryStand(targets, origin, tool, token) is { } stand)
            await Match(new() { [(stand.x, stand.y)] = (0, stand.cost) }, true);

        Task<bool> Match(Dictionary<(int, int), (int junction, int cost)> stands, bool dig) => NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            var pick = p.inventory.Take(50).Where(i => !i.IsAir && i.pick > 0).MaxBy(i => i.pick);
            bool moved = StateSpacePlanner.StandCell(p.position.X, p.position.Y) != origin;
            foreach (var c in cells)
            {
                int x = c["x"].GetValue<int>(), y = c["y"].GetValue<int>();
                if (moved || pick == null || failedTileRoutes.Contains((x, y, dig))
                    || AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, x, y))
                {
                    c["blocked_reason"] = moved ? "survey_origin_moved" : "unavailable_approach";
                    continue;
                }
                var best = MiningStand(p, pick, x, y, stands);
                if (best.cost == int.MaxValue)
                {
                    c["blocked_reason"] = "no_stand_in_survey";
                    continue;
                }
                c.Remove("blocked_reason");
                c[dig ? "excavation_approach_cost" : "open_approach_cost"] = best.cost;
                if (dig) c["dry_approach"] = true;
                c["approach_x"] = best.x;
                c["approach_y"] = best.y;
                c["approach_id"] = $"{c["id"]}:{(dig ? "dig" : "open")}";
            }
            return moved || cells.Any(c => c["approach_id"] != null);
        }, token);
    }

    async Task AddCrystalCandidates(JsonArray candidates, GatherTarget target, int needed, CancellationToken token, bool retryMoved = true)
    {
        var (origin, miningTool) = await NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            return (StateSpacePlanner.StandCell(p.position.X, p.position.Y), MazeWand.ReadMiningTool());
        }, token);
        var found = new JsonArray();
        await SurveyCrystals(found, target, origin, miningTool, needed, token);
        if (found.Count > 0)
        {
            var shortlist = found.OfType<JsonObject>()
                .GroupBy(c => c["id"].GetValue<string>())
                .Select(group => group.OrderBy(Cost).First())
                .OrderBy(c => needed == 1 && c["open_approach_cost"] == null)
                .ThenBy(Cost)
                .Take(12).ToArray();
            if (needed > 1 && shortlist.Length > 1)
            {
                var watch = Stopwatch.StartNew();
                var stands = shortlist.Select(c => (c["approach_x"].GetValue<int>(), c["approach_y"].GetValue<int>())).ToArray();
                var entries = shortlist.Select(Cost).ToArray();
                var ranking = await Task.Run(() =>
                {
                    var legs = new int[stands.Length, stands.Length];
                    foreach (var group in Enumerable.Range(0, stands.Length).GroupBy(i => stands[i]))
                    {
                        var goals = stands.Where(stand => stand != group.Key).Distinct().ToArray();
                        var costs = goals.Length == 0 ? null : MazeWand.OpenResourceApproaches(new[] { group.Key },
                            MazeWand.FlatTripH(300), goals, token);
                        foreach (int from in group)
                            for (int to = 0; to < stands.Length; to++)
                                legs[from, to] = stands[to] == group.Key ? 0 :
                                    costs.TryGetValue(stands[to], out var edge) ? edge.cost : int.MaxValue;
                    }
                    return Gather.RankCrystalRoutes(entries, legs, needed);
                }, token);
                for (int i = 0; i < ranking.Length; i++) shortlist[ranking[i]]["crystal_route_rank"] = i;
                var first = shortlist[ranking[0]];
                DiagLog.Write($"[crystal-route] batch_needed={needed} candidates={shortlist.Length} first=({first["x"]},{first["y"]}) first_cost={Cost(first)} search_ms={watch.Elapsed.TotalMilliseconds:0.###}");
            }
            foreach (var candidate in shortlist) candidates.Add(candidate.DeepClone());
            return;
        }
        if (!retryMoved) return;
        var current = await NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            return StateSpacePlanner.StandCell(p.position.X, p.position.Y);
        }, token);
        if (current == origin) return;
        DiagLog.Write($"[crystal-route] survey_origin_moved from={origin} to={current}");
        await AddCrystalCandidates(candidates, target, needed, token, retryMoved: false);

        static int Cost(JsonObject candidate)
            => (candidate["open_approach_cost"] ?? candidate["excavation_approach_cost"]).GetValue<int>();
    }

    async Task SurveyCrystals(JsonArray candidates, GatherTarget target, (int, int) origin,
        (int power, float swingFrames) miningTool, int needed, CancellationToken token)
    {
        const int surveyRadius = 300;
        int budget = MazeWand.FlatTripH(surveyRadius);
        var stands = await Task.Run(() => MazeWand.OpenResourceApproaches(new[] { origin }, budget), token);
        stands.TryAdd(origin, (0, 0));
        bool hasOpen = await Scan(stands, excavation: false);
        if (miningTool.power <= 0 || hasOpen && needed == 1) return;
        var excavated = await Task.Run(() => MazeWand.ExcavatedResourceApproaches(origin, MazeWand.FlatTripH(120), miningTool), token);
        foreach (var stand in stands.Keys) excavated.Remove(stand);
        if (await Scan(excavated, excavation: true) || hasOpen || _naturalCrystalRoutes) return;

        int left = Math.Max(4, origin.Item1 - 160), right = Math.Min(Main.maxTilesX - 5, origin.Item1 + 160);
        int top = Math.Max(4, origin.Item2 - 80), bottom = Math.Min(Main.maxTilesY - 5, origin.Item2 + 160);
        var crystals = await Task.Run(() =>
        {
            var nearby = CrystalTiles(left, right, top, bottom).ToArray();
            if (nearby.Length != 0) return nearby;
            return CrystalTiles(Math.Max(4, origin.Item1 - surveyRadius), Math.Min(Main.maxTilesX - 5, origin.Item1 + surveyRadius),
                Math.Max(4, origin.Item2 - surveyRadius), Math.Min(Main.maxTilesY - 5, origin.Item2 + surveyRadius)).ToArray();
        }, token);
        if (crystals.Length == 0) return;
        if (await FindDryStand(crystals, origin, miningTool, token) is { } route)
            await Scan(new() { [(route.x, route.y)] = (0, route.cost) }, excavation: true, dryField: true);

        IEnumerable<(int x, int y)> CrystalTiles(int xMin, int xMax, int yMin, int yMax)
        {
            if (_area is { } area)
            {
                xMin = Math.Max(xMin, area.X);
                xMax = (int)Math.Min(xMax, (long)area.X + area.Width - 1);
                yMin = Math.Max(yMin, area.Y);
                yMax = (int)Math.Min(yMax, (long)area.Y + area.Height - 1);
            }
            for (int x = xMin; x <= xMax; x++)
            for (int y = yMin; y <= yMax; y++)
            {
                var tile = Main.tile[x, y];
                if (tile.HasUnactuatedTile && tile.TileType == TileID.Heart
                    && (target.TileFrameX is int fx ? tile.TileFrameX == fx : tile.TileFrameX % 36 == 0)
                    && (target.TileFrameY is int fy ? tile.TileFrameY == fy : tile.TileFrameY % 36 == 0)) yield return (x, y);
            }
        }

        Task<bool> Scan(Dictionary<(int x, int y), (int junction, int cost)> approaches, bool excavation, bool dryField = false) => NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            if (StateSpacePlanner.StandCell(p.position.X, p.position.Y) != origin) return true;
            var pick = p.inventory.Where(i => !i.IsAir && i.pick > 0).OrderByDescending(i => i.pick).FirstOrDefault();
            if (pick == null || approaches.Count == 0) return false;
            int rx = Math.Max(0, Player.tileRangeX + pick.tileBoost);
            int ry = Math.Max(0, Player.tileRangeY + pick.tileBoost);
            int standMarginX = rx + (p.width + 15) / 16;
            int standMarginY = ry + (p.height + 15) / 16;
            int left = Math.Max(1, approaches.Keys.Min(stand => stand.x) - standMarginX);
            int right = Math.Min(Main.maxTilesX - 2, approaches.Keys.Max(stand => stand.x) + standMarginX);
            int top = Math.Max(1, approaches.Keys.Min(stand => stand.y) - standMarginY);
            int bottom = Math.Min(Main.maxTilesY - 2, approaches.Keys.Max(stand => stand.y) + standMarginY);
            var found = new List<(int cost, JsonObject candidate)>();
            foreach (var (x, y) in CrystalTiles(left, right, top, bottom))
            {
                if (failedTileRoutes.Contains((x, y, excavation))) continue;
                var tile = Main.tile[x, y];
                var best = MiningStand(p, pick, x, y, approaches);
                if (best.cost == int.MaxValue) continue;
                var candidate = Candidate(target.ItemType, "tile", 0, x, y, p);
                candidate["id"] = $"{target.ItemType}:tile:{x}:{y}";
                candidate["tile_type"] = (int)TileID.Heart;
                candidate["frame_x"] = (int)tile.TileFrameX;
                candidate["frame_y"] = (int)tile.TileFrameY;
                candidate[excavation ? "excavation_approach_cost" : "open_approach_cost"] = best.cost;
                if (dryField) candidate["dry_approach"] = true;
                candidate["approach_x"] = best.x;
                candidate["approach_y"] = best.y;
                candidate["approach_id"] = $"{candidate["id"]}:{(excavation ? "dig" : "open")}";
                candidate["source_verified"] = true;
                found.Add((best.cost, candidate));
            }
            foreach (var entry in found.OrderBy(entry => entry.cost).Take(12)) candidates.Add(entry.candidate);
            return found.Count > 0;
        }, token);
    }

    async Task<(int x, int y, int cost)?> FindDryStand((int x, int y)[] targets, (int, int) origin,
        (int power, float swingFrames) miningTool, CancellationToken token)
    {
        var timer = Stopwatch.StartNew();
        int left = Math.Max(4, origin.Item1 - 160), right = Math.Min(Main.maxTilesX - 5, origin.Item1 + 160);
        int top = Math.Max(4, origin.Item2 - 80), bottom = Math.Min(Main.maxTilesY - 5, origin.Item2 + 160);
        var sources = await NativeAgent.OnMain(() =>
        {
            var player = Main.LocalPlayer;
            var pick = player.inventory.Take(50).Where(item => !item.IsAir && item.pick > 0).MaxBy(item => item.pick);
            var sites = new HashSet<(int x, int y)>();
            if (pick == null || StateSpacePlanner.StandCell(player.position.X, player.position.Y) != origin) return sites;
            foreach (var (x, y) in targets)
            {
                if (!Main.tile[x, y].HasUnactuatedTile
                    || failedTileRoutes.Contains((x, y, true))
                    || AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, x, y)) continue;
                int rx = Player.tileRangeX + pick.tileBoost + 2;
                int ry = Player.tileRangeY + pick.tileBoost + 3;
                left = Math.Min(left, Math.Max(4, x - rx));
                right = Math.Max(right, Math.Min(Main.maxTilesX - 5, x + rx));
                top = Math.Min(top, Math.Max(4, y - ry));
                bottom = Math.Max(bottom, Math.Min(Main.maxTilesY - 5, y + ry));
                for (int sx = Math.Max(left, x - rx); sx <= Math.Min(right, x + rx); sx++)
                for (int sy = Math.Max(top, y - ry); sy <= Math.Min(bottom, y + ry); sy++)
                    if (!MazeWand.HeadInLiquid(sx, sy) && CellKind.Stands(sx, sy)
                        && CanMineFrom(player, pick, (sx, sy), x, y, current: false)) sites.Add((sx, sy));
            }
            return sites;
        }, token);
        if (sources.Count == 0) return null;
        return await WorldNavigationWork.Run(world =>
        {
            bool reached = false;
            bool StopAfterOrigin((int, int) cell, int cost)
            {
                if (reached || token.IsCancellationRequested || world.IsCancellationRequested) return true;
                reached = cell == origin;
                return false;
            }
            var field = MazeWand.BuildFieldMulti(sources.ToList(), left, right, top, bottom, miningTool, StopAfterOrigin, dry: true);
            world.ThrowIfCancellationRequested();
            token.ThrowIfCancellationRequested();
            if (!field.TryGetValue(origin, out int cost)) return null;
            var line = MazeWand.TraceDescent(field, origin.Item1, origin.Item2, miningTool);
            if (line.Count == 0 || !sources.Contains(line[^1])) return null;
            DiagLog.Write($"[gather-route] origin={origin} stand={line[^1]} cost={cost} cells={line.Count} sources={targets.Length} survey_ms={timer.ElapsedMilliseconds}");
            dryFields[line[^1]] = field;
            return ((int x, int y, int cost)?)(line[^1].Item1, line[^1].Item2, cost);
        });
    }

    static (int x, int y, int cost) MiningStand(Player p, Item pick, int x, int y,
        Dictionary<(int x, int y), (int junction, int cost)> approaches)
    {
        int rx = Math.Max(0, Player.tileRangeX + pick.tileBoost);
        int ry = Math.Max(0, Player.tileRangeY + pick.tileBoost);
        int mx = rx + (p.width + 15) / 16, my = ry + (p.height + 15) / 16;
        var best = (x: 0, y: 0, cost: int.MaxValue);
        for (int sx = x - mx; sx <= x + mx; sx++)
        for (int sy = y - my; sy <= y + my; sy++)
        {
            if (!approaches.TryGetValue((sx, sy), out var path) || path.cost >= best.cost) continue;
            if (CanMineFrom(p, pick, (sx, sy), x, y, path.cost == 0))
                best = (sx, sy, path.cost);
        }
        return best;
    }

    static bool CanMineFrom(Player p, Item pick, (int x, int y) stand, int x, int y, bool current)
    {
        if (!current && AgentTools.NeedsDesertPermission(stand.x, stand.y)) return false;
        float px = current ? p.position.X : stand.x * 16 + 8 - p.width / 2f;
        float py = current ? p.position.Y : (stand.y + 1) * 16 - p.height;
        float tolerance = current ? 0 : 8;
        int rx = Math.Max(0, Player.tileRangeX + pick.tileBoost);
        int ry = Math.Max(0, Player.tileRangeY + pick.tileBoost);
        return x >= (px + tolerance) / 16f - rx && x <= (px - tolerance + p.width) / 16f + rx - 1
            && y >= (py + tolerance) / 16f - ry && y <= (py - tolerance + p.height) / 16f + ry - 2
            && AgentTools.CrystalSight(new Vector2(px + p.width / 2f, py + p.height / 2f), x, y);
    }

    static JsonObject Candidate(int item, string kind, int who, float x, float y, Player p) => new()
    {
        ["item_type"] = item, ["kind"] = kind, ["who"] = who, ["id"] = $"{item}:{kind}:{who}",
        ["x"] = (int)x, ["y"] = (int)y,
        ["distance"] = Microsoft.Xna.Framework.Vector2.Distance(p.Center, new Microsoft.Xna.Framework.Vector2(x * 16, y * 16)) / 16
    };

    internal static async Task<JsonObject> PickupNear(int type, int x, int y, CancellationToken token)
    {
        var gather = new GameGather(Array.Empty<GatherTarget>(), passingPickup: true);
        var drop = await NativeAgent.OnMain(() =>
        {
            var p = Main.LocalPlayer;
            int closest = -1;
            float distance = float.MaxValue;
            for (int i = 0; i < Main.maxItems; i++)
            {
                var item = Main.item[i];
                if (!item.active || item.type != type || !p.ItemSpace(item).CanTakeItem) continue;
                float d = Microsoft.Xna.Framework.Vector2.DistanceSquared(item.Center, new(x * 16 + 8, y * 16 + 8));
                if (d >= distance || d > p.GetItemGrabRange(item) * p.GetItemGrabRange(item) && !InGrabRange(p, item)) continue;
                distance = d;
                closest = i;
            }
            return closest < 0 ? null : gather.TrackDrop(closest, Main.item[closest], p);
        }, token);
        return drop == null ? new JsonObject { ["error"] = "no_pickup_in_range" } : await gather.ActCore(drop, token);
    }

    JsonObject TrackDrop(int index, Item item, Player player)
    {
        if (!observedDrops.TryGetValue(index, out var identity) || !ReferenceEquals(identity.Entity, item))
            observedDrops[index] = identity = (item, ++dropGeneration);
        var candidate = Candidate(item.type, "drop", index, item.Center.X / 16, item.Center.Y / 16, player);
        candidate["drop_generation"] = identity.Generation;
        candidate["can_pickup"] = player.ItemSpace(item).CanTakeItem;
        candidate["id"] = $"{item.type}:drop:{index}:{identity.Generation}";
        return candidate;
    }

    internal static bool InGrabRange(Player player, Item item)
    {
        var range = player.Hitbox;
        int padding = player.GetItemGrabRange(item);
        range.Inflate(padding, padding);
        return range.Intersects(item.Hitbox);
    }

    internal static Dictionary<(int x, int y), (int junction, int cost)> LocalPickupStands(Player player) =>
        MazeWand.OpenResourceApproaches(new[] { StateSpacePlanner.StandCell(player.position.X, player.position.Y) },
            budget: MazeWand.FlatTripH(25));

    internal static (int x, int y, int cost)? PickupStand(Player player, Item item,
        Dictionary<(int x, int y), (int junction, int cost)> stands)
    {
        var hitbox = player.Hitbox;
        int padding = player.GetItemGrabRange(item);
        (int x, int y, int cost)? best = null;
        foreach (var (stand, path) in stands)
        {
            if (best is { } current && current.cost <= path.cost) continue;
            hitbox.X = stand.x * 16 + 8 - player.width / 2;
            hitbox.Y = (stand.y + 1) * 16 - player.height;
            var grabBox = hitbox;
            grabBox.Inflate(padding, padding);
            if (grabBox.Intersects(item.Hitbox))
                best = (stand.x, stand.y, path.cost);
        }
        return best;
    }

    public async Task<JsonObject> Act(JsonObject candidate, CancellationToken token)
    {
        var release = await NativeAgent.OnMain(() =>
        {
            DiagLog.Write($"[gather] start {candidate}");
            return ExplorationOpportunities.TrackGather(candidate);
        }, token);
        JsonObject result = null;
        try { return result = await ActCore(candidate, token); }
        finally
        {
            await NativeAgent.OnMain(() =>
            {
                release?.Invoke();
                DiagLog.Write($"[gather] result {candidate["id"]} {result}");
                return true;
            }, default);
        }
    }

    async Task<JsonObject> ActCore(JsonObject candidate, CancellationToken token)
    {
        string kind = candidate["kind"].ToString();
        int x = candidate["x"].GetValue<int>(), y = candidate["y"].GetValue<int>();
        if (kind == "tile")
        {
            var requested = _targets.First(t => t.ItemType == candidate["item_type"].GetValue<int>());
            JsonObject Satisfied() => Main.LocalPlayer.inventory.Where(i => i.type == requested.ItemType).Sum(i => i.stack) >= requested.Count
                ? new JsonObject { ["outcome"] = "target_satisfied" } : null;
            var completed = await NativeAgent.OnMain(Satisfied, token);
            if (completed != null) return completed;
            bool unchanged = await NativeAgent.OnMain(() =>
            {
                var tile = Main.tile[x, y];
                return tile.HasTile && (candidate["tile_type"] == null || tile.TileType == candidate["tile_type"].GetValue<int>())
                    && (candidate["frame_x"] == null || tile.TileFrameX == candidate["frame_x"].GetValue<int>())
                    && (candidate["frame_y"] == null || tile.TileFrameY == candidate["frame_y"].GetValue<int>());
            }, token);
            if (!unchanged) return new JsonObject { ["error"] = "target_changed" };
            if (candidate["approach_x"] is JsonValue approachX && candidate["approach_y"] is JsonValue approachY)
            {
                JsonObject TileReady()
                {
                    var p = Main.LocalPlayer;
                    if (p.dead || p.suffocating) return null;
                    var tile = Main.tile[x, y];
                    if (!tile.HasUnactuatedTile || tile.TileType != candidate["tile_type"].GetValue<int>()
                        || candidate["frame_x"] is JsonValue fx && tile.TileFrameX != fx.GetValue<int>()
                        || candidate["frame_y"] is JsonValue fy && tile.TileFrameY != fy.GetValue<int>())
                        return new JsonObject { ["outcome"] = "target_changed" };
                    var pick = p.inventory.Take(50).Where(i => !i.IsAir && i.pick > 0).MaxBy(i => i.pick);
                    return pick != null && Reach.CanMine(p, x, y, pick) && AgentTools.CrystalSight(p.Center, x, y)
                        ? new JsonObject { ["outcome"] = "tile_in_reach" } : null;
                }
                var ready = await NativeAgent.OnMain(TileReady, token);
                if (ready == null)
                {
                    int airRecoveries = await NativeAgent.OnMain(() => NavigationAirPocket.Recoveries, token);
                    var destination = new JsonObject { ["x"] = approachX.GetValue<int>(), ["y"] = approachY.GetValue<int>(),
                        ["mode"] = "stand", ["avoid_pressure_plates"] = true };
                    JsonObject GoalReady() => Satisfied()
                        ?? (StateSpacePlanner.ReservesItemUse ? null : TileReady())
                        ?? (NavigationAirPocket.Recoveries != airRecoveries
                            ? new JsonObject { ["outcome"] = "tile_route_air_rescue" } : null);
                    var approach = await AgentTools.NavigateTreasure(destination, token, GoalReady,
                        excavation: candidate["excavation_approach_cost"] != null,
                        dryField: candidate["dry_approach"]?.GetValue<bool>() == true,
                        surveyField: candidate["dry_approach"]?.GetValue<bool>() == true
                            ? dryFields.GetValueOrDefault((approachX.GetValue<int>(), approachY.GetValue<int>())) : null);
                    if (approach["outcome"]?.ToString() is "target_changed" or "target_satisfied") return approach;
                    ready = await NativeAgent.OnMain(TileReady, token);
                    if (ready == null)
                    {
                        if (approach["error"]?.ToString() == "navigation_contact_escape"
                            && approach["contact_escape"] is JsonObject cleared
                            && cleared["status"]?.ToString() == "controls_released"
                            && cleared["contact_clear"]?.GetValue<bool>() == true
                            && cleared["grounded"]?.GetValue<bool>() == true)
                        {
                            approach["outcome"] = "no_progress";
                            approach["reason"] = "tile_route_contact_cleared";
                        }
                        if (approach["outcome"]?.ToString() is "no_progress" or "no_route" or "tile_route_air_rescue")
                            failedTileRoutes.Add((x, y, candidate["excavation_approach_cost"] != null));
                        return new JsonObject { ["error"] = "cannot_reach_collect_target", ["navigation"] = approach };
                    }
                }
                if (ready["outcome"]?.ToString() != "tile_in_reach") return ready;
            }
            var existing = await NativeAgent.OnMain(() => Main.item.Take(Main.maxItems)
                .Where(item => item.active && item.type == requested.ItemType).ToHashSet(ReferenceEqualityComparer.Instance), token);
            var removal = await AgentTools.CollectTarget(x, y, token, false, completion: Satisfied)
                ?? new JsonObject { ["error"] = "target_changed" };
            if (removal["outcome"]?.ToString() != "removed") return removal;
            var pickup = await NativeAgent.OnMain(() =>
            {
                var player = Main.LocalPlayer;
                if (Satisfied() is { } complete) return (Complete: complete, Drop: (JsonObject)null);
                for (int i = 0; i < Main.maxItems; i++)
                {
                    var item = Main.item[i];
                    if (item.active && item.type == requested.ItemType && !existing.Contains(item) && InGrabRange(player, item))
                        return (Complete: (JsonObject)null, Drop: TrackDrop(i, item, player));
                }
                return (Complete: (JsonObject)null, Drop: (JsonObject)null);
            }, token);
            if (pickup.Complete != null) return pickup.Complete;
            if (pickup.Drop != null)
            {
                var receipt = await ActCore(pickup.Drop, token);
                if (receipt["outcome"]?.ToString() is "picked_up" or "inventory_full") return receipt;
            }
            return removal;
        }
        int who = candidate["who"].GetValue<int>();
        if (kind == "drop")
        {
            int itemType = candidate["item_type"].GetValue<int>();
            bool ValidDrop() => observedDrops.TryGetValue(who, out var identity)
                && identity.Generation == candidate["drop_generation"]?.GetValue<int>()
                && ReferenceEquals(identity.Entity, Main.item[who]) && Main.item[who].active && Main.item[who].type == itemType;
            int Count() => Main.LocalPlayer.inventory.Where(i => i.type == itemType).Sum(i => i.stack);
            var initial = await NativeAgent.OnMain(() => (World: Main.worldID, Count: Count()), token);
            bool NearDrop() => InGrabRange(Main.LocalPlayer, Main.item[who]);
            JsonObject ObservePickup()
            {
                if (Main.gameMenu || Main.worldID != initial.World || Main.LocalPlayer.dead)
                    return new JsonObject { ["error"] = "pickup_interrupted" };
                int gained = Count() - initial.Count;
                if (gained > 0)
                    return new JsonObject { ["outcome"] = "picked_up", ["inventory_gain"] = gained };
                if (!ValidDrop()) return new JsonObject { ["outcome"] = "target_changed" };
                if (!Main.LocalPlayer.ItemSpace(Main.item[who]).CanTakeItem)
                    return new JsonObject { ["ok"] = false, ["outcome"] = "inventory_full", ["item_type"] = itemType,
                        ["who"] = who, ["stack"] = Main.item[who].stack };
                return null;
            }
            var live = await NativeAgent.OnMain(() =>
            {
                var result = ObservePickup();
                if (result != null) return (Result: result, Near: false, X: 0, Y: 0);
                var center = Main.item[who].Center;
                return (Result: (JsonObject)null, Near: NearDrop(), X: (int)(center.X / 16), Y: (int)(center.Y / 16));
            }, token);
            if (live.Result != null) return live.Result;
            if (!live.Near)
            {
                var destination = new JsonObject { ["x"] = live.X, ["y"] = live.Y, ["mode"] = "stand" };
                if (_passingPickup)
                {
                    var stand = await NativeAgent.OnMain(() => ValidDrop()
                        ? PickupStand(Main.LocalPlayer, Main.item[who], LocalPickupStands(Main.LocalPlayer)) : null, token);
                    if (stand == null) return new JsonObject { ["outcome"] = "pickup_deferred", ["reason"] = "no_open_pickup_stand" };
                    destination["x"] = stand.Value.x;
                    destination["y"] = stand.Value.y;
                    destination["avoid_pressure_plates"] = true;
                }
                JsonObject PickupReady() => ObservePickup() ?? (NearDrop() ? new JsonObject { ["outcome"] = "in_pickup_range" } : null);
                var approach = _passingPickup
                    ? await AgentTools.NavigateTreasure(destination, token, PickupReady, local: true)
                    : await AgentTools.Navigate(destination, token, 12, PickupReady);
                string outcome = approach["outcome"]?.ToString();
                if (_passingPickup && outcome is "picked_up" or "inventory_full" or "target_changed") return approach;
                if (approach["done"]?.ToString() != "true" && outcome != "in_pickup_range")
                    return _passingPickup ? new JsonObject { ["outcome"] = "pickup_deferred", ["navigation"] = approach } : approach;
            }
            Interlocked.Increment(ref NativeAgent.WorldWaiters);
            try
            {
                for (int frame = 0; ; frame++)
                {
                    var result = await NativeAgent.OnMain(() => ObservePickup()
                        ?? (!NearDrop() ? new JsonObject { ["outcome"] = _passingPickup ? "pickup_deferred" : "drop_out_of_range" } : null), token);
                    if (result != null) return result;
                    if (frame >= 120) return new JsonObject { ["outcome"] = _passingPickup ? "pickup_deferred" : "pickup_not_confirmed" };
                    await NativeAgent.NextUpdate(token, worldFrame: true);
                }
            }
            finally { Interlocked.Decrement(ref NativeAgent.WorldWaiters); }
        }
        bool Valid() => who >= 0 && who < Main.maxNPCs && Main.npc[who].active && !Main.npc[who].friendly
            && FightCoordinator.TempleTargetAllowed(Main.LocalPlayer, Main.npc[who])
            && !Main.npc[who].townNPC && Main.npc[who].type == candidate["npc_type"].GetValue<int>()
            && observedNpcs.TryGetValue(who, out var identity) && ReferenceEquals(identity.Entity, Main.npc[who])
            && candidate["npc_generation"]?.GetValue<int>() == identity.Generation;
        if (!await NativeAgent.OnMain(Valid, token)) return new JsonObject { ["error"] = "target_changed" };
        var engagement = await NativeAgent.OnMain(() =>
        {
            if (!Valid()) return new JsonObject { ["error"] = "target_changed" };
            var player = Main.LocalPlayer;
            var npc = Main.npc[who];
            float distance = Microsoft.Xna.Framework.Vector2.Distance(player.Center, npc.Center) / 16;
            return distance <= (_approachObservedEnemies ? 80 : 40) ? null : new JsonObject { ["outcome"] = "combat_out_of_range",
                ["npc"] = who, ["npc_type"] = npc.type, ["distance_tiles"] = distance, ["combat_range_tiles"] = 40,
                ["target_x"] = npc.Center.X / 16, ["target_y"] = npc.Center.Y / 16,
                ["player_x"] = player.Center.X / 16, ["player_y"] = player.Center.Y / 16,
                ["hp"] = player.statLife, ["target_hp"] = npc.life,
                ["clear_line"] = Collision.CanHitLine(player.Center, 4, 4, npc.Center, 4, 4),
                ["detail"] = "敌怪超出当前战斗范围，未向敌怪坐标导航；选择并验证人物站位后恢复原采集句柄。" };
        }, token);
        if (engagement != null) return engagement;
        bool ReadyToAttack() => Valid() && !Main.LocalPlayer.dead
            && Microsoft.Xna.Framework.Vector2.Distance(Main.LocalPlayer.Center, Main.npc[who].Center) <= 640f
            && CombatLoadout.Select(Main.LocalPlayer, Main.npc[who], allowPickaxeFallback: true) >= 0;
        if (!await NativeAgent.OnMain(ReadyToAttack, token))
        {
            var report = JsonNode.Parse(await AgentTools.Execute("npc_combat_observe",
                new JsonObject { ["npc"] = who, ["npc_type"] = candidate["npc_type"].DeepClone() }, token))?.AsObject();
            var destination = await NativeAgent.OnMain(() =>
            {
                var player = Main.LocalPlayer;
                return (report?["terrain"]?["stance_probes"]?.AsArray() ?? new JsonArray())
                    .OfType<JsonObject>().Where(p => p["body_fits"]?.GetValue<bool>() == true
                        && p["supported"]?.GetValue<bool>() != false
                        && p["weapon_types"] is JsonArray { Count: > 0 } && p["target_distance_tiles"].GetValue<float>() <= 40)
                    .OrderBy(p => p["player_distance_tiles"].GetValue<float>())
                    .Select(p => (X: p["support_x"].GetValue<int>(), Y: p["support_y"].GetValue<int>() - 1))
                    .Where(cell => ControlAllowsStance(cell.X, cell.Y, player))
                    .Select(cell => new JsonObject { ["x"] = cell.X, ["y"] = cell.Y, ["mode"] = "stand" })
                    .FirstOrDefault();
            }, token);
            if (destination == null) return new JsonObject { ["outcome"] = "combat_obstructed",
                ["reason"] = "no_reachable_attack_stance", ["npc"] = who };
            JsonObject ReachedAttackRange()
            {
                if (!Valid()) return new JsonObject { ["error"] = "target_changed" };
                return ReadyToAttack() ? new JsonObject { ["outcome"] = "attack_range_reached", ["condition_met"] = true } : null;
            }
            var approach = await AgentTools.Navigate(destination, token, 8, interruption: ReachedAttackRange);
            if (!await NativeAgent.OnMain(Valid, token)) return new JsonObject { ["error"] = "target_changed" };
            if (!await NativeAgent.OnMain(ReadyToAttack, token)) return new JsonObject { ["outcome"] = "combat_obstructed",
                ["reason"] = "attack_stance_unreached", ["npc"] = who, ["navigation"] = approach };
        }
        int hpBefore = 0;
        var startFight = await NativeAgent.OnMain(() =>
        {
            if (!Valid()) return false;
            if (!AgentPermissions.Attack) throw new InvalidOperationException("玩家禁止自动攻击。");
            hpBefore = Main.npc[who].life;
            FightCoordinator.StartAction(40, target: Main.npc[who]);
            return true;
        }, token);
        if (!startFight) return new JsonObject { ["error"] = "target_changed" };
        JsonObject CombatState()
        {
            var player = Main.LocalPlayer;
            bool present = Valid();
            var target = present ? Main.npc[who].Center / 16f : default;
            bool clear = present && Collision.CanHitLine(player.Center, 4, 4, Main.npc[who].Center, 4, 4);
            return new JsonObject { ["target_present"] = present, ["hp_before"] = hpBefore,
                ["hp_after"] = present ? Main.npc[who].life : 0, ["self_dead"] = player.dead,
                ["no_actionable_target"] = FightCoordinator.EndedWithoutTarget,
                ["clear_line"] = clear,
                ["line_lost_after_target_moved"] = present && !clear && candidate["clear_line"]?.GetValue<bool>() == true
                    && ((int)target.X != candidate["x"].GetValue<int>() || (int)target.Y != candidate["y"].GetValue<int>()),
                ["requires_clear_line"] = FightCoordinator.NeedsClearLine(player.HeldItem),
                ["weapon_type"] = player.HeldItem.type,
                ["target_x"] = present ? target.X : null,
                ["target_y"] = present ? target.Y : null };
        }
        JsonObject TerminalCombatState() => !Valid() || Main.LocalPlayer.dead || FightCoordinator.EndedWithoutTarget ? CombatState() : null;
        var reaction = new JsonObject { ["tool"] = "fight", ["owner_tool"] = "gather",
            ["args"] = new JsonObject { ["npc"] = who, ["npc_type"] = candidate["npc_type"].DeepClone() } };
        int blockedSamples = 0, previousHp = hpBefore;
        const int sampleIntervalMs = 250;
        JsonObject combat = null;
        try
        {
            for (int i = 0; i < 32; i++)
            {
                long sampleStart = Stopwatch.GetTimestamp();
                do
                    combat = await NativeAgent.OnNextUpdate(TerminalCombatState, token);
                while (combat == null && Stopwatch.GetElapsedTime(sampleStart).TotalMilliseconds < sampleIntervalMs);
                if (combat == null)
                {
                    await AgentTools.ReactAtBoundary(token, context: reaction);
                    combat = await NativeAgent.OnMain(CombatState, token);
                }
                if (!combat["target_present"].GetValue<bool>() || combat["self_dead"].GetValue<bool>()) break;
                int hp = combat["hp_after"].GetValue<int>();
                if (combat["no_actionable_target"].GetValue<bool>())
                {
                    combat["outcome"] = combat["clear_line"].GetValue<bool>() ? "combat_no_progress" : "combat_obstructed";
                    return combat;
                }
                blockedSamples = !combat["clear_line"].GetValue<bool>() && combat["requires_clear_line"].GetValue<bool>()
                    && hp >= previousHp ? blockedSamples + 1 : 0;
                previousHp = hp;
                if (blockedSamples >= 8)
                {
                    combat["outcome"] = "combat_obstructed";
                    combat["blocked_samples"] = blockedSamples;
                    combat["sample_interval_ms"] = sampleIntervalMs;
                    return combat;
                }
            }
            return combat;
        }
        finally { if (!token.IsCancellationRequested) await NativeAgent.OnMain(() => { FightCoordinator.Stop(); return true; }, token); }
    }

    static bool ControlAllowsStance(int x, int y, Player player)
    {
        var position = new Microsoft.Xna.Framework.Vector2(x * 16 + 8 - player.width / 2f, (y + 1) * 16 - player.height);
        return AgentTools.Control.CheckAt(ControlBehavior.Navigation, x, y) == null
            && VanillaContactRegion.SafeBody(position, player.width, player.height)
            && !TerrainInspection.BurnsOnContact(player, x, y + 1);
    }

    public Task Stop(CancellationToken token) => NativeAgent.OnMain(() =>
    { RecedingNav.Stop(); ItemUseCoordinator.Stop(); FightCoordinator.Stop(); return true; }, token);
}
