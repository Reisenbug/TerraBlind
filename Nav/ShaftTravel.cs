using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind;

internal sealed class ShaftTravel
{
    readonly HashSet<(int,int)> attempts = new();
    uint last;
    float startY, peak;
    int rise;
    Point platform;
    int hovering;
    uint catchUntil;
    Point catchAt;
    uint probeTick, retryTick, heldTick;
    Vector2 aim;
    readonly HashSet<(int,int)> probes=new();

    internal bool TryRejump(Player p, Dictionary<(int,int),int> field, NavigationHazards.Trap[] traps,int gx,int gy)
    {
        if (field==null || p.wingsLogic>0 || p.gravDir!=1 || p.wet || p.mount.Active
            || p.grapCount>0 || p.gravity<=0 || p.controlUseItem || p.dead || StateSpacePlanner.IsActive) return false;
        uint now=Main.GameUpdateCount;
        if (p.velocity.Y>0)
        {
            if (probeTick!=0 && now-probeTick<=60 && p.Bottom.Y>(gy+3)*16 && now>catchUntil
                && StateSpacePlanner.TryCatchPlatform(p,traps,out catchAt))
            {
                catchUntil=now+18;
                probeTick=0;
                DiagLog.Write($"[air-reset] feet={p.Bottom/16} support={catchAt}");
            }
            if (now<=catchUntil && p.Bottom.Y<=catchAt.Y*16)
            {
                int dir=PhysicsSimulator.Params.FromPlayer(p).LandingSteer(catchAt.X*16+8-p.Center.X,p.velocity.X,2);
                p.controlLeft=dir<0;
                p.controlRight=dir>0;
                p.controlJump=p.controlDown=false;
                return true;
            }
        }
        if (now<retryTick) return false;
        if (probeTick+1==now)
        {
            bool rose=p.velocity.Y<0;
            DiagLog.Write($"[air-rejump] rose={rose} vy={p.velocity.Y} feet={p.Bottom/16} aim={aim/16}");
            if (!rose) { retryTick=now+60; return false; }
        }
        if (p.velocity.Y==0)
        {
            if (!p.releaseJump || VanillaContactRegion.Supported(p.position,p.width,p.height)
                || !VanillaContactRegion.SafeBody(p.position+Vector2.UnitY*3,p.width,p.height)) return false;
            var origin=StateSpacePlanner.StandCell(p.position.X,p.position.Y);
            if (!field.TryGetValue(origin,out int cost)) return false;
            int forward=Math.Sign(gx-origin.cx);
            if (forward!=0)
            {
                int clear=0;
                for (int i=1;i<=20;i++)
                {
                    var pos=p.position+Vector2.UnitX*(forward*i*8);
                    if (!VanillaContactRegion.SafeBody(pos,p.width,p.height)
                        || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,pos.X/16,pos.Y/16,p.width/16f,p.height/16f)
                        || traps!=null && !NavigationHazards.BodySafe(traps,p.position,pos,p.width,p.height)) break;
                    if (field.TryGetValue(StateSpacePlanner.StandCell(pos.X,pos.Y),out int h) && h<cost) clear=i;
                }
                if (clear>=8 && Math.Abs(gx-origin.cx)>5 && (origin.cy<=gy+3 || clear>=16))
                {
                    p.controlLeft=forward<0;
                    p.controlRight=forward>0;
                    p.controlDown=p.controlJump=false;
                    return true;
                }
            }
            if ((origin.cy<gy+4 || probes.Contains(origin))) return false;
            int best=cost;
            for (int dir=-1;dir<=1;dir++)
            for (int i=1;i<=16;i++)
            {
                if (dir*forward<0 && Math.Abs(gx-origin.cx)>5) break;
                var pos=p.position+new Vector2(dir*i*5,-i*8);
                if (!VanillaContactRegion.SafeBody(pos,p.width,p.height)
                    || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,pos.X/16,pos.Y/16,p.width/16f,p.height/16f)
                    || traps!=null && !NavigationHazards.BodySafe(traps,p.position,pos,p.width,p.height)) break;
                if (i<6 || !field.TryGetValue(StateSpacePlanner.StandCell(pos.X,pos.Y),out int h) || h>=best) continue;
                best=h;
                aim=pos;
            }
            if (best==cost) return false;
            probes.Add(origin);
            probeTick=now;
        }
        else if (heldTick+1!=now || p.velocity.Y>0 || p.jump<=0 || p.position.Y<=aim.Y) return false;
        float dx=aim.X-p.position.X-p.velocity.X*Math.Abs(p.velocity.X)/(2*Math.Max(.01f,p.runSlowdown));
        p.controlLeft=dx<-3;
        p.controlRight=dx>3;
        p.controlJump=true;
        p.controlDown=false;
        heldTick=now;
        return true;
    }
    float alignX;
    uint alignUntil;
    int alignedRise;

    internal bool Tick(Player p, Dictionary<(int,int),int> field, NavigationHazards.Trap[] traps, int gx, int gy)
    {
        if (field == null || p.wingsLogic > 0 || p.mount.Active || p.grapCount > 0 || p.wet || p.gravDir != 1
            || p.gravity <= 0 || StateSpacePlanner.PreserveTerrain || StateSpacePlanner.StepsActive) return false;
        bool grounded = p.velocity.Y == 0 && VanillaContactRegion.Supported(p.position,p.width,p.height);
        int readyRise=0;
        if (grounded && alignUntil>=Main.GameUpdateCount && last+1==Main.GameUpdateCount)
        {
            if (Align(p,traps)) return true;
            if (Math.Abs(alignX-p.Center.X)<5
                && VanillaContactRegion.SafeBody(p.position-new Vector2(0,alignedRise*16),p.width,p.height+alignedRise*16))
                readyRise=alignedRise;
        }
        if (grounded)
        {
            if (!p.releaseJump || Math.Abs(p.velocity.X) > .6f || p.controlUseItem || NavCoordinator.PlatformInventorySlot(p)<0) return false;
            var cell = StateSpacePlanner.StandCell(p.position.X,p.position.Y);
            if (readyRise==0 && attempts.Contains(cell) || !field.TryGetValue(cell,out int cost)) return false;
            var path = MazeWand.TraceFrom(field,cell.cx,cell.cy,gx,gy,maxSteps:24);
            int reach = int.MaxValue;
            if (last + 1 == Main.GameUpdateCount && rise > 0 && peak < rise * 16 && startY - p.Bottom.Y < 5 * 16)
            {
                reach = (int)(peak / 16);
                DiagLog.Write($"[shaft] missed rise={rise} peak={peak / 16:0.##} gained={(startY - p.Bottom.Y) / 16:0.##}");
            }
            rise=readyRise;
            if (rise==0 && gy<cell.cy-5 && path.Exists(v=>v.Item2<=cell.cy-5))
            {
                int best=cost-40;
                alignX=p.Center.X;
                for (int col=cell.cx-4;col<=cell.cx+4;col++)
                {
                    float x=col*16-p.width/2f;
                    if (!VanillaContactRegion.ConnectedSupport(p.position,new Vector2(x,p.position.Y),p.width,p.height)) continue;
                    for (int height=1;height<=Math.Min(reach,Math.Min(22,cell.cy-gy));height++)
                    {
                        var pos=new Vector2(x,p.position.Y-height*16);
                        if (!VanillaContactRegion.SafeBody(pos,p.width,p.height)
                            || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,pos.X/16,pos.Y/16,p.width/16f,p.height/16f)
                            || traps!=null && !NavigationHazards.BodySafe(traps,p.position,pos,p.width,p.height)) break;
                        int y=cell.cy-height;
                        if (height<5 || !field.TryGetValue((col,y),out int h)
                            || !StateSpacePlanner.CanPlaceRealUncached(col,y+1)) continue;
                        int score=h+Math.Abs(col-cell.cx)*6;
                        if (score>=best) continue;
                        best=score;
                        alignX=col*16;
                        rise=height;
                    }
                }
                if (rise>0 && Math.Abs(alignX-p.Center.X)>5)
                {
                    attempts.Add(cell);
                    alignUntil=Main.GameUpdateCount+45;
                    alignedRise=rise;
                    DiagLog.Write($"[shaft-align] from={p.Bottom/16} x={alignX/16} rise={rise}");
                    rise=0;
                    return Align(p,traps);
                }
            }
            foreach (var (x,y) in path)
            {
                if (Math.Abs(x-cell.cx)>3 || y>cell.cy+1) break;
                int height=cell.cy-y;
                if (height>reach || height<=rise || !field.TryGetValue((cell.cx,y),out int h) || h>=cost) continue;
                if (!VanillaContactRegion.SafeBody(p.position-new Vector2(0,height*16),p.width,p.height+height*16)) break;
                if (!MazeWand.PlatformAnchor(cell.cx,y+1)) continue;
                rise=height;
            }
            if (rise<5) return false;
            for (int i=1;i<=rise;i++)
            {
                var pos=p.position-new Vector2(0,i*16);
                if (!AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,pos.X/16,pos.Y/16,p.width/16f,p.height/16f)
                    || traps!=null && !NavigationHazards.BodySafe(traps,p.position,pos,p.width,p.height)) return false;
            }
            attempts.Add(cell);
            platform=default;
            hovering=0;
            startY=p.Bottom.Y;
            peak=0;
            DiagLog.Write($"[shaft] launch={p.Bottom/16} rise={rise}");
            if (PathVisSystem.Enabled)
                PathVisSystem.SetSSPath(new(){(p.Bottom.X,startY,true),(p.Bottom.X,startY-rise*16,false)},new(),p.Bottom.X,startY-rise*16,ttlFrames:40);
        }
        else if (rise==0 || last+1!=Main.GameUpdateCount || p.Bottom.Y>=startY) return false;

        float climbed=startY-p.Bottom.Y;
        peak=Math.Max(peak,climbed);
        float coast=p.velocity.Y<0 ? p.velocity.Y*p.velocity.Y/(2*p.gravity) : 0;
        p.controlJump=grounded || p.jump>0 && climbed+coast<rise*16;
        if (!grounded && p.jump==0 && p.releaseJump && p.AnyExtraJumpUsable()
            && p.velocity.Y>=-1 && climbed+coast+48<rise*16 && platform==default)
            p.controlJump=true;
        p.controlLeft=p.controlRight=p.controlDown=false;
        if (!grounded && p.velocity.Y==0 && climbed>=16 && !p.controlJump)
        {
            if (++hovering>=3 && platform==default && StateSpacePlanner.ExtendSupport(p,traps))
            {
                last=Main.GameUpdateCount;
                return true;
            }
        }
        if (!grounded && !p.controlJump && p.velocity.Y>=0 && climbed>=16 && platform==default)
            StateSpacePlanner.TryCatchPlatform(p,traps,out platform);
        last=Main.GameUpdateCount;
        return true;
    }

    bool Align(Player p,NavigationHazards.Trap[] traps)
    {
        float dx=alignX-p.Center.X;
        if (Math.Abs(dx)<5 && Math.Abs(p.velocity.X)<.6f
            || traps!=null && !NavigationHazards.EdgeSafe(traps,p.position,p.position+Vector2.UnitX*dx,null,null))
        {
            alignUntil=0;
            return false;
        }
        float steer=dx-p.velocity.X*Math.Abs(p.velocity.X)/(2*Math.Max(.01f,p.runSlowdown));
        p.controlLeft=steer<-2;
        p.controlRight=steer>2;
        p.controlJump=p.controlDown=false;
        last=Main.GameUpdateCount;
        return true;
    }
}
