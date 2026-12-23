namespace WithDirector;

// How the club's sporting director sees a transfer, from his own attributes and tendencies (the core of with Director).
// Only what a DoF's work needs is used: judging ability / potential, player data, negotiating,
// player recruitment (hidden), and the tendencies about signing players. Coaching, tactics, gestures, dress, hiring
// managers … are ignored. Read again for every club and day, so another club's (or a new) DoF gives his own view.
// Without a profile every value falls back to the app's old fixed rules.
internal static class SdJudgement
{
    internal sealed class Lens
    {
        public string Source = "SDの情報なし（アプリ標準）";
        // where inside the scouts' star range the DoF puts a player (0 = the low end, 1 = the high end)
        public double AbilityTrust = 0.5, PotentialTrust = 0.5;
        // 選手データの判定 15+: a wide range in the scouts' view is not a concern for him (he checks the data)
        public bool ReadsData;
        // the age he signs first-team players up to, and how strongly (0..1, half the positive priority points)
        public int? PreferredMaxAge;
        public double AgeStrictness;
        public string AgeTendency;
        // young players for a profit on resale (0..1): old players have no resale value for him
        public double ResaleWeight;
        // a frugal DoF (移籍予算に関して倹約家, 0..1)
        public double Frugal;
        // big money on young players (0..1): a price over value is less of a concern for a 23-or-under
        public double YoungMoney;
        // Signed points for ranking only. Financial policy never consumes a negative weight.
        public double Domestic, BigNames, LowerLeague, Versatile, Leaders;
        public double GrowthPriority, GrowthPenalty, BargainPriority, Under22Penalty, Under24Penalty, LoanPriority;
        // the same two tendencies held: points for a player under the age itself, and off one who fits neither
        public double Under22Priority, Under24Priority, OverAgePenalty;
        public bool AvoidLoans => LoanPriority < 0;
        public double ManyYouth, SecondTeam; // more money for prospects; many youth signings also favours the young
        public bool LoanMarket;       // cover: the loan market before a fee
        public bool BuyBacks;         // sales of the young: a buy-back for more of them
        public bool PaysUpfront;      // fees: less pushed into later seasons
        public bool OnePlayerBudget;  // most of the budget on one player is no concern
        // the share of the transfer budget one prospect may take
        public double YouthBudgetShare => ManyYouth > 0 || SecondTeam > 0 ? 0.15 : 0.10;
        // in a group without need, how far above the current No.1 a signing must be (star units ×2, 10..20 scale)
        public double UpgradeMargin = 1.0;
        // Bargaining affects the opening counter. It does not change the maximum fair price.
        public double AcquisitionOpeningDiscount;
        // how much a worry about a player's personality (人材管理: he can handle him) or about his language and settling
        // in (順応) weighs with this DoF; 1 = as read
        public double PersonalityConcern = 1, AdaptationConcern = 1;
        // 人材管理: how many veterans of good character are kept as squad players
        public int VeteranSlots = 2;
        // selling: how far over the DoF's floor a counter asks (negotiating 20 = +15%, 10 = +7.5%)
        public double SaleAsk = 1.075;
        // --- the rest of the decisions from his abilities ---
        // 交渉: a club's demand up to this far over the buying limit is countered, further off the bid is withdrawn
        public double CounterReach = 1.15;
        // Counter target when the received wage share or playing time needs an adjustment.
        public int LoanWageCounterPercent = 40;
        // 交渉: a renewal's first proposal is this share of the agent's ask
        public double RenewalOpening = 0.84;
        // 意志の強さ (+ 交渉): how many counters / re-proposals he sends before letting talks go
        public int? Determination;
        // the raw values the buying lines are drawn from (Verdict, Negotiation.StatusFactor), 10 = the old fixed lines
        public int Negotiating = 10, DataAnalysis = 10;
        public int Rounds => 1 + (Negotiating >= 15 ? 1 : 0) + (Determination >= 15 ? 1 : 0);
        // 若手指導: +1 keeps prospects a year longer, −1 gives up on them a year earlier
        public int YouthPatience;
        // 選手獲得 (hidden): a DoF who persuades well also goes for players whose interest is lukewarm
        public int? Recruitment;
        // 有望選手を期限付移籍させる: young players outside the regulars are loaned out for minutes
        public bool LoansProspects;
        public bool PersuadesLukewarm => Recruitment >= 14;
        // 代理人への照会 before a window opens: a DoF strong at recruiting or negotiating starts sounding agents out
        // earlier (three to six weeks)
        public int InquiryLeadDays => Math.Min(AgentInquiries.LongestLeadDays,
            21 + (Recruitment >= 14 ? 14 : 0) + (Negotiating >= 15 ? 7 : 0));
        // the held lines, from his abilities (were fixed): a prospect is 21 or younger (+ 若手指導 patience)
        // whose potential is over his level by 0.5 / (how far he believes potential); a high wage is over the group
        // median × 2; a non-regular is sold for resale from 29 (a data reader sees the decline at 28)
        public bool IsProspect(int age, double level, double potential)
            => age <= 21 + YouthPatience && potential > level + 0.5 / Math.Max(0.5, PotentialTrust / 0.5);
        public double HighWageFactor => 2.0;
        public int ResaleAge => DataAnalysis >= 15 ? 28 : 29;
        // 分割払い: the share of next season's transfer budget he will spend ahead, the yearly payments, and the least
        // share of a fee he still pays now. A frugal DoF carries less into later seasons.
        // how much heavier than our own offer a club's loan terms may be and still be taken without a counter
        public double LoanStretch => Clamp(1.12 - 0.008 * (Negotiating - 10) - 0.08 * Frugal, 1.02, 1.15);
        public double DeferShare => Clamp(0.35 + 0.01 * (Negotiating - 10) - 0.25 * Frugal - (PaysUpfront ? 0.15 : 0), 0.1, 0.5);
        public int InstallmentCount => PaysUpfront || Frugal >= 0.6 ? 2 : 3;
        public double UpfrontShare => Clamp(0.4 + 0.3 * Frugal + (PaysUpfront ? 0.2 : 0), 0.4, 0.8);
        // selling a prospect: the share of his next sale (FM's list goes in fives), and a buy-back for one with a full
        // star or so still to come as far as the DoF believes potential; a better negotiator gets it cheaper
        public int SellOnPercent => 10 + (ResaleWeight >= 0.5 ? 10 : ResaleWeight > 0 ? 5 : 0) + (Negotiating >= 15 ? 5 : 0);
        public bool WantsBuyBack(int age, double level, double potential)
            => age <= 21 + YouthPatience + (BuyBacks ? 2 : 0) && potential - level >= (BuyBacks ? 1.0 : 2.0) / Math.Max(0.5, PotentialTrust / 0.5);
        public double BuyBackMultiple => Clamp(2.0 - 0.05 * (Negotiating - 10), 1.5, 2.5);
        public List<string> Basis = new();
    }

    static (string Save, string Session, long Uid, Lens Lens) s_current;

    internal static Lens Current => Loaded ? s_current.Lens : new Lens();

    // the club's DoF has been read for this save (else Current is the app's standard, which says nothing about him)
    internal static bool Loaded => (s_current.Save, s_current.Session) == (Ctx.SaveKey, Ctx.SaveSession) && s_current.Lens != null;

    internal static event Action Read; // the DoF was looked for, found or not

    internal static void Reset() => s_current = default;

    // Reads the club's DoF (attributes, hidden values, tendency strengths) and makes his lens. Logs when the DoF changes.
    internal static async Task<Lens> Refresh()
    {
        var scope = Ctx.Scope;
        var profile = await SdProfile.Read();
        if (profile == null) Read?.Invoke();
        if (profile == null || scope.Save == null || scope != Ctx.Scope) return Current;
        var lens = From(profile);
        bool changed = !Loaded || s_current.Uid != profile.Uid;
        s_current = (scope.Save, scope.Session, profile.Uid, lens);
        Read?.Invoke();
        if (changed)
        {
            Log.Add("SD：" + SdProfile.Summary(profile));
            Log.Add("SDの見方：" + string.Join("／", lens.Basis));
        }
        return lens;
    }

    static double Clamp(double v, double lo, double hi) => Math.Max(lo, Math.Min(hi, v));

    // Most DoFs hold only a few tendencies: holding one at all already counts for most of its effect, the strength for the rest.
    internal static double Weight(int strength) => 0.7 + 0.3 * Math.Clamp(strength, 1, 20) / 20.0;

    // FM's negative and positive ranges are distinct. Missing and invalid data are neutral.
    internal static double RankingPoints(int strength)
    {
        double points = strength switch
        {
            >= 1 and <= 5 => -2 + (strength - 1) * 0.125,
            // Single quadratic through (6, 0), (15, 1) and (20, 2).
            >= 6 and <= 20 => (strength - 6) * (2 * strength + 5) / 315.0,
            _ => 0
        };
        return Math.Round(points, 2, MidpointRounding.AwayFromZero);
    }

    // A signing tendency held as strongly as FM shows it (15 and more): a player it does not fit loses what one it fits gains.
    internal static double Miss(double points) => points >= RankingPoints(SdProfile.ShownFrom) ? -points : 0;

    static double Held(SdProfile.Profile p, int id) => SdProfile.Held(p, id) is int strength ? Weight(strength) : 0;

    internal static Lens From(SdProfile.Profile p)
    {
        var lens = new Lens { Source = $"{p.Name}（{p.Role}）" };
        void Why(string line) => lens.Basis.Add(line);
        // no ratings, hidden values or tendency strengths in anything written
        static string Level(int value) => value >= 15 ? "高い" : value <= 7 ? "低い" : "普通";

        if (p.Attr("選手の実力判定") is int ability)
        {
            lens.AbilityTrust = Clamp(0.5 + (ability - 10) / 40.0, 0.25, 0.75);
            // a good judge of ability needs a smaller lead over the current No.1 to call a signing an upgrade
            lens.UpgradeMargin = Clamp(1.0 - 0.05 * (ability - 10), 0.5, 1.5);
            Why($"実力判定が{Level(ability)}：スカウトの星の幅の{(ability >= 15 ? "上側" : ability <= 7 ? "下側" : "中ほど")}で見る");
        }
        if (p.Attr("選手の潜在能力判定") is int potential)
        {
            lens.PotentialTrust = Clamp(0.5 + (potential - 10) / 40.0, 0.25, 0.75);
            Why($"潜在判定が{Level(potential)}：伸びしろを{(potential >= 15 ? "信じる" : potential <= 7 ? "割り引く" : "そのまま見る")}");
        }
        if (p.Attr("データ分析") is int data)
        {
            lens.ReadsData = data >= 15;
            lens.DataAnalysis = data;
            if (lens.ReadsData) Why("データ分析が高い：見立ての幅はデータで補える");
        }
        if (p.Attr("交渉") is int negotiating)
        {
            lens.AcquisitionOpeningDiscount = Clamp(0.005 * (negotiating - 10), 0, 0.05);
            lens.SaleAsk = Clamp(1 + 0.0075 * negotiating, 1.0, 1.15);
            lens.Negotiating = negotiating;
            lens.CounterReach = Clamp(1.15 + 0.01 * (negotiating - 10), 1.1, 1.3);
            lens.LoanWageCounterPercent = (int)Clamp(40 + 2 * (negotiating - 10), 40, 60);
            lens.RenewalOpening = Clamp(0.84 - 0.01 * (negotiating - 10), 0.75, 0.9);
            Why($"交渉が{Level(negotiating)}：" + (negotiating >= 15 ? "獲得の対案は低めから、売却の対案は強気、延長の初回提示は抑える"
                : negotiating <= 7 ? "相手の条件に寄った対案になる" : "標準の駆け引き"));
        }
        if (p.Attr("意志の強さ") is int determination)
        {
            lens.Determination = determination;
            Why($"意志の強さが{Level(determination)}：対案・再提示は最大{lens.Rounds}回");
        }
        if (p.Attr("若手指導") is int youthCoaching)
        {
            lens.YouthPatience = youthCoaching >= 15 ? 1 : youthCoaching <= 7 ? -1 : 0;
            Why($"若手指導が{Level(youthCoaching)}：ユースは{(lens.YouthPatience > 0 ? "1年長く育てる" : lens.YouthPatience < 0 ? "見切りを1年早める" : "標準の年齢で見極める")}");
        }
        if (p.Attr("選手獲得") is int recruitment)
        {
            lens.Recruitment = recruitment;
            Why("選手獲得：" + (lens.PersuadesLukewarm ? "関心が薄い選手も口説く" : "関心が薄い選手は追わない"));
        }

        if (p.Attr("人材管理") is int management)
        {
            lens.PersonalityConcern = Clamp(1 - (management - 10) / 20.0, 0.5, 1.5);
            lens.VeteranSlots = management >= 15 ? 3 : 2;
            Why($"人材管理が{Level(management)}：ベテランのスカッドプレイヤーは{(lens.VeteranSlots == 3 ? "3人" : "2人")}まで");
            Why($"人材管理が{Level(management)}：性格の懸念は{(management >= 15 ? "軽く" : management <= 7 ? "重く" : "そのまま")}見る");
        }
        if (p.Attr("順応") is int adaptability)
        {
            lens.AdaptationConcern = Clamp(1 - (adaptability - 10) / 20.0, 0.5, 1.5);
            Why($"順応が{Level(adaptability)}：言語と順応の懸念は{(adaptability >= 15 ? "軽く" : adaptability <= 7 ? "重く" : "そのまま")}見る");
        }

        double Tends(int id, string effect)
        {
            double weight = Held(p, id);
            if (weight > 0) Why($"傾向：{SdProfile.TendencyName(id)} → {effect}");
            return weight;
        }
        double Rank(int id, string effect = null)
        {
            // When the relay has only a direction, use the mildest strength visible in that list.
            int strength = p.Strength(id) ?? (p.TendsTo.Any(t => t.Id == id) ? SdProfile.ShownFrom
                : p.TendsNotTo.Any(t => t.Id == id) ? SdProfile.HeldFrom - 1 : 0);
            double points = RankingPoints(strength);
            if (points < 0) Why($"傾向：{SdProfile.TendencyName(id)} → " + (id == SdProfile.LoanMarket
                ? "完全移籍を優先し、期限付移籍は代替手段にする" : "該当する獲得候補を減点"));
            else if (points > 0 && effect != null) Why($"傾向：{SdProfile.TendencyName(id)} → {effect}");
            return points;
        }
        var growth = new[] { Rank(SdProfile.YoungForProfit), Rank(SdProfile.YoungMoney), Rank(SdProfile.ManyYouth) };
        lens.GrowthPriority = Math.Max(0, growth.Max());
        lens.GrowthPenalty = Math.Min(0, growth.Min());
        lens.BargainPriority = Rank(SdProfile.Frugal);
        double under22 = Rank(SdProfile.SignsU22, "22歳未満を加点"), under24 = Rank(SdProfile.SignsU24, "24歳未満を加点");
        (lens.Under22Priority, lens.Under22Penalty) = (Math.Max(0, under22), Math.Min(0, under22));
        (lens.Under24Priority, lens.Under24Penalty) = (Math.Max(0, under24), Math.Min(0, under24));
        lens.OverAgePenalty = Miss(Math.Max(under22, under24));
        // the age tendency he holds most strongly decides the age line, the younger one between equals
        var ages = new[] { (Id: SdProfile.SignsU22, Age: 22), (Id: SdProfile.SignsU24, Age: 24) }
            .Select(a => (a.Id, a.Age, Weight: RankingPoints(SdProfile.Held(p, a.Id) ?? 0) / 2)).Where(a => a.Weight > 0)
            .OrderByDescending(a => a.Weight).ThenBy(a => a.Age).ToList();
        if (ages.Count > 0)
        {
            (lens.PreferredMaxAge, lens.AgeStrictness) = (ages[0].Age, ages[0].Weight);
            lens.AgeTendency = SdProfile.TendencyName(ages[0].Id);
            Why($"傾向：{lens.AgeTendency} → トップチームの獲得は{ages[0].Age}歳まで");
        }
        // A neutral resale tendency must not add points indirectly through the growth estimate.
        lens.ResaleWeight = p.Strength(SdProfile.YoungForProfit) == 6 ? 0 : Tends(SdProfile.YoungForProfit, "再販価値を重く見る");
        lens.YoungMoney = Tends(SdProfile.YoungMoney, "若手の割高は許す");
        lens.ManyYouth = Tends(SdProfile.ManyYouth, "伸びしろのある若手を優先し、青田買いの予算を増やす");
        lens.SecondTeam = Tends(SdProfile.SecondTeam, "青田買いの予算を増やす");
        lens.Domestic = Rank(SdProfile.DomesticBased, "国内クラブの選手を加点");
        lens.LowerLeague = Rank(SdProfile.LowerLeague, "下位リーグの選手を加点");
        lens.BigNames = Rank(SdProfile.BigNames, "知名度の高い選手を加点");
        lens.Versatile = Rank(SdProfile.Versatile, "複数の位置をこなす選手を加点");
        lens.Leaders = Rank(SdProfile.Leaders, "性格の良いベテランを加点し、枠の空きがある間は年齢の方針から外す");
        if (lens.OverAgePenalty < 0 || new[] { lens.GrowthPriority, lens.BargainPriority, lens.Domestic, lens.LowerLeague, lens.BigNames,
                lens.Versatile }.Any(points => Miss(points) < 0))
            Why("傾向：強度が高い獲得傾向に合わない選手を減点");
        lens.OnePlayerBudget = Tends(SdProfile.OnePlayerBudget, "1人に予算の大半を使うことを許す") > 0;
        lens.LoansProspects = Tends(SdProfile.LoansProspects, "若手の余剰はレンタル優先") > 0;
        lens.LoanPriority = Rank(SdProfile.LoanMarket, "控えの補強は期限付移籍を先に探す");
        lens.LoanMarket = lens.LoanPriority > 0;
        lens.BuyBacks = Tends(SdProfile.BuyBacks, "若手の売却で買い戻しを広く求める") > 0;
        lens.PaysUpfront = Tends(SdProfile.PaysUpfront, "移籍金は頭金を多くし、後の季に残さない") > 0;
        if (Tends(SdProfile.NoAnalysts, "見立ての幅をデータで補わない") > 0)
        {
            lens.ReadsData = false;
            lens.DataAnalysis = Math.Min(lens.DataAnalysis, 10);
        }
        if (Held(p, SdProfile.Frugal) is > 0 and double frugal)
        {
            lens.Frugal = frugal;
            lens.AcquisitionOpeningDiscount += 0.05 * frugal;
            Why($"傾向：{SdProfile.TendencyName(SdProfile.Frugal)} → 初回対案を上限から{lens.AcquisitionOpeningDiscount:P0}引く");
        }
        Why($"分割払い：予算が足りない時は{lens.InstallmentCount}年の分割" + (lens.Frugal > 0 ? "、後の季に回す額は控えめ" : ""));
        Why("期限付移籍の返事：当方の提示に近い条件は受け、重ければ給与率と月額を下げて対案" + (lens.Negotiating >= 15 ? "（受ける幅は狭め）" : ""));
        Why("若手の売却：伸びしろ、自クラブ育成、来季の計画から買い戻しと次回売却の取り分を判断");
        return lens;
    }

    // A point in the scouts' range, as this DoF reads it.
    internal static double? Estimate(double? lo, double? hi, double trust)
        => lo is double l && hi is double h ? l + (h - l) * trust : lo ?? hi;
}
