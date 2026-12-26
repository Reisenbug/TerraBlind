using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Jint;

namespace TerraBlind;

public static class AgentScript
{
    sealed class ScriptCancellation(CancellationToken token) : Constraint
    {
        public override bool IsAmortizable => true;
        public override void Check() => token.ThrowIfCancellationRequested();
        public override void Reset() { }
    }

    internal static readonly AsyncLocal<string> CurrentIntent = new();
    sealed class IntentDisplay
    {
        public JsonObject Status;
    }

    static readonly HostedAgentState<IntentDisplay> intentDisplays = new();
    public static JsonObject IntentStatus => IntentStatusFor(HostedAgentContext.Actor);

    internal static JsonObject IntentStatusFor(Terraria.Player actor)
    {
        var display = intentDisplays.For(actor);
        lock (display) return display.Status?.DeepClone().AsObject();
    }

    internal static void ResetIntents()
    {
        var display = intentDisplays.Current;
        lock (display) display.Status = null;
    }

    const string IntentRuntime = """
        let intentLoopActive=false;
        const intents=options=>{
          if(intentLoopActive||handling) throw new Error('intents must run once in the main script');
          if(typeof options.observe!=='function'||typeof options.candidates!=='function'||typeof options.done!=='function')
            throw new Error('intents needs observe, candidates and done callbacks');
          const limit=options.max_actions??8;
          if(!Number.isInteger(limit)||limit<1||limit>32) throw new Error('max_actions needs 1..32');
          const context=options.context??intentMemory.decision_context??'intents:'+Date.now();
          const sameDecision=context===intentMemory.decision_context;
          const maxAge=options.max_age_ms??1500;
          const blocked=new Map((intentMemory.blocked??[]).map(c=>[c.id,c]));
          const completed=new Map((intentMemory.completed??[]).map(c=>[c.id,c]));
          let current=null,prepared=sameDecision?intentMemory.prepared??null:null,preparedAt=intentMemory.prepared_at_ms??0;
          let preparedByModel=sameDecision&&intentMemory.prepared_by_model===true,currentByModel=false;
          let scene=null,pool=[],lastRequest=sameDecision?intentMemory.last_request??null:null,feedback=null,count=0,finished=false,terminal='continue';
          let verifiedActions=intentMemory.verified_actions??0;
          const key=c=>stringify([c.id,c.version??0]);
          const describe=c=>c?{id:c.id,version:c.version??0,description:c.description}:null;
          const publish=status=>setIntent(stringify({status,current:describe(current),prepared:describe(prepared),
            current_by_model:current!==null&&currentByModel,prepared_by_model:prepared!==null&&preparedByModel,
            decision_context:context,last_request:lastRequest,prepared_at_ms:prepared?preparedAt:null,
            candidates:pool.map(describe),feedback,actions:count,verified_actions:verifiedActions,
            completed:[...completed.values()],blocked:[...blocked.values()]}),false);
          const read=fn=>{setIntent('',true);try{return fn();}finally{setIntent('',false);}};
          const refresh=()=>read(()=>{
            scene=options.observe();
            finished=options.done(scene)===true;
            const available=finished?[]:options.candidates(scene);
            if(!Array.isArray(available)||available.length>16) throw new Error('intents candidates needs up to 16 entries');
            const ids=new Set();
            for(const c of available){
              if(typeof c.id!=='string'||!c.id.length||ids.has(c.id)||typeof c.description!=='string'
                ||typeof c.run!=='function'||typeof c.verify!=='function')
                throw new Error('each intent needs a unique id, description, run and verify');
              ids.add(c.id);
            }
            pool=available.filter(c=>key(blocked.get(c.id)??{})!==key(c)&&key(completed.get(c.id)??{})!==key(c));
            if(prepared){
              const age=Date.now()-preparedAt;
              prepared=age>=0&&age<=maxAge?pool.find(c=>key(c)===key(prepared))??null:null;
            }
          });
          const choose=()=>{
            if(finished||!pool.length){prepared=null;return;}
            if(pool.length===1){prepared=pool[0];preparedByModel=false;preparedAt=Date.now();return;}
            const r=tool('jev_judge',{channel:'local_intents',context,interval_ms:options.interval_ms??500,
              max_age_ms:maxAge,state:{instruction:options.instruction??'',scene,current:describe(current),feedback,
                candidates:pool.map(c=>({...describe(c),evidence:c.evidence,detour:c.detour===true}))},
              questions:{response:{type:'choice',instructions:'Which available local intention best advances the instruction in this scene? Consider useful progress, threats, effort and the current intention. A detour returns to the current action.',
                criteria:Object.fromEntries(pool.map(c=>[c.id,c.description]))}}});
            if(r.status==='pending'||r.request_id===lastRequest) return;
            lastRequest=r.request_id;
            if(r.status!=='ready'){feedback={error:r.result?.error??'decision_unavailable'};return;}
            const age=r.request_age_ms??0;
            if(!(age>=0&&age<=maxAge)) return;
            const id=r.result.answers.response.choice;
            const sampled=r.input_state.candidates.find(c=>c.id===id);
            prepared=sampled?pool.find(c=>key(c)===key(sampled))??null:null;
            preparedByModel=prepared!==null;
            preparedAt=Date.now()-age;
          };
          const execute=c=>{
            const before=scene;
            currentByModel=preparedByModel&&prepared!==null&&key(prepared)===key(c);
            if(prepared&&key(prepared)===key(c)) prepared=null;
            current=c;count++;publish('executing');
            const result=c.run(before);
            refresh();
            const verified=read(()=>c.verify(result,before,scene))===true;
            feedback={...describe(c),verified,by_model:currentByModel,action_index:count,error:result?.error,outcome:result?.outcome};
            if(verified){completed.set(c.id,describe(c));verifiedActions++;}else blocked.set(c.id,feedback);
            publish(verified?'verified':'blocked');
          };
          intentLoopActive=true;
          on('tick',()=>{
            if(!intentLoopActive||!current) return {handled:true};
            refresh();choose();publish('executing');
            if(count<limit&&prepared?.detour&&key(prepared)!==key(current)){
              const parent=current,parentByModel=currentByModel,detour=prepared;
              execute(detour);current=parent;currentByModel=parentByModel;publish('executing');
            }
            return {handled:true};
          },{append:true});
          try{
            while(count<limit){
              refresh();
              if(finished){current=null;terminal='completed';return {status:'completed',actions:count,completed:[...completed.values()],blocked:[...blocked.values()]};}
              choose();
              const next=prepared??pool.find(c=>c.baseline===true);
              if(!next){current=null;terminal='needs_review';return {status:'needs_review',error:pool.length?'no_prepared_baseline':'no_executable_intent',
                actions:count,completed:[...completed.values()],blocked:[...blocked.values()]};}
              execute(next);current=null;
            }
            refresh();terminal=finished?'completed':'continue';
            return {status:terminal,reason:finished?undefined:'intent_segment_complete',actions:count,completed:[...completed.values()],blocked:[...blocked.values()]};
          }finally{intentLoopActive=false;current=null;publish(terminal);}
        };
        """;

    internal static readonly AsyncLocal<Reactions> CurrentReactions = new();
    internal static readonly AsyncLocal<CancellationToken> ReactionCancellation = new();

    internal sealed class Reactions
    {
        sealed record Request(JsonObject Event, TaskCompletionSource<JsonObject> Completion, ExecutionContext Context, CancellationToken Token);
        readonly object gate = new();
        readonly Dictionary<string, Func<JsonObject, JsonObject>> handlers = new();
        readonly HashSet<string> policyOverrides = new();
        readonly Queue<Request> requests = new();
        TaskCompletionSource<bool> signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        bool servicing;
        Action retired;
        public bool Active { get; private set; } = true;
        public bool Handling { get; set; }
        internal bool MeasuringMotion { get; set; }
        internal JsonObject FollowObservation, MotionLeader;
        internal string Kind { get; private set; }
        internal string ExecutionTool { get; private set; }
        internal volatile bool NavigationConditionMet;
        internal Func<bool> DetourSafe;
        internal bool OnRouteOnly;
        public Func<string, JsonObject, CancellationToken, Task<JsonObject>> BeforeAction;
        public bool TryEnter()
        {
            lock (gate)
            {
                if (!Active || servicing) return false;
                servicing = true; return true;
            }
        }
        public void Exit()
        {
            Action finish;
            lock (gate) { servicing = false; finish = retired; retired = null; }
            finish?.Invoke();
        }
        public void Retire(Action finish)
        {
            bool wait;
            lock (gate) { Active = false; wait = servicing; if (wait) retired = finish; }
            if (!wait) finish();
        }
        long lastTick, lastDecisionVersion;
        int idleReady;
        public void IdleActionCompleted() => Interlocked.Exchange(ref idleReady, 1);
        internal volatile string PendingMotionState;
        internal long MotionUntil;
        public bool TickDue(long decisionVersion = 0, bool motionChanged = false, bool idle = false)
        {
            bool resume = Interlocked.Exchange(ref idleReady, 0) != 0 && idle;
            if (!resume && !motionChanged && decisionVersion == lastDecisionVersion && Stopwatch.GetElapsedTime(lastTick).TotalMilliseconds < 250) return false;
            lastDecisionVersion = decisionVersion;
            lastTick = Stopwatch.GetTimestamp();
            return true;
        }
        public string[] Kinds { get { lock (gate) return handlers.Keys.ToArray(); } }
        public string[] PolicyOverrides { get { lock (gate) return policyOverrides.ToArray(); } }
        public bool Has(string kind) { lock (gate) return handlers.ContainsKey(kind); }
        public void Remove(string kind) { lock (gate) { handlers.Remove(kind); policyOverrides.Remove(kind); } }
        public void Register(string kind, Func<JsonObject, JsonObject> handler, bool append)
        {
            lock (gate)
            {
                handlers[kind] = handler;
                if (append) policyOverrides.Remove(kind); else policyOverrides.Add(kind);
            }
        }

        public async Task<JsonObject> Dispatch(JsonObject notice, CancellationToken token)
        {
            var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
            token.ThrowIfCancellationRequested();
            lock (gate) { requests.Enqueue(new Request(notice, completion, ExecutionContext.Capture(), token)); signal.TrySetResult(true); }
            var result = await completion.Task;
            token.ThrowIfCancellationRequested();
            return result;
        }

        public string Await(Task<string> task)
        {
            while (true)
            {
                Request request;
                Task ready;
                lock (gate)
                {
                    request = requests.TryDequeue(out var pending) ? pending : null;
                    if (requests.Count == 0) signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
                    ready = signal.Task;
                }
                if (request != null)
                {
                    if (request.Completion.Task.IsCompleted) continue;
                    if (request.Token.IsCancellationRequested) { request.Completion.TrySetCanceled(request.Token); continue; }
                    Handling = true;
                    FollowObservation = MotionLeader = null;
                    Kind = request.Event["kind"]?.ToString();
                    ExecutionTool = request.Event["execution"]?["tool"]?.ToString();
                    try
                    {
                        ExecutionContext.Run(request.Context, _ =>
                        {
                            CurrentReactions.Value = this;
                            ReactionCancellation.Value = request.Token;
                            request.Completion.TrySetResult(handlers[request.Event["kind"].ToString()](request.Event));
                        }, null);
                    }
                    catch (Exception error) { request.Completion.TrySetException(error); }
                    finally { Handling = false; Kind = ExecutionTool = null; DetourSafe = null; OnRouteOnly = false; }
                    continue;
                }
                if (task.IsCompleted) return task.GetAwaiter().GetResult();
                Task.WhenAny(task, ready).GetAwaiter().GetResult();
            }
        }
    }

    internal static bool ContainsInput(string source)
    {
        try
        {
            var ast = new Acornima.Parser().ParseScript("(function(){\n" + source + "\n});");
            bool Visit(Acornima.Ast.Node node) => node is Acornima.Ast.CallExpression call
                && call.Callee is Acornima.Ast.Identifier name
                && (name.Name is "skill" or "intents" or "navigate_until" || name.Name == "tool" && call.Arguments.Count > 0
                    && call.Arguments[0] is Acornima.Ast.StringLiteral tool
                    && (AgentControlSession.ActionTool(tool.Value) || tool.Value == "action_start"))
                || node.ChildNodes.Any(Visit);
            return Visit(ast);
        }
        catch { return false; }
    }

    internal static bool PreparationOnly(string source) => PreparationOnly(source, out _);

    internal static bool PreparationOnly(string source, out bool referencesPrograms, string allowedAction = null)
    {
        referencesPrograms = true;
        try
        {
            var ast = new Acornima.Parser().ParseScript("(function(){\n" + source + "\n});");
            int references = 0, queries = 0;
            bool dynamicOrAction = false;
            bool usesPrograms = false;
            void Visit(Acornima.Ast.Node node)
            {
                if (node is Acornima.Ast.Identifier id)
                {
                    if (id.Name == "tool") references++;
                    if (id.Name is "skill" or "programs") usesPrograms = true;
                    if (id.Name is "skill" or "intents" or "navigate_until") dynamicOrAction = true;
                }
                if (node is Acornima.Ast.CallExpression call && call.Callee is Acornima.Ast.Identifier { Name: "tool" })
                {
                    if (call.Arguments.Count > 0 && call.Arguments[0] is Acornima.Ast.StringLiteral name
                        && (name.Value is "get_state" or "game_api" or "game_catalog" or "find_tiles" or "inspect_terrain" or "block_region" or "slot_state" or "craft_recipes" or "mod_input_list"
                            or "terrain_map" or "opportunity_assess" or "nearby_drops" or "combat_assess" or "movement_preview" or "item_info" or "wiki_search" or "wiki_page"
                            or "recipe" or "script_program" or "jev_judge" or "gather_observe" or "find_biome" or "tile_names" or "find_descent" or "descent_route"
                            or "equipment_list" or "inventory_review" or "npc_find" or "npc_drop_sources" or "npc_combat_observe" or "pylon_list" or "fishing_status"
                            or "script_progress" or "script_report" or "house_site" or "action_query" or "early_descent" or "invasion_status"
                            or "boss_status" or "npc_dialogue_status" or "shop_list"
                            || name.Value == allowedAction || name.Value == "task_policy" && ReadsTaskPolicy(call))) queries++;
                    else dynamicOrAction = true;
                }
                foreach (var child in node.ChildNodes) Visit(child);
            }
            Visit(ast);
            referencesPrograms = usesPrograms;
            return !dynamicOrAction && references == queries;
        }
        catch (Acornima.ParseErrorException) { return false; }
    }

    static bool ReadsTaskPolicy(Acornima.Ast.CallExpression call)
        => call.Arguments.Count == 2 && call.Arguments[1] is Acornima.Ast.ObjectExpression { Properties.Count: 1 } args
            && args.Properties[0] is Acornima.Ast.Property { Computed: false, Value: Acornima.Ast.StringLiteral { Value: "get" } } operation
            && operation.Key is Acornima.Ast.Identifier { Name: "operation" } or Acornima.Ast.StringLiteral { Value: "operation" };

    public static void DescribePrograms(JsonArray tools)
    {
        var planPatch = tools.First(t => t["function"]?["name"]?.ToString() == "task_plan_patch")["function"];
        var correction = planPatch["parameters"]["properties"]["changes"]["items"];
        correction["required"] = new JsonArray("step", "condition");
        foreach (string coordinate in new[] { "expected_x", "expected_y", "x", "y" })
            correction["properties"][coordinate] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 };
        planPatch["description"] = planPatch["description"].ToString()
            + "中间位置路点可用changes:[{step,condition,expected_x,expected_y,x,y}]修正，保留半径和修正记录，仍需task_step实际验收。末端位置要求保持原样。";
        var useItem = tools.First(t => t["function"]?["name"]?.ToString() == "use_item")["function"];
        useItem["description"] = useItem["description"].ToString()
            + "途中反应消费当前gather目标时返回deferred_consumption，先让采集验收库存，采集结束后再使用；其它物品照常可用。";
        tools.Add(new JsonObject { ["type"] = "function", ["function"] = new JsonObject
        {
            ["name"] = "movement_preview",
            ["description"] = "Read-only native physics preview of up to eight movement sequences from the same live state. Batch alternatives that share terrain. A branch is at most 90 ticks. An entry is a mask for one tick or [mask,ticks] to hold it; [[6,12],[4,18],[0,35]] holds right+jump, then jump, then releases. Masks: 1 left, 2 right, 4 jump, 8 up, 16 down, 0 release; add values to combine keys. The spans map directly to act steps with until.frames. Results follow input order, with apex, first touchdown and end in world pixels. Optional platforms:[[x,y],...] assumes flat platforms in empty world cells without editing the world. If unavailable with blocked_platforms, read each cell's cause (occupied_tile, player_overlap, outside_snapshot) and revise the proposal. Verify reach, support and actual placement separately. first_projectile_overlap extrapolates observed velocity and stable short-term acceleration. It ignores future AI changes, terrain collision, new shots and player immunity. Null only means no overlap under that estimate. Check observed_tick and verify real motion with act.",
            ["parameters"] = new JsonObject { ["type"] = "object", ["required"] = new JsonArray("branches"), ["properties"] = new JsonObject
            {
                ["branches"] = new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 8, ["items"] =
                    new JsonObject { ["type"] = "array", ["minItems"] = 1, ["maxItems"] = 90, ["items"] =
                        new JsonObject { ["anyOf"] = new JsonArray(
                            new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 31 },
                            new JsonObject { ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 2,
                                ["items"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0, ["maximum"] = 90 } }) } } },
                ["platforms"] = new JsonObject { ["type"] = "array", ["maxItems"] = 8, ["items"] =
                    new JsonObject { ["type"] = "array", ["minItems"] = 2, ["maxItems"] = 2,
                        ["items"] = new JsonObject { ["type"] = "integer" } } }
            } }
        } });
        tools.Add(new JsonObject { ["type"] = "function", ["function"] = new JsonObject
        {
            ["name"] = "nav_intent",
            ["description"] = "更新当前导航的短时战术意图，包括gather、mine、collect_treasure内部的导航，原动作持续运行。withdraw增加与target敌怪的间距；cover偏向地形遮挡。意图绑定当前动作，持续2秒，可更新；敌怪消失、到达10格间距(withdraw)或动作结束后恢复原评分。continue清除意图。现有候选和物理校验负责执行。",
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject
            {
                ["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("continue", "withdraw", "cover") },
                ["target"] = new JsonObject { ["type"] = "integer" },
                ["destination"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject {
                    ["x"] = new JsonObject { ["type"] = "integer" }, ["y"] = new JsonObject { ["type"] = "integer" } }, ["required"] = new JsonArray("x", "y") }
            }, ["required"] = new JsonArray("mode") }
        } });
        tools.Add(new JsonObject { ["type"] = "function", ["function"] = new JsonObject
        {
            ["name"] = "task_policy",
            ["description"] = "整项任务共用的JS反应策略。先get读取源码和版本；调整治疗、武器等局部行为用patch，以old_text/new_text唯一替换并保留其余源码。set提交整套初始化源码：用on注册处理函数、watch配置观察，可调用已保存技能；动作放在处理函数中。所有DAG节点及后台动作自动使用此策略，局部on优先覆盖同名事件。策略闭包状态跨节点保留。更新先初始化新策略，成功后切换，当前动作和已进入的旧处理继续；失败保持旧策略。clear关闭未来反应，已发生的游戏效果保留。新指令任务及离开世界清除策略。",
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject
            {
                ["operation"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("get", "set", "patch", "reload", "clear"),
                    ["description"] = "get和reload返回loaded_skill_revisions，列出已加载的自定义技能版本。保存技能后用reload和策略expected_revision沿用源码及keep_alive，载入全部最新技能；有变更时重建闭包，已进入的处理继续用旧版。显式指定的技能版本不会自动改写。" },
                ["keep_alive"] = new JsonObject { ["type"] = "boolean", ["description"] = "set时true让带tick处理器的持续行为跨动作空档继续运行。patch默认保留。结束条件满足时由Agent清除，玩家stop也会结束。" },
                ["code"] = new JsonObject { ["type"] = "string", ["minLength"] = 1, ["maxLength"] = 15000 },
                ["old_text"] = new JsonObject { ["type"] = "string", ["minLength"] = 1 },
                ["new_text"] = new JsonObject { ["type"] = "string" },
                ["expected_revision"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 }
            }, ["required"] = new JsonArray("operation") }
        } });
        tools.Add(new JsonObject { ["type"] = "function", ["function"] = new JsonObject
        {
            ["name"] = "combat_assess",
            ["description"] = "只读观察附近敌怪、弹幕和武器。forecast:true配合context和destination后台推演移动，并提供决策可比较的掩体候选。完整掩体列表用fields:['cover_candidates']。所有移动在同一comparison_frames内比较伤害、直线目标距离变化、匀速威胁相交和射界；follow_route只预测已知控制段。safe_landing另检查换位动作的完整落地过程。act携combat_candidate引用表达移动与武器意图；宿主保持原动作运行，同时从当前位置重算该动作，通过校验后交接并逐帧检测偏离。follow_route组合用set_combat更新武器。",
            ["parameters"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject
                { ["radius"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 60 },
                  ["fields"] = new JsonObject { ["type"] = "array", ["minItems"] = 1,
                    ["items"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("tick", "player", "cover_candidates") },
                    ["description"] = "仅需角色、当前tick或掩体候选时可单独查询。推演使用完整战斗观察。" },
                  ["forecast"] = new JsonObject { ["type"] = "boolean" }, ["context"] = new JsonObject { ["type"] = "string" },
                  ["destination"] = new JsonObject { ["type"] = "object", ["properties"] = new JsonObject {
                    ["x"] = new JsonObject { ["type"] = "integer" }, ["y"] = new JsonObject { ["type"] = "integer" } }, ["required"] = new JsonArray("x", "y") } } }
        } });
        tools.First(t => t["function"]?["name"]?.ToString() == "act")["function"]["parameters"]["properties"]["combat_candidate"] =
            new JsonObject { ["type"] = "object", ["properties"] = new JsonObject {
                ["context"] = new JsonObject { ["type"] = "string" }, ["forecast_id"] = new JsonObject { ["type"] = "integer" },
                ["plan_id"] = new JsonObject { ["type"] = "string" } }, ["required"] = new JsonArray("context", "forecast_id", "plan_id"),
                ["description"] = "combat_assess候选引用；宿主用经过状态校验的剩余按键序列替换steps，同时选择组合武器。占用移动通道，自动攻击继续。" };
        var findTiles = tools.First(t => t["function"]?["name"]?.ToString() == "find_tiles")["function"];
        findTiles["parameters"]["properties"]["include_locked"] = new JsonObject { ["type"] = "boolean", ["default"] = false,
            ["description"] = "查箱子时可设true以包含上锁箱；结果locked给出当前锁状态。" };
        findTiles["description"] = findTiles["description"].ToString() + "include_locked:true可发现上锁箱，返回locked当前锁状态。";
        var treasure = tools.First(t => t["function"]?["name"]?.ToString() == "collect_treasure")["function"];
        treasure["description"] = treasure["description"].ToString() + "上锁箱复用原版右键交互检查钥匙与解锁条件并消耗钥匙，再开箱取物；chest_was_locked记录采集前锁状态。";
        var navigation = tools.First(t => t["function"]?["name"]?.ToString() == "nav_to")["function"];
        navigation["parameters"]["properties"]["open_only"] = new JsonObject { ["type"] = "boolean",
            ["description"] = "Reach a standing position through dry open terrain without mining or placing tiles. Use on a local_only descent target." };
        navigation["description"] = navigation["description"].ToString()
            + "默认travel进入请求路点附近的交接范围；mine接近待挖实心目标，interact按交互距离接近目标，stand搜索精确落脚位置。";
        var run = tools.First(t => t["function"]?["name"]?.ToString() == "run_script")["function"];
        run["parameters"]["properties"]["background"] = new JsonObject { ["type"] = "boolean",
            ["description"] = "只有已有DAG节点且传入task_node时才能设true，不可与program组合。独立工具或临时脚本省略此项。活动goal中的节点动作默认后台，false可显式等待。" };
        run["description"] = run["description"].ToString()
            + "多动作连续执行可用background:true，脚本拥有主动作句柄，内部直接tool('nav_to',...)、tool('gather',...)及条件循环；action_control暂停/取消，原workflow保留。运行中可准备下一段源码；节点正在执行本地恢复时，后台提交已保存脚本返回queued_after_recovery，恢复后交接。立即改变正在执行的动作时先暂停。"
            + "临时恢复可传task_node与code，workflow省略时宿主分配独立名称并返回，动作仍归属该节点，step检查点单独保存，原节点script和workflow保留；无检查点的临时代码执行后释放workflow槽位，返回workflow_retained=false，结果保留在本次返回中。临时脚本支持后台执行，Agent可同时观察、暂停或修订后继。task_node也可与tool/args组合执行所属节点下的单工具，原script和workflow保留。";
        run["description"] = run["description"].ToString()
            + "普通动作失败直接返回失败结果，JS可在同轮按现场执行已准备的恢复分支；step仍会拒绝把失败记录为完成。"
            + "只有一个就绪DAG节点时，临时动作代码自动归属该节点，缺少workflow时分配独立名称并返回；原节点源码保留。多个就绪节点时显式指定。";
        var inventoryWatch = tools.First(t => t["function"]?["name"]?.ToString() == "watch")["function"];
        inventoryWatch["description"] = inventoryWatch["description"].ToString()
            + "动作、库存、危险与沿途机会都是脚本可读取的事件。附近箱子须由脚本主动订阅。宿主不发起模型审阅；脚本需要协助时显式调用decision_point或返回agent_review。";
        var plan = tools.First(t => t["function"]?["name"]?.ToString() == "task_plan")["function"];
        plan["description"] = plan["description"].ToString()
            + "开局先提交有真实验收条件和可执行script的根节点，能确定的后续一起提交。未知后续可先登记为草稿，当前动作运行时先用task_plan_patch补齐conditions和script。条件及脚本齐备后可自动接班；on_failure可以在行动中补齐。"
            + "按玩家原始目标保持阶段顺序。额外装备或支线只在解决现场证实的阻塞时成为必经步骤；推进肉山时，可选Boss应排在这条主线之外。"
            + "节点可提供on_failure（JS函数体），在赶路时提前准备失败恢复；task_plan_patch nodes仅修改on_failure时保持当前动作运行，空串移除。宿主直接运行已保存恢复，保留原script与step进度。failure包含handle/tool/args/attempt/result；脚本内工具失败时，tool/args/result指实际失败的工具，script_action保存外层动作，handle仍用于恢复原流程。核验修复后在同段JS恢复failure.handle。需要主模型协助时调用decision_point并附证据。死亡和窒息独立处理。"
            + "DAG后台动作成功结束后，宿主按真实条件验收所属节点，并自动运行current_step中下一个就绪节点的已保存script，无需模型再次run_script。"
            + "动作成功但节点条件尚未满足时，宿主自动续跑该节点原workflow；用step保存句柄，查询已完成动作后执行下一项，不重复启动。"
            + "可在赶路时准备后续节点；显式action_queue优先。只有脚本显式请求审阅才开下一模型轮。脚本返回后既无动作也未达成条件会记录execution_gap。";
        var queue = tools.First(t => t["function"]?["name"]?.ToString() == "action_queue")["function"];
        queue["parameters"]["properties"]["tool"]["enum"].AsArray().Add("run_script");
        queue["description"] = queue["description"].ToString()
            + "下一段需要现场查询、条件选择或多个连续动作时，tool用run_script，args为{task_node:同一节点id}。"
            + "宿主读取该节点已保存的script，前置验收后立即后台执行，模型可继续思考。脚本内直接tool('nav_to',args)、tool('gather',args)等顺序执行；"
            + "脚本本身已持有排队句柄，不能嵌套action_start。action_control可以暂停、取消该脚本；续接使用同一workflow，uncertain先核对。yield/wake会交回观察，不视为节点已完成。";
        var descent = tools.First(t => t["function"]?["name"]?.ToString() == "descent_route")["function"];
        descent["parameters"]["properties"]["prefetch"] = new JsonObject { ["type"] = "boolean",
            ["description"] = "在查近路或继续行动时提前计算主道。立即返回prefetch_status，后续用同一name/dry查询；接驳点按届时的位置计算。" };
        var earlyDescentArgs = tools.First(t => t["function"]?["name"]?.ToString() == "early_descent")["function"]["parameters"]["properties"];
        earlyDescentArgs["local_only"]
            = new JsonObject { ["type"] = "boolean", ["description"] = "Find a lower standing cell along open terrain with air at head height. Returns the target and estimated travel cost." };
        earlyDescentArgs["survey_alternatives"] = new JsonObject { ["type"] = "boolean",
            ["description"] = "With local_only, survey farther lower standing positions along breathable terrain, submerged passages, or routes that require the current pickaxe. Also returns breathable retreat points, estimated costs and falling terrain evidence. Read only." };
        foreach (var (tool, field) in new[] { ("task_plan", "steps"), ("task_plan_patch", "add_nodes") })
        {
            var definition = tools.First(t => t["function"]?["name"]?.ToString() == tool)["function"];
            var node = definition["parameters"]["properties"][field]["items"];
            node["required"] = new JsonArray("id", "description");
            var conditionList = node["properties"]["conditions"];
            var conditions = conditionList["items"]["properties"];
            conditions["kind"]["enum"].AsArray().Add("biome");
            conditions["kind"]["enum"].AsArray().Add("tiles");
            conditions["width"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 4096 };
            conditions["height"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1, ["maximum"] = 4096 };
            conditions["initially_locked"] = new JsonObject { ["type"] = "boolean",
                ["description"] = "chests_looted专用：true只计数采集前上锁、解锁后箱内物品实际入包的新箱子。" };
            conditions["together"] = new JsonObject { ["type"] = "boolean",
                ["description"] = "position/biome：结伴到达时填 true。双方须存活、同时满足目标且相距不超过12格。仅跟随玩家，等玩家带路。单独侦察不填。" };
            conditions["name"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("jungle", "desert", "snow", "ocean", "dungeon", "corruption", "crimson", "hallow") };
            conditions["depth"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("any", "sky", "surface", "below_surface", "underground", "cavern", "underworld"), ["default"] = "any" };
            definition["description"] = definition["description"].ToString()
                + "biome条件按原生人物群系与深度验收，count=1，name为群系名，depth=below_surface涵盖地下层和洞穴层。结束时身处某群系的要求使用biome条件，可在群系内任意位置验证。"
                + "施工使用tiles条件：x/y为矩形左上世界格，width/height为大小，count=面积且面积<=4096，type为原版方块编号或内部名称，-1为空格。宿主逐格读取真实世界验收，不规则图形可拆成若干矩形条件。"
                + "chests_looted可设initially_locked:true，宿主核对采集前上锁、采集后解锁且战利品入包；每个箱子只计一次。";
            definition["parameters"]["properties"][field]["items"]["properties"]["conditions"]["items"]["properties"]["type"] = new JsonObject
            {
                ["anyOf"] = new JsonArray(new JsonObject { ["type"] = "integer", ["minimum"] = -1 },
                    new JsonObject { ["type"] = "string", ["minLength"] = 1 }),
                ["description"] = "真实编号或完整原版英文内部名称。宿主在建计划时解析名称并保存编号，可直接使用已知名称，无需先单独调用game_catalog；名称片段或歧义会拒绝。"
            };
            if (field == "add_nodes")
                planPatch["parameters"]["properties"]["nodes"]["items"]["properties"]["conditions"] = conditionList.DeepClone();
            conditionList.AsObject().Remove("minItems");
        }
        planPatch["description"] = planPatch["description"].ToString()
            + "nodes可为草稿填写conditions。未完成的中间施工节点可把tiles条件和script一并改为现场验证的新布局，保留相同条件数量和方块类型。终点施工条件保持原样。";
        foreach (var (tool, field) in new[] { ("task_plan", "steps"), ("task_plan_patch", "add_nodes"), ("task_plan_patch", "nodes") })
            tools.First(t => t["function"]?["name"]?.ToString() == tool)["function"]["parameters"]["properties"][field]["items"]["properties"]["on_failure"]
                = new JsonObject { ["type"] = "string", ["maxLength"] = 16000,
                    ["description"] = "预先准备的失败恢复JS函数体；failure为失败动作完整结果。可在执行中更新；空串移除。" };
        var fight = tools.First(t => t["function"]?["name"]?.ToString() == "fight")["function"];
        fight["description"] = "仅控制攻击，不改变移动；可与nav_to并行，不需暂停原导航。挖掘、放置使用物品时攻击让位；结束攻击不停止导航。" + fight["description"];
        if (fight["parameters"]?["properties"]?["movement"] is JsonObject movement)
            movement["description"] = "旧参数已不控制移动；移动由nav_to或独立移动指令负责。";
        var programs = tools.First(t => t["function"]?["name"]?.ToString() == "script_program")["function"];
        programs["parameters"]["properties"]["operation"]["enum"].AsArray().Add("example");
        programs["parameters"]["properties"]["operation"]["enum"].AsArray().Add("restore");
        programs["parameters"]["properties"]["operation"]["enum"].AsArray().Add("combat");
        programs["parameters"]["properties"]["operation"]["enum"].AsArray().Add("weapon_profile");
        var fields = programs["parameters"]["properties"];
        fields["weapon"] = new JsonObject { ["type"] = "string", ["description"] = "weapon_profile: exact Mod/Item or Terraria/id. Defaults to held weapon." };
        fields["mode"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("primary","secondary","both") };
        fields["provenance"] = new JsonObject { ["type"] = "string", ["enum"] = new JsonArray("player","wiki","inference") };
        fields["trait"] = new JsonObject { ["type"] = "string", ["description"] = "Omit to read. To correct one trait supply mode, provenance, trait (optionally projectile/trait), usage (empty retracts), expected_revision from read." };
        programs["parameters"]["properties"]["travel"] = new JsonObject { ["type"] = "boolean",
            ["description"] = "学习时自行判断。已验证能帮助赶路、跟随且适合非战斗使用的招式填 true。战斗默认包含普通敌人和 Boss。" };
        programs["parameters"]["properties"]["observation_id"] = new JsonObject { ["type"] = "string",
            ["description"] = "combat 将已学招式交给实时 Decision。每个技能左右键各一份。用 act observe:true 单独试招，保持同一武器，松手后留足观察延迟伤害的空帧。填 observation.id、name、expected_revision、cooldown_ticks、usage（效果、条件与风险）。" };
        programs["parameters"]["properties"]["cooldown_ticks"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0 };
        programs["parameters"]["properties"]["source"] = new JsonObject { ["type"] = "string",
            ["enum"] = new JsonArray("weapon", "accessory", "armor_set"),
            ["description"] = "combat 默认 weapon。饰品 accessory 填装备栏 equipment_slot 3..9；套装 armor_set 读取当前头身腿。主动热键填刚实测 mod_input 返回的 observation_id，双击上下填 act 实测 observation_id。被动效果填 observation_id=passive，只提供情报。usage 说明实测效果、限制与风险。" };
        programs["parameters"]["properties"]["equipment_slot"] = new JsonObject { ["type"] = "integer" };
        programs["parameters"]["properties"]["usage"] = new JsonObject { ["type"] = "string", ["maxLength"] = 160,
            ["description"] = "save/patch时写一句适用场景、input参数和效果核验方式，供后续任务发现。改源码时重新填写，省略会清除旧说明。" };
        programs["parameters"]["properties"]["revision"] = new JsonObject { ["type"] = "integer", ["minimum"] = 0,
            ["description"] = "get读取指定版本，省略则读当前版。restore指定要恢复的已保存版本（>=1）。" };
        programs["description"] = programs["description"].ToString()
            + "技能code是function(input)的函数体。调用者局部变量（如on回调的event）不可见，所需参数从input读取。"
            + "list包含内置技能模板(template:true,revision:0)和已保存技能；callable:true可直接skill(name,revision,input)调用。get读取源码，可按任务修改并save为新修订；其余模板填写config后保存调用。模板标识不代表实机验收。task_reactions注册沿途采集、背包和默认自保；gather_route按已查证路点续采；use_life_crystals验证永久生命增长；craft_batch按目标库存连续制作，可使用已知station或在材料、条件齐备时查找附近所需制作站；combat_approach选择有射界的实际站位。"
            + "list的archived_revisions给出可查旧源码，get指定revision读取。restore用revision和expected_revision恢复旧源码为新修订，返回恢复来源；再用新版本执行并核对现场效果。example返回可编辑JS示例，name为空列出名称；采集分散资源时先让gather_observe比较可达路线并让gather选择来源。find_tiles的dist用于定位。只有明确指定某个方块或已确认该处路线好走才锁定source_area。探索途中连续采生命水晶并使用时，给use_life_crystals传target_health和route_biome:'auto'，有明确地点要求时改为指定群系。只传target_health仅食用背包内已有水晶。默认采原版普通水晶 Heart，找不到就沿主洞继续移动。inventory_full时按本任务库存策略腾位，再重试。sample_tile_variants演示按现场变体试采、保存所得及同句柄恢复。";
        var events = tools.First(t => t["function"]?["name"]?.ToString() == "script_events")["function"];
        events["parameters"]["properties"]["max_events"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1,
            ["maximum"] = 16, ["description"] = "每次读取数量，默认4。remaining_events表示队列剩余数；可继续读取，未读事件不会丢弃。" };
        var watch = tools.First(t => t["function"]?["name"]?.ToString() == "watch")["function"];
        watch["parameters"]["properties"]["loot_chests_in_reach"] = new JsonObject { ["type"] = "boolean",
            ["description"] = "提前授权在交互范围内立即开箱并loot，保持原移动；默认false。必须订阅nearby_chest。复用原陷阱/锁/占用检查，核对实际入包；不绕路、不整理或丢弃背包。false关闭；重新开启可重试本轮已处理箱子。" };
        watch["description"] = watch["description"].ToString()
            + "另支持nearby_drop(附近可见掉落，坐标单位格，需用nearby_drops刷新)和nearby_npc_killed(仅单人原生死亡事件，不证明谁击杀、不保证有掉落)。script本地处理的事件不消耗模型唤醒额度，显式decision_point仍受额度限制。额度耗尽后的机会仍记录在pending/history，wake_deferred=true表示未主动中断；可用script_events读取，行动前重新核对现场。不代表已拾取。";
        var parameters = tools.First(t => t["function"]?["name"]?.ToString() == "run_script")["function"]["parameters"];
        parameters["properties"]["tool"] = new JsonObject { ["type"] = "string", ["minLength"] = 1,
            ["description"] = "单次游戏API调用的名称；配合args使用，不必写JS。与code/program三选一，经过相同权限和参数校验。" };
        parameters["properties"]["args"] = new JsonObject { ["type"] = "object", ["description"] = "program的args作为技能的input对象，默认{}。tool的args按game_api定义传入。逐帧按键用act，先查其定义。" };
        parameters["properties"]["program"] = new JsonObject { ["type"] = "string", ["description"] = "已保存程序名称；与code/tool三选一。" };
        parameters["properties"]["expected_revision"] = new JsonObject { ["type"] = "integer", ["minimum"] = 1,
            ["description"] = "使用program时必填，直接用技能索引或保存结果的revision。版本冲突时重新get核对。" };
        parameters["properties"]["event_delivery"] = new JsonObject { ["type"] = "string",
            ["enum"] = new JsonArray("agent", "script"),
            ["description"] = "事件由脚本通过script_events读取。长动作可提前返回handle/events供脚本处理，原动作继续运行。模型审阅须由脚本显式请求。" };
        parameters["required"] = new JsonArray();
    }

    public static JsonArray EntryTools(JsonArray tools, bool chat = false)
    {
        var entries = new JsonArray(tools.Where(t =>
            t["function"]?["name"]?.ToString() is "run_script" or "task_plan" or "get_state" or "say" or "ask" or "game_api" or "terrain_map"
                or "ui_snapshot" or "ui_click" or "action_query" or "script_program" or "follow_teammate")
            .Select(t => t.DeepClone()).ToArray());
        if (!chat) return entries;
        foreach (var entry in entries)
        {
            var function = entry["function"];
            switch (function["name"].ToString())
            {
                case "task_plan":
                    function["description"] = "多步骤目标用mode:'dag'，给出可立即执行的根节点script、真实conditions和必要依赖。就绪节点自动执行并按现场验收，未完成会续接，避免重复动作。执行中可用task_plan_patch补充后续。特殊条件、恢复与替换规则查game_api({names:['task_plan']})。";
                    break;
                case "script_program":
                    function["description"] = "跨会话保存同步JS技能。list列目录，get查源码和执行记录，example查示例。save写function(input)的函数体，patch替换唯一片段，restore恢复旧版。写入须expected_revision，新建用0。保存不执行；用run_script({program:name,expected_revision:revision,args:参数对象})或脚本内skill(name,revision,input)调用，另验效果。";
                    break;
                case "run_script":
                    function["description"] = "单工具用tool和args，已保存技能用program、expected_revision和args，组合用code同步JS函数体。tool(name,args)直接返回对象，按键用tool('act',{steps:[{keys,until}]})，先查game_api。until.state在输入前检查，已满足则跳过；等恢复须先离开原状态，核实实际位移。禁止await、Promise、嵌套run_script/ask、文件和网络。每段100次工具预算。动作交回观察时仍可运行，查handle和uncertain步骤再续接。DAG节点用task_node，稳定workflow配step保存进度，task_step verify验收。";
                    break;
            }
        }
        return entries;
    }

    public static string Instructions(string system, JsonArray tools) =>
        "单次API用run_script({tool:名称,args:参数})；组合行为提交同步JavaScript，以tool(name,args)读取结果、循环和执行。"
        + "顶层可直接提交task_plan。留出可立即执行的首节点，宿主会启动就绪脚本，后续调查与准备可以同时进行。action_query读取动作证据，script_program读取或修改技能源码。terrain_map默认返回现场图片；分析较大片地形时用format:'grid'一次获取坐标网格，精确施工再查所需方块。\n"
        + system
        + "\n同步JS函数体内tool直接返回对象。return只报告结果，不能启动动作。跨段用稳定workflow和step保存已核验的独立效果，uncertain先查实再重试。只返回决策字段，完整证据按report_id查script_report。重复观察用get_state({fields:[...]})。game_api({names:['run_script']})可查完整运行手册。"
        + "\n现状是独立便签，省略不表示不存在。按需用get_state({fields:['player','inventory_slots']})刷新或查详情。可查装备equipment_slots、环境terrain/enemies、机会opportunities、队友teammate、计划task_plan、失败recovery、验收goal_verification。动作详情用action_query。ammo_slots、coin_slots按各栏0..3索引非空槽。纯咨询直接依据观察回复，不为汇报伪造任务验收条件。"
        + "\n长途返程脚本执行时再查get_state({fields:['return_travel','player','other_players']})，比较现有回城道具、出生点与实际目的地，按权限和耗时选路。使用后核对位置，交付按inventory_give的delivered实收确认，走到不等于交付。"
        + "\n活跃/goal的task_plan使用mode:'dag'，每段写可执行script和真实验收条件，depends_on只列真正前置。行动中安排后继和on_failure，并列目标可独立推进。遇阻按现场换方案，保留已完成进度；task_plan_patch带expected_revision和reason。采集在step外按实际库存补差，核验真实结果。"
        + "\naction_start取得handle，已知后继用action_queue，需后台审阅用decision_point带continue_action和证据，期间继续行动。可恢复失败返回{status:'yield',continue_after:原失败句柄}，on_failure修复后恢复该句柄，续跑先查现场。"
        + "\n立即跟随用follow_teammate，临时离队后恢复。持续反应用task_policy，先get并保留safety_reactions，用on(kind,handler,{append:true})追加处理；持续观察用keep_alive:true和tick。player_message只在已处理时返回{handled:true}。watch订阅现场事件，jev_judge后台选动作，执行前复核现场。低血量是可读事件，当前动作继续。"
        + "\n多目标短程接续用intents。接近至可操作用navigate_until(navArgs,只读布尔条件)。地下优先就近续走天然通道；施工前查地形、液面和移动空间，完成后验证可通行。沿途按收益和代价判断开箱、采集、装备与补给，遵守玩家要求。未知玩法查对应wiki，示范读teammate_demonstration，act(observe:true)核验后再保存技能。"
        + "\n可直接调用的内置技能目录。编写节点时复用适用技能；script_program get读取入参、源码和限制，skill(name,0,input)执行。技能可修改后保存，task_policy reload加载新版本供动态调用，效果按现场核验。\n"
        + ScriptLibrary.BuiltinIndex
        + "\n可通过脚本调用的 API。用 game_api({names:[所需工具名]}) 批量查询参数、用途和限制。\n"
        + string.Join(", ", tools.Select(t => t["function"]?["name"]?.ToString()));

    public static JsonObject DescribeApi(JsonArray tools, JsonObject args)
    {
        var names = args["names"]?.AsArray().Select(n => n.GetValue<string>()).Distinct().ToArray();
        if (names == null || names.Length == 0) throw new ArgumentException("names需要至少一个工具名。");
        var functions = tools.Select(t => t["function"]).ToArray();
        var missing = names.Where(n => !functions.Any(f => f["name"].ToString() == n)).ToArray();
        if (missing.Length > 0) return new JsonObject { ["error"] = "unknown_game_api",
            ["unknown"] = new JsonArray(missing.Select(n => (JsonNode)JsonValue.Create(n)).ToArray()),
            ["available"] = new JsonArray(functions.Select(f => f["name"].DeepClone()).ToArray()) };
        var result = new JsonObject { ["tools"] = new JsonArray(names.Select(n => functions.First(f => f["name"].ToString() == n).DeepClone()).ToArray()),
            ["detail"] = "仅接口定义，不会向外层tools注册这些函数。单次调用run_script({tool:名称,args:参数})；组合行为用run_script({code:源码})，源码内tool(name,args)。" };
        if (names.Contains("run_script")) result["runtime"] = RuntimeInstructions;
        return result;
    }

    public const string RuntimeInstructions =
        "\n运行约定：源码是同步JS函数体，tool直接返回对象；step保存可独立核验的小效果，跨段变量存于step返回值。"
        + "return结束当前脚本；status、continue、queued等自定义返回字段只报告结果。返回前从工具回执确认宿主已有活动句柄、已接受的后继，或仍在生效的任务级处理器。需要在角色暂时不动时持续观察外部条件，可用task_policy注册on('tick',...)：它在任务运行期间也能从空闲状态检查并启动动作。以条件变化触发下一步；把观察结果写进return或只空等固定帧数都不会建立持续观察。"
        + "task_policy get的active和events确认处理器已注册；last_tick记录最近一次实际执行的tick；last_idle_action记录空闲处理器最近一次交给工具的动作及工具结果。没有动作的tick保留上一次动作回执。正在执行的策略固定使用启动时的技能版本。保存新技能后，以策略revision作expected_revision调用task_policy reload，再核对loaded_skill_revisions。默认策略会将nav_to失败的原目的地和错误交给recover_navigation，可保存同名实现并通过现场状态验证修复后再retry。"
        + "持续行为用task_policy set的keep_alive:true注册tick处理器，并在满足明确结束条件时请求审阅以清除策略。玩家新消息会交回当前Agent调整策略。当前导航或临时采集结束只更新各自结果。本地协作可用get_state的teammate_trail读取玩家已经走过的位置。临时离队完成或放弃时重新读取队友当前位置和轨迹再会合；优先使用最近可达的实际经过点，并在队友停下时继续观察。"
        + "主动作明确时直接启动，同时用task_policy准备附加行为。让tick根据当前目标和现场生成可直接运行的动作选项，把动作参数留在脚本里。多个可行选项用jev_judge后台选择，拿到结果后核对目标仍有效并直接调用动作工具；当前动作继续，空闲时可先执行已有把握且有用的选项。用实际库存、位置或动作回执更新进度。Agent审阅期间仍执行该策略。"
        + "本地Bot收到立即跟随玩家的请求，第一步直接调用follow_teammate。它会读取玩家当前位置来更新目标，玩家停下就留在附近，玩家再走就跟上。顺路采集等附加条件在跟随句柄运行时用task_policy处理，保留或恢复原跟随句柄。"
        + "玩家示范后用get_state({fields:['teammate_demonstration']})读取近期输入变化及实际结果。收到复做指令后，用当前对象和位置参数重做，以实际效果核对，再用script_program保存可复用技能。玩家要求跟随时复用已验证的技能，可将其作为沿途动作接入跟随策略。"
        + "接近期间可用navigate_until(navArgs,()=>只读条件)。条件必须返回boolean；开始前及导航tick检查，满足后停止接近，返回condition_met:true，随后直接执行并核验下一步。用于实际可制作、可操作等就绪条件；坐标到达仍由done:true表示。主脚本调用，条件内只允许查询。"
        + "每step结果限8000字符，return限16000字符；print每条限1000字符，log_truncations记录截断。只返回决策字段，完整执行轨迹按report_id用script_report查询。tool_counts表示请求次数，效果用真实状态核验。"
        + "\nDAG执行：先提交一个可立即开跑的根节点和已经能确定的后续。每段写下验收条件和可执行script；当前动作运行时优先补齐下一段，再补失败恢复。前置验收通过后自动运行准备好的后续。depends_on只写动作成立所需的前置；主动作受阻时可切换到可执行的并列项。"
        + "主线暂时没有可执行动作时，默认继续发育。按当前装备、地形和最终目标选能立即推进的事，例如沿天然通道探索、拿顺路资源、提升血量和装备、补足弹药与补给。提前把合适的发育动作写进on_failure或独立节点，主线重新可执行时接回。所有动作遵守玩家的明确要求。"
        + "把并列工作分别接到它们真正依赖的节点上。例如准备战场和取得武器可独立进行，战斗依赖两者。准备采集失败分支时，为缺少可打目标的现场准备另一个实际动作（找另一处可达来源、取可见掉落、准备制作站或推进已经就绪的并列节点）。调用fight前确认目标可用，fight返回no_actionable_target后继续尝试准备好的下一项。"
        + "建战斗平台前先用inspect_terrain或block_region查看现场，按可用宽高、液面和角色移动力规划平台长度、层数和间距。空间允许时用多层并留出升降通道。蜂蜜场地把主要走位段放在液面之上，并从低处验证能回到干燥平台。观察后才提交具体铺设坐标，完工后核对方块、液面和至少一条实际走位路线。"
        + "同一高度连续铺平台优先用一次build_bridge。相邻列有绳时，用skill('climb_existing_rope',0,{x,tiles})对齐原版抓绳格、抓稳并验收实际爬升。失败时根据回执继续其他已准备的登高动作。"
        + "\n活跃/goal中，decision_point提交后台审阅，当前脚本继续执行，请接着运行已知的恢复或接班动作。外部脚本请求暂停运行中的节点时，pause_pending_replacement=true表示原动作仍运行。准备好接管代码后提交同节点的后台run_script，宿主释放旧输入后启动替代动作，旧句柄保留供恢复。"
        + "需要模型提前准备后续时，先用action_start启动耗时动作并取得handle，在同一短脚本里调用tool('decision_point',{reason:'准备当前动作结束后的接班动作',continue_action:handle,evidence:{...}})后立即返回。已知后续直接用tool('action_queue',{after_handle:handle,task_node:next,tool:'run_script',args:{task_node:next}})；当前动作失败时执行节点已保存的on_failure。审阅回复应保存后续脚本并排队，继续保留当前句柄。"
        + "中间路点随实际路线修正时，task_plan_patch changes提供expected_x/y和新的x/y，保留依赖及已完成进度；任务末端的位置要求保持原样。"
        + "\n途中反应：先用on(kind,event=>{...;return {handled:true};})注册本次脚本的处理函数，再执行主任务。watch订阅nearby_tile/nearby_chest/nearby_drop/nearby_npc_killed/inventory_full等现场事件；tick每250ms提供一次本地检查机会，适合检查受伤、威胁和武器，combat_assess提供事实。导航及gather内部导航会执行处理函数，原脚本和主动作句柄保持；只读和背包操作保持路线运行，需要移动/挖掘/放置时交接控制，结束后按当前位置重启原目的地。处理函数可调用tool/skill/step，步骤与主任务隔离。返回handled:false交回Agent；未注册事件沿用原交付。注册仅本次脚本有效，重新执行源码会使用新处理函数。"
        + "玩家补充指令可用on('player_message',handler)在当前动作中接收，正文是event.evidence.text。明确已处理才返回{handled:true}；需要主Agent理解或调整时返回{handled:false}。"
        + "宿主已启用默认策略skill('safety_reactions',0);，含Jev联合自保、回城和局部障碍恢复。先get当前task_policy；扩展时保留技能调用，用on(kind,handler,{append:true})组合资源和背包反应；局部调整用patch，完整策略重写用set。节点script推进主任务，局部on处理该节点的特别情况。task_policy覆盖当前节点、后继节点、恢复脚本和独立后台动作。event.execution给出实际工具及args，event.task_node为所属节点，可据此决定顺路采集与返回。赶路时更新策略，初始化期间当前动作继续。task_reactions模板可用于整趟任务，reactive_travel用于单段。"
        + "快速现场判断可在tick里用jev_judge的channel/context后台发起，读取ready中的request_id、input_state和result后按现场执行，等待期间原动作继续。script_program example decision_reactions提供weapon/movement/opportunity三个可独立启停的可编辑示例，decisions数组选择维度，instruction给当前意图；保存为技能后可在task_policy中用skill调用。"
        + "\n多目标短程接续用intents({observe,candidates,done,instruction,max_actions})。observe返回现场，candidates返回最多16个候选，每个含稳定id、version、description、run和verify(result,before,after)；baseline:true是Agent预先许可的默认行动，detour:true可途中执行并恢复原动作。observe/candidates/done/verify只读。Jev在动作中预选后继，完成以verify的真实状态核对；失败候选同版本不会重复执行。max_actions默认8，达到后返回continue，宿主可自动续本节点；completed/blocked游标保存在workflow，源码修改时重新评估。已查证资源可直接skill('resource_intents',0,{targets,destination,chests,instruction})，含多类采集、赶路和开箱；来源与地点由当前世界工具查询，目标数量按真实库存。get_state.local_intents可读当前意图、预备意图和反馈。"
        + "处理函数可返回{handled:true,agent_review:{key,reason,evidence}}请求Agent后台调整方案，原动作继续且处理函数保留。key标识同一问题，宿主按key去重并共享每指令6次机会唤醒预算；evidence保留关键现场，最多8000字符。"
        + "组合策略时先skill注册基础处理，再on(kind,handler,{append:true})追加该事件的处理；依注册顺序执行，handled:false交回审阅或retry:true重试时结束本次处理链。局部append处理也保留整趟task_policy的同名事件；on默认替换同名处理。intents的内部tick保留任务策略。task_policy只写skill调用和增补代码，完整技能保存在script_program。"
        + "挖掘、use_item、place_at和act执行期间同样投递事件：只读判断立即运行，处理函数的物品或移动动作在当前原子动作完成后交接；原动作结果先保存，随后主脚本继续。长段输入拆成有明确世界结果的短动作，让策略及时接手。"
        + "on('action_failed',event=>...)接收tool/args/result；navigation_failure(event)返回实际路线终点和导航回执，非导航失败返回null。查证并完成修复后返回{retry:true}，宿主仅立即重试原调用一次，原失败保留记录；压力板、背包满等可在本地处理。处理失败返回证据给主脚本或显式decision_point。技能reactive_travel提供机会、背包、压力板、荆棘和战斗策略的可编辑示例。"
        + "task_plan_patch带expected_revision和reason，nodes更新现节点，add_nodes插入机会或恢复节点；保留原意图、workflow、handle和step id。当前片段正常yield后续跑已保存新版本；already_running保留原执行，派发中的handle可为空。"
        + "父脚本运行时由它续接；脚本已退出且主动作独立运行时，action_queue在当前handle后排同节点run_script，args填task_node。"
        + "\n重复观察用get_state的fields选择当前判断所需字段，例如{fields:['player','inventory_slots','permanent_max_health']}；首次建立现场认识再读完整状态。模型收到的action_tasks保留活动句柄和最近结束的动作。更早的动作或源码用script_report({id:action_history.report_id})，已知句柄直接用action_query。连续采集用JS循环和实际库存/永久血量验证，下一目标提前准备在当前脚本或后继节点中。"
        + "按库存补足数量的采集在step外执行。先查实际库存，未达标才调用gather或采集skill；受阻返回含原句柄和失败原因的结构化结果，恢复后重新查库存与剩余量。step用于需要跨段保存的独立效果，核验后才保存。"
        + "player.biome_flags是原生群系独立标志，多个可同时为true；player.biome保留旧显示名称，判定混合群系用biome_flags，ground_tiles给出脚下实际方块坐标和类型。"
        + "\n程序与技能：script_program list/get查询现有技能和runtime证据，save/patch修订同一程序，用program、expected_revision、workflow执行。"
        + "skill(name,expected_revision,input,key)读input，共享tool/print/step与100次工具预算；get_state确认永久血量创新高后刷新主脚本预算。稳定key隔离本次调用的step，不同目标用不同key。启动时固定版本，新版下一段生效。skill_calls记录实际版本、哈希、参数、耗时；returned表示函数返回，完成另行验收。"
        + "\n导航：find_biome给群系方向和大致位置。descent_route的entrance是地表参考；从地下续跑先查resume.local_join，没有开放接入点就继续当前天然洞道或寻找同深度接入，避免回地表重走。选实际目的地，把逐格移动、挖掘和搭桥交给执行器。进入群系或深度层即可推进时，用navigate_until结合get_state的depth和player.biome_flags，到达条件后直接接下一动作。采集目标由gather验证可操作范围。"
        + "\n前期找生命水晶优先用early_descent看天然洞路和沿路stops。按可达性和路线取得成本选采集区，进洞后逐段扫描并顺路采集。gather报告目标无路线或无进展时，换天然通道或采集区；直接对同一水晶调用允许挖掘的nav_to会打穿地形。死亡后从复活位置重新比较尚未完成的资源区，保留已消耗水晶和已取得材料。"
        + "\n采集已定位的方块时，用gather指定实际tile_names和目标附近的source_area，让工具接近、挖掘并核对库存。若直接用use_item挖已知坐标，设置strict:true，并核对实际移除的坐标、方块类型及拾取结果。"
        + "\n事件：按已查证来源配置watch，方块/工作站用nearby_tile+tile_types，箱子nearby_chest，掉落物nearby_drop。workflow.watch_policy是上次设置记录，当前策略看get_state.watch。"
        + "passive_events只记录，background_events请求并行观察并保持行动；event_delivery:script用script_events消费，必要时jev_judge做本地判断。target_acquired是实际库存增长通知，当前动作继续；遵守玩家保留/使用要求，消费后更新剩余库存目标。"
        + "script_events.action提供本次暂停后的最新observation；evidence是触发时快照，action:null表示本次未暂停。动作返回的events已出队，先处理它们；空队列只说明当前没有待交付事件。"
        + "assessment附tick、障碍、route_relation及原navigation，每批最多6项；assessment_deferred表示未评估。opportunity_assess的ok仅表示查询成功，按hazards的kind、坐标、on_direct_corridor及接近/返程地形作判断，观测可能截断。"
        + "结合库存、任务和取得成本选择机会，理由存step；多格事件按物体合并，取得用真实库存或got核验。插入时暂停并保存原handle，按需resume(args)或cancel，独立防身可与移动并行。"
        + "\n恢复：script_progress get返回steps数组，原句柄在steps[i].value.handle，当前状态用action_query。uncertain核对后再retry/complete；repeatable_navigation:true允许根据no_progress现场修正后续接原step，历史失败保留。"
        + "on_failure接收完整failure，先核对现场和原动作结果，再选择推进当前进度的动作。已到洞内时从当前深度选后续，只有确认继续无路才考虑回入口。局部修复后同段JS恢复原handle。调用recover_navigation时从failure.result提取error、contact_escape.predicted_tile和trap_tiles。decision_point只附关键evidence、tick、原handle、尝试和候选；审阅期间当前动作继续，continue_action可标记当前句柄。"
        + "可从实际状态安全续跑的DAG脚本在可恢复动作失败时返回{status:'yield',continue_after:原失败句柄}。on_failure恢复同一个句柄，原动作成功后宿主立即重进原脚本。重新查询库存等状态并从剩余目标继续；对不可重放的效果先用step保存验收结果。"
        + "interrupted保留handle/events，按事件恢复；失败恢复保留已完成效果。get_state.script_workflows.last_execution及script_progress.last_segment保留上段工具次数、耗时和failure。"
        + "\n资源：game_catalog matches[].type按kind区分编号，places_tile仅证明可放置关系，exact:false须查证；frame和实际掉落核验来源。NPC材料可查npc_drop_sources，npc_find只列当前已生成NPC。"
        + "get_state.depth是原生高度层，与player.biome共同判环境。gather source_error.observations记录移除无增量证据，combat_obstructed/out_of_range的last_result.result给距离、射界、目标和伤害。"
        + "npc_combat_observe用candidate.who/npc_type，stance_cells可测其他落脚格；stance_probes的weapon_types按当前快捷栏武器许可、弹药/魔力、射程及射界测量，距离单位为格。combat_approach技能可选站位并导航，抵达后刷新身份和射界；路线安全由导航另行验证。clear_line不预测弹道。"
        + "\n整理与生存：查询和选择在行进中完成；需要交接时同段JS暂停、使用新鲜type/prefix/stack操作、核验、finally恢复。healing_items列直接治疗物，实际可用看potion_delay_ticks；last_automatic_heal是历史。"
        + "低血量是可读事件，当前动作继续。act_contact_escape表示宿主中途接管避险，contact_escape给出接管原因、时间和危险位置。重新观察后再推演，不要原样重放按键。act的state.movement_evasion与get_state的player.movement_evasion提供自保走位revision和active；revision增加表示其间有自保输入，可待落稳后从新位置继续。字段缺失按0处理。movement_capabilities.fall_forecast提供当前下坠的预计帧数、落点和摔伤，按assumption解释；landed:false是60帧边界，不是确认的落地。health_dynamics的regen_direction说明引擎当下趋势，raw不是每秒伤害；last_damage.tick区分新伤。hp_at_hook不保证扣血后血量，查当前player.hp。"
        + "contact_escape_active仅在auto_dodge许可下启用；survival_escape_reobserve表示原动作未执行且位置已变。navigation_contact_escape需结合contact_escape实际起终、落脚和危险修复局部路线，再续接原目标。"
        + "每次调用推进任务或解决未知；已知动作在JS连续执行，新事实需要模型时带证据交回。后台观察没有新决定可结束本轮，当前动作保持运行。"
        + "\n学习未知操作：act(observe:true)返回真实输入、弹射物轨迹、伤害归属及observation.id。比较短试验后用script_program保存可复用方法，结论引用实际试验ID，技能执行时读取现场参数并检验效果。";

    internal static async Task WarmUp(CancellationToken token)
    {
        var timing = Stopwatch.StartNew();
        var programs = new JsonArray(new JsonObject { ["name"] = "startup_probe", ["revision"] = 0,
            ["code"] = "return tool('get_state').ready;" });
        try
        {
            var result = await Run("return skill('startup_probe',0);", 1, (_, _) => { },
                (_, _, _) => Task.FromResult("{\"ready\":true}"), _ => Task.CompletedTask, token, programs: programs);
            DiagLog.Write($"[agent-script-warmup] ok={result["value"]?.GetValue<bool>() == true} elapsed_ms={timing.Elapsed.TotalMilliseconds:0.###}");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
    }

    public static async Task<JsonObject> Run(string source, int seconds,
        Action<string, JsonObject> validate,
        Func<string, JsonObject, CancellationToken, Task<string>> execute,
        Func<CancellationToken, Task> stop, CancellationToken token, ScriptProgress progress = null,
        Func<CancellationToken, Task<JsonObject>> observeEvent = null, JsonArray programs = null, Action<JsonObject> onResult = null,
        Action<string> registerReaction = null, JsonObject programInput = null, Action<JsonObject> onMotionReturn = null)
    {
        if (string.IsNullOrWhiteSpace(source) || source.Length > 16000)
            throw new ArgumentException("code必须是1..16000字符的JavaScript函数体，使用return返回结果。");
        string inputJson = programInput?.ToJsonString();
        if (inputJson?.Length > 8000) throw new ArgumentException("program input超过8000字符。");
        progress?.Begin(programInput is { Count: > 0 } ? source + "\0" + inputJson : source);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        var clock = Stopwatch.StartNew();
        var trace = new Queue<JsonNode>();
        var logs = new JsonArray();
        var logTruncations = new JsonArray();
        var toolCounts = new JsonObject();
        var skillCalls = new JsonArray();
        var movementCandidates = new HashSet<JsonObject>();
        JsonObject observedRailBoost = null;
        var equipmentTrials = new JsonArray();
        var skills = (programs ?? new JsonArray()).ToDictionary(p => p["name"].ToString(), p => p.AsObject());
        int calls = 0;
        int mainCalls = 0, handlerCalls = 0, reactionCount = 0;
        int? highestPermanentHealth = null;
        int mainSkillCalls = 0, handlerSkillCalls = 0;
        ScriptProgress handlerProgress = null;
        Reactions session = null;
        var reactionReports = new Queue<JsonNode>();
        bool inTool = false;
        bool inputEffects = false;
        Exception hostFailure = null;
        JsonObject wake = null;
        JsonObject lastFailure = null, handlerFailure = null;
        string intentOwner = Guid.NewGuid().ToString("N");
        var intentDisplay = intentDisplays.Current;
        bool observingIntent = false;
        string Clip(string text, int limit) => text.Length <= limit ? text : text[..limit] + "…";
        JsonObject Report(string error, string detail, JsonNode value = null, int? omittedOutputChars = null)
        {
            lock (intentDisplay)
                if (intentDisplay.Status is { } status && status["owner"]?.ToString() == intentOwner)
                {
                    status["status"] = error == null ? status["status"]?.ToString() ?? "returned" : "interrupted";
                    status["current"] = null;
                }
            foreach (var call in skillCalls.Where(call => call["status"]?.ToString() == "running"))
            {
                call["status"] = "interrupted";
                call["elapsed_ms"] = clock.ElapsedMilliseconds - call["started_ms"].GetValue<long>();
                call["tool_calls"] = calls - call["tool_calls_before"].GetValue<int>();
                call["result"] = new JsonObject { ["error"] = error ?? "skill_did_not_return" };
            }
            var result = new JsonObject
            {
                ["ok"] = error == null, ["error"] = error, ["detail"] = detail,
                ["value"] = value, ["tool_calls"] = calls, ["elapsed_ms"] = clock.ElapsedMilliseconds,
                ["input_effects"] = inputEffects,
                ["tool_counts"] = toolCounts.DeepClone(),
                ["reaction_count"] = reactionCount, ["reactions"] = new JsonArray(reactionReports.ToArray()),
                ["skill_calls"] = skillCalls,
                ["trace"] = new JsonArray(trace.ToArray()), ["logs"] = logs, ["log_truncations"] = logTruncations,
                ["failure"] = lastFailure?.DeepClone()
            };
            if (omittedOutputChars.HasValue) result["output_limit"] = new JsonObject
                { ["characters"] = omittedOutputChars.Value, ["limit"] = 16000, ["body_completed"] = true, ["value_omitted"] = true };
            if (observedRailBoost != null) result["rail_boost_evidence"] = observedRailBoost;
            if (equipmentTrials.Count > 0)
            {
                result["equipment_trials"] = equipmentTrials;
                result["learning_review"] = "When learning equipment, verify each observed effect and bind missing techniques via script_program combat, including travel suitability. An input receipt alone is not success.";
            }
            progress?.End(result);
            if (progress != null) result["workflow"] = progress.Summary();
            onResult?.Invoke(result);
            return result;
        }
        try
        {
            return await Task.Run(() =>
            {
                var reactions = session = new Reactions();
                CurrentReactions.Value = reactions;
                using var engine = new Engine(options =>
                {
                    options.Strict().LimitMemory(32_000_000).MaxStatements(50000)
                        .Constraint(new ScriptCancellation(budget.Token));
                    options.Host.StringCompilationAllowed = false;
                    options.Constraints.MaxRecursionDepth = 64;
                    options.Constraints.MaxArraySize = 100000;
                    options.Constraints.RegexTimeout = TimeSpan.FromMilliseconds(100);
                });
                engine.SetValue("__gameJsonLength", new Func<string, int>(json => JsonNode.Parse(json).ToJsonString().Length));
                engine.SetValue("__gameOn", new Action<string, Jint.Native.JsValue, bool>((kind, handler, append) =>
                {
                    if (kind is not ("nearby_tile" or "nearby_chest" or "nearby_drop" or "nearby_npc_killed"
                        or "inventory_full" or "target_acquired" or "low_health" or "honey_slowdown" or "ammo_low"
                        or "boss_appeared" or "boss_warning" or "tick" or "action_failed" or "player_message"))
                        throw new ArgumentException("on不支持此事件：" + kind);
                    if (reactions.Handling) throw new InvalidOperationException("事件处理期间不能注册处理函数。");
                    reactions.Register(kind, notice =>
                    {
                        engine.Constraints.Reset();
                        try
                        {
                            var decision = JsonNode.Parse(engine.Invoke(handler, notice.ToJsonString()).AsString())?.AsObject();
                            if (kind == "action_failed" && handlerFailure?["evidence"] is JsonObject failed
                                && decision?["retry"]?.GetValue<bool>() != true)
                            {
                                var attempt = new JsonObject { ["tool"] = handlerFailure["tool"]?.DeepClone() };
                                foreach (string field in new[] { "error", "reason", "outcome", "arrival", "last_cell", "placed" })
                                    if (failed[field] != null) attempt[field] = failed[field].DeepClone();
                                if (failed["contact_escape"]?["predicted_tile"] is JsonObject tile)
                                    attempt["predicted_tile"] = tile.DeepClone();
                                decision ??= new JsonObject();
                                decision["recovery_failure"] = attempt;
                                if (decision["agent_review"]?["evidence"] is JsonObject evidence)
                                    evidence["recovery_failure"] = attempt.DeepClone();
                            }
                            return decision;
                        }
                        finally { engine.Constraints.Reset(); }
                    }, append);
                    registerReaction?.Invoke(kind);
                }));
                engine.SetValue("__gameHandling", new Action<bool, string>((value, facts) =>
                {
                    reactions.Handling = value;
                    if (value)
                    {
                        handlerCalls = handlerSkillCalls = 0; reactionCount++;
                        handlerFailure = null;
                        handlerProgress = new ScriptProgress(); handlerProgress.Begin();
                    }
                    else if (handlerProgress != null)
                    {
                        handlerProgress.End(new JsonObject { ["value"] = JsonNode.Parse(facts), ["failure"] = handlerFailure });
                        reactionReports.Enqueue(handlerProgress.Summary());
                        if (reactionReports.Count > 8) reactionReports.Dequeue();
                        handlerProgress = null;
                    }
                }));
                engine.SetValue("__gameTool", new Func<string, string, bool, string>((name, json, movementOnly) =>
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (observeEvent != null)
                    {
                        wake ??= observeEvent(budget.Token).GetAwaiter().GetResult();
                        if (wake != null) throw hostFailure = new InvalidOperationException("host_event_pending");
                    }
                    if (name is "run_script" or "ask") throw new InvalidOperationException("脚本内禁止嵌套run_script或ask；需要决策时return交回模型。");
                    if (json == null || json.Length > 32000) throw new ArgumentException("工具参数超过32000字符。");
                    var args = JsonNode.Parse(json) as JsonObject ?? throw new ArgumentException("工具参数必须是JSON对象。");
                    if (movementOnly && !ScriptLibrary.MovementOnly(name, args))
                        throw new ArgumentException("Travel skills may only read state and press movement keys.");
                    if (name == "action_control" && args["command"] == null && args["action"]?.ToString() == "resume")
                    {
                        args["command"] = "resume";
                        args.Remove("action");
                    }
                    if (observingIntent && (!PreparationOnly("tool(" + JsonValue.Create(name).ToJsonString() + ",{});")
                        || name == "game_api" || name == "script_program" && args["operation"]?.ToString() is not ("get" or "list" or "example")))
                        throw new InvalidOperationException("intent observation and verification callbacks are read-only: " + name);
                    bool handling = reactions.Handling;
                    ref JsonObject failure = ref (handling ? ref handlerFailure : ref lastFailure);
                    try { validate(name, args); }
                    catch (ArgumentException error)
                    {
                        var validationFailure = new JsonObject { ["tool"] = name, ["args"] = args.DeepClone(),
                            ["evidence"] = new JsonObject { ["error"] = "invalid_tool_arguments", ["detail"] = error.Message,
                                ["executed"] = false, ["tool_schema"] = (error.Data["tool_schema"] as JsonNode)?.DeepClone() } };
                        if (failure == null) failure = validationFailure;
                        else failure["validation_failure"] = validationFailure;
                        throw;
                    }
                    if ((reactions.Handling ? handlerCalls++ : mainCalls++) >= 100)
                        throw hostFailure = new InvalidOperationException("脚本或单次事件处理达到100次工具调用上限。");
                    calls++;
                    string activity = name == "action_control" ? name + "." + args["command"]
                        : name == "script_program" ? name + "." + args["operation"] : name;
                    toolCounts[activity] = (toolCounts[activity]?.GetValue<int>() ?? 0) + 1;
                    var entry = new JsonObject { ["step"] = calls, ["tool"] = name, ["args"] = Clip(json, 400) };
                    trace.Enqueue(entry);
                    if (trace.Count > 12) trace.Dequeue();
                    long started = clock.ElapsedMilliseconds;
                    string controlOperation = name == "control" ? args["operation"]?.ToString() : null;
                    inputEffects |= AgentControlSession.ActionTool(name) || controlOperation == "claim";
                    inTool = true;
                    (reactions.Handling ? handlerProgress : progress)?.StartCall(name, args);
                    var measuring = movementCandidates.Where(c => c["reaction"].GetValue<bool>() == handling).ToArray();
                    foreach (var call in measuring)
                    {
                        if (!ScriptLibrary.MovementOnly(name, args) || name == "act" && call["motion_attempted"] != null)
                        {
                            movementCandidates.Remove(call);
                            call.Remove("motion");
                        }
                        if (name == "act") call["motion_attempted"] = true;
                    }
                    reactions.MeasuringMotion = name == "act" && measuring.Any(movementCandidates.Contains);
                    reactions.MotionLeader = movementOnly && reactions.MeasuringMotion ? reactions.FollowObservation : null;
                    string result = reactions.Await(execute(name, args, budget.Token));
                    (reactions.Handling ? handlerProgress : progress)?.Record(name, args, result);
                    inTool = false;
                    JsonObject toolResult = null;
                    try { toolResult = JsonNode.Parse(result) as JsonObject; }
                    catch (System.Text.Json.JsonException) { }
                    if (controlOperation == "release" && toolResult?.ContainsKey("paused_action") == true)
                        inputEffects = true;
                    if (toolResult != null)
                    {
                        if (name == "act" && toolResult["observation"] is JsonObject observation &&
                            observation["inputs"] is JsonArray inputs && observation["id"] != null &&
                            inputs.FirstOrDefault(i => i["weapon"] != null &&
                                (i["use"]?.GetValue<bool>() == true || i["use_tile"]?.GetValue<bool>() == true)) is { } press)
                            equipmentTrials.Add(new JsonObject { ["observation_id"] = observation["id"].DeepClone(),
                                ["weapon"] = press["weapon"].DeepClone(), ["secondary"] = press["use_tile"]?.DeepClone(),
                                ["hits"] = observation["hits"]?.DeepClone(), ["ticks"] = observation["ticks"]?.DeepClone(),
                                ["unattributed_target_strikes"] = observation["unattributed_target_strikes"]?.DeepClone() });
                        if (name == "mod_input" && toolResult["observation_id"] != null)
                            equipmentTrials.Add(new JsonObject { ["observation_id"] = toolResult["observation_id"].DeepClone(),
                                ["key"] = toolResult["key"]?.DeepClone() });
                        if (handling && !movementOnly && name is "combat_assess" or "get_state"
                            && toolResult["teammate"] is JsonObject leader)
                            reactions.FollowObservation = leader;
                        if (name == "act" && measuring.Length > 0)
                        {
                            foreach (var call in measuring.Where(movementCandidates.Contains))
                            {
                                if (toolResult["outcome"]?.ToString() == "follow_interrupted")
                                    call["motion_interrupted"] = true;
                                if (toolResult["outcome"]?.ToString() is "detour_yielded" or "input_yielded_to_primary"
                                    || toolResult["outcome"]?.ToString() == "invariant_broken"
                                    && toolResult["observation"]?["inputs"] is JsonArray { Count: 0 })
                                    call["motion_not_started"] = true;
                                call["motion"] = ScriptLibrary.MeasuredMotion(toolResult, call["input"]);
                                if (call["motion_replay"] != null && toolResult["outcome"]?.ToString() == "timeout"
                                    && toolResult["motion_delta"] != null && toolResult["frames"]?.GetValue<int>() > 0)
                                    call["motion_timeout"] = true;
                            }
                        }
                        if (name == "interact" && args["track_mode"]?.ToString() == "boost"
                            && toolResult["outcome"]?.ToString() == "rail_boost_observed"
                            && toolResult["verified"]?.GetValue<bool>() == true)
                        {
                            var evidence = new JsonObject { ["x"] = args["x"]?.DeepClone(), ["y"] = args["y"]?.DeepClone() };
                            foreach (string field in new[] { "interact_tick", "jump_tick", "vx_before", "vx_after" })
                                evidence[field] = toolResult[field]?.DeepClone();
                            if (!reactions.Handling) observedRailBoost = evidence;
                            foreach (var call in skillCalls.Where(call => call["status"]?.ToString() == "running"
                                && call["reaction"].GetValue<bool>() == reactions.Handling))
                                call["rail_boost_evidence"] = evidence.DeepClone();
                        }
                        if (!reactions.Handling && name == "get_state"
                            && toolResult["permanent_max_health"] is JsonValue healthValue
                            && healthValue.TryGetValue<int>(out int health))
                        {
                            if (health > highestPermanentHealth) mainCalls = 0;
                            if (highestPermanentHealth == null || health > highestPermanentHealth)
                                highestPermanentHealth = health;
                        }
                        if (ScriptProgress.Failed(toolResult))
                        {
                            var facts = new JsonObject();
                            foreach (string field in new[] { "error", "detail", "outcome", "accepted", "done", "status", "reason", "state", "pos", "arrival", "progress_idle_seconds", "stationary_seconds", "distance_pixels", "best_distance_pixels", "route_cost", "best_route_cost", "movement_trace", "active_handle", "name_candidates", "requested_name", "targets", "source_rules", "source_error", "last_result", "navigation", "contact_escape", "trap_tiles", "recovery_skill", "placed", "wanted" })
                                if (toolResult[field] != null) facts[field] = toolResult[field].DeepClone();
                            if (toolResult["cells"] is JsonArray cells && cells.Count > 0) facts["last_cell"] = cells[^1]?.DeepClone();
                            failure = new JsonObject { ["tool"] = name, ["args"] = args.DeepClone(), ["evidence"] = facts };
                            foreach (var call in skillCalls.Where(call => call["status"]?.ToString() == "running"
                                && call["reaction"].GetValue<bool>() == handling))
                                call["last_failure"] = new JsonObject { ["tool"] = name, ["error"] = toolResult["error"]?.DeepClone(),
                                    ["reason"] = toolResult["reason"]?.DeepClone(), ["outcome"] = toolResult["outcome"]?.DeepClone() };
                        }
                        else if (failure?["tool"]?.ToString() == name
                            && (name != "action_control" || JsonNode.DeepEquals(failure["args"], args))) failure = null;
                    }
                    if (name == "decision_point" && toolResult?["continue_script"]?.GetValue<bool>() != true
                        || toolResult?["host_yield"]?.GetValue<bool>() == true)
                    {
                        if (name == "decision_point" && toolResult?["error"] != null)
                            throw hostFailure = new InvalidOperationException(toolResult.ToJsonString());
                        wake = toolResult;
                        throw hostFailure = new InvalidOperationException("decision_requested");
                    }
                    budget.Token.ThrowIfCancellationRequested();
                    entry["elapsed_ms"] = clock.ElapsedMilliseconds - started;
                    entry["result"] = Clip(result, 800);
                    if (result.Length > 256000)
                        throw new InvalidOperationException($"{name}返回{result.Length}字符，超过256000字符，请缩小查询范围。");
                    try { JsonNode.Parse(result); return result; }
                    catch (System.Text.Json.JsonException) { return JsonValue.Create(result).ToJsonString(); }
                }));
                engine.SetValue("__gamePrint", new Action<string>(text =>
                {
                    budget.Token.ThrowIfCancellationRequested();
                    if (logs.Count >= 20)
                    {
                        if (reactions.Handling) logs.RemoveAt(0);
                        else throw new InvalidOperationException("脚本最多print 20次。");
                    }
                    if (text?.Length > 1000) logTruncations.Add(new JsonObject
                        { ["index"] = logs.Count, ["original_chars"] = text.Length, ["retained_chars"] = 1000 });
                    logs.Add(Clip(text ?? "null", 1000));
                    if (text is { Length: <= 1000 }) AgentTools.RecordDecisionExecution(text);
                    DiagLog.Write("[script_log] " + Clip(text ?? "null", 1000));
                }));
                engine.SetValue("__gameIntent", new Action<string, bool>((json, observing) =>
                {
                    budget.Token.ThrowIfCancellationRequested();
                    observingIntent = observing;
                    if (json.Length == 0) return;
                    var state = JsonNode.Parse(json).AsObject(); state["owner"] = intentOwner;
                    CurrentIntent.Value = state["current"]?["id"]?.ToString();
                    progress?.RecordIntents(state);
                    lock (intentDisplay)
                    {
                        if (JsonNode.DeepEquals(intentDisplay.Status, state)) return;
                        intentDisplay.Status = state;
                    }
                    DiagLog.Write("[local_intents] " + state.ToJsonString());
                }));
                engine.SetValue("__gameNavigationCondition", new Action<bool>(value => reactions.NavigationConditionMet = value));
                engine.SetValue("__stepEnter", new Func<string, string>(id =>
                    ((reactions.Handling ? handlerProgress : progress) ?? throw new InvalidOperationException("step需要run_script.workflow。 ")).Enter(id).ToJsonString()));
                engine.SetValue("__stepComplete", new Action<string, string>((id, json) =>
                    (reactions.Handling ? handlerProgress : progress).Complete(id, JsonNode.Parse(json)?["value"])));
                engine.SetValue("__skillEnter", new Func<string, int, string, int, string, string, int>((name, revision, input, inputSize, key, motionHash) =>
                {
                    budget.Token.ThrowIfCancellationRequested();
                    int count = reactions.Handling ? ++handlerSkillCalls : ++mainSkillCalls;
                    if (count > 64) throw hostFailure = new InvalidOperationException($"单次脚本或事件的技能调用为{count}次，上限64次。");
                    if (!reactions.Handling && inputSize > 8000)
                        throw hostFailure = new InvalidOperationException($"技能input为{inputSize}字符，上限8000字符。");
                    if (skillCalls.Count >= 64 && skillCalls.All(call => call["status"]?.ToString() != "running")) skillCalls.Clear();
                    var saved = skills[name];
                    string executedCode = revision == saved["revision"].GetValue<int>() ? saved["code"].ToString() : saved["builtin_code"].ToString();
                    var record = new JsonObject { ["name"] = name, ["revision"] = revision,
                        ["source_sha256"] = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                            System.Text.Encoding.UTF8.GetBytes(executedCode))),
                        ["key"] = key, ["status"] = "running", ["reaction"] = reactions.Handling,
                        ["started_ms"] = clock.ElapsedMilliseconds, ["tool_calls_before"] = calls };
                    if (motionHash.Length > 0 && record["source_sha256"].ToString() != motionHash)
                        throw new ArgumentException("Travel skill source changed.");
                    if (motionHash.Length > 0) record["motion_replay"] = true;
                    if (input.Length != 0) record["input"] = JsonNode.Parse(input);
                    else record["input_omitted_chars"] = inputSize;
                    if (revision > 0 && record["input"] is JsonObject && (motionHash.Length > 0 || saved["usage"] != null))
                        movementCandidates.Add(record);
                    skillCalls.Add(record);
                    return skillCalls.Count - 1;
                }));
                engine.SetValue("__skillExit", new Func<int, string, bool>((index, outcome) =>
                {
                    var call = skillCalls[index];
                    call["status"] = "returned";
                    call["elapsed_ms"] = clock.ElapsedMilliseconds - call["started_ms"].GetValue<long>();
                    call["tool_calls"] = calls - call["tool_calls_before"].GetValue<int>();
                    call["result"] = JsonNode.Parse(outcome);
                    movementCandidates.Remove(call.AsObject());
                    if (call["motion_replay"] != null || call["motion"] != null) onMotionReturn?.Invoke(call.AsObject());
                    return call["motion_not_started"]?.GetValue<bool>() == true;
                }));
                string skillSource = string.Join(",", skills.Select(pair =>
                {
                    string BuildFunction(string code, int revision)
                    {
                        try { Engine.PrepareScript(ScriptLibrary.FunctionSource(code)); }
                        catch (ScriptPreparationException error)
                        {
                            code = "throw new Error(" + System.Text.Json.JsonSerializer.Serialize(
                                $"program_invalid_syntax: {pair.Key} revision={revision}: {error.Message}") + ");";
                        }
                        return "function(input){\n" + code + "\n}";
                    }
                    int revision = pair.Value["revision"].GetValue<int>();
                    string builtin = pair.Value["builtin_code"] is JsonValue code ? ",builtin:" + BuildFunction(code.ToString(), 0) : "";
                    return System.Text.Json.JsonSerializer.Serialize(pair.Key) + ":{revision:" + revision
                        + ",run:" + BuildFunction(pair.Value["code"].ToString(), revision) + builtin + "}";
                }));
                string parameter = inputJson == null ? "" : "input";
                string argument = inputJson == null ? "" : "parse(" + JsonValue.Create(inputJson).ToJsonString() + ")";
                string wrapper = """
                    (function(call, log, enter, complete, enterSkill, exitSkill, register, setHandling, setIntent, setNavigationCondition) {
                        delete globalThis.__gameTool;
                        delete globalThis.__gamePrint;
                        delete globalThis.__stepEnter;
                        delete globalThis.__stepComplete;
                        delete globalThis.__skillEnter;
                        delete globalThis.__skillExit;
                        delete globalThis.__gameOn;
                        delete globalThis.__gameHandling;
                        delete globalThis.__gameIntent;
                        delete globalThis.__gameNavigationCondition;
                        const stringify = JSON.stringify;
                        const parse = JSON.parse;
                        const handlers = new Map();
                        let handling = false;
                        let navigationCondition = null;
                        const dispatch = event => {
                            handling = true;
                            setHandling(true, '{}');
                            let value;
                            try {
                                if (event.kind === 'tick' && event.execution?.tool === 'nav_to' && navigationCondition?.()) {
                                    setNavigationCondition(true);
                                    value = {handled:true,condition_met:true};
                                } else value = handlers.get(event.kind)(event);
                                return value;
                            }
                            finally { handling = false; setHandling(false, stringify(value) ?? '{}'); }
                        };
                        const policyInheritance = new Map();
                        const on = (kind, handler, options = {}) => {
                            if (typeof handler !== 'function') throw new Error('on需要事件名和处理函数');
                            const previous = handlers.get(kind);
                            const append = options.append === true && (!previous || policyInheritance.get(kind) === true);
                            policyInheritance.set(kind, append);
                            handlers.set(kind, options.append && previous ? event => {
                                const first = previous(event);
                                if (first?.handled === false || first?.retry === true) return first;
                                return {...first, ...handler(event, first)};
                            } : handler);
                            register(kind, json => stringify(dispatch(parse(json))) ?? '{}', append);
                        };
                        let movementOnly = false, movementReceipt = null, movementEntry = null;
                        const tool = (name, args = {}) => {
                            if (name === 'step') throw new Error('step是JS内置函数，不是游戏API。请直接写step(id, () => valueOrAction)，不要写tool("step", ...)。修正调用并沿用原workflow，已完成步骤不会重做。');
                            if (movementOnly && name === 'act' && movementReceipt)
                                throw new Error('Only one observed movement may run per travel decision.');
                            let result = parse(call(name, stringify(args), movementOnly));
                            if (movementOnly && name === 'act') movementReceipt = result;
                            if (movementOnly && name === 'get_state' && result?.player && !movementReceipt) {
                                const {tick,on_ground,dash,vel} = result.player;
                                movementEntry = {tick,on_ground,dash,vel};
                            }
                            if (!handling && handlers.has('action_failed') && result &&
                                (result.error || result.ok === false || result.accepted === false || ['interrupted','interrupted_by_death','no_progress','inventory_full'].includes(result.outcome))) {
                                const decision = dispatch({kind:'action_failed',tool:name,args,result});
                                if (decision?.retry === true) result = parse(call(name, stringify(args), movementOnly));
                                else if (decision?.agent_review) {
                                    const {reason, evidence} = decision.agent_review;
                                    call('decision_point', stringify({reason,evidence}), movementOnly);
                                }
                            }
                            if (name !== 'get_state' || result === null || typeof result !== 'object') return result;
                            return new Proxy(result, {
                                get(target, key, receiver) {
                                    if (key === 'error' && !Reflect.has(target, key)) return null;
                                    if (typeof key === 'string' && key !== 'then' && key !== 'toJSON' && !Reflect.has(target, key))
                                        throw new Error('get_state.' + key + ' 不存在；请使用实际结构，根字段：' + Object.keys(target).join(','));
                                    return Reflect.get(target, key, receiver);
                                }
                            });
                        };
                        const print = value => log(typeof value === 'string' ? value : stringify(value));
                        const navigate_until = (args, ready) => {
                            if (handling || navigationCondition) throw new Error('navigate_until needs the script main body');
                            if (typeof ready !== 'function') throw new Error('navigate_until needs a readonly readiness predicate');
                            const check = () => {
                                setIntent('', true);
                                try {
                                    const value = ready();
                                    if (typeof value !== 'boolean') throw new Error('navigation readiness must return boolean');
                                    return value;
                                } finally { setIntent('', false); }
                            };
                            if (check()) return {outcome:'condition_met',condition_met:true};
                            if (!handlers.has('tick')) on('tick', () => ({handled:true}), {append:true});
                            navigationCondition = check;
                            setNavigationCondition(false);
                            try { return tool('nav_to', args); }
                            finally { navigationCondition = null; setNavigationCondition(false); }
                        };
                        let stepPrefix = '';
                        const step = (id, action) => {
                            id = stepPrefix + id;
                            const saved = parse(enter(id));
                            if (!saved.execute) return saved.value;
                            const value = action();
                            if (value && typeof value.then === 'function') throw new Error('step不支持Promise');
                            const json = stringify({value});
                            if (json.length > 8000) throw new Error('step返回值超过8000字符');
                            complete(id, json);
                            return value;
                        };
                        const navigation_failure = event => {
                            const result = event.result ?? {};
                            const nested = result.last_result?.result?.navigation ?? result.navigation;
                            const nav = nested ?? result;
                            if (result.outcome === 'interrupted_by_death' || nav.outcome === 'interrupted_by_death'
                                || nav.error === 'navigation_interrupted_by_death') return null;
                            const failedArrival = (nav.done === false || nav.error) && nav.arrival?.target && nav.arrival.check;
                            if (nav.done === true || nav.condition_met === true
                                || !nested && !failedArrival && event.tool !== 'nav_to' && !['navigation_near_trap','navigation_contact_escape'].includes(nav.error))
                                return null;
                            const destination = event.tool === 'nav_to' ? {...event.args} : {};
                            if (nav.arrival?.target)
                                Object.assign(destination, nav.arrival.target, {mode: nav.arrival.mode === 'reach' ? 'interact' : nav.arrival.mode ?? destination.mode});
                            return {error:nav.error ?? nav.outcome, destination, tool:event.tool, navigation:nav,
                                tile:nav.contact_escape?.predicted_tile, traps:nav.trap_tiles};
                        };
                        const programs = {
                    """ + skillSource + """
                        };
                        const skill = (name, revision, input = {}, key = name, motionHash = '') => {
                            if (!Object.hasOwn(programs, name)) throw new Error('unknown_saved_skill: ' + name);
                            const program = programs[name];
                            const run = program.revision === revision ? program.run : revision === 0 ? program.builtin : null;
                            if (!run) throw new Error('program_revision_conflict: ' + name + ' actual=' + program.revision);
                            if (typeof key !== 'string' || !key.length) throw new Error('skill key needs a stable nonempty string');
                            const previous = stepPrefix;
                            stepPrefix += key + '/';
                            const priorMovement = movementOnly;
                            if (motionHash && !priorMovement) movementReceipt = movementEntry = null;
                            try {
                                const snapshot = stringify(input);
                                const index = enterSkill(name, revision, snapshot.length <= 8000 ? snapshot : '', snapshot.length, stepPrefix, motionHash);
                                movementOnly = priorMovement || !!motionHash;
                                const value = run(input);
                                if (value && typeof value.then === 'function') throw new Error('skill不支持Promise');
                                const facts = {};
                                if (value && typeof value === 'object') {
                                    for (const field of ['status','reason','error','outcome'])
                                        if (Object.hasOwn(value, field) && typeof value[field] === 'string') facts[field] = value[field].slice(0,192);
                                    for (const field of ['ok','progress','done'])
                                        if (Object.hasOwn(value, field) && typeof value[field] === 'boolean') facts[field] = value[field];
                                }
                                const notStarted = exitSkill(index, stringify(facts));
                                return motionHash ? {value,act:movementReceipt,entry:movementEntry,notStarted} : value;
                            } finally { stepPrefix = previous; movementOnly = priorMovement; }
                        };
                    """ + "const intentMemory=" + (progress?.IntentMemory?.ToJsonString() ?? "{}") + ";\n" + IntentRuntime
                    + $"\nconst value = (function({parameter}) {{\n{source}\n}})({argument});\n" + """
                        if (value && typeof value.then === 'function') throw new Error('使用同步tool调用，不支持Promise返回');
                        const result = stringify({value});
                        return result;
                    })(__gameTool, __gamePrint, __stepEnter, __stepComplete, __skillEnter, __skillExit, __gameOn, __gameHandling, __gameIntent, __gameNavigationCondition)
                    """;
                var output = engine.Evaluate(wrapper).AsString();
                if (hostFailure != null) throw hostFailure;
                budget.Token.ThrowIfCancellationRequested();
                var parsed = JsonNode.Parse(output);
                if (output.Length > 16000)
                {
                    ReferenceActions(parsed);
                    if (parsed.ToJsonString().Length > 16000 && parsed["value"] is JsonObject review
                        && review["status"]?.ToString() == "needs_review")
                    {
                        var summary = new JsonObject { ["evidence_omitted"] = true };
                        foreach (string field in new[] { "status", "reason", "error", "outcome", "handle", "task_node" })
                            if (review[field] is JsonValue fact && fact.ToJsonString().Length <= 512)
                                summary[field] = fact.DeepClone();
                        parsed["value"] = summary;
                    }
                    if (parsed.ToJsonString().Length > 16000)
                        return Report(lastFailure == null ? "script_result_too_large" : "tool_failed",
                            "脚本主体已执行，但返回值超过16000字符，已省略；这不是任务完成或动作回滚。先用action_query/get_state/script_progress核对实际效果与原句柄，只返回所需字段，不要重跑已执行动作。",
                            omittedOutputChars: output.Length);
                }
                var value = parsed?["value"]?.DeepClone();
                return Report(lastFailure != null && value == null ? "tool_failed" : null,
                    lastFailure != null && value == null ? "工具失败未处理；返回完整失败证据以修复。" : "脚本执行结束；任务是否完成仍由task_step verify检查。", value);
            }, token);
        }
        catch (Exception) when (token.IsCancellationRequested)
        {
            Report("cancelled", "执行被取消，未完成步骤需要核对实际状态。");
            throw new OperationCanceledException(token);
        }
        catch (Exception error)
        {
            if (wake != null)
                return Report(lastFailure == null ? null : "tool_failed",
                    lastFailure == null ? "当前脚本段已让出控制；未完成step需核对。"
                        : "交回模型时仍有未解决的工具失败；读取failure，不得把请求或脚本文字当作执行成功。", new JsonObject
                { ["status"] = "yield", ["wake"] = wake.DeepClone() });
            string cleanup = null;
            if (inTool)
            {
                try { await stop(token); }
                catch (Exception) when (token.IsCancellationRequested)
                {
                    Report("cancelled", "清理期间被取消，步骤需要核对。");
                    throw new OperationCanceledException(token);
                }
                catch (Exception failure) { cleanup = failure.Message; }
            }
            var result = Report(budget.IsCancellationRequested || error is TimeoutException ? "script_timeout" : "script_failed",
                Clip(error.GetType().Name + ": " + error.Message, 2000));
            if (cleanup != null) result["cleanup_error"] = cleanup;
            return result;
        }
        finally { if (session != null) session.Retire(() => { }); }
    }

    static int ReferenceActions(JsonNode node)
    {
        if (node is JsonObject action && action["handle"] is JsonValue && action["tool"] is JsonValue
            && action["status"] is JsonValue && action["attempt"] is JsonValue
            && action.ContainsKey("args") && action.ContainsKey("observation") && action.ContainsKey("result"))
        {
            foreach (string field in action.Select(field => field.Key).Where(field => field is not
                ("handle" or "tool" or "status" or "attempt" or "task_node")).ToArray()) action.Remove(field);
            action["detail_tool"] = "action_query";
            action["referenced"] = true;
            return 1;
        }
        if (node is JsonObject obj) return obj.Sum(field => ReferenceActions(field.Value));
        if (node is JsonArray array) return array.Sum(ReferenceActions);
        return 0;
    }
}
