namespace WithDirector;

// The club's responsibilities (責任). with Director manages recruitment itself, so by default the ones on the tabs it
// runs are held by the manager (自ら操作), not delegated to staff:
//   tab 2 スカウトと分析, tab 3 移籍と契約. Staff duties stay under FM's control.
// If enabled, applied once per club (remembered in %APPDATA%\WithDirector\settings.json).
// Reading and switching go through the plugin (/api/deleg/list, /api/deleg/set: toggle 0x8D, then 決定 gWZy).
internal static class Duties
{
    internal static readonly int[] ManagedTabs = { 2, 3 };
    internal static readonly Dictionary<int, string> TabNames = new()
    {
        [0] = "役員会", [1] = "スタッフ", [2] = "スカウトと分析", [3] = "移籍と契約", [4] = "メディア", [5] = "トレーニング", [6] = "試合",
    };

    internal sealed class Row
    {
        public int Tab, Group, Index; public string Name, Holder; public bool CanChange;
        public bool ByManager => Holder == "自ら操作";
    }

    const string Session = "human.Club.TeamSettingsEditSession";

    // Fast path: a few relay requests per tab instead of one probe per field.
    internal static async Task<List<Row>> ReadAll()
    {
        var res = new List<Row>();
        for (int tab = 0; tab < 8; tab++)
        {
            var rows = await ReadTab(tab);
            if (rows == null) break;
            res.AddRange(rows);
        }
        return res;
    }

    // one tab; null when there is no such tab
    internal static async Task<List<Row>> ReadTab(int tab)
    {
        var res = new List<Row>();
        {
            var (gr, _) = await Game.Rpc(
                new { op = "var", name = "c", path = Session },
                new { op = "var", name = "t", path = "@c.ResponsibilityTabList", index = tab },
                new { op = "len", path = "@t.ResponsibilityGroupList" });
            if (gr.ElementAtOrDefault(1) is not true) return null; // no such tab
            int groups = gr.ElementAtOrDefault(2) is double gd ? (int)gd : 0;
            for (int g = 0; g < groups; g++)
            {
                var head = new List<object>
                {
                    new { op = "var", name = "c", path = Session },
                    new { op = "var", name = "t", path = "@c.ResponsibilityTabList", index = tab },
                    new { op = "var", name = "g", path = "@t.ResponsibilityGroupList", index = g },
                };
                var (ir, _) = await Game.Rpc(head.Append(new { op = "len", path = "@g.ResponsibilityList" }).ToArray());
                int items = ir.LastOrDefault() is double idd ? (int)idd : 0;
                for (int i = 0; i < items; i++)
                {
                    // one request per item: the relay answers a path only once per request
                    var (vr, _) = await Game.Rpc(head.Append(new { op = "var", name = "i", path = "@g.ResponsibilityList", index = i })
                        .Append(new { op = "read", paths = new[] { "@i.ResponsibilityName", "@i.IsUserInControl", "@i.StaffMemberInCharge.Name", "@i.CanHumanChange" } }).ToArray());
                    var v = vr.LastOrDefault() as Dictionary<string, object> ?? new();
                    res.Add(new Row
                    {
                        Tab = tab, Group = g, Index = i,
                        Name = v.GetValueOrDefault("@i.ResponsibilityName") as string,
                        Holder = v.GetValueOrDefault("@i.IsUserInControl") is bool u && u ? "自ら操作" : v.GetValueOrDefault("@i.StaffMemberInCharge.Name") as string,
                        CanChange = v.GetValueOrDefault("@i.CanHumanChange") is not bool cc || cc,
                    });
                }
            }
        }
        return res;
    }

    // All the switches in one request: toggle (0x8D) each, then 決定 (gWZy) once.
    static async Task<bool> Toggle(List<Row> rows, bool confirm = true)
    {
        if (rows.Count == 0) return true;
        // one request per switch (the relay answers a path once per request), then 決定 once
        foreach (var r in rows)
        {
            var (changes, _) = await Game.Rpc(
                new { op = "var", name = "c", path = Session },
                new { op = "var", name = "t", path = "@c.ResponsibilityTabList", index = r.Tab },
                new { op = "var", name = "g", path = "@t.ResponsibilityGroupList", index = r.Group },
                new { op = "var", name = "i", path = "@g.ResponsibilityList", index = r.Index },
                new { op = "event", id = "0000008D", target = "@i" });
            if (changes.LastOrDefault() is not true) return false;
        }
        if (!confirm) return true;
        var (res, _) = await Game.Rpc(
            new { op = "wait", ms = 300 },
            new { op = "var", name = "c", path = Session },
            new { op = "event", id = "gWZy", target = "@c" },
            new { op = "wait", ms = 500 });
        return res.ElementAtOrDefault(2) is true;
    }

    internal static bool IsFinalDecision(Row r) => r.Tab == 3 && r.Name != null && r.Name.Contains("最終決定");

    // What a responsibility should be: on the managed tabs everything is the manager's (the app works through him),
    // except the final decisions, which follow the setting (player = manager, delegate = the staff member / SD).
    internal static bool WantManager(Row r) => IsFinalDecision(r) ? Settings.Current.finalDecision != "delegate" : true;

    // Brings the managed tabs to what they should be. Returns one line per change. One switch at a time: the
    // plugin's responsibility reader does not take two callers at once.
    // Without reading who holds what: every group on the managed tabs gets the game's own
    // 「すべてを管理する」 (0x8E on the group; 0x8F is 「すべてを推薦スタッフに委任」, recorded). Only when the
    // final decisions are to be delegated are the 移籍と契約 names read, to flip those items (0x8D) back to the staff.
    // Then 決定 (gWZy) once.
    internal static async Task<bool> ApplyDefault(Action<string> progress)
    {
        if (Game.ReadOnly) return false;
        var groupsByTab = new Dictionary<int, int>();
        foreach (var tab in ManagedTabs)
        {
            var (gr, _) = await Game.Rpc(
                new { op = "var", name = "c", path = Session },
                new { op = "var", name = "t", path = "@c.ResponsibilityTabList", index = tab },
                new { op = "len", path = "@t.ResponsibilityGroupList" });
            if (gr.ElementAtOrDefault(2) is not double count || count <= 0)
            {
                progress($"{TabNames[tab]}：担当設定を読み取れない");
                return false;
            }
            groupsByTab.Add(tab, (int)count);
        }
        foreach (var (tab, groups) in groupsByTab)
        {
            for (int g = 0; g < groups; g++)
            {
                var (changes, _) = await Game.Rpc(
                    new { op = "var", name = "c", path = Session },
                    new { op = "var", name = "t", path = "@c.ResponsibilityTabList", index = tab },
                    new { op = "var", name = "g", path = "@t.ResponsibilityGroupList", index = g },
                    new { op = "event", id = "0000008E", target = "@g" });
                if (changes.LastOrDefault() is not true)
                {
                    progress($"{TabNames[tab]}：担当変更の応答を確認できない");
                    return false;
                }
            }
            progress($"{TabNames[tab]}：{groups}グループを監督に設定");
        }
        if (Settings.Current.finalDecision == "delegate")
        {
            // still without reading names: on 移籍と契約, a group of three is 手配・交渉・最終決定 (both clubs seen so far),
            // so its third item is the final decision; it was just set to the manager, so one flip hands it to the staff
            var finals = new List<Row>();
            var (gr, _) = await Game.Rpc(
                new { op = "var", name = "c", path = Session },
                new { op = "var", name = "t", path = "@c.ResponsibilityTabList", index = 3 },
                new { op = "len", path = "@t.ResponsibilityGroupList" });
            int groups = gr.ElementAtOrDefault(2) is double gd ? (int)gd : 0;
            for (int g = 0; g < groups; g++)
            {
                var (ir, _) = await Game.Rpc(
                    new { op = "var", name = "c", path = Session },
                    new { op = "var", name = "t", path = "@c.ResponsibilityTabList", index = 3 },
                    new { op = "var", name = "g", path = "@t.ResponsibilityGroupList", index = g },
                    new { op = "len", path = "@g.ResponsibilityList" });
                if (ir.LastOrDefault() is double n && (int)n == 3) finals.Add(new Row { Tab = 3, Group = g, Index = 2 });
            }
            if (!await Toggle(finals, confirm: false))
            {
                progress("最終決定の委任を確認できない");
                return false;
            }
            progress($"最終決定 {finals.Count}件：SDに委任");
        }
        var (result, _) = await Game.Rpc(
            new { op = "wait", ms = 300 },
            new { op = "var", name = "c", path = Session },
            new { op = "event", id = "gWZy", target = "@c" });
        bool applied = result.LastOrDefault() is true;
        progress(applied ? "担当設定を確定" : "担当設定の確定を確認できない");
        return applied;
    }

    // ---- per-club memory: the default is applied once, then left to the manager ----
    internal static bool AppliedFor(string club) => club != null && Settings.Current.dutiesApplied.Contains(club);

    internal static void MarkApplied(string club)
    {
        if (club == null || Settings.Current.dutiesApplied.Contains(club)) return;
        Settings.Current.dutiesApplied.Add(club);
        Settings.Save();
    }
}
