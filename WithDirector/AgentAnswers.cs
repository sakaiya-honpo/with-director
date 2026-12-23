using System.Text.Json;

namespace WithDirector;

// The agents' answers the candidate list has read, kept per save. An agent is asked once a transfer window,
// a candidate for a position in need on the retry interval (AgentInquiries), so his answer does not change until the app asks again: it is read from FM once and then
// taken from here.
internal static class AgentAnswers
{
    const string FileName = "agent-answers.json";

    // Advice null: FM holds no answer for him (no agent, or a question that got none); Issue says which
    internal sealed record Kept(DateTime On, ContractRenewals.AgentAdvice Advice, string Issue = null);

    internal static Dictionary<long, Kept> Load(string save)
    {
        try
        {
            var path = SaveFiles.For(save, FileName);
            return File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<long, Kept>>(File.ReadAllText(path), Game.Json) ?? new() : new();
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("代理人の回答の保存分：", error);
            return new();
        }
    }

    internal static void Store(string save, Dictionary<long, Kept> answers)
    {
        try { SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(answers, Game.Json)); }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("代理人の回答の保存分：", error);
        }
    }

    // Whether a kept answer still stands for a player the SD pursues: nothing would be sent to his agent today.
    // A later transfer window, a follow-up still owed, or a date after today (a reloaded game) go back to FM.
    // since: AgentInquiries.Season.Since; null while no window is near, when nothing is sent
    internal static bool Current(string save, long player, Kept kept, DateTime today, DateTime? since, int? again = null)
    {
        if (kept == null || kept.On.Date > today.Date || !AgentInquiries.TryGet(save, player, today, out var sent)) return false;
        if (since == null) return true;
        if (kept.Advice is not { } advice) return !AgentInquiries.Due(kept.On, since) && !AgentInquiries.ReaskDue(kept.On, today, again);
        DateTime? asked = sent?.Asked > advice.AnsweredOn || advice.AnsweredOn == null ? sent?.Asked : advice.AnsweredOn;
        if (AgentInquiries.Due(asked, since) || AgentInquiries.ReaskDue(asked, today, again)) return false;
        return advice.PlayingTime != null || advice.Refuses || advice.Detailed || sent?.FollowedUp != null;
    }
}
