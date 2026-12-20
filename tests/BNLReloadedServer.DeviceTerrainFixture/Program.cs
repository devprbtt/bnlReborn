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
// Each case starts the enemy alive at full health, so one that hits cannot leave the next with nothing to lose.
void Refill(Unit u) { u.IsDead = false; typeof(Unit).GetField("_health", Any)!.SetValue(u, u.UnitMaxHealth(u.UnitCard!.Health!.Health!.MaxHealth)); }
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
    Place(enemy, enemyAt); Refill(enemy);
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
// A one-block wall hides a crouched avatar after the device already acquired it standing.
OnZone(() =>
{
    void Steps(int n) { for (int i = 0; i < n; i++) Call("StepBotDeviceWeapons", 0.05f); }
    int Shots() => (int)typeof(GameZone).GetField("BotDeviceShots", Any)!.GetValue(zone)!;
    Refill(enemy);
    SetBlock(ox + 8, oy, oz, stoneId, 0);
    Steps(8);
    Check(turret.TurretTargetId == enemy.Id, "standing Trond is visible over one block");
    enemy.Transform.IsCrouch = true;
    var beforeShots = Shots();
    var beforeHealth = enemy.HealthPercentage;
    Steps(30);
    Check(turret.TurretTargetId != enemy.Id, "crouching behind a block clears an existing target");
    Check(Shots() == beforeShots && enemy.HealthPercentage == beforeHealth, "no further shots or damage while crouched behind cover");
    enemy.Transform.IsCrouch = false;
    Steps(8);
    Check(turret.TurretTargetId == enemy.Id, "standing back up restores visibility");
    enemy.Transform.IsCrouch = true;
    Clear(ox + 8, oy, oz);
    Refill(enemy);
    Steps(40);
    Check(enemy.HealthPercentage < 1f, "crouching in the open does not hide a player");
    enemy.Transform.IsCrouch = false;
    var phase = (ZonePhase)zoneData.GetType().GetField("Phase")!.GetValue(zoneData)!;
    map.SetBarrier(BarrierLabel.Build1Team1, ox + 5);
    phase.PhaseType = ZonePhaseType.Build;
    Refill(enemy);
    Steps(40);
    Check(turret.TurretTargetId != enemy.Id && enemy.HealthPercentage == 1f, "build field interrupts an existing lock");
    phase.PhaseType = ZonePhaseType.Assault;
    Steps(40);
    Check(enemy.HealthPercentage < 1f, "assault removes the field for devices");
    return true;
});
OnZone(() => { Call("RemoveUnit", turret.Id, "fixture"); return true; });
// A coil is two blocks tall with its pivot at the centre.
OnZone(() =>
{
    var card = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_device_magnus_tesla_coil"))!;
    Unit Coil(int dx, int dz = 0)
    {
        var at = new Vector3(ox + dx + 0.5f, oy + 1f, oz + dz + 0.5f);
        var coil = (Unit)Call("CreateUnit", card, new ZoneTransform { Position = at }, owner, null, false, false)!;
        coil.IsActive = true;
        return coil;
    }
    var coil = Coil(1);
    void Charge() => coil.ChargeTesla(1);
    void Scan() { for (int i = 0; i < 6; i++) Call("StepBotDeviceWeapons", 0.05f); }
    bool Protected() => enemy.HealthPercentage == 1f && coil.TeslaCharge == TeslaChargeType.FullSelfCharge;
    Place(enemy, enemyAt);
    Refill(enemy);
    Charge();
    SetBlock(ox + 8, oy, oz, stoneId, 0);
    enemy.Transform.IsCrouch = true;
    Scan();
    Check(Protected(), "Tesla cannot target above a crouching player behind one block");
    Charge();
    Refill(enemy);
    enemy.Transform.IsCrouch = false;
    Scan();
    Check(enemy.HealthPercentage < 1f, "Tesla sees a standing player over low cover");
    Charge();
    Refill(enemy);
    SetBlock(ox + 8, oy + 1, oz, stoneId, 0);
    Scan();
    zone.ReceivedUpdateTesla(coil.Id, enemy.Id, []);
    Check(Protected(), "Tesla rejects a stale attack through a two-block wall without consuming charge");
    Clear(ox + 8, oy, oz);
    Charge();
    Refill(enemy);
    Scan();
    Check(enemy.HealthPercentage < 1f, "Tesla hits through an opening at the player's feet");
    Clear(ox + 8, oy + 1, oz);
    Wall(ox + 4, 0);
    Scan();
    Unwall(ox + 4);
    // The line clips the corner of a wall only within the last metre.
    Place(enemy, new Vector3(ox + 9.4f, oy, oz + 3.2f));
    Charge();
    Refill(enemy);
    SetBlock(ox + 8, oy, oz + 3, stoneId, 0);
    SetBlock(ox + 8, oy + 1, oz + 3, stoneId, 0);
    Scan();
    Check(Protected(), "Tesla checks the final metre at a wall corner");
    Clear(ox + 8, oy, oz + 3);
    Clear(ox + 8, oy + 1, oz + 3);
    Place(enemy, enemyAt);
    var relay = Coil(6);
    // Some catalogues spawn coils charged. Isolate propagation from a
    // local shot by making the far coil the only possible power source.
    relay.ChargeTesla(-relay.TeslaUnitData!.MaxCharges);
    Check(relay.TeslaCharge == TeslaChargeType.NoCharge, "relay has no charge of its own");
    Charge();
    Refill(enemy);
    Wall(ox + 4, 0);
    zone.ReceivedUpdateTesla(relay.Id, enemy.Id, [coil.Id]);
    Check(Protected(), "Tesla relay cannot draw charge through a solid wall");
    Unwall(ox + 4);
    zone.ReceivedUpdateTesla(relay.Id, enemy.Id, [coil.Id]);
    Check(enemy.HealthPercentage < 1f && coil.TeslaCharge != TeslaChargeType.FullSelfCharge, "Tesla relay works when the path opens");
    var bend = Coil(4, 4);
    bend.ChargeTesla(-bend.TeslaUnitData!.MaxCharges);
    var arcGrid = Call("DeviceGrid", relay.Team)!;
    void Relay() => Call("ResolveTesla", relay, enemy.Id, new List<uint> { coil.Id, bend.Id }, arcGrid, true);
    Charge();
    Refill(enemy);
    SetBlock(ox + 4, oy + 1, oz, stoneId, 0);
    SetBlock(ox + 3, oy + 1, oz + 3, stoneId, 0);
    Relay();
    Check(Protected(), "Tesla charge cannot skip a blocked intermediate hop");
    Clear(ox + 3, oy + 1, oz + 3);
    Relay();
    Check(enemy.HealthPercentage < 1f && coil.TeslaCharge == TeslaChargeType.NoCharge,
        "Tesla can route around a wall when each individual hop is clear");
    Clear(ox + 4, oy + 1, oz);
    Call("RemoveUnit", bend.Id, "fixture");
    Call("RemoveUnit", relay.Id, "fixture");
    Call("RemoveUnit", coil.Id, "fixture");
    return true;
});
OnZone(() =>
{
    var phase = (ZonePhase)zoneData.GetType().GetField("Phase")!.GetValue(zoneData)!;
    var cannon = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_device_generic_cannon"))!;
    var shots = (System.Collections.IList)typeof(GameZone).GetField("_deviceShots", Any)!.GetValue(zone)!;
    int Fired() => (int)typeof(GameZone).GetField("BotDeviceShots", Any)!.GetValue(zone)!;
    void Step(int count = 1) { for (int i = 0; i < count; ++i) Call("StepBotDeviceWeapons", 0.05f); }
    var source = System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(args[0]))!.AsArray()
        .First(node => node!["_id"]!.GetValue<string>() == "unit_device_generic_cannon")!;
    void Radius(float radius)
    {
        source["data"]!["detection_radius"] = radius;
        var updated = (CardUnit)source.ToJsonString().Deserialize<Card>()!;
        ((ServerCatalogue)Databases.Catalogue).UpdateCard(updated);
    }
    var at = ZoneTransformHelper.ToZoneTransform(turretAt, Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2));
    var test = (Unit)Call("CreateUnit", cannon, at, owner, null, false, false)!;
    test.IsActive = true;
    var baseline = Fired();
    var ownerAt = owner.Transform.Position;
    Refill(enemy);
    Place(owner, turretAt + Vector3.UnitZ);
    Place(enemy, turretAt + Vector3.UnitX * 11);
    Radius(10);
    Step(45);
    Check(Fired() == baseline, "a friendly in the zone and an enemy outside do not activate a Cannon");
    Place(enemy, turretAt + Vector3.UnitZ * 3);
    enemy.IsDead = true;
    Step();
    Check(Fired() == baseline, "dead opponents do not count");
    Refill(enemy);

    Radius(2.9f);
    Step();
    Check(Fired() == baseline, "CDB shrink excludes the nearby opponent");
    // Catalogue updates may reorder the frozen dictionary. Compare the wire
    // records by key rather than relying on the order of the compressed list.
    static byte[] Record(Card card)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        Card.WriteVariant(writer, card);
        return stream.ToArray();
    }
    var records = Databases.Catalogue.All.ToDictionary(card => card.Key, Record);
    Radius(3);
    Check(Databases.Catalogue.All.Count() == records.Count &&
        Databases.Catalogue.All.All(card => records[card.Key].SequenceEqual(Record(card))),
        "changing detection radius leaves all client card records unchanged");
    Step();
    Check(Fired() == baseline + 1 && test.TurretTargetId != enemy.Id, "CDB boundary includes a side opponent without turning");
    Place(enemy, turretAt + Vector3.UnitY * 4);
    Step(4);
    Place(enemy, turretAt + Vector3.UnitZ);
    Step();
    Check(Fired() == baseline + 1, "leaving and re-entering cannot bypass cooldown");
    Place(enemy, turretAt + Vector3.UnitY * 4);
    Step(50);
    Check(Fired() == baseline + 1, "leaving vertically stops further cycles");
    Radius(0);
    Place(enemy, turretAt + Vector3.UnitZ);
    Step();
    Check(Fired() == baseline + 1, "zero radius disables the Cannon");
    Radius(10);
    Step();
    Check(Fired() == baseline + 2, "live CDB update reactivates a placed Cannon");
    Call("RemoveUnit", test.Id, "fixture");
    Step();
    ((ServerCatalogue)Databases.Catalogue).UpdateCard(cannon);
    Place(owner, ownerAt);
    var mapDevice = (Unit)Call("CreateUnit", cannon, at, null, null, false, false)!;
    Check((bool)Call("ServerControlsDevice", mapDevice.Id)! && !mapDevice.GetInitData().Controlled,
        "map Cannons use server proximity checks for late joiners");
    Call("RemoveUnit", mapDevice.Id, "fixture");
    foreach (var mode in new[] { ZonePhaseType.Build, ZonePhaseType.Assault })
    {
        phase.PhaseType = mode;
        var facing = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI / 2);
        var device = (Unit)Call("CreateUnit", cannon, ZoneTransformHelper.ToZoneTransform(turretAt, facing), owner, null, false, false)!;
        device.IsActive = true;
        if (mode == ZonePhaseType.Build)
        {
            Place(enemy, enemyAt);
            Step();
            Check(shots.Count == 0, "an enemy across an active build field cannot activate the Cannon");
        }
        Place(enemy, turretAt + Vector3.UnitZ * 2);
        Call("StepBotDeviceWeapons", 0.05f);
        Check(shots.Count == 1, $"cannon starts flight on its own side during {mode}");
        for (int i = 0; i < 4; ++i) Call("StepBotDeviceWeapons", 0.05f);
        Check(shots.Count == (mode == ZonePhaseType.Build ? 0 : 1), $"cannon flight respects field state during {mode}");
        Call("RemoveUnit", device.Id, "fixture");
        Call("StepBotDeviceWeapons", 0.05f);
    }
    Place(enemy, enemyAt);
    return true;
});

// 2b. The owner's second report: turrets shooting a player one block underground. The enemy stands in a tunnel under a
// one-block stone roof; the turret stands on that roof a few metres away.
void Slab(int y, ushort vdata) { for (var x = ox; x <= ox + 12; x++) for (var z = oz - 2; z <= oz + 2; z++) SetBlock(x, y, z, stoneId, vdata); }
void Unslab(int y) { for (var x = ox; x <= ox + 12; x++) for (var z = oz - 2; z <= oz + 2; z++) Clear(x, y, z); }
foreach (var (roofName, roofVData) in new[] { ("full stone roof", (ushort)0), ("cut-slope stone roof", cornerC111Cut) })
foreach (var dx in new[] { 3f, 6f })
{
    var tunnelTurret = OnZone(() =>
    {
        Slab(oy - 1, 0); Slab(oy + 2, roofVData);
        Place(owner, new Vector3(ox + 1.5f, oy + 3f, oz - 1.5f));
        Place(enemy, new Vector3(ox + 1.5f + dx, oy, oz + 0.5f));
        Refill(enemy);
        var t = (Unit)Call("CreateUnit", turretCard, new ZoneTransform { Position = new Vector3(ox + 1.5f, oy + 3f, oz + 0.5f) }, owner, null, false, false)!;
        t.IsActive = true;
        return t;
    });
    var before = enemy.HealthPercentage;
    for (var i = 0; i < 60; i++) OnZone(() => { Call("StepBotDeviceWeapons", 0.05f); return true; });
    Console.WriteLine($"{roofName}, enemy {dx} m off under it: hp {before:0.00} -> {enemy.HealthPercentage:0.00}, target {tunnelTurret.TurretTargetId}");
    Check(enemy.HealthPercentage >= before, $"{roofName}: a turret on top does not hit an enemy in the tunnel below ({dx} m off)");
    Check(tunnelTurret.TurretTargetId != enemy.Id, $"{roofName}: and does not lock on to it ({dx} m off)");
    if (dx == 6f)
    {
        OnZone(() => { Unslab(oy + 2); return true; });
        var open = enemy.HealthPercentage;
        for (var i = 0; i < 30; i++) OnZone(() => { Call("StepBotDeviceWeapons", 0.05f); return true; });
        Console.WriteLine($"{roofName} removed: hp {open:0.00} -> {enemy.HealthPercentage:0.00}");
        Check(enemy.HealthPercentage < open, $"{roofName}: with the roof gone the same turret hits the enemy (the setup can hit)");
    }
    OnZone(() => { Call("RemoveUnit", tunnelTurret.Id, "fixture"); Unslab(oy - 1); Unslab(oy + 2); return true; });
}

// 2c. A server bot's own gun into a snow wall: the bullet chips the block it hits, as a player's does. The hit's
// normal used to be the 1 m shot direction, which moved the impact into the air in front of the wall.
{
    var bot = new ServerBot(1, trondson, TeamType.Team1, "[BOT] Shooter", 5);
    var botZone = (IBotZone)zone;
    (int Gear, int Tool)? hitscan = null;
    for (var g = 1; g < owner.Gears.Count && hitscan == null; g++)   // gear 0 is the dig tool; a bot fights with the rest
        for (var t = 0; t < owner.Gears[g].Card.Tools!.Count && hitscan == null; t++)
            // The first damaging shot of a weapon (Trondson's staff primary: a 255 m/s projectile, whose block hit the
            // bot sends the same way, zone.Hit with the shot's id).
            if (owner.Gears[g].GetTool((byte)t)?.Tool is ToolShot { HitEffect: InstEffectDamage }) hitscan = (g, t);
    Check(hitscan != null, "Trondson has a damaging gun for the bot to fire");
    var wallX = ox + 6;
    // Snow (toughness 0): the staff's 4 world damage is below stone's toughness of 5, so it never chips stone for
    // anyone, bot or player.
    ushort snowId = 0;
    for (ushort id = 1; id < 2048 && snowId == 0; id++)
        try { if (BlockCardsCache.GetCard(id).Id == "block_snow") snowId = id; } catch { }
    Console.WriteLine($"bot gun: {(hitscan is { } hs ? owner.Gears[hs.Gear].Card.Id + " tool " + hs.Tool : "none")}, snow id {snowId}");
    OnZone(() => { for (var y = oy - 1; y <= oy + 3; y++) for (var z = oz - 2; z <= oz + 2; z++) SetBlock(wallX, y, z, snowId, 0); Place(owner, new Vector3(ox + 2.5f, oy, oz + 0.5f)); Place(enemy, new Vector3(ox + 1.5f, oy + 5f, oz - 4f)); Refill(owner); return true; });
    // Damage taken by the wall: a broken cell (snow has 10 HP) counts as fully damaged.
    int WallDamage() { var d = 0; for (var y = oy - 1; y <= oy + 3; y++) for (var z = oz - 2; z <= oz + 2; z++) d += mb[wallX, y, z].IsAir ? 255 : mb[wallX, y, z].Damage; return d; }
    var damageBefore = WallDamage();
    if (hitscan is { } h)
    {
        OnZone(() => { botZone.SwitchGear(1, owner.Gears[h.Gear].Key); return true; });
        Thread.Sleep(50);
        var grid2 = new BotGrid(mb, TeamType.Team1);
        for (var i = 0; i < 5; i++)
        {
            OnZone(() =>
            {
                var eye = owner.Transform.Position + Vector3.UnitY * BotGrid.EyeHeight;
                var id = (ulong)typeof(ServerBot).GetMethod("NewShotId", Any | BindingFlags.Static)!.Invoke(null, null)!;
                botZone.Cast(1, new CastData { ToolIndex = (byte)h.Tool, ShotPos = eye, Shots = [new ShotData { ShotId = id, TargetPos = eye + Vector3.UnitX * 20f }] });
                typeof(ServerBot).GetMethod("ResolveRay", Any)!.Invoke(bot, [botZone, grid2, id, eye, Vector3.UnitX, 20f, owner, false, null]);
                return true;
            });
            Thread.Sleep(600);
        }
    }
    Console.WriteLine($"bot gun into snow: wall damage {damageBefore} -> {WallDamage()}");
    Check(snowId != 0 && WallDamage() > damageBefore, "a server bot's bullets chip the snow wall they hit");
    OnZone(() => { Unwall(wallX); return true; });
}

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
// Mud catches a falling drill. A downward torpedo must bore through it
// instead of repeatedly being snapped back to the same surface.
var mud = Databases.Catalogue.GetCard<CardBlock>(Catalogue.Key("block_mud"))!;
Check(!mud.Solid && !mud.PassableBlockFalling, "mud supports falling devices but is walkable");
var mudTop = new Vector3(ox + 6.5f, oy + 1.5f, oz + .5f);
var vertical = OnZone(() =>
{
    SetBlock(ox + 6, oy, oz, mud.BlockId, 0);
    var u = (Unit)Call("CreateUnit", torpedoCard, ZoneTransformHelper.ToZoneTransform(mudTop, Quaternion.Identity), owner, null, false, true)!;
    u.IsActive = true;
    return u;
});
Check(grid.FirstDrillStop(mudTop, mudTop - Vector3.UnitY) != null, "drill ray hits mud");
for (var tick = 0; tick < 80 && !vertical.IsDead; tick++)
    OnZone(() => { Call("StepBotDeviceFalls", .05f); Call("StepBotDeviceWeapons", .05f); return true; });
Check(mb[ox + 6, oy, oz].IsAir, "downward torpedo clears mud");
Check(vertical.IsDead || vertical.Transform.Position.Y < mudTop.Y - 1, "torpedo cannot remain trapped in mud");
OnZone(() => { if (!vertical.IsDead) Call("RemoveUnit", vertical.Id, "fixture"); Clear(ox + 6, oy, oz); return true; });

string RunTorpedo(string name, ushort vdata, int thickness)
{
    var wallX = ox + 6;
    var start = new Vector3(wallX - 0.5f, oy + 0.5f, oz + 0.5f);
    var torpedo = OnZone(() =>
    {
        Place(enemy, new Vector3(ox + 1.5f, oy + 5f, oz - 4f));
        for (var x = wallX; x < wallX + thickness; x++) Wall(x, vdata);
        // Ground in front of the wall: the torpedo is built standing on it, against the wall's face. Its card's
        // block_binding is none, so the build never attaches it to a block.
        SetBlock(wallX - 1, oy - 1, oz, stoneId, 0);
        var u = (Unit)Call("CreateUnit", torpedoCard, ZoneTransformHelper.ToZoneTransform(start, IntoPlusX()), owner, null, false, true)!;
        u.IsActive = true;
        return u;
    });
    var dir = Vector3.Transform(-Vector3.UnitY, ZoneTransformHelper.ToQuaternion(torpedo.Transform.Rotation));
    var lowest = start.Y; var dug = 0;
    for (var t = 0f; t < 6f; t += 0.05f)
    {
        OnZone(() => { Call("StepBotDeviceWeapons", 0.05f); Call("StepBotDeviceFalls", 0.05f); return true; });
        if (torpedo.IsDead) break;
        // Inside the tunnel only: out of the far side of the wall it is in open air and falls.
        if (torpedo.Transform.Position.X < wallX + thickness - 0.5f) lowest = MathF.Min(lowest, torpedo.Transform.Position.Y);
    }
    for (var x = wallX; x < wallX + thickness; x++) if (mb[x, oy, oz].IsAir) dug++;
    var end = torpedo.Transform.Position;
    var line = $"{name}: dir {dir} start {start} end {end} lowest y {lowest:0.00} hits {torpedo.HitCount} dug {dug}/{thickness} dead {torpedo.IsDead} attached {torpedo.AttachedTo}";
    Console.WriteLine(line);
    Check(torpedo.HitCount > 0, $"{name}: the torpedo drills the wall it was placed on");
    Check(dug == thickness, $"{name}: it tunnels through all {thickness} cells within 6 s, as the 50 Hz client drill did ({dug})");
    Check(end.X > start.X + 1.5f || torpedo.IsDead && dug >= 2, $"{name}: it advances into its tunnel");
    Check(lowest > start.Y - 0.01f, $"{name}: standing on the tunnel floor it keeps its line (lowest y {lowest:0.00} from {start.Y})");
    OnZone(() => { if (!torpedo.IsDead) Call("RemoveUnit", torpedo.Id, "fixture"); for (var x = wallX; x < wallX + thickness; x++) Unwall(x); Clear(wallX - 1, oy - 1, oz); return true; });
    return line;
}
RunTorpedo("full stone wall", 0, 4);
RunTorpedo("cut-slope stone wall", cornerC111Cut, 4);

// 5. A Tiki head on the floor with a one-high crate right in front of it and an enemy standing on the crate
// (2026-12-09 report: "Tiki can hit through blocks", clip on map_testing). From the prefab's MuzzleSpot (0.44 m above
// the floor, 0.29 m forward) the crate's edge hides the enemy's legs and the head is above the 40 degree aim limit;
// from the old guessed muzzle (0.8 m) the Tiki locked on and hit. Floor at oy - 1; the Tiki looks along +z.
float RunTiki(string name, Vector3 enemyFeet, bool crate, float seconds)
{
    var tikiCard = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_device_hunter_tiki"))!;
    var tx = ox + 3; var tz = oz;
    var tiki = OnZone(() =>
    {
        for (var x = tx - 1; x <= tx + 1; x++) for (var z = tz - 1; z <= tz + 5; z++) SetBlock(x, oy - 1, z, stoneId, 0);
        if (crate) for (var x = tx - 1; x <= tx + 1; x++) for (var z = tz + 1; z <= tz + 3; z++) SetBlock(x, oy, z, stoneId, 0);
        Place(enemy, enemyFeet); Refill(enemy);
        var u = (Unit)Call("CreateUnit", tikiCard, new ZoneTransform { Position = new Vector3(tx + 0.5f, oy + 0.5f, tz + 0.5f), Rotation = new Vector3s(0, 0, 0) }, owner, null, false, true)!;
        u.IsActive = true;
        return u;
    });
    var before = enemy.HealthPercentage;
    for (var t = 0f; t < seconds; t += 0.05f) OnZone(() => { Call("StepBotDeviceWeapons", 0.05f); return true; });
    var lost = before - enemy.HealthPercentage;
    Console.WriteLine($"{name}: enemy feet {enemyFeet - new Vector3(tx + 0.5f, oy, tz + 0.5f)} from the tiki's floor point, hp lost {lost:0.00}, target {tiki.TurretTargetId}");
    OnZone(() =>
    {
        Call("RemoveUnit", tiki.Id, "fixture");
        for (var x = tx - 1; x <= tx + 1; x++) for (var z = tz - 1; z <= tz + 5; z++) { Clear(x, oy - 1, z); Clear(x, oy, z); }
        return true;
    });
    return lost;
}
{
    var tx = ox + 3.5f; var tz = oz + 0.5f;
    var open = RunTiki("tiki, enemy on the open floor 3 m ahead", new Vector3(tx, oy, tz + 3f), false, 3f);
    Check(open > 0f, "a Tiki hits an enemy on the open floor in front of it (the setup can hit)");
    var nearCrate = RunTiki("tiki, enemy on the crate's first block", new Vector3(tx, oy + 1f, tz + 1f), true, 3f);
    Check(nearCrate == 0f, "a Tiki does not hit an enemy standing on the block right in front of it");
    var farCrate = RunTiki("tiki, enemy on the crate's second block", new Vector3(tx, oy + 1f, tz + 2f), true, 3f);
    Check(farCrate == 0f, "nor one standing further back on the crate, behind its edge");
}

// 4. Torpedoes fall (2026-12-09 report: "torpedoes go in a straight line and dont fall"). The owner's client ran
// DeviceFallingMovement beside DrillLogic: start speed 3, gravity 10, landing on the first solid block below.
(Vector3 Start, Vector3 End, float Lowest, bool Dead) RunFall(string name, Vector3 start, int floorCells, float seconds)
{
    var torpedo = OnZone(() =>
    {
        Place(enemy, new Vector3(ox + 1.5f, oy + 5f, oz - 4f));
        for (var x = 0; x < floorCells; x++) SetBlock((int)MathF.Floor(start.X) + x, (int)MathF.Floor(start.Y) - 1, oz, stoneId, 0);
        var u = (Unit)Call("CreateUnit", torpedoCard, ZoneTransformHelper.ToZoneTransform(start, IntoPlusX()), owner, null, false, true)!;
        u.IsActive = true;
        return u;
    });
    var lowest = start.Y;
    for (var t = 0f; t < seconds; t += 0.05f)
    {
        OnZone(() => { Call("StepBotDeviceFalls", 0.05f); Call("StepBotDeviceWeapons", 0.05f); return true; });
        if (torpedo.IsDead) break;
        lowest = MathF.Min(lowest, torpedo.Transform.Position.Y);
    }
    var end = torpedo.Transform.Position;
    Console.WriteLine($"{name}: start {start} end {end} lowest y {lowest:0.00} dead {torpedo.IsDead}");
    OnZone(() =>
    {
        if (!torpedo.IsDead) Call("RemoveUnit", torpedo.Id, "fixture");
        for (var x = 0; x < floorCells; x++) Clear((int)MathF.Floor(start.X) + x, (int)MathF.Floor(start.Y) - 1, oz);
        return true;
    });
    return (start, end, lowest, torpedo.IsDead);
}
// On a 2-cell ledge, then open air: it runs along the ledge, then drops off its end.
var ledgeStart = new Vector3(ox + 1.5f, oy + 3.5f, oz + 0.5f);
var fieldPhase = (ZonePhase)zoneData.GetType().GetField("Phase")!.GetValue(zoneData)!;
map.SetBarrier(BarrierLabel.Build2Team2, ox + 5);
fieldPhase.PhaseType = ZonePhaseType.Build2;
var stopped = RunFall("second build field", ledgeStart, 10, 0.7f);
Check(stopped.End.X > ledgeStart.X && stopped.End.X < ox + 5.5f, $"second field stops torpedo at {stopped.End.X}");
fieldPhase.PhaseType = ZonePhaseType.Assault;
var onLedge = RunFall("torpedo off a ledge", ledgeStart, 2, 0.15f);
Check(onLedge.Lowest > ledgeStart.Y - 0.01f, $"on the ledge it runs level (lowest y {onLedge.Lowest:0.00} from {ledgeStart.Y})");
var offLedge = RunFall("torpedo off a ledge", ledgeStart, 2, 1f);
Check(offLedge.End.X > ledgeStart.X + 2f, $"it runs forward off the ledge (x {ledgeStart.X:0.0} -> {offLedge.End.X:0.0})");
Check(offLedge.Lowest < ledgeStart.Y - 1f, $"past the ledge it falls (lowest y {offLedge.Lowest:0.00} from {ledgeStart.Y})");
// Built in mid-air: after 0.6 s at start speed 3 and gravity 10 it has dropped about 3.6 m.
var airStart = new Vector3(ox + 1.5f, oy + 3.5f, oz + 0.5f);
var inAir = RunFall("torpedo in mid-air", airStart, 0, 0.6f);
Check(airStart.Y - inAir.Lowest is > 2.5f and < 4.5f, $"in mid-air it falls under gravity ({airStart.Y - inAir.Lowest:0.00} m in 0.6 s)");
Check(inAir.End.X > airStart.X + 2.5f, $"and keeps moving forward while it falls (x {airStart.X:0.0} -> {inAir.End.X:0.0})");

// Keep all devices stationary. Only the allegiance changes between aura ticks.
OnZone(() =>
{
    Unit Spawn(string id, float x, Unit builder)
    {
        var card = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key(id))!;
        var device = (Unit)Call("CreateUnit", card, new ZoneTransform { Position = turretAt + Vector3.UnitX * x }, builder, null, false, true)!;
        device.IsActive = true;
        return device;
    }
    void Tick() => ((Action)Call("OnTick", 1UL)!)();
    var target = Spawn("unit_device_engineer_turret", 3, owner);
    var first = Spawn("unit_device_generic_radar", 0, owner);
    var second = Spawn("unit_device_generic_radar", 6, owner);
    var jinx = new ConstEffectInfo(Catalogue.Key("effect_hero_djinn_jinx_confused"));
    void Jinx() => target.AddEffects([jinx], enemy.Team, enemy.GetSelfSource());
    void Restore() => target.RemoveEffects([jinx], enemy.Team, enemy.GetSelfSource());
    bool Marked() => target.IsBuff(BuffType.VisionMark);
    Jinx();
    Tick();
    Check(target.Team == enemy.Team && Marked(), "overlapping radars spot the jinxed device");
    Restore();
    Tick();
    Check(target.Team == owner.Team && !Marked(), "both radar marks clear when Jinx ends in range");
    Jinx();
    Tick();
    Check(target.Team == enemy.Team && Marked(), "a second Jinx restores the radar spot without movement");
    Call("RemoveUnit", first.Id, "fixture");
    Tick();
    Check(Marked(), "remaining radar still marks the opponent");
    Restore();
    Tick();
    Check(!Marked(), "the remaining radar clears on the second return to friendly");
    var opposing = Spawn("unit_device_generic_radar", 5, enemy);
    Tick();
    Check(Marked(), "an enemy radar can still spot the restored device");
    Call("RemoveUnit", opposing.Id, "fixture");
    Tick();
    Check(!Marked(), "friendly radar does not retain another radar's mark");
    return true;
});

// Verify actual health after the zone drains the queued damage, not just
// membership of the hit list. A player and radar share the same covered cell.
var coverCell = new Vector3s(ox + 15, oy, oz);
var behind = new Vector3s(ox + 16, oy, oz);
var contact = coverCell.ToVector3() + new Vector3(.01f, .5f, .5f);
var splash = DamageData.ZeroDamage with { EnemyDamage = 50, EnemyDeviceDamage = 50, BlockDamage = 1000 };
var radar = OnZone(() =>
{
    var card = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_device_generic_radar"))!;
    var device = (Unit)Call("CreateUnit", card, new ZoneTransform { Position = behind.ToVector3() + new Vector3(.5f) }, enemy, null, false, false)!;
    device.IsActive = true;
    Refill(enemy); enemy.SpawnProtectionTime = null;
    Place(enemy, behind.ToVector3() + new Vector3(.5f, 0, .5f));
    device.UpdateMapBlocks([behind]);
    enemy.UpdateMapBlocks([behind]);
    SetBlock(coverCell.x, coverCell.y, coverCell.z, stoneId, 0);
    mb.SplashDamageBlocks([contact, contact - Vector3.UnitX * .05f], splash, new ImpactData(), 4,
        [device, enemy], owner, owner.Team);
    return device;
});
OnZone(() =>
{
    Check(mb[coverCell].IsAir, "blast broke the stone wall");
    Check(enemy.HealthPercentage < 1f, "covered hero lost health");
    Check(radar.HealthPercentage == 1f, "covered radar retained full health");
    mb.SplashDamageBlocks([contact - Vector3.UnitX * .05f], splash, new ImpactData(), 4, [radar], owner, owner.Team);
    return true;
});
OnZone(() => { Check(radar.HealthPercentage < 1f, "exposed radar lost health on the next blast"); return true; });

// A centred mine and a moving hero have a clear diagonal beside a metal
// corner, even though the centre of the hero's occupied cell is hidden.
var mine = OnZone(() =>
{
    var card = Databases.Catalogue.GetCard<CardUnit>(Catalogue.Key("unit_device_generic_landmine"))!;
    var at = new Vector3(ox + 12.5f, oy + .5f, oz + .5f);
    var source = (Unit)Call("CreateUnit", card, new ZoneTransform { Position = at }, owner, null, false, false)!;
    source.IsActive = true;
    Refill(enemy);
    enemy.SpawnProtectionTime = null;
    Place(enemy, new Vector3(ox + 13.01f, oy, oz + 2.3f));
    enemy.UpdateMapBlocks([new Vector3s(ox + 13, oy, oz + 2)]);
    SetBlock(ox + 13, oy, oz + 1, 10, 0);
    mb.SplashDamageBlocks([at], splash with { BlockDamage = 15 }, source.CreateImpactData(), 3.5f,
        [enemy], source, owner.Team);
    return source;
});
OnZone(() =>
{
    Check(enemy.HealthPercentage < 1f, "mine damages an exposed hero at the metal corner");
    Refill(enemy);
    SetBlock(ox + 12, oy, oz + 1, 10, 0);
    mb.SplashDamageBlocks([mine.GetMidpoint()], splash with { BlockDamage = 15 }, mine.CreateImpactData(), 3.5f,
        [enemy], mine, owner.Team);
    return true;
});
OnZone(() => { Check(enemy.HealthPercentage == 1f, "metal across the opening protects the hero"); return true; });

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
