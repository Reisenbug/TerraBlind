using System;
using System.Linq;
using System.Text.Json.Nodes;
using Terraria;

namespace TerraBlind;

public partial class NativeAgent
{
    ulong nextTeamSample, nextTeamDecision, lastWorkTick, lastHumanUse;
    ulong nextGearReview;
    string teamActivity, contribution, lastTeamChoice, talkTopic;
    int teamFingerprint, lastTeamDecision, lastReview;
    bool teamUnavailable;
    JsonObject lastWork;

    internal static bool Protecting(Player p) => p != null && _instance?.Session(p) is { lastTeamChoice: "protect" } session
        && session.teamScene?["danger"]?.GetValue<bool>() == true;

    partial void ObserveRequest(string text, string kind)
    {
        if (ConversationOnly(kind)) return;
        talkTopic = null;
        lastTeamDecision = 0;
        lastTeamChoice = null;
        teamReview = null;
        contribution = kind == "contribution" ? text : null;
        lastWork = null;
        lastWorkTick = Main.GameUpdateCount;
        lastReview = 0;
        nextTeamDecision = lastWorkTick + 180;
    }

    partial void ObserveWork(JsonObject evidence)
    {
        if (teamScene == null && contribution == null) return;
        lastWorkTick = Main.GameUpdateCount;
        lastWork = evidence;
    }

    static JsonArray Gear(Player player) => new(player.armor.Take(10).Concat(player.miscEquips)
        .Where(i => !i.IsAir).Select(i => (JsonNode)new JsonArray(i.type, i.AffixName())).ToArray());

    static JsonArray Supplies(Player player) => new(player.inventory.Take(58).Where(i => !i.IsAir)
        .GroupBy(i => i.type).Select(g => (JsonNode)new JsonArray(g.Key, g.First().Name, g.Sum(i => (long)i.stack))).ToArray());

    static bool TeamDanger(Player player) => player.dead || player.suffocating || player.lavaWet
        || FightCoordinator.ProjectilePressure(player).Source != null
        || Main.npc.Any(n => n is { active: true, friendly: false, damage: > 0 }
            && (n.boss || Microsoft.Xna.Framework.Vector2.DistanceSquared(n.Center, player.Center) < 96 * 96));

    partial void ObserveTeam(Player bot, bool following)
    {
        ulong now = Main.GameUpdateCount;
        if (Manual.On || PvpDuel.Active || bot.dead || !(following || AgentTools.Actions.FollowYielding)
            || AgentTools.DefenseLeader(bot) is not { active: true, dead: false } human)
        {
            if (teamScene != null) teamRevision++;
            teamScene = null;
            teamReview = null;
            talkTopic = null;
            return;
        }
        if (nextTeamSample == 0) nextTeamSample = now + ReviewOffset(bot);
        if (now < nextTeamSample) return;
        nextTeamSample = now + 20;
        var held = human.HeldItem;
        bool usingItem = human.controlUseItem || human.itemAnimation > 0;
        if (usingItem) lastHumanUse = now;
        bool usingRecently = usingItem || lastHumanUse != 0 && now - lastHumanUse < 60 && teamActivity == $"use:{held.type}";
        string activity = usingRecently ? $"use:{held.type}" : human.chest != -1 ? "chest"
            : human.velocity.LengthSquared() > 0 ? "moving" : "idle";
        bool danger = TeamDanger(human) || TeamDanger(bot);
        var nearby = ExplorationOpportunities.Visible(bot)
            .OrderBy(o => o.Candidate.RouteCost ?? int.MaxValue).Take(8).ToArray();
        var hash = new HashCode();
        var discoveries = new HashCode();
        foreach (var o in nearby)
        {
            discoveries.Add(o.Candidate.Id);
            discoveries.Add(o.Status);
        }
        int opportunities = discoveries.ToHashCode();
        hash.Add(opportunities);
        hash.Add(activity);
        hash.Add(held.type);
        hash.Add(danger);
        hash.Add(human.statLife); hash.Add(bot.statLife);
        foreach (var item in human.inventory.Concat(human.armor).Concat(bot.inventory).Concat(bot.armor))
        {
            hash.Add(item.type); hash.Add(item.stack); hash.Add(item.prefix);
        }
        var settings = BotSettings.For(bot);
        var sender = settings.Requests.LastOrDefault();
        bool gearCheck = !danger && human.velocity.LengthSquared() == 0 && now >= nextGearReview
            && contribution == null && AgentTools.Actions.PersistentlyFollowing
            && Microsoft.Xna.Framework.Vector2.DistanceSquared(bot.Center, human.Center) <= 12 * 16 * 12 * 16
            && !CombatLoadout.HasDistanceOption(bot);
        hash.Add(gearCheck);
        hash.Add(sender);
        hash.Add(lastWork);
        hash.Add(contribution);
        int fingerprint = hash.ToHashCode();
        if (teamScene == null || fingerprint != teamFingerprint)
        {
            if (teamActivity != activity || teamScene == null)
            {
                if (teamScene == null || activity is not ("moving" or "idle") || teamActivity is not ("moving" or "idle"))
                {
                    teamRevision++;
                    _inventoryReviewTick = _potionReviewTick = 0;
                }
            }
            teamActivity = activity;
            teamFingerprint = fingerprint;
            teamScene = new JsonObject
            {
                ["activity"] = activity, ["human_held"] = held.Name, ["pick"] = held.pick, ["axe"] = held.axe,
                ["hammer"] = held.hammer, ["damage"] = held.damage, ["places_tile"] = held.createTile,
                ["danger"] = danger, ["human_items"] = Supplies(human), ["human_gear"] = Gear(human),
                ["review_missing_reusable_ranged_attack"] = gearCheck,
                ["bot_items"] = Supplies(bot), ["bot_gear"] = Gear(bot), ["shared_request"] = contribution,
                ["last_bot_result"] = lastWork?.DeepClone(),
                ["nearby"] = new JsonArray(nearby.Select(o => (JsonNode)new JsonObject
                {
                    ["name"] = o.Candidate.Name, ["x"] = o.Candidate.X, ["y"] = o.Candidate.Y,
                    ["cost"] = o.Candidate.RouteCost, ["status"] = o.Status, ["reason"] = o.Reason
                }).ToArray())
            };
        }
        if (danger) ExplorationOpportunities.YieldToTeam();
        if (!following || now < nextTeamDecision || _instance.instructionDecisions.ContainsKey(bot)
            || !AgentTools.Actions.PersistentlyFollowing || AgentTools.Actions.FollowYielding
            || _answer != null || delivery != null || _pending != null || HasPausedHostedWork(bot)) return;
        bool check = contribution != null && (lastWork != null || now - lastWorkTick >= 300) && modelPhase == null;
        int decisionStamp = HashCode.Combine(fingerprint, check);
        if (lastTeamDecision == decisionStamp) return;
        string revision = $"{fingerprint}:{now}";
        if (!_parallel.CanOffer("team", revision)) return;
        var backend = DecisionBackend.For(bot);
        if (string.IsNullOrEmpty(backend.Key))
        {
            nextTeamDecision = now + 600;
            if (Config.I.AgentDecisionEnabled) TeamFallback(bot);
            return;
        }
        nextTeamDecision = now + 180;
        lastTeamDecision = decisionStamp;
        string handle = AgentTools.Actions.PrimaryHandle;
        var state = new JsonObject
        {
            ["team"] = teamScene.DeepClone(), ["human"] = AgentTools.TeammateState(),
            ["bot"] = AgentTools.LeaderVitals(bot), ["instruction"] = hostedIntent,
            ["advice"] = teammateAdvice, ["last_choice"] = lastTeamChoice,
            ["ticks_since_work"] = now - lastWorkTick, ["review_requested"] = check,
            ["conversation"] = settings.Memory, ["mine_together"] = AgentTools.Actions.HelpMining,
            ["recently_crafted_not_inventory"] = settings.CraftHistory,
            ["experience"] = settings.CurrentExperience?.DeepClone(), ["skill_history"] = teamSkills?.DeepClone()
        };
        var options = new JsonObject
        {
            ["stay"] = "Keep pace while traveling or escorting. During a safe pause choose this only if already contributing or no useful action is available.",
            ["protect"] = "Yield optional work to regroup or defend a threatened teammate.",
            ["offer"] = "Ask about division of labor, offer spare supplies or point out a useful opportunity. Avoid repetition.",
            ["help"] = "A concrete safe nearby contribution to agreed shared work is needed. Have the planner choose a target, tool or learned skill and return. No unsolicited destructive work.",
            ["repair"] = "Bot's actual actions do not match the request or progress stalled. Ask planner to inspect evidence and change approach."
        };
        if (AgentTools.LeaderMining(human) && !AgentTools.Actions.HelpMining)
            options["dig"] = "Share the human's exact pickaxe target when joint digging is welcome.";
        if (state["skill_history"] is JsonArray { Count: > 0 })
            options["skill"] = "A known technique fits the shared task better than the current action. Have the planner recheck prerequisites and apply it.";
        if (check)
        {
            if (HasTeamOutcome(lastWork))
                options["done"] = "Own action result satisfies the requested contribution. Drops or inventory alone are not evidence.";
            options["obsolete"] = "Player withdrew this requirement or changed plans. Do not repeat it.";
        }
        var request = new JsonObject { ["state"] = state, ["questions"] = new JsonObject
        {
            ["cooperate"] = new JsonObject { ["type"] = "choice", ["criteria"] = options,
                ["instructions"] = "Choose one useful action now. While the human pauses, look for short useful contributions to agreed goals, including missing supplies or gear. Avoid duplicating pickups underway or work already done. Return to the leader when they move on. Respect restrictions and prior commitments. Conversation › human, ‹ bot. Compare both loadouts, real outcomes, safety, separation and detour cost. Never treat a follow switch as harvesting." }
        }};
        if (gearCheck)
            request["questions"]["prepare"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = "You have no ready reusable distance attack. Check your own supplies for an upgrade before the next fight. Treat tools and stabbing attacks as close range. Respect the player's role and material reservations.",
                ["criteria"] = new JsonObject
                {
                    ["review"] = "Exploring or preparing together and my own materials could provide a useful weapon or ammunition now. Check recipes without waiting for the player to ask.",
                    ["skip"] = "Only escorting, already well armed for nearby enemies, no plausible supplies, or the player restricted crafting or fighting."
                }
            };
        _parallel.Offer("team", revision, async ct =>
        {
            try { return await ScriptDecision.Judge(_http, backend, request, ct); }
            catch (Exception) when (!ct.IsCancellationRequested) { return new JsonObject(); }
        }, result =>
        {
            var receipt = new JsonObject();
            if (Main.LocalPlayer != bot || !AgentTools.Actions.PersistentlyFollowing || AgentTools.Actions.PrimaryHandle != handle
                || AgentTools.DefenseLeader(bot) != human || _instance.instructionDecisions.ContainsKey(bot)
                || !ReferenceEquals(sender, settings.Requests.LastOrDefault()) || teamScene == null
                || lastWorkTick > now || delivery != null || _answer != null || _pending != null) return receipt;
            var choice = result["answers"]?["cooperate"]?["choice"]?.ToString();
            if (choice == null)
            {
                TeamFallback(bot);
                lastTeamDecision = 0;
                nextTeamDecision = Main.GameUpdateCount + 600;
                return receipt;
            }
            teamUnavailable = false;
            if (choice is "stay" or "help" && gearCheck && result["answers"]?["prepare"]?["choice"]?.ToString() == "review"
                && teamScene["review_missing_reusable_ranged_attack"]?.GetValue<bool>() == true
                && human.velocity.LengthSquared() == 0 && contribution == null && !CombatLoadout.HasDistanceOption(bot))
                choice = "prepare";
            if (choice != "stay" && (TeamDanger(bot) || TeamDanger(human))) choice = "protect";
            if (choice == "dig")
            {
                if (!AgentTools.LeaderMining(human) || AgentTools.Actions.HelpMining) return receipt;
                AgentTools.Actions.SetMiningHelp(true);
            }
            else if (choice == "protect")
                ExplorationOpportunities.YieldToTeam();
            else if (choice == "offer")
                talkTopic = "Offer concrete help or supplies based on both inventories and current work. Ask before giving anything.";
            else if (choice is "done" or "obsolete")
            {
                if (choice == "done") settings.RememberTeamResult(contribution, "decision_review", lastWork);
                contribution = null;
                teamFingerprint = 0;
            }
            if (choice is "help" or "repair" or "skill" or "prepare")
            {
                bool prepare = choice == "prepare";
                int reviewKey = HashCode.Combine(choice, contribution, activity, held.type, opportunities, lastWork?.ToJsonString());
                if ((!prepare && lastReview == reviewKey) || teamReview != null || _goalOptions != null) return receipt;
                if ((!prepare && teamFingerprint != fingerprint) || ExplorationOpportunities.TakingDetour || InventoryBusy() || modelPhase != null)
                {
                    lastTeamDecision = 0;
                    return receipt;
                }
                lastReview = reviewKey;
                if (prepare) nextGearReview = Main.GameUpdateCount + 3600;
                if (choice == "repair" && contribution != null)
                    settings.RememberTeamResult(contribution, "needs_review", lastWork);
                string review = $"Internal teammate observation ({choice}), not a new player order. Check the original request and current situation. "
                    + "Perform only authorized nearby work. Use a suitable saved skill or gathering tool, avoid competing for the same target. "
                    + "Preserve the follow handle. If the player moved on or there is danger, regroup. Verify your actual contribution. "
                    + "On failure change strategy, never repeat blindly. Ask before spending shared items, modifying builds or giving equipment. "
                    + "Record reusable lessons using the skill library only after verification.\n" + state.ToJsonString(AgentTools.ModelJson);
                if (prepare)
                    review = "During this safe pause, check live recipes, ammunition and stations for a useful distance attack. "
                        + "Use only your own unreserved common supplies. If feasible, craft and verify the weapon AND usable ammo, then resume following. "
                        + "Skip if the human is moving on, materials are committed or current gear is adequate. Do not start a gathering trip.\n" + review;
                if (HasLiveInstruction) teamReview = review;
                else _pending = _instructionHandoff = review;
            }
            if (choice is "help" or "repair" or "dig" or "skill" && choice != lastTeamChoice)
            {
                string message = choice switch
                {
                    "help" => InstructionText("Checking how to help with your work.", "正在查看可以分担的工作。"),
                    "skill" => InstructionText("Checking a learned technique for this task.", "正在核对已学技能是否适用。"),
                    "repair" => InstructionText("Checking why my last action didn't help.", "正在检查上一步为什么没帮上忙。"),
                    _ => InstructionText("Joining your pickaxe swings.", "一起挖你正在挖的格子。")
                };
                AgentPanel.Record(bot.whoAmI, false, DecisionReceipt(message));
            }
            lastTeamChoice = choice;
            receipt["choice"] = choice;
            return receipt;
        }, _cancel.Token);
    }

    void TeamFallback(Player bot)
    {
        if (teamUnavailable) return;
        teamUnavailable = true;
        AgentPanel.Record(bot.whoAmI, false, InstructionText("Team decisions unavailable. Following and manual requests still work.",
            "协作决策不可用，仍会跟随并接收你的指令。"));
    }
}
