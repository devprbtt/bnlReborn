// Headless bot playtest of any map payload on the server's real zone: one idle human and nine bots, with the build
// phase cut to 12 s. Writes every bot position (4-5 Hz) to a CSV for heat maps and prints the
// objectives' remaining health, deaths, and deaths at the kill plane. Supply crates are not covered: clients simulate
// their fall, so they stay at spawn height here.
// args: <catalogue json copy> <map .bnlbin copy> <assault seconds, under 280> <positions.csv>
using System.Text;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
System.Globalization.CultureInfo.DefaultThreadCurrentCulture = System.Globalization.CultureInfo.InvariantCulture;
System.Globalization.CultureInfo.CurrentCulture = System.Globalization.CultureInfo.InvariantCulture;

var work = Directory.CreateTempSubdirectory("map-playtest-fixture-").FullName;
Directory.CreateDirectory(Path.Combine(work, "Configs"));
File.WriteAllText(Path.Combine(work, "Configs", "configs.json"),
    """{ "master_host": "127.0.0.1", "master_public_host": "127.0.0.1", "region_name": "fixture", "region_icon": "" }""");
Directory.SetCurrentDirectory(work);

// Report lines are captured from the console the server's Log writes to.
var lines = new ConcurrentQueue<string>();
var realOut = Console.Out;
Console.SetOut(new CaptureWriter(realOut, lines));

((ServerCatalogue)Databases.Catalogue).Replicate(File.ReadAllText(args[0]).Deserialize<List<Card>>()!);
var custom = JsonSerializer.Deserialize<MapCustomData>(File.ReadAllBytes(args[1]).UnZip(), JsonHelper.DefaultSerializerSettings)!;
var map = custom.Map!;
map.Properties ??= new MapDataProps();
var seconds = double.Parse(args[2], System.Globalization.CultureInfo.InvariantCulture);

var mode = Databases.Catalogue.GetCard<CardGameMode>(Catalogue.Key("game_mode_friendly"))!;
var human = Catalogue.Key("unit_hero_engineer");
var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
players[31] = new PlayerLobbyState { PlayerId = 31, Team = TeamType.Team1, Hero = human, Nickname = "human" };
var dbPlayers = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
dbPlayers[31] = new PlayerData { PlayerId = 31, Role = PlayerRole.User };
Databases.SetRegionDatabase(Stub<IRegionServerDatabase>());
PlayerQueueData Q(uint id) => new(id, Guid.NewGuid(), new Moserware.Skills.Rating(25, 8), DateTimeOffset.Now, null, mode.Key);
var mm = new MatchmakerInitiator(mode, [Q(31)], [], 5) { GameInstanceId = "map-playtest-fixture" };
var zone = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map, mm, players);
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
}
OnZone(() => typeof(GameZone).GetMethod("CreatePlayerUnit", Any)!.Invoke(zone, [31u, new ServiceZone(new NullSender())]));

var units = (Dictionary<uint, Unit>)typeof(GameZone).GetField("_units", Any)!.GetValue(zone)!;
var heroUnits = (Dictionary<uint, Unit>)typeof(GameZone).GetField("_playerUnits", Any)!.GetValue(zone)!;

string[] heroes = ["unit_hero_abe", "unit_hero_roly", "unit_hero_doc_eliza", "unit_hero_kira", "unit_hero_trondson",
    "unit_hero_magnus", "unit_hero_cogwheel", "unit_hero_sarge_stone", "unit_hero_astro"];
for (var i = 0; i < heroes.Length; i++)
{
    var team = i < 4 ? TeamType.Team1 : TeamType.Team2;
    var error = OnZone(() => { zone.AddBot(Catalogue.Key(heroes[i]), team, out var e); return e; });
    if (error != null) { realOut.WriteLine($"FAIL add {heroes[i]}: {error}"); return 1; }
}
OnZone(() => { zone.BeginBuildPhase(); return true; });
Thread.Sleep(TimeSpan.FromSeconds(12));
// Skip the rest of the build phase; its own timer (300 s) must not fire during the run.
OnZone(() => typeof(GameZone).GetMethod("UpdatePhase", Any)!.Invoke(zone, null));

var csv = new StringBuilder("t,id,team,bot,x,y,z,dead\n");
var last = new Dictionary<uint, (System.Numerics.Vector3 Pos, bool Dead, double MovedAt)>();
int deaths = 0, lava = 0;
var stuck = 0.0;
var clock = Stopwatch.StartNew();
while (clock.Elapsed.TotalSeconds < seconds)
{
    var t = clock.Elapsed.TotalSeconds;
    OnZone(() =>
    {
        foreach (var (id, u) in heroUnits)
        {
            if (u.PlayerId == 31) continue;
            var p = u.Transform.Position;
            csv.Append(FormattableString.Invariant($"{t:0.00},{id},{(int)u.Team},{u.UnitCard!.Id},{p.X:0.00},{p.Y:0.00},{p.Z:0.00},{(u.IsDead ? 1 : 0)}\n"));
            if (last.TryGetValue(id, out var before))
            {
                if (u.IsDead && !before.Dead) { deaths++; if (Math.Min(p.Y, before.Pos.Y) < (map.Properties.KillPosition) + 1.5f) lava++; }
                var moved = System.Numerics.Vector3.Distance(p, before.Pos) > 0.05f || u.IsDead;
                if (!moved) stuck = Math.Max(stuck, t - before.MovedAt);
                last[id] = (p, u.IsDead, moved ? t : before.MovedAt);
            }
            else last[id] = (p, u.IsDead, t);
        }
        return true;
    });
    Thread.Sleep(200);
}
var objectives = OnZone(() => map.Units.Where(u => u.UnitKey.GetCard<CardUnit>() is { IsObjective: true })
    .Select(u => (u.UnitKey, u.Team, u.Position, Live: units.Values.FirstOrDefault(v => v.Key.Equals(u.UnitKey) && v.Team == u.Team)))
    .Select(o => $"{o.Team} {o.UnitKey.GetCard<CardUnit>()!.Id}: {(o.Live == null || o.Live.IsDead ? "destroyed" : $"{o.Live.HealthPercentage:P0}")}").ToList());
File.WriteAllText(args[3], csv.ToString());
foreach (var o in objectives) realOut.WriteLine("objective " + o);
foreach (var l in lines.Where(l => l.Contains("Exception") || l.Contains("ERROR")).Distinct().Take(8)) realOut.WriteLine(l.Trim());
realOut.WriteLine($"SUMMARY map={Path.GetFileNameWithoutExtension(args[1])} seconds={seconds} deaths={deaths} near-lava deaths={lava} longest still={stuck:0}s");
Environment.Exit(0);
return 0;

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
        if (type == typeof(Task)) return Task.CompletedTask;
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

public sealed class CaptureWriter(TextWriter inner, ConcurrentQueue<string> lines) : TextWriter
{
    private readonly System.Text.StringBuilder _line = new();
    public override System.Text.Encoding Encoding => inner.Encoding;
    public override void Write(char value)
    {
        lock (_line)
        {
            if (value == '\n') { lines.Enqueue(_line.ToString()); _line.Clear(); }
            else if (value != '\r') _line.Append(value);
        }
    }
    public override void Write(string? value) { if (value != null) foreach (var c in value) Write(c); }
    public override void WriteLine(string? value) { Write(value); Write('\n'); }
}
