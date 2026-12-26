using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

public class AgentTaskEvidence : GlobalNPC
{
    static readonly Dictionary<int, int> Kills = new();
    sealed class ChestEvidence
    {
        public readonly HashSet<(int X, int Y)> Looted = new(), Unlocked = new();
        public readonly Dictionary<(int X, int Y), (int World, Chest Chest)> Emptied = new();
        public ulong Revision;
    }

    static readonly HostedAgentState<ChestEvidence> chests = new();
    static ChestEvidence Chests => chests.For(NativeAgent.TaskActor);
    internal static ulong ChestRevision => Chests.Revision;
    internal static void NoteChestTransfer() => Chests.Revision++;
    internal static void Reset() { Kills.Clear(); Chests.Looted.Clear(); Chests.Unlocked.Clear(); Chests.Emptied.Clear(); Chests.Revision = 0; }

    internal sealed record ChestObservation(int X, int Y, bool Locked, Dictionary<int, int> Contents, Dictionary<int, int> Inventory,
        int World, Chest Source);
    static Dictionary<int, int> Counts(IEnumerable<Item> items) => items.Where(i => i != null && !i.IsAir)
        .GroupBy(i => i.type).ToDictionary(g => g.Key, g => g.Sum(i => i.stack));

    internal static ChestObservation ObserveChest(int x, int y)
    {
        var chest = Main.chest.FirstOrDefault(c => c != null && x >= c.x && x < c.x + 2 && y >= c.y && y < c.y + 2);
        return chest == null ? null : new ChestObservation(chest.x, chest.y, Chest.IsLocked(chest.x, chest.y), Counts(chest.item), Counts(Main.LocalPlayer.inventory),
            Main.worldID, chest);
    }

    internal static JsonObject PriorCollection(int x, int y)
    {
        if (Main.netMode != NetmodeID.SinglePlayer || Chests.Emptied.Count == 0) return null;
        var now = ObserveChest(x, y);
        if (now == null || now.Locked || now.Contents.Count != 0
            || !Chests.Emptied.TryGetValue((now.X, now.Y), out var prior)
            || now.World != prior.World || !ReferenceEquals(now.Source, prior.Chest)) return null;
        return new JsonObject { ["outcome"] = "done", ["reason"] = "already_collected",
            ["anchor"] = new JsonArray(now.X, now.Y), ["new_chest_loot_verified"] = false };
    }

    internal static bool VerifyChest(ChestObservation before)
    {
        if (before == null || Main.netMode != NetmodeID.SinglePlayer) return false;
        var after = ObserveChest(before.X, before.Y);
        if (after == null || before.World != after.World || !ReferenceEquals(before.Source, after.Source)) return false;
        bool transferred = before.Contents.Any(item => item.Value > after.Contents.GetValueOrDefault(item.Key)
            && after.Inventory.GetValueOrDefault(item.Key) > before.Inventory.GetValueOrDefault(item.Key));
        if (!transferred) return false;
        if (after.Contents.Count == 0) Chests.Emptied[(after.X, after.Y)] = (after.World, after.Source);
        NoteChestTransfer();
        if (!Chests.Looted.Add((before.X, before.Y))) return false;
        if (before.Locked && !after.Locked) Chests.Unlocked.Add((before.X, before.Y));
        if (AgentTools.FollowingHuman) NativeAgent.ReportSharedLoot(before, after);
        return true;
    }

    public override void OnKill(NPC npc)
    {
        if (Main.netMode == NetmodeID.SinglePlayer)
        {
            Kills[npc.type] = Kills.GetValueOrDefault(npc.type) + 1;
            if (!Config.I.AgentEnabled) return;
            NativeAgent.RunForTaskActors(() =>
            {
                if (AgentNetwork.CanAutomate && AgentTools.Watches.Subscribed("nearby_npc_killed")
                    && Microsoft.Xna.Framework.Vector2.Distance(npc.Center, Main.LocalPlayer.Center) / 16 <= AgentTools.Watches.Radius)
                    AgentTools.Watches.Emit("nearby_npc_killed", npc.type + ":" + Kills[npc.type], new JsonObject
                    { ["npc_type"] = npc.type, ["x"] = npc.Center.X / 16, ["y"] = npc.Center.Y / 16,
                        ["killer_verified"] = false, ["drops_verified"] = false });
            });
        }
    }

    internal static int Measure(JsonObject condition)
    {
        string kind = condition["kind"].GetValue<string>();
        int type = condition["type"]?.GetValue<int>() ?? 0;
        return kind switch
        {
            "permanent_health" => Main.LocalPlayer.statLifeMax,
            "position" or "biome" => Arrived(condition, Main.LocalPlayer,
                AgentTools.BoundLeader ?? AgentTools.DefenseLeader(Main.LocalPlayer)) ? 1 : 0,
            "tiles" => CountTiles(condition),
            "housing" => AgentTools.HousingCount(condition),
            "item" => Main.LocalPlayer.inventory.Where(item => item != null && !item.IsAir && item.type == type).Sum(item => item.stack),
            "equipped" => Enumerable.Range(0, 10).Where(slot => Main.LocalPlayer.IsItemSlotUnlockedAndUsable(slot)
                && Main.LocalPlayer.armor[slot].type == type).Sum(slot => Main.LocalPlayer.armor[slot].stack)
                + (Main.LocalPlayer.miscEquips[4].type == type ? Main.LocalPlayer.miscEquips[4].stack : 0),
            "npc_alive" => Main.npc.Count(npc => npc != null && npc.active && npc.life > 0 && npc.type == type),
            "npc_kills" when Main.netMode == NetmodeID.SinglePlayer => Kills.GetValueOrDefault(type),
            "npc_kills" => throw new InvalidOperationException("当前本次击杀证据仅支持单人游戏；联机需要服务器确认，不能用历史Boss进度代替。"),
            "chests_looted" when Main.netMode == NetmodeID.SinglePlayer => condition["initially_locked"]?.GetValue<bool>() == true
                ? Chests.Unlocked.Count : Chests.Looted.Count,
            "chests_looted" => throw new InvalidOperationException("开箱转移证据目前仅支持单人游戏。"),
            _ => throw new InvalidOperationException("未知完成条件。")
        };
    }

    static int CountTiles(JsonObject condition)
    {
        int x = condition["x"].GetValue<int>(), y = condition["y"].GetValue<int>();
        int width = condition["width"].GetValue<int>(), height = condition["height"].GetValue<int>(), type = condition["type"].GetValue<int>();
        if (!WorldGen.InWorld(x, y, 1) || (long)x + width >= Main.maxTilesX || (long)y + height >= Main.maxTilesY)
            throw new ArgumentException("施工验收区域需要位于世界内。");
        int count = 0;
        for (int tx = x; tx < x + width; tx++)
        for (int ty = y; ty < y + height; ty++)
        {
            var tile = Main.tile[tx, ty];
            if (type == -1 ? !tile.HasTile : tile.HasUnactuatedTile && tile.TileType == type) count++;
        }
        return count;
    }

    internal static bool Arrived(JsonObject condition, Player bot, Player leader)
    {
        bool Matches(Player player) => condition["kind"].ToString() == "position"
            ? AtPosition(condition, player) : AtBiome(condition, player);
        if (!Matches(bot)) return false;
        if (condition["together"]?.GetValue<bool>() != true) return true;
        return leader != null && leader != bot && Matches(leader)
            && Microsoft.Xna.Framework.Vector2.Distance(bot.Center, leader.Center) <= 12 * 16;
    }

    static bool AtBiome(JsonObject condition, Player p)
    {
        bool biome = condition["name"].ToString() switch
        {
            "jungle" => p.ZoneJungle,
            "desert" => p.ZoneDesert,
            "snow" => p.ZoneSnow,
            "ocean" => p.ZoneBeach,
            "dungeon" => p.ZoneDungeon,
            "corruption" => p.ZoneCorrupt,
            "crimson" => p.ZoneCrimson,
            "hallow" => p.ZoneHallow,
            _ => throw new InvalidOperationException("biome name需要jungle/desert/snow/ocean/dungeon/corruption/crimson/hallow。")
        };
        bool depth = condition["depth"]?.ToString() switch
        {
            null or "any" => true,
            "sky" => p.ZoneSkyHeight,
            "surface" => p.ZoneOverworldHeight,
            "below_surface" => p.ZoneDirtLayerHeight || p.ZoneRockLayerHeight,
            "underground" => p.ZoneDirtLayerHeight,
            "cavern" => p.ZoneRockLayerHeight,
            "underworld" => p.ZoneUnderworldHeight,
            _ => throw new InvalidOperationException("未知biome depth。")
        };
        return p.active && !p.dead && p.statLife > 0 && biome && depth;
    }

    static bool AtPosition(JsonObject condition, Player player)
    {
        int x = condition["x"].GetValue<int>(), y = condition["y"].GetValue<int>();
        if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY)
            throw new InvalidOperationException("position目标超出当前世界。");
        return PositionMatches(player, x, y, condition["radius"].GetValue<int>());
    }

    internal static bool PositionMatches(Player player, int x, int y, int radiusTiles)
    {
        float radius = radiusTiles * 16f;
        float dx = player.Center.X - (x + 0.5f) * 16f, dy = player.Center.Y - (y + 0.5f) * 16f;
        return player.active && !player.dead && player.statLife > 0 && dx * dx + dy * dy <= radius * radius;
    }
}
