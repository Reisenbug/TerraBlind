using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind
{
	// 打肉山:边退边扔雷管。
	//
	// 距离表是用户亲手打出来的(2026-08-19 实测,再整体上移2格),不是算出来的
	// 前 12 根守在 32 格左右保证命中,第 13 根起持续拉开,因为肉山会加速追人。
	//
	// 扔的角度也是量出来的:朝肉山方向 5 格、向下 21 格。雷管是抛物线,这个角度
	// 决定了落点;别自己推物理,照抄手感。
	public static class WofFight
	{
		sealed class ActorState
		{
		    public bool On;
		    public int _thrown;
		    public bool _engaged;
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		public static ref bool On => ref BotState.On;

		// 该和肉山保持多远(格),【按血量查】不按第几根。
		// 肉山血越少跑得越快(8→9→11→14→17 mph),所以必须拉得越开
		// 实测的距离曲线和这张速度表严丝合缝:
		//   ≥75%血 扔在30~32格 | <75% 31~39 | <50% 40~46 | <25% 48~49 | <10% 49
		// 【连续插值,不用阶梯】。阶梯一跳就是 8 格(36→44),而人每根雷管(41帧)
		// 只退得动 1~2 格。追不上,中后期距离就一路欠着(日志:想要44时人在33)。
		// 连续的话血一掉 want 就跟着涨一点,人一直小步退,永远不欠账
		static int WantDist(int life, int max)
		{
			float f = max > 0 ? (float)life / max : 1f;
			if (f > 1f) f = 1f; else if (f < 0f) f = 0f;
			// 满血 31 格 → 空血 58 格。原来到 52,实测跑起来【差一点来不及】,
			// 所以把斜率再抬一档:起点不动(前期本来就够),后期多留 6 格余量
			return (int)(58f - 27f * f + 0.5f);
		}

		const int AimX = 5, AimY = 21;   // 瞄准偏移(格):朝肉山 5,向下 21
		// 容差从实测量出来:前12根扔在 27~32 格(去掉起手那根是 29~32),抖动就是 ±2。
		// 再大就超过单次后退的跨度(后段每次退 2~3 格),会一步跨过整个窗口扔不出去
		const int Tol = 2;

		static ref int _thrown => ref BotState._thrown;
		static ref bool _engaged => ref BotState._engaged;   // 开打了没。开打前等距离,开打后一直扔

		public static void Toggle()
		{
			On = !On;
			if (On) { _thrown = 0; _engaged = false; DiagLog.Write("[wof-fight] ON"); Chatter.Say("[打肉山] 开", 120, 255, 120); }
			else { DiagLog.Write($"[wof-fight] OFF 扔了{_thrown}根"); Chatter.Say("[打肉山] 关", 255, 200, 120); }
		}

		static int FindWof()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == NPCID.WallofFlesh) return i;
			return -1;
		}

		// 雷管在哪个【热键栏】格。selectedItem 只认 0~9,所以背包里那摞得先搬上来
		// 原来只扫 0~9,雷管买完躺在背包第 20 格时这里直接报"没雷管了",一根都扔不出去
		static int DynamiteSlot(Player p)
		{
			for (int i = 0; i < 10; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.type == ItemID.Dynamite) return i;
			}
			// 热键栏没有就从背包搬一摞上来。HomeInHotbar 会挑空格,没空格就占 0 号
			int slot = PlaceAction.HomeInHotbar(ItemID.Dynamite.ToString());
			if (slot >= 0 && slot <= 9)
			{
				DiagLog.Write($"[wof-fight] 雷管搬进热键栏第{slot}格");
				return slot;
			}
			return -1;
		}

		public static void Tick()
		{
			if (!On) return;
			if (AgentTools.ControlSession.CheckWorkflow("wof_fight") != null) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;

			int w = FindWof();
			if (w < 0)
			{
				if (_thrown > 0) { DiagLog.Write($"[wof-fight] 肉山没了,共扔{_thrown}根"); On = false; }
				return;
			}
			var wof = Main.npc[w];

			// 肉山在人的哪一侧:退是往【背对它】的方向,瞄是往【朝着它】的方向
			int side = wof.Center.X > p.Center.X ? 1 : -1;
			int dist = (int)System.Math.Abs(p.Center.X - wof.Center.X) / 16;
			int want = WantDist(wof.life, wof.lifeMax);

			// 开打之前:肉山刚召唤出来在 60 格外,那么远扔出去纯属浪费,站着等它进来。
			// 【但只等这一次】。一旦开打就再不停手
			if (!_engaged)
			{
				if (dist > want + Tol)
				{
					if (Main.GameUpdateCount % 120 == 0)
						DiagLog.Write($"[wof-fight] 等肉山靠近 距离={dist} 想要{want}");
					return;
				}
				_engaged = true;
				DiagLog.Write($"[wof-fight] 进范围了,开打 距离={dist}");
			}

			// 规则只有一条:【雷管冷却好了就扔】。距离不是扔的条件
			// 上一版把距离当成必须命中的靶心,于是"不到位就不扔、不扔 want 就不涨、
			// 涨不动就永远不扔",第2根之后卡死一直走(日志 5201 之后再无投掷)。
			// 距离只用来决定【要不要退】。
			// 【提前起跑】。门槛固定在 want-2 的话,永远是被追近了才动
			// 前段肉山慢(8mph)这点余量够用,中后段它 14~17mph,等反应过来已经晚了。
			// 所以提前量随血量下降而变大:满血还是 2 格,空血提到 -4(没被追上就先跑),
			// 也就是中后段提前约 6 格 ≈ 0.6~0.8 秒
			float hf = wof.lifeMax > 0 ? (float)wof.life / wof.lifeMax : 1f;
			if (hf > 1f) hf = 1f; else if (hf < 0f) hf = 0f;
			int lead = (int)(6f * hf - 4f + 0.5f);      // 满血 +2 → 空血 -4
			bool tooClose = dist < want - lead;
			if (tooClose)
			{
				int away = -side;
				if (away > 0) p.controlRight = true; else p.controlLeft = true;
				// 桥面有起伏就跳过去。光按方向键的话撞上一格台阶就停在那儿,
				// dist 再也拉不开,肉山直接贴脸
				var (bl, br) = Predicates.BodyCols(p);
				int fcol = away > 0 ? br + 1 : bl - 1;
				int fy = ActExecutor.OriginCy(p);
				// 只有挡路才跳。跳【不会】让人横向更快。maxRunSpeed 是硬上限
				// (Player.cs:19361 每帧钳),空中照样受它约束
				if (p.velocity.Y == 0f && Predicates.IsWall(fcol, fy)) p.controlJump = true;
			}

			int slot = DynamiteSlot(p);
			if (slot < 0)
			{
				if (Main.GameUpdateCount % 120 == 0) DiagLog.Write("[wof-fight] 没雷管了");
				return;
			}

			// 瞄准:朝肉山 AimX 格、向下 AimY 格。这个角度是量出来的
			float ax = p.Center.X + side * AimX * 16f;
			float ay = p.Center.Y + AimY * 16f;
			Cursor.AimPx(ax, ay);
			p.selectedItem = slot;
			// 雷管 useTime=useAnimation=40(Item.cs:3386),原版自己把节奏卡死在40帧,
			// 再加一层冷却纯属多余。实测相邻两根间隔40~56帧,正是这个下限
			if (p.itemTime != 0 || p.itemAnimation != 0) return;

			p.controlUseItem = true;
			_thrown++;
			DiagLog.Write($"[wof-fight] 扔第{_thrown}根 距离={dist}(想要{want}) 肉山{wof.life}/{wof.lifeMax}");
		}
	}

	public class WofFightCommand : ModCommand
	{
		public override CommandType Type => CommandType.Chat;
		public override string Command => "woffight";
		public override string Description => "边退边扔雷管打肉山";
		public override string Usage => "/woffight";

		public override void Action(CommandCaller caller, string input, string[] args)
			=> WofFight.Toggle();
	}
}
