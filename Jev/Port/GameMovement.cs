using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind.JevariaCombat;

public sealed class GameMovement : IMovementDriver
{
    internal static JsonObject GrappleState(Player player, bool findAnchors)
    {
        float range = HookRange(player);
        var anchors = new JsonArray();
        var state = new JsonObject { ["equipped_type"] = player.miscEquips[4].type,
            ["usable"] = range > 0, ["range_pixels"] = range, ["latched"] = player.grapCount > 0,
            ["origin_x"] = ActExecutor.OriginCx(player), ["origin_y"] = ActExecutor.OriginCy(player),
            ["anchors"] = anchors };
        if (!findAnchors || range <= 0 || player.dead || player.grapCount > 0 || player.mount.Active || player.gravDir != 1) return state;
        var seen = new HashSet<(int X, int Y)>();
        foreach (var (horizontal, vertical) in new[] { (0, -1), (-1, -1), (1, -1), (-1, 0), (1, 0) })
        {
            if (!TryHookPoint(player, horizontal, vertical, vertical == 0, out var point)) continue;
            int x = (int)(point.X / 16), y = (int)(point.Y / 16);
            if (seen.Contains((x, y)) || VanillaContactRegion.Hazard(x, y)) continue;
            Vector2 delta = point - player.Center;
            float length = delta.Length();
            bool clear = true;
            for (float travelled = 8; travelled < length - 40; travelled += 8)
            {
                Vector2 position = player.position + delta * (travelled / length);
                if (!VanillaContactRegion.SafeBody(position, player.width, player.height)
                    || AgentTools.Control.ForbiddenAt(ControlBehavior.Navigation, (int)((position.X + player.width / 2f) / 16),
                        (int)((position.Y + player.height - 2) / 16))) { clear = false; break; }
            }
            if (!clear) continue;
            seen.Add((x, y));
            anchors.Add(new JsonObject { ["x"] = x, ["y"] = y, ["distance_tiles"] = length / 16f,
                ["horizontal"] = horizontal, ["vertical"] = vertical });
        }
        return state;
    }

    internal const float MountEntrySpeed = 4f;
    public static int EquippedVerticalMount(Player player) => player.miscEquips[3].type switch
    {
        ItemID.SlimySaddle => MountID.Slime,
        ItemID.QueenSlimeMountSaddle => MountID.QueenSlime,
        _ => MountID.None
    };
    public const int HorizontalReserveCells = 35;
    public const int UpperReserveCells = 18;
    public const int LowerReserveCells = 4;

    public static bool Blocked(int horizontal, int vertical, BoundaryDistances solid,
        BoundaryDistances world, Vector2 velocity, float reserveScale = 1f, bool ordinaryHorizontal = false,
        bool ordinaryUp = false)
    {
        float horizontalReserve = Math.Max(HorizontalReserveCells * 16f,
            Math.Abs(velocity.X) * 60f * 1.2f) +
            Math.Max(0f, horizontal * velocity.X) * 18f;
        float upperReserve = Math.Max(UpperReserveCells * 16f,
            Math.Max(0f, -velocity.Y) * 60f * 0.6f) +
            5f * 16f + Math.Max(0f, -velocity.Y) * 18f;
        horizontalReserve *= reserveScale;
        upperReserve *= reserveScale;
        float wallReserve = ordinaryHorizontal ? Math.Max(1f, horizontal * velocity.X + 1f) : horizontalReserve;
        float ceilingReserve = ordinaryUp ? Math.Max(1f, 1f - velocity.Y) : upperReserve;
        return horizontal < 0 && (solid.Left <= wallReserve ||
                world.Left <= horizontalReserve + GameSensor.WorldEdgeCells * 16f) ||
            horizontal > 0 && (solid.Right <= wallReserve ||
                world.Right <= horizontalReserve + GameSensor.WorldEdgeCells * 16f) ||
            vertical < 0 && (solid.Up <= ceilingReserve ||
                world.Up <= upperReserve + GameSensor.WorldEdgeCells * 16f) ||
            vertical > 0 && (solid.Down <= LowerReserveCells * 16f * reserveScale ||
                world.Down <= (LowerReserveCells + GameSensor.WorldEdgeCells) * 16f);
    }

    public static IReadOnlyList<DodgeOption> AvailableActions(Player player,
        BoundaryDistances solid, BoundaryDistances world, bool hasHook, bool hasMount, float reserveScale = 1f)
    {
        var options = new List<DodgeOption> { new(DodgeIntent.Idle, null) };
        bool honey = player.honeyWet && !player.ignoreWater;
        bool confined = AgentTools.Control.HasSpatial(ControlBehavior.Dodge);
        float? honeyBelow = GameSensor.HoneyBelow(player);
        if (honey) reserveScale = Math.Min(reserveScale, .025f);
        (int X, Magnitude Size)[] horizontal =
        {
            (0, Magnitude.None), (-1, Magnitude.Small), (-1, Magnitude.Medium),
            (1, Magnitude.Small), (1, Magnitude.Medium)
        };
        (int Y, Magnitude Size)[] vertical =
        {
            (0, Magnitude.None), (-1, Magnitude.Small), (-1, Magnitude.Medium),
            (-1, Magnitude.Large), (1, Magnitude.Small), (1, Magnitude.Large)
        };
        var hookTargets = new Dictionary<(int X, int Y, bool NearHorizontal), Vector2?>();
        var arenaDrops = new Dictionary<int, bool>();
        foreach (var (x, horizontalSize) in horizontal)
        foreach (var (y, verticalSize) in vertical)
        {
            if (x == 0 && y == 0) continue;
            if (y > 0 && (honey || !confined && honeyBelow.HasValue)) continue;
            if (y < 0 && verticalSize == Magnitude.Small && !honey && !CanRiseWithJump(player)) continue;
            if (Blocked(x, y, solid, world, player.velocity, reserveScale, horizontalSize == Magnitude.Small,
                verticalSize == Magnitude.Small)) continue;
            bool horizontalHook = horizontalSize == Magnitude.Medium;
            bool upMount = y < 0 && verticalSize == Magnitude.Large;
            bool verticalHook = y < 0 && (verticalSize == Magnitude.Medium || upMount && NeedsRiseHook(player));
            bool downMount = y > 0 && verticalSize == Magnitude.Large;
            if (downMount && player.velocity.Y <= 0f) continue;
            if (y > 0 && confined)
            {
                if (downMount)
                {
                    if (!CanMountDive(player)) continue;
                }
                else
                {
                    if (!arenaDrops.TryGetValue(x, out bool hasLanding))
                        arenaDrops[x] = hasLanding = CanDive(player, player.position, player.velocity)
                            || ArenaDropHasLanding(player, x, honeyBelow);
                    if (!hasLanding) continue;
                }
            }
            if ((upMount || downMount) && !hasMount || downMount && horizontalHook) continue;
            Vector2? hookTarget = null;
            if (horizontalHook || verticalHook)
            {
                var direction = (horizontalHook ? x : 0, verticalHook ? y : 0,
                    horizontalHook && !verticalHook);
                if (!hookTargets.TryGetValue(direction, out hookTarget))
                {
                    if (hasHook && TryHookPoint(player, direction.Item1, direction.Item2,
                        direction.Item3, out Vector2 target))
                        hookTarget = target;
                    hookTargets[direction] = hookTarget;
                }
                if (hookTarget is null) continue;
            }
            if (!WithinAgentRegion(player, x, y, hookTarget, verticalSize)) continue;
            options.Add(new DodgeOption(new DodgeIntent(Compose(x, y), horizontalSize,
                verticalSize, false), hookTarget is Vector2 point
                    ? Vector2.Distance(player.Center, point) / 16f : null, hookTarget));
        }
        return options;
    }

    private static bool CanRiseWithJump(Player player) =>
        player.velocity.Y * player.gravDir <= 0f
        || player.AnyExtraJumpUsable() || player.wingTime > 0f;

    internal static bool NeedsRiseHook(Player player) =>
        !player.mount.Active && player.velocity.Y > -MountEntrySpeed && player.velocity.Y != 0f
        && player.jump <= 0 && !player.AnyExtraJumpUsable()
        && !(player.wingsLogic > 0 && player.wingTime > 0f);

    private ulong _hookSequence;
    private ulong _jumpSequence;
    private ulong? _arenaDropSequence;
    private float _arenaDropY;
    private bool _arenaDropReleased;
    internal bool GrappleActive => _autoHookActive;
    internal bool PvpPursuit { get; set; }
    private int _boostDirection;
    private int _pullHp;
    private ulong _coastUntil;
    internal bool Diving => _autoMountActive && _autoMountForDown;
    private bool _autoHookActive;
    private bool _jumpHeld;
    private int _jumpTicks;
    private ulong _hookIssuedTick;
    private ulong _hookLatchedTick;
    private ulong _hookCooldownUntil;
    private ulong _hookDeadline;
    private int _hookProjectile = -1;
    private int _hookIdentity;
    private Vector2 _hookTarget;
    private bool _autoMountActive;
    private int _autoMountType = MountID.None;
    private bool _autoMountForDown;
    private bool _mountRiseSeen;
    private ulong _mountStartTick;
    private (int Sequence, float Feet)? _mountRelease;
    private ulong _upMountSequence;

    internal DodgeIntent? ContinueMount(Player player, DodgeIntent next, int sequence)
    {
        if (!_autoMountActive || !player.mount.Active || player.mount.Type != _autoMountType) return null;
        var (horizontal, vertical) = Components(next.Direction);
        int sign = _autoMountForDown ? 1 : -1;
        if (next.Dash || next.HorizontalSize == Magnitude.Medium || next.VerticalSize >= Magnitude.Medium
            || vertical == -sign || player.velocity.Y * sign <= 0)
        {
            _mountRelease = null;
            return null;
        }
        var release = _mountRelease ??= (sequence, player.Bottom.Y);
        if (sequence != release.Sequence || (player.Bottom.Y - release.Feet) * sign >= player.height - Mount.GetHeightBoost(_autoMountType))
            return null;
        return new DodgeIntent(Compose(horizontal, sign), next.HorizontalSize, Magnitude.Large, false);
    }

    internal static void PreventHoneyPlatformDrop(Player player)
    {
        if (!player.controlDown || player.honeyWet || player.ignoreWater || player.gravDir != 1
            || player.waterWalk || player.waterWalk2 || GameSensor.HoneyBelow(player) is not float honeyBelow) return;
        int horizontal = (player.controlRight ? 1 : 0) - (player.controlLeft ? 1 : 0);
        if (AgentTools.Control.HasSpatial(ControlBehavior.Dodge) && ArenaDropHasLanding(player, horizontal, honeyBelow)) return;
        bool up = Collision.up, down = Collision.down;
        try
        {
            var step = new Vector2(player.velocity.X, Math.Max(1, player.velocity.Y + player.gravity));
            float catchY = Collision.TileCollision(player.position, step, player.width, player.height, false, false).Y;
            if (catchY < step.Y && Collision.TileCollision(player.position, step,
                player.width, player.height, true, true).Y > catchY)
                player.controlDown = false;
        }
        finally { Collision.up = up; Collision.down = down; }
    }

    internal static void PreventHoneyEdgeDrop(Player player)
    {
        if (player.ignoreWater || player.honeyWet || player.waterWalk || player.waterWalk2
            || player.velocity.Y != 0 || player.gravDir != 1 || player.grapCount > 0 || player.mount.Active) return;
        int input = (player.controlRight ? 1 : 0) - (player.controlLeft ? 1 : 0);
        float speed = player.velocity.X;
        float slowdown = player.runSlowdown;
        if (input == 0 && speed == 0 || slowdown <= 0) return;
        float projectedSpeed = speed + input * player.runAcceleration;
        bool up = Collision.up, down = Collision.down;
        try
        {
            bool Supported(float offset) => Collision.TileCollision(player.position + new Vector2(offset, 0),
                Vector2.UnitY, player.width, player.height, false, false).Y < 1f;
            bool UnsafeStop(float vx)
            {
                float travel = vx + vx * Math.Abs(vx) / (2 * slowdown);
                for (float offset = Math.Min(8, Math.Abs(travel)); offset > 0; offset = Math.Min(offset + 8, Math.Abs(travel)))
                {
                    float dx = Math.Sign(vx) * offset;
                    if (!Supported(dx))
                    {
                        var footprint = player.Hitbox;
                        footprint.Offset((int)Math.Round(dx), 0);
                        if (GameSensor.HoneyBelow(player, footprint).HasValue) return true;
                    }
                    if (offset == Math.Abs(travel)) break;
                }
                return false;
            }
            if (!Supported(0) || !UnsafeStop(projectedSpeed)) return;
            bool brake = speed != 0 && UnsafeStop(speed);
            player.controlLeft = brake && speed > 0;
            player.controlRight = brake && speed < 0;
        }
        finally { Collision.up = up; Collision.down = down; }
    }

    public ActionResult Apply(Player player, DodgeIntent intent, CombatSnapshot snapshot) =>
        Apply(player, intent, snapshot, recoverAttachment: false);

    internal ActionResult Apply(Player player, DodgeIntent intent, CombatSnapshot snapshot, bool recoverAttachment, bool glide = false)
    {
        if (!intent.Valid) return new ActionResult(intent, DodgeIntent.Idle, "invalid intent");

        Vector2? plannedHook = null;
        foreach (DodgeOption option in snapshot.AvailableActions)
            if (option.Intent == intent) { plannedHook = option.HookTarget; break; }
        (int horizontal, int vertical) = Components(intent.Direction);
        bool honey = player.honeyWet && !player.ignoreWater;
        Magnitude horizontalSize = intent.HorizontalSize;
        Magnitude verticalSize = intent.VerticalSize;
        string reason = "";
        if (vertical < 0 && verticalSize == Magnitude.Small && !honey && !CanRiseWithJump(player))
        {
            vertical = 0;
            verticalSize = Magnitude.None;
            reason = "jump unavailable in air";
        }
        if (honey && vertical >= 0)
        {
            vertical = -1;
            verticalSize = snapshot.HasHook ? Magnitude.Medium : snapshot.HasMount ? Magnitude.Large : Magnitude.Small;
            reason = "honey escape";
        }
        else if (vertical > 0 && !AgentTools.Control.HasSpatial(ControlBehavior.Dodge) && GameSensor.HoneyBelow(player).HasValue)
        {
            vertical = 0; verticalSize = Magnitude.None;
            reason = "honey below platform";
        }
        if (!WithinAgentRegion(player, horizontal, vertical, plannedHook, verticalSize))
        {
            bool ordinaryDiagonal = horizontal != 0 && vertical != 0
                && horizontalSize == Magnitude.Small && verticalSize == Magnitude.Small && plannedHook == null;
            bool canMoveSideways = ordinaryDiagonal && WithinAgentRegion(player, horizontal, 0, null, Magnitude.None);
            bool canMoveVertically = ordinaryDiagonal && WithinAgentRegion(player, 0, vertical, null, verticalSize);
            if (canMoveSideways == canMoveVertically)
            {
                Release(player);
                BrakeAtArenaEdge(player);
                return new ActionResult(intent, DodgeIntent.Idle, "agent spatial constraint");
            }
            if (canMoveSideways) { vertical = 0; verticalSize = Magnitude.None; }
            else { horizontal = 0; horizontalSize = Magnitude.None; }
            reason = "kept allowed axis at arena boundary";
        }
        float reserve = honey ? Math.Min(snapshot.MovementReserveScale, .025f) : snapshot.MovementReserveScale;
        Rectangle box = player.Hitbox;
        BoundaryDistances solid = GameSensor.ScanSolids(box);
        BoundaryDistances world = new(box.Left, Main.maxTilesX * 16f - box.Right,
            box.Top, Main.maxTilesY * 16f - box.Bottom);

        if (Blocked(-1, 0, solid, world, player.velocity, reserve, horizontalSize == Magnitude.Small))
            if (horizontal < 0) { horizontal = 0; reason = "left blocked"; }
        if (Blocked(1, 0, solid, world, player.velocity, reserve, horizontalSize == Magnitude.Small))
            if (horizontal > 0) { horizontal = 0; reason = "right blocked"; }

        if (Blocked(0, -1, solid, world, player.velocity, reserve, ordinaryUp: verticalSize == Magnitude.Small))
        {
            if (vertical < 0) { vertical = 0; reason = "upper boundary"; }
        }
        if (Blocked(0, 1, solid, world, player.velocity, reserve))
        {
            if (vertical > 0) { vertical = 0; reason = "lower boundary"; }
        }

        int mountType = EquippedVerticalMount(player);
        if (verticalSize == Magnitude.Large && mountType == MountID.None)
        {
            verticalSize = vertical < 0 ? Magnitude.Medium : Magnitude.Small;
            reason = "vertical mount unavailable";
        }
        bool upMount = mountType != MountID.None && vertical < 0 && verticalSize == Magnitude.Large;
        bool downMount = mountType != MountID.None && vertical > 0 && verticalSize == Magnitude.Large;
        if (downMount && player.velocity.Y <= 0f)
        {
            downMount = false;
            verticalSize = Magnitude.Small;
            reason = "braking before descent";
        }
        if (downMount && horizontalSize == Magnitude.Medium)
        {
            horizontalSize = Magnitude.Small;
            reason = "horizontal grapple unavailable while mounted";
        }
        if (_autoMountActive && (!player.mount.Active || player.mount.Type != _autoMountType ||
            mountType != _autoMountType))
            DismountAuto(player);
        if (_autoMountActive && ((!upMount && !downMount) || upMount && _autoMountForDown ||
            downMount && !_autoMountForDown ||
            !_autoMountForDown && (_mountRiseSeen && player.velocity.Y >= 0f ||
            !_mountRiseSeen && Main.GameUpdateCount - _mountStartTick > 6)))
        {
            DismountAuto(player);
            reason = "vertical mount dismount";
        }

        if (horizontal == 0) horizontalSize = Magnitude.None;
        if (vertical == 0) verticalSize = Magnitude.None;
        bool horizontalHook = horizontal != 0 && horizontalSize == Magnitude.Medium;
        if (_autoMountActive && horizontalHook)
        {
            horizontalSize = Magnitude.Small;
            horizontalHook = false;
            reason = "hook deferred while mounted";
        }
        bool verticalHook = vertical < 0 && !_autoMountActive &&
            (verticalSize == Magnitude.Medium && (_autoHookActive || player.velocity.Y > -MountEntrySpeed)
            || upMount && (_autoHookActive || NeedsRiseHook(player)));
        bool wantHook = !downMount && (horizontalHook || verticalHook);
        float lead = PvpPursuit ? horizontal * (Main.player[snapshot.Boss.Id].Center.X - player.Center.X) : 0;
        bool pursuing = lead > player.width && !player.mount.Active && !upMount && !downMount && !honey;
        if (!pursuing || horizontal != _boostDirection) _coastUntil = 0;
        bool chain = pursuing && vertical == 0 && Main.GameUpdateCount < _coastUntil && !wantHook;
        bool grappleEnded = TrackGrapple(player);
        bool hookJump = _autoHookActive && _hookLatchedTick > 0 &&
            player.grapCount > 0 && Main.GameUpdateCount > _hookLatchedTick;
        bool hookFinished = _autoHookActive && _hookLatchedTick > 0 && player.grapCount == 0;
        if (_autoHookActive && player.grapCount > 0 && _hookLatchedTick == 0)
        {
            _hookLatchedTick = Main.GameUpdateCount;
            _pullHp = player.statLife;
            if (_boostDirection != 0)
                _hookDeadline = _hookLatchedTick + (ulong)Math.Ceiling(Vector2.Distance(player.Center, _hookTarget) / Math.Max(1, player.maxRunSpeed));
            _jumpHeld = false;
            reason = "grapple latched";
            LogGrapple("latched");
        }
        if (hookFinished) FinishAutoHook();
        if (hookJump && pursuing && _boostDirection == horizontal && TrackedHook(player) is Projectile attached)
        {
            if (KeepPulling(player, attached, horizontal, lead, out bool incoming))
            {
                hookJump = false;
                reason = incoming ? "grapple brace" : "grapple accelerating";
            }
            else if (player.velocity.X * horizontal > player.maxRunSpeed)
                _coastUntil = Main.GameUpdateCount + (ulong)Math.Ceiling(HookRange(player) / Math.Abs(player.velocity.X));
        }
        if (player.grapCount > 0 && !_autoHookActive)
        {
            if (!recoverAttachment || intent.Direction == DodgeDirection.Stay)
                return new ActionResult(intent, DodgeIntent.Idle, "manual grapple");
            player.controlHook = false;
            player.releaseJump = player.controlJump = true;
            return new ActionResult(intent, DodgeIntent.Idle, "jump off existing grapple");
        }

        if ((wantHook || chain) && !_autoHookActive && !hookFinished && !grappleEnded && player.grapCount == 0 &&
            Main.GameUpdateCount >= _hookCooldownUntil && _hookSequence != snapshot.Sequence)
        {
            bool boost = pursuing && (horizontalHook || chain) && !verticalHook;
            Vector2 hook;
            if (snapshot.HasHook && (boost
                ? TryBoostPoint(player, horizontal, lead, solid, out hook)
                : TrySelectedHookPoint(player, plannedHook, horizontalHook ? horizontal : 0,
                    verticalHook ? vertical : 0, horizontalHook && !verticalHook, out hook))
                && CanCommitGrapple(player, hook))
            {
                _boostDirection = boost ? horizontal : 0;
                _coastUntil = 0;
                _hookSequence = snapshot.Sequence;
                _autoHookActive = true;
                _hookIssuedTick = Main.GameUpdateCount;
                _hookLatchedTick = 0;
                _hookTarget = hook;
                Main.mouseX = (int)(hook.X - Main.screenPosition.X);
                Main.mouseY = (int)(hook.Y - Main.screenPosition.Y);
                player.releaseHook = true;
                player.controlHook = true;
                reason = "grapple";
                LogGrapple("issued");
            }
            else player.controlHook = false;
        }
        else if (_autoHookActive && player.grapCount == 0)
        {
            reason = "grapple in flight";
            player.controlHook = false;
        }
        else player.controlHook = false;
        if (hookJump)
        {
            player.controlHook = false;
            player.releaseJump = true;
            reason = "grapple jump cancel";
            LogGrapple("jump_cancel");
        }
        if (wantHook && !_autoHookActive && !hookFinished &&
            (horizontalSize == Magnitude.Medium || verticalSize >= Magnitude.Medium))
        {
            if (horizontalHook) horizontalSize = Magnitude.Small;
            if (verticalHook)
            {
                if (NeedsRiseHook(player)) vertical = 0;
                verticalSize = vertical == 0 ? Magnitude.None : Magnitude.Small;
                upMount = false;
            }
            reason = _hookSequence == snapshot.Sequence ? "grapple completed" :
                Main.GameUpdateCount < _hookCooldownUntil ? "grapple cooling down" :
                "grapple target lost";
        }

        bool canJump = !_autoHookActive || player.grapCount == 0;
        player.controlLeft = horizontal < 0;
        player.controlRight = horizontal > 0;
        if (BrakeAtArenaEdge(player))
        {
            horizontal = player.controlLeft ? -1 : 1;
            horizontalSize = Magnitude.Small;
            reason = "braking at arena boundary";
        }
        if (ShouldBrakeRise(player, player.position, player.velocity.Y, glide) && !wantHook)
        {
            upMount = false;
            vertical = 1;
            verticalSize = Magnitude.Small;
            reason = "braking ascent at arena boundary";
        }
        player.controlUp = player.grapCount == 0 && (vertical < 0 || vertical == 0 && glide && CanGlide(player));
        player.controlDown = player.grapCount == 0 && vertical > 0;
        if (player.controlDown && AgentTools.Control.HasSpatial(ControlBehavior.Dodge)
            && !(downMount ? CanMountDive(player) : ApplyArenaDrop(player, horizontal, snapshot.Sequence)))
        {
            if (_autoMountForDown) DismountAuto(player);
            player.controlDown = false;
            vertical = 0;
            verticalSize = Magnitude.None;
            downMount = false;
            reason = "arena descent needs an in-bounds landing";
        }
        bool useExtraJump = canJump && vertical < 0 &&
            (honey ? player.AnyExtraJumpUsable() : snapshot.CanDoubleJump) && _jumpSequence != snapshot.Sequence;
        player.controlJump = hookJump || ApplyJump(player, canJump && vertical < 0,
            useExtraJump, snapshot.Sequence);
        if (upMount && !_autoMountActive && _upMountSequence != snapshot.Sequence &&
            player.velocity.Y <= -MountEntrySpeed && !_autoHookActive && player.grapCount == 0)
        {
            if (MountAuto(player, mountType, false))
            {
                _upMountSequence = snapshot.Sequence;
                reason = "vertical mount jump";
            }
            else
            {
                verticalSize = Magnitude.Small;
                reason = "vertical mount unavailable";
            }
        }
        else if (upMount && !_autoMountActive && !_autoHookActive)
        {
            verticalSize = Magnitude.Small;
            if (reason.Length == 0)
                reason = _upMountSequence == snapshot.Sequence ? "vertical mount completed" :
                    "vertical mount waiting for upward speed";
        }
        if (downMount && !_autoMountActive && !_autoHookActive && player.grapCount == 0)
        {
            if (MountAuto(player, mountType, true)) reason = "vertical mount descent";
            else
            {
                verticalSize = Magnitude.Small;
                reason = "vertical mount unavailable";
            }
        }
        if (_autoMountActive && !_autoMountForDown && player.velocity.Y < -0.1f)
            _mountRiseSeen = true;
        var applied = new DodgeIntent(Compose(horizontal, vertical), horizontalSize, verticalSize, false);
        return new ActionResult(intent, applied, reason);
    }

    bool ApplyArenaDrop(Player player, int horizontal, ulong sequence)
    {
        if (_arenaDropSequence != sequence)
        {
            _arenaDropSequence = sequence;
            _arenaDropY = player.position.Y;
            _arenaDropReleased = !ArenaDropHasLanding(player, horizontal, GameSensor.HoneyBelow(player));
        }
        _arenaDropReleased |= ArenaDropCleared(_arenaDropY, player.position.Y);
        return !_arenaDropReleased || CanDive(player, player.position, player.velocity);
    }

    internal static float AirGravity(float y)
    {
        float scale = Main.maxTilesX / 4200f;
        float altitude = (y / 16f - (60f + 10f * scale * scale)) / (float)Main.worldSurface;
        return Player.defaultGravity * (Main.remixWorld ? Math.Clamp(altitude, .1f, 1f) : Math.Clamp(altitude * 6, .25f, 1f));
    }

    internal static bool SlimeBounce(Player player, Vector2 position, int height, int elapsed)
    {
        if (player.wetSlime > 0) return false;
        var feet = new Rectangle((int)position.X - 12, (int)position.Y + height - 7, player.width + 24, 14);
        foreach (var npc in Main.ActiveNPCs)
        {
            if (npc.friendly || npc.dontTakeDamage || npc.immune[player.whoAmI] > elapsed) continue;
            var at = npc.position + npc.velocity * elapsed;
            if (!feet.Intersects(new Rectangle((int)at.X, (int)at.Y, npc.width, npc.height))) continue;
            if (npc.noTileCollide || Collision.CanHit(position, player.width, height, at, npc.width, npc.height))
                return true;
        }
        return false;
    }

    internal static bool CanMountDive(Player player)
    {
        int type = EquippedVerticalMount(player);
        if (type == MountID.None || player.gravDir != 1 || player.wet || player.grapCount > 0
            || player.velocity.Y <= 0 || (player.mount.Active ? player.mount.Type != type : !player.mount.CanMount(type, player))) return false;
        int boost = player.mount.Active ? 0 : Mount.GetHeightBoost(type);
        Vector2 position = player.position - new Vector2(0, boost);
        int height = player.height + boost;
        float dy = 2 * (player.velocity.Y + AirGravity(position.Y));
        if (SlimeBounce(player, position, height, 0))
            dy = 2 * (-10f + AirGravity(position.Y));
        Vector2 step = new(player.velocity.X, dy + Math.Sign(dy));
        var policy = AgentTools.Control;
        if (!policy.BoundsAllowed(ControlBehavior.Dodge, (position.X + step.X) / 16, (position.Y + step.Y) / 16,
            player.width / 16f, height / 16f, returningFrom: (position.X / 16, position.Y / 16))) return false;
        bool up = Collision.up, down = Collision.down;
        try
        {
            return Collision.TileCollision(position, step, player.width, height).Y == step.Y;
        }
        finally { Collision.up = up; Collision.down = down; }
    }

    internal static bool CanGlide(Player player) => player.slowFall && player.gravDir == 1 && !player.wet &&
        !player.mount.Active && player.grapCount == 0 && player.velocity.Y != 0;

    internal static bool CanDive(Player player, Vector2 position, Vector2 velocity)
    {
        if (!player.slowFall || player.gravDir != 1 || player.wet || player.mount.Active || player.grapCount > 0
            || velocity.Y == 0) return false;
        if (velocity.Y < 0) return true;
        bool up = Collision.up, down = Collision.down;
        try
        {
            var step = new Vector2(velocity.X, velocity.Y + 1f);
            return Collision.TileCollision(position, step, player.width, player.height).Y >= step.Y;
        }
        finally { Collision.up = up; Collision.down = down; }
    }

    internal static bool ShouldBrakeRise(Player player, Vector2 position, float vy, bool glide = false)
    {
        if (vy >= 0 || !player.slowFall || !AgentTools.Control.HasSpatial(ControlBehavior.Dodge)
            || !CanDive(player, position, new Vector2(0, vy))) return false;
        if (!AgentTools.Control.BoundsAllowed(ControlBehavior.Dodge, position.X / 16f, position.Y / 16f,
            player.width / 16f, player.height / 16f)) return false;
        float rise = vy * vy / (2 * AirGravity(position.Y) / (glide ? 10f : 3f)) - vy;
        return !AgentTools.Control.BoundsAllowed(ControlBehavior.Dodge, position.X / 16f, (position.Y - rise) / 16f,
            player.width / 16f, player.height / 16f);
    }

    internal static bool ArenaDropCleared(float startY, float currentY) => currentY >= startY + 1f;

    static bool ArenaDropHasLanding(Player player, int horizontal, float? honeyBelow)
    {
        if (player.gravDir != 1 || player.mount.Active || player.grapCount > 0 || player.velocity.Y != 0) return false;
        var policy = AgentTools.Control;
        var start = player.position;
        var position = start + new Vector2(player.velocity.X + horizontal * player.runAcceleration, 0);
        bool up = Collision.up, down = Collision.down;
        try
        {
            float Catch(Vector2 at, float dy, bool drop = false) =>
                Collision.TileCollision(at, new Vector2(0, dy), player.width, player.height, drop, drop).Y;
            bool Inside(Vector2 at) => policy.BoundsAllowed(ControlBehavior.Dodge,
                at.X / 16, at.Y / 16, player.width / 16f, player.height / 16f);
            if (!Inside(position) || Catch(position, 1) >= 1 || Catch(position, 1, drop: true) < 1) return false;
            position.Y += 1;
            while (Inside(position) && position.Y + player.height < Main.maxTilesY * 16f)
            {
                float distance = Catch(position, 8);
                position.Y += distance;
                if (honeyBelow.HasValue && position.Y - start.Y >= honeyBelow.Value) return false;
                if (distance < 8) return Inside(position);
            }
            return false;
        }
        finally { Collision.up = up; Collision.down = down; }
    }

    internal static Vector2 ArenaOffset(Player player, Vector2 position)
    {
        var policy = AgentTools.Control;
        if (!policy.HasSpatial(ControlBehavior.Dodge)) return Vector2.Zero;
        var target = position;
        foreach (var (x, y, width, height) in policy.Confinements(ControlBehavior.Dodge))
        {
            target.X = MathHelper.Clamp(target.X, x * 16f, (x + width) * 16f - player.width);
            target.Y = MathHelper.Clamp(target.Y, y * 16f, (y + height) * 16f - player.height);
        }
        return target - position;
    }

    static bool WithinAgentRegion(Player player, int horizontal, int vertical, Vector2? hook, Magnitude verticalSize)
    {
        var policy = AgentTools.Control;
        if (!policy.HasSpatial(ControlBehavior.Dodge) || horizontal == 0 && vertical == 0) return true;
        int brake = ArenaBrakeDirection(player);
        if (brake != 0 && horizontal != brake && hook == null) return false;
        float speed = Math.Max(Math.Abs(player.velocity.X), Math.Max(player.maxRunSpeed, player.accRunSpeed));
        float horizontalReach = Math.Max(16, Math.Max(speed * 12, speed * speed / (2 * Math.Max(.01f, player.runSlowdown)) + 16));
        float jump = Math.Max(Player.jumpSpeed + player.jumpSpeedBoost, Math.Max(0, -player.velocity.Y));
        float verticalReach = vertical < 0 ? jump * Player.jumpHeight + jump * jump / (2 * Math.Max(.01f, player.gravity)) + 16
            : Math.Max(16, Math.Abs(player.velocity.Y) * 12 + 16);
        if (vertical < 0 && verticalSize == Magnitude.Small && hook == null && !player.mount.Active
            && !player.wet && player.gravDir == 1 && player.gravity > 0 && player.wingTime <= 0 && !player.AnyExtraJumpUsable())
        {
            int hold = player.velocity.Y == 0 ? Player.jumpHeight : Math.Max(0, player.jump);
            float rise = hold > 0 ? Math.Max(0, jump - player.gravity) : Math.Max(0, -player.velocity.Y);
            verticalReach = hold * rise + rise * rise / (2 * player.gravity);
        }
        var origin = (player.position.X / 16, player.position.Y / 16);
        bool Allowed(float x, float y) => policy.BoundsAllowed(ControlBehavior.Dodge, x / 16, y / 16, player.width / 16f, player.height / 16f,
            returningFrom: origin);
        if (hook is Vector2 target) return Allowed(target.X - player.width / 2f, target.Y - player.height / 2f);
        if (!Allowed(player.position.X, player.position.Y))
        {
            var back = ArenaOffset(player, player.position);
            if (back != Vector2.Zero &&
                Allowed(player.position.X + (back.X == 0 ? horizontal * horizontalReach : back.X),
                    player.position.Y + (back.Y == 0 ? vertical * verticalReach : back.Y))) return true;
        }
        return Allowed(player.position.X + horizontal * horizontalReach, player.position.Y + vertical * verticalReach);
    }

    static int ArenaBrakeDirection(Player player)
    {
        var policy = AgentTools.Control;
        float speed = player.velocity.X;
        if (speed == 0 || !policy.HasSpatial(ControlBehavior.Dodge) || !policy.BoundsAllowed(ControlBehavior.Dodge,
            player.position.X / 16f, player.position.Y / 16f, player.width / 16f, player.height / 16f)) return 0;
        float travel = speed + speed * Math.Abs(speed) / (2 * Math.Max(.01f, player.runSlowdown));
        if (policy.BoundsAllowed(ControlBehavior.Dodge, (player.position.X + travel) / 16f,
            player.position.Y / 16f, player.width / 16f, player.height / 16f)) return 0;
        return speed > 0 ? -1 : 1;
    }

    internal static bool BrakeAtArenaEdge(Player player)
    {
        if (ShouldBrakeRise(player, player.position, player.velocity.Y))
        {
            player.controlUp = player.controlJump = false;
            player.controlDown = true;
        }
        int direction = ArenaBrakeDirection(player);
        if (direction == 0) return false;
        player.controlLeft = direction < 0;
        player.controlRight = direction > 0;
        return true;
    }

    private static (int Horizontal, int Vertical) Components(DodgeDirection direction) => direction switch
    {
        DodgeDirection.Up => (0, -1),
        DodgeDirection.UpRight => (1, -1),
        DodgeDirection.Right => (1, 0),
        DodgeDirection.DownRight => (1, 1),
        DodgeDirection.Down => (0, 1),
        DodgeDirection.DownLeft => (-1, 1),
        DodgeDirection.Left => (-1, 0),
        DodgeDirection.UpLeft => (-1, -1),
        _ => (0, 0)
    };

    private static DodgeDirection Compose(int horizontal, int vertical) => (horizontal, vertical) switch
    {
        (0, -1) => DodgeDirection.Up,
        (1, -1) => DodgeDirection.UpRight,
        (1, 0) => DodgeDirection.Right,
        (1, 1) => DodgeDirection.DownRight,
        (0, 1) => DodgeDirection.Down,
        (-1, 1) => DodgeDirection.DownLeft,
        (-1, 0) => DodgeDirection.Left,
        (-1, -1) => DodgeDirection.UpLeft,
        _ => DodgeDirection.Stay
    };

    public void Release(Player player)
    {
        _coastUntil = 0;
        _boostDirection = 0;
        _jumpHeld = false;
        _jumpTicks = 0;
        DismountAuto(player);
        if (!_autoHookActive) return;
        LogGrapple("controller_released");
        FinishAutoHook();
    }

    private bool KeepPulling(Player player, Projectile hook, int direction, float lead, out bool incoming)
    {
        incoming = false;
        bool hit = player.statLife < _pullHp;
        _pullHp = player.statLife;
        Vector2 remaining = hook.Center - player.Center;
        float forward = direction * player.velocity.X;
        float room = Math.Min(remaining.X * direction, lead);
        if (room <= player.width + 2 * Math.Max(0, forward) || Main.GameUpdateCount >= _hookDeadline) return false;
        if (forward <= 0) return hit || Main.GameUpdateCount - _hookLatchedTick <= 1;
        int horizon = (int)((room - player.width) / forward) - 1;
        foreach (var shot in Main.ActiveProjectiles)
        {
            if (shot.damage <= 0 || shot.owner == player.whoAmI ||
                !(shot.hostile || shot.friendly && shot.owner >= 0 && shot.owner < Main.maxPlayers
                    && Main.player[shot.owner].hostile && (player.team == 0 || Main.player[shot.owner].team != player.team))) continue;
            int contact = DecisionFacts.FramesUntilContact(shot.Center - player.Center,
                ProjectileMotion.Velocity(shot) - player.velocity, (shot.Size + player.Size) * .5f, horizon);
            if (contact < 0) continue;
            incoming = true;
            return true;
        }
        // Successful horizontal releases in the player trace left a median seven ticks of travel.
        return forward >= player.maxRunSpeed && room > 7 * forward;
    }

    private static readonly float[] ChaseSlopes = { 0, -.05f, .05f, -.1f, .1f, -.2f, .2f, -.35f, .35f, -.5f, .5f };

    private static bool TryBoostPoint(Player player, int direction, float lead, BoundaryDistances solid, out Vector2 target)
    {
        target = default;
        var item = player.QuickGrapple_GetItemToUse();
        if (item == null || item.shootSpeed <= 0) return false;
        float range = HookRange(player);
        float speed = Math.Max(0, player.velocity.X * direction);
        float best = 0;
        foreach (float slope in ChaseSlopes)
        {
            Vector2 step = Vector2.Normalize(new Vector2(direction, slope)) * item.shootSpeed;
            for (int frame = 1; frame * item.shootSpeed <= range; frame++)
            {
                Vector2 point = player.Center + step * frame;
                if (NavigationGrapple.HookContact(point) is not Point tile) continue;
                Vector2 anchor = new(tile.X * 16 + 8, tile.Y * 16 + 8);
                float fall = Math.Clamp((player.velocity.Y + .5f * player.gravity * frame) * frame, -solid.Up, solid.Down);
                float runway = Math.Min(lead, (anchor.X - player.Center.X) * direction) - speed * frame;
                float score = runway - Math.Abs(anchor.Y - player.Center.Y - fall);
                if (runway > player.width * 2 && score > best && !VanillaContactRegion.Hazard(tile.X, tile.Y)
                    && WithinAgentRegion(player, direction, 0, anchor, Magnitude.None))
                {
                    target = point;
                    best = score;
                }
                break;
            }
        }
        return best > 0;
    }

    private bool CanCommitGrapple(Player player, Vector2 anchor)
    {
        Item item = player.QuickGrapple_GetItemToUse();
        if (item == null || player.gravDir != 1f || item.shootSpeed <= 0f) return false;
        if (FindOwnedHook(player.whoAmI) >= 0) return false;
        Vector2 delta = anchor - player.Center;
        float distance = delta.Length();
        Vector2 direction = delta / distance;
        int x = (int)(anchor.X / 16), y = (int)(anchor.Y / 16);
        for (float step = 4; step < distance; step += 4)
        {
            Vector2 point = player.Center + direction * step;
            int tx = (int)(point.X / 16), ty = (int)(point.Y / 16);
            if (tx == x && ty == y) break;
            if (!WorldGen.InWorld(tx, ty, 2)) return false;
            Tile tile = Main.tile[tx, ty];
            if (tile.HasUnactuatedTile && (Main.tileSolid[tile.TileType] || tile.TileType == TileID.MinecartTrack))
                return false;
        }
        _hookDeadline = Main.GameUpdateCount + (ulong)Math.Clamp(MathF.Ceiling(distance / item.shootSpeed) + 6, 8, 180);
        return true;
    }

    private bool TrackGrapple(Player player)
    {
        if (!_autoHookActive || _hookLatchedTick != 0) return false;
        if (_hookProjectile < 0)
        {
            int slot = FindOwnedHook(player.whoAmI);
            if (slot >= 0)
            {
                _hookProjectile = slot;
                _hookIdentity = Main.projectile[slot].identity;
                LogGrapple("spawned");
            }
        }
        Projectile hook = TrackedHook(player);
        if (hook?.ai[0] == 2f || player.grapCount > 0) return false;
        string failed = hook?.ai[0] == 1f ? "retracting"
            : hook == null && _hookProjectile >= 0 ? "disappeared"
            : hook == null && Main.GameUpdateCount - _hookIssuedTick >= 3 ? "spawn_rejected"
            : Main.GameUpdateCount >= _hookDeadline ? "timed_out" : null;
        if (failed == null) return false;
        LogGrapple(failed);
        FinishAutoHook();
        return true;
    }

    private static int FindOwnedHook(int owner)
    {
        for (int i = 0; i < Main.projectile.Length; i++)
            if (IsOwnedHook(Main.projectile[i], owner)) return i;
        return -1;
    }

    private static bool IsOwnedHook(Projectile hook, int owner) =>
        hook.active && hook.owner == owner && Main.projHook[hook.type];

    private Projectile TrackedHook(Player player)
    {
        if (_hookProjectile < 0) return null;
        Projectile hook = Main.projectile[_hookProjectile];
        return IsOwnedHook(hook, player.whoAmI) && hook.identity == _hookIdentity ? hook : null;
    }

    private void LogGrapple(string state) => global::TerraBlind.DiagLog.Write(
        $"[combat-grapple] attempt={_hookIssuedTick} state={state} anchor={_hookTarget} projectile={_hookProjectile}:{_hookIdentity}");

    private void FinishAutoHook()
    {
        _autoHookActive = false;
        _hookLatchedTick = 0;
        _hookProjectile = -1;
        _hookIdentity = 0;
        _hookCooldownUntil = Main.GameUpdateCount + 2;
    }

    private bool MountAuto(Player player, int mountType, bool down)
    {
        if (player.mount.Active || !player.mount.CanMount(mountType, player)) return false;
        float entrySpeed = player.velocity.Y;
        player.mount.SetMount(mountType, player);
        if (!player.mount.Active || player.mount.Type != mountType) return false;
        _autoMountActive = true;
        _autoMountType = mountType;
        _autoMountForDown = down;
        _mountRiseSeen = false;
        _mountRelease = null;
        _mountStartTick = Main.GameUpdateCount;
        global::TerraBlind.DiagLog.Write(
            $"vertical mount: type={mountType}; tick={Main.GameUpdateCount}; direction={(down ? "down" : "up")}; " +
            $"velocity_before={entrySpeed:0.00}; velocity_after={player.velocity.Y:0.00}");
        return true;
    }

    private void DismountAuto(Player player)
    {
        if (!_autoMountActive) return;
        if (player.mount.Active && player.mount.Type == _autoMountType)
            player.mount.Dismount(player);
        _autoMountActive = false;
        _autoMountType = MountID.None;
        _autoMountForDown = false;
        _mountRiseSeen = false;
    }

    private bool ApplyJump(Player player, bool rise, bool hop, ulong sequence)
    {
        if (_jumpHeld)
        {
            if (hop)
            {
                _jumpHeld = false;
                return false;
            }
            _jumpTicks++;
            bool landed = player.velocity.Y == 0f && _jumpTicks > 2;
            if (rise && !landed) return true;
            if (player.velocity.Y < 0f && _jumpTicks < 30 && !landed && !player.slowFall) return true;
            _jumpHeld = false;
            return false;
        }

        if (!rise && !hop) return false;
        if (hop) _jumpSequence = sequence;
        _jumpHeld = true;
        _jumpTicks = 0;
        return true;
    }

    private static bool TryHookPoint(Player player, int horizontal,
        int vertical, bool nearHorizontal, out Vector2 target)
    {
        target = default;
        float range = HookRange(player);
        if (range <= 0f) return false;
        float groundTilt = player.height * .5f / Math.Max(96f, range * .5f);
        foreach (float tilt in nearHorizontal ? new[] { 0f, -0.35f, 0.35f, groundTilt } : new[] { 0f })
        {
            Vector2 step = Vector2.Normalize(new Vector2(horizontal, nearHorizontal ? tilt : vertical)) * 4f;
            Vector2 point = player.Center;
            for (float distance = 0f; distance <= range; distance += 4f, point += step)
            {
                int x = (int)(point.X / 16f);
                int y = (int)(point.Y / 16f);
                if (!WorldGen.InWorld(x, y, 2)) break;
                Tile tile = Main.tile[x, y];
                if (!tile.HasTile || tile.IsActuated ||
                    !Main.tileSolid[tile.TileType] && tile.TileType != TileID.MinecartTrack) continue;
                Vector2 found = new(x * 16f + 8f, y * 16f + 8f);
                if (Vector2.DistanceSquared(player.Center, found) <= 6f * 16f * 6f * 16f) break;
                target = found;
                return true;
            }
        }
        return false;
    }

    private static bool TrySelectedHookPoint(Player player, Vector2? planned,
        int horizontal, int vertical, bool nearHorizontal, out Vector2 target)
    {
        if (planned is Vector2 saved && ValidHookPoint(player, saved, horizontal, vertical))
        {
            target = saved;
            return true;
        }
        return TryHookPoint(player, horizontal, vertical, nearHorizontal, out target);
    }

    private static bool ValidHookPoint(Player player, Vector2 target, int horizontal, int vertical)
    {
        Vector2 offset = target - player.Center;
        float distance = offset.Length();
        if (distance <= 6f * 16f || distance > HookRange(player) ||
            horizontal != 0 && offset.X * horizontal <= 0f ||
            vertical != 0 && offset.Y * vertical <= 0f) return false;
        int x = (int)(target.X / 16f);
        int y = (int)(target.Y / 16f);
        if (!WorldGen.InWorld(x, y, 2)) return false;
        Tile tile = Main.tile[x, y];
        return tile.HasTile && !tile.IsActuated &&
            (Main.tileSolid[tile.TileType] || tile.TileType == TileID.MinecartTrack);
    }

    private static float HookRange(Player player)
    {
        int type = player.miscEquips[4].shoot;
        if (type <= 0 || !Main.projHook[type])
        {
            type = 0;
            for (int slot = 0; slot < 58 && type == 0; slot++)
            {
                int candidate = player.inventory[slot].shoot;
                if (candidate > 0 && Main.projHook[candidate]) type = candidate;
            }
            if (type == 0) return 0f;
        }
        if (type >= ProjectileID.Count)
            return Terraria.ModLoader.ProjectileLoader.GetProjectile(type)?.GrappleRange() ?? 0f;
        return type switch
        {
            13 or 396 or 865 => 300f,
            32 or 331 or 372 => 400f,
            73 or 74 => 440f,
            165 => 375f,
            256 => 350f,
            315 or 446 or 935 => 500f,
            322 or 332 => 550f,
            >= 646 and <= 649 => 550f,
            652 => 600f,
            >= 486 and <= 489 => 480f,
            >= 230 and <= 235 => 300f + (type - 230) * 30f,
            753 => 420f,
            _ => 2500f
        };
    }
}

