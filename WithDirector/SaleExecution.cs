using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class SaleExecution
{
    const string Status = "SetTransferStatusTransferStatus";
    const string Price = "SetTransferStatusAskingPrice";
    const string MarketSuffix = " - 市場価値";
    const string TransferRoomAction = "transfer-room";
    static readonly SemaphoreSlim Gate = new(1, 1);
    sealed record Identity(string Player, long Club, long Manager, string Context, long Id, bool? IsLoanIn)
    {
        public string Listing => $"825307168:100,1198877028:{Context},1348620377:{Manager},1483434337:{Id},1668052322:{Club}";
        public string Offer => $"825307168:137,1097102964:-1,1130527075:{Club},1131637859:{Club},1194550122:-8388609,1198877028:{Context},1348620377:{Manager},1348825715:{Id}";
    }

    static Dictionary<string, object> Map(object value) => value as Dictionary<string, object>;
    static object Key(object value, string key) => Map(value)?.GetValueOrDefault(key);
    static List<object> Rows(object value) => value as List<object> ?? new();
    static object Ref(string name, string refText) => new { op = "var", name, refText };
    static object Read(params string[] paths) => new { op = "read", timeout = 2, paths };
    static object Hold(string path) => new { op = "hold", path, timeout = 2 };

    static async Task<Identity> Resolve(long id, bool development = false)
    {
        var (result, _) = await Game.Rpc(Read("human", "human.Club", "human.Club.MainTeam"));
        var data = result.FirstOrDefault();
        string manager = Key(data, "human") as string, club = Key(data, "human.Club") as string;
        var context = Regex.Match(manager ?? "", @"1198877028:(\d+),");
        long clubId = Planner.Id(club), managerId = Planner.Id(manager);
        string team = Key(data, "human.Club.MainTeam") as string;
        if (!context.Success || id <= 0 || clubId <= 0 || managerId <= 0 || Planner.Id(team) <= 0
            || club?.Contains(context.Value, StringComparison.Ordinal) != true) return null;
        string player = $"825307168:28,1198877028:{context.Groups[1].Value},1685218662:{id}";
        var (identity, _) = await Game.Rpc(Ref("selectedPlayer", player), Read("@selectedPlayer.Club", "@selectedPlayer.Team", "@selectedPlayer.ContractClub", "@selectedPlayer.IsInjured"));
        var owner = identity.LastOrDefault();
        if (development && Key(owner, "@selectedPlayer.IsInjured") is true) return null;
        if (Key(owner, "@selectedPlayer.Club") as string != club
            || Key(owner, "@selectedPlayer.Team") is not string actualTeam
            || actualTeam != team && !(development && YouthEval.Fresh && YouthEval.Last.Any(p => p.Id == id && p.Class == YouthEval.DevLoan)
                && Planner.Id(actualTeam) > 0 && actualTeam.Contains(context.Value, StringComparison.Ordinal))) return null;
        bool? loanIn = SquadEval.LoanInByOwnership(clubId, clubId, Planner.Id(Key(owner, "@selectedPlayer.ContractClub") as string));
        return new(player, clubId, managerId, context.Groups[1].Value, id, loanIn);
    }

    static async Task<(double? Status, double? Price)> Actual(Identity id)
    {
        var (result, _) = await Game.Rpc(Ref("player", id.Player),
            Read("@player.TransferStatusDetails", "@player.TransferValueRange"));
        var data = result.LastOrDefault();
        return (Key(Key(data, "@player.TransferStatusDetails"), "O9ch") as double?,
            Key(Key(data, "@player.TransferValueRange"), "VXRB") as double?);
    }

    internal static async Task<string> Execute(long playerId, bool offer,
        (string Save, string Session, DateTime? Day) scope, bool automaticListing = false)
    {
        if (Game.ReadOnly) return "見るだけモード。";
        if (automaticListing && !Settings.Current.autoListing) return "移籍リストへの自動掲載はオフ。";
        if (!await Gate.WaitAsync(0)) return "売却操作を実行中。";
        try
        {
            if (!await Ctx.Load() || scope != Ctx.Scope || scope.Save == null)
                return "FMのセーブを確認できない。";
            var id = await Resolve(playerId);
            if (id == null) return "トップチームの選手を確認できない。";
            if (id.IsLoanIn != false) return "FMで期限付移籍での加入中、または契約の所属を確認できないため売却保留。";
            if (SquadEval.Last.Any(player => player.Id == playerId && player.RequiredGoalkeeper))
                return "プランナーと負傷状況から必要なGKとして残す。";
            return offer ? await Offer(id, scope) : await List(id, scope, automaticListing: automaticListing);
        }
        finally { Gate.Release(); }
    }

    // the asking price of a listed player brought down to this share of FM's market value; null = nothing changed
    internal static async Task<string> Reprice(long playerId, double target, (string Save, string Session, DateTime? Day) scope)
    {
        if (Game.ReadOnly || !(target > 0 && double.IsFinite(target)) || !await Gate.WaitAsync(0)) return null;
        try
        {
            if (!await Ctx.Load() || scope != Ctx.Scope || scope.Save == null) return null;
            var id = await Resolve(playerId);
            if (id?.IsLoanIn != false || SquadEval.Last.Any(player => player.Id == playerId && player.RequiredGoalkeeper)
                || (await Actual(id)).Status != 0) return null;
            string result = await List(id, scope, target);
            return result.StartsWith("掲載済み", StringComparison.Ordinal) ? null : result;
        }
        finally { Gate.Release(); }
    }

    // a listing that names no price (FM: -1) goes to no club: the SD's price is put on it. Says what came of it
    // (Gallagher stood on the list without a price and was never offered)
    internal static async Task<string> SetMissingPrice(long playerId, double target, (string Save, string Session, DateTime? Day) scope)
    {
        if (Game.ReadOnly) return "見るだけモード。";
        if (!(target > 0 && double.IsFinite(target))) return "SDの評価額を出せない。";
        if (!await Gate.WaitAsync(0)) return "売却操作を実行中。";
        try
        {
            if (!await Ctx.Load() || scope != Ctx.Scope || scope.Save == null) return "FMのセーブを確認できない。";
            var id = await Resolve(playerId);
            if (id?.IsLoanIn != false) return "トップチームの選手を確認できない。";
            if (await Actual(id) is not { Status: 0, Price: <= 0 }) return "掲載の状態が変わった。";
            return await List(id, scope, target, missing: true);
        }
        finally { Gate.Release(); }
    }

    internal const string Unlisted = "移籍リストから外した。";
    internal const string PriceChanged = "希望額がSDの掲載と違うので、監督の掲載として残す。";

    internal static async Task<double?> AskingPrice(long playerId)
    {
        var id = await Resolve(playerId);
        return id != null && await Actual(id) is { Status: 0, Price: double price } ? price : null;
    }

    internal static async Task<DateTime?> Joined(long playerId)
    {
        var id = await Resolve(playerId);
        if (id == null) return null;
        var (result, _) = await Game.Rpc(Ref("player", id.Player), Read("@player.ClubJoinDate"));
        return FmDate.Read(Key(result.LastOrDefault(), "@player.ClubJoinDate") as string);
    }

    // the SD's own listing taken back (FM's 「ステータス未設定」)
    internal static async Task<string> Unlist(long playerId, double expected, (string Save, string Session, DateTime? Day) scope)
    {
        if (Game.ReadOnly) return "見るだけモード。";
        if (!await Gate.WaitAsync(0)) return "売却操作を実行中。";
        try
        {
            if (!await Ctx.Load() || scope != Ctx.Scope || scope.Save == null) return "FMのセーブを確認できない。";
            var id = await Resolve(playerId);
            if (id == null) return "トップチームの選手を確認できない。";
            var before = await Actual(id);
            if (before.Status != 0) return "掲載されていない。";
            if (expected > 0 && before.Price != expected) return PriceChanged;
            const string list = "@sale.SetTransferStatusTransferStatusOptionsList";
            var (options, _) = await Game.Rpc(Ref("sale", id.Listing), Read("@sale.Person", list, "@sale.CanUndo", "@sale." + Status));
            var data = options.LastOrDefault();
            if (Planner.Id(Key(data, "@sale.Person") as string) != id.Id || Key(data, "@sale.CanUndo") is not bool hasEdits)
                return "掲載下書きの本人を確認できない。";
            int none = Rows(Key(data, list)).FindIndex(item => Key(item, "ptvl") is 0d && Key(item, "qvJ6") as string == "ステータス未設定");
            if (none < 0) return "FMの掲載選択肢に「ステータス未設定」がない。";
            bool Cleared(object read, string prefix) => Key(read, prefix + ".CanUndo") is true && Key(Key(read, prefix + "." + Status), "ptvl") is 0d;
            if (hasEdits && !Cleared(data, "@sale")) return "別の掲載下書きを編集中。";
            if (scope != Ctx.Scope || !await Ctx.MatchesLiveTeam()) return "セーブが変わったため保留。";
            if (!hasEdits)
                await Game.Rpc(Ref("sale", id.Listing), Hold("@sale." + Status),
                    new { op = "set", path = "@sale." + Status, value = new { @ref = list, index = none } },
                    new { op = "wait", ms = 800 });
            var (draft, _) = await Game.Rpc(Ref("fresh", id.Listing), Read("@fresh.CanUndo", "@fresh." + Status));
            if (!Cleared(draft.LastOrDefault(), "@fresh")) return "掲載下書きの状態を確認できない。確定は保留。";
            if (scope != Ctx.Scope || !await Ctx.MatchesLiveTeam()) return "セーブが変わったため保留。";
            await Game.Rpc(Ref("sale", id.Listing), new { op = "event", id = "0000001D", target = "@sale" },
                new { op = "wait", ms = 800 });
            return (await Actual(id)).Status is double now && now != 0 ? Unlisted : "確定後の掲載状態を確認できない。";
        }
        finally { Gate.Release(); }
    }

    static async Task<string> List(Identity id, (string Save, string Session, DateTime? Day) scope, double? target = null,
        bool automaticListing = false, bool missing = false)
    {
        var before = await Actual(id);
        bool listed = before.Status == 0 && before.Price > 0;
        if (listed && target == null) return $"掲載済み。希望額 £{before.Price:N0}。";
        if (target != null && !listed && !(missing && before.Status == 0)) return "既存の掲載を確認できない。";
        if (before.Status is not (0d or 2d)) return "現在の掲載状態を確認できない。";
        const string list = "@sale.SetTransferStatusTransferStatusOptionsList";
        const string prices = "@sale.SetTransferStatusAskingPriceListProps.IntervalValues";
        var (options, _) = await Game.Rpc(Ref("sale", id.Listing), Read("@sale.Person", list, prices, "@sale.CanUndo", "@sale." + Status, "@sale." + Price));
        var optionsData = options.LastOrDefault();
        if (Planner.Id(Key(optionsData, "@sale.Person") as string) != id.Id || Key(optionsData, "@sale.CanUndo") is not bool hasEdits)
            return "掲載下書きの本人を確認できないか、編集中の下書きがある。";
        var statuses = Rows(Key(optionsData, list));
        var fees = Rows(Key(optionsData, prices));
        int listing = statuses.FindIndex(item => Key(item, "ptvl") is 1d && Key(item, "qvJ6") as string == "移籍リストに掲載");
        int price = fees.FindIndex(item => Key(item, "qvJ6") is string label && label.EndsWith(MarketSuffix, StringComparison.Ordinal)
            && Key(item, "ptvl") is double value && value > 0);
        if (listing < 0 || price < 0 || Key(fees[price], "ptvl") is not double amount)
            return "FMの掲載選択肢か市場価値を取得できない。";
        if (target is double minimum)
        {
            // Use the nearest FM price at or above the target to preserve the minimum.
            var lower = fees.Select((item, index) => (Index: index, Value: Key(item, "ptvl") as double? ?? 0))
                .Where(row => row.Value >= minimum).OrderBy(row => row.Value).FirstOrDefault();
            // no price to keep to: the dearest FM offers when the SD's own is above them all
            if (missing && lower.Value <= 0)
                lower = fees.Select((item, index) => (Index: index, Value: Key(item, "ptvl") as double? ?? 0)).OrderByDescending(row => row.Value).First();
            if (lower.Value <= 0) return listed ? $"掲載済み。希望額 £{before.Price:N0}。" : "引き下げ先の希望額が FM の選択肢にない。";
            (price, amount) = (lower.Index, lower.Value);
            if (listed && before.Price <= amount) return $"掲載済み。希望額 £{before.Price:N0}。";
        }

        bool Matches(object data, string prefix) => Key(data, prefix + ".CanUndo") is true
            && Key(Key(data, prefix + "." + Status), "ptvl") is 1d && Key(data, prefix + "." + Price) as double? == amount;
        if (hasEdits && !Matches(optionsData, "@sale")) return "別の掲載下書きを編集中。";
        if (scope != Ctx.Scope || !await Ctx.MatchesLiveTeam()) return "セーブが変わったため掲載を保留。";
        if (automaticListing && !Settings.Current.autoListing) return "移籍リストへの自動掲載はオフ。";
        if (!hasEdits)
        {
            await Game.Rpc(Ref("sale", id.Listing),
                Hold("@sale." + Status), Hold("@sale." + Price),
                new { op = "set", path = "@sale." + Status, value = new { @ref = list, index = listing } },
                new { op = "set", path = "@sale." + Price, value = new { @ref = prices, index = price } },
                new { op = "wait", ms = 800 });
        }
        var (checkedDraft, _) = await Game.Rpc(Ref("fresh", id.Listing),
            Read("@fresh.CanUndo", "@fresh." + Status, "@fresh." + Price));
        if (!Matches(checkedDraft.LastOrDefault(), "@fresh")) return "掲載下書きの希望額・状態を確認できない。確定は保留。";
        if (scope != Ctx.Scope || !await Ctx.MatchesLiveTeam()) return "セーブが変わったため掲載を保留。";
        if (target != null && await Actual(id) != before) return "既存の掲載が変わったため希望額の変更を保留。";
        if (automaticListing && !Settings.Current.autoListing) return "移籍リストへの自動掲載はオフ。";

        await Game.Rpc(Ref("sale", id.Listing), new { op = "event", id = "0000001D", target = "@sale" },
            new { op = "wait", ms = 800 });
        var after = await Actual(id);
        return after.Status == 0 && after.Price == amount
            ? listed ? $"希望額を £{before.Price:N0} から £{amount:N0} に下げた。" : missing ? $"希望額を £{amount:N0} に設定。" : $"移籍リストに掲載。希望額 £{amount:N0}。"
            : "確定したがFMに反映されない（現在 " + (after.Status switch { 0d => "掲載中", 2d => "掲載なし", null => "状態を読めない", _ => "別の指定" })
                + (after.Price > 0 ? $"、希望額 £{after.Price:N0}" : "") + "）。";
    }

    static async Task<List<object>> OfferActions(string session)
    {
        if (!await Game.HasSpeakTo(session)) return new();
        var (reply, _) = await Game.Rpc(Ref("saleOffer", session),
            new { op = "var", name = "saleSpeak", path = "@saleOffer.SpeakTo" },
            new { op = "var", name = "saleActions", path = "@saleSpeak.Actions" },
            Read("@saleActions.PrimaryNpcWithActions"));
        var npc = Key(reply.LastOrDefault(), "@saleActions.PrimaryNpcWithActions");
        return Rows(Key(Key(npc, "acti"), "Wqt6"));
    }

    static int SendIndex(List<object> actions)
        => actions.FindIndex(button => Key(button, "9hWl") as string == "選手をオファー"
            && Key(button, "even") is 32d && Key(button, "sf3p") is 1852272752d && Key(button, "0xDm") is true);

    internal const string OfferedLately = "この1週間にTransferRoomへ売り込み済み。";

    static TransferAttemptStore.WriteResult RecordOffer(Identity id, string save, DateTime? day, double price)
    {
        // once a week, at any price: an offer nobody took up is made again (it used to go out once for good)
        string reference = FormattableString.Invariant($"{id.Manager}:{id.Club}:{id.Id}");
        if (day is not DateTime today) return TransferAttemptStore.WriteResult.Unavailable;
        if (TransferAttemptStore.Current.ForOffer(save, reference, TransferRoomAction)
            .Any(sent => sent.Day is DateTime on && on <= today && (today - on).TotalDays < 7)) return TransferAttemptStore.WriteResult.Duplicate;
        return TransferAttemptStore.Current.Record(new(save, reference, TransferRoomAction,
            TransferAttemptStore.Fingerprint(new { price, Day = today.Date }), today));
    }

    static async Task<string> Offer(Identity id, (string Save, string Session, DateTime? Day) scope)
    {
        var actual = await Actual(id);
        bool listed = actual.Status == 0;
        double price = actual.Price is double asked && double.IsFinite(asked) ? asked : 0;
        if (listed && price <= 0) return "希望額つきの掲載を先に確認する。";
        if (!listed)
        {
            // FM offers an unlisted player too; only the manager's order to sell is ground for it
            if (actual.Status != 2 || !SdListing.Ordered(id.Id)) return "監督の積極売却の指定か、掲載の状態を確認できない。";
            // the price the manager set in FM stands, else the SD's own
            if (price <= 0 && SquadEval.Find(id.Id) is { } valued) price = OfferClauses.Round(SaleValuation.Value(valued));
            if (!(price > 0 && double.IsFinite(price))) return "SDの評価額を出せない。";
        }
        int index = SendIndex(await OfferActions(id.Offer));
        if (index < 0) return "TransferRoomの送信ボタンがない。次の日付で再確認する。";
        if (!await Ctx.Load() || scope != Ctx.Scope || await Resolve(id.Id) != id || await Actual(id) != actual)
            return "セーブ・選手・掲載条件が変わったため売り込みを保留。";
        index = SendIndex(await OfferActions(id.Offer));
        if (index < 0 || scope != Ctx.Scope) return "TransferRoomの送信ボタンかセーブを確認できない。";
        // a prospect is offered with the DoF's share of his next sale; a draft someone else is editing is left as it is
        bool clean = await LoanBids.Clean(id.Offer), sent = false;
        if (!listed && !clean) return "FMの売り込みの下書きを編集中。";
        try
        {
            if (!listed)
            {
                if (await OfferPolicy.GuaranteedFee(id.Offer) is not { Reference: string fee }
                    || await OfferClauses.Cash(fee) != price && !await OfferClauses.SetCash(fee, price))
                    return "売り込みの希望額をFMで確認できない。";
                if (scope != Ctx.Scope || !SdListing.Ordered(id.Id)) return "セーブか売却の指定が変わったため売り込みを保留。";
            }
            var clauses = new List<string>();
            if (clean)
            {
                clauses = await OfferClauses.ProtectSale(id.Offer, SquadEval.Find(id.Id), price, buyBack: true);
                if (clauses == null) return "売却条項を照合できないため売り込みを保留。";
                if (scope != Ctx.Scope) return "セーブが変わったため売り込みを保留。";
                index = SendIndex(await OfferActions(id.Offer));
                if (index < 0) return "TransferRoomの送信ボタンを確認できない。";
            }
            var record = RecordOffer(id, scope.Save, scope.Day, price);
            if (record == TransferAttemptStore.WriteResult.Duplicate)
                return OfferedLately;
            if (record != TransferAttemptStore.WriteResult.Recorded) return "TransferRoomの送信記録を保存できない。";
            sent = true;
            string with = clauses.Count == 0 ? "" : $"、条項 {string.Join("、", clauses)}";
            return await Transfers.Press(id.Offer, index) ? $"TransferRoomの送信イベントをFMが受理。{(listed ? "掲載希望額" : "掲載なし、希望額")} £{price:N0}{with}、結果は照合待ち。"
                : "TransferRoomへの送信結果を照合待ち。";
        }
        finally { if (clean && !sent && scope == Ctx.Scope) await LoanBids.Revert(id.Offer); }
    }
}
