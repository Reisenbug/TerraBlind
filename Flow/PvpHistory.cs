using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;

namespace TerraBlind;

public sealed class PvpHistory
{
    public readonly record struct Sample(ulong Tick, Vector2 Self, Vector2 Target, Vector2 Velocity,
        int SelfHp, int TargetHp, bool Firing, bool Clear, int Projectiles);
    readonly Queue<Sample> samples = new();
    readonly HashSet<(int Slot, int Identity, int Owner)> knownShots = new();
    // Projectile and hurt callbacks can run outside the hosted player's input context.
    static readonly HashSet<PvpHistory> rounds = new();
    readonly record struct Launch(int Owner, int Identity, int Type, Trade Trade, Vector2 Previous,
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
        if (actor != self || opponent != target || opponentName != target.name || !sameEquipment) trades.Clear();
        actor = self; opponent = target; opponentName = target.name; round = session;
        rounds.Add(this);
    }

    internal void EndRound()
    {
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
        if (shot.damage <= 0) return;
        foreach (var h in rounds)
        {
            bool own = shot.owner == h.actor.whoAmI;
            if (!own && shot.owner != h.opponent.whoAmI) continue;
            if (phase == "spawn")
            {
                var trade = h.CurrentTrade();
                h.launches[shot.whoAmI] = new(shot.owner, shot.identity, shot.type, trade, shot.Center);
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
            if (type > 0)
            {
                if (!h.launches.TryGetValue(slot, out var shot) || shot.Owner != attacker
                    || shot.Identity != identity || shot.Type != type) continue;
                trade = shot.Trade;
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
            if (shot.owner == target.whoAmI && shot.tileCollide && launches.TryGetValue(shot.whoAmI, out var launch)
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
