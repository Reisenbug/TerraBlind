using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Terraria.Map;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class HostedBotMapLayer : ModMapLayer
{
    static bool CanTeleport(Player player, Player bot) => Main.netMode == NetmodeID.SinglePlayer
        && !HostedBot.IsActor && player is { active: true, dead: false, ghost: false }
        && bot is { active: true, dead: false, ghost: false } && HostedBot.IsHosted(bot);

    internal static bool TryTeleport(Player bot)
    {
        var player = Main.LocalPlayer;
        if (!CanTeleport(player, bot)) return false;
        Main.mapFullscreen = false;
        player.UnityTeleport(bot.Bottom - new Vector2(player.width * .5f, player.height));
        return true;
    }

    public override void Draw(ref MapOverlayDrawContext context, ref string text)
    {
        var player = Main.LocalPlayer;
        var minimap = context.ClippingRectangle;
        if (Main.netMode != NetmodeID.SinglePlayer || HostedBot.IsActor || player.dead || player.ghost ||
            (minimap == null && !Main.mapFullscreen))
            return;

        Player target = null;
        float distance = float.PositiveInfinity;
        foreach (var bot in HostedBot.Players)
        {
            if (!CanTeleport(player, bot))
                continue;

            Vector2 tile = new Vector2(bot.Center.X, bot.Center.Y + bot.gfxOffY) / 16f;
            Vector2 icon = (tile - context.MapPosition) * context.MapScale + context.MapOffset
                + new Vector2(-6f, (minimap.HasValue ? -8f : -4f) + context.MapScale * .4f);
            if (minimap is Rectangle bounds &&
                (icon.X <= bounds.Left + 6 || icon.X >= bounds.Right - 16 ||
                 icon.Y <= bounds.Top + 6 || icon.Y >= bounds.Bottom - 14 || !bounds.Contains(Main.MouseScreen.ToPoint())))
                continue;

            Vector2 offset = Main.MouseScreen - (icon + new Vector2(4f, 2f));
            float radius = 14f * context.DrawScale;
            float squared = offset.LengthSquared();
            if (System.Math.Abs(offset.X) > radius || System.Math.Abs(offset.Y) > radius || squared >= distance)
                continue;

            target = bot;
            distance = squared;
        }

        if (target == null)
            return;
        text = Language.GetTextValue("Game.TeleportTo", target.name);
        player.mouseInterface = true;
        if (!Main.mouseLeft || !Main.mouseLeftRelease || Main.cancelWormHole)
            return;

        Main.mouseLeftRelease = false;
        TryTeleport(target);
    }
}
