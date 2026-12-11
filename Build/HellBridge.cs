using Terraria;

namespace TerraBlind
{
	// HELL BRIDGE。从人现在站的地方,把 170 格桥建出来。
	//
	//   1 算线   HellLine 定桥面高度和方向
	//   2 下去   寻路(stand 模式)走到桥头。它自己绕岩浆、搭梯子、挖穿
	//   3 横铺   BridgeBuilder 往 dir 铺满 170 格
	//
	// 先竖后横:横向那段并进桥里,不用在半空单独解决走位。
	public static class HellBridge
	{
		private enum Ph { Idle, Down, LayFar, LayNear, House, Done }
		sealed class ActorState
		{
		    public Ph _ph = Ph.Idle;
		    public string _item = "";
		    public int _dir = 1;
		    public int _deckY;
		    public int _startX;
		    public int _houseX;
		    public int _houseY;
		    public int _workI;
		    public int _workX;
		    public int _workY;
		    public int _frames;
		    public int _laid;
		    public string _lastBlock = "";
		    public System.Collections.Generic.List<(int x, int y)> _line;
		    public int _visTick;
		    public string Outcome = "idle";
		    public string Reason = "";
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		private static ref Ph _ph => ref BotState._ph;

		private static ref string _item => ref BotState._item;
		private static ref int _dir => ref BotState._dir;
		private static ref int _deckY => ref BotState._deckY;
		private static ref int _startX => ref BotState._startX;
		private static ref int _houseX => ref BotState._houseX;
		private static ref int _houseY => ref BotState._houseY;
		private static ref int _workI => ref BotState._workI;
		private static ref int _workX => ref BotState._workX;
		private static ref int _workY => ref BotState._workY;
		private static ref int _frames => ref BotState._frames;
		private static ref int _laid => ref BotState._laid;        // 累计铺了多少格(跨换料)
		private static ref string _lastBlock => ref BotState._lastBlock;
		private static ref System.Collections.Generic.List<(int x, int y)> _line => ref BotState._line;
		private static ref int _visTick => ref BotState._visTick;

		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;
		public static ref string Outcome => ref BotState.Outcome;
		public static ref string Reason => ref BotState.Reason;

		// 桥面要用【方块】不是平台:平台踩得住但雷管停不住。会掉的沙子类不行(TileID.Sets.Falling),
		// 剩下的实心方块都行,背包里挑数量最多的那摞。
		public static int FindBlockSlot(Player p, out int count)
		{
			count = 0;
			int best = -1;
			var falling = Terraria.ID.TileID.Sets.Falling;
			for (int i = 0; i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it == null || it.IsAir || it.createTile < 0) continue;
				int t = it.createTile;
				if (t >= Main.tileSolid.Length || !Main.tileSolid[t]) continue;
				if (Terraria.ID.TileID.Sets.Platforms[t]) continue;
				if (falling != null && t < falling.Length && falling[t]) continue;
				if (it.stack > count) { count = it.stack; best = i; }
			}
			return best;
		}

		public static bool Start(string itemName, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null) { why = "no_player"; return false; }
			int bx = ActExecutor.OriginCx(p);
			_dir = bx < Main.maxTilesX / 2 ? 1 : -1;
			var hl = HellLine.Compute(bx, _dir);
			if (!hl.Found) { why = hl.Why; Outcome = "stuck"; Reason = hl.Why; return false; }
			_item = itemName;
			_deckY = hl.StartY; _startX = hl.StartX;
			_houseX = hl.HouseX; _houseY = hl.HouseY;
			_workI = hl.WorkI; _workX = hl.WorkX; _workY = hl.WorkY;
			_frames = 0; _laid = 0; _lastBlock = ""; _line = hl.Line; _visTick = 0;
			Repaint();
			Outcome = "running"; Reason = "";
			DiagLog.Write($"[hellbridge] START 人({bx},{ActExecutor.OriginCy(p)}) 房子=({_houseX},{_houseY}) " +
				$"开工点 i={_workI}({_workX},{_workY}) 锚={hl.WorkAnchor} 桥面行={_deckY} dir={_dir} 挖{hl.DigCells}");
			// 去【开工点】不是去桥头:那一格有锚放得出来,铺完再往两头长。
			int bslot0 = FindBlockSlot(p, out _);
			string blk = bslot0 >= 0 ? p.inventory[bslot0].type.ToString() : itemName;
			if (!BridgeStart.Start(blk, _workX, _workY, out why))
			{ Outcome = "stuck"; Reason = why; return false; }
			_ph = Ph.Down;
			return true;
		}

		static bool BeginLay(System.Collections.Generic.List<(int x, int y)> seg, out string why)
		{
			var p = Main.LocalPlayer;
			why = "";
			int bslot = FindBlockSlot(p, out int bcount);
			if (bslot < 0)
			{ Outcome = "stuck"; Reason = "背包里没有能铺桥的方块"; why = Reason; _ph = Ph.Idle;
			  DiagLog.Write($"[hellbridge] STUCK {Reason}"); return false; }
			string block = p.inventory[bslot].type.ToString();
			_lastBlock = block;
			// 照着线铺,不是沿一行平推。平推的话图上有坡有挖,实际是一条直线,两边永远对不上
			if (!HellDeck.Start(block, seg, out why))
			{ Outcome = "stuck"; Reason = why; _ph = Ph.Idle; return false; }
			DiagLog.Write($"[hellbridge] 开铺 {seg.Count}格 从({seg[0].x},{seg[0].y}) 料={p.inventory[bslot].Name}({block}) 存量{bcount}");
			return true;
		}

		// 从开工点往远端:i=WorkI..末尾。开工点未必是桥头,它只负责"这一格放得出来"。
		static System.Collections.Generic.List<(int x, int y)> FarPart()
			=> _line.GetRange(_workI, _line.Count - _workI);

		// 从开工点往房子那头倒着铺。倒序是必须的:每一格都要贴着【上一格】,顺序反了就悬空。
		static System.Collections.Generic.List<(int x, int y)> NearPart()
		{
			var seg = _line.GetRange(HellLine.HouseW, System.Math.Max(0, _workI - HellLine.HouseW + 1));
			seg.Reverse();
			return seg;
		}

		// 绿=已铺、青=待铺、黄=拐角锚点、金=房子那几列。看真实地块不看计数。卡在哪一格要一眼看见。
		static void Repaint()
		{
			if (_line == null) return;
			var vis = new System.Collections.Generic.List<(int, int, Microsoft.Xna.Framework.Color)>();
			var done = new Microsoft.Xna.Framework.Color(80, 255, 120, 190);
			var todo = new Microsoft.Xna.Framework.Color(0, 200, 255, 120);
			var anchor = new Microsoft.Xna.Framework.Color(255, 210, 0, 200);
			var house = new Microsoft.Xna.Framework.Color(255, 180, 0, 230);
			for (int i = 0; i < HellLine.HouseW && i < _line.Count; i++)
				vis.Add((_line[i].x, _line[i].y, house));
			foreach (var c in HellDeck.Expand(FarPart()))
				vis.Add((c.X, c.Y, Predicates.IsSolid(c.X, c.Y) ? done : c.Anchor ? anchor : todo));
			foreach (var c in HellDeck.Expand(NearPart()))
				vis.Add((c.X, c.Y, Predicates.IsSolid(c.X, c.Y) ? done : c.Anchor ? anchor : todo));
			// 开工点画白的:第一格从哪儿放出来,图上要能一眼找到
			vis.Add((_workX, _workY, new Microsoft.Xna.Framework.Color(255, 255, 255, 240)));
			PathVisSystem.SetTiles(vis, 240);
		}

		// 换一摞料继续铺。挑不出料/起不来就返回 false,让调用方去报错。
		static bool Relay(System.Collections.Generic.List<(int x, int y)> seg)
		{
			var p = Main.LocalPlayer;
			int slot = FindBlockSlot(p, out int cnt);
			if (slot < 0) return false;
			string it = p.inventory[slot].type.ToString();
			// 挑出来还是刚才那摞就别重来了。那说明停下另有原因(够不着、被挡),换料解决不了,重启只会死循环
			if (it == _lastBlock) return false;
			_lastBlock = it;
			if (!HellDeck.Start(it, seg, out _)) return false;
			DiagLog.Write($"[hellbridge] 换料 {p.inventory[slot].Name} 存量{cnt},已铺{_laid}");
			return true;
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			BridgeStart.Stop(); HouseBuilder.Stop(); HellDeck.Stop();
			_ph = Ph.Idle;
		}

		public static void Tick()
		{
			if (!IsRunning) return;
			if (++_frames > 60 * 600) { Fail("timeout"); return; }
			// 半秒刷一次:ttl 给 240 帧,所以停下之后那张图还留 4 秒,失败现场不会立刻消失
			if (++_visTick % 30 == 0) Repaint();

			switch (_ph)
			{
				case Ph.Down:
					if (BridgeStart.IsRunning) return;
					if (BridgeStart.Outcome != "done")
					{ Fail($"站不上开工点({_workX},{_workY}):{BridgeStart.Reason}"); return; }
					DiagLog.Write($"[hellbridge] 到开工点,先往远端铺 {HellLine.Length - 1 - _workI} 格");
					if (!BeginLay(FarPart(), out _)) return;
					_ph = Ph.LayFar;
					return;

				case Ph.LayFar:
					if (HellDeck.IsRunning) return;
					_laid += HellDeck.Placed;
					if (HellDeck.Outcome != "done" && Relay(FarPart())) return;
					if (HellDeck.Outcome != "done")
					{ Fail($"远端铺不完:{HellDeck.Outcome} {HellDeck.Reason} 已铺{_laid}"); return; }
					DiagLog.Write($"[hellbridge] 远端好了,回头铺房子那侧 {_workI - HellLine.HouseW + 1} 格");
					if (!BeginLay(NearPart(), out _)) return;
					_ph = Ph.LayNear;
					return;

				case Ph.LayNear:
					if (HellDeck.IsRunning) return;
					_laid += HellDeck.Placed;
					// 这摞用光了就换第二多的接着铺。2000 木材铺完还差的那截该由 150 泥块顶上
					if (HellDeck.Outcome != "done" && Relay(NearPart())) return;
					if (HellDeck.Outcome != "done")
					{ Fail($"近端铺不完:{HellDeck.Outcome} {HellDeck.Reason} 已铺{_laid}"); return; }
					// 桥铺完了房子才动工:房子钉在最边缘,地板行就是桥面行
					if (!HouseBuilder.Start(1, _dir, _houseX, _houseY, out string hw))
					{ Fail($"房子起不来:{hw}"); return; }
					// 地表选址会画 21x10 的房址框(VisualizeBox),地狱这条路径以前只画了地板那一行,
					// 所以地狱房子看不到轮廓。这里补上,尺寸按实际房间数算。
					Predicates.VisualizeBox(_houseX, _houseY, HouseBuilder.RoomWidth + 1,
						HouseBuilder.PillarH + 1, $"hell house {HouseBuilder.RoomWidth + 1}x{HouseBuilder.PillarH + 1}", 7200, _dir);
					DiagLog.Write($"[hellbridge] 桥好了({_laid}格),盖房子 角=({_houseX},{_houseY}) dir={_dir}");
					_ph = Ph.House;
					return;

				case Ph.House:
					if (HouseBuilder.IsRunning) return;
					if (HouseBuilder.Outcome != "done")
					{ Fail($"房子没盖成:{HouseBuilder.Outcome}/{HouseBuilder.Reason}"); return; }
					Outcome = "done"; _ph = Ph.Done;
					DiagLog.Write($"[hellbridge] DONE 桥{_laid}格 + 房子");
					return;
			}
		}

		static void Fail(string reason)
		{
			Outcome = "stuck"; Reason = reason;
			DiagLog.Write($"[hellbridge] STUCK {reason}");
			Repaint();   // 停在哪儿断的,图上留着
			_ph = Ph.Idle;
		}
	}
}
