namespace BNLReloadedServer.ServerTypes;

// Deliberate public projection: no Steam IDs, sessions, IPs, role, or private profile fields.
public record PublicHomeSnapshot(int Schema, string Scope, string GeneratedAt, PublicHomePlayer[] Players)
{
    public string Season { get; init; } = Database.StaticMapWeather.WinterActive(DateTimeOffset.UtcNow) ? "winter" : "regular";
    public PublicPlaySnapshot? Play { get; init; }
    public static string Classify(bool spectator, bool custom, bool game, bool queue) =>
        spectator ? "spectating" : custom ? "custom" : game ? "game" : queue ? "queue" : "menu";
}
public record PublicHomePlayer(uint Id, string Name, string Activity)
{
    // Optional detail keeps the five schema-1 activity values valid for older clients.
    public string? Detail { get; init; }

    public static PublicHomePlayer Create(uint id, string name, bool spectator, bool custom,
        bool queued, bool editing, string? mode, bool started)
    {
        var activity = PublicHomeSnapshot.Classify(spectator, custom, mode != null, queued);
        string? detail = spectator ? (started ? "spectating_game" : "spectating_lobby")
            : mode != null ? (started ? mode : "match_lobby")
            : custom ? "custom_lobby"
            : queued ? null
            : editing ? "map_editor" : null;
        return new(id, name, activity) { Detail = detail };
    }
}

public record PublicPlaySnapshot(long ServerTime, PublicQueuePlayer[] Queue, PublicMatch[] Matches, PublicMap[] FriendlyMaps, PublicMap[] RankedMaps)
{
    public PublicMap[] Friendly5v5Maps { get; init; } = [];
    public int MapPreferencesVersion { get; init; } = MapPreferences.Version;
}
public record PublicQueuePlayer(uint Id, string Name, long JoinedAt, string Mode, bool InDeathmatch = false, int? Mmr = null) { public bool HasMmr => Mmr.HasValue; }
public record PublicMatch(string Id, string Name, string MapId, long StartedAt, PublicMatchPlayer[] Team1, PublicMatchPlayer[] Team2);
public record PublicMatchPlayer(uint Id, string Name, int Mmr);
public record PublicMap(string Id, string Name);
