using System.Collections.Generic;
using Terraria;

namespace TerraBlind
{
    // 贪心走不动的那一刻,让 A* 接手一小段。
    //
    // 贪心的理论缺陷只有一个:它拒绝任何"先变差"的路,所以物理候选全不降 H 时必然原地弹。
    // 而 A* 不要求中间每步都变好。坑会被整个展开,再从真出口出去。
    //
    // 只在【卡住那一帧】用,而且只搜出坑那一小段,不搜到终点:
    // 贪心在别处好用得很(连贯、免疫地形变化、成本与距离无关),没有理由整段换掉。
    public static class TrapEscape
    {
        // 逃生目标要比当前 H 低这么多才算"真出去了"。低太少可能还在同一个坑里
        const int MinDrop = 60;
        // 预算只当【最后的保险】,正常情况碰不到。
        // 真正的终止条件是 open 表空。搜索空间穷尽,数学上确定不可达,不含任何拍脑袋的阈值。
        // 它能空掉的前提是 coarseStates(一格只留一个状态);带速度时同一格囤几百个变体,open 永远不空。
        const int Budget = 20000;

        sealed class ActorState
        {
            public int _fails;
            public int _lastH = int.MinValue;
            public System.Threading.Tasks.Task<StateSpacePlanner.SSResult> _search;
            public System.Threading.CancellationTokenSource _searchCancellation;
            public int _generation;
            public int _searchGeneration;
            public float _startPx;
            public float _startPy;
            public float _startVx;
            public long _searchStartedAt;
            public bool _holdingAnchor;
            public readonly HashSet<(int, int)> heldAnchors = new();
            public (int x, int y) _reqAt;
            public (int x, int y) _reqTo;
            public int _reqH;
            public int _reqTH;
        }

        static readonly HostedAgentState<ActorState> actorStates = new();
        static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

        static ref int _fails => ref BotState._fails;
        const int MaxFails = 3;
        static ref int _lastH => ref BotState._lastH;   // 上次脱困时的 H,用来判断"是不是真出去了"

        static ref System.Threading.Tasks.Task<StateSpacePlanner.SSResult> _search => ref BotState._search;
        static ref System.Threading.CancellationTokenSource _searchCancellation => ref BotState._searchCancellation;
        static ref int _generation => ref BotState._generation;
        static ref int _searchGeneration => ref BotState._searchGeneration;
        static ref float _startPx => ref BotState._startPx;
        static ref float _startPy => ref BotState._startPy;
        static ref float _startVx => ref BotState._startVx;
        static ref long _searchStartedAt => ref BotState._searchStartedAt;
        static ref bool _holdingAnchor => ref BotState._holdingAnchor;
        static HashSet<(int, int)> heldAnchors => BotState.heldAnchors;
        static ref (int x, int y) _reqAt => ref BotState._reqAt;
        static ref (int x, int y) _reqTo => ref BotState._reqTo;
        static ref int _reqH => ref BotState._reqH;
        static ref int _reqTH => ref BotState._reqTH;

        public static bool Busy => _search != null;
        internal static bool Computing => _search?.Status == System.Threading.Tasks.TaskStatus.Running;

        public static void Reset()
        {
            CancelSearch();
            _fails = 0; _lastH = int.MinValue;
            heldAnchors.Clear();
        }

        internal static void CancelDepartedSearch(Player player)
        {
            if (!Busy || !StateSpacePlanner.ExecRunning || AtSearchStart(player, _startPx, _startPy)) return;
            DiagLog.Write($"[escape] superseded by movement from {_reqAt} actor={player.whoAmI}");
            CancelSearch();
        }

        static bool AtSearchStart(Player player, float x, float y)
            => System.MathF.Abs(player.position.X - x) <= .125f && System.MathF.Abs(player.position.Y - y) <= .01f;

        static void CancelSearch()
        {
            var search = _search;
            var source = _searchCancellation;
            _search = null; _searchCancellation = null;
            source?.Cancel();
            if (search != null)
                _ = search.ContinueWith(task => { _ = task.Exception; source?.Dispose(); }, System.Threading.Tasks.TaskScheduler.Default);
            else source?.Dispose();
            _holdingAnchor = false;
            _generation++;
        }

        internal static bool WaitingAtAnchor(Player player)
        {
            if (!Busy || !_holdingAnchor) return false;
            if (player.velocity != Microsoft.Xna.Framework.Vector2.Zero || player.suffocating || player.lavaWet
                || System.MathF.Abs(player.position.X - _startPx) > .01f
                || System.MathF.Abs(player.position.Y - _startPy) > .01f
                || System.Diagnostics.Stopwatch.GetElapsedTime(_searchStartedAt).TotalSeconds >= 1.5)
            { _holdingAnchor = false; return false; }
            if (heldAnchors.Add(_reqAt)) DiagLog.Write($"[escape] holding search anchor {_reqAt}");
            return true;
        }

        // 主线程每帧调:后台搜完了就在这儿派发。派发必须在主线程。DispatchPlan 会动执行器
        public static bool Poll()
        {
            if (_search == null || !_search.IsCompleted) return false;
            var search = _search;
            var p = Main.LocalPlayer;
            if (_searchGeneration == _generation && search.IsCompletedSuccessfully && search.Result.Found
                && p.velocity.Y != 0f && p.velocity.X == _startVx
                && p.position.X == _startPx && p.position.Y == _startPy
                && System.Diagnostics.Stopwatch.GetElapsedTime(_searchStartedAt).TotalSeconds < 1.5)
            {
                DiagLog.Trc($"[escape] awaiting settled launch at={_reqAt} vy={p.velocity.Y}");
                return false;
            }
            _search = null;
            _searchCancellation?.Dispose(); _searchCancellation = null;
            if (_searchGeneration != _generation)
            {
                DiagLog.Write("[escape] discard reset search");
                return false;
            }
            if (search.IsCanceled) return false;
            var res = search.GetAwaiter().GetResult();
            if (res.Found && (!AtSearchStart(p, res.StartPx, res.StartPy)
                || System.MathF.Abs(p.velocity.X - _startVx) > .01f || p.velocity.Y != 0f))
            {
                DiagLog.Write($"[escape] discard moved start d=({p.position.X - res.StartPx:0.##},{p.position.Y - res.StartPy:0.##}) vx={_startVx:0.##}->{p.velocity.X:0.##} vy={p.velocity.Y:0.##} steps={res.Steps.Count}");
                return false;
            }
            // 【只认 Found】。partial 的落点常常就是起点本身(死胡同里 A* 哪都去不了),
            // 派发出去人绕一圈回原地,下一周期一模一样。那是把贪心的死循环换成 A* 的死循环。
            if (!res.Found || res.Steps.Count == 0)
            {
                _fails++;
                DiagLog.Write($"[escape] A* 搜不出 ({_reqAt.x},{_reqAt.y})→({_reqTo.x},{_reqTo.y}) exp={res.Expansions} partial={res.Partial} 失败{_fails}/{MaxFails}");
                return false;
            }
            _fails = 0;
            _lastH = _reqH;
            if (res.EscapeRouteCost is int score)
            {
                _reqTo = (res.GoalWx, res.GoalWy);
                _reqTH = score;
            }
            EventLog.W(Ev.Plan, $"ESCAPE ({_reqAt.x},{_reqAt.y})H{_reqH} 贪心走不动 → A* 带到 ({_reqTo.x},{_reqTo.y})H{_reqTH} 降{_reqH - _reqTH} steps={res.Steps.Count} exp={res.Expansions}");
            Chatter.Say($"[TerraBlind] 卡点脱困:A* → ({_reqTo.x},{_reqTo.y}) 降 H {_reqH - _reqTH}", 120, 220, 255);
            // 【A* 说话时承诺闭嘴】。承诺是贪心走不动时的兜底,A* 一旦给出真路线它就过期了:
            // 实测 A* 把人带到 H1020,旧承诺没清,接着每帧覆盖贪心把人推回 H1567,A* 再原路捞回来。
            Commitment.Clear();
            StateSpacePlanner.DispatchPlan(res);
            return true;
        }

        // 卡住的那一帧调。成功派发了一段 A* 路就返回 true,调用方直接 return
        public static bool TryEscape(Dictionary<(int, int), int> field, int curCx, int curCy, int curH,
                                     int goalWx, int goalWy)
            => TryEscape(field, curCx, curCy, curH, goalWx, goalWy, preferLocalExit: false);

        internal static bool TryLocalEscape(Dictionary<(int, int), int> field, int curCx, int curCy, int curH, int goalWx, int goalWy)
            => TryEscape(field, curCx, curCy, curH, goalWx, goalWy, preferLocalExit: true);

        internal static bool TryHazardDetour(Dictionary<(int, int), int> field, int curCx, int curCy, int curH, int goalWx, int goalWy)
            => TryEscape(field, curCx, curCy, curH, goalWx, goalWy, preferLocalExit: true, hazardDetour: true);

        internal static bool TryPressurePlateApproach(Dictionary<(int, int), int> field, int curCx, int curCy, int curH,
            NavigationHazards.Trap plate, System.Func<Microsoft.Xna.Framework.Vector2, bool> canReach)
            => TryEscape(field, curCx, curCy, curH, plate.X, plate.Y, preferLocalExit: true,
                hazardDetour: true, landingGoal: canReach);

        static bool TryEscape(Dictionary<(int, int), int> field, int curCx, int curCy, int curH,
                              int goalWx, int goalWy, bool preferLocalExit, bool hazardDetour = false,
                              System.Func<Microsoft.Xna.Framework.Vector2, bool> landingGoal = null)
        {
            int minDrop = preferLocalExit ? 1 : MinDrop;
            if (Busy || curH < minDrop) return false;
            // H 比上次卡的时候明显低了 = 中间真出去过,这是个新坑,失败计数重新开始。
            // 不清的话:一趟里前面某个坑用光了 3 次机会,后面所有坑都不再尝试
            if (_lastH != int.MinValue && curH < _lastH - MinDrop) _fails = 0;
            if (_fails >= MaxFails) return false;

            // PickTarget 里已经打了具体原因(可达区多大、区内最低 H 多少),这儿不再重复
            bool nearbyGoal = hazardDetour && System.Math.Max(System.Math.Abs(goalWx - curCx), System.Math.Abs(goalWy - curCy)) <= 24
                && field.ContainsKey((goalWx, goalWy));
            var p = Main.LocalPlayer;
            bool breathableRoute = RecedingNav.BreathableRoute;
            bool searchForExit = !hazardDetour && curH != int.MaxValue
                && (preferLocalExit || breathableRoute || StateSpacePlanner.PreserveTerrain && NavigationGrapple.EquippedHook(p) != null);
            int baseline = preferLocalExit && searchForExit ? StateSpacePlanner.BestRecentCost(field, curH) : curH;
            int? exitLimit = searchForExit ? System.Math.Max(0, baseline - minDrop) : null;
            var penalties = searchForExit ? StateSpacePlanner.CaptureLandingPenalties() : null;
            (int x, int y)? t = landingGoal != null || searchForExit || nearbyGoal ? (goalWx, goalWy) : hazardDetour
                ? PickHazardExit(field, curCx, curCy)
                : PickTarget(field, curCx, curCy, curH, preferLocalExit, minDrop);
            if (t == null) return false;
            var target = t.Value;
            int tH = exitLimit ?? field.GetValueOrDefault(target, curH);

            _reqAt = (curCx, curCy); _reqTo = (target.x, target.y); _reqH = curH; _reqTH = tH;
            int tx = target.x, ty = target.y;
            var start = (p.position.X, p.position.Y, p.velocity.X);
            (_startPx, _startPy, _startVx) = start;
            _searchStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            _holdingAnchor = !preferLocalExit && p.velocity == Microsoft.Xna.Framework.Vector2.Zero && !heldAnchors.Contains(_reqAt);
            _searchGeneration = _generation;
            _searchCancellation = new System.Threading.CancellationTokenSource();
            var cancellation = _searchCancellation.Token;
            _search = WorldNavigationWork.Run(worldToken =>
            {
                using var linked = System.Threading.CancellationTokenSource.CreateLinkedTokenSource(cancellation, worldToken);
                try { return StateSpacePlanner.PlanWithCancellation(linked.Token, tx, ty, start,
                    fieldGoalWx: hazardDetour && landingGoal == null ? goalWx : -1,
                    fieldGoalWy: hazardDetour && landingGoal == null ? goalWy : -1,
                    maxExp: hazardDetour ? 3000 : Budget, goalSnapCap: 0, coarseStates: true, actor: p,
                    escapeField: searchForExit ? field : null, escapeCostLimit: exitLimit, landingPenalties: penalties,
                    landingGoal: landingGoal, breathableRoute: breathableRoute && !hazardDetour); }
                catch (System.OperationCanceledException) { throw; }
                catch (System.Exception e) { DiagLog.Write($"[escape] A* EXC {e.Message}"); return new StateSpacePlanner.SSResult(); }
            });
            DiagLog.Write(landingGoal != null ? $"[nav-hazard] search_disarm_stand from=({curCx},{curCy}) plate=({tx},{ty})" : searchForExit
                ? $"[escape] A* searching from ({curCx},{curCy}) for a reachable landing H<={exitLimit}"
                : $"[escape] A* 后台开搜 ({curCx},{curCy})→({tx},{ty})");
            return false;   // 这一帧没有路可派;调用方走 Commitment 兜底
        }

        static (int, int)? PickHazardExit(Dictionary<(int, int), int> field, int cx, int cy)
        {
            var p = Main.LocalPlayer;
            var traps = RecedingNav.HazardSnapshot;
            if (traps is not { Length: > 0 }) return null;
            var obstacle = System.Linq.Enumerable.MinBy(traps,
                tile => System.Math.Abs(cx - tile.X) + System.Math.Abs(cy - tile.Y));
            int direction = cx <= obstacle.X ? 1 : -1;
            (int, int)? best = null;
            int bestH = int.MaxValue;
            const int radius = 12;
            for (int x = cx - radius; x <= cx + radius; x++)
            for (int y = cy - radius; y <= cy + radius; y++)
            {
                if ((x - obstacle.X) * direction < 2 || !field.TryGetValue((x, y), out int h) || h >= bestH) continue;
                var pos = new Microsoft.Xna.Framework.Vector2(x * 16 + 8 - p.width / 2f, (y + 1) * 16 - p.height);
                if (!NavigationHazards.BodySafe(traps, pos, pos, p.width, p.height, requireClear: true)
                    || !VanillaContactRegion.Supported(pos, p.width, p.height)) continue;
                best = (x, y); bestH = h;
            }
            return best;
        }

        // 目标不能用 H 挑。H 正是骗人的那个东西。死胡同里 H 一路降到底,岔路口在回头方向 H 更高,
        // 按"H 比现在低"选永远选不中真出口;而墙对面 H 更低的格物理上根本到不了,选中了也白搭。
        //
        // 改成按【可达性】挑:从人站的格泛洪,只走物理走得通的边,完全不看 H。
        // 这片区域就是"这个坑"。区内 H 最低的格一定能到。A* 不会白搜。
        static (int x, int y)? PickTarget(Dictionary<(int, int), int> field, int cx, int cy, int curH, bool preferLocalExit, int minDrop)
        {
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var region = Flood(cx, cy);
            double floodMs = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            (int x, int y)? best = null;
            int bestH = curH;
            int bestDistance = int.MaxValue;
            foreach (var c in region)
            {
                if (!field.TryGetValue(c, out int h)) continue;
                int distance = preferLocalExit ? System.Math.Abs(c.x - cx) + System.Math.Abs(c.y - cy) : 0;
                if ((long)curH - h < minDrop || distance > bestDistance || distance == bestDistance && h >= bestH) continue;
                bestDistance = distance;
                bestH = h; best = c;
            }
            if (best != null)
            {
                DiagLog.Write($"[escape] 可达区 {region.Count} 格,区内最低 ({best.Value.x},{best.Value.y})H{bestH} 降{curH - bestH} flood_ms={floodMs:0.###}");
                return best;
            }
            // 整片可达区都不比现在好 = 真死胡同,原路返回也出不去(泛洪已经含了回头路)。
            // 这时候没有"走一段就好"的解,交给调用方去做别的(挖墙/搭桥/放弃这一段)
            DiagLog.Write($"[escape] 可达区 {region.Count} 格,最低 H{bestH} vs 现在 H{curH} — 整片都不比现在好 flood_ms={floodMs:0.###}");
            return null;
        }

        // 物理可达泛洪。用 CellKind 那套【便宜】判据(纯 tile 查询),不用 Expand(0.82ms/格,几百格就半秒)。
        // 近似的地方:横走只认同高度和 ±1 阶,跳只认正上方。
        //
        // 【落脚点算"造得出来"的,不只算"现成的"】。原来 Push 只收 Cell.Stand,
        // 而这套系统的本事恰恰是改地形:贪心在 (1102,742) 列出 64 个候选(全是 jump/place
        // 到 Build/Pillar 格),泛洪一个都不收,于是报"可达区 1 格,整片都不比现在好",
        // A* 直接不搜。两套判据对同一个坑给出相反的答案,人就在 1101↔1102 之间来回摆。
        // 改成也收 Build(铺一块平台就站得住):那正是 A* 自己能走的边,给它当目标不会白烧。
        static List<(int x, int y)> Flood(int sx, int sy)
        {
            int pick = MazeWand.BestPickPower();
            var cells = new Dictionary<(int, int), (Cell kind, bool tested)>(MaxRegion);
            var seen = new List<(int x, int y)>(MaxRegion) { (sx, sy) };
            cells[(sx, sy)] = (CellKind.Of(sx, sy), true);

            // 【收 Build 不收 Pillar】。Build 是"旁边锚得住,铺一块平台就站得上",那是坑壁边上
            // 实实在在的落脚点;Pillar 是"四周没锚点,只能从底下砌塔上来"。空中每一格都算 Pillar,
            // 收了它泛洪会顺着天空铺到 MaxRegion,挑出一个几十格外的目标,又回到白烧预算。
            //
            // 【Solid 里挖得动的也收】。A* 自己是会挖的(DigThroughWall/DigDown/DigUp 都在它的边生成里),
            // 可挑目标这一步原来只认"不动地形就能站"的格。人卡在黑曜石坑里,出去的唯一办法是挖穿墙,
            // 泛洪里没有这条边,于是铺满 3000 格上限全在坑内绕,报"整片都不比现在好",A* 连搜都不搜。
            // 现场:(1040,953) 一带 H 全在 2064~2186,五次 escape 全是这句。
            // 挖不动的(黑曜石/蜂巢)照旧不收。那是物理不可能,不是贵
            Cell Visit(int x, int y, bool landingOnly = false)
            {
                if (!cells.TryGetValue((x, y), out var entry))
                    entry = (CellKind.Of(x, y), false);
                if (entry.tested) return entry.kind;
                if (!landingOnly || entry.kind == Cell.Stand)
                {
                    entry.tested = true;
                    if (entry.kind is Cell.Stand or Cell.Build || entry.kind == Cell.Solid && DigTable.MineableWith(x, y, pick))
                        seen.Add((x, y));
                }
                cells[(x, y)] = entry;
                return entry.kind;
            }

            for (int head = 0; head < seen.Count && seen.Count < MaxRegion; head++)
            {
                var (x, y) = seen[head];
                // 横走:同高、上一阶、下一阶
                for (int dx = -1; dx <= 1; dx += 2)
                    for (int dy = -1; dy <= 1; dy++)
                        Visit(x + dx, y + dy);
                // 跳:正上方 JumpReach 格内,中途不能有挡的
                for (int d = 1; d <= JumpUp; d++)
                    if (Visit(x, y - d) == Cell.Lava) break;
                // 掉:正下方一直到落地。【这一条必须用 Stands】
                // 掉是被动的,人停在真有地的那行;用 CanStandAfterBuild 的话正下方第一格空气
                // 就算"到了",等于原地悬空,再也找不到底
                for (int d = 1; d <= FallDown; d++)
                    if (Visit(x, y + d, landingOnly: true) is Cell.Solid or Cell.Stand) break;
            }
            return seen;
        }

        const int MaxRegion = 3000;   // 泛洪上限。坑再大也就这么大,超了说明本来就不是"坑"
        const int JumpUp = 6;         // 和 MazeWand.JumpReach 一致
        const int FallDown = 30;
    }
}
