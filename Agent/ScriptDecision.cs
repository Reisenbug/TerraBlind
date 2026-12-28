using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TerraBlind;

internal readonly struct DecisionBackend
{
    static HttpRequestMessage OpenAiRequest(HttpMethod method) => new(method, "https://api.openai.com/v1/decisions")
    {
        Version = System.Net.HttpVersion.Version20,
        VersionPolicy = HttpVersionPolicy.RequestVersionOrLower
    };
    static readonly Lazy<DecisionBackend?> configured = new(() => LoadOpenAi(false));
    static readonly Lazy<DecisionBackend?> openAi = new(() => LoadOpenAi(true));
    internal static string OpenAiKey => openAi.Value?.Key;
    internal bool UsesOpenAi { get; }
    internal string Key { get; }
    internal string Provider => UsesOpenAi ? "openai" : "typesafe";
    internal DecisionBackend(string key, bool openAi = false)
    { Key = key; UsesOpenAi = openAi; }

    internal static DecisionBackend Select() => For(NativeAgent.TaskActor);
    internal static DecisionBackend ForBoss(Terraria.Player player) => Config.I.BossDecisionEnabled ? For(player) : default;

    static int openAiRequests, typeSafeRequests;
    internal static (int OpenAi, int TypeSafe) Usage => (Volatile.Read(ref openAiRequests), Volatile.Read(ref typeSafeRequests));
    internal static void ResetUsage() => (openAiRequests, typeSafeRequests) = (0, 0);

    internal Task<HttpResponseMessage> SendAsync(HttpClient client, HttpRequestMessage request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (UsesOpenAi) Interlocked.Increment(ref openAiRequests);
        else Interlocked.Increment(ref typeSafeRequests);
        return client.SendAsync(request, token);
    }

    internal static DecisionBackend For(Terraria.Player player)
    {
        if (!Config.I.AgentDecisionEnabled) return default;
        int choice = BotSettings.For(player).Decision;
        if (choice == 1) return default;
        if (choice == 2) return new DecisionBackend(JevCombat.Key());
        string key = Config.I.OpenAiDecisionKey?.Trim();
        if (!string.IsNullOrEmpty(key)) return new DecisionBackend(key, openAi: true);
        if (choice == 3) return openAi.Value.GetValueOrDefault();
        return configured.Value ?? new DecisionBackend(JevCombat.Key());
    }

    internal static async Task WarmConnection(HttpClient client, CancellationToken token)
    {
        if (!Config.I.AgentDecisionEnabled || string.IsNullOrWhiteSpace(Config.I.OpenAiDecisionKey)
            && string.IsNullOrWhiteSpace(configured.Value?.Key)) return;
        var timer = Stopwatch.StartNew();
        try
        {
            using var request = OpenAiRequest(HttpMethod.Options);
            using var response = await client.SendAsync(request, token);
            DiagLog.Write($"[decision-connect] status={(int)response.StatusCode} http={response.Version} elapsed_ms={timer.ElapsedMilliseconds}");
        }
        catch (Exception e) when (e is HttpRequestException or OperationCanceledException or ObjectDisposedException)
        {
            if (!token.IsCancellationRequested) DiagLog.Write($"[decision-connect] {e.GetType().Name}");
        }
    }

    static DecisionBackend? LoadOpenAi(bool explicitOpenAi)
    {
        string provider = explicitOpenAi ? "openai" : Environment.GetEnvironmentVariable("TERRABLIND_DECISION_PROVIDER")?.Trim();
        if (string.Equals(provider, "typesafe", StringComparison.OrdinalIgnoreCase)) return null;
        string key = Environment.GetEnvironmentVariable("TERRABLIND_OPENAI_DECISIONS_KEY")?.Trim();
        if (string.IsNullOrEmpty(key))
        {
            string path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".terrablind_openai_decisions_key");
            try { if (File.Exists(path)) key = File.ReadAllText(path).Trim(); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            { DiagLog.Write("[decision] could not read the local OpenAI Decisions key file"); }
        }
        if (!string.IsNullOrEmpty(key)) return new DecisionBackend(key, openAi: true);
        return string.Equals(provider, "openai", StringComparison.OrdinalIgnoreCase)
            ? new DecisionBackend(Environment.GetEnvironmentVariable("OPENAI_API_KEY")?.Trim(), openAi: true) : null;
    }

    internal HttpRequestMessage Request(string body, JsonObject payload = null)
    {
        if (UsesOpenAi)
        {
            var original = payload ?? JsonNode.Parse(body).AsObject();
            var questions = new JsonArray();
            foreach (var (name, source) in original["questions"].AsObject())
            {
                string type = source["type"].GetValue<string>();
                var question = new JsonObject { ["name"] = name, ["type"] = type == "noul" ? "predicate" : type,
                    ["instructions"] = source["instructions"].DeepClone() };
                if (type == "choice")
                {
                    var choices = new JsonArray();
                    foreach (var (value, description) in source["criteria"].AsObject())
                        choices.Add(new JsonObject { ["value"] = value, ["description"] = description?.ToString() ?? "" });
                    question["choices"] = choices;
                }
                questions.Add(question);
            }
            var state = original["state"];
            JsonNode input = state is JsonValue ? state.DeepClone()
                : new JsonArray(new JsonObject { ["role"] = "user", ["content"] = new JsonArray(
                    new JsonObject { ["type"] = "input_json", ["data"] = state.DeepClone() }) });
            body = new JsonObject { ["model"] = "gpt-6-luna", ["input"] = input, ["questions"] = questions }.ToJsonString();
        }
        var request = UsesOpenAi ? OpenAiRequest(HttpMethod.Post)
            : new HttpRequestMessage(HttpMethod.Post, "https://api.typesafe.ai/v1/systemone");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Key);
        request.Content = new StringContent(body, Encoding.UTF8, "application/json");
        return request;
    }

    internal string NormalizeResponse(string text, string skipRefusalFor = null, string optionalQuestion = null)
    {
        if (!UsesOpenAi) return text;
        var response = JsonNode.Parse(text).AsObject();
        if (response["answers"] is not JsonArray source || response["status"]?.ToString() is "incomplete" or "in_progress")
            throw new ArgumentException("OpenAI Decisions did not return complete answers.");
        var answers = new JsonObject();
        foreach (var value in source)
        {
            if (value is not JsonObject answer || answer["name"]?.GetValue<string>() is not { Length: > 0 } name
                || answers.ContainsKey(name))
                throw new ArgumentException("OpenAI Decisions returned an invalid answer name.");
            string type = answer["type"]?.ToString();
            if (type == "refusal" && name == optionalQuestion) continue;
            if (type == "refusal" && name == skipRefusalFor) return null;
            answers[name] = type switch
            {
                "predicate" when answer["probability"] is JsonValue p && p.TryGetValue<double>(out double probability)
                    && double.IsFinite(probability) && probability is >= 0 and <= 1
                    => new JsonObject { ["type"] = "noul", ["noul"] = probability },
                "choice" when answer["choice"] is JsonValue c && c.TryGetValue<string>(out _)
                    => new JsonObject { ["type"] = "choice", ["choice"] = c.DeepClone(),
                        ["confidence"] = answer["confidence"]?.DeepClone(), ["probabilities"] = answer["probabilities"]?.DeepClone() },
                "refusal" => throw new ArgumentException("OpenAI Decisions refused to answer " + name),
                _ => throw new ArgumentException("OpenAI Decisions returned an invalid answer for " + name)
            };
        }
        return new JsonObject { ["model"] = response["model"]?.DeepClone(), ["answers"] = answers }.ToJsonString();
    }
}

public static class ScriptDecision
{
    internal const int InputLimit = 24000;
    internal static int PayloadSize(JsonObject args) =>
        args.ToJsonString().Length + "\"model\":\"jev-latest\",".Length;
    public static Task<JsonObject> Judge(HttpClient http, string key, JsonObject args, CancellationToken token) =>
        Judge(http, new DecisionBackend(key), args, token);

    internal static async Task<JsonObject> Judge(HttpClient http, DecisionBackend backend, JsonObject args, CancellationToken token)
    {
        if (!Config.I.AgentDecisionEnabled) return new JsonObject { ["error"] = "decision_disabled" };
        if (string.IsNullOrWhiteSpace(backend.Key)) return new JsonObject { ["error"] = "jev_key_missing", ["provider"] = backend.Provider };
        var questions = args["questions"]?.DeepClone() as JsonObject;
        if (questions == null || questions.Count is < 1 or > 8)
            throw new ArgumentException("questions需要1..8个命名判断。");
        foreach (var question in questions)
        {
            if (question.Value is not JsonObject value || string.IsNullOrWhiteSpace(value["instructions"]?.ToString()))
                throw new ArgumentException("每个判断需要instructions。");
            string type = value["type"]?.ToString();
            if (type is not ("choice" or "noul")) throw new ArgumentException("仅支持choice/noul判断。");
            if (type == "choice" && (value["criteria"] is not JsonObject criteria || criteria.Count is < 2 or > 64))
                throw new ArgumentException("choice需要2..64个命名候选criteria。");
        }
        if (args["state"] is not JsonObject) throw new ArgumentException("state需要包含本次判断事实的对象。");
        var payload = new JsonObject { ["model"] = "jev-latest", ["state"] = args["state"].DeepClone(), ["questions"] = questions };
        string serialized = payload.ToJsonString();
        if (serialized.Length > InputLimit) throw new ArgumentException($"Jev判断输入超过{InputLimit}字符，请缩小场景。");
        DiagLog.Write("[script_decision_request] " + serialized);
        var clock = Stopwatch.StartNew();
        using var request = backend.Request(serialized, payload);
        try
        {
            using var response = await backend.SendAsync(http, request, token);
            if (!response.IsSuccessStatusCode)
                return new JsonObject { ["error"] = "jev_http_error", ["provider"] = backend.Provider,
                    ["status"] = (int)response.StatusCode, ["elapsed_ms"] = clock.ElapsedMilliseconds };
            var body = JsonNode.Parse(backend.NormalizeResponse(await response.Content.ReadAsStringAsync(token)));
            if (body?["answers"] is not JsonObject answers) throw new ArgumentException("Jev未返回answers。");
            foreach (var question in questions)
            {
                var answer = answers[question.Key] as JsonObject;
                string type = question.Value["type"].ToString();
                if (answer == null || answer["type"]?.ToString() != type) throw new ArgumentException("Jev缺少对应类型的回答。");
                if (type == "choice" && (answer["choice"] == null || !question.Value["criteria"].AsObject().ContainsKey(answer["choice"].ToString())))
                    throw new ArgumentException("Jev返回了候选集外的答案。");
                if (type == "noul" && (answer["noul"] is not JsonValue number || !number.TryGetValue<double>(out double probability)
                    || !double.IsFinite(probability) || probability < 0 || probability > 1))
                    throw new ArgumentException("Jev返回了无效概率。");
            }
            var result = new JsonObject { ["answers"] = answers.DeepClone(), ["elapsed_ms"] = clock.ElapsedMilliseconds,
                ["model"] = body["model"]?.DeepClone(), ["provider"] = backend.Provider };
            DiagLog.Write("[script_decision_result] " + result.ToJsonString());
            return result;
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return new JsonObject { ["error"] = "jev_timeout", ["provider"] = backend.Provider, ["elapsed_ms"] = clock.ElapsedMilliseconds }; }
    }
}

public sealed class ScriptDecisionChannels
{
    internal sealed record Display(string Channel, long Request, string Choice, string Description, string Basis,
        string BasisZh, long At, string DescriptionZh = null, string Outcome = null);

    sealed class Channel
    {
        public string Context;
        public JsonObject Questions;
        public long Started, AnswerStarted, CompletedAt, AnswerCompletedAt, Sequence;
        public int MaxAgeMs;
        public CancellationTokenSource Lifetime = new();
        public Task<JsonObject> Pending;
        public JsonObject Input, Answer;
    }

    readonly object gate = new();
    readonly Dictionary<string, Channel> channels = new();
    readonly Dictionary<string, Display> reports = new();
    long sequence;
    long completionVersion;
    Display latest;
    public long CompletionVersion => Interlocked.Read(ref completionVersion);
    internal bool ChoiceRevised(string name, string question)
    {
        lock (gate)
        {
            if (!channels.TryGetValue(name, out var current) || current.Pending is not { IsCompletedSuccessfully: true } pending
                || Stopwatch.GetElapsedTime(current.Started).TotalMilliseconds > current.MaxAgeMs) return false;
            var prior = current.Answer?["result"]?["answers"]?[question]?["choice"]?.ToString();
            var answer = pending.Result;
            var next = answer?["answers"]?[question]?["choice"]?.ToString();
            return prior != null && next != null && prior != next && answer["error"] == null
                && current.Questions[question]?["criteria"]?[next] != null;
        }
    }
    internal Display Latest { get { lock (gate) return latest; } }

    internal void RecordExecution(string channel, long request, string outcome)
    {
        lock (gate)
            if (reports.TryGetValue(channel, out var report) && report.Request == request)
                reports[channel] = latest = report with { Outcome = outcome, At = Stopwatch.GetTimestamp() };
    }

    static Display Describe(string channel, long request, JsonObject state, JsonObject questions, JsonObject answer)
    {
        if (answer["answers"] is not JsonObject answers) return null;
        string question = answers.ContainsKey("response") ? "response" : answers.ContainsKey("movement") ? "movement" : "";
        if (question.Length == 0)
            foreach (var entry in answers)
                if (entry.Value?["choice"] != null) { question = entry.Key; break; }
        if (question.Length == 0 || answers[question]?["choice"]?.ToString() is not { } choice) return null;
        var criterion = (questions[question] as JsonObject)?["criteria"] is JsonObject criteria ? criteria[choice] : null;
        string description = criterion is JsonValue ? criterion.ToString() : choice;
        string descriptionZh = null;
        string basis = "The decision model returned a choice only.";
        string basisZh = "模型只返回了选项。";
        if (channel == "loot_equipment" && state["dropped"] is JsonObject drop)
        {
            string item = drop["name"]?.ToString();
            description = choice switch { "skip" => "Skip " + item, "equip" => "Pick up and equip " + item,
                "use" => "Pick up and use " + item, _ => "Pick up " + item };
            descriptionZh = item + (choice switch { "skip" => " · 略过", "equip" => " · 拾取后装备",
                "use" => " · 拾取后使用", _ => " · 拾取" });
            string distance = FormatNumber(state["approach_tiles"]);
            string detour = FormatNumber(state["detour_tiles"]);
            basis = $"Item benefit vs. travel · {distance} tiles away · {detour} extra";
            basisZh = $"物品收益与绕路成本 · 距离 {distance} 格 · 多走 {detour} 格";
        }
        else if (channel == "task_progress")
        {
            string step = state["current_step"]?.ToString();
            descriptionZh = choice == "review" ? "请求复核当前计划" : "继续当前计划";
            basis = $"Task progress and equipment · {step}";
            basisZh = $"依据任务进度和装备 · {step}";
        }
        else if (channel == "survival" && state["player"] is JsonObject player)
        {
            descriptionZh = choice == "recall" ? "使用回忆道具脱险" : "继续移动和防御";
            basis = $"Recent damage · {player["hp"]}/{player["max_hp"]} HP";
            basisZh = $"近期受伤 · 生命 {player["hp"]}/{player["max_hp"]}";
        }
        else if (channel == "loadout" && Find(state["weapons"], "slot", choice.StartsWith("slot_", StringComparison.Ordinal) ? choice[5..] : "") is { } weapon)
        {
            description = weapon["name"]?.ToString() ?? choice;
            string dps = FormatNumber(weapon["estimated_damage_per_second"]);
            basis = $"Reachable target · estimated {dps} DPS after defense";
            basisZh = $"可命中目标 · 扣除防御后预计 {dps} DPS";
        }
        else if (channel == "follow_motion")
        {
            description = choice == "follow" ? "Keep following" : "Try a learned move";
            descriptionZh = choice == "follow" ? "继续跟随" : "尝试学过的移动动作";
            basis = "Terrain, teammate distance and measured movement";
            basisZh = "依据地形、队友距离和实测移动效果";
        }
        else if (channel == "learned_follow")
        {
            description = choice == "skill" ? "Use rail boost, then follow" : choice == "ride" ? "Ride the minecart" : "Keep following";
            descriptionZh = choice == "skill" ? "用铁轨加速，再继续跟随" : choice == "ride" ? "坐矿车跟上队友" : "继续跟随";
            basis = "Track ahead, teammate distance and measured boost speed";
            basisZh = "依据前方轨道、队友距离与实测加速速度";
        }
        else if (channel == "combat")
        {
            if (Find(state["covers"], "id", choice) is { } cover)
            {
                description = $"Build cover · {cover["item_name"]} × {cover["cost"]}";
                descriptionZh = $"建造掩护 · {cover["item_name"]} × {cover["cost"]}";
                (basis, basisZh) = cover["kind"]?.ToString() switch
                {
                    "shelter" => ("Enclose the player to recover", "围住玩家以便恢复"),
                    "trap" => ("Enclose the selected enemy", "围住选中的敌怪"),
                    _ => ("Build a barrier at the selected cells", "在选中的格子放置挡墙")
                };
            }
            else if (Find(state["plans"], "id", choice) is { } plan)
            {
                string movement = plan["movement"]?.ToString();
                description = movement?.Replace('_', ' ') ?? choice;
                if (Find(state["movements"], "id", movement) is { } motion)
                {
                    string damage = FormatNumber(motion["estimated_player_damage"]);
                    string progress = FormatNumber(motion["route_progress_tiles"]);
                    basis = $"Forecast · {damage} damage · {progress} tiles of progress";
                    basisZh = $"动作推演 · 预计掉血 {damage} · 推进 {progress} 格";
                }
            }
        }
        else if (channel is "feedback_combat" or "travel_intent" or "maneuver" or "tactics")
        {
            var combat = state["combat"] as JsonObject ?? state;
            var opponent = (combat["targets"] as JsonArray)?.FirstOrDefault() as JsonObject;
            string projectileCount = (combat["projectiles"] as JsonArray)?.Count.ToString();
            basis = $"Nearby threat: {opponent?["name"]?.ToString() ?? "—"} · {projectileCount ?? "—"} projectiles";
            basisZh = $"附近威胁：{opponent?["name"]?.ToString() ?? "—"} · {projectileCount ?? "—"} 枚弹幕";
        }
        else if (channel == "opportunity" && state["assessment"] is JsonObject assessment)
        {
            string distance = FormatNumber(assessment["approach_direct_distance"]);
            basis = $"Opportunity cost · {distance} tiles to reach it";
            basisZh = $"顺路收益与成本 · 距离 {distance} 格";
            if (answers["lethal_now"] is JsonObject risk && risk["noul"] is JsonValue judge
                && judge.TryGetValue<double>(out var probability))
            {
                basis += $" · lethal-risk judgment {probability}";
                basisZh += $" · 致命风险判断 {probability}";
            }
        }
        else if (channel == "local_intents" && Find(state["candidates"], "id", choice) is { } intent)
        {
            string descriptionFromIntent = intent["description"]?.ToString();
            if (!string.IsNullOrWhiteSpace(descriptionFromIntent)) description = descriptionFromIntent;
            if (intent["detour"] is JsonValue detour && detour.TryGetValue<bool>(out bool resumes) && resumes)
            {
                basis = "Take this opportunity, then resume the current action.";
                basisZh = "顺路处理这个机会，然后继续原动作。";
            }
        }
        return new Display(channel, request, choice, description, basis, basisZh, Stopwatch.GetTimestamp(), descriptionZh);

        static JsonObject Find(JsonNode items, string key, string value)
        {
            if (items is not JsonArray rows || string.IsNullOrEmpty(value)) return null;
            foreach (var row in rows)
                if (row is JsonObject item && item[key]?.ToString() == value) return item;
            return null;
        }

        static string FormatNumber(JsonNode value)
            => value is JsonValue number && number.TryGetValue<double>(out var n) ? n.ToString("0.#") : "—";
    }

    public JsonArray Snapshot()
    {
        lock (gate)
        {
            var rows = new JsonArray();
            foreach (var (name, channel) in channels)
            {
                var answers = new JsonObject();
                if (channel.Answer?["result"]?["answers"] is JsonObject source)
                    foreach (var (question, answer) in source)
                        answers[question] = new JsonObject { ["choice"] = answer?["choice"]?.DeepClone(),
                            ["noul"] = answer?["noul"]?.DeepClone() };
                rows.Add(new JsonObject { ["channel"] = name,
                    ["request_id"] = channel.Answer?["request_id"]?.DeepClone(),
                    ["status"] = channel.Answer == null ? "pending" : channel.Answer["result"]?["error"] == null ? "ready" : "failed",
                    ["in_flight"] = channel.Pending != null,
                    ["answers"] = answers,
                    ["error"] = channel.Answer?["result"]?["error"]?.DeepClone(),
                    ["elapsed_ms"] = channel.Answer?["result"]?["elapsed_ms"]?.DeepClone() });
            }
            return rows;
        }
    }

    public JsonObject Poll(JsonObject args, Func<JsonObject, CancellationToken, Task<JsonObject>> judge)
    {
        if (!Config.I.AgentDecisionEnabled)
            return new JsonObject { ["status"] = "failed", ["result"] = new JsonObject { ["error"] = "decision_disabled" }, ["in_flight"] = false };
        string name = args["channel"]?.GetValue<string>();
        string context = args["context"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(name) || name.Length > 80 || string.IsNullOrWhiteSpace(context) || context.Length > 512)
            throw new ArgumentException("后台判断需要channel(1..80字符)和context(1..512字符)。");
        if (args["state"] is not JsonObject || args["questions"] is not JsonObject questions)
            throw new ArgumentException("后台判断需要state和questions。");
        int interval = args["interval_ms"]?.GetValue<int>() ?? 500;
        int maxAge = args["max_age_ms"]?.GetValue<int>() ?? 2000;
        if (interval is < 100 or > 30000 || maxAge is < 100 or > 30000)
            throw new ArgumentException("interval_ms和max_age_ms需要100..30000。");
        lock (gate)
        {
            if (channels.TryGetValue(name, out var current) &&
                (current.Context != context || name != "combat" && !JsonNode.DeepEquals(current.Questions, questions)))
            { Retire(current); channels.Remove(name); current = null; }
            if (current == null)
            {
                if (channels.Count >= 8) throw new InvalidOperationException("整项任务最多8个后台决策通道。");
                channels[name] = current = new Channel { Context = context, Questions = (JsonObject)questions.DeepClone() };
            }
            if (current.Pending?.IsCompleted == true)
            {
                JsonObject answer;
                try { answer = current.Pending.GetAwaiter().GetResult(); }
                catch (Exception error) { answer = new JsonObject { ["error"] = "jev_request_failed", ["detail"] = error.GetBaseException().Message }; }
                double requestAge = Stopwatch.GetElapsedTime(current.Started).TotalMilliseconds;
                current.Answer = new JsonObject { ["request_id"] = current.Sequence,
                    ["request_age_ms"] = requestAge,
                    ["input_state"] = current.Input.DeepClone(), ["result"] = answer.DeepClone() };
                current.AnswerStarted = current.Started;
                current.AnswerCompletedAt = current.CompletedAt;
                if (requestAge <= maxAge && Describe(name, current.Sequence, current.Input, current.Questions, answer) is { } display)
                    reports[name] = latest = display;
                DiagLog.Write("[script_decision_channel] " + new JsonObject { ["channel"] = name, ["context"] = context,
                    ["request_id"] = current.Sequence, ["request_age_ms"] = current.Answer["request_age_ms"].DeepClone(),
                    ["ready_wait_ms"] = current.CompletedAt == 0 ? null : Stopwatch.GetElapsedTime(current.CompletedAt).TotalMilliseconds,
                    ["delivery"] = requestAge > maxAge ? "expired" : answer["error"] == null ? "ready" : "failed",
                    ["result"] = answer.DeepClone() }.ToJsonString());
                current.Pending = null;
            }
            JsonObject result = null;
            if (current.Answer != null)
            {
                double age = Stopwatch.GetElapsedTime(current.AnswerStarted).TotalMilliseconds;
                if (age <= maxAge)
                {
                    result = (JsonObject)current.Answer.DeepClone(); result["request_age_ms"] = age;
                    result["ready_wait_ms"] = current.AnswerCompletedAt == 0 ? null : Stopwatch.GetElapsedTime(current.AnswerCompletedAt).TotalMilliseconds;
                    result["status"] = result["result"]?["error"] == null ? "ready" : "failed";
                }
            }
            if (current.Pending == null && (current.Answer == null || Stopwatch.GetElapsedTime(current.Started).TotalMilliseconds >= interval))
            {
                var request = new JsonObject { ["state"] = args["state"].DeepClone(), ["questions"] = questions.DeepClone() };
                current.Input = (JsonObject)request["state"].DeepClone();
                current.Questions = (JsonObject)request["questions"].DeepClone();
                current.Started = Stopwatch.GetTimestamp(); current.Sequence = ++sequence;
                current.MaxAgeMs = maxAge;
                var lifetime = current.Lifetime.Token;
                current.CompletedAt = 0;
                current.Pending = Task.Run(async () =>
                {
                    try { return await judge(request, lifetime); }
                    finally { current.CompletedAt = Stopwatch.GetTimestamp(); }
                }, lifetime);
                _ = current.Pending.ContinueWith(completed =>
                {
                    lock (gate)
                        if (!lifetime.IsCancellationRequested && ReferenceEquals(current.Pending, completed))
                            Interlocked.Increment(ref completionVersion);
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
            result ??= new JsonObject { ["status"] = "pending" };
            result["channel"] = name; result["context"] = context;
            result["in_flight"] = current.Pending != null;
            return result;
        }
    }

    static void Retire(Channel channel)
    {
        channel.Lifetime.Cancel();
        if (channel.Pending == null) channel.Lifetime.Dispose();
        else _ = channel.Pending.ContinueWith(task =>
        { _ = task.Exception; channel.Lifetime.Dispose(); }, TaskScheduler.Default);
    }

    public void Reset()
    {
        lock (gate) { foreach (var channel in channels.Values) Retire(channel); channels.Clear(); reports.Clear(); latest = null; }
    }
}
