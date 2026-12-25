using BNLReloadedServer.Database;
using BNLReloadedServer.Servers;

namespace BNLReloadedServer.Service;

public partial class ServiceZone
{
    internal bool SupportsTeamVoice { get; set; }
    internal const int VoiceBytes = 320; // 40 ms of 8 kHz mu-law
    private long _nextVoice;

    internal bool AcceptVoice(int count, long now)
    {
        if (!SupportsTeamVoice || count != VoiceBytes || now < _nextVoice - 120) return false;
        _nextVoice = Math.Max(now, _nextVoice) + 40;
        return true;
    }

    private void ReceiveTeamVoice(BinaryReader reader)
    {
        if (sender.AssociatedPlayerId is not uint id ||
            SessionReader.RemainingInFrame(reader) != VoiceBytes ||
            !AcceptVoice(VoiceBytes, Environment.TickCount64) || GameInstance is not GameInstance match) return;
        var bytes = reader.ReadBytes(VoiceBytes);
        if (bytes.Length == VoiceBytes) match.TeamVoice(id, this, bytes);
    }

    internal void SendTeamVoice(uint id, byte[] bytes)
    {
        if (!SupportsTeamVoice || bytes.Length != VoiceBytes) return;
        using var writer = CreateWriter();
        writer.Write((byte)131);
        writer.Write(id);
        writer.Write(bytes);
        sender.Send(writer);
    }
}
