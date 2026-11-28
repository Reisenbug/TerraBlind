using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerrariaInputLab;

public sealed class InputLab : Mod { }

public sealed class InputLabPlayer : ModPlayer
{
    private record Input(bool Left, bool Right, bool Up, bool Down, bool Jump,
        bool UseItem, bool Interact, bool Grapple, int? Hotbar, float? X, float? Y, bool? SmartCursor);
    private record Segment(int Ticks, Input Input);
    private record Request(string Id, Segment[] Segments);
    private record State(float X, float Y, float Vx, float Vy, int Life, bool Dead,
        int Hotbar, int ItemAnimation, int ItemTime, int[][] Inventory);
    private readonly record struct Cell(bool Active, int Type, int FrameX, int FrameY, int Slope,
        bool HalfBlock, bool Actuated, int Wall, int Liquid, int LiquidType);
    private record View(int X, int Y, Cell[][] Rows);
    private record Frame(ulong Tick, Input Input, State Before, State After, View View,
        int TargetX, int TargetY, object[] Changes);

    private string? root;
    private StreamWriter? recording;
    private Request? request;
    private int segmentIndex;
    private int remaining;
    private Input? applied;
    private State? before;
    private View? view;
    private State? requestStart;
    private readonly List<object> requestChanges = new();

    public void Begin()
    {
        root = Environment.GetEnvironmentVariable("TB_INPUT_LAB");
        if (string.IsNullOrWhiteSpace(root) || Main.netMode != NetmodeID.SinglePlayer)
        {
            root = null;
            return;
        }
        Directory.CreateDirectory(root);
        Directory.CreateDirectory(Path.Combine(root, "demonstrations"));
        Persist("observation.json", new { tick = Main.GameUpdateCount, state = Snapshot(), terrain = Terrain() });
    }

    public void End()
    {
        recording?.Dispose();
        recording = null;
        request = null;
        root = null;
        applied = null;
        before = null;
        view = null;
        requestStart = null;
        requestChanges.Clear();
    }

    public override void OnEnterWorld() => Begin();

    public override void SetControls()
    {
        if (root == null || Player.whoAmI != Main.myPlayer)
            return;

        bool record = File.Exists(Path.Combine(root, "record-human"));
        if (record && recording == null)
        {
            var name = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl";
            recording = File.CreateText(Path.Combine(root, "demonstrations", name));
            recording.AutoFlush = true;
        }
        else if (!record && recording != null)
        {
            recording.Dispose();
            recording = null;
        }

        if (record && request != null)
        {
            Persist("result.json", new { request.Id, status = "interrupted_by_human_recording" });
            request = null;
        }
        if (!record && request == null)
            ReadRequest();
        if (!record && request == null)
            return;

        before = Snapshot();
        view = Terrain();
        if (request != null)
        {
            requestStart ??= before;
            Apply(request.Segments[segmentIndex].Input);
        }
        applied = new(Player.controlLeft, Player.controlRight, Player.controlUp, Player.controlDown,
            Player.controlJump, Player.controlUseItem, Player.controlUseTile, Player.controlHook,
            Player.selectedItem, Main.MouseWorld.X, Main.MouseWorld.Y, Main.SmartCursorWanted_Mouse);
    }

    public override void PostUpdate()
    {
        if (root == null || Player.whoAmI != Main.myPlayer)
            return;

        if (applied != null && before != null && view != null)
        {
            var after = Snapshot();
            var final = Terrain(view.X, view.Y);
            var changes = (from y in Enumerable.Range(0, view.Rows.Length)
                           from x in Enumerable.Range(0, view.Rows[y].Length)
                           where view.Rows[y][x] != final.Rows[y][x]
                           select (object)new { x = view.X + x, y = view.Y + y, before = view.Rows[y][x], after = final.Rows[y][x] })
                .ToArray();
            var frame = new Frame(Main.GameUpdateCount, applied, before, after, view,
                Player.tileTargetX, Player.tileTargetY, changes);
            recording?.WriteLine(JsonSerializer.Serialize(frame));
            if (request != null && changes.Length > 0)
                requestChanges.Add(new { frame.Tick, changes });
            if (request != null && --remaining == 0)
            {
                segmentIndex++;
                if (segmentIndex == request.Segments.Length)
                {
                    Persist("result.json", new { request.Id, status = "finished", start = requestStart,
                        lastFrame = frame, changesByTick = requestChanges, terrain = Terrain() });
                    request = null;
                }
                else
                    remaining = request.Segments[segmentIndex].Ticks;
            }
        }

        applied = null;
        if (request == null && Main.GameUpdateCount % 15 == 0)
            Persist("observation.json", new { tick = Main.GameUpdateCount, state = Snapshot(), terrain = Terrain() });
    }

    private void ReadRequest()
    {
        string path = Path.Combine(root!, "input.json");
        if (!File.Exists(path))
            return;
        string json = File.ReadAllText(path);
        File.Delete(path);
        try
        {
            var value = JsonSerializer.Deserialize<Request>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });
            if (value == null || string.IsNullOrWhiteSpace(value.Id) ||
                value.Segments is not { Length: > 0 and <= 32 } ||
                value.Segments.Any(s => s?.Input == null || s.Ticks is < 1 or > 120 ||
                    s.Input.Hotbar is < 0 or > 9 || s.Input.X.HasValue != s.Input.Y.HasValue ||
                    (s.Input.X is float x && (!float.IsFinite(x) || x < 0 || x >= Main.maxTilesX * 16)) ||
                    (s.Input.Y is float y && (!float.IsFinite(y) || y < 0 || y >= Main.maxTilesY * 16))))
            {
                Persist("result.json", new { id = value?.Id, status = "invalid_input" });
                return;
            }
            request = value;
            segmentIndex = 0;
            remaining = value.Segments[0].Ticks;
            requestStart = null;
            requestChanges.Clear();
        }
        catch (JsonException)
        {
            Persist("result.json", new { status = "invalid_json" });
        }
    }

    private void Apply(Input input)
    {
        Player.controlLeft = input.Left;
        Player.controlRight = input.Right;
        Player.controlUp = input.Up;
        Player.controlDown = input.Down;
        Player.controlJump = input.Jump;
        Player.controlUseItem = input.UseItem;
        Player.controlUseTile = input.Interact;
        Player.controlHook = input.Grapple;
        if (input.Hotbar is int slot)
            Player.selectedItem = slot;
        if (input.SmartCursor is bool smartCursor)
            Main.SmartCursorWanted_Mouse = smartCursor;
        if (input.X is float x && input.Y is float y)
        {
            Main.mouseX = (int)(x - Main.screenPosition.X);
            Main.mouseY = (int)(y - Main.screenPosition.Y);
            Player.tileTargetX = (int)(x / 16);
            Player.tileTargetY = (int)(y / 16);
        }
    }

    private State Snapshot() => new(Player.position.X, Player.position.Y, Player.velocity.X,
        Player.velocity.Y, Player.statLife, Player.dead, Player.selectedItem, Player.itemAnimation,
        Player.itemTime, Player.inventory.Select(item => new[] { item.type, item.stack, (int)item.prefix }).ToArray());

    private View Terrain() => Terrain((int)(Player.Center.X / 16) - 12, (int)(Player.Center.Y / 16) - 8);

    private static View Terrain(int x, int y) => new(x, y,
        Enumerable.Range(y, 17).Select(ty => Enumerable.Range(x, 25).Select(tx =>
        {
            if (!WorldGen.InWorld(tx, ty, 0))
                return new Cell(true, -1, 0, 0, 0, false, false, 0, 0, 0);
            Tile tile = Main.tile[tx, ty];
            return new Cell(tile.HasTile, tile.TileType, tile.TileFrameX, tile.TileFrameY,
                (int)tile.Slope, tile.IsHalfBlock, tile.IsActuated, tile.WallType,
                tile.LiquidAmount, tile.LiquidType);
        }).ToArray()).ToArray());

    private void Persist(string name, object value)
    {
        string path = Path.Combine(root!, name);
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(value));
        File.Move(path + ".tmp", path, true);
    }
}

public sealed class InputLabWorld : ModSystem
{
    public override void OnWorldUnload()
    {
        if (!Main.dedServ && Main.myPlayer < Main.maxPlayers)
            Main.LocalPlayer.GetModPlayer<InputLabPlayer>().End();
    }
}
