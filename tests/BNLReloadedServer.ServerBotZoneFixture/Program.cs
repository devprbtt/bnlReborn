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
((ServerCatalogue)Databases.Catalogue).Replicate([gear, hero, mode, air, stone, new CardGameMode { Id = "game_mode_custom" },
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
