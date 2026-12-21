using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace TerraBlind;

public sealed class HostedWorldStore : ModSystem
{
    internal const string RemovedDrop = "TerraBlindBotRemoved";
    static string Characters => Path.Combine(Main.SavePath, "TerraBlindAgent", "characters");
    internal static string CharacterFolder(string id) => Path.Combine(Characters, Guid.ParseExact(id, "N").ToString("N"));
    static string CharacterFile(string id) => Path.Combine(CharacterFolder(id), "character.dat");

    internal static void Store(string id, TagCompound data)
    {
        string path = CharacterFile(id);
        Directory.CreateDirectory(CharacterFolder(id));
        using (var stream = File.Create(path + ".tmp")) TagIO.ToStream(data, stream);
        File.Move(path + ".tmp", path, true);
    }

    internal static TagCompound ReadCharacter(string id)
    {
        string path = CharacterFile(id);
        if (!File.Exists(path)) return null;
        using var stream = File.OpenRead(path);
        var data = TagIO.FromStream(stream);
        if (data.GetString("id") != id) throw new InvalidDataException("Bot identity mismatch");
        return data;
    }

    internal static List<(string Id, Player Preview)> Available()
    {
        var result = new List<(string Id, Player Preview)>();
        if (!Directory.Exists(Characters)) return result;
        foreach (var folder in Directory.EnumerateDirectories(Characters).OrderByDescending(Directory.GetLastWriteTimeUtc))
        {
            string id = Path.GetFileName(folder);
            if (!Guid.TryParseExact(id, "N", out _) || HostedBot.GetPlayer(id) != null) continue;
            try
            {
                var data = ReadCharacter(id);
                if (data != null && !data.GetBool("deleted") && LoadPlayer(data) is { } preview)
                {
                    preview.dead = false;
                    result.Add((id, preview));
                }
            }
            catch (Exception error) { DiagLog.Write($"[bot] cannot list {id}: {error.Message}"); }
        }
        return result;
    }

    internal static void DeleteCharacter(string id)
    {
        if (HostedBot.GetPlayer(id) != null) throw new InvalidOperationException("Bot is active");
        Store(id, new TagCompound { ["id"] = id, ["deleted"] = true });
        File.Delete(Path.Combine(CharacterFolder(id), "companion.json"));
    }
    static readonly HashSet<Item> drops = new(ReferenceEqualityComparer.Instance);
    static readonly Func<Player, TagCompound> SaveModPlayer = typeof(Player).Assembly.GetType("Terraria.ModLoader.IO.PlayerIO", throwOnError: true)
        .GetMethod("SaveData", BindingFlags.Static | BindingFlags.NonPublic, null, new[] { typeof(Player) }, null)
        .CreateDelegate<Func<Player, TagCompound>>();
    TagCompound pending;
    string pendingEnemyObservations;
    bool restored;

    public override void LoadWorldData(TagCompound tag)
    {
        pending = tag.GetCompound("roster");
        pendingEnemyObservations = tag.GetString("enemy_observations");
        restored = false;
    }

    public override void OnWorldUnload()
    {
        pending = null;
        pendingEnemyObservations = null;
        AgentTools.RestoreEnemyObservations("");
        restored = false;
        drops.Clear();
    }

    public override void PostUpdateEverything()
    {
        if (restored || pending == null || Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu || !Main.LocalPlayer.active) return;
        restored = true;
        AgentTools.RestoreEnemyObservations(pendingEnemyObservations);
        pendingEnemyObservations = null;
        HostedBot.RestoreRoster(pending);
        pending["drops"] = RestoreDrops(pending.GetList<TagCompound>("drops"));
        NativeAgent.RestoreHostedWork(pending.GetString("work"));
        pending.Remove("work");
        if (pending.GetList<TagCompound>("bots").Count == 0 && pending.GetList<TagCompound>("drops").Count == 0) pending = null;
    }

    public override void SaveWorldData(TagCompound tag)
    {
        string observations = pendingEnemyObservations ?? AgentTools.SaveEnemyObservations();
        if (!string.IsNullOrEmpty(observations)) tag["enemy_observations"] = observations;
        if (HostedBot.Player == null && drops.Count == 0 && pending is not { Count: > 0 }) return;
        if (Main.netMode != NetmodeID.SinglePlayer || Main.dedServ)
        {
            if (pending?.Count > 0) tag["roster"] = pending;
            return;
        }
        if (Terraria.Program.IsMainThread) tag["roster"] = Snapshot();
        else
        {
            var captured = new TaskCompletionSource<TagCompound>(TaskCreationOptions.RunContinuationsAsynchronously);
            Main.QueueMainThreadAction(() =>
            {
                try { captured.SetResult(Snapshot()); }
                catch (Exception error) { captured.SetException(error); }
            });
            tag["roster"] = captured.Task.GetAwaiter().GetResult();
        }
    }

    TagCompound Snapshot()
    {
        var roster = HostedBot.SaveRoster();
        if (pending != null)
            roster["bots"] = roster.GetList<TagCompound>("bots").Concat(pending.GetList<TagCompound>("bots")).ToList();
        var live = Main.item.Take(Main.maxItems).Where(item => item.active && !item.IsAir && drops.Contains(item)).ToArray();
        drops.IntersectWith(live);
        roster["drops"] = live.Select(item => new TagCompound
        {
            ["item"] = ItemIO.Save(item), ["x"] = item.position.X, ["y"] = item.position.Y, ["grab_delay"] = item.noGrabDelay
        }).Concat(pending?.GetList<TagCompound>("drops") ?? Array.Empty<TagCompound>()).ToList();
        roster["work"] = pending?.ContainsKey("work") == true ? pending.GetString("work") : NativeAgent.SaveHostedWork();
        return roster;
    }

    static List<TagCompound> RestoreDrops(IList<TagCompound> saved)
    {
        int free = Main.item.Take(Main.maxItems).Count(item => !item.active);
        var deferred = new List<TagCompound>();
        foreach (var record in saved)
        {
            if (free == 0) { deferred.Add(record); continue; }
            var item = ItemIO.Load(record.GetCompound("item"));
            if (item.IsAir) continue;
            var position = new Vector2(record.GetFloat("x"), record.GetFloat("y"));
            int slot = Item.NewItem(new EntitySource_Misc(RemovedDrop), position, Vector2.Zero, item);
            if (slot >= Main.maxItems) { deferred.Add(record); continue; }
            var spawned = Main.item[slot];
            spawned.position = position;
            spawned.velocity = Vector2.Zero;
            spawned.noGrabDelay = record.GetInt("grab_delay");
            free--;
        }
        return deferred;
    }

    internal static bool IsRemovedDrop(Item item) => drops.Contains(item);

    internal static void TrackDrop(Item item)
    {
        if (drops.Count >= Main.maxItems) drops.IntersectWith(Main.item.Take(Main.maxItems).Where(i => i.active));
        drops.Add(item);
    }

    internal static void SavePlayer(Player player, TagCompound tag)
    {
        var file = new PlayerFileData(player.name + ".plr", false)
        {
            Player = player, Metadata = FileMetadata.FromCurrentSettings(FileType.Player)
        };
        var cursorMirror = player.inventory[58];
        var research = Main.CreativeMenu.GetItemByIndex(0);
        player.inventory[58] = new Item();
        Main.CreativeMenu.SetItembyIndex(new Item(), 0);
        try
        {
            PlayerLoader.PreSavePlayer(player);
            try { tag["player"] = Player.SavePlayerFile_Vanilla(file); }
            finally { PlayerLoader.PostSavePlayer(player); }
            using var stream = new MemoryStream();
            TagIO.ToStream(SaveModPlayer(player), stream);
            tag["mod_player"] = stream.ToArray();
            tag["cursor"] = ItemIO.Save(Main.mouseItem);
            tag["guide"] = ItemIO.Save(Main.guideItem);
            tag["reforge"] = ItemIO.Save(Main.reforgeItem);
            tag["trash"] = ItemIO.Save(player.trashItem);
        }
        finally
        {
            player.inventory[58] = cursorMirror;
            Main.CreativeMenu.SetItembyIndex(research, 0);
        }
        tag["x"] = player.position.X;
        tag["y"] = player.position.Y;
        tag["life"] = player.statLife;
        tag["mana"] = player.statMana;
        tag["direction"] = player.direction;
        tag["selected"] = player.selectedItem < 10 ? player.selectedItem : player.oldSelectItem;
        tag["team"] = player.team;
        tag["hostile"] = player.hostile;
    }

    internal static Player LoadPlayer(TagCompound tag)
    {
        var local = Main.LocalPlayer;
        // Vanilla deserialization also copies the loaded colors to the active local player.
        var colors = (local.hairColor, local.skinColor, local.eyeColor, local.shirtColor,
            local.underShirtColor, local.pantsColor, local.shoeColor);
        PlayerFileData file;
        try
        {
            file = Player.LoadPlayerFromStream(new PlayerFileData("TerraBlind Bot.plr", false),
                tag.GetByteArray("player"), tag.GetByteArray("mod_player"));
        }
        finally
        {
            (local.hairColor, local.skinColor, local.eyeColor, local.shirtColor,
                local.underShirtColor, local.pantsColor, local.shoeColor) = colors;
        }
        var player = file.Player;
        if (player.loadStatus != 0) return null;
        var position = new Vector2(tag.GetFloat("x"), tag.GetFloat("y"));
        var tile = (position + new Vector2(player.width, player.height)).ToTileCoordinates();
        if (!WorldGen.InWorld(tile.X, tile.Y, 2) || position.X < 16 || position.Y < 16
            || !player.dead && Collision.SolidCollision(position, player.width, player.height))
            position = new Vector2(Main.spawnTileX * 16 + 8 - player.width / 2, Main.spawnTileY * 16 - player.height);
        player.position = position;
        player.fallStart = player.fallStart2 = (int)(position.Y / 16);
        player.FindSpawn();
        player.statLife = tag.GetInt("life");
        player.statMana = tag.GetInt("mana");
        player.direction = tag.GetInt("direction") == -1 ? -1 : 1;
        player.selectedItem = Math.Clamp(tag.GetInt("selected"), 0, 9);
        player.team = tag.GetInt("team");
        player.hostile = tag.GetBool("hostile");
        player.trashItem = ItemIO.Load(tag.GetCompound("trash"));
        return player;
    }
}

public sealed class HostedRemovedLoot : GlobalItem
{
    public override void OnSpawn(Item item, IEntitySource source)
    {
        if (Main.netMode == NetmodeID.SinglePlayer && source?.Context == HostedWorldStore.RemovedDrop)
            HostedWorldStore.TrackDrop(item);
    }

    public override bool CanStackInWorld(Item destination, Item source)
        => HostedWorldStore.IsRemovedDrop(destination) == HostedWorldStore.IsRemovedDrop(source);
}
