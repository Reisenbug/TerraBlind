using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Xna.Framework;
using Microsoft.Xna.Framework.Graphics;
using Terraria;
using Terraria.GameContent;
using Terraria.ID;
using Terraria.Localization;

namespace TerraBlind;

internal static class BattleJournal
{
    sealed record Sample(int X, int Y, int BossX, int BossY);
    sealed record Hit(int Tick, string Source, int Damage, string Target, string Move, int X, int Y, List<Sample> Trail);
    sealed record Forecast(int Tick, string Attack, bool Correct);

    sealed class Entry
    {
        public string Key { get; set; }
        public string Name { get; set; }
        public int Mode { get; set; }
        public string Note { get; set; } = "";
        public int Encounters { get; set; }
        public int Kills { get; set; }
        public int Deaths { get; set; }
        public float ChargeSpeed { get; set; }
        public List<string> Effects { get; set; } = new();
        public int Predictions { get; set; }
        public int Matched { get; set; }
        public List<Forecast> Evidence { get; set; } = new();
        public Report Latest { get; set; }
    }

    sealed class Report
    {
        public string Result { get; set; } = "Interrupted";
        public int Ticks { get; set; }
        public int Switches { get; set; }
        public int Predictions { get; set; }
        public int Matched { get; set; }
        public Dictionary<string, int[]> Damage { get; set; } = new();
        public List<Hit> Hits { get; set; } = new();
    }

    sealed class Book
    {
        readonly string file;
        internal List<Entry> Entries = new();
        internal Entry Active;
        internal NPC Boss;
        internal ulong Start, Last;
        internal int Target;
        internal readonly Queue<Sample> Trail = new();
        internal (ulong Due, float Before, float Expected, string Name)? Pending;

        internal Book(Player player)
        {
            var id = HostedBot.Identity(player);
            if (id == null) return;
            var folder = HostedBot.IsSwarm(player) ? NativeAgent.DirectoryFor(id) : HostedWorldStore.CharacterFolder(id);
            if (folder == null) return;
            file = Path.Combine(folder, "bestiary.json");
            try
            {
                if (File.Exists(file)) Entries = JsonSerializer.Deserialize<List<Entry>>(File.ReadAllText(file)) ?? new();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
            {
                DiagLog.Write("[bestiary] read failed " + e.Message);
                file = null;
            }
        }

        internal bool Save()
        {
            if (file == null) return false;
            try { CodexAgent.WriteSessionFile(file, JsonSerializer.Serialize(Entries)); return true; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { DiagLog.Write("[bestiary] write failed " + e.Message); return false; }
        }

        internal void StartFight(NPC boss)
        {
            var key = (boss.ModNPC?.FullName ?? "Terraria/" + boss.type) + "/" + Main.GameMode;
            Active = Entries.Find(e => e.Key == key) ?? new Entry { Key = key, Mode = Main.GameMode };
            Entries.Remove(Active);
            Entries.Insert(0, Active);
            Active.Name = boss.FullName;
            Active.Encounters++;
            Active.Evidence.Clear();
            Active.Latest = new Report();
            Start = Main.GameUpdateCount;
            Boss = boss;
            Target = boss.target;
            Pending = null;
            Trail.Clear();
        }

        internal void Finish(string result)
        {
            if (Active == null) return;
            if (result == "Death") Active.Deaths++;
            if (result == "Kill") Active.Kills++;
            Active.Latest.Result = result;
            Boss = null;
            Active = null;
            Save();
        }
    }

    static readonly ConditionalWeakTable<Player, Book> books = new();
    static Book For(Player p) => p == null ? null : books.GetValue(p, player => new Book(player));
    static Entry Get(Player p, int index) => For(p)?.Entries.ElementAtOrDefault(index);
    internal static int Count(Player p) => For(p)?.Entries.Count ?? 0;
    internal static string Key(Player p, int index) => Get(p, index)?.Key ?? "";
    internal static string Note(Player p, int index) => Get(p, index)?.Note ?? "";
    internal static bool SetNote(Player p, int index, string text)
    {
        if (Get(p, index) is not { } entry || text == null || text.Length > 240) return false;
        var previous = entry.Note;
        entry.Note = text.Trim();
        if (For(p).Save()) return true;
        entry.Note = previous;
        return false;
    }

    internal static bool Forget(Player p, int index)
    {
        if (Get(p, index) is not { } entry) return false;
        var book = For(p);
        book.Entries.RemoveAt(index);
        if (book.Save()) return true;
        book.Entries.Insert(index, entry);
        return false;
    }

    internal static void End(Player p, string result)
    {
        if (p != null && books.TryGetValue(p, out var book)) book.Finish(result);
    }

    internal static void Killed(NPC npc)
    {
        if (!npc.boss) return;
        foreach (var player in HostedBot.Players)
            if (books.TryGetValue(player, out var book) && book.Boss == npc) book.Finish("Kill");
    }

    internal static void Observe(Player p, NPC boss, string expected, float next, int eta, int charge, ChargePattern charges)
    {
        if (!HostedBot.IsHosted(p) || !boss.boss) return;
        var book = For(p);
        ulong now = Main.GameUpdateCount;
        if (book.Boss != boss)
        {
            book.Finish("BossGone");
            book.StartFight(boss);
        }
        if (book.Last == now) return;
        if (book.Last + 1 != now) book.Pending = null;
        book.Last = now;
        var entry = book.Active;
        var report = entry.Latest;
        report.Ticks = (int)(now - book.Start);
        if (boss.target != book.Target) { report.Switches++; book.Target = boss.target; }
        if (now % 3 == 0)
        {
            book.Trail.Enqueue(Position(p, boss));
            if (book.Trail.Count > 30) book.Trail.Dequeue();
        }
        if (now % 15 == 0) BossEvents.For(boss).Collect(entry.Effects);

        if (book.Pending is { } prediction && (boss.ai[0] != prediction.Before || now >= prediction.Due + 2))
        {
            int error = (int)((long)now - (long)prediction.Due);
            bool correct = boss.ai[0] == prediction.Expected && Math.Abs(error) <= 1;
            report.Predictions++;
            entry.Predictions++;
            if (correct) { entry.Matched++; report.Matched++; }
            if (correct && prediction.Name == null) entry.ChargeSpeed = charges.Speed;
            entry.Evidence.Insert(0, new((int)(prediction.Due - book.Start), prediction.Name, correct));
            if (entry.Evidence.Count > 16) entry.Evidence.RemoveAt(16);
            book.Pending = null;
        }
        if (expected != null && eta == 12)
            book.Pending = (now + 12, boss.ai[0], next, expected);
        else if (charge == 12)
            book.Pending = (now + 12, boss.ai[0], charges.LaunchState, null);
    }

    static Sample Position(Player p, NPC boss) => new((int)p.Center.X, (int)p.Center.Y, (int)boss.Center.X, (int)boss.Center.Y);

    internal static void Hurt(Player p, Player.HurtInfo info)
    {
        if (!books.TryGetValue(p, out var book) || book.Active == null || book.Last + 5 < Main.GameUpdateCount) return;
        var report = book.Active.Latest;
        var reason = info.DamageSource;
        Entity attacker = null;
        string source = "";
        if ((uint)reason.SourceProjectileLocalIndex < Main.maxProjectiles)
        {
            var shot = Main.projectile[reason.SourceProjectileLocalIndex];
            if (shot.type == reason.SourceProjectileType) { source = shot.Name; attacker = shot; }
        }
        else if ((uint)reason.SourceNPCIndex < Main.maxNPCs)
        {
            var npc = Main.npc[reason.SourceNPCIndex];
            source = npc.FullName;
            attacker = npc;
        }
        var boss = book.Boss;
        string target = (uint)boss.target < Main.maxPlayers && Main.player[boss.target].active ? Main.player[boss.target].name : "";
        var trail = book.Trail.ToList();
        trail.Add(Position(p, boss));
        var location = attacker?.Center ?? p.Center;
        report.Hits.Insert(0, new((int)(Main.GameUpdateCount - book.Start), source, info.Damage, target,
            p.velocity.X.ToString("0.0") + ", " + p.velocity.Y.ToString("0.0"), (int)location.X, (int)location.Y, trail));
        if (report.Hits.Count > 16) report.Hits.RemoveAt(16);
        if (!report.Damage.TryGetValue(source, out var total)) report.Damage[source] = total = new int[2];
        total[0]++;
        total[1] += info.Damage;
    }

    internal static string Guidance(Player p, NPC boss)
    {
        if (!books.TryGetValue(p, out var book) || book.Boss != boss || book.Active is not { } e ||
            e.Note.Length == 0 || !book.Entries.Contains(e)) return "";
        return "\nPlayer advice for this boss (unverified): " + e.Note;
    }

    static string L(string key, params object[] values) => Language.GetTextValue("Mods.TerraBlind.Journal." + key, values);
    static string Known(string name) => string.IsNullOrWhiteSpace(name) ? L("Unknown") : name;
    internal static string Title(Player p, int index) => Get(p, index) is { } e
        ? e.Name + " · " + L("Mode" + e.Mode) : "";
    internal static int HitCount(Player p, int index) => Get(p, index)?.Latest.Hits.Count ?? 0;
    static Hit HitAt(Player p, int index, int hit) => Get(p, index)?.Latest.Hits.ElementAtOrDefault(hit);
    internal static string HitLabel(Player p, int index, int hit) => HitAt(p, index, hit) is { } h
        ? $"{h.Tick / 60f:0.0}s   −{h.Damage} HP" : "";
    internal static string HitText(Player p, int index, int hit)
    {
        if (HitAt(p, index, hit) is not { } h) return "";
        string result = L("Hit", Known(h.Source), Known(h.Target), h.Move);
        var recent = Get(p, index).Evidence.FirstOrDefault(f => f.Tick <= h.Tick && h.Tick - f.Tick <= 36);
        if (recent != null)
            result += "\n" + L("Before", h.Tick - recent.Tick, recent.Attack ?? L("Charge"), L(recent.Correct ? "Correct" : "Miss"));
        return result;
    }

    internal static string Text(Player p, int index, bool report, bool detail)
    {
        if (Get(p, index) is not { } e) return "";
        var r = e.Latest;
        var lines = new List<string>();
        if (report)
        {
            lines.Add(L(For(p).Active == e ? "Live" : r.Result) + $"  ·  {r.Ticks / 60f:0.0}s");
            lines.Add(L("Switches", r.Switches));
            if (r.Predictions > 0) lines.Add(L("Prediction", r.Matched, r.Predictions));
            lines.Add(L("Damage"));
            if (r.Damage.Count == 0) lines.Add(L("None"));
            foreach (var pair in r.Damage.OrderByDescending(x => x.Value[1]))
                lines.Add($"{Known(pair.Key)}  ×{pair.Value[0]}   −{pair.Value[1]} HP");
        }
        else
        {
            lines.Add(L("Record", e.Encounters, e.Kills, e.Deaths));
            if (e.ChargeSpeed > 0) lines.Add(L("Speed", e.ChargeSpeed));
            if (e.Predictions > 0) lines.Add(L("Prediction", e.Matched, e.Predictions));
            lines.Add(L("Observed"));
            if (e.Effects.Count == 0) lines.Add(L("None"));
            else lines.AddRange(e.Effects);
            lines.Add(L("Taught"));
            lines.Add(e.Note.Length == 0 ? L("None") : e.Note);
        }
        if (detail)
        {
            lines.Insert(0, L("Evidence"));
            if (e.Evidence.Count == 0) lines.Insert(1, L("None"));
            lines.InsertRange(1, e.Evidence.Select(item =>
                $"{item.Tick / 60f:0.0}s  {L(item.Correct ? "Correct" : "Miss")}  {item.Attack ?? L("Charge")}"));
        }
        return string.Join("\n", lines);
    }

    internal static string Context(Player p, int index = 0)
    {
        if (Get(p, index) is not { } e) return "";
        var r = e.Latest;
        return JsonSerializer.Serialize(new {
            boss = e.Name, mode = e.Mode, result = For(p).Active == e ? "ongoing" : r.Result,
            observed = e.Effects.TakeLast(6), player_advice_unverified = e.Note,
            recent_predictions = e.Evidence.Take(5).Select(f => new { due_tick = f.Tick, attack = f.Attack ?? "Charge", matched = f.Correct }),
            timing = new { checked_count = r.Predictions, matched_within_one_tick = r.Matched, lead_ticks = 12 },
            last_hits = r.Hits.Take(4).Select(h => new { tick = h.Tick, source = h.Source, damage = h.Damage,
                boss_target_at_hit = h.Target, velocity_px_per_tick = h.Move }),
            limits = "Boss target is not necessarily the attack target. Do not infer intent or reason for a hit without evidence."
        });
    }

    internal static void DrawHit(SpriteBatch batch, Rectangle area, Player player, int index, int hit, float progress)
    {
        var h = HitAt(player, index, hit);
        if (h == null || h.Trail.Count == 0 || area.Width < 24 || area.Height < 24) return;
        var texture = TextureAssets.MagicPixel.Value;
        batch.Draw(texture, area, new Color(8, 18, 39, 235));
        int left = h.X, right = h.X, top = h.Y, bottom = h.Y;
        foreach (var sample in h.Trail)
        {
            left = Math.Min(left, Math.Min(sample.X, sample.BossX));
            top = Math.Min(top, Math.Min(sample.Y, sample.BossY));
            right = Math.Max(right, Math.Max(sample.X, sample.BossX));
            bottom = Math.Max(bottom, Math.Max(sample.Y, sample.BossY));
        }
        float scale = Math.Min((area.Width - 20f) / Math.Max(64, right - left), (area.Height - 20f) / Math.Max(64, bottom - top));
        void Dot(int x, int y, int radius, Color color)
        {
            int cx = area.Center.X + (int)((x - (left + right) / 2) * scale);
            int cy = area.Center.Y + (int)((y - (top + bottom) / 2) * scale);
            batch.Draw(texture, new Rectangle(cx - radius, cy - radius, radius * 2, radius * 2), color);
        }
        int frame = (int)Math.Round(Math.Clamp(progress, 0, 1) * (h.Trail.Count - 1));
        for (int i = 0; i <= frame; i++)
        {
            var s = h.Trail[i];
            float alpha = i == frame ? 1 : .45f;
            Dot(s.BossX, s.BossY, i == frame ? 5 : 2, Color.Orange * alpha);
            Dot(s.X, s.Y, i == frame ? 4 : 2, Color.Cyan * alpha);
        }
        if (frame == h.Trail.Count - 1) Dot(h.X, h.Y, 3, Color.Red);
    }
}
