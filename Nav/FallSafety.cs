using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

public static class FallSafety
{
    internal static bool UnstableSupport(float nextLeft,float bottom,int width,float vx,float vy,bool iceSkate)
    {
        bool ice=!iceSkate && vy>7f;
        if (!ice && vy<=2f && Math.Abs(vx)<=2f) return false;
        int row=(int)((bottom+1)/16f);
        float left=nextLeft-vx;
        bool touching=row*16<(int)bottom+1;
        if (!ice && !touching) return false;
        for (int x=(int)(nextLeft/16f);x<=(int)((nextLeft+width)/16f);x++)
            for (int y=row;y<=row+(ice ? 1 : 0);y++)
            {
                if (!WorldGen.InWorld(x,y,1)) continue;
                var tile=Main.tile[x,y];
                if (!tile.HasUnactuatedTile) continue;
                if (ice && tile.TileType==TileID.BreakableIce && !WorldGen.SolidTile(x,y-1)) return true;
                if (touching && y==row && TileID.Sets.CrackedBricks[tile.TileType]
                    && x*16<(int)left+width+1 && (x+1)*16>(int)left-1 && !WorldGen.SolidTile(x,y-1))
                {
                    bool Stable(int i) => WorldGen.InWorld(i,y,1) && WorldGen.SolidTileAllowBottomSlope(i,y)
                        && !TileID.Sets.CrackedBricks[Main.tile[i,y].TileType];
                    if (vy<1 && (Stable((int)(left/16)) || Stable((int)((left+width/2)/16))
                        || Stable((int)((left+width)/16)))) continue;
                    return true;
                }
            }
        return false;
    }

    static bool UnstableSupport(Player player,Vector2 start,IReadOnlyList<PhysicsSimulator.ControlInput> frames)
    {
        float x=start.X,y=start.Y,vy=Vector2.DistanceSquared(start,player.position)<1 ? player.velocity.Y : 0;
        for (int i=0;i<frames.Count;i++)
        {
            var frame=frames[i];
            if (frame.Place && frame.Px==0 && frame.Py==0) continue;
            float dy=frame.Py-y;
            if (UnstableSupport(frame.Px,y+player.height,player.width,frame.Px-x,
                dy>=0 ? Math.Max(dy,vy+player.gravity) : dy,player.iceSkate)) return true;
            x=frame.Px;
            vy=frame.Vy!=0 ? frame.Vy : dy;
            y=frame.Py;
        }
        return false;
    }

    public static bool Immune(Player player)
        => player.creativeGodMode || player.shimmering || player.mount.CanFly() || player.mount.Type == 1
            || !player.stoned && (player.noFallDmg || player.equippedWings != null
                || player.mount.Active && player.mount.FallDamage == 0);

    public static int LandingDamage(Player player, Vector2 position, int fallStart)
    {
        int distance = (int)(((int)(position.Y / 16) - fallStart) * player.gravDir);
        if (Immune(player) || player.mount.Cart && Minecart.OnTrack(position, player.width, player.height)) return 0;
        int y = (int)((player.gravDir == 1 ? position.Y + player.height + 1 : position.Y - 1) / 16);
        for (int x = (int)(position.X / 16); x <= (int)((position.X + player.width) / 16); x++)
            if (WorldGen.InWorld(x, y) && Main.tile[x, y].HasTile
                && TileID.Sets.NegatesFallDamage[Main.tile[x, y].TileType]) return 0;
        if (player.stoned) return Math.Max(0, (distance - 2) * 20);
        if (player.noFallDmg || player.equippedWings != null) return 0;
        int damage = Math.Max(0, distance - 25 - player.extraFall) * 10;
        return player.mount.Active ? (int)(damage * player.mount.FallDamage) : damage;
    }

    public static int ResetDistance(Player player, Vector2 position, int fallStart, float vy, int elapsedFrames = 0)
    {
        float scale = Main.maxTilesX / 4200f;
        scale *= scale;
        float spaceGravity = (float)((position.Y / 16 - (60 + 10 * scale))
            / (Main.worldSurface / (Main.remixWorld ? 1 : 6)));
        if (vy * player.gravDir <= 0 || player.jump > elapsedFrames || player.rocketDelay > elapsedFrames
            || player.slowFall || player.tongued || spaceGravity < .8f || Wet(player, position))
            return (int)(position.Y / 16);
        return fallStart;
    }

    public static bool SafeTrajectory(Player player, Vector2 start, IReadOnlyList<PhysicsSimulator.ControlInput> frames)
        => SafeTrajectory(player, start, frames, out _);

    internal static bool SafeTrajectory(Player player, Vector2 start, IReadOnlyList<PhysicsSimulator.ControlInput> frames,
        out int fallStart, bool allowMitigation=false)
    {
        fallStart = Vector2.DistanceSquared(start, player.position) < 1 && player.velocity.Y * player.gravDir > 0
            ? player.fallStart : (int)(start.Y / 16);
        if (UnstableSupport(player,start,frames)) return false;
        if (Immune(player)) return true;
        for (int i = 0; i < frames.Count; i++)
        {
            var frame = frames[i];
            var position = new Vector2(frame.Px, frame.Py);
            if (frame.Vy == 0 && LandingDamage(player, position, fallStart) > 0)
                return allowMitigation && NavigationSurvival.CanMitigateFall(player);
            fallStart = ResetDistance(player, position, fallStart, frame.Vy, i + 1);
        }
        return frames.Count == 0 || LandingDamage(player,
            new Vector2(frames[^1].Px, frames[^1].Py), fallStart) == 0
            || allowMitigation && NavigationSurvival.CanMitigateFall(player);
    }

    internal static bool LethalWithoutPlacement(Player player, List<PhysicsSimulator.ControlInput> frames)
    {
        int firstPlacement = frames.FindIndex(frame => frame.Place);
        if (firstPlacement < 0) return false;
        var position = player.position;
        var velocity = player.velocity;
        int fallStart = velocity.Y * player.gravDir > 0 ? player.fallStart : (int)(position.Y / 16);
        for (int i = 0; i < firstPlacement; i++)
        {
            var frame = frames[i];
            position = new Vector2(frame.Px, frame.Py);
            velocity = new Vector2(frame.Vx, frame.Vy);
            fallStart = ResetDistance(player, position, fallStart, velocity.Y, i + 1);
        }
        return LethalWithoutSupport(player, frames, firstPlacement, position, velocity, fallStart);
    }

    static bool LethalWithoutSupport(Player player, IReadOnlyList<PhysicsSimulator.ControlInput> frames,
        int start, Vector2 position, Vector2 velocity, int fallStart)
    {
        bool up = Collision.up, down = Collision.down, stair = Collision.stair, stairFall = Collision.stairFall;
        bool honey = Collision.honey, shimmer = Collision.shimmer;
        try
        {
            var state = new PhysicsSimulator.State { Px = position.X, Py = position.Y, Vx = velocity.X, Vy = velocity.Y,
                Grounded = velocity.Y == 0, WasWet = Collision.WetCollision(position, player.width, player.height) };
            var physics = PhysicsSimulator.Params.FromPlayer(player);
            const int landingLookahead = 60;
            for (int i = start; i < frames.Count + landingLookahead; i++)
            {
                state = PhysicsSimulator.Step(state, i < frames.Count ? frames[i] : default, physics);
                position = new Vector2(state.Px, state.Py);
                if (state.Grounded)
                {
                    if (LandingDamage(player, position, fallStart) >= player.statLife) return true;
                    if (i >= frames.Count - 1) return false;
                }
                fallStart = ResetDistance(player, position, fallStart, state.Vy, i + 1);
            }
            return LandingDamage(player, position, fallStart) >= player.statLife;
        }
        finally
        {
            Collision.up = up; Collision.down = down; Collision.stair = stair; Collision.stairFall = stairFall;
            Collision.honey = honey; Collision.shimmer = shimmer;
        }
    }

    static bool Wet(Player player, Vector2 position)
    {
        int width = Math.Min(10, player.width), height = player.height / 2;
        float left = position.X + player.width / 2 - width / 2;
        float top = position.Y + player.height / 2 - height / 2;
        for (int x = Math.Max(0, (int)(left / 16)); x <= Math.Min(Main.maxTilesX - 1, (int)((left + width) / 16)); x++)
        for (int y = Math.Max(0, (int)(top / 16)); y <= Math.Min(Main.maxTilesY - 1, (int)((top + height) / 16)); y++)
        {
            var tile = Main.tile[x, y];
            float liquidTop = y * 16 + (256 - tile.LiquidAmount) / 16f;
            if (tile.LiquidAmount > 0 && left + width > x * 16 && left < (x + 1) * 16
                && top + height > liquidTop && top < liquidTop + 16 - (int)((256 - tile.LiquidAmount) / 16f)) return true;
            if (tile.HasTile && tile.Slope != SlopeType.Solid && y > 0 && Main.tile[x, y - 1].LiquidAmount > 0
                && left + width > x * 16 && left < (x + 1) * 16 && top + height > y * 16 && top < (y + 1) * 16) return true;
        }
        return false;
    }
}
