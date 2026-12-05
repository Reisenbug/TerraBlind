using System;
using System.IO;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;
using Terraria.IO;
using Terraria.ModLoader;

namespace InputLabProbe;

public sealed class Probe : ModSystem
{
    bool opened;
    int tick, baseX, floor;
    Vector2 humanStart, botStart;
    string root;
    object moveResult;
    readonly bool[] placement = new bool[4];
    bool policyCheck;
    int run;

    public override void Load()
    {
        root = Environment.GetEnvironmentVariable("TB_INPUT_LAB");
        policyCheck = Terraria.Program.LaunchParameters.ContainsKey("-inputlabpolicy");
        if (!string.IsNullOrEmpty(root) && (policyCheck || Terraria.Program.LaunchParameters.ContainsKey("-inputlabprobe")))
            On_Main.Update += OpenWorld;
    }

    public override void Unload() => On_Main.Update -= OpenWorld;

    void OpenWorld(On_Main.orig_Update original, Main game, GameTime time)
    {
        original(game, time);
        if (opened || Main.menuMode != 0) return;
        opened = true;
        WorldGen.clearWorld();
        WorldFile.GetAllMetadata(Path.Combine(Main.SavePath, "Worlds", "Checks.wld"), false).SetAsActive();
        Player.LoadPlayer(PlayerFileData.CreateAndSave(new Player { name = "Lab teacher" }).Path, false).SetAsActive();
        WorldGen.playWorld();
    }

    public override void PostUpdateEverything()
    {
        if (!opened || Main.gameMenu || TerraBlind.HostedBot.Player is not { } bot) return;
        var human = Main.LocalPlayer;
        foreach (var npc in Main.npc) if (npc.active) npc.active = false;
        if (policyCheck)
        {
            RunPolicyCheck(human, bot);
            return;
        }
        if (++tick == 1)
        {
            Main.autoPause = false;
            baseX = Main.spawnTileX - 22;
            floor = Main.spawnTileY + 4;
            for (int x = baseX; x < baseX + 45; x++)
                for (int y = floor - 11; y <= floor; y++)
                {
                    var tile = Main.tile[x, y];
                    tile.ClearEverything();
                    if (y == floor || y == floor - 11 || x == baseX || x == baseX + 44
                        || x == baseX + 22 && y < floor - 3)
                    {
                        tile.HasTile = true;
                        tile.TileType = TileID.Stone;
                    }
                }
            foreach (int x in new[] { baseX + 12, baseX + 33 })
                for (int y = floor - 10; y <= floor - 9; y++)
                {
                    var tile = Main.tile[x, y];
                    tile.HasTile = true;
                    tile.TileType = TileID.Stone;
                }
            for (int a = 0; a < 2; a++)
                for (int b = 0; b < 3; b++)
                {
                    int x = baseX + (a == 0 ? 13 + b : 32 - b);
                    for (int y = floor - 1; y >= floor - b - 1; y--)
                    {
                        var tile = Main.tile[x, y];
                        tile.HasTile = true;
                        tile.TileType = TileID.Stone;
                    }
                }

            human.position = new Vector2((baseX + 37) * 16, floor * 16 - human.height);
            bot.position = new Vector2((baseX + 6) * 16, floor * 16 - bot.height);
            human.velocity = bot.velocity = Vector2.Zero;
            bot.inventory[3].SetDefaults(ItemID.Wood);
            bot.inventory[3].stack = 99;
            File.WriteAllText(Path.Combine(root, "record-human"), "");
        }
        if (tick == 30)
        {
            humanStart = human.position;
            botStart = bot.position;
            var request = new { id = "probe", segments = new object[] {
                new { ticks = 11, input = new { right = true } },
                new { ticks = 16, input = new { } },
                new { ticks = 3, input = new { hotbar = 3, x = (baseX + 10) * 16 + 8,
                    y = (floor - 1) * 16 + 8, useItem = true } },
                new { ticks = 16, input = new { } }
            }};
            Send(request);
        }
        if (tick == 100)
        {
            int x = baseX + 10, y = floor - 1;
            var tile = Main.tile[x,y];
            moveResult = new { bot = bot.whoAmI, human = human.whoAmI,
                botDx = bot.position.X - botStart.X, humanDx = human.position.X - humanStart.X,
                wood = bot.inventory[3].stack, placed = tile.HasTile && tile.TileType == TileID.WoodBlock,
                tileX = x, tileY = y };
            tile.ClearEverything();
        }
        if (tick >= 110 && tick < 310)
        {
            int phase = (tick - 110) / 50;
            int frame = (tick - 110) % 50;
            int targetX = baseX + (phase < 2 ? 12 : 33), targetY = floor - 8;
            bool high = phase % 2 == 1;
            if (frame == 0)
            {
                int standX = high ? baseX + (phase == 1 ? 15 : 30) : targetX;
                bot.position = new Vector2(standX * 16 - 2, (floor - (high ? 3 : 0)) * 16 - bot.height);
                bot.velocity = Vector2.Zero;
            }
            if (frame == 8)
                Send(new { id = "slope-" + phase, segments = new object[] {
                    new { ticks = 6, input = new { hotbar = 3, x = targetX * 16 + 8, y = targetY * 16 + 8, useItem = true } },
                    new { ticks = 16, input = new { } }
                }});
            if (frame == 45)
            {
                var tile = Main.tile[targetX, targetY];
                placement[phase] = tile.HasTile && tile.TileType == TileID.WoodBlock;
                tile.ClearEverything();
            }
        }
        if (tick == 310)
        {
            var result = new { move = moveResult, rightGround = placement[0], rightHigh = placement[1],
                leftGround = placement[2], leftHigh = placement[3],
                targetRight = new[] { baseX + 12, floor - 8 }, targetLeft = new[] { baseX + 33, floor - 8 },
                startRight = new[] { baseX + 12, floor }, startLeft = new[] { baseX + 33, floor } };
            string json = JsonSerializer.Serialize(result);
            File.WriteAllText(Path.Combine(root, "probe.json"), json);
            Console.WriteLine("INPUT_LAB_FIXTURE " + json);
            File.Delete(Path.Combine(root, "record-human"));
            Main.spawnTileX = baseX + 8;
            Main.spawnTileY = floor;
            Main.worldName = "Input Lab - mirrored slopes";
            WorldFile.SaveWorld();
            Main.instance.Exit();
        }
    }

    void RunPolicyCheck(Player human, Player bot)
    {
        string resultPath = Path.Combine(root, "result.json");
        if (run > 0 && File.Exists(resultPath))
        {
            using var receipt = JsonDocument.Parse(File.ReadAllText(resultPath));
            if (receipt.RootElement.GetProperty("Id").GetString() != "policy-" + run) return;
            File.Copy(resultPath, Path.Combine(root, $"policy-{run}.json"), true);
            Console.WriteLine($"INPUT_LAB_POLICY_RECEIPT run={run} end={bot.position}");
            File.Delete(resultPath);
            if (run == 2)
            {
                Main.instance.Exit();
                return;
            }
            tick = 0;
        }
        if (++tick == 1)
        {
            Main.autoPause = false;
            baseX = Main.spawnTileX - 22;
            floor = Main.spawnTileY + 4;
            for (int x = baseX; x <= baseX + 44; x++)
                for (int y = floor - 10; y <= floor; y++)
                {
                    var tile = Main.tile[x, y];
                    tile.ClearEverything();
                    if (y != floor && y != floor - 10 && x != baseX && x != baseX + 44 &&
                        (x != baseX + (run == 0 ? 12 : 18) || y != floor - 1)) continue;
                    tile.HasTile = true;
                    tile.TileType = TileID.Stone;
                }
            bot.position = new Vector2((baseX + 5) * 16, floor * 16 - bot.height);
            human.position = new Vector2((baseX + 41) * 16, floor * 16 - human.height);
            human.velocity = bot.velocity = Vector2.Zero;
        }
        if (tick < 25 || !File.Exists(Path.Combine(root, "policy.js"))) return;
        if (run > 0 && tick > 25) return;

        string code = "const goalX = " + ((baseX + 30) * 16) + ";\n" +
            File.ReadAllText(Path.Combine(root, "policy.js"));
        Send(new { id = "policy-" + ++run, policy = code });
    }

    void Send(object request)
    {
        string path = Path.Combine(root, "input.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(request));
        File.Move(path + ".tmp", path);
    }
}
