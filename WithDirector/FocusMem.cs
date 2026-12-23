namespace WithDirector;

// Recruitment focuses rewritten in memory (layout found, all 7 focuses of a live save matched the game).
// One focus = 0x148 bytes; S = its start:
// S+0x000 areas (begin,end,cap) of 8-byte pointers to competition rows
// S+0x030 scouts (begin,end,cap) of u32 = PersonReference id − 0x1000000
// S+0x048 an unknown u32 vector (left alone)
// S+0x128 focus id (u16), then 01 00 02 02, S+0x12e ability, S+0x12f potential (both 10 + 2 × stars)
// S+0x138 min age, S+0x139 max age
// Competition rows: row index = CompReference id & 0xFFFFFF, row address = base + index × 0x1b0, the row stores its own
// index as u32 at +8 (so the base comes from any known row).
// The focus list exists twice, byte for byte (which copy the game reads is not known), so both copies are written.
// Copies inside the focus screen's UI handlers have broken vectors and are skipped. Vectors are allocated to fit
// (cap == end): an area or scout can be replaced or removed, never added beyond the capacity.
// The game shows the values it had read before until its screens refresh.
internal static class FocusMem
{
    const int IdOff = 0x128, AbilityOff = 0x12e, PotentialOff = 0x12f, MinAgeOff = 0x138, MaxAgeOff = 0x139;
    const int AreasOff = 0x00, ScoutsOff = 0x30;
    const ulong RowStride = 0x1b0;

    internal sealed class Copy
    {
        public ulong S;
        public ulong AreasBegin, AreasEnd, AreasCap, ScoutsBegin, ScoutsEnd, ScoutsCap;
        public int AreaCap => (int)((AreasCap - AreasBegin) / 8);
        public int ScoutCap => (int)((ScoutsCap - ScoutsBegin) / 4);
    }

    static bool Sane(ulong b, ulong e, ulong c, int elem) =>
        b > 0x10000 && b < 0x7fff_0000_0000UL && e >= b && c >= e && (e - b) % (ulong)elem == 0 && (c - b) / (ulong)elem <= 64;

    // The live copies of focus `id`, found by its header (id, then 01 00 02 02) and checked by its vectors.
    internal static List<Copy> Locate(int id)
    {
        var res = new List<Copy>();
        if (!Mem.Attach()) return res;
        // the two bytes after the id vary (priority, 「他の採用フォーカスで見つけた結果を含む」…): try their combinations
        var hits = new List<ulong>();
        foreach (byte p in new byte[] { 0, 1, 2 })
            foreach (byte q in new byte[] { 0, 1 })
                hits.AddRange(Mem.Find(new byte[] { (byte)(id & 0xff), (byte)(id >> 8), p, q, 0x02, 0x02 }, 40));
        foreach (var hit in hits.Distinct())
        {
            if (ReadCopy(hit - IdOff) is not { } c) continue;
            if (!Sane(c.AreasBegin, c.AreasEnd, c.AreasCap, 8)) continue;
            if (c.ScoutsBegin != 0 && !Sane(c.ScoutsBegin, c.ScoutsEnd, c.ScoutsCap, 4)) continue;
            if (AreasArePointers(c)) res.Add(c);
        }
        return res;
    }

    static Copy ReadCopy(ulong s)
    {
        if (Mem.Read(s, 0x48) is not byte[] v) return null;
        ulong U(int o) => BitConverter.ToUInt64(v, o);
        return new Copy
        {
            S = s,
            AreasBegin = U(AreasOff), AreasEnd = U(AreasOff + 8), AreasCap = U(AreasOff + 16),
            ScoutsBegin = U(ScoutsOff), ScoutsEnd = U(ScoutsOff + 8), ScoutsCap = U(ScoutsOff + 16),
        };
    }

    // the areas must point at competition rows (a row stores its index at +8, a small number)
    static bool AreasArePointers(Copy c)
    {
        for (ulong a = c.AreasBegin; a < c.AreasEnd; a += 8)
            if (!(Mem.U64(a) is ulong row && Mem.U32(row + 8) is uint idx && idx < 100000)) return false;
        return true;
    }

    // The live copies of many focuses in one pass, each checked by its vectors and by the scouts it holds now (the
    // PersonReference ids FM lists for it): a copy whose scouts differ is not the focus. Locate tried six header forms,
    // one memory pass each, and missed the focuses whose header carried other bytes (15 of 23).
    // A market focus has no areas (an empty vector).
    internal static Dictionary<int, List<Copy>> LocateAll(IReadOnlyDictionary<int, HashSet<long>> scoutsNow)
    {
        var res = scoutsNow.Keys.ToDictionary(id => id, _ => new List<Copy>());
        if (!Mem.Attach()) return res;
        foreach (var (hit, id) in Mem.FindFocusHeaders(scoutsNow.Keys.ToList()))
        {
            if (ReadCopy(hit - IdOff) is not { } c) continue;
            bool noAreas = c.AreasBegin == 0 && c.AreasEnd == 0 && c.AreasCap == 0;
            if (!noAreas && !Sane(c.AreasBegin, c.AreasEnd, c.AreasCap, 8)) continue;
            if (c.ScoutsBegin == 0 || !Sane(c.ScoutsBegin, c.ScoutsEnd, c.ScoutsCap, 4) || c.ScoutsEnd == c.ScoutsBegin) continue;
            if (!AreasArePointers(c)) continue;
            int n = (int)((c.ScoutsEnd - c.ScoutsBegin) / 4);
            if (Mem.Read(c.ScoutsBegin, n * 4) is not byte[] held) continue;
            var ids = Enumerable.Range(0, n).Select(k => (long)BitConverter.ToUInt32(held, k * 4) + 0x1000000).ToHashSet();
            if (ids.SetEquals(scoutsNow[id])) res[id].Add(c);
        }
        return res;
    }

    // Competition row pointer for a CompReference id, from any known row in a copy.
    static ulong? RowPtr(Copy c, long compId)
    {
        if (c.AreasEnd <= c.AreasBegin) return null;
        if (Mem.U64(c.AreasBegin) is not ulong known || Mem.U32(known + 8) is not uint knownIdx) return null;
        ulong baseAddr = known - knownIdx * RowStride;
        ulong ptr = baseAddr + (ulong)(compId & 0xFFFFFF) * RowStride;
        return Mem.U32(ptr + 8) == (uint)(compId & 0xFFFFFF) ? ptr : null; // the row must confirm its own index
    }

    static byte[] B(ulong v) => BitConverter.GetBytes(v);
    static byte[] B(uint v) => BitConverter.GetBytes(v);

    internal static bool SetConditions(List<Copy> copies, int minAge, int maxAge, double ability, double potential)
    {
        byte ab = (byte)(10 + 2 * ability), pot = (byte)(10 + 2 * potential);
        bool ok = copies.Count > 0;
        foreach (var c in copies)
        {
            var cur = Mem.Read(c.S + AbilityOff, 2);
            var ages = Mem.Read(c.S + MinAgeOff, 2);
            if (cur == null || ages == null) { ok = false; continue; }
            ok &= Mem.WriteChecked(c.S + AbilityOff, cur, new[] { ab, pot }, "フォーカスの能力・潜在");
            ok &= Mem.WriteChecked(c.S + MinAgeOff, ages, new[] { (byte)minAge, (byte)maxAge }, "フォーカスの年齢");
        }
        return ok;
    }

    // Replaces the areas with these competitions (CompReference ids), within the capacity. Returns what was done.
    internal static string SetAreas(List<Copy> copies, IReadOnlyList<long> compIds)
    {
        if (copies.Count == 0) return "フォーカスが見つからない";
        if (compIds.Count == 0) return "地域が空";
        foreach (var c in copies)
        {
            if (compIds.Count > c.AreaCap) return $"地域{compIds.Count}件は入らない（この枠は{c.AreaCap}件まで）";
            var rows = compIds.Select(id => RowPtr(c, id)).ToList();
            if (rows.Any(r => r == null)) return "大会のデータが見つからない";
            var neu = rows.SelectMany(r => B(r.Value)).ToArray();
            // the slots up to the capacity are allocated, so writing there is safe even past the current end
            if (!Mem.WriteChecked(c.AreasBegin, Mem.Read(c.AreasBegin, neu.Length), neu, "フォーカスの地域"))
                return "地域を書けなかった";
            var newEnd = c.AreasBegin + (ulong)(compIds.Count * 8);
            if (!Mem.WriteChecked(c.S + AreasOff + 8, B(c.AreasEnd), B(newEnd), "フォーカスの地域の数")) return "地域の数を書けなかった";
            c.AreasEnd = newEnd;
        }
        return "ok";
    }

    // Replaces the scouts (PersonReference ids), within the capacity.
    internal static string SetScouts(List<Copy> copies, IReadOnlyList<long> personRefIds)
    {
        if (copies.Count == 0) return "フォーカスが見つからない";
        foreach (var c in copies)
        {
            if (c.ScoutsBegin == 0) return "スカウトの枠がない";
            if (personRefIds.Count > c.ScoutCap) return $"スカウト{personRefIds.Count}人は入らない（この枠は{c.ScoutCap}人まで）";
            var neu = personRefIds.SelectMany(p => B((uint)(p - 0x1000000))).ToArray();
            if (neu.Length > 0 && !Mem.WriteChecked(c.ScoutsBegin, Mem.Read(c.ScoutsBegin, neu.Length), neu, "フォーカスのスカウト"))
                return "スカウトを書けなかった";
            var newEnd = c.ScoutsBegin + (ulong)(personRefIds.Count * 4);
            if (!Mem.WriteChecked(c.S + ScoutsOff + 8, B(c.ScoutsEnd), B(newEnd), "フォーカスのスカウトの数")) return "スカウトの数を書けなかった";
            c.ScoutsEnd = newEnd;
        }
        return "ok";
    }
}
