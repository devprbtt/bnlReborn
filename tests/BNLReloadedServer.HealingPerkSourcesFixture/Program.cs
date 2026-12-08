// Every heal on a player with a player behind it (hero, projectile, their station or block) sends a card-less
// impact naming that player, with the amount in ShotPos.X, so clients can show who is healing them and how much,
// several healers at once. Drives GameZone.ApplyInstEffect and Unit.ApplyBuffEffects with real units and
// records SendImpact.
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;
using MatchType = BNLReloadedServer.BaseTypes.MatchType;

const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
int checks = 0;
void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL " + name); checks++; Console.WriteLine("PASS " + name); }

var gear = new CardGear { Id = "fixture_ha_gear",
    Ammo = [new AmmoData { MagSize = 10, Pool = new AmmoPool { PoolSize = 100, BaseRegen = 1 } }],
    Tools = [new ToolShot { Ammo = new ToolAmmo { AmmoIndex = 0, Rate = 1 } }] };
var hero = new CardUnit
{
    Id = "fixture_ha_hero", Data = new UnitDataPlayer(), Size = new Vector3s(1, 2, 1), PivotType = UnitPivotType.CenterBottom,
    Health = new UnitHealth { Health = new Health { MaxHealth = 100, HealthType = HealthType.Player } }
};
var orb = new CardUnit
{
    Id = "fixture_ha_orb", Size = new Vector3s(1, 1, 1), PivotType = UnitPivotType.Center, Lifetime = 60,
    Health = new UnitHealth { Health = new Health { MaxHealth = 50, HealthType = HealthType.World } },
    Data = new UnitDataProjectile { MaxSpeed = 0, Acceleration = 0, TriggerRadius = 0.1f, CollideWith = RelativeTeamType.Friendly }
};
var sprayImpact = new CardImpact { Id = "fixture_ha_spray" };
CardEffect Regen(string id, float rate) => new()
{
    Id = id, Positive = true,
    Effect = new ConstEffectBuff { Buffs = new Dictionary<BuffType, float> { [BuffType.HealthRegen] = rate } }
};
var stationRegen = Regen("fixture_ha_station_regen", 10f);
var staffRegen = Regen("fixture_ha_staff_regen", 5f);
var stationAmmo = new CardEffect { Id = "fixture_station_ammo", Positive = true,
    Effect = new ConstEffectBuff { Buffs = new() { [BuffType.AmmoRegen] = 10 } } };
var heroAmmo = new CardEffect { Id = "fixture_hero_ammo", Positive = true,
    Effect = new ConstEffectBuff { Buffs = new() { [BuffType.AmmoRegen] = 5 } } };
var mode = new CardGameMode { Id = "game_mode_friendly" };
((ServerCatalogue)Databases.Catalogue).Replicate([
    gear, hero, orb, sprayImpact, stationRegen, staffRegen, stationAmmo, heroAmmo, mode, new CardGameMode { Id = "game_mode_custom" },
    new CardMatch { Id = "fixture_ha_match", Data = new MatchDataShieldCapture() },
    new CardBlock { Id = "fixture_air", BlockId = 0, Passable = BlockPassableType.Any, Transparent = true, LightTransparent = true, SkylightTransparent = true },
    new CardGlobalLogic { Id = "global_logic" }
]);
((UnitDataPlayer)hero.Data!).Gears = [gear.Key];

var sourceCards = System.Text.Json.JsonSerializer.Deserialize<List<Card>>(File.ReadAllText(args[0]), JsonHelper.DefaultSerializerSettings)!;
var relevant = sourceCards.Where(c => c.Id is "effect_perk_fast_restock_pos" or "effect_perk_fast_restock_neg" or "effect_perk_health_scavenger_pos" or "effect_perk_health_scavenger_neg" or "perk_def_fast_restock" or "shop_item_perk_def_fast_restock").ToList();
const string digPerkBonus = "effect_perk_dig_that_health_and_ammo_pos";
const string digPerkPenalty = "effect_perk_dig_that_health_and_ammo_neg";
const string heighHoBuff = "effect_hero_trondson_heigh_ho_buff";
relevant.AddRange(sourceCards.Where(c => c.Id is digPerkBonus or digPerkPenalty or heighHoBuff));
var catalogue = (ServerCatalogue)Databases.Catalogue;
relevant.Add(new CardEffect { Id="fixture_resource_healing", Effect=new ConstEffectBuff { Buffs=new() { [BuffType.MiningHealthRefill]=1, [BuffType.SupplyHealth]=1 } } });
relevant.Add(new CardEffect { Id="fixture_healing_reduction", Effect=new ConstEffectBuff { Buffs=new() { [BuffType.HealthGain]=-.6f } } });
var durationTuning = new CardEffect { Id = "effect_perk_debuff_reducer", Effect = new ConstEffectBuff { Buffs = new()
    { [BuffType.PositiveEffectDurationReduction] = .15f, [BuffType.NegativeEffectDurationReduction] = .35f } } };
if (args.Length > 1)
{
    var draft = System.Text.Json.JsonSerializer.Deserialize<List<Card>>(File.ReadAllText(args[1]), JsonHelper.DefaultSerializerSettings)!;
    durationTuning = draft.OfType<CardEffect>().Single();
    var draftPerk = draft.OfType<CardPerk>().Single();
    Check(draftPerk.PerkMods?.OfType<PerkModEffect>().Single().Constant?.Contains(Catalogue.Key(durationTuning.Id!)) == true,
        "Debuff Reducer draft equips its duration effect");
}
var positiveTimed = new CardEffect { Id = "fixture_positive_timed", Positive = true, Duration = 20, Effect = new ConstEffectBuff() };
var negativeTimed = new CardEffect { Id = "fixture_negative_timed", Positive = false, Duration = 20, Effect = new ConstEffectBuff() };
relevant.AddRange([durationTuning, positiveTimed, negativeTimed]);
relevant.AddRange(sourceCards.Where(card => card.Id == "effect_blockbuster_classic_buff"));
catalogue.Replicate(catalogue.All.Concat(relevant).ToList());
var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var (id, team) in new[] { (1u, TeamType.Team1), (2u, TeamType.Team1), (3u, TeamType.Team1) })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = team, Hero = hero.Key, Nickname = $"p{id}" };
var map = new MapData
{
    Match = MatchType.ShieldCapture, Properties = new MapDataProps(), Size = new Vector3s(16, 16, 16),
    BlocksData = new byte[16 * 16 * 16 * 6].Zip(0).ToArray(),
    SpawnPoints = [new MapSpawnPoint { Team = TeamType.Team1, Label = SpawnPointLabel.Base, Position = new Vector3(4, 4, 4) },
                   new MapSpawnPoint { Team = TeamType.Team2, Label = SpawnPointLabel.Base, Position = new Vector3(12, 4, 12) }]
};
var service = Stub<IServiceZone>();
var zone = new GameZone(service, Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode.Key, ["GetResourceCap"] = 15000f,
        ["get_GameInstanceId"] = "fixture" }), players);
object? Call(string name, params object?[] args) => typeof(GameZone).GetMethod(name, Any)!.Invoke(zone, args);
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
}
var units = (IDictionary<uint, Unit>)typeof(GameZone).GetField("_units", Any)!.GetValue(zone)!;
var (healer, teammate) = OnZone(() => ((Unit)Call("CreatePlayerUnit", 1u, Stub<IServiceZone>())!, (Unit)Call("CreatePlayerUnit", 2u, Stub<IServiceZone>())!));
var thirdHealer = OnZone(() => (Unit)Call("CreatePlayerUnit", 3u, Stub<IServiceZone>())!);
var calls = ((StubProxy)(object)service).Calls;

// Applies one heal tick and returns the impacts it sent.
List<ImpactData> Heal(EffectSource source, Unit target, float amount, Key? impact = null, float startHealth = 40f)
{
    return OnZone(() =>
    {
        target.UpdateData(new UnitUpdate { Health = startHealth });
        calls.Clear();
        var effect = new InstEffectHeal { PlayerHeal = amount, Impact = impact };
        var impactData = new ImpactData { CasterPlayerId = healer.PlayerId, CasterUnitId = healer.Id, SourceKey = gear.Key, HitUnits = [] };
        Call("ApplyInstEffect", source, new[] { target }, effect, impactData, null, null, null, true);
        return calls.Where(c => c.Name == "SendImpact").Select(c => (ImpactData)c.Args[0]!).ToList();
    });
}
bool Near(float a, float b) => Math.Abs(a - b) < .01f;
float HP(Unit u) => u.HealthPercentage * u.UnitMaxHealth(100);
var updater = (UnitUpdater)typeof(GameZone).GetField("_defaultUnitUpdater", Any)!.GetValue(zone)!;
uint next = 100;
Unit Source(string id, UnitLabel? label = null, UnitData? data = null)
{
    var card = new CardUnit { Id = id, Data = data, Labels = label.HasValue ? [label.Value] : [] };
    catalogue.Replicate(catalogue.All.Append(card).ToList());
    return new Unit(next++, new UnitInit { Key = card.Key, Team = TeamType.Team1 }, updater);
}
var station = Source("fixture_station", UnitLabel.HealthSupply);
var ammoStation = Source("fixture_ammo", UnitLabel.AmmmoSupply);
var medkit = Source("unit_pickup_medikit_heal_station", data: new UnitDataPickup());
var enemyMedkit = Source("unit_pickup_medikit_heal_station_enemy", data: new UnitDataPickup());
var lamp = Source("unit_pickup_medikit_djinn_lamp", data: new UnitDataPickup());
var dropped = Source("fixture_dropped", data: new UnitDataPickup());
var sources = new (string Name, EffectSource Source, bool Station)[] {
    ("station", new UnitSource(station), true), ("ammo station", new UnitSource(ammoStation), true),
    ("station medkit", new UnitSource(medkit), true), ("enemy station medkit", new UnitSource(enemyMedkit), true),
    ("lamp pickup", new UnitSource(lamp), false), ("dropped health", new UnitSource(dropped), false),
    ("hero ability/tool", healer.GetSelfSource(healer.CreateImpactData()), false), ("self", new UnitSource(teammate), false),
    ("block", new BlockSource(new Vector3s(1,1,1), new Block()), false) };
void Reset(bool fast, bool scavenger)
{
    teammate.UpdateData(new UnitUpdate { Effects = new Dictionary<Key,ulong?>(), Health = 20 });
    ((System.Collections.IDictionary)typeof(Unit).GetField("_effectSources",Any)!.GetValue(teammate)!).Clear();
    var ids = new List<string>();
    if (fast) ids.AddRange(["effect_perk_fast_restock_pos", "effect_perk_fast_restock_neg"]);
    if (scavenger) ids.AddRange(["effect_perk_health_scavenger_pos", "effect_perk_health_scavenger_neg"]);
    teammate.AddEffects(ids.Select(id => new ConstEffectInfo(Catalogue.Key(id))).ToList(), TeamType.Team1, teammate.GetSelfSource());
}
OnZone(() =>
{
    var breakdowns = (Dictionary<uint, Dictionary<string, float>>)typeof(GameZone)
        .GetField("_healingSources", Any)!.GetValue(zone)!;
    float Perk(string name) => breakdowns.GetValueOrDefault(teammate.PlayerId!.Value)?.GetValueOrDefault("perk:" + name) ?? 0;
    Reset(true, true);
    breakdowns.Clear();
    teammate.AddHealth(10, out _, new UnitSource(station));
    Check(Near(Perk("Health Scavenger"), 3.7f) && Near(Perk("Fast Restock"), 1.5f),
        "station healing credits actual extra HP to both equipped perks");
    Check(!breakdowns.ContainsKey(healer.PlayerId!.Value), "the recipient gets the perk breakdown");
    Reset(true, true);
    breakdowns.Clear();
    teammate.AddHealth(10, out _, new UnitSource(healer));
    Check(Near(Perk("Health Scavenger"), 3.7f) && Perk("Fast Restock") == 0,
        "Fast Restock gives no bonus for healing from another hero");
    Reset(true, true);
    teammate.UpdateData(new UnitUpdate { Health = 79 });
    breakdowns.Clear();
    teammate.AddHealth(10, out _, new UnitSource(station));
    Check(Near(Perk("Health Scavenger"), .5f) && Near(Perk("Fast Restock"), .5f),
        "both perks share the one extra HP allowed by the cap");
    teammate.UpdateData(new UnitUpdate { Health = 88 });
    breakdowns.Clear();
    teammate.AddHealth(10, out _, new UnitSource(station));
    Check(breakdowns.Count == 0, "overhealing adds no perk credit");
    return true;
});

foreach (var (fast, scavenger) in new[] { (false,false), (true,false), (false,true), (true,true) })
{
    foreach (var (name, source, isStation) in sources)
    {
        OnZone(() => { Reset(fast, scavenger); return true; });
        Heal(source, teammate, 10, startHealth:20);
        Check(Near(HP(teammate), 20 + 10 * (1 + (scavenger ? .37f : 0) + (fast && isStation ? .15f : 0))), $"instant {name} fast={fast} scavenger={scavenger}");
    }
    OnZone(() => {
        Reset(fast, scavenger);
        Check(Near(teammate.GetBuff(BuffType.HealthGain), scavenger ? .37f : 0), "global gain excludes Fast Restock");
        Check(Near(teammate.GetBuff(BuffType.AmmoGain), 0), "global gain excludes Fast Restock ammo");
        Check(Near(teammate.GetBuff(BuffType.ResourceBonus), fast ? -.15f : 0), "brick penalty retained");
        Check(Near(teammate.UnitMaxHealth(100), scavenger ? 90 : 100), "Scavenger health penalty retained");
        Check(Near(teammate.AddHealth(10), 10 * (scavenger ? 1.37f : 1)), "source-less recovery/lifesteal common path");
        Reset(fast, scavenger);
        teammate.AddEffects([new ConstEffectInfo(stationRegen.Key)], TeamType.Team1, new UnitSource(station));
        teammate.AddEffects([new ConstEffectInfo(staffRegen.Key)], TeamType.Team1, healer.GetSelfSource(healer.CreateImpactData()));
        calls.Clear();
        teammate.ApplyBuffEffects(1);
        float expected = 15 * (scavenger ? 1.37f : 1) + (fast ? 1.5f : 0);
        Check(Near(HP(teammate),20 + expected), $"mixed station/hero regen scales only station contribution actual={HP(teammate)} expected={20+expected}");
        var impacts = calls.Where(c=>c.Name=="SendImpact").Select(c=>(ImpactData)c.Args[0]!).ToList();
        Check(Near(impacts.Sum(i=>i.ShotPos.X),expected), "mixed regen attribution sums to actual healing");
        Check(Near(impacts.Single(i=>i.CasterUnitId==station.Id).ShotPos.X, 10 * (1 + (scavenger ? .37f : 0) + (fast ? .15f : 0))), "station attribution uses boosted share");
        Reset(fast, scavenger);
        // One shared effect key supplied by a station AND a hero must retain distinct origins.
        teammate.AddEffects([new ConstEffectInfo(stationRegen.Key)], TeamType.Team1, new UnitSource(station));
        teammate.AddEffects([new ConstEffectInfo(stationRegen.Key)], TeamType.Team1, healer.GetSelfSource(healer.CreateImpactData()));
        teammate.ApplyBuffEffects(1);
        Check(Near(HP(teammate),20 + 10 * (scavenger ? 1.37f : 1) + (fast ? .75f : 0)), "shared regen key does not boost hero half");
        Reset(fast, scavenger);
        teammate.AddEffects([new ConstEffectInfo(Catalogue.Key("fixture_resource_healing"))],TeamType.Team1,teammate.GetSelfSource());
        teammate.AddResource(10, ResourceType.Mining);
        Check(Near(HP(teammate),20 + 10 * (fast ? .85f : 1) * (scavenger ? 1.37f : 1)), "mining healing gets global gain, retains brick penalty");
        teammate.UpdateData(new UnitUpdate { Health=20 });
        teammate.AddSupplies(10);
        Check(Near(HP(teammate),20 + 10 * (scavenger ? 1.37f : 1)), "supply healing gets global gain only");
        Reset(fast, scavenger);
        teammate.AddEffects([new ConstEffectInfo(Catalogue.Key("fixture_healing_reduction"))],TeamType.Team1,teammate.GetSelfSource());
        Check(Near(teammate.AddHealth(10),10 * (.4f + (scavenger ? .37f : 0))), "healing reduction affects non-station gain");
        Check(Near(teammate.AddHealth(10,out _,new UnitSource(station)),10 * (.4f + (scavenger ? .37f : 0) + (fast ? .15f : 0))), "healing reduction and station gain combine once");
        Reset(fast, scavenger);
        teammate.UpdateData(new UnitUpdate { Health = teammate.UnitMaxHealth(100)-1 });
        Check(Near(teammate.AddHealth(100,out _,new UnitSource(station)),1), "overheal capped");
        return true;
    });
}
float AmmoPool() => teammate.Gears.Single().Ammo.Single().Pool;
OnZone(() =>
{
    Reset(false, false);
    teammate.AddEffect(new ConstEffectInfo(durationTuning.Key), TeamType.Team1, teammate.GetSelfSource());
    var now = (ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    var positive = new ConstEffectInfo(positiveTimed.Key, (ulong?)(now + 20000));
    var negative = new ConstEffectInfo(negativeTimed.Key, (ulong?)(now + 20000));
    teammate.AddEffect(positive, TeamType.Team1, teammate.GetSelfSource());
    teammate.AddEffects([negative], TeamType.Team1, healer.GetSelfSource());
    var timed = teammate.ActiveEffects.ToInfoDictionary();
    Check(timed[positiveTimed.Key] is { } positiveEnd && positiveEnd - now is >= 16950 and <= 17050,
        "positive timed effects are 15 percent shorter");
    Check(timed[negativeTimed.Key] is { } negativeEnd && negativeEnd - now is >= 12950 and <= 13050,
        "negative timed effects are 35 percent shorter");
    Check(positive.ExpirationTime == now + 20000 && negative.ExpirationTime == now + 20000 &&
          timed[durationTuning.Key] == null, "recipient scaling preserves shared input and permanent perk effects");
    teammate.AddEffect(new ConstEffectInfo(positiveTimed.Key, (ulong?)(now + 15000)), TeamType.Team1, teammate.GetSelfSource());
    Check(teammate.ActiveEffects.Count(effect => effect.Key == positiveTimed.Key) == 1 &&
          teammate.ActiveEffects.ToInfoDictionary()[positiveTimed.Key] == timed[positiveTimed.Key],
        "shorter refresh preserves the later expiration without duplicating the effect");
    var blockbuster = new ConstEffectInfo(Catalogue.Key("effect_blockbuster_classic_buff"), (ulong?)(now + 20000));
    teammate.AddEffect(blockbuster, TeamType.Team1, null);
    Check(teammate.ActiveEffects.ToInfoDictionary()[blockbuster.Key] == blockbuster.TimestampEnd,
        "shared Conquest Blockbuster deadline is preserved");
    Reset(false, false);
    teammate.AddEffect(new ConstEffectInfo(durationTuning.Key), TeamType.Team1, teammate.GetSelfSource());
    teammate.AddEffects([blockbuster], TeamType.Team1, teammate.GetSelfSource());
    Check(teammate.ActiveEffects.ToInfoDictionary()[blockbuster.Key] is { } pickupEnd && pickupEnd - now is >= 12950 and <= 13050,
        "Blockbuster pickup uses the 35 percent reduction despite its positive classification");
    return true;
});
void ResetAmmo(bool fast)
{
    Reset(fast, false);
    teammate.UpdateData(new UnitUpdate { Ammo = new() { [gear.Key] = [new Ammo { Index = 0, Mag = 0, Pool = 20 }] } });
}
OnZone(() =>
{
    void ApplyDigPerk() => teammate.AddEffects(
        [new ConstEffectInfo(Catalogue.Key(digPerkBonus)), new ConstEffectInfo(Catalogue.Key(digPerkPenalty))],
        TeamType.Team1, teammate.GetSelfSource());
    void ApplyHeighHo() => teammate.AddEffects([new ConstEffectInfo(Catalogue.Key(heighHoBuff))],
        TeamType.Team1, healer.GetSelfSource());

    ResetAmmo(false);
    teammate.UpdateData(new UnitUpdate { Resource = 0 });
    ApplyDigPerk();
    teammate.AddResource(250, ResourceType.Mining);
    Check(Near(HP(teammate), 55), "Dig That Health and Ammo caps a 40 HP mining heal at 35 HP");
    Check(Near(teammate.Resource, 200), "mining heal cap preserves brick reward");
    Check(AmmoPool() > 20, "mining heal cap preserves ammo refill");
    teammate.AddResource(250, ResourceType.Mining);
    Check(Near(HP(teammate), 90), "each mining reward can heal up to 35 HP");
    teammate.AddResource(250, ResourceType.Mining);
    Check(Near(HP(teammate), 100), "mining heal respects missing health");

    Reset(false, false);
    ApplyHeighHo();
    teammate.AddResource(800, ResourceType.Mining);
    Check(Near(HP(teammate), 55), "Heigh-Ho alone caps mining heals at 35 HP");

    Reset(false, false);
    ApplyDigPerk();
    ApplyHeighHo();
    teammate.AddResource(200, ResourceType.Mining);
    Check(Near(HP(teammate), 55), "perk and Heigh-Ho share one cap");

    Reset(false, true);
    ApplyDigPerk();
    teammate.AddResource(200, ResourceType.Mining);
    Check(Near(HP(teammate), 55), "health gain bonuses apply before the mining cap");

    Reset(false, false);
    ApplyDigPerk();
    teammate.AddEffects([new ConstEffectInfo(Catalogue.Key("fixture_healing_reduction"))],
        TeamType.Team1, teammate.GetSelfSource());
    teammate.AddResource(250, ResourceType.Mining);
    Check(Near(HP(teammate), 36), "healing reduction still applies below the mining cap");
    Reset(false, false);
    teammate.AddEffects([new ConstEffectInfo(Catalogue.Key("fixture_resource_healing"))],
        TeamType.Team1, teammate.GetSelfSource());
    teammate.AddSupplies(50);
    Check(Near(HP(teammate), 70), "supply healing can still exceed 35 HP");
    return true;
});
foreach (var fast in new[] { false, true })
    OnZone(() => {
        foreach (var (name, source, isStation) in sources)
        {
            ResetAmmo(fast);
            teammate.AddAmmo(10, source);
            Check(Near(AmmoPool(), 30 + (fast && isStation ? 1.5f : 0)), $"instant ammo {name} fast={fast}");
        }
        ResetAmmo(fast);
        teammate.AddAmmo(10);
        Check(Near(AmmoPool(), 30), "source-less ammo is not boosted");
        ResetAmmo(fast);
        teammate.AddEffects([new ConstEffectInfo(stationAmmo.Key)], TeamType.Team1, new UnitSource(ammoStation));
        teammate.AddEffects([new ConstEffectInfo(heroAmmo.Key)], TeamType.Team1, new UnitSource(healer));
        teammate.ApplyBuffEffects(1);
        Check(Near(AmmoPool(), 35 + (fast ? 1.5f : 0)), "mixed ammo regen boosts only station contribution");
        ResetAmmo(fast);
        teammate.AddEffects([new ConstEffectInfo(stationAmmo.Key)], TeamType.Team1, new UnitSource(ammoStation));
        teammate.AddEffects([new ConstEffectInfo(stationAmmo.Key)], TeamType.Team1, new UnitSource(healer));
        teammate.ApplyBuffEffects(1);
        Check(Near(AmmoPool(), 30 + (fast ? .75f : 0)), "shared ammo regen key preserves station/hero split");
        ResetAmmo(fast);
        teammate.UpdateData(new UnitUpdate { Ammo = new() { [gear.Key] = [new Ammo { Index = 0, Pool = 99 }] } });
        teammate.AddAmmo(10, new UnitSource(ammoStation));
        Check(Near(AmmoPool(), 100), "station ammo capped at pool size");
        return true;
    });
OnZone(() => {
    ResetAmmo(true);
    var effect = Catalogue.Key("effect_perk_fast_restock_pos").GetCard<CardEffect>()!;
    var buffs = ((ConstEffectBuff)effect.Effect!).Buffs!;
    var hp = buffs[BuffType.HealthGain]; var ammo = buffs[BuffType.AmmoGain];
    buffs[BuffType.HealthGain] = .25f; buffs[BuffType.AmmoGain] = .4f;
    Check(Near(teammate.AddHealth(10, out _, new UnitSource(station)), 12.5f), "station healing uses edited CDB percentage");
    teammate.AddAmmo(10, new UnitSource(ammoStation));
    Check(Near(AmmoPool(), 34), "station ammo uses edited CDB percentage");
    buffs[BuffType.HealthGain] = hp; buffs[BuffType.AmmoGain] = ammo;
    ResetAmmo(true);
    teammate.RemoveEffects([new ConstEffectInfo(effect.Key)], TeamType.Team1, teammate.GetSelfSource());
    teammate.AddAmmo(10, new UnitSource(ammoStation));
    Check(Near(AmmoPool(), 30), "unequipped perk no longer boosts ammo station");
    return true;
});
OnZone(() => {
    Reset(true,false);
    teammate.RemoveEffects([new ConstEffectInfo(Catalogue.Key("effect_perk_fast_restock_pos"))],TeamType.Team1,teammate.GetSelfSource());
    Check(Near(teammate.AddHealth(10,out _,new UnitSource(station)),10), "unequipped perk no longer boosts station");
    return true;
});
zone.Stop();
catalogue.Replicate(sourceCards);
foreach (var id in new[] { "perk_def_fast_restock", "shop_item_perk_def_fast_restock" })
{
    var incoming = sourceCards.Single(c => c.Id == id);
    var description = incoming is CardPerk p ? p.Description! : ((CardShopItem)incoming).Description!;
    // Deliberately includes the old trigger phrase: CDB edits and translations must remain untouched.
    description.Text = "Custom healing and ammo regeneration from all sources / CDB owner text";
    description.Data = new() { [Locale.pt] = new LocalizedEntry { Original = description.Text, Translation = "Texto editavel" } };
    var expected = System.Text.Json.JsonSerializer.Serialize(description, JsonHelper.DefaultSerializerSettings);
    catalogue.Replicate(sourceCards);
    Check(System.Text.Json.JsonSerializer.Serialize(description, JsonHelper.DefaultSerializerSettings) == expected, "full replication preserves CDB text and translations");
    catalogue.UpdateCard(incoming);
    Check(System.Text.Json.JsonSerializer.Serialize(description, JsonHelper.DefaultSerializerSettings) == expected, "incremental refresh preserves CDB text and translations");
    using var stream = new MemoryStream();
    using var writer = new BinaryWriter(stream);
    incoming.Write(writer);
    stream.Position = 0;
    var roundtrip = incoming is CardPerk ? (Card)new CardPerk() : new CardShopItem();
    using var reader = new BinaryReader(stream);
    roundtrip.Read(reader);
    var sent = roundtrip is CardPerk perk ? perk.Description! : ((CardShopItem)roundtrip).Description!;
    Check(System.Text.Json.JsonSerializer.Serialize(sent, JsonHelper.DefaultSerializerSettings) == expected, "wire catalogue preserves CDB text and translations");
}
Console.WriteLine($"HEALING_PERK_SOURCES PASS {checks} checks");

static T Stub<T>(Dictionary<string, object?>? returns = null) where T : class
{
    var proxy = DispatchProxy.Create<T, StubProxy>();
    ((StubProxy)(object)proxy).Returns = returns ?? [];
    return proxy;
}

public class StubProxy : DispatchProxy
{
    public Dictionary<string, object?> Returns = [];
    public readonly List<(string Name, object?[] Args)> Calls = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null) return null;
        lock (Calls) Calls.Add((method.Name, args ?? []));
        if (Returns.TryGetValue(method.Name, out var value)) return value;
        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type == typeof(bool)) return method.Name is "UsesPhaseBarriers" or "AllowsTeamCommunication";
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

