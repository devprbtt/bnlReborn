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
Console.WriteLine("TEAM_VOICE_OK");
