using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace TerraBlind;

public sealed class AgentTaskPlan
{
    readonly List<JsonObject> _steps = new();
    string _goal;
    int _cursor;
    int _progress;
    int _revision;
    int _lastEditRevision;
    bool _dag;
    bool _requireActionPolicy;
    bool _passingChestsOnly;
    bool _requireJointArrival;
    string _beforeHardmode;
    Func<int, string[]> _bossNames;
    public int Cursor => _cursor;
    internal int Revision => _revision;
    internal bool HasDag => _dag;
    internal string CurrentNodeId => _cursor < _steps.Count ? _steps[_cursor]["id"]?.ToString() : null;
    internal string CurrentDescription => _cursor < _steps.Count ? _steps[_cursor]["description"]?.ToString() : null;
    internal string Objective => _goal;
    internal bool RequireJointArrival
    {
        get => _requireJointArrival;
        set
        {
            _requireJointArrival = value;
            bool changed = false;
            foreach (var step in _steps.Where(step => step["status"].ToString() != "completed"))
            {
                var conditions = step["conditions"].AsArray();
                for (int i = 0; i < conditions.Count; i++)
                {
                    var condition = conditions[i].AsObject();
                    if (condition["kind"].ToString() is not ("position" or "biome") || condition.ContainsKey("together") == value) continue;
                    if (value) condition["together"] = true;
                    else condition.Remove("together");
                    step["best_actual"][i] = 0;
                    step.Remove("evidence");
                    changed = true;
                }
            }
            if (changed) _lastEditRevision = ++_revision;
        }
    }
    public int Progress => _progress;
    internal int ExecutionRevision(string id) => (_steps.FirstOrDefault(step => step["id"]?.ToString() == id)?["revisions"] as JsonArray)?.Count ?? 0;
    internal int? NavigationArrivalRadius(string id, int x, int y)
    {
        if (!_dag || id == null) return null;
        var step = _steps.FirstOrDefault(s => s["id"]?.ToString() == id);
        if (step == null || !Ready(step)) return null;
        return step["conditions"].AsArray().Where(condition => condition["kind"]?.ToString() == "position"
            && condition["x"].GetValue<int>() == x && condition["y"].GetValue<int>() == y)
            .Select(condition => (int?)condition["radius"].GetValue<int>()).Min();
    }

    internal int PassingHealthTarget(string owner, Func<JsonObject, int> measure)
    {
        if (!_dag || owner == null) return 0;
        var travel = _steps.FirstOrDefault(step => step["id"].ToString() == owner);
        if (travel == null || !Ready(travel)) return 0;
        var conditions = travel["conditions"].AsArray();
        var health = conditions.FirstOrDefault(condition => condition["kind"].ToString() == "permanent_health");
        if (health != null && BiomeMatches(conditions)) return health["count"].GetValue<int>();
        if (conditions.Any(condition => condition["kind"].ToString() is not ("position" or "biome")) || !BiomeMatches(conditions)) return 0;

        var complete = _steps.Where(step => step["status"].ToString() == "completed").Select(step => step["id"].ToString()).ToHashSet();
        var next = _steps.FirstOrDefault(step => step != travel && step["status"].ToString() != "completed"
            && step["depends_on"].AsArray().All(id => id.ToString() == owner || complete.Contains(id.ToString())));
        if (next == null || !next["depends_on"].AsArray().Any(id => id.ToString() == owner)) return 0;
        var nextConditions = next["conditions"].AsArray();
        return BiomeMatches(nextConditions)
            ? nextConditions.FirstOrDefault(condition => condition["kind"].ToString() == "permanent_health")?["count"].GetValue<int>() ?? 0 : 0;

        bool BiomeMatches(JsonArray checks) => checks.Where(condition => condition["kind"].ToString() == "biome")
            .All(condition => measure(condition.AsObject()) >= condition["count"].GetValue<int>());
    }
    internal bool ReservesItem(int type) => Incomplete && _steps.Any(step =>
        step["conditions"].AsArray().Any(c => c["kind"]?.ToString() == "item" && c["type"]?.GetValue<int>() == type));

    public bool RequiresNodeExecution => _dag && Incomplete;
    public bool Incomplete => _steps.Any(s => s["status"]?.ToString() != "completed");
    static bool PreparationOnly(JsonObject step, bool requireActionPolicy)
        => step["conditions"].AsArray().Count == 0 || AgentScript.PreparationOnly(step["script"].ToString())
            || requireActionPolicy && !AgentScript.ContainsInput(step["script"].ToString());

    static bool NeedsPreparation(JsonObject step, Func<JsonObject, int> measure) => step?["preparation_only"]?.GetValue<bool>() == true
        && !ConditionsMet(step, measure);

    internal static bool ConditionsMet(JsonObject step, Func<JsonObject, int> measure)
        => step["conditions"].AsArray().Count > 0 && step["conditions"].AsArray().All(node =>
        {
            var condition = node.AsObject();
            int baseline = condition["kind"]?.ToString() is "npc_kills" or "chests_looted" ? condition["baseline"].GetValue<int>() : 0;
            return measure(condition) - baseline >= condition["count"].GetValue<int>();
        });

    internal bool NeedsPreparation(string id, Func<JsonObject, int> measure)
        => NeedsPreparation(_steps.FirstOrDefault(step => step["id"]?.ToString() == id), measure);

    internal JsonArray PreparationNodes(string owner, Func<JsonObject, int> measure, bool prefetchFollowing = false)
    {
        var completed = _steps.Where(s => s["status"]?.ToString() == "completed").Select(s => s["id"].ToString()).ToHashSet();
        var next = _steps.Where(s => s["status"]?.ToString() != "completed"
            && (s["id"]?.ToString() == owner
                || s["depends_on"].AsArray().All(d => d?.ToString() == owner || completed.Contains(d.ToString())))).ToArray();
        bool NeedsPlanWork(JsonObject step) => NeedsPreparation(step, measure)
            || _requireActionPolicy && !ConditionsMet(step, measure) && !AgentTools.HasGoalActionPolicy(step);
        var direct = next.Where(NeedsPlanWork);
        if (prefetchFollowing && owner != null)
        {
            var activeFrontier = next.Select(s => s["id"].ToString()).ToHashSet();
            direct = direct.Concat(_steps.Where(s => s["status"]?.ToString() != "completed"
                && !activeFrontier.Contains(s["id"].ToString())
                && s["depends_on"].AsArray().All(d => activeFrontier.Contains(d.ToString()) || completed.Contains(d.ToString()))
                && NeedsPlanWork(s)).Take(1));
        }
        return new JsonArray(direct
            .Select(s => s["id"].DeepClone()).ToArray());
    }

    public void Reset() { _steps.Clear(); _goal = null; _cursor = _progress = 0; _dag = _requireActionPolicy = false; SetObjective(null, null); _lastEditRevision = ++_revision; }

    internal void SetObjective(string objective, Func<int, string[]> bossNames)
    {
        const string chestMention = @"箱|\bchests?\b";
        const string passingChests = @"(?:^|[，。；、,.;!\r\n])\s*(?:顺路开箱|顺路搜刮附近箱子|loot chests along the way)\s*(?=$|[，。；、,.;!\r\n])";
        var regexOptions = System.Text.RegularExpressions.RegexOptions.IgnoreCase;
        _passingChestsOnly = objective != null
            && System.Text.RegularExpressions.Regex.Matches(objective, chestMention, regexOptions).Count == 1
            && System.Text.RegularExpressions.Regex.IsMatch(objective, passingChests, regexOptions);
        var milestone = System.Text.RegularExpressions.Regex.Match(objective ?? "",
            @"肉山|血肉墙|Wall\s*of\s*Flesh|进入困难模式|enter(?:ing)?\s+hardmode", regexOptions);
        _beforeHardmode = milestone.Success ? objective[..milestone.Index] : null;
        _bossNames = bossNames;
    }

    void ValidateProgression(List<JsonObject> steps)
    {
        if (_passingChestsOnly)
        {
            bool ChestCondition(JsonNode condition) => condition["kind"].ToString() == "chests_looted";
            var chestGate = steps.FirstOrDefault(step => step["conditions"].AsArray().Count > 0
                && step["conditions"].AsArray().All(ChestCondition));
            if (chestGate != null)
                throw new InvalidOperationException($"opportunistic_chest_gate: Remove the chests_looted condition in {chestGate["id"]}. Use automatic in-reach chest looting along the primary route. Connect main steps to their actual prerequisites.");
            foreach (var step in steps)
            {
                var conditions = step["conditions"].AsArray();
                for (int i = conditions.Count - 1; i >= 0; i--)
                {
                    if (!ChestCondition(conditions[i])) continue;
                    conditions.RemoveAt(i);
                    step["best_actual"].AsArray().RemoveAt(i);
                }
            }
        }
        if (_beforeHardmode == null || _bossNames == null) return;
        var byId = steps.ToDictionary(step => step["id"].ToString());
        var gates = steps.Where(step => step["conditions"].AsArray().Any(condition =>
            condition["kind"].ToString() == "npc_kills" && condition["type"].GetValue<int>() == Terraria.ID.NPCID.WallofFlesh))
            .Select(step => step["id"].ToString()).ToHashSet();
        if (gates.Count == 0) return;
        foreach (var step in steps)
        {
            foreach (var condition in step["conditions"].AsArray().Where(c => c["kind"].ToString() == "npc_kills"))
            {
                int type = condition["type"].GetValue<int>();
                if (type == Terraria.ID.NPCID.WallofFlesh) continue;
                var names = _bossNames(type);
                if (names != null && names.Length > 0 && !names.Any(name => !string.IsNullOrWhiteSpace(name)
                    && _beforeHardmode.Contains(name, StringComparison.OrdinalIgnoreCase)) && !FollowsHardmode(step))
                    throw new InvalidOperationException($"unrequested_boss_prerequisite: {step["id"]} ({names[0]}) must follow Wall of Flesh when the player's objective does not request it before Hardmode.");
            }
        }
        bool FollowsHardmode(JsonObject step)
        {
            var found = new HashSet<string>();
            var required = new Stack<string>(step["depends_on"].AsArray().Select(dependency => dependency.ToString()));
            while (required.TryPop(out string id))
            {
                if (gates.Contains(id)) return true;
                if (found.Add(id))
                    foreach (var dependency in byId[id]["depends_on"].AsArray()) required.Push(dependency.ToString());
            }
            return false;
        }
    }

    public JsonObject Create(JsonObject args, Func<JsonObject, int> measure)
        => Create(args, measure, requireActionPolicy: false);

    internal JsonObject Create(JsonObject args, Func<JsonObject, int> measure, bool requireActionPolicy)
    {
        if (Incomplete && args["replace"]?.GetValue<bool>() != true)
            throw new InvalidOperationException("已有未完成计划；继续当前步骤，或明确 replace=true。旧计划替换后不可恢复。");
        string goal = args["goal"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(goal) || args["steps"] is not JsonArray steps || steps.Count == 0 || steps.Count > 20)
            throw new InvalidOperationException("计划需要 goal 和 1..20 个步骤。");
        bool dag = args["mode"]?.ToString() == "dag";
        var parsed = ParseSteps(steps, dag, measure, requireActionPolicy);
        ValidateDependencies(parsed);
        if (dag) ValidateProgression(parsed);
        if (requireActionPolicy && !parsed.Any(step => step["depends_on"].AsArray().Count == 0
            && step["preparation_only"]?.GetValue<bool>() == false))
            throw new ArgumentException("action_handoff_required: 至少提交一个有实际验收条件和可执行脚本的根节点。");
        _steps.Clear(); _steps.AddRange(parsed); _goal = goal; _cursor = _progress = 0;
        _dag = dag;
        _requireActionPolicy = requireActionPolicy;
        SelectReady();
        _lastEditRevision = ++_revision;
        return Snapshot();
    }

    internal void RestoreDag(JsonObject checkpoint, Func<JsonObject, int> measure)
    {
        var restored = new AgentTaskPlan { RequireJointArrival = RequireJointArrival || checkpoint["joint_arrival_required"]?.GetValue<bool>() == true };
        restored.Create(checkpoint, measure);
        foreach (var saved in checkpoint["steps"].AsArray())
        {
            if (saved["status"]?.ToString() != "completed" || saved["evidence"] is not JsonArray evidence
                || evidence.Count == 0 || evidence.Count != saved["conditions"].AsArray().Count
                || evidence.Any(item => item?["met"]?.GetValue<bool>() != true)) continue;
            var step = restored._steps.First(node => node["id"].ToString() == saved["id"].ToString());
            step["status"] = "completed";
            step["evidence"] = evidence.DeepClone();
        }
        foreach (var step in restored._steps.Where(step => step["status"]?.ToString() == "active"))
            step["status"] = "pending";
        _steps.Clear();
        _steps.AddRange(restored._steps);
        _requireJointArrival = restored.RequireJointArrival;
        _goal = restored._goal;
        _dag = _requireActionPolicy = true;
        foreach (var step in _steps) step["preparation_only"] = PreparationOnly(step, true);
        _progress = 0;
        SelectReady();
        _lastEditRevision = ++_revision;
    }

    List<JsonObject> ParseSteps(JsonArray steps, bool dag, Func<JsonObject, int> measure, bool requireActionPolicy)
    {
        var parsed = new List<JsonObject>();
        var ids = new HashSet<string>();
        foreach (var node in steps)
        {
            var step = node as JsonObject ?? throw new InvalidOperationException("步骤必须是对象。");
            string id = step["id"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(id) || !ids.Add(id) || string.IsNullOrWhiteSpace(step["description"]?.GetValue<string>()))
                throw new InvalidOperationException("步骤需要唯一 id 和 description。");
            var copy = new JsonObject { ["id"] = id, ["description"] = step["description"].DeepClone(),
                ["status"] = "pending", ["conditions"] = new JsonArray(), ["best_actual"] = new JsonArray() };
            if (dag && step["depends_on"] != null && step["depends_on"] is not JsonArray)
                throw new InvalidOperationException($"DAG节点{id}的depends_on必须为数组。");
            var dependencies = step["depends_on"] as JsonArray ?? new JsonArray();
            if (step["conditions"] != null && step["conditions"] is not JsonArray)
                throw new InvalidOperationException($"节点{id}的conditions必须为数组。");
            var conditions = step["conditions"] as JsonArray ?? new JsonArray();
            if (conditions.Count == 0 && (!dag || dependencies.Count == 0))
                throw new InvalidOperationException($"节点{id}需要可验收的conditions；仅后续DAG节点允许先留空。");
            string script = step["script"]?.GetValue<string>();
            if (dag && string.IsNullOrWhiteSpace(script))
            {
                if (dependencies.Count == 0 && !requireActionPolicy)
                    throw new InvalidOperationException($"DAG根节点{id}需要可执行script。");
                script = "return {status:'yield',next:'prepare_node_script'};";
            }
            copy["depends_on"] = dag ? dependencies.DeepClone()
                : new JsonArray(parsed.Count == 0 ? Array.Empty<JsonNode>() : new[] { JsonValue.Create(parsed[^1]["id"].ToString()) });
            if (dag)
            {
                copy["script"] = script;
                if (step["on_failure"] != null) copy["on_failure"] = step["on_failure"].GetValue<string>();
                copy["workflow"] = "dag-" + Guid.NewGuid().ToString("N");
            }
            foreach (var condition in conditions)
            {
                var check = condition as JsonObject ?? throw new InvalidOperationException("条件必须是对象。");
                string kind = check["kind"]?.GetValue<string>();
                if (kind is not ("permanent_health" or "position" or "biome" or "tiles" or "housing" or "item" or "equipped" or "npc_kills" or "npc_alive" or "chests_looted") || check["count"]?.GetValue<int>() is not > 0
                    || kind is not ("permanent_health" or "position" or "biome" or "tiles" or "housing" or "chests_looted") && check["type"]?.GetValue<int>() is not > 0)
                    throw new InvalidOperationException("条件支持 permanent_health、position、biome、tiles、housing、item、equipped、npc_kills、npc_alive、chests_looted；count及物品/NPC的type必须为正数。");
                var verified = new JsonObject { ["kind"] = kind, ["count"] = check["count"].DeepClone() };
                if (kind is "position" or "biome" && (RequireJointArrival || check["together"]?.GetValue<bool>() == true))
                    verified["together"] = true;
                if (kind == "chests_looted" && check["initially_locked"] != null)
                    verified["initially_locked"] = check["initially_locked"].GetValue<bool>();
                if (kind is "position" or "housing")
                {
                    int radius = check["radius"]?.GetValue<int>() ?? (kind == "housing" ? 60 : 2);
                    if (kind == "position" && check["count"].GetValue<int>() != 1 || check["x"]?.GetValue<int>() is not >= 0
                        || check["y"]?.GetValue<int>() is not >= 0 || radius is < 1 or > 60)
                        throw new InvalidOperationException($"{kind}需要非负格坐标x/y和1..60格radius；position的count为1。");
                    verified["x"] = check["x"].DeepClone();
                    verified["y"] = check["y"].DeepClone();
                    verified["radius"] = radius;
                }
                else if (kind == "biome")
                {
                    string depth = check["depth"]?.ToString() ?? "any";
                    if (check["count"].GetValue<int>() != 1 || string.IsNullOrWhiteSpace(check["name"]?.ToString())
                        || depth is not ("any" or "sky" or "surface" or "below_surface" or "underground" or "cavern" or "underworld"))
                        throw new InvalidOperationException("biome需要count=1、name及合法depth。");
                    verified["name"] = check["name"].DeepClone();
                    verified["depth"] = depth;
                }
                else if (kind == "tiles")
                {
                    if (check["type"]?.GetValue<int>() is not >= -1 || check["x"]?.GetValue<int>() is not >= 0
                        || check["y"]?.GetValue<int>() is not >= 0 || check["width"]?.GetValue<int>() is not > 0
                        || check["height"]?.GetValue<int>() is not > 0
                        || (long)check["width"].GetValue<int>() * check["height"].GetValue<int>() is not (> 0 and <= 4096)
                        || check["count"].GetValue<int>() != (long)check["width"].GetValue<int>() * check["height"].GetValue<int>())
                        throw new InvalidOperationException("tiles需要非负x/y、正数width/height、面积<=4096、count=面积；type为方块编号，-1表示空格。");
                    foreach (string field in new[] { "x", "y", "width", "height", "type" }) verified[field] = check[field].DeepClone();
                }
                else if (kind is not ("permanent_health" or "chests_looted")) verified["type"] = check["type"].DeepClone();
                int value = measure(verified);
                if (kind is "npc_kills" or "chests_looted") verified["baseline"] = value;
                copy["conditions"].AsArray().Add(verified);
                copy["best_actual"].AsArray().Add(Math.Min(kind is "npc_kills" or "chests_looted" ? 0 : value, check["count"].GetValue<int>()));
            }
            if (dag) copy["preparation_only"] = PreparationOnly(copy, requireActionPolicy);
            parsed.Add(copy);
        }
        return parsed;
    }

    static void ValidateDependencies(List<JsonObject> steps)
    {
        var byId = steps.ToDictionary(s => s["id"].GetValue<string>());
        var visiting = new HashSet<string>();
        var visited = new HashSet<string>();
        void Visit(string id)
        {
            if (visited.Contains(id)) return;
            if (!visiting.Add(id)) throw new InvalidOperationException("任务依赖存在环。");
            var seen = new HashSet<string>();
            foreach (var dependency in byId[id]["depends_on"].AsArray())
            {
                string parent = dependency?.GetValue<string>();
                if (parent == null || !byId.ContainsKey(parent) || !seen.Add(parent))
                    throw new InvalidOperationException("依赖必须引用存在且不重复的节点。");
                Visit(parent);
            }
            visiting.Remove(id); visited.Add(id);
        }
        foreach (string id in byId.Keys) Visit(id);
    }

    bool Ready(JsonObject step) => step["status"]?.ToString() != "completed"
        && step["depends_on"].AsArray().All(id => _steps.Any(s => s["id"]?.ToString() == id.ToString()
            && s["status"]?.ToString() == "completed"));

    void SelectReady()
    {
        _cursor = _steps.FindIndex(Ready);
        if (_cursor < 0) _cursor = _steps.Count;
        else if (_steps[_cursor]["status"]?.ToString() == "pending") _steps[_cursor]["status"] = "active";
    }

    public JsonObject Select(string id)
    {
        int index = _steps.FindIndex(s => s["id"]?.ToString() == id);
        if (index < 0 || !Ready(_steps[index])) throw new InvalidOperationException("节点不存在、已完成或前置尚未验收。");
        if (index == _cursor && _steps[index]["status"]?.ToString() == "active") return Snapshot();
        if (Incomplete && _steps[_cursor]["status"]?.ToString() == "active") _steps[_cursor]["status"] = "pending";
        _cursor = index;
        if (_steps[index]["status"]?.ToString() == "pending") _steps[index]["status"] = "active";
        _revision++;
        return Snapshot();
    }

    public JsonObject Script(string id)
    {
        var step = _steps.FirstOrDefault(s => s["id"]?.ToString() == id);
        if (!_dag || step == null || !Ready(step)) throw new InvalidOperationException("需要前置已验收的DAG节点。");
        if (step["conditions"].AsArray().Count == 0) throw new InvalidOperationException("先补齐DAG草稿的验收条件。");
        return new JsonObject { ["code"] = step["script"].DeepClone(), ["workflow"] = step["workflow"].DeepClone() };
    }

    void CheckEditRevision(JsonObject args)
    {
        if (args["expected_revision"] is not JsonValue value || !value.TryGetValue<int>(out int expected)
            || expected < _lastEditRevision || expected > _revision)
            throw new InvalidOperationException($"计划内容已改变或版本无效。当前 task_plan.revision={_revision}，请核对后再提交。");
    }

    public JsonObject Revise(JsonObject args, Func<JsonObject, int> measure)
    {
        if (!_dag || !Incomplete) throw new InvalidOperationException("需要未完成的DAG计划。");
        CheckEditRevision(args);
        string reason = args["reason"]?.GetValue<string>();
        var changes = args["nodes"] as JsonArray ?? new JsonArray();
        var additions = args["add_nodes"] as JsonArray ?? new JsonArray();
        if (string.IsNullOrWhiteSpace(reason) || changes.Count + additions.Count == 0 || additions.Count + _steps.Count > 20)
            throw new ArgumentException("需要reason及nodes/add_nodes；计划总节点数不能超过20。");
        var revised = _steps.Select(s => (JsonObject)s.DeepClone()).ToList();
        var added = ParseSteps(additions, true, measure, _requireActionPolicy);
        if (added.Any(a => revised.Any(s => s["id"]?.ToString() == a["id"]?.ToString())))
            throw new InvalidOperationException("新增节点id已存在；修改已有节点请用nodes。");
        foreach (var step in added)
        {
            step["added_reason"] = reason;
            step["added_revision"] = _revision;
        }
        var seen = new HashSet<string>();
        var layoutEdits = new List<string>();
        foreach (var change in changes)
        {
            string id = change["id"]?.GetValue<string>();
            var step = revised.FirstOrDefault(s => s["id"]?.ToString() == id);
            if (step == null || !seen.Add(id) || step["status"]?.ToString() == "completed")
                throw new InvalidOperationException("只能修改已有未完成节点，不得重复修改。");
            if (change["script"] == null && change["depends_on"] == null && change["on_failure"] == null && change["conditions"] == null)
                throw new ArgumentException("需要script、depends_on、on_failure或草稿conditions修改。");
            if (change["script"] != null)
            {
                if (string.IsNullOrWhiteSpace(change["script"].GetValue<string>())) throw new ArgumentException("script不能为空。");
                step["script"] = change["script"].DeepClone();
            }
            if (change["on_failure"] != null) step["on_failure"] = change["on_failure"].GetValue<string>();
            if (change["depends_on"] != null)
                step["depends_on"] = (change["depends_on"] as JsonArray ?? throw new ArgumentException("depends_on需要数组。")).DeepClone();
            if (change["conditions"] != null)
            {
                if (change["conditions"] is not JsonArray { Count: > 0 } conditions)
                    throw new ArgumentException("conditions需要非空数组。");
                var previous = step["conditions"].AsArray();
                if (previous.Count > 0)
                {
                    if (previous.Count != conditions.Count || !previous.Zip(conditions).All(pair =>
                        pair.First["kind"]?.ToString() == "tiles" && pair.Second?["kind"]?.ToString() == "tiles"
                        && JsonNode.DeepEquals(pair.First["type"], pair.Second["type"])))
                        throw new ArgumentException("现有conditions仅允许修正中间施工布局，保留条件数量和方块类型。");
                    layoutEdits.Add(id);
                }
                var draft = step.DeepClone().AsObject();
                draft["conditions"] = change["conditions"].DeepClone();
                var prepared = ParseSteps(new JsonArray(draft), true, measure, _requireActionPolicy)[0];
                step["conditions"] = prepared["conditions"].DeepClone();
                step["best_actual"] = prepared["best_actual"].DeepClone();
                step.Remove("evidence");
            }
            if (step["conditions"].AsArray().Count == 0 && step["depends_on"].AsArray().Count == 0)
                throw new InvalidOperationException($"节点{id}成为根节点前需要可验收的conditions。");
            step["preparation_only"] = PreparationOnly(step, _requireActionPolicy);
            var history = step["revisions"] as JsonArray;
            if (history == null) step["revisions"] = history = new JsonArray();
            history.Add(new JsonObject { ["reason"] = reason, ["revision"] = _revision,
                ["before_script"] = _steps.First(s => s["id"]?.ToString() == id)["script"].DeepClone(),
                ["before_on_failure"] = _steps.First(s => s["id"]?.ToString() == id)["on_failure"]?.DeepClone(),
                ["before_dependencies"] = _steps.First(s => s["id"]?.ToString() == id)["depends_on"].DeepClone() });
            if (layoutEdits.Contains(id))
                history[^1]["before_conditions"] = _steps.First(s => s["id"]?.ToString() == id)["conditions"].DeepClone();
        }
        revised.AddRange(added);
        ValidateDependencies(revised);
        foreach (string id in layoutEdits)
            if (!HasDependent(_steps, id) || !HasDependent(revised, id))
                throw new InvalidOperationException("终点施工验收条件必须保留。");
        ValidateProgression(revised);
        _steps.Clear(); _steps.AddRange(revised);
        if (!Ready(_steps[_cursor]))
        {
            if (_steps[_cursor]["status"]?.ToString() == "active") _steps[_cursor]["status"] = "pending";
            SelectReady();
        }
        _lastEditRevision = ++_revision;
        return Snapshot();

        static bool HasDependent(List<JsonObject> steps, string id)
            => steps.Any(step => step["depends_on"].AsArray().Any(dependency => dependency.ToString() == id));
    }

    public JsonObject Patch(JsonObject args, Func<JsonObject, int> measure)
    {
        if (!Incomplete) throw new InvalidOperationException("需要未完成的计划。");
        CheckEditRevision(args);
        string reason = args["reason"]?.GetValue<string>();
        if (string.IsNullOrWhiteSpace(reason) || args["changes"] is not JsonArray changes || changes.Count is < 1 or > 32)
            throw new ArgumentException("修正需要reason与1..32项changes。");
        var edits = new List<(JsonObject Step, int Index, JsonObject Before, JsonObject After, int Actual)>();
        var seen = new HashSet<string>();
        foreach (var node in changes)
        {
            string id = node["step"]?.GetValue<string>();
            int index = node["condition"]?.GetValue<int>() ?? -1;
            var step = _steps.FirstOrDefault(s => s["id"]?.ToString() == id);
            if (step == null || step["status"]?.ToString() == "completed" || !seen.Add(id + ":" + index)
                || index < 0 || index >= step["conditions"].AsArray().Count)
                throw new InvalidOperationException("只能修正未完成步骤的有效且不重复条件。");
            var before = step["conditions"][index].AsObject();
            var after = (JsonObject)before.DeepClone();
            if (_dag && before["kind"]?.ToString() == "position")
            {
                int x = node["x"]?.GetValue<int>() ?? -1, y = node["y"]?.GetValue<int>() ?? -1;
                if (!_steps.Any(s => s["depends_on"].AsArray().Any(d => d.ToString() == id))
                    || before["x"]?.GetValue<int>() != node["expected_x"]?.GetValue<int>()
                    || before["y"]?.GetValue<int>() != node["expected_y"]?.GetValue<int>()
                    || x < 0 || y < 0 || x == before["x"].GetValue<int>() && y == before["y"].GetValue<int>())
                    throw new InvalidOperationException("中间路点修正需要原expected_x/y及新的x/y；末端位置要求保持原样。");
                after["x"] = x; after["y"] = y;
            }
            else
            {
                int type = node["type"]?.GetValue<int>() ?? 0;
                if (before["kind"]?.ToString() is not ("item" or "equipped" or "npc_alive") || type <= 0
                    || before["type"]?.GetValue<int>() != node["expected_type"]?.GetValue<int>() || before["type"].GetValue<int>() == type)
                    throw new InvalidOperationException("仅允许纠正item/equipped/npc_alive的type或中间位置路点；数量和击杀基线保持原样。");
                after["type"] = type;
            }
            edits.Add((step, index, (JsonObject)before.DeepClone(), after, measure(after)));
        }
        foreach (var edit in edits)
        {
            edit.Step["conditions"][edit.Index] = edit.After;
            edit.Step["best_actual"][edit.Index] = Math.Min(edit.Actual, edit.After["count"].GetValue<int>());
            edit.Step.Remove("evidence");
            var history = edit.Step["condition_corrections"] as JsonArray;
            if (history == null) edit.Step["condition_corrections"] = history = new JsonArray();
            history.Add(new JsonObject { ["before"] = edit.Before, ["after"] = edit.After.DeepClone(), ["reason"] = reason });
        }
        _lastEditRevision = ++_revision;
        var result = Snapshot(); result["corrected"] = true; result["verified"] = false;
        return result;
    }

    public void Observe(Func<JsonObject, int> measure)
    {
        foreach (var step in _steps.Where(Ready))
        {
            var conditions = step["conditions"].AsArray();
            var best = step["best_actual"].AsArray();
            for (int i = 0; i < conditions.Count; i++)
            {
                var condition = conditions[i].AsObject();
                int actual = measure(condition) - (condition["kind"]?.ToString() is "npc_kills" or "chests_looted" ? condition["baseline"].GetValue<int>() : 0);
                int capped = Math.Min(actual, condition["count"].GetValue<int>());
                if (capped <= best[i].GetValue<int>()) continue;
                best[i] = capped;
                _progress++;
            }
        }
    }

    public JsonObject Advance(string id, Func<JsonObject, int> measure, bool preparingHandoff = false)
    {
        var step = _steps.FirstOrDefault(s => s["id"]?.ToString() == id);
        if (step == null || !Ready(step))
            throw new InvalidOperationException("只能验证前置已完成的未完成节点。");
        Observe(measure);
        bool passed = VerifyStep(step, measure);
        if (preparingHandoff && _dag && passed)
        {
            while (Incomplete && _steps[_cursor] is { } next
                && next["depends_on"].AsArray().Any(parent => parent.ToString() == step["id"].ToString())
                && next["conditions"].AsArray().All(c => c["kind"].ToString() == "chests_looted")
                && AgentScript.PreparationOnly(next["script"].ToString(), out bool usesPrograms, "collect_treasure") && !usesPrograms)
            {
                Observe(measure);
                if (!VerifyStep(next, measure)) break;
                step = next;
            }
        }
        var result = Snapshot();
        result["verified"] = passed;
        return result;
    }

    bool VerifyStep(JsonObject step, Func<JsonObject, int> measure)
    {
        var evidence = new JsonArray();
        bool passed = step["conditions"].AsArray().Count > 0;
        foreach (var node in step["conditions"].AsArray())
        {
            var condition = node.AsObject();
            int actual = measure(condition) - (condition["kind"]?.GetValue<string>() is "npc_kills" or "chests_looted"
                ? condition["baseline"].GetValue<int>() : 0);
            bool met = actual >= condition["count"].GetValue<int>();
            passed &= met;
            evidence.Add(new JsonObject { ["condition"] = condition.DeepClone(), ["actual"] = actual, ["met"] = met });
        }
        step["evidence"] = evidence;
        if (passed)
        {
            step["status"] = "completed";
            _progress++;
            if (_steps[_cursor] == step) SelectReady();
            _revision++;
        }
        return passed;
    }

    public void Record(string tool, string output, bool action = false, string nodeId = null)
    {
        if (!Incomplete) return;
        var step = nodeId == null ? (_dag ? null : _steps[_cursor])
            : _steps.FirstOrDefault(s => s["id"]?.ToString() == nodeId && s["status"]?.ToString() != "completed");
        if (step == null) return;
        JsonObject facts = null;
        try
        {
            if (JsonNode.Parse(output) is JsonObject result)
            {
                facts = result;
                result.Remove("task_plan");
                output = result.ToJsonString();
            }
        }
        catch (System.Text.Json.JsonException) { }
        step["last_action"] = new JsonObject
        {
            ["tool"] = tool, ["result"] = output.Length <= 6000 ? output : output[..6000],
            ["utc"] = DateTime.UtcNow.ToString("O")
        };
        bool failed = facts != null && (facts["empty"]?.ToString() == "true" || action &&
            (facts["error"] != null || facts["ok"]?.ToString() == "false" || facts["accepted"]?.ToString() == "false"
             || facts["done"]?.ToString() == "false" || facts["status"]?.ToString() is "failed" or "stopped_short"
             || facts["outcome"]?.ToString() is "timeout" or "no_progress" or "stalled" or "unbreakable" or "out_of_reach"
                 or "no_tiles" or "stuck" or "partial" or "not_placed" or "interrupted_by_death"));
        if (failed) step["blocking_evidence"] = step["last_action"].DeepClone();
        else if (facts != null && facts["error"] == null && (action || step["blocking_evidence"]?["tool"]?.ToString() == tool))
        {
            if (step["status"]?.ToString() == "blocked")
            {
                step["previous_failure"] = new JsonObject { ["reason"] = step["failure"]?.DeepClone(),
                    ["evidence"] = step["blocking_evidence"]?.DeepClone() };
                step.Remove("failure");
                step["status"] = _steps[_cursor] == step ? "active" : "pending";
            }
            step.Remove("blocking_evidence");
        }
    }

    public JsonObject Block(string id, string reason)
    {
        if (!Incomplete || _steps[_cursor]["id"]?.GetValue<string>() != id || string.IsNullOrWhiteSpace(reason))
            throw new InvalidOperationException("阻塞报告需要当前步骤 id 和实际原因。");
        if (_steps[_cursor]["blocking_evidence"] == null)
            throw new InvalidOperationException("尚无实际阻塞证据。成功查询到候选或查询名称拼错不等于无法执行；先尝试可用动作、修正参数或向玩家询问缺失决策。");
        _steps[_cursor]["status"] = "blocked";
        _steps[_cursor]["failure"] = reason;
        return Snapshot();
    }

    public JsonObject VerifyFinal(Func<JsonObject, int> measure)
    {
        var evidence = new JsonArray();
        bool passed = _steps.Count > 0 && !Incomplete;
        foreach (var terminal in _steps.Where(s => !_steps.Any(other => other["depends_on"].AsArray()
            .Any(id => id.ToString() == s["id"].ToString()))))
            foreach (var node in terminal["conditions"].AsArray())
            {
                var condition = node.AsObject();
                int actual = measure(condition) - (condition["kind"]?.ToString() is "npc_kills" or "chests_looted" ? condition["baseline"].GetValue<int>() : 0);
                bool met = actual >= condition["count"].GetValue<int>();
                passed &= met;
                evidence.Add(new JsonObject { ["step"] = terminal["id"].DeepClone(),
                    ["condition"] = condition.DeepClone(), ["actual"] = actual, ["met"] = met });
            }
        return new JsonObject { ["verified"] = passed,
            ["reason"] = _steps.Count == 0 ? "plan_required" : Incomplete ? "steps_pending" : passed ? "verified" : "final_conditions_changed",
            ["plan"] = Snapshot(), ["final_evidence"] = evidence };
    }

    public JsonObject Summary()
    {
        var result = Snapshot();
        foreach (var step in result["steps"].AsArray().OfType<JsonObject>())
        {
            step.Remove("last_action"); step.Remove("previous_failure");
            step["on_failure_present"] = !string.IsNullOrWhiteSpace(step["on_failure"]?.ToString());
            step.Remove("on_failure");
            if (step["revisions"] is JsonArray revisions)
            {
                step["revision_count"] = revisions.Count;
                step.Remove("revisions");
            }
            if (step["blocking_evidence"] is JsonObject evidence)
            {
                string text = evidence["result"]?.ToString() ?? "";
                step["blocking_evidence"] = new JsonObject { ["tool"] = evidence["tool"]?.DeepClone(),
                    ["utc"] = evidence["utc"]?.DeepClone(), ["result_excerpt"] = text[..Math.Min(512, text.Length)] };
            }
        }
        return result;
    }

    public JsonObject Snapshot() => new()
    {
        ["goal"] = _goal, ["status"] = _steps.Count == 0 ? "none" : Incomplete ? _steps[_cursor]["status"]?.DeepClone() : JsonValue.Create("completed"),
        ["cursor"] = _cursor, ["progress_revision"] = _progress, ["revision"] = _revision,
        ["mode"] = _dag ? "dag" : "sequential",
        ["joint_arrival_required"] = RequireJointArrival,
        ["ready_steps"] = new JsonArray(_steps.Where(Ready).Select(s => s["id"].DeepClone()).ToArray()),
        ["current_step"] = Incomplete ? _steps[_cursor]["id"]?.DeepClone() : null,
        ["steps"] = new JsonArray(_steps.Select(step => step.DeepClone()).ToArray())
    };
}
