using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;
using Microsoft.Xna.Framework;

namespace TerraBlind;

public sealed class PvpEvidenceSystem : ModSystem
{
    public override void OnWorldUnload() => PvpHistory.ClearRounds();
}

public sealed class PvpShotEvidence : GlobalProjectile
{
    public override void OnSpawn(Projectile projectile, IEntitySource source)
    {
        if (source is EntitySource_ItemUse use && use.Player.whoAmI == projectile.owner)
        {
            bool alt = use.Player.altFunctionUse == 2;
            int held = use.Player.GetModPlayer<PvpHurtEvidence>().HeldTicks(use.Item.type, alt);
            PvpHistory.ObserveShot("spawn", projectile, alt, held);
        }
        else PvpHistory.ObserveShot("spawn", projectile, null, parent: (source as EntitySource_Parent)?.Entity as Projectile);
    }

    public override bool OnTileCollide(Projectile projectile, Vector2 oldVelocity)
    {
        PvpDuel.TraceShot("tile_contact", projectile);
        return true;
    }

    public override void OnKill(Projectile projectile, int timeLeft) => PvpDuel.TraceShot("end", projectile);
}

public sealed class PvpHurtEvidence : ModPlayer
{
    int weapon, held;
    bool secondary;
    ulong lastPress;

    public override bool PreItemCheck()
    {
        if (Player.hostile && (Player.controlUseItem || Player.controlUseTile))
        {
            bool alt = Player.controlUseTile || Player.altFunctionUse == 2;
            held = HeldTicks(Player.HeldItem.type, alt) + 1;
            lastPress = Main.GameUpdateCount;
            weapon = Player.HeldItem.type;
            secondary = alt;
        }
        return true;
    }

    internal int HeldTicks(int item, bool alt) =>
        item == weapon && alt == secondary && Main.GameUpdateCount - lastPress <= 1 ? held : 0;

    public override void OnHurt(Player.HurtInfo info)
    {
        if (!info.PvP) return;
        var source = info.DamageSource;
        int attacker = source.SourcePlayerIndex;
        int slot = source.SourceProjectileLocalIndex;
        Projectile shot = slot >= 0 && slot < Main.projectile.Length ? Main.projectile[slot] : null;
        int identity = shot != null && shot.owner == attacker && shot.type == source.SourceProjectileType ? shot.identity : -1;
        PvpHistory.ObserveHit(Player, attacker, slot, source.SourceProjectileType, identity, info.Damage);
    }
}
