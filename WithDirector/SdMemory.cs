namespace WithDirector;

// The sporting director's hidden values, read from fm.exe's memory (read only). Layout found on build
// PE-6AFF57A2-1849A000 by matching the FM editor's values of three staff (Krösche 6000747, Davies 2018980,
// Georgson 93070597; three-way matches only):
//   a staff object (db::ACTUAL_NON_PLAYER, 0x240 bytes) is found by the person's unique id and the visible attributes
//     beside it, so nothing has to be known about where FM keeps its staff.
//   obj+0x10C u32 = unique id (the editor's ユニークID; the profile's unid), obj+0x108 = row number.
//   attributes, u8 shown value (a 0 is stored as 1): 選手獲得 +0x1E, 心理戦 +0x1F, トレーニングのハードさ +0x26
//     (威厳 +0x14 and 若手指導 +0x1C, the same in all three, confirm the block; +0x19/+0x1A/+0x21 matched two only).
//   tendencies: [obj+0xA8] = P, P+0x00 = (begin, end) of (id u8, strength u8) pairs — the relay's tendency ids,
//     with the editor's strength (Krösche: U-24 id 4 = 20, U-22 id 93 = 15). A person without tendencies has a null P.
// 奇抜さ, 万能性, 出場登録選手のローテーション are not located yet.
internal static class SdMemory
{
    internal static readonly (string Name, int Offset)[] Hidden =
    {
        ("選手獲得", 0x1E), ("心理戦", 0x1F), ("トレーニングのハードさ", 0x26),
    };
    // known visible values in the same block: a person whose bytes do not match the relay's values is not trusted
    static readonly (string Name, int Offset)[] Check =
    {
        ("威厳", 0x14), ("若手指導", 0x1C),
    };

    static (long Uid, ulong Obj) s_found;

    // The DLL can load well below the usual high addresses. Check the actual image,
    // the unique ID and both visible attributes on every read, including cache hits.
    internal static bool MatchesPerson(SdProfile.Profile profile, byte[] block, ulong start, ulong end)
    {
        if (start == 0 || block is not { Length: >= 0x110 } || BitConverter.ToUInt32(block, 0x10C) != profile.Uid)
            return false;
        ulong table = BitConverter.ToUInt64(block, 8);
        return table >= start && table < end && Check.All(check =>
            profile.Attributes.TryGetValue(check.Name, out int shown) && Math.Max(1, shown) == block[check.Offset]);
    }

    static byte[] FindPerson(SdProfile.Profile profile, (ulong Start, ulong End) plugin)
    {
        if (Check.Any(check => !profile.Attributes.ContainsKey(check.Name))) return null;
        byte[] At(ulong obj)
        {
            if (obj == 0 || obj % 8 != 0) return null;
            var bytes = Mem.Read(obj, 0x110);
            return MatchesPerson(profile, bytes, plugin.Start, plugin.End) ? bytes : null;
        }
        if (s_found.Uid == profile.Uid && At(s_found.Obj) is byte[] cached) return cached;
        foreach (ulong at in Mem.Find(BitConverter.GetBytes((uint)profile.Uid), limit: 100_000))
        {
            if (at < 0x10C || At(at - 0x10C) is not byte[] block) continue;
            s_found = (profile.Uid, at - 0x10C);
            return block;
        }
        return null;
    }

    internal sealed record Result(Dictionary<string, int> Hidden, List<(int Id, int Strength)> Tendencies, string Problem);

    // Reads the SD's hidden values. The visible attributes from the relay must match the same block first.
    internal static Result Read(SdProfile.Profile profile)
    {
        if (profile == null || profile.Uid <= 0) return new(new(), new(), "SDの固有IDがない");
        if (!Mem.Attach()) return new(new(), new(), "FMのメモリを開けない");
        if (FmPlaces.Plugin() is not { } plugin) return new(new(), new(), "FMのゲームモジュールを確認できない");
        var block = FindPerson(profile, plugin);
        if (block == null) return new(new(), new(), "SDの能力値の場所が見つからない（FMの版が変わった可能性）");
        var hidden = Hidden.ToDictionary(h => h.Name, h => (int)block[h.Offset]);

        var tendencies = new List<(int, int)>();
        ulong list = BitConverter.ToUInt64(block, 0xA8);
        if (list != 0 && Mem.U64(list) is ulong tb && Mem.U64(list + 8) is ulong te
            && te >= tb && te - tb <= 512 && (te - tb) % 2 == 0 && Mem.Read(tb, (int)(te - tb)) is byte[] pairs)
            for (int i = 0; i + 1 < pairs.Length; i += 2)
                tendencies.Add((pairs[i], pairs[i + 1]));
        // the relay's tendency ids must all be in the memory list (a wrong pointer would not hold them)
        if (profile.TendsTo.Any(t => !tendencies.Any(m => m.Item1 == t.Id)))
            return new(hidden, new(), "傾向の並びが中継の傾向と一致しない");
        return new(hidden, tendencies, null);
    }

    // Fills the profile's Hidden values and tendency strengths. Logs why when it cannot.
    internal static void Apply(SdProfile.Profile profile)
    {
        Result result;
        try { result = Read(profile); }
        catch (Exception e) { result = new(new(), new(), e.Message); }
        if (result.Problem != null) Log.Fault("SDの隠し値：" + result.Problem);
        foreach (var (name, value) in result.Hidden) profile.Hidden[name] = value;
        profile.TendencyStrength.Clear();
        foreach (var (id, strength) in result.Tendencies) profile.TendencyStrength[id] = strength;
        // The relay's list holds only the strongest tendencies (and can come empty): the memory list is the whole one
        // (checked against the relay's when it had it). Those he tends not to are left out.
        var held = result.Tendencies.Where(t => t.Strength >= SdProfile.HeldFrom).Select(t => t.Id)
            .Union(profile.TendsTo.Select(t => t.Id)).ToList();
        profile.TendsTo = held.Select(id => new SdProfile.Tendency(id, SdProfile.TendencyName(id))).ToList();
        if (profile.TendsTo.Count == 0 && result.Tendencies.Count == 0) Log.Add("SDの傾向を読めない：傾向による判定なしで進める");
    }
}
