// Server bots on a real map (Paradise winter) with the real catalogue: where bots froze in live custom matches.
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

// A working folder of its own with a minimal server config (block splash damage reads it), set before Databases
// fixes its base folder.
var work = Directory.CreateTempSubdirectory("bot-terrain-fixture-").FullName;
Directory.CreateDirectory(Path.Combine(work, "Configs"));
File.WriteAllText(Path.Combine(work, "Configs", "configs.json"),
    """{ "master_host": "127.0.0.1", "master_public_host": "127.0.0.1", "region_name": "fixture", "region_icon": "" }""");
Directory.SetCurrentDirectory(work);
((ServerCatalogue)Databases.Catalogue).Replicate(File.ReadAllText(args[0]).Deserialize<List<Card>>()!);
var custom = JsonSerializer.Deserialize<MapCustomData>(File.ReadAllBytes(args[1]).UnZip(), JsonHelper.DefaultSerializerSettings)!;
var map = custom.Map!;
map.Properties ??= new MapDataProps();
var vander = Catalogue.Key("unit_hero_magnus");
var mode = Catalogue.Key("game_mode_custom");

// Devices as GameZone.AddBot gives a bot: the hero's default devices, every device group at level 1.
var heroData = (UnitDataPlayer)Databases.Catalogue.GetCard<CardUnit>(vander)!.Data!;
Dictionary<int, Key> Devices() => heroData.DefaultDevices!.Select((k, i) => (k, i)).ToDictionary(p => p.i + 1, p => p.k);
Dictionary<Key, int> Levels() => heroData.DefaultDevices!.Select(k => Databases.Catalogue.GetCard<CardDevice>(k)!.GroupKey).Distinct().ToDictionary(k => k, _ => 1);
var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var (id, team, nick) in new[] { (1u, TeamType.Team1, "bot1"), (2u, TeamType.Team2, "bot2"), (3u, TeamType.Team2, "enemy"), (4u, TeamType.Team1, "enemy") })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = team, Hero = vander, Nickname = nick, Devices = Devices(), DeviceLevels = Levels(), Perks = [] };
var boxer = Catalogue.Key("unit_hero_boxer");   // Sweeney, whose unit is made for section 11 only
// Zone events broadcast to clients (the zone's channel is a stub): tool fires and device landings.
var broadcast = new List<ZoneEvent>();
StubProxy.Seen = (name, a) => { if (name == "SendBroadcastZoneEvent" && a is [ZoneEvent e]) lock (broadcast) broadcast.Add(e); };
var dbPlayers = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
foreach (var id in players.Keys) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };

var zone = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode, ["get_GameInstanceId"] = "bot-terrain-fixture" }), players);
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
foreach (var u in units.Values) u.Resource = 15000f;   // a live custom game's starting resource (2026-12-03 log)
void Place(Unit u, Vector3 p) { u.Transform = new ZoneTransform { Position = p, Rotation = new Vector3s(0, 0, 0) }; u.IsActive = true; }
var botsField = (Dictionary<uint, ServerBot>)typeof(GameZone).GetField("_bots", Any)!.GetValue(zone)!;
var botZone = (IBotZone)zone;

string Around(Vector3 p)
{
    var sb = new System.Text.StringBuilder();
    int bx = (int)MathF.Floor(p.X), by = (int)MathF.Floor(p.Y), bz = (int)MathF.Floor(p.Z);
    for (var y = by + 2; y >= by - 1; y--)
    {
        sb.Append($"  y={y}:");
        for (var z = bz + 1; z >= bz - 1; z--)
        {
            sb.Append("  ");
            for (var x = bx - 1; x <= bx + 1; x++)
            {
                var b = mb[x, y, z];
                sb.Append(b.IsAir ? " . " : $"{(b.Card.IsVisualSlope ? "S" : b.IsSolid ? "#" : "o")}{b.VData,2:x}".PadRight(4));
            }
            sb.Append('|');
        }
        sb.AppendLine();
    }
    return sb.ToString();
}

// Cases from the 2026-12-03 live log (instance 96884884): the bot's frozen position, and an enemy to hunt.
var cases = new (string Name, uint Bot, uint Enemy, Vector3 At, Vector3 EnemyAt)[]
{
    ("team1 Vander, hunt, froze 2+ min", 1, 3, new(39.99743f, 14.523517f, 63.644016f), new(190.5f, 15f, 52.5f)),
    ("team2 Vander, hunt, froze 1 min", 2, 4, new(144.01588f, 9.542504f, 49.5f), new(60.5f, 15f, 43.5f)),
    ("team2 Vander, hunt, froze", 2, 4, new(220.3183f, 11.301272f, 65.34533f), new(60.5f, 15f, 43.5f)),
};
foreach (var c in cases)
{
    botsField.Clear();
    var bot = new ServerBot(c.Bot, vander, players[c.Bot].Team, "[BOT] " + c.Name, 7);
    typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(bot, 1e9f);   // hunting, as when they froze live (no station errand)
    botsField[c.Bot] = bot;
    OnZone(() =>
    {
        foreach (var u in units.Values) Place(u, new Vector3(128.5f, 40f, 48.5f));   // out of the way
        Place(units[c.Bot], c.At); Place(units[c.Enemy], c.EnemyAt); return true;
    });
    var start = units[c.Bot].Transform.Position;
    var maxAway = 0f;
    for (var t = 0f; t < 6f; t += 0.05f)
    {
        OnZone(() => { bot.Tick(botZone, 0.05f); return true; });
        Thread.Sleep(2);
        maxAway = MathF.Max(maxAway, Vector3.Distance(start, units[c.Bot].Transform.Position));
    }
    var end = units[c.Bot].Transform.Position;
    var path = (System.Collections.IList)typeof(ServerBot).GetField("_path", Any)!.GetValue(bot)!;
    var wp = (int)typeof(ServerBot).GetField("_wp", Any)!.GetValue(bot)!;
    Console.WriteLine($"{c.Name}: start {start} end {end} max {maxAway:0.00} m mode {bot.LastMode} path {path.Count} wp {wp}" +
                      (wp < path.Count ? $" next {path[wp]}" : ""));
    Console.Write(Around(start));
    var fighting = bot.LastMode.StartsWith("strafe") && bot.Shots > 0;
    Check(maxAway > 3f || fighting && maxAway > 1f, $"{c.Name}: walks off where it froze, or fights on the move ({maxAway:0.00} m in 6 s, {bot.LastMode}, climbs {bot.Climbs})");
}

// The cubes: only the front of each team's line queue can be damaged.
var phaseObj = (ZonePhase)zoneData.GetType().GetField("Phase")!.GetValue(zoneData)!;
var objectives = botZone.Objectives().ToList();
foreach (var o in objectives.OrderBy(o => o.Team).ThenBy(o => o.Transform.Position.X))
    Console.WriteLine($"objective {o.Team} {o.UnitCard?.Id} at {o.Transform.Position} labels [{string.Join(",", o.UnitCard?.Labels ?? [])}] " +
                      $"exposed={botZone.ExposedObjectives(o.Team).Contains(o)} hp={o.HealthPercentage:0.00}");
foreach (var team in new[] { TeamType.Team1, TeamType.Team2 })
    Check(botZone.ExposedObjectives(team).Count() == 1 && objectives.Count(o => o.Team == team) > 1,
        $"{team}: one of its {objectives.Count(o => o.Team == team)} cubes can be damaged now");

// 1. The build plan centres on the damageable cube, not the cube nearest the bot (the live team 1 bots planned
//    around <52, 21, 47>).
var spawn1 = map.SpawnPoints!.First(p => p.Team == TeamType.Team1 && p.Label == SpawnPointLabel.Base).Position;
var front1 = botZone.ExposedObjectives(TeamType.Team1).Single();
var nearest1 = objectives.Where(o => o.Team == TeamType.Team1).OrderBy(o => Vector3.Distance(spawn1, o.Transform.Position)).First();
phaseObj.PhaseType = ZonePhaseType.Build;
botsField.Clear();
var builder1 = new ServerBot(1, vander, TeamType.Team1, "[BOT] Builder", 9);
botsField[1] = builder1;
var buildLog = new List<string>();
builder1.Builder.OnEvent = e => buildLog.Add(e);
OnZone(() => { foreach (var u in units.Values) Place(u, new Vector3(128.5f, 40f, 48.5f)); Place(units[1], spawn1); return true; });
OnZone(() => { builder1.Tick(botZone, 0.05f); return true; });
var planLine = buildLog.FirstOrDefault(l => l.StartsWith("plan")) ?? "";
Console.WriteLine(planLine);
Check(planLine.Contains(BotBuilder.FootprintCentre(front1).ToString()), $"the plan centres on the damageable cube at {front1.Transform.Position} (footprint centre)");
Check(nearest1 != front1, $"... which is not the cube nearest the spawn ({nearest1.Transform.Position}), the old rule's pick");

// 2. A lone healer plans three heal + ammo sets at the team's station sites, then builds them in the build phase.
var sites1 = BotBuilder.StationSites(botZone, TeamType.Team1, spawn1);
Check(sites1.Count == BotBuilder.StationSets && builder1.Builder.StationTasks == 2 * BotBuilder.StationSets,
    $"a lone healer plans {BotBuilder.StationSets} sets ({builder1.Builder.StationTasks} station tasks at {sites1.Count} sites)");
var firstStation = builder1.Builder.Tasks.Select((t, i) => (t, i)).First(p => p.t.Kind == BotBuilder.Kind.Support).i;
var firstWall = builder1.Builder.Tasks.Select((t, i) => (t, i)).FirstOrDefault(p => p.t.Kind == BotBuilder.Kind.Wall).i;
Check(firstStation < firstWall, "stations come before walls in the plan");
// Every start is broadcast with the ghost preview, as GameInstance.BuildRequest does for a client; a device appears
// only once its build time has run since its preview, and the build tool fires (ZoneEventToolFire) for each one.
var simT = 0f;
var previews = new List<(float T, Key Device)>();
var placements = new List<(float Waited, float BuildTime, string Device)>();
zone.BuildPreviewSender = (_, _, initial, info) => { if (initial) previews.Add((simT, info.DeviceKey)); };
var toolFiresBefore = broadcast.Count(e => e is ZoneEventToolFire);
for (var lastDevices = builder1.Builder.Devices; simT < 180f && !builder1.Builder.Done; simT += 0.05f)
{
    OnZone(() => { builder1.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
    if (builder1.Builder.Devices == lastDevices || previews.Count == 0) continue;
    lastDevices = builder1.Builder.Devices;
    var (startedAt, deviceKey) = previews[^1];
    var deviceCard = Databases.Catalogue.GetCard<CardDevice>(deviceKey)!;
    var placedCard = Databases.Catalogue.GetCard<CardUnit>(deviceCard.DeviceKeyAtLevel(1)!.Value);
    placements.Add((simT + 0.05f - startedAt, placedCard?.BuildTime ?? 0f, placedCard?.Id ?? "?"));
}
var toolFires = broadcast.Count(e => e is ZoneEventToolFire) - toolFiresBefore;
Console.WriteLine($"build previews {previews.Count}, tool fires {toolFires}, devices: " +
                  string.Join(", ", placements.Select(p => $"{p.Device} {p.Waited:0.00}/{p.BuildTime:0.00} s")));
Check(previews.Count >= placements.Count && placements.Count >= 2 && placements.All(p => p.Waited >= p.BuildTime - 0.01f),
    $"others see each device's ghost from the start, and it appears only after its build time ({placements.Count} devices)");
Check(toolFires >= placements.Count, $"the build tool fires for every device placed ({toolFires} fires, {placements.Count} devices)");
var teamDevices = botZone.TeamDevices(TeamType.Team1).ToList();
var setsBuilt = sites1.Count(s => BotBuilder.SiteHasSet(teamDevices, s));
foreach (var l in buildLog.Where(l => l.Contains("heal_station") || l.Contains("ammo_resupply"))) Console.WriteLine("  " + l);
Console.WriteLine($"build phase: {builder1.Builder.Summary()}; sets standing {setsBuilt}/{sites1.Count}; mode {builder1.LastMode}");
Check(setsBuilt >= 2, $"at least two heal + ammo sets stand after the build phase ({setsBuilt})");

// 3. The wall (2026-12-06 live complaint: bots built a zigzag of crates, then stood idle for most of the build phase).
//    Lanes are stable as bots join; the block is the toughest plain block; the first row's top is level; with build
//    time and resource left the bot thickens its segment, row after row, instead of idling.
Check(BotBuilder.LaneOffset(0) == 0f && BotBuilder.LaneOffset(1) == 8f && BotBuilder.LaneOffset(2) == -8f && BotBuilder.LaneOffset(3) == 16f,
    "lanes alternate around the middle with a one-cell door between segments");
var wallSlot = BotBuilder.WallSlot(units[1]);
var wallBlock = Databases.Catalogue.GetCard<CardBlock>(Databases.Catalogue.GetCard<CardDevice>(units[1].Devices[wallSlot].DeviceKey)!.DeviceKeyAtLevel(1)!.Value)!;
var crateBlock = Databases.Catalogue.GetCard<CardBlock>(Databases.Catalogue.GetCard<CardDevice>(units[1].Devices[BotBuilder.CrateSlot(units[1])].DeviceKey)!.DeviceKeyAtLevel(1)!.Value)!;
Check(wallBlock.Health!.MaxHealth > crateBlock.Health!.MaxHealth,
    $"walls use {wallBlock.Id} ({wallBlock.Health.MaxHealth} hp), not the crate {crateBlock.Id} ({crateBlock.Health.MaxHealth} hp)");
for (var t = 0f; t < 240f && builder1.Builder.Rows < BotBuilder.WallRows; t += 0.05f) { OnZone(() => { builder1.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
for (var t = 0f; t < 120f && !builder1.Builder.Done; t += 0.05f) { OnZone(() => { builder1.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
foreach (var l in buildLog.Where(l => l.StartsWith("extend") || l.Contains("wall cell"))) Console.WriteLine("  " + l);
var built = buildLog.Where(l => l.StartsWith("built Wall")).Select(l =>
{
    var at = l.Split(" at ")[1].Split(' ')[0].Split(',').Select(int.Parse).ToArray();
    return (X: at[0], Y: at[1], Z: at[2]);
}).ToList();
var columns = built.GroupBy(c => (c.X, c.Z)).ToList();
var top = builder1.Builder.WallTop;
var level = columns.Count(g => !mb[g.Key.X, top, g.Key.Z].IsAir && mb[g.Key.X, top + 1, g.Key.Z].IsAir);
Console.WriteLine($"wall: {built.Count} blocks in {columns.Count} columns, top {top}, level columns {level}, rows {builder1.Builder.Rows}; {builder1.Builder.Summary()}");
Check(built.All(c => c.Y <= top) && built.All(c => mb[c.X, c.Y, c.Z].Card.Key == wallBlock.Key),
    $"every wall block stands at or under the team's wall top {top}, as {wallBlock.Id}");
Check(columns.Count >= 14 && level >= columns.Count * 0.9,
    $"the wall's top is level: {level} of {columns.Count} columns end exactly at {top}");
Check(builder1.Builder.Rows == BotBuilder.WallRows && buildLog.Count(l => l.StartsWith("extend")) >= 1 && units[1].Resource >= 15000f * 0.25f,
    $"with build time left it adds rows ({builder1.Builder.Rows} of {BotBuilder.WallRows}) and keeps its reserve ({units[1].Resource:0})");

// 4. Wall rows done with build time left (2026-12-08 owner: bots stood still once done): it improves the base, its
//    hero's job first, then the rest of BotBuilder.JobOrder, keeping its reserve. Only with nothing left to improve
//    does it walk to its waiting spot behind the wall and stay there, facing the enemy cube.
var order1 = BotBuilder.JobOrder(units[1], true);
var keepUnits = botZone.TeamDevices(TeamType.Team1).Select(u => u.Id).ToHashSet();
var improveLogFrom = buildLog.Count;
int improveDevices0 = builder1.Builder.Devices + builder1.Builder.Traps, improveBlocks0 = builder1.Builder.Blocks;
var settled = 0f;
for (var t = 0f; t < 600f && settled < 3f; t += 0.05f)
{
    OnZone(() => { builder1.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
    settled = builder1.Builder.Done ? settled + 0.05f : 0f;
}
foreach (var l in buildLog.Where(l => l.StartsWith("improve"))) Console.WriteLine("  " + l);
var jobs1 = builder1.Builder.JobsPlanned;
int improveDevices = builder1.Builder.Devices + builder1.Builder.Traps - improveDevices0, improveBlocks = builder1.Builder.Blocks - improveBlocks0;
Console.WriteLine($"improve: order [{string.Join(", ", order1)}], planned [{string.Join(", ", jobs1)}], +{improveDevices} devices/traps, +{improveBlocks} blocks, " +
                  $"resource {units[1].Resource:0}; {builder1.Builder.Summary()}");
var inOrder = jobs1.Select(j => order1.IndexOf(j)).ToList();
Check(jobs1.Count >= 2 && inOrder.All(i => i >= 0) && inOrder.SequenceEqual(inOrder.Order()) && improveDevices + improveBlocks >= 4,
    $"with the wall done it keeps improving the base: {jobs1.Count} jobs in its order, +{improveDevices} devices/traps, +{improveBlocks} blocks");
Check(order1.Count > 0 && order1[0] == BotBuilder.Job.Stations, $"a healer's first improvement is more heal + ammo sets ({(order1.Count > 0 ? order1[0] : "none")})");
Check(units[1].Resource >= 15000f * 0.25f - 1f, $"improvements keep the 25% reserve ({units[1].Resource:0})");
var cubeShell = buildLog.Count(l => l.StartsWith("built Wall")) - built.Count;
Check(!order1.Contains(BotBuilder.Job.CubeShell) || cubeShell > 0, $"it armours the team's cube with blocks ({cubeShell} blocks after the wall)");
for (var t = 0f; t < 8f; t += 0.05f) { OnZone(() => { builder1.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
var ready = builder1.Builder.ReadyAt;
Check(builder1.Builder.Done && ready is { } r0 && Vector3.Distance(new Vector3(r0.X, 0, r0.Z), new Vector3(units[1].Transform.Position.X, 0, units[1].Transform.Position.Z)) < 1.2f,
    $"with the plan done it waits at its spot {ready} (at {units[1].Transform.Position})");

// Later sections stage fights around the cubes and the base: the improvements come down again (blocks, traps, devices).
UndoBuilds(buildLog, improveLogFrom, keepUnits, TeamType.Team1);

// Removes what a builder placed after log line `from`: the blocks in the cells it logged as built, and the team's
// devices that were not standing before.
void UndoBuilds(List<string> log, int from, HashSet<uint> keep, TeamType team)
{
    var wipe = new DamageData(0, 0, 0, 0, 0, 1e6f, 0, 0, false, false, true, true);
    var cells = log.Skip(from).Where(l => l.StartsWith("built ")).Select(l => l.Split(" at ")[1].Split(' ')[0].Split(',').Select(int.Parse).ToArray()).ToList();
    OnZone(() =>
    {
        foreach (var c in cells)
            if (!mb[c[0], c[1], c[2]].IsAir) mb.DamageBlock(new Vector3s(c[0], c[1], c[2]), wipe, null, true);
        // Removed quietly: a killed landmine or bomb would go off (its death effect) and change the ground around it.
        foreach (var u in botZone.TeamDevices(team).Where(u => !u.IsDead && !keep.Contains(u.Id)).ToList()) { u.IsDead = true; Call("RemoveUnitFromOctree", u.Id); }
        return true;
    });
}

// 5. Mid-match a healer with nobody around rebuilds the sets that are missing until all three stand.
phaseObj.PhaseType = ZonePhaseType.Assault;
foreach (var u in botZone.TeamDevices(TeamType.Team1).Where(u => BotBuilder.IsHealStation(u) || BotBuilder.IsAmmoStation(u)).Take(2).ToList())
    OnZone(() => { u.Killed(new ImpactData()); return true; });
var beforeRebuild = sites1.Count(s => BotBuilder.SiteHasSet(botZone.TeamDevices(TeamType.Team1).ToList(), s));
for (var t = 0f; t < 120f; t += 0.05f)
{
    OnZone(() => { builder1.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
    if (sites1.Count(s => BotBuilder.SiteHasSet(botZone.TeamDevices(TeamType.Team1).ToList(), s)) == sites1.Count) break;
}
var afterRebuild = sites1.Count(s => BotBuilder.SiteHasSet(botZone.TeamDevices(TeamType.Team1).ToList(), s));
Console.WriteLine($"mid-match: sets {beforeRebuild} -> {afterRebuild}, station plans {builder1.StationPlans}, {builder1.Builder.Summary()}, mode {builder1.LastMode}");
Check(builder1.StationPlans >= 1 && afterRebuild == sites1.Count && afterRebuild > beforeRebuild,
    $"the healer rebuilds the missing sets mid-match ({beforeRebuild} -> {afterRebuild} of {sites1.Count})");

// 5. Objectives: with no enemy hero within 30 m it goes for the enemy cube that can be damaged and hits it; an enemy
//    hero nearby takes priority over the cube.
var front2 = botZone.ExposedObjectives(TeamType.Team2).Single();
botsField.Clear();
var attacker = new ServerBot(1, vander, TeamType.Team1, "[BOT] Attacker", 21);
botsField[1] = attacker;
var approach = front2.Transform.Position + Vector3.Normalize(front1.Transform.Position - front2.Transform.Position) * 25f;
OnZone(() =>
{
    foreach (var u in units.Values) Place(u, new Vector3(128.5f, 40f, 48.5f));
    units[3].IsActive = false; units[2].IsActive = false;
    var g = new BotGrid(mb, TeamType.Team1);
    var at = g.SurfaceAt(new Vector3(approach.X, 40f, approach.Z), 0f, 40) ?? front2.Transform.Position.Y;
    Place(units[1], new Vector3(approach.X, at, approach.Z)); return true;
});
var cubeHp = front2.HealthPercentage;
{
    var tg = units[1].Gears[0];
    for (byte ti = 0; ti < 2; ti++)
        Console.WriteLine($"tool gear {tg.Card.Id} #{ti}: {tg.GetTool(ti)?.Tool?.GetType().Name} range {(tg.GetTool(ti)?.Tool as ToolMelee)?.Range} " +
                          $"canDamage {ServerBot.CanDamage(tg.GetTool(ti)?.Tool, front2)}; cube size {front2.UnitCard?.Size?.x},{front2.UnitCard?.Size?.y},{front2.UnitCard?.Size?.z} mid {front2.GetMidpoint()}");
}
var modes = new HashSet<string>();
lock (broadcast) broadcast.Clear();
for (var t = 0f; t < 40f && attacker.ObjectiveShots == 0; t += 0.05f)
{
    OnZone(() => { attacker.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
    modes.Add(attacker.LastMode);
}
for (var t = 0f; t < 5f; t += 0.05f) { OnZone(() => { attacker.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
Console.WriteLine($"objective run: modes [{string.Join(",", modes)}] shots {attacker.Shots} objective hits {attacker.ObjectiveShots} cube hp {cubeHp:0.000000} -> {front2.HealthPercentage:0.000000} (max {front2.UnitCard?.Health?.Health?.MaxHealth}) at {units[1].Transform.Position}");
Check(modes.Contains("objective") && attacker.ObjectiveShots > 0 && front2.HealthPercentage < cubeHp,
    $"with no enemy near, it attacks the damageable enemy cube (hits {attacker.ObjectiveShots}, hp {cubeHp:0.000000} -> {front2.HealthPercentage:0.000000})");
{
    List<ZoneEvent> cubeEvents; lock (broadcast) cubeEvents = broadcast.ToList();
    var loopsOn = cubeEvents.Count(e => e is ZoneEventToolFireLoop { Active: true, ToolIndex: 0 } l && l.UnitId == units[1].Id);
    var fires = cubeEvents.Count(e => e is ZoneEventToolFire { ToolIndex: 0 } f && f.UnitId == units[1].Id);
    Check(loopsOn >= 1 && fires >= attacker.ObjectiveShots,
        $"other clients see the tool on the cube: its fire loop and a tool fire per hit ({loopsOn} loops on, {fires} fires, {attacker.ObjectiveShots} hits)");
}
var objHits = attacker.ObjectiveShots; var heroHits = attacker.Hits - attacker.ObjectiveShots;
OnZone(() =>
{
    var me = units[1].Transform.Position;
    var toCube = Vector3.Normalize(new Vector3(front2.Transform.Position.X - me.X, 0, front2.Transform.Position.Z - me.Z));
    units[3].IsActive = true; Place(units[3], me + new Vector3(-toCube.Z, 0, toCube.X) * 8f); return true;
});
// While the enemy lives and stands within 30 m the bot fights it, never the cube (after it dies, back to the cube).
int cubeWhileNear = 0, nearTicks = 0, fightTicks = 0;
for (var t = 0f; t < 6f; t += 0.05f)
{
    OnZone(() => { attacker.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
    if (units[3].IsDead || !units[3].IsActive || Vector3.Distance(units[1].Transform.Position, units[3].Transform.Position) > ServerBot.NearbyEnemy) continue;
    nearTicks++;
    if (attacker.LastMode.Contains("#cube")) cubeWhileNear++;
    if (attacker.LastMode.Contains("#attack")) fightTicks++;
}
Console.WriteLine($"enemy near: {nearTicks} ticks near, {fightTicks} fighting, {cubeWhileNear} on the cube; hero hits {attacker.Hits - attacker.ObjectiveShots - heroHits}; " +
                  $"enemy dead {units[3].IsDead}; now {attacker.LastMode}");
Check(nearTicks > 10 && cubeWhileNear <= 1 && fightTicks > nearTicks / 2 && attacker.Hits - attacker.ObjectiveShots > heroHits,
    $"an enemy hero within 30 m takes priority over the cube ({fightTicks}/{nearTicks} ticks fighting, {cubeWhileNear} on the cube)");

// 6. Cubes stop sight and shots: a cube between the bot and an enemy hides the enemy, the bot's own team's cube stops
//    its shots like a wall, and a rooted bot with the enemy hidden behind a cube never hits it.
{
    var cube = front1;   // Team 1's damageable cube, 2 x 2 x 2
    var mid = cube.GetMidpoint();
    var before = mid + new Vector3(-4f, 0.2f, 0f); var behind = mid + new Vector3(4f, 0.2f, 0f); var beside = mid + new Vector3(0f, 0.2f, 4f);
    var plain1 = new BotGrid(mb, TeamType.Team1);
    var g1 = new BotGrid(mb, TeamType.Team1).WithCubes(botZone.Objectives());
    var g2 = new BotGrid(mb, TeamType.Team2).WithCubes(botZone.Objectives());
    Check(plain1.Visible(before, behind) && !g1.Visible(before, behind) && !g2.Visible(before, behind),
        "a cube between two points hides one from the other, for both teams (the block grid alone saw through it)");
    Check(g1.Visible(before, beside + new Vector3(-4f, 0f, 0f)), "a line beside the cube stays clear");
    var stop = g1.FirstBlocked(before, behind);
    Check(stop is { } s1 && MathF.Abs(s1.X - (mid.X - 1f)) < 0.1f, $"the team's own cube stops its shots at the near face ({stop})");
    Check(g2.FirstBlocked(before, behind) is not { } s2 || s2.X > mid.X + 1f, "an enemy cube is a target, not a wall, for the shot check");

    botsField.Clear();
    var shooter = new ServerBot(2, vander, TeamType.Team2, "[BOT] Shooter", 31);
    botsField[2] = shooter;
    var rootBuffs = (Dictionary<BuffType, float>)typeof(Unit).GetField("_buffs", Any)!.GetValue(units[2])!;
    var parked = new List<Unit>();
    OnZone(() =>
    {
        foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
        Place(units[2], new Vector3(before.X, cube.Transform.Position.Y, before.Z));
        Place(units[4], new Vector3(behind.X, cube.Transform.Position.Y, behind.Z));
        rootBuffs[BuffType.Root] = 1;
        // Section 4's stations stand beside this spot; the bot would dig them now (enemy devices are targets), and
        // this check is about the hero behind the cube.
        parked.AddRange(((IBotZone)botZone).TeamDevices(TeamType.Team1).Where(d => Vector3.Distance(d.Transform.Position, before) < 8f));
        foreach (var d in parked) d.IsActive = false;
        return true;
    });
    for (var t = 0f; t < 3f; t += 0.05f) { OnZone(() => { shooter.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
    var heroHitsBehind = shooter.Hits - shooter.ObjectiveShots;
    Console.WriteLine($"rooted, enemy behind the enemy's cube: shots {shooter.Shots}, hero hits {heroHitsBehind}, cube hits {shooter.ObjectiveShots}, device hits {shooter.DeviceHits}, mode {shooter.LastMode}; " +
                      "team 1 devices within 30 m: " + string.Join(", ", OnZone(() => ((IBotZone)botZone).TeamDevices(TeamType.Team1)
                          .Where(d => d.IsActive && Vector3.Distance(d.Transform.Position, before) < 30f).Select(d => $"{d.UnitCard?.Id}@{d.Transform.Position}").ToList())));
    Check(shooter.Shots == 0 && heroHitsBehind == 0, $"it does not fire at an enemy hidden behind the enemy's cube ({shooter.Shots} shots, {heroHitsBehind} hero hits)");
    OnZone(() => { foreach (var d in parked) d.IsActive = true; return true; });
    OnZone(() => { rootBuffs.Remove(BuffType.Root); return true; });

    // Its own cube in the way: before the fix the shot went straight through it (own cubes were not shot targets).
    var own = new ServerBot(1, vander, TeamType.Team1, "[BOT] OwnCube", 33);
    botsField.Clear(); botsField[1] = own;
    var ownBuffs = (Dictionary<BuffType, float>)typeof(Unit).GetField("_buffs", Any)!.GetValue(units[1])!;
    OnZone(() =>
    {
        foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
        Place(units[1], new Vector3(before.X, cube.Transform.Position.Y, before.Z));
        Place(units[2], new Vector3(behind.X, cube.Transform.Position.Y, behind.Z));
        ownBuffs[BuffType.Root] = 1; return true;
    });
    for (var t = 0f; t < 3f; t += 0.05f) { OnZone(() => { own.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
    Console.WriteLine($"rooted, enemy behind its own cube: shots {own.Shots}, hero hits {own.Hits}, mode {own.LastMode}");
    Check(own.Shots == 0 && own.Hits == 0, $"it does not shoot through its own cube at an enemy behind it ({own.Shots} shots, {own.Hits} hits)");
    OnZone(() => { ownBuffs.Remove(BuffType.Root); return true; });
}

// 7. Vander: zaps (gloves primary) are his attack out to 30 m, the ball lightning only beyond; the gloves' alt beam only
//    heals allies in low health, it is no longer an attack.
{
    float Fit(BotProfileRule r, float d)
    {
        if (d < r.Min || d > r.Max) return 0f;
        var best = Math.Clamp(r.BestRange, r.Min, r.Max);
        return d <= best || r.Max <= best ? 1f : 1f - 0.5f * (d - best) / (r.Max - best);
    }
    string BestAttack(float d)
    {
        var picks = new List<(string Label, float Score)>();
        foreach (var gear in new[] { "gear_magnus_static_gloves", "gear_magnus_ball_lightning" })
        for (byte tool = 0; tool < 2; tool++)
        foreach (var r in BotProfiles.For(gear, tool))
            if (r.Intent == "attack" && Fit(r, d) > 0f) picks.Add((gear + "#" + r.Fire, r.Weight * Fit(r, d)));
        return picks.Count == 0 ? "none" : picks.MaxBy(p => p.Score).Label;
    }
    foreach (var d in new[] { 6f, 12f, 20f, 29f })
        Check(BestAttack(d) == "gear_magnus_static_gloves#primary", $"at {d} m Vander zaps ({BestAttack(d)})");
    Check(BestAttack(45f) == "gear_magnus_ball_lightning#primary", $"beyond the zaps' range, ball lightning ({BestAttack(45f)})");
    var altRules = BotProfiles.For("gear_magnus_static_gloves", 1).ToList();
    Check(altRules.All(r => r.Intent == "heal_ally") && altRules.Count == 1 && altRules[0].AllyBelow is > 0f and <= 0.5f,
        $"the alt beam only heals allies below half health ({string.Join(", ", altRules.Select(r => r.Intent + "@" + r.AllyBelow))})");
}

// 8. Retreat: low on health with nobody around it walks into its team's nearest heal station aura and waits there; once
//    healed it stops; with an enemy within 30 m it keeps fighting instead.
{
    var healthField = typeof(Unit).GetField("_health", Any)!;
    void SetHealth(Unit u, float fraction) => healthField.SetValue(u, fraction * u.UnitMaxHealth(u.UnitCard!.Health!.Health!.MaxHealth));
    var station = botZone.TeamDevices(TeamType.Team1).Where(BotBuilder.IsHealStation).OrderBy(u => u.Transform.Position.X).First();
    var stationFloor = new Vector3(station.GetMidpoint().X, station.Transform.Position.Y, station.GetMidpoint().Z);
    botsField.Clear();
    var hurt = new ServerBot(1, vander, TeamType.Team1, "[BOT] Hurt", 41);
    typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(hurt, 1e9f);
    botsField[1] = hurt;
    var g = new BotGrid(mb, TeamType.Team1);
    var startAt = front1.Transform.Position + new Vector3(-12f, 0f, 6f);
    var startY = g.SurfaceAt(new Vector3(startAt.X, 40f, startAt.Z), 0f, 40) ?? front1.Transform.Position.Y;
    OnZone(() =>
    {
        foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
        Place(units[1], new Vector3(startAt.X, startY, startAt.Z)); SetHealth(units[1], 0.25f); return true;
    });
    var closest = float.MaxValue; var inAura = 0;
    for (var t = 0f; t < 20f; t += 0.05f)
    {
        OnZone(() => { hurt.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
        var d = Vector3.Distance(units[1].Transform.Position, stationFloor);
        closest = MathF.Min(closest, d);
        if (d <= 3.5f) inAura++;
    }
    Console.WriteLine($"retreat: retreats {hurt.Retreats}, closest {closest:0.0} m to the station at {stationFloor}, {inAura} ticks in the aura, mode {hurt.LastMode}");
    Check(hurt.Retreats == 1 && hurt.Retreating && closest <= 3.5f && inAura > 100 && hurt.LastMode.StartsWith("retreat"),
        $"at 25% health with no enemy it goes into the heal station aura and waits ({inAura} ticks within 3.5 m)");
    OnZone(() => { SetHealth(units[1], 0.95f); return true; });
    for (var t = 0f; t < 0.5f; t += 0.05f) { OnZone(() => { hurt.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
    Check(!hurt.Retreating, "healed, it stops retreating");

    OnZone(() =>
    {
        var me = units[1].Transform.Position;
        SetHealth(units[1], 0.25f);
        units[2].IsActive = true; Place(units[2], me + new Vector3(8f, 0f, 0f)); return true;   // units[3] died in step 5
    });
    var retreatTicks = 0; var fightTicks2 = 0;
    for (var t = 0f; t < 3f; t += 0.05f)
    {
        OnZone(() => { hurt.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
        if (hurt.Retreating) retreatTicks++;
        if (hurt.LastMode.Contains("#attack")) fightTicks2++;
    }
    Console.WriteLine($"low with an enemy near: {retreatTicks} retreating ticks, {fightTicks2} fighting, mode {hurt.LastMode}");
    Check(retreatTicks == 0 && fightTicks2 > 0, $"low on health but with an enemy within 30 m it keeps fighting ({fightTicks2} fighting ticks)");
}

// 9. Trees: an enemy on top of a tree that falls once its trunk base is cut (base 101,9,69 on Paradise winter) gets
//    the tree cut from under it; on a tree leaning on terrain (base 93,18,35) the bot does not try; a hero up a
//    tree is a splash weapon's target first.
{
    var tg = new BotGrid(mb, TeamType.Team1).WithCubes(botZone.Objectives());
    (Vector3 Feet, (int X, int Y, int Z) Support) TopOf(int bx, int bz)
    {
        // The highest tree block above the trunk, with two clear cells over it.
        for (var y = mb.SizeY - 3; y > 0; y--)
            if (!mb[bx, y, bz].IsAir && mb[bx, y + 1, bz].IsAir && mb[bx, y + 2, bz].IsAir) return (new Vector3(bx + 0.5f, y + 1, bz + 0.5f), (bx, y, bz));
        throw new Exception("no top");
    }
    Vector3 Ground(float x, float z, float fromY) => new(x, tg.SurfaceAt(new Vector3(x, fromY, z), 0f, 30) ?? fromY, z);
    var cutterUnit = units[1]; var enemyUnit = units[2];
    var cutterBuffs = (Dictionary<BuffType, float>)typeof(Unit).GetField("_buffs", Any)!.GetValue(cutterUnit)!;
    cutterBuffs.Remove(BuffType.Root);
    var healthField = typeof(Unit).GetField("_health", Any)!;
    void Full(Unit u) { u.IsDead = false; healthField.SetValue(u, u.UnitMaxHealth(u.UnitCard!.Health!.Health!.MaxHealth)); }   // earlier steps killed some

    // A. The tree falls.
    var (feetA, topA) = TopOf(101, 69);
    var supportA = tg.TreeUnder(feetA);
    var basesA = supportA is { } sa ? tg.TrunkBases(sa) : [];
    Check(supportA != null && basesA.Contains((101, 9, 69)) && tg.FallsWithout(supportA.Value, basesA),
        $"standing on the tree at {feetA}: trunk base 101,9,69 found and the tree is predicted to fall ({basesA.Count} bases)");
    botsField.Clear();
    var cutter = new ServerBot(1, vander, TeamType.Team1, "[BOT] Lumberjack", 51);
    typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(cutter, 1e9f);
    var cutLog = new List<string>(); cutter.OnEvent = e => cutLog.Add(e);
    botsField[1] = cutter;
    OnZone(() =>
    {
        foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
        Place(cutterUnit, Ground(97.5f, 69.5f, 14f)); Full(cutterUnit);
        Place(enemyUnit, feetA); Full(enemyUnit); return true;
    });
    int cutRun = 0, cutWalk = 0;
    for (var t = 0f; t < 25f && cutter.TreesFelled == 0; t += 0.05f)
    {
        var before = cutterUnit.Transform.Position;
        OnZone(() => { cutter.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
        // On its way to the trunk (moving in cut-tree mode): sprinting, as a player running to cut the tree.
        if (cutter.LastMode.StartsWith("cut-tree") && Vector3.Distance(before, cutterUnit.Transform.Position) > 0.05f)
        { if (cutter.Sprinting) cutRun++; else cutWalk++; }
    }
    foreach (var l in cutLog.Where(l => l.Contains("tree"))) Console.WriteLine("  " + l);
    Console.WriteLine($"tree A: cuts {cutter.TreeCuts}, trunk hits {cutter.TrunkHits}, felled {cutter.TreesFelled}, base air {tg.AirAt((101, 9, 69))}, " +
                      $"support air {tg.AirAt(supportA!.Value)}, top air {tg.AirAt(topA)}, bot at {cutterUnit.Transform.Position}, mode {cutter.LastMode}");
    Console.WriteLine($"tree A: on the way {cutRun} ticks sprinting, {cutWalk} walking");
    Check(cutRun > 0 && cutWalk <= cutRun / 4, $"it runs to the tree, not walks ({cutRun} ticks sprinting, {cutWalk} walking)");
    Check(cutter.TreeCuts == 1 && cutter.TrunkHits > 0 && tg.AirAt(supportA.Value) && tg.AirAt(topA) && cutter.TreesFelled == 1,   // the stump may stay
        $"it cuts the trunk and the tree under the enemy falls ({cutter.TrunkHits} trunk hits)");
    for (var t = 0f; t < 2f; t += 0.05f) { OnZone(() => { cutter.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
    Check(!cutter.Cutting && !cutter.LastMode.StartsWith("cut-tree"), $"with the tree down it goes back to fighting ({cutter.LastMode})");

    // B. A tree leaning on terrain: predicted to stay, so no cutting.
    var (feetB, _) = TopOf(93, 35);
    var supportB = tg.TreeUnder(feetB)!.Value;
    var basesB = tg.TrunkBases(supportB);
    Check(basesB.Contains((93, 18, 35)) && !tg.FallsWithout(supportB, basesB), "the tree at 93,18,35 is predicted to stay up (it leans on terrain)");
    botsField.Clear();
    var standB = tg.StandsAround((93, 18, 35)).Last();   // a real spot beside the trunk
    var looker = new ServerBot(1, vander, TeamType.Team1, "[BOT] Looker", 53);
    typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(looker, 1e9f);
    botsField[1] = looker;
    OnZone(() =>
    {
        foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
        Place(cutterUnit, standB); Full(cutterUnit);
        Place(enemyUnit, feetB); Full(enemyUnit); return true;
    });
    var movedB = 0f; var fromB = cutterUnit.Transform.Position;
    for (var t = 0f; t < 8f; t += 0.05f)
    {
        OnZone(() => { looker.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
        movedB = MathF.Max(movedB, Vector3.Distance(fromB, cutterUnit.Transform.Position));
    }
    Console.WriteLine($"tree B: cuts {looker.TreeCuts}, standing {looker.TreesStanding}, shots {looker.Shots}, moved {movedB:0.0} m, mode {looker.LastMode}");
    Check(looker.TreeCuts == 0 && looker.TrunkHits == 0 && tg.TrunkAt((93, 18, 35)) && (looker.Shots > 0 || movedB > 2f),
        $"it leaves a tree that would not fall and looks for an angle instead ({looker.Shots} shots, moved {movedB:0.0} m)");

    // C. Splash weapons first against a hero up a tree: at ~29 m Vander's ball lightning (splash) beats his zaps
    //    against a hero in a tree, while a hero on open ground at the same distance gets the zaps.
    var (feetC, _) = TopOf(88, 69);
    var midC = feetC + new Vector3(0f, 1f, 0f);
    // The vantage this case was written against is a held point 26 m up over the lake (no ground in reach below).
    // With the water floor the scan lands on the water and picks a spot that sees the crown directly, so the case
    // keeps the dry map it was built on; the water itself is covered by BotSwimFixture.
    var lake = mb.WaterPlane; mb.WaterPlane = null;
    Vector3? spot = null;
    for (var a = 0; a < 72 && spot == null; a++)
    {
        var dir = new Vector3(MathF.Cos(a * MathF.PI / 36f), 0f, MathF.Sin(a * MathF.PI / 36f));
        var p = Ground(feetC.X + dir.X * 29f, feetC.Z + dir.Z * 29f, feetC.Y + 6f);
        if (Math.Abs(new Vector2(p.X - feetC.X, p.Z - feetC.Z).Length() - 29f) < 0.5f && tg.Visible(p + new Vector3(0f, 1.6f, 0f), midC)) spot = p;
    }
    Check(spot != null, $"a spot 29 m from the tree with a clear line to its top ({spot})");
    if (spot is { } sp)
    {
        Vector3? lastAim = null;
        string Weapon(Vector3 enemyFeet)
        {
            botsField.Clear();
            var gunner = new ServerBot(1, vander, TeamType.Team1, "[BOT] Gunner", 57);
            typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(gunner, 1e9f);
            botsField[1] = gunner;
            OnZone(() =>
            {
                foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
                Place(cutterUnit, sp); Full(cutterUnit); cutterBuffs[BuffType.Root] = 1;
                Place(enemyUnit, enemyFeet); Full(enemyUnit); return true;
            });
            for (var t = 0f; t < 1.5f; t += 0.05f) { OnZone(() => { gunner.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
            OnZone(() => { cutterBuffs.Remove(BuffType.Root); return true; });
            var cur = typeof(ServerBot).GetField("_current", Any)!.GetValue(gunner);
            lastAim = (Vector3?)cur?.GetType().GetField("AimAt")!.GetValue(cur);
            return gunner.LastMode;
        }
        var onTree = Weapon(feetC);
        Console.WriteLine($"hero hidden up a tree: {onTree}, splash aimed at {lastAim}");
        Check(onTree.Contains("gear_magnus_ball_lightning#primary"), $"against a hero up a tree it picks the splash weapon ({onTree})");
        Check(lastAim is { } la && Vector3.Distance(la, feetC + new Vector3(0f, 1f, 0f)) <= 3f * 0.9f,
            $"hidden in the crown, it aims the splash at a reachable point within the blast radius ({lastAim})");
        // The rule itself: within the zaps' range the 1.5x tree bonus is what lifts the splash weapon over them.
        var zapRule = BotProfiles.For("gear_magnus_static_gloves", 0).First(r => r.Intent == "attack");
        var ballRule = BotProfiles.For("gear_magnus_ball_lightning", 0).First(r => r.Intent == "attack");
        Check(ballRule.Weight < zapRule.Weight && ballRule.Weight * 1.5f > zapRule.Weight,
            $"zaps beat ball lightning on open ground ({zapRule.Weight} vs {ballRule.Weight}) but not against a tree camper ({ballRule.Weight * 1.5f})");
    }
    mb.WaterPlane = lake;
}

// 10. Route work: walled in by a 3-high wooden ring it digs out with the dig tool; in a 2-high metal ring (which it
//     never digs) it places a crate and climbs out over the wall. Each ring stands on its own flat patch.
{
    var wg = new BotGrid(mb, TeamType.Team1);
    (int X, int Y, int Z)? Flat((int X, int Y, int Z)? awayFrom)
    {
        // Standable at one block level over a 7 x 9 area (ramp floors count, open water does not), open above, no tree, away from cubes.
        for (var x = 6; x <= 248; x += 2)
        for (var z = 6; z <= 86; z += 2)
        {
            if (awayFrom is { } a && MathF.Abs(x - a.X) + MathF.Abs(z - a.Z) < 15) continue;
            if (objectives.Any(o => MathF.Abs(o.GetMidpoint().X - x) < 6f && MathF.Abs(o.GetMidpoint().Z - (z + 1)) < 7f)) continue;
            if (!wg.SettleStandable(new Vector3(x + 0.5f, 44f, z + 0.5f), out _, out _, out _)) { }
            var top = wg.SurfaceAt(new Vector3(x + 0.5f, 44f, z + 0.5f), 0f, 44);
            if (top is not { } ty) continue;
            var y = (int)MathF.Floor(ty + 0.05f);
            var ok = true;
            for (var dx = -3; dx <= 3 && ok; dx++)
            for (var dz = -3; dz <= 5 && ok; dz++)
                ok = wg.Standable(x + dx, y, z + dz) && !wg.SwimCell(x + dx, y, z + dz) && wg.Clear(x + dx, y + 3, z + dz) &&
                     wg.TreeUnder(new Vector3(x + dx + 0.5f, y, z + dz + 0.5f)) == null;
            if (ok) return (x, y, z);
        }
        return null;
    }
    var bot1 = units[1]; var foe = units[2];
    ((Dictionary<BuffType, float>)typeof(Unit).GetField("_buffs", Any)!.GetValue(bot1)!).Remove(BuffType.Root);
    var healthField2 = typeof(Unit).GetField("_health", Any)!;
    void Revive(Unit u) { u.IsDead = false; healthField2.SetValue(u, u.UnitMaxHealth(u.UnitCard!.Health!.Health!.MaxHealth)); }
    void Ring((int X, int Y, int Z) at, string block, int height) => OnZone(() =>
    {
        var key = Catalogue.Key(block);
        for (var dx = -2; dx <= 2; dx++)
        for (var dz = -2; dz <= 2; dz++)
        {
            if (Math.Max(Math.Abs(dx), Math.Abs(dz)) != 2) continue;
            for (var h = 0; h < height; h++)
                mb.AddBlock(key, new Vector3s(at.X + dx, at.Y + h, at.Z + dz), new Vector3s(at.X + dx, at.Y + h - 1, at.Z + dz), Direction2D.Front, null);
        }
        return true;
    });
    (ServerBot Bot, List<string> Log, bool Escaped, float Seconds) Escape((int X, int Y, int Z) at, string name, float seconds)
    {
        botsField.Clear();
        var b = new ServerBot(1, vander, TeamType.Team1, "[BOT] " + name, 61);
        typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(b, 1e9f);
        var log = new List<string>(); b.OnEvent = e => log.Add(e);
        botsField[1] = b;
        var centre = new Vector3(at.X + 0.5f, at.Y, at.Z + 0.5f);
        OnZone(() =>
        {
            foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
            Place(bot1, centre); Revive(bot1); bot1.Resource = 15000f;
            Place(foe, centre + new Vector3(0f, 0f, 5f)); Revive(foe); return true;
        });
        var escaped = false; var t = 0f;
        for (; t < seconds && !escaped; t += 0.05f)
        {
            OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
            var p = bot1.Transform.Position;
            // Out of the ring, up on it with a line to the enemy, or hitting the enemy through the way it made.
            escaped = b.Hits > 0 || Math.Max(MathF.Abs(p.X - centre.X), MathF.Abs(p.Z - centre.Z)) > 2.6f ||
                      (p.Y >= at.Y + 0.9f && new BotGrid(mb, TeamType.Team1).Visible(p + new Vector3(0f, 1.6f, 0f), foe.GetMidpoint()));
        }
        return (b, log, escaped, t);
    }
    void Show(string what, (ServerBot Bot, List<string> Log, bool Escaped, float Seconds) r)
    {
        foreach (var l in r.Log.Where(l => l.Contains("route") || l.Contains("dug") || l.Contains("stair") || l.Contains("stuck"))) Console.WriteLine("  " + l);
        Console.WriteLine($"{what}: escaped {r.Escaped} after {r.Seconds:0.0} s, digs {r.Bot.Digs}, crates {r.Bot.StairCrates}, hits on the enemy {r.Bot.Hits}, work plans {r.Bot.WorkPlans}, " +
                          $"aborts {r.Bot.WorkAborts}, at {bot1.Transform.Position}, mode {r.Bot.LastMode}");
    }

    var patchA = Flat(null);
    var patchB = patchA;   // one patch: the wooden ring is cleared before the metal one
    Check(patchA != null && patchB != null, $"two flat open patches for the work tests ({patchA}, {patchB})");
    if (patchA is { } pa && patchB is { } pb)
    {
        // A. Wooden ring, 3 high: dig out.
        Ring(pa, "block_wood", 3);
        var walled = new BotGrid(mb, TeamType.Team1);
        walled.FindPath(new Vector3(pa.X + 0.5f, pa.Y, pa.Z + 0.5f), new Vector3(pa.X + 0.5f, pa.Y, pa.Z + 5.5f), 1.5f);
        Check(!walled.LastPathReached, "walled in by the wooden ring there is no walking route out");
        lock (broadcast) broadcast.Clear();
        var dug = Escape(pa, "Digger", 25f);
        Show("dig out", dug);
        Check(dug.Escaped && dug.Bot.Digs > 0 && dug.Bot.WorkPlans > 0, $"it digs through the wooden ring with its dig tool and gets out ({dug.Bot.Digs} dig hits)");
        // Other clients animate the shovel from the events a player's client sends for its auto-fire tool: the fire
        // loop on for the burst and a tool fire before every hit (the bot used to send neither while digging).
        List<ZoneEvent> digEvents; lock (broadcast) digEvents = broadcast.Where(e => e is ZoneEventToolFireLoop or ZoneEventToolFire).ToList();
        var digLoopsOn = digEvents.Count(e => e is ZoneEventToolFireLoop { Active: true, ToolIndex: 0 } l && l.UnitId == bot1.Id);
        var digFires = digEvents.Count(e => e is ZoneEventToolFire { ToolIndex: 0 } f && f.UnitId == bot1.Id);
        Check(digLoopsOn >= 1 && digFires >= dug.Bot.Digs,
            $"other clients see the dig: the tool's fire loop and a tool fire per hit ({digLoopsOn} loops on, {digFires} fires, {dug.Bot.Digs} digs)");

        // B. Metal ring, 2 high, after clearing what is left of the wooden one: no digging through metal, so a crate step and a climb.
        OnZone(() =>
        {
            var wipe = new DamageData(0, 0, 0, 0, 0, 1e6f, 0, 0, false, false, true, true);
            for (var dx = -3; dx <= 3; dx++) for (var dz = -3; dz <= 3; dz++) for (var h = 0; h < 4; h++)
                if (!mb[pa.X + dx, pa.Y + h, pa.Z + dz].IsAir) mb.DamageBlock(new Vector3s(pa.X + dx, pa.Y + h, pa.Z + dz), wipe, null, true);
            return true;
        });
        Ring(pb, "block_metal", 2);
        var metal = new BotGrid(mb, TeamType.Team1);
        var digOnly = metal.FindPath(new Vector3(pb.X + 0.5f, pb.Y, pb.Z + 0.5f), new Vector3(pb.X + 0.5f, pb.Y, pb.Z + 5.5f), 1.5f, 0f, 30000, dig: true);
        Check(!metal.LastPathReached, "it never plans to dig metal");
        var climbed = Escape(pb, "Climber", 25f);
        Show("climb out", climbed);
        Check(climbed.Escaped && climbed.Bot.StairCrates >= 1 && climbed.Bot.Digs == 0,
            $"in the metal ring it places a crate and climbs out ({climbed.Bot.StairCrates} crates, {climbed.Bot.Digs} digs)");
    }

    // 11. Gravity for a bot's devices: with the block under it dug away, a bot-owned heal station drops onto the block
    //     below (no client simulates it), lands once (UnitCommonLand) and then stays put; a player's device is left to
    //     its owner's client as before.
    {
        var stations = botZone.TeamDevices(TeamType.Team1).Where(u => BotBuilder.IsHealStation(u) || BotBuilder.IsAmmoStation(u))
            .Where(u => u.AttachedTo is { } a && mb[a.x, a.y - 1, a.z].IsSolid && mb[a.x, a.y - 2, a.z].IsSolid).Take(2).ToList();
        Check(stations.Count == 2, $"two built stations stand on solid ground ({stations.Count})");
        if (stations.Count == 2)
        {
            var botOwned = stations[0]; var playerOwned = stations[1];
            botOwned.OwnerPlayerId = GameZone.FirstBotPlayerId + 99;   // as a server bot built it
            var fromY = botOwned.Transform.Position.Y; var playerY = playerOwned.Transform.Position.Y;
            var under = botOwned.AttachedTo!.Value; var underPlayer = playerOwned.AttachedTo!.Value;
            var landsBefore = broadcast.Count(e => e is ZoneEventUnitCommonLand l && l.UnitId == botOwned.Id);
            OnZone(() =>
            {
                var wipe = new DamageData(0, 0, 0, 0, 0, 1e6f, 0, 0, false, false, true, true);
                mb.DamageBlock(under, wipe, null, true); mb.DamageBlock(underPlayer, wipe, null, true);
                return true;
            });
            var falling = OnZone(() => (int)typeof(GameZone).GetProperty("BotFallingCount", Any)!.GetValue(zone)!);
            for (var t = 0f; t < 3f; t += 0.05f) { OnZone(() => { Call("StepBotDeviceFalls", 0.05f); return true; }); Thread.Sleep(2); }
            var landed = botOwned.Transform.Position;
            var restsOn = new Vector3s((int)MathF.Floor(landed.X), (int)MathF.Floor(landed.Y - 0.6f), (int)MathF.Floor(landed.Z));
            var lands = broadcast.Count(e => e is ZoneEventUnitCommonLand l && l.UnitId == botOwned.Id) - landsBefore;
            Console.WriteLine($"device fall: dug {under}, station {fromY:0.00} -> {landed.Y:0.00}, rests on {restsOn} " +
                              $"({(mb.ContainsBlock(restsOn) ? mb[restsOn].Card.Id : "outside")}), lands {lands}, dead {botOwned.IsDead}; player's {playerY:0.00} -> {playerOwned.Transform.Position.Y:0.00}");
            Check(falling == 1 && !botOwned.IsDead && MathF.Abs(fromY - 1f - landed.Y) < 0.01f && mb[restsOn].IsSolid && lands == 1,
                $"the bot's station drops one block onto solid ground and lands once ({fromY:0.00} -> {landed.Y:0.00})");
            Check(playerOwned.Transform.Position.Y == playerY, "a player's device still falls on its owner's client, not the server");
        }
    }

    // 12. Sweeney (boxer) combo: the graviton pull, then graviton punches while the enemy is close (no switch to the
    //     blitz stance); when the enemy gets away, a reload and another pull.
    {
        // The work tests' patch, with the metal ring cleared.
        var boxerPatch = patchA;
        if (boxerPatch is { } cp)
            OnZone(() =>
            {
                // Metal takes no damage: remove the ring's blocks outright.
                for (var dx = -3; dx <= 3; dx++) for (var dz = -3; dz <= 3; dz++) for (var h = 0; h < 4; h++)
                    if (!mb[cp.X + dx, cp.Y + h, cp.Z + dz].IsAir) mb.RemoveBlock(new Vector3s(cp.X + dx, cp.Y + h, cp.Z + dz));
                return true;
            });
        Check(boxerPatch is { } cleared && Enumerable.Range(-2, 5).All(d => mb[cleared.X + d, cleared.Y, cleared.Z + 2].IsAir && mb[cleared.X + 2, cleared.Y + 1, cleared.Z + d].IsAir),
            $"the patch is clear again for the boxer ({boxerPatch})");
        if (boxerPatch is { } bp)
        {
            players[5] = new PlayerLobbyState { PlayerId = 5, Team = TeamType.Team1, Hero = boxer, Nickname = "sweeney", Devices = Devices(), DeviceLevels = Levels(), Perks = [] };
            dbPlayers[5] = new PlayerData { PlayerId = 5, Role = PlayerRole.User };
            var sweeney = OnZone(() => (Unit)Call("CreatePlayerUnit", 5u, new ServiceZone(new NullSender()))!);
            var target = units[3];
            botsField.Clear();
            var sb = new ServerBot(5, boxer, TeamType.Team1, "[BOT] Sweeney", 71);
            typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(sb, 1e9f);
            botsField[5] = sb;
            var at = new Vector3(bp.X + 0.5f, bp.Y, bp.Z + 0.5f);
            OnZone(() =>
            {
                foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
                Place(sweeney, at); Revive(sweeney); Place(target, at + new Vector3(0f, 0f, 5f)); Revive(target); return true;
            });
            var currentField = typeof(ServerBot).GetField("_current", Any)!;
            string Label() => currentField.GetValue(sb) is { } c ? (string)c.GetType().GetField("Label")!.GetValue(c)! : "";
            var shots = new List<string>(); var gears = new HashSet<string>();
            void Box(float seconds, Func<bool>? until = null)
            {
                for (var t = 0f; t < seconds; t += 0.05f)
                {
                    var before = sb.Shots;
                    OnZone(() => { Revive(target); sb.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                    if (sb.Shots > before) shots.Add(Label());
                    gears.Add(sweeney.CurrentGear?.Card.Id ?? "");
                    if (until?.Invoke() == true) return;
                }
            }
            const string Pull = "gear_boxer_graviton_stance#alt#attack", Punch = "gear_boxer_graviton_stance#primary#attack";
            Box(4f, () => shots.Contains(Pull));
            Console.WriteLine($"sweeney: at {sweeney.Transform.Position}, enemy {target.Transform.Position}, mode {sb.LastMode}, gear {sweeney.CurrentGear?.Card.Id}, " +
                              $"shots {sb.Shots}");
            Check(shots.Count > 0 && shots[0] == Pull, $"5 m away it opens with the graviton pull ({string.Join(" > ", shots)})");
            // The pull lands the enemy next to him (the victim's client moves it; this one stands still): punches follow.
            var punchesFrom = shots.Count;
            OnZone(() => { Place(target, sweeney.Transform.Position + new Vector3(0f, 0f, 1.8f)); return true; });
            gears.Clear();
            Box(3f);
            var close = shots.Skip(punchesFrom).ToList();
            Check(close.Count >= 3 && close.All(s => s == Punch) && gears.All(g => g.StartsWith("gear_boxer_graviton_stance")),
                $"with the enemy close it keeps punching with the graviton stance ({close.Count} hits: {string.Join(", ", close.Distinct())}; gears {string.Join(", ", gears)})");
            // The enemy gets away to 5 m with the pull spent: the reload runs while he walks back in, and he punches
            // (no circling at pull range).
            var reloads = sb.Reloads; var punchesBefore = shots.Count(s => s == Punch);
            OnZone(() => { Place(sweeney, at); Place(target, at + new Vector3(0f, 0f, 5f)); return true; });   // within the flat patch
            var trace = new List<string>(); var escapeModes = new HashSet<string>(); var nearest = float.MaxValue; var pullStrafe = 0;
            Box(5f, () =>
            {
                var alt = sweeney.CurrentGear?.GetTool(1)?.GetAmmoData();
                var d = Vector3.Distance(sweeney.Transform.Position, target.Transform.Position);
                nearest = MathF.Min(nearest, d);
                escapeModes.Add(sb.LastMode.Split(' ')[0]);
                if (sb.LastMode.StartsWith("strafe") && sb.LastMode.Contains("#alt#")) pullStrafe++;
                trace.Add($"{d:0.0}:{Label().Split('#').Skip(1).FirstOrDefault()}:{alt?.Mag}/{alt?.Pool}:{sb.LastMode.Split(' ')[0]}");
                return shots.Count(s => s == Punch) > punchesBefore + 2;
            });
            Console.WriteLine("escape trace: " + string.Join(" ", trace.Where((_, i) => i % 4 == 0)));
            Check(sb.Reloads > reloads && escapeModes.Contains("close-in") && pullStrafe == 0 && nearest <= 3.2f &&
                  shots.Count(s => s == Punch) > punchesBefore + 2,
                $"with the pull reloading he walks back in and punches ({sb.Reloads - reloads} reloads, closest {nearest:0.0} m, modes {string.Join(",", escapeModes)}, {pullStrafe} ticks circling at pull range, " +
                $"{shots.Count(s => s == Punch) - punchesBefore} punches)");

            // No pulls left at all (the pool is empty): he still closes to punching range, from 8 m.
            OnZone(() =>
            {
                foreach (var g in new[] { 1, 2 })
                    if (sweeney.Gears[g].GetTool(1)?.GetAmmoData() is { } ammo && sweeney.Gears[g].Card.Id == "gear_boxer_graviton_stance") { ammo.Mag = 0; ammo.Pool = 0; }
                Place(sweeney, at); Place(target, at + new Vector3(0f, 0f, 8f)); return true;
            });
            var dryModes = new HashSet<string>(); var dryPunches = shots.Count(s => s.EndsWith("#primary#attack")); var dryNearest = float.MaxValue; var dryFrom = shots.Count;
            Box(6f, () =>
            {
                dryNearest = MathF.Min(dryNearest, Vector3.Distance(sweeney.Transform.Position, target.Transform.Position));
                dryModes.Add(sb.LastMode.Split(' ')[0]);
                return shots.Count(s => s.EndsWith("#primary#attack")) > dryPunches + 2;
            });
            Console.WriteLine($"no pulls left: closest {dryNearest:0.0} m, modes {string.Join(",", dryModes)}, shots {string.Join(" > ", shots.Skip(shots.Count - 5))}");
            Check(dryNearest <= 3.2f && shots.Count(s => s.EndsWith("#primary#attack")) > dryPunches + 2 && shots.Skip(dryFrom).All(s => s != Pull),
                $"with no pulls left he walks in from 8 m and punches (closest {dryNearest:0.0} m, modes {string.Join(",", dryModes)})");
        }
    }

    // 13. The Blockbuster: with a crate down and an enemy hero near, the bot fights the enemy and leaves the crate;
    //     with the enemy gone it goes to the crate and breaks it with its tool (objective health: only the tool's
    //     melee counts), then walks onto the Blockbuster pickup and takes it, as a client does on touch.
    if (patchA is { } bbp)
    {
        var at = new Vector3(bbp.X + 0.5f, bbp.Y, bbp.Z + 0.5f);
        var crateCard = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_supply_blockbuster_classic"))!;
        botsField.Clear();
        var bbBot = new ServerBot(1, vander, TeamType.Team1, "[BOT] Blockbuster", 81);
        typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(bbBot, 1e9f);
        botsField[1] = bbBot;
        var enemyBb = units[3];
        var crate = OnZone(() =>
        {
            foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
            Place(units[1], at); Revive(units[1]);
            Place(enemyBb, at + new Vector3(0f, 0f, -6f)); Revive(enemyBb);
            return (Unit)Call("CreateUnit", crateCard, new ZoneTransform { Position = at + new Vector3(2f, 0f, 2f), Rotation = new Vector3s(0, 0, 0) },
                null, null, false, false)!;
        });
        Check(crate.Team == TeamType.Neutral && botZone.Blockbusters().Contains(crate), $"a Blockbuster crate is down (team {crate.Team}, {crate.UnitCard?.Health?.Health?.HealthType})");
        var crateHp = crate.HealthPercentage;
        var heroHitsBefore = bbBot.Hits - bbBot.ObjectiveShots; int onCrateWhileEnemy = 0, fightingTicks = 0;
        for (var t = 0f; t < 4f; t += 0.05f)
        {
            OnZone(() => { Revive(enemyBb); bbBot.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
            if (bbBot.LastMode.Contains("#blockbuster")) onCrateWhileEnemy++;
            if (bbBot.LastMode.Contains("#attack")) fightingTicks++;
        }
        Check(onCrateWhileEnemy == 0 && fightingTicks > 20 && bbBot.Hits - bbBot.ObjectiveShots > heroHitsBefore && crate.HealthPercentage == crateHp,
            $"with an enemy 6 m away it fights the enemy first and leaves the crate ({fightingTicks} fighting ticks, {bbBot.Hits - bbBot.ObjectiveShots - heroHitsBefore} hero hits, crate {crate.HealthPercentage:0.00})");

        // The enemy is dead: break the crate, then take what it drops.
        OnZone(() => { enemyBb.IsActive = false; Place(enemyBb, new Vector3(128.5f, 40f, 48.5f)); return true; });
        var bbModes = new HashSet<string>(); var crateHits = bbBot.ObjectiveShots; Unit? pickup = null;
        for (var t = 0f; t < 30f && !crate.IsDead; t += 0.05f)
        {
            OnZone(() => { bbBot.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
            bbModes.Add(bbBot.LastMode.Split(' ')[0] + (bbBot.LastMode.Contains("#blockbuster") ? "#bb" : ""));
        }
        Console.WriteLine($"blockbuster: modes [{string.Join(",", bbModes)}] crate hits {bbBot.ObjectiveShots - crateHits} hp {crateHp:0.00} -> {crate.HealthPercentage:0.00} dead {crate.IsDead}");
        Check(crate.IsDead && bbBot.ObjectiveShots > crateHits && bbModes.Contains("cube#bb"),
            $"with the enemy gone it breaks the crate with its tool ({bbBot.ObjectiveShots - crateHits} hits)");
        pickup = OnZone(() => botZone.Pickups().FirstOrDefault(p => ServerBot.IsBlockbuster(p)));
        Check(pickup != null, $"the crate drops the Blockbuster pickup ({pickup?.UnitCard?.Id} at {pickup?.Transform.Position})");
        var taken = bbBot.PickupsTaken;
        for (var t = 0f; t < 10f && bbBot.PickupsTaken == taken; t += 0.05f) { OnZone(() => { bbBot.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); }
        var buffed = units[1].ActiveEffects.Any(e => e.Key == Catalogue.Key("effect_blockbuster_classic_buff"));
        Console.WriteLine($"pickup: taken {bbBot.PickupsTaken - taken}, pickup can be taken {pickup?.CanPickUp}, dead {pickup?.IsDead}, bot buffed {buffed}, at {units[1].Transform.Position}, mode {bbBot.LastMode}");
        Check(bbBot.PickupsTaken > taken && pickup is { CanPickUp: false } && buffed,
            $"it walks onto the pickup and takes the Blockbuster (buff on the bot: {buffed})");
    }

    // 14. Doc Eliza: the bubble gun is her weapon, and now and then (the rule's "every") a chem grenade goes in
    //     between volleys; its cloud spawns where it lands.
    if (patchA is { } ep)
    {
        var eliza = Catalogue.Key("unit_hero_doc_eliza");
        players[6] = new PlayerLobbyState { PlayerId = 6, Team = TeamType.Team1, Hero = eliza, Nickname = "eliza", Devices = [], DeviceLevels = [], Perks = [] };
        dbPlayers[6] = new PlayerData { PlayerId = 6, Role = PlayerRole.User };
        var elizaUnit = OnZone(() => (Unit)Call("CreatePlayerUnit", 6u, new ServiceZone(new NullSender()))!);
        botsField.Clear();
        var eb = new ServerBot(6, eliza, TeamType.Team1, "[BOT] Eliza", 91);
        typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(eb, 1e9f);
        botsField[6] = eb;
        var foeE = units[3];
        var at = new Vector3(ep.X + 0.5f, ep.Y, ep.Z + 0.5f);
        OnZone(() =>
        {
            foreach (var u in units.Values) { Place(u, new Vector3(128.5f, 40f, 48.5f)); u.IsActive = false; }
            Place(elizaUnit, at); Revive(elizaUnit); Place(foeE, at + new Vector3(0f, 0f, 14f)); Revive(foeE); return true;
        });

        var current = typeof(ServerBot).GetField("_current", Any)!;
        string LabelE() => current.GetValue(eb) is { } c ? (string)c.GetType().GetField("Label")!.GetValue(c)! : "";
        var throws = new List<(string Label, float T)>(); var clouds = new HashSet<uint>();
        for (var t = 0f; t < 25f; t += 0.05f)
        {
            var before = eb.Shots;
            OnZone(() =>
            {
                Revive(foeE); Place(foeE, at + new Vector3(0f, 0f, 14f)); eb.Tick(botZone, 0.05f);
                foreach (var u in botZone.OwnedUnits(6)) if (u.UnitCard?.Id?.Contains("acid_cloud") == true) clouds.Add(u.Id);
                return true;
            });
            Thread.Sleep(2);
            if (eb.Shots > before) throws.Add((LabelE(), t));

        }
        var grenades = throws.Where(s => s.Label.StartsWith("gear_doc_eliza_chem_grenade")).ToList();
        var bubbles = throws.Count(s => s.Label.StartsWith("gear_doc_eliza_bubble_gun"));
        var gaps = grenades.Zip(grenades.Skip(1), (x, y) => y.T - x.T).ToList();
        Console.WriteLine($"eliza at 14 m: {throws.Count} shots, {bubbles} bubble gun, grenades at [{string.Join(", ", grenades.Select(g => g.T.ToString("0.0")))}] s, clouds {clouds.Count}, mode {eb.LastMode}");
        Check(grenades.Count >= 2 && gaps.All(g => g >= 5.5f) && bubbles > grenades.Count,
            $"Eliza throws a chem grenade now and then between bubble gun volleys ({grenades.Count} grenades, gaps {string.Join("/", gaps.Select(g => g.ToString("0.0")))} s, {bubbles} bubble shots)");
        Check(clouds.Count >= 1, $"the grenade's gas cloud spawns ({clouds.Count} clouds)");

        // Miracle Cure (F). a) About to die with an enemy near: she casts it on herself and regenerates.
        float MaxHp(Unit u) => u.UnitMaxHealth(u.UnitCard!.Health!.Health!.MaxHealth);
        bool Has(Unit u, string effect) => u.ActiveEffects.Any(e => e.Key == Catalogue.Key(effect));
        Check(elizaUnit.AbilityCharges > 0 && elizaUnit.AbilityCard?.Id?.StartsWith("ability_eliza_miracle_cure") == true,
            $"Eliza has Miracle Cure ready ({elizaUnit.AbilityCard?.Id}, {elizaUnit.AbilityCharges} charge)");
        var castsBefore = eb.AbilityCasts;
        OnZone(() => { healthField2.SetValue(elizaUnit, MaxHp(elizaUnit) * 0.2f); return true; });
        for (var t = 0f; t < 1f && eb.AbilityCasts == castsBefore; t += 0.05f)
        {
            OnZone(() => { Revive(foeE); Place(foeE, at + new Vector3(0f, 0f, 14f)); eb.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
        }
        var selfRegen = Has(elizaUnit, "effect_status_regen_health_doc_eliza_self");
        Check(eb.AbilityCasts == castsBefore + 1 && eb.AbilityRefused == 0 && elizaUnit.AbilityCharges == 0 && selfRegen,
            $"at 20% health with an enemy near she casts Miracle Cure on herself (casts {eb.AbilityCasts - castsBefore}, charges left {elizaUnit.AbilityCharges}, self regen {selfRegen})");

        // b) A low ally 13 m away, beyond the 7.5 m range: no cast from there; she walks over and casts once in range.
        var ally = units[4];   // team 1
        OnZone(() =>
        {
            foeE.IsActive = false; Place(foeE, new Vector3(128.5f, 40f, 48.5f));
            Revive(elizaUnit); Place(elizaUnit, at); elizaUnit.AbilityCharges = 1;
            // Re-indexed too: area effects search the zone's unit octree, which Place alone leaves at the old spot.
            Revive(ally); Place(ally, at + new Vector3(0f, 0f, 13f));
            Call("RemoveUnitFromOctree", ally.Id); Call("AddUnitToOctree", ally, ally.Transform);
            healthField2.SetValue(ally, MaxHp(ally) * 0.2f);
            return true;
        });
        castsBefore = eb.AbilityCasts;
        var allyHp = ally.HealthPercentage; float castAt = -1f; var walkModes = new HashSet<string>(); var castDistance = 0f;
        for (var t = 0f; t < 12f && eb.AbilityCasts == castsBefore; t += 0.05f)
        {
            var d = Vector3.Distance(elizaUnit.Transform.Position, ally.Transform.Position);
            OnZone(() => { eb.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
            walkModes.Add(eb.LastMode.Split(' ')[0]);
            if (eb.AbilityCasts > castsBefore) { castAt = t; castDistance = d; }
        }
        var allyRegen = Has(ally, "effect_status_regen_health_doc_eliza_others");
        Console.WriteLine($"miracle cure for an ally: modes [{string.Join(",", walkModes)}], cast at {castAt:0.0} s from {castDistance:0.0} m, ally hp {allyHp:0.00} -> {ally.HealthPercentage:0.00}, regen {allyRegen}");
        Check(castAt > 0f && castDistance <= 7.5f && walkModes.Contains("to-ability"),
            $"for a low ally 13 m away she walks into range first, then casts ({castDistance:0.0} m)");
        Check(ally.HealthPercentage > allyHp && allyRegen, $"the ally is healed and regenerates ({allyHp:0.00} -> {ally.HealthPercentage:0.00})");
    }
    // 15. Active abilities (F), live catalogue: each hero's rule casts it when its intent says so, the zone accepts
    //     the cast (no refusals), and its effect lands.
    if (patchA is { } ap)
    {
        var at = new Vector3(ap.X + 0.5f, ap.Y, ap.Z + 0.5f);
        var far = new Vector3(128.5f, 40f, 48.5f);
        uint nextId = 20;
        var rival = units[3]; var friend = units[4];   // team 2, team 1
        float MaxHp(Unit u) => u.UnitMaxHealth(u.UnitCard!.Health!.Health!.MaxHealth);
        bool Has(Unit u, string effect) => u.ActiveEffects.Any(e => e.Key == Catalogue.Key(effect));
        (ServerBot Bot, Unit Unit) Hero(string heroId)
        {
            var id = nextId++; var key = Catalogue.Key(heroId);
            players[id] = new PlayerLobbyState { PlayerId = id, Team = TeamType.Team1, Hero = key, Nickname = heroId, Devices = [], DeviceLevels = [], Perks = [] };
            dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };
            var u = OnZone(() => (Unit)Call("CreatePlayerUnit", id, new ServiceZone(new NullSender()))!);
            botsField.Clear();
            var b = new ServerBot(id, key, TeamType.Team1, "[BOT] " + heroId, 100 + (int)id);
            typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(b, 1e9f);
            botsField[id] = b;
            return (b, u);
        }
        // Everything else out of the way; the given units placed, revived and re-indexed (area effects search the octree).
        void Stage(params (Unit U, Vector3 P)[] placed) => OnZone(() =>
        {
            foreach (var h in botZone.LivingHeroes().ToList()) { Place(h, far); h.IsActive = false; }
            foreach (var (u, p) in placed)
            {
                Place(u, p); if (u.PlayerId != null) Revive(u);
                Call("RemoveUnitFromOctree", u.Id); Call("AddUnitToOctree", u, u.Transform);
            }
            return true;
        });
        Unit Device(string unitId, Unit owner, Vector3 p) => OnZone(() =>
        {
            var d = (Unit)Call("CreateUnit", Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key(unitId))!,
                new ZoneTransform { Position = p, Rotation = new Vector3s(0, 0, 0) }, owner, null, false, false)!;
            return d;
        });
        // Ticks until the bot casts (or the time is up); the distance to `to` at the cast.
        (float At, float Distance) RunUntilCast(ServerBot b, Unit me, float seconds, Unit? to = null, Action? each = null)
        {
            var before = b.AbilityCasts;
            for (var t = 0f; t < seconds; t += 0.05f)
            {
                var d = to != null ? Vector3.Distance(me.Transform.Position, to.Transform.Position) : 0f;
                OnZone(() => { each?.Invoke(); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                if (b.AbilityCasts > before) return (t, d);
            }
            return (-1f, 0f);
        }
        void Hold(Unit u, Vector3 p) { Revive(u); Place(u, p); }

        // Sarge: frag grenades at the enemy he fights, a few seconds apart (3 charges).
        {
            var (b, me) = Hero("unit_hero_sarge_stone");
            var p = at + new Vector3(0f, 0f, 7f);
            Stage((me, at), (rival, p));
            var casts = new List<float>(); var hpBefore = rival.HealthPercentage; var minHp = 1f;
            for (var t = 0f; t < 12f; t += 0.05f)
            {
                var n = b.AbilityCasts;
                OnZone(() => { Hold(rival, p); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                if (b.AbilityCasts > n) casts.Add(t);
            }
            var gaps = casts.Zip(casts.Skip(1), (x, y) => y - x).ToList();
            Console.WriteLine($"sarge: casts at [{string.Join(", ", casts.Select(c => c.ToString("0.0")))}] s, refused {b.AbilityRefused}, charges {me.AbilityCharges}, hits {b.Hits}");
            Check(casts.Count >= 2 && gaps.All(g => g >= 2.9f) && b.AbilityRefused == 0,
                $"Sarge throws frag grenades at the enemy a few seconds apart ({casts.Count} in 12 s, gaps {string.Join("/", gaps.Select(g => g.ToString("0.0")))} s)");
        }

        // Yeti: the avalanche marker at the enemy within ~9 m; the slowing area spawns where it lands.
        {
            var (b, me) = Hero("unit_hero_abe");
            var p = at + new Vector3(0f, 0f, 7f);
            Stage((me, at), (rival, p));
            var areas = new HashSet<uint>();
            var (castAt, _) = RunUntilCast(b, me, 4f, null, () => Hold(rival, p));
            for (var t = 0f; t < 3f; t += 0.05f)
            {
                OnZone(() =>
                {
                    Hold(rival, p); b.Tick(botZone, 0.05f);
                    foreach (var u in botZone.OwnedUnits(me.PlayerId!.Value)) if (u.UnitCard?.Id == "unit_abe_avalanche_area") areas.Add(u.Id);
                    return true;
                });
                Thread.Sleep(2);
            }
            Console.WriteLine($"yeti: cast at {castAt:0.0} s, areas {areas.Count}, refused {b.AbilityRefused}");
            Check(castAt >= 0f && areas.Count == 1 && b.AbilityRefused == 0, $"the Yeti throws his avalanche at the enemy and the slowing area spawns ({areas.Count})");
        }

        // Sweet Science: Power Surge on an enemy device in range (it is disabled), and on himself when he is low and in danger.
        {
            var (b, me) = Hero("unit_hero_boxer");
            Stage((me, at));
            var turret = Device("unit_device_engineer_turret", rival, at + new Vector3(0f, 0f, 6f));
            var (castAt, _) = RunUntilCast(b, me, 3f);
            Console.WriteLine($"power surge: turret team {turret.Team} owner {turret.OwnerPlayerId}, cast at {castAt:0.0} s, turret disabled {turret.IsBuff(BuffType.Disabled)}");
            Check(castAt >= 0f && turret.IsBuff(BuffType.Disabled), $"Sweet Science casts Power Surge at an enemy turret 6 m away and disables it");
            OnZone(() => { turret.IsDead = true; Call("RemoveUnitFromOctree", turret.Id); return true; });
            Stage((me, at), (rival, at + new Vector3(0f, 0f, 15f)));
            OnZone(() => { me.AbilityCharges = 1; healthField2.SetValue(me, MaxHp(me) * 0.3f); return true; });
            (castAt, _) = RunUntilCast(b, me, 2f, null, () => Hold(rival, at + new Vector3(0f, 0f, 15f)));
            var regen = Has(me, "effect_status_regen_health_4s");
            Check(castAt >= 0f && regen, $"at 30% health with an enemy near he casts it for the regen (regen {regen})");
        }

        // Buffing allies: in combat, with an ally in range. Astarella's boost lands on the ally.
        foreach (var (heroId, range, effect) in new[]
                 {
                     ("unit_hero_astro", 5f, "effect_status_boost_10"), ("unit_hero_engineer", 5f, ""),
                     ("unit_hero_kira", 10f, ""), ("unit_hero_trondson", 10f, "")
                 })
        {
            var (b, me) = Hero(heroId);
            var enemyAt = at + new Vector3(0f, 0f, 15f);
            // An ally beyond range: no cast.
            Stage((me, at), (rival, enemyAt), (friend, at + new Vector3(0f, 0f, -(range + 6f))));
            var (early, _) = RunUntilCast(b, me, 1f, null, () => { Hold(rival, enemyAt); Hold(friend, at + new Vector3(0f, 0f, -(range + 6f))); });
            // The ally beside him: cast.
            var near = me.Transform.Position + new Vector3(1.5f, 0f, 0f);
            Stage((me, me.Transform.Position), (rival, enemyAt), (friend, near));
            var effectsBefore = friend.ActiveEffects.Count();
            var (castAt, _) = RunUntilCast(b, me, 2f, null, () => { Hold(rival, enemyAt); Place(friend, near); });
            var gotIt = effect == "" ? friend.ActiveEffects.Count() > effectsBefore : Has(friend, effect);
            Console.WriteLine($"{heroId}: early {early:0.0}, cast at {castAt:0.0} s, ally effects {effectsBefore} -> {friend.ActiveEffects.Count()} [{string.Join(",", friend.ActiveEffects.Select(e => Databases.Catalogue.GetCard<CardEffect>(e.Key)?.Id))}]");
            Check(early < 0f && castAt >= 0f && gotIt && b.AbilityRefused == 0,
                $"{heroId} boosts allies in combat: none with the ally {range + 6f:0} m away, cast with the ally beside him ({(effect == "" ? "new effects" : effect)}: {gotIt})");
        }

        // Area attacks on enemy heroes: Vander's cage and Kreepy's klown, cast once the enemy is in range. Vander walks
        // in from 12 m; Kreepy keeps his gloves' range (he never walks in to punch), so his enemy comes to 6 m.
        foreach (var (heroId, range, check, start) in new[]
                 {
                     ("unit_hero_magnus", 5.5f, "unit_dummy_magnus_lightning_cage", 12f), ("unit_hero_kreepy", 7f, "effect_hero_kreepy_killer_klown_debuff", 6f)
                 })
        {
            var (b, me) = Hero(heroId);
            var p = at + new Vector3(0f, 0f, start);
            Stage((me, at), (rival, p));
            var (castAt, distance) = RunUntilCast(b, me, 8f, rival, () => { Revive(rival); Place(rival, p); Call("RemoveUnitFromOctree", rival.Id); Call("AddUnitToOctree", rival, rival.Transform); });
            var landed = check.StartsWith("unit_")
                ? OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).Any(u => u.UnitCard?.Id == check) || botZone.TeamDevices(TeamType.Team1).Any(u => u.UnitCard?.Id == check))
                : Has(rival, check);
            Console.WriteLine($"{heroId}: cast at {castAt:0.0} s from {distance:0.0} m, landed {landed}");
            Check(castAt >= 0f && distance <= range + 0.5f && landed && b.AbilityRefused == 0,
                $"{heroId} casts with the enemy {distance:0.0} m away (from {start:0} m; {check}: {landed})");
        }

        // Nigel: Spot Prey (hitscan) on the enemy he fights.
        {
            var (b, me) = Hero("unit_hero_hunter");
            var p = at + new Vector3(0f, 0f, 8f);   // 14 m put him inside the terrain (seen only by a bot half inside a wall)
            Stage((me, at), (rival, p));
            var (castAt, _) = RunUntilCast(b, me, 3f, null, () => Hold(rival, p));
            var spotted = Has(rival, "effect_hero_hunter_spot_prey");
            Console.WriteLine($"nigel: cast at {castAt:0.0} s, spotted {spotted}, rival effects [{string.Join(",", rival.ActiveEffects.Select(e => Databases.Catalogue.GetCard<CardEffect>(e.Key)?.Id))}]");
            Check(castAt >= 0f && spotted && b.AbilityRefused == 0, $"Nigel marks the enemy with Spot Prey ({spotted})");
        }

        // Genie: Jinx at an enemy device when no enemy hero is around; the eye flies and stays.
        {
            var (b, me) = Hero("unit_hero_djinn");
            Stage((me, at));
            var turret = Device("unit_device_engineer_turret", rival, at + new Vector3(0f, 0f, 6f));
            var (castAt, _) = RunUntilCast(b, me, 3f);
            Unit? eye = null;
            for (var t = 0f; t < 2f; t += 0.05f)
            {
                OnZone(() => { b.Tick(botZone, 0.05f); eye ??= botZone.OwnedUnitProjectiles(me.PlayerId!.Value).FirstOrDefault(); return true; }); Thread.Sleep(2);
            }
            var moved = eye != null ? Vector3.Distance(eye.Transform.Position, at) : 0f;
            Console.WriteLine($"genie: cast at {castAt:0.0} s, eye {eye?.UnitCard?.Id} at {eye?.Transform.Position} ({moved:0.0} m out), turret at {turret.Transform.Position}");
            Check(castAt >= 0f && eye?.UnitCard?.Id == "unit_projectile_djinn_jinx" && moved > 2f && b.Orbs > 0,
                $"the Genie jinxes an enemy turret: the eye flies {moved:0.0} m toward it");
            OnZone(() => { turret.IsDead = true; Call("RemoveUnitFromOctree", turret.Id); return true; });
        }

        // Cogwheel: no mortar, no volley (and no refused cast); with a mortar of his, the volley goes at the enemy.
        {
            var (b, me) = Hero("unit_hero_cogwheel");
            var p = at + new Vector3(0f, 0f, 8f);
            Stage((me, at), (rival, p));
            var (noMortar, _) = RunUntilCast(b, me, 2f, null, () => Hold(rival, p));
            Console.WriteLine($"cogwheel volley: team {me.Team}, own devices within 6 m of the target: " + string.Join(", ", OnZone(() =>
                botZone.TeamDevices(me.Team).Where(u => !u.IsDead && Vector3.Distance(u.Transform.Position, p) < 6f).Select(u => $"{u.UnitCard?.Id}@{u.Transform.Position}").ToList())));
            Check(noMortar < 0f && b.AbilityNotReady > 0 && b.AbilityRefused == 0,
                $"without a mortar Cogwheel holds his volley (not ready {b.AbilityNotReady}, refused {b.AbilityRefused})");
            var mortar = Device("unit_device_cogwheel_mortar", me, at + new Vector3(-2f, 0f, -2f));
            var (castAt, _) = RunUntilCast(b, me, 4f, null, () => Hold(rival, p));
            Console.WriteLine($"cogwheel: mortar {mortar.UnitCard?.Id} owner {mortar.OwnerPlayerId}, cast at {castAt:0.0} s, refused {b.AbilityRefused}");
            Check(castAt >= 0f && b.AbilityRefused == 0, $"with his mortar built he fires the volley at the enemy");
            OnZone(() => { mortar.IsDead = true; Call("RemoveUnitFromOctree", mortar.Id); return true; });
            var heroData2 = (UnitDataPlayer)Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_hero_cogwheel"))!.Data!;
            Check(Databases.Catalogue.GetCard<CardAbility>(heroData2.ActiveAbilityKey)?.Validate is { Type: AbilityValidateType.Devices } &&
                  heroData2.SpecialDevices?.FirstOrDefault() == Catalogue.Key("device_cogwheel_mortar"),
                "Cogwheel's volley needs a device, so AddBot gives him his mortar (device_cogwheel_mortar)");
        }

        // Roly: Emplacement Mode on with an enemy in sight, off again once the enemy is gone.
        {
            var (b, me) = Hero("unit_hero_roly");
            var p = at + new Vector3(0f, 0f, 12f);
            Stage((me, at), (rival, p));
            var (castAt, _) = RunUntilCast(b, me, 3f, null, () => Hold(rival, p));
            var on = me.AbilityTriggered;
            OnZone(() => { rival.IsActive = false; Place(rival, far); return true; });
            var offAt = -1f;
            for (var t = 0f; t < 5f && offAt < 0f; t += 0.05f)
            {
                OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                if (!me.AbilityTriggered) offAt = t;
            }
            Console.WriteLine($"roly: on at {castAt:0.0} s ({on}), off {offAt:0.0} s after the enemy left");
            Check(castAt >= 0f && on && offAt >= 2f, $"Roly turns Emplacement Mode on in a fight and off {offAt:0.0} s after the enemy is gone");
        }

        // Juan: Vanish back to his nest when he is about to die.
        {
            var (b, me) = Hero("unit_hero_ninja");
            var p = at + new Vector3(0f, 0f, 10f);
            Stage((me, at), (rival, p));
            var nest = Device("unit_device_ninja_nest", me, at + new Vector3(0f, 0f, -12f));
            OnZone(() => { healthField2.SetValue(me, MaxHp(me) * 0.2f); return true; });
            var from = me.Transform.Position;
            var (castAt, _) = RunUntilCast(b, me, 2f, null, () => Hold(rival, p));
            var toNest = Vector3.Distance(me.Transform.Position, nest.Transform.Position);
            Console.WriteLine($"juan: cast at {castAt:0.0} s, {Vector3.Distance(from, nest.Transform.Position):0.0} -> {toNest:0.0} m from the nest, hp {me.HealthPercentage:0.00}");
            Check(castAt >= 0f && b.AbilityRefused == 0 && me.HealthPercentage > 0.2f,
                $"at 20% health Juan vanishes to his nest (hp {me.HealthPercentage:0.00}, {toNest:0.0} m from the nest)");
        }

        // 16. Owner report 2026-12-05: bots walked through cubes, Kreepy and Trondson fired faster than their cards,
        //     Kreepy punched instead of shooting, hero blocks went unused, and bots crossed the build barrier.
        (ServerBot Bot, Unit Unit) Loadout(string heroId)
        {
            // Devices as GameZone.AddBot gives them: the hero's defaults, then its first special device.
            var id = nextId++; var key = Catalogue.Key(heroId);
            var data = (UnitDataPlayer)Databases.Catalogue.GetCard<CardUnit>(key)!.Data!;
            var devs = (data.DefaultDevices ?? []).Take(8).Select((k, i) => (k, i)).ToDictionary(p => p.i + 1, p => p.k);
            if (data.SpecialDevices is { Count: > 0 } sp && devs.Count < 8 && !devs.ContainsValue(sp[0])) devs[devs.Count + 1] = sp[0];
            var levels = devs.Values.Select(k => Databases.Catalogue.GetCard<CardDevice>(k)!.GroupKey).Distinct().ToDictionary(k => k, _ => 1);
            players[id] = new PlayerLobbyState { PlayerId = id, Team = TeamType.Team1, Hero = key, Nickname = heroId, Devices = devs, DeviceLevels = levels, Perks = [] };
            dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };
            var u = OnZone(() => (Unit)Call("CreatePlayerUnit", id, new ServiceZone(new NullSender()))!);
            u.Resource = 15000f;
            botsField.Clear();
            var b = new ServerBot(id, key, TeamType.Team1, "[BOT] " + heroId, 300 + (int)id);
            typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(b, 1e9f);
            botsField[id] = b;
            return (b, u);
        }
        void Root(Unit u, bool on)
        {
            var buffs = (Dictionary<BuffType, float>)typeof(Unit).GetField("_buffs", Any)!.GetValue(u)!;
            if (on) buffs[BuffType.Root] = 1f; else buffs.Remove(BuffType.Root);
        }

        // The patch cleared of what earlier sections left on it (section 10's metal ring and crates).
        var clean = ap;
        OnZone(() =>
        {
            var wipe = new DamageData(0, 0, 0, 0, 0, 1e6f, 0, 0, false, false, true, true);
            for (var dx = -3; dx <= 3; dx++) for (var dz = -3; dz <= 5; dz++) for (var h = 0; h < 4; h++)
                if (!mb[ap.X + dx, ap.Y + h, ap.Z + dz].IsAir) mb.DamageBlock(new Vector3s(ap.X + dx, ap.Y + h, ap.Z + dz), wipe, null, true);
            return true;
        });
        var cat = new Vector3(clean.X + 0.5f, clean.Y, clean.Z + 0.5f);
        Console.WriteLine($"section 16 patches: {ap} and {clean}");

        // A. Cubes are solid: the path from one side of the team's front cube to the other goes around it (the block
        //    grid alone went straight through), and a bot hunting an enemy hidden behind it never walks into it, nor
        //    lets its body overlap a block or the cube.
        {
            phaseObj.PhaseType = ZonePhaseType.Assault;
            var cmid = front1.GetMidpoint();
            var floorY = front1.Transform.Position.Y;
            var from = new Vector3(cmid.X - 4f, floorY, cmid.Z); var to = new Vector3(cmid.X + 4f, floorY, cmid.Z);
            bool InCube(Vector3 p) => MathF.Abs(p.X - cmid.X) < 1f && MathF.Abs(p.Z - cmid.Z) < 1f && p.Y < cmid.Y + 1f && p.Y + 1.8f > cmid.Y - 1f;
            var plainPath = new BotGrid(mb, TeamType.Team1).FindPath(from, to, 0.8f);
            var cubeGrid = OnZone(() => new BotGrid(mb, TeamType.Team1).WithCubes(botZone.Obstacles()));
            var cubePath = cubeGrid.FindPath(from, to, 0.8f);
            Console.WriteLine($"cube walk: plain path {plainPath.Count} wp ({plainPath.Count(w => InCube(w.Position))} in the cube), " +
                              $"with cubes {cubePath.Count} wp reached {cubeGrid.LastPathReached} ({cubePath.Count(w => InCube(w.Position))} in the cube)");
            Check(plainPath.Any(w => InCube(w.Position)) && cubeGrid.LastPathReached && !cubePath.Any(w => InCube(w.Position)),
                "a route past a cube goes around it, not through it");
            var (b, me) = Hero("unit_hero_magnus");
            Stage((me, from), (rival, to));
            int inside = 0, overlaps = 0, ticks = 0;
            for (var t = 0f; t < 8f; t += 0.05f)
            {
                OnZone(() => { Hold(rival, to); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                var p = me.Transform.Position; ticks++;
                if (InCube(p)) inside++;
                if (!cubeGrid.BodyClear(p)) overlaps++;
            }
            Console.WriteLine($"cube hunt: {ticks} ticks, {inside} inside the cube, {overlaps} with the body in a closed cell, hits {b.Hits}, now {me.Transform.Position} {b.LastMode}");
            Check(inside == 0 && overlaps == 0 && b.Hits > 0,
                $"hunting an enemy behind a cube it walks around and fights ({inside} ticks inside, {overlaps} overlapping, {b.Hits} hits)");
        }

        // B. Fire rate from the card: every cycle is pre-attack + attack (+ a throw's hold), as on a client. Kreepy's
        //    gloves 0.2 + 0.2 s (5 shots used to go in 1 s), Trondson's lamps 0.3 + hold + 0.5 s.
        {
            var (b, me) = Hero("unit_hero_kreepy");
            var p = at + new Vector3(0f, 0f, 7f);
            Stage((me, at), (rival, p));
            Root(me, true);
            var times = new List<float>(); var last = b.Shots;
            for (var t = 0f; t < 3f; t += 0.05f)
            {
                OnZone(() => { Hold(rival, p); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                if (b.Shots > last) { times.Add(t); last = b.Shots; }
            }
            Root(me, false);
            var gaps = times.Zip(times.Skip(1), (x, y) => y - x).ToList();
            Console.WriteLine($"kreepy gloves: {times.Count} shots in 3 s, gaps {string.Join(" ", gaps.Select(g => g.ToString("0.00")))}, windups {b.Windups}");
            Check(times.Count >= 4 && gaps.Count > 0 && gaps.Min() >= 0.38f && b.Windups > 0,
                $"Kreepy's gloves fire every pre-attack + attack (0.4 s), not every 0.2 s (closest {(gaps.Count > 0 ? gaps.Min() : 0f):0.00} s)");
        }
        {
            var (b, me) = Hero("unit_hero_trondson");
            var p = cat + new Vector3(0f, 0f, 5.5f);
            Stage((me, cat + new Vector3(0f, 0f, -3f)), (rival, p));
            Root(me, true);
            void Drain() { foreach (var g in me.Gears) if (g.Card.Id?.StartsWith("gear_trondson_sonic_staff") == true && g.GetTool(0)?.GetAmmoData() is { } a) { a.Mag = 0; a.Pool = 0; } }
            lock (broadcast) broadcast.Clear();
            var times = new List<float>(); var last = b.Shots; var hp = rival.HealthPercentage; var minHp = hp;
            for (var t = 0f; t < 5f; t += 0.05f)
            {
                OnZone(() => { Drain(); Place(rival, p); rival.IsActive = true; b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                minHp = MathF.Min(minHp, rival.HealthPercentage);
                if (b.Shots > last) { times.Add(t); last = b.Shots; }
            }
            Root(me, false);
            int holdsOn; lock (broadcast) holdsOn = broadcast.Count(e => e is ZoneEventToolHold { Active: true } h && h.UnitId == me.Id);
            var gaps = times.Zip(times.Skip(1), (x, y) => y - x).ToList();
            Console.WriteLine($"trondson lamps: {times.Count} throws in 5 s, gaps {string.Join(" ", gaps.Select(g => g.ToString("0.00")))}, holds {holdsOn}, " +
                              $"hits {b.Hits}, mode {b.LastMode}");
            Check(times.Count >= 3 && gaps.Count > 0 && gaps.Min() >= 0.75f && holdsOn >= times.Count && b.Hits >= 3,
                $"Trondson throws a lamp every 0.8 s or more, others see each hold, and the lamps land (closest {(gaps.Count > 0 ? gaps.Min() : 0f):0.00} s)");
            // A far throw is held for speed, as a player charges it: at 20 m the lamp needs more than its 15 m/s minimum.
            var hold = typeof(ServerBot).GetMethod("ThrowHold", BindingFlags.NonPublic | BindingFlags.Static)!;
            var lamp = (ToolBulletProjectile)((ToolThrow)me.Gears.First(g => g.Card.Id == "gear_trondson_kobold_lamps").GetTool(0)!.Tool!).Bullet!;
            var eye0 = new Vector3(0f, 1.6f, 0f);
            var (h20, s20) = ((float, float))hold.Invoke(null, [lamp, eye0, new Vector3(0f, 1f, 20f), 18f])!;
            var (h8, s8) = ((float, float))hold.Invoke(null, [lamp, eye0, new Vector3(0f, 1f, 8f), 18f])!;
            var reach20 = s20 * s20 / 18f;
            Console.WriteLine($"lamp hold: 20 m -> {h20:0.00} s at {s20:0.0} m/s (flat reach {reach20:0.0} m); 8 m -> {h8:0.00} s at {s8:0.0} m/s");
            Check(h20 > 0f && h20 <= 0.5f && reach20 >= 20f && h8 == 0f && s8 == lamp.MinSpeed,
                $"a lamp at 20 m is held {h20:0.00} s for {s20:0.0} m/s; one at 8 m goes at once at {s8:0.0} m/s");
        }

        // C. Kreepy: the gloves at any range while the clip lasts; with the clip out, the punch on an enemy in its
        //    reach, never a walk-in; out of reach, a reload and the gloves again.
        {
            var (b, me) = Hero("unit_hero_kreepy");
            var close = at + new Vector3(0f, 0f, 2f);
            Stage((me, at), (rival, close));
            Root(me, true);
            var trace = new List<string>(); int primaryShots = 0, punches = 0, reloadsClose; var lastShots = b.Shots; var lastLabel = "";
            for (var t = 0f; t < 4f; t += 0.05f)
            {
                OnZone(() => { Hold(rival, close); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                var label = b.LastMode.Contains("extendo_gloves#alt") ? "alt" : b.LastMode.Contains("extendo_gloves#primary") ? "primary" : b.LastMode.Split(' ')[0];
                if (b.Shots > lastShots) { if (label == "alt") punches++; else if (label == "primary") primaryShots++; lastShots = b.Shots; }
                if (label != lastLabel) { trace.Add($"{t:0.00}:{label}"); lastLabel = label; }
            }
            reloadsClose = b.Reloads;
            Console.WriteLine($"kreepy close: {primaryShots} glove shots, {punches} punches, reloads {reloadsClose}; {string.Join(" ", trace)}");
            Check(primaryShots >= 5 && punches >= 2 && reloadsClose == 0 && trace.First(s => s.EndsWith("primary") || s.EndsWith("alt")).EndsWith("primary"),
                $"up close Kreepy fires his gloves first, then punches once the clip is out, without reloading ({primaryShots} shots, {punches} punches)");
            Root(me, false);
            var away = at + new Vector3(0f, 0f, 5f);
            OnZone(() => { Place(me, at + new Vector3(0f, 0f, -3f)); return true; });   // 8 m apart: out of punching reach
            var seenModes = new HashSet<string>(); var shotsBefore = b.Shots; var reloadedAt = -1f; var shotAfterReload = false;
            for (var t = 0f; t < 4f; t += 0.05f)
            {
                OnZone(() => { Hold(rival, away); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                seenModes.Add(b.LastMode.Split(' ')[0]);
                if (reloadedAt < 0f && b.Reloads > reloadsClose) reloadedAt = t;
                if (reloadedAt >= 0f && b.Shots > shotsBefore && b.LastMode.Contains("extendo_gloves#primary")) shotAfterReload = true;
            }
            Console.WriteLine($"kreepy away: reloaded at {reloadedAt:0.00} s, glove shot after {shotAfterReload}, modes {string.Join(",", seenModes)}");
            Check(reloadedAt >= 0f && shotAfterReload && !seenModes.Contains("close-in"),
                $"out of punching reach he reloads and fires the gloves again, never walking in to punch ({string.Join(",", seenModes)})");
        }

        // D. Hero blocks where they do their job (BotBuilder.Plan with each hero's AddBot loadout).
        {
            phaseObj.PhaseType = ZonePhaseType.Build;
            var expected = new Dictionary<BotBuilder.Role, int> { [BotBuilder.Role.Defence] = 2, [BotBuilder.Role.Trap] = 1, [BotBuilder.Role.Support] = 1,
                [BotBuilder.Role.Portal] = 1, [BotBuilder.Role.Artillery] = 1, [BotBuilder.Role.Bomb] = 0, [BotBuilder.Role.Drill] = 0 };
            foreach (var heroId in new[] { "unit_hero_engineer", "unit_hero_magnus", "unit_hero_boxer", "unit_hero_kira", "unit_hero_sarge_stone", "unit_hero_cogwheel",
                         "unit_hero_trondson", "unit_hero_kreepy", "unit_hero_doc_eliza", "unit_hero_roly", "unit_hero_hunter", "unit_hero_ninja" })
            {
                var (b, me) = Loadout(heroId);
                Stage((me, spawn1));
                var special = ((UnitDataPlayer)Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key(heroId))!.Data!).SpecialDevices![0];
                var slot = me.Devices.First(kv => kv.Value.DeviceKey == special).Key;
                var role = BotBuilder.SlotRole(me, slot);
                OnZone(() => { b.Builder.Plan(botZone, me, new BotGrid(mb, TeamType.Team1).WithCubes(botZone.Obstacles()).WithBarriers(botZone.Barriers()), me.PlayerId!.Value); return true; });
                var tasks = b.Builder.Tasks.Where(t => t.Slot == slot).ToList();
                var wall = b.Builder.Tasks.Where(t => t.Kind == BotBuilder.Kind.Wall).ToList();
                var spread = tasks.Count == 2 ? Vector2.Distance(new Vector2(tasks[0].X, tasks[0].Z), new Vector2(tasks[1].X, tasks[1].Z)) : 0f;
                var trapsInFront = role != BotBuilder.Role.Trap || wall.Count == 0 || tasks.All(t =>
                {
                    var toward = Vector3.Normalize(botZone.ExposedObjectives(TeamType.Team2).First().Transform.Position - front1.Transform.Position);
                    var wallMid = new Vector3((float)wall.Average(w => w.X), 0f, (float)wall.Average(w => w.Z));
                    return Vector3.Dot(new Vector3(t.X, 0f, t.Z) - wallMid, new Vector3(toward.X, 0f, toward.Z)) > 0f;
                });
                Console.WriteLine($"{heroId}: {Databases.Catalogue.GetCard(special)?.Id} is {role}, {tasks.Count} planned{(spread > 0f ? $" {spread:0.0} m apart" : "")}");
                Check(tasks.Count == expected[role] && (role != BotBuilder.Role.Defence || spread >= 6f) && trapsInFront,
                    $"{heroId} plans its hero block as {role}: {tasks.Count} (want {expected[role]})");
            }
            var (sb, sme) = Loadout("unit_hero_sarge_stone");
            var (bslot, bradius) = BotBuilder.BreachBomb(sme);
            Check(bslot > 0 && MathF.Abs(bradius - 3f) < 0.01f, $"Sarge's C4 is his wall breaker (slot {bslot}, radius {bradius})");
            var (gb, gme) = Loadout("unit_hero_kira");
            Check(BotBuilder.BreachBomb(gme).Slot == 0, "the 12 s match bomb is not a wall breaker");
        }

        // E. The build barrier: Kira builds on her side of it during the build phase (her first portal at home), never
        //    crossing it; once it drops she places the second portal in the middle of the map.
        {
            phaseObj.PhaseType = ZonePhaseType.Build;
            var bars = OnZone(() => botZone.Barriers().ToList());
            var (b, me) = Loadout("unit_hero_kira");
            var log = new List<string>(); b.Builder.OnEvent = e => log.Add(e); b.OnEvent = e => log.Add("bot: " + e);
            Stage((me, spawn1));
            var wallX = bars.Count > 0 ? bars.Min() : 0f;
            var maxX = 0f;
            bool IsPortal(Unit u) => u.UnitCard?.Data is UnitDataPortal;
            for (var t = 0f; t < 90f && !b.Builder.Done; t += 0.05f)
            {
                OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
                maxX = MathF.Max(maxX, me.Transform.Position.X);
            }
            var plan = log.FirstOrDefault(l => l.StartsWith("plan")) ?? "";
            var portals = OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).Where(IsPortal).ToList());
            Console.WriteLine($"kira build: barriers [{string.Join(", ", bars)}], {plan}; furthest x {maxX:0.0}; portals {portals.Count}; {b.Builder.Summary()}");
            Check(bars.Count == 2 && maxX < wallX && b.Builder.Tasks.All(t => t.X < wallX) && portals.Count == 1,
                $"in the build phase she stays and builds on her side of the barrier at x {wallX} (furthest {maxX:0.0}) and places one portal at home");
            phaseObj.PhaseType = ZonePhaseType.Assault;
            for (var t = 0f; t < 60f && portals.Count < 2; t += 0.05f)
            {
                OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
                if (b.ForwardPlans > 0 && (int)(t * 20) % 20 == 0) portals = OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).Where(IsPortal).ToList());
            }
            portals = OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).Where(IsPortal).ToList());
            foreach (var l in log.Where(l => l.Contains("forward"))) Console.WriteLine("  " + l);
            var apart = portals.Count == 2 ? Vector3.Distance(portals[0].Transform.Position, portals[1].Transform.Position) : 0f;
            Console.WriteLine($"kira forward: plans {b.ForwardPlans}, portals {portals.Count} {apart:0.0} m apart, at {string.Join(" ", portals.Select(p => p.Transform.Position))}");
            Check(portals.Count == 2 && apart > 15f && portals.Max(p => p.Transform.Position.X) > wallX,
                $"after the barrier drops her second portal goes to the middle, beyond where the barrier stood ({apart:0.0} m from the first)");
        }

        // G. Cogwheel (2026-12-08 owner): his mortars stand before the match starts, up to BotBuilder.MortarTarget, the
        //    first improvement he makes; his volley is never aimed inside his own base; mid-match, with every mortar of
        //    his destroyed, he builds new ones.
        {
            phaseObj.PhaseType = ZonePhaseType.Build;
            var (b, me) = Loadout("unit_hero_cogwheel");
            var cogKeep = OnZone(() => botZone.TeamDevices(TeamType.Team1).Select(u => u.Id).ToHashSet());
            var log = new List<string>(); b.Builder.OnEvent = e => log.Add(e); b.OnEvent = e => log.Add("bot: " + e);
            Stage((me, spawn1));
            bool IsMortar(Unit u) => !u.IsDead && u.UnitCard?.Data is UnitDataMortar;
            var still = 0f;
            var cogHp = me.HealthPercentage; var cogDied = false; var cogLast = me.Transform.Position; var cogMode = "";
            for (var t = 0f; t < 600f && still < 3f; t += 0.05f)
            {
                OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
                still = b.Builder.Done ? still + 0.05f : 0f;
                if (me.IsDead && !cogDied) { cogDied = true; Console.WriteLine($"  cogwheel died in the build phase at {t:0.0} s at {cogLast} (mode {cogMode}, hp {me.HealthPercentage:0.00}), last log [{string.Join(" | ", log.TakeLast(3))}]"); }
                if (!me.IsDead) { cogLast = me.Transform.Position; cogMode = b.LastMode; }
                if (me.HealthPercentage < cogHp - 0.001f)
                    Console.WriteLine($"  cogwheel hp {cogHp:0.00} -> {me.HealthPercentage:0.00} at {t:0.0} s at {me.Transform.Position}, mode {b.LastMode}, effects [{string.Join(",", me.ActiveEffects.Select(e => Databases.Catalogue.GetCard<CardEffect>(e.Key)?.Id))}], buffs dot {me.IsBuff(BuffType.Disabled)}");
                cogHp = me.HealthPercentage;
            }
            var mortars = OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).Where(IsMortar).ToList());
            foreach (var l in log.Where(l => l.StartsWith("improve") || l.Contains("mortar"))) Console.WriteLine("  " + l);
            Console.WriteLine($"cogwheel build: mortars {mortars.Count}, jobs [{string.Join(", ", b.Builder.JobsPlanned)}], {b.Builder.Summary()}");
            Check(mortars.Count == BotBuilder.MortarTarget && b.Builder.JobsPlanned.FirstOrDefault() == BotBuilder.Job.Mortars,
                $"Cogwheel has {mortars.Count} of {BotBuilder.MortarTarget} mortars up before the match, his first improvement");

            var near = typeof(ServerBot).GetMethod("NearOwnBase", Any)!;
            bool Inside(Vector3 point) => OnZone(() => (bool)near.Invoke(b, [botZone, point, 15f])!);
            var enemyCube = BotBuilder.FootprintCentre(botZone.ExposedObjectives(TeamType.Team2).First());
            var rule = BotProfiles.For("ability_cogwheel_volley_throw", 0).FirstOrDefault();
            Check(rule?.AvoidOwnBase >= 10f && Inside(BotBuilder.FootprintCentre(front1)) && Inside(mortars[0].Transform.Position + Vector3.UnitX) && !Inside(enemyCube),
                $"his volley rule avoids his own base ({rule?.AvoidOwnBase} m): his cube and beside his mortar are inside it, the enemy cube is not");

            Console.WriteLine($"  before rebuild: hp {me.HealthPercentage:0.00} dead {me.IsDead} at {me.Transform.Position}, mode {b.LastMode}");
            phaseObj.PhaseType = ZonePhaseType.Assault;
            OnZone(() => { foreach (var m in mortars) m.Killed(new ImpactData()); return true; });
            var diedAt = -1f; var lastAlive = me.Transform.Position; var lastMode = "";
            typeof(ServerBot).GetField("_nextForwardCheck", Any)!.SetValue(b, 0f);
            var rebuilt = 0;
            // The kills land on the zone queue a moment later: wait for a forward plan and a mortar standing again.
            for (var t = 0f; t < 60f && (rebuilt == 0 || b.ForwardPlans == 0); t += 0.05f)
            {
                OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
                if ((int)(t * 20) % 20 == 0) rebuilt = OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).Count(IsMortar));
                if (me.IsDead && diedAt < 0f) { diedAt = t; Console.WriteLine($"  cogwheel died at {t:0.00} s at {lastAlive} (mode {lastMode}), damagers [{string.Join(",", me.RecentDamagers.Keys.Select(u => u.UnitCard?.Id))}]"); }
                if (!me.IsDead) { lastAlive = me.Transform.Position; lastMode = b.LastMode; }
            }
            rebuilt = OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).Count(IsMortar));
            foreach (var l in log.Where(l => l.Contains("forward"))) Console.WriteLine("  " + l);
            Console.WriteLine($"  rebuild debug: hp {me.HealthPercentage:0.00}, damagers [{string.Join(",", me.RecentDamagers.Keys.Select(u => $"{u.UnitCard?.Id}/{u.Team}/{u.OwnerPlayerId}"))}], mode {b.LastMode}, phase {botZone.Phase}, combat {botZone.CombatAllowed}, maintaining {typeof(ServerBot).GetField("_maintaining", Any)!.GetValue(b)}, " +
                              $"barriers {OnZone(() => ((BotGrid)typeof(ServerBot).GetMethod("MakeGrid", Any)!.Invoke(b, [botZone])!).HasBarriers)}, log tail: {string.Join(" | ", log.TakeLast(4))}");
            Check(rebuilt >= 1 && b.ForwardPlans >= 1, $"mid-match with no mortar left he builds a new one ({rebuilt}, forward plans {b.ForwardPlans})");
            UndoBuilds(log, 0, cogKeep, TeamType.Team1);
        }

        // H. The zone aims and fires turrets, tikis, Tesla coils and mortars without a client controlling them.
        {
            phaseObj.PhaseType = ZonePhaseType.Assault;
            int Counter(string name) => (int)typeof(GameZone).GetField(name, Any)!.GetValue(zone)!;
            (ServerBot Bot, Unit Unit) BotHero(string heroId)
            {
                var id = GameZone.FirstBotPlayerId + 900 + nextId++; var key = Catalogue.Key(heroId);
                players[id] = new PlayerLobbyState { PlayerId = id, Team = TeamType.Team1, Hero = key, Nickname = heroId, Devices = [], DeviceLevels = [], Perks = [] };
                dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };
                var u = OnZone(() => (Unit)Call("CreatePlayerUnit", id, new ServiceZone(new NullSender()))!);
                botsField.Clear();
                var b = new ServerBot(id, key, TeamType.Team1, "[BOT] " + heroId, 500 + (int)nextId);
                typeof(ServerBot).GetField("_nextStationCheck", Any)!.SetValue(b, 1e9f);
                botsField[id] = b;
                return (b, u);
            }
            void Remove(Unit d) => OnZone(() => { d.IsDead = true; Call("RemoveUnitFromOctree", d.Id); return true; });
            float Fire(Unit device, Unit victim, Vector3 victimAt, float seconds, Action? each = null, int sleepMs = 5)
            {
                Revive(victim); Place(victim, victimAt);
                OnZone(() => { Call("RemoveUnitFromOctree", victim.Id); Call("AddUnitToOctree", victim, victim.Transform); return true; });
                var hp0 = victim.HealthPercentage;
                for (var t = 0f; t < seconds && !victim.IsDead; t += 0.05f)
                {
                    OnZone(() => { Place(victim, victimAt); each?.Invoke(); Call("StepBotDeviceWeapons", 0.05f); return true; });
                    Thread.Sleep(sleepMs);
                }
                return hp0 - (victim.IsDead ? 0f : victim.HealthPercentage);
            }
            foreach (var deviceId in new[] { "unit_device_engineer_turret", "unit_device_hunter_tiki" })
            {
                var (_, owner) = BotHero("unit_hero_engineer");
                Stage((owner, at + new Vector3(-4f, 0f, -4f)));
                // Built devices stand at their cell's centre (the build places them at blockLoc + 0.5); `at` is floor level.
                var device = Device(deviceId, owner, at + Vector3.UnitY * 0.5f);
                var shots0 = Counter("BotDeviceShots");
                // In range and ahead of it (a tiki reaches 5 m within a 30 degree arc of the way it faces).
                var td = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key(deviceId))!.Data as UnitDataTurret;
                var range = td?.AttackRange ?? 5f;
                var away = MathF.Min(7f, range - 1f);
                var lost = Fire(device, rival, at + new Vector3(0f, 0f, away), 5f);
                var shots = Counter("BotDeviceShots") - shots0;
                Console.WriteLine($"{deviceId}: target {device.TurretTargetId}, shots {shots}, rival lost {lost:0.00} of its health, dead {rival.IsDead}");
                Check(shots > 0 && lost > 0f, $"a bot's {deviceId} fires at an enemy hero {away:0} m ahead and hurts it ({shots} shots, -{lost:0.00})");
                if (td is { AzimuthAngle: < 360f })
                {
                    var behind = Counter("BotDeviceShots");
                    Fire(device, rival, at + new Vector3(0f, 0f, -away), 2f);
                    Check(Counter("BotDeviceShots") == behind, $"a bot's {deviceId} ignores an enemy behind its {td.AzimuthAngle:0} degree arc");
                }
                Remove(device);
            }
            {
                var ownerId = 12000u + nextId++;
                var hero = Catalogue.Key("unit_hero_engineer");
                players[ownerId] = new PlayerLobbyState { PlayerId = ownerId, Team = TeamType.Team1, Hero = hero, Nickname = "human engineer", Devices = [], DeviceLevels = [], Perks = [] };
                dbPlayers[ownerId] = new PlayerData { PlayerId = ownerId, Role = PlayerRole.User };
                var owner = OnZone(() => (Unit)Call("CreatePlayerUnit", ownerId, new ServiceZone(new NullSender()))!);
                Stage((owner, at + new Vector3(-4f, 0f, -4f)));
                var device = Device("unit_device_engineer_turret", owner, at);
                var targetBefore = device.TurretTargetId;
                OnZone(() => { Call("ReceivedTurretTarget", ownerId, device.Id, rival.Id); return true; });
                Check(device.TurretTargetId == targetBefore, "a human-owned turret ignores the old owner targeting packet");
                var shotsBefore = Counter("BotDeviceShots");
                var lost = Fire(device, rival, at + new Vector3(0f, 0f, 7f), 3f);
                Check(Counter("BotDeviceShots") > shotsBefore && lost > 0, "the zone drives an unattended human-owned turret");
                Remove(device);
            }
            {
                var (_, owner) = BotHero("unit_hero_magnus");
                Stage((owner, at + new Vector3(-4f, 0f, -4f)));
                var coil = Device("unit_device_magnus_tesla_coil", owner, at);
                OnZone(() => { coil.UpdateData(new UnitUpdate { TeslaCharge = TeslaChargeType.SelfCharge }); return true; });
                var reports0 = Counter("BotTeslaReports");
                var lost = Fire(coil, rival, at + new Vector3(0f, 0f, 4f), 3f);
                Console.WriteLine($"tesla coil: reports {Counter("BotTeslaReports") - reports0}, rival lost {lost:0.00}");
                Check(Counter("BotTeslaReports") > reports0 && lost > 0f, $"a bot's charged tesla coil zaps an enemy hero 4 m away (-{lost:0.00})");
                Remove(coil);
            }
            {
                var (b, me) = BotHero("unit_hero_cogwheel");
                var p = at + new Vector3(0f, 0f, 8f);   // where the plain volley check above casts
                Stage((me, at));
                var mortar = Device("unit_device_cogwheel_mortar", me, at + new Vector3(-2f, 0f, -2f));
                me.AbilityCharges = 1;
                var shells0 = Counter("BotMortarShells");
                var lost = Fire(mortar, rival, p, 6f, () => b.Tick(botZone, 0.05f), 40);   // the zone delays each mortar in real time
                Console.WriteLine($"cogwheel volley from a bot's mortar: casts {b.AbilityCasts}, shells {Counter("BotMortarShells") - shells0}, rival lost {lost:0.00}");
                var nearOwn = typeof(ServerBot).GetMethod("NearOwnBase", Any)!;
                Console.WriteLine($"  volley debug: mode {b.LastMode}, charges {me.AbilityCharges}, not ready {b.AbilityNotReady}, refused {b.AbilityRefused}, rival dead {rival.IsDead}, rival near own base {OnZone(() => (bool)nearOwn.Invoke(b, [botZone, p, 15f])!)}, " +
                                  $"own cubes {string.Join(" ", OnZone(() => botZone.Objectives().Where(o => o.Team == me.Team).Select(o => Vector3.Distance(BotBuilder.FootprintCentre(o), p).ToString("0")).ToList()))}");
                Check(b.AbilityCasts > 0 && Counter("BotMortarShells") > shells0, $"a bot Cogwheel's volley fires his mortar's shell ({Counter("BotMortarShells") - shells0} shells)");
                Remove(mortar);
            }
        }

        // I. Enemy bombs (2026-12-08 owner): with the fuse nearly out the bot leaves the blast; with time on the fuse it
        //    digs the bomb. And a dead bot respawns at its team's spawn nearest its front cube (a respawn point built
        //    there) instead of always at the base.
        {
            phaseObj.PhaseType = ZonePhaseType.Assault;
            // A bomb that goes off breaks the ground around it; the map is put back afterwards for the later sections.
            var mapData = (byte[])typeof(MapBinary).GetField("_data", Any)!.GetValue(mb)!;
            var stabilityData = (byte[])typeof(MapBinary).GetField("_stabilityData", Any)!.GetValue(mb)!;
            var mapBefore = OnZone(() => ((byte[])mapData.Clone(), (byte[])stabilityData.Clone()));
            void Fuse(Unit bomb, float seconds) => OnZone(() =>
            {
                bomb.UpdateData(new UnitUpdate { BombTimeoutEnd = (ulong)DateTimeOffset.Now.AddSeconds(seconds).ToUnixTimeMilliseconds() });
                return true;
            });
            {
                var (b, me) = Hero("unit_hero_sarge_stone");
                Stage((me, at + new Vector3(1.5f, 0f, 0f)), (rival, far));
                var bomb = Device("unit_device_generic_bomb", rival, at);
                Fuse(bomb, 1.5f);
                var radius = BotBuilder.SplashOf(bomb.BombUnitData?.TriggerEffect)?.Radius ?? 0f;
                for (var t = 0f; t < 2.5f; t += 0.05f) { OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); }
                var away = Vector2.Distance(new Vector2(me.Transform.Position.X, me.Transform.Position.Z), new Vector2(at.X, at.Z));
                Console.WriteLine($"bomb about to blow: escapes {b.BombEscapes}, {away:0.0} m from it (blast {radius:0.0} m), mode {b.LastMode}");
                Check(b.BombEscapes > 0 && away > radius, $"with the fuse nearly out the bot leaves the blast ({away:0.0} m from the bomb, blast {radius:0.0} m)");
                OnZone(() => { bomb.IsDead = true; Call("RemoveUnitFromOctree", bomb.Id); return true; });

                var safeBomb = Device("unit_device_generic_bomb", rival, at + new Vector3(0f, 0f, 6f));
                Fuse(safeBomb, 30f);
                Stage((me, at), (rival, far));
                var digs0 = b.DeviceDigs; var escapes0 = b.BombEscapes;
                for (var t = 0f; t < 10f && !safeBomb.IsDead; t += 0.05f) { OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); }
                Console.WriteLine($"bomb with a safe fuse: digs {b.DeviceDigs - digs0}, dead {safeBomb.IsDead}, escapes {b.BombEscapes - escapes0}, mode {b.LastMode}");
                Check(b.DeviceDigs > digs0 && b.BombEscapes == escapes0, $"with time on the fuse the bot digs the bomb ({b.DeviceDigs - digs0} dig hits) instead of fleeing");
                OnZone(() => { safeBomb.IsDead = true; Call("RemoveUnitFromOctree", safeBomb.Id); return true; });
            }
            {
                var (_, owner) = Hero("unit_hero_sarge_stone");
                var cube = BotBuilder.FootprintCentre(front1);
                var spawnAt = OnZone(() => new BotGrid(mb, TeamType.Team1).SurfaceAt(cube + new Vector3(-6f, 6f, 0f), 0f, 12)) is { } sy
                    ? new Vector3(MathF.Floor(cube.X - 6f) + 0.5f, sy, MathF.Floor(cube.Z) + 0.5f) : cube + new Vector3(-6f, 0f, 0f);
                var respawn = Device("unit_device_generic_respawn_point", owner, spawnAt);
                var chosen = OnZone(() => (uint?)typeof(GameZone).GetMethod("BotSpawnFor", Any)!.Invoke(zone, [TeamType.Team1]));
                Console.WriteLine($"bot spawn: respawn point {respawn.SpawnId} at {spawnAt}, chosen {chosen}");
                Check(respawn.SpawnId != null && chosen == respawn.SpawnId, $"a dead bot respawns at the respawn point built by its front cube ({chosen})");
                OnZone(() => { respawn.IsDead = true; Call("RemoveUnitFromOctree", respawn.Id); return true; });
            }
            // A team ping sends the nearest bot of the pinger's team there (no enemy about), and it stops on arrival.
            {
                var (b, me) = Hero("unit_hero_engineer");
                Stage((me, at));
                var rivalWasDead = rival.IsDead;
                OnZone(() => { rival.IsDead = true; return true; });
                var g = new BotGrid(mb, TeamType.Team1);
                var pingAt = at;
                foreach (var off in new[] { new Vector3(10f, 0f, 0f), new Vector3(-10f, 0f, 0f), new Vector3(0f, 0f, 10f), new Vector3(0f, 0f, -10f), new Vector3(8f, 0f, 6f) })
                    if (OnZone(() => g.SurfaceAt(at + off + Vector3.UnitY * 4f, 0f, 10)) is { } sy)
                    { pingAt = new Vector3(MathF.Floor(at.X + off.X) + 0.5f, sy, MathF.Floor(at.Z + off.Z) + 0.5f); break; }
                var heard = OnZone(() => zone.HearTeamPing(GameZone.FirstBotPlayerId + 5000, TeamType.Team1, pingAt));
                var start = Vector3.Distance(me.Transform.Position, pingAt);
                for (var t = 0f; t < 15f && b.PingsReached == 0; t += 0.05f) { OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
                var end = Vector3.Distance(me.Transform.Position, pingAt);
                Console.WriteLine($"ping: heard {heard}, {start:0.0} -> {end:0.0} m, reached {b.PingsReached}, goal {b.PingGoal}, mode {b.LastMode}");
                Check(heard == 1 && b.PingsHeard == 1 && b.PingsReached == 1 && end <= ServerBot.PingArrive + 0.5f && b.PingGoal == null,
                    $"a bot goes to a team ping ({start:0.0} -> {end:0.0} m) and drops it on arrival");
                // A goal no route reaches (a ping in mid-air) is not searched for again every half second: each failed
                // search runs its whole budget (2026-12-08: ~300 ms each on the live VPS, the zone lagged).
                var plans0 = b.Plans; var backoffs0 = b.RouteBackoffs;
                var sw = System.Diagnostics.Stopwatch.StartNew();
                OnZone(() => { b.HearPing(at + new Vector3(0f, 30f, 0f)); return true; });
                for (var t = 0f; t < 6f; t += 0.05f) { OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1); }
                var plans = b.Plans - plans0;
                Console.WriteLine($"unreachable ping: {plans} route searches in 6 s, {b.RouteBackoffs - backoffs0} backoffs, {sw.ElapsedMilliseconds} ms wall, mode {b.LastMode}");
                Check(plans <= 4 && b.RouteBackoffs > backoffs0, $"an unreachable goal is searched {plans} times in 6 s (every 0.5 s would be 12)");
                OnZone(() => { rival.IsDead = rivalWasDead; return true; });
            }
            // A metal fence is passable on its card but a wall on the client: the bot grid neither walks into it nor
            // treats it as open, and stands on a platform.
            {
                ushort IdOf(string key) => Databases.Catalogue.GetCard<CardBlock>(Catalogue.Key(key))!.BlockId;
                var g = new BotGrid(mb, TeamType.Team1);
                var cell = Enumerable.Range(0, mb.SizeY - 2).Select(y => (X: (int)at.X, Y: y, Z: (int)at.Z)).First(c => mb[c.X, c.Y, c.Z].IsAir && !mb[c.X, c.Y - 1, c.Z].IsAir);
                var results = new List<string>();
                foreach (var key in new[] { "block_fence_metal", "block_platform", "block_railing" })
                {
                    var id = IdOf(key);
                    var (open, floor) = OnZone(() =>
                    {
                        var blk = mb[cell.X, cell.Y, cell.Z];
                        blk.Id = id;
                        var r = (g.Clear(cell.X, cell.Y, cell.Z), g.Supports(cell.X, cell.Y, cell.Z));
                        blk.Id = 0;
                        return r;
                    });
                    results.Add($"{key} open {open} floor {floor}");
                    Check(!open && floor, $"bots treat {key} as a wall and a floor, not an open cell (open {open}, floor {floor})");
                }
                Console.WriteLine("prefab blocks: " + string.Join("; ", results));
            }
            OnZone(() => { mapBefore.Item1.CopyTo(mapData, 0); mapBefore.Item2.CopyTo(stabilityData, 0); return true; });
        }

        // F. Vander zaps his team's tesla coil to charge it when no enemy is around.
        {
            phaseObj.PhaseType = ZonePhaseType.Assault;
            var (b, me) = Hero("unit_hero_magnus");
            Stage((me, at));
            var coil = Device("unit_device_magnus_tesla_coil", me, at + new Vector3(0f, 0f, 6f));
            var before = coil.TeslaCharge;
            for (var t = 0f; t < 5f && coil.TeslaCharge != TeslaChargeType.FullSelfCharge; t += 0.05f) { OnZone(() => { b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); }
            Console.WriteLine($"vander coil: {before} -> {coil.TeslaCharge}, charge shots {b.ChargeShots}, mode {b.LastMode}");
            Check(before != TeslaChargeType.FullSelfCharge && coil.TeslaCharge == TeslaChargeType.FullSelfCharge && b.ChargeShots > 0,
                $"Vander charges his tesla coil with his zaps ({before} -> {coil.TeslaCharge})");
        }

        // G. Sarge breaches an enemy wall with C4: the enemy sits inside a 3-high ring of enemy bricks; Sarge plants a C4
        //    at its foot, backs off past the blast, and after the bang goes through the gap.
        {
            phaseObj.PhaseType = ZonePhaseType.Assault;
            var (b, me) = Loadout("unit_hero_sarge_stone");
            var log = new List<string>(); b.OnEvent = e => log.Add(e);
            // The cleared patch, written straight into the map (earlier sections dug holes in its floor and left devices
            // on it): a stone floor, a 3-high brick ring around the enemy, and nothing else standing there.
            var ringAt = (clean.X, clean.Y, clean.Z + 3);
            OnZone(() =>
            {
                foreach (var u in botZone.Obstacles().Concat(botZone.TeamDevices(TeamType.Team1)).Concat(botZone.TeamDevices(TeamType.Team2)).ToList())
                    if (u.PlayerId == null && !ServerBot.IsObjective(u) &&
                        MathF.Abs(u.Transform.Position.X - ringAt.X) < 6f && MathF.Abs(u.Transform.Position.Z - ringAt.Item3) < 10f) u.Killed(new ImpactData());
                ushort Id(string k) => (ushort)Databases.Catalogue.GetCard<CardBlock>(Catalogue.Key(k))!.BlockId;
                for (var dx = -3; dx <= 3; dx++) for (var dz = -8; dz <= 3; dz++)
                {
                    var f = mb[ringAt.X + dx, ringAt.Y - 1, ringAt.Item3 + dz];
                    if (f.IsAir || f.VData != 0) { f.Id = Id("block_stone"); f.VData = 0; f.Damage = 0; }
                    for (var h = 0; h < 4; h++) { var c = mb[ringAt.X + dx, ringAt.Y + h, ringAt.Item3 + dz]; c.Id = 0; c.VData = 0; c.Damage = 0; }
                }
                for (var dx = -2; dx <= 2; dx++) for (var dz = -2; dz <= 2; dz++)
                    if (Math.Max(Math.Abs(dx), Math.Abs(dz)) == 2)
                        for (var h = 0; h < 3; h++) { var c = mb[ringAt.X + dx, ringAt.Y + h, ringAt.Item3 + dz]; c.Id = Id("block_brick"); c.VData = 0; c.Damage = 0; }
                return true;
            });
            var inner = new Vector3(ringAt.X + 0.5f, ringAt.Y, ringAt.Item3 + 0.5f);
            // Heroes made by earlier checks stand there inactive (still in the octree, so placements count them): away.
            OnZone(() =>
            {
                foreach (var u in ((Dictionary<uint, Unit>)typeof(GameZone).GetField("_units", Any)!.GetValue(zone)!).Values.ToList())
                    if (u.PlayerId != null && u != me && u != rival)   // Stage moved them without re-indexing: by id, wherever they are
                    {
                        Call("RemoveUnitFromOctree", u.Id); Place(u, far); u.IsActive = false; Call("AddUnitToOctree", u, u.Transform);
                    }
                return true;
            });
            var ringBlocks = 0;
            for (var dx = -2; dx <= 2; dx++) for (var dz = -2; dz <= 2; dz++) for (var h = 0; h < 3; h++)
                if (!mb[ringAt.X + dx, ringAt.Y + h, ringAt.Item3 + dz].IsAir) ringBlocks++;
            for (var dx = -2; dx <= 2; dx++) for (var dz = -2; dz <= 2; dz++)
                if (Math.Max(Math.Abs(dx), Math.Abs(dz)) == 2 && mb[ringAt.X + dx, ringAt.Y, ringAt.Item3 + dz].IsAir)
                    Console.WriteLine($"  ring gap {ringAt.X + dx},{ringAt.Y},{ringAt.Item3 + dz}: below {mb[ringAt.X + dx, ringAt.Y - 1, ringAt.Item3 + dz].Card.Id} unit {botZone.UnitInCell(ringAt.X + dx, ringAt.Y, ringAt.Item3 + dz)}");
            Console.WriteLine($"sarge ring: {ringBlocks} blocks of 48; by layer " + string.Join("/", Enumerable.Range(0, 3).Select(h =>
                Enumerable.Range(-2, 5).Sum(dx => Enumerable.Range(-2, 5).Count(dz => !mb[ringAt.X + dx, ringAt.Y + h, ringAt.Item3 + dz].IsAir)))));
            var start = inner + new Vector3(0f, 0f, -5f);
            Stage((me, start), (rival, inner));
            bool bombAlive() => OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).Any(u => u.UnitCard?.Data is UnitDataBomb));
            var hp0 = me.HealthPercentage; var minBombDistance = float.MaxValue; Vector3? bombAt = null; var sawBomb = false;
            for (var t = 0f; t < 40f && !(b.BreachBombs > 0 && b.Hits > 0 && !bombAlive()); t += 0.05f)
            {
                OnZone(() => { Hold(rival, inner); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(1);
                var bomb = OnZone(() => botZone.OwnedUnits(me.PlayerId!.Value).FirstOrDefault(u => u.UnitCard?.Data is UnitDataBomb));
                if (bomb != null)
                {
                    // The fuse is wall-clock time, and the zone's update loop (not running here) sets it off: tick in real time.
                    sawBomb = true; bombAt = bomb.Transform.Position;
                    Thread.Sleep(48);
                    OnZone(() => { bomb.CleanUpExpired(); return true; });
                }
                if (bomb != null) minBombDistance = Vector3.Distance(me.Transform.Position, bomb.GetMidpoint());   // the last tick before the bang
            }
            var bombGone = OnZone(() => !botZone.OwnedUnits(me.PlayerId!.Value).Any(u => u.UnitCard?.Data is UnitDataBomb));
            foreach (var l in log.Where(l => l.Contains("breach") || l.Contains("route") || l.Contains("dug"))) Console.WriteLine("  " + l);
            Console.WriteLine($"sarge breach: breaches {b.Breaches}, bombs {b.BreachBombs} at {bombAt}, {minBombDistance:0.0} m from it at the bang, gone {bombGone}, " +
                              $"digs {b.Digs}, hits {b.Hits}, hp {hp0:0.00} -> {me.HealthPercentage:0.00}, now {me.Transform.Position} {b.LastMode}");
            Check(b.BreachBombs >= 1 && sawBomb && bombGone && minBombDistance > 3f && b.Hits > 0 && me.HealthPercentage >= hp0 - 0.01f,
                $"Sarge plants C4 on the enemy wall, waits clear of its 3 m blast, then gets at the enemy ({b.BreachBombs} C4, {minBombDistance:0.0} m away at the bang, {b.Hits} hits)");
        }

        // H. Juan (owner request 2026-12-05): the smoke bomb teleports him onto an enemy for the katana, or away when
        //    hurt; the triple shuriken at an enemy running away; one shuriken at a time at range. The zone does not move
        //    a hero for teleport_to (the client does), so the bot moves itself where the bomb lands.
        {
            phaseObj.PhaseType = ZonePhaseType.Assault;
            // G's brick ring off the patch.
            OnZone(() =>
            {
                var wipe = new DamageData(0, 0, 0, 0, 0, 1e6f, 0, 0, false, false, true, true);
                for (var dx = -4; dx <= 4; dx++) for (var dz = -5; dz <= 6; dz++) for (var h = 0; h < 4; h++)
                    if (!mb[ap.X + dx, ap.Y + h, ap.Z + dz].IsAir) mb.DamageBlock(new Vector3s(ap.X + dx, ap.Y + h, ap.Z + dz), wipe, null, true);
                return true;
            });
            var (b, me) = Hero("unit_hero_ninja");
            var log = new List<string>(); b.OnEvent = log.Add;
            var from = at + new Vector3(0f, 0f, -4f); var p = at + new Vector3(0f, 0f, 5f);
            Stage((me, from), (rival, p));
            var landedNear = float.MaxValue; var katanaHitsAfter = 0; var hitsAtLanding = -1;
            for (var t = 0f; t < 6f; t += 0.05f)
            {
                OnZone(() => { Hold(rival, p); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                if (b.TeleportLandings > 0 && hitsAtLanding < 0) { hitsAtLanding = b.Hits; landedNear = Vector3.Distance(b.LastTeleportLanding!.Value, p); }
                if (hitsAtLanding >= 0 && b.LastMode.Contains("katana_and_teleport#primary")) katanaHitsAfter = b.Hits - hitsAtLanding;
            }
            foreach (var l in log.Where(l => l.StartsWith("teleport"))) Console.WriteLine("  " + l);
            Console.WriteLine($"juan engage: casts {b.TeleportCasts}, landings {b.TeleportLandings} at {b.LastTeleportLanding}, {landedNear:0.0} m from the enemy, " +
                              $"katana hits after {katanaHitsAfter}, now {Vector3.Distance(me.Transform.Position, p):0.0} m {b.LastMode}");
            Check(b.TeleportCasts >= 1 && b.TeleportLandings >= 1 && landedNear <= 2.5f && katanaHitsAfter >= 1,
                $"9 m out, Juan's smoke bomb lands him beside the enemy ({landedNear:0.0} m) and the katana follows ({katanaHitsAfter} hits)");
        }
        {
            // Running away: three stars at once.
            var (b, me) = Hero("unit_hero_ninja");
            var p = at + new Vector3(0f, 0f, 5f);
            Stage((me, at + new Vector3(0f, 0f, -4f)), (rival, p));
            Root(me, true);
            void Run() { Revive(rival); rival.Transform = new ZoneTransform { Position = p, Rotation = new Vector3s(0, 0, 0), LocalVelocity = ZoneTransformHelper.ToVector3s(new Vector3(0f, 0f, 6f)) }; rival.IsActive = true; }
            for (var t = 0f; t < 5f && b.FleeingThrows == 0; t += 0.05f) { OnZone(() => { Run(); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); }
            Root(me, false);
            Console.WriteLine($"juan runner: triple throws {b.FleeingThrows}, smoke bombs {b.TeleportCasts}, mode {b.LastMode}");
            Check(b.FleeingThrows >= 1, $"at an enemy running away Juan throws the triple shuriken ({b.FleeingThrows})");
        }
        {
            // Standing still at range: single stars only; never the triple.
            var (b, me) = Hero("unit_hero_ninja");
            var p = at + new Vector3(0f, 0f, 5f);
            Stage((me, at + new Vector3(0f, 0f, -4f)), (rival, p));
            Root(me, true);
            void Drain() { foreach (var g in me.Gears) if (g.Card.Id?.StartsWith("gear_ninja_katana") == true && g.GetTool(1)?.GetAmmoData() is { } a) { a.Mag = 0; a.Pool = 0; } }
            int singles = 0; var last = b.Shots;
            for (var t = 0f; t < 4f; t += 0.05f)
            {
                OnZone(() => { Drain(); Hold(rival, p); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2);
                if (b.Shots > last) { if (b.LastMode.Contains("shuriken#primary")) singles++; last = b.Shots; }
            }
            Root(me, false);
            Console.WriteLine($"juan range: {singles} single stars, triple throws {b.FleeingThrows}, mode {b.LastMode}");
            Check(singles >= 2 && b.FleeingThrows == 0, $"with no smoke bomb left, at a still enemy 9 m out he throws single stars ({singles}), no triples");
        }
        {
            // Hurt with an enemy close and no nest to vanish to: the smoke bomb away from him. Devices the earlier
            // build sections left about (a smoke trap stood on the landing) are cleared first, quietly.
            OnZone(() =>
            {
                foreach (var u in botZone.TeamDevices(TeamType.Team1).Concat(botZone.TeamDevices(TeamType.Team2))
                             .Where(u => !u.IsDead && !botZone.Objectives().Contains(u) && Vector3.Distance(u.Transform.Position, at) < 15f).ToList())
                { u.IsDead = true; Call("RemoveUnitFromOctree", u.Id); }
                return true;
            });
            var (b, me) = Hero("unit_hero_ninja");
            var log = new List<string>(); b.OnEvent = log.Add;
            var p = at + new Vector3(0f, 0f, 3f);
            Stage((me, at), (rival, p));
            OnZone(() => { healthField2.SetValue(me, MaxHp(me) * 0.35f); return true; });
            var before = Vector3.Distance(me.Transform.Position, p);
            for (var t = 0f; t < 3f && b.TeleportLandings == 0; t += 0.05f) { OnZone(() => { Hold(rival, p); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); }
            foreach (var l in log.Where(l => l.StartsWith("teleport"))) Console.WriteLine("  " + l);
            var after = Vector3.Distance(me.Transform.Position, p);
            Console.WriteLine($"juan escape: escapes {b.EscapeTeleports}, landings {b.TeleportLandings}, {before:0.0} -> {after:0.0} m from the enemy, hp {me.HealthPercentage:0.00}");
            Check(b.EscapeTeleports >= 1 && b.TeleportLandings >= 1 && after >= before + 6f,
                $"at 35% health with an enemy 3 m away Juan smoke-bombs away ({before:0.0} -> {after:0.0} m)");
        }

        // I. Enemy devices (owner request 2026-12-05): a turret that reaches the bot is shot down; one beside it is
        //    torn down with the dig tool; a harmless device waits while an enemy hero is in the fight.
        {
            var hidden = at + new Vector3(0f, 0f, -30f);
            void Away() { Place(rival, hidden); rival.IsActive = false; }
            var (b, me) = Hero("unit_hero_sarge_stone");
            Stage((me, at + new Vector3(0f, 0f, -3f)), (rival, hidden));
            var turret = Device("unit_device_engineer_turret", rival, at + new Vector3(0f, 0f, 6f));
            OnZone(() => { Away(); return true; });
            var hp0 = turret.HealthPercentage;
            for (var t = 0f; t < 6f && !turret.IsDead; t += 0.05f) { OnZone(() => { Away(); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); }
            Console.WriteLine($"turret shoot: device hits {b.DeviceHits} (digs {b.DeviceDigs}), turret hp {hp0:0.00} -> {turret.HealthPercentage:0.00}, dead {turret.IsDead}, mode {b.LastMode}");
            Check(b.DeviceHits >= 3 && (turret.IsDead || turret.HealthPercentage < hp0), $"an enemy turret 9 m off is shot down ({b.DeviceHits} hits, {hp0:0.00} -> {turret.HealthPercentage:0.00} hp)");
            if (!turret.IsDead) OnZone(() => { healthField2.SetValue(turret, 0f); turret.IsDead = true; return true; });
        }
        {
            var hidden = at + new Vector3(0f, 0f, -30f);
            void Away() { Place(rival, hidden); rival.IsActive = false; }
            var (b, me) = Hero("unit_hero_ninja");
            Stage((me, at), (rival, hidden));
            var turret = Device("unit_device_engineer_turret", rival, at + new Vector3(0f, 0f, 2.5f));
            OnZone(() => { Away(); return true; });
            var hp0 = turret.HealthPercentage;
            var seen = new HashSet<string>();
            for (var t = 0f; t < 5f && b.DeviceDigs < 2; t += 0.05f) { OnZone(() => { Away(); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); seen.Add(b.LastMode.Split(' ').Last()); }
            Console.WriteLine($"turret dig: device hits {b.DeviceHits}, digs {b.DeviceDigs}, turret hp {hp0:0.00} -> {turret.HealthPercentage:0.00}, choices {string.Join(",", seen)}");
            Check(b.DeviceDigs >= 2 && turret.HealthPercentage < hp0, $"an enemy turret 2.5 m off is dug with the dig tool ({b.DeviceDigs} digs, {hp0:0.00} -> {turret.HealthPercentage:0.00} hp)");
            if (!turret.IsDead) OnZone(() => { healthField2.SetValue(turret, 0f); turret.IsDead = true; return true; });
        }
        {
            var (b, me) = Hero("unit_hero_sarge_stone");
            var p = at + new Vector3(0f, 0f, 5f);
            Stage((me, at + new Vector3(0f, 0f, -3f)), (rival, p));
            var nest = Device("unit_device_ninja_nest", rival, at + new Vector3(2f, 0f, 2f));
            for (var t = 0f; t < 3f; t += 0.05f) { OnZone(() => { Hold(rival, p); b.Tick(botZone, 0.05f); return true; }); Thread.Sleep(2); }
            var onHero = b.Hits - b.DeviceHits;
            Console.WriteLine($"hero over trap: hero hits {onHero}, device hits {b.DeviceHits}, nest alive {!nest.IsDead}");
            Check(onHero >= 3 && b.DeviceHits <= 1, $"with an enemy hero in the fight a harmless device waits ({onHero} hero hits, {b.DeviceHits} on the nest)");
            if (!nest.IsDead) OnZone(() => { healthField2.SetValue(nest, 0f); nest.IsDead = true; return true; });
        }
    }
}

Console.WriteLine(failures == 0 ? $"ALL {checks} CHECKS PASSED" : $"{failures} OF {checks} CHECKS FAILED");
Environment.Exit(failures == 0 ? 0 : 1);

static T Stub<T>(Dictionary<string, object?>? returns = null) where T : class
{
    var value = DispatchProxy.Create<T, StubProxy>();
    ((StubProxy)(object)value).Returns = returns ?? [];
    return value;
}

public class StubProxy : DispatchProxy
{
    public Dictionary<string, object?> Returns = [];
    public static Action<string, object?[]>? Seen;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method == null) return null;
        Seen?.Invoke(method.Name, args ?? []);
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