namespace WithDirector;

// Which Japanese text is meant where English has one word for several, and the words FM's language file does not hold.
internal static class FmTextHints
{
    internal const string Skip = "(skip)", Place = "(place)", Language = "(language)", People = "(people)";

    static readonly HashSet<string> Names = new(StringComparer.Ordinal)
    {
        "Name", "ShortName", "Surname", "FirstName", "LastName", "FullName", "Nickname", "選手", "所属", "クラブ", "担当スカウト", "名前", "club",
    };

    // by the field the text came in
    static readonly Dictionary<string, Dictionary<string, string>> ByField = new(StringComparer.Ordinal)
    {
        ["name"] = new() { ["Listed"] = "可", ["Unattached"] = "未契約", ["Expired"] = "契約満了" }, // the choices of a focus condition
        ["MoraleString"] = new()
        {
            ["Superb"] = "最高", ["Perfect"] = "最高", ["Excellent"] = "きわめて高い", ["Exceptional"] = "最高", ["Extremely Good"] = "非常に高い",
            ["Very Good"] = "非常に高い", ["Really Good"] = "十分高い", ["Good"] = "高い", ["Quite Good"] = "概ね高い", ["Fairly Good"] = "概ね高い",
            ["Fairly Okay"] = "まずまず", ["Okay"] = "まずまず", ["OK"] = "まずまず", ["Fair"] = "普通", ["Average"] = "普通",
            ["Poor"] = "低い", ["Quite Poor"] = "低い", ["Fairly Poor"] = "低い", ["Really Poor"] = "非常に低い", ["Very Poor"] = "非常に低い",
            ["Extremely Poor"] = "非常に低い", ["Abysmal"] = "最悪", ["Terrible"] = "最悪", ["Awful"] = "最悪",
        },
    };

    // several names in one text: "A, B and C"
    static readonly HashSet<string> Several = new(StringComparer.Ordinal)
    {
        "RecruitmentFocusAreasListString", "RecruitmentFocusScoutsListString", "担当スカウト", "地域",
    };

    // anywhere
    static readonly Dictionary<string, string> Always = new(StringComparer.Ordinal)
    {
        ["Accept"] = "承諾", ["Reject"] = "拒否", ["Withdraw"] = "撤回", ["Continue"] = "次へ", ["Not Interested"] = "興味なし",
        ["Professional"] = "プロフェッショナル", ["Accept Offer"] = "オファーを承諾", ["Reject Offer"] = "オファーを拒否",
        ["Star Player"] = "スター選手", ["Yearly"] = "毎年", ["Continental"] = "大陸大会", ["Cup Competitions"] = "カップ戦",
        ["Goals"] = "得点", ["Control"] = "自ら操作", ["Negotiating"] = "交渉", ["Top"] = "最優先", ["Priority"] = "優先度",
        ["Loan Listed"] = "期限付移籍リストに掲載", ["Loan listed"] = "期限付移籍リストに掲載", ["Contract Expiring"] = "契約満了",
    };

    internal static string Of(string key)
    {
        if (key == null) return "";
        string field = key[(key.LastIndexOf('.') + 1)..];
        if (field == "Name" && (key.EndsWith("Nation.Name", StringComparison.Ordinal) || key.EndsWith("n.Name", StringComparison.Ordinal)
            || key.EndsWith(".f.Name", StringComparison.Ordinal))) return Place;
        if (field is "SpokenLanguages" or "LanguagesSpokenList") return Language;
        if (Several.Contains(field)) return People;
        return Names.Contains(field) ? Skip : ByField.ContainsKey(field) ? field : "";
    }

    internal static string Choose(string english, List<string> japanese, string hint)
        => ByField.TryGetValue(hint, out var field) && field.TryGetValue(english, out var meant) ? meant
            : Always.TryGetValue(english, out var usual) && japanese.Contains(usual) ? usual : japanese[0];

    // the people of a country: FM writes the country for them in Japanese
    static readonly Dictionary<string, string> Demonyms = Pairs(@"
Albanian=Albania;Algerian=Algeria;American=United States;Angolan=Angola;Argentinian=Argentina;Argentine=Argentina;Armenian=Armenia;Australian=Australia;
Austrian=Austria;Azerbaijani=Azerbaijan;Bahraini=Bahrain;Belarusian=Belarus;Belgian=Belgium;Beninese=Benin;Bolivian=Bolivia;Bosnian=Bosnia and Herzegovina;
Brazilian=Brazil;British=United Kingdom;Bulgarian=Bulgaria;Burkinabé=Burkina Faso;Burundian=Burundi;Cameroonian=Cameroon;Canadian=Canada;Cape Verdean=Cape Verde;
Central African=Central African Republic;Chadian=Chad;Chilean=Chile;Chinese=China PR;Colombian=Colombia;Comoran=Comoros;Congolese=Congo;Costa Rican=Costa Rica;
Croatian=Croatia;Cuban=Cuba;Curaçaoan=Curaçao;Cypriot=Cyprus;Czech=Czechia;Danish=Denmark;Dominican=Dominican Republic;Dutch=Netherlands;Ecuadorian=Ecuador;
Egyptian=Egypt;English=England;Estonian=Estonia;Ethiopian=Ethiopia;Faroese=Faroe Islands;Finnish=Finland;French=France;Gabonese=Gabon;Gambian=The Gambia;
Georgian=Georgia;German=Germany;Ghanaian=Ghana;Greek=Greece;Guatemalan=Guatemala;Guinean=Guinea;Bissau-Guinean=Guinea-Bissau;Haitian=Haiti;Honduran=Honduras;
Hungarian=Hungary;Icelandic=Iceland;Indian=India;Indonesian=Indonesia;Iranian=Iran;Iraqi=Iraq;Irish=Republic of Ireland;Israeli=Israel;Italian=Italy;
Ivorian=Ivory Coast;Jamaican=Jamaica;Japanese=Japan;Jordanian=Jordan;Kazakh=Kazakhstan;Kenyan=Kenya;Korean=South Korea;South Korean=South Korea;Kosovan=Kosovo;
Kosovar=Kosovo;Latvian=Latvia;Lebanese=Lebanon;Liberian=Liberia;Libyan=Libya;Lithuanian=Lithuania;Luxembourgish=Luxembourg;Luxembourger=Luxembourg;
Macedonian=North Macedonia;North Macedonian=North Macedonia;Malagasy=Madagascar;Malaysian=Malaysia;Malian=Mali;Maltese=Malta;Mauritanian=Mauritania;Mexican=Mexico;
Moldovan=Moldova;Montenegrin=Montenegro;Moroccan=Morocco;Mozambican=Mozambique;New Zealander=New Zealand;Nigerian=Nigeria;Nigerien=Niger;
Northern Irish=Northern Ireland;Norwegian=Norway;Panamanian=Panama;Paraguayan=Paraguay;Peruvian=Peru;Polish=Poland;Portuguese=Portugal;Qatari=Qatar;
Romanian=Romania;Russian=Russia;Rwandan=Rwanda;Saudi=Saudi Arabia;Saudi Arabian=Saudi Arabia;Scottish=Scotland;Senegalese=Senegal;Serbian=Serbia;
Sierra Leonean=Sierra Leone;Slovak=Slovakia;Slovakian=Slovakia;Slovenian=Slovenia;South African=South Africa;Spanish=Spain;Surinamese=Suriname;Swedish=Sweden;
Swiss=Switzerland;Syrian=Syria;Tanzanian=Tanzania;Thai=Thailand;Togolese=Togo;Trinidadian=Trinidad and Tobago;Tunisian=Tunisia;Turkish=Türkiye;Ugandan=Uganda;
Ukrainian=Ukraine;Uruguayan=Uruguay;Uzbek=Uzbekistan;Uzbekistani=Uzbekistan;Venezuelan=Venezuela;Vietnamese=Vietnam;Welsh=Wales;Zambian=Zambia;Zimbabwean=Zimbabwe");

    // countries the language file has no text of their own for
    static readonly Dictionary<string, string> Others = Pairs(@"
Algeria=アルジェリア;Benin=ベナン;United Kingdom=イギリス;Burundi=ブルンジ;Cameroon=カメルーン;Cape Verde=カーボベルデ;Central African Republic=中央アフリカ共和国;
Chad=チャド;China PR=中国;China=中国;Congo=コンゴ共和国;DR Congo=コンゴ民主共和国;Costa Rica=コスタリカ;Cuba=キューバ;Curaçao=キュラソー;Dominican Republic=ドミニカ共和国;
Ethiopia=エチオピア;The Gambia=ガンビア;Guinea=ギニア;Guinea-Bissau=ギニアビサウ;Haiti=ハイチ;Republic of Ireland=アイルランド;Ireland=アイルランド;Liberia=リベリア;
Madagascar=マダガスカル;Niger=ニジェール;Rwanda=ルワンダ;Sierra Leone=シエラレオネ;Suriname=スリナム;Trinidad and Tobago=トリニダード・トバゴ;Uganda=ウガンダ;
Central African Rep.=中央アフリカ共和国;Trinidad & Tobago=トリニダード・トバゴ");

    // competitions under the names the app knows them by
    static readonly Dictionary<string, string> Competitions = Pairs(@"
Champions League=UEFA Champions League;Europa League=UEFA Europa League;Conference League=UEFA Conference League;Under 19s=U-19;Under 20s=U-20;Under 21s=U-21");
    internal static string Competition(string name) => Competitions.GetValueOrDefault(name);

    internal static string Missing(string country) => Others.GetValueOrDefault(country);

    static Dictionary<string, string> Pairs(string list)
        => list.Split(new[] { ';', '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries).Select(pair => pair.Split('='))
            .ToDictionary(pair => pair[0].Trim(), pair => pair[1].Trim(), StringComparer.Ordinal);

    internal static string Country(string people) => Demonyms.GetValueOrDefault(people);
    internal static IEnumerable<string> Countries => Demonyms.Values.Distinct();
}
