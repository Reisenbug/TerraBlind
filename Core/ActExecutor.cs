using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind
{
	// /act, the COMPLETE action primitive. One call submits a list of steps: steps run SERIALLY, everything inside
	// one step runs in PARALLEL (hold these keys + aim the cursor here + swing, all at once, until a condition).
	// This is the surface the LLM writes against directly, so it must be complete (every meaningful vanilla control)
	// and it must EXPLAIN ITSELF when a step stops making progress, the LLM diagnoses from the report, not from a
	// bare error code. Termination is three-way, same shape as ItemUseCoordinator: done / no_progress / timeout,
	// plus invariant_broken for a declared invariant that snapped.
	public class ActStep
	{
		public bool Left, Right, Up, Down, Jump, UseItem, UseTile, Throw, Hook, Mount, AutoSelect;
		public int Slot = -1;                 // 0-57; backpack slots get swapped into the hotbar
		public bool HasCursor;
		public int CurDx, CurDy;              // cursor offset in tiles from the ORIGIN CELL
		public bool CursorFrozen;             // "at": resolve the origin once at step start. else "rel": follow the player
		public string UntilKind = "";         // frames | times | consumed | moved | tile | placed
		public int UntilN;                    // frames / times / stack-to-consume
		public int UntilDx, UntilDy;          // moved: target delta; tile: relative cell
		public int UntilItemType = -1;        // consumed: which item
		public bool UntilTileHas;             // tile: wait for present(true)/absent(false)
		public string InvKind = "";           // on_rope | cursor_in_reach | on_ground   ("" = none)
		public bool InvWant;
		internal InputFrameCondition When, UntilState;
	}

	public class ActExecutor : ModSystem
	{
		// a step that stops changing its progress number for this long is stuck. 90 frames = 1.5s, far longer than any
		// place/mine useTime, so a working action never trips it.
		private const int StallFrames = 90;
		private const int DefaultTimeout = 1800;

		sealed class ActorState
		{
		    public List<ActStep> _steps;
		    public int _i;
		    public int _stepFrames;
		    public int _totalFrames;
		    public int _timeout;
		    public int _lastProgress;
		    public int _stallFor;
		    public ItemUseCoordinator.MiningProgress Mining;
		    public bool _stepStarted;
		    public string _waitingCondition;
		    public ulong? _conditionTick;
		    public int _times;
		    public int _startStack;
		    public int _startCx;
		    public int _startCy;
		    public int _frozenCx;
		    public int _frozenCy;
		    public int _curWx = -1;
		    public int _curWy = -1;
		    public bool _hasRepeat;
		    public string _repUntilKind = "";
		    public int _repUntilN;
		    public int _repUntilItemType = -1;
		    public int _repUntilDx;
		    public int _repUntilDy;
		    public int _repMax;
		    public int _laps;
		    public int _repStartStack;
		    public int _repStartCx;
		    public int _repStartCy;
		    public string Outcome = "idle";
		    public readonly List<string> _why = new();
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		private static ref List<ActStep> _steps => ref BotState._steps;
		private static ref int _i => ref BotState._i;
		private static ref int _stepFrames => ref BotState._stepFrames;
		private static ref int _totalFrames => ref BotState._totalFrames;
		private static ref int _timeout => ref BotState._timeout;
		private static ref int _lastProgress => ref BotState._lastProgress;
		private static ref int _stallFor => ref BotState._stallFor;
		private static ref bool _stepStarted => ref BotState._stepStarted;
		private static ref string _waitingCondition => ref BotState._waitingCondition;
		private static ref ulong? _conditionTick => ref BotState._conditionTick;
		private static ref int _times => ref BotState._times;                       // swings issued this step
		private static ref int _startStack => ref BotState._startStack;                  // consumed: stack at step start
		private static ref int _startCx => ref BotState._startCx;
		private static ref int _startCy => ref BotState._startCy;           // moved: origin cell at step start
		private static ref int _frozenCx => ref BotState._frozenCx;
		private static ref int _frozenCy => ref BotState._frozenCy;         // "at" cursor: origin frozen at step start
		private static ref int _curWx => ref BotState._curWx;
		private static ref int _curWy => ref BotState._curWy;     // last resolved cursor world cell (for the report)

		// REPEAT, the step list is a LOOP BODY, re-run until its own condition holds. Without this the caller has to
		// unroll by hand (20 ropes = 20 near-identical steps), which is where "the player will have climbed by then"
		// silently breaks: an unrolled chain freezes the geometry it was written against. One loop body re-reads the
		// world every pass instead. `Max` is mandatory in spirit, a loop that cannot be bounded can hang, so the
		// parser supplies a default, which is what makes non-termination structurally impossible here.
		private static ref bool _hasRepeat => ref BotState._hasRepeat;
		private static ref string _repUntilKind => ref BotState._repUntilKind;
		private static ref int _repUntilN => ref BotState._repUntilN;
		private static ref int _repUntilItemType => ref BotState._repUntilItemType;
		private static ref int _repUntilDx => ref BotState._repUntilDx;
		private static ref int _repUntilDy => ref BotState._repUntilDy;
		private static ref int _repMax => ref BotState._repMax;
		private static ref int _laps => ref BotState._laps;
		private static ref int _repStartStack => ref BotState._repStartStack;
		private static ref int _repStartCx => ref BotState._repStartCx;
		private static ref int _repStartCy => ref BotState._repStartCy;   // baselines for the loop-level condition

		public static ref string Outcome => ref BotState.Outcome;           // idle running done no_progress timeout invariant_broken bad_request
		public static bool IsActive => _steps != null;
		internal static bool AllowsBossDodge(Player player)
		{
			if (_steps == null) return false;
			var step = _steps[_i];
			return step.UseItem && step.UntilKind == "frames" && (step.When == null || _stepStarted) && !step.UseTile && !step.Throw
				&& !step.Hook && !step.Mount && !step.AutoSelect && step.InvKind.Length == 0
				&& CombatLoadout.Usable(player.HeldItem);
		}
		private static List<string> _why => BotState._why;

		public static void Start(List<ActStep> steps, int timeoutFrames)
		{
			_hasRepeat = false; _repUntilKind = ""; _laps = 0;
			StartInternal(steps, timeoutFrames);
			DiagLog.Write($"[act] start steps={steps.Count} timeout={_timeout}");
		}

		// same chain, but the step list is a loop body run until `untilKind` holds (or `max` laps elapse).
		public static void StartRepeat(List<ActStep> steps, int timeoutFrames,
			string untilKind, int untilN, int untilItemType, int untilDx, int untilDy, int max)
		{
			_hasRepeat = true;
			_repUntilKind = untilKind; _repUntilN = untilN; _repUntilItemType = untilItemType;
			_repUntilDx = untilDx; _repUntilDy = untilDy;
			_repMax = max > 0 ? max : 100;
			_laps = 0;
			StartInternal(steps, timeoutFrames);
			var p0 = Main.LocalPlayer;
			_repStartStack = (p0 != null && untilKind == "consumed") ? StackOf(p0, untilItemType) : 0;
			_repStartCx = p0 != null ? OriginCx(p0) : 0;
			_repStartCy = p0 != null ? OriginCy(p0) : 0;
			DiagLog.Write($"[act] start REPEAT body={steps.Count} until={untilKind}:{untilN} max={_repMax} timeout={_timeout}");
		}

		private static void StartInternal(List<ActStep> steps, int timeoutFrames)
		{
			_steps = steps; _i = 0;
			_timeout = timeoutFrames > 0 ? timeoutFrames : DefaultTimeout;
			_totalFrames = 0;
			_conditionTick = null;
			Outcome = "running";
			_why.Clear();
			BeginStep();
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			_steps = null;
		}

		private static void BeginStep()
		{
			_stepFrames = 0; _stallFor = 0; _times = 0; _lastProgress = int.MinValue;
			BotState.Mining = default;
			_stepStarted = false;
			_waitingCondition = null;
			var p = Main.LocalPlayer;
			if (p == null) return;
			_startCx = OriginCx(p); _startCy = OriginCy(p);
			_frozenCx = _startCx; _frozenCy = _startCy;
			var s = _steps[_i];
			_startStack = s.UntilKind == "consumed" ? StackOf(p, s.UntilItemType) : 0;
		}

		// ORIGIN CELL, the anchor for every relative coordinate. Column: of the 2-3 columns the 20px-wide body spans,
		// the one covering the most pixels; an exact 10/10 split takes the LEFT (strict > keeps the earlier column).
		// Row: the feet row, lifted 2px so standing on ground gives the cell the player OCCUPIES, not the floor below
		// so [0,0] is the player's own cell and [0,1] is the tile being stood on.
		public static int OriginCx(Player p)
		{
			int c0 = (int)(p.position.X / 16f);
			int c1 = (int)((p.position.X + p.width - 1) / 16f);
			int best = c0; float bestCov = -1f;
			for (int c = c0; c <= c1; c++)
			{
				float cov = System.MathF.Min(p.position.X + p.width, (c + 1) * 16f)
						  - System.MathF.Max(p.position.X, c * 16f);
				if (cov > bestCov) { bestCov = cov; best = c; }
			}
			return best;
		}
		public static int OriginCy(Player p) => (int)((p.position.Y + p.height - 2f) / 16f);

		public static void ApplyControls()
		{
			if (_steps == null) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { _steps = null; return; }
			var s = _steps[_i];
			var channels = ControlChannels.None;
			if (s.Left || s.Right || s.Up || s.Down || s.Jump || s.Mount || s.Hook) channels |= ControlChannels.Movement;
			if (s.UseItem || s.UseTile || s.Throw || s.Hook || s.HasCursor || s.Slot >= 0) channels |= ControlChannels.ItemUse;
			if (!AgentTools.ControlAllows(ControlBehavior.Direct, channels, delegated: true))
			{ _why.Add("agent_control_forbidden"); Finish("control_forbidden"); return; }

			_totalFrames++;
			if (_totalFrames > _timeout)
			{
				if (_waitingCondition != null) _why.Add("unmet_condition:" + _waitingCondition);
				Finish("timeout");
				return;
			}
			if (s.HasCursor)
			{
				long x = (long)(s.CursorFrozen ? _frozenCx : OriginCx(p)) + s.CurDx;
				long y = (long)(s.CursorFrozen ? _frozenCy : OriginCy(p)) + s.CurDy;
				if (x < 0 || x >= Main.maxTilesX || y < 0 || y >= Main.maxTilesY)
				{
					_why.Add($"cursor_out_of_world: ({x},{y}); at and rel are tile offsets from the player's origin");
					Finish("no_progress");
					return;
				}
				_curWx = (int)x; _curWy = (int)y;
			}
			int cursorX = s.HasCursor ? _curWx : -1;
			int cursorY = s.HasCursor ? _curWy : -1;
			if (!_stepStarted)
			{
				_waitingCondition = s.When?.FirstUnmet(p, cursorX, cursorY);
				if (_waitingCondition != null) return;
				if (s.When != null) _conditionTick = Main.GameUpdateCount;
				_stepStarted = true;
			}
			if (s.InvKind.Length > 0 && CheckInv(p, s) != s.InvWant)
			{
				_why.Add("invariant_" + s.InvKind);
				Finish("invariant_broken");
				return;
			}
			if (s.UntilState is { } untilState)
			{
				_waitingCondition = untilState.FirstUnmet(p, cursorX, cursorY);
				if (_waitingCondition == null)
				{
					_conditionTick = Main.GameUpdateCount;
					Advance();
					return;
				}
			}
			if (s.UntilKind == "tile" && !s.UntilTileHas && !HasTileAt(s))
			{
				Advance();
				return;
			}
			_stepFrames++;

			// SLOT, selectedItem only holds 0-9, so a backpack slot must be swapped into the hotbar first (same trick
			// as ItemUseCoordinator: prefer an empty hotbar slot, else displace slot 0).
			int slot = s.Slot;
			if (slot >= 10 && slot < p.inventory.Length)
			{
				int hb = -1;
				for (int i = 0; i < 10; i++)
					if (p.inventory[i] == null || p.inventory[i].IsAir) { hb = i; break; }
				if (hb < 0) hb = 0;
				var tmp = p.inventory[hb];
				p.inventory[hb] = p.inventory[slot];
				p.inventory[slot] = tmp;
				slot = hb;
				s.Slot = hb;
			}
			if (slot >= 0 && slot <= 9) p.selectedItem = slot;

			// CURSOR, resolve the target cell and point the mouse at its centre. "rel" recomputes the origin every
			// frame (the aim follows the player, e.g. always 4 above the feet while climbing); "at" uses the origin
			// frozen at step start (the aim stays on one world cell while the player moves).
			bool mining = s.HasCursor && s.UseItem && ItemUseCoordinator.IsCollectTool(p.HeldItem);
			if (mining)
			{
				if (Reach.CanMine(p, _curWx, _curWy, p.HeldItem))
					ItemUseCoordinator.HoldTool(p, p.selectedItem, _curWx, _curWy);
				else
				{
					p.controlUseItem = false;
					if (p.velocity == Microsoft.Xna.Framework.Vector2.Zero && (channels & ControlChannels.Movement) == 0)
					{
						_why.Add("cursor_out_of_reach");
						Finish("no_progress");
						return;
					}
				}
			}
			else if (s.HasCursor) Cursor.AimTile(_curWx, _curWy);

			// KEYS, written raw into the vanilla control fields. controlDown here is the real platform fall-through
			// (Player.cs `bool fallThrough = controlDown`), instant, no hold timer involved.
			if (s.Left) p.controlLeft = true;
			if (s.Right) p.controlRight = true;
			if (s.Up) p.controlUp = true;
			if (s.Down) p.controlDown = true;
			if (s.Jump) p.controlJump = true;
			if (s.UseTile) p.controlUseTile = true;
			if (s.Throw) p.controlThrow = true;
			if (s.Hook) p.controlHook = true;
			if (s.Mount) p.controlMount = true;
			if (s.AutoSelect) p.controlTorch = true;

			if (s.UseItem && !mining && (p.itemAnimation == 0 || p.HeldItem.channel)) p.controlUseItem = true;
			if (s.UseItem && p.controlUseItem && p.itemAnimation == 0) _times++;
			ActionObservation.RecordInput(p);

			int prog = Progress(p, s);
			if (Satisfied(p, s, prog)) { Advance(); return; }

			// NO-PROGRESS, the progress number for this until-kind hasn't moved for StallFrames. Every kind exposes a
			// monotone counter (consumed / moved / times / frames) precisely so stalling is measurable rather than
			// guessed at. frames-based steps can't stall by definition and are skipped.
			if (s.UntilKind == "frames" || s.UntilState != null) return;
			if (mining && s.UntilKind == "tile" && !s.UntilTileHas
				&& BotState.Mining.Update(p, OriginCx(p) + s.UntilDx, OriginCy(p) + s.UntilDy))
				_stallFor = 0;
			if (prog == _lastProgress) { if (++_stallFor >= StallFrames) { Diagnose(p, s); Finish("no_progress"); } }
			else { _lastProgress = prog; _stallFor = 0; }
		}

		private static void Advance()
		{
			_i++;
			if (_i < _steps.Count) { BeginStep(); return; }

			// end of the step list. A plain chain is done; a loop body checks its own condition and goes round again.
			if (!_hasRepeat) { Finish("done"); return; }
			_laps++;
			if (RepeatSatisfied()) { Finish("done"); return; }
			if (_laps >= _repMax) { _why.Add("repeat_max_laps"); Finish("no_progress"); return; }
			_i = 0;
			BeginStep();
		}

		// the loop-level condition, measured against the baseline captured when the LOOP started (not the step).
		private static bool RepeatSatisfied()
		{
			var p = Main.LocalPlayer;
			if (p == null) return true;
			switch (_repUntilKind)
			{
				case "consumed": return _repStartStack - StackOf(p, _repUntilItemType) >= _repUntilN;
				case "moved":
					return (_repUntilDx == 0 || System.Math.Abs(OriginCx(p) - _repStartCx) >= System.Math.Abs(_repUntilDx))
						&& (_repUntilDy == 0 || System.Math.Abs(OriginCy(p) - _repStartCy) >= System.Math.Abs(_repUntilDy));
				case "times": return _laps >= _repUntilN;
				default: return false;   // no/unknown condition → only _repMax stops it
			}
		}

		private static void Finish(string outcome)
		{
			Outcome = outcome;
			DiagLog.Write($"[act] {outcome} step={_i}/{(_steps != null ? _steps.Count : 0)} frames={_totalFrames} why=[{string.Join(",", _why)}]");
			_steps = null;
		}

		private static int Progress(Player p, ActStep s)
		{
			switch (s.UntilKind)
			{
				case "consumed": return _startStack - StackOf(p, s.UntilItemType);
				case "moved": return System.Math.Abs(OriginCx(p) - _startCx) + System.Math.Abs(OriginCy(p) - _startCy);
				case "times": return _times;
				case "tile": return HasTileAt(s) ? 1 : 0;
				case "placed": return CursorCellFilled() ? 1 : 0;
				default: return _stepFrames;
			}
		}

		// "placed", the natural terminator for a placement: the cell the cursor is aiming at now holds a tile. Without
		// it a caller has to spell the same cell out twice (once as the cursor, once as a tile condition) or fall back
		// to a frame count, and a frame count is how 19 of 20 ropes got skipped while the chain still reported done.
		private static bool CursorCellFilled()
		{
			if (_curWx < 0 || !InBounds(_curWx, _curWy)) return false;
			return Main.tile[_curWx, _curWy].HasTile;
		}

		private static bool Satisfied(Player p, ActStep s, int prog)
		{
			switch (s.UntilKind)
			{
				case "frames": return _stepFrames >= s.UntilN;
				case "times": return _times >= s.UntilN;
				case "consumed": return prog >= s.UntilN;
				case "moved":
					return (s.UntilDx == 0 || System.Math.Abs(OriginCx(p) - _startCx) >= System.Math.Abs(s.UntilDx))
						&& (s.UntilDy == 0 || System.Math.Abs(OriginCy(p) - _startCy) >= System.Math.Abs(s.UntilDy));
				case "tile": return HasTileAt(s) == s.UntilTileHas;
				case "placed": return CursorCellFilled();
				default: return false;
			}
		}

		private static bool HasTileAt(ActStep s)
		{
			var p = Main.LocalPlayer;
			int x = OriginCx(p) + s.UntilDx, y = OriginCy(p) + s.UntilDy;
			if (!InBounds(x, y)) return false;
			return Main.tile[x, y].HasTile;
		}

		private static bool CheckInv(Player p, ActStep step)
		{
			switch (step.InvKind)
			{
				case "on_rope": return OnRope(p);
				case "on_ground": return p.velocity.Y == 0f;
				case "cursor_in_reach":
					var tool = step.Slot >= 0 && step.Slot < p.inventory.Length ? p.inventory[step.Slot] : p.HeldItem;
					return step.HasCursor && Reach.CanUse(p, _curWx, _curWy, tool);
				default: return true;
			}
		}

		private static bool OnRope(Player p) => p.pulley;

		// WHY, the executor's mechanical self-check when a step stalls. Every entry is a directly testable world fact,
		// never a guess. The LLM reads these plus the raw scene below and works out the fix itself; that's the whole
		// point of reporting the scene instead of an error code.
		private static void Diagnose(Player p, ActStep s)
		{
			_why.Clear();
			var held = p.inventory[p.selectedItem];

			if (s.HasCursor && _curWx >= 0)
			{
				if (!Reach.CanUse(p, _curWx, _curWy))
					_why.Add("cursor_out_of_reach");
				if (ItemUseCoordinator.IsCollectTool(held))
				{
					_why.Add("no_mining_progress");
					return;
				}
				if (InBounds(_curWx, _curWy) && Main.tile[_curWx, _curWy].HasTile)
					_why.Add("target_occupied");
				// a placed tile needs something to attach to: any solid/rope/platform neighbour. Rope in particular
				// only extends from an existing rope or a ceiling, so a mid-air target silently does nothing.
				if (!ItemUseCoordinator.HasAnchor(_curWx, _curWy)) _why.Add("no_anchor");
			}
			if (held == null || held.IsAir) _why.Add("empty_hand");
			else
			{
				if (s.UseItem && held.createTile < 0 && held.createWall < 0 && held.pick == 0 && held.axe == 0 && held.hammer == 0)
					_why.Add("wrong_item");
				if (held.stack <= 0) _why.Add("out_of_stock");
			}
			if (s.UntilKind == "consumed" && StackOf(p, s.UntilItemType) <= 0) _why.Add("out_of_stock");
			if (s.Slot >= 0 && s.UntilItemType >= 0 && (held == null || held.type != s.UntilItemType)) _why.Add("slot_lost");
			if (s.UntilKind == "moved" && p.velocity.X == 0f && p.velocity.Y == 0f) _why.Add("player_not_moving");
			if (s.Up && Blocked(p, 0, -1)) _why.Add("blocked_above");
			if ((s.Left || s.Right) && Blocked(p, s.Left ? -1 : 1, 0)) _why.Add("blocked_sideways");
		}

		private static bool Blocked(Player p, int dx, int dy)
		{
			int x = OriginCx(p) + dx, y = OriginCy(p) + dy;
			if (!InBounds(x, y)) return true;
			var t = Main.tile[x, y];
			return Predicates.IsWall(x, y);
		}

		private static int StackOf(Player p, int type)
		{
			if (type < 0) return 0;
			int n = 0;
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.type == type) n += it.stack;
			}
			return n;
		}

		private static bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;

		// THE SCENE, everything the executor could see when it stopped, dumped raw. Not a verdict: the numbers the
		// LLM needs to reach its own verdict (where the cursor actually was, whether it was in reach, what sat in the
		// target cell, what was in hand, whether the player was on a rope).
		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"active\":").Append(IsActive ? "true" : "false")
			  .Append(",\"step\":").Append(_i)
			  .Append(",\"steps\":").Append(_steps != null ? _steps.Count : 0)
			  .Append(",\"frames\":").Append(_totalFrames);
			if (_hasRepeat) sb.Append(",\"laps\":").Append(_laps).Append(",\"max_laps\":").Append(_repMax);
			if (_conditionTick is ulong matched) sb.Append(",\"condition_tick\":").Append(matched);
			if (_waitingCondition != null) sb.Append(",\"unmet_condition\":\"").Append(_waitingCondition).Append('"');

			sb.Append(",\"why\":[");
			for (int i = 0; i < _why.Count; i++) { if (i > 0) sb.Append(','); sb.Append('"').Append(_why[i]).Append('"'); }
			sb.Append(']');

			var s = (_steps != null && _i < _steps.Count) ? _steps[_i] : null;
			if (s != null && p != null)
				sb.Append(",\"progress\":{\"now\":").Append(Progress(p, s)).Append(",\"want\":").Append(s.UntilN)
				  .Append(",\"kind\":\"").Append(s.UntilKind).Append("\"},\"stall\":").Append(_stallFor);

			if (p != null && p.active)
			{
				bool reach = _curWx >= 0 && Reach.CanUse(p, _curWx, _curWy);
				sb.Append(",\"cursor\":{\"world\":[").Append(_curWx).Append(',').Append(_curWy)
				  .Append("],\"in_reach\":").Append(reach ? "true" : "false").Append('}');

				if (InBounds(_curWx, _curWy))
				{
					var t = Main.tile[_curWx, _curWy];
					sb.Append(",\"target_tile\":{\"has_tile\":").Append(t.HasTile ? "true" : "false")
					  .Append(",\"type\":").Append(t.HasTile ? t.TileType : -1)
					  .Append(",\"damage\":").Append(t.HasTile ? ItemUseCoordinator.TileMineDamage(p, _curWx, _curWy) : 0)
					  .Append(",\"anchored\":").Append(ItemUseCoordinator.HasAnchor(_curWx, _curWy) ? "true" : "false").Append('}');
				}

				sb.Append(",\"player\":{\"origin_cell\":[").Append(OriginCx(p)).Append(',').Append(OriginCy(p))
				  .Append("],\"pos\":[").Append(p.position.X.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
				  .Append(',').Append(p.position.Y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
				  .Append("],\"vel\":[").Append(p.velocity.X.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
				  .Append(',').Append(p.velocity.Y.ToString("0.##", System.Globalization.CultureInfo.InvariantCulture))
				  .Append("],\"on_ground\":").Append(p.velocity.Y == 0f ? "true" : "false")
				  .Append(",\"on_rope\":").Append(OnRope(p) ? "true" : "false")
				  .Append(",\"wet\":").Append(p.wet ? "true" : "false").Append('}');

				var held = p.inventory[p.selectedItem];
				sb.Append(",\"held\":{\"slot\":").Append(p.selectedItem)
				  .Append(",\"name\":\"").Append(held != null && !held.IsAir ? JsonEsc(held.Name) : "")
				  .Append("\",\"type\":").Append(held != null && !held.IsAir ? held.type : -1)
				  .Append(",\"stack\":").Append(held != null && !held.IsAir ? held.stack : 0)
				  .Append(",\"item_animation\":").Append(p.itemAnimation)
				  .Append(",\"can_place\":").Append(held != null && !held.IsAir && held.createTile >= 0 ? "true" : "false").Append('}');
			}
			sb.Append('}');
			return sb.ToString();
		}

		private static string JsonEsc(string s) =>
			string.IsNullOrEmpty(s) ? "" : s.Replace("\\", "\\\\").Replace("\"", "\\\"");
	}
}
