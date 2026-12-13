using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

public static class NavigationAirPocket
{
    sealed class ActorState
    {
        public readonly Queue<Point> dig = new();
        public readonly Queue<Point> seal = new();
        public readonly Queue<Point> clearShell = new();
        public bool active;
        public bool sealedPocket;
        public bool surfacing;
        public bool brakingForPocket;
        public bool usingHealthBudget;
        public bool stranded;
        public bool surfaceJumpStarted;
        public bool surfaceReachedAir;
        public bool surfaceUsesJump;
        public bool surfaceRepeatsJump;
        public long nextSurfaceRouteProbe;
        public Vector2 surfaceOrigin;
        public Vector2 failedSurfaceOrigin;
        public float surfacePeakY;
        public int surfaceBestBreath;
        public int surfaceIdle;
        public int surfaceDirection;
        public int failedSurfaceMoves;
        public float? surfaceTargetX;
        public float surfaceBestDistance;
        public Vector2 lastDryPosition;
        public Vector2? pocketApproach;
        public int pocketApproachFrames;
        public long lastDryTick = -1;
        public int lastDryActor = -1;
        public int slot;
        public int blockSlot;
        public int savedSlot;
        public int idle;
        public int elapsed;
        public int retry;
        public int stillFrames;
        public int dryFrames;
        public float destinationX;
        public int plannedFrames;
        public StateSpacePlanner.ExecStep surveyedDescent;
        public int Recoveries;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static Queue<Point> dig => BotState.dig;
    static Queue<Point> seal => BotState.seal;
    static Queue<Point> clearShell => BotState.clearShell;
    static readonly Point[] adjacent = { new(-1, 0), new(1, 0), new(0, -1), new(0, 1) };
    static ref bool active => ref BotState.active;
    static ref bool sealedPocket => ref BotState.sealedPocket;
    static ref bool surfacing => ref BotState.surfacing;
    static ref bool brakingForPocket => ref BotState.brakingForPocket;
    static ref bool usingHealthBudget => ref BotState.usingHealthBudget;
    static ref bool stranded => ref BotState.stranded;
    static ref bool surfaceJumpStarted => ref BotState.surfaceJumpStarted;
    static ref bool surfaceReachedAir => ref BotState.surfaceReachedAir;
    static ref bool surfaceUsesJump => ref BotState.surfaceUsesJump;
    static ref bool surfaceRepeatsJump => ref BotState.surfaceRepeatsJump;
    static ref long nextSurfaceRouteProbe => ref BotState.nextSurfaceRouteProbe;
    static ref Vector2 surfaceOrigin => ref BotState.surfaceOrigin;
    static ref Vector2 failedSurfaceOrigin => ref BotState.failedSurfaceOrigin;
    static ref float surfacePeakY => ref BotState.surfacePeakY;
    static ref int surfaceBestBreath => ref BotState.surfaceBestBreath;
    static ref int surfaceIdle => ref BotState.surfaceIdle;
    static ref int surfaceDirection => ref BotState.surfaceDirection;
    static ref int failedSurfaceMoves => ref BotState.failedSurfaceMoves;
    static ref float? surfaceTargetX => ref BotState.surfaceTargetX;
    static ref float surfaceBestDistance => ref BotState.surfaceBestDistance;
    static ref Vector2 lastDryPosition => ref BotState.lastDryPosition;
    static ref Vector2? pocketApproach => ref BotState.pocketApproach;
    static ref int pocketApproachFrames => ref BotState.pocketApproachFrames;
    static ref long lastDryTick => ref BotState.lastDryTick;
    static ref int lastDryActor => ref BotState.lastDryActor;
    static ref int slot => ref BotState.slot;
    static ref int blockSlot => ref BotState.blockSlot;
    static ref int savedSlot => ref BotState.savedSlot;
    static ref int idle => ref BotState.idle;
    static ref int elapsed => ref BotState.elapsed;
    static ref int retry => ref BotState.retry;
    static ref int stillFrames => ref BotState.stillFrames;
    static ref int dryFrames => ref BotState.dryFrames;
    static ref float destinationX => ref BotState.destinationX;
    static ref int plannedFrames => ref BotState.plannedFrames;
    internal const int EscapeReserveFrames = 150;
    const int SurfaceRouteHorizon = 360;
    static ref StateSpacePlanner.ExecStep surveyedDescent => ref BotState.surveyedDescent;
    public static int Recoveries { get => BotState.Recoveries; private set => BotState.Recoveries = value; }

    internal static bool Recovering => stranded || active || surfacing || brakingForPocket || pocketApproach.HasValue;

    internal static void NavigationFailed(Player player)
    {
        if (!player.dead && !player.gills && !player.accMerman
            && Collision.DrownCollision(player.position, player.width, player.height, player.gravDir))
            stranded = true;
    }

    internal static void Cancel(Player player)
    {
        stranded = false;
        Reset(player);
    }

    internal static bool AllowsDefense(Player player) => !player.controlUseItem
        && (!active || dig.Count == 0 && seal.Count == 0 && clearShell.Count == 0);

    internal static bool NeedsEmergencyItem(Player player, bool submerged)
    {
        int budget = BreathBudget(player);
        return submerged && !player.gills && !player.accMerman && !active && !surfacing
            && pocketApproach == null && budget <= 120 && !FallingIntoAir(player, budget - 60);
    }

    static bool FallingIntoAir(Player player, int frames)
    {
        if (frames <= 0 || player.velocity.Y <= 0 || player.gravDir != 1 || player.mount.Active || player.grapCount > 0)
            return false;
        bool up = Collision.up, down = Collision.down, stair = Collision.stair, stairFall = Collision.stairFall;
        bool honey = Collision.honey, shimmer = Collision.shimmer;
        try
        {
            var parameters = PhysicsSimulator.Params.FromPlayer(player);
            var state = new PhysicsSimulator.State { Px = player.position.X, Py = player.position.Y,
                Vx = player.velocity.X, Vy = player.velocity.Y, WasWet = player.wet };
            var input = new PhysicsSimulator.ControlInput { Left = player.controlLeft, Right = player.controlRight,
                Down = player.controlDown };
            for (int frame = 0; frame < frames; frame++)
            {
                state = PhysicsSimulator.Step(state, input, parameters);
                var position = new Vector2(state.Px, state.Py);
                if (Collision.LavaCollision(position, player.width, player.height)
                    || Collision.HurtTiles(position, player.width, player.height, player).type >= 0) return false;
                if (!Collision.DrownCollision(position, player.width, player.height, player.gravDir)) return true;
                if (state.Grounded || state.Vy <= 0) break;
            }
            return false;
        }
        finally
        {
            Collision.up = up; Collision.down = down; Collision.stair = stair; Collision.stairFall = stairFall;
            Collision.honey = honey; Collision.shimmer = shimmer;
        }
    }

    public static void Reset(Player player)
    {
        if (active) player.selectedItem = savedSlot;
        active = false;
        sealedPocket = false;
        usingHealthBudget = false;
        surfacing = false;
        nextSurfaceRouteProbe = 0;
        brakingForPocket = false;
        failedSurfaceMoves = 0;
        pocketApproach = null;
        surveyedDescent = null;
        dig.Clear();
        seal.Clear();
        clearShell.Clear();
        retry = stillFrames = 0;
    }

    public static bool Apply(Player player)
    {
        if (player.gills || player.accMerman || player.gravDir != 1 || AgentTools.ContactEscapeActive)
        { Cancel(player); return false; }
        bool submerged = Collision.DrownCollision(player.position, player.width, player.height, player.gravDir);
        int budget = BreathBudget(player);
        if (!submerged && !active && !surfacing && player.breath == player.breathMax)
        {
            stranded = false;
            lastDryPosition = player.position;
            lastDryTick = (long)Main.GameUpdateCount;
            lastDryActor = player.whoAmI;
        }
        stillFrames = submerged && player.velocity.LengthSquared() < 0.04f ? stillFrames + 1 : 0;
        bool reachedPocketSite = false;
        var descent = RecedingNav.Active ? StateSpacePlanner.DownwardExcavation : null;
        bool newDescent = submerged && player.velocity.Y == 0 && descent != null && descent != surveyedDescent;
        if (newDescent) surveyedDescent = descent;
        if (pocketApproach is Vector2 ledge && ApplyPocketApproach(player, ledge, submerged, budget, out reachedPocketSite)) return true;
        if (!active && ApplySurface(player, submerged, budget)) return true;
        bool resumePocket = brakingForPocket;
        if (brakingForPocket)
        {
            if (submerged && budget > 120 && player.velocity != Vector2.Zero)
            {
                ReleaseInputs(player);
                return true;
            }
            brakingForPocket = false;
        }
        if (!active)
        {
            if (retry > 0 && !newDescent && !resumePocket) { retry--; return false; }
            if (!submerged) return false;
            if (!AgentTools.ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true)) return false;
            slot = -1;
            for (int i = 0; i < 10; i++)
                if (player.inventory[i].pick > 0 && (slot < 0 || player.inventory[i].pick > player.inventory[slot].pick)) slot = i;
            bool canSeal = AgentTools.ControlAllows(ControlBehavior.Placement, ControlChannels.ItemUse, delegated: true);
            bool grounded = player.velocity.Y == 0;
            bool preserveAirSite = resumePocket;
            if (newDescent)
            {
                var landing = new Vector2(descent.DigStandCx < 0 ? player.position.X : descent.TargetCx * 16 + 8 - player.width / 2f,
                    (descent.TargetCy + 1) * 16 - player.height);
                int localHorizon = Math.Min(budget, 96);
                preserveAirSite = Collision.DrownCollision(landing, player.width, player.height, player.gravDir)
                    && GroundedAirTravelFrames(player, player.position, localHorizon) > localHorizon;
            }
            bool pocket = slot >= 0 && grounded && (canSeal && FindSealedPocket(player) || FindPocket(player));
            if (!pocket && stranded && slot >= 0 && grounded)
            {
                int rescueBudget = DrowningSurvivalBudget(player);
                pocket = usingHealthBudget = rescueBudget > budget
                    && (canSeal && FindSealedPocketWithin(player, rescueBudget) || FindPocket(player, rescueBudget));
            }
            if (!pocket)
            {
                retry = 15;
                bool straddling = (int)MathF.Ceiling(player.Right.X / 16) - (int)(player.Left.X / 16) > 2;
                if (slot >= 0 && canSeal && (preserveAirSite || stillFrames >= 45 || straddling || budget <= EscapeReserveFrames + 110)
                    && TryFindPocketApproach(player, budget, preserveAirSite, out var target, out int frames))
                {
                    if (RecedingNav.Active) RecedingNav.InterruptForSurvival();
                    pocketApproach = target;
                    pocketApproachFrames = frames;
                    DiagLog.Write($"[survival-air] moving_to_pocket_site pos={player.position} target={target} budget_frames={budget} before_descent={preserveAirSite}");
                    return ApplyPocketApproach(player, target, submerged, budget, out _);
                }
                if (stillFrames >= 45 && !player.controlUseItem && player.itemAnimation == 0)
                    return ApplySurface(player, submerged, budget, idleWithoutPocket: true);
                return false;
            }
            if (!reachedPocketSite && !preserveAirSite && budget > plannedFrames + EscapeReserveFrames)
            {
                dig.Clear(); seal.Clear(); clearShell.Clear(); sealedPocket = false;
                retry = Math.Clamp((budget - plannedFrames - EscapeReserveFrames) / 2, 1, 15);
                return false;
            }
            if (RecedingNav.Active) RecedingNav.InterruptForSurvival();
            if (player.velocity.X != 0)
            {
                dig.Clear(); seal.Clear(); clearShell.Clear();
                sealedPocket = false;
                brakingForPocket = true;
                ReleaseInputs(player);
                return true;
            }
            savedSlot = player.selectedItem;
            active = true; idle = elapsed = dryFrames = 0;
            DiagLog.Write($"[survival-air] start breath={player.breath} target_x={destinationX} tiles={dig.Count} clear_shell={clearShell.Count} seal={seal.Count} planned_frames={plannedFrames} budget_frames={budget} health_budget={usingHealthBudget} pick={player.inventory[slot].pick}");
            AgentChat.Say("Low air. Making an air pocket.");
        }
        ReleaseInputs(player);
        elapsed++;
        dryFrames = submerged ? 0 : dryFrames + 1;
        if (dryFrames == 1)
            DiagLog.Write($"[survival-air] first_air frames={elapsed} breath={player.breath} dig={dig.Count} seal={seal.Count} pos={player.position}");
        if (!submerged && player.breath >= player.breathMax && player.velocity.Y == 0 && VanillaTerrainPlan.HasSupport(player))
        {
            Recoveries++;
            DiagLog.Write($"[survival-air] recovered frames={elapsed} hp={player.statLife}");
            Cancel(player);
            return true;
        }
        if (!sealedPocket && elapsed > plannedFrames && player.breath >= player.breathMax
            && dig.Count == 0 && clearShell.Count == 0 && seal.Count == 0)
        {
            DiagLog.Write($"[survival-air] refilled frames={elapsed} breath={player.breath} submerged={submerged}");
            Reset(player);
            return false;
        }
        if (sealedPocket && dig.Count == 0 && seal.Count == 0 && clearShell.Count == 0
            && player.velocity.Y > 0 && TryPlaceShelf(player)) return true;
        if (!submerged)
        {
            idle = 0;
            player.controlJump = player.velocity.Y < 0 && player.jump > 0;
            return true;
        }
        if (elapsed > plannedFrames || ++idle > 180)
        {
            DiagLog.Write($"[survival-air] stalled remaining={dig.Count} breath={player.breath}");
            if (sealedPocket && dig.Count == 0 && clearShell.Count == 0 && seal.Count == 0)
            {
                int rescueBudget = DrowningSurvivalBudget(player);
                if (FindSealedPocketWithin(player, rescueBudget, requireExcavation: true) || FindPocket(player, rescueBudget))
                {
                    usingHealthBudget = true;
                    idle = elapsed = 0;
                    DiagLog.Write($"[survival-air] replan reason=sealed_but_submerged breath={player.breath} hp={player.statLife} dig={dig.Count} budget_frames={rescueBudget}");
                    return true;
                }
                Reset(player);
                return ApplySurface(player, submerged, budget);
            }
            Reset(player); retry = 60;
            return true;
        }
        while (dig.Count > 0 && !Main.tile[dig.Peek().X, dig.Peek().Y].HasTile)
        { dig.Dequeue(); idle = 0; }
        while (clearShell.Count > 0 && !Main.tile[clearShell.Peek().X, clearShell.Peek().Y].HasTile)
        { clearShell.Dequeue(); idle = 0; }
        while (seal.Count > 0 && StopsWater(seal.Peek().X, seal.Peek().Y))
        { seal.Dequeue(); idle = 0; }
        if (clearShell.Count == 0 && seal.Count > 0)
        {
            var target = seal.Peek();
            if (player.Hitbox.Intersects(new Rectangle(target.X * 16, target.Y * 16, 16, 16)))
            {
                DiagLog.Write($"[survival-air] replan reason=seal_overlaps_player tile={target} pos={player.position}");
                Reset(player);
                return true;
            }
            player.selectedItem = blockSlot;
            if (player.HeldItem.IsAir || !Reach.CanPlace(player, target.X, target.Y)
                || !LavaSafety.CanMine(target.X, target.Y)
                || AgentTools.Control.CheckAt(ControlBehavior.Placement, target.X, target.Y) != null)
            {
                DiagLog.Write($"[survival-air] seal_unavailable tile={target} material={player.HeldItem.type} pos={player.position}");
                Reset(player); retry = 15; return true;
            }
            player.delayUseItem = false; player.mouseInterface = false;
            Cursor.AimTile(target.X, target.Y);
            player.controlUseItem = true;
            return true;
        }
        if (clearShell.Count > 0 || dig.Count > 0)
        {
            var target = clearShell.Count > 0 ? clearShell.Peek() : dig.Peek();
            int excavationBudget = usingHealthBudget ? DrowningSurvivalBudget(player) : budget;
            if (!CanDig(player, target.X, target.Y)
                || DigTable.CostFrames(target.X, target.Y, player, player.inventory[slot]) + 60 > excavationBudget)
            {
                DiagLog.Write($"[survival-air] excavation_unavailable tile={target} breath={player.breath} pos={player.position}");
                Reset(player); retry = 15; return true;
            }
            player.selectedItem = slot;
            player.delayUseItem = false; player.mouseInterface = false;
            Cursor.AimTile(target.X, target.Y);
            player.controlUseItem = true;
        }
        else
        {
            player.controlRight = player.position.X < destinationX - 2;
            player.controlLeft = player.position.X > destinationX + 2;
            player.controlJump = player.velocity.Y < 0 && player.jump > 0
                || player.velocity.Y == 0 && player.releaseJump;
            if (!Collision.DrownCollision(player.position, player.width, player.height, player.gravDir)) idle = 0;
        }
        return true;
    }

    static void ReleaseInputs(Player player) =>
        player.controlLeft = player.controlRight = player.controlJump = player.controlDown = player.controlUp = player.controlUseItem = false;

    static bool ApplyPocketApproach(Player player, Vector2 target, bool submerged, int budget, out bool reached)
    {
        var delta = target - player.position;
        reached = submerged && Math.Abs(delta.Y) < 16 && Math.Abs(delta.X) <= 2 && player.velocity == Vector2.Zero;
        if (!submerged || budget <= 120 || pocketApproachFrames-- <= 0 || delta.Y < -2 || reached)
        {
            pocketApproach = null;
            retry = 0;
            return false;
        }
        bool dropping = delta.Y > 2 && (player.velocity.Y != 0 || StandingOnPlatform(player));
        bool coasting = false;
        if (!dropping && player.velocity.Y == 0 && Math.Sign(delta.X) == Math.Sign(player.velocity.X))
        {
            float speed = Math.Abs(player.velocity.X);
            float slowdown = PhysicsSimulator.Params.FromPlayer(player).RunSlowdown;
            if (slowdown > 0)
            {
                int brakingFrames = (int)(speed / slowdown);
                float stoppingDistance = brakingFrames * (speed - slowdown * (brakingFrames + 1) / 2);
                coasting = Math.Abs(delta.X) <= stoppingDistance + 2;
            }
        }
        player.controlDown = dropping;
        player.controlLeft = !dropping && !coasting && delta.X < -2;
        player.controlRight = !dropping && !coasting && delta.X > 2;
        player.controlUp = player.controlUseItem = player.controlJump = false;
        return true;
    }

    static bool StandingOnPlatform(Player player)
    {
        int floor = (int)((player.Bottom.Y + 1) / 16);
        int left = (int)(player.Left.X / 16);
        int right = (int)((player.Right.X - 1) / 16);
        for (int x = left; x <= right; x++)
        {
            var tile = Main.tile[x, floor];
            if (tile.HasUnactuatedTile && Main.tileSolidTop[tile.TileType]) return true;
        }
        return false;
    }

    static bool TryFindPocketApproach(Player player, int budget, bool preserveAirSite, out Vector2 target, out int travelFrames)
    {
        target = default;
        travelFrames = 0;
        if (!AgentTools.ControlAllows(ControlBehavior.Survival, ControlChannels.Movement, delegated: true)) return false;
        var origin = player.position;
        bool up = Collision.up, down = Collision.down, stair = Collision.stair, stairFall = Collision.stairFall;
        try
        {
            bool Safe(Vector2 position) => !Collision.LavaCollision(position, player.width, player.height)
                && Collision.HurtTiles(position, player.width, player.height, player).type < 0
                && AgentTools.Control.BoundsAllowed(ControlBehavior.Survival, position.X / 16, position.Y / 16,
                    player.width / 16f, player.height / 16f);
            var stepDown = new Vector2(0, 2);
            int best = int.MaxValue;
            foreach (bool throughPlatform in new[] { false, true })
            {
                var floor = origin;
                bool foundFloor = false;
                for (int i = 0; i < Player.tileRangeY * 8; i++)
                {
                    var step = Collision.TileCollision(floor, stepDown, player.width, player.height, throughPlatform, throughPlatform);
                    floor += step;
                    if (!Safe(floor)) break;
                    if (step.Y >= stepDown.Y) continue;
                    foundFloor = true;
                    break;
                }
                if (!foundFloor) continue;
                float aligned = (int)(floor.X / 16) * 16 + (32 - player.width) / 2f - floor.X;
                foreach (float offset in new[] { 0, aligned, aligned + 16, aligned - 16, aligned + 32, aligned - 32 })
                {
                    var site = floor;
                    float distance = Math.Abs(offset);
                    bool reachable = true;
                    for (float moved = 0; moved < distance;)
                    {
                        float amount = Math.Min(2, distance - moved);
                        var step = new Vector2(Math.Sign(offset) * amount, 0);
                        if (Collision.TileCollision(site, step, player.width, player.height) != step)
                        { reachable = false; break; }
                        site += step;
                        if (!Safe(site) || Collision.TileCollision(site, stepDown, player.width, player.height, false, false).Y > 0)
                        { reachable = false; break; }
                        moved += amount;
                    }
                    if (!reachable || Vector2.DistanceSquared(origin, site) < 4) continue;
                    int approach = 24 + (int)Math.Ceiling(site.Y - origin.Y + 2 * distance);
                    player.position = site;
                    bool usable = FindSealedPocketWithin(player, budget - approach);
                    dig.Clear(); seal.Clear(); clearShell.Clear(); sealedPocket = false;
                    int total = approach + plannedFrames;
                    if (!usable || total >= best || !preserveAirSite && budget > total + EscapeReserveFrames) continue;
                    best = total;
                    target = site;
                    travelFrames = approach;
                }
                if (floor.Y == origin.Y && Collision.TileCollision(floor, stepDown, player.width, player.height, true, true).Y == 0)
                    break;
            }
            return best != int.MaxValue;
        }
        finally
        {
            player.position = origin;
            Collision.up = up;
            Collision.down = down;
            Collision.stair = stair;
            Collision.stairFall = stairFall;
        }
    }

    static bool TryPlaceShelf(Player player)
    {
        int y = (int)MathF.Ceiling(player.Bottom.Y / 16f);
        int x = (int)(player.Center.X / 16);
        var landing = new Vector2(player.position.X, y * 16f - player.height);
        if (!WorldGen.InWorld(x, y, 1) || Main.tile[x, y].HasTile
            || Collision.SolidCollision(landing, player.width, player.height)
            || AgentTools.Control.CheckAt(ControlBehavior.Placement, x, y) != null) return false;
        if (Collision.DrownCollision(landing, player.width, player.height, player.gravDir))
        {
            var nextLanding = landing - new Vector2(0, 16);
            if (Collision.SolidCollision(nextLanding, player.width, player.height)
                || Collision.DrownCollision(nextLanding, player.width, player.height, player.gravDir)) return false;
        }
        int platform = Array.FindIndex(player.inventory, 0, 10, item => !item.IsAir && item.type == ItemID.WoodPlatform);
        int support = platform >= 0 ? platform : blockSlot;
        if (support < 0 || player.inventory[support].IsAir
            || !(platform >= 0 ? VanillaTerrainPlan.HasPlatformAnchor(x, y) : MazeWand.BlockAnchor(x, y))) return false;
        player.selectedItem = support;
        if (!Reach.CanPlace(player, x, y)) return false;
        player.delayUseItem = player.mouseInterface = false;
        Cursor.AimTile(x, y);
        player.controlUseItem = true;
        return true;
    }

    static bool ApplySurface(Player player, bool submerged, int budget, bool idleWithoutPocket = false)
    {
        float shoreDistance = surfaceTargetX is float target
            ? (target - player.position.X) * Math.Sign(target - surfaceOrigin.X) : 0;
        bool shoreReached = shoreDistance <= 2 || surfaceIdle >= 30;
        if (player.breath >= player.breathMax && (!surfacing && !idleWithoutPocket
            || surfacing && !submerged && shoreReached && (!surfaceRepeatsJump || player.velocity.Y == 0)))
        {
            if (surfacing)
            {
                Recoveries++;
                stranded = false;
                DiagLog.Write($"[survival-air] surfaced breath={player.breath} hp={player.statLife} pos={player.position}");
            }
            surfacing = false;
            failedSurfaceMoves = 0;
            return false;
        }
        bool canSwim = player.accFlipper || player.wingTime > 0;
        if (!surfacing)
        {
            if (!submerged) return false;
            if (failedSurfaceMoves != 0 && player.velocity.Y == 0
                && Vector2.DistanceSquared(player.position, failedSurfaceOrigin) >= 32 * 32)
                failedSurfaceMoves = 0;
            if (!idleWithoutPocket && retry > 0 && budget > EscapeReserveFrames) return false;
            long tick = (long)Main.GameUpdateCount;
            bool probeLongRoute = !player.mount.Active && player.grapCount == 0 && tick >= nextSurfaceRouteProbe
                && budget <= EscapeReserveFrames + SurfaceRouteHorizon;
            if (!idleWithoutPocket && budget > EscapeReserveFrames + 110 && !probeLongRoute) return false;
            if (probeLongRoute) nextSurfaceRouteProbe = tick + 15;
            var exit = player.velocity.Y == 0 ? FindGroundedExit(player) : null;
            bool repeatsJump = false;
            (int Pixels, int Frames) ascent = (!canSwim && player.velocity.Y == 0
                || (failedSurfaceMoves & SurfaceMoveBit(0, jump: true)) != 0) ? default : AirRise(player, canSwim);
            if (ascent.Pixels > 0 && (exit == null || ascent.Frames <= exit.Value.Frames))
                exit = (null, ascent.Frames, 0, true);
            if (exit == null && probeLongRoute)
            {
                int horizon = Math.Min(SurfaceRouteHorizon, DrowningSurvivalBudget(player));
                foreach (int direction in new[] { player.direction, -player.direction })
                {
                    if ((failedSurfaceMoves & SurfaceMoveBit(direction, jump: true)) != 0) continue;
                    var route = FindGroundedAir(player, player.position, player.velocity, direction, jump: true,
                        exit?.Frames - 1 ?? horizon, repeatJump: true);
                    if (route is not { } dry) continue;
                    exit = (dry.Position.X, dry.Frames, direction, true);
                    repeatsJump = true;
                }
            }
            if (exit is not { } selected || budget > EscapeReserveFrames + selected.Frames) return false;
            if (RecedingNav.Active) RecedingNav.InterruptForSurvival();
            surfacing = true;
            surfaceOrigin = player.position;
            surfaceTargetX = selected.X;
            surfaceDirection = selected.Direction;
            surfaceUsesJump = selected.Jump;
            surfaceRepeatsJump = repeatsJump;
            surfaceBestDistance = selected.X is float destination ? Math.Abs(destination - player.position.X) : 0;
            surfaceJumpStarted = player.velocity.Y != 0;
            surfaceReachedAir = false;
            surfacePeakY = player.position.Y;
            surfaceBestBreath = player.breath;
            surfaceIdle = 0;
            DiagLog.Write($"[survival-air] surfacing breath={player.breath} budget_frames={budget} direction={surfaceDirection} jump={surfaceUsesJump} repeat_jump={surfaceRepeatsJump} target_x={surfaceTargetX} estimated_frames={selected.Frames} x={surfaceOrigin.X:0.##} y={surfaceOrigin.Y:0.##} vy={player.velocity.Y:0.##}");
            AgentChat.Say("Low air. Surfacing.");
        }
        else
        {
            surfaceReachedAir |= !submerged;
            float distance = Math.Max(0, shoreDistance);
            if (player.position.Y < surfacePeakY - 1 || player.breath > surfaceBestBreath || distance < surfaceBestDistance - 1)
            {
                surfacePeakY = Math.Min(surfacePeakY, player.position.Y);
                surfaceBestBreath = Math.Max(surfaceBestBreath, player.breath);
                surfaceBestDistance = Math.Min(surfaceBestDistance, distance);
                surfaceIdle = 0;
            }
            else surfaceIdle++;
            surfaceJumpStarted |= player.velocity.Y != 0;
            bool jumpEnded = surfaceUsesJump && !surfaceRepeatsJump && !canSwim && surfaceJumpStarted
                && player.velocity.Y >= 0 && !player.AnyExtraJumpUsable();
            if (submerged && jumpEnded && surfaceReachedAir && player.velocity.Y > 0)
            {
                ReleaseInputs(player);
                return true;
            }
            if (submerged && jumpEnded && surfaceReachedAir && FindGroundedAir(player, surfaceDirection, jump: true) != null)
            {
                surfaceOrigin = player.position;
                surfacePeakY = player.position.Y;
                surfaceBestBreath = player.breath;
                surfaceIdle = 0;
                surfaceJumpStarted = surfaceReachedAir = jumpEnded = false;
            }
            if (submerged && (surfaceIdle >= 30 || jumpEnded))
            {
                surfacing = false;
                failedSurfaceMoves |= SurfaceMoveBit(surfaceDirection, surfaceUsesJump);
                failedSurfaceOrigin = surfaceOrigin;
                DiagLog.Write($"[survival-air] ascent_failed breath={player.breath} rise={surfaceOrigin.Y - surfacePeakY:0.##}");
                return false;
            }
        }
        player.controlLeft = player.controlRight = player.controlDown = player.controlUseItem = false;
        if (surfaceTargetX is float shoreX)
        {
            player.controlLeft = shoreX < surfaceOrigin.X && player.position.X > shoreX + 2;
            player.controlRight = shoreX > surfaceOrigin.X && player.position.X < shoreX - 2;
            if (!surfaceUsesJump)
            {
                player.controlJump = player.controlUp = false;
                return true;
            }
        }
        if (surfaceRepeatsJump)
        {
            player.controlJump = player.velocity.Y < 0 && player.jump > 0
                || player.velocity.Y == 0 && player.releaseJump && submerged;
            player.controlUp = false;
            return true;
        }
        player.controlUp = submerged && !player.gravControl && !player.gravControl2;
        player.controlJump = player.accFlipper ? submerged && player.releaseJump
            : canSwim || (submerged && (surfaceJumpStarted || player.releaseJump))
                || surfaceJumpStarted && player.velocity.Y < 0;
        if (submerged && !canSwim && player.AnyExtraJumpUsable() && player.velocity.Y >= 0 && player.velocity.Y != 0)
            player.controlJump = player.releaseJump;
        return true;
    }

    static int SurfaceMoveBit(int direction, bool jump) => 1 << (direction + 1 + (jump ? 3 : 0));

    static (float? X, int Frames, int Direction, bool Jump)? FindGroundedExit(Player player)
    {
        float rememberedDistance = lastDryPosition.X - player.position.X;
        var age = (long)Main.GameUpdateCount - lastDryTick;
        int rememberedDirection = lastDryActor == player.whoAmI && age >= 0 && age <= 1800
            && Math.Abs(lastDryPosition.Y - player.position.Y) <= 4 ? Math.Sign(rememberedDistance) : 0;
        int first = rememberedDirection == 0 ? player.direction : rememberedDirection;
        (float? X, int Frames, int Direction, bool Jump)? best = null;
        void Consider(int direction, bool jump)
        {
            if ((failedSurfaceMoves & SurfaceMoveBit(direction, jump)) != 0) return;
            if (FindGroundedAir(player, direction, jump, best?.Frames ?? 96) is not { } exit
                || best is { } current && current.Frames <= exit.Frames) return;
            best = (direction == 0 ? null : exit.Position.X, exit.Frames, direction, jump);
        }
        Consider(first, jump: false);
        Consider(-first, jump: false);
        Consider(0, jump: true);
        Consider(first, jump: true);
        Consider(-first, jump: true);
        return best;
    }

    static (Vector2 Position, int Frames)? FindGroundedAir(Player player, int direction, bool jump, int maxFrames = 96)
        => FindGroundedAir(player, player.position, player.velocity, direction, jump, maxFrames);

    internal static int GroundedAirTravelFrames(Player player, Vector2 landing, int maxFrames)
    {
        int best = maxFrames + 1;
        for (int direction = -1; direction <= 1; direction++)
        {
            if (direction != 0 && FindGroundedAir(player, landing, Vector2.Zero, direction, jump: false,
                Math.Min(maxFrames, best - 1)) is { } walk) best = walk.Frames;
            if (FindGroundedAir(player, landing, Vector2.Zero, direction, jump: true,
                Math.Min(maxFrames, best - 1)) is { } jump) best = jump.Frames;
        }
        return best;
    }

    static (Vector2 Position, int Frames)? FindGroundedAir(Player player, Vector2 origin, Vector2 velocity,
        int direction, bool jump, int maxFrames, bool repeatJump = false)
    {
        bool up = Collision.up, down = Collision.down, stair = Collision.stair, stairFall = Collision.stairFall;
        bool honey = Collision.honey, shimmer = Collision.shimmer;
        var parameters = PhysicsSimulator.Params.FromPlayer(player);
        var state = new PhysicsSimulator.State
        {
            Px = origin.X, Py = origin.Y, Vx = velocity.X, Vy = velocity.Y,
            Grounded = velocity.Y == 0f, WasWet = Collision.WetCollision(origin, player.width, player.height)
        };
        if (jump && state.Grounded) state.JumpFramesLeft = PhysicsSimulator.JumpHeightAt(state, parameters);
        else if (repeatJump && jump && velocity.Y < 0f && player.jump > 0)
        {
            state.JumpFramesLeft = player.jump;
            state.JumpHStart = PhysicsSimulator.JumpHeightAt(state, parameters);
        }
        var input = new PhysicsSimulator.ControlInput { Left = direction < 0, Right = direction > 0, Jump = state.JumpFramesLeft > 0 };
        int fallStart = state.Grounded ? (int)(origin.Y / 16) : player.fallStart;
        (Vector2 Position, int Frames)? firstAir = null;
        var landing = origin;
        int breathingFrames = 0;
        try
        {
            for (int frame = 1; frame <= maxFrames; frame++)
            {
                float previousX = state.Px;
                state = PhysicsSimulator.Step(state, input, parameters, out bool wall, out _);
                var position = new Vector2(state.Px, state.Py);
                if ((!jump && wall && state.Grounded && state.Px == previousX)
                    || Collision.LavaCollision(position, player.width, player.height)
                    || Collision.HurtTiles(position, player.width, player.height, player).type >= 0
                    || !AgentTools.Control.BoundsAllowed(ControlBehavior.Survival, position.X / 16, position.Y / 16,
                        player.width / 16f, player.height / 16f)) break;
                if (state.Grounded && FallSafety.LandingDamage(player, position, fallStart) > 0) break;
                fallStart = FallSafety.ResetDistance(player, position, fallStart, state.Vy, frame);
                if (repeatJump)
                {
                    bool canBreathe = !Collision.DrownCollision(position, player.width, player.height, player.gravDir)
                        && !Collision.SolidCollision(position, player.width, player.height);
                    breathingFrames = canBreathe ? breathingFrames + 1 : 0;
                    if (canBreathe && (state.Grounded || breathingFrames >= 30)) return (position, frame);
                }
                else if ((state.Grounded || jump) && !Collision.DrownCollision(position, player.width, player.height, player.gravDir))
                {
                    if (Collision.SolidCollision(position, player.width, player.height)) break;
                    if (jump) return (position, frame);
                    firstAir ??= (position, frame);
                    if (Math.Abs(position.X - firstAir.Value.Position.X) >= player.width
                        && !Collision.WetCollision(position, player.width, player.height)) return (position, frame);
                }
                if (jump && state.Vy >= 0)
                {
                    if (!repeatJump) break;
                    input.Jump = false;
                    if (!state.Grounded) continue;
                    if (Vector2.DistanceSquared(position, landing) < 1) break;
                    landing = position;
                    state.JumpFramesLeft = PhysicsSimulator.JumpHeightAt(state, parameters);
                    input.Jump = true;
                }
            }
        }
        finally
        {
            Collision.up = up; Collision.down = down; Collision.stair = stair; Collision.stairFall = stairFall;
            Collision.honey = honey; Collision.shimmer = shimmer;
        }
        return firstAir;
    }

    static (int Pixels, int Frames) AirRise(Player player, bool canSwim)
    {
        bool extraJump = player.AnyExtraJumpUsable();
        if (!canSwim && player.velocity.Y != 0 && player.jump <= 0 && !extraJump) return default;
        float waterScale = player.ignoreWater || player.trident ? 1f : player.honeyWet || player.shimmerWet ? 0.25f : 0.5f;
        float speed = Player.jumpSpeed * waterScale;
        int hold = player.velocity.Y == 0 ? Player.jumpHeight : player.jump;
        int reach = canSwim ? 128 : Math.Min(128, Math.Max(extraJump ? 32 : 0, (int)(hold * speed)));
        bool collisionUp = Collision.up, collisionDown = Collision.down;
        try
        {
            for (int pixels = 4; pixels <= reach; pixels += 4)
            {
                var rise = new Vector2(0, -pixels);
                if (Collision.TileCollision(player.position, rise, player.width, player.height).Y != rise.Y) return default;
                if (!Collision.DrownCollision(player.position + rise, player.width, player.height, player.gravDir))
                    return (pixels, 24 + (int)Math.Ceiling(pixels / Math.Max(1f, canSwim ? 2f : speed)));
            }
        }
        finally { Collision.up = collisionUp; Collision.down = collisionDown; }
        return default;
    }

    static bool FindPocket(Player player, int? availableFrames = null)
    {
        int floor = (int)(player.Bottom.Y / 16);
        foreach (int direction in new[] { 1, -1 })
        {
            int entrance = direction > 0 ? (int)Math.Ceiling(player.Right.X / 16) : (int)(player.Left.X / 16) - 1;
            int left = direction > 0 ? entrance : entrance - 2;
            int pocketLeft = direction > 0 ? entrance + 1 : left;
            if (left < 2 || left + 4 >= Main.maxTilesX || floor < 7 || floor >= Main.maxTilesY - 1) continue;
            bool valid = true;
            for (int x = left; x < left + 3; x++)
                if (!SolidSeal(x, floor - 6)) valid = false;
            int back = direction > 0 ? left + 3 : left - 1;
            for (int y = floor - 5; y <= floor; y++)
                if (!SolidSeal(back, y)) valid = false;
            for (int x = left; x < left + 3; x++)
            for (int y = floor - 5; y <= floor; y++)
            {
                if (!SolidSeal(x, y) || !LavaSafety.CanMine(x, y)
                    || y < floor && !CanDig(player, x, y)) valid = false;
            }
            if (!valid) continue;
            for (int y = floor - 3; y < floor; y++) dig.Enqueue(new Point(entrance, y));
            for (int y = floor - 3; y >= floor - 5; y--)
            for (int x = pocketLeft; x < pocketLeft + 2; x++) dig.Enqueue(new Point(x, y));
            for (int y = floor - 2; y < floor; y++)
            for (int x = pocketLeft; x < pocketLeft + 2; x++) dig.Enqueue(new Point(x, y));
            destinationX = pocketLeft * 16 + (32 - player.width) / 2f;
            if (FitsBudget(player, availableFrames ?? BreathBudget(player)))
            {
                sealedPocket = false;
                return true;
            }
            dig.Clear(); seal.Clear();
        }
        return false;
    }

    static bool FindSealedPocket(Player player)
        => FindSealedPocketWithin(player, BreathBudget(player));

    static bool FindSealedPocketWithin(Player player, int budget, bool requireExcavation = false)
    {
        int left = (int)(player.Left.X / 16), floor = (int)(player.Bottom.Y / 16);
        if (left < 2 || left + 3 >= Main.maxTilesX || floor < 5 || floor + 5 >= Main.maxTilesY
            || player.Right.X > (left + 2) * 16) return false;
        blockSlot = -1;
        for (int i = 0; i < 10; i++)
        {
            var item = player.inventory[i];
            if (item.IsAir || item.createTile < 0 || !Main.tileSolid[item.createTile] || Main.tileSolidTop[item.createTile]
                || Main.tileFrameImportant[item.createTile] || TileID.Sets.Falling[item.createTile]) continue;
            if (blockSlot < 0 || item.stack > player.inventory[blockSlot].stack) blockSlot = i;
        }
        if (blockSlot < 0) return false;

        (Point[] Dig, Point[] Seal, Point[] ClearShell, int Frames)? best = null;
        for (int depth = 2; depth <= 4; depth++)
        {
            for (int column = left; column <= left + 2; column++)
            {
                bool keepFooting = column <= left + 1;
                if (keepFooting && !SolidSeal(column == left ? left + 1 : left, floor)) continue;
                bool stableFooting = keepFooting && !TileID.Sets.Falling[Main.tile[column == left ? left + 1 : left, floor].TileType];
                for (int wider = stableFooting ? 1 : 0; wider >= 0; wider--)
                {
                    if (PlanEnclosure(player, left, floor, depth, keepFooting ? column : null, wider == 1)
                        && (dig.Count > 0 || !requireExcavation && seal.Count > 0)
                        && FitsBudget(player, (best?.Frames ?? budget + 1) - 1))
                    {
                        best = (dig.ToArray(), seal.ToArray(), clearShell.ToArray(), plannedFrames);
                    }
                    dig.Clear(); seal.Clear(); clearShell.Clear();
                }
            }
        }
        if (best is not { } plan) return false;
        foreach (Point point in plan.Dig) dig.Enqueue(point);
        foreach (Point point in plan.Seal) seal.Enqueue(point);
        foreach (Point point in plan.ClearShell) clearShell.Enqueue(point);
        destinationX = player.position.X;
        plannedFrames = plan.Frames;
        sealedPocket = true;
        return true;
    }

    static bool PlanEnclosure(Player player, int left, int floor, int depth, int? digColumn, bool widerBasin)
    {
        var interior = new HashSet<Point>();
        var protectedFurniture = new HashSet<Point>();
        for (int y = floor - 3; y < floor + depth; y++)
        for (int x = left; x <= left + 1; x++)
            if (y < floor || digColumn == null || x == digColumn || widerBasin && y > floor)
                interior.Add(new Point(x, y));

        var boundaries = new HashSet<Point>();
        var scan = new Queue<Point>(interior);
        while (scan.TryDequeue(out var cell))
        {
            foreach (Point offset in adjacent)
            {
                Point edge = cell + offset;
                if (interior.Contains(edge) || boundaries.Contains(edge)) continue;
                if (!WorldGen.InWorld(edge.X, edge.Y, 1)) return false;
                var tile = Main.tile[edge.X, edge.Y];
                if (widerBasin && edge.Y >= floor && edge.Y < floor + depth && edge.X >= left - 2 && edge.X <= left + 3
                    && tile.HasTile && Main.tileFrameImportant[tile.TileType] && !StopsWater(edge.X, edge.Y)
                    && !DigTable.MineableWith(edge.X, edge.Y, player.inventory[slot].pick))
                {
                    interior.Add(edge);
                    protectedFurniture.Add(edge);
                    scan.Enqueue(edge);
                }
                else boundaries.Add(edge);
            }
        }
        boundaries.Add(new Point(left - 1, floor - 4));
        boundaries.Add(new Point(left + 2, floor - 4));

        var pending = new List<Point>();
        var planned = new HashSet<Point>();
        int water = 0, capacity = 0;
        foreach (var point in interior)
        {
            int x = point.X, y = point.Y;
            if (!LavaSafety.CanMine(x, y)) return false;
            if (y >= floor - 2) capacity += 255;
            if (!StopsWater(x, y)) water += y < floor ? 255 : Main.tile[x, y].LiquidAmount;
        }
        if (digColumn == null) capacity += 255;
        if (water + (widerBasin ? 64 : 0) > capacity) return false;

        foreach (var point in boundaries)
        {
            int x = point.X, y = point.Y;
            if (StopsWater(x, y)) continue;
            if (player.Hitbox.Intersects(new Rectangle(x * 16, y * 16, 16, 16)) || !LavaSafety.CanMine(x, y)) return false;
            pending.Add(point);
            if (Main.tile[x, y].HasTile) clearShell.Enqueue(point);
        }
        pending.Sort((a, b) => a.Y != b.Y ? b.Y.CompareTo(a.Y) : a.X.CompareTo(b.X));
        while (pending.Count > 0)
        {
            int ready = pending.FindIndex(point => Main.tile[point.X, point.Y].WallType > 0
                || Anchored(point.X - 1, point.Y) || Anchored(point.X + 1, point.Y)
                || Anchored(point.X, point.Y - 1) || Anchored(point.X, point.Y + 1));
            if (ready < 0) return false;
            var point = pending[ready];
            seal.Enqueue(point);
            planned.Add(point);
            pending.RemoveAt(ready);
        }
        for (int y = floor - 3; y < floor + depth; y++)
        for (int x = left; x <= left + 1; x++)
        {
            var point = new Point(x, y);
            if (interior.Contains(point) && !protectedFurniture.Contains(point)
                && (y < floor ? StopsWater(x, y) : Main.tile[x, y].HasTile)) dig.Enqueue(point);
        }
        return true;

        bool Anchored(int x, int y) => StopsWater(x, y) || planned.Contains(new Point(x, y));
    }

    internal static int BreathBudget(Player player) => Math.Max(0, player.breath * Math.Max(1, player.breathCDMax) - player.breathCD);

    static int DrowningSurvivalBudget(Player player) =>
        Math.Max(0, (player.breath + Math.Max(0, (player.statLife - 1) / 2)) * Math.Max(1, player.breathCDMax) - player.breathCD);

    static bool CanDig(Player player, int x, int y)
        => Reach.CanMine(player, x, y, player.inventory[slot])
            && AgentTools.Control.CheckAt(ControlBehavior.Mining, x, y) == null
            && LavaSafety.CanMine(x, y) && DigTable.MineableWith(x, y, player.inventory[slot].pick);

    static bool FitsBudget(Player player, int budget)
    {
        int frames = 120;
        var visited = new HashSet<Point>();
        foreach (var queue in new[] { clearShell, dig })
        foreach (var tile in queue)
        {
            if (!visited.Add(tile)) continue;
            if (!CanDig(player, tile.X, tile.Y)) return false;
            frames += DigTable.CostFrames(tile.X, tile.Y, player, player.inventory[slot]) + 2;
            if (frames > budget) return false;
        }
        if (seal.Count > 0)
        {
            var block = player.inventory[blockSlot];
            if (block.stack < seal.Count) return false;
            int previousSlot = player.selectedItem;
            try
            {
                player.selectedItem = blockSlot;
                foreach (var tile in seal)
                {
                    if (!Reach.CanPlace(player, tile.X, tile.Y) || !LavaSafety.CanMine(tile.X, tile.Y)
                        || AgentTools.Control.CheckAt(ControlBehavior.Placement, tile.X, tile.Y) != null) return false;
                    frames += Math.Max(1, block.useAnimation) + 2;
                }
            }
            finally { player.selectedItem = previousSlot; }
        }
        plannedFrames = frames;
        return frames <= budget;
    }

    static bool SolidSeal(int x, int y)
    {
        var tile = Main.tile[x, y];
        return tile.HasTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType]
            && !tile.IsActuated && !tile.IsHalfBlock && tile.Slope == SlopeType.Solid;
    }

    static bool StopsWater(int x, int y)
    {
        var tile = Main.tile[x, y];
        return tile.HasUnactuatedTile && Main.tileSolid[tile.TileType] && !Main.tileSolidTop[tile.TileType];
    }
}
