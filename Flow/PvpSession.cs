using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;

namespace TerraBlind;

public static partial class PvpDuel
{
    sealed class ActorStateTactics
    {
        public readonly Queue<JsonObject> events = new();
        public readonly Dictionary<string, (ulong Tick, JsonObject Entry)> recentEvents = new();
        public long eventSequence;
        public long requestRevision;
        public int sessionTarget;
        public long actionCounter;
        public long actionLease;
        public long actionSession;
        public JsonObject latestScene;
        public JsonObject loadout;
        public long loadoutRevision;
        public long supervisedLoadoutRevision;
        public readonly PvpHistory history = new();
        public int obstructedFrames;
        public long Session;
        public PvpDirective Directive;
    }

    static readonly HostedAgentState<ActorStateTactics> actorStatesTactics = new();
    static ActorStateTactics BotStateTactics => actorStatesTactics.For(NativeAgent.TaskActor);

    static Queue<JsonObject> events => BotStateTactics.events;
    static Dictionary<string, (ulong Tick, JsonObject Entry)> recentEvents => BotStateTactics.recentEvents;
    static ref long eventSequence => ref BotStateTactics.eventSequence;
    static ref long requestRevision => ref BotStateTactics.requestRevision;
    static ref int sessionTarget => ref BotStateTactics.sessionTarget;
    static ref long actionCounter => ref BotStateTactics.actionCounter;
    static ref long actionLease => ref BotStateTactics.actionLease;
    static ref long actionSession => ref BotStateTactics.actionSession;
    public static bool ExternalAction => actionLease != 0;
    static ref JsonObject latestScene => ref BotStateTactics.latestScene;
    static ref JsonObject loadout => ref BotStateTactics.loadout;
    static ref long loadoutRevision => ref BotStateTactics.loadoutRevision;
    static ref long supervisedLoadoutRevision => ref BotStateTactics.supervisedLoadoutRevision;
    static PvpHistory history => BotStateTactics.history;
    static ref int obstructedFrames => ref BotStateTactics.obstructedFrames;
    public static long Session { get => BotStateTactics.Session; private set => BotStateTactics.Session = value; }
    public static long EventSequence => eventSequence;
    public static bool RecoveryRequired => obstructedFrames >= 180;
    public static PvpDirective Directive { get => BotStateTactics.Directive; private set => BotStateTactics.Directive = value; }

    internal static void TraceShot(string phase, Projectile shot)
    {
        PvpHistory.ObserveShot(phase, shot);
    }

    public static long BeginAction(string kind)
    {
        if (!Active) return 0;
        if (ExternalAction) throw new InvalidOperationException("combat_action_busy");
        actionLease = ++actionCounter; actionSession = Session;
        BotState.Skills.Reset();
        Movement.Release(Main.LocalPlayer); ClearControls(Main.LocalPlayer);
        lifetime.Cancel(); lifetime.Dispose(); lifetime = new CancellationTokenSource();
        if (pending != null) _ = pending.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        pending = null; Outcome = "paused_for_action";
        Event("action_started", kind);
        return actionLease;
    }

    public static void EndAction(long lease)
    {
        if (lease == 0 || lease != actionLease || !Active || actionSession != Session) return;
        Halt.All(); actionLease = 0; ClearControls(Main.LocalPlayer);
        Movement = NewMovement(); appliedSnapshot = null; fireIntent = false;
        Outcome = Main.LocalPlayer.dead ? "waiting_for_respawn" : "running";
        Event("action_finished", "Resampling the changed world before resuming combat.");
    }

    public static void InventoryChanged()
    {
        if (!Active) return;
        lifetime.Cancel(); lifetime.Dispose(); lifetime = new CancellationTokenSource();
        if (pending != null) _ = pending.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        BotState.Skills.Reset();
        pending = null; fireIntent = false; Main.LocalPlayer.controlUseItem = Main.LocalPlayer.controlUseTile = false;
        Event("inventory_changed", "Weapon references invalidated; resampling before the next attack.");
    }

    static void BeginSession(int target)
    {
        Session++; sessionTarget = target;
        events.Clear(); recentEvents.Clear(); eventSequence = 0; latestScene = null; obstructedFrames = 0;
        var current = ReadLoadout(Main.LocalPlayer);
        history.BeginRound(Main.LocalPlayer, Main.player[target], Session, JsonNode.DeepEquals(current, loadout));
        loadout = current; loadoutRevision = 1; supervisedLoadoutRevision = 0;
        Event("started", "running");
    }

    static JsonObject ReadLoadout(Player self)
    {
        JsonObject ItemFacts(Item item, string kind, int slot) => new()
        {
            ["type"] = item.type, ["name"] = item.Name, ["prefix"] = item.prefix, ["kind"] = kind, ["slot"] = slot
        };
        var equipment = new JsonArray();
        for (int slot = 0; slot < 10; slot++)
            if (!self.armor[slot].IsAir && self.IsItemSlotUnlockedAndUsable(slot))
                equipment.Add(ItemFacts(self.armor[slot], slot < 3 ? "armor" : "accessory", slot));
        if (!self.miscEquips[3].IsAir) equipment.Add(ItemFacts(self.miscEquips[3], "mount", 3));
        if (!self.miscEquips[4].IsAir) equipment.Add(ItemFacts(self.miscEquips[4], "hook", 4));

        var weapons = new JsonArray();
        for (int slot = 0; slot < 10; slot++)
        {
            Item item = self.inventory[slot];
            if (!IsCombatWeapon(item)) continue;
            var fact = ItemFacts(item, "hotbar", slot);
            var shot = item.shoot > 0 || item.useAmmo > 0 ? ReadShot(self, item) : null;
            fact["contact_attack"] = !item.noMelee;
            fact["projectile_type"] = shot?.Projectile;
            fact["through_tiles"] = shot?.ThroughTiles;
            if (item.useAmmo > 0)
            {
                fact["compatible_ammo"] = shot.HasValue;
                fact["selected_ammo_type"] = shot?.Ammo;
            }
            weapons.Add(fact);
        }
        return new JsonObject { ["equipment"] = equipment, ["hotbar_weapons"] = weapons };
    }

    static void RefreshLoadout(Player self)
    {
        var current = ReadLoadout(self);
        if (JsonNode.DeepEquals(loadout, current)) return;
        loadout = current;
        loadoutRevision++;
        Directive.InvalidateLoadoutAdvice();
        Event("loadout_changed", "revision=" + loadoutRevision);
    }

    internal static bool TakeLoadoutReview()
    {
        if (!Active || waitingForRespawn || ExternalAction || Main.LocalPlayer.dead || Main.player[Target].dead) return false;
        RefreshLoadout(Main.LocalPlayer);
        if (Directive.HasLoadoutAdvice || supervisedLoadoutRevision == loadoutRevision) return false;
        supervisedLoadoutRevision = loadoutRevision;
        return true;
    }

    static JsonObject LoadoutReport()
    {
        var weapons = (JsonArray)loadout["hotbar_weapons"].DeepClone();
        foreach (var weapon in weapons)
            weapon["allowed"] = Directive.AllowsWeapon(weapon["type"].GetValue<int>());
        return new JsonObject
        {
            ["revision"] = loadoutRevision,
            ["advice_ready"] = Directive.HasLoadoutAdvice,
            ["equipment"] = loadout["equipment"].DeepClone(),
            ["hotbar_weapons"] = weapons
        };
    }

    static void Event(string kind, string detail)
    {
        ulong tick = Main.GameUpdateCount;
        string key = kind + ":" + detail;
        if (recentEvents.TryGetValue(key, out var previous) && tick - previous.Tick < 60)
        {
            previous.Entry["count"] = previous.Entry["count"].GetValue<int>() + 1;
            previous.Entry["last_tick"] = tick;
            return;
        }
        var entry = new JsonObject { ["seq"] = ++eventSequence, ["tick"] = tick,
            ["kind"] = kind, ["detail"] = detail, ["count"] = 1 };
        if (events.Count == 128) events.Dequeue();
        events.Enqueue(entry); recentEvents[key] = (tick, entry);
        foreach (string old in recentEvents.Where(pair => tick - pair.Value.Tick > 60).Select(pair => pair.Key).ToArray()) recentEvents.Remove(old);
        DiagLog.Write($"[pvp-event] session={Session} seq={eventSequence} kind={kind} detail={detail}");
    }

    static JsonObject Body(Player player) => new()
    {
        ["id"] = player.whoAmI, ["name"] = player.name, ["hp"] = player.statLife, ["max_hp"] = player.statLifeMax2,
        ["x"] = player.Center.X, ["y"] = player.Center.Y, ["vx"] = player.velocity.X, ["vy"] = player.velocity.Y,
        ["dead"] = player.dead, ["held_type"] = player.HeldItem.type, ["held_name"] = player.HeldItem.Name,
        ["width"] = player.width, ["height"] = player.height, ["pvp"] = player.hostile, ["team"] = player.team,
        ["item_animation"] = player.itemAnimation, ["item_time"] = player.itemTime
    };

    static JsonObject Perception(Player self, Player target, bool detailed = false, JevariaCombat.CombatSnapshot snapshot = null)
    {
        snapshot ??= Sensor.CapturePlayer(self, target, sequence, intent, choiceAge * 1000 / 60);
        var movement = JsonNode.Parse(JevariaCombat.DecisionFacts.State(snapshot, "", AgentTools.Control.Snapshot())).AsObject();
        movement.Remove("threats"); movement.Remove("boss_notes");
        return new JsonObject
        {
            ["captured_tick"] = Main.GameUpdateCount, ["units"] = "pixels; velocity=pixels/game_frame",
            ["self"] = Body(self), ["target"] = Body(target), ["self_mana"] = self.statMana, ["target_mana"] = null,
            ["movement_state"] = movement, ["history"] = history.ToJson(), ["terrain"] = PvpTerrain.Observe(self, target, detailed),
            ["inventory_weapons"] = InventoryWeapons(self)
        };
    }

    static void TrackObstruction(Player self, Player target)
    {
        if (Clear(self.Center, target.Center) || lastAimClear) obstructedFrames = 0;
        else if (++obstructedFrames == 180)
            Event("recovery_required", "No firing line for 180 active frames. Execute and verify a concrete recovery action; instruction edits are not movement.");
    }

    static JsonArray InventoryWeapons(Player self)
    {
        var result = new JsonArray();
        for (int slot = 0; slot < 50; slot++)
        {
            var item = self.inventory[slot];
            if (item.IsAir || item.damage <= 0 || item.ammo > 0 || item.pick > 0 || item.axe > 0 || item.hammer > 0) continue;
            result.Add(new JsonObject { ["slot"] = slot, ["type"] = item.type, ["prefix"] = item.prefix,
                ["stack"] = item.stack,
                ["name"] = item.Name, ["damage_before_target_defense"] = self.GetWeaponDamage(item),
                ["hotbar"] = slot < 10, ["allowed"] = Directive?.AllowsWeapon(item.type) ?? true,
                ["has_ammo"] = item.useAmmo == 0 || self.HasAmmo(item), ["mana_cost_estimate"] = item.mana * self.manaCost,
                ["use_time"] = item.useTime, ["use_animation"] = item.useAnimation, ["channel"] = item.channel,
                ["projectile_type"] = item.shoot, ["base_shoot_speed"] = item.shootSpeed,
                ["trajectory_support"] = item.shoot == 0 ? "contact_reach_estimate" : "simple_trajectory_estimate_not_all_mod_behaviors" });
        }
        return result;
    }

    public static JsonObject Report(long afterEvent = 0, bool detailed = false) => new()
    {
        ["session"] = Session, ["tick"] = Main.GameUpdateCount, ["active"] = Active, ["outcome"] = Outcome,
        ["directive"] = Directive?.ToJson(), ["remaining_active_frames"] = frames,
        ["single_round"] = !UntilStopped && frames == null,
        ["loadout"] = Active ? LoadoutReport() : null,
        ["agent_trial"] = latestScene?["agent_trial"]?.DeepClone(),
        ["until_stopped"] = UntilStopped, ["jev_decisions"] = Decisions,
        ["self"] = Body(Main.LocalPlayer),
        ["perception"] = Active ? Perception(Main.LocalPlayer, Main.player[sessionTarget], detailed) : null,
        ["target"] = Session == 0 ? null : Body(Main.player[sessionTarget]),
        ["current_mode"] = mode, ["movement_reason"] = movementReason, ["attack_reason"] = attackReason,
        ["action_owner"] = ExternalAction ? "agent_tool" : "combat",
        ["recovery"] = new JsonObject { ["required"] = obstructedFrames >= 180,
            ["blocked_active_frames"] = obstructedFrames,
            ["next_step"] = "Choose a fresh stance probe for combat_reposition, or inspect inventory/tools and execute an allowed alternative. No clear probes does not prove enclosure. Do not repeat instruction-only updates as recovery." },
        ["scene"] = detailed ? latestScene?.DeepClone() : null, ["last_event"] = eventSequence,
        ["selected_aim"] = aimKind, ["fire_intent"] = fireIntent,
        ["request_tick"] = latestScene?["captured_tick"]?.DeepClone(),
        ["weapon_options_at_request"] = latestScene?["weapon_modes"]?.DeepClone(),
        ["events_truncated"] = events.Count > 0 && afterEvent < events.Peek()["seq"].GetValue<long>() - 1,
        ["events"] = new JsonArray(events.Where(entry => entry["seq"].GetValue<long>() > afterEvent).Select(entry => entry.DeepClone()).ToArray())
    };

    public static JsonObject UpdateDirective(JsonObject patch, bool fromPlayer = false)
    {
        if (!Active || patch["session"]?.GetValue<long>() != Session) return new JsonObject { ["error"] = "session_mismatch" };
        RefreshLoadout(Main.LocalPlayer);
        var result = Directive.Update(patch, fromPlayer);
        if (result["error"] != null) return result;
        lifetime.Cancel(); lifetime.Dispose(); lifetime = new CancellationTokenSource();
        if (pending != null) _ = pending.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        pending = null;
        BotState.Skills.Reset();
        if (!Directive.AllowsWeapon(Main.LocalPlayer.HeldItem.type))
            Main.LocalPlayer.controlUseItem = Main.LocalPlayer.controlUseTile = false;
        Event("directive_updated", "revision=" + Directive.Revision);
        if (patch["instructions"] is JsonObject changes && changes.ContainsKey("loadout") && Directive.HasLoadoutAdvice)
            DiagLog.Write($"[pvp-loadout] session={Session} loadout_revision={loadoutRevision} directive_revision={Directive.Revision} " +
                result["directive"]["instructions"]["loadout"].ToJsonString());
        result["session"] = Session;
        return result;
    }
}
