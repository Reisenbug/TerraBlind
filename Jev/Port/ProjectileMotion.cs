using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind.JevariaCombat;

internal static class ProjectileMotion
{
    readonly record struct Sample(AgentProjectileEvidence Instance, uint Tick, Vector2 Center, Vector2 Direction,
        Vector2 Velocity, bool Beam);

    static readonly Sample[] previous = new Sample[Main.maxProjectiles];
    static readonly List<BeamSweep> beams = new();
    static readonly List<string> names = new();
    static uint sampledAt = uint.MaxValue;
    internal static List<BeamSweep> Beams => beams;
    internal static string BeamName(int index) => names[index];

    internal static void Reset()
    {
        Array.Clear(previous);
        beams.Clear();
        names.Clear();
        sampledAt = uint.MaxValue;
    }

    internal static Vector2 Velocity(Projectile shot)
    {
        ref var sample = ref previous[shot.whoAmI];
        return sample.Tick == Main.GameUpdateCount && sample.Instance == shot.GetGlobalProjectile<AgentProjectileEvidence>()
            ? sample.Velocity : shot.velocity * shot.MaxUpdates;
    }

    internal static bool IsBeam(Projectile shot)
    {
        ref var sample = ref previous[shot.whoAmI];
        return sample.Beam && sample.Tick == Main.GameUpdateCount && sample.Instance == shot.GetGlobalProjectile<AgentProjectileEvidence>();
    }

    internal static void Observe()
    {
        if (sampledAt == Main.GameUpdateCount) return;
        sampledAt = Main.GameUpdateCount;
        beams.Clear();
        names.Clear();
        foreach (var shot in Main.ActiveProjectiles)
        {
            if (!shot.hostile || shot.damage <= 0) continue;
            ref var last = ref previous[shot.whoAmI];
            var instance = shot.GetGlobalProjectile<AgentProjectileEvidence>();
            bool tracked = instance == last.Instance && sampledAt - last.Tick == 1;
            var step = tracked ? shot.Center - last.Center : Vector2.Zero;
            var velocity = ShotMotion.PerTick(shot.velocity, shot.MaxUpdates, step);
            var dir = shot.velocity.SafeNormalize(Vector2.Zero);
            bool beam = false;
            if (shot.ModProjectile != null && Math.Abs(shot.velocity.LengthSquared() - 1) < .02f &&
                Measure(shot, dir, out float length, out float radius))
            {
                float turn = tracked ? MathHelper.WrapAngle(dir.ToRotation() - last.Direction.ToRotation()) : 0;
                beams.Add(new(shot.Center, step, dir, turn, length, radius));
                names.Add(shot.Name);
                if (!last.Beam || !tracked)
                    DiagLog.Write($"[beam] {shot.Name} length={length:F0} radius={radius:F1}");
                beam = true;
            }
            last = new(instance, sampledAt, shot.Center, dir, velocity, beam);
        }
    }

    static bool Measure(Projectile shot, Vector2 dir, out float length, out float radius)
    {
        var side = new Vector2(-dir.Y, dir.X);
        bool Hit(float distance, float offset = 0)
        {
            var point = shot.Center + dir * distance + side * offset;
            return shot.ModProjectile.Colliding(shot.Hitbox, new Rectangle((int)point.X - 1, (int)point.Y - 1, 2, 2)) == true;
        }
        length = radius = 0;
        float near = Math.Max(80, shot.width);
        if (!Hit(near) || !Hit(2 * near) || Hit(-near) || Hit(near, near) || Hit(near, -near)) return false;
        length = 2 * near;
        for (float step = 4096; step >= 4; step /= 2)
            if (Hit(length + step)) length += step;
        for (float step = near / 2; step >= .5f; step /= 2)
            if (Hit(near, radius + step)) radius += step;
        return true;
    }
}
