using System.Numerics;
using System.Linq.Expressions;
using System.Text.Json;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;

void Check(bool ok, string message)
{
    if (!ok) throw new Exception(message);
    Console.WriteLine("PASS " + message);
}
var ctor = typeof(UnitUpdater).GetConstructors().Single();
var callbacks = ctor.GetParameters().Select(p => {
    var invoke = p.ParameterType.GetMethod("Invoke")!;
    var parameters = invoke.GetParameters().Select(a => Expression.Parameter(a.ParameterType, a.Name)).ToArray();
    return (object)Expression.Lambda(p.ParameterType, Expression.Default(invoke.ReturnType), parameters).Compile();
}).ToArray();
var updater = (UnitUpdater)ctor.Invoke(callbacks);
var catalogue = (ServerCatalogue)Databases.Catalogue;
using var json = JsonDocument.Parse(File.ReadAllText(args[0]));
var cards = json.RootElement.EnumerateArray().Where(c => c.GetProperty("_id").GetString()!.Contains("vesper"))
    .Select(c => JsonSerializer.Deserialize<Card>(c.GetRawText(), JsonHelper.DefaultSerializerSettings)!).ToList();
cards.Add(new CardGlobalLogic { Id="global_logic" });
cards.Add(new CardBlock { Id="air", BlockId=0, Passable=BlockPassableType.Any, Transparent=true, LightTransparent=true, SkylightTransparent=true });
cards.Add(new CardBlock { Id="wall", BlockId=1, Passable=BlockPassableType.None, Solid=true, Grounded=true });
catalogue.Replicate(cards);
var data = new byte[6+16*16*16*6];
for (int i = 0; i < 6; i+=2) data[i]=16;
for (int x=0; x<16; x++)
for (int y=0; y<16; y++) data[6+((x*16+y)*16+9)*6]=1;
var map = new MapBinary(data.Zip(0).ToArray(),0,new MapUpdater((_,_)=>{},(_,_)=>{},_=>{},_=>true));
var gun = new Key("gear_vesper_revolver");
var guard = VesperState.Guard;
Unit Player(uint id, TeamType team, float z)
{
    var u = new Unit(id,new UnitInit { Key=VesperState.Hero, PlayerId=id, Team=team, Gears=[gun,guard] },updater);
    u.Transform.Position=new Vector3(4,3,z);
    u.UpdateData(new UnitUpdate { Health=100, CurrentGear=gun });
    return u;
}
var player=Player(1,TeamType.Team1,2);
var enemy=Player(2,TeamType.Team2,7);
var state=player.Vesper!;
var now=Environment.TickCount64;
var clock=DateTimeOffset.UtcNow;
bool Shared(int n) => player.Gears.All(g=>g.Tools[1].GetAmmoData()!.Pool==n);
void Dash(Key gear,long elapsed)
{
    player.SetGear(gear);
    var t=clock.AddMilliseconds(elapsed);
    Check(player.DashCharge.Start(player,1,t) && player.DashCharge.Finish(player,1,t,out _) &&
          player.DashCharge.Consume(player,1,t,out _) && state.Spend(now+elapsed),"authorized M2 dash");
}
Check(Shared(3) && player.Gears[1].Tools[0].Tool is ToolShot && player.Gears[1].Tools[0].GetAmmoData()==null,"initial charges and free M1 guard");
Dash(gun,0);
Check(Shared(2) && player.Gears[0].Ammo[0].Mag==6,"pistol ammo independent");
Dash(guard,500);
Dash(gun,1000);
player.ReloadAmmo();
player.AddAmmo(5);
player.AddAmmoPercent(1);
Check(Shared(0) && !player.DashCharge.Start(player,1,clock.AddSeconds(2)),"no fourth dash via reload or pickup");
state.Tick(now+10999,[enemy],map);
Check(Shared(0),"timer restarts on last dash");
state.Tick(now+11000,[enemy],map);
Check(Shared(3),"full reset at ten seconds");
void Reverse(long elapsed, float z, bool expectHit)
{
    Dash(guard,elapsed);
    enemy.Transform.Position=new Vector3(4,3,z);
    var hp=enemy.HealthPercentage;
    var before=player.HealthPercentage;
    var t=now+elapsed;
    Check(state.Begin(t) && !state.Begin(t+1),"guard cannot stack");
    var hit = new DamageData(0,0,12,0,0,0,0,0,false,false,false,false);
    player.TakeDamage(hit,enemy.CreateImpactData(),false,enemy,enemy.Team);
    player.TakeDamage(hit,enemy.CreateImpactData(),false,enemy,enemy.Team);
    Check(before==player.HealthPercentage,"incoming damage absorbed");
    state.Tick(t+1499,[enemy],map);
    Check(Shared(2) && hp==enemy.HealthPercentage,"no early release");
    state.Tick(t+1500,[enemy],map);
    Check(Shared(expectHit?3:2) && (hp>enemy.HealthPercentage)==expectHit,expectHit?"return hit refills both":"blocked or missed return does not refill");
    if (expectHit) Check(enemy.GetUpdateData().Health==76,"two absorbed hits returned exactly once");
    state.Tick(t+10000,[enemy],map);
}
Reverse(12000,7,true);
Reverse(23000,12,false);
Reverse(34000,1,false);
Dash(guard,45000);
enemy.Transform.Position=new Vector3(4,3,7);
Check(state.Begin(now+45000),"unfed guard");
state.Tick(now+46500,[enemy],map);
Check(Shared(2),"empty guard cannot trigger the passive");
