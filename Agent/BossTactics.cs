using Terraria;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class BossTactics : ModSystem
{
    static BossMeter rage, adrenaline;
    static int weapon, debuff;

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
    }

    public override void Unload()
    {
        rage = adrenaline = null;
        weapon = debuff = 0;
    }

    internal static bool PrepareAttack(Player p, NPC boss)
    {
        if (boss is not { active: true }) return false;
        rage?.Tick(p, boss);
        adrenaline?.Tick(p, boss);
        return weapon > 0 && !Dodge.WeaponPending && BossDebuff.Select(p, boss, weapon, debuff);
    }
}
