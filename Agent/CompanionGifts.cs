using System;
using Terraria;

namespace TerraBlind;

public partial class NativeAgent
{
    sealed class ExpectedGift(Player human, SavedInstruction resume)
    {
        internal readonly Player Human = human;
        internal readonly SavedInstruction Resume = resume;
        internal GiftFlight Flight;
    }

    ExpectedGift expectedGift;

    partial void ExpectGift(Player bot, Player human, bool resume)
    {
        CancelExpectedGift();
        SavedInstruction saved = null;
        if (resume && HostedBot.Identity(bot) is { } id && _instance.pausedHostedTasks.TryGetValue(id, out var tasks))
            tasks.TryPeek(out saved);
        expectedGift = new ExpectedGift(human, saved);
    }

    partial void CancelExpectedGift()
    {
        if (expectedGift?.Flight is { } flight)
        {
            if ((uint)flight.Index < Main.maxItems && Main.item[flight.Index] is { active: true } drop
                && GiftFlight.Find(drop) == flight && drop.playerIndexTheItemIsReservedFor == flight.Recipient.whoAmI)
                drop.FindOwner(flight.Index);
            flight.Release();
        }
        expectedGift = null;
    }

    internal static void ObserveHumanThrow(Player human, Item held, Item cursor)
    {
        if (_instance == null || !Config.I.AgentEnabled) return;
        Player recipient = null;
        int waiting = 0;
        foreach (var bot in HostedBot.Players)
        {
            var session = _instance.Session(bot);
            if (session?.expectedGift is not { Flight: null } pending || pending.Human != human || !session.guardingWait
                || !HostedBot.CanAssistHuman(bot, human) || !WithinReach(bot, human)) continue;
            recipient = bot;
            waiting++;
            if (bot == AgentPanel.OpenRecipient)
            {
                waiting = 1;
                break;
            }
        }
        if (waiting != 1) return;
        var drop = IsNewDrop(cursor) ? cursor : IsNewDrop(held) ? held : null;
        if (drop == null) return;
        if (!recipient.ItemSpace(drop).CanTakeItem)
        {
            using var context = new HostedAgentContext(recipient);
            AgentChat.Say(InstructionText("My bag's full. I can't take it.", "背包满了，暂时拿不了。"));
            return;
        }
        var flight = new GiftFlight(drop, recipient);
        _instance.Session(recipient).expectedGift.Flight = flight;
        drop.playerIndexTheItemIsReservedFor = recipient.whoAmI;
        drop.velocity.X = Math.Clamp((recipient.Center.X - human.Center.X) / (74f / 4f), -4f, 4f);
        DiagLog.Write($"[gift-offer] world={flight.Index} sender={human.whoAmI} recipient={recipient.whoAmI} count={flight.Count}");

        static bool IsNewDrop(Item item) => item is { active: true, IsAir: false, noGrabDelay: > 0 }
            && Array.IndexOf(Main.item, item, 0, Main.maxItems) >= 0;
    }

    internal static void CheckExpectedGift(Player bot)
    {
        var session = _instance?.Session(bot);
        if (session?.expectedGift is not { } pending) return;
        if (!session.guardingWait || !Config.I.AgentEnabled || !HostedBot.CanAssistHuman(bot, pending.Human))
        {
            session.CancelExpectedGift();
            return;
        }
        if (pending.Flight is not { } flight || !flight.Finished()) return;
        pending.Flight = null;
        using (new HostedAgentContext(bot))
        {
            if (flight.Received == 0)
            {
                AgentChat.Say(InstructionText("I missed it. Could you toss it closer?", "我没捡到，能扔近点吗？"));
                return;
            }
            string receipt = InstructionText($"Got {flight.Label} × {flight.Received}. Thanks!", $"收到 {flight.Label} × {flight.Received}，谢谢！");
            session.lastAside = receipt;
            AgentChat.Say(receipt);
            session._inventoryObserveTick = 0;
        }
        session.expectedGift = null;
        session.guardingWait = false;
        if (pending.Resume != null && !session.HasLiveInstruction && HostedBot.Identity(bot) is { } id
            && _instance.pausedHostedTasks.TryGetValue(id, out var tasks) && tasks.TryPeek(out var current)
            && ReferenceEquals(current, pending.Resume))
            Submit(bot, "resume");
    }
}
