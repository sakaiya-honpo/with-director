using System.Text.Json;

namespace WithDirector;

// One inquiry per player per transfer window.
// A player with a club is asked only while a window is open or shortly before the next one.
// Outside that, and while the window cannot be read,
// FM's answer is reused and nothing is sent. What cannot wait for a window (a renewal, a player without a club, talks
// already open, the user's own button) may be asked on any day the first time, then once per window opened since.
// FM's report carries the date of an answer; this per-save record covers a question whose answer could not be read,
// and the one follow-up for the demands the first answer left out. FM offers that follow-up only straight after the
// answer: missed there, the first question is put once more in the window, and the follow-up with it.
internal static class AgentInquiries
{
    const string FileName = "agent-inquiries.json";
    static readonly object Gate = new();

    // Again: the day the first question was put a second time, because what he left out could no longer be asked
    internal sealed record Sent(DateTime Asked, DateTime? FollowedUp = null, DateTime? Again = null);

    // the longest run-up any DoF takes (SdJudgement.InquiryLeadDays): a question asked this close before a window
    // counts as that window's, however the lead is read later
    internal const int LongestLeadDays = 42;

    // Since: a question asked on or after this day already covers the window
    internal sealed record Season(DateTime Since, DateTime WindowStart, bool Open);

    // The window this day's questions belong to: the open one, or the next one within the DoF's run-up.
    // Null: too early for the next window, or the window cannot be read.
    internal static async Task<Season> SeasonFor(DateTime day)
    {
        if (await ClubContext.WindowFor(day) is not { } window || day.Date > window.End) return null;
        bool open = day.Date >= window.Start;
        return open || (window.Start - day.Date).Days <= SdJudgement.Current.InquiryLeadDays
            ? new(window.Start.AddDays(-LongestLeadDays), window.Start, open) : null;
    }

    // A fee offer for a player with a club goes out only in a window or its last half month before it
    // (Maza was agreed).
    internal const int OfferLeadDays = 15;

    // null: offers may go out today; otherwise why not (for the log)
    internal static async Task<string> OfferBlock(DateTime day)
    {
        if (await ClubContext.WindowFor(day) is not { } window || day.Date > window.End)
            return "移籍期間を読めない間はオファーを出さない";
        var from = OfferFrom(window.Start);
        if (day.Date >= from) return null;
        return $"次の移籍期間（{window.Start:yyyy/M/d}〜）に向けて{from:M/d}からオファーを出す";
    }

    // the summer window's offers start on 1 June, the others half a month before
    static DateTime OfferFrom(DateTime windowStart)
        => windowStart.Month is 6 or 7 ? new DateTime(windowStart.Year, 6, 1) is var june && june < windowStart ? june : windowStart
            : windowStart.AddDays(-OfferLeadDays);

    // for the log, when nothing is asked
    internal static async Task<string> WhyNotNow(DateTime day)
        => await ClubContext.WindowFor(day) is { } window && window.Start > day.Date
            ? $"次の移籍期間（{window.Start:yyyy/M/d}〜）の{SdJudgement.Current.InquiryLeadDays}日前から照会する" : "移籍期間を読めない間は照会しない";

    // asked again only for a window the last question does not cover
    internal static bool Due(DateTime? lastAsked, DateTime? since)
        => since is DateTime start && (lastAsked == null || lastAsked.Value.Date < start.Date);

    // a candidate for a position in need does not wait for the next window: asked again after this many days
    // (the interval the renewals use; the manager's own button: whoever was not asked today). Null: no such question.
    internal static bool ReaskDue(DateTime? lastAsked, DateTime today, int? days)
        => days is int wait && (lastAsked == null || (today.Date - lastAsked.Value.Date).TotalDays >= wait);

    static Dictionary<long, Sent> Load(string save)
    {
        var path = SaveFiles.For(save, FileName);
        return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<long, Sent>>(File.ReadAllText(path)) ?? new() : new();
    }

    // False when the record cannot be read: nothing is sent then, as it could not be told apart from a first question.
    // A date after today belongs to a game that was reloaded since.
    internal static bool TryGet(string save, long player, DateTime today, out Sent sent)
    {
        sent = null;
        try
        {
            lock (Gate)
                if (Load(save).GetValueOrDefault(player) is { } row && row.Asked <= today.Date)
                    sent = row.FollowedUp > today.Date ? row with { FollowedUp = null } : row;
            return true;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("代理人照会の記録：", error);
            return false;
        }
    }

    // null removes the player's record (the question did not go out).
    internal static bool Set(string save, long player, Sent sent)
    {
        try
        {
            lock (Gate)
            {
                var all = Load(save);
                if (sent == null) all.Remove(player);
                else all[player] = sent;
                SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(all, Game.Json));
            }
            return true;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("代理人照会の記録：", error);
            return false;
        }
    }
}
