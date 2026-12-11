using System;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ModLoader;

namespace TerraBlind;

internal static class BossArena
{
    sealed class ActorState
    {
        public Player actor;
        public long revision;
        public (int X, int Y)? lastStand;
        public (int X, int Y)? returnGoal;
        public bool attemptedReturn;
        public bool priorPreserveTerrain;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    static ref Player actor => ref BotState.actor;
    static ref long revision => ref BotState.revision;
    static ref (int X, int Y)? lastStand => ref BotState.lastStand;
    static ref (int X, int Y)? returnGoal => ref BotState.returnGoal;
    static ref bool attemptedReturn => ref BotState.attemptedReturn;
    static ref bool priorPreserveTerrain => ref BotState.priorPreserveTerrain;

    internal static bool Inside(Player player) => AgentTools.Control.BoundsAllowed(ControlBehavior.Dodge,
        player.position.X / 16f, player.position.Y / 16f, player.width / 16f, player.height / 16f);

    static bool OwnsRoute => returnGoal is { } target && RecedingNav.DisplayActor == actor
        && RecedingNav.DisplayGoal is { } route && (route.X, route.Y) == target && route.Mode == RecedingNav.Mode.Stand;

    internal static bool Returning => OwnsRoute;

    internal static void StopReturn()
    {
        if (returnGoal == null) return;
        if (OwnsRoute) RecedingNav.Stop();
        StateSpacePlanner.PreserveTerrain = priorPreserveTerrain;
        returnGoal = null;
    }

    internal static bool Tick(Player player, bool canReturn)
    {
        var policy = AgentTools.Control;
        if (actor != player || revision != policy.Revision)
        {
            StopReturn();
            actor = player;
            revision = policy.Revision;
            lastStand = null;
            attemptedReturn = false;
        }
        if (!policy.HasSpatial(ControlBehavior.Dodge)) return false;
        if (Inside(player))
        {
            if (!player.wet && player.velocity.Y == 0 && player.gravDir == 1f)
            {
                var cell = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
                if (CellKind.Stands(cell.cx, cell.cy))
                {
                    StopReturn();
                    attemptedReturn = false;
                    lastStand = cell;
                    return false;
                }
            }
            return OwnsRoute;
        }
        if (OwnsRoute) return true;
        StopReturn();
        if (!canReturn || attemptedReturn || lastStand is not { } stand || !CellKind.Stands(stand.X, stand.Y)
            || RecedingNav.Active || StateSpacePlanner.ExecRunning || ActExecutor.IsActive || AgentTools.ControlSession.PrimaryActive
            || AgentTools.ContactEscapeActive || !AgentTools.ControlAllows(ControlBehavior.Navigation, ControlChannels.All, delegated: true))
            return false;
        var origin = StateSpacePlanner.StandCell(player.position.X, player.position.Y);
        if (policy.ForbiddenAt(ControlBehavior.Navigation, origin.cx, origin.cy)
            || policy.ForbiddenAt(ControlBehavior.Navigation, stand.X, stand.Y)) return false;

        attemptedReturn = true;
        priorPreserveTerrain = StateSpacePlanner.PreserveTerrain;
        StateSpacePlanner.PreserveTerrain = true;
        returnGoal = stand;
        RecedingNav.Start(stand.X, stand.Y, RecedingNav.Mode.Stand, avoidPressurePlates: true);
        if (!OwnsRoute) { StopReturn(); return false; }
        DiagLog.Write($"[boss_arena] return from={origin} to={stand}");
        return true;
    }
}

public sealed class BossArenaOverlay : ModSystem
{
    public override void PostDrawTiles()
    {
        if (Main.dedServ || Main.gameMenu || Main.mapFullscreen || !Dodge.Enabled) return;
        var player = HostedBot.ViewedPlayer ?? Main.LocalPlayer;
        if (player == null || !player.active || player.dead
            || NativeAgent.TaskActor is { } actor && actor != player) return;
        var regions = AgentTools.Control.Confinements(ControlBehavior.Dodge).ToArray();
        if (regions.Length == 0) return;

        var batch = Main.spriteBatch;
        var pixel = TextureAssets.MagicPixel.Value;
        var color = BossArena.Inside(player) ? new Color(87, 224, 218) : new Color(255, 174, 77);
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
            DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);
        foreach (var (x, y, width, height) in regions)
        {
            int left = (int)(x * 16f - Main.screenPosition.X), top = (int)(y * 16f - Main.screenPosition.Y);
            int right = (int)((x + (long)width) * 16f - Main.screenPosition.X);
            int bottom = (int)((y + (long)height) * 16f - Main.screenPosition.Y);
            batch.Draw(pixel, new Rectangle(left, top, right - left, bottom - top), color * .08f);
            batch.Draw(pixel, new Rectangle(left, top, right - left, 2), color);
            batch.Draw(pixel, new Rectangle(left, bottom - 2, right - left, 2), color);
            batch.Draw(pixel, new Rectangle(left, top, 2, bottom - top), color);
            batch.Draw(pixel, new Rectangle(right - 2, top, 2, bottom - top), color);
        }
        batch.End();
    }
}
