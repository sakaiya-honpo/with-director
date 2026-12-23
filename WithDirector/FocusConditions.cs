namespace WithDirector;

// The conditions of a recruitment focus (FM: 「さらに詳しく > 条件」), written to the focus draft from the app.
// Add: event 0x69 to the draft, data = a row of PersonFilter.PossibleConditions (recorded).
// Remove: event 0x6A to the applied rule. Value: event YlCn to the applied rule, data = a row of its Items
// (recorded from FM's own value dropdown). A new rule starts with the value FM last used for it.
// The draft keeps its conditions until they are removed, so every focus the app makes starts from a draft with none.
// FM joins two rules with "and" until the second one is switched to "or" (event fS7K, data = false; LogicalOperatorSelection
// is true for "and"). Rules and values are told by FM's numbers, which are the same in every language.
// The value reaches FM only while the draft stays bound, as the focus screen keeps it (a value chosen in one
// request and the focus created in the next came out as FM's default 契約満了, so 「市場 契約残り1年」「市場 未契約」
// were made and completed every check). The value is chosen and the focus created in one request (CreateHeld).
internal static class FocusConditions
{
    const string Draft = "human.ScoutingInfo.NewRecruitmentFocus";
    const string Possible = Draft + ".PersonFilter.PossibleConditions";
    const string Applied = ".PersonFilter.PlayerAppliedConditionsList";
    const string Choose = "596C436E", Join = "6653374B";
    const long ContractStatus = 1348694900, TransferStatus = 1348695154, LoanStatus = 1348693107, Is = 1;

    internal sealed record Rule(long Id, long Value);
    // any of the rules is enough
    internal sealed record Condition(string Focus, params Rule[] Rules);

    // one continuing focus for the players who are cheap to get: 1 year of contract left, out of contract soon, without a
    // club, transfer listed, available for loan
    internal static readonly Condition Market = new("市場 まとめ", new(ContractStatus, 1), new(ContractStatus, 2), new(ContractStatus, 0),
        new(TransferStatus, 1), new(LoanStatus, 2));

    // the five it stands for: one focus for each rule before
    internal static readonly string[] Former = { "市場 契約残り1年", "市場 未契約", "市場 契約満了", "市場 移籍可", "市場 期限付移籍可" };

    internal static bool IsOurs(string focusName) => focusName == Market.Focus || Former.Contains(focusName);

    static string Body(string reference) => reference.Substring(reference.IndexOf('[') + 1).TrimEnd(']');
    static string Name(object item) => (item as Dictionary<string, object>)?.GetValueOrDefault("name") as string;
    static long? Number(object item) => (item as Dictionary<string, object>)?.GetValueOrDefault("id  ") is double id ? (long)id : null;
    // a row of the list of possible rules: its number stands one level deeper
    static long? RuleNumber(object item) => Number((item as Dictionary<string, object>)?.GetValueOrDefault("ptvl"));

    static async Task<object> Read(string path)
    {
        var (r, _) = await Game.Rpc(new { op = "read", timeout = 8, paths = new[] { path } });
        return (r.FirstOrDefault() as Dictionary<string, object>)?.GetValueOrDefault(path);
    }

    // null = not readable (the draft is not ready right after a load)
    static async Task<List<string>> DraftRules()
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            if (attempt > 0) await Task.Delay(1500);
            if (await Read(Draft + Applied) is List<object> list) return list.OfType<string>().ToList();
        }
        return null;
    }

    sealed record RuleNow(string Name, long? Value, bool Enabled, long? Flag, bool And);
    static async Task<RuleNow> ReadRule(string reference)
    {
        var paths = new[] { "@c.name", "@c.FilterValue", "@c.Enabled", "@c.SelectedCompareFlag", "@c.LogicalOperatorSelection" };
        var (r, _) = await Game.Rpc(new { op = "var", name = "c", refText = Body(reference) }, new { op = "read", timeout = 8, paths });
        var v = r.LastOrDefault() as Dictionary<string, object> ?? new();
        return new(v.GetValueOrDefault(paths[0]) as string, Number(v.GetValueOrDefault(paths[1])), v.GetValueOrDefault(paths[2]) is true,
            Number(v.GetValueOrDefault(paths[3])), v.GetValueOrDefault(paths[4]) is not false);
    }

    // takes every condition off the draft; false = it could not be confirmed empty
    internal static async Task<bool> Clear()
    {
        for (int pass = 0; pass < 3; pass++)
        {
            if (await DraftRules() is not { } rules) return false;
            if (rules.Count == 0) return true;
            foreach (var rule in rules)
                await Game.Rpc(new { op = "var", name = "c", refText = Body(rule) }, new { op = "event", id = "0000006A", target = "@c" },
                    new { op = "wait", ms = 600 });
        }
        return await DraftRules() is { Count: 0 };
    }

    // puts the rules on an empty draft, still with FM's own values; null = done, else why not
    internal static async Task<string> Apply(Condition wanted)
    {
        if (await Read(Possible) is not List<object> possible) return "条件の追加一覧を読めない";
        foreach (var rule in wanted.Rules)
        {
            int row = possible.FindIndex(item => RuleNumber(item) == rule.Id);
            if (row < 0) return "条件の追加一覧に必要な条件がない";
            await Game.Rpc(new { op = "event", id = "00000069", target = Draft, data = new { @ref = Possible, index = row } },
                new { op = "wait", ms = 600 });
        }
        return await DraftRules() is { } rules && rules.Count == wanted.Rules.Length ? null : "条件を追加できたと確認できない";
    }

    // chooses the values, joins the rules with "or" and creates the focus in one request, the draft and its rules held bound
    // throughout; the draft must already be built (FocusWriter dry run) and carry these rules. Whether the focus came out
    // with them is for Carries to say.
    internal static async Task<string> CreateHeld(Condition wanted)
    {
        if (await DraftRules() is not { } rules || rules.Count != wanted.Rules.Length) return "作成の下書きに必要な条件だけが付いていると確認できない";
        var ops = new List<object> { new { op = "hold", path = Draft }, new { op = "hold", path = Draft + Applied } };
        for (int i = 0; i < rules.Count; i++)
        {
            ops.Add(new { op = "var", name = "c" + i, path = Draft + Applied, index = i });
            foreach (string part in new[] { "Items", "FilterValue", "LogicalOperatorSelection" }) ops.Add(new { op = "hold", path = $"@c{i}.{part}" });
        }
        for (int i = 0; i < rules.Count; i++)
        {
            var (r, _) = await Game.Rpc(new { op = "var", name = "c", refText = Body(rules[i]) }, new { op = "read", timeout = 8, paths = new[] { "@c.Items" } });
            int choice = (r.LastOrDefault() as Dictionary<string, object>)?.GetValueOrDefault("@c.Items") is List<object> items
                ? items.FindIndex(item => Number(item) == wanted.Rules[i].Value) : -1;
            if (choice < 0) return "条件の選択肢に必要な値がない";
            ops.Add(new { op = "event", id = Choose, target = "@c" + i, data = new { @ref = $"@c{i}.Items", index = choice } });
            ops.Add(new { op = "wait", ms = 300 });
            if (i == 0) continue;
            ops.Add(new { op = "event", id = Join, target = "@c" + i, data = false });
            ops.Add(new { op = "wait", ms = 300 });
        }
        ops.Add(new { op = "wait", ms = 1000 });
        int create = ops.Count;
        ops.Add(new { op = "event", id = "00000037", target = Draft });
        ops.Add(new { op = "wait", ms = 1500 });
        var (sent, _) = await Game.Rpc(ops.ToArray());
        return sent.ElementAtOrDefault(create) is true ? "create ok" : "作成を送れなかった";
    }

    // does the open focus (at this place in FM's list) carry exactly these rules, any of them enough?
    internal static async Task<bool> Carries(FocusRebuild.Open focus, Condition wanted)
    {
        if (await Read(Possible) is not List<object> possible) return false;
        var (r, _) = await Game.Rpc(new { op = "var", name = "f", path = FocusRebuild.FocusList, index = focus.Index },
            new { op = "read", timeout = 8, paths = new[] { "@f.UniqueId", "@f" + Applied } });
        var v = r.LastOrDefault() as Dictionary<string, object>;
        if (v?.GetValueOrDefault("@f.UniqueId") is not double id || (long)id != focus.Id) return false;
        if (v.GetValueOrDefault("@f" + Applied) is not List<object> list || list.Count != wanted.Rules.Length) return false;
        var found = new List<Rule>();
        foreach (string rule in list.OfType<string>())
        {
            var read = await ReadRule(rule);
            if (!read.Enabled || read.Flag != Is || found.Count > 0 && read.And || read.Value is not long value
                || RuleNumber(possible.FirstOrDefault(item => Name(item) == read.Name)) is not long number) return false;
            found.Add(new(number, value));
        }
        return found.Count == wanted.Rules.Length && found.ToHashSet().SetEquals(wanted.Rules);
    }
}
