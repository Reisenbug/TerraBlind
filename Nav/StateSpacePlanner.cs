using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using RankEdge = (TerraBlind.StateSpacePlanner.SSNode next, System.Collections.Generic.List<TerraBlind.PhysicsSimulator.ControlInput> frames, float cost, bool pillar, System.Collections.Generic.List<(int, int)> digTiles);

namespace TerraBlind
{
    // State-space physics search: node = real physics state, expansion = enumerate inputs × simulate.
    // Standalone prototype; does not touch the grid A*.
    public static class StateSpacePlanner
    {
        const float VxQuant = 0.5f;
        const float WalkStridePx = 112f; // one walk edge spans ~a jump's horizontal reach (maxRun*jumpHeight/gravity) so walk/jump edges are cost-comparable; 24px died in the accel ramp and made walk look slow
        const int   MaxExpansions = 20000;
        const int   LegSubgoalCells = 80; // rolling: each leg targets a SUBGOAL this many cells ahead along the field gradient (reachable → A* finds it fast, like a manual single-point nav), not the far final goal
        const int   MaxSegFrames = 1200; // high enough that slow water descents reach the floor; still a fuse vs non-terminating edges
        const int   MaxPlanSpanCells = 200; // refuse to plan if goal is farther than this in x or y, BuildField would hang
        const int   HoldStep = 2;
        // weighted A*: f = g + w·h. w>1 trades a little path optimality for far fewer expansions,
        // which is what makes the deep climb plans (exp~5000) affordable.
        const float HeuristicWeight = 1.0f;

        // ASSUMPTION: Player.jumpHeight is the hold-frame cap and accessories raise it.
        // Reading it (vs hardcoding 15) keeps planning correct as gear changes.
        static int[] BuildHoldOptions()
        {
            int maxHold = Player.jumpHeight > 0 ? Player.jumpHeight : 15;
            var opts = new List<int> { 0 };
            for (int h = HoldStep; h < maxHold; h += HoldStep) opts.Add(h);
            opts.Add(maxHold);
            return opts.ToArray();
        }

        public struct SSNode
        {
            public float Px, Py, Vx, Vy;
            public bool Grounded;
            public bool ExactDigFooting;
            internal MineDir? HorizontalDig;
            internal Point? HookAnchor;
        }

        struct CellKey : IEquatable<CellKey>
        {
            public int Cx, Cy; public bool G;
            public Point? HookAnchor;
            public bool Equals(CellKey o) => Cx == o.Cx && Cy == o.Cy && G == o.G && HookAnchor == o.HookAnchor;
            public override int GetHashCode() => HashCode.Combine(Cx, Cy, G, HookAnchor);
        }

        // 挖/放的落点只能用这个:那些格子还没被改,StandCell 的 BodyFits 会拿改造前的世界去判它。
        internal static (int cx, int cy) RawCell(float px, float py)
            => ((int)((px + PhysicsSimulator.PlayerW / 2f) / 16f), (int)((py + PhysicsSimulator.PlayerH - 1f) / 16f));

        // 站哪一格 = 脚占的那个空气格。中心列得身体真放得下才算数:0.7px 探进头顶实心的那列就被标成站在里面,
        // 而那格 H 是按挖算的,跳跃白嫖了它 → (800,937)↔(801,937) 边界震荡。
        internal static (int cx, int cy) StandCell(float px, float py)
        {
            int cy = (int)((py + PhysicsSimulator.PlayerH - 1f) / 16f);
            int cx = (int)((px + PhysicsSimulator.PlayerW / 2f) / 16f);
            int leftCol = (int)(px / 16f);
            int rightCol = (int)((px + PhysicsSimulator.PlayerW - 1f) / 16f);
            int other = cx == leftCol ? rightCol : leftCol;
            // 站在砖的边缘时中心列可能是悬空那一列:身体压在隔壁列的砖上,人站得住,可这个格号一报出去,
            // 找支撑的代码全查空气,一条边都发不出来 → "walled in"((3082,805) 脚下的砖其实在 3081)。
            if (BodyFits(cx, cy) && (HasSupport(cx, cy + 1) || other == cx || !HasSupport(other, cy + 1)))
                return (cx, cy);
            // 只吸附到既放得下身体、脚下又有支撑的列。挖的落点(规划时砖还在,中心列判"放不下")要是被吸到
            // 隔壁没地板的悬崖列就废了。那种情况保留中心列。
            if (other != cx && BodyFits(other, cy) && HasSupport(other, cy + 1)) return (other, cy);
            return (cx, cy);
        }

        // 和场的 StepCost 用同一套身体包络:脚那行可以是斜坡/半砖(DigSolid 曾把每次站斜坡都误判成不合身),
        // 上面几行任何实心都挡,脚陷进斜坡 6-16px 时头会顶到第 4 行(42+6 > 48)。
        static bool BodyFits(int c, int cy)
        {
            if (PathPlanner.IsBlockPublic(c, cy)) return false;
            if (DigSolid(c, cy - 1) || DigSolid(c, cy - 2)) return false;
            if (DigSolid(c, cy) && DigSolid(c, cy - 3)) return false;   // DigSolid but not IsBlock = slope/half footing
            return true;
        }

        // 推进到【下次重规划真正会读到的那个状态】:RecedingNav 在帧跑完且 vy==0 后的第一 tick 重规划,中间至少一个 idle 步。
        // 标最后一帧会撒谎。残余 vx 把人滑过格子边界,计划"到达"了一个事后永远读不到的格 ((800,937) 幽灵震荡)。
        const int SettleMaxFrames = 120;
        static SSNode? SettleNode(SSNode n, PhysicsSimulator.Params ph, SSNode origin, List<PhysicsSimulator.ControlInput> frames)
        {
            var s = new PhysicsSimulator.State { Px = n.Px, Py = n.Py, Vx = n.Vx, Vy = n.Vy, Grounded = n.Grounded };
            var idle = new PhysicsSimulator.ControlInput();
            var player = Main.LocalPlayer;
            bool protectedFall = FallSafety.Immune(player) || NavigationSurvival.CanMitigateFall(player), followingFall = false;
            int fallStart = 0;
            for (int f = 0; f < SettleMaxFrames; f++)
            {
                s = PhysicsSimulator.Step(s, idle, ph);
                if (s.UnstableSupport || BodyTouchesLava(s.Px, s.Py)) return null;
                var position = new Vector2(s.Px, s.Py);
                if (!protectedFall && !followingFall && (!n.Grounded || !s.Grounded))
                {
                    if (!FallSafety.SafeTrajectory(player, new Vector2(origin.Px, origin.Py), frames, out fallStart))
                        return null;
                    followingFall = true;
                }
                if (s.Grounded)
                {
                    if (followingFall && FallSafety.LandingDamage(player, position, fallStart) > 0) return null;
                    return new SSNode { Px = s.Px, Py = s.Py, Vx = s.Vx, Vy = s.Vy, Grounded = true };
                }
                if (followingFall) fallStart = FallSafety.ResetDistance(player, position, fallStart, s.Vy, frames.Count + f + 1);
            }
            return null;
        }

        // support includes platforms (solidTop), unlike DigSolid
        static bool HasSupport(int x, int y)
        {
            if (Predicates.IsSolid(x, y)) return true;
            var player = Main.LocalPlayer;
            return player != null && player.gravDir == 1 && (player.waterWalk || player.waterWalk2)
                && WorldGen.InWorld(x, y) && Main.tile[x, y].LiquidType == Terraria.ID.LiquidID.Water
                && Main.tile[x, y].LiquidAmount > 0 && Main.tile[x, y - 1].LiquidAmount == 0;
        }

        static CellKey Cell(SSNode s)
        {
            var (cx, cy) = StandCell(s.Px, s.Py);
            return new CellKey { Cx = cx, Cy = cy, G = s.Grounded, HookAnchor = s.HookAnchor };
        }

        struct Label { public float G, Vx, Vy; }

        // TEMP scan profiler: which edge type eats the search. reset per Plan, dumped after jptally. T<name>(()=>expr).
        [ThreadStatic] static Dictionary<string, (int n, long ticks, long bytes)> profile;
        static Dictionary<string, (int n, long ticks, long bytes)> _prof => profile ??= new();
        static T Prof<T>(string k, System.Func<T> f)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            long bytes = GC.GetAllocatedBytesForCurrentThread();
            var r = f();
            var c = _prof.GetValueOrDefault(k);
            _prof[k] = (c.n + 1, c.ticks + System.Diagnostics.Stopwatch.GetTimestamp() - t0,
                c.bytes + GC.GetAllocatedBytesForCurrentThread() - bytes);
            return r;
        }
        static void DumpProf()
        {
            double f = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
            var sb = new System.Text.StringBuilder("[ss-prof]");
            foreach (var kv in _prof) sb.Append($" {kv.Key}={kv.Value.n}x/{kv.Value.ticks * f:0.##}ms/{kv.Value.bytes}B");
            DiagLog.Write(sb.ToString());
        }

        // 同格里 g 不更贵、可用速度不更小的标签支配掉对方,这是防止一格囤几百个 vx 变体的关键。
        // 别把落地格的 vx 变体压成"只留最便宜":斜坡连滑要靠上一步的残速接力,试过,会切断链子。
        static bool Dominated(List<Label> labels, float g, float vx, float vy)
        {
            // vx 按桶量化:平地走出来的 vx 是连续谱且互不支配(vx 越高 g 越贵),一格能囤几百个变体 → 直走重展开 8844 次。
            // 同桶同号更便宜就支配;斜坡连滑要的那个高速桶仍然活着。
            int vb = (int)(MathF.Abs(vx) / VxQuant);
            foreach (var l in labels)
            {
                if (l.G <= g + 0.01f && MathF.Sign(l.Vx) == MathF.Sign(vx)
                    && (int)(MathF.Abs(l.Vx) / VxQuant) >= vb && MathF.Abs(l.Vy - vy) < VxQuant)
                    return true;
            }
            return false;
        }

        // one candidate action considered at a decision point (for the receding viz). Cx/Cy = landing cell.
        public struct Cand { public int Cx, Cy, H, Cost; public string Kind; public bool Descends; }

        public class SSResult
        {
            public bool Found;
            public bool BlockedByCycle;
            public int Expansions;
            public double Millis;
            public List<(float px, float py)> Path = new();
            public List<PathSeg> Segments = new();
            public List<PhysicsSimulator.ControlInput> ExecFrames = new();
            public bool NativeVerified;
            public bool EscapeSegment;
            public float BestPx, BestPy, BestDx, BestDy;
            public float StartPx, StartPy; // the player position this plan was computed from (for lookahead frame realignment)
            public bool Partial;           // true = this leg stops at the nearest grounded node, NOT the final goal (roll again from there)
            internal bool BlockedByHazard;
            internal bool RequireFrameReplay;
            internal bool StartupSegment;
            internal bool ControlledDive;
            internal bool KeepSubmerged;
            internal int? EscapeRouteCost;
            public List<(float px, float py)> Explored = new();
            public int GoalWx, GoalWy; // goal after snapping to a standable cell
            public List<ExecStep> Steps = new(); // ordered edges for edge-by-edge execution (frame replay or pillar macro)
            public float CostFrames;       // this action's cost in frames (walk/jump frame count, or pillar/dig frame-equivalent), caller uses it as the time denominator for progress-efficiency stuck detection
            public int CurH;               // field H at the cell this plan started from (loop-detector progress signal)
            public int Altered;            // tiles this edge digs/places/pillars, field-staleness accumulator input
        }

        // one path edge to execute: a frame-replay move (Frames!=null) or the pillar macro (Pillar=true → drive
        // SkillExecutor.StartPillarJump to TargetCy). TargetCx/Cy = the landing cell.
        public class ExecStep
        {
            public bool Pillar;
            public bool Bridge;   // 长 bridge:沿脚下那行铺到 TargetCx
            public bool Dig;
            public MineDir DigDir;
            // 挖之前先站到这一列(-1=就地挖)。脚下有一列挖不动时,侧身一格压着的列常常就全挖得动了
            // 那一步是这条边的一部分,不站过去就等于站在原地挖旁边的洞,白挖
            public int DigStandCx = -1;
            public (int Left, int Right)? DigFootprint;
            public int TargetCx, TargetCy;
            public float LandPx, LandPy;   // 规划落点的像素值:格号是取整后的结论,查落点偏差要看这个
            public List<PhysicsSimulator.ControlInput> Frames;
            public List<(int wx, int wy)> MineTiles;
            internal List<(int wx, int wy)> PlannedHeadroom;
            // 【重跑要用原始的 dir/hold】:从被改写过的 Frames 里数 Jump 会越数越短
            // (54→24→11),最后跳一半帧就用尽,人在空中没了输入直接掉下去
            public int JumpHold = -1;
            public int MoveDir;
        }

        // edge type for per-edge偏离 grouping in logs (move/jump/jumpPlace/dig/pillar): grep one label, awk by kind.
        static string EdgeKind(ExecStep st)
        {
            if (st.Bridge) return "bridge";
            if (st.Pillar) return "pillar";
            if (st.Dig) return $"dig{st.DigDir}";
            if (st.Frames == null || st.Frames.Count == 0) return "empty";
            if (st.Frames[0].Grapple.HasValue) return "grapple";
            bool place = st.Frames.Exists(fr => fr.Place);
            bool jump = st.Frames.Exists(fr => fr.Jump);
            return place ? "jumpPlace" : jump ? "jump" : "move";
        }

        // 给执行看门狗的耗时估计。常数一律往宽了取。余量交给看门狗自己的 margin。
        static float EstStepFrames(ExecStep st, Player p)
        {
            if (st.Bridge)
                return BridgeFrames(System.Math.Max(1, System.Math.Abs(st.TargetCx - (int)((p.position.X + p.width / 2f) / 16f))));
            if (st.Pillar)
            {
                int feet = (int)((p.position.Y + p.height) / 16f);
                int cells = System.Math.Max(2, feet - st.TargetCy);
                return cells * PillarFramesPerCell + 45f;   // 和边的代价共用一个速率,别再有第二套
            }
            if (st.Dig)
            {
                float c = 0f;
                if (st.MineTiles != null) foreach (var t in st.MineTiles) c += System.Math.Min(DigTable.CostFrames(t.wx, t.wy), 600);
                return System.MathF.Max(120f, c + 60f);
            }
            if (st.Frames != null && st.Frames.Count > 0)
            {
                if (st.Frames[0].Grapple.HasValue) return st.Frames.Count;
                if (!st.Frames.Exists(fr => fr.Place || fr.Jump || fr.Down))   // closed-loop walk: distance-based
                    return System.MathF.Abs(st.TargetCx * 16f + 8f - p.Center.X) / 2f + 30f;
                return st.Frames.Count;
            }
            return 300f;
        }

        public class PathSeg
        {
            public bool IsJump;
            public int Hold;
            public int FrameCount;
            public List<(float px, float py)> Trail = new();
        }

        // 每次规划的临时状态。原来是全局 static,等于把"同时只能有一个规划"焊进了 ~50 个调用点;
        // 改成显式传递后可重入:执行器跨帧持一个 ctx,后台 lookahead 用自己的。
        public class PlanCtx
        {
            internal readonly List<PhysicsSimulator.ControlInput> SegmentBuffer = new();
            internal List<PhysicsSimulator.ControlInput> ForwardBuffer;
            internal readonly JumpPrefix Prefix = new();
            internal NavigationHazards.Trap[] Hazards;
            internal Player GrapplePlayer;
            internal Item GrappleItem;
            internal NavigationGrapple.ShotSearch ShotSearch;
            internal int? EscapeCostLimit;
            internal int EscapeStartCost;
            internal Dictionary<(int, int, int, int), float> LandingPenalties;
            internal bool HazardBlocked;
            internal bool MultiStep;
            internal bool BreathableRoute;
            public Dictionary<(int, int), int> DistField;
            public Dictionary<(int, int), int> BlockH;
            // 每个节点【走到这儿为止】铺出来的桥面。不记的话从桥头起跳的模拟会认为脚下没地,
            // "铺一段再跳过去"这条链就永远搜不出来
            public Dictionary<SSNode, List<(int, int)>> Laid;
            internal Dictionary<SSNode, HashSet<(int, int)>> Excavations;
            public int JpNoSpot, JpNoLand, JpFellThrough, JpSlidOff, JpOk;
            public bool TraceJumpPlace;
            // coarseStates 那条路线(TrapEscape 脱困)只问"出不出得去",残速无所谓 --
            // 落点同格的边可以只留最便宜的一条。正常规划【不能】开:斜坡连滑要靠残速接力
            public bool Coarse;
        }

        // goalWx/Wy 是 A* 搜的格,fieldGoal 是缓存罗盘场的键(最终目标) -- 分开才不会每段重建百万格场。
        // fCutoffMul:f=g+h 单调不减,取出的 f > f0*倍数就是连最乐观的路都贵到不可能
        public static SSResult Plan(int goalWx, int goalWy, (float px, float py, float vx)? startOverride = null, int fieldGoalWx = -1, int fieldGoalWy = -1, int maxExp = MaxExpansions, int goalSnapCap = int.MaxValue, float fCutoffMul = 0f, bool coarseStates = false)
            => PlanWithCancellation(default, goalWx, goalWy, startOverride, fieldGoalWx, fieldGoalWy, maxExp, goalSnapCap, fCutoffMul, coarseStates);

        internal static SSResult PlanWithCancellation(System.Threading.CancellationToken cancellation, int goalWx, int goalWy, (float px, float py, float vx)? startOverride = null, int fieldGoalWx = -1, int fieldGoalWy = -1, int maxExp = MaxExpansions, int goalSnapCap = int.MaxValue, float fCutoffMul = 0f, bool coarseStates = false, Player actor = null, Dictionary<(int, int), int> escapeField = null, int? escapeCostLimit = null, Dictionary<(int, int, int, int), float> landingPenalties = null, Func<Vector2, bool> landingGoal = null, bool breathableRoute = false)
        {
            cancellation.ThrowIfCancellationRequested();
            var ctx = new PlanCtx { MultiStep = true, Coarse = coarseStates, Hazards = RecedingNav.HazardSnapshot,
                EscapeCostLimit = escapeCostLimit, LandingPenalties = landingPenalties, BreathableRoute = breathableRoute };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var res = new SSResult();
            var p = actor ?? Main.LocalPlayer;
            if (p == null || !p.active) return res;
            ctx.GrapplePlayer = p;
            ctx.GrappleItem = NavigationGrapple.EquippedHook(ctx.GrapplePlayer);
            // 地形在【两次搜索之间】会变(挖了/放了),所以每次进来清一次;搜索【内部】不变
            ClearPlaceCache();
            var ph = PhysicsSimulator.Params.FromPlayer(p);
            var holdOptions = BuildHoldOptions();

            // 向下无限扫是 navwand 的点击语义,内部重规划不能继承:世界一变能把目标传送到深渊。
            // cap=0 = 【不吸附】,不是"吸附完不许变"。空中目标必然吸得远,stand 模式会永远进不了门。
            int requestedWy = goalWy;
            if (goalSnapCap > 0)
            {
                goalWy = SnapGoalToStandable(goalWx, goalWy);
                if (System.Math.Abs(goalWy - requestedWy) > goalSnapCap)
                {
                    DiagLog.Write($"[ss-plan] goal snap ({goalWx},{requestedWy})→({goalWx},{goalWy}) exceeds cap {goalSnapCap} → fail fast");
                    return res;
                }
            }
            res.GoalWx = goalWx; res.GoalWy = goalWy;
            float goalCx = goalWx * 16f + 8f;
            float goalFeetY = (goalWy + 1) * 16f;

            int platformSlot = PreserveTerrain ? -1 : NavCoordinator.FindPlatformSlot(p);
            int platformTile = platformSlot >= 0 ? p.inventory[platformSlot].createTile : -1;
            // 走 ClearWay.PickSlot:它连背包一起找,找到会搬上热键栏。
            // 只扫热键栏 10 格的话,镐在背包里就等于没镐,整棵挖掘边全不生成。
            bool hasPickaxe = !PreserveTerrain && ClearWay.PickSlot(p) >= 0;

            float startPx = startOverride?.px ?? p.position.X;
            float startPy = startOverride?.py ?? p.position.Y;
            float startVx = startOverride?.vx ?? p.velocity.X;
            res.StartPx = startPx; res.StartPy = startPy;
            var (spx, spy) = StandCell(startPx, startPy);
            var walkGoal = new Microsoft.Xna.Framework.Vector2(goalCx - p.width / 2f, goalFeetY - p.height);
            if (landingGoal == null && !escapeCostLimit.HasValue && !startOverride.HasValue && p.width == PhysicsSimulator.PlayerW && p.height == PhysicsSimulator.PlayerH
                && MathF.Abs(walkGoal.X - startPx) <= WalkStridePx
                && VanillaContactRegion.TryWalk(p, walkGoal, out _)
                && VanillaContactRegion.ConnectedSupport(p.position, walkGoal, p.width, p.height))
            {
                var from = new SSNode { Px = startPx, Py = startPy, Vx = startVx, Grounded = true };
                var walk = SimulateSegment(from, Math.Sign(walkGoal.X - startPx), 0, ph, walkStopPx: walkGoal.X);
                if (walk.HasValue && StandCell(walk.Value.node.Px, walk.Value.node.Py) == (goalWx, goalWy)
                    && walk.Value.frames.TrueForAll(frame => MathF.Abs(frame.Py - startPy) < .01f))
                {
                    res.Found = true;
                    res.Steps = EdgeToSteps(from, walk.Value.node, walk.Value.frames, false, null);
                    res.ExecFrames = walk.Value.frames;
                    res.CostFrames = walk.Value.frames.Count;
                    res.Path.Add((startPx, startPy));
                    res.Path.Add((walk.Value.node.Px, walk.Value.node.Py));
                    res.Millis = sw.Elapsed.TotalMilliseconds;
                    DiagLog.Write($"[ss-direct-walk] goal=({goalWx},{goalWy}) frames={res.ExecFrames.Count} compute_ms={res.Millis:0.###}");
                    return res;
                }
            }
            // 滚动:复用按最终目标缓存的大罗盘,建一次全段共享。单点(navwand):在 start↔goal 周围建小盒场,几十 ms。
            // 单点绝不能走大场。那是 1.4s 的构建,近距离导航会卡死。
            if (escapeField != null)
                ctx.DistField = escapeField;
            else if (fieldGoalWx >= 0 && fieldGoalWy >= 0)
                ctx.DistField = MazeWand.GetField(fieldGoalWx, fieldGoalWy, cancellation);
            else
            {
                var cached = MazeWand.PeekFieldOrNull(goalWx, goalWy);
                bool reusable = cached != null && cached.ContainsKey((spx, spy)) && !MazeWand.FieldEquipmentStale(cached);
                ctx.DistField = reusable ? cached : MazeWand.BuildField(goalWx, goalWy, spx, spy, cancellation);
                DiagLog.Write($"[ss-field-reuse] reused={reusable} goal=({goalWx},{goalWy}) start=({spx},{spy})");
            }
            ctx.BlockH = null;
            if (escapeCostLimit.HasValue)
                ctx.EscapeStartCost = ctx.DistField.GetValueOrDefault((spx, spy), escapeCostLimit.Value);
            ctx.Laid = new Dictionary<SSNode, List<(int, int)>>();
            ctx.Excavations = new();

            // DIAGNOSTIC: dump the maze-field H up the start column to answer "why does A* go DOWN into the pit". if a
            // lower cell has LOWER H than a higher one, the field itself rewards descending. x = cell not in field.
            {
                var hb = new System.Text.StringBuilder($"[ss-mazeH] start=({spx},{spy}) goal=({goalWx},{goalWy}) col={spx} (y:H):");
                for (int yy = spy + 4; yy >= spy - 30; yy--)
                    hb.Append(ctx.DistField.TryGetValue((spx, yy), out int d) ? $" {yy}:{d}" : $" {yy}:x");
                DiagLog.Write(hb.ToString());
            }

            var start = new SSNode
            {
                Px = startPx, Py = startPy,
                Vx = startVx, Vy = 0f, Grounded = true,
            };

            var labels = new Dictionary<CellKey, List<Label>>();
            var came = new Dictionary<SSNode, (SSNode prev, List<PhysicsSimulator.ControlInput> frames, float g, bool pillar, List<(int, int)> digTiles)>();
            var open = new PriorityQueue<SSNode, float>();
            labels[Cell(start)] = new List<Label> { new Label { G = 0f, Vx = start.Vx, Vy = start.Vy } };
            came[start] = (start, null, 0f, false, null);
            open.Enqueue(start, Heuristic(ctx, start, goalCx, goalFeetY, ph));

            _prof.Clear();
            int expansions = 0;
            int suspendedExpansions = 0, escapeEdges = 0;
            long groundedTicks = 0, suspendedTicks = 0;
            bool escapeProfileLogged = false;
            SSNode goalNode = default; bool found = false;
            float exitCost = float.PositiveInfinity;
            float bestDist = float.MaxValue;
            // 滚动(部分)规划:记住见过的最近的【落地】状态。目标超出预算时返回到它而不是失败,调用方走过去再重规划。
            // 必须落地:一段路以站定结束,下一段才有合法起点。
            SSNode bestGroundedNode = start; bool haveBestGrounded = false; float bestGroundedDist = float.MaxValue;

            // f0 = 起点的乐观估计。cutoff 是它的倍数,不是一个绝对帧数。近目标和远目标要的余量差很多倍
            float f0 = Heuristic(ctx, start, goalCx, goalFeetY, ph);
            float fCut = fCutoffMul > 0f && f0 < float.MaxValue / 4f ? f0 * fCutoffMul : float.MaxValue;
            bool gaveUp = false;
            var closedCoarse = new Dictionary<CellKey, float>();
            while (open.Count > 0 && expansions < maxExp)
            {
                if (cancellation.IsCancellationRequested && escapeCostLimit.HasValue)
                    LogEscapeExpansion("cancelled");
                cancellation.ThrowIfCancellationRequested();
                if (!open.TryDequeue(out var cur, out float curF)) break;
                if (found && curF >= exitCost) break;
                // 最乐观的候选都超过阈值了 = 没路。死胡同在这里几十次展开就停,不用烧满预算
                if (curF > fCut)
                {
                    gaveUp = true;
                    DiagLog.Write($"[ss-cut] f={curF:0} > {fCut:0}(f0={f0:0}x{fCutoffMul:0.#}) exp={expansions} → 判定不可达");
                    break;
                }
                float curG = came.TryGetValue(cur, out var ce) ? ce.g : float.MaxValue;

                // CLOSED:这一格已经用更优的 G 展开过就别再展开。
                // coarseStates 只挡入队,挡不住已经排在 open 里的像素变体,所以这道必须有
                if (coarseStates)
                {
                    var ck0 = Cell(cur);
                    if (closedCoarse.TryGetValue(ck0, out float doneG) && doneG <= curG + 0.01f)
                        continue;
                    closedCoarse[ck0] = curG;
                }

                {
                    float ccx = cur.Px + PhysicsSimulator.PlayerW / 2f;
                    float cfy = cur.Py + PhysicsSimulator.PlayerH;
                    float dist = MathF.Abs(ccx - goalCx) + MathF.Abs(cfy - goalFeetY);
                    if (dist < bestDist)
                    {
                        bestDist = dist;
                        res.BestPx = cur.Px; res.BestPy = cur.Py;
                        res.BestDx = ccx - goalCx; res.BestDy = cfy - goalFeetY;
                    }
                    if (cur.Grounded && dist < bestGroundedDist && !cur.Equals(start))
                    {
                        bestGroundedDist = dist; bestGroundedNode = cur; haveBestGrounded = true;
                    }
                }

                if (landingGoal == null && !escapeCostLimit.HasValue && ReachedGoal(cur, goalCx, goalFeetY))
                {
                    found = true; goalNode = cur; break;
                }

                expansions++;
                bool suspended = cur.HookAnchor.HasValue;
                if (suspended) suspendedExpansions++;
                long expandStart = escapeCostLimit.HasValue ? System.Diagnostics.Stopwatch.GetTimestamp() : 0;
                if (res.Explored.Count < 3000) res.Explored.Add((cur.Px, cur.Py));
                var fromCell = Cell(cur);
                var candidates = Expand(ctx, cur, ph, goalCx, goalFeetY, holdOptions,
                             platformTile, hasPickaxe, escapeCostLimit.HasValue || landingGoal != null ? ReachesEscapeExit : null);
                foreach (var (next, frames, cost, pillar, digTiles) in candidates)
                {
                    if (escapeCostLimit.HasValue) escapeEdges++;
                    var ck = Cell(next);
                    float ng = curG + cost + (ctx.LandingPenalties?.GetValueOrDefault((fromCell.Cx, fromCell.Cy, ck.Cx, ck.Cy)) ?? 0);
                    if (ng >= exitCost) continue;
                    if (!labels.TryGetValue(ck, out var list)) { list = new List<Label>(); labels[ck] = list; }
                    // coarseStates:一个格只留一个标签,丢掉速度变体。正常规划不能这么干(斜坡连滑
                    // 要靠残速接力),但"出不出得去"跟残速无关,粗化后 open 会真空 = 确定不可达
                    if (coarseStates)
                    {
                        if (list.Count > 0 && list[0].G <= ng + 0.01f) continue;
                        list.Clear();
                    }
                    else if (F_Dominance && Dominated(list, ng, next.Vx, next.Vy)) continue;
                    if (!coarseStates) list.RemoveAll(l => l.G >= ng - 0.01f && MathF.Abs(l.Vx) <= MathF.Abs(next.Vx) + 0.01f && MathF.Sign(l.Vx) == MathF.Sign(next.Vx) && MathF.Abs(l.Vy - next.Vy) < VxQuant);
                    list.Add(new Label { G = ng, Vx = next.Vx, Vy = next.Vy });
                    var retained = ReferenceEquals(frames, ctx.SegmentBuffer)
                        ? new List<PhysicsSimulator.ControlInput>(frames) : frames;
                    came[next] = (cur, retained, ng, pillar, digTiles);
                    if (ReachesEscapeExit(next))
                    {
                        found = true;
                        exitCost = ng;
                        goalNode = next;
                        (res.GoalWx, res.GoalWy) = (ck.Cx, ck.Cy);
                        if (ctx.DistField.TryGetValue((ck.Cx, ck.Cy), out int routeCost)) res.EscapeRouteCost = routeCost;
                        if (landingGoal != null) break;
                        if (DiagLog.Trace) DiagLog.Trc($"[ss-exit] via=({fromCell.Cx},{fromCell.Cy}) target=({ck.Cx},{ck.Cy}) cost={ng:0.#} penalty={ng - curG - cost:0.#}");
                        continue;
                    }
                    // 桥是累积的:走过它、在它上面跳,它都还在。BridgeEdges 自己已经写过落点了,
                    // 这里只补其他边。不继承的话,过了桥再走一步,桥就"消失"了
                    if (ctx.Laid != null && (frames != null || pillar || digTiles != null))
                    {
                        ctx.Laid.TryGetValue(cur, out var carry);
                        if (frames?.Exists(f => f.Place) == true)
                        {
                            carry = carry == null ? new() : new(carry);
                            foreach (var f in frames)
                                if (f.Place) carry.Add((f.PlaceCx, f.PlaceCy));
                        }
                        if (carry != null) ctx.Laid[next] = carry;
                        else ctx.Laid.Remove(next);
                    }
                    ctx.Excavations.TryGetValue(cur, out var removed);
                    if (digTiles is { Count: > 0 })
                    {
                        removed = removed == null ? new() : new(removed);
                        removed.UnionWith(digTiles);
                    }
                    if (removed != null) ctx.Excavations[next] = removed;
                    else ctx.Excavations.Remove(next);
                    float h = Heuristic(ctx, next, goalCx, goalFeetY, ph);
                    open.Enqueue(next, ng + HeuristicWeight * h);
                }
                if (expandStart != 0)
                {
                    long elapsed = System.Diagnostics.Stopwatch.GetTimestamp() - expandStart;
                    if (suspended) suspendedTicks += elapsed;
                    else groundedTicks += elapsed;
                    if (!escapeProfileLogged && sw.ElapsedMilliseconds >= 500)
                    {
                        LogEscapeExpansion("running");
                        escapeProfileLogged = true;
                    }
                }
                if (found && landingGoal != null) break;
            }

            if (escapeCostLimit.HasValue) LogEscapeExpansion(found ? "found" : "exhausted");
            bool ReachesEscapeExit(SSNode next)
            {
                if (!next.Grounded) return false;
                if (landingGoal != null) return landingGoal(new Vector2(next.Px, next.Py));
                if (escapeCostLimit is not int limit) return false;
                var cell = StandCell(next.Px, next.Py);
                return cell != (spx, spy) && ctx.DistField.TryGetValue(cell, out int score) && score <= limit;
            }

            void LogEscapeExpansion(string outcome)
            {
                double msPerTick = 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                DiagLog.Write($"[ss-escape-cost] outcome={outcome} grounded={expansions - suspendedExpansions} grounded_ms={groundedTicks * msPerTick:0.#} suspended={suspendedExpansions} suspended_ms={suspendedTicks * msPerTick:0.#} edges={escapeEdges} queued={open.Count} elapsed_ms={sw.Elapsed.TotalMilliseconds:0.#}");
            }
            sw.Stop();
            res.Expansions = expansions;
            res.Millis = sw.Elapsed.TotalMilliseconds;
            res.Found = found;
            // 目标超出本次预算 → 退回最近的落地节点当部分段。haveBestGrounded 防的是"根本没动"(起点是唯一落地点 = 真卡住)。
            bool retrace = found;
            if (!found && gaveUp) { DiagLog.Write($"[ss-cut] 放弃,不退 partial(落点多半还在原地)"); }
            else if (!found && haveBestGrounded)
            {
                goalNode = bestGroundedNode;
                res.Partial = true;
                retrace = true;
                DiagLog.Write($"[ss-partial] exp={expansions}/{MaxExpansions} → leg to grounded best {StandCell(bestGroundedNode.Px, bestGroundedNode.Py)} (goal still {bestDist:0.#}px away)");
            }
            if (!found && !haveBestGrounded)
            {
                DiagLog.Write($"[ss-fail] exp={expansions}/{MaxExpansions} openLeft={open.Count} bestCell={StandCell(res.BestPx, res.BestPy)} bestDx={res.BestDx:0.#} bestDy={res.BestDy:0.#}");
                DumpTerrain(start, goalWx, goalWy, res.Explored);
            }
            if (retrace)
            {
                var k = goalNode;
                var revPts = new List<(float, float)>();
                var revSegs = new List<PathSeg>();
                var revSteps = new List<ExecStep>();
                while (came.TryGetValue(k, out var e) && !e.prev.Equals(k))
                {
                    revPts.Add((k.Px, k.Py));
                    var (kcx, kcy) = StandCell(k.Px, k.Py);
                    if (e.pillar && e.digTiles != null)
                    {
                        // dig-up composite: expand into alternating "mine up 2 rows" / "pillar +2" sub-steps.
                        // revSteps is reversed afterwards, so append the forward sequence backwards.
                        var (_, prevCy) = StandCell(e.prev.Px, e.prev.Py);
                        var sub = new List<ExecStep>();
                        AppendDigUpSteps(sub, kcx, prevCy, kcy, e.digTiles);
                        for (int si = sub.Count - 1; si >= 0; si--) revSteps.Add(sub[si]);
                    }
                    else if (e.pillar)
                    {
                        // DigUp 那条边同时是 pillar 又带 tiles(先挖头顶再砌上去)。丢了 MineTiles 就只砌不挖,
                        // 头顶那几格挡着柱子砌不上去,人原地不动。(1585,218) 反复选同一条边 4 次全 MISS 就是这样。
                        revSteps.Add(new ExecStep { Pillar = true, TargetCx = kcx, TargetCy = kcy, Frames = null, MineTiles = e.digTiles });
                    }
                    else if (e.digTiles != null)
                    {
                        var (prevCx, prevCy) = StandCell(e.prev.Px, e.prev.Py);
                        (kcx, kcy) = RawCell(k.Px, k.Py);
                        MineDir d = k.HorizontalDig ?? (kcy > prevCy ? MineDir.Down
                                  : kcx > prevCx ? MineDir.Right : MineDir.Left);
                        // 【站位就是落点那一列】:DigDown 侧身时落点由挪过去的列算出,kcx 本身就是要站的列。
                        // 【绝不另存 static 字典】:A* 在后台线程写、主线程读,撞上就整个 tick 挂掉
                        int standCx = d == MineDir.Down && kcx != prevCx ? kcx : -1;
                        revSteps.Add(new ExecStep { Dig = true, DigDir = d, TargetCx = kcx, TargetCy = kcy, MineTiles = e.digTiles,
                            DigStandCx = standCx,
                            DigFootprint = d == MineDir.Down && k.ExactDigFooting ? Predicates.BodyCols(k.Px, PhysicsSimulator.PlayerW) : null });
                    }
                    else if (e.frames != null)
                    {
                        var seg = new PathSeg();
                        int hold = 0; bool counting = true;
                        foreach (var fr in e.frames)
                        {
                            seg.IsJump |= fr.Jump;
                            if (counting && fr.Jump) hold++; else counting = false;
                            seg.Trail.Add((fr.Px, fr.Py));
                        }
                        seg.Hold = hold;
                        seg.FrameCount = e.frames.Count;
                        revSegs.Add(seg);
                        revSteps.Add(new ExecStep { Pillar = false, TargetCx = kcx, TargetCy = kcy, Frames = e.frames });
                    }
                    else
                    {
                        revSteps.AddRange(EdgeToSteps(e.prev,k,null,false,null));
                        DiagLog.Write($"[ss-retrace-bridge] from={StandCell(e.prev.Px,e.prev.Py)} to=({kcx},{kcy})");
                    }
                    k = e.prev;
                }
                revPts.Reverse();
                revSegs.Reverse();
                revSteps.Reverse();
                res.Path = revPts;
                res.Segments = revSegs;
                res.Steps = revSteps;
                foreach (var st in revSteps) if (st.Frames != null) res.ExecFrames.AddRange(st.Frames);

                var segDesc = new System.Text.StringBuilder();
                foreach (var st in revSteps)
                {
                    if (st.Pillar) { segDesc.Append($" pillar->({st.TargetCx},{st.TargetCy})"); continue; }
                    if (st.Bridge) { segDesc.Append($" bridge->({st.TargetCx},{st.TargetCy})"); continue; }
                    if (st.Dig) { segDesc.Append($" dig({st.DigDir})->({st.TargetCx},{st.TargetCy})"); continue; }
                    bool hasPlace = st.Frames.Exists(fr => fr.Place);
                    bool jumped = st.Frames.Count > 0 && st.Frames[0].Jump;
                    string kind = !hasPlace ? "move" : (jumped ? "JPLACE" : "BRIDGE");
                    segDesc.Append($" {kind}->({st.TargetCx},{st.TargetCy}){st.Frames.Count}f");
                }
                if (!_silentPath) DiagLog.Write($"[ss-path] steps={revSteps.Count}{segDesc}");

                // 持久 clip 检查:扫每条移动边的帧,看玩家箱有没有和实心格重叠。即【规划出的轨迹穿墙】。
                // 这个响了说明模拟器/边生成器在产出物理上不可能的路径,不是执行漂移。
                for (int si = 0; si < revSteps.Count; si++)
                {
                    var st = revSteps[si];
                    if (st.Frames == null) continue;
                    for (int fi = 0; fi < st.Frames.Count; fi++)
                    {
                        var fr = st.Frames[fi];
                        int x0 = (int)(fr.Px / 16f), x1 = (int)((fr.Px + PhysicsSimulator.PlayerW - 1) / 16f);
                        int y0 = (int)(fr.Py / 16f), y1 = (int)((fr.Py + PhysicsSimulator.PlayerH - 1) / 16f);
                        bool clip = false; int bx = 0, by = 0;
                        for (int yy = y0; yy <= y1 && !clip; yy++)
                            for (int xx = x0; xx <= x1 && !clip; xx++)
                            {
                                if (xx < 0 || yy < 0 || xx >= Main.maxTilesX || yy >= Main.maxTilesY) continue;
                                var t = Main.tile[xx, yy];
                                if (Predicates.IsWall(xx, yy)) { clip = true; bx = xx; by = yy; }
                            }
                        if (clip)
                        {
                            DiagLog.Write($"[ss-clip] step#{si} frame#{fi}/{st.Frames.Count} pos=({fr.Px:0.#},{fr.Py:0.#}) box=[{x0}..{x1}]x[{y0}..{y1}] INSIDE solid ({bx},{by})");
                            break;
                        }
                    }
                }
            }
            DiagLog.Write($"[ss-jptally] ok={ctx.JpOk} noSpot={ctx.JpNoSpot} noLand={ctx.JpNoLand} fellThrough={ctx.JpFellThrough} slidOff={ctx.JpSlidOff}");
            DumpProf();
            DumpPlanTrace(res, start, goalWx, goalWy);
            return res;
        }

        // Dump the planned trajectory + terrain to ss_trace.json for offline matplotlib inspection.
        static void DumpPlanTrace(SSResult res, SSNode start, int goalWx, int goalWy)
        {
            try
            {
                var (sx, sy) = StandCell(start.Px, start.Py);
                int minX = Math.Min(sx, goalWx) - 8, maxX = Math.Max(sx, goalWx) + 8;
                int minY = Math.Min(sy, goalWy) - 8, maxY = Math.Max(sy, goalWy) + 8;

                var sb = new System.Text.StringBuilder();
                sb.Append("{");
                sb.Append($"\"found\":{(res.Found ? "true" : "false")},");
                sb.Append($"\"start\":[{sx},{sy}],\"goal\":[{goalWx},{goalWy}],");
                sb.Append($"\"region\":[{minX},{minY},{maxX},{maxY}],");

                sb.Append("\"traj\":[");
                for (int i = 0; i < res.ExecFrames.Count; i++)
                {
                    var f = res.ExecFrames[i];
                    if (i > 0) sb.Append(",");
                    sb.Append($"[{f.Px:0.#},{f.Py:0.#},{(f.Place ? 1 : 0)}]");
                }
                sb.Append("],");

                sb.Append("\"place\":[");
                bool firstP = true;
                foreach (var f in res.ExecFrames)
                    if (f.Place) { if (!firstP) sb.Append(","); sb.Append($"[{f.PlaceCx},{f.PlaceCy}]"); firstP = false; }
                sb.Append("],");

                sb.Append("\"explored\":[");
                for (int i = 0; i < res.Explored.Count; i++)
                {
                    var e = res.Explored[i];
                    if (i > 0) sb.Append(",");
                    sb.Append($"[{(e.px + PhysicsSimulator.PlayerW / 2f) / 16f:0.#},{(e.py + PhysicsSimulator.PlayerH) / 16f:0.#}]");
                }
                sb.Append("],");

                sb.Append("\"tiles\":[");
                bool firstT = true;
                for (int y = minY; y <= maxY; y++)
                    for (int x = minX; x <= maxX; x++)
                    {
                        if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) continue;
                        var t = Main.tile[x, y];
                        if (!t.HasTile) continue;
                        int kind = Terraria.ID.TileID.Sets.Platforms[t.TileType] ? 2 : (((int)t.Slope != 0 || t.IsHalfBlock) ? 3 : 1);
                        if (!firstT) sb.Append(",");
                        sb.Append($"[{x},{y},{kind}]");
                        firstT = false;
                    }
                sb.Append("]}");

                string dir = LogRoot.Dir;
                System.IO.File.WriteAllText(System.IO.Path.Combine(dir, "ss_trace.json"), sb.ToString());
            }
            catch { }
        }

        // 地狱模式:掉进熔岩这把就完了,所以宁可慢也不发有风险的边。挖掘不受影响。
        sealed class ActorState
        {
            public readonly Dictionary<(int, int, int, int), float> LandingPenalties = new();
            public readonly List<(int, int)> RecentLandings = new();
            public readonly HashSet<(int, int)> Visited = new();
            public readonly Queue<(int, int)> VisitOrder = new();
            public (int cx, int cy, int h) LastAt;
            public (int gx, int gy) LastGoal;
            public bool PreciseMode;
            public List<PhysicsSimulator.ControlInput> _execFrames;
            public int _execIdx;
            public int _execGoalWx;
            public int _execGoalWy;
            public int _finalGoalWx;
            public int _finalGoalWy;
            public bool _rolling;
            public int _rollFinalWx;
            public int _rollFinalWy;
            public float _rollPrevDist;
            public int _rollStuckLegs;
            public volatile System.Threading.Tasks.Task _rollBgTask;
            public volatile SSResult _rollBgResult;
            public int _rollBgFromCx;
            public int _rollBgFromCy;
            public int _replanCooldownLeft;
            public int _rescueCooldownLeft;
            public int _stuckFrames;
            public RealState _lastReal;
            public int _replanCount;
            public bool _recedingEdge;
            public bool _silentPath;
            public int _placeStall;
            public int _stallIdx = -1;
            public int _stallFrames;
            public bool _walkActive;
            public int _walkTargetCx;
            public int _walkDir;
            public int _jpWaitFrames;
            public (int cx, int cy)? _airPlace;
            public int _airPlaceTries;
            public bool _execDone;
            public string _execFailCode;
            public SSResult _lastExecResult;
            public List<ExecStep> _ssSteps;
            public int _ssStepIdx;
            public bool _ssDispatched;
            public StepPhase _stepPhase;
            public uint _stepStartTick;
            public uint _stepDispatchTick;
            public long _stepTimeoutTicks;
            public long _stepHardTicks;
            public float _stepEstFrames;
            public float _stepLastPx;
            public float _stepLastPy;
            public ExecStep _ssPrevStep;
            public int _lastExecFrameCount;
            public bool PreserveTerrain;
            public bool _greedyActive;
            public Vector2 _grappleStart;
            public PlanCtx _greedyCtx;
            public int _greedyGoalWx;
            public int _greedyGoalWy;
            public readonly List<(float, float, bool)> _greedyTrail = new();
            public bool _prevReplayJump;
            public List<Cand> _lastCands;
            public readonly List<(int x, int y)> _blockQueue = new();
            public int _blockIdx;
            public bool _blockActive;
            public int _blockGoalWx;
            public int _blockGoalWy;
            public volatile SSResult _asyncRes;
            public volatile bool _asyncPending;
            public int _asyncGoalWx;
            public int _asyncGoalWy;
            public int _asyncSeq;
            public bool _asyncExecMode;
            public volatile SSResult _replanRes;
            public volatile bool _replanPending;
            public int _replanSeq;
            public string _replanReason;
            public int _fallFrames;
        }

        static readonly HostedAgentState<ActorState> actorStates = new();
        static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

        public static ref bool PreciseMode => ref BotState.PreciseMode;

        static readonly int[] BridgeSpans = { 4, 8, 16 };

        // 长 bridge:照 BridgeBuilder 的语义。铺在【人脚下那一行】,人边走边放,所以落点是
        // 同一行的目标列,不用跳也不用掉。几档定长,档少了贪心才比得动;铺短了下一轮接着铺不亏。
        static IEnumerable<(SSNode next, List<PhysicsSimulator.ControlInput> frames, float cost, bool pillar, List<(int, int)> digTiles)> BridgeEdges(
            PlanCtx ctx, SSNode cur, PhysicsSimulator.Params ph, int platformTile, float goalCx,
            int gapStart = 0, int gapDirection = 0, bool overHazard = false)
        {
            if (PreserveTerrain || !AgentTools.ControlAllows(ControlBehavior.Placement, ControlChannels.ItemUse, delegated: true))
                yield break;
            var (ccx, ccy) = StandCell(cur.Px, cur.Py);
            if (!BridgeBuilder.CanBrakeOnRow(new PhysicsSimulator.State { Px = cur.Px, Py = cur.Py,
                Vx = cur.Vx, Vy = cur.Vy, Grounded = cur.Grounded }, ph, ccy + 1)) yield break;
            // 和 pillar 同样的毛病:只有固定档位就会冲过头/差一截。目标列已知,就补上"正好到"那一档。
            int goalCol = (int)(goalCx / 16f);
            int stock = gapDirection == 0 && !overHazard && !ctx.EscapeCostLimit.HasValue ? int.MaxValue
                : Array.Find((ctx.GrapplePlayer ?? Main.LocalPlayer).inventory,
                    item => !item.IsAir && item.createTile == platformTile)?.stack ?? 0;
            if (ctx.EscapeCostLimit.HasValue && ctx.Laid?.GetValueOrDefault(cur) is { } used) stock -= used.Count;
            foreach (int dir in new[] { 1, -1 })
            {
                var spans = new List<int>();
                if (overHazard)
                {
                    int farthest = 0;
                    foreach (var trap in ctx.Hazards)
                    {
                        int distance = (trap.X - ccx) * dir;
                        if (trap.Y == ccy + 2 && distance > farthest && distance < BridgeSpans[^1])
                            farthest = distance;
                    }
                    if (farthest == 0) continue;
                    spans.Add(farthest + 1);
                }
                else if (gapDirection == 0)
                {
                    spans.AddRange(BridgeSpans);
                    int exact = (goalCol - ccx) * dir;
                    if (exact > 0 && !spans.Contains(exact)) spans.Add(exact);
                }
                else
                {
                    if (dir != gapDirection) continue;
                    int bank = gapStart;
                    while ((bank - gapStart) * dir <= BridgeSpans[^1]
                        && WorldGen.InWorld(bank, ccy + 1, 1) && !Predicates.IsGround(bank, ccy + 1)) bank += dir;
                    int width = (bank - gapStart) * dir;
                    if (width < 2 || width > BridgeSpans[^1] || !WorldGen.InWorld(bank, ccy + 1, 1)
                        || !BodyFits(bank, ccy) || AgentTools.Control.ForbiddenAt(ControlBehavior.Navigation, bank, ccy))
                        continue;
                    spans.Add((bank - ccx) * dir - 1);
                }
                foreach (int n in spans)
                {
                    int tx = ccx + dir * n;
                    bool blocked = false;
                    int blockAt = 0;
                    // 真正要【新铺】几格:按整段 n 格收钱的话,走在实地上也会发桥边、
                    // 还便宜到能压过 walk
                    int lay = 0;
                    var layCells = new List<(int, int)>();
                    for (int k = 1; k <= n; k++)
                    {
                        int x = ccx + dir * k;
                        if (!WorldGen.InWorld(x, ccy + 1, 1)) { blocked = true; blockAt = x; break; }
                        if (!Predicates.IsGround(x, ccy + 1))
                        {
                            if (PlaceSpot.Blocks(x, ccy + 1) || Predicates.IsLava(x, ccy + 1) || AgentTools.Control.ForbiddenAt(ControlBehavior.Placement, x, ccy + 1)
                                || ctx.Hazards != null && !NavigationHazards.EditSafe(ctx.Hazards, x, ccy + 1)
                                    && (!overHazard || Main.tile[x, ccy + 1].HasTile))
                            { blocked = true; blockAt = x; break; }
                            lay++; layCells.Add((x, ccy + 1));
                        }
                        // 挡路的是【身子那 3 行】有实心。桥面那格有没有东西不管,
                        // 有就是现成的地,BridgeBuilder 本来就跳过已经铺好的格子。
                        for (int r = 0; r < 3 && !blocked; r++) if (DigSolid(x, ccy - r)) blocked = true;
                        // 【只查身子那 3 行】:桥【下面】是岩浆恰恰是该搭桥的地方,
                        // 把 ccy+1 也算挡路的话,到了岩浆岸边一条 bridge 边都发不出来
                        for (int r = 0; r < 3 && !blocked; r++) if (Predicates.IsLava(x, ccy - r)) blocked = true;
                        if (blocked) { blockAt = x; break; }
                    }
                    if (blocked)
                    {
                        // 生成阶段就被拦下 vs 生成了没被选中,是两个完全不同的病,日志必须分得清
                        DiagLog.Trc($"[ss-bridge-gen] ({ccx},{ccy}) dir={dir} n={n} 挡在x={blockAt}");
                        continue;
                    }
                    // 一格都不用铺 = 这段本来就是实地,走过去就行。发桥边只会重复 walk 还更贵
                    if (lay == 0 || lay > stock)
                    {
                        DiagLog.Trc($"[ss-bridge-gen] ({ccx},{ccy}) dir={dir} n={n} lay={lay} stock={stock}");
                        continue;
                    }
                    DiagLog.Trc($"[ss-bridge-gen] ({ccx},{ccy}) dir={dir} n={n} 铺{lay}格 → ({tx},{ccy}) 帧={BridgeFrames(lay):0}");
                    float npx = tx * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
                    var node = new SSNode { Px = npx, Py = cur.Py, Vx = 0f, Vy = 0f, Grounded = true };
                    // 记下这条桥铺出来的格子(含父节点铺过的,一条路上的桥是累积的):
                    // 不记的话模拟认为桥头脚下是空的,"铺一段再跳过去"永远搜不出来
                    if (ctx.Laid != null)
                    {
                        var acc = new List<(int, int)>(layCells);
                        if (ctx.Laid.TryGetValue(cur, out var prev)) acc.AddRange(prev);
                        ctx.Laid[node] = acc;
                    }
                    // 代价按【要铺的格数】而不是跨度(只缺 2 格的桥本来就该便宜),
                    // 但【跨度也要收钱】:人铺完还得走过去,不算的话 bridge 在平地上会赢 walk
                    float walk = gapDirection == 0 ? n * WalkFramesPerCell : n * 16f / Math.Max(1f, ph.MaxRun);
                    float cost = gapDirection == 0 ? BridgeFrames(lay) + walk : Math.Max(BridgeFrames(lay), walk);
                    yield return (node, null, cost, false, null);
                }
            }
        }

        // 单位是【帧】,和走/跳边的 frames.Count 同尺。定贵了贪心就永远拆成单格做。
        static float BridgeFrames(int n) => n * BridgeFramesPerCell + BridgeStartFrames;

        const float BridgeFramesPerCell = 11.25f;   // 实测 5.33 格/秒(连续铺)
        // bridge 跨过的每格收这么多帧(走路实测 2.8):故意让它在平地上差一个数量级地输给 walk,
        // 铺桥只该是走不过去时的最后手段。有洞的地方 walk 发不出来,bridge 照旧唯一
        const float WalkFramesPerCell = 30f;
        const float BridgeStartFrames = 20f;        // 起手:对齐、掏料、第一次挥

        // 脚下是熔岩池、而且一路没有任何实心/平台撑着。这种格子上跳或走出去都可能落进熔岩
        public static bool OverLavaVoid(int cx, int cy)
        {
            for (int y = cy + 1; y <= cy + LavaVoidProbe; y++)
            {
                if (Predicates.IsLava(cx, y)) return true;
                if (DigSolid(cx, y) || PathPlanner.IsFloorPublic(cx, y)) return false;
            }
            return false;
        }

        const int LavaVoidProbe = 200;   // 40 行探不到 121 行深的竖井底,探不到就当安全。掉下去才发现
        static (int, int) _gateLogCell = (int.MinValue, int.MinValue);

        // 落点要能站人:模拟器把岩浆当空气,统一在出口拦一次。判据是"站不住【而且】底下悬着岩浆",
        // 只判底下有岩浆的话人连自己的桥都上不去
        static IEnumerable<(SSNode next, List<PhysicsSimulator.ControlInput> frames, float cost, bool pillar, List<(int, int)> digTiles)> Expand(
            PlanCtx ctx, SSNode cur, PhysicsSimulator.Params ph, float goalCx, float goalFeetY, int[] holdOptions, int platformTile, bool hasPickaxe,
            Predicate<SSNode> escapeExit = null, Func<bool> yieldBetweenFrames = null, Vector2? preferredOpening = null)
        {
            var laid = ctx.Laid != null && ctx.Laid.TryGetValue(cur, out var lz) ? lz : null;
            using (new PhysicsSimulator.PlatformPreview(laid, ctx.Excavations?.GetValueOrDefault(cur)))
            foreach (var e in ExpandRaw(ctx, cur, ph, goalCx, goalFeetY, holdOptions, platformTile, hasPickaxe))
            {
                var (ex, ey) = StandCell(e.next.Px, e.next.Py);
                if (AgentTools.Control.ForbiddenAt(ControlBehavior.Navigation, ex, ey)
                    || e.digTiles?.Exists(tile => (NavigationHazards.ReleasesFallingBlock(tile.Item1, tile.Item2)
                        && (!e.next.HorizontalDig.HasValue || !e.digTiles.Contains((tile.Item1, tile.Item2 - 1))))
                        || AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, tile.Item1, tile.Item2)) == true
                    || e.frames?.Exists(frame => frame.Place
                        && AgentTools.Control.ForbiddenAt(ControlBehavior.Placement, frame.PlaceCx, frame.PlaceCy)) == true)
                    continue;
                if (Predicates.IsLava(ex, ey)) continue;                      // 落点本身就是岩浆
                if (!NavigationHazards.EdgeSafe(ctx.Hazards, new Vector2(cur.Px, cur.Py), new Vector2(e.next.Px, e.next.Py),
                    e.frames, e.digTiles, e.next.Vx))
                { ctx.HazardBlocked = true; continue; }
                var player = ctx.GrapplePlayer ?? Main.LocalPlayer;
                if (ctx.BreathableRoute && !BreathableLanding(player, e.next)) continue;
                if (e.frames != null && !FallSafety.SafeTrajectory(player,
                    new Vector2(cur.Px, cur.Py), e.frames, out _, allowMitigation:true)) continue;
                // 自造落脚点的边(pillar/长bridge)不受限,拦的是指望那儿本来就有地的 walk/jump/fall。
                // 长 bridge 的标记是"没帧、不挖、不是柱"(EdgeToSteps 同一组合),别借 pillar 表示
                bool selfBuilt = e.pillar || (e.frames == null && e.digTiles == null);
                if (!selfBuilt && e.next.Grounded && !Predicates.IsGround(ex, ey) && OverLavaVoid(ex, ey)) continue;
                yield return e;
            }
            if (ctx.GrappleItem != null && laid == null)
                foreach (var (landing, frames) in NavigationGrapple.PlanEdges(ctx.GrapplePlayer, ctx.GrappleItem, cur, ph,
                             ctx.Hazards, allowHanging: ctx.EscapeCostLimit.HasValue,
                             escapeExit: escapeExit,
                             escapeField: escapeExit != null ? ctx.DistField : null,
                             yieldBetweenFrames: yieldBetweenFrames, preferredOpening: preferredOpening, search: ctx.ShotSearch))
                    if (!ctx.BreathableRoute || BreathableLanding(ctx.GrapplePlayer, landing))
                        yield return (landing, frames, frames?.Count ?? 0, false, null);
        }

        static bool BreathableLanding(Player player, SSNode landing)
            => !Collision.DrownCollision(new Vector2(landing.Px, landing.Py), player.width, player.height, player.gravDir);

        static IEnumerable<(SSNode next, List<PhysicsSimulator.ControlInput> frames, float cost, bool pillar, List<(int, int)> digTiles)> ExpandRaw(
            PlanCtx ctx, SSNode cur, PhysicsSimulator.Params ph, float goalCx, float goalFeetY, int[] holdOptions, int platformTile, bool hasPickaxe)
        {
            if (!cur.Grounded) yield break;

            // 悬在熔岩上:只准 bridge。跳/走/掉出去都可能落进熔岩,而落进去=重开。
            var (lcx, lcy) = StandCell(cur.Px, cur.Py);
            if (platformTile >= 0 && ctx.Hazards is { Length: > 0 } && ctx.Hazards.Any(t => t.Y == lcy + 2))
                foreach (var bridge in BridgeEdges(ctx, cur, ph, platformTile, goalCx, overHazard: true))
                    yield return bridge;
            if (PreciseMode)
            {
                bool overLava = OverLavaVoid(lcx, lcy);
                // 三个门缺一条都发不出 bridge。缺哪个要一眼看见,别再靠"零条日志"倒推
                if (_gateLogCell != (lcx, lcy))
                {
                    _gateLogCell = (lcx, lcy);
                    DiagLog.Write($"[ss-gate] ({lcx},{lcy}) 精确=on 平台料={platformTile} 悬熔岩={overLava}");
                }
                // 悬熔岩上是【只准】bridge:别的边都可能落进去。
                if (platformTile >= 0 && overLava)
                {
                    foreach (var be in BridgeEdges(ctx, cur, ph, platformTile, goalCx))
                        yield return be;
                    yield break;
                }
                // 不悬熔岩时 bridge 只是【多一个选项】:横向走远路一次铺一长条,比一格一格跳放快得多
                if (platformTile >= 0)
                    foreach (var be in BridgeEdges(ctx, cur, ph, platformTile, goalCx))
                        yield return be;
            }
            else if (platformTile >= 0 && ctx.EscapeCostLimit is int limit)
            {
                foreach (var bridge in BridgeEdges(ctx, cur, ph, platformTile, goalCx))
                    if (ctx.DistField.TryGetValue(StandCell(bridge.next.Px, bridge.next.Py), out int h) && h <= limit)
                        yield return bridge;
            }

            float curH = Heuristic(ctx, cur, goalCx, goalFeetY, ph);

            // 先发普通 walk/jump,记录有没有哪条真降低了(带竖直权重的)启发值。朝墙横向蹭能降 x 距离但降不了 h,
            // 不算真进展。放置很贵,只有走跳都卡住时才建。
            bool anyProgress = false;
            // 升多少格,不是"升没升"。原来只要升 1 格就把 pillar 关掉,而"原地跳一格一格上"
            // 每次都升 1 格。于是爬得动就永远不搭柱子,只能继续一格一格爬,自锁。
            int vertRise = 0;
            int dirToGoal = goalCx >= cur.Px ? 1 : -1;
            var (_, dcy) = StandCell(cur.Px, cur.Py);
            (SSNode node, List<PhysicsSimulator.ControlInput> frames)? naturalForward = null;
            float naturalCost = float.PositiveInfinity;
            // dir 0 = 原地竖直跳上头顶的台阶(没对齐时模拟自己失败,无害)。Coarse 时同一落点只发
            // 最便宜的一条:9 档 hold 大半落同一格,各自再展开一遍会把 20000 预算烧光
            var segSeen = ctx.Coarse ? new HashSet<(int, int)>() : null;
            foreach (int dir in new[] { dirToGoal, -dirToGoal, 0 })
            {
                ctx.Prefix.Length = 0;
                foreach (int hold in holdOptions)
                {
                    if (dir == 0 && hold == 0) continue;   // standing still, not a move
                    var prefix = hold > 0 ? ctx.Prefix : null;
                    int reused = prefix?.Length ?? 0;
                    var seg = Prof(hold == 0 ? "walk" : "jump", () => SimulateSegment(cur, dir, hold, ph, buffer: ctx.SegmentBuffer, prefix: prefix));
                    if (VerifyPrefix && hold > 0)
                    {
                        var reference = SimulateSegment(cur, dir, hold, ph, buffer: prefix.Reference);
                        bool same = reference.HasValue == seg.HasValue && prefix.Reference.Count == ctx.SegmentBuffer.Count;
                        for (int i = 0; same && i < prefix.Reference.Count; i++)
                        {
                            var a = prefix.Reference[i];
                            var b = ctx.SegmentBuffer[i];
                            same = a.Px == b.Px && a.Py == b.Py && a.Vx == b.Vx && a.Vy == b.Vy
                                && a.Jump == b.Jump && a.Left == b.Left && a.Right == b.Right;
                        }
                        if (!same || ++prefix.Checks % 100 == 0 || prefix.Checks == 8)
                            DiagLog.Write($"[jump-compare] same={same} checks={prefix.Checks} dir={dir} hold={hold} reused={reused} frames={prefix.Reference.Count}");
                    }
                    if (!seg.HasValue) continue;
                    if (segSeen != null && !segSeen.Add(StandCell(seg.Value.node.Px, seg.Value.node.Py))) continue;
                    // Coarse A* borrows the segment until MoveNext and copies only improved paths into came.
                    if (!ctx.Coarse) seg = (seg.Value.node, new List<PhysicsSimulator.ControlInput>(seg.Value.frames));
                    // 进展用【原始逐格】场判,不用块粗化的 Heuristic:8x8 块内部 H 是平的,块内任何移动都读成"没进展",
                    // 于是普通跳能过的矮坎也会触发挖掘。
                    if (RawProgress(ctx, cur, seg.Value.node))
                    {
                        anyProgress = true;
                        if (!PreciseMode && platformTile >= 0 && dir == dirToGoal)
                        {
                            float cost = seg.Value.frames.Count + Heuristic(ctx, seg.Value.node, goalCx, goalFeetY, ph);
                            if (cost < naturalCost)
                            {
                                naturalCost = cost;
                                naturalForward = seg;
                                if (ctx.Coarse)
                                {
                                    ctx.ForwardBuffer ??= new();
                                    ctx.ForwardBuffer.Clear();
                                    ctx.ForwardBuffer.AddRange(seg.Value.frames);
                                    naturalForward = (seg.Value.node, ctx.ForwardBuffer);
                                }
                            }
                        }
                    }
                    var (_, segFeetCy) = StandCell(seg.Value.node.Px, seg.Value.node.Py);
                    if (dcy - segFeetCy > vertRise) vertRise = dcy - segFeetCy;
                    yield return (seg.Value.node, seg.Value.frames, seg.Value.frames.Count, false, null);
                    if (dir == dirToGoal && hold == 0 && RunUpJump(cur, seg.Value.node, dir, holdOptions[^1], ph) is { } runUp)
                    {
                        if (RawProgress(ctx, cur, runUp.node)) anyProgress = true;
                        yield return (runUp.node, runUp.frames, runUp.frames.Count, false, null);
                    }
                    foreach (var sp in SplitFall(cur, seg.Value.frames, platformTile))
                        yield return (sp.node, sp.frames, sp.cost, false, null);
                }
            }

            if (!anyProgress && !ctx.Coarse && ctx.DistField != null)
            {
                float center = lcx * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
                foreach (float takeoff in new[] { center, center - 8f, center + 8f })
                {
                    int side = Math.Sign(takeoff - cur.Px);
                    if (side == 0) continue;
                    var shift = SimulateSegment(cur, side, 0, ph, landingPx: takeoff, walkStopPx: takeoff);
                    if (ProfileShift)
                        DiagLog.Write($"[ss-takeoff] x={cur.Px} vx={cur.Vx} y={cur.Py} target={takeoff} actual={shift?.node.Px},{shift?.node.Py} vx={shift?.node.Vx} frames={shift?.frames.Count}");
                    if (shift is not { } run || !run.node.Grounded || run.node.Py != cur.Py) continue;
                    foreach (int steer in new[] { 0, dirToGoal, -dirToGoal })
                    {
                        var arc = SimulateSegment(run.node, steer, holdOptions[^1], ph, landingPx: steer == 0 ? takeoff : null);
                        if (ProfileShift)
                            DiagLog.Write($"[ss-takeoff-arc] target={takeoff} steer={steer} landed={arc?.node.Px},{arc?.node.Py} frames={arc?.frames.Count}");
                        if (arc is not { } jump || !jump.node.Grounded || !RawProgress(ctx, cur, jump.node)) continue;
                        var frames = new List<PhysicsSimulator.ControlInput>(run.frames);
                        frames.AddRange(jump.frames);
                        anyProgress = true;
                        vertRise = Math.Max(vertRise, dcy - StandCell(jump.node.Px, jump.node.Py).cy);
                        yield return (jump.node, frames, frames.Count, false, null);
                    }
                }
            }

            // 站平台(solidTop)上按住 Down 会掉下去。SimulateSegment 把平台当地板(Grounded),没这条就没有任何向下的边,
            // 目标在下方的平台格成死路(重规划风暴)。只在平台真撑着脚时发,否则和普通下落重复。
            {
                // 支撑判据看【两个碰撞箱列】,不是中心格:20px 的身体能踩在平台边缘而中心列悬空
                // ((3393,700) 神庙竖井卡死:中心支撑=空气 → 不生成 drop 边 → 只剩 H 上升的边 → 被 shock 打死)。
                var (fcx, fcy) = StandCell(cur.Px, cur.Py);
                int dropLc = (int)(cur.Px / 16f);
                int dropRc = (int)((cur.Px + PhysicsSimulator.PlayerW - 1f) / 16f);
                bool leftPlatform = PathPlanner.PlatformPublic(dropLc, fcy + 1);
                bool rightPlatform = PathPlanner.PlatformPublic(dropRc, fcy + 1);
                var release = cur;
                List<PhysicsSimulator.ControlInput> approach = null;
                bool canDrop = leftPlatform || rightPlatform;
                if (canDrop && (DigSolid(dropLc, fcy + 1) || DigSolid(dropRc, fcy + 1)))
                {
                    canDrop = false;
                    int side = leftPlatform ? -1 : 1;
                    float center = (leftPlatform ? dropLc + 1 : dropRc) * 16f - PhysicsSimulator.PlayerW / 2f;
                    if (ProfileShift)
                        DiagLog.Write($"[ss-drop-align] x={cur.Px} cols={dropLc}..{dropRc} leftPlatform={leftPlatform} target={center}");
                    if (SimulateSegment(cur, side, 0, ph, landingPx: center, walkStopPx: center) is { } run
                        && run.node.Grounded && run.node.Py == cur.Py)
                    {
                        int left = (int)(run.node.Px / 16f);
                        int right = (int)((run.node.Px + PhysicsSimulator.PlayerW - 1f) / 16f);
                        canDrop = !DigSolid(left, fcy + 1) && !DigSolid(right, fcy + 1)
                            && (PathPlanner.PlatformPublic(left, fcy + 1) || PathPlanner.PlatformPublic(right, fcy + 1));
                        release = run.node;
                        approach = run.frames;
                    }
                }
                if (canDrop)
                {
                    // 人从平台上下来是按住 Down 加一个方向,一路滑到真正的地板,不是停在下面一格。
                    // 左/右/直三种都发,让 A* 挑那条顺着斜缝滑到底的。
                    foreach (int ddir in new[] { dirToGoal, -dirToGoal, 0 })
                    {
                        var drop = Prof("drop", () => SimulateDrop(release, ddir, ph));
                        if (drop.HasValue && approach != null) drop.Value.frames.InsertRange(0, approach);
                        if (drop.HasValue)
                            yield return (drop.Value.node, drop.Value.frames, drop.Value.frames.Count, false, null);
                        else
                            EventLog.W(Ev.Fail, $"DROP-SIM-NULL dir={ddir} from cols[{dropLc}..{dropRc}] row={fcy + 1}");
                        if (drop.HasValue)
                            foreach (var sp in SplitFall(cur, drop.Value.frames, platformTile))
                                yield return (sp.node, sp.frames, sp.cost, false, null);
                    }
                }
            }

            if (!ctx.MultiStep && goalFeetY < cur.Py)
                foreach (var extra in ExtraJumpEdges(ctx, cur, ph, platformTile, dirToGoal))
                    yield return extra;

            // 平台不是到处枚举的,只在"场想去但物理挡住"的地方生成:沿梯度找第一个障碍,朝它另一侧发【一条】平台边。
            // pillar 是最末选择。普通跳够得着的自然台阶(vertProgress)绝不该生柱子,人是徒手爬上去的。
            if (platformTile >= 0 || hasPickaxe)
                foreach (var pe in OnDemandPlatformEdges(ctx, cur, ph, platformTile, vertRise, hasPickaxe, anyProgress, goalFeetY, naturalForward))
                    yield return pe;
        }

        // MAX_SCAN = 一次跳的水平射程(格),从实时属性算(≈ maxRun × jumpHeight / gravity ≈ 7-8),随装备变,不写死 8。
        static int MaxScan(PhysicsSimulator.Params ph)
        {
            int jh = Player.jumpHeight > 0 ? Player.jumpHeight : 15;
            float g = ph.Gravity > 0 ? ph.Gravity : 0.4f;
            return (int)System.Math.Ceiling(ph.MaxRun * jh / g / 16f);
        }

        static IEnumerable<(SSNode next, List<PhysicsSimulator.ControlInput> frames, float cost, bool pillar, List<(int, int)> digTiles)> OnDemandPlatformEdges(
            PlanCtx ctx, SSNode cur, PhysicsSimulator.Params ph, int platformTile, int vertRise, bool hasPickaxe, bool anyProgress, float goalFeetY,
            (SSNode node, List<PhysicsSimulator.ControlInput> frames)? naturalForward)
        {
            var (ccx, ccy) = StandCell(cur.Px, cur.Py);
            int curH = ctx.DistField != null && ctx.DistField.TryGetValue((ccx, ccy), out int h0) ? h0 : int.MaxValue;
            int hl = ctx.DistField != null && ctx.DistField.TryGetValue((ccx - 1, ccy), out int a) ? a : int.MaxValue;
            int hr = ctx.DistField != null && ctx.DistField.TryGetValue((ccx + 1, ccy), out int b) ? b : int.MaxValue;
            int gdir = hl < hr ? -1 : 1;                 // gradient-descent horizontal direction (toward lower maze H)
            int targetDir = gdir;
            int maxScan = MaxScan(ph);
            bool anyVertJumpPlace = false;

            // 向上优先【原地跳放】:竖直跳起,弧顶拍一块平台,落上去,一次能升好几格;够不到 VertPlaceMinRise 才退回 pillar。
            // 向上无条件发,不加 upH<curH 的门:坑底正上方那格 H 本来就不低(得先升起来再走出去),加了门就把人钉死在坑底。
            if (platformTile >= 0 && MathF.Abs(cur.Vx) < VerticalJumpVxMax && ctx.DistField != null)
            {
                foreach (int hold in BuildHoldOptions())
                {
                    var jp = Prof("jplaceV", () => JumpPlace(ctx, cur, 0, hold, ph, platformTile));
                    if (!jp.HasValue) continue;
                    var (jcx, jcy) = StandCell(jp.Value.node.Px, jp.Value.node.Py);
                    if (ccy - jcy < VertPlaceMinRise) continue; // too short → pillar does it cheaper
                    anyVertJumpPlace = true;
                    yield return (jp.Value.node, jp.Value.frames, jp.Value.frames.Count + JumpPlaceCost, false, null);
                }
                if (MazeWand.UsesOpenSurface(ctx.DistField))
                    foreach (int offset in new[] { -1, 1 })
                    {
                        var jp = JumpPlace(ctx, cur, offset, BuildHoldOptions()[^1], ph, platformTile, ccx + offset);
                        if (!jp.HasValue || ccy - StandCell(jp.Value.node.Px, jp.Value.node.Py).cy < VertPlaceMinRise) continue;
                        anyVertJumpPlace = true;
                        yield return (jp.Value.node, jp.Value.frames, jp.Value.frames.Count + JumpPlaceCost, false, null);
                    }
                if (!anyVertJumpPlace)
                    foreach (int dir in new[] { -1, 1 })
                    {
                        var seen = new HashSet<(int, int)>();
                        foreach (int hold in BuildHoldOptions())
                        {
                            var jp = NudgeJumpPlace(ctx, cur, dir, hold, ph, platformTile);
                            if (!jp.HasValue) continue;
                            var cell = StandCell(jp.Value.node.Px, jp.Value.node.Py);
                            if (ccy - cell.Item2 < VertPlaceMinRise || !seen.Add(cell)) continue;
                            anyVertJumpPlace = true;
                            yield return (jp.Value.node, jp.Value.frames, jp.Value.frames.Count + JumpPlaceCost, false, null);
                        }
                    }
                // 只发【爬到顶】这一条:一跳升几格由地形定,铺中间落点兑现不了(50条45条MISS)。
                // 跳得慢就让 pillar 进候选,由代价决定谁赢。门只筛"根本不必搭"
                bool canPil = SkillExecutor.CanPillarFrom(cur.Px, cur.Py, out int topFeetY);
                if (_pilLogCell != (ccx, ccy))
                {
                    _pilLogCell = (ccx, ccy);
                    DiagLog.Write($"[ss-pillar] ({ccx},{ccy}) 跳放={anyVertJumpPlace} 跳升={vertRise} 能搭={canPil} 顶={topFeetY} 发={!anyVertJumpPlace && vertRise < PillarBeatsJumpRise && canPil && topFeetY < ccy}");
                }
                if (!anyVertJumpPlace && vertRise < PillarBeatsJumpRise && canPil && topFeetY < ccy)
                {
                    // CanPillarFrom 给的是【最高能爬到哪】,不是【该爬到哪】。只发它就等于
                    // 需要 11 格时报价 38 格,必然输给单步。所以按几档高度各发一条,让代价去挑。
                    float npx = ccx * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
                    // 目标行是已知的,所以【直接发"升到目标那一行"】这一档。固定档位(4/8/16)
                    // 逼着它在 8 和 16 之间二选一:要升 10 格时选了 16,冲过头 6 格。
                    int goalRow = (int)(goalFeetY / 16f) - 1;
                    var wants = new List<int>(PillarRises);
                    int exact = ccy - goalRow;
                    if (exact > 0 && !wants.Contains(exact)) wants.Add(exact);
                    foreach (int want in wants)
                    {
                        int fy = ccy - want;
                        if (fy < topFeetY) continue;       // 超过能爬到的高度
                        float npy = (fy + 1) * 16f - PhysicsSimulator.PlayerH;
                        var n2 = new SSNode { Px = npx, Py = npy, Vx = 0f, Vy = 0f, Grounded = true };
                        yield return (n2, null, want * PillarFramesPerCell, true, null);
                    }
                    // 顶点那条也留着:上面几档都够不到时它是唯一的
                    float npyTop = (topFeetY + 1) * 16f - PhysicsSimulator.PlayerH;
                    var node = new SSNode { Px = npx, Py = npyTop, Vx = 0f, Vy = 0f, Grounded = true };
                    yield return (node, null, (ccy - topFeetY) * PillarFramesPerCell, true, null);
                }
            }

            // 横向跳放也无条件发。原先只在 isWall 分支里有,而斜坡永远不判 wall(StepUp 让走路继续推进),
            // 于是"朝坡面跳一下垫一级"这个人类爬坡动作从来没生成过,唯一的上升手段只剩挖上去。
            bool anyLateralJp = false;
            if (platformTile >= 0 && ctx.DistField != null)
            {
                // 【同一落点只发一条】。9 档 hold × 2 方向 = 18 次模拟,而实测落点只有 7 个不同的格
                // (一格占 5 条)。重复的那些进 open 之后各自又展开一遍,正是烧满 20000 的来源。
                // 不能改砍 hold 档数。落点确实不全一样,砍档会丢真边;砍的是重复。
                var jpSeen = new HashSet<(int, int)>();
                foreach (int ldir in new[] { gdir, -gdir })
                    foreach (int hold in BuildHoldOptions())
                    {
                        var jp = Prof("jplaceL", () => JumpPlace(ctx, cur, ldir, hold, ph, platformTile));
                        if (!jp.HasValue) continue;
                        var lc = StandCell(jp.Value.node.Px, jp.Value.node.Py);
                        // hold 是从小到大排的,先到的那条帧数最少 = 最便宜,后面同格的一律丢
                        if (!jpSeen.Add(lc)) continue;
                        anyLateralJp = true;
                        yield return (jp.Value.node, jp.Value.frames, jp.Value.frames.Count + JumpPlaceCost, false, null);
                    }
            }

            // 从崖边自由落体:脚下那列是空的(悬崖/竖井而非墙)就一路掉到真地板,和人一样(mined=0)。
            // DigDown 只探 DigMaxScan 深且必须挖,24 格的崖探不到底就作废;这条边覆盖任意深度,且排在 DigDown 前面。
            {
                var fall = Prof("fall", () => FreeFall(cur, gdir, ph, ctx.SegmentBuffer));
                if (fall.HasValue)
                    yield return (fall.Value.node, fall.Value.frames, fall.Value.frames.Count, false, null);
            }

            // VERTICAL DOWN: worth-it test is inside DigDown (H drop >= margin AND no lateral walk reaches an
            // equally-low cell), not !anyProgress, the latter made dig a last resort so A* detoured first.
            if (hasPickaxe && ctx.DistField != null)
            {
                var dd = Prof("digdown", () => DigDown(ctx, cur, ccx, ccy, curH, gdir, ph));
                if (dd.HasValue)
                    yield return (dd.Value.node, null, dd.Value.cost, false, dd.Value.tiles);
            }

            // 横挖无条件发。挂在 isWall 分类后面(依赖脆弱的 walkprobe)时,姿势一别扭(脚踩半砖、头顶天花板)分类就误判,
            // 一条挖掘边都不生成,Expand 空了人就"卡住",而人只需侧身挖一下。
            if (hasPickaxe && ctx.DistField != null)
                foreach (int ddir in new[] { gdir, -gdir })
                {
                    var dw = Prof("digwall", () => DigThroughWall(ctx, ddir, ccx, ccy, curH));
                    if (dw.HasValue)
                        yield return (dw.Value.node, null, dw.Value.cost, false, dw.Value.tiles);
                }

            // 【身体自己占的那几格被堵住 → 挖开它】。人 42px 高占 3 行,而斜半砖会把人往上顶 6px,
            // 于是需要 48px 净空。头顶那格一有方块就卡死,一个像素都推不动
            // (现场:(1459,228) 往西所有 hold 都 dpx=0,候选只剩往东和 pillar,sentinel 放弃整段)。
            // DigUp 从 ccy-3 起挖,正好跳过身体占的 ccy-1/ccy-2;横挖只看旁边那一列。
            // 谁都不管这几格,于是"人被卡住"这件事在候选表里没有任何一条边能表达。
            // 挖一格就重规划一次:走得动了自然选别的边,还堵着就再发一条,不用在这儿写循环。
            if (hasPickaxe && ctx.DistField != null && !ctx.MultiStep)
            {
                var db = Prof("digbody", () => DigBodyBlock(ctx, cur, ccx, ccy, gdir));
                if (db.HasValue)
                    yield return (db.Value.node, null, db.Value.cost, false, db.Value.tiles);
            }

            // 向上挖也改成无条件(原先门在 !anyProgress && Vx<max,别扭姿势下会把它压掉)。
            // 仍然要 platformTile。那是物理必需(得有砖垫脚),不是启发式的门。
            if (hasPickaxe && platformTile >= 0 && ctx.DistField != null)
            {
                var du = Prof("digup", () => DigUp(ctx, cur, ccx, ccy));
                if (du.HasValue)
                    yield return (du.Value.node, null, du.Value.cost, true, du.Value.tiles);
            }

            // 障碍 = 【普通行走再也推不动】的地方。Step 里含 Collision.StepUp,所以它诚实地爬半砖/缓坡/一格台阶,只在真过不去时停。
            // 静态 IsBlockPublic 扫描看不见斜坡半砖,会报 obsX=none,于是死在那儿。让走路的停止点定义障碍。
            int obsX;
            {
                var walk = Prof("walkprobe", () => SimulateSegment(cur, gdir, 0, ph));
                int walkCx = walk.HasValue ? StandCell(walk.Value.node.Px, walk.Value.node.Py).cx : ccx;
                // if the plain walk advanced past where the maze wants (toward goal), there's no blocking obstacle
                if ((gdir > 0 && walkCx > ccx) || (gdir < 0 && walkCx < ccx))
                {
                    // walk made ground; the obstacle (if any) is the first cell beyond where it stopped
                    obsX = walkCx + gdir;
                }
                else
                {
                    obsX = ccx + gdir; // walk couldn't move at all → obstacle is right at the foot
                }
            }
            if (obsX < 0 || obsX >= Main.maxTilesX) yield break;
            // 深谷覆盖:掉进深谷的走路会沿谷底一路"推进",把远处的墙报成障碍(22 格外,跳放够不着 → 一条桥候选都没有)。
            // (3277,1024) 因此每个候选都是 30 格翻滚,而场的路线是从空中往东飘。前方某列探不到底就把那个崖边当【缺口】。
            for (int c = ccx + gdir; c != obsX && c >= 0 && c < Main.maxTilesX; c += gdir)
            {
                if (DigSolid(c, ccy) || DigSolid(c, ccy - 1) || DigSolid(c, ccy - 2)) break;   // wall first → wall branch
                bool landing = false;
                for (int ry = ccy + 1; ry <= ccy + ChasmProbeDepth; ry++)
                    if (PathPlanner.IsFloorPublic(c, ry)) { landing = true; break; }
                if (!landing) { obsX = c; break; }
            }
            // classify: a cell with a collision body (full / half-brick / slope, via DigSolid) is a WALL; otherwise
            // (no floor under it) it's a GAP. matches what actually stopped the walk.
            bool isWall = DigSolid(obsX, ccy) || DigSolid(obsX, ccy - 1) || DigSolid(obsX, ccy - 2);
            bool isGap = !isWall && !PathPlanner.IsFloorPublic(obsX, ccy + 1);
            DiagLog.Trc($"[ss-bridge-dir] from=({ccx},{ccy}) gdir={gdir} targetDir={targetDir} obsX={obsX} wall={isWall} gap={isGap} maxScan={maxScan}");
            if (!isWall && !isGap) yield break;          // walk can pass freely → plain walk/jump handles it

            if (isWall)
            {
                // 墙:跳放候选上面已经无条件发过了,这里只剩兜底。一个 hold 都找不到落点(纯陡壁)才退回 pillar。
                if (platformTile >= 0)
                {
                    if (!anyVertJumpPlace && !anyLateralJp && vertRise < PillarBeatsJumpRise && SkillExecutor.CanPillarFrom(cur.Px, cur.Py, out int wallTopFeetY) && wallTopFeetY < ccy)
                    {
                        float npx = ccx * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
                        for (int fy = ccy - 2; fy >= wallTopFeetY; fy -= 2)
                        {
                            float npy = (fy + 1) * 16f - PhysicsSimulator.PlayerH;
                            var node = new SSNode { Px = npx, Py = npy, Vx = 0f, Vy = 0f, Grounded = true };
                            yield return (node, null, (ccy - fy) * PillarFramesPerCell, true, null);
                        }
                    }
                }
                // (horizontal dig now emitted unconditionally above, both directions, not gated on this isWall branch)
            }
            else if (platformTile >= 0)
            {
                if (!PreciseMode)
                    foreach (var edge in BridgeEdges(ctx, cur, ph, platformTile, goalCx: 0, gapStart: obsX, gapDirection: gdir))
                    {
                        int bank = RawCell(edge.next.Px, edge.next.Py).cx + gdir;
                        if (!NaturalCrossingIsFaster(ctx, cur, ph, naturalForward, gdir, bank, ccy, edge.cost))
                            yield return edge;
                    }
                // 缺口:优先【移动跳放横穿】(朝对岸跳,下降弧上垫一块,落上去),这是人的做法。
                // 一个 hold 都跨不过去(缺口太宽)才退回原地搭桥。两者标价相同,由可达性决定,不由价格。
                bool anyAcross = false;
                foreach (int hold in BuildHoldOptions())
                {
                    if (hold == 0) continue;
                    var jp = Prof("jplaceX", () => JumpPlaceAcross(ctx, cur, gdir, hold, ph, platformTile, curH));
                    if (jp.HasValue) { anyAcross = true; yield return (jp.Value.node, jp.Value.frames, jp.Value.frames.Count + JumpPlaceCost, false, null); }
                }
                if (!anyAcross)
                {
                    var br = Prof("bridge", () => BridgePlace(cur, gdir, ph, platformTile));
                    if (br.HasValue)
                        yield return (br.Value.node, br.Value.frames, br.Value.frames.Count + BridgeCost, false, null);
                }
            }
        }

        static bool NaturalCrossingIsFaster(PlanCtx ctx, SSNode from, PhysicsSimulator.Params ph,
            (SSNode node, List<PhysicsSimulator.ControlInput> frames)? first, int dir, int bank, int row, float bridgeFrames)
        {
            if (first is not { } move || (move.node.Px - from.Px) * dir <= 0 || move.frames.Count >= bridgeFrames)
                return false;
            var player = Main.LocalPlayer;
            bool Safe(SSNode start, SSNode end, List<PhysicsSimulator.ControlInput> frames)
                => FallSafety.SafeTrajectory(player, new Vector2(start.Px, start.Py), frames)
                    && !BodyTouchesLava(end.Px, end.Py)
                    && NavigationHazards.EdgeSafe(ctx.Hazards, new Vector2(start.Px, start.Py),
                        new Vector2(end.Px, end.Py), frames, null, end.Vx);
            bool AtBank(SSNode node)
            {
                var cell = StandCell(node.Px, node.Py);
                return (cell.cx - bank) * dir >= 0 && cell.cy <= row && node.Grounded;
            }
            if (!Safe(from, move.node, move.frames)) return false;
            if (AtBank(move.node)) return true;
            var anchor = SettleNode(move.node, ph, from, move.frames);
            if (!anchor.HasValue) return false;
            int timeLeft = (int)bridgeFrames - move.frames.Count;
            foreach (int hold in BuildHoldOptions())
                if (SimulateSegment(anchor.Value, dir, hold, ph, frameLimit: timeLeft) is { } crossing
                    && crossing.frames.Count < timeLeft && AtBank(crossing.node)
                    && Safe(anchor.Value, crossing.node, crossing.frames)) return true;
            return false;
        }

        static int ClimbLead(PlanCtx ctx, SSNode start, PhysicsSimulator.Params ph, float gx, float gy,
            int platformTile, List<(SSNode node, List<PhysicsSimulator.ControlInput> frames)> leads, int original)
        {
            var clock = System.Diagnostics.Stopwatch.StartNew();
            var origin = StandCell(start.Px, start.Py);
            var beam = new List<(SSNode node, List<(int, int)> placed, int ticks, int lead, float score)>();
            int winner = original;
            float best = float.PositiveInfinity;
            for (int i = 0; i < leads.Count; i++)
                Observe(start, leads[i].node, leads[i].frames, null, 0, i, beam);
            var holds = BuildHoldOptions();
            for (int depth = 0; depth < 3 && beam.Count > 0; depth++)
            {
                var next = new List<(SSNode, List<(int, int)>, int, int, float)>();
                var seen = new HashSet<(int, int, int)>();
                foreach (var state in beam.OrderBy(state => state.score))
                {
                    if (clock.Elapsed.TotalMilliseconds >= 12 || seen.Count >= 6) break;
                    using var terrain = new PhysicsSimulator.PlatformPreview(state.placed);
                    var cell = StandCell(state.node.Px, state.node.Py);
                    if (!seen.Add((cell.cx, cell.cy, Math.Sign(state.node.Vx)))) continue;
                    foreach (var edge in Expand(ctx, state.node, ph, gx, gy, holds, platformTile, false))
                        Observe(state.node, edge.next, edge.frames, state.placed, state.ticks, state.lead, next);
                }
                beam = next;
            }
            DiagLog.Trc($"[recede-climb-lookahead] from={origin} chosen={winner} original={original} ms={clock.Elapsed.TotalMilliseconds:0.##}");
            return winner;

            void Observe(SSNode from, SSNode to, List<PhysicsSimulator.ControlInput> frames, List<(int, int)> prior,
                int ticks, int lead, List<(SSNode, List<(int, int)>, int, int, float)> list)
            {
                if (!to.Grounded || frames is not { Count: > 0 } || frames[0].Grapple.HasValue) return;
                var placement = frames.Find(frame => frame.Place);
                var placed = prior;
                if (placement.Place)
                {
                    if (!frames.Exists(frame => frame.Jump) || to.Py >= from.Py) return;
                    int supportRow = (int)((to.Py + PhysicsSimulator.PlayerH) / 16f);
                    if (supportRow != placement.PlaceCy || to.Px + PhysicsSimulator.PlayerW <= placement.PlaceCx * 16
                        || to.Px >= (placement.PlaceCx + 1) * 16) return;
                    placed = prior == null ? new List<(int, int)>() : new(prior);
                    placed.Add((placement.PlaceCx, placement.PlaceCy));
                }
                using var terrain = new PhysicsSimulator.PlatformPreview(placed);
                var cell = StandCell(to.Px, to.Py);
                if (cell.cy > origin.cy || cell == StandCell(from.Px, from.Py)
                    || !ctx.DistField.TryGetValue(cell, out int h)
                    || !FallSafety.SafeTrajectory(ctx.GrapplePlayer, new Vector2(from.Px, from.Py), frames)) return;
                ticks += frames.Count;
                float effort = (ticks + (placed?.Count ?? 0) * JumpPlaceCost) * DigFramesToH;
                float score = h + effort;
                list.Add((to, placed, ticks, lead, score));
                if (cell.cy < origin.cy && score < best)
                {
                    best = score;
                    winner = lead;
                }
            }
        }

        const int ChasmProbeDepth = 6;   // a column with no landing within this many rows below the stance is a chasm ledge (≈ max jump-back-out height)
        const int DigMaxScan = 12;   // a wall this many tiles wide stops dig (mining wider isn't worth it vs routing around)
        const int DigWorthMargin = 4; // dig-down only when the landing's H is at least this much lower (clearly worth it)

        // 实心【含】斜坡半砖:IsBlock 故意排除它们(走路逻辑当可通行),但斜半砖照样撑住人。竖井下降就卡在这儿。
        // 任何能托住碰撞箱的东西都得进挖掘清单。
        static bool DigSolid(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return false;
            var t = Main.tile[x, y];
            return Predicates.IsWall(x, y);
        }

        const int FallProbe = 200;   // 竖井实测 121 行,40 行的老探深探不到底,一律当"安全"放行
        const int LandLava = -1, LandVoid = -2;

        // 把 dug 里的格当成已经挖空,从 (x,fromY) 往下找人会停在哪一行。
        // 返回落脚行 / LandLava / LandVoid(探不到底)。
        static int FallLanding(int x, int fromY, System.Collections.Generic.List<(int, int)> dug)
        {
            for (int y = fromY; y <= fromY + FallProbe; y++)
            {
                if (Predicates.IsLava(x, y)) return LandLava;
                if (dug.Contains((x, y))) continue;
                if (DigSolid(x, y) || PathPlanner.IsFloorPublic(x, y)) return y - 1;
            }
            return LandVoid;
        }

        static bool CanExcavateBody(float px, float py)
        {
            var (left, right) = Predicates.TouchCols(px, PhysicsSimulator.PlayerW);
            int top = (int)(py / 16f);
            int bottom = (int)((py + PhysicsSimulator.PlayerH - 1f) / 16f);
            for (int x = left; x <= right; x++)
                for (int y = top; y <= bottom; y++)
                    if (Predicates.IsLava(x, y)
                        || (DigSolid(x, y) && DigTable.CostFrames(x, y) >= DigTable.Unmineable))
                        return false;
            return true;
        }

        // 身体占的行里,前进方向那一侧有实心 → 挖【最近的一格】。一次只挖一格:
        // 挖完重规划,能走就走,还堵着下一周期再发一条。这就是"挖一格试一格"
        static (SSNode node, List<(int wx, int wy)> tiles, float cost)? DigBodyBlock(PlanCtx ctx, SSNode cur, int ccx, int ccy, int gdir)
        {
            // 【落点是前进方向那一格,不是原地】。挖开头顶就是为了走过去,而原地会被
            // "self-loop (no real move)" 当场丢掉,这条边永远进不了候选表。
            // 挖完还走不动的话,下一周期会再发一条挖下一格。这就是挖一格试一格
            int nx = ccx + gdir;
            if (ctx.DistField == null || !ctx.DistField.ContainsKey((nx, ccy))) return null;
            float npx = nx * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
            if (!CanExcavateBody(npx, cur.Py)) return null;
            var (bl, br) = Predicates.TouchCols(cur.Px, PhysicsSimulator.PlayerW);
            // 从头往脚扫:头顶那格最常是元凶(斜半砖顶高 6px),而且挖它人不会掉下去
            int center = RawCell(cur.Px, cur.Py).cx;
            for (int y = (int)(cur.Py / 16f); y <= ccy; y++)
                for (int c = bl; c <= br; c++)
                {
                    if ((c - center) * gdir < 0) continue;
                    if (!DigSolid(c, y)) continue;
                    int fc = DigTable.CostFrames(c, y);
                    if (fc >= DigTable.Unmineable) continue;   // 这格挖不动,看下一格
                    SegLog($"[ss-digbody] 身体压着的({c},{y})是实心,挖开它 {fc}帧");
                    return HorizontalExcavation(ctx, gdir, npx, cur.Py, new() { (c, y) }, fc);
                }
            return null;
        }

        // 只挖脚下这一格(人 20px 宽 = 两列),不挖到落点的竖井:深descent 靠每周期重规划自然长出来。
        // 竖井版有 "12 格内没落点就 null" 的死角,厚墙前把人钉住过。
        // 【挖不动就换个站位再问一遍,别把这件事外包出去】。人 20px 宽跨 2~3 列,脚下有一列挖不动时
        // 往左/右挪一格,压着的列常常就全挖得动了。(1151,516) 身体跨 1150/1151,1150 是挖不动的
        // 地狱石,往下的边整条 NULL;而站到 1152 上两列都是 45 帧的普通石头,一挖就下去了。
        // 原来这里只记一个 Trap.FootBlockCol 等 Unstick 那个特例来救,而特例的判据(只肯挪到现成空格)
        // 和真实解法对不上,于是报"没招了",人转头砌柱子往上爬。白挖一路头顶的方块。
        // 挪一格本来就是规划器该表达的一条边,不该是外面打的补丁。
        static (SSNode node, List<(int wx, int wy)> tiles, float cost)? DigDown(PlanCtx ctx, SSNode cur, int ccx, int ccy, int curH,
            int gdir, PhysicsSimulator.Params physics)
        {
            var r0 = DigDownFrom(ctx, cur.Px, ccx, ccy, curH);
            var player = Main.LocalPlayer;
            int airBudget = NavigationAirPocket.BreathBudget(player);
            if (player.gravDir == 1 && !player.gills && !player.accMerman && Collision.DrownCollision(new Vector2(cur.Px, cur.Py),
                player.width, player.height, player.gravDir))
            {
                var exit = FindSubmergedExit();
                if (exit.HasValue || airBudget <= NavigationAirPocket.EscapeReserveFrames + (r0?.cost ?? 0)) return exit;
            }
            if (r0.HasValue) return r0;
            // 侧移到两列交界，避免居中时身体压住第三列。
            for (int off = 1; off <= DigShiftScan; off++)
                foreach (int sdir in new[] { 1, -1 })
                {
                    int scx = ccx + sdir * off;
                    float spx = scx * 16f + (sdir > 0 ? 1f : 15f) - PhysicsSimulator.PlayerW / 2f;
                    // 挪过去得站得住,而且一路上不能被墙挡住。挪不过去的站位等于没有
                    if (!CellKind.Stands(scx, ccy)) continue;
                    var r = DigDownFrom(ctx, spx, scx, ccy, curH);
                    if (!r.HasValue) continue;
                    // 走过去那几格的帧数要算进价里,不然"挪 6 格再挖"会白白便宜过"就地挖"
                    var seg = SimulateSegment(cur, sdir, 0, ph: PhysicsSimulator.Params.FromPlayer(Main.LocalPlayer));
                    if (!seg.HasValue) continue;
                    int reached = RawCell(seg.Value.node.Px, seg.Value.node.Py).cx;
                    if (sdir > 0 ? reached < scx : reached > scx)
                    {
                        if (SegDiag) DiagLog.Write($"[ss-digdown] NULL: shift ({ccx},{ccy})->{scx} walk_stops={reached}");
                        continue;
                    }
                    float walkCost = seg.Value.frames.Count;
                    if (SegDiag) DiagLog.Write($"[ss-digdown] 原地挖不动,挪到({scx},{ccy})可以挖 走{walkCost:0}帧");
                    return (r.Value.node, r.Value.tiles, r.Value.cost + walkCost);
                }
            return null;

            (SSNode node, List<(int wx, int wy)> tiles, float cost)? FindSubmergedExit()
            {
                float fastest = r0 is { } start ? TimeToAir(cur.Px, start.node.Py, start.cost) : float.PositiveInfinity;
                (SSNode node, List<(int wx, int wy)> tiles, float cost)? best = null;
                if (r0 is { } direct && float.IsFinite(fastest))
                {
                    direct.node.Px = cur.Px;
                    direct.node.ExactDigFooting = true;
                    best = direct;
                }
                var visited = new HashSet<(int, int, int, int)>();
                foreach (int direction in new[] { gdir, -gdir })
                {
                    var pose = new PhysicsSimulator.State { Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Vy = cur.Vy,
                        Grounded = cur.Grounded, WasWet = true };
                    var move = new PhysicsSimulator.ControlInput { Left = direction < 0, Right = direction > 0 };
                    for (int frame = 1; frame <= MaxSegFrames && frame < fastest; frame++)
                    {
                        var previous = pose;
                        pose = PhysicsSimulator.Step(pose, move, physics);
                        if (pose.Px == previous.Px && pose.Py == previous.Py && pose.Vx == previous.Vx && pose.Vy == previous.Vy) break;
                        var (x, y) = RawCell(pose.Px, pose.Py);
                        if (Math.Abs(x - ccx) > DigShiftScan || Math.Abs(y - ccy) > 1) break;
                        if (!pose.Grounded || x == ccx) continue;
                        var (left, right) = Predicates.TouchCols(pose.Px, player.width);
                        if (!visited.Add((x, y, left, right))) continue;
                        var route = DigDownFrom(ctx, pose.Px, x, y, curH);
                        if (route is not { } candidate) continue;
                        float cost = candidate.cost + frame;
                        float arrival = TimeToAir(pose.Px, candidate.node.Py, cost);
                        if (arrival >= fastest) continue;
                        candidate.node.Px = pose.Px;
                        candidate.node.ExactDigFooting = true;
                        best = (candidate.node, candidate.tiles, cost);
                        fastest = arrival;
                    }
                }
                return best;
            }

            float TimeToAir(float px, float py, float frames)
            {
                var landing = new Vector2(px, py);
                if (Collision.DrownCollision(landing, player.width, player.height, player.gravDir)
                    || Collision.SolidCollision(landing, player.width, player.height)) return float.PositiveInfinity;
                float arrival = frames + Math.Max(0, py - cur.Py);
                return arrival <= airBudget ? arrival : float.PositiveInfinity;
            }
        }

        const int DigShiftScan = 4;   // 挪这么多格以内找得到就挪;再远就不是"侧个身"了,交给场重新规划

        static (SSNode node, List<(int wx, int wy)> tiles, float cost)? DigDownFrom(PlanCtx ctx, float px, int ccx, int ccy, int curH)
        {
            // 与 MineCoordinator 和 SettleAt.StartSpan 使用同一组身体列。
            int y = ccy + 1;
            var (footL, footR) = Predicates.BodyCols(px, PhysicsSimulator.PlayerW);
            var tiles = new List<(int, int)>();
            float cost = 0f;
            for (int row = ccy; row <= y; row++)
            for (int c = footL; c <= footR; c++)
                if (DigSolid(c, row))
                {
                    int fc = DigTable.CostFrames(c, row);
                    if (fc >= DigTable.Unmineable)
                    {
                        // 【报出去,不是烂在这儿】。身体压的每一列都空了才掉得下去,一列黑曜石整条边就没了
                        //。而旁边挪一格,压的那几列常常都挖得动。记下来,TRAP 时 Unstick 会来换站位。
                        Trap.FootBlockCol = c; Trap.FootBlockRow = row;
                        if (SegDiag) DiagLog.Write($"[ss-digdown] NULL: unmineable ({c},{row})");
                        return null;   // unbreakable (attached object / pick too weak) → route around
                    }
                    cost += fc;
                    tiles.Add((c, row));
                }
            if (tiles.Count == 0) { if (SegDiag) DiagLog.Write("[ss-digdown] NULL: nothing solid underfoot"); return null; }   // free fall / walk handles it
            // 挖开脚下之后人会掉到哪。出口那道岩浆门槛问的是"落点现在有没有地",而这一格现在【就是】
            // 实心岩石,门槛必然短路放行。挖开才是竖井盖子的情况只能在这儿自己模拟。
            int landing = int.MaxValue;
            for (int c = footL; c <= footR; c++)
            {
                int land = FallLanding(c, y, tiles);
                if (land == LandLava) { if (SegDiag) DiagLog.Write($"[ss-digdown] NULL: 挖开({c},{y})会掉进岩浆"); return null; }
                if (land == LandVoid) { if (SegDiag) DiagLog.Write($"[ss-digdown] NULL: 挖开({c},{y})下方{FallProbe}行探不到底"); return null; }
                landing = Math.Min(landing, land);
            }
            var player = Main.LocalPlayer;
            int fallStart = (int)(((ccy + 1) * 16f - player.height) / 16);
            for (int row = y; row <= landing; row++)
                fallStart = FallSafety.ResetDistance(player,
                    new Microsoft.Xna.Framework.Vector2(px, (row + 1) * 16f - player.height), fallStart, 1, int.MaxValue);
            var landingPosition = new Microsoft.Xna.Framework.Vector2(px, (landing + 1) * 16f - player.height);
            if (FallSafety.LandingDamage(player, landingPosition, fallStart) > 0 && !NavigationSurvival.CanMitigateFall(player))
            { SegLog($"[ss-digdown] NULL: fall_damage landing=({ccx},{landing}) fall_start={fallStart}"); return null; }
            bool hasH = ctx.DistField.TryGetValue((ccx, landing), out int lh);
            if (!(hasH && lh < curH)) { if (SegDiag) DiagLog.Write($"[ss-digdown] NULL: landing H {(hasH ? lh.ToString() : "off-field")} !< {curH}"); return null; }
            float npy = (landing + 1) * 16f - PhysicsSimulator.PlayerH;
            var node = new SSNode { Px = px, Py = npy, Grounded = true, ExactDigFooting = footR - footL == 1 };
            return (node, tiles, cost);
        }

        // 挖穿封死的天花板:每周期挖头顶两行(两列,和 DigDown 同样的身体宽度理由),再 pillar 跳两格上去。
        // 只在天花板真封死(第一周期挖到东西)且突破格 H 更低时才产出。头顶本来就空的归跳跃/跳放/pillar 管。
        static (SSNode node, List<(int wx, int wy)> tiles, float cost)? DigUp(PlanCtx ctx, SSNode cur, int ccx, int ccy)
        {
            // 必须和 SkillExecutor 实时检查的列【完全一致】,否则 DigUp 挖的是执行器根本不看的格,
            // 而执行器要看的没挖 → 爬到一半撞上"已挖过"的天花板 ((3242,299)↔(3242,300) 卡死:一个按格心偏移取列,一个按实时像素取列)。
            int leftCol = (int)(cur.Px / 16f);
            int rightCol = (int)((cur.Px + PhysicsSimulator.PlayerW - 1) / 16f);
            var tiles = new List<(int, int)>();
            float cost = 0f;
            // 挖满 [feetY-2, ccy-3] 整段,不跳着挖:pillar 一跳升几格是随地形变的(1~3格),
            // 按"每跳2格"只挖 ccy-1-2k/ccy-2-2k,人升 3 格时 ccy-5 没挖 → 撞上没挖的天花板卡死。
            // 砌柱子要跳,跳起来脚下就空了。人本来站在薄地板/平台边缘时落回来会踩空
            // (962,705) 那次挖完头顶掉了 39 行到 742,而 pillar 边不带 frames,FallHitsLava 那道防线查不到它。
            // 所以发边前先问:这两列往下掉会掉到哪。碰岩浆或探不到底就不发。
            // 【一列有地就站得住】。原来要求身体跨的每一列脚下都有地,而踩着边缘站是常态
            // 人在 (1117,392) 左脚那列(1116,393)悬空,凿子一票否决,往上的路(头顶就是空气、H 更低)
            // 全断,只好往下掉 19 行绕 1800 帧回到同一格才上去。
            bool anyFooting = false;
            foreach (int c in new[] { leftCol, rightCol })
                if (PathPlanner.IsFloorPublic(c, ccy + 1) || DigSolid(c, ccy + 1)) { anyFooting = true; break; }
            if (!anyFooting)
            { SegLog($"[ss-digup] NULL: 脚下({leftCol}/{rightCol},{ccy + 1})两列都悬空,砌柱跳起来会踩空掉下去"); return null; }
            // 岩浆那条【仍然按每一列查】:真踩空了,任意一列落进岩浆都是死。
            foreach (int c in new[] { leftCol, rightCol })
            {
                int land = FallLanding(c, ccy + 1, new List<(int, int)>());
                if (land == LandLava) { SegLog($"[ss-digup] NULL: 脚下({c})往下是岩浆"); return null; }
            }

            int prevTop = ccy - 2;
            for (int k = 1; k * 2 <= DigMaxScan; k++)
            {
                int newTop = ccy - 2 * k - 2;
                for (int y = prevTop - 1; y >= newTop; y--)
                    foreach (int c in new[] { leftCol, rightCol })
                        if (DigSolid(c, y))
                        {
                            int fc = DigTable.CostFrames(c, y);
                            if (fc >= DigTable.Unmineable) { if (SegDiag) DiagLog.Write($"[ss-digup] NULL: unmineable ({c},{y})"); return null; }
                            cost += fc;
                            tiles.Add((c, y));
                        }
                prevTop = newTop;
                if (k == 1 && tiles.Count == 0) { if (SegDiag) DiagLog.Write("[ss-digup] NULL: ceiling already open"); return null; }
                int feetY = ccy - 2 * k;
                cost += 43f;
                // 【不问 H 降不降】。凿子的活儿是"头顶挖得动、脚下站得稳就报价",值不值由 cost 比。
                // 原来要求爬上去 H 更低,而人站在坑底时【往上每一层 H 必然更高】--- 这个问题在最低点
                // 永远答不出,六层全否决,整条向上的路当作不存在。现场:(1127,395)H1021 是这一带最低,
                // 出口在正上方 12 行,候选只剩 4 个,人在下面来回蹭几百帧。
                // 场里查不到 = 那格真不可达(不是"贵"),继续往上找。
                if (ctx.DistField.ContainsKey((ccx, feetY)))
                {
                    float npx = ccx * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
                    float npy = (feetY + 1) * 16f - PhysicsSimulator.PlayerH;
                    return (new SSNode { Px = npx, Py = npy, Vx = 0f, Vy = 0f, Grounded = true }, tiles, cost);
                }
            }
            SegLog($"[ss-digup] NULL: 往上 {DigMaxScan} 行没有一层在场里(全不可达)");
            return null;
        }

        // 原子横挖:只挖相邻那一列的 3 个身体行,踏进去。不挖到远处落点的隧道。闭环每周期重规划,厚墙靠 dig→dig→dig 逐格破,
        // 没有 "12 格内没落点就 null" 的死角 ((744,998) 卡死),也不会挖出下一周期发现多余的隧道。
        static (SSNode node, List<(int wx, int wy)> tiles, float cost)? DigThroughWall(PlanCtx ctx, int dir, int ccx, int ccy, int curH)
        {
            int x = ccx + dir;
            var tiles = new List<(int, int)>();
            float cost = 0f;
            foreach (int y in new[] { ccy, ccy - 1, ccy - 2 })
                if (DigSolid(x, y))
                {
                    int fc = DigTable.CostFrames(x, y);
                    if (fc >= DigTable.Unmineable) { DiagLog.Trc($"[ss-digwall] from=({ccx},{ccy}) dir={dir} UNMINEABLE at ({x},{y}) → null"); return null; }
                    cost += fc;
                    tiles.Add((x, y));
                }
            if (tiles.Count == 0) return null;   // adjacent column already clear → plain walk handles it, not a dig
            // 【不问挖开之后 H 降不降】。原来有一道 hx < curH 的门,等于要求"一步就得见效",
            // 于是凡是【先横向让开、再往下走】的地形整条路都发不出来:
            // (1102,742) 脚下 1101 列是黑曜石挖不动,往下的边 NULL;而东西两边 H 都比脚下高 58,
            // 横挖两个方向又都被这道门毙掉。68 个候选里一条 dig 都没有,人就在两格之间弹了几千帧。
            // 第一步单独看永远是亏的,亏不亏该由 total=g+H 去算总账,不是门替它决定。
            // 挖不动(Unmineable)仍然 return null。那是物理不可能,不是贵。
            if (ctx.DistField == null || !ctx.DistField.ContainsKey((x, ccy))) return null;
            float npx = x * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
            float npy = (ccy + 1) * 16f - PhysicsSimulator.PlayerH;
            if (!CanExcavateBody(npx, npy)) return null;
            return HorizontalExcavation(ctx, dir, npx, npy, tiles, cost);
        }

        static (SSNode node, List<(int wx, int wy)> tiles, float cost)? HorizontalExcavation(
            PlanCtx ctx, int dir, float px, float py, List<(int, int)> tiles, float cost)
        {
            var (cx, cy) = RawCell(px, py);
            var (left, right) = Predicates.BodyCols(px, PhysicsSimulator.PlayerW);
            var player = Main.LocalPlayer;
            int fallStart = (int)(py / 16);
            for (int row = cy + 1; row <= cy + 1 + FallProbe && row < Main.maxTilesY; row++)
            {
                bool supported = false;
                for (int x = left; x <= right; x++)
                {
                    if (Predicates.IsLava(x, row)) return null;
                    supported |= HasSupport(x, row);
                }
                if (!supported)
                {
                    fallStart = FallSafety.ResetDistance(player, new Vector2(px, row * 16f - player.height), fallStart, 1, int.MaxValue);
                    continue;
                }
                if (row > cy + 1)
                {
                    py = row * 16f - PhysicsSimulator.PlayerH;
                    if (!ctx.DistField.ContainsKey((cx, row - 1))
                        || FallSafety.LandingDamage(player, new Vector2(px, py), fallStart) > 0 && !NavigationSurvival.CanMitigateFall(player))
                        return null;
                    if (DiagLog.Trace) DiagLog.Trc($"[ss-side-drop] column={cx} from={cy} landing={row - 1}");
                }
                return (new SSNode { Px = px, Py = py, Grounded = true,
                    HorizontalDig = dir > 0 ? MineDir.Right : MineDir.Left }, tiles, cost);
            }
            return null;
        }

        const float VerticalJumpVxMax = 0.5f;
        static (int, int) _pilLogCell = (int.MinValue, int.MinValue);
        static readonly int[] PillarRises = { 4, 8, 16 };   // 中间高度,和 bridge 的档位同思路
        const float PillarFramesPerCell = 17f;   // 实测:22 格 371 帧
        const int   PillarBeatsJumpRise = 2;  // 一跳升不到这么多格,pillar 就该参与竞争
        const int   VertPlaceMinRise = 3;   // vertical jump-place below this many tiles isn't worth it → pillar instead
        const int   PlatformMaxDropTiles = 4; // scan this many tiles below the arc apex for a placeable+landable spot
        const float HProgressEps = 1.5f;

        // temporary bisection switches: flip one off, rebuild, see which filter was killing valid plans
        const bool F_Gate = true;        // anyProgress gating of placement
        const bool F_Dominance = true;   // velocity dominance pruning
        const bool F_LandOnPlat = false; // true killed ~all jump-place (fellThrough) → pillar overuse; 6/2 working ver had no such check
        const bool F_DescentOnly = true; // place only during descent (vy>0)
        const bool F_Trend = true;       // two-phase up-then-left heuristic bias
        const bool F_PillarNeedNoLateral = true; // pillar only when no lateral walk-out exists (false = old behavior)

        const float JumpPlaceCost = 30f; // bias: prefer plain walk/jump; place only when it opens a path
        const float BridgeCost = 30f;    // same as jump-place: consumes a platform, use only to open a path

        // 跳起来放一块:扫弧线找第一个"脚下格空 + 紧邻真支撑"的帧,放平台,落上去。
        // 放置的砖【不】存进节点(节点保持纯物理),落点只是站在新平台顶上。纯空中垒柱交给宏。
        // 【按 (站立格, dir) 缓存】。这个判据跟 hold 无关,而同一格的 18 个 hold 变体各调一次,
        // 每次扫 189 格。17/18 是纯重复。缓存跟着 _placeCache 一起在 Plan() 开头清。
        // 【必须是并发字典】。A* 跑在后台线程(TrapEscape 的 Task.Run),贪心跑在主线程,
        // 两边都在搜索内部高频读写这两个缓存,而 ClearPlaceCache 又在 Plan() 开头清
        // 撞上就是 "non-concurrent collections must have exclusive access",整个 tick 挂掉,
        // 之后每次寻路都 exception,人钉在原地(现场:(1141,205) 之后 10 个宝箱全 MISS)。
        // 值只依赖坐标,两条线程算出来一样,所以不用锁串行化,并发字典就够
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int, int), bool> _reachCache = new();

        static bool AnyPlaceableInReach(SSNode cur, int dir, PhysicsSimulator.Params ph)
        {
            var (ccx0, cfy0) = StandCell(cur.Px, cur.Py);
            var key = (ccx0, cfy0, dir);
            if (_reachCache.TryGetValue(key, out bool hit)) return hit;
            bool r = AnyPlaceableInReachUncached(cur, dir, ph);
            _reachCache[key] = r;
            return r;
        }

        static bool AnyPlaceableInReachUncached(SSNode cur, int dir, PhysicsSimulator.Params ph)
        {
            var (ccx, cfy) = StandCell(cur.Px, cur.Py);
            int reach = MaxScan(ph);
            int apex = (Player.jumpHeight > 0 ? Player.jumpHeight : 15) + 1;
            for (int dx = 0; dx <= reach; dx++)
            {
                int x = ccx + dir * dx;
                for (int y = cfy - apex; y <= cfy + PlatformMaxDropTiles; y++)
                    if (CanPlaceReal(x, y)) return true;
                // dir=0 walks x nowhere, cover the neighbour columns the placement scan now tries
                if (dir == 0 && dx == 0)
                    for (int sx = -1; sx <= 1; sx += 2)
                        for (int y = cfy - apex; y <= cfy + PlatformMaxDropTiles; y++)
                            if (CanPlaceReal(ccx + sx, y)) return true;
            }
            return false;
        }

        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? NudgeJumpPlace(
            PlanCtx ctx, SSNode cur, int dir, int hold, PhysicsSimulator.Params ph, int platformTile)
        {
            var state = new PhysicsSimulator.State { Px = cur.Px, Py = cur.Py, Vx = cur.Vx,
                Vy = cur.Vy, Grounded = cur.Grounded };
            var prefix = new List<PhysicsSimulator.ControlInput>();
            for (int i = 0; i < MaxSegFrames && (state.Px - cur.Px) * dir < 4f; i++)
            {
                var input = new PhysicsSimulator.ControlInput { Left = dir < 0, Right = dir > 0 };
                float beforeX = state.Px;
                state = PhysicsSimulator.Step(state, input, ph);
                if (!state.Grounded || (state.Px == beforeX && i > 0)) return null;
                input.Px = state.Px; input.Py = state.Py; input.Vx = state.Vx; input.Vy = state.Vy;
                prefix.Add(input);
            }
            var stopped = AppendBrake(new SSNode { Px = state.Px, Py = state.Py,
                Vx = state.Vx, Vy = state.Vy, Grounded = state.Grounded }, prefix, ph);
            if (!stopped.HasValue || FallHitsLava(prefix, ph)) return null;
            var jump = JumpPlace(ctx, stopped.Value.node, 0, hold, ph, platformTile);
            if (!jump.HasValue) return null;
            prefix.AddRange(jump.Value.frames);
            return (jump.Value.node, prefix);
        }


        internal static int NextJumpDuration(Player player)
        {
            int hold = 0;
            foreach (var jump in Terraria.ModLoader.ExtraJumpLoader.OrderedJumps)
            {
                if (!player.GetJumpState(jump).Available || !jump.CanStart(player)
                    || !Terraria.ModLoader.PlayerLoader.CanStartExtraJump(jump, player)) continue;
                float duration = jump.GetDurationMultiplier(player);
                Terraria.ModLoader.PlayerLoader.ModifyExtraJumpDurationMultiplier(jump, player, ref duration);
                hold = (int)(Player.jumpHeight * duration) + 1;
                break;
            }
            return hold;
        }

        static IEnumerable<RankEdge> ExtraJumpEdges(
            PlanCtx ctx, SSNode cur, PhysicsSimulator.Params ph, int platformTile, int toward)
        {
            var player = ctx.GrapplePlayer;
            if (player == null || !player.releaseJump || !player.AnyExtraJumpUsable()
                || player.wet || player.mount.Active || player.gravDir != 1 || player.slowFall
                || player.grapCount != 0 || player.velocity.Y != 0 || player.gravity <= 0
                || !VanillaContactRegion.Supported(player.position, player.width, player.height)) yield break;
            int hold = NextJumpDuration(player);
            if (hold <= 0 || hold > MaxSegFrames) yield break;
            ph.TrackLiquid = false;
            ph.Gravity = player.gravity;
            if (ph.DryJump <= 0) ph.JumpSpeed = Player.jumpSpeed + player.jumpSpeedBoost;
            ph.JumpHeight = Player.jumpHeight + 1;
            if (platformTile >= 0 && ExtraJumpArc(ctx, cur, ph, platformTile, hold, 0, false) is { } vertical)
                yield return (vertical.node, vertical.frames, vertical.frames.Count + JumpPlaceCost, false, null);
            foreach (bool delayed in new[] { false, true })
                if (ExtraJumpArc(ctx, cur, ph, platformTile, hold, toward, delayed) is { } crossing)
                    yield return (crossing.node, crossing.frames, crossing.frames.Count, false, null);
            foreach (int outward in new[] { -toward, toward })
            {
                if (platformTile >= 0 && ExtraJumpArc(ctx, cur, ph, platformTile, hold, 0, false, outward) is { } side)
                    yield return (side.node, side.frames, side.frames.Count + JumpPlaceCost, false, null);
                if (ExtraJumpArc(ctx, cur, ph, platformTile, hold, -outward, false, outward) is { } turn
                    && turn.node.Py < cur.Py)
                    yield return (turn.node, turn.frames, turn.frames.Count, false, null);
            }
        }

        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? ExtraJumpArc(
            PlanCtx ctx, SSNode cur, PhysicsSimulator.Params ph, int platformTile, int hold, int dir, bool delayed, int outward = 0)
        {
            var player = ctx.GrapplePlayer;
            var s = new PhysicsSimulator.State { Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Grounded = true };
            var prefix = new List<PhysicsSimulator.ControlInput>();
            // 贴在凸檐下时，先沿现有支撑挪到能起跳的位置，再借第一跳让开墙面。
            while (outward != 0 && !VanillaContactRegion.SafeBody(new Vector2(s.Px, s.Py - 16), player.width, player.height))
            {
                var step = new PhysicsSimulator.ControlInput { Left = outward < 0, Right = outward > 0 };
                s = PhysicsSimulator.Step(s, step, ph);
                if (prefix.Count >= BrakeMaxFrames || !s.Grounded || s.UnstableSupport
                    || !VanillaContactRegion.Supported(new Vector2(s.Px, s.Py), player.width, player.height)) return null;
                step.Px = s.Px; step.Py = s.Py; step.Vx = s.Vx; step.Vy = s.Vy;
                prefix.Add(step);
            }
            s.JumpFramesLeft = ph.JumpHeight;
            float clearX = s.Px + outward * (player.width + 16);
            do
            {
                int steer = outward == 0 ? dir : ph.LandingSteer(clearX - s.Px, s.Vx);
                var f = new PhysicsSimulator.ControlInput { Jump = s.JumpFramesLeft > 0, Left = steer < 0, Right = steer > 0 };
                s = PhysicsSimulator.Step(s, f, ph);
                if (s.Grounded || s.UnstableSupport || prefix.Count >= MaxSegFrames || !delayed && s.Vy >= 0) return null;
                f.Px = s.Px; f.Py = s.Py; f.Vx = s.Vx; f.Vy = s.Vy;
                prefix.Add(f);
            } while (prefix[^1].Jump || (delayed ? s.Py < cur.Py : s.Vy < -ph.Gravity));

            ph.JumpHeight = hold;
            var launch = new SSNode { Px = s.Px, Py = s.Py, Vx = s.Vx, Vy = s.Vy };
            var segment = dir == 0 ? JumpPlace(ctx, launch, 0, hold, ph, platformTile)
                : SimulateSegment(launch, dir, hold, ph);
            if (segment is not { } arc || !arc.node.Grounded) return null;
            if (dir == 0)
            {
                var place = arc.frames.Find(f => f.Place);
                if (!place.Place || Math.Abs(arc.node.Py + player.height - place.PlaceCy * 16) > .01f
                    || arc.node.Px >= (place.PlaceCx + 1) * 16 || arc.node.Px + player.width <= place.PlaceCx * 16)
                    return null;
            }
            else
            {
                if (AppendBrake(arc.node, arc.frames, ph) is not { } stopped
                    || !VanillaContactRegion.Supported(new Vector2(stopped.node.Px, stopped.node.Py), player.width, player.height))
                    return null;
                arc = stopped;
            }
            if (!StartupTrajectorySafe(player, prefix, ctx.Hazards)
                || !StartupTrajectorySafe(player, arc.frames, ctx.Hazards, new Vector2(s.Px, s.Py))) return null;
            DiagLog.Write($"[ss-extra-arc] start={StandCell(cur.Px, cur.Py)} launch={prefix.Count} hold={hold} dir={dir} outward={outward} end={StandCell(arc.node.Px, arc.node.Py)}");
            prefix.AddRange(arc.frames);
            return (arc.node, prefix);
        }

        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? JumpPlace(
            PlanCtx ctx, SSNode cur, int dir, int hold, PhysicsSimulator.Params ph, int platformTile, int? aimColumn = null)
        {
            if (hold == 0) return null; // need to leave the ground

            // O(1) 早退:整个跳跃射程盒里一个可放格都没有,下面的弧线模拟必然 noSpot,直接跳过。
            // 盒扫得比真弧宽,所以绝不会误杀一条真实存在的跳放。
            if (!AnyPlaceableInReach(cur, dir, ph)) { ctx.JpNoSpot++; return null; }

            // simulate the free arc to find where to place
            var s = new PhysicsSimulator.State
            {
                Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Vy = cur.Vy,
                Grounded = true, JumpFramesLeft = hold,
            };
            // find the arc apex (highest point): the platform must go AT or BELOW the apex foot, a platform above
            // the apex blocks the ascent / can't be reached. simulate the free arc, track the apex foot cell.
            int apexFootCx = int.MinValue, apexFootCy = 0;
            float minPy = float.MaxValue;
            float? aimPx = aimColumn * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
            if (aimPx.HasValue)
            {
                var arc = SimulateSegment(cur, dir, hold, ph, landingPx: aimPx);
                if (!arc.HasValue) return null;
                var apex = arc.Value.frames.MinBy(frame => frame.Py);
                minPy = apex.Py;
                apexFootCy = (int)((minPy + PhysicsSimulator.PlayerH) / 16f);
                apexFootCx = aimColumn.Value;
            }
            else for (int f = 0; f < MaxSegFrames; f++)
            {
                var input = new PhysicsSimulator.ControlInput { Right = dir > 0, Left = dir < 0, Jump = f < hold };
                s = PhysicsSimulator.Step(s, input, ph);
                if (s.Py < minPy)
                {
                    minPy = s.Py;
                    apexFootCx = (int)((s.Px + PhysicsSimulator.PlayerW / 2f) / 16f);
                    apexFootCy = (int)((s.Py + PhysicsSimulator.PlayerH) / 16f);
                }
                if (s.Vy > 0f && s.Py > minPy + 1f) break; // past apex and descending, apex is locked
            }
            if (apexFootCx == int.MinValue) { ctx.JpNoSpot++; return null; }

            // 从弧顶脚底能落上的最高一行开始，再试较低的落脚点。
            // 列的顺序:弧顶列优先,再左右邻列。斜坡上能锚住的格通常偏向坡面一列,只扫自己那列会一无所获。
            int startFootCy = (int)((cur.Py + PhysicsSimulator.PlayerH) / 16f);
            int placeCx = int.MinValue, placeCy = 0;
            int spots = 0, simulated = 0, rising = 0, brakedCount = 0;
            (SSNode node, List<PhysicsSimulator.ControlInput> frames)? seg = null;
            int firstRow = (int)MathF.Ceiling((minPy + PhysicsSimulator.PlayerH) / 16f);
            foreach (int pcxTry in aimColumn.HasValue ? new[] { apexFootCx } : new[] { apexFootCx, apexFootCx + 1, apexFootCx - 1 })
            {
                for (int py = firstRow; py <= apexFootCy + PlatformMaxDropTiles; py++)
                {
                    if (!CanPlaceReal(pcxTry, py)) continue;
                    if (!ClearOfBody(minPy, pcxTry, py)) continue;
                    spots++;
                    using var preview = new PhysicsSimulator.PlatformPreview(new[] { (pcxTry, py) });
                    var trySeg = SimulateSegment(cur, dir, hold, ph, landingPx: aimPx);
                    if (!trySeg.HasValue || !trySeg.Value.node.Grounded) continue;
                    simulated++;
                    int landFc = (int)((trySeg.Value.node.Py + PhysicsSimulator.PlayerH) / 16f);
                    if (landFc >= startFootCy) continue; // landed at/below start = fell back, not a rise
                    rising++;
                    var braked = AppendBrake(trySeg.Value.node, trySeg.Value.frames, ph);
                    if (!braked.HasValue && dir != 0 && !aimPx.HasValue)
                    {
                        var aimed = SimulateSegment(cur, dir, hold, ph, pcxTry * 16f + 8f - PhysicsSimulator.PlayerW / 2f);
                        if (aimed.HasValue && aimed.Value.node.Grounded
                            && (int)((aimed.Value.node.Py + PhysicsSimulator.PlayerH) / 16f) == py)
                        {
                            braked = AppendBrake(aimed.Value.node, aimed.Value.frames, ph);
                            if (braked.HasValue) DiagLog.Trc($"[ss-jp-brake] restored platform=({pcxTry},{py}) frames={braked.Value.frames.Count}");
                        }
                    }
                    if (!braked.HasValue) { ctx.JpSlidOff++; continue; }
                    brakedCount++;
                    placeCx = pcxTry; placeCy = py; seg = braked; break;
                }
                if (placeCx != int.MinValue) break;
            }
            if (ctx.TraceJumpPlace)
                DiagLog.Write($"[ss-jp-admission] start=({cur.Px},{cur.Py}) vx={cur.Vx} dir={dir} hold={hold} apex=({apexFootCx},{apexFootCy}) spots={spots} landed={simulated} rising={rising} braked={brakedCount}");
            if (placeCx == int.MinValue) { ctx.JpNoSpot++; return null; }
            float probeVy = 0f, probeFootPy = 0f;
            // 必须真的落【在】那块平台上。穿过去落到别处的"放了但没接住"边毫无用处,放进来还会用廉价空操作淹没搜索(指数爆炸)。
            int landFeetCy = (int)((seg.Value.node.Py + PhysicsSimulator.PlayerH) / 16f);
            if (F_LandOnPlat && landFeetCy != placeCy)
            {
                if (ctx.JpFellThrough < 12)
                    DiagLog.Write($"[ss-ft] place=({placeCx},{placeCy}) hold={hold} dir={dir} probeVy={probeVy:0.#} probeFootPy={probeFootPy:0.#} platTopPy={placeCy * 16} landFeetCy={landFeetCy}");
                ctx.JpFellThrough++; return null;
            }
            if (!MarkPlaceFrame(seg.Value.frames, placeCx, placeCy))
            {
                if (ctx.TraceJumpPlace) DiagLog.Write($"[ss-jp-admission] no_place_frame tile=({placeCx},{placeCy}) dir={dir} hold={hold}");
                ctx.JpNoSpot++; return null;
            }

            ctx.JpOk++;
            return seg.Value;
        }

        // 移动跳放横穿:和 JumpPlace(只收比起点高的落点)不同,这里同高/更低也收,只要落点 H 真的降。
        // 放置砖不存进节点(纯物理键,避免组合爆炸。118ab5f 的教训)。H 门限住扇出。
        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? JumpPlaceAcross(
            PlanCtx ctx, SSNode cur, int dir, int hold, PhysicsSimulator.Params ph, int platformTile, int curH)
        {
            if (dir == 0) return null;
            bool drop = hold == 0;
            int startFoot = (int)((cur.Py + PhysicsSimulator.PlayerH) / 16f);
            if (!drop && !AnyPlaceableInReach(cur, dir, ph)) { ctx.JpNoSpot++; return null; }

            var s = new PhysicsSimulator.State
            {
                Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Vy = cur.Vy,
                Grounded = true, JumpFramesLeft = hold,
            };
            // walk the free arc; once descending, the FIRST placeable+supported foot cell is the spot.
            for (int f = 0; f < MaxSegFrames; f++)
            {
                var input = new PhysicsSimulator.ControlInput { Right = dir > 0, Left = dir < 0, Jump = f < hold };
                s = PhysicsSimulator.Step(s, input, ph);
                if (s.Vy <= 0f) continue; // ascending/apex, a platform here can't catch the player
                int fcx = (int)((s.Px + PhysicsSimulator.PlayerW / 2f) / 16f);
                int fcy = (int)((s.Py + PhysicsSimulator.PlayerH + 1f) / 16f);
                if (drop && fcy > startFoot + 5) break;
                if (drop && fcy <= startFoot) continue;
                if (!CanPlaceReal(fcx, fcy)) continue;
                var seg = SimulateWithPlatform(cur, dir, hold, ph, fcx, fcy, platformTile);
                if (!seg.HasValue || !seg.Value.node.Grounded) continue;
                using var preview = new PhysicsSimulator.PlatformPreview(new[] { (fcx, fcy) });
                seg = AppendBrake(seg.Value.node, seg.Value.frames, ph);
                if (!seg.HasValue) { ctx.JpSlidOff++; continue; }
                var (lcx, lcy) = StandCell(seg.Value.node.Px, seg.Value.node.Py);
                // 【必须真的落在那块平台上】。JumpPlace 早就有这条,横穿版漏了
                // 平台是 solidTop 只有顶面接人,人从它旁边穿过去继续往下掉,照样 Grounded、H 照样更低,
                // 于是这条"放了但没接住"的边发得出来。执行时人一路掉回起点,下一轮又选中它,再掉。
                // 现场:(1418,319)→(1420,317) 计划落 317 行,实际落 323 行,d=(8.1,96):横向只差 8px,
                // 竖直差整整 6 行。正是穿过去的形状。这就是换了地方的"跳三下"。
                if (drop ? lcy != fcy - 1 : F_LandOnPlat && lcy != fcy)
                {
                    if (ctx.JpFellThrough < 12)
                        DiagLog.Write($"[ss-ftx] place=({fcx},{fcy}) hold={hold} dir={dir} landFeetCy={lcy} → 穿过去了,不发这条边");
                    ctx.JpFellThrough++; continue;
                }
                if (drop && (seg.Value.node.Px >= (fcx + 1) * 16f
                    || seg.Value.node.Px + PhysicsSimulator.PlayerW <= fcx * 16f)) continue;
                if (!drop && !(ctx.DistField != null && ctx.DistField.TryGetValue((lcx, lcy), out int lh) && lh < curH)) return null;
                if (!MarkPlaceFrame(seg.Value.frames, fcx, fcy)) continue; // unreachable placement → try a different landing
                return seg.Value;
            }
            return null;
        }

        const int   BrakeMaxFrames = 30;

        // 落在窄平台上带残速要反压刹车。落点节点取【实际】停稳的位置。墙或平台边缘挡住滑动也是合法站位,
        // 只有滑到失去地面接触才算这条边废了。
        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? AppendBrake(
            SSNode land, List<PhysicsSimulator.ControlInput> frames, PhysicsSimulator.Params ph)
        {
            var s = new PhysicsSimulator.State { Px = land.Px, Py = land.Py, Vx = land.Vx, Vy = land.Vy, Grounded = true };
            for (int k = 0; k < BrakeMaxFrames && s.Vx != 0f; k++)
            {
                var input = new PhysicsSimulator.ControlInput {
                    Left = s.Vx > ph.AccRun, Right = s.Vx < -ph.AccRun };
                s = PhysicsSimulator.Step(s, input, ph);
                input.Px = s.Px; input.Py = s.Py; input.Vx = s.Vx; input.Vy = s.Vy;
                frames.Add(input);
                if (!s.Grounded) return null; // slid off and started falling, not a valid stand
            }
            if (s.Vx != 0f) return null;
            var node = new SSNode { Px = s.Px, Py = s.Py, Vx = s.Vx, Vy = s.Vy, Grounded = true };
            return (node, frames);
        }

        // 目标格是空的(或可砍) + 至少一个真邻居提供支撑(方块或背景墙)。
        // 跳到最高点时那格得在身体下面【留够一格】:贴着箱底算的落点,起跳差几像素人还在箱子里,执行侧一律否决 (1346,192)。
        static bool ClearOfBody(float apexPy, int wx, int wy)
        {
            int bodyBottomRow = (int)((apexPy + PhysicsSimulator.PlayerH - 1) / 16f);
            return wy > bodyBottomRow + 1;
        }

        // 纯地形判据的缓存。一次搜索里地形不变,而同一格会被问【上百次】:
        // 每个节点 18 个 hold 变体各扫一遍 AnyPlaceableInReach(189 格),相邻节点的盒子还大量重叠。
        // 实测 jplaceL 350064 次/21925ms = 每次 0.063ms,20000 节点就是 22 秒一帧。
        // Plan() 开头清一次即可 -- 期间不会有人改地形(改地形的边只记账,不落地)。
        static readonly System.Collections.Concurrent.ConcurrentDictionary<(int, int), bool> _placeCache = new();
        internal static void ClearPlaceCache() { _placeCache.Clear(); _reachCache.Clear(); }

        static bool CanPlaceReal(int wx, int wy)
        {
            if (AgentTools.Control.ForbiddenAt(ControlBehavior.Placement, wx, wy)) return false;
            if (PhysicsSimulator.HasPreviewPlatforms || PhysicsSimulator.HasExcavations) return CanPlaceRealUncached(wx, wy);
            if (_placeCache.TryGetValue((wx, wy), out bool hit)) return hit;
            bool r = CanPlaceRealUncached(wx, wy);
            _placeCache[(wx, wy)] = r;
            return r;
        }

        internal static bool CanPlaceRealUncached(int wx, int wy)
        {
            if (wx < 0 || wy < 0 || wx >= Main.maxTilesX || wy >= Main.maxTilesY) return false;
            if (PhysicsSimulator.PreviewPlatform(wx, wy)) return false;
            if (!PhysicsSimulator.Excavated(wx, wy) && PlaceSpot.Blocks(wx, wy)) return false;
            if (Predicates.IsLava(wx, wy)) return false;
            return MazeWand.PlatformAnchor(wx, wy);
        }

        // 搭桥要精确停在新砖那一格(一块砖只有一格站立空间,走完整段会滑出去掉下)。一次一块,贪心每步重挑。
        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? BridgePlace(
            SSNode cur, int dir, PhysicsSimulator.Params ph, int platformTile)
        {
            // 没有背景墙时锚点必须紧邻已有支撑,所以 placeCx 只可能是 baseCol±1,没有第二种选择。
            var (lcol, rcol) = Predicates.BodyCols(cur.Px, PhysicsSimulator.PlayerW);
            int footRow = (int)((cur.Py + PhysicsSimulator.PlayerH) / 16f);
            int baseCol = int.MinValue;
            if (dir > 0) { for (int c = rcol; c >= lcol; c--) if (PathPlanner.IsFloorPublic(c, footRow)) { baseCol = c; break; } }
            else { for (int c = lcol; c <= rcol; c++) if (PathPlanner.IsFloorPublic(c, footRow)) { baseCol = c; break; } }
            if (baseCol == int.MinValue) return null;          // no supported foot column, nothing to extend from
            int placeCx = baseCol + dir, placeCy = footRow;
            int scy = footRow - 1;                              // standing (head) row above the support
            if (!CanPlaceReal(placeCx, placeCy)) return null;
            if (PathPlanner.IsBlockPublic(placeCx, scy)) return null;          // walk target (head) blocked
            DiagLog.Write($"[bridge-dbg] dir={dir} px={cur.Px:0.#} footCols[{lcol}..{rcol}] baseCol={baseCol} placeCx={placeCx} placeCy={placeCy}");

            using var preview = new PhysicsSimulator.PlatformPreview(new[] { (placeCx, placeCy) });
            {
                var s = new PhysicsSimulator.State { Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Vy = cur.Vy, Grounded = true };
                // 走到【刚好不再压住 baseCol】,不是走到新砖格心:格心那个位置身体还骑在原来那列上,
                // 落点标签没变被自环删掉,而 bridge 的意义正是脱离原列(腾出干净的头顶去 pillar/跳放)。
                float standPxTarget = dir > 0 ? (baseCol + 1) * 16f : baseCol * 16f - PhysicsSimulator.PlayerW;
                var frames = new List<PhysicsSimulator.ControlInput>();
                for (int f = 0; f < MaxSegFrames; f++)
                {
                    bool past = dir * (s.Px - standPxTarget) >= 0;
                    var input = new PhysicsSimulator.ControlInput
                    {
                        Right = !past ? dir > 0 : s.Vx < -0.05f,
                        Left = !past ? dir < 0 : s.Vx > 0.05f,
                    };
                    var before = s;
                    s = PhysicsSimulator.Step(s, input, ph);
                    input.Px = s.Px; input.Py = s.Py;
                    input.Vx = s.Vx; input.Vy = s.Vy;
                    frames.Add(input);
                    float feet = s.Py + PhysicsSimulator.PlayerH;
                    if (s.Grounded && dir * (s.Px - standPxTarget) >= 0 && MathF.Abs(s.Vx) < 0.1f
                        && MathF.Abs(feet - placeCy * 16f) < 0.1f
                        && s.Px < (placeCx + 1) * 16f && s.Px + PhysicsSimulator.PlayerW > placeCx * 16f)
                    {
                        var first = frames[0];
                        first.Place = true; first.PlaceCx = placeCx; first.PlaceCy = placeCy;
                        frames[0] = first;
                        return (new SSNode { Px = s.Px, Py = s.Py, Vx = s.Vx, Vy = s.Vy, Grounded = true }, frames);
                    }
                    if (s.Px == before.Px && s.Py == before.Py && s.Vx == before.Vx && s.Vy == before.Vy
                        && s.Grounded == before.Grounded && s.WasWet == before.WasWet)
                        break;
                }
                return null;
            }
        }

        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? SimulateWithPlatform(
            SSNode cur, int dir, int hold, PhysicsSimulator.Params ph, int cx, int cy, int platformTile)
        {
            using var preview = new PhysicsSimulator.PlatformPreview(new[] { (cx, cy) });
            return SimulateSegment(cur, dir, hold, ph);
        }

        // Vanilla placement reach = tileRangeX + 手上那件的 tileBoost + blockRange(Player.cs:38990)。
        // 三项都得算:底数是 static 的,blockRange 是每帧的玩家字段(饰品/让步加成),tileBoost 跟着手上那件走
        // (镐子会是 -1)。执行端读 Reach.CanPlace,两边必须是同一个公式。
        // 【原注释说 IsInTileInteractionRange 自动含 blockRange。那是错的】,它一项都不含,
        // 规划器照那个前提算了很久。
        static int HeldBoost
        {
            get { var it = Main.LocalPlayer?.HeldItem; return it == null || it.IsAir ? 0 : it.tileBoost; }
        }
        static int ReachX
        {
            get { var p = Main.LocalPlayer; return Player.tileRangeX + HeldBoost + (p != null ? p.blockRange : 0); }
        }
        static int ReachY
        {
            get { var p = Main.LocalPlayer; return Player.tileRangeY + HeldBoost + (p != null ? p.blockRange : 0); }
        }
        static bool CanReachTile(float px, float py, int cx, int cy)
        {
            int rx = ReachX, ry = ReachY;
            int loX = (int)(px / 16f) - rx;
            int hiX = (int)((px + PhysicsSimulator.PlayerW) / 16f) + rx - 1;
            int loY = (int)(py / 16f) - ry;
            int hiY = (int)((py + PhysicsSimulator.PlayerH) / 16f) + ry - 2;
            return cx >= loX && cx <= hiX && cy >= loY && cy <= hiY;
        }

        // 硬规则:放置必须在弧顶【或之后】(vy >= 0),绝不在上升段。上升时人还在穿过那一行,砖要么没支撑要么被穿过。
        // 弧顶常常够不到远/低的落点(够不着 → UseItem 静默失败 → 腾空僵住 → 摔),所以等下降把人带进射程再放。
        // 曾经在这儿卡过一道"帧数够不够放置"的门(14 帧)。那个数来自【空中 stall 时代】
        // 那会儿执行器会停下等平台出现。现在空中不 stall,放置和飞行并行,门的依据已经不成立,
        // 却把差 1-2 帧的跳放成片砍掉(一处连拒 24 条),所以删了。
        static bool MarkPlaceFrame(List<PhysicsSimulator.ControlInput> frames, int cx, int cy)
        {
            int apex = 0;
            float minPy = float.MaxValue;
            for (int i = 0; i < frames.Count; i++)
                if (frames[i].Py < minPy) { minPy = frames[i].Py; apex = i; }
            // 挑【最早】够得着的那一帧:标晚了平台来不及出现,人掉到平台下方,而平台是 solidTop
            // 只有顶面接人,于是穿过去自由落体 109 格。从弧顶正向扫,第一个够得着的余量最大。
            for (int i = apex; i < frames.Count; i++)
            {
                if (!CanReachTile(frames[i].Px, frames[i].Py, cx, cy)) continue;
                if (BodyInCell(frames[i], cx, cy)) continue;
                var fr = frames[i];
                fr.Place = true; fr.PlaceCx = cx; fr.PlaceCy = cy;
                frames[i] = fr;
                // 留给执行的帧数。不够就说明这条边在物理上根本来不及放,别发它
                return true;
            }
            return false;
        }

        // 【vanilla 不让把砖放进身体里】:WorldGen.PlaceTile 走 Collision.EmptyTile,平台也算 solid;
        // 而放置发生在同一帧移动【之后】,所以拿帧末位置判(一局 6 次 FAILED-AIR 全是脚陷进去 1-3px)
        static bool BodyInCell(PhysicsSimulator.ControlInput f, int cx, int cy)
        {
            int px = (int)f.Px, py = (int)f.Py;
            if (px + PhysicsSimulator.PlayerW <= cx * 16 || px >= cx * 16 + 16) return false;
            if (py >= cy * 16 + 16) return false;
            int feet = py + PhysicsSimulator.PlayerH;
            if (feet > cy * 16) return true;
            if (feet < cy * 16) return false;
            // 脚正好贴着顶面:模拟里是这块虚拟平台托着,真身会陷进去。只有别的东西托着才算清
            int l = (int)(f.Px / 16f), r = (int)((f.Px + PhysicsSimulator.PlayerW - 1f) / 16f);
            for (int c = l; c <= r; c++)
                if (c != cx && Predicates.IsSolid(c, cy)) return false;
            return true;
        }

        // 人从平台上下来:按住 Down 直到离开起始平台(这样才能落在下面的平台/地板而不是一路穿过去),方向键全程按住。
        // 穿平台时 Down 按到脚底比出发面低这么多就松手。要比平台间距(16px)【小】,
        // 不然下一层也被穿掉;又要够人真的脱离出发那层,所以取 1px
        const float DropReleasePx = 1f;

        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? SimulateDrop(SSNode cur, int dir, PhysicsSimulator.Params ph)
        {
            var s = new PhysicsSimulator.State { Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Vy = cur.Vy, Grounded = true };
            var frames = new List<PhysicsSimulator.ControlInput>();
            float startFeetY = cur.Py + PhysicsSimulator.PlayerH;
            bool leftStart = false; // must clear the start platform before a grounded frame counts as landing
            for (int f = 0; f < MaxSegFrames; f++)
            {
                // 【Down 只按到刚离开起始那层】。原来按满 16px:而下一层平台面就在 +16px,
                // 等于人是【带着 Down】穿过下一层的 -- fallThrough 让它也接不住,于是一路穿到底。
                // 后果是"下降一格"这条边根本产不出来:drop 边的落点永远在很深的地方,H 巨大,
                // A* 只好绕"跳上去再掉下来",而那条落回原地 -> 每 38 帧重规划一次,循环 3700 帧。
                // 松开之后是普通自由落体,下一层平台会正常接住。
                bool stillOnStart = (s.Py + PhysicsSimulator.PlayerH) < startFeetY + DropReleasePx;
                var input = new PhysicsSimulator.ControlInput { Down = stillOnStart, Left = dir < 0, Right = dir > 0 };
                s = PhysicsSimulator.Step(s, input, ph);
                input.Px = s.Px; input.Py = s.Py; input.Vx = s.Vx; input.Vy = s.Vy;
                frames.Add(input);
                if (!s.Grounded) leftStart = true;
                if (s.Grounded && leftStart) break; // landed below after clearing the platform
            }
            if (frames.Count == 0) return null;
            var node = new SSNode { Px = s.Px, Py = s.Py, Vx = s.Vx, Vy = s.Vy, Grounded = s.Grounded };
            if (!node.Grounded) return null;
            if (MathF.Abs(node.Py - cur.Py) < 1f) return null; // didn't drop
            // 不再复查 IsFloorPublic:物理 Grounded 就是权威落点。StandCell 把亚像素的 py 向上取整时这个检查会误杀真实下落
            // (和自由落体那个 bug 同源,commit dc2a9e6) → drop 边消失 → 只能手动挖掉平台才能继续。
            return (node, frames);
        }

        // 评分不用落点那一格的 H,用"从落点能望到的最低 H":跨多格的坎能骗过 greedy。(4854,379) 往下掉涨 30、
        // 回头只涨 2 于是选回头,可回头是来路;真相是再走一步就降 78。半径 18 是实测:出口在 14 格外,留余量。
        const int LookaheadRadius = 18;
        const int LookaheadBudget = 400;   // 望多少格封顶,保证不随地形爆炸

        static int LookaheadH(System.Collections.Generic.Dictionary<(int, int), int> field,
            int sx, int sy, int landH,
            System.Collections.Generic.Dictionary<(int, int), int> cache)
        {
            if (cache.TryGetValue((sx, sy), out int hit)) return hit;
            int best = landH;
            var seen = new System.Collections.Generic.HashSet<(int, int)> { (sx, sy) };
            var q = new System.Collections.Generic.Queue<(int x, int y)>();
            q.Enqueue((sx, sy));
            int visited = 0;
            while (q.Count > 0 && visited < LookaheadBudget)
            {
                var (cx0, cy0) = q.Dequeue();
                visited++;
                for (int i = 0; i < 4; i++)
                {
                    int nx = cx0 + (i == 0 ? 1 : i == 1 ? -1 : 0);
                    int ny = cy0 + (i == 2 ? 1 : i == 3 ? -1 : 0);
                    if (System.Math.Abs(nx - sx) + System.Math.Abs(ny - sy) > LookaheadRadius) continue;
                    if (!seen.Add((nx, ny))) continue;
                    // 只在身体过得去的格子上漫延,不然会穿墙望见墙那边的低 H(那边根本走不过去)
                    if (!Predicates.IsPassable(nx, ny)) continue;
                    if (!field.TryGetValue((nx, ny), out int nh)) continue;
                    if (nh < best) best = nh;
                    q.Enqueue((nx, ny));
                }
            }
            cache[(sx, sy)] = best;
            return best;
        }

        const int DropSplitMin = 6;      // 落差小于这个不值得拆
        static IEnumerable<(SSNode node, List<PhysicsSimulator.ControlInput> frames, float cost)> SplitFall(
            SSNode cur, List<PhysicsSimulator.ControlInput> frames, int platformTile)
        {
            if (platformTile < 0 || frames == null || frames.Count == 0) yield break;
            int startCy = (int)((cur.Py + PhysicsSimulator.PlayerH) / 16f);
            var last = frames[frames.Count - 1];
            int endCy = (int)((last.Py + PhysicsSimulator.PlayerH) / 16f);
            if (endCy - startCy < DropSplitMin) yield break;
            var emitted = new HashSet<int>();
            for (int i = 0; i < frames.Count; i++)
            {
                var fr = frames[i];
                if (fr.Vy <= 0f) continue;                    // 只在下落段接
                int feetCy = (int)((fr.Py + PhysicsSimulator.PlayerH) / 16f);
                int fell = feetCy - startCy;
                if (fell < 3) continue;
                if (feetCy >= endCy - 1) break;               // 已经快到底了,不如让它自己落
                if (!emitted.Add(fell)) continue;
                int cx = (int)((fr.Px + PhysicsSimulator.PlayerW / 2f) / 16f);
                int cy = feetCy + 2;                          // 脚下第二格
                if (cx < 1 || cy < 1 || cx >= Main.maxTilesX - 1 || cy >= Main.maxTilesY - 1) break;
                if (!Predicates.Vacant(cx, cy)) continue;
                if (!MazeWand.AnchorFor(cx, cy)) continue;   // 岩浆格按方块的锚点规则判
                var take = frames.GetRange(0, i + 1);
                if (!MarkPlaceFrame(take, cx, cy)) continue;
                var node = new SSNode
                {
                    Px = cx * 16f + 8f - PhysicsSimulator.PlayerW / 2f,
                    Py = cy * 16f - PhysicsSimulator.PlayerH,
                    Vx = 0f, Vy = 0f, Grounded = true,
                };
                yield return (node, take, take.Count);
            }
        }

        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? RunUpJump(
            SSNode start, SSNode walkEnd, int dir, int hold, PhysicsSimulator.Params ph)
        {
            if (!walkEnd.Grounded || MathF.Abs(walkEnd.Py - start.Py) > 1f) return null;
            float edge = dir > 0 ? walkEnd.Px + PhysicsSimulator.PlayerW : walkEnd.Px;
            int wall = (int)MathF.Floor((edge + dir) / 16f);
            int foot = (int)((walkEnd.Py + PhysicsSimulator.PlayerH - 1f) / 16f);
            if (!DigSolid(wall, foot) && !DigSolid(wall, foot - 1) && !DigSolid(wall, foot - 2)) return null;
            float distance = dir > 0 ? wall * 16f - start.Px - PhysicsSimulator.PlayerW : start.Px - (wall + 1) * 16f;
            if (distance < 16f) return null;
            float takeoff = start.Px + dir * MathF.Min(24f, distance - 12f);
            var run = SimulateSegment(start, dir, 0, ph, walkStopPx: takeoff);
            if (!run.HasValue || !run.Value.node.Grounded || MathF.Abs(run.Value.node.Py - start.Py) > 1f) return null;
            var jump = SimulateSegment(run.Value.node, dir, hold, ph);
            if (!jump.HasValue || !jump.Value.node.Grounded) return null;
            float landingEdge = dir > 0 ? jump.Value.node.Px : jump.Value.node.Px + PhysicsSimulator.PlayerW;
            if (dir * (landingEdge - (dir > 0 ? (wall + 1) * 16f : wall * 16f)) < 0) return null;
            run.Value.frames.AddRange(jump.Value.frames);
            return (jump.Value.node, run.Value.frames);
        }

        static bool SegDiag;   // when set, SimulateSegment logs why each walk/jump returned null (diagnose EXPAND-EMPTY)

        // SegDiag 只在【饥饿】和【一条边都没有】这两刻开,不会刷屏。所以它的输出必须走 EventLog,
        // 不能走默认关着的 Trc。上一次 EXPAND-EMPTY 只留下一句"一条边都没生成",理由全被开关吞了。
        static void SegLog(string msg) { if (SegDiag) EventLog.W(Ev.Fail, msg); }
        static readonly bool ProfileShift = Environment.GetEnvironmentVariable("TB_NAV_PROFILE") == "1";
        static readonly bool VerifyPrefix = Environment.GetEnvironmentVariable("TB_VERIFY_JUMP_PREFIX") == "1";
        internal sealed class JumpPrefix
        {
            internal int Length, Checks;
            internal PhysicsSimulator.State State;
            internal bool Airborne;
            internal readonly List<PhysicsSimulator.ControlInput> Reference = VerifyPrefix ? new() : null;
        }

        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? SimulateSegment(
            SSNode cur, int dir, int hold, PhysicsSimulator.Params ph, float? landingPx = null, float? walkStopPx = null,
            int frameLimit = MaxSegFrames, List<PhysicsSimulator.ControlInput> buffer = null, JumpPrefix prefix = null)
        {
            int start = prefix?.Length ?? 0;
            var s = start > 0 ? prefix.State : new PhysicsSimulator.State
            {
                Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Vy = cur.Vy,
                Grounded = true, JumpFramesLeft = prefix == null ? hold : int.MaxValue,
            };
            var frames = buffer ?? new List<PhysicsSimulator.ControlInput>();
            frames.RemoveRange(start, frames.Count - start);
            bool everAirborne = start > 0 && prefix.Airborne;
            float startPx = s.Px;
            int unchanged = 0;
            for (int f = start; f < frameLimit; f++)
            {
                int steer = dir;
                if (landingPx.HasValue) steer = ph.LandingSteer(landingPx.Value - s.Px, s.Vx);
                var input = new PhysicsSimulator.ControlInput
                {
                    Right = steer > 0, Left = steer < 0, Jump = f < hold,
                };
                var previous = s;
                s = PhysicsSimulator.Step(s, input, ph);
                input.Px = s.Px; input.Py = s.Py; input.Vx = s.Vx; input.Vy = s.Vy;
                frames.Add(input);
                if (!s.Grounded) everAirborne = true;
                if (s.Grounded && everAirborne)
                {
                    // 泰拉的跳跃碰地后不能立刻起跳,至少在地上待一帧,带着残余 vx 滑行。
                    // 规划器原先在触地帧就结束边,漏掉这一帧滑行 → 每条边的落点都比执行短 ~vx*1帧(~3px) → 接缝漂移累积。
                    var sf = landingPx.HasValue ? new PhysicsSimulator.ControlInput {
                        Left = s.Vx > ph.AccRun, Right = s.Vx < -ph.AccRun } : input;
                    sf.Jump = false;
                    var settle = PhysicsSimulator.Step(s, sf, ph);
                    sf.Px = settle.Px; sf.Py = settle.Py; sf.Vx = settle.Vx; sf.Vy = settle.Vy;
                    frames.Add(sf);
                    s = settle;
                    break;
                }
                if (prefix != null && f + 1 == hold)
                {
                    prefix.Length = frames.Count;
                    prefix.State = s;
                    prefix.Airborne = everAirborne;
                    s.JumpFramesLeft = s.JumpHStart = 0;
                }
                if (s.Grounded && hold == 0)
                {
                    // 脚悬在空中时别结束走路边(比如刚走下一格宽的平台):模拟器还会读到一帧 Grounded,
                    // 在这儿结束会产出被拒的假站位,把"走下崖"这条边杀掉。继续模拟,让人真的落到下面的地板。
                    var (wcx, wcy) = StandCell(s.Px, s.Py);
                    bool footSupported = PathPlanner.IsFloorPublic(wcx, wcy + 1);
                    if (footSupported && walkStopPx.HasValue && dir * (s.Px - walkStopPx.Value) >= 0) break;
                    // 走满一个完整步幅再结束,不是 24px。24px 时边死在加速斜坡里(0.08/帧,要 37 帧才到 maxRun),
                    // 于是每条走路边平均 ~1px/帧,看起来比跳慢得多,A* 在平地上就一路跳。步幅取一次跳的射程,两者才可比。
                    if (footSupported && MathF.Abs(s.Px - startPx) >= WalkStridePx) break;
                }
                // Once jump is released the same state produces the same steering and physics step.
                if (!input.Jump && SameMotion(previous, s))
                {
                    if (++unchanged >= FreezeTailKeep - 1) break;
                }
                else unchanged = 0;
            }
            if (frames.Count == 0)
            {
                if (SegDiag) SegLog($"[ss-seg] dir={dir} hold={hold} NULL: 一帧都没有");
                return null;
            }
            // 模拟器把岩浆当空气,穿过岩浆落到对岸也报 Grounded(日志:jump→(3427,1135) 掉92行进坑)
            if (FallHitsLava(frames, ph))
            {
                if (SegDiag) SegLog($"[ss-seg] dir={dir} hold={hold} NULL: 轨迹穿过岩浆");
                return null;
            }
            var node = new SSNode { Px = s.Px, Py = s.Py, Vx = s.Vx, Vy = s.Vy, Grounded = s.Grounded };
            bool brakedForTakeoff = walkStopPx.HasValue && landingPx.HasValue && MathF.Abs(node.Vx) < MathF.Abs(cur.Vx);
            if (!brakedForTakeoff && MathF.Abs(node.Px - cur.Px) < 1f && MathF.Abs(node.Py - cur.Py) < 1f)
            {
                if (SegDiag) SegLog($"[ss-seg] dir={dir} hold={hold} NULL: 没动 (dpx={node.Px - cur.Px:0.#} dpy={node.Py - cur.Py:0.#}) gnd={node.Grounded}");
                return null;
            }
            // 脆:水里重力太弱,人浮在空格上方模拟器仍读 Grounded=true。落地点的两个脚列下面【没有真地板】就是假站位。拒掉,
            // 逼 A* 去放平台,而不是"走"过开阔水面然后循环。只管落地边,腾空的下落/跳跃边不受影响。
            if (node.Grounded)
            {
                var (ncx, ncy) = StandCell(node.Px, node.Py);
                // 斜坡/半砖撑得住人但 IsFloorPublic 不认 → 被误判成假站位,把每一条从半砖起跳/起步的边都杀了(EXPAND-EMPTY 死穴)。
                // DigSolid 认斜坡半砖为支撑,所以两者取其一即可。
                if (!PathPlanner.IsFloorPublic(ncx, ncy + 1) && !DigSolid(ncx, ncy + 1))
                {
                    if (SegDiag)
                    {
                        var bt = Main.tile[ncx, ncy + 1];
                        // hasTile=False 时 TileType 是 0(泥土),tileSolid[0] 恒真 --
                        // 照打会输出 "hasTile=False solid=True" 这种自相矛盾的行,查日志时被它带偏过
                        string btDesc = bt.HasTile
                            ? $"type={bt.TileType} slope={(int)bt.Slope} half={bt.IsHalfBlock} solid={Main.tileSolid[bt.TileType]} solidTop={Main.tileSolidTop[bt.TileType]}"
                            : "空的(没有tile)";
                        SegLog($"[ss-seg] dir={dir} hold={hold} NULL: 假站位 ({ncx},{ncy}); 下面({ncx},{ncy + 1}) {btDesc}");
                    }
                    return null;
                } // reported stand cell has no floor = fake
            }
            if (SegDiag)
            {
                var (x, y) = StandCell(node.Px, node.Py);
                SegLog($"[ss-seg] dir={dir} hold={hold} OK -> ({x},{y}) gnd={node.Grounded}");
            }
            return (node, frames);
        }

        internal static SSResult PlanStartupSegment(Player player, Vector2 destination, NavigationHazards.Trap[] traps)
        {
            if (player.dead || player.width != PhysicsSimulator.PlayerW || player.height != PhysicsSimulator.PlayerH
                || player.gravDir != 1 || player.wet || player.mount.Active || player.grapCount > 0
                || player.dashDelay < 0 || player.slowFall || player.controlJump && player.jump > 0) return null;
            var start = player.position;
            int direction = Math.Sign(destination.X - start.X);
            var origin = new SSNode { Px = start.X, Py = start.Y, Vx = player.velocity.X,
                Vy = player.velocity.Y, Grounded = player.velocity.Y == 0 };
            var physics = PhysicsSimulator.Params.FromPlayer(player);
            var directions = Math.Abs(destination.X - start.X) < 8 ? new[] { 0, -1, 1 } : new[] { direction };
            var holds = !origin.Grounded || !player.releaseJump ? new[] { 0 } : new[] { 0, 8, physics.JumpHeight };
            float initialDistance = Vector2.Distance(start, destination);
            float bestRate = 0;
            SSResult result = null;
            foreach (int steer in directions)
            foreach (int hold in holds)
            {
                var segment = SimulateSegment(origin, steer, hold, physics, walkStopPx: destination.X, frameLimit: 80);
                if (segment is not { } candidate || !candidate.node.Grounded || candidate.node.Vy != 0) continue;
                var end = new Vector2(candidate.node.Px, candidate.node.Py);
                float progress = initialDistance - Vector2.Distance(end, destination);
                float rate = progress / candidate.frames.Count;
                if (progress < 8 || rate <= bestRate || !StartupTrajectorySafe(player, candidate.frames, traps)
                    || !FallSafety.SafeTrajectory(player, start, candidate.frames, out _, allowMitigation:true)) continue;
                var stopped = AppendBrake(candidate.node, new List<PhysicsSimulator.ControlInput>(), physics);
                if (stopped is not { } brake || !StartupTrajectorySafe(player, brake.frames, traps, end)) continue;
                var (x, y) = StandCell(end.X, end.Y);
                if (AgentTools.Control.ForbiddenAt(ControlBehavior.Navigation, x, y)) continue;
                bestRate = rate;
                result = new SSResult { Found = true, StartPx = start.X, StartPy = start.Y, GoalWx = x, GoalWy = y,
                    CostFrames = candidate.frames.Count, RequireFrameReplay = true, StartupSegment = true };
                result.Steps.Add(new ExecStep { Frames = candidate.frames, TargetCx = x, TargetCy = y,
                    LandPx = end.X, LandPy = end.Y });
            }
            return result;
        }

        static bool StartupTrajectorySafe(Player player, List<PhysicsSimulator.ControlInput> frames,
            NavigationHazards.Trap[] traps, Vector2? from = null)
        {
            Vector2 previous = from ?? player.position;
            foreach (var frame in frames)
            {
                var next = new Vector2(frame.Px, frame.Py);
                if (!StartupStepSafe(player, previous, next, traps)) return false;
                previous = next;
            }
            return true;
        }

        static bool StartupStepSafe(Player player, Vector2 previous, Vector2 next, NavigationHazards.Trap[] traps)
            => LocalStepSafe(player, previous, next, traps, allowLiquid: false);

        static bool LocalStepSafe(Player player, Vector2 previous, Vector2 next, NavigationHazards.Trap[] traps,
            bool allowLiquid)
        {
            if (!VanillaContactRegion.SafeBody(next, player.width, player.height)
                || traps != null && !NavigationHazards.BodySafe(traps, previous, next, player.width, player.height)
                || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,
                    next.X / 16, next.Y / 16, player.width / 16f, player.height / 16f)) return false;
            int bottom = (int)((next.Y + player.height) / 16f);
            for (int x = (int)(next.X / 16); x <= (int)((next.X + player.width - .01f) / 16); x++)
            for (int y = (int)(next.Y / 16); y <= bottom; y++)
            {
                var tile = Main.tile[x, y];
                if (!allowLiquid && tile.LiquidAmount > 0 || tile.HasUnactuatedTile && tile.TileType is
                    Terraria.ID.TileID.PressurePlates or Terraria.ID.TileID.WeightedPressurePlate
                    or Terraria.ID.TileID.LandMine or Terraria.ID.TileID.RollingCactus
                    or Terraria.ID.TileID.Cobweb or Terraria.ID.TileID.HoneyBlock) return false;
            }
            return true;
        }

        static bool CanSuppressFlotation(Player player) => player.wet && player.canFloatInWater
            && !player.honeyWet && !player.lavaWet && !player.shimmerWet && player.gravDir == 1f
            && player.grapCount == 0 && !player.dead && (player.gills || player.accMerman
                || NavigationAirPocket.BreathBudget(player) > NavigationAirPocket.EscapeReserveFrames);

        internal static bool HasFloatingFooting(Player player)
        {
            if (!CanSuppressFlotation(player)) return false;
            bool up = Collision.up, down = Collision.down;
            try
            {
                return Collision.TileCollision(player.position, Vector2.UnitY, player.width, player.height,
                    fallThrough: true, fall2: true).Y <= .01f;
            }
            finally { Collision.up = up; Collision.down = down; }
        }

        internal static SSResult PlanControlledDive(Player player, int goalWx, int goalWy,
            Dictionary<(int, int), int> routeField, NavigationHazards.Trap[] traps)
        {
            if (!CanSuppressFlotation(player)
                || player.width != PhysicsSimulator.PlayerW || player.height != PhysicsSimulator.PlayerH) return null;

            var from = StandCell(player.position.X, player.position.Y);
            if (!routeField.TryGetValue(from, out int startCost)) return null;
            int breath = player.gills || player.accMerman ? int.MaxValue : NavigationAirPocket.BreathBudget(player);
            int frameLimit = Math.Min(100, breath - NavigationAirPocket.EscapeReserveFrames);
            if (frameLimit <= 0) return null;

            var start = player.position;
            var physics = PhysicsSimulator.Params.FromPlayer(player);
            var origin = new PhysicsSimulator.State { Px = start.X, Py = start.Y, Vx = player.velocity.X,
                Vy = player.velocity.Y, WasWet = true };
            bool up = Collision.up, down = Collision.down, stair = Collision.stair, stairFall = Collision.stairFall;
            bool honey = Collision.honey, shimmer = Collision.shimmer;
            SSResult result = null;
            int bestCost = int.MaxValue;
            bool bestClearsBodyHeight = false;
            bool descendingRoute = (goalWy - from.cy) * 16 >= player.height;
            int toward = goalWx < from.cx ? -1 : 1;
            try
            {
                foreach (int direction in new[] { 0, toward, -toward })
                {
                    var state = origin;
                    var frames = new List<PhysicsSimulator.ControlInput>(frameLimit);
                    for (int frame = 0; frame < frameLimit; frame++)
                    {
                        var previous = new Vector2(state.Px, state.Py);
                        var input = new PhysicsSimulator.ControlInput { Down = true, Left = direction < 0, Right = direction > 0 };
                        state = PhysicsSimulator.Step(state, input, physics);
                        var next = new Vector2(state.Px, state.Py);
                        if (!LocalStepSafe(player, previous, next, traps, allowLiquid: true)) break;
                        input.Px = state.Px; input.Py = state.Py; input.Vx = state.Vx; input.Vy = state.Vy;
                        frames.Add(input);
                        if (!Collision.WetCollision(next, player.width, player.height)
                            || state.Grounded && Vector2.DistanceSquared(previous, next) < .01f) break;
                    }
                    if (frames.Count == 0) continue;
                    var land = frames[^1];
                    var to = StandCell(land.Px, land.Py);
                    float depth = land.Py - start.Y;
                    bool clearsBodyHeight = descendingRoute && depth >= player.height;
                    if (to.cy <= from.cy || depth < 8f || !routeField.TryGetValue(to, out int cost)
                        || !clearsBodyHeight && cost >= startCost
                        || result != null && (bestClearsBodyHeight && !clearsBodyHeight
                            || bestClearsBodyHeight == clearsBodyHeight && cost >= bestCost)
                        || RecedingNav.BlocksCycleEdge(player, from, to)
                        || !FallSafety.SafeTrajectory(player, start, frames)) continue;
                    bestCost = cost;
                    bestClearsBodyHeight = clearsBodyHeight;
                    result = new SSResult { Found = true, StartPx = start.X, StartPy = start.Y, GoalWx = to.cx,
                        GoalWy = to.cy, CurH = startCost, CostFrames = frames.Count,
                        RequireFrameReplay = true, ControlledDive = true };
                    result.Steps.Add(new ExecStep { Frames = frames, TargetCx = to.cx, TargetCy = to.cy,
                        LandPx = land.Px, LandPy = land.Py });
                }
            }
            finally
            {
                Collision.up = up; Collision.down = down; Collision.stair = stair; Collision.stairFall = stairFall;
                Collision.honey = honey; Collision.shimmer = shimmer;
            }
            return result;
        }

        // 走下崖边顺着重力落到真地板。不挖,任意深度,全程按住 gdir(人下落时就是一直按着方向)。
        // 人根本没离地(这儿没崖,普通走路已覆盖)或引信内没落地,返回 null。
        const int FallMinDropPx = 32;   // must drop >=2 tiles, else it's a step plain walk/jump handles
        static bool SameMotion(PhysicsSimulator.State a, PhysicsSimulator.State b)
            => a.Px == b.Px && a.Py == b.Py && a.Vx == b.Vx && a.Vy == b.Vy
                && a.Grounded == b.Grounded && a.WasWet == b.WasWet
                && a.JumpFramesLeft == b.JumpFramesLeft && a.JumpHStart == b.JumpHStart;

        static (SSNode node, List<PhysicsSimulator.ControlInput> frames)? FreeFall(SSNode cur, int gdir, PhysicsSimulator.Params ph,
            List<PhysicsSimulator.ControlInput> frames)
        {
            var s = new PhysicsSimulator.State { Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Vy = cur.Vy, Grounded = true };
            frames.Clear();
            bool everAirborne = false;
            float startPy = s.Py;
            for (int f = 0; f < MaxSegFrames; f++)
            {
                // hold the direction only until the feet leave the ledge; once airborne, release it so the player
                // drops vertically (a human doesn't keep steering mid-fall, holding it sails far past the target).
                bool airborne = !s.Grounded;
                var input = new PhysicsSimulator.ControlInput { Right = !airborne && gdir > 0, Left = !airborne && gdir < 0 };
                var previous = s;
                s = PhysicsSimulator.Step(s, input, ph);
                if (SameMotion(previous, s)) return null;
                input.Px = s.Px; input.Py = s.Py; input.Vx = s.Vx; input.Vy = s.Vy;
                frames.Add(input);
                if (!s.Grounded) everAirborne = true;
                else if (everAirborne) break;   // landed
            }
            if (!everAirborne || !s.Grounded) return null;          // no cliff, or never landed
            if (s.Py - startPy < FallMinDropPx) return null;        // shallow step, not a fall
            // 掉进岩浆这把就完了,得重开。所以这条边【不发】。物理 Step 把岩浆当空气,
            // 落点和整条下落轨迹都要查:穿过岩浆再落到对岸石头上,人已经死了。
            if (FallHitsLava(frames, ph)) return null;
            // 不复查 IsFloorPublic:真实下落后物理 Step 返回的 Grounded 就是权威落点。
            // 假站位守卫会在 StandCell 把亚像素 py 向上取整时误杀真实的竖直下落 ((2944,364) 的 bug)。
            var node = new SSNode { Px = s.Px, Py = s.Py, Vx = s.Vx, Vy = s.Vy, Grounded = true };
            return (node, new List<PhysicsSimulator.ControlInput>(frames));
        }

        // 站不上去的目标格 = 不可达,搜索会烧光整个预算。navwand 点击有两种:目标浮在空中,或点进了实心块。
        // 身子扫过的每一格都查岩浆。只查落点不够:高速下落一帧走十几像素,能直接跨过整层岩浆。

        static bool FallHitsLava(List<PhysicsSimulator.ControlInput> frames, PhysicsSimulator.Params ph)
        {
            foreach (var f in frames) if (BodyTouchesLava(f.Px, f.Py)) return true;
            if (frames.Count == 0 || frames[^1].Vy != 0f) return false;
            var last = frames[^1];
            var coast = new PhysicsSimulator.State { Px = last.Px, Py = last.Py,
                Vx = last.Vx, Vy = last.Vy, Grounded = true };
            for (int i = 0; i < 60 && (coast.Vx != 0f || coast.Vy != 0f); i++)
            {
                coast = PhysicsSimulator.Step(coast, default, ph);
                if (BodyTouchesLava(coast.Px, coast.Py))
                {
                    SegLog($"[ss-lava-coast] end=({last.Px:0.#},{last.Py:0.#}) vx={last.Vx:0.##} hit_after={i + 1}");
                    return true;
                }
            }
            return false;
        }

        static bool BodyTouchesLava(float px, float py)
        {
            int x0 = (int)(px / 16f), x1 = (int)((px + PhysicsSimulator.PlayerW - 1) / 16f);
            int y0 = (int)(py / 16f), y1 = (int)((py + PhysicsSimulator.PlayerH - 1) / 16f);
            for (int x = x0; x <= x1; x++)
                for (int y = y0; y <= y1; y++)
                    if (Predicates.IsLava(x, y)) return true;
            return false;
        }

        // 在同一列里按距离【双向】找最近可站格:向上是从块里爬到表面,向下是把悬空目标落到地板。
        const int GoalSnapMaxDrop = 40;
        // 岩浆里放不了任何东西,人去了也白去。所以"能站"必须排除泡在岩浆里和踩在岩浆面上。
        // 原来只问地板和方块,于是空中目标一路下落、落进岩浆池就当成落脚点,等于主动往岩浆里导航。
        // 判据只此一份。原来这里只查 2 行岩浆(身子有 3 行),而 PathPlanner 那份还认为平台不算站得住
        static bool Standable(int gx, int gy) => CellKind.Stands(gx, gy);
        public static int SnapGoalToStandable(int gx, int gy)
        {
            if (Standable(gx, gy)) return gy;
            // 点进方块 → 向上爬到表面(有界,表面就在几格内)。点在空中 → 一路往下落,多深都行
            // "点空中"的意思就是"去它下面的地",给下落设上限会把目标留在深坑上方飘着,A* 烧光预算也够不到。
            if (PathPlanner.IsBlockPublic(gx, gy))
            {
                for (int d = 1; d <= GoalSnapMaxDrop; d++)
                    if (Standable(gx, gy - d)) return gy - d;
                return gy;
            }
            for (int y = gy + 1; y < Main.maxTilesY - 1; y++)
                if (Standable(gx, y)) return y;
            return gy;
        }

        // 临时失败诊断:start↔goal 区域的 ASCII 图叠上已探索前沿,用来看"本该存在的路为什么没找到"。
        // '@'=起点 'G'=目标 '#'=实心 '='=平台 '/'=斜坡半砖 '*'=已探索空气 '.'=空气
        static void DumpTerrain(SSNode start, int goalWx, int goalWy, List<(float px, float py)> explored)
        {
            var (sx, sy) = StandCell(start.Px, start.Py);
            int minX = Math.Min(sx, goalWx) - 6, maxX = Math.Max(sx, goalWx) + 6;
            int minY = Math.Min(sy, goalWy) - 4, maxY = Math.Max(sy, goalWy) + 4;
            if (maxX - minX > 80) maxX = minX + 80;
            if (maxY - minY > 40) maxY = minY + 40;

            var exp = new HashSet<(int, int)>();
            foreach (var (px, py) in explored)
                exp.Add(StandCell(px, py));

            DiagLog.Write($"[ss-map] FAIL start=({sx},{sy}) goal=({goalWx},{goalWy}) region x[{minX},{maxX}] y[{minY},{maxY}]");
            for (int y = minY; y <= maxY; y++)
            {
                var sb = new System.Text.StringBuilder();
                for (int x = minX; x <= maxX; x++)
                {
                    char c;
                    if (x == sx && y == sy) c = '@';
                    else if (x == goalWx && y == goalWy) c = 'G';
                    else if (PathPlanner.IsBlockPublic(x, y)) c = '#';
                    else if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) c = ' ';
                    else
                    {
                        var t = Main.tile[x, y];
                        if (t.HasTile && Terraria.ID.TileID.Sets.Platforms[t.TileType]) c = '=';
                        else if (t.HasTile && ((int)t.Slope != 0 || t.IsHalfBlock)) c = '/';
                        else if (exp.Contains((x, y))) c = '*';
                        else c = '.';
                    }
                    sb.Append(c);
                }
                DiagLog.Write($"[ss-map] {y,5} {sb}");
            }
        }

        static bool ReachedGoal(SSNode s, float goalCx, float goalFeetY)
        {
            float cx = s.Px + PhysicsSimulator.PlayerW / 2f;
            float feetY = s.Py + PhysicsSimulator.PlayerH;
            return s.Grounded && MathF.Abs(cx - goalCx) <= 12f && MathF.Abs(feetY - goalFeetY) <= 12f;
        }

        const float TrendClimbDyWeight = 4f;
        const float TrendNearDyTiles = 2f;
        const float DistStepCost = 8f; // h per coarse-BFS step (≈ frames to traverse one cell)

        // 迷宫场是无记忆的 2D 代价格,只看总代价、看不见【顺序】,于是"先上后右"和"先右后上" H 相同,
        // 而物理上天差地别(水平速度喂给跳跃)。粗化成 N×N 块后块内 H 是平的,A* 不再追逐逐格竖直梯度爬直柱。
        const int HBlockSize = 8;

        static int BlockMinH(PlanCtx ctx, int cx, int cy)
        {
            int bx = (cx < 0 ? cx - HBlockSize + 1 : cx) / HBlockSize;
            int by = (cy < 0 ? cy - HBlockSize + 1 : cy) / HBlockSize;
            if (ctx.BlockH != null && ctx.BlockH.TryGetValue((bx, by), out int cached)) return cached;
            int best = int.MaxValue;
            int x0 = bx * HBlockSize, y0 = by * HBlockSize;
            for (int x = x0; x < x0 + HBlockSize; x++)
                for (int y = y0; y < y0 + HBlockSize; y++)
                    if (ctx.DistField.TryGetValue((x, y), out int v) && v < best) best = v;
            ctx.BlockH ??= new Dictionary<(int, int), int>();
            ctx.BlockH[(bx, by)] = best;
            return best;
        }

        // is there a standable cell along gdir (within reach) with lower maze H than here, i.e. a walk-out route.
        static bool HasLateralProgress(PlanCtx ctx, int ccx, int ccy, int gdir, int curH, int maxScan)
        {
            for (int d = 1; d <= maxScan; d++)
            {
                int x = ccx + gdir * d;
                if (PathPlanner.IsBlockPublic(x, ccy)) break; // wall blocks the walk-out
                if (!CoarseStand(x, ccy)) continue;
                if (ctx.DistField.TryGetValue((x, ccy), out int hx) && hx < curH) return true;
            }
            return false;
        }

        // 用【原始逐格】场判进展,不用块粗化的:粗化后块内是平的,块内移动会被误报成没进展,于是不该挖的地方也挖。
        static bool RawProgress(PlanCtx ctx, SSNode from, SSNode to)
        {
            if (ctx.DistField == null) return false;
            var (fcx, fcy) = StandCell(from.Px, from.Py);
            var (tcx, tcy) = StandCell(to.Px, to.Py);
            if (!ctx.DistField.TryGetValue((fcx, fcy), out int fh)) return false;
            if (!ctx.DistField.TryGetValue((tcx, tcy), out int th)) return false;
            return th < fh;
        }

        static float Heuristic(PlanCtx ctx, SSNode s, float goalCx, float goalFeetY, PhysicsSimulator.Params ph)
        {
            if (ctx.DistField != null)
            {
                var (cx, cy) = StandCell(s.Px, s.Py);
                if (ctx.EscapeCostLimit is int limit)
                {
                    if (!ctx.DistField.TryGetValue((cx, cy), out int escapeH))
                        escapeH = ctx.EscapeStartCost;
                    return Math.Max(0, escapeH - limit) * DigFramesToH;
                }
                int h = HBlockSize <= 1
                    ? (ctx.DistField.TryGetValue((cx, cy), out int d0) ? d0 : int.MaxValue)
                    : BlockMinH(ctx, cx, cy);
                if (h != int.MaxValue)
                    return h * DistStepCost;
            }
            float ccx = s.Px + PhysicsSimulator.PlayerW / 2f;
            float feetY = s.Py + PhysicsSimulator.PlayerH;
            float dx = MathF.Abs(ccx - goalCx);
            float dy = MathF.Abs(feetY - goalFeetY);
            float dyW = (F_Trend && dy > TrendNearDyTiles * 16f) ? TrendClimbDyWeight : (1f / 5f);
            return dx / MathF.Max(ph.MaxRun, 0.1f) + dy * dyW;
        }

        static bool CoarseStand(int cx, int cy)
        {
            if (cx < 0 || cy < 0 || cx >= Main.maxTilesX || cy + 1 >= Main.maxTilesY) return false;
            if (PathPlanner.IsBlockPublic(cx, cy)) return false;
            return PathPlanner.IsFloorPublic(cx, cy + 1);
        }


        public static void Visualize(SSResult res, int goalWx, int goalWy)
        {
            const float CX = PhysicsSimulator.PlayerW / 2f, FY = PhysicsSimulator.PlayerH;
            var trail = new List<(float, float, bool)>();
            foreach (var seg in res.Segments)
                foreach (var (px, py) in seg.Trail)
                    trail.Add((px + CX, py + FY, seg.IsJump));
            if (trail.Count == 0 && res.Steps != null)
                foreach (var step in res.Steps)
                    if (step.Frames != null)
                        foreach (var frame in step.Frames)
                            trail.Add((frame.Px + CX, frame.Py + FY, frame.Jump));
            var explored = new List<(float, float)>();
            foreach (var (px, py) in res.Explored) explored.Add((px + CX, py + FY));
            var placed = new List<(int, int)>();
            foreach (var fr in res.ExecFrames) if (fr.Place) placed.Add((fr.PlaceCx, fr.PlaceCy));
            var mineTiles = new List<(int, int)>();
            if (res.Steps != null)
                foreach (var st in res.Steps) if (st.Dig && st.MineTiles != null) mineTiles.AddRange(st.MineTiles);
            float goalPx = res.GoalWx * 16f + 8f;
            float goalPy = (res.GoalWy + 1) * 16f;
            PathVisSystem.SetSSPath(trail, explored, goalPx, goalPy, placed, mineTiles, ttlFrames: 1200);
        }

        // ── execution ──
        static ref List<PhysicsSimulator.ControlInput> _execFrames => ref BotState._execFrames;
        static ref int _execIdx => ref BotState._execIdx;
        static ref int _execGoalWx => ref BotState._execGoalWx;
        static ref int _execGoalWy => ref BotState._execGoalWy;
        // 真正的终点,执行开始时设一次,绝不被单步目标覆盖。重规划必须瞄这里。瞄单步目标(旧的 _execGoal)会把人送到路径中间某格,
        // 这正是当初错误地禁用重规划、进而开环漂移掉进坑里的原因。
        static ref int _finalGoalWx => ref BotState._finalGoalWx;
        static ref int _finalGoalWy => ref BotState._finalGoalWy;

        // 滚动导航:一次 Plan 只够一个预算的距离,部分段就从新位置朝【最终目标】再规划,一段接一段。
        // 连续几段都不朝目标推进(局部极小。封死的坑之类)就放弃。
        static ref bool _rolling => ref BotState._rolling;
        static ref int _rollFinalWx => ref BotState._rollFinalWx;
        static ref int _rollFinalWy => ref BotState._rollFinalWy;
        static ref float _rollPrevDist => ref BotState._rollPrevDist;          // goal distance at the end of the previous leg (to detect "not advancing")
        static ref int _rollStuckLegs => ref BotState._rollStuckLegs;
        const int RollMaxStuckLegs = 3;      // consecutive legs without progress → genuinely stuck → give up
        const float RollProgressPx = 16f;    // a leg must close at least this much distance to count as progress

        // lookahead:当前段在走的时候,线程池里按本段的预测落点规划下一段,到点时不用付同步 Plan 的主线程卡顿。
        // 到达时缓存计划的起点和真实落点吻合就零停顿派发,否则现算。
        static System.Threading.Tasks.Task _rollBgTask { get => BotState._rollBgTask; set => BotState._rollBgTask = value; }
        static SSResult _rollBgResult { get => BotState._rollBgResult; set => BotState._rollBgResult = value; }
        static ref int _rollBgFromCx => ref BotState._rollBgFromCx;
        static ref int _rollBgFromCy => ref BotState._rollBgFromCy;   // predicted landing the bg leg planned from (for arrival validation)
        const int RollLandMatchTol = 2;

        const float ReplanDriftPx = 24f;
        const int ReplanCooldown = 10;
        static ref int _replanCooldownLeft => ref BotState._replanCooldownLeft;
        // 空中自救:执行偏离弧线【且】人在下落(脱轨俯冲。放置失败/踩空),不等落地。
        // 像人踩空时往脚下拍一块平台一样,放一块止住下落,再从那儿重规划。
        const float RescueFallVy = 1.0f;   // vy above which we count as genuinely descending (not apex jitter)
        const float PlungeBelowPx = 24f;   // real player this far BELOW the planned frame (+still falling) = off-arc plunge
        const int RescueCooldown = 20;     // frames between rescue attempts so we don't spam-place every tick
        static ref int _rescueCooldownLeft => ref BotState._rescueCooldownLeft;
        // 卡住 = 速度偏差:计划说该在动(|pf.Vx| 够大)而真身几乎不动(|vx| 很小)且没推进。"想动没动成"(撞墙/卡坡)。
        // 这是偏差的速度轴,按位置距离判的检查看不见它,因为人几乎没位移。
        const float VelDevExpect = 1.5f;   // plan expected at least this |Vx|
        const float VelDevReal = 0.4f;     // but real |Vx| is below this = blocked
        const int StuckFrames = 18;        // consecutive blocked frames before declaring stuck
        static ref int _stuckFrames => ref BotState._stuckFrames;

        // 本体感觉:不去和(可能过期的)计划帧比位置,而是从上一帧真实状态+上一帧输入预测【一帧裸玩家】该到哪,再和真实结果比。
        // 这个失配与计划对错无关,直接量的是"我的身体没有按物理响应我的指令",一个信号覆盖穿透/卡住/击退/入水。
        struct RealState { public float Px, Py, Vx, Vy; public bool Grounded, Valid; }
        static ref RealState _lastReal => ref BotState._lastReal;
        const float ProprioMismatchPx = 6f;   // per-frame predicted-vs-actual gap that flags a control anomaly
        const float TeleportPx = 160f;         // one-frame jump beyond any possible physics = teleport/yank → abort nav
        static ref int _replanCount => ref BotState._replanCount;
        static ref bool _recedingEdge => ref BotState._recedingEdge;
        static ref bool _silentPath => ref BotState._silentPath;   // suppress the full [ss-path] dump during replan (storms flood the log); the [ss-replan] summary line carries the delta instead
        const int MaxReplans = 40;
        static ref int _placeStall => ref BotState._placeStall;
        // 绕路允许 H 升这么多才算"没前进"。实测 35 次 PUSH 分两坨:+3~15 是绕路(11 次),
        // +60 是 (2667,208) 同一格反复弹(18 次),中间是空的。取 20 把两者分开。
        const int PushSlack = 20;
        static ref int _stallIdx => ref BotState._stallIdx;
        static ref int _stallFrames => ref BotState._stallFrames;
        const int StallReport = 20;   // 1/3 秒推不动一帧 = 有问题,比 sentinel 的 30 tick 早发现
        const int PlaceStallMax = 60;

        public static bool IsActive => _execFrames != null || _walkActive;
        internal static bool Computing => !IsActive && !StepsActive && !_greedyActive
            && (_asyncPending && _asyncRes == null || _replanPending && _rollBgTask is { IsCompleted: false });
        public static bool ReservesItemUse => _airPlace.HasValue || _execFrames?.Exists(frame => frame.Place) == true;

        internal static (int x, int y)? FirstWebInPath(Player player, Item pick)
        {
            var origin = player.position;
            var drift = _execIdx > 0 && _execFrames != null && _execIdx <= _execFrames.Count
                ? origin - new Vector2(_execFrames[_execIdx - 1].Px, _execFrames[_execIdx - 1].Py) : Vector2.Zero;
            int count = Math.Min(pick.useTime, (_execFrames?.Count ?? 0) - _execIdx);
            (int, int, int, int) last = default;
            for (int i = 0; i <= Math.Max(0, count); i++)
            {
                var pos = origin;
                if (i > 0)
                {
                    var f = _execFrames[_execIdx + i - 1];
                    pos = new Vector2(f.Px, f.Py) + drift;
                }
                int left = (int)pos.X / 16, right = ((int)pos.X + player.width - 1) / 16;
                int top = (int)pos.Y / 16, bottom = ((int)pos.Y + player.height - 1) / 16;
                if (last == (left, right, top, bottom)) continue;
                last = (left, right, top, bottom);
                for (int x = left; x <= right; x++)
                    for (int y = top; y <= bottom; y++)
                    {
                        if (!WorldGen.InWorld(x, y, 1)) continue;
                        var tile = Main.tile[x, y];
                        if (!tile.HasTile || tile.TileType != Terraria.ID.TileID.Cobweb || !Reach.CanMine(player, x, y, pick)
                            || AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, x, y)) continue;
                        if (DiagLog.Trace) DiagLog.Trc($"[web-contact] tile=({x},{y}) ahead={i}");
                        return (x, y);
                    }
            }
            return null;
        }

        internal static (int Direction, float TargetX, float ArrivalPixels)? PeekWalkIntent()
            => _walkActive ? (_walkDir, _walkTargetCx * 16f + 8f, WalkArrivePx) : null;

        internal static int[] PeekMovementControls(int maxFrames, bool traceUnavailable = true)
        {
            if (_walkActive || _execFrames == null || _airPlace.HasValue || _placeStall > 0 || _jpWaitFrames > 0)
            {
                if (traceUnavailable) DiagLog.Write($"[ss-controls-unavailable] walk={_walkActive} frames={_execFrames?.Count ?? -1} index={_execIdx} air_place={_airPlace.HasValue} place_stall={_placeStall} jump_wait={_jpWaitFrames} steps={StepsActive} phase={_stepPhase}");
                return Array.Empty<int>();
            }
            var controls = new List<int>();
            for (int i = _execIdx; i < _execFrames.Count && controls.Count < maxFrames; i++)
            {
                var frame = _execFrames[i];
                if (frame.Place) break;
                controls.Add((int)((frame.Left ? VanillaKeys.Left : VanillaKeys.None)
                    | (frame.Right ? VanillaKeys.Right : VanillaKeys.None)
                    | (frame.Jump ? VanillaKeys.Jump : VanillaKeys.None)
                    | (frame.Down ? VanillaKeys.Down : VanillaKeys.None)));
            }
            return controls.ToArray();
        }

        internal static bool RemainingMotionSafe(Player player, NavigationHazards.Trap[] traps)
        {
            if (!LandingGuard.Safe(player,traps)) return false;
            if (_walkActive)
                return NavigationHazards.EdgeSafe(traps, player.position,
                    new Vector2(_walkTargetCx * 16 + 8 - player.width / 2f, player.position.Y), null, null);
            if (_execFrames == null && StepsActive)
            {
                int next = _ssStepIdx + (_ssDispatched ? 1 : 0);
                if (next < _ssSteps.Count && !NavigationHazards.StepSafe(traps, player.position, _ssSteps[next])) return false;
            }
            if (_execFrames == null || _execIdx >= _execFrames.Count)
                return NavigationHazards.CoastSafe(traps, player.position, player.velocity.X, player.width, player.height);
            Vector2 predicted = _execIdx == 0 ? player.position : new Vector2(_execFrames[_execIdx - 1].Px, _execFrames[_execIdx - 1].Py);
            Vector2 previous = player.position, drift = player.position - predicted;
            for (int i = _execIdx; i < _execFrames.Count && i < _execIdx + 12; i++)
            {
                var frame = _execFrames[i];
                Vector2 next = frame.Place && frame.Px == 0 && frame.Py == 0 ? previous : new Vector2(frame.Px, frame.Py) + drift;
                if (!NavigationHazards.BodySafe(traps, previous, next, player.width, player.height)) return false;
                previous = next;
            }
            return _execIdx + 12 < _execFrames.Count || NavigationHazards.CoastSafe(traps, previous,
                _execFrames[^1].Vx, player.width, player.height);
        }

        // 闭环走路:不开环重放计划帧(起点偏了会平移整条边),而是朝目标 X 按键、到位即止,自我纠正。
        // 到位【不】刹车:vx 要带进下一条边(跳跃需要助跑速度,别归零)。
        static ref bool _walkActive => ref BotState._walkActive;
        static ref int _walkTargetCx => ref BotState._walkTargetCx;
        static ref int _walkDir => ref BotState._walkDir;

        static ref int _jpWaitFrames => ref BotState._jpWaitFrames;
        const int JpWaitCap = 60;
        // 空中发出去还没见到砖的那一格。发一帧就当放好了是没人管的失败
        static ref (int cx, int cy)? _airPlace => ref BotState._airPlace;
        static ref int _airPlaceTries => ref BotState._airPlaceTries;
        public static void StopExec() { _execFrames = null; _execIdx = 0; _walkActive = false; _jpWaitFrames = 0; _airPlace = null; }

        // full stop of the step/rolling executor (J pause, or any external cancel): kill the current leg's frames,
        // the step list, and the rolling loop so it doesn't auto-plan another leg.
        public static void StopNav() { _rolling = false; _rollBgResult = null; _replanPending = false; _replanSeq++; _asyncSeq++; _asyncPending = false; _asyncRes = null; StopGreedy(); StopSteps(); StopExec(); DiagLog.EndRun(); }

        // 执行状态机(和 NavCoordinator.Done/IsActive/FailCode 对齐),这样 HTTP /nav 能用同一套方式驱动新规划器。
        static ref bool _execDone => ref BotState._execDone;
        static ref string _execFailCode => ref BotState._execFailCode;     // null while running/ok; set on any failure exit
        public static bool ExecDone => _execDone;
        public static string ExecFailCode => _execFailCode;
        static ref SSResult _lastExecResult => ref BotState._lastExecResult;
        public static SSResult LastExecResult => _lastExecResult;   // the plan the current/last leg dispatched (for lookahead landing prediction)
        // running iff a route is dispatched and not yet ended (steps drive edges; _execFrames is one edge's replay).
        public static bool ExecRunning => StepsActive || IsActive || _greedyActive || _replanPending || _asyncPending;
        internal static bool ReplayAtHandoff => _execFrames != null && _execIdx == _execFrames.Count
            && !_airPlace.HasValue && _ssSteps?.Count == 1 && _ssDispatched;
        internal static bool AtReplayFrame(int frame) => _execFrames != null && _execIdx == frame
            && !_airPlace.HasValue && _ssSteps?.Count == 1 && _ssDispatched;

        // 逐边执行:帧步重放自己模拟出的帧(规划即执行),pillar 步交给 SkillExecutor 的宏。
        // 每一步都要等上一个执行器空闲、人落地站稳(干净静止态)才开始。
        static ref List<ExecStep> _ssSteps => ref BotState._ssSteps;
        static ref int _ssStepIdx => ref BotState._ssStepIdx;
        static ref bool _ssDispatched => ref BotState._ssDispatched;
        enum StepPhase { Executing, Aligning, Mining, ClearingHeadroom, HeadroomReady }
        static ref StepPhase _stepPhase => ref BotState._stepPhase;
        static ref uint _stepStartTick => ref BotState._stepStartTick;        // watchdog soft clock: start of the current NO-MOTION window (slides while moving)
        static ref uint _stepDispatchTick => ref BotState._stepDispatchTick;     // watchdog hard clock: when the step was dispatched (never slides)
        static ref long _stepTimeoutTicks => ref BotState._stepTimeoutTicks;     // soft deadline (est × 1.75 + 60, capped 1min), frozen position
        static ref long _stepHardTicks => ref BotState._stepHardTicks;        // hard deadline (est × 4 + 300, capped 2min), even while moving
        static ref float _stepEstFrames => ref BotState._stepEstFrames;       // the step's own time estimate (for the announcement)
        static ref float _stepLastPx => ref BotState._stepLastPx;
        static ref float _stepLastPy => ref BotState._stepLastPy;   // last observed position (motion slides the soft window)
        static ref ExecStep _ssPrevStep => ref BotState._ssPrevStep;       // the edge being executed, for plan-vs-exec frame-count diagnosis
        static ref int _lastExecFrameCount => ref BotState._lastExecFrameCount;    // how many frames ApplyControls replayed for the current edge
        public static bool StepsActive => _ssSteps != null && _ssStepIdx < _ssSteps.Count;
        internal static ExecStep DownwardExcavation => StepsActive && _ssSteps[_ssStepIdx] is { Dig: true, DigDir: MineDir.Down } step ? step : null;

        internal static (bool Known, int MovementFrames, int MiningTiles, int MiningFrames) RemainingRouteWork
        {
            get
            {
                var replay = _execFrames;
                int replayFrames = replay == null ? 0 : Math.Max(0, replay.Count - _execIdx);
                if (!StepsActive) return (replayFrames > 0, replayFrames, 0, 0);

                var player = Main.LocalPlayer;
                if (player == null || !player.active) return default;
                int x = (int)(player.Center.X / 16f);
                int y = (int)((player.position.Y + player.height - 1f) / 16f);
                int movement = 0, mining = 0;
                HashSet<(int wx, int wy)> miningTiles = null;
                for (int i = _ssStepIdx; i < _ssSteps.Count; i++)
                {
                    var step = _ssSteps[i];
                    bool current = i == _ssStepIdx && _ssDispatched;
                    if (current && replay != null)
                        movement += replayFrames;
                    else if (current && _walkActive)
                        movement += (int)Math.Ceiling(Math.Abs(step.TargetCx * 16f + 8f - player.Center.X) / 2f);
                    else if (step.Frames is { } frames)
                        movement += frames.Count;
                    else if (step.Bridge)
                        movement += (int)Math.Ceiling(BridgeFrames(Math.Abs(step.TargetCx - x)));
                    else if (step.Pillar)
                        movement += (int)(Math.Max(0, y - step.TargetCy) * PillarFramesPerCell);

                    var plannedMining = step.MineTiles ?? step.PlannedHeadroom;
                    if (plannedMining != null)
                        foreach (var tile in plannedMining)
                        {
                            if (!DigSolid(tile.wx, tile.wy)
                                || !(miningTiles ??= new()).Add(tile)) continue;
                            int framesToMine = DigTable.CostFrames(tile.wx, tile.wy);
                            if (framesToMine < DigTable.Unmineable) mining += framesToMine;
                        }

                    if (!step.Dig || step.DigDir != MineDir.Up)
                        (x, y) = (step.TargetCx, step.TargetCy);
                }
                return (true, movement, miningTiles?.Count ?? 0, mining);
            }
        }

        public static void StopSteps()
        {
            if (_stepPhase == StepPhase.Aligning) SettleAt.Stop();
            if (NavigationGrapple.PlannedActive) NavigationGrapple.Stop();
            _ssSteps = null; _ssStepIdx = 0; _ssDispatched = false; _stepPhase = StepPhase.Executing;
        }

        public static ref bool PreserveTerrain => ref BotState.PreserveTerrain;

        static void StartSteps(List<ExecStep> steps)
        {
            if (!AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.All, delegated: true))
            { _execFailCode = "agent_navigation_forbidden"; StopNav(); return; }
            if (steps.Exists(step => AgentTools.Control.CheckAt(ControlBehavior.Navigation, step.TargetCx, step.TargetCy) != null
                || step.MineTiles?.Exists(tile => AgentTools.Control.CheckAt(ControlBehavior.Mining, tile.wx, tile.wy) != null) == true
                || step.Frames?.Exists(frame => frame.Place
                    && AgentTools.Control.ForbiddenAt(ControlBehavior.Placement, frame.PlaceCx, frame.PlaceCy)) == true))
            { RecedingNav.LastStop = "agent_region_forbidden"; RecedingNav.Stop(); return; }
            if (PreserveTerrain && steps.Exists(step => step.Dig || step.Pillar || step.Bridge
                || step.MineTiles?.Count > 0 || step.Frames?.Exists(frame => frame.Place) == true))
            {
                RecedingNav.LastStop = "terrain_change_forbidden";
                RecedingNav.Stop();
                return;
            }
            StopExec();
            _ssSteps = steps; _ssStepIdx = 0; _ssDispatched = false; _stepPhase = StepPhase.Executing;
            DiagLog.Write($"[ss-steps] start n={steps.Count}");
        }

        static void TickSteps()
        {
            if (!StepsActive) return;
            var p = Main.LocalPlayer;
            if (p == null || !p.active) { StopSteps(); return; }
            if (_ssDispatched && _ssPrevStep?.Frames is { Count: > 0 } grappleFrames && grappleFrames[0].Grapple is { } grappleStep)
            {
                if (NavigationGrapple.Tick(p, RecedingNav.HazardSnapshot, planned: true)) return;
                var landed = StandCell(p.position.X, p.position.Y);
                bool arrived = grappleStep.HoldAnchor
                    ? NavigationGrapple.Holding && Vector2.DistanceSquared(p.position, new Vector2(grappleFrames[^1].Px, grappleFrames[^1].Py)) <= 16 * 16
                    : NavigationGrapple.PlannedReleased && landed == (_ssPrevStep.TargetCx, _ssPrevStep.TargetCy);
                if (!arrived)
                {
                    var from = StandCell(_grappleStart.X, _grappleStart.Y);
                    PenalizeEdges(new[] { (from.cx, from.cy, _ssPrevStep.TargetCx, _ssPrevStep.TargetCy) }, ResimMissPenalty);
                    DiagLog.Write($"[ss-grapple] invalidated from={from} planned=({_ssPrevStep.TargetCx},{_ssPrevStep.TargetCy}) actual={landed} released={NavigationGrapple.PlannedReleased}");
                    _execFailCode = "grapple_landing_mismatch";
                    StopSteps(); DiagLog.EndRun();
                    return;
                }
            }
            bool busy = IsActive || SkillExecutor.IsActive || MineCoordinator.IsActive || BridgeBuilder.IsRunning || SettleAt.IsRunning;
            bool waterFooting = p.controlDown && HasFloatingFooting(p);

            // 看门狗:每个动作都有死线。所有计划层的免疫机制(miss/revisit/shock/循环检测)都活在重规划周期里,而重规划要等 ExecRunning 清零
            //。一个永不终止的执行器(77s 的 PillarWait)就能饿死整套免疫系统。软钟(动就续)防误杀,硬钟(绝对)防步内自嗨死循环。
            if (_ssDispatched)
            {
                float moved = System.MathF.Abs(p.position.X - _stepLastPx) + System.MathF.Abs(p.position.Y - _stepLastPy);
                if (moved > 2f) _stepStartTick = Main.GameUpdateCount;
                _stepLastPx = p.position.X; _stepLastPy = p.position.Y;
            }
            bool softOut = _ssDispatched && Main.GameUpdateCount - _stepStartTick > _stepTimeoutTicks;
            bool hardOut = _ssDispatched && Main.GameUpdateCount - _stepDispatchTick > _stepHardTicks;
            if (softOut || hardOut)
            {
                var tst = _ssPrevStep;
                string tkind = tst != null ? EdgeKind(tst) : "?";
                string clock = hardOut ? "hard" : "soft";
                long ran = Main.GameUpdateCount - _stepDispatchTick;
                DiagLog.Write($"[timeout] {clock} step {tkind} →({(tst?.TargetCx ?? -1)},{(tst?.TargetCy ?? -1)}) est={_stepEstFrames:0}f soft={_stepTimeoutTicks}f hard={_stepHardTicks}f ran={ran}f — abort, back to closed loop");
                Chatter.Say($"[TerraBlind] TIMEOUT({clock}) {tkind}→({tst?.TargetCx},{tst?.TargetCy}) est {_stepEstFrames:0}f ran {ran}f — replanning");
                SkillExecutor.Stop(); MineCoordinator.Stop(); StopExec(); StopSteps();
                DiagLog.EndRun();
                return;
            }

            if (_ssDispatched)
            {
                if (busy) return;
                if (_ssPrevStep?.Bridge == true && BridgeBuilder.Outcome != "done")
                {
                    _execFailCode = BridgeBuilder.Outcome == "stuck" ? "local_edge_stuck" : "local_edge_drift";
                    DiagLog.Write($"[ss-steps] bridge failed outcome={BridgeBuilder.Outcome} reason={BridgeBuilder.Reason} position={p.position}; reselect route");
                    StopSteps(); DiagLog.EndRun(); return;
                }
                if (_stepPhase == StepPhase.Aligning)
                {
                    if (SettleAt.Outcome != "done")
                    {
                        _execFailCode = "mining_alignment_" + SettleAt.Outcome;
                        DiagLog.Write($"[ss-steps] alignment failed outcome={SettleAt.Outcome} position={p.position}; reselect route");
                        StopSteps(); DiagLog.EndRun(); return;
                    }
                    _stepPhase = StepPhase.Executing; _ssDispatched = false;
                }
                if (_stepPhase is StepPhase.Mining or StepPhase.ClearingHeadroom && MineCoordinator.Outcome != "done")
                {
                    string outcome = MineCoordinator.Outcome;
                    if (outcome == "lava_risk")
                    {
                        var from = StandCell(p.position.X, p.position.Y);
                        PenalizeEdges(new[] { (from.cx, from.cy, _ssPrevStep.TargetCx, _ssPrevStep.TargetCy) }, ResimMissPenalty);
                    }
                    _execFailCode = outcome == "lava_risk" ? outcome : "mining_" + outcome;
                    DiagLog.Write($"[ss-steps] mining failed outcome={outcome} reason={MineCoordinator.Reason} position={p.position} velocity={p.velocity}; reselect route");
                    StopSteps(); DiagLog.EndRun();
                    return;
                }
                if (_stepPhase == StepPhase.ClearingHeadroom)
                {
                    _stepPhase = StepPhase.HeadroomReady; _ssDispatched = false;
                }
            }
            if (_ssDispatched)
            {
                bool finishedFloatingDig = _stepPhase == StepPhase.Mining && MineCoordinator.Outcome == "done"
                    && p.wet && p.ShouldFloatInWater;
                if (p.velocity.Y != 0f && !waterFooting && !NavigationGrapple.Holding && _lastExecResult?.ControlledDive != true
                    && !finishedFloatingDig)
                {
                    if (RecedingNav.Active && _stepPhase == StepPhase.Executing
                        && _ssPrevStep?.Frames is { Count: > 0 } && !p.wet && p.gravDir == 1f && !p.dead)
                        WatchUnplannedFall(_ssPrevStep.TargetCy + 1);
                    return;
                }
                if (_fallFrames >= UnplannedFallFrames)
                    DiagLog.Write($"[ss-rescue] landing wait ended feet={p.Bottom / 16f} vy={p.velocity.Y} grounded={VanillaContactRegion.Supported(p.position, p.width, p.height)}");
                _fallFrames = 0;
                if (_lastExecResult?.ControlledDive == true)
                    DiagLog.Write($"[recede-dive-finish] planned=({_ssPrevStep.TargetCx},{_ssPrevStep.TargetCy}) actual={StandCell(p.position.X, p.position.Y)}"
                        + $" depth_px={p.position.Y - _lastExecResult.StartPy:0.##}");
                // 诊断:计划帧数 vs 执行实际重放了多少帧。差 ~1 说明落地/推进的时机差一帧(= 那 ~3px = vx*1帧 的接缝漂移)。
                if (_ssPrevStep != null && _ssPrevStep.Frames != null && _ssPrevStep.Frames.Count > 0)
                {
                    var lf = _ssPrevStep.Frames[_ssPrevStep.Frames.Count - 1];
                    DiagLog.Trc($"[ss-framecmp] kind={EdgeKind(_ssPrevStep)} planFrames={_ssPrevStep.Frames.Count} execFrames={_lastExecFrameCount} planLand=({lf.Px:0.##},{lf.Py:0.##}) execLand=({p.position.X:0.##},{p.position.Y:0.##}) d(px={(p.position.X - lf.Px):0.##} py={(p.position.Y - lf.Py):0.##}) planVx={lf.Vx:0.###} execVx={p.velocity.X:0.###} dVx={(p.velocity.X - lf.Vx):0.###}");
                }
                _ssStepIdx++;
                _ssDispatched = false; _stepPhase = StepPhase.Executing;
                if (!StepsActive)
                {
                    DiagLog.Write("[ss-steps] done");
                    StopSteps();
                    if (_rolling && RollNextLeg(p)) return;   // partial leg finished → plan & dispatch the next one
                    _execDone = true; DiagLog.EndRun(); return;
                }
            }
            if (busy || p.velocity.Y != 0f && !waterFooting && !NavigationGrapple.Holding
                && _lastExecResult?.StartupSegment != true && _lastExecResult?.ControlledDive != true) return;

            var st = _ssSteps[_ssStepIdx];
            if (_ssStepIdx > 0 && _lastExecResult?.EscapeRouteCost != null && !NavigationGrapple.Holding
                && _stepPhase == StepPhase.Executing && st.Frames is { Count: > 0 }
                && VanillaContactRegion.Supported(p.position, p.width, p.height))
            {
                var previous = _ssSteps[_ssStepIdx - 1];
                var landed = StandCell(p.position.X, p.position.Y);
                if (landed.cy != previous.TargetCy && !Arrived(previous.TargetCx, previous.TargetCy, landed.cx, landed.cy))
                {
                    DiagLog.Write($"[ss-landing-changed] after={EdgeKind(previous)} planned=({previous.TargetCx},{previous.TargetCy}) actual={landed} skipped={_ssSteps.Count - _ssStepIdx}");
                    _execFailCode = "local_edge_drift";
                    StopSteps(); DiagLog.EndRun(); return;
                }
            }
            if (_ssStepIdx > 0 && _ssStepIdx == _ssSteps.Count - 1 && _ssPrevStep?.Dig == true
                && MineCoordinator.Outcome == "done" && st.Pillar && st.MineTiles?.Count is not > 0
                && RecedingNav.UpgradeAfterMining(p, st, EstStepFrames(st, p)))
            {
                StopSteps();
                return;
            }
            int ccx = (int)(p.Center.X / 16f);
            DiagLog.Write($"[ss-steps] #{_ssStepIdx}/{_ssSteps.Count} {EdgeKind(st)} ->({st.TargetCx},{st.TargetCy})");
            _ssDispatched = true;
            _stepEstFrames = EstStepFrames(st, p);
            _stepTimeoutTicks = (long)System.Math.Min(_stepEstFrames * 1.75f + 60f, 3600f);
            _stepHardTicks = (long)System.Math.Min(_stepEstFrames * 4f + 300f, 7200f);
            _stepStartTick = Main.GameUpdateCount;
            _stepDispatchTick = Main.GameUpdateCount;
            _stepLastPx = p.position.X; _stepLastPy = p.position.Y;
            _ssPrevStep = st; _lastExecFrameCount = 0;
            _fallFrames = 0;
            _execGoalWx = st.TargetCx; _execGoalWy = st.TargetCy;

            // 列必须传下去:边的落点写死在 TargetCx,执行器不传就每跳按脚下现找,两边能差一列。
            if (st.Frames is { Count: > 0 } plannedFrames && plannedFrames[0].Grapple is { } grapple)
            {
                _grappleStart = p.position;
                if (!NavigationGrapple.StartPlanned(p, grapple, new Vector2(plannedFrames[^1].Px, plannedFrames[^1].Py)))
                { _execFailCode = "grapple_start_invalid"; StopSteps(); DiagLog.EndRun(); return; }
            }
            else if (st.Bridge)
            {
                int direction = st.TargetCx >= ccx ? 1 : -1;
                int first = ccx + direction;
                int row = st.TargetCy + 1;
                while (!PreciseMode && (st.TargetCx - first) * direction > 0 && Predicates.IsGround(first, row))
                    first += direction;
                int span = Math.Abs(st.TargetCx - first) + 1;
                int slot = NavCoordinator.FindPlatformSlot(p);
                string it = slot >= 0 ? p.inventory[slot].type.ToString() : "94";
                if (!BridgeBuilder.Start(it, direction > 0 ? "right" : "left", span, first, row, out string bw, exactSegment: !PreciseMode, acceptFooting: true))
                    DiagLog.Write($"[ss-bridge] 起不来 span={span} → {bw}");
                else
                    DiagLog.Write($"[ss-bridge] 铺{span}格 {ccx}→{st.TargetCx} 脚下行{ActExecutor.OriginCy(p) + 1}");
            }
            else if (st.Pillar)
            {
                // 带 MineTiles 的 pillar 边(DigUp):头顶还堵着就先挖,挖完这一步重新派发才砌。
                bool blocked = _stepPhase != StepPhase.HeadroomReady && st.MineTiles != null && st.MineTiles.Exists(t => Predicates.IsWall(t.wx, t.wy));
                if (blocked)
                {
                    int sfeet = (int)((p.position.Y + p.height) / 16f) - 1;
                    DiagLog.Write($"[ss-pillar-dig] 头顶还堵着 {st.MineTiles.Count} 格,先挖再砌柱到 {st.TargetCy}");
                    _stepPhase = StepPhase.ClearingHeadroom;
                    MineCoordinator.Start(new MineRequest { Dir = MineDir.Up, StartWx = ccx, StartWy = sfeet,
                        TargetWx = st.TargetCx, TargetWy = st.TargetCy, MineTiles = st.MineTiles });
                }
                else
                {
                    _stepPhase = StepPhase.Executing;
                    SkillExecutor.StartPillarJump(st.TargetCx >= ccx, st.TargetCy + 1, true, st.TargetCx);
                }
            }
            else if (st.Dig)
            {
                // 【先站过去,再挖】。这条边算价时就假定人站在 DigStandCx 上,站不过去这条边不成立。
                // SettleAt 跑完这一步会重新派发,那时人已经在位,走下面的开挖分支
                if (st.DigFootprint is { } footprint
                    ? Predicates.BodyCols(p.position.X, p.width) != footprint : st.DigStandCx >= 0 && st.DigStandCx != ccx)
                {
                    if (SettleAt.IsRunning) return;
                    if (st.DigFootprint is { } span
                        ? SettleAt.StartSpan(span.Left, span.Right, out string sw)
                        : SettleAt.Start(st.DigStandCx, out sw))
                    { _stepPhase = StepPhase.Aligning; DiagLog.Write($"[ss-dig] 先挪到列{st.DigStandCx}(现在{ccx})再挖"); return; }
                    _execFailCode = "mining_alignment_unavailable";
                    DiagLog.Write($"[ss-dig] 挪不到列{st.DigStandCx}:{sw}; reselect route");
                    StopSteps(); return;
                }
                int sfeet = (int)((p.position.Y + p.height) / 16f) - 1;
                _stepPhase = StepPhase.Mining;
                if (st.MineTiles is { Count: > 0 } && _lastExecResult?.EscapeRouteCost != null)
                    DiagLog.Write($"[escape-dig] feet={p.Bottom / 16} target=({st.TargetCx},{st.TargetCy}) tiles={string.Join(",", st.MineTiles)}");
                MineCoordinator.Start(new MineRequest { Dir = st.DigDir, StartWx = ccx, StartWy = sfeet, TargetWx = st.TargetCx, TargetWy = st.TargetCy,
                    MineTiles = st.MineTiles, OnlyPlannedTiles = st.DigDir != MineDir.Up && st.MineTiles?.Count > 0 });
            }
            // 同列的边也排除:WalkTick 只比 x,目标列就是脚下这列时 dx=0,第一帧自称到达,那几行垂直位移一步没做。
            // 同列纵向边 271 条错 114 条(42%),是其他边的 2.3 倍。排除 Down 同理。闭环不会按下键。
            else if (_lastExecResult?.NativeVerified != true && _lastExecResult?.RequireFrameReplay != true
                     && st.Frames != null && st.Frames.Count > 0 && st.TargetCx != StandCell(p.position.X, p.position.Y).cx
                     && !st.Frames.Exists(fr => fr.Place || fr.Jump || fr.Down
                         || MathF.Abs(fr.Vy) > 0.01f || MathF.Abs(fr.Py - p.position.Y) > 1f))
            {
                _walkActive = true; _walkTargetCx = st.TargetCx; _walkDir = st.TargetCx >= ccx ? 1 : -1;
            }
            else if (st.Frames != null && st.Frames.Count > 0)
            {
                // 诊断:玩家真实起点和这条边规划时的起点对不对得上?有缝 = 从错误原点开环重放 → 累积 → 块边缘俯冲。
                // 相位坑:Frames[0] 是执行完第 0 帧【之后】的状态,而真人还【没】执行第 0 帧,直接比会看到 dPy=4.61 的幻影差。
                var f0 = st.Frames[0];
                var ph0 = PhysicsSimulator.Params.FromPlayer(p);
                var rstart = new PhysicsSimulator.State { Px = p.position.X, Py = p.position.Y, Vx = p.velocity.X, Vy = p.velocity.Y, Grounded = p.velocity.Y == 0f, JumpFramesLeft = f0.Jump ? Player.jumpHeight : 0 };
                var rAfter = PhysicsSimulator.Step(rstart, f0, ph0);
                DiagLog.Write($"[ss-startgap] step#{_ssStepIdx} kind={EdgeKind(st)} planStart=({f0.Px:0.##},{f0.Py:0.##}) realStart=({rAfter.Px:0.##},{rAfter.Py:0.##}) dPx={(rAfter.Px - f0.Px):0.##} dPy={(rAfter.Py - f0.Py):0.##}");
                _execFrames = st.Frames; _execIdx = 0;
            }
            else
                DiagLog.Write("[ss-steps] step has no frames — skip");
            // 【每次派发都说清进了哪条分支】。贪心选中 bridge/place 边之后人一格没动、
            // 日志里一个字都没有。派发在哪儿走丢的靠读代码推了两次都推错。
            // 现场:(1059,1054)→(1063,1054) bridge 连发两次 moved=0px;
            // (1075,1023)→(1076,1023) place 之后 100 帧掉进地狱,[place] 一条没有。
            DiagLog.Write($"[ss-dispatch] kind={EdgeKind(st)} bridge={st.Bridge} pillar={st.Pillar} dig={st.Dig} "
                + $"frames={(st.Frames?.Count ?? -1)} standCx={st.DigStandCx} target=({st.TargetCx},{st.TargetCy}) "
                + $"walkActive={_walkActive} execFrames={(_execFrames?.Count ?? -1)}");
        }

        // 贪心单步驱动:场给全局趋势,每步只前向模拟几个候选动作,按落点格的场代价打分,执行最好的那一个。
        // 没有搜索树 → 不会爆炸。都不改善时(竖井:跳放被挡)退回一个 pillar 周期。"低收益就爬"是涌现的,不是写死的。
        static ref bool _greedyActive => ref BotState._greedyActive;
        static ref Vector2 _grappleStart => ref BotState._grappleStart;
        static ref PlanCtx _greedyCtx => ref BotState._greedyCtx;   // greedy runs across frames on the game thread: ctx built in ExecBlocks, read each TickBlocks
        static ref int _greedyGoalWx => ref BotState._greedyGoalWx;
        static ref int _greedyGoalWy => ref BotState._greedyGoalWy;
        static List<(float, float, bool)> _greedyTrail => BotState._greedyTrail;
        static ref bool _prevReplayJump => ref BotState._prevReplayJump;
        static readonly HashSet<(int, int)> _greedyVisited = new();

        public static bool GreedyActive => _greedyActive;

        public static void StopGreedy()
        {
            _greedyActive = false;
            StopExec();
            if (SkillExecutor.IsActive) SkillExecutor.Stop();
        }

        public static void ExecBlocks(int goalWx, int goalWy)
        {
            StopGreedy();
            var p = Main.LocalPlayer;
            if (p == null || !p.active) return;
            goalWy = SnapGoalToStandable(goalWx, goalWy);
            var (spx, spy) = StandCell(p.position.X, p.position.Y);
            _greedyCtx = new PlanCtx();
            _greedyCtx.DistField = MazeWand.BuildField(goalWx, goalWy, spx, spy);
            _greedyCtx.BlockH = null;
            if (!_greedyCtx.DistField.ContainsKey((spx, spy))) { DiagLog.Write($"[ss-greedy] start ({spx},{spy}) not in field"); return; }
            _greedyActive = true; _greedyGoalWx = goalWx; _greedyGoalWy = goalWy;
            _greedyTrail.Clear(); _greedyVisited.Clear();
            DiagLog.Write($"[ss-greedy] start=({spx},{spy}) goal=({goalWx},{goalWy}) field={_greedyCtx.DistField.Count}");
        }

        const float GreedyGoalDistPx = 12f;

        // HTTP sets this; consumed on the player thread (RunPendingTest) to avoid cross-thread tile/player reads.
        static volatile string _pendingTestName;
        static volatile int _pendingTestDir;
        public static void RequestTestAction(string name, int dir) { _pendingTestDir = dir; _pendingTestName = name; }
        static void RunPendingTest()
        {
            var n = _pendingTestName;
            if (n == null) return;
            _pendingTestName = null;
            TestAction(n, _pendingTestDir);
        }

        // Isolated single-action test: from the player's current state, run ONE action generator (no greedy, no
        // field). Replays the produced frames + visualizes. For debugging a single move type via HTTP /test_action.
        public static void TestAction(string name, int dir)
        {
            StopGreedy();
            var p = Main.LocalPlayer;
            if (p == null || !p.active) { DiagLog.Write("[ss-test] no player"); return; }
            var ph = PhysicsSimulator.Params.FromPlayer(p);
            int platformTile = -1;
            int platformSlot = NavCoordinator.FindPlatformSlot(p);
            if (platformSlot >= 0) platformTile = p.inventory[platformSlot].createTile;
            var cur = new SSNode { Px = p.position.X, Py = p.position.Y, Vx = p.velocity.X, Vy = 0f, Grounded = true };
            var (scx, scy) = StandCell(cur.Px, cur.Py);

            (SSNode node, List<PhysicsSimulator.ControlInput> frames)? r = name switch
            {
                "bridge" => BridgePlace(cur, dir, ph, platformTile),
                "jumpplace" => JumpPlace(new PlanCtx(), cur, dir, BuildHoldOptions()[^1], ph, platformTile),
                "jump" => SimulateSegment(cur, dir, BuildHoldOptions()[^1], ph),
                "walk" => SimulateSegment(cur, dir, 0, ph),
                _ => null,
            };

            if (r == null) { DiagLog.Write($"[ss-test] {name} dir={dir} from=({scx},{scy}) → NULL (action produced nothing)"); return; }
            var (node, frames) = r.Value;
            var (ncx, ncy) = StandCell(node.Px, node.Py);
            DiagLog.Write($"[ss-test] {name} dir={dir} from=({scx},{scy}) -> ({ncx},{ncy}) frames={frames.Count} place={(frames.Exists(fr => fr.Place))}");

            var trail = new List<(float, float, bool)>();
            foreach (var fr in frames) trail.Add((fr.Px + PhysicsSimulator.PlayerW / 2f, fr.Py + PhysicsSimulator.PlayerH, fr.Jump));
            PathVisSystem.SetSSPath(trail, new List<(float, float)>(), node.Px + PhysicsSimulator.PlayerW / 2f, node.Py + PhysicsSimulator.PlayerH);

            _execFrames = frames; _execIdx = 0;
            _execGoalWx = ncx; _execGoalWy = ncy;
            _replanCooldownLeft = 0; _replanCount = 0; _placeStall = 0;
        }

        // RECEDING / follow-the-line. Each call picks ONE Expand edge that advances furthest along the DescendPath line
        // (line = global route, gives direction; Expand landings = physics-valid cells, give a body-doable step).

        static string _lastParamsSig;   // last logged [ss-params] signature (log on change only)
        public static void ResetLineProgress() { _miss.Clear(); _recent.Clear(); }

        // 注意力失配记忆。【连续】的逐边权重,不是硬禁。真实落点比模拟落点差多少就记多少罚分(曼哈顿格,和 g/H 同单位)。
        // 永不为 ∞、永不删除候选(卡死在结构上仍不可能),且每周期衰减。这是它不退化成禁退的关键:被罚的边总会恢复。
        static Dictionary<(int, int, int, int), float> _miss => BotState.LandingPenalties;
        internal static Dictionary<(int, int, int, int), float> CaptureLandingPenalties() => new(_miss);
        const float MissDecayTick = 0.93f;   // per-cycle decay → half-life ~10 cycles (a typical pit fall+climb loop)
        const float MissForgiveHit = 0.3f;   // an edge that DID reach its target this time is largely forgiven
        const int NoMoveMissFloor = 10;      // a zero-move failure charges at least this (≫ tie-break scale, ≪ shock)
        public static void DecayMiss()
        {
            if (_miss.Count == 0) return;
            var keys = new System.Collections.Generic.List<(int, int, int, int)>(_miss.Keys);
            foreach (var k in keys) { float v = _miss[k] * MissDecayTick; if (v < 0.5f) _miss.Remove(k); else _miss[k] = v; }
        }
        // report the last edge's outcome: did the real landing match the cell the edge planned for?
        // 踩的是不是同一块砖。不受取整影响的那个客观事实。中间隔着砖就是两个落脚处,不是读数差异。
        public static bool SameFooting(int cx, int ay, int by)
        {
            int hi = System.Math.Max(ay, by);
            return Predicates.IsGround(cx, hi + 1) && !Predicates.IsGround(cx, hi);
        }

        // 到没到:格号差一行、同一列、踩同一块砖 = 到了。日志和罚分必须用同一个判据,否则日志说 MISS 罚分说 HIT。
        // pillar 只承诺【往上爬】,不承诺爬到哪一行(一跳 1~3 格由地形定):同一列、升上去了就算到。
        public static bool Arrived(int planCx, int planCy, int realCx, int realCy, bool pillar = false)
            => (planCx == realCx && planCy == realCy)
            || (planCx == realCx && System.Math.Abs(planCy - realCy) == 1 && SameFooting(realCx, realCy, planCy))
            || (pillar && planCx == realCx && realCy <= planCy + 1);

        public static void ReportEdge(int fromCx, int fromCy, int planCx, int planCy, int realCx, int realCy, bool pillar = false)
            => ReportLanding(fromCx, fromCy, planCx, planCy, realCx, realCy,
                Arrived(planCx, planCy, realCx, realCy, pillar));

        internal static void ReportLanding(int fromCx, int fromCy, int planCx, int planCy, int realCx, int realCy, bool hit)
        {
            var key = (fromCx, fromCy, planCx, planCy);
            int miss = System.Math.Abs(realCx - planCx) + System.Math.Abs(realCy - planCy);
            // 差一行但踩着同一块砖 = 到了,只是两把尺子读数不同(StandCell 取整 vs 物理落点)。
            // 按格号判 miss 会把这种情况罚成失败,边被压价、下轮不选、换条边又是同样的偏差。(1998,196)→(1999,198) 13 次。
            if (hit) miss = 0;
            // 零位移地板:落回起点格是对边的承诺最彻底的违背。模拟说"这步能推进",现实说"你压根没动"。
            // 曼哈顿只给它 1-2 分,比"超了两格"还轻,于是有点微弱优势的斜坡边被反复重试。给它一个地板价。
            if (miss > 0 && realCx == fromCx && realCy == fromCy) miss = System.Math.Max(miss, NoMoveMissFloor);
            if (miss == 0) { if (_miss.ContainsKey(key)) _miss[key] *= MissForgiveHit; }
            else _miss[key] = _miss.GetValueOrDefault(key) + miss;

            // 重访罚分:同一套连续机制,用来抓【每步都命中(miss=0)却哪也没去】的等高线蹭。落点是刚站过的格就罚那条边。
            // 不靠卡住计数器靠记忆。像 _miss 一样衰减,所以以后正当地重走同一条路不会被禁。
            var landed = (realCx, realCy);
            int recency = _recent.IndexOf(landed);
            if (recency >= 0)
            {
                // 递增:每圈固定 +12 要 ~3 轮 shock(+10s)才压过一条只赢几分的蹭边(树台阶陷阱:蹭 t404 vs 跳放 t411)。
                // 每次至少加上它【当前】的罚分 = 每重复一次翻倍(12→24→48…),第二圈就完成了原来要靠 shock 磨出来的修正。
                float inc0 = RevisitPenalty * (_recent.Count - recency);
                // 罚【真去的】那条边,也罚【选的】那条边。只罚前者时罚分挂在 (from→real) 上,
                // 而下一轮选的键是 (from→plan)。罚分永远压不到真正被反复挑中的那条边。
                // 蜂蜜坑里 3070↔3072 弹了 9 个周期就是这么来的:每轮都重选 (…,608)→(3071,604)。
                void Penalize((int, int, int, int) ekey)
                {
                    float cur = _miss.GetValueOrDefault(ekey);
                    _miss[ekey] = System.MathF.Min(cur + System.MathF.Max(inc0, cur), RevisitCap);
                }
                Penalize(key);
                if (landed != (planCx, planCy)) Penalize((fromCx, fromCy, realCx, realCy));
            }
            _recent.Add(landed);
            if (_recent.Count > RecentLen) _recent.RemoveAt(0);
        }
        static List<(int, int)> _recent => BotState.RecentLandings;
        internal static int BestRecentCost(Dictionary<(int, int), int> field, int current)
        {
            foreach (var cell in _recent)
                if (field.TryGetValue(cell, out int cost) && cost < current) current = cost;
            return current;
        }
        internal static bool RepeatedLanding((int, int) current, (int, int) other)
            => current != other && _recent.Count >= 5 && _recent[^1] == current && _recent[^2] == other
                && _recent[^3] == current && _recent[^4] == other && _recent[^5] == current;
        const int RecentLen = 6;              // how many past landings to remember for revisit detection
        const float RevisitPenalty = 12f;     // base penalty for an edge landing on a recently-visited cell; repeats double it (see ReportEdge)
        const float RevisitCap = 200f;        // escalation ceiling = one shock's worth, revisit alone can do what a shock did, but no more

        // 最近站过的格子。只用来在 PUSH 时把"去过的"排到后面,不做循环判定、不禁止重访。
        const int VisitedLen = 40;
        static HashSet<(int, int)> _visited => BotState.Visited;
        // 承诺要靠它区分"去过的死路"和"没去过的活路"
        public static bool WasVisited(int x, int y) => _visited.Contains((x, y));
        static Queue<(int, int)> _visitedQ => BotState.VisitOrder;
        public static void ResetFloor() { _visited.Clear(); _visitedQ.Clear(); _recent.Clear(); }
        public static void RequestJiggle() { }

        // 区域内累积的边罚分。让循环无法复现的隐藏状态,也是"一条好边反而全场最贵"的原因。
        static ref List<Cand> _lastCands => ref BotState._lastCands;
        static ref (int cx, int cy, int h) _lastAt => ref BotState.LastAt;
        static ref (int gx, int gy) _lastGoal => ref BotState.LastGoal;
        public static string CaptureStuck(string why, string trail) =>
            StuckSnapshot.Capture(_lastAt.cx, _lastAt.cy, _lastAt.h, _lastGoal.gx, _lastGoal.gy, _lastCands, why, trail);

        public static string PenaltyJson(int x0, int y0, int x1, int y1)
        {
            var sb = new System.Text.StringBuilder();
            bool first = true;
            foreach (var kv in _miss)
            {
                var (fx, fy, tx, ty) = kv.Key;
                if (fx < x0 || fx > x1 || fy < y0 || fy > y1) continue;
                if (!first) sb.Append(',');
                first = false;
                sb.Append("{\"from\":[").Append(fx).Append(',').Append(fy).Append("],\"to\":[")
                  .Append(tx).Append(',').Append(ty).Append("],\"p\":").Append(kv.Value.ToString("0.#")).Append('}');
            }
            return sb.ToString();
        }

        internal static void PenalizeEdges(System.Collections.Generic.IEnumerable<(int fx, int fy, int tx, int ty)> edges, float amount)
        {
            foreach (var e in edges)
            {
                var key = (e.fx, e.fy, e.tx, e.ty);
                _miss[key] = _miss.GetValueOrDefault(key) + amount;
                DiagLog.Trc($"[recede-shock] edge ({e.fx},{e.fy})→({e.tx},{e.ty}) +{amount}");
            }
        }

        static bool IsLavaCell(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return false;
            var t = Main.tile[x, y];
            return t.LiquidAmount > 0 && t.LiquidType == Terraria.ID.LiquidID.Lava;
        }

        // 站在 (cx,cy) 静止时,物理候选里有没有一个 H 更低。没有 = 贪心到这儿就走不动。
        // 这是 Trap.Hit 那个判据的【离线版】,用来提前探路,不用等人真走过去撞上。
        public static bool WouldTrap(Dictionary<(int, int), int> field, int cx, int cy,
                                     PhysicsSimulator.Params ph, int platformTile, bool hasPick,
                                     float goalCx, float goalFeetY)
        {
            if (!field.TryGetValue((cx, cy), out int curH)) return false;   // 不在场里,无从判断
            if (!CellKind.Stands(cx, cy)) return false;                     // 站不住的格,人本来也不会停在这儿
            var ctx = new PlanCtx { DistField = field };
            // 构造"站在这一格、静止"的状态。StandCell 的逆:格 → 像素
            var node = new SSNode
            {
                Px = cx * 16f + 8f - PhysicsSimulator.PlayerW / 2f,
                Py = (cy + 1) * 16f - PhysicsSimulator.PlayerH,
                Vx = 0f, Vy = 0f, Grounded = true,
            };
            foreach (var (next, frames, cost, pillar, dig) in
                     Expand(ctx, node, ph, goalCx, goalFeetY, BuildHoldOptions(), platformTile, hasPick))
            {
                bool alters = dig != null || pillar || frames == null || frames.Exists(f => f.Place);
                var settled = alters ? next : SettleNode(next, ph, node, frames);
                if (!settled.HasValue) continue;
                var landed = settled.Value;
                var (nx, ny) = alters ? RawCell(landed.Px, landed.Py) : StandCell(landed.Px, landed.Py);
                if (nx == cx && ny == cy) continue;
                if (field.TryGetValue((nx, ny), out int nH) && nH < curH) return false;   // 有降 H 的路,不卡
            }
            return true;   // 一条降 H 的物理边都没有
        }

        public static SSResult StepAlongField(int goalWx, int goalWy)
            => Main.LocalPlayer?.active == true ? StepAlongField(goalWx, goalWy, MazeWand.GetField(goalWx, goalWy)) : null;

        internal static SSResult PlanSpan(Player p, int gx, Dictionary<(int,int),int> field, WingTravel flight,
            bool unsafeJump)
        {
            bool rapidDrain=flight.RapidDrain;
            if (PreserveTerrain || p.velocity.Y!=0 || p.wet || p.mount.Active || p.wingsLogic>0 && !rapidDrain
                || p.gravDir!=1 || p.grapCount>0 || field==null || p.Bottom.Y%16!=0) return null;
            var from=StandCell(p.position.X,p.position.Y);
            int dir=Math.Sign(gx-from.cx);
            if (Math.Abs(gx-from.cx)<4 || !field.TryGetValue(from,out int cost)) return null;
            bool hot=false;
            for (int n=1;n<=4;n++)
            for (int d=2;d<=(rapidDrain ? 16 : 6);d++)
                if (LavaSafety.IsLava(from.cx+dir*n,from.cy+d)) hot=true;
            bool runway = hot || flight.NeedsRunway(p);
            if ((!runway && !unsafeJump) || !VanillaContactRegion.Supported(p.position,p.width,p.height)) return null;
            int slot=NavCoordinator.PlatformInventorySlot(p);
            if (slot<0) return null;
            var cur=new SSNode { Px=p.position.X,Py=p.position.Y,Vx=p.velocity.X,Grounded=true };
            var ctx=new PlanCtx { Hazards=RecedingNav.HazardSnapshot };
            var physics=PhysicsSimulator.Params.FromPlayer(p);
            SSResult best=null;
            foreach (var edge in BridgeEdges(ctx,cur,physics,p.inventory[slot].createTile,gx*16+8))
            {
                var to=RawCell(edge.next.Px,edge.next.Py);
                int span=dir*(to.cx-from.cx);
                if (span<4 || span>Math.Min(16,p.inventory[slot].stack) || !field.TryGetValue(to,out int h)
                    || h>=cost || RecedingNav.BlocksCycleEdge(p,from,to)) continue;
                var step=new ExecStep { Bridge=true, TargetCx=to.cx,TargetCy=to.cy,LandPx=edge.next.Px,LandPy=edge.next.Py };
                if (ctx.Hazards!=null && !NavigationHazards.StepSafe(ctx.Hazards,p.position,step)) continue;
                cost=h;
                best=new SSResult { Found=true,GoalWx=to.cx,GoalWy=to.cy,StartPx=p.position.X,StartPy=p.position.Y,
                    CostFrames=(int)edge.cost,Steps=new(){step} };
                if (!runway) break;
            }
            return best;
        }

        internal static SSResult PlanPlatformDescent(Player player, int goalWx)
        {
            if (PreserveTerrain || player.gravDir != 1 || player.wet || player.mount.Active
                || player.grapCount > 0 || player.velocity != Vector2.Zero) return null;
            int slot = NavCoordinator.FindPlatformSlot(player);
            if (slot < 0 || player.inventory[slot].createTile != TileID.Platforms) return null;
            var start = player.position;
            var from = StandCell(start.X, start.Y);
            var cur = new SSNode { Px = start.X, Py = start.Y, Grounded = true };
            var physics = PhysicsSimulator.Params.FromPlayer(player);
            var traps = RecedingNav.HazardSnapshot;
            var ctx = new PlanCtx { Hazards = traps };
            int toward = goalWx >= from.cx ? 1 : -1;
            foreach (int dir in new[] { toward, -toward })
            {
                var candidate = JumpPlaceAcross(ctx, cur, dir, 0, physics, TileID.Platforms, 0);
                if (candidate is not { } drop) continue;
                var to = StandCell(drop.node.Px, drop.node.Py);
                if (to.cy <= from.cy || RecedingNav.BlocksCycleEdge(player, from, to)
                    || !StartupTrajectorySafe(player, drop.frames, traps)
                    || !FallSafety.SafeTrajectory(player, start, drop.frames, out _, allowMitigation:true)) continue;
                var result = new SSResult { Found = true, GoalWx = to.cx, GoalWy = to.cy,
                    StartPx = start.X, StartPy = start.Y, CostFrames = drop.frames.Count };
                result.Steps = EdgeToSteps(cur, drop.node, drop.frames, false, null);
                return result;
            }
            return null;
        }

        internal static SSResult StepAlongField(int goalWx, int goalWy, Dictionary<(int, int), int> field,
            bool includePlacement = true)
        {
            var p = Main.LocalPlayer;
            if (p == null || !p.active) return null;
            bool breathable = RecedingNav.BreathableRoute;
            var ctx = new PlanCtx { DistField = field, Hazards = RecedingNav.HazardSnapshot, BreathableRoute = breathable,
                GrapplePlayer = p, GrappleItem = NavigationGrapple.EquippedHook(p) };
            var ph = PhysicsSimulator.Params.FromPlayer(p);
            // 向日葵漂移取证:Happy! buff 的加速本该已经在实时读的 maxRun/accRun 里。若落点在向日葵附近漂,
            // 说明这些值没跟上 buff 或者 buff 在边执行中途翻转。只在变化时打。
            {
                string sig = $"maxRun={ph.MaxRun:0.###} accRunSpd={ph.AccRunSpeed:0.###} accRun={ph.AccRun:0.####} sunflower={Main.SceneMetrics.HasSunflower}";
                if (sig != _lastParamsSig) { _lastParamsSig = sig; DiagLog.Trc($"[ss-params] {sig}"); }
            }
            int platformTile = -1;
            int slot = includePlacement && !PreserveTerrain ? NavCoordinator.FindPlatformSlot(p) : -1;
            if (includePlacement && slot >= 0) platformTile = p.inventory[slot].createTile;
            bool hasPick = false;
            if (!PreserveTerrain && !MazeWand.UsesOpenSurface(field))
                for (int i = 0; i < 10; i++) { var it = p.inventory[i]; if (it != null && !it.IsAir && it.pick > 0) { hasPick = true; break; } }

            Trap.FootBlockCol = -1;   // 这一周期重新算。留着上一周期的会在早就走开的地方触发换站位
            var cur = new SSNode { Px = p.position.X, Py = p.position.Y, Vx = p.velocity.X, Vy = 0f, Grounded = true };
            var (curCx, curCy) = StandCell(cur.Px, cur.Py);
            ctx.TraceJumpPlace = DiagLog.Trace && _pilLogCell != (curCx, curCy);
            int curH = field.TryGetValue((curCx, curCy), out int ch) ? ch : int.MaxValue;
            float gx = goalWx * 16f + 8f, gy = (goalWy + 1) * 16f;
            // 四邻真相行:场想从这儿往哪降,那里物理上到底是什么。Dijkstra 保证必有一个邻居 H 更低;
            // 当没有候选够得到它,这一行就当场定罪那个静默拒绝的生成器,不用再考古一轮。
            if (DiagLog.Trace)
            {
                var nb = new System.Text.StringBuilder($"[recede-nbrs] at=({curCx},{curCy})H={curH}");
                foreach (var (tag, nx, ny) in new[] { ("E", curCx + 1, curCy), ("W", curCx - 1, curCy), ("U", curCx, curCy - 1), ("D", curCx, curCy + 1) })
                {
                    string hs = field.TryGetValue((nx, ny), out int nh) ? nh.ToString() : "—";
                    string ts = DigSolid(nx, ny) ? $"sol{DigTable.CostFrames(nx, ny)}f"
                        : PathPlanner.PlatformPublic(nx, ny) ? "plat" : "air";
                    nb.Append($" {tag}:H{hs}/{ts}");
                }
                DiagLog.Write(nb.ToString());
            }

            var line = MazeWand.TraceFrom(field, curCx, curCy, goalWx, goalWy, LineWindow + 1);
            var dS = LineDir(line, 0, ArcShort);
            var dM = LineDir(line, 0, ArcMid);
            var dL = LineDir(line, 0, ArcLong);
            // 脚下的望值。g 必须和落点价值用同一把尺子量,否则恒等式 total≡当前值 不成立。见下面 laH。

            (SSNode node, List<PhysicsSimulator.ControlInput> frames, float cost, bool pillar, List<(int,int)> dig)? best = null;
            float bestTotal = float.MaxValue; (int, int) bestCell = (curCx, curCy);
            // 单独记一份【降 H 的】最优:平地走的 g 比跳便宜太多,不单记的话上坡边会靠 g 赢下来
            float bestDropTotal = float.MaxValue; (int, int) bestDropCell = (curCx, curCy);
            var cands = new List<Cand>();
            // 所有候选,连 total 一起留着。选边要按 total 采样,不是取最小(见下面的 softmax)
            var jigglePool = new List<((SSNode node, List<PhysicsSimulator.ControlInput> frames, float cost, bool pillar, List<(int, int)> dig) edge, (int, int) cell, int h, float total)>();
            bool blockedByCycle = false;
            bool HotLanding(SSNode node)
            {
                int y=(int)((node.Py+p.height+1)/16);
                var (left,right)=Predicates.BodyCols(node.Px,p.width);
                for (int x=left;x<=right;x++)
                    if (VanillaContactRegion.Hazard(x,y)) return true;
                if (p.fireWalk) return false;
                int type = Collision.HurtTiles(new Vector2(node.Px, node.Py), p.width, p.height, p).type;
                return type >= 0 && Terraria.ID.TileID.Sets.TouchDamageHot[type];
            }
            bool UnverifiableFall(List<PhysicsSimulator.ControlInput> frames)
                => frames is { Count: > 0 } && !FallSafety.Immune(p)
                    && RecedingNav.LethalLanding(p, frames[^1]) && !NavigationSurvival.CanMitigateFall(p)
                    && (!LegacyNativePrediction.CanVerify(p)
                        || frames.Count > LegacyNativePrediction.MaxReplayFrames
                            && TrimFrozenTail(frames).Count > LegacyNativePrediction.MaxReplayFrames);
            var _candLog = DiagLog.Trace ? new System.Text.StringBuilder() : null;
            var _swCycle = System.Diagnostics.Stopwatch.StartNew();
            _prof.Clear();
            long expansionBytes = GC.GetAllocatedBytesForCurrentThread();
            var projectilePressure = FightCoordinator.ProjectilePressure(p);
            bool preferGrappleProgress = PreserveTerrain && ctx.GrappleItem != null && curH != int.MaxValue
                && projectilePressure.Source == null && !RiskLayer.Enabled && !Commitment.Active
                && AgentNavigationIntent.RevisionFor(goalWx, goalWy) == 0;
            var routeCells = preferGrappleProgress ? new HashSet<(int, int)>(line) : null;
            Vector2? preferredOpening = null;
            if (preferGrappleProgress)
            {
                float range = JevariaCombat.GameMovement.GrappleState(p, findAnchors: false)["range_pixels"].GetValue<float>();
                foreach (var (x, y) in line)
                {
                    if (y < curCy + (p.height + 15) / 16) continue;
                    var opening = new Vector2(x * 16 + 8, (y + 1) * 16 - p.height / 2f);
                    if (Vector2.DistanceSquared(p.Center, opening) <= range * range) preferredOpening = opening;
                    break;
                }
            }
            bool SpikeContact(float x,float y)
            {
                int bottom = (int)((y+p.height+1)/16);
                for (int col=(int)((x-3)/16);col<=(int)((x+p.width+3)/16);col++)
                for (int row=(int)((y-1)/16);row<=bottom;row++)
                {
                    var tile=Main.tile[col,row];
                    if (tile.HasUnactuatedTile && tile.TileType is Terraria.ID.TileID.Spikes or Terraria.ID.TileID.WoodenSpikes) return true;
                }
                return false;
            }
            bool OnwardGrappleLanding(SSNode landing)
            {
                var cell = StandCell(landing.Px, landing.Py);
                return field.TryGetValue(cell, out int h) && h < curH
                    && !_miss.ContainsKey((curCx, curCy, cell.cx, cell.cy))
                    && routeCells.Contains(cell);
            }
            bool HasOpenContinuation(SSNode landing, (int X, int Y) cell, int h)
            {
                if (cell == (goalWx, goalWy)) return true;
                foreach (var (dx, dy) in new[] { (0, 1), (-1, 0), (1, 0) })
                {
                    if (!field.TryGetValue((cell.X + dx, cell.Y + dy), out int onward) || onward >= h) continue;
                    var position = new Vector2(landing.Px + dx * 16, landing.Py + dy * 16);
                    if (!Collision.SolidCollision(position, p.width, p.height)
                        && VanillaContactRegion.SafeBody(position, p.width, p.height))
                        return true;
                }
                return false;
            }
            if (ctx.GrappleItem != null && !preferGrappleProgress)
                ctx.ShotSearch = new NavigationGrapple.ShotSearch(p, ctx.GrappleItem, goalWx, goalWy, field,
                    () => best.HasValue && bestTotal < curH && field.GetValueOrDefault(bestCell, int.MaxValue) < curH,
                    () => bestCell == (goalWx, goalWy));
            foreach (var (next, frames, cost, pillar, digTiles) in Expand(ctx, cur, ph, gx, gy, BuildHoldOptions(),
                         platformTile, hasPick, preferGrappleProgress ? OnwardGrappleLanding : null,
                         preferredOpening: preferredOpening))
            {
                // 落点按【停稳后】的状态标记,不按最后一帧计划:跳跃可能停在格内 0.7px 处、残余 vx 又把人滑回边界另一侧,
                // 计划"到达"了一个静止态永远不占的格 ((800,937) 幽灵)。但改造地形的边必须【不】做自由落体沉降。它们的砖还没挖/放。
                bool alters = digTiles != null || pillar || frames == null || frames.Exists(f => f.Place);
                var settled = alters ? next : SettleNode(next, ph, cur, frames);
                if (!settled.HasValue) continue;
                var landed = settled.Value;
                if (breathable && !BreathableLanding(p, landed)) continue;
                var (ncx, ncy) = alters ? RawCell(landed.Px, landed.Py) : StandCell(landed.Px, landed.Py);
                if (ncx == curCx && ncy == curCy) continue;   // self-loop (no real move)
                if (IsLavaCell(ncx, ncy)) continue;           // never step into lava (deadly, not drift)
                if ((!alters || digTiles == null) && HotLanding(landed)) continue;
                if (alters && digTiles == null && frames != null
                    && frames.Exists(f => SpikeContact(f.Px,f.Py))) continue;
                if (!field.TryGetValue((ncx, ncy), out int nH)) continue;   // off the field → can't value it
                if (RecedingNav.BlocksCycleEdge(p, (curCx, curCy), (ncx, ncy)))
                { blockedByCycle = true; continue; }
                if (!pillar && digTiles == null && UnverifiableFall(frames))
                {
                    DiagLog.Trc($"[recede-skip-lethal-drop] from=({curCx},{curCy}) to=({ncx},{ncy}) frames={frames.Count}");
                    continue;
                }
                // g+h 两段同尺(帧):g=走这条边的帧数,h=落点场值。弃用 LookaheadH。它取周围 18 格最小 H,
                // 望得见走不到:(2581,318)H1097 旁边 H1141 被望成 t862,来回八趟 200 帧。
                bool isPlace = !pillar && digTiles == null && frames != null && frames.Exists(f => f.Place);
                float g = cost * DigFramesToH;
                // Bellman 基础分 g+V(落点),再加这条边的注意力失配权重:反复落空的乐观边被软性降权,可靠的替代就赢了。
                // 纯 g+H 本来就允许 H 暂时升高(走进浅坑再爬出),罚分只针对物理反复不兑现的边。
                float pen = _miss.GetValueOrDefault((curCx, curCy, ncx, ncy));
                // 大方向对齐:这一步的位移和多尺度线向量有多同向,从 total 里减掉。这是用来区分【等 H 格】的:
                // 1680↔1682 那种蹭是垂直于走廊的(align≈0 无奖励),真正朝走廊方向走的才拿奖励。在线的拐弯处衰减到 0。
                float ddx = ncx - curCx, ddy = ncy - curCy;
                float dlen = MathF.Sqrt(ddx * ddx + ddy * ddy);
                float align = 0f;
                if (dlen >= 0.5f)
                {
                    float ux = ddx / dlen, uy = ddy / dlen;
                    align = WShort * (ux * dS.x + uy * dS.y) + WMid * (ux * dM.x + uy * dM.y) + WLong * (ux * dL.x + uy * dL.y);
                }
                // 偏离罚分:落点离线(场认定的最优路线)多远。按每格距离收费,所以走进线在上面飘过去的坑越深越贵,
                // 贴着线走几乎不收费。单向下坠进爬不回来的陷阱会无界累积 → 坑边那条边转而选桥。
                var (_, devDist) = NearestLineIdx(line, ncx, ncy, 0);
                // 距离的超线性:贴着线蹭几乎不花钱,但陡增得快,离线很多格(跳进线在上方飘过的坑壁)会被重重压价。
                // 同一项也把已经掉进去的人拉出来:越深距离越大罚得越狠,朝线爬(缩小距离)就赢过继续下钻。dist^1.5,比线性陡但不像平方那样爆。
                float dev = DeviCost * devDist * MathF.Sqrt(devDist);
                float exposure = 0;
                if (projectilePressure.Source is { } attacker && FightCoordinator.ShooterCanSee(
                    attacker, attacker.Center, p, new Vector2(landed.Px, landed.Py)))
                    exposure = (float)(projectilePressure.Damage / Math.Max(1, p.statLife)) * Math.Min(cost, 24);
                float total = g + nH + pen - AlignScale * align + dev + exposure;
                if (frames is { Count: > 0 })
                {
                    int firstJump = frames.FindIndex(frame => frame.Jump);
                    int release = firstJump < 0 ? -1 : frames.FindIndex(firstJump, frame => !frame.Jump);
                    if (release > 0 && frames.FindIndex(release, frame => frame.Jump) >= 0)
                        DiagLog.Write($"[ss-extra-score] from=({curCx},{curCy}) target=({ncx},{ncy}) place={isPlace} h={curH}->{nH} cost={g:0.#} penalty={pen:0.#} deviation={dev:0.#} total={total:0.#}");
                }
                string kind = pillar ? "pillar" : digTiles != null ? "dig"
                    : frames == null ? "bridge"          // 没帧、不挖、不是柱 = 长 bridge
                    : frames.Count > 0 && frames[0].Grapple.HasValue ? "grapple"
                    : isPlace ? "place"
                    : frames.Exists(f => f.Jump) ? "jump" : "walk";
                cands.Add(new Cand { Cx = ncx, Cy = ncy, H = nH, Cost = (int)g, Kind = kind, Descends = nH < curH });
                _candLog?.Append($" {kind}→({ncx},{ncy})H{nH}g{g:0.#}t{total:0.#}{(nH < curH ? "↓" : "")}");
                if (total < bestTotal)
                { bestTotal = total; best = (next, frames, cost, pillar, digTiles); bestCell = (ncx, ncy); }
                // 最便宜的【降 H】候选。只用来对照记账,不参与选边。见下面 NOUP 那段
                if (nH < curH && total < bestDropTotal)
                { bestDropTotal = total; bestDropCell = (ncx, ncy); }
                jigglePool.Add(((next, frames, cost, pillar, digTiles), (ncx, ncy), nH, total));
                if (preferGrappleProgress && goalWy > curCy && landed.Py >= cur.Py + p.height
                    && landed.Grounded && total == bestTotal && total < curH && pen == 0 && !alters
                    && frames is { Count: > 0 } && !frames[0].Grapple.HasValue
                    && !RepeatedLanding((curCx, curCy), (ncx, ncy))
                    && FallSafety.SafeTrajectory(p, p.position, frames)
                    && HasOpenContinuation(landed, (ncx, ncy), nH))
                {
                    DiagLog.Write($"[recede-direct-descent] from=({curCx},{curCy}) to=({ncx},{ncy}) gain={curH - total:0.0} frames={frames.Count}");
                    break;
                }
                if (preferGrappleProgress && frames is { Count: > 0 } && frames[0].Grapple.HasValue
                    && total == bestTotal && total < curH && !RepeatedLanding((curCx, curCy), (ncx, ncy))
                    && OnwardGrappleLanding(landed))
                {
                    DiagLog.Trc($"[recede-grapple-early] from=({curCx},{curCy}) to=({ncx},{ncy}) gain={curH - total:0.0}");
                    break;
                }
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - expansionBytes;
            if (allocated > 500000 || _swCycle.Elapsed.TotalMilliseconds > 16.67)
            {
                DiagLog.Write($"[segment-profile] actor={p.whoAmI} at=({curCx},{curCy}) candidates={cands.Count} bytes={allocated} ms={_swCycle.Elapsed.TotalMilliseconds:0.###}");
                DumpProf();
            }
            if (ctx.HazardBlocked && bestDropTotal == float.MaxValue) return new SSResult { BlockedByHazard = true };
            if (blockedByCycle && bestDropTotal == float.MaxValue) return new SSResult { BlockedByCycle = true };
            // 风险只在【选边】这一层加价,势能场一分不动 -- 场仍然是纯帧数,cost 还是一套
            if (jigglePool.Count > 0 && best != null && RiskLayer.Enabled)
            {
                float rbest = float.MaxValue;
                foreach (var c in jigglePool)
                {
                    float r = c.total + RiskLayer.Penalty(p, curCx, curCy, c.cell.Item1, c.cell.Item2);
                    if (r < rbest) { rbest = r; best = c.edge; bestCell = c.cell; bestTotal = c.total; }
                }
            }
            // 【只记账,不改判】。这里曾经按"有降 H 的路就别选升 H 的"直接改判,那是在
            // total=g+H 这套价之外【另开一套判据】。而 cost 只能有一套。
            // 后果:335 行那片平地上每格 H 只差 3~6 分,"还有更低的邻格"永远成立,
            // 于是它永远否决往上,而往上才是出口(正上方 H1895 最低),人蹭了 1100 帧 22 次 TRAP。
            //
            // 真正失衡的是价本身:一步平地走 g=3.5,一次跳 g=19,于是"走一格上坡"能赢过
            // "跳一下下坡"((1421,311) 走去 1047 再跳回 1044,白费 58 帧,一局 13 次)。
            // 要治就去查跳的 g 为什么贵成这样,别在选边处加否决权。
            // 这行日志留着当证据:greedy 选的和最便宜的降 H 候选差多少。
            bool bestCellDescends = false;
            foreach (var c in jigglePool) if (c.cell == bestCell) { bestCellDescends = c.h < curH; break; }
            if (best != null && bestDropCell != (curCx, curCy) && !bestCellDescends)
                EventLog.W(Ev.Plan, $"NOUP ({curCx},{curCy})H{curH} greedy→({bestCell.Item1},{bestCell.Item2})t{bestTotal:0} 不降H,最便宜的降H候选是 ({bestDropCell.Item1},{bestDropCell.Item2})t{bestDropTotal:0}");
            // 原判据是"落点 H 有没有低于历史最低",错的:人为绕路离开最低点后,之后每一步都 ≥ 历史最低,PUSH 就永久触发。
            // 改成跟【脚下】比:greedy 挑的落点不比现在近才算没进展。绕路(H 暂时升高)允许,只有真原地弹才触发。
            // 【承诺】:四周没有一条降 H 的路时,贪心只会在原地弹。真出口往往要先变差
            // (腐化区:人 H713,唯一出口 H815,要先爬 6 格)。所以认准一个确实更好的格,
            // 一路走过去,期间【不看 H】,只看离它近没近 --- 这就是承诺。
            if (jigglePool.Count > 0 && best != null)
            {
                if (Commitment.Active && !Commitment.Tick(curCx, curCy)) { }
                if (!Commitment.Active)
                {
                    bool anyDrop = false;
                    foreach (var c in jigglePool) if (c.h < curH) { anyDrop = true; break; }
                    // 这一刻就是"贪心走不动了"的【定义】:物理候选里没有一个 H 更低。
                    // 不是"弹了几次才发现",是当场。报出来,并记进 Trap 表供画图和预警
                    // 只报告,【不】启动承诺。承诺是给贪心用的补丁,而这一刻 A* 要接手。
                    // 两套同时动的话,A* 拿到的已经是承诺选过的边了。A* 失败时 RecedingNav 会退回来,
                    // 那时 JustTrapped 仍为真,下一周期照样能启动承诺兜底。
                    if (!anyDrop) Trap.Hit(curCx, curCy, curH, jigglePool.Count);
                }
                // 【A* 在工作时,方向盘归它】。承诺是给贪心用的补丁,而这几十帧 A* 正在算一整段路:
                // 补丁把人往承诺点拽,结果回来时人已经不在原地,那段路白算 --- 和 PUSH 同一个病。
                // 等结果期间保持贪心的默认选择,人照样在走,只是走它自己认为对的方向。
                if (Commitment.Active && !TrapEscape.Busy)
                {
                    // 按【离承诺终点的曼哈顿距离】挑,H 涨多少都不管
                    var pick = jigglePool[0];
                    int pd = int.MaxValue;
                    foreach (var c in jigglePool)
                    {
                        int d = System.Math.Abs(c.cell.Item1 - Commitment.Gx)
                              + System.Math.Abs(c.cell.Item2 - Commitment.Gy);
                        if (d < pd) { pd = d; pick = c; }
                    }
                    if (pick.cell != bestCell)
                        EventLog.W(Ev.Plan, $"COMMIT ({curCx},{curCy})H{curH} greedy→({bestCell.Item1},{bestCell.Item2}) 改走 ({pick.cell.Item1},{pick.cell.Item2}) 朝承诺点({Commitment.Gx},{Commitment.Gy}) 距{pd}");
                    best = pick.edge; bestCell = pick.cell; bestTotal = pick.total;
                }
            }
            // 【A* 在搜的时候 PUSH 让路】。PUSH 按 total 挑"最便宜的坏选择",不问方向:实测三次 TRAP
            // 各推出 9 行((1114,410)/(1113,410)/(1115,410),_visited 标了就挑隔壁),而 A* 三次都算出
            // 同一个正确答案 (1114,395),每次刚回来人已经被推走了 --- 260 帧全耗在拉锯上。
            // 搜索期间保持贪心原选择,人小步挪动等结果就行。
            if (!Commitment.Active && !TrapEscape.Busy && jigglePool.Count > 0 && best != null)
            {
                int bestH = -1;
                foreach (var c in jigglePool) if (c.cell == bestCell) { bestH = c.h; break; }
                // 升幅不是判据,A→B→A 才是:(1998,196)↔(1999,197) 弹 13 次,H 差只有 18,slack 放过去了。
                // greedy 在降 H 就别拦。窄地形里 _recent 覆盖了所有邻居,每步都判回头,PUSH 一路选更差的 (H 132→146→155→161)。
                bool bounce = _recent.Contains(bestCell) && bestH >= curH;
                if (bestH > curH + PushSlack || bounce)
                {
                    // 管子里 H 最低的候选常常就是来路。(4854,379) 的候选去重后只有 10 格,7 格在刚走过的 4×4 里,H 最低的正是回头那格。
                    // 人一眼看出"左右是墙只能往下"靠的不是比 H,是【哪边没去过】。所以先在没去过的里挑,用完了才退回全体(排后面,不是禁止)。
                    bool anyFresh = false;
                    foreach (var c in jigglePool) if (!_visited.Contains(c.cell)) { anyFresh = true; break; }
                    // 按 total 排,不按落点 H:H 里没有"这一步多贵",挖 11 格到 H441 就这么赢了走一步到 H453。
                    // total=g+laH 含真实挖掘费,便宜的下降边自然靠前;真只剩挖掘时它还是唯一候选,选得中,卡不死。
                    var push = jigglePool[0];
                    bool have = false;
                    foreach (var c in jigglePool)
                    {
                        if (anyFresh && _visited.Contains(c.cell)) continue;
                        if (bounce && c.cell == bestCell) continue;   // 别把刚判定为回头的那格又选回来
                        if (!have || c.total < push.total) { push = c; have = true; }
                    }
                    // 一个替代都挑不出来(候选只剩回头那格):保持 greedy 的选择,别退回 jigglePool[0]
                    // 那是任意一条边,可能比 greedy 差得多。走回去总比乱走强,下一轮 _recent 变了会重选。
                    if (!have) push = (best.Value, bestCell, bestH, bestTotal);
                    if (push.cell != bestCell)
                        EventLog.W(Ev.Plan, $"PUSH ({curCx},{curCy})H{curH} greedy→({bestCell.Item1},{bestCell.Item2})H{bestH}t{bestTotal:0} 没前进,改走 ({push.cell.Item1},{push.cell.Item2})H{push.h}t{push.total:0} {(bounce ? "回头" : "H涨")} fresh={anyFresh}");
                    best = push.edge; bestCell = push.cell; bestTotal = push.total;
                }
            }
            if (best is { } chosenEdge && chosenEdge.frames is { Count: > 0 } chosenFrames
                && bestCell.Item2 == curCy && bestCell.Item1 != curCx
                && chosenFrames.Exists(frame => frame.Jump)
                && !chosenFrames.Exists(frame => frame.Place)
                && !Commitment.Active && !RiskLayer.Enabled && projectilePressure.Source == null)
            {
                int direction = Math.Sign(bestCell.Item1 - curCx);
                var jumpCell = bestCell;
                float jumpScore = bestTotal;
                float walkScore = float.PositiveInfinity;
                foreach (var walking in jigglePool)
                {
                    if (walking.total >= walkScore || walking.h >= curH || walking.cell.Item2 != curCy
                        || (walking.cell.Item1 - jumpCell.Item1) * direction < 0
                        || walking.edge.frames is not { Count: > 0 } frames
                        || frames.Exists(frame => frame.Jump || frame.Down || frame.Place || frame.Vy != 0f))
                        continue;
                    float costPerTile = (curH - walking.h) / (float)Math.Abs(walking.cell.Item1 - curCx);
                    var endpoint = new Vector2(walking.edge.node.Px, walking.edge.node.Py);
                    if (walking.total > jumpScore + costPerTile
                        || !VanillaContactRegion.ConnectedSupport(p.position, endpoint, p.width, p.height))
                        continue;
                    walkScore = walking.total;
                    best = walking.edge; bestCell = walking.cell; bestTotal = walking.total;
                }
                if (walkScore < float.PositiveInfinity)
                    DiagLog.Trc($"[recede-ground-travel] walk={bestCell} jump={jumpCell} walk_score={walkScore:0.##} jump_score={jumpScore:0.##}");
            }
            (int, int)? shuttleReturn = null;
            var current = (curCx, curCy);
            if (best != null && RepeatedLanding(current, bestCell))
            {
                var repeated = bestCell;
                float alternateScore = float.MaxValue;
                foreach (var candidate in jigglePool)
                {
                    if (candidate.cell == repeated) continue;
                    float score = candidate.total
                        + (RiskLayer.Enabled ? RiskLayer.Penalty(p, curCx, curCy, candidate.cell.Item1, candidate.cell.Item2) : 0);
                    if (score >= alternateScore) continue;
                    alternateScore = score;
                    best = candidate.edge; bestCell = candidate.cell; bestTotal = score;
                }
                if (bestCell != repeated)
                {
                    shuttleReturn = repeated;
                    DiagLog.Write($"[recede-break-shuttle] from={current} repeated={repeated} alternate={bestCell}");
                }
            }
            if (best != null && AgentNavigationIntent.RevisionFor(goalWx, goalWy) != 0)
            {
                var tactical = new List<AgentNavigationIntent.Candidate>();
                int baseline = -1;
                for (int i = 0; i < jigglePool.Count; i++)
                {
                    var c = jigglePool[i];
                    float cost = c.total + (RiskLayer.Enabled ? RiskLayer.Penalty(p, curCx, curCy, c.cell.Item1, c.cell.Item2) : 0);
                    tactical.Add(new(c.edge.node.Px, c.edge.node.Py, c.edge.frames?.Count ?? 0, cost));
                    if (c.cell == bestCell && c.edge.Equals(best.Value)) baseline = i;
                }
                int chosen = AgentNavigationIntent.Select(goalWx, goalWy, tactical, baseline);
                if (chosen >= 0 && jigglePool[chosen].cell != shuttleReturn)
                { var c = jigglePool[chosen]; best = c.edge; bestCell = c.cell; bestTotal = c.total; }
            }
            if (best != null && MazeWand.UsesOpenSurface(field) && platformTile >= 0 && bestCell.Item2 < curCy
                && (best.Value.pillar || best.Value.frames?.Exists(frame => frame.Place) == true)
                && !Commitment.Active && !RiskLayer.Enabled && projectilePressure.Source == null
                && AgentNavigationIntent.RevisionFor(goalWx, goalWy) == 0)
            {
                var climbing = jigglePool.Where(candidate => candidate.cell.Item2 <= curCy && candidate.edge.frames is { Count: > 0 })
                    .GroupBy(candidate => (candidate.cell, candidate.edge.frames.Exists(frame => frame.Place)))
                    .Select(group => group.OrderBy(candidate => candidate.total).First()).ToList();
                int original = climbing.FindIndex(candidate => candidate.edge.Equals(best.Value));
                int lead = ClimbLead(ctx, cur, ph, gx, gy, platformTile,
                    climbing.Select(candidate => (candidate.edge.node, candidate.edge.frames)).ToList(), original);
                if (lead >= 0 && lead != original)
                {
                    best = climbing[lead].edge;
                    bestCell = climbing[lead].cell;
                    bestTotal = climbing[lead].total;
                }
            }
            if (_visited.Add((curCx, curCy))) _visitedQ.Enqueue((curCx, curCy));
            while (_visitedQ.Count > VisitedLen) _visited.Remove(_visitedQ.Dequeue());
            _lastCands = cands; _lastAt = (curCx, curCy, curH); _lastGoal = (goalWx, goalWy);
            RecedingVis.SetDecision(curCx, curCy, curH, goalWx, goalWy, cands, best != null ? bestCell : ((int, int)?)null, best != null ? curH - bestTotal : 0f, dS, dM, dL);
            if (_candLog != null)
                DiagLog.Write($"[recede-cands] from=({curCx},{curCy})H={curH} n={cands.Count} expandMs={_swCycle.Elapsed.TotalMilliseconds:0.0}:{_candLog}");

            if (DiagLog.Trace && (cands.Count <= 2 || !cands.Exists(c => c.Descends)))
            {
                var traceStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                SegDiag = true;
                try { foreach (var _ in ExpandRaw(ctx, cur, ph, gx, gy, BuildHoldOptions(), platformTile, hasPick)) { } }
                catch (System.Exception ex) { EventLog.W(Ev.Fail, $"STARVE-EXPAND EXC at ({curCx},{curCy}) {ex.GetType().Name}: {ex.Message}"); }
                finally { SegDiag = false; }
                DiagLog.Trc($"[expand-cost] ground trace at ({curCx},{curCy}) ms={System.Diagnostics.Stopwatch.GetElapsedTime(traceStarted).TotalMilliseconds:0.0}");
            }

            if (best == null)   // Expand yielded no edge on the field at all
            {
                EventLog.W(Ev.Fail, $"EXPAND-EMPTY ({curCx},{curCy})H{curH} 一条边都没生成");
                // 安全逃逸步(硬规则:卡死必须在结构上不可能。选不出来就挪一格重选,绝不停在能站的姿势上)。
                // 接受【任何】真实位移,不管场和 H(这不是进展,这是脱困):能走进来的身体就能走出去,下一周期由场的诚实定价接管。
                SSResult escape = null;
                float escapePenalty = float.PositiveInfinity;
                foreach (int edir in new[] { -1, 1 })
                    foreach (int ehold in new[] { 0, 8 })
                    {
                        var esc = SimulateSegment(cur, edir, ehold, ph);
                        if (!esc.HasValue) continue;
                        if (breathable && !BreathableLanding(p, esc.Value.node)) continue;
                        var (ecx, ecy) = StandCell(esc.Value.node.Px, esc.Value.node.Py);
                        if (IsLavaCell(ecx, ecy) || HotLanding(esc.Value.node)
                            || UnverifiableFall(esc.Value.frames)
                            || RecedingNav.BlocksCycleEdge(p, (curCx, curCy), (ecx, ecy))) continue;
                        // 【落回原格不算逃逸】。(692,860) 那次 18 条边全 OK 但落点都是自己那格
                        // (像素上动了几格不到一格),派发出去人原地抽搐,而且它排在放置前面,
                        // 垫一格那条永远轮不到。死循环就是这么来的
                        if (ecx == curCx && ecy == curCy) continue;
                        float penalty = _miss.GetValueOrDefault((curCx, curCy, ecx, ecy));
                        if (penalty >= escapePenalty) continue;
                        escapePenalty = penalty;
                        DiagLog.Write($"[recede] ESCAPE-STEP dir={edir} hold={ehold} -> ({ecx},{ecy})");
                        var eres = new SSResult { Found = true, EscapeSegment = true, GoalWx = ecx, GoalWy = ecy, StartPx = cur.Px, StartPy = cur.Py, CostFrames = esc.Value.frames.Count, CurH = curH };
                        eres.Steps = EdgeToSteps(cur, esc.Value.node, esc.Value.frames, false, null);
                        foreach (var st in eres.Steps) if (st.Frames != null) eres.ExecFrames.AddRange(st.Frames);
                        if (penalty == 0) return eres;
                        escape = eres;
                    }
                if (escape != null) return escape;
                // 走和跳都出不去,但【手上有料】就还没到头:往脚下/身侧垫一格,下一周期就有落脚点。
                // (2848,907) 那次 26 连 walled_in 就死在这儿:东边是空气但下面是岩浆,四种走跳全废,
                // 而人身上带着平台。从来没人试过"放一块再说"。
                if (platformTile >= 0)
                    foreach (var (pcx, pcy) in new[] { (curCx, curCy + 1), (curCx + 1, curCy + 1), (curCx - 1, curCy + 1) })
                    {
                        if (!CanPlaceReal(pcx, pcy) || TilePlaced(pcx, pcy) || IsLavaCell(pcx, pcy)) continue;
                        if (!CanReachTile(cur.Px, cur.Py, pcx, pcy)) continue;
                        // 站着不动放一格:一帧带 Place 就够,人不用位移。下一周期脚下有东西了,
                        // 场会重新定价,走跳自然长得出边来
                        var pf = new PhysicsSimulator.ControlInput { Place = true, PlaceCx = pcx, PlaceCy = pcy,
                            Px = cur.Px, Py = cur.Py, Vx = cur.Vx, Vy = cur.Vy };
                        var pframes = new List<PhysicsSimulator.ControlInput> { pf };
                        DiagLog.Write($"[recede] ESCAPE-PLACE ({pcx},{pcy}) 走跳都出不去,先垫一格");
                        var pres = new SSResult { Found = true, GoalWx = curCx, GoalWy = curCy, StartPx = cur.Px, StartPy = cur.Py, CostFrames = 1, CurH = curH, Altered = 1 };
                        pres.Steps = EdgeToSteps(cur, cur, pframes, false, null);
                        foreach (var st in pres.Steps) if (st.Frames != null) pres.ExecFrames.AddRange(st.Frames);
                        return pres;
                    }
                return null;   // cannot move a single pixel either way → true seal (a human couldn't either)
            }
            var pickCell = bestCell;
            var b = best.Value;
            if (b.dig is { Count: > 0 } && pickCell.Item2 == curCy && line.Count > 2
                && line[1] == pickCell && !Commitment.Active && !RiskLayer.Enabled
                && projectilePressure.Source == null && AgentNavigationIntent.RevisionFor(goalWx, goalWy) == 0)
            {
                int direction = pickCell.Item1 - curCx;
                var tiles = new List<(int, int)>();
                float cost = 0;
                for (int i = 1; i < line.Count; i++)
                {
                    var cell = line[i];
                    if (cell != (curCx + direction * i, curCy)
                        || !CanContinueLevelDig(p, cell.Item1, curCy)
                        || RecedingNav.BlocksCycleEdge(p, current, cell))
                        break;
                    var next = DigThroughWall(ctx, direction, cell.Item1 - direction, curCy, curH);
                    if (next is not { } dig) break;
                    if (i == 1)
                        foreach (var tile in b.dig)
                            if (!dig.tiles.Contains(tile))
                            {
                                dig.tiles.Insert(0, tile);
                                dig.cost += DigTable.CostFrames(tile.Item1, tile.Item2);
                            }
                    if (cost + dig.cost > MaxSegFrames || dig.tiles.Exists(t =>
                            !LavaSafety.CanMine(t.Item1, t.Item2)
                            || AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, t.Item1, t.Item2)
                            || NavigationHazards.ReleasesFallingBlock(t.Item1, t.Item2) && !dig.tiles.Contains((t.Item1, t.Item2 - 1))
                            || ctx.Hazards != null && !NavigationHazards.EditSafe(ctx.Hazards, t.Item1, t.Item2)))
                        break;
                    var end = new Vector2(dig.node.Px, dig.node.Py);
                    if (ctx.Hazards != null && !NavigationHazards.BodySafe(ctx.Hazards,
                            new Vector2(b.node.Px, b.node.Py), end, p.width, p.height, requireClear: true))
                        break;
                    tiles.AddRange(dig.tiles);
                    cost += dig.cost;
                    if (i > 1)
                    {
                        b = (dig.node, null, cost, false, tiles);
                        pickCell = cell;
                    }
                }
                if (pickCell != bestCell)
                    DiagLog.Write($"[recede-level-dig] from={current} first={bestCell} end={pickCell} tiles={tiles.Count}");
            }
            var res = new SSResult { Found = true, GoalWx = pickCell.Item1, GoalWy = pickCell.Item2, StartPx = cur.Px, StartPy = cur.Py, CostFrames = b.cost, CurH = curH };
            res.Altered = (b.dig?.Count ?? 0) + (b.pillar ? 1 : 0) + (b.frames != null && b.frames.Exists(f => f.Place) ? 1 : 0);
            res.Steps = EdgeToSteps(cur, b.node, b.frames, b.pillar, b.dig);
            foreach (var st in res.Steps) if (st.Frames != null) res.ExecFrames.AddRange(st.Frames);
            int landH = field.TryGetValue(pickCell, out int lh) ? lh : -1;
            // 边的【真名】,和候选表用同一套判据。原来只分 pillar/dig/move,把 walk/jump/跳放/桥
            // 全归成 "move"。事后看日志根本不知道这一步干了什么(十步全写 move,可跨了 9 格)
            string pickKind = b.pillar ? "pillar"
                : b.dig != null && b.dig.Count > 0 ? $"dig×{b.dig.Count}"
                : b.frames == null ? "bridge"
                : b.frames.Exists(f => f.Place) ? (b.frames.Exists(f => f.Jump) ? "jumpPlace" : "place")
                : b.frames.Exists(f => f.Jump) ? "jump" : "walk";
            EventLog.W(Ev.Plan, $"({curCx},{curCy})H{curH} → ({pickCell.Item1},{pickCell.Item2})H{landH} {pickKind} {b.cost:0}f{(b.dig == null || b.dig.Count == 0 ? "" : " " + string.Join(",", b.dig.ConvertAll(d => $"({d.Item1},{d.Item2})")))}");
            // 选了要挖的边就把左右两边的账一起打出来。"旁边明明能走却偏要挖"每次都得回答这个
            if (b.dig != null && b.dig.Count > 0)
                DiagLog.Write($"[costcmp] 挖{b.dig.Count}格 vs 横向: 西({curCx - 1})cost={MazeWand.StepCostPublic(curCx - 1, curCy, curCx, curCy)}"
                    + $" 东({curCx + 1})cost={MazeWand.StepCostPublic(curCx + 1, curCy, curCx, curCy)}"
                    + $" 上cost={MazeWand.StepCostPublic(curCx, curCy - 1, curCx, curCy)}");
            return res;
        }

        static bool CanContinueLevelDig(Player player, int x, int y)
        {
            if (!WorldGen.InWorld(x, y, 4)) return false;
            if (!AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,
                    x + .5f - player.width / 32f, y + 1f - player.height / 16f,
                    player.width / 16f, player.height / 16f))
                return false;
            var floor = Main.tile[x, y + 1];
            if (!DigSolid(x, y + 1) || floor.IsHalfBlock
                || floor.Slope != Terraria.ID.SlopeType.Solid
                || VanillaContactRegion.Hazard(x, y + 1))
                return false;
            for (int row = y - 2; row <= y; row++)
            {
                var tile = Main.tile[x, row];
                if (tile.LiquidAmount > 0 || VanillaContactRegion.Hazard(x, row)
                    || tile.HasUnactuatedTile && tile.TileType is Terraria.ID.TileID.PressurePlates
                        or Terraria.ID.TileID.WeightedPressurePlate or Terraria.ID.TileID.LandMine
                        or Terraria.ID.TileID.Explosives or Terraria.ID.TileID.Cobweb)
                    return false;
            }
            return true;
        }

        // 离 (cx,cy) 最近的线格,在 near 附近的窗口里找。严格小于(取最先/最小 idx 的那个最小值):
        // 用 <= 会让并列时留下最大 idx,于是离整个窗口都远的落点吸附到窗口末端 → 每个落点都读成巨大进展 → 原地蹭。
        static (int idx, int dist) NearestLineIdx(List<(int, int)> line, int cx, int cy, int near)
        {
            if (line == null || line.Count == 0) return (0, int.MaxValue);
            int lo = System.Math.Max(0, near - LineWindow), hi = System.Math.Min(line.Count - 1, near + LineWindow);
            int bestI = lo, bestD = int.MaxValue;
            for (int i = lo; i <= hi; i++)
            {
                int d = System.Math.Abs(line[i].Item1 - cx) + System.Math.Abs(line[i].Item2 - cy);
                if (d < bestD) { bestD = d; bestI = i; }
            }
            return (bestI, bestD);
        }

        // 从 idx 出发沿线走,累计【曼哈顿弧长】到 arc 格为止的单位方向(不是走 idx 步:线是斜的,一个 idx ≈ 1-2 格)。
        // 这是标量场 H 表达不了的"大方向":H 说多远,向量说走廊实际朝哪拐。用来区分等 H 格,也奖励暂时升 H 但方向对的一步。
        static (float x, float y) LineDir(List<(int, int)> line, int idx, int arc)
        {
            if (line == null || idx < 0 || idx >= line.Count) return (0f, 0f);
            int j = idx, acc = 0;
            while (j + 1 < line.Count && acc < arc)
            {
                acc += System.Math.Abs(line[j + 1].Item1 - line[j].Item1) + System.Math.Abs(line[j + 1].Item2 - line[j].Item2);
                j++;
            }
            float dx = line[j].Item1 - line[idx].Item1, dy = line[j].Item2 - line[idx].Item2;
            float len = MathF.Sqrt(dx * dx + dy * dy);
            return len < 0.5f ? (0f, 0f) : (dx / len, dy / len);
        }

        // 多尺度弧长 + 混合权重:中尺度是主力,短的修近处障碍,长的防中尺度绕远。三个点积互相校验,拐弯处彼此矛盾 → 对齐值缩小 → 退回纯 g+H。
        // AlignScale 故意取小:对齐是【近似平局】时的仲裁,不是能推翻明显 H 下降的力。取 120 时它能否决 H 低 42 的落点,把人钉在等 H 蹭里。
        const int ArcShort = 6, ArcMid = 20, ArcLong = 80, LineWindow = 120;
        const float WShort = 0.3f, WMid = 1.0f, WLong = 0.4f, AlignScale = 18f;
        // 落点离线每格的单价。调到:偏几格几乎不花钱(允许短暂外出),但深偏(10+ 格进坑)明显被压价。
        const float DeviCost = 0.5f;   // coefficient of the super-linear (dist^1.5) line-deviation penalty, TIE-BREAKER size (must lose to a real H descent, else it vetoes a big-drop walk in favor of a one-cell dig)
        // 改造地形的逐格附加费。Bellman 只看落点的价值、看不见"你是怎么到的", "走过去掉下来"和"直接挖下去"到同一格完全平手。
        // 但改造地形真的贵得多(时间、毁掉的方块),V 编码不了,这笔费就是那个"怎么到的"。帧数→H:MoveSide=3 每 ~5.3 帧一格。
        const float DigFramesToH = 0.5f;

        static void AppendDigUpSteps(List<ExecStep> steps, int cx, int fromY, int targetY, List<(int wx, int wy)> dig)
        {
            for (int feetY = fromY - 2; feetY >= targetY; feetY -= 2)
            {
                steps.Add(new ExecStep { Dig = true, DigDir = MineDir.Up, TargetCx = cx, TargetCy = feetY,
                    PlannedHeadroom = dig.FindAll(tile => tile.wy == feetY - 1 || tile.wy == feetY - 2) });
                steps.Add(new ExecStep { Pillar = true, TargetCx = cx, TargetCy = feetY });
            }
        }

        // one Expand edge → its ExecStep(s). Mirrors the retrace conversion: pillar-composite (dig-up), pillar, dig,
        // or frame edge. dig-up composite splits into alternating mine/pillar sub-steps the executor can drive.
        static List<ExecStep> EdgeToSteps(SSNode from, SSNode to, List<PhysicsSimulator.ControlInput> frames, bool pillar, List<(int,int)> dig)
        {
            // 挖/放/柱的 to 节点描述的是【改造后】的世界:StandCell 的合身吸附会拿还没改的砖去判它,把它relabel 回当前格
            //。那次翻转了挖掘方向(往东挖变成"往左挖到自己",第二次 (981,435) 循环)。这些用 RawCell,from 用真实的。
            var (tcx, tcy) = (dig != null || pillar) ? RawCell(to.Px, to.Py) : StandCell(to.Px, to.Py);
            var (fcx, fcy) = StandCell(from.Px, from.Py);
            var steps = new List<ExecStep>();
            if (pillar && dig != null)
                AppendDigUpSteps(steps, tcx, fcy, tcy, dig);
            else if (pillar)
                steps.Add(new ExecStep { Pillar = true, TargetCx = tcx, TargetCy = tcy, Frames = null });
            else if (dig != null)
            {
                MineDir d = to.HorizontalDig ?? (tcy > fcy ? MineDir.Down : tcx > fcx ? MineDir.Right : MineDir.Left);
                steps.Add(new ExecStep { Dig = true, DigDir = d, TargetCx = tcx, TargetCy = tcy, MineTiles = dig,
                    DigStandCx = d == MineDir.Down && tcx != fcx ? tcx : -1,
                    DigFootprint = d == MineDir.Down && to.ExactDigFooting ? Predicates.BodyCols(to.Px, PhysicsSimulator.PlayerW) : null });
            }
            else if (frames != null)
                steps.Add(new ExecStep { Pillar = false, TargetCx = tcx, TargetCy = tcy, Frames = TrimFrozenTail(frames), LandPx = to.Px, LandPy = to.Py });
            // 没帧、不挖、不是柱 = 长 bridge。这个组合本来不可能出现,拿它当标记不用把元组加宽一列。
            else
                steps.Add(new ExecStep { Bridge = true, TargetCx = tcx, TargetCy = tcy, Frames = null, LandPx = to.Px, LandPy = to.Py });
            return steps;
        }

        // 帧计划就是对下一段时间的位置预测,而计划可以预测出垃圾:BridgePlace 的"走到格心"在墙后根本到不了,
        // 于是循环朝墙按到 1200 帧引信,执行器忠实重放了 ~9s 的原地不动。预测位置不再变化的开环尾巴按定义是死重,砍掉只会更早交还闭环。
        const int FreezeTailMin = 20;   // only cut when the frozen run is clearly dead weight (>⅓s)
        const int FreezeTailKeep = 3;   // frames of the frozen run kept so the settle still registers
        static List<PhysicsSimulator.ControlInput> TrimFrozenTail(List<PhysicsSimulator.ControlInput> frames)
        {
            if (frames == null || frames.Count < FreezeTailMin) return frames;
            float ex = frames[frames.Count - 1].Px, ey = frames[frames.Count - 1].Py;
            int i = frames.Count - 1;
            while (i > 0 && MathF.Abs(frames[i - 1].Px - ex) < 0.01f && MathF.Abs(frames[i - 1].Py - ey) < 0.01f) i--;
            int keep = System.Math.Min(frames.Count, i + FreezeTailKeep);
            if (frames.Count - keep < FreezeTailMin) return frames;
            DiagLog.Write($"[ss-trim] frozen tail cut {frames.Count}→{keep} frames");
            return frames.GetRange(0, keep);
        }

        // chosen each time both executors are idle. Picks the candidate whose landing cell has the lowest maze cost.
        public static void TickBlocks()
        {
            RunPendingTest();
            PollReplan();
            TickSteps();
            if (!_greedyActive) return;
            if (IsActive || SkillExecutor.IsActive) return; // a step is running

            var p = Main.LocalPlayer;
            if (p == null || !p.active) { StopGreedy(); return; }
            // each step must start from rest on the ground: picking mid-air gives a wrong start state and the next
            // jump can't edge-trigger (controlJump never released). wait until landed and settled.
            if (p.velocity.Y != 0f) return;

            float gx = _greedyGoalWx * 16f + 8f, gy = (_greedyGoalWy + 1) * 16f;
            float ccx = p.position.X + p.width / 2f, cfy = p.position.Y + p.height;
            if (MathF.Abs(ccx - gx) <= GreedyGoalDistPx && MathF.Abs(cfy - gy) <= GreedyGoalDistPx)
            { DiagLog.Write("[ss-greedy] reached goal"); StopGreedy(); return; }

            var ph = PhysicsSimulator.Params.FromPlayer(p);
            int platformTile = -1;
            int platformSlot = NavCoordinator.FindPlatformSlot(p);
            if (platformSlot >= 0) platformTile = p.inventory[platformSlot].createTile;

            var cur = new SSNode { Px = p.position.X, Py = p.position.Y, Vx = p.velocity.X, Vy = 0f, Grounded = true };
            var (curCx, curCy) = StandCell(cur.Px, cur.Py);
            int curCost = _greedyCtx.DistField.TryGetValue((curCx, curCy), out int cc) ? cc : int.MaxValue;

            _greedyVisited.Add((curCx, curCy));

            _greedyCtx.JpNoSpot = _greedyCtx.JpNoLand = _greedyCtx.JpFellThrough = _greedyCtx.JpSlidOff = _greedyCtx.JpOk = 0;
            // 不回头:绝不踏上已访问格。在未访问的可达候选里挑场代价最低的。这逼着人走出局部极小的井
            // (封死口袋的低代价地板已经访问过 → 只能横向伸进新格,哪怕代价暂时上升)。全都访问过了才真是无处可去。
            List<PhysicsSimulator.ControlInput> chosen = null;
            int chosenCost = int.MaxValue, chosenFC = int.MaxValue;
            var cand = new System.Text.StringBuilder();
            int candN = 0;
            foreach (var (next, frames, _, _, _) in Expand(_greedyCtx, cur, ph, gx, gy, BuildHoldOptions(), platformTile, false))
            {
                if (frames == null) continue; // greedy can't drive the pillar macro; skip those edges
                var (ncx, ncy) = StandCell(next.Px, next.Py);
                bool inField = _greedyCtx.DistField.TryGetValue((ncx, ncy), out int ncost);
                bool plc = frames.Count > 0 && frames[frames.Count - 1].Place;
                if (candN++ < 16) cand.Append($" [{ncx},{ncy}{(plc ? "P" : "")}c{(inField ? ncost.ToString() : "∞")}f{frames.Count}]");
                if (!inField || _greedyVisited.Contains((ncx, ncy))) continue;
                if (ncost < chosenCost || (ncost == chosenCost && frames.Count < chosenFC))
                { chosenCost = ncost; chosen = frames; chosenFC = frames.Count; }
            }

            if (chosen == null)
            {
                DiagLog.Write($"[ss-greedy] stuck at ({curCx},{curCy}) cost={curCost} (no unvisited candidate) cands(n={candN}):{cand}");
                StopGreedy(); return;
            }

            DiagLog.Write($"[ss-greedy] step ({curCx},{curCy})cost={curCost} -> cost={chosenCost} frames={chosen.Count}");
            foreach (var fr in chosen) _greedyTrail.Add((fr.Px + PhysicsSimulator.PlayerW / 2f, fr.Py + PhysicsSimulator.PlayerH, fr.Jump));
            PathVisSystem.SetSSPath(new List<(float, float, bool)>(_greedyTrail), new List<(float, float)>(), gx, gy);
            _execFrames = chosen; _execIdx = 0;
            _execGoalWx = _greedyGoalWx; _execGoalWy = _greedyGoalWy;
            _replanCooldownLeft = 0; _replanCount = 0; _placeStall = 0;
        }

        // 沿缓存场的梯度下山走 ~LegSubgoalCells 格取一个子目标。这就是让每一段"和手动单点导航一样快"的原因:
        // A* 追的是【附近可达】的格(几十次展开就找到),而不是朝着远目标穷举。
        static (int gx, int gy) SubgoalToward(int sx, int sy, int finalWx, int finalWy, System.Threading.CancellationToken cancellation = default)
        {
            var field = MazeWand.GetField(finalWx, finalWy, cancellation);
            var cur = (x: sx, y: sy);
            if (!field.ContainsKey(cur)) return (finalWx, finalWy); // off-field → just aim at final, A* will partial
            var seen = new HashSet<(int, int)>();
            for (int step = 0; step < LegSubgoalCells; step++)
            {
                if (cur == (finalWx, finalWy)) break;
                if (System.Math.Abs(cur.x - finalWx) + System.Math.Abs(cur.y - finalWy) <= 8) return (finalWx, finalWy);
                if (!seen.Add(cur)) break;
                int bestD = field[cur]; var best = cur;
                foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                {
                    var n = (cur.x + dx, cur.y + dy);
                    if (field.TryGetValue(n, out int dn) && dn < bestD) { bestD = dn; best = n; }
                }
                if (best == cur) break;
                cur = best;
            }
            return cur;
        }

        // 块导航:把缓存场的梯度路径【一次性】切成 ~BlockCells 的块,每块当成普通单点导航跑(target==goal,盒场,h 精确)。
        // 这是"不可能卡死"的设计:每一块都恰好是那个已经很快的 navwand 场景。
        const int BlockCells = 70;
        static List<(int x, int y)> _blockQueue => BotState._blockQueue;
        static ref int _blockIdx => ref BotState._blockIdx;
        static ref bool _blockActive => ref BotState._blockActive;
        static ref int _blockGoalWx => ref BotState._blockGoalWx;
        static ref int _blockGoalWy => ref BotState._blockGoalWy;

        public static bool BlockNavActive => _blockActive;

        public static void BlockNavStart(int goalWx, int goalWy)
        {
            StopNav(); StopGreedy();
            _blockQueue.Clear(); _blockIdx = 0; _blockActive = false;
            _blockGoalWx = goalWx; _blockGoalWy = goalWy;
            var p = Main.LocalPlayer;
            if (p == null || !p.active) return;
            var (sx, sy) = StandCell(p.position.X, p.position.Y);
            var field = MazeWand.GetField(goalWx, goalWy);
            if (!field.ContainsKey((sx, sy))) { DiagLog.Write($"[block] start ({sx},{sy}) off field → abort"); Chatter.Say("[TerraBlind] start off nav field"); return; }

            // walk the gradient from start to goal, emitting a waypoint every BlockCells cells (and the final goal).
            var cur = (x: sx, y: sy);
            var seen = new HashSet<(int, int)>();
            int sinceCut = 0;
            for (int step = 0; step < 20000; step++)
            {
                if (cur == (goalWx, goalWy)) break;
                if (!seen.Add(cur)) break;
                int bestD = field[cur]; var best = cur;
                foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
                {
                    var n = (cur.x + dx, cur.y + dy);
                    if (field.TryGetValue(n, out int dn) && dn < bestD) { bestD = dn; best = n; }
                }
                if (best == cur) break;
                cur = best;
                // cut ≥BlockCells apart, but only on a standable cell ON the path. Air stretches extend the cut to the
                // next landable cell, never snap off-path (that floated 60 tiles up and A* pillared to it = freeze).
                sinceCut++;
                if (sinceCut >= BlockCells && Standable(cur.x, cur.y)) { _blockQueue.Add((cur.x, cur.y)); sinceCut = 0; }
            }
            if (_blockQueue.Count == 0 || _blockQueue[_blockQueue.Count - 1] != (goalWx, goalWy))
                _blockQueue.Add((goalWx, goalWy));
            _blockActive = true; _blockIdx = 0;
            DiagLog.Write($"[block] start=({sx},{sy}) goal=({goalWx},{goalWy}) blocks={_blockQueue.Count}");
            DispatchBlock();
        }

        public static void BlockNavStop()
        {
            _blockActive = false; _blockQueue.Clear(); _blockIdx = 0;
            StopNav();
            DiagLog.Write("[block] stop");
        }

        static void DispatchBlock()
        {
            if (_blockIdx >= _blockQueue.Count) { _blockActive = false; DiagLog.Write("[block] all blocks done"); return; }
            var (bx, by) = _blockQueue[_blockIdx];
            DiagLog.Write($"[block] leg {_blockIdx + 1}/{_blockQueue.Count} → ({bx},{by})");
            ExecuteAsync(bx, by);   // off-thread Plan; each leg's A* no longer stutters the main thread
        }

        // per-frame driver: when the current block's single-point nav finishes, advance to the next block.
        public static void BlockNavTick()
        {
            if (!_blockActive) return;
            if (ExecRunning) return;        // current block still navigating
            if (ExecDone)
            {
                _blockIdx++;
                if (_blockIdx >= _blockQueue.Count) { _blockActive = false; DiagLog.Write("[block] reached goal"); Chatter.Say("[TerraBlind] block nav done"); return; }
                DispatchBlock();
            }
            else
            {
                // block failed (unreachable/etc.) → stop the whole run
                DiagLog.Write($"[block] leg {_blockIdx + 1} failed ({ExecFailCode}) → stop");
                _blockActive = false;
            }
        }

        // rolling=false(navwand 单点):用快速盒场一次直达目标。原本就快的近距离导航,不走大缓存场也不走分段循环。
        // rolling=true(长路线):大缓存罗盘 + 子目标分段 + lookahead。
        public static SSResult Execute(int goalWx, int goalWy, bool rolling = false)
        {
            StopGreedy(); StopSteps();
            _execDone = false; _execFailCode = null;
            _rolling = rolling; _rollFinalWx = goalWx; _rollFinalWy = goalWy;
            _rollPrevDist = float.MaxValue; _rollStuckLegs = 0;
            _rollBgResult = null;
            var pStart = Main.LocalPlayer;
            var (rsx, rsy) = StandCell(pStart.position.X, pStart.position.Y);
            DiagLog.StartRun($"{rsx}_{rsy}__{goalWx}_{goalWy}");
            DiagLog.Write($"[run] ss_exec start=({rsx},{rsy}) goal=({goalWx},{goalWy}) rolling={rolling}");

            SSResult res;
            int targetWx, targetWy;
            if (rolling)
            {
                var (sgx, sgy) = SubgoalToward(rsx, rsy, goalWx, goalWy);
                res = Plan(sgx, sgy, null, goalWx, goalWy);
                targetWx = sgx; targetWy = sgy;
            }
            else
            {
                res = Plan(goalWx, goalWy);   // one-shot, box field
                targetWx = goalWx; targetWy = goalWy;
            }
            ExecDispatch(res, targetWx, targetWy, goalWx, goalWy, rolling);
            return res;
        }

        // Main-thread dispatch tail shared by sync Execute and async ExecuteAsync. Visualize + StartSteps touch
        // Main rendering/input, so this must run on the main thread; only Plan (above / in the bg task) is heavy.
        static void ExecDispatch(SSResult res, int targetWx, int targetWy, int goalWx, int goalWy, bool rolling)
        {
            _recedingEdge = false;
            _lastExecResult = res;
            Visualize(res, targetWx, targetWy);
            DiagLog.Write($"[ss-plan] target=({targetWx},{targetWy}) final=({goalWx},{goalWy}) found={res.Found} partial={res.Partial} exp={res.Expansions} ms={res.Millis:0.#} steps={res.Steps.Count}");
            if (!res.Found && !res.Partial || res.Steps.Count == 0)
            {
                _rolling = false;
                _execFailCode = "unreachable";
                StopSteps();
                return;
            }
            _rollPrevDist = MathF.Abs(res.BestDx) + MathF.Abs(res.BestDy);
            _finalGoalWx = res.GoalWx; _finalGoalWy = res.GoalWy;  // true destination; replan aims here, never a step target
            _execGoalWx = res.GoalWx; _execGoalWy = res.GoalWy;
            _replanCooldownLeft = 0;
            _replanCount = 0;
            _placeStall = 0;
            _rescueCooldownLeft = 0;
            _stuckFrames = 0;
            _lastReal.Valid = false;
            StartSteps(res.Steps);   // edge-by-edge: frame replay + pillar macro
            if (rolling) LaunchRollLookahead(res);   // background-plan the next leg while this one walks
        }

        // Async Execute: run the heavy Plan (BuildField + A*) on a bg thread so a slow plan never stutters the game.
        // The result is stashed and ExecDispatch runs on the main thread via PollAsyncExec. Non-rolling (navwand) only.
        static SSResult _asyncRes { get => BotState._asyncRes; set => BotState._asyncRes = value; }
        static bool _asyncPending { get => BotState._asyncPending; set => BotState._asyncPending = value; }
        static ref int _asyncGoalWx => ref BotState._asyncGoalWx;
        static ref int _asyncGoalWy => ref BotState._asyncGoalWy;
        static ref int _asyncSeq => ref BotState._asyncSeq;
        public static void ExecuteAsync(int goalWx, int goalWy)
        {
            if (!AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.All, delegated: true))
            { _execFailCode = "agent_navigation_forbidden"; StopNav(); return; }
            StopGreedy(); StopSteps();
            _execDone = false; _execFailCode = null;
            _rolling = false; _rollFinalWx = goalWx; _rollFinalWy = goalWy;
            _asyncGoalWx = goalWx; _asyncGoalWy = goalWy;
            int seq = ++_asyncSeq;
            _asyncRes = null; _asyncPending = true; _asyncExecMode = true;
            var (rsx, rsy) = StandCell(Main.LocalPlayer.position.X, Main.LocalPlayer.position.Y);
            DiagLog.StartRun($"{rsx}_{rsy}__{goalWx}_{goalWy}");
            DiagLog.Write($"[run] ss_exec_async start=({rsx},{rsy}) goal=({goalWx},{goalWy})");
            WorldNavigationWork.Run(cancellation =>
            {
                try { var r = PlanWithCancellation(cancellation, goalWx, goalWy); if (seq == _asyncSeq) _asyncRes = r; }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (System.Exception e) { DiagLog.Write($"[ss-async] EXC {e.Message}"); if (seq == _asyncSeq) { _asyncRes = null; _asyncPending = false; } }
            });
        }

        // preview-only async: same bg Plan, but main-thread tail just Visualizes (no StartSteps). _asyncExec
        // distinguishes the two so PollAsyncExec knows whether to run the leg or only draw it.
        static ref bool _asyncExecMode => ref BotState._asyncExecMode;
        public static void PlanAsync(int goalWx, int goalWy)
        {
            int seq = ++_asyncSeq;
            _asyncGoalWx = goalWx; _asyncGoalWy = goalWy;
            _asyncRes = null; _asyncPending = true; _asyncExecMode = false;
            var (rsx, rsy) = StandCell(Main.LocalPlayer.position.X, Main.LocalPlayer.position.Y);
            DiagLog.StartRun($"preview_{rsx}_{rsy}__{goalWx}_{goalWy}");   // own run file so "latest left-click log" is unique
            WorldNavigationWork.Run(cancellation =>
            {
                try { var r = PlanWithCancellation(cancellation, goalWx, goalWy); if (seq == _asyncSeq) _asyncRes = r; }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (System.Exception e) { DiagLog.Write($"[ss-async] preview EXC {e.Message}"); if (seq == _asyncSeq) { _asyncRes = null; _asyncPending = false; } }
            });
        }

        // main thread: when the bg plan lands, dispatch it (Visualize + StartSteps), or just Visualize for preview.
        public static void PollAsyncExec()
        {
            if (!_asyncPending) return;
            var r = _asyncRes;
            if (r == null) return;
            _asyncPending = false; _asyncRes = null;
            if (_asyncExecMode)
                ExecDispatch(r, _asyncGoalWx, _asyncGoalWy, _asyncGoalWx, _asyncGoalWy, false);
            else
                Visualize(r, _asyncGoalWx, _asyncGoalWy);
        }

        // 滚动:一个部分段刚跑完。到最终目标就收工,否则从真实位置朝【真正的终点】规划下一段(复用缓存罗盘)。
        // 连续几段都没缩短距离(局部极小)就放弃。
        static bool RollNextLeg(Player p)
        {
            float gx = _rollFinalWx * 16f + 8f, gy = (_rollFinalWy + 1) * 16f;
            float ccx = p.position.X + p.width / 2f, cfy = p.position.Y + p.height;
            float dist = MathF.Abs(ccx - gx) + MathF.Abs(cfy - gy);
            if (dist <= GreedyGoalDistPx) { DiagLog.Write($"[ss-roll] reached final goal ({_rollFinalWx},{_rollFinalWy})"); _rolling = false; return false; }

            // GUARDRAIL: the cached field only covers a box around the goal. If the player has drifted/run outside it
            // (no field value at the current cell) we can't steer, stop instead of rebuilding a giant field or guessing.
            var fcell = StandCell(p.position.X, p.position.Y);
            if (!MazeWand.GetField(_rollFinalWx, _rollFinalWy).ContainsKey(fcell))
            {
                DiagLog.Write($"[ss-roll] off-field at {fcell} → stop (player left the cached field box)");
                Chatter.Say("[TerraBlind] left nav field — stopped");
                _execFailCode = "off_field"; _rolling = false; return false;
            }

            // progress check: did the leg we just finished close the gap? if not for too many legs, we're stuck.
            if (_rollPrevDist - dist < RollProgressPx)
            {
                _rollStuckLegs++;
                if (_rollStuckLegs >= RollMaxStuckLegs)
                {
                    DiagLog.Write($"[ss-roll] stuck {_rollStuckLegs} legs at dist={dist:0.#} → give up");
                    _execFailCode = "roll_stuck"; _rolling = false; return false;
                }
            }
            else _rollStuckLegs = 0;
            _rollPrevDist = dist;

            // LOOKAHEAD HIT: the bg task already planned this leg from the predicted landing; if the real landing
            // matches, dispatch it with realign (zero synchronous Plan). Otherwise fall through and plan fresh.
            var cached = _rollBgResult; _rollBgResult = null;
            var (rcx, rcy) = StandCell(p.position.X, p.position.Y);
            if (cached != null && (cached.Found || cached.Partial) && cached.Steps.Count > 0
                && System.Math.Abs(rcx - _rollBgFromCx) <= RollLandMatchTol && System.Math.Abs(rcy - _rollBgFromCy) <= RollLandMatchTol)
            {
                DiagLog.Write($"[ss-roll] HIT cached leg → ({cached.GoalWx},{cached.GoalWy}) dist={dist:0.#}");
                DispatchPlan(cached);
                LaunchRollLookahead(cached);
                return true;
            }

            var (sgx, sgy) = SubgoalToward(rcx, rcy, _rollFinalWx, _rollFinalWy);
            var res = Plan(sgx, sgy, null, _rollFinalWx, _rollFinalWy);
            DiagLog.Write($"[ss-roll] next leg subgoal=({sgx},{sgy}) found={res.Found} partial={res.Partial} steps={res.Steps.Count} dist={dist:0.#} stuck={_rollStuckLegs}");
            if ((!res.Found && !res.Partial) || res.Steps.Count == 0) { _execFailCode = "roll_noplan"; _rolling = false; return false; }
            DispatchLeg(res);
            LaunchRollLookahead(res);
            return true;
        }

        // shared dispatch tail for a rolling leg planned synchronously (vs DispatchPlan which realigns a cached one).
        static void DispatchLeg(SSResult res)
        {
            _lastExecResult = res;
            Visualize(res, res.GoalWx, res.GoalWy);
            _finalGoalWx = res.GoalWx; _finalGoalWy = res.GoalWy;
            _execGoalWx = res.GoalWx; _execGoalWy = res.GoalWy;
            _replanCooldownLeft = 0; _replanCount = 0; _placeStall = 0; _rescueCooldownLeft = 0; _stuckFrames = 0;
            _lastReal.Valid = false;
            StartSteps(res.Steps);
        }

        // Kick off ONE bg task that plans the NEXT leg from THIS leg's predicted landing, toward the next subgoal.
        // Result cached for RollNextLeg to pick up on arrival. Exceptions swallowed = treated as "no cache".
        static void LaunchRollLookahead(SSResult curLeg)
        {
            _rollBgResult = null;
            var (px, py, vx) = RollPredictedLanding(curLeg);
            int fromCx = curLeg.GoalWx, fromCy = curLeg.GoalWy;
            int finalWx = _rollFinalWx, finalWy = _rollFinalWy;
            _rollBgFromCx = fromCx; _rollBgFromCy = fromCy;
            _rollBgTask = WorldNavigationWork.Run(cancellation =>
            {
                try
                {
                    var (sgx, sgy) = SubgoalToward(fromCx, fromCy, finalWx, finalWy, cancellation);
                    var r = PlanWithCancellation(cancellation, sgx, sgy, (px, py, vx), finalWx, finalWy);
                    _rollBgResult = r;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (System.Exception e) { DiagLog.Write($"[ss-roll] bg EXC {e.Message}"); _rollBgResult = null; }
            });
        }

        static (float px, float py, float vx) RollPredictedLanding(SSResult res)
        {
            for (int i = res.Steps.Count - 1; i >= 0; i--)
            {
                var f = res.Steps[i].Frames;
                if (f != null && f.Count > 0) { var last = f[f.Count - 1]; return (last.Px, last.Py, last.Vx); }
            }
            float px = res.GoalWx * 16f + 8f - PhysicsSimulator.PlayerW / 2f;
            float py = (res.GoalWy + 1) * 16f - PhysicsSimulator.PlayerH;
            return (px, py, 0f);
        }

        // 用【人真正站的像素】重跑放置边,确认还落得上去。
        //
        // 规划时边是从某个具体像素模拟出来的,派发时人在另一个像素。走路边差几px无所谓(走到哪算哪),
        // 跳放边不行:落点是一块 16px 宽的平台,起点偏 5px 落点就偏 5px,擦过边缘就是自由落体。
        // 原来的做法是把帧的位置整体平移,物理【没有】重跑。那等于假装偏差不存在。
        //
        // 重跑之后落点还在同一格就放行(顺便把帧换成真实弹道);落不上去就不派发,交回上层重规划。
        // 验不过一次记多少分。要够大才压得过它原本的优势,但别大到永久拉黑。DecayMiss 每周期在衰减
        const float ResimMissPenalty = 200f;

        static bool ReSimPlaceSteps(SSResult res, Player p)
        {
            if (res.Steps == null || p == null) return true;
            // 起点就是规划时那个像素 → 帧本来就有效,不用验。
            // 这条必须在最前面:重跑一遍【不等于】SimulateSegment。那个函数有走满步幅就停、
            // 撞墙就停、落地后追加刹车帧等一堆终止逻辑,照抄一份必然对不齐。
            // 实测 26 次拦截,起点全是 33262.8 对 33262.8,差值为零,却因为我这份重跑跑出低 1-5 行的落点,
            // 把 26 条完全有效的边全否了,人钉在原地反复重规划。
            if (MathF.Abs(p.position.X - res.StartPx) < 0.01f && MathF.Abs(p.position.Y - res.StartPy) < 0.01f)
                return true;
            if (res.NativeVerified) return false;
            var ph = PhysicsSimulator.Params.FromPlayer(p);
            for (int si = 0; si < res.Steps.Count; si++)
            {
                var st = res.Steps[si];
                if (st.Frames == null || st.Frames.Count == 0) continue;
                bool hasPlace = false;
                foreach (var f in st.Frames) if (f.Place) { hasPlace = true; break; }
                if (!hasPlace) continue;                 // 只有放置边对起点像素敏感
                if (si > 0) break;                       // 只重验第一条:后面那些的起点本来就是预测值
                if (!st.Frames[0].Jump && st.Frames.Exists(frame => frame.Jump)) return false;

                // 【调同一个函数】,不自己再跑一遍循环。SimulateSegment 有走满步幅就停、撞墙就停、
                // 落地后滑一帧、AppendBrake 追加刹车等一整套终止逻辑。照抄必然对不齐,
                // 上一版就是这么把 26 条有效边全否掉的。dir/hold 从帧里还原。
                // 【只在第一次记原始值】。下面会改写 Frames,再从改写后的帧里数 Jump
                // 就一次比一次短(54→24→11),弹道越缩越小而落点检查照样过
                if (st.JumpHold < 0)
                {
                    st.MoveDir = st.Frames[0].Right ? 1 : st.Frames[0].Left ? -1 : 0;
                    int h0 = 0;
                    while (h0 < st.Frames.Count && st.Frames[h0].Jump) h0++;
                    st.JumpHold = h0;
                }
                int dir = st.MoveDir, hold = st.JumpHold;
                var from = new SSNode
                {
                    Px = p.position.X, Py = p.position.Y,
                    Vx = p.velocity.X, Vy = p.velocity.Y, Grounded = true,
                };
                var re = SimulateSegment(from, dir, hold, ph);
                if (re == null)
                {
                    DiagLog.Write($"[ss-resim] 真实起点跑不出这条边 dir={dir} hold={hold}");
                    return false;
                }
                var (lcx, lcy) = StandCell(re.Value.node.Px, re.Value.node.Py);
                if (lcx != st.TargetCx || lcy != st.TargetCy)
                {
                    DiagLog.Write($"[ss-resim] 落点变了:计划({st.TargetCx},{st.TargetCy}) 真实起点跑出来({lcx},{lcy}) "
                        + $"起点=({p.position.X:0.#},{p.position.Y:0.#}) 规划起点=({res.StartPx:0.#},{res.StartPy:0.#})");
                    return false;
                }
                // 放置帧要重新标。弹道变了,原来那一帧未必还够得着
                int pcx = 0, pcy = 0; bool found = false;
                foreach (var f in st.Frames) if (f.Place) { pcx = f.PlaceCx; pcy = f.PlaceCy; found = true; break; }
                if (found && !MarkPlaceFrame(re.Value.frames, pcx, pcy))
                {
                    DiagLog.Write($"[ss-resim] 新弹道上够不到放置格({pcx},{pcy})");
                    return false;
                }
                st.Frames.Clear();
                st.Frames.AddRange(re.Value.frames);
                st.LandPx = re.Value.node.Px; st.LandPy = re.Value.node.Py;
                res.StartPx = p.position.X; res.StartPy = p.position.Y;
                break;
            }
            return true;
        }

        // 派发一个早先算好的计划(lookahead 在上一段执行时后台算的)。和 Execute 尾部相同但跳过规划。调用方已经验证过真实位置匹配。
        public static void DispatchPlan(SSResult res)
            => DispatchPlan(res, recedingEdge: false);

        internal static void DispatchRecedingEdge(SSResult res)
            => DispatchPlan(res, recedingEdge: true);

        static void DispatchPlan(SSResult res, bool recedingEdge)
        {
            _recedingEdge = recedingEdge;
            // 【入口无条件打一条】。贪心选中的 bridge/place/dig 边派发之后什么都没发生
            // 桥没铺、平台没放、镐没挥,而 [ss-steps]/[mine] 一条日志都没有。
            // 断在 DispatchPlan 到执行器之间,推了三次都推错(BridgeBuilder/TickSteps/MineCoordinator),
            // 所以在这儿把 Steps 的真实内容打出来,别再猜
            {
                var sb0 = new System.Text.StringBuilder($"[ss-dispatch] in steps={(res?.Steps?.Count ?? -1)} exec={(res?.ExecFrames?.Count ?? -1)} goal=({res?.GoalWx},{res?.GoalWy})");
                if (res?.Steps != null)
                    foreach (var st0 in res.Steps)
                        sb0.Append($" | {EdgeKind(st0)}→({st0.TargetCx},{st0.TargetCy}) frames={(st0.Frames?.Count ?? -1)} mine={(st0.MineTiles?.Count ?? -1)}");
                DiagLog.Write(sb0.ToString());
            }
            StopGreedy(); StopSteps();
            _execDone = false; _execFailCode = null;
            var pStart = Main.LocalPlayer;

            // 放置边(跳放)必须用【真实起点】重跑物理,不能只平移帧。
            // 落点是一块 1 格宽(16px)的平台,起点差 5px 弹道就偏 5px,人擦着边缘落空。实测
            // 同一条 (2080,178)→(2082,177) 跳放边,起点 33282.4 时落点只差 1.3px,
            // 起点 33287.7(差 5.3px)时人直接掉了 109 格。
            // 下面那句"Place 的格坐标是格对齐的,亚格平移不影响"是错的:格坐标确实不用改,
            // 但【能不能落上去】完全取决于那几个像素。
            if (!ReSimPlaceSteps(res, pStart))
            {
                // 只是不派发的话,下一周期从同一个位置会再选中同一条边,再验不过。原地死循环。
                // 记一笔失配,让选边自己偏向别的候选(这就是 _miss 存在的意义,不用另造黑名单)。
                var (fx, fy) = StandCell(pStart.position.X, pStart.position.Y);
                PenalizeEdges(new[] { (fx, fy, res.GoalWx, res.GoalWy) }, ResimMissPenalty);
                DiagLog.Write($"[ss-resim] 真实起点跑不出这条放置边 ({fx},{fy})→({res.GoalWx},{res.GoalWy}) → 记失配,交回重规划");
                _execFailCode = "resim_fail";
                StopSteps();
                return;
            }

            // 重对齐:计划是从上一段的【预测】落点算的,真人差几像素。开环重放会把整段平移那个差值(恒定 dPy=-8 的接缝)。
            // 把每帧的绝对位置整体平移到人真正所在处。速度与位置无关(不动)。
            float offX = pStart.position.X - res.StartPx;
            float offY = pStart.position.Y - res.StartPy;
            if (res.Steps != null && (MathF.Abs(offX) > 0.01f || MathF.Abs(offY) > 0.01f))
            {
                foreach (var st in res.Steps)
                {
                    if (st.Frames == null) continue;
                    for (int i = 0; i < st.Frames.Count; i++)
                    {
                        var fr = st.Frames[i];
                        fr.Px += offX; fr.Py += offY;
                        st.Frames[i] = fr;
                    }
                }
                DiagLog.Write($"[ss-realign] lookahead leg shifted by ({offX:0.##},{offY:0.##}) to match real start");
            }
            _lastExecResult = res;
            var (rsx, rsy) = StandCell(pStart.position.X, pStart.position.Y);
            DiagLog.StartRun($"{rsx}_{rsy}__{res.GoalWx}_{res.GoalWy}");
            DiagLog.Write($"[run] ss_exec(lookahead) start=({rsx},{rsy}) goal=({res.GoalWx},{res.GoalWy}) steps={res.Steps.Count}");
            Visualize(res, res.GoalWx, res.GoalWy);
            _finalGoalWx = res.GoalWx; _finalGoalWy = res.GoalWy;
            _execGoalWx = res.GoalWx; _execGoalWy = res.GoalWy;
            _replanCooldownLeft = 0;
            _replanCount = 0;
            _placeStall = 0;
            _rescueCooldownLeft = 0;
            _stuckFrames = 0;
            _lastReal.Valid = false;
            StartSteps(res.Steps);
        }

        // 容差只包含标签/地形量化:StandCell 取整(±1)加上执行中途挖掘让落点最多陷进未挖岩石 2 行。
        // 超过 2 行就是【另一个地方】,不是本段的落点 → 判这段失败(便宜:重选一次)而不是去追一个被传送的目标(灾难:126 格俯冲)。
        const int ReplanGoalSnapCap = 2;

        static SSResult _replanRes { get => BotState._replanRes; set => BotState._replanRes = value; }
        static bool _replanPending { get => BotState._replanPending; set => BotState._replanPending = value; }
        static ref int _replanSeq => ref BotState._replanSeq;
        static ref string _replanReason => ref BotState._replanReason;

        // 后台重规划:停执行(人刹住站一会儿),在别的线程算修正,好了再派发。偏离的那一刻旧计划就失效了,
        // 等几帧比同步 Plan 冻住整个游戏强。
        static bool Replan(string reason)
        {
            if (_replanPending) return true;   // a replan is already cooking; keep waiting
            if (_recedingEdge && RecedingNav.Active)
            {
                _execFailCode = "local_edge_" + reason;
                DiagLog.Write($"[ss-edge-reselect] reason={reason} goal=({_finalGoalWx},{_finalGoalWy})");
                LegacyMovementLookahead.Reset();
                StopExec(); StopSteps(); DiagLog.EndRun();
                return true;
            }
            if (_replanCount >= MaxReplans) { DiagLog.Write("[ss-replan] max replans hit → stop"); _execFailCode = "replan_storm"; return false; }
            _replanCount++;
            _replanReason = reason;
            var p = Main.LocalPlayer;
            float sx = p.position.X, sy = p.position.Y;   // snapshot; player brakes to rest while we plan
            bool rolling = _rolling;
            int finalWx = _finalGoalWx, finalWy = _finalGoalWy;
            int rollWx = _rollFinalWx, rollWy = _rollFinalWy;
            StopExec(); StopSteps();
            _replanPending = true; _replanRes = null;
            int seq = ++_replanSeq;
            WorldNavigationWork.Run(cancellation =>
            {
                try
                {
                    _silentPath = true;
                    SSResult res;
                    if (rolling)
                    {
                        var (rcx, rcy) = StandCell(sx, sy);
                        var (sgx, sgy) = SubgoalToward(rcx, rcy, rollWx, rollWy, cancellation);
                        res = PlanWithCancellation(cancellation, sgx, sgy, (sx, sy, 0f), rollWx, rollWy);
                    }
                    else res = PlanWithCancellation(cancellation, finalWx, finalWy, (sx, sy, 0f), goalSnapCap: ReplanGoalSnapCap);
                    if (seq == _replanSeq) _replanRes = res;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (System.Exception e) { DiagLog.Write($"[ss-replan] bg EXC {e.Message}"); if (seq == _replanSeq) { _replanRes = null; _replanPending = false; } }
                finally { _silentPath = false; }
            });
            return true;
        }

        // main thread: dispatch the background replan when it lands.
        static void PollReplan()
        {
            if (!_replanPending) return;
            var res = _replanRes;
            if (res == null) return;
            _replanPending = false; _replanRes = null;
            Visualize(res, _finalGoalWx, _finalGoalWy);
            DiagLog.Write($"[ss-replan] reason={_replanReason} #{_replanCount} goal=({_finalGoalWx},{_finalGoalWy}) found={res.Found} exp={res.Expansions} ms={res.Millis:0.#} steps={res.Steps.Count}");
            // found + zero steps = already AT the goal (drift fired right as we arrived). Not a failure, mark done so
            // block-nav advances to the next leg instead of aborting the whole run.
            if (res.Found && res.Steps.Count == 0) { _execDone = true; return; }
            if ((!res.Found && !res.Partial) || res.Steps.Count == 0) { _execFailCode = "replan_noplan"; return; }
            _replanCooldownLeft = ReplanCooldown;
            _placeStall = 0;
            StartSteps(res.Steps);
        }

        // 闭环走路驱动:朝目标列按键直到身体中心到达,然后【不刹车】结束,让助跑速度带进下一条边(跳跃需要)。
        // 自我纠正:每帧都瞄真实目标,起点错了只是多走几步少走几步,不会整条边平移。
        const float WalkArrivePx = 4f;
        static void WalkTick()
        {
            var p = Main.LocalPlayer;
            if (p == null || !p.active) { _walkActive = false; return; }
            float targetX = _walkTargetCx * 16f + 8f;
            float dx = targetX - p.Center.X;
            if (_walkDir > 0 ? dx <= WalkArrivePx : dx >= -WalkArrivePx) { _walkActive = false; return; }  // arrived, no brake
            if (_walkDir > 0) p.controlRight = true; else p.controlLeft = true;
        }

        // 空中自救:像人往脚下拍一块平台一样,放一块止住,落地后再重规划。
        // 脚下【两】格。人 42px,vy 可达 10/帧,放在脚下一格会被一帧穿过去。
        internal static bool ExtendSupport(Player p, NavigationHazards.Trap[] traps)
        {
            if (PreserveTerrain || p.controlUseItem || !PlacementInputReady(p)
                || !AgentTools.ControlAllows(ControlBehavior.Placement,ControlChannels.ItemUse,delegated:true)
                || NavCoordinator.PlatformInventorySlot(p)<0) return false;
            var (left,right)=Predicates.BodyCols(p.position.X,p.width);
            int foot=(int)Math.Ceiling(p.Bottom.Y/16);
            for (int y=foot;y<=foot+5;y++)
            for (int x=left;x<=right;x++)
            {
                if (Predicates.IsGround(x,y)) return false;
                if (!CanPlaceRealUncached(x,y) || !Reach.CanPlace(p,x,y)
                    || AgentTools.Control.ForbiddenAt(ControlBehavior.Placement,x,y)
                    || traps!=null && !NavigationHazards.EditSafe(traps,x,y)) continue;
                if (!EmitPlace(p,x,y)) return false;
                DiagLog.Write($"[shaft-support] feet={p.Bottom/16} target=({x},{y})");
                return true;
            }
            return false;
        }

        internal static bool TryCatchPlatform(Player p, NavigationHazards.Trap[] traps, out Point target, int carry=0)
        {
            target=default;
            if (PreserveTerrain || p.gravDir!=1 || p.controlUseItem || p.wet || !PlacementInputReady(p)
                || !AgentTools.ControlAllows(ControlBehavior.Placement, ControlChannels.ItemUse, delegated:true)
                || NavCoordinator.PlatformInventorySlot(p)<0) return false;
            float vx=p.velocity.X, vy=p.velocity.Y;
            var foot=p.Bottom;
            for (int t=1;t<=(carry==0 ? 18 : 9);t++)
            {
                if (carry==0) vx-=Math.Clamp(vx,-p.runSlowdown,p.runSlowdown);
                else vx=carry*Math.Min(p.maxRunSpeed,Math.Abs(vx)+p.runAcceleration);
                vy=Math.Min(p.maxFallSpeed,vy+p.gravity);
                float previous=foot.Y;
                foot+=new Vector2(vx,vy);
                int row=(int)(foot.Y/16);
                var at=p.position+foot-p.Bottom;
                if (!VanillaContactRegion.SafeBody(at,p.width,p.height)
                    || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,at.X/16,at.Y/16,p.width/16f,p.height/16f)
                    || traps!=null && !NavigationHazards.BodySafe(traps,p.position,at,p.width,p.height)) return false;
                if (t<3 || previous>=row*16) continue;
                int center = (int)(foot.X / 16);
                int side = Math.Sign(foot.X - center * 16 - 8);
                for (int i = 0; i <= 1; i++)
                {
                    int x = center + i * side;
                    if (i != 0 && (side == 0 || vx != 0
                        || Math.Min(at.X + p.width, x * 16 + 16) - Math.Max(at.X, x * 16) < 4)) break;
                    if (!CanPlaceRealUncached(x,row) || !Reach.CanPlace(p,x,row)
                        || traps!=null && (!NavigationHazards.EditSafe(traps,x,row)
                            || carry!=0 && !NavigationHazards.CoastSafe(traps,at,vx,p.width,p.height))
                        || AgentTools.Control.ForbiddenAt(ControlBehavior.Placement,x,row)
                        || FallSafety.LandingDamage(p,new Vector2(at.X,row*16-p.height),p.fallStart)>0) continue;
                    if (!EmitPlace(p,x,row)) return false;
                    target=new Point(x,row);
                    DiagLog.Write($"[mpc-catch] place={target} feet={p.Bottom/16} speed={p.velocity} eta={t} side={i}");
                    return true;
                }
            }
            return false;
        }

        static bool TryPlungeRescue(Player p, string why)
        {
            // 【贪心也要救】:别处排除贪心是因为那些是决策,而空中自救是保命 --
            // 自由落体时贪心只能选边,造不出落脚点(现场:眼看着人从 1023 掉到 1076)
            if (_rescueCooldownLeft != 0) return false;
            int fcx = (int)((p.position.X + PhysicsSimulator.PlayerW / 2f) / 16f);
            int feetCy = (int)((p.position.Y + PhysicsSimulator.PlayerH) / 16f);
            int fcy = feetCy + 2;
            if (p.gravDir==1 && p.velocity.Y>0 && !p.wet && !p.mount.Active)
            {
                var foot=p.Bottom;
                var speed=p.velocity;
                for (int i=0;i<18 && foot.Y<fcy*16;i++)
                {
                    float drag=p.runSlowdown*.5f;
                    speed.X-=Math.Clamp(speed.X,-drag,drag);
                    speed.Y=Math.Min(p.maxFallSpeed,speed.Y+p.gravity);
                    foot+=speed;
                }
                int predicted=(int)(foot.X/16);
                if (predicted!=fcx && CanPlaceRealUncached(predicted,fcy) && Reach.CanPlace(p,predicted,fcy)
                    && !AgentTools.Control.ForbiddenAt(ControlBehavior.Placement,predicted,fcy)
                    && (RecedingNav.HazardSnapshot is not {} traps || NavigationHazards.EditSafe(traps,predicted,fcy)))
                {
                    DiagLog.Write($"[plunge-drift] feet={p.Bottom/16} speed={p.velocity} target=({predicted},{fcy})");
                    fcx=predicted;
                }
            }
            if (p.gravDir==1)
            {
                int damage=FallSafety.LandingDamage(p,new Vector2(p.position.X,fcy*16-p.height),p.fallStart);
                if (damage>=p.statLife && damage>0)
                {
                    DiagLog.Write($"[impact-veto] feet={p.Bottom/16} fall={p.fallStart} damage={damage} hp={p.statLife} extra={p.AnyExtraJumpUsable()}");
                    return false;
                }
            }
            if (!CanPlaceReal(fcx, fcy))
            { DiagLog.Write($"[ss-rescue] 想拍砖止住但({fcx},{fcy})放不了 vy={p.velocity.Y:0.#} 脚{feetCy}"); return false; }
            if (!EmitPlace(p, fcx, fcy)) return false;
            DiagLog.Write($"[ss-rescue] plunge {why} realVy={p.velocity.Y:0.#} feet={feetCy} → place ({fcx},{fcy})");
            _rescueCooldownLeft = RescueCooldown;
            return true;
        }

        // 计划管不到的自由落体也要有人看着:救援原先整段住在帧重放里,而 jumpPlace 放完平台帧就用尽了
        // 人没落上去就一路掉到底 (3186,502) 掉了 18 格无人过问。走闭环/无计划时同样是盲区。
        static void WatchUnplannedFall(int? expectedFloor = null)
        {
            var p = Main.LocalPlayer;
            if (p == null || !p.active || !RecedingNav.Active) return;
            if (_rescueCooldownLeft > 0) _rescueCooldownLeft--;
            // 只在【已经掉得比一跳还深】时才拍砖:走路边故意从台阶上迈下去是正常的,不该拦。
            _fallFrames = p.velocity.Y > RescueFallVy ? _fallFrames + 1 : 0;
            if (expectedFloor.HasValue)
            {
                float below = p.Bottom.Y - expectedFloor.Value * 16f;
                if (_fallFrames == UnplannedFallFrames)
                    DiagLog.Write($"[ss-rescue] landing wait feet={p.Bottom / 16f} belowPx={below:0.#} vy={p.velocity.Y:0.#}");
                if (_fallFrames < UnplannedFallFrames || below <= PlungeBelowPx || PreserveTerrain
                    || !AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.All, delegated: true)
                    || !AgentTools.ControlAllows(ControlBehavior.Placement, ControlChannels.ItemUse, delegated: true)) return;
            }
            if (_fallFrames >= UnplannedFallFrames) TryPlungeRescue(p, $"unplanned {_fallFrames}f");
        }
        static ref int _fallFrames => ref BotState._fallFrames;
        const int UnplannedFallFrames = 14;   // ~14 帧自由落体 ≈ 4 格,超过一次跳跃的正常落差

        internal static bool NativeReplayMatches(Player player)
        {
            if (_lastExecResult?.NativeVerified != true || _execFrames == null
                || _execIdx < 1 || _execIdx >= _execFrames.Count) return false;
            var previous = _execFrames[_execIdx - 1];
            return MathF.Abs(player.position.X - previous.Px) <= 2f
                && MathF.Abs(player.position.Y - previous.Py) <= 2f
                && MathF.Abs(player.velocity.X - previous.Vx) <= 0.1f
                && MathF.Abs(player.velocity.Y - previous.Vy) <= 0.1f;
        }

        public static void ApplyControls()
        {
            if (!AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.All, delegated: true))
            { _execFailCode = "agent_navigation_forbidden"; StopNav(); return; }
            if (_walkActive) { WatchUnplannedFall(); WalkTick(); return; }
            if (_execFrames == null) { WatchUnplannedFall(); return; }
            var p = Main.LocalPlayer;
            if (p == null || !p.active) { StopExec(); return; }
            if (_lastExecResult?.KeepSubmerged == true && CanSuppressFlotation(p)
                && (_execIdx >= _execFrames.Count || !_execFrames[_execIdx].Jump)) p.controlDown = true;
            if (_airPlace.HasValue && !AirPlaceTick(p)) return;
            if (_execIdx >= _execFrames.Count)
            {
                LandingGuard.Brake(p, _execFrames);
                if (_airPlace.HasValue) return;
                float cx = p.position.X + p.width / 2f, fy = p.position.Y + p.height;
                float gx = _execGoalWx * 16f + 8f, gy = (_execGoalWy + 1) * 16f;
                DiagLog.Write($"[ss-land] goal=({_execGoalWx},{_execGoalWy}) actual_px=({cx:0.#},{fy:0.#}) dx={(cx-gx):0.#} dy={(fy-gy):0.#}");
                StopExec();
                WatchUnplannedFall();   // 帧用尽的那一刻人可能正在半空往下掉,别在这儿撒手
                return;
            }
            var f = _execFrames[_execIdx];
            if (_lastExecResult is { } local && (local.StartupSegment || local.ControlledDive))
            {
                var expected = _execIdx == 0 ? new Vector2(local.StartPx, local.StartPy)
                    : new Vector2(_execFrames[_execIdx - 1].Px, _execFrames[_execIdx - 1].Py);
                var offset = p.position - expected;
                if (offset.LengthSquared() > (local.ControlledDive ? 64f : 16f) || !LocalStepSafe(p, p.position,
                    new Vector2(f.Px, f.Py) + offset, RecedingNav.HazardSnapshot, allowLiquid: local.ControlledDive))
                {
                    DiagLog.Write($"[recede-local-invalidated] frame={_execIdx} drift={offset}");
                    if (local.ControlledDive) _execFailCode = "local_edge_drift";
                    StopExec(); StopSteps(); return;
                }
            }
            float dxp = p.position.X - f.Px;
            float dyp = p.position.Y - f.Py;
            float drift = MathF.Sqrt(dxp * dxp + dyp * dyp);

            // 完整的计划 vs 执行分歧追踪:玩家【现在】的状态反映的是 idx-1 帧设下的控制,所以要和【前一个】计划帧比。
            // 第一个分歧帧就是偏差源头:vx 分歧=加速度/摩擦不符,只有 py 分歧=StepUp/斜坡/半砖不符,N 帧后全分歧=漏了某个逐帧物理。
            if (DiagLog.Trace && _execIdx > 0)
            {
                var pf = _execFrames[_execIdx - 1];
                DiagLog.Trc($"[ss-cmp] i={_execIdx - 1} plan(px={pf.Px:0.##} py={pf.Py:0.##} vx={pf.Vx:0.##} vy={pf.Vy:0.##} L={(pf.Left?1:0)}R={(pf.Right?1:0)}J={(pf.Jump?1:0)}) exec(px={p.position.X:0.##} py={p.position.Y:0.##} vx={p.velocity.X:0.##} vy={p.velocity.Y:0.##}) d(px={(p.position.X-pf.Px):0.##} py={(p.position.Y-pf.Py):0.##} vx={(p.velocity.X-pf.Vx):0.##} vy={(p.velocity.Y-pf.Vy):0.##})");
            }

            if (DiagLog.Trace && _execIdx % 15 == 0)
                DiagLog.Trc($"[ss-exec] frame={_execIdx}/{_execFrames.Count} expect=({f.Px:0.#},{f.Py:0.#}) actual=({p.position.X:0.#},{p.position.Y:0.#}) drift={drift:0.#}");

            if (_execIdx == 0 && p.controlUseItem && p.HeldItem.pick > 0 && ReservesItemUse)
            {
                DiagLog.Write($"[ss-place-reserved] release pick before launch target=({_execGoalWx},{_execGoalWy})");
                p.controlUseItem = false;
            }
            if (_execIdx == 0 && p.velocity.Y == 0f && !PlacementInputReady(p)
                && _execFrames.FindIndex(fr => fr.Place) is var placeIndex && placeIndex >= 0
                && !(f.Jump && p.releaseJump && p.releaseUseItem
                    && placeIndex > Math.Max(p.itemTime,p.itemAnimation)+1))
            {
                p.controlUseItem = false;
                if (_jpWaitFrames++ == 0)
                    EventLog.W(Ev.Place, $"HOLD before jump-place itemTime={p.itemTime} anim={p.itemAnimation} release={p.releaseUseItem}");
                if (_jpWaitFrames >= JpWaitCap)
                {
                    EventLog.W(Ev.Place, "ABORT jump-place: item use never released");
                    PlaceFailed();
                }
                return;
            }
            _jpWaitFrames = 0;

            // 执行器自报没进展:同一帧号停住 = 推进条件永远满足不了(jumpPlace 放完人掉到新平台上,
            // 却还在等放置【前】的位置,卡了 45 帧靠 sentinel 从外面救)。哨兵是兜底,不该是唯一的发现者。
            if (_execIdx == _stallIdx) _stallFrames++;
            else { _stallIdx = _execIdx; _stallFrames = 0; }
            if (_stallFrames == StallReport)
                EventLog.W(Ev.Fail, $"执行器卡在 frame {_execIdx}/{_execFrames.Count} 已 {StallReport} 帧 drift={drift:0.#} 人=({p.position.X:0.#},{p.position.Y:0.#}) 期望=({f.Px:0.#},{f.Py:0.#})");

            if (_replanCooldownLeft > 0) _replanCooldownLeft--;
            if (_rescueCooldownLeft > 0) _rescueCooldownLeft--;

            // 本体感觉:从上一帧真实状态按上一帧输入预测一帧,和现在的真实结果比。失配 = 身体没按物理听话(穿透/卡住/被推/入水)。
            // 与计划无关,所以计划帧过期了它照样有效。
            float predVy = p.velocity.Y, mismatch = 0f;
            if (_lastReal.Valid && _execIdx > 0)
            {
                var pin = _execFrames[_execIdx - 1];
                var ph0 = PhysicsSimulator.Params.FromPlayer(p);
                var prev = new PhysicsSimulator.State { Px = _lastReal.Px, Py = _lastReal.Py, Vx = _lastReal.Vx, Vy = _lastReal.Vy, Grounded = _lastReal.Grounded, JumpFramesLeft = pin.Jump ? 1 : 0 };
                var pred = PhysicsSimulator.Step(prev, pin, ph0);
                predVy = pred.Vy;
                mismatch = MathF.Abs(p.position.X - pred.Px) + MathF.Abs(p.position.Y - pred.Py);
            }
            // 俯冲检测:自由落体逐帧看是物理【正确】的(vy 每 tick +grav),单帧本体感觉失配 ~0,看不见它;vy 差也滞后。
            // 最早最干净的信号是【位置】:人明显低于计划帧该在的地方且还在下降,这个差在脱离计划弧线的瞬间出现并单调增长。
            float belowPlan = p.position.Y - f.Py; // +ve = real player is lower than the plan
            bool falling = p.velocity.Y > RescueFallVy && belowPlan > PlungeBelowPx;
            if (mismatch > ProprioMismatchPx)
                DiagLog.Trc($"[ss-proprio] mismatch={mismatch:0.#} realVy={p.velocity.Y:0.#} predVy={predVy:0.#} falling={(falling?1:0)} pos=({(int)(p.Center.X/16f)},{(int)((p.position.Y+p.height)/16f)})");
            // 传送中止:一帧内的位移是任何物理都产生不了的(回忆药水/镜子/被拽走),说明这次导航从新位置看毫无意义。
            // 不救援不重规划(从出生点重规划到旧目标可能几百格,会把规划器撑爆),直接停死,人想去哪自己再下指令。
            if (_lastReal.Valid && mismatch > TeleportPx)
            {
                DiagLog.Write($"[ss-teleport] mismatch={mismatch:0.#} → abort nav");
                _execFailCode = "cancelled";  // teleported away (recall/mirror), this nav is meaningless now
                StopExec(); StopSteps(); DiagLog.EndRun();
                return;
            }
            // record THIS frame's real state for next frame's prediction (before any early return below)
            _lastReal = new RealState { Px = p.position.X, Py = p.position.Y, Vx = p.velocity.X, Vy = p.velocity.Y, Grounded = p.velocity.Y == 0f, Valid = true };

            if (falling && TryPlungeRescue(p, $"belowPlan={belowPlan:0.#}"))
            {
                if (_recedingEdge && RecedingNav.Active) Replan("drift");
                return;
            }

            // 卡住(速度偏差):计划要人这帧在动而真身被挡住(该有 |pf.Vx|,实际 |vx| ~0)。按位置距离判的检查看不见的那条轴。
            // 数连续被挡的帧,超过 StuckFrames 就从人真正所在的地方重规划。覆盖撞墙/卡坡这类否则会一路重规划风暴到 MaxReplans 的情况。
            if (!_greedyActive && _execIdx > 0)
            {
                var spf = _execFrames[_execIdx - 1];
                bool blocked = MathF.Abs(spf.Vx) >= VelDevExpect && MathF.Abs(p.velocity.X) < VelDevReal && !(f.Place);
                _stuckFrames = blocked ? _stuckFrames + 1 : 0;
                if (_stuckFrames >= StuckFrames && _replanCooldownLeft == 0)
                {
                    DiagLog.Trc($"[ss-dev] cls=stuck velDev={MathF.Abs(spf.Vx - p.velocity.X):0.#} planVx={spf.Vx:0.#} realVx={p.velocity.X:0.#} → replan");
                    _stuckFrames = 0;
                    if (Replan("stuck")) return;
                }
            }

            // 只在落地时重规划:腾空态不是展开点,跳到一半重规划没有意义。
            // 贪心逐步自我纠正所以跳过这里;逐边执行【要】它。当初把人摔进坑的正是开环漂移。
            if (!_greedyActive && drift > ReplanDriftPx && _replanCooldownLeft == 0 && p.velocity.Y == 0f)
            {
                if (Replan("drift")) return;
            }

            if (LandingGuard.Brake(p, _execFrames))
                f.Left = f.Right = false;
            if (RecedingNav.Active && !f.Place && !_airPlace.HasValue
                && p.velocity.Y>0 && !p.controlUseItem && PlacementInputReady(p))
            {
                for (int j=_execIdx+1;j<Math.Min(_execFrames.Count,_execIdx+9);j++)
                {
                    var target=_execFrames[j];
                    if (!target.Place) continue;
                    int x=target.PlaceCx,y=target.PlaceCy;
                    float gap=y*16-p.Bottom.Y;
                    if (gap>p.velocity.Y+p.gravity && gap<48 && !TilePlaced(x,y) && CanPlaceRealUncached(x,y)
                        && Math.Abs(p.Center.X+p.velocity.X*(j-_execIdx)-x*16-8)<p.width/2f+8
                        && !AgentTools.Control.ForbiddenAt(ControlBehavior.Placement,x,y)
                        && AgentTools.ControlAllows(ControlBehavior.Placement,ControlChannels.ItemUse,delegated:true)
                        && WithinPlatformReach(p,x,y) && EmitAirPlace(p,x,y,first:true))
                    {
                        _airPlace=(x,y);
                        _airPlaceTries=1;
                        DiagLog.Write($"[ss-approach] target=({x},{y}) lead={j-_execIdx} gap={gap}");
                    }
                    break;
                }
            }
            if (f.Place && !TilePlaced(f.PlaceCx, f.PlaceCy))
            {
                if (RejectStalePlacement(p, f.PlaceCx, f.PlaceCy)) return;
                if (_placeStall == 0) DiagLog.Trc($"[ss-place] frame={_execIdx} tile=({f.PlaceCx},{f.PlaceCy})");
                _placeStall++;
                // 【空中不许 stall】。下面那段是给地面写的:刹住残速、原地等平台。人在空中刹不住,
                // 每等一帧就多掉一帧。实测跳放等了 13 帧,人掉了 2.3 格,从平台【下面】穿过去
                // (平台是 solidTop,只有顶面接人),然后一路自由落体 109 格。
                // 空中就照常重放帧,挥手的事交给 ItemUseCoordinator 在后台完成;放不上就当次失败重规划。
                bool airborne = p.velocity.Y != 0f;
                if (airborne)
                {
                    _airPlaceTries = EmitAirPlace(p, f.PlaceCx, f.PlaceCy, first: true) ? 1 : 0;
                    // 发出去不等于放好了,后面每帧由 AirPlaceTick 盯着它出现或判它失败
                    _airPlace = (f.PlaceCx, f.PlaceCy);
                    if (f.Left) p.controlLeft = true;
                    if (f.Right) p.controlRight = true;
                    if (f.Jump) p.controlJump = true;
                    if (f.Down) p.controlDown = true;
                    _execIdx++;
                    _lastExecFrameCount++;
                    return;
                }
                if (_placeStall <= PlaceStallMax)
                {
                    // pin the player while waiting for the platform: do NOT press the frame's move keys (they'd
                    // walk it off into the gap before the tile exists). brake residual Vx so it stays put.
                    if (p.velocity.Y == 0f)
                    {
                        if (p.velocity.X > 0.1f) p.controlLeft = true;
                        else if (p.velocity.X < -0.1f) p.controlRight = true;
                    }
                    EmitPlace(p, f.PlaceCx, f.PlaceCy);
                    return; // stall here until the platform exists
                }
                {
                    int fcx = (int)((p.position.X + p.width / 2f) / 16f), fcy = (int)((p.position.Y + p.height - 1f) / 16f);
                    bool nbr = false;
                    for (int ax = -1; ax <= 1; ax++) for (int ay = -1; ay <= 1; ay++) if (Main.tile[f.PlaceCx + ax, f.PlaceCy + ay].HasTile) nbr = true;
                    EventLog.W(Ev.Place, $"FAILED ({f.PlaceCx},{f.PlaceCy}) from=({fcx},{fcy}) nbrSupport={nbr} hasTile={Main.tile[f.PlaceCx, f.PlaceCy].HasTile} → replan");
                }
                PlaceFailed();
                return;
            }
            if (f.Place) { EventLog.W(Ev.Place, $"OK ({f.PlaceCx},{f.PlaceCy})"); _placeStall = 0; }

            if (f.Left) p.controlLeft = true;
            if (f.Right) p.controlRight = true;
            if (f.Jump) p.controlJump = true;
            if (f.Down) p.controlDown = true;
            // full per-frame replay trace: every frame's intent vs reality. lets one run reveal jump edges,
            // drift, ground state, vx/vy without re-building to add more logging.
            if (DiagLog.Trace)
                DiagLog.Trc($"[ss-frame] idx={_execIdx}/{_execFrames.Count} J={(f.Jump ? 1 : 0)} L={(f.Left ? 1 : 0)} R={(f.Right ? 1 : 0)} P={(f.Place ? 1 : 0)} cJ={(p.controlJump ? 1 : 0)} vx={p.velocity.X:0.##} vy={p.velocity.Y:0.##} gnd={(p.velocity.Y == 0f ? 1 : 0)} pos=({p.position.X:0.#},{p.position.Y:0.#}) exp=({f.Px:0.#},{f.Py:0.#}) drift={drift:0.#}");
            _prevReplayJump = f.Jump;
            _execIdx++;
            _lastExecFrameCount++;
        }

        // "放好了" = 真有能站的支撑(实心或平台),和模拟当初承诺落点时用的是同一把尺子。光看 HasTile 会撒谎:
        // 目标格里一株草/藤/蛛网就读成"已完成",放置挥空,重放的跳跃差一格。(1379,224) 那撮草钉住了整个循环。
        static bool TilePlaced(int cx, int cy)
        {
            if (cx < 0 || cy < 0 || cx >= Main.maxTilesX || cy >= Main.maxTilesY) return false;
            var t = Main.tile[cx, cy];
            return Predicates.IsGround(cx, cy);
        }

        // 贪心下一 tick 从真实位置重选;逐边模式朝真目标重规划,和漂移同一条路
        static void PlaceFailed(string reason = "place_failed")
        {
            _placeStall = 0;
            if (_greedyActive) { StopExec(); return; }
            if (Replan(reason)) return;
            StopExec();
        }

        static bool RejectStalePlacement(Player player, int x, int y)
        {
            string reason;
            if (!WorldGen.InWorld(x, y, 1)) reason = "out_of_bounds";
            else
            {
                if (PlaceSpot.Blocks(x, y)) reason = "occupied";
                else if (!MazeWand.PlatformAnchor(x, y)) reason = "no_anchor";
                else
                {
                    if (Predicates.IsLava(x, y)) return false;
                    int slot = NavCoordinator.PlatformInventorySlot(player);
                    if (slot < 0 || ItemUseCoordinator.PlatformPlacementBlocker(player.inventory[slot], x, y) != "actor_overlap")
                        return false;
                    reason = "actor_overlap";
                }
            }
            player.controlUseItem = false;
            _execFailCode = reason == "actor_overlap" ? "local_edge_placement_actor_overlap" : "local_edge_placement_blocked";
            EventLog.W(Ev.Place, $"REJECT ({x},{y}) reason={reason} before_input=true");
            if (reason is "no_anchor" or "occupied") ClearPlaceCache();
            _airPlace = null;
            PlaceFailed("placement_blocked");
            return true;
        }

        static bool WithinPlatformReach(Player p, int x, int y)
        {
            int slot = NavCoordinator.PlatformInventorySlot(p);
            return slot >= 0 && Reach.CanPlace(p, x, y, p.inventory[slot]);
        }

        static bool EmitAirPlace(Player p, int x, int y, bool first)
        {
            if (p.gravDir != 1f || Predicates.IsLava(x, y)) return EmitPlace(p, x, y);
            bool reachable = WithinPlatformReach(p, x, y);
            if (p.velocity.Y < 0 || !reachable)
            {
                p.controlUseItem = false;
                if (first) DiagLog.Write($"[ss-air-window] defer tile=({x},{y}) feet={p.Bottom / 16f} vy={p.velocity.Y:0.##} reachable={reachable}");
                return false;
            }
            if (!EmitPlace(p, x, y)) return false;
            DiagLog.Write($"[ss-air-window] emit tile=({x},{y}) feet={p.Bottom / 16f} vy={p.velocity.Y:0.##}");
            return true;
        }

        // 空中发出去的那块砖:出现了记 OK;脚底已经低过它的顶面就再也接不住 = 失败,
        // 把 vanilla 那几道门的现场一起打出来。还来得及就再发。返回 false = 这帧到此为止
        static bool AirPlaceTick(Player p)
        {
            var (acx, acy) = _airPlace.Value;
            float feet = p.position.Y + p.height;
            if (TilePlaced(acx, acy))
            {
                EventLog.W(Ev.Place, $"OK ({acx},{acy}) 空中第{_airPlaceTries}次");
                DiagLog.Write($"[ss-air-place] tile=({acx},{acy}) frame={_execIdx}/{_execFrames?.Count}"
                    + $" real=({p.position.X:0.#},{p.position.Y:0.#}) speed=({p.velocity.X:0.##},{p.velocity.Y:0.##})"
                    + $" expected_end=({_execFrames?[^1].Px:0.#},{_execFrames?[^1].Py:0.#})");
                _airPlace = null; return true;
            }
            if (RejectStalePlacement(p, acx, acy)) return false;
            if (feet <= acy * 16f)
            {
                if (EmitAirPlace(p, acx, acy, first: false)) _airPlaceTries++;
                else if (p.gravDir == 1f && p.velocity.Y == 0 && _execIdx >= _execFrames.Count
                    && !Predicates.IsLava(acx, acy) && VanillaContactRegion.Supported(p.position, p.width, p.height)
                    && !WithinPlatformReach(p, acx, acy))
                {
                    DiagLog.Write($"[ss-air-window] landed out of reach tile=({acx},{acy}) feet={p.Bottom / 16f}");
                    PlaceFailed();
                    return false;
                }
                return true;
            }
            var t = Main.tile[acx, acy];
            var it = p.inventory[p.selectedItem];
            EventLog.W(Ev.Place, $"FAILED-AIR ({acx},{acy}) 发了{_airPlaceTries}次 脚底{feet:0.#}>顶{acy * 16} "
                + $"itemTime={p.itemTime} anim={p.itemAnimation} release={p.releaseUseItem} 瞄=({Player.tileTargetX},{Player.tileTargetY}) "
                + $"格 tile={t.HasTile}/{t.TileType} liquid={t.LiquidAmount}/{t.LiquidType} 手={it.Name}x{it.stack}");
            _airPlace = null;
            PlaceFailed();
            return false;
        }

        static bool PlacementInputReady(Player p) => p.itemTime <= 0 && p.itemAnimation <= 0 && p.releaseUseItem;

        static bool EmitPlace(Player p, int cx, int cy)
        {
            if (!PlacementInputReady(p))
            {
                p.controlUseItem = false;
                if (_placeStall == 1 && !_airPlace.HasValue)
                    EventLog.W(Ev.Place, $"WAIT ({cx},{cy}) itemTime={p.itemTime} anim={p.itemAnimation} release={p.releaseUseItem}");
                return false;
            }
            // the two silent-return paths made a never-materializing platform undiagnosable (the (2959,262) 16-leg
            // stall: 60 ticks/leg of TilePlaced=false with zero telemetry). Log the reason once per stall period.
            // 【岩浆格改放方块】。平台放得进去(按键那帧 Concessions 会抹掉液体),
            // 但放完当场被烧没(tileLavaDeath[19]=true) -- 人以为踩上了,其实还在往下掉。
            // 方块不烧,所以岩浆里一律用方块。锚点照旧要,这里只换料。
            bool lavaCell = Predicates.IsLava(cx, cy);
            // BlockItem 给的是【物品 type】不是槽位,得先搬上热键栏换成槽位
            int slot = -1;
            if (lavaCell)
            {
                int bid = Unstick.BlockItem(p);
                if (bid >= 0) slot = PlaceAction.HomeInHotbar(bid.ToString());
            }
            if (slot < 0) slot = NavCoordinator.FindPlatformSlot(p);
            if (slot < 0)
            {
                if (_placeStall == 1) EventLog.W(Ev.Place, $"STALL ({cx},{cy}) 热键栏没有{(lavaCell ? "方块也没平台" : "平台")}");
                return false;
            }
            p.selectedItem = slot;
            if (_placeStall == 1) DiagLog.Write($"[ss-place] emit tile=({cx},{cy}) slot={slot} stack={p.inventory[slot].stack} item={p.inventory[slot].Name}");
            Cursor.AimTile(cx, cy);
            p.controlUseItem = true;
            return true;
        }
    }
}
