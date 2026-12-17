using System.Collections.Generic;
using Terraria;

namespace TerraBlind
{
	// 让某一格出现方块/平台。调用方只管要结果,过程全在里面解决。
	//
	// 放置只有三个硬条件:够得着、那格空着、四邻有锚。前两个能自己制造:
	// 够不着就挪脚,身子挡着就让开。没锚就从【人脚下那块地】接一串过去
	// 人站着,脚下必是实处,它旁边那格就有锚,放出来之后又成为下一格的锚。
	//
	// 所以"放不出来"在结构上只剩两种:目标本身是熔岩,或者一路被熔岩隔断。
	public static class PlaceAnywhere
	{
		private enum Ph { Idle, Step, Move, Done }
		sealed class ActorState
		{
		    public Ph _ph = Ph.Idle;
		    public string _item = "";
		    public int _targetType;
		    public int TargetWall;
		    public int JumpedAt;
		    public bool _awaitingFurniture;
		    public int _tx;
		    public int _ty;
		    public List<(int x, int y)> _chain = new();
		    public int _idx;
		    public int _frames;
		    public int _cellFrames;
		    public bool _awaitingCell;
		    public readonly HashSet<(int, int)> _bad = new();
		    public int _rebuilds;
		    public uint _failureRevision;
		    public int _lastPx = int.MinValue;
		    public int _blockedFrames;
		    public bool _asideNav;
		    public string _where = "";
		    public int _heartbeat;
		    public string Outcome = "idle";
		    public string Reason = "";
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		private static ref Ph _ph => ref BotState._ph;

		private static ref string _item => ref BotState._item;
		private static ref int _tx => ref BotState._tx;
		private static ref int _ty => ref BotState._ty;
		private static ref List<(int x, int y)> _chain => ref BotState._chain;
		private static ref int _idx => ref BotState._idx;
		private static ref int _frames => ref BotState._frames;
		private static ref int _cellFrames => ref BotState._cellFrames;
		private static ref bool _awaitingCell => ref BotState._awaitingCell;
		private static HashSet<(int, int)> _bad => BotState._bad;
		private static ref int _rebuilds => ref BotState._rebuilds;
		private static ref uint _failureRevision => ref BotState._failureRevision;
		private static ref int _lastPx => ref BotState._lastPx;   // 上一帧人在哪一列,判"推了却没挪窝"
		private static ref int _blockedFrames => ref BotState._blockedFrames;

		private const int MaxFrames = 60 * 90;
		private const int MaxCellFrames = 150;
		private const int MaxRebuilds = 8;
		private const int JumpSettleFrames = 25;   // 一次跳约20帧落地,过了就别再等
		private static ref bool _asideNav => ref BotState._asideNav;   // 这次让位是不是起了寻路(决定要不要看 LastStop)
		// 每条无声 return 留个名字,60 帧汇报一次。人不动时唯一能查的就是"卡在哪一条"
		private static ref string _where => ref BotState._where;
		private static ref int _heartbeat => ref BotState._heartbeat;
		const int HeartbeatEvery = 60;
		private const int MaxAsideCols = 5;   // 让位最多往外找几列。再远就够不着了(tileRangeX=5)
		// 人头顶留几行不许砌。跳一下约 3 行,留够跳出去的空间
		private const int HeadRoom = 3;      // 上下找几行。半砖/坡地上落脚点未必和目标同高
		private const int BlockedAt = 20;   // 朝目标推了这么多帧还没换列 = 被顶住了

		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;
		public static ref string Outcome => ref BotState.Outcome;
		public static ref string Reason => ref BotState.Reason;

		public static bool Start(string itemName, int tx, int ty, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null) { why = "no_player"; return false; }
			_item = itemName; _tx = tx; _ty = ty;
			_frames = 0; _cellFrames = 0; _idx = 0; _rebuilds = 0; _bad.Clear();
			_awaitingCell = false;
			_failureRevision = Unstick.FailureRevision;
			_lastPx = int.MinValue; _blockedFrames = 0; _asideNav = false; _where = ""; _heartbeat = 0;
			Outcome = "running"; Reason = "";
			BotState._awaitingFurniture = false;
			BotState.JumpedAt = -1;
			_ph = Ph.Idle;
			// 【先问有没有货,再谈放哪儿】。Build() 只做几何搜索,它不知道背包里有没有这件东西,
			// 所以手上没料时报出来的是"接不到任何有锚的地方" -- 一句几何措辞,把调用方指向
			// 找更宽敞的地方,而真相是根本没得放。现场:背包里没工作台,报锚点问题,人白跑一趟。
			int slot = PlaceAction.ResolveSlot(itemName);
			if (slot < 0)
			{ why = $"背包里没有{itemName}"; Outcome = "no_item"; Reason = why;
			  DiagLog.Write($"[placeany] NO_ITEM {itemName}"); return false; }
			BotState._targetType = p.inventory[slot].createTile;
			BotState.TargetWall = p.inventory[slot].createWall;
			if (TargetPlaced()) { Outcome = "done"; _ph = Ph.Done; return true; }
			if (!PlacingWall && PlaceSpot.Blocks(tx, ty) && !IsMultiCell(out _))
			{ why = $"occupied ({tx},{ty})"; Fail(why); return false; }
			if (Predicates.IsLava(tx, ty))
			{ why = $"({tx},{ty})是岩浆,不能放置"; Outcome = "stuck"; Reason = why;
			  DiagLog.Write($"[placeany] STUCK {why}"); return false; }
			// 【多格家具走 vanilla 的判据,不走单格锚点】。HasAnchor/BlockAnchor 是给方块平台用的
			// (四邻随便哪格有东西就算有锚),而工作台这种 2x1 要的是【每一列正下方都有合格支撑】。
			// 拿单格尺子量家具,放不上时还报"四周没锚点",把调用方指去找更宽敞的地方 --- 而真相
			// 往往只是左半边下面空了一格,补一块就能放。现场:(2001,326) 放工作台,(2001,327) 悬空。
			if (IsMultiCell(out int furnId))
			{
				if (!PlaceSpot.Check(furnId, tx, ty, PlaceSpot.Fill.Block, out var fb))
				{
					// 交给 unstick:NoFooting 会补一格支撑,Terrain 会挖掉挡路的,够不着会走过去。
					// 它接手了就让相位机空转等它解完,下一帧 Start 会重来
					if (Unstick.Handle("placeany-furn", fb))
					{ Outcome = "running"; _ph = Ph.Step; _chain.Clear(); _chain.Add((tx, ty)); return true; }
					why = fb.ToString(); Outcome = "stuck"; Reason = why;
					DiagLog.Write($"[placeany] STUCK 家具放不下 {why}"); return false;
				}
				// vanilla 说放得下:不用接链,直接挥
				_chain.Clear(); _chain.Add((tx, ty)); _ph = Ph.Step;
				DiagLog.Write($"[placeany] 家具({tx},{ty}) vanilla 判可放,直接放");
				return true;
			}
			if (!Build(out why)) { Outcome = "stuck"; Reason = why; DiagLog.Write($"[placeany] STUCK {why}"); return false; }
			DiagLog.Write($"[placeany] ({tx},{ty}) 要接{_chain.Count}格,从({_chain[0].x},{_chain[0].y})起");
			_ph = Ph.Step;
			return true;
		}

		public static void Stop()
		{
			if (IsRunning) DiagLog.Write($"[placeany] STOP 停在({_tx},{_ty}) 链第{_idx}/{_chain.Count}格");
			if (Outcome == "running") Outcome = "stopped";
			_ph = Ph.Idle;
		}

		// 锚点【跟着料走】:平台是 3x3 含斜角认墙,方块是四邻认墙。
		// 绝不另写第三份(写过一次 3x3 的,7 格全判反)
		static bool PlacingWall => BotState._targetType < 0 && BotState.TargetWall > 0;

		static bool HasAnchor(int x, int y)
		{
			if (!PlacingWall) return PlacingPlatform() ? MazeWand.PlatformAnchor(x, y) : MazeWand.BlockAnchor(x, y);
			if (!WorldGen.InWorld(x, y, 1)) return false;
			return Main.tile[x, y].HasTile || MazeWand.BlockAnchor(x, y)
				|| Main.tile[x - 1, y].WallType > 0 || Main.tile[x + 1, y].WallType > 0
				|| Main.tile[x, y - 1].WallType > 0 || Main.tile[x, y + 1].WallType > 0;
		}

		// 平台虽有 1x1 TileObjectData,仍走接锚点链的流程。
		static bool IsMultiCell(out int itemId)
		{
			itemId = -1;
			int slot = PlaceAction.ResolveSlot(_item);
			if (slot < 0) return false;
			var it = Main.LocalPlayer?.inventory[slot];
			if (it == null || it.IsAir || it.createTile < 0 || Terraria.ID.TileID.Sets.Platforms[it.createTile]) return false;
			itemId = it.type;
			return Terraria.ObjectData.TileObjectData.GetTileData(it.createTile, it.placeStyle) != null;
		}

		static bool PlacingPlatform()
		{
			int slot = PlaceAction.ResolveSlot(_item);
			if (slot < 0) return false;
			var it = Main.LocalPlayer?.inventory[slot];
			if (it == null || it.IsAir || it.createTile < 0) return false;
			return Main.tileSolidTop[it.createTile];
		}

		static bool TargetPlaced()
			=> Predicates.InBounds(_tx, _ty) && (PlacingWall ? Main.tile[_tx, _ty].WallType == BotState.TargetWall
			   : Main.tile[_tx, _ty].HasTile && Main.tile[_tx, _ty].TileType == BotState._targetType);

		static bool Free(int x, int y)
			=> Predicates.InBounds(x, y) && (PlacingWall ? Main.tile[x, y].WallType == 0 : !PlaceSpot.Blocks(x, y))
			   && !Predicates.IsLava(x, y)
			   && !_bad.Contains((x, y));

		// 先试【绕开身子】的一条,不行再退回原来那条。两侧悬空时人根本让不开:
		// 跳上去 2 格,链上更高的格又进了身体,于是跳→等151帧→重算,循环不停
		static bool Build(out string why)
		{
			if (BuildAvoid(true, out why)) return true;
			// 放宽【身体格】重试:人到跟前会让开。但"不许封住头顶"那条【永远不放宽】,
			// 砌完人就出不来了,A* 也搜不出路,只能整趟重开
			return BuildAvoid(false, out why);
		}

		static bool BuildAvoid(bool avoidBody, out string why)
		{
			why = "";
			_chain.Clear();
			var pl = Main.LocalPlayer;
			int bl0 = 0, br0 = -1, fy0 = 0;
			if (avoidBody && pl != null)
			{ var bc = Predicates.BodyCols(pl); bl0 = bc.left; br0 = bc.right; fy0 = ActExecutor.OriginCy(pl); }
			bool InBodyCell(int x, int y)
				=> avoidBody && x >= bl0 && x <= br0 && y <= fy0 && y >= fy0 - 2;
			// 【绝不把自己封在里面】:链是最短路,它不知道人站在哪,砌完头顶 A* 再也搜不出路。
			// 判据只管【人头顶那一列】:身子上方 3 行不许有链上的格,那是跳出去的唯一出口
			bool SealsPlayer(int x, int y)
			{
				if (pl == null) return false;
				var bc2 = Predicates.BodyCols(pl);
				if (x < bc2.left || x > bc2.right) return false;
				int top = Predicates.BodyRows(pl).top;
				return y < top && y >= top - HeadRoom;
			}
			// 目标本身被拉黑 = 它反复放不上,再找路也是绕回它,直接认输
			if (_bad.Contains((_tx, _ty))) { why = $"({_tx},{_ty})自己就放不上"; return false; }
			if (HasAnchor(_tx, _ty)) { _chain.Add((_tx, _ty)); return true; }
			var prev = new Dictionary<(int, int), (int, int)>();
			var seen = new HashSet<(int, int)> { (_tx, _ty) };
			var q = new Queue<(int, int)>();
			q.Enqueue((_tx, _ty));
			while (q.Count > 0)
			{
				var (cx, cy) = q.Dequeue();
				if ((cx, cy) != (_tx, _ty) && HasAnchor(cx, cy))
				{
					var cur = (cx, cy);
					while (true) { _chain.Add(cur); if (cur == (_tx, _ty)) break; cur = prev[cur]; }
					return true;
				}
				foreach (var (dx, dy) in new[] { (0, 1), (0, -1), (-1, 0), (1, 0) })
				{
					var n = (cx + dx, cy + dy);
					if (seen.Contains(n) || !Free(n.Item1, n.Item2)) continue;
					if (!PlacingWall && (InBodyCell(n.Item1, n.Item2) || SealsPlayer(n.Item1, n.Item2))) continue;
					seen.Add(n); prev[n] = (cx, cy); q.Enqueue(n);
				}
			}
			// 别一律说"被熔岩隔断":头顶那几行是我们自己不许砌的,那是【人站错地方】,
			// 挪一步就有路,和真被岩浆封死完全是两回事
			why = $"({_tx},{_ty})接不到任何有锚的地方(要么被熔岩/实心隔断,要么绕不开人头顶那{HeadRoom}行)";
			return false;
		}

		// 判据只有这一份:StepAside 和 Tick 用同一个,不然一边以为让开了一边还在等。
		// 【走 vanilla 的矩形相交】,不拿 OriginCy±2 近似。半砖上身子跨 4 行,近似会判错
		static bool InBody(Player p, int x, int y) => !PlacingWall && Predicates.BodyOverlaps(p, x, y);

		// 够得着又不压住目标的最近落脚列。伸手 tileRangeX=5,身子占 1~2 列,
		// 所以离目标 2~4 列的地方两个条件都能满足。朝它走,而不是朝目标走。
		static int ApproachCol(Player p, Item material, int x, int y)
		{
			return ApproachSpot(p, material, x, y).col;
		}

		static bool ReachByJump(Player p, Item material, int x, int y)
		{
			if (p.gravDir != 1 || y >= p.position.Y / 16f ||
				!Reach.CanPlace(p, x, (int)(p.Center.Y / 16f), material)) return false;
			if (p.velocity.Y < 0)
			{
				p.controlJump = p.jump > 0;
				return true;
			}
			if (BotState.JumpedAt == _idx) return false;
			if (p.velocity.Y > 0) return true;
			if (!p.releaseJump) { p.controlJump = false; return true; }
			BotState.JumpedAt = _idx;
			p.controlJump = true;
			DiagLog.Write($"[placeany] 跳起放置({x},{y})");
			return true;
		}

		// 【站哪儿才能放 (x,y)】:一格都不压住它而且够得着,找不到返回 (-1,-1) 让调用方交栈。
		// 判据按【真碰撞箱】算 -- 近似会把"其实压着"判成"没压着",放不出来又不知道为什么
		static (int col, int row) ApproachSpot(Player p, Item material, int x, int y)
		{
			int cx = ActExecutor.OriginCx(p);
			int span = Predicates.BodyCols(p).right - Predicates.BodyCols(p).left;
			int rows = Player.tileRangeY + material.tileBoost + p.blockRange + p.height / 16;
			int best = -1, bestRow = -1, bestD = int.MaxValue;
			// 只找【站得住】的:脚下那格实心。悬空的列不算落脚点。走过去就掉下去
			for (int off = span + 1; off <= MaxAsideCols; off++)
				foreach (int col in new[] { x - off, x + off })
				{
					if (col < 1 || col >= Main.maxTilesX - 1) continue;
					// 站在目标同一行、或者高一点低一点都行,逐行找踩得住的
					for (int row = y - rows; row <= y + rows; row++)
					{
						if (!Predicates.IsSolid(col, row + 1)) continue;   // 脚下要有地
						var position = new Microsoft.Xna.Framework.Vector2(col * 16f + 8f - p.width / 2f,
							(row + 1) * 16f - p.height);
						if (Collision.SolidCollision(position, p.width, p.height)) continue;
						if (WouldOverlap(p, col, row, x, y)) continue;     // 站上去还压着目标就白搭
						if (!ReachesFrom(p, material, position, x, y)) continue;
						int d = System.Math.Abs(col - cx) + System.Math.Abs(row - ActExecutor.OriginCy(p));
						if (d < bestD) { bestD = d; best = col; bestRow = row; }
					}
				}
			return (best, bestRow);
		}

		// 人【站在 (col,row) 上】的话,碰撞箱会不会盖住 (x,y)。
		// 按 vanilla 的矩形相交算,和 Collision.EmptyTile 同一把尺子
		static bool WouldOverlap(Player p, int col, int row, int x, int y)
		{
			float px = col * 16f + 8f - p.width / 2f;
			float py = (row + 1) * 16f - p.height;
			float l = x * 16f, r = l + 16f, t = y * 16f, b = t + 16f;
			return px < r && px + p.width > l && py < b && py + p.height > t;
		}

		// 站在 (col,row) 上够不够得着 (x,y)。用 vanilla 自己的判据,不自己数格数
		static bool ReachesFrom(Player p, Item material, Microsoft.Xna.Framework.Vector2 position, int x, int y)
		{
			var save = p.position;
			p.position = position;
			bool ok = Reach.CanPlace(p, x, y, material);
			p.position = save;
			return ok;
		}

		// 目标格在人身子里 → 挪到一个放得出来的位置。挪法一律交寻路(候选只收脚下实心的格);
		// 一个候选都没有 = 谁站着都放不出来,交栈
		static bool StepAside(Player p, Item material, int x, int y, out string why)
		{
			why = "";
			if (!InBody(p, x, y)) return false;
			var (bl, br) = Predicates.BodyCols(p);

			var (col, row) = ApproachSpot(p, material, x, y);
			if (col < 0)
			{
				// 一个能站的地方都没有。这不是"再试一次"能解决的。交栈,让它去挖/搭
				DiagLog.Write($"[placeany] ({x},{y})在身子里(身{bl}..{br}),周围{MaxAsideCols}列内没有能放它的落脚点,交栈");
				if (!Unstick.Handle("placeany", new Blocker(BlockKind.NoFooting, x, y + 1, "让不开:没有能放这格的落脚点")))
					why = $"({x},{y})在身子里,周围没有能站的地方";
				return false;
			}

			// 就在隔壁同一行 -> SettleAt 横移就够,不值得起一趟寻路(它要建 110 万格的场)
			int fy = ActExecutor.OriginCy(p);
			if (row == fy && System.Math.Abs(col - (col > br ? br : bl)) <= 2 && NoGapTo(p, col, fy))
			{
				DiagLog.Write($"[placeany] ({x},{y})在身子里(身{bl}..{br} 脚{fy}),横移到列{col}");
				return SettleAt.Start(col, out why);
			}

			// 要换行、要绕、要爬。【精准一格】的寻路。Mode.Stand 会跳会搭会挖,
			// 到不了会报 unreachable,不会像原来那样跳一下落回原地无限循环
			DiagLog.Write($"[placeany] ({x},{y})在身子里(身{bl}..{br} 脚{fy}),寻路去({col},{row})站住");
			RecedingNav.Start(col, row, RecedingNav.Mode.Stand);
			_asideNav = true;
			return true;
		}

		// 从身子边缘走到 col,沿途每一列脚下都得有地。中间有缺口人会掉下去。
		// 日志:750 和 753 都踩得住,751/752 是空的,人走过去掉了 39 行
		static bool NoGapTo(Player p, int col, int fy)
		{
			var (bl, br) = Predicates.BodyCols(p);
			int from = col > br ? br : bl;
			int step = col > from ? 1 : -1;
			for (int c = from; c != col + step; c += step)
				if (!Predicates.IsSolid(c, fy + 1)) return false;
			return true;
		}

		static void Mark(string where)
		{
			if (where != _where) { _where = where; _heartbeat = 0; return; }
			if (++_heartbeat % HeartbeatEvery != 0) return;
			var p = Main.LocalPlayer;
			int cx = p != null ? ActExecutor.OriginCx(p) : -1, cy = p != null ? ActExecutor.OriginCy(p) : -1;
			var (lx, ly) = _idx < _chain.Count ? _chain[_idx] : (-1, -1);
			DiagLog.Write($"[placeany] 心跳 {_heartbeat}帧都在\"{where}\" 目标({_tx},{_ty}) " +
				$"链{_idx}/{_chain.Count}=({lx},{ly}) 人({cx},{cy}) blocked={_blockedFrames} cell={_cellFrames}");
		}

		public static void Tick()
		{
			if (_ph != Ph.Step && _ph != Ph.Move) return;
			if (_failureRevision != Unstick.FailureRevision)
			{
				_failureRevision = Unstick.FailureRevision;
				if (Unstick.FailChain.Contains("placeany:") || Unstick.FailChain.Contains("placeany-furn:"))
				{ Fail("helper_failed:" + Unstick.FailChain); return; }
			}
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { Fail("no_player"); return; }
			if (++_frames > MaxFrames) { Fail($"超时 接到第{_idx}/{_chain.Count}格"); return; }

			if (_ph == Ph.Move)
			{
				// 【寻路也要等】。原来只等 SettleAt,让位改走寻路之后一帧就当"让完了"回到 Step,
				// 而人还在半路。又判在身子里,又发一次寻路,永远走不完
				if (SettleAt.IsRunning || RecedingNav.Active) { Mark("让位中"); return; }
				// 寻路认输了就别装作让开了。只在【这次让位真的起了寻路】时才看 LastStop,
				// 横移那条路读到的会是上一趟寻路的旧值
				if (_asideNav)
				{
					_asideNav = false;
					string ls = RecedingNav.LastStop;
					if (ls != null && ls != "done") { Retry($"让位寻路没到({ls}),换条链"); return; }
				}
				_ph = Ph.Step; _cellFrames = 0;
				return;
			}

			if (TargetPlaced())
			{
				Outcome = "done"; _ph = Ph.Done;
				DiagLog.Write($"[placeany] DONE ({_tx},{_ty}) 接了{_idx}格");
				return;
			}
			if (BotState._awaitingFurniture)
			{
				if (ItemUseCoordinator.IsActive) return;
				BotState._awaitingFurniture = false;
				if (ItemUseCoordinator.Outcome == "not_placed" && ItemUseCoordinator.Reason != "out_of_reach")
				{ Fail($"({_tx},{_ty}){ItemUseCoordinator.Reason}"); return; }
			}
			// 边放边可能用光(铺链最费料)。用光了立刻说"没货了",别接着耗到超时再报几何原因
			int slot = PlaceAction.ResolveSlot(_item);
			if (slot < 0)
			{
				Outcome = "no_item"; Reason = $"{_item}用完了,接到第{_idx}/{_chain.Count}格";
				_ph = Ph.Idle;
				DiagLog.Write($"[placeany] NO_ITEM 半路用完 {_item}");
				return;
			}
			Item material = p.inventory[slot];
			// 【家具每轮都要重问 vanilla】。Start 里交给 unstick 去补支撑之后就回到这儿了,
			// 而支撑是下一帧才补上的。不重查就会拿着"还没补好"的现场去挥,挥空一轮又一轮。
			// 查过合格才放手让下面的流程挥。
			if (IsMultiCell(out int furnId2))
			{
				if (!PlaceSpot.Check(furnId2, _tx, _ty, PlaceSpot.Fill.Block, out var fb2))
				{
					if (Unstick.Handle("placeany-furn", fb2)) { Mark("等家具的坑填好"); return; }
					Fail($"家具放不下:{fb2}");
					return;
				}
				// 合格了:人别压着,够得着就挥
				if (Main.tileSolid[material.createTile] && InBody(p, _tx, _ty))
				{
					if (StepAside(p, material, _tx, _ty, out string why)) _ph = Ph.Move;
					else if (why.Length > 0) Fail(why);
					return;
				}
				if (!Reach.CanPlace(p, _tx, _ty, material))
				{
					if (ReachByJump(p, material, _tx, _ty)) return;
					if (Unstick.Handle("placeany-furn", new Blocker(BlockKind.OutOfReach, _tx, _ty, "放家具够不着")))
					{ Mark("靠近家具位"); return; }
					Fail($"够不着({_tx},{_ty})");
					return;
				}
				if (!ItemUseCoordinator.IsActive)
				{
					ItemUseCoordinator.Start(new ItemUseRequest
					{ TargetWx = _tx, TargetWy = _ty, Slot = slot, DurationTicks = 0, Strict = false });
					BotState._awaitingFurniture = true;
				}
				Mark("放家具");
				return;
			}
			// 【交栈之后要让路】:Unstick 会派 pillar/平台梯去造落脚点,它们自己按方向键。
			// 不等的话这边同一帧也在推,两套控制打架,谁也走不成
			if (PillarUp.IsRunning || PlatformDown.IsRunning) { Mark("等落脚点造好"); return; }
			if (_idx >= _chain.Count) { Fail($"链铺完了({_chain.Count}格)目标还是空的"); return; }

			var (x, y) = _chain[_idx];
			if (_awaitingCell)
			{
				if (PlaceAction.IsRunning) { Mark("挥手放置中"); return; }
				_awaitingCell = false;
				if (PlaceAction.Outcome == "blocked" && PlaceAction.Reason != "out_of_reach")
				{
					if (x == _tx && y == _ty) { Fail(PlaceAction.Reason); return; }
					_bad.Add((x, y));
					Retry($"({x},{y}){PlaceAction.Reason}");
					return;
				}
			}
			if (PlacingWall ? Main.tile[x, y].WallType == BotState.TargetWall : PlaceSpot.Blocks(x, y))
			{
				if (x == _tx && y == _ty) { Fail($"occupied ({x},{y})"); return; }
				_idx++; _cellFrames = 0; return;
			}
			if (++_cellFrames > MaxCellFrames) { Retry($"({x},{y})卡了{_cellFrames}帧"); return; }

			// 挡路的挖掉,不管够不够得着(手隔墙够得到时"够不着"分支不进,永远不挖)。
			// 判据是【推了却没挪窝】:见方块就挖会把路两侧刨空
			{
				int bpx = ActExecutor.OriginCx(p);
				if (bpx != _lastPx) { _blockedFrames = 0; _lastPx = bpx; }
				else if (bpx != x && System.Math.Abs(p.velocity.X) < 0.1f) _blockedFrames++;
				if (_blockedFrames >= BlockedAt)
				{
					int bdir = bpx < x ? 1 : -1;
					if (ClearWay.Forward(p, bdir, "挡着放置的路", stuck: true))
					{
						DiagLog.Write($"[placeany] 人卡在{bpx}列{_blockedFrames}帧,挖开往{(bdir > 0 ? "右" : "左")}那面墙");
						_blockedFrames = 0;
						return;
					}
					if (_blockedFrames > BlockedAt * 3)
					{
						DiagLog.Write($"[placeany] 人卡在{bpx}列{_blockedFrames}帧但挖不开,前面={(Predicates.IsWall(bpx + bdir, ActExecutor.OriginCy(p)) ? "墙" : "空")}");
						_blockedFrames = 0;
					}
				}
			}

			// 人挡着就让开。碰撞箱里放不了任何东西
			if (StepAside(p, material, x, y, out string sw)) { _ph = Ph.Move; return; }
			if (sw.Length > 0) { Retry($"让不开({x},{y}):{sw}"); return; }
			// StepAside 交栈之后还在身子里:栈那边在挖/搭,等它。落了地还没让开就换条链,
			// 别干等到 MaxCellFrames。日志里每次白等 151 帧,那就是"每爬2格停几秒"的来源
			if (InBody(p, x, y))
			{
				if (p.velocity.Y == 0f && _cellFrames > JumpSettleFrames)
				{ Retry($"({x},{y})让位没让开,换条绕开的链"); return; }
				return;
			}
			if (_bad.Contains((x, y))) { Retry($"({x},{y})让不开,绕路"); return; }

			// 够不着:左右走只能改列。让位时人可能掉下去十几行(日志:人1061 目标1051),
			// 那时横向走一辈子也够不着。行差得多就当链失效,从人现在的位置重接一条。
			if (!Reach.CanPlace(p, x, y, material))
			{
				if (ReachByJump(p, material, x, y)) return;
				int cx = ActExecutor.OriginCx(p), cy = ActExecutor.OriginCy(p);
				// 行差太大得先【改行】(pillar/平台梯),交栈。上方目标站位选 y+4:
				// 再高目标进身体,再低放置尺子够不到(现场:桥起点悬空在头顶6行,这儿直接认输整趟 STUCK)
				if (!Reach.CanPlace(p, cx, y, material))
				{
					int foot = y < cy ? y + 4 : y - 1;
					if (!Unstick.Handle("placeany", new Blocker(BlockKind.NoFooting, x, foot, $"差{System.Math.Abs(cy - y)}行,先造能放的站位")))
						Fail($"人({cx},{cy})和({x},{y})差{System.Math.Abs(cy - y)}行,造站位也没辙");
					return;
				}
				if (_cellFrames % 60 == 1) DiagLog.Write($"[placeany] 够不着({x},{y}) 人在({cx},{cy})");
				// 【别朝目标走】:走到目标头上,StepAside 又把人赶开,两边互相推翻。
				// 日志:settle 到 3508 → 这里往右推回 3511 → 让开 → 再推回,190帧全是 out_of_reach
				int dst = ApproachCol(p, material, x, y);
				// 【没有落脚列 = 要造一个,不是再算一遍链】。悬空处这是死结:要放砖得先走近,
				// 要走近得有地站,要有地得先放砖 -- 重算 9 次只会转回同一个结论。交栈让它造
				if (dst < 0)
				{
					DiagLog.Write($"[placeany] 够不着({x},{y}) 人({cx},{cy}) 周围{MaxAsideCols}列内没有落脚列,交栈造一个");
					if (!Unstick.Handle("placeany", new Blocker(BlockKind.NoFooting, x, y + 1, "够不着又没有落脚列")))
						Retry($"够不着({x},{y})但没有能站的落脚列,交栈也没辙");
					return;
				}
				int dir = dst * 16f + 8f > p.Center.X ? 1 : -1;
				// 地形挡着就挖开,不然横向走一辈子也过不去(卡满 MaxCellFrames 才报错)
				if (ClearWay.Forward(p, dir)) { Mark("挖挡路"); return; }
				if (dir > 0) p.controlRight = true; else p.controlLeft = true;
				return;
			}
			if (PlaceAction.IsRunning) { Mark("挥手放置中"); return; }
			_awaitingCell = PlaceAction.Start(_item, x, y, 1, 0, 0, true, out _);
		}

		// 换一条链再来。地形/站位一直在变,所以重算而不是在原链上打转。
		static void Retry(string note)
		{
			if (++_rebuilds > MaxRebuilds) { Fail($"重算{_rebuilds}次仍失败,最后:{note}"); return; }
			{
				// 【卡满 151 帧却一条分支日志都没有】= 每帧走到底又什么都没做。
				// 把当时的判据全打出来,不然只能看见"重算链"循环八次然后 STUCK
				var pp = Main.LocalPlayer;
				var (tx0, ty0) = _idx < _chain.Count ? _chain[_idx] : (_tx, _ty);
				int slot = PlaceAction.ResolveSlot(_item);
				if (pp != null && slot >= 0) DiagLog.Write($"[placeany] 卡住现场 目标({tx0},{ty0}) 人({ActExecutor.OriginCx(pp)},{ActExecutor.OriginCy(pp)})"
					+ $" 身子里={InBody(pp, tx0, ty0)} 够得着={Reach.CanPlace(pp, tx0, ty0, pp.inventory[slot])} 落脚列={ApproachCol(pp, pp.inventory[slot], tx0, ty0)}"
					+ $" 放置中={PlaceAction.IsRunning} 放置结果={PlaceAction.Outcome}/{PlaceAction.Reason}"
					+ $" vy={pp.velocity.Y:0.##} 拉黑={_bad.Count}");
			}
			DiagLog.Write($"[placeany] 重算链({_rebuilds}/{MaxRebuilds}) 因为 {note}");
			if (!Build(out string why)) { Fail(why); return; }
			_idx = 0; _cellFrames = 0;
		}

		static void Fail(string reason)
		{
			Outcome = "stuck"; Reason = reason; _ph = Ph.Idle;
			DiagLog.Write($"[placeany] STUCK {reason}");
		}
	}
}
