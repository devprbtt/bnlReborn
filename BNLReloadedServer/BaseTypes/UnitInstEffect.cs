using System.Numerics;
using BNLReloadedServer.Database;
using BNLReloadedServer.Logging;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;

namespace BNLReloadedServer.BaseTypes;

public partial class Unit
{
    private const float MaxMiningInstantHeal = 35f;

    public ImpactData CreateImpactDataExact(Vector3? insidePoint = null, Vector3? shotPos = null, Vector3s? normal = null,
        bool crit = false, Key? sourceKey = null, uint? casterId = null, uint? casterPlayerId = null) =>
        new()
        {
            InsidePoint = insidePoint ?? GetExactPosition(),
            Normal = normal ?? Vector3s.Zero,
            CasterUnitId = casterId ?? Id,
            CasterPlayerId = casterPlayerId ?? OwnerPlayerId,
            SourceKey = sourceKey ?? (UnitCard?.KillscoreIcon?.Length is > 0 ? Key : CatalogueHelper.DefaultSource),
            ShotPos = shotPos ?? GetExactPosition(),
            Crit = crit,
            DamageCredit = DamageCredit
        };

    public ImpactData CreateImpactData(Vector3? insidePoint = null, Vector3? shotPos = null, Vector3s? normal = null,
        bool crit = false, Key? sourceKey = null, uint? casterId = null, uint? casterPlayerId = null) =>
        new()
        {
            InsidePoint = insidePoint ?? GetMidpoint(),
            Normal = normal ?? Vector3s.Zero,
            CasterUnitId = casterId ?? Id,
            CasterPlayerId = casterPlayerId ?? OwnerPlayerId,
            SourceKey = sourceKey ?? (UnitCard?.KillscoreIcon?.Length is > 0 ? Key : CatalogueHelper.DefaultSource),
            ShotPos = shotPos ?? GetMidpoint(),
            Crit = crit,
            DamageCredit = DamageCredit
        };

    public ImpactData CreateBlankImpactData() =>
        new()
        {
            InsidePoint = GetMidpoint(),
            Normal = Vector3s.Zero,
            ShotPos = GetMidpoint(),
            Crit = false
        };

    // Reborn heal attribution. Every heal on a player that has a player behind it (a hero, its projectile, or
    // the heal station or block it placed) sends an impact without a card naming that player as caster, the
    // healed player as the only hit unit, and the amount in ShotPos.X, so clients can show who is healing
    // them and how much, with several healers at once. A heal from a unit with no player behind it (a heal
    // station placed with the map, or one whose builder has left) names that unit as caster with no player,
    // so clients can show its icon. Released clients
    // ignore card-less impacts on players: every hit handler requires an impact card. Heals whose source is
    // the healed player itself name that player. SourceKey distinguishes individual self-heal icons.
    public static Unit? HealCredit(EffectSource? source, Unit? healerPlayer, Unit healed)
    {
        if (healed.PlayerId is null || source is UnitSource { Unit.PickupUnitData: not null }) return null;
        if (source is UnitSource { Unit: var self } && self.Id == healed.Id) return healed;
        if (healerPlayer is { PlayerId: not null }) return healerPlayer;
        return source is UnitSource { Unit: { PlayerId: null } unowned } ? unowned : null;
    }

    public static bool IsHealAttribution(EffectSource? source, Unit? healerPlayer, Unit healed) =>
        HealCredit(source, healerPlayer, healed) is not null;

    public void SendHealAttribution(Unit credit, float amount, Key? sourceKey, float? scoreAmount = null, string? healingReason = null, EffectSource? origin = null)
    {
        if (amount <= 0) return;
        RecordHealCredit(credit, amount, sourceKey, scoreAmount, healingReason);
        if (origin is UnitSource { Unit.UnitCard.Id: "unit_projectile_djinn_heavy_orb" or "unit_projectile_djinn_heavy_orb_speed_ball" })
            SendHealIndicator(credit, amount, sourceKey, GenieHealingAura, OrbSlot);
        else
            SendHealIndicator(credit, amount, sourceKey);
    }

    private void RecordHealCredit(Unit credit, float amount, Key? sourceKey, float? scoreAmount, string? healingReason)
    {
        if (PlayerId != null && credit.PlayerId is { } creditId)
            _updater.OnPlayerHealing?.Invoke(creditId, sourceKey ?? credit.Key, healingReason, amount);
        if (credit.PlayerId != null && PlayerId != null && credit.PlayerId != PlayerId &&
            credit.Team == Team && Team != TeamType.Neutral)
            credit.ReportActionScore(ScoreSourceId(sourceKey).StartsWith("ability_eliza_miracle_cure", StringComparison.Ordinal) ? "Miracle cure" : "Healing", scoreAmount ?? amount, GetMidpoint(), Id);
    }

    // A station supersedes both slots. Kill Thrill and Genie orbs can coexist.
    private const uint ThrillSlot = 1, OrbSlot = 2;
    private void SendHealIndicator(Unit credit, float amount, Key? sourceKey, Key? effect = null, uint slots = 0)
    {
        // Two exact 16-bit halves. Y=0 is reserved for independent, instantaneous heals.
        var shot = new Vector3(amount, 0, 0);
        if (effect is { } group) shot = new Vector3(amount, 1 + (group.Hash >> 16) + (slots << 16), group.Hash & 0xffff);
        _updater.OnImpactOccur(GetMidpoint(), shot, false, credit, sourceKey, null, [Id]);
    }

    // Keep the displayed origin stable when another aura joins an existing effect.
    private Dictionary<Key, uint>? _regenIndicators;

    // Splits one regeneration tick across every active regeneration effect by its rate, and each effect's
    // share evenly across the players whose auras or abilities applied it (two heal stations, or a station
    // and Trondson's regen, each get their part).
    private void AttributeRegen(BuffType buffKey, float healAmount, float enemyDamageCredit)
    {
        var shares = RegenShares(buffKey)
            .Select(s => (s.Effect, s.Source, Weight: this.HealthGainAmount(s.Weight, StationHealing.IsStation(s.Source) ? 1 : 0)))
            .ToList();
        var total = shares.Sum(s => s.Weight);
        if (total <= 0) return;
        _regenIndicators ??= new();
        foreach (var group in shares.GroupBy(s => s.Effect))
        {
            var slots = group.Key == CatalogueHelper.KillThrillRegenKey ? ThrillSlot : 0u;
            if (group.Key == CatalogueHelper.GenericRegenKey)
            {
                if (HasHealthStationRegen()) slots = ThrillSlot | OrbSlot;
                else if (ActiveEffects.Any(e => e.Key == CatalogueHelper.PickupRegenKey)) slots = ThrillSlot;
            }
            Unit? shown = null;
            Key? shownKey = null;
            var displayedAmount = 0f;
            _regenIndicators.TryGetValue(group.Key, out var previous);
            foreach (var (_, source, weight) in group)
            {
                var share = healAmount * weight / total;
                var healer = source?.Impact?.CasterPlayerId is { } playerId ? _updater.GetPlayerFromPlayerId(playerId) : null;
                var credit = HealCredit(source, healer, this);
                Healed(share, source, credit, enemyDamageCredit * weight / total);
                if (credit == null && source is UnitSource { Unit.PickupUnitData: not null } pickup)
                {
                    // No score credit for pickups. Their HUD attribution still replaces suppressed regen.
                    displayedAmount += share;
                    if (shown == null || pickup.Unit.Id == previous) shown = pickup.Unit;
                }
                if (source != null && credit != null)
                {
                    var sourceKey = source.Impact?.SourceKey;
                    if (sourceKey == null || sourceKey == CatalogueHelper.DefaultSource)
                        sourceKey = (source as UnitSource)?.Unit.Key;
                    if (share <= 0) continue;
                    RecordHealCredit(credit, share, sourceKey, enemyDamageCredit * weight / total, null);
                    ApplyBrainsRecovery(share, source, healer ?? credit);
                    displayedAmount += share;
                    if (shown == null || credit.Id == previous)
                    {
                        shown = credit;
                        shownKey = sourceKey;
                    }
                }
            }
            if (shown == null || displayedAmount <= 0) continue;
            _regenIndicators[group.Key] = shown.Id;
            SendHealIndicator(shown, displayedAmount, shownKey, group.Key, slots);
        }
    }

    // Brains II: every regeneration tick from a Brains healer counts as their healing landing, full health or not.
    private void SupplyLineFromRegen(BuffType buffKey)
    {
        foreach (var (_, source, _) in RegenShares(buffKey))
        {
            if (source is null) continue;
            var healer = source.Impact?.CasterPlayerId is { } playerId ? _updater.GetPlayerFromPlayerId(playerId) : null;
            if (HealCredit(source, healer, this) is { } credit) ApplySupplyLine(source, healer ?? credit);
        }
    }

    private List<(Key Effect, EffectSource? Source, float Weight)> RegenShares(BuffType buffKey)
    {
        var shares = new List<(Key Effect, EffectSource? Source, float Weight)>();
        foreach (var effect in ActiveEffects)
        {
            // Match ExtractBuffs: suppressed regeneration contributes neither a tick nor an indicator.
            if (buffKey == BuffType.HealthRegen && effect.Key == CatalogueHelper.KillThrillRegenKey &&
                HasPickupOrStationRegen(ActiveEffects.Select(e => e.Key).ToList())) continue;
            if (effect.Card?.Effect is not ConstEffectBuff { Buffs: { } buffs } ||
                !buffs.TryGetValue(buffKey, out var rate) || rate <= 0)
            {
                continue;
            }

            var sources = _effectSources.GetValueOrDefault(effect.Key);
            // Keep origins separate even for one owner: station and hero healing have different perk eligibility.
            var byPlayer = sources is { Count: > 0 }
                ? sources.GroupBy(s => (s.Impact?.CasterPlayerId,
                        Unit: s is UnitSource u ? (long)u.Unit.Id : -1L,
                        Block: s is BlockSource b ? b.Position : (Vector3s?)null))
                    .Select(g => (EffectSource?)g.First()).ToList()
                : [null];
            foreach (var source in byPlayer)
            {
                shares.Add((effect.Key, source, rate / byPlayer.Count));
            }
        }
        return shares;
    }

    public void ApplyBuffEffects(float multiplier)
    {
        var unitUpdate = new UnitUpdate();
        var hasUpdate = false;
        var healthType = UnitCard?.Health?.Health?.HealthType;
        foreach (var (buffKey, value) in _buffs)
        {
            // Buff * multiplier
            switch (buffKey, healthType)
            {
                case (BuffType.ResourceProduction, _):
                    AddResource(value * multiplier, ResourceType.General, unitUpdate);
                    hasUpdate = hasUpdate || unitUpdate.Resource != null;
                    break;

                case (BuffType.HealthRegen, _):
                    var regenShares = RegenShares(buffKey);
                    var totalRegen = regenShares.Sum(s => s.Weight);
                    var stationShare = totalRegen > 0
                        ? regenShares.Where(s => StationHealing.IsStation(s.Source)).Sum(s => s.Weight) / totalRegen
                        : 0;
                    var healAmount = AddHealth(value * multiplier, unitUpdate, out var repairCredit, stationShare);
                    if (PlayerId is not null && value > 0)
                    {
                        SupplyLineFromRegen(buffKey);
                    }

                    if (healAmount > 0)
                    {
                        if (PlayerId is not null)
                        {
                            AttributeRegen(buffKey, healAmount, repairCredit);
                            hasUpdate = hasUpdate || unitUpdate.Health != null;
                            break;
                        }

                        var healSource = ActiveEffects.Find(e =>
                        {
                            var eCard = e.Card;
                            return eCard.Effect is ConstEffectBuff { Buffs: not null } eff &&
                                   eff.Buffs.ContainsKey(buffKey);
                        });

                        if (healSource is not null)
                        {
                            var sourceList = _effectSources.GetValueOrDefault(healSource.Key);
                            if (sourceList is { Count: > 0 })
                            {
                                var hSource = sourceList.First();
                                Healed(healAmount, hSource,
                                    hSource.Impact?.CasterPlayerId is not null
                                        ? _updater.GetPlayerFromPlayerId(hSource.Impact.CasterPlayerId.Value)
                                        : null, PlayerId is not null ? 0 : repairCredit);
                            }
                        }

                    }
                    hasUpdate = hasUpdate || unitUpdate.Health != null;
                    break;

                case (BuffType.ForcefieldRegen, _):
                    AddForcefield(value * multiplier, unitUpdate);
                    hasUpdate = hasUpdate || unitUpdate.Forcefield != null;
                    break;

                case (BuffType.AmmoRegen, _):
                    var ammoShares = RegenShares(buffKey);
                    var ammoTotal = ammoShares.Sum(s => s.Weight);
                    var ammoStationShare = ammoTotal > 0
                        ? ammoShares.Where(s => StationHealing.IsStation(s.Source)).Sum(s => s.Weight) / ammoTotal
                        : 0;
                    var supplied = AddAmmo(value * multiplier, unitUpdate, ammoStationShare);
                    if (supplied > 0)
                    {
                        var shares = ammoShares.Select(s => (s.Source,
                            Weight: this.AmmoGainAmount(s.Weight, StationHealing.IsStation(s.Source) ? 1 : 0))).ToList();
                        var total = shares.Sum(s => s.Weight);
                        foreach (var (ammoSource, weight) in shares)
                            if (total > 0) ReportAmmoSupply(ammoSource, supplied * weight / total);
                    }
                    hasUpdate = hasUpdate || unitUpdate.Ammo != null;
                    break;

                case (BuffType.Bleeding, HealthType.Player or HealthType.World):
                case (BuffType.Burning, HealthType.Player):
                case (BuffType.Poisoned, HealthType.Player):
                case (BuffType.Decay, HealthType.World):
                    var effectSource = ActiveEffects.Find(e =>
                    {
                        var eCard = e.Card;
                        return eCard.Effect is ConstEffectBuff { Buffs: not null } eff &&
                               eff.Buffs.ContainsKey(buffKey);
                    });

                    EffectSource? source = null;
                    if (effectSource is not null)
                    {
                        source = _effectSources.GetValueOrDefault(effectSource.Key)?.FirstOrDefault();
                    }

                    TakeDamage(value * multiplier, source, unitUpdate);
                    hasUpdate = hasUpdate || unitUpdate.Health != null || unitUpdate.Forcefield != null || unitUpdate.Ammo != null;
                    break;
            }
        }

        if (hasUpdate)
        {
            UpdateData(unitUpdate);
        }
    }

    private float AddAmmo(float amount, UnitUpdate update, float stationShare = 0)
    {
        if (Gears.Count == 0 || amount <= 0) return 0;
        var ammoUpdate = new Dictionary<Key, List<Ammo>>();
        var sendUpdate = false;
        var ammoRestored = 0.0f;
        foreach (var gear in Gears)
        {
            if (gear.Card.Ammo is not { } ammoData) continue;
            ammoUpdate.Add(gear.Key, []);
            for (var i = 0; i < gear.Ammo.Count; i++)
            {
                var gearAmmo = gear.Ammo[i];
                ammoUpdate[gear.Key].Add(new Ammo
                { Index = gearAmmo.AmmoIndex, Pool = gearAmmo.Pool });
                if (gearAmmo.Pool >= gearAmmo.PoolSize) continue;
                if (ammoData[i].Pool is not { } pool) continue;
                var newPool = Math.Min(float.FusedMultiplyAdd(this.AmmoGainAmount(amount, stationShare), pool.BaseRegen, gearAmmo.Pool),
                    gearAmmo.PoolSize);
                ammoUpdate[gear.Key][i].Pool = newPool;
                ammoRestored += newPool - gearAmmo.Pool;
                sendUpdate = true;
            }
        }

        if (sendUpdate)
        {
            update.Ammo = ammoUpdate;
        }

        return ammoRestored;
    }

    public void AddAmmo(float amount, EffectSource? source = null)
    {
        var update = new UnitUpdate();
        var supplied = AddAmmo(amount, update, StationHealing.IsStation(source) ? 1 : 0);
        ReportAmmoSupply(source, supplied);
        if (update.Ammo != null)
        {
            UpdateData(update);
        }
    }

    private float AddAmmoPercent(float percentage, UnitUpdate update, bool useCurrentCapacity = false)
    {
        if (Gears.Count == 0 || percentage <= 0) return 0;
        var ammoUpdate = new Dictionary<Key, List<Ammo>>();
        var sendUpdate = false;
        float supplied = 0;
        foreach (var gear in Gears)
        {
            if (gear.Card.Ammo is not { } ammoData) continue;
            ammoUpdate.Add(gear.Key, []);
            for (var i = 0; i < gear.Ammo.Count; i++)
            {
                var gearAmmo = gear.Ammo[i];
                ammoUpdate[gear.Key].Add(new Ammo
                { Index = gearAmmo.AmmoIndex, Pool = gearAmmo.Pool });
                if (gearAmmo.Pool >= gearAmmo.PoolSize) continue;
                if (ammoData[i].Pool is not { } pool) continue;
                ammoUpdate[gear.Key][i].Pool =
                    Math.Min(float.FusedMultiplyAdd(percentage, useCurrentCapacity ? gearAmmo.PoolSize : pool.PoolSize, gearAmmo.Pool), gearAmmo.PoolSize);
                supplied += (ammoUpdate[gear.Key][i].Pool ?? gearAmmo.Pool) - gearAmmo.Pool;
                sendUpdate = true;
            }
        }

        if (sendUpdate)
        {
            update.Ammo = ammoUpdate;
        }
        return supplied;
    }

    public void AddAmmoPercent(float percentage, EffectSource? source = null)
    {
        var update = new UnitUpdate();
        var supplied = AddAmmoPercent(percentage, update);
        ReportAmmoSupply(source, supplied);
        if (update.Ammo != null)
        {
            UpdateData(update);
        }
    }

    private void TakeAmmo(float amount, bool fromMag, UnitUpdate update)
    {
        if (Gears.Count == 0 || _currentGearIndex == -1) return;
        var currentGear = GetGearByIndex(_currentGearIndex);
        if (currentGear?.Card.Ammo is null) return;
        var ammoUpdate = new Dictionary<Key, List<Ammo>> { { currentGear.Key, [] } };
        var sendUpdate = false;
        for (var i = 0; i < currentGear.Ammo.Count; i++)
        {
            var gearAmmo = currentGear.Ammo[i];
            var fromPool = !fromMag || !gearAmmo.IsMag;
            ammoUpdate[currentGear.Key].Add(new Ammo { Index = gearAmmo.AmmoIndex, Mag = gearAmmo.Mag, Pool = gearAmmo.Pool });
            switch (fromPool)
            {
                case true when gearAmmo.Pool == 0:
                case false when gearAmmo.Mag == 0:
                    continue;
                case true:
                    {
                        ammoUpdate[currentGear.Key][i].Pool = Math.Max(gearAmmo.Pool - amount, 0);
                        break;
                    }
                default:
                    ammoUpdate[currentGear.Key][i].Mag = Math.Max(gearAmmo.Mag - amount, 0);
                    break;
            }

            sendUpdate = true;
        }

        if (sendUpdate)
        {
            update.Ammo = ammoUpdate;
        }
    }

    public void TakeAmmo(float amount, bool fromMag)
    {
        var update = new UnitUpdate();
        TakeAmmo(amount, fromMag, update);
        if (update.Ammo != null)
        {
            UpdateData(update);
        }
    }

    private void AddResource(float amount, ResourceType source, UnitUpdate update)
    {
        var currResource = update.Resource ?? Resource;
        var buffedAmount = this.ResourceGainAmount(amount, source);
        if (source == ResourceType.Mining)
        {
            var digHpBuff = buffedAmount * GetBuff(BuffType.MiningHealthRefill);
            if (digHpBuff > 0.0f)
            {
                var restored = AddHealth(digHpBuff, update, out _, maxHeal: MaxMiningInstantHeal);
                UpdateStat(ScoreType.MiningHealthRestored, restored);
                if (restored > 0 && PlayerId is { } miner)
                {
                    // Mining can also come from Heigh Ho. Only label known sources.
                    var perk = this.ActiveGainBonus(new Key("effect_perk_dig_that_health_and_ammo_pos"), BuffType.MiningHealthRefill);
                    var song = this.ActiveGainBonus(new Key("effect_hero_trondson_heigh_ho_buff"), BuffType.MiningHealthRefill);
                    var perkShare = perk > 0 ? restored * (perk / (perk + Math.Max(0, song))) : 0;
                    if (perkShare > 0)
                        SendHealAttribution(this, perkShare, new Key("perk_off_dig_that_health_and_ammo"), healingReason: "Health restored by mining");
                    if (song > 0)
                        SendHealAttribution(this, restored - perkShare, new Key("ability_trondson_heigh_ho"), healingReason: "Health restored by mining");
                    else if (perkShare == 0)
                        _updater.OnPlayerHealing?.Invoke(miner, null, "Health restored by mining", restored);
                }
            }

            var digAmmoBuff = buffedAmount * GetBuff(BuffType.MiningAmmoRefill);
            if (digAmmoBuff > 0.0f)
            {
                UpdateStat(ScoreType.MiningAmmoRestored, AddAmmo(digAmmoBuff, update));
            }
        }
        if (buffedAmount == 0 || (buffedAmount > 0 && currResource >= _updater.GetResourceCap()) || (buffedAmount < 0 && currResource <= 0)) return;

        var resourceAmount = float.Min(buffedAmount + currResource, _updater.GetResourceCap());
        update.Resource = resourceAmount;

        EarnedResource(resourceAmount - currResource, source is ResourceType.Mining);
    }

    public void AddResource(float amount, ResourceType source)
    {
        var update = new UnitUpdate();
        AddResource(amount, source, update);
        if (update.Resource != null || update.Ammo != null || update.Health != null)
        {
            UpdateData(update);
        }
    }

    private void RemoveResources(float amount, UnitUpdate update)
    {
        var currResource = update.Resource ?? Resource;
        if (amount > 0)
        {
            update.Resource = float.Max(0, currResource - amount);
        }
    }

    public void RemoveResources(float amount)
    {
        var update = new UnitUpdate();
        RemoveResources(amount, update);
        if (update.Resource != null)
        {
            UpdateData(update);
        }
    }

    private float AddHealth(float amount, UnitUpdate update) => AddHealth(amount, update, out _);

    private float AddHealth(float amount, UnitUpdate update, out float repairCredit, float stationShare = 0,
        float maxHeal = float.PositiveInfinity)
    {
        repairCredit = 0;
        var currHealth = update.Health ?? _health;
        if (amount <= 0 || UnitCard?.Health?.Health is not { } health || currHealth >= this.UnitMaxHealth(health.MaxHealth)) return 0;

        var maxHealth = this.UnitMaxHealth(health.MaxHealth);
        var healing = MathF.Min(this.HealthGainAmount(amount, stationShare), maxHeal);
        var newHealth = MathF.Min(currHealth + healing, maxHealth);
        update.Health = newHealth;
        var restored = newHealth - currHealth;
        repairCredit = repairDamageCredit.Consume(restored, Team);
        if (restored > 0 && PlayerId is { } player && _updater.OnPlayerHealing is { } record)
            RecordPerkHealing(player, record, amount, stationShare, MathF.Min(maxHealth - currHealth, maxHeal), restored);
        return restored;
    }

    private static readonly Key HealthScavengerKey = new("effect_perk_health_scavenger_pos");

    private void RecordPerkHealing(uint player, Action<uint, Key?, string?, float> record, float amount,
        float stationShare, float cap, float restored)
    {
        var scavenger = this.ActiveGainBonus(HealthScavengerKey, BuffType.HealthGain);
        var restock = stationShare > 0 ? this.ActiveGainBonus(StationHealing.FastRestockKey, BuffType.HealthGain) : 0;
        if (scavenger <= 0 && restock <= 0) return;

        var normalGain = GetBuff(BuffType.HealthGain);
        // Reuse buff stacking so the baseline also respects heal reductions and the gain floor.
        var withoutScavenger = scavenger > 0
            ? ExtractBuffs(ActiveEffects.Select(effect => effect.Key).Where(key => key != HealthScavengerKey))
                .GetValueOrDefault(BuffType.HealthGain)
            : normalGain;
        float Capped(float gain, float station) =>
            MathF.Min(BuffHelper.ApplySourceGain(amount, gain, station, stationShare), cap);

        var baseline = Capped(withoutScavenger, 0);
        var extra = MathF.Max(0, restored - baseline);
        if (extra <= 0) return;

        // When the cap clips overlapping bonuses, average the two possible application orders.
        // This credits baseline healing first and never counts the clipped HP twice.
        var fromScavenger = scavenger <= 0 ? 0 : restock <= 0 ? extra : Math.Clamp(
            ((Capped(normalGain, 0) - baseline) + (restored - Capped(withoutScavenger, restock))) / 2f, 0, extra);
        if (fromScavenger > 0) record(player, null, "perk:Health Scavenger", fromScavenger);
        if (restock > 0 && extra > fromScavenger) record(player, null, "perk:Fast Restock", extra - fromScavenger);
    }

    public float AddHealth(float amount) => AddHealth(amount, out _);

    public float AddHealth(float amount, out float repairCredit, EffectSource? source = null)
    {
        var update = new UnitUpdate();
        var healAmount = AddHealth(amount, update, out repairCredit, StationHealing.IsStation(source) ? 1 : 0);
        if (update.Health != null)
        {
            UpdateData(update);
        }

        return healAmount;
    }

    private void AddForcefield(float amount, UnitUpdate update)
    {
        var currForcefield = update.Forcefield ?? _forcefield;
        if (amount <= 0 || UnitCard?.Health?.Forcefield is not { } forcefield || currForcefield >= this.UnitMaxForcefield(forcefield.MaxAmount)) return;

        update.Forcefield = MathF.Min(currForcefield + amount, this.UnitMaxForcefield(forcefield.MaxAmount));
    }

    public void AddForcefield(float amount)
    {
        var update = new UnitUpdate();
        AddForcefield(amount, update);
        if (update.Forcefield != null)
        {
            UpdateData(update);
        }
    }

    private void AddSupplies(float amount, UnitUpdate update)
    {
        if (amount <= 0) return;
        var hpBuff = amount * GetBuff(BuffType.SupplyHealth);
        if (hpBuff > 0.0f)
        {
            AddHealth(hpBuff, update);
        }

        var forceBuff = amount * GetBuff(BuffType.SupplyForcefield);
        if (forceBuff > 0.0f)
        {
            AddForcefield(forceBuff, update);
        }

        var ammoBuff = amount * GetBuff(BuffType.SupplyAmmo);
        if (ammoBuff > 0.0f)
        {
            AddAmmo(ammoBuff, update);
        }
    }

    public void AddSupplies(float amount)
    {
        var update = new UnitUpdate();
        AddSupplies(amount, update);
        if (update.Health != null || update.Forcefield != null || update.Ammo != null)
        {
            UpdateData(update);
        }
    }

    private void TakeDamage(float amount, EffectSource? source, UnitUpdate update)
    {
        // Periodic debuff damage must respect the same spawn immunity as direct hits.
        if (ConquestDamageBlocked?.Invoke() == true || !IsHealth || IsDead || HasSpawnProtection || GetBuff(BuffType.Invulnerability) > 0) return;

        var currHealth = update.Health ?? _health;
        var newHealth = Math.Max(0.0f, currHealth - ApplyPickupShield(amount));
        update.Health = newHealth;
        var actualDamage = DamageAccounting.Removed(currHealth, newHealth);
        RecordRepairDamage(actualDamage, ScoreSourcePlayer(source)?.Team ?? (source as UnitSource)?.Unit.Team);
        // Buff damage (bleed, burn, poison, decay) keeps the inflicting hit's attribution, but a tick is not a new hit.
        var impact = source?.Impact?.AsPeriodicEffect() ?? new ImpactData
        {
            InsidePoint = GetMidpoint(),
            Normal = Vector3s.Zero,
            CasterUnitId = null,
            CasterPlayerId = null,
            Impact = null,
            SourceKey = null,
            HitUnits = [Id],
            ShotPos = GetMidpoint(),
            Crit = false
        };

        if (actualDamage > 0)
        {
            _updater.OnUnitDamaged(this, actualDamage, impact);
        }

        if ((update.Health ?? _health) <= 0.0f)
        {
            Killed(impact, false, update);
        }
    }

    private void TakeDamage(DamageData damage, ImpactData impact, bool splash, Unit? attacker, TeamType? attackingTeam, UnitUpdate update)
    {
        if (ConquestDamageBlocked?.Invoke() == true || !IsHealth || IsDead) return;
        if ((!damage.IgnoreInvincibility && GetBuff(BuffType.Invulnerability) > 0) ||
            ((((UnitCard?.Health?.Health?.MeleeOnly ?? false) && !damage.Melee) ||
            ((UnitCard?.Health?.Health?.MiningOnly ?? false) && !damage.Mining) ||
            UnitCard?.Data?.Type is UnitType.DamageCapture) && !damage.IgnoreDefences) || HasSpawnProtection)
        {
            return;
        }

        var attTeam = attackingTeam ?? attacker?.Team;

        float dmg;
        switch (UnitCard?.Health?.Health?.HealthType)
        {
            case HealthType.Player:
                if (attacker?.OwnerPlayerId == PlayerId && attTeam == Team)
                {
                    if (damage.IgnoreDefences)
                    {
                        dmg = damage.SelfDamage;
                    }
                    else if (splash)
                    {
                        dmg = this.SplashDamageTaken(damage.SelfDamage);
                    }
                    else
                    {
                        dmg = this.DamageTaken(damage.SelfDamage);
                    }
                }
                else if (attTeam == Team)
                {
                    if (damage.IgnoreDefences)
                    {
                        dmg = damage.FriendDamage;
                    }
                    else if (splash)
                    {
                        dmg = this.SplashDamageTaken(damage.FriendDamage);
                    }
                    else
                    {
                        dmg = this.DamageTaken(damage.FriendDamage);
                    }
                }
                else
                {
                    if (damage.IgnoreDefences)
                    {
                        dmg = damage.EnemyDamage;
                    }
                    else if (splash)
                    {
                        dmg = this.SplashDamageTaken(damage.EnemyDamage);
                    }
                    else
                    {
                        dmg = this.DamageTaken(damage.EnemyDamage);
                    }
                }
                break;
            case HealthType.World:
                if (attacker?.Id != Id && attTeam == Team)
                {
                    if (damage.IgnoreDefences)
                    {
                        dmg = damage.TeamDeviceDamage;
                    }
                    else if (splash)
                    {
                        dmg = this.SplashDamageTaken(damage.TeamDeviceDamage);
                    }
                    else
                    {
                        dmg = this.DamageTaken(damage.TeamDeviceDamage);
                    }
                }
                else
                {
                    if (damage.IgnoreDefences)
                    {
                        dmg = damage.EnemyDeviceDamage;
                    }
                    else if (splash)
                    {
                        dmg = this.SplashDamageTaken(damage.EnemyDeviceDamage);
                    }
                    else
                    {
                        dmg = this.DamageTaken(damage.EnemyDeviceDamage);
                    }
                }
                break;
            case HealthType.Objective:
                if (attTeam == Team)
                {
                    if (damage.IgnoreDefences)
                    {
                        dmg = damage.TeamObjectiveDamage;
                    }
                    else if (splash)
                    {
                        dmg = this.SplashDamageTaken(damage.TeamObjectiveDamage);
                    }
                    else
                    {
                        dmg = this.DamageTaken(damage.TeamObjectiveDamage);
                    }
                }
                else
                {
                    if (damage.IgnoreDefences)
                    {
                        dmg = damage.EnemyObjectiveDamage;
                    }
                    else if (splash)
                    {
                        dmg = this.SplashDamageTaken(damage.EnemyObjectiveDamage);
                    }
                    else
                    {
                        dmg = this.DamageTaken(damage.EnemyObjectiveDamage);
                    }
                }
                break;
            default:
                return;
        }

        dmg = Math.Max(dmg - UnitCard.Health.Health.Toughness, 0.0f);
        if (!damage.IgnoreDefences) dmg = ApplyPickupShield(dmg);
        if (dmg <= 0)
        {
            return;
        }

        (float Health, float Forcefield, float Shield) status = (update.Health ?? _health,
            update.Forcefield ?? _forcefield, update.Shield ?? _shield);

        switch (status, damage)
        {
            case ({ Forcefield: > 0 }, _):
                var currForcefield = status.Forcefield;
                var newForcefield = Math.Max(0.0f, currForcefield - dmg);
                update.Forcefield = newForcefield;
                var forceDmg = currForcefield - newForcefield;
                _updater.OnUnitDamaged(this, forceDmg, impact);
                if (forceDmg > 0 && UnitCard?.Health?.Forcefield is { } forcefield)
                {
                    _rechargeForcefieldTime = DateTimeOffset.Now.AddSeconds(update.Forcefield > 0
                        ? forcefield.HitRechargeDelay
                        : forcefield.EmptyRechargeDelay);
                }
                break;

            case ({ Shield: > 0 }, { IgnoreDefences: false }):
                var currShield = status.Shield;
                var newShield = Math.Max(0.0f, currShield - dmg);
                update.Shield = newShield;
                var actualShieldDamage = DamageAccounting.Removed(currShield, newShield);
                var actualHealthDamage = 0f;
                if (newShield <= 0)
                {
                    var curr2Health = status.Health;
                    var new2Health = Math.Max(0.0f, curr2Health - (dmg - (currShield - newShield)));
                    update.Health = new2Health;
                    actualHealthDamage = DamageAccounting.Removed(curr2Health, new2Health);
                    RecordRepairDamage(actualHealthDamage, attackingTeam ?? attacker?.Team);
                }
                var actualShieldAndHealthDamage = actualShieldDamage + actualHealthDamage;
                if (actualShieldAndHealthDamage > 0)
                {
                    _updater.OnUnitDamaged(this, actualShieldAndHealthDamage, impact);
                }

                if (_rechargeForcefieldTime is not null && UnitCard?.Health?.Forcefield is { } force)
                {
                    _rechargeForcefieldTime = DateTimeOffset.Now.AddSeconds(force.EmptyRechargeDelay);
                }
                break;

            case ({ Health: > 0 }, _):
                var currHealth = status.Health;
                var newHealth = Math.Max(0.0f, currHealth - dmg);
                update.Health = newHealth;
                var actualHealthOnlyDamage = DamageAccounting.Removed(currHealth, newHealth);
                RecordRepairDamage(actualHealthOnlyDamage, attackingTeam ?? attacker?.Team);
                if (actualHealthOnlyDamage > 0)
                {
                    _updater.OnUnitDamaged(this, actualHealthOnlyDamage, impact);
                }

                if (_rechargeForcefieldTime is not null && UnitCard?.Health?.Forcefield is { } frc)
                {
                    _rechargeForcefieldTime = DateTimeOffset.Now.AddSeconds(frc.EmptyRechargeDelay);
                }
                break;

            default:
                return;
        }

        if (impact.Impact != CatalogueHelper.AntimatterShieldImpact)
        {
            var selfImpact = CreateImpactData();
            foreach (var effect in ActiveEffects.GetEffectsOfType<ConstEffectOnDamageTaken>().Select(d => d.Effect).OfType<InstEffect>())
            {
                _updater.OnApplyInstEffect(GetSelfSource(selfImpact), [this], effect, selfImpact);
            }
        }
        else
        {
            impact.SourceKey = CatalogueHelper.AntimatterSource;
        }

        // Check if unit has died
        if (UnitCard?.Data is UnitDataBomb { TriggerOnDamage: true })
        {
            _bombTimeoutEnd = DateTimeOffset.Now;
            Killed(CreateBlankImpactData(), false, update);
        }
        else if ((update.Health ?? _health) <= 0.0f)
        {
            Killed(impact, damage.Mining, update);
        }
    }

    public void TakeDamage(float damage, EffectSource? source)
    {
        var update = new UnitUpdate();
        TakeDamage(damage, source, update);
        if (update.Health != null || update.Forcefield != null || update.Shield != null)
        {
            UpdateData(update);
        }
    }

    public void TakeDamage(DamageData damage, ImpactData impact, bool splash, Unit? attacker, TeamType? attackingTeam)
    {
        var update = new UnitUpdate();
        TakeDamage(damage, impact, splash, attacker, attackingTeam, update);
        if (update.Health != null || update.Forcefield != null || update.Shield != null)
        {
            UpdateData(update);
        }
    }

    private void Killed(ImpactData impact, bool mining, UnitUpdate update)
    {
        if (IsDead) return;
        var selfImpact = CreateImpactData();
        foreach (var effect in ActiveEffects.GetEffectsOfType<ConstEffectOnDeath>().Select(dth => dth.Effect).OfType<InstEffect>())
        {
            _updater.OnApplyInstEffect(GetSelfSource(selfImpact), [this], effect, selfImpact);
        }

        if (DamageCaptureEffect?.NearbyUnits is { Length: > 0 } && UnitCard?.Data is UnitDataDamageCapture
            { ZoneEffects.Count: > 0 } dataDamageCapture)
        {
            DamageCaptureEffect?.NearbyUnits.ToList().ForEach(u =>
                u.RemoveEffects(
                    dataDamageCapture.ZoneEffects.Select(e => new ConstEffectInfo(e)),
                    Team, GetSelfSource(selfImpact)));
        }

        OnDestroyed?.Invoke();
        _updater.OnUnitKilled(this, impact, mining);
        IsDead = true;
        PickupShieldUntil = 0;
        PickupShieldPercent = 0;
        LastMoveTime = null;

        // Death ends an active toggle just like cancellation/expiry. Consume it
        // now so fast respawns receive the cooldown, rather than a stale toggle.
        if (AbilityTriggered)
        {
            AbilityTriggered = false;
            AbilityTriggerTimeEnd = null;
            AbilityUsed(update);
        }

        if (IsActive && PlayerId != null)
        {
            TimeRespawning.Start();
        }

        if (IsHealth)
        {
            update.Health = 0.0f;
        }

        _returnOnRevive =
            ActiveEffects
                .Where(e => _effectSources.GetValueOrDefault(e.Key)?.Any(s => s is PersistOnDeathSource) ?? false)
                .ToDictionary(k => k, v => (PersistOnDeathSource)_effectSources[v.Key].First(f => f is PersistOnDeathSource));
        update.Effects = new Dictionary<Key, ulong?>();
        _effectSources.Clear();
    }

    public void Killed(ImpactData impact, bool mining = false)
    {
        var update = new UnitUpdate();
        Killed(impact, mining, update);
        UpdateData(update);
    }

    private void ChargeTesla(int chargeAmount, UnitUpdate update)
    {
        if (chargeAmount == 0 || TeslaUnitData is null) return;

        var oldCharges = _charges;
        _charges = int.Clamp(_charges + chargeAmount, 0, TeslaUnitData.MaxCharges);
        if (_charges == oldCharges) return;

        if (_charges == 0)
        {
            update.TeslaCharge = TeslaChargeType.NoCharge;
        }
        else if (_charges < TeslaUnitData.MaxCharges)
        {
            update.TeslaCharge = TeslaChargeType.SelfCharge;
        }
        else
        {
            update.TeslaCharge = TeslaChargeType.FullSelfCharge;
        }
    }

    public void ChargeTesla(int chargeAmount)
    {
        var update = new UnitUpdate();
        ChargeTesla(chargeAmount, update);
        if (update.TeslaCharge != null)
        {
            UpdateData(update);
        }
    }

    public void PickupTaken(Unit recipient)
    {
        CanPickUp = false;
        Killed(recipient.CreateImpactData(insidePoint: GetMidpoint(), shotPos: GetMidpoint()));
    }

    private void AbilityUsed(UnitUpdate update)
    {
        if (AbilityCard is not { Charges: not null } aCard) return;
        var currCharges = update.AbilityCharges ?? AbilityCharges;
        if (currCharges == 0) return;

        currCharges -= 1;
        UpdateStat(ScoreType.AbilityUsed, 1);

        update.AbilityCharges = currCharges;
        TimeTillNextAbilityCharge ??= ScheduleAbilityCooldown(aCard);
        if (update.AbilityCharges < aCard.Charges.MaxCharges)
        {
            update.AbilityChargeCooldownEnd = (ulong)TimeTillNextAbilityCharge.Value.ToUnixTimeMilliseconds();
        }
    }

    private DateTimeOffset ScheduleAbilityCooldown(CardAbility aCard)
    {
        _abilityCooldownMultiplier = this.AbilityCooldownMultiplier();
        return DateTimeOffset.Now.AddSeconds(this.AbilityCooldownTime(aCard.Charges!.ChargeCooldown));
    }

    public void AbilityUsed()
    {
        var update = new UnitUpdate();
        AbilityUsed(update);
        if (update.AbilityCharges != null)
        {
            UpdateData(update);
        }
    }

    private void AbilityChargeGained(UnitUpdate update)
    {
        if (AbilityCard is not { Charges: not null } aCard) return;
        update.AbilityCharges = Math.Min((update.AbilityCharges ?? AbilityCharges) + 1, aCard.Charges.MaxCharges);

        TimeTillNextAbilityCharge = update.AbilityCharges < aCard.Charges.MaxCharges
            ? ScheduleAbilityCooldown(aCard)
            : null;

        if (update.AbilityCharges < aCard.Charges.MaxCharges && TimeTillNextAbilityCharge.HasValue)
        {
            update.AbilityChargeCooldownEnd = (ulong)TimeTillNextAbilityCharge.Value.ToUnixTimeMilliseconds();
        }
    }

    public void AbilityChargeGained()
    {
        var update = new UnitUpdate();
        AbilityChargeGained(update);
        if (update.AbilityCharges != null)
        {
            UpdateData(update);
        }
    }

    public void SetTurretTarget(uint targetId)
    {
        var update = new UnitUpdate
        {
            TurretTargetId = targetId
        };

        UpdateData(update);
    }

    private void OnDisabled()
    {
        if (UnitCard?.Data is UnitDataPortal)
        {
            Log.Info(LogCat.Match,
                $"Portal disabled: id={Id}, key={Key}, owner={OwnerPlayerId?.ToString() ?? "null"}, " +
                $"linked={PortalLinked.LinkedPortalUnitId?.ToString() ?? "null"}, " +
                $"justTeleported={JustTeleported}, lastTeleport={LastTeleport?.ToString("O") ?? "null"}");
        }

        var enabledEffects = UnitCard?.EnabledEffects;

        if (enabledEffects is { Count: > 0 })
        {
            RemoveEffects(enabledEffects.Select(e => new ConstEffectInfo(e)), Team, null);
        }

        if (PortalLinked.LinkedPortalUnitId is not null)
        {
            _updater.LinkPortal(this, true);
        }

        _disabledTime = DateTimeOffset.Now;
        if (_bombTimeoutEnd is not null)
            _updater.OnUnitUpdate(this, new UnitUpdate { BombTimeoutEnd = 0UL });

    }

    private void OnReEnabled()
    {
        if (UnitCard?.Data is UnitDataPortal)
        {
            Log.Info(LogCat.Match,
                $"Portal re-enabled: id={Id}, key={Key}, owner={OwnerPlayerId?.ToString() ?? "null"}, " +
                $"linkedBefore={PortalLinked.LinkedPortalUnitId?.ToString() ?? "null"}, " +
                $"justTeleported={JustTeleported}, lastTeleport={LastTeleport?.ToString("O") ?? "null"}");
        }

        var enabledEffects = UnitCard?.EnabledEffects;

        if (enabledEffects is { Count: > 0 })
        {
            AddEffects(enabledEffects.Select(e => new ConstEffectInfo(e)), Team, null);
        }

        if (UnitCard?.Data is UnitDataPortal)
        {
            _updater.LinkPortal(this);
        }

        if (_bombTimeoutEnd is not null && _disabledTime is not null)
        {
            UpdateData(new UnitUpdate
            {
                BombTimeoutEnd = (ulong)(_bombTimeoutEnd.Value + (DateTimeOffset.Now - _disabledTime.Value))
                    .ToUnixTimeMilliseconds()
            });
            _disabledTime = null;
        }

    }

    private void OnConfused(Unit confuser)
    {
        OwnerPlayerId = confuser.OwnerPlayerId;
        var impact = CreateImpactData();
        var source = GetSelfSource(impact);

        foreach (var effect in UnitsInAuraSinceLastUpdate.Keys)
        {
            var unitList = UnitsInAuraSinceLastUpdate[effect];
            if (unitList.Length > 0)
            {
                if (effect.LeaveEffect != null)
                {
                    _updater.OnApplyInstEffect(source, unitList, effect.LeaveEffect, impact);
                }

                if (effect.ConstantEffects != null)
                {
                    unitList.ToList().ForEach(u =>
                        u.RemoveEffects(effect.ConstantEffects.Select(e => new ConstEffectInfo(e)),
                            Team, source));
                }
            }
            UnitsInAuraSinceLastUpdate[effect] = [];
        }

        WinningTeam = TeamType.Neutral;
        UpdateData(new UnitUpdate
        {
            Team = confuser.Team
        });
        _wasConfused = true;
        _everConfused = true;
    }

    private void OnUnconfused()
    {
        OwnerPlayerId = PermaOwnerPlayerId;
        var impact = CreateImpactData();
        var source = GetSelfSource(impact);

        foreach (var effect in UnitsInAuraSinceLastUpdate.Keys)
        {
            var unitList = UnitsInAuraSinceLastUpdate[effect];
            if (unitList.Length > 0)
            {
                if (effect.LeaveEffect != null)
                {
                    _updater.OnApplyInstEffect(source, unitList, effect.LeaveEffect, impact);
                }

                if (effect.ConstantEffects != null)
                {
                    unitList.ToList().ForEach(u =>
                        u.RemoveEffects(effect.ConstantEffects.Select(e => new ConstEffectInfo(e)),
                            Team, source));
                }
            }
            UnitsInAuraSinceLastUpdate[effect] = [];
        }


        WinningTeam = TeamType.Neutral;
        UpdateData(new UnitUpdate
        {
            Team = PermaTeam
        });
        _wasConfused = false;
    }

    private readonly Dictionary<uint,(Unit Origin,float Force)> _adminGravityPulls=new();
    public void SetAdminGravityPull(Unit origin,float force,bool enabled)
    {
        if(enabled) _adminGravityPulls[origin.Id]=(origin,force); else _adminGravityPulls.Remove(origin.Id);
        ReconcilePull();
    }

    private void ReconcilePull()
    {
        Unit? selected = null;
        float force = 0;
        // Prefer the strongest live effect, keeping the current source on ties.
        // Re-evaluate the entire set: removing a stance must not cancel a well.
        foreach (var info in ActiveEffects)
        {
            if (info.Card?.Effect is not ConstEffectPull pull ||
                !_effectSources.TryGetValue(info.Key, out var sources)) continue;
            foreach (var source in sources)
            {
                if (source is not UnitSource unitSource) continue;
                var candidate = unitSource.Unit;
                if (selected is null || pull.Force > force ||
                    (pull.Force == force && candidate.Id == _activePuller))
                {
                    selected = candidate;
                    force = pull.Force;
                }
            }
        }
        foreach(var entry in _adminGravityPulls.Values)
        {
            if(entry.Origin.IsDead || !entry.Origin.IsActive) continue;
            if(selected is null || entry.Force>force || (entry.Force==force && entry.Origin.Id==_activePuller))
            {selected=entry.Origin;force=entry.Force;}
        }
        if (selected is null)
        {
            if (_activePuller is null) return;
            _activePuller = null;
            _activePullForce = 0;
            _updater.OnPull(this, new ManeuverPull { Enabled = false });
            return;
        }
        if (_activePuller == selected.Id && _activePullForce == force) return;
        _activePuller = selected.Id;
        _activePullForce = force;
        _updater.OnPull(this, new ManeuverPull
        {
            Enabled = true,
            OriginUnitId = selected.Id,
            OriginPos = selected.Transform.Position,
            Force = force
        });
    }

    public void OnFall(float height, bool force, float min, float max, bool doFallDamage)
    {
        var fallPoint = GetFallPosition();

        var selfImpact = CreateImpactData(insidePoint: fallPoint, shotPos: fallPoint);
        foreach (var effect in ActiveEffects.GetEffectsOfType<ConstEffectOnFall>().Where(dth => dth.Effect != null))
        {
            if ((effect.ForceOnly && !force) || effect.MinHeight > height || effect.Effect is null) continue;
            _updater.OnApplyInstEffect(GetSelfSource(selfImpact), [this], effect.Effect, selfImpact);
        }

        var unitCard = UnitCard;

        if (unitCard?.Data is UnitDataBomb { FallTimerResetHeightLimit: not null } bombData && bombData.FallTimerResetHeightLimit <= height)
        {
            UpdateData(new UnitUpdate
            {
                BombTimeoutEnd = (ulong)DateTimeOffset.Now.AddSeconds(bombData.Timeout).ToUnixTimeMilliseconds()
            });
        }

        if (!doFallDamage || unitCard?.FallHitModifier is 0 || height < min || IsDead || unitCard?.Health?.Health is null) return;

        var fallNormal = Vector3.UnitY;
        var fallImpact = CreateImpactData(insidePoint: Transform.Position + fallNormal, normal: (Vector3s)fallNormal,
            shotPos: Transform.Position + fallNormal, sourceKey: CatalogueHelper.FallSource);
        fallImpact.HitUnits = [Id];
        fallImpact.Impact = CatalogueHelper.FallImpact;
        fallImpact.CasterPlayerId = null;
        fallImpact.CasterUnitId = null;

        var maxHp = this.UnitMaxHealth(unitCard.Health.Health.MaxHealth);
        var fallCoeff = max > 0 && max > min
            ? float.Clamp(
                (height - min) / (max - min) * (unitCard.FallHitModifier *
                                                Math.Max(0.0f, 1f - GetBuff(BuffType.FallDamageReduction))), 0, 1)
            : 1;

        var dmgAmount = float.Lerp(0, maxHp, fallCoeff);
        var damage = new DamageData(dmgAmount, 0, 0, dmgAmount, 0, 0, dmgAmount, 0, false, false, false, true);
        TakeDamage(damage, fallImpact, false, this, null);
    }

    public bool Respawn(Vector3 spawnPosition, Quaternion spawnRotation, Vector3s? vectorSpawnRotation = null)
    {
        if (ZoneService is null) return false;
        RespawnTime = null;
        WinningTeam = TeamType.Neutral;
        IsDead = false;
        Id = _updater.OnChangeId(this);
        LastMoveTime = DateTimeOffset.Now;
        WasAfkWarned = false;
        if (vectorSpawnRotation is not null)
        {
            Transform = new ZoneTransform
            {
                Position = spawnPosition,
                Rotation = vectorSpawnRotation.Value
            };
        }
        else
        {
            Transform = ZoneTransformHelper.ToZoneTransform(spawnPosition, spawnRotation);
        }

        var initData = GetInitData();

        var startingEffects = InitialEffects.ToDictionary();

        foreach (var effect in _updater.GetTeamEffects(Team).Where(e => DoesEffectApply(e, Team)))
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

        if (_returnOnRevive is not null)
        {
            foreach (var effect in _returnOnRevive.Keys)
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

            foreach (var (effect, source) in _returnOnRevive)
            {
                if (_effectSources.TryGetValue(effect.Key, out var sourceEffects))
                {
                    sourceEffects.Add(source);
                }
                else
                {
                    _effectSources.Add(effect.Key, [source]);
                }
            }
        }

        _returnOnRevive = null;

        ActiveEffects = ConstEffectInfo.Convert(startingEffects);

        foreach (var ammo in Gears.SelectMany(gear => gear.Ammo))
        {
            ammo.Mag = ammo.MagSize;
            ammo.Pool = ammo.PoolSize;
        }

        Dictionary<Key, List<Ammo>> updateAmmo = [];
        foreach (var gear in Gears)
        {
            var ammo = gear.Ammo
                .Select(ammo => new Ammo { Index = ammo.AmmoIndex, Mag = ammo.Mag, Pool = ammo.Pool }).ToList();
            updateAmmo.Add(gear.Key, ammo);
        }

        var uCard = UnitCard;

        TimeRespawning.Stop();

        _updater.OnRespawn(this, initData, ZoneService);
        IsDropped = false;
        UpdateData(new UnitUpdate
        {
            Team = Team,
            Health = uCard?.Health?.Health != null
                ? this.UnitMaxHealth(uCard.Health.Health.MaxHealth)
                : null,
            Forcefield = uCard?.Health?.Forcefield != null
                ? this.UnitMaxForcefield(uCard.Health.Forcefield.MaxAmount)
                : null,
            Shield = uCard?.Health?.Health?.Shield,
            Ammo = updateAmmo,
            MovementActive = true,
            CurrentGear = CurrentGear?.Key,
            Ability = AbilityCard?.Key,
            AbilityCharges = AbilityCharges,
            AbilityChargeCooldownEnd = (ulong)(TimeTillNextAbilityCharge?.ToUnixTimeMilliseconds() ?? 0),
            Resource = Resource,
            Effects = ActiveEffects.ToInfoDictionary(),
            Devices = Devices
        }, unbuffered: true);

        return true;
    }

    public void RecallEnded()
    {
        RecallTime = null;
        IsRecall = false;
    }
}
