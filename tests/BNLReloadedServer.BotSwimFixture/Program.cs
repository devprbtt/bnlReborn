// Server bots in water on a real water map (Lake House: surface 5.5, kill line 0.5) with the real catalogue. The client
// floats heroes on a slab 0.3 under the surface (MapPlane movement bound); server bots used to sink through it to the
// kill line and die ("bots drown").
// args: <catalogue json copy> <water map .bnlbin> [crossing seconds, default 12, use 32 for Beach Base]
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

var work = Directory.CreateTempSubdirectory("bot-swim-fixture-").FullName;
Directory.CreateDirectory(Path.Combine(work, "Configs"));
File.WriteAllText(Path.Combine(work, "Configs", "configs.json"),
    """{ "master_host": "127.0.0.1", "master_public_host": "127.0.0.1", "region_name": "fixture", "region_icon": "" }""");
Directory.SetCurrentDirectory(work);
((ServerCatalogue)Databases.Catalogue).Replicate(File.ReadAllText(args[0]).Deserialize<List<Card>>()!);
var custom = JsonSerializer.Deserialize<MapCustomData>(File.ReadAllBytes(args[1]).UnZip(), JsonHelper.DefaultSerializerSettings)!;
var map = custom.Map!;
map.Properties ??= new MapDataProps();
Console.WriteLine($"map plane {map.Properties.Plane} at {map.Properties.PlanePosition}, kill {map.Properties.KillPosition}");
var hero = Catalogue.Key("unit_hero_magnus");
var mode = Catalogue.Key("game_mode_custom");
var heroData = (UnitDataPlayer)Databases.Catalogue.GetCard<CardUnit>(hero)!.Data!;
Dictionary<int, Key> Devices() => heroData.DefaultDevices!.Select((k, i) => (k, i)).ToDictionary(p => p.i + 1, p => p.k);
Dictionary<Key, int> Levels() => heroData.DefaultDevices!.Select(k => Databases.Catalogue.GetCard<CardDevice>(k)!.GroupKey).Distinct().ToDictionary(k => k, _ => 1);
var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var (id, team, nick) in new[] { (1u, TeamType.Team1, "bot"), (2u, TeamType.Team2, "enemy"), (3u, TeamType.Team1, "old bot") })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = team, Hero = hero, Nickname = nick, Devices = Devices(), DeviceLevels = Levels(), Perks = [] };
var dbPlayers = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
foreach (var id in players.Keys) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };

var zone = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode, ["get_GameInstanceId"] = "bot-swim-fixture" }), players);
object? Call(string name, params object?[] a) => typeof(GameZone).GetMethod(name, Any)!.Invoke(zone, a);
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(20)).GetAwaiter().GetResult();
}
var mb = (MapBinary)typeof(GameZone).GetProperty("MapBinary", Any)!.GetValue(zone)!;
var zoneData = typeof(GameZone).GetField("_zoneData", Any)!.GetValue(zone)!;
((ZonePhase)zoneData.GetType().GetField("Phase")!.GetValue(zoneData)!).PhaseType = ZonePhaseType.Assault;
var units = new Dictionary<uint, Unit>();
foreach (var id in players.Keys) units[id] = OnZone(() => (Unit)Call("CreatePlayerUnit", id, new ServiceZone(new NullSender()))!);
void Place(Unit u, Vector3 p) { u.Transform = new ZoneTransform { Position = p, Rotation = new Vector3s(0, 0, 0) }; u.IsActive = true; }
var botsField = (Dictionary<uint, ServerBot>)typeof(GameZone).GetField("_bots", Any)!.GetValue(zone)!;
var botZone = (IBotZone)zone;

// 1. The zone gives the map its water.
var plane = map.Properties.PlanePosition;
Check(mb.WaterPlane == plane && MathF.Abs(mb.WaterFloor!.Value - (plane - 0.3f)) < 1e-4f, $"zone sets the water plane {mb.WaterPlane} and floor {mb.WaterFloor}");
var floor = mb.WaterFloor!.Value;
var water = new BotGrid(mb, TeamType.Team1);

// Open deep water: no block from the seabed up to well above the surface, and the bed far below the wading depth.
bool OpenDeep(int x, int z)
{
    for (var y = (int)MathF.Floor(plane - 2.5f); y <= (int)plane + 4; y++)
        if (y >= 0 && !mb[x, y, z].IsAir) return false;
    return true;
}
(int X, int Z)? deep = null;
var centre = new Vector2(mb.SizeX / 2f, mb.SizeZ / 2f);
for (var x = 2; x < mb.SizeX - 2; x++)
for (var z = 2; z < mb.SizeZ - 2; z++)
{
    if (!OpenDeep(x, z) || !OpenDeep(x + 1, z) || !OpenDeep(x - 1, z) || !OpenDeep(x, z + 1) || !OpenDeep(x, z - 1)) continue;
    // with land (a block top at or above the swim cell) within 4..10 m
    var near = false;
    for (var dx = -10; dx <= 10 && !near; dx++)
    for (var dz = -10; dz <= 10 && !near; dz++)
    {
        var d = MathF.Sqrt(dx * dx + dz * dz);
        if (d < 4 || d > 10) continue;
        int lx = x + dx, lz = z + dz, sy = (int)MathF.Floor(floor);
        if (lx < 0 || lz < 0 || lx >= mb.SizeX || lz >= mb.SizeZ) continue;
        for (var y = sy; y <= sy + 1 && !near; y++)
            if (water.Standable(lx, y, lz) && water.Supports(lx, y - 1, lz)) near = true;
    }
    if (!near) continue;
    if (deep == null || Vector2.Distance(new(x, z), centre) < Vector2.Distance(new(deep.Value.X, deep.Value.Z), centre)) deep = (x, z);
}
Check(deep != null, $"found open deep water next to land at {deep}");
if (deep == null) { Console.WriteLine($"{checks - failures}/{checks} passed"); return 1; }
var spot = new Vector3(deep.Value.X + 0.5f, 0, deep.Value.Z + 0.5f);

// 2. Grid: the swim cell is standable on the slab, the slab cell is closed, and a point in the water swims.
int sx = deep.Value.X, sz = deep.Value.Z, swimY = (int)MathF.Floor(floor);
Check(water.Standable(sx, swimY, sz) && !water.Clear(sx, swimY - 1, sz) && !water.Standable(sx, swimY - 1, sz),
    $"swim cell y={swimY} standable on the slab, slab y={swimY - 1} closed");
Check(water.SurfaceAt(spot with { Y = plane + 1.5f }, 1f) is { } rest && MathF.Abs(rest - floor) < 1e-4f, $"surface in open water is the water floor {floor}");
Check(water.Swimming(spot with { Y = floor }) && !water.Swimming(spot with { Y = plane + 0.1f }), "at the water floor swims; above the surface does not");

// 3. A bot dropped into deep water with an enemy on land: floats, never sinks, swims to land, survives.
(float MinY, bool Died, bool Landed, float MaxSwimSpeed, int Swims, Vector3 End) Drop(uint id, float seconds, Vector3 enemyAt)
{
    botsField.Clear();
    var bot = new ServerBot(id, hero, TeamType.Team1, "[BOT] swimmer", 7);
    typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(bot, 1e9f);
    botsField[id] = bot;
    OnZone(() =>
    {
        foreach (var u in units.Values) Place(u, new Vector3(2.5f, mb.SizeY - 3f, 2.5f));   // out of the way
        Place(units[id], spot with { Y = plane + 2f }); Place(units[2], enemyAt); return true;
    });
    float minY = float.MaxValue, maxSwim = 0f; var died = false; var landed = false;
    int inWater = 0, uprightInWater = 0, ashore = 0, crouchedAshore = 0;
    var last = units[id].Transform.Position;
    for (var t = 0f; t < seconds; t += 0.05f)
    {
        OnZone(() => { bot.Tick(botZone, 0.05f); return true; });
        var p = units[id].Transform.Position;
        if (units[id].IsDead) { died = true; break; }
        minY = MathF.Min(minY, p.Y);
        var submerged = water.Swimming(p);
        if (submerged)
        {
            inWater++;
            if (!units[id].Transform.IsCrouch) uprightInWater++;
        }
        else if (inWater > 0)
        {
            ashore++;
            if (units[id].Transform.IsCrouch) crouchedAshore++;
        }
        var swimming = submerged && water.Swimming(last);
        if (swimming) maxSwim = MathF.Max(maxSwim, new Vector2(p.X - last.X, p.Z - last.Z).Length() / 0.05f);
        if (t > 1f && p.Y >= floor - 0.01f && !water.Swimming(p) && water.SurfaceAt(p, 0.2f) is { } f && f > floor - 0.5f
            && water.Supports((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y - 0.05f), (int)MathF.Floor(p.Z))) landed = true;
        last = p;
    }
    if (mb.WaterPlane.HasValue)
    {
        Check(inWater > 0 && uprightInWater == 0, $"player swim stance on entry and throughout deep water ({uprightInWater}/{inWater} upright)");
        Check(ashore > 0 && crouchedAshore == 0, $"standing stance on exit ({crouchedAshore}/{ashore} crouched)");
    }
    return (minY, died, landed, maxSwim, bot.Swims, units[id].Transform.Position);
}

// The enemy: a land cell 4..10 m from the spot.
Vector3? land = null;
for (var r = 4; r <= 10 && land == null; r++)
for (var dx = -r; dx <= r && land == null; dx++)
for (var dz = -r; dz <= r && land == null; dz++)
{
    int lx = sx + dx, lz = sz + dz;
    if (lx < 0 || lz < 0 || lx >= mb.SizeX || lz >= mb.SizeZ) continue;
    for (var y = swimY; y <= swimY + 1 && land == null; y++)
        if (water.Standable(lx, y, lz) && water.Supports(lx, y - 1, lz)) land = new Vector3(lx + 0.5f, y, lz + 0.5f);
}
var enemyAt = land!.Value + new Vector3(0, 0, 0);
// Far enough that the bot wants to walk to it rather than shoot from the water (hunt the enemy on the other side of land).
Console.WriteLine($"deep water at {spot with { Y = floor }}, land at {land}");
// Larger shorelines can require a longer detour around cliffs (Beach Base).
var swim = Drop(1, args.Length > 2 ? int.Parse(args[2]) : 12f, enemyAt);
Console.WriteLine($"swim: min y {swim.MinY:0.00}, died {swim.Died}, landed {swim.Landed}, max swim speed {swim.MaxSwimSpeed:0.00}, swim ticks {swim.Swims}, end {swim.End}");
Check(!swim.Died, "the bot does not die in deep water");
Check(swim.MinY >= floor - 0.01f, $"the bot never sinks below the water floor {floor} (min {swim.MinY:0.00})");
Check(swim.Swims > 0, "the bot swam");
Check(swim.MaxSwimSpeed <= heroData.SwimSprintSpeed + 0.05f, $"swims no faster than swim sprint speed {heroData.SwimSprintSpeed} ({swim.MaxSwimSpeed:0.00})");
Check(swim.Landed, "the bot climbs out of the water onto land");

// 4. The same drop with the water floor switched off (the old server): proves the case catches drowning.
mb.WaterPlane = null;
var old = Drop(3, 12f, enemyAt);
Console.WriteLine($"old: min y {old.MinY:0.00}, died {old.Died}, end {old.End}");
Check(old.Died || old.MinY < floor - 1f, "without the water floor the same bot sinks (the old drowning)");
mb.WaterPlane = plane;

// 5. Launched over the water (knockback motion): lands on the water floor, no fall damage.
var motion = new DebugDummyMotion();
typeof(DebugDummyMotion).GetField("_velocity", Any)!.SetValue(motion, new Vector3(0, 6f, 0));
var pos = spot with { Y = plane + 4f };
float minMotion = float.MaxValue, landing = -1f;
for (var i = 0; i < 120; i++)
{
    pos = motion.Step(mb, TeamType.Team1, pos, 0.05f, 0f, 10f, null, out var grounded, out _);
    minMotion = MathF.Min(minMotion, pos.Y);
    if (grounded) { landing = motion.LandingHeight; break; }
}
Check(minMotion >= floor - 0.01f && MathF.Abs(pos.Y - floor) < 0.02f, $"a launched hero lands on the water floor (at {pos.Y:0.000}, min {minMotion:0.000})");
Check(landing == 0f, $"no fall damage landing in deep water (landing height {landing})");

Console.WriteLine($"{checks - failures}/{checks} passed");
return failures == 0 ? 0 : 1;

static T Stub<T>(Dictionary<string, object?>? returns = null) where T : class
{
    var proxy = DispatchProxy.Create<T, StubProxy>();
    if (returns != null) ((StubProxy)(object)proxy).Returns = returns;
    return proxy;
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
