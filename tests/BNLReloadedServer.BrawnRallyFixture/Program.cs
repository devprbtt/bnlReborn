// Runs Brawn Rally Point eligibility, combat timing, native spawn packets and actual respawn ticks.
// All zone mutations execute on its action queue; the combat clock is controlled without sleeping.
using System.Collections.Concurrent;
using System.Numerics;
using System.Reflection;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.Octree_Extensions;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using BNLReloadedServer.Servers;
using BNLReloadedServer.Service;
using MatchType = BNLReloadedServer.BaseTypes.MatchType;
using Octree;

const ushort AirId = 0, FloorId = 1;
const int SizeX = 16, SizeY = 8, SizeZ = 16, FloorTop = 3;
const BindingFlags Any = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

int checks = 0;
void Check(bool pass, string name) { if (!pass) throw new Exception("FAIL " + name); checks++; Console.WriteLine("PASS " + name); }

var catalogue = (ServerCatalogue)Databases.Catalogue;
var gear = new CardGear { Id = "fixture_spawn_gear", Tools = [new ToolShot()] };
var brawn = new CardHeroClass { Id = "fixture_brawn", Type = HeroClassType.Brawn };
var hero = new CardUnit { Id = "fixture_spawn_hero", Data = new UnitDataPlayer(), Size = new Vector3s(1, 2, 1), PivotType = UnitPivotType.CenterBottom };
var device = new CardUnit
{
    Id = "fixture_spawn_device", Data = new UnitDataCommon(), Size = new Vector3s(1, 1, 1), PivotType = UnitPivotType.Center,
    Labels = [UnitLabel.RespawnPoint], SpawnPoint = new UnitSpawnPoint { SideShift = 0 }
};
var match = new CardMatch { Id = "fixture_spawn_match", Data = new MatchDataShieldCapture() };
var mode = new CardGameMode { Id = "game_mode_friendly" };
catalogue.Replicate([
    brawn, gear, hero, device, match, mode, new CardGameMode { Id = "game_mode_custom" },
    new CardBlock { Id = "fixture_air", BlockId = AirId, Passable = BlockPassableType.Any, Transparent = true, LightTransparent = true, SkylightTransparent = true },
    new CardBlock { Id = "fixture_floor", BlockId = FloorId, Passable = BlockPassableType.None, Solid = true, Grounded = true }
]);

((UnitDataPlayer)hero.Data!).Class = brawn.Key;
((UnitDataPlayer)hero.Data!).Gears = [gear.Key]; // keys exist only after Replicate

var blocks = new byte[SizeX * SizeY * SizeZ * 6];
for (var x = 0; x < SizeX; x++)
for (var y = 0; y < FloorTop; y++)
for (var z = 0; z < SizeZ; z++)
    BitConverter.TryWriteBytes(blocks.AsSpan(((x * SizeY + y) * SizeZ + z) * 6, 2), FloorId);

var devicePos = new Vector3(8.5f, FloorTop + 0.5f, 8.5f);
var mapData = new MapData
{
    Match = MatchType.ShieldCapture,
    Properties = new MapDataProps(),
    Size = new Vector3s(SizeX, SizeY, SizeZ),
    BlocksData = blocks.Zip(0).ToArray(),
    SpawnPoints = [new MapSpawnPoint { Team = TeamType.Team1, Label = SpawnPointLabel.Base, Position = new Vector3(3f, FloorTop, 3f) }],
    Units = [new MapUnit { UnitKey = device.Key, Team = TeamType.Team1, Position = devicePos }]
};

var players = new ConcurrentDictionary<uint, PlayerLobbyState>();
foreach (var id in new uint[] { 1, 2, 3 })
    players[id] = new PlayerLobbyState { PlayerId = id, Team = TeamType.Team1, Hero = hero.Key, Nickname = $"p{id}" };

var zone = new GameZone(Stub<IServiceZone>(), Stub<IServiceZone>(), Stub<IBuffer>(), Stub<ISender>(), mapData,
    Stub<IGameInitiator>(new() { ["GetGameMode"] = mode.Key, ["get_GameInstanceId"] = "fixture" }), players);

T Field<T>(string name) => (T)typeof(GameZone).GetField(name, Any)!.GetValue(zone)!;
object? Call(string name, params object?[] args) => typeof(GameZone).GetMethod(name, Any)!.Invoke(zone, args);
void Tick(ulong n) => ((Action)Call("OnTick", n)!)();

// Everything runs on the zone's own action queue, exactly as live ticks do.
T OnZone<T>(Func<T> body)
{
    var done = new TaskCompletionSource<T>();
    zone.EnqueueAction(() => { try { done.SetResult(body()); } catch (Exception e) { done.SetException(e); } });
    return done.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
}

var zoneData = Field<ZoneData>("_zoneData");
var deviceSpawnId = OnZone(() => Field<Dictionary<uint, Unit>>("_playerSpawnPoints").Keys.Single());
var baseSpawnId = OnZone(() => zoneData.SpawnPoints.Keys.Single(k => k != deviceSpawnId));
var units = OnZone(() => new uint[] { 1, 2, 3 }.Select(id => (Unit)Call("CreatePlayerUnit", id, Stub<IServiceZone>())!).ToList());
foreach (var u in units) u.ZoneService = Stub<IServiceZone>(); // as SendLoadZone does for a joined player
Check(units.All(u => u.PlayerId is not null && !u.IsDead), "three live player units created through the zone");


long clock = 10000;
typeof(GameZone).GetField("_rallyClock", Any)!.SetValue(zone, (Func<long>)(() => clock));
Field<Dictionary<uint,long>>("_rallyCombatUntil").Clear();
var host = units[0]; var guest = units[1]; var second = units[2];
var grounded = Field<Dictionary<uint,(Vector3 Feet, Vector3 Spawn, long At)>>("_rallyGrounded");
void Move(Unit unit, Vector3 pos) {
    unit.Transform.Position=pos;
    Call("UnitMoved", unit, 0UL, unit.Transform, pos);
}
SpawnPointLockType State(Unit? arriving = null) => StateAt(out _, arriving);
SpawnPointLockType StateAt(out Vector3 spot, Unit? arriving = null) {
    object?[] args=[host, arriving, Vector3.Zero];
    var state=(SpawnPointLockType)typeof(GameZone).GetMethod("RallyState", Any)!.Invoke(zone,args)!;
    spot=(Vector3)args[2]!;
    return state;
}
OnZone(() => {
    Move(host,new Vector3(8.5f,FloorTop+.08f,8.5f));
    Move(guest,new Vector3(2.5f,FloorTop+.08f,2.5f));
    Move(second,new Vector3(3.5f,FloorTop+.08f,2.5f));
    Check(State()==SpawnPointLockType.Free,"Brawn carrier is eligible on open ground");
    var tuned=new CardPerk { Id=ClassPerkCatalogue.BrawnId, SlotType=PerkSlotType.Class, ClassPerk=new ClassPerkBalance { OutOfCombatSeconds=2 } };
    catalogue.Replicate(catalogue.All.Append(tuned).ToList());
    Call("MarkRallyCombat",host);
    clock+=1999;Check(State()==SpawnPointLockType.ServerBlocked,"CDB Brawn quiet period blocks early spawn");
    clock++;Check(State()==SpawnPointLockType.Free,"CDB Brawn two second quiet period expires");
    catalogue.Replicate(catalogue.All.Where(c=>c.Id!=tuned.Id).ToList());
    clock+=5000;

    Check(State(host)==SpawnPointLockType.ServerBlocked,"cannot spawn on yourself");
    // A jumping carrier is a spawn point while the ground under them is at most 3.5 blocks down:
    // teammates appear on that ground beside them. Higher flight and big falls stay blocked.
    var ground=host.Transform.Position;
    Check(StateAt(out var groundSpot)==SpawnPointLockType.Free,"grounded carrier records a take-off spot");
    host.Transform.IsJump=true;host.Transform.SetLocalVelocity(new Vector3(0,6,0));
    Move(host,ground+new Vector3(0,1.5f,0));
    Check(StateAt(out var jumpSpot)==SpawnPointLockType.Free && jumpSpot==groundSpot,"rising jump offers the spot on the ground below");
    Move(host,ground+new Vector3(.8f,2.5f,0));clock+=1500;
    Check(State()==SpawnPointLockType.Free,"jump apex 2.5 blocks up is eligible");
    clock++;Check(State()==SpawnPointLockType.Free,"a long jump over nearby ground stays eligible");clock-=1501;
    Move(host,ground+new Vector3(0,3.4f,0));Check(State()==SpawnPointLockType.Free,"3.4 blocks above the ground is eligible");
    Move(host,ground+new Vector3(0,3.6f,0));Check(State()==SpawnPointLockType.ServerBlocked,"flying more than 3.5 blocks up blocked");
    Move(host,ground+new Vector3(0,-1.1f,0));Check(State()==SpawnPointLockType.ServerBlocked,"carrier inside the floor blocked");
    Move(host,ground+new Vector3(-5,1,0));
    Check(StateAt(out var awaySpot)==SpawnPointLockType.Free && MathF.Abs(awaySpot.Y-ground.Y)<.01f &&
          Vector2.Distance(new Vector2(awaySpot.X,awaySpot.Z),new Vector2(host.Transform.Position.X,host.Transform.Position.Z))<1.3f,
          $"jumping away spawns on the ground beside the carrier ({awaySpot})");
    Move(host,ground+new Vector3(0,1,0));host.Transform.IsWallClimb=true;Check(State()==SpawnPointLockType.ServerBlocked,"wall climb blocked");host.Transform.IsWallClimb=false;
    host.Transform.IsDash=true;Check(State()==SpawnPointLockType.ServerBlocked,"dash blocked");host.Transform.IsDash=false;
    host.Transform.IsGroundSlam=true;Check(State()==SpawnPointLockType.ServerBlocked,"ground slam blocked");host.Transform.IsGroundSlam=false;
    Move(host,ground);host.Transform.IsJump=false;host.Transform.SetLocalVelocity(new Vector3(0,2,0));
    Check(State()==SpawnPointLockType.Free,"take-off with upward motion on the ground is eligible");
    grounded.Clear();host.Transform.IsJump=true;Move(host,ground+new Vector3(0,3.6f,0));
    Check(State()==SpawnPointLockType.ServerBlocked,"high jump without a recent take-off spot blocked");
    host.Transform.IsJump=false;Move(host,ground);host.Transform.SetLocalVelocity(Vector3.Zero);
    host.Transform.SetLocalVelocity(new Vector3(0,-1,0));Check(State()==SpawnPointLockType.Free,"standing client stick-to-ground velocity is eligible");
    host.Transform.SetLocalVelocity(new Vector3(0,-7.5f,6.5f));Check(State()==SpawnPointLockType.Free,"walking client stick-to-ground velocity is eligible");host.Transform.SetLocalVelocity(Vector3.Zero);
    Move(host,new Vector3(8.5f,FloorTop+3,8.5f));Check(State()==SpawnPointLockType.Free,"airborne without the jump flag (stepping off, knocked up) is eligible over near ground");
    grounded.Clear();
    Move(host,new Vector3(.2f,FloorTop+.08f,8.5f));Check(State()==SpawnPointLockType.ServerBlocked,"unsupported footprint at map edge blocked");
    Move(host,new Vector3(8.5f,FloorTop+.08f,8.5f));
    host.IsDead=true;Check(State()==SpawnPointLockType.ServerBlocked,"dead carrier blocked");host.IsDead=false;
    host.IsActive=false;Check(State()==SpawnPointLockType.ServerBlocked,"disconnected carrier blocked");host.IsActive=true;
    guest.Team=TeamType.Team2;Check(State(guest)==SpawnPointLockType.ServerBlocked,"opponent cannot use rally point");guest.Team=TeamType.Team1;
    brawn.Type=HeroClassType.Brains;Check(State()==SpawnPointLockType.ServerBlocked,"non-Brawn hero has no perk");brawn.Type=HeroClassType.Brawn;
    var map=zoneData.BlocksData;
    void SetBlock(int x,int y,int z,ushort id) { var block=map[x,y,z];block.Id=id; }
    // A low roof fits a crouched carrier but not an arriving standing hero.
    for(int x=6;x<=10;x++)for(int z=6;z<=10;z++)SetBlock(x,FloorTop+1,z,FloorId);
    Check(State()==SpawnPointLockType.WorldBlocked,"low ceiling blocks standing spawn volume");
    for(int x=6;x<=10;x++)for(int z=6;z<=10;z++)SetBlock(x,FloorTop+1,z,AirId);
    for(int x=7;x<=9;x++)for(int z=7;z<=9;z++)if(x!=8 || z!=8)SetBlock(x,FloorTop,z,FloorId);
    Check(State()==SpawnPointLockType.WorldBlocked,"one-person pocket cannot spawn a second player or through walls");
    for(int x=7;x<=9;x++)for(int z=7;z<=9;z++)if(x!=8 || z!=8)SetBlock(x,FloorTop,z,AirId);
    for(int x=6;x<=10;x++)for(int z=6;z<=10;z++)if(x!=8 || z!=8)SetBlock(x,FloorTop-1,z,AirId);
    Check(State()==SpawnPointLockType.WorldBlocked,"single supported block with surrounding drops cannot spawn a guest");
    for(int x=6;x<=10;x++)for(int z=6;z<=10;z++)SetBlock(x,FloorTop-1,z,FloorId);
    host.SetGear(gear.Key);
    zone.ReceivedCastRequest(host.PlayerId!.Value,new CastData {ToolIndex=0,ShotPos=host.Transform.Position,Shots=[new ShotData{TargetPos=Vector3.Zero}]});
    Check(State()==SpawnPointLockType.ServerBlocked,"firing even a missed shot starts combat timer");
    clock+=4999;Check(State()==SpawnPointLockType.ServerBlocked,"4999ms is still in combat");
    clock++;Check(State()==SpawnPointLockType.Free,"exactly five seconds allows spawning");
    Call("UnitIsDamaged",host,1f,new ImpactData{CasterPlayerId=guest.PlayerId,CasterUnitId=guest.Id});
    Check(State()==SpawnPointLockType.Free,"friendly damage does not start enemy-combat timer");
    guest.Team=TeamType.Team2;
    Call("UnitIsDamaged",host,1f,new ImpactData{CasterPlayerId=guest.PlayerId,CasterUnitId=guest.Id});
    Check(State()==SpawnPointLockType.ServerBlocked,"enemy damage starts combat timer");
    clock+=4000;Call("UnitIsDamaged",host,1f,new ImpactData{CasterPlayerId=guest.PlayerId,CasterUnitId=guest.Id});
    clock+=1000;Check(State()==SpawnPointLockType.ServerBlocked,"later damage resets the full five seconds");clock+=4000;guest.Team=TeamType.Team1;
    Check(State()==SpawnPointLockType.Free,"quiet period after last damage expires");
    Call("RefreshRallySpawns");
    return 0;
});
var rallyId=Field<Dictionary<uint,uint>>("_rallyPlayers").Single(p=>p.Value==host.PlayerId).Key;
OnZone(() => {
    Check((rallyId&0x80000000u)!=0,"mobile marker has distinct protocol ID");
    Check(zoneData.SpawnPoints[rallyId].Pos==host.Transform.Position,"minimap marker starts at carrier");
    Move(host,host.Transform.Position+Vector3.UnitX);clock+=100;Call("RefreshRallySpawns");
    Check(zoneData.SpawnPoints[rallyId].Pos==host.Transform.Position,"minimap marker follows movement");
    zone.ReceivedSelectSpawnPoint(guest.PlayerId!.Value,rallyId);
    Check(zoneData.PlayerSpawnPoints[guest.PlayerId.Value]==rallyId,"live rally can be reserved");
    host.IsDead=true;clock+=100;Call("RefreshRallySpawns");
    Check(zoneData.SpawnPoints[rallyId].Team==TeamType.Neutral && zoneData.PlayerSpawnPoints[guest.PlayerId.Value]==null,"dead carrier hides marker and releases guest");
    zone.ReceivedSelectSpawnPoint(guest.PlayerId.Value,rallyId);
    Check(zoneData.PlayerSpawnPoints[guest.PlayerId.Value]==null,"dead carrier cannot be reserved again");
    host.IsDead=false;clock+=100;Call("RefreshRallySpawns");
    Check(zoneData.SpawnPoints[rallyId].Team==host.Team,"revived carrier restores marker");
    using(var wire=new MemoryStream()) {
        zoneData.SpawnPoints[rallyId].Write(new BinaryWriter(wire));wire.Position=0;
        var decoded=SpawnPoint.ReadRecord(new BinaryReader(wire));
        Check(decoded.Id==rallyId && decoded.Owner==host.PlayerId && decoded.Pos==host.Transform.Position,"existing spawn protocol roundtrips mobile ID, owner and position");
    }
    guest.Team=TeamType.Team2;var before=zoneData.PlayerSpawnPoints.GetValueOrDefault(guest.PlayerId!.Value);
    zone.ReceivedSelectSpawnPoint(guest.PlayerId.Value,rallyId);
    Check(zoneData.PlayerSpawnPoints.GetValueOrDefault(guest.PlayerId.Value)==before,"forged enemy selection rejected");guest.Team=TeamType.Team1;
    // Both guests can reserve the point during combat, but still have to wait for a safe respawn.
    Call("MarkRallyCombat",host);
    Check(State()==SpawnPointLockType.ServerBlocked,"rally point starts the reservation test locked");
    foreach(var u in new[]{guest,second}) {
        u.IsDead=true;u.IsDropped=true;u.RespawnTime=DateTimeOffset.Now.AddSeconds(-1);
        zone.ReceivedSelectSpawnPoint(u.PlayerId!.Value,rallyId);
        Check(zoneData.PlayerSpawnPoints.GetValueOrDefault(u.PlayerId.Value)==rallyId,"ally can preselect a locked rally point");
    }
    var landed=host.Transform.Position;host.Transform.IsJump=true;Move(host,landed+new Vector3(0,4,0));Tick(1);
    Check(guest.IsDead && second.IsDead,"carrier flight after selection blocks actual respawn");host.Transform.IsJump=false;Move(host,landed);
    guest.RespawnTime=DateTimeOffset.Now.AddHours(1);second.RespawnTime=DateTimeOffset.Now.AddHours(1);clock+=100;Tick(2);
    Check(guest.IsDead && second.IsDead,"rally point does not bypass normal respawn timers");
    guest.RespawnTime=DateTimeOffset.Now.AddSeconds(-1);second.RespawnTime=DateTimeOffset.Now.AddSeconds(-1);
    Call("MarkRallyCombat",host);Tick(1);
    Check(guest.IsDead && second.IsDead,"combat after selection blocks actual respawn");
    clock+=5000;Tick(2);
    Check(!guest.IsDead && !second.IsDead,"both guests can spawn when two distinct nearby spots are free");
    Check(Vector3.Distance(guest.Transform.Position,second.Transform.Position)>.9f,"simultaneous guests never overlap");
    Check(Vector3.Distance(guest.Transform.Position,host.Transform.Position)>.9f,"guest never overlaps the carrier");
    Check(Vector3.Distance(guest.Transform.Position,host.Transform.Position)<1.3f,"guest spawns beside current carrier position");
    // Real respawn tick while the carrier is mid-jump lands the guest on the ground beside them.
    var takeOff=host.Transform.Position;clock+=100;Call("RefreshRallySpawns");
    guest.IsDead=true;guest.IsDropped=true;guest.RespawnTime=DateTimeOffset.Now.AddSeconds(-1);
    Move(guest,new Vector3(2.5f,FloorTop+.08f,12.5f));zone.ReceivedSelectSpawnPoint(guest.PlayerId!.Value,rallyId);
    host.Transform.IsJump=true;Move(host,takeOff+new Vector3(0,1.5f,0));clock+=200;Tick(3);
    Check(!guest.IsDead,"guest respawns while the carrier is jumping");
    Check(MathF.Abs(guest.Transform.Position.Y-takeOff.Y)<.01f && Vector3.Distance(guest.Transform.Position,takeOff)<1.3f,"jump respawn lands on the ground under the carrier");
    // Mid-jump far from where the carrier took off (no recent take-off spot): still spawns beside them.
    var farAway=takeOff+new Vector3(-4,0,0);
    guest.IsDead=true;guest.IsDropped=true;guest.RespawnTime=DateTimeOffset.Now.AddSeconds(-1);
    Move(guest,new Vector3(2.5f,FloorTop+.08f,12.5f));zone.ReceivedSelectSpawnPoint(guest.PlayerId!.Value,rallyId);
    grounded.Clear();Move(host,farAway+new Vector3(0,2.5f,0));clock+=200;Tick(3);
    Check(!guest.IsDead && MathF.Abs(guest.Transform.Position.Y-farAway.Y)<.01f &&
          Vector2.Distance(new Vector2(guest.Transform.Position.X,guest.Transform.Position.Z),new Vector2(farAway.X,farAway.Z))<1.3f,
          $"guest respawns under a carrier mid-jump with no take-off spot ({guest.Transform.Position})");
    host.Transform.IsJump=false;Move(host,takeOff);
    return 0;
});
zone.Stop();
Console.WriteLine($"Brawn rally fixture passed: {checks} checks.");

static T Stub<T>(Dictionary<string, object?>? returns = null) where T : class
{
    var proxy = DispatchProxy.Create<T, StubProxy>();
    ((StubProxy)(object)proxy).Returns = returns ?? [];
    return proxy;
}

public class StubProxy : DispatchProxy
{
    public Dictionary<string, object?> Returns = [];
    protected override object? Invoke(MethodInfo? method, object?[]? args)
    {
        if (method is null) return null;
        if (Returns.TryGetValue(method.Name, out var value)) return value;
        var type = method.ReturnType;
        if (type == typeof(void)) return null;
        if (type == typeof(bool)) return method.Name is "UsesPhaseBarriers" or "AllowsTeamCommunication";
        return type.IsValueType ? Activator.CreateInstance(type) : null;
    }
}
