using System;
using System.Collections.Generic;
using System.IO;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader;
using Terraria.UI;
using TerraBlind.JevariaCombat;
using FilePath = System.IO.Path;

namespace TerraBlind;

public sealed class BattleOverlay : ModSystem
{
    const int Horizon = JevariaCombat.DecisionFacts.DodgeForecastTicks;
    static readonly string[] Layers = { "Overlay", "Target", "Charge", "Shots", "Hazards", "Movement", "Countdown" };
    static readonly Color Amber = new(255, 184, 78);
    static readonly Color Mint = new(86, 255, 174);
    static readonly Dictionary<int, Forecast> forecasts = new();
    static string Settings => FilePath.Combine(Main.SavePath, "TerraBlindAgent", "battle-overlay.txt");
    static int mask;
    ModKeybind toggle;

    sealed class Forecast
    {
        public Player Player;
        public NPC Boss;
        public ulong Tick;
        public int Charge, Next;
        public float Speed;
        public Vector2 Origin;
        public string Attack;
        public readonly Vector2[] Buffer = new Vector2[Horizon];
        public Vector2[] Path;
        public JevariaCombat.SafeCircle? Zone;
    }

    internal static bool On(int layer) => (mask & (1 << layer)) != 0;
    static string Text(string key) => Language.GetTextValue("Mods.TerraBlind.BattleOverlay." + key);
    internal static string Label(int layer) => Text(Layers[layer]) + " · " + Text(On(layer) ? "On" : "Off");

    public override void Load()
    {
        if (Main.dedServ) return;
        toggle = KeybindLoader.RegisterKeybind(Mod, "BattleOverlay", "None");
        mask = (1 << Layers.Length) - 2;
        try
        {
            if (File.Exists(Settings) && int.TryParse(File.ReadAllText(Settings), out int saved)
                && saved >= 0 && saved < 1 << Layers.Length) mask = saved;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { Mod.Logger.Warn(e.Message); }
    }

    internal static void Toggle(int layer)
    {
        mask ^= 1 << layer;
        if (!On(0)) forecasts.Clear();
        try
        {
            Directory.CreateDirectory(FilePath.GetDirectoryName(Settings));
            File.WriteAllText(Settings, mask.ToString());
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { DiagLog.Write($"[battle_overlay] {e.Message}"); }
    }

    public override void OnWorldUnload()
    {
        forecasts.Clear();
        ProjectileMotion.Reset();
    }

    public override void PostUpdateInput()
    {
        if (Main.gameMenu || !Main.hasFocus || Main.drawingPlayerChat || Main.editSign || Main.editChest
            || PlayerInput.WritingText || Main.CurrentInputTextTakerOverride != null || toggle?.JustPressed != true) return;
        Toggle(0);
    }

    static Forecast For(Player p)
    {
        if (!forecasts.TryGetValue(p.whoAmI, out var f)) forecasts[p.whoAmI] = f = new();
        return f;
    }

    internal static Vector2[] Path(Player p) => On(0) && (On(2) || On(3) || On(4) || On(5)) ? For(p).Buffer : null;

    internal static void Observe(Player p, NPC boss, int eta, ChargePattern pattern, string nextAttack, int nextEta, Vector2[] path,
        JevariaCombat.SafeCircle? zone)
    {
        if (!On(0)) return;
        var f = For(p);
        f.Tick = Main.GameUpdateCount;
        f.Player = p;
        f.Boss = boss;
        f.Charge = eta;
        f.Speed = pattern.Speed;
        if (eta > 0) f.Origin = pattern.Origin(boss.Center, boss.velocity, eta - 1);
        f.Attack = nextAttack;
        f.Next = nextEta;
        f.Path = path;
        f.Zone = zone;
    }

    static Forecast Focus()
    {
        var selected = HostedBot.ViewedPlayer ?? AgentPanel.ChatRecipient;
        Forecast first = null;
        foreach (var f in forecasts.Values)
        {
            if (Main.GameUpdateCount - f.Tick > 1 || f.Player is not { active: true, dead: false }
                || f.Boss is not { active: true }) continue;
            if (f.Player == selected) return f;
            first ??= f;
        }
        return first;
    }

    public override void ModifyInterfaceLayers(List<GameInterfaceLayer> layers)
    {
        int index = layers.FindIndex(layer => layer.Name == "Vanilla: Entity Health Bars");
        if (index < 0) index = layers.FindIndex(layer => layer.Name == "Vanilla: Mouse Text");
        if (index >= 0) layers.Insert(index, new LegacyGameInterfaceLayer("TerraBlind: Battle overlay", Draw, InterfaceScaleType.UI));
    }

    static bool Draw()
    {
        if (!On(0) || Main.gameMenu || Main.hideUI || Main.mapFullscreen || Main.ingameOptionsWindow
            || forecasts.Count == 0 || Focus() is not { } f) return true;
        var batch = Main.spriteBatch;
        var pixel = TextureAssets.MagicPixel.Value;
        var dot = new Rectangle(0, 0, 1, 1);
        var screen = PlayerInput.OriginalScreenSize / Main.UIScale;
        var matrix = Main.GameViewMatrix.TransformationMatrix;
        Vector2 Ui(Vector2 point) => Vector2.Transform(point - Main.screenPosition, matrix) / Main.UIScale;
        void Line(Vector2 a, Vector2 b, float width, Color color, float dash = 0)
            => Stroke(Ui(a), Ui(b), width, color, dash);
        void Stroke(Vector2 start, Vector2 end, float width, Color color, float dash = 0)
        {
            var delta = end - start;
            float length = delta.Length();
            if (!float.IsFinite(length) || length < .5f) return;
            var unit = delta / length;
            float angle = delta.ToRotation();
            float step = dash > 0 ? Math.Max(dash * 1.7f, length / 128) : length;
            for (float at = 0; at < length; at += step)
                batch.Draw(pixel, start + unit * at, dot, color, angle, new Vector2(0, .5f),
                    new Vector2(Math.Min(length - at, dash > 0 ? dash : length), width), SpriteEffects.None, 0);
        }

        var boss = f.Boss;
        var player = f.Player;
        if (On(4) && f.Zone is { } zone)
        {
            var offset = player.Center - zone.Center;
            float margin = zone.Radius - offset.Length();
            int first = f.Path == null ? 0 : zone.Trace(f.Path).First;
            var color = margin <= 0 ? Color.Tomato : first > 0 ? Amber : Mint;
            var label = Language.GetTextValue("Mods.TerraBlind.BattleOverlay.Margin", (int)MathF.Floor(margin / 16f));
            var anchor = new Vector2(screen.X / 2 + 18, screen.Y - 148);
            var mini = anchor - new Vector2(FontAssets.MouseText.Value.MeasureString(label).X * .48f + 24, 0);
            Vector2 edge = Ui(zone.Center + Vector2.UnitX * zone.Radius);
            Vector2 marker = mini + Vector2.UnitX * 14;
            for (int i = 1; i <= 128; i++)
            {
                var unit = (MathF.Tau * i / 128).ToRotationVector2();
                var next = Ui(zone.Center + unit * zone.Radius);
                if (Math.Max(edge.X, next.X) >= 0 && Math.Min(edge.X, next.X) <= screen.X &&
                    Math.Max(edge.Y, next.Y) >= 0 && Math.Min(edge.Y, next.Y) <= screen.Y)
                    Stroke(edge, next, 2, color * .85f, 10);
                edge = next;
                if (i % 4 != 0) continue;
                var tip = mini + unit * 14;
                Stroke(marker, tip, 4, Color.Black * .7f);
                Stroke(marker, tip, 2, color);
                marker = tip;
            }
            var point = mini + offset * (14 / Math.Max(zone.Radius, offset.Length() * .75f));
            batch.Draw(pixel, point, dot, Color.Black, 0, new Vector2(.5f), 7, SpriteEffects.None, 0);
            batch.Draw(pixel, point, dot, color, 0, new Vector2(.5f), 5, SpriteEffects.None, 0);
            Utils.DrawBorderString(batch, label, anchor, color, .96f, .5f, .5f);
            if (first > 0)
            {
                var exit = Ui(f.Path[first - 1]);
                Stroke(exit - new Vector2(5), exit + new Vector2(5), 3, Color.Tomato);
                Stroke(exit - new Vector2(5, -5), exit + new Vector2(5, -5), 3, Color.Tomato);
            }
        }
        if ((uint)boss.target < Main.maxPlayers && Main.player[boss.target] is { active: true, dead: false } target)
        {
            if (On(1))
            {
                string label = Language.GetTextValue("Mods.TerraBlind.BattleOverlay.Focused", target.name);
                Utils.DrawBorderString(batch, label, new Vector2(screen.X / 2, screen.Y - 180),
                    target == player ? Amber : Color.LightSkyBlue, .95f, .5f, .5f);
            }
            if (On(2) && f.Charge is > 0 and <= Horizon && f.Speed > 0)
            {
                int delay = f.Charge - 1;
                var origin = f.Origin;
                var lockPoint = f.Path != null && target == player
                    ? f.Path[delay] : target.Center + target.velocity * delay;
                var end = origin + (lockPoint - origin).SafeNormalize(Vector2.Zero) * f.Speed * (Horizon - delay);
                float urgency = 1f - delay / (float)Horizon;
                Line(origin, end, 12, Amber * (.25f * urgency));
                Line(origin, end, 2.5f, Amber * urgency, 12);
            }
        }

        void Box(Vector2 position, Vector2 size, Color tint)
        {
            Vector2 a = Ui(position - size / 2), b = Ui(position + size / 2);
            var rect = new Rectangle((int)Math.Min(a.X, b.X), (int)Math.Min(a.Y, b.Y),
                (int)Math.Abs(b.X - a.X), (int)Math.Abs(b.Y - a.Y));
            batch.Draw(pixel, rect, tint * .25f);
            for (int i = 0; i < 4; i++)
            {
                var corner = new Vector2(i < 2 ? rect.Left : rect.Right, i % 2 == 0 ? rect.Top : rect.Bottom);
                var dx = new Vector2((i < 2 ? 1 : -1) * Math.Min(rect.Width / 2, 8), 0);
                var dy = new Vector2(0, (i % 2 == 0 ? 1 : -1) * Math.Min(rect.Height / 2, 8));
                Stroke(corner, corner + dx, 5, Color.Black * .8f);
                Stroke(corner, corner + dy, 5, Color.Black * .8f);
                Stroke(corner, corner + dx, 3, tint);
                Stroke(corner, corner + dy, 3, tint);
            }
        }
        int arrival = Horizon + 1;
        bool onPath = false;
        string incoming = null;
        Projectile source = null;
        BeamSweep? sweep = null;
        void Consider(int planned, int straight, string name, Projectile shot, BeamSweep? beam)
        {
            int tick = planned >= 0 ? planned : straight;
            if (tick < 0 || (planned < 0 && onPath) || ((planned >= 0) == onPath && tick >= arrival)) return;
            arrival = tick;
            onPath = planned >= 0;
            incoming = name;
            source = shot;
            sweep = beam;
        }
        if (On(3) || On(4))
        {
            var body = new CombatEntity(player.whoAmI, player.name, player.Center, player.velocity, player.Size, 0);
            foreach (var shot in Main.ActiveProjectiles)
            {
                if (!shot.hostile || shot.damage <= 0 || ProjectileMotion.IsBeam(shot)) continue;
                var center = Ui(shot.Center);
                var velocity = ProjectileMotion.Velocity(shot);
                if (On(4) && (velocity.LengthSquared() < 1 ||
                    shot.GetGlobalProjectile<AgentProjectileEvidence>().BossOrigin?.HazardType == shot.type))
                {
                    var size = Ui(shot.position + shot.Size) - Ui(shot.position);
                    batch.Draw(pixel, center, dot, Color.Tomato * .24f, 0, new Vector2(.5f), size, SpriteEffects.None, 0);
                }
                if (!On(3)) continue;
                int linear = DecisionFacts.FramesUntilContact(shot.Center - body.Center, velocity - body.Velocity,
                    (shot.Size + body.Size) * .5f, Horizon);
                var entity = new CombatEntity(shot.whoAmI, null, shot.Center, velocity, shot.Size, shot.damage);
                int pathHit = f.Path == null ? linear : DecisionFacts.TraceContact(entity, body, f.Path, Horizon + 1);
                if (linear >= 0 || pathHit >= 0) Consider(pathHit, linear, shot.Name, shot, null);
            }
            if (On(3))
                for (int i = 0; i < ProjectileMotion.Beams.Count; i++)
                {
                    var beam = ProjectileMotion.Beams[i];
                    int linear = beam.Contact(body.Center, body.Velocity, body.Size, Horizon);
                    int pathHit = f.Path == null ? linear : beam.Contact(body.Center, body.Velocity, body.Size, Horizon, f.Path);
                    Consider(pathHit, linear, ProjectileMotion.BeamName(i), null, beam);
                }
        }
        if (incoming != null)
        {
            var predicted = player.Center + player.velocity * arrival;
            var planned = arrival > 0 && f.Path != null ? f.Path[arrival - 1] : predicted;
            var impact = onPath ? planned : predicted;
            if (source != null) Box(source.Center, source.Size + new Vector2(8), Amber);
            if (sweep is { } laser)
            {
                var (a, b) = laser.Segment(arrival);
                float width = Vector2.Distance(Ui(a), Ui(a + Vector2.UnitX * laser.Radius * 2));
                Line(a, b, width, Color.Tomato * .32f);
            }
            Box(impact, player.Size, Color.Tomato);
            if (On(5) && !onPath) Box(planned, player.Size, Mint);
            string state = Text(!onPath ? "Evading" : f.Path == null ? "IfUnchanged" : "Collision");
            string label = $"{incoming}   {arrival / 60f:0.00} s   {state}";
            Utils.DrawBorderString(batch, label, new Vector2(screen.X / 2, screen.Y - 215),
                onPath ? Color.Salmon : Mint, 1.05f, .5f, .5f);
        }
        if (On(5) && f.Path != null && incoming == null && Vector2.DistanceSquared(f.Path[^1], player.Center) > 48 * 48)
        {
            Box(f.Path[^1], player.Size, Mint * .8f);
            var position = Ui(f.Path[^1]) - new Vector2(0, 33);
            Utils.DrawBorderString(batch, $"+{Horizon / 60f:0.0} s", position, Mint, .85f, .5f, .5f);
        }
        if (On(6) && (f.Charge > 0 || f.Next is > 0 and <= Horizon && !string.IsNullOrEmpty(f.Attack)))
        {
            int ticks = f.Charge > 0 ? f.Charge : f.Next;
            string move = f.Charge > 0 ? Text("Charge") : f.Attack;
            string label = $"{player.name}  ·  {move}  ~{ticks / 60f:0.00} s";
            float width = FontAssets.MouseText.Value.MeasureString(label).X;
            float scale = Math.Min(.87f, screen.X * .55f / width);
            Utils.DrawBorderString(batch, label, new Vector2(screen.X / 2, screen.Y - 110), Amber, scale, .5f, .5f);
        }
        return true;
    }
}
