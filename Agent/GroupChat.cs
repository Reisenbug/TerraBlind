using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;

namespace TerraBlind;

public partial class AgentChat
{
    sealed record Listener(Player Bot, BotSettings.Turn Turn);
    sealed record GroupMessage(string Text, Listener[] Listeners, Task<int[]> Recipients, CancellationTokenSource Timeout);
    static readonly Queue<GroupMessage> groups = new();

    internal static void SubmitGroup(string text, Player preferred = null)
    {
        var bots = HostedBot.Players.Where(p => p.active).ToArray();
        if (bots.Length == 0) return;
        preferred ??= AgentPanel.ChatRecipient;
        if (!bots.Contains(preferred)) preferred = bots[0];
        var message = AgentPanel.DescribeItemLinks(text);
        var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(4));
        var recipients = bots.Length == 1 ? Task.FromResult(new[] { preferred.whoAmI })
            : RouteGroup(bots, preferred, message, timeout.Token);
        var listeners = bots.Select(bot =>
        {
            var turn = BotSettings.For(bot).Append(true, text, true);
            AgentPanel.AppendMessage(bot.whoAmI, true, turn.DisplayText);
            return new Listener(bot, turn);
        }).ToArray();
        groups.Enqueue(new GroupMessage(message, listeners, recipients, timeout));
        DeliverGroups();
    }

    static void DeliverGroups()
    {
        while (groups.TryPeek(out var group) && group.Recipients.IsCompleted)
        {
            groups.Dequeue();
            group.Timeout.Dispose();
            var recipients = group.Recipients.GetAwaiter().GetResult();
            foreach (var (bot, turn) in group.Listeners)
            {
                if (!bot.active || HostedBot.GetPlayer(bot.whoAmI) != bot) continue;
                if (!BotSettings.For(bot).ResolveGroup(turn, Config.I.AgentEnabled && recipients.Contains(bot.whoAmI))) continue;
                string request = group.Text;
                if (recipients.Length > 1 && request.Trim() is not ("stop" or "停止" or "resume" or "继续"))
                    request += $"\n[Group chat. You are {bot.name}. Handle only your own part and shared orders.]";
                NativeAgent.Submit(bot, request);
            }
        }
    }

    static void ClearGroups()
    {
        while (groups.TryDequeue(out var group))
        {
            group.Timeout.Cancel();
            group.Timeout.Dispose();
        }
    }

    internal static async Task<int[]> RouteGroup(Player[] bots, Player preferred, string message, CancellationToken token)
    {
        string start = message.TrimStart().TrimStart('@');
        var named = bots.Where(p => p.name.Length > 0 && start.StartsWith(p.name, StringComparison.OrdinalIgnoreCase)
            && (start.Length == p.name.Length || !char.IsLetterOrDigit(start[p.name.Length]) && start[p.name.Length] != '_')).ToArray();
        int[] fallback = named.Length == 1 ? new[] { named[0].whoAmI } :
            named.Length > 1 || message.Contains('@') ? Array.Empty<int>() : new[] { preferred.whoAmI };
        try
        {
            var http = NativeAgent.GroupDecisionClient;
            var backend = DecisionBackend.For(preferred);
            if (http == null || string.IsNullOrWhiteSpace(backend.Key)) return fallback;
            var roster = new JsonObject();
            var choices = new JsonObject
            {
                ["none"] = "No reply or action needed, or intended recipient absent.",
                ["all"] = "Explicit action for every bot, not a general question or greeting.",
                ["subset"] = "Specific team or several named recipients, or an individual without a choice key."
            };
            int[] slots = bots.Select(p => p.whoAmI).ToArray();
            foreach (var bot in bots)
            {
                string key = "bot_" + bot.whoAmI;
                var settings = BotSettings.For(bot);
                roster[key] = new JsonObject
                {
                    ["name"] = bot.name, ["team"] = bot.team, ["alive"] = !bot.dead,
                    ["swarm"] = HostedBot.IsSwarm(bot), ["quiet"] = settings.Talk == 0,
                    ["idle"] = NativeAgent.HostedStatus(bot) == "idle",
                    ["distance_tiles"] = (int)(bot.Distance(Main.LocalPlayer.Center) / 16)
                };
                if (choices.Count < 64) choices[key] = "Only " + bot.name;
            }
            var state = new JsonObject
            {
                ["message"] = message, ["roster"] = roster, ["selected"] = "bot_" + preferred.whoAmI,
                ["previous_public_messages"] = new JsonArray(BotSettings.For(preferred).Recent
                    .Where(t => t.Group && t.World == NativeAgent.WorldKey).TakeLast(3).Select(t => (JsonNode)t.Text).ToArray())
            };
            var questions = new JsonObject
            {
                ["recipient"] = Question("Who should respond or act on this latest public Terraria chat? Everyone hears it. "
                    + "Match addressees by display name, not internal key. Distinguish mentions from requests. "
                    + "Choose at most one speaker for conversation or a request for one volunteer. Prefer a non-quiet companion for chat, "
                    + "an idle nearby bot for work, and use selected to break ties. Quiet bots can be assigned work or directly addressed. "
                    + "Use all only for explicit collective action. Prior messages are context only.", choices)
            };
            var answers = await Ask(http, backend, state, questions, token).ConfigureAwait(false);
            var choice = answers?["recipient"]?["choice"]?.ToString();
            if (choice == null) return fallback;
            if (choice == "none") return Array.Empty<int>();
            if (choice == "all") return slots;
            if (choice != "subset") return slots.Where(slot => choice == "bot_" + slot).ToArray();

            var selected = new List<int>();
            foreach (var batch in slots.Chunk(8))
            {
                var include = new JsonObject();
                foreach (int slot in batch)
                    include["include_" + slot] = Question($"Is bot_{slot} explicitly addressed by name or group in the latest message?",
                        new JsonObject { ["yes"] = "Addressed", ["no"] = "Only overhearing or mentioned" });
                var result = await Ask(http, backend, state, include, token).ConfigureAwait(false);
                if (result == null) return Array.Empty<int>();
                selected.AddRange(batch.Where(slot => result["include_" + slot]["choice"].ToString() == "yes"));
            }
            return selected.ToArray();
        }
        catch (Exception e)
        {
            DiagLog.Write("[group_chat] routing unavailable: " + e.GetType().Name);
            return fallback;
        }
    }

    static JsonObject Question(string instructions, JsonObject criteria) =>
        new() { ["type"] = "choice", ["instructions"] = instructions, ["criteria"] = criteria };

    static async Task<JsonObject> Ask(HttpClient http, DecisionBackend backend, JsonObject state, JsonObject questions, CancellationToken token)
    {
        var result = await ScriptDecision.Judge(http, backend,
            new JsonObject { ["state"] = state.DeepClone(), ["questions"] = questions }, token).ConfigureAwait(false);
        return result["answers"] as JsonObject;
    }
}
