using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Mono.Cecil;
using Mono.Cecil.Cil;
using MonoMod.Cil;
using ReLogic.Utilities;
using Terraria;
using Terraria.Audio;
using Terraria.Enums;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;
using Terraria.ModLoader.IO;
using Terraria.ObjectData;

namespace TerraBlind;

public sealed class HostedBot : ModSystem
{
    sealed class Actor(Player player, string sessionId)
    {
        public readonly Player Player = player;
        public readonly string SessionId = sessionId;
        public bool Swarm;
        public Item Cursor = new(), GuideItem = new(), ReforgeItem = new(), ResearchItem = new();
        public bool InventoryOpen;
        public bool PreserveSwingTileObjects;
        public bool PilotItemInput;
        public int BlackFade;
        public int AimX, AimY, TargetX, TargetY;
        public (bool Mouse, bool Gamepad, bool Showing, int X, int Y) SmartCursor;
        public CraftingView Crafting;
    }

    readonly record struct CraftingView(int[] Recipes, float[] Offsets, int Count, int Focus, bool Delayed)
    {
        public static CraftingView Capture() =>
            new(Main.availableRecipe, Main.availableRecipeY, Main.numAvailableRecipes, Main.focusRecipe, DelayedRecipeRefresh(null));

        public static CraftingView Empty(int size)
        {
            var offsets = new float[size];
            for (int index = 0; index < size; index++) offsets[index] = index * 65f;
            return new(new int[size], offsets, 0, 0, false);
        }

        public void Restore()
        {
            (Main.availableRecipe, Main.availableRecipeY, Main.numAvailableRecipes, Main.focusRecipe) =
                (Recipes, Offsets, Count, Focus);
            DelayedRecipeRefresh(null) = Delayed;
        }
    }

    [UnsafeAccessor(UnsafeAccessorKind.StaticField, Name = "_hasDelayedFindRecipes")]
    static extern ref bool DelayedRecipeRefresh(Recipe recipe);

    static readonly List<Actor> bots = new();
    static readonly Actor[] actorsBySlot = new Actor[Main.maxPlayers];
    static Actor viewer, drawnPilot;
    static bool piloting;
    static bool resolvingPvpHit;
    static Projectile updatingHostedProjectile;

    public static Player Player => bots.Count == 0 ? null : bots[0].Player;
    internal static IEnumerable<Player> Players => bots.Select(bot => bot.Player);
    internal static int Count => bots.Count;
    internal static Player At(int index) => bots[index].Player;
    internal static bool InventoryVisible => Piloting && Main.LocalPlayer != viewer.Player ? viewer.InventoryOpen : Main.playerInventory;
    internal static bool IsActor => Find(Main.LocalPlayer) != null;
    internal static bool IsHosted(Player player) => Find(player) != null;
    internal static bool IsSwarm(Player player) => Find(player)?.Swarm == true;
    public static bool Following => viewer != null;
    public static bool Piloting => piloting && Following;
    internal static Player ViewedPlayer => viewer?.Player;
    internal static bool IsPiloted(Player player) => Piloting && ViewedPlayer == player;
    internal static string SessionId => Identity(Main.LocalPlayer);
    internal static string Identity(Player player) => Find(player)?.SessionId;
    internal static Player GetPlayer(string identity) => bots.Find(bot => bot.SessionId == identity)?.Player;
    internal static Player GetPlayer(int slot) => FindSlot(slot)?.Player;
    internal static bool CanAssistHuman(Player bot, Player human)
    {
        if (Main.netMode != NetmodeID.SinglePlayer || !IsHosted(bot) || IsHosted(human) || IsPiloted(bot)
            || bot is not { active: true, dead: false, ghost: false }
            || human is not { active: true, dead: false, ghost: false }
            || Main.player[human.whoAmI] != human || bot.hostile && human.hostile && (bot.team == 0 || bot.team != human.team))
            return false;
        return true;
    }

    internal static bool CanJoinHuman(Player bot, Player human)
    {
        if (!CanAssistHuman(bot, human)) return false;
        var position = human.Bottom - new Vector2(bot.width / 2f, bot.height);
        return WorldGen.InWorld((int)(human.Center.X / 16), (int)(human.Center.Y / 16))
            && !Collision.SolidCollision(position, bot.width, bot.height)
            && !Collision.LavaCollision(position, bot.width, bot.height);
    }

    internal static bool JoinHuman(Player human)
    {
        var bot = Main.LocalPlayer;
        if (!CanJoinHuman(bot, human)) return false;
        var destination = human.Bottom;
        var start = bot.Bottom;
        bot.UnityTeleport(destination - new Vector2(bot.width / 2f, bot.height));
        bool arrived = Vector2.DistanceSquared(bot.Bottom, destination) <= 1;
        DiagLog.Write($"[bot-rendezvous] tick={Main.GameUpdateCount} actor={bot.whoAmI} from={start} target={destination} after={bot.Bottom} human={human.Bottom} arrived={arrived}");
        return arrived;
    }
    static Actor FindSlot(int slot) => (uint)slot < (uint)actorsBySlot.Length ? actorsBySlot[slot] : null;
    static Actor Find(Player player) => player != null && FindSlot(player.whoAmI) is { } bot && bot.Player == player ? bot : null;

    public override void Load()
    {
        if (Main.dedServ) return;
        On_Player.Update += UpdateBot;
        On_Player.PickupItem += ConfirmGift;
        On_Player.DropSelectedItem_int_refItem += ObserveHumanThrow;
        On_Player.PickTile += ObserveJointMining;
        On_Player.Hurt_HurtInfo_bool += ResolveHostedPvpHit;
        On_WorldGen.saveToonWhilePlaying += SaveHumanPlayer;
        On_WorldGen.CanCutTile += CheckHostedAttackTileCut;
        On_Projectile.Update += UpdateProjectile;
        On_Projectile.Damage += RestoreProjectileActor;
        IL_Projectile.Damage += IncludeHostedProjectileTargets;
        MonoModHooks.Modify(typeof(CombinedHooks).GetMethod(nameof(CombinedHooks.ModifyHitByProjectile)), SkipHostedPvpScaling);
        On_Dust.UpdateDust += UpdateViewedDust;
        On_SoundPlayer.Play += PlayActorSound;
        On_Main.Draw += DrawView;
        On_Main.SetCameraLerp += SetViewedCameraLerp;
        On_Lighting.Clear += ClearViewedLighting;
        On_Main.UpdateAudio += UpdateViewedAudio;
        On_Main.UpdateUIStates += UpdateUiAsBot;
        On_Main.DoUpdate_WhilePaused += UpdatePausedUiAsBot;
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_Player.Update -= UpdateBot;
            On_Player.PickupItem -= ConfirmGift;
            On_Player.DropSelectedItem_int_refItem -= ObserveHumanThrow;
            On_Player.PickTile -= ObserveJointMining;
            On_Player.Hurt_HurtInfo_bool -= ResolveHostedPvpHit;
            On_WorldGen.saveToonWhilePlaying -= SaveHumanPlayer;
            On_WorldGen.CanCutTile -= CheckHostedAttackTileCut;
            On_Projectile.Update -= UpdateProjectile;
            On_Projectile.Damage -= RestoreProjectileActor;
            IL_Projectile.Damage -= IncludeHostedProjectileTargets;
            On_Dust.UpdateDust -= UpdateViewedDust;
            On_SoundPlayer.Play -= PlayActorSound;
            On_Main.Draw -= DrawView;
            On_Main.SetCameraLerp -= SetViewedCameraLerp;
            On_Lighting.Clear -= ClearViewedLighting;
            On_Main.UpdateAudio -= UpdateViewedAudio;
            On_Main.UpdateUIStates -= UpdateUiAsBot;
            On_Main.DoUpdate_WhilePaused -= UpdatePausedUiAsBot;
        }
        Clear();
    }

    public override void OnWorldLoad()
    {
        if (Main.netMode == NetmodeID.SinglePlayer && !Main.dedServ) Manual.On = true;
    }

    public override void OnWorldUnload()
    {
        Clear();
        if (Main.netMode == NetmodeID.SinglePlayer && !Main.dedServ) Manual.On = false;
    }

    static void ObserveJointMining(On_Player.orig_PickTile orig, Player player, int x, int y, int power)
    {
        if (bots.Count == 0 || Main.netMode != NetmodeID.SinglePlayer || player != Main.LocalPlayer)
        {
            orig(player, x, y, power);
            return;
        }
        if (!IsActor)
        {
            orig(player, x, y, power);
            int hit = player.hitTile.TryFinding(x, y, 1);
            AgentTools.RecordLeaderPick(player, x, y, hit >= 0 && player.hitTile.data[hit].damage > 0);
            return;
        }
        var partner = AgentTools.MiningPartner(player, x, y);
        if (partner == null)
        {
            orig(player, x, y, power);
            return;
        }
        var ownHits = player.hitTile;
        try
        {
            player.hitTile = partner.hitTile;
            orig(player, x, y, power);
            DiagLog.Write($"[joint-pick] actor={player.whoAmI} tile={x},{y} power={power} removed={!Main.tile[x,y].HasTile}");
        }
        finally { player.hitTile = ownHits; }
    }

    static void ObserveHumanThrow(On_Player.orig_DropSelectedItem_int_refItem orig, Player player, int slot, ref Item item)
    {
        var held = item;
        var cursor = Main.mouseItem;
        orig(player, slot, ref item);
        if (bots.Count == 0 || Main.netMode != NetmodeID.SinglePlayer || player != Main.LocalPlayer || IsActor) return;
        NativeAgent.ObserveHumanThrow(player, held, cursor);
    }

    static Item ConfirmGift(On_Player.orig_PickupItem orig, Player player, int playerIndex, int index, Item item)
    {
        var flight = NativeAgent.GiftFlight.Find(item);
        int before = item.stack;
        var left = orig(player, playerIndex, index, item);
        flight?.PickedUp(player, before - (left.IsAir ? 0 : left.stack));
        return left;
    }

    public override void PostUpdateItems()
    {
        if (bots.Count == 0) return;
        foreach (var bot in bots) NativeAgent.CheckExpectedGift(bot.Player);
        for (int i = 0; i < Main.maxItems; i++)
        {
            var item = Main.item[i];
            if (!item.active || item.noGrabDelay != 0 || item.instanced || item.keepTime > 0 || item.shimmerTime != 0) continue;
            var human = Main.LocalPlayer;
            if (NativeAgent.GiftFlight.Find(item) is { } flight && !flight.Finished())
            {
                item.playerIndexTheItemIsReservedFor = flight.Recipient.whoAmI;
                continue;
            }
            bool humanTouches = !human.dead && human.Hitbox.Intersects(item.Hitbox) && CanPickUp(human, item);
            if (!humanTouches)
            {
                Actor touching = null;
                foreach (var bot in bots)
                {
                    if (bot.Player.dead || !bot.Player.Hitbox.Intersects(item.Hitbox) || !CanPickUp(bot.Player, item)) continue;
                    touching = bot;
                    break;
                }
                if (touching != null)
                {
                    item.playerIndexTheItemIsReservedFor = touching.Player.whoAmI;
                    continue;
                }
            }
            foreach (var bot in bots)
            {
                var player = bot.Player;
                if (player.dead) continue;
                var range = player.Hitbox;
                int reach = player.GetItemGrabRange(item);
                range.Inflate(reach, reach);
                if (!range.Intersects(item.Hitbox)) continue;
                item.FindOwner(i);
                break;
            }
        }
    }

    static bool CanPickUp(Player player, Item item) => player.whoAmI != item.ownIgnore
        && ItemLoader.CanPickup(item, player) && player.CanPullItem(item, player.ItemSpace(item));

    static SlotId PlayActorSound(On_SoundPlayer.orig_Play original, SoundPlayer player,
        in SoundStyle style, Vector2? position, SoundUpdateCallback callback)
    {
        bool actorSound = IsActor;
        if (actorSound && ViewedPlayer != Main.LocalPlayer && !position.HasValue && !resolvingPvpHit
            && style.Type != SoundType.Ambient)
            return SlotId.Invalid;
        SoundStyle sound = style;
        var listener = actorSound || resolvingPvpHit || Following
            ? ViewedPlayer ?? Main.ActivePlayerFileData?.Player : null;
        if (listener == null || !position.HasValue || !Terraria.Program.IsMainThread)
            return original(player, ref sound, position, callback);
        var camera = Main.screenPosition;
        Main.screenPosition = CameraPosition(listener);
        try { return original(player, ref sound, position, callback); }
        finally { Main.screenPosition = camera; }
    }

    public static bool Create() => Spawn() != null;

    internal static Player Spawn() => Spawn(false, false, false);

    internal static Player Spawn(bool swarm, bool copyStats, bool copyGear)
    {
        if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu) return null;
        var human = Main.LocalPlayer;
        var appearance = Main.ActivePlayerFileData?.Player ?? human;
        var names = Main.player.Where(p => p is { active: true }).Select(p => p.name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!swarm) names.UnionWith(Main.PlayerList.Select(file => file.Name));
        string prefix = swarm ? "swarm_" : "bot_";
        int number = 1;
        while (names.Contains(prefix + number)) number++;
        var bot = new Player
        {
            name = prefix + number,
            difficulty = human.difficulty == PlayerDifficultyID.Creative ? PlayerDifficultyID.Creative : PlayerDifficultyID.SoftCore,
            position = human.position, direction = human.direction,
            skinVariant = appearance.skinVariant,
            hair = appearance.hair, hairDye = appearance.hairDye,
            hairColor = appearance.hairColor, skinColor = appearance.skinColor, eyeColor = appearance.eyeColor,
            shirtColor = appearance.shirtColor, underShirtColor = appearance.underShirtColor,
            pantsColor = appearance.pantsColor, shoeColor = appearance.shoeColor,
            statLife = 100, statLifeMax = 100, statLifeMax2 = 100,
            statMana = 20, statManaMax = 20, statManaMax2 = 20
        };
        bot.inventory[0].SetDefaults(ItemID.CopperShortsword);
        bot.inventory[1].SetDefaults(ItemID.CopperPickaxe);
        bot.inventory[2].SetDefaults(ItemID.CopperAxe);
        BotLoadout.Apply(bot, IsHosted(human) ? appearance : human, copyStats, copyGear);
        bot.fallStart = bot.fallStart2 = (int)(bot.position.Y / 16);
        if (!Register(new Actor(bot, Guid.NewGuid().ToString("N")) { Swarm = swarm })) return null;
        return bot;
    }

    static bool Register(Actor bot)
    {
        for (int slot = Main.maxPlayers - 1; slot >= 0; slot--)
        {
            if (slot == Main.myPlayer || actorsBySlot[slot] != null || Main.player[slot] is { active: true }) continue;
            bot.Player.whoAmI = slot;
            bot.Player.active = true;
            Main.player[slot] = bot.Player;
            bots.Add(bot);
            if (bots.Count == 1) Manual.On = false;
            actorsBySlot[slot] = bot;
            string directory = NativeAgent.DirectoryFor(bot.SessionId);
            if (bot.Swarm) BotSettings.Attach(bot.Player, directory, swarm: true);
            else BotSettings.Attach(bot.Player, HostedWorldStore.CharacterFolder(bot.SessionId), directory);
            Main.NewText(Lang.mp[19].Format(bot.Player.name), 255, 240, 20);
            return true;
        }
        return false;
    }

    static TagCompound SaveCharacter(Actor bot)
    {
        var data = new TagCompound { ["id"] = bot.SessionId, ["name"] = bot.Player.name };
        RunAsActor(bot, () => HostedWorldStore.SavePlayer(bot.Player, data, bot.Swarm, bot.ResearchItem));
        if (bot.Swarm) data["swarm"] = true;
        return data;
    }

    internal static TagCompound SaveRoster()
    {
        var saved = new List<TagCompound>();
        foreach (var bot in bots)
        {
            if (bot.Player == InputLabWorld.Bot) continue;
            var data = SaveCharacter(bot);
            saved.Add(bot.Swarm ? data : new TagCompound { ["id"] = bot.SessionId, ["x"] = data["x"], ["y"] = data["y"],
                ["team"] = data["team"], ["hostile"] = data["hostile"], ["direction"] = data["direction"], ["selected"] = data["selected"] });
        }
        return new TagCompound { ["bots"] = saved };
    }

    internal static void RestoreRoster(TagCompound tag)
    {
        var deferred = new List<TagCompound>();
        foreach (var entry in tag.GetList<TagCompound>("bots"))
        {
            string id = entry.GetString("id");
            if (GetPlayer(id) != null) continue;
            try
            {
                if (!Guid.TryParseExact(id, "N", out _)) { deferred.Add(entry); continue; }
                var data = entry.GetBool("swarm") ? entry : HostedWorldStore.ReadCharacter(id) ?? entry;
                if (data.GetBool("deleted")) continue;
                if (!data.ContainsKey("player") && !data.GetBool("native")) { deferred.Add(entry); continue; }
                foreach (string key in new[] { "x", "y", "team", "hostile", "direction", "selected" })
                    if (entry.ContainsKey(key)) data[key] = entry[key];
                if (RestoreCharacter(data) == null) deferred.Add(entry);
            }
            catch (Exception error)
            {
                DiagLog.Write($"[bot] cannot restore {id}: {error}");
                deferred.Add(entry);
            }
        }
        tag["bots"] = deferred;
    }

    internal static Player LoadCharacter(string id)
    {
        if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu || GetPlayer(id) != null) return null;
        var data = HostedWorldStore.ReadCharacter(id);
        if (data == null || data.GetBool("deleted")) return null;
        data["x"] = Main.LocalPlayer.position.X;
        data["y"] = Main.LocalPlayer.position.Y;
        data["team"] = Main.LocalPlayer.team;
        data["hostile"] = false;
        return RestoreCharacter(data);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_temporaryItemSlots")]
    static extern ref Item[] TemporaryItems(Player player);

    static Player RestoreCharacter(TagCompound data)
    {
        var player = HostedWorldStore.LoadPlayer(data);
        if (player == null) return null;
        var slots = TemporaryItems(player);
        return Register(new Actor(player, data.GetString("id"))
        {
            Swarm = data.GetBool("swarm"),
            Cursor = slots[0] ?? ItemIO.Load(data.GetCompound("cursor")),
            ResearchItem = slots[1] ?? new Item(),
            GuideItem = slots[2] ?? ItemIO.Load(data.GetCompound("guide")),
            ReforgeItem = slots[3] ?? ItemIO.Load(data.GetCompound("reforge")),
            InventoryOpen = slots[0] is { IsAir: false } || data.GetCompound("cursor").Count != 0
        }) ? player : null;
    }

    public static bool Remove(Player player, bool dropItems)
    {
        var bot = Find(player);
        if (bot == null) return false;
        dropItems = bot.Swarm;
        if (dropItems && !DropItems(bot)) return false;
        BattleJournal.End(player, "Interrupted");
        if (!dropItems) SaveCharacter(bot);
        if (viewer == bot) { viewer = null; piloting = false; }
        player.active = false;
        bots.Remove(bot);
        if (bots.Count == 0) Manual.On = true;
        actorsBySlot[player.whoAmI] = null;
        return true;
    }

    static bool DropItems(Actor bot)
    {
        var player = bot.Player;
        var items = player.inventory.Take(58)
            .Concat(player.armor).Concat(player.dye).Concat(player.miscEquips).Concat(player.miscDyes)
            .Concat(player.Loadouts.SelectMany(loadout => loadout.Armor.Concat(loadout.Dye)))
            .Concat(player.bank.item).Concat(player.bank2.item).Concat(player.bank3.item).Concat(player.bank4.item)
            .Append(player.trashItem).Append(Main.LocalPlayer == player ? Main.mouseItem : bot.Cursor)
            .Append(Main.LocalPlayer == player ? Main.guideItem : bot.GuideItem)
            .Append(Main.LocalPlayer == player ? Main.reforgeItem : bot.ReforgeItem)
            .Where(item => !item.IsAir).Distinct().ToArray();
        var accessories = player.GetModPlayer<ModAccessorySlotPlayer>();
        var accessoryData = new TagCompound();
        accessories.SaveData(accessoryData);
        static int Occupied(TagCompound tag) => tag.GetList<TagCompound>("items").Count(item => item.Count != 0)
            + tag.GetList<TagCompound>("dyes").Count(item => item.Count != 0);
        int required = items.Length + Occupied(accessoryData);
        for (int i = 0; i < player.Loadouts.Length; i++) required += Occupied(accessoryData.GetCompound($"loadout_{i}"));
        if (Main.item.Take(Main.maxItems).Count(item => !item.active) < required) return false;

        RunAsActor(bot, () =>
        {
            var source = player.GetSource_Death(HostedWorldStore.RemovedDrop);
            foreach (var item in items) player.TryDroppingSingleItem(source, item);
            accessories.DropItems(source);
        });
        return true;
    }

    static void Clear()
    {
        foreach (var bot in bots)
        {
            BattleJournal.End(bot.Player, "Interrupted");
            bot.Player.active = false;
        }
        bots.Clear();
        Array.Clear(actorsBySlot);
        viewer = drawnPilot = null;
        piloting = false;
    }

    public static void ToggleView() => ToggleView(Player);

    internal static void ReturnInputToHuman()
    {
        viewer = null;
        piloting = false;
    }

    internal static void ToggleView(Player player)
    {
        var bot = Find(player);
        if (bot == null) return;
        piloting = false;
        viewer = viewer == bot ? null : bot;
    }

    public static void TogglePilot() => TogglePilot(Player);
    internal static void TogglePilot(Player player)
    {
        if (InputLabWorld.Active) return;
        var bot = Find(player);
        if (bot == null) return;
        if (IsPiloted(player)) piloting = false;
        else Pilot(bot);
    }

    static void Pilot(Actor bot)
    {
        NativeAgent.Companion.TakeControl(bot.Player);
        viewer = bot;
        piloting = true;
        bot.InventoryOpen = true;
        if (Main.LocalPlayer == bot.Player) Main.playerInventory = true;
    }

    public override void ModifyScreenPosition()
    {
        if (!Following || Piloting || Main.gameMenu) return;
        Main.screenPosition = CameraPosition(viewer.Player);
    }

    static Vector2 CameraPosition(Player player) => new(
        MathHelper.Clamp(player.Center.X - Main.screenWidth * .5f, 0, Math.Max(0, Main.maxTilesX * 16 - Main.screenWidth)),
        MathHelper.Clamp(player.Center.Y - Main.screenHeight * .5f, 0, Math.Max(0, Main.maxTilesY * 16 - Main.screenHeight)));

    static void UpdateBot(On_Player.orig_Update original, Player player, int slot)
    {
        if (Find(player) is { } bot)
            RunAsActor(bot, () =>
            {
                bot.PilotItemInput = false;
                var humanInput = Terraria.GameInput.PlayerInput.Triggers;
                try
                {
                    original(player, slot);
                    if (!Main.hasFocus && !player.dead) ModInputSystem.CompleteHostedInputFrame(player);
                }
                finally { Terraria.GameInput.PlayerInput.Triggers = humanInput; }
            }, !InputLabWorld.Active && IsPiloted(player));
        else if (Piloting && player == Main.LocalPlayer)
        {
            bool focus = Main.hasFocus;
            Main.hasFocus = false;
            try { original(player, slot); }
            finally { Main.hasFocus = focus; }
        }
        else original(player, slot);
    }

    delegate bool SkipScaling(bool reflected, Player victim, ref Player.HurtModifiers modifiers);

    static void SkipHostedPvpScaling(ILContext il)
    {
        // Locally owned PvP shots reach tML's enemy difficulty scaling. Keep all preceding hit hooks.
        var cursor = new ILCursor(il);
        cursor.GotoNext(MoveType.After, i => i.MatchLdfld<Projectile>(nameof(Projectile.reflected)));
        cursor.Emit(OpCodes.Ldarg_0);
        cursor.Emit(OpCodes.Ldarg_2);
        cursor.EmitDelegate<SkipScaling>((bool reflected, Player victim, ref Player.HurtModifiers modifiers) =>
            reflected || modifiers.PvP && Main.netMode == NetmodeID.SinglePlayer &&
            (Find(victim) != null || GetPlayer(modifiers.DamageSource.SourcePlayerIndex) != null));
    }

    static void ResolveHostedPvpHit(On_Player.orig_Hurt_HurtInfo_bool original, Player victim, Player.HurtInfo info, bool quiet)
    {
        var bot = Find(victim);
        if (Main.netMode != NetmodeID.SinglePlayer || !info.PvP
            || bot == null && GetPlayer(info.DamageSource.SourcePlayerIndex) == null)
        {
            original(victim, info, quiet);
            return;
        }

        bool previous = resolvingPvpHit;
        resolvingPvpHit = true;
        try
        {
            original(victim, info, quiet);
            // Vanilla applies damage to either player but only kills the current local player.
            if (victim.dead || victim.statLife > 0 || victim.whoAmI == Main.myPlayer) return;

            void Kill() => victim.KillMe(info.DamageSource, info.Damage, info.HitDirection, pvp: true);
            if (bot != null)
            {
                RunAsActor(bot, Kill);
                return;
            }
            int actor = Main.myPlayer;
            Main.myPlayer = victim.whoAmI;
            try { Kill(); }
            finally { Main.myPlayer = actor; }
        }
        finally { resolvingPvpHit = previous; }
    }

    static void SaveHumanPlayer(On_WorldGen.orig_saveToonWhilePlaying original)
    {
        // A hosted actor is saved with the world; this routine writes the human's .plr.
        if (!IsActor) original();
    }

    static bool CheckHostedAttackTileCut(On_WorldGen.orig_CanCutTile original, int x, int y, TileCuttingContext context)
    {
        if (IsActor && (context is TileCuttingContext.AttackMelee or TileCuttingContext.AttackProjectile))
        {
            if (!Manual.On && AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, x, y)) return false;
            bool incidental = context == TileCuttingContext.AttackProjectile && updatingHostedProjectile != null
                ? updatingHostedProjectile.GetGlobalProjectile<AgentProjectileEvidence>().PreserveTileObjects
                : PreservesTileObjects(Main.LocalPlayer);
            if (incidental && TileObjectData.GetTileData(Main.tile[x, y]) is { } data
                && (data.Width > 1 || data.Height > 1)) return false;
        }
        return original(x, y, context);
    }

    internal static void RecordSwing(Player player)
    {
        if (player == Main.LocalPlayer && Find(player) is { } bot)
            bot.PreserveSwingTileObjects = !bot.PilotItemInput && !Manual.On
                && (FightCoordinator.OwnsUseInput || Combat.AimTarget.HasValue);
    }

    internal static bool PreservesTileObjects(Player player)
        => player == Main.LocalPlayer && player.itemAnimation > 0 && Find(player)?.PreserveSwingTileObjects == true;

    static void UpdateProjectile(On_Projectile.orig_Update original, Projectile projectile, int slot)
    {
        int owner = projectile.owner;
        if (owner >= 0 && owner < Main.maxPlayers && Find(Main.player[owner]) is { } bot)
            UpdateOwnedProjectile(bot, original, projectile, slot);
        else original(projectile, slot);
    }

    static void UpdateOwnedProjectile(Actor bot, On_Projectile.orig_Update original, Projectile projectile, int slot)
        => RunAsActor(bot, () =>
        {
            var previous = updatingHostedProjectile;
            updatingHostedProjectile = projectile;
            try { original(projectile, slot); }
            finally { updatingHostedProjectile = previous; }
        });

    static void RestoreProjectileActor(On_Projectile.orig_Damage original, Projectile projectile)
    {
        int actor = Main.myPlayer;
        try { original(projectile); }
        finally { Main.myPlayer = actor; }
    }

    static void IncludeHostedProjectileTargets(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(instruction => instruction.Operand is MethodReference method
                && method.DeclaringType.FullName == "Terraria.ModLoader.CombinedHooks"
                && method.Name == "CanBeHitByProjectile")
            || !cursor.TryGotoPrev(instruction => instruction.MatchLdsfld<Main>("myPlayer")))
            throw new InvalidOperationException("Hosted bot projectile collision entry was not found.");

        var first = cursor.Next;
        var exits = il.Instrs.Skip(cursor.Index).Where(instruction => instruction.OpCode == OpCodes.Ret).ToArray();
        if (exits.Length != 3 || exits[^1] != il.Instrs[^1])
            throw new InvalidOperationException("Hosted bot projectile collision exits changed.");
        var actor = new VariableDefinition(il.Method.Module.TypeSystem.Int32);
        il.Body.Variables.Add(actor);
        first.OpCode = OpCodes.Nop;
        first.Operand = null;
        cursor.Goto(first, MoveType.After);
        cursor.Emit(OpCodes.Ldsfld, typeof(Main).GetField(nameof(Main.myPlayer)));
        cursor.Emit(OpCodes.Stloc, actor);
        cursor.Emit(OpCodes.Ldsfld, typeof(Main).GetField(nameof(Main.myPlayer)));
        var nextTarget = cursor.Prev;

        var last = exits[^1];
        foreach (var exit in exits.Take(exits.Length - 1))
        {
            exit.OpCode = OpCodes.Br;
            exit.Operand = last;
        }
        last.OpCode = OpCodes.Nop;
        cursor.Goto(last, MoveType.After);
        cursor.EmitLdarg0();
        cursor.Emit(OpCodes.Ldloc, actor);
        cursor.EmitDelegate<Func<Projectile, int, bool>>(NextProjectileTarget);
        cursor.Emit(OpCodes.Brtrue, nextTarget);
        cursor.Emit(OpCodes.Ret);
    }

    static bool NextProjectileTarget(Projectile projectile, int original)
    {
        if (Main.netMode != NetmodeID.SinglePlayer || bots.Count == 0
            || !projectile.active || projectile.damage <= 0 || projectile.penetrate == 0 || projectile.timeLeft <= 0)
            return false;
        int after = Main.myPlayer == original ? -1 : Main.myPlayer;
        int next = Main.maxPlayers;
        foreach (var bot in bots)
        {
            int slot = bot.Player.whoAmI;
            if (slot != original && slot > after && slot < next && bot.Player.active && !bot.Player.dead)
                next = slot;
        }
        if (next == Main.maxPlayers) return false;
        Main.myPlayer = next;
        return true;
    }

    static void UpdateViewedDust(On_Dust.orig_UpdateDust original)
    {
        if (viewer == null || Main.gameMenu) { original(); return; }
        var camera = Main.screenPosition;
        Main.screenPosition = CameraPosition(viewer.Player);
        try { original(); }
        finally { Main.screenPosition = camera; }
    }

    static void DrawView(On_Main.orig_Draw original, Main game, GameTime time)
    {
        var view = Main.gameMenu ? null : viewer;
        var pilot = Piloting ? view : null;
        bool switched = drawnPilot != pilot;
        drawnPilot = pilot;

        void Draw()
        {
            if (switched && !Main.gameMenu)
            {
                Main.screenPosition = CameraPosition(ViewedPlayer ?? Main.LocalPlayer);
                Main.GetAreaToLight(out int left, out int right, out int top, out int bottom);
                Lighting.LightTiles(left, right, top, bottom);
                Lighting.LightTiles(left, right, top, bottom);
                Main.renderNow = true;
            }
            original(game, time);
        }

        if (pilot != null) RunAsActor(pilot, Draw, nativeInput: true, keepCamera: true);
        else if (view == null) Draw();
        else
        {
            int fade = Main.BlackFadeIn;
            Main.BlackFadeIn = view.BlackFade;
            try { Draw(); }
            finally
            {
                view.BlackFade = Main.BlackFadeIn;
                Main.BlackFadeIn = fade;
            }
        }
    }

    static void SetViewedCameraLerp(On_Main.orig_SetCameraLerp original, float lerp, int time)
    {
        if (!IsActor || ViewedPlayer == Main.LocalPlayer) original(lerp, time);
    }

    static void ClearViewedLighting(On_Lighting.orig_Clear original)
    {
        if (!IsActor || ViewedPlayer == Main.LocalPlayer) original();
    }

    static void UpdateViewedAudio(On_Main.orig_UpdateAudio original, Main game)
    {
        if (Piloting && !Main.gameMenu) RunAsActor(viewer, () =>
        {
            Main.screenPosition = CameraPosition(Main.LocalPlayer);
            original(game);
        }, nativeInput: true);
        else original(game);
    }

    static void UpdateUiAsBot(On_Main.orig_UpdateUIStates original, GameTime time)
    {
        if (Piloting && !Main.gameMenu) RunAsActor(viewer, () => original(time), nativeInput: true);
        else original(time);
    }

    static void UpdatePausedUiAsBot(On_Main.orig_DoUpdate_WhilePaused original)
    {
        if (Piloting && !Main.gameMenu) RunAsActor(viewer, () => original(), nativeInput: true);
        else original();
    }

    internal static void RunAsActor(Player player, Action action) => RunAsActor(Find(player), action);

    static void RunAsActor(Actor bot, Action action, bool nativeInput = false, bool keepCamera = false)
    {
        if (bot == null) { action(); return; }
        using var agentContext = new HostedAgentContext(bot.Player);
        if (Main.LocalPlayer == bot.Player) { action(); return; }

        int human = Main.myPlayer;
        var camera = Main.screenPosition;
        bool viewed = viewer == bot;
        var (fade, lastCamera, background, render) =
            (Main.BlackFadeIn, Main.screenLastPosition, Main.instantBGTransitionCounter, Main.renderNow);
        var mouse = (Main.mouseX, Main.mouseY, Main.mouseLeft, Main.mouseRight);
        bool labBot = bot.Player == InputLabWorld.Bot;
        var rightRelease = Main.mouseRightRelease;
        var smartCursor = (Main.SmartCursorWanted_Mouse, Main.SmartCursorWanted_GamePad,
            Main.SmartCursorShowing, Main.SmartCursorX, Main.SmartCursorY);
        var (cursor, guide, reforge) = (Main.mouseItem, Main.guideItem, Main.reforgeItem);
        var focus = Main.hasFocus;
        var inventory = Main.playerInventory;
        var crafting = CraftingView.Capture();
        var target = (Terraria.Player.tileTargetX, Terraria.Player.tileTargetY);
        var reach = (Terraria.Player.tileRangeX, Terraria.Player.tileRangeY);
        Main.myPlayer = bot.Player.whoAmI;
        Main.BlackFadeIn = viewed ? bot.BlackFade : 0;
        if (!nativeInput)
        {
            Main.screenPosition = CameraPosition(bot.Player);
            (Main.mouseX, Main.mouseY) = (bot.AimX, bot.AimY);
            Main.mouseLeft = Main.mouseRight = Main.hasFocus = false;
        }
        (Main.mouseItem, Main.guideItem, Main.reforgeItem) = (bot.Cursor, bot.GuideItem, bot.ReforgeItem);
        Main.playerInventory = bot.InventoryOpen;
        if (bot.Crafting.Recipes?.Length != crafting.Recipes.Length)
            bot.Crafting = CraftingView.Empty(crafting.Recipes.Length);
        bot.Crafting.Restore();
        (Terraria.Player.tileTargetX, Terraria.Player.tileTargetY) = (bot.TargetX, bot.TargetY);
        (Main.SmartCursorWanted_Mouse, Main.SmartCursorWanted_GamePad,
            Main.SmartCursorShowing, Main.SmartCursorX, Main.SmartCursorY) = bot.SmartCursor;
        try { action(); }
        finally
        {
            (bot.AimX, bot.AimY) = (Main.mouseX, Main.mouseY);
            (bot.TargetX, bot.TargetY) = (Terraria.Player.tileTargetX, Terraria.Player.tileTargetY);
            (bot.Cursor, bot.GuideItem, bot.ReforgeItem) = (Main.mouseItem, Main.guideItem, Main.reforgeItem);
            bot.InventoryOpen = Main.playerInventory;
            bot.Crafting = CraftingView.Capture();
            bot.SmartCursor = (Main.SmartCursorWanted_Mouse, Main.SmartCursorWanted_GamePad,
                Main.SmartCursorShowing, Main.SmartCursorX, Main.SmartCursorY);
            Main.myPlayer = human;
            if (!keepCamera) Main.screenPosition = camera;
            bot.BlackFade = viewed ? Main.BlackFadeIn : 0;
            Main.BlackFadeIn = fade;
            if (!viewed)
                (Main.screenLastPosition, Main.instantBGTransitionCounter, Main.renderNow) = (lastCamera, background, render);
            (Main.mouseX, Main.mouseY, Main.mouseLeft, Main.mouseRight) = mouse;
            if (labBot) Main.mouseRightRelease = rightRelease;
            (Main.SmartCursorWanted_Mouse, Main.SmartCursorWanted_GamePad,
                Main.SmartCursorShowing, Main.SmartCursorX, Main.SmartCursorY) = smartCursor;
            (Main.mouseItem, Main.guideItem, Main.reforgeItem) = (cursor, guide, reforge);
            Main.hasFocus = focus;
            Main.playerInventory = inventory;
            crafting.Restore();
            (Terraria.Player.tileTargetX, Terraria.Player.tileTargetY) = target;
            (Terraria.Player.tileRangeX, Terraria.Player.tileRangeY) = reach;
        }
    }

    internal static void MergePilotInput(Player player, Action applyAgent)
    {
        bool left = player.controlLeft, right = player.controlRight;
        bool up = player.controlUp, down = player.controlDown, jump = player.controlJump;
        bool hook = player.controlHook, use = player.controlUseItem, interact = player.controlUseTile;
        bool mount = player.controlMount, toss = player.controlThrow;
        if (Find(player) is { } bot) bot.PilotItemInput = use;
        int slot = player.selectedItem;
        var aim = (Main.mouseX, Main.mouseY, Terraria.Player.tileTargetX, Terraria.Player.tileTargetY);
        applyAgent();
        if (left || right) (player.controlLeft, player.controlRight) = (left, right);
        if (up || down) (player.controlUp, player.controlDown) = (up, down);
        player.controlJump |= jump;
        player.controlMount |= mount;
        if (hook || use || interact || toss)
        {
            (player.controlHook, player.controlUseItem, player.controlUseTile, player.controlThrow) = (hook, use, interact, toss);
            player.selectedItem = slot;
            (Main.mouseX, Main.mouseY, Terraria.Player.tileTargetX, Terraria.Player.tileTargetY) = aim;
        }
    }
}

public sealed class HostedCombatItem : GlobalItem
{
    public override void UseAnimation(Item item, Player player) => HostedBot.RecordSwing(player);

    public override bool CanStackInWorld(Item destination, Item source) =>
        NativeAgent.GiftFlight.Find(destination) == null && NativeAgent.GiftFlight.Find(source) == null;
}
