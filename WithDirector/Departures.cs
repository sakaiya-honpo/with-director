namespace WithDirector;

// Players on their way out: an offer for them the clubs have agreed (FM's status 契約 / 承認). They no longer count in
// their position, from the agreement on (an accepted keeper still counted as the first choice, so
// no replacement was looked for). Read from FM's transfer activity every time, nothing stored: a deal that falls
// through, or an older save, counts him again by itself.
internal static class Departures
{
    internal sealed record Leaving(long Id, string Name, string To, bool Permanent, long BuyerId = 0, long SellerId = 0);

    internal static Dictionary<long, Leaving> Current { get; private set; } = new();
    const string StateName = "departures";
    static (string Save, string Session, DateTime? Day) s_scope;

    internal static bool MatchesScope((string Save, string Session, DateTime? Day) observed,
        (string Save, string Session, DateTime? Day) current)
        => current.Save != null && current.Session != null && (observed.Save, observed.Session) == (current.Save, current.Session)
            && observed.Day is DateTime day && current.Day is DateTime today && day <= today;

    // a transfer takes him out of every season, a loan out of this one
    internal static bool Gone(long id, int season = 0)
        => MatchesScope(s_scope, Ctx.Scope) && Current.TryGetValue(id, out var leaving) && (leaving.Permanent || season == 0);

    internal static bool GoneByName(string name)
        => MatchesScope(s_scope, Ctx.Scope) && Current.Values.Any(leaving => leaving.Name == name);

    // the first-team players among them (a youth leaving opens no place in the team)
    internal static List<(Leaving Leaving, SquadEval.Player Player)> FirstTeam()
    {
        var rows = new List<(Leaving, SquadEval.Player)>();
        if (!MatchesScope(s_scope, Ctx.Scope) || !SquadEval.Fresh) return rows;
        foreach (var leaving in Current.Values)
            if (SquadEval.Last.FirstOrDefault(player => player.Id == leaving.Id) is { } player) rows.Add((leaving, player));
        return rows;
    }

    // He starts there: the planner's first choice of a place of the group this season; by his role when the planner has no
    // place of it (Bentancur, the best by position at CM but the planner's second DM)
    internal static bool Regular(SquadEval.Player player, string group)
    {
        var places = Planner.Slots.Where(slot => slot.Season == 0 && slot.Players.Count > 0 && OfferGroup(slot.Group) == group).ToList();
        return places.Count > 0 ? places.Any(slot => slot.Players[0] == player.Id) : player.Role == "主力";
    }

    static string OfferGroup(string group) => group == "WB" ? "FB" : group;

    // positions whose regular is leaving with no other regular staying: the list and the offers also take the DoF's
    // 背伸び there, as an empty place is not left waiting for a perfect candidate
    internal static HashSet<string> Urgent()
        => FirstTeam().Where(row => Regular(row.Player, OfferGroup(row.Player.Group))
                && !SquadEval.Hands(OfferGroup(row.Player.Group)).Any(other => other.Role == "主力" || PlayingTimeRoles.IsRegular(other.PlayingTime)))
            .Select(row => OfferGroup(row.Player.Group)).ToHashSet();

    // the weekly wages the leaving first-team players of a position give up (transfers only: a loan's share is not read)
    internal static List<(string Name, double Wage)> Vacated(string group)
        => FirstTeam().Where(row => row.Leaving.Permanent && OfferGroup(row.Player.Group) == OfferGroup(group))
            .Select(row => (row.Leaving.Name, row.Player.WageGbp)).ToList();

    // the players who started and stopped leaving since the last read; null = FM did not answer, what was known stays
    internal static async Task<(List<Leaving> Added, List<Leaving> Dropped)?> Refresh()
    {
        var scope = Ctx.Scope;
        if (scope.Save == null || scope.Day == null || !SquadEval.Fresh) return null;
        var players = SquadEval.Last.Where(player => player.Id > 0).ToList();
        if (players.Select(player => player.Id).Distinct().Count() != players.Count) return null;
        var squad = players.ToDictionary(player => player.Id, player => player.Name);
        var activity = await OfferPolicy.ReadActivityIndex();
        if (activity == null || scope != Ctx.Scope || activity.ContextId != OfferPolicy.TransferActivityId(scope.Session, "1198877028"))
            return null;
        long ourClub = Planner.Id(activity.Club);
        var found = new Dictionary<long, Leaving>();
        foreach (var row in activity.Players)
        {
            if (!squad.TryGetValue(row.Id, out var expectedName)) continue;
            var player = await OfferPolicy.ReadActivityPlayer(activity, row, "Person.Name", "TransferOffers");
            if (scope != Ctx.Scope || player?.GetValueOrDefault("Person.Name") is not string name || expectedName != name) return null;
            var references = OfferPolicy.ActivityOfferReferences(activity, row, player);
            if (references == null) return null;
            foreach (var reference in references)
            {
                var offer = await OfferPolicy.ReadActivityOffer(reference, "Team.Name", "TransferOfferTypeString");
                if (offer == null || scope != Ctx.Scope) return null;
                if (offer.SellerId != ourClub) continue;
                if (offer.Status == null) return null;
                if (offer.Status is not ("契約" or "承認")) continue;
                if (offer.Get("TransferOfferTypeString") is not string kind) return null;
                bool loan = (kind.Contains("期限付") || kind.Contains("レンタル")) && !kind.Contains("義務");
                var leaving = new Leaving(row.Id, name, offer.Get("Team.Name") as string ?? "?", !loan, offer.BuyerId, offer.SellerId);
                found[row.Id] = Prefer(found.GetValueOrDefault(row.Id), leaving);
            }
        }
        if (scope != Ctx.Scope) return null;
        // a restarted app compares with what it last found in this FM session, not with nobody: otherwise every restart
        // took the same player for a new departure and read the whole candidate list again (Will Hughes, 4 times,
        // up to 74 s). Only the comparison uses it; who is leaving is what FM showed just now.
        if (!MatchesScope(s_scope, scope) && RestartState.Get<List<Leaving>>(StateName, maxDays: 400) is { } kept)
        {
            Current = kept.GroupBy(leaving => leaving.Id).ToDictionary(group => group.Key, group => group.First());
            s_scope = scope;
        }
        var before = MatchesScope(s_scope, scope) ? Current : new();
        var added = found.Values.Where(leaving => !before.TryGetValue(leaving.Id, out var old) || old.Permanent != leaving.Permanent).ToList();
        var dropped = before.Values.Where(leaving => !found.ContainsKey(leaving.Id) && squad.ContainsKey(leaving.Id)).ToList();
        Current = found;
        s_scope = scope;
        if (added.Count > 0 || dropped.Count > 0 || RestartState.Taken(StateName) is null) RestartState.Put(StateName, found.Values.ToList());
        return (added, dropped);
    }

    internal static Leaving Prefer(Leaving prior, Leaving incoming)
        => prior == null || incoming.Permanent && !prior.Permanent ? incoming : prior;
}
