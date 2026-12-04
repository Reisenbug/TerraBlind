using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

internal static class NavigationGrapple
{
    sealed class Pull
    {
        internal Player Player;
        internal Point Anchor;
        internal int Direction, Type;
        internal float CruiseSpeed;
        internal ulong ShotAt, Deadline, ReleasedAt;
        internal int ProjectileIndex = -1, ProjectileIdentity;
    }

    static Pull active;
    static readonly HashSet<Point> attemptedAnchors = new();
    internal static bool Active => active != null;

    internal static bool TryStart(Player player, Dictionary<(int, int), int> field, int goalX, int approachMargin,
        NavigationHazards.Trap[] traps)
    {
        if (Active || Main.netMode != NetmodeID.SinglePlayer || player.dead || player.wet || player.velocity.Y != 0
            || player.gravDir != 1 || player.mount.Active || player.grapCount != 0 || player.controlHook
            || player.dashType > 0 && player.dashDelay <= 0
            || !VanillaContactRegion.Supported(player.position, player.width, player.height)) return false;
        var item = player.QuickGrapple_GetItemToUse();
        if (item == null || item.shootSpeed <= 0 || item.shoot <= 0 || item.shoot >= ProjectileID.Count
            || !Main.projHook[item.shoot] || item.shoot is 446 or 652 or 865 or 935
            || FindHook(player) >= 0) return false;
        int direction = Math.Sign(goalX * 16 + 8 - player.Center.X);
        float remaining = Math.Abs(goalX * 16 + 8 - player.Center.X);
        float cruise = Math.Max(Math.Abs(player.velocity.X), Math.Max(player.maxRunSpeed, player.accRunSpeed));
        const float pullSpeed = 11f;
        var from = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
        if (direction == 0 || cruise >= pullSpeed || !field.TryGetValue(from, out int before)) return false;
        var state = JevariaCombat.GameMovement.GrappleState(player, findAnchors: true);
        foreach (var candidate in state["anchors"].AsArray())
        {
            var anchor = new Point(candidate["x"].GetValue<int>(), candidate["y"].GetValue<int>());
            if (attemptedAnchors.Contains(anchor)) continue;
            Vector2 offset = new Vector2(anchor.X * 16 + 8, anchor.Y * 16 + 8) - player.Center;
            if (offset.X * direction <= 0 || offset.Y >= 0 || -offset.Y > Math.Abs(offset.X) * .35f) continue;
            int shotTime = (int)Math.Ceiling(offset.Length() / item.shootSpeed);
            float runway = Math.Min(remaining, Math.Min(256, Math.Abs(offset.X) - player.width));
            if (runway - approachMargin <= cruise * shotTime + pullSpeed * 2) continue;
            var end = player.position + new Vector2(runway * direction, 0);
            var endCell = StateSpacePlanner.StandCell(end.X, end.Y);
            if (!field.TryGetValue(endCell, out int after) || after >= before
                || !VanillaContactRegion.ConnectedSupport(player.position, end, player.width, player.height)
                || !SafeTravel(player, end, traps)) continue;

            active = new Pull { Player = player, Anchor = anchor, Direction = direction, Type = item.shoot,
                CruiseSpeed = cruise, ShotAt = Main.GameUpdateCount,
                Deadline = Main.GameUpdateCount + (ulong)shotTime + 6 };
            attemptedAnchors.Add(anchor);
            SetDirection(player, direction);
            Cursor.AimTile(anchor.X, anchor.Y);
            player.controlHook = player.releaseHook = true;
            DiagLog.Write($"[nav-grapple] state=issued anchor={anchor} from={from} route_gain={before - after}");
            return true;
        }
        return false;
    }

    internal static bool Tick(Player player, NavigationHazards.Trap[] traps)
    {
        if (active is not { } pull) return false;
        if (pull.Player != player || player.dead || player.wet || player.mount.Active)
        { Stop(); return false; }
        ulong tick = Main.GameUpdateCount;
        if (pull.ReleasedAt != 0)
        {
            if (player.grapCount != 0 && tick - pull.ReleasedAt <= 2) return true;
            if (player.velocity.Y == 0 || !SafeTravel(player, player.position + player.velocity * 2, traps))
            { Stop(); return false; }
            SetDirection(player, pull.Direction);
            return true;
        }

        int index = pull.ProjectileIndex < 0 ? FindHook(player, pull.Type) : -1;
        if (index >= 0)
        {
            pull.ProjectileIndex = index;
            pull.ProjectileIdentity = Main.projectile[index].identity;
        }
        var hook = OwnedProjectile(pull);
        if (tick > pull.Deadline || hook?.ai[0] == 1
            || (hook == null && tick - pull.ShotAt > 2)
            || !SafeTravel(player, player.position + player.velocity * 2, traps))
        {
            DiagLog.Write($"[nav-grapple] state=aborted anchor={pull.Anchor} elapsed={tick - pull.ShotAt}");
            Stop();
            return false;
        }
        SetDirection(player, pull.Direction);
        if (hook?.ai[0] == 2 && player.grapCount > 0 && player.velocity.X * pull.Direction > pull.CruiseSpeed)
        {
            player.controlJump = player.releaseJump = true;
            pull.ReleasedAt = tick;
            DiagLog.Write($"[nav-grapple] state=jump_release anchor={pull.Anchor} elapsed={tick - pull.ShotAt} vx={player.velocity.X:0.##}");
        }
        return true;
    }

    static bool SafeTravel(Player player, Vector2 end, NavigationHazards.Trap[] traps)
    {
        var start = player.position;
        int samples = Math.Max(1, (int)Math.Ceiling(Vector2.Distance(start, end) / 4));
        for (int i = 0; i <= samples; i++)
        {
            var point = Vector2.Lerp(start, end, i / (float)samples);
            if (!VanillaContactRegion.SafeBody(point, player.width, player.height)
                || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation, point.X / 16, point.Y / 16,
                    player.width / 16f, player.height / 16f)) return false;
        }
        return NavigationHazards.EdgeSafe(traps, start, end, null, null);
    }

    static void SetDirection(Player player, int direction)
    {
        player.controlLeft = direction < 0;
        player.controlRight = direction > 0;
    }

    static int FindHook(Player player, int type = 0)
    {
        for (int i = 0; i < Main.projectile.Length; i++)
            if (Main.projectile[i] is { active: true } hook && hook.owner == player.whoAmI
                && (type == 0 ? Main.projHook[hook.type] : hook.type == type))
                return i;
        return -1;
    }

    static Projectile OwnedProjectile(Pull pull)
    {
        if (pull.ProjectileIndex < 0) return null;
        var hook = Main.projectile[pull.ProjectileIndex];
        return hook.active && hook.owner == pull.Player.whoAmI && hook.type == pull.Type
            && hook.identity == pull.ProjectileIdentity ? hook : null;
    }

    internal static void Stop()
    {
        if (active is not { } pull) return;
        if (OwnedProjectile(pull) is { } hook)
        {
            hook.ai[0] = 1;
            hook.netUpdate = true;
        }
        active = null;
    }

    internal static void Reset()
    {
        Stop();
        attemptedAnchors.Clear();
    }
}
