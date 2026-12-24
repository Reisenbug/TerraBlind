using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.Map;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace TerraBlind;

internal sealed record OpportunityCandidate(string Id, string Kind, int X, int Y, string Name, int? RouteCost,
    bool InReach, int? TileType, int? ItemType, int Quantity, (int X, int Y)? Approach, bool Locked = false,
    int? EntityIndex = null, int? FrameX = null, int? FrameY = null, string BlockedReason = null,
    bool RequiresExcavation = false, Rectangle? Footprint = null)
{
    internal bool Hazard => Kind == "hazard";
    internal string Reachability => InReach ? "in_reach" : RequiresExcavation ? "excavation_route_estimate"
        : RouteCost.HasValue ? "open_route_estimate" : "no_route_estimate";
}

internal static class OpportunitySurvey
{
    const int TravelBudget = 32;
    const int RefreshTicks = 24;
    static ulong? lastScan;

    internal static bool TryBegin(ulong now, ref ulong due)
    {
        if (due == 0) due = now;
        if (now < due) return false;
        // Share the main thread across actors. Bound deferral even if more actors than ticks are due.
        if (lastScan == now && now - due < RefreshTicks) return false;
        lastScan = now;
        due = now + RefreshTicks;
        return true;
    }

    static readonly ConditionalWeakTable<Player, Cache> surveys = new();
    static readonly Point[] Neighbors = { new(1, 0), new(0, 1), new(-1, 0), new(0, -1) };
    static readonly int[] ExposedGemTypes = { ItemID.Amethyst, ItemID.Topaz, ItemID.Sapphire,
        ItemID.Emerald, ItemID.Ruby, ItemID.Diamond, ItemID.Amber };

    sealed class Cache
    {
        internal int World;
        internal ulong Tick;
        internal IReadOnlyList<OpportunityCandidate> Candidates;
        internal (int world, (int, int) origin, (int, float) tool, int terrain) RouteKey;
        internal ulong RouteTick;
        internal Dictionary<(int x, int y), (int junction, int cost)> Open, Excavated;
    }

    internal static IReadOnlyList<OpportunityCandidate> Read(Player player)
    {
        if (player == null || !player.active || player.dead || Main.gameMenu) return Array.Empty<OpportunityCandidate>();
        var cache = surveys.GetValue(player, _ => new Cache());
        ulong now = Main.GameUpdateCount;
        if (cache.Candidates != null && cache.World == Main.worldID && now >= cache.Tick && now - cache.Tick < RefreshTicks)
            return cache.Candidates;
        cache.World = Main.worldID;
        cache.Tick = now;
        return cache.Candidates = Scan(player, cache);
    }

    static int TerrainStamp((int x, int y) origin)
    {
        var stamp = new HashCode();
        const int radius = TravelBudget * 2;
        int right = Math.Min(origin.x + radius, Main.maxTilesX - 1);
        int bottom = Math.Min(origin.y + radius, Main.maxTilesY - 1);
        for (int x = Math.Max(0, origin.x - radius); x <= right; x++)
        for (int y = Math.Max(0, origin.y - radius); y <= bottom; y++)
        {
            var tile = Main.tile[x, y];
            int block = tile.HasUnactuatedTile ? 1 + (tile.TileType << 5) + ((int)tile.Slope << 1) + (tile.IsHalfBlock ? 1 : 0) : 0;
            stamp.Add(block);
            stamp.Add((tile.WallType << 16) | (tile.LiquidType << 8) | tile.LiquidAmount);
        }
        return stamp.ToHashCode();
    }

    static IReadOnlyList<OpportunityCandidate> Scan(Player player, Cache cache)
    {
        var origin = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
        var tool = MazeWand.ReadMiningTool();
        bool reusable = AgentTools.FollowingHuman && !AgentTools.Control.HasSpatial(ControlBehavior.Navigation)
            && !AgentTools.Control.HasSpatial(ControlBehavior.Mining);
        var key = (cache.World, origin, tool, reusable ? TerrainStamp(origin) : 0);
        if (!reusable || cache.RouteKey != key || cache.Tick - cache.RouteTick >= RefreshTicks * 6)
        {
            cache.RouteKey = key;
            cache.RouteTick = cache.Tick;
            cache.Open = cache.Excavated = null;
        }
        var stands = cache.Open ??= MazeWand.OpenResourceApproaches(new[] { origin }, MazeWand.FlatTripH(TravelBudget));
        var pick = AgentTools.MiningTool(player);
        Dictionary<(int x, int y), (int junction, int cost)> ExcavationStands()
            => cache.Excavated ??= MazeWand.ExcavatedResourceApproaches(origin, MazeWand.FlatTripH(TravelBudget * 2), tool);
        int rx = Math.Max(TravelBudget, Main.screenWidth / 32);
        int ry = Math.Max(TravelBudget, Main.screenHeight / 32);
        int left = origin.Item1 - rx, right = origin.Item1 + rx;
        int top = origin.Item2 - ry, bottom = origin.Item2 + ry;
        foreach (var point in stands.Keys)
        {
            left = Math.Min(left, point.x - Player.tileRangeX - 1);
            right = Math.Max(right, point.x + Player.tileRangeX);
            top = Math.Min(top, point.y - Player.tileRangeY - 3);
            bottom = Math.Max(bottom, point.y + Player.tileRangeY);
        }
        left = Math.Max(4, left); right = Math.Min(Main.maxTilesX - 5, right);
        top = Math.Max(4, top); bottom = Math.Min(Main.maxTilesY - 5, bottom);

        var result = new List<OpportunityCandidate>();
        foreach (var chest in Main.chest)
        {
            if (chest == null || !Contains(chest.x, chest.y) || chest.item.All(item => item.IsAir)) continue;
            var tile = Main.tile[chest.x, chest.y];
            if (!tile.HasTile) continue;
            bool inReach = Reach.CanInteract(player, chest.x, chest.y);
            bool locked = Chest.IsLocked(chest.x, chest.y);
            string blocked = TreasureGrab.TrapConnected(chest.x, chest.y) ? "trapped_chest"
                : locked ? "locked" : AgentTools.Control.InHousing(chest.x, chest.y) ? "protected_location" : null;
            var access = inReach ? (Cost: (int?)0, Stand: ((int X, int Y)?)origin) : ChestApproach(chest, stands);
            bool digging = !access.Cost.HasValue && pick != null && blocked == null;
            if (digging) access = ChestApproach(chest, ExcavationStands());
            result.Add(new($"chest:{chest.x}:{chest.y}", "chest", chest.x, chest.y,
                TileName(chest.x, chest.y, tile.TileType), access.Cost, inReach, tile.TileType, null,
                1, access.Stand, Locked: locked, FrameX: tile.TileFrameX, FrameY: tile.TileFrameY, BlockedReason: blocked,
                RequiresExcavation: digging && access.Cost.HasValue, Footprint: ObjectFootprint(chest.x, chest.y, tile)));
        }

        for (int index = 0; index < Main.maxItems; index++)
        {
            var item = Main.item[index];
            if (!item.active || item.IsAir) continue;
            int x = (int)(item.Center.X / 16), y = (int)(item.Center.Y / 16);
            if (!Contains(x, y)) continue;
            bool inReach = GameGather.InGrabRange(player, item);
            var approach = inReach ? (origin.Item1, origin.Item2, 0) : GameGather.PickupStand(player, item, stands);
            string blocked = player.ItemSpace(item).CanTakeItem ? null : "inventory_full";
            result.Add(new($"drop:{index}:{item.type}", "drop", x, y, item.Name, approach?.Item3,
                inReach, null, item.type, item.stack, approach is { } a ? (a.Item1, a.Item2) : null,
                EntityIndex: index, BlockedReason: blocked));
        }

        var visited = new HashSet<Point>();
        for (int x = left; x <= right; x++)
        for (int y = top; y <= bottom; y++)
        {
            var tile = Main.tile[x, y];
            if (!tile.HasUnactuatedTile || !Describe(x, y, tile, out string kind, out int? itemType)) continue;
            bool group = !Main.tileFrameImportant[tile.TileType] && (kind == "gem" || TileID.Sets.Ore[tile.TileType]);
            var footprint = group ? null : ObjectFootprint(x, y, tile);
            var point = footprint?.Location ?? new Point(x, y);
            if (!visited.Add(point)) continue;
            var cells = new List<Point> { new(x, y) };
            if (group)
            {
                for (int i = 0; i < cells.Count; i++)
                    foreach (var offset in Neighbors)
                    {
                        var next = cells[i] + offset;
                        if (!Contains(next.X, next.Y) || visited.Contains(next)) continue;
                        var sibling = Main.tile[next.X, next.Y];
                        if (sibling.HasUnactuatedTile && sibling.TileType == tile.TileType && visited.Add(next))
                            cells.Add(next);
                    }
            }
            else if (footprint is { } bounds)
            {
                for (int column = bounds.Left; column < bounds.Right; column++)
                for (int row = bounds.Top; row < bounds.Bottom; row++)
                {
                    if (column == x && row == y || !WorldGen.InWorld(column, row)) continue;
                    var member = Main.tile[column, row];
                    if (member.HasUnactuatedTile && member.TileType == tile.TileType
                        && ObjectFootprint(column, row, member) == bounds
                        && Describe(column, row, member, out var memberKind, out var memberItem)
                        && memberKind == kind && memberItem == itemType)
                        cells.Add(new Point(column, row));
                }
            }

            int? bestCost = null;
            Point target = cells[0];
            (int X, int Y)? approach = null;
            bool inReach = false;
            bool requiresExcavation = false;
            foreach (var member in cells)
            {
                var access = FindApproach(member, kind == "hazard", stands);
                bool digging = !access.Cost.HasValue && (group || itemType.HasValue) && pick != null
                    && !AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, member.X, member.Y);
                if (digging) access = FindApproach(member, false, ExcavationStands());
                if (access.Cost is not { } cost || bestCost is { } best && best <= cost) continue;
                (target, bestCost, approach, inReach) = (member, cost, access.Stand, access.InReach);
                requiresExcavation = digging;
            }
            var targetTile = Main.tile[target.X, target.Y];
            string name = itemType is { } known ? Lang.GetItemNameValue(known) : TileName(target.X, target.Y, tile.TileType);
            string blocked = AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, target.X, target.Y)
                ? "protected_location" : pick == null && kind is ("gem" or "life_crystal" or "resource") ? "no_pickaxe" : null;
            result.Add(new($"{kind}:{tile.TileType}:{point.X}:{point.Y}", kind, target.X, target.Y, name,
                bestCost, inReach, tile.TileType, itemType, group ? cells.Count : 1, approach,
                FrameX: targetTile.TileFrameX, FrameY: targetTile.TileFrameY, BlockedReason: blocked,
                RequiresExcavation: requiresExcavation, Footprint: footprint));
        }
        return result;

        bool Contains(int x, int y) => x >= left && x <= right && y >= top && y <= bottom;

        Vector2 StandCenter(int x, int y) => new(x * 16 + 8, (y + 1) * 16 - player.height / 2f);

        (int? Cost, (int X, int Y)? Stand) ChestApproach(Chest chest,
            Dictionary<(int x, int y), (int junction, int cost)> field)
        {
            int bestCost = int.MaxValue;
            (int X, int Y)? best = null;
            var target = new Vector2(chest.x * 16 + 16, chest.y * 16 + 16);
            for (int sx = chest.x - Player.tileRangeX; sx <= chest.x + Player.tileRangeX + 1; sx++)
            for (int cy = chest.y - Player.tileRangeY; cy <= chest.y + Player.tileRangeY + 1; cy++)
            {
                int sy = (int)MathF.Ceiling(cy + .5f + player.height / 32f) - 1;
                if (!field.TryGetValue((sx, sy), out var route) || route.cost == 0 || route.cost >= bestCost) continue;
                if (!Collision.CanHitLine(StandCenter(sx, sy), 1, 1, target, 1, 1)) continue;
                bestCost = route.cost;
                best = (sx, sy);
            }
            return (best.HasValue ? bestCost : null, best);
        }

        (int? Cost, (int X, int Y)? Stand, bool InReach) FindApproach(Point target, bool hazard,
            Dictionary<(int x, int y), (int junction, int cost)> field)
        {
            Vector2 targetCenter = new(target.X * 16 + 8, target.Y * 16 + 8);
            if (!hazard && AgentTools.CanCollect(player, target.X, target.Y, pick)) return (0, origin, true);

            int reachX = Math.Max(0, Player.tileRangeX + (pick?.tileBoost ?? 0));
            int reachY = Math.Max(0, Player.tileRangeY + (pick?.tileBoost ?? 0));
            int bestCost = int.MaxValue;
            (int X, int Y)? best = null;
            for (int sx = target.X - reachX - 1; sx <= target.X + reachX + 1; sx++)
            for (int sy = target.Y - reachY; sy <= target.Y + reachY + 3; sy++)
            {
                if (!field.TryGetValue((sx, sy), out var route) || route.cost >= bestCost) continue;
                Vector2 center = StandCenter(sx, sy);
                if (Math.Abs(center.X - targetCenter.X) > reachX * 16
                    || Math.Abs(center.Y - targetCenter.Y) > reachY * 16
                    || !AgentTools.CrystalSight(center, target.X, target.Y)) continue;
                bestCost = route.cost;
                best = (sx, sy);
            }
            return (best.HasValue ? bestCost : null, best, false);
        }
    }

    static Rectangle? ObjectFootprint(int x, int y, Tile tile)
    {
        if (!Main.tileFrameImportant[tile.TileType]) return null;
        if (TileObjectData.GetTileData(tile) is { } data)
        {
            if (data.Width == 1 && data.Height == 1) return null;
            var anchor = TileObjectData.TopLeft(x, y);
            return new Rectangle(anchor.X, anchor.Y, data.Width, data.Height);
        }
        if (tile.TileType is TileID.Pots or TileID.PotsSuspended)
            return new Rectangle(x - tile.TileFrameX / 18 % 2, y - tile.TileFrameY / 18 % 2, 2, 2);
        if (tile.TileType == TileID.SmallPiles && tile.TileFrameY == 18)
            return new Rectangle(x - tile.TileFrameX / 18 % 2, y, 2, 1);
        return null;
    }

    static string TileName(int x, int y, int type)
    {
        string name = Main.dedServ ? null : Lang.GetMapObjectName(MapHelper.CreateMapTile(x, y, 255).Type);
        return string.IsNullOrWhiteSpace(name) ? TileID.Search.GetName(type) ?? $"Tile {type}" : name;
    }

    static bool Describe(int x, int y, Tile tile, out string kind, out int? itemType)
    {
        int type = tile.TileType;
        // WorldGen.Check2x1 identifies coin and gem stashes by their SmallPiles sprite frames.
        int stashStyle = type == TileID.SmallPiles && tile.TileFrameY == 18 ? tile.TileFrameX / 36 : -1;
        itemType = type switch
        {
            TileID.Heart => ItemID.LifeCrystal, TileID.LifeFruit => ItemID.LifeFruit,
            TileID.JunglePlants when tile.TileFrameX == 144 => ItemID.JungleSpores,
            TileID.Amethyst => ItemID.Amethyst, TileID.Topaz => ItemID.Topaz, TileID.Sapphire => ItemID.Sapphire,
            TileID.Emerald => ItemID.Emerald, TileID.Ruby => ItemID.Ruby, TileID.Diamond => ItemID.Diamond,
            TileID.AmberStoneBlock => ItemID.Amber,
            TileID.CopperCoinPile => ItemID.CopperCoin, TileID.SilverCoinPile => ItemID.SilverCoin,
            TileID.GoldCoinPile => ItemID.GoldCoin, TileID.PlatinumCoinPile => ItemID.PlatinumCoin,
            TileID.SmallPiles => stashStyle switch
            {
                16 => ItemID.CopperCoin, 17 => ItemID.SilverCoin, 18 => ItemID.GoldCoin,
                >= 19 and <= 24 => ExposedGemTypes[stashStyle - 19], _ => null
            },
            _ => null
        };
        kind = type switch
        {
            TileID.Heart => "life_crystal",
            TileID.JunglePlants when itemType == ItemID.JungleSpores => "resource",
            TileID.Amethyst or TileID.Topaz or TileID.Sapphire or TileID.Emerald or TileID.Ruby
                or TileID.Diamond or TileID.ExposedGems or TileID.AmberStoneBlock => "gem",
            TileID.Pots or TileID.PotsSuspended => "pot",
            TileID.CopperCoinPile or TileID.SilverCoinPile or TileID.GoldCoinPile or TileID.PlatinumCoinPile => "coin",
            TileID.SmallPiles when stashStyle is >= 16 and <= 18 => "coin",
            TileID.SmallPiles when stashStyle is >= 19 and <= 24 => "gem",
            TileID.Statues or TileID.MushroomStatue => "statue",
            TileID.Traps or TileID.WeightedPressurePlate or TileID.ProjectilePressurePad or TileID.LandMine
                or TileID.Explosives or TileID.Boulder or TileID.BouncyBoulder or TileID.LifeCrystalBoulder
                or TileID.RollingCactus or TileID.GeyserTrap or TileID.FakeContainers or TileID.FakeContainers2 => "hazard",
            _ when TileID.Sets.PressurePlate[type] != -1 || TileID.Sets.TouchDamageImmediate[type] > 0 => "hazard",
            _ when TileID.Sets.BasicChest[type] || TileID.Sets.BasicDresser[type] => null,
            _ when TileID.Sets.Ore[type] || Main.tileSpelunker[type]
                || type >= TileID.Count && Main.IsTileSpelunkable(x, y) => "resource",
            _ => null
        };
        if (type == TileID.ExposedGems && tile.TileFrameX >= 0
            && tile.TileFrameX / 18 is var gemStyle && (uint)gemStyle < ExposedGemTypes.Length)
            itemType = ExposedGemTypes[gemStyle];
        if (itemType == null && kind == "resource" && type >= TileID.Count)
        {
            int drop = TileLoader.GetItemDropFromTypeAndStyle(type, TileObjectData.GetTileStyle(tile));
            if (drop > 0) itemType = drop;
        }
        return kind != null;
    }
}
