using System;
using System.Collections.Generic;
using System.Linq;
using System.Diagnostics;
using System.Net.Http;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.Localization;
using Port = TerraBlind.JevariaCombat;
using V = System.Numerics.Vector2;

namespace TerraBlind;

public static partial class PvpDuel
{
    static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(3) };
    sealed class ActorState
    {
        public readonly Port.GameSensor Sensor = new();
        public readonly BossSkills Skills = new();
        public readonly Dictionary<string, BossSkills.Choice> Techniques = new();
        public string LastInput;
        public string LastProjectile;
        public Port.GameMovement Movement = NewMovement();
        public CancellationTokenSource lifetime;
        public Task<PvpTactics.Decision> pending;
        public Func<JsonObject, CancellationToken, Task<PvpTactics.Decision>> choose;
        public readonly Stopwatch requestClock = new();
        public Dictionary<string, Port.DodgeOption> options;
        public Dictionary<string, (int Slot, int Type, int Prefix)> requestItems;
        public Port.CombatSnapshot requestSnapshot;
        public Port.CombatSnapshot appliedSnapshot;
        public Port.DodgeIntent intent = Port.DodgeIntent.Idle;
        public Vector2 requestSelf;
        public Vector2 requestTarget;
        public Vector2 lastPosition;
        public int? frames;
        public int preferredSlot;
        public int choiceAge;
        public int lastHp;
        public int lastTargetHp;
        public bool lastAimClear;
        public bool fireIntent = true;
        public string aimKind = "velocity";
        public int plannedType;
        public int plannedPrefix;
        public int observedHp;
        public string strategy;
        public string mode;
        public string movementReason;
        public string attackReason;
        public ulong sequence;
        public float range;
        public bool waitingForRespawn;
        public CoverCell? offeredCover;
        public CoverCell? offeredBreach;
        public readonly Dictionary<string, CoverCell> placements = new();
        public CoverCell? queuedCover;
        public CoverCell? activeCover;
        public long coverLease;
        public long coverRevision;
        public ulong coverDeadline;
        public ulong coverRetryTick;
        public ulong breachRetryTick;
        public ulong coverQueueDeadline;
        public ulong moveSequence;
        public Vector2 moveFrom;
        public bool UntilStopped;
        public int Target = -1;
        public string Outcome = "idle";
        public int Decisions;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static Port.GameSensor Sensor => BotState.Sensor;
    static ref Port.GameMovement Movement => ref BotState.Movement;
    static Port.GameMovement NewMovement() => new();
    static ref CancellationTokenSource lifetime => ref BotState.lifetime;
    static ref Task<PvpTactics.Decision> pending => ref BotState.pending;
    static ref Func<JsonObject, CancellationToken, Task<PvpTactics.Decision>> choose => ref BotState.choose;
    static Stopwatch requestClock => BotState.requestClock;
    static ref Dictionary<string, Port.DodgeOption> options => ref BotState.options;
    static ref Dictionary<string, (int Slot, int Type, int Prefix)> requestItems => ref BotState.requestItems;
    static ref Port.CombatSnapshot requestSnapshot => ref BotState.requestSnapshot;
    static ref Port.CombatSnapshot appliedSnapshot => ref BotState.appliedSnapshot;
    static ref Port.DodgeIntent intent => ref BotState.intent;
    static ref Vector2 requestSelf => ref BotState.requestSelf;
    static ref Vector2 requestTarget => ref BotState.requestTarget;
    static ref Vector2 lastPosition => ref BotState.lastPosition;
    static ref int? frames => ref BotState.frames;
    static ref int preferredSlot => ref BotState.preferredSlot;
    static ref int choiceAge => ref BotState.choiceAge;
    static ref int lastHp => ref BotState.lastHp;
    static ref int lastTargetHp => ref BotState.lastTargetHp;
    static ref bool lastAimClear => ref BotState.lastAimClear;
    static ref bool fireIntent => ref BotState.fireIntent;
    static ref string aimKind => ref BotState.aimKind;
    static ref int plannedType => ref BotState.plannedType;
    static ref int plannedPrefix => ref BotState.plannedPrefix;
    static ref int observedHp => ref BotState.observedHp;
    static ref string strategy => ref BotState.strategy;
    static ref string mode => ref BotState.mode;
    static ref string movementReason => ref BotState.movementReason;
    static ref string attackReason => ref BotState.attackReason;
    static ref ulong sequence => ref BotState.sequence;
    static ref float range => ref BotState.range;
    static ref bool waitingForRespawn => ref BotState.waitingForRespawn;
    readonly record struct CoverCell(int X, int Y, int Slot, int Item, int Tile, bool Foundation = false, bool Mining = false, bool Finish = false, string Move = null, int Top = 0);
    static ref CoverCell? offeredCover => ref BotState.offeredCover;
    static ref CoverCell? queuedCover => ref BotState.queuedCover;
    static ref CoverCell? activeCover => ref BotState.activeCover;
    static ref long coverLease => ref BotState.coverLease;
    static ref long coverRevision => ref BotState.coverRevision;
    static ref ulong coverDeadline => ref BotState.coverDeadline;
    static ref ulong coverRetryTick => ref BotState.coverRetryTick;
    static ref ulong coverQueueDeadline => ref BotState.coverQueueDeadline;
    static ref ulong moveSequence => ref BotState.moveSequence;
    static ref Vector2 moveFrom => ref BotState.moveFrom;
    public static bool UntilStopped { get => BotState.UntilStopped; private set => BotState.UntilStopped = value; }
    public static int Target { get => BotState.Target; private set => BotState.Target = value; }
    public static bool Active => Target >= 0;
    public static string Outcome { get => BotState.Outcome; private set => BotState.Outcome = value; }
    public static int Decisions { get => BotState.Decisions; private set => BotState.Decisions = value; }
    static V N(Vector2 value) => new(value.X, value.Y);
    static bool IsCombatWeapon(Item item) => !item.IsAir && item.damage > 0 && item.useStyle > 0
        && item.ammo <= 0 && item.pick <= 0 && item.axe <= 0 && item.hammer <= 0;

    static Dictionary<string, int> Weapons(Player self)
    {
        var result = new Dictionary<string, int>();
        for (int index = 0; index < 10; index++)
        {
            int slot = (preferredSlot + index) % 10;
            var item = self.inventory[slot];
            if (Directive != null && !Directive.AllowsWeapon(item.type)) continue;
            if (!IsCombatWeapon(item)
                || item.useAmmo > 0 && !self.HasAmmo(item) || item.mana * self.manaCost > self.statMana) continue;
            void Add(string category)
            {
                if (!result.TryAdd(category, slot)) result[category + "_" + slot + "_" + item.type + "_" + item.prefix] = slot;
            }
            if (!item.noMelee) Add("melee");
            if (item.shoot > 0) Add("ranged");
        }
        return result;
    }

    public static bool Start(int target, int? seconds, int weaponSlot, float maxDistance, string instructions, out string reason,
        Func<JsonObject, CancellationToken, Task<PvpTactics.Decision>> decide = null, bool untilStopped = false)
    {
        Stop();
        Directive = new PvpDirective(instructions);
        var self = Main.LocalPlayer;
        reason = PlayerCombat.TargetReason(self, target);
        if (reason == "" && (!self.active || self.dead)) reason = "self_dead";
        if (reason == "" && (!AgentPermissions.Attack || !AgentPermissions.Dodge)) reason = "combat_permission_denied";
        var backend = DecisionBackend.Select();
        if (reason == "" && !Config.I.AgentDecisionEnabled) reason = "decision_disabled";
        if (reason == "" && string.IsNullOrWhiteSpace(backend.Key)) reason = "missing_jev_key";
        preferredSlot = Math.Clamp(weaponSlot, 0, 9);
        var weapons = Weapons(self);
        if (reason == "" && weapons.Count == 0) reason = "no_usable_weapon_in_hotbar";
        if (reason == "" && Vector2.Distance(self.Center, Main.player[target].Center) > maxDistance * 16) reason = "out_of_range";
        if (reason != "") { Outcome = reason; return false; }
        AgentTools.Stop();
        Movement = NewMovement();
        self.hostile = true;
        if (Main.netMode == NetmodeID.MultiplayerClient)
            NetMessage.SendData(MessageID.TogglePVP, number: self.whoAmI);
        else if (HostedBot.GetPlayer(target) == null)
            HostedBot.ReturnInputToHuman();
        mode = weapons.ContainsKey("ranged") ? "ranged" : "melee";
        self.selectedItem = weapons[mode];
        aimKind = "velocity"; fireIntent = string.IsNullOrWhiteSpace(instructions); plannedType = self.HeldItem.type; plannedPrefix = self.HeldItem.prefix;
        UntilStopped = untilStopped;
        frames = !untilStopped && seconds.HasValue ? Math.Clamp(seconds.Value, 1, 120) * 60 : null;
        range = maxDistance * 16;
        strategy = instructions;
        lastHp = self.statLife; lastTargetHp = Main.player[target].statLife; lastPosition = self.Center;
        observedHp = self.statLife;
        coverRetryTick = 0;
        BotState.breachRetryTick = 0;
        lastAimClear = false;
        moveSequence = 0;
        intent = Port.DodgeIntent.Idle; appliedSnapshot = requestSnapshot = null;
        choiceAge = 999; Decisions = 0; sequence = 0; movementReason = attackReason = "";
        choose = decide ?? ((scene, token) => PvpTactics.Choose(Http, backend, scene, token));
        lifetime = new CancellationTokenSource(); waitingForRespawn = false; Target = target; Outcome = "running";
        BeginSession(target);
        DiagLog.Write($"[pvp] start target={target} preferred_slot={preferredSlot} seconds={frames / 60} until_stopped={UntilStopped} provider={(decide == null ? backend.Provider : "custom")} strategy={strategy}");
        return true;
    }

    static void ClearControls(Player self)
    {
        self.controlLeft = self.controlRight = self.controlUp = self.controlDown = false;
        self.controlJump = self.controlHook = self.controlUseItem = self.controlUseTile = false;
    }

    public static void Stop(string outcome = "stopped")
    {
        BotState.Skills.Reset();
        BotState.Techniques.Clear();
        BotState.LastInput = null;
        BotState.LastProjectile = null;
        if (coverLease != 0) ItemUseCoordinator.Stop();
        coverLease = 0; activeCover = offeredCover = BotState.offeredBreach = queuedCover = null;
        if (Active)
        {
            if (outcome == "duration_complete") history.FinishLife("timeout");
            history.EndRound();
            Movement.Release(Main.LocalPlayer); ClearControls(Main.LocalPlayer);
            Outcome = outcome;
            Event("stopped", outcome);
            DiagLog.Write($"[pvp] stop outcome={outcome} decisions={Decisions}");
        }
        Target = -1; waitingForRespawn = false; actionLease = 0;
        lifetime?.Cancel(); lifetime?.Dispose(); lifetime = null;
        if (pending != null) _ = pending.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
        pending = null; appliedSnapshot = null;
    }

    static bool Clear(Vector2 from, Vector2 to) => Collision.CanHitLine(from, 4, 4, to, 4, 4);

    static float MeleeReach(Player self, Player target, Item item)
        => Math.Max(32, Math.Max(item.width, item.height) * item.scale + self.width / 2f) + target.width / 2f;

    internal static bool InSwing(Player self, Player target, Item item, int lead = 0)
    {
        Vector2 delta = target.Center - self.Center + (target.velocity - self.velocity) * lead;
        if (item.useStyle != 1) return delta.Length() <= MeleeReach(self, target, item);
        var frame = self.GetItemDrawFrame(item.type);
        float scale = self.GetAdjustedItemScale(item);
        float width = frame.Width * scale, height = frame.Height * scale;
        float x = Math.Abs(delta.X) - target.width * .5f;
        float y = delta.Y * self.gravDir;
        // The overhead part of a swing reaches higher but not as far forward as the follow-through.
        return (x <= width * .8f + self.width * .5f && y >= -height * 1.4f - target.height * .5f && y <= target.height * .5f)
            || (x <= width + self.width * .5f && y >= -height * .5f - target.height * .5f && y <= height * .5f + target.height * .5f);
    }

    static bool CanSwing(Player self, Player target, Item item) =>
        (InSwing(self, target, item) || InSwing(self, target, item, 2)) && Clear(self.Center, target.Center);

    static int AttackCommitment(Item item) => Math.Max(1, Math.Max(item.useTime, item.useAnimation) + item.reuseDelay);

    static bool PrepareSwing(Player self, Player target, Item blade, Item ranged)
    {
        if (CanSwing(self, target, blade)) return true;
        if (blade.useStyle != 1) return false;
        int horizon = Math.Min(8, AttackCommitment(ranged) - 1);
        for (int tick = 3; tick <= horizon; tick++)
            if (InSwing(self, target, blade, tick))
                return Clear(self.Center, target.Center) && Clear(self.Center + self.velocity * tick, target.Center + target.velocity * tick);
        return false;
    }

    static bool FreeDuel => string.IsNullOrWhiteSpace(strategy) && !Directive.HasInstructions;

    static void ReactToContact(Player self, Player target, Dictionary<string, int> weapons)
    {
        if (!FreeDuel || !fireIntent || queuedCover != null || BotState.Skills.WeaponPending ||
            self.controlHook || self.itemAnimation > 1 || self.itemTime > 1 ||
            !weapons.TryGetValue(mode, out int slot) || self.inventory[slot].type != plannedType ||
            self.inventory[slot].prefix != plannedPrefix) return;

        string next = mode;
        if (ContactMode(mode))
        {
            if (!weapons.TryGetValue("ranged", out int ranged)
                || PrepareSwing(self, target, self.inventory[slot], self.inventory[ranged])) return;
            next = "ranged";
        }
        else
        {
            var current = self.inventory[slot];
            float best = FirstHitPerCommitment(current);
            foreach (var pair in weapons)
            {
                var blade = self.inventory[pair.Value];
                if (!ContactMode(pair.Key) || blade.useStyle != 1) continue;
                float pressure = FirstHitPerCommitment(blade);
                if (pressure <= best || !PrepareSwing(self, target, blade, current)) continue;
                next = pair.Key;
                best = pressure;
            }
        }
        if (next == mode) return;
        var item = self.inventory[weapons[next]];
        mode = next;
        plannedType = item.type;
        plannedPrefix = item.prefix;
        aimKind = ContactMode(mode) ? "body" : "coverage";
        DiagLog.Write($"[pvp] contact_swap={mode} delta={target.Center - self.Center} item={item.type}");

        float FirstHitPerCommitment(Item weapon) => self.GetWeaponDamage(weapon) / (float)AttackCommitment(weapon);
    }

    readonly record struct ShotWeapon(int Projectile, PvpTactics.ShotFlight Flight, int Width, int Height, bool ThroughTiles, int Ammo);

    static ShotWeapon? ReadShot(Player self, Item item)
    {
        float shotSpeed = item.shootSpeed;
        int shotType = item.shoot;
        int ammo = 0;
        if (item.useAmmo > 0 && !self.PickAmmo(item, out shotType, out shotSpeed, out _, out _, out ammo, true)) return null;
        if (shotType == ProjectileID.WoodenArrowFriendly && item.type == ItemID.MoltenFury)
            shotType = ProjectileID.FireArrow;
        if (shotType == ProjectileID.Bullet && item.type is ItemID.Uzi or ItemID.SniperRifle or ItemID.VenusMagnum)
            shotType = ProjectileID.BulletHighVelocity;
        if (shotType <= 0 || shotSpeed <= 0) return null;
        if (shotType is ProjectileID.DeathSickle or ProjectileID.IceSickle && !ProjectileID.Sets.NoMeleeSpeedVelocityScaling[shotType])
            shotSpeed *= self.GetTotalAttackSpeed(Terraria.ModLoader.DamageClass.Melee);
        ContentSamples.ProjectilesByType.TryGetValue(shotType, out var defaults);
        int updates = 1 + (defaults?.extraUpdates ?? 0);
        int steps = Math.Min(90 * updates, defaults?.timeLeft ?? int.MaxValue);
        var flight = new PvpTactics.ShotFlight(shotSpeed, updates, steps);
        flight = shotType switch
        {
            ProjectileID.WoodenArrowFriendly or ProjectileID.FireArrow or ProjectileID.UnholyArrow or ProjectileID.HellfireArrow
                or ProjectileID.CursedArrow or ProjectileID.IchorArrow or ProjectileID.VenomArrow => flight with { GravityStart = 15, Gravity = .1f },
            ProjectileID.FrostburnArrow => flight with { GravityStart = 17, Gravity = .085f },
            ProjectileID.BoneArrow => flight with { GravityStart = 35, Gravity = .06f },
            ProjectileID.ThrowingKnife or ProjectileID.Shuriken => flight with { GravityStart = 20, Gravity = .4f, DragX = .97f, FallLimit = 16 },
            ProjectileID.DeathSickle => flight with { DragX = .96f, DragY = .96f },
            ProjectileID.IceSickle => flight with { DragX = .95f, DragY = .95f },
            _ => flight
        };
        bool through = !item.channel && defaults is { tileCollide: false, ownerHitCheck: false }
            && (shotType == ProjectileID.DeathSickle || defaults.aiStyle is 0 or 1);
        return new(shotType, flight, defaults?.width ?? 4, defaults?.height ?? 4, through, ammo);
    }

    static PvpTactics.ShotSolution? SolveShot(Player self, Player target, ShotWeapon shot, string kind)
    {
        Vector2 origin = self.RotatedRelativePoint(self.MountedCenter);
        V center = N(target.Center), velocity = N(target.velocity);
        V reach = new((target.width + shot.Width) * .5f, (target.height + shot.Height) * .5f);
        Func<V, V, bool> clear = shot.ThroughTiles ? null
            : (from, to) => PvpTerrain.ProjectileClear(new(from.X, from.Y), new(to.X, to.Y), shot.Width, shot.Height);
        var landing = (kind is "landing" or "coverage") ? PvpTerrain.Landing(target, history.FallingAcceleration()) : null;
        V Future(float frames, string motion) => motion switch
        {
            "body" => center,
            "brake" => center + velocity * Math.Min(frames, 6),
            "landing" when landing.HasValue && frames >= landing.Value.Frames => N(landing.Value.Point),
            "blend" => center + velocity * ((frames + Math.Min(frames, 6)) * .5f),
            _ => center + velocity * frames
        };
        if (kind == "exit")
        {
            var exit = PvpTerrain.PlatformExit(target);
            if (!exit.HasValue || Math.Abs(velocity.X) < .5f) return null;
            float crossing = Math.Abs(exit.Value.X - center.X) / Math.Abs(velocity.X);
            var shotAtExit = PvpTactics.SolveFlight(N(origin), shot.Flight, reach, _ => N(exit.Value), clear, Math.Max(0, crossing - 4));
            return shotAtExit.HasValue && shotAtExit.Value.FlightFrames <= crossing + 4 ? shotAtExit : null;
        }
        if (kind == "landing" && !landing.HasValue) return null;
        PvpTactics.ShotSolution? Solve(string motion) => PvpTactics.SolveFlight(N(origin), shot.Flight, reach,
            frames => Future(frames, motion), clear, motion == "landing" ? landing.Value.Frames : 0);
        if (kind != "coverage") return Solve(kind);
        var motions = landing.HasValue ? new[] { "velocity", "brake", "landing" } : new[] { "velocity", "brake" };
        PvpTactics.ShotSolution? best = null;
        int bestCoverage = 0;
        foreach (string motion in motions.Append("blend"))
        {
            var solution = Solve(motion);
            if (!solution.HasValue) continue;
            int coverage = motions.Count(alternative =>
            {
                V miss = solution.Value.Impact - Future(solution.Value.FlightFrames, alternative);
                return Math.Abs(miss.X) <= reach.X && Math.Abs(miss.Y) <= reach.Y;
            });
            if (coverage <= bestCoverage) continue;
            best = solution;
            bestCoverage = coverage;
            if (coverage == motions.Length) break;
        }
        return best;
    }

    static bool ContactMode(string value) => value.StartsWith("melee", StringComparison.Ordinal);

    static bool CoverUseful(Player self, Player target, Dictionary<string, int> weapons)
    {
        int enemyShot = target.HeldItem.shoot;
        if (enemyShot <= 0 || !ContentSamples.ProjectilesByType.TryGetValue(enemyShot, out var incoming)
            || !incoming.tileCollide || incoming.aiStyle is not (0 or 1)) return false;
        return weapons.Values.Any(slot => ReadShot(self, self.inventory[slot])?.ThroughTiles == true)
            || FreeDuel && Main.GameUpdateCount < history.PressureUntil && self.statLife < target.statLife;
    }

    static bool UnderScreenFire(Player self, Player target) => FreeDuel
        && Main.GameUpdateCount < history.PressureUntil && !lastAimClear
        && PvpTerrain.TargetScreen(self, target).HasValue;

    static CoverCell? FindCover(Player self, Player target, Dictionary<string, int> weapons)
    {
        if (Main.GameUpdateCount < coverRetryTick || self.grapCount > 0 || Movement.GrappleActive
            || Main.mouseItem?.IsAir == false) return null;
        int slot = Array.FindIndex(self.inventory, 0, 10, ShieldMaterial);
        if (slot < 0 || !CoverUseful(self, target, weapons)) return null;
        bool Allowed(int x, int y) => CanPlaceCover(self, x, y);
        bool incoming = UnderScreenFire(self, target);
        var cell = PvpTerrain.FindCoverCell(self, target, Allowed, false, incoming);
        bool foundation = !cell.HasValue && self.inventory[slot].stack >= 2;
        if (foundation) cell = PvpTerrain.FindCoverCell(self, target, Allowed, true, incoming);
        return cell.HasValue ? new CoverCell(cell.Value.X, cell.Value.Y, slot, self.inventory[slot].type,
            self.inventory[slot].createTile, foundation) : null;
    }

    static bool CanPlaceCover(Player self, int x, int y) => Directive.AllowsTerrain(true, x, y)
        && AgentTools.ControlAllows(ControlBehavior.Placement, ControlChannels.ItemUse, delegated: true)
        && !AgentTools.Control.ForbiddenAt(ControlBehavior.Placement, x, y) && Reach.CanPlace(self, x, y);

    static bool ShieldMaterial(Item item)
    {
        int type = item.createTile;
        return !item.IsAir && type >= 0 && type < Main.tileSolid.Length && Main.tileSolid[type]
            && !Main.tileSolidTop[type] && !TileID.Sets.Platforms[type] && !Main.tileFrameImportant[type] && !TileID.Sets.Falling[type];
    }

    static bool CanShield(Player self, Player target, CoverCell cell)
    {
        var item = self.inventory[cell.Slot];
        if (!ShieldMaterial(item) || item.type != cell.Item || item.createTile != cell.Tile
            || item.stack < cell.Y - cell.Top + 1 || !PvpTerrain.CanExtend(self, target, cell.X, cell.Y)
            || ItemUseCoordinator.PlatformPlacementBlocker(item, cell.X, cell.Y) != null) return false;
        for (int y = cell.Y; y >= cell.Top; y--)
            if (!CanPlaceCover(self, cell.X, y) || !PvpTerrain.OpenCell(self, target, cell.X, y)) return false;
        return true;
    }

    static void OfferPlacements(Player self, Player target, JsonObject scene)
    {
        var placements = BotState.placements;
        placements.Clear();
        if (BotState.Skills.WeaponPending || Main.mouseItem?.IsAir == false || ItemUseCoordinator.IsActive
            || Main.GameUpdateCount < coverRetryTick || self.grapCount > 0 || Movement.GrappleActive) return;
        int slot = Array.FindIndex(self.inventory, 0, 10, ShieldMaterial);
        if (slot < 0 || PvpTerrain.IncomingLine(self, target) is not { } line) return;
        var item = self.inventory[slot];
        int foot = (int)((self.Bottom.Y - 1) / 16);
        for (int y = line.Y; y <= Math.Max(foot, line.Y); y++)
        {
            var cell = new CoverCell(line.X, y, slot, item.type, item.createTile, Top: line.Y);
            if (!CanShield(self, target, cell)) continue;
            var choices = new JsonObject();
            foreach (var (move, option) in options)
            {
                if (option.HookTarget != null || option.Intent.Dash
                    || y != line.Y && option.Intent.Direction != Port.DodgeDirection.Stay) continue;
                string id = "place_" + placements.Count;
                placements[id] = cell with { Move = move };
                choices[id] = new JsonObject { ["move"] = move, ["material"] = item.Name,
                    ["x"] = line.X, ["top"] = line.Y, ["blocks"] = y - line.Y + 1, ["incoming_frames"] = line.Frames };
            }
            if (placements.Count > 0) scene["placement_options"] = choices;
            return;
        }
    }

    static bool TryPlaceCover(Player self, Player target, CoverCell cell)
    {
        if (Movement.GrappleActive || self.grapCount > 0
            || self.itemAnimation > 0 || self.itemTime > 0 || ItemUseCoordinator.IsActive
            || Main.mouseItem?.IsAir == false || self.inventory[cell.Slot].IsAir || self.inventory[cell.Slot].type != cell.Item
            || cell.Foundation && (self.inventory[cell.Slot].stack < 2 || !CanPlaceCover(self, cell.X, cell.Y - 1))
            || !CanPlaceCover(self, cell.X, cell.Y)
            || !PvpTerrain.CanCoverCell(self, target, cell.X, cell.Y, cell.Foundation, cell.Finish ? cell.Tile : -1)
            || !cell.Finish && !PvpTerrain.WalkProbe(self, Math.Sign(self.Center.X - target.Center.X)).HasValue
            || !PvpTerrain.DirectShotClear(self.Center, target.Center) && !UnderScreenFire(self, target)
            || !CoverUseful(self, target, Weapons(self))) return false;
        StartTerrainAction(cell, Math.Clamp(self.inventory[cell.Slot].useTime + 12, 20, 60));
        return true;
    }

    static bool CanBreach(Player self, CoverCell cell, bool requireReach = true)
    {
        var item = self.inventory[cell.Slot];
        return !item.IsAir && item.type == cell.Item && item.pick > 0
            && Directive.AllowsTerrain(false, cell.X, cell.Y)
            && AgentTools.ControlAllows(ControlBehavior.Mining, ControlChannels.ItemUse, delegated: true)
            && !AgentTools.Control.ForbiddenAt(ControlBehavior.Mining, cell.X, cell.Y)
            && (!requireReach || Reach.CanMine(self, cell.X, cell.Y, item)) && LavaSafety.CanMine(cell.X, cell.Y);
    }

    static CoverCell? FindBreach(Player self, Player target, bool requireReach = true)
    {
        if (Main.GameUpdateCount < BotState.breachRetryTick || ItemUseCoordinator.IsActive
            || Main.mouseItem?.IsAir == false || requireReach && (self.grapCount > 0 || Movement.GrappleActive)
            || PvpTerrain.BreachFace(self, target) is not { } screen) return null;
        var tile = Main.tile[screen.X, screen.Y];
        if (Main.tileFrameImportant[tile.TileType] || TileID.Sets.Falling[tile.TileType]
            || DigTable.CostFrames(screen.X, screen.Y) > 60) return null;
        for (int slot = 0; slot < 10; slot++)
        {
            var pick = self.inventory[slot];
            if (pick.IsAir || pick.pick <= 0) continue;
            var cell = new CoverCell(screen.X, screen.Y, slot, pick.type, tile.TileType, Mining: true);
            if (CanBreach(self, cell, requireReach)) return cell;
        }
        return null;
    }

    static bool ReadyForTerrain(Player self, CoverCell cell) => self.itemTime == 0
        && (self.itemAnimation == 0 || cell is { Move: not null, Finish: true }
            && self.selectedItem == cell.Slot && self.HeldItem.type == cell.Item);

    static bool TryTerrainAction(Player self, Player target, CoverCell cell)
    {
        if (BotState.Skills.WeaponPending || !ReadyForTerrain(self, cell)) return false;
        if (cell.Move != null)
        {
            if (ItemUseCoordinator.IsActive || Main.mouseItem?.IsAir == false) return false;
            if (!cell.Finish)
            {
                if (PvpTerrain.IncomingLine(self, target) is not { } line || line.Y != cell.Top
                    || Math.Sign(line.X * 16 + 8 - self.Center.X) != Math.Sign(cell.X * 16 + 8 - requestSelf.X)) return false;
                cell = cell with { X = line.X };
            }
            if (!CanShield(self, target, cell)) return false;
            StartTerrainAction(cell, 12);
            return true;
        }
        if (!cell.Mining) return TryPlaceCover(self, target, cell);
        if (FindBreach(self, target) != cell) return false;
        StartTerrainAction(cell, DigTable.CostFrames(cell.X, cell.Y) + 20);
        return true;
    }

    static void StartTerrainAction(CoverCell cell, int duration)
    {
        coverRevision = Directive.Revision;
        coverLease = BeginAction(cell.Mining ? "pvp_breach" : "pvp_cover");
        activeCover = cell;
        coverDeadline = Main.GameUpdateCount + (ulong)duration;
        ItemUseCoordinator.Start(new ItemUseRequest { TargetWx = cell.X, TargetWy = cell.Y, Slot = cell.Slot,
            DurationTicks = duration, Strict = cell.Mining });
        DiagLog.Write($"[pvp-cover] session={Session} action={coverLease} state=started x={cell.X} y={cell.Y} tile={cell.Tile} mining={cell.Mining} move={cell.Move}");
    }

    static void CheckCover(Player self, Player target)
    {
        if (activeCover is not CoverCell cell) return;
        var tile = Main.tile[cell.X, cell.Y];
        bool present = tile.HasUnactuatedTile && tile.TileType == cell.Tile;
        if (ItemUseCoordinator.IsActive && present == cell.Mining && !self.dead && !target.dead
            && Main.GameUpdateCount < coverDeadline && coverRevision == Directive.Revision
            && (cell.Mining ? CanBreach(self, cell) : CanPlaceCover(self, cell.X, cell.Y))) return;
        ItemUseCoordinator.Stop();
        string result = cell.Mining ? tile.HasUnactuatedTile ? "breach_failed" : "block_removed"
            : present ? "cover_present" : "cover_missing";
        if (result is "block_removed" or "cover_present") history.TerrainChanged(cell.Mining);
        DiagLog.Write($"[pvp-cover] session={Session} action={coverLease} state={result} " +
            $"x={cell.X} y={cell.Y} direct_line={PvpTerrain.DirectShotClear(self.Center, target.Center)}");
        activeCover = null;
        if (cell.Mining) BotState.breachRetryTick = Main.GameUpdateCount + (tile.HasUnactuatedTile ? 90u : 8u);
        else coverRetryTick = Main.GameUpdateCount + 90;
        long action = coverLease;
        coverLease = 0;
        var snapshot = appliedSnapshot;
        bool resumeFire = fireIntent;
        EndAction(action);
        if (cell.Mining) return;
        appliedSnapshot = snapshot;
        fireIntent = resumeFire;
        if (present && (cell.Foundation || cell.Move != null && cell.Y > cell.Top) && coverRevision == Directive.Revision)
        {
            queuedCover = cell with { Y = cell.Y - 1, Foundation = false, Finish = true };
            int recovery = cell.Move == null ? 3 : self.inventory[cell.Slot].useAnimation;
            coverQueueDeadline = Main.GameUpdateCount + (ulong)Math.Clamp(Math.Max(self.itemAnimation, self.itemTime) + recovery, 4, 60);
        }
    }

    static bool Attack(Player self, Player target)
    {
        self.controlUseItem = false;
        var item = self.HeldItem;
        Vector2 point = target.Center;
        PvpTactics.ShotSolution? solution = null;
        bool clear;
        if (ContactMode(mode))
        {
            clear = CanSwing(self, target, item);
        }
        else
        {
            if (ReadShot(self, item) is ShotWeapon shot) solution = SolveShot(self, target, shot, aimKind);
            clear = solution.HasValue;
            if (solution.HasValue) point = new(solution.Value.Point.X, solution.Value.Point.Y);
        }
        if (!self.controlHook) Cursor.AimPx(point.X, point.Y);
        self.direction = target.Center.X < self.Center.X ? -1 : 1;
        self.controlUseItem = clear && !self.controlHook && fireIntent && queuedCover == null
            && item.type == plannedType && item.prefix == plannedPrefix;
        if (self.controlUseItem) history.Aim(item, aimKind, point, solution);
        if (self.controlUseItem && self.itemAnimation == 0) self.releaseUseItem = true;
        string reason = self.controlHook ? "grappling" : !fireIntent ? "plan_reposition_without_firing"
            : item.type != plannedType || item.prefix != plannedPrefix ? "weapon_reference_changed"
            : clear ? "attacking" : ContactMode(mode) ? "melee_out_of_reach_or_blocked" : "no_clear_shot";
        if (reason != attackReason)
        {
            attackReason = reason;
            Event("attack_state", reason);
            DiagLog.Write($"[pvp] attack={reason} mode={mode} weapon={item.Name} distance={Vector2.Distance(self.Center, target.Center):0} animation={self.itemAnimation}");
        }
        return clear;
    }

    public static void Tick(Player self)
    {
        Update(self);
        ApplyInputs(self);
    }

    public static void Update(Player self)
    {
        if (!Active) return;
        if (!Config.I.AgentDecisionEnabled) { Stop("decision_disabled"); return; }
        string reason = PlayerCombat.TargetReason(self, Target);
        if (reason == "target_dead") reason = "";
        if (reason == "" && !self.active) reason = "self_inactive";
        if (reason == "" && (!AgentPermissions.Attack || !AgentPermissions.Dodge || !self.hostile)) reason = "combat_permission_denied";
        if (reason != "") { Stop(reason); return; }
        if (coverLease != 0) CheckCover(self, Main.player[Target]);
        if (self.dead || Main.player[Target].dead)
        {
            queuedCover = null;
            if (!waitingForRespawn)
            {
                string result = self.dead && Main.player[Target].dead ? "draw" : self.dead ? "loss" : "win";
                history.FinishLife(result);
                if (!UntilStopped && frames == null) { Event("death", result); Stop(result); return; }
                BotState.Skills.Reset();
                Movement.Release(self); ClearControls(self);
                lifetime.Cancel(); lifetime.Dispose(); lifetime = new CancellationTokenSource();
                if (pending != null) _ = pending.ContinueWith(task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);
                pending = null; appliedSnapshot = null; intent = Port.DodgeIntent.Idle;
                waitingForRespawn = true; Outcome = self.dead ? "waiting_for_respawn" : "waiting_for_target_respawn";
                Event("death", Outcome);
                NativeAgent.Progress(Language.GetTextValue("Mods.TerraBlind.AgentPanel.DuelPaused"),
                    Language.GetTextValue("Mods.TerraBlind.AgentPanel.DuelWaiting"));
                DiagLog.Write($"[pvp] paused target={Target} remaining_frames={frames}");
            }
            return;
        }
        if (waitingForRespawn)
        {
            history.Reset();
            waitingForRespawn = false; Outcome = "running";
            Event("respawn", Outcome);
            Movement = NewMovement(); choiceAge = 999;
            attackReason = "";
            lastHp = self.statLife; lastTargetHp = Main.player[Target].statLife; lastPosition = self.Center;
            NativeAgent.Progress(Language.GetTextValue("Mods.TerraBlind.AgentPanel.DuelResumed"),
                Language.GetTextValue("Mods.TerraBlind.AgentPanel.Dueling"));
            DiagLog.Write($"[pvp] resumed target={Target} remaining_frames={frames}");
        }
        if (ExternalAction) return;
        if (frames.HasValue && frames-- <= 0) { Stop("duration_complete"); return; }
        var target = Main.player[Target];
        if (queuedCover is CoverCell queued)
        {
            if (coverRevision != Directive.Revision || Main.GameUpdateCount >= coverQueueDeadline) queuedCover = null;
            else if (ReadyForTerrain(self, queued)
                && (queued.Move == null || !queued.Finish || Reach.CanPlace(self, queued.X, queued.Y)))
            {
                queuedCover = null;
                if (TryTerrainAction(self, target, queued)) return;
                DiagLog.Write($"[pvp-cover] session={Session} state=expired x={queued.X} y={queued.Y} mining={queued.Mining}");
            }
        }
        if (self.statLife < observedHp) Event("self_damaged", "HP decreased; inspect current threats and recent outcomes.");
        observedHp = self.statLife;
        history.Record(self, target, lastAimClear);
        TrackObstruction(self, target);
        if (history.StationaryFrames >= 60 && intent.Direction != Port.DodgeDirection.Stay)
            Event("movement_stalled", "Movement was requested but position barely changed for 60 sampled frames.");
        if (Vector2.Distance(self.Center, target.Center) > range) { Stop("out_of_range"); return; }
        var weapons = Weapons(self);
        if (weapons.Count == 0)
        {
            Event("no_usable_weapon", "Check restrictions, ammunition and mana.");
        }
        if (pending == null || pending.IsCompleted) RefreshLoadout(self);
        if (pending?.IsCompleted == true)
        {
            try
            {
                var result = pending.GetAwaiter().GetResult();
                if (result == null)
                    DiagLog.Write($"[pvp] decision_refused_skipped ms={requestClock.ElapsedMilliseconds}");
                else
                {
                    bool fresh = requestRevision == Directive.Revision;
                    if (fresh) history.AcceptDecision();
                    if (fresh && (result.Cover || result.Breach || result.Placement != null))
                    {
                        CoverCell cell;
                        if (result.Placement is string id)
                        {
                            if (!BotState.placements.TryGetValue(id, out cell) || cell.Move != result.Move)
                                throw new InvalidOperationException("invalid_placement");
                            intent = options[cell.Move].Intent;
                            appliedSnapshot = requestSnapshot;
                            fireIntent = false;
                            choiceAge = 0;
                        }
                        else cell = (result.Breach ? BotState.offeredBreach : offeredCover)
                            ?? throw new InvalidOperationException("invalid_terrain_choice");
                        Decisions++;
                        if (TryTerrainAction(self, target, cell)) return;
                        if (self.itemAnimation > 0 || self.itemTime > 0)
                        {
                            queuedCover = cell;
                            coverRevision = Directive.Revision;
                            coverQueueDeadline = Main.GameUpdateCount + (ulong)Math.Clamp(Math.Max(self.itemAnimation, self.itemTime) + 3, 4, 60);
                            pending = null;
                            return;
                        }
                        DiagLog.Write($"[pvp-cover] session={Session} state=expired x={cell.X} y={cell.Y} mining={cell.Mining}");
                    }
                    else if (fresh)
                    {
                        if (!options.TryGetValue(result.Move, out var selected))
                            throw new InvalidOperationException("invalid_choice");
                        if (moveSequence != 0)
                            DiagLog.Write($"[pvp-move] session={Session} sequence={moveSequence} state=observed " +
                                $"from={moveFrom} to={self.Center} reason={movementReason} shot_clear={lastAimClear}");
                        intent = selected.Intent; appliedSnapshot = requestSnapshot;
                        moveSequence = requestSnapshot.Sequence;
                        moveFrom = self.Center;
                        DiagLog.Write($"[pvp-move] session={Session} sequence={moveSequence} state=issued " +
                            $"at={moveFrom} move={intent} anchor={selected.HookTarget}");
                        fireIntent = result.Fire && requestItems.TryGetValue(result.WeaponMode, out var itemRef)
                            && weapons.TryGetValue(result.WeaponMode, out int currentSlot) && currentSlot == itemRef.Slot
                            && self.inventory[currentSlot].type == itemRef.Type && self.inventory[currentSlot].prefix == itemRef.Prefix;
                        if (result.Technique == "hold") fireIntent = false;
                        if (result.Technique != null && BotState.Techniques.TryGetValue(result.Technique, out var technique))
                        {
                            BotState.Skills.Select(technique, 60);
                            if (BotState.Skills.WeaponPending) fireIntent = false;
                        }
                        if (fireIntent && !BotState.Skills.WeaponPending)
                        {
                            mode = result.WeaponMode; plannedType = self.inventory[weapons[mode]].type;
                            plannedPrefix = self.inventory[weapons[mode]].prefix;
                        }
                        aimKind = result.Aim;
                        choiceAge = 0; Decisions++;
                    }
                    DiagLog.Write($"[pvp] choice={result.Move} mode={result.WeaponMode} accepted={fresh} ms={requestClock.ElapsedMilliseconds} self_delta={Vector2.Distance(self.Center, requestSelf):0} target_delta={Vector2.Distance(target.Center, requestTarget):0} attack_available={weapons.ContainsKey(result.WeaponMode)}");
                }
            }
            catch (Exception ex)
            {
                DiagLog.Write("[pvp] decision_failed " + ex.GetType().Name);
                Stop("jev_request_failed"); return;
            }
            pending = null;
        }
        choiceAge++;
        if (pending == null && queuedCover == null)
        {
            requestSnapshot = Sensor.CapturePlayer(self, target, ++sequence, intent, choiceAge * 1000 / 60);
            options = new Dictionary<string, Port.DodgeOption>();
            var criteria = new JsonObject();
            var left = PvpTerrain.WalkProbe(self, -1);
            var right = PvpTerrain.WalkProbe(self, 1);
            var trades = history.RangeReport();
            var moves = requestSnapshot.AvailableActions;
            var screen = PvpTerrain.TargetScreen(self, target);
            IReadOnlyList<Port.DodgeOption> spacing = moves;
            if (!screen.HasValue && trades?["trend"]?.ToString() is "close" or "open" && FreeDuel
                && PvpTerrain.DirectShotClear(self.Center, target.Center))
            {
                float goal = trades["best_tiles"].GetValue<float>();
                if (Math.Abs(goal - trades["current_tiles"].GetValue<float>()) > trades["band_tiles"].GetValue<float>())
                    spacing = Port.DecisionFacts.SpacingOptions(requestSnapshot, goal);
                trades["movement_choices"] = moves.Count;
            }
            foreach (var option in moves)
            {
                string id = "m" + options.Count;
                options[id] = option;
                string description = Port.DecisionFacts.Describe(option, requestSnapshot, true);
                if (spacing.Count < moves.Count && spacing.Contains(option))
                    description += " Predicted to move toward the favorable trading distance.";
                Vector2? step = option.Intent is { HorizontalSize: Port.Magnitude.Small, VerticalSize: Port.Magnitude.None }
                    ? option.Intent.Direction == Port.DodgeDirection.Left ? left : right : null;
                if (step.HasValue)
                    description += $" Verified 3-tile ground walk to ({step.Value.X:0},{step.Value.Y:0}); direct line there: " +
                        $"{(PvpTerrain.DirectShotClear(step.Value, target.Center) ? "open" : "blocked")}.";
                criteria[id] = description;
            }
            var modes = new JsonObject();
            requestItems = new();
            foreach (var pair in weapons)
            {
                var item = self.inventory[pair.Value];
                requestItems[pair.Key] = (pair.Value, item.type, item.prefix);
                var aimChoices = new JsonObject();
                bool contact = ContactMode(pair.Key);
                if (contact)
                    aimChoices["body"] = new JsonObject { ["clear"] = CanSwing(self, target, item),
                        ["flight_frames"] = 0, ["assumption"] = "Approximate swing envelope now or within two ticks. Overhead swings reach higher than downward swings." };
                else
                {
                    var aimKinds = new List<string> { "body", "velocity" };
                    if (target.velocity.LengthSquared() > 1f) aimKinds.Add("coverage");
                    if (PvpTerrain.Landing(target, history.FallingAcceleration()).HasValue) aimKinds.Add("landing");
                    if (PvpTerrain.PlatformExit(target).HasValue) aimKinds.Add("exit");
                    var shot = ReadShot(self, item);
                    foreach (string kind in aimKinds)
                    {
                        var solution = shot.HasValue ? SolveShot(self, target, shot.Value, kind) : null;
                        aimChoices[kind] = new JsonObject { ["clear"] = solution.HasValue, ["flight_frames"] = solution?.FlightFrames,
                            ["through_tiles"] = shot?.ThroughTiles ?? false,
                            ["assumption"] = kind switch { "body" => "Target stays at current position.",
                                "coverage" => "Compare continuing, braking and any supported landing. Prefer aim covering multiple possibilities.",
                                "landing" => "Extrapolate measured falling acceleration to sampled support within 30 frames; no future jump/dash/mod physics is known.",
                                "exit" => "Cover a real nearby platform edge in the current travel direction; target may choose not to cross it.",
                                _ => "Target continues current velocity; a dash reversal can defeat this." },
                            ["projectile_type"] = shot?.Projectile };
                    }
                }
                modes[pair.Key] = new JsonObject { ["slot"] = pair.Value, ["name"] = item.Name, ["damage"] = self.GetWeaponDamage(item),
                    ["base_commitment_frames"] = AttackCommitment(item),
                    ["type"] = item.type, ["prefix"] = item.prefix, ["aims"] = aimChoices,
                    ["shoot_speed"] = item.shootSpeed, ["projectile_type"] = item.shoot,
                    ["can_attack_now"] = aimChoices.Any(aim => aim.Value["clear"]?.GetValue<bool>() == true),
                    ["contact_reach_pixels"] = contact ? MeleeReach(self, target, item) : (float?)null,
                    ["description"] = contact ? "接触近战，需要靠近并直接够到目标。" : "发射武器，需射界；追近/后退/跳跃都可以同时射击。" };
            }
            var movementState = JsonNode.Parse(Port.DecisionFacts.State(requestSnapshot, "", AgentTools.Control.Snapshot())).AsObject();
            movementState.Remove("threats");
            movementState.Remove("boss_notes");
            var scene = new JsonObject
            {
                ["strategy"] = strategy, ["movement_options"] = criteria, ["weapon_modes"] = modes, ["current_mode"] = mode,
                ["swap_wait_frames"] = Math.Max(self.itemAnimation, self.itemTime),
                ["range_trades"] = trades,
                ["directive"] = Directive.ToJson(), ["session"] = Session,
                ["candidate_rotation"] = sequence,
                ["perception"] = Perception(self, target, false, requestSnapshot), ["captured_tick"] = Main.GameUpdateCount,
                ["movement_state"] = movementState,
                ["dx"] = target.Center.X - self.Center.X, ["dy"] = target.Center.Y - self.Center.Y,
                ["target_vx"] = target.velocity.X, ["target_vy"] = target.velocity.Y,
                ["target_weapon"] = target.HeldItem.Name, ["target_animation"] = target.itemAnimation,
                ["target_grappled"] = target.grapCount > 0, ["self_grappled"] = self.grapCount > 0,
                ["self_hp"] = self.statLife, ["target_hp"] = target.statLife,
                ["hp_change"] = self.statLife - lastHp, ["target_hp_change"] = target.statLife - lastTargetHp,
                ["previous_move"] = intent.ToString(), ["movement_result"] = movementReason,
                ["moved_pixels"] = Vector2.Distance(self.Center, lastPosition), ["aim_clear"] = lastAimClear,
                ["trajectory_observed"] = history.HasObservedShot
            };
            var state = BotState;
            state.Techniques.Clear();
            bool canHit = modes.Any(m => m.Value["can_attack_now"].GetValue<bool>());
            if (canHit && Clear(self.Center, target.Center))
            {
                var lanes = new JsonObject();
                foreach (var (id, option) in options)
                {
                    var step = Port.DecisionFacts.EstimatedStep(requestSnapshot, option);
                    lanes[id] = Clear(self.Center + step, target.Center);
                }
                if (lanes.Any(pair => !pair.Value.GetValue<bool>()) && lanes.Any(pair => pair.Value.GetValue<bool>()))
                    scene["retains_line"] = lanes;
            }
            var slit = history.IncomingSlit(self, target);
            if (slit.HasValue || screen is { SlopedPlatform: true })
                scene["one_way_wall"] = new JsonObject { ["x"] = slit?.X ?? screen.Value.X, ["y"] = slit?.Y ?? screen.Value.Y,
                    ["evidence"] = slit.HasValue ? "incoming_projectile_crossed_and_hit" : "suspected_sloped_platform",
                    ["incoming_direction"] = (slit?.Direction ?? Math.Sign(self.Center.X - target.Center.X)) > 0 ? "right" : "left",
                    ["can_return_fire_now"] = canHit };
            state.offeredBreach = state.Skills.WeaponPending ? null : FindBreach(self, target);
            if (!canHit && (slit.HasValue || screen.HasValue || obstructedFrames > 0 || state.offeredBreach.HasValue))
            {
                if (PvpTerrain.NearestFiringAngle(self, target) is Vector2 angle)
                {
                    var offset = PvpTerrain.ApproachPoint(self, angle) - self.Center;
                    scene["firing_angle"] = Approach(offset, "Approach to a sampled firing position. Footing and reachability not guaranteed.");
                    DiagLog.Write($"[pvp-angle] tick={Main.GameUpdateCount} one_way={scene["one_way_wall"]?["evidence"]} approach={offset / 16f} angle={angle}");
                }
                else if (!state.Skills.WeaponPending && (state.offeredBreach ?? FindBreach(self, target, requireReach: false)) is CoverCell face)
                {
                    var offset = new Vector2(face.X * 16 + 8, face.Y * 16 + 8) - self.Center;
                    scene["breach_approach"] = Approach(offset, "No sampled firing angle. Offset to the first mineable obstruction. Only breach_option permits mining now.");
                    DiagLog.Write($"[pvp-breach] tick={Main.GameUpdateCount} face={face.X},{face.Y} offset={offset / 16f} ready={state.offeredBreach.HasValue}");
                }
            }
            JsonObject Approach(Vector2 offset, string fact)
            {
                var progress = new JsonObject();
                foreach (var (id, option) in options)
                {
                    var step = Port.DecisionFacts.EstimatedStep(requestSnapshot, option);
                    progress[id] = MathF.Round((offset.Length() - (offset - step).Length()) / 16, 1);
                }
                return new JsonObject { ["dx_tiles"] = offset.X / 16, ["dy_tiles"] = offset.Y / 16,
                    ["blocked_frames"] = obstructedFrames, ["progress_tiles"] = progress, ["fact"] = fact };
            }
            string facts = "";
            var secondary = new JsonObject();
            var question = state.Skills.Options(self, null, state.Techniques, ref facts, opponent: target, pvpSecondary: secondary);
            if (secondary.Count > 0) scene["alt_fire"] = secondary;
            if (facts.Length > 0) scene["skill_evidence"] = facts;
            if (state.LastInput != null) scene["last_skill_input_not_proof_of_effect"] = state.LastInput;
            if (state.LastProjectile != null) scene["last_observed_item_projectile"] = state.LastProjectile;
            if (question != null || state.LastInput != null)
            {
                question ??= new JsonObject { ["type"] = "choice", ["criteria"] = new JsonObject { ["normal"] = "Follow the plan's attack choice." } };
                question["criteria"]["hold"] = "Move without attacking.";
                question["instructions"] = "Follow strategy and player instructions. Learned weapon input replaces ordinary fire. For an alt_fire trial choose an available alt_fire.techniques ID with a compatible movement plan. Compare projectile hits, terrain contacts and cooldown cost. Respect one-shot requests using last_skill_input_not_proof_of_effect. Hold if the requested input is unavailable or already performed. Never infer charge or successful parry from a button press.";
                scene["technique_question"] = question;
            }
            if (screen is { } shield)
                scene["target_screen"] = new JsonObject { ["x"] = shield.X, ["y"] = shield.Y,
                    ["sloped_platform"] = shield.SlopedPlatform, ["recent_incoming_hit"] = Main.GameUpdateCount < history.PressureUntil,
                    ["blocked_frames"] = obstructedFrames,
                    ["fact"] = "A solid tile lies between the players near the opponent. A blocked outgoing shot does not imply safety from incoming shots." };
            if (state.offeredBreach is CoverCell breach)
                scene["breach_option"] = new JsonObject { ["x"] = breach.X, ["y"] = breach.Y, ["tile"] = breach.Tile,
                    ["pick"] = self.inventory[breach.Slot].Name, ["estimated_frames"] = DigTable.CostFrames(breach.X, breach.Y) };
            OfferPlacements(self, target, scene);
            offeredCover = state.Skills.WeaponPending || state.placements.Count > 0 ? null : FindCover(self, target, weapons);
            if (offeredCover is CoverCell cover)
                scene["cover_option"] = new JsonObject { ["x"] = cover.X, ["y"] = cover.Y,
                    ["item"] = self.inventory[cover.Slot].Name,
                    ["foundation"] = cover.Foundation, ["under_fire"] = Main.GameUpdateCount < history.PressureUntil,
                    ["fact"] = "Intersects the line between player centers. Actual shots can pass above or through. A three-tile retreat is open." };
            var lessons = history.Lessons(options);
            history.ObserveOptions(options, modes, scene);
            if (lessons.Count != 0)
            {
                scene["duel_experience"] = lessons;
                DiagLog.Write($"[pvp-lessons] session={Session} {lessons.ToJsonString()}");
            }
            lastHp = self.statLife; lastTargetHp = target.statLife;
            lastPosition = requestSelf = self.Center; requestTarget = target.Center;
            requestRevision = Directive.Revision;
            latestScene = (JsonObject)scene.DeepClone();
            if (DiagLog.Trace) DiagLog.Trc("[pvp] scene " + scene.ToJsonString());
            requestClock.Restart(); pending = choose(scene, lifetime.Token);
        }
    }

    internal static void ApplyPlacementMovement(Player self)
    {
        if (activeCover is not { Move: not null } || appliedSnapshot == null || coverRevision != Directive.Revision
            || self.dead || Main.player[Target].dead || !AgentPermissions.Dodge) return;
        Movement.PvpPursuit = false;
        Movement.Apply(self, intent, appliedSnapshot with
            { CanDoubleJump = self.AnyExtraJumpUsable(), CanFly = self.wingTime > 0 }, recoverAttachment: true);
    }

    public static void ApplyInputs(Player self)
    {
        if (ExternalAction) return;
        if (!Active || self.dead || Main.player[Target].dead || waitingForRespawn || !AgentPermissions.Attack || !AgentPermissions.Dodge)
        { ClearControls(self); return; }
        if (!self.hostile || PlayerCombat.TargetReason(self, Target) != "")
        { ClearControls(self); return; }
        if (appliedSnapshot != null)
        {
            Movement.PvpPursuit = FreeDuel && queuedCover == null && !BotState.Skills.WeaponPending;
            var movement = intent;
            if (queuedCover is { Move: not null, Finish: true } wall)
            {
                float dx = wall.X * 16 + 8 - self.Center.X;
                if (Math.Abs(dx) > 32 || dx * self.velocity.X < 0)
                    movement = new(dx > 0 ? Port.DodgeDirection.Right : Port.DodgeDirection.Left,
                        Port.Magnitude.Small, Port.Magnitude.None, false);
            }
            var result = Movement.Apply(self, movement, appliedSnapshot with
            { CanDoubleJump = self.AnyExtraJumpUsable(), CanFly = self.wingTime > 0 }, recoverAttachment: true);
            if (result.Reason != movementReason)
            {
                movementReason = result.Reason;
                if (result.Reason.Contains("blocked") || result.Reason.Contains("boundary")) Event("movement_blocked", result.Reason);
                DiagLog.Write($"[pvp] movement={result.Applied} reason={result.Reason} vel={self.velocity} mount={self.mount.Active}");
            }
        }
        else { Movement.Release(self); ClearControls(self); }
        var weapons = Weapons(self);
        if (weapons.Count == 0) { self.controlUseItem = false; lastAimClear = false; return; }
        if (!weapons.ContainsKey(mode)) foreach (string available in weapons.Keys) { mode = available; break; }
        ReactToContact(self, Main.player[Target], weapons);
        if (FreeDuel && fireIntent && ContactMode(mode) && !self.controlHook && self.grapCount == 0
            && !BotState.Skills.WeaponPending && queuedCover == null)
        {
            var target = Main.player[Target];
            var blade = self.inventory[weapons[mode]];
            if (blade.useStyle == 1 && CanSwing(self, target, blade))
            {
                float dx = target.Center.X - self.Center.X + (target.velocity.X - self.velocity.X) * 4;
                self.controlLeft = dx < -self.width * .5f;
                self.controlRight = dx > self.width * .5f;
                if (target.Center.Y <= self.Center.Y)
                    self.controlUp = self.controlJump = self.controlDown = false;
            }
        }
        int slot = weapons[mode];
        if (self.selectedItem != slot && self.itemAnimation == 0 && self.itemTime == 0)
        {
            self.selectedItem = slot;
            DiagLog.Write($"[pvp] weapon mode={mode} slot={slot} name={self.HeldItem.Name}");
        }
        var state = BotState;
        self.controlUseTile = false;
        state.Skills.Gear(self, Target);
        if (state.Skills.WeaponPending && self.selectedItem == slot)
        {
            self.controlUseItem = false;
            if (state.Skills.Attack(self, Target, out _, Main.player[Target]))
            {
                if ((self.controlUseTile || self.controlUseItem) && state.LastInput != state.Skills.LastInput)
                {
                    state.LastInput = state.Skills.LastInput;
                    state.LastProjectile = null;
                    Event("skill_input", state.LastInput);
                }
                return;
            }
        }
        lastAimClear = self.selectedItem == slot && Attack(self, Main.player[Target]);
        if (self.selectedItem != slot) self.controlUseItem = false;
    }

    internal static void ObserveItemShot(string name)
    {
        if (!Active || BotState.LastInput == null || BotState.LastProjectile == name) return;
        BotState.LastProjectile = name;
        Event("item_projectile", name);
    }
}
