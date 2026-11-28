#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class InputLabPlayer : ModPlayer
{
    private record Input(bool Left, bool Right, bool Up, bool Down, bool Jump,
        bool UseItem, bool Interact, bool Grapple, int? Hotbar, float? X, float? Y, bool? SmartCursor);
    private record Segment(int Ticks, Input Input);
    private record Request(string Id, Segment[] Segments, string? TaskId);
    private record State(float X, float Y, float Vx, float Vy, int Life, bool Dead,
        int Hotbar, int ItemAnimation, int ItemTime, int[][] Inventory, Dictionary<int, string> ItemNames);
    private readonly record struct Cell(bool Active, int Type, int FrameX, int FrameY, int Slope,
        bool HalfBlock, bool Actuated, int Wall, int Liquid, int LiquidType);
    private record View(int X, int Y, Cell[][] Rows);
    private record Frame(ulong Tick, int Actor, Input Input, State Before, State After, View View,
        int TargetX, int TargetY, object[] Changes);

    private string? root;
    private StreamWriter? recording;
    private string? demonstrationPath;
    private Request? request;
    private int segmentIndex;
    private int remaining;
    private Input? applied;
    private State? before;
    private View? view;
    private State? requestStart;
    private readonly List<object> requestChanges = new();

    internal void Begin(string directory)
    {
        root = directory;
        if (Player == InputLabWorld.Bot)
            PublishObservation();
    }

    public void End()
    {
        recording?.Dispose();
        recording = null;
        demonstrationPath = null;
        request = null;
        root = null;
        applied = null;
        before = null;
        view = null;
        requestStart = null;
        requestChanges.Clear();
        previousInteract = false;
    }

    public override void SetControls()
    {
        if (root == null || Player.whoAmI != Main.myPlayer)
            return;
        if (Player == InputLabWorld.Bot)
            return;
        CaptureHuman();
    }

    internal void CaptureHuman()
    {
        if (root == null)
            return;
        bool record = File.Exists(Path.Combine(root, "record-human"));
        if (record && recording == null)
        {
            var name = $"{DateTime.UtcNow:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}.jsonl";
            demonstrationPath = Path.Combine(root, "demonstrations", name);
            recording = File.CreateText(demonstrationPath);
            recording.AutoFlush = true;
        }
        else if (!record && recording != null)
        {
            recording.Dispose();
            recording = null;
        }

        if (recording == null)
            return;
        CaptureBefore();
        CaptureControls();
    }

    internal bool SaveNote(string note)
    {
        if (demonstrationPath == null)
            return false;
        File.WriteAllText(Path.ChangeExtension(demonstrationPath, ".note.txt"), note);
        return true;
    }

    internal string ToggleRecording()
    {
        if (root == null || Player == InputLabWorld.Bot)
            return "Enter an Input Lab world first.";
        string marker = Path.Combine(root, "record-human");
        if (File.Exists(marker))
        {
            File.Delete(marker);
            return "Input Lab recording stopped. Use /labnote to add an explanation.";
        }
        File.WriteAllText(marker, "");
        return "Input Lab recording started. Use /labrecord again to stop.";
    }

    internal void ApplyBotControls()
    {
        if (root == null || Player != InputLabWorld.Bot)
            return;
        if (request?.TaskId is string owner && owner != InputLabWorld.TaskId)
            request = null;
        if (request == null)
            ReadRequest();
        if (request == null)
        {
            previousInteract = false;
            return;
        }
        CaptureBefore();
        requestStart ??= before;
        Apply(request.Segments[segmentIndex].Input);
        CaptureControls();
    }

    private void CaptureBefore()
    {
        before = Snapshot();
        view = Terrain();
    }

    private void CaptureControls()
    {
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
            var frame = new Frame(Main.GameUpdateCount, Player.whoAmI, applied, before, after, view,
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
        if (Player == InputLabWorld.Bot && request == null && Main.GameUpdateCount % 15 == 0)
            PublishObservation();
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
            if (value != null && value.TaskId != InputLabWorld.TaskId)
                return;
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

    private bool previousInteract;

    private void Apply(Input input)
    {
        Player.controlLeft = input.Left;
        Player.controlRight = input.Right;
        Player.controlUp = input.Up;
        Player.controlDown = input.Down;
        Player.controlJump = input.Jump;
        Player.controlUseItem = input.UseItem;
        Player.controlUseTile = input.Interact;
        Main.mouseRightRelease = !previousInteract;
        previousInteract = input.Interact;
        Player.controlHook = input.Grapple;
        if (input.Hotbar is int slot)
            Player.selectedItem = slot;
        Main.SmartCursorWanted_Mouse = input.SmartCursor ?? false;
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
        Player.itemTime, Player.inventory.Select(item => new[] { item.type, item.stack, (int)item.prefix }).ToArray(),
        Player.inventory.Where(item => !item.IsAir).DistinctBy(item => item.type)
            .ToDictionary(item => item.type, item => item.Name));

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

    private void PublishObservation() => Persist("observation.json",
        new { actor = Player.whoAmI, Player.name, tick = Main.GameUpdateCount, state = Snapshot(), terrain = Terrain() });
}

public sealed class InputLabWorld : ModSystem
{
    internal static Player? Bot { get; private set; }
    internal static bool Active => root != null;
    private static Player? human;
    private static string? root;
    internal static string? TaskId { get; private set; }

    internal static string Submit(Player player, string task)
    {
        if (root == null || player != human || Bot is not { active: true, dead: false })
            return "Input Lab needs a live bot in this single-player world.";
        if (!File.Exists(Path.Combine(root, "runner.ready")))
            return "Input Lab task runner is offline. Launch the client with run.py.";
        if (TaskId != null)
            return "Input Lab is already working on a task.";

        string id = Guid.NewGuid().ToString("N");
        string path = Path.Combine(root, "task.json");
        File.WriteAllText(path + ".tmp", JsonSerializer.Serialize(new { id, task }));
        File.Move(path + ".tmp", path, true);
        TaskId = id;
        return "Input Lab task accepted.";
    }

    public override void PostUpdatePlayers()
    {
        if (Active)
        {
            ReadReply();
            return;
        }
        if (Main.netMode != NetmodeID.SinglePlayer || Main.gameMenu)
            return;
        string? directory = Environment.GetEnvironmentVariable("TB_INPUT_LAB");
        if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
            return;
        var player = Main.LocalPlayer;
        if (!player.active || player.dead)
            return;

        Directory.CreateDirectory(Path.Combine(directory, "demonstrations"));
        var bot = HostedBot.Spawn();
        if (bot == null)
            return;
        root = directory;
        human = player;
        Bot = bot;
        human.GetModPlayer<InputLabPlayer>().Begin(directory);
        bot.GetModPlayer<InputLabPlayer>().Begin(directory);
    }

    private static void ReadReply()
    {
        if (TaskId == null)
            return;
        string path = Path.Combine(root!, "reply.json");
        if (!File.Exists(path))
            return;
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        File.Delete(path);
        var reply = document.RootElement;
        if (reply.GetProperty("id").GetString() != TaskId)
            return;
        File.Delete(Path.Combine(root!, "task.json"));
        TaskId = null;
        Main.NewText("[Input Lab] " + reply.GetProperty("message").GetString());
    }

    public override void OnWorldUnload()
    {
        if (root != null && TaskId != null)
            File.Delete(Path.Combine(root, "task.json"));
        TaskId = null;
        human?.GetModPlayer<InputLabPlayer>().End();
        Bot?.GetModPlayer<InputLabPlayer>().End();
        human = Bot = null;
        root = null;
    }
}

public sealed class InputLabCommand : ModCommand
{
    public override CommandType Type => CommandType.Chat;
    public override string Command => "lab";
    public override string Usage => "/lab <task>";
    public override string Description => "Give the Input Lab bot a natural-language task.";

    public override void Action(CommandCaller caller, string input, string[] args)
    {
        string task = string.Join(" ", args).Trim();
        caller.Reply(task.Length == 0 ? Usage : InputLabWorld.Submit(caller.Player, task));
    }
}

public sealed class InputLabRecordCommand : ModCommand
{
    public override CommandType Type => CommandType.Chat;
    public override string Command => "labrecord";
    public override string Usage => "/labrecord";
    public override string Description => "Start or stop recording your Input Lab demonstration.";

    public override void Action(CommandCaller caller, string input, string[] args)
        => caller.Reply(caller.Player.GetModPlayer<InputLabPlayer>().ToggleRecording());
}

public sealed class InputLabNoteCommand : ModCommand
{
    public override CommandType Type => CommandType.Chat;
    public override string Command => "labnote";
    public override string Usage => "/labnote <what the demonstration shows>";
    public override string Description => "Annotate your latest Input Lab demonstration.";

    public override void Action(CommandCaller caller, string input, string[] args)
    {
        string note = string.Join(" ", args).Trim();
        if (note.Length == 0)
            caller.Reply(Usage);
        else if (caller.Player.GetModPlayer<InputLabPlayer>().SaveNote(note))
            caller.Reply("Input Lab demonstration note saved.");
        else
            caller.Reply("Record an Input Lab demonstration first.");
    }
}
