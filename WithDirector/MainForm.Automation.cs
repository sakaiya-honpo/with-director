namespace WithDirector;

internal sealed partial class MainForm
{
    Control AutomationMenu()
    {
        var menu = new Panel { Dock = DockStyle.Bottom, Height = 128, BackColor = Card };
        var tips = new ToolTip();
        Disposed += (_, _) => tips.Dispose();
        void Tip(Control control, string text)
        {
            void Say() => tips.SetToolTip(control, AppText.Out(text));
            Say();
            AppText.Renewed(this, Say);
        }
        var settings = Settings.Current;

        // one switch for everything the app takes over (installing it means leaving these to the
        // SD). The duties are still set up only once per club.
        bool[] States() => new[] { settings.autoFocus, settings.autoScoutRequest, settings.autoOffer, settings.autoReject, settings.AutoAffiliateLoanEnabled };
        static CheckState Summary(bool[] states) => states.All(on => on) ? CheckState.Checked
            : states.Any(on => on) ? CheckState.Indeterminate : CheckState.Unchecked;
        var saved = States();
        if (saved.All(on => on) && !settings.autoDuties)
        {
            settings.autoDuties = true;
            Settings.Save();
        }
        var box = new Toggle("SDに任せる") { CheckState = Summary(saved) };
        var affiliateLoans = new Toggle("育成貸出を自動で打診") { Checked = settings.AutoAffiliateLoanEnabled };
        bool syncing = false;
        box.CheckedChanged += (_, _) =>
        {
            if (syncing) return;
            settings.autoFocus = settings.autoScoutRequest = settings.autoOffer = settings.autoReject
                = settings.autoDuties = box.Checked;
            syncing = true;
            affiliateLoans.Checked = box.Checked;
            syncing = false;
            settings.autoAffiliateLoan = box.Checked;
            Settings.Save();
        };
        Tip(box, "スカウト・獲得・オファー対応・FMの担当設定をSDに任せる。採用フォーカスと個別スカウト、獲得オファーと選手契約の提示、届いた売却・貸出オファーへの途中対応、育成貸出先の探索、"
            + "未設定のクラブでのFM担当設定をまとめて切り替える。最終決定の担当は「設定」で決める。");
        affiliateLoans.CheckedChanged += (_, _) =>
        {
            if (syncing) return;
            settings.autoAffiliateLoan = affiliateLoans.Checked;
            syncing = true;
            box.CheckState = Summary(States());
            syncing = false;
            Settings.Save();
        };
        Tip(affiliateLoans, "週次にトップ・ユースの育成貸出候補を選ぶ。提携先を優先し、移籍期間中はTransferRoomでも買取なしで打診。自動掲載オンなら期限付移籍可に設定。");
        var listing = new Toggle("移籍リストへ自動掲載") { Checked = settings.autoListing };
        listing.CheckedChanged += (_, _) =>
        {
            settings.autoListing = listing.Checked;
            Settings.Save();
            Log.Add(listing.Checked ? "移籍リストへの自動掲載：オン" : "移籍リストへの自動掲載：オフ（SDは新しく掲載しない）");
        };
        Tip(listing, "SDが自分の判断で選手を移籍リストに載せるかどうか。オフでも代理人への確認とオファー対応は続き、"
            + "監督が「積極売却」に指定した選手は掲載なしでクラブへ売り込む。SDが載せて理由がなくなった掲載は外す。");
        // docked from the top: the last one added stands highest
        menu.Controls.AddRange(new Control[] { _topmost, listing, affiliateLoans, box });
        return menu;
    }

    string _observedSave;
    DateTime _nextOfferObservation, _nextDutyObservation;
    string _offerObservation, _dutyObservation;

    async Task ObserveFm(bool force)
    {
        var snapshot = (Ctx.SaveKey, Ctx.CurrentTeam, Ctx.CurrentGameDay);
        if (_observedSave != snapshot.SaveKey)
        {
            _observedSave = snapshot.SaveKey;
            _nextOfferObservation = _nextDutyObservation = DateTime.MinValue;
            _offerObservation = _dutyObservation = null;
        }
        var now = DateTime.UtcNow;
        bool checkOffers = force || now >= _nextOfferObservation;
        bool checkDuties = force || now >= _nextDutyObservation;
        if (!checkOffers && !checkDuties) return;

        // between days these are a safety net only (the weekly round and FM's changes do the work): rarely
        if (checkOffers) _nextOfferObservation = now.AddMinutes(10);
        if (checkDuties) _nextDutyObservation = now.AddMinutes(60);

        List<string> offers = null;
        List<string> duties = null;
        try
        {
            if (checkOffers) offers = await Negotiation.CompareTrackedOffers(currentOnly: true);
            if (checkDuties) duties = await CompareDuties();
        }
        catch (Exception error) { Log.Error("FMの自動照合：", error); }

        if (!await Ctx.Load() || snapshot != (Ctx.SaveKey, Ctx.CurrentTeam, Ctx.CurrentGameDay)) return;
        Publish("獲得オファー", offers, ref _offerObservation);
        Publish("担当設定", duties, ref _dutyObservation);
        if (checkOffers && !Game.ReadOnly) await LoanReview.Refresh(changesOnly: true);
    }

    static void Publish(string area, List<string> lines, ref string previous)
    {
        if (lines == null) return;
        string current = string.Join("\n", lines);
        if (current == previous) return;
        previous = current;
        Log.Add($"FMの自動照合（{area}）");
        foreach (string line in lines) Log.Add(line);
    }

    static async Task<List<string>> CompareDuties()
    {
        var lines = new List<string>();
        foreach (var tab in Duties.ManagedTabs)
        {
            var rows = (await Duties.ReadTab(tab))?.Where(row => row.CanChange).ToList();
            if (rows == null || rows.Count == 0 || rows.Any(row => string.IsNullOrWhiteSpace(row.Name) || string.IsNullOrWhiteSpace(row.Holder)))
            {
                lines.Add($"  {Duties.TabNames[tab]}　読み取り未確認");
                continue;
            }
            var differences = rows.Where(row => row.ByManager != Duties.WantManager(row)).ToList();
            lines.Add($"  {Duties.TabNames[tab]}　一致 {rows.Count - differences.Count}/{rows.Count}件");
            foreach (var row in differences)
                lines.Add($"    {row.Name}　FM {row.Holder} ／ アプリ設定 {(Duties.WantManager(row) ? "監督" : "スタッフ委任")}");
        }
        return lines;
    }
}
