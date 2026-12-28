using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using TerraBlind.JevariaCombat;

namespace TerraBlind;

internal sealed class WingTravel
{
    (int x, int y, int gx, int gy, bool ready)? attempted;
    Vector2 landing;
    float cruiseY;
    bool flying;
    ulong last, deadline;
    readonly BossDash dash = new();
    ulong dashRequest, dashInput;
    int dashDirection;
    float launchX;

    internal void Reset()
    {
        flying = false;
        attempted = null;
    }

    internal bool Follow(Player p, Player leader, int gx, int gy, NavigationHazards.Trap[] traps)
    {
        dash.Observe(p);
        if (leader == null || p.wingsLogic <= 0 || p.wingTime <= 0 || p.mount.Active || p.gravDir != 1
            || p.wet || p.grapCount > 0 || p.controlHook || p.gravity <= 0 || p.dead) return false;
        var target = new Vector2(gx * 16 + 8, (gy + 1) * 16);
        if (Vector2.DistanceSquared(target, leader.Bottom) < 64 * 64) target = leader.Bottom;
        Vector2 delta = target - p.Bottom;
        if (delta.LengthSquared() < 64 * 64 || Vector2.DistanceSquared(p.Bottom, leader.Bottom) < 64 * 64
            || leader.velocity == Vector2.Zero && delta.Y >= -p.height) return false;
        bool grounded = p.velocity.Y == 0 && VanillaContactRegion.Supported(p.position, p.width, p.height);
        if (grounded && (delta.Y >= -p.height || !p.releaseJump)) return false;
        float rise = p.velocity.Y < 0 ? p.velocity.Y * p.velocity.Y / (2 * p.gravity) : 0;
        bool lift = -delta.Y > rise || delta.Y < p.height && p.velocity.Y > 0;
        if (!lift && delta.Y >= p.height && p.velocity.Y >= 0
            && Math.Abs(delta.X) <= p.width + p.velocity.X * p.velocity.X / (2 * Math.Max(.01f, p.runSlowdown))) return false;
        int direction = Math.Abs(delta.X) < p.width ? 0 : Math.Sign(delta.X);
        var step = p.position + p.velocity + new Vector2(direction * p.runAcceleration, lift ? -p.gravity : p.gravity);
        if (!VanillaContactRegion.SafeBody(step, p.width, p.height) || !Allowed(p, p.position, step, traps)) return false;
        if (lift && !VanillaContactRegion.SafeBody(p.position - Vector2.UnitY * 8, p.width, p.height)) return false;
        if (Main.GameUpdateCount > last + 1)
            DiagLog.Write($"[follow-wing] from={p.Bottom} target={target} leader={leader.Bottom} time={p.wingTime}");
        flying = false;
        last = Main.GameUpdateCount;
        p.controlLeft = direction < 0;
        p.controlRight = direction > 0;
        p.controlJump = lift;
        p.controlDown = false;
        if (!grounded && direction != 0 && BossDash.Ready(p)
            && (leader.Bottom.X - p.Bottom.X) * direction > 0)
            TryFollowDash(p, direction, Math.Min(Math.Abs(delta.X), Math.Abs(leader.Bottom.X - p.Bottom.X)), traps);
        return true;
    }

    void TryFollowDash(Player p, int direction, float remaining, NavigationHazards.Trap[] traps)
    {
        ulong tick = Main.GameUpdateCount;
        if (dashInput + 1 != tick || dashDirection != direction)
        {
            float speed = dash.Speed(p);
            float distance = speed * 12;
            if (remaining <= distance + p.width || p.velocity.X * direction < 0) return;
            for (float x = 8; x <= distance; x += 8)
            {
                var at = p.position + new Vector2(direction * x, p.velocity.Y * x / speed);
                if (!VanillaContactRegion.SafeBody(at, p.width, p.height) || !Allowed(p, p.position, at, traps)) return;
            }
            dashRequest = tick;
            dashDirection = direction;
        }
        else if (tick - dashRequest >= 4) return;
        var intent = new DodgeIntent(direction > 0 ? DodgeDirection.Right : DodgeDirection.Left,
            Magnitude.Medium, Magnitude.None, true);
        dash.Apply(p, new ActionResult(intent, intent, null), dashRequest);
        dashInput = tick;
    }

    internal bool Tick(Player p, int gx, int gy, NavigationHazards.Trap[] traps, Dictionary<(int, int), int> field)
    {
        if (p.wingsLogic <= 0 || p.mount.Active || p.gravDir != 1 || p.wet || p.grapCount > 0
            || p.controlHook || p.gravity <= 0 || p.dead) return false;
        bool grounded = p.velocity.Y == 0 && VanillaContactRegion.Supported(p.position, p.width, p.height);
        if (flying && (grounded || Main.GameUpdateCount > last + 1 || Main.GameUpdateCount > deadline
            || p.wingTime <= 0 || (gx * 16 + 8 - launchX) * (landing.X - launchX) < 0))
            flying = false;
        if (!flying)
        {
            if (!grounded || p.wingTime <= 0 || !p.releaseJump) return false;
            var cell = StateSpacePlanner.StandCell(p.position.X, p.position.Y);
            var key = (cell.cx, cell.cy, gx, gy, field != null);
            if (attempted == key) return false;
            attempted = key;
            if (!Plan(p, gx, gy, traps))
            {
                if (field == null || !field.ContainsKey(cell)) return false;
                var route = MazeWand.TraceFrom(field, cell.cx, cell.cy, gx, gy, maxSteps: 96);
                int i = route.Count - 1;
                for (; i > 0; i--)
                {
                    var (x, y) = route[i];
                    if (y >= cell.cy || !WorldGen.SolidTile(x, y + 1)) continue;
                    if (Plan(p, x, y, traps)) break;
                }
                if (i <= 0) return false;
            }
            flying = true;
            launchX = p.Bottom.X;
            deadline = Main.GameUpdateCount + (ulong)(Player.jumpHeight + p.wingTime);
            if (PathVisSystem.Enabled)
                PathVisSystem.SetSSPath(new() { (launchX, p.Bottom.Y, true), (launchX, cruiseY, true),
                    (landing.X, cruiseY, true), (landing.X, landing.Y, false) }, new(), landing.X, landing.Y,
                    ttlFrames: (int)(deadline - Main.GameUpdateCount));
            DiagLog.Write($"[nav-wing] launch={p.Bottom} landing={landing} cruise_y={cruiseY} time={p.wingTime}");
        }
        float dx = landing.X - p.Bottom.X;
        float brake = p.velocity.X * Math.Abs(p.velocity.X) / (2 * Math.Max(.01f, p.runSlowdown));
        float steer = p.Bottom.Y > cruiseY + 16 && p.velocity.Y <= 0 ? launchX - p.Bottom.X : dx;
        int direction = Math.Abs(steer) < 8 ? 0 : Math.Sign(steer - brake);
        float rise = p.velocity.Y < 0 ? p.velocity.Y * p.velocity.Y / (2 * p.gravity) : 0;
        bool jump = grounded || p.Bottom.Y - rise > cruiseY && (Math.Abs(dx) > 8 || p.Bottom.Y > landing.Y);
        var next = p.position + p.velocity;
        if (!Allowed(p, p.position, next, traps))
        {
            flying = false;
            return false;
        }
        p.controlLeft = direction < 0;
        p.controlRight = direction > 0;
        p.controlJump = jump;
        p.controlDown = false;
        last = Main.GameUpdateCount;
        return true;
    }

    static bool Allowed(Player p, Vector2 from, Vector2 to, NavigationHazards.Trap[] traps)
        => AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation, to.X / 16, to.Y / 16, p.width / 16f, p.height / 16f)
            && (traps == null || NavigationHazards.BodySafe(traps, from, to, p.width, p.height));

    bool Plan(Player p, int gx, int gy, NavigationHazards.Trap[] traps)
    {
        float jump = Player.jumpSpeed * Player.jumpHeight + Player.jumpSpeed * Player.jumpSpeed / (2 * p.gravity);
        float speed = Math.Max(p.accRunSpeed, p.GetWingStats(p.wingsLogic).AccRunSpeedOverride);
        float dx = gx * 16 + 8 - p.Bottom.X;
        var offset = new Vector2(p.width / 2f, p.height);
        float targetY = (gy + 1) * 16;
        float climbTime = Math.Max(0, p.Bottom.Y - targetY - jump) / Player.jumpSpeed;
        if (speed <= 0 || Player.jumpSpeed <= 0 || climbTime + Math.Abs(dx) / speed > p.wingTime) return false;
        float x = gx * 16 + 8;
        var target = new Vector2(x, targetY) - offset;
        if (!VanillaContactRegion.Supported(target, p.width, p.height)) return false;
        landing = target + offset;
        if (Math.Abs(p.Bottom.Y - landing.Y) <= jump)
        {
            bool gap = false;
            for (float step = 16; step < Math.Abs(x - p.Bottom.X); step += 16)
            {
                var at = p.position + new Vector2(Math.Sign(dx) * step, 0);
                if (!VanillaContactRegion.SafeBody(at, p.width, p.height)) break;
                if (Collision.SolidCollision(at + Vector2.UnitY * p.height, p.width, (int)jump)) continue;
                gap = true;
                break;
            }
            if (!gap) return false;
        }
        cruiseY = Math.Min(landing.Y, p.Bottom.Y) - p.height;
        var start = p.position;
        var top = new Vector2(start.X, cruiseY - p.height);
        var edge = new Vector2(landing.X - offset.X, top.Y);
        return Clear(start, top) && Clear(top, edge) && Clear(edge, landing - offset);

        bool Clear(Vector2 a, Vector2 b)
        {
            int n = (int)Math.Ceiling(Vector2.Distance(a, b) / 8);
            for (int i = 1; i <= n; i++)
            {
                var at = Vector2.Lerp(a, b, i / (float)n);
                if (!VanillaContactRegion.SafeBody(at, p.width, p.height) || !Allowed(p, a, at, traps)) return false;
            }
            return true;
        }
    }
}
