using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Bots;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;

// Server bots: hero profile rule lookup, route planning on a real MapBinary, and the reserved bot id range that
// keeps bots out of rewards, profiles, currency and ratings.
int checks = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception("FAIL " + name); checks++; Console.WriteLine("PASS " + name); }
var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));

// 1. Profiles: the shipped file, exact perk-variant entries win, other variants inherit their base gear's rules.
BotProfiles.LoadFrom(Path.Combine(root, "BNLReloadedServer/Bots/hero_profiles.json"));
Check(BotProfiles.File.Rules.Count > 60, "shipped hero profile file loads");
var sticky = BotProfiles.For("gear_engineer_caulk_gun_sticky_caulk", 0);
Check(sticky.Count == 2 && sticky.All(r => r.Gear == "gear_engineer_caulk_gun_sticky_caulk") &&
      sticky.Any(r => r.Intent == "attack") && sticky.Any(r => r.Intent == "heal_ally"), "exact perk variant rules replace the base gear's");
var echoPrimary = BotProfiles.For("gear_trondson_sonic_staff_echo_location", 0);
Check(echoPrimary.Count == 1 && echoPrimary[0].Gear == "gear_trondson_sonic_staff" && echoPrimary[0].Intent == "attack",
    "a perk variant without its own primary rule inherits the base gear's");
var echoAlt = BotProfiles.For("gear_trondson_sonic_staff_echo_location", 1);
Check(echoAlt.Count == 1 && echoAlt[0].Max == 11, "a perk variant's own alt rule wins (echo-location pulse radius 11)");
Check(BotProfiles.For("gear_sarge_stone_m60x", 0).Count == 0, "a key that only shares a prefix without '_' does not match");
Check(BotProfiles.For("gear_sarge_stone_m60", 1).Single().Intent == "aim", "alt rules are looked up by fire mode");
// Roly's booster must beat his cannon while the cannon is held: current-gear bonus 1.05 times the 1.2 switch margin.
var booster = BotProfiles.For("gear_roly_tank_ball_rocket", 0).Single();
var cannon = BotProfiles.For("gear_roly_tank_ball_cannon", 0).Single();
Check(booster.Weight > cannon.Weight * 1.05f * 1.2f && booster.Max <= 7f && BotProfiles.For("gear_roly_tank_ball_rocket_baller", 0).Single() == booster,
    "Roly's booster ram outweighs the held cannon within its 2-7 m band (perk variants inherit it)");

// 2. Bot player ids are a reserved range.
Check(GameZone.IsBotPlayer(GameZone.FirstBotPlayerId + 1) && !GameZone.IsBotPlayer(1) && !GameZone.IsBotPlayer(GameZone.FirstBotPlayerId - 1),
    "only the reserved range is treated as a bot");

// 3. Route planning on a real map: floor, a one-block step (jump), and a three-block wall with one gap.
var air = new CardBlock { Id = "block_air", BlockId = 0, Passable = BlockPassableType.Any };
var stone = new CardBlock { Id = "block_stone_fixture", BlockId = 1, Solid = true, Passable = BlockPassableType.None };
((ServerCatalogue)Databases.Catalogue).Replicate(new List<Card> { air, stone });
const int sx = 14, sy = 8, sz = 8;
var raw = new byte[sx * sy * sz * BlockBinary.Size];
void Put(int x, int y, int z) => BitConverter.TryWriteBytes(raw.AsSpan(((x * sy + y) * sz + z) * BlockBinary.Size, 2), (ushort)1);
for (var x = 0; x < sx; x++) for (var z = 0; z < sz; z++) Put(x, 0, z);
for (var z = 0; z < sz; z++) Put(5, 1, z);                      // step: needs a jump
for (var z = 0; z < sz; z++) if (z != 3) for (var y = 1; y <= 3; y++) Put(8, y, z);   // wall with a gap at z=3
var map = new MapBinary(3, raw.Zip(0).ToArray(), new Vector3s(sx, sy, sz), -1, new MapUpdater((_, _) => { }, (_, _) => { }, _ => { }, _ => true));
var grid = new BotGrid(map, TeamType.Team1);
Check(grid.Standable(1, 1, 1) && grid.Standable(5, 2, 1) && !grid.Standable(8, 1, 1) && grid.Standable(8, 1, 3), "cells: floor, step top, wall, gap");
var path = grid.FindPath(new Vector3(1.5f, 1f, 1.5f), new Vector3(11.5f, 1f, 6.5f), 0.8f);
Check(path.Count > 0 && Vector2.Distance(new Vector2(path[^1].Position.X, path[^1].Position.Z), new Vector2(11.5f, 6.5f)) <= 0.8f, "the route reaches the goal");
Check(path.All(w => grid.Standable((int)MathF.Floor(w.Position.X), (int)w.Position.Y, (int)MathF.Floor(w.Position.Z))), "every waypoint is standable");
Check(path.Any(w => w.Up) && path.Any(w => w.Position.Y == 2f), "the route jumps onto the step");
Check(path.Where(w => (int)MathF.Floor(w.Position.X) == 8).All(w => (int)MathF.Floor(w.Position.Z) == 3), "the route crosses the wall only through the gap");
var eye = new Vector3(6.5f, 1f + BotGrid.EyeHeight, 1.5f);
Check(!grid.Visible(eye, new Vector3(11.5f, 2f, 1.5f)) && grid.Visible(eye, new Vector3(7.2f, 2f, 1.5f)), "the wall blocks sight; open ground does not");
Check(grid.FirstBlocked(eye, new Vector3(11.5f, 2f, 1.5f)) is { } wall && MathF.Floor(wall.X) == 8, "a shot along the line stops at the wall");

// 4. Team gates: a gate block passable for its own team only.
var gate = new CardBlock { Id = "block_gate_fixture", BlockId = 2, Solid = true, Passable = BlockPassableType.Ally, HasTeam = true };
((ServerCatalogue)Databases.Catalogue).Replicate(new List<Card> { air, stone, gate });
var gated = raw.ToArray();
var at = ((8 * sy + 1) * sz + 3) * BlockBinary.Size;
BitConverter.TryWriteBytes(gated.AsSpan(at, 2), (ushort)2); gated[at + 5] = 1;           // team-1 gate in the gap (feet)
var at2 = ((8 * sy + 2) * sz + 3) * BlockBinary.Size;
BitConverter.TryWriteBytes(gated.AsSpan(at2, 2), (ushort)2); gated[at2 + 5] = 1;         // and head height
var gatedMap = new MapBinary(3, gated.Zip(0).ToArray(), new Vector3s(sx, sy, sz), -1, new MapUpdater((_, _) => { }, (_, _) => { }, _ => { }, _ => true));
Check(new BotGrid(gatedMap, TeamType.Team1).Standable(8, 1, 3) && !new BotGrid(gatedMap, TeamType.Team2).Standable(8, 1, 3),
    "a team gate is open to its own team and a wall to the other");
var blockedPath = new BotGrid(gatedMap, TeamType.Team2).FindPath(new Vector3(6.5f, 1f, 1.5f), new Vector3(11.5f, 1f, 6.5f), 0.8f);
Check(blockedPath.Count == 0 || Vector2.Distance(new Vector2(blockedPath[^1].Position.X, blockedPath[^1].Position.Z), new Vector2(11.5f, 6.5f)) > 0.8f,
    "the other team cannot route through the gate");

// 4a. Line of fire: shots stop at force fields of either team (ShotHelper / CanPenetrate), though the owning team
// walks through them; force gate entrances pass shots (RaycastHelper.IsGateEntrance).
{
    var own = new BotGrid(gatedMap, TeamType.Team1);
    var from = new Vector3(6.5f, 1f + BotGrid.EyeHeight, 3.5f);
    var to = new Vector3(11.5f, 2f, 3.5f);
    Check(own.Clear(8, 2, 3) && !own.ShotClear(8, 2, 3), "the own-team field is walkable but stops shots");
    Check(!own.Visible(from, to) && own.FirstBlocked(from, to) is { } stop && MathF.Floor(stop.X) == 8,
        "no line of fire through the bot's own force field");
    Check(own.FirstBlockedBody(from, to) == null, "the body (dash) still passes its own force field");
    // Spawn exits: hunting an enemy seen through its own field, the bot used to count the goal as reached and stand in
    // spawn; now it must walk out through the field to get a line of fire.
    var hunt = own.FindPath(new Vector3(6.5f, 1f, 3.5f), to, 1.5f, 20f);
    Check(hunt.Count > 0 && hunt[^1].Position.X > 8f, $"a bot behind its own force field walks out to fire (ends at x={(hunt.Count > 0 ? hunt[^1].Position.X : 0):0.0})");
    var forceGate = new CardBlock { Id = "block_force_gate", BlockId = 3, Solid = true, Passable = BlockPassableType.Ally, HasTeam = true };
    ((ServerCatalogue)Databases.Catalogue).Replicate(new List<Card> { air, stone, gate, forceGate });
    var gateRaw = gated.ToArray();
    BitConverter.TryWriteBytes(gateRaw.AsSpan(at, 2), (ushort)3); BitConverter.TryWriteBytes(gateRaw.AsSpan(at2, 2), (ushort)3);
    var gateMap = new MapBinary(3, gateRaw.Zip(0).ToArray(), new Vector3s(sx, sy, sz), -1, new MapUpdater((_, _) => { }, (_, _) => { }, _ => { }, _ => true));
    Check(new BotGrid(gateMap, TeamType.Team2).Visible(from, to), "a force gate entrance lets shots through");
}

// 4a'. Facing: bot rotations decode on the client (Quaternion.Euler(x, y, z) == ToQuaternion) to the heading the
// bot aims at, all the way round; the generic quaternion encoder mirrored headings past 90 degrees.
{
    var worst = 0f;
    for (var yawDeg = -180; yawDeg <= 180; yawDeg += 15)
    foreach (var pitchDeg in new[] { -30, 0, 20 })
    {
        float yaw = float.DegreesToRadians(yawDeg), pitch = float.DegreesToRadians(pitchDeg);
        var want = new Vector3(MathF.Sin(yaw) * MathF.Cos(pitch), -MathF.Sin(pitch), MathF.Cos(yaw) * MathF.Cos(pitch));
        var seen = Vector3.Transform(Vector3.UnitZ, ZoneTransformHelper.ToQuaternion(ServerBot.BotRotation(yaw, pitch)));
        worst = MathF.Max(worst, float.RadiansToDegrees(MathF.Acos(Math.Clamp(Vector3.Dot(want, seen), -1f, 1f))));
    }
    Check(worst < 0.5f, $"bot facing decodes to its aim in every direction (worst {worst:0.00} deg)");
    var yaw100 = float.DegreesToRadians(100f);
    var old = Vector3.Transform(Vector3.UnitZ, ZoneTransformHelper.ToQuaternion(
        ZoneTransformHelper.ToVector3s(Quaternion.CreateFromYawPitchRoll(yaw100, 0f, 0f))));
    var oldYaw = float.RadiansToDegrees(MathF.Atan2(old.X, old.Z));
    Check(MathF.Abs(oldYaw - 100f) > 90f, $"the old encoder really mirrored a 100 deg heading (seen {oldYaw:0} deg)");
}

// 4b. Build placement: the client's floor-placement rules, on the same map.
var wallDevice = new CardDevice { Id = "device_fixture_block", AttachFloor = true, FullBlock = true };
var tallUnit = new CardUnit { Id = "unit_fixture_tall_device", Size = new Vector3s(1, 2, 1) };
bool NoUnit(int x, int y, int z) => false;
Check(BotBuilder.CanPlaceOnFloor(map, wallDevice, stone, 1, 1, 1, NoUnit), "a block can go on the floor");
Check(!BotBuilder.CanPlaceOnFloor(map, wallDevice, stone, 5, 1, 1, NoUnit), "not inside a solid block");
Check(!BotBuilder.CanPlaceOnFloor(map, wallDevice, stone, 1, 3, 1, NoUnit), "not floating (air below)");
Check(!BotBuilder.CanPlaceOnFloor(map, wallDevice, stone, 1, 1, 1, (x, y, z) => x == 1 && y == 1 && z == 1), "not where a unit stands");
Check(BotBuilder.CanPlaceOnFloor(map, wallDevice, tallUnit, 1, 1, 1, NoUnit), "a two-high device fits under open sky");
var ceiling = raw.ToArray();
BitConverter.TryWriteBytes(ceiling.AsSpan(((2 * sy + 2) * sz + 2) * BlockBinary.Size, 2), (ushort)1);   // a block at head height over (2,1,2)
var ceilingMap = new MapBinary(3, ceiling.Zip(0).ToArray(), new Vector3s(sx, sy, sz), -1, new MapUpdater((_, _) => { }, (_, _) => { }, _ => { }, _ => true));
Check(BotBuilder.CanPlaceOnFloor(ceilingMap, wallDevice, stone, 2, 1, 2, NoUnit) && !BotBuilder.CanPlaceOnFloor(ceilingMap, wallDevice, tallUnit, 2, 1, 2, NoUnit),
    "a two-high device needs its headroom; a block does not");
var ground = new CardBlock { Id = "block_grounded_fixture", BlockId = 3, Solid = true, Passable = BlockPassableType.None, Grounded = true };
((ServerCatalogue)Databases.Catalogue).Replicate(new List<Card> { air, stone, gate, ground });
var groundedRaw = raw.ToArray();
BitConverter.TryWriteBytes(groundedRaw.AsSpan(((3 * sy + 0) * sz + 3) * BlockBinary.Size, 2), (ushort)3);
var groundedMap = new MapBinary(3, groundedRaw.Zip(0).ToArray(), new Vector3s(sx, sy, sz), -1, new MapUpdater((_, _) => { }, (_, _) => { }, _ => { }, _ => true));
Check(!BotBuilder.CanPlaceOnFloor(groundedMap, wallDevice, stone, 3, 1, 3, NoUnit) && BotBuilder.CanPlaceOnFloor(groundedMap, wallDevice, stone, 4, 1, 3, NoUnit),
    "nothing builds on a 'grounded' block");
Check(BotBuilder.GroundAt(grid, 1, 1, 4, 10, out var gy1) && gy1 == 1 && BotBuilder.GroundAt(grid, 5, 1, 0, 10, out var gy5) && gy5 == 2,
    "ground search finds the floor and the step top");

// 5. Aim: the bot's per-shot hit rate on enemy heroes matches recorded human players by distance.
// Human numbers: tests/BNLReloadedServer.ReplayAccuracy over 32 recorded public matches (2026-10-29 cache), Sarge M60
// primary, per cast: attempts = casts whose first bullet leaves within 6 degrees of an enemy hero, hit = that hero damaged within 1.5 s.
// Simulation: the bot's own aim tracker, bloom and scatter on 50 ms server ticks against a strafing 1x2x1 hero.
var m60Cone = new ConeOfFire { Angle = 1f, MaxBloom = 2f, ResetDelay = 0.2f, ResetSpeed = 15f };
(float Rate, int Attempts) SimulateAim(AimProfile profile, float lo, float hi, ConeOfFire cone, float bloomPerShot, float attackTime,
    MultipleBullets? bullets, float speed, float radius, int seed)
{
    var random = new Random(seed);
    int attempts = 0, hits = 0;
    var eye = new Vector3(0f, BotGrid.EyeHeight, 0f);
    var half = new Vector3(0.5f + radius, 1f + radius, 0.5f + radius);
    for (var episode = 0; episode < 1500; episode++)
    {
        var tracker = new BotAimTracker();
        var bloom = new BotBloom();
        var target = new object();
        var d = lo + (float)random.NextDouble() * (hi - lo);
        var p = new Vector3(0f, 0f, d);
        var targetSpeed = random.NextDouble() < 0.2 ? 0f : random.NextDouble() < 0.5 ? 3.25f : 6.5f;
        var lateral = random.NextDouble() < 0.5 ? 1f : -1f;
        var flip = 0.4f + (float)random.NextDouble() * 0.8f;
        var selfMoving = random.NextDouble() < 0.7;
        float clock = 0f, nextShot = ServerBot.ReactionSeconds;
        const float dt = 0.05f;
        for (var tick = 0; tick < 40; tick++)
        {
            clock += dt;
            if (clock >= flip) { lateral = -lateral; flip = clock + 0.4f + (float)random.NextDouble() * 0.8f; }
            var v = new Vector3(lateral * targetSpeed, 0f, 0f);
            p += v * dt;
            var mid = p + Vector3.UnitY;
            var distance = Vector3.Distance(eye, mid);
            tracker.Update(random, profile, target, profile.Sigma(distance, selfMoving, targetSpeed > 0f), dt);
            bloom.Update(cone, clock, dt, selfMoving, false);
            if (clock < nextShot) continue;
            var flight = distance / speed;
            var dirs = BotAim.Fire(random, profile, Vector3.Normalize(profile.AimPoint(mid, v, flight) - eye), tracker, bloom, cone,
                bloomPerShot, bullets, distance, clock);
            if (dirs == null) continue;
            nextShot = clock + attackTime;
            // Per cast, as the replay tool counts: an attempt when the first bullet leaves within 6 degrees of the
            // target, a hit when any bullet lands.
            var arrived = mid + v * flight;
            if (MathF.Acos(Math.Clamp(Vector3.Dot(dirs[0], Vector3.Normalize(mid - eye)), -1f, 1f)) * 180f / MathF.PI >= 6f) continue;
            attempts++;
            if (dirs.Any(dir => BotAim.SegmentHitsBox(eye, eye + dir * (distance + 5f), arrived, half, out _))) hits++;
        }
    }
    return (attempts == 0 ? 0f : (float)hits / attempts, attempts);
}
(float Lo, float Hi, float Human)[] humanM60 = [(0f, 10f, 0.76f), (10f, 20f, 0.37f), (20f, 35f, 0.19f), (35f, 60f, 0.12f)];
if (Environment.GetEnvironmentVariable("BOT_AIM_SWEEP") is { } sweep)
{
    // BOT_AIM_SWEEP="base,close;base,close;..." prints each candidate's bands (fitting aid).
    foreach (var candidate in sweep.Split(';'))
    {
        var parts = candidate.Split(',').Select(x => float.Parse(x, System.Globalization.CultureInfo.InvariantCulture)).ToArray();
        var profile = AimProfile.Human with { Base = parts[0], Close = parts[1], Lag = parts[2], Discipline = parts[3] };
        Console.WriteLine($"{candidate}: " + string.Join(" | ", humanM60.Select(b =>
            $"{b.Lo}-{b.Hi}m bot {100 * SimulateAim(profile, b.Lo, b.Hi, m60Cone, 0.3f, 0.15f, null, 400f, 0.02f, 7).Rate:0}% human {100 * b.Human:0}%")));
    }
}
foreach (var band in humanM60)
{
    var (rate, n) = SimulateAim(AimProfile.Human, band.Lo, band.Hi, m60Cone, 0.3f, 0.15f, null, 400f, 0.02f, 7);
    Console.WriteLine($"  M60 {band.Lo}-{band.Hi} m: bot {100 * rate:0.0}% of {n}, human {100 * band.Human:0}%");
    Check(MathF.Abs(rate - band.Human) <= 0.07f, $"M60 bot hit rate at {band.Lo}-{band.Hi} m is within 7 points of human players");
}
// Held out (not fitted): Kira's Uzi primary, two bullets per cast, a wider bloom.
(float Lo, float Hi, float Human)[] humanUzi = [(10f, 20f, 0.45f), (20f, 35f, 0.30f), (35f, 60f, 0.18f)];
var uziCone = new ConeOfFire { Angle = 1f, MaxBloom = 8.5f, ResetDelay = 0.2f, ResetSpeed = 15f };
foreach (var band in humanUzi)
{
    var (rate, n) = SimulateAim(AimProfile.Human, band.Lo, band.Hi, uziCone, 0.175f, 0.2f, new MultipleBullets { Count = 2 }, 400f, 0.02f, 11);
    Console.WriteLine($"  Uzi (held out) {band.Lo}-{band.Hi} m: bot {100 * rate:0.0}% of {n}, human {100 * band.Human:0}%");
    Check(MathF.Abs(rate - band.Human) <= 0.15f, $"held-out Uzi hit rate at {band.Lo}-{band.Hi} m is within 15 points of human players");
}
// The old model (fixed 2.2 deg + extras, no bloom) was far better than people up close; keep the gate able to fail.
var perfect = AimProfile.Human with { Base = 0f, Close = 0f, SelfMoving = 0f, TargetMoving = 0f, Flick = 0f, Lead = 1f, Lag = 0f };
Check(SimulateAim(perfect, 10f, 20f, m60Cone, 0.3f, 0.15f, null, 400f, 0.02f, 7).Rate > humanM60[1].Human + 0.2f,
    "an aimbot profile fails the human band (the gate can fail)");

Console.WriteLine($"PASS server bots: {checks} checks");
