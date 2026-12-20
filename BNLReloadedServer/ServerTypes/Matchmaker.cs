using System.Collections.Concurrent;
using System.Text;
using System.Timers;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ControlPanel;
using BNLReloadedServer.Database;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;
using Moserware.Skills;
using NetCoreServer;
using NumberPartitioning;
using Timer = System.Timers.Timer;
using BNLReloadedServer.Logging;

namespace BNLReloadedServer.ServerTypes;

public class Matchmaker(AsyncTaskTcpServer server)
{
    private const double MaxSecondWaitTimeWithFullLobby = 60;
    private const double MaxSecondWaitTimeTillForcedInLobby = 420;
    private const double MinimumMatchQuality = 0.3;
    private const double SquadBoost = 1.07;
    private const double QueueCheckSeconds = 5;
    private const uint NumBalChecks = 8;
    private const int AbortDelay = 2000;
    private const bool ShowQueueMessages = true;

    private enum PopStatus
    {
        None,
        Match,
        Backfill,
        PopFailed
    }

    private class QueueData
    {
        public Lock QueueCheckLock { get; } = new();
        public Key GameModeKey { get; init; }
        public List<PlayerQueueData> Players { get; set; } = [];
        public ConcurrentDictionary<uint, bool> DoBackfilling { get; } = new();
        public required SessionSender Sender { get; init; }
        public required SessionSender MatchSender1 { get; init; }
        public required SessionSender MatchSender2 { get; init; }
        public required IServiceMatchmaker ServiceMatchmaker { get; init; }
        public required IServiceMatchmaker PopServiceMatchmaker1 { get; init; }
        public required IServiceMatchmaker PopServiceMatchmaker2 { get; init; }
        public ConcurrentDictionary<uint, bool> AcceptVotes1 { get; } = new();
        public ConcurrentDictionary<uint, bool> AcceptVotes2 { get; } = new();
        public List<PlayerQueueData>? Team1 { get; set; }
        public List<PlayerQueueData>? Team2 { get; set; }
        public DateTimeOffset LastJoinTime { get; set; }
        public PopStatus IsPop { get; set; }
        public BackfillInfo? ActiveBackfillInfo { get; set; }
        public CancellationTokenSource? LoopCanceler { get; set; }
        public Task? QueueLoop { get; set; }
        public Timer? QueueTimer { get; set; }
        public Timer? GraceTimer { get; set; }
        public DateTimeOffset? GraceDeadline { get; set; }
        public Key? MatchGameModeKey { get; set; }
        // Team size of the pending pop. The automatic Casual pool can pop 5v5 under the 4v4 Casual card.
        public int? MatchPlayersPerTeam { get; set; }
        public List<PlayerQueueData> PendingSkips { get; set; } = [];
        public ulong? ConfTime { get; set; }

        public CardGameMode GameModeCard => Databases.Catalogue.GetCard<CardGameMode>(GameModeKey)
            ?? throw new InvalidOperationException($"Game mode card '{GameModeKey}' is missing from the catalogue");

        public CardGameMode MatchGameModeCard => MatchGameModeKey?.GetCard<CardGameMode>() ?? GameModeCard;

        public int MatchTeamSize => MatchPlayersPerTeam ?? MatchGameModeCard.PlayersPerTeam;

        // The client sizes its match-found row from the mode card in the confirmation packet, so a pop
        // larger than its own card names a public card of the pop's size. The match still runs as MatchGameModeKey.
        public Key PopDisplayModeKey => AcceptanceDisplayMode(MatchGameModeCard, MatchTeamSize);

        public bool EnoughForPop(int? playersPerTeam = null) =>
            Players.Count >= (playersPerTeam ?? GameModeCard.PlayersPerTeam) * 2;
    }

    private record QueueGrouping(List<PlayerQueueData> Players, double RatingMean, DateTimeOffset MinJoinTime);

    private record BackfillInfo(Dictionary<uint, Rating> Team1, Dictionary<uint, Rating> Team2, string GameInstanceId,
        HashSet<uint> ParticipantHistory, int PlayersPerTeam);

    private readonly ConcurrentDictionary<Key, QueueData> _queues = new();

    private static Key NormalizeQueueKey(Key requestedModeKey)
    {
        var requestedMode = requestedModeKey.GetCard<CardGameMode>();
        return requestedMode?.Ranking switch
        {
            GameRankingType.Friendly => CatalogueHelper.ModeFriendly.Key,
            GameRankingType.Ranked => CatalogueHelper.ModeRanked.Key,
            _ => requestedModeKey
        };
    }

    private static Key AcceptanceDisplayMode(CardGameMode mode, int playersPerTeam)
    {
        if (mode.PlayersPerTeam == playersPerTeam) return mode.Key;
        var candidates = new[] { CatalogueHelper.ModeCustom.Key }
            .Concat(CatalogueHelper.GlobalLogic.Matchmaker?.GameModesForQueues ?? []);
        return candidates.Select(key => key.GetCard<CardGameMode>())
            .FirstOrDefault(card => card?.PlayersPerTeam == playersPerTeam)?.Key ?? mode.Key;
    }

    // Reconcile a menu return after the original queue-complete update was missed.
    // A real queue/pop must retain its authoritative state.
    public void RefreshIdleState(uint playerId, IServiceMatchmaker service)
    {
        if (!IsQueued(playerId)) service.SendMatchmakerUpdate(new MatchmakerUpdate {
            State=new MatchmakerState {State=MatchmakerStateType.None}});
    }

    public bool IsQueued(uint playerId) => _queues.Values.Any(q => q.Players.Any(p => p.PlayerId == playerId));

    public int TotalQueuedPlayers() => _queues.Values.SelectMany(q => q.Players).Select(p => p.PlayerId).Distinct().Count();

    private void StartQueue(Key gameModeKey)
    {
        var sender = new SessionSender(server);
        var matchSender = new SessionSender(server);
        var matchSender2 = new SessionSender(server);
        var queue = new QueueData
        {
            GameModeKey = gameModeKey,
            Sender = sender,
            MatchSender1 = matchSender,
            MatchSender2 = matchSender2,
            ServiceMatchmaker = new ServiceMatchmaker(sender),
            PopServiceMatchmaker1 = new ServiceMatchmaker(matchSender),
            PopServiceMatchmaker2 = new ServiceMatchmaker(matchSender2),
            LastJoinTime = DateTimeOffset.Now
        };
        _queues[gameModeKey] = queue;
        queue.QueueLoop = RunQueueCheck(queue);
        QueueChanged();
    }

    private void StopQueue(Key gameModeKey)
    {
        _queues.Remove(gameModeKey, out var queue);
        try
        {
            queue?.LoopCanceler?.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        queue?.QueueLoop = null;
        queue?.ConfTime = null;
        CancelGracePeriod(queue);
        queue?.MatchGameModeKey = null;
        queue?.MatchPlayersPerTeam = null;
        queue?.AcceptVotes1.Clear();
        queue?.AcceptVotes2.Clear();
        queue?.MatchSender1.UnsubscribeAll();
        queue?.MatchSender2.UnsubscribeAll();
        queue?.Sender.UnsubscribeAll();
        queue?.IsPop = PopStatus.None;
        queue?.Players.Clear();
        QueueChanged();
    }

    public void AddPlayer(Key gameModeKey, uint playerId, Guid guid, Rating rating, ulong? squadId,
        IServiceMatchmaker matchmakerService, Key? requestedGameModeKey = null)
    {
        AddParty(gameModeKey, [(playerId, guid, rating, squadId, matchmakerService)], requestedGameModeKey);
    }

    internal void AddParty(Key gameModeKey,
        List<(uint Id, Guid Guid, Rating Rating, ulong? Squad, IServiceMatchmaker Service)> members,
        Key? requestedGameModeKey = null)
    {
        if (members.Count==0) return;
        var now=DateTimeOffset.Now;
        if (members.Any(m=>MmrQueueGuard.Blocked(m.Id, now.ToUnixTimeMilliseconds())))
        {
            foreach (var m in members) m.Service.SendQueueLeft(m.Id);
            return;
        }
        requestedGameModeKey ??= gameModeKey;
        gameModeKey = NormalizeQueueKey(gameModeKey);
        if (!_queues.ContainsKey(gameModeKey)) StartQueue(gameModeKey);
        if (!_queues.TryGetValue(gameModeKey, out var queue)) return;

        // A party arriving at nine waiting players must be considered as a whole.
        lock (queue.QueueCheckLock)
        {
            foreach (var m in members)
            {
                queue.Players.RemoveAll(p => p.PlayerId == m.Id);
                queue.Players.Add(new PlayerQueueData(m.Id, m.Guid, m.Rating, now, m.Squad, requestedGameModeKey.Value));
                queue.Sender.Subscribe(m.Guid);
                m.Service.SendMatchmakerUpdate(new MatchmakerUpdate
                {
                    State = new MatchmakerState { State = MatchmakerStateType.InQueue, QueueGameMode = gameModeKey }
                });
            }
            queue.LastJoinTime = now;
            SendQueueUpdate(queue.ServiceMatchmaker, new MatchmakerUpdate { PlayersInQueue = queue.Players.Count });
            QueueCheckLocked(queue);
        }
        QueueChanged();
        foreach (var m in members) Databases.RegionServerDatabase.WaitingArenaQueueChanged(m.Id, true);
    }

    public void RemovePlayer(uint playerId, IServiceMatchmaker? matchmakerService)
    {
        foreach (var queue in _queues.Values.Where(x => x.Players.Any(p => p.PlayerId == playerId)).ToList())
        {
            var player = queue.Players.First(p => p.PlayerId == playerId);
            queue.Sender.Unsubscribe(player.PlayerGuid);
            queue.MatchSender1.Unsubscribe(player.PlayerGuid);
            queue.MatchSender2.Unsubscribe(player.PlayerGuid);
            queue.Players.Remove(player);
            queue.DoBackfilling.TryRemove(playerId, out _);
            queue.ServiceMatchmaker.SendQueueLeft(playerId);

            matchmakerService?.SendMatchmakerUpdate(new MatchmakerUpdate
            {
                State = new MatchmakerState
                {
                    State = MatchmakerStateType.None
                }
            });

            SendQueueUpdate(queue.ServiceMatchmaker, new MatchmakerUpdate
            {
                PlayersInQueue = queue.Players.Count
            });


            if (queue.Players.Count == 0)
            {
                StopQueue(queue.GameModeKey);
            }
            else if (queue.IsPop is PopStatus.None)
            {
                QueueCheck(queue);
            }
        }
        QueueChanged();
        Databases.RegionServerDatabase.WaitingArenaQueueChanged(playerId, false);
    }

    public void RemoveSquad(ulong squadId, List<IServiceMatchmaker> serviceMatchmakers)
    {
        var removedPlayerIds = new List<uint>();
        foreach (var queue in _queues.Values.Where(x => x.Players.Any(p => p.SquadId == squadId)).ToList())
        {
            var players = queue.Players.Where(p => p.SquadId == squadId).ToList();
            removedPlayerIds.AddRange(players.Select(p => p.PlayerId));
            players.ForEach(p =>
            {
                queue.Sender.Unsubscribe(p.PlayerGuid);
                queue.MatchSender1.Unsubscribe(p.PlayerGuid);
                queue.MatchSender2.Unsubscribe(p.PlayerGuid);
                queue.Players.Remove(p);
                queue.DoBackfilling.TryRemove(p.PlayerId, out _);
                queue.ServiceMatchmaker.SendQueueLeft(p.PlayerId);
            });

            serviceMatchmakers.ForEach(m => m.SendMatchmakerUpdate(new MatchmakerUpdate
            {
                State = new MatchmakerState
                {
                    State = MatchmakerStateType.None
                }
            }));

            SendQueueUpdate(queue.ServiceMatchmaker, new MatchmakerUpdate
            {
                PlayersInQueue = queue.Players.Count
            });

            if (queue.Players.Count == 0)
            {
                StopQueue(queue.GameModeKey);
            }
            else if (queue.IsPop is PopStatus.None)
            {
                QueueCheck(queue);
            }
        }
        QueueChanged();
        foreach (var removedPlayerId in removedPlayerIds.Distinct())
            Databases.RegionServerDatabase.WaitingArenaQueueChanged(removedPlayerId, false);
    }

    public List<QueueSnapshot> GetQueueSnapshot()
    {
        // Every queueable mode, not just the ones that happen to have a queue running:
        // a card that reads "0 waiting" is the answer, an absent card is not.
        var modes = CatalogueHelper.GlobalLogic.Matchmaker?.GameModesForQueues ?? [];
        var snapshots = new List<QueueSnapshot>();

        foreach (var configuredModeKey in modes)
        {
            var card = Databases.Catalogue.GetCard<CardGameMode>(configuredModeKey);
            var modeKey = configuredModeKey;
            var modeId = card?.Id ?? configuredModeKey.ToString();
            var modeName = card?.Name;
            if (AutomaticPublicQueuePolicy.IsAutomaticQueue(card))
            {
                modeKey = CatalogueHelper.ModeFriendly.Key;
                modeId = "automatic_public";
                modeName = "CASUAL (AUTOMATIC 4V4 / 5V5)";
            }

            if (!_queues.TryGetValue(modeKey, out var queue))
            {
                snapshots.Add(new QueueSnapshot(modeId, modeName, 0, "waiting", null, []));
                continue;
            }

            try
            {
                var players = queue.Players.ToList();
                var popped = (queue.Team1 ?? []).Concat(queue.Team2 ?? [])
                    .Select(p => p.PlayerId).ToHashSet();

                snapshots.Add(new QueueSnapshot(
                    modeId,
                    modeName,
                    players.Count,
                    queue.IsPop switch
                    {
                        PopStatus.Match => "confirming",
                        PopStatus.Backfill => "backfilling",
                        PopStatus.PopFailed => "pop_failed",
                        _ => "waiting"
                    },
                    queue.ConfTime,
                    players.Select(p => new QueuedPlayerSnapshot(
                        p.PlayerId,
                        Databases.PlayerDatabase.GetPlayerDataNoWait(p.PlayerId)?.Nickname,
                        p.JoinTime.ToUnixTimeMilliseconds(),
                        popped.Contains(p.PlayerId),
                        p.RequestedGameModeKey.GetCard<CardGameMode>()?.Ranking is GameRankingType.Ranked
                            ? CatalogueHelper.ModeNameRanked
                            : CatalogueHelper.ModeNameFriendly)).ToList()));
            }
            catch (Exception)
            {
                snapshots.Add(new QueueSnapshot(modeId, modeName, 0, "unavailable", null, []));
            }
        }

        return snapshots;
    }

    public void SetDoBackfilling(uint playerId, bool value)
    {
        foreach (var queue in _queues.Values.Where(x => x.Players.Any(p => p.PlayerId == playerId)).ToList())
        {
            queue.DoBackfilling[playerId] = value;
            // Joining the queue happens before the client receives InQueue and sends its
            // backfill preference. Recheck as soon as that preference arrives instead of
            // leaving an open roster slot idle until the periodic queue scan.
            if (value && queue.IsPop is PopStatus.None)
                QueueCheck(queue);
        }
        QueueChanged();
    }

    public void ForceStartGame(uint playerId)
    {
        foreach (var queue in _queues.Values.Where(x => x.Players.Any(p => p.PlayerId == playerId)).ToList())
        {
            if (queue.IsPop is not PopStatus.None)
            {
                continue;
            }

            if (queue.Players.Count < 1)
                return;

            queue.IsPop = PopStatus.Match;
            queue.PendingSkips = [];
            var balance = queue.Players.Count == 1 ? [[queue.Players.First()], []] : DoQueueBalance(queue, true);

            if (balance == null)
            {
                queue.IsPop = PopStatus.None;
                continue;
            }

            queue.Team1 = balance[0];
            queue.Team2 = balance[1];
            foreach (var player in balance[0].Union(balance[1]))
            {
                queue.MatchSender1.Subscribe(player.PlayerGuid);
            }

            SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
            {
                State = new MatchmakerState
                {
                    State = MatchmakerStateType.None
                }
            });

            StartSelectedGame(queue, queue.GameModeCard, null);
            foreach (var p in queue.Team1.Union(queue.Team2))
            {
                RemovePlayer(p.PlayerId, null);
            }

            queue.AcceptVotes1.Clear();
            queue.MatchSender1.UnsubscribeAll();

            queue.Team1.Clear();
            queue.Team2.Clear();
            queue.Team1 = null;
            queue.Team2 = null;

            queue.IsPop = PopStatus.None;
        }
        QueueChanged();
    }

    private static (PlayerQueueData? Team1Backfill, PlayerQueueData? Team2Backfill) DoBackfillBalance(QueueData queue,
        BackfillInfo backfillInfo)
    {
        var validPlayers = queue.Players
            .Where(p => p.SquadId is null && queue.DoBackfilling.GetValueOrDefault(p.PlayerId) &&
                        !backfillInfo.ParticipantHistory.Contains(p.PlayerId)).ToList();
        if (validPlayers.Count == 0)
        {
            return (null, null);
        }

        var team1Needs = backfillInfo.PlayersPerTeam - backfillInfo.Team1.Values.Count;
        var team2Needs = backfillInfo.PlayersPerTeam - backfillInfo.Team2.Values.Count;

        var checkTeam1 = true;
        var checkTeam2 = true;

        if (team1Needs <= 0 && team2Needs <= 0)
        {
            return (null, null);
        }

        if (team1Needs > team2Needs)
        {
            checkTeam2 = false;
        }
        else if (team1Needs < team2Needs)
        {
            checkTeam1 = false;
        }

        var (p1, p2, quality) = validPlayers.Select(player =>
        {
            var otherPlayers = validPlayers.Except([player]).ToList();
            PlayerQueueData? otherPlayer;
            double quality;
            switch (checkTeam1, checkTeam2)
            {
                case (true, true):
                    (otherPlayer, quality) = otherPlayers.DefaultIfEmpty()
                        .Select(p =>
                        {
                            if (p is null)
                                return ((PlayerQueueData?)null, 0d);
                            var team1 = backfillInfo.Team1.ToDictionary(k => new Player<uint>(k.Key), v => v.Value);
                            team1.Add(new Player<uint>(player.PlayerId), player.Rating);
                            var team2 = backfillInfo.Team2.ToDictionary(k => new Player<uint>(k.Key), v => v.Value);
                            team2.Add(new Player<uint>(p.PlayerId), p.Rating);
                            return ((PlayerQueueData?)p,
                                TrueSkillCalculator.CalculateMatchQuality(Databases.DefaultGameInfo, [team1, team2]));
                        })
                        .MaxBy(r => r.Item2);
                    break;

                case (true, false):
                    {
                        var team1 = backfillInfo.Team1.ToDictionary(k => new Player<uint>(k.Key), v => v.Value);
                        team1.Add(new Player<uint>(player.PlayerId), player.Rating);
                        var team2 = backfillInfo.Team2.ToDictionary(k => new Player<uint>(k.Key), v => v.Value);
                        (otherPlayer, quality) = (null,
                            TrueSkillCalculator.CalculateMatchQuality(Databases.DefaultGameInfo, [team1, team2]));
                        break;
                    }

                case (false, true):
                    {
                        var team1 = backfillInfo.Team1.ToDictionary(k => new Player<uint>(k.Key), v => v.Value);
                        var team2 = backfillInfo.Team2.ToDictionary(k => new Player<uint>(k.Key), v => v.Value);
                        team2.Add(new Player<uint>(player.PlayerId), player.Rating);
                        (otherPlayer, quality) = (null,
                            TrueSkillCalculator.CalculateMatchQuality(Databases.DefaultGameInfo, [team1, team2]));
                        break;
                    }

                default:
                    (otherPlayer, quality) = (null, 0);
                    break;
            }

            return (player, otherPlayer, quality);
        }).MaxBy(q => q.quality);

        return (checkTeam1, checkTeam2) switch
        {
            (true, true) => (p1, p2),
            (true, false) => (p1, null),
            (false, true) => (null, p1),
            _ => (null, null)
        };
    }

    private static List<List<PlayerQueueData>>? DoQueueBalance(QueueData queue, bool force = false,
        int? playersPerTeam = null)
    {
        var minQuality = (DateTimeOffset.Now - queue.LastJoinTime).TotalSeconds > MaxSecondWaitTimeWithFullLobby || force
            ? 0
            : MinimumMatchQuality;

        var playersForQueue = Math.Min((queue.Players.Count >> 1) << 1,
            (playersPerTeam ?? queue.GameModeCard.PlayersPerTeam) * 2);
        var players = queue.Players.ToList();
        queue.PendingSkips = [];
        if (players.Count == 0) return null;

        int size = playersPerTeam ?? queue.GameModeCard.PlayersPerTeam;
        if (size is 4 or 5 && players.Count > size*2 && AutomaticPublicQueuePolicy.IsPublicMode(queue.GameModeCard))
        {
            // A smaller follow-up Casual match honours an existing flag but never ranks by REP.
            Dictionary<uint, QueuePriority> priority;
            try
            {
                priority = Databases.MasterServerDatabase.QueuePriority.Snapshot(players.Select(p=>p.PlayerId), size==5);
            }
            catch (Exception ex)
            {
                Log.Error(LogCat.Match, "Queue priority unavailable, retrying on next check", ex);
                return null;
            }
            if (size==5 || priority.Values.Any(p=>p.SkippedAt.HasValue))
            {
                var teams = ReputationQueue.Select(players, size, priority, SquadBoost);
                if (teams != null && size==5)
                    queue.PendingSkips = players.Except(teams.SelectMany(t=>t)).ToList();
                return teams;
            }
        }

        var groupings = players.Where(p => p.SquadId is not null)
            .GroupBy(p => p.SquadId, p => p, (_, squadMembers) =>
            {
                var members = squadMembers.ToList();
                return new QueueGrouping(members, members.Sum(p => p.Rating.Mean) * SquadBoost, members.Min(p => p.JoinTime));
            })
            .ToList();
        groupings.AddRange(players.Where(p => p.SquadId is null)
            .Select(player => new QueueGrouping([player], player.Rating.Mean, player.JoinTime)));

        // Sort by rating
        groupings.Sort((x, y) => x.RatingMean.CompareTo(y.RatingMean));

        // Determine what players need to be in the next match
        var guaranteedPlayers = groupings.Where(g =>
            (DateTimeOffset.Now - g.MinJoinTime).TotalSeconds > MaxSecondWaitTimeTillForcedInLobby).ToList();

        var nonGuaranteedPlayers = groupings.Except(guaranteedPlayers).ToList();

        IEnumerable<ICollection<QueueGrouping>> playerPool;
        var guaranteedPlayersSum = guaranteedPlayers.Sum(p => p.Players.Count);
        var nonGuaranteedPlayersSum = nonGuaranteedPlayers.Sum(p => p.Players.Count);
        if (guaranteedPlayersSum >= playersForQueue)
        {
            if (guaranteedPlayersSum == playersForQueue)
            {
                playerPool = [guaranteedPlayers];
            }
            else
            {
                var flippedPlayers = guaranteedPlayers.ToList();
                flippedPlayers.Reverse();
                var topMatching = flippedPlayers.Aggregate(new List<QueueGrouping>(),
                    (queuePlayers, nextSquad) =>
                    {
                        if (nextSquad.Players.Count <= playersForQueue - queuePlayers.Sum(p => p.Players.Count))
                        {
                            queuePlayers.Add(nextSquad);
                        }

                        return queuePlayers;
                    },
                    res => res);
                topMatching.Reverse();

                var bottomMatching = guaranteedPlayers.Aggregate(new List<QueueGrouping>(),
                    (queuePlayers, nextSquad) =>
                    {
                        if (nextSquad.Players.Count <= playersForQueue - queuePlayers.Sum(p => p.Players.Count))
                        {
                            queuePlayers.Add(nextSquad);
                        }

                        return queuePlayers;
                    },
                    res => res);

                playerPool = [topMatching, bottomMatching];
                for (var i = 0; i < NumBalChecks; i++)
                {
                    var randPlayers = guaranteedPlayers.Shuffle().Aggregate(new List<QueueGrouping>(),
                        (queuePlayers, nextSquad) =>
                        {
                            if (nextSquad.Players.Count <= playersForQueue - queuePlayers.Sum(p => p.Players.Count))
                            {
                                queuePlayers.Add(nextSquad);
                            }

                            return queuePlayers;
                        },
                        res => res);
                    randPlayers.Sort((x, y) => x.RatingMean.CompareTo(y.RatingMean));
                    playerPool = playerPool.Append(randPlayers);
                }
            }
        }
        else
        {
            var playerDiff = playersForQueue - guaranteedPlayersSum;
            if (nonGuaranteedPlayersSum == playerDiff)
            {
                playerPool = [groupings];
            }
            else
            {
                var flippedPlayers = nonGuaranteedPlayers.ToList();
                flippedPlayers.Reverse();
                // Each candidate line-up starts from its own copy of the guaranteed players: the
                // aggregate below fills the list it is seeded with, so sharing one would make every
                // candidate the same list and leave nothing to compare.
                var topMatching = flippedPlayers.Aggregate(guaranteedPlayers.ToList(),
                    (queuePlayers, nextSquad) =>
                    {
                        if (nextSquad.Players.Count <= playersForQueue - queuePlayers.Sum(p => p.Players.Count))
                        {
                            queuePlayers.Add(nextSquad);
                        }

                        return queuePlayers;
                    },
                    res => res);
                topMatching.Sort((x, y) => x.RatingMean.CompareTo(y.RatingMean));

                var bottomMatching = nonGuaranteedPlayers.Aggregate(guaranteedPlayers.ToList(),
                    (queuePlayers, nextSquad) =>
                    {
                        if (nextSquad.Players.Count <= playersForQueue - queuePlayers.Sum(p => p.Players.Count))
                        {
                            queuePlayers.Add(nextSquad);
                        }

                        return queuePlayers;
                    },
                    res => res);
                bottomMatching.Sort((x, y) => x.RatingMean.CompareTo(y.RatingMean));

                playerPool = [topMatching, bottomMatching];
                for (var i = 0; i < NumBalChecks; i++)
                {
                    var randPlayers = nonGuaranteedPlayers.Shuffle().Aggregate(guaranteedPlayers.ToList(),
                        (queuePlayers, nextSquad) =>
                        {
                            if (nextSquad.Players.Count <= playersForQueue - queuePlayers.Sum(p => p.Players.Count))
                            {
                                queuePlayers.Add(nextSquad);
                            }

                            return queuePlayers;
                        },
                        res => res);
                    randPlayers.Sort((x, y) => x.RatingMean.CompareTo(y.RatingMean));
                    playerPool = playerPool.Append(randPlayers);
                }
            }
        }

        // Candidate construction is greedy when squads are present, so a candidate can contain
        // fewer players than the requested even-sized match. Passing an odd/incomplete line-up
        // into the repair loop can move the same squad back and forth forever (for example 5/4
        // becomes 4/5 and then 5/4). This previously let PLINQ occupy every CPU indefinitely.
        // Reject incomplete candidates and keep this small, bounded search on the caller thread so
        // match creation can never starve live game-zone queues.
        var (possibleBalance, quality) = playerPool
            .Where(g => MatchmakerBalanceSafety.IsCompleteCandidate(
                g.Select(s => s.Players.Count), playersForQueue))
            .Select(g =>
            {
                var groupArr = g.ToArray();
                var maxTeamPlayers = playersForQueue / 2;
                var partitioning = KarmarkarKarp.Heuristic(groupArr, g.Select(s => s.RatingMean).ToArray(), 2, true);
                var movesRemaining = groupArr.Length;
                while (partitioning.Partition[0].Sum(s => s.Players.Count) is var team1Count &&
                       partitioning.Partition[1].Sum(s => s.Players.Count) is var team2Count &&
                       team1Count != team2Count)
                {
                    if (movesRemaining-- <= 0)
                        return null;

                    if (team1Count > team2Count)
                    {
                        var worstPlayer = partitioning.Partition[0]
                            .Where(q => q.Players.Count <= maxTeamPlayers - team2Count &&
                                        MatchmakerBalanceSafety.MoveReducesImbalance(
                                            team1Count, team2Count, q.Players.Count))
                            .DefaultIfEmpty()
                            .MinBy(s => s?.RatingMean);
                        if (worstPlayer is not null)
                        {
                            partitioning.Partition[0].Remove(worstPlayer);
                            partitioning.Partition[1].Add(worstPlayer);
                        }
                        else
                        {
                            return null;
                        }
                    }
                    else
                    {
                        var worstPlayer = partitioning.Partition[1]
                            .Where(q => q.Players.Count <= maxTeamPlayers - team1Count &&
                                        MatchmakerBalanceSafety.MoveReducesImbalance(
                                            team2Count, team1Count, q.Players.Count))
                            .DefaultIfEmpty()
                            .MinBy(s => s?.RatingMean);
                        if (worstPlayer is not null)
                        {
                            partitioning.Partition[1].Remove(worstPlayer);
                            partitioning.Partition[0].Add(worstPlayer);
                        }
                        else
                        {
                            return null;
                        }
                    }
                }

                return partitioning.Partition;
            }).OfType<List<QueueGrouping>[]>()
            .Select(g =>
            {
                var group = g.Select(t => t.SelectMany(l => l.Players).ToList()).ToList();
                return (group,
                    TrueSkillCalculator.CalculateMatchQuality(Databases.DefaultGameInfo,
                        group.Select(t =>
                            t.ToDictionary(k => new Player<PlayerQueueData>(k), v => v.Rating))));
            }).DefaultIfEmpty()
            .MaxBy(r => r.Item2);

        ShowQueueMessage($"Best balance for {queue.GameModeCard.Id}: {quality}");
        return possibleBalance is not null && quality >= minQuality ? possibleBalance : null;
    }

    private async Task RunQueueCheck(QueueData queue)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(QueueCheckSeconds));
        using var token = new CancellationTokenSource();
        queue.LoopCanceler = token;
        while (await timer.WaitForNextTickAsync(token.Token))
        {
            QueueCheck(queue);
        }

        queue.LoopCanceler = null;
    }

    private static void ShowQueueMessage(string message)
    {
        if (ShowQueueMessages)
        {
            Log.Debug(LogCat.Match, message);
        }
    }

    private static void CancelGracePeriod(QueueData? queue)
    {
        queue?.GraceTimer?.Stop();
        queue?.GraceTimer?.Dispose();
        if (queue is null) return;
        queue.GraceTimer = null;
        queue.GraceDeadline = null;
    }

    private void StartGracePeriod(QueueData queue)
    {
        CancelGracePeriod(queue);
        queue.GraceDeadline = DateTimeOffset.Now.Add(AutomaticPublicQueuePolicy.GracePeriod);
        queue.GraceTimer = new Timer(AutomaticPublicQueuePolicy.GracePeriod.TotalMilliseconds)
        {
            AutoReset = false
        };
        queue.GraceTimer.Elapsed += (_, _) => QueueCheck(queue);
        queue.GraceTimer.Start();
        ShowQueueMessage($"Waiting {AutomaticPublicQueuePolicy.GracePeriod.TotalSeconds:0.#} seconds for a 5v5 Casual lobby in the automatic public queue.");
        QueueChanged();
    }

    private void QueueCheck(QueueData queue)
    {
        lock (queue.QueueCheckLock)
        {
            QueueCheckLocked(queue);
        }
    }

    private void QueueCheckLocked(QueueData queue)
    {
        queue.Players = queue.Players.DistinctBy(p => p.PlayerId).ToList();

        CardGameMode? matchGameMode = null;
        int? matchPlayersPerTeam = null;
        var automaticQueue = AutomaticPublicQueuePolicy.IsAutomaticQueue(queue.GameModeCard);
        if (automaticQueue && queue.IsPop is PopStatus.None)
        {
            var action = AutomaticPublicQueuePolicy.Decide(queue.Players.Count, queue.GraceDeadline, DateTimeOffset.Now);
            switch (action)
            {
                case AutomaticPublicQueueAction.StartGracePeriod:
                    StartGracePeriod(queue);
                    break;
                case AutomaticPublicQueueAction.ResetGracePeriod:
                    CancelGracePeriod(queue);
                    break;
                case AutomaticPublicQueueAction.StartCasual:
                case AutomaticPublicQueueAction.StartLargeCasual:
                    matchGameMode = CatalogueHelper.ModeFriendly;
                    matchPlayersPerTeam = AutomaticPublicQueuePolicy.PlayersPerTeam(action);
                    break;
                case AutomaticPublicQueueAction.Wait:
                default:
                    break;
            }
        }

        // Ranked has no backfilling rules: a Ranked vacancy stays empty rather than pulling in a stranger.
        if (queue.IsPop is PopStatus.None && matchGameMode is null && queue.GameModeCard.Backfilling is not null)
        {
            ShowQueueMessage($"Attempting to create match for {queue.GameModeCard.Id}...");
            foreach (var info in Databases.RegionServerDatabase.GetBackfillNeeded(queue.GameModeKey)
                         .Select(tuple => new BackfillInfo(tuple.team1, tuple.team2, tuple.instanceId,
                             tuple.participantHistory, tuple.playersPerTeam)))
            {
                // A running friendly match already has a real vacancy. Use rating quality to
                // choose the best eligible candidate(s), but do not withhold the slot while
                // waiting for the new-match quality threshold to expire.
                var (team1Backfill, team2Backfill) = DoBackfillBalance(queue, info);
                if (team1Backfill is not null || team2Backfill is not null)
                {
                    queue.IsPop = PopStatus.Backfill;
                }
                else
                {
                    continue;
                }

                ShowQueueMessage($"Backfilling for {queue.GameModeCard.Id}: {info.GameInstanceId}");
                queue.ActiveBackfillInfo = info;
                var confirmTime = CatalogueHelper.GlobalLogic.Matchmaker?.ConfirmTime
                    ?? throw new InvalidOperationException("The catalogue is missing matchmaker confirmation timing");
                queue.ConfTime = (ulong)DateTimeOffset.Now.AddSeconds(confirmTime).ToUnixTimeMilliseconds();
                var matchUpdate = new MatchmakerUpdate
                {
                    State = new MatchmakerState
                    {
                        State = MatchmakerStateType.ConfirmingBackfilling,
                        ConfirmationTimeout = queue.ConfTime,
                        QueueGameMode = queue.GameModeKey
                    }
                };

                if (team1Backfill is not null)
                {
                    queue.MatchSender1.Subscribe(team1Backfill.PlayerGuid);
                    queue.Team1 = [team1Backfill];
                    SendQueueUpdate(queue.PopServiceMatchmaker1, matchUpdate);
                }

                if (team2Backfill is not null)
                {
                    queue.MatchSender2.Subscribe(team2Backfill.PlayerGuid);
                    queue.Team2 = [team2Backfill];
                    SendQueueUpdate(queue.PopServiceMatchmaker2, matchUpdate);
                }

                queue.QueueTimer = new Timer(TimeSpan.FromSeconds(confirmTime).TotalMilliseconds);
                queue.QueueTimer.AutoReset = false;
                queue.QueueTimer.Elapsed += CreateTimerEvent(queue);
                queue.QueueTimer.Start();
                QueueChanged();
                break;
            }
        }

        if (queue.IsPop is not PopStatus.None)
            return;

        if (automaticQueue && matchGameMode is null)
            return;

        if (!queue.EnoughForPop(matchPlayersPerTeam))
        {
            ShowQueueMessage($"Not enough for pop. Only {queue.Players.Count} in queue.");
            return;
        }

        var balancedTeams = DoQueueBalance(queue, AutomaticPublicQueuePolicy.IsPublicMode(queue.GameModeCard),
            matchPlayersPerTeam);
        if (balancedTeams is null) return;
        queue.IsPop = PopStatus.Match;
        queue.MatchGameModeKey = matchGameMode?.Key ?? queue.GameModeKey;
        queue.MatchPlayersPerTeam = matchPlayersPerTeam;
        CancelGracePeriod(queue);

        foreach (var player in balancedTeams.SelectMany(p => p))
        {
            queue.MatchSender1.Subscribe(player.PlayerGuid);
        }
        queue.Team1 = balancedTeams[0];
        queue.Team2 = balancedTeams[1];
        var confTime = CatalogueHelper.GlobalLogic.Matchmaker?.ConfirmTime
            ?? throw new InvalidOperationException("The catalogue is missing matchmaker confirmation timing");
        queue.ConfTime = (ulong)DateTimeOffset.Now.AddSeconds(confTime).ToUnixTimeMilliseconds();

        ShowQueueMessage($"Creating pop for {queue.MatchGameModeCard.Id}, {queue.MatchSender1.SenderCount} in the sender");
        var team1Names = new StringBuilder();
        var team2Names = new StringBuilder();
        queue.Team1.ForEach(p => team1Names.Append(p.PlayerId + ", "));
        queue.Team2.ForEach(p => team2Names.Append(p.PlayerId + ", "));
        ShowQueueMessage($"Team1: {team1Names} : Team2: {team2Names}");
        SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
        {
            State = new MatchmakerState
            {
                State = MatchmakerStateType.Confirming,
                ConfirmationTimeout = queue.ConfTime,
                QueueGameMode = queue.PopDisplayModeKey
            }
        });
        queue.QueueTimer = new Timer(TimeSpan.FromSeconds(confTime).TotalMilliseconds);
        queue.QueueTimer.AutoReset = false;
        queue.QueueTimer.Elapsed += CreateTimerEvent(queue);
        queue.QueueTimer.Start();
        QueueChanged();
    }

    private static void StartSelectedGame(QueueData queue, CardGameMode mode, int? size)
    {
        var skipped = queue.PendingSkips;
        queue.PendingSkips = [];
        if (!Databases.RegionServerDatabase.StartGameFromMatchmaker(mode, queue.Team1!.ToList(), queue.Team2!.ToList(), size)
            || skipped.Count == 0) return;
        // Only mark people actually passed over. Late arrivals and players who left during
        // confirmation were not waiting for this roster when it was committed.
        try
        {
            Databases.MasterServerDatabase.QueuePriority.Skipped(skipped.Intersect(queue.Players).Select(p=>p.PlayerId));
        }
        catch (Exception ex) { Log.Error(LogCat.Match, "Failed to save queue protection", ex); }
    }

    private async Task HandleQueueVote(QueueData queue, PlayerQueueData player, bool vote, IServiceMatchmaker? serviceMatchmaker)
    {
        switch (queue.IsPop)
        {
            case PopStatus.Match:
                queue.AcceptVotes1.TryAdd(player.PlayerId, vote);
                if (!vote)
                {
                    queue.IsPop = PopStatus.PopFailed;
                    queue.PendingSkips = [];
                    QueueChanged();
                    queue.QueueTimer?.Stop();
                    queue.QueueTimer?.Dispose();
                    queue.QueueTimer = null;

                    SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                    {
                        State = new MatchmakerState
                        {
                            State = MatchmakerStateType.Aborting,
                            AbortingByDecline = true,
                            QueueGameMode = queue.PopDisplayModeKey
                        }
                    });
                    await Task.Delay(AbortDelay);
                    RemovePlayer(player.PlayerId, serviceMatchmaker);
                    SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                    {
                        PlayersInQueue = queue.Players.Count,
                        State = new MatchmakerState
                        {
                            State = MatchmakerStateType.InQueue,
                            QueueGameMode = queue.GameModeKey
                        }
                    });
                    queue.MatchSender1.UnsubscribeAll();
                    queue.AcceptVotes1.Clear();
                    queue.ConfTime = null;
                    queue.MatchGameModeKey = null;
                    queue.MatchPlayersPerTeam = null;
                    queue.IsPop = PopStatus.None;
                    QueueChanged();
                    QueueCheck(queue);
                }
                else
                {
                    var acceptCount = queue.AcceptVotes1.Values.Count(v => v);
                    QueueChanged();

                    SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                    {
                        State = new MatchmakerState
                        {
                            State = MatchmakerStateType.Confirming,
                            PlayersConfirmed = acceptCount,
                            ConfirmationTimeout = queue.ConfTime,
                            QueueGameMode = queue.PopDisplayModeKey
                        }
                    });

                    ShowQueueMessage($"{queue.Team1?.Count} : {queue.Team2?.Count} : {acceptCount} : {player.PlayerId}");
                    if (queue.Team1 is not null && queue.Team2 is not null &&
                        acceptCount >= queue.Team1.Count + queue.Team2.Count)
                    {
                        var matchGameMode = queue.MatchGameModeCard;
                        var matchTeamSize = queue.MatchTeamSize;
                        queue.QueueTimer?.Stop();
                        queue.QueueTimer?.Dispose();
                        queue.QueueTimer = null;

                        SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                        {
                            State = new MatchmakerState
                            {
                                State = MatchmakerStateType.None
                            }
                        });

                        StartSelectedGame(queue, matchGameMode, matchTeamSize);
                        foreach (var p in queue.Team1.Union(queue.Team2))
                        {
                            RemovePlayer(p.PlayerId, null);
                        }

                        queue.AcceptVotes1.Clear();
                        queue.MatchSender1.UnsubscribeAll();
                        queue.Team1.Clear();
                        queue.Team2.Clear();
                        queue.Team1 = null;
                        queue.Team2 = null;
                        queue.ConfTime = null;
                        queue.MatchGameModeKey = null;
                        queue.MatchPlayersPerTeam = null;
                        queue.IsPop = PopStatus.None;
                        QueueChanged();
                    }
                }
                break;

            case PopStatus.Backfill:
                var inTeam1 = queue.Team1?.Any(p => p.PlayerId == player.PlayerId) is true;
                var inTeam2 = !inTeam1 && queue.Team2?.Any(p => p.PlayerId == player.PlayerId) is true;

                switch (inTeam1)
                {
                    case false when !inTeam2:
                        return;
                    case true:
                        queue.AcceptVotes1.TryAdd(player.PlayerId, vote);
                        break;
                    default:
                        queue.AcceptVotes2.TryAdd(player.PlayerId, vote);
                        break;
                }
                QueueChanged();

                var matchmakerService = inTeam1 ? queue.PopServiceMatchmaker1 : queue.PopServiceMatchmaker2;
                if (!vote)
                {
                    SendQueueUpdate(matchmakerService, new MatchmakerUpdate
                    {
                        State = new MatchmakerState
                        {
                            State = MatchmakerStateType.Aborting,
                            AbortingByDecline = true,
                            QueueGameMode = queue.GameModeKey
                        }
                    });
                    await Task.Delay(AbortDelay);
                    RemovePlayer(player.PlayerId, serviceMatchmaker);
                }
                else if (queue.ActiveBackfillInfo?.GameInstanceId is not null)
                {
                    var doBackfilling = queue.DoBackfilling.GetValueOrDefault(player.PlayerId);
                    var transferred = Databases.RegionServerDatabase.BackfillMatchmakerGame(player,
                        inTeam1 ? TeamType.Team1 : TeamType.Team2, queue.ActiveBackfillInfo.GameInstanceId);
                    RemovePlayer(player.PlayerId, serviceMatchmaker);
                    if (!transferred && serviceMatchmaker is not null)
                    {
                        AddPlayer(queue.GameModeKey, player.PlayerId, player.PlayerGuid, player.Rating, player.SquadId,
                            serviceMatchmaker, player.RequestedGameModeKey);
                        SetDoBackfilling(player.PlayerId, doBackfilling);
                    }
                }

                if (inTeam1)
                {
                    queue.AcceptVotes1.Clear();
                    queue.Team1?.Clear();
                    queue.Team1 = null;
                }
                else
                {
                    queue.AcceptVotes2.Clear();
                    queue.Team2?.Clear();
                    queue.Team2 = null;
                }
                break;

            case PopStatus.None:
            case PopStatus.PopFailed:
            default:
                return;
        }
    }

    public void OnPopAccepted(uint playerId, bool confirm, IServiceMatchmaker? serviceMatchmaker)
    {
        foreach (var queue in _queues.Values.Where(x => x.Players.Any(p => p.PlayerId == playerId)).ToList())
        {
            var player = queue.Players.First(p => p.PlayerId == playerId);
            switch (queue.IsPop)
            {
                case PopStatus.Match:
                    if (queue.Team1 is not null && queue.Team2 is not null &&
                        (queue.Team1.Any(p => p.PlayerId == player.PlayerId) ||
                         queue.Team2.Any(p => p.PlayerId == player.PlayerId)))
                    {
                        HandleQueueVote(queue, player, confirm, serviceMatchmaker).ObserveFailure(LogCat.Match,
                            $"Failed to process queue vote for player {playerId}");
                    }
                    break;

                case PopStatus.Backfill:
                    if (queue.Team1?.Any(p => p.PlayerId == player.PlayerId) is true ||
                        queue.Team2?.Any(p => p.PlayerId == player.PlayerId) is true)
                    {
                        HandleQueueVote(queue, player, confirm, serviceMatchmaker).ObserveFailure(LogCat.Match,
                            $"Failed to process backfill vote for player {playerId}");
                    }
                    break;

                case PopStatus.None:
                case PopStatus.PopFailed:
                default:
                    return;
            }
        }
    }

    private static void SendQueueUpdate(IServiceMatchmaker serviceMatchmaker, MatchmakerUpdate update) =>
        serviceMatchmaker.SendMatchmakerUpdate(update);

    private ElapsedEventHandler CreateTimerEvent(QueueData queue) =>
        (sender, args) =>
        {
            if (sender is not Timer timer) return;
            timer.Stop();
            timer.Dispose();

            switch (queue.IsPop)
            {
                case PopStatus.Match:
                    if (queue.Team1 is not null && queue.Team2 is not null &&
                        queue.AcceptVotes1.Values.Count(v => v) < queue.Team1.Count + queue.Team2.Count)
                    {
                        queue.IsPop = PopStatus.PopFailed;
                        QueueChanged();
                        SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                        {
                            State = new MatchmakerState
                            {
                                State = MatchmakerStateType.Aborting,
                                AbortingByDecline = false,
                                QueueGameMode = queue.PopDisplayModeKey
                            }
                        });
                        Task.Delay(AbortDelay).Wait();
                        SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                        {
                            State = new MatchmakerState
                            {
                                State = MatchmakerStateType.InQueue,
                                QueueGameMode = queue.GameModeKey
                            },
                            PlayersInQueue = queue.Players.Count
                        });
                        queue.MatchSender1.UnsubscribeAll();

                        var nonAccepters = queue.Team1.Union(queue.Team2)
                            .Where(p => !queue.AcceptVotes1.ContainsKey(p.PlayerId)).ToList();
                        foreach (var nonAccepter in nonAccepters)
                        {
                            ShowQueueMessage($"{nonAccepter.PlayerId} did not accept.");
                            queue.MatchSender1.Subscribe(nonAccepter.PlayerGuid);
                        }

                        SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                        {
                            State = new MatchmakerState
                            {
                                State = MatchmakerStateType.None
                            }
                        });

                        foreach (var nonAccepter in nonAccepters)
                        {
                            RemovePlayer(nonAccepter.PlayerId, null);
                        }

                        queue.MatchSender1.UnsubscribeAll();
                        queue.AcceptVotes1.Clear();
                        queue.Team1?.Clear();
                        queue.Team2?.Clear();
                        queue.Team1 = null;
                        queue.Team2 = null;
                    }
                    break;

                case PopStatus.Backfill:
                    if (queue.AcceptVotes1.Values.Count(v => v) < queue.Team1?.Count)
                    {
                        queue.IsPop = PopStatus.PopFailed;
                        QueueChanged();
                        SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                        {
                            State = new MatchmakerState
                            {
                                State = MatchmakerStateType.Aborting,
                                AbortingByDecline = false,
                                QueueGameMode = queue.GameModeKey
                            }
                        });
                        Task.Delay(AbortDelay).Wait();
                        SendQueueUpdate(queue.PopServiceMatchmaker1, new MatchmakerUpdate
                        {
                            State = new MatchmakerState
                            {
                                State = MatchmakerStateType.None
                            }
                        });
                        RemovePlayer(queue.Team1[0].PlayerId, null);
                        queue.AcceptVotes1.Clear();
                        queue.Team1.Clear();
                        queue.Team1 = null;
                    }

                    if (queue.AcceptVotes2.Values.Count(v => v) < queue.Team2?.Count)
                    {
                        queue.IsPop = PopStatus.PopFailed;
                        SendQueueUpdate(queue.PopServiceMatchmaker2, new MatchmakerUpdate
                        {
                            State = new MatchmakerState
                            {
                                State = MatchmakerStateType.Aborting,
                                AbortingByDecline = false,
                                QueueGameMode = queue.GameModeKey
                            }
                        });
                        Task.Delay(AbortDelay).Wait();
                        SendQueueUpdate(queue.PopServiceMatchmaker2, new MatchmakerUpdate
                        {
                            State = new MatchmakerState
                            {
                                State = MatchmakerStateType.None
                            }
                        });
                        RemovePlayer(queue.Team2[0].PlayerId, null);
                        queue.AcceptVotes2.Clear();
                        queue.Team2.Clear();
                        queue.Team2 = null;
                    }

                    queue.ActiveBackfillInfo = null;
                    break;

                case PopStatus.None:
                case PopStatus.PopFailed:
                default:
                    return;
            }

            queue.PendingSkips = [];
            queue.ConfTime = null;
            queue.MatchGameModeKey = null;
            queue.MatchPlayersPerTeam = null;
            queue.IsPop = PopStatus.None;
            QueueChanged();
            QueueCheck(queue);
        };

    private static void QueueChanged() =>
        ControlPanelEvents.Publish(ControlPanelEvent.Queues | ControlPanelEvent.Players);
}
