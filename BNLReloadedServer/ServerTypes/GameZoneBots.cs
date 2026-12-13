using System.Diagnostics;
using System.Reflection;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Bots;
using BNLReloadedServer.Database;
using BNLReloadedServer.Logging;
using BNLReloadedServer.Octree_Extensions;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.Service;

namespace BNLReloadedServer.ServerTypes;

// Server bots: heroes played by the server itself, with no client. A bot joins the match like a player who
// joined in progress (roster, scoreboard, spawn, unit), with a zone channel that discards what a client would
// receive. It plays through the same handlers a client's messages reach (ServerBot / IBotZone). Bot player ids
// come from a reserved range and are kept out of rewards, profiles, currency and ratings.
public partial class GameZone : IBotZone
{
    public const uint FirstBotPlayerId = 0xF0000000;
    private static int _botCounter;
    private volatile string[] _botNames = [];

    internal async Task LoadBotNamesAsync()
    {
        try
        {
            var board = await Databases.MasterServerDatabase.GetPlayerLeaderboard(PlayerLeaderboardStat.Matches, false);
            _botNames = board.Rows.Where(r => r.Matches > 0).Select(r => r.Nickname)
                .Where(n => !string.IsNullOrWhiteSpace(n) && n.Length <= 24 && !n.Any(char.IsControl)
                    && n.IndexOfAny(['<', '>', '[', ']']) < 0).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        }
        catch (Exception ex) { Log.Warn(LogCat.Match, $"Using hero names for bots: {ex.Message}"); }
    }

    private readonly Dictionary<uint, ServerBot> _bots = new();
    private long _lastBotTick, _lastBotReport;
    private double _botTickMs, _botTickMaxMs, _botDeviceMs;
    private int _botTicks;
    private readonly BotCost _botCost = new();

    public static bool IsBotPlayer(uint playerId) => playerId >= FirstBotPlayerId;
    public IReadOnlyCollection<ServerBot> Bots => _bots.Values;

    // A team ping (2026-12-08 owner: bots listen to pings): the two nearest living bots of the pinger's team, other
    // than the pinger, take it as a place to go once nothing needs fighting.
    public const int PingListeners = 2;
    public int HearTeamPing(uint pingerId, TeamType team, System.Numerics.Vector3 position)
    {
        var heard = 0;
        foreach (var bot in _bots.Values.Where(b => b.Team == team && b.PlayerId != pingerId && !b.FreeForAll)
                     .Select(b => (Bot: b, Unit: PlayerUnitOf(b.PlayerId)))
                     .Where(x => x.Unit is { IsDead: false, IsActive: true })
                     .OrderBy(x => System.Numerics.Vector3.Distance(x.Unit!.Transform.Position, position))
                     .Take(PingListeners))
        {
            bot.Bot.HearPing(position);
            heard++;
        }
        return heard;
    }

    private Unit? PlayerUnitOf(uint playerId) =>
        _playerIdToUnitId.TryGetValue(playerId, out var unitId) && _playerUnits.TryGetValue(unitId, out var u) ? u : null;

    public bool BotsFreeForAll => _gameInitiator is WaitingArenaInitiator;

    // Casual: a matchmade game of a Friendly-ranking mode (not Ranked, not a clan fight).
    public bool IsCasualGame => _gameInitiator is MatchmakerInitiator && _zoneData.GameModeCard.Ranking == GameRankingType.Friendly;

    // Whether bots may join this zone: custom games, casual games and the deathmatch arena.
    public bool BotsAllowed => _gameInitiator is CustomGamePlayerGroup || IsCasualGame || BotsFreeForAll;

    // Set once a bot has played here. A casual match a bot played in is saved unrated (StoreCompletedMatchRecord):
    // bots have no rating, and the MMR settlement would see their teams short-handed.
    private bool _botsPlayed;
    public bool BotsPlayed => _botsPlayed;
    public bool RatedMatch => UsesPersonalMmr && !_botsPlayed;

    // The team with fewer heroes (Team 1 on a tie), for a bot requested without a team by someone on neither.
    public TeamType SmallerTeam() =>
        _playerUnits.Values.Count(u => u.Team == TeamType.Team2) < _playerUnits.Values.Count(u => u.Team == TeamType.Team1) ? TeamType.Team2 : TeamType.Team1;

    // On the zone queue. Custom and casual games, and the deathmatch arena (free-for-all: the team is Neutral like
    // every arena player's, and CreatePlayerUnit gives the bot its own combat side). Bots stay out of the
    // initiator's player list, so they neither keep a game open, take a matchmaking slot nor show in a queue count,
    // and out of match participation, so the archive, MMR and reputation never see them.
    public ServerBot? AddBot(Key heroKey, TeamType team, out string? error) => AddBot(heroKey, team, out error, standIn: false);

    // standIn: the bot takes over a seat a player left (StandInFor), so a casual match stays rated.
    public ServerBot? AddBot(Key heroKey, TeamType team, out string? error, bool standIn)
    {
        error = null;
        var freeForAll = BotsFreeForAll;
        if (!BotsAllowed) { error = "server bots are only available in custom games, casual games and deathmatch"; return null; }
        if (HasEnded) { error = "the match has ended"; return null; }
        if (freeForAll) team = TeamType.Neutral;
        else if (team is not (TeamType.Team1 or TeamType.Team2)) { error = "team must be 1 or 2"; return null; }
        var hero = Databases.Catalogue.GetCard<CardUnit>(heroKey);
        if (hero?.Data is not UnitDataPlayer data || data.Gears is not { Count: > 0 }) { error = "not a hero: " + heroKey; return null; }
        if (_bots.Count >= 10) { error = "bot limit reached (10)"; return null; }
        if (BotProfiles.File.Rules.Count == 0) { error = "hero profiles not loaded: " + (BotProfiles.LoadError ?? BotProfiles.DefaultPath); return null; }

        var playerId = FirstBotPlayerId + (uint)Interlocked.Increment(ref _botCounter);
        var name = "[BOT] " + (hero.Name?.Text ?? hero.Id ?? "Hero").Split(' ', 2)[0].Trim('\'', '"');
        var occupied = _playerLobbyInfo.Values.Select(p => p.Nickname).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var available = _botNames.Where(n => !occupied.Contains(n) && !occupied.Contains("[BOT] " + n)).ToArray();
        if (available.Length > 0) name = "[BOT] " + available[Random.Shared.Next(available.Length)];
        var devices = new Dictionary<int, Key>();
        var deviceLevels = new Dictionary<Key, int>();   // the build path reads a level for every device group
        if (data.DefaultDevices != null)
            for (var i = 0; i < data.DefaultDevices.Count && i < 8; i++)
            {
                devices[i + 1] = data.DefaultDevices[i];
                if (Databases.Catalogue.GetCard<CardDevice>(data.DefaultDevices[i]) is { } deviceCard) deviceLevels[deviceCard.GroupKey] = 1;
            }
        // The hero block (the hero's first special device: Tony's turret, Vander's tesla coil, Sweet Science's gravity
        // well, Sarge's C4, Kira's portal, Cogwheel's mortar for his volley, Juan's nest for his vanish) in the next
        // free slot; the builder places it where it does its job.
        if (data.SpecialDevices is { Count: > 0 } specials && devices.Count < 8 && !devices.ContainsValue(specials[0]) &&
            Databases.Catalogue.GetCard<CardDevice>(specials[0]) is { } special)
        {
            devices[devices.Count + 1] = specials[0];
            deviceLevels[special.GroupKey] = 1;
        }
        var lobby = new PlayerLobbyState
        {
            PlayerId = playerId, SteamId = null, Nickname = name, SquadId = null, Role = PlayerRoleType.None, PlayerLevel = 1,
            SelectedBadges = new Dictionary<BadgeType, List<Key>>(), Team = team, Hero = heroKey, Devices = devices,
            Perks = Databases.Catalogue.All.OfType<CardPerk>()
                .Where(perk => perk.Scope == ScopeType.Public && LoadoutRules.CanUsePerk(heroKey, perk.Key))
                .GroupBy(perk => perk.SlotType)
                .Select(slot => Random.Shared.GetItems(slot.Select(perk => perk.Key).ToArray(), 1)[0]).ToList(),
            RestrictedHeroes = [], SkinKey = data.Skins is { Count: > 0 } skins ? skins[0] : Key.None, Ready = true, CanLoadout = true,
            Status = LobbyStatus.Online, LookingForFriends = false, DeviceLevels = deviceLevels
        };
        var service = BotServiceZone.Create();
        _playerLobbyInfo[playerId] = lobby;
        JoinedInProgressAsParticipant(playerId, lobby, service);
        var unit = CreatePlayerUnit(playerId, service);
        if (unit == null)
        {
            _playerLobbyInfo.TryRemove(playerId, out _);
            error = "could not create the bot's hero";
            return null;
        }
        unit.ZoneService = service;
        var bot = new ServerBot(playerId, heroKey, team, name, (int)playerId) { FreeForAll = freeForAll };
        bot.Builder.OnEvent = e => Log.Info(LogCat.Match, $"Server bot {name} build: {e}");
        bot.OnEvent = e => Log.Info(LogCat.Match, $"Server bot {name}: {e}");
        _bots[playerId] = bot;
        PublishBotLoadouts();
        Log.Info(LogCat.Match, $"Server bot added: {name} ({heroKey}) team={team} player={playerId} unit={unit.Id} zone={DiagnosticName}");
        if (standIn) return bot;
        if (!_botsPlayed && UsesPersonalMmr)
        {
            Log.Info(LogCat.Match, $"Server bots joined a rated match: it will be saved unrated (zone {DiagnosticName})");
            foreach (var human in _playerLobbyInfo.Keys.Where(id => !IsBotPlayer(id)))
                Databases.RegionServerDatabase.GetPlayerService(human)?.SendNotification(new NotificationZeus
                    { Text = "Bots joined this match. It will not change anyone's rating." });
        }
        _botsPlayed = true;
        return bot;
    }

    // add_bot <hero card id> [1|2] and remove_bots, from an admin (ServiceDebug checks the role) who plays here or
    // watches as a spectator. Without a team the bot joins the requester's enemy, or for a spectator the smaller team.
    public void ReceivedBotCommand(uint playerId, Unit? requester, string command, IReadOnlyList<string> args)
    {
        string text;
        if (command == "add_bot" && args.Count is 1 or 2)
        {
            var team = args.Count == 2 ? (args[1] == "2" ? TeamType.Team2 : TeamType.Team1)
                : requester == null ? SmallerTeam()
                : requester.Team == TeamType.Team1 ? TeamType.Team2 : TeamType.Team1;
            var bot = AddBot(Catalogue.Key(args[0]), team, out var botError);
            Log.Info(LogCat.Match, (bot != null ? $"add_bot {args[0]} -> {bot.Name} team {bot.Team}" : $"add_bot {args[0]} refused: {botError}") +
                                   $" (by player {playerId}{(requester == null ? ", spectating" : "")})");
            text = bot == null ? $"Bot not added: {botError}."
                : bot.FreeForAll ? $"Added {bot.Name} to the deathmatch."
                : $"Added {bot.Name} to team {(team == TeamType.Team1 ? 1 : 2)}.";
        }
        else if (command == "remove_bots")
        {
            var removed = RemoveBots();
            Log.Info(LogCat.Match, $"remove_bots removed {removed} (by player {playerId}{(requester == null ? ", spectating" : "")})");
            text = $"Removed {removed} bot{(removed == 1 ? "" : "s")}.";
        }
        else return;
        Databases.RegionServerDatabase.GetPlayerService(playerId)?.SendNotification(new NotificationZeus { Text = text });
    }

    // Fill bots (custom game setting): once the build phase starts, each team is kept at the lobby's team size with
    // bots, checked every second against the lobby roster. A player who joins a team takes a bot's seat (the bot of
    // the class furthest above the team's line-up leaves); a player who leaves the lobby is replaced by a bot of the
    // class furthest below it (BotTeamComp). Players' classes come from the heroes they play here.
    public bool FillBotsEnabled => _gameInitiator is CustomGamePlayerGroup { GameInfo.FillBots: true };
    private long _lastFillCheck;
    public int FillAdded, FillRemoved;

    private void TickFillBots()
    {
        if (!FillBotsEnabled || HasEnded || _zoneData.MatchEnded ||
            _zoneData.Phase.PhaseType is ZonePhaseType.Waiting or ZonePhaseType.TutorialInit) return;
        var now = Stopwatch.GetTimestamp();
        if (_lastFillCheck != 0 && Stopwatch.GetElapsedTime(_lastFillCheck, now).TotalSeconds < 1) return;
        _lastFillCheck = now;
        ReconcileFillBots();
    }

    public void ReconcileFillBots()
    {
        if (_gameInitiator is not CustomGamePlayerGroup custom) return;
        var teamSize = Math.Max(1, custom.GameInfo.MaxPlayers / 2);
        var roster = custom.PlayersSnapshot();
        TeamType TeamOf(CustomGamePlayer p) => _playerLobbyInfo.TryGetValue(p.Id, out var l) ? l.Team : p.Team;
        int left = roster.Count(p => TeamOf(p) == TeamType.Team1);
        int right = roster.Count(p => TeamOf(p) == TeamType.Team2);
        int leftBots = 0, rightBots = 0;
        for (int i = 0; i < custom.GameInfo.BotLimit; i++)
        {
            if (left + leftBots >= teamSize && right + rightBots >= teamSize) break;
            if (left + leftBots <= right + rightBots) leftBots++;
            else rightBots++;
        }
        BotTeamComp.HeroClass? ClassOf(uint id) => _playerLobbyInfo.TryGetValue(id, out var lobby) ? BotTeamComp.ClassOf(lobby.Hero) : null;
        foreach (var team in new[] { TeamType.Team1, TeamType.Team2 })
        {
            // A player's team in the match (team switching may have moved them), else the lobby's.
            var humans = roster.Where(p => TeamOf(p) == team).Select(p => p.Id).ToList();
            var humanClasses = humans.Select(ClassOf).ToList();
            var want = team == TeamType.Team1 ? leftBots : rightBots;
            for (var guard = 0; guard < 10; guard++)
            {
                var bots = _bots.Values.Where(b => b.Team == team).OrderBy(b => b.PlayerId).ToList();
                var botClasses = bots.Select(b => ClassOf(b.PlayerId)).ToList();
                if (bots.Count > want)
                {
                    var leaving = bots[BotTeamComp.BotToRemove(humanClasses, botClasses, teamSize)];
                    RemoveBot(leaving.PlayerId);
                    FillRemoved++;
                    Log.Info(LogCat.Match, $"Fill bots: {leaving.Name} leaves {team} for a player ({humans.Count} players, {bots.Count - 1} bots, zone {DiagnosticName})");
                }
                else if (bots.Count < want && _bots.Count < 10)
                {
                    var cls = BotTeamComp.NextBot(humanClasses, botClasses, teamSize);
                    var taken = humans.Concat(bots.Select(b => b.PlayerId))
                        .Select(id => _playerLobbyInfo.TryGetValue(id, out var l) ? l.Hero : Key.None).ToList();
                    // A seat a player just left goes to a bot playing their hero; otherwise the line-up decides.
                    Key? vacated = _vacatedHeroes.TryGetValue(team, out var queue) && queue.Count > 0 ? queue.Dequeue() : null;
                    if ((vacated ?? BotTeamComp.PickHero(cls, taken, Random.Shared)) is not { } hero) return;
                    var bot = AddBot(hero, team, out var error);
                    if (bot == null) { Log.Warn(LogCat.Match, $"Fill bots: could not add a {cls} bot to {team}: {error}"); return; }
                    FillAdded++;
                    Log.Info(LogCat.Match, $"Fill bots: {bot.Name} ({cls}) joins {team} ({humans.Count} players, {bots.Count + 1} bots, zone {DiagnosticName})");
                }
                else break;
            }
        }
    }

    // Stand-ins: in a casual match, or a custom game with fill bots, a player who leaves the running match is
    // replaced by a bot on their team playing their hero. A first-time backfill player takes the oldest stand-in's
    // seat on their team; a player who returns takes back their own. (With fill bots the roster check places and
    // removes the seat: the leaver's hero is queued for it here.) Stand-ins keep a casual match rated: the seat is
    // the leaver's, and the MMR leaver penalty still applies to them.
    private readonly Dictionary<uint, uint> _standIns = new();                 // bot player id -> player it replaced
    private readonly Dictionary<TeamType, Queue<Key>> _vacatedHeroes = new();
    private readonly HashSet<uint> _backfillSeated = [];
    public int StandInsAdded, StandInsReturned;
    public IReadOnlyDictionary<uint, uint> StandIns => _standIns;

    private bool StandInsEnabled => IsCasualGame || FillBotsEnabled;
    private bool MatchRunning => !HasEnded && !_zoneData.MatchEnded &&
                                 _zoneData.Phase.PhaseType is not (ZonePhaseType.Waiting or ZonePhaseType.TutorialInit);

    // Called first in PlayerLeft, on the zone queue.
    private void StandInFor(uint playerId)
    {
        if (IsBotPlayer(playerId) || !StandInsEnabled || !MatchRunning || _gameInitiator.IsPlayerSpectator(playerId)) return;
        if (!_playerIdToUnitId.ContainsKey(playerId) && !_zoneData.PlayerStats.ContainsKey(playerId)) return;   // already gone
        if (!_playerLobbyInfo.TryGetValue(playerId, out var lobby) || lobby.Team is not (TeamType.Team1 or TeamType.Team2)) return;
        if (FillBotsEnabled)
        {
            if (!_vacatedHeroes.TryGetValue(lobby.Team, out var queue)) _vacatedHeroes[lobby.Team] = queue = new Queue<Key>();
            queue.Enqueue(lobby.Hero);
            return;
        }
        var bot = AddBot(lobby.Hero, lobby.Team, out var error, standIn: true);
        if (bot == null) { Log.Info(LogCat.Match, $"Stand-in for player {playerId} not added: {error}"); return; }
        _standIns[bot.PlayerId] = playerId;
        StandInsAdded++;
        Log.Info(LogCat.Match, $"Stand-in: {bot.Name} takes over player {playerId}'s seat on {lobby.Team} (zone {DiagnosticName})");
    }

    // Called when a player (not a bot) joins the running match.
    private void ReturnSeat(uint playerId, TeamType team)
    {
        if (IsBotPlayer(playerId) || _standIns.Count == 0) return;
        uint? seat = _standIns.Where(kv => kv.Value == playerId).Select(kv => (uint?)kv.Key).FirstOrDefault();
        if (seat == null && _gameInitiator.IsPlayerBackfill(playerId) && _backfillSeated.Add(playerId))
            seat = _standIns.Keys.Where(id => _bots.TryGetValue(id, out var b) && b.Team == team).OrderBy(id => id).Select(id => (uint?)id).FirstOrDefault();
        if (seat is not { } botId) return;
        var replaced = _standIns[botId];
        _standIns.Remove(botId);
        var name = _bots.TryGetValue(botId, out var standIn) ? standIn.Name : botId.ToString();
        RemoveBot(botId);
        StandInsReturned++;
        Log.Info(LogCat.Match, $"Stand-in: {name} leaves {team} for player {playerId}{(replaced == playerId ? " (back)" : " (backfill)")} (zone {DiagnosticName})");
    }

    private void RemoveBot(uint id)
    {
        _standIns.Remove(id);
        if (!_bots.Remove(id)) return;
        _botMotion.Remove(id);
        PlayerLeft(id, KickReason.MatchQuit);
        _playerLobbyInfo.TryRemove(id, out _);
        PublishBotLoadouts();
    }

    public int RemoveBots()
    {
        _standIns.Clear();
        var ids = _bots.Keys.ToList();
        foreach (var id in ids)
        {
            _bots.Remove(id);
            _botMotion.Remove(id);
            PlayerLeft(id, KickReason.MatchQuit);
            _playerLobbyInfo.TryRemove(id, out _);
        }
        if (ids.Count > 0) PublishBotLoadouts();
        return ids.Count;
    }

    // A dead bot respawns where a player would choose to: its team's free spawn nearest the team's front cube (the one
    // that can be damaged now), a respawn point device built near it before the base. A player picks on the death
    // screen; a bot has none, so it always came back at the base.
    private double _nextBotSpawnChoice;
    internal int BotSpawnChoices;

    private void ChooseBotSpawns()
    {
        var now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        if (now < _nextBotSpawnChoice || _gameInitiator is WaitingArenaInitiator) return;
        _nextBotSpawnChoice = now + 0.5f;
        foreach (var bot in _bots.Values)
        {
            if (bot.FreeForAll || GetPlayerFromPlayerId(bot.PlayerId) is not { IsDead: true } hero) continue;
            if (BotSpawnFor(hero.Team) is not { } best) continue;
            _zoneData.PlayerSpawnPoints.TryGetValue(bot.PlayerId, out var current);
            if (current == best) continue;
            ReceivedSelectSpawnPoint(bot.PlayerId, best);
            BotSpawnChoices++;
        }
    }

    private bool AvailableBotSpawn(SpawnPoint point, TeamType team) =>
        point.Team == team && point.Lock == SpawnPointLockType.Free && !_rallyPlayers.ContainsKey(point.Id) &&
        (_mapSpawnPoints.ContainsKey(point.Id) || _playerSpawnPoints.TryGetValue(point.Id, out var device) && !device.IsDead);

    // A device can disappear or become blocked after the last bot selection pass.
    // Resolve it on the respawn tick without changing a player's choice or restarting the timer.
    private SpawnPoint? SelectedSpawnForRespawn(uint playerId, TeamType team)
    {
        var selected = _zoneData.PlayerSpawnPoints.GetValueOrDefault(playerId) is uint id
            ? _zoneData.SpawnPoints.GetValueOrDefault(id) : null;
        if (!_bots.TryGetValue(playerId, out var bot) || bot.FreeForAll || _gameInitiator is WaitingArenaInitiator ||
            _zoneData.MatchCard.Data?.Type == BaseTypes.MatchType.TimeTrial)
            return selected;
        if (selected != null && AvailableBotSpawn(selected, team)) return selected;
        if (BotSpawnFor(team) is not uint replacement) return null;
        ReceivedSelectSpawnPoint(playerId, replacement);
        BotSpawnChoices++;
        return _zoneData.SpawnPoints[replacement];
    }

    internal uint? BotSpawnFor(TeamType team)
    {
        var cube = ((IBotZone)this).ExposedObjectives(team).FirstOrDefault()
                   ?? ((IBotZone)this).Objectives().FirstOrDefault(o => o.Team == team);
        var available = _zoneData.SpawnPoints.Values.Where(sp => AvailableBotSpawn(sp, team));
        if (cube == null)
        {
            var home = _defaultSpawnId[(int)team];
            return available.OrderByDescending(sp => sp.Id == home).FirstOrDefault()?.Id;
        }
        var at = BotBuilder.FootprintCentre(cube);
        return available.MinBy(sp => System.Numerics.Vector3.DistanceSquared(sp.Pos, at))?.Id;
    }

    private List<PlayerLobbyState> BotLoadouts() => _bots.Keys.Select(id => _playerLobbyInfo[id]).ToList();

    private void PublishBotLoadouts() => _serviceZone.SendUpdateZone(new ZoneUpdate { BotLoadouts = BotLoadouts() });

    // Called on the zone queue after each game tick.
    private void TickBots()
    {
        TickFillBots();
        if (!HasEnded && !_zoneData.MatchEnded)
        {
            var deviceStart = Stopwatch.GetTimestamp();
            TickBotDeviceFalls();
            TickBotDeviceWeapons();
            _botDeviceMs += Stopwatch.GetElapsedTime(deviceStart).TotalMilliseconds;
        }
        if (_bots.Count == 0) { _lastBotTick = 0; return; }
        var now = Stopwatch.GetTimestamp();
        var dt = _lastBotTick == 0 ? TickRate / 1000f : (float)Stopwatch.GetElapsedTime(_lastBotTick, now).TotalSeconds;
        _lastBotTick = now;
        dt = Math.Clamp(dt, 0.005f, 0.25f);
        if (HasEnded || _zoneData.MatchEnded) return;
        var report = Stopwatch.GetElapsedTime(_lastBotReport, now).TotalSeconds >= 10;
        if (report)
        {
            if (_botTicks > 0)
            {
                _botCost.Clear();
                foreach (var b in _bots.Values) { b.Cost.AddTo(_botCost); b.Cost.Clear(); }
                Log.Info(LogCat.Match, $"Server bots: {_bots.Count} bots, tick {_botTickMs / _botTicks:0.000} ms average, " +
                                       $"{_botTickMaxMs:0.000} ms max over {_botTicks} ticks (zone {DiagnosticName}); " +
                                       $"window totals: bots {_botTickMs:0.0} ms ({_botCost.Describe()}), devices {_botDeviceMs:0.0} ms");
            }
            _botTickMs = _botTickMaxMs = _botDeviceMs = 0; _botTicks = 0;
            _lastBotReport = now;
        }
        ChooseBotSpawns();
        var tickStart = Stopwatch.GetTimestamp();
        // Route planning budget for this tick; the bot that ticks first rotates, so no bot always plans last.
        _routeZoneLeft = RouteExpansionsPerTick;
        var order = _bots.Values.ToList();
        if (order.Count > 1)
        {
            var first = (int)(_botRotation++ % (uint)order.Count);
            order = order.Skip(first).Concat(order.Take(first)).ToList();
        }
        foreach (var bot in order)
        {
            _routeBotLeft = RouteExpansionsPerBot;
            _routeBudgeted = true;
            var botStart = Stopwatch.GetTimestamp();
            var before = _botCostBefore;
            bot.Cost.Ms.CopyTo(before, 0);
            try { bot.Tick(this, dt); bot.ConsecutiveFailures = 0; }
            catch (Exception e)
            {
                // A fault that repeats every tick must not flood the log (20 lines a second per bot): the first is
                // logged in full, then a count every 10 s; a bot failing 200 ticks in a row (10 s) is removed.
                bot.Failures++; bot.ConsecutiveFailures++;
                if (bot.ConsecutiveFailures >= 200)
                {
                    Log.Error(LogCat.Match, $"Server bot {bot.Name} removed after {bot.ConsecutiveFailures} consecutive tick failures: {e.GetType().Name}: {e.Message}");
                    RemoveBot(bot.PlayerId);
                }
                else if (bot.Failures == 1) { Log.Error(LogCat.Match, $"Server bot {bot.Name} tick failed: {e}"); bot.LastFailureLog = now; }
                else if (Stopwatch.GetElapsedTime(bot.LastFailureLog, now).TotalSeconds >= 10)
                {
                    Log.Error(LogCat.Match, $"Server bot {bot.Name} tick failed again ({bot.Failures} in total): {e.GetType().Name}: {e.Message}");
                    bot.LastFailureLog = now;
                }
                continue;
            }
            // One bot's tick over 50 ms is named with where it went, so a spike the 10 s average hides can be traced.
            var botMs = Stopwatch.GetElapsedTime(botStart).TotalMilliseconds;
            if (botMs >= SlowBotTickMs)
            {
                var parts = string.Join(", ", Enum.GetValues<BotCost.Part>().Select(part => $"{part} {bot.Cost.Ms[(int)part] - before[(int)part]:0.0}"));
                Log.Info(LogCat.Perf, $"Slow bot tick: {bot.Name} {botMs:0.0} ms ({parts} ms), mode {bot.LastMode}, zone {DiagnosticName}");
            }
            if (!report) continue;
            var unit = ((IBotZone)this).PlayerUnit(bot.PlayerId);
            Log.Info(LogCat.Match, $"Server bot {bot.Name}: mode={bot.LastMode} shots={bot.Shots} hits={bot.Hits} moves={bot.Moves} " +
                $"plans={bot.Plans} reactions={bot.Reactions} sprint={bot.Sprinting} shoved={bot.Shoved} teleports={bot.Teleports} climbs={bot.Climbs} unsticks={bot.Unsticks} objectiveHits={bot.ObjectiveShots} stationPlans={bot.StationPlans} retreats={bot.Retreats}{(bot.Retreating ? "(now)" : "")} treeCuts={bot.TreeCuts}{(bot.Cutting ? "(now)" : "")} felled={bot.TreesFelled} standing={bot.TreesStanding} switches={bot.GearSwitches} reloads={bot.Reloads} channels={bot.Channels} pulses={bot.Pulses} orbs={bot.Orbs} dashes={bot.Dashes}/{bot.DashTries} refused={bot.DashRefused} dashHits={bot.DashHits} allyHits={bot.AllyHits} health={(unit == null ? "none" : unit.HealthPercentage.ToString("0.00"))} " +
                $"dead={unit?.IsDead} pos={unit?.Transform.Position}" +
                (bot.Builder.Planned ? $" build[{bot.Builder.Summary()}] last: {bot.Builder.LastEvent}" : ""));
        }
        _routeBudgeted = false;
        var spent = Stopwatch.GetElapsedTime(tickStart).TotalMilliseconds;
        _botTickMs += spent; _botTicks++;
        if (spent > _botTickMaxMs) _botTickMaxMs = spent;
    }

    // Bot route planning budget (2026-12-09). Route search was most of the bot tick, and a failed search (~90k
    // expansions, ~300 ms on the live 2-vCPU VPS) or several at once froze the zone for up to 2.8 s and slowed the
    // server's other matches. Each tick the zone's bots share RouteExpansionsPerTick expansions, at most
    // RouteExpansionsPerBot each; a search that runs out continues next tick (BotGrid.RouteSearch). At ~3.3 µs an
    // expansion on the VPS that bounds route planning near 10 ms a tick per zone.
    internal const int RouteExpansionsPerTick = 3000, RouteExpansionsPerBot = 1000;
    private const double SlowBotTickMs = 50;
    private readonly double[] _botCostBefore = new double[BotCost.Parts];
    private int _routeZoneLeft, _routeBotLeft;
    private bool _routeBudgeted;
    private uint _botRotation;

    int IBotZone.RouteBudget => _routeBudgeted ? Math.Min(_routeZoneLeft, _routeBotLeft) : int.MaxValue;

    void IBotZone.SpendRoute(int expansions)
    {
        if (!_routeBudgeted) return;
        _routeZoneLeft -= expansions; _routeBotLeft -= expansions;
    }

    // IBotZone ---------------------------------------------------------------------------------------------------

    MapBinary IBotZone.Map => MapBinary;

    Unit? IBotZone.PlayerUnit(uint playerId) =>
        _playerIdToUnitId.TryGetValue(playerId, out var unitId) && _playerUnits.TryGetValue(unitId, out var unit) ? unit : null;

    IEnumerable<Unit> IBotZone.LivingHeroes() => _playerUnits.Values.Where(u => u is { IsDead: false, IsActive: true, AdminSpectatorEntity: false });

    IEnumerable<Unit> IBotZone.LivingTargets(TeamType enemyOf) =>
        _units.Values.Where(u => !u.IsDead && u.IsActive && u.Team != enemyOf && u.Team != TeamType.Neutral && !u.AdminSpectatorEntity &&
                                 (u.PlayerId != null || u.IsHeroPracticeTarget));

    // Deathmatch: every other living hero (all are Neutral on the wire) and practice targets.
    IEnumerable<Unit> IBotZone.FreeForAllTargets(uint playerId) =>
        _units.Values.Where(u => !u.IsDead && u.IsActive && !u.AdminSpectatorEntity &&
                                 (u.PlayerId != null && u.PlayerId != playerId || u.IsHeroPracticeTarget && u.OwnerPlayerId != playerId));

    IEnumerable<Unit> IBotZone.EnemyObjectives(TeamType enemyOf) =>
        _units.Values.Where(u => !u.IsDead && u.Team != enemyOf && u.Team != TeamType.Neutral &&
                                 u.UnitCard?.Health?.Health?.HealthType == HealthType.Objective);

    bool IBotZone.CombatAllowed => _zoneData.Phase.PhaseType is ZonePhaseType.Assault or ZonePhaseType.Assault2 or ZonePhaseType.SuddenDeath;

    void IBotZone.Move(uint unitId, ulong time, ZoneTransform transform) => ReceivedMoveRequest(unitId, time, transform);
    void IBotZone.SwitchGear(uint playerId, Key gearKey) => ReceivedSwitchGearRequest(0, playerId, gearKey, BotServiceZone.Create());
    void IBotZone.Cast(uint playerId, CastData cast) => ReceivedCastRequest(playerId, cast);
    void IBotZone.CreateProjectile(ulong shotId, ProjectileInfo info) => ReceivedProjCreateRequest(shotId, info, null);
    void IBotZone.Hit(ulong time, ulong shotId, HitData hit) => ReceivedHit(time, new Dictionary<ulong, HitData> { [shotId] = hit });
    void IBotZone.DropProjectile(ulong shotId) => ReceivedProjDropRequest(shotId);
    void IBotZone.StartReload(uint playerId) => ReceivedStartReloadRequest(0, playerId, BotServiceZone.Create());
    void IBotZone.FinishReload(uint playerId)
    {
        ReceivedReloadRequest(0, playerId, BotServiceZone.Create());
        ReceivedReloadEndRequest(playerId);
    }
    void IBotZone.StartChannel(uint playerId, ChannelData channel) => ReceivedCreateChannelRequest(0, playerId, channel, BotServiceZone.Create());
    void IBotZone.EndChannel(uint playerId) => ReceivedEndChannelRequest(playerId);
    IEnumerable<Unit> IBotZone.OwnedUnitProjectiles(uint playerId) =>
        _units.Values.Where(u => u.OwnerPlayerId == playerId && u.ProjectileUnitData != null && !u.IsDead);
    void IBotZone.UnitProjectileHit(uint unitId, HitData hit) => ReceivedUnitProjectileHit(unitId, hit);
    bool IBotZone.BuildAllowed => _zoneData.Phase.PhaseType is ZonePhaseType.Build or ZonePhaseType.Build2;
    ZonePhaseType IBotZone.Phase => _zoneData.Phase.PhaseType;
    CardMatch? IBotZone.Match => _zoneData.MatchCard;
    IEnumerable<Unit> IBotZone.Objectives() =>
        _units.Values.Where(u => !u.IsDead && u.UnitCard?.Health?.Health?.HealthType == HealthType.Objective);
    // The objective shield rule (DoesObjBuffApply): only the cube at the front of the team's line queue takes damage.
    IEnumerable<Unit> IBotZone.ExposedObjectives(TeamType team) =>
        _units.Values.Where(u => !u.IsDead && u.Team == team && u.UnitCard?.Health?.Health?.HealthType == HealthType.Objective &&
                                 !DoesObjBuffApply(team, u.UnitCard.Labels ?? []));
    IEnumerable<Unit> IBotZone.TeamDevices(TeamType team) =>
        _units.Values.Where(u => u.Team == team && u.OwnerPlayerId != null && u.PlayerId == null && !u.IsDead && u.ProjectileUnitData == null);
    IEnumerable<Unit> IBotZone.OwnedUnits(uint playerId) =>
        _units.Values.Where(u => u.OwnerPlayerId == playerId && u.PlayerId == null && !u.IsDead && u.ProjectileUnitData == null);
    bool IBotZone.UnitInCell(int x, int y, int z) =>
        _unitOctree.GetColliding(new BoundingBoxEx(new System.Numerics.Vector3(x + 0.5f, y + 0.5f, z + 0.5f),
            System.Numerics.Vector3.One - UnitSizeHelper.ImprecisionVector)).Any(u => !u.IsDead);
    // Sends a build preview (the ghost other players see at the cell being built) to the connected clients.
    public Action<uint, uint, bool, BuildInfo>? BuildPreviewSender { get; set; }

    // As GameInstance.BuildRequest does for a client: the start is broadcast with the ghost preview, so others see
    // the bot's device under construction for its build time instead of popping in at the hit.
    void IBotZone.StartBuild(uint playerId, BuildInfo info)
    {
        ReceivedBuildRequest(0, playerId, info, BotServiceZone.Create());
        if (TryBeginBuildPreview(playerId, info, out var unitId, out var generation))
            BuildPreviewSender?.Invoke(unitId, generation, true, info);
    }
    void IBotZone.CancelBuild(uint playerId) => ReceivedCancelBuildRequest(playerId);
    IEnumerable<Unit> IBotZone.Blockbusters() =>
        _units.Values.Where(u => !u.IsDead && u.IsActive && u.PickupUnitData == null &&
                                 u.UnitCard?.Health?.Health?.HealthType == HealthType.Objective &&
                                 u.UnitCard.Labels?.Contains(UnitLabel.SupplyBlockbuster) == true);
    IEnumerable<Unit> IBotZone.Obstacles() =>
        _units.Values.Where(u => !u.IsDead && u.PickupUnitData == null &&
                                 (u.UnitCard?.BlockMovement == true || u.UnitCard?.Health?.Health?.HealthType == HealthType.Objective));
    IEnumerable<float> IBotZone.Barriers() =>
        GetBarriersForPhase(_zoneData.Phase.PhaseType).Select(l => _zoneData.MapData.GetBarrier(l)).OfType<float>();
    IEnumerable<Unit> IBotZone.Pickups() => _units.Values.Where(u => !u.IsDead && u.IsActive && u.PickupUnitData != null && u.CanPickUp);
    void IBotZone.Pickup(uint playerId, uint pickupId) => ReceivedPickup(playerId, pickupId);
    bool IBotZone.CastAbility(uint playerId, AbilityCastData cast)
    {
        // The reply goes to the client's rpc (SendCastAbility); the bot reads it from a recording channel instead.
        var accepted = false;
        var service = DispatchProxy.Create<IServiceZone, BotRecordingServiceZone>();
        ((BotRecordingServiceZone)(object)service).OnCall = (name, args) =>
        {
            if (name == nameof(IServiceZone.SendCastAbility) && args is [_, bool ok, ..]) accepted = ok;
        };
        ReceivedAbilityCastRequest(0, playerId, cast, service);
        return accepted;
    }
    bool IBotZone.AbilityReady(uint playerId) =>
        _playerIdToUnitId.TryGetValue(playerId, out var unitId) && _playerUnits.TryGetValue(unitId, out var unit) && ValidateAbility(unit);
    void IBotZone.ToolFire(uint playerId, byte toolIndex)
    {
        if (_playerIdToUnitId.TryGetValue(playerId, out var unitId))
            ReceivedEventBroadcast(playerId, new ZoneEventToolFire { UnitId = unitId, ToolIndex = toolIndex });
    }
    void IBotZone.ToolHold(uint playerId, byte toolIndex, bool active)
    {
        if (_playerIdToUnitId.TryGetValue(playerId, out var unitId))
            ReceivedEventBroadcast(playerId, new ZoneEventToolHold { UnitId = unitId, ToolIndex = toolIndex, Active = active });
    }
    void IBotZone.ToolFireLoop(uint playerId, byte toolIndex, bool active)
    {
        if (_playerIdToUnitId.TryGetValue(playerId, out var unitId))
            ReceivedEventBroadcast(playerId, new ZoneEventToolFireLoop { UnitId = unitId, ToolIndex = toolIndex, Active = active });
    }
    void IBotZone.DashChargeStart(uint playerId, byte toolIndex) => ReceivedDashChargeStartRequest(playerId, toolIndex);
    bool? IBotZone.DashChargeEnd(uint playerId, byte toolIndex)
    {
        // The reply goes to the client's rpc; the bot reads the outcome from a recording channel instead.
        var reply = new BotDashReply();
        ReceivedDashChargeEndRequest(0, playerId, toolIndex, reply.Service);
        return reply.Max;
    }
    bool IBotZone.DashCast(uint playerId, byte toolIndex)
    {
        // Accepted casts pay ammo (when the tool uses any) and broadcast the cast.
        var unit = ((IBotZone)this).PlayerUnit(playerId);
        var ammo = unit?.CurrentGear?.GetTool(toolIndex)?.GetAmmoData();
        var before = ammo == null ? 0f : ammo.Mag + ammo.Pool;
        var paysAmmo = unit?.CurrentGear?.GetTool(toolIndex)?.Tool?.Ammo?.Rate is > 0f && ammo != null;
        ReceivedDashCastRequest(playerId, toolIndex);
        return !paysAmmo || ammo!.Mag + ammo.Pool < before;
    }
    void IBotZone.DashHit(uint playerId, byte toolIndex, HitData hit) => ReceivedDashHitRequest(playerId, toolIndex, hit);
}

// Records the dash charge reply a client would receive (SendDashEndChargeSuccess / Fail).
public class BotDashReply
{
    public bool? Max { get; private set; }
    public IServiceZone Service { get; }

    public BotDashReply()
    {
        Service = DispatchProxy.Create<IServiceZone, BotRecordingServiceZone>();
        ((BotRecordingServiceZone)(object)Service).OnCall = (name, args) =>
        {
            if (name == nameof(IServiceZone.SendDashEndChargeSuccess) && args is [_, bool max, ..]) Max = max;
        };
    }
}

public class BotRecordingServiceZone : DispatchProxy
{
    public Action<string, object?[]>? OnCall { get; set; }

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        if (targetMethod != null) OnCall?.Invoke(targetMethod.Name, args ?? []);
        var type = targetMethod?.ReturnType;
        return type == null || type == typeof(void) || !type.IsValueType ? null : Activator.CreateInstance(type);
    }
}

// The zone channel of a bot: everything sent to "its client" is discarded.
public class BotServiceZone : DispatchProxy
{
    public static IServiceZone Create() => DispatchProxy.Create<IServiceZone, BotServiceZone>();

    protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
    {
        var type = targetMethod?.ReturnType;
        return type == null || type == typeof(void) || !type.IsValueType ? null : Activator.CreateInstance(type);
    }
}
