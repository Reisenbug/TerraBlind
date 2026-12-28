using System.Threading;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;

namespace TerraBlind;

internal static class BotRosterIcons
{
    const int Size = 26;
    static Texture2D atlas;

    internal static void Draw(SpriteBatch batch, int index, Vector2 center, bool active)
    {
        atlas ??= CreateAtlas(batch.GraphicsDevice);
        var source = new Rectangle(index * Size, active ? Size : 0, Size, Size);
        batch.Draw(atlas, center - new Vector2(Size / 2), source, Color.White);
    }

    internal static void Unload()
    {
        var texture = Interlocked.Exchange(ref atlas, null);
        if (texture != null) Main.QueueMainThreadAction(texture.Dispose);
    }

    static Texture2D CreateAtlas(GraphicsDevice device)
    {
        string[][] icons =
        [
            [
                ".............",
                "..####.####..",
                "..#WS#.#WS#..",
                ".#WHHS#WHHS#.",
                ".#HSSHHHSSH#.",
                ".#SSH###HSS#.",
                ".####SSS####.",
                "#WGGG#S#WGGG#",
                "#GWCC#S#GWCC#",
                "#GCCB#S#GCCB#",
                "#GBBB###GBBB#",
                ".#GG#...#GG#.",
                "..##.....##.."
            ],
            [
                "....#####....",
                "....#WWW#....",
                "....#H#H#....",
                "....#BBB#....",
                "#####HHH#####",
                "#WHBHHHHHBHH#",
                "#W#BHHSHHB#S#",
                "#WHBHHHHHBHS#",
                "#####HHH#####",
                "....#BBB#....",
                "....#H#H#....",
                "....#SSS#....",
                "....#####...."
            ],
            [
                ".............",
                "..#########..",
                ".#WWWWWWWWW#.",
                "#WWHHHHHHHHH#",
                "#WHHHHHHHHHH#",
                "#WH#HH#HH#HH#",
                "#WHHHHHHHHHS#",
                "#WHHHHHHHHHS#",
                ".#HHHHHSSSS#.",
                "..#HHHS####..",
                "..#HS##......",
                "..###........",
                "............."
            ],
            [
                "....#####....",
                ".##.#WWW#.##.",
                "#WW##HHH##WH#",
                "#WHHHHHHHHHS#",
                ".#HHH###HHS#.",
                "##HH#...#HH##",
                "#WHH#...#HHS#",
                "##SH#...#HS##",
                ".#SHH###HHS#.",
                "#WHHHHHHHHHS#",
                "#HS##HHH##SS#",
                ".##.#SSS#.##.",
                "....#####...."
            ],
            [
                ".............",
                "....#####....",
                "....#WWW#....",
                "....#WHS#....",
                ".####WHS####.",
                ".#WWWHHHWWW#.",
                ".#WHHHHHHHS#.",
                ".#SSSHHHSSS#.",
                ".####WHS####.",
                "....#WHS#....",
                "....#SSS#....",
                "....#####....",
                "............."
            ]
        ];
        int width = icons.Length * Size;
        var pixels = new Color[width * Size * 2];
        for (int row = 0; row < 2; row++)
        for (int icon = 0; icon < icons.Length; icon++)
        for (int y = 0; y < Size; y++)
        for (int x = 0; x < Size; x++)
            pixels[(row * Size + y) * width + icon * Size + x] = icons[icon][y / 2][x / 2] switch
            {
                '#' => new Color(13, 19, 41),
                'S' => row == 0 ? new Color(101, 136, 188) : new Color(46, 176, 149),
                'H' => row == 0 ? new Color(199, 226, 255) : new Color(154, 255, 213),
                'W' => Color.White,
                'G' => new Color(246, 188, 76),
                'C' => new Color(74, 212, 255),
                'B' => new Color(38, 94, 179),
                _ => Color.Transparent
            };
        var texture = new Texture2D(device, width, Size * 2);
        texture.SetData(pixels);
        return texture;
    }
}
