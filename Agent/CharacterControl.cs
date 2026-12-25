using System.Runtime.CompilerServices;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.Audio;
using Terraria.GameContent.UI.Elements;
using Terraria.ID;
using Terraria.IO;
using Terraria.Localization;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class CharacterControl : ModSystem
{
    sealed class Choice
    {
        public bool AI;
    }

    static readonly ConditionalWeakTable<PlayerFileData, Choice> choices = new();
    static bool invitation;

    internal static bool AsAI => Main.netMode == NetmodeID.MultiplayerClient
        && (choices.TryGetValue(Main.ActivePlayerFileData, out var choice) ? choice.AI : Config.I.AiClient);

    public override void Load()
    {
        if (Main.dedServ) return;
        On_Main.OpenPlayerSelect += OpenInvitation;
        On_Main.ClearPendingPlayerSelectCallbacks += ClearInvitation;
        On_UICharacterListItem.ctor += AddChoice;
    }

    public override void Unload()
    {
        if (Main.dedServ) return;
        On_Main.OpenPlayerSelect -= OpenInvitation;
        On_Main.ClearPendingPlayerSelectCallbacks -= ClearInvitation;
        On_UICharacterListItem.ctor -= AddChoice;
        choices.Clear();
    }

    public override void OnWorldUnload() => choices.Clear();

    static void OpenInvitation(On_Main.orig_OpenPlayerSelect orig, Main.OnPlayerSelected callback)
    {
        invitation = true;
        orig(callback);
    }

    static void ClearInvitation(On_Main.orig_ClearPendingPlayerSelectCallbacks orig)
    {
        invitation = false;
        orig();
    }

    static void AddChoice(On_UICharacterListItem.orig_ctor orig, UICharacterListItem row, PlayerFileData data, int index)
    {
        orig(row, data, index);
        if (!(Main.menuMultiplayer || invitation) || data.Player.loadStatus != 0) return;

        var choice = new Choice();
        choices.AddOrUpdate(data, choice);
        var button = new UITextPanel<string>("", 0.85f) { HAlign = 0.61f, VAlign = 1f };
        button.SetPadding(3f);
        button.Width.Set(118f, 0f);
        button.Height.Set(24f, 0f);
        button.OnMouseOver += (_, _) => button.BorderColor = Color.Gold;
        button.OnMouseOut += (_, _) => button.BorderColor = Color.Black;
        button.OnLeftClick += (_, _) =>
        {
            choice.AI = !choice.AI;
            SoundEngine.PlaySound(SoundID.MenuTick);
            Refresh();
        };
        Refresh();
        row.Append(button);

        void Refresh()
        {
            button.SetText(choice.AI ? "AI" : Language.GetTextValue("Mods.TerraBlind.Exploration.ManualControl"));
            button.BackgroundColor = choice.AI ? new Color(37, 122, 108) : new Color(45, 67, 114);
        }
    }
}
