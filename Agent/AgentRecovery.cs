using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace TerraBlind;

public sealed class AgentRecovery
{
    readonly Dictionary<string, (int Count, (int X, int Y)? OutOfReach)> attempts = new();
    readonly Dictionary<string, int> gatherBest = new();
    readonly List<(string Key, JsonObject Value)> history = new();
    JsonObject latest;
    int revision, offered, rounds;
    public int Revision => revision;
    public bool Denied(string tool, JsonObject args, (int X, int Y)? surveyOrigin = null,
        Func<int, int, bool> canInteract = null)
    {
        string key = tool + ":" + args.ToJsonString();
        if (surveyOrigin is { } origin && attempts.GetValueOrDefault(SurveyKey(key, origin)).Count >= 3) return true;
        var previous = attempts.GetValueOrDefault(key);
        if (previous.Count < 3) return false;
        return previous.OutOfReach is not { } target || canInteract?.Invoke(target.X, target.Y) != true;
    }

    static string SurveyKey(string key, (int X, int Y) origin) => $"{key}@{origin.X},{origin.Y}";
    public bool Exhausted => latest != null && (latest["attempts"].GetValue<int>() >= 3 || rounds >= 3);

    public void Record(string tool, JsonObject args, string output, (int X, int Y)? surveyOrigin = null)
    {
        JsonObject result;
        try { result = JsonNode.Parse(output) as JsonObject; }
        catch (System.Text.Json.JsonException) { return; }
        if (result == null) return;
        bool failed = result["error"] != null || result["ok"]?.ToString() == "false" || result["accepted"]?.ToString() == "false"
            || result["status"]?.ToString() is "failed" or "stopped_short"
            || result["outcome"]?.ToString() is "source_unavailable" or "no_progress" or "stalled" or "stuck" or "timeout";
        string key = tool + ":" + args.ToJsonString();
        bool followInterrupted = tool == "nav_to" && args["persistent_follow"]?.ToString() == "true"
            && (result["outcome"]?.ToString() == "interrupted_by_death"
                || result["error"]?.ToString() == "navigation_interrupted_by_death");
        if (!failed || followInterrupted)
        {
            attempts.Remove(key);
            if (surveyOrigin is { } origin) attempts.Remove(SurveyKey(key, origin));
            if (latest?["tool"]?.ToString() == tool) { latest = null; rounds = 0; }
            return;
        }
        bool emptySurvey = tool == "gather" && args["source_area"] == null && surveyOrigin.HasValue
            && result["outcome"]?.ToString() == "source_unavailable" && result["actions"]?.GetValue<int>() == 0;
        if (emptySurvey)
        {
            var origin = surveyOrigin.Value;
            key = SurveyKey(key, origin);
            if (latest?["evidence"]?["survey_origin"] is JsonObject previousOrigin
                && (previousOrigin["x"].GetValue<int>() != origin.X || previousOrigin["y"].GetValue<int>() != origin.Y)) rounds = 0;
        }
        if (tool == "gather" && result["targets"] is JsonArray targets)
        {
            bool progressed = false;
            foreach (var target in targets)
            {
                string itemKey = key + ":" + target["item_type"];
                int actual = Math.Min(target["actual"].GetValue<int>(), target["wanted"].GetValue<int>());
                bool known = gatherBest.TryGetValue(itemKey, out int bestActual);
                progressed |= known && actual > bestActual;
                gatherBest[itemKey] = known ? Math.Max(bestActual, actual) : actual;
            }
            if (progressed) { attempts.Remove(key); rounds = 0; }
        }
        int count = attempts.GetValueOrDefault(key).Count + 1;
        (int X, int Y)? unreachable = null;
        if (result["arrival"] is JsonObject arrival && arrival["check"]?.ToString() == "interaction_reach"
            && arrival["in_reach"]?.ToString() == "false" && arrival["target"] is JsonObject point
            && point["x"] is JsonValue x && x.TryGetValue<int>(out int tx)
            && point["y"] is JsonValue y && y.TryGetValue<int>(out int ty))
            unreachable = (tx, ty);
        attempts[key] = (count, unreachable);
        var evidence = Evidence(result);
        if (emptySurvey) evidence["survey_origin"] = new JsonObject { ["x"] = surveyOrigin.Value.X, ["y"] = surveyOrigin.Value.Y };
        latest = new JsonObject { ["tool"] = tool, ["args"] = args.DeepClone(), ["evidence"] = evidence,
            ["attempts"] = count, ["revision"] = ++revision };
        if (result["source_error"] is JsonObject sourceError)
            evidence["source_error"] = sourceError.DeepClone();
        foreach (string field in new[] { "placed", "wanted" })
            if (result[field] != null) evidence[field] = result[field].DeepClone();
        if (result["cells"] is JsonArray cells && cells.Count > 0) evidence["last_cell"] = cells[^1]?.DeepClone();
        int previous = history.FindIndex(entry => entry.Key == key);
        if (previous >= 0) history.RemoveAt(previous);
        var remembered = (JsonObject)latest.DeepClone();
        string argumentText = args.ToJsonString(), evidenceText = evidence.ToJsonString();
        if (argumentText.Length > 512)
        { remembered.Remove("args"); remembered["args_excerpt"] = argumentText[..512]; }
        if (evidenceText.Length > 1536)
        { remembered.Remove("evidence"); remembered["evidence_excerpt"] = evidenceText[..1536]; }
        history.Add((key, remembered));
        if (history.Count > 4) history.RemoveAt(0);
    }

    static JsonObject Evidence(JsonObject result, int depth = 0)
    {
        var evidence = new JsonObject();
        foreach (string field in new[] { "error", "detail", "outcome", "status", "reason", "requested_name", "name_candidates", "targets", "state", "dist", "candidate", "contact_escape", "trap_tiles" })
            if (result[field] != null) evidence[field] = result[field].DeepClone();
        if (depth < 3)
            foreach (string field in new[] { "navigation", "source_error", "last_result", "result" })
                if (result[field] is JsonObject nested) evidence[field] = Evidence(nested, depth + 1);
        return evidence;
    }

    public bool Offer()
    {
        if (latest == null || offered == revision || Exhausted) return false;
        offered = revision; rounds++; return true;
    }

    public JsonObject Snapshot() => new() { ["latest"] = latest?.DeepClone(), ["revision"] = revision,
        ["failure_history"] = new JsonArray(history.Select(entry => (JsonNode)entry.Value.DeepClone()).ToArray()),
        ["repair_rounds"] = rounds, ["exhausted"] = Exhausted };
    public void Reset() { attempts.Clear(); gatherBest.Clear(); history.Clear(); latest = null; revision = offered = rounds = 0; }
}
