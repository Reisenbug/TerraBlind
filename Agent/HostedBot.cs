using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class HostedBot : ModSystem
{
    delegate void UpdateUi(GameTime time);
    delegate void UpdateUiHook(UpdateUi original, GameTime time);

    static Player bot;
    static string sessionId;
    static bool following, piloting;
    static Item cursorItem;
    static bool inventoryOpen;
    static int aimX, aimY;
    static int targetX, targetY;

    public static Player Player => bot is { active: true } ? bot : null;
    internal static bool IsActor => Player != null && Main.myPlayer == bot.whoAmI;
    public static bool Following => following && Player != null;
    public static bool Piloting => piloting && Player != null;
    internal static string SessionId => IsActor ? sessionId : null;

    public override void Load()
    {
        if (Main.dedServ) return;
        On_Player.Update += UpdateBot;
        On_Main.Draw += DrawView;
        MonoModHooks.Add(typeof(SystemLoader).GetMethod(nameof(SystemLoader.UpdateUI)), (UpdateUiHook)UpdateUiAsBot);
    }

    public override void Unload()
    {
        if (!Main.dedServ)
        {
            On_Player.Update -= UpdateBot;
            On_Main.Draw -= DrawView;
        }
        Clear();
    }

    public override void OnWorldUnload() => Clear();

    public override void PostUpdateItems()
    {
        if (Player is not { dead: false } actor) return;
        for (int i = 0; i < Main.maxItems; i++)
        {
            var item = Main.item[i];
            if (!item.active || item.noGrabDelay != 0 || item.instanced) continue;
            var range = actor.Hitbox;
            int reach = actor.GetItemGrabRange(item);
            range.Inflate(reach, reach);
            if (range.Intersects(item.Hitbox)) item.FindOwner(i);
        }
    }

    public static bool Create()
    {
        if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu || Player != null) return false;
        int slot = -1;
        for (int i = Main.maxPlayers - 1; i >= 0; i--)
        {
            if (i == Main.myPlayer || Main.player[i] is { active: true }) continue;
            slot = i;
            break;
        }
        if (slot < 0) return false;
        var human = Main.LocalPlayer;
        bot = new Player
        {
            whoAmI = slot, name = "TerraBlind Bot", active = true,
            position = human.position, direction = human.direction,
            statLife = 100, statLifeMax = 100, statLifeMax2 = 100,
            statMana = 20, statManaMax = 20, statManaMax2 = 20
        };
        bot.inventory[0].SetDefaults(ItemID.CopperShortsword);
        bot.inventory[1].SetDefaults(ItemID.CopperPickaxe);
        bot.inventory[2].SetDefaults(ItemID.CopperAxe);
        bot.fallStart = bot.fallStart2 = (int)(bot.position.Y / 16);
        cursorItem = new Item();
        sessionId = Guid.NewGuid().ToString("N");
        Main.player[slot] = bot;
        return true;
    }

    public static bool Remove()
    {
        if (Player == null) return false;
        Clear();
        return true;
    }

    static void Clear()
    {
        if (bot != null) bot.active = false;
        bot = null;
        sessionId = null;
        piloting = following = inventoryOpen = false;
        cursorItem = null;
        aimX = aimY = targetX = targetY = 0;
    }

    public static void ToggleView()
    {
        if (Player == null) return;
        piloting = false;
        following = !following;
    }

    public static void TogglePilot()
    {
        if (Player == null) return;
        piloting = !piloting;
        following = true;
    }

    public override void ModifyScreenPosition()
    {
        if (!Following || Main.gameMenu) return;
        Main.screenPosition = CameraPosition(bot);
    }

    static Vector2 CameraPosition(Player player) => new(
        MathHelper.Clamp(player.Center.X - Main.screenWidth * .5f, 0, Math.Max(0, Main.maxTilesX * 16 - Main.screenWidth)),
        MathHelper.Clamp(player.Center.Y - Main.screenHeight * .5f, 0, Math.Max(0, Main.maxTilesY * 16 - Main.screenHeight)));

    static void UpdateBot(On_Player.orig_Update original, Player player, int slot)
    {
        if (player == Player) RunAsActor(() => original(player, slot), Piloting);
        else if (Piloting && player == Main.LocalPlayer)
        {
            bool focus = Main.hasFocus;
            Main.hasFocus = false;
            try { original(player, slot); }
            finally { Main.hasFocus = focus; }
        }
        else original(player, slot);
    }

    static void DrawView(On_Main.orig_Draw original, Main game, GameTime time)
    {
        if (Piloting && !Main.gameMenu) RunAsActor(() => original(game, time), nativeInput: true);
        else original(game, time);
    }

    static void UpdateUiAsBot(UpdateUi original, GameTime time)
    {
        if (Piloting && !Main.gameMenu) RunAsActor(() => original(time), nativeInput: true);
        else original(time);
    }

    internal static void RunAsActor(Action action, bool nativeInput = false)
    {
        if (Player == null || IsActor) { action(); return; }

        int human = Main.myPlayer;
        var camera = Main.screenPosition;
        var mouse = (Main.mouseX, Main.mouseY, Main.mouseLeft, Main.mouseRight);
        var cursor = Main.mouseItem;
        var focus = Main.hasFocus;
        var inventory = Main.playerInventory;
        var target = (Terraria.Player.tileTargetX, Terraria.Player.tileTargetY);
        var reach = (Terraria.Player.tileRangeX, Terraria.Player.tileRangeY);
        Main.myPlayer = bot.whoAmI;
        Main.screenPosition = CameraPosition(bot);
        if (!nativeInput)
        {
            (Main.mouseX, Main.mouseY) = (aimX, aimY);
            Main.mouseLeft = Main.mouseRight = Main.hasFocus = false;
        }
        Main.mouseItem = cursorItem;
        Main.playerInventory = inventoryOpen;
        (Terraria.Player.tileTargetX, Terraria.Player.tileTargetY) = (targetX, targetY);
        try { action(); }
        finally
        {
            (aimX, aimY) = (Main.mouseX, Main.mouseY);
            (targetX, targetY) = (Terraria.Player.tileTargetX, Terraria.Player.tileTargetY);
            cursorItem = Main.mouseItem;
            inventoryOpen = Main.playerInventory;
            Main.myPlayer = human;
            Main.screenPosition = camera;
            (Main.mouseX, Main.mouseY, Main.mouseLeft, Main.mouseRight) = mouse;
            Main.mouseItem = cursor;
            Main.hasFocus = focus;
            Main.playerInventory = inventory;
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
