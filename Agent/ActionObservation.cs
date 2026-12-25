using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.DataStructures;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class ActionObservation : ModSystem
{
    sealed class Trial
    {
        public readonly Player Actor = Main.LocalPlayer;
        public readonly Vector2 Start = Main.LocalPlayer.position;
        public Vector2 Apex;
        public long ApexFrame;
        public readonly string Id = Guid.NewGuid().ToString("N");
        public readonly long Tick = Main.GameUpdateCount;
        public readonly int Hp = Main.LocalPlayer.statLife;
        public readonly bool Immune = Main.LocalPlayer.immune;
        public readonly JsonArray Inputs = new(), Frames = new(), Hits = new();
        public readonly HashSet<NPC> Targets = new();
        public readonly JsonArray OtherStrikes = new();
        public readonly Dictionary<int, JsonObject> Shots = new();
        public readonly JsonArray OtherOwnedHits = new();
        public readonly Dictionary<Projectile, (int Id, string Source)> Sources = new();
        public int NextShot;
        public JsonObject WeaponStats;
        public JsonObject LastInput;
        public int Samples;
    }

    static readonly Dictionary<int, Trial> trials = new();

    public override void OnWorldUnload() => trials.Clear();

    public override void Load()
    {
        On_NPC.StrikeNPC_HitInfo_bool_bool += ObserveStrike;
        AgentTools.BeginActObservation = Begin;
        AgentTools.HeldWeaponKey = () => WeaponKey(Main.LocalPlayer.HeldItem);
        AgentTools.EndActObservation = End;
    }

    public override void Unload()
    {
        On_NPC.StrikeNPC_HitInfo_bool_bool -= ObserveStrike;
        trials.Clear();
        AgentTools.BeginActObservation = AgentTools.EndActObservation = null;
        AgentTools.HeldWeaponKey = null;
    }

    static JsonObject Begin()
    {
        var active = new Trial();
        int id = active.Actor.whoAmI;
        if (trials.TryGetValue(id, out var prior) && prior.Actor == active.Actor)
            return new JsonObject { ["error"] = "observation_busy" };
        trials[id] = active;
        return new JsonObject { ["id"] = active.Id };
    }

    internal static string WeaponKey(Item item) => item.ModItem?.FullName ?? "Terraria/" + item.type;

    internal static void Spawn(Projectile shot, IEntitySource source)
    {
        if (!trials.TryGetValue(shot.owner, out var trial)) return;
        var origin = source switch
        {
            EntitySource_ItemUse use when use.Player == trial.Actor && WeaponKey(use.Item) == trial.WeaponStats?["weapon"]?.ToString() => "weapon",
            EntitySource_Parent { Entity: Projectile parent } => trial.Sources.TryGetValue(parent, out var prior) && prior.Source == "weapon" ? "weapon" : "other_parent",
            _ => "unknown"
        };
        trial.Sources[shot] = (++trial.NextShot, origin);
    }

    public static void RecordInput(Player player)
    {
        if (!trials.TryGetValue(player.whoAmI, out var active) || player != active.Actor) return;
        var input = new JsonObject { ["left"] = player.controlLeft, ["right"] = player.controlRight,
            ["jump"] = player.controlJump, ["up"] = player.controlUp, ["down"] = player.controlDown,
            ["use"] = player.controlUseItem, ["use_tile"] = player.controlUseTile,
            ["slot"] = player.selectedItem, ["weapon"] = WeaponKey(player.HeldItem),
            ["aim_x"] = Main.mouseX + Main.screenPosition.X,
            ["aim_y"] = Main.mouseY + Main.screenPosition.Y };
        if (active.LastInput != null && JsonNode.DeepEquals(active.LastInput, input)) return;
        active.LastInput = input.DeepClone().AsObject();
        if (active.WeaponStats == null && (player.controlUseItem || player.controlUseTile))
        {
            var item = player.HeldItem;
            active.WeaponStats = new JsonObject {
                ["weapon"] = WeaponKey(item), ["class"] = item.DamageType.FullName,
                ["base_damage"] = item.damage, ["crit"] = item.crit, ["knockback"] = item.knockBack,
                ["use_time"] = item.useTime, ["animation"] = item.useAnimation, ["reuse_delay"] = item.reuseDelay,
                ["mana"] = item.mana, ["ammo"] = item.useAmmo, ["channel"] = item.channel,
                ["auto_reuse"] = item.autoReuse, ["shoot_speed"] = item.shootSpeed };
        }
        input["rel_x"] = Main.mouseX + Main.screenPosition.X - player.Center.X;
        input["rel_y"] = Main.mouseY + Main.screenPosition.Y - player.Center.Y;
        input["frame"] = (long)Main.GameUpdateCount - active.Tick;
        active.Inputs.Add(input);
    }

    static int ObserveStrike(On_NPC.orig_StrikeNPC_HitInfo_bool_bool original, NPC npc, NPC.HitInfo hit,
        bool fromNet, bool noPlayerInteraction)
    {
        int damage = original(npc, hit, fromNet, noPlayerInteraction);
        if (damage <= 0 || fromNet || trials.Count == 0) return damage;
        foreach (var trial in trials.Values)
            if (trial.Targets.Contains(npc))
                trial.OtherStrikes.Add(new JsonObject { ["frame"] = (long)Main.GameUpdateCount - trial.Tick,
                    ["npc"] = npc.whoAmI, ["npc_type"] = npc.type, ["damage"] = damage, ["crit"] = hit.Crit });
        return damage;
    }

    internal static void ForgetTarget(NPC npc)
    {
        foreach (var trial in trials.Values) trial.Targets.Remove(npc);
    }

    internal static void Hit(NPC npc, int owner, Projectile projectile, Item item, int damage)
    {
        foreach (var trial in trials.Values)
        {
            var other = trial.OtherStrikes;
            for (int i = other.Count - 1; i >= 0 && other[i]["frame"].GetValue<long>() == (long)Main.GameUpdateCount - trial.Tick; i--)
                if (other[i]["npc"].GetValue<int>() == npc.whoAmI && other[i]["damage"].GetValue<int>() == damage)
                {
                    other.RemoveAt(i);
                    break;
                }
        }
        if (!trials.TryGetValue(owner, out var active) || Main.player[owner] != active.Actor) return;
        (int Id, string Source) source = projectile == null
            ? (-1, WeaponKey(item) == active.WeaponStats?["weapon"]?.ToString() ? "weapon" : "other_item")
            : active.Sources.GetValueOrDefault(projectile, (0, "preexisting"));
        if (source.Source == "weapon") active.Targets.Add(npc);
        var origin = active.Actor.MountedCenter;
        var nearest = Vector2.Clamp(origin, npc.position, npc.position + npc.Size);
        var hits = source.Source == "weapon" ? active.Hits : active.OtherOwnedHits;
        hits.Add(new JsonObject { ["frame"] = (long)Main.GameUpdateCount - active.Tick,
            ["npc"] = npc.whoAmI, ["npc_type"] = npc.type, ["projectile_identity"] = projectile?.identity ?? -1,
            ["shot_id"] = source.Id, ["source"] = source.Source,
            ["projectile"] = projectile == null ? null : projectile.ModProjectile?.FullName ?? "Terraria/" + projectile.type,
            ["target_edge_tiles"] = Math.Round(Vector2.Distance(origin, nearest) / 16, 2),
            ["clear_line_at_hit"] = Collision.CanHitLine(origin, 1, 1, nearest, 1, 1),
            ["target_buffs_at_hit"] = new JsonArray(npc.buffType.Where(t => t > 0)
                .Select(t => JsonValue.Create(BuffLoader.GetBuff(t)?.FullName ?? "Terraria/" + t)).ToArray()),
            ["damage"] = damage, ["hp_after"] = npc.life });
    }

    public override void PostUpdateEverything()
    {
        if (Main.gameMenu) return;
        foreach (var trial in trials.Values) Sample(trial);
    }

    static void Sample(Trial active)
    {
        var player = active.Actor;
        if (active.Samples >= 1800 || !player.active || Main.player[player.whoAmI] != player) return;
        long frame = (long)Main.GameUpdateCount - active.Tick;
        var delta = player.position - active.Start;
        if (delta.Y < active.Apex.Y)
        {
            active.Apex = delta;
            active.ApexFrame = frame;
        }
        var shots = new JsonArray();
        foreach (var shot in Main.projectile)
        {
            if (shot == null || !shot.active || shot.owner != player.whoAmI) continue;
            if (!active.Sources.TryGetValue(shot, out var source))
                active.Sources[shot] = source = (++active.NextShot, "preexisting");
            var point = new JsonObject { ["frame"] = frame, ["x"] = shot.Center.X, ["y"] = shot.Center.Y,
                ["vx"] = shot.velocity.X, ["vy"] = shot.velocity.Y,
                ["ai"] = new JsonArray(shot.ai.Select(value => JsonValue.Create(value)).ToArray()) };
            shots.Add(new JsonObject { ["identity"] = shot.identity, ["shot_id"] = source.Id, ["state"] = point.DeepClone() });
            if (!active.Shots.TryGetValue(source.Id, out var history))
            {
                history = new JsonObject { ["identity"] = shot.identity, ["type"] = shot.type,
                    ["projectile"] = shot.ModProjectile?.FullName ?? "Terraria/" + shot.type,
                    ["shot_id"] = source.Id, ["source"] = source.Source, ["preexisting"] = source.Source == "preexisting",
                    ["initial_tile_collision"] = shot.tileCollide, ["initial_penetrate"] = shot.penetrate,
                    ["extra_updates"] = shot.extraUpdates, ["initial_time_left"] = shot.timeLeft,
                    ["initial_velocity"] = new JsonArray(shot.velocity.X, shot.velocity.Y),
                    ["max_displacement_px"] = 0f,
                    ["first_frame"] = frame, ["transitions"] = new JsonArray(), ["path"] = new JsonArray(),
                    ["max_distance_pixels"] = 0f };
                active.Shots.Add(source.Id, history);
            }
            history["last_frame"] = frame;
            history["last_velocity"] = new JsonArray(shot.velocity.X, shot.velocity.Y);
            history["max_distance_pixels"] = Math.Max(history["max_distance_pixels"].GetValue<float>(),
                Vector2.Distance(shot.Center, player.MountedCenter));
            var changes = history["transitions"].AsArray();
            if (changes.Count == 0 || !JsonNode.DeepEquals(changes[^1]["ai"]?[0], point["ai"]?[0]))
                if (changes.Count < 48) changes.Add(point.DeepClone());
            var path = history["path"].AsArray();
            if (path.Count > 0)
            {
                var origin = new Vector2(path[0]["x"].GetValue<float>(), path[0]["y"].GetValue<float>());
                history["max_displacement_px"] = Math.Max(history["max_displacement_px"].GetValue<float>(),
                    Vector2.Distance(shot.Center, origin));
            }
            if (history["initial_tile_collision"].GetValue<bool>() != shot.tileCollide)
                history["tile_collision_changed"] = true;
            if (path.Count < 8 || frame % 11 == 0 && path.Count < 24) path.Add(point.DeepClone());
        }
        active.Frames.Add(new JsonObject { ["frame"] = frame, ["x"] = player.position.X, ["y"] = player.position.Y,
            ["vx"] = player.velocity.X, ["vy"] = player.velocity.Y, ["hp"] = player.statLife,
            ["immune"] = player.immune, ["immune_time"] = player.immuneTime,
            ["channel"] = player.channel, ["use"] = player.controlUseItem, ["shots"] = shots });
        active.Samples++;
    }

    static JsonObject End()
    {
        var player = Main.LocalPlayer;
        if (!trials.TryGetValue(player.whoAmI, out var trial) || trial.Actor != player)
            return new JsonObject { ["error"] = "observation_not_running" };
        trials.Remove(player.whoAmI);
        if (trial.OtherStrikes.Count > 0)
            DiagLog.Write($"[agent_target_strikes] id={trial.Id} unattributed={trial.OtherStrikes}");
        var report = new JsonObject { ["id"] = trial.Id, ["ticks"] = (long)Main.GameUpdateCount - trial.Tick,
            ["actor"] = player.whoAmI,
            ["weapon_stats"] = trial.WeaponStats,
            ["equipment"] = BossSkills.Equipment(player),
            ["unattributed_target_strikes"] = trial.OtherStrikes,
            ["other_owned_hits"] = trial.OtherOwnedHits,
            ["apex"] = new JsonObject { ["frame"] = trial.ApexFrame, ["dx"] = trial.Apex.X, ["dy"] = trial.Apex.Y },
            ["sampled_frames"] = trial.Samples, ["sample_limit"] = 1800,
            ["hp_before"] = trial.Hp, ["hp_after"] = player.statLife,
            ["observed_immunity"] = ScriptLibrary.ImmunityWindows(trial.Frames, trial.Immune, trial.Hp),
            ["inputs"] = trial.Inputs, ["projectiles"] = new JsonArray(trial.Shots.Values.Select(value => value.DeepClone()).ToArray()),
            ["hits"] = trial.Hits, ["damage"] = trial.Hits.Sum(hit => hit["damage"].GetValue<int>()) };
        string directory = Path.Combine(Main.SavePath, "TerraBlindAgent", "experiments");
        Directory.CreateDirectory(directory);
        var trace = report.DeepClone().AsObject(); trace["frames"] = trial.Frames;
        File.WriteAllText(Path.Combine(directory, trial.Id + ".json"), trace.ToJsonString());
        DiagLog.Write("[agent_experiment] " + new JsonObject { ["id"] = trial.Id,
            ["ticks"] = report["ticks"].DeepClone(), ["damage"] = report["damage"].DeepClone() }.ToJsonString());
        return report;
    }
}

public sealed class ActionObservationShots : GlobalProjectile
{
    public override void OnSpawn(Projectile projectile, IEntitySource source) => ActionObservation.Spawn(projectile, source);
}

public sealed class ActionObservationHits : GlobalNPC
{
    public override void OnKill(NPC npc) => BattleJournal.Killed(npc);
    public override void OnSpawn(NPC npc, Terraria.DataStructures.IEntitySource source)
    {
        ActionObservation.ForgetTarget(npc);
        JevariaCombat.GameSensor.TrackParent(npc, source);
        BossEvents.Track(npc, source);
    }
    public override void OnHitByProjectile(NPC npc, Projectile projectile, NPC.HitInfo hit, int damageDone)
        => ActionObservation.Hit(npc, projectile.owner, projectile, null, damageDone);
    public override void OnHitByItem(NPC npc, Player player, Item item, NPC.HitInfo hit, int damageDone)
        => ActionObservation.Hit(npc, player.whoAmI, null, item, damageDone);
}
