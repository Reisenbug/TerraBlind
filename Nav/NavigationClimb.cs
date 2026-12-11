using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind;

internal static partial class NavigationGrapple
{
    sealed class ClimbRoute(Vector2 origin, int direction, float exitX)
    {
        internal readonly System.Collections.Generic.HashSet<Point> Held = new();
        internal Vector2 Origin => origin;
        internal int Direction => direction;
        internal float ExitX => exitX;
        internal bool Exiting;
    }

    sealed class ActorStateClimb
    {
        public ClimbRoute climb;
        public readonly HashSet<Point> unreachableClimbAnchors = new();
    }

    static readonly HostedAgentState<ActorStateClimb> actorStatesClimb = new();
    static ActorStateClimb BotStateClimb => actorStatesClimb.For(NativeAgent.TaskActor);

    static ref ClimbRoute climb => ref BotStateClimb.climb;
    static HashSet<Point> unreachableClimbAnchors => BotStateClimb.unreachableClimbAnchors;

    static IEnumerable<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)> PlanClimbFromHold(
        Player player, Item item, PhysicsSimulator.State released, Point attached, PhysicsSimulator.Params physics,
        NavigationHazards.Trap[] traps, BodySafetyMemo memo)
    {
        float extraDuration = RefreshedJumpDuration(player);
        for (int dir = -1; dir <= 1; dir++)
        {
            var state = released;
            var prefix = new List<PhysicsSimulator.ControlInput> { Frame(default, state) };
            var input = new PhysicsSimulator.ControlInput { Left = dir < 0, Right = dir > 0 };
            for (int tick = 1; tick <= 24; tick++)
            {
                if (tick % 6 == 0 && (dir != 0 || tick == 6))
                {
                    foreach (var edge in Shots(state, prefix, 0)) yield return edge;
                    if (state.JumpFramesLeft == 0 && (state.Grounded || extraDuration > 0))
                    {
                        var jumping = state;
                        int height = PhysicsSimulator.JumpHeightAt(jumping, physics);
                        jumping.JumpFramesLeft = state.Grounded ? height : (int)(height * extraDuration) + 1;
                        jumping.JumpHStart = state.Grounded ? 0 : jumping.JumpFramesLeft;
                        int hold = jumping.JumpFramesLeft;
                        var jumpPrefix = new List<PhysicsSimulator.ControlInput>(prefix);
                        var jumpInput = input;
                        jumpInput.Jump = true;
                        for (int j = 1; j <= hold; j++)
                        {
                            var rise = PhysicsSimulator.Step(jumping, jumpInput, physics);
                            if (rise.Vy >= 0 || !TravelSafe(player, traps, Position(jumping), Position(rise), memo)) break;
                            jumping = rise;
                            jumpPrefix.Add(Frame(jumpInput, rise));
                            if (j % 5 == 0)
                                foreach (var edge in Shots(rise, jumpPrefix, tick)) yield return edge;
                        }
                    }
                }
                input.Jump = state.JumpFramesLeft > 0;
                var next = PhysicsSimulator.Step(state, input, physics);
                if (!TravelSafe(player, traps, Position(state), Position(next), memo)
                    || next.Grounded && FallSafety.LandingDamage(player, Position(next), (int)(released.Py / 16f)) > 0) break;
                prefix.Add(Frame(input, next));
                state = next;
            }

            IEnumerable<(StateSpacePlanner.SSNode Node, List<PhysicsSimulator.ControlInput> Frames)> Shots(
                PhysicsSimulator.State launch, List<PhysicsSimulator.ControlInput> lead, int extraAt)
            {
                foreach (var (node, frames) in PlanShots(player, item, launch, physics, traps, true, attached,
                    lead, dir, memo, escapeExit: null, escapeField: null, hangOnly: true))
                {
                    var first = frames[0];
                    first.Grapple = first.Grapple.Value with { ExtraJumpBeforeShot = extraAt };
                    frames[0] = first;
                    yield return (node, frames);
                }
            }
        }
    }

    internal static bool TryStartClimb(Player player, int goalX, NavigationHazards.Trap[] traps)
    {
        var start = player.position;
        int direction = Math.Sign(goalX * 16 + 8 - player.Center.X);
        if (climb != null || Active || player.dead || direction == 0 || EquippedHook(player) is not { } item
            || !AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.ItemUse, delegated: true)
            || TravelSafe(player, traps, start, start + new Vector2(direction * 48, 0))) return false;
        var route = new ClimbRoute(start, direction, start.X + direction * 96);
        if (ClimbShot(player, item, route, traps, null) is not { } first) return false;
        RecedingNav.InterruptForRecovery();
        if (!StartPlanned(player, first.Move, first.Hold)) return false;
        climb = route;
        active.Climb = true;
        return true;
    }

    internal static bool TickClimb(Player player, NavigationHazards.Trap[] traps)
    {
        if (climb is not { } route) return false;
        if (active is not { Climb: true } pull || pull.Player != player || EquippedHook(player) is not { } item)
        { ResetClimb(); return false; }
        if (Tick(player, traps, planned: true)) return true;
        if (route.Exiting || active != pull || !pull.Holding)
        { ResetClimb(); return false; }
        route.Held.Add(pull.Anchor);
        if (TryClimbExit(player, pull, route, traps))
        {
            route.Exiting = true;
            return true;
        }
        if (ClimbShot(player, item, route, traps, pull.Anchor) is { } next
            && StartPlanned(player, next.Move, next.Hold)) return true;

        climb = null;
        unreachableClimbAnchors.Add(pull.Anchor);
        pull.Climb = pull.Planned = false;
        pull.FallCatch = true;
        DiagLog.Write($"[nav-grapple-climb] no_higher_anchor pos={player.position} anchor={pull.Anchor}");
        return true;
    }

    static (Movement Move, Vector2 Hold)? ClimbShot(Player player, Item item, ClimbRoute route,
        NavigationHazards.Trap[] traps, Point? attached)
    {
        long began = System.Diagnostics.Stopwatch.GetTimestamp();
        var start = new StateSpacePlanner.SSNode
        {
            Px = player.position.X, Py = player.position.Y, Vx = player.velocity.X, Vy = player.velocity.Y,
            Grounded = attached == null && VanillaContactRegion.Supported(player.position, player.width, player.height),
            HookAnchor = attached
        };
        (Movement Move, Vector2 Hold)? result = null;
        float best = float.NegativeInfinity;
        using var memo = new BodySafetyMemo();
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        foreach (var (landing, frames) in PlanEdgesCore(player, item, start, physics, traps,
            allowHanging: true, memo, escapeExit: null, escapeField: null, hangOnly: true))
        {
            if (frames[0].Grapple is not { } movement || route.Held.Contains(movement.Anchor)
                || unreachableClimbAnchors.Contains(movement.Anchor)) continue;
            float rise = start.Py - landing.Py;
            if (rise < player.height / 2f) continue;
            float forward = (landing.Px - start.Px) * route.Direction;
            float score = rise + forward * .25f - frames.Count;
            if (score <= best) continue;
            best = score;
            result = (movement, new Vector2(landing.Px, landing.Py));
        }
        DiagLog.Write($"[nav-grapple-climb] pos={player.position} held={attached} next={result?.Move.Anchor} hold={result?.Hold} compute_ms={System.Diagnostics.Stopwatch.GetElapsedTime(began).TotalMilliseconds:0.0}");
        return result;
    }

    static bool TryClimbExit(Player player, Pull pull, ClimbRoute route, NavigationHazards.Trap[] traps)
    {
        if (OwnedProjectile(pull) is not { } hook) return false;
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        var position = player.position;
        var force = PullTowards(hook.Center, player.Center, PullSpeed(pull.Type));
        bool jump = force.Y == 0 || player.wet && MathF.Abs(force.Y) < .02f;
        force.Y = jump ? -Player.jumpSpeed : force.Y + .01f;
        var state = PhysicsSimulator.StepGrapple(Motion(player), physics, force);
        if (!TravelSafe(player, traps, position, Position(state))) return false;
        if (jump) state.JumpFramesLeft = state.JumpHStart = Player.jumpHeight / 2;
        float extraDuration = RefreshedJumpDuration(player);
        bool extra = false;
        int fallStart = (int)(position.Y / 16);
        int dir = route.Direction;
        for (int frame = 0; frame < 90; frame++)
        {
            if (frame > 1 && !extra && extraDuration > 0 && state.JumpFramesLeft == 0 && AtJumpApex(state.Vy, physics.Gravity))
            {
                state.JumpFramesLeft = state.JumpHStart = (int)(PhysicsSimulator.JumpHeightAt(state, physics) * extraDuration) + 1;
                extra = true;
            }
            var next = PhysicsSimulator.Step(state, new PhysicsSimulator.ControlInput
            { Left = dir < 0, Right = dir > 0, Jump = state.JumpFramesLeft > 0 }, physics);
            if (!TravelSafe(player, traps, Position(state), Position(next))) return false;
            if (next.Grounded)
            {
                if ((next.Px - route.ExitX) * dir < 0 || next.Py > route.Origin.Y - player.height
                    || FallSafety.LandingDamage(player, Position(next), fallStart) > 0) return false;
                pull.Holding = pull.HoldAnchor = false;
                pull.Direction = dir;
                pull.PullFrames = pull.PullUpdates + 1;
                pull.UseRefreshedJump = extra;
                pull.WaitForApex = extra;
                pull.Deadline = Main.GameUpdateCount + 6;
                SetDirection(player, dir);
                DiagLog.Write($"[nav-grapple-climb] exit pos={position} landing={Position(next)} extra={extra}");
                return true;
            }
            fallStart = FallSafety.ResetDistance(player, Position(next), fallStart, next.Vy, frame);
            state = next;
        }
        return false;
    }

    internal static void ResetClimb()
    {
        climb = null;
        if (active is { Climb: true }) Stop();
    }
}
