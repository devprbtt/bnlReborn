// Real-catalogue checks for loadout validation: another hero's perks or another class's devices must not get
// into a saved loadout (SetLoadout), a loaded one (GetLoadoutForHero) or the lobby, while every legitimate loadout
// (defaults, own hero perks, own class devices and their skins) still passes.
// Usage: dotnet run -- <live-cards.json>
using System.Reflection;
using System.Text.Json;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.Servers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Service;

int checks = 0, failures = 0;
void Check(bool pass, string name) { checks++; if (!pass) failures++; Console.WriteLine((pass ? "PASS " : "FAIL ") + name); }

var cards = JsonSerializer.Deserialize<List<Card>>(File.ReadAllText(args[0]), JsonHelper.DefaultSerializerSettings)!;
((ServerCatalogue)Databases.Catalogue).Replicate(cards);
Key K(string id) => Catalogue.Key(id);
var genie = K("unit_hero_djinn");
var eliza = K("unit_hero_doc_eliza");
var radar = K("device_generic_radar");
var elizaPerk = CatalogueHelper.GlobalLogic.Perks!.Heroes![eliza][0];
var geniePerk = CatalogueHelper.GlobalLogic.Perks!.Heroes![genie][0];

// The reported exploit: Genie with a Doc Eliza hero perk and the Brawn-only radar next to heal and ammo stations.
Check(!LoadoutRules.CanUseDevice(genie, radar), "radar is not a Genie (Brains) device");
Check(LoadoutRules.CanUseDevice(K("unit_hero_abe"), radar), "radar is a Brawn device");
Check(LoadoutRules.CanUseDevice(genie, K("device_generic_heal_station_djinn")), "Genie may use a heal station skin of her class device");
Check(!LoadoutRules.CanUseDevice(genie, K("device_eliza_acid_trap")), "Genie may not use Doc's special device");
Check(!LoadoutRules.CanUsePerk(genie, elizaPerk), "Genie may not use a Doc Eliza hero perk");
Check(LoadoutRules.CanUsePerk(genie, geniePerk), "Genie may use her own hero perk");

var devices = CatalogueHelper.GetDefaultDevices(genie)!;
devices[2] = radar;
var perks = new List<Key> { elizaPerk };
var removed = LoadoutRules.Sanitize(genie, devices, perks);
Check(removed.Contains(radar) && removed.Contains(elizaPerk) && !devices.ContainsValue(radar) && perks.Count == 0,
    "sanitizing the reported loadout drops the radar and the Doc perk");
Check(devices.Count == 5 && devices[1] == K("device_djinn_lamp"), "the rest of that loadout is kept");

// Every hero's legitimate loadouts survive untouched.
var classPerks = CatalogueHelper.GetCards<CardPerk>(CardCategory.Perk).Where(p => p.SlotType == PerkSlotType.Class).ToList();
int heroes = 0, intact = 0;
foreach (var hero in CatalogueHelper.GetHeroes())
{
    heroes++;
    var ok = true;
    var defaults = CatalogueHelper.GetDefaultDevices(hero)!;
    ok &= LoadoutRules.Sanitize(hero, defaults.ToDictionary(), []).Count == 0;
    foreach (var perk in CatalogueHelper.GlobalLogic.Perks.Heroes.GetValueOrDefault(hero) ?? [])
        ok &= LoadoutRules.Sanitize(hero, defaults.ToDictionary(), [perk]).Count == 0;
    var heroClass = ClassPerkCatalogue.HeroClass(hero);
    foreach (var perk in classPerks)
        ok &= LoadoutRules.CanUsePerk(hero, perk.Key) == (ClassPerkCatalogue.ClassOf(perk.Id) == heroClass);
    var heroData = (UnitDataPlayer)hero.GetCard<CardUnit>()!.Data!;
    foreach (var baseDevice in heroData.Class.GetCard<CardHeroClass>()!.AvailableDevices!)
        ok &= LoadoutRules.CanUseDevice(hero, baseDevice);
    if (ok) intact++; else Console.WriteLine($"  rejected a legitimate item for {hero}");
}
Check(heroes >= 15 && intact == heroes, $"defaults, own hero perks, own class perks and class devices pass for all {heroes} heroes");
Check(LoadoutRules.Sanitize(genie, CatalogueHelper.GetDefaultDevices(genie), [geniePerk, CatalogueHelper.GlobalLogic.Perks.Heroes[genie][1]]).Count == 1,
    "only one hero perk per loadout");

// Verify the match factory, which must leave the saved selection untouched.
var updater = new UnitUpdater((_, _) => { }, (_, _, _) => { }, (_, _, _, _) => { },
    (_, _) => { }, (_, _) => { }, (_, _, _, _, _, _, _, _) => false, _ => [],
    (_, _) => true, (_, _, _, _, _, _, _, _) => { }, () => 7500,
    (_, _, _, _) => { }, (_, _, _) => { }, (_, _, _) => { },
    (_, _) => { }, (_, _) => { }, (_, _, _) => { }, _ => { }, u => u.Id, _ => null, _ => false);
var arena = new DummyGameInitiator(CatalogueHelper.ModeCustom,
    new MapData { Match = BNLReloadedServer.BaseTypes.MatchType.ShieldRush2 }, TeamType.Team1, false);

Unit Spawn(Key hero, Dictionary<int, Key>? selected, List<Key>? selectedPerks = null, CardMatch? match = null) =>
    CatalogueFactory.CreatePlayerUnit(101, 7, new ZoneTransform(),
        new PlayerLobbyState { PlayerId = 7, Hero = hero, Team = TeamType.Team1, Devices = selected, Perks = selectedPerks },
        arena, match ?? arena.MatchCard, updater)!;

var partial = CatalogueHelper.GetDefaultDevices(genie)!;
var missingDevice = partial[3];
partial[3] = partial[4];
partial.Remove(4);
var matchPlayer = Spawn(genie, partial);
var completed = matchPlayer.Devices;
Check(completed.Count == 6 && completed[3].DeviceKey == partial[3] && !partial.ContainsKey(4),
    "match fills the gap when the slot's default is already equipped, preserving picks and source data");
Check(completed.Values.Select(d => d.DeviceKey.GetCard<CardDevice>()!.GroupKey).Distinct().Count() == 6,
    "filled slots do not add duplicate device groups");
Check(completed.Values.All(d => matchPlayer.DeviceLevels.TryGetValue(d.DeviceKey.GetCard<CardDevice>()!.GroupKey, out var level) && level == 1),
    "every equipped group has a build level, even when the saved loadout has no levels");
var expected = CatalogueHelper.GetDefaultDevices(genie)!;
var repaired = Spawn(genie, new Dictionary<int, Key> { [2] = expected[2], [3] = K("missing_card") }).Devices;
Check(repaired[1].DeviceKey == expected[1] && repaired[3].DeviceKey == missingDevice && repaired.Count == 6,
    "match restores a missing hero device and replaces an unavailable item with the authored default");
Check(CatalogueHelper.GetHeroes().All(hero => Spawn(hero, null).Devices.Count == 6),
    "every playable hero can start a match from an empty loadout");
var brains3 = K(ClassPerkCatalogue.Brains3Id);
Check(Spawn(genie, partial, [brains3]).Devices.ContainsKey(7) && !completed.ContainsKey(7),
    "slot seven is filled only when granted by Brains III");
var timeTrial = new CardMatch { Data = new MatchDataTimeTrial() };
Check(Spawn(genie, partial, match: timeTrial).Devices.Count == partial.Count,
    "authored Time Assault loadout keeps intentional gaps");

// The SetLoadout RPC (the hero menu outside the lobby) stores only the checked loadout.
var saved = new List<LobbyLoadout>();
var database = DispatchProxy.Create<IPlayerDatabase, RecordingDatabase>();
((RecordingDatabase)(object)database).Saved = saved;
var sender = DispatchProxy.Create<ISender, RecordingDatabase>();
sender.AssociatedPlayerId = 7;
var service = (ServicePlayer)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(ServicePlayer));
var fields = typeof(ServicePlayer).GetFields(BindingFlags.Instance | BindingFlags.NonPublic);
fields.First(f => f.FieldType == typeof(ISender)).SetValue(service, sender);
fields.First(f => f.Name == "_playerDatabase").SetValue(service, database);
void SetLoadout(LobbyLoadout loadout)
{
    var stream = new MemoryStream();
    var writer = new BinaryWriter(stream);
    writer.Write((byte)30);
    LobbyLoadout.WriteRecord(writer, loadout);
    stream.Position = 0;
    service.Receive(new BinaryReader(stream));
}
var exploit = CatalogueHelper.GetDefaultDevices(genie)!;
exploit[2] = radar;
exploit[3] = K("device_generic_heal_station");
exploit[4] = K("device_generic_ammo_resupply");
SetLoadout(new LobbyLoadout { HeroKey = genie, Devices = exploit, Perks = [elizaPerk], SkinKey = Key.None });
Check(saved.Count == 1 && !saved[0].Devices!.ContainsValue(radar) && saved[0].Perks!.Count == 0 &&
      saved[0].Devices!.ContainsValue(K("device_generic_heal_station")) && saved[0].Devices!.ContainsValue(K("device_generic_ammo_resupply")),
    "SetLoadout stores Genie's loadout without the radar or the Doc perk, keeping heal and ammo stations");
SetLoadout(new LobbyLoadout { HeroKey = K("device_generic_radar"), Devices = exploit, Perks = [], SkinKey = Key.None });
Check(saved.Count == 1, "SetLoadout for a key that is not a hero is ignored");
SetLoadout(new LobbyLoadout { HeroKey = eliza, Devices = CatalogueHelper.GetDefaultDevices(eliza), Perks = [elizaPerk], SkinKey = Key.None });
Check(saved.Count == 2 && saved[1].Perks!.SequenceEqual([elizaPerk]), "Doc Eliza saves her own perk unchanged");

// Skin variants are alternate appearances for the single mandatory hero slot.
foreach (var hero in CatalogueHelper.GetHeroes())
{
    var heroData = (UnitDataPlayer)hero.GetCard<CardUnit>()!.Data!;
    foreach (var variant in heroData.SpecialDevices!)
    {
        Check(LoadoutRules.CanUseDeviceInSlot(hero, variant, 1), "hero block skin remains valid in slot 1 " + variant);
        for (int slot = 2; slot <= 7; slot++)
            Check(!LoadoutRules.CanUseDeviceInSlot(hero, variant, slot), "hero block skin rejected in utility slot " + slot + " " + variant);
        var duplicate = CatalogueHelper.GetDefaultDevices(hero)!;
        duplicate[2] = variant; duplicate[7] = variant;
        var filtered = LoadoutRules.Sanitize(hero, duplicate, []);
        Check(filtered.Contains(variant) && duplicate[1] == heroData.SpecialDevices[0] &&
              !duplicate.ContainsKey(2) && !duplicate.ContainsKey(7), "old duplicate loadout repaired " + variant);
        var beforeSaved = saved.Count;
        var payload = CatalogueHelper.GetDefaultDevices(hero)!;
        payload[1] = variant; payload[2] = variant;
        SetLoadout(new LobbyLoadout { HeroKey = hero, Devices = payload, Perks = [], SkinKey = Key.None });
        Check(saved.Count == beforeSaved + 1 && saved.Last().Devices![1] == variant &&
              !saved.Last().Devices!.ContainsKey(2), "SetLoadout keeps chosen skin only in slot 1 " + variant);
    }
}

Console.WriteLine($"LOADOUT_RULES checks={checks} failures={failures}");
return failures == 0 ? 0 : 1;

public class RecordingDatabase : DispatchProxy
{
    public List<LobbyLoadout> Saved = [];
    private uint? _player;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null) return null;
        if (method.Name == "UpdateLoadout") Saved.Add((LobbyLoadout)args![2]!);
        if (method.Name == "set_AssociatedPlayerId") _player = (uint?)args![0];
        if (method.Name == "get_AssociatedPlayerId") return _player;
        var type = method.ReturnType;
        return type == typeof(void) || !type.IsValueType ? null : Activator.CreateInstance(type);
    }
}
