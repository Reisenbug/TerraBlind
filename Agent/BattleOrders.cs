using System;
using System.Diagnostics;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;

namespace TerraBlind;

public partial class NativeAgent
{
    static partial void TryBattleOrder(Player player, string text, ref bool routed)
    {
        if (!Config.I.AgentEnabled || Manual.On || player != null && HostedBot.IsPiloted(player)
            || Dodge.LiveOrders(player, out var boss) is not { } orders) return;
        var bot = player ?? Main.LocalPlayer;
        var human = player == null ? AgentTools.BoundLeader : Main.LocalPlayer;
        if (human is not { active: true, dead: false } || human == bot || bot.dead) return;
        var backend = DecisionBackend.ForBoss(player);
        if (string.IsNullOrWhiteSpace(backend.Key)) return;

        var self = _instance;
        var settings = BotSettings.For(player);
        var turn = settings.Recent.FindLast(t => t.Sent && !t.ObservedOnly && !t.BattleOnly &&
            (t.Text == text || t.Group && text.StartsWith(t.Text + "\n[Group chat.", StringComparison.Ordinal)));
        var origin = bot.Center / 16f;
        var tick = Main.GameUpdateCount;
        var serial = orders.Next();
        var input = new JsonObject
        {
            ["state"] = new JsonObject { ["message"] = text, ["you"] = bot.name, ["teammate"] = human.name },
            ["questions"] = new JsonObject { ["order"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = "Identify a teammate's positioning call to you during this boss fight. Keep fighting. Choose other for questions, observations, chat, new tasks, stopping, teleporting, items or permanent preferences.",
                ["criteria"] = new JsonObject
                {
                    ["lower"] = "Come down a little now, distance unspecified. The speaker may explain why.",
                    ["higher"] = "Go up a little now, distance unspecified.",
                    ["shift"] = "Other one-time repositioning, including an explicit distance or destination.",
                    ["near"] = "Keep close to the speaker throughout the fight. This is the default for staying together unless the speaker specifies a condition or a distance.",
                    ["lure"] = "The speaker explicitly asks to bring the boss over or makes proximity conditional on being targeted by the boss.",
                    ["tactic"] = "Other tactics: take aggro, kite, maintain specified spacing or follow another conditional positioning rule.",
                    ["clear"] = "Cancel prior positioning instructions and keep fighting freely.",
                    ["other"] = "Anything else, including requests to stop fighting."
                }
            }}
        };
        routed = true;
        _ = Classify();

        async Task Classify()
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(2.5));
            var clock = Stopwatch.StartNew();
            string mode = null;
            try
            {
                var result = await ScriptDecision.Judge(self._http, backend, input, timeout.Token).ConfigureAwait(false);
                mode = result["answers"]?["order"]?["choice"]?.ToString();
            }
            catch (Exception ex)
            {
                DiagLog.Write($"[battle_call] decision failed: {ex.GetType().Name}");
            }
            Main.QueueMainThreadAction(() =>
            {
                if (_instance != self || Main.gameMenu || !bot.active || !human.active ||
                    (player == null ? bot != Main.LocalPlayer || human != AgentTools.BoundLeader :
                        HostedBot.GetPlayer(player.whoAmI) != player || human != Main.LocalPlayer)) return;
                if (mode is not ("lower" or "higher" or "shift" or "tactic" or "near" or "lure" or "clear"))
                {
                    if (mode != "other")
                        Report(InstructionText("Positioning Decision unavailable. Using regular chat.", "走位判断暂不可用，转交普通对话。"));
                    SubmitRoutine(self, player, text, false);
                    return;
                }
                settings.MarkBattleOnly(turn);
                if (bot.dead || Dodge.LiveOrders(player, out _) != orders ||
                    !orders.Apply(serial, mode, text, origin, tick)) return;
                string status = mode switch
                {
                    "lower" => InstructionText("Moving lower when safe.", "安全时降低高度。"),
                    "higher" => InstructionText("Moving higher when safe.", "安全时升高。"),
                    "lure" => InstructionText("Closing in when the boss targets me.", "Boss 盯上我时往你附近带。"),
                    "near" => InstructionText("Staying nearby when safe.", "安全时靠近你。"),
                    "clear" => InstructionText("Positioning request cleared.", "已取消走位要求。"),
                    "tactic" => InstructionText("Positioning updated for this fight.", "已更新本场战斗的走位要求。"),
                    _ => InstructionText("Repositioning when safe.", "安全时调整位置。")
                };
                DiagLog.Write($"[battle_call] tick={Main.GameUpdateCount} bot={bot.whoAmI} mode={mode} originY={origin.Y:F1} y={bot.Center.Y/16:F1} target={boss.target}");
                Report(status);
            });

            void Report(string message)
            {
                var receipt = DecisionReceipt(message, clock.ElapsedMilliseconds);
                if (player != null) AgentPanel.Record(player.whoAmI, false, receipt);
                else AgentNetwork.RelayAgentReply(receipt);
            }
        }
    }
}
