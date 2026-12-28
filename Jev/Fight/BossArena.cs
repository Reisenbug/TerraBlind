using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace TerraBlind;

internal static class BossArena
{
    internal static bool Inside(Player player) => AgentTools.Control.BoundsAllowed(ControlBehavior.Dodge,
        player.position.X / 16f, player.position.Y / 16f, player.width / 16f, player.height / 16f);
}

public sealed class BossArenaOverlay : ModSystem
{
    public override void PostDrawTiles()
    {
        if (Main.dedServ || Main.gameMenu || Main.mapFullscreen || !Dodge.Enabled) return;
        var player = HostedBot.ViewedPlayer ?? Main.LocalPlayer;
        if (player == null || !player.active || player.dead
            || NativeAgent.TaskActor is { } actor && actor != player) return;
        var regions = AgentTools.Control.Confinements(ControlBehavior.Dodge).ToArray();
        if (regions.Length == 0) return;

        var batch = Main.spriteBatch;
        var pixel = TextureAssets.MagicPixel.Value;
        var color = BossArena.Inside(player) ? new Color(87, 224, 218) : new Color(255, 174, 77);
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
            DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);
        foreach (var (x, y, width, height) in regions)
        {
            int left = (int)(x * 16f - Main.screenPosition.X), top = (int)(y * 16f - Main.screenPosition.Y);
            int right = (int)((x + (long)width) * 16f - Main.screenPosition.X);
            int bottom = (int)((y + (long)height) * 16f - Main.screenPosition.Y);
            batch.Draw(pixel, new Rectangle(left, top, right - left, bottom - top), color * .08f);
            batch.Draw(pixel, new Rectangle(left, top, right - left, 2), color);
            batch.Draw(pixel, new Rectangle(left, bottom - 2, right - left, 2), color);
            batch.Draw(pixel, new Rectangle(left, top, 2, bottom - top), color);
            batch.Draw(pixel, new Rectangle(right - 2, top, 2, bottom - top), color);
        }
        batch.End();
    }
}
