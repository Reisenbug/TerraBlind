using System;
using MonoMod.Cil;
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
        IL_Main.DrawInventory += EnsureInventoryShowsPvpControls;
    }

    public override void Unload()
    {
        if (!Main.dedServ) IL_Main.DrawInventory -= EnsureInventoryShowsPvpControls;
        teamAndPvpControls?.Dispose();
    }

    static bool ShowTeamAndPvpControls(Func<bool> original)
        => CanDrawPvpControls(original());

    static bool CanDrawPvpControls(bool original) => original || Main.netMode == NetmodeID.SinglePlayer;

    static void EnsureInventoryShowsPvpControls(ILContext il)
    {
        // Another mod can compile DrawInventory and inline the getter before this mod loads.
        var cursor = new ILCursor(il);
        if (!cursor.TryGotoNext(MoveType.After, instruction => instruction.MatchCall<Main>("get_ShouldPVPDraw")))
            throw new InvalidOperationException("Terraria inventory PvP visibility check was not found.");
        cursor.EmitDelegate<Func<bool, bool>>(CanDrawPvpControls);
    }
}
