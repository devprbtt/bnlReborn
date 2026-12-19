using SQLite;

namespace BNLReloadedServer.Database;

// Persist the original floor and the last charged day independently of match history.
[Table("MmrDecay")]
public sealed class MmrDecay
{
    [PrimaryKey] public string Id { get; set; } = "";
    public long LastMatch { get; set; }
    public long Through { get; set; }
    public int FloorPoints { get; set; }
    public double StartMean { get; set; }
    public double LastMean { get; set; }

    public const long Day = 86400000L;
    public const int DailyPoints = 25;
    private const int GraceDays = 14;

    private sealed class Activity
    {
        public uint PlayerId { get; set; }
        public long LastMatch { get; set; }
    }

    // Caller holds the master lock and SQLite transaction. An already inactive account
    // loses only one increment on adoption. Subsequent missed days catch up on restart.
    public static HashSet<uint> Apply(SQLiteConnection db, long now)
    {
        HashSet<uint> changed = [];
        var cutoff = now - GraceDays * Day;
        var general = db.Query<Activity>(
            "SELECT PlayerId, MAX(EndedAt) AS LastMatch FROM MmrSettlements " +
            "WHERE Reason IN ('outcome','abandonment') GROUP BY PlayerId HAVING MAX(EndedAt) <= ?", cutoff);
        foreach (var activity in general)
        {
            var id = activity.PlayerId;
            if (MmrQueueGuard.Blocked(id, now)) continue;
            var row = db.Find<PlayerRecord>(id);
            if (row == null) continue;
            var mean = Reduce(db, $"general/{id}", activity.LastMatch, now, row.RatingMean);
            if (mean == row.RatingMean) continue;
            db.Execute("UPDATE Users SET rating_mean=? WHERE id=?", mean, id);
            changed.Add(id);
        }

        var season = LeagueSeasons.Current(db);
        if (season == null || now >= season.EndsAt) return changed;
        string seasonId = season.Id;
        foreach (var row in db.Table<LeagueStandingRecord>()
            .Where(s => s.SeasonId == seasonId && s.Games > 0 && s.UpdatedAt <= cutoff).ToList())
        {
            var id = (uint)row.PlayerId;
            if (MmrQueueGuard.Blocked(id, now)) continue;
            var mean = Reduce(db, $"ranked/{seasonId}/{id}", row.UpdatedAt, now, row.Mean);
            if (mean == row.Mean) continue;
            row.Mean = mean;
            db.Update(row);
            changed.Add(id);
        }
        return changed;
    }

    private static double Reduce(SQLiteConnection db, string id, long last, long now, double mean)
    {
        int points = LeagueRules.Points(mean);
        int floor = Math.Min(4000, points / 1000 * 1000);
        if (last <= 0 || points <= 1000 || points == floor) return mean;
        var state = db.Find<MmrDecay>(id);
        if (state == null || state.LastMatch != last || state.LastMean != mean)
        {
            state = new MmrDecay { Id = id, LastMatch = last, Through = now - Day,
                StartMean = mean, FloorPoints = floor };
        }
        long days = (now - state.Through) / Day;
        if (days <= 0) return mean;
        state.LastMean = Math.Max(state.FloorPoints / 100d, mean - days * DailyPoints / 100d);
        state.Through += days * Day;
        db.InsertOrReplace(state);
        return state.LastMean;
    }
}
