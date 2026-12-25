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
    public override void OnSpawn(Projectile projectile, IEntitySource source) => PvpDuel.TraceShot("spawn", projectile);

    public override bool OnTileCollide(Projectile projectile, Vector2 oldVelocity)
    {
        PvpDuel.TraceShot("tile_contact", projectile);
        return true;
    }

    public override void OnKill(Projectile projectile, int timeLeft) => PvpDuel.TraceShot("end", projectile);
}

public sealed class PvpHurtEvidence : ModPlayer
{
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
