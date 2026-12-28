using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using Terraria;
using Jint;

namespace TerraBlind;

public static class FeedbackControl
{
    sealed class ActorState
    {
        public string context;
        public string request;
        public bool left;
        public bool right;
        public bool jump;
        public bool allowNavigation;
        public bool navigationInterrupted;
        public long started;
        public long updated;
        public int duration;
        public int appliedFrames;
        public int stalledFrames;
        public string blockedReason;
        public uint appliedTick;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static ref string context => ref BotState.context;
    static ref string request => ref BotState.request;
    static ref bool left => ref BotState.left;
    static ref bool right => ref BotState.right;
    static ref bool jump => ref BotState.jump;
    static ref bool allowNavigation => ref BotState.allowNavigation;
    static ref bool navigationInterrupted => ref BotState.navigationInterrupted;
    static ref long started => ref BotState.started;
    static ref long updated => ref BotState.updated;
    static ref int duration => ref BotState.duration;
    static ref int appliedFrames => ref BotState.appliedFrames;
    static ref int stalledFrames => ref BotState.stalledFrames;
    static ref string blockedReason => ref BotState.blockedReason;
    static ref uint appliedTick => ref BotState.appliedTick;
    public static bool IsApplying => context != null && appliedFrames > 0 && appliedTick == Main.GameUpdateCount;

    public static void Clear()
    {
        context = request = null;
        blockedReason = null;
        appliedFrames = stalledFrames = 0;
    }

    public static JsonObject Set(JsonObject args)
    {
        if (args["active"]?.GetValue<bool>() == false) { Clear(); return Snapshot(); }
        string nextContext = args["context"]?.GetValue<string>();
        string nextRequest = args["request_id"]?.ToString();
        int milliseconds = args["expires_ms"]?.GetValue<int>() ?? 1000;
        var keys = args["keys"]?.AsArray().Select(k => k.GetValue<string>()).ToArray();
        if (string.IsNullOrWhiteSpace(nextContext) || string.IsNullOrWhiteSpace(nextRequest)
            || milliseconds is < 1 or > 2000 || keys == null || keys.Length == 0
            || keys.Any(k => k is not ("left" or "right" or "jump"))
            || keys.Contains("left") && keys.Contains("right"))
            return new JsonObject { ["error"] = "invalid_movement_intent" };
        bool same = context == nextContext && request == nextRequest;
        context = nextContext; request = nextRequest;
        left = keys.Contains("left"); right = keys.Contains("right"); jump = keys.Contains("jump");
        allowNavigation = args["allow_navigation"]?.GetValue<bool>() == true;
        updated = Stopwatch.GetTimestamp(); duration = milliseconds;
        if (!same) { started = updated; appliedFrames = stalledFrames = 0; }
        return Snapshot();
    }

    public static bool ApplyNavigation(Player player)
    {
        bool active = context != null && !player.dead && allowNavigation
            && Stopwatch.GetElapsedTime(updated).TotalMilliseconds < duration
            && AgentTools.ControlSession.Tool == "nav_to" && RecedingNav.Active;
        if (active) { blockedReason = Blocked(player); active = blockedReason == null; }
        if (!active)
        {
            if (navigationInterrupted)
            {
                StuckSentinel.Reset();
                navigationInterrupted = false;
                DiagLog.Write("[feedback-navigation] resume_from_current_position");
            }
            return false;
        }
        if (!navigationInterrupted)
        {
            RecedingNav.InterruptForSurvival();
            VanillaNavBridge.Reset();
            navigationInterrupted = true;
            DiagLog.Write("[feedback-navigation] motor_enter goal_retained=true");
        }
        Apply(player);
        return IsApplying;
    }

    public static void Apply(Player player)
    {
        if (context == null) return;
        if (player.dead || Stopwatch.GetElapsedTime(updated).TotalMilliseconds >= duration)
        { Clear(); return; }
        blockedReason = Blocked(player);
        if (blockedReason != null) return;
        if (allowNavigation && AgentTools.ControlSession.Tool == "nav_to" && !navigationInterrupted)
        { blockedReason = "navigation_handoff_pending"; return; }
        player.controlLeft = left; player.controlRight = right;
        player.controlJump = jump && Stopwatch.GetElapsedTime(started).TotalMilliseconds < 250;
        appliedTick = Main.GameUpdateCount; appliedFrames++;
        stalledFrames = (left || right) && Math.Abs(player.velocity.X) < .1f ? stalledFrames + 1 : 0;
    }

    static string Blocked(Player player)
    {
        if (AgentTools.Control.HasRegion(ControlBehavior.Dodge)) return "regional_controller_required";
        if (Manual.On) return "manual_control";
        if (!AgentNetwork.CanAutomate) return "automation_disabled";
        if (PvpDuel.Active || PlayerCombat.Active) return "other_combat_controller";
        if (AgentTools.ContactEscapeActive || FightCoordinator.HoldingFallProtection(player)) return "survival_control";
        if (!AgentPermissions.CanDodge(delegated: true)) return "movement_permission";
        bool navigation = allowNavigation && AgentTools.ControlSession.Tool == "nav_to" && RecedingNav.Active;
        if (navigation && (StateSpacePlanner.ReservesItemUse || VanillaNavBridge.TerrainOwned
            || ItemUseCoordinator.IsActive || MineCoordinator.IsActive)) return "navigation_terrain_action";
        if (navigation && !navigationInterrupted)
        {
            var walk = StateSpacePlanner.PeekWalkIntent();
            var controls = StateSpacePlanner.PeekMovementControls(1, traceUnavailable: false);
            VanillaKeys? next = controls.Length > 0 ? (VanillaKeys)controls[0]
                : walk.HasValue ? walk.Value.Direction > 0 ? VanillaKeys.Right : VanillaKeys.Left : null;
            if (next.HasValue && next.Value.HasFlag(VanillaKeys.Left) == left
                && next.Value.HasFlag(VanillaKeys.Right) == right && (!jump || next.Value.HasFlag(VanillaKeys.Jump)))
                return "following_navigation";
        }
        if (AgentTools.ControlSession.OwnsDirectMovement || !navigation && AgentTools.ControlSession.Tool is not (null or "fight"))
            return "primary_action:" + AgentTools.ControlSession.Tool;
        if (Main.npc.Any(n => n is { active: true, boss: true }
            && Microsoft.Xna.Framework.Vector2.Distance(n.Center, player.Center) < 3200)) return "boss_control";
        return null;
    }

    public static JsonObject Snapshot() => new()
    {
        ["active"] = context != null, ["context"] = context, ["request_id"] = request,
        ["applied_frames"] = appliedFrames, ["stalled_frames"] = stalledFrames,
        ["navigation_interrupted"] = navigationInterrupted,
        ["blocked_reason"] = blockedReason,
        ["remaining_ms"] = context == null ? 0 : Math.Max(0, duration - Stopwatch.GetElapsedTime(updated).TotalMilliseconds)
    };
}

public static class FrameProgram
{
    sealed class ActorState
    {
        public Engine engine;
        public Engine previousEngine;
        public JsonObject data = new();
        public JsonObject memory = new();
        public string error;
        public string blocked;
        public long frames;
        public long idleFrames;
        public double maxMilliseconds;
        public double totalMilliseconds;
        public bool navigationOwned;
        public int navigationX;
        public int navigationY;
        public string navigationMode;
        public readonly Dictionary<int, (Item Item, long Generation)> trackedDrops = new();
        public long dropGeneration;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static ref Engine engine => ref BotState.engine;
    static ref Engine previousEngine => ref BotState.previousEngine;
    static ref JsonObject data => ref BotState.data;
    static ref JsonObject memory => ref BotState.memory;
    static ref string error => ref BotState.error;
    static ref string blocked => ref BotState.blocked;
    static ref long frames => ref BotState.frames;
    static ref long idleFrames => ref BotState.idleFrames;
    static ref double maxMilliseconds => ref BotState.maxMilliseconds;
    static ref double totalMilliseconds => ref BotState.totalMilliseconds;
    static ref bool navigationOwned => ref BotState.navigationOwned;
    static ref int navigationX => ref BotState.navigationX;
    static ref int navigationY => ref BotState.navigationY;
    static ref string navigationMode => ref BotState.navigationMode;
    static Dictionary<int, (Item Item, long Generation)> trackedDrops => BotState.trackedDrops;
    static ref long dropGeneration => ref BotState.dropGeneration;
    public static bool Active => engine != null;
    public static void YieldToInterface() { if (Active) blocked = "user_interface"; }

    public static void Clear()
    {
        if (navigationOwned) RecedingNav.Stop();
        navigationOwned = false;
        trackedDrops.Clear();
        engine = previousEngine = null; data = new(); memory = new();
    }

    public static JsonObject Set(JsonObject args)
    {
        if (args["active"]?.GetValue<bool>() == false) { Clear(); return Snapshot(); }
        if (args["code"] is JsonValue code)
        {
            var candidate = new Engine(options => options.Strict().MaxStatements(10000).LimitMemory(8_000_000));
            candidate.Execute(code.GetValue<string>() + "\nfunction __frame(encoded){return JSON.stringify(tick(JSON.parse(encoded)));}");
            if (candidate.Evaluate("typeof tick").AsString() != "function")
                throw new ArgumentException("frame_program requires function tick(state)");
            previousEngine = engine; engine = candidate; error = blocked = null; frames = idleFrames = 0; maxMilliseconds = totalMilliseconds = 0;
            FeedbackControl.Clear();
        }
        if (args["data"] is JsonObject input) data = input.DeepClone().AsObject();
        return Snapshot();
    }

    public static bool Apply(Player p)
    {
        if (!Active) return false;
        if (p.dead || Manual.On || !AgentNetwork.CanAutomate || AgentTools.ControlSession.PrimaryActive
            || !AgentTools.ControlAllows(ControlBehavior.Direct, ControlChannels.All)
            || AgentTools.Control.HasRegion(ControlBehavior.Navigation) || AgentTools.Control.HasRegion(ControlBehavior.Dodge))
        { blocked = "other_input_owner"; return false; }
        var clock = Stopwatch.StartNew();
        try
        {
            blocked = null;
            int cx = (int)(p.Center.X / 16), cy = (int)((p.position.Y + p.height - 1) / 16);
            foreach (var entry in trackedDrops.ToArray())
                if (!entry.Value.Item.active || !ReferenceEquals(Main.item[entry.Key], entry.Value.Item)) trackedDrops.Remove(entry.Key);
            for (int i = 0; i < Main.item.Length; i++)
            {
                var item = Main.item[i];
                if (item == null || !item.active || item.IsAir
                    || Microsoft.Xna.Framework.Vector2.Distance(item.Center, p.Center) > 20 * 16 || trackedDrops.ContainsKey(i)) continue;
                trackedDrops[i] = (item, ++dropGeneration);
            }
            var tiles = new JsonArray();
            for (int x = cx - 8; x <= cx + 8; x++) for (int y = cy - 8; y <= cy + 7; y++)
            {
                if (!WorldGen.InWorld(x, y)) continue;
                var tile = Main.tile[x, y];
                if (tile.HasTile || tile.LiquidAmount > 0) tiles.Add(new JsonObject {
                    ["x"] = x, ["y"] = y, ["type"] = tile.HasTile ? (int)tile.TileType : -1,
                    ["frame_x"] = (int)tile.TileFrameX, ["frame_y"] = (int)tile.TileFrameY,
                    ["solid"] = tile.HasUnactuatedTile && Main.tileSolid[tile.TileType],
                    ["platform"] = tile.HasTile && Main.tileSolidTop[tile.TileType],
                    ["liquid"] = tile.LiquidAmount, ["liquid_type"] = tile.LiquidType,
                    ["mineable"] = tile.HasTile && DigTable.CostFrames(x, y) < DigTable.Unmineable,
                    ["reachable"] = Reach.CanMine(p, x, y) });
            }
            var state = new JsonObject { ["tick"] = Main.GameUpdateCount, ["data"] = data.DeepClone(), ["memory"] = memory.DeepClone(),
                ["player"] = new JsonObject { ["x"] = p.position.X, ["y"] = p.position.Y, ["width"] = p.width,
                    ["height"] = p.height, ["vx"] = p.velocity.X, ["vy"] = p.velocity.Y, ["hp"] = p.statLife, ["max_hp"] = p.statLifeMax,
                    ["item_animation"] = p.itemAnimation, ["item_time"] = p.itemTime,
                    ["release_use"] = p.releaseUseItem, ["selected_slot"] = p.selectedItem }, ["tiles"] = tiles,
                ["inventory"] = new JsonArray(p.inventory.Take(50).Select((item, slot) => (item, slot))
                    .Where(entry => !entry.item.IsAir).Select(entry => (JsonNode)new JsonObject {
                        ["slot"] = entry.slot, ["type"] = entry.item.type, ["stack"] = entry.item.stack,
                        ["pick"] = entry.item.pick, ["damage"] = entry.item.damage, ["create_tile"] = entry.item.createTile }).ToArray()),
                ["drops"] = new JsonArray(trackedDrops.OrderBy(entry => Microsoft.Xna.Framework.Vector2.Distance(entry.Value.Item.Center, p.Center)).Take(32)
                    .Select(entry => (JsonNode)new JsonObject { ["id"] = entry.Key, ["generation"] = entry.Value.Generation,
                        ["type"] = entry.Value.Item.type, ["stack"] = entry.Value.Item.stack,
                        ["x"] = entry.Value.Item.Center.X, ["y"] = entry.Value.Item.Center.Y,
                        ["vx"] = entry.Value.Item.velocity.X, ["vy"] = entry.Value.Item.velocity.Y }).ToArray()),
                ["enemies"] = new JsonArray(Main.npc.Where(n => n != null && n.active && !n.friendly && n.damage > 0
                        && Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center) <= 20 * 16).Take(8)
                    .Select(n => (JsonNode)new JsonObject { ["type"] = n.type, ["x"] = n.Center.X, ["y"] = n.Center.Y,
                        ["vx"] = n.velocity.X, ["vy"] = n.velocity.Y, ["hp"] = n.life, ["damage"] = n.damage }).ToArray()),
                ["navigation"] = new JsonObject { ["owned"] = navigationOwned, ["active"] = RecedingNav.Active,
                    ["result"] = RecedingNav.LastStop, ["x"] = navigationX, ["y"] = navigationY, ["mode"] = navigationMode } };
            var output = JsonNode.Parse(engine.Invoke("__frame", state.ToJsonString()).AsString()).AsObject();
            if (output["done"]?.GetValue<bool>() == true) { Clear(); return false; }
            if (output["memory"] is JsonObject saved) memory = saved.DeepClone().AsObject();
            if (output["navigate"] is JsonObject navigation)
            {
                if (!AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.All))
                    throw new InvalidOperationException("navigation_permission");
                int x = navigation["x"].GetValue<int>(), y = navigation["y"].GetValue<int>();
                string mode = navigation["mode"]?.GetValue<string>() ?? "interact";
                if (mode is not ("interact" or "pickup")) throw new ArgumentException("navigation mode needs interact or pickup");
                if (!navigationOwned || x != navigationX || y != navigationY || mode != navigationMode || navigation["restart"]?.GetValue<bool>() == true)
                {
                    RecedingNav.Start(x, y, mode == "pickup" ? RecedingNav.Mode.Snap : RecedingNav.Mode.Reach);
                    navigationX = x; navigationY = y; navigationMode = mode; navigationOwned = true;
                }
            }
            if (output["follow_navigation"]?.GetValue<bool>() == true)
            {
                frames++; totalMilliseconds += clock.Elapsed.TotalMilliseconds;
                maxMilliseconds = Math.Max(maxMilliseconds, clock.Elapsed.TotalMilliseconds);
                return false;
            }
            if (navigationOwned) { RecedingNav.Stop(); navigationOwned = false; }
            var keys = output["keys"]?.AsArray().Select(k => k.GetValue<string>()).ToArray() ?? Array.Empty<string>();
            if (keys.Any(k => k is not ("left" or "right" or "jump" or "down" or "up")))
                throw new ArgumentException("unsupported frame key");
            p.controlLeft = keys.Contains("left"); p.controlRight = keys.Contains("right");
            p.controlJump = keys.Contains("jump"); p.controlDown = keys.Contains("down"); p.controlUp = keys.Contains("up");
            bool slotReady = true;
            if (output["slot"] is JsonValue slot)
            {
                int index = slot.GetValue<int>();
                if (index < 0 || index >= 50) throw new ArgumentException("slot needs 0..49");
                if (index != p.selectedItem)
                {
                    if (p.itemAnimation == 0 && p.itemTime == 0) p.selectedItem = index;
                    else slotReady = false;
                }
            }
            p.controlUseItem = slotReady && output["use"]?.GetValue<bool>() == true;
            if (p.controlUseItem) p.delayUseItem = p.mouseInterface = false;
            if (output["aim"] is JsonObject aim)
            {
                int x = aim["x"].GetValue<int>(), y = aim["y"].GetValue<int>();
                Cursor.AimTile(x, y);
            }
            var behavior = p.HeldItem.pick > 0 ? ControlBehavior.Mining
                : p.HeldItem.createTile >= 0 ? ControlBehavior.Placement : CombatLoadout.Usable(p.HeldItem) ? ControlBehavior.Attack : ControlBehavior.Direct;
            if (!AgentTools.ControlAllows(behavior, ControlChannels.ItemUse)
                || AgentTools.Control.ForbiddenAt(behavior, Player.tileTargetX, Player.tileTargetY)) p.controlUseItem = false;
            if (!p.controlUseItem && keys.Length == 1 && keys[0] is "left" or "right")
            {
                var step = new Microsoft.Xna.Framework.Vector2(p.controlLeft ? -1 : 1, 0);
                bool up = Collision.up, down = Collision.down;
                try
                {
                    var position = new Microsoft.Xna.Framework.Vector2(p.position.X, p.position.Y);
                    if (Collision.TileCollision(position, step, p.width, p.height, false, false).X == 0)
                    {
                        p.controlLeft = p.controlRight = false;
                        blocked = "horizontal_input_hits_wall";
                        keys = Array.Empty<string>();
                    }
                }
                finally { Collision.up = up; Collision.down = down; }
            }
            frames++; if (keys.Length == 0 && !p.controlUseItem) idleFrames++;
            totalMilliseconds += clock.Elapsed.TotalMilliseconds;
            maxMilliseconds = Math.Max(maxMilliseconds, clock.Elapsed.TotalMilliseconds);
            return keys.Length > 0 || p.controlUseItem || output["hold_position"]?.GetValue<bool>() == true;
        }
        catch (Exception failure)
        {
            error = failure.Message; engine = previousEngine; previousEngine = null;
            DiagLog.Write("[frame_program_failed] " + error);
            return Active && Apply(p);
        }
    }

    public static JsonObject Snapshot() => new() { ["active"] = Active, ["frames"] = frames, ["idle_output_frames"] = idleFrames,
        ["max_execution_ms"] = maxMilliseconds, ["mean_execution_ms"] = frames == 0 ? 0 : totalMilliseconds / frames,
        ["error"] = error, ["blocked"] = blocked, ["memory"] = memory.DeepClone() };
}
