// The F10 Debug Console sends typed text through ServiceDebug MessageExecute as one string. "add_bot <hero> [1|2]"
// and "remove_bots" must reach the match with the hero and team split into separate arguments, for admins only.
using System.Collections.Concurrent;
using System.Reflection;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;

const BindingFlags Any = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
int checks = 0;
void Check(bool condition, string name) { if (!condition) throw new Exception("FAIL " + name); checks++; Console.WriteLine("PASS " + name); }

var players = (ConcurrentDictionary<uint, PlayerData>)typeof(PlayerDatabase).GetField("_players", Any)!.GetValue(Databases.PlayerDatabase)!;
players[1] = new PlayerData { PlayerId = 1, Role = PlayerRole.Admin };
players[2] = new PlayerData { PlayerId = 2, Role = PlayerRole.User };

var calls = new List<(uint player, string command, string[] args)>();
var instance = DispatchProxy.Create<IGameInstance, RecordingInstance>();
((RecordingInstance)(object)instance).Calls = calls;
var inMatch = new HashSet<uint>();
var region = DispatchProxy.Create<IRegionServerDatabase, RegionStub>();
((RegionStub)(object)region).Instance = id => id is { } p && inMatch.Contains(p) ? instance : null;
Databases.SetRegionDatabase(region);

(byte status, string text) Run(uint player, string typed)
{
    var sender = new CaptureSender { AssociatedPlayerId = player };
    using var stream = new MemoryStream();
    using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, true))
    {
        writer.Write((byte)0);    // MessageExecute
        writer.Write((ushort)7);  // rpc id
        writer.Write(typed);
    }
    stream.Position = 0;
    new ServiceDebug(sender).Receive(new BinaryReader(stream));
    var reply = new BinaryReader(new MemoryStream(sender.Packets.Single()));
    reply.ReadByte(); reply.ReadByte();
    if (reply.ReadUInt16() != 7) throw new Exception("rpc id not echoed");
    return (reply.ReadByte(), reply.ReadString());
}

var outside = Run(1, "add_bot unit_hero_sarge_stone 2");
Check(outside.status == 255 && outside.text.Contains("custom game") && calls.Count == 0, "outside a match the admin is told to join one: " + outside.text);

inMatch.Add(1); inMatch.Add(2);
var user = Run(2, "add_bot unit_hero_sarge_stone");
Check(user.status == 255 && user.text == "Admin role required" && calls.Count == 0, "non-admin refused");

foreach (var bad in new[] { "add_bot", "add_bot a 1 extra" })
{
    var usage = Run(1, bad);
    Check(usage.status == 255 && usage.text.StartsWith("Usage") && calls.Count == 0, "usage error for '" + bad + "'");
}

var added = Run(1, "add_bot   unit_hero_sarge_stone   2 ");
Check(added.status == 0 && added.text.StartsWith("requested unit_hero_sarge_stone 2"), "add_bot replies requested: " + added.text);
Check(calls.Count == 1 && calls[0].player == 1 && calls[0].command == "add_bot" && calls[0].args.SequenceEqual(["unit_hero_sarge_stone", "2"]), "hero and team reach the match as two arguments");

Run(1, "add_bot unit_hero_tony");
Check(calls.Count == 2 && calls[1].args.SequenceEqual(["unit_hero_tony"]), "team is optional");

var removed = Run(1, "remove_bots");
Check(removed.status == 0 && calls.Count == 3 && calls[2].command == "remove_bots" && calls[2].args.Length == 0, "remove_bots forwarded with no arguments");

var other = Run(1, "spawn_supply");
Check(other.status == 0 && calls.Count == 3, "other console commands unchanged");

Console.WriteLine("ALL " + checks + " CHECKS PASSED");

public class RegionStub : DispatchProxy
{
    public Func<uint?, IGameInstance?> Instance = _ => null;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "GetGameInstance") return Instance((uint?)args![0]);
        var type = method?.ReturnType;
        return type == null || type == typeof(void) ? null : type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

public class RecordingInstance : DispatchProxy
{
    public List<(uint player, string command, string[] args)> Calls = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method?.Name == "DebugZoneCommand")
            Calls.Add(((uint)args![0]!, (string)args[1]!, ((IReadOnlyList<string>)args[2]!).ToArray()));
        var type = method?.ReturnType;
        return type == null || type == typeof(void) ? null : type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}

public sealed class CaptureSender : ISender
{
    public uint? AssociatedPlayerId { get; set; }
    public int SenderCount => 1;
    public List<byte[]> Packets = [];
    public void Send(BinaryWriter writer) => Packets.Add(((MemoryStream)writer.BaseStream).ToArray());
    public void Send(byte[] buffer) => Packets.Add(buffer);
    public void SendExcept(BinaryWriter writer, List<Guid> excluded) => Send(writer);
    public void Subscribe(Guid id) { }
    public void Unsubscribe(Guid id) { }
    public void UnsubscribeAll() { }
}
