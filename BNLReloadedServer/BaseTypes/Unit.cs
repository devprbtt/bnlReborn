using System.Collections.Immutable;
using System.Numerics;
using BNLReloadedServer.Database;
using BNLReloadedServer.Octree_Extensions;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.Service;
using ObservableCollections;
using BNLReloadedServer.Logging;

namespace BNLReloadedServer.BaseTypes;

public partial class Unit
{
    public uint Id;
    public TeamType Team;
    public ZoneTransform Transform = new();
    public bool Controlled;
    private float _shield;
    private readonly ObservableList<ImmutableList<ConstEffectInfo>> _constEffects = [new List<ConstEffectInfo>().ToImmutableList()];
    private readonly Dictionary<Key, HashSet<EffectSource>> _effectSources = new();
    private readonly Dictionary<Key, HashSet<EffectSource>> _nestedEffectSources = new();
    public Key Key;
    private Dictionary<BuffType, float> _buffs = new();
    private float _health;
    private float _forcefield;
    private bool _isCommonMovementActive;
    public float Resource;
    public uint? PlayerId;
    public DamageCreditType DamageCredit { get; private set; }
    public readonly Key SkinKey = Key.None;
    public Key? AbilityKey;
    public int AbilityCharges;
    private long _abilityChargeCooldownEnd;
    public uint? SpawnId;
    public bool IsRecall;
    public bool IsDead = false;
    public Func<bool>? ConquestDamageBlocked { get; set; }
    public bool IsActive = true;
    public uint? FreeForAllTeamId { get; private set; }
    public bool FreeForAllPlayer => FreeForAllTeamId.HasValue;
    public bool IsFirstLand = true;
    public bool WasAfkWarned;
    public readonly List<GearData> Gears = [];
    private int _currentGearIndex = -1;
    public readonly Dictionary<int, DeviceData> Devices = new();
    public Dictionary<Key, int> DeviceLevels = new();
    public BuildInfo? CurrentBuildInfo;
    public uint? OwnerPlayerId;
    public uint? CombatOwnerPlayerId => PlayerId ?? OwnerPlayerId;

    public void AssignFreeForAllTeam(uint? teamId)
    {
        FreeForAllTeamId = teamId;
    }
    public uint? TurretTargetId = 0U;
    public TeslaChargeType TeslaCharge = TeslaChargeType.NoCharge;
    private int _charges;
    public PortalLink PortalLinked = new();
    private DateTimeOffset? _bombTimeoutEnd;
    private float? _unitProjectileInitSpeed;
    private List<uint> _damageCapturers = [];
    private float _capturePoints = 0.5f;
    public List<Vector3s> CloudAffectedBlocks = [];
    public HashSet<Vector3s> OverlappingMapBlocks = [];
    public Action? OnDestroyed;
    public bool LastDashChargeMax = false;

    public DashChargeState DashCharge { get; } = new();
    public bool AbilityTriggered = false;
    public Vector3s? AttachedTo = null;

    public DateTimeOffset CreationTime;
    private readonly DateTimeOffset? _expirationTime;
    private DateTimeOffset? _rechargeForcefieldTime;
    public DateTimeOffset? StartChargeTime;
    public DateTimeOffset? TimeTillNextAbilityCharge;
    // Cooldown multiplier the running ability cooldown was scheduled with; see RescaleAbilityCooldown.
    private float _abilityCooldownMultiplier = 1f;
    public DateTimeOffset? AbilityTriggerTimeEnd;
    public DateTimeOffset? RespawnTime;
    // Selected class perk card id; null for units built outside CreatePlayerUnit, which play the class default.
    public string? ClassPerkId;
    public string? ActiveClassPerk
    {
        get
        {
            var type = (UnitCard?.Data as UnitDataPlayer)?.Class.GetCard<CardHeroClass>()?.Type;
            return type != null && ClassPerkCatalogue.ClassOf(ClassPerkId) == type ? ClassPerkId : ClassPerkCatalogue.DefaultFor(type);
        }
    }
    public DateTimeOffset? RecallTime;
    public DateTimeOffset? SpawnProtectionTime;
    public DateTimeOffset? LastMoveTime;

    public ulong TicksPerChannel = 0;
    public ulong NextChannelPulseTick = 0;
    public ChannelData? CurrentChannelData;

    public InstEffect? OnMortarHit;

    public int HitCount = 0;

    public bool JustTeleported = false;
    public DateTimeOffset? LastTeleport;

    public bool IsDropped;
    public bool CanPickUp = true;

    private bool _wasDisabled;
    private DateTimeOffset? _disabledTime;
    private bool _wasConfused;
    private bool _everConfused;
    private bool _wasDisarmed;

    private uint? PermaOwnerPlayerId { get; }
    private TeamType PermaTeam { get; }

    private Dictionary<ConstEffectInfo, PersistOnDeathSource>? _returnOnRevive;

    public readonly EffectArea? CloudEffect;
    public readonly EffectArea? DamageCaptureEffect;
    public readonly EffectArea? LandmineEffect;

    public bool AdminSpectatorEntity { get; set; }
    public readonly Dictionary<Unit, DateTimeOffset> RecentDamagers = new();
    // Enemy player damage taken this life, per attacker; an attacker drops out when its assist window expires.
    public readonly Dictionary<Unit, float> RecentDamageTaken = new();

    private float _activePullForce;
    private uint? _activePuller;

    public TimeSpan TimeSinceCreated => DateTimeOffset.Now - CreationTime;

    // Seconds until a bomb's fuse runs out (negative once it has), or null for a unit with no running fuse.
    public float? BombSecondsLeft => _bombTimeoutEnd is { } end ? (float)(end - DateTimeOffset.Now).TotalSeconds : null;

    public bool IsFuseExpired => _bombTimeoutEnd.HasValue && !IsBuff(BuffType.Disabled) &&
                                 DateTimeOffset.Now >= _bombTimeoutEnd;

    public bool IsExpired => _expirationTime.HasValue && DateTimeOffset.Now >= _expirationTime;

    public ulong? BlockbusterBreakDeadline => UnitCard?.Data is UnitDataCommon &&
        UnitCard.Labels?.Contains(UnitLabel.SupplyBlockbuster) == true && _expirationTime.HasValue
        ? (ulong)_expirationTime.Value.ToUnixTimeMilliseconds() : null;

    internal float LastCompletedChargeLength;

    public float LengthOfCharge =>
        StartChargeTime is null ? 0.0f : (float)(DateTimeOffset.Now - StartChargeTime.Value).TotalSeconds;

    public bool IsNewAbilityChargeReady =>
        TimeTillNextAbilityCharge is not null && DateTimeOffset.Now >= TimeTillNextAbilityCharge;

    public bool IsTriggerTimeUp => AbilityTriggered && (AbilityTriggerTimeEnd is null || DateTimeOffset.Now >= AbilityTriggerTimeEnd);

    public bool DoRecall => IsRecall && RecallTime is not null && RecallTime < DateTimeOffset.Now;

    public bool CanTeleport => !JustTeleported && (LastTeleport is null || DateTimeOffset.Now - LastTeleport > TimeSpan.FromSeconds(1));

    public bool HasSpawnProtection => SpawnProtectionTime is not null && SpawnProtectionTime > DateTimeOffset.Now;

    public IServiceZone? ZoneService { get; set; }

    public ImmutableDictionary<Key, ulong?> InitialEffects { get; set; }

    public ImmutableList<ConstEffectInfo> ActiveEffects
    {
        get => _constEffects[0];
        set => _constEffects[0] = value;
    }

    private UnitSource SelfSource { get; }

    public readonly Dictionary<ConstEffectAura, Unit[]> UnitsInAuraSinceLastUpdate = new();
    public readonly Dictionary<ConstEffectAura, IBoundingShape> AuraEffects = new();
    public readonly Dictionary<ConstEffectOnNearbyBlock, IBoundingShape> NearbyBlockEffects = new();

    public TeamType WinningTeam = TeamType.Neutral;
    public readonly List<ConstEffectOnMatchContext> MatchContextEffects = [];

    private bool _skipBuffSet;

    public CardUnit? UnitCard => Databases.Catalogue.GetCard<CardUnit>(Key);

    public UnitSource GetSelfSource(ImpactData? impactData = null) =>
        impactData == null ? SelfSource : new UnitSource(this, impactData);

    internal void SetDamageCredit(DamageCreditType damageCredit) => DamageCredit = damageCredit;

    public Vector3 GetMidpoint() => GetMidpoint(Transform.Position);

    public Vector3 GetMidpoint(Vector3 unitPos) =>
        UnitCard is { Size: not null } uCard ? uCard.PivotType switch
        {
            UnitPivotType.Zero => unitPos + uCard.Size.Value.ToVector3() / 2,
            UnitPivotType.Center => unitPos,
            UnitPivotType.CenterBottom or
            UnitPivotType.PointBottom => unitPos with
            {
                Y = unitPos.Y + (PlayerId != null
                    ? Transform.IsCrouch ? 0.45f : 0.95f
                    : uCard.Size.Value.ToVector3().Y / 2)
            },
            _ => unitPos
        } : unitPos;

    public Vector3 GetFallPosition() =>
        UnitCard is { Size: not null } uCard ? uCard.PivotType switch
        {
            UnitPivotType.Zero => Transform.Position + uCard.Size.Value.ToVector3() with { Y = 0 } / 2,
            UnitPivotType.Center => Transform.Position with
            {
                Y = Transform.Position.Y - uCard.Size.Value.ToVector3().Y / 2
            },
            _ => Transform.Position
        } : Transform.Position;

    public Vector3 GetExactPosition() => GetExactPosition(Transform.Position);

    public Vector3 GetExactPosition(Vector3 position) => Vector3.Lerp(position,
        position + Transform.GetLocalVelocity(),
        Math.Clamp(((ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds() - LastMoveUpdateTime) / 1000f,
            0, 1));

    private Vector3 GetExactPositionInFuture(float futureSeconds) => GetExactPositionInFuture(Transform.Position, futureSeconds);

    private Vector3 GetExactPositionInFuture(Vector3 position, float futureSeconds) => Vector3.Lerp(position,
        position + Transform.GetLocalVelocity(),
        Math.Clamp(((ulong)DateTimeOffset.Now.AddSeconds(futureSeconds).ToUnixTimeMilliseconds() - LastMoveUpdateTime) / 1000f,
            0, 1));

    public IEnumerable<Vector3> GetPositionSteps(uint stepCount, bool extraStep = false)
    {
        if (stepCount <= 0 || Transform.LocalVelocity == Vector3s.Zero)
        {
            yield return Transform.Position;
            yield break;
        }

        var initialPosition = Transform.Position;
        var exactPosition = GetExactPosition();
        var step = (exactPosition - initialPosition) / stepCount;
        for (var i = 0; i <= stepCount; i++)
        {
            yield return initialPosition + i * step;
        }

        if (extraStep)
        {
            yield return GetExactPositionInFuture(0.1f);
        }
    }

    public bool AdminFunnyHeld;
    public bool AdminFunnyMode { get; private set; }
    public bool AdminInvisible { get; private set; }
    public void SetAdminInvisible(bool enabled)
    {
        if(enabled && (!AdminFunnyMode || IsDead))return;
        AdminInvisible=enabled;
        UpdateData(new UnitUpdate {Buffs=ExtractBuffs(ActiveEffects.Select(info=>info.Key).Distinct())});
    }
    private long _adminStormEpochMs;
    public void SetAdminFunnyStormEpoch(long epochMs)
    {
        if (!AdminFunnyMode) return;
        _adminStormEpochMs = epochMs;
        UpdateData(new UnitUpdate { Buffs = ExtractBuffs(ActiveEffects.Select(info => info.Key).Distinct()) });
    }
    public void SetAdminFunnyMode(bool enabled, long? stormEpochMs = null)
    {
        if(!enabled)AdminInvisible=false;
        if (enabled) _adminStormEpochMs = stormEpochMs ?? (AdminFunnyMode ? _adminStormEpochMs : DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        else _adminStormEpochMs = 0;
        AdminFunnyMode = enabled;
        var buffs = ExtractBuffs(ActiveEffects.Select(info => info.Key).Distinct());
        var baseHealth = UnitCard?.Health?.Health?.MaxHealth ?? 1;
        var maxHealth = baseHealth * Math.Max(0, 1 + buffs.GetValueOrDefault(BuffType.HealthCap));
        UpdateData(new UnitUpdate { Buffs = buffs, Health = IsDead ? null : enabled ? 2000 : Math.Min(_health,maxHealth) });
    }

    public bool IsBuff(BuffType buff) => (AdminFunnyHeld && buff is BuffType.Root or BuffType.Disarm) || _buffs.ContainsKey(buff);

    public float GetBuff(BuffType buff, float def = 0) => _buffs.GetValueOrDefault(buff, def);

    private bool IsImmune(ConstEffectInfo effect)
    {
        var immunities = ActiveEffects.Select(info => info.Card.Effect).OfType<ConstEffectImmunity>();

        foreach (var immunity in immunities)
        {
            if (Blocks(immunity, effect)) return true;
        }

        return false;
    }

    private static bool Blocks(ConstEffectImmunity immunity, ConstEffectInfo effect) =>
        (immunity.EffectLabels?.Intersect(effect.Card.Labels ?? []).Any() ?? false) ||
        (immunity.EffectKeys?.Contains(effect.Key) ?? false);

    // A newly applied immunity also removes the matching effects already on the unit, timed ones included,
    // so an immunity gained while slowed (or pulled, jinxed...) ends that effect instead of only blocking the next.
    private void ClearEffectsBlockedBy(IReadOnlyCollection<ConstEffectInfo> added)
    {
        var immunities = added.Select(e => e.Card.Effect).OfType<ConstEffectImmunity>().ToList();
        if (immunities.Count == 0) return;
        var blocked = ActiveEffects.Where(e => immunities.Exists(i => Blocks(i, e))).ToList();
        if (blocked.Count == 0) return;
        foreach (var effect in blocked) _effectSources.Remove(effect.Key);
        ActiveEffects = ActiveEffects.RemoveRange(blocked);
        ReconcilePull();
    }

    private bool ContainsLabelOrIsUnitType(EffectTargeting targeting)
    {
        if (UnitCard is not { } uCard) return false;
        if (targeting.AffectedLabels is { } labels && labels.Count != 0 &&
            (!uCard.Labels?.Intersect(labels).Any() ?? true)) return false;
        return targeting.AffectedUnits is not { } units || units.Count == 0 ||
               units.Exists(u => u == uCard.Data?.Type);
    }

    public bool DoesEffectApply(ConstEffectInfo effect) =>
        effect.Card.Effect?.Targeting is not { } targeting || ContainsLabelOrIsUnitType(targeting);

    public bool DoesEffectApply(ConstEffectInfo effect, TeamType sourceTeam) =>
        effect.Card.Effect?.Targeting is not { } targeting || DoesEffectApply(targeting, sourceTeam);

    private bool DoesConstantEffectApply(ConstEffectInfo effect, TeamType sourceTeam, EffectSource? source,
        bool targetSelf = false)
    {
        // A self wrapper selects the unit carrying it, not the unit that applied
        // it. Keep the real source in bookkeeping; only targeting is holder-relative.
        if (targetSelf || effect.Card.Effect is ConstEffectSelf)
        {
            sourceTeam = Team;
            source = SelfSource;
        }
        return (effect.Card.Effect?.Targeting is not { } targeting || DoesEffectApply(targeting, sourceTeam, source)) &&
            (effect.Card.Effect is not ConstEffectBuff { Targeting: { IgnoreCaster: true } } ||
             source is not UnitSource caster || caster.Unit.Id != Id);
    }

    private static readonly Key RadarSpot = Catalogue.Key("effect_device_radar_spot");

    internal void ReleaseRadarSpots()
    {
        // Direct removal can bypass the ordinary aura exit tick.
        foreach (var (aura, targets) in UnitsInAuraSinceLastUpdate)
        {
            if (aura.ConstantEffects is not [var key] || key != RadarSpot) continue;
            foreach (var target in targets)
                target.RemoveEffects([new ConstEffectInfo(key)], Team, SelfSource);
        }
    }

    public bool DoesAuraTargetApply(ConstEffectAura aura, Unit caster)
    {
        if (aura.Targeting is { } targeting &&
            (!DoesEffectApply(targeting, caster) || (targeting.IgnoreCaster && caster.Id == Id)))
            return false;

        // Radar puts its opponent filter on the spot, not the outer aura. Include
        // it in membership so a stationary device enters/exits on each Jinx flip.
        if (aura.ConstantEffects is [var key] && key == RadarSpot &&
            Databases.Catalogue.GetCard<CardEffect>(key)?.Effect?.Targeting is { } spot)
            return DoesEffectApply(spot, caster) && (!spot.IgnoreCaster || caster.Id != Id);
        return true;
    }

    public bool DoesEffectApply(EffectTargeting targeting, Unit source) =>
        DoesEffectApply(targeting, source.Team, new UnitSource(source));

    private bool DoesEffectApply(EffectTargeting targeting, TeamType sourceTeam, EffectSource? source)
    {
        if (!FreeForAllTeamId.HasValue) return DoesEffectApply(targeting, sourceTeam);
        var sourceTeamId = source is UnitSource unitSource ? unitSource.Unit.FreeForAllTeamId : null;
        return DoesFreeForAllRelationshipApply(targeting.AffectedTeam, FreeForAllTeamId, sourceTeamId) &&
               ContainsLabelOrIsUnitType(targeting);
    }

    internal static bool DoesFreeForAllRelationshipApply(RelativeTeamType relationship, uint? targetOwnerId,
        uint? sourceOwnerId)
    {
        var sameOwner = targetOwnerId.HasValue && sourceOwnerId.HasValue && targetOwnerId == sourceOwnerId;
        return relationship switch
        {
            RelativeTeamType.Friendly => sameOwner,
            RelativeTeamType.Opponent => !sameOwner,
            _ => true
        };
    }

    internal static bool DoesCombatRelationshipApply(bool freeForAll, RelativeTeamType relationship,
        TeamType targetTeam, uint? targetOwnerId, TeamType sourceTeam, uint? sourceOwnerId) =>
        freeForAll
            ? DoesFreeForAllRelationshipApply(relationship, targetOwnerId, sourceOwnerId)
            : relationship switch
            {
                RelativeTeamType.Friendly => targetTeam == sourceTeam,
                RelativeTeamType.Opponent => targetTeam != sourceTeam,
                _ => true
            };

    public bool DoesEffectApply(EffectTargeting targeting, TeamType sourceTeam) =>
        targeting.AffectedTeam switch
        {
            _ when FreeForAllTeamId.HasValue &&
                   !DoesFreeForAllRelationshipApply(targeting.AffectedTeam, FreeForAllTeamId, null) => false,
            RelativeTeamType.Friendly when sourceTeam != Team => false,
            RelativeTeamType.Opponent when sourceTeam == Team && !FreeForAllPlayer => false,
            _ => ContainsLabelOrIsUnitType(targeting)
        };

    public void AddEffect(ConstEffectInfo effect, TeamType sourceTeam, EffectSource? source)
    {
        if (effect.Card is null)
        {
            Log.Warn(LogCat.Match, $"Effect '{effect.Key}' not found in catalogue, skipping");
            return;
        }

        if (!DoesConstantEffectApply(effect, sourceTeam, source) || IsImmune(effect)) return;

        effect = ScaleTimedEffect(effect, source);
        if (IsDead && source is PersistOnDeathSource persistOnDeathSource)
        {
            _returnOnRevive?.TryAdd(effect, persistOnDeathSource);
        }

        if (IsDead)
        {
            return;
        }

        ReportTonyBuildReceived([effect], source);
        RecordActivationBuff([effect], source);
        if (effect is { TimestampEnd: not null })
        {
            var existing = ActiveEffects.Find(e => e.Key == effect.Key);

            if (existing is null && source is not null)
            {
                _effectSources.Add(effect.Key, [source]);
            }
            else if (existing?.ExpirationTime is { } end && end < effect.TimestampEnd)
            {
                existing.UpdateDuration(effect.TimestampEnd.Value);
                _effectSources.Remove(effect.Key);
                if (source is not null)
                {
                    _effectSources.Add(effect.Key, [source]);
                }

                _updater.OnUnitUpdate(this, new UnitUpdate
                {
                    Buffs = _buffs,
                    Effects = ActiveEffects.ToInfoDictionary()
                });
                ReconcilePull();
                return;
            }
            else if (existing is not null)
            {
                return;
            }
        }
        else if (source is not null)
        {
            if (_effectSources.TryGetValue(effect.Key, out var effectSource))
            {
                effectSource.Add(source);
            }
            else
            {
                _effectSources.Add(effect.Key, [source]);
            }
        }

        if (source is not null && effect.Card.Effect is ConstEffectBuff)
        {
            var buffer = source.Impact?.CasterPlayerId is not null
                ? _updater.GetPlayerFromPlayerId(source.Impact.CasterPlayerId.Value)
                : null;

            BuffStatsUpdate(!effect.Card.Positive, source, buffer);
        }

        if (ActiveEffects.Contains(effect))
        {
            ReconcilePull();
            return;
        }

        ActiveEffects = ActiveEffects.Add(effect);
        ClearEffectsBlockedBy([effect]);

        _updater.OnUnitUpdate(this, new UnitUpdate
        {
            Buffs = _buffs,
            Effects = ActiveEffects.ToInfoDictionary()
        });
    }

    public void AddEffects(IEnumerable<ConstEffectInfo> effects, TeamType sourceTeam, EffectSource? source, bool targetSelf = false)
    {
        var appliedEffects = effects.Where(e => DoesConstantEffectApply(e, sourceTeam, source, targetSelf) && !IsImmune(e)).ToList();
        if (appliedEffects.Count == 0) return;

        for (var i = 0; i < appliedEffects.Count; i++)
            appliedEffects[i] = ScaleTimedEffect(appliedEffects[i], source);

        if (IsDead && source is PersistOnDeathSource persistOnDeathSource)
        {
            foreach (var effect in appliedEffects)
            {
                _returnOnRevive?.TryAdd(effect, persistOnDeathSource);
            }
        }

        if (IsDead)
        {
            return;
        }

        ReportHeroEffectScores(appliedEffects, source);
        ReportTonyBuildReceived(appliedEffects, source);
        RecordActivationBuff(appliedEffects, source);
        var doUpdate = false;

        foreach (var effect in appliedEffects.ToList())
        {
            if (effect is { TimestampEnd: not null })
            {
                var existing = ActiveEffects.Find(e => e.Key == effect.Key);

                if (existing is null && source is not null)
                {
                    if (_effectSources.TryGetValue(effect.Key, out var effectSource))
                    {
                        effectSource.Add(source);
                    }
                    else
                    {
                        _effectSources.Add(effect.Key, [source]);
                    }
                }
                else if (existing?.ExpirationTime is { } end && end < effect.TimestampEnd)
                {
                    existing.UpdateDuration(effect.TimestampEnd.Value);
                    _effectSources.Remove(effect.Key);
                    if (source is not null)
                    {
                        if (_effectSources.TryGetValue(effect.Key, out var effectSource))
                        {
                            effectSource.Add(source);
                        }
                        else
                        {
                            _effectSources.Add(effect.Key, [source]);
                        }
                    }
                    doUpdate = true;
                }

                if (existing is null) continue;

                appliedEffects.Remove(effect);
            }
            else if (source is not null)
            {
                if (_effectSources.TryGetValue(effect.Key, out var effectSource))
                {
                    effectSource.Add(source);
                }
                else
                {
                    _effectSources.Add(effect.Key, [source]);
                }
            }
        }

        var actualEffects = appliedEffects.Where(e => !ActiveEffects.Contains(e)).ToList();

        if (source is not null)
        {
            foreach (var effect in actualEffects.Select(e => e.Card).Where(e => e.Effect is ConstEffectBuff))
            {
                var buffer = source.Impact?.CasterPlayerId is not null
                    ? _updater.GetPlayerFromPlayerId(source.Impact.CasterPlayerId.Value)
                    : null;

                BuffStatsUpdate(!effect.Positive, source, buffer);
            }
        }

        if (actualEffects.Count == 0)
        {
            ReconcilePull();
            if (doUpdate)
            {
                _updater.OnUnitUpdate(this, new UnitUpdate
                {
                    Buffs = _buffs,
                    Effects = ActiveEffects.ToInfoDictionary()
                });
            }

            return;
        }

        ActiveEffects = ActiveEffects.AddRange(actualEffects);
        ClearEffectsBlockedBy(actualEffects);

        _updater.OnUnitUpdate(this, new UnitUpdate
        {
            Buffs = _buffs,
            Effects = ActiveEffects.ToInfoDictionary()
        });
    }

    private ConstEffectInfo ScaleTimedEffect(ConstEffectInfo effect, EffectSource? source)
    {
        if (!PlayerId.HasValue || !effect.HasDuration || effect.TimestampEnd is not { } end) return effect;
        var card = effect.Card;
        // Conquest controls the whole team's boost with a shared phase deadline.
        var blockbuster = card.Id?.StartsWith("effect_blockbuster_", StringComparison.Ordinal) == true ||
                          card.Id == "effect_status_shielded_bb";
        if (source == null && blockbuster) return effect;
        var type = card.Positive || blockbuster ? BuffType.PositiveEffectDurationReduction : BuffType.NegativeEffectDurationReduction;
        var reduction = IsDead && source is PersistOnDeathSource
            ? ExtractBuffs(InitialEffects.Keys).GetValueOrDefault(type)
            : GetBuff(type);
        if (reduction <= 0) return effect;
        var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        return end <= now ? effect : new ConstEffectInfo(effect.Key, (ulong?)(now + (ulong)((end - now) * (1 - reduction))));
    }

    public void RemoveEffect(ConstEffectInfo effect, TeamType sourceTeam, EffectSource? source, bool clearAll = false)
    {
        if (effect.HasDuration || !ActiveEffects.Contains(effect)) return;

        if (!DoesConstantEffectApply(effect, sourceTeam, source)) return;

        if (IsDead)
        {
            return;
        }

        if (clearAll)
        {
            _effectSources.Remove(effect.Key);
        }
        else if (_effectSources.TryGetValue(effect.Key, out var effectSource))
        {
            if (source is not null)
            {
                effectSource.Remove(source);
            }

            if (effectSource.Count > 0)
            {
                ReconcilePull();
                return;
            }
            _effectSources.Remove(effect.Key);
        }

        ActiveEffects = ActiveEffects.Remove(effect);

        _updater.OnUnitUpdate(this, new UnitUpdate
        {
            Buffs = _buffs,
            Effects = ActiveEffects.ToInfoDictionary()
        });
    }

    public void RemoveEffects(IEnumerable<ConstEffectInfo> effects, TeamType sourceTeam, EffectSource? source, bool clearAll = false, bool targetSelf = false)
    {
        Func<ConstEffectInfo, TeamType, bool> doCheck = _everConfused
            ? (eff, _) => DoesEffectApply(eff)
            : (eff, team) => DoesConstantEffectApply(eff, team, source, targetSelf);
        var actualEffects = effects
            .Where(e => !e.HasDuration && ActiveEffects.Contains(e) && doCheck(e, sourceTeam)).ToList();

        if (actualEffects.Count == 0) return;

        if (IsDead)
        {
            return;
        }

        foreach (var effect in actualEffects.ToList())
        {
            if (clearAll)
            {
                _effectSources.Remove(effect.Key);
                continue;
            }

            if (!_effectSources.TryGetValue(effect.Key, out var effectSource)) continue;
            if (source is not null)
            {
                // Two timed heals can grant the same generic regen from the same unit.
                // Their shared source stays until the last active wrapper releases it.
                if (targetSelf && effect.Key == CatalogueHelper.GenericRegenKey &&
                    ActiveEffects.Any(parent => parent.Card.Effect is ConstEffectSelf self &&
                        self.ConstantEffects?.Contains(effect.Key) == true &&
                        (_nestedEffectSources.TryGetValue(parent.Key, out var owners)
                            ? owners.Contains(source) : SelfSource.Equals(source))))
                {
                    actualEffects.Remove(effect);
                    continue;
                }
                effectSource.Remove(source);
            }
            if (effectSource.Count > 0)
                actualEffects.Remove(effect);
            else
            {
                _effectSources.Remove(effect.Key);
            }
        }

        ActiveEffects = ActiveEffects.RemoveRange(actualEffects);
        if (actualEffects.Count == 0) ReconcilePull(); // Only the source set changed.

        _updater.OnUnitUpdate(this, new UnitUpdate
        {
            Buffs = _buffs,
            Effects = ActiveEffects.ToInfoDictionary()
        });
    }

    public void RemoveTriggerEffects()
    {
        var removedEffects = ActiveEffects.Where(e =>
                _effectSources.TryGetValue(e.Key, out var effectSources) &&
                effectSources.Any(src => src is TriggerSource))
            .ToList();

        foreach (var effect in removedEffects.ToList())
        {
            if (_effectSources.TryGetValue(effect.Key, out var effectSource))
            {
                effectSource.RemoveWhere(e => e is TriggerSource);
                if (effectSource.Count == 0)
                {
                    _effectSources.Remove(effect.Key);
                }
                else
                {
                    removedEffects.Remove(effect);
                }
            }
        }

        if (removedEffects.Count == 0) return;

        ActiveEffects = ActiveEffects.RemoveRange(removedEffects);

        _updater.OnUnitUpdate(this, new UnitUpdate
        {
            Buffs = _buffs,
            Effects = ActiveEffects.ToInfoDictionary()
        });
    }

    private void RemoveExpiredEffects()
    {
        var removedEffects = ActiveEffects.Where(effect => effect.IsExpired).ToList();
        foreach (var effect in removedEffects)
        {
            _effectSources.Remove(effect.Key);
        }

        ActiveEffects = ActiveEffects.RemoveRange(removedEffects);
        _updater.OnUnitUpdate(this, new UnitUpdate
        {
            Buffs = _buffs,
            Effects = ActiveEffects.ToInfoDictionary()
        });
    }

    public void PurgeEffects(bool positive, bool negative)
    {
        if (!positive && !negative) return;

        var purgedEffects = ActiveEffects.Where(effect =>
        {
            var eCard = effect.Card;
            var remove = false;
            if (negative)
            {
                remove = effect.TimestampEnd.HasValue && !eCard.Positive;
            }

            if (!remove && positive)
            {
                remove = effect.TimestampEnd.HasValue && eCard.Positive;
            }

            return remove;
        }).ToList();

        foreach (var effect in purgedEffects)
        {
            _effectSources.Remove(effect.Key);
        }

        ActiveEffects = ActiveEffects.RemoveRange(purgedEffects);
    }

    private void CreateIntervalUpdater(Key constKey, ConstEffect effect)
    {
        switch (effect)
        {
            case ConstEffectAura { Interval: > 0, IntervalEffects: not null } aura:
                RunInterval(aura.Interval, aura.IntervalEffects,
                    () => ActiveEffects.Exists(e => e.Key == constKey),
                    () =>
                    {
                        UnitsInAuraSinceLastUpdate.TryGetValue(aura, out var units);
                        return units ?? [];
                    },
                    (units, instEffects) =>
                    {
                        ApplyAuraInterval(constKey, aura.Interval, units, instEffects,
                            System.Diagnostics.Stopwatch.GetTimestamp());
                    });
                break;
            case ConstEffectInterval { Interval: > 0, IntervalEffects: not null } interval:
                RunInterval(interval.Interval, interval.IntervalEffects,
                    () => ActiveEffects.Exists(e => e.Key == constKey),
                    () => [this],
                    (units, instEffects) =>
                    {
                        var source = _effectSources.GetValueOrDefault(constKey)?.First() ?? GetSelfSource(CreateImpactData());
                        var impact = (source.Impact ?? CreateImpactData()).AsPeriodicEffect();
                        _updater.OnApplyInstEffect(source, units, instEffects, impact);
                    });
                break;
            case ConstEffectSelf { Interval: > 0, IntervalEffects: not null } self:
                RunInterval(self.Interval, self.IntervalEffects,
                    () => ActiveEffects.Exists(e => e.Key == constKey),
                    () => [this],
                    (units, instEffects) =>
                    {
                        var impact = CreateImpactData().AsPeriodicEffect();
                        _updater.OnApplyInstEffect(GetSelfSource(impact), units, instEffects, impact);
                    });
                break;
        }
    }

    public bool IsHealth => UnitCard?.Health != null;

    public bool IsForcefield => UnitCard?.Health is { Forcefield: not null };

    public float HealthPercentage => UnitCard?.Health?.Health != null ? _health / this.UnitMaxHealth(UnitCard.Health.Health.MaxHealth) : 1;

    public bool IsLowHealth => UnitCard?.Health?.Health != null &&
                               _health / this.UnitMaxHealth(UnitCard.Health.Health.MaxHealth) <=
                               CatalogueHelper.GlobalLogic.GuiLogic?.LowHealthVignettePercent;

    public bool IsLowAmmo => Gears.Any(g => g.Ammo.Any(a =>
        a.Pool / a.PoolSize <= CatalogueHelper.GlobalLogic.GuiLogic?.LowHealthVignettePercent));

    public bool IsInsideUnit(Vector3s blockPos) => UnitSizeHelper.IsInsideUnit(blockPos, this);

    public CardSkin? SkinCard => Databases.Catalogue.GetCard<CardSkin>(SkinKey);

    public CardAbility? AbilityCard =>
        AbilityKey.HasValue ? Databases.Catalogue.GetCard<CardAbility>(AbilityKey.Value) : null;

    public void StartRecall() => IsRecall = true;

    public void EndRecall() => IsRecall = false;

    public Key CurrentGearKey
    {
        get
        {
            var gearByIndex = GetGearByIndex(_currentGearIndex);
            return gearByIndex?.Key ?? Key.None;
        }
    }

    public GearData? CurrentGear => GetGearByIndex(_currentGearIndex);

    public GearData? GetGearByIndex(int index) => index >= 0 && index < Gears.Count ? Gears[index] : null;

    public GearData? GetGearByKey(Key gearKey) => Gears.Find((Predicate<GearData>)(i => i.Key == gearKey));

    public int GearKeyToIndex(Key gearKey)
    {
        for (var index = 0; index < Gears.Count; ++index)
        {
            if (Gears[index].Key == gearKey)
                return index;
        }

        return -1;
    }

    public void SetGear(Key gearKey)
    {
        if (gearKey == CurrentGearKey) return;
        UpdateData(new UnitUpdate
        {
            CurrentGear = gearKey
        });

        var switchEffects = ActiveEffects.GetEffectsOfType<ConstEffectOnGearSwitch>();
        var impact = CreateImpactData();
        foreach (var switchEffect in switchEffects.Select(sw => sw.Effect).OfType<InstEffect>())
        {
            _updater.OnApplyInstEffect(GetSelfSource(impact), [this], switchEffect, impact);
        }
    }

    public void UpdateMapBlocks(HashSet<Vector3s> blocks) => OverlappingMapBlocks = blocks;

    public bool ShowerStarted;
    public void StartShower(Action<Random> showerAction)
    {
        if (ShowerStarted || UnitCard?.Data is not UnitDataShower shower) return;
        ShowerStarted = true;
        RunShower(shower, showerAction);
    }

    public UnitDataPlayer? PlayerUnitData => UnitCard?.Data as UnitDataPlayer;

    public UnitDataTurret? TurretUnitData => UnitCard?.Data as UnitDataTurret;

    public UnitDataMortar? MortarUnitData => UnitCard?.Data as UnitDataMortar;

    public UnitDataLandmine? LandmineUnitData => UnitCard?.Data as UnitDataLandmine;

    public UnitDataBomb? BombUnitData => UnitCard?.Data as UnitDataBomb;

    public UnitDataPickup? PickupUnitData => UnitCard?.Data as UnitDataPickup;

    public UnitDataProjectile? ProjectileUnitData => UnitCard?.Data as UnitDataProjectile;

    public UnitDataCloud? CloudUnitData => UnitCard?.Data as UnitDataCloud;

    public UnitDataSkybeam? SkybeamUnitData => UnitCard?.Data as UnitDataSkybeam;

    public UnitDataTeslaCoil? TeslaUnitData => UnitCard?.Data as UnitDataTeslaCoil;

    public UnitDataShower? ShowerUnitData => UnitCard?.Data as UnitDataShower;

    public UnitDataDrill? DrillUnitData => UnitCard?.Data as UnitDataDrill;

    public UnitDataPiggyBank? PiggyBankData => UnitCard?.Data as UnitDataPiggyBank;

    public float PiggyBankStoredResource => PiggyBankData is { } piggy
        ? PiggyBankBalance.Calculate(TimeSinceCreated.TotalSeconds, piggy.ResourcePerInterval, piggy.GenerationInterval) : 0;

    public ulong LastMoveUpdateTime;
    private ulong _lastUpdateTime;

    private readonly UnitUpdater _updater;

    private bool IsNewUpdate(ulong updateTime)
    {
        if (_lastUpdateTime >= updateTime) return false;
        _lastUpdateTime = updateTime;
        return true;
    }

    private bool IsNewMoveUpdate(ulong updateTime) => LastMoveUpdateTime < updateTime;

    public Unit(uint id, UnitInit unitInit, UnitUpdater updater)
    {
        Id = id;
        Key = unitInit.Key;
        if (unitInit.Transform != null)
            Transform = unitInit.Transform;
        Controlled = unitInit.Controlled;
        OwnerPlayerId = unitInit.OwnerId;
        PermaOwnerPlayerId = unitInit.OwnerId;
        Team = unitInit.Team;
        PermaTeam = unitInit.Team;
        PlayerId = unitInit.PlayerId;
        DamageCredit = PlayerId is not null
            ? DamageCreditType.Hero
            : UnitCard is { DeviceType: not DeviceType.None }
                ? DamageCreditType.Block
                : DamageCreditType.None;
        if (unitInit.SkinKey.HasValue)
            SkinKey = unitInit.SkinKey.Value;
        if (unitInit.Gears != null)
            Gears = unitInit.Gears.Select((key, index) => new GearData(this, key, index)).ToList();

        _constEffects.CollectionChanged += OnEffectsChanged;

        SelfSource = new UnitSource(this);

        CreationTime = DateTimeOffset.Now;
        if (PlayerId != null)
        {
            Stats = new Dictionary<ScoreType, float>();
            DeviceStats = new Dictionary<Key, CompletedMatchDeviceStats>();
            Accolades = new Dictionary<KillAccolade, int>();
        }

        var effects = new Dictionary<Key, ulong?>();
        if (UnitCard is { } uCard)
        {
            if (uCard.InitEffects != null)
            {
                foreach (var initEffect in uCard.InitEffects)
                {
                    if (!effects.TryAdd(initEffect, Databases.Catalogue.GetCard<CardEffect>(initEffect)?.Duration is { } dur
                            ? (ulong)DateTimeOffset.Now.AddSeconds(dur).ToUnixTimeMilliseconds()
                            : null))
                    {
                        Log.Warn(LogCat.Match, $"Card {uCard.Key} has duplicate effect {initEffect} in InitEffects");
                    }
                }
            }

            if (uCard.EnabledEffects != null)
            {
                foreach (var enabledEffect in uCard.EnabledEffects)
                {
                    if (!effects.TryAdd(enabledEffect, Databases.Catalogue.GetCard<CardEffect>(enabledEffect)?.Duration is { } dur
                            ? (ulong)DateTimeOffset.Now.AddSeconds(dur).ToUnixTimeMilliseconds()
                            : null))
                    {
                        Log.Warn(LogCat.Match, $"Card {uCard.Key} has duplicate effect {enabledEffect} in EnabledEffects");
                    }
                }
            }

            if (UnitCard.Lifetime is not null)
            {
                _expirationTime = DateTimeOffset.Now.AddSeconds(UnitCard.Lifetime.Value);
            }

            switch (uCard.Data)
            {
                case UnitDataCloud unitDataCloud:
                    CloudEffect = new EffectArea(new BoundingSphere(GetMidpoint(), unitDataCloud.Range));
                    break;

                case UnitDataDamageCapture unitDataDamageCapture:
                    var midPoint = GetMidpoint();
                    var captureMidpoint = midPoint with { Y = midPoint.Y + unitDataDamageCapture.CaptureZone.Y / 2 };
                    DamageCaptureEffect = new EffectArea(new BoundingBoxEx(captureMidpoint, unitDataDamageCapture.CaptureZone));
                    break;

                case UnitDataLandmine unitDataLandmine:
                    if (unitDataLandmine.Timeout is not null)
                        _expirationTime = DateTimeOffset.Now.AddSeconds(unitDataLandmine.Timeout.Value);
                    LandmineEffect = new EffectArea(new BoundingSphere(GetMidpoint(), unitDataLandmine.TriggerRadius));
                    break;

                case UnitDataPickup { Timeout: not null } unitDataPickup:
                    _expirationTime = DateTimeOffset.Now.AddSeconds(unitDataPickup.Timeout.Value);
                    break;

                case UnitDataTeslaCoil unitDataTeslaCoil:
                    _charges = unitDataTeslaCoil.InitCharges;
                    break;
            }
        }

        InitialEffects = effects.ToImmutableDictionary();

        _updater = updater;
        _updater.OnUnitInit(this, unitInit);
    }

    public UnitInit GetInitData()
    {
        var newUnit = new UnitInit
        {
            Key = Key,
            Transform = Transform,
            Controlled = Controlled,
            OwnerId = OwnerPlayerId,
            Team = Team,
            PlayerId = PlayerId
        };

        if (SkinKey != Key.None)
        {
            newUnit.SkinKey = SkinKey;
        }

        if (Gears.Count > 0)
        {
            newUnit.Gears = Gears.Select(gear => gear.Key).ToList();
        }

        return newUnit;
    }

    public void UpdateData(UnitUpdate data, ulong? updateTime = null, bool unbuffered = false)
    {
        if (updateTime.HasValue && !IsNewUpdate(updateTime.Value)) return;

        var effectsBeforeUpdate = ActiveEffects;
        var buffsBeforeUpdate = _buffs;

        if (data.Team.HasValue)
            Team = data.Team.Value;

        if (data.Buffs != null)
        {
            _buffs = data.Buffs;
            _skipBuffSet = true;
        }

        if (data.Effects != null)
        {
            ActiveEffects = ConstEffectInfo.Convert(data.Effects);
        }

        if (data.Ammo != null)
        {
            foreach (var keyValuePair in data.Ammo)
            {
                var gearByKey = GetGearByKey(keyValuePair.Key);
                gearByKey?.ServerUpdateAmmo(keyValuePair.Value);
            }
        }

        if (data.Health.HasValue)
        {
            var oldHealth = _health;
            _health = data.Health.Value;

            if (UnitCard?.Health?.Health is not null && !IsDead)
            {
                var maxHp = this.UnitMaxHealth(UnitCard.Health.Health.MaxHealth);
                if (maxHp > 0)
                {
                    var oldHealthPercentage = oldHealth / maxHp;
                    var currHealthPercentage = _health / maxHp;
                    var impact = CreateImpactData();
                    var source = GetSelfSource(impact);
                    foreach (var effect in ActiveEffects.GetEffectsOfType<ConstEffectOnLowHealth>())
                    {
                        if (currHealthPercentage <= effect.HealthThreshold && oldHealthPercentage > effect.HealthThreshold)
                        {
                            if (effect.OnThresholdDown is { } thresholdDown)
                            {
                                _updater.OnApplyInstEffect(source, [this], thresholdDown, impact);
                            }

                            if (effect.ConstantEffects is { } constantEffects)
                            {
                                AddEffects(constantEffects.Select(k => new ConstEffectInfo(k)), Team, source);
                            }
                        }
                        else if (currHealthPercentage > effect.HealthThreshold &&
                                 oldHealthPercentage <= effect.HealthThreshold &&
                                 effect.ConstantEffects is { } constantEffects)
                        {
                            RemoveEffects(constantEffects.Select(k => new ConstEffectInfo(k)), Team, SelfSource);
                        }
                    }

                    if (currHealthPercentage >= 0.9999f)
                    {
                        TimeAtMaxHp.Start();
                    }
                    else
                    {
                        TimeAtMaxHp.Stop();
                    }

                    if (IsLowHealth)
                    {
                        TimeAtLowHp.Start();
                    }
                    else
                    {
                        TimeAtLowHp.Stop();
                    }
                }
            }
        }

        if (data.CurrentGear.HasValue && data.CurrentGear.Value != CurrentGearKey)
            DashCharge.Clear();
        if (data.CurrentGear.HasValue)
            _currentGearIndex = GearKeyToIndex(data.CurrentGear.Value);
        if (data.CapturePoints.HasValue)
            _capturePoints = data.CapturePoints.Value;
        if (data.TurretTargetId.HasValue)
            TurretTargetId = data.TurretTargetId.Value != 0U ? data.TurretTargetId.Value : null;
        if (data.Resource.HasValue)
            Resource = data.Resource.Value;

        if (data.Devices != null)
        {
            foreach (var device in data.Devices)
                Devices[device.Key] = device.Value;
        }

        if (data.Forcefield.HasValue)
            _forcefield = data.Forcefield.Value;
        if (data.Shield.HasValue)
            _shield = data.Shield.Value;
        if (data.AbilityCharges.HasValue)
            AbilityCharges = data.AbilityCharges.Value;
        if (data.AbilityChargeCooldownEnd.HasValue)
            _abilityChargeCooldownEnd = (long)data.AbilityChargeCooldownEnd.Value;
        if (data.Ability.HasValue)
            AbilityKey = data.Ability.Value;
        if (data.ProjectileInitSpeed.HasValue)
            _unitProjectileInitSpeed = data.ProjectileInitSpeed.Value;
        if (data.BombTimeoutEnd.HasValue)
            _bombTimeoutEnd = data.BombTimeoutEnd.Value != 0UL
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)data.BombTimeoutEnd.Value)
                : null;
        if (data.CloudAffectedBlocks != null)
            CloudAffectedBlocks = data.CloudAffectedBlocks;
        if (data.MovementActive.HasValue)
            _isCommonMovementActive = data.MovementActive.Value;
        if (data.DamageCapturers != null)
            _damageCapturers = data.DamageCapturers;
        if (data.PortalLink != null)
            PortalLinked = data.PortalLink;
        if (data.TeslaCharge.HasValue)
            TeslaCharge = data.TeslaCharge.Value;

        if (!effectsBeforeUpdate.SequenceEqual(ActiveEffects))
        {
            data.Effects = ActiveEffects.ToInfoDictionary();
        }

        if (buffsBeforeUpdate != _buffs)
        {
            data.Buffs ??= _buffs;
        }

        _skipBuffSet = false;

        _updater.OnUnitUpdate(this, data, unbuffered);
    }

    public UnitUpdate GetUpdateData()
    {
        var newUpdate = new UnitUpdate();
        if (Gears.Count > 0)
        {
            var gearMap = Gears.ToDictionary(gear => gear.Key);
            newUpdate.Ammo = [];
            foreach (var gear in gearMap)
            {
                var ammo = gear.Value.Ammo
                    .Select(ammo => new Ammo { Index = ammo.AmmoIndex, Mag = ammo.Mag, Pool = ammo.Pool }).ToList();
                newUpdate.Ammo.Add(gear.Key, ammo);
            }

            newUpdate.CurrentGear = GetGearByIndex(_currentGearIndex)?.Key;
        }

        if (UnitCard?.Health?.Health != null)
        {
            newUpdate.Health = _health;
            newUpdate.Shield = _shield;
        }

        if (UnitCard?.Health?.Forcefield != null)
        {
            newUpdate.Forcefield = _forcefield;
        }

        if (_capturePoints > 0)
        {
            newUpdate.CapturePoints = _capturePoints;
        }

        newUpdate.Team = Team;

        if (PiggyBankData != null)
        {
            newUpdate.Resource = PiggyBankStoredResource;
        }
        else if (Resource > 0)
        {
            newUpdate.Resource = Resource;
        }

        newUpdate.Buffs = _buffs;
        newUpdate.Effects = ActiveEffects.ToInfoDictionary();

        if (UnitCard?.Data is UnitDataPlayer)
        {
            newUpdate.Devices = Devices;
            newUpdate.Ability = AbilityKey;
            newUpdate.AbilityCharges = AbilityCharges;
            newUpdate.AbilityChargeCooldownEnd = (ulong)_abilityChargeCooldownEnd;
            newUpdate.MovementActive = _isCommonMovementActive;
        }

        // Joiners never receive the one-shot UnitCommonLand broadcast, and the player-only movement state above left a
        // landed supply drop without one: their client kept its sky beam until the Blockbuster broke. Landed units read
        // as not moving, which retires the beam, parachute and fall audio without replaying the impact.
        if (UnitCard?.Data is not UnitDataPlayer && UnitCard?.Movement is not (null or UnitMovementStatic) && !IsFirstLand)
            newUpdate.MovementActive = false;

        if (UnitCard?.Data is UnitDataTurret)
        {
            newUpdate.TurretTargetId = TurretTargetId;
        }

        if (UnitCard?.Data is UnitDataProjectile)
        {
            newUpdate.ProjectileInitSpeed = _unitProjectileInitSpeed;
        }

        if (UnitCard?.Data is UnitDataBomb)
        {
            newUpdate.BombTimeoutEnd = (ulong?)_bombTimeoutEnd?.ToUnixTimeMilliseconds();
        }
        else if (BlockbusterBreakDeadline is { } breakDeadline)
        {
            // Reuse the existing absolute unit-countdown wire field for timed
            // supply crates. This snapshot also reaches late joiners; no local
            // timer or packet-layout change is needed. Pickups are excluded.
            newUpdate.BombTimeoutEnd = breakDeadline;
        }

        if (UnitCard?.Data is UnitDataPortal)
        {
            newUpdate.PortalLink = PortalLinked;
        }

        if (UnitCard?.Data is UnitDataTeslaCoil)
        {
            newUpdate.TeslaCharge = TeslaCharge;
        }

        if (UnitCard?.Data is UnitDataDamageCapture)
        {
            newUpdate.DamageCapturers = _damageCapturers;
        }

        return newUpdate;
    }

    public bool UnitMove(ZoneTransform transform, ulong moveTime)
    {
        if (!IsNewMoveUpdate(moveTime) || IsDead) return true;

        var wasSprinting = Transform.IsSprint;

        var oldPosition = Transform.Position;
        LastMoveUpdateTime = moveTime;
        Transform = transform;
        foreach (var aura in AuraEffects)
        {
            AuraEffects[aura.Key] = aura.Value.GetShapeAtNewPosition(GetMidpoint());
        }

        foreach (var nearby in NearbyBlockEffects)
        {
            NearbyBlockEffects[nearby.Key] = nearby.Value.GetShapeAtNewPosition(GetMidpoint());
        }

        CloudEffect?.AreaMoved(GetMidpoint(transform.Position));
        DamageCaptureEffect?.AreaMoved(GetMidpoint(transform.Position));
        LandmineEffect?.AreaMoved(GetMidpoint(transform.Position));

        if (!wasSprinting && transform.IsSprint)
        {
            var impact = CreateImpactData();
            foreach (var sprintEffect in ActiveEffects.GetEffectsOfType<ConstEffectOnSprint>())
            {
                if (sprintEffect.ConstantEffects is { } constantEffects)
                {
                    AddEffects(constantEffects.Select(k => new ConstEffectInfo(k)), Team, GetSelfSource(impact));
                }
            }
        }
        else if (wasSprinting && !transform.IsSprint)
        {
            foreach (var sprintEffect in ActiveEffects.GetEffectsOfType<ConstEffectOnSprint>())
            {
                if (sprintEffect.ConstantEffects is { } constantEffects)
                {
                    RemoveEffects(constantEffects.Select(k => new ConstEffectInfo(k)), Team, SelfSource);
                }
            }
        }

        if (PlayerId is not null)
        {
            MoveStatsUpdate(transform, oldPosition);
        }

        _updater.OnUnitMove(this, moveTime, transform, oldPosition);
        return true;
    }

    public void ReloadAmmo(bool allGear, float percentage)
    {
        if (allGear)
        {
            var ammoDict = new Dictionary<Key, List<Ammo>>();
            foreach (var gear in Gears)
            {
                var updatedAmmo = new List<Ammo>();
                foreach (var tool in gear.Tools.Where(tool => tool.IsPossibleToReload()))
                {
                    if (tool.GetAmmoData() is not { } ammoData) continue;
                    var newPartialAmmo = ammoData.ReloadPartialAmmo(percentage * ammoData.MagSize);
                    if (newPartialAmmo is not null)
                        updatedAmmo.Add(newPartialAmmo);
                }

                if (updatedAmmo.Count > 0)
                {
                    ammoDict.Add(gear.Key, updatedAmmo);
                }
            }

            if (ammoDict.Count > 0)
            {
                // Instant reload effects can be produced by the shot that scored a kill.
                // Keep their refill on the buffered zone stream so it cannot arrive before,
                // and then be overwritten by, that shot's buffered ammo-consumption update.
                UpdateData(new UnitUpdate { Ammo = ammoDict });
            }
        }
        else
        {
            if (CurrentGear?.Tools is null) return;
            var updatedAmmo = new List<Ammo>();
            foreach (var tool in CurrentGear.Tools.Where(tool => tool.IsPossibleToReload()))
            {
                if (tool.GetAmmoData() is not { } ammoData) continue;
                var newPartialAmmo = ammoData.ReloadPartialAmmo(percentage * ammoData.MagSize);
                if (newPartialAmmo is not null)
                    updatedAmmo.Add(newPartialAmmo);
            }

            if (updatedAmmo.Count > 0)
            {
                UpdateData(new UnitUpdate
                {
                    Ammo = new Dictionary<Key, List<Ammo>> { { CurrentGear.Key, updatedAmmo } }
                });
            }
        }
    }

    public void ReloadAmmo()
    {
        var updatedAmmo = new List<Ammo>();
        if (CurrentGear?.Tools is null) return;
        foreach (var tool in CurrentGear.Tools.Where(tool => tool.IsPossibleToReload()))
        {
            if (tool.GetAmmoData() is not { } ammoData) continue;
            switch (CurrentGear.Card.Reload)
            {
                case ReloadPartial reloadPartial:
                    var newPartialAmmo = ammoData.ReloadPartialAmmo(reloadPartial.ReloadRate);
                    if (newPartialAmmo is not null)
                        updatedAmmo.Add(newPartialAmmo);
                    break;
                default:
                    var newAmmo = ammoData.ReloadAmmo();
                    if (newAmmo is not null)
                        updatedAmmo.Add(newAmmo);
                    break;
            }
        }

        if (updatedAmmo.Count > 0)
        {
            // The client refills its magazine only from this update and re-arms auto-reload as
            // soon as the Reload RPC is accepted, so it must not wait for the next buffered tick.
            UpdateData(new UnitUpdate
            {
                Ammo = new Dictionary<Key, List<Ammo>> { { CurrentGear.Key, updatedAmmo } }
            }, null, true);
        }
    }

    public void CleanUpExpired()
    {
        RemoveExpiredEffects();
        foreach (var assister in RecentDamagers.Where(assister => assister.Value < DateTimeOffset.Now))
        {
            RecentDamagers.Remove(assister.Key);
            RecentDamageTaken.Remove(assister.Key);
        }

        if (_rechargeForcefieldTime is not null && UnitCard?.Health?.Forcefield is { } forcefield &&
            DateTimeOffset.Now > _rechargeForcefieldTime)
        {
            AddForcefield(forcefield.RechargeRate);
            if (this.UnitMaxForcefield(forcefield.MaxAmount) <= _forcefield)
            {
                _rechargeForcefieldTime = null;
            }
            else
            {
                _rechargeForcefieldTime = DateTimeOffset.Now.AddSeconds(forcefield.HitRechargeDelay);
            }
        }

        if (IsExpired || IsFuseExpired)
        {
            var impact = CreateBlankImpactData();
            Killed(impact);
        }

        if (SpawnProtectionTime is not null && !HasSpawnProtection)
        {
            SpawnProtectionTime = null;
        }
    }

    /// <summary>
    /// Ability cooldown reduction applies to a cooldown that is already running, not only to the
    /// next one. Gaining reduction cuts the remaining time by the ratio of the new multiplier to the
    /// one the cooldown was last scaled with; losing it leaves the remainder alone, so a brief buff
    /// acts as a one-shot cut (a kill perk) and a lasting one as a rate.
    /// </summary>
    private void RescaleAbilityCooldown()
    {
        var multiplier = this.AbilityCooldownMultiplier();
        if (multiplier == _abilityCooldownMultiplier) return;
        var previous = _abilityCooldownMultiplier;
        _abilityCooldownMultiplier = multiplier;
        if (multiplier > previous) return;
        ScaleRemainingAbilityCooldown(previous <= 0f ? 0f : multiplier / previous);
    }

    internal static readonly Key RapidResetKey = new("effect_perk_rapid_reset_pos");

    internal void ApplyRapidReset()
    {
        // Death clears active effects. Only then fall back to the equipped loadout.
        bool equipped = IsDead
            ? InitialEffects?.ContainsKey(RapidResetKey) == true
            : ActiveEffects.Any(effect => effect.Key == RapidResetKey && !effect.IsExpired);
        if (!equipped ||
            RapidResetKey.GetCard<CardEffect>()?.Effect is not ConstEffectOnKill { Effect: InstEffectBunch { Constant: { } keys } })
            return;

        foreach (var key in keys)
            if (key.GetCard<CardEffect>()?.Effect is ConstEffectBuff { Buffs: { } buffs } &&
                buffs.TryGetValue(BuffType.AbilityCooldownReduction, out float reduction) && reduction > 0f)
                ScaleRemainingAbilityCooldown(1f - Math.Clamp(reduction, 0f, 1f));
    }

    private void ScaleRemainingAbilityCooldown(float multiplier)
    {
        if (TimeTillNextAbilityCharge is not { } end || AbilityCard?.Charges is null) return;

        var now = DateTimeOffset.Now;
        var remaining = end - now;
        if (remaining <= TimeSpan.Zero) return;

        TimeTillNextAbilityCharge = now + remaining * multiplier;
        UpdateData(new UnitUpdate
        {
            AbilityChargeCooldownEnd = (ulong)TimeTillNextAbilityCharge.Value.ToUnixTimeMilliseconds()
        });
    }

    private Dictionary<BuffType, float> ExtractBuffs(IEnumerable<Key> effects)
    {
        var keys = effects.ToList();
        if (keys.Contains(CatalogueHelper.KillThrillRegenKey) && HasPickupOrStationRegen(keys))
            keys.Remove(CatalogueHelper.KillThrillRegenKey);

        var buffResult = new Dictionary<BuffType, float>();
        // Healing reductions other units inflict (Heal Bane, Bloody Bleeding) do not stack with each
        // other: the strongest one applies. The unit's own perk penalties still add on top of it.
        var strongestInflictedHealCut = 0f;
        foreach (var card in keys.Select(effect => Databases.Catalogue.GetCard<CardEffect>(effect)))
        {
            if (card?.Effect is not ConstEffectBuff { Buffs: not null } effectBuff) continue;
            foreach (var buff in effectBuff.Buffs)
            {
                // This marker belongs to the authorized mode, never to a catalogue effect.
                if (buff.Key is BuffType.AdminHideNameplate or BuffType.AdminStormEpochHigh or BuffType.AdminStormEpochLow or BuffType.AdminInvisible) continue;
                // Fast Restock gains are evaluated with their source, not as global gain buffs.
                if (card.Id == StationHealing.FastRestockEffect &&
                    buff.Key is BuffType.HealthGain or BuffType.AmmoGain) continue;
                if (buff.Key == BuffType.HealthGain && buff.Value < 0 && InitialEffects?.ContainsKey(card.Key) != true)
                {
                    strongestInflictedHealCut = MathF.Min(strongestInflictedHealCut, buff.Value);
                    continue;
                }
                if (buffResult.TryGetValue(buff.Key, out var value))
                {
                    buffResult[buff.Key] = this.CombineBuffs(value, buff.Value, buff.Key, card.Key);
                }
                else
                {
                    buffResult.Add(buff.Key, buff.Value);
                }
            }
        }
        if (strongestInflictedHealCut < 0)
            buffResult[BuffType.HealthGain] = buffResult.TryGetValue(BuffType.HealthGain, out var healthGain)
                ? MathF.Max(healthGain + strongestInflictedHealCut, -1)
                : MathF.Max(strongestInflictedHealCut, -1);

        if (_debugDummyMaxHealth is { } dummyHealth) buffResult[BuffType.HealthCap] = dummyHealth - 1;
        if (AdminFunnyMode)
        {
            buffResult[BuffType.AdminHideNameplate] = 1;
            if(AdminInvisible)buffResult[BuffType.AdminInvisible]=1;
            // Two exact float integers retain millisecond precision on the existing wire format.
            buffResult[BuffType.AdminStormEpochHigh] = _adminStormEpochMs / 1048576L;
            buffResult[BuffType.AdminStormEpochLow] = _adminStormEpochMs % 1048576L;
        }
        if (AdminFunnyMode && UnitCard?.Health?.Health is {} health)
            buffResult[BuffType.HealthCap] = 2000f / health.MaxHealth - 1;
        return buffResult;
    }

    private bool HasPickupOrStationRegen(List<Key> effects) =>
        effects.Contains(CatalogueHelper.PickupRegenKey) ||
        effects.Contains(CatalogueHelper.GenericRegenKey) &&
        _effectSources.TryGetValue(CatalogueHelper.GenericRegenKey, out var sources) &&
        sources.Any(source => source is UnitSource { Unit.UnitCard.Labels: { } labels } &&
                              labels.Contains(UnitLabel.HealthSupply));

    private void OnEffectsChanged(in NotifyCollectionChangedEventArgs<ImmutableList<ConstEffectInfo>> e)
    {
        // ActiveEffects replaces the one immutable list stored at _constEffects[0]. A range/reset
        // notification would violate that invariant and cannot be processed through NewItem/OldItem.
        if (!e.IsSingleItem)
        {
            Log.Error(LogCat.Match,
                $"Unexpected effect collection notification: unit={Id}, key={Key}, action={e.Action}");
            return;
        }

        var addedItems = e.NewItem.Except(e.OldItem);
        var removedItems = e.OldItem.Except(e.NewItem);
        var removed = removedItems.Select(info => (info.Key.GetCard<CardEffect>(), info)).ToList();
        var added = addedItems.Select(info => (info.Key.GetCard<CardEffect>(), info)).ToList();
        if (added.Count == 0 && removed.Count == 0) return;
        if (_regenIndicators != null)
            foreach (var entry in removed) _regenIndicators.Remove(entry.info.Key);

        // A pickup's regen wrapper is not a buff itself, but it switches off Kira's kill-thrill regen.
        var buffEffectsChanged = removed.Exists(eff => eff.Item1?.Effect is ConstEffectBuff) ||
                                 added.Exists(eff => eff.Item1?.Effect is ConstEffectBuff) ||
                                 removed.Exists(eff => eff.info.Key == CatalogueHelper.PickupRegenKey) ||
                                 added.Exists(eff => eff.info.Key == CatalogueHelper.PickupRegenKey);
        if (buffEffectsChanged)
        {
            // UpdateData may supply the authoritative Buffs map together with Effects. In that
            // case keep the supplied map, but still run lifecycle transitions below.
            if (!_skipBuffSet)
            {
                _buffs = ExtractBuffs(e.NewItem.Select(info => info.Key).Distinct());
            }

            RescaleAbilityCooldown();

            if (UnitCard?.IsObjective is true && !_updater.DoesObjBuffApply(Team, UnitCard?.Labels ?? []))
            {
                ActiveEffects = ActiveEffects.RemoveAll(e => CatalogueHelper.ObjectiveShieldKeys.Contains(e.Key));
            }

            if (IsBuff(BuffType.Disabled) && !_wasDisabled)
            {
                // Set the transition state before callbacks: OnDisabled can remove enabled
                // effects, which synchronously raises another effect-change notification.
                _wasDisabled = true;
                OnDisabled();
            }
            else if (_wasDisabled && !IsBuff(BuffType.Disabled))
            {
                // OnReEnabled can add enabled effects and re-enter this handler as well.
                _wasDisabled = false;
                OnReEnabled();
            }

            if (IsBuff(BuffType.Disarm) && !_wasDisarmed)
            {
                _wasDisarmed = true;
                _updater.OnDisarmed(this);
            }
            else if (!IsBuff(BuffType.Disarm) && _wasDisarmed)
            {
                _wasDisarmed = false;
            }

            if (PlayerId is not null)
            {
                if (IsBuff(BuffType.VisionMark))
                {
                    TimeSpotted.Start();
                    ReportScoreSpots(false);
                }
                else
                {
                    TimeSpotted.Stop();
                }

                if (IsBuff(BuffType.Confusion) || IsBuff(BuffType.Disarm) || IsBuff(BuffType.Disabled) ||
                    IsBuff(BuffType.Sway) || IsBuff(BuffType.Root))
                {
                    TimeControlled.Start();
                }
                else
                {
                    TimeControlled.Stop();
                }
            }

            switch (_wasConfused)
            {
                case false when IsBuff(BuffType.Confusion):
                    var confuser = ActiveEffects.FindAll(e =>
                    {
                        var eCard = e.Card;
                        return eCard.Effect is ConstEffectBuff { Buffs: not null } eff &&
                               eff.Buffs.ContainsKey(BuffType.Confusion);
                    }).Select(e => _effectSources.GetValueOrDefault(e.Key)?
                        .First(s => s is UnitSource
                        {
                            Unit.OwnerPlayerId: not null
                        })).OfType<UnitSource>().FirstOrDefault();

                    if (confuser is not null)
                    {
                        OnConfused(confuser.Unit);
                    }
                    break;

                case true when IsBuff(BuffType.Confusion):
                    var confuseEffects = ActiveEffects.FindAll(e =>
                    {
                        var eCard = e.Card;
                        return eCard.Effect is ConstEffectBuff { Buffs: not null } eff &&
                               eff.Buffs.ContainsKey(BuffType.Confusion);
                    });

                    if (confuseEffects.Select(e => _effectSources.GetValueOrDefault(e.Key)?
                            .All(s => s is UnitSource unitSource && unitSource.Unit.OwnerPlayerId == OwnerPlayerId))
                        .Any(b => b is true))
                    {
                        var newConfuser = confuseEffects.Select(e => _effectSources.GetValueOrDefault(e.Key)?
                            .First(s => s is UnitSource
                            {
                                Unit.OwnerPlayerId: not null
                            })).OfType<UnitSource>().FirstOrDefault();

                        if (newConfuser is not null)
                        {
                            OnConfused(newConfuser.Unit);
                        }
                        else
                        {
                            OnUnconfused();
                        }
                    }
                    break;

                case true when !IsBuff(BuffType.Confusion):
                    OnUnconfused();
                    break;
            }
        }

        var center = GetMidpoint();
        foreach (var (effect, info) in removed)
        {
            switch (effect?.Effect)
            {
                case ConstEffectAura aura:
                    AuraEffects.Remove(aura);
                    UnitsInAuraSinceLastUpdate.Remove(aura, out var affectedUnits);
                    if (affectedUnits != null)
                    {
                        var constEffects = aura.ConstantEffects?.Select(k => new ConstEffectInfo(k, null)).ToList() ??
                                           [];
                        foreach (var affectedUnit in affectedUnits)
                        {
                            affectedUnit.RemoveEffects(constEffects, Team, SelfSource);
                        }
                    }
                    break;
                case ConstEffectOnMatchContext matchContext:
                    MatchContextEffects.Remove(matchContext);
                    break;
                case ConstEffectOnNearbyBlock nearby:
                    NearbyBlockEffects.Remove(nearby);
                    if (nearby.Effects is { Count: > 0 } blockEffects)
                        RemoveEffects(blockEffects.Select(k => new ConstEffectInfo(k, null)), Team, null,
                            true);
                    break;
                case ConstEffectSelf constEffectSelf:
                    if (constEffectSelf.ConstantEffects is { Count: > 0 } effects)
                    {
                        var sources = _nestedEffectSources.GetValueOrDefault(info.Key);
                        if (sources is { Count: > 0 })
                        {
                            foreach (var source in sources)
                            {
                                RemoveEffects(effects.Select(k => new ConstEffectInfo(k, null)), Team, source, targetSelf: true);
                            }
                        }
                        else
                        {
                            RemoveEffects(effects.Select(k => new ConstEffectInfo(k, null)), Team, SelfSource, targetSelf: true);
                        }

                        _nestedEffectSources.Remove(info.Key);
                    }
                    break;
                case ConstEffectTeam:
                    _updater.OnTeamEffectRemoved(this, info);
                    break;
            }
        }

        foreach (var (effect, info) in added)
        {
            switch (effect?.Effect)
            {
                case ConstEffectAura { InnerRadius: not null } aura
                    when !(Math.Abs(aura.InnerRadius.Value - aura.OuterRadius) < 0.0001):
                    AuraEffects.Add(aura, new BoundingEllipsoid(center, aura.OuterRadius, aura.InnerRadius.Value));
                    CreateIntervalUpdater(info.Key, aura);
                    break;
                case ConstEffectAura aura:
                    AuraEffects.Add(aura, new BoundingSphere(center, aura.OuterRadius));
                    CreateIntervalUpdater(info.Key, aura);
                    break;
                case ConstEffectInterval constEffectInterval:
                    CreateIntervalUpdater(info.Key, constEffectInterval);
                    break;
                case ConstEffectOnMatchContext matchContext:
                    MatchContextEffects.Add(matchContext);
                    break;
                case ConstEffectOnNearbyBlock nearby:
                    NearbyBlockEffects.Add(nearby, new BoundingSphere(center, nearby.Radius));
                    break;
                case ConstEffectSelf constEffectSelf:
                    CreateIntervalUpdater(info.Key, constEffectSelf);
                    if (constEffectSelf.ConstantEffects is { Count: > 0 } effects)
                    {
                        var sources = _effectSources.GetValueOrDefault(info.Key);
                        if (sources is { Count: > 0 })
                        {
                            _nestedEffectSources[info.Key] = new HashSet<EffectSource>(sources);
                            foreach (var source in sources)
                            {
                                AddEffects(effects.Select(k => new ConstEffectInfo(k)), Team, source, targetSelf: true);
                            }
                        }
                        else
                        {
                            AddEffects(effects.Select(k => new ConstEffectInfo(k)), Team, SelfSource, targetSelf: true);
                        }
                    }
                    break;
                case ConstEffectTeam:
                    _updater.OnTeamEffectAdded(this, info);
                    break;
            }
        }
        ReconcilePull();
    }
}
