using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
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
        public readonly JsonArray Inputs = new(), Frames = new(), Hits = new();
        public readonly Dictionary<int, JsonObject> Shots = new();
        public JsonObject LastInput;
        public int Samples;
    }

    static readonly Dictionary<int, Trial> trials = new();

    public override void OnWorldUnload() => trials.Clear();

    public override void Load()
    {
        AgentTools.BeginActObservation = Begin;
        AgentTools.EndActObservation = End;
    }

    public override void Unload()
    {
        trials.Clear();
        AgentTools.BeginActObservation = AgentTools.EndActObservation = null;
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
        input["rel_x"] = Main.mouseX + Main.screenPosition.X - player.Center.X;
        input["rel_y"] = Main.mouseY + Main.screenPosition.Y - player.Center.Y;
        input["frame"] = (long)Main.GameUpdateCount - active.Tick;
        active.Inputs.Add(input);
    }

    internal static void Hit(NPC npc, int owner, int projectile, int damage)
    {
        if (!trials.TryGetValue(owner, out var active) || Main.player[owner] != active.Actor) return;
        active.Hits.Add(new JsonObject { ["frame"] = (long)Main.GameUpdateCount - active.Tick,
            ["npc"] = npc.whoAmI, ["npc_type"] = npc.type, ["projectile_identity"] = projectile,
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
            var point = new JsonObject { ["frame"] = frame, ["x"] = shot.Center.X, ["y"] = shot.Center.Y,
                ["vx"] = shot.velocity.X, ["vy"] = shot.velocity.Y,
                ["ai"] = new JsonArray(shot.ai.Select(value => JsonValue.Create(value)).ToArray()) };
            shots.Add(new JsonObject { ["identity"] = shot.identity, ["state"] = point.DeepClone() });
            if (!active.Shots.TryGetValue(shot.identity, out var history))
            {
                history = new JsonObject { ["identity"] = shot.identity, ["type"] = shot.type,
                    ["first_frame"] = frame, ["transitions"] = new JsonArray(), ["path"] = new JsonArray(),
                    ["max_distance_pixels"] = 0f };
                active.Shots.Add(shot.identity, history);
            }
            history["last_frame"] = frame;
            history["max_distance_pixels"] = Math.Max(history["max_distance_pixels"].GetValue<float>(),
                Vector2.Distance(shot.Center, player.MountedCenter));
            var changes = history["transitions"].AsArray();
            if (changes.Count == 0 || !JsonNode.DeepEquals(changes[^1]["ai"]?[0], point["ai"]?[0]))
                if (changes.Count < 48) changes.Add(point.DeepClone());
            var path = history["path"].AsArray();
            if (path.Count < 8 || frame % 11 == 0 && path.Count < 24) path.Add(point.DeepClone());
        }
        active.Frames.Add(new JsonObject { ["frame"] = frame, ["x"] = player.position.X, ["y"] = player.position.Y,
            ["vx"] = player.velocity.X, ["vy"] = player.velocity.Y, ["hp"] = player.statLife,
            ["channel"] = player.channel, ["use"] = player.controlUseItem, ["shots"] = shots });
        active.Samples++;
    }

    static JsonObject End()
    {
        var player = Main.LocalPlayer;
        if (!trials.TryGetValue(player.whoAmI, out var trial) || trial.Actor != player)
            return new JsonObject { ["error"] = "observation_not_running" };
        trials.Remove(player.whoAmI);
        var report = new JsonObject { ["id"] = trial.Id, ["ticks"] = (long)Main.GameUpdateCount - trial.Tick,
            ["actor"] = player.whoAmI,
            ["equipment"] = BossSkills.Equipment(player),
            ["apex"] = new JsonObject { ["frame"] = trial.ApexFrame, ["dx"] = trial.Apex.X, ["dy"] = trial.Apex.Y },
            ["sampled_frames"] = trial.Samples, ["sample_limit"] = 1800,
            ["hp_before"] = trial.Hp, ["hp_after"] = player.statLife,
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

public sealed class ActionObservationHits : GlobalNPC
{
    public override void OnHitByProjectile(NPC npc, Projectile projectile, NPC.HitInfo hit, int damageDone)
        => ActionObservation.Hit(npc, projectile.owner, projectile.identity, damageDone);
    public override void OnHitByItem(NPC npc, Player player, Item item, NPC.HitInfo hit, int damageDone)
        => ActionObservation.Hit(npc, player.whoAmI, -1, damageDone);
}
