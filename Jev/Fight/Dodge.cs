using System;
using System.Net.Http;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Port = TerraBlind.JevariaCombat;

namespace TerraBlind
{
	// Jev 说往哪躲
	public enum Dir { Up, UpRight, Right, DownRight, Down, DownLeft, Left, UpLeft, Stay }
	// 水平 Medium 是钩爪；垂直 Medium 是向上钩爪，Large 是坐骑
	public enum Size { Small, Medium, Large, None }
	public readonly record struct DodgeAction(Dir Direction, Size Horizontal, Size Vertical, Vector2? HookTarget = null, bool Dash = false)
	{
		internal bool Glide { get; init; }
		public static DodgeAction Idle => new(Dir.Stay, Size.None, Size.None);
	}

	// boss 战的走位。Jev 每次反应给方向和幅度,反射层每帧把它翻成按键
	public static class Dodge
	{
		sealed class ActorState
		{
		    public bool Enabled = false;
		    public readonly Port.GameSensor _sensor = new();
		    public readonly Port.GameMovement _movement = new();
		    public readonly BossDash Dash = new();
		    public readonly Port.ProjectileAim _attack = new();
		    public readonly BossSkills Skills = new();
		    public ChargePattern Charges = new();
		    public BossSequence Sequence = new();
		    public string ExpectedAttack;
		    public float ExpectedState;
		    public int AttackEta, AttackSupport;
		    public NPC ObservedBoss;
		    public Port.BattleOrders Orders;
		    public bool LocalOnly;
		    public ulong NextLocalMove;
		    public Port.FeatherfallMotion Featherfall = new();
		    public Port.SafeCircle? SafeZone;
		    public Port.CombatSnapshot _snapshot;
		    public string _movementReason = "";
		    public string Last = "idle";
		    public bool OwnsMovement;
		    public DodgeAction Action = DodgeAction.Idle;
		    public Dictionary<string, DodgeAction> _availableActions = new();
		    public string _lastBlocked = "";
		    public float Confidence;
		    public int LatencyMs;
		    public string Probs = "";
		    public string TopTwo = "";
		    public Dir? AppliedDecisionDirection;
		    public volatile bool _busy;
		    public long _billingRetryAt;
		    public ulong _localEscapeRefreshTick;
		    public DodgeAction _localEscapeAction = DodgeAction.Idle;
		    public volatile Reply _pending;
		    public int _requestSequence;
		    public int _appliedSequence;
		    public int _checkedDodgeSequence;
		    public int _expiredJumpSequence = -1;
		    public bool _recheckOnLanding;
		    public ulong _nextDodgeCheck;
		    public ulong RecheckExitUntil;
		    public bool _bossContactInWindow;
		    public DodgeAction? _dodgeFallback;
		    public int _blockedDodgeSequence = -1;
		    public ulong _nextWaitingCheck;
		    public DodgeAction? _waitingAction;
		    public DodgeAction _appliedAction = DodgeAction.Idle;
		    public DodgeAction _completedAction = DodgeAction.Idle;
		    public long _completedDurationMs;
		    public long _releasedAtMs = -1;
		    public string _lastApplied = "";
		    public long _actAt = -100000;
		    public int _answer;
		    public string _gate = "";
		    public string AttackState = "idle";
		    public int _bossPrevHp = -1;
		    public readonly Dictionary<int, (NPC Target, int Life)> ChildHealth = new();
		    public readonly int[] _dpsRing = new int[60];
		    public int _dpsAt;
		    public readonly int[] _dpsHist = new int[30];
		    public int _histAt;
		    public int _histCount;
		    public int _secFrames;
		    public int BossDps;
		    public int DpsTypical;
		    public int DpsPct = 100;
		    public bool _inFight;
		    public ulong _fightStart;
		    public int _fightHits;
		    public int _fightHitHp;
		    public int _fightDotHp;
		    public int _fightBossDmg;
		    public int _prevHp = -1;
		    public int PendingHitDamage;
		    public bool _flying;
		    public float _prevWing;
		    public bool _priorSaid;
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		public static ref bool Enabled => ref BotState.Enabled;
		// 对照组:把 Jev 换成随机选择器
		public static bool RandomBrain = false;
		const string Owner = "dodge";
		// 别把远处的 boss 当不存在
		// 走位层每隔几帧就 Release 一次,没有任何东西再把人拉回来
		const int CareCells = 200;
		// 量墙用另一把尺子。
		const int RoomScanCells = 60;
		// 离地图边界这么近就当撞墙。
		const int EdgeCells = 40;
		// 意图过期就退回保守行为。
		const long IntentTtlMs = 1500;

		static Port.GameSensor _sensor => BotState._sensor;
		static Port.GameMovement _movement => BotState._movement;
		static Port.ProjectileAim _attack => BotState._attack;
		static ref Port.CombatSnapshot _snapshot => ref BotState._snapshot;
		public static Port.CombatSnapshot Snapshot => _snapshot;
		public static float MovementReserveScale { get => _sensor.MovementReserveScale; set => _sensor.MovementReserveScale = value; }
		static ref string _movementReason => ref BotState._movementReason;
		public static ref string Last => ref BotState.Last;
		internal static bool OwnsMovement { get => BotState.OwnsMovement; private set => BotState.OwnsMovement = value; }
		internal static bool Fighting => Enabled && _inFight;
		internal static Port.BattleOrders LiveOrders(Player actor, out NPC boss)
		{
			var state = actorStates.For(actor);
			boss = state.ObservedBoss;
			return Config.I.BossDecisionEnabled && state.Enabled && state._inFight && boss is { active: true } ? state.Orders : null;
		}

		static Player Teammate(Player p) => HostedBot.IsHosted(p) ? Main.player[0] : AgentTools.BoundLeader;

		internal static string TeamPosition(Player bot, Player human, NPC boss)
		{
			var delta = (human.Center - bot.Center) / 16f;
			string target = (uint)boss.target < Main.maxPlayers && Main.player[boss.target] is { active: true, dead: false } t
				? t == bot ? "you" : t == human ? "teammate" : "other player" : "unknown";
			return $"World tiles (+y down): you ({bot.Center.X/16:F1},{bot.Center.Y/16:F1}), teammate ({human.Center.X/16:F1},{human.Center.Y/16:F1}), teammate offset dx={delta.X:F1}, dy={delta.Y:F1}. Boss targeting {target}.";
		}
		internal static void YieldMovement()
		{
			OwnsMovement = false;
			AxisLock.Release(Owner);
		}

		internal static void ObserveWhileMovementOwned(Player player, string movementOwner)
		{
			BotState.Skills.Reset();
			YieldMovement();
			if (!Enabled || !AgentPermissions.Dodge || PvpDuel.Active || PlayerCombat.Active
				|| Boss(player, out _) is not { } boss) return;
			if (!_inFight) FightStart();
			AppliedDecisionDirection = null;
			_appliedAction = DodgeAction.Idle;
			Gate(movementOwner + ": preparing next dodge");
			ObserveBoss(player, boss, movementOwner);
		}
		public static ref DodgeAction Action => ref BotState.Action;
		static ref Dictionary<string, DodgeAction> _availableActions => ref BotState._availableActions;
		static ref string _lastBlocked => ref BotState._lastBlocked;
		public static ref float Confidence => ref BotState.Confidence;
		public static ref int LatencyMs => ref BotState.LatencyMs;
		// jev判的概率分布。
		public static ref string Probs => ref BotState.Probs;
		public static ref string TopTwo => ref BotState.TopTwo;
		internal static Dir? AppliedDecisionDirection { get => BotState.AppliedDecisionDirection; private set => BotState.AppliedDecisionDirection = value; }

		public const string Url = "https://api.typesafe.ai/v1/systemone";
		public const string Model = "jev-latest";
		static readonly HttpClient _http = new() { Timeout = System.TimeSpan.FromSeconds(5) };
		static bool _busy { get => BotState._busy; set => BotState._busy = value; }
		static ref long _billingRetryAt => ref BotState._billingRetryAt;
		static ref ulong _localEscapeRefreshTick => ref BotState._localEscapeRefreshTick;
		static ref DodgeAction _localEscapeAction => ref BotState._localEscapeAction;
		static Reply _pending { get => BotState._pending; set => BotState._pending = value; }
		// 发出去的那份现场,答案回来时一起记进日志。
		sealed class RequestContext
		{
			public int Sequence;
			public int BossType;
			public long SentAtMs;
			public string Facts;
			public string Blocked;
			public Dictionary<string, DodgeAction> Actions;
			public readonly Dictionary<string, BossSkills.Choice> Skills = new();
		}
		sealed class Reply
		{
			public RequestContext Request;
			public string Packed;
		}
		static ref int _requestSequence => ref BotState._requestSequence;
		static ref int _appliedSequence => ref BotState._appliedSequence;
		static ref DodgeAction _appliedAction => ref BotState._appliedAction;
		static ref DodgeAction _completedAction => ref BotState._completedAction;
		static ref long _completedDurationMs => ref BotState._completedDurationMs;
		static ref long _releasedAtMs => ref BotState._releasedAtMs;
		static ref string _lastApplied => ref BotState._lastApplied;
		static ref long _actAt => ref BotState._actAt;
		// 第几次回答,一次回答只触发一次的动作用它去重
		static ref int _answer => ref BotState._answer;
		static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();

		// 部件大多没有 boss 标志。见Conbat.cs
		static bool IsBossLike(NPC npc)
			=> npc.boss || Combat.BossPart(npc.type) || Combat.DodgeOnlyPart(npc.type)
			|| Combat.DestroyerSegment(npc.type) || npc.type == Terraria.ID.NPCID.Probe;

		// 返回最近的那一段
		static NPC Boss(Player p, out int dist)
		{
			dist = -1;
			NPC best = null;
			int pcx = (int)(p.Center.X / 16f), pcy = (int)(p.Center.Y / 16f);
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (npc == null || !npc.active || npc.friendly || !IsBossLike(npc)) continue;
				int d = System.Math.Abs((int)(npc.Center.X / 16f) - pcx)
					  + System.Math.Abs((int)(npc.Center.Y / 16f) - pcy);
				if (d > CareCells && !(npc.boss && npc == BotState.ObservedBoss)) continue;
				if (best != null && d >= dist) continue;
				dist = d;
				best = npc;
			}
			return best;
		}

		static bool ObserveBoss(Player p, NPC boss, string movementOwner = null)
		{
			Port.ProjectileMotion.Observe();
			_sensor.Observe(p);
			var state = BotState;
			bool travelling = state.Skills.Travel.Ticks > 0;
			state.Skills.ObserveTravel(p);
			if (travelling && state.Skills.Travel.Ticks == 0)
			{
				state.RecheckExitUntil = Main.GameUpdateCount + Port.DecisionFacts.ImmediateTicks;
				state._nextWaitingCheck = 0;
				state._dodgeFallback = null;
			}
			state.Featherfall.Observe(Main.GameUpdateCount, p.velocity.Y, Port.GameMovement.AirGravity(p.position.Y),
				_appliedAction.Vertical == Size.Small && Vec(_appliedAction.Direction).Y > 0 &&
				Port.GameMovement.CanGlide(p) && p.velocity.Y < p.maxFallSpeed);
			state.SafeZone = ArenaObserver.Find(p, boss);
			var backend = DecisionBackend.ForBoss(NativeAgent.TaskActor);
			bool localOnly = !RandomBrain && (string.IsNullOrWhiteSpace(backend.Key) ||
				_clock.ElapsedMilliseconds < System.Threading.Interlocked.Read(ref _billingRetryAt));
			if (state.LocalOnly != localOnly)
			{
				state.LocalOnly = localOnly;
				state.Orders = null;
				state.NextLocalMove = 0;
				state.Skills.Reset();
				_pending = null;
				_appliedSequence = _requestSequence;
				_actAt = -100000;
				Action = DodgeAction.Idle;
				LatencyMs = 0;
				DiagLog.Write(localOnly ? "[dodge] local movement" : "[dodge] decision movement");
			}
			if (state.ObservedBoss is not { active: true }) state.Orders = null;
			if (!localOnly) state.Orders ??= new();
			if (state.ObservedBoss != boss)
			{
				state.NextLocalMove = 0;
				state.ObservedBoss = boss;
				state.Charges = new();
				state.Sequence = new();
			}
			state.ExpectedAttack = null;
			if (boss.boss)
			{
				state.Sequence.Observe(Main.GameUpdateCount, boss.ai[0]);
				if (state.Sequence.Predict(out state.ExpectedState, out state.AttackEta, out state.AttackSupport))
				{
					state.ExpectedAttack = BossEvents.For(boss).Attack(state.ExpectedState);
					if (state.ExpectedAttack != null && state.AttackEta == 12)
						DiagLog.Write($"[boss_sequence] state={state.ExpectedState} eta=12 support={state.AttackSupport} {state.ExpectedAttack}");
				}
			}
			if (boss.boss && (uint)boss.target < Main.maxPlayers &&
				Main.player[boss.target] is { active: true, dead: false } chargeTarget)
			{
				state.Charges.Observe(boss.whoAmI, Main.GameUpdateCount, boss.ai[0], chargeTarget.Center - boss.Center, boss.velocity);
				if (ChargeWindow(p) == 12)
					DiagLog.Write($"[charge] target={boss.whoAmI} eta=12 speed={state.Charges.Speed:F1}");
			}

			int charge = ChargeWindow(p);
			BattleJournal.Observe(p, boss, state.ExpectedAttack, state.ExpectedState, state.AttackEta, charge, state.Charges);
			if (BattleOverlay.On(0))
			{
				var path = BattleOverlay.Path(p);
				if (path != null && (movementOwner != null || !ForecastDodge(p, _appliedAction, path.Length, null, path).Known)) path = null;
				BattleOverlay.Observe(p, boss, charge, state.Charges,
					state.ExpectedAttack == null ? null : BossEvents.For(boss).AttackName(state.ExpectedState), state.AttackEta, path, state.SafeZone);
			}
			if (localOnly)
			{
				if (_snapshot == null || Main.GameUpdateCount >= state.NextLocalMove)
				{
					_appliedSequence = ++_requestSequence;
					_snapshot = _sensor.Capture(p, (ulong)_appliedSequence, ToIntent(_appliedAction), 0);
					if (_snapshot == null) return false;
					_snapshot = FocusTarget(p, _snapshot);
					state.NextLocalMove = Main.GameUpdateCount + Port.DecisionFacts.DodgeForecastTicks / 3;
				}
				return true;
			}
			var done = _pending;
			if (done != null)
			{
				_pending = null;
				if (!RandomBrain) Parse(done);
			}
			if (RandomBrain) RandomPick(boss.type);
			else if (!_busy && _pending == null)
			{
				_snapshot = _sensor.Capture(p, (ulong)(_requestSequence + 1), ToIntent(_completedAction), _completedDurationMs);
				if (_snapshot == null) return false;
				_snapshot = FocusTarget(p, _snapshot);
				var contactThreats = Port.GameSensor.NearbyContactThreats(p, _snapshot);
				Port.CombatEntity BodyHit(Port.CombatEntity e) => e with { Damage = FightCoordinator.EstimateIncomingDamage(p, e.Damage) };
				_snapshot = _snapshot with
				{
					Bosses = _snapshot.Bosses.Select(BodyHit).ToArray(),
					Parts = _snapshot.Parts.Select(BodyHit).ToArray(),
					Projectiles = _snapshot.Projectiles.Select(e =>
					{
						var shot = Main.projectile[e.Id];
						float scale = shot.reflected || ProjectileID.Sets.PlayerHurtDamageIgnoresDifficultyScaling[shot.type]
							? 1f : Main.GameModeInfo.EnemyDamageMultiplier;
						return e with { Damage = FightCoordinator.EstimateIncomingDamage(p, e.Damage * 2f * scale, shot.ArmorPenetration) };
					}).ToArray()
				};
				for (int i = 0; i < contactThreats.Length; i++)
					contactThreats[i].Entity = BodyHit(contactThreats[i].Entity);
				string facts = Facts(p, boss, contactThreats, movementOwner);
				string criteria = ActionCriteria(p, contactThreats);
				var request = new RequestContext
				{
					Sequence = ++_requestSequence,
					BossType = boss.type,
					SentAtMs = _clock.ElapsedMilliseconds,
					Facts = facts,
					Blocked = _lastBlocked,
					Actions = _availableActions
				};
				_lastBlocked = "";
				var skill = movementOwner == null ? BotState.Skills.Options(p, Main.npc[_snapshot.Boss.Id], request.Skills, ref facts) : null;
				if (skill?["criteria"] is JsonObject techniques)
				{
					foreach (var (id, candidate) in request.Skills)
					{
						var move = candidate.Move;
						if (move.Source != "weapon" || move.Dx == 0 && move.Dy == 0) continue;
						if (criteria.Length > 0) criteria += ",";
						criteria += Quote(id) + ":" + Quote("Attack and reposition together. " + techniques[id]);
						request.Actions[id] = DodgeAction.Idle;
						techniques.Remove(id);
					}
					if (techniques.Count == 1) skill = null;
				}
				request.Facts = facts;
				Fire(backend, Body(facts, criteria, skill), request);
			}
			return true;
		}

		public static void Tick(bool allowMovement = true, bool scriptAttack = false)
		{
			OwnsMovement = false;
			AppliedDecisionDirection = null;
			if (!Enabled || !AgentPermissions.Dodge) { Release(); return; }
			var p = Main.LocalPlayer;
			if (p != null && p.active && p.dead) FightEnd("Death");
			if (p == null || !p.active || p.dead) { Release(); return; }
			BotState.Dash.Observe(p);
			if (FightCoordinator.HoldingFallProtection(p)) { Gate("fall protection"); return; }
			if (Manual.On) { Gate("人工"); Release(); return; }
			if (Main.gameMenu || Main.playerInventory && !NativeAgent.Processing) { Gate("paused"); _movement.Release(p); return; }
			bool manualInput = p.controlLeft || p.controlRight || p.controlUp || p.controlDown
				|| p.controlJump || p.controlHook || p.controlMount;
			if (scriptAttack) manualInput = false;

			var boss = Boss(p, out int dist);
			if (boss == null) { FightEnd("BossGone"); Gate("no boss"); Release(); return; }
			if (!_inFight) FightStart();
			if (!ObserveBoss(p, boss)) { Release(); return; }

			if (!allowMovement)
			{
				AxisLock.Release(Owner);
				Gate("movement already supplied");
				return;
			}
			bool fresh = _snapshot != null && _actAt > _releasedAtMs
				&& _clock.ElapsedMilliseconds - _actAt <= IntentTtlMs;
			bool localEscape = !manualInput && (!fresh || Action.Direction == Dir.Stay) && p.honeyWet && !p.ignoreWater;
			if (localEscape && (_snapshot == null || Main.GameUpdateCount >= _localEscapeRefreshTick))
			{
				_snapshot = _sensor.Capture(p, (ulong)_requestSequence, ToIntent(_completedAction), _completedDurationMs);
				_localEscapeRefreshTick = Main.GameUpdateCount + 12;
				var left = Port.GameSensor.DryLandingOffset(p, -1);
				var right = Port.GameSensor.DryLandingOffset(p, 1);
				bool steerLeft = left.HasValue && (!right.HasValue || left.Value.LengthSquared() <= right.Value.LengthSquared());
				_localEscapeAction = steerLeft ? new DodgeAction(Dir.Left, Size.Small, Size.None)
					: right.HasValue ? new DodgeAction(Dir.Right, Size.Small, Size.None) : DodgeAction.Idle;
			}
			else if (!localEscape) _localEscapeRefreshTick = 0;
			var action = localEscape ? _localEscapeAction : fresh ? Action : DodgeAction.Idle;
			bool reposition = !manualInput && !localEscape && !BotState.Skills.MovingAttack && action == DodgeAction.Idle
				&& Combat.Enabled && AgentPermissions.CanAttack(delegated: true)
				&& AttackState == "no firing solution"
				&& TryDryFiringStep(p, boss, out action);
			var state = BotState;
			bool canBridge = !state.LocalOnly && !fresh && !manualInput && !localEscape && !reposition && !RandomBrain
				&& _snapshot != null && !RecedingNav.Active && !AgentTools.ControlSession.PrimaryActive;
			if (!canBridge)
			{
				state._nextWaitingCheck = 0;
				state._waitingAction = null;
			}
			else if (Main.GameUpdateCount >= state._nextWaitingCheck)
			{
				int horizon = LatencyMs > 0 ? DecisionTicks(LatencyMs) : Port.DecisionFacts.DodgeForecastTicks;
				if (state.SafeZone.HasValue) horizon = Port.DecisionFacts.DodgeForecastTicks;
				state._nextWaitingCheck = Main.GameUpdateCount + (ulong)Math.Max(1, horizon / 2);
				state._waitingAction = ChooseDodge(p, LatencyMs > 0 ? Action : DodgeAction.Idle, horizon, waiting: true);
			}
			bool bridging = state._waitingAction is { };
			if (bridging) action = state._waitingAction.Value;
			if (manualInput || _snapshot == null || !state.LocalOnly && !fresh && !localEscape && !reposition && !bridging)
			{
				AxisLock.Release(Owner);
				_movement.Release(p);
				_movementReason = "";
				_appliedAction = DodgeAction.Idle;
				if (!manualInput && !RecedingNav.Active && !AgentTools.ControlSession.PrimaryActive
					&& AxisLock.Held(Ax.Move).Length == 0) Port.GameMovement.BrakeAtArenaEdge(p);
				Gate(manualInput ? "movement already supplied" : "awaiting fresh dodge intent");
				return;
			}

			// 羽落要按住 up,所以也拿 Vertical
			if (!AxisLock.Take(Owner, Ax.Move | Ax.Jump | Ax.Vertical, () => Enabled))
			{ Gate("Move axis taken by " + AxisLock.Held(Ax.Move)); _movement.Release(p); _appliedAction = DodgeAction.Idle; _lastApplied = ""; return; }

			Gate(localEscape ? "local honey escape" : reposition ? "local firing step" : bridging ? "local dodge while decision is pending"
				: $"driving {boss.TypeName} {dist}格 act={action.Direction}/{action.Horizontal}/{action.Vertical}");
			Drive(p, boss, dist, action, bridging || BotState.Skills.MovingAttack);
			BotState.Skills.Gear(p, _snapshot.Boss.Id);
			if (fresh && !RandomBrain && !localEscape && !reposition
				&& _appliedAction.Direction != Dir.Stay && _appliedAction.Direction == action.Direction)
				AppliedDecisionDirection = _appliedAction.Direction;
		}

		static bool TryDryFiringStep(Player p, NPC boss, out DodgeAction action)
		{
			action = DodgeAction.Idle;
			float range = p.HeldItem.shoot == ProjectileID.ThornChakram
				? p.HeldItem.shootSpeed * 30 : float.PositiveInfinity;
			if (Vector2.DistanceSquared(p.MountedCenter, boss.Center) <= range * range
				&& Collision.CanHitLine(p.MountedCenter, 1, 1, boss.Center, 1, 1)) return false;
			int? left = Port.GameSensor.DryFiringStep(p, boss.Center, -1, range);
			int? right = Port.GameSensor.DryFiringStep(p, boss.Center, 1, range);
			if (!left.HasValue && !right.HasValue && p.HeldItem.shoot == ProjectileID.ThornChakram
				&& Vector2.DistanceSquared(p.MountedCenter, boss.Center) > range * range)
			{
				int side = System.Math.Sign(boss.Center.X - p.MountedCenter.X);
				if (side != 0 && Port.GameSensor.DryFiringStep(p, boss.Center, side, range, allowApproach: true).HasValue)
				{
					action = new DodgeAction(side < 0 ? Dir.Left : Dir.Right, Size.Small, Size.None);
					return true;
				}
			}
			if (!left.HasValue && !right.HasValue) return false;
			action = new DodgeAction(left.HasValue && (!right.HasValue || left.Value <= right.Value) ? Dir.Left : Dir.Right,
				Size.Small, Size.None);
			return true;
		}

		// 写 HUD 状态,变了才进日志
		static ref string _gate => ref BotState._gate;
		static void Gate(string why)
		{
			Last = why;
			int cut = why.IndexOf(" act=", System.StringComparison.Ordinal);
			string key = cut > 0 ? why.Substring(0, cut) : why;
			if (key == _gate) return;
			_gate = key;
			DiagLog.Write("[dodge] " + why);
		}

		// 方向拆成左右和上下,上是 -1
		static (int X, int Y) Vec(Dir d) => d switch
		{
			Dir.Up => (0, -1),
			Dir.UpRight => (1, -1),
			Dir.Right => (1, 0),
			Dir.DownRight => (1, 1),
			Dir.Down => (0, 1),
			Dir.DownLeft => (-1, 1),
			Dir.Left => (-1, 0),
			Dir.UpLeft => (-1, -1),
			_ => (0, 0),
		};
		static string ActionName(DodgeAction action)
		{
			if (action.Glide) return action.Direction == Dir.Stay ? "Glide" : action.Direction + "Glide";
			if (action.Dash) return action.Direction + "Dash";
			if (action.Direction == Dir.Stay) return "Stay";
			var (x, y) = Vec(action.Direction);
			return (x == 0 ? "" : (x < 0 ? "Left" : "Right") + action.Horizontal)
				+ (y == 0 ? "" : (y < 0 ? "Up" : "Down") + action.Vertical);
		}
		static Port.DodgeIntent ToIntent(DodgeAction action) => new(
			(Port.DodgeDirection)action.Direction,
			System.Enum.Parse<Port.Magnitude>(action.Horizontal.ToString()),
			System.Enum.Parse<Port.Magnitude>(action.Vertical.ToString()), action.Dash);

		static DodgeAction FromIntent(Port.DodgeIntent intent, Vector2? hook = null) => new(
			(Dir)intent.Direction, System.Enum.Parse<Size>(intent.HorizontalSize.ToString()),
			System.Enum.Parse<Size>(intent.VerticalSize.ToString()), hook, intent.Dash);

		static void Drive(Player p, NPC boss, int dist, DodgeAction action, bool locallyValidated)
		{
			OwnsMovement = true;
			var state = BotState;
			bool checkMove = !RandomBrain && !locallyValidated && action == Action;
			if (checkMove)
			{
				if (state._expiredJumpSequence == _appliedSequence)
				{
					var horizontal = Vec(action.Direction).X;
					action = horizontal == 0 ? DodgeAction.Idle :
						new DodgeAction(horizontal < 0 ? Dir.Left : Dir.Right, action.Horizontal, Size.None, action.HookTarget);
				}
				int responseTicks = state.LocalOnly ? Port.DecisionFacts.DodgeForecastTicks : DecisionTicks(LatencyMs);
				int lookahead = Math.Max(responseTicks, Port.DecisionFacts.AdvisoryTicks);
				bool exiting = Main.GameUpdateCount < state.RecheckExitUntil;
				int contact = -1;
				if (!p.immune || p.immuneTime < lookahead)
				{
					foreach (var npc in Main.ActiveNPCs)
					{
						if (npc.friendly || npc.damage <= 0) continue;
						int eta = Port.DecisionFacts.FramesUntilContact(npc.Center - p.Center,
							npc.velocity - p.velocity, (npc.Size + p.Size) * .5f, lookahead);
						if (eta >= 0 && (contact < 0 || eta < contact)) contact = eta;
					}
					foreach (var shot in Main.ActiveProjectiles)
					{
						if (!shot.hostile || shot.damage <= 0 || Port.ProjectileMotion.IsBeam(shot)) continue;
						int eta = Port.DecisionFacts.FramesUntilContact(shot.Center - p.Center,
							Port.ProjectileMotion.Velocity(shot) - p.velocity, (shot.Size + p.Size) * .5f, lookahead);
						if (eta >= 0 && (contact < 0 || eta < contact)) contact = eta;
					}
					foreach (var beam in Port.ProjectileMotion.Beams)
					{
						int eta = beam.Contact(p.Center, p.velocity, p.Size, lookahead);
						if (eta >= 0 && (contact < 0 || eta < contact)) contact = eta;
					}
				}
				int launch = ChargeWindow(p);
				if (launch > 0 && (contact < 0 || launch < contact)) contact = launch;
				bool newContact = contact >= 0 && (contact <= Port.DecisionFacts.ImmediateTicks || !state._bossContactInWindow
					|| Main.GameUpdateCount + (ulong)contact < state._nextDodgeCheck);
				bool leftDanger = contact < 0 && state._bossContactInWindow;
				state._bossContactInWindow = contact >= 0;
				bool newReply = state._checkedDodgeSequence != _appliedSequence;
				bool landed = state._recheckOnLanding && p.velocity.Y == 0f && p.releaseJump;
				if (newReply || landed) state._recheckOnLanding = false;
				bool chargeDue = launch > 0 && state._nextDodgeCheck > Main.GameUpdateCount + 3;
				if (newReply || newContact || landed || leftDanger || chargeDue || exiting || Main.GameUpdateCount >= state._nextDodgeCheck)
				{
					state._checkedDodgeSequence = _appliedSequence;
					int delay = contact >= 0 ? Math.Min(responseTicks, contact / 2) : responseTicks;
					if (state.SafeZone.HasValue) delay = Math.Min(delay, Port.DecisionFacts.DodgeForecastTicks / 2);
					if (launch > 0 || Port.ProjectileMotion.Beams.Count > 0) delay = Math.Min(delay, 3);
					state._nextDodgeCheck = Main.GameUpdateCount + (ulong)Math.Max(1, delay);
					bool resume = newReply || leftDanger || landed;
					var liveAction = !resume && state._dodgeFallback is { } held ? held : action;
					int horizon = contact > Port.DecisionFacts.DodgeForecastTicks ? lookahead :
						contact >= 0 || exiting ? Math.Max(responseTicks, Port.DecisionFacts.DodgeForecastTicks) : responseTicks;
					var fallback = ChooseDodge(p, liveAction, horizon, false);
					if (landed) DiagLog.Write($"[dodge] landing recheck #{_appliedSequence} {ActionName(liveAction)} -> {ActionName(fallback ?? liveAction)}");
					if (resume || fallback.HasValue) state._dodgeFallback = fallback;
					if (contact >= 0) DiagLog.Write($"[dodge] contact check #{_appliedSequence} in {contact} ticks action={ActionName(liveAction)} checked={ActionName(fallback ?? liveAction)}");
					if (fallback is { } escape)
						DiagLog.Write($"[dodge] live recheck #{_appliedSequence} {ActionName(liveAction)} -> {ActionName(escape)}");
				}
			}
			if (checkMove && state._dodgeFallback is { } replacement) action = replacement;
			else if (checkMove && p.mount.Active && _movement.ContinueMount(p, ToIntent(action), _appliedSequence) is { } keep)
			{
				var live = _sensor.Capture(p, (ulong)_appliedSequence, keep, 0);
				int horizon = Port.DecisionFacts.DodgeForecastTicks;
				var path = state.SafeZone.HasValue ? new Vector2[horizon] : null;
				if (live != null && live.AvailableActions.Any(o => o.Intent == keep)
					&& SimulateDodge(p, FromIntent(keep), horizon, ContactThreats(p, live, horizon), path, true, out _)
						is { Known: true, Entry: null, ContactTick: null }
					&& state.SafeZone?.Trace(path).Ticks is not > 0)
				{
					action = FromIntent(keep);
					if (AuditDodge) DiagLog.Write($"[dodge] continuing mount #{_appliedSequence} {ActionName(action)}");
				}
			}
			var execution = _snapshot with { Sequence = (ulong)_appliedSequence };
			bool recoverAttachment = HostedBot.IsHosted(p) && !HostedBot.IsPiloted(p);
			DodgeAction Applied(Port.ActionResult input, Vector2? hook = null) => FromIntent(input.Applied, hook) with
			{
				Glide = p.controlUp && !p.controlJump && input.Applied.VerticalSize == Port.Magnitude.None
			};
			var result = _movement.Apply(p, ToIntent(action), execution, recoverAttachment, action.Glide);
			if (checkMove && result.Reason is "grapple target lost" or "grapple completed" or "grapple cooling down"
				or "vertical mount unavailable" or "vertical mount completed" or "jump unavailable in air" or "upper boundary")
			{
				if (Vec(action.Direction).Y < 0)
				{
					if (action == Action) state._expiredJumpSequence = _appliedSequence;
					state._recheckOnLanding = true;
				}
				var actual = FromIntent(result.Applied);
				var retry = ChooseDodge(p, actual, Port.DecisionFacts.DodgeForecastTicks, false);
				state._dodgeFallback = actual;
				state._nextDodgeCheck = Main.GameUpdateCount + 1;
				DiagLog.Write($"[dodge] execution recheck #{_appliedSequence} {ActionName(action)} -> {ActionName(actual)} retry={ActionName(retry ?? actual)} reason={result.Reason}");
				if (retry is { } move && move != action && move != actual)
				{
					result = _movement.Apply(p, ToIntent(move), execution, recoverAttachment, move.Glide);
					state._dodgeFallback = Applied(result, move.HookTarget) == (move with { Dash = false })
						? move : Applied(result);
				}
			}
			if (!RandomBrain && action.Direction != Dir.Stay && result.Applied.Direction == Port.DodgeDirection.Stay
				&& result.Reason is "left blocked" or "right blocked" or "upper boundary" or "lower boundary" or "agent spatial constraint"
				&& state._blockedDodgeSequence != _appliedSequence)
			{
				state._blockedDodgeSequence = _appliedSequence;
				_lastBlocked = $"{ActionName(action)} was stopped: {result.Reason}.";
				if (SaferDodgeUntilReply(p, DodgeAction.Idle, LatencyMs) is { } escape)
				{
					var applied = _movement.Apply(p, ToIntent(escape), execution, recoverAttachment, escape.Glide);
					if (applied.Applied.Direction != Port.DodgeDirection.Stay || escape.Glide && p.controlUp)
					{
						state._dodgeFallback = escape;
						DiagLog.Write($"[dodge] blocked recheck #{_appliedSequence} {ActionName(action)} -> {ActionName(escape)} reason={result.Reason}");
						result = applied;
					}
				}
			}
			result = state.Dash.Apply(p, result, execution.Sequence);
			_appliedAction = Applied(result);
			if (_movementReason != result.Reason || _lastApplied != ActionName(_appliedAction))
			{
				_movementReason = result.Reason;
				_lastApplied = ActionName(_appliedAction);
				DiagLog.Write($"[dodge] applied #{_appliedSequence} requested={ActionName(action)} applied={_lastApplied} reason={result.Reason} vx={p.velocity.X:0.0} vy={p.velocity.Y:0.0} mount={p.mount.Active}/{p.mount.Type}");
			}
			TrackDps();
			Hurt(p, boss, dist, _appliedAction.Direction, _appliedAction.Horizontal, _appliedAction.Vertical);
			Fly(p, _appliedAction.Direction);
			Last = $"{_lastApplied} boss {dist} tiles {result.Reason}";
		}

		static bool SelectWeapon(Player p)
		{
			if (FightCoordinator.HoldingFallProtection(p)) return false;
			if (BossTactics.PrepareAttack(p, BotState.ObservedBoss)) return true;
			if (CombatLoadout.PreferredType <= 0)
			{
				_attack.SelectFirstWeapon(p);
				if (CombatLoadout.CanUse(p, p.HeldItem)) return true;
			}
			int slot = CombatLoadout.ReadySlot(p, CombatLoadout.Select(p));
			if (slot < 0) return false;
			p.selectedItem = slot;
			return true;
		}

		internal static string AttackState { get => BotState.AttackState; private set => BotState.AttackState = value; }

		internal static bool WeaponPending => BotState.Skills.WeaponPending;

		static Port.CombatSnapshot FocusTarget(Player p, Port.CombatSnapshot live)
		{
			if (Main.npc[live.Boss.Id].CanBeChasedBy()) return live;
			var alternative = live.Bosses.Concat(live.Parts).Where(e => Main.npc[e.Id].CanBeChasedBy())
				.OrderByDescending(e => Collision.CanHitLine(p.Center, 1, 1, e.Center, 1, 1))
				.ThenByDescending(e => Main.npc[e.Id].lifeMax).FirstOrDefault();
			return alternative == default ? live : live with { Boss = alternative };
		}

		public static bool TryAttackBoss(Player p, out Vector2 target)
		{
			target = p.Center;
			AttackState = "attack paused";
			if (Main.gameMenu || Main.playerInventory && !NativeAgent.Processing) return false;
			if (!SelectWeapon(p)) { AttackState = "no usable boss weapon"; return false; }
			_sensor.Observe(p);
			var live = _sensor.Capture(p, (ulong)_appliedSequence, ToIntent(_appliedAction), 0);
			if (live == null) return false;
			live = FocusTarget(p, live);
			if (WeaponPending && BotState.Skills.Attack(p, live.Boss.Id, out target))
			{
				AttackState = "Decision · learned weapon input";
				return true;
			}
			bool attacking = _attack.TryAttack(p, live, out target);
			if (!attacking && _attack.Status == "no firing solution")
			{
				foreach (var other in live.Bosses.Concat(live.Parts))
				{
					if (other.Id == live.Boss.Id || !Main.npc[other.Id].CanBeChasedBy()) continue;
					attacking = _attack.TryAttack(p, live with { Boss = other }, out target);
					if (attacking || _attack.Status != "no firing solution") break;
				}
			}
			if (BossDebuff.Releasing(p)) p.controlUseItem = false;
			AttackState = _attack.Status;
			return attacking;
		}

		public static void EndBossAttack(Player p)
		{
			BossDebuff.End(p);
			_attack.RestoreWeapon(p);
		}

		// 最近 60 帧 boss 掉的血
		static ref int _bossPrevHp => ref BotState._bossPrevHp;
		static int[] _dpsRing => BotState._dpsRing;
		static ref int _dpsAt => ref BotState._dpsAt;
		// 最近 30 秒每秒的 dps,取中位当常驻
		static int[] _dpsHist => BotState._dpsHist;
		static ref int _histAt => ref BotState._histAt;
		static ref int _histCount => ref BotState._histCount;
		static ref int _secFrames => ref BotState._secFrames;
		public static ref int BossDps => ref BotState.BossDps;
		public static ref int DpsTypical => ref BotState.DpsTypical;
		public static ref int DpsPct => ref BotState.DpsPct;
		// 场上所有 boss 的血量和
		static int TotalBossHp()
		{
			int sum = 0;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly || !IsBossLike(n)) continue;
				// 蠕虫各节共用 realLife,只算一次
				if (n.realLife >= 0 && n.realLife != i) continue;
				sum += n.life;
			}
			return sum;
		}

		// 每秒记一行输出和高度,只进日志
		static void TrackDps()
		{
			int hp = TotalBossHp();
			int d = Math.Max(0, _bossPrevHp - hp);
			_bossPrevHp = hp;
			var children = BotState.ChildHealth;
			foreach (var npc in Main.ActiveNPCs)
			{
				if (npc.realLife >= 0 || IsBossLike(npc)) continue;
				int id = npc.whoAmI;
				if (!Port.GameSensor.ExposedChild(npc)) { children.Remove(id); continue; }
				if (children.TryGetValue(id, out var previous) && previous.Target == npc)
					d += Math.Max(0, previous.Life - npc.life);
				children[id] = (npc, npc.life);
			}
			// 回血或 boss 离场算出负数,当 0
			_dpsRing[_dpsAt] = d > 0 ? d : 0;
			if (d > 0) _fightBossDmg += d;
			_dpsAt = (_dpsAt + 1) % _dpsRing.Length;
			int sum = 0;
			foreach (int v in _dpsRing) sum += v;
			BossDps = sum;

			if (++_secFrames < 60) return;
			_secFrames = 0;
			_dpsHist[_histAt] = BossDps;
			_histAt = (_histAt + 1) % _dpsHist.Length;
			if (_histCount < _dpsHist.Length) _histCount++;
			var s = new int[_histCount];
			System.Array.Copy(_dpsHist, s, _histCount);
			System.Array.Sort(s);
			DpsTypical = s[_histCount / 2];
			DpsPct = DpsTypical > 0 ? BossDps * 100 / DpsTypical : 100;
			var me = Main.LocalPlayer;
			DiagLog.Write($"[dodge] dps {BossDps} 常驻{DpsTypical} {DpsPct}%"
				+ $" | 脚在第{(int)((me.position.Y + me.height) / 16f)}行 离地{CellsAboveGround(me)} 头顶{CeilingDistance(me)}");
		}

		// 一场 boss 战的累计,结束时记一行小结
		static ref bool _inFight => ref BotState._inFight;
		static ref ulong _fightStart => ref BotState._fightStart;
		static ref int _fightHits => ref BotState._fightHits;
		static ref int _fightHitHp => ref BotState._fightHitHp;
		static ref int _fightDotHp => ref BotState._fightDotHp;
		static ref int _fightBossDmg => ref BotState._fightBossDmg;
		static void FightStart()
		{
			_inFight = true;
			_bossPrevHp = -1;
			BotState.ChildHealth.Clear();
			BotState._bossContactInWindow = false;
			_fightStart = Main.GameUpdateCount;
			_fightHits = _fightHitHp = _fightDotHp = _fightBossDmg = 0;
			_prevHp = Main.LocalPlayer.statLife;
			BotState.PendingHitDamage = 0;
			DiagLog.Write("[dodge] 战斗开始");
		}
		static void FightEnd(string resultKey)
		{
			if (!_inFight) return;
			BattleJournal.End(Main.LocalPlayer, resultKey);
			_inFight = false;
			BotState.ObservedBoss = null;
			BotState.Orders = null;
			BotState.Featherfall = new();
			BotState.SafeZone = null;
			BotState.ChildHealth.Clear();
			float secs = (Main.GameUpdateCount - _fightStart) / 60f;
			const string key = "Mods.TerraBlind.BattleSummary.";
			string line = Language.GetTextValue(key + "Summary", Language.GetTextValue(key + resultKey),
				secs, _fightHits, _fightHitHp, _fightDotHp, _fightBossDmg, secs > 0 ? _fightBossDmg / secs : 0);
			DiagLog.Write("[dodge] " + line);
			Main.NewText("[TerraBlind] " + line, 255, 220, 120);
		}

		// 每次掉血记一行,带最近的 NPC 和弹幕
		static ref int _prevHp => ref BotState._prevHp;
		internal static void RecordHit(Player p, int damage)
		{
			bool hosted = HostedBot.IsHosted(p);
			if (damage <= 0 || !hosted && p != Main.LocalPlayer) return;
			var state = actorStates.For(hosted ? p : null);
			if (!state._inFight) return;
			state._fightHits++;
			state._fightHitHp += damage;
			state.PendingHitDamage += damage;
		}

		static void Hurt(Player p, NPC boss, int dist, Dir dir, Size hSize, Size vSize)
		{
			int direct = BotState.PendingHitDamage;
			BotState.PendingHitDamage = 0;
			bool hit = direct > 0;
			int lost = _prevHp - p.statLife;
			_prevHp = p.statLife;
			if (lost <= 0) return;
			_fightDotHp += Math.Max(0, lost - direct);
			int nd = 999, pd = 999;
			string nn = "无", pn = "无";
			foreach (var n in Main.npc)
			{
				if (n == null || !n.active || n.friendly || n.damage <= 0) continue;
				int d = (int)(Microsoft.Xna.Framework.Vector2.Distance(n.Center, p.Center) / 16f);
				if (d < nd) { nd = d; nn = $"{n.TypeName}(伤{n.damage})"; }
			}
			foreach (var pr in Main.projectile)
			{
				if (pr == null || !pr.active || !pr.hostile || pr.damage <= 0) continue;
				int d = (int)(Microsoft.Xna.Framework.Vector2.Distance(pr.Center, p.Center) / 16f);
				if (d < pd) { pd = d; pn = $"{pr.Name}(伤{pr.damage})"; }
			}
			DiagLog.Write($"[dodge] 掉血 {lost} {(hit ? "被打中" : "持续")} 无敌帧{p.immuneTime} 回血{p.lifeRegen} 剩{p.statLife}/{p.statLifeMax}"
				+ $" 离{boss.TypeName} {dist}格 意图{dir}/{hSize}/{vSize}"
				+ $" | 最近NPC {nn} {nd}格 | 最近弹幕 {pn} {pd}格 | debuff {Debuffs(p)}");
		}

		// 身上的 debuff 名字,没有就是"无"
		static string Debuffs(Player p)
		{
			var sb = new StringBuilder();
			for (int i = 0; i < Player.MaxBuffs; i++)
			{
				int t = p.buffType[i];
				if (t <= 0 || p.buffTime[i] <= 0 || !Main.debuff[t]) continue;
				if (sb.Length > 0) sb.Append(',');
				sb.Append(Terraria.Lang.GetBuffName(t));
			}
			return sb.Length > 0 ? sb.ToString() : "无";
		}

		static ref bool _flying => ref BotState._flying;
		static ref float _prevWing => ref BotState._prevWing;
		// 飞行开始和结束各记一行。wingTime 在掉而且在上升才算飞,缓降也烧 wingTime
		static void Fly(Player p, Dir dir)
		{
			bool now = p.wingTime < _prevWing - 0.01f && p.velocity.Y < -0.5f;
			_prevWing = p.wingTime;
			if (now == _flying) return;
			_flying = now;
			DiagLog.Write($"[dodge] 飞行{(now ? "开始" : "结束")} 方向={dir}"
				+ $" wingMax={p.wingTimeMax} wingTime={p.wingTime:0.0} vy={p.velocity.Y:0.0}");
		}

		static int CeilingDistance(Player p)
		{
			int left = p.Hitbox.Left / 16, right = (p.Hitbox.Right - 1) / 16;
			int top = p.Hitbox.Top / 16;
			for (int d = 1; d <= RoomScanCells; d++)
			{
				int y = top - d;
				if (y <= EdgeCells) return d - 1;
				for (int x = left; x <= right; x++)
					if (Predicates.IsWall(x, y)) return d - 1;
			}
			return RoomScanCells;
		}

		// 脚下到实心块几格,平台能穿所以不算,地图下边缘也算
		static int CellsAboveGround(Player p)
		{
			int cx = (int)(p.Center.X / 16f);
			int feet = (int)((p.position.Y + p.height) / 16f);
			for (int d = 0; d < 40; d++)
			{
				if (feet + d >= Main.maxTilesY - EdgeCells) return d;
				if (Predicates.IsSolid(cx, feet + d) || Predicates.IsPlatform(cx, feet + d)) return d;
			}
			return 40;
		}

		public static void Stop() { BotState.Orders = null; _pending = null; Release(); Last = "stopped"; }

		static void Release()
		{
			BotState.Skills.Reset();
			OwnsMovement = false;
			_releasedAtMs = _clock.ElapsedMilliseconds;
			_movement.Release(Main.LocalPlayer);
			_movementReason = "";
			_appliedAction = DodgeAction.Idle;
			_completedAction = DodgeAction.Idle;
			BotState._dodgeFallback = null;
			BotState._bossContactInWindow = false;
			_completedDurationMs = 0;
			_lastApplied = "";
			AxisLock.Release(Owner);
		}

		internal static Vector2 EstimatedCenter(NPC npc, int ticks) =>
			npc.boss && BotState.ObservedBoss == npc
				? BotState.Charges.Origin(npc.Center, npc.velocity, ticks)
				: npc.Center + npc.velocity * ticks;

		static int ChargeWindow(Player p)
		{
			var state = BotState;
			return state.ObservedBoss is { active: true } boss && boss.target == p.whoAmI &&
				(state.ExpectedAttack == null || state.ExpectedState == state.Charges.LaunchState) &&
				state.Charges.InTicks <= Port.DecisionFacts.DodgeForecastTicks / 2 ? state.Charges.InTicks : 0;
		}

		static string Facts(Player p, NPC boss, (Port.CombatEntity Entity, int Health)[] contactThreats, string movementOwner)
		{
			string notes = FieldBooks(boss);
			if (BotState.SafeZone is { } zone)
			{
				var offset = zone.Center - p.Center;
				notes += $"\nStay inside the safe circle. Center offset in tiles dx={offset.X / 16:F1}, dy={offset.Y / 16:F1} (positive y down), radius {zone.Radius / 16:F1}, margin {(zone.Radius - offset.Length()) / 16:F1}. Zero or negative margin is dangerous. Circle forecasts assume current motion and radius trend continue.";
			}
			var inward = Port.GameMovement.ArenaOffset(p, p.position) / 16f;
			if (inward != Vector2.Zero)
				notes += $"\nOutside arena. Keep fighting and dodging. Prefer moving back when safe (dx={inward.X:F1}, dy={inward.Y:F1} tiles, positive y down).";
			if (_snapshot.ShotSpeed > 0 && Port.ProjectileAim.CurrentFlight(p, _snapshot) is { Placed: true } flight)
			{
				string reach = float.IsFinite(flight.Reach) ? $"Observed placement limit {flight.Reach / 16:F1} tiles." : "Placement limit unknown.";
				notes += $"\nOrdinary attack appears at the aim point without travel. {reach} Close excess distance when safe, especially when the boss targets a teammate.";
			}
			if (boss.boss)
			{
				notes += BossEvents.For(boss).LiveCue(p) + BattleJournal.Guidance(p, boss);
				var state = BotState;
				if (state.ExpectedAttack != null && state.AttackEta <= Port.DecisionFacts.DodgeForecastTicks)
					notes += $"\nPossible attack state in {state.AttackEta} ticks ({state.AttackSupport} matching sequences). Previous effect: {state.ExpectedAttack}.";
			}
			if (ChargeWindow(p) is > 0 and var launch)
				notes += $"\nRepeated charge pattern observed. Possible launch in {launch} ticks toward your position at launch, speed {BotState.Charges.Speed:F1} px/tick. Build lateral speed now. Check where immunity ends.";
			if (_lastBlocked.Length > 0)
				notes += "\nLast rejected input: " + _lastBlocked + " Recheck the current options from the live position.";
			if (movementOwner != null)
				notes += $"\n{movementOwner} currently owns movement. Prepare a dodge for when movement control returns.";
			if (AgentTools.BossTactics is string tactics)
				notes += $"\nCurrent tactical guidance (world tile coordinates, y increases downward): {tactics}"
					+ $"\nCurrent feet (world tiles): x={p.Center.X / 16:0.0}, y={p.Bottom.Y / 16:0.0}.";
			var human = Teammate(p);
			if (human is {active: true, dead: false} && human != p)
			{
				notes += "\n" + TeamPosition(p, human, boss);
				if (BotState.Orders?.Guidance(p.Center / 16f, Main.GameUpdateCount) is string call)
				{
					notes += $"\nLive teammate positioning request: {call} Prioritize safe progress now using projected displacement. Keep attacking. Dodge imminent hits first, then resume. You cannot force aggro.";
					DiagLog.Write($"[battle_call] tick={Main.GameUpdateCount} bot={p.whoAmI} y={p.Center.Y/16:F1} target={boss.target}");
				}
			}
			float? waterBelow = Port.GameSensor.WaterBelow(p);
			bool submerged = p.wet && Collision.DrownCollision(p.position, p.width, p.height, p.gravDir);
			if (waterBelow.HasValue || submerged)
				notes += $"\nWater surface below feet (tiles): {(waterBelow / 16)?.ToString("0.0") ?? "none seen"}. "
					+ $"Head submerged: {submerged}; air: {p.breath}/{p.breathMax}; can breathe underwater: {p.gills || p.accMerman}. "
					+ "Account for the water when choosing a landing. If submerged and losing air, make progress toward air or solid dry footing while dodging.";
			if (_snapshot.HoneyWet || _snapshot.HoneyBelowPixels.HasValue || waterBelow.HasValue || submerged)
			{
				var left = Port.GameSensor.DryLandingOffset(p, -1);
				var right = Port.GameSensor.DryLandingOffset(p, 1);
				string Describe(Vector2? offset) => offset is Vector2 o ? $"dx={o.X:0}, dy={o.Y:0}" : "none seen";
				notes += $"\nNearby dry landings (tile offsets from feet, negative dy is up; reachability untested): "
					+ $"left {Describe(left)}; right {Describe(right)}. When escaping liquid, steer toward a usable dry landing.";
			}
			return Port.DecisionFacts.State(_snapshot, notes, AgentTools.Control.Snapshot(),
				Combat.Enabled && AgentPermissions.Attack ? AttackState : null,
				contactThreats);
		}

		static IEnumerable<(Port.DodgeOption Option, DodgeAction Action)> BossMoves(Player p, IReadOnlyList<Port.DodgeOption> options, bool canDash)
		{
			bool canGlide = Port.GameMovement.CanGlide(p);
			foreach (var option in options)
			{
				if (_movement.Diving && p.velocity.Y > -Port.GameMovement.MountEntrySpeed &&
					option.Intent.VerticalSize == Port.Magnitude.Large && Vec((Dir)option.Intent.Direction).Y < 0)
					continue;
				var action = FromIntent(option.Intent, option.HookTarget);
				yield return (option, action);
				if (canGlide && action.Vertical == Size.None && action.Horizontal is Size.None or Size.Small)
					yield return (option, action with { Glide = true });
				if (canDash && BossDash.Ready(p) && option.Intent.HorizontalSize == Port.Magnitude.Small
					&& option.Intent.VerticalSize is Port.Magnitude.None or Port.Magnitude.Small)
					yield return (option with { Intent = option.Intent with { Dash = true } }, action with { Dash = true });
			}
		}

		static string ActionCriteria(Player p, (Port.CombatEntity Entity, int Health)[] contactThreats = null)
		{
			if (_snapshot == null)
				_snapshot = _sensor.Capture(p, (ulong)_appliedSequence, ToIntent(_completedAction), _completedDurationMs);
			var options = new Dictionary<string, DodgeAction>();
			var sb = new StringBuilder();
			var trajectory = new Vector2[Port.DecisionFacts.DodgeForecastTicks];
			var safeZone = BotState.SafeZone;
			var weapon = p.HeldItem;
			var target = _snapshot == null ? null : Main.npc[_snapshot.Boss.Id];
			int hit = target == null || target.dontTakeDamage || weapon.damage <= 0 ? 0 :
				CombatLoadout.EstimateDamage(p, weapon, target).PerHit;
			if (_snapshot != null)
				foreach (var (option, action) in BossMoves(p, _snapshot.AvailableActions, _snapshot.CanDash))
				{
					string name = ActionName(action);
					var forecast = ForecastDodge(p, action, trajectory.Length, null, trajectory, followLanding: true);
					if (action.Dash && !forecast.Known) continue;
					options[name] = action;
					string description = Port.DecisionFacts.Describe(option, _snapshot, contactThreats,
						trajectory: forecast.Known ? trajectory : null, beams: Port.ProjectileMotion.Beams, glide: action.Glide);
					if (!action.Glide && action.Vertical == Size.None && action.Horizontal != Size.Medium && Port.GameMovement.CanGlide(p))
						description += " Release W and S for normal Featherfall drift.";
					if (forecast.Known && ChargeWindow(p) > 0)
						description += forecast.ContactTick is int hitAt
							? $" If it charges, contact in {hitAt} ticks." : " Clears the estimated charge path.";
					if (p.slowFall && Vec(action.Direction).Y > 0 && p.velocity.Y != 0 && action.Vertical == Size.Small)
						description += " Featherfall: hold Down to restore gravity, brake ascent or descend faster. Release before landing.";
					if (forecast.Known)
					{
						if (safeZone is { } zone)
						{
							var exposure = zone.Trace(trajectory);
							description += $" Circle margin min/end {exposure.Minimum / 16:F1}/{exposure.End / 16:F1} tiles.";
							if (exposure.Ticks > 0)
								description += $" Outside from tick {exposure.First} for {exposure.Ticks} ticks total.";
						}
						var end = p.Hitbox;
						if (hit > 0)
							description += FiringWindow(p, weapon, _snapshot, trajectory, hit);
						end.Location = (trajectory[^1] - p.Size * .5f).ToPoint();
						var room = Port.GameSensor.ScanSolids(end);
						description += $" At projected end, clear tiles left/right/above: {room.Left/16:0.#}/{room.Right/16:0.#}/{room.Up/16:0.#}.";
						int dx = Vec(action.Direction).X;
						if (dx != 0 && (dx < 0 ? room.Left : room.Right) < 1) description += " Ends against a wall.";
					}
					if (forecast.Known && Vec(action.Direction).Y < 0 && p.velocity.Y > 0f)
						description += trajectory.Any(point => point.Y < p.Center.Y)
							? " This input is projected to reverse the fall and regain altitude."
							: " No projected recovery above the current height within this interval.";
					if ((forecast.Known ? forecast.Entry : ForecastLiquidEntry(p, action)) is { } entry)
						description += action == DodgeAction.Idle
							? $" With no movement input, current momentum enters {entry.Liquid} after about {entry.Ticks} ticks."
							: $" Continuing this input enters {entry.Liquid} after about {entry.Ticks} ticks.";
					if (AttackState == "no firing solution" && action.Horizontal == Size.Small && action.Vertical == Size.None
						&& Port.GameSensor.DryFiringStep(p, _snapshot.Boss.Center, Vec(action.Direction).X) is int tiles)
						description += $" Dry continuous footing reaches a clear line to the boss's current position after {tiles} tiles.";
					if (sb.Length > 0) sb.Append(',');
					sb.Append(Quote(name)).Append(':').Append(Quote(description));
				}
			_availableActions = options;
			return sb.ToString();
		}

		static string FiringWindow(Player player, Item weapon, Port.CombatSnapshot snapshot, Vector2[] path, int hit)
		{
			var boss = snapshot.Boss;
			int opportunities = 0, samples = 0;
			float reach = snapshot.ShotSpeed > 0 ? Port.ProjectileAim.CurrentFlight(player, snapshot).Reach : float.PositiveInfinity;
			string range = "";
			for (int tick = path.Length / 3; tick <= path.Length; tick += path.Length / 3)
			{
				if (tick < player.itemTime) continue;
				samples++;
				Vector2 origin = path[tick - 1] + (player.MountedCenter - player.Center);
				Vector2 center = boss.Center + boss.Velocity * tick;
				Vector2 edge = Vector2.Clamp(origin, center - boss.Size * .5f, center + boss.Size * .5f);
				if (float.IsFinite(reach))
				{
					float beyond = Vector2.Distance(origin, edge) - reach;
					if (tick == path.Length && beyond > 0) range = $" Ends {beyond/16:F1} tiles beyond observed reach.";
				}
				Vector2 aim = edge;
				if (snapshot.ShotSpeed > 0 && !Port.ProjectileAim.Lead(player, snapshot, origin, center, out aim)
					&& !Port.ProjectileAim.Lead(player, snapshot, origin, edge, out aim)) continue;
				if (FightCoordinator.CanHitTargetFrom(player, weapon, origin, aim)) opportunities++;
			}
			return samples == 0 ? "" : $" Attack line at {opportunities}/{samples} sampled times (~{hit} per ordinary hit).{range}";
		}

		internal static (string Liquid, int Ticks)? ForecastLiquidEntry(Player player, DodgeAction action)
			=> ForecastDodge(player, action, (int)(IntentTtlMs * 60 / 1000), null).Entry;

		internal static DodgeAction? SaferDodgeUntilReply(Player player, DodgeAction action, int latencyMs)
			=> SelectDodgeUntilReply(player, action, latencyMs, waiting: false);

		static DodgeAction? SelectDodgeUntilReply(Player player, DodgeAction action, int latencyMs, bool waiting)
			=> ChooseDodge(player, action, DecisionTicks(latencyMs), waiting);

		static readonly bool AuditDodge = Environment.GetEnvironmentVariable("TB_DODGE_AUDIT") == "1";

		static List<Port.CombatEntity> ContactThreats(Player player, Port.CombatSnapshot snapshot, int horizon)
		{
			var threats = new List<Port.CombatEntity>(snapshot.Projectiles);
			if (!player.immune || player.immuneTime < horizon)
			{
				foreach (var boss in snapshot.Bosses) if (boss.Damage > 0) threats.Add(boss);
				foreach (var part in snapshot.Parts) if (part.Damage > 0) threats.Add(part);
				foreach (var npc in Main.ActiveNPCs)
				{
					if (npc.friendly || npc.damage <= 0 || npc.boss || snapshot.Parts.Any(part => part.Id == npc.whoAmI)) continue;
					var offset = npc.Center - player.Center;
					if (offset.LengthSquared() > 12 * 16 * 12 * 16 && Port.DecisionFacts.FramesUntilContact(
						offset, npc.velocity - player.velocity, (npc.Size + player.Size) * .5f, horizon) < 0) continue;
					threats.Add(new(npc.whoAmI, npc.FullName, npc.Center, npc.velocity, npc.Size, npc.damage));
				}
			}
			return threats;
		}

		static DodgeAction? ChooseDodge(Player player, DodgeAction action, int horizon, bool waiting)
		{
			var zone = BotState.SafeZone;
			var altitude = BotState.Orders?.Altitude(player.Center.Y / 16f, Main.GameUpdateCount) * 16f;
			Vector2? rally = BotState.Orders?.CloseIn(BotState.ObservedBoss?.target == player.whoAmI) == true &&
				Teammate(player) is { active: true, dead: false } human ? human.Center : null;
			bool adjusting = altitude.HasValue || rally.HasValue;
			if (zone.HasValue || adjusting || Port.ProjectileMotion.Beams.Count > 0) horizon = Math.Max(horizon, Port.DecisionFacts.DodgeForecastTicks);
			if (horizon == 0 || player.honeyWet) return null;
			var snapshot = _sensor.Capture(player, (ulong)_appliedSequence, ToIntent(action), 0);
			if (snapshot == null) return null;
			bool outside = Port.GameMovement.ArenaOffset(player, player.position) != Vector2.Zero;
			if (outside) horizon = Math.Max(horizon, Port.DecisionFacts.DodgeForecastTicks);
			var threats = ContactThreats(player, snapshot, horizon);
			var path = outside || zone.HasValue || adjusting ? new Vector2[horizon] : null;
			float PositionError() => altitude is float y ? Math.Abs(y - path[^1].Y) :
				rally is Vector2 point ? Math.Max(0, Vector2.Distance(path[^1], point) - 12 * 16) : 0;
			float ReturnDistance() => outside ? Port.GameMovement.ArenaOffset(player, path[^1] - player.Size * .5f).Length() : 0;
			var selected = SimulateDodge(player, action, horizon, threats, path, true, out float clearance);
			var exposure = selected.Known ? zone?.Trace(path) ?? default : default;
			if (AuditDodge && !player.immune && (selected.ContactTick.HasValue || !selected.Known))
			{
				var line = new StringBuilder($"[dodge_audit] pos={player.Center / 16} vel={player.velocity} release={player.releaseJump} jump={player.jump} current={ActionName(action)}");
				foreach (Dir dir in Enum.GetValues<Dir>())
				{
					var (dx, dy) = Vec(dir);
					var trial = new DodgeAction(dir, dx == 0 ? Size.None : Size.Small, dy == 0 ? Size.None : Size.Small);
					bool offered = snapshot.AvailableActions.Any(o => o.Intent == ToIntent(trial));
					var f = ForecastDodge(player, trial, horizon, threats, followLanding: true);
					line.Append($" {dir}{(offered ? "+" : "-")}{(!f.Known ? "?" : f.Entry?.Liquid ?? f.ContactTick?.ToString() ?? "clear")}");
				}
				DiagLog.Write(line.ToString());
			}
			if (waiting && !adjusting)
			{
				if (!outside && exposure.Ticks == 0 && (action.Glide || Vec(action.Direction).X != 0) && selected.Known && selected.Entry == null && !selected.ContactTick.HasValue
					&& BossMoves(player, snapshot.AvailableActions, snapshot.CanDash).Any(move => move.Action == action)) return action;
				if (action != DodgeAction.Idle)
				{
					action = DodgeAction.Idle;
					selected = SimulateDodge(player, action, horizon, threats, path, true, out clearance);
					exposure = selected.Known ? zone?.Trace(path) ?? default : default;
				}
			}
			if (!outside && !adjusting && exposure.Ticks == 0 && selected.Known && selected.Entry == null && !selected.ContactTick.HasValue)
				return waiting || zone.HasValue ? null : RecoverReach(player, snapshot, action, threats);
			if (selected.ContactTick.HasValue && horizon < Port.DecisionFacts.DodgeForecastTicks)
			{
				horizon = Port.DecisionFacts.DodgeForecastTicks;
				selected = SimulateDodge(player, action, horizon, threats, null, true, out clearance);
			}
			var (x, y) = Vec(action.Direction);
			int bestContactTick = selected.Known ? selected.ContactTick ?? horizon + 1 : 0;
			bool bestEntersLiquid = !selected.Known || selected.Entry != null;
			float bestDistance = ReturnDistance();
			float bestPositionError = PositionError();
			var bestExposure = exposure;
			int bestChange = 0;
			DodgeAction? fallback = null;
			foreach (var (_, alternative) in BossMoves(player, snapshot.AvailableActions, snapshot.CanDash))
			{
				var (ax, ay) = Vec(alternative.Direction);
				int change = Math.Abs(ax - x) + Math.Abs(ay - y);
				if (alternative == action) continue;
				if (selected.ContactTick > Port.DecisionFacts.DodgeForecastTicks &&
					(alternative.Dash || alternative.Vertical == Size.Large)) continue;
				var forecast = SimulateDodge(player, alternative, horizon, threats, path, true, out float gap);
				if (!forecast.Known || forecast.Entry != null) continue;
				int contactTick = forecast.ContactTick ?? horizon + 1;
				if (!selected.Known && contactTick <= horizon) continue;
				if (contactTick <= horizon && bestContactTick > horizon) continue;
				float distance = ReturnDistance();
				float positionError = PositionError();
				var candidate = zone?.Trace(path) ?? default;
				int risk = candidate.CompareRisk(bestExposure);
				if (risk != 0 && !bestEntersLiquid && contactTick > horizon && bestContactTick > horizon)
				{
					if (risk > 0) continue;
				}
				else if (outside && !bestEntersLiquid && contactTick > horizon && bestContactTick > horizon &&
					Math.Abs(distance - bestDistance) > 1f)
				{
					if (distance > bestDistance) continue;
				}
				else if (!outside && adjusting && !bestEntersLiquid && contactTick > horizon &&
					bestContactTick > horizon && candidate.Ticks == 0)
				{
					if (positionError >= bestPositionError - 1f) continue;
				}
				else if (!bestEntersLiquid && contactTick <= horizon && bestContactTick <= horizon &&
					Port.DecisionFacts.ContactBand(contactTick) != Port.DecisionFacts.ContactBand(bestContactTick))
				{
					if (contactTick < bestContactTick) continue;
				}
				else if (!bestEntersLiquid && Port.ProjectileMotion.Beams.Count > 0 &&
					contactTick <= horizon && bestContactTick <= horizon && contactTick != bestContactTick)
				{
					if (contactTick < bestContactTick) continue;
				}
				else if (!bestEntersLiquid && (contactTick > horizon) == (bestContactTick > horizon))
				{
					// Do not reverse just to postpone a deeper collision by a tick.
					if (gap < clearance - 2f || Math.Abs(gap - clearance) <= 2f &&
						(contactTick < bestContactTick || contactTick == bestContactTick && change >= bestChange)) continue;
				}
				fallback = alternative;
				bestPositionError = positionError;
				bestDistance = distance;
				bestExposure = candidate;
				clearance = gap;
				bestContactTick = contactTick;
				bestEntersLiquid = false;
				bestChange = change;
			}
			if (fallback is { } escape && selected.ContactTick is int previousContact && bestContactTick > previousContact && bestContactTick <= horizon)
				DiagLog.Write($"[dodge] bought time {ActionName(action)} -> {ActionName(escape)} contact={previousContact}->{bestContactTick} ticks");
			if (fallback is { } inward && bestExposure.CompareRisk(exposure) < 0)
				DiagLog.Write($"[dodge] safe circle {ActionName(action)} -> {ActionName(inward)} outside={exposure.Ticks}->{bestExposure.Ticks} margin={exposure.End:F0}->{bestExposure.End:F0}px");
			if (!outside && !selected.Known && !BotState._bossContactInWindow && action.HookTarget.HasValue
				&& snapshot.AvailableActions.Any(option => option.Intent == ToIntent(action) && option.HookTarget.HasValue))
				return null;
			return fallback;
		}

		static DodgeAction? RecoverReach(Player player, Port.CombatSnapshot snapshot, DodgeAction action, List<Port.CombatEntity> threats)
		{
			var boss = snapshot.Boss;
			var npc = Main.npc[boss.Id];
			if (!Combat.Enabled || !AgentPermissions.CanAttack(delegated: true) || !npc.CanBeChasedBy()
				|| npc.target == player.whoAmI || (uint)npc.target >= Main.maxPlayers || AgentTools.BossTactics != null
				|| BotState.Skills.Travel.Ticks > 0 || snapshot.ShotSpeed <= 0) return null;
			float reach = Port.ProjectileAim.CurrentFlight(player, snapshot).Reach;
			float gap = Vector2.Distance(player.Center, boss.Center) - boss.Size.Length() * .5f;
			if (gap <= reach) return null;

			var path = new Vector2[Port.DecisionFacts.DodgeForecastTicks];
			float DistanceAfter(DodgeAction move)
			{
				var projected = SimulateDodge(player, move, path.Length, threats, path, true, out _);
				if (!projected.Known || projected.Entry != null || projected.ContactTick.HasValue) return float.PositiveInfinity;
				return Vector2.Distance(path[^1], boss.Center) - boss.Size.Length() * .5f;
			}
			float current = DistanceAfter(action);
			if (!float.IsFinite(current) || current < gap) return null;
			DodgeAction? closer = null;
			float best = gap;
			foreach (var option in snapshot.AvailableActions)
			{
				var move = FromIntent(option.Intent, option.HookTarget);
				if (move == action || move.Dash) continue;
				float end = DistanceAfter(move);
				if (end >= best) continue;
				closer = move;
				best = end;
			}
			return closer;
		}

		static int DecisionTicks(int latencyMs) => Math.Clamp((int)Math.Ceiling(latencyMs * .06), 0, (int)(IntentTtlMs * 60 / 1000));

		[System.Runtime.CompilerServices.UnsafeAccessor(System.Runtime.CompilerServices.UnsafeAccessorKind.Method, Name = "MemberwiseClone")]
		static extern object CopyForFlight(object source);

		static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Player, FlightPreview> flightPreviews = new();

		sealed class FlightPreview
		{
			ulong frame;
			Player copy;

			public Player Reset(Player player)
			{
				if (copy == null || frame != Main.GameUpdateCount)
				{
					copy = (Player)CopyForFlight(player);
					frame = Main.GameUpdateCount;
				}
				copy.wingTime = player.wingTime;
				copy.controlJump = copy.controlUp = true;
				copy.controlDown = false;
				return copy;
			}
		}

		static int ExtraJumpHold(Player player)
		{
			if (player.blockExtraJumps) return 0;
			foreach (var jump in Terraria.ModLoader.ExtraJumpLoader.OrderedJumps)
			{
				if (!player.GetJumpState(jump).Available || !jump.CanStart(player)
					|| !Terraria.ModLoader.PlayerLoader.CanStartExtraJump(jump, player)) continue;
				float duration = jump.GetDurationMultiplier(player);
				Terraria.ModLoader.PlayerLoader.ModifyExtraJumpDurationMultiplier(jump, player, ref duration);
				return (int)(Player.jumpHeight * duration) + 1;
			}
			return 0;
		}

		internal static (string Report, bool Trapped) CheckExit(Player player, Vector2 landing,
			int arrival, int exposed, List<Port.ExitThreat> threats)
		{
			int horizon = Port.DecisionFacts.DodgeForecastTicks - arrival;
			if (horizon <= 0 || player.mount.Active || player.grapCount != 0 || BotState.Skills.Travel.Ticks > 0)
				return (" Exit movement unknown.", false);
			var preview = (Player)CopyForFlight(player);
			preview.Center = landing;
			preview.velocity = Vector2.Zero;
			preview.jump = preview.dashTime = 0;
			preview.releaseJump = Collision.SolidCollision(preview.position + Vector2.UnitY, preview.width, preview.height);
			var box = preview.Hitbox;
			var world = new Port.BoundaryDistances(box.Left, Main.maxTilesX * 16f - box.Right,
				box.Top, Main.maxTilesY * 16f - box.Bottom);
			var options = Port.GameMovement.AvailableActions(preview, Port.GameSensor.ScanSolids(box), world, false, false);
			var path = new Vector2[horizon];
			int latest = -1;
			foreach (var (_, move) in BossMoves(preview, options, BossDash.Ready(preview)))
			{
				var result = ForecastDodge(preview, move, horizon, null, path);
				if (!result.Known || result.Entry.HasValue) continue;
				int? hit = Port.DecisionFacts.ExitContact(landing, preview.Size, arrival, exposed,
					path, threats, Port.ProjectileMotion.Beams);
				if (hit == null) return ($" Exit route: {ActionName(move)} through +{arrival + horizon}t.", false);
				latest = Math.Max(latest, hit.Value);
			}
			if (latest < 0) return (" No verified exit movement.", false);
			return ($" All simulated exits hit by +{latest}t.", latest - exposed <= Port.DecisionFacts.ImmediateTicks);
		}

		static (bool Known, (string Liquid, int Ticks)? Entry, int? ContactTick) ForecastDodge(
			Player player, DodgeAction action, int horizon, List<Port.CombatEntity> threats, Vector2[] trajectory = null,
			bool followLanding = false)
			=> SimulateDodge(player, action, horizon, threats, trajectory, followLanding, out _);

		static void StepSlime(ref PhysicsSimulator.State state, Player player, int type, int height, int direction, int vertical)
		{
			var data = Mount.mounts[type];
			float target = direction * data.runSpeed;
			float accel = direction == 0 || direction * state.Vx > data.runSpeed ? player.runSlowdown * .5f : data.acceleration;
			state.Vx += Math.Clamp(target - state.Vx, -accel, accel);
			float gravity = Port.GameMovement.AirGravity(state.Py);
			if (vertical < 0 && state.JumpFramesLeft > 0)
			{
				state.Vy = -data.jumpSpeed;
				state.JumpFramesLeft--;
			}
			if (vertical < 0 && player.slowFall) gravity *= .1f;
			state.Vy = Math.Min(player.maxFallSpeed, state.Vy + gravity);
			var at = new Vector2(state.Px, state.Py);
			var v = Collision.TileCollision(at, new Vector2(state.Vx, state.Vy), player.width, height);
			at += v;
			// Slime mounts run the vertical collision pass twice, but only accelerate once.
			if (v.Y != 0)
			{
				v.Y = Collision.TileCollision(at, new Vector2(0, v.Y), player.width, height).Y;
				at.Y += v.Y;
			}
			state.Px = at.X;
			state.Py = at.Y;
			state.Vx = v.X;
			state.Vy = v.Y;
			state.Grounded = v.Y == 0;
		}

		static (bool Known, (string Liquid, int Ticks)? Entry, int? ContactTick) SimulateDodge(
			Player player, DodgeAction action, int horizon, List<Port.CombatEntity> threats, Vector2[] trajectory,
			bool followLanding, out float clearance)
		{
			clearance = float.MaxValue;
			var (direction, vertical) = Vec(action.Direction);
			int mount = Port.GameMovement.EquippedVerticalMount(player);
			bool wantsMount = action.Vertical == Size.Large && vertical != 0;
			bool ride = wantsMount && (vertical > 0 || player.mount.Active && !_movement.Diving);
			if (player.mount.Active && (mount == MountID.None || player.mount.Type != mount)) return default;
			if (wantsMount && (mount == MountID.None || player.wet || BotState.Skills.Travel.Ticks > 0
				|| vertical < 0 && action.HookTarget.HasValue && Port.GameMovement.NeedsRiseHook(player)
				|| vertical > 0 && (player.velocity.Y <= 0f || AgentTools.Control.HasSpatial(ControlBehavior.Dodge)
					&& !Port.GameMovement.CanMountDive(player)))) return default;
			int height = PhysicsSimulator.PlayerH + (ride ? Mount.GetHeightBoost(mount) : 0);
			var size = new Vector2(player.width, height);
			bool startJump = vertical < 0 && player.velocity.Y == 0f && player.releaseJump;
			bool continueJump = player.velocity.Y < 0f && player.jump > 0 && (vertical < 0 || !player.slowFall);
			if (action.Horizontal is not (Size.None or Size.Small) || action.Vertical == Size.Medium
				|| player.ignoreWater || player.gravDir != 1f
				|| player.grapCount != 0 || player.width != PhysicsSimulator.PlayerW
				|| player.height != PhysicsSimulator.PlayerH + (player.mount.Active ? Mount.GetHeightBoost(mount) : 0)) return default;
			if ((trajectory != null || threats != null) && (player.wet && (player.accFlipper || player.merman)
				|| player.honeyWet && vertical >= 0)) return default;
			bool up = Collision.up, down = Collision.down, stair = Collision.stair, stairFall = Collision.stairFall;
			bool honey = Collision.honey, shimmer = Collision.shimmer;
			try
			{
				bool initiallyWet = Collision.WetCollision(player.position, player.width, player.height);
				bool startsInHoney = initiallyWet && Collision.honey;
				if (initiallyWet && (startsInHoney && trajectory == null || Collision.shimmer
					|| Collision.LavaCollision(player.position, player.width, player.height)
					|| !startsInHoney && Collision.DrownCollision(player.position, player.width, player.height, player.gravDir))) return default;
				var physics = PhysicsSimulator.Params.FromPlayer(player);
				var state = new PhysicsSimulator.State
				{
					Px = player.position.X, Py = player.position.Y + player.height - height,
					Vx = player.velocity.X, Vy = player.velocity.Y,
					Grounded = player.velocity.Y == 0f, WasWet = initiallyWet
				};
				if (startJump) state.JumpFramesLeft = PhysicsSimulator.JumpHeightAt(state, physics);
				else if (continueJump)
				{
					state.JumpFramesLeft = player.jump;
					state.JumpHStart = PhysicsSimulator.JumpHeightAt(state, physics);
				}
				var input = new PhysicsSimulator.ControlInput { Left = direction < 0, Right = direction > 0, Jump = startJump || continueJump };
				int extraHold = !ride && vertical < 0 && player.velocity.Y != 0f ? ExtraJumpHold(player) : 0;
				int extraStart = extraHold > 0 ? (player.releaseJump ? 1 : 2) : 0;
				if (extraStart == 2) input.Jump = false;
				var wings = !ride && vertical < 0 && player.wingsLogic > 0 && player.wingTime > 0f
					? flightPreviews.GetOrCreateValue(player).Reset(player) : null;
				var policy = AgentTools.Control;
				bool confinedDrop = vertical > 0 && policy.HasSpatial(ControlBehavior.Dodge);
				bool inside = BossArena.Inside(player);
				bool feather = !ride && player.slowFall && !initiallyWet;
				var fallMotion = BotState.Featherfall;
				bool dropPlatform = confinedDrop && (!feather || state.Grounded);
				input.Down = vertical > 0;
				(string Liquid, int Ticks)? entry = null;
				int? contactTick = null;
				int launch = ChargeWindow(player);
				var boss = BotState.ObservedBoss;
				var from = launch > 0 ? BotState.Charges.Origin(boss.Center, boss.velocity, launch - 1) : Vector2.Zero;
				var chargeVelocity = Vector2.Zero;
				int immune = player.immune ? player.immuneTime : 0;
				var travel = BotState.Skills.Travel;
				int dashStart = action.Dash && travel.Ticks == 0 ? BotState.Dash.StartTick(player, direction) : 0;
				bool dashing = player.dashDelay < 0 && travel.Ticks == 0;
				int limit = followLanding ? Math.Max(horizon, DecisionTicks((int)IntentTtlMs)) : horizon;
				for (int tick = 1; tick <= limit; tick++)
				{
					if (tick > horizon && (initiallyWet || state.Grounded || state.Vy <= 0f)) break;
					if (wantsMount && !ride && state.Vy <= -Port.GameMovement.MountEntrySpeed
						&& !Port.GameMovement.ShouldBrakeRise(player, new Vector2(state.Px, state.Py), state.Vy))
					{
						var preview = flightPreviews.GetOrCreateValue(player).Reset(player);
						preview.position = new Vector2(state.Px, state.Py);
						preview.velocity = new Vector2(state.Vx, state.Vy);
						if (preview.mount.CanMount(mount, preview))
						{
							int boost = Mount.GetHeightBoost(mount);
							state.Py -= boost;
							size.Y = height += boost;
							ride = true;
							feather = false;
							wings = null;
							extraStart = dashStart = 0;
						}
						else wantsMount = false;
					}
					var previous = state;
					if (feather)
					{
						var at = new Vector2(state.Px, state.Py);
						bool brake = Port.GameMovement.ShouldBrakeRise(player, at, state.Vy, action.Glide);
						if (brake)
						{
							input.Jump = false;
							wings = null;
							extraStart = 0;
						}
						input.Down = brake || vertical > 0 && (!confinedDrop || dropPlatform ||
							Port.GameMovement.CanDive(player, at, new Vector2(state.Vx, state.Vy)));
						bool holdUp = !brake && (vertical < 0 || action.Glide && !state.Grounded);
						physics.TrackLiquid = false;
						(physics.Gravity, physics.MaxFall) = fallMotion.Step(
							Port.GameMovement.AirGravity(state.Py), player.maxFallSpeed, state.Vy, holdUp, input.Down);
					}
					if (tick == extraStart && !state.Grounded)
					{
						input.Jump = true;
						state.JumpFramesLeft = state.JumpHStart = extraHold;
					}
					var stepPhysics = physics;
					if (tick > travel.Ticks && wings != null && wings.wingTime > 0f && state.JumpFramesLeft == 0 && state.Vy != 0f && tick >= extraStart)
					{
						wings.position = new Vector2(state.Px, state.Py);
						wings.velocity = new Vector2(state.Vx, state.Vy);
						wings.controlLeft = input.Left;
						wings.controlRight = input.Right;
						wings.jump = 0;
						wings.WingMovement();
						state.Vy = wings.velocity.Y;
						if (!state.WasWet)
						{
							stepPhysics.TrackLiquid = false;
							stepPhysics.Gravity = 0f;
							stepPhysics.MaxFall = player.maxFallSpeed;
						}
					}
					if (tick <= travel.Ticks)
					{
						state.Vx = travel.Velocity.X;
						state.Vy = travel.Velocity.Y;
						state.JumpFramesLeft = 0;
						stepPhysics.TrackLiquid = false;
						stepPhysics.Gravity = stepPhysics.RunSlowdown = stepPhysics.AccRun = 0;
						stepPhysics.MaxFall = float.MaxValue;
					}
					else if (tick == dashStart)
					{
						dashing = true;
						state.Vx = direction * BotState.Dash.Speed(player);
						stepPhysics.RunSlowdown = stepPhysics.AccRun = 0;
					}
					else if (dashing)
					{
						float cruise = Math.Max(physics.MaxRun, physics.AccRunSpeed);
						float speed = Math.Abs(state.Vx);
						if (speed > cruise) state.Vx *= speed > 12f ? .992f : .96f;
						else dashing = false;
					}
					if (tick <= dashStart)
					{
						bool press = tick == dashStart || tick == dashStart - 2;
						input.Left = press && direction < 0;
						input.Right = press && direction > 0;
					}
					// StepUp reads tiles ahead of the body before the game clamps world-edge movement.
					if (!WorldGen.InWorld((int)((state.Px + state.Vx) / 16f), (int)((state.Py + state.Vy) / 16f), EdgeCells))
						return default;
					if (ride)
					{
						if (state.Vy > 0 && Port.GameMovement.SlimeBounce(player, new Vector2(state.Px, state.Py), height, tick - 1))
							state.Vy = -10f;
						StepSlime(ref state, player, mount, height, direction, vertical);
					}
					else state = PhysicsSimulator.Step(state, input, stepPhysics);
					if (tick == travel.Ticks) state.Vx = state.Vy = 0;
					var position = new Vector2(state.Px, state.Py);
					if (action.Dash || ride || confinedDrop)
					{
						bool allowed = policy.BoundsAllowed(ControlBehavior.Dodge, position.X / 16f, position.Y / 16f,
							player.width / 16f, height / 16f);
						if (inside && !allowed) return default;
						inside |= allowed;
					}
					if (confinedDrop)
					{
						dropPlatform &= !Port.GameMovement.ArenaDropCleared(player.position.Y, position.Y);
						input.Down &= dropPlatform;
					}
					var center = position + size * .5f;
					if (trajectory != null && tick <= horizon) trajectory[tick - 1] = center;
					if (launch > 0 && tick >= launch && tick <= horizon)
					{
						if (tick == launch)
							chargeVelocity = BotState.Charges.VelocityAtLock(from, center);
						var gap = from + chargeVelocity * (tick - launch + 1) - center;
						var extent = (boss.Size + size) * .5f;
						if (tick >= immune)
							clearance = Math.Min(clearance, Math.Max(Math.Abs(gap.X) - extent.X, Math.Abs(gap.Y) - extent.Y));
						if (clearance < 0f) contactTick ??= tick;
					}
					if (threats != null && tick >= immune && tick <= horizon)
					{
						foreach (var beam in Port.ProjectileMotion.Beams)
							clearance = Math.Min(clearance, beam.Gap(center, size, tick));
						foreach (var threat in threats)
						{
							if (launch > 0 && tick >= launch && threat.Id == boss.whoAmI && threat.Center == boss.Center) continue;
							var delta = threat.Center + threat.Velocity * tick - center;
							var extent = (threat.Size + size) * .5f;
							clearance = Math.Min(clearance, Math.Max(Math.Abs(delta.X) - extent.X, Math.Abs(delta.Y) - extent.Y));
						}
						if (clearance < 0f) contactTick ??= tick;
					}
					else if (threats == null && trajectory == null && state.Grounded && state.Vx == 0f && state.JumpFramesLeft == 0
						&& position == new Vector2(previous.Px, previous.Py)) break;
					if (entry != null) continue;
					if (Collision.LavaCollision(position, player.width, height)) entry = ("lava", tick);
					else if (Collision.WetCollision(position, player.width, height))
					{
						if (Collision.honey) { if (!startsInHoney) entry = ("honey", tick); }
						else if (Collision.shimmer) entry = ("shimmer", tick);
						else if (Collision.DrownCollision(position, player.width, height, player.gravDir))
							entry = ("water deep enough to submerge your head", tick);
					}
					if (entry != null && trajectory == null) break;
				}
				return (true, entry, contactTick);
			}
			finally
			{
				Collision.up = up; Collision.down = down; Collision.stair = stair; Collision.stairFall = stairFall;
				Collision.honey = honey; Collision.shimmer = shimmer;
			}
		}

		static string Body(string state, string actions, JsonObject skill)
			=> "{\"model\":\"" + Model + "\",\"state\":" + Quote(state) + ",\"questions\":{"
			 + "\"action\":{\"type\":\"choice\",\"instructions\":"
			 + "\"Terraria boss fight. Choose the action that deals the most useful damage while surviving the next reaction interval. "
			 + "Ordinary movement continues attacking. Attack-and-reposition options use the weapon instead of a separate movement input. "
			 + "Compare vulnerable enemies crossed, delayed damage, ordinary hits forgone, landing and cooldown. Take a profitable opening when ready. "
			 + "Check nearby contact enemies along with boss parts and shots. Avoid moving into a cluster of contact enemies, even when the boss is far away. "
			 + "Frames until contact assumes our current velocities stay constant; use enemy health to identify its phase. "
			 + "The projected contact assumes the move starts immediately and threats keep their current velocities. Compare the simulated displacement, including platform changes, before a sideways rush cuts off the escape. "
			 + "Keep an escape route: do not run into a wall, floor or ceiling, or toward another threat. "
			 + "Compare predicted liquid entry with alternatives on dry footing and the urgency of enemy contact. "
			 + "Prefer the described fighting area and its verified routes when they remain usable. Leave it if needed to avoid an immediate threat, then return when safe. "
			 + "When safe choices are similar, favor a usable firing distance or angle for the current weapon, using the last attack state as feedback. "
			 + "If the weapon has no firing solution and a move has dry footing to an open firing angle, take it when the movement avoids imminent attacks. "
			 + "Follow the boss notes. Each axis has its own magnitude. Small is ordinary movement, "
			 + "horizontal or upward Medium uses a grapple, and vertical Large uses a mount. "
			 + "Dash spends an accessory cooldown. Compare projected exits and avoid getting trapped against walls or ceilings. "
			 + "Actions continue until the next answer.\",\"criteria\":{"
			 + actions + "}"
			 + "}" + (skill == null ? "" : ",\"technique\":" + skill.ToJsonString()) + "}}";

		static void Fire(DecisionBackend backend, string body, RequestContext request)
		{
			if (backend.UsesOpenAi && request.Actions.Count == 1 && request.Skills.Count == 0)
			{
				foreach (string move in request.Actions.Keys)
					_pending = new Reply { Request = request, Packed = "0\u001f" + new JsonObject
					{ ["answers"] = new JsonObject { ["action"] = new JsonObject { ["choice"] = move, ["confidence"] = 1 } } }.ToJsonString() };
				return;
			}
			_busy = true;
			var sw = System.Diagnostics.Stopwatch.StartNew();
			System.Threading.Tasks.Task.Run(async () =>
			{
				try
				{
					using var req = backend.Request(body);
					using var res = await backend.SendAsync(_http, req);
					string txt = await res.Content.ReadAsStringAsync();
					if (res.IsSuccessStatusCode) _pending = new Reply { Request = request, Packed = sw.ElapsedMilliseconds + "\u001f" + backend.NormalizeResponse(txt, optionalQuestion: "technique") };
					else
					{
						if (res.StatusCode == System.Net.HttpStatusCode.PaymentRequired)
							System.Threading.Interlocked.Exchange(ref _billingRetryAt, _clock.ElapsedMilliseconds + 60_000);
						DiagLog.Write($"[dodge] {backend.Provider} HTTP #{request.Sequence} {(int)res.StatusCode}");
					}
				}
				catch (System.Exception e) { DiagLog.Write($"[dodge] 请求 #{request.Sequence} 炸了 {e.GetType().Name} {e.Message}"); }
				finally { _busy = false; }
			});
		}

		// 对照组:按 JevPrior 里这个 boss 的选择比例抽,没记录就均匀抽。间隔取 Jev 实测延迟中位
		const int RandomEveryMs = 300;
		static ref bool _priorSaid => ref BotState._priorSaid;
		static void RandomPick(int bossType)
		{
			long now = _clock.ElapsedMilliseconds;
			if (now - _actAt < RandomEveryMs) return;
			int samples = JevPrior.Samples(bossType);
			Dir dir = (Dir)JevPrior.Sample(bossType, "direction", 9);
			var (x, y) = Vec(dir);
			Size hSize = x == 0 ? Size.None : (Size)JevPrior.Sample(bossType, "horizontal_size", 2);
			Size vSize = y == 0 ? Size.None : y < 0
				? (Size)JevPrior.Sample(bossType, "up_size", 3)
				: JevPrior.Sample(bossType, "down_size", 2) == 0 ? Size.Small : Size.Large;
			ActionCriteria(Main.LocalPlayer);
			var sampled = new DodgeAction(dir, hSize, vSize);
			bool found = _availableActions.TryGetValue(ActionName(sampled), out var available);
			if (!found) found = _availableActions.TryGetValue(ActionName(new DodgeAction(dir,
					x == 0 ? Size.None : Size.Small, y == 0 ? Size.None : Size.Small)), out available);
			Action = found ? available : DodgeAction.Idle;
			bool fromJev = samples > 0;
			if (!_priorSaid || !fromJev)
			{
				_priorSaid = fromJev;
				Gate(fromJev ? $"随机组按 Jev 对这个 boss 的 {samples} 次选择抽" : "随机组:这个 boss 没有 Jev 记录,均匀抽");
			}
			Confidence = 0f;
			LatencyMs = 0;
			_actAt = now;
			_answer++;
			_appliedSequence = ++_requestSequence;
			DiagLog.Write($"[dodge] random -> {ActionName(Action)}");
		}

		static void Parse(Reply reply)
		{
			RequestContext request = reply.Request;
			if (request.Sequence <= _appliedSequence || request.SentAtMs <= _releasedAtMs ||
				_clock.ElapsedMilliseconds - request.SentAtMs > IntentTtlMs)
			{
				DiagLog.Write($"[dodge] 丢弃过期回答 #{request.Sequence}");
				return;
			}
			string packed = reply.Packed;
			int cut = packed.IndexOf('\u001f');
			int ms = 0;
			string txt = packed;
			if (cut > 0) { int.TryParse(packed.Substring(0, cut), out ms); txt = packed.Substring(cut + 1); }

			string aq = Seg(txt, "action");
			string choice = Field(aq, "choice");
			if (choice == null)
			{
				DiagLog.Write($"[dodge] 读不出 choice: {txt.Substring(0, System.Math.Min(160, txt.Length))}");
				return;
			}
			if (!request.Actions.TryGetValue(choice, out var action))
			{
				DiagLog.Write($"[dodge] 未知动作 {choice}");
				return;
			}
			_completedAction = _appliedAction;
			_completedDurationMs = _actAt < 0 ? 0 : System.Math.Max(0, _clock.ElapsedMilliseconds - _actAt);
			Action = action;
			if (request.Skills.Count > 0)
			{
				var selected = request.Skills.ContainsKey(choice) ? choice : Field(Seg(txt, "technique"), "choice") ?? "unanswered";
				DiagLog.Write($"[boss_skill] #{request.Sequence} selected={selected}");
				if (request.Skills.TryGetValue(selected, out var skill))
					BotState.Skills.Select(skill, DecisionTicks((int)(IntentTtlMs - (_clock.ElapsedMilliseconds - request.SentAtMs))));
			}
			_appliedSequence = request.Sequence;
			DiagLog.Write($"[dodge] jev #{request.Sequence} {ms}ms -> {choice} 选择{Rank(Seg(aq, "probabilities"))}"
				+ (request.Blocked.Length > 0 ? $" 挡住的方向 {request.Blocked}" : ""));
			LatencyMs = ms;
			Confidence = Num(aq, "confidence", 0f);
			_actAt = _clock.ElapsedMilliseconds;
			_answer++;

			Probs = Seg(aq, "probabilities") ?? "";
			TopTwo = Rank(Probs);
			var (x, y) = Vec(Action.Direction);
			var picks = new List<(string Q, int Pick, int Options)> { ("direction", (int)Action.Direction, 9) };
			if (x != 0) picks.Add(("horizontal_size", (int)Action.Horizontal, 2));
			if (y < 0) picks.Add(("up_size", (int)Action.Vertical, 3));
			if (y > 0) picks.Add(("down_size", Action.Vertical == Size.Large ? 1 : 0, 2));
			JevPrior.Record(request.BossType, picks.ToArray());

			JevLog.Add(new JevLog.Entry
			{
				Ms = _clock.ElapsedMilliseconds,
				Site = "dodge",
				State = request.Facts,
				Pick = $"#{request.Sequence} {choice}  →  " + Last,
				Confidence = Confidence,
				Probs = Probs,
				Why = "jev",
				LatencyMs = ms,
			});
		}

		// 按问题名取出响应里那一段 {...}
		static string Seg(string s, string question)
		{
			if (s == null) return null;
			int i = s.IndexOf("\"" + question + "\"", System.StringComparison.Ordinal);
			if (i < 0) return null;
			int a = s.IndexOf('{', i);
			if (a < 0) return null;
			int depth = 0;
			for (int j = a; j < s.Length; j++)
			{
				if (s[j] == '{') depth++;
				else if (s[j] == '}' && --depth == 0) return s.Substring(a, j - a + 1);
			}
			return null;
		}

		static string Field(string s, string name)
		{
			if (s == null) return null;
			int i = s.IndexOf("\"" + name + "\"", System.StringComparison.Ordinal);
			if (i < 0) return null;
			i = s.IndexOf(':', i);
			if (i < 0) return null;
			i++;
			while (i < s.Length && (s[i] == ' ' || s[i] == '"')) i++;
			int j = i;
			while (j < s.Length && s[j] != '"' && s[j] != ',' && s[j] != '}') j++;
			return s.Substring(i, j - i).Trim();
		}

		static float Num(string seg, string name, float dflt)
			=> seg != null && float.TryParse(Field(seg, name), out float v) ? v : dflt;

		// 从 probabilities 里挑最高的两个,如 "Away:0.61 Hold:0.30"
		static string Rank(string probs)
		{
			if (string.IsNullOrEmpty(probs)) return "";
			string ka = "", kb = "";
			float va = -1f, vb = -1f;
			foreach (string part in probs.Split(','))
			{
				int c = part.LastIndexOf(':');
				if (c < 0) continue;
				string k = part.Substring(0, c).Replace("\"", "").Replace("{", "").Trim();
				if (!float.TryParse(part.Substring(c + 1).Replace("}", "").Trim(), out float v)) continue;
				if (v > va) { kb = ka; vb = va; ka = k; va = v; }
				else if (v > vb) { kb = k; vb = v; }
			}
			if (va < 0f) return "";
			return vb < 0f ? $"{ka}:{va:0.00}" : $"{ka}:{va:0.00} {kb}:{vb:0.00}";
		}

		static string JsonStr(string s) => s == null ? "" : s.Replace("\\", "").Replace("\"", "");

		static string FieldBooks(NPC locked)
		{
			var sb = new StringBuilder("{");
			foreach (var (name, text) in BossBook.OnField(locked.type))
			{
				if (sb.Length > 1) sb.Append(',');
				sb.Append('"').Append(JsonStr(name)).Append("\":\"").Append(JsonStr(text)).Append('"');
			}
			return sb.Append('}').ToString();
		}

		static string Quote(string s)
		{
			var sb = new StringBuilder("\"");
			foreach (char c in s)
			{
				if (c == '"' || c == '\\') sb.Append('\\').Append(c);
				else if (c == '\n' || c == '\r') sb.Append(' ');
				else sb.Append(c);
			}
			return sb.Append('"').ToString();
		}
	}
}
