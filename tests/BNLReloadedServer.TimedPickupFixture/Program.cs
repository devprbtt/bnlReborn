using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;
using MatchType = BNLReloadedServer.BaseTypes.MatchType;

const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
int checks = 0;
void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL " + name); checks++; Console.WriteLine("PASS " + name); }

var gear = new CardGear { Id = "fixture_ha_gear",
    Ammo = [new AmmoData { MagSize = 10, Pool = new AmmoPool { PoolSize = 100, BaseRegen = 1 } }],
    Tools = [new ToolShot { Ammo = new ToolAmmo { AmmoIndex = 0, Rate = 1 } }] };
var hero = new CardUnit
{
    Id = "fixture_ha_hero", Data = new UnitDataPlayer(), Size = new Vector3s(1, 2, 1), PivotType = UnitPivotType.CenterBottom,
    Health = new UnitHealth { Health = new Health { MaxHealth = 100, HealthType = HealthType.Player } }
};
var mode = new CardGameMode { Id = "game_mode_friendly" };
((ServerCatalogue)Databases.Catalogue).Replicate([
    gear, hero, mode, new CardGameMode { Id = "game_mode_custom" },
    new CardMatch { Id = "fixture_ha_match", Data = new MatchDataShieldCapture() },
    new CardBlock { Id = "fixture_air", BlockId = 0, Passable = BlockPassableType.Any, Transparent = true, LightTransparent = true, SkylightTransparent = true },
    new CardGlobalLogic { Id = "global_logic" }
]);
((UnitDataPlayer)hero.Data!).Gears = [gear.Key];

var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var (id, team) in new[] { (1u, TeamType.Team1), (2u, TeamType.Team1), (3u, TeamType.Team1) })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = team, Hero = hero.Key, Nickname = $"p{id}" };
var map = new MapData
{
    Match = MatchType.ShieldCapture, Properties = new MapDataProps(), Size = new Vector3s(16, 16, 16),
    BlocksData = new byte[16 * 16 * 16 * 6].Zip(0).ToArray(),
    SpawnPoints = [new MapSpawnPoint { Team = TeamType.Team1, Label = SpawnPointLabel.Base, Position = new Vector3(4, 4, 4) },
                   new MapSpawnPoint { Team = TeamType.Team2, Label = SpawnPointLabel.Base, Position = new Vector3(12, 4, 12) }]
};

if(args.Length>0){
    using var input=new BinaryReader(File.OpenRead(Path.Combine(args[0],"map.bin")));
    map.Triggers=MapData.ReadRecord(input).Triggers;
    Check(input.BaseStream.Position==input.BaseStream.Length,"Unity map consumed");
}else{
    string[] tags=["bnl:pickup:1:hp:35:24:0","bnl:pickup:1:ammo:40:24:0","bnl:pickup:1:shield:45:24:12"];
    for(int i=0;i<3;i++)map.Triggers.Add(new MapTriggerSphere{Position=new Vector3(2.5f+3*i,2.5f,2.5f),Tag=tags[i]});
}
map.Triggers.Add(map.Triggers[0]);
map.Triggers.Add(new MapTriggerSphere{Tag="bnl:pickup:1:shield:101:1:15",Position=new Vector3(14,2,2)});
map.Triggers.Add(new MapTriggerSphere{Tag="bnl:pickup:1:ammo:40:0:0",Position=new Vector3(13,2,2)});
map.Triggers.Add(new MapTriggerSphere{Tag="bnl:pickup:1:hp:100:10:0",Position=new Vector3(-1,2,2)});
map.Triggers.Add(new MapTriggerSphere{Tag="ambient",Position=new Vector3(12,2,2)});
var service = Stub<IServiceZone>();
var zone = new GameZone(service, Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), map,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode.Key, ["GetResourceCap"] = 15000f,
        ["get_GameInstanceId"] = "fixture" }), players);
object? Call(string name, params object?[] args) => typeof(GameZone).GetMethod(name, Any)!.Invoke(zone, args);
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
}

try{
 OnZone(()=>{
    var data=(ZoneData)typeof(GameZone).GetField("_zoneData",Any)!.GetValue(zone)!;
    var a=(Unit)Call("CreatePlayerUnit",1u,Stub<IServiceZone>())!;
    var b=(Unit)Call("CreatePlayerUnit",2u,Stub<IServiceZone>())!;
    var spots=(System.Collections.IList)typeof(GameZone).GetField("_mapPickups",Any)!.GetValue(zone)!;
    Check(spots.Count==3,"three spots, bad tags, bounds and duplicates ignored");
    long Ready(int index)=>(long)spots[index]!.GetType().GetProperty("ReadyAt",Any)!.GetValue(spots[index])!;
    bool Take(int index,Unit u,long time)=>(bool)spots[index]!.GetType().GetMethod("TryTake",Any)!.Invoke(spots[index],[u,time])!;
    void Place(Unit u,int index)=>u.Transform.Position=((MapTriggerSphere)map.Triggers[index]).Position-Vector3.UnitY*.5f;
    void HP(Unit u,float amount)=>u.UpdateData(new UnitUpdate{Health=amount});
    float Health(Unit u)=>u.HealthPercentage*100;
    a.IsDead=b.IsDead=false;
    a.IsActive=b.IsActive=true;
    a.SpawnProtectionTime=null;
    Place(a,0);Place(b,0);HP(a,100);HP(b,100);
    data.Phase.PhaseType=ZonePhaseType.Assault;
    Call("TickMapPickups");
    Check(Ready(0)==0,"full players leave health available indefinitely");
    HP(a,10);HP(b,20);
    data.Phase.PhaseType=ZonePhaseType.Build;
    Call("TickMapPickups");
    Check(Ready(0)==0 && Health(a)==10 && Health(b)==20,"build phase cannot consume a pickup");
    data.Phase.PhaseType=ZonePhaseType.Assault;
    long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
    Call("TickMapPickups");
    Check(Math.Abs(Health(a)+Health(b)-65)<.01,"one player gets configured HP");
    Check(Ready(0)>=now+24000 && Ready(0)<now+25000,"timer starts on collection");
    Check(!Take(0,b,Ready(0)-1),"no early respawn");
    HP(b,95);
    Check(Take(0,b,Ready(0)) && Health(b)==100,"exact respawn and max HP cap");
    Check(!Take(1,a,now),"out of range");
    Place(a,1);
    var reserve=a.Gears.First().Ammo[0];
    reserve.Pool=100;reserve.Mag=3;
    Check(!Take(1,a,now) && Ready(1)==0,"full reserve does not consume");
    reserve.Pool=20;
    Check(Take(1,a,now) && reserve.Pool==60 && reserve.Mag==3,"40 percent reserve without reloading");
    Place(a,2);HP(a,100);
    a.IsDead=true;Check(!Take(2,a,now),"dead player excluded");a.IsDead=false;
    a.AdminSpectatorEntity=true;Check(!Take(2,a,now),"spectator excluded");a.AdminSpectatorEntity=false;
    Call("TickMapPickups");
    a.TakeDamage(20,null);
    Check(Math.Abs(Health(a)-89)<.01,"45 percent shield reduces periodic damage");
    a.TakeDamage(new DamageData(20,20,20,20,20,20,20,20,false,false,false,false),new ImpactData{HitUnits=[a.Id]},false,null,TeamType.Team2);
    Check(Math.Abs(Health(a)-78)<.01,"45 percent shield reduces direct damage");
    Check(!(bool)typeof(Unit).GetMethod("TryMapPickup",Any)!.Invoke(a,[spots[2],now+1000])!,"second shield cannot stack or refresh");
    var initial=(ZoneUpdate)Call("GetInitialZoneUpdate")!;
    using var stream=new MemoryStream();
    initial=new ZoneUpdate{TimedPickupsJson=initial.TimedPickupsJson};
    initial.Write(new BinaryWriter(stream));stream.Position=0;
    var packet=ZoneUpdate.ReadRecord(new BinaryReader(stream));
    Check(packet.TimedPickupsJson==initial.TimedPickupsJson && packet.TimedPickupsJson!.Contains("shield") && packet.TimedPickupsJson.Contains("45"),"late join shield and countdown snapshot");
    if(args.Length>0)File.WriteAllBytes(Path.Combine(args[0],"zone.bin"),stream.ToArray());
    typeof(Unit).GetMethod("RefreshPickupShield",Any)!.Invoke(a,[now+13000]);
    a.TakeDamage(20,null);
    Check(Math.Abs(Health(a)-58)<.01,"shield expiry");
    Check(Take(2,a,Ready(2)),"shield available after cooldown");
    a.IsDead=true;
    Check(!(bool)typeof(Unit).GetMethod("RefreshPickupShield",Any)!.Invoke(a,[now+25000])!,"death ends shield");
    return true;
 });
}finally{zone.Stop();}
Console.WriteLine("TIMED_PICKUP_OK "+checks);

static T Stub<T>(Dictionary<string, object?>? returns = null) where T : class
{
    var proxy = DispatchProxy.Create<T, StubProxy>();
    ((StubProxy)(object)proxy).Returns = returns ?? [];
    return proxy;
}

public class StubProxy : DispatchProxy
{
    public Dictionary<string, object?> Returns = [];
    public readonly List<(string Name, object?[] Args)> Calls = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null) return null;
        lock (Calls) Calls.Add((method.Name, args ?? []));
        if (Returns.TryGetValue(method.Name, out var value)) return value;
        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type == typeof(bool)) return method.Name is "UsesPhaseBarriers" or "AllowsTeamCommunication";
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
