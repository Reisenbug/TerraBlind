using System;
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using ReLogic.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Map;

namespace TerraBlind;

public static class TerrainMap
{
    public static JsonObject Read(JsonObject args) => ReadAsync(args).GetAwaiter().GetResult();

    internal static Task<JsonObject> ReadAsync(JsonObject args)
    {
        int Number(string key, int fallback) => args[key]?.GetValue<int>() ?? fallback;
        var player = Main.LocalPlayer;
        int width = Number("width", 120), height = Number("height", 80), scale = 6;
        string format = args["format"]?.GetValue<string>() ?? "image";
        int min = format == "grid" ? 1 : 20;
        if (width < min || width > 200 || height < min || height > 160)
            throw new ArgumentException($"地图宽度{min}..200格，高度{min}..160格。");
        int cx = Number("x", (int)(player.Center.X / 16)), cy = Number("y", (int)(player.Center.Y / 16));
        if (!WorldGen.InWorld(cx, cy, 1)) throw new ArgumentException("地图中心须在世界内。");
        int left = Math.Clamp(cx - width / 2, 1, Main.maxTilesX - width - 1);
        int top = Math.Clamp(cy - height / 2, 1, Main.maxTilesY - height - 1);
        if (format == "grid") return Task.FromResult(ReadGrid(player, left, top, width, height));
        if (format != "image") throw new ArgumentException("format须为image或grid。");
        const int margin = 54, header = 48, footer = 46;
        int imageWidth = width * scale + margin + 12, imageHeight = height * scale + header + footer;
        var device = Main.instance.GraphicsDevice;
        var previous = device.GetRenderTargets();
        var viewport = device.Viewport;
        var legend = new Dictionary<int, (string Name, Color Color, int Cells)>();
        var markers = new JsonArray();
        using var texture = new RenderTarget2D(device, imageWidth, imageHeight, false, SurfaceFormat.Color, DepthFormat.None);
        using var batch = new SpriteBatch(device);
        try
        {
            device.SetRenderTarget(texture);
            device.Clear(new Color(8, 12, 18));
            void Begin() => batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp, DepthStencilState.None, RasterizerState.CullNone);
            Begin();
            int boxes = 0;
            void Box(Rectangle rect, Color color)
            {
                if (boxes == 2048)
                {
                    batch.End();
                    Begin();
                    boxes = 0;
                }
                batch.Draw(TextureAssets.MagicPixel.Value, rect, color);
                boxes++;
            }
            void Text(string value, int x, int y, Color color, float size = .7f)
                => batch.DrawString(FontAssets.MouseText.Value, value, new Vector2(x, y), color, 0, Vector2.Zero, size, SpriteEffects.None, 0);
            void Outline(Rectangle r, Color color)
            {
                Box(new Rectangle(r.X, r.Y, r.Width, 1), color); Box(new Rectangle(r.X, r.Bottom - 1, r.Width, 1), color);
                Box(new Rectangle(r.X, r.Y, 1, r.Height), color); Box(new Rectangle(r.Right - 1, r.Y, 1, r.Height), color);
            }
            Text($"LIVE TERRAIN   tile x={left}..{left + width - 1}   y={top}..{top + height - 1}", 10, 5, Color.White);
            Text("P=player  bright=solid  dark=wall  orange=falling  red=trap", 10, imageHeight - 39, Color.White, .6f);
            Text("Blue=water  red=lava  gold=honey  violet=shimmer  grid=10 tiles", 10, imageHeight - 21, Color.LightGray, .6f);
            batch.End();
            Begin();
            for (int y = top; y < top + height; y++)
            for (int x = left; x < left + width; x++)
            {
                var tile = Main.tile[x, y];
                var map = MapHelper.CreateMapTile(x, y, 255); map.Color = 0;
                var raw = MapHelper.GetMapTileXnaColor(ref map);
                bool foreground = tile.HasUnactuatedTile;
                bool solid = foreground && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];
                Color color = foreground ? solid ? raw : Color.Lerp(raw, new Color(12, 20, 30), .4f)
                    : tile.WallType > 0 ? Color.Lerp(raw, new Color(12, 20, 30), .8f) : new Color(9, 15, 22);
                if (tile.LiquidAmount > 0 && !solid)
                    color = tile.LiquidType switch { LiquidID.Lava => new Color(240, 60, 25), LiquidID.Honey => new Color(218, 158, 25),
                        LiquidID.Shimmer => new Color(170, 85, 225), _ => new Color(30, 110, 195) };
                var rect = new Rectangle(margin + (x - left) * scale, header + (y - top) * scale, scale, scale);
                Box(rect, color);
                if (foreground && Main.tileSolidTop[tile.TileType]) Box(new Rectangle(rect.X, rect.Y, scale, 2), raw);
                if (foreground && TileID.Sets.Falling[tile.TileType]) Outline(rect, Color.Orange);
                if (foreground && (TileID.Sets.TouchDamageImmediate[tile.TileType] > 0
                    || tile.TileType is TileID.PressurePlates or TileID.Traps or TileID.Boulder or TileID.Explosives))
                    Outline(rect, Color.Red);
                if (foreground)
                {
                    int type = tile.TileType;
                    if (!legend.TryGetValue(type, out var old))
                    {
                        old.Name = Lang.GetMapObjectName(map.Type);
                        if (string.IsNullOrWhiteSpace(old.Name)) old.Name = TileID.Search.GetName(type);
                    }
                    legend[type] = (old.Name, raw, old.Cells + 1);
                }
            }
            for (int x = left + (10 - left % 10) % 10; x < left + width; x += 10)
            {
                int px = margin + (x - left) * scale;
                Box(new Rectangle(px, header, 1, height * scale), Color.White * .12f);
                Text(x.ToString(), px - 12, header - 23, Color.LightGray, .65f);
            }
            for (int y = top + (10 - top % 10) % 10; y < top + height; y += 10)
            {
                int py = header + (y - top) * scale;
                Box(new Rectangle(margin, py, width * scale, 1), Color.White * .12f);
                Text(y.ToString(), 7, py - 7, Color.LightGray, .65f);
            }
            if (args["marks"] is JsonArray marks)
            {
                if (marks.Count > 20) throw new ArgumentException("每张地图最多20个标记。");
                foreach (var marker in marks)
                {
                    int x = marker["x"].GetValue<int>(), y = marker["y"].GetValue<int>();
                    string label = marker["label"].GetValue<string>();
                    if (label.Length is < 1 or > 8 || label.Any(c => !char.IsAsciiLetterOrDigit(c)))
                        throw new ArgumentException("标记label使用1..8个英文字母或数字。");
                    bool visible = x >= left && x < left + width && y >= top && y < top + height;
                    markers.Add(new JsonObject { ["label"] = label, ["x"] = x, ["y"] = y, ["visible"] = visible });
                    if (!visible) continue;
                    int px = margin + (x - left) * scale, py = header + (y - top) * scale;
                    Outline(new Rectangle(px - 2, py - 2, scale + 4, scale + 4), Color.Cyan);
                    Text(label, px + scale, py - 12, Color.Cyan);
                }
            }
            var body = new Rectangle(margin + (int)((player.position.X / 16 - left) * scale),
                header + (int)((player.position.Y / 16 - top) * scale),
                (int)Math.Ceiling(player.width / 16f * scale), (int)Math.Ceiling(player.height / 16f * scale));
            if (body.Intersects(new Rectangle(margin, header, width * scale, height * scale)))
            { Outline(body, Color.White); Text("P", body.Right + 2, body.Top - 10, Color.White, .7f); }
            batch.End();
            string directory = Path.Combine(Main.SavePath, "TerraBlindAgent", "maps");
            uint tick = Main.GameUpdateCount;
            var result = new JsonObject { ["ok"] = true, ["tick"] = tick,
                ["bounds"] = new JsonObject { ["x"] = left, ["y"] = top, ["width"] = width, ["height"] = height },
                ["pixel_origin"] = new JsonArray(margin, header), ["pixels_per_tile"] = scale, ["grid_tiles"] = 10,
                ["coordinate_rule"] = "世界格x=bounds.x+(图片像素x-pixel_origin[0])/pixels_per_tile；y同理，向下增大。",
                ["source"] = "当前真实方块，原版小地图配色，固定亮度；明亮前景与暗色背景墙分开显示。",
                ["player"] = new JsonObject { ["x"] = player.Center.X / 16, ["y"] = player.Center.Y / 16,
                    ["width_tiles"] = player.width / 16f, ["height_tiles"] = player.height / 16f },
                ["marks"] = markers,
                ["foreground_legend"] = new JsonArray(legend.OrderByDescending(p => p.Value.Cells).Take(16).Select(p => (JsonNode)new JsonObject
                    { ["tile_type"] = p.Key, ["name"] = p.Value.Name, ["tile_cells"] = p.Value.Cells,
                        ["rgb"] = new JsonArray((int)p.Value.Color.R, (int)p.Value.Color.G, (int)p.Value.Color.B) }).ToArray()),
                ["detail"] = "用于布局和粗略地形判断。精确施工、碰撞和危险确认使用原始方块查询与实际执行结果。" };
            int count = imageWidth * imageHeight;
            var pixels = ArrayPool<Color>.Shared.Rent(count);
            try { texture.GetData(pixels, 0, count); }
            catch { ArrayPool<Color>.Shared.Return(pixels); throw; }
            return Task.Run(() =>
            {
                using var stream = new MemoryStream();
                var pin = GCHandle.Alloc(pixels, GCHandleType.Pinned);
                try { FNA3D.WritePNGStream(stream, imageWidth, imageHeight, imageWidth, imageHeight, pin.AddrOfPinnedObject()); }
                finally { pin.Free(); ArrayPool<Color>.Shared.Return(pixels); }
                byte[] png = stream.ToArray();
                string id = AgentImages.Register(png);
                Directory.CreateDirectory(directory);
                string path = Path.Combine(directory, $"map-{tick}-{id}.png");
                File.WriteAllBytes(path, png);
                result["image_id"] = id;
                result["image_path"] = path;
                return result;
            });
        }
        finally { device.SetRenderTargets(previous); device.Viewport = viewport; }
    }

    static JsonObject ReadGrid(Player player, int left, int top, int width, int height)
    {
        var rows = new JsonArray();
        var row = new StringBuilder(width);
        var objects = new Dictionary<int, char>();
        var actors = new JsonArray();
        var area = new Rectangle(left * 16, top * 16, width * 16, height * 16);
        void AddActor(string kind, Entity actor)
        {
            var box = actor.Hitbox;
            if (!area.Intersects(box)) return;
            actors.Add(new JsonObject { ["kind"] = kind, ["id"] = actor.whoAmI,
                ["left"] = box.Left / 16, ["top"] = box.Top / 16,
                ["right"] = (box.Right - 1) / 16, ["bottom"] = (box.Bottom - 1) / 16 });
        }
        foreach (var p in Main.ActivePlayers)
            if (!p.dead && !p.ghost) AddActor(p == player ? "self" : "player", p);
        foreach (var npc in Main.ActiveNPCs) AddActor("npc", npc);
        var legend = new JsonObject { ["."] = "open", ["#"] = "solid", ["_"] = "half block",
            ["1–4"] = "Terraria slope values", ["="] = "platform", ["F"] = "falling block", ["!"] = "trap or contact hazard",
            ["~"] = "water", ["H"] = "honey", ["L"] = "lava", ["S"] = "shimmer" };
        for (int y = top; y < top + height; y++)
        {
            row.Clear();
            for (int x = left; x < left + width; x++)
            {
                Tile tile = Main.tile[x, y];
                int type = tile.TileType;
                bool active = tile.HasUnactuatedTile;
                char cell;
                if (active && (TileID.Sets.TouchDamageImmediate[type] > 0
                    || type is TileID.PressurePlates or TileID.Traps or TileID.Boulder or TileID.Explosives)) cell = '!';
                else if (active && Main.tileSolid[type] && !Main.tileSolidTop[type])
                    cell = TileID.Sets.Falling[type] ? 'F' : tile.IsHalfBlock ? '_' : tile.Slope == SlopeType.Solid ? '#' : (char)('0' + (int)tile.Slope);
                else if (tile.LiquidAmount > 0)
                    cell = tile.LiquidType switch { LiquidID.Lava => 'L', LiquidID.Honey => 'H', LiquidID.Shimmer => 'S', _ => '~' };
                else if (active && Main.tileSolidTop[type]) cell = '=';
                else if (active && PlaceSpot.Blocks(x, y))
                {
                    if (!objects.TryGetValue(type, out cell))
                    {
                        cell = objects.Count < 26 ? (char)('a' + objects.Count) : '?';
                        objects[type] = cell;
                        legend[cell.ToString()] = cell == '?' ? "other occupied" : $"{TileID.Search.GetName(type)} ({type})";
                    }
                }
                else cell = '.';
                row.Append(cell);
            }
            rows.Add(row.ToString());
        }
        return new JsonObject { ["ok"] = true, ["format"] = "grid", ["tick"] = Main.GameUpdateCount,
            ["bounds"] = new JsonObject { ["x"] = left, ["y"] = top, ["width"] = width, ["height"] = height },
            ["player"] = new JsonObject { ["x"] = player.Center.X / 16, ["y"] = player.Center.Y / 16,
                ["width_tiles"] = player.width / 16f, ["height_tiles"] = player.height / 16f },
            ["rows"] = rows, ["legend"] = legend, ["solid_placement_blockers_inclusive_tiles"] = actors,
            ["detail"] = "rows[dy][dx] at (bounds.x+dx,bounds.y+dy). Lowercase and ? are passable but occupied for placement. Read this grid's legend. Inspect exact cells before editing." };
    }
}
