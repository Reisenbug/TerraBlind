using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

internal static partial class NavigationGrapple
{
    static readonly SemaphoreSlim searchSlots = new(Math.Max(1, Environment.ProcessorCount / 2));
    readonly record struct ShotScore(float Cost, int Release);
    sealed record Forecast(Point Origin, Point Goal, int Type, Task<Dictionary<Point, ShotScore>> Work);

    internal sealed class ShotSearch
    {
        readonly Dictionary<Point, ShotScore> scores;
        readonly IReadOnlyDictionary<(int, int), int> field;
        readonly int height;
        readonly Func<bool> progressed;
        readonly Point goal;
        readonly Vector2 origin;
        readonly float speed;
        internal readonly Func<bool> AtGoal;

        internal ShotSearch(Player p, Item hook, int gx, int gy, IReadOnlyDictionary<(int, int), int> field, Func<bool> progressed, Func<bool> atGoal)
        {
            this.field = field;
            this.progressed = progressed;
            height = p.height;
            goal = new Point(gx, gy);
            origin = p.Center;
            speed = PullSpeed(hook.shoot);
            AtGoal = atGoal;
            var forecast = BotState.Forecast;
            if (forecast != null && forecast.Goal == goal && forecast.Type == hook.shoot
                && forecast.Origin == origin.ToTileCoordinates()
                && forecast.Work.IsCompletedSuccessfully)
                scores = forecast.Work.Result;
            DiagLog.Write($"[shot-search] actor={p.whoAmI} ranked={scores?.Count ?? 0}");
        }

        internal float LaunchCost(Vector2 position, int ticks)
        {
            var target = goal.ToVector2() * 16 + new Vector2(8, 16 - height / 2f);
            return Vector2.Distance(position, target) / speed + ticks;
        }

        internal float Score(Point anchor, int flight)
        {
            int route = AnchorRouteCost(anchor, height, field);
            float cost = scores != null && scores.TryGetValue(anchor, out var score) ? score.Cost : flight;
            return route + cost * .5f;
        }

        internal int Release(Point anchor) => scores?.GetValueOrDefault(anchor).Release ?? 0;

        internal bool Progressed => progressed();
    }

    internal static void Prepare(Player player, Vector2 center, int gx, int gy)
    {
        if (player == null || EquippedHook(player) is not { } hook) return;
        var state = BotState;
        var origin = center.ToTileCoordinates();
        var goal = new Point(gx, gy);
        if (state.Forecast is { } last && (!last.Work.IsCompleted ||
            last.Origin == origin && last.Goal == goal && last.Type == hook.shoot)) return;
        float range = JevariaCombat.GameMovement.GrappleState(player, false)["range_pixels"].GetValue<float>();
        if (!(range > 0 && hook.shootSpeed > 0)) return;
        var physics = PhysicsSimulator.Params.FromPlayer(player);
        int radius = (int)Math.Ceiling((range + physics.JumpHeight * physics.JumpSpeed) / 16) + 1;
        int size = 2 * radius + 1;
        var tiles = new byte[size * size];
        int left = origin.X - radius, top = origin.Y - radius;
        for (int y = 0; y < size; y++)
        for (int x = 0; x < size; x++)
        {
            if (!WorldGen.InWorld(left + x, top + y, 2)) continue;
            var tile = Main.tile[left + x, top + y];
            if (tile.HasUnactuatedTile && (Main.tileSolid[tile.TileType] || tile.TileType == TileID.MinecartTrack))
                tiles[y * size + x] = Main.tileSolidTop[tile.TileType] ? (byte)1 : (byte)2;
        }
        float speed = PullSpeed(hook.shoot), shot = hook.shootSpeed;
        int height = player.height;
        var task = WorldNavigationWork.RunAsync(async token =>
        {
            await searchSlots.WaitAsync(token).ConfigureAwait(false);
            try { return SearchShots(center, goal, range, speed, shot, height, physics, left, top, size, tiles, token); }
            finally { searchSlots.Release(); }
        });
        state.Forecast = new Forecast(origin, goal, hook.shoot, task);
    }

    // A coarse ranking only. The main thread replays the live launch, collision and landing before dispatch.
    static Dictionary<Point, ShotScore> SearchShots(Vector2 center, Point goal, float range, float speed,
        float shot, int height, PhysicsSimulator.Params physics, int left, int top, int size, byte[] tiles,
        CancellationToken token)
    {
        var scores = new Dictionary<Point, ShotScore>();
        var target = new Vector2(goal.X * 16 + 8, (goal.Y + 1) * 16 - height / 2f);
        int Tile(Vector2 p)
        {
            int x = (int)(p.X / 16) - left, y = (int)(p.Y / 16) - top;
            return (uint)x < size && (uint)y < size ? tiles[y * size + x] : -1;
        }
        int rays = (int)Math.Ceiling(MathHelper.TwoPi * range / 16);
        foreach (int jump in new[] { 0, physics.JumpHeight / 2 })
        {
            var start = center - new Vector2(0, jump * (physics.JumpSpeed - physics.Gravity));
            for (int i = 0; i < rays; i++)
            {
                token.ThrowIfCancellationRequested();
                float angle = MathHelper.TwoPi * i / rays;
                var ray = new Vector2(MathF.Cos(angle), MathF.Sin(angle));
                for (int t = 1; t <= Math.Ceiling(range / shot); t++)
                {
                    var hit = start + ray * (t * shot);
                    if (Tile(hit) == 0) continue;
                    if (Tile(hit) < 0) break;
                    var anchor = new Point((int)(hit.X / 16), (int)(hit.Y / 16));
                    var pull = anchor.ToVector2() * 16 + new Vector2(8) - start;
                    float distance = pull.Length();
                    if (distance == 0) break;
                    var velocity = pull * (speed / distance);
                    for (int hold = 1; hold <= Math.Ceiling(distance / speed); hold++)
                    {
                        var at = start + velocity * hold;
                        if (Tile(at) == 2) break;
                        var v = velocity;
                        for (int frame = 0; frame <= Math.Ceiling(range / speed); frame++)
                        {
                            int floor = Tile(at + new Vector2(0, height / 2f));
                            if (floor < 0 || Tile(at) == 2) break;
                            if (floor > 0 && v.Y >= 0)
                            {
                                float cost = jump + t + hold + frame + Vector2.Distance(at, target) / physics.MaxRun;
                                if (!scores.TryGetValue(anchor, out var prior) || cost < prior.Cost)
                                    scores[anchor] = new ShotScore(cost, hold);
                                break;
                            }
                            at += v;
                            v.Y = Math.Min(v.Y + physics.Gravity, physics.MaxFall);
                        }
                    }
                    break;
                }
            }
        }
        return scores;
    }
}
