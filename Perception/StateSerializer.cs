using System.Globalization;
using System.Text;

namespace TerraBlind
{
	public static class StateSerializer
	{
		internal static string PlayerToJson(PlayerSnapshot player)
		{
			if (player == null) return "null";
			var sb = new StringBuilder(256);
			AppendPlayer(sb, player);
			return sb.ToString();
		}

		private static void AppendPlayer(StringBuilder sb, PlayerSnapshot player)
		{
			sb.Append('{');
			sb.Append("\"hp\":").Append(player.Hp).Append(',');
			sb.Append("\"max_hp\":").Append(player.MaxHp).Append(',');
			sb.Append("\"mana\":").Append(player.Mana).Append(',');
			sb.Append("\"max_mana\":").Append(player.MaxMana).Append(',');
			sb.Append("\"pos\":{\"x\":").Append(F(player.PosX)).Append(",\"y\":").Append(F(player.PosY)).Append("},");
			sb.Append("\"vel\":{\"x\":").Append(F(player.VelX)).Append(",\"y\":").Append(F(player.VelY)).Append("},");
			sb.Append("\"width\":").Append(F(player.Width)).Append(',');
			sb.Append("\"height\":").Append(F(player.Height)).Append(',');
			sb.Append("\"direction\":\"").Append(EscapeStr(player.Direction)).Append("\",");
			sb.Append("\"on_ground\":").Append(B(player.OnGround)).Append(',');
			sb.Append("\"in_liquid\":").Append(B(player.InLiquid)).Append(',');
			sb.Append("\"biome\":\"").Append(EscapeStr(player.Biome)).Append("\",");
			sb.Append("\"defense\":").Append(player.Defense).Append(',');
			sb.Append("\"minion_slots\":").Append(player.MinionSlots).Append(',');
			sb.Append("\"max_minion_slots\":").Append(player.MaxMinionSlots).Append(',');
			sb.Append("\"coins\":").Append(player.Coins);
			sb.Append('}');
		}

		public static string ToJson(Snapshot s)
		{
			var sb = new StringBuilder(1024);
			if (s == null)
			{
				sb.Append("{\"tick\":0,\"player\":null,\"equipment\":null,\"buffs\":[]}");
				return sb.ToString();
			}

			sb.Append('{');
			sb.Append("\"tick\":").Append(s.Tick).Append(',');
			sb.Append("\"walk_to_edge_done\":").Append(B(s.WalkToEdgeDone)).Append(',');

			sb.Append("\"player\":");
			AppendPlayer(sb, s.Player);
			sb.Append(',');

			var w = s.World;
			sb.Append("\"world\":{");
			sb.Append("\"day\":").Append(B(w.DayTime)).Append(',');
			sb.Append("\"clock\":\"").Append(EscapeStr(w.Clock)).Append("\",");
			sb.Append("\"raining\":").Append(B(w.Raining)).Append(',');
			sb.Append("\"rain_intensity\":").Append(F(w.RainIntensity)).Append(',');
			sb.Append("\"sandstorm\":").Append(B(w.Sandstorm)).Append(',');
			sb.Append("\"hardmode\":").Append(B(w.Hardmode)).Append(',');
			sb.Append("\"blood_moon\":").Append(B(w.BloodMoon)).Append(',');
			sb.Append("\"eclipse\":").Append(B(w.Eclipse)).Append(',');
			sb.Append("\"active_event\":\"").Append(EscapeStr(w.ActiveEvent)).Append("\",");
			sb.Append("\"downed\":{");
			sb.Append("\"eye_of_cthulhu\":").Append(B(w.DownedEyeOfCthulhu)).Append(',');
			sb.Append("\"evil_boss\":").Append(B(w.DownedEvilBoss)).Append(',');
			sb.Append("\"skeletron\":").Append(B(w.DownedSkeletron)).Append(',');
			sb.Append("\"wall_of_flesh\":").Append(B(w.DownedWallOfFlesh));
			sb.Append("}},");

			sb.Append("\"equipment\":{");
			sb.Append("\"selected_slot\":").Append(s.Equipment.SelectedSlot).Append(',');
			sb.Append("\"inventory_open\":").Append(B(s.Equipment.InventoryOpen)).Append(',');
			sb.Append("\"chest_open\":").Append(B(s.Equipment.ChestOpen)).Append(',');
			sb.Append("\"last_interact\":\"").Append(HttpServerSystem.LastInteract).Append("\",");
			sb.Append("\"smart_cursor\":").Append(B(s.Equipment.SmartCursor)).Append(',');
			sb.Append("\"held_item\":");
			AppendSlot(sb, s.Equipment.HeldItem);
			sb.Append(',');
			// ONE "items" array of NON-EMPTY slots only (hotbar 0-9, backpack 10-49). Empty slots are the bulk of a
			// snapshot (40 mostly-air backpack rows) and pure token waste, omit them. Each item carries its absolute
			// "slot" so the agent copies it verbatim into use_item instead of counting/offsetting.
			sb.Append("\"items\":[");
			bool first = true;
			for (int i = 0; i < s.Equipment.Hotbar.Length; i++)
				AppendSlotIfPresent(sb, s.Equipment.Hotbar[i], i, ref first);
			for (int i = 0; i < s.Equipment.Inventory.Length; i++)
				AppendSlotIfPresent(sb, s.Equipment.Inventory[i], i + 10, ref first);
			sb.Append(']');
			sb.Append("},");

			sb.Append("\"camera\":{");
			sb.Append("\"screen_pos\":{\"x\":").Append(F(s.Camera.ScreenPosX)).Append(",\"y\":").Append(F(s.Camera.ScreenPosY)).Append("},");
			sb.Append("\"screen_size\":{\"w\":").Append(s.Camera.ScreenWidth).Append(",\"h\":").Append(s.Camera.ScreenHeight).Append("},");
			sb.Append("\"zoom\":").Append(F(s.Camera.Zoom));
			sb.Append("},");

			var mv = s.Movement;
			sb.Append("\"movement\":{");
			sb.Append("\"jump_speed\":").Append(F(mv.JumpSpeed)).Append(',');
			sb.Append("\"jump_height\":").Append(mv.JumpHeight).Append(',');
			sb.Append("\"gravity\":").Append(F(mv.Gravity)).Append(',');
			sb.Append("\"max_run_speed\":").Append(F(mv.MaxRunSpeed)).Append(',');
			sb.Append("\"acc_run_speed\":").Append(F(mv.AccRunSpeed)).Append(',');
			sb.Append("\"wing_time_max\":").Append(mv.WingTimeMax).Append(',');
			sb.Append("\"no_fall_dmg\":").Append(B(mv.NoFallDmg)).Append(',');
			sb.Append("\"lava_immune\":").Append(B(mv.LavaImmune)).Append(',');
			sb.Append("\"lava_time\":").Append(mv.LavaTime).Append(',');
			sb.Append("\"extra_jumps\":").Append(mv.ExtraJumps);
			sb.Append("},");

			sb.Append("\"buffs\":[");
			for (int i = 0; i < s.Buffs.Length; i++)
			{
				if (i > 0) sb.Append(',');
				var b = s.Buffs[i];
				sb.Append("{\"id\":").Append(b.Id);
				sb.Append(",\"name\":\"").Append(EscapeStr(b.Name)).Append("\"");
				sb.Append(",\"time_left\":").Append(F(b.TimeLeft));
				sb.Append('}');
			}
			sb.Append("],");

			sb.Append("\"enemies\":[");
			for (int i = 0; i < s.Enemies.Length; i++)
			{
				if (i > 0) sb.Append(',');
				var e = s.Enemies[i];
				sb.Append("{\"who\":").Append(e.WhoAmI);
				sb.Append(",\"type\":").Append(e.Type);
				sb.Append(",\"name\":\"").Append(EscapeStr(e.Name)).Append("\"");
				sb.Append(",\"pos\":{\"x\":").Append(F(e.PosX)).Append(",\"y\":").Append(F(e.PosY)).Append("}");
				sb.Append(",\"vel\":{\"x\":").Append(F(e.VelX)).Append(",\"y\":").Append(F(e.VelY)).Append("}");
				sb.Append(",\"w\":").Append(F(e.Width));
				sb.Append(",\"h\":").Append(F(e.Height));
				sb.Append(",\"hp\":").Append(e.Hp);
				sb.Append(",\"max_hp\":").Append(e.MaxHp);
				sb.Append(",\"boss\":").Append(B(e.Boss));
				sb.Append(",\"sx\":").Append(F(e.ScreenX));
				sb.Append(",\"sy\":").Append(F(e.ScreenY));
				sb.Append('}');
			}
			sb.Append("],");

			sb.Append("\"town_npcs\":[");
			for (int i = 0; i < s.TownNpcs.Length; i++)
			{
				if (i > 0) sb.Append(',');
				var n = s.TownNpcs[i];
				sb.Append("{\"who\":").Append(n.WhoAmI);
				sb.Append(",\"type\":").Append(n.Type);
				sb.Append(",\"name\":\"").Append(EscapeStr(n.Name)).Append("\"");
				sb.Append(",\"display_name\":\"").Append(EscapeStr(n.DisplayName)).Append("\"");
				sb.Append(",\"pos\":{\"x\":").Append(F(n.PosX)).Append(",\"y\":").Append(F(n.PosY)).Append("}");
				sb.Append(",\"homeless\":").Append(B(n.Homeless));
				sb.Append('}');
			}
			sb.Append("],");

			if (s.Tiles != null)
			{
				var tw = s.Tiles;
				sb.Append("\"tiles\":{");
				sb.Append("\"origin\":{\"x\":").Append(tw.OriginTileX).Append(",\"y\":").Append(tw.OriginTileY).Append("},");
				sb.Append("\"w\":").Append(tw.Width).Append(",\"h\":").Append(tw.Height).Append(',');
				sb.Append("\"rows\":[");
				for (int r = 0; r < tw.Rows.Length; r++)
				{
					if (r > 0) sb.Append(',');
					sb.Append('[');
					var row = tw.Rows[r];
					for (int c = 0; c < row.Length; c++)
					{
						if (c > 0) sb.Append(',');
						sb.Append('[').Append(row[c].Type).Append(',').Append(row[c].SFlags).Append(',').Append(row[c].Count).Append(']');
					}
					sb.Append(']');
				}
				sb.Append("]},");
			}

			sb.Append("\"objects\":[");
			for (int i = 0; i < s.Objects.Length; i++)
			{
				if (i > 0) sb.Append(',');
				var o = s.Objects[i];
				sb.Append("{\"tx\":").Append(o.TileX);
				sb.Append(",\"ty\":").Append(o.TileY);
				sb.Append(",\"type\":").Append(o.Type);
				sb.Append(",\"name\":\"").Append(EscapeStr(o.Name)).Append("\"");
				sb.Append(",\"pos\":{\"x\":").Append(F(o.PosX)).Append(",\"y\":").Append(F(o.PosY)).Append("}");
				if (o.Height > 0) sb.Append(",\"height\":").Append(o.Height);
				sb.Append('}');
			}
			sb.Append("],");

			sb.Append("\"detected_tiles\":[");
			for (int i = 0; i < s.DetectedTiles.Length; i++)
			{
				if (i > 0) sb.Append(',');
				var dt = s.DetectedTiles[i];
				sb.Append("{\"name\":\"").Append(EscapeStr(dt.Name)).Append("\"");
				sb.Append(",\"tx\":").Append(dt.TileX);
				sb.Append(",\"ty\":").Append(dt.TileY);
				sb.Append(",\"rel_x\":").Append(dt.RelX);
				sb.Append(",\"rel_y\":").Append(dt.RelY);
				sb.Append('}');
			}
			sb.Append("],");

			sb.Append("\"available_recipes\":[");
			for (int i = 0; i < s.AvailableRecipes.Length; i++)
			{
				if (i > 0) sb.Append(',');
				var r = s.AvailableRecipes[i];
				sb.Append("{\"item_id\":").Append(r.ItemId);
				sb.Append(",\"item_name\":\"").Append(EscapeStr(r.ItemName)).Append("\"");
				sb.Append(",\"result_stack\":").Append(r.ResultStack);
				sb.Append(",\"ingredients\":[");
				for (int j = 0; j < r.Ingredients.Length; j++)
				{
					if (j > 0) sb.Append(',');
					sb.Append("{\"name\":\"").Append(EscapeStr(r.Ingredients[j].Name)).Append("\"");
					sb.Append(",\"count\":").Append(r.Ingredients[j].Count).Append('}');
				}
				sb.Append("]}");
			}
			sb.Append("],");

			sb.Append("\"nearby_stations\":[");
			for (int i = 0; i < s.NearbyStations.Length; i++)
			{
				if (i > 0) sb.Append(',');
				sb.Append('"').Append(EscapeStr(s.NearbyStations[i])).Append('"');
			}
			sb.Append("],");

			sb.Append("\"dropped_items\":[");
			for (int i = 0; i < s.DroppedItems.Length; i++)
			{
				if (i > 0) sb.Append(',');
				var d = s.DroppedItems[i];
				sb.Append("{\"who\":").Append(d.WhoAmI);
				sb.Append(",\"type\":").Append(d.Type);
				sb.Append(",\"name\":\"").Append(EscapeStr(d.Name)).Append("\"");
				sb.Append(",\"stack\":").Append(d.Stack);
				sb.Append(",\"pos\":{\"x\":").Append(F(d.PosX)).Append(",\"y\":").Append(F(d.PosY)).Append("}");
				sb.Append('}');
			}
			sb.Append(']');

			sb.Append('}');
			return sb.ToString();
		}

		// emit a slot only if it holds a real item; keeps the comma bookkeeping via `first`.
		private static void AppendSlotIfPresent(StringBuilder sb, HotbarSlot slot, int absSlot, ref bool first)
		{
			if (slot == null || string.IsNullOrEmpty(slot.Name) || slot.Stack <= 0) return;
			if (!first) sb.Append(',');
			first = false;
			AppendSlot(sb, slot, absSlot);
		}

		private static void AppendSlot(StringBuilder sb, HotbarSlot slot, int absSlot = -1)
		{
			if (slot == null)
			{
				sb.Append("{\"slot\":").Append(absSlot).Append(",\"id\":0,\"name\":\"\",\"stack\":0,\"damage\":0,\"pick\":0,\"axe\":0,\"hammer\":0,\"create_tile\":-1,\"consumable\":false,\"category\":\"misc\"}");
				return;
			}
			sb.Append("{\"slot\":").Append(absSlot);
			sb.Append(",\"id\":").Append(slot.Id);
			sb.Append(",\"name\":\"").Append(EscapeStr(slot.Name)).Append("\"");
			sb.Append(",\"stack\":").Append(slot.Stack);
			sb.Append(",\"damage\":").Append(slot.Damage);
			sb.Append(",\"pick\":").Append(slot.Pick);
			sb.Append(",\"axe\":").Append(slot.Axe);
			sb.Append(",\"hammer\":").Append(slot.Hammer);
			sb.Append(",\"create_tile\":").Append(slot.CreateTile);
			sb.Append(",\"consumable\":").Append(B(slot.Consumable));
			sb.Append(",\"category\":\"").Append(EscapeStr(slot.Category)).Append("\"");
			sb.Append('}');
		}

		private static string F(float v)
		{
			return v.ToString("0.###", CultureInfo.InvariantCulture);
		}

		private static string B(bool v)
		{
			return v ? "true" : "false";
		}

		private static string EscapeStr(string s)
		{
			if (string.IsNullOrEmpty(s)) return "";
			var sb = new StringBuilder(s.Length);
			foreach (char c in s)
			{
				switch (c)
				{
					case '"': sb.Append("\\\""); break;
					case '\\': sb.Append("\\\\"); break;
					case '\n': sb.Append("\\n"); break;
					case '\r': sb.Append("\\r"); break;
					case '\t': sb.Append("\\t"); break;
					default:
						if (c < 0x20)
							sb.AppendFormat("\\u{0:x4}", (int)c);
						else
							sb.Append(c);
						break;
				}
			}
			return sb.ToString();
		}
	}
}
