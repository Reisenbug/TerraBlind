using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.IO;
using Terraria.ModLoader;

namespace InputLabProbe;

public sealed class JevTickProbe : ModSystem
{
    private const int FrameLimit = 90;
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

    public override void Load()
    {
        if (!Terraria.Program.LaunchParameters.ContainsKey("-inputlabjev")) return;
        root = Environment.GetEnvironmentVariable("TB_TICK_LAB");
        if (string.IsNullOrEmpty(root)) throw new InvalidOperationException("Set TB_TICK_LAB for -inputlabjev.");
        Directory.CreateDirectory(root);
        http = new HttpClient { Timeout = TimeSpan.FromSeconds(20) };
        On_Main.Update += Update;
    }

    public override void Unload()
    {
        On_Main.Update -= Update;
        http?.Dispose();
    }

    public override void PostUpdateInput() => current?.Apply(previous);

    private void Update(On_Main.orig_Update original, Main game, GameTime time)
    {
        if (finished) return;
        if (Main.gameMenu || !opened || warmup < 8)
        {
            original(game, time);
            if (!opened && Main.menuMode == 0)
            {
                opened = true;
                WorldGen.clearWorld();
                WorldFile.GetAllMetadata(Path.Combine(Main.SavePath, "Worlds", "Checks.wld"), false).SetAsActive();
                Player.LoadPlayer(PlayerFileData.CreateAndSave(new Player { name = "Jev tick lab" }).Path, false).SetAsActive();
                WorldGen.playWorld();
            }
            if (!Main.gameMenu && opened && ++warmup == 8)
            {
                Main.autoPause = false;
                Main.musicVolume = 0f;
                startX = Main.LocalPlayer.Center.X;
                goal = startX + 6 * 16;
                simulationTime = time.TotalGameTime;
            }
            return;
        }

        var player = Main.LocalPlayer;
        if (frame == FrameLimit || player.Center.X >= goal)
        {
            Finish(game, player.Center.X >= goal ? "reached_goal" : "frame_limit");
            return;
        }
        if (pending == null)
        {
            observedTick = Main.GameUpdateCount;
            requestedAt = Stopwatch.GetTimestamp();
            candidates = Candidates(player);
            var request = Request(player);
            pending = Task.Run(() => TerraBlind.ScriptDecision.Judge(http, TerraBlind.JevCombat.Key(), request, CancellationToken.None));
            return;
        }
        if (!pending.IsCompleted) return;
        double waitMs = Stopwatch.GetElapsedTime(requestedAt).TotalMilliseconds;
        JsonObject answer;
        try { answer = pending.GetAwaiter().GetResult(); }
        catch (Exception error) { Finish(game, error.GetBaseException().Message); return; }
        string choice = answer["answers"]?["input"]?["choice"]?.ToString();
        var selected = Array.Find(candidates, option => option.Id == choice);
        if (selected.Input == null)
        {
            Finish(game, answer["error"]?.ToString() ?? "invalid_choice");
            return;
        }

        uint before = Main.GameUpdateCount;
        var position = player.Center;
        current = selected.Input;
        simulationTime += TickDuration;
        original(game, new GameTime(simulationTime, TickDuration));
        previous = current;
        current = null;
        pending = null;
        var row = new
        {
            frame = ++frame, observedTick, tickBefore = before, tickAfter = Main.GameUpdateCount,
            waitMs, modelMs = answer["elapsed_ms"], choice, input = selected.Input,
            xBefore = position.X, yBefore = position.Y, xAfter = player.Center.X, yAfter = player.Center.Y
        };
        File.AppendAllText(Path.Combine(root, "frames.jsonl"), JsonSerializer.Serialize(row, Json) + "\n");
        if (before != observedTick || Main.GameUpdateCount - before != 1)
            Finish(game, "unexpected_game_tick");
    }

    private (string, string, TickInput)[] Candidates(Player player)
    {
        var cursor = new TickCursor(CursorSpace.World, goal, player.Center.Y);
        return new[]
        {
            ("release", "Release all keys", new TickInput(cursor)),
            ("left", "Hold Left", new TickInput(cursor, Left: true)),
            ("right", "Hold Right", new TickInput(cursor, Right: true)),
            ("jump", "Hold Jump", new TickInput(cursor, Jump: true)),
            ("right_jump", "Hold Right and Jump together", new TickInput(cursor, Right: true, Jump: true))
        };
    }

    private JsonObject Request(Player player)
    {
        var state = JsonSerializer.SerializeToNode(new
        {
            player = new { x = player.Center.X, feetY = player.Bottom.Y, vx = player.velocity.X,
                vy = player.velocity.Y, grounded = player.velocity.Y == 0f, width = player.width, height = player.height },
            goalX = goal, terrain = Terrain(player),
            previousInput = previous, frame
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
                    ["instructions"] = "Choose the next single Terraria tick of held keyboard inputs to reach goalX efficiently over natural terrain. Travel on foot where clear and jump to clear obstacles or gaps. Holding Jump continues a jump, while releasing it permits a later new press. The map is 16 pixels per tile, starts at origin tile (x,y), and rows run downward. '.' is open, '#' solid, '/' shaped solid (half-block or slope), '-' platform, '~' liquid. A tick is 1/60 second regardless of response time.",
                    ["criteria"] = options
                }
            }
        };
    }

    private static object Terrain(Player player)
    {
        int x = (int)(player.Center.X / 16) - 4;
        int y = (int)(player.Bottom.Y / 16) - 7;
        var rows = Enumerable.Range(y, 11).Select(ty =>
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
        var summary = new { world = Main.worldName, result, frames = frame, startX, endX = Main.LocalPlayer.Center.X, goalX = goal };
        File.WriteAllText(Path.Combine(root, "jev-tick.json"), JsonSerializer.Serialize(summary, Json));
        Console.WriteLine("INPUT_LAB_JEV_TICK " + JsonSerializer.Serialize(summary, Json));
        game.Exit();
    }
}
