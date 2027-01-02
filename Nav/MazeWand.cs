using Microsoft.Xna.Framework;
using System.Collections.Generic;
using System.Threading;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind
{
    public class MazeWand : ModItem
    {
        public override string Texture => "Terraria/Images/Item_" + ItemID.RodofDiscord;

        // cost ≈ 每格相对耗时。走 3px/帧,落到头 10px/帧,所以往下约是横走的 1/3;往上最慢。
        // 挖按真帧数:铜镐石头 45 帧/格,走一格 5.3 帧=3,故横挖 26。原来 120 等于"绕 40 格也比挖便宜",墙前必掉头。
        const int MoveDown = 1, MoveSide = 3, MoveUp = 9;
        const int DigUpLift = 19;   // 向上挖额外一次性的垫脚钱:凿开还得砌东西站上去,和挖几格无关
        const int PillarUp = 45;   // vertical ascent in ANCHORLESS open air beyond jump reach: only a pillar can do it, price the pillar, not a free climb
        const int JPlaceUp = 15;   // vertical ascent beyond jump reach WITH a platform anchor nearby: a jump-place ladder does it ~3× faster than pillaring
        const int JumpReach = 6;   // cells a jump can gain above support; up-moves within this stay MoveUp
        // 走 d 格不真正爬高,H 最多涨这么多(横走 + 一跳白嫖的高度)。超过它 = 目标在上游
        public static int FlatTripH(int d) => d * MoveSide + JumpReach * MoveUp;
        public const int MaxMoveCost = PillarUp;   // 比这贵的边一定含挖掘。别在别处硬编阈值

        // AIR penalty: without it the geometric field cuts straight through the sky. tiny debuff only, underground has
        // background walls everywhere so flight is cheap; this just nudges toward ground and stops surface sky-cruising.
        const int FreeAir = 7;       // free below this (one jump's worth)
        const int AirSat = 10;       // h'=AirSat → half AirCap
        const int AirCap = 6;        // asymptote. tiny on purpose
        const int MaxAirProbe = 60;  // must exceed deepest valley we want to measure, else it reads shallow
        // 横向浮空罚:连续悬空超过一跳的距离必须贵过"下去再上来",否则场会直接飞过大坑。
        // 超出 AirSpanFree 的每格计费,让长跨越的总价超线性;窄坑照旧免费飘过去。
        const int AirSpanFree = 10;   // cells of sideways air that stay free (within a jump's horizontal reach)
        const int AirSpanK = 6;       // per-cell cost for each air cell beyond AirSpanFree (tunes float-vs-descend)
        const int AirSpanProbe = 40;  // how far ahead to measure the continuous air span

        // 踩进岩浆就是死。大到实际不可达,但仍是有限数。万不得已跨一格岩浆桥还是允许的。
        const int PlateCost = 400;   // 绕得开就绕(≈130格横走的代价),绕不开还是让它过。禁行会把人困死
        // 挖不动的砖(神庙)必须真不可达。有限数的话 Dijkstra 照样穿墙算出墙后的 H,
        // 墙后看着又近又好,上层挑中它一头撞上去开挖。Impassable 让边根本不入队。
        const int Impassable = int.MaxValue;
        static bool IsLava(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return false;
            var t = Main.tile[x, y];
            return t.LiquidAmount > 0 && t.LiquidType == LiquidID.Lava;
        }

        // 水/蜂蜜/蛛网原先按免费空气算,线就往里钻。蛛网算过路费不算挖:走过去本身就是破网,不需要工具。
        // 只是附加费不是禁行。绕路更贵时照样淌水过。物理模拟是旱地的,水里落点会短,miss 机制吸收。
        const int WaterExtra = 6, HoneyExtra = 20, WebExtra = 12;
        static int MediumExtra(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return 0;
            var t = Main.tile[x, y];
            int extra = 0;
            if (t.LiquidAmount > 0)
            {
                if (t.LiquidType == LiquidID.Water) extra += WaterExtra;
                else if (t.LiquidType == LiquidID.Honey) extra += HoneyExtra;
            }
            if (t.HasTile && t.TileType == TileID.Cobweb) extra += WebExtra;
            // HONEY BLOCK contact: standing ON a honey block (solid, so it's the floor below, never the entered cell)
            // slows movement as brutally as swimming in honey, charge the cell whose support is honey.
            if (y + 1 < Main.maxTilesY)
            {
                var f = Main.tile[x, y + 1];
                if (f.HasTile && f.TileType == TileID.HoneyBlock) extra += HoneyExtra;
            }
            return extra;
        }

        public override void SetDefaults()
        {
            Item.width = 28;
            Item.height = 28;
            Item.useStyle = ItemUseStyleID.Swing;
            Item.useTime = 20;
            Item.useAnimation = 20;
            Item.rare = ItemRarityID.Green;
            Item.maxStack = 1;
            Item.noMelee = true;
        }

        public override bool AltFunctionUse(Player player) => true;

        // 调试工具:左键设 point1(目标)并清空,右键设 point2(起点),两个都有就跑场画线。
        // static 是因为这是单实例手动探针,不走 nav 管线。
        static (int x, int y)? _p1, _p2;
        // 极小点工具要知道当前这张场是朝哪个目标建的
        public static (int x, int y)? Point2 => _p2;
        static volatile bool _mazeBusy;

        // J 开关朝 point2 的 receding nav,拿大场当罗盘。从玩家【当前】位置起步
        // 场是按目标缓存的、哪儿都有效,所以建完场再走远也不影响。
        public static void ToggleNav()
        {
            DiagLog.Write("[maze-nav] J pressed");
            if (RecedingNav.Active) { RecedingNav.Stop(); Chatter.Say("[TerraBlind] receding nav OFF"); return; }
            if (!_p2.HasValue) { DiagLog.Write("[maze-nav] J → no point2 (goal) set"); Chatter.Say("[TerraBlind] set point2 (right-click) first"); return; }
            DiagLog.Write($"[maze-nav] J → receding toward p2=({_p2.Value.x},{_p2.Value.y})");
            RecedingNav.Start(_p2.Value.x, _p2.Value.y);
        }

        public override bool? UseItem(Player player)
        {
            if (player != Main.LocalPlayer) return null;

            int mx = (int)((Main.mouseX + Main.screenPosition.X) / 16f);
            int my = (int)((Main.mouseY + Main.screenPosition.Y) / 16f);

            if (player.altFunctionUse == 2)
                _p2 = (mx, my);
            else
            {
                _p1 = (mx, my);
                _p2 = null; // left-click resets the pair
            }
            DiagLog.Write($"[maze] p1={_p1?.ToString() ?? "-"} p2={_p2?.ToString() ?? "-"}");

            // p2 = goal, p1 = start. Flood the field FROM p2 (the goal) and cache it keyed on p2, so pressing J reuses
            // this very field instead of rebuilding. Player is expected to stay near p1 (inside the field's box).
            if (_p1.HasValue && _p2.HasValue)
                RunMazeAsync(_p2.Value, _p1.Value);
            return true;
        }

        //千格距离的 BuildField 耗时几百 ms, run it off the main thread so the game doesn't hitch. PlanCtx-free here
        // (BuildField has no shared scratch), and PathVisSystem.SetTiles is lock-guarded, so the bg thread can draw.
        static void RunMazeAsync((int x, int y) goal, (int x, int y) start)
        {
            if (_mazeBusy) { DiagLog.Write("[maze] busy, ignored"); return; }
            _mazeBusy = true;
            WorldNavigationWork.Run(cancellation =>
            {
                try
                {
                    DiagLog.StartRun($"{start.x}_{start.y}__{goal.x}_{goal.y}");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    cancellation.ThrowIfCancellationRequested();
                    var field = BuildField(goal.x, goal.y, start.x, start.y, true, false, ReadMiningTool(), cancellation: cancellation);
                    _cachedField = field; _cachedGoal = (goal.x, goal.y);   // reuse on J (GetField(p2) hits this)
                    var (path, breaks) = DescendPath(field, start.x, start.y, goal.x, goal.y);
                    DiagLog.Write($"[maze] start=({start.x},{start.y}) goal=({goal.x},{goal.y}) path={path.Count} breaks={breaks} field={field.Count} ms={sw.Elapsed.TotalMilliseconds:0} startInField={field.ContainsKey(start)}");
                    var tiles = new List<(int, int, Color)>();
                    foreach (var (x, y) in path)
                        tiles.Add((x, y, PathPlanner.IsBlockPublic(x, y) ? new Color(255, 60, 60) : new Color(40, 200, 255)));
                    PathVisSystem.SetTiles(tiles);
                    DiagLog.EndRun();
                }
                catch (System.OperationCanceledException) when (cancellation.IsCancellationRequested) { DiagLog.EndRun(); }
                catch (System.Exception e) { DiagLog.Write($"[maze] EXC {e.Message}"); DiagLog.EndRun(); }
                finally { _mazeBusy = false; }
            });
        }

        // 每格一个节点,4 连通,不管物理。执行器读的是这张图的【梯度】,不是画出来的那条线;死胡同归执行层管。
        // 按目标缓存整片:建场是秒级的,但建一次全图哪儿都能用。地形改多了/换镐/人走出盒子才 Rebuild。
        const int FieldMargin = 400;   // 太大就要 flood 整个 5M 格世界(内存+主线程 5s 卡顿),够跨图就行
        // Mod.Load 跑在游戏线程。日志记 MAIN 的那次建场,就是把游戏冻住的那次
        static int _mainThreadId;
        public static void MarkMainThread() => _mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;

        // 现在是不是游戏线程。凡是要【写】玩家状态(搬背包/换槽)的地方都得先问这个 --
        // 后台线程动 p.inventory 会和主线程撞车。IsBackground 判的是线程池属性,不是这个语义。
        public static bool OnMainThread => System.Threading.Thread.CurrentThread.ManagedThreadId == _mainThreadId;

        sealed class ActorState
        {
            public (int gx, int gy) _cachedGoal = (int.MinValue, int.MinValue);
            public Dictionary<(int, int), int> _cachedField;
            public (int gx, int gy) _prevGoal = (int.MinValue, int.MinValue);
            public Dictionary<(int, int), int> _prevField;
            public long _controlRevision = -1;
        }

        static readonly HostedAgentState<ActorState> actorStates = new();
        static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

        static ref (int gx, int gy) _cachedGoal => ref BotState._cachedGoal;
        static ref Dictionary<(int, int), int> _cachedField => ref BotState._cachedField;
        sealed class CostField((int power, float swingFrames) miningTool, bool dry, int flightRange) : Dictionary<(int, int), int>
        {
            internal readonly int FlightRange = flightRange;
            internal readonly (int power, float swingFrames) MiningTool = miningTool;
            internal readonly bool Dry = dry;
            internal bool OpenSurface;
        }

        static Player FieldPlayer => HostedAgentContext.Actor ?? Main.LocalPlayer;

        internal static int CurrentFlightRange()
        {
            if (FieldPlayer is not { wingsLogic: > 0, wingTimeMax: > 0 } p) return 0;
            return (int)(p.wingTimeMax * System.Math.Max(0,p.accRunSpeed) / 16);
        }

        static int FlightRangeOf(Dictionary<(int,int),int> field) => field is CostField c ? c.FlightRange : 0;

        readonly record struct InitialFieldKey(int StartX, int StartY, int GoalX, int GoalY,
            (int Power, float SwingFrames) Tool, bool Dry, bool OpenSurface, int FlightRange, bool Vanilla, bool Regions);
        static readonly Dictionary<InitialFieldKey, System.Threading.Tasks.Task<Dictionary<(int, int), int>>> initialFields = new();
        static readonly AgentControlPolicy unrestrictedField = new();
        static Terraria.IO.WorldFileData initialFieldWorld;
        static ulong initialFieldTick;

        internal static void ExpireInitialFields()
        {
            if (!ReferenceEquals(initialFieldWorld, Main.ActiveWorldFileData) || initialFieldTick != Main.GameUpdateCount)
                initialFields.Clear();
        }

        internal static void ClearInitialFields()
        {
            initialFields.Clear();
            initialFieldWorld = null;
        }

        internal static bool CanShareInitialField() => !AgentTools.Control.HasSpatial(ControlBehavior.Navigation)
            && !AgentTools.Control.HasSpatial(ControlBehavior.Mining);

        internal static System.Threading.Tasks.Task<Dictionary<(int, int), int>> ShareInitialField(int gx, int gy,
            int sx, int sy, (int power, float swingFrames) miningTool, bool dry, bool preferOpenSurface, int flightRange)
        {
            if (!OnMainThread || !HostedBot.IsActor || Main.ActiveWorldFileData == null || !CanShareInitialField()
                || ReuseField(gx, gy, (sx, sy), miningTool, dry, preferOpenSurface, flightRange) != null) return null;
            ExpireInitialFields();
            initialFieldWorld = Main.ActiveWorldFileData;
            initialFieldTick = Main.GameUpdateCount;
            var key = new InitialFieldKey(sx, sy, gx, gy, miningTool, dry, preferOpenSurface, flightRange,
                VanillaNavBridge.Enabled, VanillaNavBridge.RegionsEnabled);
            if (!initialFields.TryGetValue(key, out var work))
                initialFields[key] = work = WorldNavigationWork.Run(cancellation =>
                    BuildCachedField(gx, gy, sx, sy, miningTool, dry, preferOpenSurface, flightRange, unrestrictedField, cancellation));
            else DiagLog.Write($"[field-batch] reused goal=({gx},{gy}) start=({sx},{sy})");
            return work;
        }

        // 不重建就读活场。H 是唯一能解释路由决策的数,以前只有日志碰巧打印的地方看得见
        // "那个出口为什么不走"对人没站过的格子根本答不了。
        public static Dictionary<(int, int), int> PeekField() => _cachedField;

        public static bool TryPeek(int x, int y, out int h, out (int gx, int gy) goal, out int cells)
        {
            goal = _cachedGoal; cells = _cachedField?.Count ?? 0;
            h = -1;
            return _cachedField != null && _cachedField.TryGetValue((x, y), out h);
        }
        // 第二个槽:同时有两个目标是活的(receding 朝承诺点、执行器问真目标)。单槽的话两边互相驱逐,
        // 每二十帧就在主线程重建一次 500ms 的场,永远停不下来。
        static ref (int gx, int gy) _prevGoal => ref BotState._prevGoal;
        static ref Dictionary<(int, int), int> _prevField => ref BotState._prevField;
        static ref long _controlRevision => ref BotState._controlRevision;

        static void RefreshControlRevision()
        {
            long revision = AgentTools.Control.Revision;
            if (_controlRevision == revision) return;
            InvalidateField();
            _controlRevision = revision;
        }

        public static Dictionary<(int, int), int> GetField(int gx, int gy) => GetField(gx, gy, default(CancellationToken));

        internal static Dictionary<(int, int), int> GetField(int gx, int gy, CancellationToken cancellation)
        {
            var p = FieldPlayer;
            int sx = p != null ? (int)(p.Center.X / 16f) : gx;
            int sy = p != null ? (int)((p.position.Y + p.height) / 16f) - 1 : gy;
            return GetField(gx, gy, sx, sy, cancellation: cancellation);
        }

        internal static Dictionary<(int, int), int> GetField(int gx, int gy, int sx, int sy,
            (int power, float swingFrames)? miningTool = null, bool dry = false, bool preferOpenSurface = false,
            CancellationToken cancellation = default, int? flightRange = null)
        {
            int range = flightRange ?? CurrentFlightRange();
            return ReuseField(gx, gy, (sx, sy), miningTool, dry, preferOpenSurface, range)
                ?? StoreInitialField(gx, gy, BuildCachedField(gx, gy, sx, sy, miningTool ?? ReadMiningTool(), dry, preferOpenSurface,
                    range, cancellation: cancellation));
        }

        static Dictionary<(int, int), int> ReuseField(int gx, int gy, (int, int) start,
            (int power, float swingFrames)? miningTool, bool dry, bool preferOpenSurface, int flightRange)
        {
            RefreshControlRevision();
            bool Matches(Dictionary<(int, int), int> candidate) => candidate is CostField priced
                && priced.ContainsKey(start) && priced.Dry == dry && priced.FlightRange == flightRange
                && (miningTool == null || priced.MiningTool == miningTool.Value
                    || preferOpenSurface && priced.OpenSurface);
            if (_cachedGoal == (gx, gy) && Matches(_cachedField)) return _cachedField;
            if (_prevGoal == (gx, gy) && Matches(_prevField))
            {
                // promote the other slot rather than rebuild, this is the whole point of keeping two
                var f = _prevField; var g = _prevGoal;
                _prevField = _cachedField; _prevGoal = _cachedGoal;
                _cachedField = f; _cachedGoal = g;
                return _cachedField;
            }
            return null;
        }

        internal static Dictionary<(int, int), int> StoreInitialField(int gx, int gy, Dictionary<(int, int), int> field)
        {
            _prevField = _cachedField; _prevGoal = _cachedGoal;
            _cachedField = field;
            _cachedGoal = (gx, gy);
            return field;
        }
        // 只读地问缓存,【绝不】就地建场。后台预扫要用。建场是秒级的,不能顺手触发
        public static Dictionary<(int, int), int> PeekFieldOrNull(int gx, int gy, bool? dry = null)
        {
            RefreshControlRevision();
            bool Matches(Dictionary<(int, int), int> field) => field != null
                && (!dry.HasValue || field is CostField priced && priced.Dry == dry.Value);
            if (_cachedGoal == (gx, gy) && Matches(_cachedField)) return _cachedField;
            if (_prevGoal == (gx, gy) && Matches(_prevField)) return _prevField;
            return null;
        }

        public static void InvalidateField()
        {
            _cachedField = null; _cachedGoal = (int.MinValue, int.MinValue);
            _prevField = null; _prevGoal = (int.MinValue, int.MinValue);
        }

        // FRESHNESS swap-rebuild: build a NEW field for the same goal (call off the main thread) and swap the cache
        // reference when done, the old field keeps serving replans until the swap, never a null window.
        internal static Dictionary<(int, int), int> Rebuild(int gx, int gy, int sx, int sy,
            (int power, float swingFrames) miningTool, bool dry, bool preferOpenSurface, int flightRange,
            CancellationToken cancellation)
        {
            var f = BuildCachedField(gx, gy, sx, sy, miningTool, dry, preferOpenSurface, flightRange, cancellation: cancellation);
            _cachedField = f; _cachedGoal = (gx, gy);
            return f;
        }

        static Dictionary<(int, int), int> BuildCachedField(int gx, int gy, int sx, int sy,
            (int power, float swingFrames) miningTool, bool dry, bool preferOpenSurface, int flightRange, AgentControlPolicy control = null,
            CancellationToken cancellation = default)
        {
            cancellation.ThrowIfCancellationRequested();
            bool directed = VanillaNavBridge.RegionsEnabled || System.Math.Max(System.Math.Abs(gx - sx), System.Math.Abs(gy - sy)) > 120;
            if (preferOpenSurface && miningTool.power > 0 && ColumnOpen(gx, gy)
                && BuildField(gx, gy, sx, sy, false, directed, default, dry: dry,
                    startFrontierAllowance: FlatTripH(8), control: control, cancellation: cancellation, flightRange: flightRange) is CostField open
                && open.TryGetValue((sx, sy), out int cost))
            {
                open.OpenSurface = true;
                DiagLog.Write($"[recede-open-surface] from=({sx},{sy}) goal=({gx},{gy}) cost={cost}");
                return open;
            }
            var field = BuildField(gx, gy, sx, sy, false, true, miningTool, dry: dry, control: control, cancellation: cancellation, flightRange: flightRange);
            if (field.Count == 1 || field.ContainsKey((sx, sy))) return field;
            if (System.Math.Abs(gx - sx) + System.Math.Abs(gy - sy) < 384)
                field = BuildField(gx, gy, sx, sy, true, true, miningTool, 120, dry, control: control, cancellation: cancellation, flightRange: flightRange);
            if (!field.ContainsKey((sx, sy)))
                field = BuildField(gx, gy, sx, sy, true, true, miningTool, dry: dry, control: control, cancellation: cancellation, flightRange: flightRange);
            return field;
        }

        internal static bool FieldEquipmentStale(Dictionary<(int, int), int> field)
            => field is CostField priced && (CurrentFlightRange() != priced.FlightRange
                || !priced.OpenSurface && ReadMiningTool() != priced.MiningTool);

        internal static bool UsesOpenSurface(Dictionary<(int, int), int> field) => field is CostField { OpenSurface: true };

        static (int power, float swingFrames) MiningToolFor(Dictionary<(int, int), int> field)
            => field is CostField priced ? priced.MiningTool : ReadMiningTool();

        // 无状态:每次调用从给定格现描,不缓存。所以摔一跤/被击退/传送之后,下次重规划的线
        // 已经是"从【现在这儿】出发的最优路",不是冻结在出发点的老线。
        public static List<(int, int)> TraceFrom(Dictionary<(int, int), int> field, int sx, int sy, int gx, int gy)
            => DescendPath(field, sx, sy, gx, gy, quiet: true).Item1;

        internal static List<(int, int)> TraceFrom(Dictionary<(int, int), int> field, int sx, int sy, int gx, int gy, int maxSteps)
            => DescendPath(field, sx, sy, gx, gy, quiet: true, maxSteps: maxSteps).Item1;

        internal static (int Cells, int MiningFrames) UpcomingExcavation(Dictionary<(int, int), int> field,
            (int X, int Y) start, (int X, int Y) goal)
        {
            if (field == null || !field.ContainsKey(start)) return default;
            var path = TraceFrom(field, start.X, start.Y, goal.X, goal.Y, maxSteps: 128);
            var tool = MiningToolFor(field);
            int mining = 0;
            for (int i = 1; i < path.Count; i++)
            {
                var (x, y) = path[i];
                var cost = PrepareStepCost(x, y, tool);
                int frames = cost.Mining(x != path[i - 1].Item1, y < path[i - 1].Item2);
                if (frames < DigTable.Unmineable) mining += frames;
            }
            return (path.Count - 1, mining);
        }

        // 场推荐的下一格 = 使 StepCost(这一步) + field[邻居] 最小的那个,也就是 Dijkstra 最优跳。
        // 不是"H 最低的邻居"。那个判据会被诱上一根很贵的柱子掉进井里。没有更好的邻居返回 (0,0)。
        public static (int dx, int dy) FieldDir(Dictionary<(int, int), int> field, int cx, int cy)
        {
            if (field == null) return (0, 0);
            var miningTool = MiningToolFor(field);
            int bestTotal = int.MaxValue; var best = (dx: 0, dy: 0);
            foreach (var (dx, dy) in new[] { (1, 0), (-1, 0), (0, 1), (0, -1) })
            {
                var n = (cx + dx, cy + dy);
                if (!field.TryGetValue(n, out int dn)) continue;
                int sc0 = StepCost(n.Item1, n.Item2, cx, cy, PrepareStepCost(n.Item1, n.Item2, miningTool), flightRange: FlightRangeOf(field));
                if (sc0 == Impassable) continue;   // 同 DescendPath:相加会溢出
                int total = sc0 + dn;
                if (total < bestTotal) { bestTotal = total; best = (dx, dy); }
            }
            return best;
        }

        public static Dictionary<(int, int), int> BuildField(int gx, int gy, int sx, int sy, bool bigMargin = false, bool stopAtStart = false)
            => BuildField(gx, gy, sx, sy, bigMargin, stopAtStart, ReadMiningTool());

        internal static Dictionary<(int, int), int> BuildField(int gx, int gy, int sx, int sy, CancellationToken cancellation)
            => BuildField(gx, gy, sx, sy, false, false, ReadMiningTool(), cancellation: cancellation);

        static Dictionary<(int, int), int> BuildField(int gx, int gy, int sx, int sy, bool bigMargin, bool stopAtStart,
            (int power, float swingFrames) miningTool, int maxMargin = FieldMargin, bool dry = false, int startFrontierAllowance = 0,
            AgentControlPolicy control = null, CancellationToken cancellation = default, int? flightRange = null)
        {
            control ??= AgentTools.Control;
            // 只按【当前这把镐】给挖掘定价:一律按能挖算,线会直接穿过神庙(Picksaw 之前挖不动),
            // 边全被拒,只剩回头路,循环。
            // 边距按段长缩放:固定 120 时相隔 10 格的两个宝藏也要 flood 250x250,串起来就是好几秒。
            int span = System.Math.Abs(sx - gx) + System.Math.Abs(sy - gy);
            int m = bigMargin ? maxMargin : System.Math.Min(120, 24 + span / 4);
            int minX = System.Math.Max(0, System.Math.Min(sx, gx) - m), maxX = System.Math.Min(Main.maxTilesX - 1, System.Math.Max(sx, gx) + m);
            int minY = System.Math.Max(0, System.Math.Min(sy, gy) - m), maxY = System.Math.Min(Main.maxTilesY - 1, System.Math.Max(sy, gy) + m);

            var dist = new CostField(miningTool, dry, flightRange ?? CurrentFlightRange());
            var cellKinds = new Dictionary<(int, int), Cell>();
            int miningStride = maxX - minX + 3;
            int miningCacheSize = miningStride * (maxY - minY + 4);
            const int MiningCacheLimit = 1 << 18;
            var miningCosts = miningTool.power > 0 && miningCacheSize <= MiningCacheLimit
                ? new int[miningCacheSize] : null;
            int MineFrames(int x, int y)
            {
                int index = (y - minY + 3) * miningStride + x - minX + 1;
                ref int price = ref miningCosts[index];
                if (price == 0) price = DigTable.NominalMineFrames(x, y, miningTool.power, miningTool.swingFrames) + 1;
                return price - 1;
            }
            System.Func<int, int, int> mineFrames = miningCosts == null ? null : MineFrames;
            int standCacheHits = 0;
            var closed = new HashSet<(int, int)>();
            var pq = new PriorityQueue<(int x, int y), (int cost, int x, int y)>();
            bool openSurface = startFrontierAllowance > 0;
            if (stopAtStart && !openSurface) startFrontierAllowance = FlatTripH(16);
            int Estimate(int x, int y)
            {
                if (!stopAtStart) return 0;
                int verticalCost = y < sy ? MoveUp : MoveDown;
                verticalCost = System.Math.Min(verticalCost,4);
                return System.Math.Abs(x - sx) * MoveSide + System.Math.Abs(y - sy) * verticalCost;
            }
            dist[(gx, gy)] = 0;
            pq.Enqueue((gx, gy), (Estimate(gx, gy), gx, gy));

            int[] dxs = { 1, -1, 0, 0 };
            int[] dys = { 0, 0, 1, -1 };

            var sw = System.Diagnostics.Stopwatch.StartNew();
            double cpuStart = NavigationLatency.ThreadCpuMilliseconds();
            var pauseStart = System.GC.GetTotalPauseDuration();
            long stepTicks = 0, standTicks = 0;
            int dominatedEdges = 0;
            int frontierLimit = int.MaxValue;
            while (pq.Count > 0)
            {
                cancellation.ThrowIfCancellationRequested();
                pq.TryDequeue(out var cur, out var priority);
                if (priority.cost > frontierLimit) break;
                var (cx, cy) = cur;
                int cost = dist[cur];
                if (!closed.Add((cx, cy))) continue;
                if (stopAtStart && cx == sx && cy == sy)
                {
                    if (startFrontierAllowance == 0) break;
                    frontierLimit = priority.cost + startFrontierAllowance;
                }

                StepPrice cellCost = default;
                Cell? cellKind = null;
                bool cellPrepared = false;

                for (int i = 0; i < 4; i++)
                {
                    int nx = cx + dxs[i], ny = cy + dys[i];
                    if (nx < minX || nx > maxX || ny < minY || ny > maxY) continue;
                    if (closed.Contains((nx, ny))) continue;
                    bool known = dist.TryGetValue((nx, ny), out int old);
                    if (known && openSurface && cellKinds.TryGetValue((nx, ny), out var knownKind)
                        && cost + (i < 2 ? MoveSide : cy > ny ? MoveDown : MoveUp) + StandPenalty(knownKind) >= old)
                    {
                        dominatedEdges++;
                        continue;
                    }
                    if (dry && (nx != sx || ny != sy) && HeadInLiquid(nx, ny)) continue;
                    long stepStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                    if (!cellPrepared)
                    {
                        cellCost = PrepareStepCost(cx, cy, miningTool, mineFrames, control);
                        if (cellCost.fixedCost < 0 && cellCost.digFrames == 0 && !VanillaNavBridge.Enabled)
                        {
                            if (!cellKinds.TryGetValue(cur, out var kind))
                                cellKinds[cur] = kind = CellKind.Of(cx, cy);
                            cellKind = kind;
                        }
                        cellPrepared = true;
                    }
                    int sc = StepCost(cx, cy, nx, ny, cellCost, cellKind, dist.FlightRange);
                    stepTicks += System.Diagnostics.Stopwatch.GetTimestamp() - stepStarted;
                    if (sc == Impassable) continue;   // 挖不动 → 这条边不存在,别入队(直接相加会溢出)
                    // H = 站在 (nx,ny) 还要多少,先问站不站得住。悬空格照发 H 会在空中连成
                    // 一条 H 递减的假路把人吸进死角(腐化区 1341..1343 那次)
                    if (!cellKinds.TryGetValue((nx, ny), out var destinationKind))
                    {
                        long standStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                        cellKinds[(nx, ny)] = destinationKind = CellKind.Of(nx, ny);
                        standTicks += System.Diagnostics.Stopwatch.GetTimestamp() - standStarted;
                    }
                    else standCacheHits++;
                    int stand = StandPenalty(destinationKind);
                    if (stand == Impassable) continue;
                    int nc = cost + sc + stand;
                    if (known && nc >= old) continue;
                    dist[(nx, ny)] = nc;
                    pq.Enqueue((nx, ny), (nc + Estimate(nx, ny), nx, ny));
                }
            }
            if (stopAtStart)
            {
                var unsettled = new List<(int, int)>();
                foreach (var cell in dist.Keys) if (!closed.Contains(cell)) unsettled.Add(cell);
                foreach (var cell in unsettled) dist.Remove(cell);
            }
            double loopMs = sw.Elapsed.TotalMilliseconds;
            double cpuMs = NavigationLatency.ThreadCpuMilliseconds() - cpuStart;
            double gcPauseMs = (System.GC.GetTotalPauseDuration() - pauseStart).TotalMilliseconds;
            double tickMs = 1000d / System.Diagnostics.Stopwatch.Frequency;
            DiagLog.Write($"[field-work] goal=({gx},{gy}) wall_ms={loopMs:0.###} thread_cpu_ms={cpuMs:0.###} gc_pause_ms={gcPauseMs:0.###} step_ms={stepTicks * tickMs:0.###} stand_ms={standTicks * tickMs:0.###} other_ms={loopMs - (stepTicks + standTicks) * tickMs:0.###}");
            // 谁建的、在不在主线程:一次 ~500ms,重建风暴看得见却归不了因。
            string who = "?";
            try
            {
                var st = new System.Diagnostics.StackTrace(1, false);
                var sbw = new System.Text.StringBuilder();
                for (int i = 0; i < st.FrameCount && i < 4; i++)
                {
                    var mi = st.GetFrame(i)?.GetMethod();
                    if (mi == null) continue;
                    if (sbw.Length > 0) sbw.Append('<');
                    sbw.Append(mi.DeclaringType?.Name).Append('.').Append(mi.Name);
                }
                who = sbw.ToString();
            }
            catch { }
            bool mainThread = System.Threading.Thread.CurrentThread.ManagedThreadId == _mainThreadId;
            EventLog.W(Ev.Field, $"goal=({gx},{gy}) {sw.Elapsed.TotalMilliseconds:0}ms cells={dist.Count} {(mainThread ? "MAIN" : "bg")} dry={dry} caller={who}");
            DiagLog.Write($"[field-timing] goal=({gx},{gy}) elapsed_ms={sw.Elapsed.TotalMilliseconds:0.###} cells={dist.Count} stand_checks={cellKinds.Count} stand_cache_hits={standCacheHits} dominated_edges={dominatedEdges} main={mainThread}");
            return dist;
        }

        // 多源 Dijkstra,每个源 cost 0。下地狱的代价是拓扑的不是逐列的:S 形洞穴从顶上进,
        // 比任何一处直挖都便宜。
        public static Dictionary<(int, int), int> BuildFieldMulti(System.Collections.Generic.List<(int x, int y)> sources, int minX, int maxX, int minY, int maxY)
            => BuildFieldMulti(sources, minX, maxX, minY, maxY, ReadMiningTool());

        internal static Dictionary<(int, int), int> BuildFieldMulti(List<(int x, int y)> sources,
            int minX, int maxX, int minY, int maxY, (int power, float swingFrames) miningTool,
            System.Func<(int x, int y), int, bool> stopBefore = null, bool dry = false)
        {
            var dist = new CostField(miningTool, dry, CurrentFlightRange());
            int stride = maxX - minX + 3;
            int rows = maxY - minY + 4;
            int Index(int x, int y) => (y - minY + 3) * stride + x - minX + 1;
            var closed = new bool[stride * rows];
            var kinds = new byte[closed.Length];
            var digCosts = new int[closed.Length];
            Cell KindAt(int x, int y)
            {
                ref byte kind = ref kinds[Index(x, y)];
                if (kind == 0) kind = (byte)((int)CellKind.Of(x, y) + 1);
                return (Cell)(kind - 1);
            }
            int MineFrames(int x, int y)
            {
                ref int cached = ref digCosts[Index(x, y)];
                if (cached == 0) cached = DigTable.NominalMineFrames(x, y, miningTool.power, miningTool.swingFrames) + 1;
                return cached - 1;
            }
            System.Func<int, int, int> mineFrames = MineFrames;
            var pq = new PriorityQueue<(int x, int y), (int cost, int x, int y)>();
            foreach (var (sx0, sy0) in sources) { dist[(sx0, sy0)] = 0; pq.Enqueue((sx0, sy0), (0, sx0, sy0)); }

            int[] dxs = { 1, -1, 0, 0 };
            int[] dys = { 0, 0, 1, -1 };
            var sw = System.Diagnostics.Stopwatch.StartNew();
            bool truncated = false;
            while (pq.Count > 0)
            {
                pq.TryDequeue(out var cur, out var priority);
                var (cx, cy) = cur;
                int cost = priority.cost;
                int index = Index(cx, cy);
                if (closed[index]) continue;
                if (stopBefore?.Invoke(cur, cost) == true) { truncated = true; break; }
                closed[index] = true;

                var cellCost = PrepareStepCost(cx, cy, miningTool, mineFrames);
                Cell? cellKind = cellCost.fixedCost < 0 && cellCost.digFrames == 0 && !VanillaNavBridge.Enabled
                    ? KindAt(cx, cy) : null;
                for (int i = 0; i < 4; i++)
                {
                    int nx = cx + dxs[i], ny = cy + dys[i];
                    if (nx < minX || nx > maxX || ny < minY || ny > maxY) continue;
                    if (closed[Index(nx, ny)]) continue;
                    if (dry && HeadInLiquid(nx, ny)) continue;
                    int sc = StepCost(cx, cy, nx, ny, cellCost, cellKind, dist.FlightRange);
                    if (sc == Impassable) continue;   // 挖不动 → 这条边不存在,别入队(直接相加会溢出)
                    // 和 BuildField 同一条:站不住的格不该发 H
                    int stand = StandPenalty(KindAt(nx, ny));
                    if (stand == Impassable) continue;
                    int nc = cost + sc + stand;
                    if (dist.TryGetValue((nx, ny), out int old) && nc >= old) continue;
                    dist[(nx, ny)] = nc;
                    pq.Enqueue((nx, ny), (nc, nx, ny));
                }
            }
            if (truncated)
            {
                var unsettled = new List<(int, int)>();
                foreach (var cell in dist.Keys) if (!closed[Index(cell.Item1, cell.Item2)]) unsettled.Add(cell);
                foreach (var cell in unsettled) dist.Remove(cell);
            }
            DiagLog.Write($"[descent-field] sources={sources.Count} dist={dist.Count} ms={sw.Elapsed.TotalMilliseconds:0}");
            return dist;
        }

        internal static bool HeadInLiquid(int x, int standY)
        {
            if (!WorldGen.InWorld(x, standY - 2, 1)) return true;
            var tile = Main.tile[x, standY - 2];
            return tile.LiquidAmount >= 128 && (!tile.HasUnactuatedTile || !Main.tileSolid[tile.TileType]);
        }

        // exposed for /descent_route to price a traced detour path edge by edge in BOTH directions
        // (going down a chasm is cheap, climbing back out is not, a one-way field hides that).
        public static int StepCostPublic(int cx, int cy, int nx, int ny)
            => StepCost(cx, cy, nx, ny, PrepareStepCost(cx, cy, ReadMiningTool()));
        public static int StepCostPublic(int cx, int cy, int nx, int ny, int pickPower)
            => StepCost(cx, cy, nx, ny, PrepareStepCost(cx, cy, ReadMiningTool(pickPower)));

        internal static List<(int x, int y)> TraceDescent(Dictionary<(int, int), int> field, int x, int y,
            (int power, float swingFrames) miningTool)
        {
            var line = new List<(int x, int y)>();
            var cell = (x, y);
            var neighbors = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
            while (line.Count < 20000 && field.TryGetValue(cell, out int cost))
            {
                line.Add(cell);
                if (cost == 0) break;
                int bestCost = Impassable;
                var best = cell;
                foreach (var (dx, dy) in neighbors)
                {
                    var next = (x: cell.x + dx, y: cell.y + dy);
                    if (!field.TryGetValue(next, out int remaining) || remaining >= cost) continue;
                    int edge = StepCost(next.x, next.y, cell.x, cell.y, PrepareStepCost(next.x, next.y, miningTool));
                    if (edge == Impassable || remaining + edge >= bestCost) continue;
                    bestCost = remaining + edge;
                    best = next;
                }
                if (best == cell) break;
                cell = best;
            }
            return line;
        }

        internal static Dictionary<(int x, int y), (int junction, int cost)> OpenResourceApproaches(
            IReadOnlyList<(int x, int y)> spine, int budget, IReadOnlyCollection<(int x, int y)> destinations = null,
            CancellationToken token = default, bool dry = false)
            => ResourceApproaches(spine, budget, null, destinations, token, dry);

        internal static Dictionary<(int x, int y), (int junction, int cost)> ExcavatedResourceApproaches(
            (int x, int y) origin, int budget, (int power, float swingFrames) miningTool, CancellationToken token = default)
            => ResourceApproaches(new[] { origin }, budget, miningTool, token: token);

        static Dictionary<(int x, int y), (int junction, int cost)> ResourceApproaches(
            IReadOnlyList<(int x, int y)> spine, int budget, (int power, float swingFrames)? miningTool,
            IReadOnlyCollection<(int x, int y)> destinations = null, CancellationToken token = default, bool dry = false)
        {
            var costs = new Dictionary<(int x, int y), (int junction, int cost)>();
            var pending = destinations == null ? null : new HashSet<(int x, int y)>(destinations);
            var settled = destinations == null ? null : new Dictionary<(int x, int y), (int junction, int cost)>();
            var queue = new PriorityQueue<(int x, int y), int>();
            var terrainCosts = new Dictionary<(int, int), StepPrice>();
            StepPrice Terrain((int x, int y) cell)
            {
                if (terrainCosts.TryGetValue(cell, out var cached)) return cached;
                var (x, y) = cell;
                bool eligible = WorldGen.InWorld(x, y, 4) && !TerrainInspection.UndergroundDesertWall(x, y);
                if (eligible && dry) eligible = !HeadInLiquid(x, y);
                if (eligible && miningTool.HasValue)
                    eligible = !Predicates.IsAnyLiquid(x, y) && !Predicates.IsAnyLiquid(x, y - 1)
                        && !Predicates.IsAnyLiquid(x, y - 2);
                return terrainCosts[cell] = eligible ? PrepareStepCost(x, y, miningTool.GetValueOrDefault()) : new StepPrice(Impassable);
            }
            bool Passable(StepPrice terrain)
                => terrain.fixedCost < 0 && (miningTool.HasValue || terrain.digFrames == 0);
            for (int i = 0; i < spine.Count; i++)
                if (Passable(Terrain(spine[i])) && costs.TryAdd(spine[i], (i, 0))) queue.Enqueue(spine[i], 0);

            var neighbors = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
            while (queue.TryDequeue(out var cell, out int cost))
            {
                token.ThrowIfCancellationRequested();
                var source = costs[cell];
                if (source.cost != cost) continue;
                if (pending?.Remove(cell) == true)
                {
                    settled.Add(cell, source);
                    if (pending.Count == 0) break;
                }
                foreach (var (dx, dy) in neighbors)
                {
                    var next = (x: cell.x + dx, y: cell.y + dy);
                    var terrain = Terrain(next);
                    if (!Passable(terrain)) continue;
                    int edge = terrain.digFrames > 0 ? StepCost(next.x, next.y, cell.x, cell.y, terrain)
                        : (dx != 0 ? MoveSide + AirCost(next.x, next.y, dx) : MoveDown + MoveUp) + MediumExtra(next.x, next.y);
                    if (edge == Impassable) continue;
                    int nextCost = cost + edge;
                    if (nextCost > budget || costs.TryGetValue(next, out var previous) && previous.cost <= nextCost) continue;
                    costs[next] = (source.junction, nextCost);
                    queue.Enqueue(next, nextCost);
                }
            }
            if (settled != null) return settled;
            foreach (var cell in new List<(int x, int y)>(costs.Keys))
                if (Terrain(cell).digFrames > 0 || !CellKind.Stands(cell.x, cell.y)) costs.Remove(cell);
            return costs;
        }

        static int StandPenalty(Cell kind)
        {
            // StepCost 已计入途中必要的搭建，跳落途经的每一格不必再造落脚点。
            return kind == Cell.Lava ? Impassable : 0;
        }

        // 建场那一刻身上有没有方块。DropLands 是【逐格】调的(110万格),
        // 在里面扫 58 格背包会把建场从 1.5s 拖成几十秒。所以和 pickPower 一样,建场前取一次

        // 全身上下最好的镐力。【背包也算】-- 只扫热键栏的话镐在背包里就等于 pickPower=0,
        // 所有要挖的格变 Impassable,Dijkstra 到不了地狱 = "没找到路线"
        public static int BestPickPower() => ReadMiningTool().power;

        internal static (int power, float swingFrames) ReadMiningTool(int requiredPower = -1)
        {
            var pl = FieldPlayer;
            if (pl == null) return default;
            int power = 0;
            float swingFrames = 0;
            for (int i = 0; i < 54 && i < pl.inventory.Length; i++)
            {
                var it = pl.inventory[i];
                if (it == null || it.IsAir || it.pick <= 0 || requiredPower >= 0 && it.pick != requiredPower) continue;
                float frames = it.useTime * pl.pickSpeed;
                if (it.pick < power || it.pick == power && frames >= swingFrames) continue;
                power = it.pick;
                swingFrames = frames;
            }
            return (power, swingFrames);
        }

        readonly record struct StepPrice(int fixedCost, int digFrames = 0, int top = 0, int bottom = 0, int hazard = 0, int left = -1)
        {
            public int Mining(bool horizontal, bool up) => horizontal ? digFrames : up ? top : bottom;
        }

        static StepPrice PrepareStepCost(
            int cx, int cy, (int power, float swingFrames) miningTool, System.Func<int, int, int> mineFrames = null,
            AgentControlPolicy control = null)
        {
            control ??= AgentTools.Control;
            if (miningTool.power>0 && !StateSpacePlanner.PreserveTerrain && !VanillaNavBridge.Enabled)
            {
                if (cx<1 || cy<2 || cx>=Main.maxTilesX || cy>=Main.maxTilesY) return new(Impassable);
                for (int x=cx-1;x<=cx;x++)
                for (int y=cy-2;y<=cy;y++)
                {
                    if (control.ForbiddenAt(ControlBehavior.Navigation,x,y) || IsLava(x,y)
                        || WorldGen.IsLockedDoor(x,y)) return new(Impassable);
                    var tile=Main.tile[x,y];
                    if (tile.HasUnactuatedTile && tile.TileType is TileID.PressurePlates or TileID.WeightedPressurePlate)
                        return new(PlateCost);
                }
                var a=ColumnMiningFrames(cx-1,cy,miningTool,mineFrames,control);
                var b=ColumnMiningFrames(cx,cy,miningTool,mineFrames,control);
                if (a.total>=DigTable.Unmineable || b.total>=DigTable.Unmineable) return new(Impassable);
                int total=a.total+b.total;
                return new(-1,total,a.top+b.top,a.bottom+b.bottom,HazardCost(cx,cy,total>0),a.total);
            }
            for (int row = 0; row < 3; row++)
            {
                if (control.ForbiddenAt(ControlBehavior.Navigation, cx, cy - row)) return new(Impassable);
                if (control.ForbiddenAt(ControlBehavior.Mining, cx, cy - row)
                    && SolidAnyShape(cx, cy - row)) return new(Impassable);
            }
            // 岩浆=重开,所以是【真禁行】不是"贵"。以前记的是有限高价,绕路一贵线就直接从岩浆里穿过去。
            // 而且人有 3 格高:只看脚下那格,贴着岩浆面走(头胸泡在里面)照样算干燥。
            for (int r = 0; r < 3; r++)
            for (int dx = -1; dx <= 1; dx++)
                if (IsLava(cx + dx, cy - r)) return new(Impassable);
            // 压力板踩下去就触发,有的连着岩浆陷阱。能绕就绕,绕不开也别当免费。
            for (int r = 0; r < 3; r++)
            {
                int py2 = cy - r;
                if (py2 < 0 || py2 >= Main.maxTilesY || cx < 0 || cx >= Main.maxTilesX) continue;
                var pt = Main.tile[cx, py2];
                if (pt.HasTile && (pt.TileType == TileID.PressurePlates || pt.TileType == TileID.WeightedPressurePlate))
                    return new(PlateCost);
            }
            // 人 3 行高,只看脚下会把烟囱当免费爬。斜砖只在脚那行豁免(胸口一块斜砖就卡住);
            // 上锁的门另判:MineableWith 说能挖,可神庙门没钥匙砸不开
            for (int r = 0; r < 3; r++)
            {
                int dy2 = cy - r;
                if (dy2 < 0 || dy2 >= Main.maxTilesY || cx < 0 || cx >= Main.maxTilesX) continue;
                if (WorldGen.IsLockedDoor(cx, dy2)) return new(Impassable);
            }

            // 数出到底要挖几格,不只是"要不要挖":身体 3 行高,横着进一格得挖 1~3 格,价钱差 3 倍。
            // 一律按一格收费的话,一层薄壳和三层实心同价,场就分不出该从哪儿破。
            int digFrames = 0, top = 0, bottom = 0;
            int height = PartialFooting(cx, cy) ? 4 : 3;
            for (int r = 0; r < height; r++)
            {
                bool solid = r == 0 ? PathPlanner.IsBlockPublic(cx, cy) : SolidAnyShape(cx, cy - r);
                if (!solid) continue;
                int frames = mineFrames?.Invoke(cx, cy - r)
                    ?? DigTable.NominalMineFrames(cx, cy - r, miningTool.power, miningTool.swingFrames);
                if (frames >= DigTable.Unmineable) return new(Impassable);
                if (r >= 2) top += frames;
                if (r == 0) bottom = frames;
                digFrames += frames;
            }
            bool needsMining = digFrames > 0 || !ColumnOpen(cx - 1, cy) && !ColumnOpen(cx + 1, cy);
            int hazard = HazardCost(cx, cy, needsMining);
            if (needsMining)
            {
                var left = ColumnMiningFrames(cx - 1, cy, miningTool, mineFrames, control);
                var right = ColumnMiningFrames(cx + 1, cy, miningTool, mineFrames, control);
                var side = left.total <= right.total ? left : right;
                if (side.total < DigTable.Unmineable)
                    return new(-1, digFrames > 0 ? digFrames : side.total, top + side.top, bottom + side.bottom, hazard);
                if (digFrames > 0) return new(-1, digFrames, DigTable.Unmineable, DigTable.Unmineable, hazard);
                if (!CellKind.Stands(cx, cy)) return new(Impassable);
            }
            return new(-1, hazard: hazard);
        }


        static int HazardCost(int cx, int cy, bool mining)
        {
            int reach = mining ? 3 : 1;
            for (int x = cx - reach; x <= cx + reach; x++)
                for (int y = cy - reach - 1; y <= cy + 1; y++)
                {
                    if (!WorldGen.InWorld(x, y, 1)) continue;
                    var t = Main.tile[x, y];
                    if (!mining && VanillaContactRegion.Hazard(x,y)) return PlateCost;
                    if (!t.HasUnactuatedTile || t.TileType == TileID.PressurePlates || !NavigationHazards.IsTrap(t.TileType)) continue;
                    if (System.Math.Abs(x - cx) <= 1 && y >= cy - 2 || t.TileType == TileID.RollingCactus)
                        return PlateCost;
                }
            return 0;
        }

        static int StepCost(int cx, int cy, int nx, int ny, StepPrice cellCost, Cell? cellKind = null, int flightRange = 0)
        {
            if (cellCost.fixedCost >= 0) return cellCost.fixedCost;
            bool horizontal = cx != nx;
            if (cellCost.left>=0)
            {
                int cut=horizontal ? cx<nx ? cellCost.left : cellCost.digFrames-cellCost.left
                    : cy<ny ? cellCost.top : cellCost.bottom;
                if (cut>0 && cy<=ny && (NavigationHazards.ReleasesFallingBlock(cx,cy-2)
                    || NavigationHazards.ReleasesFallingBlock(cx-1,cy-2))) return Impassable;
                int travel=horizontal || cy<ny ? 4 : MoveDown;
                if (horizontal && flightRange == 0 && cellCost.digFrames == 0
                    && (cellKind ?? CellKind.Of(cx, cy)) is Cell.Build or Cell.Pillar)
                    travel += System.Math.Min(JPlaceUp, AirCost(cx, cy, cx - nx));
                return travel+cut+cellCost.hazard+MediumExtra(cx,cy);
            }
            bool wall = cellCost.digFrames > 0;
            if (wall)
            {
                if (cy <= ny && NavigationHazards.ReleasesFallingBlock(cx, cy - (PartialFooting(cx, cy) ? 3 : 2))) return Impassable;
                int mining = cellCost.Mining(horizontal, cy < ny);
                if (mining >= DigTable.Unmineable) return Impassable;
                if (cy < ny && NavigationHazards.ReleasesFallingBlock(cx - 1, cy - 2)
                    && NavigationHazards.ReleasesFallingBlock(cx + 1, cy - 2)) return Impassable;
                int edge = mining + (horizontal ? 0 : cy < ny ? DigUpLift : MoveDown);
                if (horizontal) edge = System.Math.Max(edge, MoveSide);
                return edge + MediumExtra(cx, cy) + cellCost.hazard;
            }
            if (VanillaNavBridge.Enabled)
                return (horizontal ? MoveSide : cy > ny ? MoveDown : MoveUp) + MediumExtra(cx, cy) + cellCost.hazard;
            // 进这一格要不要自己造落脚点,由 CellKind 一处说了算。原来三个方向各判各的
            // (往下 DropLands、往上 nearSupport、横向不判),同一格在不同方向价钱不一样。
            var kind = cellKind ?? CellKind.Of(cx, cy);
            int buildCost = kind == Cell.Build ? JPlaceUp : kind == Cell.Pillar ? PillarUp : 0;
            if (flightRange>0 && kind!=Cell.Lava && (horizontal || cy<ny))
            {
                int cost = horizontal ? MoveSide + AirCost(cx,cy,nx-cx,flightRange) : MoveUp;
                return cost + MediumExtra(cx,cy) + cellCost.hazard;
            }

            int baseCost;
            if (horizontal) baseCost = MoveSide + buildCost;
            else if (cy > ny)
            {
                // y+ is down。掉下去便宜的【前提是掉得到底】:落得住才是 MoveDown,
                // 落不住就得自己铺一路下去,那是平台梯/柱子的价。
                baseCost = DropLands(cx, cy) ? MoveDown : MoveDown + buildCost;
            }
            else
            {
                // 往上:一跳只能上 JumpReach 格,且要有东西垫脚。超出跳跃范围就只能自己搭,
                // 价按锚不锚得住分档。不加这条,天空就是全图最便宜的高速路(曾在 823,283 砌塔)
                baseCost = MoveUp;
                bool nearSupport = false;
                for (int d = 1; d <= JumpReach + 1; d++)
                    if (PathPlanner.IsFloorPublic(cx, cy + d)) { nearSupport = true; break; }
                if (!nearSupport) baseCost = MoveUp + buildCost;
            }
            // air penalty ONLY on HORIZONTAL entry into open air, that's "flying sideways", which doesn't exist.
            // VERTICAL moves are exempt: falling is the cheap intended descent, and climbing/jumping straight up a
            // wall face has the feet briefly unsupported too, penalizing it made an 18-cell climb-around (1458)
            // cost more than digging through the wall (1440), which is backwards.
            if (horizontal) baseCost += AirCost(cx, cy, nx - cx);
            return baseCost + MediumExtra(cx, cy) + cellCost.hazard;
        }

        // 从 (x,y) 掉下去,落不落得住。探到实处/平台=落得住;探完 DropProbe 还没底=不算,那是无底洞。
        //
        static bool DropLands(int x, int y)
        {
            for (int k = 1; k <= DropProbe; k++)
            {
                int yy = y + k;
                if (yy >= Main.maxTilesY) return false;
                if (IsLava(x, yy)) return false;
                if (PathPlanner.IsFloorPublic(x, yy) || SolidAnyShape(x, yy)) return true;
            }
            return false;
        }
        const int DropProbe = 24;   // 比一次自由落体够用的深度;探太深每格都做会拖垮 110 万格的场

        // 放得住吗。【判据跟着料走】:
        //   平台 -> PlatformAnchor:原版还允许借周围有前景图格的地方落台。
        //   方块 -> BlockAnchor:只认【四邻】的实心,背景墙【也认】(严格在邻域,不在墙)
        public static bool AnchorFor(int x, int y)
            => !IsLava(x, y) && PlatformAnchor(x, y);

        // 方块放得住吗。四邻(不含斜角)有实心,【或者本格有背景墙】。
        //
        // 【墙这一条是必须的】。原来借用 ItemUseCoordinator.HasAnchor,可那份是给【绳子】
        // 写的(注释写着"绳子只能从已有绳子或天花板往下接"),绳子不认墙。拿它当方块的判据,
        // 在有墙的地方会把放得下的格判成放不下。地狱要塞(Ruined Houses)就是【有墙又有岩浆】的
        // 地形,正好踩中:场说不可达,人却明明能在那儿架方块过去。
        public static bool BlockAnchor(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return false;
            // 本格有背景墙就锚得住。墙是贴在这一格上的,不用看邻居
            if (Main.tile[x, y].WallType > 0) return true;
            int[] dx = { 0, 0, -1, 1 }, dy = { -1, 1, 0, 0 };
            for (int i = 0; i < 4; i++)
            {
                int nx = x + dx[i], ny = y + dy[i];
                if (nx < 0 || ny < 0 || nx >= Main.maxTilesX || ny >= Main.maxTilesY) continue;
                var t = Main.tile[nx, ny];
                if (!t.HasTile) continue;
                // 实心和平台都撑得住方块;草/藤那些 tileCut 的撑不住
                if (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType]) return true;
            }
            return false;
        }

        public static bool PlatformAnchor(int x, int y)
        {
            if (!WorldGen.InWorld(x, y, 1)) return false;
            for (int nx = x - 1; nx <= x + 1; nx++)
                for (int ny = y - 1; ny <= y + 1; ny++)
                {
                    var tile = Main.tile[nx, ny];
                    int distance = System.Math.Abs(nx - x) + System.Math.Abs(ny - y);
                    if (distance <= 1 && tile.WallType > 0) return true;
                    if (distance == 1 && PhysicsSimulator.PreviewPlatform(nx, ny)) return true;
                    if (tile.HasTile && !PhysicsSimulator.Excavated(nx, ny)) return true;
                }
            return false;
        }

        // 3 body rows of column c are open at stand height cy (feet row keeps the slope/half footing exemption)
        static bool ColumnOpen(int c, int cy)
            => !PathPlanner.IsBlockPublic(c, cy) && !SolidAnyShape(c, cy - 1) && !SolidAnyShape(c, cy - 2);

        static (int total, int top, int bottom) ColumnMiningFrames(int c, int cy, (int power, float swingFrames) miningTool,
            System.Func<int, int, int> mineFrames, AgentControlPolicy control)
        {
            int total = 0, top = 0, bottom = 0;
            for (int r = 0; r < 3; r++)
            {
                int y = cy - r;
                if (!SolidAnyShape(c, y)) continue;
                if (control.ForbiddenAt(ControlBehavior.Mining, c, y)) return (DigTable.Unmineable, 0, 0);
                int frames = mineFrames?.Invoke(c, y)
                    ?? DigTable.NominalMineFrames(c, y, miningTool.power, miningTool.swingFrames);
                if (frames >= DigTable.Unmineable) return (DigTable.Unmineable, 0, 0);
                if (r == 2) top = frames;
                if (r == 0) bottom = frames;
                total += frames;
            }
            return (total, top, bottom);
        }

        // solid of ANY shape (full, slope, half-brick), what the body envelope collides with above the feet row
        static bool SolidAnyShape(int x, int y)
        {
            // 越界当实心(和别处相反):场的边界外不许走
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return true;
            return Predicates.IsWall(x, y);
        }

        // slope/half-brick in the feet cell: standable, but the feet ride 6-16px up inside the row
        static bool PartialFooting(int x, int y)
        {
            if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) return false;
            var t = Main.tile[x, y];
            return Predicates.IsWall(x, y)
                && ((int)t.Slope != 0 || t.IsHalfBlock);
        }

        // Cost of stepping sideways into open air. Two factors, both real costs (NO judgement here, the field weighs
        // "float across" vs "go down the slope and back up" itself; we only price floating honestly):
        //   • DEPTH h: how far below is the floor. Small h (a sub-jump dip, ≤ FreeAir≈9) is free, a real jump clears it.
        //   • SPAN L: how many cells of CONTINUOUS sideways air lie ahead in the travel direction before the ground
        //     returns. A long unsupported horizontal run is what the body physically can't do (no walk/jump crosses 13
        //     blank cells), the longer the span, the costlier per cell, so a long float's TOTAL price climbs past the
        //     down-slope-and-up alternative and the field switches to descending. A short span (≤ a jump's reach) stays
        //     cheap so narrow pits are still floated/jumped. Span dominates depth: a deep-but-narrow chasm is jumpable;
        //     a long shallow ledge-gap is the thing to avoid sailing over.
        static int AirCost(int cx, int cy, int dir, int flightRange = 0)
        {
            int h = MaxAirProbe;
            for (int d = 1; d <= MaxAirProbe; d++)
                if (PathPlanner.IsFloorPublic(cx, cy + d)) { h = d; break; }
            if (h <= FreeAir) return 0;                       // shallow dip a jump clears → free, regardless of span
            // span: continuous sideways air ahead before the floor (at this row's reach) returns
            int span = 0;
            for (int s = 1; s <= AirSpanProbe; s++)
            {
                int tx = cx + dir * s;
                bool airHere = !PathPlanner.IsBlockPublic(tx, cy) && !PathPlanner.IsFloorPublic(tx, cy + 1);
                if (!airHere) break;
                span++;
            }
            float hp = h - FreeAir;
            float depthW = AirCap * hp / (hp + AirSat);        // saturating depth term (unchanged shape)
            // span term: per-cell cost grows with span so a long float is super-linear in total. AirSpanFree cells are
            // free (a jump's horizontal reach); beyond that each cell costs AirSpanK*(span-AirSpanFree).
            float spanExtra = AirSpanK * System.Math.Max(0,span - System.Math.Max(AirSpanFree,flightRange));
            return (int)(depthW + spanExtra);
        }

        static (List<(int, int)>, int) DescendPath(Dictionary<(int, int), int> field, int sx, int sy, int gx, int gy,
            bool quiet = false, int maxSteps = 20000)
        {
            var path = new List<(int, int)>();
            int breaks = 0;
            var cur = (sx, sy);
            if (!field.ContainsKey(cur)) return (path, breaks);
            var miningTool = MiningToolFor(field);

            var seen = new HashSet<(int, int)>();
            var neighbors = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) };
            for (int step = 0; step < maxSteps; step++)
            {
                path.Add(cur);
                if (cur == (gx, gy) || step + 1 == maxSteps) break;
                if (!seen.Add(cur)) break;
                // pick the neighbor that reconstructs the Dijkstra-optimal path: minimize (cost OF this step) +
                // (neighbor's remaining cost to goal). Using only field[n] ignores the step cost, so the greedy walk
                // can slide onto a cheap-looking neighbor via an expensive edge (e.g. a horizontal hop into deep air)
                //, drawing a route the field never actually priced that way.
                int bestTotal = int.MaxValue; var best = cur;
                foreach (var (dx, dy) in neighbors)
                {
                    var n = (cur.Item1 + dx, cur.Item2 + dy);
                    if (!field.TryGetValue(n, out int dn)) continue;
                    int sc0 = StepCost(n.Item1, n.Item2, cur.Item1, cur.Item2, PrepareStepCost(n.Item1, n.Item2, miningTool), flightRange: FlightRangeOf(field));
                    if (sc0 == Impassable) continue;   // int.MaxValue + dn 会溢出成大负数,那一格反而变成"最优"
                    int total = sc0 + dn;
                    if (total < bestTotal) { bestTotal = total; best = n; }
                }
                if (best == cur) break;
                cur = best;
            }
            // per-step cost breakdown for a small probe (a few dozen cells with a wall in the middle): show why the
            // field picked THIS route, direction, walk vs dig, the air penalty, and the running field value.
            if (!quiet && path.Count <= 3000)
            {
                int walk = 0, dig = 0;
                for (int i = 1; i < path.Count; i++)
                {
                    var (px, py) = path[i - 1];
                    var (cxk, cyk) = path[i];
                    bool wall = PathPlanner.IsBlockPublic(cxk, cyk);
                    bool down = cyk > py;
                    string dir = cxk != px ? (cxk > px ? "R" : "L") : (down ? "D" : "U");
                    int sc = StepCost(cxk, cyk, px, py, PrepareStepCost(cxk, cyk, miningTool));
                    int air = (!wall && !down) ? AirCost(cxk, cyk, cxk - px) : 0;
                    if (wall) dig++; else walk++;
                    DiagLog.Trc($"[maze-step] {i} {dir} ({cxk},{cyk}) {(wall ? "DIG" : "walk")} stepCost={sc} air={air} field={field[path[i]]}");
                }
                DiagLog.Trc($"[maze-detail] len={path.Count} walk={walk} dig={dig} totalCost={(field.TryGetValue((sx, sy), out int tc) ? tc : -1)}");
            }
            return (path, breaks);
        }

        static void DrawHeatmap(Dictionary<(int, int), int> field, int sx, int sy, int gx, int gy)
        {
            // normalize by the start cell's cost so the gradient spreads across the actual start→goal range;
            // cells farther than start clamp to red. (using global max washes everything green, a few far
            // dig-heavy cells blow up the scale.)
            float scale = field.TryGetValue((sx, sy), out int sc) && sc > 0 ? sc : 1f;
            var tiles = new List<(int, int, Color)>();
            foreach (var kv in field)
            {
                float t = System.Math.Min(1f, kv.Value / scale);
                var c = new Color(t, 1f - t, 0.2f) * 0.5f;
                tiles.Add((kv.Key.Item1, kv.Key.Item2, c));
            }
            DiagLog.Write($"[maze-field] fieldSize={field.Count} scale={scale} startInField={field.ContainsKey((sx, sy))}");
            PathVisSystem.SetTiles(tiles);
        }

        public override void AddRecipes()
        {
            CreateRecipe().AddIngredient(ItemID.DirtBlock, 1).AddTile(TileID.WorkBenches).Register();
        }
    }

    // 【场跟着世界走】。mod 不会因为退出世界而重载,不清的话第二局拿着第一局的地形当罗盘,
    // 而它只在铺完桥那一处作废 -- 于是"必须 /build 一次才正常"
    public class MazeWandSystem : Terraria.ModLoader.ModSystem
    {
        public override void PostUpdateEverything() => MazeWand.ExpireInitialFields();
        public override void OnWorldUnload()
        {
            MazeWand.ClearInitialFields();
            MazeWand.InvalidateField();
        }
    }
}
