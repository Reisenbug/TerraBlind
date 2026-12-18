using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.ObjectData;

namespace TerraBlind
{
	public class ItemUseRequest
	{
		public int TargetWx;
		public int TargetWy;
		public int Slot;          // -1 = keep current selection
		public int DurationTicks; // 0 = run until Stop(). IGNORED for mining and placing, both end on a world fact,
		                          // not a swing budget; only bounds uses with nothing observable (potion/bomb/summon).
		public bool Strict;       // exact-coord caller: never snap to a different tile; target gone = report, don't hunt
	}

	public class ItemUseCoordinator : ModSystem
	{
		sealed class ActorState
		{
		    public volatile ItemUseRequest _active;
		    public int _ticksLeft;
		    public bool _snapped;
		    public int _watchType = -1;
		    public MiningProgress Mining;
		    public int _placeType = -1;
		    public bool PlacingWall;
		    public int _swings;
		    public int _prevAnim;
		    public bool _preHadTile;
		    public int _singleUseType;
		    public int _singleUseStack;
		    public bool _singleUsePressed;
		    public bool _singleUseAnimating;
		    public int _elapsed;
		    public int _outOfReachFrames;
		    public int SnappedWx = -1;
		    public int SnappedWy = -1;
		    public string Outcome = "idle";
		    public string Reason = "";
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		private static ItemUseRequest _active { get => BotState._active; set => BotState._active = value; }
		private static ref int _ticksLeft => ref BotState._ticksLeft;
		private static ref bool _snapped => ref BotState._snapped;    // has this request already snapped its target this session?
		private const string InputOwner = "item-use";
		internal static void ReleaseInput() => AxisLock.Release(InputOwner);
		private static ref int _watchType => ref BotState._watchType;  // TileType of the collect target we're watching; -1 = not watching
		// PLACEMENT has its own eye, mirroring the collect one. Collect watches a tile DISAPPEAR; placement watches
		// the target cell GAIN the tile this item creates (item.createTile, the placement counterpart of pick/axe/
		// hammer). Without this a place action had nothing observable at all and always ended "n/a", which upper
		// layers read as success: 20 ropes could fail silently and every single call reported fine.
		private static ref int _placeType => ref BotState._placeType;  // TileType this item will create; -1 = not a placing item
		private static ref int _swings => ref BotState._swings;          // COMPLETED swings (itemAnimation falling edge), not frames pressed
		private static ref int _prevAnim => ref BotState._prevAnim;        // last frame's itemAnimation, for that falling edge
		private static ref bool _preHadTile => ref BotState._preHadTile;     // something (not ours) occupied the target before we swung
		private static ref int _singleUseType => ref BotState._singleUseType;
		private static ref int _singleUseStack => ref BotState._singleUseStack;
		private static ref bool _singleUsePressed => ref BotState._singleUsePressed;
		private static ref bool _singleUseAnimating => ref BotState._singleUseAnimating;
		// How many full swings a placement gets before we call it refused. One is enough when it works, the extra
		// two absorb a swing eaten by a stance change or an item swap.
		private const int PlaceSwingGrace = 3;
		// hard ceiling in frames for one placement attempt, so the attempt ends even if no swing ever completes.
		private const int PlaceFrameCeiling = 90;
		private static ref int _elapsed => ref BotState._elapsed;         // ticks since this action started (for the no-progress grace window)
		// 挥这么多帧还是零伤害 = 工具啃不动,早停别耗到超时("两下没动静,换工具")
		private const int ProgressGrace = 45;
		private static ref int _outOfReachFrames => ref BotState._outOfReachFrames;
		private const int ReachLostGrace = 30;

		// 镐/斧/锤挥出去是为了让某一格消失,那格找不到就没有终点可等。药水炸弹不算
		internal static bool IsCollectTool(Item it) => it != null && !it.IsAir && (it.pick > 0 || it.axe > 0 || it.hammer > 0);

		internal struct MiningProgress
		{
			private (int X, int Y, int Type) target;
			private int damage;
			public int IdleFrames { get; private set; }

			public bool Update(Player player, int x, int y)
			{
				var current = (x, y, (int)Main.tile[x, y].TileType);
				int hit = TileMineDamage(player, x, y);
				bool advanced = current == target && hit > damage;
				IdleFrames = advanced || current != target ? 0 : IdleFrames + 1;
				target = current;
				damage = hit;
				return advanced;
			}
		}

		internal static void HoldTool(Player player, int slot, int x, int y)
		{
			player.selectedItem = slot;
			Cursor.AimTile(x, y);
			player.controlUseItem = true;
		}

		// the tile the target snapped to (for HTTP reporting); -1,-1 if no snap happened.
		public static ref int SnappedWx => ref BotState.SnappedWx;
		public static ref int SnappedWy => ref BotState.SnappedWy;
		// 采集:removed/no_progress/timeout。放置:placed/already_there/not_placed/no_swing。
		// n/a 只留给药水炸弹这种既不采也不放的。没有可观测的目标格
		public static ref string Outcome => ref BotState.Outcome;
		// 采集:blocked/tool_weak/out_of_reach。放置:occupied/no_anchor/out_of_reach/wrong_item/out_of_stock
		public static ref string Reason => ref BotState.Reason;

		public static bool IsActive => _active != null;

		public static void Start(ItemUseRequest r)
		{
			_active = r;
			_ticksLeft = r.DurationTicks > 0 ? r.DurationTicks : int.MaxValue;
			_snapped = false;
			_watchType = -1;
			BotState.Mining = default;
			_placeType = -1;
			_swings = 0;
			_prevAnim = 0;
			_preHadTile = false;
			_singleUseType = _singleUseStack = 0;
			_singleUsePressed = _singleUseAnimating = false;
			_elapsed = 0;
			_outOfReachFrames = 0;
			SnappedWx = -1; SnappedWy = -1;
			Outcome = "running";
			Reason = "";
		}

		public static void Stop()
		{
			if (Outcome == "running") Outcome = "stopped";
			_active = null;
		}

		// 这一趟是挖还是放,自己知道。两者 vanilla 的距离公式不同(放多一项 blockRange)
		static bool InReachNow(Player p, int slot)
			=> _placeType >= 0 ? Reach.CanPlace(p, SnappedWx, SnappedWy, p.inventory[slot])
				: Reach.CanMine(p, SnappedWx, SnappedWy, p.inventory[slot]);

		public static void ApplyControls()
		{
			var req = _active;
			if (req == null) return;
			var p = Main.LocalPlayer;
			if (p == null || !p.active) { _active = null; return; }
			if (FightCoordinator.AttackAnimationActive) { _prevAnim = 0; return; }

			_elapsed++;

			if (_singleUseType != 0 && _singleUsePressed)
			{
				var item = p.inventory[req.Slot];
				if (item.IsAir || item.type != _singleUseType || item.stack < _singleUseStack
					|| _singleUseAnimating && p.itemAnimation == 0)
				{
					Outcome = "n/a"; _active = null; p.controlUseItem = false; return;
				}
				_singleUseAnimating |= p.selectedItem == req.Slot && p.itemAnimation > 0;
			}

			// 采集三分:removed(目标没了=成)/no_progress(零伤害=工具不行,早停)/timeout(还在啃但超预算)
			if (_watchType >= 0)
			{
				var wt = Main.tile[SnappedWx, SnappedWy];
				if (!wt.HasTile || wt.TileType != _watchType && !req.Strict)
				{ DiagLog.Write($"[item_use] removed ({SnappedWx},{SnappedWy}) after {_elapsed}f"); Outcome = "removed"; _active = null; return; }
				if (wt.TileType != _watchType)
				{
					DiagLog.Write($"[item_use] changed ({SnappedWx},{SnappedWy}) type={_watchType}->{wt.TileType}; continue strict mining");
					_watchType = wt.TileType;
				}

				if (req.Slot >= 0 && InReachNow(p, req.Slot))
					BotState.Mining.Update(p, SnappedWx, SnappedWy);
				else
					BotState.Mining = default;
				if (BotState.Mining.IdleFrames >= ProgressGrace)
				{
					// 零伤害要分清原因:上面压着树/箱子是结构问题(换镐没用),否则才是镐不够硬
					Reason = WorldGen.CanKillTile(SnappedWx, SnappedWy) ? "tool_weak" : "blocked";
					// 【挖掉了要说,挖不掉更要说】。原来只有放置那条打日志,挖掘两个出口都是哑的
					// 现场:桥面净空每 45 帧发起一次挖 (1136,1055) type=30,挖了 2400 帧方块还在,
					// 而 Reason 早就算出来了,只是从没写进日志,调用方每帧 return true 一直转。
					// 【两把尺子一起量】。mod 放行用 IsInTileInteractionRange(Simple),而原版挖掘真正查的是
					// IsTargetTileInItemRange(tileRangeX + 手上那件的 tileBoost,不封顶) --- 判据不是同一个。
					// 人往前挪一格就挖成了,所以要么是距离、要么是 tileTarget 没落在这一格,一次打全定案。
					var _hi = p.HeldItem;
					bool _simple = Reach.CanMine(p, SnappedWx, SnappedWy);
					bool _vanilla = _hi != null && p.IsTargetTileInItemRange(_hi);
					DiagLog.Write($"[item_use] no_progress at ({SnappedWx},{SnappedWy}) type={wt.TileType} reason={Reason} elapsed={_elapsed}"
						+ $" 人({(int)(p.position.X / 16f)},{(int)((p.position.Y + p.height) / 16f) - 1}) px={p.position.X:0.#}"
						+ $" tileTarget=({Player.tileTargetX},{Player.tileTargetY}) simple={_simple} vanilla={_vanilla}"
						+ $" tileRangeX={Player.tileRangeX} boost={_hi?.tileBoost} pick={_hi?.pick}");
					Outcome = "no_progress"; _active = null; return;
				}
			}

			// PLACE completion, the mirror of the collect check above: the target cell now holds the tile this item
			// creates, so the placement landed. Checked before the budget runs out so a successful place ends at once.
			if (_placeType >= 0)
			{
				var pt = Main.tile[req.TargetWx, req.TargetWy];
				if (BotState.PlacingWall ? pt.WallType == _placeType : pt.HasTile && pt.TileType == _placeType)
				{ Outcome = "placed"; _active = null; return; }
			}

			// 放置只按【挥完的次数】判,不按帧预算:一次放置要 useTime 帧,调用方不可能知道,
			// 按预算判会把"动画还没完"误报成"游戏拒绝了" 
			if (_placeType >= 0)
			{
			// 动画永不归零的物品(autoReuse)数不到下降沿,所以再加个帧数上限兜底
				if (_swings >= PlaceSwingGrace || _elapsed >= PlaceFrameCeiling)
				{
					Outcome = "not_placed"; Reason = DiagnosePlace(p, req);
					DiagLog.Write($"[item_use] not_placed at ({req.TargetWx},{req.TargetWy}) swings={_swings} elapsed={_elapsed} reason={Reason}");
					_active = null; return;
				}
			}
			// Uses with NOTHING observable (potion, bomb, summon) are the only ones still bounded by the budget
			// there is no world fact to wait for, so the swing count is all they have.
			else if (_watchType < 0 && _ticksLeft <= 0)
			{
				if (Outcome == "running") Outcome = "n/a";
				_active = null;
				return;
			}
			_ticksLeft--;

			int slot = req.Slot;
			if (slot < 0)
			{
				slot = FindAxeSlot(p);
				if (slot < 0)
				{
					Chatter.Say("[item_use] no axe in hotbar, stopping");
					_active = null;
					return;
				}
				req.Slot = slot;
			}
			// selectedItem only holds items in the hotbar (0-9). A backpack slot (10-49) can't be held, swap it
			// into a hotbar slot first (prefer an empty one, else slot 0), then use from there.
			if (slot >= 10 && slot < p.inventory.Length)
			{
				int hb = -1;
				for (int i = 0; i < 10; i++)
					if (p.inventory[i] == null || p.inventory[i].IsAir) { hb = i; break; }
				if (hb < 0) hb = 0;   // no empty hotbar slot → displace slot 0 (its item goes to the backpack slot)
				PvpInventory.SwapSlots(slot, hb);
				slot = hb;
				req.Slot = hb;
			}

			// LLM 给的是"树大概在这儿",常落在树叶或空气上。像原版 SmartCursor 那样吸附到最近可作用的格
			if (!_snapped)
			{
				_snapped = true;
				var it = p.inventory[slot];
				if (it != null && !it.IsAir)
				{
					if (AgentTools.IsRecallItem(it.type) || it.consumable && it.buffType > 0 && it.buffTime > 0)
					{
						req.Slot = slot;
						_singleUseType = it.type;
						_singleUseStack = it.stack;
					}
					if (req.Strict)
					{
						// exact-coord caller (batch mine): never re-aim to a different tile. Target gone = report it,
						// not silently snap onto whatever solid rock happens to be nearby.
						if (!InBounds(req.TargetWx, req.TargetWy))
						{ Outcome = "no_progress"; Reason = "out_of_bounds"; _active = null; return; }
						var tt = Main.tile[req.TargetWx, req.TargetWy];
						if (!tt.HasTile) { Outcome = "target_gone"; _active = null; return; }
						SnappedWx = req.TargetWx; SnappedWy = req.TargetWy;
						_watchType = tt.TileType;
					}
					else if (TrySnap(it, ref req.TargetWx, ref req.TargetWy))
					{
						SnappedWx = req.TargetWx; SnappedWy = req.TargetWy;
						var st = Main.tile[SnappedWx, SnappedWy];
						if (st.HasTile) _watchType = st.TileType;   // watch this tile for removal (chop/mine done)
					}
					// 放置不吸附:给的坐标就是要填的那格。登记期望出现的 tile,放置才有可观测结果
					if (_watchType < 0 && (it.createTile >= 0 || it.createWall > 0))
					{
						if (!WorldGen.InWorld(req.TargetWx, req.TargetWy, 1))
						{ Outcome = "no_swing"; Reason = "out_of_bounds"; _active = null; return; }
						BotState.PlacingWall = it.createTile < 0;
						_placeType = BotState.PlacingWall ? it.createWall : it.createTile;
						SnappedWx = req.TargetWx; SnappedWy = req.TargetWy;
						// 只有【同类型】才算已经放过了:草和藤蔓那格照样放得进去,不挥等于白白少放一次
						var pre = Main.tile[req.TargetWx, req.TargetWy];
						if (BotState.PlacingWall ? pre.WallType == _placeType : pre.HasTile && pre.TileType == _placeType)
						{
							Outcome = "already_there"; Reason = _placeType.ToString();
							_active = null; return;
						}
						_preHadTile = pre.HasTile;
					}

					// 采集工具吸附不到任何目标(够不着时半径内一格可作用的都没有)= 没有可观测的终点,
					// 而 DurationTicks=0 的预算是无限的。不在这儿报,就会对着空气永远挥下去。
					if (_watchType < 0 && _placeType < 0 && IsCollectTool(it))
					{
						Outcome = "no_progress"; Reason = "out_of_reach";
						DiagLog.Write($"[item_use] 吸附不到 ({req.TargetWx},{req.TargetWy}),够不着,不挥了");
						_active = null; return;
					}

					// 够不着就是挥空(原版会把目标钳回来),挖脚下还会把人挪走让批量作废。直接报,别耗宽限窗口
					if ((_watchType >= 0 || _placeType >= 0) && !InReachNow(p, slot))
					{
						Outcome = _placeType >= 0 ? "no_swing" : "no_progress";
						Reason = "out_of_reach"; _active = null; return;
					}
				}
			}

			// 开工时够得着不代表一直够得着:被怪击退、脚下塌了,目标就出了射程,再挥全是空的。
			// 每帧复查,但给宽限。挖矿本来就会小幅位移,一出界就放弃太脆。
			if ((_watchType >= 0 || _placeType >= 0) && SnappedWx >= 0)
			{
				if (InReachNow(p, slot))
				{
					if (_outOfReachFrames > 0)
						DiagLog.Write($"[item_use] resumed ({SnappedWx},{SnappedWy}) after transient displacement");
					_outOfReachFrames = 0;
				}
				else
				{
					// 躲避后正在回落，别把返回工具范围的时间算作失去进展，也不要隔空挥动。
					if (_watchType >= 0 && p.velocity.Y * (SnappedWy * 16 + 8 - p.Center.Y) > 0
						&& Reach.CanMine(p, SnappedWx, (int)(p.Center.Y / 16), p.inventory[slot])) return;
					if (++_outOfReachFrames < ReachLostGrace) return;
					Outcome = _placeType >= 0 ? "no_swing" : "no_progress";
					Reason = "out_of_reach";
					DiagLog.Write($"[item_use] out_of_reach at ({SnappedWx},{SnappedWy}) after {_elapsed}f — 被挪开了");
					_active = null; return;
				}
			}

			ControlBehavior? edit = _placeType >= 0 ? ControlBehavior.Placement
				: _watchType >= 0 ? ControlBehavior.Mining : null;
			if (edit is { } behavior
				&& (!AgentTools.ControlAllows(behavior, ControlChannels.ItemUse, delegated: true)
					|| AgentTools.Control.ForbiddenAt(behavior, SnappedWx, SnappedWy)))
			{
				Outcome = "no_progress"; Reason = "control_forbidden"; _active = null;
				p.controlUseItem = false; return;
			}
			if ((_placeType >= 0 && LavaSafety.IsLava(req.TargetWx, req.TargetWy))
				|| (IsCollectTool(p.inventory[slot]) && !LavaSafety.CanMine(SnappedWx, SnappedWy)))
			{
				Outcome = "no_progress"; Reason = "lava_risk"; _active = null;
				p.controlUseItem = false; return;
			}
			if (_placeType >= 0 && PlatformPlacementBlocker(p.inventory[slot], req.TargetWx, req.TargetWy) is string blockage)
			{
				Outcome = "not_placed"; Reason = blockage; _active = null;
				DiagLog.Write($"[item_use] refused placement at ({req.TargetWx},{req.TargetWy}) before swing: {blockage}");
				return;
			}
			float worldX = req.TargetWx * 16f + 8f;
			float worldY = req.TargetWy * 16f + 8f;
			if (!PvpActionRules.AllowedAt(p, p.inventory[slot], req.TargetWx, req.TargetWy))
			{
				Outcome = "no_progress"; Reason = "combat_constraint"; _active = null;
				p.controlUseItem = false; return;
			}
			if (!AxisLock.Take(InputOwner, Ax.Use)) return;
			if (_watchType >= 0 && IsCollectTool(p.inventory[slot]))
			{
				HoldTool(p, slot, SnappedWx, SnappedWy);
				return;
			}
			Cursor.AimPx(worldX, worldY);
			p.selectedItem = slot;

			// 数 itemAnimation 的下降沿:数"按了几帧"会把一次挥舞重复计数(动画启动前有好几帧是 0)
			if (_prevAnim > 0 && p.itemAnimation == 0) _swings++;
			_prevAnim = p.itemAnimation;

			if (p.itemTime == 0 && (_singleUseType == 0 || !_singleUseAnimating && p.itemAnimation == 0))
			{
				// 目标格和人自己重叠时 vanilla 会拒(Collision.EmptyTile),这是【原版规则,不绕】:
				// 试过把碰撞箱临时缩成 0 骗过那道门,结果是人被封在方块里时 vanilla 的挤出
				// 算炸,一帧飞几千格到地图边缘。人要放东西就自己让开。
				p.controlUseItem = true;
				if (_singleUseType != 0) _singleUsePressed = true;
			}
		}

		// 只报【观测到的事实】,绝不预判原版会不会接受。眼睛报发生了什么,不判断能不能发生。
		// 所以 no_anchor 只作为提示附上,永远不当拦截条件(往空中放绳子是合法的,只是没意义)
		private static string DiagnosePlace(Player p, ItemUseRequest req)
		{
			int x = req.TargetWx, y = req.TargetWy;
			if (!InBounds(x, y)) return "out_of_bounds";
			var it = p.inventory[req.Slot];
			if (it == null || it.IsAir) return "empty_hand";
			if ((BotState.PlacingWall ? it.createWall : it.createTile) != _placeType) return "wrong_item";
			if (it.stack <= 0) return "out_of_stock";
			if (!Reach.CanPlace(p, x, y, it)) return "out_of_reach";
			var t = Main.tile[x, y];
			if (BotState.PlacingWall ? t.WallType > 0 : t.HasTile) return "occupied";
			// 挥了、格子空、够得着、东西对、有货,却没出现。原版自己拒的。如实报,附个不具约束力的提示
			return HasAnchor(x, y) ? "rejected" : "rejected_no_anchor_hint";
		}

		internal static string PlatformPlacementBlocker(Item item, int x, int y)
		{
			int type = item.createTile;
			if (type < 0 || type >= Main.tileSolid.Length || TileObjectData.CustomPlace(type, item.placeStyle)) return null;
			bool platform = TileID.Sets.Platforms[type];
			if (!platform && (!Main.tileSolid[type] || Main.tileFrameImportant[type])) return null;
			if (!WorldGen.InWorld(x, y, 1)) return "out_of_bounds";
			var target = Main.tile[x, y];
			if (target.HasTile && target.TileType == type) return null;
			if (PlaceSpot.Blocks(x, y))
				return Main.LocalPlayer.TileReplacementEnabled && Main.LocalPlayer.GetBestPickaxe() != null
					&& WorldGen.WouldTileReplacementWork((ushort)type, x, y) && WorldGen.IsTileReplacable(x, y)
					? null : "occupied";
			if (!target.HasTile && Main.tileSolid[type]
				&& (platform || !Main.LocalPlayer.Hitbox.Intersects(new Rectangle(x * 16, y * 16, 16, 16)))
				&& !Collision.EmptyTile(x, y, ignoreTiles: true))
				return "actor_overlap";
			if (!platform) return null;
			if (target.HasTile || MazeWand.PlatformAnchor(x, y)) return null;
			return "no_anchor";
		}

		// 绳子只能从已有绳子或天花板往下接,对着半空放是静默失败。以前这种情况会误报成功
		public static bool HasAnchor(int x, int y)
		{
			(int, int)[] n = { (0, -1), (0, 1), (-1, 0), (1, 0) };
			foreach (var (dx, dy) in n)
			{
				int a = x + dx, b = y + dy;
				if (!InBounds(a, b)) continue;
				var t = Main.tile[a, b];
				if (t.HasTile && (Main.tileSolid[t.TileType] || Main.tileSolidTop[t.TileType] || Main.tileRope[t.TileType]))
					return true;
			}
			return false;
		}

		// 把粗略坐标吸附到最近的可作用格。半径要给得宽:LLM 的坐标常偏出树干十几格
		private const int SnapRadius = 12;
		private static bool TrySnap(Item it, ref int wx, ref int wy)
		{
			if (it.axe > 0) return TrySnapTree(ref wx, ref wy);

			System.Func<int, int, bool> ok;
			if (it.hammer > 0) ok = (x, y) => Main.tile[x, y].HasTile && Main.tileHammer[Main.tile[x, y].TileType];
			else if (it.pick > 0) ok = (x, y) => Main.tile[x, y].HasTile && Main.tileSolid[Main.tile[x, y].TileType] && !Main.tileHammer[Main.tile[x, y].TileType];
			else return false;   // not a collecting tool, don't snap

			if (InBounds(wx, wy) && ok(wx, wy)) return true;   // already on a valid tile, no snap needed

			int bestX = -1, bestY = -1, bestD = int.MaxValue;
			for (int dx = -SnapRadius; dx <= SnapRadius; dx++)
				for (int dy = -SnapRadius; dy <= SnapRadius; dy++)
				{
					int x = wx + dx, y = wy + dy;
					if (!InBounds(x, y) || !ok(x, y)) continue;
					int d = dx * dx + dy * dy;
					if (d < bestD) { bestD = d; bestX = x; bestY = y; }
				}
			if (bestX < 0) return false;
			wx = bestX; wy = bestY;
			return true;
		}

		// 只有砍中主干最底下那格整棵树才倒,砍树根/枝杈只掉那点装饰。
		// 树是同一个 TileType,靠 frameX 区分部位(22=主干 44=左 66=右 88=枝),先找主干再滑到根部
		internal static bool TrySnapTree(ref int wx, ref int wy)
		{
			int bestX = -1, bestY = -1, bestD = int.MaxValue;
			for (int dx = -SnapRadius; dx <= SnapRadius; dx++)
				for (int dy = -SnapRadius; dy <= SnapRadius; dy++)
				{
					int x = wx + dx, y = wy + dy;
					if (!InBounds(x, y)) continue;
					var t = Main.tile[x, y];
					if (!t.HasTile || !TileID.Sets.IsATreeTrunk[t.TileType]) continue;
					int d = dx * dx + dy * dy;
					if (d < bestD) { bestD = d; bestX = x; bestY = y; }
				}
			if (bestX < 0) return false;

			int type = Main.tile[bestX, bestY].TileType;
			bool IsTree(int x, int y) => InBounds(x, y) && Main.tile[x, y].HasTile && Main.tile[x, y].TileType == type;
			// 主干是唯一贯穿整棵树高的那一列,枝杈只占部分高度所以总更短。取最长的那列就是主干
			int trunkX = bestX, trunkLen = -1;
			for (int sx = -3; sx <= 3; sx++)
			{
				int cx = bestX + sx;
				if (!IsTree(cx, bestY)) continue;
				int up = 0, dn = 0;
				while (IsTree(cx, bestY - up - 1)) up++;
				while (IsTree(cx, bestY + dn + 1)) dn++;
				int len = up + dn + 1;
				if (len > trunkLen) { trunkLen = len; trunkX = cx; }
			}
			bestX = trunkX;
			while (IsTree(bestX, bestY + 1)) bestY++;   // walk down the trunk column to its ground-contact cell

			wx = bestX; wy = bestY;
			return true;
		}

		// Live view of the watched target for /item_use_status: is there still a tile, can the HELD tool act on it,
		// and how much mining damage has accumulated, rising damage = the swings are landing; flat 0 = flailing.
		public static string TargetJson()
		{
			if (SnappedWx < 0 || !InBounds(SnappedWx, SnappedWy)) return "null";
			var t = Main.tile[SnappedWx, SnappedWy];
			bool has = t.HasTile;
			int type = has ? t.TileType : -1;
			var p = Main.LocalPlayer;
			bool toolOk = false;
			int dmg = 0;
			if (p != null && p.active)
			{
				if (has)
				{
					var it = p.inventory[p.selectedItem];
					if (it != null && !it.IsAir)
						toolOk = Main.tileAxe[type] ? it.axe > 0 : Main.tileHammer[type] ? it.hammer > 0 : it.pick > 0;
					dmg = TileMineDamage(p, SnappedWx, SnappedWy);
				}
			}
			return "{\"has_tile\":" + (has ? "true" : "false") + ",\"type\":" + type
				+ ",\"tool_ok\":" + (toolOk ? "true" : "false") + ",\"damage\":" + dmg + "}";
		}

		// Accumulated mining damage on a tile from this player's swings (hitTile buffers it, decaying after 60 ticks
		// of no hits). >0 means the tool is actually chipping the tile; 0 after the grace window means it isn't.
		internal static int TileMineDamage(Player p, int x, int y)
		{
			int id = p.hitTile.TryFinding(x, y, 1);   // hitType 1 = TILE
			if (id < 0) return 0;
			return p.hitTile.data[id].damage;
		}

		private static bool InBounds(int x, int y) =>
			x >= 0 && y >= 0 && x < Main.maxTilesX && y < Main.maxTilesY;

		private static int FindAxeSlot(Player p)
		{
			for (int i = 0; i < 10; i++)
			{
				var item = p.inventory[i];
				if (item != null && !item.IsAir && item.axe > 0)
					return i;
			}
			return -1;
		}
	}
}
