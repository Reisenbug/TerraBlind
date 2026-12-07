using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Nodes;
using Terraria;
using Terraria.ID;

namespace TerraBlind;

internal sealed class InputFrameCondition
{
    readonly record struct Clause(string Field, bool? Flag, float Limit);
    readonly List<Clause> clauses;

    InputFrameCondition(List<Clause> clauses) => this.clauses = clauses;

    internal static bool TryParse(JsonNode node, out InputFrameCondition condition, out string error)
    {
        condition = null;
        error = null;
        if (node == null) return true;
        if (node is not JsonObject { Count: > 0 } fields)
        {
            error = "expected_nonempty_condition";
            return false;
        }
        var clauses = new List<Clause>();
        foreach (var (name, value) in fields)
        {
            bool flag = name is "falling" or "on_ground" or "on_rope" or "grappled" or "track_hook_pulling"
                or "minecart" or "jump_released" or "cursor_in_reach" or "channeling" or "item_ready";
            bool number = name is "min_vx" or "max_vx" or "min_vy" or "max_vy" or "min_x" or "max_x"
                or "min_feet_y" or "max_feet_y" or "min_jump_speed_boost" or "max_jump_speed_boost";
            if (flag && value is JsonValue boolValue && boolValue.TryGetValue<bool>(out bool expected))
                clauses.Add(new Clause(name, expected, 0));
            else if (number && value is JsonValue numberValue
                && float.TryParse(numberValue.ToJsonString(), NumberStyles.Float, CultureInfo.InvariantCulture, out float limit)
                && float.IsFinite(limit))
                clauses.Add(new Clause(name, null, limit));
            else
            {
                error = flag || number ? $"invalid_condition_value:{name}" : $"unknown_condition_field:{name}";
                return false;
            }
        }
        condition = new InputFrameCondition(clauses);
        return true;
    }

    internal string FirstUnmet(Player player, int cursorX = -1, int cursorY = -1)
    {
        foreach (var clause in clauses)
        {
            bool matched = clause.Flag is bool expected
                ? ReadFlag(player, clause.Field, cursorX, cursorY) == expected
                : MatchesNumber(player, clause.Field, clause.Limit);
            if (!matched) return clause.Field;
        }
        return null;
    }

    static bool ReadFlag(Player player, string field, int cursorX, int cursorY) => field switch
    {
        "falling" => player.velocity.Y * player.gravDir > 0,
        "on_ground" => player.velocity.Y == 0,
        "on_rope" => player.pulley,
        "grappled" => player.grappling[0] >= 0,
        "track_hook_pulling" => TrackHookPulling(player),
        "minecart" => player.mount.Active && player.mount.Cart,
        "jump_released" => player.releaseJump,
        "cursor_in_reach" => CursorInReach(player, cursorX, cursorY),
        "channeling" => player.channel,
        "item_ready" => player.itemAnimation == 0 && player.itemTime == 0,
        _ => false
    };

    static bool CursorInReach(Player player, int x, int y)
    {
        if (x < 0 || y < 0)
        {
            var aim = Main.MouseWorld.ToTileCoordinates();
            (x, y) = (aim.X, aim.Y);
        }
        return (uint)x < (uint)Main.maxTilesX && (uint)y < (uint)Main.maxTilesY && Reach.CanUse(player, x, y);
    }

    static bool TrackHookPulling(Player player)
    {
        int index = player.grappling[0];
        return (uint)index < (uint)Main.projectile.Length
            && Main.projectile[index] is { active: true, type: ProjectileID.TrackHook } hook
            && hook.owner == player.whoAmI && !player.Hitbox.Intersects(hook.Hitbox);
    }

    static bool MatchesNumber(Player player, string field, float limit) => field switch
    {
        "min_vx" => player.velocity.X >= limit,
        "max_vx" => player.velocity.X <= limit,
        "min_vy" => player.velocity.Y >= limit,
        "max_vy" => player.velocity.Y <= limit,
        "min_x" => player.position.X >= limit,
        "max_x" => player.position.X <= limit,
        "min_feet_y" => player.Bottom.Y >= limit,
        "max_feet_y" => player.Bottom.Y <= limit,
        "min_jump_speed_boost" => player.jumpSpeedBoost >= limit,
        "max_jump_speed_boost" => player.jumpSpeedBoost <= limit,
        _ => false
    };
}
