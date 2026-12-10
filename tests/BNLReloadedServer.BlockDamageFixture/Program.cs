// Block damage adds up exactly (2026-12-09 report: "Foam has 50 HP but takes 3 dig tool hits instead of 2; sandbags have
// 100 HP and 15 toughness but take 11 dig tool hits instead of 10"). Real live catalogue and map; hits go through
// MapBinary.DamageBlock and SplashDamageBlocks as the zone applies them.
// args: <catalogue json copy> <map .bnlbin>
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
int checks = 0, failures = 0;
void Check(bool ok, string name) { checks++; if (!ok) failures++; Console.WriteLine((ok ? "PASS " : "FAIL ") + name); }

var work = Directory.CreateTempSubdirectory("block-damage-fixture-").FullName;
Directory.CreateDirectory(Path.Combine(work, "Configs"));
File.WriteAllText(Path.Combine(work, "Configs", "configs.json"),
    """{ "master_host": "127.0.0.1", "master_public_host": "127.0.0.1", "region_name": "fixture", "region_icon": "" }""");
Directory.SetCurrentDirectory(work);
((ServerCatalogue)Databases.Catalogue).Replicate(File.ReadAllText(args[0]).Deserialize<List<Card>>()!);
var custom = JsonSerializer.Deserialize<MapCustomData>(File.ReadAllBytes(args[1]).UnZip(), JsonHelper.DefaultSerializerSettings)!;
var map = custom.Map!;
map.Properties ??= new MapDataProps();
var hero = Catalogue.Key("unit_hero_trondson");
var mode = Catalogue.Key("game_mode_custom");
var heroData = (UnitDataPlayer)Databases.Catalogue.GetCard<CardUnit>(hero)!.Data!;
Dictionary<int, Key> Devices() => heroData.DefaultDevices!.Select((k, i) => (k, i)).ToDictionary(p => p.i + 1, p => p.k);
Dictionary<Key, int> Levels() => heroData.DefaultDevices!.Select(k => Databases.Catalogue.GetCard<CardDevice>(k)!.GroupKey).Distinct().ToDictionary(k => k, _ => 1);
var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var (id, team, nick) in new[] { (1u, TeamType.Team1, "owner"), (2u, TeamType.Team2, "a"), (3u, TeamType.Team2, "b") })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = team, Hero = hero, Nickname = nick, Devices = Devices(), DeviceLevels = Levels(), Perks = [] };
var dbPlayers = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
foreach (var id in players.Keys) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };

var zone = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode, ["get_GameInstanceId"] = "block-damage-fixture" }), players);
object? Call(string name, params object?[] a) => typeof(GameZone).GetMethod(name, Any)!.Invoke(zone, a);
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
}
var mb = (MapBinary)typeof(GameZone).GetProperty("MapBinary", Any)!.GetValue(zone)!;
var zoneData = typeof(GameZone).GetField("_zoneData", Any)!.GetValue(zone)!;
((ZonePhase)zoneData.GetType().GetField("Phase")!.GetValue(zoneData)!).PhaseType = ZonePhaseType.Assault;
(int X, int Y, int Z) FindAir(int sx, int sy, int sz)
{
    for (var y = mb.SizeY - sy - 2; y > 4; y--)
    for (var x = 4; x + sx < mb.SizeX - 4; x += 3)
    for (var z = 4; z + sz < mb.SizeZ - 4; z += 3)
    {
        var ok = true;
        for (var i = 0; i < sx && ok; i++) for (var j = 0; j < sy && ok; j++) for (var k = 0; k < sz && ok; k++)
            ok = mb[x + i, y + j, z + k].IsAir;
        if (ok) return (x, y, z);
    }
    throw new Exception("no air box");
}
var air = FindAir(6, 6, 6);
var cell = new Vector3s(air.X + 2, air.Y + 2, air.Z + 2);
ushort IdOf(string key)
{
    for (ushort id = 1; id < 4096; id++)
        try { if (BlockCardsCache.GetCard(id).Id == key) return id; } catch { }
    throw new Exception("no block " + key);
}
var digDamage = 25f;   // every hero's dig tool: world_damage 25, mining
DamageData Hit(float blockDamage, bool mining = true) => new(0, 0, 0, 0, 0, blockDamage, 0, 0, mining, false, false, false);

// Hits until the cell is air (at most 300).
int HitsToBreak(string key, float blockDamage)
{
    var id = IdOf(key);
    var hits = OnZone(() =>
    {
        var b = mb[cell]; b.Id = id; b.VData = 0; b.Damage = 0;
        var n = 0;
        while (!mb[cell].IsAir && n < 300) { mb.DamageBlock(cell, Hit(blockDamage), null); n++; }
        if (!mb[cell].IsAir) mb.RemoveBlock(cell);
        return n;
    });
    return hits;
}
int Expected(string key, float blockDamage)
{
    var h = BlockCardsCache.GetCard(IdOf(key)).Health!;
    return (int)MathF.Ceiling(h.MaxHealth / MathF.Max(blockDamage - h.Toughness, 1e-6f) - 1e-4f);
}
foreach (var (key, dmg) in new[] { ("block_foam", digDamage), ("block_sandbag", digDamage) })
{
    var h = BlockCardsCache.GetCard(IdOf(key)).Health!;
    var n = HitsToBreak(key, dmg);
    Console.WriteLine($"{key}: {h.MaxHealth} HP, toughness {h.Toughness}, {dmg} per hit -> {n} hits (expected {Expected(key, dmg)})");
    Check(n == Expected(key, dmg), $"{key} breaks in {Expected(key, dmg)} dig hits ({n})");
}
// Hits whose share is a fraction of a byte step, both ways: none may break the block a hit early or late.
var foamHp = BlockCardsCache.GetCard(IdOf("block_foam")).Health!.MaxHealth;
foreach (var per in new[] { 2.5f, 3.3f, 6.25f, 7f, 12.5f, 16.6667f, 24.9f, 25.1f, 49.9f })
{
    var damage = foamHp * per / 50f;   // scaled to foam's health so the share of a hit is per/50
    var n = HitsToBreak("block_foam", damage);
    Check(n == Expected("block_foam", damage), $"foam hit for {per / 50f:P2} of its health breaks in {Expected("block_foam", damage)} hits ({n})");
}

zone.Stop();
Console.WriteLine(failures == 0 ? $"BNL_BLOCK_DAMAGE_FIXTURE_OK checks={checks}" : $"BNL_BLOCK_DAMAGE_FIXTURE_FAILED {failures}/{checks}");
return failures == 0 ? 0 : 1;

static T Stub<T>(Dictionary<string, object?>? returns = null) where T : class
{
    var value = DispatchProxy.Create<T, StubProxy>();
    ((StubProxy)(object)value).Returns = returns ?? [];
    return value;
}

public class StubProxy : DispatchProxy
{
    public Dictionary<string, object?> Returns = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method == null) return null;
        if (Returns.TryGetValue(method.Name, out var value)) return value;
        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type == typeof(bool)) return method.Name is "UsesPhaseBarriers" or "AllowsTeamCommunication";
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

public sealed class NullSender : ISender
{
    public uint? AssociatedPlayerId { get; set; }
    public int SenderCount => 1;
    public void Send(BinaryWriter writer) { }
    public void Send(byte[] buffer) { }
    public void SendExcept(BinaryWriter writer, List<Guid> excluded) { }
    public void Subscribe(Guid id) { }
    public void Unsubscribe(Guid id) { }
    public void UnsubscribeAll() { }
}
