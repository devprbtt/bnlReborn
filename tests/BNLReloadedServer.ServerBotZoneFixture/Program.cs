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
var pad = new CardBlock { Id = "block_bounce_fixture", BlockId = 2, Passable = BlockPassableType.Any, Transparent = true, Special = new BlockSpecialBounce { BounceForce = 11.5f } };
((ServerCatalogue)Databases.Catalogue).Replicate([gear, hero, mode, air, stone, pad, new CardGameMode { Id = "game_mode_custom" },
    new CardMatch { Id = "fixture_match", Data = new MatchDataShieldCapture() }, new CardGlobalLogic { Id = "global_logic" }]);
((UnitDataPlayer)hero.Data!).Gears = [gear.Key];

var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var id in new[] { 1u, 3u })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = id == 1 ? TeamType.Team1 : TeamType.Team2, Hero = hero.Key, Nickname = "fixture" };
var dbPlayers = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
foreach (var id in players.Keys) dbPlayers[id] = new PlayerData { PlayerId = id, Role = PlayerRole.User };

// 48 x 8 x 48, stone floor at y = 0.
const int sx = 48, sy = 8, sz = 48;
var raw = new byte[sx * sy * sz * BlockBinary.Size];
for (var x = 0; x < sx; x++)
for (var z = 0; z < sz; z++)
    BitConverter.TryWriteBytes(raw.AsSpan(((x * sy + 0) * sz + z) * BlockBinary.Size, 2), (ushort)1);
BitConverter.TryWriteBytes(raw.AsSpan(((24 * sy + 1) * sz + 6) * BlockBinary.Size, 2), (ushort)2);   // a bounce pad at (24, 1, 6)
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

// 5. A bounce pad on its hunting route launches it.
OnZone(() => { Place(botUnit, new Vector3(24.5f, 1f, 3.5f)); Place(enemy, new Vector3(24.5f, 1f, 40.5f)); return true; });
var padPeak = 0f; var shovedAtPad = bot.Shoved;
for (var i = 0; i < 30; i++) { Run(0.05f); padPeak = MathF.Max(padPeak, botUnit.Transform.Position.Y); }
Check(bot.Shoved > shovedAtPad && padPeak > 3f, $"walking onto a bounce pad launches it (peak y {padPeak:0.0})");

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
