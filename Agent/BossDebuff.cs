using System;
using System.Runtime.CompilerServices;
using Terraria;

namespace TerraBlind;

internal static class BossDebuff
{
    sealed class State
    {
        internal NPC Target;
        internal int Weapon, Buff, Attempts;
        internal int Previous = -1, Slot;
        internal ulong Deadline, Retry;
        internal bool Release;

        internal void Restore(Player p)
        {
            if (Previous >= 0 && p.selectedItem == Slot) p.selectedItem = Previous;
            Previous = -1;
        }
    }

    static readonly ConditionalWeakTable<Player, State> states = new();

    internal static bool Releasing(Player p) => states.TryGetValue(p, out var s) && s.Release;

    internal static void End(Player p)
    {
        if (!states.TryGetValue(p, out var s)) return;
        if (s.Previous >= 0 && p.selectedItem == s.Slot && !p.dead && (p.itemAnimation > 0 || p.itemTime > 0))
        {
            s.Release = true;
            s.Deadline = 0;
            return;
        }
        s.Restore(p);
        states.Remove(p);
    }

    internal static bool Select(Player p, NPC boss, int weaponType, int buffType)
    {
        if (weaponType <= 0 || buffType <= 0 || boss is not { active: true }
            || buffType >= boss.buffImmune.Length || boss.buffImmune[buffType])
        {
            End(p);
            return Releasing(p);
        }
        if (!states.TryGetValue(p, out var s) || s.Target != boss || s.Weapon != weaponType || s.Buff != buffType)
        {
            End(p);
            if (Releasing(p)) return true;
            s = new State { Target = boss, Weapon = weaponType, Buff = buffType };
            states.Add(p, s);
        }
        ulong now = Main.GameUpdateCount;
        bool busy = p.itemAnimation > 0 || p.itemTime > 0;
        s.Release = false;
        int index = boss.FindBuffIndex(buffType);
        int ticks = index < 0 ? 0 : boss.buffTime[index];
        if (ticks > 0 && s.Attempts > 0)
        {
            DiagLog.Write($"[boss_debuff] active actor={p.whoAmI} npc={boss.whoAmI} buff={buffType} ticks={ticks} attempt={s.Attempts} tick={now}");
            s.Attempts = 0;
            s.Retry = 0;
        }
        if (s.Previous >= 0)
        {
            if (p.selectedItem == s.Slot && busy)
            {
                s.Deadline = 0;
                s.Release = true;
                return true;
            }
            if (p.selectedItem == s.Slot && p.HeldItem.type == weaponType && now < s.Deadline
                && ticks <= 0 && boss.CanBeChasedBy() && CombatLoadout.CanUse(p, p.HeldItem)) return true;
            s.Restore(p);
            DiagLog.Write($"[boss_debuff] restore actor={p.whoAmI} slot={p.selectedItem} used={s.Deadline == 0} tick={now}");
            return false;
        }
        if (ticks > 0 || now < s.Retry || !boss.CanBeChasedBy()) return false;
        int slot = Array.FindIndex(p.inventory, 0, 50, item => item.type == weaponType && CombatLoadout.CanUse(p, item));
        if (slot < 0 || !FightCoordinator.CanHitTarget(p, p.inventory[slot], boss.Center, boss.width / 2f)) return false;
        if (busy)
        {
            s.Release = true;
            return true;
        }
        slot = CombatLoadout.ReadySlot(p, slot);
        if (slot < 0)
        {
            s.Retry = now + 45;
            return false;
        }
        s.Previous = p.selectedItem;
        p.selectedItem = s.Slot = slot;
        s.Deadline = now + 12;
        s.Attempts = s.Attempts % 2 + 1;
        s.Retry = now + (s.Attempts == 1 ? 45UL : 180UL);
        DiagLog.Write($"[boss_debuff] select actor={p.whoAmI} npc={boss.whoAmI} weapon={weaponType} buff={buffType} attempt={s.Attempts} tick={now}");
        return true;
    }
}
