// Server-driven turret against two enemies (2026-12-09 report: "Turrets get confused when multiple people are in range and
// run in front of each other" - they stop shooting until the players leave range and come back). Real Engineer turret,
// real catalogue and map, open air.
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

var work = Directory.CreateTempSubdirectory("turret-target-fixture-").FullName;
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
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode, ["get_GameInstanceId"] = "turret-target-fixture" }), players);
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
var owner = units[1]; var a = units[2]; var b = units[3];
var maxHp = typeof(Unit).GetField("_health", Any)!;
void Refill(Unit u) { u.IsDead = false; maxHp.SetValue(u, u.UnitMaxHealth(u.UnitCard!.Health!.Health!.MaxHealth)); }
float Hp(Unit u) => Convert.ToSingle(maxHp.GetValue(u));
void Place(Unit u, Vector3 p) { u.Transform = new ZoneTransform { Position = p, Rotation = new Vector3s(0, 0, 0) }; u.IsActive = true; }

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
var air = FindAir(24, 8, 24);
var o = new Vector3(air.X + 2.5f, air.Y + 2f, air.Z + 12.5f);
var turretCard = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_device_engineer_turret"))!;
var td = (UnitDataTurret)turretCard.Data!;
Console.WriteLine($"turret: range {td.AttackRange}, spinup {td.SpinupTime}, preattack {td.PreAttackTime}, attack {td.AttackTime}, requires target {td.RequiresTarget}, projectile {td.ProjectileKey?.ToString() ?? "-"}");
var turret = OnZone(() =>
{
    Place(owner, o + new Vector3(0, 0, -10f));
    var t = (Unit)Call("CreateUnit", turretCard, new ZoneTransform { Position = o + new Vector3(0, 0.5f, 0) }, owner, null, false, false)!;
    t.IsActive = true;
    return t;
});

// Runs one case for `seconds`, moving the enemies by `move(t)` each 0.05 s step; HP is refilled every step so nobody dies.
// Returns hits per 0.5 s bucket.
List<int> Run(string name, float seconds, Func<float, (Vector3 A, Vector3 B)> move)
{
    var buckets = new List<int>();
    var targets = new List<string>();
    var steps = (int)(seconds / 0.05f);
    for (var i = 0; i < steps; i++)
    {
        var t = i * 0.05f;
        var before = OnZone(() =>
        {
            var (pa, pb) = move(t);
            Place(a, pa); Place(b, pb); Refill(a); Refill(b);
            return (int)typeof(GameZone).GetField("BotDeviceHits", Any)!.GetValue(zone)!;
        });
        OnZone(() => { Call("StepBotDeviceWeapons", 0.05f); return true; });
        var after = (int)typeof(GameZone).GetField("BotDeviceHits", Any)!.GetValue(zone)!;
        var hit = (Hp(a) < a.UnitMaxHealth(a.UnitCard!.Health!.Health!.MaxHealth) ? 1 : 0) + (Hp(b) < b.UnitMaxHealth(b.UnitCard!.Health!.Health!.MaxHealth) ? 1 : 0);
        if (i % 10 == 0) { buckets.Add(0); targets.Add(turret.TurretTargetId == a.Id ? "A" : turret.TurretTargetId == b.Id ? "B" : "-"); }
        buckets[^1] += hit > 0 ? 1 : 0;
    }
    Console.WriteLine($"{name}: hits per 0.5 s [{string.Join(' ', buckets)}], target [{string.Join(' ', targets)}]");
    return buckets;
}

var range = td.AttackRange;
var far = o + new Vector3(range * 3f, 0, 0);
Run("warm-up out of range", 1f, _ => (far, far + Vector3.UnitZ * 3));

// 1. A alone, 0.6 range out.
var alone = Run("A alone", 3f, _ => (o + new Vector3(range * 0.6f, 0, 0), far));
Check(alone.Skip(2).All(h => h > 0), "a lone enemy in range is hit every half second");
Check(alone[0] == 0, "a turret that has not fired yet still waits for its spin-up first");

// 2. B strafes back and forth across the line between the turret and A.
var cross = Run("B crossing A's line", 6f, t => (o + new Vector3(range * 0.7f, 0, 0), o + new Vector3(range * 0.35f, 0, 3f * MathF.Sin(t * 3f))));
Check(cross.Skip(2).All(h => h > 0), "with B crossing in front of A the turret keeps hitting");

// 3. A and B run past each other along the line.
var past = Run("A and B running past each other", 6f, t =>
{
    var s = range * (0.2f + 0.6f * (0.5f + 0.5f * MathF.Sin(t * 1.5f)));
    var r = range * (0.2f + 0.6f * (0.5f - 0.5f * MathF.Sin(t * 1.5f)));
    return (o + new Vector3(s, 0, 0.4f), o + new Vector3(r, 0, -0.4f));
});
Check(past.Skip(2).All(h => h > 0), "with A and B running past each other the turret keeps hitting");

// 4. Then both stand still in range.
var still = Run("both standing in range", 4f, _ => (o + new Vector3(range * 0.7f, 0, 1f), o + new Vector3(range * 0.4f, 0, -1f)));
Check(still.Skip(2).All(h => h > 0), "afterwards, with both standing in range, the turret is still hitting");

// 5. Both near the edge of range, drifting in and out by half a metre (strafing at the edge).
var edge = Run("both drifting at the range edge", 6f, t =>
    (o + new Vector3(range - 0.8f + 1.2f * MathF.Sin(t * 5f), 0, 1f), o + new Vector3(range - 0.8f + 1.2f * MathF.Cos(t * 4f), 0, -1f)));
var single = Run("one drifting at the range edge", 6f, t => (o + new Vector3(range - 0.8f + 1.2f * MathF.Sin(t * 5f), 0, 1f), far));
// Before the spin grace: 5 and 6 hit buckets of 12 (every re-acquire waited a whole spin-up again).
Check(edge.Count(h => h > 0) >= 10, $"two enemies drifting in and out at the range edge keep being shot ({edge.Count(h => h > 0)}/12 half-seconds with hits)");
Check(single.Count(h => h > 0) >= 10, $"one enemy drifting at the range edge keeps being shot ({single.Count(h => h > 0)}/12)");

zone.Stop();
Console.WriteLine(failures == 0 ? $"BNL_TURRET_TARGET_FIXTURE_OK checks={checks}" : $"BNL_TURRET_TARGET_FIXTURE_FAILED {failures}/{checks}");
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
