using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.Localization;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class HostedBotChestOverlay : ModSystem
{
    const int SurveyInterval = 30;
    const int ObservationLifetime = 3 * SurveyInterval;
    readonly Dictionary<Point, long> observed = new();
    readonly List<Point> nearby = new();
    Player viewed;
    long nextSurvey;

    public override void OnWorldUnload()
    {
        viewed = null;
        observed.Clear();
        nearby.Clear();
    }

    public override void PostUpdateEverything()
    {
        if (Main.dedServ || Main.gameMenu) return;
        var bot = HostedBot.ViewedPlayer;
        if (bot == null || !bot.active || bot.dead)
        {
            viewed = null;
            observed.Clear();
            nearby.Clear();
            return;
        }
        long now = Main.GameUpdateCount;
        if (bot == viewed && now < nextSurvey) return;
        if (bot != viewed) observed.Clear();
        viewed = bot;
        nextSurvey = now + SurveyInterval;
        Survey(bot, now);
    }

    void Survey(Player bot, long now)
    {
        nearby.Clear();
        foreach (var (point, expires) in observed.ToArray())
            if (now >= expires) observed.Remove(point);

        foreach (var (chest, _) in AgentTools.SurveyChests(bot))
            observed[new Point(chest.x, chest.y)] = now + ObservationLifetime;
        nearby.AddRange(observed.Keys);
        bool ownsTask = NativeAgent.TaskActor == bot;
        foreach (var chest in Main.chest)
        {
            if (chest == null || !WorldGen.InWorld(chest.x, chest.y, 2)
                || observed.ContainsKey(new Point(chest.x, chest.y))) continue;
            if (ownsTask && AgentTools.ControlSession.TargetsChest(chest.x, chest.y)
                || AgentTools.TryGetChestDecision(bot, chest.x, chest.y, out _, out _))
                nearby.Add(new Point(chest.x, chest.y));
        }
    }

    public override void PostDrawTiles()
    {
        if (Main.dedServ || Main.gameMenu || Main.mapFullscreen || viewed == null || viewed.dead
            || viewed != HostedBot.ViewedPlayer || nearby.Count == 0) return;
        var batch = Main.spriteBatch;
        var pixel = TextureAssets.MagicPixel.Value;
        bool ownsTask = NativeAgent.TaskActor == viewed;
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
            DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);
        foreach (var point in nearby)
        {
            if (!Main.tile[point.X, point.Y].HasTile) continue;
            bool going = ownsTask && AgentTools.ControlSession.TargetsChest(point.X, point.Y);
            string choice = AgentTools.TryGetChestDecision(viewed, point.X, point.Y, out var picked, out var reason) ? picked : "pending";
            bool opened = choice == "looted";
            if (!going && choice == "pending" && !observed.ContainsKey(point)) continue;
            var screen = new Vector2(point.X * 16, point.Y * 16) - Main.screenPosition;
            var box = new Rectangle((int)screen.X - 2, (int)screen.Y - 2, 36, 36);
            var color = going || opened || choice == "take" ? new Color(73, 237, 145)
                : choice == "pass" ? new Color(242, 173, 82) : new Color(117, 183, 239);
            batch.Draw(pixel, box, color * .18f);
            batch.Draw(pixel, new Rectangle(box.X, box.Y, box.Width, 2), color);
            batch.Draw(pixel, new Rectangle(box.X, box.Bottom - 2, box.Width, 2), color);
            batch.Draw(pixel, new Rectangle(box.X, box.Y, 2, box.Height), color);
            batch.Draw(pixel, new Rectangle(box.Right - 2, box.Y, 2, box.Height), color);

            var mouse = Main.MouseWorld;
            if (!box.Contains((mouse - Main.screenPosition).ToPoint())) continue;
            bool chinese = Language.ActiveCulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            string detail = (choice, reason) switch
            {
                ("take", "low_cost") => chinese ? "顺路，去开箱" : "On the way, opening",
                ("take", "useful_loot") => chinese ? "可能有用，去开箱" : "Potential upgrade, opening",
                ("pass", "detour_cost") => chinese ? "绕路代价高，暂不打开" : "Skipping: costly detour",
                ("pass", "unsafe_approach") => chinese ? "接近有危险，暂不打开" : "Skipping: unsafe approach",
                ("pass", "low_value") => chinese ? "当前收益低，暂不打开" : "Skipping: low benefit",
                _ => null
            };
            string label = going ? (chinese ? "正在前往这个箱子" : "Heading to this chest")
                : opened ? (chinese ? "已从箱子取出物品" : "Looted this chest")
                : detail ?? (choice == "take" ? (chinese ? "已选择开箱" : "Selected for opening")
                : choice == "pass" ? (chinese ? "决定暂不打开" : "Decided to skip this chest")
                : (chinese ? "发现箱子，尚未决定" : "Chest spotted, awaiting a decision"));
            Utils.DrawBorderString(batch, label, screen - new Vector2(0, 22), color, .8f);
        }
        batch.End();
    }
}
