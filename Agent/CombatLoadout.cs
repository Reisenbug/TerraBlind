using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using Terraria;
using Terraria.ID;
using Terraria.ModLoader;

namespace TerraBlind;

public static class CombatLoadout
{
    sealed record AmmoUse(int Weapon, int Ammo);
    static readonly ConditionalWeakTable<Player, AmmoUse> lastAmmoUse = new();
    sealed class ActorState
    {
        public int PreferredType;
        public int AmmoFallbackType;
        public bool ContextualPreference;
        public long contextualChoiceExpires;
        public string preferenceNode;
        public (int Type, int Fallback, bool Contextual) preferenceBeforeNode;
    }

    static readonly HostedAgentState<ActorState> actorStates = new();
    static ActorState BotState => actorStates.For(NativeAgent.TaskActor);

    public static ref int PreferredType => ref BotState.PreferredType;
    public static ref int AmmoFallbackType => ref BotState.AmmoFallbackType;
    internal static ref bool ContextualPreference => ref BotState.ContextualPreference;
    static ref long contextualChoiceExpires => ref BotState.contextualChoiceExpires;
    static ref string preferenceNode => ref BotState.preferenceNode;
    static ref (int Type, int Fallback, bool Contextual) preferenceBeforeNode => ref BotState.preferenceBeforeNode;

    internal static void SetPreference(int type, int fallback, bool contextual, string node = null)
    {
        ExpireNodePreference(node);
        if (node != null && preferenceNode == null)
            preferenceBeforeNode = (PreferredType, AmmoFallbackType, ContextualPreference);
        preferenceNode = node;
        (PreferredType, AmmoFallbackType, ContextualPreference) = (type, fallback, contextual);
        contextualChoiceExpires = contextual && type > 0 ? (long)Main.GameUpdateCount + 120 : 0;
    }

    internal static void ChooseContextually(int type)
    {
        if (type <= 0 || PreferredType != 0 && !ContextualPreference) return;
        PreferredType = type;
        ContextualPreference = true;
        contextualChoiceExpires = (long)Main.GameUpdateCount + 120;
    }

    internal static void ConfirmContextualUse(int type)
    {
        if (!ContextualPreference || type != PreferredType || contextualChoiceExpires <= Main.GameUpdateCount) return;
        contextualChoiceExpires = 0;
        DiagLog.Write($"[combat_weapon_used] type={type} tick={Main.GameUpdateCount}");
    }

    internal static void ExpireNodePreference(string currentNode)
    {
        if (preferenceNode == null || preferenceNode == currentNode) return;
        (PreferredType, AmmoFallbackType, ContextualPreference) = preferenceBeforeNode;
        contextualChoiceExpires = 0;
        preferenceNode = null;
    }

    public static bool Usable(Item item) => item != null && !item.IsAir && item.damage > 0 && item.ammo == 0
        && item.pick == 0 && item.axe == 0 && item.hammer == 0;

    internal static bool HasDistanceOption(Player player) => player.inventory.Take(50).Any(item =>
        Usable(item) && item.shoot > 0 && !item.consumable
        && (!ContentSamples.ProjectilesByType.TryGetValue(item.shoot, out var shot)
            || shot.aiStyle is not (ProjAIStyleID.ShortSword or ProjAIStyleID.Spear))
        && CanUse(player, item));

    public static bool CanUse(Player player, Item item)
    {
        if (!Usable(item) || item.mana * player.manaCost > player.statMana) return false;
        int shot = item.shoot;
        if (item.useAmmo > 0 && !player.PickAmmo(item, out shot, out _, out _, out _, out _, dontConsume: true)) return false;
        return FightCoordinator.SelfBlastSize(shot) == Microsoft.Xna.Framework.Vector2.Zero;
    }

    static Item PreferredWeapon(Player player) => player.inventory.Take(50)
        .FirstOrDefault(item => Usable(item) && item.type == PreferredType);

    internal static void RecordAmmoUse(Player player, Item weapon, Item ammo)
        => lastAmmoUse.AddOrUpdate(player, new AmmoUse(weapon.type, ammo.type));

    internal static JsonObject AmmoSupply(Player player)
    {
        lastAmmoUse.TryGetValue(player, out var previous);
        Item weapon = PreferredType == 0 || ContextualPreference ? player.HeldItem : PreferredWeapon(player);
        if (weapon == null && PreferredType > 0 && !ContextualPreference) ContentSamples.ItemsByType.TryGetValue(PreferredType, out weapon);
        if (previous != null && (PreferredType == 0 || ContextualPreference)
            && (!Usable(weapon) || weapon.useAmmo <= 0 && !weapon.consumable))
            weapon = player.inventory.Take(50).FirstOrDefault(item => Usable(item) && item.type == previous.Weapon);
        if (!Usable(weapon) || weapon.useAmmo <= 0 && !weapon.consumable) return null;
        var stocks = weapon.useAmmo > 0 ? player.inventory.Take(58)
            .Where(item => !item.IsAir && ItemLoader.CanChooseAmmo(weapon, item, player)).ToArray()
            : player.inventory.Take(50).Where(item => !item.IsAir && item.type == weapon.type).ToArray();
        if (stocks.Any(item => !item.consumable)) return null;
        if (weapon.useAmmo > 0 && stocks.Length == 0 && player.HasAmmo(weapon)) return null;
        var supply = new JsonObject { ["weapon_type"] = weapon.type, ["weapon"] = weapon.Name, ["ammo_family"] = weapon.useAmmo,
            ["units"] = stocks.Sum(item => item.stack), ["fallback_weapon_type"] = AmmoFallbackType };
        if (weapon.useAmmo > 0)
        {
            var candidates = new[] { weapon.useAmmo, previous?.Weapon == weapon.type ? previous.Ammo : 0 }
                .Where(type => type > 0 && ContentSamples.ItemsByType.TryGetValue(type, out var item)
                    && item.ammo == weapon.useAmmo && ItemLoader.CanChooseAmmo(weapon, item, player)).Distinct();
            supply["ammo_item_types"] = JsonSerializer.SerializeToNode(candidates);
        }
        return supply;
    }

    public static int Select(Player player, NPC target = null, bool allowPickaxeFallback = false)
        => Select(player, target, allowPickaxeFallback, allowAlternative: false);

    internal static int Select(Player player, NPC target, bool allowPickaxeFallback, bool allowAlternative)
    {
        bool contextual = target != null && (PreferredType == 0 || ContextualPreference);
        int chosen = contextual && contextualChoiceExpires > Main.GameUpdateCount ? PreferredType : 0;
        int preferred = contextual ? 0 : PreferredType;
        if (preferred > 0 && AmmoFallbackType > 0)
        {
            var weapon = PreferredWeapon(player);
            if (weapon == null && ContentSamples.ItemsByType.TryGetValue(preferred, out var original) && original.consumable
                || weapon?.useAmmo > 0 && !player.HasAmmo(weapon)) preferred = AmmoFallbackType;
        }
        int best = -1;
        float bestScore = 0;
        bool hasWeapon = false;
        for (int slot = 0; slot < 50; slot++)
        {
            if (slot == 10 && best >= 0 && !contextual && (!allowAlternative || preferred == 0)) break;
            var item = player.inventory[slot];
            if (!CanUse(player, item)) continue;
            hasWeapon = true;
            if (target != null && !FightCoordinator.CanHitTarget(player, item, target.Center, target.width / 2f)) continue;
            if (chosen > 0 && item.type == chosen) return slot;
            if (preferred > 0)
            {
                if (item.type == preferred) return slot;
                if (!allowAlternative) continue;
                if (slot >= 10 && best is >= 0 and < 10) continue;
            }
            float score = contextual ? EstimateDamage(player, item, target).PerSecond : player.GetWeaponDamage(item);
            var previous = best < 0 ? null : player.inventory[best];
            if (previous == null || (contextual
                ? score > bestScore || score == bestScore && (previous.consumable && !item.consumable
                    || previous.consumable == item.consumable && item.type == PreferredType)
                : previous.consumable && !item.consumable || previous.consumable == item.consumable && score > bestScore))
            {
                best = slot;
                bestScore = score;
            }
        }
        if (best >= 0 || !allowPickaxeFallback || hasWeapon || preferred > 0 || target == null) return best;
        for (int slot = 0; slot < 50; slot++)
        {
            if (slot == 10 && best >= 0) break;
            var pickaxe = player.inventory[slot];
            if (pickaxe == null || pickaxe.IsAir || pickaxe.pick <= 0 || pickaxe.damage <= 0
                || !FightCoordinator.CanHitTarget(player, pickaxe, target.Center, target.width / 2f)) continue;
            if (best < 0 || player.GetWeaponDamage(pickaxe) > player.GetWeaponDamage(player.inventory[best])) best = slot;
        }
        return best;
    }

    internal static (int PerHit, float PerSecond) EstimateDamage(Player player, Item item, NPC target)
    {
        int damage = player.GetWeaponDamage(item);
        if (item.useAmmo > 0 && !player.PickAmmo(item, out _, out _, out damage, out _, out _, dontConsume: true))
            return (0, 0);
        var modifiers = target.GetIncomingStrikeModifiers(item.DamageType, System.Math.Sign(target.Center.X - player.Center.X));
        modifiers.ArmorPenetration += player.GetWeaponArmorPenetration(item);
        int hit = modifiers.GetDamage(damage, crit: false);
        if (item.useTime <= 0 || item.useAnimation <= 0) return (hit, 0);
        int use = CombinedHooks.TotalUseTime(item.useTime, player, item);
        int animation = CombinedHooks.TotalAnimationTime(item.useAnimation, player, item);
        int shots = (animation - 1) / use + 1;
        if (item.useLimitPerAnimation is int limit) shots = System.Math.Min(shots, limit);
        int duration = System.Math.Max(animation, shots * use) + item.reuseDelay;
        return (hit, 60f * hit * shots / System.Math.Max(1, duration));
    }

    public static int ReadySlot(Player player, int slot)
    {
        if (slot < 10) return slot;
        if (player != Main.LocalPlayer || player.itemAnimation != 0 || player.itemTime != 0
            || ItemUseCoordinator.IsActive || PlaceAnywhere.IsRunning) return -1;
        int destination = -1;
        for (int i = 9; i >= 0; i--)
        {
            var item = player.inventory[i];
            if (i == player.selectedItem || item.favorited) continue;
            if (item.IsAir) { destination = i; break; }
            if (destination < 0) destination = i;
        }
        if (destination < 0) return -1;
        PvpInventory.SwapSlots(slot, destination);
        return destination;
    }
}
