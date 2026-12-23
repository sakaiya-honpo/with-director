namespace WithDirector;

// Veteran squad players.
// Around 30 (the DoF's resale age) a player who is not a
// starter has no resale value, but one of good character is kept on short contracts instead of sold. The best
// characters first, as many as the DoF's 人材管理 allows.
internal static partial class SquadEval
{
    internal static bool VeteranAge(int age) => age > 0 && age >= SdJudgement.Current.ResaleAge;

    static bool VeteranCandidate(Player player) => player.Id > 0 && VeteranAge(player.Age) && player.Role != "主力"
        && CharacterFit.VeteranCharacter(player.Personality)
        && !player.ClubListed && !player.WantsOut && Settings.Current.SaleStance(player.Id) != StanceSell;

    static void MarkVeterans(List<Player> squad)
    {
        foreach (var player in squad) player.Veteran = false;
        foreach (var player in squad.Where(VeteranCandidate)
                     .OrderByDescending(player => CharacterFit.WordPoints(player.Personality))
                     .ThenByDescending(player => player.Level)
                     .Take(SdJudgement.Current.VeteranSlots))
            player.Veteran = true;
    }

    // a place left for a veteran signing
    internal static bool VeteranPlaceOpen => Last.Count(player => player.Veteran) < SdJudgement.Current.VeteranSlots;

    internal static string VeteranWhy(Player player) => $"ベテランのスカッドプレイヤー（性格「{player.Personality}」）";
}
