using System;
using System.Collections.Generic;

namespace TerraBlind;

internal sealed class BossSequence
{
    const int Capacity = 128;
    readonly List<(float State, int Duration)> runs = new(Capacity);
    ulong last, since;
    float prediction;
    int duration, matches;

    internal void Observe(ulong tick, float state)
    {
        if (runs.Count != 0 && tick == last) return;
        if (tick != last + 1 || !float.IsFinite(state)) runs.Clear();
        last = tick;
        if (!float.IsFinite(state)) return;
        if (runs.Count != 0)
        {
            if (runs[^1].State == state) return;
            runs[^1] = (runs[^1].State, (int)(tick - since));
            if (runs.Count == Capacity) runs.RemoveAt(0);
        }
        since = tick;
        runs.Add((state, 0));
        Learn();
    }

    void Learn()
    {
        matches = 0;
        int end = runs.Count - 1;
        Span<int> lengths = stackalloc int[end];
        int longest = 0, repeated = 0;
        for (int i = 0; i < end; i++)
        {
            int n = 0;
            while (n <= i && runs[i - n].State == runs[end - n].State) n++;
            lengths[i] = n;
            repeated = Math.Max(repeated, Math.Min(n, longest));
            longest = Math.Max(longest, n);
        }
        if (repeated == 0) return;

        // All occurrences of the longest repeated suffix must agree on the next state.
        int count = 0, min = int.MaxValue, max = 0;
        long total = 0;
        for (int i = 0; i < end; i++)
        {
            if (lengths[i] < repeated) continue;
            float next = runs[i + 1].State;
            if (count > 0 && next != prediction) return;
            prediction = next;
            count++;
            min = Math.Min(min, runs[i].Duration);
            max = Math.Max(max, runs[i].Duration);
            total += runs[i].Duration;
        }
        if (max - min > Math.Max(2, min / 5)) return;
        matches = count;
        duration = (int)((total + count / 2) / count);
    }

    internal bool Predict(out float next, out int inTicks, out int support)
    {
        int age = (int)(last - since);
        bool known = runs.Count > 0 && matches > 0 && age < duration;
        next = known ? prediction : default;
        inTicks = known ? duration - age : 0;
        support = known ? matches : 0;
        return known;
    }
}
