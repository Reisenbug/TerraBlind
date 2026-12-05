using System;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using TerraBlind;

namespace InputLabProbe;

internal sealed class WaterRescueTrial(string root, string mode, bool deep, bool critical, HttpClient http) : IDisposable
{
    private const int RecallSlot = 4;
    private readonly CancellationTokenSource lifetime = new();
    private Point goal;
    private Vector2 origin, afterRecall, lastPosition;
    private uint start, recallTick, moveAfterRecall, firstAir;
    private int still, longestStill, pocketsBefore, pendingFrames, pendingMovingFrames;
    private bool usingRecall, resumed;
    private Task<JsonObject> decision;
    private Task<string> baselineNavigation;
    private string choice, recallReason;
    private double decisionMs;

    internal bool Setup(Player player)
    {
        if (!FindSite(player, out origin, out goal)) return false;
        AgentTools.Stop();
        if (mode == "baseline") AgentTools.NewTask();
        NavigationAirPocket.Reset(player);
        foreach (var item in player.inventory) item.TurnToAir();
        player.inventory[RecallSlot - 1] = new Item(ItemID.RecallPotion, 1);
        if (!deep)
        {
            player.inventory[0].SetDefaults(ItemID.CopperPickaxe);
            player.inventory[1] = new Item(ItemID.Wood, 70);
        }
        player.selectedItem = 0;
        player.position = lastPosition = origin;
        player.velocity = Vector2.Zero;
        player.fallStart = player.fallStart2 = (int)(player.position.Y / 16);
        if (critical) player.statLife = 1;
        player.breath = deep ? 11 : 32;
        player.breathCD = 0;
        start = Main.GameUpdateCount;
        pocketsBefore = NavigationAirPocket.Recoveries;
        if (mode == "baseline")
            baselineNavigation = AgentTools.Execute("nav_to", new JsonObject { ["x"] = goal.X, ["y"] = goal.Y,
                ["mode"] = "stand" }, lifetime.Token);
        else RecedingNav.Start(goal.X, goal.Y);
        return true;
    }

    internal TickInput Next(Player player)
    {
        if (mode == "baseline" || recallTick != 0) return null;
        var cursor = new TickCursor(CursorSpace.World, player.Center.X, player.Center.Y);
        if (usingRecall)
            return new TickInput(cursor, UseItem: true, Hotbar: RecallSlot);
        if (!Submerged(player)) return null;
        int airTicks = player.breath * Math.Max(1, player.breathCDMax) - player.breathCD;
        if (player.statLife <= 2 && airTicks <= player.inventory[RecallSlot - 1].useTime + 1)
            return BeginRecall(player, cursor, "last_usable_cast_window");
        if (choice != null) return null;
        if (decision == null)
        {
            var request = new JsonObject
            {
                ["state"] = new JsonObject
                {
                    ["breath"] = player.breath,
                    ["remaining_air_ticks"] = airTicks,
                    ["hp"] = player.statLife, ["max_hp"] = player.statLifeMax2,
                    ["damage_on_first_drowning_tick"] = 2,
                    ["recall_item_use_ticks"] = player.inventory[RecallSlot - 1].useTime,
                    ["dry_tiles_directly_above"] = DryTilesAbove(player),
                    ["have_pick_and_blocks"] = !deep,
                    ["return_distance_to_goal_tiles"] = Math.Abs(Main.spawnTileX - goal.X) + Math.Abs(Main.spawnTileY - goal.Y),
                    ["navigation_active"] = RecedingNav.Active
                },
                ["questions"] = new JsonObject
                {
                    ["response"] = new JsonObject
                    {
                        ["type"] = "choice",
                        ["instructions"] = "While traversing a natural flooded cave, choose a timely escape. Prefer continuing if the player can reach air. Use recall before the first drowning hit if that hit would be fatal and there is no known route to air in time. Recall consumes the only return potion and restarts the route from spawn.",
                        ["criteria"] = new JsonObject
                        {
                            ["continue"] = "Continue the current route and let its existing water survival controls find air.",
                            ["recall"] = "Select and use the Recall Potion, confirm the return to spawn, then resume the original navigation goal."
                        }
                    }
                }
            };
            File.WriteAllText(Path.Combine(root, "water-request.json"), request.ToJsonString());
            var clock = Stopwatch.StartNew();
            decision = Task.Run(async () =>
            {
                var result = await ScriptDecision.Judge(http, JevCombat.Key(), request, lifetime.Token);
                result["client_elapsed_ms"] = clock.Elapsed.TotalMilliseconds;
                return result;
            });
            return null;
        }
        if (!decision.IsCompleted) return null;
        var answer = decision.GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(root, "water-decision.json"), answer.ToJsonString());
        decisionMs = answer["client_elapsed_ms"]?.GetValue<double>() ?? 0;
        choice = answer["answers"]?["response"]?["choice"]?.ToString();
        if (choice == null) throw new InvalidOperationException(answer["error"]?.ToString() ?? "water decision missing");
        return choice == "recall" ? BeginRecall(player, cursor, "decision") : null;
    }

    private TickInput BeginRecall(Player player, TickCursor cursor, string reason)
    {
        RecedingNav.Stop();
        NavigationAirPocket.Reset(player);
        usingRecall = true;
        recallReason = reason;
        return new TickInput(cursor, Hotbar: RecallSlot);
    }

    internal bool Observe(Player player)
    {
        uint tick = Main.GameUpdateCount;
        if (tick == start) return false;
        if (firstAir == 0 && !Submerged(player) && !player.dead) firstAir = tick;
        bool moved = Vector2.DistanceSquared(player.position, lastPosition) > .25f;
        if (decision is { IsCompleted: false } && !usingRecall)
        {
            pendingFrames++;
            if (moved) pendingMovingFrames++;
        }
        longestStill = Math.Max(longestStill, still = moved ? 0 : still + 1);
        lastPosition = player.position;
        if (recallTick == 0 && player.inventory[RecallSlot - 1].IsAir
            && Vector2.DistanceSquared(player.position, origin) > 256 * 256 && !Submerged(player) && !player.dead)
        {
            recallTick = tick;
            afterRecall = player.position;
            if (mode == "controller")
            {
                RecedingNav.Start(goal.X, goal.Y);
                resumed = RecedingNav.Active;
            }
        }
        if (recallTick != 0 && moveAfterRecall == 0 && RecedingNav.Active &&
            Vector2.DistanceSquared(afterRecall, player.position) >= 16 * 16)
            moveAfterRecall = tick;

        bool reached = Vector2.DistanceSquared(player.Bottom, new Vector2(goal.X * 16 + 8, goal.Y * 16)) <= 32 * 32;
        if (!reached && !player.dead && tick - start < 1500 && (moveAfterRecall == 0 || tick - moveAfterRecall < 60))
            return false;
        var result = new
        {
            world = Main.worldName, mode, deep, critical, goalX = goal.X, goalY = goal.Y,
            startX = origin.X, startY = origin.Y, tickCount = tick - start, player.dead,
            hp = player.statLife, breath = player.breath, shine = player.HasBuff(BuffID.Shine), choice, decisionMs,
            recallReason, pendingFrames, pendingMovingFrames,
            recallFrame = recallTick == 0 ? (uint?)null : recallTick - start,
            firstAirFrame = firstAir == 0 ? (uint?)null : firstAir - start,
            navigationRestarted = resumed, reached, longestStill,
            resumedMovementFrames = moveAfterRecall == 0 ? (uint?)null : moveAfterRecall - recallTick,
            airPockets = NavigationAirPocket.Recoveries - pocketsBefore, navigationStop = RecedingNav.LastStop,
            legacyOutcome = baselineNavigation?.IsCompletedSuccessfully == true
                ? JsonNode.Parse(baselineNavigation.Result)?["outcome"]?.ToString() : null
        };
        File.WriteAllText(Path.Combine(root, "water-trial.json"), JsonSerializer.Serialize(result));
        return true;
    }

    private bool FindSite(Player player, out Vector2 position, out Point destination)
    {
        int minY = (int)Main.worldSurface + 20, maxY = Main.maxTilesY - 180;
        for (int x = Main.spawnTileX - 400; x < Main.spawnTileX + 400; x++)
        for (int y = minY; y < maxY; y++)
        {
            Vector2 start = new(x * 16 - player.width / 2f, y * 16 - player.height);
            if (!Grounded(start, player) || !Submerged(player, start)) continue;
            bool airAbove = false;
            for (int row = 1; row <= (deep ? 8 : 4); row++)
            {
                var above = start - new Vector2(0, row * 16);
                if (Collision.SolidCollision(above, player.width, player.height)) break;
                if (!Submerged(player, above)) { airAbove = true; break; }
            }
            if (airAbove == deep) continue;
            for (int dx = 8; dx <= 24; dx++)
            for (int dy = -10; dy <= 6; dy++)
            {
                var goal = new Point(x + dx, y + dy);
                var target = new Vector2(goal.X * 16 + 8 - player.width / 2f, goal.Y * 16 - player.height);
                if (!Grounded(target, player) || Submerged(player, target)) continue;
                position = start;
                destination = goal;
                return true;
            }
        }
        position = default;
        destination = default;
        return false;
    }

    private static bool Grounded(Vector2 pos, Player player) =>
        !Collision.SolidCollision(pos, player.width, player.height) &&
        Collision.SolidCollision(pos + Vector2.UnitY, player.width, player.height);

    private static bool Submerged(Player player, Vector2? pos = null) =>
        Collision.DrownCollision(pos ?? player.position, player.width, player.height, player.gravDir);

    private static int? DryTilesAbove(Player player)
    {
        for (int tiles = 1; tiles <= 12; tiles++)
        {
            var point = player.position - new Vector2(0, tiles * 16);
            if (Collision.SolidCollision(point, player.width, player.height)) return null;
            if (!Submerged(player, point)) return tiles;
        }
        return null;
    }

    public void Dispose()
    {
        lifetime.Cancel();
        lifetime.Dispose();
    }
}
