using System.Collections.Generic;
using Terraria;
using Terraria.ID;

namespace TerraBlind
{
	public enum CombatAct { Ignore, Fight, Flee, WallOff, Heal }

	public struct CombatCall
	{
		public CombatAct Act;
		public bool InterruptWork;
		public float Confidence;
		public string Why;
		public string Probs;
		public int LatencyMs;
	}

	// 战斗层。
	public static class Combat
	{
		sealed class ActorState
		{
		    public bool Enabled = false;
		    public string _noFire = "";
		    public int _target = -1;
		    public int _loggedTarget = -1;
		    public bool _swinging;
		    public string _lastSig = "";
		    public CombatCall _call;
		    public string Last = "idle";
		    public string BossInput;
		    public Microsoft.Xna.Framework.Vector2? AimTarget;
		}

		static readonly HostedAgentState<ActorState> actorStates = new();
		static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

		public static ref bool Enabled => ref BotState.Enabled;
		const string Owner = "combat";
		// 提前量最多外推这么多帧。
		const float MaxLeadFrames = 45f;
		public static bool UseLead = true;
		// 换 boss 目标要近出这么多格才换
		const int StickCells = 5;

		// 不挥的原因变了才记一行
		static ref string _noFire => ref BotState._noFire;
		static void NoFire(string why)
		{
			if (why == _noFire) return;
			_noFire = why;
			DiagLog.Write("[combat] 不挥:" + why);
		}

		public static bool DestroyerSegment(int type)
			=> type == Terraria.ID.NPCID.TheDestroyerBody || type == Terraria.ID.NPCID.TheDestroyerTail;

		static ref int _target => ref BotState._target;
		internal static NPC AttackTarget => Enabled && AimTarget.HasValue && _target >= 0 ? Main.npc[_target] : null;
		static ref int _loggedTarget => ref BotState._loggedTarget;
		static ref bool _swinging => ref BotState._swinging;
		static ref string _lastSig => ref BotState._lastSig;
		static ref CombatCall _call => ref BotState._call;
		static readonly System.Diagnostics.Stopwatch _clock = System.Diagnostics.Stopwatch.StartNew();
		public static ref string Last => ref BotState.Last;
		public static ref Microsoft.Xna.Framework.Vector2? AimTarget => ref BotState.AimTarget;

		// 只有放置不能打断
		static bool WorkBusy => PlaceAction.IsRunning || PlaceAnywhere.IsRunning;

		static int SlotOf(Player p, int typeId)
		{
			for (int i = 0; i < 58 && i < p.inventory.Length; i++)
			{
				var it = p.inventory[i];
				if (it != null && !it.IsAir && it.type == typeId) return i;
			}
			return -1;
		}

		// boss 的部件。目前采取硬编码。
		public static bool BossPart(int type)
			=> type == Terraria.ID.NPCID.SkeletronHand
			|| type == Terraria.ID.NPCID.EaterofWorldsHead
			|| type == Terraria.ID.NPCID.EaterofWorldsBody
			|| type == Terraria.ID.NPCID.EaterofWorldsTail
			|| type == Terraria.ID.NPCID.WallofFleshEye
			|| type == Terraria.ID.NPCID.TheHungry
			|| type == Terraria.ID.NPCID.TheHungryII;

		// 要躲但不该打的部件
		public static bool DodgeOnlyPart(int type)
			=> type == Terraria.ID.NPCID.PlanterasTentacle
			|| type == Terraria.ID.NPCID.PlanterasHook
			|| type == Terraria.ID.NPCID.PrimeCannon
			|| type == Terraria.ID.NPCID.PrimeSaw
			|| type == Terraria.ID.NPCID.PrimeVice
			|| type == Terraria.ID.NPCID.PrimeLaser;

		// 肉山时期懒得处理瞄准。
		static int WallBody()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i].active && Main.npc[i].type == Terraria.ID.NPCID.WallofFlesh) return i;
			return -1;
		}

		static bool Hostile(NPC npc)
			=> npc != null && npc.active && !npc.townNPC && !npc.friendly
			   && !(npc.lifeMax <= 5 && npc.damage == 0);

		// 小怪优先
		static int Worst(Player p, Item weapon, out int cx, out int cy, out int dist)
		{
			int wall = WallBody();
			if (wall >= 0)
			{
				var w = Main.npc[wall];
				cx = (int)(w.Center.X / 16f); cy = (int)(w.Center.Y / 16f);
				dist = System.Math.Abs(cx - (int)(p.Center.X / 16f))
					 + System.Math.Abs(cy - (int)(p.Center.Y / 16f));
				return wall;
			}
			int n = Pick(p, weapon, false, out cx, out cy, out dist);
			return n >= 0 ? n : Pick(p, weapon, true, out cx, out cy, out dist);
		}

		// bossPass=false 只看小怪(有射程限制);true 只看 boss(不限射程,它会飞远再冲回来)
		static int Pick(Player p, Item weapon, bool bossPass, out int cx, out int cy, out int dist)
		{
			cx = cy = 0; dist = 0;
			int best = -1;
			float bestScore = float.MinValue;
			int pcx = (int)(p.Center.X / 16f), pcy = (int)(p.Center.Y / 16f);
			// 先打魔焰眼
			// 考虑到机甲混战。
			bool twinLock = bossPass && Alive(Terraria.ID.NPCID.Spazmatism) && OnlyTwins();
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!Hostile(npc)) continue;
				if (!FightCoordinator.CanHitTarget(p, weapon, npc.Center)) continue;
				// 毁灭者只有头带 boss 标志,身体算小怪就被 30 格射程滤掉
				if ((npc.boss || DestroyerSegment(npc.type)) != bossPass) continue;
				// 毁灭者打最近的体节
				if (npc.type == Terraria.ID.NPCID.TheDestroyer) continue;
				if (twinLock && npc.type != Terraria.ID.NPCID.Spazmatism) continue;
				if (DodgeOnlyPart(npc.type)) continue;
				if (npc.type == Terraria.ID.NPCID.SkeletronHand && !Main.expertMode && Alive(Terraria.ID.NPCID.SkeletronHead)) continue;
				int ncx = (int)(npc.Center.X / 16f), ncy = (int)(npc.Center.Y / 16f);
				int d = System.Math.Abs(ncx - pcx) + System.Math.Abs(ncy - pcy);
				// boss 的部件不限射程
				bool part = BossPart(npc.type);
				if (!bossPass && !part && d > ThreatScan.RangeCells) continue;
				// boss 之间只比远近
				float sc = bossPass ? -d + (i == _target ? StickCells : 0) : ThreatScan.Score(p, npc, d);
				if (sc <= bestScore) continue;
				bestScore = sc; best = i; cx = ncx; cy = ncy; dist = d;
			}
			return best;
		}

		public static bool Alive(int type)
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i] != null && Main.npc[i].active && Main.npc[i].type == type) return true;
			return false;
		}

		// 场上的 boss 是不是只有双子这一场。别的机械王在场时不能再锁魔焰眼
		// 【毁灭者的身体和尾巴没有 boss 标志】,漏掉就等于没看见它在场
		static bool OnlyTwins()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var n = Main.npc[i];
				if (n == null || !n.active || n.friendly) continue;
				if (n.type == Terraria.ID.NPCID.TheDestroyer
				 || n.type == Terraria.ID.NPCID.TheDestroyerBody
				 || n.type == Terraria.ID.NPCID.TheDestroyerTail
				 || n.type == Terraria.ID.NPCID.SkeletronPrime) return false;
				if (n.boss && n.type != Terraria.ID.NPCID.Spazmatism
				 && n.type != Terraria.ID.NPCID.Retinazer) return false;
			}
			return true;
		}

		internal static bool BossOnField()
		{
			for (int i = 0; i < Main.maxNPCs; i++)
				if (Main.npc[i] != null && Main.npc[i].active && Main.npc[i].boss) return true;
			return false;
		}

		static NPC RecentContactThreat(Player player)
		{
			var damage = AgentTools.LastDamage;
			var attacker = damage?["attacker"];
			if (attacker?["via"]?.ToString() != "contact"
				|| (long)Main.GameUpdateCount - (damage["tick"]?.GetValue<long>() ?? -1000) > 40)
				return null;
			int index = attacker["npc_index"]?.GetValue<int>() ?? -1;
			if (index < 0 || index >= Main.maxNPCs) return null;
			var npc = Main.npc[index];
			if (!Hostile(npc) || npc.boss || BossPart(npc.type) || DodgeOnlyPart(npc.type)
				|| npc.type != attacker["npc_type"]?.GetValue<int>()
				|| Microsoft.Xna.Framework.Vector2.DistanceSquared(npc.Center, player.Center) > 64 * 64
				|| !CombatLoadout.CanUse(player, player.HeldItem)
				|| !FightCoordinator.CanHitTarget(player, player.HeldItem, npc.Center))
				return null;
			return npc;
		}

		static NPC ImminentContactThreat(Player player)
		{
			if (!CombatLoadout.CanUse(player, player.HeldItem)) return null;
			NPC best = null;
			int earliest = 12;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!Hostile(npc) || npc.damage <= 0 || npc.boss || BossPart(npc.type) || DestroyerSegment(npc.type)
					|| DodgeOnlyPart(npc.type) || !FightCoordinator.TempleTargetAllowed(player, npc)) continue;
				var offset = npc.Center - player.Center;
				if (offset.LengthSquared() > 128 * 128) continue;
				var velocity = npc.velocity - player.velocity;
				for (int frame = 0; frame < earliest; frame++)
				{
					var relative = offset + velocity * frame;
					if (System.Math.Abs(relative.X) > (player.width + npc.width) * .5f
						|| System.Math.Abs(relative.Y) > (player.height + npc.height) * .5f) continue;
					if (FightCoordinator.CanHitTarget(player, player.HeldItem, npc.Center))
					{ best = npc; earliest = frame; }
					break;
				}
			}
			return best;
		}

		static NPC ApproachingContactThreat(Player player)
		{
			Item weapon = player.HeldItem;
			if (!CombatLoadout.CanUse(player, weapon) || player.itemAnimation != 0) return null;
			NPC best = null;
			float bestDistance = 144f * 144f;
			for (int i = 0; i < Main.maxNPCs; i++)
			{
				var npc = Main.npc[i];
				if (!Hostile(npc) || npc.damage <= 0 || npc.boss || BossPart(npc.type) ||
					DestroyerSegment(npc.type) || DodgeOnlyPart(npc.type)) continue;
				var offset = npc.Center - player.Center;
				float distance = offset.LengthSquared();
				if (distance >= bestDistance || Microsoft.Xna.Framework.Vector2.Dot(offset, npc.velocity - player.velocity) >= 0
					|| !FightCoordinator.TempleTargetAllowed(player, npc)
					|| !FightCoordinator.CanHitTarget(player, weapon, Aim(player, npc, weapon))) continue;
				best = npc;
				bestDistance = distance;
			}
			return best;
		}

		public static void Tick() => Tick(BossOnField());

		internal static bool Tick(bool bossFight)
		{
			bool ownsUse = TickAttack(bossFight);
			var p = Main.LocalPlayer;
			if (bossFight && p != null && p.active && !p.dead)
			{
				string state = !Enabled || !AgentPermissions.Attack ? "attack disabled" : Manual.On ? "manual"
					: ownsUse && _target >= 0 ? (p.controlUseItem ? "nearby attack" : "nearby release") : Last;
				if (BotState.BossInput != state)
				{
					BotState.BossInput = state;
					DiagLog.Write($"[boss_input] actor={p.whoAmI} state={state} weapon={p.HeldItem.type} animation={p.itemAnimation} time={p.itemTime} release={p.releaseUseItem} ownsUse={ownsUse} hook={p.controlHook} use={p.controlUseItem} tile={p.controlUseTile} lock={AxisLock.Held(Ax.Use)}");
				}
			}
			else BotState.BossInput = null;
			return ownsUse;
		}

		static bool TickAttack(bool bossFight)
		{
			AimTarget = null;
			if (!Enabled || !AgentPermissions.Attack) { Release(); return false; }
			var p = Main.LocalPlayer;
			if (p == null || !p.active || p.dead || Manual.On) { Release(); return false; }
			if (FightCoordinator.HoldingFallProtection(p)) { Last = "fall protection"; return false; }
			if (bossFight && (!Main.playerInventory || NativeAgent.Processing)
				&& (p.statLife < p.statLifeMax2 * 0.5f || p.lavaWet)) p.QuickHeal();
			if (bossFight)
			{
				if (p.controlHook || p.controlUseItem || p.controlUseTile || !AxisLock.Take(Owner, Ax.Use))
				{
					Release();
					Last = "item input in use";
					return false;
				}
				try { ApplyAttack(p, bossFight, out bool ownsUse); return ownsUse; }
				finally { AxisLock.Release(Owner); }
			}
			ApplyAttack(p, bossFight, out _);
			return false;
		}

		static void ApplyAttack(Player p, bool bossFight, out bool bossOwnsUse)
		{
			bossOwnsUse = bossFight;
			var contactThreat = bossFight ? RecentContactThreat(p) ?? ImminentContactThreat(p) ?? ApproachingContactThreat(p) : null;
			if (bossFight && (contactThreat == null || Dodge.WeaponPending))
			{
				_target = -1;
				if (Dodge.TryAttackBoss(p, out var bossAim))
				{
					AimTarget = bossAim;
					Last = Dodge.AttackState;
					return;
				}
				Last = Dodge.AttackState;
				bossOwnsUse = Last is not ("attack paused" or "no usable boss weapon");
				if (Last != "no firing solution" || p.HeldItem.shoot <= ProjectileID.None) return;
			}
			else if (!bossFight) Dodge.EndBossAttack(p);

			int slot = bossFight ? p.selectedItem : CombatLoadout.Select(p);
			if (slot < 0) { Last = "no weapon"; Release(); return; }
			int tcx, tcy, dist;
			int n;
			if (contactThreat != null)
			{
				n = contactThreat.whoAmI;
				tcx = (int)(contactThreat.Center.X / 16f); tcy = (int)(contactThreat.Center.Y / 16f);
				dist = (int)(Microsoft.Xna.Framework.Vector2.Distance(p.Center, contactThreat.Center) / 16f);
			}
			else n = bossFight ? Pick(p, p.inventory[slot], false, out tcx, out tcy, out dist)
				: Worst(p, p.inventory[slot], out tcx, out tcy, out dist);
			if (n < 0) { if (!bossFight) Last = "no enemies"; _target = -1; Release(); return; }

			_call = new CombatCall { Act = CombatAct.Fight, InterruptWork = bossFight, Confidence = 1f,
				Why = contactThreat != null ? "nearby contact attacker" : bossFight ? "clear nearby threat while boss shot is blocked" : "enemy in range" };
			string sig = "fight|" + n;
			if (sig != _lastSig)
			{
				_lastSig = sig;
				JevLog.Add(new JevLog.Entry
				{
					Ms = _clock.ElapsedMilliseconds,
					Site = "combat",
					State = Facts(p, tcx, tcy, dist),
					Pick = "Fight(" + Main.npc[n].TypeName + ")",
					Confidence = 1f,
					Why = _call.Why,
				});
			}
			_target = n;

			if (WorkBusy && !_call.InterruptWork) { Last = "placing, hold fire"; NoFire("在放置"); Release(); return; }
			if (!bossFight && !AxisLock.Take(Owner, Ax.Use, () => Enabled))
			{
				Last = "item input in use";
				return;
			}
			slot = CombatLoadout.ReadySlot(p, slot);
			if (slot < 0) { Last = "waiting for a hotbar slot"; Release(); return; }
			_noFire = "";

			// 【自己按键,不走 ItemUseCoordinator】。那套是为挖和放做的:会把光标吸附到附近的 tile、
			// 按挖掘距离判够不着。武器要的只是"对着这个坐标一直挥",怪那格通常是空气
			p.selectedItem = slot;
			Main.SmartCursorWanted_Mouse = false;
			var aim = Aim(p, Main.npc[n], p.inventory[slot]);
			AimTarget = aim;
			Cursor.AimPx(aim.X, aim.Y);
			if (DiagLog.Trace && bossFight && p.HeldItem.shoot == ProjectileID.ThornChakram && p.itemAnimation == 0)
				DiagLog.Trc($"[contact-shot] target={n} type={Main.npc[n].type} owned={p.ownedProjectileCounts[ProjectileID.ThornChakram]} "
					+ $"release={p.releaseUseItem} delay={p.delayUseItem} time={p.itemTime} aim={aim}");
			// 【看 itemAnimation 不看 itemTime】。itemTime 是整个使用周期(星怒要等星星落完),
			// 拿它当条件就是挥一下等一轮。动画结束就能再挥,这才是连挥
			p.controlUseItem = JevariaCombat.ProjectileAim.WantsUseInput(p, p.HeldItem);
			// 【比的是上次记过的目标,不是 _target】。_target 在上面已经改成 n 了,拿它比永远相等
			if (_loggedTarget != n || !_swinging)
			{
				_swinging = true;
				_loggedTarget = n;
				DiagLog.Write($"[combat] 挥 {Main.npc[n].TypeName} ({tcx},{tcy}) {dist}格 血{p.statLife}/{p.statLifeMax} weapon={p.inventory[slot].type} slot={slot} nav={RecedingNav.Active}");
			}
			Last = $"hitting {Main.npc[n].TypeName} at {dist}";
			if (!bossFight) AxisLock.Release(Owner);
		}

		internal static Microsoft.Xna.Framework.Vector2 Aim(Player p, NPC npc, Item weapon)
		{
			if (!UseLead || Terraria.ID.ContentSamples.ProjectilesByType.TryGetValue(weapon.shoot, out var projectile)
				&& projectile.aiStyle is Terraria.ID.ProjAIStyleID.ShortSword or Terraria.ID.ProjAIStyleID.Spear)
				return npc.Center;
			return Lead(p, npc, ShotSpeed(p, weapon));
		}

		static float ShotSpeed(Player p, Item weapon)
		{
			int type = weapon.shoot;
			float speed = weapon.shootSpeed;
			if (weapon.useAmmo != Terraria.ID.AmmoID.None &&
				!p.PickAmmo(weapon, out type, out speed, out _, out _, out _, true)) return 0f;
			if (Terraria.ID.ContentSamples.ProjectilesByType.TryGetValue(type, out Projectile projectile))
				speed *= projectile.extraUpdates + 1;
			return speed;
		}

		// 提前量。每帧瞄 boss 当前位置的话,子弹飞过去时它早走了 -- 快 boss 全空。
		// 解 |d + v*t| = s*t 取最小正根,追不上就退回当前位置
		static Microsoft.Xna.Framework.Vector2 Lead(Player p, NPC npc, float shootSpeed)
		{
			var d = npc.Center - p.Center;
			if (shootSpeed <= 0.01f) return npc.Center;
			// 【别减玩家速度】。出膛点在发射那一帧就定死了(Player.cs:7161 取当时的中心),
			// 之后子弹独立飞,射手动不动都一样 -- 减过一次,起飞时反而全空
			var v = npc.velocity;
			float a = Microsoft.Xna.Framework.Vector2.Dot(v, v) - shootSpeed * shootSpeed;
			float b = 2f * Microsoft.Xna.Framework.Vector2.Dot(d, v);
			float c = Microsoft.Xna.Framework.Vector2.Dot(d, d);
			float t;
			// a==0 是 boss 速度正好等于子弹速度,二次项没了,退化成一次方程
			if (System.MathF.Abs(a) < 0.0001f)
			{
				if (System.MathF.Abs(b) < 0.0001f) return npc.Center;
				t = -c / b;
			}
			else
			{
				float disc = b * b - 4f * a * c;
				// 判别式为负 = 追不上。boss 比子弹快而且在跑
				if (disc < 0f) return npc.Center;
				float sq = System.MathF.Sqrt(disc);
				float t1 = (-b - sq) / (2f * a), t2 = (-b + sq) / (2f * a);
				t = System.MathF.Min(t1 > 0f ? t1 : float.MaxValue, t2 > 0f ? t2 : float.MaxValue);
				if (t == float.MaxValue) return npc.Center;
			}
			// 【封顶】。t 很大时那点全是外推误差,boss 早拐弯了
			if (t > MaxLeadFrames) t = MaxLeadFrames;
			return npc.Center + v * t;
		}

		static string Facts(Player p, int tcx, int tcy, int dist)
			=> "{\"hp\":" + p.statLife + ",\"hp_max\":" + p.statLifeMax
			 + ",\"player_cell\":[" + (int)(p.Center.X / 16f) + "," + (int)(p.Center.Y / 16f) + "]"
			 + ",\"work_busy\":" + (WorkBusy ? "true" : "false")
			 + ",\"distance_to_the_one_i_would_attack\":" + dist
			 + ",\"enemies\":" + ThreatScan.Json(p, (int)(p.Center.X / 16f), (int)(p.Center.Y / 16f))
			 + "}";

		public static void Release()
		{
			AimTarget = null;
			if (_target < 0 && !AxisLock.Has(Owner, Ax.Use)) return;
			_target = -1; _swinging = false;
			AxisLock.Release(Owner);
		}

		public static void Stop() { Release(); _lastSig = ""; Last = "stopped"; }
	}
}
