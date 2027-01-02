using Microsoft.Xna.Framework;
using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Terraria;

namespace TerraBlind
{
    // Receding-horizon nav (MVP, branch experiment). Instead of planning the whole route open-loop, each cycle plans
    // only a SHORT window from the player's REAL position toward the final goal (big field as h, tiny exp budget →
    // returns the furthest standable cell it reached = the window), executes it, then re-plans from the new real
    // position. Drift can't accumulate (every window starts from reality); no切片, no接力 realign needed beyond the
    // one DispatchPlan does. Window A* is still complete within its budget (not greedy), it can back up locally.
    public static class RecedingNav
    {
        sealed class ActorState
        {
            public readonly WingTravel Flight = new();
            public RollingMovement Rolling;
            public ShaftTravel Shaft;
            public uint HoverDeadline;
            public uint SuspendedUntil;
            public uint LastSuspended;
            public uint DescentUntil;
            public Point SuspendedAt;
            public int MovedRetries;
            public Point HoverSupport;
            public bool Active;
            public string LastStop;
            public bool AvoidPressurePlates;
            public JsonObject PressurePlateStop;
            public NavigationHazards hazards;
            public NavigationHazards.Trap? disarming;
            public int disarmSlot;
            public int disarmPreviousSlot;
            public uint disarmAt;
            public bool retreating;
            public bool approachingPlate;
            public bool detourAfterMove;
            public float coastSpeed;
            public bool searchingAroundHazard;
            public long hazardSearchStarted;
            public string _waitOn = "";
            public int _goalWx;
            public Action RefreshLeader;
            public int _goalWy;
            public int _descentSteps;
            public Mode _mode;
            public bool _dryField;
            public Dictionary<(int, int), int> _startupSurveyField;
            public int? _toolReachBoost;
            public int? _arrivalRadius;
            public bool _braking;
            public bool _standAlignmentTried;
            public (int, int)? _lastFrom;
            public (int, int)? _lastTarget;
            public bool _haveLast;
            public bool _lastPillar;
            public float _lastLandPx;
            public float _lastLandPy;
            public readonly NavigationCycleGuard cycle = new();
            public Terraria.IO.WorldFileData _cycleWorld;
            public Player _cyclePlayer;
            public int _lastEdgeContext;
            public int _altered;
            public volatile bool _rebuilding;
            public (int, int) _offFieldCell = (int.MinValue, int.MinValue);
            public int _offFieldTries;
            public System.Threading.Tasks.Task<bool> fieldJob;
            public int _fieldGeneration;
            public ulong LastDrivenTick;
            public long _startedAt;
            public bool _startupWalkReported;
            public bool _startupSegment;
            public bool _openSurfaceFailed;
            public (Vector2 Position, Vector2 Velocity, int Terrain, int Mobility, long Policy)? _noStartupPath;
            public Vector2 _attemptStart;
            public int _attemptTerrain;
            public int _noProgressSteps;
            public uint _lastEdgeEvasionRevision;
            public bool _preferPlacementFreeEdge;
            public bool _failureRecoveryPending;
            public bool _failureRecoveryTried;
            public bool _cycleEscapePending;
            public string _settlingRecoveryReason;
            public long _cycleEscapeStartedAt;
            public long _failureRecoveryStartedAt;
        }

        static readonly HostedAgentState<ActorState> actorStates = new();
        static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

        public static ref bool Active => ref BotState.Active;
        // outcome of the last run, for the HTTP bridge: null while running/never-ran,
        // "done" | "walled_in" | "loop_unresolved" | "stopped" after it ends.
        public static ref string LastStop => ref BotState.LastStop;
        static ref bool AvoidPressurePlates => ref BotState.AvoidPressurePlates;
        internal static JsonObject PressurePlateStop { get => BotState.PressurePlateStop; private set => BotState.PressurePlateStop = value; }
        static ref NavigationHazards hazards => ref BotState.hazards;
        static ref NavigationHazards.Trap? disarming => ref BotState.disarming;
        static ref int disarmSlot => ref BotState.disarmSlot;
        static ref int disarmPreviousSlot => ref BotState.disarmPreviousSlot;
        static ref uint disarmAt => ref BotState.disarmAt;
        static ref bool retreating => ref BotState.retreating;
        static ref bool approachingPlate => ref BotState.approachingPlate;
        static ref bool detourAfterMove => ref BotState.detourAfterMove;
        static ref bool searchingAroundHazard => ref BotState.searchingAroundHazard;
        static ref long hazardSearchStarted => ref BotState.hazardSearchStarted;
        internal static bool HazardRecoveryActive => disarming.HasValue || retreating || searchingAroundHazard;
        internal static bool ExecutingSegmentInto(IReadOnlyDictionary<(int, int), int> field)
            => Active && StateSpacePlanner.IsActive && _lastTarget is { } landing && field.ContainsKey(landing);
        internal static NavigationHazards.Trap[] HazardSnapshot => hazards?.Known;
        internal static bool AcceptedFooting(Player player, Collision.HurtTile hit)
        {
            if (!Active || _mode != Mode.Stand || hit.y != _goalWy + 1 || Math.Abs(hit.x - _goalWx) > 1
                || hazards?.Accepted(hit.x, hit.y) != true) return false;
            int damage = TerrainInspection.ContactDamage(player, hit.x, hit.y);
            return damage > 0 && player.statLife > damage * 1.2f;
        }
        internal static bool DefenseSwingSafe(Player player, Item weapon)
            => !Active || hazards == null || hazards.DefenseSwingSafe(player,
                Terraria.ModLoader.CombinedHooks.TotalAnimationTime(weapon.useAnimation, player, weapon));
        internal static bool TracksHazard(int x, int y, int type)
        {
            if (!Active || hazards == null) return false;
            foreach (var trap in hazards.Known)
                if (trap.X == x && trap.Y == y && trap.Type == type) return true;
            return false;
        }

        public static void TrackHazards(JsonArray accepted = null)
        {
            if (Active) hazards = new NavigationHazards(accepted);
        }
        const string Owner = "recede";
        static ref string _waitOn => ref BotState._waitOn;   // 上一次被谁挡的,变了才打日志
        static ref int _goalWx => ref BotState._goalWx;
        static ref int _goalWy => ref BotState._goalWy;
        static ref int _descentSteps => ref BotState._descentSteps;
        // 三种目标语义:
        //   Snap。悬空目标掉到下面的地面,到达=人站在那格上。走路默认。
        //   Mine。不 snap,到达=目标格被挖空。挖矿:目标是岩石里的矿,身体(2x3)根本站不上去。
        //   Stand。不 snap,到达=人站在那格上。房址:目标本来就悬空,必须真站上去。
        // Reach = 目标悬空,站不上去也放不了东西,人挨着它伸手就算到
        public enum Mode { Snap, Mine, Stand, Reach }
        static ref Mode _mode => ref BotState._mode;
        static ref bool _dryField => ref BotState._dryField;
        static ref Dictionary<(int, int), int> _startupSurveyField => ref BotState._startupSurveyField;
        static ref int? _toolReachBoost => ref BotState._toolReachBoost;
        static ref int? _arrivalRadius => ref BotState._arrivalRadius;
        internal static (int X, int Y, Mode Mode)? DisplayGoal => Active ? (_goalWx, _goalWy, _mode) : null;
        internal static bool BreathableRoute => Active && _dryField;
        internal static (int Cells, int MiningFrames) UpcomingExcavation(Player player)
            => Active && FieldReady ? MazeWand.UpcomingExcavation(MazeWand.PeekFieldOrNull(_goalWx, _goalWy, _dryField),
                StateSpacePlanner.StandCell(player.position.X, player.position.Y), (_goalWx, _goalWy)) : default;
        internal static Player DisplayActor => Active ? _cyclePlayer : null;
        internal static string MovementWaitOwner => _waitOn;
        const float GoalDistPx = 24f;
        const float StandDistPx = 8f;    // 建房契约要求脚踩准那一格,±24px 会站到隔壁列
        static ref bool _braking => ref BotState._braking;   // 位置到了,正在刹停
        static ref bool _standAlignmentTried => ref BotState._standAlignmentTried;
        static ref (int, int)? _lastFrom => ref BotState._lastFrom;    // cell the last edge started FROM (to key the attention mismatch report)
        static ref (int, int)? _lastTarget => ref BotState._lastTarget;  // cell the last edge planned to land on (compared to the real landing)
        static ref bool _haveLast => ref BotState._haveLast;
        static ref bool _lastPillar => ref BotState._lastPillar;         // pillar 边只承诺往上,判到没到时要放宽行号
        static ref float _lastLandPx => ref BotState._lastLandPx;
        static ref float _lastLandPy => ref BotState._lastLandPy;   // 上条边【规划】的像素落点,MISS 时和真实落点比

        static NavigationCycleGuard cycle => BotState.cycle;
        static ref Terraria.IO.WorldFileData _cycleWorld => ref BotState._cycleWorld;
        static ref Player _cyclePlayer => ref BotState._cyclePlayer;
        static ref int _lastEdgeContext => ref BotState._lastEdgeContext;

        public static void Toggle()
        {
            if (Active) { Stop(); Chatter.Say("[TerraBlind] receding nav OFF"); return; }
            int mx = (int)((Main.mouseX + Main.screenPosition.X) / 16f);
            int my = (int)((Main.mouseY + Main.screenPosition.Y) / 16f);
            Start(mx, my);
        }

        // 场会过期:自己挖/放的多了、换镐、人走出 flood box。三者都触发后台重建,旧场先顶着用
        const int RebuildAltered = 40;      // our altered tiles before a background re-flood (coarse; big-方向 shifts need dozens of tiles)
        static ref int _altered => ref BotState._altered;
        static bool _rebuilding { get => BotState._rebuilding; set => BotState._rebuilding = value; }
        // 同一格重建过还在场外 = 那格 Dijkstra 根本到不了(不是场旧了)。再建多少次都一样,
        // 而 off-field 分支直接 return,人连安全逃逸步都跑不到。每 50 帧烧 420ms 建场,永不停。
        static ref (int, int) _offFieldCell => ref BotState._offFieldCell;
        static ref int _offFieldTries => ref BotState._offFieldTries;
        static void QueueField(int gx, int gy, int latencyRequest = 0)
        {
            int generation = ++_fieldGeneration;
            bool dry = _dryField;
            var player = Main.LocalPlayer;
            var (sx, sy) = player == null ? (gx, gy) : StateSpacePlanner.StandCell(player.position.X, player.position.Y);
            var miningTool = MazeWand.ReadMiningTool();
            int flightRange = MazeWand.CurrentFlightRange();
            bool preferOpenSurface = PrefersOpenSurface(sy, gy);
            long queuedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            var shared = MazeWand.ShareInitialField(gx, gy, sx, sy, miningTool, dry, preferOpenSurface, flightRange);
            var world = Main.ActiveWorldFileData;
            long revision = AgentTools.Control.Revision;
            fieldJob = WorldNavigationWork.RunAsync(async cancellation =>
            {
                long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                try
                {
                    var field = shared == null ? null : await shared;
                    if (cancellation.IsCancellationRequested || generation != _fieldGeneration || !ReferenceEquals(world, Main.ActiveWorldFileData)) return false;
                    field = field != null && revision == AgentTools.Control.Revision && MazeWand.CanShareInitialField()
                        ? MazeWand.StoreInitialField(gx, gy, field)
                        : MazeWand.GetField(gx, gy, sx, sy, miningTool, dry, preferOpenSurface, cancellation, flightRange);
                    if (generation == _fieldGeneration) RecedingVis.SetField(gx, gy, field);
                    return true;
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { return false; }
                catch (Exception error)
                {
                    DiagLog.Write($"[recede] field build EXC {error.Message}");
                    return false;
                }
                finally
                {
                    if (latencyRequest != 0)
                        NavigationLatency.Field(latencyRequest,
                            System.Diagnostics.Stopwatch.GetElapsedTime(queuedAt, startedAt).TotalMilliseconds,
                            System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds);
                }
            });
        }

        internal static void RebuildFieldAsync(string why)
        {
            if (_rebuilding) return;
            _rebuilding = true; _altered = 0;
            // 重建的 box 锚在当前位置,格子的 H 会整体变(有的格子新进场,有的出场)。地板记的是旧场的数,
            // 换了尺子还留着就会把正常的一步误判成"没前进" → 一路 PUSH。所以重建时清掉。
            StateSpacePlanner.ResetFloor();
            int generation = _fieldGeneration;
            int gx = _goalWx, gy = _goalWy;
            bool dry = _dryField;
            var p = Main.LocalPlayer;
            var (sx, sy) = p == null ? (gx, gy) : StateSpacePlanner.StandCell(p.position.X, p.position.Y);
            var miningTool = MazeWand.ReadMiningTool();
            int flightRange = MazeWand.CurrentFlightRange();
            bool preferOpenSurface = PrefersOpenSurface(sy, gy);
            DiagLog.Write($"[recede] field REBUILD ({why}) anchor=({sx},{sy})");
            WorldNavigationWork.Run(cancellation =>
            {
                try
                {
                    var field = MazeWand.Rebuild(gx, gy, sx, sy, miningTool, dry, preferOpenSurface, flightRange, cancellation);
                    if (generation == _fieldGeneration) RecedingVis.SetField(gx, gy, field);
                }
                catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
                catch (System.Exception e) { DiagLog.Write($"[recede] rebuild EXC {e.Message}"); }
                finally { _rebuilding = false; }
            });
        }

        // 顺路砸罐子(出绳子/金币/火把,赶路白捡)。和 SmashWeb 同套路,只是范围不同:
        // 网必须重叠身体才碍事,罐子是够得到就砸,所以用原版 gate 挖掘的 IsInTileInteractionRange。
        static void SmashPot(Player p)
        {
            if (_mode == Mode.Stand) return;
            int cx = (int)((p.position.X + p.width / 2f) / 16f);
            int cy = (int)((p.position.Y + p.height / 2f) / 16f);
            const int scan = 8;
            for (int x = cx - scan; x <= cx + scan; x++)
                for (int y = cy - scan; y <= cy + scan; y++)
                {
                    if (x < 0 || y < 0 || x >= Main.maxTilesX || y >= Main.maxTilesY) continue;
                    var t = Main.tile[x, y];
                    if (!t.HasTile || t.TileType != Terraria.ID.TileID.Pots) continue;
                    if (!Reach.CanMine(p, x, y)) continue;
                    int slot = -1, bp = 0;
                    for (int i = 0; i < 10; i++)
                    { var it = p.inventory[i]; if (it != null && !it.IsAir && it.pick > bp) { bp = it.pick; slot = i; } }
                    if (slot < 0) return;
                    p.selectedItem = slot;
                    Main.SmartCursorWanted_Mouse = false;
                    Cursor.AimTile(x, y);
                    if (p.itemTime == 0) p.controlUseItem = true;
                    return;
                }
        }

        static void SmashWeb(Player p)
        {
            if (p.itemTime != 0) return;
            int slot = -1, bp = 0;
            for (int i = 0; i < 10; i++)
            { var it = p.inventory[i]; if (it != null && !it.IsAir && it.pick > bp) { bp = it.pick; slot = i; } }
            if (slot < 0 || StateSpacePlanner.FirstWebInPath(p, p.inventory[slot]) is not { } web) return;
            p.selectedItem = slot;
            Main.SmartCursorWanted_Mouse = false;
            Cursor.AimTile(web.x, web.y);
            p.controlUseItem = true;
        }

        static ref System.Threading.Tasks.Task<bool> fieldJob => ref BotState.fieldJob;
        internal static bool ComputingRoute => Active && (fieldJob is { IsCompleted: false } || TrapEscape.Computing);
        static ref int _fieldGeneration => ref BotState._fieldGeneration;
        internal static bool FieldReady => fieldJob is { IsCompletedSuccessfully: true, Result: true };
        internal static ulong LastDrivenTick { get => BotState.LastDrivenTick; private set => BotState.LastDrivenTick = value; }
        static ref long _startedAt => ref BotState._startedAt;
        static ref bool _startupWalkReported => ref BotState._startupWalkReported;
        static ref bool _startupSegment => ref BotState._startupSegment;
        static ref bool _openSurfaceFailed => ref BotState._openSurfaceFailed;
        static bool PrefersOpenSurface(int startY, int goalY)
            => !_openSurfaceFailed && _mode == Mode.Reach && startY <= Main.worldSurface && goalY <= Main.worldSurface;
        static ref (Vector2 Position, Vector2 Velocity, int Terrain, int Mobility, long Policy)? _noStartupPath => ref BotState._noStartupPath;
        static ref Vector2 _attemptStart => ref BotState._attemptStart;
        static ref int _attemptTerrain => ref BotState._attemptTerrain;
        static ref int _noProgressSteps => ref BotState._noProgressSteps;
        static ref uint _lastEdgeEvasionRevision => ref BotState._lastEdgeEvasionRevision;
        static ref bool _preferPlacementFreeEdge => ref BotState._preferPlacementFreeEdge;
        static ref bool _failureRecoveryPending => ref BotState._failureRecoveryPending;
        static ref bool _failureRecoveryTried => ref BotState._failureRecoveryTried;
        static ref bool _cycleEscapePending => ref BotState._cycleEscapePending;
        static ref string _settlingRecoveryReason => ref BotState._settlingRecoveryReason;
        static ref long _cycleEscapeStartedAt => ref BotState._cycleEscapeStartedAt;
        const double LocalRecoveryBudgetSeconds = 1.5;
        static ref long _failureRecoveryStartedAt => ref BotState._failureRecoveryStartedAt;

        static int TerrainStamp(Player player)
            => TerrainStamp(((int)(player.Center.X / 16f), (int)(player.Center.Y / 16f)));

        static int TerrainStamp((int X, int Y) cell)
        {
            var hash = new System.HashCode();
            var (cx, cy) = cell;
            for (int x = System.Math.Max(0, cx - 6); x <= System.Math.Min(Main.maxTilesX - 1, cx + 6); x++)
                for (int y = System.Math.Max(0, cy - 6); y <= System.Math.Min(Main.maxTilesY - 1, cy + 6); y++)
                {
                    var tile = Main.tile[x, y];
                    hash.Add(tile.LiquidAmount); hash.Add(tile.LiquidType);
                    hash.Add(tile.WallType);
                    hash.Add(tile.HasTile);
                    if (!tile.HasTile) continue;
                    hash.Add(tile.TileType); hash.Add(tile.Slope);
                    hash.Add(tile.IsHalfBlock); hash.Add(tile.IsActuated);
                }
            return hash.ToHashCode();
        }

        static int EdgeContext(Player player, (int, int) from, (int, int) target) => System.HashCode.Combine(
            TerrainStamp(from), TerrainStamp(target), player.maxRunSpeed, player.jumpSpeedBoost, player.gravDir,
            player.gravControl, player.slowFall, player.AnyExtraJumpUsable());

        internal static bool BlocksCycleEdge(Player player, (int, int) from, (int, int) target)
            => Active && cycle.TryGetBlockedContext(from, target, out int context)
                && context == EdgeContext(player, from, target);

        internal static void RejectUnsupportedLanding(Player player, (int, int) from, (int, int) target)
        {
            if (!Active) return;
            cycle.Reject(from, target, EdgeContext(player, from, target));
            DiagLog.Write($"[recede-edge-rejected] from={from} target={target} reason=native_unsupported_placement");
        }

        static bool AttemptProgressed(Player player)
            => Vector2.DistanceSquared(player.position, _attemptStart) >= 1f
                || TerrainStamp(player) != _attemptTerrain;

        static void BeginAttempt(Player player)
        {
            if (AttemptProgressed(player)) { _noProgressSteps = 0; _failureRecoveryTried = false; }
            _attemptStart = player.position;
            _attemptTerrain = TerrainStamp(player);
        }

        static bool RecordAttempt(Player player, bool hit)
        {
            if (hit || AttemptProgressed(player))
            {
                _noProgressSteps = 0; _failureRecoveryTried = false;
                return false;
            }
            return ++_noProgressSteps >= 4;
        }

        static void RecoverNoProgress(Player player, (int, int) cell, string reason)
        {
            if (AwaitSupport(player)) return;
            if (FallBackFromOpenSurface(reason)) return;
            if (StateSpacePlanner.PreserveTerrain && NavigationGrapple.TryStartClimb(player, _goalWx, HazardSnapshot))
            {
                StuckSentinel.Reset();
                return;
            }
            if (StateSpacePlanner.PreserveTerrain && NavigationGrapple.StartCorridor(player, _goalWx, _goalWy, HazardSnapshot))
            {
                _cycleEscapePending = false;
                _haveLast = false;
                StuckSentinel.Reset();
                return;
            }
            if (!_failureRecoveryTried && player.velocity != Vector2.Zero)
            {
                if (player.velocity.Y == 0f && !SettleAt.IsRunning
                    && VanillaContactRegion.ConnectedSupport(player.position,
                        new Vector2(cell.Item1 * 16f + 8f - player.width / 2f, player.position.Y), player.width, player.height))
                    SettleAt.Start(cell.Item1, out _);
                _cycleEscapePending = true;
                _settlingRecoveryReason = reason;
                _cycleEscapeStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                return;
            }
            EventLog.W(Ev.Fail, $"NO-PROGRESS attempts={_noProgressSteps} at={cell} reason={reason} recovery_tried={_failureRecoveryTried}");
            if (!_failureRecoveryTried)
            {
                _failureRecoveryTried = true;
                if (!_dryField && (reason == "local_route_cycle" || (reason == "unverified_lethal_drop" && cell.Item2 < _goalWy)))
                {
                    TrapEscape.Reset();
                    var descent = StateSpacePlanner.PlanPlatformDescent(player, _goalWx);
                    if (descent != null)
                    {
                        DiagLog.Write($"[recede-platform-descent] from={cell} to=({descent.GoalWx},{descent.GoalWy}) reason={reason}");
                        StuckSentinel.Reset();
                        _descentSteps = 6;
                        DispatchLegacy(descent, cell);
                        return;
                    }
                }
                var field = MazeWand.PeekFieldOrNull(_goalWx, _goalWy, _dryField);
                if (field != null)
                {
                    if (!_dryField && reason == "local_route_cycle"
                        && StateSpacePlanner.PlanSpan(player, _goalWx, field, BotState.Flight, unsafeJump: true) is { } span)
                    {
                        StuckSentinel.Reset();
                        LegacyMovementLookahead.Reset();
                        DispatchLegacy(span, cell);
                        DiagLog.Write($"[recede-cycle-span] from={cell} to=({span.GoalWx},{span.GoalWy})");
                        return;
                    }
                    int h = field.TryGetValue(cell, out int value) ? value : int.MaxValue;
                    bool dispatched = TrapEscape.TryLocalEscape(field, cell.Item1, cell.Item2, h, _goalWx, _goalWy);
                    if (TrapEscape.Busy)
                    {
                        _failureRecoveryPending = true;
                        _failureRecoveryStartedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                        return;
                    }
                    if (dispatched) { StuckSentinel.Reset(); return; }
                }
            }
            LastStop = "repeated_action_failure";
            Stop();
        }

        static bool FallBackFromOpenSurface(string reason)
        {
            if (_openSurfaceFailed || !FieldReady || StateSpacePlanner.PreserveTerrain
                || !MazeWand.UsesOpenSurface(MazeWand.PeekFieldOrNull(_goalWx, _goalWy, _dryField))) return false;
            _openSurfaceFailed = true;
            InterruptForRecovery();
            StuckSentinel.Reset();
            QueueField(_goalWx, _goalWy);
            DiagLog.Write($"[recede-open-surface-fallback] goal=({_goalWx},{_goalWy}) reason={reason}");
            return true;
        }


        static void PollFailureRecovery()
        {
            if (TrapEscape.Poll(out bool moved))
            {
                _failureRecoveryPending = false;
                if (StateSpacePlanner.ExecRunning && StateSpacePlanner.LastExecResult is { } plan)
                {
                    var p = Main.LocalPlayer;
                    _attemptStart = p.position;
                    _attemptTerrain = TerrainStamp(p);
                    TrackLanding(p, StateSpacePlanner.StandCell(p.position.X, p.position.Y), plan);
                }
                StuckSentinel.Reset(); return;
            }
            if (TrapEscape.Busy && System.Diagnostics.Stopwatch.GetElapsedTime(_failureRecoveryStartedAt).TotalSeconds < LocalRecoveryBudgetSeconds) return;
            _failureRecoveryPending = false;
            if (moved && BotState.MovedRetries<3)
            {
                BotState.MovedRetries++;
                _failureRecoveryTried=false;
                _haveLast=false;
                _noProgressSteps=0;
                StuckSentinel.Reset();
                DiagLog.Write($"[escape-rebase] retry={BotState.MovedRetries} feet={Main.LocalPlayer.Bottom/16}");
                return;
            }
            LastStop = TrapEscape.Busy ? "local_escape_search_budget" : "repeated_action_failure";
            DiagLog.Write($"[recede] {LastStop} elapsed_ms={System.Diagnostics.Stopwatch.GetElapsedTime(_failureRecoveryStartedAt).TotalMilliseconds:0}");
            Stop();
        }
        public static void Start(int goalWx, int goalWy, bool exact = false)
            => Start(goalWx, goalWy, exact ? Mode.Mine : Mode.Snap);

        public static void Start(int goalWx, int goalWy, Mode mode)
            => Start(goalWx, goalWy, mode, false);

        internal static void Start(int goalWx, int goalWy, Mode mode, bool avoidPressurePlates, int? toolReachBoost = null,
            int? arrivalRadius = null, bool dryField = false, Dictionary<(int, int), int> surveyField = null)
        {
            if (!AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.All, delegated: true))
            { LastStop = "agent_navigation_forbidden"; Stop(); return; }
            long requestedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            BotState.RefreshLeader = null;
            // 【同一个目标已经在跑就别重来】。Start 会作废建场任务、清掉 Commitment/Trap
            // 的全部记录。每帧调一次的话场永远建不完,人一步不动,屏幕刷满 building field
            // (现场:WofPrep 的兜底每帧调,日志 6413~6857 连着几百条)。
            // 调用方少写一个 if 就会这样,所以守在这里,不指望每个调用点都记得
            // 【先落地再比】。Snap 会把 goalWy 改写成真正站得住的那一行,存下来的是改写后的值;
            // 拿原始值去比永远不相等,守卫等于没写
            if (mode == Mode.Snap)
                goalWy = StateSpacePlanner.SnapGoalToStandable(goalWx, goalWy);   // clicked air → fall to ground (same as navwand)
            if (Active && _goalWx == goalWx && _goalWy == goalWy && _mode == mode && AvoidPressurePlates == avoidPressurePlates
                && _toolReachBoost == toolReachBoost && _arrivalRadius == arrivalRadius && _dryField == dryField) return;
            AvoidPressurePlates = avoidPressurePlates;
            PressurePlateStop = null;
            ResetHazards();
            _startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            int latencyRequest = NavigationLatency.Begin(requestedAt, goalWx, goalWy);
            BotState.Rolling = new RollingMovement();
            PhysicsSimulator.ResetLaunches(Main.LocalPlayer);
            BotState.Shaft = new ShaftTravel();
            BotState.HoverDeadline=0;
            BotState.SuspendedUntil=0;
            BotState.DescentUntil=0;
            BotState.MovedRetries=0;
            BotState.Flight.Reset();
            NavigationGrapple.Reset();
            _startupWalkReported = _startupSegment = false;
            _openSurfaceFailed = false;
            _noStartupPath = null;
            if (_cycleEscapePending) SettleAt.Stop();
            _noProgressSteps = 0; _failureRecoveryPending = false; _failureRecoveryTried = false; _cycleEscapePending = false;
            _preferPlacementFreeEdge = false;
            LegacyNativePrediction.Reset();
            LegacyMovementLookahead.Reset();
            VanillaNavBridge.Reset();
            StateSpacePlanner.StopNav();
            _mode = mode;
            _dryField = dryField;
            _toolReachBoost = toolReachBoost;
            _arrivalRadius = arrivalRadius;
            // 按【在不在地狱】开,不按模式开:Stand 那一段照样会掉熔岩,而掉了就是重开。
            StateSpacePlanner.PreciseMode = goalWy >= Main.UnderworldLayer
                || ActExecutor.OriginCy(Main.LocalPlayer) >= Main.UnderworldLayer;
            _braking = _standAlignmentTried = false;
            _goalWx = goalWx; _goalWy = goalWy; Active = true; LastStop = null; _haveLast = false; _lastTarget = null; _lastFrom = null;
            var player = Main.LocalPlayer;
            _startupSurveyField = null;
            if (dryField && surveyField != null && player != null && !MazeWand.FieldEquipmentStale(surveyField))
            {
                var startCell = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
                if (surveyField.ContainsKey(startCell))
                {
                    _startupSurveyField = surveyField;
                    DiagLog.Write($"[recede] using dry survey while routing from {startCell} to ({goalWx},{goalWy})");
                }
            }
            var world = Main.ActiveWorldFileData;
            cycle.Reset(keepBlocked: world != null && ReferenceEquals(world, _cycleWorld) && ReferenceEquals(player, _cyclePlayer));
            _cycleWorld = world;
            _cyclePlayer = player;
            _descentSteps = 0;
            StateSpacePlanner.ResetFloor();   // 换目标=换场,旧地板的 H 是另一把尺子上的数,留着会误判
            Commitment.Reset();               // 承诺和它的失败记录属于这一趟,别带进下一趟
            Trap.Reset();                     // 卡点记录也是按趟算的
            TrapEscape.Reset();
            StuckSentinel.Reset();
            StateSpacePlanner.ResetLineProgress();
            _altered = 0;
            fieldJob = null;
            if (AlreadyAtDestination(Main.LocalPlayer))
            {
                LastStop = "done";
                Stop();
                DiagLog.Write($"[recede-arrival] goal=({_goalWx},{_goalWy}) mode={_mode} field_required=false");
                return;
            }
            QueueField(goalWx, goalWy, latencyRequest);
            NavigationGrapple.Prepare(player, player.Center, goalWx, goalWy);
            if (!dryField && !VanillaNavBridge.Enabled && mode != Mode.Mine)
                LegacyMovementLookahead.PrepareDirectClimb(player, goalWx, goalWy);
            EventLog.W(Ev.Goal, $"new goal ({goalWx},{goalWy}) — building field");
            Chatter.Say($"[TerraBlind] receding nav → ({goalWx},{goalWy}) (building field…)");
        }

        internal static void TrackLeader(Action refresh) => BotState.RefreshLeader = refresh;

        internal static bool RetargetFollow(int x, int y)
        {
            if (!Active || _mode != Mode.Reach || HazardRecoveryActive || ComputingRoute
                || _failureRecoveryPending || _cycleEscapePending) return false;
            if (_braking)
            {
                if (Reach.CanInteract(Main.LocalPlayer, x, y)) return false;
                SettleAt.Stop();
                StateSpacePlanner.StopExec();
                StateSpacePlanner.StopSteps();
                _braking = false;
                DiagLog.Write($"[follow-brake-released] old=({_goalWx},{_goalWy}) live=({x},{y})");
            }
            _goalWx = x;
            _goalWy = y;
            StateSpacePlanner.ResetFloor();
            Commitment.Reset();
            Trap.Reset();
            LegacyMovementLookahead.Reset();
            LegacyNativePrediction.Reset();
            QueueField(x, y);
            DiagLog.Write($"[follow-retarget] goal=({x},{y}) executing={StateSpacePlanner.ExecRunning}");
            return true;
        }

        static bool CanReachGoal(Player player)
            => (!_arrivalRadius.HasValue || AgentTaskEvidence.PositionMatches(player, _goalWx, _goalWy, _arrivalRadius.Value))
                && (_toolReachBoost is int boost ? Reach.CanMine(player, _goalWx, _goalWy, boost)
                    : Reach.CanInteract(player, _goalWx, _goalWy));

        static bool AlreadyAtDestination(Player player)
        {
            if (_mode == Mode.Stand) return IsStandingAt(player, _goalWx, _goalWy);
            if (player == null || !player.active || player.dead || !WorldGen.InWorld(_goalWx, _goalWy)) return false;
            if (_mode == Mode.Mine) return !Predicates.IsSolid(_goalWx, _goalWy);
            if (_mode == Mode.Reach)
                return player.velocity.Y == 0 && System.MathF.Abs(player.velocity.X) <= SettleAt.VxDead && CanReachGoal(player)
                    && !AgentTools.TryFollowStride(player, out _, out _);
            float dx = System.MathF.Abs(player.Center.X - (_goalWx * 16 + 8));
            return dx <= GoalDistPx && System.MathF.Abs(player.Bottom.Y - (_goalWy + 1) * 16f) <= GoalDistPx;
        }

        static bool OnStandSlope(Player player, int x, int y)
        {
            if (player.gravDir != 1f || ActExecutor.OriginCx(player) != x || ActExecutor.OriginCy(player) != y)
                return false;
            float depth = player.Bottom.Y - y * 16f;
            if (depth <= 0 || depth >= 16) return false;
            for (int col = (int)(player.Left.X / 16); col <= (int)(player.Right.X / 16); col++)
            {
                var tile = Main.tile[col, y];
                if (!tile.HasUnactuatedTile || !Main.tileSolid[tile.TileType] || Main.tileSolidTop[tile.TileType]) continue;
                float surface = tile.Slope switch
                {
                    Terraria.ID.SlopeType.SlopeDownLeft => player.Left.X - col * 16f,
                    Terraria.ID.SlopeType.SlopeDownRight => (col + 1) * 16f - player.Right.X,
                    _ => -1f
                };
                if (MathF.Abs(depth - surface) < .01f) return true;
            }
            return false;
        }

        internal static bool IsStandingAt(Player player, int x, int y)
        {
            if (player == null || !player.active || player.dead || !WorldGen.InWorld(x, y)) return false;
            float dx = System.MathF.Abs(player.Center.X - (x * 16 + 8));
            float floorOffset = player.Bottom.Y - (y + 1) * 16f;
            if (player.velocity.Y != 0f || System.MathF.Abs(player.velocity.X) > SettleAt.VxDead || dx > StandDistPx) return false;
            if (ActExecutor.OriginCy(player) == y && System.MathF.Abs(floorOffset) <= StandDistPx) return true;
            if (OnStandSlope(player, x, y)) return true;
            if (floorOffset != 8f || player.gravDir != 1f || !WorldGen.InWorld(x, y + 1)) return false;
            var support = Main.tile[x, y + 1];
            return support.HasUnactuatedTile && support.IsHalfBlock
                && Main.tileSolid[support.TileType] && !Main.tileSolidTop[support.TileType]
                && VanillaContactRegion.Supported(player.position, player.width, player.height);
        }

        public static void Stop()
        {
            BotState.Rolling?.Finish();
            BotState.Rolling = null;
            BotState.Flight.Reset();
            BotState.RefreshLeader = null;
            if (Active && LastStop is ("repeated_action_failure" or "local_escape_search_budget" or "local_cycle_no_stable_start"
                or "stuck" or "walled_in" or "hazard_route_blocked" or "pressure_plate_guard" or "route_field_error")
                && Main.LocalPlayer is { } player)
                NavigationAirPocket.NavigationFailed(player);
            NavigationGrapple.Reset();
            ResetHazards();
            ++_fieldGeneration;
            fieldJob = null;
            _startupSurveyField = null;
            TrapEscape.Reset();
            LegacyNativePrediction.Reset();
            LegacyMovementLookahead.Reset();
            VanillaNavBridge.Reset();
            // 刹车没停稳就被外部叫停:别让 SettleAt 留在后台继续抢控制
            if (_braking || _cycleEscapePending) SettleAt.Stop();
            _braking = _cycleEscapePending = false;
            if (Active && LastStop == null) LastStop = "stopped";
            if (Active)   // only fire on an actual running→stopped transition
                HttpServerSystem.PushEvent("nav_done", "{\"result\":\"" + (LastStop ?? "stopped") + "\"}");
            Active = false;
            AxisLock.Release(Owner);   // 停了就放锁,别让下一个动作等一个已经不跑的持有者
            StateSpacePlanner.StopNav();
            RecedingVis.Clear();
        }

        internal static void InterruptForSurvival()
        {
            InterruptForRecovery();
            StuckSentinel.Reset();
        }

        internal static void InterruptForRecovery()
        {
            BotState.Flight.Reset();
            NavigationGrapple.ResetClimb();
            NavigationGrapple.ResetCorridor();
            NavigationGrapple.Stop();
            LegacyNativePrediction.Reset();
            LegacyMovementLookahead.Reset();
            StateSpacePlanner.StopNav();
            SkillExecutor.Stop(); MineCoordinator.Stop(); BridgeBuilder.Stop(); ItemUseCoordinator.Stop();
            TrapEscape.Reset();
            if (_cycleEscapePending) SettleAt.Stop();
            _haveLast = false; _failureRecoveryPending = false; _cycleEscapePending = false;
            _noProgressSteps = 0; _failureRecoveryTried = false;
        }

        static void ResetHazards()
        {
            if (disarming.HasValue && Main.LocalPlayer != null && Main.LocalPlayer.selectedItem == disarmSlot)
                Main.LocalPlayer.selectedItem = disarmPreviousSlot;
            hazards = null; disarming = null; retreating = approachingPlate = detourAfterMove = searchingAroundHazard = false;
            BotState.coastSpeed = 0;
        }

        static bool TickHazardRecovery(Player player)
        {
            if (disarming is { } plate)
            {
                bool present = hazards.StillPresent(plate);
                bool allowed = AgentTools.ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true)
                    && !AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, plate.X, plate.Y);
                var pick = player.inventory[disarmSlot];
                if (present && allowed && Main.GameUpdateCount - disarmAt < 60 && pick.pick > 0
                    && Reach.CanMine(player, plate.X, plate.Y, pick))
                {
                    player.controlLeft = player.controlRight = player.controlJump = player.controlDown = false;
                    if ((plate.X*16+8-player.Center.X)*player.velocity.X>0
                        && Math.Abs(player.velocity.X)>player.runSlowdown+player.runAcceleration)
                    {
                        player.controlLeft=player.velocity.X>0;
                        player.controlRight=player.velocity.X<0;
                    }
                    player.selectedItem = disarmSlot;
                    player.delayUseItem = player.mouseInterface = false;
                    Main.SmartCursorWanted_Mouse = false;
                    Cursor.AimTile(plate.X, plate.Y);
                    player.controlUseItem = true;
                    return true;
                }
                if (player.selectedItem == disarmSlot) player.selectedItem = disarmPreviousSlot;
                if (present && allowed && pick.pick>0 && !Reach.CanMine(player,plate.X,plate.Y,pick))
                    hazards.LostDisarmReach(plate);
                disarming = null;
                DiagLog.Write($"[nav-hazard] disarm_end removed={!present} tile=({plate.X},{plate.Y})");
            }
            if (retreating)
            {
                if (StateSpacePlanner.ExecRunning) return true;
                retreating = false;
                bool approached = approachingPlate;
                bool needsDetour = detourAfterMove;
                detourAfterMove = false;
                approachingPlate = false;
                DiagLog.Write($"[nav-hazard] {(approached ? "approach_plate_end" : "retreat_end")} pos={player.position} goal=({_goalWx},{_goalWy})");
                if (approached && StartDisarm(player)) return true;
                if (needsDetour && hazards.Nearby.Length > 0)
                {
                    if (!TryHazardDetour(player, seekDisarm: !approached)) StopAtHazard("no_safe_local_exit");
                    return true;
                }
            }
            if (!searchingAroundHazard) return false;
            if (TrapEscape.Poll(out bool moved))
            {
                searchingAroundHazard = false;
                retreating = true;
                detourAfterMove = approachingPlate;
                return true;
            }
            if (TrapEscape.Busy)
            {
                if (System.Diagnostics.Stopwatch.GetElapsedTime(hazardSearchStarted).TotalSeconds < 1.5) return true;
                if (FallbackFromDisarmSearch(player)) return true;
                StopAtHazard("local_detour_search_budget");
                return true;
            }
            searchingAroundHazard = false;
            if (hazards.Known.Length == 0) return false;
            if (moved && BotState.MovedRetries<3)
            {
                BotState.MovedRetries++;
                DiagLog.Write($"[hazard-rebase] retry={BotState.MovedRetries} feet={player.Bottom/16}");
                if (TryHazardDetour(player,seekDisarm:approachingPlate)) return true;
            }
            if (FallbackFromDisarmSearch(player)) return true;
            StopAtHazard("local_detour_not_found");
            return true;
        }

        static void StopAtHazard(string reason)
        {
            PressurePlateStop = hazards.Blocked(reason);
            LastStop = "hazard_route_blocked";
            DiagLog.Write("[nav-hazard] blocked " + PressurePlateStop.ToJsonString());
            Stop();
        }

        static bool StartDisarm(Player player, NavigationHazards.Trap? required=null)
        {
            if (!hazards.TryDisarm(player, out var plate, out int slot, required)) return false;
            if (AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, plate.X, plate.Y))
            {
                StopAtHazard("pressure_plate_in_reach");
                return true;
            }
            disarming = plate;
            disarmSlot = slot;
            disarmPreviousSlot = player.selectedItem;
            disarmAt = Main.GameUpdateCount;
            DiagLog.Write($"[nav-hazard] disarm tile=({plate.X},{plate.Y}) goal=({_goalWx},{_goalWy})");
            return TickHazardRecovery(player);
        }

        static void RecoverHazard(Player player)
        {
            InterruptForRecovery();
            retreating = approachingPlate = detourAfterMove = searchingAroundHazard = false;
            if (StartDisarm(player)) return;
            bool approach = hazards.TryApproachPlate(player, out var retreat);
            if (approach || hazards.TryRetreat(player, out retreat))
            {
                retreating = true;
                approachingPlate = approach;
                detourAfterMove = true;
                StateSpacePlanner.DispatchRecedingEdge(retreat);
                DiagLog.Write($"[nav-hazard] {(approach ? "approach_plate" : "retreat")} target=({retreat.GoalWx},{retreat.GoalWy}) goal=({_goalWx},{_goalWy})");
                return;
            }
            if (!TryHazardDetour(player)) StopAtHazard("no_safe_local_action");
        }

        static bool FallbackFromDisarmSearch(Player player)
        {
            if (!approachingPlate) return false;
            approachingPlate = false;
            TrapEscape.Reset();
            return TryHazardDetour(player, seekDisarm: false);
        }

        static bool TryHazardDetour(Player player, bool seekDisarm = true)
        {
            if (player.velocity.Y != 0)
            {
                player.controlLeft = player.controlRight = player.controlJump = player.controlUseItem = false;
                return true;
            }
            var field = MazeWand.PeekFieldOrNull(_goalWx, _goalWy, _dryField);
            var cell = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
            if (field != null && field.TryGetValue(cell, out int cost))
            {
                float speed = Math.Abs(player.velocity.X);
                bool slowing = BotState.coastSpeed == 0 || speed < BotState.coastSpeed;
                BotState.coastSpeed = 0;
                if (speed > 0 && slowing && (speed <= SettleAt.VxDead || NavigationHazards.CoastSafe(hazards.Nearby,
                        player.position, player.velocity.X, player.width, player.height)))
                {
                    BotState.coastSpeed = speed;
                    player.controlLeft = player.controlRight = false;
                    retreating = detourAfterMove = true;
                    return true;
                }
                if (seekDisarm && hazards.PlanDisarmApproach(player) is { } approach)
                {
                    TrapEscape.TryPressurePlateApproach(field, cell.Item1, cell.Item2, cost, approach.Plate, approach.CanReach);
                    if (TrapEscape.Busy)
                    {
                        searchingAroundHazard = approachingPlate = true;
                        hazardSearchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                        return true;
                    }
                }
                if (!StateSpacePlanner.PreserveTerrain
                    && AgentTools.ControlAllows(ControlBehavior.Placement, ControlChannels.ItemUse, delegated: true)
                    && !AgentTools.Control.ForbiddenAt(ControlBehavior.Placement, cell.Item1, cell.Item2))
                    PlatformStock.TrySupplyMissing(player);
                bool dispatched = TrapEscape.TryHazardDetour(field, cell.Item1, cell.Item2, cost, _goalWx, _goalWy);
                searchingAroundHazard = TrapEscape.Busy;
                if (searchingAroundHazard) hazardSearchStarted = System.Diagnostics.Stopwatch.GetTimestamp();
                retreating = dispatched;
                if (searchingAroundHazard || retreating) return true;
            }
            return false;
        }

        // per-frame driver (called from SetControls). When the current window finishes (or none running), plan the
        // next window from the real position and dispatch it. The existing TickSteps/ApplyControls execute it.
        // 【异常不许静默】。SetControls 外层会把抛出来的东西吞掉,现象就是人每帧重试同一条边、
        // 一个像素不动、plan 日志一片空白,而看日志的人以为是选边逻辑的毛病(现场 2000 帧)。
        public static void Tick()
        {
            if (!AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.All, delegated: true))
            { if (Active) { LastStop = "agent_navigation_forbidden"; Stop(); } return; }
            try { TickInner(); }
            catch (System.Exception e)
            {
                EventLog.W(Ev.Fail, $"TICK EXC {e.GetType().Name}: {e.Message} @ {e.StackTrace?.Split('\n')[0]?.Trim()}");
                LastStop = "exception";
                Stop();
            }
        }

        static bool ContinueAirborneFollow(Player player)
        {
            if (BotState.RefreshLeader == null || ExplorationOpportunities.TakingDetour || player.wet
                || player.gravDir != 1 || player.mount.Active || player.grappling[0] >= 0
                || AgentTools.FollowTarget() is not { } target || player.velocity.X == 0) return false;
            float? stop = AgentTools.FollowStopX;
            float goal = stop ?? target.X * 16 + 8;
            int direction = Math.Sign(player.velocity.X);
            bool braking = (goal - player.Center.X) * direction <= 0;
            if (braking ? !stop.HasValue : Reach.CanInteract(player, target.X, target.Y)) return false;
            var flags = (Collision.up, Collision.down, Collision.stair, Collision.stairFall, Collision.honey, Collision.shimmer);
            try { return SteerToLanding(player, goal, braking ? -direction : direction, braking); }
            finally { (Collision.up, Collision.down, Collision.stair, Collision.stairFall, Collision.honey, Collision.shimmer) = flags; }
        }

        static bool SteerToLanding(Player player, float goal, int direction, bool braking)
        {
            var state = new PhysicsSimulator.State { Px = player.position.X, Py = player.position.Y,
                Vx = player.velocity.X, Vy = player.velocity.Y };
            var physics = PhysicsSimulator.Params.FromPlayer(player);
            var input = new PhysicsSimulator.ControlInput { Left = direction < 0, Right = direction > 0 };
            var from = player.position;
            for (int frame = 1; frame <= 60; frame++)
            {
                state = PhysicsSimulator.Step(state, input, physics);
                var to = new Vector2(state.Px, state.Py);
                if (state.WasWet || !VanillaContactRegion.SafeBody(to, player.width, player.height)
                    || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation, to.X / 16, to.Y / 16, player.width / 16f, player.height / 16f)
                    || hazards != null && !NavigationHazards.BodySafe(hazards.Nearby, from, to, player.width, player.height)) return false;
                from = to;
                if (braking && direction * state.Vx >= 0) input = default;
                if (!state.Grounded) continue;
                float gap = direction * (goal - to.X - player.width * .5f);
                if (!braking && gap < state.Vx * state.Vx / (2 * physics.RunSlowdown)
                    || FallSafety.LandingDamage(player, to, player.fallStart) > 0
                    || hazards != null && !NavigationHazards.CoastSafe(hazards.Nearby, to, state.Vx, player.width, player.height)) return false;
                VanillaPrediction.ApplyInput(player, new VanillaPrediction.Input(direction < 0 ? VanillaKeys.Left : VanillaKeys.Right));
                if (!_startupWalkReported)
                {
                    DiagLog.Write($"[recede-first-input] source=air_follow braking={braking} landing={to} frames={frame} gap={gap:F1} vx={player.velocity.X:F2}");
                    _startupWalkReported = true;
                }
                return true;
            }
            return false;
        }


        static bool TryGoalDescent(Player p)
        {
            if (p.gravDir!=1 || p.wet || p.grapCount>0 || p.mount.Active
                || p.velocity.Y<0 || p.controlUseItem || StateSpacePlanner.IsActive) return false;
            var at=new Vector2(_goalWx*16+8-p.width/2f,(_goalWy+1)*16-p.height);
            var delta=at-p.position;
            if (delta.Y<=0 || delta.Y>16*16 || Math.Abs(delta.X)>64
                || !VanillaContactRegion.Supported(at,p.width,p.height)
                || FallSafety.LandingDamage(p,at,p.fallStart)>0) return false;
            var corner=new Vector2(Math.Min(p.position.X,at.X),p.position.Y);
            int width=p.width+(int)Math.Ceiling(Math.Abs(delta.X));
            int height=p.height+(int)Math.Floor(delta.Y);
            if (!VanillaContactRegion.SafeBody(corner,width,height)
                || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,corner.X/16,corner.Y/16,width/16f,height/16f)
                || HazardSnapshot!=null && !NavigationHazards.BodySafe(HazardSnapshot,corner,corner,width,height,true)) return false;
            if (BotState.DescentUntil==0) BotState.DescentUntil=Main.GameUpdateCount+150;
            if (Main.GameUpdateCount>BotState.DescentUntil) return false;
            int dir=PhysicsSimulator.Params.FromPlayer(p).LandingSteer(delta.X,p.velocity.X,2);
            p.controlLeft=dir<0;
            p.controlRight=dir>0;
            p.controlJump=false;
            p.controlDown=Math.Abs(delta.X)<10 && delta.Y>Math.Max(2,p.velocity.Y+p.gravity+1);
            if (Main.GameUpdateCount%30==0) DiagLog.Write($"[goal-descent] feet={p.Bottom/16} gap={delta} down={p.controlDown}");
            return true;
        }

        static bool AwaitSupport(Player p)
        {
            if (_mode!=Mode.Stand || p.gravDir!=1 || p.wet || p.mount.Active
                || p.grapCount>0 || p.wingsLogic>0 || p.velocity.Y!=0 || Math.Abs(p.velocity.X)>.5f
                || !VanillaContactRegion.SafeBody(p.position+Vector2.UnitY,p.width,p.height)
                || VanillaContactRegion.Supported(p.position,p.width,p.height)
                || HazardSnapshot!=null && !NavigationHazards.SwingSafe(HazardSnapshot,p.position)) return false;
            var at=p.Bottom.ToTileCoordinates();
            bool resumed=Main.GameUpdateCount-BotState.LastSuspended>100;
            BotState.LastSuspended=Main.GameUpdateCount;
            if (BotState.SuspendedUntil==0 || BotState.SuspendedAt!=at || resumed)
            {
                BotState.SuspendedAt=at;
                BotState.SuspendedUntil=Main.GameUpdateCount+100;
                DiagLog.Write($"[await-support] feet={p.Bottom/16} velocity={p.velocity}");
            }
            if (BotState.SuspendedUntil<Main.GameUpdateCount) return false;
            StuckSentinel.Reset();
            p.controlLeft=p.controlRight=p.controlJump=p.controlDown=false;
            StateSpacePlanner.ExtendSupport(p,HazardSnapshot);
            return true;
        }

        static bool SettleAbovePlatform(Player player)
        {
            if (player.velocity.Y!=0 || player.wet || player.mount.Active || player.grapCount>0
                || player.gravDir!=1 || VanillaContactRegion.Supported(player.position,player.width,player.height)) return false;
            var foot=player.Bottom.ToTileCoordinates();
            int x=foot.X;
            for (int y=foot.Y+1;y<=foot.Y+2;y++)
            {
                var tile=Main.tile[x,y];
                if (!tile.HasUnactuatedTile || !Terraria.ID.TileID.Sets.Platforms[tile.TileType]) continue;
                var at=new Vector2(x*16+8-player.width/2f,y*16-player.height);
                if (!VanillaContactRegion.Supported(at,player.width,player.height)
                    || HazardSnapshot!=null && !NavigationHazards.BodySafe(HazardSnapshot,player.position,at,player.width,player.height)) return false;
                var target=new Point(x,y);
                if (BotState.HoverDeadline==0 || BotState.HoverSupport!=target)
                {
                    BotState.HoverDeadline=Main.GameUpdateCount+95;
                    BotState.HoverSupport=target;
                    DiagLog.Write($"[hover] wait feet={player.Bottom/16} support={target}");
                }
                if (Main.GameUpdateCount>BotState.HoverDeadline) return false;
                int dir=PhysicsSimulator.Params.FromPlayer(player).LandingSteer(at.X-player.position.X,player.velocity.X,3);
                player.controlLeft=dir<0;
                player.controlRight=dir>0;
                player.controlJump=false;
                player.controlDown=Main.GameUpdateCount+91==BotState.HoverDeadline
                    && y*16-player.Bottom.Y>Math.Max(1,player.gravity*2)
                    && Math.Abs(player.velocity.X)<.5f && Math.Abs(player.Center.X-x*16-8)<6;
                if (player.controlDown) DiagLog.Write($"[hover-pulse] feet={player.Bottom/16} support={target}");
                return true;
            }
            return false;
        }

        static void TickInner()
        {
            if (!Active) return;
            LastDrivenTick = Main.GameUpdateCount;
            var p = Main.LocalPlayer;
            if (p == null || !p.active) { Stop(); return; }
            BotState.Flight.Observe(p);
            if (hazards == null && AvoidPressurePlates && TerrainInspection.NavigationHazard(pressureOnly: true) is { } plates)
            {
                PressurePlateStop = plates;
                LastStop = "pressure_plate_guard";
                Stop();
                return;
            }

            // 【别人正拿着控制权就这一帧不动】。岩浆堤放一格要 90 帧,期间寻路把人挪走
            // 就 out_of_reach 作废(日志 29503 开填、29625"被挪开了"),两边都白干。
            // 不 Stop 自己:导航是长期状态,停了整段就没了;等它放开接着走。
            if (!AxisLock.Take(Owner, Ax.Move | Ax.Jump | Ax.Vertical, () => Active))
            {
                NavigationGrapple.ResetClimb();
                NavigationGrapple.ResetCorridor();
                NavigationGrapple.Stop();
                LegacyMovementLookahead.Reset();
                string blocker = AxisLock.Dump();
                if (_waitOn != blocker)
                {
                    _waitOn = blocker;
                    DiagLog.Write($"[recede] waiting for control axes: {_waitOn}");
                }
                return;
            }
            _waitOn = "";
            TrapEscape.CancelDepartedSearch(p);
            if (hazards != null)
            {
                hazards.Observe(p);
                if (hazards.TryBrake(p)) return;
                if (!disarming.HasValue && hazards.Nearby.Length > 0 && !StateSpacePlanner.RemainingMotionSafe(p, hazards.Nearby))
                { RecoverHazard(p); return; }
                if (TickHazardRecovery(p)) return;
                if (hazards.ResumeDisarm(p) is {} pending)
                {
                    InterruptForRecovery();
                    if (StartDisarm(p,pending)) return;
                }
            }
            bool waterFooting = p.wet && p.canFloatInWater && _goalWy >= StateSpacePlanner.StandCell(p.position.X, p.position.Y).cy
                && StateSpacePlanner.HasFloatingFooting(p);
            if (waterFooting) p.controlDown = true;
            if (NavigationGrapple.TickClimb(p, HazardSnapshot) || NavigationGrapple.TickCorridor(p, HazardSnapshot)
                || NavigationGrapple.Tick(p, HazardSnapshot)) return;
            if (BotState.RefreshLeader != null && AgentTools.FollowingHuman && !ExplorationOpportunities.TakingDetour
                && !VanillaNavBridge.Enabled && !_braking && !_failureRecoveryPending && !_cycleEscapePending
                && !TrapEscape.Busy && !NavigationGrapple.Active && !StateSpacePlanner.ReservesItemUse
                && BotState.Flight.Follow(p, AgentTools.DefenseLeader(p), _goalWx, _goalWy, HazardSnapshot))
            {
                if (StateSpacePlanner.ExecRunning) StateSpacePlanner.StopNav();
                LegacyMovementLookahead.Reset();
                _startupSegment = _haveLast = false;
                return;
            }
            if (_startupSegment)
            {
                if (StateSpacePlanner.ExecRunning && !(StateSpacePlanner.ReplayAtHandoff && p.velocity.Y == 0)) return;
                StateSpacePlanner.StopExec();
                StateSpacePlanner.StopSteps();
                _startupSegment = false;
            }

            bool fieldReady = FieldReady;
            var routeField = fieldReady ? MazeWand.PeekFieldOrNull(_goalWx, _goalWy, _dryField) : null;
            if (routeField == null && fieldReady)
            {
                DiagLog.Write($"[recede] field cache invalidated goal=({_goalWx},{_goalWy}); rebuilding in background");
                QueueField(_goalWx, _goalWy);
            }
            if (routeField != null) _startupSurveyField = null;
            else if (_startupSurveyField is { } survey &&
                survey.ContainsKey(StateSpacePlanner.StandCell(p.position.X, p.position.Y)))
                routeField = survey;
            if (routeField != null && !VanillaNavigationDemo.Instance.NavigationOwned && !StateSpacePlanner.PreserveTerrain
                && (hazards == null || NavigationHazards.SwingSafe(hazards.Nearby, p.position))
                && !p.controlUseItem && !StateSpacePlanner.ReservesItemUse)
            {
                SmashWeb(p);
                if (!p.controlUseItem) SmashPot(p);
            }

            // EXACT (mining): the goal is a solid ore the body can't stand on, arrival is the tile being MINED OUT.
            // The field digs a shaft toward it; the moment that cell is no longer a block, we've reached (dug) it.
            if (_mode == Mode.Mine)
            {
                if (!Predicates.IsSolid(_goalWx, _goalWy))
                { DiagLog.Write("[recede] exact goal mined out"); LastStop = "done"; Stop(); Chatter.Say("[TerraBlind] receding nav done (mined)"); return; }
            }
            else if (_mode == Mode.Reach)
            {
                // 位置到了先【刹停】再交班:直接 Stop 是撒手,残余横速会把人冲出桥面掉下去,
                // 而掉下去之后 SettleAt 只能左右挪、救不回来。刹车期间 Active 仍为真,调用方不会插队
                if (_braking)
                {
                    if (SettleAt.IsRunning) return;
                    _braking = false;
                    if (SettleAt.Outcome == "done" && p.velocity.Y == 0f && CanReachGoal(p))
                    {
                        DiagLog.Write($"[recede] 停稳了 goal=({_goalWx},{_goalWy}) 人=({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})");
                        LastStop = "done"; Stop(); return;
                    }
                }
                // 【够得着 = 手能碰到,按最窄的那把尺子算】。Mode.Reach 的调用方是开箱/挖那种
                // "凑近了就行"的活,而交互(右键开箱)的范围只有 tileRangeX,不含 blockRange
                // 拿 CanPlace 判就会在够不着的地方报"到了",人站定却开不了箱。
                if (p.velocity.Y == 0f && CanReachGoal(p))
                {
                    if (BotState.RefreshLeader is { } refresh && !ExplorationOpportunities.TakingDetour)
                    {
                        refresh();
                        if (!CanReachGoal(p))
                        {
                            DiagLog.Write($"[follow-arrival-retarget] live=({_goalWx},{_goalWy})");
                            return;
                        }
                    }
                    if (StateSpacePlanner.IsActive && AgentTools.FollowingHuman && !ExplorationOpportunities.TakingDetour
                        && AgentTools.FollowTarget() is { } live && !Reach.CanInteract(p, live.X, live.Y)
                        && p.velocity.X * (live.X * 16 + 8 - p.Center.X) > 0)
                    {
                        DiagLog.Write($"[follow-continue] waypoint=({_goalWx},{_goalWy}) live=({live.X},{live.Y}) vx={p.velocity.X:0.##}");
                        return;
                    }
                    if (AgentTools.TryFollowStride(p, out var stride, out var target, reachedWaypoint: true)
                        && (hazards == null || NavigationHazards.EdgeSafe(hazards.Nearby, p.position, target, null, null)))
                    {
                        if (!StateSpacePlanner.ExecRunning)
                        {
                            VanillaPrediction.ApplyInput(p, new VanillaPrediction.Input(stride));
                            return;
                        }
                        if (p.velocity.X * (target.X - p.position.X) > 0) return;
                    }
                    DiagLog.Write($"[recede] 够到了 goal=({_goalWx},{_goalWy}) 人=({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}) vx={p.velocity.X:0.##}");
                    if (System.MathF.Abs(p.velocity.X) > SettleAt.VxDead
                        && SettleAt.StartWithin(Predicates.PillarCol(p), CanReachGoal))
                    {
                        _braking = true;
                        if (VanillaNavigationDemo.Instance.NavigationOwned) VanillaNavigationDemo.Instance.Stop();
                        return;
                    }
                    // 不弹聊天框:Reach 会被调用方反复重启(每次都"到了"),弹一次就刷一次屏
                    LastStop = "done"; Stop(); return;
                }
            }
            else
            {
                float gx = _goalWx * 16f + 8f, gy = (_goalWy + 1) * 16f;
                float cx = p.Center.X, fy = p.position.Y + p.height;
                if (_mode == Mode.Stand && _braking)
                {
                    if (p.velocity.Y == 0f && SettleAt.IsRunning) return;
                    SettleAt.Stop();
                    _braking = false;
                }
                // Stand 的契约是"脚踩着那一格开工",±24px 会让人站在隔壁列上就报到达。建房那边整套
                // 局部坐标就全偏一格。收到半格,并且要求真落地。
                if (AlreadyAtDestination(p))
                {
                    if (_mode == Mode.Stand && NavigationGrapple.ReleaseForGroundAlignment(p)) return;
                    DiagLog.Write($"[recede] reached goal mode={_mode} goal=({_goalWx},{_goalWy}) dx={cx - gx:0.#} dy={fy - gy:0.#} body=({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)})");
                    LastStop = "done"; Stop(); Chatter.Say("[TerraBlind] receding nav done"); return;
                }
                var standTarget = new Vector2(gx - p.width / 2f, p.position.Y);
                bool onAcceptedFloor = _mode == Mode.Stand && fy == gy && Math.Abs(cx - gx) <= 2 * 16
                    && hazards?.Accepted(_goalWx, _goalWy + 1) == true
                    && hazards.Accepted((int)(cx / 16), _goalWy + 1);
                if (_mode == Mode.Stand && !VanillaNavBridge.Enabled && !_standAlignmentTried && p.velocity.Y == 0f
                    && p.gravDir == 1f
                    && ((System.MathF.Abs(fy - gy) <= StandDistPx
                        && VanillaContactRegion.ConnectedSupport(p.position, standTarget, p.width, p.height,
                            onAcceptedFloor ? hazards.Accepted : null))
                        || (System.MathF.Abs(cx - gx) <= StandDistPx && OnStandSlope(p, _goalWx, _goalWy)))
                    && AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation, Math.Min(p.position.X, standTarget.X) / 16f,
                        p.position.Y / 16f, (Math.Abs(standTarget.X - p.position.X) + p.width) / 16f, p.height / 16f)
                    && (hazards == null || NavigationHazards.EdgeSafe(hazards.Known, p.position, standTarget, null, null)))
                {
                    if (NavigationGrapple.ReleaseForGroundAlignment(p)) return;
                    if (p.grapCount == 0 && SettleAt.Start(_goalWx, out _))
                    {
                        InterruptForRecovery();
                        if (VanillaNavigationDemo.Instance.NavigationOwned) VanillaNavigationDemo.Instance.Stop();
                        _braking = _standAlignmentTried = true;
                        DiagLog.Write($"[recede] align with stand goal=({_goalWx},{_goalWy}) dx={cx - gx:0.##} dy={fy - gy:0.##}");
                        return;
                    }
                }
            }

            bool freeToMove = !VanillaNavBridge.Enabled && _mode != Mode.Mine && !_braking && !_failureRecoveryPending
                && !_cycleEscapePending && !TrapEscape.Busy && !LegacyNativePrediction.HoldingAnchor
                && !StateSpacePlanner.ExecRunning && !NavigationGrapple.Active && !StuckSentinel.Nudging;
            if (freeToMove && _mode == Mode.Stand && BotState.Flight.Recharge(p,HazardSnapshot)) return;
            if (freeToMove && _mode == Mode.Stand && !BotState.Flight.Steering)
            {
                if (TryGoalDescent(p)) return;
                if (BotState.Flight.Cruise(p,_goalWx,_goalWy,HazardSnapshot,routeField)) return;
                if (BotState.Flight.Ascend(p,_goalWx,_goalWy,HazardSnapshot,routeField,true)) return;
                if (BotState.Shaft?.TryRejump(p,routeField,HazardSnapshot,_goalWx,_goalWy)==true) return;
                if (SettleAbovePlatform(p)) return;
                if (StateSpacePlanner.PlanSpan(p, _goalWx, routeField, BotState.Flight, _preferPlacementFreeEdge) is {} span)
                {
                    _preferPlacementFreeEdge = false;
                    LegacyMovementLookahead.Reset();
                    DispatchLegacy(span, StateSpacePlanner.StandCell(p.position.X, p.position.Y));
                    DiagLog.Write($"[nav-span] feet={p.Bottom/16} target=({span.GoalWx},{span.GoalWy})");
                    return;
                }
            }
            if (freeToMove
                && (BotState.Flight.Tick(p, _goalWx, _goalWy, HazardSnapshot, routeField)
                    || _mode == Mode.Stand && !StateSpacePlanner.IsActive && !LegacyMovementLookahead.DirectClimbPending
                    && (BotState.Shaft?.Tick(p, routeField, HazardSnapshot, _goalWx, _goalWy) == true
                        || BotState.Rolling?.Tick(p, routeField, HazardSnapshot, _goalWx, _goalWy) == true)))
            {
                LegacyMovementLookahead.Reset();
                _haveLast = false;
                return;
            }

            if (LegacyMovementLookahead.DirectClimbPending)
            {
                if (LegacyMovementLookahead.Computing) return;
                if (LegacyMovementLookahead.Take(p, _goalWx, _goalWy) is { } climb)
                {
                    DispatchLegacy(climb, StateSpacePlanner.StandCell(p.position.X, p.position.Y));
                    return;
                }
            }

            if (routeField == null)
            {
                if (_mode == Mode.Stand && p.velocity == Vector2.Zero
                    && fieldJob is { IsCompleted: false } && !StateSpacePlanner.ExecRunning) return;
                if (BotState.Rolling != null && _mode == Mode.Stand && p.wingsLogic == 0 && p.AnyExtraJumpUsable()
                    && p.velocity == Vector2.Zero && !p.wet && !StateSpacePlanner.ExecRunning
                    && Math.Abs(p.Center.X-(_goalWx*16+8)) <= 20*16 && p.Bottom.Y-(_goalWy+1)*16 is > 0 and <= 320
                    && System.Diagnostics.Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds < 150) return;
                if (!StateSpacePlanner.ExecRunning && (_dryField || !StartLocalSegment(p))
                    && fieldJob is { IsCompletedSuccessfully: true, Result: false })
                {
                    LastStop = "route_field_error";
                    Stop();
                }
                return;
            }

            if (VanillaNavBridge.Enabled)
            {
                if (hazards?.Nearby.Length > 0)
                {
                    StopAtHazard("native_bridge_hazard_prediction_unavailable");
                    return;
                }
                VanillaNavBridge.Tick(p, _goalWx, _goalWy, _mode == Mode.Stand);
                return;
            }

            if (LegacyNativePrediction.Poll(p, out var nativePlan))
            {
                if (nativePlan != null)
                {
                    StuckSentinel.Reset();
                    DispatchLegacy(nativePlan, StateSpacePlanner.StandCell(p.position.X, p.position.Y));
                }
                else if (LegacyNativePrediction.Rejected)
                {
                    if (LegacyNativePrediction.UnsupportedPlacement) _preferPlacementFreeEdge = true;
                    if (RecordAttempt(p, false))
                        RecoverNoProgress(p, StateSpacePlanner.StandCell(p.position.X, p.position.Y), "native_prediction_rejected");
                }
                return;
            }

            if (_failureRecoveryPending)
            {
                PollFailureRecovery(); return;
            }
            if (_cycleEscapePending)
            {
                if (SettleAt.IsRunning || p.velocity != Vector2.Zero)
                {
                    if (System.Diagnostics.Stopwatch.GetElapsedTime(_cycleEscapeStartedAt).TotalSeconds < LocalRecoveryBudgetSeconds) return;
                    SettleAt.Stop();
                    LastStop = "local_cycle_no_stable_start";
                    DiagLog.Write($"[recede] {LastStop} velocity={p.velocity}");
                    Stop();
                    return;
                }
                _cycleEscapePending = false;
                RecoverNoProgress(p, StateSpacePlanner.StandCell(p.position.X, p.position.Y), _settlingRecoveryReason);
                return;
            }

            // 每帧判卡死(不只在重规划边界):~0.5s 内走安全步,真平线 6-8s 才放弃这一段。它挪的时候占用本帧控制
            if (StateSpacePlanner.NativeReplayMatches(p)) StuckSentinel.Reset();
            if (StuckSentinel.Tick(p, _goalWx, _goalWy))
            {
                if (FallBackFromOpenSurface("stuck")) return;
                // 【判死之前先叫一次 A*】。sentinel 数满四次说的正是"贪心蹭不动了",
                // 而那恰恰是 A* 该接手的时刻。可 A* 的唯一入口是 Trap(候选里没有一条降 H),
                // 黑曜石那种"每步降 3 分却走不出去"的局面够不上 Trap,A* 从头到尾没被叫过。
                // 现场:(1040,953) 下面一整片黑曜石,场知道要绕(往右挖穿几格或从左边走),
                // 可那收益要走十几格才兑现,贪心只看下一步,在 1036~1044 来回蹭到判死。
                var scell = ActExecutor.OriginCx(p);
                var sfield = routeField;
                int scy = ActExecutor.OriginCy(p);
                int sh = sfield != null && sfield.TryGetValue((scell, scy), out int h0) ? h0 : int.MaxValue;
                if (sfield != null && !TrapEscape.Busy
                    && TrapEscape.TryEscape(sfield, scell, scy, sh, _goalWx, _goalWy))
                {
                    EventLog.W(Ev.Sentinel, $"卡住了先叫 A* ({scell},{scy})H{sh} 而不是直接放弃");
                    StuckSentinel.Reset();
                    _haveLast = false;
                    return;
                }
                // A* 还在后台搜的时候别判死。TryEscape 刚开搜也返回 false,和"搜不出来"长得一样
                if (TrapEscape.Busy) { StuckSentinel.Reset(); return; }
                EventLog.W(Ev.Sentinel, $"GIVE-UP H平线 放弃这一段 goal=({_goalWx},{_goalWy})");
                LastStop = "stuck"; Stop();
                Chatter.Say("[TerraBlind] receding: stuck (sentinel) — abandoning leg");
                return;
            }
            if (StuckSentinel.Nudging) return;

            if (!NavigationGrapple.PlannedActive && p.velocity.Y != 0f && _mode != Mode.Mine
                && TryGrapple(p, routeField))
            {
                StateSpacePlanner.StopNav();
                LegacyMovementLookahead.Reset();
                _haveLast = false;
                return;
            }

            if (p.velocity.Y != 0 && !StateSpacePlanner.ExecRunning && ContinueAirborneFollow(p)) return;
            bool splicing = LegacyMovementLookahead.CanSplice;
            if (StateSpacePlanner.ExecRunning && !StateSpacePlanner.ReplayAtHandoff && !splicing) return;
            bool diveHandoff = StateSpacePlanner.ReplayAtHandoff && StateSpacePlanner.LastExecResult?.ControlledDive == true;
            if ((!StateSpacePlanner.ExecRunning || diveHandoff) && !waterFooting && p.wet && p.canFloatInWater && _mode != Mode.Mine)
            {
                var dive = StateSpacePlanner.PlanControlledDive(p, _goalWx, _goalWy, routeField, HazardSnapshot);
                if (dive != null)
                {
                    LegacyMovementLookahead.Reset();
                    DispatchLegacy(dive, StateSpacePlanner.StandCell(p.position.X, p.position.Y));
                    DiagLog.Write($"[recede-controlled-dive] target=({dive.GoalWx},{dive.GoalWy}) frames={dive.CostFrames}");
                    return;
                }
            }
            if (p.velocity.Y != 0f && !waterFooting) return;                   // wait until landed + settled
            if (AgentTools.YieldFollowLanding(p)) return;
            var prepared = LegacyMovementLookahead.Take(p, _goalWx, _goalWy);
            if (StateSpacePlanner.ExecRunning && prepared == null) return;

            // one label function everywhere: same rounding AND same body-fit snap as the planner's landing labels.
            var cell = StateSpacePlanner.StandCell(p.position.X, p.position.Y);
            if (splicing)
            {
                if (!BlocksCycleEdge(p, cell, (prepared.GoalWx, prepared.GoalWy)))
                    DispatchLegacy(prepared, cell);
                return;
            }
            if (_haveLast && _lastFrom.HasValue && _lastTarget.HasValue)
            {
                StateSpacePlanner.DecayMiss();
                _haveLast = false;
                var f = _lastFrom.Value; var t = _lastTarget.Value;
                int dxc = cell.Item1 - t.Item1, dyc = cell.Item2 - t.Item2;
                // 带上原始 px/py 和脚下踩的东西:格号是取整后的结论,差一行可能是真没到,也可能只是
                // 两把尺子读数不同。今天四个误判有三个当场就能证伪。如果日志里有这些原始值。
                int feetRow = (int)((p.position.Y + p.height) / 16f);
                var (bl, br) = Predicates.BodyCols(p);
                string under = "";
                for (int c = bl; c <= br; c++)
                    if (Predicates.IsGround(c, feetRow)) under += $"{c}:{Main.tile[c, feetRow].TileType} ";
                bool hit = StateSpacePlanner.Arrived(t.Item1, t.Item2, cell.Item1, cell.Item2, _lastPillar);
                bool nearbyLanding = !hit && !_lastPillar && cell != f && _lastLandPx != 0f
                    && p.gravDir == 1
                    && System.MathF.Abs(p.position.X - _lastLandPx) <= 6f
                    && System.MathF.Abs(p.position.Y - _lastLandPy) <= 4f
                    && VanillaContactRegion.ConnectedSupport(p.position,
                        new Vector2(_lastLandPx, p.position.Y), p.width, p.height);
                hit |= nearbyLanding;
                // MISS 才带规划落点:差一格是取整的结论,像素差才说明是仿真偏了还是执行飘了。vx 是残余速度
                // 规划器用【空输入】沉降算落点,执行器走完不刹车,这两个假设不一样就会系统性差一行。
                string gap = hit && !nearbyLanding || _lastLandPx == 0f ? "" :
                    $" plan={_lastLandPx:0.#},{_lastLandPy:0.#} d=({p.position.X - _lastLandPx:0.#},{p.position.Y - _lastLandPy:0.#}) vx={p.velocity.X:0.##}";
                EventLog.W(Ev.Exec, $"({f.Item1},{f.Item2})→({t.Item1},{t.Item2}) actual=({cell.Item1},{cell.Item2}) "
                    + $"{(nearbyLanding ? "HIT nearby support" : hit ? "HIT" : $"MISS d=({dxc},{dyc})")}{(_lastPillar ? " pillar" : "")} "
                    + $"px={p.position.X:0.#},{p.position.Y:0.#} cols[{bl}..{br}] feet={feetRow} under={(under == "" ? "空" : under.Trim())}{gap}");
                StateSpacePlanner.ReportLanding(f.Item1, f.Item2, t.Item1, t.Item2, cell.Item1, cell.Item2, hit);
                if (!hit && StateSpacePlanner.ExecFailCode == "local_edge_placement_actor_overlap")
                    _preferPlacementFreeEdge = true;
                if (!hit && StateSpacePlanner.ExecFailCode is "local_edge_drift" or "local_edge_stuck" or "local_edge_placement_blocked"
                    && FightCoordinator.EvasionRevision == _lastEdgeEvasionRevision && !p.immune
                    && _lastEdgeContext == EdgeContext(p, f, t))
                {
                    cycle.Reject(f, t, _lastEdgeContext);
                    DiagLog.Write($"[recede-edge-rejected] from={f} target={t} actual={cell} reason={StateSpacePlanner.ExecFailCode}");
                }
                if (cycle.Landed(f, t, cell, _lastEdgeContext))
                {
                    DiagLog.Write($"[recede-cycle] from={f} planned={t} landed={cell}");
                    Commitment.Clear();
                    if (!StateSpacePlanner.ExecRunning && (_dryField || StateSpacePlanner.PreserveTerrain))
                    {
                        RecoverNoProgress(p, cell, "local_route_cycle");
                        return;
                    }
                    if (!StateSpacePlanner.ExecRunning && !StateSpacePlanner.PreserveTerrain && cell.Item2 < _goalWy
                        && StateSpacePlanner.PlanPlatformDescent(p, _goalWx) is { } descent)
                    {
                        DiagLog.Write($"[recede-platform-descent] from={cell} to=({descent.GoalWx},{descent.GoalWy}) reason=closed_cycle");
                        StuckSentinel.Reset();
                        DispatchLegacy(descent, cell);
                        return;
                    }
                }
                if (!StateSpacePlanner.ExecRunning && !hit && StateSpacePlanner.RepeatedLanding(cell, f))
                {
                    RecoverNoProgress(p, cell, "repeated_missed_landing");
                    return;
                }
                if (RecordAttempt(p, hit) && !StateSpacePlanner.ExecRunning)
                {
                    RecoverNoProgress(p, cell, "execution_missed");
                    return;
                }
            }
            if (prepared != null && !BlocksCycleEdge(p, cell, (prepared.GoalWx, prepared.GoalWy)))
            {
                DispatchLegacy(prepared, cell);
                return;
            }
            if (StateSpacePlanner.ExecRunning) return;
            // freshness triggers (see RebuildFieldAsync). Off-field must wait for the swap, no compass here, and
            // letting StepAlongField run would fake a "walled_in" out of a coverage hole.
            if (_altered >= RebuildAltered)
                RebuildFieldAsync($"altered {_altered} tiles");
            else if (MazeWand.FieldEquipmentStale(routeField))
                RebuildFieldAsync("equipment change");
            if (!routeField.ContainsKey(cell))
            {
                if (_rebuilding || !ReferenceEquals(routeField, MazeWand.PeekFieldOrNull(_goalWx, _goalWy, _dryField))) return;
                if (cell != _offFieldCell) { _offFieldCell = cell; _offFieldTries = 0; }
                if (++_offFieldTries <= 1)
                {
                    RebuildFieldAsync("off-field");
                    return;
                }
                // 建过了还在场外:不再建,放行下去。StepAlongField 会报 EXPAND-EMPTY 然后走安全逃逸步,
                // 人挪一格就可能回到场里。停在这儿等一张永远不会包含这格的场才是真死锁。
                EventLog.W(Ev.Fail, $"OFF-FIELD {cell} 重建后仍不在场里 → 交给逃逸步");
            }
            else if (cell == _offFieldCell) { _offFieldCell = (int.MinValue, int.MinValue); _offFieldTries = 0; }
            // 后台 A* 搜完了就在这儿派发(派发必须在主线程)。搜索本身在 Task 里跑,
            // 这一帧只是取结果。主线程一次展开都不做
            if (_descentSteps > 0)
            {
                var descent = cell.Item2 < _goalWy ? StateSpacePlanner.PlanPlatformDescent(p, _goalWx) : null;
                if (descent != null)
                {
                    _descentSteps--;
                    DiagLog.Write($"[recede-platform-descent] from={cell} to=({descent.GoalWx},{descent.GoalWy}) continuation=true");
                    DispatchLegacy(descent, cell);
                    return;
                }
                _descentSteps = 0;
            }
            if (TrapEscape.Poll()) { StuckSentinel.Reset(); _haveLast = false; return; }
            if (TrapEscape.WaitingAtAnchor(p)) { StuckSentinel.Reset(); return; }
            Trap.JustTrapped = false;
            long stepStarted = System.Diagnostics.Stopwatch.GetTimestamp();
            StateSpacePlanner.SSResult res = null;
            if (_preferPlacementFreeEdge)
            {
                _preferPlacementFreeEdge = false;
                res = StateSpacePlanner.StepAlongField(_goalWx, _goalWy, routeField, includePlacement: false);
                if (res?.Steps.Count > 0)
                    DiagLog.Write($"[recede-placement-alternative] from={cell} to=({res.GoalWx},{res.GoalWy})");
                else
                {
                    res = null;
                    Trap.JustTrapped = false;
                }
            }
            res ??= StateSpacePlanner.StepAlongField(_goalWx, _goalWy, routeField);
            NavigationLatency.Search(System.Diagnostics.Stopwatch.GetElapsedTime(stepStarted).TotalMilliseconds, "first_segment");
            if (res?.BlockedByHazard == true && hazards != null)
            { RecoverHazard(p); return; }
            if (res?.BlockedByCycle == true)
            { RecoverNoProgress(p, cell, "local_route_cycle"); return; }
            // 贪心当场承认走不动(物理候选没一个降 H)。这是它的理论缺陷,补丁修不好。
            // 只在这一刻叫 A*,而且只搜"出这个坑"那一小段。别处照旧走贪心,它的好处一条不丢。
            bool canExcavate = _dryField && !StateSpacePlanner.PreserveTerrain &&
                res?.Steps.Count > 0 && res.Steps[0] is { Dig: true, MineTiles.Count: > 0 };
            if (Trap.JustTrapped && canExcavate)
                DiagLog.Write($"[recede-excavate] from={cell} target=({res.GoalWx},{res.GoalWy}) tiles={res.Steps[0].MineTiles.Count}");
            if (Trap.JustTrapped && !canExcavate)
            {
                if (StateSpacePlanner.PreserveTerrain)
                {
                    RecoverNoProgress(p, cell, "terrain_preserving_trap");
                    return;
                }
                if (AgentTools.ControlAllows(ControlBehavior.Placement, ControlChannels.ItemUse, delegated: true)
                    && !AgentTools.Control.ForbiddenAt(ControlBehavior.Placement, cell.Item1, cell.Item2)
                    && PlatformStock.TrySupplyMissing(p))
                {
                    Trap.Reset();
                    StuckSentinel.Reset();
                    return;
                }
                if (_dryField)
                {
                    RecoverNoProgress(p, cell, "breathable_route_trap");
                    return;
                }
                // 【只观测,不接管】。下面那几条既判断又动手(TryEscape 开搜就返回、Unstick 直接派活),
                // 换成 switch 会把副作用做两遍。先让它跟着跑,对不对看日志
                Triage.Observe(new StuckScene
                {
                    Cx = Trap.JustAt.x, Cy = Trap.JustAt.y,
                    GoalWx = _goalWx, GoalWy = _goalWy,
                    CurH = Trap.JustH,
                    FootBlockCol = Trap.FootBlockCol, FootBlockRow = Trap.FootBlockRow,
                    TrapEscapeBusy = TrapEscape.Busy,
                    CommitmentActive = Commitment.Active,
                    AnyPhysicsEdge = res != null && res.Steps.Count > 0,
                });
                var escField = MazeWand.PeekFieldOrNull(_goalWx, _goalWy, _dryField);
                if (escField != null
                    && TrapEscape.TryEscape(escField, Trap.JustAt.x, Trap.JustAt.y, Trap.JustH, _goalWx, _goalWy))
                {
                    StuckSentinel.Reset();   // A* 爬平台时 H 不降、横移也少,正是 sentinel 判卡死的特征
                    _haveLast = false;       // 这一段不是贪心选的边,别拿它去算失配权重
                    return;
                }
                if (TrapEscape.WaitingAtAnchor(p)) { StuckSentinel.Reset(); return; }
                // 【脚下有挖不动的列】排在承诺前面:这是有明确解法的具体障碍(挪一格就行),
                // 而承诺是"没别的办法了"才用的瞎猜。日志现场:黑曜石卡住后承诺把人往西推 8 格,
                // 正对着一整片黑曜石,东边一格就能挖。
                if (Trap.FootBlockCol >= 0 && !Commitment.Active && !TrapEscape.Busy
                    && Unstick.Handle("digdown", new Blocker(BlockKind.FootColUnmineable,
                        Trap.FootBlockCol, Trap.FootBlockRow,
                        $"tile{Main.tile[Trap.FootBlockCol, Trap.FootBlockRow].TileType}挖不动,往下的边发不出来")))
                { Trap.FootBlockCol = -1; return; }
                // A* 也出不去 → 退回承诺兜底。res 是贪心这一周期选的边,照常派发。
                // 【但 A* 还在搜的时候不许建承诺】。TryEscape 刚开搜也返回 false,和"A* 失败"
                // 长得一样 --- 那几十帧建了承诺,它就把人往别处拽,等结果回来人已经不在原地了。
                if (!Commitment.Active && !TrapEscape.Busy) Commitment.Begin(Trap.JustAt.x, Trap.JustAt.y, Trap.JustH);
                // 后台还在搜的这十几秒里 H 不降、位移也小,正是 sentinel 判卡死的特征。
                // 搜索本身就是"正在想办法",别在这期间把整段导航毙掉
                if (TrapEscape.Busy) StuckSentinel.Reset();
            }
            if (res == null || res.Steps.Count == 0)
            {
                if (AwaitSupport(p)) return;
                if (FallBackFromOpenSurface("walled_in")) return;
                DiagLog.Write($"[recede] STOP at {cell}: no physics edge at all");
                LastStop = "walled_in"; Stop(); Chatter.Say("[TerraBlind] receding: walled in"); return;
            }

            if (_mode != Mode.Mine && p.ZoneOverworldHeight && _goalWy <= cell.Item2
                && res.Steps[0] is { Dig: true, DigDir: MineDir.Down } && StartLocalSegment(p)) return;

            _altered += res.Altered;
            if (res.Steps.Exists(step => step.Dig || step.Pillar || step.Bridge
                || step.MineTiles?.Count > 0 || step.Frames?.Exists(frame => frame.Place) == true))
                VanillaNavBridge.TerrainAction();
            BeginAttempt(p);
            if (res.Steps.Exists(step => step.Frames is { Count: > 0 } frames && frames[0].Grapple.HasValue)
                || !LegacyNativePrediction.Start(p, res, _goalWx, _goalWy)) DispatchLegacy(res, cell);
        }

        static bool StartLocalSegment(Player player)
        {
            var destination = new Vector2(_goalWx * 16 + 8 - player.width / 2f, (_goalWy + 1) * 16 - player.height);
            float dx = destination.X - player.position.X;
            var walkTarget = new Vector2(player.position.X + Math.Clamp(dx, -160, 160), player.position.Y);
            var walkGoal = _mode == Mode.Reach && Math.Abs(dx) > 160 ? new Vector2(destination.X, player.position.Y) : destination;
            if (VanillaContactRegion.TryWalk(player, walkGoal, out var keys)
                && AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation, Math.Min(player.position.X, walkTarget.X) / 16,
                    player.position.Y / 16, (Math.Abs(walkTarget.X - player.position.X) + player.width) / 16, player.height / 16f)
                && (hazards == null || NavigationHazards.EdgeSafe(hazards.Nearby, player.position, walkTarget, null, null)))
            {
                VanillaPrediction.ApplyInput(player, new VanillaPrediction.Input(keys));
                if (!_startupWalkReported)
                {
                    DiagLog.Write($"[recede-first-input] source=local_walk field_pending=true elapsed_ms={System.Diagnostics.Stopwatch.GetElapsedTime(_startedAt).TotalMilliseconds:0.###}");
                    _startupWalkReported = true;
                }
                return true;
            }

            if (!FieldReady && player.velocity.Y == 0f && PrefersOpenSurface(ActExecutor.OriginCy(player), _goalWy))
                return false;

            int mobility = HashCode.Combine(player.releaseJump, player.wet, player.slowFall, player.mount.Active,
                player.gravDir, player.grapCount, player.maxRunSpeed, player.jumpSpeedBoost);
            var stamp = (player.position, player.velocity, TerrainStamp(player), mobility, AgentTools.Control.Revision);
            if (_noStartupPath == stamp) return false;
            if (StateSpacePlanner.PreserveTerrain && NavigationGrapple.StartCorridor(player, _goalWx, _goalWy, HazardSnapshot))
                return true;
            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            var segment = StateSpacePlanner.PlanStartupSegment(player, destination, HazardSnapshot);
            NavigationLatency.Search(System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds, "startup_segment");
            if (segment == null) { _noStartupPath = stamp; return false; }
            _noStartupPath = null;
            StateSpacePlanner.DispatchRecedingEdge(segment);
            _startupSegment = StateSpacePlanner.ExecRunning;
            if (_startupSegment)
            {
                NavigationGrapple.Prepare(player, new Vector2(segment.GoalWx * 16 + 8, (segment.GoalWy + 1) * 16 - player.height / 2f), _goalWx, _goalWy);
                DiagLog.Write($"[recede-local-segment] target=({segment.GoalWx},{segment.GoalWy}) frames={segment.CostFrames} field_pending=true");
            }
            return _startupSegment;
        }

        internal static bool TryShiftFooting(int x, int y)
        {
            if (!Active) return false;
            var player = Main.LocalPlayer;
            var from = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
            if (from == (x, y) || BlocksCycleEdge(player, from, (x, y))) return false;
            var destination = new Vector2(x * 16 + 8 - player.width / 2f, (y + 1) * 16 - player.height);
            var segment = StateSpacePlanner.PlanStartupSegment(player, destination, HazardSnapshot);
            if (segment == null || (segment.GoalWx, segment.GoalWy) != (x, y)) return false;
            DispatchLegacy(segment, from);
            if (!StateSpacePlanner.ExecRunning) return false;
            DiagLog.Write($"[recede-footing-shift] from={from} to=({x},{y}) goal=({_goalWx},{_goalWy})");
            return true;
        }

        internal static bool UpgradeAfterMining(Player player, StateSpacePlanner.ExecStep step, float frames)
        {
            if (!Active || !player.AnyExtraJumpUsable()) return false;
            var field = MazeWand.PeekFieldOrNull(_goalWx, _goalWy, _dryField);
            var cell = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
            if (field == null || !field.TryGetValue(cell, out int cost)) return false;
            var candidate = new StateSpacePlanner.SSResult { Found = true, StartPx = player.position.X,
                StartPy = player.position.Y, GoalWx = step.TargetCx, GoalWy = step.TargetCy,
                CurH = cost, CostFrames = frames };
            candidate.Steps.Add(step);
            if (!LegacyNativePrediction.Start(player, candidate, _goalWx, _goalWy, allowItemCooldown: true)) return false;
            _haveLast = false;
            DiagLog.Write($"[legacy-native-after-mine] from={cell} target=({step.TargetCx},{step.TargetCy})");
            return true;
        }


        static void DispatchLegacy(StateSpacePlanner.SSResult res, (int, int) cell)
        {
            var player = Main.LocalPlayer;
            var target = (res.GoalWx, res.GoalWy);
            if (res.Steps.Count>0 && res.Steps[0].Dig && player.velocity.Y==0
                && Math.Abs(player.velocity.X)>player.runSlowdown+player.runAcceleration
                && VanillaContactRegion.Supported(player.position,player.width,player.height))
            {
                float vx=player.velocity.X;
                float drift=vx*Math.Abs(vx)/(2*Math.Max(.01f,player.runSlowdown));
                if (!VanillaContactRegion.ConnectedSupport(player.position,player.position+Vector2.UnitX*drift,player.width,player.height))
                {
                    player.controlLeft=vx>0;
                    player.controlRight=vx<0;
                    player.controlJump=player.controlDown=false;
                    DiagLog.Write($"[dig-brake] feet={player.Bottom/16} vx={vx} drift={drift}");
                    return;
                }
            }
            if (hazards?.Known.Length > 0 && res.Steps.Exists(step => !NavigationHazards.StepSafe(hazards.Known, player.position, step)))
            { RecoverHazard(player); return; }
            if (BlocksCycleEdge(player, cell, target))
            { RecoverNoProgress(player, cell, "local_route_cycle"); return; }
            BeginAttempt(player);
            if (!res.NativeVerified && res.Steps.Count == 1 && res.Steps[0].Frames is { Count: > 0 } frames
                && !FallSafety.Immune(player))
            {
                if (FallSafety.LethalWithoutPlacement(player, frames))
                {
                    _preferPlacementFreeEdge = true;
                    DiagLog.Write($"[recede-unverified-placement-fall] from={cell} destination={target} frames={frames.Count}");
                    if (RecordAttempt(player, false)) RecoverNoProgress(player, cell, "unverified_lethal_drop");
                    return;
                }
                if (LethalLanding(player, frames[^1]) && !NavigationSurvival.CanMitigateFall(player))
                {
                    if (player.velocity == Vector2.Zero)
                    {
                        StateSpacePlanner.PenalizeEdges(new[] { (cell.Item1, cell.Item2, res.GoalWx, res.GoalWy) }, 200f);
                        if (RecordAttempt(player, false)) RecoverNoProgress(player, cell, "unverified_lethal_drop");
                    }
                    DiagLog.Write($"[recede-unverified-fall] from={cell} destination=({res.GoalWx},{res.GoalWy}) frames={frames.Count}");
                    return;
                }
            }
            TrackLanding(player, cell, res);
            res.KeepSubmerged = !res.ControlledDive && player.controlDown && StateSpacePlanner.HasFloatingFooting(player);
            StateSpacePlanner.DispatchRecedingEdge(res);
            if (StateSpacePlanner.ExecRunning && !res.ControlledDive)
            {
                if (res.Steps.Count > 0 && res.Steps[^1].LandPx > 0)
                    NavigationGrapple.Prepare(player, new Vector2(res.Steps[^1].LandPx, res.Steps[^1].LandPy) + player.Size / 2, _goalWx, _goalWy);
                LegacyMovementLookahead.Start(Main.LocalPlayer, res, _goalWx, _goalWy);
            }
        }

        static void TrackLanding(Player player, (int, int) cell, StateSpacePlanner.SSResult res)
        {
            var target = (res.GoalWx, res.GoalWy);
            _lastFrom = cell; _lastTarget = target; _haveLast = true;
            _lastEdgeEvasionRevision = FightCoordinator.EvasionRevision;
            _lastEdgeContext = EdgeContext(player, cell, target);
            _lastPillar = res.Steps.Count > 0 && res.Steps[^1].Pillar;
            _lastLandPx = res.Steps.Count > 0 ? res.Steps[^1].LandPx : 0f;
            _lastLandPy = res.Steps.Count > 0 ? res.Steps[^1].LandPy : 0f;
        }

        internal static bool LethalLanding(Player player, PhysicsSimulator.ControlInput last)
        {
            int fallStart = player.velocity.Y * player.gravDir > 0 ? player.fallStart : (int)(player.position.Y / 16);
            return FallSafety.LandingDamage(player, new Vector2(last.Px, last.Py), fallStart) >= player.statLife;
        }

        static bool TryGrapple(Player player, System.Collections.Generic.Dictionary<(int, int), int> field)
        {
            int margin = _mode == Mode.Reach ? (Player.tileRangeX + Math.Max(1, (_toolReachBoost ?? 0) + 1)) * 16 : 0;
            if (!NavigationGrapple.TryStart(player, field, _goalWx, margin, HazardSnapshot)) return false;
            StuckSentinel.Reset();
            return true;
        }
    }
}
