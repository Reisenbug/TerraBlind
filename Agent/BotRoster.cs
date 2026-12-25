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
        UpdateVoice();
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
            if (Multiplayer)
            {
                if (!Main.playerInventory || !bots.Exists(b => b.Id == bot.whoAmI && b.Name == bot.name)) return;
                Unfocus();
                CloseSettings();
                selected = bot.whoAmI;
                if (!Open) Toggle();
                ExpandForRoster();
                ShowDraft(Recipient(Current, null));
                return;
            }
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

            Unfocus();
            CloseRemoval();
            CloseSettings();
            selected = bot.whoAmI;
            if (!Open) Toggle();
            ExpandForRoster(action != Shortcut.Message);
            ShowDraft(Recipient(null, bot));
            if (action == Shortcut.Message) draft.FocusInput();
            else if (action == Shortcut.Settings) OpenSettings();
        }

        void ExpandForRoster(bool full = true)
        {
            if (InputOnly) ToggleCompact();
            if (full && compact) ToggleCompact();
            windowPosition ??= new Vector2(roster.GetDimensions().X - PanelWidth - 8,
                GetDimensions().Height - PanelHeight - 110);
        }

        sealed class AddButton : UIElement
        {
            protected override void DrawSelf(SpriteBatch batch)
            {
                if (IsMouseHovering) Hint(L("Roster.AddHelp"));
                var rect = GetDimensions().ToRectangle();
                DrawSlot(batch, rect, Slot, IsMouseHovering);
                BotRosterIcons.Draw(batch, 4, rect.Center.ToVector2(), false);
            }
        }

        sealed class BotRoster : UIElement
        {
            const int Step = 37, RowWidth = Step * 5;
            static int Count => Multiplayer ? bots.Count : HostedBot.Count;
            static Player At(int index) => Multiplayer ? Main.player[bots[index].Id] : HostedBot.At(index);
            int offset, rowCount;
            Player expanded;
            int expandedRow;

            void Collapse()
            {
                if (expanded == null) return;
                expanded = null;
                while (Elements.Count > rowCount + 1) Elements[^1].Remove();
            }

            void ToggleRow(PanelState owner, Player bot, int row)
            {
                bool close = expanded == bot;
                Collapse();
                if (close) return;
                expanded = bot;
                expandedRow = row;
                for (int i = 1; i <= 4; i++)
                {
                    var button = new RosterButton(owner, this, row, (Shortcut)i);
                    Place(button, RowWidth - (i + 1) * Step, row * Step, 35, 35);
                    Append(button);
                }
                Recalculate();
            }

            public override bool ContainsPoint(Vector2 point)
            {
                if (IgnoresMouseInteraction || !base.ContainsPoint(point)) return false;
                foreach (var child in Elements)
                    if (child.ContainsPoint(point)) return true;
                return false;
            }

            public void ClearRows()
            {
                expanded = null;
                RemoveAllChildren();
                offset = rowCount = 0;
                IgnoresMouseInteraction = true;
            }

            public override void ScrollWheel(UIScrollWheelEvent evt)
            {
                int next = Math.Clamp(offset - Math.Sign(evt.ScrollWheelValue), 0, Math.Max(0, Count - rowCount));
                if (offset != next) Collapse();
                offset = next;
                base.ScrollWheel(evt);
            }

            public void Layout(PanelState owner, Vector2 mouse)
            {
                IgnoresMouseInteraction = !HostedBot.InventoryVisible || Multiplayer && Count == 0;
                if (IgnoresMouseInteraction) { Collapse(); return; }
                var size = owner.GetDimensions();
                int mapHeight = Main.mapEnabled && Main.mapStyle == 1
                    ? Math.Min(256, (int)size.Height - Main.instance.RecommendedEquipmentAreaPushUp) : 0;
                int top = Math.Max(Main.instance.invBottom + 50, mapHeight + 308);
                int bottom = (int)size.Height - 105;
                int defense = (int)AccessorySlotLoader.DefenseIconPosition.Y;
                if (defense >= top + Step) bottom = Math.Min(bottom, defense);
                int extra = Multiplayer ? 0 : 1;
                int rows = Math.Min(Count, Math.Clamp((bottom - top) / Step - extra, 1, 6));
                int height = (rows + extra) * Step;
                int x = (int)size.Width - 191 - RowWidth;
                int y = bottom - height;
                x = Math.Max(0, x);
                offset = Math.Clamp(offset, 0, Count - rows);
                if (expanded != null && (expandedRow >= rows || At(offset + expandedRow) != expanded))
                    Collapse();
                if (rowCount != rows || Elements.Count == 0)
                {
                    Collapse();
                    RemoveAllChildren();
                    rowCount = rows;
                    for (int row = 0; row < rows; row++)
                    {
                        var button = new RosterButton(owner, this, row, Shortcut.Head);
                        Place(button, RowWidth - Step, row * Step, 35, 35);
                        Append(button);
                    }
                    if (!Multiplayer)
                    {
                        var add = new AddButton();
                        Place(add, RowWidth - Step, rows * Step, 35, 35);
                        add.OnLeftClick += (_, _) =>
                        {
                            Collapse();
                            owner.Close();
                            owner.ShowCharacters();
                        };
                        Append(add);
                    }
                }
                if (Left.Pixels != x || Top.Pixels != y || Height.Pixels != height)
                {
                    Place(this, x, y, RowWidth, height);
                    Recalculate();
                }
                if (!ContainsPoint(mouse))
                {
                    if (Main.mouseLeft && Main.mouseLeftRelease) Collapse();
                    return;
                }
                Main.LocalPlayer.mouseInterface = true;
                PlayerInput.LockVanillaMouseScroll("TerraBlind/BotRoster");
            }

            public override void Draw(SpriteBatch batch)
            {
                if (IgnoresMouseInteraction || !HostedBot.InventoryVisible) return;
                base.Draw(batch);
                var box = GetDimensions();
                if (expanded != null)
                    Utils.DrawBorderString(batch, FitLine(expanded.name, RowWidth - Step, .8f),
                        new Vector2(box.X + RowWidth - Step - 4, box.Y + expandedRow * Step - 22), Color.White, .8f, 1);
                if (rowCount >= HostedBot.Count) return;
                float step = rowCount * Step / (float)HostedBot.Count;
                batch.Draw(TextureAssets.MagicPixel.Value, new Rectangle((int)box.X + RowWidth + 1, (int)(box.Y + offset * step),
                    2, (int)Math.Max(4, rowCount * step)), Accent);
            }

            sealed class RosterButton(PanelState owner, BotRoster list, int row, Shortcut action) : UIElement
            {
                Player Target => row + list.offset < Count ? At(row + list.offset) : null;
                Player pressed;
                int number;
                string label;

                public override void LeftMouseDown(UIMouseEvent evt)
                {
                    pressed = Target;
                    base.LeftMouseDown(evt);
                }

                public override void LeftClick(UIMouseEvent evt)
                {
                    if (pressed != null && pressed == Target && HostedBot.InventoryVisible)
                    {
                        if (action == Shortcut.Head)
                        {
                            if (!Multiplayer) list.ToggleRow(owner, pressed, row);
                            owner.Activate(pressed, action);
                        }
                        else if (pressed == list.expanded) owner.Activate(pressed, action);
                    }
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
                        _ => Multiplayer ? owner.Open && owner.Current?.Id == bot.whoAmI : list.expanded == bot
                    };
                    if (IsMouseHovering)
                    {
                        string key = action switch
                        {
                            Shortcut.Head when active => "Collapse",
                            Shortcut.Watch when watching => "ReturnView",
                            Shortcut.Pilot when pilot => "ReturnControl",
                            _ => action.ToString()
                        };
                        Hint(bot.name + " · " + L("Roster." + (Multiplayer ? "Message" : key)) + (Count > list.rowCount ? "\n" + L("Roster.Scroll") : ""));
                    }
                    var rect = GetDimensions().ToRectangle();
                    DrawSlot(batch, rect, active ? ActiveSlot : Slot, IsMouseHovering);
                    var center = rect.Center.ToVector2();
                    if (action == Shortcut.Head)
                    {
                        Main.MapPlayerRenderer.DrawPlayerHead(Main.Camera, bot, center - new Vector2(3, 1), scale: .85f, borderColor: Main.teamColor[bot.team]);
                        if (Count > 1)
                        {
                            if (number != list.offset + row + 1)
                            {
                                number = list.offset + row + 1;
                                label = number.ToString();
                            }
                            Utils.DrawBorderString(batch, label, new Vector2(rect.Right, rect.Bottom - 14), Color.White, .65f, 1);
                        }
                        if (watching || pilot)
                            batch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(rect.Left + 1, rect.Top + 6, 3, rect.Height - 12),
                                pilot ? Color.Gold : Color.Cyan);
                    }
                    else BotRosterIcons.Draw(batch, (int)action - 1, center, active);
                }
            }
        }
    }
}
