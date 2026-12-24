using System.Numerics;
using System.Globalization;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.Bots;
using BNLReloadedServer.Logging;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.Service;

namespace BNLReloadedServer.ServerTypes;

public partial class GameZone
{
    private const ulong StaleRequestTimeout = 3000;

    internal static ulong GetChannelIntervalTicks(float interval, float secondsPerTick) =>
        Math.Max((ulong)MathF.Round(interval / secondsPerTick), 1UL);

    internal static ulong GetNextChannelPulseTick(ulong currentTick, ulong intervalTicks) =>
        currentTick + intervalTicks;

    internal static bool IsChannelPulseDue(ulong currentTick, ulong nextPulseTick) =>
        currentTick >= nextPulseTick;

    public void ReceivedMoveRequest(uint unitId, ulong time, ZoneTransform transform)
    {
        if (!_units.TryGetValue(unitId, out var unit))
        {
            return;
        }

        if (unit.AdminFunnyHeld || unit.IsTestDummy) return;
        unit.LastMoveTime = DateTimeOffset.Now;
        unit.WasAfkWarned = false;
        if (HoldTimeAssaultPrestart(unit, time, transform)) return;
        if ((MapBinary.ContainsBlock((Vector3s)transform.Position) &&
             !MapBinary[(Vector3s)transform.Position].IsPassable) || !unit.UnitMove(transform, time))
        {
            _serviceZone.SendUnitMoveFail(unitId, unit.LastMoveUpdateTime);
        }
    }

    private bool HoldTimeAssaultPrestart(Unit unit, ulong time, ZoneTransform requested)
    {
        if (unit.PlayerId == null || _zoneData.MatchCard.Data?.Type != BaseTypes.MatchType.TimeTrial)
            return false;
        var phase = _zoneData.Phase;
        bool locked = phase.PhaseType is ZonePhaseType.TutorialInit or ZonePhaseType.Waiting or ZonePhaseType.Build;
        // A movement packet sampled during countdown can arrive after GO. It must
        // not become the first accepted position of the timed run.
        bool sampledBeforeGo = phase.PhaseType == ZonePhaseType.Assault &&
                               time < (ulong)Math.Max(phase.StartTime, 0);
        if (!locked && !sampledBeforeGo) return false;

        if (locked && time > unit.LastMoveUpdateTime)
        {
            unit.Transform = new ZoneTransform
            {
                Position = unit.Transform.Position,
                Rotation = requested.Rotation,
                LocalVelocity = Vector3s.Zero
            };
            unit.LastMoveUpdateTime = time;
            // Do not run UnitMoved: no terrain/trap/pickup checks may be caused
            // by a rejected countdown move. Aim-only heartbeats still replicate.
            _unbufferedZone.SendUnitMove(unit.Id, time, unit.Transform);
        }
        if (sampledBeforeGo || requested.Position != unit.Transform.Position ||
            requested.LocalVelocity != Vector3s.Zero || requested.IsSprint || requested.IsJump ||
            requested.IsCrouch || requested.IsDash || requested.IsWallClimb || requested.IsGroundSlam)
        {
            // Deliver immediately even before the simulation/buffer loop starts.
            // The native maneuver corrects existing clients without a new packet.
            _unbufferedZone.SendUnitManeuver(unit.Id, new ManeuverTeleport { Position = unit.Transform.Position });
        }
        return true;
    }

    public void ReceivedBuildRequest(ushort rpcId, uint playerId, BuildInfo buildInfo, IServiceZone builderService)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.IsBuff(BuffType.Disarm) ||
            !player.Devices.Values.Select(d => d.DeviceKey).Contains(buildInfo.DeviceKey) ||
            _gameInitiator is WaitingArenaInitiator arena &&
            (arena.IsInSpawnNoBuildZone(buildInfo.BuildInsidePosition) ||
             arena.IsInSpawnNoBuildZone(buildInfo.BuildOutsidePosition)))
        {
            builderService.SendStartBuild(rpcId, false);
            return;
        }

        if (player.IsRecall)
        {
            player.EndRecall();
            _serviceZone.SendDoCancelRecall(playerUnitId);
        }

        if (player.HasSpawnProtection && _zoneData.MatchCard.RespawnLogic?.BreakProtectionOnAction is true)
        {
            player.SpawnProtectionTime = null;
        }

        player.CurrentBuildInfo = buildInfo;
        builderService.SendStartBuild(rpcId, true);
        _unbufferedZone.SendDoStartBuild(playerUnitId, buildInfo);

        var devCard = Databases.Catalogue.GetCard<CardDevice>(buildInfo.DeviceKey);
        var itemCard = devCard?.DeviceKeyAtLevel((byte)player.DeviceLevels[devCard.GroupKey]);
        var activateEffects = false;
        if (itemCard is not null)
        {
            activateEffects = Databases.Catalogue.GetCard(itemCard.Value) switch
            {
                CardBlock cardBlock => cardBlock.BuildTime > 0,
                CardUnit cardUnit => cardUnit.BuildTime > 0,
                _ => activateEffects
            };
        }

        if (!activateEffects) return;
        var buildEffects = player.ActiveEffects.GetEffectsOfType<ConstEffectOnBuilding>();
        var impact = player.CreateImpactData();
        foreach (var buildEffect in buildEffects)
        {
            if (buildEffect.ConstantEffects is { } constantEffects)
            {
                player.AddEffects(constantEffects.Select(k => new ConstEffectInfo(k)), player.Team, player.GetSelfSource(impact));
            }
        }
    }

    public void ReceivedCancelBuildRequest(uint playerId)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            return;
        }

        player.CurrentBuildInfo = null;
        _unbufferedZone.SendDoCancelBuild(playerUnitId);

        var buildEffects = player.ActiveEffects.GetEffectsOfType<ConstEffectOnBuilding>();
        foreach (var buildEffect in buildEffects)
        {
            if (buildEffect.ConstantEffects is { } constantEffects)
            {
                player.RemoveEffects(constantEffects.Select(k => new ConstEffectInfo(k)), player.Team, player.GetSelfSource());
            }
        }
    }

    public void ReceivedEventBroadcast(uint playerId, ZoneEvent zoneEvent)
    {
        if (zoneEvent is ZoneEventTurretFire fire && ServerControlsDevice(fire.TurretId)) return;
        if (zoneEvent is ZoneEventUnitCommonLand land && ServerControlsDevice(land.UnitId)) return;
        if (zoneEvent is ZoneEventForceFall forceFall &&
            _playerIdToUnitId.TryGetValue(playerId, out var forceFallUnitId) &&
            forceFall.UnitId == forceFallUnitId)
        {
            _forceFallEntitlements.Begin(playerId, forceFallUnitId);
        }

        if (zoneEvent is ZoneEventDoubleJump doubleJump &&
            _playerIdToUnitId.TryGetValue(playerId, out var controlledUnitId) &&
            doubleJump.UnitId == controlledUnitId)
        {
            _groundSlamEntitlements.Cancel(playerId);
            _forceFallEntitlements.Cancel(playerId, controlledUnitId);
        }

        if (zoneEvent is ZoneEventUnitCommonLand commonLand && _units.TryGetValue(commonLand.UnitId, out var unit) && unit.Controlled)
        {
            if (!unit.IsFirstLand)
            {
                return;
            }

            unit.IsFirstLand = false;
        }

        _serviceZone.SendBroadcastZoneEvent(zoneEvent);
    }

    public void ReceivedSwitchGearRequest(ushort rpcId, uint playerId, Key gearKey, IServiceZone switcherService)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            return;
        }

        var gear = player.GetGearByKey(gearKey);
        if (gear is null || gear.IsOutOfAmmo())
        {
            switcherService.SendSwitchGear(rpcId, false);
            return;
        }

        if (player.HasSpawnProtection && _zoneData.MatchCard.RespawnLogic?.BreakProtectionOnAction is true)
        {
            player.SpawnProtectionTime = null;
        }

        switcherService.SendSwitchGear(rpcId, true);

        if (player.CurrentGear?.Card.EquipEffects is { Count: > 0 } effects1)
        {
            player.RemoveEffects(effects1.Select(e => new ConstEffectInfo(e, null)), player.Team, player.GetSelfSource());
        }

        if (gear.Card.EquipEffects is { Count: > 0 } effects2)
        {
            var impact = player.CreateImpactData();
            player.AddEffects(effects2.Select(e => new ConstEffectInfo(e)), player.Team, player.GetSelfSource(impact));
        }

        player.SetGear(gearKey);
    }

    public void ReceivedStartReloadRequest(ushort rpcId, uint playerId, IServiceZone reloaderService)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            return;
        }

        if (!player.CurrentGear?.IsPossibleToReload() ?? true)
        {
            reloaderService.SendStartReload(rpcId, false);
            return;
        }

        if (player.HasSpawnProtection && _zoneData.MatchCard.RespawnLogic?.BreakProtectionOnAction is true)
        {
            player.SpawnProtectionTime = null;
        }

        reloaderService.SendStartReload(rpcId, true);
        _unbufferedZone.SendDoStartReload(playerUnitId);

        var reloadEffects = player.ActiveEffects.GetEffectsOfType<ConstEffectOnReload>();
        var impact = player.CreateImpactData();
        var source = player.GetSelfSource(impact);
        foreach (var reloadEffect in reloadEffects)
        {
            if (reloadEffect.ReloadStartEffect is { } startEffect)
            {
                ApplyInstEffect(source, [player], startEffect, impact);
            }

            if (reloadEffect.ConstantEffects is { } constantEffects)
            {
                player.AddEffects(constantEffects.Select(k => new ConstEffectInfo(k)), player.Team, source);
            }
        }
    }

    public void ReceivedReloadRequest(ushort rpcId, uint playerId, IServiceZone reloaderService)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            return;
        }

        if (!player.CurrentGear?.IsPossibleToReload() ?? true)
        {
            // We may have desynced ammo, so update it accordingly
            if (player.CurrentGear is not null)
            {
                player.UpdateData(new UnitUpdate
                {
                    Ammo = new Dictionary<Key, List<Ammo>>
                    {
                        {
                            player.CurrentGear.Key,
                            player.CurrentGear.Ammo
                                .Select(ammo => new Ammo { Index = ammo.AmmoIndex, Mag = ammo.Mag, Pool = ammo.Pool }).ToList()
                        }
                    }
                });
            }
            reloaderService.SendReload(rpcId, false);
            _unbufferedZone.SendDoCancelReload(playerUnitId);
        }
        else
        {
            player.ReloadAmmo();
            // The client completes the reload action as soon as it receives this RPC and may immediately
            // run a queued action. Publish the authoritative magazine first so that action cannot observe
            // the pre-reload empty magazine and schedule a second automatic reload.
            reloaderService.SendReload(rpcId, true);
        }

        var reloadEffects = player.ActiveEffects.GetEffectsOfType<ConstEffectOnReload>();
        foreach (var reloadEffect in reloadEffects)
        {
            var impact = player.CreateImpactData();
            var playerSource = player.GetSelfSource(impact);
            if (reloadEffect.ReloadEndEffect is { } endEffect)
            {
                ApplyInstEffect(playerSource, [player], endEffect, impact);
            }

            if (reloadEffect.ConstantEffects is { } constantEffects)
            {
                player.RemoveEffects(constantEffects.Select(k => new ConstEffectInfo(k)), player.Team, player.GetSelfSource());
            }
        }
    }

    public void ReceivedReloadEndRequest(uint playerId)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId))
        {
            return;
        }

        _unbufferedZone.SendDoEndReload(playerUnitId);
    }

    public void ReceivedReloadCancelRequest(uint playerId)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            return;
        }

        _unbufferedZone.SendDoCancelReload(playerUnitId);
        foreach (var reloadEffect in player.ActiveEffects.GetEffectsOfType<ConstEffectOnReload>())
        {
            var impact = player.CreateImpactData();
            var playerSource = player.GetSelfSource(impact);
            if (reloadEffect.ReloadEndEffect is { } endEffect)
            {
                ApplyInstEffect(playerSource, [player], endEffect, impact);
            }

            if (reloadEffect.ConstantEffects is { } constantEffects)
            {
                player.RemoveEffects(constantEffects.Select(k => new ConstEffectInfo(k)), player.Team, player.GetSelfSource());
            }
        }
    }

    private readonly Dictionary<ulong, Vector3> _projectileBoundaryPositions = new();

    private HitData ConstrainShotHit(Vector3 from, HitData hit)
    {
        if (!MapBinary.TraceShotBoundary(from, hit.InsidePoint, out var point, out var normal)) return hit;
        return new HitData
        {
            InsidePoint = point - normal * .01f, Normal = (Vector3s)normal,
            OutsideShift = normal.X < 0 ? BlockShift.Left : normal.X > 0 ? BlockShift.Right :
                normal.Y < 0 ? BlockShift.Bottom : normal.Y > 0 ? BlockShift.Top :
                normal.Z < 0 ? BlockShift.Back : BlockShift.Front,
            Direction = hit.Direction, TargetId = null, Crit = false
        };
    }

    public void ReceivedProjCreateRequest(ulong shotId, ProjectileInfo projectileInfo, Guid? creatingSession)
    {
        _keepShotAlive.Add(shotId);
        if (projectileInfo.Transform is { } transform)
            _projectileBoundaryPositions[shotId] = transform.Position;

        if (projectileInfo.ProjectileKey.GetCard<CardProjectile>() is
            { Behaviour: ProjectileBehaviourGrenade { CollisionMask.Ground: true } })
        {
            _checkForWater.Add(shotId);
        }

        _unbufferedZone.SendCreateProjectile(shotId, projectileInfo, creatingSession);
    }

    public void ReceivedProjMoveRequest(ulong shotId, ulong time, ZoneTransform zoneTransform)
    {
        if (_projectileBoundaryPositions.TryGetValue(shotId, out var previous))
        {
            var movementHit = new HitData { InsidePoint = zoneTransform.Position };
            var constrained = ConstrainShotHit(previous, movementHit);
            if (!ReferenceEquals(constrained, movementHit))
            {
                ReceivedHit(time, new Dictionary<ulong, HitData> { [shotId] = constrained });
                ReceivedProjDropRequest(shotId);
                return;
            }
            _projectileBoundaryPositions[shotId] = zoneTransform.Position;
        }
        if (_checkForWater.Contains(shotId) && zoneTransform.Position.Y < _zoneData.PlanePosition)
        {
            ReceivedHit(time, new Dictionary<ulong, HitData>
            {
                {
                    shotId, new HitData
                    {
                        InsidePoint = zoneTransform.Position,
                        OutsideShift = BlockShift.None,
                        Normal = Vector3s.Zero,
                        TargetId = null,
                        Crit = false
                    }
                }
            });
            ReceivedProjDropRequest(shotId);
        }
        else
        {
            _serviceZone.SendMoveProjectile(shotId, time, zoneTransform);
        }
    }

    public void ReceivedProjDropRequest(ulong shotId)
    {
        if (_pendingProjectileHits.Remove(shotId, out var pending) && pending.Held.Count > 0)
        {
            if (_shotInfo.TryGetValue(shotId, out var shot))
            {
                foreach (var (_, passed) in pending.Held.SkipLast(1))
                {
                    ApplyPassThroughDamage(shot, passed);
                }
            }

            var (finalTime, finalHit) = pending.Held[^1];
            ReceivedHit(finalTime, new Dictionary<ulong, HitData> { { shotId, finalHit } }, true);
        }

        _projectileBoundaryPositions.Remove(shotId);
        _keepShotAlive.Remove(shotId);
        _checkForWater.Remove(shotId);
        _shotInfo.Remove(shotId);
        _serviceZone.SendDropProjectile(shotId);
    }

    private void ApplyPassThroughDamage(ShotInfo shot, HitData hitData)
    {
        if (ProjectileHitEffect(shot) is not { } effect || ContactDamage(effect) is not { } damage) return;

        var cell = (Vector3s)hitData.InsidePoint;
        if (!MapBinary.ContainsBlock(cell)) return;

        var dmgData = ConvertToDamageData(damage, hitData.InsidePoint, shot.ShotPos, shot.Caster);
        if (dmgData.BlockDamage <= 0) return;

        DoBlockUpdate(MapBinary.DamageBlock(cell, dmgData, shot.Caster));
    }

    private InstEffect? ProjectileHitEffect(ShotInfo shot)
    {
        if (shot.SourceGear is not null && shot.ToolIndex is not null)
        {
            return shot.SourceGear.Tools[shot.ToolIndex.Value].Tool switch
            {
                ToolShot toolShot => toolShot.HitEffect,
                ToolThrow toolThrow => toolThrow.HitEffect,
                ToolSpinup toolSpinup => toolSpinup.HitEffect,
                ToolBurst toolBurst => toolBurst.HitEffect,
                _ => null
            };
        }

        if (shot.SourceAbility is not null)
        {
            return Databases.Catalogue.GetCard<CardAbility>(shot.SourceAbility.Value)?.Behavior is
                AbilityBehaviorCast castBehavior
                ? castBehavior.HitEffect
                : null;
        }

        if (shot.Caster.TurretUnitData?.HitEffect is { } turretEffect) return turretEffect;
        if (shot.Caster is { MortarUnitData: not null, OnMortarHit: { } mortarEffect }) return mortarEffect;
        if (shot.Caster.DrillUnitData?.HitEffect is { } drillEffect) return drillEffect;
        return shot.Caster.TeslaUnitData?.HitEffect;
    }

    private static Damage? ContactDamage(InstEffect effect) =>
        FindDamage(effect, splash: false) ?? FindDamage(effect, splash: true);

    private static Damage? FindDamage(InstEffect effect, bool splash) => effect switch
    {
        InstEffectDamage { Damage: not null } damageEffect when !splash => damageEffect.Damage,
        InstEffectSplashDamage { Damage: not null } splashEffect when splash => splashEffect.Damage,
        InstEffectBunch { Instant: not null } bunch => bunch.Instant
            .Select(nested => FindDamage(nested, splash))
            .FirstOrDefault(damage => damage is not null),
        _ => null
    };

    public void ReceivedCreateChannelRequest(ushort rpcId, uint playerId, ChannelData channelData, IServiceZone channelService)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.IsDead || player.IsBuff(BuffType.Disarm))
        {
            channelService.SendStartChannel(rpcId, false);
            return;
        }

        if (player.CurrentGear?.Tools[channelData.ToolIndex] is { } toolLogic &&
            toolLogic.Tool is ToolChannel channel && toolLogic.IsEnoughAmmoToUse(ChannelAmmoRate(channel, channelData)))
        {
            if (channelData.TargetUnit is { } targetId && !_units.TryGetValue(targetId, out var target))
            {
                var targetHistory = _removedUnitDiagnostics.TryGetValue(targetId, out var removed)
                    ? $"key={removed.Key}, type={removed.UnitType}, playerId={removed.PlayerId}, " +
                      $"ownerPlayerId={removed.OwnerPlayerId}, position={removed.Position}, " +
                      $"removedAtTick={removed.RemovedAtTick}, reason={removed.Reason}"
                    : "no removal record; the client supplied an unknown target ID";

                Log.Warn(LogCat.Server,
                    $"Rejected channel with invalid target {targetId}: casterUnit={player.Id}, " +
                    $"casterPlayer={playerId}, casterKey={player.Key}, gear={player.CurrentGear.Key}, " +
                    $"toolIndex={channelData.ToolIndex}, currentTick={_tickNumber}; " +
                    $"targetHistory=[{targetHistory}]");
                channelService.SendStartChannel(rpcId, false);
                return;
            }

            if (player.CurrentChannelData != null) ReceivedEndChannelRequest(playerId);
            MarkClassPerkCombat(player);
            player.CurrentChannelData = channelData;
            player.TicksPerChannel = ChannelFireRateTicks(player, channel);
            player.NextChannelPulseTick = GetNextChannelPulseTick(_tickNumber, player.TicksPerChannel);
            if (player.IsRecall)
            {
                player.EndRecall();
                _serviceZone.SendDoCancelRecall(playerUnitId);
            }
            if (player.HasSpawnProtection && _zoneData.MatchCard.RespawnLogic?.BreakProtectionOnAction is true)
            {
                player.SpawnProtectionTime = null;
            }
            channelService.SendStartChannel(rpcId, true);
            _unbufferedZone.SendDoStartChannel(playerUnitId, channelData);
            ApplyChannelIntervalEffects(player, channelData, channel);
            var ammoUpdate = toolLogic.TakeAmmoUpdate(ChannelAmmoRate(channel, channelData));
            if (ammoUpdate is not null)
            {
                player.UpdateData(new UnitUpdate
                {
                    Ammo = new Dictionary<Key, List<Ammo>> { { player.CurrentGear.Key, [ammoUpdate] } }
                });
            }
            if (channelData.TargetUnit.HasValue && channel.ConstantEffects is { Count: > 0 } &&
                _units.TryGetValue(channelData.TargetUnit.Value, out var unit))
            {
                var impactData = player.CreateImpactData(insidePoint: channelData.HitPos, sourceKey: player.CurrentGear.Key);
                unit.AddEffects(channel.ConstantEffects.Select(k => new ConstEffectInfo(k)), player.Team, new ChannelEffectSource(player, impactData));
            }
        }
        else
        {
            channelService.SendStartChannel(rpcId, false);
        }
    }

    public void ReceivedEndChannelRequest(uint playerId)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            return;
        }

        if (player.CurrentChannelData is { } channelData)
        {
            _unbufferedZone.SendDoEndChannel(playerUnitId, channelData.ToolIndex);
            if (player.CurrentGear?.Tools[channelData.ToolIndex] is { Tool: ToolChannel channel } &&
                channelData.TargetUnit.HasValue && channel.ConstantEffects is { Count: > 0 } &&
                _units.TryGetValue(channelData.TargetUnit.Value, out var unit))
            {
                unit.RemoveEffects(channel.ConstantEffects.Select(k => new ConstEffectInfo(k, null)),
                    player.Team, new ChannelEffectSource(player));
            }
        }

        player.CurrentChannelData = null;
        player.TicksPerChannel = 0;
        player.NextChannelPulseTick = 0;
    }

    // Players (either team) drain Ammo.Rate; blocks and devices drain block_ammo_rate when set.
    private float? ChannelAmmoRate(ToolChannel channel, ChannelData channelData) =>
        channel.AmmoRateFor(channelData.TargetUnit is { } targetId &&
                            _units.TryGetValue(targetId, out var target) && target.PlayerId.HasValue);

    private bool ApplyChannelIntervalEffects(Unit caster, ChannelData channelData, ToolChannel channel)
    {
        MarkClassPerkCombat(caster);
        if (channel.IntervalEffects is not { Count: > 0 })
        {
            return true;
        }

        var channelImpact = caster.CreateImpactData(insidePoint: channelData.HitPos,
            sourceKey: caster.CurrentGear!.Key);
        Unit[] targets = [];
        if (channelData.TargetUnit is { } targetId)
        {
            if (!_units.TryGetValue(targetId, out var target))
            {
                var targetHistory = _removedUnitDiagnostics.TryGetValue(targetId, out var removed)
                    ? $"key={removed.Key}, type={removed.UnitType}, playerId={removed.PlayerId}, " +
                      $"ownerPlayerId={removed.OwnerPlayerId}, position={removed.Position}, " +
                      $"removedAtTick={removed.RemovedAtTick}, reason={removed.Reason}"
                    : "no removal record; the target ID may never have been valid";

                Log.Error(LogCat.Server,
                    $"Channel references missing target {targetId}: casterUnit={caster.Id}, " +
                    $"casterPlayer={caster.PlayerId}, casterKey={caster.Key}, " +
                    $"gear={caster.CurrentGear.Key}, toolIndex={channelData.ToolIndex}, " +
                    $"currentTick={_tickNumber}; targetHistory=[{targetHistory}]");
                return false;
            }

            targets = [target];
        }

        var casterSource = caster.GetSelfSource(caster.CreateImpactData());
        channel.IntervalEffects.ForEach(inst => ApplyInstEffect(casterSource, targets, inst, channelImpact));
        return true;
    }

    public void ReceivedToolChargeStartRequest(uint playerId, byte toolIndex)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.IsBuff(BuffType.Disarm))
        {
            return;
        }

        if (player.CurrentGear?.Tools[toolIndex] is { } toolLogic && toolLogic.IsEnoughAmmoToUse() &&
            toolLogic.Tool is ToolCharge)
        {
            player.StartChargeTime = DateTimeOffset.Now;
            _unbufferedZone.SendDoToolStartCharge(playerUnitId, toolIndex);
        }
    }

    public void ReceivedToolChargeEndRequest(ushort rpcId, uint playerId, byte toolIndex, IServiceZone chargeService)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.AdminFunnyHeld)
        {
            _unbufferedZone.SendToolEndChargeFail(rpcId, "not a player");
            return;
        }

        if (player.CurrentGear?.Tools[toolIndex].Tool is ToolCharge)
        {
            player.LastCompletedChargeLength = player.LengthOfCharge;
            chargeService.SendToolEndChargeSuccess(rpcId, true, player.LastCompletedChargeLength);
            _unbufferedZone.SendDoToolEndCharge(playerUnitId, toolIndex);
        }
        else
        {
            chargeService.SendToolEndChargeSuccess(rpcId, false, null);
        }

        player.StartChargeTime = null;
    }

    private static void ReconcileDashAmmo(Unit player)
    {
        if (player.CurrentGear is not { } gear) return;
        // Unbuffered: this carries the magazine, so it must stay ordered with the immediate
        // reload result instead of arriving a tick later and re-triggering the client's reload.
        player.UpdateData(new UnitUpdate { Ammo = new() { [gear.Key] = gear.Ammo
            .Select(a => new Ammo { Index = a.AmmoIndex, Mag = a.Mag, Pool = a.Pool }).ToList() } }, null, true);
    }

    public void ReceivedDashChargeStartRequest(uint playerId, byte toolIndex)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            return;
        }

        if (player.DashCharge.Start(player, toolIndex, DateTimeOffset.UtcNow))
        {
            player.StartChargeTime = DateTimeOffset.Now;
            _unbufferedZone.SendDoDashStartCharge(playerUnitId, toolIndex);
        }
        else ReconcileDashAmmo(player);
    }

    public void ReceivedDashChargeEndRequest(ushort rpcId, uint playerId, byte toolIndex, IServiceZone dashService)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            dashService.SendDashEndChargeFail(rpcId, "not a player");
            return;
        }

        if (player.DashCharge.Finish(player, toolIndex, DateTimeOffset.UtcNow, out bool maximum))
        {
            player.LastDashChargeMax = maximum;
            dashService.SendDashEndChargeSuccess(rpcId, player.LastDashChargeMax);
            _unbufferedZone.SendDoDashEndCharge(playerUnitId, toolIndex);
        }
        else
        {
            dashService.SendDashEndChargeFail(rpcId, "dash charge is invalid or has insufficient ammo");
            ReconcileDashAmmo(player);
        }

        player.StartChargeTime = null;
    }

    public void ReceivedDashCastRequest(uint playerId, byte toolIndex)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.IsDead)
        {
            return;
        }

        var tool = player.CurrentGear?.GetTool(toolIndex);

        if (!player.DashCharge.Consume(player, toolIndex, DateTimeOffset.UtcNow, out bool maximum) ||
            tool?.Tool is not ToolDash toolDash)
        { ReconcileDashAmmo(player); return; }
        MarkClassPerkCombat(player);
        player.LastDashChargeMax = maximum;

        if (player.IsRecall)
        {
            player.EndRecall();
            _serviceZone.SendDoCancelRecall(playerUnitId);
        }
        if (player.HasSpawnProtection && _zoneData.MatchCard.RespawnLogic?.BreakProtectionOnAction is true)
        {
            player.SpawnProtectionTime = null;
        }

        _serviceZone.SendCast(playerUnitId, new CastData
        {
            ShotPos = player.Transform.Position,
            ToolIndex = toolIndex,
            Shots = []
        });

        var ammoUpdate = tool.TakeAmmoUpdate(toolDash.Ammo?.Rate *
                                             (player.LastDashChargeMax
                                                 ? toolDash.MaxAmmoRateMultiplier
                                                 : toolDash.MinAmmoRateMultiplier));
        if (ammoUpdate is not null && player.CurrentGear is not null)
        {
            player.UpdateData(new UnitUpdate
            {
                Ammo = new Dictionary<Key, List<Ammo>> { { player.CurrentGear.Key, [ammoUpdate] } }
            });
        }
    }

    public void ReceivedDashHitRequest(uint playerId, byte toolIndex, HitData hitData)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.AdminFunnyHeld)
        {
            return;
        }

        if (player.CurrentGear?.Tools[toolIndex].Tool is not ToolDash tool) return;
        if (DashHitPolicy.IsMiss(MapBinary, hitData)) return;
        var impactData = player.CreateImpactData(hitData.InsidePoint, player.Transform.Position, hitData.Normal,
            hitData.Crit ?? false, player.CurrentGear.Key);

        Unit? hitTarget = null;
        if (hitData.TargetId is not null && _units.TryGetValue(hitData.TargetId.Value, out var target))
        {
            hitTarget = target;
        }

        if (player.LastDashChargeMax && tool is { MaxHitEffect: not null })
        {
            ApplyInstEffect(player.GetSelfSource(impactData), hitTarget is not null ? [hitTarget] : [],
                tool.MaxHitEffect, impactData, hitData.OutsideShift, hitData.Direction);
        }
        else if (tool is { HitEffect: not null })
        {
            ApplyInstEffect(player.GetSelfSource(impactData), hitTarget is not null ? [hitTarget] : [],
                tool.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
        }
    }

    public void ReceivedGroundSlamCastRequest(uint playerId, byte toolIndex)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.AdminFunnyHeld
            || player.IsDead)
        {
            return;
        }

        var tool = player.CurrentGear?.Tools[toolIndex];

        if (tool?.Tool is not ToolGroundSlam toolSlam || !tool.IsEnoughAmmoToUse()) return;

        MarkClassPerkCombat(player);
        _groundSlamEntitlements.Begin(playerId, playerUnitId, toolIndex);

        if (player.IsRecall)
        {
            player.EndRecall();
            _serviceZone.SendDoCancelRecall(playerUnitId);
        }
        if (player.HasSpawnProtection && _zoneData.MatchCard.RespawnLogic?.BreakProtectionOnAction is true)
        {
            player.SpawnProtectionTime = null;
        }

        _serviceZone.SendDoGroundSlamCast(playerUnitId, toolIndex);

        var ammoUpdate = tool.TakeAmmoUpdate(toolSlam.Ammo?.Rate);
        if (ammoUpdate is not null && player.CurrentGear is not null)
        {
            player.UpdateData(new UnitUpdate
            {
                Ammo = new Dictionary<Key, List<Ammo>> { { player.CurrentGear.Key, [ammoUpdate] } }
            });
        }
    }

    public void ReceivedGroundSlamHitRequest(uint playerId, byte toolIndex, HitData hitData)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.AdminFunnyHeld || player.IsDead ||
            !_groundSlamEntitlements.TryConsume(playerId, playerUnitId, toolIndex))
        {
            return;
        }

        if (player.CurrentGear?.Tools[toolIndex].Tool is not ToolGroundSlam tool) return;
        var impactData = player.CreateImpactData(hitData.InsidePoint, player.Transform.Position, hitData.Normal,
            hitData.Crit ?? false, player.CurrentGear.Key);

        Unit? hitTarget = null;
        if (hitData.TargetId is not null && _units.TryGetValue(hitData.TargetId.Value, out var target))
        {
            hitTarget = target;
        }

        if (tool is { HitEffect: not null })
        {
            ApplyInstEffect(player.GetSelfSource(impactData), hitTarget is not null ? [hitTarget] : [],
                tool.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
        }
    }

    public void ReceivedAbilityCastRequest(ushort rpcId, uint playerId, AbilityCastData castData, IServiceZone abilityService)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) || player.AbilityCharges <= 0 ||
            player.AbilityCard is not { Behavior: not null } aCard
            || player.IsDead)
        {
            abilityService.SendCastAbility(rpcId, false);
            return;
        }

        if (player.AbilityTriggered)
        {
            player.AbilityTriggered = false;
            player.AbilityTriggerTimeEnd = null;
            player.AbilityUsed();
            abilityService.SendCastAbility(rpcId, true);
            _serviceZone.SendDoCastAbility(playerUnitId, castData);
            player.RemoveTriggerEffects();
            return;
        }

        if (ValidateAbility(player) && !player.AdminFunnyHeld && !player.IsBuff(BuffType.Disabled))
        {
            if (player.IsRecall)
            {
                player.EndRecall();
                _serviceZone.SendDoCancelRecall(playerUnitId);
            }
            if (player.HasSpawnProtection && _zoneData.MatchCard.RespawnLogic?.BreakProtectionOnAction is true)
            {
                player.SpawnProtectionTime = null;
            }

            if (castData.Shots is { Count: > 0 }) MarkClassPerkCombat(player);
            abilityService.SendCastAbility(rpcId, true);
            _serviceZone.SendDoCastAbility(playerUnitId, castData);
            switch (aCard.Behavior)
            {
                case AbilityBehaviorCast abilityBehaviorCast:
                    player.AbilityUsed();
                    if (TryApplyActivationBuff(player, aCard, abilityBehaviorCast)) break;
                    if (castData.Shots is { Count: > 0 } shots)
                    {
                        switch (abilityBehaviorCast.Application)
                        {
                            case AbilityApplicationUnitProjectile abilityApplicationUnitProjectile:
                                shots.ForEach(shot =>
                                {
                                    CreateProjectileUnit(abilityApplicationUnitProjectile.UnitProjectileKey,
                                        abilityApplicationUnitProjectile.Speed, shot,
                                        castData.ShotPos ?? player.Transform.Position, player);
                                });
                                break;

                            default:
                                shots.ForEach(shot =>
                                {
                                    if (shot.ShotId.HasValue)
                                    {
                                        _shotInfo[shot.ShotId.Value] = new ShotInfo(shot.ShotId.Value, player,
                                            castData.ShotPos ?? player.Transform.Position, shot.TargetPos,
                                            SourceAbility: player.AbilityKey);
                                    }
                                });
                                break;
                        }
                    }
                    break;
                case AbilityBehaviorTrigger abilityBehaviorTrigger:
                    player.AbilityTriggered = true;
                    if (abilityBehaviorTrigger.MaxDuration.HasValue)
                    {
                        player.AbilityTriggerTimeEnd =
                            DateTimeOffset.Now.AddSeconds(abilityBehaviorTrigger.MaxDuration.Value);
                    }

                    var impactData = player.CreateImpactData(shotPos: castData.ShotPos, sourceKey: player.AbilityKey);

                    if (abilityBehaviorTrigger.TriggerEffects is { Count: > 0 } effects)
                    {
                        player.AddEffects(effects.Select(e => new ConstEffectInfo(e)), player.Team,
                            new TriggerSource(player, impactData));
                    }
                    break;
            }
        }
        else
        {
            abilityService.SendCastAbility(rpcId, false);
        }
    }

    public void ReceivedUnitProjectileHit(uint unitId, HitData hitData)
    {
        if (!_units.TryGetValue(unitId, out var projectile) || projectile.ProjectileUnitData is not { } projectileData)
        {
            return;
        }

        var impactData = projectile.CreateImpactDataExact(insidePoint: hitData.InsidePoint, normal: hitData.Normal,
            crit: hitData.Crit ?? false);
        if (hitData.TargetId != null && _units.TryGetValue(hitData.TargetId.Value, out var target) && target.PlayerId != null)
        {
            if (projectileData.PlayerCollisionEffect is not null)
            {
                ApplyInstEffect(projectile.GetSelfSource(impactData), [target], projectileData.PlayerCollisionEffect,
                    impactData, hitData.OutsideShift, hitData.Direction);
            }

            if (projectileData.DieOnPlayerCollision)
            {
                projectile.Killed(impactData);
            }
        }
        else
        {
            if (projectileData.WorldCollisionEffect is not null)
            {
                ApplyInstEffect(projectile.GetSelfSource(impactData), [], projectileData.WorldCollisionEffect,
                    impactData, hitData.OutsideShift, hitData.Direction);
            }

            if (projectileData.DieOnWorldCollision)
            {
                projectile.Killed(impactData);
            }
        }
    }

    public void ReceivedSkybeamHit(uint unitId, HitData hitData)
    {
        if (!_units.TryGetValue(unitId, out var skybeam) || skybeam.SkybeamUnitData is not { } skybeamData ||
            skybeamData.HitEffect is null)
        {
            return;
        }

        Unit? hitTarget = null;
        if (hitData.TargetId is not null && _units.TryGetValue(hitData.TargetId.Value, out var target))
        {
            hitTarget = target;
        }

        var impactData = skybeam.CreateImpactDataExact(insidePoint: hitData.InsidePoint, normal: hitData.Normal,
            crit: hitData.Crit ?? false);

        ApplyInstEffect(skybeam.GetSelfSource(impactData), hitTarget is not null ? [hitTarget] : [],
            skybeamData.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
    }

    public void ReceivedCastRequest(uint playerId, CastData castData)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player)
            || player.IsDead)
        {
            return;
        }

        if (player.IsRecall)
        {
            player.EndRecall();
            _serviceZone.SendDoCancelRecall(playerUnitId);
        }
        if (player.HasSpawnProtection && _zoneData.MatchCard.RespawnLogic?.BreakProtectionOnAction is true)
        {
            player.SpawnProtectionTime = null;
        }

        if (player.IsBuff(BuffType.Disarm))
        {
            return;
        }

        var tool = player.CurrentGear?.GetTool(castData.ToolIndex);
        int? burstCost = null;
        if (VanderBallLightning.IsBurst(tool))
        {
            if (castData.Shots is not { Count: > 0 } burst || !VanderBallLightning.TryCost(tool!, burst, out int cost)) return;
            burstCost = cost;
        }
        if (castData.Shots is not { Count: > 0 } shots)
        {
            _serviceZone.SendCast(playerUnitId, castData);
            return;
        }
        if (burstCost == null && (!tool?.IsEnoughAmmoToUse() ?? false)) return;
        if (tool?.Tool is { } weapon && !AcceptRateModifiedCast(player, castData.ToolIndex, weapon)) return;
        _serviceZone.SendCast(playerUnitId, castData);
        if (tool != null && tool.Tool is not ToolBuild) MarkClassPerkCombat(player);

        var pelletCount = tool?.Tool switch
        {
            ToolShot { Bullet: ToolBulletHitscan or ToolBulletProjectile } shot => shot.Bullets?.Count,
            ToolSpinup { Bullet: ToolBulletHitscan or ToolBulletProjectile } spinup => spinup.Bullets?.Count,
            ToolThrow { Bullet: ToolBulletHitscan or ToolBulletProjectile } thrown => thrown.Bullets?.Count,
            _ => null
        };
        var lifeStealVolley = shots.Count > 1 && pelletCount is > 1
            ? new LifeStealVolley(player.Id, pelletCount.Value) : null;

        shots.ForEach(shot =>
        {
            if (castData.UnitProjectileSpeed is not null)
            {
                switch (tool?.Tool)
                {
                    case ToolBurst { Bullet.Count: > 0 } toolBurst when toolBurst.Bullet[0] is ToolBulletUnitProjectile burstBullet:
                        CreateProjectileUnit(burstBullet.UnitProjectileKey, castData.UnitProjectileSpeed.Value, shot, castData.ShotPos, player);
                        break;

                    case ToolCharge { MaxOptions.Bullet: ToolBulletUnitProjectile chargeBullet } toolChargeMax
                        when player.LengthOfCharge >= toolChargeMax.MaxChargeTime:
                        CreateProjectileUnit(chargeBullet.UnitProjectileKey, castData.UnitProjectileSpeed.Value, shot, castData.ShotPos, player);
                        break;

                    case ToolCharge { MinOptions.Bullet: ToolBulletUnitProjectile chargeBullet }:
                        CreateProjectileUnit(chargeBullet.UnitProjectileKey, castData.UnitProjectileSpeed.Value, shot, castData.ShotPos, player);
                        break;

                    case ToolShot { Bullet: ToolBulletUnitProjectile shotBullet }:
                        CreateProjectileUnit(shotBullet.UnitProjectileKey, castData.UnitProjectileSpeed.Value, shot, castData.ShotPos, player);
                        break;

                    case ToolSpinup { Bullet: ToolBulletUnitProjectile spinupBullet }:
                        CreateProjectileUnit(spinupBullet.UnitProjectileKey, castData.UnitProjectileSpeed.Value, shot, castData.ShotPos, player);
                        break;

                    case ToolThrow { Bullet: ToolBulletUnitProjectile throwBullet }:
                        CreateProjectileUnit(throwBullet.UnitProjectileKey, castData.UnitProjectileSpeed.Value, shot, castData.ShotPos, player);
                        break;
                }
            }
            else if (shot.ShotId.HasValue)
            {
                _shotInfo[shot.ShotId.Value] = tool?.Tool switch
                {
                    ToolCharge => new ShotInfo(shot.ShotId.Value, player, castData.ShotPos, shot.TargetPos,
                        player.CurrentGear, castData.ToolIndex, ChargeLength: player.LengthOfCharge),

                    _ => new ShotInfo(shot.ShotId.Value, player, castData.ShotPos, shot.TargetPos,
                        player.CurrentGear, castData.ToolIndex) { LifeStealVolley = lifeStealVolley }
                };
            }
        });

        var ammoUpdate = tool?.TakeAmmoUpdate(burstCost);
        if (ammoUpdate is not null && player.CurrentGear is not null)
        {
            player.UpdateData(new UnitUpdate
            {
                Ammo = new Dictionary<Key, List<Ammo>> { { player.CurrentGear.Key, [ammoUpdate] } }
            });
        }

        if (tool?.Tool is not ToolBuild) return;
        foreach (var buildEffect in player.ActiveEffects.GetEffectsOfType<ConstEffectOnBuilding>())
        {
            if (buildEffect.ConstantEffects is { } constantEffects)
            {
                player.RemoveEffects(constantEffects.Select(k => new ConstEffectInfo(k)), player.Team, player.GetSelfSource());
            }
        }
    }

    public void ReceivedHit(ulong time, Dictionary<ulong, HitData> hits, bool flushingDeferred = false)
    {
        if (!flushingDeferred && (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds() > time + StaleRequestTimeout)
        {
            return;
        }

        foreach (var (shotId, receivedHit) in hits)
        {
            if (!_shotInfo.TryGetValue(shotId, out var shot)) continue;
            var hitData = receivedHit;
            // Leave melee/build/ground-slam targeting alone. Moving projectiles use
            // their last reported position so legitimate grenade bounces stay valid.
            var ranged = shot.SourceGear is not null && shot.ToolIndex is not null &&
                shot.SourceGear.Tools[shot.ToolIndex.Value].Tool is ToolShot or ToolBurst or ToolCharge or ToolSpinup;
            if (!flushingDeferred && (_keepShotAlive.Contains(shotId) || ranged))
                hitData = ConstrainShotHit(_projectileBoundaryPositions.GetValueOrDefault(shotId, shot.ShotPos), hitData);

            if (!flushingDeferred && _keepShotAlive.Contains(shotId))
            {
                if (!_pendingProjectileHits.TryGetValue(shotId, out var pending))
                {
                    _pendingProjectileHits[shotId] = pending = ([], []);
                }

                var isNewCell = pending.Cells.Add((Vector3s)hitData.InsidePoint);
                if (isNewCell || hitData.TargetId is not null)
                {
                    pending.Held.Add((time, hitData));
                }
                continue;
            }

            var impactData = shot.Caster.CreateImpactDataExact(hitData.InsidePoint, shot.ShotPos, hitData.Normal,
                hitData.Crit ?? false, shot.SourceGear?.Key ?? shot.SourceAbility);
            impactData.LifeStealVolley = shot.LifeStealVolley;
            impactData.LifeStealPelletId = shotId;
            var casterSource = shot.Caster.GetSelfSource(impactData);

            Unit? hitTarget = null;
            if (hitData.TargetId is not null && _units.TryGetValue(hitData.TargetId.Value, out var target))
            {
                hitTarget = target;
            }

            if (shot.SourceGear is not null && shot.ToolIndex is not null && !casterSource.Unit.IsDead)
            {
                switch (shot.SourceGear.Tools[shot.ToolIndex.Value].Tool)
                {
                    case ToolBuild toolBuild:
                        if (shot.Caster.CurrentBuildInfo is null ||
                            Vector3.DistanceSquared(shot.ShotPos, hitData.InsidePoint) >
                            MathF.Pow(toolBuild.Range + 1, 2))
                        {
                            continue;
                        }

                        var buildInfo = shot.Caster.CurrentBuildInfo;
                        var devCard = Databases.Catalogue.GetCard<CardDevice>(buildInfo.DeviceKey);
                        var devData = shot.Caster.Devices.Values.First(d => d.DeviceKey == buildInfo.DeviceKey);
                        var instEffect = new InstEffectBuildDevice
                        {
                            Impact = toolBuild.BuildImpact,
                            DeviceKey = buildInfo.DeviceKey,
                            TotalCost = devData.TotalCost,
                            Level = shot.Caster.DeviceLevels.GetValueOrDefault(devCard?.GroupKey ?? Key.None, 1)
                        };

                        ApplyInstEffect(casterSource, [], instEffect, impactData, hitData.OutsideShift,
                            toolBuild.Bullet is ToolBulletHitscan
                                ? hitData.ResolveBuildDirection(buildInfo.Direction)
                                : buildInfo.Direction);
                        shot.Caster.CurrentBuildInfo = null;
                        break;

                    case ToolBurst toolBurst:
                        if (toolBurst.HitEffect is null)
                        {
                            continue;
                        }

                        ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                            toolBurst.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                        break;

                    case ToolCharge toolCharge:
                        if (shot.ChargeLength >= toolCharge.MaxChargeTime &&
                            toolCharge.MaxOptions?.HitEffect is { } maxHitEffect)
                        {
                            ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                                maxHitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                        }
                        else if (toolCharge.MinOptions?.HitEffect is { } minHitEffect)
                        {
                            ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                                minHitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                        }
                        break;

                    case ToolGroundSlam toolGroundSlam:
                        if (toolGroundSlam.HitEffect is null)
                        {
                            continue;
                        }

                        ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                            toolGroundSlam.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                        break;

                    case ToolMelee toolMelee:
                        if (toolMelee.HitEffect is null ||
                            Vector3.DistanceSquared(shot.ShotPos, hitData.InsidePoint) > MathF.Pow(toolMelee.Range + 1, 2))
                        {
                            continue;
                        }

                        ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                            toolMelee.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                        break;

                    case ToolShot toolShot:
                        if (toolShot.HitEffect is null)
                        {
                            continue;
                        }

                        ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                            toolShot.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                        break;

                    case ToolSpinup toolSpinup:
                        if (toolSpinup.HitEffect is null)
                        {
                            continue;
                        }

                        ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                            toolSpinup.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                        break;

                    case ToolThrow toolThrow:
                        if (toolThrow.HitEffect is null)
                        {
                            continue;
                        }

                        ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                            toolThrow.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                        break;

                    default:
                        continue;
                }
            }
            else if (shot.SourceAbility is not null)
            {
                var abilityCard = Databases.Catalogue.GetCard<CardAbility>(shot.SourceAbility.Value);
                if (abilityCard is null) continue;

                if (abilityCard.Behavior is AbilityBehaviorCast { HitEffect: not null } castBehavior)
                {
                    ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [],
                        castBehavior.HitEffect, impactData, hitData.OutsideShift, hitData.Direction);
                }
            }
            else if (shot.Caster.TurretUnitData is { HitEffect: not null } turretData)
            {
                ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [], turretData.HitEffect,
                    impactData, hitData.OutsideShift, hitData.Direction);
            }
            else if (shot.Caster is { MortarUnitData: not null, OnMortarHit: not null })
            {
                ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [], shot.Caster.OnMortarHit,
                    impactData, hitData.OutsideShift, hitData.Direction);
            }
            else if (shot.Caster.DrillUnitData is { HitEffect: not null } drillData)
            {
                ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [], drillData.HitEffect, impactData,
                    hitData.OutsideShift, hitData.Direction);
            }
            else if (shot.Caster.TeslaUnitData is { HitEffect: not null } teslaData)
            {
                ApplyInstEffect(casterSource, hitTarget is not null ? [hitTarget] : [], teslaData.HitEffect, impactData,
                    hitData.OutsideShift, hitData.Direction);
            }
        }

        foreach (var (shotId, _) in hits)
        {
            if (!_keepShotAlive.Contains(shotId))
                _shotInfo.Remove(shotId);
        }
    }

    public void ReceivedFall(uint playerId, uint unitId, float height, bool force)
    {
        if (ServerControlsDevice(unitId)) return;
        if (!_units.TryGetValue(unitId, out var unit) || unit.IsTestDummy || unit.AdminFunnyMode || unit.AdminFunnyHeld)
        {
            return;
        }

        var isPlayersUnit = _playerIdToUnitId.TryGetValue(playerId, out var controlledUnitId) &&
                            controlledUnitId == unitId;
        if (force && (!isPlayersUnit || !_forceFallEntitlements.TryConsume(playerId, unitId)))
        {
            return;
        }

        if (!force && isPlayersUnit)
        {
            _forceFallEntitlements.Clear(playerId);
        }

        ApplyFallDamage(unit, height, force);
    }

    private void ApplyFallDamage(Unit unit, float height, bool force)
    {
        var fallPos = unit.GetFallPosition();
        var blockCheckPos = (Vector3s)(fallPos with { Y = fallPos.Y - 1 });
        var fallMin = _zoneData.MapData.Properties?.MinFallHeight ?? 5f;
        var fallMax = _zoneData.MapData.Properties?.MaxFallHeight ?? 25f;
        if (MapBinary.ContainsBlock(blockCheckPos) && MapBinary[blockCheckPos].Card.Special is BlockSpecialNoFallDamage)
        {
            unit.OnFall(height, force, fallMin, fallMax, false);
        }
        else
        {
            unit.OnFall(height, force, fallMin, fallMax, true);
        }
        // A surviving landing ends the launch, including on safe blocks.
        _launches.Remove(unit);
    }

    public void ReceivedPickup(uint playerId, uint pickupId)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) ||
            !_units.TryGetValue(pickupId, out var pickup) ||
            pickup.PickupUnitData is null ||
            !pickup.CanPickUp ||
            player.IsDead)
        {
            return;
        }

        _serviceZone.SendPickupTaken(playerId, pickup.Key);
        pickup.PickupTaken(player);
    }

    public void ReceivedSelectSpawnPoint(uint playerId, uint? spawnId)
    {
        // Time Assault always uses the course's default start, including legacy client requests.
        if (_zoneData.MatchCard.Data?.Type == BaseTypes.MatchType.TimeTrial) return;

        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
                !_playerUnits.TryGetValue(playerUnitId, out var player) ||
                (spawnId is not null && !_zoneData.SpawnPoints.ContainsKey(spawnId.Value)))
        {
            return;
        }

        if (spawnId.HasValue && _rallyPlayers.TryGetValue(spawnId.Value, out var hostId))
        {
            var host = GetPlayerFromPlayerId(hostId);
            // Reservation ignores temporary locks. The respawn loop still checks clearance,
            // combat, movement and the guest's respawn timer before placing the player.
            if (host == null || host.IsDead || !host.IsActive || host.IsDropped || !HasBrawnRally(host) || hostId == playerId ||
                host.Team == TeamType.Neutral || host.Team != player.Team || AreOpponents(player, host)) return;
        }
        _zoneData.UpdatePlayerSelectedSpawn(playerId, spawnId);
    }

    // Map turrets normally take aim updates from the target's client. A practice
    // target has no connection, so one living opponent drives the turret for it.
    private bool CanDriveTurretAt(Unit player, Unit turret, Unit target) =>
        player.Id == target.Id ||
        (target.IsCombatPracticeTarget && AreOpponents(target, turret) &&
         _playerUnits.Values.Where(u => u.IsActive && !u.IsDead && AreOpponents(target, u))
             .MinBy(u => u.Id) == player);

    public void ReceivedTurretTarget(uint playerId, uint turretId, uint targetId)
    {
        if (ServerControlsDevice(turretId)) return;
        if (!_units.TryGetValue(turretId, out var turret) || turret.TurretUnitData is null ||
            !_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) ||
            (targetId != 0U && (!_units.TryGetValue(targetId, out var target) || target.IsDead ||
                                (turret.Controlled && !CanDriveTurretAt(player, turret, target)))) ||
            (targetId == 0U && turret.Controlled && turret.TurretTargetId is { } currentId &&
             _units.GetValueOrDefault(currentId) is { IsCombatPracticeTarget: true } current &&
             !CanDriveTurretAt(player, turret, current)))
        {
            return;
        }

        turret.SetTurretTarget(targetId);
    }

    private static readonly Key KreepyBoxProjectile = new("projectile_kreepy_box");

    public void ReceivedTurretAttack(uint playerId, uint turretId, Vector3 shotPos, List<ShotData> shots)
    {
        if (ServerControlsDevice(turretId)) return;
        if (!_units.TryGetValue(turretId, out var turret) || turret.TurretUnitData is not { } turretData ||
            !_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            return;
        }

        var target = turretData.RequiresTarget && turret.TurretTargetId is { } targetId
            ? _units.GetValueOrDefault(targetId) : null;
        if (turretData.RequiresTarget && (target is null || target.IsDead ||
            (turret.Controlled && !CanDriveTurretAt(player, turret, target))))
            return;

        if (shots is { Count: 0 } && turretData.ProjectileKey == KreepyBoxProjectile)
        {
            // A covered muzzle cannot spawn its projectile or reach the usual self-damage on impact.
            // Verify the muzzle is still covered before spending the one-shot device.
            const float muzzleRadius = 1.5f;
            if (turret.IsDead || target is null || !AreOpponents(turret, target) ||
                (turret.OwnerPlayerId != playerId && !CanDriveTurretAt(player, turret, target)) ||
                !(Vector3.DistanceSquared(shotPos, turret.Transform.Position) <= muzzleRadius * muzzleRadius))
                return;

            var cell = (Vector3s)shotPos;
            if (!MapBinary.ContainsBlock(cell)) return;
            var muzzleBlock = MapBinary[cell];
            if (!muzzleBlock.IsAir && !muzzleBlock.Card.Replaceable && muzzleBlock.Card.Visual?.CanBePassedByShot != true)
                turret.Killed(turret.CreateBlankImpactData());
            return;
        }

        _serviceZone.SendTurretAttack(turretId, shotPos, shots);

        if (shots is not { Count: > 0 }) return;

        shots.ForEach(shot =>
        {
            if (shot.ShotId.HasValue)
            {
                _shotInfo[shot.ShotId.Value] = new ShotInfo(shot.ShotId.Value, turret, shotPos, shot.TargetPos);
            }
        });
    }

    public void ReceivedMortarAttack(uint mortarId, Vector3 shotPos, List<ShotData> shots, bool serverDriven = false)
    {
        if (!serverDriven && ServerControlsDevice(mortarId)) return;
        if (!_units.TryGetValue(mortarId, out var mortar) || mortar.MortarUnitData is null)
        {
            return;
        }

        _serviceZone.SendMortarAttack(mortarId, shotPos, shots);

        if (shots is not { Count: > 0 }) return;

        shots.ForEach(shot =>
        {
            if (shot.ShotId.HasValue)
            {
                _shotInfo[shot.ShotId.Value] = new ShotInfo(shot.ShotId.Value, mortar, shotPos, shot.TargetPos);
            }
        });
    }

    public void ReceivedDrillAttack(uint drillId, Vector3 shotPos, List<ShotData> shots, bool serverDriven = false)
    {
        if (!serverDriven && ServerControlsDevice(drillId)) return;
        if (!_units.TryGetValue(drillId, out var drill) || drill.DrillUnitData is null)
        {
            return;
        }

        _serviceZone.SendDrillAttack(drillId, shotPos, shots);
        drill.HitCount += 1;

        if (shots is not { Count: > 0 }) return;
        shots.ForEach(shot =>
        {
            if (shot.ShotId.HasValue)
            {
                _shotInfo[shot.ShotId.Value] = new ShotInfo(shot.ShotId.Value, drill, shotPos, shot.TargetPos);
            }
        });
    }

    public void ReceivedUpdateTesla(uint teslaId, uint? targetId, List<uint> teslasInRange)
    {
        if (!_units.TryGetValue(teslaId, out var tesla) || tesla.TeslaUnitData is null)
        {
            return;
        }

        ResolveTesla(tesla, targetId, teslasInRange, DeviceGrid(tesla.Team), orderedPath: false);
    }

    private void ResolveTesla(Unit tesla, uint? targetId, List<uint> teslasInRange, BotGrid grid, bool orderedPath)
    {
        // Scan reports list direct neighbours. Charge propagation lists successive hops
        // from the charged source to the attacking coil, which can turn a corner.
        var actualPropTeslas = teslasInRange.Select(t => _units.GetValueOrDefault(t)).OfType<Unit>()
            .Where(u => u.TeslaUnitData is not null).ToList();
        if (orderedPath)
        {
            if (actualPropTeslas.Count != teslasInRange.Count) return;
            var next = tesla;
            for (int i = actualPropTeslas.Count - 1; i >= 0; --i)
            {
                if (!TeslaSees(actualPropTeslas[i], next, grid)) return;
                next = actualPropTeslas[i];
            }
        }
        else actualPropTeslas.RemoveAll(u => !TeslaSees(tesla, u, grid));

        var firstCharged = tesla.TeslaCharge is TeslaChargeType.SelfCharge or TeslaChargeType.FullSelfCharge
            ? tesla
            : actualPropTeslas.FirstOrDefault(u =>
                u.TeslaCharge is TeslaChargeType.SelfCharge or TeslaChargeType.FullSelfCharge);

        if (firstCharged is null) return;

        if (targetId is null && tesla.TeslaCharge == TeslaChargeType.NoCharge)
        {
            tesla.UpdateData(new UnitUpdate
            {
                TeslaCharge = TeslaChargeType.RemoteCharge
            });
        }
        else if (targetId.HasValue)
        {
            if (!_units.TryGetValue(targetId.Value, out var target) || !TeslaSees(tesla, target, grid))
            {
                return;
            }

            if (firstCharged.Id != tesla.Id)
            {
                var noCharge = new UnitUpdate
                {
                    TeslaCharge = TeslaChargeType.NoCharge
                };
                actualPropTeslas.ForEach(u =>
                {
                    if (u.TeslaCharge is TeslaChargeType.RemoteCharge)
                    {
                        tesla.UpdateData(noCharge);
                    }

                    if (u.TeslaUnitData?.PropagationEffect is null) return;
                    var impact = u.CreateBlankImpactData();
                    var source = u.GetSelfSource(impact);
                    ApplyInstEffect(source, [u], u.TeslaUnitData.PropagationEffect, impact);
                });

                if (tesla.TeslaCharge is TeslaChargeType.RemoteCharge)
                {
                    tesla.UpdateData(noCharge);
                }

                if (tesla.TeslaUnitData?.PropagationEffect is not null)
                {
                    var impact = tesla.CreateBlankImpactData();
                    var source = tesla.GetSelfSource(impact);
                    ApplyInstEffect(source, [tesla], tesla.TeslaUnitData.PropagationEffect, impact);
                }
            }

            firstCharged.ChargeTesla(-1);
            if (firstCharged.TeslaUnitData?.AttackEffect is not null)
            {
                var impact = firstCharged.CreateBlankImpactData();
                var source = firstCharged.GetSelfSource(impact);
                ApplyInstEffect(source, [firstCharged], firstCharged.TeslaUnitData.AttackEffect, impact);
            }

            _serviceZone.SendTeslaAttack(tesla.Id, targetId.Value, actualPropTeslas.Select(u => u.Id).ToList());
            if (tesla.TeslaUnitData?.HitEffect is not null)
            {
                var impact = tesla.CreateImpactData(insidePoint: target.GetMidpoint());
                var source = tesla.GetSelfSource(impact);
                ApplyInstEffect(source, [target], tesla.TeslaUnitData.HitEffect, impact);
            }
        }
    }

    public void ReceivedPlayerCommand(uint playerId, Key command)
    {
        if (!_gameInitiator.AllowsTeamCommunication()) return;
        _serviceZone.SendPlayerCommand(playerId, command);
    }

    public void ReceivedStartRecallRequest(uint playerId)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) ||
            player is not { IsDead: false, IsActive: true, IsRecall: false })
        {
            return;
        }

        player.IsRecall = true;
        player.RecallTime = DateTimeOffset.Now.AddSeconds(_zoneData.MatchCard.RecallDuration);
        _unbufferedZone.SendDoStartRecall(playerUnitId, _zoneData.MatchCard.RecallDuration, (ulong)player.RecallTime.Value.ToUnixTimeMilliseconds());
    }

    public void ReceivedSurrenderRequest(ushort rpcId, uint playerId, IServiceZone surrenderService)
    {
        // Deathmatch is free-for-all: there is no team to surrender on behalf of.
        if (_gameInitiator is WaitingArenaInitiator || HasEnded || _endMatchStarted != 0)
        {
            surrenderService.SendSurrenderStart(rpcId, SurrenderStartResultType.Disabled);
            return;
        }

        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            surrenderService.SendSurrenderStart(rpcId, SurrenderStartResultType.Disabled);
            return;
        }

        if (_zoneData.Phase.PhaseType is not (ZonePhaseType.Assault or ZonePhaseType.Assault2
            or ZonePhaseType.SuddenDeath) || (_attackStartTime.HasValue &&
                                              _attackStartTime.Value.AddSeconds(
                                                  _zoneData.MatchCard.SurrenderLogic?.TimeBeforeSurrender ?? 0) >
                                              DateTimeOffset.Now))
        {
            surrenderService.SendSurrenderStart(rpcId, SurrenderStartResultType.TooEarly);
            return;
        }

        if (_lastSurrenderTime[(int)player.Team] is { } surrTime &&
            surrTime.AddSeconds(_zoneData.MatchCard.SurrenderLogic?.TimeBetweenVoting ?? 0) > DateTimeOffset.Now)
        {
            surrenderService.SendSurrenderStart(rpcId, SurrenderStartResultType.TooFrequent);
            return;
        }

        if (_zoneData.IsSurrenderRequest[(int)player.Team])
        {
            surrenderService.SendSurrenderStart(rpcId, SurrenderStartResultType.InProgress);
            return;
        }

        _zoneData.IsSurrenderRequest[(int)player.Team] = true;
        var endTime = DateTimeOffset.Now
            .AddSeconds(_zoneData.MatchCard.SurrenderLogic?.VotingTime ?? 30f);
        _zoneData.SurrenderEndTime[(int)player.Team] = endTime;
        foreach (var vote in _zoneData.SurrenderVotes.Keys.ToList())
        {
            if (!_playerIdToUnitId.TryGetValue(playerId, out var pUnitId) ||
                !_playerUnits.TryGetValue(playerUnitId, out var p) ||
                p.Team == player.Team)
            {
                _zoneData.SurrenderVotes[vote] = null;
            }
        }

        _serviceZone.SendSurrenderProgress(_zoneData.SurrenderVotes);
        surrenderService.SendSurrenderStart(rpcId, SurrenderStartResultType.Accepted);
        var surrenderEnd = (ulong)endTime.ToUnixTimeMilliseconds();

        foreach (var teammate in _playerUnits.Values.Where(u => u.Team == player.Team))
        {
            teammate.ZoneService?.SendSurrenderBegin(surrenderEnd);
        }

        ReceivedSurrenderVoteRequest(playerId, true);
    }

    public void ReceivedSurrenderVoteRequest(uint playerId, bool accept)
    {
        if (_gameInitiator is WaitingArenaInitiator || HasEnded || _endMatchStarted != 0) return;

        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) ||
            !_zoneData.IsSurrenderRequest[(int)player.Team])
        {
            return;
        }

        _zoneData.SurrenderVotes[playerId] = accept;
        _serviceZone.SendSurrenderProgress(_zoneData.SurrenderVotes);
        if (_zoneData.MatchCard.SurrenderLogic?.MinVotes is null) return;

        var yesCount = 0;
        var noCount = 0;

        foreach (var play in _playerUnits.Values.Where(p => p.Team == player.Team))
        {
            if (play.PlayerId is { } voterId &&
                _zoneData.SurrenderVotes.TryGetValue(voterId, out var vote))
            {
                switch (vote)
                {
                    case true:
                        yesCount++;
                        break;
                    case false:
                        noCount++;
                        break;
                }
            }
        }

        var maxLogic = _zoneData.MatchCard.SurrenderLogic.MinVotes.Max(k => k.Key);
        var playerCount = _playerUnits.Values.Count(p => p.Team == player.Team && p.PlayerId is { } id && !IsBotPlayer(id));
        var voteCount = _zoneData.MatchCard.SurrenderLogic.MinVotes[maxLogic];
        if (_zoneData.MatchCard.SurrenderLogic.MinVotes.TryGetValue(playerCount, out var actVoteCount))
        {
            voteCount = actVoteCount;
        }

        if (yesCount >= voteCount)
        {
            _serviceZone.SendSurrenderEnd(player.Team, true);
            _zoneData.IsSurrenderRequest[(int)player.Team] = false;
            _zoneData.SurrenderEndTime[(int)player.Team] = null;
            _endMatchTask = BeginEndOfGame(player.Team switch
            {
                TeamType.Neutral => TeamType.Team1,
                TeamType.Team1 => TeamType.Team2,
                TeamType.Team2 => TeamType.Team1,
                _ => TeamType.Neutral
            }, MatchEndReason.Surrender);

            _units.Values.Where(u => u.Team == player.Team && u.UnitCard?.IsBase is true).ToList().ForEach(DropUnit);
        }
        else if (noCount > playerCount - voteCount)
        {
            _serviceZone.SendSurrenderEnd(player.Team, false);
            _zoneData.IsSurrenderRequest[(int)player.Team] = false;
            _zoneData.SurrenderEndTime[(int)player.Team] = null;
            _lastSurrenderTime[(int)player.Team] = DateTimeOffset.Now;
        }
    }

    public void ReceivedEditorCommand(uint playerId, MapEditorCommand command, bool force)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player) ||
            (!_gameInitiator.IsMapEditor() && !force))
        {
            return;
        }

        switch (command)
        {
            case MapEditorCommand.Respawn:
                if (!player.IsDead)
                {
                    player.Killed(player.CreateBlankImpactData());
                }
                player.RespawnTime = DateTimeOffset.Now.AddSeconds(0.5);
                break;
            case MapEditorCommand.KillPlayer:
                player.Killed(player.CreateBlankImpactData());
                break;
            case MapEditorCommand.SkipBuildPhase:
                if (_zoneData.Phase.PhaseType is ZonePhaseType.Build or ZonePhaseType.Build2)
                {
                    UpdatePhase();
                }
                break;
            case MapEditorCommand.SpawnSupplyDrop:
                var supplyPosition = GetSupplyPosition(new SupplySequenceItem
                {
                    Seconds = 0,
                    SupplyUnitKey = CatalogueHelper.SupplyDrop,
                    DropPointLabel = UnitLabel.DropPointResource
                });

                if (supplyPosition is not null)
                {
                    CreateSupplyUnit(CatalogueHelper.SupplyDrop, supplyPosition.Value);
                }
                break;
            case MapEditorCommand.SpawnBlockbuster:
                var bbPosition = GetSupplyPosition(new SupplySequenceItem
                {
                    Seconds = 0,
                    SupplyUnitKey = CatalogueHelper.ClassicBlockbuster,
                    DropPointLabel = UnitLabel.DropPointBlockbuster
                });

                if (bbPosition is not null)
                {
                    CreateSupplyUnit(CatalogueHelper.ClassicBlockbuster, bbPosition.Value);
                }
                break;
            case MapEditorCommand.ResetCooldowns:
                if (player.TimeTillNextAbilityCharge is not null)
                {
                    player.TimeTillNextAbilityCharge = DateTimeOffset.Now;
                    player.UpdateData(new UnitUpdate
                    {
                        AbilityChargeCooldownEnd = 0
                    });
                }
                break;
            case MapEditorCommand.WinMatch:
                _endMatchTask = BeginEndOfGame(player.Team, MatchEndReason.Unknown, false);
                break;
        }
    }

    public void ReceivedDebugSpawnSupply(string? blockbusterCardId)
    {
        if (blockbusterCardId is null)
        {
            var supplyPosition = GetSupplyPosition(new SupplySequenceItem
            {
                Seconds = 0,
                SupplyUnitKey = CatalogueHelper.SupplyDrop,
                DropPointLabel = UnitLabel.DropPointResource
            });

            if (supplyPosition is not null)
            {
                CreateSupplyUnit(CatalogueHelper.SupplyDrop, supplyPosition.Value);
            }
            return;
        }

        var blockbusterKey = new Key(blockbusterCardId);
        var bbPosition = GetSupplyPosition(new SupplySequenceItem
        {
            Seconds = 0,
            SupplyUnitKey = blockbusterKey,
            DropPointLabel = UnitLabel.DropPointBlockbuster
        });

        if (bbPosition is not null)
        {
            CreateSupplyUnit(blockbusterKey, bbPosition.Value);
        }
    }

    public void ReceivedDebugCommand(uint playerId, string command, IReadOnlyList<string> args)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var playerUnitId) ||
            !_playerUnits.TryGetValue(playerUnitId, out var player))
        {
            // An admin watching the match (a spectator has no hero) may still add and remove bots.
            if (command is "add_bot" or "remove_bots") ReceivedBotCommand(playerId, null, command, args);
            return;
        }

        switch (command)
        {
            case "admin_funny":
                ReceivedAdminFunny(player, args);
                break;
            case "spawn_test_dummy" when TryParseDummyHealth(args, out var dummyHealth):
                SpawnDebugDummy(player, dummyHealth);
                break;
            case "add_bot" when args.Count is 1 or 2:
            case "remove_bots":
                ReceivedBotCommand(playerId, player, command, args);
                break;
            case "add_ammo" when args.Count == 1 &&
                                 float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var ammo):
                player.AddAmmo(ammo);
                break;
            case "add_resource" when args.Count == 1 &&
                                     float.TryParse(args[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var resource):
                player.AddResource(resource, ResourceType.General);
                break;
            case "cancel_afk_check":
                player.LastMoveTime = DateTimeOffset.Now;
                player.WasAfkWarned = false;
                break;
            case "kill_target" when args.Count == 1 && uint.TryParse(args[0], out var targetId):
                if (_units.TryGetValue(targetId, out var target))
                {
                    target.Killed(target.CreateBlankImpactData());
                }
                break;
            case "kill_block" when args.Count == 3 &&
                                  short.TryParse(args[0], out var x) &&
                                  short.TryParse(args[1], out var y) &&
                                  short.TryParse(args[2], out var z):
                var blockPosition = new Vector3s(x, y, z);
                if (MapBinary.ContainsBlock(blockPosition))
                {
                    var damage = DamageData.ZeroDamage with
                    {
                        BlockDamage = float.MaxValue,
                        IgnoreInvincibility = true
                    };
                    DoBlockUpdate(MapBinary.DamageBlock(blockPosition, damage, player, true));
                }
                break;
        }
    }
}
