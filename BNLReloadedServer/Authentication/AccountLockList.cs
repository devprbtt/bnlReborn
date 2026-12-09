using System.Net;
using System.Net.Sockets;
using BNLReloadedServer.Database;
using BNLReloadedServer.Logging;

namespace BNLReloadedServer.Authentication;

/// <summary>
/// One account per player, for players who keep making new accounts. Configs/account_locks.txt holds one
/// lock per line: a network (an address or CIDR range), the SteamID64s allowed to play from it
/// (comma-separated), then the account names to show the player. Example:
/// <c>147.235.216.0/21 76561198285679268 ivyeee</c>.
/// At the Reborn master login, before any new account is created, any other account is refused when:
/// it connects from a locked network; it connects from any address an allowed account has ever used, so
/// a fresh home address is covered as soon as the owner logs in from it; or it has ever logged in from
/// either of those, so an alt that touched the network once stays refused behind a VPN. Loopback and
/// private addresses never match: the pre-proxy era recorded everyone as 127.0.0.1. The file is re-read
/// when it changes; no file, or an empty one, locks nothing and costs no database query.
/// </summary>
public sealed class AccountLockList(string path)
{
    public static AccountLockList Shared { get; } =
        new(Path.Combine(Databases.ConfigsFolderPath, "account_locks.txt"));

    public sealed record Lock(IPNetwork Network, HashSet<ulong> Allowed, string Names);

    private readonly object _lock = new();
    private DateTime _stamp = DateTime.MinValue;
    private List<Lock> _locks = [];

    public static string Message(string names) =>
        $"This account is not allowed to play. This connection is limited to one BNL Reborn account, and new or " +
        $"alternate accounts are blocked. Please log in with your account: {names}.";

    /// <summary>
    /// The message to refuse this login with, or null when it may play. accountHistory lists the addresses the
    /// account has logged in from before (empty for a new account); ownerHistory lists those of an allowed
    /// account. Both are only asked for when a lock exists.
    /// </summary>
    public string? Refusal(ulong steamId, IPAddress? address, Func<IEnumerable<IPAddress>> accountHistory,
        Func<ulong, IEnumerable<IPAddress>> ownerHistory)
    {
        var locks = Locks();
        if (locks.Count == 0) return null;
        var others = locks.Where(l => !l.Allowed.Contains(steamId)).ToList();
        if (others.Count == 0) return null;

        var ownerAddresses = new Dictionary<Lock, HashSet<IPAddress>>();
        HashSet<IPAddress> OwnerAddresses(Lock l)
        {
            if (!ownerAddresses.TryGetValue(l, out var set))
            {
                set = l.Allowed.SelectMany(ownerHistory).Where(Matchable).Select(Normalize).ToHashSet();
                ownerAddresses[l] = set;
            }
            return set;
        }
        Lock? Matching(IPAddress candidate) => others.FirstOrDefault(l =>
            l.Network.Contains(candidate) || OwnerAddresses(l).Contains(candidate));

        if (address is not null && Matchable(address) && Matching(Normalize(address)) is { } here)
            return Message(here.Names);
        foreach (var past in accountHistory())
        {
            if (Matchable(past) && Matching(Normalize(past)) is { } before) return Message(before.Names);
        }
        return null;
    }

    private static IPAddress Normalize(IPAddress address) =>
        address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;

    // Shared, local and private ranges say nothing about who a player is.
    private static bool Matchable(IPAddress address)
    {
        address = Normalize(address);
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)) return false;
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            var b = address.GetAddressBytes();
            return !(b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) ||
                     (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127));
        }
        return !(address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6UniqueLocal);
    }

    private List<Lock> Locks()
    {
        lock (_lock)
        {
            try
            {
                var stamp = File.Exists(path) ? File.GetLastWriteTimeUtc(path) : DateTime.MinValue;
                if (stamp == _stamp) return _locks;
                var locks = new List<Lock>();
                var lines = stamp == DateTime.MinValue ? [] : File.ReadAllLines(path);
                for (var i = 0; i < lines.Length; i++)
                {
                    var line = lines[i].Trim();
                    if (line.Length == 0 || line.StartsWith('#')) continue;
                    var parts = line.Split((char[]?)null, 3, StringSplitOptions.RemoveEmptyEntries);
                    var network = parts.Length >= 2 ? ParseNetwork(parts[0]) : null;
                    var allowed = parts.Length >= 2 ? ParseIds(parts[1]) : null;
                    if (network is null || allowed is null)
                    {
                        // A typo must not drop the other locks: skip only the unreadable line.
                        Log.Warn(LogCat.Conn, $"Ignoring unreadable account lock on line {i + 1} of {path}");
                        continue;
                    }
                    var names = parts.Length == 3 ? parts[2].Trim() : string.Join(", ", allowed);
                    locks.Add(new Lock(network.Value, allowed, names));
                }
                _stamp = stamp;
                _locks = locks;
                Log.Info(LogCat.Conn, $"Account locks: {_locks.Count}");
                return _locks;
            }
            catch (IOException exception)
            {
                Log.Warn(LogCat.Conn, $"Could not read {path}: {exception.Message}");
                return _locks;
            }
            catch (UnauthorizedAccessException exception)
            {
                Log.Warn(LogCat.Conn, $"Could not read {path}: {exception.Message}");
                return _locks;
            }
        }
    }

    private static IPNetwork? ParseNetwork(string text)
    {
        if (text.Contains('/')) return IPNetwork.TryParse(text, out var network) ? network : null;
        if (!IPAddress.TryParse(text, out var address)) return null;
        address = Normalize(address);
        return new IPNetwork(address, address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128);
    }

    private static HashSet<ulong>? ParseIds(string text)
    {
        var ids = new HashSet<ulong>();
        foreach (var part in text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!ulong.TryParse(part, out var id)) return null;
            ids.Add(id);
        }
        return ids.Count == 0 ? null : ids;
    }
}
