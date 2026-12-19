// Server bots on a real GameZone (no catalogue profiles): sprinting while hunting, and reacting to whoever shot
// them by turning to face the attacker after the reaction delay. Movement goes through the zone's own move handler.
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Bots;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;
using MatchType = BNLReloadedServer.BaseTypes.MatchType;
using C = BNLReloadedServer.Bots.BotTeamComp.HeroClass;

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
int checks = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); checks++; Console.WriteLine("PASS " + name); }

var gear = new CardGear { Id = "fixture_gear", Tools = [] };
var hero = new CardUnit
{
    Id = "fixture_bot_hero", Size = new Vector3s(1, 2, 1), PivotType = UnitPivotType.CenterBottom,
    Data = new UnitDataPlayer { RunSpeed = 4f, SprintSpeed = 6.5f },
    Health = new UnitHealth { Health = new Health { MaxHealth = 300, HealthType = HealthType.Player } }
};
var mode = new CardGameMode { Id = "game_mode_friendly" };
var air = new CardBlock { Id = "block_air", BlockId = 0, Passable = BlockPassableType.Any, Transparent = true };
var stone = new CardBlock { Id = "block_stone_fixture", BlockId = 1, Solid = true, Passable = BlockPassableType.None };
var slope = new CardBlock { Id = "block_slope_fixture", BlockId = 3, Solid = true, Passable = BlockPassableType.None, Visual = new BlockVisual { Type = BlockVisualType.Slope } };
var pad = new CardBlock { Id = "block_bounce_fixture", BlockId = 2, Passable = BlockPassableType.Any, Transparent = true, Special = new BlockSpecialBounce { BounceForce = 11.5f } };
// Combat heroes with real profile gear ids; tools without ammo data are always loaded.
CardGear Gun(string id, float range) => new CardGear { Id = id, Tools = [new ToolShot { Range = range, Bullet = new ToolBulletHitscan(),
    Timing = new ToolTiming { AttackTime = 0.3f } }] };
var m60 = Gun("gear_sarge_stone_m60", 80); var rifle = Gun("gear_hunter_rifle", 100); var revolver = Gun("gear_hunter_revolver", 40);
CardUnit Hero(string id) => new CardUnit
{
    Id = id, Size = new Vector3s(1, 2, 1), PivotType = UnitPivotType.CenterBottom,
    Data = new UnitDataPlayer { RunSpeed = 4f, SprintSpeed = 6.5f },
    Health = new UnitHealth { Health = new Health { MaxHealth = 300, HealthType = HealthType.Player } }
};
var sargeHero = Hero("fixture_sarge_hero"); var hunterHero = Hero("fixture_hunter_hero");
// Cogwheel: the cannon arm (shot, then a point-blank blast) and the gatling (two spin-up modes), real gear ids.
var cannon = new CardGear { Id = "gear_cogwheel_cannon_arm", Tools = [
    new ToolShot { Range = 35, Bullet = new ToolBulletHitscan(), Timing = new ToolTiming { AttackTime = 1f } },
    new ToolShot { Range = 1.5f, Bullet = new ToolBulletHitscan(), Timing = new ToolTiming { AttackTime = 1f } }] };
var gatling = new CardGear { Id = "gear_cogwheel_gatling_gun", Tools = [
    new ToolSpinup { Range = 50, SpinupTime = 0.6f, Bullet = new ToolBulletHitscan(), Timing = new ToolTiming { AttackTime = 0.15f } },
    new ToolSpinup { Range = 40, SpinupTime = 0.6f, Bullet = new ToolBulletHitscan(), Timing = new ToolTiming { AttackTime = 0.2f } }] };
var cogHero = Hero("fixture_cogwheel_hero");
var defensive = new CardPerk { Id = "fixture_bot_defensive", SlotType = PerkSlotType.Defensive };
var offensive = new CardPerk { Id = "fixture_bot_offensive", SlotType = PerkSlotType.Offensive };
var eligibleHeroPerk = new CardPerk { Id = "fixture_bot_sarge", SlotType = PerkSlotType.Hero, HeroDependency = Catalogue.Key(sargeHero.Id!) };
var foreignHeroPerk = new CardPerk { Id = "fixture_bot_hunter", SlotType = PerkSlotType.Hero, HeroDependency = Catalogue.Key(hunterHero.Id!) };
var homeCard = new CardUnit
{
    Id = "fixture_home_cube", Labels = [UnitLabel.Objective], Data = new UnitDataCommon(),
    Size = new Vector3s(3,3,3), PivotType = UnitPivotType.CenterBottom,
    Health = new UnitHealth { Health = new Health { MaxHealth = 500, HealthType = HealthType.Objective } }
};
((ServerCatalogue)Databases.Catalogue).Replicate([homeCard, gear, hero, mode, air, stone, pad, slope, m60, rifle, revolver, sargeHero, hunterHero, cannon, gatling, cogHero, new CardGameMode { Id = "game_mode_custom" },
    new CardMatch { Id = "fixture_match", Data = new MatchDataShieldCapture() }, new CardGlobalLogic { Id = "global_logic" },
    defensive, offensive, eligibleHeroPerk, foreignHeroPerk]);
((UnitDataPlayer)hero.Data!).Gears = [gear.Key];
((UnitDataPlayer)sargeHero.Data!).Gears = [gear.Key, m60.Key];
((UnitDataPlayer)hunterHero.Data!).Gears = [gear.Key, rifle.Key, revolver.Key];
((UnitDataPlayer)cogHero.Data!).Gears = [gear.Key, gatling.Key, cannon.Key];

var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var id in new[] { 1u, 3u })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = id == 1 ? TeamType.Team1 : TeamType.Team2, Hero = hero.Key, Nickname = "fixture" };
players[5] = new PlayerLobbyState { PlayerId = 5, Team = TeamType.Team1, Hero = sargeHero.Key, Nickname = "fixture" };
players[6] = new PlayerLobbyState { PlayerId = 6, Team = TeamType.Team1, Hero = hunterHero.Key, Nickname = "fixture" };
players[7] = new PlayerLobbyState { PlayerId = 7, Team = TeamType.Team1, Hero = cogHero.Key, Nickname = "fixture" };
// Zone events broadcast to clients (the zone channel is a stub): fire loops and tool fires.
var events = new List<ZoneEvent>();
StubProxy.Seen = (name, a) => { if (name == "SendBroadcastZoneEvent" && a is [ZoneEvent e]) lock (events) events.Add(e); };
var dbPlayers = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
foreach (var id in players.Keys) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };

// 48 x 8 x 48, stone floor at y = 0.
const int sx = 48, sy = 8, sz = 48;
var raw = new byte[sx * sy * sz * BlockBinary.Size];
for (var x = 0; x < sx; x++)
for (var z = 0; z < sz; z++)
    BitConverter.TryWriteBytes(raw.AsSpan(((x * sy + 0) * sz + z) * BlockBinary.Size, 2), (ushort)1);
BitConverter.TryWriteBytes(raw.AsSpan(((24 * sy + 1) * sz + 6) * BlockBinary.Size, 2), (ushort)2);   // a bounce pad at (24, 1, 6)
for (var z = 4; z <= 13; z++)
for (var y = 1; y <= 3; y++)
    BitConverter.TryWriteBytes(raw.AsSpan(((9 * sy + y) * sz + z) * BlockBinary.Size, 2), (ushort)1);   // a spawn-room wall at x = 9
// Ramps rising toward +X at z 19..21 (corner bits set = missing): a ramp at (37, 1); at x = 38 a nearly full slope
// (one top corner missing, as stacked terrain) carrying a ramp at (38, 2); then a platform whose top is y = 3.
void Put(int x, int y, int z, ushort id, ushort vdata = 0)
{
    var at = ((x * sy + y) * sz + z) * BlockBinary.Size;
    BitConverter.TryWriteBytes(raw.AsSpan(at, 2), id); BitConverter.TryWriteBytes(raw.AsSpan(at + 3, 2), vdata);
}
const ushort RampUpX = (1 << 2) | (1 << 5);   // C010 and C011 missing: low at x = 0, high at x = 1
for (var z = 19; z <= 21; z++)
{
    Put(37, 1, z, 3, RampUpX);
    Put(38, 1, z, 3, 1 << 2);
    Put(38, 2, z, 3, RampUpX);
    for (var x = 39; x <= 46; x++) { Put(x, 1, z, 1); Put(x, 2, z, 1); }
}
var map = new MapData
{
    Match = MatchType.ShieldCapture, Properties = new MapDataProps(), Size = new Vector3s(sx, sy, sz), BlocksData = raw.Zip(0).ToArray(),
    SpawnPoints = [new MapSpawnPoint { Team = TeamType.Team1, Label = SpawnPointLabel.Base, Position = new Vector3(24, 1, 24) },
        new MapSpawnPoint { Team = TeamType.Team2, Label = SpawnPointLabel.Base, Position = new Vector3(24, 1, 40) }]
};
var zone = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode.Key, ["get_GameInstanceId"] = "bot-zone-fixture" }), players);
object? Call(string name, params object?[] args) => typeof(GameZone).GetMethod(name, Any)!.Invoke(zone, args);
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
}
var botUnit = OnZone(() => (Unit)Call("CreatePlayerUnit", 1u, new ServiceZone(new NullSender()))!);
var enemy = OnZone(() => (Unit)Call("CreatePlayerUnit", 3u, new ServiceZone(new NullSender()))!);
void Place(Unit u, Vector3 p) { u.Transform = new ZoneTransform { Position = p, Rotation = new Vector3s(0, 0, 0) }; u.IsActive = true; }
OnZone(() => { Place(botUnit, new Vector3(24.5f, 1f, 10.5f)); Place(enemy, new Vector3(24.5f, 1f, 40.5f)); return true; });

var bot = new ServerBot(1, hero.Key, TeamType.Team1, "[BOT] Fixture", 7);
var botZone = (IBotZone)zone;
((Dictionary<uint, ServerBot>)typeof(GameZone).GetField("_bots", Any)!.GetValue(zone)!)[1] = bot;   // as AddBot registers it
float Yaw(Unit u) => float.RadiansToDegrees(MathF.Atan2(Vector3.Transform(Vector3.UnitZ, u.Transform.GetRotation()).X,
    Vector3.Transform(Vector3.UnitZ, u.Transform.GetRotation()).Z));
void Run(float seconds)
{
    for (var t = 0f; t < seconds; t += 0.05f)
    {
        OnZone(() => { bot.Tick(botZone, 0.05f); return true; });
        Thread.Sleep(3);   // move times are wall-clock milliseconds; keep them increasing
    }
}

// 1. Sprint: an enemy 30 m away and nothing to fire at, so the bot hunts it at sprint speed, flagged as sprinting.
Run(0.3f);
var from = botUnit.Transform.Position;
var started = DateTime.UtcNow;
Run(1.0f);
var travelled = Vector3.Distance(from, botUnit.Transform.Position);
Check(bot.LastMode.StartsWith("hunt"), "with nothing in sight the bot hunts: " + bot.LastMode);
Check(botUnit.Transform.IsSprint && bot.Sprinting, "the hunt is a sprint (IsSprint replicated)");
Check(travelled is > 5.5f and < 7.2f, $"it covers sprint distance, not run distance ({travelled:0.00} m in 1 s; run 4, sprint 6.5)");

// 2. Reaction: an enemy behind it shoots it. Before the reaction delay it keeps going; after it, it turns to face the
// attacker and stops sprinting.
OnZone(() =>
{
    Place(botUnit, new Vector3(24.5f, 1f, 24.5f));
    Place(enemy, new Vector3(24.5f, 1f, 14.5f));   // 10 m behind (-Z), in plain sight
    return true;
});
// The enemy is within hunt sight, so the bot stands still facing +Z (away from it) until it is shot.
Run(0.3f);
Check(MathF.Abs(Yaw(botUnit)) < 5f && Vector3.Distance(botUnit.Transform.Position, new Vector3(24.5f, 1f, 24.5f)) < 0.3f,
    $"unshot, it does not turn to an enemy behind it (yaw {Yaw(botUnit):0} deg)");
var reactionsBefore = bot.Reactions;
OnZone(() => { typeof(Unit).GetMethod("RecordAssistDamage", Any)!.Invoke(botUnit, [enemy, 25f]); return true; });
Run(0.1f);
Check(bot.Reactions == reactionsBefore + 1, "being shot registers the attacker");
Check(!bot.LastMode.StartsWith("react"), "no reaction before the reaction delay: " + bot.LastMode);
Run(0.5f);
Check(bot.LastMode.StartsWith("react"), "after the delay it reacts to the attacker: " + bot.LastMode);
var yaw = Yaw(botUnit);
Check(MathF.Abs(MathF.Abs(yaw) - 180f) < 5f, $"it faces the attacker behind it (yaw {yaw:0} deg, attacker at 180)");
Check(!botUnit.Transform.IsSprint, "it does not sprint while facing the attacker");

// 3. The threat expires: with no further damage it goes back to hunting after its memory runs out.
Run(5.6f);
Check(!bot.LastMode.StartsWith("react"), "the reaction ends when the attacker stops hitting: " + bot.LastMode);

// 4. Forces the bot has no client to apply: the zone applies them and the bot yields its steering meanwhile.
void Maneuver(Maneuver m) => OnZone(() => { Call("SendManeuver", botUnit.Id, m); return true; });
var buffs = (Dictionary<BuffType, float>)typeof(Unit).GetField("_buffs", Any)!.GetValue(botUnit)!;
OnZone(() => { Place(botUnit, new Vector3(24.5f, 1f, 24.5f)); Place(enemy, new Vector3(24.5f, 1f, 47.5f)); return true; });
Run(0.2f);
var shovedBefore = bot.Shoved;
Maneuver(new ManeuverKnockback { Origin = new Vector3(24.5f, 1f, 22.5f), Force = 12f, MidairForce = 12f });
var peak = 0f; var peakZ = 0f;
for (var i = 0; i < 12; i++) { Run(0.05f); peak = MathF.Max(peak, botUnit.Transform.Position.Y); peakZ = botUnit.Transform.Position.Z; }
Check(bot.Shoved > shovedBefore && peak > 2.5f, $"knockback launches it (peak y {peak:0.0})");
Check(peakZ > 26f, $"away from the blast (z {peakZ:0.0}, from 24.5)");
Run(2.5f);
Check(botUnit.Transform.Position.Y < 1.2f && !bot.LastMode.StartsWith("shoved"), $"it lands and takes back control (y {botUnit.Transform.Position.Y:0.0}, {bot.LastMode})");

OnZone(() => { Place(botUnit, new Vector3(24.5f, 1f, 24.5f)); return true; });
Run(0.2f);
Maneuver(new ManeuverPull { Enabled = true, Force = 10f, OriginPos = new Vector3(34.5f, 1f, 24.5f) });
Run(0.6f);
var pulledX = botUnit.Transform.Position.X;
Maneuver(new ManeuverPull { Enabled = false });
Check(pulledX > 27f, $"a pull drags it toward the puller (x {pulledX:0.0}, from 24.5)");
Run(1.5f);
Check(!bot.LastMode.StartsWith("shoved"), "the pull ends when released: " + bot.LastMode);

var teleportsBefore = bot.Teleports;
Maneuver(new ManeuverTeleport { Position = new Vector3(10.5f, 1f, 30.5f) });
Run(0.2f);
Check(Vector3.Distance(botUnit.Transform.Position, new Vector3(10.5f, 1f, 30.5f)) < 2f && bot.Teleports > teleportsBefore,
    $"a teleport moves it and it replans from there ({botUnit.Transform.Position})");

// 5. A lone bounce pad on the straight line to its enemy: the route goes round it. Stepping onto it launches the bot
//    once; it holds the way it was going in the air and lands clear instead of bouncing on the pad for ever.
OnZone(() => { Place(botUnit, new Vector3(24.5f, 1f, 3.5f)); Place(enemy, new Vector3(24.5f, 1f, 40.5f)); return true; });
var shovedAtPad = bot.Shoved;
for (var i = 0; i < 30; i++) Run(0.05f);
Check(bot.Shoved == shovedAtPad && botUnit.Transform.Position.Z > 7f, $"walking past a lone bounce pad it goes round it (z {botUnit.Transform.Position.Z:0.0}, shoved {bot.Shoved - shovedAtPad})");
OnZone(() => { Place(botUnit, new Vector3(24.5f, 1f, 6.5f)); Place(enemy, new Vector3(24.5f, 1f, 40.5f)); return true; });
var padPeak = 0f; shovedAtPad = bot.Shoved; var padLaunches = 0; var wasShoved = false; var lastShoved = bot.Shoved;
for (var i = 0; i < 100; i++)
{
    Run(0.05f); padPeak = MathF.Max(padPeak, botUnit.Transform.Position.Y);
    var shoved = bot.Shoved > lastShoved; if (shoved && !wasShoved) padLaunches++; wasShoved = shoved; lastShoved = bot.Shoved;
}
Check(bot.Shoved > shovedAtPad && padPeak > 3f, $"stepping onto a bounce pad launches it (peak y {padPeak:0.0})");
var padLanded = botUnit.Transform.Position;
Check(padLaunches == 1 && !bot.LastMode.StartsWith("shoved") && Vector2.Distance(new(padLanded.X, padLanded.Z), new(24.5f, 6.5f)) > 2f,
    $"it bounces once and lands clear of the pad ({padLaunches} launches, at {padLanded}, {bot.LastMode})");

// 6. Root holds it in place; a slow cuts its speed (BuffHelper: base x (1 + buff), at least 1 m/s).
OnZone(() => { Place(botUnit, new Vector3(24.5f, 1f, 10.5f)); Place(enemy, new Vector3(24.5f, 1f, 45.5f)); buffs[BuffType.Root] = 1; return true; });
Run(3f);
var rootedAt = botUnit.Transform.Position;
Run(1f);
Check(Vector3.Distance(rootedAt, botUnit.Transform.Position) < 0.05f, "rooted, it does not move");
OnZone(() => { buffs.Remove(BuffType.Root); buffs[BuffType.SprintSpeed] = -0.5f; return true; });
Run(0.3f);
var slowFrom = botUnit.Transform.Position;
Run(1f);
var slowed = Vector3.Distance(slowFrom, botUnit.Transform.Position);
Check(slowed is > 2.8f and < 3.7f, $"slowed by half, it sprints at about 3.25 m/s ({slowed:0.00} m in 1 s)");
OnZone(() => { buffs.Remove(BuffType.SprintSpeed); return true; });

// 7. Spawning: never on the far side of the spawn room wall, never inside a living hero.
{
    var spawnAt = new Vector3(8.5f, 1f, 8.5f);
    OnZone(() => { Place(botUnit, spawnAt); Place(enemy, new Vector3(30.5f, 1f, 30.5f)); return true; });
    var picks = OnZone(() => Enumerable.Range(0, 300).Select(_ => (Vector3)Call("GetSpawnPosition", spawnAt, 2f)!).ToList());
    Check(picks.All(q => q.X < 9f), $"no spawn behind the wall ({picks.Count(q => q.X >= 9f)} of 300 past x = 9)");
    Check(picks.All(q => new Vector2(q.X - spawnAt.X, q.Z - spawnAt.Z).Length() >= 0.9f), "no spawn inside the hero standing on the marker");
    Check(picks.Select(q => (q.X, q.Z)).Distinct().Count() >= 8, "spawns still spread over the free cells");
}

var zoneData = typeof(GameZone).GetField("_zoneData", Any)!.GetValue(zone)!;
var phase = (ZonePhase)zoneData.GetType().GetField("Phase")!.GetValue(zoneData)!;
phase.PhaseType = ZonePhaseType.Assault;
// Real zone damage hook, with the hostile hero on the opposite side of the bot from home.
{
    var updater = (UnitUpdater)typeof(GameZone).GetField("_defaultUnitUpdater", Any)!.GetValue(zone)!;
    var home = new Unit(9001, new UnitInit { Team = TeamType.Team1, Key = homeCard.Key }, updater);
    OnZone(() => {
        Place(home, new Vector3(30.5f, 1, 5.5f));
        Place(botUnit, new Vector3(30.5f, 1, 23.5f));
        Place(enemy, new Vector3(30.5f, 1, 45.5f));
        return true;
    });
    void Hit(float damage, uint player) => OnZone(() => {
        Call("UnitIsDamaged", home, damage, new ImpactData { CasterPlayerId = player });
        return true;
    });
    bool Defending() => bot.LastMode.StartsWith("defend");
    Hit(0, 3); Hit(10, 1);
    Run(.25f);
    Check(!Defending(), "blocked and allied damage do not recall defenders");
    var startZ = botUnit.Transform.Position.Z;
    Hit(10, 3);
    Run(1f);
    Check(Defending() && bot.Sprinting && botUnit.Transform.Position.Z < startZ - 4, "enemy cube damage reverses the hunt and sends the bot sprinting home");
    Run(9f);
    Check(Vector3.Distance(botUnit.Transform.Position, home.Transform.Position) < 6, "defender reaches the attacked cube");
    Hit(10, 3);
    Run(3f);
    Check(Defending(), "another hit refreshes defense");
    Run(9.5f);
    Check(!Defending(), "defender resumes normal orders after a quiet interval");
    Hit(10, 3);
    Run(.2f);
    OnZone(() => home.IsDead = true);
    Run(.2f);
    Check(!Defending(), "destroyed cube releases defenders immediately");
}
// 8. Firing on the move and reacting to enemy attacks.
var sargeUnit = OnZone(() => (Unit)Call("CreatePlayerUnit", 5u, new ServiceZone(new NullSender()))!);
var sarge = new ServerBot(5, sargeHero.Key, TeamType.Team1, "[BOT] Sarge", 11);
OnZone(() => { Place(botUnit, new Vector3(40.5f, 1f, 40.5f)); Place(sargeUnit, new Vector3(24.5f, 1f, 20.5f)); Place(enemy, new Vector3(24.5f, 1f, 32.5f)); return true; });
var still = 0; var firingTicks = 0; var lastPos = sargeUnit.Transform.Position;
for (var i = 0; i < 60; i++)
{
    OnZone(() => { sarge.Tick(botZone, 0.05f); return true; });
    Thread.Sleep(3);
    if (sarge.LastMode.Contains("#attack"))
    {
        firingTicks++;
        if (Vector3.Distance(lastPos, sargeUnit.Transform.Position) < 0.05f) still++;
    }
    lastPos = sargeUnit.Transform.Position;
}
Check(firingTicks > 40 && sarge.Shots > 3, $"the Sarge bot fights ({firingTicks} ticks, {sarge.Shots} shots)");
Check(still <= 2, $"it never fires standing still ({still} still ticks while fighting)");

// A defender with a weapon engages the raider instead of just walking home.
{
    var roster = (Dictionary<uint, ServerBot>)typeof(GameZone).GetField("_bots", Any)!.GetValue(zone)!;
    var updater = (UnitUpdater)typeof(GameZone).GetField("_defaultUnitUpdater", Any)!.GetValue(zone)!;
    var cube = new Unit(9002, new UnitInit { Team = TeamType.Team1, Key = homeCard.Key }, updater);
    var defenders = (Dictionary<uint, Unit>)typeof(GameZone).GetField("_units", Any)!.GetValue(zone)!;
    var beforeDefense = sarge.Shots;
    OnZone(() => {
        roster[5] = sarge;
        Place(sargeUnit, new Vector3(25.5f, 1, 21.5f));
        Place(cube, new Vector3(29.5f, 1, 28.5f));
        defenders[cube.Id] = cube;
        Place(enemy, new Vector3(25.5f, 1, 31.5f));
        Call("UnitIsDamaged", cube, 25f, new ImpactData { CasterPlayerId = 3 });
        return true;
    });
    for (int i = 0; i < 30; i++) {
        OnZone(() => { sarge.Tick(botZone, .05f); return true; });
        Thread.Sleep(3);
    }
    Check(sarge.LastMode.StartsWith("defend") && sarge.Shots > beforeDefense, "armed defender shoots the cube attacker");
    OnZone(() => { roster.Remove(5); defenders.Remove(cube.Id); cube.IsDead = true; return true; });
}

var hunterUnit = OnZone(() => (Unit)Call("CreatePlayerUnit", 6u, new ServiceZone(new NullSender()))!);
var hunter = new ServerBot(6, hunterHero.Key, TeamType.Team1, "[BOT] Nigel", 13);
void Hunt(int ticks, Action<int>? each = null)
{
    for (var i = 0; i < ticks; i++) { OnZone(() => { hunter.Tick(botZone, 0.05f); return true; }); Thread.Sleep(3); each?.Invoke(i); }
}
// At range: the rifle, scoped and standing still.
OnZone(() => { Place(sargeUnit, new Vector3(2.5f, 1f, 46.5f)); Place(hunterUnit, new Vector3(24.5f, 1f, 30.5f)); Place(enemy, new Vector3(24.5f, 1f, 2.5f)); return true; });
Hunt(80);
Check(hunterUnit.CurrentGear?.Card.Id == "gear_hunter_rifle" && hunter.Scoped > 10,
    $"at 28 m Nigel uses the rifle, scoped and standing ({hunterUnit.CurrentGear?.Card.Id}, {hunter.Scoped} scoped ticks)");
// The enemy closes to 7 m: a no-scope rifle opener on the move, then the revolver.
var scopedBefore = hunter.Scoped;
OnZone(() => { Place(enemy, new Vector3(24.5f, 1f, 23.5f)); return true; });
var gearsSeen = new List<string>(); var hunterStill = 0; var hunterFiring = 0; lastPos = hunterUnit.Transform.Position;
Hunt(80, _ =>
{
    var g = hunterUnit.CurrentGear?.Card.Id ?? "";
    if (gearsSeen.Count == 0 || gearsSeen[^1] != g) gearsSeen.Add(g);
    if (hunter.LastMode.Contains("#attack")) { hunterFiring++; if (Vector3.Distance(lastPos, hunterUnit.Transform.Position) < 0.05f) hunterStill++; }
    lastPos = hunterUnit.Transform.Position;
});
Check(hunter.FollowUps >= 1 && gearsSeen[0] == "gear_hunter_rifle" && gearsSeen.Contains("gear_hunter_revolver"),
    $"up close he opens with the rifle, then switches to the revolver ({string.Join(" > ", gearsSeen)})");
Check(hunterStill <= 2 && hunter.Scoped == scopedBefore, $"up close he no-scopes on the move ({hunterStill} still ticks of {hunterFiring})");
// The enemy backs off to 28 m: back to the rifle.
OnZone(() => { Place(enemy, new Vector3(24.5f, 1f, 2.5f)); Place(hunterUnit, new Vector3(24.5f, 1f, 30.5f)); return true; });
Hunt(100);
Check(hunterUnit.CurrentGear?.Card.Id == "gear_hunter_rifle", $"at range again he goes back to the rifle ({hunterUnit.CurrentGear?.Card.Id})");

// 9. Ramps: feet ride the ramp surface, and a route climbs ramps stacked on slope blocks.
{
    var g = new BotGrid((MapBinary)typeof(GameZone).GetProperty("MapBinary", Any)!.GetValue(zone)!, TeamType.Team1);
    var onRamp = g.SurfaceAt(new Vector3(37.25f, 1.0f, 20.5f), 0.55f);
    Check(onRamp is { } r1 && MathF.Abs(r1 - 1.25f) < 0.02f, $"ramp surface a quarter of the way up is 1.25 ({onRamp})");
    var climb = g.FindPath(new Vector3(34.5f, 1f, 20.5f), new Vector3(43.5f, 3f, 20.5f), 0.8f);
    Check(climb.Count > 0 && climb[^1].Position.Y == 3f && climb[^1].Position.X > 42f,
        $"a route climbs the stacked ramps onto the platform (ends {(climb.Count > 0 ? climb[^1].Position : Vector3.Zero)})");
    OnZone(() =>
    {
        foreach (var u in new[] { sargeUnit, hunterUnit }) Place(u, new Vector3(2.5f, 1f, 46.5f));
        Place(botUnit, new Vector3(37.75f, 1f, 20.5f)); enemy.IsActive = false; return true;
    });
    Run(0.6f);
    Check(MathF.Abs(botUnit.Transform.Position.Y - 1.75f) < 0.1f,
        $"a bot standing on the ramp rests on its surface, not sunk into it (y {botUnit.Transform.Position.Y:0.00}, surface 1.75)");
    OnZone(() => { enemy.IsActive = true; return true; });
}

// 10. A tall vertical bounce: the bot comes back down instead of hovering at the top (it steps on the pad: a route
//     goes round a lone one).
OnZone(() => { Place(botUnit, new Vector3(24.5f, 1f, 6.5f)); Place(enemy, new Vector3(24.5f, 1f, 40.5f)); return true; });
var apex = 0f;
for (var i = 0; i < 100; i++) { Run(0.05f); apex = MathF.Max(apex, botUnit.Transform.Position.Y); }
Check(apex > 6f && botUnit.Transform.Position.Y < 1.2f, $"after a {apex - 1:0.0} m bounce it lands (y {botUnit.Transform.Position.Y:0.00}, {bot.LastMode})");

// 11. Cogwheel: he engages with a cannon shot, then the gatling - primary (stable fire) at long range, the alt spray up
// close. Other clients hear the gatling from its fire loop: on at the start of a burst, the first round only after the
// 0.6 s spin-up, a tool fire for every round, and the loop off when the burst ends.
{
    var cogUnit = OnZone(() => (Unit)Call("CreatePlayerUnit", 7u, new ServiceZone(new NullSender()))!);
    var cog = new ServerBot(7, cogHero.Key, TeamType.Team1, "[BOT] Cogwheel", 17);
    var current = typeof(ServerBot).GetField("_current", Any)!;
    string Label() => current.GetValue(cog) is { } c ? (string)c.GetType().GetField("Label")!.GetValue(c)! : "";
    var shots = new List<(string Label, int Tick)>();
    var tick = 0;
    void Cog(int ticks) { for (var i = 0; i < ticks; i++, tick++) { var s = cog.Shots; OnZone(() => { cog.Tick(botZone, 0.05f); return true; }); Thread.Sleep(3); if (cog.Shots > s) shots.Add((Label(), tick)); } }
    OnZone(() =>
    {
        foreach (var u in new[] { botUnit, sargeUnit, hunterUnit }) Place(u, new Vector3(2.5f, 1f, 46.5f));
        Place(cogUnit, new Vector3(24.5f, 1f, 34.5f)); Place(enemy, new Vector3(24.5f, 1f, 4.5f)); return true;
    });
    lock (events) events.Clear();
    Cog(100);
    var far = shots.Select(s => s.Label).ToList();
    Console.WriteLine("cogwheel at 30 m: " + string.Join(" ", shots.Select(s => $"{s.Tick}:{s.Label.Replace("gear_cogwheel_", "").Replace("#attack", "")}")));
    Check(far.Count > 3 && far[0] == "gear_cogwheel_cannon_arm#primary#attack" && cog.FollowUps >= 1,
        $"at 30 m he engages with the cannon ({(far.Count > 0 ? far[0] : "no shot")})");
    var gatShots = far.Skip(1).ToList();
    Check(gatShots.Count > 3 && gatShots.All(l => l == "gear_cogwheel_gatling_gun#primary#attack"),
        $"then the gatling's primary at long range ({gatShots.Count} rounds: {string.Join(", ", gatShots.Distinct())})");
    List<ZoneEvent> seen; lock (events) seen = events.ToList();
    var loopOn = seen.FindIndex(e => e is ZoneEventToolFireLoop { Active: true } l && l.ToolIndex == 0);
    Check(loopOn >= 0 && seen.Count(e => e is ZoneEventToolFire) >= far.Count,
        $"other clients get the fire loop and a tool fire per round ({seen.Count(e => e is ZoneEventToolFireLoop)} loop events, {seen.Count(e => e is ZoneEventToolFire)} fires, {far.Count} rounds)");
    var firstGat = shots.FirstOrDefault(s => s.Label.StartsWith("gear_cogwheel_gatling_gun"));
    var switchTick = shots.First().Tick;
    Check(firstGat.Label != null && (firstGat.Tick - switchTick) * 0.05f >= 0.6f,
        $"the gatling's first round comes after its spin-up ({(firstGat.Tick - switchTick) * 0.05f:0.00} s after the cannon shot)");

    shots.Clear();
    OnZone(() => { Place(cogUnit, new Vector3(24.5f, 1f, 14.5f)); return true; });
    Cog(60);
    var near = shots.Select(s => s.Label).Where(l => l.StartsWith("gear_cogwheel_gatling_gun")).ToList();
    Check(near.Count > 3 && near.TakeLast(5).All(l => l == "gear_cogwheel_gatling_gun#alt#attack"),
        $"at 10 m the gatling's alt spray ({string.Join(", ", near.Distinct())})");

    lock (events) events.Clear();
    OnZone(() => { enemy.IsActive = false; return true; });
    Cog(20);
    lock (events) seen = events.ToList();
    Check(seen.Any(e => e is ZoneEventToolFireLoop { Active: false }), "with nothing to shoot the loop ends (the gatling stops spinning)");
    OnZone(() => { enemy.IsActive = true; Place(cogUnit, new Vector3(2.5f, 1f, 44.5f)); return true; });
}

// 12. Deathmatch (the waiting arena, free-for-all): add_bot is refused outside custom games and the arena; in the
// arena bots join Neutral with their own combat side, fight each other and players, and leave the queue count alone.
{
    Check(OnZone(() => zone.AddBot(sargeHero.Key, TeamType.Team1, out var e) == null && e!.Contains("deathmatch")),
        "add_bot is refused in a match that is neither a custom game nor the deathmatch arena");
    var arenaPlayers = new ConcurrentDictionary<uint, PlayerLobbyState>();
    arenaPlayers[21] = new PlayerLobbyState { PlayerId = 21, Team = TeamType.Neutral, Hero = hero.Key, Nickname = "human" };
    dbPlayers[21] = new PlayerData { PlayerId = 21, Role = PlayerRole.User };
    var initiator = new WaitingArenaInitiator(mode) { GameInstanceId = "bot-arena-fixture" };
    initiator.AddPlayer(21);
    var arena = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map, initiator, arenaPlayers);
    T OnArena<T>(Func<T> body)
    {
        var done = new TaskCompletionSource<T>();
        arena.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    var arenaZone = (IBotZone)arena;
    var human = OnArena(() => (Unit)typeof(GameZone).GetMethod("CreatePlayerUnit", Any)!.Invoke(arena, [21u, new ServiceZone(new NullSender())])!);
    string? err1 = null, err2 = null;
    var a = OnArena(() => arena.AddBot(sargeHero.Key, TeamType.Team1, out err1));
    var b = OnArena(() => arena.AddBot(sargeHero.Key, TeamType.Team2, out err2));
    Check(a != null && b != null, $"add_bot works in the deathmatch arena ({err1 ?? err2 ?? "added"})");
    var loadoutSnapshot = OnArena(() => (ZoneUpdate)typeof(GameZone).GetMethod("GetInitialZoneUpdate", Any)!.Invoke(arena, null)!);
    using var packet = new MemoryStream();
    using var writer = new BinaryWriter(packet);
    loadoutSnapshot.Write(writer);
    packet.Position = 0;
    var decoded = ZoneUpdate.ReadRecord(new BinaryReader(packet));
    Check(decoded.BotLoadouts?.Count == 2 && decoded.BotLoadouts.All(state =>
        state.Perks is { Count: 3 } && state.Perks.Contains(defensive.Key) && state.Perks.Contains(offensive.Key) &&
        state.Perks.Contains(eligibleHeroPerk.Key) && !state.Perks.Contains(foreignHeroPerk.Key)),
        "spawned bots equip eligible perks and publish them in a zone snapshot");
    var ua = arenaZone.PlayerUnit(a!.PlayerId)!; var ub = arenaZone.PlayerUnit(b!.PlayerId)!;
    Check(a.FreeForAll && b.FreeForAll && a.Team == TeamType.Neutral && ub.Team == TeamType.Neutral &&
          ua.FreeForAllTeamId == a.PlayerId && ub.FreeForAllTeamId == b.PlayerId,
        $"arena bots are Neutral with their own combat side (teams {ua.Team}/{ub.Team}, sides {ua.FreeForAllTeamId}/{ub.FreeForAllTeamId})");
    Check(initiator.PlayerCount == 1, $"bots stay out of the arena's player list, so they neither keep it open nor count as queued ({initiator.PlayerCount})");
    // Live, the arena passes Waiting -> Build (GetBuildPhaseEndTime = now) -> Assault on its first update; the
    // fixture's zone never loads a client, so set the phase as section 8 does.
    var arenaData = typeof(GameZone).GetField("_zoneData", Any)!.GetValue(arena)!;
    ((ZonePhase)arenaData.GetType().GetField("Phase")!.GetValue(arenaData)!).PhaseType = ZonePhaseType.Assault;
    Check(arenaZone.CombatAllowed, $"the arena allows combat (phase {arenaZone.Phase})");

    // The two bots alone, 20 m apart: each takes the other as its enemy.
    var current = typeof(ServerBot).GetField("_current", Any)!;
    Unit? TargetOf(ServerBot s) => current.GetValue(s) is { } c ? (Unit?)c.GetType().GetField("Target")!.GetValue(c) : null;
    OnArena(() =>
    {
        Place(human, new Vector3(2.5f, 1f, 46.5f)); human.IsActive = false;
        Place(ua, new Vector3(24.5f, 1f, 14.5f)); Place(ub, new Vector3(24.5f, 1f, 34.5f)); return true;
    });
    Unit? ta = null, tb = null; int shotsA = a.Shots, shotsB = b.Shots;
    for (var i = 0; i < 80; i++)
    {
        OnArena(() => { a.Tick(arenaZone, 0.05f); b.Tick(arenaZone, 0.05f); ta ??= TargetOf(a); tb ??= TargetOf(b); return true; });
        Thread.Sleep(3);
    }
    Check(ta == ub && tb == ua && a.Shots > shotsA && b.Shots > shotsB && a.AllyHits == 0 && b.AllyHits == 0,
        $"two arena bots fight each other (shots {a.Shots - shotsA}/{b.Shots - shotsB}, hits {a.Hits}/{b.Hits}, modes {a.LastMode} / {b.LastMode})");

    // A player (bot B, which just shot A and so would stay its threat, is out of the way): bot A turns on the player.
    // The M60 now carries an opponent-only damage effect, so the zone's free-for-all relationship rule decides it.
    ((ToolShot)m60.Tools![0]).HitEffect = new InstEffectDamage
    {
        Damage = new Damage { PlayerDamage = 5f }, Targeting = new EffectTargeting { AffectedTeam = RelativeTeamType.Opponent }
    };
    OnArena(() => { human.IsActive = true; ub.IsActive = false; Place(human, new Vector3(24.5f, 1f, 22.5f)); return true; });
    var humanHealth = human.HealthPercentage;
    Unit? onHuman = null; var hitsBefore = a.Hits;
    for (var i = 0; i < 60; i++)
    {
        OnArena(() => { a.Tick(arenaZone, 0.05f); if (TargetOf(a) == human) onHuman = human; return true; });
        Thread.Sleep(3);
    }
    Check(onHuman == human && a.Hits > hitsBefore, $"an arena bot attacks a player too ({a.Hits - hitsBefore} hits, {a.LastMode})");
    Check(human.HealthPercentage < humanHealth,
        $"the zone applies the bot's opponent damage across free-for-all sides (player health {humanHealth:0.00} -> {human.HealthPercentage:0.00})");
    ((ToolShot)m60.Tools![0]).HitEffect = null;
    Check(OnArena(() => arena.RemoveBots()) == 2 && arenaZone.PlayerUnit(a.PlayerId) == null, "remove_bots clears the arena's bots");
}

// 13. Casual (a matchmade Friendly game): an admin may add bots, also while spectating; Ranked stays refused. Bots
// stay out of match participation, the anti-AFK check and the surrender count, and a casual match a bot played in
// is saved unrated with every player's matchmaking reservation released.
{
    var casualPlayers = new ConcurrentDictionary<uint, PlayerLobbyState>();
    casualPlayers[31] = new PlayerLobbyState { PlayerId = 31, Team = TeamType.Team1, Hero = hero.Key, Nickname = "casual1" };
    casualPlayers[32] = new PlayerLobbyState { PlayerId = 32, Team = TeamType.Team2, Hero = hero.Key, Nickname = "casual2" };
    casualPlayers[33] = new PlayerLobbyState { PlayerId = 33, Team = TeamType.Team2, Hero = hero.Key, Nickname = "casual3" };
    foreach (var id in casualPlayers.Keys) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };
    dbPlayers[39] = new PlayerData { PlayerId = 39, Role = PlayerRole.Admin };
    PlayerQueueData Q(uint id) => new(id, Guid.NewGuid(), new Moserware.Skills.Rating(25, 8), DateTimeOffset.Now, null, mode.Key);
    var mm = new MatchmakerInitiator(mode, [Q(31)], [Q(32), Q(33)], 5) { GameInstanceId = "bot-casual-fixture" };
    ((HashSet<uint>)typeof(MatchmakerInitiator).GetField("_spectators", Any)!.GetValue(mm)!).Add(39);   // the watching admin
    var casual = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map, mm, casualPlayers);
    T OnCasual<T>(Func<T> body)
    {
        var done = new TaskCompletionSource<T>();
        casual.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    var casualZone = (IBotZone)casual;
    var humans = casualPlayers.Keys.ToDictionary(id => id,
        id => OnCasual(() => (Unit)typeof(GameZone).GetMethod("CreatePlayerUnit", Any)!.Invoke(casual, [id, new ServiceZone(new NullSender())])!));

    // A stub region database: player services are null (nothing is sent); record whom the zone asked for.
    var notified = new List<uint>();
    StubProxy.Seen = (name, a) => { if (name == "GetPlayerService" && a is [uint pid]) lock (notified) notified.Add(pid); };
    Databases.SetRegionDatabase(Stub<IRegionServerDatabase>());
    mode.Ranking = GameRankingType.Ranked;
    Check(OnCasual(() => casual.AddBot(sargeHero.Key, TeamType.Team1, out var e) == null && e!.Contains("casual")),
        "add_bot is refused in a Ranked match");
    mode.Ranking = GameRankingType.Friendly;
    Check(casual.IsCasualGame && casual.BotsAllowed && !casual.BotsPlayed && casual.RatedMatch, "a matchmade Friendly game is casual, rated until a bot plays");

    // The spectating admin (no hero in the zone) adds a bot without a team: it joins the smaller team (Team 1 has 1,
    // Team 2 has 2). Then one with an explicit team.
    OnCasual(() => { casual.ReceivedDebugCommand(39, "add_bot", [sargeHero.Id!]); return true; });
    var first = casual.Bots.SingleOrDefault();
    Check(first != null && first.Team == TeamType.Team1 && casualZone.PlayerUnit(first.PlayerId) != null,
        $"a spectating admin's add_bot adds a bot to the smaller team ({first?.Team})");
    OnCasual(() => { casual.ReceivedDebugCommand(39, "add_bot", [sargeHero.Id!, "2"]); return true; });
    Check(casual.Bots.Count == 2 && casual.Bots.Count(b => b.Team == TeamType.Team2) == 1, "... and with a team given, to that team");
    Check(casual.BotsPlayed && !casual.RatedMatch, "once a bot plays, the casual match is unrated");
    lock (notified)
        Check(new uint[] { 31, 32, 33 }.All(id => notified.Count(n => n == id) == 1) && notified.Count(n => n == 39) == 2 && notified.All(n => !GameZone.IsBotPlayer(n)),
            $"each human is told once that the match is now unrated, and the admin gets a reply per command ({string.Join(",", notified)})");
    Check(mm.PlayerCount == 3, $"bots take no matchmaking slot ({mm.PlayerCount} rostered)");

    // Build phase starts with the bots present: they are no match participants (archive, MMR and reputation read
    // participants; the MMR settlement throws on a player without a profile row).
    OnCasual(() => { casual.BeginBuildPhase(); return true; });
    var participation = typeof(GameZone).GetField("_matchParticipation", Any)!.GetValue(casual)!;
    bool Participant(uint id) => (bool)participation.GetType().GetMethod("HasParticipant")!.Invoke(participation, [id])!;
    Check(casualPlayers.Keys.Where(id => !GameZone.IsBotPlayer(id)).All(Participant) && casual.Bots.All(b => !Participant(b.PlayerId)),
        "humans are match participants, bots are not");
    var ratingMatch = (string)typeof(GameZone).GetProperty("RatingMatchId", Any)!.GetValue(casual)!;
    Check(MmrQueueGuard.Blocked(31, 0) && casual.Bots.All(b => !MmrQueueGuard.Blocked(b.PlayerId, 0)),
        "the humans' matchmaking is reserved for the match result, the bots' is not");

    // Anti-AFK: a casual card warns after 120 s still. A human idle that long is warned; a bot never is.
    mode.AntiAfk = new AfkLogic { AfkWarningSeconds = 120, KickFromMatch = true, AfkPunishSeconds = 600 };
    var botHero = casualZone.PlayerUnit(first!.PlayerId)!;
    OnCasual(() =>
    {
        humans[31].LastMoveTime = botHero.LastMoveTime = DateTimeOffset.Now.AddSeconds(-300);
        humans[31].WasAfkWarned = botHero.WasAfkWarned = false;
        return true;
    });
    for (var i = 0; i < 40 && !humans[31].WasAfkWarned; i++) { OnCasual(() => { Tick(casual, (ulong)i + 1); return true; }); Thread.Sleep(5); }
    Check(humans[31].WasAfkWarned && !botHero.WasAfkWarned, $"an idle human is AFK-warned, an idle bot is not ({humans[31].WasAfkWarned}/{botHero.WasAfkWarned})");
    mode.AntiAfk = null;

    // Surrender: Team 1 is one human and one bot. Bots never vote, so the threshold counts the human only and
    // the human's own yes carries it (the card wants 1 vote from a team of 1, 2 from a team of 2).
    var matchCard = ((ZoneData)typeof(GameZone).GetField("_zoneData", Any)!.GetValue(casual)!).MatchCard;
    var oldSurrender = matchCard.SurrenderLogic;
    matchCard.SurrenderLogic = new SurrenderLogic { MinVotes = new Dictionary<int, int> { [1] = 1, [2] = 2, [5] = 4 } };
    var surrendered = new List<TeamType>();
    StubProxy.Seen = (name, a) => { if (name == "SendSurrenderEnd" && a is [TeamType t, true]) surrendered.Add(t); };
    var czd = typeof(GameZone).GetField("_zoneData", Any)!.GetValue(casual)!;
    ((ZonePhase)czd.GetType().GetField("Phase")!.GetValue(czd)!).PhaseType = ZonePhaseType.Assault;
    ((bool[])czd.GetType().GetField("IsSurrenderRequest")!.GetValue(czd)!)[(int)TeamType.Team1] = true;
    OnCasual(() => { casual.ReceivedSurrenderVoteRequest(31, true); return true; });
    Check(surrendered.Contains(TeamType.Team1), "one human with a bot can surrender: the bot does not count toward the votes needed");
    matchCard.SurrenderLogic = oldSurrender;

    // The completed-match record: unrated (RatingVersion 0 skips the MMR inbox and ledger), no bot among its
    // players, and every human's matchmaking reservation released.
    var record = OnCasual(() => (CompletedMatchRecord)typeof(GameZone).GetMethod("PrepareCompletedMatchRecord", Any)!
        .Invoke(casual, ["bot-casual-fixture:1", DateTimeOffset.Now.AddMinutes(-10), DateTimeOffset.Now, TeamType.Team2, MatchEndReason.Unknown,
            new List<CompletedMatchTeam>()])!);
    Check(record.RatingVersion == 0 && record.Players.Count == 3 && record.Players.All(pl => !GameZone.IsBotPlayer(pl.PlayerId)),
        $"the record is unrated with only the humans (version {record.RatingVersion}, players {string.Join(",", record.Players.Select(pl => pl.PlayerId))})");
    Check(casualPlayers.Keys.Where(id => !GameZone.IsBotPlayer(id)).All(id => !MmrQueueGuard.Blocked(id, 0)),
        $"every human's matchmaking is released ({ratingMatch})");
    Check(OnCasual(() => casual.RemoveBots()) == 2, "remove_bots clears the casual match's bots");
}

static void Tick(GameZone z, ulong n) => ((Action)typeof(GameZone).GetMethod("OnTick", BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(z, [n])!)();

// 14. Fill bots (custom game setting). The line-up rule first (pure), then the owner-only lobby setting and its
// message tail, then a real custom zone: both teams filled to five in the line-up, a joining player takes a bot's
// seat, a leaving player's seat is refilled.
{
    string Comp(IEnumerable<C?> cs) { var l = cs.ToList(); return $"{l.Count(c => c == C.Brains)}/{l.Count(c => c == C.Skills)}/{l.Count(c => c == C.Brawn)}"; }
    List<C?> Fill(List<C?> players, int size = 5)
    {
        var bots = new List<C?>();
        while (players.Count + bots.Count < size) bots.Add(BotTeamComp.NextBot(players, bots, size));
        return bots;
    }
    Check(Comp(Fill([])) == "2/1/2", $"an empty team fills 2 brains / 1 skill / 2 brawn ({Comp(Fill([]))})");
    Check(Comp(Fill([C.Skills, C.Skills]).Concat([C.Skills, C.Skills])) == "2/2/1",
        $"two skill players: bots make it 2/2/1 ({Comp(Fill([C.Skills, C.Skills]).Concat([C.Skills, C.Skills]))})");
    List<C?> twoSkillTwoBrawn = [C.Skills, C.Skills, C.Brawn, C.Brawn];
    Check(Comp(Fill(twoSkillTwoBrawn).Concat(twoSkillTwoBrawn)) == "1/2/2",
        $"two skill and two brawn players: the bot is a brain, 1/2/2 ({Comp(Fill(twoSkillTwoBrawn).Concat(twoSkillTwoBrawn))})");
    List<C?> threeBrawn = [C.Brawn, C.Brawn, C.Brawn];
    Check(Comp(Fill(threeBrawn).Concat(threeBrawn)) == "1/1/3", $"three brawn players: bots fill one brain and one skill ({Comp(Fill(threeBrawn).Concat(threeBrawn))})");
    // A full bot team 2/1/2; a skill player joins: the skill bot leaves (2/1/2 kept). A brawn player joins: a brawn bot.
    List<C?> fullBots = [C.Brains, C.Brawn, C.Skills, C.Brains, C.Brawn];
    Check(fullBots[BotTeamComp.BotToRemove([C.Skills], fullBots, 5)] == C.Skills, "a skill player takes the skill bot's seat");
    Check(fullBots[BotTeamComp.BotToRemove([C.Brawn], fullBots, 5)] == C.Brawn && BotTeamComp.BotToRemove([C.Brawn], fullBots, 5) == 4,
        "a brawn player takes a brawn bot's seat (the newest)");
    List<C?> twoSkills = [C.Skills, C.Skills];
    Check(BotTeamComp.LineUp(twoSkills, 5).SequenceEqual(new double[] { 2, 2, 1 }) && BotTeamComp.LineUp([], 5).SequenceEqual(new double[] { 2, 1, 2 }),
        "the line-up preference is 2/1/2, then 2/2/1, then 1/2/2");

    // Hero classes for the fixture heroes and the global hero list the picker reads.
    ((UnitDataPlayer)hero.Data!).Class = CatalogueHelper.BrainsClassKey;
    ((UnitDataPlayer)cogHero.Data!).Class = CatalogueHelper.BrainsClassKey;
    ((UnitDataPlayer)hunterHero.Data!).Class = CatalogueHelper.SkillsClassKey;
    ((UnitDataPlayer)sargeHero.Data!).Class = CatalogueHelper.BrawnClassKey;
    CatalogueHelper.GlobalLogic.AvailableHeroes = [hero.Key, cogHero.Key, hunterHero.Key, sargeHero.Key];

    // The lobby: owner 41 (Team 1). Only the owner may switch it, and only while preparing.
    var custom = new CustomGamePlayerGroup(Stub<IServiceMatchmaker>())
    {
        Password = "", ChatRoom = new ChatRoom(new RoomIdCustomGame { CustomGameId = 77 }, Stub<ISender>()),
        GameInfo = new CustomGameInfo { Id = 77, GameName = "fill", MaxPlayers = 10, Status = CustomGameStatus.Preparing }
    };
    foreach (var id in new uint[] { 41, 42, 43 }) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };
    custom.AddPlayer(41, true, new ProfileData { Nickname = "owner" });
    custom.AddPlayer(43, false, new ProfileData { Nickname = "guest" });   // Team 2
    Check(!custom.UpdateFillBots(43, true) && !custom.GameInfo.FillBots && custom.UpdateFillBots(41, true) && custom.GameInfo.FillBots,
        "only the lobby owner turns fill bots on");
    custom.RemovePlayer(43);

    Check(!custom.UpdateFillBots(43, true, 3) && !custom.UpdateFillBots(41, true, 11) && !custom.UpdateFillBots(41, true, 0)
        && custom.UpdateFillBots(41, true, 3) && custom.GameInfo.BotLimit == 3, "bot limit validates owner and range");
    custom.UpdateFillBots(41, true);
    // The update's message tail: older clients stop after the test-dummies flag; newer ones read BOT1 and the flag.
    var capture = new CaptureSender();
    new ServiceMatchmaker(capture).SendUpdateCustomGame(new CustomGameUpdate
        { TeamCombat = false, TeamKilling = false, TeamSwitching = false, TestDummies = false, FillBots = true });
    var tail = capture.Last!;
    Check(tail.Length >= 10 && BitConverter.ToUInt32(tail, tail.Length - 5) == 0x424F5431u && tail[^1] == 1 &&
          BitConverter.ToUInt32(tail, tail.Length - 10) == 0x44554D31u,
        "the custom game update carries fill bots after the test-dummies flag (BOT1)");

    new ServiceMatchmaker(capture).SendUpdateCustomGame(new CustomGameUpdate
        { TeamCombat = false, TeamKilling = false, TeamSwitching = false, TestDummies = false,
          FillBots = true, BotLimit = 3, BotCapacity = 10 });
    var counted = capture.Last!;
    Check(BitConverter.ToUInt32(counted, counted.Length - 11) == 0x424F5431u && counted[^7] == 1 &&
          BitConverter.ToUInt32(counted, counted.Length - 6) == 0x424F5432u && counted[^2] == 3 && counted[^1] == 10,
        "BOT2 appends the count and capacity after the unchanged BOT1 flag");

    // The match: owner 41 plays Sarge (brawn) on Team 1.
    var fillPlayers = new ConcurrentDictionary<uint, PlayerLobbyState>();
    fillPlayers[41] = new PlayerLobbyState { PlayerId = 41, Team = TeamType.Team1, Hero = sargeHero.Key, Nickname = "owner" };
    var fz = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map, custom, fillPlayers);
    T OnFill<T>(Func<T> body)
    {
        var done = new TaskCompletionSource<T>();
        fz.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    OnFill(() => (Unit)typeof(GameZone).GetMethod("CreatePlayerUnit", Any)!.Invoke(fz, [41u, new ServiceZone(new NullSender())])!);
    var fzd = typeof(GameZone).GetField("_zoneData", Any)!.GetValue(fz)!;
    var fzLobby = (ConcurrentDictionary<uint, PlayerLobbyState>)typeof(GameZone).GetField("_playerLobbyInfo", Any)!.GetValue(fz)!;
    string TeamComp(TeamType team) => Comp(fz.Bots.Where(b => b.Team == team).Select(b => BotTeamComp.ClassOf(fzLobby[b.PlayerId].Hero))
        .Concat(fillPlayers.Values.Where(pl => pl.Team == team && !GameZone.IsBotPlayer(pl.PlayerId)).Select(pl => BotTeamComp.ClassOf(pl.Hero))));
    OnFill(() => { fz.ReconcileFillBots(); return true; });
    Check(fz.Bots.Count(b => b.Team == TeamType.Team1) == 4 && fz.Bots.Count(b => b.Team == TeamType.Team2) == 5,
        $"bots fill both teams to five: Team 1 {fz.Bots.Count(b => b.Team == TeamType.Team1)} bots + the owner, Team 2 {fz.Bots.Count(b => b.Team == TeamType.Team2)}");
    Check(TeamComp(TeamType.Team1) == "2/1/2" && TeamComp(TeamType.Team2) == "2/1/2",
        $"both line-ups are 2 brains / 1 skill / 2 brawn (Team 1 {TeamComp(TeamType.Team1)} with the owner's Sarge, Team 2 {TeamComp(TeamType.Team2)})");
    var team1Heroes = fz.Bots.Where(b => b.Team == TeamType.Team1).Select(b => fzLobby[b.PlayerId].Hero).Append(sargeHero.Key).ToList();
    Check(team1Heroes.Count(h => h == hunterHero.Key) == 1 && team1Heroes.Count(h => h == hero.Key) == 1 && team1Heroes.Count(h => h == cogHero.Key) == 1,
        "bots take heroes nobody on the team plays while the class has one free");

    // Steady: nothing changes on a second pass.
    var before = fz.Bots.Select(b => b.PlayerId).ToHashSet();
    OnFill(() => { fz.ReconcileFillBots(); return true; });
    Check(fz.Bots.Select(b => b.PlayerId).ToHashSet().SetEquals(before), "a full match is left alone");

    // No objective on this map. A destroyed forward spawn clears the selection before the timer expires.
    OnFill(() =>
    {
        var state = (ZoneData)fzd;
        var guest = fz.Bots.First(x => x.Team == TeamType.Team2);
        var unit = (Unit)typeof(GameZone).GetMethod("PlayerUnitOf", Any)!.Invoke(fz, [guest.PlayerId])!;
        var home = state.SpawnPoints.Values.Single(x => x.Team == guest.Team);
        const uint forward = 999;
        state.SpawnPoints.Add(forward, new SpawnPoint { Id = forward, Team = guest.Team, Lock = SpawnPointLockType.Free });
        state.UpdatePlayerSelectedSpawn(guest.PlayerId, forward);
        unit.IsDead = true;
        unit.IsDropped = true;
        state.RemoveSpawn(forward);
        void Tick() => ((Action)typeof(GameZone).GetMethod("OnTick", Any)!.Invoke(fz, [1UL])!)();
        unit.RespawnTime = DateTimeOffset.Now.AddMinutes(1);
        Tick();
        Check(unit.IsDead, "losing a spawn does not bypass the bot respawn timer");
        unit.RespawnTime = DateTimeOffset.Now.AddSeconds(-1);
        state.SpawnPoints[forward].Lock = SpawnPointLockType.Free; // stale entry without a live device
        home.Lock = SpawnPointLockType.ServerBlocked;
        Tick();
        Check(unit.IsDead && state.PlayerSpawnPoints[guest.PlayerId] == null, "no enemy or blocked spawn while all friendly spawns are unavailable");
        home.Lock = SpawnPointLockType.Free;
        Tick();
        Check(!unit.IsDead && unit.RespawnTime == null && state.PlayerSpawnPoints[guest.PlayerId] == home.Id,
            "bot respawns at its available base after its selected device is destroyed");
        Check(Vector3.Distance(unit.Transform.Position, home.Pos) < 4f, "bot actually returns at the friendly spawn");
        state.SpawnPoints.Remove(forward);
        return true;
    });

    // A player joins the lobby mid-match (Team 2, the team with fewer players): a Team 2 bot leaves for them.
    custom.AddPlayer(42, false, new ProfileData { Nickname = "joiner" });
    OnFill(() => { fz.ReconcileFillBots(); return true; });
    Check(fz.Bots.Count(b => b.Team == TeamType.Team2) == 4 && fz.Bots.Count(b => b.Team == TeamType.Team1) == 4 && fz.FillRemoved == 1,
        $"a joining player takes one bot's seat on their team (Team 2 bots {fz.Bots.Count(b => b.Team == TeamType.Team2)}, removed {fz.FillRemoved})");
    // They leave again: the seat is refilled.
    custom.RemovePlayer(42);
    OnFill(() => { fz.ReconcileFillBots(); return true; });
    Check(fz.Bots.Count(b => b.Team == TeamType.Team2) == 5, "a player who leaves is replaced by a bot");

    OnFill(() => {
        typeof(GameZone).GetField("_botNames", Any)!.SetValue(fz, new string[] { "DemoAlias" });
        custom.GameInfo.BotLimit = 1; fz.ReconcileFillBots();
        Check(fz.Bots.Count == 1 && fz.Bots.Single().Team == TeamType.Team2, "one bot balances a solo host");
        custom.GameInfo.BotLimit = 3; fz.ReconcileFillBots();
        Check(fz.Bots.Count == 3 && fz.Bots.Count(x => x.Team == TeamType.Team2) == 2 &&
            fz.Bots.Count(x => x.Name == "[BOT] DemoAlias") == 1, "three total bots balance and never duplicate the sampled name");
        custom.GameInfo.BotLimit = 10; fz.ReconcileFillBots();
        return true;
    });
    // Off: the zone neither adds nor removes.
    custom.GameInfo.FillBots = false;
    custom.AddPlayer(42, false, new ProfileData { Nickname = "joiner" });
    var count = fz.Bots.Count;
    ((ZonePhase)fzd.GetType().GetField("Phase")!.GetValue(fzd)!).PhaseType = ZonePhaseType.Build;
    OnFill(() => { typeof(GameZone).GetMethod("TickFillBots", Any)!.Invoke(fz, []); return true; });
    Check(fz.Bots.Count == count, "with fill bots off, nothing changes");
    custom.GameInfo.FillBots = true;
    // On, through the zone's own per-tick check during the build phase.
    OnFill(() => { typeof(GameZone).GetMethod("TickFillBots", Any)!.Invoke(fz, []); return true; });
    Check(fz.Bots.Count(b => b.Team == TeamType.Team2) == 4, "the per-tick check in the build phase applies it");
    ((ZonePhase)fzd.GetType().GetField("Phase")!.GetValue(fzd)!).PhaseType = ZonePhaseType.Waiting;
    custom.RemovePlayer(42);
    typeof(GameZone).GetField("_lastFillCheck", Any)!.SetValue(fz, 0L);
    OnFill(() => { typeof(GameZone).GetMethod("TickFillBots", Any)!.Invoke(fz, []); return true; });
    Check(fz.Bots.Count(b => b.Team == TeamType.Team2) == 4, "before the build phase (waiting for players to load) it waits");
    OnFill(() => fz.RemoveBots());
}

// 15. Stand-ins. Casual: a player who quits the running match is replaced by a bot with their hero on their team; the
// match stays rated. The player coming back takes their own seat back; a first-time backfill player takes the oldest
// stand-in's seat; a reconnect by someone who never left, or a later reconnect by that backfiller, takes nothing.
// Custom with fill bots: the refilled seat plays the leaver's hero.
{
    var sp = new ConcurrentDictionary<uint, PlayerLobbyState>();
    sp[51] = new PlayerLobbyState { PlayerId = 51, Team = TeamType.Team1, Hero = sargeHero.Key, Nickname = "p51" };
    sp[52] = new PlayerLobbyState { PlayerId = 52, Team = TeamType.Team2, Hero = hunterHero.Key, Nickname = "p52" };
    sp[53] = new PlayerLobbyState { PlayerId = 53, Team = TeamType.Team2, Hero = cogHero.Key, Nickname = "p53" };
    foreach (var id in new uint[] { 51, 52, 53, 54 }) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };
    PlayerQueueData Q(uint id) => new(id, Guid.NewGuid(), new Moserware.Skills.Rating(25, 8), DateTimeOffset.Now, null, mode.Key);
    mode.Ranking = GameRankingType.Friendly;
    var mm = new MatchmakerInitiator(mode, [Q(51)], [Q(52), Q(53)], 5) { GameInstanceId = "bot-standin-fixture" };
    var z = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map, mm, sp);
    T On<T>(Func<T> body)
    {
        var done = new TaskCompletionSource<T>();
        z.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    foreach (var id in new uint[] { 51, 52, 53 })
        On(() => (Unit)typeof(GameZone).GetMethod("CreatePlayerUnit", Any)!.Invoke(z, [id, new ServiceZone(new NullSender())])!);
    var zd = typeof(GameZone).GetField("_zoneData", Any)!.GetValue(z)!;
    void Phase(ZonePhaseType t) => ((ZonePhase)zd.GetType().GetField("Phase")!.GetValue(zd)!).PhaseType = t;
    On(() => { z.BeginBuildPhase(); return true; });
    Phase(ZonePhaseType.Assault);
    var zLobby = (ConcurrentDictionary<uint, PlayerLobbyState>)typeof(GameZone).GetField("_playerLobbyInfo", Any)!.GetValue(z)!;
    Key HeroOf(uint id) => zLobby[id].Hero;
    void Join(uint id) => On(() => { z.JoinedInProgress(id, new ServiceZone(new NullSender())); return true; });

    // 52 (Hunter, Team 2) quits.
    On(() => z.PlayerLeft(52, KickReason.MatchQuit));
    var standIn = z.Bots.SingleOrDefault();
    Check(standIn != null && standIn.Team == TeamType.Team2 && HeroOf(standIn.PlayerId) == hunterHero.Key && z.StandIns[standIn.PlayerId] == 52,
        $"a player who quits is replaced by a bot with their hero on their team ({standIn?.Name}, {standIn?.Team})");
    Check(z.RatedMatch && !z.BotsPlayed, "a stand-in keeps the casual match rated");
    // 53 reconnects (never left): nothing changes.
    Join(53);
    Check(z.Bots.Count == 1, "a reconnect by a player who never left takes no seat");
    // 52 comes back: their stand-in leaves.
    Join(52);
    Check(z.Bots.Count == 0 && z.StandInsReturned == 1, "the player who quit comes back and takes their seat back");

    // 52 quits again; a backfill player (54, not in the original teams) joins Team 2: the stand-in leaves for them.
    On(() => z.PlayerLeft(52, KickReason.MatchQuit));
    Check(z.Bots.Count == 1 && z.StandInsAdded == 2, "quitting again brings the stand-in back");
    mm.AddPlayer(Q(54), TeamType.Team2);
    zLobby[54] = new PlayerLobbyState { PlayerId = 54, Team = TeamType.Team2, Hero = hero.Key, Nickname = "p54" };
    Check(mm.IsPlayerBackfill(54) && !mm.IsPlayerBackfill(52), "54 is a backfill player, 52 is not");
    Join(54);
    Check(z.Bots.Count == 0 && z.StandInsReturned == 2, "a backfill player takes the stand-in's seat");
    // 53 quits; the backfiller reconnects later: it does not take a second seat.
    On(() => z.PlayerLeft(53, KickReason.MatchQuit));
    Check(z.Bots.Count == 1 && HeroOf(z.Bots.Single().PlayerId) == cogHero.Key, "53's stand-in plays 53's hero");
    Join(54);
    Check(z.Bots.Count == 1, "a backfiller's reconnect takes no second seat");
    // Before the match runs (waiting for players), or once it has ended, nobody is replaced.
    On(() => z.RemoveBots());
    Phase(ZonePhaseType.Waiting);
    On(() => z.PlayerLeft(51, KickReason.MatchQuit));
    Check(z.Bots.Count == 0, "no stand-in before the match runs");

    // Custom with fill bots: owner 61 (Sarge) and 62 (Hunter) on Team 1. 62 quits the match and the lobby: the seat
    // is refilled with a Hunter bot, not a line-up pick.
    var fp = new ConcurrentDictionary<uint, PlayerLobbyState>();
    fp[61] = new PlayerLobbyState { PlayerId = 61, Team = TeamType.Team1, Hero = sargeHero.Key, Nickname = "owner" };
    fp[62] = new PlayerLobbyState { PlayerId = 62, Team = TeamType.Team1, Hero = hunterHero.Key, Nickname = "p62" };
    foreach (var id in new uint[] { 61, 62 }) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };
    var custom = new CustomGamePlayerGroup(Stub<IServiceMatchmaker>())
    {
        Password = "", ChatRoom = new ChatRoom(new RoomIdCustomGame { CustomGameId = 78 }, Stub<ISender>()),
        GameInfo = new CustomGameInfo { Id = 78, GameName = "standin", MaxPlayers = 10, Status = CustomGameStatus.Preparing, FillBots = true }
    };
    custom.AddPlayer(61, true, new ProfileData { Nickname = "owner" });
    custom.AddPlayer(62, false, new ProfileData { Nickname = "p62" });
    ((List<CustomGamePlayer>)typeof(CustomGamePlayerGroup).GetField("_players", Any)!.GetValue(custom)!).First(pl => pl.Id == 62).Team = TeamType.Team1;
    var cz = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map, custom, fp);
    T OnC<T>(Func<T> body)
    {
        var done = new TaskCompletionSource<T>();
        cz.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
        return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }
    foreach (var id in new uint[] { 61, 62 })
        OnC(() => (Unit)typeof(GameZone).GetMethod("CreatePlayerUnit", Any)!.Invoke(cz, [id, new ServiceZone(new NullSender())])!);
    var czd = typeof(GameZone).GetField("_zoneData", Any)!.GetValue(cz)!;
    ((ZonePhase)czd.GetType().GetField("Phase")!.GetValue(czd)!).PhaseType = ZonePhaseType.Assault;
    OnC(() => { cz.ReconcileFillBots(); return true; });
    var czLobby = (ConcurrentDictionary<uint, PlayerLobbyState>)typeof(GameZone).GetField("_playerLobbyInfo", Any)!.GetValue(cz)!;
    Check(cz.Bots.Count(b => b.Team == TeamType.Team1) == 3, $"the fill-bots custom starts with 3 bots beside its 2 players on Team 1 ({cz.Bots.Count(b => b.Team == TeamType.Team1)})");
    var hunters = cz.Bots.Count(b => b.Team == TeamType.Team1 && czLobby[b.PlayerId].Hero == hunterHero.Key);
    OnC(() => cz.PlayerLeft(62, KickReason.MatchQuit));
    custom.RemovePlayer(62);
    OnC(() => { cz.ReconcileFillBots(); return true; });
    var newest = cz.Bots.Where(b => b.Team == TeamType.Team1).OrderBy(b => b.PlayerId).Last();
    Check(cz.Bots.Count(b => b.Team == TeamType.Team1) == 4 && czLobby[newest.PlayerId].Hero == hunterHero.Key &&
          cz.Bots.Count(b => b.Team == TeamType.Team1 && czLobby[b.PlayerId].Hero == hunterHero.Key) == hunters + 1,
        $"the refilled seat plays the leaver's Hunter ({newest.Name})");
    OnC(() => cz.RemoveBots());
}

Console.WriteLine($"ALL {checks} CHECKS PASSED");
Environment.Exit(0);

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

public sealed class CaptureSender : ISender
{
    public byte[]? Last;
    public uint? AssociatedPlayerId { get; set; }
    public int SenderCount => 1;
    public void Send(BinaryWriter writer) { writer.Flush(); Last = ((MemoryStream)writer.BaseStream).ToArray(); }
    public void Send(byte[] buffer) { Last = buffer; }
    public void SendExcept(BinaryWriter writer, List<Guid> excluded) { }
    public void Subscribe(Guid id) { }
    public void Unsubscribe(Guid id) { }
    public void UnsubscribeAll() { }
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
