using System;
using System.Collections.Generic;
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
    readonly List<Point> observed = new();
    Player viewed;
    long nextSurvey;

    public override void OnWorldUnload()
    {
        viewed = null;
        observed.Clear();
    }

    public override void PostUpdateEverything()
    {
        if (Main.dedServ || Main.gameMenu) return;
        var bot = HostedBot.ViewedPlayer;
        if (bot == null || !bot.active || bot.dead)
        {
            OnWorldUnload();
            return;
        }
        long now = Main.GameUpdateCount;
        if (bot == viewed && now < nextSurvey) return;
        viewed = bot;
        nextSurvey = now + SurveyInterval;
        Survey(bot);
    }

    void Survey(Player bot)
    {
        observed.Clear();
        var origin = StateSpacePlanner.StandCell(bot.position.X, bot.position.Y);
        int budget = MazeWand.FlatTripH(SurveyRange);
        int radius = budget + Math.Max(Player.tileRangeX, Player.tileRangeY) + 2;
        var nearby = new List<Chest>();
        foreach (var chest in Main.chest)
        {
            if (chest == null || !WorldGen.InWorld(chest.x, chest.y, 2)
                || Math.Abs(chest.x - origin.Item1) > radius || Math.Abs(chest.y - origin.Item2) > radius) continue;
            nearby.Add(chest);
        }
        if (nearby.Count == 0) return;

        var stands = MazeWand.OpenResourceApproaches(new[] { origin }, budget);
        foreach (var chest in nearby)
        {
            var at = new Vector2(chest.x * 16 + 16, chest.y * 16 + 16);
            bool seen = Reach.CanInteract(bot, chest.x, chest.y) && Collision.CanHitLine(bot.Center, 1, 1, at, 1, 1);
            for (int x = chest.x - Player.tileRangeX; !seen && x <= chest.x + Player.tileRangeX + 1; x++)
            for (int y = chest.y - Player.tileRangeY; !seen && y <= chest.y + Player.tileRangeY + 1; y++)
            {
                float centerY = (y + .5f) * 16;
                int feetY = (int)MathF.Ceiling((centerY + bot.height * .5f) / 16) - 1;
                seen = stands.ContainsKey((x, feetY))
                    && Collision.CanHitLine(new Vector2(x * 16 + 8, (feetY + 1) * 16 - bot.height * .5f), 1, 1, at, 1, 1);
            }
            if (seen) observed.Add(new Point(chest.x, chest.y));
        }
    }

    public override void PostDrawTiles()
    {
        if (Main.dedServ || Main.gameMenu || Main.mapFullscreen || viewed == null || viewed.dead
            || viewed != HostedBot.ViewedPlayer || observed.Count == 0) return;
        var batch = Main.spriteBatch;
        var pixel = TextureAssets.MagicPixel.Value;
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
            DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);
        foreach (var point in observed)
        {
            if (!Main.tile[point.X, point.Y].HasTile) continue;
            var screen = new Vector2(point.X * 16, point.Y * 16) - Main.screenPosition;
            var box = new Rectangle((int)screen.X - 2, (int)screen.Y - 2, 36, 36);
            bool going = NativeAgent.TaskActor == viewed && AgentTools.ControlSession.TargetsChest(point.X, point.Y);
            var color = going ? new Color(73, 237, 145) : new Color(242, 173, 82);
            batch.Draw(pixel, box, color * .18f);
            batch.Draw(pixel, new Rectangle(box.X, box.Y, box.Width, 2), color);
            batch.Draw(pixel, new Rectangle(box.X, box.Bottom - 2, box.Width, 2), color);
            batch.Draw(pixel, new Rectangle(box.X, box.Y, 2, box.Height), color);
            batch.Draw(pixel, new Rectangle(box.Right - 2, box.Y, 2, box.Height), color);

            var mouse = Main.MouseWorld;
            if (!box.Contains((mouse - Main.screenPosition).ToPoint())) continue;
            bool chinese = Language.ActiveCulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
            string label = going ? (chinese ? "前往这个箱子" : "Heading to this chest")
                : (chinese ? "暂不前往：当前未选中" : "Skipping for now: no active route");
            Utils.DrawBorderString(batch, label, screen - new Vector2(0, 22), color, .8f);
        }
        batch.End();
    }
}
