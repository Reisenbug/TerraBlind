using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind.JevariaCombat;

public sealed class ProjectileAim : IAttackDriver
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<Player, Flight> flights = new();

    internal sealed class Flight(int item, int type, float speed)
    {
        readonly float[] distance = new float[DecisionFacts.DodgeForecastTicks + 1];
        int measured;
        int placements;
        float previousLimit;
        public bool Placed => placements >= 2;
        public float Reach { get; private set; } = float.PositiveInfinity;

        public void ObservePlacement(Vector2 offset, Vector2 aim)
        {
            float length = offset.Length();
            if (length < 64 || aim.Length() < length - 32 ||
                Vector2.Distance(offset, Vector2.Normalize(aim) * length) > 32) return;
            if (aim.Length() <= length + 32)
            {
                placements++;
                if (length > Reach + 32) Reach = float.PositiveInfinity;
                return;
            }
            if (Math.Abs(previousLimit - length) <= 32 && placements > 0)
            {
                placements++;
                Reach = (length + previousLimit) / 2;
            }
            previousLimit = length;
        }
        public bool Matches(int weapon, int projectile) => item == weapon && type == projectile;
        public bool Current(Item weapon, CombatSnapshot snapshot) =>
            Matches(weapon.type, snapshot.ShotProjectileType) && speed == snapshot.ShotSpeed;

        public bool Record(int tick, Vector2 offset, Vector2 direction)
        {
            float forward = Vector2.Dot(offset, direction);
            if (tick >= distance.Length || forward <= distance[tick - 1] ||
                !float.IsFinite(forward) || (offset - direction * forward).LengthSquared() > 1f) return false;
            if (tick > measured && (tick == 1 || tick == 10))
                DiagLog.Write($"[boss_aim] weapon={item} projectile={type} tick={tick} nominal={speed * tick:F1}px measured={forward:F1}px");
            distance[tick] = forward;
            measured = Math.Max(measured, tick);
            return true;
        }

        public bool Solve(Vector2 origin, Vector2 point, Vector2 velocity, float lifetime, out Vector2 aim)
        {
            float gap = Vector2.Distance(origin, point);
            if (Placed)
            {
                aim = point;
                return gap <= Reach;
            }
            for (int i = 1; i <= measured && i <= lifetime; i++)
            {
                var future = point + velocity * i;
                float next = Vector2.Distance(origin, future) - distance[i];
                if (next > 0) { gap = next; continue; }
                aim = point + velocity * (i - 1 + (gap > 0 ? gap / (gap - next) : 0));
                return true;
            }
            return Intercept.TrySolve(origin, point, velocity, speed, out aim, lifetime);
        }
    }

    internal static Flight MatchFlight(Player owner, Item weapon, Projectile projectile) =>
        flights.TryGetValue(owner, out var flight) && flight.Matches(weapon.type, projectile.type) ? flight : null;

    internal static Flight CurrentFlight(Player player, CombatSnapshot snapshot)
    {
        if (!flights.TryGetValue(player, out var flight) || !flight.Current(player.HeldItem, snapshot))
        {
            flights.Remove(player);
            flight = new Flight(player.HeldItem.type, snapshot.ShotProjectileType, snapshot.ShotSpeed);
            flights.Add(player, flight);
        }
        return flight;
    }

    internal static bool Lead(Player player, CombatSnapshot snapshot, Vector2 origin, Vector2 point, out Vector2 aim)
    {
        int type = snapshot.ShotProjectileType;
        ContentSamples.ProjectilesByType.TryGetValue(type, out var shot);
        float lifetime = shot is { timeLeft: > 0 } ? shot.timeLeft / (float)(shot.extraUpdates + 1) : float.PositiveInfinity;
        if (type == ProjectileID.ThornChakram)
            lifetime = Math.Min(lifetime, 30f / ((shot?.extraUpdates ?? 0) + 1));
        return CurrentFlight(player, snapshot).Solve(origin, point, snapshot.Boss.Velocity, lifetime, out aim);
    }

    private bool _weaponSelected;
    private int _previousSlot = -1;
    private int _autoSlot = -1;
    internal string Status { get; private set; } = "idle";

    public int? SelectFirstWeapon(Player player)
    {
        if (_weaponSelected)
        {
            if (_autoSlot >= 0 && player.selectedItem != _autoSlot)
                _autoSlot = -1;
            return null;
        }

        for (int slot = 0; slot < 10; slot++)
        {
            Item item = player.inventory[slot];
            if (item.IsAir || item.damage <= 0 || item.useStyle == ItemUseStyleID.None ||
                item.pick != 0 || item.axe != 0 || item.hammer != 0) continue;
            _weaponSelected = true;
            _previousSlot = player.selectedItem;
            _autoSlot = slot;
            player.selectedItem = slot;
            return slot;
        }
        return null;
    }

    public void RestoreWeapon(Player player)
    {
        if (_autoSlot >= 0 && player.selectedItem == _autoSlot && _previousSlot >= 0)
            player.selectedItem = _previousSlot;
        _weaponSelected = false;
        _previousSlot = _autoSlot = -1;
    }

    public bool TryAttack(Player player, CombatSnapshot snapshot, out Vector2 target)
    {
        target = snapshot.Boss.Center;
        player.controlUseItem = false;
        Status = "no firing solution";
        Item weapon = player.HeldItem;
        int type = snapshot.ShotProjectileType;
        Vector2 origin = player.MountedCenter;
        Vector2 ClosestBossPoint()
        {
            Vector2 halfSize = snapshot.Boss.Size * .5f;
            return Vector2.Clamp(origin, snapshot.Boss.Center - halfSize, snapshot.Boss.Center + halfSize);
        }
        if (type == ProjectileID.None)
        {
            if (!FightCoordinator.CanHitTargetFrom(player, weapon, origin, ClosestBossPoint())) return false;
            ApplyAim(player, weapon, target);
            return true;
        }
        ContentSamples.ProjectilesByType.TryGetValue(type, out var shot);
        if (shot?.aiStyle == ProjAIStyleID.Flail) return TryFlail(player, snapshot.Boss, shot, out target);
        if (weapon.type == ItemID.DartPistol)
        {
            int facing = snapshot.Boss.Center.X >= origin.X ? 1 : -1;
            origin += new Vector2(-4f * facing, -2f * player.gravDir);
        }
        if (type is ProjectileID.ThrowingKnife or ProjectileID.Shuriken)
        {
            if (!TryThrown(origin, snapshot.Boss, shot, snapshot.ShotSpeed, out target)) return false;
        }
        else
        {
            bool CanReach(Vector2 hitPoint, out Vector2 aim)
                => Lead(player, snapshot, origin, hitPoint, out aim)
                    && FightCoordinator.CanHitTargetFrom(player, weapon, origin, aim);
            if (!CanReach(snapshot.Boss.Center, out target) && !CanReach(ClosestBossPoint(), out target))
            {
                // A failed constant-velocity intercept need not stop a cost-free shot.
                if (weapon.consumable || weapon.useAmmo != AmmoID.None || weapon.mana > 0) return false;
                target = snapshot.Boss.Center;
                if (!FightCoordinator.CanHitTargetFrom(player, weapon, origin, target))
                {
                    target = ClosestBossPoint();
                    if (!FightCoordinator.CanHitTargetFrom(player, weapon, origin, target)) return false;
                }
                ApplyAim(player, weapon, target);
                if (player.controlUseItem) Status = "firing at current position";
                return true;
            }
        }
        ApplyAim(player, weapon, target);
        return true;
    }

    private void ApplyAim(Player player, Item weapon, Vector2 target)
    {
        Cursor.AimPx(target.X, target.Y);
        player.controlUseItem = WantsUseInput(player, weapon);
        Status = player.controlUseItem ? "firing" : weapon.shoot == ProjectileID.ThornChakram
            ? "waiting for chakram release" : "releasing attack input";
    }

    internal static bool WantsUseInput(Player player, Item weapon)
        => weapon.shoot == ProjectileID.ThornChakram
            ? player.itemAnimation == 0 && player.releaseUseItem
                && player.ownedProjectileCounts[ProjectileID.ThornChakram] == 0
            : weapon.channel || player.itemAnimation > 0 || player.CanAutoReuseItem(weapon) || player.releaseUseItem;

    static bool TryThrown(Vector2 origin, CombatEntity boss, Projectile shot, float speed, out Vector2 aim)
    {
        aim = boss.Center;
        if (shot == null) return false;
        var reach = (boss.Size + new Vector2(shot.width, shot.height)) * .5f;
        float drag = 1, horizontal = 0, drop = 0, fall = 0;
        for (int frame = 1; frame <= 60; frame++)
        {
            if (frame >= 20) { drag *= .97f; fall += .4f; }
            horizontal += drag;
            drop += fall;
            Vector2 offset = boss.Center + boss.Velocity * frame - origin - new Vector2(0, drop);
            var launch = new Vector2(offset.X / horizontal, offset.Y / frame).SafeNormalize(Vector2.UnitX) * speed;
            if (fall + launch.Y > 16 || Math.Abs(launch.X * horizontal - offset.X) > reach.X
                || Math.Abs(launch.Y * frame - offset.Y) > reach.Y) continue;
            Vector2 point = origin - new Vector2(shot.width, shot.height) * .5f, velocity = launch;
            for (int tick = 1; tick <= frame; tick++)
            {
                if (tick >= 20) { velocity.X *= .97f; velocity.Y += .4f; }
                var next = point + velocity;
                if (!Collision.CanHitLine(point, shot.width, shot.height, next, shot.width, shot.height)) break;
                if (tick == frame) { aim = origin + launch * 40f; return true; }
                point = next;
            }
        }
        return false;
    }

    bool TryFlail(Player player, CombatEntity boss, Projectile shot, out Vector2 aim)
    {
        aim = boss.Center;
        var (frames, speed) = shot.type switch
        {
            ProjectileID.Mace or ProjectileID.FlamingMace => (13, 12f),
            ProjectileID.BallOHurt => (15, 14f), ProjectileID.TheMeatball => (15, 15f),
            ProjectileID.BlueMoon => (15, 16f), ProjectileID.Sunfury => (15, 17f),
            ProjectileID.TheDaoofPow => (13, 21f), ProjectileID.DripplerFlail => (13, 22f),
            ProjectileID.FlowerPow => (13, 23f), _ => (10, 24f)
        };
        Vector2 origin = player.MountedCenter;
        bool clear = Intercept.TrySolve(origin, boss.Center, boss.Velocity - player.velocity,
            speed * player.GetTotalAttackSpeed(DamageClass.Melee), out aim, frames)
            && Collision.CanHitLine(origin, 4, 4, boss.Center, 4, 4);
        Projectile active = null;
        if (player.ownedProjectileCounts[shot.type] > 0 || shot.type == ProjectileID.FlamingMace && player.ownedProjectileCounts[ProjectileID.Mace] > 0)
            foreach (var candidate in Main.projectile)
                if (candidate.active && candidate.owner == player.whoAmI && (candidate.type == shot.type
                    || shot.type == ProjectileID.FlamingMace && candidate.type == ProjectileID.Mace)) { active = candidate; break; }
        if (active == null && !clear || active != null && active.ai[0] != 0f)
        {
            Status = active == null ? "flail out of reach" : "flail in flight or retracting";
            return false;
        }
        Cursor.AimPx(aim.X, aim.Y);
        player.controlUseItem = active == null || !clear;
        Status = player.controlUseItem ? "spinning flail" : "releasing flail";
        return true;
    }

    public void Release(Player player) { }
}

