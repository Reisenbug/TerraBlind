using Terraria;
using Terraria.ModLoader;
using Terraria.ModLoader.Default;
using Terraria.ModLoader.IO;

namespace TerraBlind;

internal static class BotLoadout
{
    internal static void Apply(Player bot, Player human, bool copyStats, bool copyGear)
    {
        if (copyStats)
        {
            bot.ConsumedLifeCrystals = human.ConsumedLifeCrystals;
            bot.ConsumedLifeFruit = human.ConsumedLifeFruit;
            bot.ConsumedManaCrystals = human.ConsumedManaCrystals;
            PlayerLoader.ResetMaxStatsToVanilla(bot);
            bot.statLife = bot.statLifeMax2 = bot.statLifeMax;
            bot.statMana = bot.statManaMax2 = bot.statManaMax;
        }
        if (!copyGear) return;

        static void Copy(Item[] source, Item[] target)
        {
            for (int i = 0; i < source.Length; i++)
                target[i] = source[i].Clone();
        }

        bot.extraAccessory = human.extraAccessory;
        bot.hideMisc = human.hideMisc;
        human.hideVisibleAccessory.CopyTo(bot.hideVisibleAccessory, 0);
        Copy(human.armor, bot.armor);
        Copy(human.dye, bot.dye);
        Copy(human.miscEquips, bot.miscEquips);
        Copy(human.miscDyes, bot.miscDyes);

        var slots = human.GetModPlayer<ModAccessorySlotPlayer>();
        if (slots.SlotCount > 0)
        {
            var data = new TagCompound();
            slots.SaveData(data);
            for (int i = 0; i < human.Loadouts.Length; i++) data.Remove($"loadout_{i}");
            bot.GetModPlayer<ModAccessorySlotPlayer>().LoadData(data);
        }

        for (int i = 0; i < 10; i++)
        {
            Item item = human.inventory[i];
            if (!item.IsAir && !item.consumable && (item.damage > 0 || item.pick > 0 || item.axe > 0 || item.hammer > 0 || item.fishingPole > 0))
                bot.inventory[i] = item.Clone();
        }
    }
}
