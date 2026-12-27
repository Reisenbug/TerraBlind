using System.Reflection;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class BossTactics : ModSystem
{
    static BossMeter rage, adrenaline;
    static int weapon, debuff, zoneOwner;
    static FieldInfo center, radius;

    public override void PostSetupContent()
    {
        if (Main.dedServ || !ModLoader.TryGetMod("CalamityMod", out var mod)) return;
        BossMeter Meter(string name)
        {
            string key = $"{mod.Name}/{name}Mode";
            string value = $"Get{name}", max = $"Get{name}Max";
            return ModContent.TryFind<ModBuff>(key, out var buff)
                ? new BossMeter(key, buff.Type, p => mod.Call(value, p) is float v && mod.Call(max, p) is float m
                    ? (v, m) : default)
                : null;
        }
        rage = Meter("Rage");
        adrenaline = Meter("Adrenaline");
        if (mod.TryFind<ModItem>("EyeofMagnus", out var eye) && mod.TryFind<ModBuff>("MarkedforDeath", out var mark))
            (weapon, debuff) = (eye.Type, mark.Type);
        if (mod.TryFind<ModNPC>("Providence", out var npc))
        {
            center = npc.GetType().GetField("borderPosition", BindingFlags.Public | BindingFlags.Instance);
            radius = npc.GetType().GetField("borderRadius", BindingFlags.Public | BindingFlags.Static);
            if (center != null && radius != null) zoneOwner = npc.Type;
        }
    }

    public override void Unload()
    {
        rage = adrenaline = null;
        center = radius = null;
        weapon = debuff = zoneOwner = 0;
    }

    internal static (Vector2 Center, float Radius)? SafeZone(Player p, NPC boss)
    {
        if (zoneOwner == 0) return null;
        if (boss.type != zoneOwner)
        {
            int index = NPC.FindFirstNPC(zoneOwner);
            if (index < 0) return null;
            boss = Main.npc[index];
        }
        if (boss.target != p.whoAmI || radius.GetValue(null) is not float r || !float.IsFinite(r) || r <= 0) return null;
        return (center.GetValue(boss.ModNPC) is Vector2 pos ? pos : boss.Center, r);
    }

    internal static bool PrepareAttack(Player p, NPC boss)
    {
        if (boss is not { active: true }) return false;
        rage?.Tick(p, boss);
        adrenaline?.Tick(p, boss);
        return weapon > 0 && !Dodge.WeaponPending && BossDebuff.Select(p, boss, weapon, debuff);
    }
}
