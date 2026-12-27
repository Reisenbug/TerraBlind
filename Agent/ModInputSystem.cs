using System;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using Terraria;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class ModInputSystem : ModSystem
{
    delegate void ReadTriggers(Player player, TriggersSet triggers);
    delegate void ReadTriggersHook(ReadTriggers original, Player player, TriggersSet triggers);

    sealed class PressRequest(string key, int frames, int world, CancellationToken token,
        InputFrameCondition when, InputFrameCondition releaseWhen, int waitFrames)
    {
        public readonly string Key = key;
        public readonly int Frames = frames, World = world;
        public readonly CancellationToken Token = token;
        public readonly InputFrameCondition When = when, ReleaseWhen = releaseWhen;
        public readonly ulong WaitDeadline = Main.GameUpdateCount + (ulong)waitFrames;
        public readonly TaskCompletionSource<JsonObject> Done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int Held;
        public ulong PressedTick;
        public ulong LastDispatch = ulong.MaxValue;
        public JsonObject PressedState;
        public BossSkills.Choice CombatChoice;
        public BossMeter Meter;
        public NPC Target;
    }

    static readonly ConditionalWeakTable<Player, PlayerInputState> inputs = new();

    sealed class PlayerInputState
    {
        public PressRequest Pending;
        public JsonObject LastTrial;
        public bool Held;
        public ulong LastDispatch = ulong.MaxValue;
        public readonly TriggersPack Triggers = new();
        public TriggersPack NeutralTriggers;
        public TriggersPack DashTriggers;

        public PlayerInputState() => Triggers.Initialize();
    }

    public override void Load()
    {
        if (Main.dedServ) return;
        MonoModHooks.Add(typeof(PlayerLoader).GetMethod(nameof(PlayerLoader.ProcessTriggers)),
            (ReadTriggersHook)Apply);
        On_Player.ItemCheck_ManageRightClickFeatures += ApplyHostedMouseTwo;
    }

    public override void Unload() => On_Player.ItemCheck_ManageRightClickFeatures -= ApplyHostedMouseTwo;

    public override void OnWorldUnload()
    {
        foreach (var (_, input) in inputs)
            input.Pending?.Done.TrySetResult(new JsonObject { ["error"] = "mod_input_world_unloaded" });
        inputs.Clear();
    }

    internal static JsonObject List(string mod, int offset)
    {
        var keys = PlayerInput.Triggers.Current.KeyStatus.Keys.Where(key => key.Contains('/')
            && (string.IsNullOrEmpty(mod) || key.StartsWith(mod + "/", StringComparison.Ordinal)))
            .OrderBy(key => key, StringComparer.Ordinal).ToArray();
        offset = Math.Max(0, offset);
        var page = keys.Skip(offset).Take(40).ToArray();
        var profile = PlayerInput.CurrentProfile;
        JsonArray AssignedKeys(InputMode mode, string key) =>
            profile != null && profile.InputModes.TryGetValue(mode, out var keys) && keys.KeyStatus.TryGetValue(key, out var assigned)
                ? new JsonArray(assigned.Select(value => (JsonNode)JsonValue.Create(value)).ToArray())
                : new JsonArray();
        var bindings = new JsonArray();
        foreach (string key in page)
        {
            int separator = key.IndexOf('/');
            var label = Language.GetTextValue($"Mods.{key[..separator]}.Keybinds.{key[(separator + 1)..]}.DisplayName");
            if (label.StartsWith("Mods.", StringComparison.Ordinal)) label = key[(separator + 1)..];
            bindings.Add(new JsonObject { ["key"] = key, ["label"] = label,
                ["keyboard"] = AssignedKeys(InputMode.Keyboard, key),
                ["gamepad"] = AssignedKeys(InputMode.XBoxGamepad, key) });
        }
        return new JsonObject { ["keys"] = new JsonArray(page.Select(key => (JsonNode)JsonValue.Create(key)).ToArray()), ["bindings"] = bindings,
            ["offset"] = offset, ["total"] = keys.Length };
    }

    internal static async Task<JsonObject> Press(string key, int frames, CancellationToken token,
        JsonNode when = null, JsonNode releaseWhen = null, int waitFrames = 120)
    {
        if (!InputFrameCondition.TryParse(when, out var pressCondition, out string pressError))
            return new JsonObject { ["error"] = "invalid_input_condition", ["field"] = "when", ["detail"] = pressError };
        if (!InputFrameCondition.TryParse(releaseWhen, out var releaseCondition, out string releaseError))
            return new JsonObject { ["error"] = "invalid_input_condition", ["field"] = "release_when", ["detail"] = releaseError };
        if (waitFrames is < 1 or > 300)
            return new JsonObject { ["error"] = "invalid_wait_frames" };
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            var start = await NativeAgent.OnMain(() =>
            {
                if (frames is < 1 or > 120 || !key.Contains('/') || !PlayerInput.Triggers.Current.KeyStatus.ContainsKey(key))
                    return (Request: (PressRequest)null, Error: "invalid_mod_key");
                if (Manual.On || !AgentNetwork.CanAutomate || Main.gameMenu)
                    return (Request: (PressRequest)null, Error: "mod_input_unavailable");
                var player = Main.LocalPlayer;
                var input = inputs.GetOrCreateValue(player);
                if (input.Pending is { Held: 0 } stale && stale.Token.IsCancellationRequested) input.Pending = null;
                if (input.Pending != null) return (Request: (PressRequest)null, Error: "mod_input_busy");
                var request = new PressRequest(key, frames, Main.worldID, deadline.Token,
                    pressCondition, releaseCondition, waitFrames);
                input.Pending = request;
                return (Request: request, Error: (string)null);
            }, deadline.Token);
            if (start.Error != null) return new JsonObject { ["error"] = start.Error };
            return await start.Request.Done.Task.WaitAsync(deadline.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { return new JsonObject { ["error"] = "mod_input_timeout" }; }
    }

    internal static JsonObject LastTrial(Player player) => inputs.GetOrCreateValue(player).LastTrial;

    internal static bool TryCombatKey(Player player, BossSkills.Choice choice) =>
        TryCombatKey(player, choice.Move.Key, choice.Move.Hold, choice, null, null);

    internal static bool TryMeterKey(Player player, string key, BossMeter meter, NPC target) =>
        TryCombatKey(player, key, 1, null, meter, target);

    static bool TryCombatKey(Player player, string key, int frames, BossSkills.Choice choice, BossMeter meter, NPC target)
    {
        var input = inputs.GetOrCreateValue(player);
        if (input.Pending != null || !AgentNetwork.CanAutomate || frames is < 1 or > 120 ||
            !key.Contains('/') || !PlayerInput.Triggers.Current.KeyStatus.ContainsKey(key)) return false;
        input.Pending = new PressRequest(key, frames, Main.worldID, default, null, null, 1)
            { CombatChoice = choice, Meter = meter, Target = target };
        return true;
    }

    internal static bool PressDash(Player player, string key, int direction)
    {
        if (!HostedBot.IsHosted(player) || HostedBot.IsPiloted(player) || player != Main.LocalPlayer) return false;
        var input = inputs.GetOrCreateValue(player);
        if (input.Pending != null) return false;
        if (input.DashTriggers == null)
        {
            input.DashTriggers = new TriggersPack();
            input.DashTriggers.Initialize();
        }
        var dash = input.DashTriggers;
        dash.Old.Reset();
        dash.Current.Reset();
        if (!dash.Current.KeyStatus.ContainsKey(key)) return false;
        dash.Current.KeyStatus[key] = true;
        dash.Current.Left = direction < 0;
        dash.Current.Right = direction > 0;
        dash.Update();
        PlayerInput.Triggers = dash;
        return true;
    }

    internal static void CompleteHostedInputFrame(Player player)
    {
        var input = inputs.GetOrCreateValue(player);
        if (input.LastDispatch == Main.GameUpdateCount) return;
        if (ReferenceEquals(PlayerInput.Triggers, input.DashTriggers))
        {
            Dispatch(player, input.DashTriggers);
            return;
        }
        if (input.NeutralTriggers == null)
        {
            input.NeutralTriggers = new TriggersPack();
            input.NeutralTriggers.Initialize();
        }
        Dispatch(player, input.NeutralTriggers);
    }

    static void ApplyHostedMouseTwo(On_Player.orig_ItemCheck_ManageRightClickFeatures original, Player player)
    {
        if (player != Main.LocalPlayer || !HostedBot.IsHosted(player))
        {
            original(player);
            return;
        }

        var input = inputs.GetOrCreateValue(player);
        if (Main.hasFocus && PlayerInput.Triggers.Current.MouseRight)
        {
            input.Held = false;
            original(player);
            return;
        }

        bool wasHeld = input.Held;
        bool held = player.controlUseTile && !player.dead && !Manual.On && AgentNetwork.CanAutomate;
        input.Held = held;
        if (!held && !wasHeld)
        {
            original(player);
            return;
        }

        var triggers = input.Triggers;
        triggers.Current.Reset();
        triggers.Old.Reset();
        foreach (var (key, bindings) in PlayerInput.CurrentProfile.InputModes[InputMode.Keyboard].KeyStatus)
        {
            if (!key.Contains('/') || !bindings.Contains("Mouse2") || !triggers.Current.KeyStatus.ContainsKey(key)) continue;
            triggers.Current.KeyStatus[key] = held;
            triggers.Old.KeyStatus[key] = wasHeld;
        }
        triggers.Current.MouseRight = held;
        triggers.Old.MouseRight = wasHeld;
        triggers.Update();

        bool release = Main.mouseRightRelease;
        Main.mouseRightRelease = !wasHeld;
        try
        {
            Dispatch(player, triggers);
            original(player);
        }
        finally { Main.mouseRightRelease = release; }
    }

    static void Dispatch(Player player, TriggersPack triggers)
    {
        var previous = PlayerInput.Triggers;
        PlayerInput.Triggers = triggers;
        try { PlayerLoader.ProcessTriggers(player, triggers.Current); }
        finally { PlayerInput.Triggers = previous; }
    }

    static void Apply(ReadTriggers original, Player player, TriggersSet triggers)
    {
        if (player != Main.LocalPlayer) { original(player, triggers); return; }
        bool hosted = HostedBot.IsHosted(player);
        if (!inputs.TryGetValue(player, out var input))
        {
            if (Main.hasFocus || !hosted) { original(player, triggers); return; }
            input = inputs.GetOrCreateValue(player);
        }
        if (!Main.hasFocus && hosted) input.LastDispatch = Main.GameUpdateCount;
        var request = input.Pending;
        if (request == null
            || request.LastDispatch == Main.GameUpdateCount) { original(player, triggers); return; }
        request.LastDispatch = Main.GameUpdateCount;
        string key = request.Key;
        var pack = PlayerInput.Triggers;
        var current = triggers.KeyStatus;
        var old = pack.Old.KeyStatus;
        var pressed = pack.JustPressed.KeyStatus;
        var released = pack.JustReleased.KeyStatus;
        if (!current.TryGetValue(key, out bool physical) || !old.ContainsKey(key) || !pressed.ContainsKey(key) || !released.ContainsKey(key))
        {
            input.Pending = null;
            request.Done.TrySetResult(new JsonObject { ["error"] = "mod_input_binding_removed" });
            original(player, triggers);
            return;
        }
        bool aborted = request.Token.IsCancellationRequested || Manual.On || player.dead
            || request.World != Main.worldID || !AgentNetwork.CanAutomate
            || request.Meter != null && request.Held == 0 && (physical || old[key]
                || Main.GameUpdateCount > request.WaitDeadline || !request.Meter.Ready(player, request.Target))
            || request.CombatChoice is { } choice && (!AgentPermissions.CanDodge(delegated: choice.Daily)
                || !choice.Daily && !Dodge.Fighting || choice.Target >= 0 && !Main.npc[choice.Target].active
                || !BossSkills.Valid(player, choice, choice.Target));
        bool heldBefore = request.Held > 0;
        if (!aborted && !heldBefore && request.When?.FirstUnmet(player) is { } unmet)
        {
            if (Main.GameUpdateCount >= request.WaitDeadline)
            {
                input.Pending = null;
                request.Done.TrySetResult(new JsonObject { ["error"] = "mod_input_condition_timeout",
                    ["unmet"] = unmet, ["observed"] = InputState(player) });
            }
            original(player, triggers);
            return;
        }
        bool releaseMatched = !aborted && heldBefore && request.ReleaseWhen is { } release
            && release.FirstUnmet(player) == null;
        bool hold = !aborted && !releaseMatched && request.Held < request.Frames;
        if (hold && !heldBefore && request.When != null) request.PressedState = InputState(player);
        bool physicalOld = old[key], physicalPress = pressed[key], physicalRelease = released[key];
        try
        {
            current[key] = physical || hold;
            old[key] = physicalOld || heldBefore;
            pressed[key] = current[key] && !old[key];
            released[key] = !current[key] && old[key];
            original(player, triggers);
        }
        finally
        {
            current[key] = physical; old[key] = physicalOld;
            pressed[key] = physicalPress; released[key] = physicalRelease;
        }
        if (hold)
        {
            if (request.Held == 0) request.PressedTick = Main.GameUpdateCount;
            request.Held++;
            request.Meter?.Pressed(player, request.Target);
            return;
        }
        input.Pending = null;
        if (request.Meter != null) return;
        var receipt = new JsonObject { ["ok"] = !aborted, ["key"] = key, ["frames"] = request.Held,
            ["dispatch_started_tick"] = request.Held > 0 ? JsonValue.Create(request.PressedTick) : null,
            ["dispatch_ended_tick"] = Main.GameUpdateCount,
            ["outcome"] = aborted ? "interrupted" : "dispatched" };
        if (request.PressedState != null) receipt["press_state"] = request.PressedState;
        if (request.ReleaseWhen != null)
        {
            receipt["release_condition_met"] = releaseMatched;
            receipt["release_state"] = InputState(player);
        }
        if (!aborted && request.CombatChoice == null && request.Held > 0)
        {
            receipt["observation_id"] = Guid.NewGuid().ToString("N");
            receipt["equipment"] = BossSkills.Equipment(player);
            input.LastTrial = receipt.DeepClone().AsObject();
        }
        request.Done.TrySetResult(receipt);
    }

    static JsonObject InputState(Player player) => new()
    {
        ["tick"] = Main.GameUpdateCount, ["x"] = player.position.X, ["feet_y"] = player.Bottom.Y,
        ["vx"] = player.velocity.X, ["vy"] = player.velocity.Y, ["jump_speed_boost"] = player.jumpSpeedBoost
    };
}
