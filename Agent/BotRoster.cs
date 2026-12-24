using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.ID;
using Terraria.ModLoader;
using Terraria.UI;

namespace TerraBlind;

public sealed partial class AgentPanel
{
    ModKeybind nextCamera;

    public override void PostUpdateInput()
    {
        if (Main.netMode != NetmodeID.SinglePlayer || !Visible ||
            !Main.hasFocus || HostedBot.Piloting || Main.drawingPlayerChat || Main.editSign || Main.editChest ||
            PlayerInput.WritingText || Main.CurrentInputTextTakerOverride != null || nextCamera?.JustPressed != true) return;
        CycleCamera();
    }

    static void CycleCamera()
    {
        var current = HostedBot.ViewedPlayer;
        int next = 0;
        if (current != null)
        {
            while (next < HostedBot.Count && HostedBot.At(next) != current) next++;
            next++;
        }
        if (next < HostedBot.Count) HostedBot.ToggleView(HostedBot.At(next));
        else HostedBot.ReturnInputToHuman();
    }

    internal sealed partial class PanelState
    {
        readonly BotRoster roster = new();
        enum Shortcut { Head, Watch, Pilot, Message, Settings }

        void Activate(Player bot, Shortcut action)
        {
            if (!HostedBot.IsHosted(bot) || !HostedBot.InventoryVisible) return;
            if (action == Shortcut.Watch)
            {
                if (HostedBot.IsPiloted(bot)) HostedBot.TogglePilot(bot);
                else HostedBot.ToggleView(bot);
                return;
            }
            if (action == Shortcut.Pilot)
            {
                Unfocus();
                if (HostedBot.IsPiloted(bot)) HostedBot.ReturnInputToHuman();
                else HostedBot.TogglePilot(bot);
                return;
            }

            CloseRemoval();
            CloseSettings();
            selected = bot.whoAmI;
            if (!Open)
            {
                Toggle();
                windowPosition ??= new Vector2(roster.GetDimensions().X - PanelWidth - 8,
                    GetDimensions().Height - PanelHeight - 110);
            }
            if (InputOnly) ToggleCompact();
            if (action == Shortcut.Settings && compact) ToggleCompact();
            ShowDraft(Recipient(null, bot));
            if (action == Shortcut.Message) draft.FocusInput();
            else if (action == Shortcut.Settings) OpenSettings();
        }

        sealed class BotRoster : UIElement
        {
            const int Step = 37, RowWidth = 186;
            int offset, rowCount;

            public void ClearRows()
            {
                RemoveAllChildren();
                offset = rowCount = 0;
                IgnoresMouseInteraction = true;
            }

            public override void ScrollWheel(UIScrollWheelEvent evt)
            {
                offset = Math.Clamp(offset - Math.Sign(evt.ScrollWheelValue), 0, Math.Max(0, HostedBot.Count - rowCount));
                base.ScrollWheel(evt);
            }

            public void Layout(PanelState owner, Vector2 mouse)
            {
                IgnoresMouseInteraction = Main.netMode != NetmodeID.SinglePlayer || !HostedBot.InventoryVisible || HostedBot.Count == 0;
                if (IgnoresMouseInteraction) return;
                var size = owner.GetDimensions();
                int mapHeight = Main.mapEnabled && Main.mapStyle == 1
                    ? Math.Min(256, (int)size.Height - Main.instance.RecommendedEquipmentAreaPushUp) : 0;
                int top = Math.Max(Main.instance.invBottom + 50, mapHeight + 308);
                int bottom = (int)size.Height - 105;
                int defense = (int)AccessorySlotLoader.DefenseIconPosition.Y;
                if (defense >= top + Step) bottom = Math.Min(bottom, defense);
                int rows = Math.Min(HostedBot.Count, Math.Clamp((bottom - top) / Step, 1, 6));
                int x = (int)size.Width - 191 - RowWidth;
                int y = bottom - rows * Step;
                if (owner.Open)
                {
                    var panel = owner.window.GetDimensions().ToRectangle();
                    if (panel.Intersects(new Rectangle(x, y, RowWidth, rows * Step)))
                        x = panel.Left - RowWidth - 8;
                }
                x = Math.Max(0, x);
                offset = Math.Clamp(offset, 0, HostedBot.Count - rows);
                if (rowCount != rows)
                {
                    RemoveAllChildren();
                    rowCount = rows;
                    for (int row = 0; row < rows; row++)
                    for (int column = 0; column < 5; column++)
                    {
                        var button = new RosterButton(owner, this, row, (Shortcut)column);
                        Place(button, RowWidth - 36 - column * 37, row * Step, 35, 35);
                        Append(button);
                    }
                }
                if (Left.Pixels != x || Top.Pixels != y || Height.Pixels != rows * Step)
                {
                    Place(this, x, y, RowWidth, rows * Step);
                    Recalculate();
                }
                if (!ContainsPoint(mouse)) return;
                Main.LocalPlayer.mouseInterface = true;
                PlayerInput.LockVanillaMouseScroll("TerraBlind/BotRoster");
            }

            public override void Draw(SpriteBatch batch)
            {
                if (IgnoresMouseInteraction || !HostedBot.InventoryVisible) return;
                base.Draw(batch);
                if (rowCount >= HostedBot.Count) return;
                var box = GetDimensions();
                float step = box.Height / HostedBot.Count;
                batch.Draw(TextureAssets.MagicPixel.Value, new Rectangle((int)box.X - 6, (int)(box.Y + offset * step),
                    3, (int)Math.Max(4, rowCount * step)), Accent);
            }

            sealed class RosterButton(PanelState owner, BotRoster list, int row, Shortcut action) : UIElement
            {
                Player Target => row + list.offset < HostedBot.Count ? HostedBot.At(row + list.offset) : null;
                Player pressed;

                public override void LeftMouseDown(UIMouseEvent evt)
                {
                    pressed = Target;
                    base.LeftMouseDown(evt);
                }

                public override void LeftClick(UIMouseEvent evt)
                {
                    if (pressed != null && pressed == Target) owner.Activate(pressed, action);
                    base.LeftClick(evt);
                }

                protected override void DrawSelf(SpriteBatch batch)
                {
                    var bot = Target;
                    if (bot == null) return;
                    bool pilot = HostedBot.IsPiloted(bot);
                    bool watching = !pilot && HostedBot.ViewedPlayer == bot;
                    bool active = action switch
                    {
                        Shortcut.Watch => watching,
                        Shortcut.Pilot => pilot,
                        Shortcut.Settings => owner.settingsPlayer == bot,
                        Shortcut.Message => owner.Open && owner.settingsPage == null && owner.SelectedBot == bot,
                        _ => owner.SelectedBot == bot
                    };
                    if (IsMouseHovering)
                    {
                        string key = action switch
                        {
                            Shortcut.Watch when watching => "ReturnView",
                            Shortcut.Pilot when pilot => "ReturnControl",
                            _ => action.ToString()
                        };
                        Hint(bot.name + " · " + L("Roster." + key) + (HostedBot.Count > list.rowCount ? "\n" + L("Roster.Scroll") : ""));
                    }
                    var rect = GetDimensions().ToRectangle();
                    var color = active ? new Color(39, 131, 113) : new Color(41, 62, 114);
                    Utils.DrawInvBG(batch, rect, IsMouseHovering ? Color.Lerp(color, Color.White, .28f) : color * .92f);
                    var center = rect.Center.ToVector2();
                    if (action == Shortcut.Head)
                        Main.MapPlayerRenderer.DrawPlayerHead(Main.Camera, bot, center - new Vector2(3, 1), scale: .85f, borderColor: Color.Black);
                    else BotRosterIcons.Draw(batch, (int)action - 1, center, active);
                }
            }
        }
    }
}
