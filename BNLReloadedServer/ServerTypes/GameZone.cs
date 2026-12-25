using System.Collections.Concurrent;
using System.Diagnostics;
using System.Numerics;
using System.Reflection;
using System.Timers;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.Octree_Extensions;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;
using Octree;
using MatchType = BNLReloadedServer.BaseTypes.MatchType;
using Timer = System.Timers.Timer;
using BNLReloadedServer.Logging;

namespace BNLReloadedServer.ServerTypes;

public partial class GameZone : Updater
{
    private const int TickRate = Tick.DeltaMillis / 2;
    private const float TicksPerSecond = 1000f / TickRate;
    private const float SecondsPerTick = 1f / TicksPerSecond;
    private const int TicksForBuffCheck = 200 / TickRate;
    private const int TicksForDmgCaptureCheck = 1000 / TickRate;
    private const float BuffMultiplier = SecondsPerTick * TicksForBuffCheck;
    private const float UnitSpawnYOffset = 0.08f;

    public CancellationTokenSource GameCanceler { get; } = new();

    private readonly ZoneData _zoneData;

    private MapBinary MapBinary => _zoneData.BlocksData;
    public ZoneInitData BeginningZoneInitData { get; }

    private readonly IServiceZone _serviceZone;
    private readonly IServiceZone _unbufferedZone;
    private readonly IBuffer _sendBuffer;
    private readonly ISender _sessionsSender;
    private MatchRecorder? _replayRecorder;

    private readonly IGameInitiator _gameInitiator;

    private readonly ConcurrentDictionary<uint, PlayerLobbyState> _playerLobbyInfo;
    private readonly Dictionary<uint, Unit> _units = new();
    private readonly Dictionary<uint, Unit> _playerUnits = new();
    private readonly Dictionary<uint, uint> _playerIdToUnitId = new();
    private readonly Dictionary<uint, RemovedUnitDiagnostic> _removedUnitDiagnostics = new();
    private readonly ConcurrentDictionary<MethodInfo, int> _queuedActionSources = new();

    private sealed record RemovedUnitDiagnostic(
        Key Key,
        string UnitType,
        uint? PlayerId,
        uint? OwnerPlayerId,
        Vector3 Position,
        ulong RemovedAtTick,
        string Reason);

    private readonly BoundsOctreeEx<Unit> _unitOctree;

    private readonly HashSet<ConstEffectInfo>[]
        _teamEffects = new HashSet<ConstEffectInfo>[Enum.GetValues<TeamType>().Length];

    private readonly Dictionary<uint, MapSpawnPoint> _mapSpawnPoints = new();
    private readonly Dictionary<uint, Unit> _playerSpawnPoints = new();
    private readonly uint[] _defaultSpawnId = new uint[Enum.GetValues<TeamType>().Length];
    private readonly Queue<UnitLabel>[] _objectiveConquest = new Queue<UnitLabel>[Enum.GetValues<TeamType>().Length];
    private readonly int[] _initialCubeCounts = new int[Enum.GetValues<TeamType>().Length];
    private readonly MatchParticipationTracker _matchParticipation = new();
    private readonly KillAccoladeTracker _killAccolades = new();
    private readonly System.Diagnostics.Stopwatch _accoladeClock = System.Diagnostics.Stopwatch.StartNew();
    private readonly DateTimeOffset?[] _lastSurrenderTime = new DateTimeOffset?[Enum.GetValues<TeamType>().Length];
    private readonly Dictionary<uint, DateTimeOffset> _lastTeamPing = new();
    private readonly Dictionary<uint, DateTimeOffset> _lastHeroEmote = new();
    private readonly HashSet<uint> _activeHeroEmotes = [];
    private readonly GroundSlamEntitlements _groundSlamEntitlements = new();
    private readonly ForceFallEntitlements _forceFallEntitlements = new();
    private TeamType _winningTeam = TeamType.Neutral;
    private readonly List<(uint, UnitInit, Func<IServiceZone?>)> _createOnStart = [];
    private readonly List<(uint, UnitUpdate, Func<IServiceZone?>)> _updateOnStart = [];

    private readonly Dictionary<ulong, ShotInfo> _shotInfo = new();
    private readonly HashSet<ulong> _keepShotAlive = [];

    private readonly Dictionary<ulong, (List<(ulong Time, HitData Hit)> Held, HashSet<Vector3s> Cells)>
        _pendingProjectileHits = new();
    private readonly HashSet<ulong> _checkForWater = [];
    private readonly List<Unit> _unitsToDrop = [];

    private DateTimeOffset? _attackStartTime;
    private DateTimeOffset? _ratingEndedAt;
    private bool UsesPersonalMmr => _gameInitiator is MatchmakerInitiator && PersonalMmr.Public(_zoneData.GameModeKey);
    private string RatingMatchId => $"{_instanceId ?? "unknown"}:{_matchParticipation.StartedAt?.ToUnixTimeMilliseconds()}";
    // Dynamic weather runs from map load, not the first assault: clients derive the starting time of day and the rain
    // schedule from this epoch, so a match no longer always opens at the same time of day.
    private readonly DateTimeOffset _weatherEpoch = DateTimeOffset.Now;

    private Task? _gameLoop;
    private Task? _endMatchTask;
    private int _endMatchStarted;
    private int _matchResultsFinalized;


    private float _respawnTime;
    private int _increaseTimes;
    private Timer? _respawnIncreaseTimer;

    private int _supplyTimes;
    private float _scheduledSupplySeconds;
    private Vector3? _lastBlockbusterDropPoint;
    private Timer? _supplyTimer;

    private readonly UnitUpdater _defaultUnitUpdater;

    private uint _newUnitId = 1;
    private uint _newSpawnId = 1;

    private readonly string? _instanceId;

    private ulong _tickNumber;
    private bool _firstTickCompleted;

    private uint NewUnitId() => _newUnitId++;
    private uint NewSpawnId() => _newSpawnId++;

    public bool HasEnded => _zoneData.MatchEnded;
    public bool CanSwitchHero => _zoneData.CanSwitchHero;

    protected override bool TrackQueuedActionSources => true;

    protected override void ActionQueued(MethodInfo method) =>
        _queuedActionSources.AddOrUpdate(method, 1, (_, count) => count + 1);

    protected override void ActionDequeued(MethodInfo method)
    {
        _queuedActionSources.AddOrUpdate(method, 0, (_, count) => Math.Max(0, count - 1));
    }

    protected override string DescribeQueuedActionSources()
    {
        var sources = _queuedActionSources
            .Where(entry => entry.Value > 0)
            .OrderByDescending(entry => entry.Value)
            .Take(4)
            .Select(entry => $"{DescribeMethod(entry.Key)}={entry.Value}");
        return string.Join(", ", sources);
    }

    public GameZone(IServiceZone serviceZone, IServiceZone unbufferedZone, IBuffer sendBuffer, ISender sessionsSender,
        MapData mapData, IGameInitiator gameInitiator, ConcurrentDictionary<uint, PlayerLobbyState> players, Key? mapKey = null)
    {
        var constructionStarted = Stopwatch.GetTimestamp();
        _serviceZone = serviceZone;
        _unbufferedZone = unbufferedZone;
        _sendBuffer = sendBuffer;
        _sessionsSender = sessionsSender;
        _gameInitiator = gameInitiator;
        _playerLobbyInfo = players;
        _instanceId = gameInitiator.GameInstanceId;
        DiagnosticName = $"GameZone instance={_instanceId ?? "<none>"} mode={gameInitiator.GetGameMode()} " +
                         $"map={mapKey?.ToString() ?? "<embedded>"}";
        Log.Info(LogCat.Perf, $"Zone construction started: {DiagnosticName}, size={mapData.Size}, " +
                              $"map units={mapData.Units.Count}, players={players.Count}");

        foreach (var team in Enum.GetValues<TeamType>())
        {
            _objectiveConquest[(int)team] = new Queue<UnitLabel>();
        }

        _defaultUnitUpdater = new UnitUpdater(GetUnitInitAction(),
            UnitUpdated,
            UnitMoved,
            UnitTeamEffectAdded,
            UnitTeamEffectRemoved,
            ApplyInstEffect,
            GetTeamEffects,
            DoesObjBuffApply,
            ImpactOccur,
            GetResourceCap,
            UpdateMatchStats,
            UnitIsDamaged,
            UnitIsKilled,
            LinkPortal,
            OnPull,
            UnitCreated,
            OnDisarmed,
            ChangeId,
            GetPlayerFromPlayerId,
            EnqueueAction) { OnActionScore = AwardAction, OnPlayerHealing = RecordHealing };

        var spawns = new Dictionary<uint, SpawnPoint>();

        foreach (var spawnPoint in mapData.SpawnPoints)
        {
            var spawnId = NewSpawnId();
            spawns.Add(spawnId, new SpawnPoint
            {
                Id = spawnId,
                Team = spawnPoint.Team,
                Pos = spawnPoint.Position,
                Lock = IsMapSpawnRequirementsMet(spawnPoint),
            });
            _mapSpawnPoints.Add(spawnId, spawnPoint);

            if (_defaultSpawnId[(int)spawnPoint.Team] == 0 && spawnPoint.Label == SpawnPointLabel.Base)
            {
                _defaultSpawnId[(int)spawnPoint.Team] = spawnId;
            }
        }

        var playerMap = _playerLobbyInfo.Values.ToDictionary(player => player.PlayerId,
            player => new ZonePlayerInfo
            {
                Nickname = player.Nickname,
                SteamId = player.SteamId,
                SquadId = player.SquadId,
                LookingForFriends = player.LookingForFriends
            });

        var match = CatalogueHelper.GetMatch(mapData.Match, gameInitiator.GetGameMode())
            ?? throw new InvalidOperationException(
                $"No match card exists for map mode '{mapData.Match}' and game mode '{gameInitiator.GetGameMode()}'");
        var startingPhase = match.Data?.Type is MatchType.ShieldCapture or MatchType.ShieldRush2
            ? ZonePhaseType.Waiting
            : ZonePhaseType.TutorialInit;

        for (var index = 0; index < _teamEffects.Length; index++)
        {
            _teamEffects[index] = [];
        }

        _mapPickups = TimedPickup.Load(mapData);
        _zoneData = new ZoneData(new ZoneUpdater(ZoneUpdated))
        {
            MatchKey = match.Key,
            GameModeKey = gameInitiator.GetGameMode(),
            MapData = mapData,
            MapKey = mapKey,
            BlocksData = new MapBinary(mapData.Schema, mapData.BlocksData ?? [],
                mapData.Size, mapData.Properties?.PlanePosition ?? 0, new MapUpdater(OnCut, OnMined, OnDetached, EnqueueAction),
                terrain => { ConquestZoneFloor.Apply(terrain, mapKey, mapData);
                    TimeAssaultTraps.ApplyTerrain(terrain, match.Data?.Type ?? mapData.Match);
                    if (gameInitiator is WaitingArenaInitiator) DeathmatchFollowup.RemoveMapRestrictions(terrain); }),
            CanSwitchHero = gameInitiator.CanSwitchHero(),
            ForceThirdPerson = gameInitiator.IsThirdPersonForced(),
            Phase = new ZonePhase
            {
                PhaseType = startingPhase,
                StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds()
            }
        };

        _unitOctree = new BoundsOctreeEx<Unit>(
            Math.Max(Math.Max(mapData.Size.x, mapData.Size.y), mapData.Size.z),
            (mapData.Size / 2).ToVector3(),
            1,
            1.2f);

        _zoneData.BlocksData.Units = _unitOctree;
        if (mapData.Properties is { Plane: "WaterPlane" } waterProps) _zoneData.BlocksData.WaterPlane = waterProps.PlanePosition;

        _respawnTime = _zoneData.MatchCard.RespawnLogic?.BaseRespawnTime ?? 10f;

        InitializeConquest();
        BeginningZoneInitData = _zoneData.GetZoneInitData();
        EnqueueAction(() =>
        {
            var setupStarted = Stopwatch.GetTimestamp();
            Log.Info(LogCat.Perf, $"Zone queued setup started: {DiagnosticName}");
            _zoneData.SpawnPoints = spawns;
            _zoneData.PlayerInfo = playerMap;
            _zoneData.ResourceCap = GetResourceCap();
            SetUpObjectives();
            CreateMapUnits();
            Log.Info(LogCat.Perf, $"Zone queued setup completed: {DiagnosticName}, units={_units.Count}, " +
                                  $"elapsed={Stopwatch.GetElapsedTime(setupStarted).TotalMilliseconds:F0}ms");
        });
        Log.Info(LogCat.Perf, $"Zone construction completed: {DiagnosticName}, " +
                              $"elapsed={Stopwatch.GetElapsedTime(constructionStarted).TotalMilliseconds:F0}ms");
    }

    public void SendInitializeZone(IServiceZone zoneService)
    {
        zoneService.SendInitZone(BeginningZoneInitData);
    }

    // Public and ranked (matchmade casual/ranked) matches are recorded for replays.
    // BNL_REPLAY_RECORD_CUSTOM=1 also records custom games, for testing playback.
    private static readonly bool RecordCustomGames =
        Environment.GetEnvironmentVariable("BNL_REPLAY_RECORD_CUSTOM") == "1";

    private uint[]? _customRoster;

    private bool IsReplayEligible() =>
        !_gameInitiator.IsMapEditor() && _gameInitiator is not WaitingArenaInitiator &&
        (_gameInitiator is MatchmakerInitiator &&
         _zoneData.GameModeCard.Ranking is GameRankingType.Friendly or GameRankingType.Ranked ||
         (RecordCustomGames || _customRoster != null) && _gameInitiator is CustomGamePlayerGroup);

    private void StartReplayRecording(DateTimeOffset startedAt)
    {
        if (_sessionsSender is not RecordingSender recordingSender || !IsReplayEligible()) return;
        recordingSender.Detach()?.Abort();

        var matchId = $"{_instanceId ?? "unknown"}:{startedAt.ToUnixTimeMilliseconds()}";
        var recorder = MatchRecorder.TryStart(matchId, startedAt.ToUnixTimeMilliseconds(), new
        {
            match_id = matchId,
            participants = _gameInitiator is CustomGamePlayerGroup room && !string.IsNullOrEmpty(room.Password)
                ? _customRoster ?? Array.Empty<uint>() : null,
            instance_id = _instanceId,
            started_at = startedAt.ToUnixTimeMilliseconds(),
            // The server clock the recording's absolute timestamps use; playback offsets viewers' clocks from it.
            server_time_at_start = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
            map_key = _zoneData.MapKey?.Hash,
            mode_key = _zoneData.GameModeCard.Key.Hash,
            match_key = _zoneData.MatchCard.Key.Hash,
            ranking = _zoneData.GameModeCard.Ranking.ToString()
        });
        if (recorder == null) return;

        // Deliver anything already queued for live sessions before the keyframe,
        // so the keyframe is the state the first recorded packet builds on.
        FlushBuffer();
        var initZone = new CaptureSender();
        SendInitializeZone(new ServiceZone(initZone));
        var load = new CaptureSender();
        SendObserverSnapshot(new ServiceZone(load));
        recorder.RecordKeyframe(initZone.ToArray(), load.ToArray());
        _replayRecorder = recorder;
        recordingSender.Attach(recorder);
        Log.Info(LogCat.Match, $"Replay recording started: {matchId}, {DiagnosticName}");
    }

    // A look-stream batch relayed to spectators, recorded as the framed zone
    // message a spectator connection receives.
    public void RecordAimLook(uint playerId, byte[] body) =>
        _replayRecorder?.RecordStream(ServiceZone.BuildAimLookPacket(playerId, body));

    private void FinishReplayRecording(string matchId, DateTimeOffset endedAt, MatchEndReason reason)
    {
        var recorder = _replayRecorder;
        if (recorder == null || recorder.MatchId != matchId) return;
        _replayRecorder = null;
        // Keep the end-of-match broadcasts (results, scene change) in the replay.
        var sender = _sessionsSender as RecordingSender;
        _ = Task.Delay(TimeSpan.FromSeconds(4)).ContinueWith(_ =>
        {
            if (sender?.Recorder == recorder) sender.Detach();
            recorder.Finish(endedAt.ToUnixTimeMilliseconds(), reason.ToString());
        });
    }

    // Everything a spectator receives on joining a match in progress, without
    // the participation, unit creation or stat side effects of a real join.
    public void SendObserverSnapshot(IServiceZone zoneService)
    {
        zoneService.SendUpdateZone(GetInitialZoneUpdate());
        zoneService.SendUpdateBarriers(GetBarriersForPhase(_zoneData.Phase.PhaseType));
        foreach (var unit in _units.Where(u => u.Value.PlayerId is null && !u.Value.IsDead))
        {
            zoneService.SendUnitCreate(unit.Key, unit.Value.GetInitData());
            zoneService.SendUnitUpdate(unit.Key, unit.Value.GetUpdateData());
        }
        foreach (var player in _playerUnits.Where(p => !p.Value.IsDead))
        {
            zoneService.SendUnitCreate(player.Key, player.Value.GetInitData());
            zoneService.SendUnitUpdate(player.Key, player.Value.GetUpdateData());
        }
        if (BeginningZoneInitData.Updates is { Count: > 0 })
        {
            zoneService.SendBlockUpdates(BeginningZoneInitData.Updates);
        }
        SendObserverZoneState(zoneService);
    }

    public void SendLoadZone(IServiceZone zoneService, IServiceZone savedService, uint playerId)
    {
        if (!HasEnded && _matchParticipation.StartedAt.HasValue && !_gameInitiator.IsPlayerSpectator(playerId) &&
            _playerLobbyInfo.TryGetValue(playerId, out var joiningPlayer))
        {
            if (UsesPersonalMmr) MmrQueueGuard.Reserve(playerId, RatingMatchId);
            var kind = _matchParticipation.HasParticipant(playerId) ? MatchJoinKind.Reconnect : MatchJoinKind.Backfill;
            _matchParticipation.Join(joiningPlayer, DateTimeOffset.Now, kind,
                _gameInitiator.IsPlayerBackfill(playerId),
                Databases.PlayerDatabase.GetPlayerDataNoWait(playerId)?.Rating);
        }
        zoneService.SendUpdateZone(GetInitialZoneUpdate());
        zoneService.SendUpdateBarriers(GetBarriersForPhase(_zoneData.Phase.PhaseType));
        foreach (var unit in _units.Where(u => u.Value.PlayerId is null && !u.Value.IsDead))
        {
            if (unit.Value.OwnerPlayerId == playerId && !HasServerDeviceWeapons(unit.Value))
            {
                var init = unit.Value.GetInitData();
                init.Controlled = true;
                zoneService.SendUnitCreate(unit.Key, init);
            }
            else
            {
                zoneService.SendUnitCreate(unit.Key, unit.Value.GetInitData());
            }
            zoneService.SendUnitUpdate(unit.Key, unit.Value.GetUpdateData());
        }

        SendPlayerSnapshots(zoneService, savedService, playerId);

        if (_playerUnits.Values.Any(player => player.PlayerId == playerId) || _gameInitiator.IsPlayerSpectator(playerId)) return;
        var playerUnit = CreatePlayerUnit(playerId, zoneService);
        if (playerUnit == null) return;
        playerUnit.ZoneService = savedService;

        if (_gameLoop is null && _zoneData.MatchCard.Data?.Type != MatchType.TimeTrial)
        {
            _updateOnStart.Add((playerUnit.Id, playerUnit.GetUpdateData(), () => playerUnit.ZoneService));
        }
        else
        {
            zoneService.SendUnitUpdate(playerUnit.Id, playerUnit.GetUpdateData());
        }
    }

    private void SendPlayerSnapshots(IServiceZone zoneService, IServiceZone savedService, uint playerId)
    {
        foreach (var player in _playerUnits)
        {
            if (player.Value.PlayerId == playerId)
            {
                player.Value.ZoneService = savedService;
                // A replacement client has no local unit even when the old session's hero
                // is still alive. Re-send ownership and state without spawning a duplicate.
                if (!player.Value.IsDead)
                {
                    var init = player.Value.GetInitData();
                    init.Controlled = true;
                    zoneService.SendUnitCreate(player.Key, init);
                    zoneService.SendUnitUpdate(player.Key, player.Value.GetUpdateData());
                }
            }
            else if (!player.Value.IsDead)
            {
                zoneService.SendUnitCreate(player.Key, player.Value.GetInitData());
                zoneService.SendUnitUpdate(player.Key, player.Value.GetUpdateData());
            }
        }

    }

    private Unit? CreatePlayerUnit(uint playerId, IServiceZone creatorService)
    {
        if (!_playerLobbyInfo.TryGetValue(playerId, out var playerInfo)) return null;
        var spawnId = GetDefaultOrRandomSpawn(playerInfo.Team);
        var spawnPoint = _mapSpawnPoints.GetValueOrDefault(spawnId);
        var pos = Vector3.Zero;
        var rot = Quaternion.Identity;
        if (spawnPoint != null)
        {
            pos = GetSpawnPosition(spawnPoint.Position, 2);
            rot = Direction2dHelper.Rotation(spawnPoint.Direction);
        }

        var transform = ZoneTransformHelper.ToZoneTransform(pos, rot);

        var unitId = NewUnitId();
        var player = CatalogueFactory.CreatePlayerUnit(unitId, playerInfo.PlayerId, transform, playerInfo, _gameInitiator, _zoneData.MatchCard,
            _defaultUnitUpdater with { OnUnitInit = GetUnitInitAction(creatorService) }, _conquest?.Rules.InitialBricks);
        return player;
    }

    private uint GetDefaultOrRandomSpawn(TeamType team, uint? previousSpawn = null)
    {
        if (_gameInitiator is not WaitingArenaInitiator)
            return _defaultSpawnId[(int)team];
        return WaitingArenaInitiator.SelectRandomSpawn(_mapSpawnPoints.Keys,
            _defaultSpawnId[(int)team], previousSpawn);
    }

    // Map units are controlled by everyone in the match
    private void CreateMapUnits()
    {
        foreach (var unit in _zoneData.MapData.Units)
        {
            var unitId = NewUnitId();
            CatalogueFactory.CreateUnit(unitId, TimeAssaultTraps.SelectMapUnit(unit,
                _zoneData.MatchCard.Data?.Type ?? _zoneData.MapData.Match), _defaultUnitUpdater);
        }
    }

    private Unit? CreateUnit(CardUnit unit, ZoneTransform transform, Unit? builder = null,
        IServiceZone? creatorService = null, bool isAttached = false, bool builtDevice = false)
    {
        var updater = creatorService != null
            ? _defaultUnitUpdater with { OnUnitInit = GetUnitInitAction(creatorService) }
            : _defaultUnitUpdater;
        var newUnit = CatalogueFactory.CreateUnit(NewUnitId(), unit.Key, transform, builder?.Team ?? TeamType.Neutral,
            builder, updater, isAttached: isAttached, builtDevice: builtDevice,
            freeForAll: _gameInitiator is WaitingArenaInitiator);
        if (newUnit == null) return newUnit;

        ApplyCountLimit(unit, newUnit);

        if (unit.Key == AvalancheAreaKey || unit.Key == PermafrostAreaKey)
            TickAvalancheAreas(DateTimeOffset.Now);

        if (unit.Data is not UnitDataPortal || newUnit.OwnerPlayerId is null) return newUnit;

        LinkPortal(newUnit);

        return newUnit;
    }

    /// <summary>
    /// A card's count_limit: when this unit takes its scope over the limit, the oldest one dies (with its
    /// normal death effect). Shared by built/spawned units and projectile units, such as Genie's heavy orb.
    /// </summary>
    private void ApplyCountLimit(CardUnit unit, Unit newUnit)
    {
        if (unit.CountLimit is not { Limit: > 0 }) return;
        // Killed units can stay registered briefly; counting them would "remove" an already dead unit
        // and leave one too many alive.
        var living = _units.Values.Where(u => u.Key == unit.Key && !u.IsDead);
        var existingUnits = unit.CountLimit.Scope switch
        {
            UnitLimitScope.World => living.ToList(),

            UnitLimitScope.Team => living.Where(u => RelationshipApplies(u, newUnit, newUnit.Team, RelativeTeamType.Friendly)).ToList(),

            UnitLimitScope.Owner when newUnit.OwnerPlayerId is not null => living
                .Where(u => u.OwnerPlayerId == newUnit.OwnerPlayerId)
                .ToList(),

            _ => []
        };

        if (existingUnits.Count > unit.CountLimit.Limit)
        {
            existingUnits.Sort((u1, u2) => u1.CreationTime.CompareTo(u2.CreationTime));
            var oldestUnit = existingUnits[0];
            oldestUnit.Killed(oldestUnit.CreateBlankImpactData());
        }
    }

    private bool RelationshipApplies(Unit target, Unit? source, TeamType sourceTeam, RelativeTeamType relationship)
        => Unit.DoesCombatRelationshipApply(_gameInitiator is WaitingArenaInitiator, relationship,
            target.Team, target.FreeForAllTeamId, sourceTeam, source?.FreeForAllTeamId);

    private bool AreOpponents(Unit target, Unit source) =>
        RelationshipApplies(target, source, source.Team, RelativeTeamType.Opponent);

    private bool CanKnockback(Unit target, Unit? source, TeamType sourceTeam, bool affectCaster)
    {
        // Owned projectiles/devices count as self, even after the shooter respawns.
        // Other players must be opponents regardless of friendly-fire settings.
        if (source is not null && (target.Id == source.Id ||
            target.PlayerId.HasValue && target.PlayerId == source.CombatOwnerPlayerId))
            return affectCaster;
        return RelationshipApplies(target, source, sourceTeam, RelativeTeamType.Opponent);
    }

    internal static void AssignPickupToRecipient(bool freeForAll, Unit pickup, Unit recipient)
    {
        pickup.Team = recipient.Team;
        if (!freeForAll) return;

        // Waiting-arena pickups use a friendly TakeEffect. The wire team is Neutral for
        // every player, so transfer the pickup to the recipient's per-player combat side
        // before applying that effect.
        pickup.OwnerPlayerId = recipient.CombatOwnerPlayerId;
        pickup.AssignFreeForAllTeam(recipient.FreeForAllTeamId);
    }

    private void CreateLootUnit(LootItemUnit loot, ZoneTransform transform, Unit? killer = null, Unit? origin = null)
    {
        var lootCard = Databases.Catalogue.GetCard<CardUnit>(loot.LootUnitKey);
        if (lootCard == null) return;
        var team = loot.KillerRelativeLootTeam switch
        {
            RelativeTeamType.Both => TeamType.Neutral,
            RelativeTeamType.Friendly => killer?.Team ?? TeamType.Neutral,
            RelativeTeamType.Opponent when killer?.Team == TeamType.Team1 => TeamType.Team2,
            RelativeTeamType.Opponent when killer?.Team == TeamType.Team2 => TeamType.Team1,
            _ => TeamType.Neutral
        };
        bool lampGas = origin != null && Unit.ScoreCardFamily(Unit.ScoreSourceId(origin.Key), "unit_device_djinn_lamp") &&
            Unit.ScoreCardFamily(lootCard.Id ?? "", "unit_dummy_djinn_acid_cloud_lamp");
        var pickup = CatalogueFactory.CreateUnit(NewUnitId(), loot.LootUnitKey, transform,
            lampGas ? origin!.Team : team, lampGas ? origin : null, _defaultUnitUpdater);
        if (pickup != null && origin?.Key == new Key("unit_device_djinn_lamp") && lootCard.Data is UnitDataPickup)
            pickup.ScoreLampOwner = origin.OwnerPlayerId;
    }

    private void CreateProjectileUnit(Key projectileKey, float speed, ShotData shot, Vector3 shotPos,
        Unit? creator = null)
    {
        var updater = creator?.ZoneService != null
            ? _defaultUnitUpdater with { OnUnitInit = GetUnitInitAction(creator.ZoneService) }
            : _defaultUnitUpdater;

        var vecDir = shot.TargetPos - shotPos;
        var transform = ZoneTransformHelper.ToZoneTransform(shotPos, QuaternionExtensions.LookRotation(vecDir));
        transform.SetLocalVelocity(Vector3.Normalize(vecDir) * speed);

        var projectile = CatalogueFactory.CreateUnit(NewUnitId(), projectileKey, transform, creator?.Team ?? TeamType.Neutral,
            creator, updater, speed, freeForAll: _gameInitiator is WaitingArenaInitiator);
        if (projectile != null && projectileKey.GetCard<CardUnit>() is { } projectileCard)
            ApplyCountLimit(projectileCard, projectile);
    }

    private Unit? CreateSupplyUnit(Key supplyKey, Vector3 position)
    {
        if (_conquest != null && supplyKey.GetCard<CardUnit>()?.Labels?.Contains(UnitLabel.SupplyBlockbuster) == true) return null;
        if (_zoneData.MatchCard.SupplyLogic is not { } supplyLogic) return null;
        var spawnPoint = position with { Y = position.Y + supplyLogic.SpawnHeight };
        var transform = ZoneTransformHelper.ToZoneTransform(spawnPoint, Quaternion.Identity);

        if (_gameInitiator.IsSuperSupplies() && supplyKey == CatalogueHelper.SupplyDrop)
        {
            supplyKey = CatalogueHelper.SuperSupplyDrop;
        }

        return CatalogueFactory.CreateUnit(NewUnitId(), supplyKey, transform, TeamType.Neutral, null, _defaultUnitUpdater);
    }

    private Vector3 GetSpawnPosition(Vector3 spawnPoint, float spawnRadius)
    {
        // Solo timed courses must never gain/lose distance from random spawn scatter.
        // Keep the authored marker and standard feet clearance on starts, restarts and recalls.
        if (_zoneData.MatchCard.Data?.Type == MatchType.TimeTrial || spawnRadius < 1)
            return spawnPoint with { Y = spawnPoint.Y + UnitSpawnYOffset };

        var spawnBlocks = (int)float.Floor(spawnRadius);
        var blockedPositions = MapBinary.GetContainedInUnits(
            _unitOctree.GetColliding(new BoundingBoxEx(spawnPoint, new Vector3(spawnBlocks * 2, 2, spawnBlocks * 2)))
                .Where(u => u.UnitCard?.Labels?.Contains(UnitLabel.RespawnPoint) is not true).ToList());
        // Heroes placed earlier in this tick may not be in the octree yet: check living heroes directly too.
        var heroes = _playerUnits.Values.Where(u => u is { IsDead: false, IsActive: true } &&
                                                     Vector3.Distance(u.Transform.Position, spawnPoint) < spawnBlocks + 3)
            .Select(u => u.Transform.Position).ToList();

        bool Open(Vector3 pos) =>
            MapBinary.ContainsBlock((Vector3s)pos) && MapBinary[(Vector3s)pos].Card.Passable is BlockPassableType.Any &&
            (!MapBinary.ContainsBlock((Vector3s)(pos + Vector3.UnitY)) ||
             MapBinary[(Vector3s)(pos + Vector3.UnitY)].Card.Passable is BlockPassableType.Any);

        // Only cells a hero could walk to from the marker without leaving the radius: a cell on the far side of a
        // spawn room wall is open too, and spawning there put heroes outside the spawn area.
        var origin = spawnPoint with { Y = spawnPoint.Y + UnitSpawnYOffset };
        var reachable = new List<Vector3>();
        if (Open(origin))
        {
            var seen = new HashSet<(int, int)> { (0, 0) };
            var queue = new Queue<(int X, int Z)>();
            queue.Enqueue((0, 0));
            while (queue.Count > 0)
            {
                var (cx, cz) = queue.Dequeue();
                reachable.Add(origin + new Vector3(cx, 0, cz));
                foreach (var (nx, nz) in new[] { (cx + 1, cz), (cx - 1, cz), (cx, cz + 1), (cx, cz - 1) })
                {
                    if (Math.Abs(nx) > spawnBlocks || Math.Abs(nz) > spawnBlocks || !seen.Add((nx, nz))) continue;
                    if (Open(origin + new Vector3(nx, 0, nz))) queue.Enqueue((nx, nz));
                }
            }
        }
        else reachable.Add(origin);

        bool Free(Vector3 pos) => !blockedPositions.Contains((Vector3s)pos) &&
                                  heroes.All(h => new Vector2(h.X - pos.X, h.Z - pos.Z).Length() >= 0.9f || MathF.Abs(h.Y - pos.Y) >= 1.9f);
        var validPositions = reachable.Where(Free).ToArray();
        if (validPositions.Length != 0) return Random.Shared.GetItems(validPositions, 1)[0];
        // Every reachable cell is taken: the least crowded one, never a random cell that may be inside a wall.
        return reachable.OrderByDescending(pos => heroes.Count == 0 ? 0f : heroes.Min(h => Vector3.Distance(h, pos))).First();
    }

    private SpawnPointLockType IsMapSpawnRequirementsMet(MapSpawnPoint spawnPoint)
    {
        if (spawnPoint.Label != SpawnPointLabel.Objective1) return SpawnPointLockType.Free;

        var checkTeam = spawnPoint.Team switch
        {
            TeamType.Neutral => TeamType.Team1,
            TeamType.Team1 => TeamType.Team2,
            TeamType.Team2 => TeamType.Team1,
            _ => TeamType.Neutral
        };

        if (_objectiveConquest[(int)checkTeam].TryPeek(out var currObj))
        {
            return currObj != UnitLabel.Line1 ? SpawnPointLockType.Free : SpawnPointLockType.ServerBlocked;
        }

        return SpawnPointLockType.ServerBlocked;
    }

    private SpawnPointLockType CheckSpawn(Unit unit, Vector3 spawnPoint)
    {
        if (unit.IsBuff(BuffType.Disabled) || unit.IsDead)
        {
            return SpawnPointLockType.ServerBlocked;
        }

        for (var y = 0; y <= 1; y++)
        {
            var pos = new Vector3s(spawnPoint.X, spawnPoint.Y + y, spawnPoint.Z);
            if (MapBinary.ContainsBlock(pos) && MapBinary[pos].Card.Passable != BlockPassableType.Any)
            {
                return SpawnPointLockType.WorldBlocked;
            }
        }

        var spawnZonePoint = spawnPoint with { Y = float.Ceiling(spawnPoint.Y) };
        var spawnZone = new BoundingBoxEx(spawnZonePoint, new Vector3(1, 2, 1) - UnitSizeHelper.ImprecisionVector);

        // Dead players have no body, so one who died on the device must not lock it against their own respawn.
        var colliding = _unitOctree.GetColliding(spawnZone).Except([unit]).Where(u => !u.IsDead).ToList();

        if (colliding.Count != 0)
        {
            return colliding.Any(u => u.PlayerId != null)
                ? SpawnPointLockType.PlayerBlocked
                : SpawnPointLockType.WorldBlocked;
        }

        return SpawnPointLockType.Free;
    }

    private Vector3? GetSupplyPosition(SupplySequenceItem supply)
    {
        var dropPoints = _units.Values.ToList().Where(u => u.UnitCard?.Labels?.Contains(supply.DropPointLabel) ?? false)
            .Select(u => u.Transform.Position).ToArray();
        if (dropPoints.Length == 0)
        {
            return null;
        }

        bool blockbuster = supply.DropPointLabel == UnitLabel.DropPointBlockbuster;
        if (blockbuster) dropPoints = dropPoints.Distinct().ToArray();
        // Remember the map marker, not the randomized landing offset. Resource
        // drops between BBs must not reset this history. A single-location map
        // still needs to deliver its scheduled drop.
        if (blockbuster && dropPoints.Length > 1 && _lastBlockbusterDropPoint.HasValue)
            dropPoints = dropPoints.Where(p => p != _lastBlockbusterDropPoint.Value).ToArray();

        var rand = Random.Shared;
        var dropPoint = rand.GetItems(dropPoints, 1)[0];
        if (blockbuster) _lastBlockbusterDropPoint = dropPoint;
        var offset = _zoneData.MatchCard.SupplyLogic?.RandomPosOffset;
        if (!(offset > 0)) return dropPoint;

        var spawnX = (rand.NextSingle() * 2 - 1) * offset.Value;
        var spawnZ = (rand.NextSingle() * 2 - 1) * offset.Value;

        dropPoint.X += spawnX;
        dropPoint.Z += spawnZ;

        return dropPoint;
    }

    private float GetRespawnLength() => _gameInitiator.GetRespawnTimeOverride() ??
                                        _respawnTime * (1 + _gameInitiator.GetRespawnMultiplier());

    private void UpdateRespawnTime(Unit unit)
    {
        if (unit.PlayerId == null) return;
        if (_gameInitiator is WaitingArenaInitiator)
        {
            _zoneData.PlayerSpawnPoints.TryGetValue(unit.PlayerId.Value, out var previousSpawn);
            _zoneData.UpdatePlayerSelectedSpawn(unit.PlayerId.Value,
                GetDefaultOrRandomSpawn(unit.Team, previousSpawn));
        }
        var respLength = GetRespawnLength();
        unit.RespawnTime = _respawnClock().AddSeconds(respLength);
        _ownRespawnAt[unit.Id] = unit.RespawnTime.Value;
        _zoneData.UpdateSpawnTime(unit.PlayerId.Value, (ulong)unit.RespawnTime.Value.ToUnixTimeMilliseconds());
        SyncTeamRespawns(unit);
    }

    // Each player's own respawn time from their latest death: the base a synced wait is capped from.
    private readonly Dictionary<uint, DateTimeOffset> _ownRespawnAt = new();

    // RespawnLogic.SyncTeamRespawns (CDB): a death moves every waiting teammate's timer out to the new one, so the
    // team comes back together; no one waits more than SyncMaxExtraSeconds past their own timer.
    private void SyncTeamRespawns(Unit died)
    {
        if (_zoneData.MatchCard.RespawnLogic is not { SyncTeamRespawns: true } logic || died.RespawnTime is not { } until ||
            died.FreeForAllPlayer || died.Team is not (TeamType.Team1 or TeamType.Team2) || _gameInitiator.GetRespawnTimeOverride() != null)
            return;
        var now = _respawnClock();
        foreach (var mate in _playerUnits.Values)
        {
            if (mate.Id == died.Id || mate.PlayerId is not { } playerId || !mate.IsDead || mate.FreeForAllPlayer ||
                mate.Team != died.Team || mate.RespawnTime is not { } at || at <= now || at >= until)
                continue;
            var target = until;
            if (logic.SyncMaxExtraSeconds is { } extra && _ownRespawnAt.TryGetValue(mate.Id, out var own))
            {
                var cap = own.AddSeconds(Math.Max(0f, extra));
                if (cap < target) target = cap;
            }
            if (target <= at) continue;
            mate.RespawnTime = target;
            _zoneData.UpdateSpawnTime(playerId, (ulong)target.ToUnixTimeMilliseconds());
        }
    }

    private void SetUpObjectives()
    {
        switch (_zoneData.MatchCard.Data?.Type)
        {
            case MatchType.Tutorial:
                var objectiveUnitCount = _zoneData.MapData.Units.Count(u =>
                    u.UnitKey.GetCard<CardUnit>()?.Labels?.Contains(UnitLabel.TutorialCheckpoint) is true);
                _zoneData.Objectives =
                [
                    new ZoneObjective
                    {
                        Counter = 0,
                        Id = 0,
                        RequiredCounter = objectiveUnitCount,
                        Team = TeamType.Team1
                    }
                ];
                break;
            case MatchType.TimeTrial:
                var objectives = _zoneData.GetTimeTrialCourse()?.MatchObjectives;
                if (objectives is not { Count: > 0 })
                {
                    break;
                }

                foreach (var objective in objectives)
                {
                    var unitCount = objective switch
                    {
                        MatchObjectiveCollectPickups matchObjectiveCollectPickups => _zoneData.MapData.Units.Count(u =>
                            matchObjectiveCollectPickups.PickupKey is not null
                            ? u.UnitKey == matchObjectiveCollectPickups.PickupKey
                            : matchObjectiveCollectPickups.PickupLabel is not null && u.UnitKey.GetCard<CardUnit>()
                                ?.Labels?.Contains(matchObjectiveCollectPickups.PickupLabel.Value) is true),
                        MatchObjectiveKillUnits matchObjectiveKillUnits => matchObjectiveKillUnits.Limit,
                        _ => 0
                    };

                    if (unitCount is 0 or null)
                    {
                        continue;
                    }

                    _zoneData.Objectives.Add(new ZoneObjective
                    {
                        Counter = 0,
                        Id = objective.Id,
                        RequiredCounter = unitCount.Value,
                        Team = objective.Team
                    });
                }
                break;
        }

        if (_zoneData.MatchCard.Data?.Type is MatchType.TimeTrial) return;

        foreach (var objLabel in (UnitLabel[])[UnitLabel.Line1, UnitLabel.Line2, UnitLabel.Line3, UnitLabel.LineBase])
        {
            foreach (var team in Enum.GetValues<TeamType>())
            {
                if (_zoneData.MapData.Units.Any(unit => (Databases.Catalogue.GetCard<CardUnit>(unit.UnitKey)?.Labels?.Contains(objLabel) ?? false) && unit.Team == team))
                {
                    _objectiveConquest[(int)team].Enqueue(objLabel);
                }
            }
        }
    }

    private ZoneUpdate GetInitialZoneUpdate() =>
        new()
        {
            ConquestStateJson = ConquestSnapshot(),
            ActionScoresJson = ScoreSnapshot(),
            WeatherStartTime = ParadiseWeatherRegistration.StartTime(_zoneData.MapKey, _weatherEpoch),
            BlockOwnersJson = BlockOwnerSnapshot(),
            WeaponSkinsJson = WeaponSkinSnapshot(),
            TimedPickupsJson = PickupSnapshot(),
            BotLoadouts = BotLoadouts(),
            Phase = _zoneData.Phase,
            PlayerInfo = _zoneData.PlayerInfo,
            SpawnPoints = _zoneData.SpawnPoints.Values.ToList(),
            ResourceCap = _zoneData.ResourceCap,
            Objectives = _zoneData.MatchCard.Data?.Type is MatchType.TimeTrial or MatchType.Tutorial
                ? _zoneData.Objectives
                : null
        };

    public void BeginBuildPhase()
    {
        if (_zoneData.Phase.PhaseType is not (ZonePhaseType.Waiting or ZonePhaseType.TutorialInit)) return;
        Log.Info(LogCat.Perf, $"Build phase starting: {DiagnosticName}, units={_units.Count}, players={_playerUnits.Count}");
        var startedAt = DateTimeOffset.Now;
        var (team1Ratings, team2Ratings) = _gameInitiator.GetTeamRatings();
        var startingRatings = team1Ratings.Concat(team2Ratings)
            .ToDictionary(pair => pair.Key, pair => pair.Value);
        var initialPlayers = _playerLobbyInfo.Values
            .Where(player => !_gameInitiator.IsPlayerSpectator(player.PlayerId) && !IsBotPlayer(player.PlayerId)).ToList();
        foreach (var player in initialPlayers)
        {
            if (!startingRatings.ContainsKey(player.PlayerId) &&
                Databases.PlayerDatabase.GetPlayerDataNoWait(player.PlayerId)?.Rating is { } rating)
                startingRatings[player.PlayerId] = rating;
        }
        if (_gameInitiator is CustomGamePlayerGroup && !_gameInitiator.IsMapEditor() &&
            _zoneData.MatchCard.Data?.Type != MatchType.TimeTrial && !BotsPlayed)
            _customRoster = CustomMatchArchive.Roster(initialPlayers);
        _matchParticipation.Start(startedAt, initialPlayers, startingRatings);
        if (UsesPersonalMmr)
            foreach (var p in initialPlayers) MmrQueueGuard.Reserve(p.PlayerId, RatingMatchId);
        try
        {
            StartReplayRecording(startedAt);
        }
        catch (Exception exception)
        {
            // A replay is optional; never let it stop a match from starting.
            (_sessionsSender as RecordingSender)?.Detach()?.Abort();
            _replayRecorder = null;
            Log.Warn(LogCat.Match, $"Replay recording failed to start for {DiagnosticName}: {exception.Message}");
        }
        foreach (var team in Enum.GetValues<TeamType>())
            _initialCubeCounts[(int)team] = CountCubes(_objectiveConquest[(int)team]);
        UpdatePhase();
    }

    private static int CountCubes(IEnumerable<UnitLabel> objectives) =>
        objectives.Count(label => label != UnitLabel.LineBase);

    private static Timer StartTimer(double intervalMs, ElapsedEventHandler handler)
    {
        var timer = new Timer(Math.Max(1, intervalMs));
        timer.AutoReset = false;
        timer.Elapsed += handler;
        timer.Start();
        return timer;
    }

    private void UpdatePhase()
    {
        var currentPhase = _zoneData.Phase.PhaseType;
        ZonePhaseType nextPhase;
        var startTime = DateTimeOffset.Now;
        long? endTime = null;

        switch (currentPhase)
        {
            case ZonePhaseType.Waiting:
            case ZonePhaseType.TutorialInit:
                {
                    nextPhase = ZonePhaseType.Build;
                    endTime = _gameInitiator.GetBuildPhaseEndTime(startTime) ?? _zoneData.MatchCard.Data switch
                    {
                        null => null,
                        MatchDataShieldCapture matchDataShieldCapture => startTime
                            .AddSeconds(matchDataShieldCapture.Build1Time).ToUnixTimeMilliseconds(),
                        MatchDataShieldRush2 matchDataShieldRush2 => startTime
                            .AddSeconds(matchDataShieldRush2.Build1Time).ToUnixTimeMilliseconds(),
                        MatchDataTimeTrial matchDataTimeTrial => startTime
                            .AddSeconds(matchDataTimeTrial.PrestartTime).ToUnixTimeMilliseconds(),
                        MatchDataTutorial matchDataTutorial => startTime.AddSeconds(matchDataTutorial.BuildTime)
                            .ToUnixTimeMilliseconds(),
                        _ => null
                    };
                    if (_gameInitiator is MatchmakerInitiator && _zoneData.MatchCard.Data is MatchDataShieldCapture or MatchDataShieldRush2)
                    {
                        var seconds = MapBuildPhasePolicy.Seconds(_zoneData.MapData, key => key.GetCard<CardUnit>());
                        if (seconds.HasValue) endTime = startTime.AddSeconds(seconds.Value).ToUnixTimeMilliseconds();
                    }
                    break;
                }
            case ZonePhaseType.Build:
                nextPhase = ZonePhaseType.Assault;
                _attackStartTime = DateTimeOffset.Now;

                var i = 0;
                var respTimes = _zoneData.MatchCard.RespawnLogic?.IncrementSequence;
                while (i < respTimes?.Count && respTimes[i].MatchSeconds == 0)
                {
                    IncreaseSpawnTime();
                    i++;
                }

                if (i < respTimes?.Count)
                {
                    _respawnIncreaseTimer = StartTimer(TimeSpan.FromSeconds(respTimes[i].MatchSeconds).TotalMilliseconds, OnRespawnTimerIncreased);
                }
                else if (_zoneData.MatchCard.RespawnLogic?.IncrementRepeatSequence?.Count > 0)
                {
                    _respawnIncreaseTimer = StartTimer(TimeSpan
                        .FromSeconds(_zoneData.MatchCard.RespawnLogic.IncrementRepeatSequence[0].MatchSeconds)
                        .TotalMilliseconds, OnRespawnTimerIncreased);
                }

                if (ConquestSupplies(_zoneData.MatchCard.SupplyLogic?.Sequence) is { Count: > 0 } supplySequence)
                {
                    PublishNextSupply(supplySequence[0]);
                    _supplyTimer = StartTimer(TimeSpan.FromSeconds(supplySequence[0].Seconds).TotalMilliseconds, OnSupplyTimerElapsed);
                }
                else if (ConquestSupplies(_zoneData.MatchCard.SupplyLogic?.RepeatSequence) is { Count: > 0 } repSequence)
                {
                    PublishNextSupply(repSequence[0]);
                    _supplyTimer = StartTimer(TimeSpan.FromSeconds(repSequence[0].Seconds).TotalMilliseconds, OnSupplyTimerElapsed);
                }
                break;
            case ZonePhaseType.Assault:
                nextPhase = ZonePhaseType.Build2;

                endTime = _gameInitiator.GetBuildPhaseEndTime(startTime) ?? _zoneData.MatchCard.Data switch
                {
                    null => null,
                    MatchDataShieldCapture matchDataShieldCapture => startTime
                        .AddSeconds(matchDataShieldCapture.Build1Time).ToUnixTimeMilliseconds(),
                    MatchDataShieldRush2 matchDataShieldRush2 => startTime
                        .AddSeconds(matchDataShieldRush2.Build1Time).ToUnixTimeMilliseconds(),
                    MatchDataTimeTrial matchDataTimeTrial => startTime
                        .AddSeconds(matchDataTimeTrial.PrestartTime).ToUnixTimeMilliseconds(),
                    MatchDataTutorial matchDataTutorial => startTime.AddSeconds(matchDataTutorial.BuildTime)
                        .ToUnixTimeMilliseconds(),
                    _ => null
                };
                break;
            case ZonePhaseType.Build2:
                nextPhase = ZonePhaseType.Assault2;
                break;
            case ZonePhaseType.Assault2:
            case ZonePhaseType.SuddenDeath:
            default:
                nextPhase = ZonePhaseType.SuddenDeath;
                break;
        }

        var phaseUpdate = new ZoneUpdate
        {
            WeatherStartTime = ParadiseWeatherRegistration.StartTime(_zoneData.MapKey, _weatherEpoch),
            Phase = new ZonePhase
            {
                PhaseType = nextPhase,
                StartTime = DateTimeOffset.Now.ToUnixTimeMilliseconds(),
                EndTime = endTime,
            }
        };

        if (currentPhase is ZonePhaseType.Waiting or ZonePhaseType.TutorialInit)
        {
            for (var index = 0; index < _createOnStart.Count; index++)
            {
                var (unitId, unitInit, serviceZone) = _createOnStart[index];
                serviceZone()?.SendUnitCreate(unitId, unitInit);
            }

            for (var index = 0; index < _updateOnStart.Count; index++)
            {
                var (unitId, unitUpdate, serviceZone) = _updateOnStart[index];
                serviceZone()?.SendUnitUpdate(unitId, unitUpdate);
            }

            _createOnStart.Clear();
            _updateOnStart.Clear();
        }

        _zoneData.UpdateData(phaseUpdate);
        _serviceZone.SendUpdateBarriers(GetBarriersForPhase(nextPhase));

        var buildPhaseDamageKey = new Key("effect_build_phase_extra_world_damage");
        if (Databases.Catalogue.GetCard<CardEffect>(buildPhaseDamageKey) == null)
        {
            Log.Warn(LogCat.Match, $"Effect '{buildPhaseDamageKey}' not found in catalogue, skipping build phase world damage effect");
        }
        else if (nextPhase is ZonePhaseType.Build or ZonePhaseType.Build2)
        {
            foreach (var player in _playerUnits.Values)
            {
                player.AddEffect(new ConstEffectInfo(buildPhaseDamageKey), player.Team, null);
            }
        }
        else
        {
            foreach (var player in _playerUnits.Values)
            {
                player.RemoveEffect(new ConstEffectInfo(buildPhaseDamageKey), player.Team, null);
            }
        }
        if (currentPhase is not (ZonePhaseType.Waiting or ZonePhaseType.TutorialInit)) return;

        var initMatchStats = new MatchStats
        {
            PlayerStats = new Dictionary<uint, MatchPlayerStats>(),
            Team1Stats = new MatchTeamStats
            {
                Warfare = 0,
                Construction = 0,
                Tactics = 0,
                Healing = 0
            },
            Team2Stats = new MatchTeamStats
            {
                Warfare = 0,
                Construction = 0,
                Tactics = 0,
                Healing = 0
            }
        };

        var spawnPoints = new Dictionary<uint, uint?>();

        foreach (var player in _playerLobbyInfo.Values)
        {
            initMatchStats.PlayerStats.Add(player.PlayerId, new MatchPlayerStats
            {
                Team = player.Team,
                Kills = 0,
                Deaths = 0,
                Assists = 0
            });
            var spawnId = GetDefaultOrRandomSpawn(player.Team);
            _mapSpawnPoints.TryGetValue(spawnId, out var spawn);
            spawnPoints.Add(player.PlayerId, spawn != null ? spawnId : null);
        }

        var matchZoneUpdate = new ZoneUpdate
        {
            Statistics = initMatchStats,
            PlayerSpawnPoints = spawnPoints
        };

        _zoneData.UpdateData(matchZoneUpdate);

        foreach (var unit in _units.Values)
        {
            var uCard = unit.UnitCard;
            if (uCard?.BlockBinding is UnitBlockBindingType.Detach or UnitBlockBindingType.Destroy)
            {
                var attachedFace = CoordsHelper.RotationToFace(unit.Transform.Rotation);
                var attachedBlockPos =
                    (Vector3s)(CoordsHelper.FaceToVector[(int)CoordsHelper.OppositeFace[(int)attachedFace]]
                        .ToVector3() * Math.Max(((uCard.Size?.y ?? 1) - 1) / 2.0f + 1, 1) + unit.GetMidpoint());
                if (MapBinary.ContainsBlock(attachedBlockPos) && MapBinary[attachedBlockPos].IsSolid)
                {
                    MapBinary.AttachToBlock(unit, attachedBlockPos, attachedFace);
                }
                else if (uCard.Movement is UnitMovementCustom or UnitMovementFalling)
                {
                    MovementActive(unit);
                }
            }
            else if (uCard?.Movement is UnitMovementCustom or UnitMovementFalling)
            {
                MovementActive(unit);
            }
        }

        _gameLoop = RunGameLoop();
        _gameInitiator.SetBackfillReady(_zoneData.GameModeCard.Ranking is GameRankingType.Friendly);
    }

    private void IncreaseSpawnTime(Timer? timer = null)
    {
        var respTimes = _zoneData.MatchCard.RespawnLogic?.IncrementSequence;
        var repRespTimes = _zoneData.MatchCard.RespawnLogic?.IncrementRepeatSequence;
        if (respTimes is { Count: > 0 } && _increaseTimes < respTimes.Count)
        {
            var resp = respTimes[_increaseTimes];
            _respawnTime += resp.RespawnTimeIncSeconds;
            _increaseTimes++;
            timer?.Interval = TimeSpan.FromSeconds(resp.MatchSeconds).TotalMilliseconds;
        }
        else if (repRespTimes is { Count: > 0 } && (_zoneData.MatchCard.RespawnLogic?.IncrementRepeatLimit is null ||
                                                    _increaseTimes - (respTimes?.Count ?? 0) <
                                                    _zoneData.MatchCard.RespawnLogic.IncrementRepeatLimit))
        {
            var incTimes = _increaseTimes - (respTimes?.Count ?? 0);
            var resp = repRespTimes[incTimes % repRespTimes.Count];
            _respawnTime += resp.RespawnTimeIncSeconds;
            _increaseTimes++;
            timer?.Interval = TimeSpan.FromSeconds(resp.MatchSeconds).TotalMilliseconds;
        }
    }

    public void JoinedInProgress(uint playerId, IServiceZone zoneService)
    {
        // A player who quits keeps their roster entry; spectating the same match afterwards must not
        // put them back on their old team's scoreboard.
        var lobbyInfo = _gameInitiator.IsPlayerSpectator(playerId) ? null : _playerLobbyInfo.GetValueOrDefault(playerId);
        if (lobbyInfo == null)
        {
            SendObserverZoneState(zoneService);
            return;
        }
        JoinedInProgressAsParticipant(playerId, lobbyInfo, zoneService);
        ReturnSeat(playerId, lobbyInfo.Team);
    }

    private void SendObserverZoneState(IServiceZone zoneService)
    {
        {
            zoneService.SendUpdateZone(new ZoneUpdate
            {
                Statistics = new MatchStats
                {
                    PlayerStats = _zoneData.PlayerStats,
                    Team1Stats = _zoneData.GetTeamScores(TeamType.Team1),
                    Team2Stats = _zoneData.GetTeamScores(TeamType.Team2)
                },
                PlayerSpawnPoints = _zoneData.PlayerSpawnPoints,
                ConquestStateJson = ConquestSnapshot(),
            ActionScoresJson = ScoreSnapshot(),
                WeatherStartTime = ParadiseWeatherRegistration.StartTime(_zoneData.MapKey, _weatherEpoch),
                BlockOwnersJson = BlockOwnerSnapshot(),
                Phase = _zoneData.Phase,
                PlayerInfo = _zoneData.PlayerInfo,
                Objectives = _zoneData.MatchCard.Data?.Type is MatchType.TimeTrial or MatchType.Tutorial
                    ? _zoneData.Objectives
                    : null,
                SpawnPoints = _zoneData.SpawnPoints.Values.ToList()
            });
        }
        SendObserverResults(zoneService);
    }

    // A viewer can finish loading after the one-time end/result broadcast.
    // Re-send display-only state after the initial roster; never award rewards.
    private void SendObserverResults(IServiceZone zoneService)
    {
        if (!HasEnded) return;
        zoneService.SendEndMatch(_zoneData.Winner);
        if (_spectatorResults is { } result) zoneService.SendEndMatchResult(result);
    }

    private void JoinedInProgressAsParticipant(uint playerId, PlayerLobbyState lobbyInfo, IServiceZone zoneService)
    {
        if (!_zoneData.PlayerStats.ContainsKey(playerId))
        {
            _zoneData.PlayerStats.Add(playerId, new MatchPlayerStats
            {
                Team = lobbyInfo.Team,
                Kills = 0,
                Deaths = 0,
                Assists = 0
            });
        }

        if (!_zoneData.PlayerInfo.ContainsKey(playerId))
        {
            _zoneData.PlayerInfo.Add(playerId, new ZonePlayerInfo
            {
                SquadId = lobbyInfo.SquadId,
                LookingForFriends = lobbyInfo.LookingForFriends,
                Nickname = lobbyInfo.Nickname,
                SteamId = lobbyInfo.SteamId
            });
        }

        var spawnId = GetDefaultOrRandomSpawn(lobbyInfo.Team);
        _mapSpawnPoints.TryGetValue(spawnId, out var spawn);
        _zoneData.PlayerSpawnPoints[playerId] = spawn != null ? spawnId : null;

        var matchZoneUpdate = new ZoneUpdate
        {
            Statistics = new MatchStats
            {
                PlayerStats = _zoneData.PlayerStats,
                Team1Stats = _zoneData.GetTeamScores(TeamType.Team1),
                Team2Stats = _zoneData.GetTeamScores(TeamType.Team2)
            },
            PlayerSpawnPoints = _zoneData.PlayerSpawnPoints,
            PlayerInfo = _zoneData.PlayerInfo,
            Objectives = _zoneData.MatchCard.Data?.Type is MatchType.TimeTrial or MatchType.Tutorial
                ? _zoneData.Objectives
                : null
        };

        _serviceZone.SendUpdateZone(matchZoneUpdate);
        zoneService.SendUpdateZone(new ZoneUpdate
        {
            ConquestStateJson = ConquestSnapshot(),
            ActionScoresJson = ScoreSnapshot(),
            WeatherStartTime = ParadiseWeatherRegistration.StartTime(_zoneData.MapKey, _weatherEpoch),
            BlockOwnersJson = BlockOwnerSnapshot(),
            WeaponSkinsJson = WeaponSkinSnapshot(),
            TimedPickupsJson = PickupSnapshot(),
            BotLoadouts = BotLoadouts(),
            Phase = _zoneData.Phase,
            SpawnPoints = _zoneData.SpawnPoints.Values.ToList()
        });

        var playerUnit = _playerUnits.Values.FirstOrDefault(p => p.PlayerId == playerId);
        if (playerUnit is not null)
        {
            if (!playerUnit.IsActive)
            {
                playerUnit.RespawnTime = DateTimeOffset.Now.AddSeconds(-1);
                playerUnit.IsActive = true;
            }
            else
            {
                MovementActive(playerUnit);
            }
        }
    }

    // Ranked sets kick_from_match false: an idle player is warned but keeps their slot, because Ranked never
    // backfills it. Casual kicks so the vacancy can be backfilled.
    public static bool ShouldKickForAfk(AfkLogic? antiAfk, double idleSeconds) =>
        antiAfk is { KickFromMatch: true } && idleSeconds > antiAfk.AfkPunishSeconds;

    public bool TryAcceptTeamPing(uint playerId, Vector3 position, Vector3 normal, out TeamType team,
        out Vector3 safeNormal)
    {
        team = TeamType.Neutral;
        safeNormal = Vector3.UnitY;
        if (!_gameInitiator.AllowsTeamCommunication()) return false;

        if (!_playerIdToUnitId.TryGetValue(playerId, out var unitId) ||
            !_playerUnits.TryGetValue(unitId, out var player) || player.IsDead || !player.IsActive ||
            player.Team is not (TeamType.Team1 or TeamType.Team2) ||
            !float.IsFinite(position.X) || !float.IsFinite(position.Y) || !float.IsFinite(position.Z) ||
            !float.IsFinite(normal.X) || !float.IsFinite(normal.Y) || !float.IsFinite(normal.Z))
            return false;

        var mapSize = _zoneData.MapData.Size;
        const float mapMargin = 2f;
        if (position.X < -mapMargin || position.Y < -mapMargin || position.Z < -mapMargin ||
            position.X > mapSize.x + mapMargin || position.Y > mapSize.y + mapMargin ||
            position.Z > mapSize.z + mapMargin ||
            Vector3.DistanceSquared(player.Transform.Position, position) > 250f * 250f)
            return false;

        var normalLengthSquared = normal.LengthSquared();
        if (normalLengthSquared < 0.25f || normalLengthSquared > 2.25f)
            return false;

        var now = DateTimeOffset.UtcNow;
        if (_lastTeamPing.TryGetValue(playerId, out var previous) &&
            now - previous < TimeSpan.FromSeconds(1.25))
            return false;

        _lastTeamPing[playerId] = now;
        team = player.Team;
        safeNormal = Vector3.Normalize(normal);
        HearTeamPing(playerId, team, position);
        return true;
    }

    public bool IsLivingPlayer(uint playerId) =>
        _playerIdToUnitId.TryGetValue(playerId, out var unitId) &&
        _playerUnits.TryGetValue(unitId, out var player) && !player.IsDead && player.IsActive;

    public bool TryAcceptHeroEmote(uint playerId, bool active, int emoteIndex, out int safeIndex)
    {
        safeIndex = active ? emoteIndex : -1;
        if (!_playerIdToUnitId.TryGetValue(playerId, out var unitId) ||
            !_playerUnits.TryGetValue(unitId, out var player))
            return false;

        if (!active)
            return _activeHeroEmotes.Remove(playerId);

        if (!CanStartHeroEmote(player, emoteIndex, _gameInitiator is WaitingArenaInitiator))
            return false;

        var now = DateTimeOffset.UtcNow;
        if (_lastHeroEmote.TryGetValue(playerId, out var previous) &&
            now - previous < TimeSpan.FromSeconds(0.75))
            return false;

        _lastHeroEmote[playerId] = now;
        _activeHeroEmotes.Add(playerId);
        return true;
    }

    // Queue deathmatch players are all Neutral on the wire; everywhere else an emote needs a real team.
    public static bool CanStartHeroEmote(Unit player, int emoteIndex, bool freeForAll) =>
        emoteIndex is >= 0 and <= 15 && !player.IsDead && player.IsActive && !player.IsRecall &&
        (player.Team is TeamType.Team1 or TeamType.Team2 || freeForAll && player.Team == TeamType.Neutral) &&
        player.CurrentBuildInfo is null && player.CurrentChannelData is null &&
        !player.AbilityTriggered && player.StartChargeTime is null &&
        !player.Transform.IsCrouch && !player.Transform.IsJump && !player.Transform.IsWallClimb &&
        !player.Transform.IsDash && !player.Transform.IsGroundSlam &&
        HorizontalVelocitySquared(player.Transform.GetLocalVelocity()) <= 0.01f;

    private static float HorizontalVelocitySquared(Vector3 velocity) =>
        velocity.X * velocity.X + velocity.Z * velocity.Z;

    public void PlayerDisconnected(uint playerId)
    {
        if (!HasEnded) _matchParticipation.Leave(playerId, DateTimeOffset.Now, MatchLeaveKind.Disconnect);
        _activeHeroEmotes.Remove(playerId);
        _lastHeroEmote.Remove(playerId);
        _lastTeamPing.Remove(playerId);
        if (!_playerIdToUnitId.TryGetValue(playerId, out var unitId) ||
            !_playerUnits.TryGetValue(unitId, out var player))
        {
            return;
        }

        var impact = new ImpactData
        {
            Crit = false,
            InsidePoint = player.GetMidpoint(),
            ShotPos = player.GetMidpoint(),
            Normal = Vector3s.Zero
        };

        player.IsActive = false;
        player.Killed(impact);

        _zoneData.UpdatePlayerSelectedSpawn(playerId, GetDefaultOrRandomSpawn(player.Team));
    }

    public bool PlayerLeft(uint playerId, KickReason reason, bool disconnected = false)
    {
        StandInFor(playerId);
        EndAdminSpectator(playerId);
        _activeHeroEmotes.Remove(playerId);
        _lastHeroEmote.Remove(playerId);
        _lastTeamPing.Remove(playerId);
        if (!HasEnded) _matchParticipation.Leave(playerId, DateTimeOffset.Now, disconnected ? MatchLeaveKind.Disconnect : reason switch
        {
            KickReason.MatchInactivity => MatchLeaveKind.Inactivity,
            KickReason.MatchQuit => MatchLeaveKind.Quit,
            _ => MatchLeaveKind.Kicked
        });
        // Spectators have no player unit, so they take the early-return path below. Release their
        // matchmaking spectator slot here instead of waiting for the whole instance to close.
        if (_gameInitiator is MatchmakerInitiator matchmakerInitiator &&
            matchmakerInitiator.IsPlayerSpectator(playerId))
        {
            matchmakerInitiator.RemovePlayer(playerId);
        }

        if (!_playerIdToUnitId.TryGetValue(playerId, out var unitId) ||
            !_playerUnits.TryGetValue(unitId, out var player))
        {
            if (!_zoneData.PlayerInfo.ContainsKey(playerId) && !_zoneData.PlayerStats.ContainsKey(playerId))
                return false;

            _playerIdToUnitId.Remove(playerId);
            _zoneData.PlayerSpawnPoints.Remove(playerId);
            _zoneData.RespawnInfo.Remove(playerId);
            if (HasEnded) return true;

            _zoneData.PlayerStats.Remove(playerId);
            _zoneData.PlayerInfo.Remove(playerId);
            // A player who leaves while dead (or before spawning) has no unit; without this update
            // every other client keeps their scoreboard row.
            SendRosterUpdate();
            return true;
        }

        var impact = new ImpactData
        {
            Crit = false,
            InsidePoint = player.GetMidpoint(),
            ShotPos = player.GetMidpoint(),
            Normal = Vector3s.Zero
        };

        player.IsActive = false;
        player.Killed(impact);

        if (_gameInitiator is MatchmakerInitiator initiator)
        {
            initiator.RemovePlayer(playerId);
        }
        else if (_gameInitiator is WaitingArenaInitiator waitingArena)
        {
            waitingArena.RemovePlayer(playerId);
        }

        _serviceZone.SendKickPlayer(playerId, reason);

        Dictionary<PlayerMatchStatType, int>? archivedStatInfo = null;
        var archivedTotal = 0;
        if (player.Stats != null)
        {
            player.UpdateStatsFromTimers();
            archivedStatInfo = _zoneData.MatchCard.Stats?.Stats?.ToDictionary(k => k.Key,
                v => (int)v.Value.Sum(score => player.Stats.GetValueOrDefault(score.Key) * score.Value));
            archivedStatInfo = AddConquestResultStats(playerId, archivedStatInfo);
            archivedStatInfo = DeathmatchFollowup.AddDestruction(archivedStatInfo, player.Stats);
            archivedStatInfo = ScoreResult(playerId, archivedStatInfo);
            archivedTotal = ActionScores.Total(playerId);
            _matchParticipation.SetResult(playerId, false, archivedStatInfo, archivedTotal,
                new Dictionary<ScoreType, float>(player.Stats), CloneDeviceStats(player.DeviceStats),
                CloneAccolades(player.Accolades), player.BestStreak);
        }

        if (!IsBotPlayer(playerId) && !_zoneData.MatchEnded && !_gameInitiator.IsMapEditor() && _zoneData.GameModeCard.ExitMatchBehaviour is ExitMatchBehaviourType.Demerit or ExitMatchBehaviourType.Restricted)
        {
            var winners = _playerUnits.Values.Where(p => p.Team != player.Team).Select(p => p.PlayerId).OfType<uint>()
                .ToList();
            var losers = _playerUnits.Values.Where(p => p.Team == player.Team).Select(p => p.PlayerId).OfType<uint>()
                .ToList();
            var exclude = _playerUnits.Values.Where(p => p.PlayerId != playerId).Select(p => p.PlayerId).OfType<uint>()
                .ToHashSet();
            if (!UsesPersonalMmr && _gameInitiator is not BNLReloadedServer.Clans.ClanFightInitiator)
                Databases.PlayerDatabase.UpdateRatings(winners, losers, exclude, _zoneData.GameModeCard.Ranking == GameRankingType.Ranked);

            if (archivedStatInfo != null)
            {
                Databases.PlayerDatabase.UpdateMatchStats(new EndMatchResults
                {
                    PlayerId = playerId,
                    GameInstanceId = UsesPersonalMmr ? RatingMatchId : _instanceId ?? string.Empty,
                    MatchEndTime = (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds(),
                    MapKey = _zoneData.MapKey ?? Key.None,
                    GameModeKey = _zoneData.GameModeKey,
                    MatchData = new EndMatchData
                    {
                        MatchSeconds = (float)(_attackStartTime.HasValue ? DateTimeOffset.Now - _attackStartTime.Value : TimeSpan.Zero).TotalSeconds,
                        PlayersData = [new EndMatchPlayerData
                            {
                                PlayerId = playerId,
                                SquadId = null,
                                Backfiller = _gameInitiator.IsPlayerBackfill(playerId),
                                Noob = false,
                                Stats = new EndMatchPlayerStats
                                {
                                    Stats = archivedStatInfo,
                                    Total = archivedTotal
                                },
                                MedalPositive = default,
                                MedalNegative = default
                            }
                        ],
                        IsWinner = false,
                        IsBackfiller = _gameInitiator.IsPlayerBackfill(playerId),
                        IsAfk = true,
                        HeroKey = player.Key,
                        SkinKey = player.SkinKey
                    }
                });
            }
        }

        foreach (var unit in _units.Values.Where(u => u.OwnerPlayerId == playerId).ToList())
        {
            impact.InsidePoint = unit.GetMidpoint();
            impact.ShotPos = unit.GetMidpoint();
            unit.Killed(impact);
        }

        var blkUpdates = new Dictionary<Vector3s, BlockUpdate>();
        foreach (var block in MapBinary.OwnedBlocks.Where(b =>
                     MapBinary[b.Key].Card.DeviceType == DeviceType.Device && b.Value.OwnerPlayerId == playerId).ToList())
        {
            foreach (var update in MapBinary.RemoveBlock(block.Key))
            {
                blkUpdates[update.Key] = update.Value;
            }
        }

        if (blkUpdates.Count > 0)
        {
            DoBlockUpdate(blkUpdates);
        }

        foreach (var proj in _keepShotAlive.ToList())
        {
            if (_shotInfo.TryGetValue(proj, out var shotInfo) && shotInfo.Caster.OwnerPlayerId == playerId)
            {
                ReceivedProjDropRequest(proj);
            }
        }

        _playerUnits.Remove(unitId);
        RemoveUnit(unitId, $"player-left: playerId={playerId}, reason={reason}");
        _playerIdToUnitId.Remove(playerId);
        _zoneData.PlayerSpawnPoints.Remove(playerId);
        _zoneData.RespawnInfo.Remove(playerId);
        if (!HasEnded)
        {
            _zoneData.PlayerStats.Remove(playerId);
            _zoneData.PlayerInfo.Remove(playerId);
        }
        SendRosterUpdate();

        return true;
    }

    private void SendRosterUpdate() =>
        _serviceZone.SendUpdateZone(new ZoneUpdate
        {
            PlayerInfo = _zoneData.PlayerInfo,
            PlayerSpawnPoints = _zoneData.PlayerSpawnPoints,
            Statistics = new MatchStats
            {
                PlayerStats = _zoneData.PlayerStats,
                Team1Stats = _zoneData.GetTeamScores(TeamType.Team1),
                Team2Stats = _zoneData.GetTeamScores(TeamType.Team2)
            },
            RespawnInfo = _zoneData.RespawnInfo
        });

    public void PreparePlayerHeroChange(uint playerId)
    {
        _activeHeroEmotes.Remove(playerId);
        _lastHeroEmote.Remove(playerId);
        _lastTeamPing.Remove(playerId);
        if (!_playerIdToUnitId.TryGetValue(playerId, out var unitId) ||
            !_playerUnits.TryGetValue(unitId, out var player))
            return;

        var impact = new ImpactData
        {
            Crit = false,
            InsidePoint = player.GetMidpoint(),
            ShotPos = player.GetMidpoint(),
            Normal = Vector3s.Zero
        };
        foreach (var unit in _units.Values.Where(unit => unit.OwnerPlayerId == playerId).ToList())
        {
            impact.InsidePoint = unit.GetMidpoint();
            impact.ShotPos = unit.GetMidpoint();
            unit.Killed(impact);
        }
        foreach (var projectileId in _keepShotAlive.ToList())
        {
            if (_shotInfo.TryGetValue(projectileId, out var shotInfo) && shotInfo.Caster.OwnerPlayerId == playerId)
                ReceivedProjDropRequest(projectileId);
        }

        _playerUnits.Remove(unitId);
        RemoveUnit(unitId, $"hero-change: playerId={playerId}");
        _playerIdToUnitId.Remove(playerId);
        _zoneData.PlayerSpawnPoints.Remove(playerId);
        _zoneData.RespawnInfo.Remove(playerId);
        _serviceZone.SendUpdateZone(new ZoneUpdate
        {
            PlayerSpawnPoints = _zoneData.PlayerSpawnPoints,
            RespawnInfo = _zoneData.RespawnInfo
        });
    }

    private Unit[] CollidingWithUnit(Unit unit, Vector3? position = null)
    {
        if (unit.UnitCard?.Size is not { } size) return [];
        position ??= unit.GetMidpoint();
        Unit[] colliding;
        if (unit.PlayerId == null)
        {
            colliding = _unitOctree.GetColliding(new BoundingBoxEx(position.Value,
                            size.ToVector3() - UnitSizeHelper.ImprecisionVector));
            return colliding.Where(u => u.Id != unit.Id && u.Key != CatalogueHelper.SmokeBomb).ToArray();
        }

        var playerSize = new Vector3(0.5f, 1.9f, 0.5f);
        if (unit.Transform.IsCrouch)
        {
            playerSize.Y = 0.9f;
        }

        colliding = _unitOctree.GetColliding(new BoundingBoxEx(position.Value, playerSize - UnitSizeHelper.ImprecisionVector));
        return colliding.Where(u => u.Id != unit.Id && u.Key != CatalogueHelper.SmokeBomb).ToArray();
    }

    private void AddUnitToOctree(Unit unit, ZoneTransform transform)
    {
        if (unit.UnitCard?.Size is not { } size) return;
        if (unit.PlayerId != null)
        {
            var playerSize = new Vector3(0.5f, 1.9f, 0.5f);
            if (transform.IsCrouch)
            {
                playerSize.Y = 0.9f;
            }
            _unitOctree.Add(unit, new BoundingBox(unit.GetMidpoint(transform.Position), playerSize - UnitSizeHelper.ImprecisionVector));
        }
        else
        {
            _unitOctree.Add(unit, new BoundingBox(unit.GetMidpoint(transform.Position), size.ToVector3() - UnitSizeHelper.ImprecisionVector));
        }
    }

    private void RemoveUnit(uint unitId, string reason)
    {
        if (_units.TryGetValue(unitId, out var unit))
        {
            if (unit.IsTestDummy) _testDummyMotion.Remove(unit);
            unit.ReleaseRadarSpots();
            _removedUnitDiagnostics[unitId] = new RemovedUnitDiagnostic(
                unit.Key,
                unit.UnitCard?.Data?.GetType().Name ?? "unknown",
                unit.PlayerId,
                unit.OwnerPlayerId,
                unit.Transform.Position,
                _tickNumber,
                reason);

            var channelingPlayerIds = _playerUnits.Values
                .Where(player => player.PlayerId.HasValue &&
                                 player.CurrentChannelData?.TargetUnit == unitId)
                .Select(player => player.PlayerId!.Value)
                .ToList();

            foreach (var playerId in channelingPlayerIds)
                ReceivedEndChannelRequest(playerId);
        }

        RemoveUnitFromOctree(unitId);
        _units.Remove(unitId);
    }

    private void RemoveUnitFromOctree(uint unitId)
    {
        if (_units.TryGetValue(unitId, out var unit))
            _unitOctree.Remove(unit);
    }

    private void DoBlockUpdate(Dictionary<Vector3s, BlockUpdate> updates)
    {
        BeginningZoneInitData.Updates ??= new Dictionary<Vector3s, BlockUpdate>();
        foreach (var (pos, val) in updates)
        {
            var newVal = val;
            if (val.Id == 0 && val.Vdata != 0)
            {
                newVal = new BlockUpdate
                {
                    Damage = val.Damage,
                    Id = val.Id,
                    Vdata = 0,
                    Ldata = val.Ldata
                };
            }
            BeginningZoneInitData.Updates[pos] = newVal;
        }

        // Ownership must arrive on the same immediate stream before the new block can render.
        var owners = BlockOwnerSnapshot();
        if (owners != null && owners != _lastBlockOwners)
        {
            _lastBlockOwners = owners;
            _unbufferedZone.SendUpdateZone(new ZoneUpdate { BlockOwnersJson = owners });
        }
        _unbufferedZone.SendBlockUpdates(updates);
    }

    private static void MovementActive(Unit unit)
    {
        unit.LastMoveTime = DateTimeOffset.Now;
        unit.WasAfkWarned = false;
        unit.UpdateData(new UnitUpdate { MovementActive = true });
    }

    private List<BarrierLabel> GetBarriersForPhase(ZonePhaseType phase)
    {
        if (!_gameInitiator.UsesPhaseBarriers()) return [];
        return phase switch
        {
            ZonePhaseType.Waiting => [],
            ZonePhaseType.TutorialInit => [],
            ZonePhaseType.Build => [BarrierLabel.Build1Team1, BarrierLabel.Build1Team2],
            ZonePhaseType.Assault => [],
            ZonePhaseType.Build2 => [BarrierLabel.Build2Team1, BarrierLabel.Build2Team2],
            ZonePhaseType.Assault2 => [],
            ZonePhaseType.SuddenDeath => [],
            _ => throw new ArgumentOutOfRangeException(nameof(phase), phase, null)
        };
    }

    private const float CubeMult = 1;
    private const float PlayerMult = 0.5f;
    private const float WinningThreshold = 1;
    private TeamType GetWinningTeam()
    {
        if (_zoneData.MatchCard.Data?.Type is MatchType.TimeTrial or MatchType.Tutorial or null)
            return TeamType.Neutral;

        var cubeWinFactor = (_objectiveConquest[1].Count - _objectiveConquest[2].Count) * CubeMult;
        var playerWinFactor = _playerUnits.Values.Aggregate(0,
            (score, player) => score + (player.IsDead ? 0 : player.Team is TeamType.Team1 ? 1 : -1),
            score => score * PlayerMult);

        var totalWinFactor = cubeWinFactor + playerWinFactor;

        return totalWinFactor switch
        {
            >= WinningThreshold => TeamType.Team1,
            <= -WinningThreshold => TeamType.Team2,
            _ => TeamType.Neutral
        };
    }

    private bool CheckIfMatchOver(TeamType targetTeam, Unit? killer) =>
        _gameInitiator is not WaitingArenaInitiator && _zoneData.MatchCard.Data?.Type switch
        {
            MatchType.ShieldRush2 or MatchType.ShieldCapture => _objectiveConquest[(int)targetTeam].Count == 0,
            // A kill with nobody behind it — lava, a trap, a block falling on something — has no
            // team, and every course objective belongs to one. Matching none of them must not read
            // as "all of them are done", which is what an unguarded All on an empty set says.
            MatchType.Tutorial or MatchType.TimeTrial => _zoneData.Objectives
                .Where(obj => obj.Team == (killer?.Team ?? TeamType.Neutral))
                .ToList() is { Count: > 0 } objectives &&
                objectives.All(obj => obj.Counter >= obj.RequiredCounter),
            _ => false
        };

    private async Task BeginEndOfGame(TeamType winner, MatchEndReason reason, bool doWait = true)
    {
        // Claim completion before queuing work or waiting for the reward-screen delay.
        if (Interlocked.CompareExchange(ref _endMatchStarted, 1, 0) != 0) return;

        EnqueueAction(() =>
        {
            _gameInitiator.SetBackfillReady(false);
            _ratingEndedAt = DateTimeOffset.UtcNow;
            foreach(var spectator in _adminSpectatorServices.Keys.ToArray())EndAdminSpectator(spectator);
            _zoneData.EndMatch(winner);
            BNLReloadedServer.ControlPanel.ControlPanelEvents.Publish(BNLReloadedServer.ControlPanel.ControlPanelEvent.Activity);
        });

        if (doWait)
        {
            await Task.Delay(TimeSpan.FromSeconds(_zoneData.MatchCard.Data switch
            {
                MatchDataShieldCapture matchDataShieldCapture => matchDataShieldCapture.EndMatchDelay,
                MatchDataShieldRush2 matchDataShieldRush2 => matchDataShieldRush2.EndMatchDelay,
                _ => 0
            }));
        }

        EnqueueAction(() => EndGame(winner, reason));
    }

    // Builds the result the reward screen renders, and folds it into the region's copy of the
    // player's record so an immediate retry cannot re-earn goals this run already paid out. The
    // master's authoritative copy comes back asynchronously once the match end reaches it.
    private TimeTrialResultData ApplyTimeTrialResult(uint playerId, bool completed, float resultTime)
    {
        var mapKey = _zoneData.MapKey ?? Key.None;
        var goals = _zoneData.GetTimeTrialCourse()?.Goals;
        var stored = Databases.PlayerDatabase.GetPlayerDataNoWait(playerId)?.TimeTrial;

        var oldGoals = stored?.CompletedGoals?.GetValueOrDefault(mapKey)?.ToList() ?? [];
        var newGoals = oldGoals.ToList();
        var xpReward = 0f;
        // The reward screen indexes this by Virtual rather than looking it up safely, so the key
        // is always present even on a run that earned nothing.
        var currencyReward = new Dictionary<CurrencyType, float> { [CurrencyType.Virtual] = 0 };

        if (completed && goals != null)
        {
            // A goal with no time limit is the bare "finish the course" one.
            foreach (var (goalId, goal) in goals.Where(g =>
                         g.Value.CompletionSeconds is not { } limit || resultTime < limit))
            {
                if (newGoals.Contains(goalId)) continue;
                newGoals.Add(goalId);
                xpReward += goal.RewardXp;
                foreach (var (currency, amount) in goal.RewardCurrency ?? [])
                {
                    currencyReward[currency] = currencyReward.GetValueOrDefault(currency) + amount;
                }
            }
            newGoals.Sort();
        }

        var bestTime = stored?.BestResultTime is { } bests && bests.TryGetValue(mapKey, out var best)
            ? best
            : (float?)null;
        if (completed)
        {
            bestTime = bestTime is { } previous ? MathF.Min(previous, resultTime) : resultTime;
        }

        var mergedGoals = new Dictionary<Key, List<int>>(stored?.CompletedGoals ?? []) { [mapKey] = newGoals };
        var mergedBests = new Dictionary<Key, float>(stored?.BestResultTime ?? []);
        if (bestTime is { } bestResult)
        {
            mergedBests[mapKey] = bestResult;
        }

        Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate
        {
            TimeTrial = new TimeTrialData
            {
                CompletedGoals = mergedGoals,
                BestResultTime = mergedBests,
                ResetTime = stored?.ResetTime ?? 0
            }
        });

        return new TimeTrialResultData
        {
            OldGoalsCompleted = oldGoals,
            NewGoalsCompleted = newGoals,
            XpReward = xpReward,
            CurrencyReward = currencyReward,
            ResultTime = resultTime,
            BestResultTime = bestTime
        };
    }

    public Action<EndMatchData>? SpectatorResultSender { get; set; }
    private EndMatchData? _spectatorResults;

    private void EndGame(TeamType winner, MatchEndReason reason)
    {
        // A repeated callback must never award rewards, append history, or add stats again.
        if (Interlocked.CompareExchange(ref _matchResultsFinalized, 1, 0) != 0) return;

        _resultStatCounters = _playerUnits.Values.Where(p => !p.AdminSpectatorEntity && p.PlayerId.HasValue && p.Stats != null)
            .ToDictionary(p => p.PlayerId!.Value, p => new Dictionary<ScoreType, float>(p.Stats!));
        _unbufferedZone.SendUpdateZone(new ZoneUpdate
        {
            ActionScoresJson = ActionScores.Snapshot(false, includeBreakdown: true, matchStats: _resultStatCounters, healingSources: _healingSources)
        });
        _actionScores!.Published();
        _unbufferedZone.SendEndMatch(winner);

        var matchStats = new List<EndMatchPlayerData>();
        var gameEnd = _ratingEndedAt ?? DateTimeOffset.Now;
        var gameLength = _attackStartTime.HasValue ? gameEnd - _attackStartTime.Value : TimeSpan.Zero;

        var cardGlobalLogic = CatalogueHelper.GlobalLogic;
        var positiveMedals = cardGlobalLogic.Medals?.PositiveMedals
            ?.Select(m => m.GetCard<CardMatchMedal>()).OfType<CardMatchMedal>().ToList() ?? [];
        var negativeMedals = cardGlobalLogic.Medals?.NegativeMedals
            ?.Select(m => m.GetCard<CardMatchMedal>()).OfType<CardMatchMedal>().ToList() ?? [];

        // Grab match stats
        foreach (var player in _playerUnits.Values)
        {
            if (player.AdminSpectatorEntity || player.Stats is null || player.PlayerId is null)
                continue;

            player.UpdateStatsFromTimers();
            if (player.Team == winner)
            {
                player.UpdateStatsFromWin();
            }

            var positiveMedal = positiveMedals.MaxBy(medal =>
                medal.ServerCounters?.Sum(score => player.Stats.GetValueOrDefault(score.Key) * score.Value));

            var negativeMedal = negativeMedals.MaxBy(medal =>
                medal.ServerCounters?.Sum(score => player.Stats.GetValueOrDefault(score.Key) * score.Value));

            var zoneDataMatchCard = _zoneData.MatchCard;
            var statInfo = zoneDataMatchCard.Stats?.Stats?.ToDictionary(k => k.Key,
                v => (int)v.Value.Sum(score => player.Stats.GetValueOrDefault(score.Key) * score.Value));
            statInfo = AddConquestResultStats(player.PlayerId.Value, statInfo);
            statInfo = DeathmatchFollowup.AddDestruction(statInfo, player.Stats);
            statInfo = ScoreResult(player.PlayerId.Value, statInfo);
            _matchParticipation.SetResult(player.PlayerId.Value, player.Team == winner, statInfo,
                ActionScores.Total(player.PlayerId.Value),
                new Dictionary<ScoreType, float>(player.Stats), CloneDeviceStats(player.DeviceStats),
                CloneAccolades(player.Accolades), player.BestStreak);

            var playerInfo = _playerLobbyInfo.GetValueOrDefault(player.PlayerId.Value);
            matchStats.Add(new EndMatchPlayerData
            {
                PlayerId = player.PlayerId.Value,
                SquadId = playerInfo?.SquadId,
                Backfiller = _gameInitiator.IsPlayerBackfill(player.PlayerId.Value),
                Noob = false,
                Stats = new EndMatchPlayerStats
                {
                    Stats = statInfo,
                    Total = ActionScores.Total(player.PlayerId.Value)
                },
                MedalPositive = positiveMedal?.Key ?? Key.None,
                MedalNegative = negativeMedal?.Key ?? Key.None
            });
        }

        // Match Gold is settled for the whole lobby at once, since stat leaders depend on everyone's totals.
        var goldAwards = PaysMatchGold() ? ComputeMatchGold(winner, gameEnd) : null;
        if (goldAwards != null)
            foreach (var entry in matchStats)
                if (entry.Stats?.Stats is { } goldStats) MatchGold.Write(goldAwards.GetValueOrDefault(entry.PlayerId), goldStats);

        // Observers receive scores only, with no personal reward or progression payload.
        _spectatorResults = new EndMatchData { MatchSeconds=(float)gameLength.TotalSeconds, PlayersData=matchStats };
        SpectatorResultSender?.Invoke(_spectatorResults);

        // Send match stats
        var zoneDataGameModeCard = _zoneData.GameModeCard;
        var winners = new List<uint>();
        var losers = new List<uint>();
        var exclude = new HashSet<uint>();
        var inactivePlayers = new List<uint>();
        foreach (var player in _playerUnits.Values)
        {
            var wasInactive = !player.IsActive;
            player.IsActive = false;
            if (player.PlayerId is null)
                continue;
            // Server bots have no profile, currency, progression or rating.
            if (IsBotPlayer(player.PlayerId.Value))
                continue;

            var endMatchData = new EndMatchData
            {
                MatchSeconds = (float)gameLength.TotalSeconds,
                PlayersData = matchStats,
                IsWinner = player.Team == winner,
                IsBackfiller = _gameInitiator.IsPlayerBackfill(player.PlayerId.Value),
                IsAfk = wasInactive,
                HeroKey = player.Key,
                SkinKey = player.SkinKey
            };

            if (wasInactive)
            {
                inactivePlayers.Add(player.PlayerId.Value);
            }

            if (!endMatchData.IsAfk)
            {
                if (endMatchData.IsWinner)
                {
                    winners.Add(player.PlayerId.Value);
                }
                else
                {
                    losers.Add(player.PlayerId.Value);
                }

                if (endMatchData.IsBackfiller)
                {
                    exclude.Add(player.PlayerId.Value);
                }
            }

            var profileData = Databases.PlayerDatabase.GetPlayerProfile(player.PlayerId.Value);

            endMatchData.OldPlayerXp = profileData.Progression?.PlayerProgress;
            endMatchData.OldHeroXp = profileData.Progression?.HeroesProgress?.GetValueOrDefault(player.Key);

            // The reward screen reads this for every time trial end, completed or not, and faults
            // on a null one, so a failed run still gets a result — it just carries no new goals.
            if (_zoneData.MatchCard.Data?.Type is MatchType.TimeTrial)
            {
                endMatchData.TimeTrialData = ApplyTimeTrialResult(player.PlayerId.Value, endMatchData.IsWinner,
                    (float)gameLength.TotalSeconds);
            }

            // XP is the action score earned: the player gets all of it, each hero the part earned while playing it.
            // A mode grants XP when its xp_logic exists and is not zeroed out (custom games and MAD have none).
            // A time trial has no xp_logic; its xp is what the goals it just cleared are worth.
            var playerId = player.PlayerId.Value;
            var grantsXp = zoneDataGameModeCard.XpLogic is { MaxXpCap: > 0 } && !_gameInitiator.IsMapEditor();
            var xpAmount = endMatchData.TimeTrialData?.XpReward ?? (grantsXp ? ActionScores.Total(playerId) : 0f);
            var heroScores = endMatchData.TimeTrialData != null
                ? new Dictionary<Key, float> { [player.Key] = xpAmount }
                : grantsXp ? ActionScores.HeroTotals(playerId).Where(h => h.Value > 0).ToDictionary(h => h.Key, h => (float)h.Value) : [];
            var xpMultiplier = 1f;

            var applicableBonuses = new Dictionary<MatchRewardBonusType, float>();
            if (zoneDataGameModeCard.RewardLogic?.Bonuses is not null)
            {
                foreach (var (bonus, amount) in zoneDataGameModeCard.RewardLogic.Bonuses)
                {
                    switch (bonus)
                    {
                        case MatchRewardBonusType.Victory when endMatchData.IsWinner:
                            applicableBonuses[MatchRewardBonusType.Victory] = amount;
                            xpMultiplier *= 1 + amount;
                            break;
                        case MatchRewardBonusType.Backfilling when endMatchData.IsBackfiller:
                            applicableBonuses[MatchRewardBonusType.Backfilling] = amount;
                            xpMultiplier *= 1 + amount;
                            break;
                        case MatchRewardBonusType.Shorthand when _playerUnits.Values.Count(p => p.Team == player.Team) <
                                                                 _playerUnits.Values.Count(p => p.Team != player.Team):
                            applicableBonuses[MatchRewardBonusType.Shorthand] = amount;
                            xpMultiplier *= 1 + amount;
                            break;
                    }
                }
            }

            xpAmount *= xpMultiplier;
            var heroXp = heroScores.ToDictionary(h => h.Key, h => h.Value * xpMultiplier);
            endMatchData.RewardXp = _gameInitiator.IsMapEditor() ? 0 : xpAmount;
            endMatchData.OldHeroXp ??= CatalogueHelper.DefaultHeroProgress();
            endMatchData.NewHeroXp = heroXp.TryGetValue(player.Key, out var finalHeroXp) && finalHeroXp > 0
                ? CatalogueHelper.LeveLUpHero(endMatchData.OldHeroXp, finalHeroXp)
                : endMatchData.OldHeroXp;
            // Heroes played earlier in the match level up on the master; the reward screen shows the final hero.
            var otherHeroXp = heroXp.Where(h => h.Key != player.Key && h.Value > 0).ToDictionary(h => h.Key, h => h.Value);

            // The mode card's original currency_logic is no longer used: Gold comes only from MatchGold.
            var goldEarned = goldAwards?.GetValueOrDefault(playerId)?.Total ?? 0;
            endMatchData.OldCurrency = Databases.PlayerDatabase.GetCurrency(player.PlayerId.Value);
            endMatchData.RewardCurrency = new Dictionary<CurrencyType, float>
            {
                { CurrencyType.Virtual, MatchGold.DisplayBase(goldEarned, applicableBonuses.Values) },
                { CurrencyType.Real, 0 }
            };
            endMatchData.RewardBonuses = applicableBonuses;
            endMatchData.ChallengesData = [];

            // Time trials are unranked, but the master still has to hear about them: the goals and
            // the best time only survive a relog if they reach the record it writes.
            if (!_gameInitiator.IsMapEditor() && (endMatchData.TimeTrialData is not null ||
                                                  zoneDataGameModeCard.Ranking is GameRankingType.Friendly or GameRankingType.Ranked))
            {
                Databases.PlayerDatabase.UpdateMatchStats(new EndMatchResults
                {
                    PlayerId = player.PlayerId.Value,
                    GameInstanceId = UsesPersonalMmr ? RatingMatchId : _instanceId ?? string.Empty,
                    MatchEndTime = (ulong)gameEnd.ToUnixTimeMilliseconds(),
                    MapKey = _zoneData.MapKey ?? Key.None,
                    GameModeKey = _zoneData.GameModeKey,
                    MatchData = endMatchData,
                    OtherHeroXp = otherHeroXp
                });
            }

            player.ZoneService?.SendEndMatchResult(endMatchData);
        }

        bool archiveCustom = _gameInitiator is CustomGamePlayerGroup && _customRoster != null &&
            CustomMatchArchive.Completed(reason, BotsPlayed) && _matchParticipation.StartedAt.HasValue;
        if (archiveCustom || (_gameInitiator is not CustomGamePlayerGroup && !_gameInitiator.IsMapEditor() &&
            zoneDataGameModeCard.Ranking is GameRankingType.Friendly or GameRankingType.Ranked))
        {
            if (_gameInitiator is BNLReloadedServer.Clans.ClanFightInitiator clanFight)
                BNLReloadedServer.Clans.ClanRatings.Record(_instanceId ?? clanFight.GameInstanceId!, clanFight.Team1Clan, clanFight.Team2Clan, winner);
            else if (!archiveCustom && !UsesPersonalMmr) Databases.PlayerDatabase.UpdateRatings(winners, losers, exclude, zoneDataGameModeCard.Ranking == GameRankingType.Ranked);
            var startedAt = _matchParticipation.StartedAt ?? gameEnd;
            var matchId = $"{_instanceId ?? "unknown"}:{startedAt.ToUnixTimeMilliseconds()}";
            var teams = new[] { TeamType.Team1, TeamType.Team2 }.Select(team =>
            {
                var remaining = _objectiveConquest[(int)team].ToList();
                return new CompletedMatchTeam
                {
                    Team = team,
                    IsWinner = team == winner,
                    CubesAtStart = _initialCubeCounts[(int)team],
                    CubesRemaining = CountCubes(remaining),
                    BaseDestroyed = !remaining.Contains(UnitLabel.LineBase)
                };
            }).ToList();
            StoreCompletedMatch(matchId, startedAt, gameEnd, winner, reason, teams);
        }
        else if (_gameInitiator is CustomGamePlayerGroup)
        {
            AbortCustomRecording();
        }

        var unitsToClean = _units.Values.Where(u => u.UnitCard?.Labels?.Contains(UnitLabel.DestroyOnMatchEnd) is true).ToList();

        foreach (var unit in unitsToClean)
        {
            unit.Killed(unit.CreateBlankImpactData());
        }

        // Keep connected spectators on the result screen until they choose to leave.
        _gameInitiator.ClearInstance(_instanceId);

        foreach (var player in inactivePlayers)
        {
            Databases.RegionServerDatabase.GetGameInstance(player)?.PlayerLeftInstance(player, KickReason.MatchInactivity);
        }
    }

    // This runs on the zone queue before its writer is completed when the last player leaves.
    // Unlike a normal EndGame path, it deliberately does not award a winner or trigger ratings.
    private void AbortCustomRecording()
    {
        if (_replayRecorder == null) return;
        (_sessionsSender as RecordingSender)?.Detach()?.Abort();
        _replayRecorder = null;
    }

    public void ArchiveAbandonedMatch()
    {
        if (_gameInitiator is CustomGamePlayerGroup)
        {
            AbortCustomRecording();
            return;
        }
        if (HasEnded || !_matchParticipation.StartedAt.HasValue || _gameInitiator.IsMapEditor() ||
            _zoneData.GameModeCard.Ranking is not (GameRankingType.Friendly or GameRankingType.Ranked)) return;

        var endedAt = DateTimeOffset.Now;
        var startedAt = _matchParticipation.StartedAt.Value;
        var matchId = $"{_instanceId ?? "unknown"}:{startedAt.ToUnixTimeMilliseconds()}";
        var teams = new[] { TeamType.Team1, TeamType.Team2 }.Select(team =>
        {
            var remaining = _objectiveConquest[(int)team].ToList();
            return new CompletedMatchTeam
            {
                Team = team,
                IsWinner = false,
                CubesAtStart = _initialCubeCounts[(int)team],
                CubesRemaining = CountCubes(remaining),
                BaseDestroyed = !remaining.Contains(UnitLabel.LineBase)
            };
        }).ToList();
        StoreCompletedMatch(matchId, startedAt, endedAt, TeamType.Neutral, MatchEndReason.Abandoned, teams);
    }

    private void StoreCompletedMatch(string matchId, DateTimeOffset startedAt, DateTimeOffset endedAt,
        TeamType winner, MatchEndReason reason, List<CompletedMatchTeam> teams)
    {
        FinishReplayRecording(matchId, endedAt, reason);
        StoreCompletedMatchRecord(matchId, startedAt, endedAt, winner, reason, teams);
    }

    private void StoreCompletedMatchRecord(string matchId, DateTimeOffset startedAt, DateTimeOffset endedAt,
        TeamType winner, MatchEndReason reason, List<CompletedMatchTeam> teams)
        => Databases.PlayerDatabase.StoreCompletedMatch(PrepareCompletedMatchRecord(matchId, startedAt, endedAt, winner, reason, teams));

    private CompletedMatchRecord PrepareCompletedMatchRecord(string matchId, DateTimeOffset startedAt, DateTimeOffset endedAt,
        TeamType winner, MatchEndReason reason, List<CompletedMatchTeam> teams)
    {
        var record = CompletedMatchRecordFor(matchId, startedAt, endedAt, winner, reason, teams);
        if (UsesPersonalMmr && !RatedMatch)
        {
            // Saved unrated, so the MMR publish that releases each player's matchmaking reservation never runs.
            foreach (var p in record.Players) MmrQueueGuard.Release(p.PlayerId, RatingMatchId);
            Log.Info(LogCat.Match, $"Match {matchId} saved unrated: server bots played ({record.Players.Count} players released)");
        }
        return record;
    }

    private CompletedMatchRecord CompletedMatchRecordFor(string matchId, DateTimeOffset startedAt, DateTimeOffset endedAt,
        TeamType winner, MatchEndReason reason, List<CompletedMatchTeam> teams) =>
        new CompletedMatchRecord
        {
            MatchId = matchId,
            MapKey = _zoneData.MapKey ?? Key.None,
            GameModeKey = _zoneData.GameModeKey,
            StartedAt = (ulong)startedAt.ToUnixTimeMilliseconds(),
            EndedAt = (ulong)(_ratingEndedAt ?? endedAt).ToUnixTimeMilliseconds(),
            MatchType = _zoneData.MatchCard.Data?.Type,
            RatingVersion = RatedMatch ? PersonalMmr.Version : 0,
            ActiveStartedAt = _attackStartTime is {} active ? (ulong)active.ToUnixTimeMilliseconds() : null,
            Winner = winner,
            EndReason = reason,
            Teams = teams,
            Players = CompleteRatingParticipants(_ratingEndedAt ?? endedAt, winner)
        };

    private string? _publishedWeaponSkins;

    /// <summary>The weapon skins each player's current unit wears (comma-separated card ids), keyed by player id.</summary>
    private string WeaponSkinSnapshot()
    {
        var skins = new SortedDictionary<uint, string>();
        foreach (var unit in _playerUnits.Values)
            if (unit.PlayerId is { } playerId && WeaponSkinSelections.Ids(WeaponSkinSelections.For(playerId, unit.SkinKey)) is { Length: > 0 } ids)
                skins[playerId] = ids;
        return System.Text.Json.JsonSerializer.Serialize(skins);
    }

    // Sent on its own so clients that predate the field read an empty update.
    private void PublishWeaponSkins()
    {
        var snapshot = WeaponSkinSnapshot();
        if (snapshot == _publishedWeaponSkins) return;
        _publishedWeaponSkins = snapshot;
        _serviceZone.SendUpdateZone(new ZoneUpdate { WeaponSkinsJson = snapshot });
    }

    // Matchmade casual and ranked rounds pay Gold; custom games, the waiting arena, the editor and time trials do not.
    private bool PaysMatchGold() =>
        !_gameInitiator.IsMapEditor() && _gameInitiator is MatchmakerInitiator &&
        _zoneData.GameModeCard.Ranking is GameRankingType.Friendly or GameRankingType.Ranked &&
        _zoneData.MatchCard.Data?.Type is not MatchType.TimeTrial;

    private Dictionary<uint, MatchGold.Award> ComputeMatchGold(TeamType winner, DateTimeOffset gameEnd) =>
        MatchGold.Compute(_playerUnits.Values.Where(p => p.PlayerId.HasValue).Select(p =>
        {
            var id = p.PlayerId!.Value;
            // The tracker holds totals across reconnects; this session's counters were added just before.
            var archived = _matchParticipation.Find(id);
            IReadOnlyDictionary<PlayerMatchStatType, int> stats = archived?.Stats ?? [];
            IReadOnlyDictionary<ScoreType, float> raw = archived?.RawStats ?? p.Stats ?? [];
            return new MatchGold.Candidate(id, p.Team, p.IsActive && !_gameInitiator.IsPlayerSpectator(id),
                winner != TeamType.Neutral && p.Team == winner, _matchParticipation.PlayedSeconds(id, gameEnd),
                Enum.GetValues<MatchGold.Category>().ToDictionary(c => c, c => MatchGold.Value(c, stats, raw)));
        }), _zoneData.GameModeCard.Ranking is GameRankingType.Ranked);

    private List<CompletedMatchPlayer> CompleteRatingParticipants(DateTimeOffset endedAt, TeamType winner)
    {
        var players = _matchParticipation.Complete(endedAt);
        foreach (var player in players)
        {
            if (_gameInitiator is CustomGamePlayerGroup)
            {
                player.StartingRatingMean = null;
                player.StartingRatingDeviation = null;
            }
            player.ScoreBreakdown = ActionScores.Breakdown(player.PlayerId);
            player.HealingBreakdown = _healingSources.GetValueOrDefault(player.PlayerId);
        }
        if(UsesPersonalMmr)
            foreach(var p in players) p.IsWinner = winner != TeamType.Neutral && p.Presences.LastOrDefault()?.Team == winner;
        return players;
    }

    private static Dictionary<KillAccolade, int>? CloneAccolades(Dictionary<KillAccolade, int>? accolades) =>
        accolades is null ? null : new Dictionary<KillAccolade, int>(accolades);

    private static Dictionary<Key, CompletedMatchDeviceStats>? CloneDeviceStats(
        Dictionary<Key, CompletedMatchDeviceStats>? stats) => stats?.ToDictionary(
        pair => pair.Key, pair => new CompletedMatchDeviceStats { Placed = pair.Value.Placed, Destroyed = pair.Value.Destroyed });

    private DamageData ConvertToDamageData(Damage damage, Vector3 targetPos, Vector3 shotPos, Unit? source = null,
        bool splashDamage = false, bool crit = false,
        float critMultiplier = 1f, DamageFalloff? falloff = null)
    {
        var friendlyFire = _gameInitiator is WaitingArenaInitiator ? null : _zoneData.MatchCard.FriendlyFire;
        var playerDmg = source?.PlayerDamageAmount(damage.PlayerDamage) ?? damage.PlayerDamage;
        if (crit)
        {
            playerDmg *= critMultiplier;
        }

        var worldDmg = damage is { Mining: true }
            ? source?.ToolWorldDamageAmount(damage.WorldDamage) ?? damage.WorldDamage
            : source?.WorldDamageAmount(damage.WorldDamage) ?? damage.WorldDamage;

        var objDmg = source?.ObjectiveDamageAmount(damage.ObjectiveDamage) ?? damage.ObjectiveDamage;

        var blockDmg = splashDamage && !damage.Mining
            ? source?.SplashBlockDamageAmount(worldDmg) ?? worldDmg
            : worldDmg;

        Func<float, float> falloffFunc = dmg => dmg;
        if (falloff is { MaxDamageRange: >= 0 } && falloff.MaxDamageRange < falloff.MinDamageRange)
        {
            var dist = Vector3.Distance(targetPos, shotPos);
            var falloffCoef = float.Max(
                (dist - falloff.MaxDamageRange) /
                (falloff.MinDamageRange - falloff.MaxDamageRange), 0);
            falloffFunc = dmg =>
                falloffCoef > 1
                    ? dist > falloff.MaxRange ? 0f : dmg * falloff.ReductionCoeff
                    : float.Lerp(dmg, dmg * falloff.ReductionCoeff, falloffCoef);
        }

        var selfDmg = falloffFunc(friendlyFire is not null
            ? splashDamage
                ? (1 - friendlyFire.SelfSplashDamageReduction) * playerDmg
                : (1 - friendlyFire.DirectDamageReduction) * playerDmg
            : playerDmg);

        var teamDmg = falloffFunc(!AllowsCustomTeamCombat && friendlyFire is not null
            ? splashDamage
                ? (1 - friendlyFire.SplashDamageReduction) * playerDmg
                : (1 - friendlyFire.DirectDamageReduction) * playerDmg
            : playerDmg);

        var teamDeviceDmg = falloffFunc(friendlyFire is not null
            ? damage.Mining
                ? (1 - friendlyFire.DevicesMiningDamageReduction) * worldDmg
                : splashDamage
                    ? (1 - friendlyFire.DevicesSplashDamageReduction) * worldDmg
                    : (1 - friendlyFire.DevicesDirectDamageReduction) * worldDmg
            : worldDmg);

        var teamObjDmg = falloffFunc(friendlyFire is not null
            ? (1 - friendlyFire.ObjectivesDamageReduction) * objDmg
            : objDmg);

        return new DamageData(selfDmg, teamDmg, falloffFunc(playerDmg), teamDeviceDmg, falloffFunc(worldDmg),
            falloffFunc(blockDmg), teamObjDmg,
            falloffFunc(objDmg), damage.Mining, damage.Melee, damage.IgnoreInvincibility, damage.IgnoreDefences);
    }

    private void RunBlockCheckForUnit(Unit unit)
    {
        var newMapBlocks = MapBinary.GetContainedInUnit(unit, 0);
        var newInsideBlocks = newMapBlocks.Where(b =>
            MapBinary.ContainsBlock(b) && MapBinary[b].Card.Special is BlockSpecialInsideEffect &&
            MapBinary.GetIsActuallyInside(unit, b)).ToList();
        ScoreFireEntries(unit, newInsideBlocks
            .Where(b => Unit.ScoreCardFamily(MapBinary[b].Card.Id ?? "", "block_fire_from_fire_trap"))
            .Select(b => MapBinary.OwnedBlocks.GetValueOrDefault(b)).OfType<Unit>());
        var exitingBlocks = unit.OverlappingMapBlocks.Except(newInsideBlocks);
        unit.UpdateMapBlocks(newMapBlocks);

        foreach (var blk in newInsideBlocks)
        {
            var block = MapBinary[blk];
            if (block.Card.Special is not BlockSpecialInsideEffect insideEffect) continue;

            // Authored traps are ownerless; placed traps retain their owner across respawns.
            var blockOwner = MapBinary.OwnedBlocks.GetValueOrDefault(blk);
            if (!Unit.DoesCombatRelationshipApply(_gameInitiator is WaitingArenaInitiator,
                insideEffect.TriggerTeam, unit.Team, unit.FreeForAllTeamId, block.Team, blockOwner?.PlayerId ?? blockOwner?.OwnerPlayerId)) continue;

            if (!MapBinary.UnitsInsideBlock.TryGetValue(blk, out var value))
            {
                value = new BlockIntervalUpdater(insideEffect, new BlockSource(blk, MapBinary[blk].ToBlock()));
                MapBinary.UnitsInsideBlock.Add(blk, value);
            }

            if (!value.AddUnit(unit)) continue;
            if (Unit.ScoreCardFamily(block.Card.Id ?? "", "block_false") && unit.PlayerId != null &&
                !unit.IsDead && unit.IsActive && blockOwner is { } fakeOwner &&
                GetPlayerFromPlayerId(fakeOwner.PlayerId ?? fakeOwner.OwnerPlayerId ?? 0) is { } builder &&
                builder.Team != TeamType.Neutral && unit.Team != TeamType.Neutral && AreOpponents(unit, builder))
                AwardAction(builder, "Fake block triggered", 1, blk.ToVector3(), unit.Id);

            var (max, min) = UnitSizeHelper.GetExactUnitBounds(unit);
            var blockPos = blk.ToVector3();
            var blockImpact = MapBinary.CreateImpactForBlock(blk,
                Vector3.Clamp(Vector3.Clamp(CoordsHelper.BlockBottom(blk), min, max), blockPos + UnitSizeHelper.ImprecisionVector,
                    blockPos + Vector3.One - UnitSizeHelper.ImprecisionVector));

            // Glue and Caltrops have constant/interval effects without an impact card,
            // so the recovered client otherwise receives no authoritative hit event.
            // Send one source-only impact when a player first enters an owned trap;
            // CasterPlayerId lets the client identify the placing player's hero.
            if (blockImpact.CasterPlayerId.HasValue && unit.PlayerId.HasValue &&
                block.Card?.Id is { } blockCardId &&
                (blockCardId.StartsWith("block_glue", StringComparison.Ordinal) ||
                 blockCardId.StartsWith("block_caltrops", StringComparison.Ordinal)))
            {
                blockImpact.HitUnits = [unit.Id];
                _serviceZone.SendImpact(blockImpact);
            }
            var blockSource = new BlockSource(blk, MapBinary[blk].ToBlock(), blockImpact);

            if (insideEffect.InsideEffects is { Count: > 0 } effects)
            {
                unit.AddEffects(effects.Select(eff => new ConstEffectInfo(eff)), blockSource.Team, blockSource);
            }

            if (insideEffect.EnterEffect?.Effect is null) continue;

            if (insideEffect.EnterEffect.TargetUnit)
            {
                ApplyInstEffect(blockSource, [unit], insideEffect.EnterEffect.Effect, blockImpact,
                    damageBlock: insideEffect.EnterEffect.TargetSelf);
            }
            else if (insideEffect.EnterEffect.TargetSelf)
            {
                ApplyInstEffect(blockSource, [], insideEffect.EnterEffect.Effect, blockImpact,
                    damageBlock: true);
            }
        }

        foreach (var blk in exitingBlocks)
        {
            if (!MapBinary.UnitsInsideBlock.TryGetValue(blk, out var value)) continue;
            value.RemoveUnit(unit);
            if (value.Count <= 0)
            {
                MapBinary.UnitsInsideBlock.Remove(blk);
            }
        }
    }

    private async Task RunGameLoop()
    {
        var tickTimer = new PeriodicTimer(TimeSpan.FromMilliseconds(TickRate));
        try
        {
            var token = GameCanceler.Token;
            EnqueueAction(() =>
            {
                foreach (var mapSpawnPoint in
                         _mapSpawnPoints.Where(s => s.Value.Label is SpawnPointLabel.Objective1))
                {
                    _zoneData.UpdateSpawn(mapSpawnPoint.Key, IsMapSpawnRequirementsMet(mapSpawnPoint.Value));
                }
            });
            while (await tickTimer.WaitForNextTickAsync(token))
            {
                var tickNumber = _tickNumber++;
                var queuedAt = Stopwatch.GetTimestamp();
                EnqueueAction(() => RunTick(tickNumber, queuedAt));
            }
        }
        finally
        {
            tickTimer.Dispose();
        }
    }

    private void RunTick(ulong tickNumber, long queuedAt)
    {
        var startedAt = Stopwatch.GetTimestamp();
        try
        {
            // Phase deadlines run on the zone queue, after setup has committed.
            // A zero-duration timer used to race phase assignment and lose the
            // only Build -> Assault transition permanently.
            if (BuildPhaseDeadline.AdvanceIfDue(_zoneData.Phase,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), UpdatePhase))
                Log.Info(LogCat.Match, $"Build deadline advanced: {DiagnosticName}, phase={_zoneData.Phase.PhaseType}");
            OnTick(tickNumber)();
            TickMapPickups();
            TickBots();
        }
        finally
        {
            var completedAt = Stopwatch.GetTimestamp();
            var queueDelayTicks = startedAt - queuedAt;
            var executionTicks = completedAt - startedAt;
            var queueDelayMillis = ToMilliseconds(queueDelayTicks);
            var executionMillis = ToMilliseconds(executionTicks);
            if (queueDelayMillis >= TickRate || executionMillis >= TickRate)
            {
                var queuedSources = DescribeQueuedActionSources();
                Log.Info(LogCat.Perf, $"Slow tick: tick={tickNumber}, queue delay {queueDelayMillis:F0}ms, " +
                                      $"execution {executionMillis:F0}ms, {DiagnosticName}, {QueuedActionCount} queued" +
                                      (queuedSources.Length == 0 ? string.Empty : $"; sources: {queuedSources}"));
            }
        }
    }

    private static double ToMilliseconds(long stopwatchTicks) => stopwatchTicks * 1000d / Stopwatch.Frequency;

    private Action OnTick(ulong tickNumber) =>
        () =>
        {
            if (tickNumber == 0)
                Log.Info(LogCat.Perf, $"First tick started: {DiagnosticName}, units={_units.Count}");
            TickConquest(SecondsPerTick, tickNumber % TicksForBuffCheck == 0);
            RefreshRallySpawns();
            TickAdminFunny();
            var doBuffCheck = tickNumber % TicksForBuffCheck == 0;
            if (doBuffCheck) PruneThrillsRecipients();
            var doDmgCaptureCheck = tickNumber % TicksForDmgCaptureCheck == 0;
            var doBlockCheck = tickNumber == 0;

            if (doBuffCheck)
            {
                _winningTeam = GetWinningTeam();
                RefreshAssistLeads();
                PublishActionScores();
            }

            foreach (var unit in _units.Values.ToList())
            {
                if (doBlockCheck)
                {
                    RunBlockCheckForUnit(unit);
                }

                if (doBuffCheck && !unit.IsDead && unit.PiggyBankData != null)
                {
                    var stored = MathF.Floor(unit.PiggyBankStoredResource);
                    if (unit.Resource != stored) unit.UpdateData(new UnitUpdate { Resource = stored });
                }

                unit.CleanUpExpired();
                if (unit.IsTestDummy) TickTestDummy(unit);
                var unitSource = unit.GetSelfSource(unit.CreateImpactData());

                if (unit is { CurrentChannelData: { } channelData, TicksPerChannel: > 0 } &&
                    IsChannelPulseDue(tickNumber, unit.NextChannelPulseTick))
                {
                    if (unit.CurrentGear?.Tools[channelData.ToolIndex] is { Tool: ToolChannel channel } currToolLogic)
                    {
                        var channelAmmoRate = ChannelAmmoRate(channel, channelData);
                        if (currToolLogic.IsEnoughAmmoToUse(channelAmmoRate))
                        {
                            if (!ApplyChannelIntervalEffects(unit, channelData, channel))
                            {
                                if (unit.PlayerId is { } playerId)
                                    ReceivedEndChannelRequest(playerId);
                                continue;
                            }

                            var ammoUpdate = currToolLogic.TakeAmmoUpdate(channelAmmoRate);
                            if (ammoUpdate is not null)
                            {
                                unit.UpdateData(new UnitUpdate
                                {
                                    Ammo = new Dictionary<Key, List<Ammo>> { { unit.CurrentGear.Key, [ammoUpdate] } }
                                });
                            }
                            unit.TicksPerChannel = ChannelFireRateTicks(unit, channel);
                            unit.NextChannelPulseTick = GetNextChannelPulseTick(tickNumber, unit.TicksPerChannel);
                        }
                        else if (unit.PlayerId.HasValue)
                        {
                            ReceivedEndChannelRequest(unit.PlayerId.Value);
                        }
                    }
                }

                foreach (var (aura, bounds) in unit.AuraEffects)
                {
                    var auraImpact = unitSource.Impact ?? unit.CreateImpactData();
                    var previousColliders = unit.UnitsInAuraSinceLastUpdate.GetValueOrDefault(aura, []);
                    var currentColliders = _unitOctree.GetColliding(bounds)
                        .Where(target => target.DoesAuraTargetApply(aura, unit)).ToArray();
                    var exiting = previousColliders.Except(currentColliders).ToList();
                    var entering = currentColliders.Except(previousColliders).ToList();
                    unit.UnitsInAuraSinceLastUpdate[aura] = currentColliders;
                    if (exiting.Count > 0)
                    {
                        if (aura.LeaveEffect != null)
                        {
                            ApplyInstEffect(unitSource, exiting, aura.LeaveEffect, auraImpact);
                        }

                        if (aura.ConstantEffects != null)
                        {
                            exiting.ForEach(u =>
                                u.RemoveEffects(aura.ConstantEffects.Select(e => new ConstEffectInfo(e)),
                                    unit.Team, unitSource));
                        }
                    }

                    if (entering.Count > 0)
                    {
                        if (aura.EnterEffect != null)
                        {
                            ApplyInstEffect(unitSource, entering, aura.EnterEffect, auraImpact);
                        }

                        if (aura.ConstantEffects != null)
                        {
                            entering.ForEach(u =>
                                u.AddEffects(aura.ConstantEffects.Select(e => new ConstEffectInfo(e)),
                                    unit.Team, unitSource));
                        }
                    }
                }

                foreach (var (nearby, bounds) in unit.NearbyBlockEffects)
                {
                    var nearbyIds = nearby.Blocks?
                        .Select(key => Databases.Catalogue.GetCard<CardBlock>(key)?.BlockId)
                        .OfType<ushort>()
                        .ToList();
                    if (nearbyIds is not { Count: > 0 } || nearby.Effects == null) continue;
                    var nearbyBlock = MapBinary.CheckBlocks(bounds, block => nearbyIds.Contains(block.Id));
                    if (nearbyBlock is not null)
                    {
                        var imp = MapBinary.CreateImpactForBlock(nearbyBlock.Value, unit.GetMidpoint());
                        unit.AddEffects(nearby.Effects.Select(e => new ConstEffectInfo(e)), unit.Team,
                            new BlockSource(nearbyBlock.Value, MapBinary[nearbyBlock.Value].ToBlock(), imp));
                    }
                    else
                    {
                        unit.RemoveEffects(nearby.Effects.Select(e => new ConstEffectInfo(e)), unit.Team, null,
                            true);
                    }
                }

                if (unit.SpawnId is not null)
                {
                    UpdateSpawnPoint(unit);
                }

                var isDisabled = unit.GetBuff(BuffType.Disabled) > 0;
                switch (unit.UnitCard?.Data)
                {
                    case UnitDataCloud { InsideEffects: not null } unitDataCloud when !isDisabled && unit.CloudEffect is not null:
                        var prevColliders = unit.CloudEffect.NearbyUnits;
                        var currColliders = _unitOctree.GetColliding(unit.CloudEffect.Shape);

                        unit.CloudEffect.NearbyUnits = currColliders;
                        foreach (var exit in prevColliders.Except(currColliders))
                        {
                            exit.RemoveEffects(
                                unitDataCloud.InsideEffects.Select(e => new ConstEffectInfo(e)), unit.Team,
                                unitSource);
                        }

                        foreach (var enter in currColliders.Except(prevColliders))
                        {
                            enter.AddEffects(unitDataCloud.InsideEffects.Select(e => new ConstEffectInfo(e)),
                                unit.Team, unitSource);
                        }
                        break;

                    case UnitDataDamageCapture unitDataDamageCapture when unit.DamageCaptureEffect is not null:
                        var nearby = _unitOctree.GetColliding(unit.DamageCaptureEffect.Shape);
                        var prevBaddies = unit.DamageCaptureEffect.NearbyUnits;
                        var nearbyBaddies = nearby.Where(u =>
                            (u.UnitCard?.Labels?.Contains(unitDataDamageCapture.CapturerLabel) ?? false) &&
                            AreOpponents(u, unit)).ToArray();

                        var doUpdate = false;
                        unit.DamageCaptureEffect.NearbyUnits = nearbyBaddies;
                        if (unitDataDamageCapture.ZoneEffects is not null)
                        {
                            foreach (var baddie in prevBaddies.Except(nearbyBaddies))
                            {
                                doUpdate = true;
                                baddie.RemoveEffects(
                                    unitDataDamageCapture.ZoneEffects.Select(e => new ConstEffectInfo(e)),
                                    unit.Team, unitSource);
                            }
                            foreach (var baddie in nearbyBaddies.Except(prevBaddies))
                            {
                                doUpdate = true;
                                baddie.AddEffects(
                                    unitDataDamageCapture.ZoneEffects.Select(e => new ConstEffectInfo(e)),
                                    unit.Team, unitSource);
                            }
                        }

                        if (doUpdate)
                        {
                            unit.UpdateData(new UnitUpdate
                            {
                                DamageCapturers = nearbyBaddies.Select(u => u.Id).ToList()
                            });
                        }

                        if (doDmgCaptureCheck &&
                            unitDataDamageCapture.DamagePerCapturer is { } damagePerCapturer)
                        {
                            for (var i = nearbyBaddies.Length; i > 0; i--)
                            {
                                if (!damagePerCapturer.TryGetValue(i, out var dmg)) continue;
                                var dData = new DamageData(0, 0, 0, 0, 0, 0, 0,
                                    dmg, false, false, false, true);
                                foreach (var enemy in nearbyBaddies)
                                {
                                    var enemyImpact = enemy.CreateImpactData(sourceKey: unitDataDamageCapture.DamageSource);
                                    enemyImpact.Impact = unitDataDamageCapture.DamageImpact;
                                    enemyImpact.HitUnits = [unit.Id];
                                    unit.TakeDamage(dData, enemyImpact, false, enemy, null);
                                }
                                break;
                            }
                        }
                        break;

                    case UnitDataDrill dataDrill:
                        if (dataDrill.HitsLimit <= unit.HitCount)
                        {
                            var impact = unit.CreateBlankImpactData();
                            unit.Killed(impact);
                        }
                        break;

                    case UnitDataLandmine when !isDisabled && unit.LandmineEffect is not null:
                        var nearbyUnits = _unitOctree.GetColliding(unit.LandmineEffect.Shape);
                        if (nearbyUnits.Any(u => !u.IsDead && (u.PlayerId != null || u.IsCombatPracticeTarget) && AreOpponents(u, unit)))
                        {
                            unit.Killed(unit.CreateBlankImpactData());
                        }
                        break;

                    case UnitDataPortal portalData when !isDisabled && unit.PortalLinked.LinkedPortalUnitId is not null:
                        var portalSize = unit.UnitCard.Size ?? Vector3s.Zero;
                        if (portalSize != Vector3s.Zero)
                        {
                            var otherPortal = _units.GetValueOrDefault(unit.PortalLinked.LinkedPortalUnitId.Value);
                            if (otherPortal is null) break;

                            var unitMidpoint = unit.GetMidpoint();
                            var teleportRange = new BoundingBoxEx(unitMidpoint,
                                new Vector3(0.5f, portalSize.y, 0.5f));

                            var unitsForTeleport = _unitOctree.GetColliding(teleportRange).Where(u =>
                                u.Id != unit.Id && (portalData.UnitsFilter is not { } targeting || u.DoesEffectApply(targeting, unit)));

                            if (unitsForTeleport.FirstOrDefault() is { } unitToTeleport)
                            {
                                if (!unit.CanTeleport || !otherPortal.CanTeleport) break;

                                Log.Info(LogCat.Match,
                                    $"Portal teleport: target={unitToTeleport.Id}, from={unit.Id}, to={otherPortal.Id}, " +
                                    $"fromDisabled={unit.IsBuff(BuffType.Disabled)}, toDisabled={otherPortal.IsBuff(BuffType.Disabled)}, " +
                                    $"fromLinked={unit.PortalLinked.LinkedPortalUnitId?.ToString() ?? "null"}, " +
                                    $"toLinked={otherPortal.PortalLinked.LinkedPortalUnitId?.ToString() ?? "null"}, " +
                                    $"fromJustTeleported={unit.JustTeleported}, toJustTeleported={otherPortal.JustTeleported}");

                                _serviceZone.SendPortalTeleport(unitToTeleport.Id, unit.Id, otherPortal.Id);
                                ScoreDeviceUse(unit, unitToTeleport, "Portal used");
                                var telePos = otherPortal.GetMidpoint();
                                telePos = telePos with
                                {
                                    Y = telePos.Y - (unitMidpoint.Y - unitToTeleport.Transform.Position.Y)
                                };
                                SendManeuver(unitToTeleport.Id, new ManeuverTeleport
                                {
                                    Position = telePos
                                });

                                var blankLink = new PortalLink
                                {
                                    LinkedPortalUnitId = null
                                };
                                unit.JustTeleported = true;
                                unit.LastTeleport = DateTimeOffset.Now;
                                UnitUpdated(unit, new UnitUpdate
                                {
                                    PortalLink = blankLink
                                });
                                otherPortal.JustTeleported = true;
                                otherPortal.LastTeleport = DateTimeOffset.Now;
                                UnitUpdated(otherPortal, new UnitUpdate
                                {
                                    PortalLink = blankLink
                                });
                            }
                            else
                            {
                                var teleport2Range = new BoundingBoxEx(otherPortal.GetMidpoint(),
                                    new Vector3(0.5f, portalSize.y, 0.5f));

                                var otherForTeleport = _unitOctree.GetColliding(teleport2Range).Where(u =>
                                    u.Id != otherPortal.Id && (portalData.UnitsFilter is not { } targeting ||
                                                               u.DoesEffectApply(targeting, otherPortal)));

                                if (!otherForTeleport.Any())
                                {
                                    if (unit.JustTeleported)
                                    {
                                        UnitUpdated(unit, new UnitUpdate
                                        {
                                            PortalLink = unit.PortalLinked
                                        });
                                    }
                                    unit.JustTeleported = false;

                                    if (otherPortal.JustTeleported)
                                    {
                                        UnitUpdated(otherPortal, new UnitUpdate
                                        {
                                            PortalLink = otherPortal.PortalLinked
                                        });
                                    }
                                    otherPortal.JustTeleported = false;
                                }
                            }
                        }
                        break;

                    case UnitDataPlayer:
                        if (unit is { RespawnTime: not null, IsDead: true, PlayerId: not null, IsActive: true, IsDropped: true } &&
                            unit.RespawnTime < DateTimeOffset.Now &&
                            SelectedSpawnForRespawn(unit.PlayerId.Value, unit.Team) is { Lock: SpawnPointLockType.Free } spawnPoint)
                        {
                            if (_mapSpawnPoints.TryGetValue(spawnPoint.Id, out var mapSpawnPoint))
                            {
                                var spawnPos = GetSpawnPosition(mapSpawnPoint.Position, 2);
                                var spawnRot = Direction2dHelper.Rotation(mapSpawnPoint.Direction);
                                if (unit.Respawn(spawnPos, spawnRot))
                                {
                                    unit.SpawnProtectionTime =
                                        DateTimeOffset.Now.AddSeconds(_zoneData.MatchCard.RespawnLogic
                                            ?.SpawnProtectionSeconds ?? 0);
                                    _zoneData.UpdateSpawnTime(unit.PlayerId.Value, null);
                                }
                            }
                            else if (_rallyPlayers.ContainsKey(spawnPoint.Id))
                            {
                                TryRallyRespawn(unit, spawnPoint.Id);
                            }
                            else if (_playerSpawnPoints.TryGetValue(spawnPoint.Id, out var playerSpawnPoint))
                            {
                                var spawnMidpoint = playerSpawnPoint.GetMidpoint();
                                var spawnPos = spawnMidpoint with
                                {
                                    Y = spawnMidpoint.Y - (playerSpawnPoint.UnitCard?.Size?.y ?? 0) / 2.0f
                                };

                                spawnPos = GetSpawnPosition(spawnPos, playerSpawnPoint.UnitCard?.SpawnPoint?.SideShift ?? 0);
                                if (unit.Respawn(spawnPos, Quaternion.Identity, playerSpawnPoint.Transform.Rotation))
                                {
                                    _zoneData.UpdateSpawnTime(unit.PlayerId.Value, null);
                                    // The device's lock is otherwise refreshed once per tick, so anyone else whose
                                    // timer ran out this tick would spawn inside this player. Lock it now; they wait
                                    // in the death cam until it clears or they pick another spawn.
                                    UpdateSpawnPoint(playerSpawnPoint);
                                    ScoreDeviceUse(playerSpawnPoint, unit, "Ally spawned");
                                }
                            }
                        }

                        if (unit.DoRecall)
                        {
                            unit.EndRecall();
                            if (_mapSpawnPoints.TryGetValue(_defaultSpawnId[(int)unit.Team], out var mapSpawnPoint))
                            {
                                var spawnPos = GetSpawnPosition(mapSpawnPoint.Position, 2);
                                SendManeuver(unit.Id, new ManeuverTeleport
                                {
                                    Position = spawnPos
                                });
                                _serviceZone.SendDoRecall(unit.Id);
                            }
                        }

                        if (unit.IsNewAbilityChargeReady && !isDisabled)
                            unit.AbilityChargeGained();
                        if (unit.IsTriggerTimeUp)
                        {
                            unit.AbilityUsed();
                            unit.AbilityTriggered = false;
                            unit.AbilityTriggerTimeEnd = null;
                            unit.RemoveTriggerEffects();
                        }

                        if (unit.LastMoveTime.HasValue && (DateTimeOffset.Now - unit.LastMoveTime.Value).TotalSeconds >
                            _zoneData.GameModeCard.AntiAfk?.AfkWarningSeconds && unit.PlayerId is not null &&
                            !IsBotPlayer(unit.PlayerId.Value) && _instanceId is not null && !HasEnded)
                        {
                            if (!unit.WasAfkWarned)
                            {
                                EnqueueAction(() => Databases.RegionServerDatabase.SendAfkWarning(unit.PlayerId.Value, _instanceId));
                                unit.WasAfkWarned = true;
                            }

                            if (ShouldKickForAfk(_zoneData.GameModeCard.AntiAfk,
                                    (DateTimeOffset.Now - unit.LastMoveTime.Value).TotalSeconds))
                            {
                                EnqueueAction(() => Databases.RegionServerDatabase.KickForAfk(unit.PlayerId.Value, _instanceId));
                                unit.LastMoveTime = null;
                            }
                        }

                        break;

                    case UnitDataShower showerData when !unit.ShowerStarted:
                        if (unit.Key == YuriNIceIgloo.UnitKey)
                        {
                            SpawnYuriNIceIgloo(unit);
                        }
                        else
                        {
                            unit.StartShower(rand => OnShower(unit, showerData, rand));
                        }
                        break;
                }

                if (!doBuffCheck) continue;

                unit.ApplyBuffEffects(BuffMultiplier);
                unit.ReportScoreSpots();

                if (unit.WinningTeam == _winningTeam) continue;
                foreach (var contextEffect in unit.MatchContextEffects)
                {
                    OnMatchContextChanged(unit, unit.WinningTeam, _winningTeam, contextEffect);
                }

                unit.WinningTeam = _winningTeam;
            }

            foreach (var (block, blockUpdater) in MapBinary.UnitsInsideBlock)
            {
                var applyUnits = blockUpdater.GetApplyIntervalTo();
                var blockPos = block.ToVector3();
                if (blockUpdater.Effect.IntervalEffect?.Effect is null) continue;
                foreach (var unit in applyUnits)
                {
                    var (max, min) = UnitSizeHelper.GetExactUnitBounds(unit);
                    var blockImpact = MapBinary.CreateImpactForBlock(block,
                        Vector3.Clamp(Vector3.Clamp(CoordsHelper.BlockBottom(block), min, max),
                            blockPos + UnitSizeHelper.ImprecisionVector,
                            blockPos + Vector3.One - UnitSizeHelper.ImprecisionVector));
                    var blockSource = new BlockSource(block, MapBinary[block].ToBlock(), blockImpact);

                    if (blockUpdater.Effect.IntervalEffect.TargetUnit)
                    {
                        ApplyInstEffect(blockSource, [unit], blockUpdater.Effect.IntervalEffect.Effect, blockImpact,
                            damageBlock: blockUpdater.Effect.IntervalEffect.TargetSelf);
                    }
                    else if (blockUpdater.Effect.IntervalEffect.TargetSelf)
                    {
                        ApplyInstEffect(blockSource, [], blockUpdater.Effect.IntervalEffect.Effect, blockImpact,
                            damageBlock: true);
                    }
                }
            }

            foreach (var (_, idx) in
                     _zoneData.SurrenderEndTime.Select((s, idx) => (s, idx))
                         .Where(time => time.s.HasValue && time.s < DateTimeOffset.Now).ToList())
            {
                _serviceZone.SendSurrenderEnd((TeamType)idx, false);
                _zoneData.IsSurrenderRequest[idx] = false;
                _zoneData.SurrenderEndTime[idx] = null;
                _lastSurrenderTime[idx] = DateTimeOffset.Now;
            }

            if (_endMatchTask?.Status is TaskStatus.Created)
            {
                _endMatchTask.Start();
            }

            TickSkillRecovery();
            TickAvalancheAreas(DateTimeOffset.Now);
            FlushBuffer();

            _unitsToDrop.ForEach(DropUnit);
            _unitsToDrop.Clear();
            if (tickNumber == 0 && !_firstTickCompleted)
            {
                _firstTickCompleted = true;
                Log.Info(LogCat.Perf, $"First tick completed: {DiagnosticName}, units={_units.Count}");
            }
        };

    private void FlushBuffer() => _sendBuffer.UseBuffer(_sessionsSender.Send);

    private void OnRespawnTimerIncreased(object? sender, ElapsedEventArgs e)
    {
        if (_respawnIncreaseTimer == null)
        {
            return;
        }

        _respawnIncreaseTimer.Stop();
        try
        {
            if (EnqueueAction(() =>
                {
                    IncreaseSpawnTime(_respawnIncreaseTimer);
                    _respawnIncreaseTimer.Start();
                }))
            {
                return;
            }

            _respawnIncreaseTimer.Dispose();
            _respawnIncreaseTimer = null;
        }
        catch (ObjectDisposedException)
        {
            if (_respawnIncreaseTimer != null)
            {
                _respawnIncreaseTimer.Dispose();
                _respawnIncreaseTimer = null;
            }
        }
    }

    private void PublishNextSupply(SupplySequenceItem next)
    {
        _scheduledSupplySeconds += next.Seconds;
        _zoneData.UpdateSupplyTime(next, GetSupplyPosition(next));
    }

    private void OnSupplyTimerElapsed(object? sender, ElapsedEventArgs e)
    {
        // StartTimer is one-shot. Only the zone queue may inspect units, publish the
        // next drop, or advance the sequence. Timer callbacks otherwise race unit
        // creation/removal, and System.Timers silently swallows their exceptions.
        if (sender is Timer timer && !EnqueueAction(() => AdvanceSupplyDrop(timer)))
            timer.Dispose();
    }

    private void AdvanceSupplyDrop(Timer timer)
    {
        if (!ReferenceEquals(timer, _supplyTimer)) return;
        if (HasEnded || _zoneData.MatchCard.SupplyLogic is null)
        {
            timer.Dispose();
            _supplyTimer = null;
            return;
        }

        try
        {
            var supplyDrop = _zoneData.SupplyInfo.NextSupplyDrop;
            var position = _zoneData.SupplyInfo.Position;
            if (supplyDrop.HasValue && position.HasValue)
            {
                var supply = CreateSupplyUnit(supplyDrop.Value, position.Value);
                if (supply?.UnitCard?.Labels?.Contains(UnitLabel.SupplyBlockbuster) == true &&
                    _zoneData.MatchCard.RespawnLogic is { BlockbusterRespawnIncreaseSeconds: > 0 } respawn &&
                    _scheduledSupplySeconds <= respawn.BlockbusterRespawnCutoffSeconds)
                    _respawnTime += respawn.BlockbusterRespawnIncreaseSeconds;
            }

            _supplyTimes++;
            var sequence = ConquestSupplies(_zoneData.MatchCard.SupplyLogic.Sequence);
            SupplySequenceItem? next = null;
            if (sequence is { Count: > 0 } && _supplyTimes < sequence.Count)
                next = sequence[_supplyTimes];
            else if (ConquestSupplies(_zoneData.MatchCard.SupplyLogic.RepeatSequence) is { Count: > 0 } repeat)
                next = repeat[(_supplyTimes - (sequence?.Count ?? 0)) % repeat.Count];

            if (next is null)
            {
                timer.Dispose();
                _supplyTimer = null;
                return;
            }

            PublishNextSupply(next);
            timer.Interval = Math.Max(1, TimeSpan.FromSeconds(next.Seconds).TotalMilliseconds);
            timer.Start();
        }
        catch (ObjectDisposedException)
        {
            timer.Dispose();
            _supplyTimer = null;
        }
    }
}
