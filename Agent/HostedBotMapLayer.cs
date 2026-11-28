using Microsoft.Xna.Framework;
using Terraria.DataStructures;
using Terraria.GameContent;
using Terraria.Map;
using Terraria.ModLoader;
using Terraria.UI;

namespace TerraBlind;

public sealed class HostedBotMapLayer : ModMapLayer
{
    public override void Draw(ref MapOverlayDrawContext context, ref string text)
    {
        var pixel = TextureAssets.MagicPixel.Value;
        var frame = new SpriteFrame(1, 1);
        foreach (var bot in HostedBot.Players)
        {
            if (!bot.active || bot.dead)
                continue;

            Vector2 tile = bot.Center / 16f;
            bool hovered = context.Draw(pixel, tile, Color.Black, frame, 10f, 14f, Alignment.Center).IsMouseOver;
            context.Draw(pixel, tile, Color.Cyan, frame, 6f, 10f, Alignment.Center);
            if (hovered)
                text = $"{bot.name} ({(int)tile.X}, {(int)tile.Y})";
        }
    }
}
