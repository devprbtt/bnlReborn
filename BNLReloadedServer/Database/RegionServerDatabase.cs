using BNLReloadedServer.Authentication;
using System.Collections.Concurrent;
using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ControlPanel;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.Servers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Service;
using BNLReloadedServer.Logging;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;
using Moserware.Skills;
using NetCoreServer;

namespace BNLReloadedServer.Database;

public partial class RegionServerDatabase(AsyncTaskTcpServer server, AsyncTaskTcpServer matchServer) : IRegionServerDatabase
{
    private const int ScheduledNotificationDelayMs = 300;
    private volatile bool _matchmakingEnabled = true;

    private class ConnectionInfo(Guid guid, ChatPlayer chatInfo, bool isAdmin)
    {
        public Guid Guid { get; set; } = guid;

        public Guid? MatchGuid { get; set; }
        public UiId UiId { get; set; } = UiId.Home;
        public float UiDuration { get; set; }
        public ChatPlayer ChatInfo { get; } = chatInfo;
        public Scene? ActiveScene { get; set; }
        public ulong? CustomGameId { get; set; }
        public string? GameInstanceId { get; set; }
        public ulong? SquadId { get; set; }
        public Key? GameModeForSquadInvite { get; set; }
        public bool Online { get; set; } = true;
        public long LastGlobalMessage;
        public bool IsAdmin { get; } = isAdmin;

        // Chat mutes last for one match only, so they live here rather than in the player database.
        // Set by the muter's session thread, read by whichever thread is relaying a chat message.
        public ConcurrentDictionary<uint, byte> Ignored { get; } = new();

        // Players this session has an unanswered squad invite out to. Written by the inviter's
        // session thread and read by whichever thread finds the invite has become void.
        public ConcurrentDictionary<uint, byte> SentSquadInvites { get; } = new();
    }

    private readonly ConcurrentDictionary<uint, ConnectionInfo> _connectedUsers = new();
    private readonly Lock _chatMuteLock = new();
    private readonly ConcurrentDictionary<uint, ConcurrentQueue<string>> _scheduledNotifications = new();

    // Session teardown removes from these on arbitrary threads while request threads read them,
    // so the outer map is concurrent. The inner one stays a plain Dictionary: it is filled by the
    // session's service dispatcher constructor and never written again, only read.
    private readonly ConcurrentDictionary<Guid, Dictionary<ServiceId, IService>> _services = new();

    // Temporary container for services until we can connect the match session guid to a player
    private readonly ConcurrentDictionary<Guid, Dictionary<ServiceId, IService>> _matchServices = new();

    private readonly OrderedDictionary<ulong, (CustomGamePlayerGroup custom, ISender customSender)> _customGamePlayerLists = new();

    // Guards the dictionary operation only. CustomGamePlayerGroup holds its own lock and calls
    // back out while doing so, so this must never be held across a call into that class.
    private readonly Lock _customGamesLock = new();

    private readonly ConcurrentDictionary<string, IGameInstance> _gameInstances = new();
    private readonly ConcurrentDictionary<string, MatchmakerInitiator> _matchmakerGames = new();

    // Matchmaking games use the custom browser protocol for discovery, but are not custom games.
    // Keep their opaque browser ids in the upper half of ulong so they cannot collide with the
    // monotonically increasing ids assigned by CatalogueFactory to real custom games.
    private readonly ConcurrentDictionary<ulong, string> _spectatableMatchIds = new();
    private readonly ConcurrentDictionary<string, ulong> _spectatableMatches = new();
    private long _nextSpectatableMatchId = long.MinValue;

    private readonly ChatRoom _globalChatRoom = new(new RoomIdGlobal(), new SessionSender(server));

    private readonly IPlayerDatabase _playerDatabase = Databases.PlayerDatabase;

    private readonly Matchmaker _matchmaker = new(server);

    private const string WaitingArenaMapId = "map_sr2_search_and_destroy";
    private readonly Lock _waitingArenaLock = new();
    private readonly ConcurrentDictionary<uint, byte> _waitingArenaEnabled = new();
    private string? _waitingArenaInstanceId;
    private WaitingArenaInitiator? _waitingArenaInitiator;

    public bool MatchmakingEnabled => _matchmakingEnabled;

    private readonly ConcurrentDictionary<ulong, SquadData> _squads = new();

    private static ulong _nextSquadId;

    public bool UserConnected(uint userId) => _connectedUsers.ContainsKey(userId);
    private bool UserConnected(uint userId, [MaybeNullWhen(false)] out ConnectionInfo playerInfo) => _connectedUsers.TryGetValue(userId, out playerInfo);

    private bool TryGetCustomGame(ulong gameId, out (CustomGamePlayerGroup custom, ISender customSender) entry)
    {
        lock (_customGamesLock) return _customGamePlayerLists.TryGetValue(gameId, out entry);
    }

    private void AddCustomGameEntry(ulong gameId, (CustomGamePlayerGroup custom, ISender customSender) entry)
    {
        lock (_customGamesLock) _customGamePlayerLists.Add(gameId, entry);
    }

    private bool GetService<TService>(Guid guid, ServiceId id, [MaybeNullWhen(false)] out TService serviceCaller) where TService : IService
    {
        serviceCaller = default;
        if (!_services.TryGetValue(guid, out var service) ||
            !service.TryGetValue(id, out var serviceInstance)) return false;

        var res = serviceInstance is TService instance;
        if (res)
        {
            serviceCaller = (TService)serviceInstance;
        }
        return res;
    }

    public bool LinkMatchSessionGuidToUser(uint userId, Guid sessionId)
    {
        if (!UserConnected(userId, out var player)) return false;
        if (player.GameInstanceId == null) return false;
        _gameInstances.TryGetValue(player.GameInstanceId, out var gameInstance);
        if (gameInstance == null) return false;
        _matchServices.TryRemove(sessionId, out var matchServices);
        if (matchServices == null) return false;
        var scene = player.ActiveScene;
        if (scene == null || scene.Type == SceneType.MainMenu) return false;

        player.MatchGuid = sessionId;
        gameInstance.RegisterServices(sessionId, matchServices);
        // The match services are already claimed above, so a region session that tore down in the
        // meantime must not abort this — it just leaves nothing to forward chat through.
        _services.TryGetValue(player.Guid, out var regionServices);
        gameInstance.RegisterServices(player.Guid,
            new Dictionary<ServiceId, IService>(regionServices?.Where(s => s.Key == ServiceId.ServiceChat) ?? []));
        gameInstance.LinkGuidToPlayer(userId, sessionId, player.Guid);
        if (scene.Type == SceneType.Lobby || (scene.Type == SceneType.Zone && gameInstance.HasLobby()))
        {
            // Zone connections still register the lobby service for shared updates, but must not
            // create a requeue/hero-selection timer. Such a timer would send the player to the
            // same Zone again when it expired.
            gameInstance.UserEnteredLobby(userId, scene.Type == SceneType.Lobby);
        }

        return true;
    }

    public Guid? GetSessionGuid(uint playerId) => UserConnected(playerId, out var playerInfo) ? playerInfo.Guid : null;

    public IServiceClan? GetClanService(uint playerId) =>
        UserConnected(playerId, out var playerInfo) &&
        GetService<IServiceClan>(playerInfo.Guid, ServiceId.ServiceClan, out var service)
            ? service
            : null;

    public IServicePlayer? GetPlayerService(uint playerId) =>
        UserConnected(playerId, out var playerInfo) &&
        GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out var service)
            ? service
            : null;

    public IServiceChat? GetChatService(uint playerId) =>
        UserConnected(playerId, out var playerInfo) &&
        GetService<IServiceChat>(playerInfo.Guid, ServiceId.ServiceChat, out var service)
            ? service
            : null;

    public bool SchedulePlayerNotification(uint playerId, string message)
    {
        if (GetPlayerService(playerId) != null) return false;

        _scheduledNotifications.GetOrAdd(playerId, _ => new ConcurrentQueue<string>()).Enqueue(message);
        QueueScheduledNotificationDelivery(playerId);
        return true;
    }

    public int BroadcastPlayerNotification(string message)
    {
        var sent = 0;
        foreach (var playerId in _connectedUsers.Keys)
        {
            if (GetPlayerService(playerId) is not { } service) continue;
            service.SendNotification(new NotificationZeus { Text = message });
            sent++;
        }

        return sent;
    }

    public void SetMatchmakingEnabled(bool enabled)
    {
        _matchmakingEnabled = enabled;

        foreach (var playerId in _connectedUsers.Keys)
        {
            if (!UserConnected(playerId, out var playerInfo)) continue;

            if (!enabled &&
                GetService<IServiceMatchmaker>(playerInfo.Guid, ServiceId.ServiceMatchmaker, out var matchmaker))
            {
                _matchmaker.RemovePlayer(playerId, matchmaker);
            }

            if (GetService<IServiceScene>(playerInfo.Guid, ServiceId.ServiceScene, out var scene))
            {
                scene.SendServerUpdate(new ServerUpdate
                {
                    PlayButtonEnabled = enabled,
                    FriendlyEnabled = enabled,
                    RankedEnabled = enabled
                });
            }
        }
    }

    private void QueueScheduledNotificationDelivery(uint playerId) =>
        _ = DeliverScheduledNotificationsAfterDelay(playerId);

    private async Task DeliverScheduledNotificationsAfterDelay(uint playerId)
    {
        try
        {
            await Task.Delay(ScheduledNotificationDelayMs);
            DeliverScheduledNotifications(playerId);
        }
        catch (Exception ex)
        {
            Log.Error(LogCat.Net,
                $"Failed to deliver scheduled notification for player {playerId}", ex);
        }
    }

    private void DeliverScheduledNotifications(uint playerId)
    {
        var service = GetPlayerService(playerId);
        if (service == null || !_scheduledNotifications.TryGetValue(playerId, out var messages)) return;

        while (messages.TryDequeue(out var message))
            service.SendNotification(new NotificationZeus { Text = message });

        _scheduledNotifications.TryRemove(new KeyValuePair<uint, ConcurrentQueue<string>>(playerId, messages));
    }

    public bool AddUser(uint userId, Guid sessionId)
    {
        var result = true;
        if (!UserConnected(userId, out var playerInfo))
        {
            var chatPlayer = new ChatPlayer
            {
                Nickname = PlayerChatText.Plain(_playerDatabase.GetPlayerName(userId)),
                PlayerId = userId
            };

            var data = _playerDatabase.GetPlayerDataNoWait(userId);

            var connection = new ConnectionInfo(sessionId, chatPlayer, data is { Role: PlayerRole.Admin or PlayerRole.Core });
            lock (_chatMuteLock)
            {
                foreach (var targetId in Databases.MasterServerDatabase.GetChatMutes(userId).GetAwaiter().GetResult())
                    connection.Ignored.TryAdd(targetId, 0);
                result = _connectedUsers.TryAdd(userId, connection);
            }
        }
        else
        {
            playerInfo.UiId = UiId.Home;
            playerInfo.Guid = sessionId;
            playerInfo.Online = true;
            // The squad still holds the session this player had before they dropped, which is dead
            // now. Without this they stay listed for everyone else but never hear from the squad again.
            if (playerInfo.SquadId is { } squadId && _squads.TryGetValue(squadId, out var squad))
            {
                squad.RebindPlayer(userId, sessionId);
            }
        }

        if (ChatBanList.Shared.Active(userId, DateTimeOffset.UtcNow) is { } chatBan)
            _scheduledNotifications.GetOrAdd(userId, _ => new ConcurrentQueue<string>()).Enqueue(chatBan.Warning);
        QueueScheduledNotificationDelivery(userId);
        LiveStateChanged();
        return result;
    }

    // sessionId is the session asking to be torn down. A player who reconnected before their old
    // session finished dying is already back under a new one, and tearing that down would log out
    // and unsquad someone who is online.
    public bool RemoveUser(uint userId, Guid? sessionId = null)
    {
        if (!UserConnected(userId, out var playerInfo)) return false;
        if (sessionId is not null && playerInfo.Guid != sessionId) return false;

        playerInfo.Online = false;
        LiveStateChanged();
        _matchmaker.RemovePlayer(userId, null);
        _waitingArenaEnabled.TryRemove(userId, out _);
        CloseEmptyCustomGames();
        var customId = playerInfo.CustomGameId;
        var gameInstanceId = playerInfo.GameInstanceId;
        if (customId.HasValue && TryGetCustomGame(customId.Value, out var list))
        {
            if (list.custom.GameInfo.Status != CustomGameStatus.Preparing) return false;
            RemoveFromCustomGame(userId);
        }
        else if (gameInstanceId is not null && _gameInstances.TryGetValue(gameInstanceId, out var gameInstance))
        {
            if (gameInstance.HasLobby() && !gameInstance.IsOver()) return false;
            gameInstance.PlayerLeftInstance(userId, KickReason.MatchQuit);
        }

        // Read before the removal, because leaving the squad needs the connection info that is
        // about to go. The paths above that bail out keep the seat on purpose: those players are
        // still in a match and get their session rebound when they come back.
        var playerSquadId = playerInfo.SquadId;
        CancelAllSquadInvites(userId, playerInfo);
        if (!_connectedUsers.TryRemove(userId, out _)) return false;

        LeaveSquadOnDisconnect(userId, playerSquadId);
        return true;
    }

    // A dropped player has to give up their squad seat: nothing can reach them any more, the
    // leader cannot kick a member the server no longer knows, and they come back squadless while
    // everyone else still sees them in the list.
    private void LeaveSquadOnDisconnect(uint playerId, ulong? squadId)
    {
        if (squadId is null || !_squads.TryGetValue(squadId.Value, out var squad)) return;

        RemoveSquadFromQueue(squadId.Value);
        squad.RemovePlayer(playerId);
    }

    public bool UpdateChatName(uint userId, string newName)
    {
        if (!UserConnected(userId, out var playerInfo)) return false;

        playerInfo.ChatInfo.Nickname = newName;
        return true;
    }

    public async Task NotifyFriends(uint playerId)
    {
        var currentFriends = await _playerDatabase.GetFriends(playerId);
        foreach (var friend in FriendUpdateRecipients(playerId, currentFriends))
        {
            var info = friend == playerId ? currentFriends : await _playerDatabase.GetFriends(friend);
            if (UserConnected(friend, out var friendInfo) &&
                GetService<IServicePlayer>(friendInfo.Guid, ServiceId.ServicePlayer, out var servicePlayer))
            {
                servicePlayer.SendPlayerUpdate(new PlayerUpdate
                {
                    Friends = info
                });
            }
        }
    }

    // Login and scene changes reach friends through NotifyFriends, but a departed player has no
    // friend list left to walk, so the caller captures who listed them before removing them.
    public async Task NotifyFriendsOfDeparture(IEnumerable<uint> friendIds)
    {
        foreach (var friend in friendIds)
        {
            if (!UserConnected(friend, out var friendInfo) ||
                !GetService<IServicePlayer>(friendInfo.Guid, ServiceId.ServicePlayer, out var servicePlayer))
                continue;

            servicePlayer.SendPlayerUpdate(new PlayerUpdate
            {
                Friends = await _playerDatabase.GetFriends(friend)
            });
        }
    }

    // The owner must receive their own list after an add/remove. Once a relationship is removed,
    // neither player appears in the other's current list, so notifying current friends alone leaves
    // both clients displaying the deleted relationship until reconnect.
    internal static IEnumerable<uint> FriendUpdateRecipients(uint playerId, IEnumerable<FriendInfo> currentFriends) =>
        currentFriends.Select(friend => friend.PlayerId).Append(playerId).Distinct();

    public void NotifyCurrency(uint playerId, Dictionary<CurrencyType, float> currency)
    {
        if (UserConnected(playerId, out var playerInfo) &&
            GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out var servicePlayer))
            servicePlayer.SendPlayerUpdate(new PlayerUpdate { Currency = currency });
    }

    public void NotifyLeague(uint playerId, League league)
    {
        if (UserConnected(playerId, out var playerInfo) &&
            GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out var servicePlayer))
        {
            servicePlayer.SendPlayerUpdate(new PlayerUpdate
            {
                League = league
            });
        }
    }

    public void NotifyInventory(uint playerId, List<InventoryItem> inventory)
    {
        if (UserConnected(playerId, out var playerInfo) &&
            GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out var servicePlayer))
        {
            // A bought or granted shop item is no longer new to the player.
            servicePlayer.SendPlayerUpdate(new PlayerUpdate { Inventory = inventory, NewItems = ShopNewItems.For(playerId) });
        }
    }

    public async Task NotifyRequests(uint playerId, bool requestsForMe, bool requestsFromMe)
    {
        if (!UserConnected(playerId, out var playerInfo) ||
            !GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out var servicePlayer)) return;

        servicePlayer.SendPlayerUpdate(new PlayerUpdate
        {
            RequestsFromFriends = requestsForMe ? await _playerDatabase.GetFriendRequestsFor(playerId) : null,
            RequestsFromMe = requestsFromMe ? await _playerDatabase.GetFriendRequestsFrom(playerId) : null
        });
    }

    public void UserUiChanged(uint userId, UiId uiId, float duration)
    {
        if (!UserConnected(userId, out var info)) return;
        bool editorChanged = (info.UiId == UiId.MapEditor) != (uiId == UiId.MapEditor);
        info.UiId = uiId;
        info.UiDuration = duration;
        if (editorChanged) LiveStateChanged();
    }

    public UiId? GetUiId(uint userId)
    {
        if (!UserConnected(userId, out var info)) return null;
        return info.UiId;
    }

    public bool UpdateScene(uint userId, Scene scene, IServiceScene sceneService, bool enterInstance)
    {
        if (!UserConnected(userId, out var info)) return false;
        info.ActiveScene = scene;
        LiveStateChanged();
        if (scene.Type == SceneType.Lobby) SendClanDraft(userId);
        // Stop the match's broadcasts before the scene change is sent: block updates queued after it
        // reach a client whose zone listener is already gone (logged there as unhandled BlockUpdates).
        if (scene.Type == SceneType.MainMenu && info.GameInstanceId != null &&
            _gameInstances.TryGetValue(info.GameInstanceId, out var leaving))
            leaving.DetachFromZoneStreams(userId);
        sceneService.SendChangeScene(scene);
        NotifyFriends(userId).ObserveFailure(LogCat.Player,
            $"Failed to notify friends after scene update for player {userId}");
        switch (scene.Type)
        {
            case SceneType.Lobby:
            case SceneType.Zone:
                if (enterInstance)
                    sceneService.SendEnterInstance(Databases.ConfigDatabase.MasterPublicHost(), 28102,
                        _playerDatabase.GetAuthTokenForPlayer(userId));
                break;
            case SceneType.MainMenu when info.GameInstanceId != null:
                if (_gameInstances.TryGetValue(info.GameInstanceId, out var instance))
                {
                    instance.PlayerLeftInstance(userId, KickReason.MatchQuit);
                }
                break;
        }
        return true;
    }

    // forceEnterInstance is for a zone that replaces another one the player never left: the scene
    // does not change from the menu, but the client still has to reconnect to the new instance.
    public bool UpdateScene(uint userId, Scene scene, bool forceEnterInstance = false)
    {
        if (!UserConnected(userId, out var playerInfo)) return false;
        var guid = playerInfo.Guid;
        var oldScene = playerInfo.ActiveScene;
        playerInfo.ActiveScene = scene;
        LiveStateChanged();
        if (scene.Type == SceneType.MainMenu && !playerInfo.Online)
        {
            RemoveUser(userId);
        }
        return GetService<IServiceScene>(guid, ServiceId.ServiceScene, out var sceneService) &&
               UpdateScene(userId, scene, sceneService, forceEnterInstance || oldScene is SceneMainMenu);
    }

    public Scene GetLastScene(uint userId)
    {
        if (!UserConnected(userId, out var playerInfo)) return new SceneMainMenu();
        // An admitted spectator may reconnect while viewing results or finish
        // loading after match end. Keep that seat; the zone resends final state.
        // New admissions to ended matches remain rejected by the spectate path.
        return playerInfo.GameInstanceId != null ? playerInfo.ActiveScene ?? new SceneMainMenu() : new SceneMainMenu();
    }

    public void UserEnterScene(uint userId)
    {
        if (!UserConnected(userId, out var player)) return;
        var scene = player.ActiveScene;
        if (scene == null) return;
        switch (scene.Type)
        {
            case SceneType.MainMenu:
                if (GetService<IServiceMatchmaker>(player.Guid, ServiceId.ServiceMatchmaker, out var queueService))
                    _matchmaker.RefreshIdleState(userId, queueService);
                // A client that has just reached the menu, after logging back in or leaving a
                // match, may have missed the squad state pushed while it was still loading.
                if (player.SquadId is { } squadId && _squads.TryGetValue(squadId, out var squad))
                {
                    squad.SendUpdateTo(userId);
                }

                break;
            case SceneType.Lobby:
                break;
            case SceneType.Zone:
                if (player.GameInstanceId != null &&
                    _gameInstances.TryGetValue(player.GameInstanceId, out var instance))
                {
                    instance.PlayerEnterScene(userId);
                }

                break;
        }
    }

    public bool RegisterService(Guid sessionId, IService service, ServiceId serviceId) =>
        _services.GetOrAdd(sessionId, _ => new Dictionary<ServiceId, IService>()).TryAdd(serviceId, service);

    public bool RegisterMatchService(Guid sessionId, IService service, ServiceId serviceId) =>
        _matchServices.GetOrAdd(sessionId, _ => new Dictionary<ServiceId, IService>()).TryAdd(serviceId, service);

    public void RemoveServices(Guid sessionId) => _services.TryRemove(sessionId, out _);

    public void RemoveMatchServices(Guid sessionId)
    {
        _matchServices.TryRemove(sessionId, out _);
        var player = _connectedUsers.Values.FirstOrDefault(p => p.MatchGuid == sessionId);
        if (player?.GameInstanceId == null) return;
        _gameInstances.TryGetValue(player.GameInstanceId, out var gameInstance);
        gameInstance?.RemoveService(sessionId);
        gameInstance?.RemoveService(player.Guid);
    }

    public List<CustomGameInfo> GetCustomGames()
    {
        CloseEmptyCustomGames();
        List<CustomGameInfo> games;
        lock (_customGamesLock)
            games = _customGamePlayerLists.Values.Select(x => x.custom.GameInfo).ToList();

        foreach (var (instanceId, initiator) in _matchmakerGames)
        {
            if (!_gameInstances.TryGetValue(instanceId, out var instance) || !instance.IsStarted || instance.IsOver())
                continue;

            var gameMode = initiator.GetGameMode().GetCard<CardGameMode>();
            if (gameMode?.Ranking is not (GameRankingType.Friendly or GameRankingType.Ranked)) continue;
            var mapInfo = instance.GetMapInfo();
            if (mapInfo == null) continue;

            var browserId = _spectatableMatches.GetOrAdd(instanceId,
                _ => unchecked((ulong)Interlocked.Increment(ref _nextSpectatableMatchId)));
            _spectatableMatchIds[browserId] = instanceId;
            var match = gameMode.MatchMode.GetCard<CardMatch>();
            var modeName = gameMode.Ranking == GameRankingType.Ranked
                ? CatalogueHelper.ModeNameRanked
                : CatalogueHelper.ModeNameFriendly;
            games.Add(new CustomGameInfo
            {
                Id = browserId,
                GameName = $"{modeName} (spectate only)",
                StarterNickname = "Matchmaking",
                Players = initiator.PlayerCount,
                MaxPlayers = initiator.MaxPlayers,
                Private = false,
                MapInfo = mapInfo,
                BuildTime = match?.Data switch
                {
                    MatchDataShieldCapture data => data.Build1Time,
                    MatchDataShieldRush2 data => data.Build1Time,
                    _ => 0
                },
                RespawnTimeMod = 0,
                HeroSwitch = false,
                SuperSupply = false,
                AllowBackfilling = false,
                ForceThirdPerson = false,
                ResourceCap = match?.ResourceCap ?? 7500,
                InitResource = match?.InitResource ?? 2000,
                Status = CustomGameStatus.Match
            });
        }

        return games;
    }

    private bool GetCustomGame(uint playerId, [MaybeNullWhen(false)] out CustomGamePlayerGroup custom)
    {
        custom = null;
        if (!UserConnected(playerId, out var info)) return false;
        var playerCustomGame = info.CustomGameId;
        if (playerCustomGame != null && TryGetCustomGame(playerCustomGame.Value, out var cust))
        {
            custom = cust.custom;
        }
        else
        {
            custom = null;
        }

        return custom != null;
    }

    public ulong? AddCustomGame(string name, string password, uint playerId)
    {
        lock (BNLReloadedServer.Clans.ClanCompetition.Gate)
        {
            if (BNLReloadedServer.Clans.ClanCompetition.IsReserved(playerId)) return null;
            if (!UserConnected(playerId, out var playerInfo)) return null;
            RemoveFromCustomGame(playerId);
            var newCustom = CatalogueFactory.CreateCustomGame(name, password,
                Databases.PlayerDatabase.GetPlayerProfile(playerId).Nickname ?? string.Empty);
            var playerGuid = playerInfo.Guid;
            var sender = new SessionSender(server);
            sender.Subscribe(playerGuid);
            var matchService = new ServiceMatchmaker(sender);
            var customRoom = new RoomIdCustomGame
            {
                CustomGameId = newCustom.Id
            };

            var playerGroup = new CustomGamePlayerGroup(matchService)
            {
                Password = password,
                GameInfo = newCustom,
                ChatRoom = new ChatRoom(customRoom, new SessionSender(server))
            };
            playerInfo.CustomGameId = newCustom.Id;
            playerGroup.AddPlayer(playerId, true, _playerDatabase.GetPlayerProfile(playerId));
            if (GetService<IServiceChat>(playerGuid, ServiceId.ServiceChat, out var chatService))
            {
                playerGroup.ChatRoom.AddToRoom(playerGuid, chatService);
            }

            AddCustomGameEntry(newCustom.Id, (playerGroup, sender));
            LiveStateChanged();
            return newCustom.Id;
        }
    }

    // A retained reconnect seat is not an occupant. Check the current room ID too:
    // older clients could create another room without leaving their previous roster.
    private void CloseEmptyCustomGames()
    {
        lock (BNLReloadedServer.Clans.ClanCompetition.Gate)
        {
            ulong[] ids;
            lock (_customGamesLock) ids = _customGamePlayerLists.Keys.ToArray();
            var occupied = _connectedUsers.Values
                .Where(p => p.Online && p.CustomGameId.HasValue)
                .Select(p => p.CustomGameId!.Value).ToHashSet();
            foreach (var id in ids)
                if (!occupied.Contains(id)) RemoveCustomGame(id);
        }
    }

    public bool RemoveCustomGame(ulong gameId)
    {
        lock (BNLReloadedServer.Clans.ClanCompetition.Gate)
            return RemoveCustomGameCore(gameId);
    }

    private bool RemoveCustomGameCore(ulong gameId)
    {
        // Unpublish before callbacks: removing the last player can re-enter closure.
        (CustomGamePlayerGroup custom, ISender customSender) room;
        lock (_customGamesLock)
        {
            if (!_customGamePlayerLists.Remove(gameId, out room)) return false;
        }
        foreach (var (playerId, info) in _connectedUsers.ToArray())
        {
            // Never follow a stale roster entry into the player's newer room.
            if (info.CustomGameId != gameId) continue;
            RemoveFromCustomGame(playerId);
            if (info.GameInstanceId is { } instanceId &&
                instanceId == room.custom.GameInstanceId &&
                _gameInstances.TryGetValue(instanceId, out var instance))
                instance.PlayerLeftInstance(playerId, KickReason.MatchQuit);
        }
        room.customSender.UnsubscribeAll();
        room.custom.ChatRoom.ClearRoom();
        LiveStateChanged();
        return true;
    }

    public CustomGameJoinResult AddToCustomGame(uint playerId, ulong gameId, string password)
    {
        lock (BNLReloadedServer.Clans.ClanCompetition.Gate)
        {
            if (BNLReloadedServer.Clans.ClanCompetition.IsReserved(playerId)) return CustomGameJoinResult.GameStarted;
            // The client can invoke Join by double-clicking a disabled browser row. Matchmaking
            // browser entries are deliberately spectate-only, so reject that path explicitly.
            if (_spectatableMatchIds.ContainsKey(gameId)) return CustomGameJoinResult.GameStarted;
            if (!UserConnected(playerId, out var playerInfo) || !TryGetCustomGame(gameId, out var customGame)) return CustomGameJoinResult.NoSuchGame;
            var playerGuid = playerInfo.Guid;
            if (password != customGame.custom.Password && !playerInfo.IsAdmin) return CustomGameJoinResult.WrongPassword;
            if (!customGame.custom.GameInfo.AllowBackfilling && !playerInfo.IsAdmin &&
                customGame.custom.GameInfo.Status != CustomGameStatus.Preparing) return CustomGameJoinResult.GameStarted;
            // Subscribed first so the roster broadcast from AddPlayer reaches the joiner too.
            customGame.customSender.Subscribe(playerGuid);
            var joinResult = customGame.custom.AddPlayer(playerId, false, _playerDatabase.GetPlayerProfile(playerId));
            if (joinResult != CustomGameJoinResult.Accepted)
            {
                customGame.customSender.Unsubscribe(playerGuid);
                return joinResult;
            }

            if (playerInfo.CustomGameId != gameId) RemoveFromCustomGame(playerId);
            playerInfo.CustomGameId = gameId;
            if (GetService<IServiceChat>(playerGuid, ServiceId.ServiceChat, out var chatService))
            {
                customGame.custom.ChatRoom.AddToRoom(playerGuid, chatService);
            }
            LiveStateChanged();
            return CustomGameJoinResult.Accepted;
        }
    }

    public bool BackfillCustomGame(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var customId = playerInfo.CustomGameId;
        if (!customId.HasValue) return false;
        var gameId = customId.Value;
        if (!TryGetCustomGame(gameId, out var customGame)) return false;
        var playerGuid = playerInfo.Guid;
        playerInfo.GameInstanceId = customGame.custom.GameInstanceId;

        if (!GetService<IServiceScene>(playerGuid, ServiceId.ServiceScene, out var sceneService)) return false;
        var scene = new SceneLobby
        {
            MyTeam = customGame.custom.GetTeamForPlayer(playerId),
            GameMode = CatalogueHelper.ModeCustom.Key
        };
        UpdateScene(playerId, scene, sceneService, true);
        return true;
    }

    public CustomGameSpectateResult CheckSpectateCustomGame(uint playerId, ulong gameId, string password)
    {
        // Live browser ids also have the high bit set. Resolve registered live
        // matches before treating an otherwise unclaimed id as a replay.
        if (_spectatableMatchIds.TryGetValue(gameId, out var instanceId))
        {
            if (!UserConnected(playerId, out _) ||
                !_matchmakerGames.TryGetValue(instanceId, out var initiator) ||
                !_gameInstances.TryGetValue(instanceId, out var instance) || !instance.IsStarted || instance.IsOver())
                return CustomGameSpectateResult.NoSuchGame;
            return initiator.IsMaxSpectators()
                ? CustomGameSpectateResult.TooManySpectators
                : CustomGameSpectateResult.Accepted;
        }

        if (ReplayStore.IsReplayId(gameId)) return CheckReplay(playerId, gameId);

        if (!UserConnected(playerId, out var playerInfo) || !TryGetCustomGame(gameId, out var customGame))
            return CustomGameSpectateResult.NoSuchGame;

        if (password != customGame.custom.Password && !playerInfo.IsAdmin) return CustomGameSpectateResult.WrongPassword;
        if (customGame.custom.IsMaxSpectators()) return CustomGameSpectateResult.TooManySpectators;
        return customGame.custom.GameInfo.Status switch
        {
            CustomGameStatus.Preparing => CustomGameSpectateResult.GameNotStartedYet,
            CustomGameStatus.Lobby => CustomGameSpectateResult.GameInLobbyYet,
            CustomGameStatus.Match => CustomGameSpectateResult.Accepted,
            _ => CustomGameSpectateResult.NoSuchGame
        };
    }

    public bool SpectateCustomGame(uint playerId, ulong gameId)
    {
        if (_spectatableMatchIds.TryGetValue(gameId, out var instanceId))
        {
            if (!UserConnected(playerId, out var info) ||
                !_matchmakerGames.TryGetValue(instanceId, out var initiator) ||
                !_gameInstances.TryGetValue(instanceId, out var match) || !match.IsStarted || match.IsOver() ||
                !initiator.AddSpectator(playerId)) return false;

            info.CustomGameId = null;
            info.GameInstanceId = instanceId;
            match.SendUserToZone(playerId);
            return true;
        }

        if (ReplayStore.IsReplayId(gameId)) return WatchReplay(playerId, gameId);

        if (!UserConnected(playerId, out var playerInfo) || !TryGetCustomGame(gameId, out var customGame) ||
            customGame.custom.GameInstanceId is null ||
            !_gameInstances.TryGetValue(customGame.custom.GameInstanceId, out var instance) ||
            !instance.IsStarted || instance.IsOver()) return false;

        if (!customGame.custom.AddSpectator(playerId)) return false;
        playerInfo.CustomGameId = gameId;
        playerInfo.GameInstanceId = customGame.custom.GameInstanceId;
        instance.SendUserToZone(playerId);
        return true;
    }

    public bool RemoveFromCustomGame(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var customId = playerInfo.CustomGameId;
        if (!customId.HasValue) return false;
        var gameId = customId.Value;
        var playerGuid = playerInfo.Guid;
        if (!TryGetCustomGame(gameId, out var customGame))
        {
            playerInfo.CustomGameId = null;
            GetService<IServiceMatchmaker>(playerGuid, ServiceId.ServiceMatchmaker, out var staleMatchService);
            staleMatchService?.SendExitCustomGame();
            LiveStateChanged();
            return true;
        }
        if (GetService<IServiceChat>(playerGuid, ServiceId.ServiceChat, out var chatService))
        {
            customGame.custom.ChatRoom.RemoveFromRoom(playerGuid, chatService);
        }

        customGame.custom.RemoveSpectator(playerId);
        customGame.custom.RemovePlayer(playerId);
        customGame.customSender.Unsubscribe(playerGuid);

        playerInfo.CustomGameId = null;
        GetService<IServiceMatchmaker>(playerGuid, ServiceId.ServiceMatchmaker, out var matchService);
        matchService?.SendExitCustomGame();
        lock (BNLReloadedServer.Clans.ClanCompetition.Gate)
        {
            if (!_connectedUsers.Values.Any(p => p.Online && p.CustomGameId == gameId))
                RemoveCustomGame(gameId);
        }
        LiveStateChanged();
        return true;
    }

    public bool KickFromCustomGame(uint playerId, uint kickerId)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var customId = playerInfo.CustomGameId;
        if (!customId.HasValue) return false;
        var gameId = customId.Value;
        if (!TryGetCustomGame(gameId, out var customGame)) return false;
        if (!customGame.custom.KickPlayer(playerId, kickerId)) return false;
        var playerGuid = playerInfo.Guid;
        customGame.customSender.Unsubscribe(playerGuid);
        if (GetService<IServiceChat>(playerGuid, ServiceId.ServiceChat, out var chatService))
        {
            customGame.custom.ChatRoom.RemoveFromRoom(playerGuid, chatService);
        }
        playerInfo.CustomGameId = null;
        GetService<IServiceMatchmaker>(playerGuid, ServiceId.ServiceMatchmaker, out var matchService);
        matchService?.SendExitCustomGame();
        LiveStateChanged();
        return true;
    }

    public bool SwitchTeam(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var customId = playerInfo.CustomGameId;
        if (!customId.HasValue) return false;
        var gameId = customId.Value;
        if (!TryGetCustomGame(gameId, out var customGame)) return false;
        if (customGame.custom.GameInfo.Status != CustomGameStatus.Preparing)
        {
            // New and returning players can choose an open seat before requesting
            // BackfillCustomGame. Live team switching is a separate, host-controlled action.
            if (playerInfo.GameInstanceId is null && customGame.custom.GameInstanceId is { } instanceId &&
                _gameInstances.TryGetValue(instanceId, out var instance) && instance is GameInstance inProgress &&
                inProgress.CanChooseCustomRoomTeam(customGame.custom, playerId))
                return customGame.custom.TrySwitchInMatch(playerId, out _, beforeJoining: true);
            return GetGameInstance(playerId) is GameInstance match && match.SwitchCustomTeam(playerId);
        }
        customGame.custom.SwapTeam(playerId);
        return true;
    }

    public bool UpdateCustomSettings(uint playerId, CustomGameSettings settings)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var customId = playerInfo.CustomGameId;
        if (!customId.HasValue) return false;
        var gameId = customId.Value;
        if (!TryGetCustomGame(gameId, out var customGame)) return false;
        customGame.custom.UpdateSettings(playerId, settings);
        return true;
    }

    public bool UpdateCustomRandomHeroes(uint playerId, bool enabled)
    {
        if (!UserConnected(playerId, out var playerInfo) || !playerInfo.CustomGameId.HasValue) return false;
        if (!TryGetCustomGame(playerInfo.CustomGameId.Value, out var customGame)) return false;
        customGame.custom.UpdateRandomHeroes(playerId, enabled);
        return true;
    }

    public bool UpdateCustomFillBots(uint playerId, bool enabled, byte limit = 10)
    {
        if (!UserConnected(playerId, out var playerInfo) || !playerInfo.CustomGameId.HasValue) return false;
        if (!TryGetCustomGame(playerInfo.CustomGameId.Value, out var customGame)) return false;
        return customGame.custom.UpdateFillBots(playerId, enabled, limit);
    }

    public bool UpdateCustomTestDummies(uint playerId, bool enabled)
    {
        if (!UserConnected(playerId, out var playerInfo) || !playerInfo.CustomGameId.HasValue) return false;
        if (!TryGetCustomGame(playerInfo.CustomGameId.Value, out var customGame)) return false;
        return customGame.custom.UpdateTestDummies(playerId, enabled);
    }

    public bool UpdateCustomTeamOption(uint playerId, bool switching, bool enabled)
    {
        if (!UserConnected(playerId, out var playerInfo) || !playerInfo.CustomGameId.HasValue) return false;
        if (!TryGetCustomGame(playerInfo.CustomGameId.Value, out var customGame)) return false;
        return customGame.custom.UpdateTeamOption(playerId, switching, enabled);
    }

    public bool UpdateCustomTeamCombat(uint playerId, bool enabled)
    {
        if (!UserConnected(playerId, out var playerInfo) || !playerInfo.CustomGameId.HasValue) return false;
        if (!TryGetCustomGame(playerInfo.CustomGameId.Value, out var customGame)) return false;
        return customGame.custom.UpdateTeamCombat(playerId, enabled);
    }

    public bool UpdateCustomThirdPerson(uint playerId, bool enabled)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var customId = playerInfo.CustomGameId;
        if (!customId.HasValue) return false;
        if (!TryGetCustomGame(customId.Value, out var customGame)) return false;
        customGame.custom.UpdateThirdPerson(playerId, enabled);
        return true;
    }

    public CustomGameUpdate? GetFullCustomGameUpdate(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo)) return null;
        var customId = playerInfo.CustomGameId;
        if (!customId.HasValue) return null;
        var gameId = customId.Value;
        return TryGetCustomGame(gameId, out var customGame) ? customGame.custom.GetCustomGameUpdate() : null;
    }

    public bool StartCustomGame(uint playerId, string? signedMap)
    {
        if (!UserConnected(playerId, out var info)) return false;
        var customId = info.CustomGameId;
        if (!customId.HasValue) return false;
        var gameId = customId.Value;
        if (!TryGetCustomGame(gameId, out var customGame)) return false;

        MapData? map = null;
        if (signedMap != null)
        {
            var handler = new JsonWebTokenHandler();
            var jsonWebToken = handler.ReadJsonWebToken(signedMap);

            var rawPayload = jsonWebToken.EncodedPayload;
            var mapJson = Base64UrlEncoder.Decode(rawPayload);

            map = JsonSerializer.Deserialize<MapData>(mapJson, JsonHelper.DefaultSerializerSettings);
        }
        else if (customGame.custom.GameInfo.MapInfo is MapInfoCard mapCard)
        {
            map = Databases.MapDatabase.LoadMapData(mapCard.MapKey);
        }

        if (map == null || customGame.custom.GameInfo.MapInfo == null) return false;
        if (!customGame.custom.StartIntoLobby(playerId)) return false;

        var gameInstance = new GameInstance(matchServer, server, Guid.NewGuid().ToString(), customGame.custom);
        customGame.custom.GameInstanceId = gameInstance.GameInstanceId;

        gameInstance.SetMap(customGame.custom.GameInfo.MapInfo, map);
        gameInstance.CreateLobby(CatalogueHelper.ModeCustom.Key, customGame.custom.GameInfo.MapInfo);
        if (!_gameInstances.TryAdd(gameInstance.GameInstanceId, gameInstance)) return false;
        foreach (var player in customGame.custom.PlayersSnapshot())
        {
            if (!UserConnected(player.Id, out var playerInfo)) continue;
            playerInfo.GameInstanceId = gameInstance.GameInstanceId;
            var guid = playerInfo.Guid;
            if (!GetService<IServiceScene>(guid, ServiceId.ServiceScene, out var sceneService)) continue;
            var scene = new SceneLobby
            {
                MyTeam = player.Team,
                GameMode = CatalogueHelper.ModeCustom.Key
            };
            UpdateScene(player.Id, scene, sceneService, true);
        }
        return true;
    }

    public bool StartMapEditorGame(uint playerId, MapData map, Key heroKey, TeamType team)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var dummyInitiator = new DummyGameInitiator(CatalogueHelper.ModeCustom, map, team, true);
        var gameInstance = new GameInstance(matchServer, server, Guid.NewGuid().ToString(), dummyInitiator);
        dummyInitiator.GameInstanceId = gameInstance.GameInstanceId;
        gameInstance.SetMap(null, map);
        gameInstance.SetMatchKey(dummyInitiator.MatchCard.Key);
        _gameInstances.TryAdd(gameInstance.GameInstanceId, gameInstance);
        playerInfo.GameInstanceId = gameInstance.GameInstanceId;
        gameInstance.StartMatch([Databases.PlayerDatabase.GetDummyPlayerLobbyInfo(playerId, heroKey, team)]);
        LiveStateChanged();
        return true;
    }

    public bool StartTutorialGame(uint playerId)
    {
        if (!UserConnected(playerId, out var info) || info.GameInstanceId != null || info.SquadId != null) return false;
        var card = CatalogueHelper.MapList.Tutorial.GetCard<CardMap>();
        var map = Databases.MapDatabase.LoadMapData(CatalogueHelper.MapList.Tutorial);
        var mode = CatalogueHelper.ModeTutorial;
        if (card?.Data == null || map?.BlocksData is not { Length: > 0 } || mode?.MatchMode.GetCard<CardMatch>()?.Data is not MatchDataTutorial) return false;
        if (!GetService<IServiceMatchmaker>(info.Guid, ServiceId.ServiceMatchmaker, out var service)) return false;
        LeaveQueue(playerId, service);
        var initiator = new DummyGameInitiator(mode, map, TeamType.Team1, false);
        var game = new GameInstance(matchServer, server, Guid.NewGuid().ToString(), initiator);
        initiator.GameInstanceId = game.GameInstanceId;
        game.SetMap(new MapInfoCard {MapKey=card.Key}, map);
        game.SetMatchKey(initiator.MatchCard.Key);
        if (!_gameInstances.TryAdd(game.GameInstanceId, game)) return false;
        info.GameInstanceId = game.GameInstanceId;
        game.StartMatch([Databases.PlayerDatabase.GetDummyPlayerLobbyInfo(playerId, Catalogue.Key("unit_hero_sarge_stone"), TeamType.Team1)]);
        LiveStateChanged(); return true;
    }

    public bool StartTimeTrialGame(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        if (playerInfo.GameInstanceId != null) return false;
        if (!TimeAssaultCourses.TryLoad(null, out var course, out var map)) return false;
        return StartTimeTrialGame(playerId, playerInfo, false, course!, map!);
    }

    public bool StartTimeTrialCourse(uint playerId, Key mapKey, IServiceMatchmaker service)
    {
        if (!UserConnected(playerId, out var playerInfo) || playerInfo.GameInstanceId != null || playerInfo.SquadId != null) return false;
        if (!TimeAssaultCourses.TryLoad(mapKey, out var course, out var map)) return false;
        // Validate before changing queue state; a forged or unavailable course leaves the player where they were.
        LeaveQueue(playerId, service);
        return StartTimeTrialGame(playerId, playerInfo, false, course!, map!);
    }

    public bool RestartTimeTrialGame(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var instance = GetGameInstance(playerId);
        if (instance == null || instance.GetGameMode() != CatalogueHelper.ModeTimeTrial.Key) return false;
        // The client sends this for every frame the recall key is held, so a course that is still
        // loading is a restart already in flight — dropping those is what keeps one keypress from
        // spawning a zone per frame.
        if (!instance.IsStarted) return false;
        if (instance.GetMapInfo() is not MapInfoCard currentMap ||
            !TimeAssaultCourses.TryLoad(currentMap.MapKey, out var course, out var map)) return false;

        // Dropping the instance id first keeps the teardown from pushing the player back to the
        // main menu: the restarted zone replaces the old one directly.
        playerInfo.GameInstanceId = null;
        instance.PlayerLeftInstance(playerId, KickReason.MatchQuit);

        return StartTimeTrialGame(playerId, playerInfo, true, course!, map!);
    }

    private bool StartTimeTrialGame(uint playerId, ConnectionInfo playerInfo, bool restart, TimeTrialCourse course, MapData map)
    {
        var initiator = new DummyGameInitiator(CatalogueHelper.ModeTimeTrial, map, TeamType.Team1, false);
        var gameInstance = new GameInstance(matchServer, server, Guid.NewGuid().ToString(), initiator);
        initiator.GameInstanceId = gameInstance.GameInstanceId;
        // Unlike the map editor the map key has to travel with the instance: the zone resolves the
        // course, and with it the objectives, from the key it is started with.
        gameInstance.SetMap(new MapInfoCard { MapKey = course.Map }, map);
        gameInstance.SetMatchKey(initiator.MatchCard.Key);
        if (!_gameInstances.TryAdd(gameInstance.GameInstanceId, gameInstance)) return false;
        playerInfo.GameInstanceId = gameInstance.GameInstanceId;
        gameInstance.StartMatch(
            [Databases.PlayerDatabase.GetDummyPlayerLobbyInfo(playerId, course.Hero, TeamType.Team1,
                CatalogueHelper.GetCourseDevices(course))], restart);
        LiveStateChanged();
        return true;
    }

    public bool StartGameFromMatchmaker(CardGameMode gameMode, List<PlayerQueueData> team1, List<PlayerQueueData> team2,
        int? playersPerTeam = null)
    {
        var matchInitiator = new MatchmakerInitiator(gameMode, team1, team2, playersPerTeam);
        var gameInstance = new GameInstance(matchServer, server, Guid.NewGuid().ToString(), matchInitiator);
        matchInitiator.GameInstanceId = gameInstance.GameInstanceId;
        gameInstance.CreateLobby(gameMode.Key, null);
        if (!_matchmakerGames.TryAdd(gameInstance.GameInstanceId, matchInitiator) ||
            !_gameInstances.TryAdd(gameInstance.GameInstanceId, gameInstance)) return false;

        foreach (var player in team1)
        {
            if (!UserConnected(player.PlayerId, out var playerInfo)) continue;
            var guid = playerInfo.Guid;
            if (!GetService<IServiceScene>(guid, ServiceId.ServiceScene, out var sceneService)) continue;
            TransferFromWaitingArena(player.PlayerId, playerInfo);
            playerInfo.GameInstanceId = gameInstance.GameInstanceId;
            var scene = new SceneLobby
            {
                MyTeam = TeamType.Team1,
                GameMode = gameMode.Key
            };
            UpdateScene(player.PlayerId, scene, sceneService, true);
        }

        foreach (var player in team2)
        {
            if (!UserConnected(player.PlayerId, out var playerInfo)) continue;
            var guid = playerInfo.Guid;
            if (!GetService<IServiceScene>(guid, ServiceId.ServiceScene, out var sceneService)) continue;
            TransferFromWaitingArena(player.PlayerId, playerInfo);
            playerInfo.GameInstanceId = gameInstance.GameInstanceId;
            var scene = new SceneLobby
            {
                MyTeam = TeamType.Team2,
                GameMode = gameMode.Key
            };
            UpdateScene(player.PlayerId, scene, sceneService, true);
        }

        return true;
    }

    public bool BackfillMatchmakerGame(PlayerQueueData player, TeamType team, string gameInstanceId)
    {
        if (!UserConnected(player.PlayerId, out var playerInfo) || !_matchmakerGames.TryGetValue(gameInstanceId, out var initiator) ||
            !_gameInstances.TryGetValue(gameInstanceId, out var gameInstance) || gameInstance.IsOver()) return false;
        // Recheck at assignment time in case the queue pop was created from a stale
        // snapshot or two confirmation paths raced each other.
        if (initiator.HasParticipated(player.PlayerId)) return false;
        if (!initiator.AddPlayer(player, team)) return false;

        var guid = playerInfo.Guid;

        if (!GetService<IServiceScene>(guid, ServiceId.ServiceScene, out var sceneService))
        {
            initiator.RemovePlayer(player.PlayerId);
            return false;
        }

        TransferFromWaitingArena(player.PlayerId, playerInfo);
        playerInfo.GameInstanceId = gameInstanceId;

        var scene = new SceneLobby
        {
            MyTeam = team,
            GameMode = initiator.GetGameMode()
        };

        UpdateScene(player.PlayerId, scene, sceneService, true);
        return true;
    }

    private ChatRoom? GetChatRoom(uint playerId, RoomId roomId)
    {
        if (!UserConnected(playerId, out _)) return null;
        return roomId.Type switch
        {
            RoomIdType.Team => GetGameInstance(playerId)?.GetChatRoom(playerId, roomId),
            RoomIdType.Squad => GetSquad(playerId, out var squad)
                ? squad.ChatRoom.RoomId.Equals(roomId)
                    ? squad.ChatRoom
                    : null
                : null,
            RoomIdType.CustomGame => GetCustomGame(playerId, out var custom)
                ? custom.ChatRoom.RoomId.Equals(roomId)
                    ? custom.ChatRoom
                    : null
                : null,
            RoomIdType.Global => _globalChatRoom,
            _ => null
        };
    }

    private bool CanUseGlobalChat(ConnectionInfo info) => info.Online &&
        ((info.ActiveScene?.Type == SceneType.MainMenu && info.GameInstanceId == null) ||
         (info.GameInstanceId != null && info.GameInstanceId == _waitingArenaInstanceId));

    public bool SendMessage(uint playerId, RoomId roomId, string message)
    {
        if (!PreparePlayerChat(playerId, ref message)) return false;
        if (roomId is RoomIdGlobal)
        {
            if (!UserConnected(playerId, out var speaker) || !CanUseGlobalChat(speaker) || string.IsNullOrWhiteSpace(message) || message.Length > 500) return false;
            long now = Environment.TickCount64;
            long last = Interlocked.Read(ref speaker.LastGlobalMessage);
            if (now - last < 750 || Interlocked.CompareExchange(ref speaker.LastGlobalMessage, now, last) != last) return false;
            foreach (var (id, recipient) in _connectedUsers.ToArray())
                if (CanUseGlobalChat(recipient) && !recipient.Ignored.ContainsKey(playerId))
                    GetChatService(id)?.SendRoomMessage(roomId, speaker.ChatInfo, message);
            return true;
        }
        var chatRoom = GetChatRoom(playerId, roomId);
        if (chatRoom == null || !UserConnected(playerId, out var playerInfo)) return false;
        chatRoom.SendMessage(playerInfo.ChatInfo, message, IgnorersOf(playerId));
        return true;
    }

    // Sessions of everyone who has muted this speaker. A superset of any single room's members is
    // fine: SendExcept only filters the recipients it was going to send to anyway.
    private List<Guid> IgnorersOf(uint speakerId) =>
        _connectedUsers.Values
            .Where(info => info.Online && info.Ignored.ContainsKey(speakerId))
            .Select(info => info.Guid)
            .ToList();

    public bool SetIgnored(uint playerId, uint targetId, bool ignore)
    {
        if (targetId == 0 || playerId == targetId) return false;
        lock (_chatMuteLock)
        {
            if (!UserConnected(playerId, out var playerInfo) || !playerInfo.Online ||
                playerInfo.Ignored.ContainsKey(targetId) == ignore) return false;

            Databases.MasterServerDatabase.SetChatMute(playerId, targetId, ignore).GetAwaiter().GetResult();
            if (ignore) playerInfo.Ignored.TryAdd(targetId, 0);
            else playerInfo.Ignored.TryRemove(targetId, out _);
            SendIgnores(playerInfo);
            return true;
        }
    }

    // Push the account's full list once the client services are ready, including an empty list.
    public void SendIgnoresTo(uint playerId)
    {
        lock (_chatMuteLock)
        {
            if (UserConnected(playerId, out var playerInfo))
                SendIgnores(playerInfo);
        }
    }

    private void SendIgnores(ConnectionInfo playerInfo)
    {
        if (!GetService<IServiceChat>(playerInfo.Guid, ServiceId.ServiceChat, out var chatService)) return;
        chatService.SendIgnores(playerInfo.Ignored.Keys
            .Select(id => new ChatPlayer { PlayerId = id, Nickname = _playerDatabase.GetPlayerName(id) })
            .ToList());
    }

    public PrivateMessageFailReason? SendMessage(uint playerId, uint receiver, string message)
    {
        if (!PreparePlayerChat(playerId, ref message)) return PrivateMessageFailReason.Ignor;
        if (!UserConnected(playerId, out var me) || !UserConnected(receiver, out var them))
            return PrivateMessageFailReason.Offline;
        if (them.GameInstanceId != null) return PrivateMessageFailReason.Match;
        if (them.Ignored.ContainsKey(playerId)) return PrivateMessageFailReason.Ignor;
        var chatPlayerMe = me.ChatInfo;
        var chatPlayerThem = them.ChatInfo;
        if (!GetService<IServiceChat>(me.Guid, ServiceId.ServiceChat, out var myChatService) ||
            !GetService<IServiceChat>(them.Guid, ServiceId.ServiceChat, out var theirChatService))
            return PrivateMessageFailReason.Offline;

        myChatService.SendPrivateMessage(chatPlayerMe, chatPlayerThem, message);
        theirChatService.SendPrivateMessage(chatPlayerMe, chatPlayerThem, message);
        return null;
    }

    public IGameInstance? GetGameInstance(uint? playerId)
    {
        if (playerId == null || !UserConnected(playerId.Value, out var playerInfo)) return null;
        var playerGameInstance = playerInfo.GameInstanceId;
        if (playerGameInstance == null)
            return null;
        _gameInstances.TryGetValue(playerGameInstance, out var instance);
        return instance;
    }

    public string? GetOnlinePlayerLocation(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo) || !playerInfo.Online) return null;

        if (playerInfo.GameInstanceId != null &&
            _gameInstances.TryGetValue(playerInfo.GameInstanceId, out var instance))
        {
            var location = instance.GetGameMode().GetCard<CardGameMode>()?.Ranking switch
            {
                GameRankingType.Friendly => "Casual game",
                GameRankingType.Ranked => "Ranked game",
                _ => "Custom game"
            };
            return instance.IsPlayerSpectator(playerId) ? "Spectating " + location : location;
        }

        return playerInfo.CustomGameId.HasValue ? "Custom game" : "Menu";
    }

    public void ReturnSpectatorsToMenu(string gameInstanceId)
    {
        if (!_gameInstances.TryGetValue(gameInstanceId, out var instance)) return;
        // Include loading and temporarily disconnected viewers, not just zone connections.
        foreach (var (id, info) in _connectedUsers.ToArray())
            if (info.GameInstanceId == gameInstanceId && instance.IsPlayerSpectator(id))
                instance.PlayerLeftInstance(id, KickReason.MatchQuit);
    }

    public bool RemoveGameInstance(string gameInstanceId)
    {
        foreach (var playerId in _connectedUsers.Keys)
        {
            RemoveFromGameInstance(playerId, gameInstanceId);
        }
        if (_spectatableMatches.TryRemove(gameInstanceId, out var browserId))
            _spectatableMatchIds.TryRemove(browserId, out _);
        var removed = _gameInstances.TryRemove(gameInstanceId, out _);
        if (removed) LiveStateChanged();
        return removed;
    }

    public bool RemoveFromGameInstance(uint playerId, string gameInstanceId)
    {
        if (!UserConnected(playerId, out var playerInfo)) return false;
        if (playerInfo.GameInstanceId != gameInstanceId) return false;
        var wasArena = gameInstanceId == _waitingArenaInstanceId;
        playerInfo.GameInstanceId = null;
        if (wasArena) _waitingArenaInitiator?.RemovePlayer(playerId);
        UpdateScene(playerId, new SceneMainMenu());
        if (wasArena)
        {
            if (GetService<IServiceMatchmaker>(playerInfo.Guid, ServiceId.ServiceMatchmaker, out var arenaService))
                SendWaitingArenaState(playerId, arenaService);
            BroadcastWaitingArenaState();
            if (_waitingArenaInitiator?.PlayerCount == 0)
            { _waitingArenaInstanceId = null; _waitingArenaInitiator = null; }
        }
        LiveStateChanged();

        return true;
    }

    public IEnumerable<(Dictionary<uint, Rating> team1, Dictionary<uint, Rating> team2, string instanceId,
        HashSet<uint> participantHistory, int playersPerTeam)> GetBackfillNeeded(Key gameModeKey)
    {
        var gameInstances = _gameInstances
            .Where(g => g.Value.GetGameMode() == gameModeKey && !g.Value.IsOver() && g.Value.NeedsBackfill()).ToList();
        if (gameInstances.Count == 0) yield break;

        foreach (var (instanceId, instance) in gameInstances)
        {
            if (!_matchmakerGames.TryGetValue(instanceId, out var initiator)) continue;
            var (team1, team2) = instance.GetTeamRatings();
            yield return (team1, team2, instanceId, initiator.GetParticipantHistory(), initiator.PlayersPerTeam);
        }
    }

    public int GetActiveGamesCount(Key gameModeKey) => _gameInstances.Count(g => g.Value.GetGameMode() == gameModeKey);

    public List<QueueSnapshot> GetQueueSnapshot() => _matchmaker.GetQueueSnapshot();

    private static void LiveStateChanged() => ControlPanelEvents.Publish(
        ControlPanelEvent.Status | ControlPanelEvent.Activity | ControlPanelEvent.Players);

    // This roster is region-scoped, matching the client connection. Every row gets
    // exactly one activity; totals are derived from these same rows by the client.
    public PublicHomeSnapshot GetPublicHomeSnapshot()
    {
        var queues = GetQueueSnapshot();
        if (queues.Any(q => q.State == "unavailable"))
            throw new InvalidOperationException("Presence snapshot is temporarily unavailable");
        var queued = queues.SelectMany(q => q.Players).Select(p => p.PlayerId).ToHashSet();
        var players = new List<PublicHomePlayer>();
        foreach (var (id, info) in _connectedUsers.ToArray())
        {
            if (!info.Online) continue;
            var instanceId = info.GameInstanceId;
            var customId = info.CustomGameId;
            var instance = instanceId != null && _gameInstances.TryGetValue(instanceId, out var game)
                && !game.IsOver() ? game : null;
            var spectator = instance?.IsPlayerSpectator(id) ?? false;
            if (!spectator && customId.HasValue)
            {
                CustomGamePlayerGroup? custom = null;
                lock (_customGamesLock)
                {
                    if (_customGamePlayerLists.TryGetValue(customId.Value, out var group)) custom = group.custom;
                }
                spectator = custom?.IsPlayerSpectator(id) ?? false;
            }
            var mode = instance is GameInstance active ? active.PublicMode() : instance != null ? "game" : null;
            players.Add(PublicHomePlayer.Create(id, info.ChatInfo.Nickname ?? $"Player {id}", spectator,
                customId.HasValue, queued.Contains(id), info.UiId == UiId.MapEditor, mode, instance?.IsStarted == true));
        }
        return new PublicHomeSnapshot(1, "region", DateTimeOffset.UtcNow.ToString("O"),
            players.OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase).ThenBy(p => p.Id).ToArray()) { Play = GetPublicPlaySnapshot(queues) };
    }

    private PublicPlaySnapshot GetPublicPlaySnapshot(List<QueueSnapshot> queues)
    {
        var matches = new List<PublicMatch>();
        foreach (var game in GetCustomGames().Where(g => !g.Private && g.Status == CustomGameStatus.Match))
        {
            // The custom browser also contains spectatable Casual/Ranked sessions.
            // Only those matchmaking entries belong in PLAY's ongoing match list.
            if (!_spectatableMatchIds.TryGetValue(game.Id, out var instanceId) ||
                !_matchmakerGames.TryGetValue(instanceId, out var initiator) ||
                initiator.GetGameMode().GetCard<CardGameMode>()?.Ranking is not
                    (GameRankingType.Friendly or GameRankingType.Ranked) ||
                !_gameInstances.TryGetValue(instanceId, out var instance) ||
                !instance.IsStarted || instance.IsOver()) continue;
            var ratings = instance.GetTeamRatings();
            PublicMatchPlayer[] Team(Dictionary<uint, Rating> team) => team.Select(p =>
                new PublicMatchPlayer(p.Key, _playerDatabase.GetPlayerName(p.Key) ?? $"Player {p.Key}", (int)Math.Round(p.Value.Mean * 100.0))).ToArray();
            string mapId = game.MapInfo is MapInfoCard card ? card.MapKey.GetCard<CardMap>()?.Id ?? "" : "";
            matches.Add(new PublicMatch(game.Id.ToString(), game.GameName ?? "Match", mapId, instance.StartedAt, Team(ratings.team1), Team(ratings.team2)));
        }
        PublicMap[] Maps(IEnumerable<Key>? keys) => (keys ?? []).Select(k => k.GetCard<CardMap>()).Where(c => c != null)
            .Select(c => new PublicMap(c!.Id ?? "", c.Name?.Text ?? c.Id ?? "Map")).ToArray();
        var pool = CatalogueHelper.MapList;
        return new PublicPlaySnapshot(DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            queues.SelectMany(q => q.Players.Select(p => new PublicQueuePlayer(p.PlayerId, p.Nickname ?? $"Player {p.PlayerId}", p.JoinTime / 1000, p.Mode,
                (GetGameInstance(p.PlayerId) as GameInstance)?.GameInstanceId == _waitingArenaInstanceId && _waitingArenaInstanceId != null,
                QueueMmr(p.PlayerId)))).ToArray(),
            matches.ToArray(), Maps(pool?.Friendly), Maps(pool?.Ranked))
        {
            Friendly5v5Maps = Maps(CasualMapPool.Filter((pool?.Friendly ?? [])
                .Select(k => k.GetCard<CardMap>()).OfType<CardMap>().Where(m => Databases.MapDatabase.HasMap(m.Key)),
                GameRankingType.Friendly, 5, CasualMapPool.CubeCount).Select(m => m.Key))
        };
    }

    private int? QueueMmr(uint playerId)
    {
        var player=_playerDatabase.GetPlayerDataNoWait(playerId);
        return player==null?null:(int)Math.Round(player.Rating.Mean*100.0);
    }

    public PlayerActivity GetPlayerActivity()
    {
        var byMode = new Dictionary<string, (string? Name, int Players)>();
        var online = 0;
        var inMenu = 0;
        var spectating = 0;

        foreach (var (playerId, info) in _connectedUsers)
        {
            if (!info.Online) continue;
            online++;

            if (info.GameInstanceId != null && _gameInstances.TryGetValue(info.GameInstanceId, out var instance))
            {
                if (instance.IsPlayerSpectator(playerId))
                {
                    spectating++;
                    continue;
                }

                var modeKey = instance.GetGameMode();
                var card = modeKey.GetCard<CardGameMode>();
                var id = card?.Id ?? modeKey.ToString();
                var entry = byMode.GetValueOrDefault(id, (Name: card?.Name, Players: 0));
                byMode[id] = (entry.Name, entry.Players + 1);
                continue;
            }

            // Before the host starts the match, a custom lobby has an ID but no game
            // instance. It is still a custom-game player, not someone in the menu.
            if (info.CustomGameId.HasValue)
            {
                var custom = CatalogueHelper.ModeCustom;
                var customId = custom.Id ?? custom.Key.ToString();
                var entry = byMode.GetValueOrDefault(customId, (Name: custom.Name, Players: 0));
                byMode[customId] = (entry.Name, entry.Players + 1);
                continue;
            }

            inMenu++;
        }

        return new PlayerActivity(online, inMenu,
            byMode.Select(kv => new ModePlayerCount(kv.Key, kv.Value.Name, kv.Value.Players))
                  .OrderByDescending(m => m.Players).ToList(),
            spectating);
    }

    public void JoinQueue(uint playerId, Key gameModeKey, IServiceMatchmaker serviceMatchmaker)
    {
        lock (BNLReloadedServer.Clans.ClanCompetition.Gate)
        {
            if (BNLReloadedServer.Clans.ClanCompetition.IsReserved(playerId)) return;
            if (!MatchmakingEnabled) return;
            if (MmrQueueGuard.Blocked(playerId, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()))
            {
                serviceMatchmaker.SendQueueLeft(playerId);
                GetPlayerService(playerId)?.SendNotification(new NotificationZeus {Text=MmrQueueGuard.Message(playerId,DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())});
                return;
            }

            if (!UserConnected(playerId, out var playerInfo) || _playerDatabase.GetPlayerDataNoWait(playerId) is not { } playerData ||
                _playerDatabase.IsBanned(playerId)) return;

            if (playerInfo.SquadId is not null && _squads.TryGetValue(playerInfo.SquadId.Value, out var squad))
            {
                if (!squad.IsOwner(playerId) && !(CatalogueHelper.GlobalLogic.Squad?.MembersCanEnterQueue ?? false)) return;

                // The squad's own mode, not the caller's: a member whose client is out of date must not
                // drag everyone into a different queue.
                if (squad.GameMode.GetCard<CardGameMode>() != null)
                {
                    gameModeKey = squad.GameMode;
                }

                // A squad formed before the mode's cap was lowered (Casual went from 2 to 1) must not queue as a group.
                if (!CatalogueHelper.SquadFitsMode(squad.PlayerCount, gameModeKey))
                {
                    Log.Info(LogCat.Match, $"Refused queue for squad {playerInfo.SquadId}: {squad.PlayerCount} players exceed the {gameModeKey.GetCard<CardGameMode>()?.Id} squad cap");
                    return;
                }

                if (squad.GetPlayers().Any(BNLReloadedServer.Clans.ClanCompetition.IsReserved) ||
                    squad.GetPlayers().Any(id => MmrQueueGuard.Blocked(id, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())))
                {
                    serviceMatchmaker.SendQueueLeft(playerId);
                    GetPlayerService(playerId)?.SendNotification(new NotificationZeus {Text="A squad member has an unfinished match or an abandonment cooldown."});
                    return;
                }
                var party = new List<(uint, Guid, Rating, ulong?, IServiceMatchmaker)>();
                foreach (var pId in squad.GetPlayers())
                {
                    if (!UserConnected(pId, out var pInfo) || _playerDatabase.GetPlayerDataNoWait(pId) is not { } pData ||
                        _playerDatabase.IsBanned(pId) ||
                        !GetService<IServiceMatchmaker>(pInfo.Guid, ServiceId.ServiceMatchmaker, out var matchmaker))
                    {
                        serviceMatchmaker.SendQueueLeft(playerId);
                        return;
                    }

                    party.Add((pId, pInfo.Guid, pData.Rating, pInfo.SquadId, matchmaker));
                }
                _matchmaker.AddParty(gameModeKey, party);
            }
            else
            {
                _matchmaker.AddPlayer(gameModeKey, playerId, playerInfo.Guid, playerData.Rating, playerInfo.SquadId, serviceMatchmaker);
            }
        }
    }

    public void LeaveQueue(uint playerId, IServiceMatchmaker serviceMatchmaker)
    {
        if (UserConnected(playerId, out var playerInfo) && playerInfo.SquadId is not null &&
            _squads.TryGetValue(playerInfo.SquadId.Value, out var squad))
        {
            if (!squad.IsOwner(playerId) && !(CatalogueHelper.GlobalLogic.Squad?.MembersCanLeaveQueue ?? false)) return;

            var matchServices = new List<IServiceMatchmaker>();
            foreach (var pId in squad.GetPlayers())
            {
                if (!UserConnected(pId, out var pInfo) ||
                    !GetService<IServiceMatchmaker>(pInfo.Guid, ServiceId.ServiceMatchmaker, out var matchmaker))
                    continue;

                matchServices.Add(matchmaker);
            }
            _matchmaker.RemoveSquad(playerInfo.SquadId.Value, matchServices);
        }
        else
        {
            _matchmaker.RemovePlayer(playerId, serviceMatchmaker);
        }
    }

    public void EnableBackfilling(uint playerId, bool enable) => _matchmaker.SetDoBackfilling(playerId, enable);

    public void SetWaitingArenaEnabled(uint playerId, bool enable, IServiceMatchmaker serviceMatchmaker)
    {
        if (enable)
            _waitingArenaEnabled[playerId] = 0;
        else
            _waitingArenaEnabled.TryRemove(playerId, out _);

        if (enable && _matchmaker.IsQueued(playerId))
            JoinWaitingArena(playerId, serviceMatchmaker);
        else if (!enable)
            LeaveWaitingArena(playerId, serviceMatchmaker);
        else
            SendWaitingArenaState(playerId, serviceMatchmaker);
    }

    public bool JoinWaitingArena(uint playerId, IServiceMatchmaker serviceMatchmaker)
    {
        if (!_matchmaker.IsQueued(playerId) || !UserConnected(playerId, out var playerInfo))
        {
            SendWaitingArenaState(playerId, serviceMatchmaker);
            return false;
        }

        _waitingArenaEnabled[playerId] = 0;
        GameInstance? instance;
        WaitingArenaInitiator? initiator;
        lock (_waitingArenaLock)
        {
            if (_waitingArenaInstanceId == null || !_gameInstances.TryGetValue(_waitingArenaInstanceId, out var current) ||
                current is not GameInstance currentGame)
            {
                var mapKey = new Key(WaitingArenaMapId);
                var map = Databases.MapDatabase.LoadMapData(mapKey);
                if (map == null) return false;
                PrepareWaitingArenaMap(map);
                initiator = new WaitingArenaInitiator(CatalogueHelper.ModeCustom);
                instance = new GameInstance(matchServer, server, Guid.NewGuid().ToString(), initiator);
                initiator.GameInstanceId = instance.GameInstanceId;
                instance.SetMap(new MapInfoCard { MapKey = mapKey }, map);
                instance.CreateLobby(CatalogueHelper.ModeCustom.Key, new MapInfoCard { MapKey = mapKey });
                if (!_gameInstances.TryAdd(instance.GameInstanceId, instance)) return false;
                _waitingArenaInstanceId = instance.GameInstanceId;
                _waitingArenaInitiator = initiator;
            }
            else
            {
                instance = currentGame;
                initiator = _waitingArenaInitiator;
            }

            if (initiator == null) return false;
            if (playerInfo.GameInstanceId == instance.GameInstanceId)
            {
                SendWaitingArenaState(playerId, serviceMatchmaker);
                return true;
            }
            if (playerInfo.GameInstanceId != null) return false;

            var team = initiator.AddPlayer(playerId);
            playerInfo.GameInstanceId = instance.GameInstanceId;
            if (!GetService<IServiceScene>(playerInfo.Guid, ServiceId.ServiceScene, out var sceneService))
            {
                initiator.RemovePlayer(playerId);
                playerInfo.GameInstanceId = null;
                return false;
            }
            UpdateScene(playerId, new SceneLobby { MyTeam = team, GameMode = CatalogueHelper.ModeCustom.Key }, sceneService, true);
        }

        BroadcastWaitingArenaState();
        return true;
    }

    public bool LeaveWaitingArena(uint playerId, IServiceMatchmaker serviceMatchmaker)
    {
        GameInstance? instance = null;
        lock (_waitingArenaLock)
        {
            if (_waitingArenaInstanceId != null && _gameInstances.TryGetValue(_waitingArenaInstanceId, out var found))
                instance = found as GameInstance;
        }
        if (instance == null || GetGameInstance(playerId) != instance)
        {
            SendWaitingArenaState(playerId, serviceMatchmaker);
            return false;
        }

        _waitingArenaInitiator?.RemovePlayer(playerId);
        instance.PlayerLeftInstance(playerId, KickReason.MatchQuit);
        lock (_waitingArenaLock)
        {
            if (_waitingArenaInitiator?.PlayerCount == 0)
            {
                _waitingArenaInstanceId = null;
                _waitingArenaInitiator = null;
            }
        }
        BroadcastWaitingArenaState();
        return true;
    }

    public bool ChangeWaitingArenaHero(uint playerId)
    {
        // Keep the existing RPC ID: custom matches share the arena hero-selection flow.
        if (GetGameInstance(playerId) is GameInstance custom && custom.IsCustomHeroSwitchEnabled)
            return custom.SendWaitingArenaUserToLobby(playerId);

        if (!_matchmaker.IsQueued(playerId)) return false;
        lock (_waitingArenaLock)
        {
            if (_waitingArenaInstanceId == null ||
                !_gameInstances.TryGetValue(_waitingArenaInstanceId, out var instance) ||
                GetGameInstance(playerId) != instance)
                return false;
            return instance.SendWaitingArenaUserToLobby(playerId);
        }
    }

    public void WaitingArenaQueueChanged(uint? playerId, bool joined)
    {
        if (playerId.HasValue && joined && _waitingArenaEnabled.ContainsKey(playerId.Value) &&
            UserConnected(playerId.Value, out var info) &&
            GetService<IServiceMatchmaker>(info.Guid, ServiceId.ServiceMatchmaker, out var service))
        {
            JoinWaitingArena(playerId.Value, service);
            return;
        }

        if (playerId.HasValue && !joined && UserConnected(playerId.Value, out var playerInfo) &&
            GetService<IServiceMatchmaker>(playerInfo.Guid, ServiceId.ServiceMatchmaker, out var matchmakerService))
        {
            LeaveWaitingArena(playerId.Value, matchmakerService);
            return;
        }
        BroadcastWaitingArenaState();
    }

    private void TransferFromWaitingArena(uint playerId, ConnectionInfo playerInfo)
    {
        lock (_waitingArenaLock)
        {
            if (GetGameInstance(playerId) is not GameInstance arena || arena.GameInstanceId != _waitingArenaInstanceId)
                return;

            // The match lobby scene is sent by the caller. Suppress the arena exit's menu scene.
            playerInfo.GameInstanceId = null;
            _waitingArenaInitiator?.RemovePlayer(playerId);
            arena.PlayerLeftInstance(playerId, KickReason.MatchQuit);
            if (_waitingArenaInitiator?.PlayerCount == 0)
            {
                _waitingArenaInstanceId = null;
                _waitingArenaInitiator = null;
            }
        }
    }

    private static void PrepareWaitingArenaMap(MapData map)
    {
        map.Units.RemoveAll(unit => unit.UnitKey.GetCard<CardUnit>()?.Labels?.Any(label => label is
            UnitLabel.Objective or UnitLabel.Base or UnitLabel.ShieldGenerator or UnitLabel.ShieldGeneratorDestroyed or
            UnitLabel.DropPointResource or UnitLabel.DropPointBlockbuster or UnitLabel.DropPointBase or
            UnitLabel.SupplyResource or UnitLabel.SupplyBlockbuster or UnitLabel.HealthSupply or UnitLabel.AmmmoSupply or
            UnitLabel.Srv2Objective1 or UnitLabel.Srv2Objective2 or UnitLabel.NoBuildZone) == true);

        map.SpawnPoints = WaitingArenaInitiator.SpawnPositions.Select((position, index) => new MapSpawnPoint
        {
            Team = TeamType.Neutral,
            Position = position,
            Direction = index % 2 == 0 ? Direction2D.Right : Direction2D.Left,
            Label = SpawnPointLabel.Base
        }).ToList();
    }

    private void SendWaitingArenaState(uint playerId, IServiceMatchmaker service) =>
        service.SendWaitingArenaUpdate(_waitingArenaEnabled.ContainsKey(playerId),
            GetGameInstance(playerId) is GameInstance instance && instance.GameInstanceId == _waitingArenaInstanceId,
            _matchmaker.TotalQueuedPlayers());

    private void BroadcastWaitingArenaState()
    {
        foreach (var playerId in _connectedUsers.Keys.Where(_matchmaker.IsQueued))
            if (UserConnected(playerId, out var info) &&
                GetService<IServiceMatchmaker>(info.Guid, ServiceId.ServiceMatchmaker, out var service))
                SendWaitingArenaState(playerId, service);
    }

    public void ConfirmMatch(uint playerId, bool confirm, IServiceMatchmaker serviceMatchmaker) =>
        _matchmaker.OnPopAccepted(playerId, confirm, serviceMatchmaker);

    public void ForceStartMatch(uint playerId)
    {
        if (!UserConnected(playerId, out _) ||
            _playerDatabase.GetPlayerDataNoWait(playerId)?.Role is not (PlayerRole.Admin or PlayerRole.Core)) return;

        _matchmaker.ForceStartGame(playerId);
    }

    private bool GetSquad(uint playerId, [MaybeNullWhen(false)] out SquadData squad)
    {
        squad = null;
        if (!UserConnected(playerId, out var playerInfo)) return false;
        var squadId = playerInfo.SquadId;

        return squadId.HasValue && _squads.TryGetValue(squadId.Value, out squad);
    }

    public ulong? CreateSquad(uint ownerId, List<uint> players)
    {
        if (!UserConnected(ownerId, out var ownerInfo) || ownerInfo.GameModeForSquadInvite is null) return null;
        var gameMode = ownerInfo.GameModeForSquadInvite.Value;
        var maxPlayers = CatalogueHelper.MaxPlayersInSquad(gameMode);

        // Everyone who can actually be put in the squad, worked out before anything is created so
        // a squad that would end up empty or solo is never left behind.
        var realPlayers = new List<uint>();
        foreach (var playerId in players)
        {
            if (realPlayers.Count >= maxPlayers) break;
            if (realPlayers.Contains(playerId) || !UserConnected(playerId, out var info) ||
                !GetService<IServiceChat>(info.Guid, ServiceId.ServiceChat, out _) ||
                !GetService<IServicePlayer>(info.Guid, ServiceId.ServicePlayer, out _)) continue;

            realPlayers.Add(playerId);
        }

        if (realPlayers.Count < 2) return null;

        var squadId = Interlocked.Increment(ref _nextSquadId);
        var sender = new SessionSender(server);
        var squadUpdater = new ServicePlayer(sender, new ServiceScene(sender), new ServiceTime(sender));

        var squadRoom = new RoomIdSquad
        {
            SquadId = squadId
        };

        var squad = new SquadData(squadId, gameMode, sender, squadUpdater)
        {
            ChatRoom = new ChatRoom(squadRoom, new SessionSender(server))
        };

        ownerInfo.GameModeForSquadInvite = null;
        _squads.TryAdd(squadId, squad);

        foreach (var playerId in realPlayers)
        {
            if (!UserConnected(playerId, out var playerInfo)) continue;

            LeaveSquad(playerId);
            if (GetService<IServiceMatchmaker>(playerInfo.Guid, ServiceId.ServiceMatchmaker, out var serviceMatchmaker))
            {
                _matchmaker.RemovePlayer(playerId, serviceMatchmaker);
            }

            // Set before the squad is told about them: leaving the old squad happens on that
            // squad's own thread and must not clear a membership that has already moved on.
            playerInfo.SquadId = squadId;
        }

        squad.AddPlayers(realPlayers, ownerId);
        CancelVoidedSquadInvites(squad, realPlayers);
        return squadId;
    }

    private void RemoveSquadFromQueue(ulong squadId)
    {
        if (!_squads.TryGetValue(squadId, out var squad)) return;
        var matchmakersServices = new List<IServiceMatchmaker>();
        foreach (var playerId in squad.GetPlayers())
        {
            if (!UserConnected(playerId, out var playerInfo)) continue;
            if (GetService<IServiceMatchmaker>(playerInfo.Guid, ServiceId.ServiceMatchmaker, out var serviceMatchmaker))
            {
                matchmakersServices.Add(serviceMatchmaker);
            }
        }

        _matchmaker.RemoveSquad(squadId, matchmakersServices);
    }

    public bool JoinSquad(uint playerId, ulong squadId)
    {
        if (!UserConnected(playerId, out var playerInfo) || !_squads.TryGetValue(squadId, out var squad) ||
            !GetService<IServiceChat>(playerInfo.Guid, ServiceId.ServiceChat, out _) ||
            !GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out _)) return false;

        if (playerInfo.SquadId == squadId) return true;
        if (squad.PlayerCount >= CatalogueHelper.MaxPlayersInSquad(squad.GameMode)) return false;

        // Whatever squad they were in before has to let go of them, or it keeps a member it can
        // no longer reach and the player ends up subscribed to two squads at once.
        LeaveSquad(playerId);

        if (GetService<IServiceMatchmaker>(playerInfo.Guid, ServiceId.ServiceMatchmaker, out var serviceMatchmaker))
        {
            _matchmaker.RemovePlayer(playerId, serviceMatchmaker);
        }

        RemoveSquadFromQueue(squadId);
        playerInfo.SquadId = squadId;
        squad.AddPlayer(playerId, false);

        // GetPlayers may or may not have the new member yet: the add runs on the squad's thread.
        var members = squad.GetPlayers();
        if (!members.Contains(playerId)) members.Add(playerId);
        CancelVoidedSquadInvites(squad, members);
        return true;
    }

    public bool LeaveSquad(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo) || playerInfo.SquadId is null ||
            !_squads.TryGetValue(playerInfo.SquadId.Value, out var squad)) return false;

        RemoveSquadFromQueue(playerInfo.SquadId.Value);
        squad.RemovePlayer(playerId);

        if (GetService<IServiceMatchmaker>(playerInfo.Guid, ServiceId.ServiceMatchmaker, out var matchmakerService))
        {
            _matchmaker.RemovePlayer(playerId, matchmakerService);
        }
        return true;
    }

    // Keyed off the kicker rather than the target: the target may be a member who dropped, and the
    // leader still has to be able to clear them out.
    public bool KickFromSquad(uint playerId, uint kickerId)
    {
        if (playerId == kickerId || !UserConnected(kickerId, out var kickerInfo) || kickerInfo.SquadId is null ||
            !_squads.TryGetValue(kickerInfo.SquadId.Value, out var squad) || !squad.IsOwner(kickerId) ||
            !squad.Contains(playerId)) return false;

        RemoveSquadFromQueue(kickerInfo.SquadId.Value);
        squad.RemovePlayer(playerId);

        if (!UserConnected(playerId, out var playerInfo)) return true;

        if (GetService<IServiceMatchmaker>(playerInfo.Guid, ServiceId.ServiceMatchmaker, out var matchmakerService))
        {
            _matchmaker.RemovePlayer(playerId, matchmakerService);
        }

        if (GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out var servicePlayer))
        {
            servicePlayer.SendNotifyKickFromSquad();
        }
        return true;
    }

    public bool SendSquadInvite(uint playerId, uint senderId, Key gameModeKey)
    {
        if (playerId == senderId || !UserConnected(playerId, out var playerInfo) ||
            !UserConnected(senderId, out var senderInfo) ||
            !GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out var playerService)) return false;

        if (senderInfo.SquadId is { } senderSquadId && _squads.TryGetValue(senderSquadId, out var squad))
        {
            if (!squad.IsOwner(senderId) && !(CatalogueHelper.GlobalLogic.Squad?.MembersCanInvite ?? false)) return false;
            if (squad.Contains(playerId) || squad.PlayerCount >= CatalogueHelper.MaxPlayersInSquad(squad.GameMode))
                return false;

            // The squad the invitee would be joining already has a mode; the client's is stale.
            gameModeKey = squad.GameMode;
        }

        senderInfo.GameModeForSquadInvite = gameModeKey;
        senderInfo.SentSquadInvites[playerId] = 0;
        playerService.SendNotifySquadInvite(senderId, _playerDatabase.GetPlayerName(senderId));
        return true;
    }

    // The client shows an invite until it is answered or withdrawn, so anything that makes an
    // invite impossible to honour has to withdraw it rather than leave the popup sitting there.
    private void CancelSquadInvite(uint senderId, ConnectionInfo senderInfo, uint receiverId)
    {
        if (!senderInfo.SentSquadInvites.TryRemove(receiverId, out _)) return;

        GetPlayerService(receiverId)?.SendNotifySquadInviteCancel(senderId);
    }

    private void CancelAllSquadInvites(uint senderId, ConnectionInfo senderInfo)
    {
        foreach (var receiverId in senderInfo.SentSquadInvites.Keys)
        {
            CancelSquadInvite(senderId, senderInfo, receiverId);
        }
    }

    // memberIds is the squad as it stands after the change, including anyone whose addition is
    // still queued, so nothing is decided on a stale roster.
    private void CancelVoidedSquadInvites(SquadData squad, List<uint> memberIds)
    {
        var full = memberIds.Count >= CatalogueHelper.MaxPlayersInSquad(squad.GameMode);

        foreach (var memberId in memberIds)
        {
            if (!UserConnected(memberId, out var memberInfo)) continue;

            foreach (var receiverId in memberInfo.SentSquadInvites.Keys)
            {
                // A full squad has nothing left to offer, and an invite to someone who is already
                // in the squad has nowhere to take them.
                if (full || memberIds.Contains(receiverId))
                {
                    CancelSquadInvite(memberId, memberInfo, receiverId);
                }
            }
        }
    }

    // playerId is the player who sent the invite, senderId the one answering it.
    public bool SendSquadInviteReply(uint playerId, uint senderId, SquadInviteReplyType reply)
    {
        if (!UserConnected(playerId, out var playerInfo) ||
            !GetService<IServicePlayer>(playerInfo.Guid, ServiceId.ServicePlayer, out var playerService)) return false;
        playerService.SendNotifySquadInviteReply(senderId, reply, _playerDatabase.GetPlayerName(senderId));

        // Answered, so it no longer needs withdrawing: the client dropped it when it replied.
        playerInfo.SentSquadInvites.TryRemove(senderId, out _);

        if (reply is not SquadInviteReplyType.Accepted) return true;

        if (playerInfo.SquadId is null)
        {
            CreateSquad(playerId, [senderId, playerId]);
        }
        else
        {
            JoinSquad(senderId, playerInfo.SquadId.Value);
        }
        return true;
    }

    public bool SetSquadGamemode(uint playerId, Key gameModeKey)
    {
        if (!UserConnected(playerId, out var playerInfo) || playerInfo.SquadId is null ||
            !_squads.TryGetValue(playerInfo.SquadId.Value, out var squad) || !squad.IsOwner(playerId)) return false;

        // A mode the squad is already too big for would leave it unable to queue at all.
        if (squad.PlayerCount > CatalogueHelper.MaxPlayersInSquad(gameModeKey)) return false;

        squad.ChangeGameMode(gameModeKey);
        return true;
    }

    // Returns whether the player was still in that squad: one that is being torn down must not
    // clear a membership the player has already moved on to.
    public bool ClearSquadId(uint playerId, ulong squadId)
    {
        if (!UserConnected(playerId, out var playerInfo) || playerInfo.SquadId != squadId) return false;
        playerInfo.SquadId = null;
        return true;
    }

    public void CloseSquad(ulong squadId) => _squads.Remove(squadId, out _);

    public ulong? GetSquadId(uint playerId) => UserConnected(playerId, out var playerInfo) ? playerInfo.SquadId : null;

    public bool IsSquadLeader(uint playerId) => GetSquad(playerId, out var squad) && squad.IsOwner(playerId);

    public void SendAfkWarning(uint playerId, string gameInstanceId)
    {
        if (_gameInstances.TryGetValue(gameInstanceId, out var gameInstance))
            gameInstance.SendAfkWarning(playerId);
    }

    public bool IsUserOnline(uint playerId) => UserConnected(playerId, out var playerInfo) && playerInfo.Online;

    public void RemoveOfflineUser(uint playerId)
    {
        if (!UserConnected(playerId, out var playerInfo) || playerInfo.Online) return;
        RemoveFromCustomGame(playerId);
        var playerSquadId = playerInfo.SquadId;
        CancelAllSquadInvites(playerId, playerInfo);
        if (!_connectedUsers.TryRemove(playerId, out _)) return;

        LeaveSquadOnDisconnect(playerId, playerSquadId);
    }

    public void FreeMatchmakerSlot(uint playerId, string gameInstanceId)
    {
        if (_matchmakerGames.TryGetValue(gameInstanceId, out var initiator))
            initiator.RemovePlayer(playerId);
    }

    public void KickForAfk(uint playerId, string gameInstanceId)
    {
        if (_gameInstances.TryGetValue(gameInstanceId, out var gameInstance))
        {
            gameInstance.PlayerLeftInstance(playerId, KickReason.MatchInactivity);
        }
    }
}
