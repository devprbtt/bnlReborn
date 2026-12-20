using BNLReloadedServer.Database;
using SQLite;

namespace BNLReloadedServer.ServerTypes;

[Table("QueueSkipProtection")]
public sealed class QueueSkip
{
    [PrimaryKey] public uint PlayerId { get; set; }
    public long SkippedAt { get; set; }
}

public readonly record struct QueuePriority(int Reputation, long? SkippedAt);

// The row itself is the flag. Repeated skips cannot reset the original priority.
public sealed class QueuePriorityStore(SQLiteAsyncConnection db)
{
    public Dictionary<uint, QueuePriority> Snapshot(IEnumerable<uint> players, bool useReputation)
    {
        var ids = players.Distinct().ToArray();
        var result = new Dictionary<uint, QueuePriority>();
        db.RunInTransactionAsync(connection =>
        {
            foreach (var id in ids)
                result[id] = new(useReputation ? Reputation.Read(connection, id).Score : 0,
                    connection.Find<QueueSkip>(id)?.SkippedAt);
        }).GetAwaiter().GetResult();
        return result;
    }

    public void Skipped(IEnumerable<uint> ids)
    {
        var skipped = ids.Distinct().ToArray();
        if (skipped.Length == 0) return;
        var now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        db.RunInTransactionAsync(connection =>
        {
            foreach (var id in skipped)
                connection.Execute("INSERT OR IGNORE INTO QueueSkipProtection (PlayerId, SkippedAt) VALUES (?, ?)", id, now);
        }).GetAwaiter().GetResult();
    }

    public Task PlayedAsync(IEnumerable<uint> ids)
    {
        var players = ids.Distinct().ToArray();
        if (players.Length == 0) return Task.CompletedTask;
        return db.RunInTransactionAsync(connection =>
        {
            foreach (var id in players) connection.Delete<QueueSkip>(id);
        });
    }
}

public static class ReputationQueue
{
    public static List<List<PlayerQueueData>>? Select(IReadOnlyList<PlayerQueueData> pool,
        int size, IReadOnlyDictionary<uint, QueuePriority> priority, double squadBoost)
    {
        if (size is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(size));
        var byAge = pool.OrderBy(p => p.JoinTime).ThenBy(p => p.PlayerId).ToArray();
        var groups = byAge.GroupBy(p => (p.SquadId, Solo: p.SquadId == null ? p.PlayerId : 0u))
            .Select(g => g.ToArray()).ToArray();

        // Retain the best feasible roster for each pair of occupied team sizes.
        // At most 36 states, even for a very large queue. Squads are indivisible.
        var states = new Dictionary<(int A,int B), List<PlayerQueueData>> { [(0,0)] = [] };
        foreach (var group in groups)
        {
            foreach (var (slots, current) in states.ToArray())
            {
                int n = group.Length;
                if (slots.A+n > size && slots.B+n > size) continue;
                List<PlayerQueueData> next = [..current, ..group];
                void Offer(int a, int b)
                {
                    if (a > size || b > size) return;
                    if (!states.TryGetValue((a,b), out var other) || Better(next, other))
                        states[(a,b)] = next;
                }
                Offer(slots.A+n, slots.B);
                Offer(slots.A, slots.B+n);
            }
        }
        if (!states.TryGetValue((size,size), out var roster)) return null;

        // Once seats are fixed, skill only decides which side each squad plays on.
        var selected = groups.Where(g => roster.Contains(g[0])).ToArray();
        List<List<PlayerQueueData>>? best = null;
        double gap = double.PositiveInfinity;
        for (int mask=1; mask < (1<<selected.Length); mask+=2)
        {
            List<PlayerQueueData> a=[], b=[];
            double balance=0;
            for (int j=0;j<selected.Length;j++)
            {
                var members=selected[j];
                bool first=(mask & (1<<j))!=0;
                (first ? a : b).AddRange(members);
                balance+=(first ? 1 : -1)*members.Sum(p=>p.Rating.Mean)*(members[0].SquadId.HasValue ? squadBoost : 1);
            }
            if (a.Count != size || Math.Abs(balance)>=gap) continue;
            gap=Math.Abs(balance);
            best=[a,b];
        }
        return best;

        bool Better(List<PlayerQueueData> candidate, List<PlayerQueueData> other)
        {
            long[] Protected(List<PlayerQueueData> team) => team.Select(p=>priority[p.PlayerId].SkippedAt)
                .OfType<long>().Order().ToArray();
            var left=Protected(candidate);
            var right=Protected(other);
            if (left.Length!=right.Length) return left.Length>right.Length;
            for (int i=0;i<left.Length;i++)
                if (left[i]!=right[i]) return left[i]<right[i];
            int score= candidate.Sum(p=>priority[p.PlayerId].Reputation)-other.Sum(p=>priority[p.PlayerId].Reputation);
            if (score!=0) return score>0;
            foreach (var p in candidate.Except(other).Concat(other.Except(candidate)).OrderBy(p=>p.JoinTime).ThenBy(p=>p.PlayerId))
                return candidate.Contains(p);
            return false;
        }
    }
}
