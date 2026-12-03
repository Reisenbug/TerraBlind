using System;
using MonoMod.RuntimeDetour;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class SinglePlayerPvp : ModSystem
{
    Hook teamAndPvpControls;

    public override void Load()
    {
        if (Main.dedServ) return;
        var getter = typeof(Main).GetProperty(nameof(Main.ShouldPVPDraw)).GetMethod;
        teamAndPvpControls = new Hook(getter, (Func<Func<bool>, bool>)ShowTeamAndPvpControls);
    }

    public override void Unload()
    {
        teamAndPvpControls?.Dispose();
    }

    static bool ShowTeamAndPvpControls(Func<bool> original)
        => original() || Main.netMode == NetmodeID.SinglePlayer;
}
