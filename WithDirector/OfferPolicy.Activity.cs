using System.Text.RegularExpressions;

namespace WithDirector;

internal static partial class OfferPolicy
{
    const string OutgoingTransferActivity = "human.Club.TransferActivity.TransferActivityPlayerListOut";
    const string AllTransferActivity = "human.Club.TransferActivity.TransferActivityPlayerListAll";

    internal sealed record ActivityPlayer(long Id, string Reference, int Index);
    internal sealed record ActivityIndex(string Path, string Club, long ContextId, long ManagerId,
        IReadOnlyList<ActivityPlayer> Players);
    internal sealed record ActivityOffer(string Reference, long Id, long PlayerId, long BuyerId, long SellerId,
        string Status, bool? RequiresResponse, IReadOnlyDictionary<string, object> Details)
    {
        internal TransferOfferIdentity Identity => new(PlayerId, BuyerId, SellerId, Id);
        internal object Get(string field) => Details.GetValueOrDefault(field);
    }

    internal static long TransferActivityId(string reference, string key)
        => long.TryParse(Regex.Match(reference ?? "", $@"\b{key}:(\d+)(?=,|\]|$)").Groups[1].Value, out long id) ? id : 0;

    // A snapshot is local to one read. FM can replace the reference context on save load.
    internal static async Task<ActivityIndex> ReadActivityIndex(bool outgoing = false)
    {
        string path = outgoing ? OutgoingTransferActivity : AllTransferActivity;
        var (top, _) = await Game.Rpc(new { op = "read", timeout = 3, paths = new[] { "human", "human.Club", path } });
        if (top.FirstOrDefault() is not Dictionary<string, object> data
            || data.GetValueOrDefault("human") is not string manager
            || data.GetValueOrDefault("human.Club") is not string club) return null;
        long contextId = TransferActivityId(manager, "1198877028"), managerId = Planner.Id(manager);
        if (contextId <= 0 || managerId <= 0 || Planner.Id(club) <= 0) return null;

        var players = new List<ActivityPlayer>();
        if (data.GetValueOrDefault(path) is not List<object> entries)
            return outgoing ? new(path, club, contextId, managerId, players) : null;
        for (int i = 0; i < entries.Count; i++)
        {
            if (entries[i] is not string reference || TransferActivityId(reference, "1198877028") != contextId
                || TransferActivityId(reference, "1348825715") is not > 0) return null;
            players.Add(new(TransferActivityId(reference, "1348825715"), reference, i));
        }
        return new(path, club, contextId, managerId, players);
    }

    internal static async Task<Dictionary<string, object>> ReadActivityPlayer(ActivityIndex activity, ActivityPlayer player,
        params string[] fields)
    {
        string entry = $"djpq.activity{Guid.NewGuid():N}";
        var rows = await Game.Probe(fields.Select(field => entry + "." + field).Prepend(entry),
            new() { new() { name = entry, from = activity.Path, index = player.Index } }, 3);
        if (rows.GetValueOrDefault(entry) as string != player.Reference) return null;
        return fields.ToDictionary(field => field, field => rows.GetValueOrDefault(entry + "." + field));
    }

    internal static async Task<IReadOnlyList<string>> ReadActivityOfferReferences(ActivityIndex activity, ActivityPlayer player)
        => ActivityOfferReferences(activity, player, await ReadActivityPlayer(activity, player, "TransferOffers"));

    internal static IReadOnlyList<string> ActivityOfferReferences(ActivityIndex activity, ActivityPlayer player,
        Dictionary<string, object> fields)
    {
        if (fields?.GetValueOrDefault("TransferOffers") is not List<object> refs) return null;
        var offers = new List<string>();
        foreach (var value in refs)
        {
            if (value is not string reference || ActivityOfferId(reference, activity, player.Id) <= 0) return null;
            offers.Add(reference);
        }
        return offers;
    }

    internal static long ActivityOfferId(string reference, ActivityIndex activity, long playerId)
        => TransferActivityId(reference, "1198877028") == activity.ContextId
            && TransferActivityId(reference, "1348620377") == activity.ManagerId
            && TransferActivityId(reference, "1348825715") == playerId
            ? TransferActivityId(reference, "1768842360") : 0;

    internal static async Task<ActivityOffer> ReadActivityOffer(string reference, params string[] extraFields)
    {
        long id = TransferActivityId(reference, "1768842360");
        long playerId = TransferActivityId(reference, "1348825715");
        if (id <= 0 || playerId <= 0 || RefBody(reference) is not string identity) return null;

        const string prefix = "@sdSale.";
        string[] fields = { "BuyingClub", "SellingClub", "TransferOfferStatusString", "OfferRequiresResponse" };
        var data = await ReadOffer(identity, fields.Concat(extraFields).ToArray());
        if (data.GetValueOrDefault(prefix + "BuyingClub") is not string buyingClub
            || Planner.Id(buyingClub) is not > 0) return null;
        var details = data.Where(pair => pair.Key.StartsWith(prefix, StringComparison.Ordinal))
            .ToDictionary(pair => pair.Key[prefix.Length..], pair => pair.Value);
        return new(reference, id, playerId, Planner.Id(buyingClub), Planner.Id(details.GetValueOrDefault("SellingClub") as string),
            details.GetValueOrDefault("TransferOfferStatusString") as string, details.GetValueOrDefault("OfferRequiresResponse") as bool?, details);
    }

    // Only a readable player/offer list can confirm absence. An empty top-level list may be filtered.
    internal static async Task<bool> OfferAbsentFromActivity(long playerId, long offerId, long contextId, long managerId,
        bool allowMissingPlayer = false)
    {
        var activity = await ReadActivityIndex();
        if (activity == null || activity.ContextId != contextId || activity.ManagerId != managerId) return false;
        return (await FindActivityOffer(activity, new(playerId, 0, 0, offerId), allowMissingPlayer)).Absent;
    }

    internal static async Task<(string Reference, bool Absent)> FindActivityOffer(ActivityIndex activity,
        TransferOfferIdentity identity, bool allowMissingPlayer = false)
    {
        if (identity.PlayerId <= 0 || identity.OfferId <= 0) return default;
        var players = activity.Players.Where(player => player.Id == identity.PlayerId).ToList();
        if (players.Count == 0) return (null, allowMissingPlayer && activity.Players.Count > 0);

        var matches = new HashSet<string>();
        foreach (var player in players)
        {
            var offers = await ReadActivityOfferReferences(activity, player);
            if (offers == null) return default;
            foreach (var reference in offers)
                if (ActivityOfferId(reference, activity, player.Id) == identity.OfferId) matches.Add(reference);
        }
        return matches.Count == 1 ? (matches.Single(), false) : (null, matches.Count == 0);
    }
}
