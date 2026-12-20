using System.Collections.Concurrent;
using System.Net;
using System.Text;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ControlPanel;
using BNLReloadedServer.Logging;
using BNLReloadedServer.Service;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.ProtocolHelpers;
using Moserware.Skills;
using SQLite;

namespace BNLReloadedServer.Database;

public class MasterServerDatabase : IMasterServerDatabase
{
    private sealed class SchemaColumn { public string Name { get; set; } = string.Empty; }
    // Region servers register on their session thread and deregister from disconnect teardown,
    // while the control panel and login enumerate the list: every touch goes through the lock,
    // and callers get a copy so they cannot enumerate it while it is being edited.
    private readonly List<RegionInfo> _regionServers = [];
    private readonly Lock _regionServersLock = new();
    private readonly ConcurrentDictionary<string, int> _regionPlayerCounts = new();
    private readonly SQLiteAsyncConnection _playerDb;
    public QueuePriorityStore QueuePriority { get; }

    private readonly SemaphoreSlim _asyncLock = new(1, 1);

    public MasterServerDatabase()
    {
        _playerDb = new SQLiteAsyncConnection(Databases.PlayerDatabaseFile);
        _playerDb.CreateTableAsync<PlayerRecord>().Wait();
        _playerDb.CreateTableAsync<PlayerIpRecord>().Wait();
        _playerDb.CreateTableAsync<PlayerPresenceRecord>().Wait();
        ChatMuteStore.EnsureSchema(_playerDb).GetAwaiter().GetResult();
        _playerDb.CreateTableAsync<ArchivedMatchRecord>().Wait();
        _playerDb.CreateTableAsync<ArchivedMatchTeamRecord>().Wait();
        _playerDb.CreateTableAsync<ArchivedMatchPlayerRecord>().Wait();
        _playerDb.CreateTableAsync<ArchivedMatchPlayerDeviceRecord>().Wait();
        _playerDb.CreateTableAsync<ArchivedMatchPresenceRecord>().Wait();
        _playerDb.CreateTableAsync<ArchivedMatchDeviceRecord>().Wait();
        _playerDb.CreateTableAsync<ArchivedMatchPerkRecord>().Wait();
        EnsureMatchArchiveColumns().Wait();
        _playerDb.RunInTransactionAsync(MmrLedger.CreateTables).Wait();
        _playerDb.RunInTransactionAsync(Reputation.CreateTables).Wait();
        _playerDb.CreateTableAsync<QueueSkip>().Wait();
        QueuePriority = new QueuePriorityStore(_playerDb);
        foreach(var ban in _playerDb.Table<MmrQueuePenalty>().ToListAsync().Result)
            MmrQueueGuard.Ban(ban.PlayerId,ban.Until);
        _playerDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS IX_MatchPlayers_Player ON MatchPlayers(player_id)").Wait();
        _playerDb.ExecuteAsync("CREATE INDEX IF NOT EXISTS IX_MatchPresences_Player ON MatchPresences(player_id)").Wait();
        _playerDb.CreateTableAsync<InventoryGrantRecord>().Wait();
        _playerDb.CreateTableAsync<ShopPurchaseRecord>().Wait();
        _playerDb.CreateTableAsync<WeaponSkinSelectionRecord>().Wait();
        WeaponSkinSelections.Load(_playerDb.Table<WeaponSkinSelectionRecord>().ToListAsync().Result);
        _playerDb.CreateTableAsync<SeenShopItemRecord>().Wait();
        ShopNewItems.Load(_playerDb.Table<SeenShopItemRecord>().ToListAsync().Result);
        _playerDb.CreateTableAsync<TrophyRecord>().Wait();
        _playerDb.CreateTableAsync<PlayerTrophyRecord>().Wait();
        _playerDb.CreateTableAsync<TrophyShowcaseRecord>().Wait();
        _playerDb.CreateTableAsync<LeagueSeasonRecord>().Wait();
        _playerDb.CreateTableAsync<LeagueStandingRecord>().Wait();
        _playerDb.CreateTableAsync<LeaguePlayerRecord>().Wait();
        _playerDb.CreateTableAsync<LeagueResultRecord>().Wait();
        _playerDb.CreateTableAsync<AppliedMigrationRecord>().Wait();
        _playerDb.CreateTableAsync<CasualHeroBanRecord>().Wait();
        CasualHeroBans.Recorder = ban => _playerDb.InsertAsync(ban).ContinueWith(t =>
        {
            if (t.IsFaulted) Log.Error(LogCat.Match, "Casual ban could not be stored", t.Exception!);
        });
        BackfillRankEligibility().Wait();
        ImportLegacyPrivateSkinGrants().Wait();
        GrantSaleSkinsToExistingAccounts().Wait();
        ResetProgressionForScoreXp().Wait();
        _playerDb.RunInTransactionAsync(HeroMilestoneRewards.InstallAndBackfill).Wait();
        var grants = _playerDb.Table<InventoryGrantRecord>().ToListAsync().Result;
        PlayerInventory.Load(grants);
        ReportGrantsWithoutPrivateCards(grants);
        _playerDb.RunInTransactionAsync(db => LeaderboardTrophies.InstallArt(db,
            Path.Combine(AppContext.BaseDirectory, "LeaderboardTrophies"), Databases.TrophyImagesFolderPath,
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())).Wait();
        var pendingMmr = _playerDb.Table<MmrInbox>().ToListAsync().Result;
        foreach(var pending in pendingMmr)
            foreach(var player in MmrLedger.Decode(pending.Payload).Players) MmrQueueGuard.Reserve(player.PlayerId,pending.MatchId);
        AdvanceLeague().Wait();
        // Seasons end at midnight UTC on the first of the month; check every minute.
        _leagueTimer = new Timer(_ => AdvanceLeague().ContinueWith(t =>
        {
            if (t.IsFaulted) Log.Error(LogCat.Player, "League season update failed", t.Exception!);
        }), null, TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(1));
        _mmrRecoveryTimer = new Timer(_ => RecoverMmr().ContinueWith(t =>
        { if(t.IsFaulted)Log.Error(LogCat.Player,"MMR recovery failed",t.Exception!); }),null,TimeSpan.FromSeconds(1),TimeSpan.FromSeconds(30));
    }

    private readonly Timer _leagueTimer;
    private long _nextDecayCheck;
    private readonly Timer _mmrRecoveryTimer;
    private int _recoveringMmr;
    private async Task RecoverMmr()
    {
        if(Interlocked.Exchange(ref _recoveringMmr,1)!=0)return;
        try
        {
            var pending=await _playerDb.Table<MmrInbox>().ToListAsync();
            foreach(var item in pending.Select(p=>MmrLedger.Decode(p.Payload)).OrderBy(p=>p.EndedAt))
                try {await StoreCompletedMatch(item);}
                catch(Exception ex){Log.Error(LogCat.Player,"Pending MMR settlement needs operator review",ex);}
        }
        finally{Interlocked.Exchange(ref _recoveringMmr,0);}
    }

    /// <summary>Opens the first season or closes an ended one (rewards and soft reset), then refreshes every badge.</summary>
    private async Task AdvanceLeague()
    {
        await _asyncLock.WaitAsync();
        List<LeagueClose> closed = [];
        HashSet<uint> decayed = [];
        try
        {
            long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            if (now >= _nextDecayCheck)
            {
                await _playerDb.RunInTransactionAsync(db => decayed = MmrDecay.Apply(db, now));
                _nextDecayCheck = now + 3600000L;
            }
            var records = await _playerDb.Table<PlayerRecord>().ToListAsync() ?? [];
            var hidden = records.ToDictionary(r => r.PlayerId, r => new Rating(r.RatingMean, r.RatingDeviation));
            if (decayed.Count > 0)
            {
                SetLadderFrom(records);
                Databases.PlayerDatabase.SetRatings(hidden.Where(pair => decayed.Contains(pair.Key))
                    .ToDictionary(pair => pair.Key, pair => pair.Value));
            }
            long ranked = CatalogueHelper.ModeRanked.Key.Hash, casual = CatalogueHelper.ModeFriendly.Key.Hash;
            await _playerDb.RunInTransactionAsync(db =>
            {
                // Only built for the very first season, which seeds established players.
                Dictionary<uint, int>? rated = null;
                int RatedMatches(uint playerId)
                {
                    rated ??= db.Query<RatedCount>("SELECT p.player_id AS PlayerId, COUNT(*) AS Matches FROM MatchPlayers p JOIN Matches m ON m.id = p.match_id " +
                        "WHERE m.game_mode_key IN (?, ?) GROUP BY p.player_id", ranked, casual).ToDictionary(r => (uint)r.PlayerId, r => r.Matches);
                    return rated.GetValueOrDefault(playerId);
                }
                closed = LeagueSeasons.Advance(db, DateTimeOffset.UtcNow, RatedMatches, hidden);
                LeagueSeasons.Refresh(db);
                ReconcileLeaderboardTrophies(db);
            });
        }
        finally
        {
            _asyncLock.Release();
        }
        foreach (var season in closed)
        {
            Log.Info(LogCat.Player, $"League season {season.Season} closed: {season.Results.Count(r => r.Rank != null)} ranked, {season.Rewards.Count} trophies awarded");
        }
        if (decayed.Count > 0 || closed.Count > 0)
            foreach (var playerId in LeagueSeasons.Snapshot.Keys)
                Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate { League = LeagueRanker.Derive(playerId) });
    }

    private static void ReconcileLeaderboardTrophies(SQLiteConnection db)
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        long[] modes = [CatalogueHelper.ModeRanked.Key.Hash, CatalogueHelper.ModeFriendly.Key.Hash];
        var boards = PlayerStatLeaderboards.ReadAll(db, false, now, modes, includeAllLeaders: true,
            casualModeKey: CatalogueHelper.ModeFriendly.Key.Hash);
        var winners = PlayerStatLeaderboards.StatNames.ToDictionary(p => p.Key,
            p => boards[p.Value].Rows.Where(r => r.Rank == 1).Select(r => r.PlayerId).ToHashSet());
        winners["league"] = LeagueSeasons.Snapshot.Values.Where(s => s.Rank == 1).Select(s => s.PlayerId).ToHashSet();
        LeaderboardTrophies.Reconcile(db, winners, now);
    }

    private sealed class RatedCount { public long PlayerId { get; set; } public int Matches { get; set; } }

    public async Task<LeagueSeasonView> GetLeagueSeason()
    {
        LeagueSeasonView result = null!;
        await _playerDb.RunInTransactionAsync(db => result = LeagueSeasons.SeasonView(db));
        return result;
    }

    public async Task<LeaguePlayerView> GetLeaguePlayer(uint playerId)
    {
        LeaguePlayerView result = null!;
        await _playerDb.RunInTransactionAsync(db => result = LeagueSeasons.PlayerView(db, playerId));
        return result;
    }

    // A grant whose card is missing means the catalogue was not published before this server started: logins would
    // then strip those skins from saved loadouts. The "<3>" prefix makes journald record the line at error priority,
    // which the deploy health gate treats as a failed start and rolls back. A grant on a still-public card changes
    // nothing (everyone owns public cards) and is expected while a sale's grants wait for its catalogue publish.
    private static void ReportGrantsWithoutPrivateCards(IEnumerable<InventoryGrantRecord> grants)
    {
        var items = grants.Select(g => g.Item).Distinct().ToList();
        var missing = items.Where(item => Catalogue.Key(item).GetCard<Card>() == null).ToList();
        var stillPublic = items.Where(item => Catalogue.Key(item).GetCard<Card>() is { Scope: not ScopeType.Private }).ToList();
        if (stillPublic.Count > 0)
            Log.Warn(LogCat.Catalogue, $"Inventory grants name cards that are still public: {string.Join(", ", stillPublic)}");
        if (missing.Count == 0) return;
        var message = $"Inventory grants name items missing from the catalogue: {string.Join(", ", missing)}";
        Log.Error(LogCat.Catalogue, message);
        Console.Error.WriteLine("<3>" + message);
    }

    private const string LegacySkinGrantMigration = "private_skin_grants_file_v1";
    internal const string ScoreProgressionResetMigration = "score_progression_reset_v1";

    /// <summary>
    /// Once: every account and every hero back to level 1 with no XP. Levels were faked (accounts started at 6,
    /// heroes at 15, to pass level requirements) and earned by minutes played; from here XP is action score.
    /// </summary>
    private async Task ResetProgressionForScoreXp()
    {
        var count = await ResetProgression(_playerDb, PlayerProgression.WriteByteRecord(CatalogueHelper.GetDefaultProgression()));
        if (count is { } reset) Log.Info(LogCat.Player, $"Reset progression of {reset} players to level 1 for score-based XP");
    }

    /// <summary>Writes <paramref name="reset"/> as every account's progression, once; null when already applied.</summary>
    internal static async Task<int?> ResetProgression(SQLiteAsyncConnection playerDb, byte[] reset)
    {
        if (await playerDb.FindAsync<AppliedMigrationRecord>(ScoreProgressionResetMigration) != null) return null;
        var now = DateTimeOffset.UtcNow;
        var count = 0;
        await playerDb.RunInTransactionAsync(db =>
        {
            count = db.Execute("UPDATE Users SET progression = ?", reset);
            db.Insert(new AppliedMigrationRecord { Name = ScoreProgressionResetMigration, AppliedAt = now });
        });
        return count;
    }

    // The skins the old grant file could name, and the account the old code always treated as their owner.
    private static readonly string[] LegacyPrivateSkins = ["skin_hunter_arctic_wolf_private", "skin_boxer_demon_private"];

    internal const string SaleSkinOwnersMigration = "skin_sale_owners_v1";
    /// <summary>
    /// Skins every account owned while they were public, put on sale (private, 10,000 Gold) on 2026-10-29: the accounts
    /// existing then keep them through a grant; later accounts buy them. Snow Globe Vander was never public.
    /// </summary>
    internal static readonly string[] SaleSkins = ["skin_hunter_arctic_wolf_private", "skin_boxer_demon_private", "skin_abe_christmas"];
    private const ulong LegacyRecoveryOwnerSteamId = 76561197990315750;

    /// <summary>
    /// Moves ownership from the retired per-skin JSON file into InventoryGrants once. Recorded as applied so a
    /// later revoke is not undone by the file on the next start; the file itself is left untouched.
    /// </summary>
    private async Task ImportLegacyPrivateSkinGrants()
    {
        if (await _playerDb.FindAsync<AppliedMigrationRecord>(LegacySkinGrantMigration) != null) return;

        var path = Environment.GetEnvironmentVariable("BNL_PRIVATE_SKIN_GRANTS_PATH") is { Length: > 0 } configured
            ? configured
            : Path.Combine(Databases.ConfigsFolderPath, "private_skin_grants.json");
        var owners = LegacyPrivateSkins.ToDictionary(skin => skin, _ => new HashSet<ulong> { LegacyRecoveryOwnerSteamId });
        if (File.Exists(path))
        {
            // A malformed file must stop the start rather than silently import nothing and mark itself done.
            var document = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, string[]>>(await File.ReadAllTextAsync(path)) ?? [];
            foreach (var (skin, steamIds) in document)
            {
                if (!owners.TryGetValue(skin, out var set)) continue;
                foreach (var value in steamIds)
                    if (ulong.TryParse(value, out var steamId) && steamId != 0) set.Add(steamId);
            }
        }

        var now = DateTimeOffset.UtcNow;
        var imported = new List<string>();
        var unresolved = new List<string>();
        await _playerDb.RunInTransactionAsync(db =>
        {
            foreach (var (skin, steamIds) in owners)
            foreach (var steamId in steamIds)
            {
                var player = db.Table<PlayerRecord>().FirstOrDefault(p => p.SteamId == steamId);
                if (player == null)
                {
                    unresolved.Add($"{skin}:{steamId}");
                    continue;
                }

                db.Execute("INSERT OR IGNORE INTO InventoryGrants (player_id, item, granted_at, granted_by, note) VALUES (?, ?, ?, ?, ?)",
                    player.PlayerId, skin, now, "migration", $"imported from {Path.GetFileName(path)}");
                imported.Add($"{skin}:{player.PlayerId}");
            }

            db.Insert(new AppliedMigrationRecord { Name = LegacySkinGrantMigration, AppliedAt = now });
        });

        Log.Info(LogCat.Player, $"Imported {imported.Count} legacy private skin grants [{string.Join(", ", imported)}]" +
                          (unresolved.Count > 0 ? $"; no account for [{string.Join(", ", unresolved)}]" : string.Empty));
    }

    /// <summary>Grants SaleSkins to every existing account once, before inventories load (recorded as applied).</summary>
    private async Task GrantSaleSkinsToExistingAccounts()
    {
        if (await _playerDb.FindAsync<AppliedMigrationRecord>(SaleSkinOwnersMigration) != null) return;
        var granted = 0; var accounts = 0;
        await _playerDb.RunInTransactionAsync(db =>
        {
            (accounts, granted) = GrantSaleSkins(db, DateTimeOffset.UtcNow);
            db.Insert(new AppliedMigrationRecord { Name = SaleSkinOwnersMigration, AppliedAt = DateTimeOffset.UtcNow });
        });
        Log.Info(LogCat.Player, $"Granted the skins put on sale to {accounts} existing accounts ({granted} new grants: {string.Join(", ", SaleSkins)})");
    }

    /// <summary>Every account gets each of SaleSkins it lacks; returns the accounts and the grants written.</summary>
    internal static (int Accounts, int Granted) GrantSaleSkins(SQLiteConnection db, DateTimeOffset now)
    {
        var players = db.Table<PlayerRecord>().Select(p => p.PlayerId).ToList();
        var granted = 0;
        foreach (var playerId in players)
        foreach (var skin in SaleSkins)
            granted += db.Execute("INSERT OR IGNORE INTO InventoryGrants (player_id, item, granted_at, granted_by, note) VALUES (?, ?, ?, ?, ?)",
                playerId, skin, now, "migration", "owned while public; kept when it went on sale");
        return (players.Count, granted);
    }

    public async Task<List<InventoryGrantRecord>> GetInventoryGrants(uint playerId) =>
        await _playerDb.Table<InventoryGrantRecord>().Where(g => g.PlayerId == playerId).OrderBy(g => g.GrantedAt).ToListAsync();

    public async Task<InventoryChange> GrantItem(uint playerId, string itemId, string grantedBy, string? note) =>
        await ChangeInventory(playerId, itemId, async () =>
            await _playerDb.ExecuteAsync(
                "INSERT OR IGNORE INTO InventoryGrants (player_id, item, granted_at, granted_by, note) VALUES (?, ?, ?, ?, ?)",
                playerId, itemId, DateTimeOffset.UtcNow, grantedBy, note) > 0, InventoryChange.Granted);

    public async Task<InventoryChange> RevokeItem(uint playerId, string itemId) =>
        await ChangeInventory(playerId, itemId, async () =>
            await _playerDb.ExecuteAsync("DELETE FROM InventoryGrants WHERE player_id = ? AND item = ?", playerId, itemId) > 0,
            InventoryChange.Revoked);

    /// <summary>
    /// Buys a shop item card: the balance check, the deduction, the grants and the receipt commit together, so a
    /// failed or repeated purchase can neither take currency without granting nor grant without paying.
    /// </summary>
    public async Task<PurchaseResult> PurchaseShopItem(uint playerId, Key shopItem, bool real)
    {
        if (shopItem.GetCard<CardShopItem>() is not { } item) return PurchaseResult.UnknownItem;
        var grants = ShopPurchases.Grants(item);
        if (!item.AvailableInShop || grants.Count == 0 || ShopPurchases.Price(item, real, DateTime.UtcNow) is not { } price)
            return PurchaseResult.NotForSale;

        PlayerRecord? record;
        await _asyncLock.WaitAsync();
        try
        {
            record = await _playerDb.Table<PlayerRecord>().Where(p => p.PlayerId == playerId).FirstOrDefaultAsync();
            if (record == null) return PurchaseResult.UnknownPlayer;
            var missing = grants.Where(card => !PlayerInventory.Owns(playerId, card.Key)).ToList();
            if (missing.Count == 0) return PurchaseResult.AlreadyOwned;
            var column = ShopPurchases.Column(real);
            var paid = false;
            await _playerDb.RunInTransactionAsync(db =>
            {
                // Conditional on the stored balance, not the one read above.
                if (db.Execute($"UPDATE Users SET {column} = {column} - ? WHERE id = ? AND {column} >= ?", price, playerId, price) != 1) return;
                var now = DateTimeOffset.UtcNow;
                foreach (var card in missing)
                    db.Execute("INSERT OR IGNORE INTO InventoryGrants (player_id, item, granted_at, granted_by, note) VALUES (?, ?, ?, ?, ?)",
                        playerId, card.Id, now, "shop", item.Id);
                db.Insert(new ShopPurchaseRecord
                {
                    PlayerId = playerId, ShopItem = item.Id!, Currency = real ? CurrencyType.Real : CurrencyType.Virtual,
                    Price = price, Items = string.Join(",", missing.Select(card => card.Id)), PurchasedAt = now
                });
                paid = true;
            });
            if (!paid) return PurchaseResult.InsufficientFunds;
            var owned = await _playerDb.Table<InventoryGrantRecord>().Where(g => g.PlayerId == playerId).ToListAsync();
            PlayerInventory.Set(playerId, owned.Select(g => g.Item));
            record = await _playerDb.Table<PlayerRecord>().Where(p => p.PlayerId == playerId).FirstAsync();
        }
        finally
        {
            _asyncLock.Release();
        }

        Databases.PlayerDatabase.RefreshInventory(playerId);
        Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate { Currency = PlayerCurrency.Balance(record.Gold, record.Platinum) });
        Log.Info(LogCat.Player, $"Player {playerId} bought {item.Id} for {price} {(real ? "Platinum" : "Gold")}");
        return PurchaseResult.Purchased;
    }

    /// <summary>
    /// Records that a player opened a new shop item (MessageMarkItemAsShown): it stops being one of their NewItems.
    /// Returns the item recorded, or null when the key names nothing new in the shop or it was already seen.
    /// </summary>
    public async Task<CardShopItem?> MarkShopItemSeen(uint playerId, Key key)
    {
        if (ShopNewItems.Resolve(key) is not { Id: { } id } item || !ShopNewItems.Remember(playerId, id)) return null;
        await _playerDb.ExecuteAsync("INSERT OR IGNORE INTO PlayerSeenShopItems (player_id, shop_item, seen_at) VALUES (?, ?, ?)",
            playerId, id, DateTimeOffset.UtcNow);
        return item;
    }

    /// <summary>Saves (or clears, with Key.None) a single weapon skin for one character skin: the whole list becomes it.</summary>
    public Task<WeaponSkinChange> SetWeaponSkin(uint playerId, Key characterSkin, Key weaponSkin) =>
        SetWeaponSkins(playerId, characterSkin, weaponSkin == Key.None ? [] : [weaponSkin]);

    /// <summary>Saves (or clears, with an empty list) the weapon skins a player wears with one character skin.</summary>
    public async Task<WeaponSkinChange> SetWeaponSkins(uint playerId, Key characterSkin, IReadOnlyList<Key> weaponSkins)
    {
        weaponSkins = weaponSkins.Distinct().ToList();
        var change = WeaponSkinSelections.Validate(playerId, characterSkin, weaponSkins);
        if (change is not (WeaponSkinChange.Set or WeaponSkinChange.Cleared)) return change;
        var character = characterSkin.GetCard<CardSkin>()!.Id!;
        await _asyncLock.WaitAsync();
        try
        {
            if (change == WeaponSkinChange.Cleared)
                await _playerDb.ExecuteAsync("DELETE FROM PlayerWeaponSkins WHERE player_id = ? AND character_skin = ?", playerId, character);
            else
                await _playerDb.ExecuteAsync("INSERT INTO PlayerWeaponSkins (player_id, character_skin, weapon_skin) VALUES (?, ?, ?) " +
                    "ON CONFLICT(player_id, character_skin) DO UPDATE SET weapon_skin = excluded.weapon_skin",
                    playerId, character, WeaponSkinSelections.Ids(weaponSkins));
            WeaponSkinSelections.Remember(playerId, characterSkin, weaponSkins);
        }
        finally
        {
            _asyncLock.Release();
        }
        return change;
    }

    private async Task<InventoryChange> ChangeInventory(uint playerId, string itemId, Func<Task<bool>> write, InventoryChange done)
    {
        // Granting needs a real private card; revoking must still work after the card left the catalogue or went public.
        if (done == InventoryChange.Granted)
        {
            var card = Catalogue.Key(itemId).GetCard<Card>();
            if (card == null) return InventoryChange.UnknownItem;
            if (!PlayerInventory.RequiresGrant(card)) return InventoryChange.PublicItem;
        }

        await _asyncLock.WaitAsync();
        try
        {
            if (await _playerDb.Table<PlayerRecord>().Where(p => p.PlayerId == playerId).CountAsync() == 0)
                return InventoryChange.UnknownPlayer;
            if (!await write()) return InventoryChange.Unchanged;

            var owned = await _playerDb.Table<InventoryGrantRecord>().Where(g => g.PlayerId == playerId).ToListAsync();
            PlayerInventory.Set(playerId, owned.Select(g => g.Item));
        }
        finally
        {
            _asyncLock.Release();
        }

        Databases.PlayerDatabase.RefreshInventory(playerId);
        return done;
    }

    private async Task EnsureMatchArchiveColumns()
    {
        var playerColumns = await _playerDb.QueryAsync<SchemaColumn>("PRAGMA table_info(MatchPlayers)");
        if (!playerColumns.Any(column => column.Name.Equals("starting_rating_mean", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPlayers ADD COLUMN starting_rating_mean REAL");
        if (!playerColumns.Any(column => column.Name.Equals("rating_delta", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPlayers ADD COLUMN rating_delta REAL");
        if (!playerColumns.Any(column => column.Name.Equals("starting_rating_deviation", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPlayers ADD COLUMN starting_rating_deviation REAL");
        if (!playerColumns.Any(column => column.Name.Equals("rating_deviation_delta", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPlayers ADD COLUMN rating_deviation_delta REAL");
        if (!playerColumns.Any(column => column.Name.Equals("raw_stats", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPlayers ADD COLUMN raw_stats BLOB");
        if (!playerColumns.Any(column => column.Name.Equals("accolades", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPlayers ADD COLUMN accolades BLOB");
        if (!playerColumns.Any(column => column.Name.Equals("score_breakdown", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPlayers ADD COLUMN score_breakdown TEXT");
        if (!playerColumns.Any(column => column.Name.Equals("healing_breakdown", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPlayers ADD COLUMN healing_breakdown TEXT");
        var presenceColumns = await _playerDb.QueryAsync<SchemaColumn>("PRAGMA table_info(MatchPresences)");
        if (!presenceColumns.Any(column => column.Name.Equals("team_slot", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE MatchPresences ADD COLUMN team_slot INTEGER NOT NULL DEFAULT 0");
        var matchColumns = await _playerDb.QueryAsync<SchemaColumn>("PRAGMA table_info(Matches)");
        if (!matchColumns.Any(column => column.Name.Equals("end_reason", StringComparison.OrdinalIgnoreCase)))
            await _playerDb.ExecuteAsync("ALTER TABLE Matches ADD COLUMN end_reason INTEGER NOT NULL DEFAULT 0");
    }

    public async Task StoreCompletedMatch(CompletedMatchRecord match)
    {
        if(match.RatingVersion == PersonalMmr.Version && PersonalMmr.Public(match.GameModeKey))
        {
            // INSERT OR IGNORE freezes the first payload; retries cannot rewrite a settlement.
            await _playerDb.ExecuteAsync("INSERT OR IGNORE INTO MmrInbox (MatchId,Payload) VALUES (?,?)",match.MatchId,MmrLedger.Encode(match));
        }
        await _asyncLock.WaitAsync();
        try
        {
            if(match.RatingVersion == PersonalMmr.Version && PersonalMmr.Public(match.GameModeKey))
            {
                if(await _playerDb.FindAsync<MmrMatchSettlement>(match.MatchId) is {} committed)
                {
                    await PublishMmrMatch(MmrLedger.Decode(committed.Payload));
                    return;
                }
                var inbox=await _playerDb.FindAsync<MmrInbox>(match.MatchId);
                match=MmrLedger.Decode(inbox.Payload);
            }
            // Rating updates are received just before the completed-match message on the same
            // region connection. Sharing their lock makes these values the post-update rating,
            // rather than a timing-dependent later profile read.
            var previousPlayers = await _playerDb.Table<ArchivedMatchPlayerRecord>()
                .Where(player => player.MatchId == match.MatchId).ToListAsync();
            var previousByPlayer = previousPlayers.ToDictionary(player => (uint)player.PlayerId);
            var playerIds = match.Players.Select(player => player.PlayerId).Distinct().ToList();
            var currentRatings = (await _playerDb.Table<PlayerRecord>()
                    .Where(player => playerIds.Contains(player.PlayerId)).ToListAsync())
                .ToDictionary(player => player.PlayerId);
            foreach (var player in match.Players)
            {
                // A retransmission must retain the delta originally recorded for this match;
                // deriving it again after later games would be wrong.
                if (previousByPlayer.GetValueOrDefault(player.PlayerId)?.RatingDelta is double recordedDelta)
                    player.RatingDelta = recordedDelta;
                else if (player.StartingRatingMean is double startingRating &&
                         currentRatings.TryGetValue(player.PlayerId, out var currentRating))
                    player.RatingDelta = currentRating.RatingMean - startingRating;
                if (previousByPlayer.GetValueOrDefault(player.PlayerId)?.RatingDeviationDelta is double recordedDeviationDelta)
                    player.RatingDeviationDelta = recordedDeviationDelta;
                else if (player.StartingRatingDeviation is double startingDeviation &&
                         currentRatings.TryGetValue(player.PlayerId, out var currentDeviationRating))
                    player.RatingDeviationDelta = currentDeviationRating.RatingDeviation - startingDeviation;
            }

            await _playerDb.RunInTransactionAsync(db =>
            {
                Reputation.Apply(db, match);
                MmrLedger.Apply(db, match, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), MmrReferenceFile.ForMatch(db,match));
                // A region can retransmit after losing its master connection. Replacing the complete
                // aggregate makes the operation idempotent without leaving stale child rows behind.
                var oldPresenceIds = db.Table<ArchivedMatchPresenceRecord>()
                    .Where(p => p.MatchId == match.MatchId).Select(p => p.Id).ToList();
                foreach (var presenceId in oldPresenceIds)
                {
                    db.Execute("DELETE FROM MatchPresenceDevices WHERE presence_id = ?", presenceId);
                    db.Execute("DELETE FROM MatchPresencePerks WHERE presence_id = ?", presenceId);
                }
                db.Execute("DELETE FROM MatchPresences WHERE match_id = ?", match.MatchId);
                db.Execute("DELETE FROM MatchPlayers WHERE match_id = ?", match.MatchId);
                db.Execute("DELETE FROM MatchPlayerDevices WHERE match_id = ?", match.MatchId);
                db.Execute("DELETE FROM MatchTeams WHERE match_id = ?", match.MatchId);

                db.InsertOrReplace(new ArchivedMatchRecord
                {
                    Id = match.MatchId,
                    MapKey = match.MapKey.Hash,
                    GameModeKey = match.GameModeKey.Hash,
                    StartedAt = (long)match.StartedAt,
                    EndedAt = (long)match.EndedAt,
                    Winner = (int)match.Winner,
                    EndReason = (int)match.EndReason
                });
                foreach (var team in match.Teams) db.Insert(new ArchivedMatchTeamRecord
                {
                    MatchId = match.MatchId,
                    Team = (int)team.Team,
                    IsWinner = team.IsWinner,
                    CubesAtStart = team.CubesAtStart,
                    CubesRemaining = team.CubesRemaining,
                    BaseDestroyed = team.BaseDestroyed
                });
                foreach (var player in match.Players)
                {
                    using var statStream = new MemoryStream();
                    using (var writer = new BinaryWriter(statStream, System.Text.Encoding.UTF8, true))
                        writer.WriteMap(player.Stats, writer.WriteByteEnum, writer.Write);
                    using var rawStatStream = new MemoryStream();
                    using (var writer = new BinaryWriter(rawStatStream, System.Text.Encoding.UTF8, true))
                        writer.WriteMap(player.RawStats, writer.WriteByteEnum, writer.Write);
                    db.Insert(new ArchivedMatchPlayerRecord
                    {
                        MatchId = match.MatchId,
                        PlayerId = player.PlayerId,
                        Nickname = player.Nickname,
                        SquadId = player.SquadId?.ToString(),
                        WasInitial = player.WasInitial,
                        WasBackfiller = player.WasBackfiller,
                        IsWinner = player.IsWinner,
                        StartingRatingMean = player.StartingRatingMean,
                        StartingRatingDeviation = player.StartingRatingDeviation,
                        RatingDelta = player.RatingDelta,
                        RatingDeviationDelta = player.RatingDeviationDelta,
                        TotalScore = player.TotalScore,
                        Stats = statStream.ToArray(),
                        ScoreBreakdown = player.ScoreBreakdown == null ? null : System.Text.Json.JsonSerializer.Serialize(player.ScoreBreakdown),
                        HealingBreakdown = player.HealingBreakdown == null ? null : System.Text.Json.JsonSerializer.Serialize(player.HealingBreakdown),
                        RawStats = rawStatStream.ToArray(),
                        Accolades = ArchivedAccolades.Write(player.Accolades, player.BestStreak)
                    });
                    foreach (var (deviceKey, counts) in player.DeviceStats) db.Insert(new ArchivedMatchPlayerDeviceRecord
                    {
                        MatchId = match.MatchId, PlayerId = player.PlayerId, DeviceKey = deviceKey.Hash,
                        Placed = counts.Placed, Destroyed = counts.Destroyed
                    });
                    foreach (var presence in player.Presences)
                    {
                        var row = new ArchivedMatchPresenceRecord
                        {
                            MatchId = match.MatchId,
                            PlayerId = player.PlayerId,
                            Sequence = presence.Sequence,
                            TeamSlot = presence.TeamSlot,
                            JoinedAt = (long)presence.JoinedAt,
                            LeftAt = (long?)presence.LeftAt,
                            JoinKind = (int)presence.JoinKind,
                            LeaveKind = (int?)presence.LeaveKind,
                            Team = (int)presence.Team,
                            HeroKey = presence.HeroKey.Hash,
                            SkinKey = presence.SkinKey.Hash
                        };
                        db.Insert(row);
                        foreach (var device in presence.Devices) db.Insert(new ArchivedMatchDeviceRecord
                        {
                            PresenceId = row.Id,
                            Slot = device.Key,
                            DeviceKey = device.Value.Hash,
                            DeviceLevel = presence.DeviceLevels.GetValueOrDefault(device.Value)
                        });
                        for (var slot = 0; slot < presence.Perks.Count; slot++) db.Insert(new ArchivedMatchPerkRecord
                        {
                            PresenceId = row.Id,
                            Slot = slot,
                            PerkKey = presence.Perks[slot].Hash
                        });
                    }
                }
            });
            if(match.RatingVersion == PersonalMmr.Version) await PublishMmrMatch(match);
            await _playerDb.RunInTransactionAsync(ReconcileLeaderboardTrophies);
            lock (_leaderboardCache) _leaderboardCache.Clear();
        }
        finally
        {
            _asyncLock.Release();
        }
    }

    private async Task PublishMmrMatch(CompletedMatchRecord match)
    {
        var ids=match.Players.Select(p=>p.PlayerId).ToList();
        await RefreshLadder();
        var refreshed=await _playerDb.Table<PlayerRecord>().Where(p=>ids.Contains(p.PlayerId)).ToListAsync();
        Databases.PlayerDatabase.SetRatings(refreshed.ToDictionary(p=>p.PlayerId,p=>new Rating(p.RatingMean,p.RatingDeviation)));
        var penalties=await _playerDb.Table<MmrQueuePenalty>().Where(p=>ids.Contains(p.PlayerId)).ToListAsync();
        await _playerDb.RunInTransactionAsync(db=> { LeagueSeasons.Refresh(db); db.Delete<MmrInbox>(match.MatchId); });
        foreach(var ban in penalties) MmrQueueGuard.Ban(ban.PlayerId,ban.Until);
        foreach(var id in ids) MmrQueueGuard.Release(id,match.MatchId);
    }

    public async Task<ReputationView?> GetReputation(uint playerId)
    {
        ReputationView? result = null;
        await _playerDb.RunInTransactionAsync(db => {
            if (db.Find<PlayerRecord>(playerId) != null) result = Reputation.Read(db, playerId);
        });
        return result;
    }

    public async Task<LifetimeProfileStats> GetLifetimeProfileStats(uint playerId)
    {
        LifetimeProfileStats result = null!;
        await _playerDb.RunInTransactionAsync(db => result = LifetimeProfileStats.Read(db, playerId));
        return result;
    }

    public async Task<CasualHeroBanSummary> GetCasualHeroBans(long since) =>
        CasualHeroBans.Summarize(await _playerDb.Table<CasualHeroBanRecord>().Where(b => b.BannedAt >= since).ToListAsync(), since);

    /// <summary>Runs one trophy operation (Database/Trophies.cs) in a transaction on the player database.</summary>
    public async Task<T> WithTrophies<T>(Func<SQLiteConnection, T> action)
    {
        T result = default!;
        await _playerDb.RunInTransactionAsync(db => result = action(db));
        return result;
    }

    // Public and unauthenticated: one archive pass per stat and period per minute at most.
    private static readonly TimeSpan LeaderboardCacheTime = TimeSpan.FromSeconds(60);
    private readonly Dictionary<(PlayerLeaderboardStat, bool), (DateTimeOffset At, PlayerLeaderboard Board)> _leaderboardCache = [];

    /// <summary>One page of a stat board. The whole ranking is cached; offset 0, limit 100 is the original response.</summary>
    public async Task<PlayerLeaderboard> GetPlayerLeaderboard(PlayerLeaderboardStat stat, bool recentOnly,
        int offset = 0, int limit = PlayerStatLeaderboards.Limit) =>
        (await GetFullPlayerLeaderboard(stat, recentOnly)).Page(Math.Max(0, offset), Math.Clamp(limit, 1, PlayerStatLeaderboards.MaxPage));

    private async Task<PlayerLeaderboard> GetFullPlayerLeaderboard(PlayerLeaderboardStat stat, bool recentOnly)
    {
        lock (_leaderboardCache)
            if (_leaderboardCache.TryGetValue((stat, recentOnly), out var cached) && DateTimeOffset.UtcNow - cached.At < LeaderboardCacheTime)
                return cached.Board;
        long[] modes = [CatalogueHelper.ModeRanked.Key.Hash, CatalogueHelper.ModeFriendly.Key.Hash];
        PlayerLeaderboard result = null!;
        await _playerDb.RunInTransactionAsync(db =>
            result = PlayerStatLeaderboards.Read(db, stat, recentOnly, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), modes,
                CatalogueHelper.ModeFriendly.Key.Hash, int.MaxValue));
        lock (_leaderboardCache) _leaderboardCache[(stat, recentOnly)] = (DateTimeOffset.UtcNow, result);
        return result;
    }

    public Task<List<ArchivedMatchRecord>> GetPlayerCompletedMatches(uint playerId,int limit,long? before)
    {
        return MatchHistoryArchiveLinker.GetPageAsync(_playerDb,playerId,limit,before);
    }

    public async Task<List<ArchivedMatchRecord>> GetCompletedMatches(int limit, long? before)
    {
        var query = _playerDb.Table<ArchivedMatchRecord>();
        if (before.HasValue) query = query.Where(match => match.EndedAt < before.Value);
        return await query.OrderByDescending(match => match.EndedAt).Take(Math.Clamp(limit, 1, 100)).ToListAsync();
    }

    public async Task<ArchivedMatchDetail?> GetCompletedMatch(string matchId)
    {
        var match = await _playerDb.FindAsync<ArchivedMatchRecord>(matchId);
        if (match == null) return null;
        var teams = await _playerDb.Table<ArchivedMatchTeamRecord>().Where(row => row.MatchId == matchId).ToListAsync();
        var players = await _playerDb.Table<ArchivedMatchPlayerRecord>().Where(row => row.MatchId == matchId).ToListAsync();
        var playerDevices = await _playerDb.Table<ArchivedMatchPlayerDeviceRecord>().Where(row => row.MatchId == matchId).ToListAsync();
        var presences = await _playerDb.Table<ArchivedMatchPresenceRecord>().Where(row => row.MatchId == matchId).ToListAsync();
        var devices = new List<ArchivedMatchDeviceRecord>();
        var perks = new List<ArchivedMatchPerkRecord>();
        foreach (var presence in presences)
        {
            devices.AddRange(await _playerDb.Table<ArchivedMatchDeviceRecord>()
                .Where(row => row.PresenceId == presence.Id).ToListAsync());
            perks.AddRange(await _playerDb.Table<ArchivedMatchPerkRecord>()
                .Where(row => row.PresenceId == presence.Id).ToListAsync());
        }
        return new ArchivedMatchDetail(match, teams, players, playerDevices, presences, devices, perks);
    }

    // Ranks are relative, so the ladder is rebuilt whenever a rating or a match count could have
    // moved: after a match, after a control panel edit, and once at startup.
    private async Task RefreshLadder()
    {
        var records = await _playerDb.Table<PlayerRecord>().ToListAsync() ?? [];
        SetLadderFrom(records);
    }

    // rank_eligible_until only starts being written when a player finishes a match, so fill it in
    // from the match history everyone already has, or the whole server reads as unranked until it
    // has played through another five matches.
    private async Task BackfillRankEligibility()
    {
        var records = await _playerDb.Table<PlayerRecord>().ToListAsync() ?? [];
        var changed = new List<PlayerRecord>();
        foreach (var record in records)
        {
            var eligibleUntil = LeagueRanker.EligibleUntil(PlayerData.ReadMatchByteRecord(record.MatchHistory));
            if (eligibleUntil == record.RankEligibleUntil) continue;
            record.RankEligibleUntil = eligibleUntil;
            changed.Add(record);
        }

        if (changed.Count > 0) await _playerDb.UpdateAllAsync(changed);
        SetLadderFrom(records);
    }

    private static void SetLadderFrom(List<PlayerRecord> records) =>
        LeagueRanker.SetLadder(records
            .Where(LeagueRanker.IsOnLadder)
            .Select(r => r.RatingMean));

    public List<RegionInfo> GetRegionServers()
    {
        lock (_regionServersLock) return [.. _regionServers];
    }

    public bool AddRegionServer(string id, string host, RegionGuiInfo regionGuiInfo)
    {
        lock (_regionServersLock)
        {
            if (_regionServers.Any(x => x.Id == id)) return false;
            _regionServers.Add(new RegionInfo
            {
                Id = id,
                Host = host,
                Info = regionGuiInfo,
                Port = 28101
            });
        }

        ControlPanelEvents.Publish(ControlPanelEvent.Status);
        return true;
    }

    public bool RemoveRegionServer(string id)
    {
        _regionPlayerCounts.TryRemove(id, out _);
        bool removed;
        lock (_regionServersLock) removed = _regionServers.RemoveAll(r => r.Id == id) > 0;
        if (removed) ControlPanelEvents.Publish(ControlPanelEvent.Status);
        return removed;
    }

    public bool SetRegionPlayerCount(string id, int playerCount)
    {
        if (GetRegionServer(id) == null)
        {
            if (GetRegionServer("master") == null)
            {
                return false;
            }
            else
            {
                _regionPlayerCounts["master"] = playerCount;
                ControlPanelEvents.Publish(ControlPanelEvent.Status);
                return true;
            }
        }
        _regionPlayerCounts[id] = playerCount;
        ControlPanelEvents.Publish(ControlPanelEvent.Status);
        return true;
    }

    public int GetRegionPlayerCount(string id) => _regionPlayerCounts.GetValueOrDefault(id, 0);

    public RegionInfo? GetRegionServer(string id)
    {
        lock (_regionServersLock) return _regionServers.FirstOrDefault(x => x.Id == id);
    }

    public async Task<PlayerData> AddPlayer(ulong steamId, string playerName, string region)
    {
        var newRecord = new PlayerRecord
        {
            SteamId = steamId,
            Username = playerName,
            PlayerRole = PlayerRole.User,
            Region = region,
            LeagueInfo = null,
            Progression = PlayerProgression.WriteByteRecord(CatalogueHelper.GetDefaultProgression()),
            LookingForFriends = false,
            BadgeInfo = PlayerData.WriteBadgeByteRecord(new Dictionary<BadgeType, List<Key>>()),
            LoadoutData = PlayerData.WriteLoadoutByteRecord(new Dictionary<Key, LobbyLoadout>()),
            HeroStats = PlayerData.WriteStatByteRecord([]),
            MatchHistory = PlayerData.WriteMatchByteRecord([]),
            TimeTrialInfo = TimeTrialData.WriteByteRecord(new TimeTrialData
            {
                BestResultTime = new Dictionary<Key, float>(),
                CompletedGoals = new Dictionary<Key, List<int>>(),
                ResetTime = 0
            })
        };

        var players = await _playerDb.Table<PlayerRecord>().Where(x => x.SteamId == newRecord.SteamId).ToListAsync();
        if (players is { Count: > 0 })
        {
            return await LoadSanitized(players.First());
        }

        await _playerDb.InsertAsync(newRecord);
        return PlayerData.FromPlayerRecord(newRecord);
    }

    public async Task<PlayerData?> GetPlayer(ulong steamId)
    {
        var record = await _playerDb.Table<PlayerRecord>().Where(x => x.SteamId == steamId).FirstOrDefaultAsync();
        return record != null ? await LoadSanitized(record) : null;
    }

    public async Task<PlayerData?> GetPlayer(uint playerId)
    {
        var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == playerId).FirstOrDefaultAsync();
        return record != null ? await LoadSanitized(record) : null;
    }

    private async Task<PlayerData> LoadSanitized(PlayerRecord record)
    {
        var player = PlayerData.FromPlayerRecord(record);
        await MatchHistoryArchiveLinker.ResolveAsync(_playerDb,player.PlayerId,player.MatchHistory);
        if (!player.SanitizeAgainstCatalogue()) return player;

        await _asyncLock.WaitAsync();
        try
        {
            // The initial read may predate a match settlement while waiting for the lock.
            // Re-read before sanitizing so a profile load cannot overwrite newly earned currency/XP.
            var current = await _playerDb.FindAsync<PlayerRecord>(record.PlayerId);
            if (current != null)
            {
                player = PlayerData.FromPlayerRecord(current);
                await MatchHistoryArchiveLinker.ResolveAsync(_playerDb, player.PlayerId, player.MatchHistory);
                if (player.SanitizeAgainstCatalogue()) await _playerDb.UpdateAsync(player.ToPlayerRecord());
            }
        }
        finally
        {
            _asyncLock.Release();
        }

        return player;
    }

    public async Task RecordPlayerIp(uint playerId, IPAddress? address)
    {
        // A session whose socket died before anyone asked has no address left to attribute.
        if (address == null) return;

        var ip = address.ToString();
        var now = DateTimeOffset.UtcNow;

        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerIpRecord>()
                .Where(x => x.PlayerId == playerId && x.Ip == ip).FirstOrDefaultAsync();

            if (record == null)
            {
                await _playerDb.InsertAsync(new PlayerIpRecord
                {
                    PlayerId = playerId,
                    Ip = ip,
                    FirstSeen = now,
                    LastSeen = now,
                    Hits = 1
                });
            }
            else
            {
                record.LastSeen = now;
                record.Hits += 1;
                await _playerDb.UpdateAsync(record);
            }
        }
        finally
        {
            _asyncLock.Release();
        }
    }

    public Task<List<uint>> GetChatMutes(uint playerId) => ChatMuteStore.Read(_playerDb, playerId);

    public Task SetChatMute(uint playerId, uint targetId, bool muted) =>
        ChatMuteStore.Write(_playerDb, playerId, targetId, muted);

    public async Task<DateTimeOffset?> GetLastOnline(uint playerId)
    {
        var record = await _playerDb.FindAsync<PlayerPresenceRecord>(playerId);
        return record?.LastOnline;
    }

    public async Task SaveLastOnline(uint playerId, DateTimeOffset lastOnline)
    {
        await _asyncLock.WaitAsync();
        try
        {
            await _playerDb.InsertOrReplaceAsync(new PlayerPresenceRecord
            {
                PlayerId = playerId,
                LastOnline = lastOnline
            });
        }
        finally
        {
            _asyncLock.Release();
        }
    }

    public async Task<List<PlayerIpRecord>> GetIpsForPlayer(uint playerId) =>
        await _playerDb.Table<PlayerIpRecord>().Where(x => x.PlayerId == playerId)
            .OrderByDescending(x => x.LastSeen).ToListAsync();

    public async Task<List<PlayerIpRecord>> GetPlayersForIp(string ip) =>
        await _playerDb.Table<PlayerIpRecord>().Where(x => x.Ip == ip)
            .OrderByDescending(x => x.LastSeen).ToListAsync();

    // Who an address has been before, likeliest first: a connection is anonymous until it logs in,
    // and this is the only thing that can put a name to it in the meantime. An account that never
    // picked a nickname is still worth naming, by id.
    // The limit is applied in the query rather than by the caller: a shared address — a household,
    // a school, a VPN exit — collects a row per account that ever logged in from it, and every one
    // of those ids would otherwise end up in the nickname lookup's IN list.
    public async Task<List<string>> GetNicknamesForIp(string ip, int limit)
    {
        var rows = await _playerDb.Table<PlayerIpRecord>().Where(x => x.Ip == ip)
            .OrderByDescending(x => x.LastSeen).Take(limit).ToListAsync();
        if (rows.Count == 0) return [];

        var found = (await GetSearchResults(rows.Select(row => row.PlayerId).ToList()))
            .ToDictionary(result => result.PlayerId, result => result.Nickname);

        return rows.Select(row =>
            found.TryGetValue(row.PlayerId, out var nickname) && !string.IsNullOrWhiteSpace(nickname)
                ? nickname
                : $"#{row.PlayerId}").ToList();
    }

    public async Task<bool> SetRegionForPlayer(uint playerId, string region)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == playerId).FirstOrDefaultAsync();
            if (record == null) return false;
            record.Region = region;
            await _playerDb.UpdateAsync(record);
        }
        finally
        {
            _asyncLock.Release();
        }
        return true;
    }

    public async Task<bool> SetUsernameForPlayer(uint playerId, string username)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == playerId).FirstOrDefaultAsync();
            if (record == null) return false;
            record.Username = username;
            await _playerDb.UpdateAsync(record);
            Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate { Nickname = username });
        }
        finally
        {
            _asyncLock.Release();
        }
        return true;
    }

    public async Task<bool> SetLookingForFriendsForPlayer(uint playerId, bool lookingForFriends)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == playerId).FirstOrDefaultAsync();
            if (record == null) return false;
            record.LookingForFriends = lookingForFriends;

            await _playerDb.UpdateAsync(record);
            Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate { LookingForFriends = lookingForFriends });
        }
        finally
        {
            _asyncLock.Release();
        }

        return true;
    }

    public async Task<bool> SetLastPlayedForPlayer(uint playerId, Key hero)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == playerId).FirstOrDefaultAsync();
            if (record == null) return false;
            record.LastPlayedHero = hero.GetCard<CardUnit>()?.Id;
            await _playerDb.UpdateAsync(record);
            Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate { LastPlayedHero = hero });

        }
        finally
        {
            _asyncLock.Release();
        }

        return true;
    }

    public async Task<bool> SetBadgesForPlayer(uint playerId, Dictionary<BadgeType, List<Key>> badges)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == playerId).FirstOrDefaultAsync();
            if (record == null) return false;
            record.BadgeInfo = PlayerData.WriteBadgeByteRecord(badges);
            await _playerDb.UpdateAsync(record);
            Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate { SelectedBadges = badges });

        }
        finally
        {
            _asyncLock.Release();
        }

        return true;
    }

    public async Task<bool> SetLoadoutForPlayer(uint playerId, Key hero, LobbyLoadout loadout)
    {
        if (loadout.HeroKey != hero) return false;
        CatalogueHelper.RepairHeroSpecialDevice(hero, loadout.Devices, out _, out _);

        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == playerId).FirstOrDefaultAsync();
            if (record == null) return false;

            var pData = PlayerData.FromPlayerRecord(record);
            if (loadout.HeroKey != hero || !PlayerInventory.CanEquipSkin(playerId, hero, loadout.SkinKey)) return false;
            pData.HeroLoadouts[hero] = loadout;
            var newLoadouts = pData.HeroLoadouts;
            record = pData.ToPlayerRecord();

            await _playerDb.UpdateAsync(record);
            Databases.PlayerDatabase.SetLoadout(playerId, newLoadouts);
        }
        finally
        {
            _asyncLock.Release();
        }

        return true;
    }

    // The region computed this against its own copy of the record, which can lag a write it has
    // not been told about yet, so the goals are merged rather than assigned and the time is kept
    // only if it beats what is already stored.
    private static void ApplyTimeTrialResult(PlayerData player, Key mapKey, TimeTrialResultData result)
    {
        var completedGoals = player.TimeTrial.CompletedGoals ??= new Dictionary<Key, List<int>>();
        var bestTimes = player.TimeTrial.BestResultTime ??= new Dictionary<Key, float>();

        completedGoals[mapKey] = (completedGoals.GetValueOrDefault(mapKey) ?? [])
            .Union(result.NewGoalsCompleted ?? []).Order().ToList();

        if (result.BestResultTime is not { } best) return;
        bestTimes[mapKey] = bestTimes.TryGetValue(mapKey, out var previous) ? MathF.Min(previous, best) : best;
    }

    public async Task<bool> SetNewMatchDataForPlayer(EndMatchResults endMatchResults)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == endMatchResults.PlayerId)
                .FirstOrDefaultAsync();
            if (record == null) return false;
            var settlementId = HeroMilestoneRewards.SettlementId(endMatchResults);
            if (settlementId != null && await _playerDb.FindAsync<HeroProgressSettlement>(settlementId) != null) return true;

            // Convert record to player data
            var currPlayer = PlayerData.FromPlayerRecord(record);

            // Update hero stats
            var endMatchData = endMatchResults.MatchData;
            var hero = endMatchData.HeroKey;
            var timeTrialResult = endMatchData.TimeTrialData;

            // A solo course is not a match: it keeps its own goal and best time record, and stays
            // out of the hero's played/won tally and the match history.
            if (timeTrialResult != null)
            {
                ApplyTimeTrialResult(currPlayer, endMatchResults.MapKey, timeTrialResult);
            }
            else
            {
                if (currPlayer.HeroStats.All(x => x.Hero != hero))
                {
                    currPlayer.HeroStats.Add(new HeroStats
                    {
                        Hero = hero,
                        TotalMatches = 0,
                        Wins = 0
                    });
                }

                foreach (var stat in currPlayer.HeroStats.FindAll(s => s.Hero == hero))
                {
                    if (endMatchData is not { IsBackfiller: false }) continue;

                    stat.TotalMatches += 1;
                    if (endMatchData is { IsWinner: true })
                    {
                        stat.Wins += 1;
                    }
                }
            }

            // Update progression
            if (endMatchData.OldPlayerXp is not null && endMatchData.RewardXp > 0)
            {
                currPlayer.Progression.PlayerProgress =
                    CatalogueHelper.LeveLUp(endMatchData.OldPlayerXp, endMatchData.RewardXp);
            }

            currPlayer.Progression.HeroesProgress ??= [];
            if (endMatchData.NewHeroXp is not null)
            {
                currPlayer.Progression.HeroesProgress[hero] = endMatchData.NewHeroXp;
            }

            foreach (var (otherHero, otherXp) in endMatchResults.OtherHeroXp)
            {
                if (otherHero == hero || otherXp <= 0) continue;
                currPlayer.Progression.HeroesProgress[otherHero] = CatalogueHelper.LeveLUpHero(
                    currPlayer.Progression.HeroesProgress.GetValueOrDefault(otherHero) ?? CatalogueHelper.DefaultHeroProgress(), otherXp);
            }

            // Create match history
            var encoder = new UTF8Encoding();
            var currPlayerResults =
                endMatchData.PlayersData?.FirstOrDefault(x => x.PlayerId == endMatchResults.PlayerId);
            var history = timeTrialResult != null ? null : new MatchHistoryRecord
            {
                MatchId = encoder.GetBytes(endMatchResults.GameInstanceId),
                HeroKey = hero,
                SkinKey = endMatchData.SkinKey,
                MapKey = endMatchResults.MapKey,
                GameModeKey = endMatchResults.GameModeKey,
                MatchEndTime = endMatchResults.MatchEndTime,
                MatchSeconds = endMatchData.MatchSeconds,
                IsWinner = endMatchData.IsWinner,
                IsBackfiller = endMatchData.IsBackfiller,
                IsQuit = endMatchData.IsAfk,
                ResourcesEarned = currPlayerResults?.Stats?.Stats?.GetValueOrDefault(PlayerMatchStatType.Earned) ?? 0,
                BlocksBuilt = currPlayerResults?.Stats?.Stats?.GetValueOrDefault(PlayerMatchStatType.Built) ?? 0,
                BlockAssist = currPlayerResults?.Stats?.Stats?.GetValueOrDefault(PlayerMatchStatType.BlockAssist) ?? 0,
                Destruction = currPlayerResults?.Stats?.Stats?.GetValueOrDefault(PlayerMatchStatType.Destroyed) ?? 0,
                ObjectiveDamage =
                    currPlayerResults?.Stats?.Stats?.GetValueOrDefault(PlayerMatchStatType.Objective) ?? 0,
                Kill = currPlayerResults?.Stats?.Stats?.GetValueOrDefault(PlayerMatchStatType.Kill) ?? 0,
                Death = currPlayerResults?.Stats?.Stats?.GetValueOrDefault(PlayerMatchStatType.Death) ?? 0,
                Assist = currPlayerResults?.Stats?.Stats?.GetValueOrDefault(PlayerMatchStatType.Assist) ?? 0
            };

            if (history != null)
            {
                currPlayer.MatchHistory = currPlayer.MatchHistory.Prepend(history).Take(10).ToList();
            }

            record = currPlayer.ToPlayerRecord();
            // Without a settlement id a replayed result could not be recognised, so it never pays Gold.
            var matchGold = settlementId != null ? MatchGold.Earned(endMatchResults) : 0;
            await _playerDb.RunInTransactionAsync(db =>
            {
                // Save XP, one-time claims, match Gold, wallet and retry guard atomically.
                HeroMilestoneRewards.GrantEarned(db, record, currPlayer.Progression);
                record.Gold = checked(record.Gold + matchGold);
                db.Update(record);
                if(settlementId != null) db.Insert(new HeroProgressSettlement { Id=settlementId });
            });
            currPlayer.Currency = PlayerCurrency.Balance(record.Gold, record.Platinum);
            // This match may have been the fifth one that makes the player rankable, so the ladder
            // has to be rebuilt before their league is read back out of the record.
            await RefreshLadder();
            var league = LeagueRanker.Derive(record);
            Databases.PlayerDatabase.SetHeroStats(currPlayer.PlayerId, currPlayer.HeroStats);
            Databases.PlayerDatabase.UpdatePlayer(currPlayer.PlayerId, new PlayerUpdate
            {
                Progression = currPlayer.Progression,
                Currency = currPlayer.Currency,
                League = league,
                TimeTrial = currPlayer.TimeTrial
            });
            Databases.PlayerDatabase.SetMatchHistory(currPlayer.PlayerId, currPlayer.MatchHistory);
        }
        finally
        {
            _asyncLock.Release();
        }

        return true;
    }

    public async Task<bool> SetNewRatings(List<uint> winners, List<uint> losers, HashSet<uint> excluded, bool ranked = false)
    {
        await _asyncLock.WaitAsync();
        try
        {
            // If there's barely anyone left, just don't bother
            if (winners.Count <= 2 && losers.Count <= 2)
            {
                return true;
            }

            var winnerRecords =
                await _playerDb.Table<PlayerRecord>().Where(x => winners.Contains(x.PlayerId)).ToListAsync() ?? [];
            var loserRecords =
                await _playerDb.Table<PlayerRecord>().Where(x => losers.Contains(x.PlayerId)).ToListAsync() ?? [];

            var winnerPlayers = winnerRecords.Select(PlayerData.FromPlayerRecord).ToList();
            var loserPlayers = loserRecords.Select(PlayerData.FromPlayerRecord).ToList();

            var winnerRatings = winnerPlayers.ToDictionary(k => new Player<uint>(k.PlayerId), v => v.Rating);
            var loserRatings = loserPlayers.ToDictionary(k => new Player<uint>(k.PlayerId), v => v.Rating);

            var newRatings =
                MatchRatings.Update([winnerRatings, loserRatings]);
            if (ranked)
            {
                // The league rating moves separately; placements start from the hidden rating before this match.
                var hidden = winnerPlayers.Concat(loserPlayers).GroupBy(p => p.PlayerId).ToDictionary(g => g.Key, g => g.First().Rating);
                await _playerDb.RunInTransactionAsync(db =>
                {
                    var season = LeagueSeasons.Current(db);
                    if (season == null) return;
                    LeagueSeasons.RecordMatch(db, season, winners, losers, excluded, hidden, DateTimeOffset.UtcNow);
                    LeagueSeasons.Refresh(db);
                });
            }

            var allPlayers = winnerPlayers.Union(loserPlayers).ToList();
            foreach (var (playerId, rating) in newRatings.ToDictionary(k => k.Key.Id, v => v.Value))
            {
                if (excluded.Contains(playerId))
                {
                    continue;
                }

                var player = allPlayers.FirstOrDefault(x => x.PlayerId == playerId);
                player?.Rating = rating;
            }

            var newRecords = allPlayers.Select(d => d.ToPlayerRecord()).ToList();
            await _playerDb.UpdateAllAsync(newRecords);
            await RefreshLadder();
            var leagues = newRecords.ToDictionary(r => r.PlayerId, LeagueRanker.Derive);
            Databases.PlayerDatabase.SetRatings(allPlayers.ToDictionary(p => p.PlayerId, p => p.Rating));
            foreach (var (playerId, league) in leagues)
                Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate { League = league });
        }
        finally
        {
            _asyncLock.Release();
        }

        return true;
    }

    public async Task<bool> SetFriends(uint receiverId, uint senderId, bool accepted)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var recordReceiver = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == receiverId)
                .FirstOrDefaultAsync();
            var recordSender = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == senderId)
                .FirstOrDefaultAsync();
            if (recordReceiver == null || recordSender == null) return false;

            var receiverPlayer = PlayerData.FromPlayerRecord(recordReceiver);
            var senderPlayer = PlayerData.FromPlayerRecord(recordSender);

            receiverPlayer.RequestsFromFriends.Remove(senderId);
            senderPlayer.RequestsFromMe.Remove(receiverId);

            if (accepted)
            {
                if (!receiverPlayer.Friends.Contains(senderId))
                    receiverPlayer.Friends.Add(senderId);
                if (!senderPlayer.Friends.Contains(receiverId))
                    senderPlayer.Friends.Add(receiverId);
            }
            else
            {
                receiverPlayer.Friends.Remove(senderId);
                senderPlayer.Friends.Remove(receiverId);
            }

            recordReceiver = receiverPlayer.ToPlayerRecord();
            recordSender = senderPlayer.ToPlayerRecord();
            List<PlayerRecord> recList = [recordReceiver, recordSender];
            await _playerDb.UpdateAllAsync(recList);
            Databases.PlayerDatabase.SetFriendsInfo(receiverId, receiverPlayer.Friends,
                receiverPlayer.RequestsFromFriends, null);
            Databases.PlayerDatabase.SetFriendsInfo(senderId, senderPlayer.Friends, null,
                senderPlayer.RequestsFromMe);
        }
        finally
        {
            _asyncLock.Release();
        }

        return true;
    }

    public async Task<bool> SetFriendRequest(uint receiverId, uint senderId)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var recordReceiver = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == receiverId)
                .FirstOrDefaultAsync();
            var recordSender = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == senderId)
                .FirstOrDefaultAsync();
            if (recordReceiver == null || recordSender == null) return false;

            var receiverPlayer = PlayerData.FromPlayerRecord(recordReceiver);
            var senderPlayer = PlayerData.FromPlayerRecord(recordSender);

            if (!receiverPlayer.RequestsFromFriends.Contains(senderId))
                receiverPlayer.RequestsFromFriends.Add(senderId);
            if (!senderPlayer.RequestsFromMe.Contains(receiverId))
                senderPlayer.RequestsFromMe.Add(receiverId);

            recordReceiver = receiverPlayer.ToPlayerRecord();
            recordSender = senderPlayer.ToPlayerRecord();
            List<PlayerRecord> recList = [recordReceiver, recordSender];
            await _playerDb.UpdateAllAsync(recList);
            Databases.PlayerDatabase.SetFriendsInfo(receiverId, null, receiverPlayer.RequestsFromFriends, null);
            Databases.PlayerDatabase.SetFriendsInfo(senderId, null, null, senderPlayer.RequestsFromMe);
        }
        finally
        {
            _asyncLock.Release();
        }

        return true;
    }


    public async Task<ProfileData> GetProfileData(uint playerId)
    {
        var player = await GetPlayer(playerId);
        if (player != null)
        {
            return new ProfileData
            {
                Nickname = player.Nickname,
                SteamId = player.SteamId,
                League = player.League,
                Progression = player.Progression,
                MatchHistory = player.MatchHistory,
                HeroStats = player.HeroStats,
                GlobalStats = new GlobalStats(),
                SelectedBadges = player.Badges,
                LookingForFriends = player.LookingForFriends,
                FriendsCount = player.Friends.Count
            };
        }

        return new ProfileData
        {
            MatchHistory = [],
            HeroStats = [],
            LookingForFriends = false,
            FriendsCount = 0
        };
    }

    public Task<List<SearchResult>> GetSearchResults(string pattern) => PlayerNameSearch.Read(_playerDb, pattern);

    /// <summary>Exact nickname match ignoring case; clan invitations reject ambiguous decorated names.</summary>
    public async Task<List<SearchResult>> FindPlayersByName(string name)
    {
        var exact = await _playerDb.QueryAsync<PlayerRecord>("SELECT * FROM Users WHERE username = ? COLLATE NOCASE", name);
        // Include decorated candidates only when there is no exact match. ClanHub rejects ambiguity.
        var pattern = "%" + name.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_") + "%";
        var records = exact.Count > 0 ? exact : await _playerDb.QueryAsync<PlayerRecord>("SELECT * FROM Users WHERE username LIKE ? ESCAPE '\\' COLLATE NOCASE LIMIT 101", pattern);
        return records.Select(rec => new SearchResult
        {
            PlayerId = rec.PlayerId,
            SteamId = rec.SteamId,
            Nickname = rec.Username
        }).ToList();
    }

    public async Task<List<SearchResult>> GetSearchResults(List<uint> playerIds)
    {
        var records = await _playerDb.Table<PlayerRecord>().Where(x => playerIds.Contains(x.PlayerId)).ToListAsync() ?? [];
        return records.Select(rec => new SearchResult
        {
            PlayerId = rec.PlayerId,
            SteamId = rec.SteamId,
            Nickname = rec.Username
        }).ToList();
    }

    public async Task<List<SearchResult>> GetSearchResults(List<ulong> steamIds)
    {
        var records = await _playerDb.Table<PlayerRecord>().Where(x => steamIds.Contains(x.SteamId)).ToListAsync() ?? [];
        return records.Select(rec => new SearchResult
        {
            PlayerId = rec.PlayerId,
            SteamId = rec.SteamId,
            Nickname = rec.Username
        }).ToList();
    }

    public async Task<List<PlayerData>> GetAllPlayersAsync()
    {
        var records = await _playerDb.Table<PlayerRecord>().ToListAsync();
        return records.Select(PlayerData.FromPlayerRecord).ToList();
    }

    public async Task<bool> UpdatePlayerAsync(uint playerId, PlayerData updated)
    {
        await _asyncLock.WaitAsync();
        try
        {
            var record = await _playerDb.Table<PlayerRecord>().Where(x => x.PlayerId == playerId).FirstOrDefaultAsync();
            if (record == null) return false;
            record.Username = updated.Nickname;
            record.PlayerRole = updated.Role;
            record.Region = updated.Region;
            record.RatingMean = updated.Rating.Mean;
            record.RatingDeviation = updated.Rating.StandardDeviation;
            record.LeagueInfo = updated.League != null ? League.WriteByteRecord(updated.League) : null;
            record.TutorialTokens = updated.TutorialTokens;
            record.LookingForFriends = updated.LookingForFriends;
            record.MatchmakerBanEnd = updated.MatchmakerBanEnd.HasValue
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)updated.MatchmakerBanEnd.Value) : null;
            record.GraveyardPermanent = updated.GraveyardPermanent;
            record.GraveyardLeaveTime = updated.GraveyardLeaveTime.HasValue
                ? DateTimeOffset.FromUnixTimeMilliseconds((long)updated.GraveyardLeaveTime.Value) : null;
            await _playerDb.UpdateAsync(record);
            // A rating edited from the control panel moves this player through the ladder. Everyone
            // they passed is left to pick their new rank up on their next match or profile read.
            await RefreshLadder();
            var league = LeagueRanker.Derive(record);
            Databases.PlayerDatabase.UpdatePlayer(playerId, new PlayerUpdate { League = league });
        }
        finally
        {
            _asyncLock.Release();
        }
        return true;
    }

    // Only maps somebody has finished come back; the region fills in the courses nobody has run
    // yet, since it is the side that is certain to have the catalogue.
    public async Task<Dictionary<Key, List<TtLeaderboardRecord>>> GetTimeTrialLeaderboard()
    {
        var leaderboard = new Dictionary<Key, List<TtLeaderboardRecord>>();
        foreach (var record in await _playerDb.Table<PlayerRecord>().ToListAsync() ?? [])
        {
            var player = PlayerData.FromPlayerRecord(record);
            if (player.TimeTrial.BestResultTime is not { } bestTimes) continue;

            foreach (var (mapKey, seconds) in bestTimes)
            {
                if (!leaderboard.TryGetValue(mapKey, out var records))
                {
                    leaderboard[mapKey] = records = [];
                }

                records.Add(new TtLeaderboardRecord
                {
                    PlayerId = player.PlayerId,
                    PlayerName = player.Nickname,
                    ResultSeconds = seconds
                });
            }
        }

        foreach (var (mapKey, records) in leaderboard)
        {
            leaderboard[mapKey] = records.OrderBy(r => r.ResultSeconds).Take(100).ToList();
        }

        return leaderboard;
    }

    // The league RPC of released clients: the first 100 standings.
    public async Task<List<LeagueLeaderboardRecord>> GetLeaderboard() => (await GetLeagueStandings(0, 100)).Rows;

    public sealed record LeagueStandingsPage(int Offset, int Players, List<LeagueLeaderboardRecord> Rows);

    /// <summary>This season's standings from an offset: placed players who have played a ranked match since it began.</summary>
    public async Task<LeagueStandingsPage> GetLeagueStandings(int offset, int limit)
    {
        var placed = LeagueSeasons.Snapshot.Values.Where(s => s.Rank != null).OrderBy(s => s.Rank).ToList();
        offset = Math.Max(0, offset);
        var standings = placed.Skip(offset).Take(Math.Clamp(limit, 1, PlayerStatLeaderboards.MaxPage)).ToList();
        var ids = standings.Select(s => s.PlayerId).ToList();
        var records = (await _playerDb.Table<PlayerRecord>().Where(p => ids.Contains(p.PlayerId)).ToListAsync() ?? [])
            .ToDictionary(r => r.PlayerId);
        var rows = standings.Where(s => records.ContainsKey(s.PlayerId)).Select(s => new LeagueLeaderboardRecord
        {
            PlayerId = s.PlayerId,
            SteamId = records[s.PlayerId].SteamId,
            PlayerName = records[s.PlayerId].Username,
            Points = LeagueRules.Points(s.Mean),
            Status = s.Rank!.Value,
            Wins = s.Wins,
            TotalMatches = s.Games,
            RegistrationTime = default,
            // Region is what the client's last column reads, but it never renders the value
            // anywhere else, so the slot carries the player's tier instead.
            Region = LeagueRules.TierNames[(int)s.Tier]
        }).ToList();
        return new LeagueStandingsPage(offset, placed.Count, rows);
    }
}
