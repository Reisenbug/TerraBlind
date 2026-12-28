using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind
{
	// 平台是脚下的路。任何时候低于 Low 就用木材补到 High。不看谁在用、也不等流程走到补货点。
	// 手里 198 木材却因为平台见底停在半空,是最没道理的失败。
	public class PlatformStock : ModSystem
	{
		public const int ItemId = ItemID.WoodPlatform;
		private const int Low = 50;    // 和 python 的 PLAT_LOW/PLAT_HIGH 对齐
		private const int High = 150;
		private const int WoodReserve = 30;    // 留给房子/家具的木材,不许平台吃光
		private const int CheckEvery = 30;
		private const int RetryCooldown = 600; // 合失败了别每半秒重试一次
		private const int ShortRetry = 60;     // 配方表还没建好那种,过一秒就能成

		sealed class ActorState
		{
		    public int _nextTry;
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		private static ref int _nextTry => ref BotState._nextTry;

		// 【跨局要清】:GameUpdateCount 每次进世界从头数,上一局留下的 _nextTry
		// 会让新一局开头几十秒不补货
		public override void OnWorldLoad() => _nextTry = 0;

		internal static bool TrySupplyMissing(Player player)
		{
			if (Main.GameUpdateCount < _nextTry || NavCoordinator.PlatformInventorySlot(player) >= 0
				|| Predicates.Have(ItemID.Wood) <= WoodReserve || !Main.mouseItem.IsAir) return false;
			int crafted = CraftCoordinator.Craft(ItemId, 1);
			if (crafted == 0)
			{
				_nextTry = (int)Main.GameUpdateCount + (CraftCoordinator.LastStop == "no_recipe" ? ShortRetry : RetryCooldown);
				return false;
			}
			DiagLog.Write($"[platstock] navigation crafted={crafted}");
			return true;
		}

		public static void Tick()
		{
			var p = Main.LocalPlayer;
			if (p == null || !p.active) return;
			if (Main.GameUpdateCount % CheckEvery != 0) return;
			// 【在等冷却也要说话】:平台见底而这儿每帧无声返回,上游只会打"等平台0/20",
			// 查不出到底是没在补还是补不动
			if (Main.GameUpdateCount < _nextTry)
			{
				if (Predicates.Have(ItemId) < Low && Main.GameUpdateCount % (CheckEvery * 20) == 0)
					DiagLog.Write($"[platstock] 平台{Predicates.Have(ItemId)}/{Low},在等冷却到{_nextTry}帧");
				return;
			}

			int have = Predicates.Have(ItemId);
			if (have >= Low) return;

			int wood = Predicates.Have(ItemID.Wood);
			int spare = wood - WoodReserve;
			int want = High - have;
			int times = System.Math.Min((want + 1) / 2, spare);
			// 【木材不够是"再等等",不是失败】:刚进世界背包没加载完读到 0 木材,
			// 吃 600 帧冷却连着几轮就是 2000 多帧,人已经走到房址干等着了
			if (spare <= 0 || times <= 0)
			{
				_nextTry = (int)Main.GameUpdateCount + ShortRetry;
				if (Main.GameUpdateCount % (CheckEvery * 20) == 0)
					DiagLog.Write($"[platstock] 木材{wood}(留{WoodReserve})不够合平台,平台{have}/{Low},过{ShortRetry}帧再看");
				return;
			}

			CraftCoordinator.Craft(ItemId, times * 2);
			int now = Predicates.Have(ItemId);
			DiagLog.Write($"[platstock] 平台{have}<{Low},木材{wood} → 合到 {now} stop={CraftCoordinator.LastStop}");
			// 【no_recipe 是暂时的】。刚进世界配方表还没建好,这时判它 600 帧冷却,
			// 等再次重试人已经开工了 --- 现场:0帧 no_recipe,1200帧才补上,而房子1040帧就要用
			if (now <= have)
				_nextTry = (int)Main.GameUpdateCount
					+ (CraftCoordinator.LastStop == "no_recipe" ? ShortRetry : RetryCooldown);
		}
	}
}
