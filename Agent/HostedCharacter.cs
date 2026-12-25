using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;
using Terraria.ModLoader.IO;

namespace TerraBlind;

public sealed class HostedCharacter : ModPlayer
{
    internal string Id;

    public override void SaveData(TagCompound tag)
    {
        if (Id == null) return;
        tag["id"] = Id;
        if (!Player.trashItem.IsAir) tag["trash"] = ItemIO.Save(Player.trashItem);
    }

    public override void LoadData(TagCompound tag)
    {
        if (Guid.TryParseExact(tag.GetString("id"), "N", out var id)) Id = id.ToString("N");
        if (tag.ContainsKey("trash")) Player.trashItem = ItemIO.Load(tag.GetCompound("trash"));
    }
}

public sealed partial class HostedWorldStore
{
    static readonly Dictionary<string, PlayerFileData> files = new();

    public override void Load()
    {
        if (!Main.dedServ) On_Main.LoadPlayers += LoadPlayers;
    }

    public override void Unload()
    {
        if (!Main.dedServ) On_Main.LoadPlayers -= LoadPlayers;
        files.Clear();
    }

    static void LoadPlayers(On_Main.orig_LoadPlayers orig)
    {
        if (!Main.gameMenu)
        {
            orig();
            return;
        }
        files.Clear();
        if (Directory.Exists(Characters))
        {
            foreach (var folder in Directory.EnumerateDirectories(Characters))
            {
                string id = Path.GetFileName(folder);
                if (!Guid.TryParseExact(id, "N", out _)) continue;
                try { Migrate(id); }
                catch (Exception e) { DiagLog.Write($"[bot] cannot migrate {id}: {e}"); }
            }
        }
        orig();
        foreach (var file in Main.PlayerList)
        {
            if (!ValidFile(file)) continue;
            string id = file.Player.GetModPlayer<HostedCharacter>().Id ?? Guid.NewGuid().ToString("N");
            files.TryAdd(id, file);
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.Method, Name = "get_ModSaveErrors")]
    static extern Dictionary<string, string> SaveErrors(Player player);

    static bool ValidFile(PlayerFileData file) => !file.IsCloudSave && file.Player is { loadStatus: 0 }
        && file.customDataFail == null && SaveErrors(file.Player).Count == 0;

    static void Migrate(string id)
    {
        string marker = CharacterFile(id) + ".migrated";
        if (File.Exists(marker)) return;
        var data = ReadLegacy(id);
        if (data == null || data.GetBool("deleted")) return;
        var vanilla = data.GetByteArray("player");
        using var stream = new MemoryStream(data.GetByteArray("mod_player"));
        var mod = TagIO.FromStream(stream);
        var entries = mod.GetList<TagCompound>("modData").ToList();
        entries.Add(new TagCompound {
            ["mod"] = nameof(TerraBlind), ["name"] = nameof(HostedCharacter),
            ["data"] = new TagCompound { ["id"] = id, ["trash"] = data.GetCompound("trash") }
        });
        mod["modData"] = entries;
        var file = NewFile(data.GetString("name"));
        SaveCharacterFile(file, vanilla, mod);
        File.WriteAllText(marker, Path.GetFileName(file.Path));
    }

    static PlayerFileData NewFile(string name)
    {
        Directory.CreateDirectory(Main.PlayerPath);
        string path = Main.GetPlayerPathFromName(name, false);
        if (File.Exists(Path.ChangeExtension(path, ".tplr")) || File.Exists(path + ".bak")
            || File.Exists(Path.ChangeExtension(path, ".tplr.bak")) || Directory.Exists(Path.ChangeExtension(path, null)))
            path = Main.GetPlayerPathFromName(Guid.NewGuid().ToString("N"), false);
        return new PlayerFileData(path, false) { Metadata = FileMetadata.FromCurrentSettings(FileType.Player) };
    }

    static bool Eligible(PlayerFileData file)
    {
        var active = Main.ActivePlayerFileData;
        return !file.IsCloudSave && file.Player.difficulty != PlayerDifficultyID.Hardcore
            && (file.Player.difficulty == PlayerDifficultyID.Creative) == Main.GameModeInfo.IsJourneyMode
            && !string.Equals(file.Path, active.Path, StringComparison.OrdinalIgnoreCase)
            && (active.Player?.GetModPlayer<HostedCharacter>().Id is not { } id
                || file.Player.GetModPlayer<HostedCharacter>().Id != id)
            && File.Exists(file.Path);
    }

    internal static List<(string Id, Player Preview)> Available() => files
        .Where(entry => HostedBot.GetPlayer(entry.Key) == null && Eligible(entry.Value))
        .Select(entry => (entry.Key, entry.Value.Player)).ToList();

    internal static TagCompound ReadCharacter(string id)
        => files.ContainsKey(id) ? new TagCompound { ["id"] = id, ["native"] = true } : null;

    static PlayerFileData LoadCharacterFile(string id)
    {
        if (!files.TryGetValue(id, out var source) || !Eligible(source)) return null;
        var file = Player.LoadPlayer(source.Path, false);
        if (!ValidFile(file) || !Eligible(file)) return null;
        var identity = file.Player.GetModPlayer<HostedCharacter>();
        if (identity.Id != source.Player.GetModPlayer<HostedCharacter>().Id) return null;
        identity.Id = id;
        return file;
    }

    static PlayerFileData FileForSave(string id, Player player)
    {
        if (!files.TryGetValue(id, out var file))
            file = NewFile(player.name);
        else if (!Eligible(file))
            throw new InvalidOperationException("Character file is no longer available for saving.");
        player.GetModPlayer<HostedCharacter>().Id = id;
        file.Player = player;
        return file;
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticMethod, Name = "SavePlayerFile_Write")]
    static extern void WritePlayer(Player _, PlayerFileData file, byte[] vanilla, TagCompound mod);

    static void SaveCharacterFile(PlayerFileData file, byte[] vanilla, TagCompound mod)
    {
        if (mod.GetList<TagCompound>("modData").Any(record => record.ContainsKey("error")))
            throw new InvalidDataException("Cannot save a character with mod data errors.");
        WritePlayer(null, file, vanilla, mod);
    }
}
