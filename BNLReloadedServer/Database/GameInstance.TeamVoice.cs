using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Service;
using BNLReloadedServer.ServerTypes;

namespace BNLReloadedServer.Database;

public partial class GameInstance
{
    internal static bool VoicePeer(TeamType source, TeamType recipient, bool self, bool spectator) =>
        !self && !spectator && (source is TeamType.Team1 or TeamType.Team2) && source == recipient;

    internal void TeamVoice(uint id, ServiceZone origin, byte[] bytes)
    {
        var zone = Zone;
        zone?.EnqueueAction(() =>
        {
            if (zone != Zone || !_connectedUsers.TryGetValue(id, out var source) ||
                source.LoadStage != ZoneLoadStage.Finished || GameInitiator.IsPlayerSpectator(id) ||
                !_services.TryGetValue(source.Guid, out var services) ||
                !services.TryGetValue(ServiceId.ServiceZone, out var current) || current != origin) return;

            // Only individual match sockets. Broadcast senders also feed replay recordings.
            foreach (var (peer, connection) in _connectedUsers)
            {
                if (connection.LoadStage == ZoneLoadStage.Finished &&
                    VoicePeer(source.Team, connection.Team, peer == id, GameInitiator.IsPlayerSpectator(peer)) &&
                    _services.TryGetValue(connection.Guid, out var target) &&
                    target.TryGetValue(ServiceId.ServiceZone, out var service) && service is ServiceZone listener)
                    listener.SendTeamVoice(id, bytes);
            }
        });
    }
}
