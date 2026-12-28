using System;
using System.Collections.Generic;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.Localization;
using Terraria.ModLoader;

namespace TerraBlind;

public sealed class HostedBotChestOverlay : ModSystem
{
    readonly record struct Marker(string Kind, string Name, int Quantity, string Status, string Reason, string MarkerStatus,
        Rectangle Bounds);

    const int RefreshInterval = 15;
    readonly Dictionary<Point, Marker> nearby = new();
    Player viewed;
    long nextRefresh;

    public override void OnWorldUnload()
    {
        viewed = null;
        nearby.Clear();
    }

    public override void PostUpdateEverything()
    {
        if (Main.dedServ || Main.gameMenu) return;
        var bot = HostedBot.ViewedPlayer;
        if (bot == null || !bot.active || bot.dead)
        {
            viewed = null;
            nearby.Clear();
            return;
        }
        long now = Main.GameUpdateCount;
        if (bot == viewed && now < nextRefresh) return;
        viewed = bot;
        nextRefresh = now + RefreshInterval;
        Refresh(bot);
    }

    void Refresh(Player bot)
    {
        nearby.Clear();
        foreach (var entry in ExplorationOpportunities.Visible(bot))
        {
            var c = entry.Candidate;
            var bounds = c.Footprint ?? new Rectangle(c.X, c.Y, 1, 1);
            var point = bounds.Location;
            var marker = new Marker(c.Kind, c.Name, c.Quantity, entry.Status, entry.Reason, entry.MarkerStatus, bounds);
            if (marker.Status == "hazard" || !nearby.ContainsKey(point))
                nearby[point] = marker;
        }

        bool ownsTask = NativeAgent.TaskActor == bot;
        foreach (var chest in Main.chest)
        {
            if (chest == null || !WorldGen.InWorld(chest.x, chest.y, 2)) continue;
            var point = new Point(chest.x, chest.y);
            bool going = ownsTask && AgentTools.ControlSession.TargetsChest(chest.x, chest.y);
            bool decided = AgentTools.TryGetChestDecision(bot, chest.x, chest.y, out var choice, out var reason);
            if (!going && !decided) continue;
            if (nearby.TryGetValue(point, out var existing)
                && choice != "looted" && !going) continue;
            string status = going ? "executing" : choice == "looted" ? "collected" : choice;
            nearby[point] = new Marker("chest", existing.Name ?? string.Empty, 1, status, reason, status,
                existing.Bounds.IsEmpty ? new Rectangle(point.X, point.Y, 2, 2) : existing.Bounds);
        }
    }

    public override void PostDrawTiles()
    {
        if (Main.dedServ || Main.gameMenu || Main.mapFullscreen || viewed == null || viewed.dead
            || viewed != HostedBot.ViewedPlayer || nearby.Count == 0) return;
        var batch = Main.spriteBatch;
        var pixel = TextureAssets.MagicPixel.Value;
        var mouse = Main.MouseWorld - Main.screenPosition;
        Marker hovered = default;
        Vector2 hoveredPosition = default;
        float hoveredDistance = float.PositiveInfinity;
        batch.Begin(SpriteSortMode.Deferred, BlendState.AlphaBlend, SamplerState.PointClamp,
            DepthStencilState.None, RasterizerState.CullNone, null, Main.GameViewMatrix.TransformationMatrix);
        foreach (var marker in nearby.Values)
        {
            var bounds = marker.Bounds;
            var screen = new Vector2(bounds.X * 16, bounds.Y * 16) - Main.screenPosition;
            var box = new Rectangle((int)screen.X - 2, (int)screen.Y - 2, bounds.Width * 16 + 4, bounds.Height * 16 + 4);
            var color = MarkerColor(marker.MarkerStatus);
            int corner = Math.Min(box.Width, box.Height) / 4;
            for (int i = 0; i < 4; i++)
            {
                bool right = (i & 1) != 0, bottom = (i & 2) != 0;
                int left = right ? box.Right - corner : box.Left;
                int top = bottom ? box.Bottom - corner : box.Top;
                int edgeX = right ? box.Right - 2 : box.Left;
                int edgeY = bottom ? box.Bottom - 2 : box.Top;
                batch.Draw(pixel, new Rectangle(left, edgeY, corner, 2), color);
                batch.Draw(pixel, new Rectangle(edgeX, top, 2, corner), color);
            }

            if (!box.Contains(mouse.ToPoint())) continue;
            float distance = Vector2.DistanceSquared(mouse, box.Center.ToVector2());
            if (distance >= hoveredDistance) continue;
            hovered = marker;
            hoveredPosition = screen - new Vector2(0, 22);
            hoveredDistance = distance;
        }
        if (float.IsFinite(hoveredDistance))
            Utils.DrawBorderString(batch, Label(hovered), hoveredPosition, MarkerColor(hovered.MarkerStatus), .8f);
        batch.End();
    }

    static Color MarkerColor(string status) => status switch
    {
        "hazard" or "failed" => new Color(252, 100, 91),
        "take" or "executing" or "collected" => new Color(73, 237, 145),
        "later" or "pass" => new Color(242, 173, 82),
        _ => new Color(179, 194, 204)
    };

    static string Label(Marker marker)
    {
        bool chinese = Language.ActiveCulture.Name.StartsWith("zh", StringComparison.OrdinalIgnoreCase);
        string name = (marker.Kind, marker.Name) switch
        {
            ("chest", null or "" or "Containers" or "Containers2") => chinese ? "箱子" : "Chest",
            ("pot", "Pots" or "PotsSuspended") => chinese ? "罐子" : "Pot",
            ("statue", "Statues") => chinese ? "雕像" : "Statue",
            (_, var observedName) => observedName
        };
        string status = marker.Status switch
        {
            "judging" when marker.MarkerStatus != "" => chinese ? "正在复核" : "Re-evaluating",
            "judging" => chinese ? "正在判断" : "Evaluating",
            "take" when marker.Reason == "on_route" => chinese ? "路过时拿" : "Pick up if passing",
            "take" when marker.Reason == "useful_upgrade" => chinese ? "值得绕路" : "Worth a detour",
            "take" => chinese ? "准备获取" : "Selected",
            "later" => chinese ? "暂缓获取" : "Deferred",
            "pass" => chinese ? "已略过" : "Skipped",
            "hazard" => chinese ? "有危险" : "Hazard",
            "executing" => chinese ? "正在处理" : "In progress",
            "collected" => chinese ? "已获取" : "Collected",
            "harvested" => chinese ? "已采下" : "Harvested",
            "failed" => chinese ? "未能获取" : "Collection failed",
            "left_range" => chinese ? "已离开观察范围" : "Out of observation range",
            _ => chinese ? "发现，等待判断" : "Spotted, awaiting evaluation"
        };
        string reason = marker.Reason switch
        {
            "on_route" when marker.Status == "take" => "",
            "low_cost" or "on_route" => chinese ? "顺路" : "On the way",
            "useful_loot" or "useful_upgrade" => chinese ? "可能有用" : "Potential upgrade",
            "temporary_risk" => chinese ? "目前有风险" : "Temporary risk",
            "competing_work" => chinese ? "优先处理当前任务" : "Current task takes priority",
            "player_reserved" => chinese ? "按玩家要求保留" : "Reserved by player",
            "detour_cost" => chinese ? "绕路代价高" : "Costly detour",
            "unsafe_approach" => chinese ? "接近有危险" : "Unsafe approach",
            "low_value" => chinese ? "当前收益低" : "Low benefit",
            "observed_route_hazard" => chinese ? "路线附近有危险" : "Hazard near the route",
            "no_open_approach" => chinese ? "未找到可直接到达的站位" : "No open approach found",
            "no_route_estimate" => chinese ? "搜索范围内没有路线估价" : "No route estimate within search budget",
            "locked" => chinese ? "上锁" : "Locked",
            "protected_location" => chinese ? "该位置受保护" : "Protected location",
            "no_pickaxe" => chinese ? "没有可用的镐" : "No usable pickaxe",
            "inventory_full" => chinese ? "背包已满" : "Inventory full",
            "no_longer_available" => chinese ? "目标已消失" : "Target no longer available",
            "decision_unavailable" => chinese ? "暂时无法作出判断" : "Decision unavailable",
            "verified_transfer" => chinese ? "已核对入包" : "Inventory transfer verified",
            "pickup_unverified" => chinese ? "尚未确认入包" : "Pickup unconfirmed",
            "no_verified_effect" => chinese ? "未确认获取" : "Collection not verified",
            null or "" or "observed" or "decision_pending" or "outside_observation" or "model_choice" or "passing_detour" => "",
            _ => marker.Reason
        };
        string quantity = marker.Quantity > 1 ? $" ×{marker.Quantity}" : "";
        return string.IsNullOrEmpty(reason) ? $"{name}{quantity} · {status}" : $"{name}{quantity} · {status} · {reason}";
    }
}
