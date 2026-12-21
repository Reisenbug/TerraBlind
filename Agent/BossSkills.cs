using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.Xna.Framework;
using Terraria;
using Move = TerraBlind.ScriptLibrary.WeaponMove;

namespace TerraBlind;

internal sealed class BossSkills
{
    internal static JsonArray Equipment(Player p) => new(Enumerable.Range(0, 10).Select(i =>
        !p.armor[i].IsAir && p.IsItemSlotUnlockedAndUsable(i) ? JsonValue.Create(ActionObservation.WeaponKey(p.armor[i])) : null).ToArray());

    internal static (JsonArray Gear, JsonObject Trial, string SavePath) Loadout() =>
        (Equipment(Main.LocalPlayer), ModInputSystem.LastTrial(Main.LocalPlayer), Main.SavePath);

    internal record Choice(Move Move, int Mirror, int Boss, int Version);
    static Task<Move[]> loading;
    static int version = -1;
    readonly Dictionary<(string, string), ulong> ready = new();
    Choice queued, active, tapping;
    ulong expires, lastFrame, tapStart;
    int remaining;

    static bool Equipped(Player p, Move move) => move.Source switch
    {
        "weapon" => ActionObservation.WeaponKey(p.HeldItem) == move.Weapon && Combat.Enabled && AgentPermissions.Attack,
        "armor_set" => ScriptLibrary.Set(Equipment(p)) == move.Weapon,
        "accessory" => Equipment(p).Skip(3).Any(n => n?.ToString() == move.Weapon),
        _ => false
    };

    static (string, string) Group(Move m) => (m.Weapon, m.Key ?? (m.Secondary ? "secondary" : "primary"));
    static Vector2 Shift(Choice c) => new(c.Move.Dx * c.Mirror, c.Move.Dy);

    static bool Clear(Player p, Choice c)
    {
        Vector2 delta = Shift(c);
        int count = (int)Math.Ceiling(delta.Length() / 8f);
        for (int i = 1; i <= count; i++)
        {
            Vector2 pos = p.position + delta * (i / (float)count);
            if (!WorldGen.InWorld((int)pos.X / 16, (int)pos.Y / 16, 3) ||
                !AgentTools.Control.BoundsAllowed(ControlBehavior.Dodge, pos.X / 16, pos.Y / 16, p.width / 16f, p.height / 16f)
                || Collision.SolidCollision(pos, p.width, p.height) || Collision.LavaCollision(pos, p.width, p.height)) return false;
        }
        return true;
    }

    internal JsonObject Options(Player p, NPC boss, Dictionary<string, Choice> choices, ref string facts)
    {
        if (version != ScriptLibrary.CombatVersion)
        {
            version = ScriptLibrary.CombatVersion;
            var library = new ScriptLibrary(Path.Combine(Main.SavePath, "TerraBlindAgent", "programs"));
            loading = Task.Run(() =>
            {
                try { return library.CombatMoves(); }
                catch (Exception e)
                {
                    DiagLog.Write("[boss_skill] load failed: " + e.Message);
                    return Array.Empty<Move>();
                }
            });
        }
        if (!loading.IsCompletedSuccessfully) return null;
        JsonObject criteria = null;
        foreach (var m in loading.Result)
        {
            if (!Equipped(p, m)) continue;
            if (m.Key == "passive") { facts += $"\nEquipped passive ({m.Program}): {m.Effect}"; continue; }
            ulong now = Main.GameUpdateCount;
            if (ready.TryGetValue(Group(m), out ulong next) && next > now)
            {
                facts += $"\n{m.Program} {Group(m).Item2} estimated cooldown {next-now} ticks.";
                continue;
            }
            if (active != null || tapping != null || queued != null) continue;
            for (int mirror = 1; mirror >= (m.AimX == 0 ? 1 : -1) && choices.Count < 63; mirror -= 2)
            {
                var c = new Choice(m, mirror, boss.whoAmI, version);
                if (!Clear(p, c)) continue;
                string id = "move" + choices.Count;
                var delta = Shift(c);
                string info = $"{m.Program} {Group(m).Item2}: {m.Effect}. Estimated cooldown {m.Cooldown} ticks.";
                if (m.Source == "weapon")
                {
                    var end = p.Center + delta;
                    var crossed = new List<int>();
                    foreach (var npc in Main.ActiveNPCs)
                    {
                        if (npc.friendly || npc.dontTakeDamage) continue;
                        float distance = 0;
                        if (Collision.CheckAABBvLineCollision(npc.position, npc.Size, p.Center, end, p.width, ref distance))
                            crossed.Add(npc.whoAmI);
                    }
                    info += $" Aim px ({m.AimX*mirror:F0},{m.AimY:F0}), mirrored={mirror < 0}. Trial-based displacement px ({delta.X:F0},{delta.Y:F0}), estimated end relative to boss px ({end.X-boss.Center.X:F0},{end.Y-boss.Center.Y:F0}); straight path crosses NPC IDs [{string.Join(",", crossed)}], boss={boss.whoAmI}. Trial damage {m.Damage}, tick/damage pairs [{string.Join(",", m.Hits)}].";
                }
                choices[id] = c;
                criteria ??= new JsonObject { ["normal"] = "Continue ordinary aiming and attacks." };
                criteria[id] = info;
            }
        }
        return criteria == null ? null : new JsonObject { ["type"] = "choice", ["criteria"] = criteria,
            ["instructions"] = "Select one learned technique or normal. Consider crossing targets, delayed damage, landing and incoming attacks. Trials are estimates, not guaranteed hits or invulnerability. Keep evading." };
    }

    internal void Select(Choice choice, int ttl)
    {
        queued = choice;
        expires = Main.GameUpdateCount + (ulong)ttl;
    }

    internal void Reset() => queued = active = tapping = null;

    internal static bool Valid(Player p, Choice c, int boss) => c.Version == ScriptLibrary.CombatVersion &&
        c.Boss == boss && Equipped(p, c.Move);

    bool Available(Player p, int boss) => queued != null && Main.GameUpdateCount <= expires && Valid(p, queued, boss)
        && ready.GetValueOrDefault(Group(queued.Move)) <= Main.GameUpdateCount && Clear(p, queued);

    void Started(Player p)
    {
        var move = queued.Move;
        ready[Group(move)] = Main.GameUpdateCount + (ulong)move.Cooldown;
        DiagLog.Write($"[boss_skill] actor={p.whoAmI} decision={move.Program}@{move.Revision} input={Group(move).Item2} mirror={queued.Mirror} tick={Main.GameUpdateCount}");
        queued = null;
    }

    internal void Gear(Player p, int boss)
    {
        ulong now = Main.GameUpdateCount;
        if (queued != null && (now > expires || !Valid(p, queued, boss) || !Clear(p, queued))) queued = null;
        if (queued?.Move.Source is "armor_set" or "accessory" && Available(p, boss))
        {
            if (queued.Move.Key is "up" or "down")
            {
                tapping = queued;
                tapStart = now;
            }
            else if (!ModInputSystem.TryCombatKey(p, queued)) return;
            Started(p);
        }
        if (tapping == null) return;
        ulong age = now - tapStart;
        if (!Valid(p, tapping, boss) || age > (ulong)tapping.Move.Hold) { tapping = null; return; }
        bool press = age == 0 || age == (ulong)tapping.Move.Hold;
        p.controlUp = press && tapping.Move.Key == "up";
        p.controlDown = press && tapping.Move.Key == "down";
        if (age == (ulong)tapping.Move.Hold) tapping = null;
    }

    internal bool Attack(Player p, int boss, out Vector2 target)
    {
        target = p.Center;
        ulong now = Main.GameUpdateCount;
        if (active != null && (lastFrame + 1 != now || !Valid(p, active, boss))) active = null;
        if (active == null)
        {
            if (queued?.Move.Source != "weapon" || !Available(p, boss)) return false;
            if (p.itemAnimation > 0 || p.itemTime > 0 || !(queued.Move.Secondary ? p.releaseUseTile : p.releaseUseItem))
            {
                target = Main.npc[boss].Center;
                Cursor.AimPx(target.X, target.Y);
                return true;
            }
            active = queued;
            remaining = active.Move.Hold;
            Started(p);
        }
        var move = active.Move;
        target += new Vector2(move.AimX * active.Mirror, move.AimY);
        Cursor.AimPx(target.X, target.Y);
        lastFrame = now;
        if (remaining-- == 0) { active = null; return true; }
        p.controlUseTile = move.Secondary;
        p.controlUseItem = !move.Secondary;
        return true;
    }
}
