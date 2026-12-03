using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using MonoMod.Cil;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;

namespace InputLabProbe;

public sealed class JevTickProbe : ModSystem
{
    private const int FrameLimit = 180;
    private const int PlatformSlot = 4;
    private static readonly TimeSpan TickDuration = TimeSpan.FromSeconds(1d / 60);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase) }
    };

    private string root;
    private HttpClient http;
    private bool opened, finished;
    private int warmup, frame;
    private float goal;
    private float startX;
    private uint observedTick;
    private long requestedAt;
    private TimeSpan simulationTime;
    private TickInput current, previous;
    private Task<JsonObject> pending;
    private (string Id, string Description, TickInput Input)[] candidates;
    private string scenario;
    private NaturalLedge ledge;
    private NaturalLedge[] ledges;
    private int siteIndex, baselineTicks, extraJumps;
    private float baselineMinFeet;
    private bool rodePlatform;
    private readonly HashSet<Point> placedPlatforms = new();
    private JumpLookahead lookahead;
    private Task<JumpLookahead.Plan[]> forecast;
    private JumpLookahead.Plan[] plans;
    private JumpLookahead.Plan plan;
    private int planFrame, forecastDecisions;
    private int backgroundFrames;
    private bool hideWindow;
    private int nanoJevPort;
    private WaterRescueTrial water;

    [DllImport("SDL2", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SDL_HideWindow(IntPtr window);

    public override void Load()
    {
        if (!Terraria.Program.LaunchParameters.ContainsKey("-inputlabjev")) return;
        root = Environment.GetEnvironmentVariable("TB_TICK_LAB");
        if (string.IsNullOrEmpty(root)) throw new InvalidOperationException("Set TB_TICK_LAB for -inputlabjev.");
        scenario = Environment.GetEnvironmentVariable("TB_TICK_SCENARIO") ?? "walk";
        if (scenario is not ("walk" or "double-jump" or "platform"))
            throw new InvalidOperationException("Use walk, double-jump or platform for TB_TICK_SCENARIO.");
        if (scenario == "double-jump" && Terraria.Program.LaunchParameters.ContainsKey("-inputlablookahead"))
            lookahead = new JumpLookahead();
        string port = Environment.GetEnvironmentVariable("TB_NANOJEV_PORT");
        if (port != null && (lookahead == null || !int.TryParse(port, out nanoJevPort) || nanoJevPort is < 1 or > 65535))
            throw new InvalidOperationException("TB_NANOJEV_PORT requires double-jump lookahead and a valid localhost port.");
        hideWindow = Terraria.Program.LaunchParameters.ContainsKey("-inputlabhidden");
        Directory.CreateDirectory(root);
        http = new HttpClient(new HttpClientHandler { UseProxy = nanoJevPort == 0 })
        {
            Timeout = TimeSpan.FromSeconds(20)
        };
        if (Environment.GetEnvironmentVariable("TB_WATER_RESCUE") is string waterMode)
        {
            if (waterMode is not ("baseline" or "controller"))
                throw new InvalidOperationException("TB_WATER_RESCUE must be baseline or controller.");
            water = new WaterRescueTrial(root, waterMode, Environment.GetEnvironmentVariable("TB_WATER_DEEP") == "1",
                Environment.GetEnvironmentVariable("TB_WATER_CRITICAL") == "1", http);
        }
        IL_Main.DoUpdate += AllowBackgroundInput;
        On_Main.Update += Update;
    }

    public override void Unload()
    {
        On_Main.Update -= Update;
        IL_Main.DoUpdate -= AllowBackgroundInput;
        http?.Dispose();
        lookahead?.Dispose();
        water?.Dispose();
    }

    public override void PostUpdateInput() => current?.Apply(previous);

    private void AllowBackgroundInput(ILContext il)
    {
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(MoveType.After, instruction => instruction.MatchStsfld<Main>("hasFocus")))
            throw new InvalidOperationException("Input Lab could not find Terraria's single-player focus check.");
        cursor.EmitDelegate<Action>(() =>
        {
            if (opened && !Main.gameMenu) Main.hasFocus = true;
        });
    }

    private static void UpdateClient(On_Main.orig_Update original, Main game, GameTime time)
    {
        try { original(game, time); }
        finally { Main.hasFocus = game.IsActive; }
    }

    private void Update(On_Main.orig_Update original, Main game, GameTime time)
    {
        if (finished) return;
        if (hideWindow)
        {
            hideWindow = false;
            SDL_HideWindow(game.Window.Handle);
        }
        if (Main.gameMenu || !opened || warmup < 8)
        {
            uint beforeWarmup = Main.GameUpdateCount;
            UpdateClient(original, game, time);
            if (!opened && Main.menuMode == 0)
            {
                opened = true;
                WorldGen.clearWorld();
                WorldFile.GetAllMetadata(Path.Combine(Main.SavePath, "Worlds", "Checks.wld"), false).SetAsActive();
                Player.LoadPlayer(PlayerFileData.CreateAndSave(new Player { name = "Jev tick lab" }).Path, false).SetAsActive();
                WorldGen.playWorld();
            }
            if (!Main.gameMenu && opened && Main.GameUpdateCount != beforeWarmup && ++warmup == 8)
            {
                Main.autoPause = false;
                Main.musicVolume = 0f;
                Main.LocalPlayer.AddBuff(BuffID.Shine, 36000);
                if (water != null && !water.Setup(Main.LocalPlayer)) { Finish(game, "natural_water_site_not_found"); return; }
                startX = Main.LocalPlayer.Center.X;
                goal = startX + 6 * 16;
                simulationTime = time.TotalGameTime;
                if (scenario != "walk")
                {
                    ledges = NaturalLedge.Find(scenario == "platform");
                    if (ledges.Length == 0) { Finish(game, "natural_ledge_not_found"); return; }
                    StartSite(Main.LocalPlayer);
                }
            }
            return;
        }
        var player = Main.LocalPlayer;
        if (water != null)
        {
            try
            {
                current = water.Next(player);
                UpdateClient(original, game, time);
                previous = current;
                current = null;
                if (water.Observe(player)) { finished = true; game.Exit(); }
            }
            catch (Exception error) { Finish(game, error.GetBaseException().Message); }
            return;
        }
        if (ledge != null && baselineTicks < 56)
        {
            Baseline(original, game, player);
            return;
        }
        bool reached = player.Center.X >= goal && (ledge == null ||
            Math.Abs(player.Bottom.Y - ledge.GoalFeetY) <= 2 && player.velocity.Y == 0);
        if (reached || player.dead || frame == FrameLimit)
        {
            bool usedTechnique = scenario switch { "double-jump" => extraJumps > 0, "platform" => rodePlatform, _ => true };
            Finish(game, reached ? usedTechnique ? "reached_goal" : "reached_without_required_action"
                : player.dead ? "died" : "frame_limit");
            return;
        }
        if (plan != null)
        {
            observedTick = Main.GameUpdateCount;
            ExecutePlanTick(original, game, player, plan.Id, 0, null);
            return;
        }
        if (pending == null)
        {
            if (lookahead != null && !PrepareForecast(game, player)) return;
            observedTick = Main.GameUpdateCount;
            requestedAt = Stopwatch.GetTimestamp();
            if (lookahead == null) candidates = Candidates(player);
            var request = nanoJevPort == 0 ? Request(player) : NanoJevRequest();
            if (frame == 0)
                File.WriteAllText(Path.Combine(root, "first-request.json"), request.ToJsonString());
            pending = Task.Run(() => nanoJevPort == 0
                ? TerraBlind.ScriptDecision.Judge(http, TerraBlind.JevCombat.Key(), request, CancellationToken.None)
                : JudgeNanoJev(request));
            return;
        }
        if (!pending.IsCompleted) return;
        double waitMs = Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds;
        JsonObject answer;
        try { answer = pending.GetAwaiter().GetResult(); }
        catch (Exception error) { Finish(game, error.GetBaseException().Message); return; }
        string choice = answer["answers"]?["input"]?["choice"]?.ToString();
        if (lookahead != null && Array.Find(plans, option => option.Id == choice) is { } selectedPlan
            && selectedPlan.Frames.Count > 0)
        {
            plan = selectedPlan;
            planFrame = 0;
            forecast = null;
            pending = null;
            ExecutePlanTick(original, game, player, choice, waitMs, answer["elapsed_ms"]);
            return;
        }
        var selected = Array.Find(candidates, option => option.Id == choice);
        if (selected.Input == null)
        {
            Finish(game, answer["error"]?.ToString() ?? "invalid_choice");
            return;
        }

        pending = null;
        ApplyDecisionTick(original, game, player, selected.Input, choice, waitMs, answer["elapsed_ms"]);
    }

    private JsonObject NanoJevRequest()
    {
        var choices = new JsonObject();
        foreach (var candidate in candidates)
        {
            var facts = plans.First(p => p.Id == candidate.Id).Facts;
            var landing = facts["goal_landing_frame"];
            choices[candidate.Id] = landing == null ? "Does not land on the goal." : $"Lands on the goal at frame {landing}.";
        }
        return new JsonObject { ["states"] = new JsonArray(new JsonObject
        {
            ["id"] = "natural-ledge",
            ["state"] = "Terraria. These input sequences were simulated from the current position. The goal is to land on the upper ledge.",
            ["questions"] = new JsonObject { ["input"] = new JsonObject
            {
                ["type"] = "choice",
                ["instructions"] = "Choose the sequence that lands on the goal earliest. A sequence that fails to land is worse than any sequence that lands.",
                ["criteria"] = choices
            }}
        }) };
    }

    private async Task<JsonObject> JudgeNanoJev(JsonObject request)
    {
        using var content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await http.PostAsync($"http://127.0.0.1:{nanoJevPort}/api/evaluate", content).ConfigureAwait(false);
        var result = JsonNode.Parse(await response.Content.ReadAsStringAsync().ConfigureAwait(false));
        if (!response.IsSuccessStatusCode)
            return new JsonObject { ["error"] = $"nanojev_http_{(int)response.StatusCode}: {result?["error"]}" };
        return new JsonObject
        {
            ["answers"] = result?["states"]?[0]?["answers"]?.DeepClone(),
            ["elapsed_ms"] = (result?["execution"]?["server_evaluation_seconds"]?.GetValue<double>() ?? 0) * 1000
        };
    }

    private bool PrepareForecast(Main game, Player player)
    {
        if (forecast == null)
        {
            if (++forecastDecisions > 12) { Finish(game, "lookahead_replan_limit"); return false; }
            try { forecast = lookahead.Forecast(ModLoader.GetMod("TerraBlind"), player, ledge, previous?.Jump == true); }
            catch (Exception error) { Finish(game, error.GetBaseException().Message); }
            return false;
        }
        if (!forecast.IsCompleted) return false;
        try
        {
            plans = forecast.GetAwaiter().GetResult();
            candidates = plans.Where(p => p.Frames.Count > 0)
                .Select(p => (p.Id, p.Description, InputFromKeys(p.Keys[0]))).ToArray();
            if (candidates.Length >= 2) return true;
            Finish(game, "insufficient_forecasts");
        }
        catch (Exception error) { Finish(game, error.GetBaseException().Message); }
        return false;
    }

    private TickInput InputFromKeys(int keys) => new(new TickCursor(CursorSpace.World, goal, ledge.GoalFeetY),
        Left: (keys & 1) != 0, Right: (keys & 2) != 0, Jump: (keys & 4) != 0);

    private void ExecutePlanTick(On_Main.orig_Update original, Main game, Player player, string choice, double waitMs, JsonNode modelMs)
    {
        var expected = plan.Frames[planFrame];
        ApplyDecisionTick(original, game, player, InputFromKeys(plan.Keys[planFrame]), choice, waitMs, modelMs, expected);
        float error = Vector2.Distance(player.position, new Vector2(JumpLookahead.X(expected), JumpLookahead.Y(expected)));
        if (++planFrame >= plan.Frames.Count || error > 2)
            plan = null;
    }

    private void ApplyDecisionTick(On_Main.orig_Update original, Main game, Player player, TickInput input,
        string choice, double waitMs, JsonNode modelMs, JsonNode expected = null)
    {
        uint before = Main.GameUpdateCount;
        bool windowFocused = game.IsActive;
        var position = player.Center;
        bool extraWasActive = player.GetJumpState(ExtraJump.CloudInABottle).Active;
        int platformsBefore = player.inventory[PlatformSlot - 1].stack;
        Step(original, game, input);
        bool extraStarted = !extraWasActive && player.GetJumpState(ExtraJump.CloudInABottle).Active;
        if (!windowFocused) backgroundFrames++;
        if (extraStarted) extraJumps++;
        Point? placedPlatform = null;
        if (scenario == "platform" && input.UseItem && player.inventory[PlatformSlot - 1].stack < platformsBefore)
        {
            var target = new Point((int)(input.Cursor.X / 16), (int)(input.Cursor.Y / 16));
            var tile = Main.tile[target.X, target.Y];
            if (tile.HasUnactuatedTile && tile.TileType == TileID.Platforms)
            {
                placedPlatform = target;
                placedPlatforms.Add(target);
            }
        }
        bool onPlatform = player.velocity.Y == 0 && placedPlatforms.Any(
            s => Math.Abs(player.Bottom.Y - s.Y * 16) <= 2 &&
                player.position.X < (s.X + 1) * 16 && player.position.X + player.width > s.X * 16);
        rodePlatform |= onPlatform;
        var row = new
        {
            frame = ++frame, observedTick, tickBefore = before, tickAfter = Main.GameUpdateCount, windowFocused,
            waitMs, modelMs, choice, input,
            predictedPositionError = expected == null ? (float?)null :
                Vector2.Distance(player.position, new Vector2(JumpLookahead.X(expected), JumpLookahead.Y(expected))),
            extraStarted, onPlatform, placedPlatform, platformsBefore, platformsAfter = player.inventory[PlatformSlot - 1].stack,
            xBefore = position.X, yBefore = position.Y, xAfter = player.Center.X, yAfter = player.Center.Y
        };
        File.AppendAllText(Path.Combine(root, "frames.jsonl"), JsonSerializer.Serialize(row, Json) + "\n");
        if (before != observedTick || Main.GameUpdateCount - before != 1)
            Finish(game, "unexpected_game_tick");
    }

    private void Step(On_Main.orig_Update original, Main game, TickInput input)
    {
        current = input;
        simulationTime += TickDuration;
        UpdateClient(original, game, new GameTime(simulationTime, TickDuration));
        previous = current;
        current = null;
    }

    private void ResetAtLedge(Player player)
    {
        player.Bottom = new Vector2(ledge.StartX, ledge.StartFeetY);
        player.velocity = Vector2.Zero;
        player.fallStart = ledge.LowerY;
        player.jump = 0;
        player.releaseJump = true;
        previous = null;
    }

    private void StartSite(Player player)
    {
        ledge = ledges[siteIndex];
        ResetAtLedge(player);
        goal = ledge.GoalX;
        startX = ledge.StartX;
        baselineMinFeet = ledge.StartFeetY;
        baselineTicks = 0;
    }

    private void Baseline(On_Main.orig_Update original, Main game, Player player)
    {
        TickCursor cursor = new(CursorSpace.World, goal, ledge.GoalFeetY);
        Step(original, game, new TickInput(cursor, Right: true, Jump: true));
        baselineMinFeet = Math.Min(baselineMinFeet, player.Bottom.Y);
        if (++baselineTicks != 56) return;
        File.AppendAllText(Path.Combine(root, "baselines.jsonl"),
            JsonSerializer.Serialize(new { ledge, minFeetY = baselineMinFeet, endX = player.Center.X }, Json) + "\n");
        if (baselineMinFeet <= ledge.GoalFeetY)
        {
            if (++siteIndex < ledges.Length) StartSite(player);
            else Finish(game, "ordinary_jump_can_reach_ledge_height");
            return;
        }
        ResetAtLedge(player);
        File.WriteAllText(Path.Combine(root, "site.json"), JsonSerializer.Serialize(
            new { scenario, world = Main.worldName, ledge, terrain = Terrain(player) }, Json));
        if (scenario == "double-jump")
            player.armor[3].SetDefaults(ItemID.CloudinaBottle);
        else
        {
            player.inventory[PlatformSlot - 1].SetDefaults(ItemID.WoodPlatform);
            player.inventory[PlatformSlot - 1].stack = 12;
        }
        Step(original, game, new TickInput(cursor));
        previous = null;
    }

    private (string, string, TickInput)[] Candidates(Player player)
    {
        var cursor = new TickCursor(CursorSpace.World, goal, ledge?.GoalFeetY ?? player.Center.Y);
        var options = new List<(string, string, TickInput)>
        {
            ("release", "Release all keys", new TickInput(cursor)),
            ("left", "Hold Left", new TickInput(cursor, Left: true)),
            ("right", "Hold Right", new TickInput(cursor, Right: true)),
            ("jump", "Hold Jump", new TickInput(cursor, Jump: true)),
            ("right_jump", "Hold Right and Jump together", new TickInput(cursor, Right: true, Jump: true)),
            ("left_jump", "Hold Left and Jump together", new TickInput(cursor, Left: true, Jump: true))
        };
        if (scenario == "platform")
        {
            if (player.selectedItem != PlatformSlot - 1)
                options.Add(("select_platform", "Press hotbar slot 4 to select wooden platforms", new TickInput(cursor, Hotbar: PlatformSlot)));
            else
                foreach (var s in ledge.PlatformSites(player).Where(s => !s.Placed && s.InReach))
                {
                    var aim = new TickCursor(CursorSpace.World, s.X * 16 + 8, s.Y * 16 + 8);
                    options.Add(($"place_{s.X}_{s.Y}", $"Aim at tile ({s.X}, {s.Y}) and press Use Item",
                        new TickInput(aim, UseItem: true)));
                }
        }
        return options.ToArray();
    }

    private JsonObject Request(Player player)
    {
        var state = JsonSerializer.SerializeToNode(new
        {
            player = new { x = player.Center.X, feetY = player.Bottom.Y, vx = player.velocity.X,
                vy = player.velocity.Y, grounded = player.velocity.Y == 0f, width = player.width, height = player.height,
                jumpHoldTicks = player.jump, jumpReleased = player.releaseJump,
                cloudAvailable = player.GetJumpState(ExtraJump.CloudInABottle).Available,
                cloudActive = player.GetJumpState(ExtraJump.CloudInABottle).Active },
            goal = new { x = goal, feetY = ledge?.GoalFeetY }, terrain = Terrain(player),
            ledge, ordinaryJumpRisePixels = ledge == null ? (float?)null : ledge.StartFeetY - baselineMinFeet,
            hotbar = player.inventory.Take(10).Select((item, index) => new { slot = index + 1, item = item.Name, item.stack }),
            selectedSlot = player.selectedItem + 1, platformSites = scenario == "platform"
                ? ledge.PlatformSites(player).Select(s => new { s.X, s.Y, s.InReach, s.Placed, topPixels = s.Y * 16 }) : null,
            previousInput = previous, frame,
            forecasts = lookahead == null ? null : plans.Select(p => new { p.Id, p.Description, p.Facts })
        }, Json);
        var options = new JsonObject();
        foreach (var option in candidates) options[option.Id] = option.Description;
        return new JsonObject
        {
            ["state"] = state,
            ["questions"] = new JsonObject
            {
                ["input"] = new JsonObject
                {
                    ["type"] = "choice",
                    ["instructions"] = lookahead != null
                        ? "Choose the simulated input sequence that lands the player on the goal ledge. Each forecast comes from Terraria running that sequence from the current state; goal_landing_frame gives the first actual simulated landing on the goal, or null if it did not land there. The live player will apply one tick at a time while its position matches the forecast. When several paths land on the goal, use the earliest landing."
                        : "Choose the next single tick of player inputs to reach the goal. In Terraria, positive X is right and positive Y is down. If goal.feetY is given, land on that ledge surface. Holding Jump extends ascent; releasing then pressing in the air activates an available Cloud in a Bottle jump. A wooden platform can attach to a wall and supports the character from above. Select it by hotbar slot, aim at an empty reachable tile, and press Use Item. The map starts at tile (x,y), one tile is 16 pixels, and rows run downward. '.' is open, '#' solid, '/' half block or slope, '-' platform, '~' liquid. Each option lasts one tick.",
                    ["criteria"] = options
                }
            }
        };
    }

    private static object Terrain(Player player)
    {
        int x = (int)(player.Center.X / 16) - 4;
        int y = (int)(player.Bottom.Y / 16) - 11;
        var rows = Enumerable.Range(y, 15).Select(ty =>
            new string(Enumerable.Range(x, 17).Select(tx => Cell(tx, ty)).ToArray())).ToArray();
        return new { x, y, rows };
    }

    private static char Cell(int x, int y)
    {
        if (!WorldGen.InWorld(x, y, 0)) return '#';
        Tile tile = Main.tile[x, y];
        if (tile.HasUnactuatedTile)
        {
            if (Main.tileSolidTop[tile.TileType]) return '-';
            if (Main.tileSolid[tile.TileType]) return tile.IsHalfBlock || (int)tile.Slope != 0 ? '/' : '#';
        }
        return tile.LiquidAmount > 0 ? '~' : '.';
    }

    private void Finish(Main game, string result)
    {
        finished = true;
        var summary = new { world = Main.worldName, scenario, result, frames = frame, startX,
            endX = Main.LocalPlayer.Center.X, endFeetY = Main.LocalPlayer.Bottom.Y, goalX = goal, ledge,
            ordinaryJumpRisePixels = ledge == null ? (float?)null : ledge.StartFeetY - baselineMinFeet,
            extraJumps, placedPlatforms = placedPlatforms.Count, rodePlatform, shine = Main.LocalPlayer.HasBuff(BuffID.Shine),
            forecastDecisions, backgroundFrames, decisionProvider = nanoJevPort == 0 ? "typesafe" : "nanojev" };
        File.WriteAllText(Path.Combine(root, "jev-tick.json"), JsonSerializer.Serialize(summary, Json));
        Console.WriteLine("INPUT_LAB_JEV_TICK " + JsonSerializer.Serialize(summary, Json));
        game.Exit();
    }
}
