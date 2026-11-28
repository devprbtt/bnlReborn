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

Console.WriteLine($"PASS server bots: {checks} checks");
