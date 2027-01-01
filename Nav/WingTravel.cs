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
    float bestDistance;
    ulong lastProgress;
    uint observedTick;
    float previousFuel, burnRate=1;
    int wingType;
    bool falling, touchdown;
    int levelTicks;
    float levelFuel, levelX, levelY, tilesPerFuel;
    bool airborneTarget;
    ulong nextSurvey;
    readonly HashSet<Point> ascents=new();
    uint climbedAt, climbStarted;
    float climbX, climbY;
    internal bool Steering => corridor.Count>0 && steeringTick+1==Main.GameUpdateCount;
    int suspended;
    readonly HashSet<Point> surveyed = new();
    readonly Dictionary<(Point start,Point end),int> departures = new();
    readonly HashSet<Point> usedStarts = new();
    Vector2 reference;
    uint referenceTick, settleUntil;

    float FlightTicks(Player p) => p.wingTime/burnRate;
    ulong steeringTick, retryAfter;

    internal void Reset()
    {
        flying = false;
        attempted = null;
        observedTick = 0;
        falling=touchdown=false;
        referenceTick = settleUntil = 0;
        burnRate = 1;
        steeringTick = retryAfter = 0;
        corridor.Clear();
        departures.Clear();
        usedStarts.Clear();
        surveyed.Clear();
        ascents.Clear();
        airborneTarget=false;
        nextSurvey=0;
        levelTicks=0;
        tilesPerFuel=0;
        climbedAt=0;
        suspended=0;
    }

    internal bool Ascend(Player p,int gx,int gy,NavigationHazards.Trap[] traps,Dictionary<(int,int),int> field,bool priority)
    {
        uint now=Main.GameUpdateCount;
        if (field==null || p.wingsLogic<=0 || p.gravDir!=1
            || p.mount.Active || p.grapCount>0 || p.controlHook || p.controlUseItem || p.wet || p.dead
            || p.gravity<=0 || StateSpacePlanner.IsActive || Steering || flying || now<settleUntil) return false;
        bool continuing=climbedAt!=0 && climbedAt+1==now;
        if (continuing && now-climbStarted>=12 && FlightTicks(p)>16 && now>=nextSurvey
            && SteerCorridor(p,gx,gy,traps,field,false)) return true;
        if (p.wingTime<=0 && !continuing) return false;
        if (!continuing)
        {
            if (priority && !RapidDrain && Math.Abs(gx*16+8-p.Center.X)>48) return false;
            var start=StateSpacePlanner.StandCell(p.position.X,p.position.Y);
            var key=new Point(start.cx,start.cy);
            if (start.cy-gy<6 || FlightTicks(p)<14 || !p.releaseJump || ascents.Contains(key)
                || !field.TryGetValue(start,out int cost) || Math.Abs(p.velocity.X)>2 || p.velocity.Y>1) return false;
            int height=0;
            for (int i=1;i<=Math.Min(80,start.cy-gy);i++)
            {
                var pos=p.position-Vector2.UnitY*(i*16);
                if (!VanillaContactRegion.SafeBody(pos,p.width,p.height) || !Allowed(p,p.position,pos,traps)
                    || Collision.LavaCollision(pos,p.width,p.height)) break;
                if (field.TryGetValue((start.cx,start.cy-i),out int h) && h<cost)
                {
                    height=i;
                    cost=h;
                }
            }
            if (height<6) return false;
            ascents.Add(key);
            climbX=p.Center.X;
            climbY=p.Bottom.Y-height*16;
            climbStarted=now;
            DiagLog.Write($"WING_UP feet={p.Bottom/16} height={height} fuel={p.wingTime} burn={burnRate}");
            if (PathVisSystem.Enabled)
                PathVisSystem.SetSSPath(new(){(climbX,p.Bottom.Y,true),(climbX,climbY,true)},new(),climbX,climbY,ttlFrames:(int)FlightTicks(p)+16);
        }
        float coast=p.velocity.Y<0 ? p.velocity.Y*p.velocity.Y/(2*p.gravity) : 0;
        var next=p.position+new Vector2(p.velocity.X,-8);
        if (continuing && now-climbStarted<240 && (FlightTicks(p)<6 || p.Bottom.Y-climbY<=coast+4))
        {
            bool clear=VanillaContactRegion.SafeBody(next,p.width,p.height) && Allowed(p,p.position,next,traps);
            float gap=p.Bottom.Y-climbY;
            bool useWing=clear && gap>coast+4 && p.wingTime>0;
            bool extra=clear && gap>coast+12 && !useWing && p.AnyExtraJumpUsable();
            bool hold=clear && p.jump>0 && gap>coast+4;
            if (p.velocity.Y>=0 && !useWing && !extra && !hold)
            {
                if (VanillaContactRegion.Supported(p.position,p.width,p.height)) return false;
                if (p.wingTime>0 && SteerCorridor(p,gx,gy,traps,field,false)) return true;
                if (StateSpacePlanner.TryCatchPlatform(p,traps,out var tile))
                {
                    settleUntil=now+18;
                    DiagLog.Write($"WING_REST feet={p.Bottom/16} support={tile} fuel={p.wingTime}");
                    p.controlLeft=p.controlRight=p.controlDown=p.controlJump=false;
                    return true;
                }
                if (p.velocity.Y>3) return false;
            }
            int steer=PhysicsSimulator.Params.FromPlayer(p).LandingSteer(climbX-p.Center.X,p.velocity.X,2);
            p.controlLeft=steer<0;
            p.controlRight=steer>0;
            p.controlDown=false;
            p.controlJump=useWing || hold || extra && p.releaseJump && p.velocity.Y>=-1;
            if (extra && p.controlJump && !hold) DiagLog.Write($"WING_EXTRA feet={p.Bottom/16} vy={p.velocity.Y}");
            climbedAt=now;
            return true;
        }
        if (p.Bottom.Y-climbY<=coast+4 || FlightTicks(p)<6 || now-climbStarted>240
            || !VanillaContactRegion.SafeBody(next,p.width,p.height) || !Allowed(p,p.position,next,traps)
            || continuing && now-climbStarted>12 && p.velocity.Y>=0) return false;
        int dir=PhysicsSimulator.Params.FromPlayer(p).LandingSteer(climbX-p.Center.X,p.velocity.X,2);
        p.controlLeft=dir<0;
        p.controlRight=dir>0;
        p.controlDown=false;
        p.controlJump=true;
        climbedAt=now;
        return true;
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

    internal bool RapidDrain => burnRate>1;
    internal bool NeedsRunway(Player p)
    {
        if (!RapidDrain || p.velocity.Y!=0) return false;
        var cell=StateSpacePlanner.StandCell(p.position.X,p.position.Y);
        return usedStarts.Contains(new Point(cell.cx,cell.cy));
    }

    internal bool Recharge(Player p,NavigationHazards.Trap[] traps)
    {
        if (!touchdown || p.wingTime>=p.wingTimeMax || p.wingsLogic<=0
            || p.mount.Active || p.gravDir!=1 || p.wet || p.grapCount>0 || p.controlHook || p.controlUseItem
            || StateSpacePlanner.IsActive || !VanillaContactRegion.Supported(p.position,p.width,p.height)
            || traps!=null && !NavigationHazards.CoastSafe(traps,p.position,p.velocity.X,p.width,p.height)) return false;
        p.controlLeft=p.controlRight=p.controlJump=p.controlDown=false;
        DiagLog.Write($"[wing-recharge] feet={p.Bottom/16} fuel={p.wingTime}/{p.wingTimeMax}");
        return true;
    }

    internal void Observe(Player p)
    {
        touchdown=falling && p.velocity.Y==0 && observedTick+1==Main.GameUpdateCount;
        falling=p.velocity.Y>0;
        suspended=p.wingsLogic>0 && p.velocity.Y==0 && p.wingTime>0 && p.gravDir==1
            && !VanillaContactRegion.Supported(p.position,p.width,p.height) ? suspended+1 : 0;
        if (p.wingsLogic>0 && !p.wet && !p.mount.Active)
        {
            bool consecutive=p.wingsLogic==wingType && observedTick+1==Main.GameUpdateCount && p.wingTime>0;
            float drain=consecutive ? previousFuel-p.wingTime : 0;
            float observed=p.velocity.Y==0 ? 0 : drain;
            if (p.wingsLogic != wingType) burnRate=1;
            else if (observed>burnRate)
            {
                burnRate=observed;
                DiagLog.Write($"[wing-fuel] observed burn={burnRate} available_ticks={FlightTicks(p)}");
                if (steeringTick+1==Main.GameUpdateCount
                    && (corridor.Count-nextCorner)*16>FlightTicks(p)*Player.jumpSpeed
                    && Vector2.DistanceSquared(reference,p.Bottom)<16*16
                    && Collision.SolidCollision(reference-(p.Bottom-p.position)+Vector2.UnitY*8,p.width,p.height,true))
                {
                    DiagLog.Write($"[wing-range] cancel departure at={p.Bottom/16} remaining={corridor.Count-nextCorner}");
                    corridor.Clear();
                    retryAfter=Main.GameUpdateCount+30;
                    settleUntil=Main.GameUpdateCount+18;
                }
            }
            observedTick=Main.GameUpdateCount;
            previousFuel=p.wingTime;
            wingType=p.wingsLogic;
            if (!consecutive || drain<0 || p.velocity.Y==0 || Math.Abs(p.velocity.X)<2
                || Math.Abs(p.Bottom.Y-levelY)>64) levelTicks=0;
            if (levelTicks==0)
            {
                levelFuel=p.wingTime;
                levelX=p.Center.X;
                levelY=p.Bottom.Y;
            }
            if (++levelTicks==31)
            {
                float spent=levelFuel-p.wingTime;
                float distance=Math.Abs(p.Center.X-levelX)/16;
                if (spent>=5 && distance>=6)
                {
                    tilesPerFuel=tilesPerFuel==0 ? distance/spent : (tilesPerFuel+distance/spent)/2;
                    DiagLog.Write($"[wing-distance] tiles={distance} spent={spent} perFuel={tilesPerFuel}");
                }
                levelTicks=0;
            }
        }
    }

    internal bool Tick(Player p, int gx, int gy, NavigationHazards.Trap[] traps, Dictionary<(int, int), int> field)
    {
        if (p.wingsLogic <= 0 || p.mount.Active || p.gravDir != 1 || p.wet || p.grapCount > 0
            || p.controlHook || p.gravity <= 0 || p.dead) return false;
        bool grounded = p.velocity.Y == 0 && VanillaContactRegion.Supported(p.position, p.width, p.height);
        if (!grounded && settleUntil >= Main.GameUpdateCount)
        {
            p.controlJump=p.controlDown=p.controlLeft=p.controlRight=false;
            return true;
        }
        settleUntil=0;
        if (flying && Main.GameUpdateCount == last + 1 && p.wingTime > 0)
        {
            float distance = Vector2.Distance(p.Bottom, landing);
            if (distance + 8 < bestDistance)
            {
                bestDistance = distance;
                lastProgress = Main.GameUpdateCount;
            }
            if (Main.GameUpdateCount > deadline && Main.GameUpdateCount - lastProgress < 45)
            {
                deadline = Main.GameUpdateCount + (ulong)p.wingTime;
                DiagLog.Write($"[wing-fuel] extend at={p.Bottom/16} target={landing/16} remaining={p.wingTime}");
            }
        }
        if (flying && (grounded || Main.GameUpdateCount > last + 1 || Main.GameUpdateCount > deadline
            || p.wingTime <= 0 || (gx * 16 + 8 - launchX) * (landing.X - launchX) < 0))
            flying = false;
        if (!flying && !StateSpacePlanner.IsActive
            && (!p.controlUseItem || corridor.Count>0 && steeringTick+1==Main.GameUpdateCount)
            && (p.wingTime > 0 || !grounded && corridor.Count>0 && steeringTick+1==Main.GameUpdateCount
                && p.velocity.Y<=0 && Vector2.DistanceSquared(p.Bottom,corridor[^1])<=48*48)
            && SteerCorridor(p, gx, gy, traps, field, grounded)) return true;
        if (!flying)
        {
            if (Ascend(p,gx,gy,traps,field,false)) return true;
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
            bestDistance = Vector2.Distance(p.Bottom, landing);
            lastProgress = Main.GameUpdateCount;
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

    readonly List<Vector2> corridor = new();
    int nextCorner;

    internal bool Cruise(Player p,int gx,int gy,NavigationHazards.Trap[] traps,Dictionary<(int,int),int> field)
    {
        if (field==null || p.wingsLogic<=0 || FlightTicks(p)<16 || p.mount.Active || p.wet
            || p.gravDir!=1 || p.gravity<=0 || p.grapCount>0 || p.controlHook || p.dead || p.controlUseItem
            || StateSpacePlanner.IsActive || flying || Main.GameUpdateCount<settleUntil || Main.GameUpdateCount<nextSurvey
            || climbedAt+1==Main.GameUpdateCount) return false;
        bool grounded=p.velocity.Y==0 && VanillaContactRegion.Supported(p.position,p.width,p.height);
        return SteerCorridor(p,gx,gy,traps,field,grounded);
    }

    void ExtendFlight(Player p, NavigationHazards.Trap[] traps, Dictionary<(int,int),int> field)
    {
        float vx=p.velocity.X;
        var end=corridor[^1]-p.Bottom;
        if (Math.Abs(vx)<2 || end.X*vx<0 || Math.Abs(end.X)>112 || Math.Abs(end.Y)>40
            || FlightTicks(p)<36 || RapidDrain || !field.TryGetValue(StateSpacePlanner.StandCell(p.position.X,p.position.Y),out int cost)) return;
        int direction=Math.Sign(vx);
        int reach=(int)Math.Min(24,FlightTicks(p)*Math.Abs(vx)/16);
        for (int tiles=reach;tiles>=9;tiles-=3)
        foreach (int dy in new[]{0,-2,2,-4,4})
        {
            var delta=new Vector2(tiles*16*direction,dy*16);
            var to=p.position+delta;
            if (!field.TryGetValue(StateSpacePlanner.StandCell(to.X,to.Y),out int h) || h+tiles*2>=cost) continue;
            bool clear=true;
            for (int i=1;i<=tiles*2;i++)
            {
                var at=p.position+delta*(i/(tiles*2f));
                if (!VanillaContactRegion.SafeBody(at,p.width,p.height) || !Allowed(p,p.position,at,traps))
                { clear=false; break; }
            }
            if (!clear) continue;
            corridor.Clear();
            corridor.Add(p.Bottom+delta);
            airborneTarget=true;
            nextCorner=0;
            deadline=Main.GameUpdateCount+(ulong)(FlightTicks(p)*2);
            DiagLog.Write($"[wing-momentum] feet={p.Bottom/16} vx={vx} extend={delta/16} cost={cost}->{h}");
            if (PathVisSystem.Enabled)
                PathVisSystem.SetSSPath(new(){(p.Bottom.X,p.Bottom.Y,true),(corridor[0].X,corridor[0].Y,true)},new(),corridor[0].X,corridor[0].Y,ttlFrames:(int)FlightTicks(p));
            return;
        }
    }

    bool SteerCorridor(Player p, int gx, int gy, NavigationHazards.Trap[] traps, Dictionary<(int,int),int> field, bool grounded)
    {
        ulong now = Main.GameUpdateCount;
        if (now < retryAfter) return false;
        bool active = corridor.Count > 0 && steeringTick + 1 == now;
        if (active && !grounded && field!=null && nextCorner==corridor.Count-1)
            ExtendFlight(p,traps,field);
        if (active && airborneTarget && Vector2.DistanceSquared(p.Bottom,corridor[^1])<96*96)
        active = false;
        if (active && grounded && p.Bottom.Y == corridor[^1].Y && Math.Abs(p.Bottom.X-corridor[^1].X)<16)
            active = false;
        if (!active)
        {
            corridor.Clear();
            airborneTarget=false;
            bool transfer=climbedAt!=0 && now-climbedAt<=10 && FlightTicks(p)>6;
            if (!grounded && FlightTicks(p)>10 && now>=nextSurvey) transfer=true;
            if (!transfer && (!grounded && suspended<3 || !p.releaseJump)) return false;
            var start = StateSpacePlanner.StandCell(p.position.X,p.position.Y);
            if (attempted == (start.cx,start.cy,gx,gy,true)) return false;
            nextSurvey=now+8;
            if (!FindPassage(p,start,gx,gy,traps)
                && (field == null || !FindLanding(p,start,field,traps,gx))) return false;
            var origin=new Point(start.cx,start.cy);
            var key=(origin,(corridor[^1]/16).ToPoint());
            departures[key]=departures.GetValueOrDefault(key)+1;
            usedStarts.Add(origin);
            attempted = (start.cx,start.cy,gx,gy,true);
            deadline = now + (ulong)(Player.jumpHeight + p.wingTime*2);
            nextCorner = 0;
            reference=p.Bottom;
            referenceTick=Main.GameUpdateCount;
            DiagLog.Write($"[wing-corridor] start={start} exit={corridor[^1]/16} cells={corridor.Count} fuel={p.wingTime}");
            if (PathVisSystem.Enabled)
                PathVisSystem.SetSSPath(corridor.ConvertAll(v=>(v.X,v.Y,true)),new(),corridor[^1].X,corridor[^1].Y,ttlFrames:(int)(deadline-now));
        }
        if (now > deadline)
        {
            retryAfter = now+90;
            corridor.Clear();
            return false;
        }
        var offset = p.Bottom - p.position;
        int visible = -1;
        for (int i=corridor.Count-1;i>=nextCorner;i--)
        {
            var to = corridor[i]-offset;
            int steps = (int)Math.Ceiling(Vector2.Distance(p.position,to)/8);
            bool clear = true;
            for (int j=1;j<=steps;j++)
            {
                var pos = Vector2.Lerp(p.position,to,j/(float)steps);
                if (!VanillaContactRegion.SafeBody(pos,p.width,p.height) || !Allowed(p,p.position,pos,traps))
                { clear=false; break; }
            }
            if (clear) { visible=i; break; }
        }
        if (visible<0)
        {
            if (grounded) { corridor.Clear(); return false; }
            nextCorner = Math.Max(0,nextCorner-1);
        }
        else nextCorner=visible;
        Vector2 delta = corridor[nextCorner] - p.Bottom;
        float brake = p.velocity.X * Math.Abs(p.velocity.X) / (2*Math.Max(.01f,p.runSlowdown));
        float rise = p.velocity.Y < 0 ? p.velocity.Y*p.velocity.Y/(2*p.gravity) : 0;
        bool aboveLanding = nextCorner==corridor.Count-1 && Math.Abs(delta.X)<10;
        float clearance = aboveLanding ? 0 : Math.Min(32,Math.Abs(delta.X));
        int dir = Math.Abs(delta.X-brake)<4 ? 0 : Math.Sign(delta.X-brake);
        if (dir*delta.X>0 && Math.Abs(delta.X)>8)
        {
            float headway=Math.Min(Math.Abs(delta.X),32);
            var ahead=p.position+new Vector2(dir*headway,delta.Y*headway/Math.Abs(delta.X));
            while (clearance>0 && !VanillaContactRegion.SafeBody(ahead-Vector2.UnitY*clearance,p.width,p.height))
                clearance=Math.Max(0,clearance-8);
        }
        bool lift = grounded || -delta.Y+clearance > rise+3 || !aboveLanding && delta.Y<=clearance && p.velocity.Y>0;
        bool level=visible>=0 && Math.Abs(delta.X)>64 && Math.Abs(delta.Y)<Math.Abs(delta.X)*.4f;
        if (level)
        {
            float desired=Math.Clamp((delta.Y-Math.Min(clearance,12))*.10f,-4f,4f);
            lift=grounded || p.velocity.Y>desired;
            dir=Math.Sign(delta.X);
        }
        if (!grounded)
        {
            var end = corridor[^1]-p.Bottom;
            if (lift && p.releaseJump && p.AnyExtraJumpUsable() && Math.Abs(p.velocity.X)>1
                && !VanillaContactRegion.SafeBody(p.position-Vector2.UnitY*24,p.width,p.height)
                && VanillaContactRegion.SafeBody(p.position+new Vector2(Math.Sign(p.velocity.X)*24,-24),p.width,p.height))
                lift=false;
            if (end.Y>=-20 && end.Y<=16 && Math.Abs(end.X)<40 && p.velocity.Y<0
                && VanillaContactRegion.SafeBody(corridor[^1]-offset,p.width,p.height)
                && Allowed(p,p.position,corridor[^1]-offset,traps))
            {
                dir=Math.Abs(end.X-brake)<3 ? 0 : Math.Sign(end.X-brake);
                lift=p.wingTime>0 && rise+end.Y<8;
            }
        }
        if (!Allowed(p,p.position,p.position+p.velocity,traps)) return false;
        bool descend=!level && visible>=0 && delta.Y>8 && p.velocity.Y>=0
            && VanillaContactRegion.SafeBody(p.position+Vector2.UnitY*8,p.width,p.height)
            && Allowed(p,p.position,p.position+Vector2.UnitY*8,traps);
        if (descend) lift=false;
        if (!grounded && p.velocity.Y>0 && p.wingTime>0 && !p.lavaImmune && p.lavaTime==0)
        {
            float speed=p.velocity.Y+p.gravity;
            float stopping=speed*speed/1.2f+speed;
            float ahead=p.velocity.X*(speed/.6f+1);
            var corner=p.position+Vector2.UnitX*Math.Min(0,ahead);
            if (Collision.LavaCollision(corner,p.width+(int)Math.Ceiling(Math.Abs(ahead)),
                    p.height+(int)Math.Ceiling(stopping)+8)
                && Allowed(p,p.position,p.position-Vector2.UnitY*8,traps))
            {
                if (!lift) DiagLog.Write($"[wing-flare] feet={p.Bottom/16} vy={p.velocity.Y} stop={stopping}");
                descend=false;
                lift=true;
            }
        }
        if ((now-referenceTick)%30==0)
            DiagLog.Write($"[wing-steer] feet={p.Bottom/16} via={corridor[nextCorner]/16} seen={visible} grounded={grounded} lift={lift} descend={descend} dir={dir}");
        if (!grounded && !descend)
        {
            if (Vector2.DistanceSquared(reference,p.Bottom)>24*24)
            {
                reference=p.Bottom;
                referenceTick=Main.GameUpdateCount;
            }
            uint stuck=Main.GameUpdateCount-referenceTick;
            if (stuck>=20 && dir!=0 && p.velocity.X==0)
            {
                var side=p.position+new Vector2(dir*8,0);
                if (!VanillaContactRegion.SafeBody(side,p.width,p.height)
                    && VanillaContactRegion.SafeBody(side+Vector2.UnitY*16,p.width,p.height)) lift=false;
            }
            if ((stuck>=45 || now+6>=deadline || FlightTicks(p)<6) && p.velocity.Y>0
                && Math.Abs(p.velocity.X)<1 && StateSpacePlanner.TryCatchPlatform(p,traps,out var target))
            {
                DiagLog.Write($"[wing-perch] target={target} stalled={stuck} remaining={FlightTicks(p)}");
                settleUntil=Main.GameUpdateCount+18;
                retryAfter=settleUntil+10;
                corridor.Clear();
                dir=0;
                lift=false;
            }
        }
        p.controlLeft=dir<0;
        p.controlRight=dir>0;
        p.controlJump=lift;
        p.controlDown=descend || !lift && suspended>=3 && delta.Y>16
            && VanillaContactRegion.SafeBody(p.position+Vector2.UnitY*8,p.width,p.height)
            && Allowed(p,p.position,p.position+Vector2.UnitY*8,traps);
        steeringTick=now;
        return true;
    }

    bool FindPassage(Player p, (int x,int y) start, int gx, int gy, NavigationHazards.Trap[] traps)
    {
        var origin = new Point((int)MathF.Round(p.Bottom.X/16),start.y+1);
        if (RapidDrain || !surveyed.Add(origin)) return false;
        int Distance(Point v) => Math.Min(Math.Abs(v.X-gx),Math.Abs(v.X-gx-1))+Math.Abs(v.Y-gy-1);
        int direct=Distance(origin);
        if (direct<5 || direct>300) return false;
        var offset=p.Bottom-p.position;
        var queue=new PriorityQueue<(Point cell,int steps),int>();
        var parent=new Dictionary<Point,Point> { [origin]=origin };
        queue.Enqueue((origin,0),direct);
        var directions=new Point[]{new(0,-1),new(1,0),new(-1,0),new(0,1)};
        while (parent.Count<10000 && queue.TryDequeue(out var visit,out _))
        {
            foreach (var direction in directions)
            {
                var cell=visit.cell+direction;
                int distance=Distance(cell);
                int steps=visit.steps+1;
                if (parent.ContainsKey(cell) || steps+distance>direct*2+12) continue;
                var pos=cell.ToVector2()*16-offset;
                if (!VanillaContactRegion.SafeBody(pos,p.width,p.height)
                    || !Allowed(p,visit.cell.ToVector2()*16-offset,pos,traps)) continue;
                parent[cell]=visit.cell;
                if (distance>0 || !VanillaContactRegion.Supported(pos,p.width,p.height))
                {
                    queue.Enqueue((cell,steps),steps+distance*2);
                    continue;
                }
                int range=Math.Clamp((int)(FlightTicks(p)*Player.jumpSpeed/16),8,84);
                for (var at=cell;at!=origin;at=parent[at],steps--)
                {
                    if (steps>range) continue;
                    bool air=!VanillaContactRegion.Supported(at.ToVector2()*16-offset,p.width,p.height);
                    if (air) continue;
                    if (steps<6 || departures.ContainsKey((new Point(start.x,start.y),at))) return false;
                    airborneTarget=false;
                    DiagLog.Write($"[wing-passage] origin={origin} exit={at} range={range} visited={parent.Count}");
                    for (var v=at;v!=origin;v=parent[v]) corridor.Add(v.ToVector2()*16);
                    corridor.Reverse();
                    return true;
                }
                return false;
            }
        }
        return false;
    }

    bool FindLanding(Player p, (int x,int y) start, Dictionary<(int,int),int> field, NavigationHazards.Trap[] traps,int gx)
    {
        if (!field.TryGetValue(start,out int cost)) return false;
        int budget = Math.Clamp((int)(FlightTicks(p)*Player.jumpSpeed/16),8,84);
        int horizontalBudget=Math.Max(budget,Math.Min(84,(int)(tilesPerFuel*p.wingTime)));
        var origin = new Point((int)MathF.Round(p.Bottom.X/16),start.y+1);
        var queue = new Queue<(Point cell,int depth)>();
        var parent = new Dictionary<Point,Point> { [origin]=origin };
        queue.Enqueue((origin,0));
        Point exit=origin;
        float best=cost;
        var offset=p.Bottom-p.position;
        var directions=new Point[]{new(0,-1),new(1,0),new(-1,0),new(0,1)};
        while (queue.TryDequeue(out var visit))
        {
            if (visit.depth>=horizontalBudget) continue;
            foreach (var direction in directions)
            {
                Point cell=visit.cell+direction;
                if (parent.ContainsKey(cell) || cell.Y>origin.Y+budget/2) continue;
                Vector2 pos=cell.ToVector2()*16-offset;
                if (!VanillaContactRegion.SafeBody(pos,p.width,p.height) || !Allowed(p,visit.cell.ToVector2()*16-offset,pos,traps)) continue;
                parent[cell]=visit.cell;
                int depth=visit.depth+1;
                queue.Enqueue((cell,depth));
                bool crossing=Math.Abs(cell.X-origin.X)>=10;
                int range=crossing && Math.Abs(cell.Y-origin.Y)<=4 ? horizontalBudget : budget;
                if (depth > range) continue;
                if (!crossing && cell.Y>origin.Y-4 || !field.TryGetValue((cell.X,cell.Y-1),out int h)
                    || h+depth*2>=best) continue;
                bool air=!VanillaContactRegion.Supported(pos,p.width,p.height);
                if (air && (depth<10 || depth>range-4
                    || RapidDrain && depth>budget/2
                    || (cell.X-origin.X)*Math.Sign(gx-origin.X)<5 || h+depth*2+12>=best)) continue;
                if (departures.GetValueOrDefault((new Point(start.x,start.y),cell))>=2) continue;
                best=h+depth*2+(air ? 12 : 0);
                exit=cell;
                airborneTarget=air;
            }
        }
        if (exit==origin) return false;
        if (airborneTarget) DiagLog.Write($"WING_AIR from={p.Bottom/16} aim={exit} ticks={FlightTicks(p)} range={horizontalBudget}");
        int first=corridor.Count;
        for (var at=exit;at!=origin;at=parent[at]) corridor.Add(at.ToVector2()*16);
        corridor.Reverse(first,corridor.Count-first);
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
        if (speed <= 0 || Player.jumpSpeed <= 0 || climbTime + Math.Abs(dx) / speed > FlightTicks(p)) return false;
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
