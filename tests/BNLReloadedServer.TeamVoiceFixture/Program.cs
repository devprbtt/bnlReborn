#nullable enable
using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.Channels;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.Service;
using BNLReloadedServer.Servers;
using BNLReloadedServer.ServerTypes;

static void Check(bool ok) { if (!ok) throw new Exception("team voice validation failed"); }
foreach (var a in new[] {TeamType.Team1, TeamType.Team2, TeamType.Neutral})
foreach (var b in new[] {TeamType.Team1, TeamType.Team2, TeamType.Neutral})
{
    Check(GameInstance.VoicePeer(a,b,false,false) == (a != TeamType.Neutral && a == b));
    Check(!GameInstance.VoicePeer(a,b,true,false));
    Check(!GameInstance.VoicePeer(a,b,false,true));
}
var wire = new CaptureSender();
var service = new ServiceZone(wire);
var packet = new byte[320];
packet[319] = 93;
service.SendTeamVoice(42,packet);
Check(!service.AcceptVoice(320,1000) && wire.ToArray().Length==0);
service.SupportsTeamVoice = true;
Check(!service.AcceptVoice(319,1000) && !service.AcceptVoice(321,1000));
for (int i=0;i<4;i++) Check(service.AcceptVoice(320,1000));
Check(!service.AcceptVoice(320,1000) && service.AcceptVoice(320,1040));
service.SendTeamVoice(42,packet);
using var reader = new BinaryReader(new MemoryStream(wire.ToArray()));
Check(reader.Read7BitEncodedInt()==326 && reader.ReadByte()==(byte)ServiceId.ServiceZone);
Check(reader.ReadByte()==131 && reader.ReadUInt32()==42 && reader.ReadBytes(320).SequenceEqual(packet));


// Exercise the production socket reader, dispatcher, relay queue and outgoing frame.
// No microphone or player data is needed.
const BindingFlags privateField = BindingFlags.NonPublic | BindingFlags.Instance;
static T Empty<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
static void Set(object obj, string field, object value) =>
    obj.GetType().GetField(field, privateField)!.SetValue(obj, value);
var match = Empty<GameInstance>();
var zone = Empty<GameZone>();
Set(zone,"_queuedActionSources",new ConcurrentDictionary<MethodInfo,int>());
var queue = Channel.CreateUnbounded<Action>();
typeof(Updater).GetField("_updateActions",privateField)!.SetValue(zone,queue);
Set(match,"<Zone>k__BackingField",zone);
var room = Empty<CustomGamePlayerGroup>();
Set(room,"_lock",Activator.CreateInstance(typeof(System.Threading.Lock))!);
Set(room,"_spectators",new List<uint>{4});
Set(match,"<GameInitiator>k__BackingField",room);
var sessions = new ConcurrentDictionary<Guid,Dictionary<ServiceId,IService>>();
Set(match,"_services",sessions);
var field = typeof(GameInstance).GetField("_connectedUsers",privateField)!;
var users = (IDictionary)Activator.CreateInstance(field.FieldType)!;
field.SetValue(match,users);
var db = DispatchProxy.Create<IRegionServerDatabase,VoiceRegion>();
var proxy = (VoiceRegion)(object)db;
proxy.Match=match;
Databases.SetRegionDatabase(db);
var outputs = new Dictionary<uint,CaptureSender>();
var origin = Guid.NewGuid();
var dispatch = Empty<MatchServiceDispatcher>();
for(uint id=1;id<=6;id++)
{
    var guid = id==1 ? origin : Guid.NewGuid();
    var output = outputs[id] = new CaptureSender{AssociatedPlayerId=id};
    var endpoint = new ServiceZone(output);
    if (id==1) Set(dispatch,"_serviceZone",endpoint);
    endpoint.SupportsTeamVoice = id!=5;
    sessions[guid] = new() { [ServiceId.ServiceZone] = endpoint };
    var connection = RuntimeHelpers.GetUninitializedObject(users.GetType().GenericTypeArguments[1]);
    Set(connection,"<Guid>k__BackingField",guid);
    Set(connection,"<Team>k__BackingField",id==3 ? TeamType.Team2 : TeamType.Team1);
    Set(connection,"<LoadStage>k__BackingField",id==6 ? ZoneLoadStage.None : ZoneLoadStage.Finished);
    users[id]=connection;
}
var socket = new SessionReader(dispatch,"fixture");
byte[] FrameBytes(int count)
{
    using var data = new MemoryStream();
    using var writer = new BinaryWriter(data);
    writer.Write7BitEncodedInt(count+2);
    writer.Write((byte)ServiceId.ServiceZone);
    writer.Write((byte)130);
    writer.Write(packet,0,Math.Min(count,packet.Length));
    if(count>packet.Length) writer.Write((byte)0);
    return data.ToArray();
}
void Feed(byte[] data) => socket.ProcessPacket(data,0,data.Length);
void VerifyFrames(int expected)
{
    while(queue.Reader.TryRead(out var action)) action();
    using var received = new BinaryReader(new MemoryStream(outputs[2].ToArray()));
    for(int i=0;i<expected;i++)
    {
        Check(received.Read7BitEncodedInt()==326 && received.ReadByte()==(byte)ServiceId.ServiceZone);
        Check(received.ReadByte()==131 && received.ReadUInt32()==1 && received.ReadBytes(320).SequenceEqual(packet));
    }
    Check(received.BaseStream.Position==received.BaseStream.Length);
    Check(outputs.Where(k=>k.Key!=2).All(k=>k.Value.ToArray().Length==0));
}
var frame = FrameBytes(320);
Feed(FrameBytes(319));
Feed(FrameBytes(321));
VerifyFrames(0);
Feed(frame);
VerifyFrames(1);
Feed([..frame,..frame]);
VerifyFrames(3);
Feed(frame[..105]);
Feed([..frame[105..],..FrameBytes(319),..FrameBytes(321)]);
VerifyFrames(4);
Console.WriteLine("TEAM_VOICE_OK");

public class VoiceRegion : DispatchProxy
{
    public GameInstance? Match;
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if(method?.Name==nameof(IRegionServerDatabase.GetGameInstance)) return Match;
        throw new NotSupportedException(method?.Name);
    }
}
