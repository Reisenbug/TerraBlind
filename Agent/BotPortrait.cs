using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.UI;

namespace TerraBlind;

internal sealed class BotPortrait : UIElement
{
    public Player Target { get; set; }

    public BotPortrait()
    {
        Width.Set(68, 0);
        Height.Set(74, 0);
        IgnoresMouseInteraction = true;
        UseImmediateMode = true;
        OverrideSamplerState = SamplerState.PointClamp;
    }

    protected override void DrawSelf(SpriteBatch spriteBatch)
    {
        if (Target is not { active: true } player) return;
        var bounds = GetDimensions();
        var device = spriteBatch.GraphicsDevice;
        var previousClip = device.ScissorRectangle;
        var clip = Rectangle.Intersect(previousClip, GetClippingRectangle(spriteBatch));
        if (clip.IsEmpty) return;

        var pose = (player.headPosition, player.bodyPosition, player.legPosition, player.headRotation);
        var ignoreLight = player.socialIgnoreLight;
        var heldProjectile = player.heldProj;
        using var current = new Main.CurrentPlayerOverride(player);
        try
        {
            device.ScissorRectangle = clip;
            player.socialIgnoreLight = true;
            player.heldProj = -1;
            var scale = Math.Min(bounds.Width / 56f, bounds.Height / 60f);
            var feet = bounds.Position() + new Vector2(bounds.Width * 0.5f, bounds.Height * 0.88f);
            var position = Main.screenPosition + feet - new Vector2(player.width * 0.5f, player.height);
            Main.PlayerRenderer.DrawPlayer(Main.Camera, player, position, player.fullRotation, player.fullRotationOrigin, 0f, scale);
            if (!player.HeldItem.IsAir)
            {
                var icon = bounds.Position() + new Vector2(bounds.Width - 11f, bounds.Height - 11f);
                ItemSlot.DrawItemIcon(player.HeldItem, ItemSlot.Context.InventoryItem, spriteBatch, icon, 1f, 20f, Color.White);
            }
        }
        finally
        {
            (player.headPosition, player.bodyPosition, player.legPosition, player.headRotation) = pose;
            player.heldProj = heldProjectile;
            player.socialIgnoreLight = ignoreLight;
            device.ScissorRectangle = previousClip;
        }
    }
}
