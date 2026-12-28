using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class AgentProjectileEvidence : GlobalProjectile
{
    internal const int AccelerationHorizon = 48;
    public override bool InstancePerEntity => true;
    public NPC SourceNpc { get; private set; }
    internal BossEvents.Origin BossOrigin { get; private set; }
    internal bool PreserveTileObjects { get; private set; }
    uint lastMotionTick;
    int consecutiveSamples;
    Vector2 lastVelocity, velocityChange, measuredAcceleration;
    JevariaCombat.ProjectileAim.Flight flight;
    Vector2 origin, direction, shotOffset, aimedOffset;
    int age;
    public override void OnSpawn(Projectile projectile, IEntitySource source)
    {
        BossOrigin = BossEvents.Track(projectile, source);
        consecutiveSamples = 0;
        flight = null;
        if (source is EntitySource_ItemUse itemUse && itemUse.Player == Main.LocalPlayer &&
            projectile.owner == itemUse.Player.whoAmI && PvpDuel.Active)
            PvpDuel.ObserveItemShot(projectile.ModProjectile?.FullName ?? "Terraria/" + projectile.type);
        if (source is EntitySource_ItemUse use && projectile.friendly && projectile.damage > 0
            && projectile.owner == use.Player.whoAmI && projectile.velocity.LengthSquared() > 0)
        {
            flight = JevariaCombat.ProjectileAim.MatchFlight(use.Player, use.Item, projectile);
            if (flight != null)
            {
                origin = projectile.Center;
                direction = Vector2.Normalize(projectile.velocity);
                shotOffset = origin - use.Player.MountedCenter;
                aimedOffset = Main.MouseWorld - use.Player.MountedCenter;
                age = 0;
            }
        }
        PreserveTileObjects = source is EntitySource_Parent { Entity: Projectile previous }
            ? previous.GetGlobalProjectile<AgentProjectileEvidence>().PreserveTileObjects
            : HostedBot.GetPlayer(projectile.owner) is { } owner && HostedBot.PreservesTileObjects(owner);
        SourceNpc = source is EntitySource_Parent { Entity: NPC npc } ? npc
            : source is EntitySource_Parent { Entity: Projectile parent }
                ? parent.GetGlobalProjectile<AgentProjectileEvidence>().SourceNpc : null;
    }

    public override void PostAI(Projectile projectile)
    {
        if (flight != null && projectile.numUpdates == -1)
        {
            if (++age == 2 && projectile.Center == origin)
            {
                flight.ObservePlacement(shotOffset, aimedOffset);
                flight = null;
            }
            else if (!flight.Record(age, projectile.Center + projectile.velocity - origin, direction))
                flight = null;
        }
        if (!projectile.hostile || projectile.damage <= 0 || projectile.extraUpdates != 0) return;
        uint tick = Main.GameUpdateCount;
        var velocity = projectile.velocity;
        if (consecutiveSamples == 0 || tick - lastMotionTick != 1)
        {
            consecutiveSamples = 1;
            measuredAcceleration = Vector2.Zero;
        }
        else
        {
            var change = velocity - lastVelocity;
            measuredAcceleration = consecutiveSamples >= 2 && Vector2.DistanceSquared(change, velocityChange) < .0004f
                ? change : Vector2.Zero;
            velocityChange = change;
            consecutiveSamples = 2;
        }
        lastMotionTick = tick;
        lastVelocity = velocity;
    }

    internal static Vector2 Acceleration(Projectile projectile)
    {
        var sample = projectile.GetGlobalProjectile<AgentProjectileEvidence>();
        return Main.GameUpdateCount - sample.lastMotionTick <= 1 && sample.lastVelocity == projectile.velocity
            ? sample.measuredAcceleration : Vector2.Zero;
    }

    internal static Vector2 Project(Vector2 center, Vector2 velocity, Vector2 acceleration, int ticks)
    {
        if (acceleration == Vector2.Zero) return center + velocity * ticks;
        int accelerating = System.Math.Min(AccelerationHorizon, ticks);
        float steps = accelerating * (2 * ticks - accelerating + 1) / 2f;
        return center + velocity * ticks + acceleration * steps;
    }
}

public class AgentDamageEvidence : ModPlayer
{
    public override void OnExtraJumpStarted(ExtraJump jump, ref bool playSound)
    {
        if (Dodge.Fighting && Player == Main.LocalPlayer)
            DiagLog.Write($"[dodge] extra jump actor={Player.whoAmI} jump={jump.FullName}");
    }

    public override void OnHurt(Player.HurtInfo info)
    {
        Dodge.RecordHit(Player, info.Damage);
        BattleJournal.Hurt(Player, info);
        Record("hurt", info.Damage, info.DamageSource);
    }

    public override void Kill(double damage, int hitDirection, bool pvp, PlayerDeathReason damageSource)
    {
        BattleJournal.End(Player, "Death");
        Record("death", damage, damageSource);
    }

    void Record(string kind, double damage, PlayerDeathReason source)
    {
        bool subject = NativeAgent.IsDamageSubject(Player);
        if (!subject && (Main.netMode != Terraria.ID.NetmodeID.SinglePlayer || kind != "hurt")) return;
        NPC attacker = source.SourceNPCIndex >= 0 && source.SourceNPCIndex < Main.maxNPCs ? Main.npc[source.SourceNPCIndex] : null;
        bool projectile = attacker == null;
        if (projectile && source.SourceProjectileLocalIndex >= 0 && source.SourceProjectileLocalIndex < Main.maxProjectiles)
            attacker = Main.projectile[source.SourceProjectileLocalIndex].GetGlobalProjectile<AgentProjectileEvidence>().SourceNpc;
        if (!subject)
        {
            AgentTools.RecordTeammateHit(Player, attacker, damage, projectile);
            return;
        }
        using var context = new HostedAgentContext(HostedBot.GetPlayer(Player.whoAmI));
        AgentTools.LastDamage = new JsonObject { ["kind"] = kind, ["tick"] = (long)Main.GameUpdateCount, ["player_slot"] = Player.whoAmI,
            ["damage"] = damage, ["hp_at_hook"] = Player.statLife,
            ["pos_tiles"] = new JsonObject { ["x"] = Player.Center.X / 16, ["y"] = Player.Center.Y / 16 },
            ["projectile_type"] = source.SourceProjectileType,
            ["npc_type"] = source.SourceNPCIndex >= 0 && source.SourceNPCIndex < Main.maxNPCs ? Main.npc[source.SourceNPCIndex].type : -1,
            ["other_source"] = source.SourceOtherIndex };
        if (attacker != null && attacker.whoAmI >= 0 && attacker.whoAmI < Main.maxNPCs
            && ReferenceEquals(Main.npc[attacker.whoAmI], attacker))
            AgentTools.LastDamage["attacker"] = new JsonObject { ["npc_index"] = attacker.whoAmI, ["npc_type"] = attacker.type,
                ["via"] = source.SourceNPCIndex >= 0 ? "contact" : "projectile" };
        if (kind == "death")
        {
            AgentTools.LastDamage["death_text"] = source.GetDeathText(Player.name).ToString();
            AgentTools.LastDeath = (JsonObject)AgentTools.LastDamage.DeepClone();
            AgentTools.LastProjectileDamage = null;
        }
        else if (AgentTools.LastDamage["attacker"]?["via"]?.ToString() == "projectile")
            AgentTools.LastProjectileDamage = AgentTools.LastDamage;
        else if (!projectile && attacker is { active: true, friendly: false } && damage > 0
            && System.Math.Max(damage, FightCoordinator.EstimateIncomingDamage(Player, attacker.damage)) >= Player.statLife - damage)
        {
            FightCoordinator.PreserveContactEscape(Player, attacker.whoAmI, attacker.type, damage);
            DiagLog.Write($"[agent_contact_evade] armed_by_hit npc={attacker.whoAmI} damage={damage} hp_at_hook={Player.statLife}");
        }
        DiagLog.Write("[agent_damage] " + AgentTools.LastDamage.ToJsonString());
        DiagLog.Write("[agent_damage_terrain] " + TerrainInspection.Read(12, Player).ToJsonString());
    }
}
