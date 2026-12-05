using System;
using Microsoft.Xna.Framework;
using Terraria;
using Terraria.GameInput;

namespace InputLabProbe;

internal enum CursorSpace { World, Screen }

internal readonly record struct TickCursor(CursorSpace Space, float X, float Y);

internal sealed record TickInput(
    TickCursor Cursor,
    bool Left = false, bool Right = false, bool Up = false, bool Down = false,
    bool Jump = false, bool Grapple = false, bool QuickMount = false,
    bool UseItem = false, bool Interact = false, bool MouseMiddle = false,
    bool Mouse4 = false, bool Mouse5 = false,
    bool QuickHeal = false, bool QuickMana = false, bool QuickBuff = false,
    bool ThrowItem = false, bool AutoSelect = false, bool SmartCursor = false,
    bool Inventory = false, bool JourneyPowers = false, bool ZoomIn = false, bool ZoomOut = false,
    int? Hotbar = null, int? Loadout = null, int WheelDelta = 0)
{
    internal void Apply(TickInput previous)
    {
        var triggers = PlayerInput.Triggers;
        previous?.SetKeys(triggers.Old);
        if (previous == null) triggers.Old.Reset();
        SetKeys(triggers.Current);
        triggers.Update();

        Vector2 point = new(Cursor.X, Cursor.Y);
        if (Cursor.Space == CursorSpace.World)
            point = Vector2.Transform(point - Main.screenPosition, Main.GameViewMatrix.ZoomMatrix);
        Main.mouseX = PlayerInput.MouseX = (int)MathF.Round(point.X);
        Main.mouseY = PlayerInput.MouseY = (int)MathF.Round(point.Y);
        Main.mouseLeft = UseItem;
        Main.mouseRight = Interact;
        Main.mouseMiddle = MouseMiddle;
        Main.mouseXButton1 = Mouse4;
        Main.mouseXButton2 = Mouse5;
        PlayerInput.ScrollWheelDelta = PlayerInput.ScrollWheelDeltaForUI = WheelDelta;
        PlayerInput.CacheZoomableValues();
    }

    private void SetKeys(TriggersSet trigger)
    {
        trigger.Reset();
        var keys = trigger.KeyStatus;
        keys["Left"] = Left;
        keys["Right"] = Right;
        keys["Up"] = Up;
        keys["Down"] = Down;
        keys["Jump"] = Jump;
        keys["Grapple"] = Grapple;
        keys["QuickMount"] = QuickMount;
        keys["MouseLeft"] = UseItem;
        keys["MouseRight"] = Interact;
        keys["MouseMiddle"] = MouseMiddle;
        keys["MouseXButton1"] = Mouse4;
        keys["MouseXButton2"] = Mouse5;
        keys["QuickHeal"] = QuickHeal;
        keys["QuickMana"] = QuickMana;
        keys["QuickBuff"] = QuickBuff;
        keys["Throw"] = ThrowItem;
        keys["SmartSelect"] = AutoSelect;
        keys["SmartCursor"] = SmartCursor;
        keys["Inventory"] = Inventory;
        keys["ToggleCreativeMenu"] = JourneyPowers;
        keys["ViewZoomIn"] = ZoomIn;
        keys["ViewZoomOut"] = ZoomOut;
        if (Hotbar is int slot) keys["Hotbar" + slot] = true;
        if (Loadout is int loadout) keys["Loadout" + loadout] = true;
    }
}
