using System;
using System.Net.Http;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;

namespace TerraBlind;

public static class PvpTactics
{
    public sealed record Decision(string Move, string WeaponMode, string Aim = "velocity", bool Fire = true, bool Cover = false, string Technique = null)
    {
        internal bool Breach { get; init; }
        internal string Placement { get; init; }
    }
    public readonly record struct ShotSolution(Vector2 Point, float FlightFrames)
    {
        public Vector2 Impact { get; init; }
    }
    internal readonly record struct ShotFlight(float Speed, int Updates, int Steps, int GravityStart = 1,
        float Gravity = 0, float DragX = 1, float DragY = 1, float FallLimit = float.PositiveInfinity);

    public static Vector2? Aim(Vector2 origin, Vector2 target, Vector2 targetVelocity, float speed,
        float gravity, Func<Vector2, Vector2, bool> clear, float gravityDelay = 0)
        => Solve(origin, target, targetVelocity, speed, gravity, clear, gravityDelay)?.Point;

    public static ShotSolution? Solve(Vector2 origin, Vector2 target, Vector2 targetVelocity, float speed,
        float gravity, Func<Vector2, Vector2, bool> clear, float gravityDelay = 0, string kind = "velocity")
    {
        if (speed < 1 || !float.IsFinite(speed) || !float.IsFinite(gravity)) return null;
        for (float time = 2; time <= 90; time += .5f)
        {
            Vector2 destination = kind == "body" ? target : target + targetVelocity * (kind == "brake" ? Math.Min(time, 6) : time);
            float falling = Math.Max(0, time - gravityDelay);
            Vector2 launch = (destination - origin - new Vector2(0, gravity * falling * falling / 2)) / time;
            if (Math.Abs(launch.Length() - speed) > speed * .025f) continue;
            Vector2 previous = origin;
            bool blocked = false;
            for (float t = 1; t <= Math.Ceiling(time); t++)
            {
                float tick = Math.Min(t, time);
                float drop = Math.Max(0, tick - gravityDelay);
                Vector2 point = origin + launch * tick + new Vector2(0, gravity * drop * drop / 2);
                if (!clear(previous, point)) { blocked = true; break; }
                previous = point;
            }
            if (!blocked) return new ShotSolution(origin + Vector2.Normalize(launch) * 400, time) { Impact = destination };
        }
        return null;
    }

    internal static ShotSolution? SolveFlight(Vector2 origin, ShotFlight flight, Vector2 reach,
        Func<float, Vector2> targetAt, Func<Vector2, Vector2, bool> clear, float earliestFrame = 0)
    {
        if (!float.IsFinite(flight.Speed) || flight.Speed <= 0 || flight.Updates < 1) return null;
        float dragX = 1, dragY = 1, dx = 0, dy = 0, fall = 0, drop = 0;
        ShotSolution? best = null;
        float bestError = float.PositiveInfinity;
        for (int step = 1; step <= flight.Steps; step++)
        {
            if (step >= flight.GravityStart)
            {
                dragX *= flight.DragX; dragY *= flight.DragY;
                fall = fall * flight.DragY + flight.Gravity;
            }
            dx += dragX; dy += dragY; drop += fall;
            float frames = step / (float)flight.Updates;
            if (frames < earliestFrame) continue;
            Vector2 offset = targetAt(frames) - origin;
            Vector2 ideal = new(offset.X / dx, (offset.Y - drop) / dy);
            if (ideal.LengthSquared() < .0001f) continue;
            Vector2 launch = Vector2.Normalize(ideal) * flight.Speed;
            float y = launch.Y * dy + drop;
            if (Math.Abs(launch.X * dx - offset.X) > reach.X || y < offset.Y - reach.Y
                || (launch.Y * dragY + fall <= flight.FallLimit && y > offset.Y + reach.Y)) continue;
            Vector2 velocity = launch, point = origin;
            int advanced = 0;
            while (advanced < step)
            {
                if (advanced + 1 >= flight.GravityStart)
                    velocity = new(velocity.X * flight.DragX, velocity.Y * flight.DragY + flight.Gravity);
                velocity.Y = Math.Min(velocity.Y, flight.FallLimit);
                Vector2 next = point + velocity;
                if (clear != null && !clear(point, next)) break;
                point = next;
                advanced++;
            }
            Vector2 miss = point - origin - offset;
            if (advanced == step && Math.Abs(miss.X) <= reach.X && Math.Abs(miss.Y) <= reach.Y)
            {
                float error = (miss / reach).LengthSquared() + frames * .004f;
                if (error >= bestError) continue;
                bestError = error;
                best = new ShotSolution(origin + Vector2.Normalize(launch) * 400, frames) { Impact = point };
                if (error <= (frames + 1) * .004f) break;
            }
        }
        return best;
    }

    public static Task<Decision> Choose(HttpClient http, string key, JsonObject scene, CancellationToken token) =>
        Choose(http, new DecisionBackend(key), scene, token);

    internal static async Task<Decision> Choose(HttpClient http, DecisionBackend backend, JsonObject scene, CancellationToken token)
    {
        var criteria = scene["movement_options"].AsObject();
        var weapons = scene["weapon_modes"].AsObject();
        var candidates = new List<Decision>();
        foreach (var move in criteria)
        {
            foreach (var weapon in weapons)
            {
                if (weapon.Value is JsonObject info && info["can_attack_now"]?.GetValue<bool>() == false
                    && weapon.Key.StartsWith("melee")) continue;
                if (weapon.Value is JsonObject details && details["aims"] is JsonObject aims)
                {
                    foreach (var aim in aims)
                        if (aim.Value["clear"]?.GetValue<bool>() == true) candidates.Add(new(move.Key, weapon.Key, aim.Key));
                }
                else candidates.Add(new(move.Key, weapon.Key));
            }
            candidates.Add(new(move.Key, "", "body", false));
        }
        var cover = scene["cover_option"] as JsonObject;
        if (cover != null) candidates.Add(new("", "", Fire: false, Cover: true));
        if (scene["breach_option"] != null) candidates.Add(new("", "", Fire: false) { Breach = true });
        var placements = scene["placement_options"] as JsonObject;
        if (placements != null)
            foreach (var (id, placement) in placements)
                candidates.Add(new(placement["move"].GetValue<string>(), "", Fire: false) { Placement = id });
        if (backend.UsesOpenAi && candidates.Count == 1) return candidates[0];
        var chosen = new List<Decision>();
        void Add(Decision decision) { if (decision != null && !chosen.Contains(decision) && chosen.Count < 64) chosen.Add(decision); }
        foreach (var terrain in candidates.Where(candidate => candidate.Cover || candidate.Breach)) Add(terrain);
        foreach (string move in criteria.Select(pair => pair.Key)) Add(candidates.First(candidate => candidate.Move == move));
        foreach (var placement in candidates.Where(candidate => candidate.Placement != null)) Add(placement);
        foreach (string weapon in weapons.Select(pair => pair.Key)) Add(candidates.FirstOrDefault(candidate => candidate.WeaponMode == weapon));
        foreach (string aim in candidates.Select(candidate => candidate.Aim).Distinct()) Add(candidates.First(candidate => candidate.Aim == aim));
        Add(candidates.FirstOrDefault(candidate => !candidate.Fire));
        int offset = (int)((scene["candidate_rotation"]?.GetValue<ulong>() ?? 0) % (ulong)candidates.Count);
        for (int i = 0; i < candidates.Count && chosen.Count < 64; i++) Add(candidates[(i + offset) % candidates.Count]);
        var plans = new JsonObject();
        var planCriteria = new JsonObject();
        var outcomes = new Dictionary<string, string>();
        if (scene["duel_experience"] is JsonArray lessons)
            foreach (var entry in lessons)
            {
                if (entry["by"].ToString() != "self" || entry["similar_moves"] is not JsonArray moves) continue;
                double net = entry["mean_dealt"].GetValue<double>() - entry["mean_taken"].GetValue<double>();
                foreach (var move in moves)
                    outcomes[move.ToString()] = $"Similar attempts: {entry["samples"]}, average HP advantage {net:+0.#;-0.#;0}. ";
            }
        for (int i = 0; i < chosen.Count; i++)
        {
            var plan = chosen[i]; string id = "p" + i;
            plans[id] = new JsonObject { ["move"] = plan.Move, ["weapon"] = plan.WeaponMode, ["aim"] = plan.Aim, ["fire"] = plan.Fire,
                ["place_cover"] = plan.Cover, ["mine_block"] = plan.Breach };
            if (plan.Placement != null)
            {
                plans[id]["placement"] = plan.Placement;
                var tile = placements[plan.Placement];
                planCriteria[id] = $"Movement {plan.Move}. Block incoming fire with {tile["blocks"]} solid {tile["material"]} block(s) up to row {tile["top"]}. Shot reaches the cover line in {tile["incoming_frames"]} frames. May only stop subsequent rounds and may block your own fire.";
                continue;
            }
            if (plan.Breach)
            {
                planCriteria[id] = "Use the pick on the single obstructing tile in state.breach_option. This costs attack time and may expose both players.";
                continue;
            }
            if (plan.Cover)
            {
                planCriteria[id] = cover["foundation"]?.GetValue<bool>() == true
                    ? "Place two blocks at state.cover_option, base first. This may block your own shots or leave part of your body exposed."
                    : "Place the checked cover tile in state.cover_option, then resume combat.";
                continue;
            }
            string progress = scene["retains_line"]?[plan.Move] is JsonNode open
                ? open.GetValue<bool>() ? "Estimated move keeps the firing lane open. " : "Estimated move loses the firing lane. "
                : (scene["firing_angle"] ?? scene["breach_approach"])?["progress_tiles"]?[plan.Move] is JsonNode delta
                ? $"Estimated progress toward {(scene["breach_approach"] == null ? "firing angle" : "pick range")}: {delta.GetValue<float>():+0.#;-0.#;0} tiles. " : "";
            planCriteria[id] = outcomes.GetValueOrDefault(plan.Move) + progress + $"Use movement {plan.Move} (see state.movement_options)" + (plan.Fire
                ? $" and attack with weapon {plan.WeaponMode}, aim {plan.Aim}; see its aim facts in state.weapon_modes."
                : "; reposition without firing. Approaching does not require melee.");
        }
        var state = (JsonObject)scene.DeepClone();
        state["plans"] = plans; state["plans_before_budget"] = candidates.Count;
        var body = new JsonObject
        {
            ["model"] = "jev-latest", ["state"] = state,
            ["questions"] = new JsonObject { ["plan"] = new JsonObject
            {
                ["type"] = "choice", ["criteria"] = planCriteria,
                ["instructions"] = "Select a short-term Terraria PvP plan. Follow strategy and directive.instructions; player constraints take precedence. Use directive.instructions.loadout as the Agent's equipment-specific tactics when current weapon, terrain and movement facts support them. " +
                    (state["agent_trial"] == null ? "" : "agent_trial is a hypothesis from the previous duel. Test its Try when the trigger matches and it is feasible. Player instructions, available plans and current safety override it. ") +
                    (placements == null ? "" : "An incoming shot crosses your hitbox. If you cannot shoot back and risk repeated hits, favor a placement plan to block the firing lane before advancing. Prefer evasion if it gets you clear sooner. ") +
                    (state["one_way_wall"] == null ? "" : "Check one_way_wall evidence. The opponent may shoot through a wall that stops your shots. Its exposed face is dangerous, not safe cover. ") +
                    (state["duel_experience"] == null ? "" : "Negative HP advantage means this move lost trades here. Try another feasible approach before repeating a loss, especially after multiple failures. Local results outweigh range_trades. In duel_experience, forward means toward the other fighter. Outcomes belong to the named side. Small samples are tentative. Adapt opponent successes only when feasible. Past slit damage does not prove a current firing lane. ") +
                    (state["firing_angle"] == null ? "" : $"No shot. Regain a firing angle when safe. Approach offset in tiles: right {state["firing_angle"]["dx_tiles"]}, down {state["firing_angle"]["dy_tiles"]}. Avoid repeating blocked moves. Compare bypassing with any offered terrain action. ") +
                    (state["breach_approach"] == null ? "" : state["breach_option"] != null
                        ? "No shot or sampled bypass. Prefer mine_block to open a firing lane unless immediately threatened. "
                        : "No shot or sampled bypass. Close on the obstruction using positive progress toward pick range. Slow down near it to mine. ") +
                    (state["retains_line"] == null ? "" : "Prefer firing while keeping the lane open unless you need to evade. retains_line estimates direct sight from each movement endpoint to the current opponent position. ") +
                    (state["swap_wait_frames"] == null ? "" : "Compare swap_wait_frames and weapon base_commitment_frames with the predicted closing time. If you can reach a favorable swing under a shooter before their attack ends, close without starting a long burst. ") +
                    (state["range_trades"] == null ? "" : "In range_trades, positive net_hp_s favors you. Compare predicted distances in movement_options. Favor progress toward profitable spacing while firing and dodging. Weigh confidence, weapon changes, incoming damage and escape room. If losing with little evidence, test a safer new distance. ") +
                    "Keep firing while moving. Vary direction and elevation to evade. Look for a grapple burst to close under an opponent committed to a ranged attack if your swing has the advantage. Break away if they can strike up at you. Opponents have no contact damage. Check verified walk probes for openings. A blocked sightline may still allow incoming hits. If taking damage behind cover, change angle or elevation. Consider through_tiles shots and offered cover against direct fire. Compare flight time, incoming projectiles and health. Aim is recalculated at execution."
            } }
        };
        if (state.Remove("technique_question", out var technique))
            body["questions"]["technique"] = technique;
        using var request = backend.Request(body.ToJsonString());
        using var response = await backend.SendAsync(http, request, token);
        if (!response.IsSuccessStatusCode) throw new InvalidOperationException($"{backend.Provider} HTTP {(int)response.StatusCode}");
        var normalized = backend.NormalizeResponse(await response.Content.ReadAsStringAsync(token), skipRefusalFor: "plan", optionalQuestion: "technique");
        if (normalized == null) return null;
        var result = JsonNode.Parse(normalized);
        string selected = result?["answers"]?["plan"]?["choice"]?.GetValue<string>();
        if (selected == null || !plans.ContainsKey(selected)) throw new InvalidOperationException("Jev 未返回有效联合方案。");
        var decision = chosen[int.Parse(selected.AsSpan(1))];
        string action = decision.Breach ? "mine" : decision.Cover ? "place" : decision.Placement ?? decision.Move;
        DiagLog.Write($"[pvp-plan] selected={selected} action={action} tick={scene["captured_tick"]} candidates={chosen.Count}/{candidates.Count} shields={placements?.Count ?? 0} confidence={result?["answers"]?["plan"]?["confidence"]}");
        if (decision.Cover || decision.Breach || decision.Placement != null || technique == null) return decision;
        var input = result?["answers"]?["technique"]?["choice"]?.GetValue<string>();
        return decision with { Technique = input != null && technique["criteria"]?[input] != null ? input : "hold" };
    }
}
