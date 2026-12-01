using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind;

public static class NearbyDrops
{
    static readonly Dictionary<int, (Item Entity, long Generation)> identities = new();
    static long generation;
    public static JsonArray Read(int radius)
    {
        if (radius is < 1 or > 60) throw new ArgumentException("radius需要1..60格。");
        var player = Main.LocalPlayer;
        var drops = new JsonArray();
        var stands = new Lazy<Dictionary<(int x, int y), (int junction, int cost)>>(() => GameGather.LocalPickupStands(player));
        for (int i = 0; i < Main.maxItems; i++)
        {
            var item = Main.item[i];
            if (!item.active || item.IsAir) continue;
            float distance = Vector2.Distance(item.Center, player.Center) / 16;
            if (distance > radius) continue;
            if (!identities.TryGetValue(i, out var identity) || !ReferenceEquals(identity.Entity, item))
                identities[i] = identity = (item, ++generation);
            int x = (int)(item.Center.X / 16), y = (int)(item.Center.Y / 16);
            var drop = new JsonObject { ["who"] = i, ["item_type"] = item.type, ["name"] = item.Name,
                ["generation"] = identity.Generation,
                ["stack"] = item.stack, ["prefix"] = item.prefix, ["x"] = x, ["y"] = y, ["distance_tiles"] = distance,
                ["velocity_x"] = item.velocity.X, ["velocity_y"] = item.velocity.Y,
                ["inventory_count"] = player.inventory.Where(held => !held.IsAir && held.type == item.type).Sum(held => held.stack),
                ["can_pickup"] = player.ItemSpace(item).CanTakeItem,
                ["route_safety_assessed"] = false };
            if (drop["can_pickup"].GetValue<bool>())
            {
                var approach = GameGather.InGrabRange(player, item)
                    ? (ActExecutor.OriginCx(player), ActExecutor.OriginCy(player), 0)
                    : GameGather.PickupStand(player, item, stands.Value);
                drop["pickup_approach"] = approach is { } landing
                    ? new JsonObject { ["x"] = landing.Item1, ["y"] = landing.Item2, ["cost"] = landing.Item3 }
                    : null;
            }
            drop["properties"] = new JsonObject
            {
                ["damage"] = item.damage, ["use_time_ticks"] = item.useTime, ["use_animation_ticks"] = item.useAnimation,
                ["projectile_type"] = item.shoot, ["shoot_speed"] = item.shootSpeed,
                ["ammo_type"] = item.useAmmo, ["has_ammo"] = item.useAmmo <= 0 || player.HasAmmo(item), ["mana"] = item.mana,
                ["consumable"] = item.consumable, ["buff_type"] = item.buffType, ["buff_time_ticks"] = item.buffTime,
                ["heals_life"] = item.healLife, ["heals_mana"] = item.healMana, ["accessory"] = item.accessory,
                ["material"] = item.material, ["pick"] = item.pick, ["axe"] = item.axe, ["hammer"] = item.hammer
            };
            if (item.defense > 0)
            {
                int slot = item.headSlot >= 0 ? 0 : item.bodySlot >= 0 ? 1 : item.legSlot >= 0 ? 2 : -1;
                if (slot >= 0)
                    drop["armor"] = new JsonObject { ["slot"] = slot, ["defense"] = item.defense, ["prefix"] = item.prefix };
            }
            if (WorldGen.InWorld(x, y))
            {
                var tile = Main.tile[x, y];
                drop["liquid_amount"] = tile.LiquidAmount;
                drop["liquid_type"] = tile.LiquidType;
            }
            drops.Add(drop);
        }
        return drops;
    }
}
