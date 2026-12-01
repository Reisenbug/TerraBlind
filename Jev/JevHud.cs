using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace TerraBlind;

public class JevHud : ModSystem
{
    public static bool Enabled;

    public override void PostDrawInterface(SpriteBatch batch)
    {
        if (Main.gameMenu || !Main.LocalPlayer.active) return;
        if ((FightCoordinator.AimTarget ?? (Combat.Enabled ? Combat.AimTarget : null)) is not Vector2 target) return;
        var screen = target - Main.screenPosition;
        var pixel = TextureAssets.MagicPixel.Value;
        batch.Draw(pixel, new Rectangle((int)screen.X - 7, (int)screen.Y, 15, 2), Color.Lime);
        batch.Draw(pixel, new Rectangle((int)screen.X, (int)screen.Y - 7, 2, 15), Color.Lime);
    }
}
