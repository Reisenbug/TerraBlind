using System;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.Localization;
using Terraria.ModLoader.Config.UI;
using Terraria.UI;

namespace TerraBlind;

public sealed class MicrophonePicker : ConfigElement<string>
{
    const int Row = 30;
    string[] choices;

    static string Name(string device) => device switch
    {
        null or "" => Language.GetTextValue("Mods.TerraBlind.AgentPanel.Voice.DefaultDevice"),
        VoiceCapture.Disabled => Language.GetTextValue("Mods.TerraBlind.AgentPanel.Voice.Off"),
        _ => device
    };

    public override void OnBind()
    {
        base.OnBind();
        Height.Set(Row * 2, 0);
    }

    public override void LeftClick(UIMouseEvent evt)
    {
        base.LeftClick(evt);
        if (choices == null)
            choices = ["", VoiceCapture.Disabled, .. VoiceCapture.Devices()];
        else
        {
            int index = (int)((evt.MousePosition.Y - GetDimensions().Y) / Row) - 2;
            if ((uint)index < choices.Length) Value = choices[index];
            choices = null;
        }
        Height.Set(Row * (2 + (choices?.Length ?? 0)), 0);
        Parent.Height.Set(Height.Pixels, 0);
        Parent.Parent?.Recalculate();
    }

    protected override void DrawSelf(SpriteBatch batch)
    {
        base.DrawSelf(batch);
        var box = GetDimensions();
        DrawRow(1, (choices == null ? "+  " : "-  ") + Name(Value), Color.LightSkyBlue);
        if (choices == null) return;
        for (int i = 0; i < choices.Length; i++)
        {
            bool hover = IsMouseHovering && (int)((Main.mouseY - box.Y) / Row) == i + 2;
            DrawRow(i + 2, Name(choices[i]), hover ? Color.Gold : choices[i] == Value ? Color.Aquamarine : Color.White);
        }

        void DrawRow(int row, string text, Color color)
        {
            float width = FontAssets.MouseText.Value.MeasureString(text).X;
            float scale = Math.Min(.85f, (box.Width - 36) / Math.Max(1, width));
            Utils.DrawBorderString(batch, text, new Vector2(box.X + 18, box.Y + Row * row + 4), color, scale);
        }
    }
}
