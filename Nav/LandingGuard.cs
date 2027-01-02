using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

internal static class LandingGuard
{
    static readonly ConditionalWeakTable<NavigationHazards.Trap[], HashSet<Point>> attempted = new();

    internal static bool Brake(Player p, List<PhysicsSimulator.ControlInput> frames)
    {
        if (!RecedingNav.Active || p.velocity.Y <= 0 || p.gravDir != 1 || p.wet
            || Math.Abs(p.velocity.X) <= p.runSlowdown || frames.Count == 0) return false;
        var target = frames.FindLast(static input => input.Place);
        if (!target.Place || p.Bottom.Y > target.PlaceCy * 16) return false;
        float x = target.PlaceCx * 16 + 8;
        var end = frames[^1];
        float gap = target.PlaceCy * 16 - end.Py - p.height;
        bool fallingShort = end.Vy > 0 && gap > 16 && gap <= 6 * end.Vy
            && target.PlaceCy * 16 - p.Bottom.Y <= 12 * p.maxFallSpeed;
        if (!fallingShort && Math.Abs(gap) > 16
            || Math.Abs(end.Px + p.width / 2f - x) >= p.width / 2f + 8) return false;
        int steer = PhysicsSimulator.Params.FromPlayer(p).LandingSteer(x-p.Center.X,p.velocity.X);
        if (steer*p.velocity.X >= 0) return false;
        p.controlLeft = steer < 0;
        p.controlRight = steer > 0;
        DiagLog.Write($"[landing-brake] target=({target.PlaceCx},{target.PlaceCy}) feet={p.Bottom/16} vx={p.velocity.X:0.##}");
        return true;
    }

    internal static bool Safe(Player p, NavigationHazards.Trap[] traps)
    {
        if (p.velocity.Y != 0 || p.wet || p.mount.Active || p.gravDir != 1 || p.grapCount > 0
            || StateSpacePlanner.ExecRunning || StateSpacePlanner.PreserveTerrain || RecedingNav.HazardRecoveryActive
            || RecedingNav.DisplayGoal is not { } goal || RecedingNav.HazardSnapshot is not { } known
            || !VanillaContactRegion.Supported(p.position,p.width,p.height)
            || !AgentTools.ControlAllows(ControlBehavior.Mining,ControlChannels.ItemUse,delegated:true)) return true;

        foreach (var trap in traps)
        {
            bool elevated = Math.Abs(p.Bottom.Y-(trap.Y+1)*16)<=64
                && Math.Abs(p.Center.X-(trap.X*16+8))<=48;
            if (trap.Type != TileID.PressurePlates || !elevated && (Math.Abs(p.Bottom.Y-(trap.Y+1)*16)>1
                || (p.Center.X-(trap.X*16+8))*(goal.X-trap.X)>0)
                || AgentTools.Control.PressurePlateDisarmForbiddenAt(trap.X,trap.Y)
                || AgentTools.Control.ForbiddenAt(ControlBehavior.Mining,trap.X,trap.Y)
                || !NavigationHazards.EditSafe(traps,trap.X,trap.Y)) continue;
            var plate = new Point(trap.X,trap.Y);
            var seen = attempted.GetOrCreateValue(known);
            if (seen.Contains(plate)) continue;
            for (int i=0;i<10;i++)
            {
                var pick=p.inventory[i];
                if (pick.IsAir || pick.pick<=0 || DigTable.CostFrames(trap.X,trap.Y,p,pick)>=DigTable.Unmineable) continue;
                if (Reach.CanMine(p,trap.X,trap.Y,pick))
                {
                    if (!NavigationHazards.CoastSafe(known,p.position,p.velocity.X,p.width,p.height)) continue;
                }
                else
                {
                    if (elevated) continue;
                    float stop = p.Center.X<trap.X*16+8 ? trap.X*16-p.width-24 : (trap.X+1)*16+24;
                    if (!NavigationHazards.TryPlanShortWalk(p,stop,known,out var walk)) continue;
                    var end=walk.Steps[0];
                    if (!Reach.CanMineFrom(new Vector2(end.LandPx,end.LandPy),p.width,p.height,trap.X,trap.Y,pick.tileBoost)) continue;
                }
                seen.Add(plate);
                DiagLog.Write($"[landing-guard] disarm before crossing at={p.Bottom/16} plate={plate}");
                return false;
            }
        }
        return true;
    }
}
