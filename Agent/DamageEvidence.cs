using System.Text.Json.Nodes;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class AgentProjectileEvidence : GlobalProjectile
{
    public override bool InstancePerEntity => true;
    public NPC SourceNpc { get; private set; }
    public override void OnSpawn(Projectile projectile, IEntitySource source)
    {
        SourceNpc = source is EntitySource_Parent { Entity: NPC npc } ? npc
            : source is EntitySource_Parent { Entity: Projectile parent }
                ? parent.GetGlobalProjectile<AgentProjectileEvidence>().SourceNpc : null;
    }
}

public class AgentDamageEvidence : ModPlayer
{
    public override void OnHurt(Player.HurtInfo info) => Record("hurt", info.Damage, info.DamageSource);

    public override void Kill(double damage, int hitDirection, bool pvp, PlayerDeathReason damageSource)
        => Record("death", damage, damageSource);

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
        DiagLog.Write("[agent_damage] " + AgentTools.LastDamage.ToJsonString());
        DiagLog.Write("[agent_damage_terrain] " + TerrainInspection.Read(12, Player).ToJsonString());
    }
}
