using System;
using System.Collections.Generic;
using System.Linq;
using Terraria;
using Terraria.DataStructures;
using Terraria.ID;

namespace InputLabProbe;

internal sealed record NaturalLedge(int LowerX, int UpperX, int UpperY, int LowerY)
{
    internal float StartX => LowerX * 16 + 8;
    internal float GoalX => UpperX * 16 + 8;
    internal float GoalFeetY => UpperY * 16;
    internal float StartFeetY => LowerY * 16;

    internal static NaturalLedge[] Find(bool needsPlatform)
    {
        var sites = new List<NaturalLedge>();
        for (int x = 20; x < Main.maxTilesX - 20; x++)
            for (int y = 20; y < Main.maxTilesY - 20; y++)
            {
                if (!FullSolid(x, y) || !FullSolid(x + 1, y) || !Open(x, y - 1)) continue;
                for (int lowerX = x - 5; lowerX <= x - 2; lowerX++)
                    for (int lowerY = y + 8; lowerY <= y + 9; lowerY++)
                    {
                        if (!Fits(lowerX, lowerY, x, y)) continue;
                        var site = new NaturalLedge(lowerX, x, y, lowerY);
                        if (!needsPlatform || site.Attachments().Any(s => s.Y >= lowerY - 5 && s.Y <= lowerY - 3))
                            sites.Add(site);
                    }
            }
        return sites.OrderBy(Distance).DistinctBy(site => (site.UpperX, site.UpperY)).Take(16).ToArray();
    }

    private static int Distance(NaturalLedge site) =>
        Math.Abs(site.UpperX - Main.spawnTileX) + Math.Abs(site.LowerY - Main.spawnTileY);

    private static bool Fits(int lowerX, int bottom, int upperX, int top)
    {
        if (!FullSolid(lowerX, bottom) || !FullSolid(lowerX - 1, bottom) || !FullSolid(lowerX + 1, bottom)) return false;
        for (int col = lowerX - 1; col <= lowerX + 1; col++)
            for (int row = top - 3; row < bottom; row++)
                if (!Open(col, row)) return false;
        for (int col = lowerX + 2; col <= upperX + 1; col++)
            for (int row = top - 3; row < top; row++)
                if (!Open(col, row)) return false;
        return true;
    }

    private IEnumerable<(int X, int Y)> Attachments()
    {
        for (int x = LowerX - 1; x < UpperX; x++)
            for (int y = LowerY - 3; y > UpperY + 1; y--)
                if (Open(x, y - 1) && (FullSolid(x + 1, y) || FullSolid(x - 1, y) || Main.tile[x, y].WallType != 0))
                    yield return (x, y);
    }

    internal IEnumerable<(int X, int Y, bool InReach, bool Placed)> PlatformSites(Player player)
    {
        foreach (var (x, y) in Attachments())
        {
            var tile = Main.tile[x, y];
            bool placed = tile.HasUnactuatedTile && tile.TileType == TileID.Platforms;
            if (placed || !tile.HasTile)
                yield return (x, y, player.IsInTileInteractionRange(x, y, TileReachCheckSettings.Simple), placed);
        }
    }

    private static bool FullSolid(int x, int y)
    {
        var t = Main.tile[x, y];
        return t.HasUnactuatedTile && Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType]
            && !t.IsHalfBlock && (int)t.Slope == 0;
    }

    private static bool Open(int x, int y)
    {
        var t = Main.tile[x, y];
        return t.LiquidAmount == 0 && (!t.HasUnactuatedTile ||
            (!Main.tileSolid[t.TileType] && !Main.tileSolidTop[t.TileType] && !TileID.Sets.Platforms[t.TileType]));
    }
}
