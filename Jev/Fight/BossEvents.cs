using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Terraria;
using Terraria.DataStructures;

namespace TerraBlind;

internal sealed class BossEvents
{
    internal sealed class Origin
    {
        internal string Attack, Hazard, Spawn;
        internal bool Indirect;
        internal int HazardType, Children;
        internal float MaxOffset;
        internal string Description => Attack + (Hazard == null ? "" : " spawned " + Hazard)
            + (Spawn == null ? "" : " which spawned " + Spawn)
            + (Children < 2 ? "" : $". Observed hazard spawns: {Children}, horizontal offset from projectile at spawn at most {MaxOffset:F0} px");
    }

    static readonly ConditionalWeakTable<NPC, BossEvents> encounters = new();
    readonly Dictionary<float, Origin> attacks = new();
    readonly List<(Projectile Shot, Origin Source)> cues = new();

    internal static BossEvents For(NPC boss) => encounters.GetOrCreateValue(boss);

    Origin Record(float state, string name, bool indirect)
    {
        if (attacks.TryGetValue(state, out var seen) && seen.Attack == name && seen.Indirect == indirect)
            return seen;
        if (attacks.Count >= 64) return null;
        return attacks[state] = new Origin { Attack = name, Indirect = indirect };
    }

    static Origin From(Projectile parent) => parent.GetGlobalProjectile<AgentProjectileEvidence>().BossOrigin;

    internal static Origin Track(Projectile shot, IEntitySource source)
    {
        if (source is not EntitySource_Parent parent || shot.friendly) return null;
        if (parent.Entity is NPC { boss: true } boss && shot.hostile)
        {
            var events = For(boss);
            var origin = events.Record(boss.ai[0], shot.Name, shot.damage <= 0);
            if (origin != null && origin.Indirect)
            {
                events.Prune();
                events.cues.Add((shot, origin));
            }
            return origin;
        }
        if (parent.Entity is not Projectile previous || From(previous) is not { Indirect: true } root)
            return null;
        if (previous.damage <= 0 && shot.hostile && shot.damage > 0 && (root.Hazard == null || root.HazardType == shot.type))
        {
            root.Hazard = shot.Name;
            root.HazardType = shot.type;
            root.Children++;
            root.MaxOffset = Math.Max(root.MaxOffset, Math.Abs(shot.Center.X - previous.Center.X));
            if (root.Children <= 2) DiagLog.Write($"[boss_events] {root.Description} parent={previous.Center} child={shot.Center}");
        }
        return root;
    }

    internal static void Track(NPC npc, IEntitySource source)
    {
        encounters.Remove(npc);
        if (npc.friendly || source is not EntitySource_Parent parent) return;
        if (parent.Entity is NPC { boss: true } boss)
            For(boss).Record(boss.ai[0], npc.FullName, false);
        if (parent.Entity is Projectile previous && From(previous) is { Hazard: not null, Spawn: null } root
            && previous.type == root.HazardType)
        {
            root.Spawn = npc.FullName;
            DiagLog.Write($"[boss_events] {root.Description}");
        }
    }

    void Prune() => cues.RemoveAll(c => !c.Shot.active || From(c.Shot) != c.Source);

    internal string Attack(float state) => attacks.TryGetValue(state, out var origin) ? origin.Description : null;
    internal string AttackName(float state) => attacks.TryGetValue(state, out var origin) ? origin.Attack : null;

    internal void Collect(List<string> effects)
    {
        foreach (var origin in attacks.Values)
        {
            string chain = origin.Attack + (origin.Hazard == null ? "" : " → " + origin.Hazard)
                + (origin.Spawn == null ? "" : " → " + origin.Spawn);
            if (effects.Contains(chain)) continue;
            effects.RemoveAll(old => chain.StartsWith(old + " → ", StringComparison.Ordinal));
            if (effects.Count < 24 && !effects.Exists(old => old.StartsWith(chain + " → ", StringComparison.Ordinal))) effects.Add(chain);
        }
    }

    internal string LiveCue(Player player)
    {
        Prune();
        if (cues.Count == 0) return "";
        var nearest = cues[0];
        foreach (var cue in cues)
            if (cue.Shot.DistanceSQ(player.Center) < nearest.Shot.DistanceSQ(player.Center)) nearest = cue;
        var offset = nearest.Shot.Center - player.Center;
        var velocity = nearest.Shot.velocity;
        return $"\nBoss projectiles with zero base damage: {cues.Count}. Nearest {nearest.Shot.Name} relative px ({offset.X:F0},{offset.Y:F0}) velocity ({velocity.X:F1},{velocity.Y:F1}). "
            + (nearest.Source.Hazard == null ? "Indirect effects unknown." : "Observed previously: " + nearest.Source.Description + ".");
    }
}
