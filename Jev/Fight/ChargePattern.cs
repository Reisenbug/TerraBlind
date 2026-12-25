using System;
using Microsoft.Xna.Framework;

namespace TerraBlind;

internal sealed class ChargePattern
{
    int id = -1, samples, windup, previousLength, misses, chain, chainLength, chains;
    ulong last, since, verifyBy;
    float phase, previousPhase, learnedPhase, speed;
    Vector2 launch;
    readonly Vector2[] recent = new Vector2[3];
    Vector2 acceleration;
    bool candidate;

    internal int InTicks { get; private set; }
    internal float Speed => speed;
    internal float LaunchState { get; private set; }

    internal void Observe(int target, ulong now, float state, Vector2 offset, Vector2 velocity)
    {
        if (id == target && last == now) return;
        if (id != target || last + 1 != now)
        {
            id = target;
            since = now;
            phase = state;
            samples = misses = chain = chains = 0;
            verifyBy = 0;
            candidate = false;
        }
        last = now;
        if (phase != state)
        {
            previousLength = (int)(now - since);
            previousPhase = phase;
            phase = state;
            since = now;
            launch = velocity;
            candidate = previousLength >= 4 && velocity.LengthSquared() > 1 &&
                Vector2.Dot(offset, velocity) > .98f * offset.Length() * velocity.Length();
        }
        int age = (int)(now - since);
        int slot = (int)(now % (ulong)recent.Length);
        acceleration = age >= recent.Length ? (velocity - recent[slot]) / recent.Length : Vector2.Zero;
        recent[slot] = velocity;
        if (candidate && Vector2.DistanceSquared(launch, velocity) > .01f) candidate = false;
        if (candidate && age == 3)
        {
            if (learnedPhase != previousPhase || Math.Abs(previousLength - windup) > 1 ||
                Math.Abs(launch.Length() - speed) > speed * .1f) samples = chain = chains = 0;
            learnedPhase = previousPhase;
            LaunchState = state;
            windup = previousLength;
            speed = launch.Length();
            samples++;
            chain++;
            verifyBy = 0;
            misses = 0;
        }
        if (verifyBy != 0 && (now >= verifyBy || age == 0 && !candidate))
        {
            if (chain > 0)
            {
                chains = chainLength == chain ? chains + 1 : 1;
                chainLength = chain;
                chain = 0;
            }
            verifyBy = 0;
            if (++misses >= 2) samples = chains = 0;
        }
        bool expected = samples >= 2 && phase == learnedPhase && age < windup;
        if (expected) verifyBy = since + (ulong)windup + 5;
        InTicks = expected && !(chains >= 2 && chain == chainLength) ? windup - age : 0;
    }

    internal Vector2 Origin(Vector2 center, Vector2 velocity, int ticks)
    {
        // Steering often changes before lock. Use half the recent acceleration, bounded by observed launch speed.
        var correction = acceleration * ((ticks + 1) * .25f);
        if (correction.LengthSquared() > speed * speed) correction = Vector2.Zero;
        return center + (velocity + correction) * ticks;
    }

    internal Vector2 VelocityAtLock(Vector2 bossAtLock, Vector2 playerAtLock)
    {
        var aim = playerAtLock - bossAtLock;
        return aim == Vector2.Zero ? Vector2.Zero : Vector2.Normalize(aim) * speed;
    }
}
