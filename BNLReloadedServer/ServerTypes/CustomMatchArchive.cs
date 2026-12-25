using BNLReloadedServer.BaseTypes;

namespace BNLReloadedServer.ServerTypes;

public static class CustomMatchArchive
{
    // Capture at build start, excluding spectator slots. Reconnects cannot change eligibility.
    public static uint[]? Roster(List<PlayerLobbyState> players)
    {
        if (players.Count is not (8 or 10)) return null;
        int side = players.Count / 2;
        if (players.Count(p => p.Team == TeamType.Team1) != side ||
            players.Count(p => p.Team == TeamType.Team2) != side ||
            players.Any(p => GameZone.IsBotPlayer(p.PlayerId))) return null;
        var ids = players.Select(p => p.PlayerId).Distinct().ToArray();
        return ids.Length == players.Count ? ids : null;
    }

    public static bool Completed(MatchEndReason reason, bool botsPlayed) =>
        !botsPlayed && reason is MatchEndReason.ObjectivesCompleted or MatchEndReason.ObjectivesDestroyed;
}
