using System;
using System.Text.Json.Nodes;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class NavigationMotionTrace : ModPlayer
{
    const int HistoryFrames = 720;
    const int FramesPerSample = 24;

    readonly record struct InputFrame(uint Tick, Vector2 Start, int Keys);
    readonly record struct MotionFrame(InputFrame Input, Vector2 Position, Vector2 Velocity,
        int Health, int Breath, bool Wet, bool Floating);

    MotionFrame[] frames;
    InputFrame? pending;
    int next, count;

    public override void PreUpdateMovement()
    {
        pending = null;
        if (Player != Main.LocalPlayer || Player != RecedingNav.DisplayActor) return;
        int keys = (Player.controlLeft ? 1 : 0) | (Player.controlRight ? 2 : 0)
            | (Player.controlUp ? 4 : 0) | (Player.controlDown ? 8 : 0)
            | (Player.controlJump ? 16 : 0) | (Player.controlHook ? 32 : 0)
            | (Player.controlUseItem ? 64 : 0) | (Player.controlUseTile ? 128 : 0);
        pending = new InputFrame(Main.GameUpdateCount, Player.position, keys);
    }

    public override void PostUpdate()
    {
        if (pending is not InputFrame input) return;
        pending = null;
        frames ??= new MotionFrame[HistoryFrames];
        frames[next] = new MotionFrame(input, Player.position, Player.velocity,
            Player.statLife, Player.breath, Player.wet, Player.ShouldFloatInWater);
        next = (next + 1) % HistoryFrames;
        count = Math.Min(count + 1, HistoryFrames);
    }

    internal static JsonObject Read(Player player, uint since)
        => player.GetModPlayer<NavigationMotionTrace>().Since(since);

    JsonObject Since(uint since)
    {
        var rows = new JsonArray();
        var keyFrames = new int[8];
        MotionFrame first = default, last = default;
        int sampled = 0;

        void Append()
        {
            if (rows.Count == HistoryFrames / FramesPerSample) rows.RemoveAt(0);
            rows.Add(new JsonArray(first.Input.Tick, last.Input.Tick, first.Input.Start.X, first.Input.Start.Y,
                last.Position.X, last.Position.Y, last.Velocity.X, last.Velocity.Y,
                keyFrames[0], keyFrames[1], keyFrames[2], keyFrames[3], keyFrames[4], keyFrames[5],
                keyFrames[6], keyFrames[7], last.Health, last.Breath, last.Wet, last.Floating));
            Array.Clear(keyFrames);
            sampled = 0;
        }

        for (int i = 0; i < count; i++)
        {
            var frame = frames[(next - count + i + HistoryFrames) % HistoryFrames];
            if (unchecked((int)(frame.Input.Tick - since)) < 0) continue;
            if (sampled > 0 && (sampled == FramesPerSample || frame.Input.Tick - last.Input.Tick > 1)) Append();
            if (sampled == 0) first = frame;
            last = frame;
            for (int key = 0; key < keyFrames.Length; key++) keyFrames[key] += (frame.Input.Keys >> key) & 1;
            sampled++;
        }
        if (sampled > 0) Append();
        if (rows.Count == 0) return null;
        return new JsonObject
        {
            ["columns"] = "start_tick,end_tick,start_x_px,start_y_px,end_x_px,end_y_px,end_vx_px_per_tick,end_vy_px_per_tick,left_ticks,right_ticks,up_ticks,down_ticks,jump_ticks,hook_ticks,use_item_ticks,use_tile_ticks,end_hp,end_breath,end_wet,end_floating",
            ["samples"] = rows
        };
    }
}
