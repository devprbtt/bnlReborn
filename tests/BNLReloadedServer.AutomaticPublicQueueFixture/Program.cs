using BNLReloadedServer.Database;
using Moserware.Skills;
using SQLite;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using System.Text.Json;

var checks = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception(name);
    checks++;
    Console.WriteLine("PASS " + name);
}

var now = new DateTimeOffset(2026, 9, 22, 12, 0, 0, TimeSpan.Zero);
var future = now.AddSeconds(10);
var past = now.AddSeconds(-1);

Check(AutomaticPublicQueuePolicy.Decide(7, null, now) == AutomaticPublicQueueAction.Wait,
    "seven players continue waiting without a grace timer");
Check(AutomaticPublicQueuePolicy.Decide(8, null, now) == AutomaticPublicQueueAction.StartGracePeriod,
    "eight players start the grace period");
Check(AutomaticPublicQueuePolicy.Decide(9, future, now) == AutomaticPublicQueueAction.Wait,
    "nine players wait while the grace period remains");
Check(AutomaticPublicQueuePolicy.Decide(10, future, now) == AutomaticPublicQueueAction.StartLargeCasual,
    "ten players start 5v5 Casual before grace expiry");
Check(AutomaticPublicQueuePolicy.Decide(8, past, now) == AutomaticPublicQueueAction.StartCasual,
    "eight players start Casual after grace expiry");
Check(AutomaticPublicQueuePolicy.Decide(9, past, now) == AutomaticPublicQueueAction.StartCasual,
    "nine players start an eight-player Casual match after grace expiry");
Check(AutomaticPublicQueuePolicy.Decide(7, future, now) == AutomaticPublicQueueAction.ResetGracePeriod,
    "dropping below eight resets the grace period");
Check(AutomaticPublicQueuePolicy.ReadGracePeriodSeconds(null) == 30 &&
      AutomaticPublicQueuePolicy.ReadGracePeriodSeconds("45") == 45 &&
      AutomaticPublicQueuePolicy.ReadGracePeriodSeconds("0") == 30 &&
      AutomaticPublicQueuePolicy.ReadGracePeriodSeconds("invalid") == 30,
    "grace configuration accepts 1-300 seconds and otherwise uses 30 seconds");
Check(AutomaticPublicQueuePolicy.IsPublicMode(new CardGameMode { Ranking = GameRankingType.Friendly }) &&
      AutomaticPublicQueuePolicy.IsPublicMode(new CardGameMode { Ranking = GameRankingType.Ranked }) &&
      !AutomaticPublicQueuePolicy.IsPublicMode(new CardGameMode { Ranking = GameRankingType.None }),
    "Casual and Ranked are the shared public queue modes");
var queuePlayerJson = JsonSerializer.Serialize(
    new QueuedPlayerSnapshot(1, "Player", 123, false, "RANKED"), JsonHelper.DefaultSerializerSettings);
Check(JsonDocument.Parse(queuePlayerJson).RootElement.GetProperty("mode").GetString() == "RANKED",
    "queue snapshot exposes each player's selected entry mode");
Check(MatchmakerBalanceSafety.IsCompleteCandidate([1, 1, 2, 2, 2], 8),
    "complete squad candidate is accepted for balancing");
Check(!MatchmakerBalanceSafety.IsCompleteCandidate([1, 2, 2, 2, 2], 10),
    "incomplete nine-player candidate is rejected before partition repair");
Check(MatchmakerBalanceSafety.MoveReducesImbalance(6, 4, 1) &&
      !MatchmakerBalanceSafety.MoveReducesImbalance(5, 4, 1),
    "partition repair only makes moves that reduce the team-size difference");

var path = Path.Combine(Path.GetTempPath(), $"queue-rep-{Guid.NewGuid()}.db");
var db = new SQLiteAsyncConnection(path);
try
{
    await db.RunInTransactionAsync(Reputation.CreateTables);
    await db.CreateTableAsync<QueueSkip>();
    var store = new QueuePriorityStore(db);
    var pool = Enumerable.Range(1,11).Select(i=>new PlayerQueueData((uint)i, Guid.NewGuid(),
        new Rating(i,3), now.AddSeconds(i), null, new Key("game_mode_friendly"))).ToList();
    List<List<PlayerQueueData>>? Pick(List<PlayerQueueData> players, int size=5) =>
        ReputationQueue.Select(players, size, store.Snapshot(players.Select(p=>p.PlayerId), size==5), 1.07);
    uint[] Seats(List<PlayerQueueData> players, int size=5) =>
        Pick(players,size)!.SelectMany(t=>t).Select(p=>p.PlayerId).Order().ToArray();
    Check(Seats(pool).SequenceEqual(pool.Take(10).Select(p=>p.PlayerId)), "equal REP honours queue order");
    await db.InsertAsync(new ReputationEvent { Id="a", PlayerId=1, ScoreAfter=15, EndedAt=1 });
    var first = Seats(pool);
    Check(!first.Contains(1u) && first.Contains(11u), "eleventh player can displace the first on reputation");
    Check(Seats(pool).SequenceEqual(first), "preview and cancelled confirmation do not mark a skip");
    Check(Seats(pool.Take(10).ToList()).Contains(1u), "exactly ten admit everyone");
    store.Skipped([1]);
    var original=store.Snapshot([1],true)[1].SkippedAt;
    await db.CloseAsync();
    db = new SQLiteAsyncConnection(path);
    store = new QueuePriorityStore(db);
    store.Skipped([1]);
    Check(original!=null && original==store.Snapshot([1],true)[1].SkippedAt,"skip survives restart without stacking");
    pool[0]=pool[0] with { JoinTime=now.AddHours(1), PlayerGuid=Guid.NewGuid() };
    Check(Seats(pool).Contains(1u) && !Seats(pool).Contains(11u), "skip beats REP and queue age after rejoin");
    Check(Seats(pool.Take(9).ToList(),4).Contains(1u),"4v4 follow-up honours protection");
    await store.PlayedAsync([2,3]);
    Check(Seats(pool).Contains(1u), "other players loading cannot spend the flag");
    await store.PlayedAsync([1]);
    Check(!Seats(pool).Contains(1u),"playing consumes protection and allows another skip");
    store.Skipped([1,11]);
    Check(Seats(pool).Contains(1u) && Seats(pool).Contains(11u),"several protected players can play together");
    var squads = pool.Select(p=>p with {SquadId = p.PlayerId switch {<=3=>1ul, <=6=>2ul, <=8=>3ul, <=10=>4ul, _=>null}}).ToList();
    var teams=Pick(squads)!;
    Check(teams.All(t=>t.Count==5) && teams.SelectMany(t=>t).Select(p=>p.PlayerId).Distinct().Count()==10 &&
        teams.All(t=>t.Select(p=>p.SquadId).Where(id=>id!=null).Distinct().All(id=>t.Count(p=>p.SquadId==id)==squads.Count(p=>p.SquadId==id))),
        "only whole squads enter a feasible 5v5");
    Check(Pick(pool.Select(p=>p with {SquadId=(ulong)(p.PlayerId-1)/2}).Take(10).ToList())==null,
        "impossible odd team size with five pairs waits without splitting");
    var many=Enumerable.Range(1,22).Select(i=>new PlayerQueueData((uint)i,Guid.NewGuid(),new Rating(25,3),now.AddSeconds(i),null,new Key("game_mode_ranked"))).ToList();
    var pri=many.ToDictionary(p=>p.PlayerId,p=>new QueuePriority(100,(long)p.PlayerId));
    var oldest=ReputationQueue.Select(many,5,pri,1.07)!;
    Check(oldest.SelectMany(t=>t).All(p=>p.PlayerId<=10),"oldest protections first if more than ten are owed a seat");
}
finally { await db.CloseAsync(); File.Delete(path); }

Console.WriteLine($"Automatic public queue fixture passed: {checks} checks.");
