using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.Localization;
using Terraria.UI;

namespace TerraBlind;

public sealed partial class AgentPanel
{
    internal sealed partial class PanelState
    {
        static string B(string key) => Language.GetTextValue("Mods.TerraBlind.BattleUI." + key);
        DraftField battleEdit;
        Action updateBattlePage;

        void EndBattleEdit()
        {
            battleEdit?.Unfocus();
            battleEdit = null;
            updateBattlePage = null;
        }

        PanelText BattleLabel(string text, int x, int y, int width, Color color)
        {
            var label = new PanelText(.79f) { TextColor = color };
            Place(label, x, y, width, 24);
            label.SetText(text);
            label.OnLeftMouseDown += StartMove;
            label.OnUpdate += _ => label.ShowOverflow(new Vector2(Main.mouseX, Main.mouseY));
            settingsPage.Append(label);
            return label;
        }

        void BattleSelector(int y, int index, int count, string title, Action<int> select)
        {
            int w = PanelWidth - 25;
            if (count <= 1)
            {
                BattleLabel(title, 2, y + 2, w - 4, Color.White);
                return;
            }
            Button(settingsPage, "<", 0, y, 30, () => select((index + count - 1) % count));
            BattleLabel($"{index + 1}/{count}  {title}", 38, y + 2, w - 76, Color.White);
            Button(settingsPage, ">", w - 30, y, 30, () => select((index + 1) % count));
        }

        void ShowBestiary(int index = 0, bool report = false, bool detail = false, int hit = -1)
        {
            JournalTabs("Bestiary");
            int w = PanelWidth - 25, bottom = PanelHeight - 60, cell = (w - 12) / 3;
            var player = settingsPlayer;
            if (player == null) { CloseSettings(); return; }
            int count = BattleJournal.Count(player);
            if (count == 0)
            {
                BattleLabel(player.name, 2, 38, w - 4, Accent);
                JournalText(74, bottom - 84);
                SetPageText(B("Empty"));
                Button(settingsPage, B("Overlays"), 0, bottom, w, () => ShowLayers(() => ShowBestiary()));
                updateBattlePage = () => { if (BattleJournal.Count(player) > 0) ShowBestiary(); };
                settingsPage.Recalculate();
                return;
            }
            index = Math.Clamp(index, 0, count - 1);
            string key = BattleJournal.Key(player, index);
            void Return() => ShowBestiary(index, report, detail);
            bool CurrentEntry() => CurrentHosted == player && index < BattleJournal.Count(player)
                && BattleJournal.Key(player, index) == key;
            BattleSelector(36, index, count, BattleJournal.Title(player, index), selected => ShowBestiary(selected, report, detail));
            int hits = BattleJournal.HitCount(player, index);
            string selectedHit = hit < 0 ? "" : BattleJournal.HitLabel(player, index, hit);
            Button(settingsPage, B("Knowledge"), 0, 70, cell, () => ShowBestiary(index, false, detail),
                !report && hit < 0 ? ActiveSlot : null);
            Button(settingsPage, B("Report"), cell + 6, 70, cell, () => ShowBestiary(index, true, detail),
                report && hit < 0 ? ActiveSlot : null);
            Button(settingsPage, B("Hits"), w - cell, 70, cell, () => ShowBestiary(index, true, false, 0),
                hit >= 0 ? ActiveSlot : null);
            if (hit < 0)
            {
                JournalText(109, bottom - 156);
                SetPageText(BattleJournal.Text(player, index, report, detail));
                Button(settingsPage, B(detail ? "Collapse" : "Evidence"), 0, bottom - 35, w,
                    () => ShowBestiary(index, report, !detail), detail ? ActiveSlot : null);
            }
            else if (hits == 0)
            {
                JournalText(109, bottom - 121);
                SetPageText(B("NoHits"));
            }
            else
            {
                hit = Math.Clamp(hit, 0, hits - 1);
                BattleSelector(105, hit, hits, BattleJournal.HitLabel(player, index, hit),
                    selected => ShowBestiary(index, true, false, selected));
                int height = Math.Min(240, 142 + (PanelHeight - 446) / 2);
                var replay = new HitReplay(player, index, hit, CurrentEntry);
                Place(replay, 0, 140, w, height);
                settingsPage.Append(replay);
                JournalText(149 + height, bottom - 159 - height);
                SetPageText(BattleJournal.HitText(player, index, hit));
            }
            Button(settingsPage, B("Note"), 0, bottom, cell, () => Edit(false));
            Button(settingsPage, B("Overlays"), cell + 6, bottom, cell, () => ShowLayers(Return));
            Button(settingsPage, B("Forget"), w - cell, bottom, cell, () => Edit(true), new Color(91, 52, 67));
            settingsPage.Recalculate();
            if (detail) settingsText.ViewPosition = settingsText.GetTotalHeight();
            ulong nextUpdate = 0;
            updateBattlePage = () =>
            {
                if (Main.GameUpdateCount < nextUpdate) return;
                nextUpdate = Main.GameUpdateCount + 20;
                if (!CurrentEntry() || count != BattleJournal.Count(player)) { ShowBestiary(); return; }
                if (hit >= 0)
                {
                    if (hits != BattleJournal.HitCount(player, index) || selectedHit != BattleJournal.HitLabel(player, index, hit))
                        ShowBestiary(index, true, false, hit);
                    return;
                }
                float scroll = settingsText.ViewPosition;
                SetPageText(BattleJournal.Text(player, index, report, detail));
                settingsText.ViewPosition = scroll;
            };

            void Edit(bool forget)
            {
                if (!CurrentEntry()) { ShowBestiary(); return; }
                JournalTabs("Bestiary");
                BattleLabel(BattleJournal.Title(player, index), 2, 38, w - 4, Accent);
                JournalText(74, bottom - 151);
                SetPageText(B(forget ? "ForgetHelp" : "NoteHelp"));
                var status = BattleLabel("", 2, bottom - 68, w - 4, Accent);
                void Save()
                {
                    if (!CurrentEntry()) { status.SetText(B("Changed")); return; }
                    if (!forget && battleEdit.Text.Trim().Length > 240) return;
                    bool ok = forget ? BattleJournal.Forget(player, index)
                        : BattleJournal.SetNote(player, index, battleEdit.Text.Trim());
                    if (!ok) { status.SetText(B("SaveFailed")); return; }
                    Return();
                }
                if (!forget)
                {
                    bool pending = false;
                    battleEdit = new DraftField(() => pending = true, B("Note"));
                    updateBattlePage = () =>
                    {
                        if (!pending) return;
                        pending = false;
                        Save();
                    };
                    Place(battleEdit, 0, bottom - 39, w, 30);
                    battleEdit.SetText(BattleJournal.Note(player, index) ?? "");
                    settingsPage.Append(battleEdit);
                    string previous = null;
                    battleEdit.OnUpdate += field =>
                    {
                        var text = ((DraftField)field).Text;
                        if (previous == text) return;
                        previous = text;
                        int used = text.Trim().Length;
                        status.SetText($"{used} / 240");
                        status.TextColor = used > 240 ? Color.Salmon : Accent;
                        SetPageText(B("NoteHelp") + "\n\n" + text);
                    };
                    battleEdit.FocusInput();
                }
                Button(settingsPage, T("Cancel", "取消"), 0, bottom, (w - 6) / 2, Return);
                Button(settingsPage, forget ? B("Forget") : L("Save"), (w + 6) / 2, bottom, (w - 6) / 2,
                    Save, forget ? new Color(91, 52, 67) : ActiveSlot);
                settingsPage.Recalculate();
            }
        }

        void ShowLayers(Action close)
        {
            JournalTabs("Bestiary");
            int w = PanelWidth - 25;
            BattleLabel(B("Overlays"), 2, 37, w - 4, Accent);
            for (int i = 0; i <= 6; i++)
            {
                int layer = i;
                var button = Button(settingsPage, BattleOverlay.Label(layer), 0, 68 + i * 35, w,
                    () => BattleOverlay.Toggle(layer), BattleOverlay.On(layer) ? ActiveSlot : Slot);
                bool enabled = BattleOverlay.On(layer);
                button.OnUpdate += _ =>
                {
                    if (enabled == BattleOverlay.On(layer)) return;
                    enabled = !enabled;
                    button.BackgroundColor = enabled ? ActiveSlot : Slot;
                    button.SetText(BattleOverlay.Label(layer));
                };
            }
            JournalText(318, PanelHeight - 386);
            SetPageText(B("LayerHelp"));
            Button(settingsPage, B("Done"), 0, PanelHeight - 60, w, close, ActiveSlot);
            settingsPage.Recalculate();
        }

        sealed class HitReplay(Player player, int index, int hit, Func<bool> current) : UIElement
        {
            float progress = 1;
            bool dragging;

            public override void LeftMouseDown(UIMouseEvent evt)
            {
                base.LeftMouseDown(evt);
                dragging = true;
            }

            protected override void DrawSelf(SpriteBatch batch)
            {
                if (!current()) return;
                var box = GetDimensions().ToRectangle();
                if (!Main.mouseLeft || !Main.hasFocus) dragging = false;
                if (dragging) progress = Math.Clamp((Main.mouseX - box.Left - 9f) / (box.Width - 18), 0f, 1f);
                Utils.DrawInvBG(batch, box, Ink);
                var area = new Rectangle(box.X + 9, box.Y + 24, box.Width - 18, box.Height - 46);
                BattleJournal.DrawHit(batch, area, player, index, hit, progress);
                void Legend(string label, Color color, float x) =>
                    Utils.DrawBorderString(batch, label, new Vector2(x, box.Y + 4), color, .73f);
                Legend("Bot", Color.Cyan, area.Left);
                Legend("Boss", Color.Orange, area.Left + 48);
                Legend(B("Impact"), Color.Salmon, area.Left + 106);
                Legend(B("Scrub"), Color.White, area.Right - 105);
                batch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(area.Left, box.Bottom - 12, area.Width, 3), Frame);
                batch.Draw(TextureAssets.MagicPixel.Value, new Rectangle(area.Left + (int)(area.Width * progress) - 3,
                    box.Bottom - 16, 6, 11), Color.White);
            }
        }
    }
}
