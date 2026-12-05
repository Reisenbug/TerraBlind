using Terraria;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class CombatAmmoObservation : GlobalItem
{
    public override void OnConsumeAmmo(Item weapon, Item ammo, Player player)
        => CombatLoadout.RecordAmmoUse(player, weapon, ammo);
}
