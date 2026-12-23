using System.Diagnostics;

namespace WithDirector;

// Every transfer offer involving the club, read straight from memory (layout verified on Windows):
// TRANSFER_MANAGER (one instance, found by its class name) +0x20 = (begin,end,cap) of pointers to offer records,
// 0xD0 bytes each, never removed (about 10,000 in a long save; reading all takes ~2 s):
// +0x38 player identity block (uid u32 at +0x0C), +0x40 / +0x48 buying team, +0x50 selling team (null = free agent),
// +0x58 fee (i32, pounds), +0x5C offer id (= list index), +0x74 made on (u16: low 9 bits day of year; u16 year),
// +0x89 == 7 for offers that involve the human club, +0x8D stage (0 = waiting for the manager's answer,
// 1 / 2 / 8 in between, 15 not done, 19 / 20 done), +0xA8 add-ons.
// team → club at team+0x30, club name (UTF-16? pointer) at club+0xC0.
// The manager is found once per FM start by its class name (FmPlaces), our team in the offers themselves.
internal static class Offers
{
    internal sealed class Offer
    {
        public int Id, Stage; public uint PlayerUid; public long Fee; public bool Incoming;
        public long PlayerRefId;   // the relay's PersonReference id (1685218662 value) = 0x1000000 + u32 at identity+0x08
        public long BuyerClubRefId, SellerClubRefId; // ClubReference ids = 0x3000000 + u32 at club+0x08
        public ulong Buyer, Seller; public string BuyerClub, SellerClub; public DateTime? Made, Effective;
        // +0x8D: 0 newest (waiting for the manager), 19 agreed but not executed, 20 completed, 15 rejected / not done
        public bool Done => Stage == 20;
        public bool Failed => Stage == 15;
        public bool Agreed => Stage == 19;
        // Called off by the buyer: 3 before the player's contract (offers the app withdrew, one the manager withdrew in FM),
        // 16 during it (FM showed 取消). Offers of the save's first year still have both. The meaning is inferred, so it
        // never closes a bid by itself: the bid must also be gone from FM's activity.
        public bool Dropped => Stage is 3 or 16;
        public bool Live => !Done && !Failed;
        public override string ToString() => $"{(Incoming ? "入" : "出")} #{Id} 選手{PlayerRefId} {BuyerClub}←{SellerClub ?? "（契約満了前）"} {Fee:N0} 段階{Stage} {Made:yyyy/M/d}{(Effective is DateTime ef ? $" 発効{ef:yyyy/M/d}" : "")}";
    }

    static ulong s_tm, s_team;
    static int s_pid;
    static (string Save, string Session) s_scope;
    static readonly object ReadGate = new();

    // Both pointers belong to the loaded game. A different save of the same club can have the same team ID.
    static bool Prepare((string Save, string Session) scope)
    {
        if (!Mem.Attach()) return false;
        var pid = Process.GetProcessesByName("fm").FirstOrDefault()?.Id ?? 0;
        if (scope.Session != null && scope == s_scope && pid > 0 && pid == s_pid
            && s_tm != 0 && s_team != 0 && TeamIdOk(s_team)) return true;
        s_clubNames.Clear();
        // a restarted app takes the places found before, in the same FM process and the same loaded game, after
        // checking them against memory (the search took 10 to 14 s of every restart's 受けたオファー)
        string process = ProcessMark();
        if (process != null && RestartState.Get<Found>(FoundState, maxDays: 400) is { } kept && kept.Process == process
            && Holds(kept.Manager, kept.Team))
        {
            (s_tm, s_team, s_pid, s_scope) = (kept.Manager, kept.Team, pid, scope);
            return true;
        }
        // the list is known but no offer named our team yet: only the offers are looked through again
        if (scope != s_scope || pid != s_pid || s_tm == 0 || !HoldsOffers(s_tm))
        {
            var managers = FmPlaces.TransferManagers();
            s_tm = managers.FirstOrDefault(HoldsOffers);
            if (managers.Count == 0) Log.Fault("移籍オファー：FMの移籍オファーの一覧が見つからない");
        }
        s_team = s_tm == 0 ? 0 : OurTeam(s_tm);
        s_pid = pid;
        s_scope = scope;
        if (s_team == 0) return false; // no offer involves us: a new game
        if (process != null) RestartState.Put(FoundState, new Found(process, s_tm, s_team));
        return true;
    }

    // our team as the offers name it (buyer, seller, or the player's own team), the newest first
    static ulong OurTeam(ulong manager)
    {
        if (!long.TryParse(Ctx.CurrentTeam, out _)) return 0;
        ulong b = Mem.U64(manager + 0x20) ?? 0, e = Mem.U64(manager + 0x28) ?? 0;
        if (b == 0 || e <= b || Mem.Read(b, (int)(e - b)) is not byte[] pointers) return 0;
        var seen = new HashSet<ulong>();
        bool Ours(ulong team) => team != 0 && seen.Add(team) && TeamIdOk(team) && Mem.U64(team + 0x30) is > 0;
        for (int at = pointers.Length - 8; at >= 0; at -= 8)
        {
            if (Mem.Read(BitConverter.ToUInt64(pointers, at), 0x58) is not byte[] offer) continue;
            foreach (int place in new[] { 0x40, 0x48, 0x50 })
                if (BitConverter.ToUInt64(offer, place) is ulong team && Ours(team)) return team;
            if (TeamOf(BitConverter.ToUInt64(offer, 0x38)) is ulong own && Ours(own)) return own;
        }
        return 0;
    }

    static ulong TeamOf(ulong identity)
        => identity != 0 && Mem.U64(identity + 0xA8) is ulong contract && contract != 0 ? Mem.U64(contract + 0x10) ?? 0 : 0;

    sealed record Found(string Process, ulong Manager, ulong Team);
    const string FoundState = "offer-memory";

    // the FM process by id and start time: addresses mean nothing in another one
    static string ProcessMark()
    {
        try { return Process.GetProcessesByName("fm").FirstOrDefault() is { } fm ? $"{fm.Id}@{fm.StartTime.Ticks}" : null; }
        catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { return null; }
    }

    // our team still sits there, and so does the list
    static bool Holds(ulong manager, ulong team)
        => manager != 0 && team != 0 && long.TryParse(Ctx.CurrentTeam, out _) && TeamIdOk(team) && HoldsOffers(manager);

    // the manager's list reads as offers: each record's id is its place in the list
    static bool HoldsOffers(ulong manager)
    {
        ulong b = Mem.U64(manager + 0x20) ?? 0, e = Mem.U64(manager + 0x28) ?? 0;
        if (b == 0 || e <= b || (e - b) / 8 > 200000) return false;
        int n = (int)((e - b) / 8), seen = 0;
        foreach (int i in new[] { 0, n / 4, n / 2, n * 3 / 4, n - 1 })
        {
            if (Mem.U64(b + (ulong)i * 8) is not ulong record || record == 0) continue;
            if (Mem.U32(record + 0x5C) != (uint)i) return false;
            seen++;
        }
        return seen > 0;
    }

    static bool TeamIdOk(ulong team)
    {
        var want = long.TryParse(Ctx.CurrentTeam, out var t) ? t : -1;
        return want < 0 || Mem.U32(team + 0x08) is uint low && low + 0x18000000L == want;
    }

    static DateTime? Date(byte[] r, int off)
    {
        ushort d = BitConverter.ToUInt16(r, off), y = BitConverter.ToUInt16(r, off + 2);
        int day = d & 0x1ff;
        return y > 1900 && y < 2200 && day >= 1 && day <= (DateTime.IsLeapYear(y) ? 366 : 365)
            ? new DateTime(y, 1, 1).AddDays(day - 1) : null;
    }

    static readonly Dictionary<ulong, string> s_clubNames = new();

    static string ClubName(ulong team)
    {
        if (team == 0) return "（フリー）";
        if (s_clubNames.TryGetValue(team, out var n)) return n;
        n = null;
        // FM string: u32 length, then UTF-8 (verified: 0e000000 "Avispa Fukuoka")
        if (Mem.U64(team + 0x30) is ulong club && Mem.U64(club + 0xC0) is ulong sp && sp != 0
            && Mem.U32(sp) is uint len && len > 0 && len < 200 && Mem.Read(sp + 4, (int)len) is byte[] nb)
            n = System.Text.Encoding.UTF8.GetString(nb);
        n ??= $"team 0x{team:x}";
        s_clubNames[team] = n;
        return n;
    }

    // Every offer that involves our club (buyer, seller, or our player), live or finished. Fresh read every call.
    internal static List<Offer> ReadOurs()
    {
        lock (ReadGate)
        {
            var scope = Ctx.Scope;
            var offers = ReadOurs((scope.Save, scope.Session));
            return scope == Ctx.Scope ? offers : new();
        }
    }

    // One offer by its id, which is its place in the list
    internal static Offer ReadOne(long id)
    {
        if (id is <= 0 or > 200000) return null;
        lock (ReadGate)
        {
            var scope = Ctx.Scope;
            var offer = ReadOurs((scope.Save, scope.Session), (int)id).SingleOrDefault(row => row.Id == id);
            return scope == Ctx.Scope ? offer : null;
        }
    }

    static List<Offer> ReadOurs((string Save, string Session) scope, int? only = null)
    {
        var res = new List<Offer>();
        if (!Prepare(scope)) return res;
        ulong b = Mem.U64(s_tm + 0x20) ?? 0, e = Mem.U64(s_tm + 0x28) ?? 0;
        if (b == 0 || e < b || (e - b) / 8 > 200000) return res;
        int n = (int)((e - b) / 8);
        var ptrs = Mem.Read(b, n * 8);
        if (ptrs == null || only >= n) return res;
        for (int i = only ?? 0; i < (only + 1 ?? n); i++)
        {
            ulong o = BitConverter.ToUInt64(ptrs, i * 8);
            if (o == 0) continue;
            var r = Mem.Read(o, 0xD0);
            if (r == null) continue;
            ulong buyer = BitConverter.ToUInt64(r, 0x40), seller = BitConverter.ToUInt64(r, 0x50);
            ulong ident = BitConverter.ToUInt64(r, 0x38);
            // involves us: we buy or sell, or the player is ours (pre-contract bids have no seller; +0x89 is not a filter)
            ulong playerTeam = TeamOf(ident);
            bool ours = buyer == s_team || BitConverter.ToUInt64(r, 0x48) == s_team || seller == s_team || playerTeam == s_team;
            if (!ours) continue;
            long ClubRef(ulong team) => team != 0 && Mem.U64(team + 0x30) is ulong cl && Mem.U32(cl + 0x08) is uint ci ? 0x3000000L + ci : 0;
            res.Add(new Offer
            {
                Id = BitConverter.ToInt32(r, 0x5C), Stage = r[0x8D], Fee = BitConverter.ToInt32(r, 0x58),
                PlayerUid = ident != 0 ? Mem.U32(ident + 0x0C) ?? 0 : 0,
                PlayerRefId = ident != 0 && Mem.U32(ident + 0x08) is uint pi ? 0x1000000L + pi : 0,
                Buyer = buyer, Seller = seller, Incoming = seller == s_team || (playerTeam == s_team && buyer != s_team),
                BuyerClub = ClubName(buyer), SellerClub = seller == 0 ? null : ClubName(seller),
                BuyerClubRefId = ClubRef(buyer), SellerClubRefId = ClubRef(seller),
                Made = Date(r, 0x74), Effective = Date(r, 0x7C),
            });
        }
        return res;
    }
}
