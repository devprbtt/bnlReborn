// Server bot CPU load on a real map with the real catalogue: a matchmade casual zone (bots allowed) with one idle
// human and nine bots, run on the zone's own game loop in real time from the build phase. Prints the zone's
// "Server bots:" report lines and a summary of the bot tick cost, so a change to bot planning can be measured.
// args: <catalogue json copy> <map .bnlbin copy> <seconds> [max bot ms per tick to require]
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

var work = Directory.CreateTempSubdirectory("bot-load-fixture-").FullName;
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
double? requireMax = args.Length > 3 ? double.Parse(args[3], System.Globalization.CultureInfo.InvariantCulture) : null;

var mode = Databases.Catalogue.GetCard<CardGameMode>(Catalogue.Key("game_mode_friendly"))!;
var human = Catalogue.Key("unit_hero_engineer");
var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
players[31] = new PlayerLobbyState { PlayerId = 31, Team = TeamType.Team1, Hero = human, Nickname = "human" };
var dbPlayers = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
dbPlayers[31] = new PlayerData { PlayerId = 31, Role = PlayerRole.User };
Databases.SetRegionDatabase(Stub<IRegionServerDatabase>());
PlayerQueueData Q(uint id) => new(id, Guid.NewGuid(), new Moserware.Skills.Rating(25, 8), DateTimeOffset.Now, null, mode.Key);
var mm = new MatchmakerInitiator(mode, [Q(31)], [], 5) { GameInstanceId = "bot-load-fixture" };
var zone = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map, mm, players);
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(60)).GetAwaiter().GetResult();
}
OnZone(() => typeof(GameZone).GetMethod("CreatePlayerUnit", Any)!.Invoke(zone, [31u, new ServiceZone(new NullSender())]));

// A route search run in slices (as the zone's per-tick budget runs it) finds the same route as one run whole, for
// walking, sight and dig/crate searches between random standable points, including ones that miss their goal.
{
    var mb = (MapBinary)typeof(GameZone).GetProperty("MapBinary", Any)!.GetValue(zone)!;
    var rng = new Random(5);
    var compared = 0; var sliced = 0; var missed = 0;
    for (var attempt = 0; attempt < 400 && compared < 40; attempt++)
    {
        var grid = new BNLReloadedServer.Bots.BotGrid(mb, TeamType.Team1);
        System.Numerics.Vector3 Point() => new(rng.Next(mb.SizeX) + 0.5f, rng.Next(mb.SizeY), rng.Next(mb.SizeZ) + 0.5f);
        var from = Point(); var to = Point();
        if (!grid.SettleStandable(from, out _, out _, out _)) continue;
        var kind = compared % 3;
        float sight = kind == 1 ? 20f : 0f; bool dig = kind == 2;
        var whole = grid.FindPath(from, to, 1.5f, sight, kind == 2 ? 30000 : 60000, dig: dig, build: dig);
        var wholeReached = grid.LastPathReached; var wholeExpansions = grid.LastExpansions;
        var search = grid.StartRoute(from, to, 1.5f, sight, kind == 2 ? 30000 : 60000, dig: dig, build: dig);
        var steps = 0;
        while (!search.Done) { search.Step(500); steps++; }
        var parts = search.Path();
        if (!parts.SequenceEqual(whole, new WaypointComparer()) || search.Reached != wholeReached || search.Expansions != wholeExpansions)
        {
            realOut.WriteLine($"FAIL sliced route differs from whole ({from} -> {to}, kind {kind}): {parts.Count}/{whole.Count} waypoints, " +
                              $"reached {search.Reached}/{wholeReached}, expansions {search.Expansions}/{wholeExpansions}");
            return 1;
        }
        compared++;
        if (steps > 1) sliced++;
        if (!wholeReached) missed++;
    }
    if (compared < 40 || sliced < 10 || missed < 1)
    {
        realOut.WriteLine($"FAIL too few route comparisons ({compared} compared, {sliced} spanning slices, {missed} missing the goal)");
        return 1;
    }
    realOut.WriteLine($"PASS sliced route searches match whole ones ({compared} compared, {sliced} over several slices, {missed} missing the goal)");
}

// The live 9-bot rooms: four on the human's team, five against.
string[] heroes = ["unit_hero_abe", "unit_hero_roly", "unit_hero_doc_eliza", "unit_hero_kira", "unit_hero_trondson",
    "unit_hero_magnus", "unit_hero_cogwheel", "unit_hero_sarge_stone", "unit_hero_astro"];
for (var i = 0; i < heroes.Length; i++)
{
    var team = i < 4 ? TeamType.Team1 : TeamType.Team2;
    var error = OnZone(() => { zone.AddBot(Catalogue.Key(heroes[i]), team, out var e); return e; });
    if (error != null) { realOut.WriteLine($"FAIL add {heroes[i]}: {error}"); return 1; }
}
OnZone(() => { zone.BeginBuildPhase(); return true; });
var clock = Stopwatch.StartNew();
while (clock.Elapsed.TotalSeconds < seconds) Thread.Sleep(250);
OnZone(() => true);

var rx = new Regex(@"Server bots: (\d+) bots, tick ([\d.]+) ms average, ([\d.]+) ms max over (\d+) ticks");
var reports = lines.Select(l => rx.Match(l)).Where(m => m.Success)
    .Select(m => (Avg: double.Parse(m.Groups[2].Value, System.Globalization.CultureInfo.InvariantCulture),
        Max: double.Parse(m.Groups[3].Value, System.Globalization.CultureInfo.InvariantCulture))).ToList();
var slowTicks = lines.Count(l => l.Contains("Slow tick:"));
foreach (var l in lines.Where(l => l.Contains("Server bots:") || l.Contains("Slow bot tick") || l.Contains("Slow tick:"))) realOut.WriteLine(l.Trim());
if (reports.Count == 0) { realOut.WriteLine("FAIL no bot report lines (the game loop did not run the bots)"); return 1; }
var avgs = reports.Select(r => r.Avg).OrderBy(v => v).ToList();
var worstMax = reports.Max(r => r.Max);
realOut.WriteLine($"SUMMARY map={Path.GetFileNameWithoutExtension(args[1])} windows={reports.Count} " +
                  $"avg median={avgs[avgs.Count / 2]:0.00} worst={avgs[^1]:0.00} ms, single-tick max={worstMax:0.0} ms, " +
                  $"slow ticks={slowTicks}");
if (requireMax is { } limit && worstMax > limit) { realOut.WriteLine($"FAIL single bot tick {worstMax:0.0} ms over {limit} ms"); return 1; }
realOut.WriteLine("PASS");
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

public sealed class WaypointComparer : IEqualityComparer<BNLReloadedServer.Bots.BotGrid.Waypoint>
{
    public bool Equals(BNLReloadedServer.Bots.BotGrid.Waypoint a, BNLReloadedServer.Bots.BotGrid.Waypoint b) =>
        a.Position == b.Position && a.Up == b.Up && a.Action == b.Action &&
        (a.Cells ?? []).SequenceEqual(b.Cells ?? []);
    public int GetHashCode(BNLReloadedServer.Bots.BotGrid.Waypoint w) => w.Position.GetHashCode();
}
