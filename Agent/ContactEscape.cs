using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

public class AgentContactEscape : ModSystem
{
    static readonly HostedAgentState<AgentContactEscape> escapes = new();

    long attemptedDamageTick = -1;
    int direction, frames;
    float startX;
    ItemUseRequest clearing;
    bool clearingStarted;
    int clearingType, clearedTiles;
    ItemUseRequest lavaItem;
    Vector2 lavaPosition;
    int lavaStillFrames;
    bool lavaItemStarted;
    bool drowningEmergency, triedGills, triedWaterRecall;
    (int X, int Y)? reportedHotTile;

    bool UseEmergencyItem(Player player, bool onHotTile)
    {
        if (lavaItem != null)
        {
            frames++;
            bool protectedNow = drowningEmergency
                ? player.gills || !Collision.DrownCollision(player.position, player.width, player.height, player.gravDir)
                : !player.suffocating && (player.lavaImmune || player.lavaTime > 0)
                    && (AgentTools.LastContactEscape["reason"]?.ToString() != "burning_contact" || player.fireWalk);
            bool returned = Vector2.DistanceSquared(player.position, lavaPosition) > 256 * 256;
            if (protectedNow || returned || frames >= 180 || lavaItemStarted && !ItemUseCoordinator.IsActive)
            {
                ItemUseCoordinator.Stop(); player.controlUseItem = false;
                AgentTools.ContactEscapeActive = false;
                AgentTools.LastContactEscape["status"] = returned ? "recalled" : protectedNow
                    ? drowningEmergency ? "air_protected" : "lava_protected" : "item_use_failed";
                AgentTools.LastContactEscape["frames"] = frames;
                AgentTools.LastContactEscape["hp_end"] = player.statLife;
                AgentTools.LastContactEscape["end_pos"] = new JsonObject { ["x"] = player.position.X, ["y"] = player.position.Y };
                DiagLog.Write((drowningEmergency ? "[agent_air_escape] " : "[agent_lava_escape] ") + AgentTools.LastContactEscape.ToJsonString());
                lavaItem = null; lavaStillFrames = 0;
            }
            else if (!lavaItemStarted && player.itemAnimation == 0 && player.itemTime == 0)
            { ItemUseCoordinator.Start(lavaItem); lavaItemStarted = true; }
            return true;
        }
        bool lava = !player.lavaImmune && player.lavaTime <= 0 && Collision.LavaCollision(player.position, player.width, player.height);
        var contact = player.suffocating ? Collision.HurtTiles(player.position, player.width, player.height, player)
            : new Collision.HurtTile { type = -1 };
        bool suffocating = contact.type >= 0 && TileID.Sets.Suffocate[contact.type];
        bool submerged = player.wet && Collision.DrownCollision(player.position, player.width, player.height, player.gravDir);
        if (!submerged) triedGills = triedWaterRecall = false;
        bool drowning = !lava && !suffocating && NavigationAirPocket.NeedsEmergencyItem(player, submerged);
        if (AgentTools.ContactEscapeActive || !lava && !suffocating && !drowning && !onHotTile)
        { lavaStillFrames = 0; lavaPosition = player.position; return false; }
        lavaStillFrames = Vector2.DistanceSquared(player.position, lavaPosition) < 4 ? lavaStillFrames + 1 : 0;
        lavaPosition = player.position;
        int slot = (lava || onHotTile) && !suffocating
            ? Array.FindIndex(player.inventory, 0, 50, item => !item.IsAir && item.buffType == BuffID.ObsidianSkin) : -1;
        if (drowning && !triedGills)
            slot = Array.FindIndex(player.inventory, 0, 50, item => !item.IsAir && item.buffType == BuffID.Gills);
        bool waterRecall = drowning && !triedWaterRecall && !AgentTools.NearRecallDestination(player);
        if (slot < 0 && AgentTools.AllowTaskRecall && (suffocating || lava && lavaStillFrames >= 15 || waterRecall))
            foreach (int type in new[] { ItemID.RecallPotion, ItemID.MagicMirror, ItemID.IceMirror })
            { slot = Array.FindIndex(player.inventory, 0, 50, item => !item.IsAir && item.type == type); if (slot >= 0) break; }
        if (slot < 0) return false;
        int itemType = player.inventory[slot].type;
        drowningEmergency = drowning;
        if (drowning)
        {
            if (player.inventory[slot].buffType == BuffID.Gills) triedGills = true;
            else triedWaterRecall = true;
        }
        AgentTools.StopInputs(suspendHellConstruction: true);
        lavaItem = new ItemUseRequest { Slot = slot, TargetWx = (int)player.Center.X / 16,
            TargetWy = (int)player.Center.Y / 16, DurationTicks = 120 };
        frames = 0; lavaItemStarted = false;
        AgentTools.ContactEscapeActive = true;
        AgentTools.LastContactEscape = new JsonObject { ["tick"] = (long)Main.GameUpdateCount, ["status"] = "using_emergency_item",
            ["reason"] = drowning ? "drowning" : suffocating ? "suffocation" : lava ? "unprotected_lava" : "burning_contact",
            ["actor"] = player.whoAmI, ["breath"] = drowning ? player.breath : (int?)null,
            ["item_type"] = itemType, ["hp_start"] = player.statLife,
            ["start_pos"] = new JsonObject { ["x"] = player.position.X, ["y"] = player.position.Y } };
        DiagLog.Write((drowning ? "[agent_air_escape] " : "[agent_lava_escape] ") + AgentTools.LastContactEscape.ToJsonString());
        return true;
    }

    static Collision.HurtTile CurrentHotTile(Player player)
    {
        var hit = Collision.HurtTiles(player.position, player.width, player.height, player);
        return hit.type >= 0 && TerrainInspection.BurnsOnContact(player, hit.x, hit.y)
            ? hit : new Collision.HurtTile { type = -1 };
    }

    static bool SafeAfterRemoval(Player player, int x, int y)
    {
        ushort type = Main.tile[x, y].TileType;
        if (TileID.Sets.Boulders[type] || type is TileID.Explosives or TileID.LandMine) return false;
        if (y * 16 < player.Bottom.Y - 1 || !Main.tileSolid[Main.tile[x, y].TileType]) return true;
        for (int floor = y + 1; floor < Main.maxTilesY - 1; floor++)
        {
            var tile = Main.tile[x, floor];
            if (tile.LiquidAmount > 0 && tile.LiquidType == LiquidID.Lava) return false;
            if (!tile.HasUnactuatedTile || !Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType]) continue;
            return FallSafety.LandingDamage(player, new Vector2(player.position.X, floor * 16 - player.height), player.fallStart) == 0;
        }
        return false;
    }

    static ItemUseRequest ClearContact(Player player)
    {
        var hit = Collision.HurtTiles(player.position, player.width, player.height, player);
        return hit.type < 0 ? null : ClearTile(player, hit.x, hit.y,
            player.suffocating && TileID.Sets.Suffocate[hit.type]);
    }

    static ItemUseRequest ClearTile(Player player, int x, int y, bool suffocating = false)
    {
        if (!AgentTools.ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse)
            || !suffocating && TerrainInspection.ContactDamage(player, x, y) <= 0
            || AgentTools.Control.CheckAt(ControlBehavior.Mining, x, y) != null || !SafeAfterRemoval(player, x, y)) return null;
        int slot = -1, best = DigTable.Unmineable;
        for (int i = 0; i < 50; i++)
        {
            var item = player.inventory[i];
            if (item.IsAir || item.pick <= 0 || !Reach.CanMine(player, x, y, item)) continue;
            int cost = DigTable.CostFrames(x, y, player, item);
            if (cost < best) { slot = i; best = cost; }
        }
        return slot < 0 ? null : new ItemUseRequest { TargetWx = x, TargetWy = y, Slot = slot, Strict = true };
    }

    static Collision.HurtTile PredictedContact(Player player)
    {
        var position = player.position;
        var velocity = player.velocity;
        bool up = Collision.up, down = Collision.down;
        try
        {
            for (int frame = 0; frame < 24; frame++)
            {
                velocity.Y = Math.Min(player.maxFallSpeed, velocity.Y + player.gravity);
                var movement = Collision.TileCollision(position, velocity, player.width, player.height,
                    player.controlDown, player.controlDown, (int)player.gravDir);
                position += movement;
                if (movement.X != velocity.X) velocity.X = 0;
                if (movement.Y != velocity.Y) velocity.Y = 0;
                var hit = Collision.HurtTiles(position, player.width, player.height, player);
                if (hit.type >= 0 && (!TileID.Sets.Suffocate[hit.type] || TileID.Sets.TouchDamageImmediate[hit.type] > 0)) return hit;
            }
            return new Collision.HurtTile { type = -1 };
        }
        finally { Collision.up = up; Collision.down = down; }
    }

    static bool Harmful(Vector2 position, Player player, bool ignoreCurrentContact = false, bool includeLava = true,
        bool includeTriggers = false)
    {
        int left = (int)Math.Floor((position.X - 1) / 16), right = (int)Math.Floor((position.X + player.width) / 16);
        int top = (int)Math.Floor((position.Y - 1) / 16), bottom = (int)Math.Floor((position.Y + player.height) / 16);
        for (int x = left; x <= right; x++)
        for (int y = top; y <= bottom; y++)
        {
            if (!WorldGen.InWorld(x, y)) return true;
            var tile = Main.tile[x, y];
            bool previous = ignoreCurrentContact && x >= Math.Floor((player.position.X - 1) / 16)
                && x <= Math.Floor((player.position.X + player.width) / 16)
                && y >= Math.Floor((player.position.Y - 1) / 16) && y <= Math.Floor((player.position.Y + player.height) / 16);
            bool trigger = includeTriggers && tile.HasUnactuatedTile && tile.TileType is TileID.PressurePlates or TileID.WeightedPressurePlate
                && (tile.RedWire || tile.BlueWire || tile.GreenWire || tile.YellowWire);
            if (!previous && (TerrainInspection.ContactDamage(player, x, y) > 0
                || TerrainInspection.BurnsOnContact(player, x, y) || trigger)
                || includeLava && tile.LiquidAmount > 0 && tile.LiquidType == LiquidID.Lava) return true;
        }
        return false;
    }

    static bool SafeSide(Player player, int direction)
    {
        for (int distance = 8; distance <= 80; distance += 8)
        {
            var position = player.position + new Vector2(direction * distance, 0);
            if (Harmful(position, player, ignoreCurrentContact: true, includeTriggers: true)) return false;
            if (Collision.SolidCollision(position, player.width, player.height)) return distance > 48;
            if (distance < 48) continue;
            bool floor = false;
            for (int drop = 0; drop <= 48; drop += 2)
            {
                var landing = position + new Vector2(0, drop);
                if (Harmful(landing, player, includeTriggers: true)) return false;
                if (Collision.SolidCollision(landing, player.width, player.height)) { floor = true; break; }
            }
            if (!floor) return false;
        }
        return true;
    }

    void Move() => ActExecutor.Start(new List<ActStep> { new() { Left = direction < 0, Right = direction > 0,
        UntilKind = "frames", UntilN = 60 } }, 90);

    public override void PostUpdateEverything()
    {
        if (Main.dedServ || Main.gameMenu) return;
        NativeAgent.RunForTaskActors(() => escapes.Current.UpdateActor());
    }

    void UpdateActor()
    {
        var player = Main.LocalPlayer;
        if (!Config.I.AgentEnabled || !AgentNetwork.CanAutomate || !AgentTools.Watches.Armed
            || !AgentPermissions.Dodge || !AgentTools.ControlAllows(ControlBehavior.Survival, ControlChannels.All)
            || PvpDuel.Active || player.dead || player.gravDir != 1)
        {
            if (AgentTools.ContactEscapeActive)
            {
                ActExecutor.Stop();
                if (clearing != null || lavaItem != null) ItemUseCoordinator.Stop();
                clearing = lavaItem = null;
                AgentTools.LastContactEscape["status"] = "cancelled";
                AgentTools.LastContactEscape["end_tick"] = (long)Main.GameUpdateCount;
                DiagLog.Write("[agent_escape] cancelled");
            }
            AgentTools.ContactEscapeActive = false; attemptedDamageTick = -1; return;
        }
        if (lavaItem != null && !AgentTools.ContactEscapeActive) { ItemUseCoordinator.Stop(); lavaItem = null; }
        var hot = CurrentHotTile(player);
        if (UseEmergencyItem(player, hot.type >= 0)) return;
        if (hot.type < 0) reportedHotTile = null;
        bool touching = player.suffocating || hot.type >= 0 || Harmful(player.position, player, includeLava: false);
        if (!AgentTools.ContactEscapeActive)
        {
            var predicted = touching ? Collision.HurtTiles(player.position, player.width, player.height, player) : PredictedContact(player);
            if (predicted.type < 0) return;
            if (!touching && RecedingNav.TracksHazard(predicted.x, predicted.y, predicted.type)) return;
            if (!touching && CombatForecast.CurrentActReplayMatches(player)) return;
            var damage = AgentTools.RecentContactDamage((long)Main.GameUpdateCount);
            if (touching && damage != null && damage["tick"].GetValue<long>() == attemptedDamageTick) return;
            if (damage != null) attemptedDamageTick = damage["tick"].GetValue<long>();
            clearing = !touching ? ClearTile(player, predicted.x, predicted.y) : null;
            if (!touching && clearing == null && RecedingNav.Active && !player.wet && predicted.type == TileID.JungleThorns
                && player.statLife > 2 * TerrainInspection.ContactDamage(player, predicted.x, predicted.y))
                return;
            direction = clearing != null ? 0 : SafeSide(player, -1) ? -1 : SafeSide(player, 1) ? 1 : 0;
            clearing ??= direction == 0 ? ClearContact(player) : null;
            if (direction == 0 && clearing == null)
            {
                if (hot.type >= 0 && reportedHotTile != (hot.x, hot.y))
                {
                    reportedHotTile = (hot.x, hot.y);
                    AgentTools.Watches.Request("burning_contact", new JsonObject { ["x"] = hot.x, ["y"] = hot.y,
                        ["tile_type"] = hot.type, ["hp"] = player.statLife });
                    DiagLog.Write($"[agent_escape] burning_contact x={hot.x} y={hot.y} hp={player.statLife} no_checked_side");
                }
                else if (hot.type < 0) DiagLog.Write("[agent_escape] no_checked_side");
                return;
            }
            AgentTools.StopInputs(suspendHellConstruction: true);
            AgentTools.ContactEscapeActive = true;
            frames = clearedTiles = 0; clearingStarted = false; startX = player.position.X;
            AgentTools.LastContactEscape = new JsonObject { ["tick"] = (long)Main.GameUpdateCount, ["status"] = clearing == null ? "moving" : "clearing_contact",
                ["reason"] = player.suffocating ? "suffocation" : touching ? "contact_damage" : "predicted_contact",
                ["direction"] = direction < 0 ? "left" : direction > 0 ? "right" : "none",
                ["start_pos"] = new JsonObject { ["x"] = player.position.X, ["y"] = player.position.Y }, ["hp_start"] = player.statLife,
                ["damage_event"] = damage?.DeepClone(),
                ["predicted_tile"] = new JsonObject { ["x"] = predicted.x, ["y"] = predicted.y, ["type"] = predicted.type },
                ["hazard_tiles"] = new JsonArray(TerrainInspection.Read(2)["near_body_tiles"].AsArray()
                    .Where(tile => tile["touch_damage"].GetValue<int>() > 0).Select(tile => tile.DeepClone()).ToArray()) };
            if (clearing == null) Move();
            DiagLog.Write($"[agent_escape] start direction={direction} x={startX} hp={player.statLife}");
            return;
        }
        frames++;
        if (clearing != null && frames < 90)
        {
            if (!clearingStarted)
            {
                if (player.itemAnimation != 0 || player.itemTime != 0) return;
                clearingType = Main.tile[clearing.TargetWx, clearing.TargetWy].TileType;
                ItemUseCoordinator.Start(clearing); clearingStarted = true;
                DiagLog.Write($"[agent_escape] clear_contact x={clearing.TargetWx} y={clearing.TargetWy} type={clearingType} slot={clearing.Slot}");
                return;
            }
            var tile = Main.tile[clearing.TargetWx, clearing.TargetWy];
            if (tile.HasTile && tile.TileType == clearingType && ItemUseCoordinator.IsActive) return;
            bool removed = !tile.HasTile || tile.TileType != clearingType;
            ItemUseCoordinator.Stop(); clearing = null;
            if (removed) clearedTiles++;
            AgentTools.LastContactEscape["cleared_tiles"] = clearedTiles;
            DiagLog.Write($"[agent_escape] clear_result removed={removed} count={clearedTiles} hp={player.statLife}");
        }
        if (direction == 0 && frames < 90)
        {
            direction = SafeSide(player, -1) ? -1 : SafeSide(player, 1) ? 1 : 0;
            if (direction != 0)
            {
                startX = player.position.X; Move();
                AgentTools.LastContactEscape["status"] = "moving";
                AgentTools.LastContactEscape["direction"] = direction < 0 ? "left" : "right";
            }
            else if ((clearing = ClearContact(player)) != null)
            { clearingStarted = false; return; }
        }
        bool grounded = Collision.SolidCollision(player.position + new Vector2(0, 1), player.width, player.height);
        if (!touching && grounded || direction * (player.position.X - startX) >= 48 || frames >= 90)
        {
            ActExecutor.Stop();
            if (clearing != null) ItemUseCoordinator.Stop();
            clearing = null;
            AgentTools.ContactEscapeActive = false;
            AgentTools.LastContactEscape["status"] = "controls_released";
            AgentTools.LastContactEscape["end_tick"] = (long)Main.GameUpdateCount;
            AgentTools.LastContactEscape["frames"] = frames;
            AgentTools.LastContactEscape["contact_clear"] = !touching;
            AgentTools.LastContactEscape["grounded"] = grounded;
            AgentTools.LastContactEscape["end_pos"] = new JsonObject { ["x"] = player.position.X, ["y"] = player.position.Y };
            AgentTools.LastContactEscape["hp_end"] = player.statLife;
            DiagLog.Write($"[agent_escape] end frames={frames} clear={!touching} grounded={grounded} x={player.position.X} hp={player.statLife}");
        }
        else if (direction != 0 && !ActExecutor.IsActive) Move();
    }

    public override void OnWorldUnload()
    {
        AgentTools.ContactEscapeActive = false;
        AgentTools.LastContactEscape = null;
        var escape = escapes.Current;
        escape.attemptedDamageTick = -1;
        escape.lavaItem = null;
        escape.lavaStillFrames = 0;
        escape.reportedHotTile = null;
    }
}
