using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.Graphics.Shaders;
using Terraria.ModLoader;
using TerraBlind.JevariaCombat;

namespace TerraBlind;

public sealed class ArenaObserver : ModSystem
{
    sealed class ScreenRing(Effect effect, EffectParameter center, EffectParameter radius, EffectParameter clock, EffectParameter camera)
    {
        internal readonly RingTrack Track = new(rendered: true);
        (Vector2 Center, float Radius, float Time, Vector2 Camera)? last;

        internal void Read(ulong tick)
        {
            if (effect.IsDisposed) return;
            var sample = (Center: center.GetValueVector2(), Radius: radius.GetValueSingle(), clock?.GetValueSingle() ?? 0,
                camera?.GetValueVector2() ?? Vector2.Zero);
            // Shader values persist after the final draw. Only a change proves a new frame.
            if (last == sample) return;
            if (last.HasValue) Track.Update(sample.Center, sample.Radius, tick);
            last = sample;
        }

        internal static ScreenRing Bind(Effect effect)
        {
            EffectParameter center = null, radius = null, time = null, camera = null;
            bool player = false, arena = false;
            foreach (var param in effect.Parameters)
            {
                if (param.ParameterType != EffectParameterType.Single || param.RowCount != 1) continue;
                string name = param.Name.Replace("_", "").ToLowerInvariant();
                if (name.StartsWith("u")) name = name[1..];
                if (param.ColumnCount == 1)
                {
                    if (name is "time" or "globaltime") time = param;
                    if (name is "radius" or "arenaradius" or "boundaryradius" or "saferadius" or "circleradius")
                    {
                        radius = param;
                        arena |= name is "arenaradius" or "boundaryradius" or "saferadius";
                    }
                }
                if (param.ColumnCount != 2) continue;
                if (name is "screenposition" or "cameraposition") camera = param;
                if (name is "playerposition" or "playercenter") player = true;
                if (name is "center" or "centerposition" or "anchorpoint" or "circlecenter" or "arenacenter" or "worldcenter")
                    center = param;
            }
            return center != null && radius != null && (arena || player && camera != null)
                ? new ScreenRing(effect, center, radius, time, camera) : null;
        }
    }

    sealed class Segments
    {
        internal readonly List<Vector2> Points = new();
        internal readonly RingTrack Track = new();
    }

    static readonly HashSet<Effect> inspected = new();
    static readonly List<ScreenRing> screens = new();
    static readonly Dictionary<int, Segments> groups = new();
    static ulong requested, nextScan, nextBind;

    public override void OnWorldUnload()
    {
        inspected.Clear();
        screens.Clear();
        groups.Clear();
        requested = nextScan = nextBind = 0;
    }

    public override void PostDrawInterface(SpriteBatch spriteBatch)
    {
        ulong now = Main.GameUpdateCount;
        if (Main.gameMenu || requested == 0 || now - requested > 24) return;
        if (now >= nextBind)
        {
            nextBind = now + 60;
            foreach (var data in GameShaders.Misc.Values)
                if (data?.Shader is { IsDisposed: false } fx && inspected.Add(fx) && ScreenRing.Bind(fx) is { } found)
                    screens.Add(found);
        }
        foreach (var ring in screens) ring.Read(now);
    }

    internal static SafeCircle? Find(Player player, NPC boss)
    {
        ulong now = requested = Main.GameUpdateCount;
        if (now >= nextScan)
        {
            nextScan = now + 3;
            foreach (var group in groups.Values) group.Points.Clear();
            foreach (var shot in Main.ActiveProjectiles)
            {
                if (shot.friendly || shot.hide || shot.alpha >= 255) continue;
                if (!groups.TryGetValue(shot.type, out var group)) groups.Add(shot.type, group = new());
                group.Points.Add(shot.Center);
            }
            foreach (var group in groups.Values)
                if (RingTrack.Fit(group.Points) is { } circle)
                    group.Track.Update(circle.Center, circle.Radius, now);
        }
        SafeCircle? best = null;
        void Consider(SafeCircle? candidate, string source)
        {
            if (candidate is not { } zone || zone.Radius <= 0 || zone.Radius >= best?.Radius ||
                Vector2.Distance(zone.Center, player.Center) > zone.Radius + 1600 ||
                Vector2.Distance(zone.Center, boss.Center) > zone.Radius + 2400) return;
            best = zone;
            if (now % 120 == 0)
                DiagLog.Write($"[arena] actor={player.whoAmI} source={source} center={zone.Center} radius={zone.Radius:F1} age={now - zone.Tick}");
        }
        foreach (var ring in screens) Consider(ring.Track.Current(now), "shader");
        foreach (var group in groups.Values) Consider(group.Track.Current(now), "segments");
        return best;
    }
}
