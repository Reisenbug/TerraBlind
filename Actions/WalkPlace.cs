using System.Collections.Generic;
using System.Text;
using Terraria;
using Terraria.ModLoader;

namespace TerraBlind
{
	// WALK-PLACE, walk in one direction to a target column, and along the way, whenever a placement target comes
	// within reach, place its item there. Does not stop at each target, reaches, places, keeps walking. Used to
	// drop furniture at specific columns while crossing a floor.
	//
	// Each target is an absolute cell + an item name (resolved to a slot). A target is placed once; placement is
	// judged by the MAP (the cell now holds that item's tile). Walking ends at the destination column.
	public static class WalkPlace
	{
		public struct Target { public int Wx, Wy, Slot, TileType, ItemType; public bool Done; }

		sealed class ActorState
		{
		    public bool _running;
		    public int _destCx;
		    public int _dir;
		    public readonly List<Target> _targets = new();
		    public readonly List<(int wx, int wy, string item)> _pending = new();
		    public bool _resolved;
		    public int _frames;
		    public int _pendingFrames;
		    public int PlacedCount;
		    public bool _armed;
		    public string Outcome = "idle";
		    public string Reason = "";
		    public readonly List<int> Protected = new();
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		private static ref bool _running => ref BotState._running;
		private static ref int _destCx => ref BotState._destCx;
		private static ref int _dir => ref BotState._dir;
		private static List<Target> _targets => BotState._targets;
		private static List<(int wx, int wy, string item)> _pending => BotState._pending;
		private static ref bool _resolved => ref BotState._resolved;
		private static ref int _frames => ref BotState._frames;
		private static ref int _pendingFrames => ref BotState._pendingFrames;
		private static ref bool _armed => ref BotState._armed;

		private const int MaxFrames = 1200;
		private const int PendingLimit = 90;   // 等手够久了还没放上,就是放不上,别死等

		public static bool IsRunning => _running;
		public static ref string Outcome => ref BotState.Outcome;   // idle running done timeout no_item
		public static ref string Reason => ref BotState.Reason;
		public static int PlacedCount { get => BotState.PlacedCount; private set => BotState.PlacedCount = value; }

		// targets: list of (wx, wy, itemName). destCx: the column to stop at. dir is inferred from start vs dest.
		public static bool Start(int destCx, List<(int wx, int wy, string item)> targets, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null) { why = "no_player"; return false; }

			// 【手没收干净之前不碰背包】。ResolveSlot 会 StashMouseItem(动背包),而这里常常
			// 紧接着上一个动作(合成/放置)的同一帧。原版在冷却归零那帧会拿手上那格补一次消耗,
			// 于是物品扣了却没落地。桌子丢一张、椅子丢一把,都是这个窗口。
			// 只记名字,真正解析推迟到 Tick 里手空闲之后。
			_pending.Clear();
			foreach (var (wx, wy, item) in targets) _pending.Add((wx, wy, item));
			_targets.Clear();
			_armed = false; _resolved = false;
			_destCx = destCx;
			_dir = destCx >= ActExecutor.OriginCx(p) ? 1 : -1;
			_frames = 0; PlacedCount = 0; _pendingFrames = 0;
			_running = true;
			Outcome = "running"; Reason = "";
			var tl = new StringBuilder();
			foreach (var t in _pending) tl.Append($"({t.wx},{t.wy}) ");
			DiagLog.Write($"[walkplace] start dest={destCx} dir={_dir} 人在={ActExecutor.OriginCx(p)} 目标={tl.ToString().Trim()}");
			return true;
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			_running = false;
		}

		// 桌子 3 格宽 2 格高,锚点那格空不代表放得下。连脚下支撑一起看
		static string Foot(int wx, int wy)
		{
			var sb = new StringBuilder();
			for (int y = wy - 1; y <= wy + 1; y++)
			{
				for (int x = wx - 1; x <= wx + 1; x++)
					sb.Append(!InBounds(x, y) ? '?' : (Main.tile[x, y].HasTile ? '#' : '.'));
				sb.Append('/');
			}
			return sb.ToString();
		}

		static void Dump(string tag)
		{
			var p = Main.LocalPlayer;
			var miss = new StringBuilder();
			foreach (var t in _targets)
			{
				if (t.Done) continue;
				bool reach = p != null && Reach.CanPlace(p, t.Wx, t.Wy);
				string occ = "oob";
				if (InBounds(t.Wx, t.Wy))
				{
					var tile = Main.tile[t.Wx, t.Wy];
					occ = tile.HasTile ? "占用t" + tile.TileType : "空";
				}
				miss.Append($"({t.Wx},{t.Wy})slot{t.Slot} 够得着={reach} 那格={occ} 占地={Foot(t.Wx, t.Wy)} ");
			}
			DiagLog.Write($"[walkplace] {tag} placed={PlacedCount}/{_targets.Count} 没放上={miss.ToString().Trim()} 人在={(p != null ? ActExecutor.OriginCx(p) : -1)} 手上={(p != null ? p.selectedItem : -1)} 帧={_frames}");
		}

		// 别动这些:盖房后面几步还要用。只看本轮 _targets 是不够的。摆桌子那轮把热键0
		// 的椅子换到槽48,换出来就少了一把(日志:arm 物品32 槽48→热键0 换出=34x3,原本4把)
		public static List<int> Protected => BotState.Protected;

		// 挤掉哪个热键位:本轮用不到、后面也不用的优先。挤掉正在用的会让它的 t.Slot 失效。
		static int FreeHome(Player p, Dictionary<int, int> homeOf)
		{
			int spare = -1;
			for (int i = 0; i < 10; i++)
			{
				bool claimed = false;
				foreach (var v in homeOf.Values) if (v == i) { claimed = true; break; }
				if (claimed) continue;
				var it = p.inventory[i];
				if (it == null || it.IsAir) return i;   // 空位最好,谁都不动
				bool needed = false;
				foreach (var t in _targets) if (!t.Done && t.ItemType == it.type) { needed = true; break; }
				if (needed) continue;
				if (Protected.Contains(it.type)) { if (spare < 0) spare = i; continue; }
				return i;
			}
			// 实在只剩受保护的,才动它。总比 home=0 硬挤强
			return spare >= 0 ? spare : 0;
		}

		// 每种物品占一个固定热键位:以前每次放置临时换槽,几个目标抢同一个槽会互相踢掉。
		// 只在手空闲时调用。冷却里换槽会被原版补一次消耗。
		static void Arm(Player p)
		{
			var homeOf = new Dictionary<int, int>();
			int nextHb = 0;
			for (int i = 0; i < _targets.Count; i++)
			{
				var t = _targets[i];
				if (!homeOf.TryGetValue(t.ItemType, out int home))
				{
					int slot = t.Slot;
					if (slot <= 9) home = slot;
					else
					{
						home = -1;
						for (; nextHb < 10; nextHb++)
						{
							bool claimed = false;
							foreach (var v in homeOf.Values) if (v == nextHb) { claimed = true; break; }
							if (claimed) continue;
							var hbItem = p.inventory[nextHb];
							if (hbItem == null || hbItem.IsAir) { home = nextHb; break; }
						}
						// 热键位全满时旧代码 home=0 硬挤:把 0 号原来的东西换到 slot 去。
						// 换出去的要是【本轮还要用的另一种料】,它的 t.Slot 就指向了别人的格子。
						if (home < 0) home = FreeHome(p, homeOf);
						var tmp = p.inventory[home]; p.inventory[home] = p.inventory[slot]; p.inventory[slot] = tmp;
						DiagLog.Write($"[walkplace] arm 物品{t.ItemType} 槽{slot}→热键{home} 换出={(tmp == null || tmp.IsAir ? "空" : tmp.type + "x" + tmp.stack)}");
					}
					homeOf[t.ItemType] = home;
				}
				t.Slot = home; _targets[i] = t;
			}
		}

		// 这个目标为什么没放上。占位/支撑/锚点全问 PlaceSpot(它问的是 vanilla 自己的表),
		// 不在这儿硬编"桌子 3x2"
		static Blocker Diagnose(Player p, Target t)
		{
			if (Predicates.Have(t.ItemType) < 1)
				return Blocker.Item(t.ItemType, 1, "要放但背包没有");
			// 人压着目标格要先让开,不然清占位会把自己算进去
			var (bl, br) = Predicates.BodyCols(p);
			int fy = ActExecutor.OriginCy(p);
			var (tw, th) = PlaceSpot.Size(t.ItemType);
			if (t.Wx + tw > bl && t.Wx <= br && t.Wy >= fy - 2 && t.Wy - th < fy)
				return new Blocker(BlockKind.SelfInWay, t.Wx, t.Wy, "人压着占位");
			if (!Reach.CanPlace(p, t.Wx, t.Wy))
				return new Blocker(BlockKind.OutOfReach, t.Wx, t.Wy, "够不着");
			// 房子里补支撑用方块
			if (!PlaceSpot.Check(t.ItemType, t.Wx, t.Wy, PlaceSpot.Fill.Block, out var why)) return why;
			return new Blocker(BlockKind.OutOfReach, t.Wx, t.Wy, "都满足却没放上");
		}

		private static bool Filled(Target t)
		{
			if (!InBounds(t.Wx, t.Wy)) return false;
			var tile = Main.tile[t.Wx, t.Wy];
			return tile.HasTile && tile.TileType == t.TileType;
		}

		static bool Occupied(Item item, int wx, int wy, int direction)
		{
			if (!InBounds(wx, wy) || item.createTile < 0) return true;
			var data = Terraria.ObjectData.TileObjectData.GetTileData(item.createTile, item.placeStyle);
			if (data == null || data.Width == 1 && data.Height == 1)
				return ItemUseCoordinator.PlatformPlacementBlocker(item, wx, wy) is "occupied" or "no_anchor" or "out_of_bounds";
			for (int dx = 0; dx < data.Width; dx++)
				for (int dy = 0; dy < data.Height; dy++)
					if (PlaceSpot.Blocks(wx - data.Origin.X + dx, wy - data.Origin.Y + dy))
						return !TileObject.CanPlace(wx, wy, item.createTile, item.placeStyle, direction, out _, onlyCheck: true);
			return false;
		}

		public static void Tick()
		{
			if (!_running) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { Reason = "no_player"; Outcome = "timeout"; _running = false; return; }

			_frames++;
			if (_frames > MaxFrames) { Outcome = "timeout"; _running = false; Dump("timeout"); return; }

			// 上一个动作的手还没收:这时候换槽,冷却归零那一帧原版会拿刚换进来的东西补一次
			// 消耗,物品扣了却没落地(桌子每次蒸发一张就是这个)。等手真空了再开工。
			if (!_armed)
			{
				if (p.itemTime > 0 || p.itemAnimation > 0) return;
				// 手空了才解析槽位。Start 那会儿动背包会把物品吃掉
				if (!_resolved)
				{
					foreach (var (wx, wy, item) in _pending)
					{
						int slot = PlaceAction.ResolveSlot(item);
						if (slot < 0)
						{
							Outcome = "no_item"; Reason = item; _running = false;
							DiagLog.Write($"[walkplace] 解析不到 {item},背包里没有");
							return;
						}
						var it0 = p.inventory[slot];
						_targets.Add(new Target { Wx = wx, Wy = wy, Slot = slot, TileType = it0.createTile, ItemType = it0.type, Done = false });
					}
					_resolved = true;
					var sd = new StringBuilder();
					foreach (var t0 in _targets) sd.Append($"({t0.Wx},{t0.Wy})槽{t0.Slot} ");
					DiagLog.Write($"[walkplace] 手空了才解析:{sd.ToString().Trim()}");
					return;   // 解析这一帧不动手,让背包稳一帧
				}
				Arm(p);
				_armed = true;
			}

			// 放成没放成看地图说了算,不看挥舞结果
			bool swungThisFrame = false;
			bool pending = false;   // 够得着但还没放上的目标
			for (int i = 0; i < _targets.Count; i++)
			{
				var t = _targets[i];
				if (t.Done) continue;
				if (Filled(t)) { t.Done = true; _targets[i] = t; PlacedCount++; _pendingFrames = 0; continue; }
				var held = p.inventory[t.Slot];
				int re = held == null || held.IsAir || held.type != t.ItemType ? PlaceAction.FindSlotById(t.ItemType) : t.Slot;
				if (re < 0 || !Reach.CanPlace(p, t.Wx, t.Wy, p.inventory[re]) || Occupied(p.inventory[re], t.Wx, t.Wy, p.direction)) continue;
				pending = true;

				if (!swungThisFrame && p.itemTime == 0)
				{
					// t.Slot 是 Arm 分的热键位,但中途别的动作可能把料挪走了。按【物品类型】认,
					// 不认下标。认错下标 = 拿着别的东西挥一下,料没少但也没放上。
					if (re != t.Slot)
					{
						if (p.itemAnimation > 0) continue;
						if (re > 9) { var sw = p.inventory[t.Slot]; p.inventory[t.Slot] = p.inventory[re]; p.inventory[re] = sw; }
						else { t.Slot = re; _targets[i] = t; }
						DiagLog.Write($"[walkplace] 物品{t.ItemType} 槽位漂了,重新定位到 {t.Slot}");
					}
					p.selectedItem = t.Slot;
					Cursor.AimTile(t.Wx, t.Wy);
					p.controlUseItem = true;
					swungThisFrame = true;
				}
			}

			// walk toward the destination. Done when we've reached it AND every target is placed.
			int cx = ActExecutor.OriginCx(p);
			bool arrived = _dir > 0 ? cx >= _destCx : cx <= _destCx;
			bool allDone = true;
			foreach (var t in _targets) if (!t.Done) { allDone = false; break; }

			if (arrived && allDone) { Outcome = "done"; _running = false; DiagLog.Write($"[walkplace] done placed={PlacedCount}"); return; }

			// 终点也要等手:最后一张桌子的射程窗口和终点重叠,一到就判失败等于从不给它机会
			if (pending && ++_pendingFrames <= PendingLimit) return;
			if (!pending) _pendingFrames = 0;

			if (arrived)
			{
				Dump("incomplete");
				// 走到头还有没放上的:先问 Unstick 能不能救(没料就去合、够不着就走过去、被占就挖)。
				// 以前直接判 incomplete,上层只能整个盖房失败 --- 而缺一张桌子明明是能补的。
				foreach (var t in _targets)
				{
					if (t.Done || Filled(t)) continue;
					if (Unstick.Handle("walkplace", Diagnose(p, t)))
					{ _frames = 0; _pendingFrames = 0; return; }
					break;
				}
				Outcome = "incomplete"; _running = false;
				return;
			}
			if (_dir > 0) p.controlRight = true; else p.controlLeft = true;
		}

		public static string StatusJson()
		{
			var p = Main.LocalPlayer;
			var sb = new StringBuilder();
			sb.Append("{\"outcome\":\"").Append(Outcome).Append('"')
			  .Append(",\"running\":").Append(_running ? "true" : "false")
			  .Append(",\"placed\":").Append(PlacedCount).Append(",\"targets\":").Append(_targets.Count)
			  .Append(",\"reason\":\"").Append(Reason).Append('"').Append(",\"cells\":[");
			for (int i = 0; i < _targets.Count; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append("{\"at\":[").Append(_targets[i].Wx).Append(',').Append(_targets[i].Wy)
				  .Append("],\"done\":").Append(_targets[i].Done ? "true" : "false").Append('}');
			}
			sb.Append(']');
			if (p != null) sb.Append(",\"origin\":[").Append(ActExecutor.OriginCx(p)).Append(',').Append(ActExecutor.OriginCy(p)).Append(']');
			sb.Append('}');
			return sb.ToString();
		}

		private static bool InBounds(int x, int y) => x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;
	}
}
