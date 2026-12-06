using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;

namespace BNLReloadedServer.Database;

public static class CatalogueFactory
{
    private static ulong _nextGameId;

    public static CustomGameInfo CreateCustomGame(string name, string password, string playerName)
    {
        var customLogic = CatalogueHelper.GlobalLogic.CustomGame;
        var maps = CatalogueHelper.MapList.Custom;
        var customMode = CatalogueHelper.ModeCustom;
        return new CustomGameInfo
        {
            Id = Interlocked.Increment(ref _nextGameId),
            GameName = name,
            StarterNickname = playerName,
            Players = 0,
            MaxPlayers = customMode.PlayersPerTeam * 2,
            Private = password != string.Empty,
            MapInfo = new MapInfoCard
            {
                MapKey = maps?[0] ?? Key.None
            },
            BuildTime = customLogic?.DefaultBuildTime ?? 300f,
            RespawnTimeMod = 0,
            HeroSwitch = false,
            SuperSupply = false,
            AllowBackfilling = true,
            ForceThirdPerson = false,
            ResourceCap = customLogic?.DefaultResourceCap ?? 7500f,
            InitResource = customLogic?.DefaultInitResource ?? 4000f,
            Status = CustomGameStatus.Preparing,
        };
    }

    public static Unit? CreateUnit(uint id, MapUnit unit, UnitUpdater updater)
    {
        var unitCard = Databases.Catalogue.GetCard<CardUnit>(unit.UnitKey);
        if (unitCard == null) return null;

        var initTransform = new ZoneTransform
        {
            Position = unit.Position,
            Rotation = unit.Rotation,
            LocalVelocity = Vector3s.Zero
        };

        var unitInit = new UnitInit
        {
            Key = unit.UnitKey,
            Transform = initTransform,
            Controlled = true,
            Team = unit.Team,
        };

        var newUnit = new Unit(id, unitInit, updater);

        var startingEffects = newUnit.InitialEffects.ToDictionary();
        foreach (var effect in updater.GetTeamEffects(unit.Team).Where(e => newUnit.DoesEffectApply(e, unit.Team)))
        {
            if (startingEffects.TryGetValue(effect.Key, out var value))
            {
                if (value.HasValue && (!effect.HasDuration || effect.TimestampEnd > value))
                {
                    startingEffects[effect.Key] = effect.TimestampEnd;
                }
            }
            else
            {
                startingEffects.Add(effect.Key, effect.TimestampEnd);
            }
        }
        newUnit.ActiveEffects = ConstEffectInfo.Convert(startingEffects);

        var initUpdate = new UnitUpdate
        {
            Team = unit.Team,
            Health = unitCard.Health?.Health != null
                ? newUnit.UnitMaxHealth(unitCard.Health.Health.MaxHealth)
                : null,
            Forcefield = unitCard.Health?.Forcefield != null
                ? newUnit.UnitMaxForcefield(unitCard.Health.Forcefield.MaxAmount)
                : null,
            Shield = unitCard.Health?.Health?.Shield,
            Effects = newUnit.ActiveEffects.ToInfoDictionary(),
            MovementActive = unitCard.Movement is null or UnitMovementStatic ? null : false,
            BombTimeoutEnd = unitCard.Data is UnitDataBomb bombData
                ? (ulong)DateTimeOffset.Now.AddSeconds(bombData.Timeout).ToUnixTimeMilliseconds()
                : null,
            TeslaCharge = unitCard.Data is UnitDataTeslaCoil teslaData
                ? teslaData.InitCharges > 0
                    ? teslaData.InitCharges == teslaData.MaxCharges
                        ? TeslaChargeType.FullSelfCharge
                        : TeslaChargeType.SelfCharge
                    : TeslaChargeType.NoCharge
                : null,
            DamageCapturers = unitCard.Data is UnitDataDamageCapture
                ? []
                : null
        };

        newUnit.UpdateData(initUpdate);

        return newUnit;
    }

    public static Unit? CreateUnit(uint id, Key unitKey, ZoneTransform location, TeamType team, Unit? owner,
        UnitUpdater updater, float speed = 0, bool isAttached = false, bool builtDevice = false,
        bool freeForAll = false)
    {
        var unit = Databases.Catalogue.GetCard<CardUnit>(unitKey);
        if (unit == null) return null;

        var unitInit = new UnitInit
        {
            Key = unit.Key,
            Transform = location,
            Controlled = owner?.OwnerPlayerId == null,
            OwnerId = owner?.OwnerPlayerId,
            Team = team,
        };

        var newUnit = new Unit(id, unitInit, updater);
        newUnit.AssignFreeForAllTeam(freeForAll
            ? owner?.FreeForAllTeamId ?? newUnit.CombatOwnerPlayerId
            : null);
        newUnit.SetDamageCredit(DamageAccounting.ResolveSpawnCredit(builtDevice, unit.DeviceType,
            unit.TreatHitsAsOwnerHits, owner?.DamageCredit ?? DamageCreditType.None));

        var startingEffects = newUnit.InitialEffects.ToDictionary();
        foreach (var effect in updater.GetTeamEffects(team).Where(e => newUnit.DoesEffectApply(e, team)))
        {
            if (startingEffects.TryGetValue(effect.Key, out var value))
            {
                if (value.HasValue && (!effect.HasDuration || effect.TimestampEnd > value))
                {
                    startingEffects[effect.Key] = effect.TimestampEnd;
                }
            }
            else
            {
                startingEffects.Add(effect.Key, effect.TimestampEnd);
            }
        }
        newUnit.ActiveEffects = ConstEffectInfo.Convert(startingEffects);

        var initUpdate = new UnitUpdate
        {
            Team = team,
            Health = unit.Health?.Health != null
                ? newUnit.UnitMaxHealth(unit.Health.Health.MaxHealth)
                : null,
            Forcefield = unit.Health?.Forcefield != null
                ? newUnit.UnitMaxForcefield(unit.Health.Forcefield.MaxAmount)
                : null,
            Shield = unit.Health?.Health?.Shield,
            Effects = newUnit.ActiveEffects.ToInfoDictionary(),
            MovementActive = unit.Movement is null or UnitMovementStatic ? null : !isAttached,
            BombTimeoutEnd = unit.Data is UnitDataBomb bombData
                ? (ulong)DateTimeOffset.Now.AddSeconds(bombData.Timeout).ToUnixTimeMilliseconds()
                : null,
            TeslaCharge = unit.Data is UnitDataTeslaCoil teslaData
                ? teslaData.InitCharges > 0
                    ? teslaData.InitCharges == teslaData.MaxCharges
                        ? TeslaChargeType.FullSelfCharge
                        : TeslaChargeType.SelfCharge
                    : TeslaChargeType.NoCharge
                : null,
            ProjectileInitSpeed = unit.Data is UnitDataProjectile ? speed : null
        };

        newUnit.UpdateData(initUpdate);

        return newUnit;
    }

    public static Unit? CreatePlayerUnit(uint id, uint playerId, ZoneTransform transform, PlayerLobbyState playerInfo,
        IGameInitiator gameInitiator, CardMatch matchCard, UnitUpdater updater, float? initialResourceOverride = null)
    {
        var unitCard = Databases.Catalogue.GetCard<CardUnit>(playerInfo.Hero);
        if (unitCard is not { Data: UnitDataPlayer playerData }) return null;
        var perks = ClassPerkCatalogue.EffectivePerks(playerInfo.Hero, playerInfo.Perks, out var classPerkId);

        var unitInit = new UnitInit
        {
            Key = playerInfo.Hero,
            Transform = transform,
            Controlled = false,
            OwnerId = playerId,
            Team = playerInfo.Team,
            PlayerId = playerId,
            SkinKey = playerInfo.SkinKey,
            Gears = playerData.Gears?.ConvertGear(perks),
        };

        var newUnit = new Unit(id, unitInit, updater) { ClassPerkId = classPerkId };
        newUnit.AssignFreeForAllTeam(gameInitiator is WaitingArenaInitiator ? playerId : null);

        var effects = PerkHelper.ExtractEffects(perks);
        var passives = playerData.Passive?.ConvertPassives(perks);

        if (passives is { Count: > 0 })
        {
            foreach (var effect in passives)
            {
                effects[effect] = null;
            }
        }

        if (matchCard.PlayerEffects is { Count: > 0 })
        {
            foreach (var effect in matchCard.PlayerEffects)
            {
                effects[effect] = null;
            }
        }

        newUnit.InitialEffects = newUnit.InitialEffects.AddRange(effects);

        var startingEffects = newUnit.InitialEffects.ToDictionary();
        foreach (var effect in updater.GetTeamEffects(playerInfo.Team)
                     .Where(e => newUnit.DoesEffectApply(e, playerInfo.Team)))
        {
            if (startingEffects.TryGetValue(effect.Key, out var value))
            {
                if (value.HasValue && (!effect.HasDuration || effect.TimestampEnd > value))
                {
                    startingEffects[effect.Key] = effect.TimestampEnd;
                }
            }
            else
            {
                startingEffects.Add(effect.Key, effect.TimestampEnd);
            }
        }
        newUnit.ActiveEffects = ConstEffectInfo.Convert(startingEffects);

        var deviceSlots = ClassPerkCatalogue.DeviceSlots(playerInfo.Hero, playerInfo.Perks);
        var updatedDevices = new Dictionary<int, DeviceData>();
        var equippedGroups = new HashSet<Key>();
        newUnit.DeviceLevels = new Dictionary<Key, int>(playerInfo.DeviceLevels ?? []);

        bool EquipDevice(int slot, Key key, bool fillingGap = false)
        {
            if (key.GetCard<CardDevice>() is not { } deviceCard) return false;
            var group = deviceCard.GroupKey != Key.None ? deviceCard.GroupKey : key;
            if (fillingGap && equippedGroups.Contains(group)) return false;

            var level = (byte)newUnit.DeviceLevels.GetValueOrDefault(deviceCard.GroupKey, 1);
            if (deviceCard.DeviceKeyAtLevel(level) is not { } itemKey) return false;
            var baseCost = itemKey.GetCard<Card>() switch
            {
                CardBlock block => block.BaseCost ?? 1,
                CardUnit unit => unit.BaseCost ?? 1,
                _ => (float?)null
            };
            if (!baseCost.HasValue) return false;

            var cost = newUnit.BuildCost(baseCost.Value);
            if (matchCard.DevicesLogic?.DeviceCostModifiers?.TryGetValue(key, out var modifier) is true)
                cost *= modifier;
            updatedDevices[slot] = new DeviceData { DeviceKey = key, TotalCost = cost, CostInc = 0 };
            newUnit.DeviceLevels.TryAdd(deviceCard.GroupKey, level);
            equippedGroups.Add(group);
            return true;
        }

        var selectedDevices = playerInfo.Devices?.ConvertDevices(perks);
        foreach (var (slot, key) in selectedDevices ?? [])
            if (slot >= 1 && slot <= deviceSlots)
                EquipDevice(slot, key);

        if (updatedDevices.Count < deviceSlots && !gameInitiator.IsMapEditor() &&
            !gameInitiator.IsPlayerSpectator(playerId) &&
            matchCard.Data?.Type is not (BaseTypes.MatchType.Tutorial or BaseTypes.MatchType.TimeTrial))
        {
            bool FillGap(int slot, Key candidate)
            {
                if (candidate == Key.None ||
                    !LoadoutRules.CanUseDeviceInSlot(playerInfo.Hero, candidate, slot, playerId)) return false;
                var converted = new Dictionary<int, Key> { [slot] = candidate }.ConvertDevices(perks);
                return converted.TryGetValue(slot, out var key) && EquipDevice(slot, key, fillingGap: true);
            }

            // Reserve each slot's authored default before picking alternatives for the remaining gaps.
            var defaults = CatalogueHelper.GetDefaultDevices(playerInfo.Hero) ?? [];
            foreach (var (slot, candidate) in defaults)
                if (!updatedDevices.ContainsKey(slot))
                    FillGap(slot, candidate);

            var classDevices = playerData.Class.GetCard<CardHeroClass>()?.AvailableDevices ?? [];
            for (var slot = 1; slot <= deviceSlots; slot++)
            {
                if (updatedDevices.ContainsKey(slot)) continue;
                var candidates = slot == 1 ? playerData.SpecialDevices ?? [] : classDevices;
                foreach (var candidate in candidates)
                    if (FillGap(slot, candidate)) break;
            }
        }

        var abilityCard =
            Databases.Catalogue.GetCard<CardAbility>(
                playerData.ActiveAbilityKey.ConvertAbility(perks));

        foreach (var ammo in newUnit.Gears.SelectMany(gear => gear.Ammo))
        {
            ammo.Mag = ammo.MagSize;
            ammo.Pool = ammo.PoolSize;
        }

        Dictionary<Key, List<Ammo>> updateAmmo = [];
        foreach (var gear in newUnit.Gears)
        {
            var ammo = gear.Ammo
                .Select(ammo => new Ammo { Index = ammo.AmmoIndex, Mag = ammo.Mag, Pool = ammo.Pool }).ToList();
            updateAmmo.Add(gear.Key, ammo);
        }

        var initUpdate = new UnitUpdate
        {
            Team = playerInfo.Team,
            Health = unitCard.Health?.Health != null
                ? newUnit.UnitMaxHealth(unitCard.Health.Health.MaxHealth)
                : null,
            Forcefield = unitCard.Health?.Forcefield != null
                ? newUnit.UnitMaxForcefield(unitCard.Health.Forcefield.MaxAmount)
                : null,
            Shield = unitCard.Health?.Health?.Shield,
            Ammo = updateAmmo,
            MovementActive = false,
            CurrentGear = newUnit.Gears[0].Key,
            Ability = abilityCard?.Key,
            AbilityCharges = abilityCard?.Charges?.MaxCharges,
            AbilityChargeCooldownEnd = 0,
            // Never allow a mode/custom starting value to create a player above
            // the authoritative cap. Conquest supplies its CDB map override here.
            Resource = Math.Min(initialResourceOverride ?? gameInitiator.GetResourceAmount(), updater.GetResourceCap()),
            Effects = newUnit.ActiveEffects.ToInfoDictionary(),
            Devices = selectedDevices != null || updatedDevices.Count > 0 ? updatedDevices : null
        };

        newUnit.UpdateData(initUpdate);
        return newUnit;
    }
}
