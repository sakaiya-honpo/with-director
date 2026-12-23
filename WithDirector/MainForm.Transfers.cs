using System.Drawing;
using System.Text.RegularExpressions;

namespace WithDirector;

internal sealed partial class MainForm
{
    readonly ListView _bids = NewList(("選手", 170), ("判断", 110), ("理由", 340), ("メッセージ", 360));

    sealed record TargetSlot(string Code, string Group, char Side, int Column, int Row)
    {
        internal string Name => (Side == 'L' ? "左" : Side == 'R' ? "右" : "") + Transfers.GroupName(Group);
    }

    static readonly TargetSlot[] TargetPositions =
    {
        new("ST", "ST", 'C', 1, 0),
        new("LW", "W", 'L', 0, 1), new("AM", "AM", 'C', 1, 1), new("RW", "W", 'R', 2, 1),
        new("LM", "SM", 'L', 0, 2), new("CM", "CM", 'C', 1, 2), new("RM", "SM", 'R', 2, 2),
        new("LWB", "WB", 'L', 0, 3), new("DM", "DM", 'C', 1, 3), new("RWB", "WB", 'R', 2, 3),
        new("LB", "FB", 'L', 0, 4), new("CB", "CB", 'C', 1, 4), new("RB", "FB", 'R', 2, 4),
        new("GK", "GK", 'C', 1, 5),
    };
    const string UnplacedSlot = "?";
    static readonly Regex PositionSides = new(@"^[^,]*?\(([RLC]+)\)", RegexOptions.IgnoreCase);
    static readonly Color PitchColor = Color.FromArgb(22, 46, 39);
    static readonly Color PitchLine = Color.FromArgb(52, 86, 73);
    static readonly Color PitchCard = Color.FromArgb(27, 35, 37);
    static readonly Color PitchSelection = Color.FromArgb(52, 78, 68);
    readonly Dictionary<string, Button> _targetPositionButtons = new();
    readonly Button _unplacedTargets = new() { Dock = DockStyle.Bottom, Height = 34, Visible = false };
    readonly TableLayoutPanel _targetFormation = new() { Dock = DockStyle.Fill, BackColor = Color.Transparent, Padding = new Padding(6) };
    readonly ListBox _targetCandidates = new()
    {
        Dock = DockStyle.Fill, BackColor = Card, ForeColor = TextC, BorderStyle = BorderStyle.None,
        IntegralHeight = false, DrawMode = DrawMode.OwnerDrawFixed, ItemHeight = 50,
    };
    readonly Label _targetPositionLabel = new() { Font = Theme.Heading, ForeColor = TextC };
    readonly RichTextBox _targetDetails = Reading("選手の獲得判断と代理人回答");
    readonly Label _targetStatus = Lbl("候補を読み込む");
    Dictionary<long, Transfers.ShadowEntry> _shadowRows = new();
    // willing replies saved from earlier rounds, for players not in today's candidates: on the same list
    Dictionary<long, Transfers.ShadowEntry> _earlierRows = new();
    List<Transfers.Target> _targetRows = new();
    Finance.State _targetFinance;
    Dictionary<string, List<Transfers.Target>> _targetSlots = new();
    HashSet<string> _targetNeeds = new();
    (string Club, DateTime Day, string Session)? _targetSnapshot;
    string _targetGroup;
    bool _loadingTargets;

    sealed record TargetCandidateRow(Transfers.Target Target, Transfers.AgentScreen Screen, int Rank, string Block, string Standing, int Layer)
    {
        internal string Role => Transfers.AgentPlayingTimeLabel(Screen);
        internal string Wage => Transfers.RequestedWage(Screen?.Advice) switch
        {
            (double low, double high) when low != high => $"£{low:N0}〜{high:N0}/週",
            (_, double high) => $"£{high:N0}/週",
            _ => "希望週給未確認",
        };
        public override string ToString() => $"{Rank}. {Target.Player.Name}  ·  {Role}  ·  {Wage}  ·  {Standing}";
    }

    // two lines: who and for how much, then where he stands and the role he wants
    void DrawTargetCandidate(object sender, DrawItemEventArgs e)
    {
        bool chosen = (e.State & DrawItemState.Selected) != 0;
        using (var back = new SolidBrush(chosen ? Theme.Raised : Card)) e.Graphics.FillRectangle(back, e.Bounds);
        using (var line = new Pen(Theme.Line)) e.Graphics.DrawLine(line, e.Bounds.Left, e.Bounds.Bottom - 1, e.Bounds.Right, e.Bounds.Bottom - 1);
        if (e.Index < 0 || _targetCandidates.Items[e.Index] is not TargetCandidateRow row) return;
        const TextFormatFlags one = TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter;
        var upper = new Rectangle(e.Bounds.Left + 8, e.Bounds.Top + 3, e.Bounds.Width - 16, 23);
        var lower = new Rectangle(upper.Left, upper.Bottom, upper.Width, 20);
        var (wageText, standingText) = (AppText.Out(row.Wage), AppText.Out(row.Standing));
        int wage = TextRenderer.MeasureText(wageText, Theme.Small).Width;
        TextRenderer.DrawText(e.Graphics, wageText, Theme.Small, upper, Muted, one | TextFormatFlags.Right);
        upper.Width -= wage + 8;
        TextRenderer.DrawText(e.Graphics, $"{row.Rank}  {row.Target.Player.Name}", Theme.Strong, upper, TextC, one);
        var ink = row.Layer switch { Pursued or Queued => Ok, QueuedAdjust or Waiting or Adjust => Theme.Need, _ => Muted };
        int standing = Math.Min(TextRenderer.MeasureText(standingText, Theme.Small).Width, lower.Width * 2 / 3);
        TextRenderer.DrawText(e.Graphics, standingText, Theme.Small, lower with { Width = standing }, ink, one);
        TextRenderer.DrawText(e.Graphics, AppText.Out(row.Role), Theme.Small, lower with { X = lower.X + standing + 8, Width = lower.Width - standing - 8 }, Muted, one | TextFormatFlags.Right);
    }

    Panel BidsPage()
    {
        var p = new Panel { Text = "移籍", BackColor = Bg, Padding = new Padding(8) };
        var row = Row();
        row.Controls.AddRange(new Control[]
        {
            Btn("判断を見る", async () => await LoadBids()),
            new Label { AutoSize = true, ForeColor = Muted, Padding = new Padding(0, 6, 0, 0), Text = "SDが途中対応。保留案件と最終決定は FM で確認。" },
        });
        p.Controls.Add(_bids);
        p.Controls.Add(row);
        return p;
    }

    async Task LoadBids()
    {
        var ds = await OfferPolicy.Review(act: false);
        _bids.BeginUpdate();
        _bids.Items.Clear();
        foreach (var d in ds)
            _bids.Items.Add(new ListViewItem(new[] { d.Player, d.Verdict, d.Reason, d.Item.Title })
            {
                Tag = d,
                ForeColor = d.Verdict == "拒否" ? Ng : d.Verdict.Contains("推奨") ? Ok : TextC,
            });
        if (ds.Count == 0) _bids.Items.Add(new ListViewItem(new[] { "返答待ちのオファーはない", "", "", "" }) { ForeColor = Muted });
        _bids.EndUpdate();
    }
    Panel TargetsPage()
    {
        var page = new Panel { Text = "獲得リスト", BackColor = Bg, Padding = PagePadding };
        // three lines while the finances stop signings
        // one button: it also asks the agents who have not answered yet (while the SD handles acquisitions)
        var controls = Toolbar(_targetStatus, 66, Btn("代理人に照会・更新", () => UpdateTargets(TargetAgentCheck.Refresh)));

        var limitRow = Row();
        limitRow.Dock = DockStyle.Bottom;
        limitRow.Height = 44;
        limitRow.Padding = new Padding(0, 10, 0, 0);
        var limit = new TextBox { Width = 130, BackColor = Theme.Raised, ForeColor = TextC, BorderStyle = BorderStyle.FixedSingle, Margin = new Padding(0, 4, 8, 0), Text = Settings.Current.acquisitionCostLimitGbp?.ToString("0") ?? "" };
        var limitStatus = Lbl("");
        limitRow.Controls.AddRange(new Control[]
        {
            Lbl("総保有コスト上限（£）"), limit, Btn("上限を保存", () =>
            {
                var input = limit.Text.Trim();
                if (input.Length == 0) Settings.Current.acquisitionCostLimitGbp = null;
                else if (long.TryParse(input, out long amount) && amount > 0) Settings.Current.acquisitionCostLimitGbp = amount;
                else { limitStatus.Text = "ポンドの正の整数を入力。空欄で解除。"; return Task.CompletedTask; }
                Settings.Save();
                limitStatus.Text = Settings.Current.acquisitionCostLimitGbp is double gbp ? $"上限 £{gbp:N0}" : "上限を解除";
                return Task.CompletedTask;
            }), limitStatus,
        });

        var pitch = new TargetPitch { Dock = DockStyle.Fill, BackColor = PitchColor };
        pitch.Controls.Add(_targetFormation);
        _targetFormation.ColumnCount = 3;
        for (int i = 0; i < 3; i++) _targetFormation.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100f / 3));
        _targetFormation.RowCount = 6;
        for (int i = 0; i < _targetFormation.RowCount; i++)
            _targetFormation.RowStyles.Add(new RowStyle(SizeType.Percent, 100f / _targetFormation.RowCount));

        foreach (var slot in TargetPositions)
        {
            var button = new Button
            {
                Dock = DockStyle.Fill, MaximumSize = new Size(0, 58), Margin = new Padding(6, 3, 6, 3),
                FlatStyle = FlatStyle.Flat, BackColor = PitchCard, ForeColor = TextC, Cursor = Cursors.Hand,
                AutoEllipsis = true, UseVisualStyleBackColor = false,
            };
            button.FlatAppearance.MouseOverBackColor = PitchSelection;
            button.Click += (_, _) => SelectTargetGroup(slot.Code);
            _targetPositionButtons.Add(slot.Code, button);
            _targetFormation.Controls.Add(button, slot.Column, slot.Row);
        }
        _unplacedTargets.FlatStyle = FlatStyle.Flat;
        _unplacedTargets.ForeColor = TextC;
        _unplacedTargets.BackColor = PitchCard;
        _unplacedTargets.FlatAppearance.BorderColor = PitchLine;
        _unplacedTargets.Click += (_, _) => SelectTargetGroup(UnplacedSlot);
        var board = new Panel { Dock = DockStyle.Fill, Margin = new Padding(0, 0, 10, 0) };
        board.Controls.Add(pitch);
        board.Controls.Add(_unplacedTargets);

        var details = new TableLayoutPanel
        {
            Dock = DockStyle.Fill, ColumnCount = 1, RowCount = 3, Padding = new Padding(12, 8, 8, 8),
            Margin = Padding.Empty, BackColor = Card,
        };
        details.RowStyles.Add(new RowStyle(SizeType.Absolute, 38));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 48));
        details.RowStyles.Add(new RowStyle(SizeType.Percent, 52));
        _targetPositionLabel.Dock = DockStyle.Fill;
        _targetPositionLabel.TextAlign = ContentAlignment.MiddleLeft;
        _targetPositionLabel.Padding = Padding.Empty;
        _targetCandidates.AccessibleName = "ポジション別の獲得候補";
        _targetDetails.Margin = new Padding(3, 12, 3, 3);
        _targetCandidates.DrawItem += DrawTargetCandidate;
        _targetCandidates.Resize += (_, _) => _targetCandidates.Invalidate();
        _targetCandidates.SelectedIndexChanged += (_, _) => ShowTargetDetails();
        details.Controls.Add(_targetPositionLabel, 0, 0);
        details.Controls.Add(_targetCandidates, 0, 1);
        details.Controls.Add(_targetDetails, 0, 2);

        var content = new TableLayoutPanel { Dock = DockStyle.Fill, ColumnCount = 2, RowCount = 1 };
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 58));
        content.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 42));
        content.Controls.Add(board, 0, 0);
        content.Controls.Add(details, 1, 0);
        page.Controls.Add(content);
        page.Controls.Add(limitRow);
        page.Controls.Add(controls);

        void AgentScreenChanged(string reference) => BeginInvokeSafe(() =>
        {
            if (_activePage == page && !_loadingTargets && _targetSnapshot?.Club == Ctx.SaveKey
                && Ctx.CurrentGameDay >= _targetSnapshot?.Day && _targetRows.Any(target => target.Ref == reference))
                ShowTargets();
        });
        Transfers.AgentScreenChanged += AgentScreenChanged;
        page.Disposed += (_, _) => Transfers.AgentScreenChanged -= AgentScreenChanged;
        ShowTargets();
        _targetGroup = null;
        return page;
    }

    enum TargetAgentCheck { Read, FirstContact, Refresh }

    Task LoadTargets() => UpdateTargets(TargetAgentCheck.FirstContact);

    TargetAgentCheck _targetCheckRunning, _targetCheckPending;
    const string EarlierReply = "前回の回答";
    const string NotRecommended = "SDの推奨外";

    async Task UpdateTargets(TargetAgentCheck check)
    {
        if (!Transfers.CanInquire(manual: check == TargetAgentCheck.Refresh)) check = TargetAgentCheck.Read;
        if (_loadingTargets)
        {
            if (check > _targetCheckRunning && check > _targetCheckPending) _targetCheckPending = check;
            return;
        }
        _loadingTargets = true;
        _targetCheckRunning = check;
        try
        {
            ShowTargetWork(_targetStatus.Text = "獲得候補を読み込み中…");
            if (await Ctx.Load() && Ctx.SaveKey is string club && Ctx.CurrentGameDay is DateTime day
                && await ManagerReview.CurrentSession() is string session)
            {
                var snapshot = (club, day, session);
                if (!SquadEval.AbilitiesReady)
                {
                    _targetStatus.Text = "FMのスカッド能力評価を再取得中。獲得リストの更新・代理人照会は保留";
                    return;
                }
                // a player the DoF passes on is no candidate at all: off the list, and no agent is asked about him
                // (about 80 such players were looked up in FM
                // at every check, 23 s)
                var targets = (await Transfers.Candidates()).Where(target => target.Verdict?.Verdict != Verdict.Pass).ToList();
                if (await Ctx.Load() && SquadEval.AbilitiesReady
                    && snapshot == (Ctx.SaveKey, Ctx.CurrentGameDay, await ManagerReview.CurrentSession()))
                {
                    _targetRows = targets;
                    _targetSnapshot = snapshot;
                    var finance = _targetFinance = await Finance.Read();
                    // Visit every distinct scouted prospect at refresh. Grade affects processing order only.
                    // only in a window or its run-up; the user's own button asks on any day
                    bool manual = check == TargetAgentCheck.Refresh;
                    var season = await AgentInquiries.SeasonFor(day);
                    bool ask = check != TargetAgentCheck.Read && (manual || season != null);
                    var inquiries = targets.OrderByDescending(Transfers.RecommendedForInquiry)
                        .ThenByDescending(target => Verdict.RecruitmentRank(target.Player)).ThenByDescending(target => target.Score).ToList();
                    var checks = new List<(Transfers.Target Target, Transfers.AgentScreen Screen)>();
                    // An agent is asked once a window, so an answer once read is kept (AgentAnswers) and judged again
                    // without going to FM. FM is only
                    // visited for a player without a kept answer, or one the SD pursues who is due a question
                    // (a new window, a follow-up owed). 今すぐ更新 reads everyone it pursues again.
                    var answers = AgentAnswers.Load(club);
                    bool Own(Transfers.Target t) => t.Player.Club != null && t.Player.Club == Ctx.CurrentClubName;
                    bool Passed(Transfers.Target t) => t.Verdict?.Verdict == Verdict.Pass;
                    // a position in need: its candidates are asked again, those who declined as well. The button asks only
                    // for the positions marked 最優先 or 優先, everyone there who was not asked today.
                    int? Again(Transfers.Target t) => !ask ? null
                        : manual ? SquadEval.Prioritized(t.Player.Position) ? 1 : null
                        : SquadEval.SigningNeeded(t.Player.Position) ? Settings.Current.offerRetryDays : null;
                    AgentAnswers.Kept Kept(Transfers.Target t)
                    {
                        long id = Planner.Id(t.Ref);
                        if (!answers.TryGetValue(id, out var kept) || kept.On.Date > day.Date) return null;
                        if (Passed(t)) return kept;
                        return AgentAnswers.Current(club, id, kept, day, season?.Since, Again(t)) ? kept : null;
                    }
                    var stored = inquiries.Where(t => !Own(t)).Select(t => (t.Ref, Kept: Kept(t))).Where(row => row.Kept != null)
                        .GroupBy(row => row.Ref).ToDictionary(rows => rows.Key, rows => rows.First().Kept);
                    var visit = inquiries.Where(t => !Own(t) && !stored.ContainsKey(t.Ref)).ToList();
                    int pursued = visit.Count(t => !Passed(t)), at = 0, reads = 0, reused = 0;
                    var clock = System.Diagnostics.Stopwatch.StartNew();
                    TimeSpan visiting = TimeSpan.Zero, keptJudging = TimeSpan.Zero;
                    await ContractRenewals.PrefetchAcquisitionAgents(visit.Select(target => target.Ref));
                    var prefetching = clock.Elapsed;
                    void Keep(Transfers.Target t, Transfers.AgentScreen screen)
                    {
                        if (screen == null) return;
                        long id = Planner.Id(t.Ref);
                        // no answer: kept only when there is nothing left to wait for (no agent, or asked days ago)
                        if (screen.Advice == null && screen.Reason != ContractRenewals.NoAgentReason
                            && !(AgentInquiries.TryGet(club, id, day, out var sent) && sent != null && (day - sent.Asked).TotalDays >= 3)) return;
                        answers[id] = new(day, screen.Advice, screen.Advice == null ? screen.Reason : null);
                    }
                    foreach (var target in inquiries)
                    {
                        if (Own(target)) { checks.Add((target, null)); continue; }
                        if (stored.TryGetValue(target.Ref, out var saved))
                        {
                            reused++;
                            var keptAt = clock.Elapsed;
                            checks.Add((target, await Transfers.ScreenKept(target, finance, saved)));
                            keptJudging += clock.Elapsed - keptAt;
                            continue;
                        }
                        bool pass = Passed(target);
                        // the save and the day are checked before anything can be sent, and now and then while only reading
                        if ((!pass || reads++ % 20 == 0)
                            && snapshot != (Ctx.SaveKey, Ctx.CurrentGameDay, await ManagerReview.CurrentSession())) break;
                        if (!pass)
                            ShowTargetWork(_targetStatus.Text = $"{(ask ? "代理人に確認中" : "代理人の回答を読み込み中")} {++at}/{pursued}人");
                        // Preserve the FM answer where possible, including remembered declines.
                        var visitAt = clock.Elapsed;
                        var recorded = await Transfers.ScreenAgent(target, finance, ask: false);
                        // a willing player turned down on wage or role is asked again once a new window opens
                        if (!pass && ask && (!manual || Again(target) != null) && (Again(target) != null || recorded?.Status != "見送り" || Transfers.HasNegotiableReply(recorded))
                            && Transfers.CanInquire(manual: check == TargetAgentCheck.Refresh))
                        {
                            // sends only when the player has not been asked for this transfer window
                            var refreshed = await Transfers.ScreenAgent(target, finance, anytime: manual, again: Again(target));
                            recorded = refreshed?.Advice != null ? refreshed : recorded ?? refreshed;
                        }
                        visiting += clock.Elapsed - visitAt;
                        Keep(target, recorded);
                        checks.Add((target, recorded));
                    }
                    ContractRenewals.DropPrefetch();
                    if (snapshot.Item1 == Ctx.SaveKey) AgentAnswers.Store(club, answers);

                    if (await Ctx.Load() && snapshot == (Ctx.SaveKey, Ctx.CurrentGameDay, await ManagerReview.CurrentSession()))
                    {
                        Transfers.SaveShadow(club, day, checks);
                        ShowTargets();
                        var reasons = _targetRows.Select(target => (target, why: WhyNotReady(target))).ToList();
                        Log.Add($"獲得リスト：候補{inquiries.Count}人（推薦B以上{inquiries.Count(Transfers.RecommendedForInquiry)}人）、"
                            + $"保存した代理人の回答 {reused}人、FMで確認 {visit.Count}人（SDが追う{at}人）"
                            + (ask ? "" : "・回答の読み込みのみ" + (check != TargetAgentCheck.Read ? $"（{await AgentInquiries.WhyNotNow(day)}）" : ""))
                            + $"、{TargetSummary()}"
                            + $"／所要 代理人の先読み {prefetching.TotalSeconds:0.0}秒、FMで確認 {visiting.TotalSeconds:0.0}秒、保存した回答の判定 {keptJudging.TotalSeconds:0.0}秒");
                        if (ask && season is { Open: false })
                            Log.Add($"代理人への照会：移籍期間の前なので始める（{season.WindowStart:yyyy/M/d}開始、SDは{SdJudgement.Current.InquiryLeadDays}日前から動く）");
                        var left = reasons.Where(row => row.why != null)
                            .GroupBy(row => Regex.Replace(row.why, @"£?-?\d[\d,.]*", "N"))
                            .OrderByDescending(group => group.Count())
                            .Select(group => $"{group.Count()}人：{group.First().why}（例 {group.First().target.Player.Name}）").ToList();
                        if (left.Count > 0) Log.Add("獲得候補の照会と条件：" + string.Join("／", left));
                        // a position in need: every candidate by name, the DoF's verdict and why he is or is not listed
                        foreach (var group in SquadEval.NeedGroups.Select(need => need == "WB" ? "FB" : need).Distinct())
                        {
                            var named = targets.Where(target => Transfers.OfferGroup(target.Player.Position) == group)
                                .Select(target => $"{target.Player.Name}＝" + (Listable(target) ? WhyNotReady(target) ?? "条件適合"
                                    : $"{target.Verdict.Verdict}（{target.Verdict.Reason}）")).ToList();
                            Log.Add($"要補強 {group}（週給の枠 {AcquisitionBudget.For(finance, group).WageBasis}）の候補{named.Count}人：" + string.Join("／", named));
                        }
                        return;
                    }
                }
                _targetStatus.Text = "FMのセーブか日付が変わった。候補を更新する。";
            }
            else _targetStatus.Text = "FMのセーブを確認できない。";
            _targetRows.Clear();
            _targetSnapshot = null;
            ShowTargets();
        }
        catch (Exception error)
        {
            _targetStatus.Text = "獲得候補の更新を中断。詳細はログ。";
            _targetRows.Clear();
            _targetSnapshot = null;
            ShowTargets();
            Log.Error("", error);
        }
        finally
        {
            _loadingTargets = false;
            ShowTargetWork(null);
            if (_targetCheckPending != TargetAgentCheck.Read)
            {
                var pending = _targetCheckPending;
                _targetCheckPending = TargetAgentCheck.Read;
                await UpdateTargets(pending);
            }
            if (_advanceRequested != null && !_busy && !_loadingTargets)
                await RefreshAll(force: !_advanceDayReady);
        }
    }

    static Dictionary<long, Transfers.ShadowEntry> EarlierRows(Dictionary<long, Transfers.ShadowEntry> kept)
        => kept.Where(row => row.Value.Target.Player.Club != Ctx.CurrentClubName
                && row.Value.Target.Verdict?.Verdict != WithDirector.Verdict.Pass
                && !WaitingForRetry(row.Value.Target))
            .ToDictionary(row => row.Key, row => row.Value);

    void ShowTargets()
    {
        var needs = SquadEval.Needs;
        _shadowRows = Ctx.CurrentGameDay is DateTime day
            ? Transfers.ShadowList(Ctx.SaveKey, day) : new();
        // the list stands until it is checked again (weekly in a window, monthly outside), not only on its own day
        bool current = _targetSnapshot is { } snapshot && snapshot.Club == Ctx.SaveKey && Ctx.CurrentGameDay >= snapshot.Day;
        var today = current ? _targetRows : new List<Transfers.Target>();
        // the kept answers stand in only until today's candidates are read; from then on the list is the candidates
        _earlierRows = current ? new() : EarlierRows(_shadowRows);
        var groups = Transfers.Shortlist(today.Where(Comparable).Concat(_earlierRows.Values.Select(row => row.Target)),
            _ => true, SquadEval.NeedGroups, perGroup: int.MaxValue, fits: Fits, screen: DisplayedScreen);
        var byGroup = groups.ToDictionary(group => group.Group, group => group.Players);
        _targetSlots = new();
        _targetNeeds = new();
        var placed = new HashSet<Transfers.Target>();
        foreach (var slot in TargetPositions)
        {
            // wingers and side midfielders are one group for the squad (W): the pitch shows them in their own rows
            var candidates = byGroup.TryGetValue(slot.Group == "SM" ? "W" : slot.Group, out var players)
                ? players.Where(target => FitsTargetSlot(slot, target.Player.Position)
                    && (slot.Group is not ("W" or "SM") || IsSideMidfielder(target.Player.Position) == (slot.Group == "SM")))
                    .ToList()
                : new List<Transfers.Target>();
            candidates = InOfferOrder(candidates);
            _targetSlots.Add(slot.Code, candidates);
            placed.UnionWith(candidates);
            var matching = needs.Where(item => NeedsTargetSlot(slot, item)).ToList();
            bool need = matching.Count > 0;
            string priority = matching.Any(n => n.TopPriority) ? "最優先" : matching.Any(n => n.SeasonIndex == 0) ? "優先" : "来季以降";
            if (need) _targetNeeds.Add(slot.Code);

            var button = _targetPositionButtons[slot.Code];
            string name = candidates.Count == 0 ? "候補なし" : candidates[0].Player.Name;
            button.Text = $"{slot.Code}  {candidates.Count}人{(need ? "  " + priority : "")}{Environment.NewLine}{name}";
            button.AccessibleName = $"{slot.Name}、候補{candidates.Count}人{(need ? "、" + priority : "")}";
            button.FlatAppearance.BorderColor = need ? Theme.Need : PitchLine;
            button.ForeColor = need ? Theme.Need : candidates.Count == 0 ? Muted : TextC;
        }

        var unplaced = InOfferOrder(groups.SelectMany(group => group.Players).Where(target => !placed.Contains(target)));
        if (unplaced.Count > 0) _targetSlots.Add(UnplacedSlot, unplaced);
        _unplacedTargets.Text = $"配置未確認  {unplaced.Count}人";
        _unplacedTargets.Visible = unplaced.Count > 0;

        if (current)
            _targetStatus.Text = TargetSummary(Environment.NewLine) + (_targetFinance is { CanSpend: false } stopped
                ? $"\n獲得は停止中。財政 {string.Join("、", stopped.Warnings)}" : "");
        bool hasSelection = _targetGroup != null && _targetSlots.ContainsKey(_targetGroup);
        string first = _targetNeeds.FirstOrDefault(code => _targetSlots[code].Count > 0)
            ?? _targetSlots.FirstOrDefault(entry => entry.Value.Count > 0).Key ?? "ST";
        SelectTargetGroup(hasSelection ? _targetGroup : first, keepPlayer: hasSelection);
    }

    string TargetSummary(string separator = "、")
    {
        var accepted = _targetRows.Where(target => Transfers.HasNegotiableReply(Transfers.RecentAgentScreen(target.Ref))).ToList();
        int comparable = accepted.Count(Comparable);
        var standings = accepted.Where(Comparable).Select(Layer).ToList();
        int queued = standings.Count(layer => layer <= QueuedAdjust), waiting = standings.Count(layer => layer == Waiting);
        int adjust = standings.Count(layer => layer == Adjust), shadow = standings.Count(layer => layer == Shadow);
        int noContact = _targetRows.Count(target => Transfers.RecentAgentScreen(target.Ref)?.Reason == ContractRenewals.NoAgentReason);
        int noReply = _targetRows.Count(target => Transfers.RecentAgentScreen(target.Ref)?.Advice == null) - noContact;
        int declines = _targetRows.Count(target => Transfers.RecentAgentScreen(target.Ref) is { Advice: not null } screen
            && !Transfers.HasNegotiableReply(screen));
        return $"照会対象 {_targetRows.Count}人、加入意思あり {accepted.Count}人、比較候補 {comparable}人"
            + $"（オファー対象 {queued}人、待ち {waiting}人、要調整 {adjust}人、シャドウ {shadow}人）"
            + $"{separator}加入の意思なし {declines}人、代理人なし {noContact}人、その他の回答未確認 {noReply}人";
    }

    static bool Listable(Transfers.Target target) => !target.InquiryOnly && (target.Verdict.Verdict == Verdict.Sign
        || Transfers.RecommendedForInquiry(target)
        || target.Verdict.Verdict == Verdict.Stretch && (Transfers.IsDepthCandidate(target)
            || SquadEval.SigningNeeded(target.Player.Position)
            || Departures.Urgent().Contains(Transfers.OfferGroup(target.Player.Position))));

    Transfers.ShadowEntry Earlier(Transfers.Target target) => _earlierRows.GetValueOrDefault(Planner.Id(target.Ref));

    Transfers.AgentScreen DisplayedScreen(Transfers.Target target)
        => Earlier(target)?.Screen ?? Transfers.RecentAgentScreen(target.Ref);

    // every player who would talk to us; what the SD does not recommend now is marked, not hidden
    static bool Comparable(Transfers.Target target) => !target.InquiryOnly && HasComparableReply(target);

    bool Fits(Transfers.Target target) => Earlier(target) == null && WhyNotReady(target) == null;

    // order within a position = the order the SD bids in, from the top;
    // at the bottom the players he does not recommend — those are the shadow list
    const int Pursued = 0, Queued = 1, QueuedAdjust = 2, Waiting = 3, Adjust = 4, EarlierLayer = 5, Shadow = 6;

    int Layer(Transfers.Target target)
    {
        if (Negotiation.Pursuing(Planner.Id(target.Ref)) || LoanBids.Pursuing(Planner.Id(target.Ref))
            || FreeSignings.Pursuing(Planner.Id(target.Ref))) return Pursued;
        if (!Recommended(target)) return Shadow;
        if (Earlier(target) != null) return EarlierLayer;
        if (Transfers.RecentAgentScreen(target.Ref) is not { Keep: true }) return Adjust;
        if (Transfers.OfferBlock(target, _targetFinance) != null) return Waiting;
        return !Transfers.BrokeDown(target) && WhyNotReady(target) == null ? Queued : QueuedAdjust;
    }

    List<Transfers.Target> InOfferOrder(IEnumerable<Transfers.Target> targets)
        => targets.OrderBy(Layer).ThenBy(Transfers.BrokeDown).ThenBy(target => DisplayedScreen(target)?.Status == "見送り").ThenByDescending(target => Verdict.RecruitmentRank(target.Player)).ThenByDescending(Transfers.OfferScore(_targetRows))
            .ThenBy(target => DisplayedScreen(target)?.WageUpperGbp ?? double.MaxValue)
            .ThenBy(target => target.Player.Name, StringComparer.CurrentCulture).ToList();

    string Standing(Transfers.Target target) => Layer(target) switch
    {
        Pursued => "交渉中",
        QueuedAdjust when Transfers.BrokeDown(target) => "今期決裂・後回し",
        Queued => "オファー対象",
        QueuedAdjust => "オファー対象（要調整・後回し）",
        Waiting => $"待ち（{Transfers.OfferBlock(target, _targetFinance)}）",
        Adjust => "要調整",
        EarlierLayer => $"{EarlierReply}（{Earlier(target).Checked:M/d}）",
        _ => target.Verdict.Verdict == Verdict.Pass ? "シャドウ（SD見送り）" : "シャドウ（推奨外）",
    };

    // outside the SD's recommendation: nothing to inquire for, or his own verdict is 見送り
    static bool Recommended(Transfers.Target target) => Listable(target) && target.Verdict.Verdict != Verdict.Pass;

    static bool WaitingForRetry(Transfers.Target target) => Ctx.CurrentGameDay is DateTime today
        && Negotiation.EndedRecently(Planner.Id(target.Ref), today);

    static bool HasComparableReply(Transfers.Target target) => !WaitingForRetry(target)
        && Transfers.HasNegotiableReply(Transfers.RecentAgentScreen(target.Ref));

    string WhyNotReady(Transfers.Target target) => !Listable(target) ? NotRecommended
        : WaitingForRetry(target) ? "再オファー待ち（決裂・撤回・FMでの終了）"
        : Transfers.Unrealistic(target, Transfers.RecentAgentScreen(target.Ref), _targetFinance);

    static bool FitsTargetSlot(TargetSlot slot, string position)
        => slot.Side == 'C' || PositionSides.Match(position ?? "").Groups[1].Value.Contains(slot.Side.ToString(), StringComparison.OrdinalIgnoreCase);

    // 「M (R)」「MF/AM (L)」 is a side midfielder, 「AM (R)」 a winger: the first midfield role FM lists decides
    static readonly Regex MidfieldRole = new(@"\b(AM|MF|M)\b", RegexOptions.IgnoreCase);
    internal static bool IsSideMidfielder(string position)
        => MidfieldRole.Match(position ?? "") is { Success: true } role && !role.Value.Equals("AM", StringComparison.OrdinalIgnoreCase);

    static bool NeedsTargetSlot(TargetSlot slot, SquadEval.Need need)
    {
        string position = need.Text?.Split('：', 2)[0] ?? "";
        bool wingBack = position.Contains("ウイングバック") || position.Contains("ウィングバック");
        string group = need.Group == "FB" && wingBack ? "WB"
            : need.Group == "W" && position.Contains("サイドハーフ") ? "SM" : need.Group;
        if (group != slot.Group) return false;
        char side = position.StartsWith("左", StringComparison.Ordinal) ? 'L'
            : position.StartsWith("右", StringComparison.Ordinal) ? 'R' : 'C';
        return slot.Side == 'C' || side == 'C' || slot.Side == side;
    }

    void SelectTargetGroup(string code, bool keepPlayer = false)
    {
        long player = keepPlayer && _targetCandidates.SelectedItem is TargetCandidateRow selected ? Planner.Id(selected.Target.Ref) : 0;
        _targetGroup = code;
        foreach (var (key, button) in _targetPositionButtons)
        {
            button.BackColor = key == code ? PitchSelection : PitchCard;
            button.FlatAppearance.BorderSize = key == code ? 2 : 1;
        }
        _unplacedTargets.BackColor = code == UnplacedSlot ? PitchSelection : PitchCard;
        var selectedSlot = TargetPositions.FirstOrDefault(slot => slot.Code == code);
        string position = selectedSlot?.Name ?? "配置未確認";
        var matching = SquadEval.Needs.Where(n => selectedSlot != null && NeedsTargetSlot(selectedSlot, n)).ToList();
        _targetPositionLabel.Text = !matching.Any() ? position : position + "  ·  " +
            (matching.Any(n => n.TopPriority) ? "最優先" : matching.Any(n => n.SeasonIndex == 0) ? "優先" : "来季以降");
        var candidates = _targetSlots.GetValueOrDefault(code);
        _targetCandidates.BeginUpdate();
        try
        {
            _targetCandidates.Items.Clear();
            if (candidates != null)
                _targetCandidates.Items.AddRange(candidates.Select((target, index) =>
                    new TargetCandidateRow(target, DisplayedScreen(target), index + 1,
                        Earlier(target) is { } saved ? $"{EarlierReply}（{saved.Checked:M/d}）" : WhyNotReady(target),
                        Standing(target), Layer(target))).ToArray());
            if (_targetCandidates.Items.Count > 0)
                _targetCandidates.SelectedIndex = Math.Max(0, candidates.FindIndex(target => Planner.Id(target.Ref) == player));
        }
        finally { _targetCandidates.EndUpdate(); }
        ShowTargetDetails();
    }

    void ShowTargetDetails()
    {
        if (_targetCandidates.SelectedItem is not TargetCandidateRow row)
        {
            _targetDetails.Text = _targetSnapshot.HasValue || _earlierRows.Count > 0 ? "このポジションの候補なし" : "";
            return;
        }
        var target = row.Target;
        var player = target.Player;
        string age = player.Age is double years ? $" ・ {years:0}歳" : "";
        var lines = new List<string>
        {
            player.Name,
            $"{player.Club} ・ {player.Position}{age}",
            "",
            $"SDの判断  {target.Verdict.Reason}",
            Layer(target) is Queued or QueuedAdjust ? $"オファー順  このポジションで{row.Rank}番目 ・ {row.Standing}"
                : $"オファー  {(Layer(target) == Pursued ? "" : "今は出さない ・ ")}{row.Standing}",
        };
        if (Development.Assess(player) is double potential && potential > 0)
        {
            lines[3] = $"通常補強  {target.Verdict.Reason}";
            if (Layer(target) != Pursued) lines[4] = "通常補強の" + lines[4];
            lines.Add($"青田買い  潜在★{(potential - 10) / 2:0.##} ・ " +
                (Development.Hold() ?? "育成候補（予算・代理人の条件を別途確認）"));
        }
        else if (SquadEval.SigningForDepth(player.Position))
            lines.Add(Verdict.ClearFirstChoice(player) ? "先発強化候補。起用の約束と代理人の希望を照合" : Transfers.OfferGroup(player.Position) == "GK" ? "獲得時の起用  控え・カップ戦要員" : "獲得時の起用  ローテーション・控え（先発確約なし）");
        if (Earlier(target) is { } shadow)
        {
            lines.Add($"FMの代理人回答日  {shadow.Checked:yyyy-MM-dd}");
            lines.Add("今日の候補を読み込む前の表示");
        }
        else if (row.Block is string block)
            lines.Add(block == NotRecommended ? $"シャドウリスト  {block}" : $"条件の調整  {block}");
        var sd = SdJudgement.Current;
        bool potentialBonus = Verdict.PotentialPriority(player, sd);
        if (potentialBonus) lines.Add("優先度＋1　潜在能力★4以上（SDの推定）");
        double preference = Verdict.SigningPreference(player, sd);
        if (preference > 0) lines.Add($"優先度＋{preference:0.##}　SDの獲得傾向に合致");
        double agePoints = Verdict.AgePreference(player, sd);
        if (agePoints > 0) lines.Add($"優先度＋{agePoints:0.##}　SDが獲得したい年齢");
        if (agePoints < 0) lines.Add($"優先度－{-agePoints:0.##}　SDが獲得したい年齢に合わない");
        if (preference < 0) lines.Add($"優先度－{-preference:0.##}　SDの獲得傾向に合わない");
        if (Transfers.CoverWagePoints(_targetRows)(target, null) is (< 0 and double wagePoints, double middle))
            lines.Add($"優先度－{-wagePoints:0.##}　希望週給が控え候補の中央値 £{middle:N0} を上回る");
        var factors = Verdict.TendencyFactors(player, sd);
        if (factors.Count > 0)
        {
            double total = Verdict.TendencyPoints(player, sd);
            var names = string.Join("、", factors.Select(f => (f.Points < 0 ? "－" : "＋") + f.Text));
            lines.Add($"優先度{total:+0.##;-0.##;0}　{names}（SDの傾向）");
        }
        if (target.Verdict.Notes.Count > 0) lines.Add(string.Join("、", target.Verdict.Notes));
        if (player.Languages != null) lines.Add($"言語  {string.Join("、", player.Languages)}");
        if (Verdict.PersonalityInformation(player) != null) lines.Add($"性格  {player.Personality}");
        double hg = SquadRights.ReturnBonus(player.Homegrown);
        if (hg > 0) lines.Add($"加点  {(SquadRights.ClubTrained(player.Homegrown) ? "自クラブ育成" : "国内育成")}");
        lines.AddRange(CharacterFit.For(player).Select(factor => $"{(factor.Points > 0 ? "加点" : "減点")}  {factor.Text}"));
        string group = Transfers.OfferGroup(player.Position);
        if (_targetFinance is { Known: true } money
            && !Negotiation.Pursuing(Planner.Id(target.Ref)))
        {
            double rate = TransferCurrency.DisplayRate;
            double exposure = AcquisitionBudget.For(money, group).FeeReservations * rate;
            double estimate = Negotiation.OfferLimit(0, (player.ValueHi ?? 0) * Negotiation.StatusFactor(player.TransferStatus)) * rate;
            if (estimate > 0 && estimate > money.TransferBudget)
                lines.Add($"移籍金の想定上限 £{estimate:N0} が移籍予算 £{money.TransferBudget:N0} を超える。");
            else if (estimate > 0 && exposure > 0 && estimate + exposure > money.TransferBudget)
                lines.Add($"移籍金の想定上限 £{estimate:N0} ＋提示中の上限 £{exposure:N0} が移籍予算 £{money.TransferBudget:N0} を超える。");
        }
        if (row.Screen is { } screen)
        {
            lines.Add("");
            lines.Add($"代理人  {screen.Reason}");
            if (screen.Advice is { } advice)
            {
                lines.Add($"加入への関心  {advice.Interest}");
                lines.AddRange(advice.Wants);
            }
        }
        else lines.Add("代理人  未確認");
        lines.Add("");
        lines.Add($"スカウト  {player.KnowledgeText} ・ {target.From}");
        _targetDetails.Text = string.Join(Environment.NewLine, lines);
    }

    sealed class TargetPitch : Panel
    {
        public TargetPitch()
        {
            DoubleBuffered = true;
            ResizeRedraw = true;
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var field = Rectangle.Inflate(ClientRectangle, -6, -6);
            if (field.Width <= 0 || field.Height <= 0) return;
            using var pen = new Pen(PitchLine);
            e.Graphics.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            e.Graphics.DrawRectangle(pen, field);
            int middle = field.Top + field.Height / 2;
            e.Graphics.DrawLine(pen, field.Left, middle, field.Right, middle);
            int circle = Math.Min(field.Width, field.Height) / 5;
            e.Graphics.DrawEllipse(pen, field.Left + (field.Width - circle) / 2, middle - circle / 2, circle, circle);
            void EndBoxes(int width, int depth)
            {
                int left = field.Left + (field.Width - width) / 2;
                e.Graphics.DrawRectangle(pen, left, field.Top, width, depth);
                e.Graphics.DrawRectangle(pen, left, field.Bottom - depth, width, depth);
            }
            EndBoxes(field.Width * 3 / 5, field.Height / 6);
            EndBoxes(field.Width / 4, field.Height / 18);
        }
    }
}
