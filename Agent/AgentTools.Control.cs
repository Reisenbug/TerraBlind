using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace TerraBlind;

public static partial class AgentTools
{
    internal static bool ForbidsRecall(string instruction) => instruction != null && Regex.IsMatch(instruction,
        @"(?:别|不要|不能|禁止|不许|不得)\s*(?:自动)?回城|\b(?:no|never|don['’]t|do not|must not)\s+(?:auto[- ]?)?recall\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static void ApplyPlayerSafety(string recall, string defense)
    {
        if (recall is "forbid" or "allow")
        {
            BotState.PlayerForbidsRecall = recall == "forbid";
            AllowTaskRecall = !BotState.PlayerForbidsRecall;
        }
        if (defense is "keep" or "disable" or "reset")
            BotState.PreserveSelfDefense = defense == "keep";
    }

    public static bool ControlAllows(ControlBehavior behavior, ControlChannels channels, bool delegated = false)
        => ControlSession.Check(behavior, channels, delegated) == null;

    static string ScriptControlScope(long invocation) => $"script:{invocation}";

    static async Task<JsonObject> ManageControl(JsonObject args, CancellationToken token)
    {
        string operation = Text(args, "operation");
        if (operation == "status")
            return await NativeAgent.OnMain(() => new JsonObject { ["overrides"] = Control.Snapshot(),
                ["execution"] = ControlSession.Snapshot(), ["actions"] = Actions.Summary() }, token);
        if (operation is not ("claim" or "deny" or "confine" or "release")) throw new ArgumentException("operation需要claim/deny/confine/release/status。");
        string id = Text(args, "id");
        if (operation == "release")
        {
            var released = await NativeAgent.OnMain(() =>
            {
                if (Control.IsClaim(id)) return null;
                Control.Release(id);
                return new JsonObject { ["status"] = "ready", ["id"] = id, ["overrides"] = Control.Snapshot() };
            }, token);
            if (released != null) return released;
        }
        string pendingClaim = null;
        if (operation != "release")
        {
            string scope = args["scope"] == null ? "task" : Text(args, "scope");
            if (!Enum.TryParse<ControlLifetime>(scope, true, out var lifetime) || !Enum.IsDefined(lifetime))
                throw new ArgumentException("scope需要action/task/persistent。");
            string handle = Text(args, "action");
            bool scriptScope = lifetime == ControlLifetime.Action && handle.Length == 0 && scriptInvocation.Value != 0;
            if (scriptScope) handle = ScriptControlScope(scriptInvocation.Value);
            void CheckLifetime()
            {
                if (lifetime == ControlLifetime.Action && !scriptScope
                    && !Actions.Summary().Any(item => item["handle"]?.ToString() == handle
                        && item["status"]?.ToString() is "running" or "paused"))
                    throw new ArgumentException("action需要尚未结束的真实动作句柄，或由当前脚本自动绑定。");
            }
            string reason = Text(args, "reason");
            if (operation == "claim")
            {
                var channels = ControlChannels.None;
                foreach (var value in args["channels"]?.AsArray() ?? new JsonArray())
                    channels |= value?.ToString() switch { "movement" => ControlChannels.Movement,
                        "item_use" => ControlChannels.ItemUse, _ => throw new ArgumentException("未知控制通道。") };
                var claim = await NativeAgent.OnMain(() =>
                {
                    CheckLifetime();
                    return ControlSession.Active && !Actions.HasActive ? null : Control.Claim(channels, lifetime, handle, reason);
                }, token);
                if (claim == null) return DirectControlBusy();
                id = pendingClaim = claim;
            }
            else
            {
                var behaviors = (args["behaviors"]?.AsArray() ?? (operation == "confine"
                    ? new JsonArray("navigation", "dodge") : new JsonArray())).Select(value =>
                    Enum.TryParse<ControlBehavior>(value?.ToString(), true, out var behavior) && Enum.IsDefined(behavior)
                        ? behavior : throw new ArgumentException("未知自动行为。")).ToArray();
                (int X, int Y, int Width, int Height)? region = null;
                if (args["region"] is JsonObject area)
                    region = (area["x"].GetValue<int>(), area["y"].GetValue<int>(),
                        area["width"].GetValue<int>(), area["height"].GetValue<int>());
                return await NativeAgent.OnMain(() =>
                {
                    CheckLifetime();
                    var denied = operation == "deny" && BotState.PreserveSelfDefense
                        ? behaviors.Where(b => b is not (ControlBehavior.Dodge or ControlBehavior.Attack or ControlBehavior.Survival)).ToArray()
                        : behaviors;
                    if (denied.Length == 0 && behaviors.Length != 0)
                        return new JsonObject { ["error"] = "waiting_requires_self_defense" };
                    string rule = Control.Deny(denied, lifetime, handle, reason, region, outside: operation == "confine");
                    var result = new JsonObject { ["status"] = "ready", ["id"] = rule, ["overrides"] = Control.Snapshot() };
                    if (denied.Length != behaviors.Length) result["preserved_self_defense"] = true;
                    return result;
                }, token);
            }
        }
        else if (ControlSession.Active && !Actions.HasActive) return DirectControlBusy();

        bool confirmed = false;
        try
        {
            var result = await Actions.Handoff(async valid =>
            {
                await NativeAgent.OnMain(() =>
                {
                    if (!valid()) throw new OperationCanceledException();
                    StopInputs();
                    return true;
                }, token);
                while (await NativeAgent.OnMain(() => Terraria.Main.LocalPlayer.itemAnimation > 0, token))
                    await Task.Delay(16, token);
                await NativeAgent.OnMain(() =>
                {
                    if (!valid()) throw new OperationCanceledException();
                    if (operation == "claim") Control.ConfirmReleased(id);
                    else Control.Release(id);
                    return true;
                }, token);
            }, token);
            result["id"] = id;
            result["overrides"] = await NativeAgent.OnMain(Control.Snapshot, token);
            confirmed = result["status"]?.ToString() == "ready";
            return result;
        }
        finally
        {
            if (pendingClaim != null && !confirmed)
                await NativeAgent.OnMain(() =>
                {
                    if (Control.Contains(pendingClaim)) Control.Release(pendingClaim);
                    return true;
                }, default);
        }
    }

    static JsonObject DirectControlBusy() => new()
    { ["error"] = "control_direct_action_busy", ["detail"] = "当前直接动作尚未清理，不能宣告接管。" };
}
