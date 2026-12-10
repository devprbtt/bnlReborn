// Server bots on bounce pads, on a real map with the real catalogue. A bot launched by a pad gave up its steering until
// it landed; with no input the client's air resistance stops its run in ~0.7 s of a ~2.4 s flight, so it dropped back on
// the pad and bounced there for ever ("bots stay bouncing on it").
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

var work = Directory.CreateTempSubdirectory("bot-pad-fixture-").FullName;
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
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode, ["get_GameInstanceId"] = "bot-pad-fixture" }), players);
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

// A flat open strip 3 wide and 16 long above the water, with a line of 3 pads down its middle (z0+8..z0+10).
var grid0 = new BotGrid(mb, TeamType.Team1);
(int X, int Y, int Z)? strip = null;
var minY = (int)MathF.Ceiling(map.Properties.PlanePosition) + 1;
for (var x = 4; x < mb.SizeX - 4 && strip == null; x++)
for (var z = 2; z < mb.SizeZ - 18 && strip == null; z++)
{
    if (grid0.SurfaceAt(new Vector3(x + 0.5f, mb.SizeY - 2f, z + 0.5f), 0f, mb.SizeY) is not { } top) continue;
    var y = (int)MathF.Floor(top + 0.05f);
    if (y < minY) continue;
    var ok = true;
    for (var dx = -1; dx <= 1 && ok; dx++)
    for (var dz = 0; dz < 16 && ok; dz++)
        ok = grid0.Standable(x + dx, y, z + dz) && !grid0.SwimCell(x + dx, y, z + dz) && !grid0.OnPad(x + dx, y, z + dz) &&
             MathF.Abs((grid0.SurfaceAt(new Vector3(x + dx + 0.5f, y + 0.5f, z + dz + 0.5f), 0f, 2) ?? -9f) - y) < 0.05f &&
             Enumerable.Range(2, dz is >= 5 and <= 13 ? 8 : 2).All(h => grid0.Clear(x + dx, y + h, z + dz));   // open sky over the pads: they throw ~7 m up
    if (ok) strip = (x, y, z);
}
Check(strip != null, $"a flat open strip for the pad ({strip})");
if (strip is not { } s0) { Console.WriteLine($"{checks - failures}/{checks} passed"); return 1; }
var padKey = Catalogue.Key("block_bounce");
var padCells = new List<(int X, int Y, int Z)>();
OnZone(() =>
{
    for (var dx = 0; dx <= 0; dx++)
    for (var dz = 8; dz <= 10; dz++)
    {
        var at = new Vector3s(s0.X + dx, s0.Y, s0.Z + dz);
        mb.AddBlock(padKey, at, new Vector3s(at.x, at.y - 1, at.z), Direction2D.Front, null);
        padCells.Add((at.x, at.y, at.z));
    }
    return true;
});
var grid = new BotGrid(mb, TeamType.Team1);
Check(padCells.All(c => grid.OnPad(c.X, c.Y, c.Z) && grid.Standable(c.X, c.Y, c.Z)), "the 3 pads stand on the strip and read as pad cells");
bool OnPads(Vector3 p) => MathF.Abs(p.X - (s0.X + 0.5f)) < 0.8f && p.Z > s0.Z + 7.7f && p.Z < s0.Z + 11.3f;
var padCentre = new Vector3(s0.X + 0.5f, s0.Y, s0.Z + 9.5f);

// 1. The motion model alone from the pad centre, launched carrying a walk of 3.5 m/s toward +z.
(int Bounces, Vector3 End, bool Active) Launch(Vector3? wish)
{
    var motion = new DebugDummyMotion();
    var pos = padCentre;
    var bounces = motion.TouchPad(mb, pos, new Vector3(0f, 0f, 3.5f)) != null ? 1 : 0;
    for (var t = 0f; t < 8f && motion.Active; t += 0.05f)
    {
        pos = motion.Step(mb, TeamType.Team1, pos, 0.05f, 5f, 10f, null, out _, out var pad, wish, 15f, 2f);
        if (pad != null) bounces++;
    }
    return (bounces, pos, motion.Active);
}
var idle = Launch(null);
Console.WriteLine($"no input: {idle.Bounces} bounces, end {idle.End}, still in the air {idle.Active}");
Check(idle.Bounces >= 3 && OnPads(idle.End), $"with no input it falls back on the pads and keeps bouncing (the old bot: {idle.Bounces} bounces in 8 s)");
var held = Launch(Vector3.UnitZ);
Console.WriteLine($"holding +z: {held.Bounces} bounces, end {held.End}, still in the air {held.Active}");
Check(held.Bounces == 1 && !held.Active && held.End.Z > s0.Z + 11.3f, $"holding the way it walked it clears the pads after one bounce (lands at z {held.End.Z - s0.Z:0.0} past the strip start)");
Check(MathF.Abs(held.End.X - padCentre.X) < 0.05f, "and flies straight along the held direction");

// 2. Routes go round the pads when there is room.
var path = grid.FindPath(new Vector3(s0.X + 0.5f, s0.Y, s0.Z + 2.5f), new Vector3(s0.X + 0.5f, s0.Y, s0.Z + 14.5f), 1.0f);
var throughPads = path.Count(w => grid.OnPad((int)MathF.Floor(w.Position.X), (int)MathF.Floor(w.Position.Y + 0.1f), (int)MathF.Floor(w.Position.Z)));
Check(grid.LastPathReached && throughPads == 0, $"the route along the strip goes round the pads ({path.Count} waypoints, {throughPads} on pads)");

// 3. A bot stepping onto the pads (an enemy 7 m past them): one bounce, then it goes about its business.
botsField.Clear();
var bot = new ServerBot(1, hero, TeamType.Team1, "[BOT] bouncer", 7);
typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(bot, 1e9f);
botsField[1] = bot;
var enemyAt = new Vector3(s0.X + 0.5f, s0.Y, s0.Z + 15.5f);
OnZone(() =>
{
    Place(units[3], new Vector3(2.5f, mb.SizeY - 3f, 2.5f));
    Place(units[1], padCentre with { Z = padCentre.Z - 1f }); Place(units[2], enemyAt); return true;
});
var launches = 0; var lastOnPads = 0f; var lastShoved = 0; var wasShoved = false; var walkedAfter = 0;
for (var t = 0f; t < 10f; t += 0.05f)
{
    OnZone(() => { bot.Tick(botZone, 0.05f); return true; });
    var p = units[1].Transform.Position;
    var shoved = bot.Shoved > lastShoved;
    if (shoved && !wasShoved) launches++;
    if (!shoved && launches > 0) walkedAfter++;
    wasShoved = shoved; lastShoved = bot.Shoved;
    if (OnPads(p)) lastOnPads = t;
}
var end = units[1].Transform.Position;
Console.WriteLine($"bot: shoved ticks {bot.Shoved}, launches {launches}, steering ticks after {walkedAfter}, last over the pads at {lastOnPads:0.0} s, end {end} (z {end.Z - s0.Z:0.0}), mode {bot.LastMode}");
Check(bot.Shoved > 0, "the bot was launched by the pad");
Check(lastOnPads < 4f && !OnPads(end), $"it leaves the pads within 4 s (last over them at {lastOnPads:0.0} s)");
Check(launches == 1 && walkedAfter > 40, $"one launch, then it walks on under its own steering ({launches} launches, {walkedAfter} ticks after)");
Check(Vector2.Distance(new(end.X, end.Z), new(padCentre.X, padCentre.Z)) > 4f, $"it ends well away from the pads ({Vector2.Distance(new(end.X, end.Z), new(padCentre.X, padCentre.Z)):0.0} m, mode {bot.LastMode})");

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
