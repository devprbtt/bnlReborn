// Login gates: minimum client version, permanent bans and account locks, through the real Reborn master login.
// args: <catalogue json copy> (the master database reads the catalogue when it opens).
// Minimum client version: the gate's rules, and the real Reborn master login refusing an outdated client
// with an update message after a valid ticket, while an unreported or current version passes the gate.
using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Security.Cryptography;
using BNLReloadedServer.Authentication;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

var checks = 0;
void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL " + name); checks++; Console.WriteLine("PASS " + name); }

// The server reads Configs/ and the auth key relative to its working directory and environment.
var root = Path.Combine(Path.GetTempPath(), "bnl-client-version-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(Path.Combine(root, "Configs"));
Directory.CreateDirectory(Path.Combine(root, "PlayerData"));
Directory.SetCurrentDirectory(root);
using var rsa = RSA.Create(2048);
var keyPath = Path.Combine(root, "auth-public.pem");
File.WriteAllText(keyPath, rsa.ExportSubjectPublicKeyInfoPem());
Environment.SetEnvironmentVariable("BNL_REBORN_AUTH_PUBLIC_KEY_PATH", keyPath);
var minimumFile = Path.Combine(root, "Configs", "minimum_client_version.txt");
var banFile = Path.Combine(root, "Configs", "ban-list-rules.txt");
const ulong TicketSteamId = 76561198000000000;
Databases.SetRegionDatabase(DispatchProxy.Create<IRegionServerDatabase, NullProxy>());
// The master database reads the game catalogue when it first opens (progression reset, league): pass a
// catalogue json copy as args[0], as the terrain fixtures take it.
if (args.Length < 1) throw new Exception("usage: ClientVersionFixture <catalogue json copy>");
((ServerCatalogue)Databases.Catalogue).Replicate(File.ReadAllText(args[0]).Deserialize<List<Card>>()!);

try
{
    Check(ClientVersionGate.SplitProtocol("bnl-reborn-v1;client=0.2.0-beta.43", out var reported) == "bnl-reborn-v1" && reported == "0.2.0-beta.43",
        "the protocol id and the reported version are split");
    Check(ClientVersionGate.SplitProtocol("bnl-reborn-v1", out var none) == "bnl-reborn-v1" && none is null,
        "clients that report nothing keep the plain protocol id");

    var gate = new ClientVersionGate(minimumFile);
    Check(gate.Refusal(null) is null && gate.Refusal("0.2.0-beta.1") is null, "no minimum file enforces nothing");
    SetMinimum("0.2.0-beta.43");
    Check(gate.Refusal("0.2.0-beta.42") is { } old && old.Contains("out of date") && old.Contains("0.2.0-beta.42") && old.Contains("restart the BNL Reborn launcher"),
        "an older release is refused with an update message");
    Check(gate.Refusal("0.2.0-beta.43") is null && gate.Refusal("0.2.0-beta.44") is null, "the minimum and newer releases log in");
    Check(gate.Refusal("0.2.0-beta.100") is null, "release numbers compare as numbers, not text");
    Check(gate.Refusal(null) is not null && gate.Refusal("garbage") is not null, "unreported or unreadable versions are refused once a minimum is set");
    SetMinimum("0.2.0-beta.4O");
    Check(gate.Refusal("0.2.0-beta.42") is not null && gate.Refusal("0.2.0-beta.43") is null, "a typo in the file keeps the last good minimum");
    SetMinimum("");
    Check(gate.Refusal("0.2.0-beta.1") is null, "an emptied file turns enforcement off without a restart");

    // The real login handler, with the shared validator configured from the environment above.
    SetMinimum("0.2.0-beta.43");
    var (outdatedReply, outdatedPassed) = Login("bnl-reborn-v1;client=0.2.0-beta.42", Ticket(rsa));
    Check(!outdatedPassed && outdatedReply.Contains("out of date") && outdatedReply.Contains("0.2.0-beta.42"), "the master login refuses an outdated client with the update message");
    var (unreportedReply, _) = Login("bnl-reborn-v1", Ticket(rsa));
    Check(unreportedReply.Contains("an older version"), "the master login refuses clients that report nothing once a minimum is set");
    var (badTicketReply, _) = Login("bnl-reborn-v1;client=0.2.0-beta.42", "not-a-ticket");
    Check(!badTicketReply.Contains("out of date"), "an invalid ticket is refused for the ticket, before any version message");
    SetMinimum("");
    var (_, noMinimumPassed) = Login("bnl-reborn-v1;client=0.2.0-beta.42", Ticket(rsa));
    Check(noMinimumPassed, "with no minimum the same client gets past the gate to player creation");
    SetMinimum("0.2.0-beta.43");
    var (_, currentPassed) = Login("bnl-reborn-v1;client=0.2.0-beta.43", Ticket(rsa));
    Check(currentPassed, "a client at the minimum gets past the gate to player creation");

    // Permanent bans: the list's rules, then the same real login refused for a banned account.
    var bans = new PlayerBanList(banFile);
    Check(bans.Refusal(TicketSteamId) is null, "no ban file bans nobody");
    SetFile(banFile, $"# comment\n\nnot-a-steam-id oops\n{TicketSteamId}   Banned for good. Do not come back.\n76561198000000001\n");
    Check(bans.Refusal(TicketSteamId) == "Banned for good. Do not come back.", "a ban carries its own message, and an unreadable line does not drop it");
    Check(bans.Refusal(76561198000000001) == PlayerBanList.DefaultMessage, "a ban without a message gets the default");
    Check(bans.Refusal(76561198000000002) is null, "unlisted accounts are not banned");
    var shared = Path.Combine(root, "Configs", "banned_players.txt");
    SetFile(shared, $"{TicketSteamId} Banned for good. Do not come back.\n");
    var (bannedReply, bannedPassed) = Login("bnl-reborn-v1;client=0.2.0-beta.43", Ticket(rsa));
    Check(!bannedPassed && bannedReply.Contains("Banned for good. Do not come back."), "the master login refuses a banned account with its message");
    var (outdatedBannedReply, _) = Login("bnl-reborn-v1;client=0.2.0-beta.42", Ticket(rsa));
    Check(outdatedBannedReply.Contains("out of date"), "an outdated banned client is told to update first, so it reaches the ban message");
    SetFile(shared, "76561198000000001\n");
    var (_, unbannedPassed) = Login("bnl-reborn-v1;client=0.2.0-beta.43", Ticket(rsa));
    Check(unbannedPassed, "removing the ban lets the account log in without a restart");
    SetFile(banFile, "");
    Check(bans.Refusal(76561198000000001) is null, "an emptied file lifts every ban");
    SetFile(shared, "");

    // Account locks: one account per player on a locked network, plus every address the owner has used.
    const ulong Owner = 76561198285679268, Alt = 76561198798929946, Stranger = 76561198000000009;
    IPAddress A(string text) => IPAddress.Parse(text);
    var lockFile = Path.Combine(root, "Configs", "lock-rules.txt");
    var locks = new AccountLockList(lockFile);
    Func<IEnumerable<IPAddress>> noHistory = () => [];
    Func<ulong, IEnumerable<IPAddress>> ownerHome = id => id == Owner ? [A("79.177.159.84"), A("127.0.0.1"), A("192.168.1.5")] : [];
    var queried = false;
    Check(locks.Refusal(Alt, A("147.235.217.237"), () => { queried = true; return []; }, _ => { queried = true; return []; }) is null && !queried,
        "no lock file locks nothing and asks the database nothing");
    SetFile(lockFile, "# ivy\n147.235.216.0/21 76561198285679268 ivyeee\nnot-a-network 1 x\n2a02:6ea0:1713::/48 76561198285679268,76561198000000123 ivyeee\n");
    Check(locks.Refusal(Alt, A("147.235.217.237"), noHistory, ownerHome) is { } refused && refused.Contains("not allowed to play") && refused.Contains("ivyeee"),
        "another account on the locked network is refused and told which account to use");
    Check(locks.Refusal(Owner, A("147.235.217.237"), noHistory, ownerHome) is null, "the allowed account plays from its locked network");
    Check(locks.Refusal(Alt, A("::ffff:147.235.223.198"), noHistory, ownerHome) is not null, "v4-mapped addresses match the v4 range");
    Check(locks.Refusal(Alt, A("2a02:6ea0:1713:3ca:7ea5:22e4:f940:2a2a"), noHistory, ownerHome) is not null, "IPv6 ranges lock too, and a typo line does not drop them");
    Check(locks.Refusal(76561198000000123, A("2a02:6ea0:1713:3ca::1"), noHistory, ownerHome) is null, "a lock can allow several accounts");
    Check(locks.Refusal(Alt, A("79.177.159.84"), noHistory, ownerHome) is not null, "any address the owner has used is locked, outside the listed ranges");
    Check(locks.Refusal(Stranger, A("8.8.4.4"), noHistory, ownerHome) is null, "an unrelated account elsewhere plays");
    Check(locks.Refusal(Alt, A("185.163.110.207"), () => [A("147.235.223.198")], ownerHome) is not null,
        "an account that ever logged in from a locked network stays refused behind a VPN");
    Check(locks.Refusal(Alt, A("185.163.110.207"), () => [A("79.177.159.84")], ownerHome) is not null,
        "an account that ever shared an owner address stays refused");
    Check(locks.Refusal(Stranger, A("127.0.0.1"), () => [A("127.0.0.1"), A("192.168.1.5")], ownerHome) is null,
        "loopback and private addresses never match, so the old proxy-era 127.0.0.1 records lock nobody");

    // The same rules through the real login, from the client's address, before the account is created.
    SetFile(lockFile, "");
    var locksFile = Path.Combine(root, "Configs", "account_locks.txt");
    const ulong Smurf = 76561198000000777;
    const string Current = "bnl-reborn-v1;client=0.2.0-beta.43";
    var master = Databases.MasterServerDatabase;
    SetFile(locksFile, $"147.235.216.0/21 {Owner} ivyeee\n");
    var (lockedReply, lockedPassed) = Login(Current, Ticket(rsa, Smurf), A("147.235.217.237"));
    Check(!lockedPassed && lockedReply.Contains("not allowed to play") && lockedReply.Contains("ivyeee"),
        "the master login refuses a new account on a locked network and names the account to use");
    Check(master.GetPlayer(Smurf).Result is null, "the refused new account is never created");
    var (_, elsewherePassed) = Login(Current, Ticket(rsa, Smurf), A("8.8.4.4"));
    Check(elsewherePassed && master.GetPlayer(Smurf).Result is not null, "the same new account from an unrelated address logs in and is created");
    // Give it one earlier login from the locked network, as the alts have, then come back from elsewhere.
    master.RecordPlayerIp(master.GetPlayer(Smurf).Result!.PlayerId, A("147.235.223.198")).Wait();
    var (taintReply, taintPassed) = Login(Current, Ticket(rsa, Smurf), A("8.8.4.4"));
    Check(!taintPassed && taintReply.Contains("ivyeee"), "an existing account that once used the locked network is refused from anywhere");
    SetFile(locksFile, $"147.235.216.0/21 {Owner},{Smurf} ivyeee\n");
    var (_, allowedPassed) = Login(Current, Ticket(rsa, Smurf), A("147.235.217.237"));
    Check(allowedPassed, "an allowed account logs in from the locked network, re-read without a restart");
    SetFile(locksFile, "");
}
finally
{
    Directory.SetCurrentDirectory(Path.GetTempPath());
    try { Directory.Delete(root, true); } catch (IOException) { }
}
Console.WriteLine($"Client version fixture passed: {checks} checks.");

void SetMinimum(string value) => SetFile(minimumFile, value);

void SetFile(string file, string value)
{
    File.WriteAllText(file, value);
    // Each write must look like a change even within the file system's timestamp resolution.
    File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddSeconds(checks + 1));
}

// Sends one MessageLoginMasterXxx through ServiceLogin. Returns the reply text, and whether the login was
// accepted. The region handshake after the reply needs a region server this fixture does not run, so a throw
// after an accepted reply still counts as accepted.
(string Reply, bool PassedGate) Login(string protocolId, string ticket, IPAddress? from = null)
{
    var sender = new CapturingSender();
    var service = new ServiceLogin(sender, Guid.NewGuid(), () => from ?? IPAddress.Loopback);
    using var stream = new MemoryStream();
    using (var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true))
    {
        writer.Write((byte)7); // MessageLoginMasterXxx
        writer.Write((ushort)1);
        writer.Write(protocolId);
        writer.Write(ticket);
    }
    stream.Position = 0;
    try
    {
        service.ReceiveMaster(new BinaryReader(stream));
    }
    catch (Exception)
    {
    }
    return (sender.Text, Accepted(sender));
}

// The login reply is [service, message, rpc id (2 bytes), result]; result 0 carries the player id.
static bool Accepted(CapturingSender sender) => sender.Buffers.Count > 0 && sender.Buffers[0].Length > 4 && sender.Buffers[0][4] == 0;

static string Ticket(RSA key, ulong steamId = TicketSteamId)
{
    var now = DateTime.UtcNow;
    return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
    {
        Issuer = RebornGameTicketValidator.DefaultIssuer,
        Audience = RebornGameTicketValidator.DefaultAudience,
        Subject = new ClaimsIdentity([
            new Claim(JwtRegisteredClaimNames.Sub, steamId.ToString()),
            new Claim("name", "Version Tester"),
            new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N"))
        ]),
        IssuedAt = now,
        NotBefore = now.AddSeconds(-1),
        Expires = now.AddMinutes(1),
        SigningCredentials = new SigningCredentials(new RsaSecurityKey(key), SecurityAlgorithms.RsaSha256)
    });
}

sealed class CapturingSender : ISender
{
    public List<byte[]> Buffers { get; } = [];
    public string Text { get; private set; } = "";
    public uint? AssociatedPlayerId { get; set; }
    public int SenderCount => 1;
    public void Send(BinaryWriter writer) => Send(((MemoryStream)writer.BaseStream).ToArray());
    public void Send(byte[] buffer) { Buffers.Add(buffer); Text += System.Text.Encoding.UTF8.GetString(buffer); }
    public void SendExcept(BinaryWriter writer, List<Guid> excluded) => Send(writer);
    public void Subscribe(Guid sessionId) { }
    public void Unsubscribe(Guid sessionId) { }
    public void UnsubscribeAll() { }
}

public class NullProxy : DispatchProxy
{
    protected override object? Invoke(MethodInfo? method, object?[]? args) =>
        method is null || method.ReturnType == typeof(void) || !method.ReturnType.IsValueType ? null : Activator.CreateInstance(method.ReturnType);
}
