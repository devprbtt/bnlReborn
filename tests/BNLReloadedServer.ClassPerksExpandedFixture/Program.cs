// Class perks II and III, driven through a real GameZone with the CDB cards from tools/catalogue: selection and
// spawn resolution, Brains II ammo regeneration on healed allies, the Brains III seventh device slot, the Brawn II damage
// reduction aura, Brawn III's on-kill demolition buff, Skill II assists and Skill III respawn reduction.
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

var tools = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../tools/catalogue"));
List<T> Load<T>(string dir) where T : Card =>
    Directory.GetFiles(Path.Combine(tools, dir), "*.json").Select(p => File.ReadAllText(p).Deserialize<T>()!).ToList();
var perkCards = Load<CardPerk>("class-perks");
var effectCards = Load<CardEffect>("class-perk-effects");
Check(perkCards.Count == 9 && effectCards.Count == 7, "nine class perk and seven effect CDB documents");

var brawn = new CardHeroClass { Id = "fixture_brawn", Type = HeroClassType.Brawn };
var brains = new CardHeroClass { Id = "fixture_brains", Type = HeroClassType.Brains };
var skill = new CardHeroClass { Id = "fixture_skill", Type = HeroClassType.Skills };
var gear = new CardGear
{
    Id = "fixture_cp_gear", Tools = [new ToolShot { Ammo = new ToolAmmo { AmmoIndex = 0, Rate = 1 } }],
    // No natural regeneration: Brains II must restore ammo on its own.
    Ammo = [new AmmoData { MagSize = 10, Pool = new AmmoPool { PoolSize = 100, BaseRegen = 0 } }]
};
CardUnit Hero(string id) => new()
{
    Id = id, Data = new UnitDataPlayer(), Size = new Vector3s(1, 2, 1), PivotType = UnitPivotType.CenterBottom,
    Health = new UnitHealth { Health = new Health { MaxHealth = 100, HealthType = HealthType.Player } }
};
var brawnHero = Hero("fixture_cp_brawn");
var brainsHero = Hero("fixture_cp_brains");
var skillHero = Hero("fixture_cp_skill");
var dummyCard = Hero(DebugDummyRegistration.Id);
var worldDummy = new CardUnit
{
    Id = "unit_device_generic_test_dummy_world", Data = new UnitDataCommon(), Size = new Vector3s(1, 2, 1),
    Health = new UnitHealth { Health = new Health { MaxHealth = 100, HealthType = HealthType.World } }
};
var turretCard = new CardUnit { Id = "fixture_cp_turret", Data = new UnitDataTurret() };
var mineCard = new CardUnit
{
    Id = "fixture_cp_mine", Data = new UnitDataLandmine { TriggerRadius = 2 },
    Size = new Vector3s(1, 1, 1), Health = new UnitHealth { Health = new Health { MaxHealth = 10 } }
};
// A regular on-kill perk (Killer Shield shape) to observe Skill II assists.
var killerBunch = new CardEffect { Id = "fixture_killer_bunch", Positive = true, Duration = 5, Effect = new ConstEffectBuff { Buffs = new() { [BuffType.Shield] = 0.5f } } };
var killerEffect = new CardEffect
{
    Id = "fixture_killer_on_kill", Positive = true,
    Effect = new ConstEffectOnKill { Effect = new InstEffectBunch { Constant = [], Instant = [] } }
};
var killerPerk = new CardPerk { Id = "fixture_killer_perk", SlotType = PerkSlotType.Offensive };
var regenCard = new CardEffect { Id = "fixture_cp_regen", Positive = true, Effect = new ConstEffectBuff { Buffs = new() { [BuffType.HealthRegen] = 5f } } };
var mode = new CardGameMode { Id = "game_mode_friendly" };
// A buildable device for loadouts that fill slots 1-7.
var cpBlock = new CardBlock { Id = "fixture_cp_block", BlockId = 1, BaseCost = 1, Solid = true };
var cpDevice = new CardDevice { Id = "fixture_cp_device" };
var catalogue = (ServerCatalogue)Databases.Catalogue;
catalogue.Replicate([
    brawn, brains, skill, gear, brawnHero, brainsHero, skillHero, killerBunch, killerEffect, killerPerk, regenCard, mode,
    new CardGameMode { Id = "game_mode_custom" }, new CardMatch { Id = "fixture_cp_match", Data = new MatchDataShieldCapture() },
    new CardBlock { Id = "fixture_air", BlockId = 0, Passable = BlockPassableType.Any, Transparent = true, LightTransparent = true, SkylightTransparent = true },
    new CardGlobalLogic { Id = "global_logic" }, cpBlock, cpDevice, dummyCard, worldDummy, turretCard, mineCard, .. perkCards, .. effectCards
]);
cpDevice.DeviceLevels = [cpBlock.Key];
((ConstEffectOnKill)killerEffect.Effect!).Effect = new InstEffectBunch { Constant = [killerBunch.Key], Instant = [] };
killerPerk.PerkMods = [new PerkModEffect { Constant = [killerEffect.Key] }];
foreach (var (hero, cls) in new[] { (brawnHero, brawn), (brainsHero, brains), (skillHero, skill) })
{
    ((UnitDataPlayer)hero.Data!).Class = cls.Key;
    ((UnitDataPlayer)hero.Data!).Gears = [gear.Key];
}
Key K(string id) => Catalogue.Key(id);

// ---- Wire records and selection resolution ----
foreach (var card in perkCards)
{
    ClassPerkCatalogue.Validate(card);
    using var stream = new MemoryStream();
    using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true)) card.Write(writer);
    stream.Position = 0;
    var received = CardPerk.ReadRecord(new BinaryReader(stream));
    Check(stream.Position == stream.Length && received.SlotType == PerkSlotType.Class &&
          !received.Description!.Text!.Contains('{') && !received.Label!.Contains('{'), "resolved class wire record: " + card.Id);
}
Check(ClassPerkCatalogue.Resolve(perkCards.Single(c => c.Id == ClassPerkCatalogue.Skill3Id), "{respawn_reduction_percent}%") == "70%",
    "Skill III description resolves its CDB percentage");
var none = ClassPerkCatalogue.EffectivePerks(brainsHero.Key, [], out var noneId);
Check(noneId == ClassPerkCatalogue.BrainsId && none.SequenceEqual([K(ClassPerkCatalogue.BrainsId)]), "no selection plays and applies class perk I");
var chosen = ClassPerkCatalogue.EffectivePerks(brainsHero.Key, [K(ClassPerkCatalogue.Brains3Id), killerPerk.Key], out var chosenId);
Check(chosenId == ClassPerkCatalogue.Brains3Id && chosen.Count == 2 && chosen.Contains(K(ClassPerkCatalogue.Brains3Id)), "selected class perk is kept beside regular perks");
var foreign = ClassPerkCatalogue.EffectivePerks(brainsHero.Key, [K(ClassPerkCatalogue.Brawn2Id)], out var foreignId);
Check(foreignId == ClassPerkCatalogue.BrainsId && !foreign.Contains(K(ClassPerkCatalogue.Brawn2Id)), "another class's perk is stripped and the default applies");

// ---- Zone ----
// 1 Brains healer, 2 Skill ally, 3 Brawn (Bulwark), 4 Brawn (Rally Point), 5 Skill ally, 6 enemy Skill, 7 Brains III,
// 8 second Bulwark Brawn, 9 Skill II assister, 10 Skill I assister, 11 Brawn III, 12 Skill III, 13 dead ally, 14 dead enemy
var roster = new (uint Id, TeamType Team, CardUnit Hero, string[] Perks)[]
{
    (1, TeamType.Team1, brainsHero, [ClassPerkCatalogue.Brains2Id]), (2, TeamType.Team1, skillHero, []),
    (3, TeamType.Team1, brawnHero, [ClassPerkCatalogue.Brawn2Id]), (4, TeamType.Team1, brawnHero, []),
    (5, TeamType.Team1, skillHero, []), (6, TeamType.Team2, skillHero, []),
    (7, TeamType.Team1, brainsHero, [ClassPerkCatalogue.Brains3Id]), (8, TeamType.Team1, brawnHero, [ClassPerkCatalogue.Brawn2Id]),
    (9, TeamType.Team1, skillHero, [ClassPerkCatalogue.Skill2Id, killerPerk.Id!]), (10, TeamType.Team1, skillHero, [killerPerk.Id!]),
    (11, TeamType.Team1, brawnHero, [ClassPerkCatalogue.Brawn3Id]), (12, TeamType.Team1, skillHero, [ClassPerkCatalogue.Skill3Id]),
    (13, TeamType.Team1, skillHero, []), (14, TeamType.Team2, skillHero, [])
};
var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var r in roster)
    players[r.Id] = new PlayerLobbyState { PlayerId = r.Id, Team = r.Team, Hero = r.Hero.Key, Nickname = $"p{r.Id}", Perks = r.Perks.Select(K).ToList() };
// Brains III (7) and Brains II (1) both arrive with seven filled slots; only Brains III keeps the seventh.
foreach (var id in new uint[] { 1, 7 })
    players[id].Devices = Enumerable.Range(1, 7).ToDictionary(slot => slot, _ => cpDevice.Key);
var map = new MapData
{
    Match = MatchType.ShieldCapture, Properties = new MapDataProps(), Size = new Vector3s(64, 16, 64),
    BlocksData = new byte[64 * 16 * 64 * 6].Zip(0).ToArray(),
    SpawnPoints = [new MapSpawnPoint { Team = TeamType.Team1, Label = SpawnPointLabel.Base, Position = new Vector3(4, 4, 4) },
                   new MapSpawnPoint { Team = TeamType.Team2, Label = SpawnPointLabel.Base, Position = new Vector3(60, 4, 60) }]
};
var service = Stub<IServiceZone>();
var zone = new GameZone(service, Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode.Key, ["get_GameInstanceId"] = "fixture" }), players);
object? Call(string name, params object?[] args) => typeof(GameZone).GetMethod(name, Any)!.Invoke(zone, args);
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
}
var u = OnZone(() => roster.ToDictionary(r => r.Id, r => (Unit)Call("CreatePlayerUnit", r.Id, Stub<IServiceZone>())!));
foreach (var unit in u.Values) unit.ZoneService = Stub<IServiceZone>();
Check(u[1].ClassPerkId == ClassPerkCatalogue.Brains2Id && u[4].ClassPerkId == ClassPerkCatalogue.BrawnId &&
      u[12].ClassPerkId == ClassPerkCatalogue.Skill3Id, "spawned heroes carry their selected or default class perk");
Check(u[1].ActiveClassPerk == ClassPerkCatalogue.Brains2Id && u[2].ActiveClassPerk == ClassPerkCatalogue.SkillId, "active class perk follows selection");
ulong moveTime = 1;
void Place(Unit unit, Vector3 pos)
{
    var old = unit.Transform.Position;
    unit.UnitMove(ZoneTransformHelper.ToZoneTransform(pos, Quaternion.Identity), ++moveTime);
    Call("UnitMoved", unit, moveTime, unit.Transform, old);
}
// Park everyone far apart so only deliberate placements share an aura.
OnZone(() => { foreach (var (id, unit) in u) Place(unit, new Vector3(4 + (id % 7) * 8, 4, 4 + (id / 7) * 30)); return true; });
float Pool(Unit unit) => unit.Gears[0].Ammo[0].Pool;
bool At(DateTimeOffset? t, DateTimeOffset expected) => t is { } v && Math.Abs((v - expected).TotalMilliseconds) < 1;
bool Has(Unit unit, string effect) => unit.ActiveEffects.Any(e => e.Key == K(effect));

// ---- Brains II: Supply Line ----
float HP(Unit unit) => unit.HealthPercentage * 100;
void HealFrom(Unit healer, Unit target, float amount, EffectSource? source = null) => OnZone(() =>
{
    var impact = new ImpactData { CasterPlayerId = healer.PlayerId, CasterUnitId = healer.Id, SourceKey = gear.Key, HitUnits = [] };
    Call("ApplyInstEffect", source ?? new UnitSource(healer), new[] { target }, new InstEffectHeal { PlayerHeal = amount }, impact, null, null, null, true);
    return true;
});
OnZone(() =>
{
    u[1].UpdateData(new UnitUpdate { Health = 40 });
    u[2].UpdateData(new UnitUpdate { Health = 40, Ammo = new() { [gear.Key] = [new Ammo { Index = 0, Pool = 0 }] } });
    return true;
});
HealFrom(u[1], u[2], 20);
Check(Has(u[2], "effect_class_brains_2_ammo_regen"), "healed ally receives the Supply Line effect");
Check(Math.Abs(Pool(u[2]) - 2.5f) < 0.01f, "first regeneration tick restores 2.5% of the pool immediately");
Check(Math.Abs(HP(u[1]) - 40) < 0.01f, "Supply Line does not also grant Shared Recovery");
Thread.Sleep(1100);
Check(OnZone(() => Pool(u[2])) >= 7.4f, "ammo keeps regenerating at 5% per second while the effect lasts");
var expiry = u[2].ActiveEffects.Single(e => e.Key == K("effect_class_brains_2_ammo_regen")).ExpirationTime;
Thread.Sleep(20);
HealFrom(u[1], u[2], 10);
Check(u[2].ActiveEffects.Count(e => e.Key == K("effect_class_brains_2_ammo_regen")) == 1 &&
      u[2].ActiveEffects.Single(e => e.Key == K("effect_class_brains_2_ammo_regen")).ExpirationTime > expiry, "another heal refreshes, not stacks, the effect");
OnZone(() => { u[1].UpdateData(new UnitUpdate { Health = 40 }); return true; });
HealFrom(u[1], u[1], 20);
Check(!Has(u[1], "effect_class_brains_2_ammo_regen"), "self-healing does not trigger Supply Line");
HealFrom(u[1], u[6], 20);
Check(!Has(u[6], "effect_class_brains_2_ammo_regen"), "healing an enemy does not trigger Supply Line");
OnZone(() => { u[5].UpdateData(new UnitUpdate { Health = 40 }); return true; });
HealFrom(u[4], u[5], 20);
Check(!Has(u[5], "effect_class_brains_2_ammo_regen"), "a non-Brains healer does not grant Supply Line");

// Full health: the heal restores nothing, but Supply Line still applies (owner request).
const string Supply = "effect_class_brains_2_ammo_regen";
// Remove an effect the way expiry does: the active list and its recorded sources.
var effectSources = typeof(Unit).GetField("_effectSources", Any)!;
void Strip(Unit unit, Key key)
{
    unit.ActiveEffects = unit.ActiveEffects.RemoveAll(e => e.Key == key);
    effectSources.GetValue(unit)!.GetType().GetMethod("Remove", [typeof(Key)])!.Invoke(effectSources.GetValue(unit), [key]);
}
void Full(Unit unit) => OnZone(() =>
{
    Strip(unit, K(Supply));
    unit.UpdateData(new UnitUpdate { Health = 100, Ammo = new() { [gear.Key] = [new Ammo { Index = 0, Pool = 0 }] } });
    return true;
});
Full(u[2]); HealFrom(u[1], u[2], 20);
Check(Math.Abs(HP(u[2]) - 100) < 0.01f && Has(u[2], Supply) && Pool(u[2]) > 2.4f, "a direct heal on a full-health ally still grants Supply Line ammo");
Full(u[5]); HealFrom(u[4], u[5], 20);
Check(!Has(u[5], Supply), "a full-health ally healed by a non-Brains hero gets nothing");
Full(u[1]); HealFrom(u[1], u[1], 20);
Check(!Has(u[1], Supply), "self-healing at full health does not trigger Supply Line");
Full(u[2]);
OnZone(() =>
{
    u[2].AddEffect(new ConstEffectInfo(regenCard.Key), u[1].Team, u[1].GetSelfSource(u[1].CreateImpactData()));
    u[2].ApplyBuffEffects(0.25f);
    return true;
});
Check(Math.Abs(HP(u[2]) - 100) < 0.01f && Has(u[2], Supply), "a regeneration tick from the Brains healer on a full-health ally grants Supply Line");
OnZone(() => { Strip(u[2], regenCard.Key); Strip(u[2], K(Supply)); return true; });
OnZone(() =>
{
    u[2].AddEffect(new ConstEffectInfo(regenCard.Key), u[4].Team, u[4].GetSelfSource(u[4].CreateImpactData()));
    u[2].ApplyBuffEffects(0.25f);
    Strip(u[2], regenCard.Key);
    return true;
});
Check(!Has(u[2], Supply), "regeneration from a non-Brains hero does not grant Supply Line");

// ---- Brains III: a seventh device slot instead of build speed ----
Check(u[7].Devices.Count == 7 && u[7].Devices.ContainsKey(7), "Brains III spawns with all seven devices");
Check(u[1].Devices.Count == 6 && !u[1].Devices.ContainsKey(7), "Brains II spawns without the seventh device");
var sentDevices = u[7].GetUpdateData().Devices;
Check(sentDevices != null && sentDevices.ContainsKey(7), "the state sent to clients carries device slot 7");
Check(u[7].GetBuff(BuffType.BuildSpeed) == 0, "Brains III no longer grants build speed");

// ---- Brawn II: Bulwark ----
void Tick(ulong n) => ((Action)Call("OnTick", n)!)();
ulong tick = 1000;
void Ticks() { for (var i = 0; i < 4; i++) Tick(tick++); }
var bulwarkCenter = new Vector3(40, 4, 58);
OnZone(() =>
{
    Place(u[3], bulwarkCenter);
    Place(u[5], bulwarkCenter + new Vector3(3, 0, 0));
    Place(u[4], bulwarkCenter + new Vector3(0, 0, 3));
    Place(u[2], bulwarkCenter + new Vector3(6, 0, 0));
    Ticks();
    return true;
});
Check(Math.Abs(u[5].GetBuff(BuffType.Shield) - 0.15f) < 0.001f, "ally within 4m takes 15% less damage");
Check(u[4].GetBuff(BuffType.Shield) == 0 && !Has(u[4], "effect_class_brawn_2_guard"), "another Brawn in range does not receive Bulwark");
Check(u[3].GetBuff(BuffType.Shield) == 0, "the Bulwark Brawn does not protect itself");
Check(u[2].GetBuff(BuffType.Shield) == 0, "ally outside 4m is not protected");
OnZone(() => { Place(u[8], bulwarkCenter + new Vector3(2, 0, 2)); Ticks(); return true; });
Check(u[5].ActiveEffects.Count(e => e.Key == K("effect_class_brawn_2_guard")) == 1 && Math.Abs(u[5].GetBuff(BuffType.Shield) - 0.15f) < 0.001f,
    "two Bulwarks do not stack");
OnZone(() => { Place(u[3], bulwarkCenter + new Vector3(-20, 0, 0)); Ticks(); return true; });
Check(Math.Abs(u[5].GetBuff(BuffType.Shield) - 0.15f) < 0.001f, "protection stays while another Bulwark still covers the ally");
OnZone(() => { Place(u[8], bulwarkCenter + new Vector3(-20, 0, 3)); Ticks(); return true; });
Check(u[5].GetBuff(BuffType.Shield) == 0 && !Has(u[5], "effect_class_brawn_2_guard"), "leaving every aura removes the protection");
OnZone(() => { Place(u[3], bulwarkCenter); Ticks(); return true; });
var damaged = OnZone(() =>
{
    u[5].UpdateData(new UnitUpdate { Health = 100 });
    u[5].TakeDamage(new DamageData(0, 0, 20, 0, 0, 0, 0, 0, false, false, false, false), u[6].CreateImpactData(casterPlayerId: u[6].PlayerId), false, u[6], TeamType.Team2);
    return HP(u[5]);
});
Check(Math.Abs(damaged - 83) < 0.01f, "protected ally loses 17 health from a 20 damage hit");
OnZone(() => { u[5].AddEffect(new ConstEffectInfo(killerBunch.Key), TeamType.Team1, null); return true; });
Check(Math.Abs(u[5].GetBuff(BuffType.Shield) - 0.5f) < 0.001f, "Bulwark does not stack with a stronger shield");

// ---- Kills: Brawn III, Skill II, Skill III ----
var zoneData = (ZoneData)typeof(GameZone).GetField("_zoneData", Any)!.GetValue(zone)!;
OnZone(() => { foreach (var r in roster) zoneData.PlayerStats.TryAdd(r.Id, new MatchPlayerStats { Team = r.Team }); return true; });
void Kill(Unit killer, Unit victim, params Unit[] assisters) => OnZone(() =>
{
    victim.IsDead = false; victim.IsActive = true;
    victim.UpdateData(new UnitUpdate { Health = 100 });
    foreach (var a in assisters) victim.RecentDamagers[a] = DateTimeOffset.Now.AddSeconds(10);
    Call("UnitIsKilled", victim, killer.CreateImpactData(casterPlayerId: killer.PlayerId), false);
    return true;
});
Kill(u[11], u[6]);
Check(Math.Abs(u[11].GetBuff(BuffType.ToolWorldDamage) - 0.5f) < 0.001f && Math.Abs(u[11].GetBuff(BuffType.ObjectiveDamage) - 0.5f) < 0.001f,
    "Demolisher kill grants +50% dig tool and objective damage");
Check(u[11].ActiveEffects.Single(e => e.Key == K("effect_class_brawn_3_demolish")).TimestampEnd is { } end &&
      Math.Abs((long)end - DateTimeOffset.Now.AddSeconds(10).ToUnixTimeMilliseconds()) < 1000, "Demolisher lasts 10 seconds");
Check(u[3].GetBuff(BuffType.ToolWorldDamage) == 0, "other Brawns do not gain Demolisher");

// Skill II: real hits through TakeDamage -> UnitIsDamaged, and a real killing blow, so the killer's last hit
// is counted exactly as live. The victim has 100 health.
void Hit(Unit attacker, Unit victim, float damage) => OnZone(() =>
{
    victim.TakeDamage(new DamageData(0, 0, damage, 0, 0, 0, 0, 0, false, false, false, false),
        attacker.CreateImpactData(casterPlayerId: attacker.PlayerId), false, attacker, attacker.Team);
    return true;
});
void Fresh(Unit victim) => OnZone(() =>
{
    victim.IsDead = false; victim.IsActive = true; victim.UpdateData(new UnitUpdate { Health = 100 });
    victim.RecentDamagers.Clear(); victim.RecentDamageTaken.Clear();
    foreach (var a in new[] { u[9], u[10] }) a.ActiveEffects = a.ActiveEffects.RemoveAll(e => e.Key == killerBunch.Key);
    return true;
});
bool Proc(Unit assister) => Has(assister, killerBunch.Id!);
Fresh(u[6]); Hit(u[9], u[6], 60); Hit(u[12], u[6], 40);
Check(u[6].IsDead, "the killing blow kills the victim");
Check(Proc(u[9]), "Skill II assist with the most damage (60 vs 40) triggers the on-kill perk");
Fresh(u[6]); Hit(u[9], u[6], 30); Hit(u[12], u[6], 30); Hit(u[12], u[6], 40);
Check(u[6].IsDead && !Proc(u[9]), "the killer's killing blow counts: 30 assist vs 70 kill triggers nothing");
Fresh(u[6]); Hit(u[9], u[6], 50); Hit(u[12], u[6], 50);
Check(Proc(u[9]), "a tie for the most damage triggers the on-kill perk");
Fresh(u[6]); Hit(u[9], u[6], 40); Hit(u[10], u[6], 45); Hit(u[12], u[6], 15);
Check(!Proc(u[9]), "another assister with more damage (45 vs 40) blocks the Skill II proc");
Check(!Proc(u[10]), "the top-damage assister without Skill II triggers nothing");
Fresh(u[6]); Hit(u[10], u[6], 70); Hit(u[12], u[6], 30);
Check(!Proc(u[10]), "an assist without Skill II triggers nothing even with the most damage");

// Skill II lead list: Accomplice players are told which enemy heroes they currently lead on damage, by the
// same TopDamagers rule, only when it changes, and again after a reconnect.
var leadSends = new List<(uint Player, object Connection, uint[] Victims)>();
object connection9 = new object(), connection10 = new object();
var connection = new Dictionary<uint, object> { [9] = connection9, [10] = connection10 };
zone.AssistLeadSender = playerId => connection.TryGetValue(playerId, out var c)
    ? (c, victims => leadSends.Add((playerId, c, victims.ToArray()))) : null;
uint[]? Refresh(uint player)
{
    int before = leadSends.Count;
    OnZone(() => { Call("RefreshAssistLeads"); return true; });
    return leadSends.Skip(before).Where(s => s.Player == player).Select(s => s.Victims).LastOrDefault();
}
Fresh(u[6]); Hit(u[9], u[6], 20); Hit(u[12], u[6], 15);
Check(Refresh(9) is [var led] && led == u[6].Id, "the Accomplice player leading on damage (20 vs 15) is told so");
Check(leadSends.All(s => s.Player != 10), "a player without Skill II is never sent a lead list");
Check(Refresh(9) == null, "an unchanged lead is not resent");
Hit(u[12], u[6], 10);
Check(Refresh(9) is { Length: 0 }, "losing the lead (20 vs 25) clears it");
Hit(u[9], u[6], 5);
Check(Refresh(9) is [var tied] && tied == u[6].Id, "a tie for the most damage counts as the lead, as the proc does");
connection[9] = new object();
Check(Refresh(9) is [var again] && again == u[6].Id, "a reconnected player is sent the current lead again");
OnZone(() => { u[6].RecentDamagers[u[9]] = DateTimeOffset.Now.AddSeconds(-1); return true; });
Check(Refresh(9) is { Length: 0 }, "the lead ends when the assist window for that damage runs out");
OnZone(() => { u[6].RecentDamagers[u[9]] = DateTimeOffset.Now.AddSeconds(10); return true; });
Check(Refresh(9) is [_], "and returns while the damage is still inside the window");
Hit(u[9], u[6], 50);
Check(u[6].IsDead && Refresh(9) is { Length: 0 }, "a dead victim is no longer listed");
// A spawned dummy has hero health and no player ID. Its damage record feeds
// Accomplice without granting real-player assists.
var updater = (UnitUpdater)typeof(GameZone).GetField("_defaultUnitUpdater", Any)!.GetValue(zone)!;
Unit CreateDevice(CardUnit card, TeamType team, Vector3 position, bool mapControlled = false) =>
    new((uint)Call("NewUnitId")!, new UnitInit
    {
        Key = card.Key, Team = team, Controlled = mapControlled,
        Transform = ZoneTransformHelper.ToZoneTransform(position, Quaternion.Identity),
    }, updater);

var practice = OnZone(() =>
{
    foreach (var unit in u.Values) unit.IsActive = true;
    ((UnitDataPlayer)dummyCard.Data!).Class = brawn.Key;
    return CreateDevice(dummyCard, TeamType.Team2, new Vector3(24, 5, 24), true);
});
Fresh(practice);
Hit(u[9], practice, 60);
Check(Refresh(9) is [var practiceLead] && practiceLead == practice.Id, "Accomplice lead list includes a damaged test dummy");
Hit(u[12], practice, 40);
Check(practice.IsDead && Proc(u[9]), "an Accomplice top-damage assist on a test dummy triggers the on-kill perk");
Check(Refresh(9) is { Length: 0 }, "the dead test dummy clears the Accomplice lead marker");

Fresh(practice);
Place(practice, new Vector3(24, 5, 24));
Hit(u[9], practice, 30);
Hit(u[12], practice, 70);
Check(practice.IsDead && !Proc(u[9]), "a non-leading test-dummy assist does not trigger Accomplice");
zone.AssistLeadSender = null;

OnZone(() =>
{
    var mineTarget = CreateDevice(dummyCard, TeamType.Team2, new Vector3(24, 5, 24), true);
    var friendlyMine = CreateDevice(mineCard, TeamType.Team2, new Vector3(24, 5, 24));
    var enemyMine = CreateDevice(mineCard, TeamType.Team1, new Vector3(24, 5, 24));
    var turret = CreateDevice(turretCard, TeamType.Team1, new Vector3(22, 5, 24), true);
    var owner = u.Values.Where(p => p.IsActive && !p.IsDead && p.Team == TeamType.Team1).MinBy(p => p.Id)!;
    var other = u.Values.First(p => p != owner && p.Team == TeamType.Team1);
    zone.ReceivedTurretTarget(other.PlayerId!.Value, turret.Id, mineTarget.Id);
    Check(turret.TurretTargetId != mineTarget.Id, "a second client cannot drive a map turret against a practice target");
    zone.ReceivedTurretTarget(owner.PlayerId!.Value, turret.Id, mineTarget.Id);
    Check(turret.TurretTargetId == mineTarget.Id, "a map turret accepts a practice target from its elected client");
    zone.ReceivedTurretTarget(other.PlayerId.Value, turret.Id, 0);
    Check(turret.TurretTargetId == mineTarget.Id, "a second client cannot clear the map turret's practice target");
    ((Action)Call("OnTick", 1UL)!)();
    Check(enemyMine.IsDead, "an enemy practice target triggers a mine in the zone tick");
    Check(!friendlyMine.IsDead, "a same-team practice target leaves a mine armed");
    var world = CreateDevice(worldDummy, TeamType.Team2, new Vector3(38, 5, 38), true);
    var worldMine = CreateDevice(mineCard, TeamType.Team1, world.Transform.Position);
    zone.ReceivedTurretTarget(owner.PlayerId.Value, turret.Id, world.Id);
    Check(turret.TurretTargetId == world.Id, "map turret targeting also accepts map-editor world dummies");
    ((Action)Call("OnTick", 2UL)!)();
    Check(worldMine.IsDead, "map-editor world dummies trigger opposing mines");
    var before = u[9].Stats!.GetValueOrDefault(ScoreType.Assists);
    u[9].ActiveEffects = u[9].ActiveEffects.RemoveAll(e => e.Key == killerBunch.Key);
    Call("UnitIsDamaged", world, 50f, u[9].CreateImpactData(casterPlayerId: u[9].PlayerId));
    world.Killed(world.CreateBlankImpactData());
    Check(Proc(u[9]) && u[9].Stats!.GetValueOrDefault(ScoreType.Assists) == before,
        "a device or hazard finishing a map-editor dummy triggers Accomplice without awarding a match assist");
    return true;
});

// Wire: message 109 (ushort count, uint unit ids), only to clients that advertised zone capability 7.
byte[] LeadBytes(int clientVersion)
{
    var sender = Stub<ISender>();
    var zoneService = new ServiceZone(sender);
    using (var ready = new MemoryStream())
    {
        using (var w = new BinaryWriter(ready, System.Text.Encoding.UTF8, true)) { w.Write(0x42504E47u); w.Write(clientVersion); }
        ready.Position = 0;
        typeof(ServiceZone).GetMethod("ReceiveZoneReady", Any)!.Invoke(zoneService, [new BinaryReader(ready)]);
    }
    zoneService.SendAssistLead([7u, 300u]);
    var sends = ((StubProxy)(object)sender).Calls.Where(c => c.Name == "Send" && c.Args[0] is BinaryWriter).ToList();
    var last = sends.Count == 0 ? null : (MemoryStream)((BinaryWriter)sends[^1].Args[0]!).BaseStream;
    return last == null ? [] : last.ToArray();
}
var old = LeadBytes(6);
Check(old.Length == 0 || old[1] != 109, "a version-6 client is never sent the lead list");
Check(LeadBytes(7).SequenceEqual(new byte[] { (byte)ServiceId.ServiceZone, 109, 2, 0, 7, 0, 0, 0, 44, 1, 0, 0 }),
    "a version-7 client gets message 109 with the count and unit ids");

var reduced = OnZone(() =>
{
    var now = DateTimeOffset.Now;
    u[13].IsDead = true; u[13].RespawnTime = now.AddSeconds(10);
    u[14].IsDead = true; u[14].RespawnTime = now.AddSeconds(10);
    u[2].IsDead = true; u[2].RespawnTime = now.AddSeconds(-1);
    typeof(GameZone).GetField("_respawnClock", Any)!.SetValue(zone, (Func<DateTimeOffset>)(() => now));
    return now;
});
Kill(u[12], u[6]);
Check(At(u[13].RespawnTime, reduced.AddSeconds(3)), "Skill III kill removes 70% of a dead teammate's remaining respawn time");
Check(u[14].RespawnTime is { } enemyAt && enemyAt > reduced.AddSeconds(9), "enemy respawn timers are untouched");
Check(At(u[2].RespawnTime, reduced.AddSeconds(-1)), "expired timers are left alone");
Check(zoneData.RespawnInfo[13] == (ulong)reduced.AddSeconds(3).ToUnixTimeMilliseconds(), "the shortened timer is published to clients");
OnZone(() => { u[12].IsDead = true; u[12].RespawnTime = reduced.AddSeconds(10); return true; });
Kill(u[12], u[6]);
Check(At(u[12].RespawnTime, reduced.AddSeconds(3)) && At(u[13].RespawnTime, reduced.AddSeconds(0.9)), "a posthumous kill shortens the killer's own timer too");
OnZone(() => { u[13].RespawnTime = reduced.AddSeconds(10); return true; });
Kill(u[5], u[6]);
Check(At(u[13].RespawnTime, reduced.AddSeconds(10)), "a kill without Skill III leaves timers alone");
OnZone(() =>
{
    var tuned = perkCards.Single(c => c.Id == ClassPerkCatalogue.Skill3Id);
    tuned.ClassPerk!.RespawnReductionPercent = 50;
    catalogue.Replicate(catalogue.All.Where(c => c.Id != tuned.Id).Append(tuned).ToList());
    u[12].IsDead = false;
    return true;
});
Kill(u[12], u[6]);
Check(At(u[13].RespawnTime, reduced.AddSeconds(5)), "CDB respawn reduction percent is used live");

// ---- Team respawn sync (RespawnLogic.sync_team_respawns, server-only CDB) ----
// A teammate's death moves every waiting teammate's timer out to the new one; sync_max_extra_seconds caps the
// added wait past a player's own timer; off, timers stay their own.
var respawnLogic = zoneData.MatchCard.RespawnLogic ??= new RespawnLogic { BaseRespawnTime = 10 };
void SetClock(DateTimeOffset at) => typeof(GameZone).GetField("_respawnClock", Any)!.SetValue(zone, (Func<DateTimeOffset>)(() => at));
(DateTimeOffset First, DateTimeOffset Second) TwoDeaths(bool sync, float? cap)
{
    respawnLogic.SyncTeamRespawns = sync; respawnLogic.SyncMaxExtraSeconds = cap;
    OnZone(() => { SetClock(reduced); return true; });
    Kill(u[5], u[14]);
    OnZone(() => { u[14].IsDead = true; return true; });   // Unit.Killed sets it right after the kill callback Kill() calls
    var first = u[14].RespawnTime!.Value;
    OnZone(() => { SetClock(reduced.AddSeconds(4)); return true; });
    Kill(u[5], u[6]);
    return (u[14].RespawnTime!.Value, u[6].RespawnTime!.Value);
}
var (syncedFirst, syncedSecond) = TwoDeaths(true, null);
Check(syncedFirst == syncedSecond && syncedSecond > reduced.AddSeconds(4),
    $"with sync on, a teammate's death resets a waiting player's timer to match ({syncedFirst:ss.fff} = {syncedSecond:ss.fff})");
Check(zoneData.RespawnInfo[u[14].PlayerId!.Value] == (ulong)syncedSecond.ToUnixTimeMilliseconds(), "the synced timer is published to clients");
var length = (syncedSecond - reduced.AddSeconds(4)).TotalSeconds;
var (cappedFirst, cappedSecond) = TwoDeaths(true, 2f);
Check(At(cappedFirst, reduced.AddSeconds(length + 2)) && cappedSecond > cappedFirst,
    $"sync_max_extra_seconds 2 caps the added wait at 2 s ({(cappedFirst - reduced).TotalSeconds:0.0} s of own {length:0.0} s)");
var (offFirst, offSecond) = TwoDeaths(false, null);
Check(At(offFirst, reduced.AddSeconds(length)) && offSecond > offFirst, "with sync off, each player keeps their own timer");
OnZone(() =>
{
    respawnLogic.SyncTeamRespawns = true; respawnLogic.SyncMaxExtraSeconds = null;
    SetClock(reduced); u[13].IsDead = true; u[13].RespawnTime = reduced.AddSeconds(2);
    return true;
});
Kill(u[5], u[6]);
Check(At(u[13].RespawnTime, reduced.AddSeconds(2)), "sync leaves the other team's timers alone");
respawnLogic.SyncTeamRespawns = false;
var wire = new MemoryStream(); using (var w = new BinaryWriter(wire, System.Text.Encoding.UTF8, true)) { respawnLogic.SyncTeamRespawns = true; respawnLogic.SyncMaxExtraSeconds = 5; respawnLogic.Write(w); }
var plain = new MemoryStream(); using (var w = new BinaryWriter(plain, System.Text.Encoding.UTF8, true)) { respawnLogic.SyncTeamRespawns = false; respawnLogic.SyncMaxExtraSeconds = null; respawnLogic.Write(w); }
Check(wire.ToArray().SequenceEqual(plain.ToArray()), "the sync fields are never written to clients");
var parsed = System.Text.Json.JsonSerializer.Deserialize<RespawnLogic>("{\"base_respawn_time\":15,\"sync_team_respawns\":true,\"sync_max_extra_seconds\":8}", JsonHelper.DefaultSerializerSettings)!;
Check(parsed is { BaseRespawnTime: 15, SyncTeamRespawns: true, SyncMaxExtraSeconds: 8 }, "the CDB names sync_team_respawns and sync_max_extra_seconds are read");

zone.Stop();
Console.WriteLine($"BNL_CLASS_PERKS_EXPANDED_FIXTURE_OK checks={checks}");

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
