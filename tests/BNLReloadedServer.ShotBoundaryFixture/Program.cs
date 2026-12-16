using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;

int checks = 0;
void Check(bool ok, string name) { if (!ok) throw new Exception(name); checks++; Console.WriteLine("PASS " + name); }
var sandbox = Path.Combine(AppContext.BaseDirectory, "fixture-sandbox");
Directory.CreateDirectory(Path.Combine(sandbox, "Configs"));
File.WriteAllText(Path.Combine(sandbox,"Configs/configs.json"), """{"master_host":"127.0.0.1","master_public_host":"127.0.0.1","region_name":"fixture","region_icon":"fixture"}""");
Directory.SetCurrentDirectory(sandbox);
((ServerCatalogue)Databases.Catalogue).Replicate([
    new CardUnit { Id="fixture_mine", Data=new UnitDataLandmine { TriggerRadius=2 } },
    new CardBlock { Id="fixture_brick", BlockId=12, Solid=true, Destructible=true, Health=new Health { MaxHealth=100, Toughness=6 } },
    new CardBlock { Id="fixture_crate", BlockId=13, Solid=true, Destructible=true, Health=new Health { MaxHealth=50, Toughness=4 } },
    new CardBlock { Id="block_foam_soap", BlockId=14, Solid=true, Destructible=true, SplashResistance=82, Health=new Health { MaxHealth=80, Toughness=8 } },
    new CardBlock { Id="air", BlockId=0, Replaceable=true },
    new CardBlock { Id="block_foam", BlockId=11, Solid=true, Destructible=true, Health=new Health { MaxHealth=10 } },
    new CardUnit { Id="fixture_device", Health=new UnitHealth { Health=new Health { HealthType=HealthType.World } } },
    new CardUnit { Id="fixture_player", Health=new UnitHealth { Health=new Health { HealthType=HealthType.Player } } },
    new CardBlock { Id="block_metal", BlockId=10, Solid=true, Destructible=false },
    new CardBlock { Id="block_force_gate", BlockId=50, Solid=true, Destructible=true },
    new CardBlock { Id="block_force_gate_disco", BlockId=67, Solid=true, Destructible=true }
]);
var size = new Vector3s(12,12,12);
var map = new MapBinary(3,new byte[12*12*12*6].Zip(0).ToArray(),size,-1,
    new MapUpdater((_,_)=>{},(_,_)=>{},_=>{},_=>true));
void Put(int x,int y,int z,ushort id) { var block=map[new Vector3s(x,y,z)]; block.Id=id; }
var from = new Vector3(2.5f,5.5f,5.5f);
Put(5,5,5,10);
Check(map.TraceShotBoundary(from,new Vector3(9,5.5f,5.5f),out var point,out var normal) && point.X==5 && normal.X==-1,"fast shot stops at metal entrance");
Check(map.TraceShotBoundary(new Vector3(5.5f,5.5f,5.5f),from,out point,out _),"shot spawned inside metal cannot escape");
Put(5,5,5,50); Put(6,5,5,67);
Check(!map.TraceShotBoundary(from,new Vector3(5.5f,5.5f,5.5f),out _,out _),"shot can reach a target inside gate");
Check(!map.TraceShotBoundary(new Vector3(5.5f,5.5f,5.5f),new Vector3(6.5f,5.5f,5.5f),out _,out _),"connected normal and disco gates form one volume");
Check(map.TraceShotBoundary(from,new Vector3(9,5.5f,5.5f),out point,out normal) && point.X==7 && normal.X==1,"outside shot stops at far gate boundary");
Check(map.TraceShotBoundary(new Vector3(5.5f,5.5f,5.5f),from,out point,out normal) && point.X==5 && normal.X==-1,"inside shot stops at near boundary");
Check(!map.TraceShotBoundary(from,from,out _,out _),"zero length segment is safe");
foreach(var dir in new[]{Vector3.UnitX,-Vector3.UnitX,Vector3.UnitY,-Vector3.UnitY,Vector3.UnitZ,-Vector3.UnitZ}) {
    var origin=new Vector3(5.5f);
    Check(map.TraceShotBoundary(origin,origin+dir*5,out point,out normal) && Vector3.Dot(normal,dir)>.99f,"gate exits along " + dir);
}
// Exercise the server's actual hit correction, including removal of a target behind cover.
const BindingFlags Flags=BindingFlags.NonPublic|BindingFlags.Instance;
var zone=(GameZone)RuntimeHelpers.GetUninitializedObject(typeof(GameZone));
var data=(ZoneData)RuntimeHelpers.GetUninitializedObject(typeof(ZoneData)); data.BlocksData=map;
typeof(GameZone).GetField("_zoneData",Flags)!.SetValue(zone,data);
var constrain=typeof(GameZone).GetMethod("ConstrainShotHit",Flags)!;
var corrected=(HitData)constrain.Invoke(zone,[from,new HitData{InsidePoint=new Vector3(9,5.5f,5.5f),TargetId=99,Crit=true}])!;
Check(corrected.TargetId==null && corrected.Crit==false && Math.Abs(corrected.InsidePoint.X-6.99f)<.001f,"server removes damage target beyond gate and hits gate instead");
Put(6,5,5,0);
// A metal wall, with an exposed player and a covered player in blast radius.
for(int y=0;y<12;y++)for(int z=0;z<12;z++)Put(5,y,z,10);
Unit Dummy(Vector3s cell) { var unit=(Unit)RuntimeHelpers.GetUninitializedObject(typeof(Unit));unit.OverlappingMapBlocks=[cell];return unit; }
var exposed=Dummy(new Vector3s(3,5,5)); var covered=Dummy(new Vector3s(6,5,5));
var damage=DamageData.ZeroDamage with { EnemyDamage=100 };
foreach(bool raycast in new[]{false,true}) {
    typeof(ConfigDatabase).GetField("_configs",Flags)!.SetValue(Databases.ConfigDatabase,
        new Configs{MasterHost="127.0.0.1",MasterPublicHost="127.0.0.1",RegionName="fixture",RegionIcon="fixture",UseRaycastExplosions=raycast});
    var result=map.SplashDamageBlocks([new Vector3(5.01f,5.5f,5.5f),new Vector3(4.96f,5.5f,5.5f)],damage,new ImpactData(),4,[exposed,covered],null,TeamType.Team1);
    Check(result.hitUnits.Contains(exposed),"front of metal takes splash, raycast="+raycast);
    Check(!result.hitUnits.Contains(covered),"behind metal takes no splash, raycast="+raycast);
    result=map.SplashDamageBlocks([new Vector3(5.5f)],damage,new ImpactData(),4,[exposed,covered],null,TeamType.Team1);
    Check(result.hitUnits.Count==0,"blast entirely inside metal cannot leak, raycast="+raycast);
}
// A contact blast can break cover and reach players in the same tick, but a
// device must have an opening before that blast changes any terrain.
var device = Dummy(new Vector3s(6,5,5)); device.Key = Catalogue.Key("fixture_device");
var player = Dummy(new Vector3s(6,5,5)); player.Key = Catalogue.Key("fixture_player"); player.PlayerId = 1;
var front = Dummy(new Vector3s(3,5,5)); front.Key = device.Key;
var blast = damage with { EnemyDeviceDamage=100, BlockDamage=100 };
foreach (var raycast in new[]{false,true})
{
    typeof(ConfigDatabase).GetField("_configs",Flags)!.SetValue(Databases.ConfigDatabase,
        new Configs{MasterHost="127.0.0.1",MasterPublicHost="127.0.0.1",RegionName="fixture",RegionIcon="fixture",UseRaycastExplosions=raycast});
    var wall = new Vector3s(5,5,5);
    Put(5,5,5,11);
    var hit = map.SplashDamageBlocks([new Vector3(5.01f,5.5f,5.5f),new Vector3(4.96f,5.5f,5.5f)],
        blast,new ImpactData(),4,[front,device,player],null,TeamType.Team1);
    Check(hit.hitUnits.Contains(player), $"player still receives splash when wall breaks, raycast={raycast}");
    Check(hit.hitUnits.Contains(front), $"exposed device on impact side receives splash, raycast={raycast}");
    Check(map[wall].IsAir, $"wall takes normal damage, raycast={raycast}");
    Check(!hit.hitUnits.Contains(device), $"same blast cannot hit a device behind intact cover, raycast={raycast}");
    hit = map.SplashDamageBlocks([new Vector3(4.5f,5.5f,5.5f)],blast,new ImpactData(),4,[device],null,TeamType.Team1);
    Check(hit.hitUnits.Contains(device), $"next blast reaches device through opening, raycast={raycast}");

    // A hole elsewhere in the wall is not enough. One exposed cell of a
    // two-block device is enough, and it should still receive only one hit.
    Put(5,5,5,11);
    Put(5,6,5,0);
    var upper = new Vector3s(6,6,5);
    device.OverlappingMapBlocks.Add(upper);
    hit = map.SplashDamageBlocks([new Vector3(4.5f,6.5f,5.5f)],blast,new ImpactData(),4,[device],null,TeamType.Team1);
    Check(hit.hitUnits.Count(u => u == device) == 1, $"exposed upper cell takes one hit, raycast={raycast}");
    device.OverlappingMapBlocks.Remove(upper);
    Put(5,5,5,11);
    hit = map.SplashDamageBlocks([new Vector3(4.5f,5.5f,5.5f)],blast,new ImpactData(),4,[device,player],null,TeamType.Team1);
    Check(!hit.hitUnits.Contains(device), $"off-axis hole cannot leak through wall, raycast={raycast}");
    Check(hit.hitUnits.Contains(player), $"player still receives ordinary splash, raycast={raycast}");
    Put(5,6,5,10);
    Put(5,5,5,11);
    hit = map.SplashDamageBlocks([new Vector3(5.99f,5.5f,5.5f),new Vector3(6.04f,5.5f,5.5f)],
        blast,new ImpactData(),4,[front,device],null,TeamType.Team1);
    Check(hit.hitUnits.Contains(device) && !hit.hitUnits.Contains(front), $"reverse face protects opposite device, raycast={raycast}");
}
// Production raycast mode. A mine and a hero beside a metal corner can
// see one another even when the line between their voxel centres is blocked.
var mine = Dummy(new Vector3s(4,5,4));
mine.Key = Catalogue.Key("fixture_mine");
var near = Dummy(new Vector3s(6,5,5));
near.Key = player.Key;
near.PlayerId = 2;
near.Transform = new ZoneTransform { Position = new Vector3(6.1f,5.5f,5.85f) };
var minePoint = new Vector3(4.85f,5.5f,4.98f);
Put(5,5,4,10); Put(5,5,5,0);
var mineHits = map.SplashDamageBlocks([minePoint],damage,new ImpactData(),3.5f,[near],mine,TeamType.Team1);
Check(mineHits.hitUnits.Count(u=>u==near)==1,"exposed player beside mine corner takes one hit");
Put(5,5,5,10);
mineHits = map.SplashDamageBlocks([minePoint],damage,new ImpactData(),3.5f,[near],mine,TeamType.Team1);
Check(!mineHits.hitUnits.Contains(near),"solid metal still blocks mine damage");

// Isolate the historical card values from current catalogue balance.
float Remaining(int x,int y,int z)
{
    var pos = new Vector3s(x,y,z);
    var block = map[pos];
    if(block.Id==0)return 0;
    var exact = (float)typeof(MapBinary).GetMethod("ExactDamage",Flags)!.Invoke(map,[pos])!;
    return block.Card.Health!.MaxHealth*(1-exact/255f);
}
void ResetWall()
{
    map = new MapBinary(3,new byte[12*12*12*6].Zip(0).ToArray(),size,-1,
        new MapUpdater((_,_)=>{},(_,_)=>{},_=>{},_=>true));
}
void Blast()=>map.SplashDamageBlocks([new Vector3(5.5f)],damage with {BlockDamage=200.5f},new ImpactData(),3,[],null,TeamType.Team1);
void ExpectHp(int x,int y,int z,float hp,string label)
{
    float actual=Remaining(x,y,z);
    Check(Math.Abs(actual-hp)<.15f,$"{label}: {actual} vs {hp}");
}
ResetWall();
Put(6,5,5,12);Put(7,5,5,12);Put(6,6,5,12);Put(7,7,5,12);
Put(5,5,6,14);Put(5,5,7,12);Put(5,8,5,14);Put(6,8,5,13);
Blast();
ExpectHp(7,5,5,12.2f,"axial brick");
ExpectHp(7,7,5,56.1f,"diagonal brick");
ExpectHp(5,5,6,45.5f,"near foam");
ExpectHp(5,5,7,100,"foam shields its descendants");
ExpectHp(5,8,5,45.5f,"open-air damage at radius");
ExpectHp(6,8,5,50,"outside radius");
ResetWall();
Put(6,6,5,13);Put(7,7,5,12);Put(6,5,5,14);
Blast();
ExpectHp(7,7,5,0,"off-path foam does not shield crate descendants");
ResetWall();
Put(6,6,5,10);Put(7,7,5,12);
Blast();
ExpectHp(7,7,5,100,"indestructible ancestor blocks propagation");
Console.WriteLine($"PASS {checks} checks");
