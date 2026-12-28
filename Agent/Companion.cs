using System;
using System.IO;
using System.Text.Json;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;

namespace TerraBlind;

public partial class NativeAgent
{
    CancellationTokenSource companionFollow;
    string respawnIntent;
    CancellationTokenSource respawnOwner;
    Delivery assessedDelivery;
    (int X, int Y)? stalledLeader;
    Task<string> aside;
    string tripHandle, lastScene;
    ulong nextAside, nextSample, sampledAt, nextCatchUp;
    BotSettings.Turn lastTurn;
    (bool Bot, bool Human) deaths;
    Task<string> deathReaction;
    static readonly SemaphoreSlim speechLane = new(1, 1);

    internal static class Companion
    {
        internal static bool AutomaticFollow(NativeAgent session) =>
            session.companionFollow is { IsCancellationRequested: false } owner && owner == session._cancel;

        internal static void Stop(Player player)
        {
            var settings = BotSettings.For(player);
            if (settings.Mode == 0) return;
            settings.Mode = 0;
            settings.Save();
        }

        internal static void TakeControl(Player player)
        {
            if (_instance?.Session(player) is { } session && AutomaticFollow(session))
                Release(player, session);
        }

        internal static void ChangeMode(Player player, int previousMode)
        {
            if (_instance is not { } host || HostedBot.Identity(player) == null) return;
            var session = host.GetOrCreateSession(player);
            int mode = BotSettings.For(player).Mode;
            session.respawnIntent = null;
            if (previousMode == mode) return;
            session.CancelExpectedGift();
            session.guardingWait = false;
            if (AutomaticFollow(session)) Release(player, session);
            session.stalledLeader = null;
        }

        internal static void RetryFollow(Player player)
        {
            if (_instance is not { } host || HostedBot.Identity(player) == null) return;
            var session = host.GetOrCreateSession(player);
            session.stalledLeader = null;
            using var context = new HostedAgentContext(player);
            if (session.status == "failed" && !session.HasLiveInstruction && !AgentTools.Plan.Incomplete)
                session.status = "idle";
        }

        internal static string FollowStatus(Player player)
        {
            if (!Config.I.AgentEnabled || _instance is not { } host) return "FollowDisabled";
            if (HostedBot.Piloting && HostedBot.ViewedPlayer == player || Manual.On) return "FollowManual";
            if (player.dead || Main.LocalPlayer.dead) return "FollowDead";
            if (PvpDuel.Active || !HostedBot.CanAssistHuman(player, Main.LocalPlayer)) return "FollowUnavailable";
            using var context = new HostedAgentContext(player);
            if (AgentTools.Actions.PersistentlyFollowing) return "Following";
            if (HasPausedHostedWork(player)) return "FollowPaused";
            if (host.Session(player) is not { } session) return "FollowPending";
            if (session.stalledLeader != null) return "FollowStalled";
            if (Main.gamePaused) return "FollowGamePaused";
            return !Occupied(host, player, session) && Ready(player, session) ? "FollowPending" : "FollowBusy";
        }

        static bool Occupied(NativeAgent host, Player player, NativeAgent session) =>
            AgentTools.Actions.FollowYielding || host.instructionDecisions.ContainsKey(player)
            || session.guardingWait || HasPausedHostedWork(player) || session.HasLiveInstruction || session._answer != null;

        static bool Ready(Player player, NativeAgent session) =>
            session.status is "idle" or "complete" && !AgentTools.TaskPolicyKeepsAlive
            && !AgentTools.Plan.Incomplete && !AgentTools.Actions.HasPrimaryControl
            && session.CanStartInstructionMovement(player);

        static void Release(Player player, NativeAgent session)
        {
            session.companionFollow = null;
            HostedBot.RunAsActor(player, () =>
            {
                session.Cancel();
                session.hostedIntent = null;
            });
        }

        internal static void Tick(Player player)
        {
            if (_instance is not { } host || Main.gamePaused || !Config.I.AgentEnabled) return;
            var settings = BotSettings.For(player);
            var session = host.GetOrCreateSession(player);
            using var context = new HostedAgentContext(player);
            bool following = AutomaticFollow(session);
            var human = Main.LocalPlayer;
            if (!Manual.On && !PvpDuel.Active && !HostedBot.IsPiloted(player) && human.active)
                session.ObserveDeaths(player, human, settings);
            bool blocked = Manual.On || PvpDuel.Active || HostedBot.IsPiloted(player) || session.walkOnly;
            if ((player.dead || session.reunionPending) && session.TryOrderedReunion(settings.Rejoin, player.dead, blocked,
                !human.dead && human.active && !host.instructionDecisions.ContainsKey(player), () =>
                {
                    if (!HostedBot.CanJoinHuman(player, human)) return false;
                    bool joined = false;
                    HostedBot.RunAsActor(player, () =>
                    {
                        joined = HostedBot.JoinHuman(human);
                        if (!joined) return;
                        AgentTools.InvalidateScene();
                        AgentTools.RefreshFollow();
                    });
                    return joined;
                }))
            {
                session.respawnIntent = null;
                AgentPanel.Record(player.whoAmI, false, InstructionText("Rejoined you after respawn.", "已按约定在复活后传送会合。"));
            }
            if (session.respawnOwner != session._cancel || Manual.On || PvpDuel.Active || HasPausedHostedWork(player))
                session.respawnIntent = null;
            if ((player.dead || human.dead) && settings.Rejoin == null && !Manual.On && !PvpDuel.Active && !HasPausedHostedWork(player)
                && (following || AgentTools.Actions.PersistentlyFollowing))
            {
                session.respawnIntent = session.hostedIntent;
                session.respawnOwner = session._cancel;
            }
            if (PvpDuel.Active)
            {
                session.companionFollow = null;
                session.stalledLeader = null;
                return;
            }
            if (human.dead && !player.dead && !Manual.On && !HostedBot.IsPiloted(player))
            {
                session.stalledLeader = null;
                return;
            }
            if (Manual.On || !HostedBot.CanAssistHuman(player, Main.LocalPlayer))
            {
                if (following) Release(player, session);
                session.stalledLeader = null;
                return;
            }
            if (AgentTools.Actions.PersistentlyFollowing)
            {
                session.ConsiderReunion(player, Main.LocalPlayer, settings);
                session.ChatOnTrip(player, Main.LocalPlayer, settings);
                return;
            }
            if (settings.Mode != 1 || Occupied(host, player, session)) return;
            var leader = Main.LocalPlayer;
            var target = ((int)(leader.Center.X / 16), (int)(leader.Bottom.Y / 16) - 1);
            if (following)
            {
                session.stalledLeader = target;
                Release(player, session);
                return;
            }
            if (session.stalledLeader == target || !Ready(player, session)) return;
            string intent = session.respawnIntent ?? InstructionText("Stay with me. Help along the way and let me lead.",
                "和我同行，沿途搭把手，我来带路。");
            var receipt = session.StartInstructionMovement(player, intent, true, null, false);
            if (receipt == null || receipt["error"] != null)
            {
                session.stalledLeader = target;
                Release(player, session);
                return;
            }
            session.companionFollow = session._cancel;
            session.stalledLeader = null;
            session.ConsiderReunion(player, leader, settings);
        }
    }

    void ObserveDeaths(Player bot, Player human, BotSettings settings)
    {
        var current = (Bot: bot.dead, Human: human.dead);
        bool lostBot = current.Bot && !deaths.Bot;
        bool lostHuman = current.Human && !deaths.Human;
        deaths = current;
        if (settings.Talk == 0)
        {
            deathReaction = null;
            return;
        }
        if (lostBot || lostHuman)
        {
            aside = null;
            deathReaction = null;
            nextAside = Main.GameUpdateCount + 600;
            var input = JsonSerializer.Serialize(new
            {
                bot = bot.name, human = human.name, botJustDied = lostBot, humanJustDied = lostHuman,
                botDead = current.Bot, humanDead = current.Human, activity = hostedIntent,
                recent = settings.Memory, locale = Terraria.Localization.Language.ActiveCulture.Name
            }, AgentTools.ModelJson);
            deathReaction = Speak(bot, settings, input, "You are the bot playing Terraria with the human. Persona: " + settings.EffectivePersona
                + "\nReact to the death in one short personal line in the human's language or game locale. Use past tense; they may already be back. Don't invent a cause, actions or promises. Return JSON with one field say.",
                chatLifetime.Token, true, releaseLane: false);
        }
        if (deathReaction is not { IsCompleted: true } reaction) return;
        deathReaction = null;
        if (reaction.IsCompletedSuccessfully && !string.IsNullOrWhiteSpace(reaction.Result))
            AgentChat.Say(reaction.Result, attention: true);
        else
            AgentPanel.Record(bot.whoAmI, false, InstructionText("Death event · chat unavailable", "队伍阵亡事件 · 暂时无法回复"));
    }

    void ConsiderReunion(Player bot, Player human, BotSettings settings)
    {
        if (reunionPending) return;
        if (settings.Rejoin != null) respawnIntent = null;
        var gift = delivery;
        if (gift == null) assessedDelivery = null;
        bool stalled = respawnIntent == null && gift == null && AgentTools.FollowNeedsHelp;
        if (respawnIntent == null && ReferenceEquals(gift, assessedDelivery)
            && (!stalled || Main.GameUpdateCount < nextCatchUp)) return;
        if (_instance.instructionDecisions.ContainsKey(bot) || _cancel is not { IsCancellationRequested: false }) return;
        if (walkOnly || WithinReach(bot, human))
        {
            respawnIntent = null;
            assessedDelivery = gift;
            return;
        }
        if (!HostedBot.CanJoinHuman(bot, human)) return;
        string handle = AgentTools.Actions.PrimaryHandle;
        string revision = $"{handle}:{Main.GameUpdateCount}";
        if (!_parallel.CanOffer("reunion", revision)) return;
        string previous = respawnIntent;
        respawnIntent = null;
        assessedDelivery = gift;
        if (!Config.I.AgentDecisionEnabled) return;
        if (stalled) nextCatchUp = Main.GameUpdateCount + 300;
        var backend = DecisionBackend.For(bot);
        var lastRequest = settings.Requests.LastOrDefault();
        var request = new JsonObject
        {
            ["state"] = new JsonObject
            {
                ["intent"] = hostedIntent, ["follow_before_death"] = previous, ["follow_stalled"] = stalled,
                ["delivery"] = gift == null ? null : DeliveryFacts(gift),
                ["recent_player_messages"] = new JsonArray(settings.Requests.TakeLast(6)
                    .Select(t => (JsonNode)t.Text).ToArray()),
                ["distance_tiles"] = Microsoft.Xna.Framework.Vector2.Distance(bot.Center, human.Center) / 16,
                ["bot"] = AgentTools.LeaderVitals(bot), ["human"] = AgentTools.LeaderVitals(human),
                ["human_moving"] = human.velocity.LengthSquared() > 0
            },
            ["questions"] = new JsonObject
            {
                ["travel"] = new JsonObject
                {
                    ["type"] = "choice",
                    ["instructions"] = "Rejoin your human teammate after respawn, a stalled pursuit or to deliver a requested item. Prefer a free teleport when it saves travel or the human is moving away. Walk for a short gap, dangerous arrival, unclear permission, a requested route, walking only or any no-teleport instruction.",
                    ["criteria"] = new JsonObject { ["walk"] = "Keep walking.", ["join"] = "Teleport the bot to the human once and continue following." }
                }
            }
        };
        _parallel.Offer("reunion", revision, ct => ScriptDecision.Judge(_http, backend, request, ct), answer =>
        {
            if (Main.LocalPlayer != bot || walkOnly || !AgentTools.Actions.PersistentlyFollowing
                || stalled && (!AgentTools.FollowNeedsHelp || Manual.On || PvpDuel.Active || HasPausedHostedWork(bot))
                || AgentTools.Actions.PrimaryHandle != handle || !ReferenceEquals(gift, delivery)
                || _instance.instructionDecisions.ContainsKey(bot) || !ReferenceEquals(lastRequest, settings.Requests.LastOrDefault())
                || !HostedBot.CanAssistHuman(bot, human) || WithinReach(bot, human)) return new JsonObject();
            string choice = answer["answers"]?["travel"]?["choice"]?.ToString();
            if (choice == null) AgentPanel.Record(bot.whoAmI, false, InstructionText("Decision unavailable. I'll catch up on foot.", "即时决策不可用，我会走过来。"));
            bool joined = choice == "join" && HostedBot.JoinHuman(human);
            if (joined)
            {
                AgentTools.InvalidateScene();
                AgentTools.RefreshFollow();
                AgentPanel.Record(bot.whoAmI, false, DecisionReceipt(stalled
                    ? InstructionText("Teleported to catch up.", "跟随受阻，已传送会合。")
                    : gift != null
                    ? InstructionText("Teleported to you for delivery.", "为交付物品，已传送到你身边。")
                    : InstructionText("Reunited after respawn.", "复活后已传送会合。")));
            }
            else if (choice != null)
                AgentPanel.Record(bot.whoAmI, false, DecisionReceipt(InstructionText("Catching up on foot.", "正在步行追上你。")));
            return new JsonObject { ["travel"] = joined ? "teleported" : "walking" };
        }, _cancel.Token);
    }

    void ChatOnTrip(Player bot, Player human, BotSettings settings)
    {
        ulong now = Main.GameUpdateCount;
        string handle = AgentTools.Actions.PrimaryHandle;
        if (tripHandle != handle)
        {
            tripHandle = handle;
            lastScene = null;
            nextAside = nextSample = now + 180;
            aside = null;
        }
        if (settings.Talk == 0 || _cancel == null || _cancel.IsCancellationRequested)
        {
            aside = null;
            return;
        }
        var recent = settings.Recent.LastOrDefault();
        bool busy = replying || _instance.instructionDecisions.ContainsKey(bot) || modelPhase != null || _answer != null
            || _pending != null || Combat.AimTarget != null || FightCoordinator.OwnsUseInput;
        if (aside != null)
        {
            if (!aside.IsCompleted) return;
            var reply = aside;
            aside = null;
            if (busy || recent != lastTurn || !reply.IsCompletedSuccessfully || string.IsNullOrWhiteSpace(reply.Result))
            {
                DiagLog.Write($"[companion-chat] skipped busy={busy} superseded={recent != lastTurn} elapsed_ticks={now-sampledAt}");
                return;
            }
            lastAside = reply.Result;
            AgentChat.Say(reply.Result, attention: true);
            DiagLog.Write($"[companion-chat] actor={bot.whoAmI} elapsed_ticks={now-sampledAt}");
            nextAside = now + (settings.Talk == 2 ? 12UL : 25UL) * 60;
            return;
        }
        if (busy || now < nextSample || now < nextAside) return;
        nextSample = now + 60;
        var scene = new
        {
            bot = State(bot), human = State(human), helpingMine = AgentTools.Actions.HelpMining,
            team = teamScene, topic = talkTopic,
            discoveries = ExplorationOpportunities.Visible(bot).Take(6).Select(o => new { o.Candidate.Name, o.Status }).ToArray()
        };
        var snapshot = JsonSerializer.Serialize(scene, AgentTools.ModelJson);
        if (lastScene == snapshot) return;
        lastScene = snapshot;
        lastTurn = recent;
        sampledAt = now;
        nextAside = now + (settings.Talk == 2 ? 12UL : 25UL) * 60;
        string input = JsonSerializer.Serialize(new
        {
            shared = SharedContext(settings),
            scene, locale = Terraria.Localization.Language.ActiveCulture.Name
        }, AgentTools.ModelJson);
        string system = "You are a Terraria teammate playing alongside the human. Persona: " + settings.EffectivePersona
            + "\nThis is a background opportunity to initiate conversation, not a new instruction. Use your own words and judgment. "
            + "Make it personal, brief and grounded in the scene and recent conversation. Consider the topic, both inventories, unmet needs and how to divide work. A pickup does not prove you helped. Leave room for a reply. "
            + "Match the human's language, otherwise the game locale. Check earlier agreements and current equipment on both sides. Don't offer completed work again or confuse your needs with the human's. Avoid narrated status or repeating yourself. "
            + "You cannot act in this turn. Do not invent obstacles, commitments or outcomes. Return only JSON with a single string field say. "
            + (recent == null ? "This is your first exchange. Introduce yourself in character or ask what the two of you should do together."
                : "Use an empty string when silence fits better.");
        if (!speechLane.Wait(0)) { lastScene = null; nextAside = now + 60; return; }
        talkTopic = null;
        aside = Speak(bot, settings, input, system, _cancel.Token, true, releaseLane: true);

        object State(Player p) => new
        {
            p.name, x = (int)(p.Center.X / 16), y = (int)(p.Center.Y / 16), hp = p.statLife, maxHp = p.statLifeMax2,
            held = p.HeldItem.Name, usingItem = p.controlUseItem || p.itemAnimation > 0, moving = p.velocity.LengthSquared() > 0,
            inventory = teamScene == null ? Supplies(p) : null, gear = teamScene == null ? Gear(p) : null,
            weapons = p.inventory.Take(50).Where(it => !it.IsAir && it.damage > 0).Select(it => new { it.Name, it.damage }).ToArray()
        };
    }

    readonly JsonArray pendingChat = new();
    bool replying;

    object SharedContext(BotSettings settings) => new
    {
        objective = hostedIntent, request = contribution, progress = lastWork, experience = settings.CurrentExperience,
        recentlyCraftedNotCurrentInventory = settings.CraftHistory,
        chat = settings.SharedTurns().Select(t => new { speaker = t.Sent ? "human" : "bot", t.Text }).ToArray()
    };

    Task ReplyDuringPlay(Player bot, string text)
    {
        pendingChat.Add(text);
        return replying ? Task.CompletedTask : AnswerChat(bot);
    }

    static partial void FillBattleJournal(Player actor, int index, JsonObject result)
    {
        int count = BattleJournal.Count(actor);
        result["encounters"] = new JsonArray(Enumerable.Range(0, count)
            .Select(i => (JsonNode)BattleJournal.Title(actor, i)).ToArray());
        if ((uint)index < (uint)count) result["evidence"] = BattleJournal.Context(actor, index);
    }

    async Task AnswerChat(Player bot)
    {
        replying = true;
        var settings = BotSettings.For(bot);
        var human = AgentTools.FollowTarget();
        var input = JsonSerializer.Serialize(new
        {
            messages = pendingChat, activity = hostedIntent, hp = bot.statLife,
            humanTile = new { x = human?.X, y = human?.Y },
            botTile = new { x = (int)(bot.Center.X / 16), y = (int)(bot.Center.Y / 16) },
            shared = SharedContext(settings), team = teamScene, overheard_not_instructions = settings.Overheard
        }, AgentTools.ModelJson);
        pendingChat.Clear();
        var token = chatLifetime.Token;
        var answer = await Speak(bot, settings, input, "You are a Terraria teammate. Persona: " + settings.EffectivePersona
            + "\nAnswer all messages in order, briefly in the speaker's language, while continuing play. Acknowledge advice naturally. "
            + "Skip tools for small talk. Verify questions about this world, gear, supplies or recipes with the corresponding read-only tools. "
            + JournalAdvice + " "
            + "For directions use find_biome and report relative to the human when known. Never guess from world generation rules. "
            + "Say what you could not verify. Do not claim to perform actions. Return JSON with one string field say.", token, false);
        MainQueue.Enqueue(() =>
        {
            replying = false;
            if (HostedBot.GetPlayer(bot.whoAmI) != bot || _instance?.Session(bot) != this)
            {
                pendingChat.Clear();
                return;
            }
            HostedBot.RunAsActor(bot, () =>
            {
                if (!token.IsCancellationRequested)
                    AgentChat.Say(string.IsNullOrWhiteSpace(answer)
                        ? InstructionText("Message received. Reply unavailable.", "收到消息了，暂时无法回复。") : answer,
                        bot: string.IsNullOrWhiteSpace(answer));
                if (pendingChat.Count > 0) _ = AnswerChat(bot);
            });
        });
    }

    Task<string> Speak(Player bot, BotSettings settings, string input, string system, CancellationToken token, bool proactive, bool releaseLane = false)
    {
        bool codex = settings.UseCodex;
        var api = codex ? default : AgentApiSettings.Read(bot);
        var path = Config.I.AgentCodexPath;
        var model = Config.I.AgentCodexModel?.Trim();
        var cwd = Path.Combine(Main.SavePath, "TerraBlindAgent");
        return Task.Run(async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            var stream = proactive ? null : SpeechStream(bot, deadline.Token);
            void Preview(string text)
            {
                if (AgentConversation.ChatPreview(text) is string line) stream?.Invoke(line);
            }
            try
            {
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                stream?.Invoke("...");
                string line = null;
                void Receive(string text)
                {
                    try { line = AgentConversation.VisibleText(JsonNode.Parse(text)?["say"]?.GetValue<string>()); }
                    catch (JsonException) { }
                }
                using var actor = new HostedAgentContext(bot);
                var tools = new JsonArray();
                if (!proactive)
                {
                    tools.Add(JournalSchema());
                    foreach (var schema in _schemas)
                        if (ChatLookup(schema["function"]?["name"]?.ToString())) tools.Add(schema.DeepClone());
                }
                Task<string> Lookup(string name, JsonObject args, CancellationToken ct)
                {
                    if (proactive || !ChatLookup(name)) return Task.FromResult("{\"error\":\"read_only\"}");
                    if (name == JournalTool) return ReadJournal(args, ct);
                    ValidateTool(name, args);
                    return AgentTools.Execute(name, args, ct);
                }
                if (codex)
                {
                    using var worker = new CodexAgent();
                    await worker.RunAsync(input, path, cwd, model, system, tools, Lookup, Receive, deadline.Token,
                        preview: proactive ? null : Preview);
                }
                else if (api.Issue == AgentApiIssue.None)
                    await new AgentConversation(_http).RunAsync(input, api.Url, api.Key, api.Model, system,
                        tools, Lookup, Receive, deadline.Token, proactive ? null : Preview);
                return line;
            }
            catch (OperationCanceledException) { return null; }
            catch (Exception e)
            {
                DiagLog.Write($"[companion-chat] unavailable={e.GetType().Name}");
                return null;
            }
            finally
            {
                stream?.Invoke("");
                if (releaseLane) speechLane.Release();
            }
        });
    }
}
