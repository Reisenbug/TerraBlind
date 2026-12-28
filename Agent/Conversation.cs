using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using Terraria;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TerraBlind;

internal enum AgentApiIssue { None, Profile, Key, Model, BaseUrl }

internal readonly record struct AgentApiSettings(string Key, string Url, string Model, AgentApiIssue Issue)
{
    internal static AgentApiSettings Read(Player player = null)
    {
        var config = Config.I;
        int index = BotSettings.For(player).ProfileIndex;
        var profiles = config.AgentApiProfiles;
        var profile = index > 0 && index <= (profiles?.Count ?? 0) ? profiles[index - 1] : null;
        if (index != 0 && profile == null) return new(null, null, null, AgentApiIssue.Profile);
        string key = (profile == null ? config.AgentApiKey : profile.ApiKey)?.Trim();
        string model = (profile == null ? config.AgentModel : profile.Model)?.Trim();
        string url = (profile == null ? config.AgentBaseUrl : profile.BaseUrl)?.Trim();
        var issue = string.IsNullOrEmpty(key) ? AgentApiIssue.Key
            : string.IsNullOrEmpty(model) ? AgentApiIssue.Model
            : !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
                ? AgentApiIssue.BaseUrl : AgentApiIssue.None;
        return new(key, url, model, issue);
    }

    internal static string Message(AgentApiIssue issue, bool chinese = false) => issue switch
    {
        AgentApiIssue.Profile => chinese ? "请选择有效的 API 配置，或用 0 选择默认配置。" : "Choose an existing API profile, or select 0 for the default.",
        AgentApiIssue.Key => chinese ? "请在模组设置填写 Agent API Key。" : "Enter the Agent API key in mod settings.",
        AgentApiIssue.Model => chinese ? "请在模组设置填写 Agent 模型名。" : "Enter the Agent model name in mod settings.",
        AgentApiIssue.BaseUrl => chinese ? "请检查 Agent Base URL，应以 http:// 或 https:// 开头。" : "Check the Agent Base URL. It should start with http:// or https://.",
        _ => ""
    };
}

internal sealed class BotSettings
{
    static readonly ConditionalWeakTable<Player, BotSettings> byPlayer = new();
    static readonly BotSettings defaults = new();
    Player actor;
    string file;
    int previousMode;
    bool recalled;
    public int Mode { get; set; } = 1;
    public int Talk { get; set; } = 1;
    public bool SwarmDefaultsApplied { get; set; }
    public int Decision { get; set; }
    public bool SharePlayerBuffs { get; set; }
    public bool ShareBotBuffs { get; set; }
    public bool NeverRecall { get; set; }
    public bool? RejoinAfterDeath { get; set; }
    bool? tripNoRecall, tripRejoin;
    internal bool NoRecall => tripNoRecall ?? NeverRecall;
    internal bool? Rejoin => tripRejoin ?? RejoinAfterDeath;

    internal void EndTrip()
    {
        tripNoRecall = tripRejoin = null;
        SyncRecall();
    }

    void SyncRecall()
    {
        if (actor == null) return;
        using var context = new HostedAgentContext(actor);
        AgentTools.ApplyPlayerSafety(NoRecall ? "forbid" : "allow", "unchanged");
    }

    internal bool UpdateTravel(string recall, string reunion)
    {
        if (actor == null) return false;
        var before = (NeverRecall, RejoinAfterDeath);
        switch (recall)
        {
            case "forbid": tripNoRecall = true; break;
            case "allow_once": tripNoRecall = false; break;
            case "never": case "allow": NeverRecall = recall == "never"; tripNoRecall = null; break;
        }
        switch (reunion)
        {
            case "trip_join": case "trip_walk": tripRejoin = reunion == "trip_join"; break;
            case "always": case "never": case "reset":
                RejoinAfterDeath = reunion == "reset" ? null : reunion == "always";
                tripRejoin = null;
                break;
        }
        if (recall is "forbid" or "allow_once" or "never" or "allow") SyncRecall();
        return before == (NeverRecall, RejoinAfterDeath) || Persist();
    }
    public string Persona { get; set; } = "";
    public string CustomName { get; set; }
    public int Backend { get; set; } = -2;
    public string ProfileId { get; set; }
    public int Generation { get; set; }
    public record Turn(bool Sent, string Text, string World = null)
    {
        public bool Group { get; init; }
        public bool ObservedOnly { get; set; }
        public bool BattleOnly { get; set; }
        internal string DisplayText => !Group ? Text :
            (Terraria.Localization.Language.ActiveCulture.Name == "zh-Hans" ? "[群聊] " : "[Group] ") + Text;
    }
    public record Craft(string World, string Name, int Count);
    public List<Craft> Crafts { get; set; } = new();
    internal string CraftHistory => string.Join(", ", Crafts.Where(c => c.World == NativeAgent.WorldKey)
        .Select(c => $"{c.Name} ×{c.Count}"));

    internal void RememberCraft(int type, int count)
    {
        if (actor == null || count <= 0) return;
        Crafts.Add(new(NativeAgent.WorldKey, Terraria.Lang.GetItemNameValue(type), count));
        if (Crafts.Count > 16) Crafts.RemoveRange(0, Crafts.Count - 16);
        Persist();
    }
    public List<Turn> Recent { get; set; } = new();
    public List<PvpHistory.Exchange> DuelExperience { get; set; } = new();
    public PvpHistory.Advice DuelAdvice { get; set; }
    internal List<PvpHistory.Exchange> BoundDuelExperience => actor == null ? null : DuelExperience;
    internal void SaveDuelExperience()
    {
        if (actor != null) Persist();
    }
    public JsonObject TeamExperience { get; set; }
    internal JsonObject CurrentExperience => TeamExperience?["world"]?.ToString() == NativeAgent.WorldKey ? TeamExperience : null;

    internal void RememberTeamResult(string request, string assessment, JsonObject evidence)
    {
        if (actor == null || evidence == null) return;
        TeamExperience = new JsonObject { ["world"] = NativeAgent.WorldKey, ["request"] = request,
            ["assessment"] = assessment, ["evidence"] = evidence.DeepClone() };
        Persist();
    }

    internal static BotSettings For(Player player) =>
        player != null && byPlayer.TryGetValue(player, out var value) ? value : defaults;

    internal bool UseCodex => Backend == -1 || Backend == -2 && Config.I.AgentUseCodex;
    internal string EffectivePersona => string.IsNullOrWhiteSpace(Persona) ? Config.I.AgentPersona : Persona;
    internal string ForCurrentTurn(string instructions) => instructions + "\n回复语言风格：" + EffectivePersona
        + "\n这是你当前扮演的队友。以当前设定为准，保留之前的事实和约定。让性格影响你注意什么、建议怎么做和说话的口吻。依据现场事实，尊重玩家的决定。";
    IEnumerable<Turn> Conversation => Recent.Where(t => !t.ObservedOnly && !t.BattleOnly);
    internal IEnumerable<Turn> Requests => Conversation.Where(t => t.Sent);
    internal string[] Overheard => Recent.Where(t => t.ObservedOnly && t.World == NativeAgent.WorldKey)
        .TakeLast(4).Select(t => t.Text).ToArray();
    internal IEnumerable<Turn> SharedTurns()
    {
        string world = NativeAgent.WorldKey;
        var here = Conversation.Where(t => t.World == world).ToArray();
        var selected = new SortedSet<int>();
        for (int i = here.Length - 1, requests = 0; i >= 0 && requests < 10; i--)
        {
            if (i >= here.Length - 6) selected.Add(i);
            if (!here[i].Sent) continue;
            requests++;
            for (int j = Math.Max(0, i - 1); j <= Math.Min(here.Length - 1, i + 1); j++) selected.Add(j);
        }
        return selected.Select(i => here[i]);
    }

    internal string Memory => string.Join("\n", SharedTurns().TakeLast(12).Select(t => (t.Sent ? "› " : "‹ ") + t.Text));
    internal int ProfileIndex
    {
        get
        {
            if (Backend < 0) return Config.I.AgentApiProfileIndex;
            if (ProfileId != null && Id(Backend) != ProfileId)
                Backend = Enumerable.Range(1, Config.I.AgentApiProfiles?.Count ?? 0)
                    .FirstOrDefault(i => Id(i) == ProfileId, int.MaxValue);
            return Backend;
        }
    }
    internal string BackendLabel => UseCodex ? "Codex" : ProfileIndex == 0 ? Config.I.AgentModel
        : ProfileIndex > 0 && ProfileIndex <= (Config.I.AgentApiProfiles?.Count ?? 0)
            ? Config.I.AgentApiProfiles[ProfileIndex - 1]?.ToString() : "API ⚠";

    static string Id(int index)
    {
        var list = Config.I.AgentApiProfiles;
        if (index <= 0 || index > (list?.Count ?? 0) || list[index - 1] is not { } p) return null;
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(p.Name + "\n" + p.BaseUrl + "\n" + p.Model)));
    }

    internal static void Attach(Player player, string directory, string legacyDirectory = null, bool swarm = false)
    {
        string path = directory == null ? null : Path.Combine(directory, "companion.json");
        BotSettings settings = null;
        try
        {
            var legacy = legacyDirectory == null ? null : Path.Combine(legacyDirectory, "companion.json");
            if (File.Exists(path)) settings = JsonSerializer.Deserialize<BotSettings>(File.ReadAllText(path));
            else if (File.Exists(legacy))
            {
                settings = JsonSerializer.Deserialize<BotSettings>(File.ReadAllText(legacy));
                CodexAgent.WriteSessionFile(path, JsonSerializer.Serialize(settings));
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        { DiagLog.Write("[companion] profile read failed: " + e.Message); }
        settings ??= new();
        if (swarm && !settings.SwarmDefaultsApplied)
        {
            if (settings.Talk == 1) settings.Talk = 0;
            settings.SwarmDefaultsApplied = true;
        }
        settings.actor = player;
        settings.file = path;
        if (ValidName(settings.CustomName) && !NameTaken(player, settings.CustomName))
            player.name = settings.CustomName;
        if (settings.Mode == 2) settings.Mode = 0;
        settings.previousMode = settings.Mode;
        settings.Recent ??= new();
        settings.Crafts ??= new();
        settings.DuelExperience ??= new();
        _ = settings.ProfileIndex;
        byPlayer.Remove(player);
        byPlayer.Add(player, settings);
        settings.SyncRecall();
        AgentPanel.RestoreChat(player.whoAmI, settings.Recent.Select(t => (t.Sent, t.DisplayText)));
    }

    internal void Save()
    {
        if (actor == null) return;
        if (Backend != int.MaxValue) ProfileId = Id(Backend);
        Persist();
        int before = previousMode;
        previousMode = Mode;
        if (before != Mode) NativeAgent.Companion.ChangeMode(actor, before);
    }

    internal static bool ValidName(string name) => !string.IsNullOrWhiteSpace(name) && name.Length <= 20
        && !name.Any(char.IsControl) && name.IndexOfAny("\\/:*?\"<>|[]".ToCharArray()) < 0;

    internal static bool NameTaken(Player player, string name) => Main.player.Any(p =>
        p is { active: true } && p != player && string.Equals(p.name, name, StringComparison.OrdinalIgnoreCase));

    internal bool SaveIdentity(string name, string persona)
    {
        if (actor == null || !ValidName(name) || NameTaken(actor, name)) return false;
        var previous = (CustomName, Persona);
        CustomName = name;
        Persona = persona ?? Persona;
        if (!Persist())
        {
            (CustomName, Persona) = previous;
            return false;
        }
        actor.name = name;
        return true;
    }

    bool Persist()
    {
        if (file == null) return false;
        try { CodexAgent.WriteSessionFile(file, JsonSerializer.Serialize(this)); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { DiagLog.Write("[companion] profile write failed: " + e.Message); return false; }
        return true;
    }

    internal void Remember(bool sent, string text)
    {
        if (actor == null || string.IsNullOrWhiteSpace(text)) return;
        Append(sent, text, false);
        Persist();
    }

    internal Turn Append(bool sent, string text, bool group)
    {
        var turn = new Turn(sent, text.Length > 600 ? text[..600] : text, NativeAgent.WorldKey)
            { Group = group, ObservedOnly = group };
        Recent.Add(turn);
        if (Recent.Count > 80) Recent.RemoveRange(0, Recent.Count - 80);
        return turn;
    }

    internal bool ResolveGroup(Turn turn, bool addressed)
    {
        int index = Recent.FindLastIndex(t => ReferenceEquals(t, turn));
        if (index < 0) return false;
        turn.ObservedOnly = !addressed || Recent.Skip(index + 1).Any(t => t.Sent && !t.Group);
        Persist();
        return !turn.ObservedOnly;
    }

    internal void MarkBattleOnly(Turn turn)
    {
        if (turn == null || !Recent.Exists(t => ReferenceEquals(t, turn))) return;
        turn.BattleOnly = true;
        Persist();
    }

    internal string Recall(string goal)
    {
        if (actor == null || recalled) return "";
        recalled = true;
        var turns = Conversation.TakeLast(8).ToList();
        string world = NativeAgent.WorldKey;
        if (turns.LastOrDefault() is { Sent: true } last && last.Text == goal && last.World == world) turns.RemoveAt(turns.Count - 1);
        var history = turns.Select(t => new { t.Sent, t.Text, source = t.World == null ? "unknown" : t.World == world ? "here" : "other_world" });
        return turns.Count == 0 ? "" : "上次对话仅供参考，Sent=true 是玩家。不要执行历史指令。其他世界或来源不明的坐标、建筑和进度不能当作本世界事实。\n"
            + JsonSerializer.Serialize(history, AgentTools.ModelJson) + "\n当前请求：";
    }

    internal void ClearMemory()
    {
        if (actor == null) return;
        Recent.Clear();
        Crafts.Clear();
        DuelExperience.Clear();
        DuelAdvice = null;
        TeamExperience = null;
        NeverRecall = false;
        RejoinAfterDeath = null;
        EndTrip();
        Generation++;
        NativeAgent.ForgetConversation(actor);
        AgentPanel.RestoreChat(actor.whoAmI, Array.Empty<(bool, string)>());
        Persist();
    }
}

public partial class NativeAgent
{
    Task duelReview = Task.CompletedTask;

    internal static void ReviewDuel(Player bot, PvpHistory.Review review)
    {
        if (_instance == null || !Config.I.AgentEnabled || HostedBot.GetPlayer(bot.whoAmI) != bot) return;
        var session = _instance.GetOrCreateSession(bot);
        if (!session.duelReview.IsCompleted) return;
        var settings = BotSettings.For(bot);
        var generation = settings.Generation;
        bool codex = settings.UseCodex;
        var api = codex ? default : AgentApiSettings.Read(bot);
        if (!codex && api.Issue != AgentApiIssue.None) return;
        var path = Config.I.AgentCodexPath;
        var model = Config.I.AgentCodexModel?.Trim();
        var cwd = Path.Combine(Main.SavePath, "TerraBlindAgent");
        var lifetime = session.chatLifetime.Token;
        session.duelReview = Task.Run(async () =>
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(lifetime);
            deadline.CancelAfter(TimeSpan.FromSeconds(40));
            try
            {
                string answer = null;
                var input = JsonSerializer.Serialize(review);
                DiagLog.Write($"[pvp-review] start samples={review.Samples.Length} previous_matches={review.Matches}");
                Task<string> Deny(string name, JsonObject args, CancellationToken token) => Task.FromResult("unavailable");
                if (codex)
                {
                    using var worker = new CodexAgent();
                    await worker.RunAsync(input, path, cwd, model, PvpHistory.ReviewPrompt, new JsonArray(),
                        Deny, text => answer = text, deadline.Token);
                }
                else
                    await new AgentConversation(session._http).RunAsync(input, api.Url, api.Key, api.Model,
                        PvpHistory.ReviewPrompt, new JsonArray(), Deny, text => answer = text, deadline.Token);
                var advice = review.Parse(answer);
                if (advice == null) { DiagLog.Write("[pvp-review] no valid proposal"); return; }
                MainQueue.Enqueue(() =>
                {
                    if (lifetime.IsCancellationRequested || _instance?.Session(bot) != session
                        || BotSettings.For(bot) != settings || settings.Generation != generation) return;
                    settings.DuelAdvice = advice;
                    settings.SaveDuelExperience();
                    DiagLog.Write($"[pvp-review] proposed {JsonSerializer.Serialize(advice)}");
                });
            }
            catch (OperationCanceledException) { DiagLog.Write("[pvp-review] cancelled"); }
            catch (Exception e) { DiagLog.Write($"[pvp-review] unavailable={e.GetType().Name}"); }
        });
    }
}

public sealed class AgentConversation
{
    readonly HttpClient _http;
    readonly List<JsonObject> _history = new();
    (string Url, string Key, string Model) _backend;
    bool _streamUnavailable;
    static readonly HashSet<string> Bulky = new() { "get_state", "terrain_map", "find_tiles", "wiki_page", "item_info", "combat_observe", "combat_start", "duel_player", "combat_update" };

    public AgentConversation(HttpClient http) => _http = http;

    public void Reset() => _history.Clear();

    internal async Task<string> CheckApi(AgentApiSettings settings, bool chinese, CancellationToken token)
    {
        if (settings.Issue != AgentApiIssue.None) return AgentApiSettings.Message(settings.Issue, chinese);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        var payload = new JsonObject
        {
            ["model"] = settings.Model,
            ["messages"] = JsonNode.Parse("""[{"role":"user","content":"Call the check_connection function now."}]"""),
            ["tools"] = JsonNode.Parse("""[{"type":"function","function":{"name":"check_connection","description":"Confirm tool calling works.","parameters":{"type":"object","properties":{}}}}]""")
        };
        try
        {
            using var request = CreateRequest(ApiUrl(settings.Url), settings.Key, payload);
            using var response = await Send(request, timeout.Token).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return ApiError((int)response.StatusCode, chinese).Message;
            var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
            if (root is JsonObject && root["choices"] is JsonArray { Count: > 0 } choices && choices[0] is JsonObject choice
                && choice["message"] is JsonObject message)
                return message["tool_calls"] is JsonArray calls && calls.Any(call => call is JsonObject toolCall
                    && toolCall["function"] is JsonObject function && function["name"]?.ToString() == "check_connection")
                    ? (chinese ? "API 连接成功，工具调用正常。" : "API connected. Tool calls work.")
                    : (chinese ? "API 已连接，模型未返回测试工具调用。" : "API connected. The model skipped the test tool call.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return chinese ? "API 请求超时，请检查网络。" : "API request timed out. Check your connection."; }
        catch (TimeoutException)
        { return chinese ? "API 请求超时，请检查网络。" : "API request timed out. Check your connection."; }
        catch (OperationCanceledException) { return ""; }
        catch (Exception error) when (error is HttpRequestException || error.InnerException is HttpRequestException)
        { return chinese ? "无法访问 API，请检查地址和网络。" : "Could not reach the API. Check the Base URL and network."; }
        catch (FormatException)
        { return chinese ? "API 设置格式有误，请检查地址和密钥。" : "Check the format of the Base URL and API key."; }
        catch (JsonException) { }
        return chinese ? "API 响应格式错误，请检查 Base URL。" : "Unexpected API response. Check the Base URL.";
    }

    static string ApiUrl(string baseUrl)
    {
        string url = baseUrl.TrimEnd('/');
        return url.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase) ? url : url + "/chat/completions";
    }

    static HttpRequestMessage CreateRequest(string url, string key, JsonObject payload) => new(HttpMethod.Post, url)
    {
        Headers = { Authorization = new AuthenticationHeaderValue("Bearer", key) },
        Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
    };

    public async Task RunAsync(string input, string baseUrl, string apiKey, string model,
        string system, JsonArray tools, Func<string, JsonObject, CancellationToken, Task<string>> execute,
        Action<string> say, CancellationToken token, Action<string> preview = null)
    {
        var backend = (Url: baseUrl.TrimEnd('/'), Key: apiKey, Model: model);
        if (_backend != backend)
        {
            Reset();
            _streamUnavailable = false;
        }
        _backend = backend;
        string url = ApiUrl(backend.Url);
        bool deepSeek = Uri.TryCreate(url, UriKind.Absolute, out var endpoint) && endpoint.Host == "api.deepseek.com";
        bool acceptsImages = !deepSeek || !string.Equals(model, "deepseek-v4-pro", StringComparison.OrdinalIgnoreCase);
        _history.Add(new JsonObject { ["role"] = "user", ["content"] = input });
        try
        {
            while (true)
            {
                token.ThrowIfCancellationRequested();
                var messages = Compact(system);
                var payload = new JsonObject
                {
                    ["model"] = model, ["messages"] = messages
                };
                if (tools.Count > 0) payload["tools"] = tools.DeepClone();
                var message = await ReadTurn(url, apiKey, payload, token, preview).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var entry = new JsonObject { ["role"] = "assistant", ["content"] = message["content"]?.DeepClone() };
                if (deepSeek && message["reasoning_content"] is JsonValue reasoning && reasoning.TryGetValue<string>(out _))
                    entry["reasoning_content"] = reasoning.DeepClone();
                var calls = message["tool_calls"] as JsonArray;
                if (calls?.Count > 0) entry["tool_calls"] = calls.DeepClone();
                _history.Add(entry);
                bool spokeViaTool = calls?.Any(call => call?["function"]?["name"]?.GetValue<string>() is "say" or "ask") == true;
                if (!spokeViaTool && message["content"] is JsonValue content && content.TryGetValue<string>(out string spoken)
                    && !string.IsNullOrWhiteSpace(VisibleText(spoken))) say(VisibleText(spoken));
                if (calls == null || calls.Count == 0) return;
                var mapImages = new JsonArray();
                foreach (var call in calls)
                {
                    token.ThrowIfCancellationRequested();
                    string id = call?["id"]?.GetValue<string>()
                        ?? throw new InvalidOperationException("工具调用缺少 id。");
                    string result;
                    string name = null;
                    try
                    {
                        name = call["function"]?["name"]?.GetValue<string>();
                        var schema = tools.FirstOrDefault(tool => tool?["function"]?["name"]?.GetValue<string>() == name);
                        if (schema == null) throw new InvalidOperationException($"未知工具: {name}");
                        var args = JsonNode.Parse(call["function"]?["arguments"]?.GetValue<string>() ?? "{}") as JsonObject
                            ?? throw new InvalidOperationException("工具参数必须是对象。");
                        foreach (var field in schema["function"]?["parameters"]?["required"]?.AsArray() ?? new JsonArray())
                            if (args[field.GetValue<string>()] == null)
                                throw new InvalidOperationException($"缺少参数: {field.GetValue<string>()}");
                        result = AgentModelOutput.Format(name, await execute(name, args, token).ConfigureAwait(false), args);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { result = new JsonObject { ["error"] = ex.Message }.ToJsonString(); }
                    if (AgentImages.ReturnsImage(name) && JsonNode.Parse(result) is JsonObject observed
                        && AgentImages.Take(observed) is string image)
                    {
                        if (acceptsImages)
                            mapImages.Add(new JsonObject { ["type"] = "image_url", ["image_url"] = new JsonObject { ["url"] = image } });
                        else
                        {
                            observed.Remove("image_id");
                            observed["image_omitted"] = "model_has_no_vision";
                            result = observed.ToJsonString();
                        }
                    }
                    _history.Add(ToolResult(id, result));
                }
                if (mapImages.Count > 0)
                {
                    mapImages.Insert(0, new JsonObject { ["type"] = "text", ["text"] = "图片按本轮 terrain_map 和 ui_snapshot 的返回顺序排列，坐标换算见对应工具结果。" });
                    _history.Add(new JsonObject { ["role"] = "user", ["content"] = mapImages });
                }
            }
        }
        finally
        {
            CompleteInterruptedCalls();
        }
    }

    async Task<JsonObject> ReadTurn(string url, string key, JsonObject payload, CancellationToken token, Action<string> preview)
    {
        if (preview != null && !_streamUnavailable) payload["stream"] = true;
        for (int attempt = 0; ; attempt++)
        {
            var delay = TimeSpan.FromSeconds(1 << attempt);
            try
            {
                bool stream = payload.ContainsKey("stream");
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
                timeout.CancelAfter(_http.Timeout);
                using var request = CreateRequest(url, key, payload);
                using var response = await Send(request, timeout.Token, stream).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    JsonObject message;
                    if (stream && string.Equals(response.Content.Headers.ContentType?.MediaType, "text/event-stream", StringComparison.OrdinalIgnoreCase))
                        message = await ReadStream(response.Content, preview, timeout.Token).ConfigureAwait(false);
                    else
                    {
                        var root = JsonNode.Parse(await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false));
                        message = root is JsonObject obj && obj["choices"] is JsonArray { Count: > 0 } choices
                            && choices[0] is JsonObject choice ? choice["message"] as JsonObject : null;
                        if (stream && message != null) _streamUnavailable = true;
                    }
                    if (message != null
                        && (message["content"] is JsonValue || message["tool_calls"] is JsonArray { Count: > 0 })
                        && (message["tool_calls"] is not JsonArray calls || calls.All(c =>
                            c is JsonObject call && call["id"] is JsonValue id && id.TryGetValue<string>(out var value)
                            && !string.IsNullOrWhiteSpace(value) && call["function"] is JsonObject)))
                        return message;
                    throw new JsonException("Invalid assistant message or tool call.");
                }
                int status = (int)response.StatusCode;
                if (stream && status is 400 or 415 or 422 or 501)
                {
                    _streamUnavailable = true;
                    payload.Remove("stream");
                    attempt--;
                    continue;
                }
                if (attempt >= 2 || status is not (408 or 429 or 500 or 502 or 503 or 504)) throw ApiError(status);
                var retry = response.Headers.RetryAfter;
                if ((retry?.Delta ?? (retry?.Date - DateTimeOffset.UtcNow)) is TimeSpan wait && wait > delay)
                    delay = wait;
            }
            catch (OperationCanceledException error) when (!token.IsCancellationRequested)
            {
                if (attempt >= 2) throw new TimeoutException("The Agent API timed out. Check your connection or provider status.", error);
            }
            catch (Exception ex) when (attempt < 2 && !token.IsCancellationRequested &&
                (ex is TimeoutException or JsonException or HttpRequestException or IOException || ex.InnerException is HttpRequestException)) { }
            token.ThrowIfCancellationRequested();
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
    }

    static async Task<JsonObject> ReadStream(HttpContent body, Action<string> preview, CancellationToken token)
    {
        using var reader = new StreamReader(await body.ReadAsStreamAsync(token).ConfigureAwait(false));
        var content = new StringBuilder();
        var reasoning = new StringBuilder();
        var calls = new SortedDictionary<int, (StringBuilder Id, StringBuilder Name, StringBuilder Arguments)>();
        string shown = "";
        bool finished = false;
        try
        {
            while (await reader.ReadLineAsync(token).ConfigureAwait(false) is string line)
            {
                token.ThrowIfCancellationRequested();
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var data = line[5..].Trim();
                if (data.Length == 0) continue;
                if (data == "[DONE]") { finished = true; break; }
                var chunk = JsonNode.Parse(data);
                if (chunk?["error"] != null) throw new JsonException("Agent API stream returned an error.");
                if (chunk?["choices"] is not JsonArray { Count: > 0 } choices || choices[0] is not JsonObject choice
                    || (choice["index"]?.GetValue<int>() ?? 0) != 0) continue;
                if (choice["finish_reason"] != null) finished = true;
                if (choice["delta"] is not JsonObject delta) continue;
                reasoning.Append(delta["reasoning_content"]?.GetValue<string>());
                if (delta["tool_calls"] is JsonArray fragments)
                    foreach (var fragment in fragments)
                    {
                        int index = fragment["index"]?.GetValue<int>() ?? 0;
                        if (!calls.TryGetValue(index, out var call)) calls[index] = call = (new(), new(), new());
                        call.Id.Append(fragment["id"]?.GetValue<string>());
                        call.Name.Append(fragment["function"]?["name"]?.GetValue<string>());
                        call.Arguments.Append(fragment["function"]?["arguments"]?.GetValue<string>());
                    }
                if (delta["content"]?.GetValue<string>() is not { Length: > 0 } text) continue;
                content.Append(text);
                if (calls.Count > 0) continue;
                string visible = VisiblePreview(content.ToString());
                if (shown != visible) preview(shown = visible);
            }
        }
        finally
        {
            if (shown.Length > 0) preview("");
        }
        if (!finished) throw new JsonException("Incomplete Agent API stream.");
        var message = new JsonObject { ["content"] = content.Length > 0 ? content.ToString() : null };
        if (reasoning.Length > 0) message["reasoning_content"] = reasoning.ToString();
        if (calls.Count > 0)
        {
            var tools = new JsonArray();
            foreach (var call in calls.Values)
                tools.Add(new JsonObject
                {
                    ["id"] = call.Id.ToString(), ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = call.Name.ToString(), ["arguments"] = call.Arguments.ToString() }
                });
            message["tool_calls"] = tools;
        }
        return message;
    }

    async Task<HttpResponseMessage> Send(HttpRequestMessage request, CancellationToken token, bool stream = false)
    {
        var mode = stream ? HttpCompletionOption.ResponseHeadersRead : HttpCompletionOption.ResponseContentRead;
        try { return await _http.SendAsync(request, mode, token).ConfigureAwait(false); }
        catch (OperationCanceledException error) when (!token.IsCancellationRequested)
        { throw new TimeoutException("The Agent API timed out. Check your connection or provider status.", error); }
        catch (HttpRequestException error)
        { throw new InvalidOperationException("Could not reach the Agent API. Check the Base URL and network connection.", error); }
    }

    static InvalidOperationException ApiError(int status, bool chinese = false) => new($"Agent API HTTP {status}. " + (chinese ? status switch
    {
        400 => "确认模型支持 Chat Completions 和工具调用。",
        401 => "检查所选配置的 API Key。",
        402 => "检查 API 服务账户余额。",
        403 => "检查密钥是否有权使用该模型。",
        404 => "检查所选配置的 Base URL 和模型名。",
        429 => "稍后重试，并检查账户额度和请求频率。",
        _ => "检查 API 配置和服务状态。"
    } : status switch
    {
        400 => "Check that the selected model supports Chat Completions and tool calls.",
        401 => "Check the API key in the selected profile.",
        402 => "Check credits and billing with your API provider.",
        403 => "Check whether this API key has access to the selected model.",
        404 => "Check the Base URL and model name in the selected profile.",
        429 => "Wait briefly, then try again. If it repeats, check the provider's usage and rate limits.",
        >= 500 => "The provider could not handle the request. Check provider status and try again later.",
        _ => "Check the selected API profile and provider status."
    }));

    static readonly string[] ThinkingTags = { "<think>", "<thinking>", "</think>", "</thinking>" };

    internal static string ChatPreview(string text)
    {
        if (text.Length == 0) return "";
        try
        {
            var reader = new Utf8JsonReader(Encoding.UTF8.GetBytes(text + "\""), false, default);
            if (reader.Read() && reader.TokenType == JsonTokenType.StartObject &&
                reader.Read() && reader.TokenType == JsonTokenType.PropertyName && reader.ValueTextEquals("say") &&
                reader.Read() && reader.TokenType == JsonTokenType.String)
                return VisiblePreview(reader.GetString());
        }
        catch (JsonException) { }
        catch (InvalidOperationException) { }
        return null;
    }

    internal static string VisiblePreview(string text)
    {
        string visible = VisibleText(text);
        int last = visible.LastIndexOf('<');
        return last >= 0 && ThinkingTags.Any(tag => tag.StartsWith(visible[last..], StringComparison.OrdinalIgnoreCase))
            ? visible[..last].TrimEnd() : visible;
    }

    public static string VisibleText(string text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        foreach (string tag in ThinkingTags)
        {
            if (tag[1] != '/') continue;
            int close = text.LastIndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (close >= 0) text = text[(close + tag.Length)..];
        }
        foreach (string tag in ThinkingTags)
        {
            int open = text.IndexOf(tag, StringComparison.OrdinalIgnoreCase);
            if (open >= 0) text = text[..open];
        }
        return text.Trim();
    }

    static JsonObject ToolResult(string id, string result) => new()
    {
        ["role"] = "tool", ["tool_call_id"] = id, ["content"] = result
    };

    void CompleteInterruptedCalls()
    {
        var answered = _history.Where(m => m["role"]?.GetValue<string>() == "tool")
            .Select(m => m["tool_call_id"]?.GetValue<string>()).ToHashSet();
        var missing = _history.Where(m => m["tool_calls"] is JsonArray)
            .SelectMany(m => m["tool_calls"].AsArray())
            .Select(call => call?["id"]?.GetValue<string>())
            .Where(id => id != null && !answered.Contains(id)).ToArray();
        foreach (string id in missing)
            _history.Add(ToolResult(id, "{\"status\":\"interrupted\"}"));
    }

    JsonArray Compact(string system)
    {
        var messages = new JsonArray(new JsonObject { ["role"] = "system", ["content"] = system });
        var names = new Dictionary<string, string>();
        var latest = new Dictionary<string, int>();
        int latestImage = -1;
        for (int i = 0; i < _history.Count; i++)
        {
            var message = _history[i];
            if (message["role"]?.ToString() == "user" && message["content"] is JsonArray) latestImage = i;
            if (message["tool_calls"] is JsonArray calls)
                foreach (var call in calls)
                    names[call["id"].GetValue<string>()] = call["function"]["name"].GetValue<string>();
            if (message["role"]?.GetValue<string>() == "tool" &&
                names.TryGetValue(message["tool_call_id"].GetValue<string>(), out string name) && Bulky.Contains(name))
                latest[name] = i;
        }
        for (int i = 0; i < _history.Count; i++)
        {
            var message = (JsonObject)_history[i].DeepClone();
            if (message["role"]?.ToString() == "user" && message["content"] is JsonArray && i != latestImage)
                message["content"] = "较早的地图图片已由后续快照更新，坐标信息保留在对应工具记录中。";
            if (message["role"]?.GetValue<string>() == "tool" &&
                names.TryGetValue(message["tool_call_id"].GetValue<string>(), out string name) &&
                latest.TryGetValue(name, out int last) && i != last)
                message["content"] = "[旧结果已省略，需要就重新查询]";
            messages.Add(message);
        }
        return messages;
    }
}

internal static class AgentModelOutput
{
    internal sealed class TurnState
    {
        readonly Dictionary<string, JsonNode> previous = new();

        internal JsonObject Observe(JsonObject state, JsonArray fields)
        {
            if (fields == null || fields.Count == 0)
            {
                previous.Clear();
                return state;
            }
            var unchanged = new JsonArray();
            foreach (var field in fields)
            {
                if (field?.ToString() is not string key) continue;
                if (state[key] is not (JsonObject or JsonArray))
                {
                    previous.Remove(key);
                    continue;
                }
                if (fields.Count > 1 && previous.TryGetValue(key, out var last) && JsonNode.DeepEquals(last, state[key]))
                    unchanged.Add(key);
                else previous[key] = state[key].DeepClone();
            }
            if (unchanged.Count == 0) return state;
            var compact = (JsonObject)state.DeepClone();
            foreach (var field in unchanged) compact.Remove(field.ToString());
            compact["unchanged_since_last_read"] = unchanged;
            compact["read_full"] = "Request one field at a time with get_state.";
            int saved = state.ToJsonString(AgentTools.ModelJson).Length - compact.ToJsonString(AgentTools.ModelJson).Length;
            if (saved <= 0) return state;
            DiagLog.Write($"[agent-state-delta] saved_chars={saved} fields={unchanged.ToJsonString()}");
            return compact;
        }
    }

    static readonly Dictionary<string, JsonNode> reports = new();
    static readonly Queue<string> order = new();
    static readonly object gate = new();

    internal static string Format(string tool, string text, JsonObject args = null)
    {
        try { return Project(tool, JsonNode.Parse(text), args)?.ToJsonString(AgentTools.ModelJson) ?? "null"; }
        catch (System.Text.Json.JsonException) { return text; }
    }

    internal static JsonNode Project(string tool, JsonNode result, JsonObject args = null)
    {
        if (tool == "get_state" && result is JsonObject state && state["action_tasks"] is JsonArray actions)
            return ProjectActionHistory(state, actions);
        if (tool == "script_program" && args?["operation"]?.ToString() is "save" or "patch"
            && result is JsonObject saved && saved["code"] != null)
        {
            var receipt = (JsonObject)saved.DeepClone();
            receipt.Remove("code");
            receipt["code_present"] = true;
            return receipt;
        }
        if (tool == "action_query" && result is JsonObject action && action["tool"]?.ToString() == "run_script"
            && action["result"] is JsonObject execution)
        {
            var projected = Project("run_script", execution, action["args"] as JsonObject);
            if (ReferenceEquals(projected, execution)) return action;
            var receipt = (JsonObject)action.DeepClone();
            receipt["result"] = projected;
            return receipt;
        }
        if (tool != "run_script" || result is not JsonObject report
            || report["trace"] is not JsonArray && report["task_plan"] is not JsonObject) return result;
        string reportId = Archive(report);
        var brief = (JsonObject)report.DeepClone();
        brief.Remove("trace");
        if (brief["value"] is JsonObject value && value["status"]?.ToString() == "yield"
            && value["wake"] is JsonObject wake && wake["event"] is JsonObject primary
            && wake["events"] is JsonArray events)
        {
            for (int i = events.Count - 1; i >= 0; i--)
                if (JsonNode.DeepEquals(primary, events[i])) events.RemoveAt(i);
            if (events.Count == 0) wake.Remove("events");
        }
        FoldPlanSources(brief["task_plan"]);
        if (report["tool_counts"] is JsonObject counts && counts["get_state"] == null)
        {
            if (counts["task_plan"] != null || counts["task_plan_patch"] != null)
                FoldPlanSources(brief["value"]);
            else if (brief["value"] is JsonObject returned && report["task_plan"] is JsonObject plan
                && JsonNode.DeepEquals(returned["task_plan"], plan))
                FoldPlanSources(returned["task_plan"]);
        }
        if (args?["tool"]?.ToString() == "get_state" && brief["value"] is JsonObject observed
            && observed["action_tasks"] is JsonArray observedActions)
        {
            var projection = ProjectActionHistory(observed, observedActions, reportId);
            if (!ReferenceEquals(projection, observed)) brief["value"] = projection;
        }
        if (args?["tool"]?.ToString() == "script_program" && brief["value"] is JsonObject savedProgram)
        {
            var projection = Project("script_program", savedProgram, args["args"] as JsonObject);
            if (!ReferenceEquals(projection, savedProgram)) brief["value"] = projection;
        }
        brief["report_id"] = reportId;
        return brief;
    }

    static JsonObject ProjectActionHistory(JsonObject state, JsonArray actions, string enclosingReport = null)
    {
        static bool Terminal(JsonNode entry) => entry is JsonObject action
            && action["status"]?.ToString() is "completed" or "failed" or "cancelled";
        const int RecentResults = 4;
        int omitted = Math.Max(0, actions.Count(Terminal) - RecentResults);
        int remaining = omitted;
        bool hasSources = actions.OfType<JsonObject>().Any(action => action["tool"]?.ToString() == "run_script"
            && action["args"] is JsonObject args && args.ContainsKey("code"));
        if (omitted == 0 && !hasSources) return state;
        var current = new JsonArray();
        foreach (var action in actions)
        {
            if (remaining > 0 && Terminal(action))
            {
                remaining--;
                continue;
            }
            var row = action?.DeepClone();
            if (row is JsonObject entry && entry["tool"]?.ToString() == "run_script"
                && entry["args"] is JsonObject args && args.Remove("code"))
                args["code_present"] = true;
            current.Add(row);
        }
        var brief = new JsonObject();
        foreach (var field in state)
            brief[field.Key] = field.Key == "action_tasks" ? current : field.Value?.DeepClone();
        brief["action_history"] = new JsonObject
        {
            ["omitted_terminal_actions"] = omitted, ["report_id"] = enclosingReport ?? Archive(state),
            ["detail_tool"] = "script_report", ["field_path"] = enclosingReport == null ? "action_tasks" : "value.action_tasks"
        };
        return brief;
    }

    static string Archive(JsonNode report)
    {
        string id = Guid.NewGuid().ToString("N");
        lock (gate)
        {
            reports[id] = report.DeepClone(); order.Enqueue(id);
            if (order.Count > 64) reports.Remove(order.Dequeue());
        }
        return id;
    }

    static void FoldPlanSources(JsonNode value)
    {
        if (value is JsonObject obj)
        {
            if (obj["mode"]?.ToString() is "dag" or "sequential" && obj["revision"] != null
                && obj["steps"] is JsonArray steps)
                foreach (var step in steps.OfType<JsonObject>())
                    foreach (string field in new[] { "script", "on_failure" })
                        if (step[field] != null)
                        {
                            step[field + "_present"] = !string.IsNullOrWhiteSpace(step[field].ToString());
                            step.Remove(field);
                        }
            foreach (var field in obj) FoldPlanSources(field.Value);
        }
        else if (value is JsonArray array)
            foreach (var child in array) FoldPlanSources(child);
    }

    internal static JsonNode Read(string id)
    {
        lock (gate) return reports.TryGetValue(id, out var result) ? result.DeepClone()
            : new JsonObject { ["error"] = "script_report_unavailable", ["id"] = id };
    }

    internal static void Clear() { lock (gate) { reports.Clear(); order.Clear(); } }
}
