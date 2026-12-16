using System.Linq;
using System.Threading;
using Terraria;

namespace TerraBlind;

public partial class NativeAgent
{
    CancellationTokenSource companionFollow;
    (int X, int Y)? stalledLeader;
    bool announcedFollow, onDetour;
    string reportedOpportunity;
    ulong nextAside;

    internal static class Companion
    {
        internal static bool AutomaticFollow(NativeAgent session) =>
            session.companionFollow is { IsCancellationRequested: false } owner && owner == session._cancel;

        internal static void Stop(Player player)
        {
            var settings = BotSettings.For(player);
            if (settings.Mode == 0) return;
            settings.Mode = 0;
            settings.Save();
        }

        internal static void TakeControl(Player player)
        {
            if (_instance?.Session(player) is { } session && AutomaticFollow(session))
                Release(player, session);
        }

        internal static void ChangeMode(Player player, int previousMode)
        {
            if (_instance is not { } host || HostedBot.Identity(player) == null) return;
            var session = host.GetOrCreateSession(player);
            int mode = BotSettings.For(player).Mode;
            if (previousMode == mode) return;
            bool leavingFollow = AutomaticFollow(session);
            if (leavingFollow || previousMode == 2 &&
                (session.hostedIntent == ExploreCommand || session.hostedIntent == ExploreCommand + HostedResumeNote))
                Release(player, session);
            session.stalledLeader = null;
            session.announcedFollow = false;
            if (mode == 2 && !host.instructionDecisions.ContainsKey(player)
                && session.CanStartInstructionMovement(player, replacing: leavingFollow))
                StartHostedExploration(player);
        }

        static void Release(Player player, NativeAgent session)
        {
            session.companionFollow = null;
            HostedBot.RunAsActor(player, () =>
            {
                session.Cancel();
                session.hostedIntent = null;
            });
        }

        internal static void Tick(Player player)
        {
            if (_instance is not { } host || Main.gamePaused || !Config.I.AgentEnabled) return;
            var settings = BotSettings.For(player);
            if (settings.Mode != 1) return;
            var session = host.GetOrCreateSession(player);
            using var context = new HostedAgentContext(player);
            bool following = AutomaticFollow(session);
            if (Manual.On || PvpDuel.Active || !HostedBot.CanAssistHuman(player, Main.LocalPlayer))
            {
                if (following) Release(player, session);
                session.stalledLeader = null;
                return;
            }
            if (following && AgentTools.Actions.PersistentlyFollowing)
            {
                session.ObserveCompanionTrip(player, settings.Talk);
                return;
            }
            if (host.instructionDecisions.ContainsKey(player) || HasPausedHostedWork(player)
                || session.HasLiveInstruction || session._answer != null) return;
            var leader = Main.LocalPlayer;
            var target = ((int)(leader.Center.X / 16), (int)(leader.Bottom.Y / 16) - 1);
            if (following)
            {
                session.stalledLeader = target;
                Release(player, session);
                return;
            }
            if (session.status is not ("idle" or "complete") || AgentTools.TaskPolicyKeepsAlive
                || AgentTools.Plan.Incomplete || AgentTools.Actions.HasPrimaryControl || session.stalledLeader == target
                || !session.CanStartInstructionMovement(player)) return;
            string intent = InstructionText("Stay with me. Help along the way and let me lead.",
                "和我同行，沿途搭把手，我来带路。");
            var receipt = session.StartInstructionMovement(player, intent, true, null, false);
            if (receipt == null || receipt["error"] != null)
            {
                session.stalledLeader = target;
                Release(player, session);
                return;
            }
            session.companionFollow = session._cancel;
            session.stalledLeader = null;
            session.onDetour = false;
            if (!session.announcedFollow && settings.Talk > 0)
                AgentChat.Say(InstructionText("Lead the way. I'll keep an eye out for supplies.",
                    "你带路，我帮你留意路上的东西。"), attention: true);
            session.announcedFollow = true;
        }
    }

    void ObserveCompanionTrip(Player player, int talk)
    {
        if (onDetour == ExplorationOpportunities.TakingDetour) return;
        onDetour = !onDetour;
        if (!onDetour || talk == 0 || Main.GameUpdateCount < nextAside) return;
        var target = ExplorationOpportunities.Snapshot(player)
            .FirstOrDefault(o => o?["status"]?.ToString() == "executing");
        if (target?["id"]?.ToString() is not { } id || id == reportedOpportunity
            || target["name"]?.ToString() is not { Length: > 0 } name) return;
        reportedOpportunity = id;
        nextAside = Main.GameUpdateCount + (talk == 2 ? 8UL : 30UL) * 60;
        AgentChat.Say(InstructionText($"I spotted {name}. I'll go take a look.",
            $"我看到{name}了，过去看看。"), attention: true);
    }
}
