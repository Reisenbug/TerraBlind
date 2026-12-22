using System;
using Terraria;
using Terraria.GameInput;
using TerraBlind.JevariaCombat;

namespace TerraBlind;

internal sealed class BossDash
{
    ulong sequence = ulong.MaxValue, lastTick;
    int direction, phase, measuredType;
    float measuredSpeed;
    string key;

    internal float Speed(Player player) => measuredType == player.dashType && measuredSpeed > 0
        ? measuredSpeed : 16.9f;

    internal int StartTick(Player p, int sign)
    {
        if (!Ready(p)) return 0;
        if (HostedBot.IsHosted(p) && !HostedBot.IsPiloted(p) && Binding() != null) return 1;
        int nextPress = phase > 0 && direction == sign && phase % 2 == 1 ? 1 : 2;
        return p.dashTime * sign > nextPress ? nextPress : nextPress + 2;
    }

    internal static string Binding()
    {
        var configured = Config.I.BossDashKey?.Trim();
        if (configured == "double-tap" || PlayerInput.CurrentProfile == null) return null;
        string found = null;
        var mode = PlayerInput.UsingGamepad ? InputMode.XBoxGamepad : InputMode.Keyboard;
        foreach (var (id, keys) in PlayerInput.CurrentProfile.InputModes[mode].KeyStatus)
        {
            int slash = id.IndexOf('/');
            if (slash < 0 || keys.Count == 0 || !PlayerInput.Triggers.Current.KeyStatus.ContainsKey(id)) continue;
            if (!string.IsNullOrEmpty(configured))
            {
                if (id.Equals(configured, StringComparison.OrdinalIgnoreCase)) return id;
                continue;
            }
            string name = id[(slash + 1)..].Replace(" ", "").ToLowerInvariant();
            if (name is not ("dash" or "dashkey" or "dashhotkey" or "dashkeybind" or "冲刺")) continue;
            if (found != null) return null;
            found = id;
        }
        return found;
    }

    internal static bool Ready(Player p) => p.dashType > 0 && p.dashDelay == 0 && !p.mount.Active
        && p.grapCount == 0 && !p.dead && !p.honeyWet;

    internal void Observe(Player p)
    {
        if (phase == 0 || Main.GameUpdateCount == lastTick) return;
        if (p.dashDelay < 0)
        {
            if (p.velocity.X * direction > p.maxRunSpeed)
            {
                measuredSpeed = Math.Abs(p.velocity.X);
                measuredType = p.dashType;
            }
            DiagLog.Write($"[boss-dash] active input={key ?? "double-tap"} vx={p.velocity.X} delay={p.dashDelay}");
            phase = 0;
        }
        else if (phase >= 4 || Main.GameUpdateCount != lastTick + 1)
        {
            DiagLog.Write($"[boss-dash] not confirmed input={key ?? "double-tap"} delay={p.dashDelay}");
            phase = 0;
        }
    }

    internal ActionResult Apply(Player p, ActionResult move, ulong request)
    {
        if (!move.Requested.Dash || move.Applied.Direction != move.Requested.Direction ||
            !Ready(p) || p.controlHook || p.controlLeft == p.controlRight)
        {
            phase = 0;
            return move;
        }
        int sign = p.controlLeft ? -1 : 1;
        if (sequence != request)
        {
            sequence = request;
            direction = sign;
            key = HostedBot.IsHosted(p) && !HostedBot.IsPiloted(p) ? Binding() : null;
            phase = 0;
            if (key != null && ModInputSystem.PressDash(p, key, sign)) phase = 4;
            else key = null;
        }
        else if (phase == 0 || sign != direction || lastTick == Main.GameUpdateCount) return move;
        lastTick = Main.GameUpdateCount;
        if (key == null)
        {
            phase++;
            if (phase is 1 or 3) p.controlLeft = p.controlRight = false;
        }
        return move with { Applied = move.Applied with { Dash = true }, Reason = key ?? "double-tap" };
    }
}
