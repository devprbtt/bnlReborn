using System.Collections.Concurrent;
using System.Numerics;
using System.Timers;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Servers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Service;
using BNLReloadedServer.Logging;
using Moserware.Skills;
using NetCoreServer;
using Timer = System.Timers.Timer;
using MatchType = BNLReloadedServer.BaseTypes.MatchType;

namespace BNLReloadedServer.Database;

public partial class GameInstance : IGameInstance
{
    private const int FriendlyReconnectGraceSeconds = Reputation.ReconnectSeconds;

    private class MatchConnectionInfo(Guid guid, Guid regionGuid, TeamType team, ulong? squadId)
    {
        public Guid Guid { get; set; } = guid;
        public Guid RegionGuid { get; set; } = regionGuid;
        public TeamType Team { get; } = team;
        public ZoneLoadStage LoadStage { get; set; } = ZoneLoadStage.None;
        public ulong? TimeAssaultReadyToken { get; set; }
        public ulong? SquadId { get; } = squadId;
    }

    private AsyncTaskTcpServer Server { get; }

    public string GameInstanceId { get; }

    private IGameInitiator GameInitiator { get; }

    public bool IsStarted { get; private set; }
    public long StartedAt { get; private set; }
    public bool? HasEnded => Zone?.HasEnded;

    private Key MatchKey { get; set; }
    private MapInfo? MapInfo { get; set; }
    private MapData? MapData { get; set; }

    internal GameLobby? Lobby { get; set; }

    private GameZone? Zone { get; set; }

    // Load-stage work that arrives while the zone is still being constructed. FIFO, so a
    // restart client's early ZoneReady still runs after its InitZone.
    private readonly ConcurrentQueue<Action> _preZoneActions = new();
    private readonly object _zoneAttachGate = new();
    private bool _zoneRetired;

    private readonly ConcurrentDictionary<uint, MatchConnectionInfo> _connectedUsers = new();

    private readonly ConcurrentDictionary<uint, PlayerLobbyState> _zonePlayerInfo = new();

    private readonly SessionSender _lobbySender;
    private readonly RecordingSender _zoneSender;

    // Removed from during session teardown on arbitrary threads, read from the lobby and zone
    // action queues. Inner dictionaries are built once at registration and only read afterwards.
    private readonly ConcurrentDictionary<Guid, Dictionary<ServiceId, IService>> _services = new();

    private InstanceChatRooms ChatRooms { get; }

    private Timer? _startGameTimer;

    // Set when this instance replaces one the player just restarted out of, so the client
    // freezes the zone it is in instead of bouncing through a main menu load.
    private bool _restartingZone;

    private readonly ConcurrentDictionary<uint, Timer> _disconnectTimers = new();
    private readonly ConcurrentDictionary<uint, byte> _pendingReconnectAnnouncements = new();
    // Only suppress the transport disconnect belonging to an accepted hero-change request.
    private readonly ConcurrentDictionary<uint, Guid> _heroChangeDisconnects = new();

    private readonly IRegionServerDatabase _serverDatabase = Databases.RegionServerDatabase;

    public GameInstance(AsyncTaskTcpServer matchServer, AsyncTaskTcpServer regionServer, string gameInstanceId, IGameInitiator gameInitiator)
    {
        Server = matchServer;
        GameInstanceId = gameInstanceId;
        GameInitiator = gameInitiator;
        _lobbySender = new SessionSender(matchServer);
        _zoneSender = new RecordingSender(new SessionSender(matchServer));
        ChatRooms = CreateChatRooms(regionServer);
    }

    private InstanceChatRooms CreateChatRooms(AsyncTaskTcpServer server)
    {
        var lobbyId = Guid.NewGuid().GetHashCode();
        var instanceId = GameInstanceId.GetHashCode();
        var team1Room = new RoomIdTeam
        {
            InstanceId = instanceId,
            LobbyId = lobbyId,
            Team = TeamType.Team1
        };
        var team2Room = new RoomIdTeam
        {
            InstanceId = instanceId,
            LobbyId = lobbyId,
            Team = TeamType.Team2
        };
        var bothRoom = new RoomIdTeam
        {
            InstanceId = instanceId,
            LobbyId = lobbyId,
            Team = TeamType.Neutral
        };

        var team1ChatRoom = new ChatRoom(team1Room, new SessionSender(server));
        var team2ChatRoom = new ChatRoom(team2Room, new SessionSender(server));
        var bothChatRoom = new ChatRoom(bothRoom, new SessionSender(server));
        return new InstanceChatRooms(team1ChatRoom, team2ChatRoom, bothChatRoom);
    }

    public bool HasLobby() => Lobby != null;

    public bool IsOver() => HasEnded is true;

    public MapInfo? GetMapInfo() => MapInfo;

    public void LinkGuidToPlayer(uint userId, Guid guid, Guid regionGuid)
    {
        CancelDisconnectTimer(userId);
        _heroChangeDisconnects.TryRemove(userId, out _);
        var playerTeam = GameInitiator.GetTeamForPlayer(userId);
        var squadId = _serverDatabase.GetSquadId(userId);
        var isNewConnection = false;
        if (_connectedUsers.TryGetValue(userId, out var connectedUser))
        {
            // Keep queued work bound to its original connection, never a mutable GUID.
            RemoveFromChat(connectedUser);
            _lobbySender.Unsubscribe(connectedUser.Guid);
            _zoneSender.Unsubscribe(connectedUser.Guid);
            if (connectedUser.Guid != guid) _services.TryRemove(connectedUser.Guid, out _);
            _connectedUsers[userId] = new MatchConnectionInfo(guid, regionGuid, playerTeam, squadId);
            if (connectedUser.Guid != guid) Server.FindSession(connectedUser.Guid)?.Disconnect();
        }
        else
        {
            _connectedUsers[userId] = new MatchConnectionInfo(guid, regionGuid, playerTeam, squadId);
            isNewConnection = true;
        }
        if (!_services.TryGetValue(regionGuid, out var svc) ||
            !svc.TryGetValue(ServiceId.ServiceChat, out var service) || service is not IServiceChat chatService) return;
        AddToChat(userId, playerTeam, regionGuid, chatService);

        if (isNewConnection && GameInitiator.IsPlayerSpectator(userId))
        {
            ChatRooms.BothTeamsRoom.SendServiceMessage(CatalogueStringHelper.OnSpectatorEnterChat, false,
                new Dictionary<string, string>
                {
                    { "{spectator}", Databases.PlayerDatabase.GetPlayerName(userId) }
                });
        }
    }

    private void AddToChat(uint userId, TeamType playerTeam, Guid regionGuid, IServiceChat chatService)
    {
        ChatRooms.BothTeamsRoom.AddToRoom(regionGuid, chatService);
        if (GameInitiator.IsPlayerSpectator(userId))
        {
            ChatRooms.Team1Room.AddToRoom(regionGuid, chatService);
            ChatRooms.Team2Room.AddToRoom(regionGuid, chatService);
        }
        else switch (playerTeam)
        {
            case TeamType.Team1:
                ChatRooms.Team1Room.AddToRoom(regionGuid, chatService);
                break;
            case TeamType.Team2:
                ChatRooms.Team2Room.AddToRoom(regionGuid, chatService);
                break;
            case TeamType.Neutral:
            default:
                break;
        }
    }

    public void UserEnteredLobby(uint userId, bool enteringLobby)
    {
        if (!_connectedUsers.TryGetValue(userId, out var value) || Lobby == null) return;
        var addPlayer = enteringLobby && !GameInitiator.IsPlayerSpectator(userId);
        var playerGuid = value.Guid;
        _services.TryGetValue(playerGuid, out var services);
        var lobbyService = services?.TryGetValue(ServiceId.ServiceLobby, out var service) is true
            ? service as IServiceLobby
            : null;

        // The whole entry runs on the lobby queue. Taking the snapshot on the caller's thread raced
        // the queued AddPlayer: a joining client could receive a complete lobby that did not contain
        // itself, which the client treats as fatal (LobbyAlterEgo.GetHero on a missing player) and
        // it then sits at "Loading lobby 100%". Subscribing here, after AddPlayer, also keeps that
        // broadcast from reaching the client before its own snapshot.
        Lobby.EnqueueAction(() =>
        {
            if (!IsCurrentConnection(userId, value)) return;
            if (addPlayer)
            {
                var announcedByClients = Lobby?.GetPlayerLobbyState(userId)?.Status == LobbyStatus.Offline;
                Lobby?.AddPlayer(userId, value.Team, value.SquadId);
                if (IsStarted && !announcedByClients && !_pendingReconnectAnnouncements.ContainsKey(userId))
                {
                    ChatRooms.BothTeamsRoom.SendServiceMessage(CatalogueStringHelper.OnEnterChat, true, new Dictionary<string, string>
                    {
                        { "player_id", userId.ToString() }
                    });
                }
            }

            _lobbySender.Subscribe(playerGuid);
            if (Lobby is { } lobby && lobbyService is not null)
            {
                lobbyService.SendLobbyUpdate(lobby.GetLobbyUpdate(userId));
            }
        });
    }

    private void RemoveFromChat(MatchConnectionInfo? player)
    {
        if (player == null || !_services.TryGetValue(player.RegionGuid, out var svc) ||
            !svc.TryGetValue(ServiceId.ServiceChat, out var service) || service is not IServiceChat chatService) return;
        ChatRooms.BothTeamsRoom.RemoveFromRoom(player.RegionGuid, chatService);
        // Membership may include both teams for a spectator, including custom spectators with a team value.
        ChatRooms.Team1Room.RemoveFromRoom(player.RegionGuid, chatService);
        ChatRooms.Team2Room.RemoveFromRoom(player.RegionGuid, chatService);
    }

    public void PlayerDisconnected(uint userId) => PlayerDisconnected(userId, null);

    private void PlayerDisconnected(uint userId, Guid? expectedSession)
    {
        if (!_connectedUsers.TryGetValue(userId, out var player) ||
            expectedSession.HasValue && player.Guid != expectedSession.Value) return;
        RemoveFromChat(player);
        Lobby?.EnqueueAction(() => _lobbySender.Unsubscribe(player.Guid));
        Zone?.EnqueueAction(() =>
        {
            _zoneSender.Unsubscribe(player.Guid);
            if (IsCurrentConnection(userId, player)) Zone?.PlayerDisconnected(userId);
        });

        var changingHero = ConsumeHeroChangeDisconnect(userId, player.Guid);
        if (!changingHero && !GameInitiator.IsPlayerSpectator(userId) && IsStarted && HasEnded != true &&
            IsCurrentConnection(userId, player) && _pendingReconnectAnnouncements.TryAdd(userId, 0))
        {
            ChatRooms.BothTeamsRoom.SendServiceMessage(CatalogueStringHelper.OnDisconnected, true, new Dictionary<string, string>
            {
                { "player_id", userId.ToString() }
            });
        }

        StartDisconnectTimer(userId);
    }

    private bool ConsumeHeroChangeDisconnect(uint playerId, Guid sessionId) =>
        _heroChangeDisconnects.TryRemove(new KeyValuePair<uint, Guid>(playerId, sessionId));

    private void StartDisconnectTimer(uint userId)
    {
        var ranking = GameInitiator.GetGameMode().GetCard<CardGameMode>()?.Ranking;
        var grace = EffectiveReconnectGraceSeconds(Databases.ConfigDatabase.ReconnectGraceSeconds(), IsStarted, ranking);
        if (grace <= 0) return;

        var timer = new Timer(grace * 1000d) { AutoReset = false };
        timer.Elapsed += (_, _) =>
        {
            CancelDisconnectTimer(userId);
            if (_serverDatabase.IsUserOnline(userId)) return;

            RemovePlayer(userId, KickReason.MatchQuit, disconnected: true);
            _serverDatabase.FreeMatchmakerSlot(userId, GameInstanceId);
            _serverDatabase.RemoveOfflineUser(userId);
        };
        CancelDisconnectTimer(userId);
        _disconnectTimers[userId] = timer;
        timer.Start();
    }

    internal static int EffectiveReconnectGraceSeconds(int configuredSeconds, bool matchStarted,
        GameRankingType? ranking) => matchStarted && ranking is GameRankingType.Friendly or GameRankingType.Ranked
        ? Math.Min(configuredSeconds, FriendlyReconnectGraceSeconds)
        : configuredSeconds;

    private void CancelDisconnectTimer(uint userId)
    {
        if (_disconnectTimers.TryRemove(userId, out var timer))
            timer.Dispose();
    }

    public void DetachFromZoneStreams(uint userId)
    {
        if (_connectedUsers.TryGetValue(userId, out var player)) DetachSession(player.Guid);
    }

    private void DetachSession(Guid sessionId)
    {
        _lobbySender.Unsubscribe(sessionId);
        _zoneSender.Unsubscribe(sessionId);
    }

    public void PlayerLeftInstance(uint userId, KickReason reason) => RemovePlayer(userId, reason, false);

    private void RemovePlayer(uint userId, KickReason reason, bool disconnected)
    {
        CancelDisconnectTimer(userId);
        _heroChangeDisconnects.TryRemove(userId, out _);
        _connectedUsers.TryRemove(userId, out var player);
        _pendingReconnectAnnouncements.TryRemove(userId, out _);
        // Detach now rather than in the queued lobby/zone work below: the zone keeps broadcasting
        // block updates until that work runs, and by then the client has already left the scene.
        if (player is not null) DetachSession(player.Guid);
        // GameZone removes matchmaking spectators from the initiator as part of its cleanup, so
        // preserve the role before that queued work runs and use it for the departure message.
        var wasSpectator = GameInitiator.IsPlayerSpectator(userId);
        var spectatorName = wasSpectator ? Databases.PlayerDatabase.GetPlayerName(userId) : null;
        RemoveFromChat(player);

        IServiceLobby? serviceLobby = null;
        if (player?.Guid is not null && HasLobby() && _services.TryGetValue(player.Guid, out var services) &&
            services.TryGetValue(ServiceId.ServiceLobby, out var lobby) && lobby is IServiceLobby lobbyService)
        {
            serviceLobby = lobbyService;
        }

        Lobby?.EnqueueAction(() =>
        {
            if (player?.Guid is not null)
                _lobbySender.Unsubscribe(player.Guid);
            Lobby?.PlayerLeft(userId, serviceLobby);
        });

        Zone?.EnqueueAction(() =>
        {
            if (player?.Guid is not null)
                _zoneSender.Unsubscribe(player.Guid);

            var removedPlayer = Zone?.PlayerLeft(userId, reason, disconnected) is true;
            if (wasSpectator)
            {
                ChatRooms.BothTeamsRoom.SendServiceMessage(CatalogueStringHelper.OnSpectatorLeaveChat, false,
                    new Dictionary<string, string> { { "{spectator}", spectatorName ?? string.Empty } });
                return;
            }

            if (removedPlayer)
            {
                var messageArgs = new Dictionary<string, string> { { "player_id", userId.ToString() } };

                // GuiPlayersStatus announces the Online -> Offline lobby transition itself. A
                // server message here would show the same localized departure twice after the
                // result screen has appeared.
                if (Zone?.HasEnded is true) return;

                ChatRooms.BothTeamsRoom.SendServiceMessage(
                    reason is KickReason.MatchInactivity
                        ? CatalogueStringHelper.OnInactivity
                        : reason is KickReason.Cheating or KickReason.Admin
                            ? CatalogueStringHelper.OnKicked
                            : CatalogueStringHelper.OnQuit,
                        true, messageArgs);
            }
        });

        if (wasSpectator) _serverDatabase.RemoveFromCustomGame(userId);
        _serverDatabase.RemoveFromGameInstance(userId, GameInstanceId);

        if (!_connectedUsers.IsEmpty) return;
        var finalZone = Zone;
        // PlayerLeft was queued immediately above. Queue the abandoned-match snapshot after it,
        // then complete the writer: Updater drains queued actions in order before stopping.
        finalZone?.EnqueueAction(finalZone.ArchiveAbandonedMatch);
        foreach (var pending in _disconnectTimers.Keys)
        {
            CancelDisconnectTimer(pending);
        }
        finalZone?.GameCanceler.Cancel();
        // The abandoned-match archive above finishes a recording on the zone
        // queue; anything still open after that never reached an archive.
        if (_zoneSender.Recorder is { } openRecording)
            _ = Task.Delay(TimeSpan.FromSeconds(30)).ContinueWith(_ => openRecording.Abort());
        IsStarted = false;
        Lobby?.Stop();
        finalZone?.Stop();
        ChatRooms.ClearRooms();
        Lobby = null;
        lock (_zoneAttachGate)
        {
            Zone = null;
            _zoneRetired = true;
            _preZoneActions.Clear();
        }
        GameInitiator.ClearInstance(GameInstanceId);
        _serverDatabase.RemoveGameInstance(GameInstanceId);
    }

    public void RemoveAllFromSquad(ulong squadId, Action<uint>? onRemove = null)
    {
        foreach (var playerId in _connectedUsers.Where(p => p.Value.SquadId == squadId).Select(k => k.Key).ToList())
        {
            onRemove?.Invoke(playerId);
            PlayerLeftInstance(playerId, KickReason.MatchQuit);
        }
    }

    public void RemoveAllPlayers(Action<uint>? onRemove = null)
    {
        foreach (var playerId in _connectedUsers.Keys)
        {
            onRemove?.Invoke(playerId);
            PlayerLeftInstance(playerId, KickReason.MatchQuit);
        }
    }

    public void NotifyExitToCustom() =>
        ChatRooms.BothTeamsRoom.SendServiceMessage(CatalogueStringHelper.ReturnToCustomHost, true);

    public void SetMap(MapInfo? mapInfo, MapData map)
    {
        MapInfo = mapInfo;
        if (GameInitiator is MatchmakerInitiator and not BNLReloadedServer.Clans.ClanFightInitiator)
            StaticMapWeather.ApplyDecemberRotation(map, GameInitiator.GetGameMode().GetCard<CardGameMode>()?.Ranking,
                DateTimeOffset.UtcNow);
        MapData = map;
    }

    public bool IsMapNull() => MapInfo is null && MapData is null;

    public void SetMatchKey(Key matchKey)
    {
        MatchKey = matchKey;
    }

    public void RegisterServices(Guid sessionId, Dictionary<ServiceId, IService> services)
    {
        _services[sessionId] = services;
    }

    public void RemoveService(Guid sessionId)
    {
        foreach (var (playerId, _) in _connectedUsers.Where(p => p.Value.Guid == sessionId))
        {
            PlayerDisconnected(playerId, sessionId);
        }

        _services.TryRemove(sessionId, out _);
        _lobbySender.Unsubscribe(sessionId);
        _zoneSender.Unsubscribe(sessionId);
    }

    public void CreateLobby(Key gameModeKey, MapInfo? mapInfo)
    {
        var gameMode = Databases.Catalogue.GetCard<CardGameMode>(gameModeKey);
        if (gameMode == null) return;

        List<MapInfo> maps = [];
        if (mapInfo != null)
        {
            maps.Add(mapInfo);
        }
        else
        {
            var rnd = new Random();
            var mapGrabCount = gameMode.SelectionMapsCount;
            var defaultMapList = CatalogueHelper.GetCards<CardMap>(CardCategory.Map).Select(map => map.Key).ToArray();
            var mapPool = gameMode.Ranking switch
            {
                GameRankingType.Friendly or GameRankingType.Graveyard => CatalogueHelper.MapList.Friendly?.ToArray() ?? defaultMapList,
                GameRankingType.Ranked => CatalogueHelper.MapList.Ranked?.ToArray() ?? defaultMapList,
                GameRankingType.None or _ => CatalogueHelper.MapList.Custom?.ToArray() ?? defaultMapList,
            };

            var playable = mapPool
                .Select(k => k.GetCard<CardMap>())
                .Where(map => map is not null && Databases.MapDatabase.HasMap(map.Key))
                .Select(map => map!).ToList();
            var playersPerTeam = GameInitiator is MatchmakerInitiator matchmaker
                ? matchmaker.PlayersPerTeam : gameMode.PlayersPerTeam;
            playable = CasualMapPool.Filter(playable, gameMode.Ranking, playersPerTeam, CasualMapPool.CubeCount).ToList();
            var selectedMaps = GameInitiator is MatchmakerInitiator matched
                ? MapVoteSelection.SelectForPlayers(playable, mapGrabCount, gameMode.Ranking, rnd, matched.MapPreferencesAtPop)
                : MapVoteSelection.Select(playable, mapGrabCount, gameMode.Ranking, rnd);
            maps = selectedMaps
                .Select(MapInfo (key) => new MapInfoCard { MapKey = key }).ToList();
            Log.Info(LogCat.Match, $"Map ballot instance={GameInstanceId} mode={gameMode.Id} ranking={gameMode.Ranking} " +
                $"teamSize={playersPerTeam} eligible={playable.Count} candidates=[{string.Join(",", playable.Select(m => $"{m.Id}:{MapVoteSelection.ValidWeight(m.CasualVoteWeight)}"))}] " +
                $"offered=[{string.Join(",", maps.OfType<MapInfoCard>().Select(m => m.MapKey.GetCard<CardMap>()?.Id))}]");
        }

        if (MapData != null)
        {
            MatchKey = CatalogueHelper.GetMatch(MapData.Match, gameMode.Key)?.Key ?? gameMode.MatchMode;
        }
        else
        {
            MatchKey = gameMode.MatchMode;
        }

        RandomHeroRoster? randomHeroes = null;
        if (GameInitiator is CustomGamePlayerGroup custom && custom.GameInfo.RandomHeroes)
        {
            randomHeroes = RandomHeroRoster.CreateFromCatalogue();
            foreach (var player in custom.PlayersSnapshot()) randomHeroes.Assign(player.Id, player.Team);
        }
        Lobby = new GameLobby(new ServiceLobby(_lobbySender), this, GameInstanceId, MatchKey, gameModeKey, maps, randomHeroes);
        if (gameMode.LobbyMode is LobbyModeDraftPick)
        {
            var ratings=GameInitiator.GetTeamRatings();
            var roster=ratings.team1.Select(p=>new RankedSnakeDraft.Player(p.Key,TeamType.Team1,p.Value.Mean))
                .Concat(ratings.team2.Select(p=>new RankedSnakeDraft.Player(p.Key,TeamType.Team2,p.Value.Mean))).ToArray();
            Lobby.EnqueueAction(()=>Lobby.InitializeDraftRoster(roster));
        }
    }

    /// <summary>
    /// The match room this player may post to. The room id comes from the client, so a modified client could
    /// name the other team's room or, as a spectator, either team's. Players post to their own team and to
    /// all chat; spectators may read every match room but cannot post.
    /// </summary>
    public ChatRoom? GetChatRoom(uint playerId, RoomId roomId)
    {
        var room = ChatRooms[roomId];
        if (room == null) return null;
        if (GameInitiator.IsPlayerSpectator(playerId))
            return null; // Spectator chat is read-only in both public and custom matches.
        if (room == ChatRooms.BothTeamsRoom) return room;
        var team = GameInitiator.GetTeamForPlayer(playerId);
        if (team == TeamType.Team1 && room == ChatRooms.Team1Room || team == TeamType.Team2 && room == ChatRooms.Team2Room)
            return room;
        Log.Warn(LogCat.Player, $"Player {playerId} tried to post to another team's chat in {GameInstanceId}");
        return null;
    }

    public Key GetGameMode() => GameInitiator.GetGameMode();

    internal string PublicMode()
    {
        if (GameInitiator.IsMapEditor()) return "editor_test";
        if (GameInitiator is WaitingArenaInitiator) return "deathmatch";
        var mode = GetGameMode();
        if (MapData?.Match == MatchType.TimeTrial || mode == new Key("game_mode_time_trial")) return "time_assault";
        if (mode == new Key("game_mode_tutorial")) return "tutorial";
        if (MapInfo is MapInfoCard card && ConquestMapRegistration.IsConquest(card.MapKey)) return "conquest";
        if (GameInitiator is CustomGamePlayerGroup) return "custom_match";
        return mode.GetCard<CardGameMode>()?.Ranking switch
        {
            GameRankingType.Friendly => "casual",
            GameRankingType.Ranked => "ranked",
            _ => "game"
        };
    }

    public bool IsPlayerSpectator(uint playerId) => GameInitiator.IsPlayerSpectator(playerId);

    public bool NeedsBackfill() => GameInitiator.NeedsBackfill();

    public (Dictionary<uint, Rating> team1, Dictionary<uint, Rating> team2) GetTeamRatings() =>
        GameInitiator.GetTeamRatings();

    public void SendAfkWarning(uint playerId) =>
        ChatRooms.BothTeamsRoom.SendServiceMessage("<PLAYER> will be kicked soon if they remain inactive", false,
            new Dictionary<string, string>
            {
                { "player_id", playerId.ToString() }
            });

    public void SwapHero(uint playerId, Key hero) => Lobby?.EnqueueAction(() => Lobby?.SwapHero(playerId, hero));

    public void UpdateDeviceSlot(uint playerId, int slot, Key? deviceKey) =>
        Lobby?.EnqueueAction(() => Lobby?.UpdateDeviceSlot(playerId, slot, deviceKey));

    public void SwapDevices(uint playerId, int slot1, int slot2) => Lobby?.EnqueueAction(() => Lobby?.SwapDevices(playerId, slot1, slot2));

    public void ResetToDefaultDevices(uint playerId) => Lobby?.EnqueueAction(() => Lobby?.ResetToDefaultDevices(playerId));

    public void SelectPerk(uint playerId, Key perkKey) => Lobby?.EnqueueAction(() => Lobby?.SelectPerk(playerId, perkKey));

    public void DeselectPerk(uint playerId, Key perkKey) => Lobby?.EnqueueAction(() => Lobby?.DeselectPerk(playerId, perkKey));

    public void SelectSkin(uint playerId, Key skinKey) => Lobby?.EnqueueAction(() => Lobby?.SelectSkin(playerId, skinKey));

    public void SelectRole(uint playerId, PlayerRoleType role) => Lobby?.EnqueueAction(() => Lobby?.SelectRole(playerId, role));

    public void VoteForMap(uint playerId, Key mapKey) => Lobby?.EnqueueAction(() => Lobby?.VoteForMap(playerId, mapKey));

    public void PlayerReady(uint playerId) => Lobby?.EnqueueAction(() => Lobby?.PlayerReady(playerId));

    public void LoadProgressUpdate(uint playerId, float progress) =>
        Lobby?.EnqueueAction(() => Lobby?.LoadProgressUpdate(playerId, progress));

    public void PlayerEnterScene(uint playerId)
    {
        if (!_connectedUsers.TryGetValue(playerId, out var player)) return;
        player.LoadStage = ZoneLoadStage.InitZone;
        player.TimeAssaultReadyToken = null;
        UploadZoneData(playerId, player);
    }

    public void PlayerZoneReady(uint playerId)
    {
        if (!_connectedUsers.TryGetValue(playerId, out var player)) return;
        player.LoadStage = ZoneLoadStage.LoadZone;
        UploadZoneData(playerId, player);
    }

    public void StartMatch(ICollection<PlayerLobbyState> playerList, bool restart = false)
    {
        if (GameInitiator is BNLReloadedServer.Clans.ClanFightInitiator clanFight &&
            (playerList.Count != clanFight.MaxPlayers || playerList.Any(p =>
                !clanFight.HasParticipated(p.PlayerId) || p.Team != clanFight.GetTeamForPlayer(p.PlayerId) ||
                BNLReloadedServer.Clans.ClanHub.Store.ClanOf(p.PlayerId)?.Id !=
                    (p.Team == TeamType.Team1 ? clanFight.Team1Clan : clanFight.Team2Clan) ||
                p.Hero == Key.None || Lobby?.BannedHeroes.Contains(p.Hero) == true ||
                !_serverDatabase.IsUserOnline(p.PlayerId))))
        {
            Log.Warn(LogCat.Match, $"Cancelled clan fight {GameInstanceId}: roster or draft is incomplete");
            Lobby?.Stop(); RemoveAllPlayers(); _serverDatabase.RemoveGameInstance(GameInstanceId); return;
        }
        if (MapData == null) return;
        _restartingZone = restart;
        GameInitiator.StartIntoMatch();

        if (Lobby == null)
        {
            foreach (var player in playerList)
            {
                _zonePlayerInfo[player.PlayerId] = player.Clone();
            }
        }

        foreach (var playerId in playerList.Select(p => p.PlayerId).Distinct().ToList())
        {
            SendUserToZone(playerId);
        }
        _restartingZone = false;

        var bufferedSender = new BufferSender();
        Key? mapKey = null;
        if (MapInfo is MapInfoCard mapInfoCard)
        {
            mapKey = mapInfoCard.MapKey;
        }

        var zone = new GameZone(new ServiceZone(bufferedSender), new ServiceZone(_zoneSender), bufferedSender, _zoneSender,
            MapData, GameInitiator, _zonePlayerInfo, mapKey);
        if (zone.BotsAllowed) _ = zone.LoadBotNamesAsync();
        zone.AssistLeadSender = AssistLeadConnection;
        zone.BuildPreviewSender = BroadcastBuildPreview;
        zone.SpectatorResultSender = SendSpectatorResults;
        zone.AdminBeamSender = (admin,phase,time,origin,end,charge) =>
        {
            foreach(var observer in EntityAttackObservers()) observer.SendAdminBeam(admin,phase,time,origin,end,charge);
        };
        zone.AdminFireballSender = (id,admin,phase,position,velocity) =>
        {
            foreach(var observer in EntityAttackObservers()) observer.SendAdminFireball(id,admin,phase,position,velocity);
        };
        zone.AdminGravitySender = (admin,phase,time,origin,radius,strength) =>
        {
            foreach(var observer in EntityAttackObservers()) observer.SendAdminGravity(admin,phase,time,origin,radius,strength);
        };

        // Publish and drain under one gate: a load request racing construction is either queued
        // before the drain or sees the zone, never neither.
        lock (_zoneAttachGate)
        {
            Zone = zone;
            while (_preZoneActions.TryDequeue(out var action))
            {
                zone.EnqueueAction(action);
            }
        }

        if (HasLobby())
        {
            _startGameTimer = new Timer(TimeSpan.FromMinutes(1));
            _startGameTimer.AutoReset = false;
            _startGameTimer.Elapsed += OnLoadTimerElapsed;
            _startGameTimer.Start();
        }
    }

    private bool AllPlayersLoaded() => !_connectedUsers.IsEmpty &&
        _connectedUsers.Values.All(user => user.LoadStage == ZoneLoadStage.Finished && !user.TimeAssaultReadyToken.HasValue);

    private bool TryBeginGame()
    {
        if (!AllPlayersLoaded()) return false;
        BeginGame();
        return true;
    }

    private void ConsumeQueueProtection(IEnumerable<uint> players)
    {
        if (GameInitiator is not MatchmakerInitiator match || match is BNLReloadedServer.Clans.ClanFightInitiator ||
            !PersonalMmr.Public(match.GetGameMode()) || HasEnded == true) return;
        try
        {
            Databases.MasterServerDatabase.QueuePriority.PlayedAsync(players.Where(id =>
                match.HasParticipated(id) && !match.IsPlayerSpectator(id)))
                .ObserveFailure(LogCat.Match, "Failed to clear queue protection after joining play");
        }
        catch (Exception ex) { Log.Error(LogCat.Match, "Failed to consume queue protection", ex); }
    }

    private void BeginGame()
    {
        if (IsStarted || _connectedUsers.Values.Any(user => user.TimeAssaultReadyToken.HasValue)) return;
        if (MapData?.Match == MatchType.TimeTrial && !AllPlayersLoaded()) return;
        Zone?.BeginBuildPhase();
        Lobby?.StartGame();
        StartedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        IsStarted = true;
        ConsumeQueueProtection(_connectedUsers.Where(p=>p.Value.LoadStage==ZoneLoadStage.Finished).Select(p=>p.Key));
        BNLReloadedServer.ControlPanel.ControlPanelEvents.Publish(BNLReloadedServer.ControlPanel.ControlPanelEvent.Activity);
    }

    public void SendUserToZone(uint playerId)
    {
        if (HasEnded is true)
        {
            _serverDatabase.FreeMatchmakerSlot(playerId, GameInstanceId);
            PlayerLeftInstance(playerId, KickReason.MatchQuit);
            return;
        }

        if (Lobby != null && !GameInitiator.IsPlayerSpectator(playerId))
        {
            var playerDatabase = Databases.PlayerDatabase;
            var lobbyData = Lobby.GetPlayerLobbyState(playerId);
            if (lobbyData != null)
            {
                // Last check before the loadout reaches the match and is stored.
                LoadoutRules.Sanitize(lobbyData.Hero, lobbyData.Devices, lobbyData.Perks, playerId);
                playerDatabase.UpdateLastPlayedHero(playerId, lobbyData.Hero);
                playerDatabase.UpdateLoadout(playerId, lobbyData.Hero, new LobbyLoadout
                {
                    Devices = lobbyData.Devices,
                    HeroKey = lobbyData.Hero,
                    Perks = lobbyData.Perks,
                    SkinKey = lobbyData.SkinKey
                });
                _zonePlayerInfo[playerId] = lobbyData.Clone();
            }
        }

        var scene = new SceneZone
        {
            GameMode = GameInitiator.GetGameMode(),
            MatchKey = MatchKey,
            MyTeam = GameInitiator.GetTeamForPlayer(playerId),
            IsSpectator = GameInitiator.IsPlayerSpectator(playerId),
            IsMapEditor = GameInitiator.IsMapEditor(),
            Restart = _restartingZone
        };
        _serverDatabase.UpdateScene(playerId, scene, _restartingZone);
    }

    public bool IsCustomHeroSwitchEnabled =>
        GameInitiator is CustomGamePlayerGroup && Zone?.CanSwitchHero == true;

    // A loaded player's own zone connection, when it understands the Skill II lead list.
    private (object Connection, Action<IReadOnlyCollection<uint>> Send)? AssistLeadConnection(uint playerId)
    {
        if (!_connectedUsers.TryGetValue(playerId, out var player) || player.LoadStage != ZoneLoadStage.Finished ||
            !_services.TryGetValue(player.Guid, out var services) ||
            !services.TryGetValue(ServiceId.ServiceZone, out var service) ||
            service is not ServiceZone { SupportsAssistLead: true } zoneService)
            return null;
        return (zoneService, zoneService.SendAssistLead);
    }

    public bool SendWaitingArenaUserToLobby(uint playerId)
    {
        if ((GameInitiator is not WaitingArenaInitiator && !IsCustomHeroSwitchEnabled) ||
            Lobby == null || Zone == null || HasEnded == true || !IsStarted ||
            GameInitiator.IsPlayerSpectator(playerId) ||
            !_connectedUsers.TryGetValue(playerId, out var player) || player.LoadStage != ZoneLoadStage.Finished)
            return false;

        var team = GameInitiator.GetTeamForPlayer(playerId);
        Zone.EnqueueAction(() =>
        {
            // Recheck on the zone thread: duplicate clicks and a match ending while queued
            // must not remove a player or create a second lobby transfer.
            if (Zone.HasEnded || player.LoadStage != ZoneLoadStage.Finished) return;
            player.LoadStage = ZoneLoadStage.None;
            _heroChangeDisconnects[playerId] = player.Guid;
            ChatRooms.BothTeamsRoom.SendServiceMessage("<PLAYER> is changing heroes.", false,
                new Dictionary<string, string>
                {
                    { "player_id", playerId.ToString() },
                    // Lobby chat has no HUD/player-color resolver, so provide a plain-name fallback.
                    { "<PLAYER>", Databases.PlayerDatabase.GetPlayerName(playerId).Replace("<", "").Replace(">", "") }
                });
            Zone.PreparePlayerHeroChange(playerId);
            _zoneSender.Unsubscribe(player.Guid);
            Lobby.EnqueueAction(() => Lobby.PrepareHeroChange(playerId));
            _serverDatabase.UpdateScene(playerId,
                new SceneLobby { MyTeam = team, GameMode = CatalogueHelper.ModeCustom.Key }, true);
        });
        return true;
    }

    private bool IsCurrentConnection(uint playerId, MatchConnectionInfo connection) =>
        _connectedUsers.TryGetValue(playerId, out var current) && ReferenceEquals(current, connection);

    private void UploadZoneData(uint playerId, MatchConnectionInfo player)
    {
        var playerGuid = player.Guid;
        if (!_services.TryGetValue(playerGuid, out var svc) ||
            !svc.TryGetValue(ServiceId.ServiceZone, out var service) || service is not IServiceZone zoneService) return;
        switch (player.LoadStage)
        {
            case ZoneLoadStage.InitZone:
                EnqueueZoneLoadStep(() => { if (IsCurrentConnection(playerId, player)) Zone?.SendInitializeZone(zoneService); });
                break;
            case ZoneLoadStage.LoadZone:
                // A Time Assault restart client keeps its previous map and can report ZoneReady
                // before this zone exists; dropping it left the course loading forever.
                EnqueueZoneLoadStep(() =>
                {
                    if (!IsCurrentConnection(playerId, player)) return;
                    var tempBufferedSender = new BufferSender();
                    var senderTask = Server.FindAsyncSenderTask(playerGuid);
                    if (senderTask == null)
                    {
                        return;
                    }

                    var tempSessionSender = new SessionSender(Server, playerGuid, senderTask);
                    Zone?.SendLoadZone(new ServiceZone(tempBufferedSender), zoneService, playerId);
                    tempBufferedSender.UseBuffer(tempSessionSender.Send);
                    player.LoadStage = ZoneLoadStage.Finished;
                    if (!IsStarted && MapData?.Match == MatchType.TimeTrial && zoneService is ServiceZone { SupportsTimeAssaultReady: true } readyService)
                    {
                        player.TimeAssaultReadyToken = BitConverter.ToUInt64(System.Security.Cryptography.RandomNumberGenerator.GetBytes(8));
                        readyService.SendTimeAssaultReady(player.TimeAssaultReadyToken.Value);
                    }
                    _zoneSender.Subscribe(playerGuid);
                    if (IsStarted)
                    {
                        if (Zone?.BeginningZoneInitData.Updates is not null &&
                            Zone.BeginningZoneInitData.Updates.Count > 0)
                        {
                            zoneService.SendBlockUpdates(Zone.BeginningZoneInitData.Updates);
                        }

                        Zone?.JoinedInProgress(playerId, zoneService);
                        ConsumeQueueProtection([playerId]);
                        if (_pendingReconnectAnnouncements.TryRemove(playerId, out _) &&
                            HasEnded != true && !IsPlayerSpectator(playerId))
                            ChatRooms.BothTeamsRoom.SendServiceMessage("<PLAYER> has reconnected", false,
                                new Dictionary<string, string> { { "player_id", playerId.ToString() } });
                    }
                    else
                    {
                        TryBeginGame();
                    }
                });
                break;
            case ZoneLoadStage.Finished:
                break;
            case ZoneLoadStage.None:
            default:
                break;
        }
    }

    private void EnqueueZoneLoadStep(Action action)
    {
        lock (_zoneAttachGate)
        {
            if (Zone is { } zone) zone.EnqueueAction(action);
            else if (!_zoneRetired) _preZoneActions.Enqueue(action);
        }
    }

    public void PlayerTimeAssaultReady(uint playerId, ulong token)
    {
        if (!_connectedUsers.TryGetValue(playerId, out var player)) return;
        Zone?.EnqueueAction(() =>
        {
            if (AcceptTimeAssaultReady(playerId, player, token)) TryBeginGame();
        });
    }

    private bool AcceptTimeAssaultReady(uint playerId, MatchConnectionInfo player, ulong token)
    {
        if (!IsCurrentConnection(playerId, player) || IsStarted || MapData?.Match != MatchType.TimeTrial ||
            player.LoadStage != ZoneLoadStage.Finished || player.TimeAssaultReadyToken != token) return false;
        player.TimeAssaultReadyToken = null;
        return true;
    }

    public void UnitMoved(uint unitId, ulong moveTime, ZoneTransform transform) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone is { } zone && !zone.ServerControlsDevice(unitId))
                zone.ReceivedMoveRequest(unitId, moveTime, transform);
        });

    public void BuildRequest(ushort rpcId, uint playerId, BuildInfo buildInfo, IServiceZone builderService) =>
        Zone?.EnqueueAction(() =>
        {
            Zone?.ReceivedBuildRequest(rpcId, playerId, buildInfo, builderService);
            if (Zone != null && Zone.TryBeginBuildPreview(playerId, buildInfo, out var unitId, out var generation))
                BroadcastBuildPreview(unitId, generation, true, buildInfo);
        });

    public void CancelBuildRequest(uint playerId) => Zone?.EnqueueAction(() => Zone?.ReceivedCancelBuildRequest(playerId));

    public void EventBroadcast(uint playerId, ZoneEvent zoneEvent) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedEventBroadcast(playerId, zoneEvent));

    public void SwitchGear(ushort rpcId, uint playerId, Key gearKey, IServiceZone switcherService) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedSwitchGearRequest(rpcId, playerId, gearKey, switcherService));

    public void StartReload(ushort rpcId, uint playerId, IServiceZone reloaderService) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedStartReloadRequest(rpcId, playerId, reloaderService));

    public void Reload(ushort rpcId, uint playerId, IServiceZone reloaderService) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedReloadRequest(rpcId, playerId, reloaderService));

    public void ReloadEnd(uint playerId) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedReloadEndRequest(playerId));

    public void ReloadCancel(uint playerId) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedReloadCancelRequest(playerId));

    public void CreateProj(uint playerId, ulong shotId, ProjectileInfo projInfo) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone is not { } zone || zone.ServerControlsDevice(projInfo.OwnerUnitId) || zone.ServerControlsDeviceShot(shotId)) return;
            zone.ReceivedProjCreateRequest(shotId, projInfo,
                _connectedUsers.TryGetValue(playerId, out var value) ? value.Guid : null);
        });

    public void MoveProj(ulong shotId, ulong time, ZoneTransform transform) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone is { } zone && !zone.ServerControlsDeviceShot(shotId))
                zone.ReceivedProjMoveRequest(shotId, time, transform);
        });

    public void DropProj(ulong shotId) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone is { } zone && !zone.ServerControlsDeviceShot(shotId))
                zone.ReceivedProjDropRequest(shotId);
        });

    public void CreateChannel(ushort rpcId, uint playerId, ChannelData channelData, IServiceZone channelService) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedCreateChannelRequest(rpcId, playerId, channelData, channelService));

    public void EndChannel(uint playerId) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedEndChannelRequest(playerId));

    public void ToolChargeStart(uint playerId, byte toolIndex) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedToolChargeStartRequest(playerId, toolIndex));

    public void ToolChargeEnd(ushort rpcId, uint playerId, byte toolIndex, IServiceZone chargeService) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedToolChargeEndRequest(rpcId, playerId, toolIndex, chargeService));

    public void DashChargeStart(uint playerId, byte toolIndex) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedDashChargeStartRequest(playerId, toolIndex));

    public void DashChargeEnd(ushort rpcId, uint playerId, byte toolIndex, IServiceZone dashService) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedDashChargeEndRequest(rpcId, playerId, toolIndex, dashService));

    public void DashCast(uint playerId, byte toolIndex) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedDashCastRequest(playerId, toolIndex));

    public void DashHit(uint playerId, byte toolIndex, HitData hitData) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedDashHitRequest(playerId, toolIndex, hitData));

    public void GroundSlamCast(uint playerId, byte toolIndex) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedGroundSlamCastRequest(playerId, toolIndex));

    public void GroundSlamHit(uint playerId, byte toolIndex, HitData hitData) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedGroundSlamHitRequest(playerId, toolIndex, hitData));

    public void AbilityCast(ushort rpcId, uint playerId, AbilityCastData castData, IServiceZone abilityService) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedAbilityCastRequest(rpcId, playerId, castData, abilityService));

    public void UnitProjectileHit(uint unitId, HitData hitData) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedUnitProjectileHit(unitId, hitData));

    public void SkybeamHit(uint unitId, HitData hitData) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedSkybeamHit(unitId, hitData));

    public void CastRequest(uint playerId, CastData castData) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedCastRequest(playerId, castData));

    public void Hit(ulong time, Dictionary<ulong, HitData> hits) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone is not { } zone) return;
            foreach (var id in hits.Keys.Where(zone.ServerControlsDeviceShot).ToArray()) hits.Remove(id);
            if (hits.Count > 0) zone.ReceivedHit(time, hits);
        });

    public void Fall(uint playerId, uint unitId, float height, bool force) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedFall(playerId, unitId, height, force));

    public void Pickup(uint playerId, uint pickupId) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedPickup(playerId, pickupId));

    public void SelectSpawnPoint(uint playerId, uint? spawnId) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedSelectSpawnPoint(playerId, spawnId));

    public void TurretTarget(uint playerId, uint turretId, uint targetId) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedTurretTarget(playerId, turretId, targetId));

    public void TurretAttack(uint playerId, uint turretId, Vector3 shotPos, List<ShotData> shots) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedTurretAttack(playerId, turretId, shotPos, shots));

    public void MortarAttack(uint mortarId, Vector3 shotPos, List<ShotData> shots) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedMortarAttack(mortarId, shotPos, shots));

    public void DrillAttack(uint drillId, Vector3 shotPos, List<ShotData> shots) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedDrillAttack(drillId, shotPos, shots));

    public void UpdateTesla(uint teslaId, uint? targetId, List<uint> teslasInRange) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone is { } zone && !zone.ServerControlsDevice(teslaId))
                zone.ReceivedUpdateTesla(teslaId, targetId, teslasInRange);
        });

    public void PlayerCommand(uint playerId, Key command) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedPlayerCommand(playerId, command));

    public void TeamPing(uint playerId, Vector3 position, Vector3 normal) =>
        SendTeamMarker(playerId, position, normal, false);

    public void FarmPing(uint playerId, Vector3 position, Vector3 normal) =>
        SendTeamMarker(playerId, position, normal, true);

    private void SendTeamMarker(uint playerId, Vector3 position, Vector3 normal, bool farm) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone == null || !Zone.TryAcceptTeamPing(playerId, position, normal, out var team, out var safeNormal))
                return;

            // A ping is an incompatible gameplay action for an emote. Clear
            // authoritative presentation state before broadcasting the ping,
            // even if the client's cancellation arrived late or was lost.
            var cancelledEmote = Zone.TryAcceptHeroEmote(playerId, false, -1, out _);

            foreach (var (_, player) in _connectedUsers)
            {
                if (player.LoadStage != ZoneLoadStage.Finished ||
                    !_services.TryGetValue(player.Guid, out var services) ||
                    !services.TryGetValue(ServiceId.ServiceZone, out var service) ||
                    service is not IServiceZone zoneService)
                    continue;

                if (cancelledEmote && zoneService.SupportsHeroEmote)
                    zoneService.SendHeroEmote(playerId, false, -1);

                if (player.Team != team) continue;
                SendTeamMarkerPresentation(zoneService, playerId, position, safeNormal, farm);
            }
        });

    internal static void SendTeamMarkerPresentation(IServiceZone service, uint playerId, Vector3 position, Vector3 normal, bool farm)
    {
        if (service.SupportsTeamPing) service.SendTeamPing(playerId, position, normal);
        // Exactly one native notice/VO accompanies either kind of marker.
        service.SendPlayerCommand(playerId, farm ? new Key("note_command_farm") : TeamPingRegistration.EnemySpottedNotification);
    }

    private IEnumerable<IServiceZone> EntityAttackObservers()
    {
        foreach(var connection in _connectedUsers.Values)
            if(connection.LoadStage==ZoneLoadStage.Finished && _services.TryGetValue(connection.Guid,out var services) &&
                services.TryGetValue(ServiceId.ServiceZone,out var service) && service is IServiceZone {SupportsAdminBeam:true} observer)
                yield return observer;
    }

    public void HeroEmote(uint playerId, bool active, int emoteIndex) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone == null || !Zone.TryAcceptHeroEmote(playerId, active, emoteIndex, out var safeIndex))
                return;

            foreach (var (_, player) in _connectedUsers)
            {
                if (player.LoadStage != ZoneLoadStage.Finished ||
                    !_services.TryGetValue(player.Guid, out var services) ||
                    !services.TryGetValue(ServiceId.ServiceZone, out var service) ||
                    service is not IServiceZone zoneService || !zoneService.SupportsHeroEmote)
                    continue;

                zoneService.SendHeroEmote(playerId, active, safeIndex);
            }
        });

    // Spectator-only relay of a living player's look stream. Players never
    // receive each other's stream, so it cannot be used to read enemy aim.
    public void AimLook(uint playerId, byte[] body) =>
        Zone?.EnqueueAction(() =>
        {
            if (Zone == null || GameInitiator.IsPlayerSpectator(playerId) || !Zone.IsLivingPlayer(playerId))
                return;

            foreach (var (connectedPlayerId, player) in _connectedUsers)
            {
                if (!_services.TryGetValue(player.Guid, out var services) ||
                    !services.TryGetValue(ServiceId.ServiceZone, out var service) ||
                    service is not IServiceZone zoneService ||
                    !ShouldRelayAimLook(playerId, connectedPlayerId,
                        GameInitiator.IsPlayerSpectator(connectedPlayerId),
                        player.LoadStage == ZoneLoadStage.Finished, zoneService.SupportsAimLook))
                    continue;

                zoneService.SendAimLook(playerId, body);
            }
            Zone.RecordAimLook(playerId, body);
        });

    private void SendSpectatorResults(EndMatchData result)
    {
        foreach (var (id, connection) in _connectedUsers)
            if (GameInitiator.IsPlayerSpectator(id) &&
                _services.TryGetValue(connection.Guid, out var services) &&
                services.GetValueOrDefault(ServiceId.ServiceZone) is IServiceZone zone)
                zone.SendEndMatchResult(result);
    }

    public static bool ShouldRelayAimLook(uint senderId, uint recipientId, bool recipientIsSpectator,
        bool recipientLoaded, bool recipientSupportsAimLook) =>
        recipientId != senderId && recipientIsSpectator && recipientLoaded && recipientSupportsAimLook;

    public void ScoreboardMetadata(uint playerId, IServiceZone requester)
    {
        if (!_connectedUsers.ContainsKey(playerId) || !requester.SupportsScoreboardMetadata) return;

        var snapshot = new List<ScoreboardPlayerNetworkInfo>(_connectedUsers.Count);
        foreach (var (connectedPlayerId, connection) in _connectedUsers)
        {
            if(GameInitiator.IsPlayerSpectator(connectedPlayerId))continue;
            if (!_services.TryGetValue(connection.Guid, out var services)) continue;
            var ping = services.GetValueOrDefault(ServiceId.ServicePing) as IServicePing;
            var zone = services.GetValueOrDefault(ServiceId.ServiceZone) as IServiceZone;
            var clan = Clans.ClanHub.Started ? Clans.ClanHub.Store.TagAndColorOf(connectedPlayerId) : null;
            snapshot.Add(new ScoreboardPlayerNetworkInfo(
                connectedPlayerId,
                ping?.RoundTripMilliseconds ?? -1,
                zone?.CountryCode ?? string.Empty,
                clan?.Tag ?? string.Empty,
                clan?.Color ?? 0,
                clan?.Emblem ?? 0,
                clan?.Frame ?? 0,
                clan?.FrameColor ?? 0));
        }
        requester.SendScoreboardMetadata(snapshot);
    }

    public void StartRecall(uint playerId) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedStartRecallRequest(playerId));

    public void Surrender(ushort rpcId, uint playerId, IServiceZone surrenderService) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedSurrenderRequest(rpcId, playerId, surrenderService));

    public void SurrenderVote(uint playerId, bool accept) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedSurrenderVoteRequest(playerId, accept));

    public void EditorCommand(uint playerId, MapEditorCommand command, bool force) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedEditorCommand(playerId, command, force));

    public void DebugSpawnSupply(string? blockbusterCardId) =>
        Zone?.EnqueueAction(() => Zone?.ReceivedDebugSpawnSupply(blockbusterCardId));

    public void DebugZoneCommand(uint playerId, string command, IReadOnlyList<string> args) =>
        Zone?.EnqueueAction(() =>
        {
            if(command=="admin_funny" && GameInitiator.IsPlayerSpectator(playerId))
            {
                if(_connectedUsers.TryGetValue(playerId,out var connection) && connection.LoadStage==ZoneLoadStage.Finished &&
                    _services.TryGetValue(connection.Guid,out var services) &&
                    services.TryGetValue(ServiceId.ServiceZone,out var service) && service is ServiceZone zoneService)
                    Zone?.ReceivedAdminSpectator(playerId,args,zoneService);
                return;
            }
            Zone?.ReceivedDebugCommand(playerId, command, args);
        });

    private void OnLoadTimerElapsed(object? sender, ElapsedEventArgs e)
    {
        if (_startGameTimer == null) return;
        _startGameTimer.Stop();
        _startGameTimer.Dispose();
        _startGameTimer = null;
        if (IsStarted) return;

        Zone?.EnqueueAction(BeginGame);
    }
}
