using System;
using System.Linq;
using System.Text.Json.Nodes;
using Terraria;
using Terraria.Audio;
using Terraria.DataStructures;
using Terraria.ID;
using Terraria.UI;

namespace TerraBlind;

public static class PvpInventory
{
    public static JsonArray Snapshot()
    {
        var slots = new JsonArray();
        for (int slot = 0; slot < 50; slot++)
        {
            var item = ItemState(Main.LocalPlayer.inventory[slot]); item["slot"] = slot; slots.Add(item);
        }
        return slots;
    }

    static JsonObject ItemState(Item item) => new()
    { ["type"] = item.type, ["prefix"] = item.prefix, ["stack"] = item.stack, ["name"] = item.Name };

    static bool ReforgeOpen(Player player) => Main.InReforgeMenu && Main.playerInventory
        && !Main.gameMenu && player.active && !player.dead
        && player.talkNPC >= 0 && player.talkNPC < Main.maxNPCs
        && Main.npc[player.talkNPC] is { active: true, type: NPCID.GoblinTinkerer } goblin
        && Reach.CanInteract(player, (int)(goblin.Center.X / 16), (int)(goblin.Center.Y / 16));

    internal static JsonObject Reforge(JsonObject args)
    {
        var player = Main.LocalPlayer;
        if (!ReforgeOpen(player)) return new JsonObject { ["error"] = "reforge_menu_not_open" };
        var item = Main.reforgeItem;
        if (item.IsAir) return new JsonObject { ["error"] = "reforge_slot_empty" };
        string action = args["action"]?.GetValue<string>();
        if (action is not ("quote" or "roll")) return new JsonObject { ["error"] = "invalid_reforge_action" };
        int cost = item.value * item.stack;
        bool discount = true;
        if (Terraria.ModLoader.ItemLoader.ReforgePrice(item, ref cost, ref discount))
        {
            if (discount && player.discountAvailable) cost = (int)(cost * 0.8);
            cost = (int)(cost * (double)player.currentShoppingSettings.PriceAdjustment) / 3;
        }
        if (cost < 0) return new JsonObject { ["error"] = "invalid_reforge_price" };
        var before = ItemState(item);
        bool affordable = player.CanAfford(cost);
        if (action == "quote") return new JsonObject { ["ok"] = true, ["item"] = before,
            ["cost_copper"] = cost, ["affordable"] = affordable };
        if (!Matches(item, args["expected_item"])) return new JsonObject { ["error"] = "stale_slot", ["item"] = before };
        if (args["max_cost"]?.GetValue<int>() is not int max || max < cost)
            return new JsonObject { ["error"] = "reforge_budget_exceeded", ["cost_copper"] = cost };
        if (!affordable) return new JsonObject { ["error"] = "cannot_afford_reforge", ["cost_copper"] = cost };
        if (!Terraria.ModLoader.ItemLoader.CanReforge(item)) return new JsonObject { ["error"] = "reforge_rejected_by_item" };
        if (!player.BuyItem(cost)) return new JsonObject { ["error"] = "reforge_payment_failed" };
        Terraria.ModLoader.ItemLoader.PreReforge(item);
        item.ResetPrefix();
        item.Prefix(-2);
        item.position.X = player.position.X + player.width / 2f - item.width / 2f;
        item.position.Y = player.position.Y + player.height / 2f - item.height / 2f;
        Terraria.ModLoader.ItemLoader.PostReforge(item);
        PopupText.NewText(PopupTextContext.ItemReforge, item, item.stack, noStack: true);
        SoundEngine.PlaySound(in SoundID.Item37);
        return new JsonObject { ["ok"] = true, ["spent_copper"] = cost, ["before"] = before,
            ["after"] = ItemState(item), ["affix_name"] = item.AffixName(),
            ["accessory_defense"] = item.accessory && item.prefix is >= PrefixID.Hard and <= PrefixID.Warding
                ? item.prefix - PrefixID.Hard + 1 : 0 };
    }

    static bool Matches(Item item, JsonNode expected) => expected is JsonObject
        && expected["type"]?.GetValue<int>() == item.type && expected["prefix"]?.GetValue<int>() == item.prefix
        && expected["stack"]?.GetValue<int>() == item.stack;

    static bool ContainerOpen(int id) => id is >= -5 and <= -2
        || id >= 0 && id < Main.chest.Length && Main.chest[id] != null;

    internal static JsonObject TransferContainer(JsonObject args)
    {
        var p = Main.LocalPlayer;
        int id = p.chest;
        if (!ContainerOpen(id) || !Main.playerInventory) return new JsonObject { ["error"] = "container_not_open" };
        if (args["expected_container"]?.GetValue<int>() != id)
            return new JsonObject { ["error"] = "container_changed", ["container"] = id };
        if (Main.gameMenu || !p.active || p.dead || Main.editChest || p.itemAnimation != 0 || p.itemTime != 0
            || ItemUseCoordinator.IsActive || PlaceAnywhere.IsRunning)
            return new JsonObject { ["error"] = "inventory_busy" };
        string direction = args["direction"]?.GetValue<string>();
        int type = args["item_type"]?.GetValue<int>() ?? 0, wanted = args["count"]?.GetValue<int>() ?? 0;
        int? prefix = args["prefix"]?.GetValue<int>();
        if (direction is not ("take" or "deposit") || type <= 0 || wanted <= 0 || prefix < 0)
            return new JsonObject { ["error"] = "invalid_container_transfer" };

        ChestUI.GetContainerUsageInfo(out bool syncChest, out var chest);
        bool take = direction == "take";
        var source = take ? chest : p.inventory;
        var target = take ? p.inventory : chest;
        int sourceCount = take ? chest.Length : 50, targetCount = take ? 50 : chest.Length;
        var sourceChanged = new System.Collections.Generic.HashSet<int>();
        var targetChanged = new System.Collections.Generic.HashSet<int>();
        bool available = false;
        int moved = 0;
        for (int from = 0; from < sourceCount && moved < wanted; from++)
        {
            var item = source[from];
            if (item.IsAir || item.type != type || prefix.HasValue && item.prefix != prefix
                || !take && (item.favorited || ChestUI.IsBlockedFromTransferIntoChest(item, chest))) continue;
            available = true;
            for (int pass = 0; pass < 2 && !item.IsAir && moved < wanted; pass++)
            for (int to = 0; to < targetCount && !item.IsAir && moved < wanted; to++)
            {
                var destination = target[to];
                bool empty = destination.IsAir;
                if (pass == 0 && (empty || destination.type != type || destination.stack >= destination.maxStack
                    || !Terraria.ModLoader.ItemLoader.CanStack(destination, item)) || pass == 1 && !empty) continue;
                int count = Math.Min(wanted - moved, Math.Min(item.stack, empty ? item.maxStack : destination.maxStack - destination.stack));
                if (count <= 0) continue;
                int before = item.stack;
                if (empty)
                    target[to] = Terraria.ModLoader.ItemLoader.TransferWithLimit(item, count);
                else
                {
                    Terraria.ModLoader.ItemLoader.StackItems(destination, item, out _, numToTransfer: count);
                    if (item.stack <= 0) item.TurnToAir();
                }
                int amount = before - (item.IsAir ? 0 : item.stack);
                if (amount <= 0) continue;
                moved += amount;
                sourceChanged.Add(from);
                targetChanged.Add(to);
            }
        }
        if (moved > 0)
        {
            if (syncChest)
                foreach (int index in take ? sourceChanged : targetChanged)
                    NetMessage.SendData(MessageID.SyncChestItem, number: id, number2: index);
            if (Main.netMode == NetmodeID.MultiplayerClient)
                foreach (int index in take ? targetChanged : sourceChanged)
                    NetMessage.SendData(MessageID.SyncEquipment, number: p.whoAmI, number2: index);
            Recipe.FindRecipes();
            PvpDuel.InventoryChanged();
        }
        return new JsonObject
        {
            ["ok"] = moved == wanted, ["outcome"] = moved == wanted ? "transferred" : moved > 0 ? "partial" : "unchanged",
            ["error"] = moved == wanted ? null : !available ? "transfer_source_unavailable" : "transfer_incomplete",
            ["transferred"] = moved, ["requested"] = wanted, ["container"] = id
        };
    }

    internal static JsonObject ContainerAction(string action, JsonObject args)
    {
        var player = Main.LocalPlayer;
        int id = player.chest;
        if (!ContainerOpen(id)) return new JsonObject { ["error"] = "container_not_open" };
        if (args["expected_container"]?.GetValue<int>() != id)
            return new JsonObject { ["error"] = "container_changed", ["container"] = id };
        if (!Main.playerInventory) return new JsonObject { ["error"] = "inventory_closed" };
        if (Main.gameMenu || !player.active || player.dead || Main.editChest)
            return new JsonObject { ["error"] = "inventory_busy" };

        ChestUI.GetContainerUsageInfo(out _, out var contents);
        static (int, int, int) Fingerprint(Item item) => (item.type, item.prefix, item.stack);
        var before = contents.Select(Fingerprint).ToArray();
        var nameBefore = id >= 0 ? Main.chest[id].name : null;
        bool vacuumBefore = player.IsVoidVaultEnabled;
        switch (action)
        {
            case "deposit_all": ChestUI.DepositAll(ContainerTransferContext.FromUnknown(player)); break;
            case "quick_stack": ChestUI.QuickStack(ContainerTransferContext.FromUnknown(player)); break;
            case "restock": ChestUI.Restock(); break;
            case "sort_items": ItemSorting.SortChest(); break;
            case "rename":
                if (id < 0) return new JsonObject { ["error"] = "container_cannot_rename" };
                if (args["name"]?.GetValue<string>() is not string name || name.Length > 63)
                    return new JsonObject { ["error"] = "invalid_container_name" };
                RenameContainer(player, name);
                break;
            case "toggle_void_vacuum":
                if (id != -5) return new JsonObject { ["error"] = "void_vault_not_open" };
                player.IsVoidVaultEnabled = !vacuumBefore;
                break;
            default: return new JsonObject { ["error"] = "invalid_container_action" };
        }
        Recipe.FindRecipes();
        int changed = contents.Where((item, index) => Fingerprint(item) != before[index]).Count();
        string nameAfter = id >= 0 ? Main.chest[id].name : null;
        if (changed > 0) PvpDuel.InventoryChanged();
        return new JsonObject { ["ok"] = true, ["container"] = id, ["changed_slots"] = changed,
            ["outcome"] = changed > 0 || nameAfter != nameBefore || player.IsVoidVaultEnabled != vacuumBefore ? "changed" : "unchanged",
            ["name"] = nameAfter, ["void_vacuum_enabled"] = id == -5 ? player.IsVoidVaultEnabled : null };
    }

    static void RenameContainer(Player player, string name)
    {
        var chest = Main.chest[player.chest];
        var tile = Main.tile[chest.x, chest.y];
        var saved = (Main.npcChatText, Main.defaultChestName);
        try
        {
            Main.defaultChestName = tile.TileType switch
            {
                TileID.Containers => Lang.chestType[tile.TileFrameX / 36].Value,
                TileID.Containers2 when tile.TileFrameX / 36 == 4 => Lang.GetItemNameValue(ItemID.DeadMansChest),
                TileID.Containers2 => Lang.chestType2[tile.TileFrameX / 36].Value,
                TileID.Dressers => Lang.dresserType[tile.TileFrameX / 54].Value,
                _ => Terraria.ModLoader.TileLoader.DefaultContainerName(tile.TileType, tile.TileFrameX, tile.TileFrameY)
            };
            Main.npcChatText = name;
            ChestUI.RenameChestSubmit(player);
        }
        finally { (Main.npcChatText, Main.defaultChestName) = saved; }
    }

    public static JsonObject OpenShop(JsonObject args, bool buy) => Trade(args, buy ? "buy" : "list");

    internal static JsonObject SellFromShop(JsonObject args) => Trade(args, "sell");

    static JsonObject Trade(JsonObject args, string operation)
    {
        var player = Main.LocalPlayer;
        int npc = player.talkNPC;
        if (Main.gameMenu || player.dead || !player.active || !Main.playerInventory || Main.npcShop <= 0
            || npc < 0 || npc >= Main.npc.Length || Main.npc[npc] is not { active: true } vendor
            || Main.instance.shop[Main.npcShop]?.item is not Item[] stock)
            return new JsonObject { ["error"] = "shop_not_open" };
        var range = new Microsoft.Xna.Framework.Rectangle((int)player.Center.X - Player.tileRangeX * 16,
            (int)player.Center.Y - Player.tileRangeY * 16, Player.tileRangeX * 32, Player.tileRangeY * 32);
        if (!range.Intersects(vendor.Hitbox)) return new JsonObject { ["error"] = "npc_out_of_reach" };
        long Price(Item item)
        {
            player.GetItemExpectedPrice(item, out _, out long price);
            return price;
        }
        if (operation == "list")
        {
            var items = new JsonArray();
            for (int i = 0; i < stock.Length; i++)
                if (stock[i] is { IsAir: false } item)
                    items.Add(new JsonObject { ["slot"] = i, ["item"] = ItemState(item),
                        ["unit_price"] = Price(item), ["currency"] = item.shopSpecialCurrency, ["finite_stock"] = item.buyOnce });
            var sellable = new JsonArray();
            for (int i = 0; i < 50; i++)
            {
                var item = player.inventory[i];
                if (!CanSell(item)) continue;
                long price = Shop.SellUnit(player, item);
                if (price > 0) sellable.Add(new JsonObject { ["slot"] = i, ["item"] = ItemState(item), ["unit_price"] = price });
            }
            return new JsonObject { ["npc"] = npc, ["npc_type"] = vendor.type, ["shop"] = Main.npcShop,
                ["items"] = items, ["sell_items"] = sellable, ["money"] = Shop.Money(player) };
        }
        if (args["npc"]?.GetValue<int>() != npc || args["npc_type"]?.GetValue<int>() != vendor.type
            || args["shop"]?.GetValue<int>() != Main.npcShop)
            return new JsonObject { ["error"] = "shop_changed" };
        if (player.itemAnimation > 0 || player.itemTime > 0) return new JsonObject { ["error"] = "inventory_busy" };
        if (operation == "sell") return SellAtShop(player, args);
        int slot = args["slot"]?.GetValue<int>() ?? -1, type = args["expected_type"]?.GetValue<int>() ?? 0;
        int count = args["count"]?.GetValue<int>() ?? 1;
        long offered = args["unit_price"]?.GetValue<long>() ?? -1;
        if (slot < 0 || slot >= stock.Length || type <= 0 || offered < 0 || count is < 1 or > 100)
            return new JsonObject { ["error"] = "invalid_shop_order" };
        if (!Main.mouseItem.IsAir || ItemSlot.ShiftInUse) return new JsonObject { ["error"] = "shop_cursor_busy" };
        var input = (Main.mouseRight, Main.mouseRightRelease, Main.stackSplit, Main.superFastStack);
        int bought = 0;
        string reason = "";
        try
        {
            Main.mouseRight = Main.mouseRightRelease = true;
            Main.superFastStack = 0;
            for (; bought < count; bought++)
            {
                var item = stock[slot];
                if (item.IsAir || item.type != type || Price(item) != offered) { reason = "offer_changed"; break; }
                if (!Main.mouseItem.IsAir && Main.mouseItem.stack >= Main.mouseItem.maxStack) { reason = "cursor_stack_full"; break; }
                if (!player.CanAfford(offered, item.shopSpecialCurrency)) { reason = "insufficient_funds"; break; }
                Main.stackSplit = 0;
                ItemSlot.RightClick(stock, ItemSlot.Context.ShopItem, slot);
                if (Main.mouseItem.type != type || Main.mouseItem.stack != bought + 1) { reason = "purchase_not_observed"; break; }
            }
        }
        finally { (Main.mouseRight, Main.mouseRightRelease, Main.stackSplit, Main.superFastStack) = input; }
        return new JsonObject { ["ok"] = bought > 0, ["outcome"] = bought == count ? "bought" : bought > 0 ? "partial" : "not_bought",
            ["bought"] = bought, ["wanted"] = count, ["reason"] = reason, ["cursor"] = ItemState(Main.mouseItem) };
    }

    static bool CanSell(Item item) => !item.IsAir && !item.favorited && item.type is not (>= ItemID.CopperCoin and <= ItemID.PlatinumCoin);

    static JsonObject SellAtShop(Player player, JsonObject args)
    {
        int slot = args["slot"]?.GetValue<int>() ?? -1;
        if (slot is < 0 or >= 50) return new JsonObject { ["error"] = "invalid_slot_address" };
        var item = player.inventory[slot];
        if (!CanSell(item) || !Matches(item, args["expected_item"]))
            return new JsonObject { ["error"] = "sale_item_changed", ["actual"] = ItemState(item) };
        long price = Shop.SellUnit(player, item);
        if (price <= 0 || args["unit_price"]?.GetValue<long>() != price)
            return new JsonObject { ["error"] = "sale_quote_changed", ["unit_price"] = price };
        var soldItem = ItemState(item);
        long before = Shop.Money(player);
        ItemSlot.SellOrTrash(player.inventory, ItemSlot.Context.InventoryItem, slot);
        long after = Shop.Money(player);
        if (!player.inventory[slot].IsAir) return new JsonObject { ["error"] = "sale_not_observed" };
        PvpDuel.InventoryChanged();
        return new JsonObject { ["ok"] = true, ["outcome"] = "sold", ["item"] = soldItem, ["gained"] = after - before, ["money"] = after };
    }

    public static JsonObject Slot(JsonObject args, bool click)
    {
        var player = Main.LocalPlayer;
        int index = args["slot"]?.GetValue<int>() ?? -1;
        string section = args["section"]?.GetValue<string>();
        Item[] slots = player.inventory;
        int context;
        switch (section)
        {
            case "inventory" when index is >= 0 and < 50: context = ItemSlot.Context.InventoryItem; break;
            case "coin" when index is >= 0 and < 4: index += 50; context = ItemSlot.Context.InventoryCoin; break;
            case "ammo" when index is >= 0 and < 4: index += 54; context = ItemSlot.Context.InventoryAmmo; break;
            case "equipment" or "vanity" when index is >= 0 and < 10:
                context = section == "equipment"
                    ? index < 3 ? ItemSlot.Context.EquipArmor : ItemSlot.Context.EquipAccessory
                    : index < 3 ? ItemSlot.Context.EquipArmorVanity : ItemSlot.Context.EquipAccessoryVanity;
                if (section == "vanity") index += 10;
                slots = player.armor;
                if (click && !player.IsItemSlotUnlockedAndUsable(index >= 10 ? index - 10 : index))
                    return new JsonObject { ["error"] = "equipment_slot_locked" };
                break;
            case "container" when index >= 0:
                if (!ContainerOpen(player.chest))
                    return new JsonObject { ["error"] = "container_not_open" };
                if (click && args["expected_container"]?.GetValue<int>() != player.chest)
                    return new JsonObject { ["error"] = "container_changed", ["container"] = player.chest };
                ChestUI.GetContainerUsageInfo(out _, out slots);
                context = player.chest switch
                {
                    >= 0 => ItemSlot.Context.ChestItem,
                    -5 => ItemSlot.Context.VoidItem,
                    _ => ItemSlot.Context.BankItem
                };
                break;
            case "trash" when index == 0: slots = new[] { player.trashItem }; context = ItemSlot.Context.TrashItem; break;
            case "reforge" when index == 0:
                if (!ReforgeOpen(player)) return new JsonObject { ["error"] = "reforge_menu_not_open" };
                slots = new[] { Main.reforgeItem }; context = ItemSlot.Context.PrefixItem; break;
            default: return new JsonObject { ["error"] = "invalid_slot_address" };
        }
        if (index >= slots.Length) return new JsonObject { ["error"] = "invalid_slot_address" };
        JsonObject State() => new()
        {
            ["item"] = ItemState(slots[index]), ["cursor"] = ItemState(Main.mouseItem),
            ["container"] = section == "container" ? player.chest : null
        };
        if (!click) return State();
        if (!Main.playerInventory) return new JsonObject { ["error"] = "inventory_closed" };
        if (Main.gameMenu || !player.active || player.dead || player.itemAnimation != 0 || player.itemTime != 0
            || ItemUseCoordinator.IsActive || PlaceAnywhere.IsRunning)
            return new JsonObject { ["error"] = "inventory_busy" };
        var before = State();
        if (!Matches(slots[index], args["expected_item"]) || !Matches(Main.mouseItem, args["expected_cursor"]))
            return new JsonObject { ["error"] = "stale_slot", ["actual"] = before };
        string button = args["button"]?.GetValue<string>();
        if (button is not ("left" or "right")) return new JsonObject { ["error"] = "invalid_slot_button" };
        var mouse = (Main.mouseLeft, Main.mouseLeftRelease, Main.mouseRight, Main.mouseRightRelease);
        try
        {
            Main.mouseLeft = Main.mouseLeftRelease = button == "left";
            Main.mouseRight = Main.mouseRightRelease = button == "right";
            if (button == "left") ItemSlot.LeftClick(slots, context, index);
            else ItemSlot.RightClick(slots, context, index);
            if (section == "trash") player.trashItem = slots[index];
            if (section == "reforge") Main.reforgeItem = slots[index];
        }
        finally { (Main.mouseLeft, Main.mouseLeftRelease, Main.mouseRight, Main.mouseRightRelease) = mouse; }
        var after = State();
        bool changed = !JsonNode.DeepEquals(before, after);
        if (changed) PvpDuel.InventoryChanged();
        return new JsonObject { ["ok"] = true, ["outcome"] = changed ? "changed" : "unchanged",
            ["before"] = before, ["after"] = after };
    }

    public static JsonObject Review()
    {
        var player = Main.LocalPlayer;
        JsonObject Describe(Item item, int slot)
        {
            var fact = ItemState(item);
            fact["slot"] = slot; fact["favorited"] = item.favorited;
            fact["defense"] = item.defense; fact["accessory"] = item.accessory;
            fact["armor_slot"] = item.headSlot >= 0 ? 0 : item.bodySlot >= 0 ? 1 : item.legSlot >= 0 ? 2 : null;
            fact["damage"] = item.damage; fact["pick"] = item.pick; fact["axe"] = item.axe; fact["hammer"] = item.hammer;
            fact["create_tile"] = item.createTile;
            fact["material"] = item.material; fact["consumable"] = item.consumable;
            fact["can_open"] = Terraria.ModLoader.ItemLoader.CanRightClick(item);
            fact["heal_life"] = item.healLife; fact["use_ammo"] = item.useAmmo;
            return fact;
        }
        return new JsonObject
        {
            ["trash"] = ItemState(player.trashItem),
            ["inventory"] = new JsonArray(Enumerable.Range(0, 50).Where(i => !player.inventory[i].IsAir)
                .Select(i => (JsonNode)Describe(player.inventory[i], i)).ToArray()),
            ["empty_slots"] = new JsonArray(Enumerable.Range(0, 50).Where(i => player.inventory[i].IsAir)
                .Select(i => (JsonNode)JsonValue.Create(i)).ToArray()),
            ["equipment"] = new JsonArray(Enumerable.Range(0, 10).Select(i =>
            {
                var fact = Describe(player.armor[i], i);
                fact["unlocked"] = player.IsItemSlotUnlockedAndUsable(i);
                fact["kind"] = i < 3 ? new[] { "head", "body", "legs" }[i] : "accessory";
                return (JsonNode)fact;
            }).ToArray()),
            ["detail"] = "属性是物品基础值，不是装备收益评分。特殊效果用item_info查询；按当前目标决定保留、换装或丢弃。"
        };
    }

    public static JsonObject Drop(JsonObject args) => Transfer(args, "drop");

    public static JsonObject Trash(JsonObject args) => Transfer(args, "trash");

    internal static JsonObject Give(JsonObject args) => Transfer(args, "give");

    public static JsonObject Open(JsonObject args)
    {
        var player = Main.LocalPlayer;
        int slot = args["slot"]?.GetValue<int>() ?? -1;
        if (slot is < 0 or >= 50) return new JsonObject { ["error"] = "invalid_inventory_slot" };
        if (Main.gameMenu || !player.active || player.dead || player.itemAnimation != 0 || player.itemTime != 0
            || !Main.mouseItem.IsAir || ItemUseCoordinator.IsActive || PlaceAnywhere.IsRunning)
            return new JsonObject { ["error"] = "inventory_busy" };
        var item = player.inventory[slot]; var expected = args["expected"];
        if (expected is not JsonObject || expected["type"]?.GetValue<int>() != item.type
            || expected["prefix"]?.GetValue<int>() != item.prefix || expected["stack"]?.GetValue<int>() != item.stack)
            return new JsonObject { ["error"] = "stale_inventory", ["actual"] = ItemState(item) };
        if (!Terraria.ModLoader.ItemLoader.CanRightClick(item)) return new JsonObject { ["error"] = "item_not_openable" };
        var before = ItemState(item);
        var mouse = (Main.mouseRight, Main.mouseRightRelease);
        try
        {
            Main.mouseRight = Main.mouseRightRelease = true;
            Terraria.UI.ItemSlot.RightClick(player.inventory, 0, slot);
        }
        finally { (Main.mouseRight, Main.mouseRightRelease) = mouse; }
        var after = player.inventory[slot];
        int consumed = before["stack"].GetValue<int>() - (after.type == before["type"].GetValue<int>() ? after.stack : 0);
        return new JsonObject { ["ok"] = consumed > 0, ["outcome"] = consumed > 0 ? "opened" : "not_consumed",
            ["consumed"] = consumed, ["item_before"] = before, ["item_after"] = ItemState(after) };
    }

    static JsonObject Transfer(JsonObject args, string operation)
    {
        var player = Main.LocalPlayer;
        int slot = args["slot"]?.GetValue<int>() ?? -1;
        if (slot is < 0 or >= 50) return new JsonObject { ["error"] = "invalid_inventory_slot" };
        if (Main.gameMenu || !player.active || player.dead || player.itemAnimation != 0 || player.itemTime != 0
            || !Main.mouseItem.IsAir || ItemUseCoordinator.IsActive || PlaceAnywhere.IsRunning)
            return new JsonObject { ["error"] = "inventory_busy" };
        var item = player.inventory[slot];
        var expected = args["expected"];
        if (expected is not JsonObject || expected["type"]?.GetValue<int>() != item.type
            || expected["prefix"]?.GetValue<int>() != item.prefix || expected["stack"]?.GetValue<int>() != item.stack)
            return new JsonObject { ["error"] = "stale_inventory", ["actual"] = ItemState(item) };
        if (item.IsAir || item.favorited) return new JsonObject { ["error"] = item.IsAir ? "empty_slot" : "favorited_item" };
        if (operation == "give")
        {
            int count = args["count"]?.GetValue<int>() ?? 0;
            if (count < 1 || count > item.stack) return new JsonObject { ["error"] = "invalid_quantity" };
            var human = Main.player.FirstOrDefault(p => p != null && p.active && HostedBot.CanAssistHuman(player, p));
            if (human == null) return new JsonObject { ["error"] = "no_friendly_human" };
            if (!NativeAgent.WithinReach(player, human))
                return new JsonObject { ["error"] = "recipient_out_of_reach", ["x"] = (int)(human.Center.X / 16), ["y"] = (int)(human.Bottom.Y / 16) - 1 };
            int type = item.type, prefix = item.prefix;
            int Received() => human.inventory.Take(50).Where(i => i.type == type && i.prefix == prefix).Sum(i => i.stack);
            int previous = Received();
            bool sent = NativeAgent.HandOver(player, human, slot, count);
            int delivered = Received() - previous;
            if (delivered > 0) PvpDuel.InventoryChanged();
            bool ok = sent && delivered == count;
            return new JsonObject { ["ok"] = ok, ["recipient"] = human.whoAmI, ["item_type"] = type,
                ["delivered"] = delivered, ["after"] = ItemState(player.inventory[slot]),
                ["error"] = ok ? null : "transfer_incomplete" };
        }
        if (operation == "trash")
        {
            var expectedTrash = args["expected_trash"];
            if (expectedTrash is not JsonObject || expectedTrash["type"]?.GetValue<int>() != player.trashItem.type
                || expectedTrash["prefix"]?.GetValue<int>() != player.trashItem.prefix
                || expectedTrash["stack"]?.GetValue<int>() != player.trashItem.stack)
                return new JsonObject { ["error"] = "stale_trash", ["actual"] = ItemState(player.trashItem) };
            var replaced = ItemState(player.trashItem);
            player.trashItem = item;
            player.inventory[slot] = new Item();
            if (Main.netMode == NetmodeID.MultiplayerClient)
                NetMessage.SendData(MessageID.SyncEquipment, number: player.whoAmI, number2: slot);
            PvpDuel.InventoryChanged();
            return new JsonObject { ["ok"] = true, ["outcome"] = "trashed", ["slot"] = slot,
                ["after"] = ItemState(player.inventory[slot]), ["trash"] = ItemState(player.trashItem),
                ["replaced"] = replaced, ["detail"] = "整叠移入垃圾桶，不生成地面掉落；旧垃圾被覆盖。当前垃圾桶物品仍可在游戏界面取回。" };
        }
        if (!Main.item.Take(Main.maxItems).Any(i => !i.active)) return new JsonObject { ["error"] = "world_item_capacity" };
        var before = ItemState(item);
        player.DropSelectedItem(slot, ref player.inventory[slot]);
        int dropped = Array.FindIndex(Main.item, i => ReferenceEquals(i, item) && i.active);
        bool verified = player.inventory[slot].IsAir && dropped >= 0;
        JsonObject spawn = dropped < 0 ? null : new JsonObject
        {
            ["x"] = Main.item[dropped].position.X, ["y"] = Main.item[dropped].position.Y,
            ["vx"] = Main.item[dropped].velocity.X, ["vy"] = Main.item[dropped].velocity.Y
        };
        if (Main.netMode == NetmodeID.MultiplayerClient)
            NetMessage.SendData(MessageID.SyncEquipment, number: player.whoAmI, number2: slot);
        PvpDuel.InventoryChanged();
        return new JsonObject { ["ok"] = verified, ["slot"] = slot, ["before"] = before,
            ["after"] = ItemState(player.inventory[slot]), ["world_item"] = dropped >= 0 ? dropped : null,
            ["spawn_pixels"] = spawn,
            ["outcome"] = verified ? "dropped" : "drop_unverified",
            ["detail"] = "整叠按原版规则丢到地上，不是销毁；之后可能被重新拾取。" };
    }

    public static JsonObject Swap(JsonObject args)
    {
        int src = args["src"]?.GetValue<int>() ?? -1, dst = args["dst"]?.GetValue<int>() ?? -1;
        var self = Main.LocalPlayer;
        if (src < 0 || src >= 50 || dst < 0 || dst >= 50 || src == dst) return new JsonObject { ["error"] = "invalid_inventory_slots" };
        if (self.dead || self.itemAnimation != 0 || self.itemTime != 0 || ItemUseCoordinator.IsActive || PlaceAnywhere.IsRunning)
            return new JsonObject { ["error"] = "inventory_busy" };
        bool Matches(Item item, JsonNode expected) => expected is JsonObject
            && expected["type"]?.GetValue<int>() == item.type && expected["prefix"]?.GetValue<int>() == item.prefix
            && expected["stack"]?.GetValue<int>() == item.stack;
        if (!Matches(self.inventory[src], args["expected_src"]) || !Matches(self.inventory[dst], args["expected_dst"]))
            return new JsonObject { ["error"] = "stale_inventory", ["src_item"] = ItemState(self.inventory[src]), ["dst_item"] = ItemState(self.inventory[dst]) };
        return SwapSlots(src, dst);
    }

    public static JsonObject SwapSlots(int src, int dst)
    {
        var self = Main.LocalPlayer;
        if (src < 0 || src >= self.inventory.Length || dst < 0 || dst >= self.inventory.Length || src == dst)
            return new JsonObject { ["error"] = "invalid_inventory_slots" };
        var before = new JsonObject { ["src"] = ItemState(self.inventory[src]), ["dst"] = ItemState(self.inventory[dst]) };
        (self.inventory[src], self.inventory[dst]) = (self.inventory[dst], self.inventory[src]);
        if (Main.netMode == NetmodeID.MultiplayerClient)
        {
            NetMessage.SendData(MessageID.SyncEquipment, number: self.whoAmI, number2: src);
            NetMessage.SendData(MessageID.SyncEquipment, number: self.whoAmI, number2: dst);
        }
        PvpDuel.InventoryChanged();
        return new JsonObject { ["ok"] = true, ["src"] = src, ["dst"] = dst, ["before"] = before,
            ["after"] = new JsonObject { ["src"] = ItemState(self.inventory[src]), ["dst"] = ItemState(self.inventory[dst]) } };
    }
}
