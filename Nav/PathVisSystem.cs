using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.ModLoader;
using Terraria.UI.Chat;

namespace TerraBlind
{
    public class PathVisSystem : ModSystem
    {
        private static readonly object _lock = new object();
        private static List<(int wx, int wy, Color color)> _tiles = new();
        private static List<(int wx, int wy, string text, Color color)> _labels = new();
        private static int _ttl = 0;

        // 独立槽:SetTiles 是全局单槽,谁调谁独占。地狱桥那条线要显示十几分钟,
        // 而 PillarUp/NavCoordinator 每帧都用一两格覆盖它。长期图层不能和一次性提示抢
        private static List<(int wx, int wy, Color color)> _deck = new();
        private static int _deckTtl = 0;

        public static void SetDeck(List<(int wx, int wy, Color color)> tiles, int ttlFrames)
        {
            lock (_lock) { _deck = tiles; _deckTtl = ttlFrames; }
        }

        public static void ClearDeck() { lock (_lock) { _deck = new List<(int, int, Color)>(); _deckTtl = 0; } }

        // 空心框:标宝藏那种"指着它但别盖住它"的记号,填色块会把箱子/水晶本体糊没
        private static List<(int wx, int wy, int w, int h, Color color)> _hollow = new();
        private static int _hollowTtl = 0;
        public static void SetHollow(List<(int wx, int wy, int w, int h, Color color)> boxes, int ttlFrames)
        {
            lock (_lock) { _hollow = boxes; _hollowTtl = ttlFrames; }
        }

        // GHOST TILES: a recorded structure drawn as faint real-tile sprites, not debug squares.
        // Type + frame per entry so the right sprite/orientation renders; removals draw as a red outline.
        private static List<(int wx, int wy, ushort type, short frameX, short frameY, bool mine)> _ghosts = new();
        private static int _ghostTtl = 0;
        public static void SetGhosts(List<(int wx, int wy, ushort type, short frameX, short frameY, bool mine)> g, int ttlFrames = 7200)
        {
            lock (_lock) { _ghosts = g; _ghostTtl = ttlFrames; }
        }
        public static void ClearGhosts() { lock (_lock) { _ghosts = new(); _ghostTtl = 0; } }

        private static List<NavNode> _planPath = new();
        private static int[] _planEnvelope;

        // state-space planner viz: per-frame world positions
        private static List<(float wpx, float wpy, bool isJump)> _ssTrail = new();
        private static List<(float wpx, float wpy)> _ssExplored = new();
        private static (float wpx, float wpy)? _ssGoal;
        private static List<(int cx, int cy)> _ssPlaced = new();
        private static List<(int wx, int wy)> _ssMineTiles = new();
        private static int _ssTtl = 0;

        // LOOKAHEAD viz: the leg the background thread pre-planned. Drawn dim = "tentative future";
        // _laStart is the predicted landing it branched from, so the join can be eyeballed.
        private static List<(float wpx, float wpy, bool isJump)> _laTrail = new();
        private static (float wpx, float wpy)? _laGoal;
        private static (float wpx, float wpy)? _laStart;
        private static int _laTtl = 0;

        private static Texture2D _pixel;

        public static void SetSSPath(List<(float wpx, float wpy, bool isJump)> trail,
                                     List<(float wpx, float wpy)> explored,
                                     float goalPx, float goalPy,
                                     List<(int cx, int cy)> placed = null,
                                     List<(int wx, int wy)> mineTiles = null, int ttlFrames = 1200)
        {
            lock (_lock) { _ssTrail = trail; _ssExplored = explored; _ssGoal = (goalPx, goalPy); _ssPlaced = placed ?? new(); _ssMineTiles = mineTiles ?? new(); _ssTtl = ttlFrames; }
        }

        // called from the background lookahead thread → must stay lock-guarded. Pass startPx/Py = the predicted
        // landing the plan branched from (drawn as a white ring to spot prediction-vs-reality drift).
        public static void SetLookaheadPath(List<(float wpx, float wpy, bool isJump)> trail,
                                            float goalPx, float goalPy, float startPx, float startPy, int ttlFrames = 1200)
        {
            lock (_lock) { _laTrail = trail; _laGoal = (goalPx, goalPy); _laStart = (startPx, startPy); _laTtl = ttlFrames; }
        }

        public static void ClearLookahead()
        {
            lock (_lock) { _laTtl = 0; _laTrail = new(); _laGoal = null; _laStart = null; }
        }

        public static void SetTiles(List<(int wx, int wy, Color color)> tiles, int ttlFrames = 600)
        {
            lock (_lock) { _tiles = tiles; _ttl = ttlFrames; }
        }

        public static void SetLabels(List<(int wx, int wy, string text, Color color)> labels, int ttlFrames = 600)
        {
            lock (_lock) { _labels = labels; _ttl = System.Math.Max(_ttl, ttlFrames); }
        }

        public static void SetPath(List<(int wx, int wy)> nodes, int ttlFrames = 600) { }
        public static void SetBlocks(List<(int wx, int wy)> pillar, List<(int wx, int wy)> bridge, int ttlFrames = 600) { }

        public static void SetPlanPath(List<NavNode> path, int[] envelope)
        {
            lock (_lock) { _planPath = path; _planEnvelope = envelope; }
        }

        public override void PostUpdateEverything()
        {
            lock (_lock) { if (_ttl > 0) _ttl--; if (_ssTtl > 0) _ssTtl--; if (_laTtl > 0) _laTtl--; if (_ghostTtl > 0) _ghostTtl--; if (_deckTtl > 0) _deckTtl--; if (_hollowTtl > 0) _hollowTtl--; }
        }

        // 【总闸】。调试图层有 39 个来源(A* 轨迹/挖放色块/桥线蓝格...),拍视频时它们
        // 会盖住真实地形。开关放在唯一的绘制出口,一处管全部 -- 逐个来源加判断必漏
        // 开关的家在模组配置里,这两个字段是运行时副本(/vis 也写它们)
        public static bool Enabled = true;
        // A* 的轨迹/探索点/落点那几层单独关:它们最密,盖信息最多,平时只要建造类色块
        public static bool ShowPlanner = false;

        public override void PostDrawTiles()
        {
            if (!Enabled || Main.gameMenu || Main.mapFullscreen) return;
            List<NavNode> path;
            int curIdx;
            if (NavCoordinator.IsActive)
            {
                var (p, i) = NavCoordinator.GetPathSnapshot();
                path = p; curIdx = i;
            }
            else
            {
                lock (_lock) { path = new List<NavNode>(_planPath); }
                curIdx = 0;
            }
            var spriteBatch = Main.spriteBatch;
            spriteBatch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.LinearClamp,
                     DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);

            if (_pixel == null)
            {
                _pixel = new Texture2D(spriteBatch.GraphicsDevice, 1, 1);
                _pixel.SetData(new[] { Color.White });
            }

            // state-space planner visualization (dots): explored dim, walk yellow, jump green, goal red
            {
                List<(float, float, bool)> ssTrail; List<(float, float)> ssExp; (float, float)? ssGoal; List<(int, int)> ssPlaced; List<(int, int)> ssMine; int ssTtl;
                lock (_lock) { ssTrail = _ssTrail; ssExp = _ssExplored; ssGoal = _ssGoal; ssPlaced = _ssPlaced; ssMine = _ssMineTiles; ssTtl = _ssTtl; }
                if (ssTtl > 0 && ShowPlanner && (RecedingNav.Active || StateSpacePlanner.IsActive))
                {
                    if (!Config.I.AgentEnabled)
                        foreach (var (px, py) in ssExp) DrawDot(spriteBatch, px, py, new Color(70, 100, 200, 70));
                    foreach (var (mx, my) in ssMine) DrawTile(spriteBatch, mx, my, new Color(255, 60, 30, 180));
                    foreach (var (cx, cy) in ssPlaced) DrawTile(spriteBatch, cx, cy, new Color(180, 120, 255, 160));
                    DrawTrail(spriteBatch, ssTrail, new Color(255, 211, 94), new Color(124, 233, 255), 2f);
                    if (ssGoal.HasValue) DrawDot(spriteBatch, ssGoal.Value.Item1, ssGoal.Value.Item2, Color.White);
                }
            }

            // LOOKAHEAD: the background-planned NEXT leg, drawn dim. walk=dim amber, jump=dim teal, goal=orange,
            // start=white ring (the predicted landing it branched from, should sit on the current leg's end).
            {
                List<(float, float, bool)> laTrail; (float, float)? laGoal; (float, float)? laStart; int laTtl;
                lock (_lock) { laTrail = _laTrail; laGoal = _laGoal; laStart = _laStart; laTtl = _laTtl; }
                if (laTtl > 0 && ShowPlanner && RecedingNav.Active)
                {
                    DrawTrail(spriteBatch, laTrail, new Color(255, 211, 94) * .33f, new Color(124, 233, 255) * .33f, 1f);
                    if (laGoal.HasValue) DrawDot(spriteBatch, laGoal.Value.Item1, laGoal.Value.Item2, Color.White * .33f);
                    if (laStart.HasValue) DrawDot(spriteBatch, laStart.Value.Item1, laStart.Value.Item2, new Color(255, 255, 255, 220));
                }
            }
            if (ShowPlanner && RecedingNav.DisplayGoal is { } destination)
            {
                var pin = new Color(255, 211, 94);
                DrawHollow(spriteBatch, destination.X, destination.Y, 1, 1, pin);
                var position = new Vector2(destination.X * 16f, destination.Y * 16f - 19f) - Main.screenPosition;
                if (position.X >= 0 && position.X <= Main.screenWidth - 128 && position.Y >= 0 && position.Y <= Main.screenHeight)
                    ChatManager.DrawColorCodedStringWithShadow(spriteBatch, Terraria.GameContent.FontAssets.MouseText.Value,
                        Terraria.Localization.Language.ActiveCulture.Name == "zh-Hans" ? "导航目标" : "Destination",
                        position, pin, 0f, Vector2.Zero, new Vector2(.75f));
            }

            var envelope = NavCoordinator.IsActive ? PathPlanner.GetEnvelopeCache() : _planEnvelope;

            var lp = Main.LocalPlayer;
            if (lp != null && !Config.I.AgentEnabled && ShowPlanner)
            {
                int lpx = (int)((lp.position.X + lp.width / 2f) / 16f);
                int lpy = (int)((lp.position.Y + lp.height) / 16f);
                DrawTile(spriteBatch, lpx, lpy, new Color(255, 255, 255, 160));
            }

            // SetTiles/SetLabels 的 ttl 以前只递减不生效:格子画上去就再也不消失,标签更是存了却
            // 从没画过(唯一的文字绘制在下面那个 path 为空就 return 的分支后面,平时根本到不了)。
            List<(int wx, int wy, Color color)> extraTiles;
            List<(int wx, int wy, string text, Color color)> extraLabels;
            int extraTtl;
            lock (_lock) { extraTiles = new List<(int, int, Color)>(_tiles); extraLabels = new List<(int, int, string, Color)>(_labels); extraTtl = _ttl; }
            List<(int wx, int wy, Color color)> deckTiles; int deckTtl;
            lock (_lock) { deckTiles = new List<(int, int, Color)>(_deck); deckTtl = _deckTtl; }
            if (deckTtl > 0)
                foreach (var (tx, ty, tc) in deckTiles) DrawTile(spriteBatch, tx, ty, tc);
            List<(int wx, int wy, int w, int h, Color color)> hollow; int hollowTtl;
            lock (_lock) { hollow = new List<(int, int, int, int, Color)>(_hollow); hollowTtl = _hollowTtl; }
            if (hollowTtl > 0)
                foreach (var (hx, hy, hw, hh, hc) in hollow) DrawHollow(spriteBatch, hx, hy, hw, hh, hc);
            if (extraTtl > 0)
            {
                foreach (var (tx, ty, tc) in extraTiles)
                    DrawTile(spriteBatch, tx, ty, tc);
                if (extraLabels.Count > 0)
                {
                    var lfont = Terraria.GameContent.FontAssets.MouseText.Value;
                    foreach (var (lx, ly, ltext, lc) in extraLabels)
                    {
                        float lsx = lx * 16f - Main.screenPosition.X;
                        float lsy = (ly + 1) * 16f - Main.screenPosition.Y;
                        if (lsx < -300 || lsx > Main.screenWidth + 300 || lsy < -100 || lsy > Main.screenHeight + 100) continue;
                        ChatManager.DrawColorCodedStringWithShadow(spriteBatch, lfont, ltext,
                            new Vector2(lsx, lsy), lc, 0f, Vector2.Zero, new Vector2(0.75f));
                    }
                }
            }

            List<(int wx, int wy, ushort type, short frameX, short frameY, bool mine)> ghosts; int ghostTtl;
            lock (_lock) { ghosts = _ghosts; ghostTtl = _ghostTtl; }
            if (ghostTtl > 0)
                foreach (var g in ghosts)
                    DrawGhost(spriteBatch, g.wx, g.wy, g.type, g.frameX, g.frameY, g.mine);

            if (path != null && ShowPlanner)
                foreach (var node in path)
                    if (node.MineTiles != null)
                        foreach (var (mx, my) in node.MineTiles)
                        {
                            var tc = (node.Action == "platform_walk" || node.Action == "jump_bridge")
                                ? new Color(0, 255, 180, 180)
                                : (node.Action == "jump_x" || node.Action == "jump_y")
                                    ? new Color(0, 220, 100, 220)
                                    : new Color(255, 165, 0, 180);
                            DrawTile(spriteBatch, mx, my, tc);
                        }

            int prevWx = -1, prevWy = -1;
            if (path != null && ShowPlanner)
            for (int i = 0; i < path.Count; i++)
            {
                int wx = path[i].Wx, wy = path[i].Wy;
                string action = path[i].Action;

                if (action == "jump" && path[i].Frames != null && path[i].Frames.Count > 0)
                {
                    int swx = path[i].SourceWx, swy = path[i].SourceWy;
                    int jsign = wx > swx ? 1 : -1;
                    float arcVx = path[i].StartVx.HasValue ? jsign * System.Math.Abs(path[i].StartVx.Value) : jsign * PhysicsSimulator.MaxRunSpeed;
                    var s = new PhysicsSimulator.State
                    {
                        Px = PathPlanner.CanonicalPx(swx, (SubPx)path[i].SourceSub, PhysicsSimulator.PlayerW),
                        Py = (swy + 1) * 16f - PhysicsSimulator.PlayerH,
                        Vx = arcVx,
                        Vy = 0f, Grounded = true,
                        JumpFramesLeft = path[i].Frames.Count,
                    };
                    var ph = lp != null ? PhysicsSimulator.Params.FromPlayer(lp) : PhysicsSimulator.Params.Default;
                    foreach (var fi in path[i].Frames)
                    {
                        s = PhysicsSimulator.Step(s, fi, ph);
                        DrawDot(spriteBatch, s.Px + PhysicsSimulator.PlayerW / 2f, s.Py + PhysicsSimulator.PlayerH, new Color(100, 255, 100, 160));
                    }
                }
                else if (action == "jump" && prevWx >= 0 && envelope != null)
                {
                    int js = wx > prevWx ? 1 : -1;
                    int adx = System.Math.Abs(wx - prevWx);
                    for (int col = 1; col <= System.Math.Min(adx, envelope.Length - 1); col++)
                    {
                        int bx = prevWx + js * col;
                        int by = prevWy + envelope[col];
                        DrawTile(spriteBatch, bx, by, new Color(100, 255, 100, 80));
                    }
                }
                else if (action == "bridge")
                {
                    int bx0 = prevWx >= 0 ? prevWx : (lp != null ? (int)((lp.position.X + lp.width / 2f) / 16f) : wx);
                    int by0 = prevWx >= 0 ? prevWy : wy;
                    int js = wx > bx0 ? 1 : -1;
                    int adx = System.Math.Abs(wx - bx0);
                    for (int col = 1; col < adx; col++)
                    {
                        int bx = bx0 + js * col;
                        int by = adx > 0 ? by0 + (wy - by0) * col / adx : wy;
                        DrawTile(spriteBatch, bx, by, new Color(180, 0, 255, 60));
                    }
                }
                else if (action == "pillar" && prevWy > wy)
                {
                    for (int py = wy; py <= prevWy; py++)
                    {
                        DrawTile(spriteBatch, wx - 1, py, new Color(255, 50, 50, 100));
                        DrawTile(spriteBatch, wx,     py, new Color(255, 50, 50, 100));
                    }
                }
                else if (action == "jump_x" && prevWx >= 0)
                {
                    int swx = path[i].SourceWx, swy = path[i].SourceWy;
                    int jsign = wx > swx ? 1 : -1;
                    var s = new PhysicsSimulator.State
                    {
                        Px = PathPlanner.CanonicalPx(swx, (SubPx)path[i].SourceSub, PhysicsSimulator.PlayerW),
                        Py = (swy + 1) * 16f - PhysicsSimulator.PlayerH,
                        Vx = 0f, Vy = 0f, Grounded = true, JumpFramesLeft = 15,
                    };
                    var ph = lp != null ? PhysicsSimulator.Params.FromPlayer(lp) : PhysicsSimulator.Params.Default;
                    for (int f = 0; f < 60; f++)
                    {
                        var inp = new PhysicsSimulator.ControlInput { Jump = f < 15, Right = jsign > 0, Left = jsign < 0 };
                        s = PhysicsSimulator.Step(s, inp, ph);
                        DrawDot(spriteBatch, s.Px + PhysicsSimulator.PlayerW / 2f, s.Py + PhysicsSimulator.PlayerH, new Color(0, 220, 100, 200));
                        int feetY = (int)((s.Py + PhysicsSimulator.PlayerH) / 16f);
                        if (f > 15 && feetY >= swy) break;
                    }
                }
                else if (action == "jump_y" && prevWy > wy)
                {
                    for (int py = wy; py <= prevWy; py++)
                        DrawTile(spriteBatch, wx, py, new Color(0, 220, 100, 100));
                }

                if (action.StartsWith("mine_") && path[i].MineTiles != null)
                {
                    var orange = new Color(255, 165, 0, 200);
                    foreach (var (mtx, mty) in path[i].MineTiles)
                        DrawTile(spriteBatch, mtx, mty, orange);
                }

                Color c;
                if (i < curIdx)
                    c = new Color(60, 60, 60, 60);
                else if (action == "jump")
                    c = new Color(255, 220, 0, 120);
                else if (action == "bridge")
                    c = new Color(180, 0, 255, 120);
                else if (action == "platform_walk")
                    c = new Color(0, 255, 120, 160);
                else if (action == "jump_bridge")
                    c = new Color(100, 200, 255, 160);
                else if (action == "jump_x" || action == "jump_y")
                    c = new Color(0, 220, 100, 200);
                else if (action == "fall")
                    c = new Color(0, 180, 255, 120);
                else if (action == "pillar")
                    c = new Color(255, 50, 50, 160);
                else if (action.StartsWith("mine_"))
                    c = new Color(255, 165, 0, 160);
                else
                    c = new Color(100, 220, 255, 80);

                DrawTile(spriteBatch, wx, wy, c);
                prevWx = wx; prevWy = wy;
            }

            if (path == null || path.Count == 0) { spriteBatch.End(); return; }
            var last = path[path.Count - 1];
            float gsx = last.Wx * 16f - Main.screenPosition.X;
            float gsy = (last.Wy - 1) * 16f - Main.screenPosition.Y;
            if (!Config.I.AgentEnabled && gsx >= -200 && gsx <= Main.screenWidth + 200 && gsy >= -100 && gsy <= Main.screenHeight + 100)
            {
                var font = Terraria.GameContent.FontAssets.MouseText.Value;
                ChatManager.DrawColorCodedStringWithShadow(spriteBatch, font,
                    $"goal ({last.Wx},{last.Wy}) n={path.Count} idx={curIdx}",
                    new Vector2(gsx, gsy), Color.Yellow, 0f, Vector2.Zero, new Vector2(0.7f));
            }

            spriteBatch.End();
        }

        // 【所有色块统一压到半透明】。39 个来源各带各的 alpha(160~240),盖住真实地形;
        // 在唯一的填充出口封顶,一处管全部
        const int TileAlphaCap = 90;

        private void DrawTile(SpriteBatch sb, int wx, int wy, Color c)
        {
            float sx = wx * 16f - Main.screenPosition.X;
            float sy = wy * 16f - Main.screenPosition.Y;
            if (sx < -16 || sx > Main.screenWidth + 16) return;
            if (sy < -16 || sy > Main.screenHeight + 16) return;
            if (c.A > TileAlphaCap) c = c * (TileAlphaCap / (float)c.A);
            sb.Draw(_pixel, new Rectangle((int)sx, (int)sy, 16, 16), c);
        }

        // 空心框:2px 描边,中间留空,框里的东西原样可见
        private void DrawHollow(SpriteBatch sb, int wx, int wy, int w, int h, Color c)
        {
            float sx = wx * 16f - Main.screenPosition.X;
            float sy = wy * 16f - Main.screenPosition.Y;
            int pw = w * 16, phh = h * 16;
            if (sx < -pw || sx > Main.screenWidth + 16) return;
            if (sy < -phh || sy > Main.screenHeight + 16) return;
            sb.Draw(_pixel, new Rectangle((int)sx, (int)sy, pw, 2), c);
            sb.Draw(_pixel, new Rectangle((int)sx, (int)sy + phh - 2, pw, 2), c);
            sb.Draw(_pixel, new Rectangle((int)sx, (int)sy, 2, phh), c);
            sb.Draw(_pixel, new Rectangle((int)sx + pw - 2, (int)sy, 2, phh), c);
        }

        // GHOST: the recorded block's ACTUAL sprite drawn faint, so wood looks like wood and a platform
        // like a platform. A mine cell is a removal, so it has no sprite: faint red hollow square instead.
        private void DrawGhost(SpriteBatch sb, int wx, int wy, ushort type, short frameX, short frameY, bool mine)
        {
            float sx = wx * 16f - Main.screenPosition.X;
            float sy = wy * 16f - Main.screenPosition.Y;
            if (sx < -16 || sx > Main.screenWidth + 16) return;
            if (sy < -16 || sy > Main.screenHeight + 16) return;
            if (mine)
            {
                var red = new Color(255, 60, 60) * 0.35f;
                sb.Draw(_pixel, new Rectangle((int)sx, (int)sy, 16, 1), red);
                sb.Draw(_pixel, new Rectangle((int)sx, (int)sy + 15, 16, 1), red);
                sb.Draw(_pixel, new Rectangle((int)sx, (int)sy, 1, 16), red);
                sb.Draw(_pixel, new Rectangle((int)sx + 15, (int)sy, 1, 16), red);
                return;
            }
            if (type >= Terraria.ID.TileID.Count) { sb.Draw(_pixel, new Rectangle((int)sx, (int)sy, 16, 16), new Color(170, 0, 255) * 0.3f); return; }
            Main.instance.LoadTiles(type);   // vanilla's own ensure-loaded before a single-tile draw
            var tex = Terraria.GameContent.TextureAssets.Tile[type];
            if (tex == null || !tex.IsLoaded) { sb.Draw(_pixel, new Rectangle((int)sx, (int)sy, 16, 16), new Color(170, 0, 255) * 0.3f); return; }
            var src = new Rectangle(frameX, frameY, 16, 16);
            sb.Draw(tex.Value, new Vector2(sx, sy), src, Color.White * 0.4f, 0f, Vector2.Zero, 1f, SpriteEffects.None, 0f);
        }

        private void DrawDot(SpriteBatch sb, float px, float py, Color c)
        {
            float sx = px - Main.screenPosition.X;
            float sy = py - Main.screenPosition.Y;
            if (sx < -4 || sx > Main.screenWidth + 4) return;
            if (sy < -4 || sy > Main.screenHeight + 4) return;
            sb.Draw(_pixel, new Rectangle((int)sx - 2, (int)sy - 2, 4, 4), c);
        }

        void DrawTrail(SpriteBatch batch, List<(float X, float Y, bool Jump)> trail, Color ground, Color air, float width)
        {
            for (int i = 1; i < trail.Count; i++)
            {
                var start = new Vector2(trail[i - 1].X, trail[i - 1].Y) - Main.screenPosition;
                var end = new Vector2(trail[i].X, trail[i].Y) - Main.screenPosition;
                var delta = end - start;
                float distance = delta.Length();
                if (distance <= 0 || distance > 64f || start.X < -64 || start.X > Main.screenWidth + 64
                    || start.Y < -64 || start.Y > Main.screenHeight + 64) continue;
                batch.Draw(_pixel, start, null, trail[i].Jump ? air : ground, System.MathF.Atan2(delta.Y, delta.X),
                    new Vector2(0, .5f), new Vector2(distance + width, width), SpriteEffects.None, 0);
            }
        }
    }
}
