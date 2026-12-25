using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace TerraBlind;

internal static class AgentImages
{
    internal static bool ReturnsImage(string name) => name is "terrain_map" or "ui_snapshot";
    static readonly ConcurrentDictionary<string, byte[]> images = new();
    static readonly ConcurrentQueue<string> order = new();
    internal static string Register(byte[] png)
    {
        if (png.Length is < 8 or > 4_000_000 || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }))
            throw new ArgumentException("地图图片需要4MB以内的PNG。");
        string id = Guid.NewGuid().ToString("N"); images[id] = png; order.Enqueue(id);
        while (order.Count > 16 && order.TryDequeue(out string old)) images.TryRemove(old, out _);
        return id;
    }
    internal static string Take(JsonNode result)
        => result?["image_id"]?.ToString() is string id && images.TryRemove(id, out var png)
            ? "data:image/png;base64," + Convert.ToBase64String(png) : null;
}

internal sealed class CodexDisconnectedException(string message, Exception cause = null) : IOException(message, cause);

public sealed class CodexConnection : IDisposable
{
    readonly TextReader _reader;
    readonly TextWriter _writer;
    readonly Action _stop;
    readonly CancellationTokenSource _lifetime = new();
    readonly SemaphoreSlim _write = new(1);
    readonly ConcurrentDictionary<long, TaskCompletionSource<JsonObject>> _pending = new();
    readonly Channel<JsonObject> _events = Channel.CreateUnbounded<JsonObject>();
    long _id;
    public bool Closed { get; private set; }

    public CodexConnection(TextReader reader, TextWriter writer, Action stop)
    {
        _reader = reader; _writer = writer; _stop = stop;
        _ = Read();
    }

    async Task Read()
    {
        Exception error = new CodexDisconnectedException("Codex 后台连接已关闭。");
        try
        {
            while (await _reader.ReadLineAsync(_lifetime.Token) is string line)
            {
                if (string.IsNullOrWhiteSpace(line)) continue;
                var message = JsonNode.Parse(line).AsObject();
                if (message["method"] != null) _events.Writer.TryWrite(message);
                else if (message["id"] is JsonValue id && id.TryGetValue<long>(out long number)
                    && _pending.TryRemove(number, out var result)) result.TrySetResult(message);
            }
        }
        catch (IOException ex) { error = new CodexDisconnectedException("Codex 后台读取失败。", ex); }
        catch (Exception ex) { if (!_lifetime.IsCancellationRequested) error = new IOException("Codex 协议连接失败。", ex); }
        finally
        {
            Closed = true;
            foreach (var pair in _pending) pair.Value.TrySetException(error);
            _events.Writer.TryComplete(error);
        }
    }

    public async Task Send(JsonObject message, CancellationToken token)
    {
        await _write.WaitAsync(token);
        try
        {
            if (Closed) throw new CodexDisconnectedException("Codex 后台连接已关闭。");
            await _writer.WriteLineAsync(message.ToJsonString().AsMemory(), token);
            await _writer.FlushAsync(token);
        }
        catch (IOException ex) when (ex is not CodexDisconnectedException)
        { throw new CodexDisconnectedException("Codex 后台写入失败。", ex); }
        finally { _write.Release(); }
    }

    public async Task<JsonObject> Request(string method, JsonObject args, CancellationToken token)
    {
        long id = Interlocked.Increment(ref _id);
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = completion;
        try
        {
            await Send(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = args }, token);
            var reply = await completion.Task.WaitAsync(token);
            if (reply["error"] != null) throw new InvalidOperationException("Codex: " + reply["error"]?["message"]);
            return reply["result"] as JsonObject ?? new JsonObject();
        }
        finally { _pending.TryRemove(id, out _); }
    }

    public async ValueTask<JsonObject> Next(CancellationToken token)
    {
        try { return await _events.Reader.ReadAsync(token); }
        catch (ChannelClosedException ex) when (ex.InnerException is CodexDisconnectedException disconnected)
        { throw disconnected; }
    }

    public void Dispose()
    {
        if (_lifetime.IsCancellationRequested) return;
        _lifetime.Cancel();
        _stop();
        _reader.Dispose();
        try { _writer.Dispose(); } catch (IOException) { }
    }
}

public sealed class CodexAgent : IDisposable
{
    readonly Func<string, string, CodexConnection> _connect;
    CodexConnection _rpc;
    string _thread, _signature;
    internal string SessionDirectory { get; set; }
    internal int Generation { get; set; }
    volatile string _activeTurn;
    internal bool HasActiveTurn => _activeTurn != null;
    JsonObject _usage;
    JsonObject _goal;
    readonly object _goalGate = new();
    string _goalRequest;
    string _deliveredGoal;
    int _deliveredGoalRevision = -1;
    long _goalTokenBaseline;
    readonly JsonArray _goalHistory = new();
    public JsonObject GoalState
    {
        get
        {
            lock (_goalGate) return _goal == null ? null : new JsonObject { ["native"] = _goal.DeepClone(),
                ["host_tokens_used"] = GoalTokens, ["history"] = _goalHistory.DeepClone(),
                ["host_wall_elapsed_seconds"] = _goal["createdAt"] is JsonValue created && created.TryGetValue<long>(out var unix)
                    ? Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - unix) : null,
                ["scheduler"] = "game_host", ["completion_authority"] = "verified_game_state" };
        }
    }
    long GoalTokens => Math.Max(0, (_usage?["total"]?["totalTokens"]?.GetValue<long>() ?? 0) - _goalTokenBaseline);
    public JsonObject TokenUsage => (JsonObject)_usage?.DeepClone();
    static bool MeasureGoal => Environment.GetEnvironmentVariable("TB_MEASURE_GOAL") == "1";
    public int UsageUpdates { get; private set; }
    public int TurnsStarted { get; private set; }
    public int ContextRevision { get; private set; }
    internal const int ContextTokenLimit = 64000;
    int compactAtInput = ContextTokenLimit;
    bool measureAfterCompaction;
    internal int Compactions { get; private set; }
    internal volatile bool Compacting;
    internal volatile string ContextUsage;
    internal volatile string ContextPercent;
    internal string LastCompactionError { get; private set; }

    string GoalNotice()
    {
        if (_goal == null) return "";
        var brief = new JsonObject();
        foreach (string key in new[] { "threadId", "objective", "status", "tokenBudget" })
            if (_goal.ContainsKey(key)) brief[key] = _goal[key]?.DeepClone();
        string value = brief.ToJsonString();
        if (_deliveredGoal == value && _deliveredGoalRevision == ContextRevision) return "";
        _deliveredGoal = value; _deliveredGoalRevision = ContextRevision;
        return "\n宿主目标：" + value + "\n宿主按task_plan最终条件验收完成。";
    }

    void RecordUsage(JsonObject usage)
    {
        if (usage["total"]?["totalTokens"]?.ToString() != _usage?["total"]?["totalTokens"]?.ToString()) UsageUpdates++;
        _usage = (JsonObject)usage.DeepClone();
        if (int.TryParse(usage["last"]?["totalTokens"]?.ToString() ?? usage["last"]?["inputTokens"]?.ToString(), out int used))
        {
            ContextPercent = int.TryParse(usage["modelContextWindow"]?.ToString(), out int limit) && limit > 0
                ? $"{used * 100d / limit:F0}%" : null;
            ContextUsage = ContextPercent == null ? $"{used:N0}" : $"{used:N0}/{limit:N0} ({ContextPercent})";
        }
        if (measureAfterCompaction && _usage["last"]?["inputTokens"] is JsonValue input)
        {
            compactAtInput = Math.Max(ContextTokenLimit, input.GetValue<int>() + ContextTokenLimit / 2);
            measureAfterCompaction = false;
        }
        DiagLog.Write("[agent-usage] " + usage.ToJsonString());
    }

    internal async Task PrepareContext(string executable, string cwd, string model, string system, JsonArray tools,
        bool managedGoal, CancellationToken token, bool compact = true, Func<Task<bool>> keepExecuting = null)
    {
        if (HasActiveTurn) return;
        await Ensure(executable, cwd, model, system, tools, token, managedGoal);
        if (compact) await CompactContext(token, keepExecuting: keepExecuting);
    }

    internal async Task<bool> CompactContext(CancellationToken token, bool force = false, Func<Task<bool>> keepExecuting = null)
    {
        int input = _usage?["last"]?["inputTokens"]?.GetValue<int>() ?? 0;
        if (_rpc == null || HasActiveTurn || !force && input < compactAtInput) return false;
        var elapsed = Stopwatch.StartNew();
        string turn = null;
        bool observed = false;
        LastCompactionError = null;
        Compacting = true;
        DiagLog.Write($"[agent_context_compaction] status=started input_tokens={input} threshold={compactAtInput}");
        try
        {
            await _rpc.Request("thread/compact/start", new JsonObject { ["threadId"] = _thread }, token);
            while (true)
            {
                JsonObject message;
                using (var polling = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    if (keepExecuting != null && turn != null && !observed) polling.CancelAfter(100);
                    try { message = await _rpc.Next(polling.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        if (await keepExecuting()) continue;
                        await Interrupt(turn);
                        compactAtInput = input + ContextTokenLimit / 2;
                        LastCompactionError = "background_action_ended";
                        DiagLog.Write($"[agent_context_compaction] status=deferred reason=background_action_ended elapsed_ms={elapsed.ElapsedMilliseconds}");
                        return false;
                    }
                }
                var args = message["params"] as JsonObject;
                string method = message["method"]?.ToString();
                if (message["id"] != null)
                {
                    await _rpc.Send(new JsonObject { ["id"] = message["id"].DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "历史整理期间只接收状态通知。" } }, token);
                    continue;
                }
                if (args?["threadId"]?.ToString() != _thread) continue;
                if (method == "turn/started") turn = args["turn"]?["id"]?.ToString();
                if (method == "item/completed" && args["item"]?["type"]?.ToString() == "contextCompaction") observed = true;
                if (method == "thread/tokenUsage/updated" && args["tokenUsage"] is JsonObject usage)
                {
                    RecordUsage(usage);
                    if (_goal?["tokenBudget"] is JsonValue limit && GoalTokens >= limit.GetValue<long>())
                    {
                        await Interrupt(turn);
                        await SuspendGoal("budgetLimited", token);
                        throw new GoalBudgetExceededException();
                    }
                }
                if (method != "turn/completed" || turn == null || args["turn"]?["id"]?.ToString() != turn) continue;
                if (!observed || args["turn"]?["status"]?.ToString() != "completed")
                    throw new IOException("Codex历史整理未完成：" + args["turn"]?.ToJsonString());
                ContextRevision++; Compactions++; measureAfterCompaction = true;
                DiagLog.Write($"[agent_context_compaction] status=completed elapsed_ms={elapsed.ElapsedMilliseconds} revision={ContextRevision}");
                return true;
            }
        }
        catch (OperationCanceledException) { await Interrupt(turn); throw; }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        {
            if (observed) ContextRevision++;
            compactAtInput = input + ContextTokenLimit / 2;
            LastCompactionError = error.Message;
            DiagLog.Write($"[agent_context_compaction] status=failed elapsed_ms={elapsed.ElapsedMilliseconds} error={error.Message}");
            return false;
        }
        finally { Compacting = false; }
    }

    internal async Task<bool> Steer(string observation, CancellationToken token)
    {
        var rpc = _rpc;
        string turn = _activeTurn, thread = _thread;
        if (turn == null || rpc == null || rpc.Closed || token.IsCancellationRequested) return false;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            await rpc.Request("turn/steer", new JsonObject { ["threadId"] = thread, ["expectedTurnId"] = turn,
                ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = observation }) }, deadline.Token);
            DiagLog.Write("[agent_danger] steering accepted turn=" + turn);
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or OperationCanceledException)
        { DiagLog.Write("[agent_danger] steering not accepted: " + error.Message); return false; }
    }

    public CodexAgent(Func<string, string, CodexConnection> connect = null) => _connect = connect ?? Launch;

    internal async Task<string> CheckLogin(string executable, string cwd, bool chinese, CancellationToken token)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(15));
        bool started = false;
        try
        {
            using var rpc = _connect(executable, cwd);
            started = true;
            var auth = await ReadAccount(rpc, deadline.Token).ConfigureAwait(false);
            if (auth == Auth.Provider)
                return chinese ? "Codex 已启动，当前服务无需 OpenAI 登录。尚未测试模型请求。"
                    : "Codex started. This provider requires no OpenAI login. Model access has not been tested.";
            return auth == Auth.SignedIn
                ? (chinese ? "Codex 启动成功，账号已登录。" : "Codex started. You are signed in.")
                : (chinese ? "Codex 尚未登录。请运行 codex login。" : "Codex is signed out. Run codex login.");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return chinese ? "Codex 启动检查超时。" : "The Codex startup check timed out."; }
        catch (OperationCanceledException) { return ""; }
        catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            return started
                ? (chinese ? "无法读取 Codex 登录状态，请检查 CLI 版本。" : "Could not read Codex login status. Check the CLI version.")
                : (chinese ? "无法启动 Codex，请检查 CLI 安装和路径。" : "Could not start Codex. Check its installation and path.");
        }
    }

    enum Auth { SignedOut, SignedIn, Provider }
    Auth _auth;
    static string ServiceTier => Config.I.AgentCodexFast ? "fast" : "default";

    static async Task<Auth> ReadAccount(CodexConnection rpc, CancellationToken token)
    {
        await rpc.Request("initialize", new JsonObject
        {
            ["clientInfo"] = new JsonObject { ["name"] = "terrablind", ["title"] = "TerraBlind", ["version"] = "1.0" },
            ["capabilities"] = new JsonObject { ["experimentalApi"] = true }
        }, token).ConfigureAwait(false);
        await rpc.Send(new JsonObject { ["method"] = "initialized" }, token).ConfigureAwait(false);
        var account = await rpc.Request("account/read", new JsonObject { ["refreshToken"] = false }, token).ConfigureAwait(false);
        if (account["requiresOpenaiAuth"]?.GetValue<bool>() == false) return Auth.Provider;
        return account["account"] != null ? Auth.SignedIn : Auth.SignedOut;
    }

    public static string ResolveExecutable(string configured)
    {
        configured = string.IsNullOrWhiteSpace(configured) ? "codex" : configured.Trim();
        bool windows = OperatingSystem.IsWindows();
        if (configured != "codex")
            return windows && IsWindowsNpmLauncher(configured)
                ? WindowsNpmExecutable(configured, RuntimeInformation.OSArchitecture)
                    ?? throw new FileNotFoundException("Could not find the Windows Codex binary for the npm launcher.")
                : configured;
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string[] known = { Environment.GetEnvironmentVariable("CODEX_HUD_CODEX_BIN"),
            Path.Combine(home, ".npm-global", "bin", "codex"), "/opt/homebrew/bin/codex", "/usr/local/bin/codex" };
        foreach (string path in known)
        {
            if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
            if (windows && IsWindowsNpmLauncher(path))
            {
                if (WindowsNpmExecutable(path, RuntimeInformation.OSArchitecture) is { } binary) return binary;
                continue;
            }
            return NpmNativeExecutable(path);
        }
        foreach (string directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            string path = Path.Combine(directory, windows ? "codex.exe" : "codex");
            if (File.Exists(path)) return NpmNativeExecutable(path);
            if (windows && WindowsNpmExecutable(Path.Combine(directory, "codex.cmd"), RuntimeInformation.OSArchitecture) is { } binary)
                return binary;
        }
        if (windows && Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData) is { Length: > 0 } appData
            && WindowsNpmExecutable(Path.Combine(appData, "npm", "codex.cmd"), RuntimeInformation.OSArchitecture) is { } installed)
            return installed;
        throw new InvalidOperationException("未找到 Codex。请先安装并执行 codex login，或填写 Codex 可执行文件路径。");
    }

    static bool IsWindowsNpmLauncher(string path) => string.Equals(Path.GetFileName(path), "codex.cmd", StringComparison.OrdinalIgnoreCase);

    internal static string WindowsNpmExecutable(string launcher, Architecture architecture)
    {
        if (!File.Exists(launcher)) return null;
        string packages = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(launcher)), "node_modules", "@openai");
        string root = Path.Combine(packages, "codex");
        string Find(string platform, string target)
        {
            string relative = Path.Combine("vendor", target, "bin", "codex.exe");
            foreach (string directory in new[] { Path.Combine(root, "node_modules", "@openai", platform), Path.Combine(packages, platform), root })
            {
                string path = Path.Combine(directory, relative);
                if (File.Exists(path)) return path;
            }
            return null;
        }
        return architecture switch
        {
            Architecture.X64 => Find("codex-win32-x64", "x86_64-pc-windows-msvc"),
            Architecture.Arm64 => Find("codex-win32-arm64", "aarch64-pc-windows-msvc") ?? Find("codex-win32-x64", "x86_64-pc-windows-msvc"),
            _ => null
        };
    }

    internal static string NpmNativeExecutable(string launcher)
    {
        string target = File.ResolveLinkTarget(launcher, true)?.FullName ?? launcher;
        if (Path.GetFileName(target) != "codex.js") return launcher;
        string packages = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(target)), "node_modules", "@openai");
        if (!Directory.Exists(packages)) return launcher;
        string[] natives = Directory.GetFiles(packages, "codex", SearchOption.AllDirectories)
            .Where(path => Path.GetFileName(Path.GetDirectoryName(path)) == "bin").ToArray();
        return natives.Length == 1 ? natives[0] : launcher;
    }

    static CodexConnection Launch(string executable, string cwd)
    {
        Directory.CreateDirectory(cwd);
        var start = StartInfo(executable, cwd);
        var process = Process.Start(start) ?? throw new IOException("无法启动 Codex。");
        bool disposed = false;
        _ = process.StandardError.ReadToEndAsync().ContinueWith(errors =>
        {
            if (!errors.IsCompletedSuccessfully) return;
            string message = errors.Result.Trim(), code = "unavailable";
            lock (process)
                if (!disposed && process.HasExited) code = process.ExitCode.ToString();
            string key = Config.I.AgentApiKey;
            if (!string.IsNullOrEmpty(key)) message = message.Replace(key, "[redacted]");
            DiagLog.Write($"[agent_codex_exit] code={code} stderr={message[..Math.Min(4000, message.Length)]}");
        }, TaskContinuationOptions.ExecuteSynchronously);
        return new CodexConnection(process.StandardOutput, process.StandardInput, () =>
        {
            lock (process)
            {
                if (disposed) return;
                disposed = true;
                try { if (!process.HasExited) process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                process.Dispose();
            }
        });
    }

    internal static ProcessStartInfo StartInfo(string executable, string cwd)
    {
        var start = new ProcessStartInfo(ResolveExecutable(executable))
        {
            WorkingDirectory = cwd, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("app-server"); start.ArgumentList.Add("--listen"); start.ArgumentList.Add("stdio://");
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("features.goals=true");
        foreach (string feature in new[] { "hooks", "shell_tool", "unified_exec", "plugins", "apps", "multi_agent", "multi_agent_v2", "memories",
            "memory_tool", "code_mode", "view_image", "skill_search" })
        { start.ArgumentList.Add("-c"); start.ArgumentList.Add($"features.{feature}=false"); }
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("features.skip_host_skill_discovery=true");
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("skills.include_instructions=false");
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("project_doc_max_bytes=0");
        start.ArgumentList.Add("-c"); start.ArgumentList.Add("web_search=\"disabled\"");
        if (!OperatingSystem.IsWindows()) start.Environment["PATH"] = (start.Environment["PATH"] ?? "") + ":/usr/local/bin:/opt/homebrew/bin";
        ApplySystemProxy(start, HttpClient.DefaultProxy);
        return start;
    }

    internal static void ApplySystemProxy(ProcessStartInfo start, IWebProxy proxy)
    {
        if (new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY", "http_proxy", "https_proxy", "all_proxy" }
            .Any(key => start.Environment.TryGetValue(key, out string value) && !string.IsNullOrWhiteSpace(value))) return;
        foreach (string scheme in new[] { "http", "https" })
        {
            var destination = new Uri(scheme + "://chatgpt.com");
            if (proxy.IsBypassed(destination)) continue;
            var address = proxy.GetProxy(destination);
            if (address != null && address != destination)
                start.Environment[scheme.ToUpperInvariant() + "_PROXY"] = address.AbsoluteUri;
        }
    }

    async Task Ensure(string executable, string cwd, string model, string system, JsonArray tools, CancellationToken token, bool managedGoal = false)
    {
        string signature = executable + "\n" + cwd + "\n" + model + "\n" + system + "\n" + tools.ToJsonString() + "\n" + managedGoal + "\n" + Generation;
        if (_rpc?.Closed == false && _thread != null && _signature == signature) return;
        string reconnectThread = _signature == signature ? _thread : null;
        CloseConnection();
        if (reconnectThread == null)
        {
            _signature = signature;
            _usage = null; UsageUpdates = TurnsStarted = ContextRevision = 0;
            ContextUsage = ContextPercent = null;
            compactAtInput = ContextTokenLimit; measureAfterCompaction = false; Compactions = 0; LastCompactionError = null;
            lock (_goalGate) { _goal = null; _goalRequest = null; _goalHistory.Clear(); }
            _deliveredGoal = null; _deliveredGoalRevision = -1;
        }
        else ContextRevision++;
        _rpc = _connect(executable, cwd);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            _auth = await ReadAccount(_rpc, deadline.Token);
            if (_auth == Auth.SignedOut) throw new InvalidOperationException("Codex 尚未登录，请在终端执行 codex login。");
            var config = await _rpc.Request("config/read", new JsonObject { ["includeLayers"] = false }, deadline.Token);
            var overrides = new JsonObject();
            overrides["features.goals"] = false;
            if (_auth == Auth.SignedIn) overrides["features.fast_mode"] = true;
            if (config["config"]?["mcp_servers"] is JsonObject servers)
                foreach (var server in servers) overrides[$"mcp_servers.{server.Key}.enabled"] = false;
            var dynamicTools = new JsonArray();
            foreach (var tool in tools)
            {
                var function = tool["function"];
                string description = function["description"]?.ToString() ?? "";
                if (function["name"]?.ToString() is "get_state" or "game_api" or "run_script" or "ask")
                    description = "返回JSON文本(string)；外层访问字段先JSON.parse。\n" + description;
                string name = function["name"]?.ToString();
                if (AgentImages.ReturnsImage(name))
                    description = "Codex exec返回字符串：JSON元数据后换行接data:image/图片URI。显示方式：const r=await tools." + name
                        + "(参数); const i=r.indexOf('\\ndata:image/'); if(i>=0){text(r.slice(0,i));image(r.slice(i+1).trim());}else text(r);\n" + description;
                dynamicTools.Add(new JsonObject { ["type"] = "function", ["name"] = function["name"].DeepClone(),
                    ["description"] = description,
                    ["inputSchema"] = function["parameters"].DeepClone() });
            }
            string checkpoint = SessionDirectory == null ? null : Path.Combine(SessionDirectory, managedGoal ? "goal-thread" : "chat-thread");
            if (checkpoint != null && Generation != 0) checkpoint += "-" + Generation;
            string saved = reconnectThread ?? (checkpoint != null && File.Exists(checkpoint) ? File.ReadAllText(checkpoint).Trim() : null);
            var args = new JsonObject
            {
                ["cwd"] = cwd, ["ephemeral"] = !managedGoal && checkpoint == null, ["environments"] = new JsonArray(),
                ["approvalPolicy"] = "never", ["sandbox"] = "read-only", ["baseInstructions"] = system,
                ["developerInstructions"] = "这是 Terraria 游戏会话。只用宿主提供的游戏工具完成任务，通过 ask 向玩家提问。允许通过 script_program 编写和修改游戏行为 JavaScript，通过 run_script 执行；遵守宿主提供的脚本接口和当前任务授权。不要修改模组源码、直接读写文件或使用终端。"
                    + "外层Codex exec与游戏run_script是两个执行环境：外层只有注册的tools函数，get_state/game_api/run_script返回JSON字符串。例：const s=JSON.parse(await tools.get_state({})); text(s.player.hp); 不要把字符串当对象。"
                    + "game_api列出的其余函数仅能在run_script代码里用tool(name,args)调用；不能写tools.inspect_terrain等未注册函数。游戏脚本内的tool已经返回解析后的对象，无需JSON.parse。",
                ["dynamicTools"] = dynamicTools, ["config"] = overrides
            };
            if (dynamicTools.Count == 0)
                args["developerInstructions"] = "Use only the supplied game observations. Do not invoke tools, access files, or issue commands.";
            if (_auth == Auth.SignedIn) args["serviceTier"] = ServiceTier;
            if (!string.IsNullOrWhiteSpace(model)) args["model"] = model;
            if (MeasureGoal)
                DiagLog.Write("[agent-measure-setup] " + new JsonObject
                {
                    ["system"] = system, ["developer"] = args["developerInstructions"].DeepClone(),
                    ["tools"] = dynamicTools.DeepClone()
                }.ToJsonString());
            JsonObject thread;
            if (!string.IsNullOrEmpty(saved))
            {
                var resume = (JsonObject)args.DeepClone();
                foreach (string key in new[] { "ephemeral", "environments", "dynamicTools" }) resume.Remove(key);
                resume["threadId"] = saved;
                resume["excludeTurns"] = true;
                thread = await _rpc.Request("thread/resume", resume, deadline.Token);
            }
            else thread = await _rpc.Request("thread/start", args, deadline.Token);
            _thread = thread["thread"]?["id"]?.GetValue<string>() ?? throw new IOException("Codex 没有返回会话编号。");
            if (checkpoint != null && _thread != saved) WriteSessionFile(checkpoint, _thread);
            DiagLog.Write($"[agent-thread] id={_thread} resumed={!string.IsNullOrEmpty(saved)} model={thread["model"]} service_tier={thread["serviceTier"]} instruction_sources={thread["instructionSources"]?.AsArray().Count ?? 0}");
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { Dispose(); throw new TimeoutException("Codex 初始化超时。"); }
        catch { Dispose(); throw; }
    }

    internal static void WriteSessionFile(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path));
        string temp = path + ".tmp";
        File.WriteAllText(temp, contents);
        File.Move(temp, path, overwrite: true);
    }

    public async Task RunAsync(string input, string executable, string cwd, string model, string system, JsonArray tools,
        Func<string, JsonObject, CancellationToken, Task<string>> execute, Action<string> say, CancellationToken token,
        JsonObject goalOptions = null, Func<Task<string>> refreshContext = null, Func<Task<bool>> canCompact = null,
        Func<Task<bool>> canStartCompaction = null, Func<bool> proposalAccepted = null, Func<Task<string>> recoverContext = null,
        Func<CancellationToken, Task> waitForVerifiedGoal = null, Action<string> preview = null, Action retrying = null)
    {
        try { await RunTurn(input); }
        catch (CodexDisconnectedException) when (recoverContext != null && !token.IsCancellationRequested)
        {
            DiagLog.Write("[agent_transport] reconnecting");
            string current = await recoverContext();
            await RunTurn("模型连接中断，继续当前任务。上条请求附在下方。先核对最新游戏状态、任务进度和动作句柄，保留仍在执行的工作，确认效果后再决定是否重发工具调用。\n"
                + input + "\n断线后最新状态：" + current);
            DiagLog.Write("[agent_transport] recovered");
        }

        Task RunTurn(string prompt) => RunTurnAsync(prompt, executable, cwd, model, system, tools, execute, say, token,
            goalOptions, refreshContext, canCompact, canStartCompaction, proposalAccepted, waitForVerifiedGoal, preview, retrying);
    }

    async Task RunTurnAsync(string input, string executable, string cwd, string model, string system, JsonArray tools,
        Func<string, JsonObject, CancellationToken, Task<string>> execute, Action<string> say, CancellationToken token,
        JsonObject goalOptions, Func<Task<string>> refreshContext, Func<Task<bool>> canCompact,
        Func<Task<bool>> canStartCompaction, Func<bool> proposalAccepted, Func<CancellationToken, Task> waitForVerifiedGoal,
        Action<string> preview, Action retrying)
    {
        string turn = null;
        string draftId = null, draft = "", shown = "";
        void ClearPreview()
        {
            draftId = null;
            draft = "";
            if (shown.Length == 0) return;
            shown = "";
            preview("");
        }
        var elapsed = Stopwatch.StartNew();
        long lastToolFinished = 0;
        using var receive = waitForVerifiedGoal == null ? null : CancellationTokenSource.CreateLinkedTokenSource(token);
        Task verification = null;
        bool hostVerified = false;
        async Task ObserveVerification()
        {
            try
            {
                await waitForVerifiedGoal(receive.Token);
                hostVerified = true;
                receive.Cancel();
            }
            catch (OperationCanceledException) when (receive.IsCancellationRequested) { }
        }
        try
        {
            await Ensure(executable, cwd, model, system, tools, token, goalOptions != null);
            DiagLog.Write($"[agent-timing] phase=connection_ready elapsed_ms={elapsed.ElapsedMilliseconds}");
            if (goalOptions != null)
            {
                if (_goalRequest != goalOptions["request"]?.ToString())
                {
                    bool rejoin = goalOptions["resume_previous"]?.GetValue<bool>() == true;
                    if (rejoin)
                    {
                        await ReadGoal(token);
                        if (_goal?["status"]?.ToString() is "complete" or "budgetLimited" or "usageLimited")
                            throw new InvalidOperationException("The previous goal is " + _goal["status"] + ".");
                    }
                    var args = new JsonObject { ["objective"] = goalOptions["objective"]?.DeepClone(), ["status"] = "active", ["origin"] = "user" };
                    if (goalOptions["tokenBudget"] != null) args["tokenBudget"] = goalOptions["tokenBudget"].DeepClone();
                    if (rejoin && _goal?["objective"]?.ToString() == goalOptions["objective"]?.ToString())
                    { args.Remove("objective"); args.Remove("tokenBudget"); }
                    if (_goal == null || _goal["objective"]?.ToString() != goalOptions["objective"]?.ToString()
                        || _goal["status"]?.ToString() == "complete")
                        _goalTokenBaseline = _usage?["total"]?["totalTokens"]?.GetValue<long>() ?? 0;
                    await MutateGoal(args, token);
                    _goalRequest = goalOptions["request"]?.ToString() ?? throw new ArgumentException("goal需要request标识。");
                }
                await ReadGoal(token);
                if (_goal?["status"]?.ToString() != "active") throw new InvalidOperationException("Codex目标当前不是active：" + _goal?["status"]);
                input += GoalNotice();
            }
            if (MeasureGoal) DiagLog.Write("[agent-measure-input] " + JsonValue.Create(input).ToJsonString());
            var turnArgs = new JsonObject
            {
                ["threadId"] = _thread,
                ["input"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = input })
            };
            if (_auth == Auth.SignedIn)
            {
                turnArgs["effort"] = goalOptions == null ? "low" : "medium";
                turnArgs["serviceTier"] = ServiceTier;
            }
            var started = await _rpc.Request("turn/start", turnArgs, token);
            turn = started["turn"]?["id"]?.GetValue<string>() ?? throw new IOException("Codex 没有返回执行编号。");
            _activeTurn = turn;
            if (receive != null) verification = ObserveVerification();
            TurnsStarted++;
            lastToolFinished = elapsed.ElapsedMilliseconds;
            DiagLog.Write($"[agent-timing] phase=turn_started turn={turn} elapsed_ms={lastToolFinished}");
            var turnState = new AgentModelOutput.TurnState();
            var delivered = new System.Collections.Generic.HashSet<string>();
            var streamed = new System.Collections.Generic.HashSet<string>();
            while (true)
            {
                var message = await _rpc.Next(receive?.Token ?? token);
                string method = message["method"]?.GetValue<string>();
                var args = message["params"] as JsonObject;
                if (message["id"] != null)
                {
                    if (method == "item/tool/call" && args?["threadId"]?.ToString() == _thread && args?["turnId"]?.ToString() == turn)
                    {
                        long toolStarted = elapsed.ElapsedMilliseconds;
                        DiagLog.Write($"[agent-timing] phase=tool_received turn={turn} tool={args["tool"]} elapsed_ms={toolStarted} response_gap_ms={toolStarted - lastToolFinished}");
                        await Tool(message, tools, execute, token, turnState);
                        lastToolFinished = elapsed.ElapsedMilliseconds;
                        DiagLog.Write($"[agent-timing] phase=tool_returned turn={turn} tool={args["tool"]} elapsed_ms={lastToolFinished} tool_ms={lastToolFinished - toolStarted}");
                        if (proposalAccepted?.Invoke() == true) return;
                    }
                    else await _rpc.Send(new JsonObject { ["id"] = message["id"].DeepClone(),
                        ["error"] = new JsonObject { ["code"] = -32601, ["message"] = "该游戏会话不支持此请求。" } }, token);
                    continue;
                }
                if (args?["threadId"]?.ToString() != _thread) continue;
                if (method == "item/completed" && args["item"]?["type"]?.ToString() == "contextCompaction")
                {
                    turnState = new AgentModelOutput.TurnState();
                    ContextRevision++; Compactions++; measureAfterCompaction = true;
                    if (refreshContext != null && !await Steer("宿主当前工作状态：" + await refreshContext() + GoalNotice(), token)) ContextRevision++;
                }
                if (args["turnId"] != null && args["turnId"].ToString() != turn) continue;
                if (method == "thread/tokenUsage/updated" && args["tokenUsage"] is JsonObject usage)
                {
                    RecordUsage(usage);
                    if (_goal?["tokenBudget"] is JsonValue limit && GoalTokens >= limit.GetValue<long>())
                    {
                        ClearPreview();
                        await Interrupt(turn);
                        await SuspendGoal("budgetLimited", token);
                        throw new GoalBudgetExceededException();
                    }
                    if (goalOptions != null && canCompact != null
                        && usage["last"]?["inputTokens"]?.GetValue<int>() >= compactAtInput
                        && await (canStartCompaction ?? canCompact)())
                    {
                        DiagLog.Write("[agent_context_compaction] status=handoff background_action=true");
                        ClearPreview();
                        await Interrupt(turn);
                        if (_rpc == null) throw new IOException("Codex历史交接连接已关闭。");
                        _activeTurn = null;
                        await CompactContext(token, keepExecuting: canCompact);
                        return;
                    }
                }
                if (method == "error" && args["willRetry"]?.GetValue<bool>() == true)
                {
                    ClearPreview();
                    streamed.Clear();
                    DiagLog.Write("[agent_transport] retrying turn=" + turn);
                    retrying?.Invoke();
                }
                if (preview != null && method == "item/agentMessage/delta" && args["turnId"]?.ToString() == turn
                    && args["itemId"] is JsonValue itemId && itemId.TryGetValue<string>(out var id) && !string.IsNullOrEmpty(id)
                    && args["delta"] is JsonValue value && value.TryGetValue<string>(out var delta) && !string.IsNullOrEmpty(delta))
                {
                    if (delivered.Contains(id)) continue;
                    if (draftId != id)
                    {
                        if (!streamed.Add(id)) continue;
                        ClearPreview();
                        draftId = id;
                    }
                    draft += delta;
                    string visible = AgentConversation.VisiblePreview(draft);
                    if (visible != shown) preview(shown = visible);
                }
                if (method == "item/completed" && args["item"]?["type"]?.ToString() == "agentMessage")
                {
                    string completed = args["item"]?["id"]?.ToString();
                    if (completed == null || !delivered.Add(completed)) continue;
                    if (completed == draftId) ClearPreview();
                    string text = AgentConversation.VisibleText(args["item"]?["text"]?.GetValue<string>());
                    if (text.Length > 0) say(text);
                }
                if (method == "turn/completed" && args["turn"]?["id"]?.ToString() == turn)
                {
                    string status = args["turn"]?["status"]?.ToString();
                    if (status != "completed") throw new InvalidOperationException("Codex 执行结束：" + status + " " + args["turn"]?["error"]?["message"]);
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (hostVerified && !token.IsCancellationRequested)
        {
            ClearPreview();
            DiagLog.Write("[agent_goal_verified] ending active model turn=" + turn);
            await Interrupt(turn);
        }
        catch (OperationCanceledException)
        {
            ClearPreview();
            await Interrupt(turn);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await SuspendGoal("paused", deadline.Token); } catch { }
            throw;
        }
        catch (GoalBudgetExceededException) { throw; }
        catch (CodexDisconnectedException) { CloseConnection(); throw; }
        catch
        {
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            try { await SuspendGoal("blocked", deadline.Token); } catch { }
            Dispose(); throw;
        }
        finally
        {
            ClearPreview();
            if (receive != null)
            {
                receive.Cancel();
                if (verification != null) await verification;
            }
            if (_activeTurn == turn) _activeTurn = null;
        }
    }

    async Task<JsonObject> ReadGoal(CancellationToken token)
    {
        var result = await _rpc.Request("thread/goal/get", new JsonObject { ["threadId"] = _thread }, token);
        lock (_goalGate) _goal = result["goal"] as JsonObject;
        return GoalState;
    }

    async Task<JsonObject> MutateGoal(JsonObject args, CancellationToken token)
    {
        args["threadId"] = _thread;
        var result = await _rpc.Request("thread/goal/set", args, token);
        lock (_goalGate)
        {
            _goal = result["goal"] as JsonObject ?? throw new IOException("Codex未返回goal状态。");
            _goalHistory.Add(new JsonObject { ["status"] = _goal["status"]?.DeepClone(), ["host_tokens_used"] = GoalTokens,
                ["utc"] = DateTime.UtcNow.ToString("O") });
        }
        return GoalState;
    }

    public Task<JsonObject> SuspendGoal(string status, CancellationToken token)
    {
        if (_goal == null || _rpc?.Closed != false) return Task.FromResult(GoalState);
        if (status is not ("paused" or "blocked" or "budgetLimited")) throw new ArgumentException("无效目标停止状态。");
        if (_goal["status"]?.ToString() is "complete" or "budgetLimited" or "usageLimited") return Task.FromResult(GoalState);
        return MutateGoal(new JsonObject { ["status"] = status, ["origin"] = "automatic" }, token);
    }

    public async Task<JsonObject> CompleteGoal(Func<CancellationToken, Task<JsonObject>> verify, CancellationToken token)
    {
        if (_goal == null) return null;
        if (_goal["status"]?.ToString() != "active") return new JsonObject { ["error"] = "goal_not_active", ["goal"] = GoalState };
        var evidence = await verify(token);
        if (evidence?["verified"]?.GetValue<bool>() != true)
            return new JsonObject { ["error"] = "goal_not_verified", ["evidence"] = evidence, ["goal"] = GoalState };
        await MutateGoal(new JsonObject { ["status"] = "complete", ["origin"] = "automatic" }, token);
        return new JsonObject { ["verified"] = true, ["evidence"] = evidence, ["goal"] = GoalState };
    }

    async Task Tool(JsonObject request, JsonArray tools, Func<string, JsonObject, CancellationToken, Task<string>> execute,
        CancellationToken token, AgentModelOutput.TurnState turnState)
    {
        string output;
        string image = null;
        bool success = true;
        try
        {
            string name = request["params"]?["tool"]?.GetValue<string>();
            var schema = tools.FirstOrDefault(t => t["function"]?["name"]?.ToString() == name);
            if (schema == null) throw new InvalidOperationException("未知游戏工具：" + name);
            var args = request["params"]?["arguments"] as JsonObject ?? throw new InvalidOperationException("工具参数必须是对象。");
            foreach (var field in schema["function"]?["parameters"]?["required"]?.AsArray() ?? new JsonArray())
                if (args[field.ToString()] == null) throw new InvalidOperationException("缺少参数：" + field);
            output = await execute(name, args, token);
            try
            {
                var result = JsonNode.Parse(output);
                success = !AgentTools.Rejected(result as JsonObject);
                if (success && AgentImages.ReturnsImage(name)) image = AgentImages.Take(result);
                var projected = AgentModelOutput.Project(name, result, args);
                if (success && name == "get_state" && turnState != null && projected is JsonObject state)
                    projected = turnState.Observe(state, args["fields"] as JsonArray);
                output = projected?.ToJsonString(AgentTools.ModelJson) ?? "null";
            }
            catch (System.Text.Json.JsonException) { }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) { success = false; output = new JsonObject { ["error"] = ex.Message }.ToJsonString(AgentTools.ModelJson); }
        DiagLog.Write($"[agent-model-output] tool={request["params"]?["tool"]} chars={output.Length} success={success}");
        if (MeasureGoal)
            DiagLog.Write("[agent-measure-tool] " + new JsonObject
            {
                ["tool"] = request["params"]?["tool"]?.DeepClone(),
                ["arguments"] = request["params"]?["arguments"]?.DeepClone(),
                ["output"] = output, ["has_image"] = image != null
            }.ToJsonString());
        var content = new JsonArray(new JsonObject { ["type"] = "inputText", ["text"] = output });
        if (image != null) content.Add(new JsonObject { ["type"] = "inputImage", ["imageUrl"] = image });
        await _rpc.Send(new JsonObject { ["id"] = request["id"].DeepClone(), ["result"] = new JsonObject
        {
            ["success"] = success, ["contentItems"] = content
        } }, token);
    }

    async Task Interrupt(string turn)
    {
        if (_rpc == null || turn == null) { Dispose(); return; }
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        try
        {
            await _rpc.Request("turn/interrupt", new JsonObject { ["threadId"] = _thread, ["turnId"] = turn }, timeout.Token);
            while (true)
            {
                var message = await _rpc.Next(timeout.Token);
                if (message["method"]?.ToString() == "thread/tokenUsage/updated"
                    && message["params"]?["threadId"]?.ToString() == _thread
                    && message["params"]?["turnId"]?.ToString() == turn
                    && message["params"]?["tokenUsage"] is JsonObject usage)
                    RecordUsage(usage);
                if (message["method"]?.ToString() == "turn/completed" && message["params"]?["turn"]?["id"]?.ToString() == turn) return;
                if (message["id"] != null) await _rpc.Send(new JsonObject { ["id"] = message["id"].DeepClone(),
                    ["error"] = new JsonObject { ["code"] = -32800, ["message"] = "任务已取消。" } }, timeout.Token);
            }
        }
        catch (InvalidOperationException error) when (error.Message == "Codex: no active turn to interrupt")
        { DiagLog.Write("[agent_interrupt] already_completed turn=" + turn); }
        catch { Dispose(); }
    }

    void CloseConnection()
    {
        _rpc?.Dispose(); _rpc = null;
    }

    public void Dispose()
    {
        CloseConnection();
        _thread = null; _signature = null;
    }
}

public sealed class GoalBudgetExceededException : Exception
{
    public GoalBudgetExceededException() : base("Codex目标已达到token预算，进度保留，未标记完成。") { }
}
