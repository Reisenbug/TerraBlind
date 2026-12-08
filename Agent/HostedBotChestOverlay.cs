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
    const int SurveyRange = 20;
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

        var origin = StateSpacePlanner.StandCell(bot.position.X, bot.position.Y);
        int budget = MazeWand.FlatTripH(SurveyRange);
        int radius = budget + Math.Max(Player.tileRangeX, Player.tileRangeY) + 2;
        foreach (var chest in Main.chest)
        {
            if (chest == null || !WorldGen.InWorld(chest.x, chest.y, 2)
                || Math.Abs(chest.x - origin.Item1) > radius || Math.Abs(chest.y - origin.Item2) > radius) continue;
            nearby.Add(new Point(chest.x, chest.y));
        }
        if (nearby.Count == 0) return;

        Dictionary<(int x, int y), (int junction, int cost)> stands = null;
        bool ownsTask = NativeAgent.TaskActor == bot;
        foreach (var chest in nearby)
        {
            if ((ownsTask && AgentTools.ControlSession.TargetsChest(chest.X, chest.Y))
                || AgentTools.TryGetChestDecision(bot, chest.X, chest.Y, out _, out _)) continue;
            var at = new Vector2(chest.X * 16 + 16, chest.Y * 16 + 16);
            const int maxSightDistance = SurveyRange * 16;
            bool seen = (Reach.CanInteract(bot, chest.X, chest.Y)
                || Vector2.DistanceSquared(bot.Center, at) <= maxSightDistance * maxSightDistance)
                && Collision.CanHitLine(bot.Center, 1, 1, at, 1, 1);
            for (int x = chest.X - Player.tileRangeX; !seen && x <= chest.X + Player.tileRangeX + 1; x++)
            for (int y = chest.Y - Player.tileRangeY; !seen && y <= chest.Y + Player.tileRangeY + 1; y++)
            {
                stands ??= MazeWand.OpenResourceApproaches(new[] { origin }, budget);
                float centerY = (y + .5f) * 16;
                int feetY = (int)MathF.Ceiling((centerY + bot.height * .5f) / 16) - 1;
                seen = stands.ContainsKey((x, feetY))
                    && Collision.CanHitLine(new Vector2(x * 16 + 8, (feetY + 1) * 16 - bot.height * .5f), 1, 1, at, 1, 1);
            }
            if (seen) observed[chest] = now + ObservationLifetime;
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
            string label = going ? (chinese ? "正在前往这个箱子" : "Heading to this chest")
                : opened ? (chinese ? "已从箱子取出物品" : "Looted this chest")
                : choice == "take" ? (chinese ? "已选择开箱" : "Selected for opening")
                : reason == "unsafe_approach" ? (chinese ? "暂不打开：接近有危险" : "Skipping: unsafe approach")
                : choice == "pass" ? (chinese ? "决定暂不打开" : "Decided to skip this chest")
                : (chinese ? "发现箱子，尚未决定" : "Chest spotted, awaiting a decision");
            Utils.DrawBorderString(batch, label, screen - new Vector2(0, 22), color, .8f);
        }
        batch.End();
    }
}
