using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.Localization;

namespace TerraBlind;

public partial class NativeAgent
{
    static partial void PublishPreview(Player actor, CancellationToken owner, string text)
        => AgentPanel.StreamSpeech(actor, owner, text);
}

public sealed partial class AgentPanel
{
    sealed class Speech
    {
        public string Text, LastText;
        public bool Draft;
        public CancellationToken Owner;
        public bool Mirrored;
        public long Expires, Refresh;
        public int Page, Width, Height, DisplayWidth, ItemOffset;
        public string Display, Culture;
        public float Scale;
        public ItemText Links;
        public string[] Lines;

        public void Layout(int width, float scale, long now)
        {
            if (Lines != null && Scale == scale && Culture == Language.ActiveCulture.Name && Width == width) return;
            Width = width;
            Scale = scale;
            Culture = Language.ActiveCulture.Name;
            string clean = AgentChat.DisplayText(Text);
            Links = ItemText.Parse(clean);
            Lines = PanelState.Wrap(Links?.Text ?? clean, width, scale, Links != null).ToArray();
            Page = Draft ? Math.Max(0, Lines.Length - 3) : 0;
            ShowPage(now);
        }

        public void ShowPage(long now)
        {
            Display = string.Join("\n", Lines.Skip(Page).Take(3));
            ItemOffset = Links == null ? 0 : Lines.Take(Page).Sum(line => line.Count(c => c == ItemText.Icon));
            var font = FontAssets.MouseText.Value;
            float length = Lines.Skip(Page).Take(3).Max(line => Links == null ? font.MeasureString(line).X : ItemText.Measure(line));
            DisplayWidth = (int)Math.Ceiling(length * Scale) + 32;
            Height = (int)Math.Ceiling(font.LineSpacing * Math.Min(3, Lines.Length - Page) * Scale) + 12;
            if (!Draft) Expires = now + Math.Clamp(1700 + Display.Length * 47, 2700, 6400);
        }
    }

    static readonly Dictionary<Player, Speech> speech = new();
    static readonly List<Rectangle> placed = new();

    static Message SpeechDraft(int id) =>
        HostedBot.GetPlayer(id) is { } bot && speech.TryGetValue(bot, out var s) && s.Draft
            ? new Message(id, false, s.Text) : null;

    internal static void StreamSpeech(Player bot, CancellationToken owner, string text)
    {
        if (bot == null || HostedBot.GetPlayer(bot.whoAmI) != bot) return;
        if (owner.IsCancellationRequested) text = "";
        if (string.IsNullOrWhiteSpace(text) && (!speech.TryGetValue(bot, out var s) || s.Owner != owner)) return;
        SpeechPreview(bot, text);
        if (speech.TryGetValue(bot, out var draft) && draft.Draft) draft.Owner = owner;
    }

    internal static void SpeechPreview(Player bot, string text)
    {
        speech.TryGetValue(bot, out var current);
        if (string.IsNullOrWhiteSpace(text))
        {
            if (current is { Draft: true })
            {
                speech.Remove(bot);
                messageVersion++;
            }
            return;
        }
        if (current is not { Draft: true })
            speech[bot] = current = new Speech { Draft = true };
        current.Text = text;
    }

    internal static void SpeechComplete(Player bot, string text)
    {
        if (string.IsNullOrWhiteSpace(text) || !Multiplayer && HostedBot.GetPlayer(bot.whoAmI) != bot) return;
        Record(bot.whoAmI, false, text, conversation: true);
        if (speech.TryGetValue(bot, out var active) && active.Draft && active.Owner.CanBeCanceled
            && active.Text != "..." && active.Text != text)
        {
            AgentChat.DisplayAttention(bot.whoAmI, text);
            return;
        }
        bool visible = Visible && !Main.hideUI && Config.I.BotBubbles && OnScreen(bot, out _);
        bool mirror = Config.I.MirrorBotChat || !visible;
        if (mirror) AgentChat.DisplayAttention(bot.whoAmI, text);
        if (visible) speech[bot] = new Speech { Text = text, Mirrored = mirror, Expires = Environment.TickCount64 + 4000 };
        else speech.Remove(bot);
    }

    internal static void PlayerSpeech(string text)
    {
        if (!Config.I.PlayerBubbles || string.IsNullOrWhiteSpace(text) || !OnScreen(Main.LocalPlayer, out _)) return;
        speech[Main.LocalPlayer] = new Speech { Text = text, Mirrored = true, Expires = Environment.TickCount64 + 4000 };
    }

    static bool OnScreen(Player player, out Point head)
    {
        head = Vector2.Transform(player.Top - Main.screenPosition, Main.GameViewMatrix.TransformationMatrix).ToPoint();
        if (!player.active || player.dead || !new Rectangle(0, 0, (int)PlayerInput.OriginalScreenSize.X,
                (int)PlayerInput.OriginalScreenSize.Y).Contains(head)) return false;
        head = (head.ToVector2() / Main.UIScale).ToPoint();
        return true;
    }

    static void UpdateSpeech()
    {
        long now = Environment.TickCount64;
        foreach (var (player, s) in speech)
        {
            if (!player.active || (player != Main.LocalPlayer && (Multiplayer ? Main.player[player.whoAmI] : HostedBot.GetPlayer(player.whoAmI)) != player)
                || s.Owner.IsCancellationRequested || !s.Draft && now >= s.Expires && (s.Lines == null || s.Page + 3 >= s.Lines.Length))
            {
                speech.Remove(player);
                if (s.Draft) messageVersion++;
            }
            else if (!s.Draft && now >= s.Expires)
            {
                s.Page += 3;
                s.ShowPage(now);
            }
            else if (s.Draft && s.Text != s.LastText && now >= s.Refresh)
            {
                s.LastText = s.Text;
                s.Refresh = now + 65;
                s.Lines = null;
                messageVersion++;
            }
        }
    }

    void DrawSpeech(SpriteBatch batch)
    {
        if (speech.Count == 0) return;
        placed.Clear();
        if (state.Open) placed.Add(state.WindowBounds);
        long now = Environment.TickCount64;
        var screen = (PlayerInput.OriginalScreenSize / Main.UIScale).ToPoint();
        bool boss = Main.CurrentFrameFlags.AnyActiveBossNPC;
        foreach (var (player, s) in speech)
        {
            if (!(player == Main.LocalPlayer ? Config.I.PlayerBubbles : Config.I.BotBubbles) || !OnScreen(player, out var head)) continue;
            s.Layout(Math.Min(boss ? 228 : 278, Math.Max(60, screen.X - 44)), Config.I.BubbleTextSize / 100f, now);
            int portrait = player != Main.LocalPlayer && (Multiplayer || HostedBot.Count > 1) ? 28 : 0;
            int width = s.DisplayWidth + portrait;
            var box = new Rectangle(Math.Clamp(head.X - width / 2, 6, Math.Max(6, screen.X - width - 6)),
                head.Y - s.Height - 18, width, s.Height);
            if (!Place(ref box, head, screen))
            {
                if (!s.Draft && !s.Mirrored)
                {
                    AgentChat.DisplayAttention(player.whoAmI, s.Text);
                    s.Mirrored = true;
                }
                continue;
            }
            placed.Add(box);
            float alpha = s.Draft ? 1 : Math.Clamp((s.Expires - now) / 280f, 0, 1);
            var rim = player == Main.LocalPlayer ? new Color(60, 133, 126) : new Color(74, 98, 151);
            float opacity = alpha * (Config.I.BubbleOpacity / 100f) * (boss ? .8f : 1);
            DrawBubble(batch, box, head, rim, opacity);
            if (portrait > 0)
                Main.MapPlayerRenderer.DrawPlayerHead(Main.Camera, player, new Vector2(box.X + 22, box.Center.Y - 6),
                    alpha: alpha, scale: .62f, borderColor: Color.Black);
            var at = new Vector2(box.X + 16 + portrait, box.Y + 10);
            var color = (s.Text == "..." ? Color.LightSteelBlue : Color.White) * alpha;
            if (s.Links == null) Utils.DrawBorderString(batch, s.Display, at, color, s.Scale);
            else s.Links.Draw(batch, s.Display, at, color, s.Scale, s.ItemOffset);
        }
    }

    static void DrawBubble(SpriteBatch batch, Rectangle box, Point head, Color rim, float opacity)
    {
        var pixel = TextureAssets.MagicPixel.Value;
        var ink = new Color(4, 7, 17) * opacity;
        var fill = new Color(8, 12, 26) * opacity;
        int x = Math.Clamp(head.X, box.Left + 16, box.Right - 16);
        bool below = box.Top > head.Y;
        int edge = below ? box.Top : box.Bottom;
        void Tail(int offset, int halfWidth, Color color) =>
            batch.Draw(pixel, new Rectangle(x - halfWidth, below ? edge - offset - 2 : edge + offset, halfWidth * 2, 2), color);

        void RoundRect(Rectangle r, int radius, Color color)
        {
            void Ends(int dy, int inset)
            {
                batch.Draw(pixel, new Rectangle(r.Left + inset, r.Top + dy, r.Width - 2 * inset, 2), color);
                batch.Draw(pixel, new Rectangle(r.Left + inset, r.Bottom - dy - 2, r.Width - 2 * inset, 2), color);
            }
            Ends(0, radius);
            Ends(2, radius - 4);
            for (int dy = 4; dy < radius; dy += 2)
                Ends(dy, Math.Max(2, radius - dy - 2));
            batch.Draw(pixel, new Rectangle(r.X, r.Y + radius, r.Width, r.Height - 2 * radius), color);
        }

        RoundRect(box, 12, ink);
        box.Inflate(-2, -2);
        RoundRect(box, 10, rim * opacity);
        box.Inflate(-2, -2);
        RoundRect(box, 8, fill);
        for (int i = 0; i < 4; i++)
        {
            Tail(i * 2, 10 - i * 2, ink);
            Tail(i * 2 - 2, 9 - i * 2, rim * opacity);
            Tail(i * 2 - 4, 8 - i * 2, fill);
        }
    }

    static bool Place(ref Rectangle box, Point head, Point screen)
    {
        for (int side = 0; side < 2; side++)
        {
            if (side == 1) box.Y = head.Y + 58;
            for (int attempt = 0; attempt <= placed.Count; attempt++)
            {
                if (box.Top < 6 || box.Bottom > screen.Y - 6) break;
                bool clear = true;
                foreach (var other in placed)
                {
                    if (!box.Intersects(other)) continue;
                    box.Y = side == 0 ? other.Top - box.Height - 14 : other.Bottom + 14;
                    clear = false;
                    break;
                }
                if (clear) return true;
            }
        }
        return false;
    }
}
