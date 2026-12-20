using System.Net;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Service;
using Moserware.Skills;

namespace BNLReloadedServer.Database;

public interface IMasterServerDatabase
{
    public List<RegionInfo> GetRegionServers();
    public bool AddRegionServer(string id, string host, RegionGuiInfo regionGuiInfo);
    public bool RemoveRegionServer(string id);
    public bool SetRegionPlayerCount(string id, int playerCount);
    public int GetRegionPlayerCount(string id);
    public RegionInfo? GetRegionServer(string id);
    public Task<PlayerData> AddPlayer(ulong steamId, string playerName, string region);
    public Task<PlayerData?> GetPlayer(ulong steamId);
    public Task<PlayerData?> GetPlayer(uint playerId);
    public Task RecordPlayerIp(uint playerId, IPAddress? address);
    public Task<DateTimeOffset?> GetLastOnline(uint playerId);
    public Task SaveLastOnline(uint playerId, DateTimeOffset lastOnline);
    public Task<List<uint>> GetChatMutes(uint playerId);
    public Task SetChatMute(uint playerId, uint targetId, bool muted);
    public Task<List<PlayerIpRecord>> GetIpsForPlayer(uint playerId);
    public Task<List<PlayerIpRecord>> GetPlayersForIp(string ip);
    public Task<List<string>> GetNicknamesForIp(string ip, int limit);
    public Task<bool> SetRegionForPlayer(uint playerId, string region);
    public Task<bool> SetUsernameForPlayer(uint playerId, string username);
    public Task<bool> SetLookingForFriendsForPlayer(uint playerId, bool lookingForFriends);
    public Task<bool> SetLastPlayedForPlayer(uint playerId, Key hero);
    public Task<bool> SetBadgesForPlayer(uint playerId, Dictionary<BadgeType, List<Key>> badges);
    public Task<bool> SetLoadoutForPlayer(uint playerId, Key hero, LobbyLoadout loadout);
    public Task<bool> SetNewMatchDataForPlayer(EndMatchResults endMatchResults);
    public Task StoreCompletedMatch(CompletedMatchRecord match);
    public Task<List<ArchivedMatchRecord>> GetPlayerCompletedMatches(uint playerId,int limit,long? before);
    public Task<List<ArchivedMatchRecord>> GetCompletedMatches(int limit, long? before);
    public Task<ArchivedMatchDetail?> GetCompletedMatch(string matchId);
    public ServerTypes.QueuePriorityStore QueuePriority { get; }
    public Task<ReputationView?> GetReputation(uint playerId);
    public Task<LifetimeProfileStats> GetLifetimeProfileStats(uint playerId);
    public Task<CasualHeroBanSummary> GetCasualHeroBans(long since);
    public Task<PlayerLeaderboard> GetPlayerLeaderboard(PlayerLeaderboardStat stat, bool recentOnly, int offset = 0, int limit = PlayerStatLeaderboards.Limit);
    public Task<T> WithTrophies<T>(Func<SQLite.SQLiteConnection, T> action);
    public Task<bool> SetNewRatings(List<uint> winners, List<uint> losers, HashSet<uint> excluded, bool ranked = false);
    public Task<LeagueSeasonView> GetLeagueSeason();
    public Task<LeaguePlayerView> GetLeaguePlayer(uint playerId);
    public Task<bool> SetFriends(uint receiverId, uint senderId, bool accepted);
    public Task<bool> SetFriendRequest(uint receiverId, uint senderId);
    public Task<ProfileData> GetProfileData(uint playerId);
    public Task<List<SearchResult>> GetSearchResults(string pattern);
    public Task<List<SearchResult>> FindPlayersByName(string name);
    public Task<List<SearchResult>> GetSearchResults(List<uint> playerIds);
    public Task<List<SearchResult>> GetSearchResults(List<ulong> steamIds);
    public Task<List<LeagueLeaderboardRecord>> GetLeaderboard();
    public Task<MasterServerDatabase.LeagueStandingsPage> GetLeagueStandings(int offset, int limit);
    public Task<Dictionary<Key, List<TtLeaderboardRecord>>> GetTimeTrialLeaderboard();
    public Task<List<PlayerData>> GetAllPlayersAsync();
    public Task<bool> UpdatePlayerAsync(uint playerId, PlayerData updated);
    public Task<List<InventoryGrantRecord>> GetInventoryGrants(uint playerId);
    public Task<CardShopItem?> MarkShopItemSeen(uint playerId, Key key);
    public Task<InventoryChange> GrantItem(uint playerId, string itemId, string grantedBy, string? note);
    public Task<PurchaseResult> PurchaseShopItem(uint playerId, Key shopItem, bool real);
    public Task<WeaponSkinChange> SetWeaponSkin(uint playerId, Key characterSkin, Key weaponSkin);
    public Task<WeaponSkinChange> SetWeaponSkins(uint playerId, Key characterSkin, IReadOnlyList<Key> weaponSkins);
    public Task<InventoryChange> RevokeItem(uint playerId, string itemId);

}
