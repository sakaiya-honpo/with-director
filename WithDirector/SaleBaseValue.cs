using System.Text.Json;

namespace WithDirector;

// The SD's price a sale is measured against (SaleValuation), fixed for the transfer window at the first offer for the
// player. FM's transfer value moves toward the bids a player
// gets (Kudus, Tottenham: £5,748万 at Liverpool's bid, £7,141万 after Man City's second) and the manager can change
// it, so it is not what is kept. Kept per save, for the window it was noted in;
// the file is new with the SD's price, so values kept from FM before are not read.
internal static class SaleBaseValue
{
    const string FileName = "sale-sd-values.json";

    internal sealed record Base(double Value, DateTime Noted, DateTime WindowStart, DateTime WindowEnd);

    static (string Save, Dictionary<long, Base> Rows) s_cache;

    static Dictionary<long, Base> Rows(string save)
    {
        if (s_cache.Save == save && s_cache.Rows != null) return s_cache.Rows;
        try
        {
            var path = SaveFiles.For(save, FileName);
            var rows = File.Exists(path) ? JsonSerializer.Deserialize<Dictionary<long, Base>>(File.ReadAllText(path)) ?? new() : new();
            s_cache = (save, rows);
            return rows;
        }
        catch (Exception error) when (error is JsonException or IOException or UnauthorizedAccessException)
        {
            Log.Error("売却の基準価値の記録：", error);
            return null;
        }
    }

    static Base Current(long id)
        => Ctx.SaveKey is string save && Ctx.CurrentGameDay is DateTime day && Rows(save)?.GetValueOrDefault(id) is { } row
            && row.Noted <= day && day <= row.WindowEnd ? row : null;

    // the SD's price kept for this window, if one is
    internal static double? Of(SquadEval.Player player)
        => player != null && Current(player.Id) is { Value: > 0 } row ? row.Value : null;

    // at an offer for the player: the SD's price as it stands now, unless one is already kept for this window
    internal static async Task Note(SquadEval.Player player)
    {
        if (player == null || player.Id <= 0 || Ctx.SaveKey is not string save || Ctx.CurrentGameDay is not DateTime day || Current(player.Id) != null) return;
        if (await ClubContext.WindowFor(day) is not { } window || day < window.Start || day > window.End) return;
        if (Ctx.SaveKey != save || Rows(save) is not { } rows) return;
        if (SaleValuation.For(player) is not { Value: > 0 } estimate || !double.IsFinite(estimate.Value)) return;
        rows[player.Id] = new(estimate.Value, day, window.Start, window.End);
        // windows past are dropped
        foreach (var old in rows.Where(pair => pair.Value.WindowEnd < day).Select(pair => pair.Key).ToList()) rows.Remove(old);
        try
        {
            SaveFiles.WriteText(SaveFiles.For(save, FileName), JsonSerializer.Serialize(rows, Game.Json));
            Log.Add($"SD評価額を固定：{player.Name}：£{estimate.Value:N0}（{window.End:yyyy/M/d}の移籍期間終了まで）");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            Log.Error("売却の基準価値の記録：", error);
        }
    }
}
