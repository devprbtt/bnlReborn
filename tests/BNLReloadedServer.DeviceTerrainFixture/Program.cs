// Server-controlled devices against real terrain blocks (2026-12-08 owner report: "turrets seem to be shooting
// through a few blocks", "torpedoes are not working on Trondson"), on the real Paradise winter map with the real
// catalogue. Walls are written into an empty stretch of the map's air so every case is exact.
// args: <catalogue json copy> <map .bnlbin>
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using System.Text.Json;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Bots;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
int checks = 0, failures = 0;
void Check(bool ok, string name) { checks++; if (!ok) failures++; Console.WriteLine((ok ? "PASS " : "FAIL ") + name); }

var work = Directory.CreateTempSubdirectory("device-terrain-fixture-").FullName;
Directory.CreateDirectory(Path.Combine(work, "Configs"));
File.WriteAllText(Path.Combine(work, "Configs", "configs.json"),
    """{ "master_host": "127.0.0.1", "master_public_host": "127.0.0.1", "region_name": "fixture", "region_icon": "" }""");
Directory.SetCurrentDirectory(work);
((ServerCatalogue)Databases.Catalogue).Replicate(File.ReadAllText(args[0]).Deserialize<List<Card>>()!);
var custom = JsonSerializer.Deserialize<MapCustomData>(File.ReadAllBytes(args[1]).UnZip(), JsonHelper.DefaultSerializerSettings)!;
var map = custom.Map!;
map.Properties ??= new MapDataProps();
var trondson = Catalogue.Key("unit_hero_trondson");
var mode = Catalogue.Key("game_mode_custom");
var heroData = (UnitDataPlayer)Databases.Catalogue.GetCard<CardUnit>(trondson)!.Data!;
Dictionary<int, Key> Devices() => heroData.DefaultDevices!.Select((k, i) => (k, i)).ToDictionary(p => p.i + 1, p => p.k);
Dictionary<Key, int> Levels() => heroData.DefaultDevices!.Select(k => Databases.Catalogue.GetCard<CardDevice>(k)!.GroupKey).Distinct().ToDictionary(k => k, _ => 1);
var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var (id, team, nick) in new[] { (1u, TeamType.Team1, "owner"), (2u, TeamType.Team2, "enemy") })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = team, Hero = trondson, Nickname = nick, Devices = Devices(), DeviceLevels = Levels(), Perks = [] };
var dbPlayers = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
foreach (var id in players.Keys) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };

var zone = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode, ["get_GameInstanceId"] = "device-terrain-fixture" }), players);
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
var units = new Dictionary<uint, Unit>();
foreach (var id in players.Keys) units[id] = OnZone(() => (Unit)Call("CreatePlayerUnit", id, new ServiceZone(new NullSender()))!);
var owner = units[1]; var enemy = units[2];
void Place(Unit u, Vector3 p) { u.Transform = new ZoneTransform { Position = p, Rotation = new Vector3s(0, 0, 0) }; u.IsActive = true; }

// An empty box of air, high over the map, to build each case in.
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
var air = FindAir(20, 8, 10);
var ox = air.X; var oy = air.Y + 2; var oz = air.Z + 4;
Console.WriteLine($"working box at {air}, map {mb.SizeX}x{mb.SizeY}x{mb.SizeZ}");

// The stone id as this map stores it: read it off a stone cell of the map's own terrain.
ushort stoneId = 0;
for (var x = 0; x < mb.SizeX && stoneId == 0; x++) for (var y = 0; y < mb.SizeY && stoneId == 0; y++) for (var z = 0; z < mb.SizeZ && stoneId == 0; z++)
    if (!mb[x, y, z].IsAir && mb[x, y, z].Card.Id == "block_stone") stoneId = mb[x, y, z].Id;
void SetBlock(int x, int y, int z, ushort id, ushort vdata)
{
    var b = mb[x, y, z]; b.Id = id; b.VData = vdata; b.Damage = 0;
}
void Clear(int x, int y, int z) => SetBlock(x, y, z, 0, 0);
var cornerC111Cut = (ushort)(1 << (int)BlockCorner.C111);   // one corner cut: 7/8 of the cell is still stone

// 1. The shot rule on a single slope cell: solid where the stone is, open only in the cut corner.
OnZone(() =>
{
    SetBlock(ox, oy, oz, stoneId, cornerC111Cut);
    return true;
});
Console.WriteLine($"stone id {stoneId}: card {mb[ox, oy, oz].Card.Id} slope={mb[ox, oy, oz].Card.IsVisualSlope} vdata={mb[ox, oy, oz].VData:x} passable={mb[ox, oy, oz].IsPassable}");
Check(mb[ox, oy, oz].Card.Id == "block_stone" && mb[ox, oy, oz].VData == cornerC111Cut, "a real stone slope cell with one corner cut is in place");
var grid = new BotGrid(mb, TeamType.Team1);
var cell = new Vector3(ox, oy, oz);
Check(!grid.ShotClearAt(cell + new Vector3(0.25f, 0.25f, 0.25f)), "a point in the stone part of a cut slope stops a shot");
Check(grid.ShotClearAt(cell + new Vector3(0.95f, 0.95f, 0.95f)), "a point in the cut corner lets a shot through");
Check(!grid.Visible(cell + new Vector3(-3f, 0.4f, 0.5f), cell + new Vector3(4f, 0.4f, 0.5f)), "a line through the stone half of the cell is not a clear line of fire");
Check(grid.FirstBlocked(cell + new Vector3(-3f, 0.4f, 0.5f), cell + new Vector3(4f, 0.4f, 0.5f)) is { } stop && stop.X >= ox - 0.01f && stop.X < ox + 0.5f,
    "a shot along that line stops at the stone face");
OnZone(() => { Clear(ox, oy, oz); return true; });

// 2. A real Engineer turret with an enemy behind a wall of cut-slope stone.
var turretCard = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_device_engineer_turret"))!;
var turretAt = new Vector3(ox + 1.5f, oy + 0.5f, oz + 0.5f);
var enemyAt = new Vector3(ox + 9.5f, oy, oz + 0.5f);
void Wall(int x, ushort vdata) { for (var y = oy - 1; y <= oy + 3; y++) for (var z = oz - 2; z <= oz + 2; z++) SetBlock(x, y, z, stoneId, vdata); }
void Unwall(int x) { for (var y = oy - 1; y <= oy + 3; y++) for (var z = oz - 2; z <= oz + 2; z++) Clear(x, y, z); }
var turret = OnZone(() =>
{
    Place(owner, new Vector3(ox + 1.5f, oy + 4f, oz - 3f));
    Place(enemy, enemyAt);
        Wall(ox + 5, cornerC111Cut); Wall(ox + 6, cornerC111Cut);
    var t = (Unit)Call("CreateUnit", turretCard, new ZoneTransform { Position = turretAt }, owner, null, false, false)!;
    t.IsActive = true;
    return t;
});
Check((bool)Call("ServerControlsDevice", turret.Id)!, "the server drives the human player's turret");
var hpBefore = enemy.HealthPercentage;
for (var i = 0; i < 60; i++) OnZone(() => { Call("StepBotDeviceWeapons", 0.05f); return true; });
Console.WriteLine($"behind cut-slope stone: enemy hp {hpBefore:0.00} -> {enemy.HealthPercentage:0.00}, turret target {turret.TurretTargetId}");
Check(enemy.HealthPercentage >= hpBefore, "a turret does not hit an enemy behind two cells of cut-slope stone");
Check(turret.TurretTargetId != enemy.Id, "and does not lock on to it");
OnZone(() => { Unwall(ox + 5); Unwall(ox + 6); return true; });
for (var i = 0; i < 60; i++) OnZone(() => { Call("StepBotDeviceWeapons", 0.05f); return true; });
Console.WriteLine($"wall removed: enemy hp {hpBefore:0.00} -> {enemy.HealthPercentage:0.00}");
Check(enemy.HealthPercentage < hpBefore, "with the wall gone the same turret hits the enemy (the setup can hit)");
OnZone(() => { Call("RemoveUnit", turret.Id, "fixture"); return true; });

// 3. Trondson's real Tunneling Torpedo, placed on a stone wall, drilling into it with nobody's client driving it.
var torpedoCard = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_device_trondson_torpedo"))!;
Quaternion IntoPlusX()
{
    foreach (var deg in new[] { 90f, -90f })
    {
        var q = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, deg * MathF.PI / 180f);
        var back = ZoneTransformHelper.ToQuaternion(ZoneTransformHelper.ToVector3s(q));
        if (Vector3.Distance(Vector3.Transform(-Vector3.UnitY, back), Vector3.UnitX) < 0.05f) return q;
    }
    throw new Exception("no rotation points the drill along +x");
}
string RunTorpedo(string name, ushort vdata, int thickness)
{
    var wallX = ox + 6;
    var start = new Vector3(wallX - 0.5f, oy + 0.5f, oz + 0.5f);
    var torpedo = OnZone(() =>
    {
        Place(enemy, new Vector3(ox + 1.5f, oy + 5f, oz - 4f));
        for (var x = wallX; x < wallX + thickness; x++) Wall(x, vdata);
        var u = (Unit)Call("CreateUnit", torpedoCard, ZoneTransformHelper.ToZoneTransform(start, IntoPlusX()), owner, null, true, true)!;
        u.IsActive = true;
        // Built on the wall's face, as the build tool places it: breaking that block detaches it (OnDetached).
        if (!mb.AttachToBlock(u, new Vector3s(wallX, oy, oz), BlockFace.Left)) throw new Exception("attach failed");
        return u;
    });
    var dir = Vector3.Transform(-Vector3.UnitY, ZoneTransformHelper.ToQuaternion(torpedo.Transform.Rotation));
    var lowest = start.Y; var dug = 0;
    for (var t = 0f; t < 6f; t += 0.05f)
    {
        OnZone(() => { Call("StepBotDeviceWeapons", 0.05f); Call("StepBotDeviceFalls", 0.05f); return true; });
        if (torpedo.IsDead) break;
        lowest = MathF.Min(lowest, torpedo.Transform.Position.Y);
    }
    for (var x = wallX; x < wallX + thickness; x++) if (mb[x, oy, oz].IsAir) dug++;
    var end = torpedo.Transform.Position;
    var line = $"{name}: dir {dir} start {start} end {end} lowest y {lowest:0.00} hits {torpedo.HitCount} dug {dug}/{thickness} dead {torpedo.IsDead} attached {torpedo.AttachedTo}";
    Console.WriteLine(line);
    Check(torpedo.HitCount > 0, $"{name}: the torpedo drills the wall it was placed on");
    Check(dug == thickness, $"{name}: it tunnels through all {thickness} cells within 6 s, as the 50 Hz client drill did ({dug})");
    Check(end.X > start.X + 1.5f || torpedo.IsDead && dug >= 2, $"{name}: it advances into its tunnel");
    Check(torpedo.AttachedTo == null, $"{name}: breaking the block it was placed on detached it");
    Check(lowest > start.Y - 0.01f, $"{name}: it keeps its line instead of dropping out of the tunnel (lowest y {lowest:0.00} from {start.Y})");
    OnZone(() => { if (!torpedo.IsDead) Call("RemoveUnit", torpedo.Id, "fixture"); for (var x = wallX; x < wallX + thickness; x++) Unwall(x); return true; });
    return line;
}
RunTorpedo("full stone wall", 0, 4);
RunTorpedo("cut-slope stone wall", cornerC111Cut, 4);

zone.Stop();
Console.WriteLine(failures == 0 ? $"BNL_DEVICE_TERRAIN_FIXTURE_OK checks={checks}" : $"BNL_DEVICE_TERRAIN_FIXTURE_FAILED {failures}/{checks}");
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
