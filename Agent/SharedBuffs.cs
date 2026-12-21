using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class SharedBuffs : ModSystem
{
    const int Lease = 2;
    readonly ConditionalWeakTable<Player, HashSet<int>> borrowed = new();

    public override void OnWorldUnload() => borrowed.Clear();

    public override void PostUpdatePlayers()
    {
        if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu || HostedBot.Player == null) return;
        var human = Main.LocalPlayer;
        if (!human.active || human.dead || human.ghost || HostedBot.IsHosted(human)) return;
        foreach (var bot in HostedBot.Players)
        {
            if (!bot.active || bot.dead || bot.ghost) continue;
            var settings = BotSettings.For(bot);
            if (settings.SharePlayerBuffs) Share(human, bot);
            if (settings.ShareBotBuffs) Share(bot, human);
        }
    }

    void Share(Player source, Player target)
    {
        var received = borrowed.GetOrCreateValue(source);
        var granted = borrowed.GetOrCreateValue(target);
        for (int i = 0; i < source.buffType.Length; i++)
        {
            int type = source.buffType[i];
            if (type <= 0 || source.buffTime[i] <= 0 || Main.debuff[type] || target.buffImmune[type]
                || Main.vanityPet[type] || Main.lightPet[type] || BuffID.Sets.BasicMountData[type] != null) continue;
            if (received.Contains(type))
            {
                if (source.buffTime[i] <= Lease) continue;
                received.Remove(type);
            }
            int slot = target.FindBuffIndex(type);
            if (slot >= 0)
            {
                if (target.buffTime[slot] > Lease) granted.Remove(type);
                else if (granted.Contains(type)) target.buffTime[slot] = Lease;
                continue;
            }
            if (Array.IndexOf(target.buffType, 0) < 0 ||
                BuffID.Sets.IsFedState[type] && Array.Exists(target.buffType, t => BuffID.Sets.IsFedState[t]) ||
                BuffID.Sets.IsAFlaskBuff[type] && Array.Exists(target.buffType, t => BuffID.Sets.IsAFlaskBuff[t])) continue;
            target.AddBuff(type, Lease, quiet: true);
            if (target.HasBuff(type)) granted.Add(type);
        }
    }
}
