using System;
using System.Collections.Generic;
using System.Diagnostics;
using Microsoft.Xna.Framework;
using Terraria;
using Input = TerraBlind.PhysicsSimulator.ControlInput;
using State = TerraBlind.PhysicsSimulator.State;

namespace TerraBlind;

internal sealed class RollingMovement
{
    int carry;
    PhysicsSimulator.Params normal, boosted;
    int observedHold;
    int escapeDirection;
    uint escapeUntil;
    uint catchUntil;
    Point catchAt;
    const int Horizon = 108, Prefix = 5;
    readonly List<Input> plan = new(Horizon), trial = new(Horizon), best = new(Horizon);
    readonly List<Vector2> coast = new(Horizon);
    readonly HashSet<(int,int)> launches = new();
    uint last;
    int index, decisions, controls, corrections, extraAttempts, extraObserved, samples, shaftPlans;
    double computeMs, worstMs, error;
    float jumpSpeed, extraSpeed;
    int hold, extraHold;
    bool observeLaunch, observeExtra;

    internal void Finish()
    {
        if (decisions > 0)
            DiagLog.Write($"MPC_SUMMARY decisions={decisions} frames={controls} corrections={corrections} extra={extraObserved}/{extraAttempts} mean_px={error / Math.Max(samples,1):F2} mean_ms={computeMs / decisions:F3} max_ms={worstMs:F3} shaft={shaftPlans}");
    }

    internal bool Tick(Player p, Dictionary<(int,int),int> field, NavigationHazards.Trap[] traps, int gx, int gy)
    {
        if (catchUntil != 0)
        {
            bool landed = p.velocity.Y == 0 && VanillaContactRegion.Supported(p.position,p.width,p.height);
            if (!landed && !p.dead && !p.wet && p.Bottom.Y <= catchAt.Y*16 && Main.GameUpdateCount <= catchUntil)
            {
                if (carry==0) Brake(p);
                else Carry(p);
                return true;
            }
            carry=0;
            DiagLog.Write($"[mpc-catch] end target={catchAt} support={Predicates.IsGround(catchAt.X,catchAt.Y)} landed={landed} feet={p.Bottom/16}");
            catchUntil=0;
        }
        if (p.mount.Active || p.wet || p.gravDir != 1 || p.grapCount > 0 || p.controlHook
            || p.dead || p.controlUseItem || p.itemAnimation > 0
            || p.width != PhysicsSimulator.PlayerW
            || p.height != PhysicsSimulator.PlayerH || p.gravity <= 0) return false;
        if (p.wingsLogic > 0)
        {
            if (escapeUntil>=Main.GameUpdateCount && p.velocity.Y<0
                && SafeEscape(p,traps,escapeDirection))
            {
                SteerEscape(p,escapeDirection);
                return true;
            }
            if (p.wingTime > 0 || p.velocity.Y <= 0 || p.controlJump
                || StateSpacePlanner.StepsActive || !DangerousFall(p)) return false;
            if (Catch(p,traps)) return true;
            if (p.releaseJump && p.AnyExtraJumpUsable()
                && AgentTools.ControlAllows(ControlBehavior.Survival,ControlChannels.Movement,delegated:true))
            {
                float best=float.MaxValue;
                foreach (int dir in new[]{-1,1})
                {
                    if (!SafeEscape(p,traps,dir)) continue;
                    for (int dx=1;dx<=8;dx++)
                    for (int dy=-5;dy<=2;dy++)
                    {
                        var at=new Vector2(p.position.X+dir*dx*16,coast[^1].Y);
                        at.Y=(MathF.Round((at.Y+p.height)/16)+dy)*16-p.height;
                        if (at.Y<p.position.Y-4*16 || !VanillaContactRegion.SafeBody(at,p.width,p.height)
                            || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,at.X/16,at.Y/16,p.width/16f,p.height/16f)) continue;
                        if (!VanillaContactRegion.Supported(at,p.width,p.height)
                            || traps!=null && !NavigationHazards.BodySafe(traps,at,at,p.width,p.height,true)) continue;
                        float cost=dx-dir*p.velocity.X+Math.Abs(dy)*.25f;
                        if (cost<best) { best=cost; escapeDirection=dir; }
                    }
                }
                if (best<float.MaxValue)
                {
                    escapeUntil=Main.GameUpdateCount+18;
                    SteerEscape(p,escapeDirection);
                    DiagLog.Write($"[mpc-escape] jump at={p.Bottom/16} direction={escapeDirection} projected={coast[^1]/16}");
                    return true;
                }
            }
            DiagLog.Write($"[mpc-catch] wing coast no intercept feet={p.Bottom/16} speed={p.velocity} fuel={p.wingTime}");
            return false;
        }
        bool continuous = index > 0 && last + 1 == Main.GameUpdateCount;
        bool supported = p.velocity.Y == 0 && VanillaContactRegion.Supported(p.position, p.width, p.height);
        bool detached = !continuous && (index == 0 || Main.GameUpdateCount > last + 60);
        if (field == null || detached && !supported)
        {
            if (supported || p.velocity.Y <= 0 || StateSpacePlanner.StepsActive
                || !DangerousFall(p)) return false;
            DiagLog.Write($"[mpc-catch] unsafe coast feet={p.Bottom/16} speed={p.velocity} field={field!=null} horizon={coast.Count}");
            if (field == null) return Catch(p,traps);
        }
        var cell = StateSpacePlanner.StandCell(p.position.X,p.position.Y);
        bool refresh = !continuous || index >= Prefix || index >= plan.Count;
        if (continuous)
        {
            var expected = plan[index - 1];
            float drift = Vector2.Distance(p.position,new(expected.Px,expected.Py));
            samples++;
            error += drift;
            if (drift > 2 || Math.Abs(p.velocity.Y - expected.Vy) > 1) { refresh = true; corrections++; }
            if (observeLaunch && p.velocity.Y < 0 && p.jump > 0 && !p.immune)
            {
                float speed = p.gravity - p.velocity.Y;
                if (observeExtra)
                {
                    extraSpeed = speed; extraHold = p.jump + 1; extraObserved++;
                }
                else { jumpSpeed = speed; hold = p.jump + 1; }
                if (extraObserved == 1 && observeExtra || controls == 1)
                    DiagLog.Write($"MPC_PROBE extra={observeExtra} speed={speed:F2} hold={p.jump + 1} drift={drift:F2}");
                refresh = true;
            }
        }
        if (supported && (!continuous || plan[index-1].Vy != 0 || index == plan.Count))
        {
            if (!p.releaseJump || !launches.Add(cell)) return false;
            refresh = true;
        }
        else if (!continuous)
        {
            if (supported || StateSpacePlanner.StepsActive) return false;
            refresh=true;
        }
        if (refresh)
        {
            long start = Stopwatch.GetTimestamp();
            var flags = (Collision.up,Collision.down,Collision.stair,Collision.stairFall,Collision.honey,Collision.shimmer);
            try { Search(p,field,traps,gx,gy,supported,continuous); }
            finally { (Collision.up,Collision.down,Collision.stair,Collision.stairFall,Collision.honey,Collision.shimmer) = flags; }
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            computeMs += ms; worstMs = Math.Max(ms,worstMs); decisions++;
            if (best.Count == 0)
            {
                if (continuous && !supported)
                    DiagLog.Write($"[mpc-air] lost at={p.Bottom/16} speed={p.velocity} fuel={p.AnyExtraJumpUsable()} remaining={plan.Count-index}");
                return !supported && p.velocity.Y>0 && Catch(p,traps);
            }
            if (!supported && !continuous)
                DiagLog.Write($"[mpc-air] regained at={p.Bottom/16} aim=({best[^1].Px/16},{best[^1].Py/16})");
            plan.Clear(); plan.AddRange(best); index = 0;
            if (PathVisSystem.Enabled)
            {
                var path = new List<(float,float,bool)>(plan.Count);
                foreach (var f in plan) path.Add((f.Px + p.width/2f,f.Py + p.height,f.Jump));
                PathVisSystem.SetSSPath(path,new(),gx * 16 + 8,(gy + 1) * 16,ttlFrames: Prefix + 1);
            }
        }
        var input = plan[index++];
        observeLaunch = input.Jump && p.releaseJump && p.jump == 0;
        observeExtra = observeLaunch && !supported;
        if (observeExtra) extraAttempts++;
        p.controlLeft = input.Left; p.controlRight = input.Right; p.controlJump = input.Jump; p.controlDown = false;
        last = Main.GameUpdateCount; controls++;
        return true;
    }

    static bool SafeEscape(Player p,NavigationHazards.Trap[] traps,int dir)
    {
        var next=p.position+new Vector2(dir*4,-8);
        return VanillaContactRegion.SafeBody(next,p.width,p.height)
            && AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,next.X/16,next.Y/16,p.width/16f,p.height/16f)
            && (traps==null || NavigationHazards.BodySafe(traps,p.position,next,p.width,p.height));
    }

    static void SteerEscape(Player p,int dir)
    {
        p.controlJump=true;
        p.controlDown=false;
        p.controlLeft=dir<0;
        p.controlRight=dir>0;
    }

    bool DangerousFall(Player p)
    {
        var flags = (Collision.up,Collision.down,Collision.stair,Collision.stairFall,Collision.honey,Collision.shimmer);
        try
        {
            coast.Clear();
            var landing = NavigationSurvival.ProjectLanding(p,p.position,p.velocity,p.fallStart,60,coast);
            foreach (var at in coast)
            {
                if (Collision.LavaCollision(at,p.width,p.height)) return true;
                if (Collision.WetCollision(at,p.width,p.height)) return false;
            }
            return landing.Damage > 0;
        }
        finally { (Collision.up,Collision.down,Collision.stair,Collision.stairFall,Collision.honey,Collision.shimmer) = flags; }
    }

    bool Catch(Player p, NavigationHazards.Trap[] traps)
    {
        if (!StateSpacePlanner.TryCatchPlatform(p,traps,out catchAt)) return false;
        catchUntil=Main.GameUpdateCount+24;
        Brake(p);
        return true;
    }

    void Carry(Player p)
    {
        p.controlLeft=carry<0;
        p.controlRight=carry>0;
        p.controlDown=p.controlJump=false;
    }

    static void Brake(Player p)
    {
        p.controlLeft=p.velocity.X>.2f;
        p.controlRight=p.velocity.X<-.2f;
        p.controlDown=p.controlJump=false;
    }

    static bool CoastsIntoLava(Player p, State state, PhysicsSimulator.Params physics, int frames)
    {
        for (int i=0;i<frames && (state.Vx!=0 || !state.Grounded);i++)
        {
            state=PhysicsSimulator.Step(state,default,physics);
            if (Collision.LavaCollision(new Vector2(state.Px,state.Py),p.width,p.height)) return true;
        }
        return false;
    }

    void Search(Player p, Dictionary<(int,int),int> field, NavigationHazards.Trap[] traps, int gx, int gy, bool grounded, bool continuous)
    {
        best.Clear();
        var origin = StateSpacePlanner.StandCell(p.position.X,p.position.Y);
        if (grounded && !field.ContainsKey(origin)) return;
        float bestScore = grounded ? field[origin] : float.PositiveInfinity;
        var ph = PhysicsSimulator.Params.FromPlayer(p);
        ph.TrackLiquid = false;
        ph.Gravity = p.gravity;
        if (ph.DryJump <= 0)
        {
            ph.JumpSpeed = jumpSpeed > 0 ? jumpSpeed : Player.jumpSpeed + p.jumpSpeedBoost;
            ph.JumpHeight = hold > 0 ? hold : Player.jumpHeight;
        }
        bool extra = p.AnyExtraJumpUsable();
        int remaining = grounded ? ph.JumpHeight : p.jump;
        int secondAt = remaining + 8;
        int burst = extraHold > 0 ? extraHold : ph.JumpHeight;
        if (extra && StateSpacePlanner.NextJumpDuration(p) is > 0 and var durationHint)
            burst = durationHint;
        if (grounded) normal=ph;
        if (!grounded && p.jump>ph.JumpHeight && (p.jump>observedHold || ph.MaxRun>boosted.MaxRun))
        {
            observedHold=Math.Max(observedHold,p.jump);
            boosted=ph;
            DiagLog.Write($"[mpc-burst] hold={p.jump} run={ph.MaxRun} acc={ph.AccRun} baseline={normal.MaxRun}");
        }
        if (continuous && index < plan.Count) Try(0,0,-1,true);
        for (int dir = -1; dir <= 1; dir++)
        {
            Try(dir,0,-1,false);
            Try(dir,remaining,-1,false);
            if (extra)
            {
                if (!grounded && p.releaseJump) Try(dir,0,0,false);
                Try(dir,remaining,secondAt,false);
                Try(dir,remaining,secondAt,false,8);
            }
        }
        if (Math.Abs(origin.cx-gx)<=20 && origin.cy>=gy)
        {
            int toward = Math.Sign(gx-origin.cx);
            Try(toward,remaining,-1,false,steer:true);
            if (extra)
            {
                Try(toward,remaining,secondAt,false,steer:true);
                Try(toward,remaining,secondAt,false,8,true);
                Try(0,remaining,secondAt,false,steer:true);
                if (grounded && origin.cy-gy is > 0 and <= 16)
                {
                    FindShaft(-1);
                    FindShaft(1);
                }
            }
        }

        if (grounded && extra && origin.cy-gy>8)
        {
            int maxRise=Math.Min(origin.cy-gy,(int)((ph.JumpSpeed*(remaining+burst)+ph.JumpSpeed*ph.JumpSpeed/ph.Gravity)/16));
            int column=0, rise=0, merit=field[origin];
            for (int dx=-8;dx<=8;dx++)
            {
                int x=origin.cx+dx;
                for (int dy=1;dy<=maxRise;dy++)
                {
                    var at=new Vector2(x*16-p.width/2f,p.position.Y-dy*16);
                    if (!VanillaContactRegion.SafeBody(at,p.width,p.height)) break;
                    if (dy<8 || !field.TryGetValue((x,origin.cy-dy),out int h)) continue;
                    int score=h+Math.Abs(dx)*3;
                    if (score>=merit) continue;
                    column=x;
                    rise=dy;
                    merit=score;
                }
            }
            if (rise>0)
            {
                int dir=Math.Sign(column*16-p.Center.X);
                int exit=origin.cy-rise;
                float before=bestScore;
                Try(dir,remaining,secondAt,false,steer:true,shaft:column*16,exit:exit);
                Try(dir,remaining,secondAt,false,steer:true,shaft:column*16,exit:exit,early:true);
                if (bestScore<before)
                    DiagLog.Write($"[mpc-channel] from={origin} column={column} rise={rise} landing={best[^1].Px/16},{best[^1].Py/16}");
            }
        }

        if (!grounded)
        {
            int toward = Math.Sign(gx*16+8-p.Center.X);
            foreach (int switchAt in new[]{5,12,22})
            {
                Try(toward,remaining,-1,false,turn:switchAt);
                Try(-toward,remaining,-1,false,turn:switchAt);
                if (extra && p.releaseJump)
                {
                    Try(toward,0,0,false,turn:switchAt);
                    Try(-toward,0,0,false,turn:switchAt);
                }
            }
        }

        void FindShaft(int dir)
        {
            float top = (gy+1)*16-p.height;
            for (int step=0;step<16;step++)
            {
                int x = (origin.cx + (dir>0 ? 1 : 0) + dir*step)*16;
                if (!VanillaContactRegion.SafeBody(new(x-p.width/2f,top),p.width,(int)Math.Ceiling(p.Bottom.Y-top))) continue;
                float before = bestScore;
                Try(dir,remaining,secondAt,false,steer:true,shaft:x);
                if (bestScore < before) shaftPlans++;
                return;
            }
        }

        void Try(int dir, int duration, int second, bool replay, int cap=int.MaxValue, bool steer=false, int shaft=0, int turn=-1, int? exit=null, bool early=false)
        {
            var state = new State { Px=p.position.X, Py=p.position.Y, Vx=p.velocity.X, Vy=p.velocity.Y,
                Grounded=grounded, JumpFramesLeft=p.jump, JumpHStart=p.jump > 0 ? ph.JumpHeight : 0 };
            var physics = ph;
            bool boostedMotion=!grounded && p.jump>0 && normal.MaxRun>0 && ph.MaxRun>normal.MaxRun;
            bool available = extra, released = p.releaseJump;
            int steerFrom = dir == 0 && !exit.HasValue ? second : 0;
            int launch = shaft==0 || early ? 0 : -1;
            trial.Clear();
            for (int t=0;t<Horizon+(shaft==0 ? 0 : 90);t++)
            {
                if (replay && index+t >= plan.Count) break;
                float center = state.Px+p.width/2f;
                if (launch<0)
                {
                    if (!state.Grounded || t>=90) return;
                    if (Math.Abs(shaft-center)<10) launch=t;
                }
                if (steer && t>=steerFrom)
                {
                    float dx = (shaft!=0 && state.Py+p.height>((exit??gy)+1)*16+18 ? shaft : gx*16+8)-center;
                    float stop = state.Vx*Math.Abs(state.Vx)/(2*Math.Max(.01f,physics.RunSlowdown));
                    dir = Math.Abs(dx-stop)<3 ? 0 : Math.Sign(dx-stop);
                }
                int elapsed = t-launch;
                if (t==turn) dir=-dir;
                var input = replay ? plan[index+t] : new Input { Left=dir<0, Right=dir>0,
                    Jump=launch>=0 && (elapsed<duration || second>=0 && elapsed>=second && elapsed<second+Math.Min(cap,burst)) };
                if (input.Jump && released && state.JumpFramesLeft == 0)
                {
                    if (!state.Grounded)
                    {
                        if (!available) return;
                        available = false;
                        physics.JumpSpeed = extraSpeed > 0 ? extraSpeed : ph.JumpSpeed;
                        physics.JumpHeight = burst;
                        if (boosted.MaxRun>0 && normal.MaxRun>0 && burst>=observedHold)
                        {
                            physics.MaxRun=boosted.MaxRun;
                            physics.AccRun=boosted.AccRun;
                            boostedMotion=true;
                        }
                    }
                    state.JumpFramesLeft = physics.JumpHeight;
                }
                released = !input.Jump;
                if (boostedMotion && (released || state.JumpFramesLeft==0))
                {
                    physics.MaxRun=normal.MaxRun;
                    physics.AccRun=normal.AccRun;
                    boostedMotion=false;
                }
                var previous = new Vector2(state.Px,state.Py);
                state = PhysicsSimulator.Step(state,input,physics);
                var at = new Vector2(state.Px,state.Py);
                if (state.UnstableSupport || !VanillaContactRegion.SafeBody(at,p.width,p.height)
                    || Collision.WetCollision(at,p.width,p.height)
                    || traps != null && !NavigationHazards.BodySafe(traps,previous,at,p.width,p.height)
                    || !AgentTools.Control.BoundsAllowed(ControlBehavior.Navigation,at.X/16,at.Y/16,p.width/16f,p.height/16f)) return;
                input.Px=state.Px; input.Py=state.Py; input.Vx=state.Vx; input.Vy=state.Vy;
                trial.Add(input);
                if (!state.Grounded || launch<0 || replay && index+t+1<plan.Count) continue;
                if (t >= 5 || !grounded)
                {
                    var cell = StateSpacePlanner.StandCell(state.Px,state.Py);
                    if (field.TryGetValue(cell,out int h))
                    {
                        float score = h + trial.Count * .2f;
                        if (cell==(gx,gy)) score = trial.Count*.05f + Math.Abs(state.Vx);
                        if (score < bestScore && VanillaContactRegion.Supported(at,p.width,p.height)
                            && (traps == null || NavigationHazards.CoastSafe(traps,at,state.Vx,p.width,p.height))
                            && !CoastsIntoLava(p,state,physics,Math.Clamp(p.itemTime-trial.Count,Prefix,Horizon))
                            && !RecedingNav.BlocksCycleEdge(p,origin,cell) && FallSafety.SafeTrajectory(p,p.position,trial))
                        {
                            bestScore = score; best.Clear(); best.AddRange(trial);
                        }
                    }
                }
                if (duration > 0 || !grounded || t >= 23) return;
            }
        }
    }
}
