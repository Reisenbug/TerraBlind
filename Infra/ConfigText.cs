using System;
using System.Linq;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Microsoft.Xna.Framework.Input;
using Terraria;
using Terraria.GameContent;
using Terraria.GameInput;
using Terraria.Localization;
using Terraria.ModLoader.Config.UI;
using Terraria.UI;

namespace TerraBlind;

public sealed class ConfigText : ConfigElement<string>
{
    const float Scale = .83f;
    bool editing, secret;
    string original, previous;
    string[] lines = Array.Empty<string>();
    int previousWidth;
    static string L(string key) => Language.GetTextValue("Mods.TerraBlind.ConfigText." + key);

    public override void OnBind()
    {
        base.OnBind();
        secret = MemberInfo.Name is nameof(Config.AgentApiKey) or nameof(Config.TypeSafeKey)
            or nameof(Config.OpenAiDecisionKey) or nameof(AgentApiProfile.ApiKey);
    }

    public override void LeftClick(UIMouseEvent evt)
    {
        base.LeftClick(evt);
        if (editing) return;
        original = Value;
        editing = true;
        Main.clrInput();
    }

    public override void Update(GameTime time)
    {
        base.Update(time);
        if ((Main.mouseLeft && !IsMouseHovering) || !Main.hasFocus) editing = false;
        if (!editing) return;
        PlayerInput.WritingText = true;
        Main.instance.HandleIME();
        string text = Main.GetInputText(Value ?? "");
        if (Main.inputTextEscape)
        {
            Main.inputTextEscape = false;
            editing = false;
            if (Value != original) Value = original;
            return;
        }
        if (text != (Value ?? "")) Value = text;
        if (Main.inputTextEnter) { Main.inputTextEnter = false; editing = false; }
    }

    string Summary(string text)
    {
        if (MemberInfo.Name == nameof(Config.AgentPersona) && text == Config.DefaultAgentPersona) return L("DefaultStyle");
        if (text.Length > 0) return secret ? L("SavedKey") : text;
        return MemberInfo.Name switch
        {
            nameof(Config.AgentCodexPath) or nameof(Config.BossDashKey) => L("Auto"),
            nameof(Config.AgentCodexModel) => L("DefaultModel"),
            _ => L("Empty")
        };
    }

    protected override void DrawSelf(SpriteBatch batch)
    {
        base.DrawSelf(batch);
        var box = GetDimensions();
        var font = FontAssets.MouseText.Value;
        int width = Math.Max(40, (int)box.Width - 26);
        string value = Value ?? "";
        string text = editing ? value : Summary(value);
        if (editing && secret && value.Length > 0 && !Main.keyState.IsKeyDown(Keys.LeftAlt) && !Main.keyState.IsKeyDown(Keys.RightAlt))
            text = L("Masked") + " (" + value.Length + ")";
        float labelWidth = FontAssets.ItemStack.Value.MeasureString(TextDisplayFunction()).X + 32;
        bool full = editing || text.Contains('\n') || font.MeasureString(text).X * Scale + labelWidth > width;
        int layoutWidth = full ? width : -width;
        if (previous != text || previousWidth != layoutWidth)
        {
            previous = text;
            previousWidth = layoutWidth;
            lines = full ? AgentPanel.PanelState.Wrap(text, width - 8, Scale).ToArray() : new[] { text };
            float height = full ? 36 + lines.Length * font.LineSpacing * Scale : 30;
            if (Height.Pixels != height)
            {
                Height.Set(height, 0);
                Parent.Height.Set(height, 0);
                Parent.Parent?.Recalculate();
                return;
            }
        }
        float y = box.Y + (full ? 30 : 6);
        foreach (var line in lines)
        {
            float x = full ? box.X + 12 : box.X + width + 12 - font.MeasureString(line).X * Scale;
            Utils.DrawBorderString(batch, line, new Vector2(x, y), editing ? Color.White : Color.LightSkyBlue, Scale);
            y += font.LineSpacing * Scale;
        }
        if (!editing) return;
        float end = font.MeasureString(lines[^1]).X * Scale;
        Utils.DrawBorderString(batch, "|", new Vector2(box.X + 13 + end, y - font.LineSpacing * Scale), Color.Gold, Scale);
        Main.instance.DrawWindowsIMEPanel(new Vector2(box.X + 12 + end, y), .5f);
    }
}
