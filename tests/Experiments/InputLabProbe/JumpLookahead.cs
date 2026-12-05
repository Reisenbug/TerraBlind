using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;
using TerraBlind;

namespace InputLabProbe;

internal sealed class JumpLookahead : IDisposable
{
    internal sealed record Plan(string Id, string Description, int[] Keys, JsonArray Frames, JsonObject Facts);
    private readonly CancellationTokenSource lifetime = new();
    private Task<VanillaWorkerConnection> worker;

    internal Task<Plan[]> Forecast(Mod mod, Player player, NaturalLedge ledge, bool jumpHeld)
    {
        var point = player.Center.ToTileCoordinates();
        var area = new Rectangle(point.X - 16, point.Y - 20, 45, 44);
        var snapshot = VanillaFrame.Capture(player, area, true);
        worker ??= VanillaWorkerConnection.Start(mod.GetFileBytes("Assets/VanillaWorker.bin"), Main.ActiveWorldFileData.Path, lifetime.Token);
        return Run(snapshot, ledge, player.width, player.height, jumpHeld);
    }

    private async Task<Plan[]> Run(JsonObject snapshot, NaturalLedge ledge, int width, int height, bool jumpHeld)
    {
        const int right = (int)VanillaKeys.Right, jump = (int)VanillaKeys.Jump;
        const int horizon = 80;
        (string id, string description, int[] keys)[] inputs =
        {
            ("walk", "Hold Right", Enumerable.Repeat(right, horizon).ToArray()),
            ("single_jump", "Hold Right and Jump", Enumerable.Repeat(right | jump, horizon).ToArray()),
            ("double_early", "Jump right and press jump again early", Double(0, 17)),
            ("double_mid", "Jump right and press jump again near the apex", Double(0, 25)),
            ("double_late", "Jump right and press jump again later", Double(0, 33)),
            ("rise_then_right", "Rise vertically before moving right and jumping again", Double(17, 25)),
            ("rise_then_double", "Rise vertically and shift right at the second jump", Double(25, 25)),
            ("rise_longer", "Rise vertically longer before moving right", Double(31, 32))
        };
        int[] Double(int runFrom, int secondJump)
        {
            var keys = Enumerable.Range(0, horizon).Select(i =>
                (i >= runFrom ? right : 0) | (i == secondJump - 1 ? 0 : jump)).ToArray();
            if (jumpHeld) keys[0] &= ~jump;
            return keys;
        }

        var connection = await worker.ConfigureAwait(false);
        var result = await connection.Send(new JsonObject
        {
            ["command"] = "combat_replays",
            ["snapshot"] = snapshot,
            ["branches"] = new JsonArray(inputs.Select(input => (JsonNode)new JsonObject
            {
                ["id"] = input.id,
                ["controls"] = new JsonArray(input.keys.Select(k => (JsonNode)JsonValue.Create(k)).ToArray()),
            }).ToArray())
        }, lifetime.Token).ConfigureAwait(false);

        return inputs.Zip(result["branches"].AsArray(), (input, branch) =>
        {
            var frames = branch["frames"].AsArray();
            var landing = frames.FirstOrDefault(f => X(f) + width / 2f >= ledge.GoalX
                && Math.Abs(Y(f) + height - ledge.GoalFeetY) <= 2 && f["vy"].GetValue<float>() == 0f);
            var highest = frames.MinBy(Y);
            var last = frames.LastOrDefault();
            var facts = new JsonObject
            {
                ["outcome"] = branch["outcome"]?.DeepClone(),
                ["goal_landing_frame"] = landing == null ? null : JsonValue.Create(frames.IndexOf(landing) + 1),
                ["highest_feet_y"] = highest == null ? null : JsonValue.Create(Y(highest) + height),
                ["landing_x"] = last == null ? null : JsonValue.Create(X(last) + width / 2f),
                ["landing_feet_y"] = last == null ? null : JsonValue.Create(Y(last) + height),
                ["extra_jump_consumed"] = frames.Any(f => f["available_jumps"].GetValue<int>() == 0)
            };
            return new Plan(input.id, input.description, input.keys, frames, facts);
        }).ToArray();
    }

    internal static float X(JsonNode frame) => frame["x"].GetValue<float>();
    internal static float Y(JsonNode frame) => frame["y"].GetValue<float>();

    public void Dispose()
    {
        lifetime.Cancel();
        if (worker != null)
            _ = worker.ContinueWith(task =>
            {
                if (task.IsCompletedSuccessfully) task.Result.Dispose();
                else _ = task.Exception;
                lifetime.Dispose();
            }, TaskScheduler.Default);
        else lifetime.Dispose();
    }
}
