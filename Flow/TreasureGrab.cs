using Terraria;
using Terraria.ObjectData;
using System.Linq;

namespace TerraBlind
{
	// 拿一个宝:走过去 → 开箱 → 掏空 → 验收。整条链在 mod 里跑完,python 只发一次再轮询。
	//
	// 【为什么搬进来】。原来这一套写在 python 的 _greed_collect 里:nav_to、interact、
	// 轮询 /state 的 last_interact、loot_all、记账。跨进程轮询一个【不带坐标的全局字符串】,
	// 于是这次读到的 opened 可能是上一个箱子留下的;而"拿到了"只等于"发过 loot_all",
	// 箱子到底空没空从来没人查。日志里一串 GOT 全是水分。
	public static class TreasureGrab
	{
		enum Ph { Idle, Goto, Open, WaitOpen, Loot, Done }
		sealed class ActorState
		{
		    public Ph _ph = Ph.Idle;
		    public int _tx;
		    public int _ty;
		    public int _ax;
		    public int _ay;
		    public int _idx = -1;
		    public int _frames;
		    public int _lootFrames;
		    public string Outcome = "idle";
		    public string Reason = "";
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		static ref Ph _ph => ref BotState._ph;

		static ref int _tx => ref BotState._tx;
		static ref int _ty => ref BotState._ty;        // 调用方给的格(箱子任意一格)
		static ref int _ax => ref BotState._ax;
		static ref int _ay => ref BotState._ay;        // 归一后的左上角锚点
		static ref int _idx => ref BotState._idx;       // Main.chest 下标
		static ref int _frames => ref BotState._frames;
		static ref int _lootFrames => ref BotState._lootFrames;

		// 【调用方已经走到跟前了】。远路那一段归 python 的 nav_to(它带顺路采集),这儿只兜住
		// "到了之后被怪挤开几格"这种小位移。原来设 60*30 当【全程】超时,而宝藏常在几百格外,
		// 443 格的目标 30 秒判失败,整趟一个都没拿到。
		const int MaxGoto = 60 * 30;
		const int LootWait = 30;       // LootAll 之后等几帧再验收。掏空是当帧做的,给点余量

		public static bool IsRunning => _ph != Ph.Idle && _ph != Ph.Done;
		public static (int x, int y) At => (_tx, _ty);   // 这一趟开的是哪一格,调用方记账要用
		public static ref string Outcome => ref BotState.Outcome;
		public static ref string Reason => ref BotState.Reason;

		public static bool Start(int tx, int ty, out string why)
		{
			why = "";
			var denied = AgentTools.ControlSession.CheckWorkflow("collect_treasure");
			if (denied != null) { why = denied["error"].ToString(); return false; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { why = "no_player"; return false; }
			if (!WorldGen.InWorld(tx, ty, 2)) { why = "no_chest"; return false; }
			var a = TileObjectData.TopLeft(tx, ty);
			if (TrapConnected(a.X >= 0 ? a.X : tx, a.Y >= 0 ? a.Y : ty)) { why = "trapped_chest"; return false; }
			_tx = tx; _ty = ty; _frames = 0; _lootFrames = 0; _idx = -1;
			Outcome = "running"; Reason = "";
			// 【先归一到左上角】。箱子占 2x2 而 Chest.FindChest 只认锚点,坐标是扫地形来的,
			// 扫到右上/左下/右下都可能。不归一就报 no_chest,人走到跟前也开不了。
			_ax = a.X >= 0 ? a.X : tx;
			_ay = a.Y >= 0 ? a.Y : ty;
			DiagLog.Write($"[grab] START ({tx},{ty}) 锚点({_ax},{_ay})");
			// 够得着就行。开箱不用踩在箱子那一格上
			RecedingNav.Start(_ax, _ay, RecedingNav.Mode.Reach);
			_ph = Ph.Goto;
			return true;
		}

		public static void Stop()
		{
			// 【唯一的无声出口】。Fail/Done 都写日志,只有它不写 --- 于是"开箱整段消失"
			// 在日志里查不出是谁干的。带上调用栈,一次定死
			// 【无条件打】。原来带 _ph 守卫,而"已经是 Idle 了"正是要查的那种情况 ---
			// 守卫一挡,连着 STOP/心跳/看门狗三条全静默,查不出是谁先动的手
			DiagLog.Write($"[grab] STOP ({_tx},{_ty}) ph={_ph} frames={_frames} 谁叫的:\n{System.Environment.StackTrace}");
			if (Outcome == "running") { Outcome = "stopped"; Reason = "外部叫停"; }
			RecedingNav.Stop();
			_ph = Ph.Idle;
		}

		static void Fail(string reason)
		{
			Outcome = "failed"; Reason = reason; _ph = Ph.Done;
			DiagLog.Write($"[grab] FAIL ({_tx},{_ty}) {reason}");
			CloseChest();
		}

		static void Done(string note)
		{
			Outcome = "done"; Reason = note; _ph = Ph.Done;
			DiagLog.Write($"[grab] DONE ({_tx},{_ty}) {note}");
			CloseChest();
		}

		// 开着的箱子会挡下一个:vanilla 关箱就是 chest=-1 + FindRecipes
		internal static void CloseChest()
		{
			var p = Main.LocalPlayer;
			if (p != null && p.chest != -1)
			{
				p.chest = -1;
				if (Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient)
					NetMessage.SendData(Terraria.ID.MessageID.SyncPlayerChest, number: -1);
				Recipe.FindRecipes();
			}
		}

		internal static bool TrapConnected(int x, int y)
		{
			if (Main.tile[x, y].TileType is Terraria.ID.TileID.FakeContainers or Terraria.ID.TileID.FakeContainers2) return true;
			if (!WorldGen.IsChestRigged(x, y)) return false;
			for (int i = x; i <= x + 1; i++)
				for (int j = y; j <= y + 1; j++)
				{
					var tile = Main.tile[i, j];
					if (tile.RedWire || tile.BlueWire || tile.GreenWire || tile.YellowWire) return true;
				}
			return false;
		}

		static void Interact(Player p, int x, int y)
		{
			var state = (p.tileInteractAttempted, p.releaseUseTile, p.tileInteractionHappened, Main.mouseRightRelease);
			try
			{
				p.tileInteractAttempted = p.releaseUseTile = true;
				p.TileInteractionsCheck(x, y);
			}
			finally
			{
				(p.tileInteractAttempted, p.releaseUseTile, p.tileInteractionHappened, Main.mouseRightRelease) = state;
			}
		}

		// 【开箱只有这一份】。/interact 那条路(LLM 直接编排动作时用)也调它。原来那边自己
		// 抄了一遍归一/陷阱箱/锁/占用,两份判据各改各的迟早分叉。
		// 返回 Main.chest 下标,失败返回 -1 并把原因写进 why。
		public static int OpenAt(int tx, int ty, out string why)
		{
			why = "";
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { why = "no_player"; return -1; }
			if (!WorldGen.InWorld(tx, ty, 2)) { why = "no_chest"; return -1; }
			// 箱子占 2x2 而 Chest.FindChest 只认锚点。坐标是扫地形来的,扫到哪一格都可能
			var a = TileObjectData.TopLeft(tx, ty);
			int ax = a.X >= 0 ? a.X : tx, ay = a.Y >= 0 ? a.Y : ty;
			if (TrapConnected(ax, ay)) { why = "trapped_chest"; return -1; }
			if (!Reach.CanInteract(p, ax, ay)) { why = "out_of_reach"; return -1; }
			bool remote = Main.netMode == Terraria.ID.NetmodeID.MultiplayerClient;
			int idx = Chest.FindChest(ax, ay);
			if (idx < 0 && !remote) { why = "no_chest"; return -1; }
			if (idx >= 0 && p.chest == idx) return idx;
			if (idx >= 0 && Chest.UsingChest(idx) != -1) { why = "in_use"; return -1; }
			if (Chest.IsLocked(ax, ay))
			{
				var before = p.inventory.Concat(p.bank4.item).Where(item => !item.IsAir).GroupBy(item => item.type)
					.ToDictionary(group => group.Key, group => group.Sum(item => item.stack));
				Interact(p, ax, ay);
				var consumed = before.Select(item => (item.Key, Count: item.Value - p.inventory.Concat(p.bank4.item)
					.Where(current => current.type == item.Key).Sum(current => current.stack)))
					.Where(item => item.Count > 0).ToDictionary(item => item.Key, item => item.Count);
				DiagLog.Write($"[chest_unlock] ({ax},{ay}) native_tile_interaction=true locked_after={Chest.IsLocked(ax, ay)} consumed={System.Text.Json.JsonSerializer.Serialize(consumed)}");
				if (Chest.IsLocked(ax, ay)) { why = "locked"; return -1; }
				if (idx >= 0 && p.chest == idx) return idx;
			}
			Interact(p, ax, ay);
			if (p.chest >= 0 && p.chestX == ax && p.chestY == ay) return p.chest;
			why = remote ? "pending" : "chest_not_opened";
			return -1;
		}

		// 箱子还剩几件。全空 = 真掏干净了,这是唯一算数的验收
		static int ItemsLeft()
		{
			if (_idx < 0 || _idx >= Main.chest.Length) return -1;
			var ch = Main.chest[_idx];
			if (ch == null || ch.item == null) return -1;
			int n = 0;
			foreach (var it in ch.item) if (it != null && !it.IsAir && it.stack > 0) n++;
			return n;
		}

		public static void Tick()
		{
			// 【心跳在 241 帧断了但人还在走】= 要么 IsRunning 变假,要么这个函数没被调用。
			// 分不出来就没法修,所以在最外层先记一笔
			if (_ph != Ph.Idle && _ph != Ph.Done && Main.GameUpdateCount % 120 == 0)
				DiagLog.Write($"[grab] tick进来了 ph={_ph} frames={_frames}");
			if (!IsRunning) return;
			if (AgentTools.ControlSession.CheckWorkflow("collect_treasure") != null) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { Fail("no_player"); return; }
			_frames++;

			// 【无声 return 要有心跳】。原来 START 之后一路没日志 --- 到底在走、在等、还是
			// Tick 根本没被调用,从日志里分不出来
			if (_frames % 120 == 1)
				DiagLog.Write($"[grab] 心跳 {_ph} {_frames}帧 目标({_ax},{_ay}) 人({ActExecutor.OriginCx(p)},{ActExecutor.OriginCy(p)}) nav={RecedingNav.Active} last={RecedingNav.LastStop} 够得着={Reach.CanInteract(p, _ax, _ay)}");

			switch (_ph)
			{
				case Ph.Goto:
					if (_frames > MaxGoto) { Fail($"走了{_frames}帧还没到"); return; }
					if (RecedingNav.Active) return;
					if (RecedingNav.LastStop != "done" && !Reach.CanInteract(p, _ax, _ay))
					{ Fail($"走不过去:{RecedingNav.LastStop}"); return; }
					_ph = Ph.Open;
					return;

				case Ph.Open:
					{
						// 开箱查【交互】那把尺子(只有 tileRangeX),不是挖的那把。用错会在够不着处开箱
						if (!Reach.CanInteract(p, _ax, _ay)) { Fail("到了却够不着(交互距离)"); return; }
						_idx = OpenAt(_tx, _ty, out string ow);
						if (ow == "pending") { _lootFrames = 0; _ph = Ph.WaitOpen; return; }
						if (_idx < 0) { Fail(ow); return; }
						int before = ItemsLeft();
						if (before == 0) { Done("本来就是空的"); return; }
						DiagLog.Write($"[grab] 开了 idx={_idx} 里面{before}件");
						// 掏之前腾格子:背包满了 LootAll 会把塞不下的原样写回箱子
						KeepList.MakeRoom(LootRoom);
						Terraria.UI.ChestUI.LootAll();
						_lootFrames = 0;
						_ph = Ph.Loot;
						return;
					}

				case Ph.WaitOpen:
					if (++_lootFrames > 300) { Fail("服务器未允许开箱"); return; }
					if (p.chest < 0 || p.chestX != _ax || p.chestY != _ay) return;
					_idx = p.chest;
					KeepList.MakeRoom(LootRoom);
					Terraria.UI.ChestUI.LootAll();
					_lootFrames = 0; _ph = Ph.Loot;
					return;

				case Ph.Loot:
					{
						_lootFrames++;
						int left = ItemsLeft();
						if (left == 0) { Done("掏空了"); return; }
						if (_lootFrames < LootWait) return;
						// 还有剩:多半是背包塞不下。再腾一次再掏,还剩就如实报,别当成功
						if (_lootFrames == LootWait)
						{
							KeepList.MakeRoom(LootRoom);
							Terraria.UI.ChestUI.LootAll();
							return;
						}
						if (_lootFrames > LootWait * 2)
						{
							Outcome = "partial"; Reason = $"还剩{left}件,背包塞不下";
							_ph = Ph.Done;
							DiagLog.Write($"[grab] PARTIAL ({_tx},{_ty}) 还剩{left}件");
							CloseChest();
						}
						return;
					}
			}
		}

		const int LootRoom = 8;   // 掏之前腾几格。箱子 40 格但大多是零头,腾太多等于白删建材

		public static string StatusJson()
			=> "{\"running\":" + (IsRunning ? "true" : "false")
			 + ",\"outcome\":\"" + Outcome + "\""
			 + ",\"reason\":\"" + HttpServerSystem.JsonEscPublic(Reason) + "\""
			 + ",\"at\":[" + _tx + "," + _ty + "]"
			 + ",\"anchor\":[" + _ax + "," + _ay + "]}";
	}
}
