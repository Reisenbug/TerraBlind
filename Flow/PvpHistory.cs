using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind;

public sealed class PvpHistory
{
    public sealed record Exchange(bool Demo, int Weapon, int Other, int Hook, int Defense, int OtherDefense,
        bool Blocked, int SlitGap, int Range, int Height, string Action)
    {
        public int Forward { get; set; }
        public int Rise { get; set; }
        public int Dealt { get; set; }
        public int Taken { get; set; }
        public int ThroughSlit { get; set; }
        public int Frames { get; set; }
    }

    sealed class Attempt
    {
        public Exchange Start;
        public Vector2 Origin;
        public int Side, Generation;
        public ulong Tick;
    }

    readonly Attempt[] attempts = new Attempt[2];
    readonly List<Exchange> transient = new();
    List<Exchange> experience;
    BotSettings profile;
    bool changed;

    static int Height(Vector2 delta) => Math.Abs(delta.Y) < 48 ? 0 : Math.Sign(delta.Y);
    static bool Blocked(Player a, Player b) =>
        !Collision.CanHitLine(new(a.position.X, a.position.Y), a.width, a.height,
            new(b.position.X, b.position.Y), b.width, b.height);
    int SlitGap() => IncomingSlit(actor, opponent) is { } slit
        ? (int)(Vector2.Distance(opponent.Center, new Vector2(slit.X * 16 + 8, slit.Y * 16 + 8)) / 16) : -1;

    static string HookAction(Vector2 vector, int side)
    {
        string horizontal = Math.Abs(vector.X) * 3 < Math.Abs(vector.Y) ? "vertical"
            : vector.X * side > 0 ? "toward" : "away";
        string vertical = Math.Abs(vector.Y) * 3 < Math.Abs(vector.X) ? "level" : vector.Y < 0 ? "up" : "down";
        return $"hook_{horizontal}_{vertical}";
    }

    void BeginAttempt(bool demo, Vector2? hook, string action = "fire")
    {
        int i = demo ? 1 : 0;
        var a = demo ? opponent : actor;
        var b = demo ? actor : opponent;
        var delta = b.Center - a.Center;
        int side = Math.Sign(delta.X);
        if (hook.HasValue) action = HookAction(hook.Value, side);
        if (attempts[i] is { } prior && Main.GameUpdateCount - prior.Tick < 60
            && (hook == null || prior.Start.Action == action)) return;
        FinishAttempt(i);
        attempts[i] = new Attempt
        {
            Origin = a.Center, Side = side, Tick = Main.GameUpdateCount, Generation = profile.Generation,
            Start = new(demo, a.HeldItem.type, b.HeldItem.type, hook.HasValue ? a.miscEquips[4].type : 0,
                a.statDefense, b.statDefense, Blocked(a, b), SlitGap(), (int)(delta.Length() / 16), Height(delta),
                action)
        };
    }

    void FinishAttempt(int i)
    {
        if (attempts[i] is not { } attempt) return;
        attempts[i] = null;
        int frames = (int)(Main.GameUpdateCount - attempt.Tick);
        if (attempt.Generation != profile.Generation) return;
        var travel = ((i == 0 ? actor : opponent).Center - attempt.Origin) / 16f;
        var result = attempt.Start;
        result.Forward = (int)MathF.Round(travel.X * attempt.Side);
        result.Rise = (int)MathF.Round(-travel.Y);
        result.Frames = frames;
        experience.Add(result);
        if (experience.Count > 128) experience.RemoveRange(0, experience.Count - 128);
        changed = true;
        DiagLog.Write($"[pvp-exchange] session={round} tick={attempt.Tick} {result}");
    }

    internal void FinishLife()
    {
        FinishAttempt(0);
        FinishAttempt(1);
        if (changed) profile.SaveDuelExperience();
        changed = false;
    }

    internal JsonArray Lessons(Dictionary<string, JevariaCombat.DodgeOption> options)
    {
        if (experience.Count == 0) return new();
        var delta = opponent.Center - actor.Center;
        int range = (int)(delta.Length() / 16), height = Height(delta), gap = SlitGap();
        bool blocked = Blocked(actor, opponent);
        bool SameGear(Player player, int item, int defense) => player.HeldItem.type == item
            && Math.Abs((int)player.statDefense - defense) <= 5;
        var matches = experience.Where(e => e != null && (e.Frames >= 60 || e.Dealt + e.Taken > 0)
            && e.Blocked == blocked && Math.Abs(e.Range - range) <= 6
            && (gap < 0 ? e.SlitGap < 0 : e.SlitGap >= 0 && Math.Abs(e.SlitGap - gap) <= 4)
            && SameGear(e.Demo ? opponent : actor, e.Weapon, e.Defense)
            && SameGear(e.Demo ? actor : opponent, e.Other, e.OtherDefense) && e.Height == (e.Demo ? -height : height)
            && (e.Hook == 0 || e.Hook == (e.Demo ? opponent : actor).miscEquips[4].type));
        var lessons = new JsonArray();
        foreach (var group in matches.Reverse().GroupBy(e => (e.Demo, e.Action))
            .OrderByDescending(g => g.Any(e => e.ThroughSlit > 0)).ThenByDescending(g => g.Count()).Take(4))
        {
            var recent = group.Take(6).ToArray();
            var first = recent[0];
            var lesson = new JsonObject
            {
                ["by"] = first.Demo ? "opponent" : "self", ["start"] = first.Action, ["samples"] = recent.Length,
                ["mean_frames"] = Math.Round(recent.Average(e => e.Frames)),
                ["mean_forward_tiles"] = Math.Round(recent.Average(e => e.Forward), 1),
                ["mean_rise_tiles"] = Math.Round(recent.Average(e => e.Rise), 1),
                ["mean_dealt"] = Math.Round(recent.Average(e => e.Dealt), 1),
                ["mean_taken"] = Math.Round(recent.Average(e => e.Taken), 1),
                ["confirmed_slit_damage"] = recent.Sum(e => e.ThroughSlit)
            };
            if (first.Hook != 0 && (!first.Demo || first.Weapon == actor.HeldItem.type
                && first.Hook == actor.miscEquips[4].type && height == 0))
            {
                var moves = new JsonArray();
                foreach (var (id, option) in options)
                    if (option.HookTarget is Vector2 point && HookAction(point - actor.Center, Math.Sign(delta.X)) == first.Action)
                        moves.Add(id);
                lesson["similar_moves"] = moves;
            }
            lessons.Add(lesson);
        }
        return lessons;
    }

    public readonly record struct Sample(ulong Tick, Vector2 Self, Vector2 Target, Vector2 Velocity,
        int SelfHp, int TargetHp, bool Firing, bool Clear, int Projectiles);
    readonly Queue<Sample> samples = new();
    readonly HashSet<(int Slot, int Identity, int Owner)> knownShots = new();
    // Projectile and hurt callbacks can run outside the hosted player's input context.
    static readonly HashSet<PvpHistory> rounds = new();
    readonly record struct Launch(int Owner, int Identity, int Type, Trade Trade, Exchange Source, Vector2 Previous,
        bool Hit = false, PvpTerrain.FiringSlit? Slit = null);
    readonly Dictionary<int, Launch> launches = new();
    PvpTerrain.FiringSlit? hitThrough;
    internal PvpTerrain.FiringSlit? IncomingSlit(Player self, Player target)
    {
        if (hitThrough is not { } slit || !slit.Intact()) return null;
        float x = slit.X * 16 + 8;
        return (self.Center.X - x) * slit.Direction > 0 && (target.Center.X - x) * slit.Direction < 0
            ? slit : null;
    }
    readonly Dictionary<(int Weapon, int Opponent, int Band), Trade> trades = new();
    const int Band = 8;
    Player actor, opponent;
    string opponentName;
    long round;
    int elapsed;
    sealed class Trade
    {
        public int Confirmed;
        public float Frames, Net, Hits, Fired, Landed, Incoming, Received;
        public void Decay()
        {
            Frames *= .98f; Net *= .98f; Hits *= .98f;
            Fired *= .98f; Landed *= .98f; Incoming *= .98f; Received *= .98f;
        }
    }

    internal void BeginRound(Player self, Player target, long session, bool sameEquipment)
    {
        Reset();
        profile = BotSettings.For(self);
        if (actor != self) transient.Clear();
        experience = profile.BoundDuelExperience ?? transient;
        if (actor != self || opponent != target || opponentName != target.name || !sameEquipment) trades.Clear();
        actor = self; opponent = target; opponentName = target.name; round = session;
        rounds.Add(this);
    }

    internal void EndRound()
    {
        FinishLife();
        rounds.Remove(this);
        launches.Clear();
    }

    internal static void ClearRounds() => rounds.Clear();

    float Distance => Vector2.Distance(actor.Center, opponent.Center) / 16f;
    Trade CurrentTrade()
    {
        var key = (actor.HeldItem.type, opponent.HeldItem.type, (int)(Distance / Band));
        if (!trades.TryGetValue(key, out var trade)) trades[key] = trade = new();
        return trade;
    }

    internal static void ObserveShot(string phase, Projectile shot)
    {
        bool hook = shot.aiStyle == 7;
        if (shot.damage <= 0 && !hook) return;
        foreach (var h in rounds)
        {
            bool own = shot.owner == h.actor.whoAmI;
            if (!own && shot.owner != h.opponent.whoAmI) continue;
            if (phase == "spawn")
            {
                h.BeginAttempt(!own, hook ? shot.velocity : null);
                if (shot.damage <= 0) continue;
                var trade = h.CurrentTrade();
                h.launches[shot.whoAmI] = new(shot.owner, shot.identity, shot.type, trade,
                    h.attempts[own ? 0 : 1].Start, shot.Center);
                if (own) trade.Fired++; else trade.Incoming++;
            }
            if (own) h.TraceShot(h.round, phase, shot);
        }
    }

    internal static void ObserveHit(Player victim, int attacker, int slot, int type, int identity, int damage)
    {
        foreach (var h in rounds)
        {
            bool own = victim == h.opponent && attacker == h.actor.whoAmI;
            if (!own && !(victim == h.actor && attacker == h.opponent.whoAmI)) continue;
            Trade trade;
            var source = h.attempts[own ? 0 : 1]?.Start;
            bool crossed = false;
            if (type > 0)
            {
                if (!h.launches.TryGetValue(slot, out var shot) || shot.Owner != attacker
                    || shot.Identity != identity || shot.Type != type) continue;
                trade = shot.Trade;
                source = shot.Source;
                crossed = shot.Slit is { } path && path.Intact();
                if (!shot.Hit)
                {
                    if (own) trade.Landed++; else trade.Received++;
                    if (!own && damage > 0 && shot.Slit is { } slit && slit.Intact())
                    {
                        h.hitThrough = slit;
                        DiagLog.Write($"[pvp-slit] session={h.round} x={slit.X} y={slit.Y} direction={slit.Direction} hit={damage}");
                    }
                    h.launches[slot] = shot with { Hit = true };
                }
            }
            else trade = h.CurrentTrade();
            if (source != null)
            {
                source.Dealt += damage;
                if (crossed) source.ThroughSlit += damage;
                if (source.Frames > 0)
                    DiagLog.Write($"[pvp-late-hit] session={h.round} projectile={type}:{identity} damage={damage} credited={source.Action}");
            }
            if (h.attempts[own ? 1 : 0] is { } defenderAttempt) defenderAttempt.Start.Taken += damage;
            trade.Net += own ? damage : -damage;
            if (type > 0 && damage > 0)
                h.PressureUntil = own ? 0 : Main.GameUpdateCount + 120;
            trade.Confirmed++;
            trade.Hits++;
            DiagLog.Write($"[pvp-hit] session={h.round} actor={h.actor.whoAmI} attacker={attacker} victim={victim.whoAmI} projectile={type}:{identity} damage={damage}");
        }
    }

    internal JsonObject RangeReport()
    {
        if (actor == null || trades.Count == 0) return null;
        int weapon = actor.HeldItem.type, other = opponent.HeldItem.type;
        int here = (int)(Distance / Band);
        // Pool adjacent observations and shrink short, lucky exchanges toward zero.
        (float Rate, float Hits, float Frames, int Confirmed) Estimate(int band)
        {
            float net = 0, hits = 0, frames = 0;
            int confirmed = 0;
            for (int i = band - 1; i <= band + 1; i++)
                if (trades.TryGetValue((weapon, other, i), out var t))
                {
                    float weight = i == band ? 1 : .5f;
                    net += t.Net * weight; hits += t.Hits * weight; frames += t.Frames * weight;
                    confirmed += t.Confirmed;
                }
            return (60 * net / (frames + 180), hits, frames, confirmed);
        }
        var current = Estimate(here);
        var best = current;
        int goal = here;
        foreach (var (key, t) in trades)
        {
            if (key.Weapon != weapon || key.Opponent != other || t.Frames < 12) continue;
            var candidate = Estimate(key.Band);
            if (candidate.Confirmed >= 2 && candidate.Frames >= 30 && candidate.Rate > best.Rate)
            {
                best = candidate;
                goal = key.Band;
            }
        }
        if (best.Hits < 1 && current.Hits < 1) return null;
        bool change = best.Rate > Math.Max(0, current.Rate) + 1;
        string trend = change ? (goal < here ? "close" : "open")
            : current.Rate > 0 && current.Hits >= 1.5f ? "hold" : "uncertain";
        var local = CurrentTrade();
        var report = new JsonObject
        {
            ["current_tiles"] = MathF.Round(Distance, 1), ["band_tiles"] = (float)Band,
            ["best_tiles"] = (goal + .5f) * Band, ["trend"] = trend,
            ["net_hp_s"] = MathF.Round(current.Rate, 1), ["best_net_hp_s"] = MathF.Round(best.Rate, 1),
            ["confidence"] = best.Hits >= 6 && best.Frames >= 120 ? "high" : best.Hits >= 3 ? "medium" : "low",
            ["weapon"] = weapon, ["opponent_weapon"] = other,
            ["shots_per_s"] = MathF.Round(60 * local.Fired / Math.Max(1, local.Frames), 1),
            ["incoming_per_s"] = MathF.Round(60 * local.Incoming / Math.Max(1, local.Frames), 1),
            ["hit_fraction"] = local.Fired > 0 ? MathF.Round(Math.Min(1, local.Landed / local.Fired), 2) : (float?)null,
            ["their_hit_fraction"] = local.Incoming > 0 ? MathF.Round(Math.Min(1, local.Received / local.Incoming), 2) : (float?)null
        };
        DiagLog.Write($"[pvp-range] session={round} actor={actor.whoAmI} {report.ToJsonString()}");
        return report;
    }
    int aimedWeapon;
    string aimKind;
    Vector2 aimPoint;
    PvpTactics.ShotSolution? predicted;
    ulong aimTick;
    internal bool HasObservedShot { get; private set; }
    internal ulong PressureUntil { get; private set; }
    public int StationaryFrames { get; private set; }
    public void Reset()
    {
        Array.Clear(attempts);
        PressureUntil = 0;
        hitThrough = null;
        launches.Clear();
        samples.Clear(); knownShots.Clear(); StationaryFrames = 0;
        HasObservedShot = false;
        aimedWeapon = 0; aimKind = null; predicted = null; aimTick = 0;
        foreach (var shot in Main.projectile)
            if (shot.active) knownShots.Add((shot.whoAmI, shot.identity, shot.owner));
    }

    internal void Aim(Item item, string kind, Vector2 point, PvpTactics.ShotSolution? solution)
    {
        aimTick = Main.GameUpdateCount;
        aimedWeapon = item.type;
        aimKind = kind;
        aimPoint = point;
        predicted = solution;
    }

    internal void TraceShot(long session, string phase, Projectile shot)
    {
        var evt = new JsonObject { ["session"] = session, ["tick"] = Main.GameUpdateCount, ["phase"] = phase,
            ["owner"] = shot.owner, ["identity"] = shot.identity, ["projectile"] = shot.type,
            ["x"] = shot.Center.X, ["y"] = shot.Center.Y, ["vx"] = shot.velocity.X, ["vy"] = shot.velocity.Y };
        if (phase == "spawn" && aimedWeapon > 0 && Main.GameUpdateCount - aimTick <= 1)
        {
            evt["weapon"] = aimedWeapon; evt["aim_kind"] = aimKind;
            evt["aim_x"] = aimPoint.X; evt["aim_y"] = aimPoint.Y;
            evt["predicted_frames"] = predicted?.FlightFrames;
            evt["predicted_x"] = predicted?.Impact.X; evt["predicted_y"] = predicted?.Impact.Y;
        }
        DiagLog.Write("[pvp-shot] " + evt.ToJsonString());
    }

    public void Record(Player self, Player target, bool clear)
    {
        ulong tick = Main.GameUpdateCount;
        if (samples.Count > 0 && samples.Last().Tick == tick) return;
        if (actor == self && opponent == target)
        {
            for (int i = 0; i < attempts.Length; i++)
            {
                if (attempts[i] is { } attempt && tick - attempt.Tick >= 60) FinishAttempt(i);
                var player = i == 0 ? self : target;
                if (attempts[i] == null && player.itemAnimation > 0 && player.HeldItem is { damage: > 0, useStyle: 1, shoot: 0 })
                    BeginAttempt(i == 1, null, "swing");
            }
            CurrentTrade().Frames++;
            if (++elapsed % 60 == 0)
                foreach (var trade in trades.Values) trade.Decay();
        }
        StationaryFrames = samples.Count > 0 && Vector2.Distance(samples.Last().Self, self.Center) < .5f ? StationaryFrames + 1 : 0;
        int created = 0;
        var active = new HashSet<(int Slot, int Identity, int Owner)>();
        foreach (var shot in Main.projectile)
        {
            if (!shot.active) continue;
            var id = (shot.whoAmI, shot.identity, shot.owner); active.Add(id);
            if (shot.owner == self.whoAmI && shot.damage > 0 && !knownShots.Contains(id)) created++;
            if ((shot.owner == target.whoAmI || shot.owner == self.whoAmI) && shot.tileCollide && launches.TryGetValue(shot.whoAmI, out var launch)
                && launch.Owner == shot.owner && launch.Identity == shot.identity && launch.Type == shot.type
                && !launch.Hit && launch.Slit == null)
                launches[shot.whoAmI] = launch with { Previous = shot.Center,
                    Slit = PvpTerrain.CrossedSlit(launch.Previous, shot.Center) };
        }
        knownShots.Clear(); knownShots.UnionWith(active);
        HasObservedShot |= created > 0;
        samples.Enqueue(new(tick, self.Center, target.Center, target.velocity, self.statLife, target.statLife,
            self.controlUseItem, clear, created));
        while (samples.Count > 0 && tick - samples.Peek().Tick >= 180) samples.Dequeue();
    }

    public JsonObject ToJson()
    {
        var data = samples.ToArray();
        if (data.Length == 0) return new JsonObject { ["samples"] = new JsonArray(), ["confirmed_hits"] = null };
        var changes = new HashSet<int>();
        int reversals = 0;
        for (int i = 1; i < data.Length; i++)
        {
            bool reverse = Math.Abs(data[i - 1].Velocity.X) > .5f && Math.Abs(data[i].Velocity.X) > .5f
                && Math.Sign(data[i - 1].Velocity.X) != Math.Sign(data[i].Velocity.X);
            bool verticalChange = Math.Sign(data[i - 1].Velocity.Y) != Math.Sign(data[i].Velocity.Y);
            if (reverse) reversals++;
            if (reverse || verticalChange) { changes.Add(i - 1); changes.Add(i); }
        }
        return new JsonObject
        {
            ["from_tick"] = data[0].Tick, ["to_tick"] = data[^1].Tick, ["sampled_frames"] = data.Length,
            ["self_hp_delta"] = data[^1].SelfHp - data[0].SelfHp, ["target_hp_delta"] = data[^1].TargetHp - data[0].TargetHp,
            ["fire_input_frames"] = data.Count(sample => sample.Firing), ["clear_shot_frames"] = data.Count(sample => sample.Clear),
            ["observed_own_projectiles"] = data.Sum(sample => sample.Projectiles), ["confirmed_hits"] = null,
            ["self_displacement"] = Vector2.Distance(data[0].Self, data[^1].Self), ["horizontal_reversals"] = reversals,
            ["prediction_warning"] = "An unannounced dash or instantaneous reversal cannot be predicted from past motion.",
            ["samples"] = new JsonArray(data.Select((sample, index) => (sample, index))
                .Where(pair => pair.index % 6 == 0 || pair.index == data.Length - 1 || changes.Contains(pair.index))
                .Select(pair => (JsonNode)new JsonObject { ["tick"] = pair.sample.Tick,
                    ["self_x"] = pair.sample.Self.X, ["self_y"] = pair.sample.Self.Y,
                    ["target_x"] = pair.sample.Target.X, ["target_y"] = pair.sample.Target.Y,
                    ["target_vx"] = pair.sample.Velocity.X, ["target_vy"] = pair.sample.Velocity.Y }).ToArray())
        };
    }

    public float? FallingAcceleration()
    {
        var recent = samples.TakeLast(4).ToArray();
        if (recent.Length < 4 || recent.Any(sample => sample.Velocity.Y <= 0)) return null;
        var acceleration = recent.Zip(recent.Skip(1), (a, b) => b.Tick > a.Tick
            ? (b.Velocity.Y - a.Velocity.Y) / (b.Tick - a.Tick) : 0).ToArray();
        float average = acceleration.Average();
        return average > .01f && acceleration.All(value => Math.Abs(value - average) < .05f) ? average : null;
    }
}
