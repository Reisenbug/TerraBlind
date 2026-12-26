using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;

namespace TerraBlind;

internal sealed record OpportunityView(OpportunityCandidate Candidate, string Status, string Reason, string MarkerStatus);

internal static class ExplorationOpportunities
{
    sealed class Entry(OpportunityCandidate candidate, ulong tick)
    {
        internal OpportunityCandidate Candidate = candidate;
        internal bool CanApproach => Candidate.RouteCost.HasValue && Candidate.BlockedReason == null;
        internal string Status = "";
        internal string MarkerStatus = "";
        internal string Reason = "";
        internal ulong Changed = tick;
        internal ulong LastSeen = tick;
        internal ulong RetryAt;
        internal bool Present = true;
        internal int CountBefore;
    }

    sealed class Detour(Entry entry, Player player)
    {
        internal readonly Entry Target = entry;
        internal readonly ulong Started = Main.GameUpdateCount;
        internal readonly int InitialHp = player.statLife;
        internal readonly int? InitialCost = entry.Candidate.RouteCost;
        internal readonly Microsoft.Xna.Framework.Vector2 Origin = player.Center;
        internal ulong NextReview = Main.GameUpdateCount + 60;
        internal string YieldReason;
    }

    sealed record Batch(Entry[] Entries, Task<JsonObject> Response, CancellationTokenSource Lifetime, Detour Review, bool CheckPermission);

    sealed class ActorState
    {
        public readonly Dictionary<string, Entry> entries = new();
        public readonly HashSet<string> reserved = new();
        public string order;
        public readonly List<(int X, int Y, int Type)> gathering = new();
        public Player actor;
        public int world;
        public CancellationToken goal;
        public (string Node, int Grapple, int Defense, bool PackFull) relevance;
        public ulong nextSurvey;
        public ulong nextRequest;
        public Batch pending;
        public Detour detour;
        public bool canExecute;
        public long actionVersion;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static Dictionary<string, Entry> entries => BotState.entries;
    static ref Player actor => ref BotState.actor;
    static ref int world => ref BotState.world;
    static ref CancellationToken goal => ref BotState.goal;
    static ref (string Node, int Grapple, int Defense, bool PackFull) relevance => ref BotState.relevance;
    static ref ulong nextSurvey => ref BotState.nextSurvey;
    static ref ulong nextRequest => ref BotState.nextRequest;
    static ref Batch pending => ref BotState.pending;
    static ref bool canExecute => ref BotState.canExecute;
    internal static bool Active => actor != null && !goal.IsCancellationRequested;
    internal static bool TakingDetour => BotState.detour != null;
    internal static void YieldToTeam()
    {
        if (BotState.detour is { } trip) trip.YieldReason = "competing_work";
    }
    internal static bool HasPendingAction => canExecute && entries.Values.Any(NeedsAction);
    internal static long ActionVersion => BotState.actionVersion;

    internal static Action TrackGather(JsonObject candidate)
    {
        if (candidate["kind"]?.ToString() != "tile" || candidate["tile_type"] is not JsonValue type) return null;
        var targets = BotState.gathering;
        var target = (candidate["x"].GetValue<int>(), candidate["y"].GetValue<int>(), type.GetValue<int>());
        targets.Add(target);
        return () => targets.Remove(target);
    }

    static bool NeedsAction(Entry e) => e.Present && e.Status == "take"
        && (e.Reason != "on_route" || e.Candidate.InReach && e.Candidate.EntityIndex == null
            && !(AgentTools.FollowingHuman && RecedingNav.Active && RequiresMining(e.Candidate)))
        && (e.Candidate.Kind != "chest" || !e.Candidate.InReach
            && !AgentTools.ControlSession.TargetsChest(e.Candidate.X, e.Candidate.Y))
        && !BotState.gathering.Any(t => t.Type == e.Candidate.TileType &&
            (e.Candidate.Footprint?.Contains(t.X, t.Y) ?? (e.Candidate.X == t.X && e.Candidate.Y == t.Y)));

    static bool RequiresMining(OpportunityCandidate candidate) => candidate.Kind is not ("chest" or "drop");

    static void Note(Entry entry, string status, string reason, string provider = null)
    {
        if (entry.Status == status && entry.Reason == reason) return;
        entry.Status = status;
        entry.Reason = reason;
        if (NeedsAction(entry)) BotState.actionVersion++;
        if (status is not ("discovered" or "judging" or "left_range"))
            entry.MarkerStatus = status;
        entry.Changed = Main.GameUpdateCount;
        var target = entry.Candidate;
        DiagLog.Write("[exploration_opportunity] " + new JsonObject
        {
            ["id"] = target.Id, ["kind"] = target.Kind, ["name"] = target.Name,
            ["x"] = target.X, ["y"] = target.Y, ["status"] = status, ["reason"] = reason,
            ["provider"] = provider, ["cost"] = target.RouteCost, ["in_reach"] = target.InReach
        }.ToJsonString());
    }

    internal static void Reset()
    {
        if (pending is { } work)
        {
            pending = null;
            work.Lifetime.Cancel();
            _ = work.Response.ContinueWith(task =>
            {
                _ = task.Exception;
                work.Lifetime.Dispose();
            }, TaskScheduler.Default);
        }
        entries.Clear();
        BotState.reserved.Clear();
        BotState.order = null;
        BotState.detour = null;
        actor = null;
        relevance = default;
        nextSurvey = nextRequest = 0;
        canExecute = false;
    }

    internal static IEnumerable<OpportunityView> Visible(Player player) => Active && player == actor && Main.worldID == world
        ? entries.Values.Where(e => e.Present).Select(e => new OpportunityView(e.Candidate, e.Status, e.Reason, e.MarkerStatus))
        : Enumerable.Empty<OpportunityView>();

    internal static JsonArray Snapshot(Player player) => new(Visible(player)
        .Select(view =>
        {
            var result = Facts(view.Candidate);
            result["status"] = view.Status;
            result["reason"] = view.Reason;
            return (JsonNode)result;
        }).ToArray());

    static JsonObject Facts(OpportunityCandidate c) => new()
    {
        ["id"] = c.Id, ["kind"] = c.Kind, ["name"] = c.Name, ["x"] = c.X, ["y"] = c.Y,
        ["quantity"] = c.Quantity, ["route_cost"] = c.RouteCost, ["reachability"] = c.Reachability,
        ["in_reach"] = c.InReach, ["locked"] = c.Locked, ["blocked"] = c.BlockedReason,
        ["item_type"] = c.ItemType, ["tile_type"] = c.TileType
    };

    internal static void Tick(Player player, string objective, HttpClient http, CancellationToken token, bool allowActions,
        JsonNode followStartChest = null)
    {
        bool following = AgentTools.FollowingHuman;
        string order = following ? objective ?? "" : null;
        if (actor != player || world != Main.worldID || goal != token || BotState.order != order)
        {
            Reset();
            actor = player;
            world = Main.worldID;
            goal = token;
            BotState.order = order;
        }
        canExecute = allowActions && !Manual.On && !player.dead && !player.suffocating;
        if (following && NativeAgent.TeamScene?["danger"]?.GetValue<bool>() == true)
        {
            canExecute = false;
            YieldToTeam();
        }
        if (player.dead && BotState.detour is { } interrupted)
        {
            BotState.detour = null;
            Note(interrupted.Target, "later", "temporary_risk");
        }
        if (player.dead || Manual.On || player != Main.LocalPlayer) return;
        if (AgentTools.ControlSession.ProtectFishingSpot(player))
        {
            canExecute = false;
            YieldToTeam();
            return;
        }
        ulong now = Main.GameUpdateCount;
        if (OpportunitySurvey.TryBegin(now, ref nextSurvey))
        {
            var current = (AgentTools.Plan.CurrentNodeId, player.miscEquips[4].type, (int)player.statDefense,
                !player.inventory.Take(50).Any(item => item.IsAir));
            bool contextChanged = current != relevance;
            relevance = current;
            foreach (var c in OpportunitySurvey.Read(player))
            {
                if (!entries.TryGetValue(c.Id, out var e))
                    entries.Add(c.Id, e = new Entry(c, now));
                bool couldApproach = e.CanApproach;
                bool actionable = NeedsAction(e);
                bool changed = e.Candidate.InReach != c.InReach || e.Candidate.RequiresExcavation != c.RequiresExcavation;
                e.Candidate = c;
                e.LastSeen = now;
                e.Present = true;
                if (!actionable && NeedsAction(e)) BotState.actionVersion++;
                if (c.Hazard) Note(e, "hazard", "observed_route_hazard");
                else if (BotState.reserved.Contains(c.Id)) Note(e, "pass", "player_reserved");
                else if (!e.CanApproach && e.Status == "take")
                    Note(e, "later", c.BlockedReason ?? "no_route_estimate");
                else if (e.Status is "" or "left_range"
                    || e.CanApproach && (!couldApproach && e.Status is ("later" or "pass" or "failed" or "judging")
                        || changed && e.Status is ("later" or "pass" or "failed")
                        || contextChanged && e.Status is ("later" or "pass")))
                    Note(e, "discovered", "observed");
            }
            foreach (var e in entries.Values)
            {
                if (!e.Present || e.LastSeen == now || e.Status == "executing"
                    || e.Status == "collected" && now - e.Changed < 180) continue;
                e.Present = false;
                if (e.Status != "collected") Note(e, "left_range", "outside_observation");
            }
            foreach (var key in entries.Where(pair => !pair.Value.Present && now - pair.Value.LastSeen > 900)
                .Select(pair => pair.Key).ToArray()) entries.Remove(key);
        }
        if (pending is { Response.IsCompleted: true } work)
        {
            pending = null;
            JsonObject result = null;
            try { result = work.Response.GetAwaiter().GetResult(); }
            catch (Exception error) { DiagLog.Write("[exploration_decision_error] " + error.Message); }
            finally { work.Lifetime.Dispose(); }
            if (work.Review is { } trip && trip == BotState.detour && !trip.Target.Candidate.InReach
                && trip.Target.Status == "executing")
            {
                string choice = result?["answers"]?["detour"]?["choice"]?.ToString();
                if (choice is "temporary_risk" or "competing_work" or "detour_cost") trip.YieldReason = choice;
                DiagLog.Write($"[agent_detour_review] target={trip.Target.Candidate.Id} choice={choice ?? "unavailable"} age={now - trip.Started}");
            }
            for (int i = 0; i < work.Entries.Length; i++)
            {
                var e = work.Entries[i];
                if (work.CheckPermission)
                {
                    string permission = result?["answers"]?[$"permission_{i}"]?["choice"]?.ToString();
                    if (permission == "reserved")
                    {
                        BotState.reserved.Add(e.Candidate.Id);
                        Note(e, "pass", "player_reserved", result["provider"]?.ToString());
                        continue;
                    }
                    if (permission != "allowed")
                    {
                        Note(e, "later", "decision_unavailable", "fallback");
                        e.RetryAt = now + 180;
                        continue;
                    }
                }
                if (!e.Present || e.Status != "judging") continue;
                string choice = result?["answers"]?[$"candidate_{i}"]?["choice"]?.ToString();
                if (choice == null)
                {
                    bool immediate = AgentTools.Watches.LootChestsInReach && e.Candidate.Kind == "chest" && e.Candidate.InReach
                        && e.Candidate.BlockedReason == null && SafeToAct(player);
                    Note(e, immediate ? "take" : "later", "decision_unavailable", "fallback");
                    e.RetryAt = now + 180;
                    continue;
                }
                int split = choice.IndexOf('_');
                Note(e, choice[..split], choice[(split + 1)..], result["provider"]?.ToString());
                e.RetryAt = now + 180;
                if (e.Status == "take" && !e.CanApproach)
                    Note(e, "later", e.Candidate.BlockedReason ?? "no_route_estimate");
            }
        }
        if (canExecute)
        {
            var chest = entries.Values.FirstOrDefault(e => e.Present && e.Status == "take"
                && e.Candidate is { Kind: "chest", InReach: true, BlockedReason: null });
            if (chest != null && SafeToAct(player)
                && AgentTools.TryLootObservedChest(chest.Candidate.X, chest.Candidate.Y) is JsonObject receipt)
            {
                Note(chest, "executing", chest.Reason);
                bool verified = receipt["verified_transfer"]?.GetValue<bool>() == true;
                Note(chest, verified ? "collected" : "failed", verified ? "verified_transfer"
                    : receipt["outcome"]?.ToString() ?? "no_verified_effect");
            }
        }
        if (pending != null || now < nextRequest) return;
        var review = BotState.detour;
        if (review == null || review.YieldReason != null || now < review.NextReview
            || review.Target.Status != "executing" || review.Target.Candidate.InReach) review = null;
        var batch = entries.Values.Where(e => e.Present && e.CanApproach
                && e.Candidate is not { Kind: "drop", InReach: true }
                && (e.Status == "discovered" || e.Status == "later" && now >= e.RetryAt))
            .OrderBy(e => e.Status == "discovered" ? 0 : 1).ThenBy(e => e.Changed)
            .ThenBy(e => e.Candidate.RouteCost ?? int.MaxValue).Take((review == null ? 8 : 7) / (following ? 2 : 1)).ToArray();
        if (batch.Length == 0 && review == null) return;

        var route = RecedingNav.DisplayGoal;
        var leader = AgentTools.FollowingHuman ? AgentTools.FollowTarget() : null;
        var bot = player.Center / 16f;
        JsonObject TripFacts(OpportunityCandidate candidate)
        {
            var facts = Facts(candidate);
            if (leader is not { } target) return facts;
            var approach = candidate.Approach ?? (candidate.X, candidate.Y);
            var via = candidate.InReach ? bot : new Microsoft.Xna.Framework.Vector2(approach.X + .5f, approach.Y + .5f);
            var goal = new Microsoft.Xna.Framework.Vector2(target.X + .5f, target.Y + .5f);
            facts["extra_straight_line_tiles"] = Math.Round((via - bot).Length() + (goal - via).Length() - (goal - bot).Length(), 1);
            facts["leader_gap_at_pickup_tiles"] = Math.Round((goal - via).Length(), 1);
            return facts;
        }
        string[] equipmentColumns = { "slot", "kind", "unlocked", "type", "name", "stack", "prefix", "defense" };
        var context = new JsonObject
        {
            ["objective"] = objective, ["step"] = AgentTools.Plan.CurrentDescription,
            ["destination"] = route is { } d ? new JsonArray(d.X, d.Y) : null,
            ["x"] = player.Center.X / 16, ["y"] = player.Center.Y / 16,
            ["hp"] = player.statLife, ["max_hp"] = player.statLifeMax2, ["defense"] = (int)player.statDefense,
            ["safe_to_interrupt"] = SafeToAct(player),
            ["teammate_advice"] = NativeAgent.TeammateAdvice,
            ["free_slots"] = player.inventory.Take(50).Count(i => i.IsAir),
            ["equipment_columns"] = new JsonArray(equipmentColumns.Select(c => (JsonNode)c).ToArray()),
            ["equipment"] = new JsonArray(Equipment.Snapshot().Select(item => (JsonNode)new JsonArray(
                equipmentColumns.Select(c => item[c]?.DeepClone()).ToArray())).ToArray()),
            ["inventory_columns"] = new JsonArray("type", "name", "count"),
            ["inventory"] = new JsonArray(player.inventory.Take(50).Where(i => !i.IsAir)
                .Select(i => (JsonNode)new JsonArray(i.type, i.Name, i.stack)).ToArray()),
            ["route_cost_units"] = "Relative navigation cost, including digging for excavation_route_estimate. Null means no approach estimated in the current search budget.",
            ["candidates"] = new JsonArray(batch.Select(e => (JsonNode)TripFacts(e.Candidate)).ToArray())
        };
        if (following)
        {
            context["leader"] = AgentTools.TeammateState();
            context["team"] = NativeAgent.TeamScene?.DeepClone();
            context["shared_value"] = "Compare both inventories, equipment and health against the shared request. Consider gathering for either teammate, not just yourself. Avoid competing for the same object. Respect reservations and regroup when danger rises.";
            context["team_priority"] = "Check leader breath, health and recent_hits before starting or continuing a detour. If they are in danger, prioritize staying with them over optional loot. Being underwater with ample air alone is not an emergency.";
            context["leader_chest_at_follow_start"] = followStartChest?.DeepClone();
            if (leader is { } target)
            {
                context["leader_tile"] = new JsonArray(target.X, target.Y);
                context["leader_gap_tiles"] = Math.Round(new Microsoft.Xna.Framework.Vector2(target.X + .5f - bot.X, target.Y + .5f - bot.Y).Length(), 1);
                context["detour_estimate"] = "Extra straight-line tiles via pickup approach vs direct to leader, assuming a stationary leader and ignoring obstacles. Compare the resulting gap with the current gap. Prefer take_on_route over backtracking for incidental loot.";
            }
            context["cooperation"] = "The human leads. Leader dx/dy are relative pixels and velocity is pixels/tick. Respect their restrictions. Stay together, especially if separated, moving away or under attack. Avoid competing for what they are collecting. Only detour for shared exploration when it helps the team and you can catch up. Reconsider any active trip if the human moved on.";
        }
        var hazards = new JsonArray();
        foreach (var e in entries.Values.Where(e => e.Present && e.Candidate.Hazard)
            .OrderBy(e => e.Candidate.RouteCost ?? int.MaxValue).Take(12))
        {
            var facts = Facts(e.Candidate);
            if (hazards.Count == 0)
                context["hazard_columns"] = new JsonArray(facts.Select(pair => (JsonNode)pair.Key).ToArray());
            var values = facts.Select(pair => pair.Value).ToArray();
            facts.Clear();
            hazards.Add(new JsonArray(values));
        }
        context["nearby_hazards"] = hazards;
        var questions = new JsonObject();
        if (review != null)
        {
            review.NextReview = now + 60;
            var trip = TripFacts(review.Target.Candidate);
            trip["elapsed_ticks"] = now - review.Started;
            trip["initial_hp"] = review.InitialHp;
            trip["initial_route_cost"] = review.InitialCost;
            trip["start_xy"] = new JsonArray(review.Origin.X / 16, review.Origin.Y / 16);
            trip["last_survey_age"] = now - review.Target.LastSeen;
            trip["nearest_hostiles"] = new JsonArray(Main.npc
                .Where(n => n is { active: true, friendly: false, damage: > 0 })
                .OrderBy(n => Microsoft.Xna.Framework.Vector2.DistanceSquared(n.Center, player.Center))
                .Take(3).Select(n => (JsonNode)new JsonObject
                {
                    ["name"] = n.FullName, ["hp"] = n.life, ["raw_damage"] = n.damage,
                    ["relative_tiles"] = new JsonArray((n.Center.X - player.Center.X) / 16, (n.Center.Y - player.Center.Y) / 16),
                    ["velocity_px_tick"] = new JsonArray(n.velocity.X, n.velocity.Y)
                }).ToArray());
            context["active_detour"] = trip;
            questions["detour"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = "The current destination serves an optional detour. Compare actual progress, danger and its remaining benefit against resuming the main step and other candidates. A stale survey is not evidence of progress.",
                ["criteria"] = new JsonObject
                {
                    ["continue"] = "Continue collecting this worthwhile target.",
                    ["temporary_risk"] = "Yield to immediate threats and reconsider later.",
                    ["competing_work"] = "Defer for more urgent work.",
                    ["detour_cost"] = "Skip this trip because the remaining benefit does not justify the effort."
                }
            };
        }
        for (int i = 0; i < batch.Length; i++)
        {
            if (following) questions[$"permission_{i}"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = $"Does the human currently forbid this bot from taking candidates[{i}] or its contents? Read objective in chronological order. The latest instruction about this object overrides previous restrictions or permission. Resolve references using leader_chest_at_follow_start and coordinates. Ignore value, distance and safety.",
                ["criteria"] = new JsonObject
                {
                    ["reserved"] = "The player wants this left alone or saved for someone. Closing a container does not revoke that instruction.",
                    ["allowed"] = "No instruction against taking this candidate. Browsing alone does not reserve it.",
                    ["unclear"] = "There is a restriction but it is unclear if it applies here."
                }
            };
            bool interrupt = following && RequiresMining(batch[i].Candidate);
            questions[$"candidate_{i}"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = $"Assess candidates[{i}] independently for this objective. Favor a safe, accessible chest or useful resource on the route. Consider inventory, upgrades, danger, and travel needed to get back to the objective. If the grapple slot is empty, weigh accessible gems that finish or materially advance one hook recipe as mobility and knockback protection. Count only gems of the required kind. Defer likely valuable objects if current work or danger is temporary.",
                ["criteria"] = new JsonObject
                {
                    ["take_on_route"] = interrupt
                        ? "Mine only at a natural stop in reach. Do not interrupt following."
                        : "Collect only when in reach along the current path. Do not redirect movement.",
                    ["take_useful_upgrade"] = interrupt
                        ? "Pause pursuit to mine now, even if already in reach. Choose if worth falling behind."
                        : "Redirect movement now for a goal resource or upgrade worth a separate trip.",
                    ["later_temporary_risk"] = "Retain while danger or access makes collection impractical",
                    ["later_competing_work"] = "Retain for a better moment during the current task",
                    ["pass_detour_cost"] = "Skip because the expected work outweighs the benefit",
                    ["pass_low_value"] = "Skip because the benefit to this player is low"
                }
            };
            Note(batch[i], "judging", "decision_pending");
        }
        nextRequest = now + 30;
        var backend = DecisionBackend.Select();
        var lifetime = CancellationTokenSource.CreateLinkedTokenSource(token);
        lifetime.CancelAfter(TimeSpan.FromSeconds(8));
        pending = new Batch(batch, ScriptDecision.Judge(http, backend,
            new JsonObject { ["state"] = context, ["questions"] = questions }, lifetime.Token), lifetime, review, following);
    }

    static bool SafeToAct(Player p) => !p.dead && !p.suffocating && !p.lavaWet && !AgentTools.ContactEscapeActive
        && !Main.npc.Any(n => n is { active: true, friendly: false, damage: > 0 }
            && (n.boss || Microsoft.Xna.Framework.Vector2.DistanceSquared(n.Center, p.Center) < 96 * 96))
        && FightCoordinator.ProjectilePressure(p).Source == null;

    static bool Available(Entry entry)
    {
        var c = entry.Candidate;
        if (!WorldGen.InWorld(c.X, c.Y)) return false;
        if (c.Kind == "chest")
            return Main.chest.Any(chest => chest != null && chest.x == c.X && chest.y == c.Y
                && chest.item.Any(item => !item.IsAir)) && !Chest.IsLocked(c.X, c.Y);
        if (c.EntityIndex is int index)
            return Main.item[index] is { active: true } item && item.type == c.ItemType
                && Math.Abs(item.Center.X / 16 - c.X) <= 3 && Math.Abs(item.Center.Y / 16 - c.Y) <= 3;
        var tile = Main.tile[c.X, c.Y];
        return tile.HasUnactuatedTile && tile.TileType == c.TileType
            && tile.TileFrameX == c.FrameX && tile.TileFrameY == c.FrameY;
    }

    internal static bool TryClaimTile(int x, int y, int type, out Action<bool> finish)
    {
        finish = null;
        if (!Active || actor != Main.LocalPlayer || world != Main.worldID) return true;
        var entry = entries.Values.FirstOrDefault(e => e.Present && e.Candidate.TileType == type
            && (e.Candidate.Footprint?.Contains(x, y) ?? (e.Candidate.X == x && e.Candidate.Y == y)));
        if (entry == null) return true;
        if (entry.Status is "executing" or "collected" || BotState.reserved.Contains(entry.Candidate.Id)) return false;
        Note(entry, "executing", "passing_detour");
        finish = verified =>
        {
            if (entry.Status != "executing" || !entries.TryGetValue(entry.Candidate.Id, out var current)
                || current != entry) return;
            Note(entry, verified ? "collected" : "discovered", verified ? "verified_transfer" : "no_verified_effect");
        };
        return true;
    }

    internal static JsonObject Take(AgentScript.Reactions scope)
    {
        var idle = new JsonObject { ["active"] = actor != null && actor == Main.LocalPlayer && !goal.IsCancellationRequested };
        if (!canExecute || actor != Main.LocalPlayer || !SafeToAct(actor)
            || !AgentTools.ControlAllows(ControlBehavior.Workflow, ControlChannels.ItemUse, delegated: true))
            return idle;
        foreach (var e in entries.Values.Where(NeedsAction)
            .OrderBy(e => e.Candidate.RouteCost ?? int.MaxValue).ThenBy(e => e.Changed))
        {
            var c = e.Candidate;
            if (c.BlockedReason != null) { Note(e, "later", c.BlockedReason); continue; }
            if (!c.RouteCost.HasValue) { Note(e, "later", "no_route_estimate"); continue; }
            if (!Available(e))
            {
                Note(e, "failed", "no_longer_available");
                continue;
            }
            bool passing = e.Reason == "on_route";
            if (passing && !AgentTools.CanCollect(actor, c.X, c.Y, AgentTools.MiningTool(actor))) continue;
            if (RequiresMining(c) && !AgentTools.ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true))
                continue;
            if (c.ItemType is int type) e.CountBefore = actor.CountItem(type);
            var result = Facts(c);
            result["on_route"] = passing;
            result["active"] = true;
            result["count_before"] = e.CountBefore;
            result["approach"] = c.Approach is { } a ? new JsonArray(a.X, a.Y) : null;
            if (c.TileType is int tile) result["tile_name"] = Terraria.ID.TileID.Search.GetName(tile);
            float dx = c.X + .5f - actor.Center.X / 16, dy = c.Y + .5f - actor.Center.Y / 16;
            result["mine_dir"] = Math.Abs(dx) >= Math.Abs(dy) ? dx >= 0 ? "right" : "left" : dy >= 0 ? "down" : "up";
            Note(e, "executing", e.Reason);
            var trip = BotState.detour = new Detour(e, actor);
            scope.OnRouteOnly = passing;
            scope.DetourSafe = () =>
            {
                if (passing && (!Available(e) || !AgentTools.CanCollect(actor, c.X, c.Y, AgentTools.MiningTool(actor))))
                    trip.YieldReason = "no_longer_in_reach";
                return trip.YieldReason == null && SafeToAct(Main.LocalPlayer);
            };
            return result;
        }
        return idle;
    }

    internal static JsonObject Finish(string id, JsonNode result)
    {
        if (actor != Main.LocalPlayer || !entries.TryGetValue(id, out var e) || e.Status != "executing")
            return new JsonObject();
        var c = e.Candidate;
        var trip = BotState.detour;
        if (trip?.Target == e) BotState.detour = null;
        bool verified = c.Kind == "chest" ? result?["new_chest_loot_verified"]?.GetValue<bool>() == true
            : c.ItemType is int type && actor.CountItem(type) > e.CountBefore;
        if (!verified && RequiresMining(c) && result?["outcome"]?.ToString() is "done" or "removed" && !Available(e))
        {
            Note(e, "harvested", "pickup_unverified");
            return new JsonObject { ["verified"] = false, ["removed"] = true };
        }
        if (!verified && result?["outcome"]?.ToString() == "detour_yielded")
        {
            string reason = trip?.Target == e ? trip.YieldReason ?? "temporary_risk" : "temporary_risk";
            Note(e, reason == "detour_cost" ? "pass" : "later", reason);
            e.RetryAt = Main.GameUpdateCount + 180;
            return new JsonObject { ["verified"] = false };
        }
        if (!verified && result?["outcome"]?.ToString() == "input_yielded_to_primary")
        {
            Note(e, "take", e.Reason);
            return new JsonObject { ["verified"] = false };
        }
        Note(e, verified ? "collected" : "failed", verified ? "verified_transfer"
            : result?["error"]?.ToString() ?? "no_verified_effect");
        return new JsonObject { ["verified"] = verified };
    }
}
