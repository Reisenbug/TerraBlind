using System;
using System.Runtime.CompilerServices;
using Terraria;

namespace TerraBlind;

internal sealed class BossMeter(string key, int buffType, Func<Player, (float Value, float Max)> read)
{
    sealed class State
    {
        public ulong NextLog, NextAttempt;
        public int Attempts;
    }

    readonly ConditionalWeakTable<Player, State> states = new();

    static bool Controlled(Player p) => p == Main.LocalPlayer && p.active && !p.dead && !Main.gameMenu
        && !Manual.On && !HostedBot.IsPiloted(p) && AgentNetwork.CanAutomate && Dodge.Fighting
        && Combat.Enabled && AgentPermissions.Attack && !PvpDuel.Active && !PlayerCombat.Active;

    static bool Full((float Value, float Max) meter) =>
        meter.Max > 0 && float.IsFinite(meter.Value) && meter.Value >= meter.Max;

    internal bool Ready(Player p, NPC boss) => Controlled(p) && boss.CanBeChasedBy(p)
        && !p.HasBuff(buffType) && Full(read(p));

    internal void Tick(Player p, NPC boss)
    {
        if (!Controlled(p)) return;
        var state = states.GetOrCreateValue(p);
        var meter = read(p);
        bool active = p.HasBuff(buffType);
        ulong now = Main.GameUpdateCount;
        if (now >= state.NextLog)
        {
            state.NextLog = now + 120;
            DiagLog.Write($"[boss-meter] actor={p.whoAmI} target={boss.whoAmI} key={key} value={meter.Value:F2}/{meter.Max:F2} active={active} tick={now}");
        }
        if (active || !Full(meter))
        {
            state.Attempts = 0;
            return;
        }
        if (state.Attempts < 2 && now >= state.NextAttempt && boss.CanBeChasedBy(p))
            ModInputSystem.TryMeterKey(p, key, this, boss);
    }

    internal void Pressed(Player p, NPC boss)
    {
        var state = states.GetOrCreateValue(p);
        ulong now = Main.GameUpdateCount;
        state.NextAttempt = now + 30;
        state.Attempts++;
        DiagLog.Write($"[boss-meter] press actor={p.whoAmI} target={boss.whoAmI} key={key} tick={now} attempt={state.Attempts} buff={buffType} confirmed={p.HasBuff(buffType)}");
    }
}
