using System.Diagnostics;
using System.Linq.Expressions;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;

int checks=0;
void Check(bool ok,string message) { if(!ok)throw new Exception(message);checks++;Console.WriteLine("PASS "+message); }
var rules=new ActionScoreRules();rules.Validate();var ledger=new ActionScoreLedger(rules);
ledger.Grant(1,"Kill",50,false);ledger.Grant(1,"Headshot",10,false);
Check(ledger.Total(1)==60,"kill plus headshot is 60");
ledger.Grant(1,"Assist",25,true);Check(ledger.Total(1)==91,"one objective bonus is added");
ledger.Accumulate(2,"Healing",49,10,false);Check(ledger.Total(2)==0,"small healing ticks bank below threshold");
ledger.Accumulate(2,"Healing",1,10,false);Check(ledger.Total(2)==5,"actual healing accumulates into chunks");
ledger.Accumulate(2,"Healing",float.NaN,10,false);Check(ledger.Total(2)==5,"invalid continuous amount rejected");
ledger.Accumulate(2,"Device damage",100,20,true);Check(ledger.Total(2)==11,"device damage chunk includes objective bonus");
Check(ledger.DeviceValue(20)==5 && ledger.DeviceValue(400)==20 && ledger.DeviceValue(9999)==50,"device score scales with cost and clamps");
Check(ledger.Ready(1,"spot:9",0,15) && !ledger.Ready(1,"spot:9",14.9,15) && ledger.Ready(1,"spot:9",15,15),"spot cooldown boundary");
Check(ledger.Ready(2,"spot:9",1,15),"spot cooldown is per spotter");
using(var doc=JsonDocument.Parse(ledger.Snapshot(true)))Check(doc.RootElement.GetProperty("awards").GetArrayLength()==0,"join baseline does not replay old awards");
for(int i=0;i<400;i++)ledger.Grant(3,"Kill",50,false);
using(var doc=JsonDocument.Parse(ledger.Snapshot(false)))Check(doc.RootElement.GetProperty("awards").GetArrayLength()==256 && ledger.Total(3)==20000,"bounded event history retains complete totals");
foreach(string? json in new string?[]{null,ledger.Snapshot(false)})
{
 using var stream=new MemoryStream();new ZoneUpdate{ActionScoresJson=json,WeatherStartTime=123,ConquestStateJson="{}"}.Write(new BinaryWriter(stream));stream.Position=0;
 var received=ZoneUpdate.ReadRecord(new BinaryReader(stream));Check(received.ActionScoresJson==json && received.WeatherStartTime==123 && stream.Position==stream.Length,"score snapshot wire roundtrip "+(json==null?"absent":"present"));
}

using (var doc = JsonDocument.Parse(ledger.Snapshot(false, includeBreakdown: true,
    matchStats: new Dictionary<uint, Dictionary<ScoreType, float>> { [1] = new() { [ScoreType.DamageBase] = 13.5f } })))
{
    var stat = doc.RootElement.GetProperty("stats")[0];
    Check(stat.GetProperty("player").GetUInt32() == 1 &&
        stat.GetProperty("counters")[0].GetProperty("key").GetString() == "DamageBase" &&
        stat.GetProperty("counters")[0].GetProperty("value").GetSingle() == 13.5f,
        "final score snapshot includes attributed raw counters with fractional precision");
}
ledger.Published();
using(var doc=JsonDocument.Parse(ledger.Snapshot(false)))Check(doc.RootElement.GetProperty("awards").GetArrayLength()==0 && ledger.Total(3)==20000,"published awards clear without losing totals");
var trackerType=typeof(GameZone).Assembly.GetType("BNLReloadedServer.ServerTypes.MatchParticipationTracker")!;
var tracker=Activator.CreateInstance(trackerType,true)!;
var participant=new CompletedMatchPlayer { PlayerId=1 };
var tracked=(Dictionary<uint,CompletedMatchPlayer>)trackerType.GetField("_players",BindingFlags.Instance|BindingFlags.NonPublic)!.GetValue(tracker)!;tracked[1]=participant;
foreach(int cumulative in new[]{50,75,75})trackerType.GetMethod("SetResult")!.Invoke(tracker,new object?[]{1u,false,new Dictionary<PlayerMatchStatType,int>{{PlayerMatchStatType.ActionScore,cumulative},{PlayerMatchStatType.Kill,1}},cumulative,null,null,null,0});
Check(participant.TotalScore==75 && participant.Stats[PlayerMatchStatType.ActionScore]==75 && participant.Stats[PlayerMatchStatType.Kill]==3,"archive reconnect replaces cumulative score while retaining session statistics");
var flags=BindingFlags.Instance|BindingFlags.NonPublic;
var zone=(GameZone)RuntimeHelpers.GetUninitializedObject(typeof(GameZone));
void Set(string name,object value)=>typeof(GameZone).GetField(name,flags)!.SetValue(zone,value);
object? Call(string name,params object?[] values)=>typeof(GameZone).GetMethod(name,flags)!.Invoke(zone,name=="ScoreKill" && values.Length<7?values.Concat(Enumerable.Repeat<object?>(null,7-values.Length)).ToArray():values);
var data=(ZoneData)RuntimeHelpers.GetUninitializedObject(typeof(ZoneData));data.Phase=new ZonePhase{PhaseType=ZonePhaseType.Assault};
Set("_zoneData",data);Set("_gameInitiator",DispatchProxy.Create<IGameInitiator,EmptyInitiator>());Set("_actionScoreRules",rules);Set("_scoreClock",Stopwatch.StartNew());
var actual=new ActionScoreLedger(rules);Set("_actionScores",actual);Set("_cubeContributors",new Dictionary<uint,Dictionary<uint,double>>());
var units=new Dictionary<uint,Unit>();var players=new Dictionary<uint,Unit>();var ids=new Dictionary<uint,uint>();Set("_units",units);Set("_playerUnits",players);Set("_playerIdToUnitId",ids);
var ctor=typeof(UnitUpdater).GetConstructors().Single(c=>c.GetParameters().Length==20);
var callbacks=ctor.GetParameters().Select(p=> {var invoke=p.ParameterType.GetMethod("Invoke")!;return (object)Expression.Lambda(p.ParameterType,Expression.Default(invoke.ReturnType),invoke.GetParameters().Select(a=>Expression.Parameter(a.ParameterType,a.Name))).Compile();}).ToArray();
var updater=(UnitUpdater)ctor.Invoke(callbacks);
updater=updater with { GetPlayerFromPlayerId=id=>players.GetValueOrDefault(ids.GetValueOrDefault(id)), OnActionScore=(p,r,a,pos,t)=>Call("AwardAction",p,r,a,pos,t) };
var db=(ServerCatalogue)Databases.Catalogue;
var playerCard=new CardUnit {Id="score_player",Data=new UnitDataCommon(),Health=new UnitHealth{Health=new Health{MaxHealth=100,HealthType=HealthType.Player}}};
var cubeCard=new CardUnit {Id="score_cube",Labels=[UnitLabel.Objective],Data=new UnitDataCommon(),Health=new UnitHealth{Health=new Health{MaxHealth=100,HealthType=HealthType.Objective}}};
var deviceCard=new CardUnit {Id="unit_device_generic_radar_fixture",DeviceType=DeviceType.Device,BaseCost=400,Data=new UnitDataCommon(),Health=new UnitHealth{Health=new Health{MaxHealth=100,HealthType=HealthType.World}}};
db.Replicate([playerCard,cubeCard,deviceCard]);
Unit Make(uint id,CardUnit card,TeamType team,uint? player=null)
{
 var unit=new Unit(id,new UnitInit{Key=card.Key,Team=team,PlayerId=player,OwnerId=player},updater);units[id]=unit;
 if(player.HasValue){players[id]=unit;ids[player.Value]=id;}
 return unit;
}
var a=Make(1,playerCard,TeamType.Team1,1);var ally=Make(2,playerCard,TeamType.Team1,2);var enemy=Make(3,playerCard,TeamType.Team2,3);
Call("ScoreKill",enemy,a,true,true,new uint[]{2,2});Check(actual.Total(1)==85 && actual.Total(2)==25,"server kill routes headshot and distinct assists");
enemy.IsActive=false;Call("ScoreKill",enemy,a,true,true,new uint[]{2});Check(actual.Total(1)==85 && actual.Total(2)==25,"disconnect cleanup cannot award kills or assists");enemy.IsActive=true;
Call("ScoreKill",ally,a,false,true,Array.Empty<uint>());Check(actual.Total(1)==85,"team kill has no kill or headshot award");
Call("AwardAction",a,"Supply pickup",1f,Vector3.Zero,4u);Call("AwardAction",a,"Blockbuster pickup",1f,Vector3.Zero,5u);
Check(actual.Total(1)==210,"supply and blockbuster values");
Call("AwardAction",a,"Device built",200f,Vector3.Zero,null);Call("AwardAction",a,"Device built",200f,Vector3.Zero,null);
Check(actual.Total(1)==210,"immediate rebuild at same cell does not farm score");
ally.SendHealAttribution(a,50,null);Check(actual.Total(1)==215,"real ally heal attribution awards score");
a.SendHealAttribution(a,50,null);enemy.SendHealAttribution(a,50,null);Check(actual.Total(1)==215,"self and enemy healing excluded");
var device=Make(4,deviceCard,TeamType.Team2);Call("ScoreKill",device,a,true,false,Array.Empty<uint>());Check(actual.Total(1)==235,"enemy device destruction uses device base cost");
Call("ScoreDamage",enemy,100f,new ImpactData(),a,device);Check(actual.Total(1)==240,"confirmed device damage on opponent scores");
Call("ScoreDamage",ally,100f,new ImpactData(),a,device);Check(actual.Total(1)==240,"friendly device damage excluded");
Call("AwardAction",a,"Radar spot",1f,Vector3.Zero,enemy.Id);
Check(actual.Total(1)==245,"radar awards confirmed scan");
Call("AwardAction",a,"Ability spot",1f,Vector3.Zero,99u);Check(actual.Total(1)==255,"ability spotting has its own starting value");
var cube=Make(5,cubeCard,TeamType.Team2);Call("ScoreDamage",cube,10f,new ImpactData(),ally,ally);
Call("ScoreKill",cube,a,true,false,Array.Empty<uint>());Check(actual.Total(1)==505 && actual.Total(2)==275,"cube destroy grants exactly 250 to destroyer and nearby contributor without duplicate assist");
var result=(Dictionary<PlayerMatchStatType,int>)Call("ScoreResult",1u,null)!;Check(result[PlayerMatchStatType.ActionScore]==505,"results persist authoritative total");
data.MatchEnded=true;Call("AwardAction",a,"Kill",1f,Vector3.Zero,null);Check(actual.Total(1)==505,"ended match cannot score");
data.MatchEnded=false;data.Phase.PhaseType=ZonePhaseType.Waiting;Call("AwardAction",a,"Kill",1f,Vector3.Zero,null);Check(actual.Total(1)==505,"waiting phase cannot score");
data.Phase.PhaseType=ZonePhaseType.Assault;
var spotted=Make(6,playerCard,TeamType.Team2,6);
var markCard=new CardEffect {Id="score_vision_mark",Duration=3,Effect=new ConstEffectBuff{Buffs=new(){{BuffType.VisionMark,1}}}};
db.Replicate([playerCard,cubeCard,deviceCard,markCard]);
device.OwnerPlayerId=a.PlayerId;device.Team=a.Team;
int beforeSpot=actual.Total(1);
spotted.AddEffects([new ConstEffectInfo(markCard.Key)],a.Team,device.GetSelfSource(device.CreateImpactData()));spotted.ReportScoreSpots();
Check(actual.Total(1)==beforeSpot+6,"real radar mark attributes owner and objective bonus");
var abilityVictim=Make(7,playerCard,TeamType.Team2,7);beforeSpot=actual.Total(1);
abilityVictim.AddEffects([new ConstEffectInfo(markCard.Key)],a.Team,a.GetSelfSource(a.CreateImpactData()));
Check(actual.Total(1)==beforeSpot+12,"real hero ability mark awards spotter");
// Drive the same authoritative accolade registration used by UnitIsKilled.
data.MatchEnded=false;data.Phase.PhaseType=ZonePhaseType.Assault;units.Clear();units[a.Id]=a;units[enemy.Id]=enemy;
Set("_killAccolades",new KillAccoladeTracker());Set("_accoladeClock",Stopwatch.StartNew());
foreach(var expected in new[]{("First kill",85),("Double kill",100),("Multi kill",125),("Ultra kill",150),("Fantastic",175),("Unbelievable",200),("Unbelievable",200)})
{
 actual.Published();int before=actual.Total(1);
 var accolade=Call("RecordKillAccolades",enemy,a,true,false);
 Call("ScoreKill",enemy,a,true,false,Array.Empty<uint>(),accolade);
 using var doc=JsonDocument.Parse(actual.Snapshot(false));var awards=doc.RootElement.GetProperty("awards");
 Check(actual.Total(1)-before==expected.Item2 && awards.GetArrayLength()==1 && awards[0].GetProperty("reason").GetString()==expected.Item1,"accolade replaces kill: "+expected.Item1+" +"+expected.Item2);
}
actual.Published();int prior=actual.Total(1);Call("ScoreKill",enemy,a,true,true,Array.Empty<uint>(),KillAccolade.DoubleKill);
Check(actual.Total(1)-prior==110,"double kill and headshot stack once (100 + 10)");
// Shared cube rewards: actual player positions, radius edge, team and life eligibility.
units[cube.Id]=cube;a.Transform.Position=new Vector3(50,0,0);
var nearby=Make(20,playerCard,TeamType.Team1,20);
var edge=Make(21,playerCard,TeamType.Team1,21);edge.Transform.Position=new Vector3(12,0,0);
var outside=Make(22,playerCard,TeamType.Team1,22);outside.Transform.Position=new Vector3(12.01f,0,0);
var dead=Make(23,playerCard,TeamType.Team1,23);dead.IsDead=true;
var inactive=Make(24,playerCard,TeamType.Team1,24);inactive.IsActive=false;
var defender=Make(25,playerCard,TeamType.Team2,25);
var remoteContributor=Make(26,playerCard,TeamType.Team1,26);remoteContributor.Transform.Position=new Vector3(20,0,0);
Call("ScoreDamage",cube,10f,new ImpactData(),remoteContributor,remoteContributor);
int killerBefore=actual.Total(1);Call("ScoreKill",cube,a,true,false,Array.Empty<uint>());
Check(actual.Total(1)-killerBefore==250,"remote destroyer retains full cube reward");
Check(actual.Total(20)==250 && actual.Total(21)==250,"nearby teammates including exact radius boundary receive full reward without damage");
Check(actual.Total(22)==0,"outside radius receives no shared cube reward");
Check(actual.Total(23)==0 && actual.Total(24)==0 && actual.Total(25)==0,"dead inactive and defending players excluded from shared reward");
Check(actual.Total(26)==93,"remote recent contributor retains 75 assist plus existing objective bonus");
// CDB snake_case round-trip, catalogue changes, validation and legacy binary compatibility.
var configured=new ActionScoreRules();
foreach(var property in typeof(ActionScoreRules).GetProperties())
{
 double changed=Convert.ToDouble(property.GetValue(configured))+1;
 property.SetValue(configured,Convert.ChangeType(changed,property.PropertyType));
}
var global=new CardGlobalLogic { Id="global_logic", ActionScores=configured };
var globalJson=JsonSerializer.Serialize(global,JsonHelper.DefaultSerializerSettings);
var parsed=(CardGlobalLogic)JsonSerializer.Deserialize<Card>(globalJson,JsonHelper.DefaultSerializerSettings)!;
Check(globalJson.Contains("action_scores") && globalJson.Contains("cube_assist_window") && typeof(ActionScoreRules).GetProperties().All(p=>Equals(p.GetValue(configured),p.GetValue(parsed.ActionScores))),"all CDB score settings round-trip using catalogue snake_case JSON");
db.Replicate([parsed]);var frozen=ActionScoreRules.Load();
Check(frozen.Cube==251 && frozen.ObjectiveRadius==13 && frozen.Kill==76,"new match loads edited CDB values");
parsed.ActionScores!.Cube=300;
Check(frozen.Cube==251 && ActionScoreRules.Load().Cube==300,"running match keeps independent score snapshot after catalogue edit");
var invalid=new CardGlobalLogic { Id="global_logic",ActionScores=new ActionScoreRules { HealPerPoint=0 } };
bool rejected=false;try{db.Replicate([invalid]);}catch(InvalidDataException){rejected=true;}
Check(rejected && ActionScoreRules.Load().Cube==300,"invalid full CDB replication leaves previous settings active");
rejected=false;try{db.UpdateCard(invalid);}catch(InvalidDataException){rejected=true;}
Check(rejected && ActionScoreRules.Load().Cube==300,"invalid incremental CDB update leaves previous settings active");
var validationCards=Enumerable.Range(0,999).Select(i=>(Card)new CardEffect{Id="score_validate_"+i}).Append(invalid).ToList();
Check(CatalogueValidator.Validate(validationCards).Any(p=>p.Contains("global_logic.action_scores")),"CDB fetch validation reports invalid score field");
byte[] Binary(CardGlobalLogic card){using var mem=new MemoryStream();card.Write(new BinaryWriter(mem));return mem.ToArray();}
var withScores=Binary(parsed);parsed.ActionScores=null;
Check(withScores.SequenceEqual(Binary(parsed)),"server-only score settings do not change legacy client binary cards");
db.Replicate([parsed]);Check(ActionScoreRules.Load().Cube==250,"older CDB without action_scores keeps defaults");
var partial=JsonSerializer.Deserialize<CardGlobalLogic>("{\"_id\":\"global_logic\",\"action_scores\":{\"cube\":400}}",JsonHelper.DefaultSerializerSettings)!;
db.Replicate([partial]);Check(ActionScoreRules.Load().Cube==400 && ActionScoreRules.Load().Assist==25,"partial CDB settings preserve unspecified defaults");
// Hero blocks use the same production placement gate and destruction path as devices.
data.MatchEnded=false;data.Phase.PhaseType=ZonePhaseType.Assault;units.Clear();units[a.Id]=a;
var heroBlockCard=new CardUnit {Id="score_hero_block",DeviceType=DeviceType.Hero,BaseCost=400,Data=new UnitDataCommon(),Health=new UnitHealth{Health=new Health{MaxHealth=100,HealthType=HealthType.World}}};
db.Replicate([playerCard,heroBlockCard,deviceCard]);
var buildMethod=typeof(GameZone).GetMethod("ScoreDeviceBuilt",BindingFlags.Static|BindingFlags.NonPublic)!;
int beforeHero=actual.Total(1);
buildMethod.Invoke(null,new object[]{a,heroBlockCard.DeviceType,new Vector3(90,0,0),400f,"score_fixture_device"});
Check(actual.Total(1)==beforeHero+ledger.BuildValue(400),"hero block placement earns no points");
buildMethod.Invoke(null,new object[]{a,heroBlockCard.DeviceType,new Vector3(90,0,0),400f,"score_fixture_device"});
Check(actual.Total(1)==beforeHero+ledger.BuildValue(400),"hero block repeated placement retains rebuild cooldown");
foreach(var type in new[]{DeviceType.None,DeviceType.World,DeviceType.Block})
 buildMethod.Invoke(null,new object[]{a,type,new Vector3(95,0,0),400f,"score_fixture_device"});
Check(actual.Total(1)==beforeHero+ledger.BuildValue(400),"ordinary terrain blocks remain excluded");
var heroBlock=Make(90,heroBlockCard,TeamType.Team2);
Call("ScoreKill",heroBlock,a,true,false,Array.Empty<uint>());
Check(actual.Total(1)==beforeHero+ledger.BuildValue(400)+20,"enemy hero block destruction scores by cost");
heroBlock.Team=TeamType.Team1;Call("ScoreKill",heroBlock,a,false,false,Array.Empty<uint>());
heroBlock.Team=TeamType.Neutral;Call("ScoreKill",heroBlock,a,true,false,Array.Empty<uint>());
Check(actual.Total(1)==beforeHero+ledger.BuildValue(400)+20,"friendly and neutral hero blocks give no destruction score");

// Exercise admitted real effect applications and the zone ledger, not only reason-to-value mappings.
CardAbility Ability(string id)=>new(){Id=id,Icon="",KillscoreIcon="",Prefab="",Charges=new AbilityCharges(),Behavior=new AbilityBehaviorCast{Application=new AbilityApplicationSelf()}};
var abilityAstro=Ability("ability_astro_boost");
var abilityDoc=Ability("ability_eliza_miracle_cure");
var abilitySarge=Ability("ability_sarge_frag_grenade");
var engineerCard=new CardUnit{Id="unit_hero_engineer",Data=new UnitDataCommon(),Health=playerCard.Health};
var effectCases=new[]{
 ("effect_hero_djinn_jinx_dizzy", "Jinx",rules.GenieJinx,false,false),
 ("effect_hero_djinn_jinx_confused", "Jinx",rules.GenieJinx,true,false),
 ("effect_hero_boxer_power_surge", "EMP affected",rules.SweetScienceEmp,true,false),
 ("effect_hero_magnus_lightning_cage_hitting", "Cage affected",rules.VanderCage,false,false),
 ("effect_abe_avalanche_area_slow", "Avalanche affected",rules.YetiAvalanche,false,false),
 ("effect_status_slow_glue_toxic_waste", "Goo affected",rules.RolyGoo,false,false),
 ("effect_hero_kreepy_killer_klown_debuff", "Enemy frightened",rules.KreepyFear,false,false),
 ("effect_hero_kira_jpop_star_reload_buff", "Reload boost",rules.KiraReloadBoost,false,true),
 ("effect_status_boost_10", "Ally boosted",rules.AstarellaBoost,false,true)};
var heroEffects=effectCases.Select(c=>new CardEffect{Id=c.Item1,Effect=new ConstEffectBuff{Buffs=[]}}).ToList();
var buildBoost=new CardEffect{Id="effect_hero_engineer_bfs_build",Effect=new ConstEffectBuff{Buffs=new(){{BuffType.BuildSpeed,1}}}};
var demolishBoost=new CardEffect{Id="effect_hero_trondson_heigh_ho_buff",Effect=new ConstEffectBuff{Buffs=new(){{BuffType.ToolWorldDamage,2}}}};
List<Card> heroCatalogue=[new CardGlobalLogic{Id="global_logic"},playerCard,deviceCard,heroBlockCard,engineerCard,abilityAstro,abilityDoc,abilitySarge,buildBoost,demolishBoost];heroCatalogue.AddRange(heroEffects);db.Replicate(heroCatalogue);
uint heroTarget=200;
foreach(var (effectId,reason,points,isDevice,friendly) in effectCases)
{
 var target=Make(heroTarget++,isDevice?deviceCard:playerCard,friendly?TeamType.Team1:TeamType.Team2,isDevice?null:heroTarget);
 var source=a.GetSelfSource(a.CreateImpactData(sourceKey:abilityAstro.Key));
 int before=actual.Total(1);target.AddEffects([new ConstEffectInfo(new Key(effectId))],a.Team,source);
 Check(actual.Total(1)==before+points,reason+" credits its real effect source");
 target.AddEffects([new ConstEffectInfo(new Key(effectId))],a.Team,source);
 Check(actual.Total(1)==before+points,reason+" repeated effect application is throttled");
}
int beforeSelf=actual.Total(1);
a.AddEffects([new ConstEffectInfo(new Key("effect_hero_kira_jpop_star_reload_buff"))],a.Team,a.GetSelfSource());
Check(actual.Total(1)==beforeSelf,"self ability benefits do not award support points");
var boosted=Make(240,playerCard,TeamType.Team1,240);
boosted.AddEffects([new ConstEffectInfo(buildBoost.Key),new ConstEffectInfo(demolishBoost.Key)],a.Team,a.GetSelfSource(a.CreateImpactData()));
int beforeSupport=actual.Total(1);
buildMethod.Invoke(null,new object[]{boosted,DeviceType.Block,new Vector3(110,0,0),40f,"score_fixture_device"});
Check(actual.Total(1)==beforeSupport,"construction boost does not award placement points");
var destroyed=Make(241,deviceCard,TeamType.Team2);
Call("ScoreHeroDeviceDestroyed",destroyed,boosted,boosted,boosted.CreateImpactData());
Check(actual.Total(1)==beforeSupport+rules.TrondsonDemolitionAssist,"Trondson is credited when boosted ally destroys an enemy device");
var repairer=Make(242,engineerCard,TeamType.Team1,242);var friendlyDevice=Make(243,deviceCard,TeamType.Team1);
friendlyDevice.UpdateData(new UnitUpdate{Health=100});
friendlyDevice.OwnerPlayerId=242;
float Repair(Unit target,float amount,Unit? healer)
{
 float restored=target.AddHealth(amount,out var credit);
 target.Healed(restored,healer?.GetSelfSource(),healer,credit);
 return credit;
}
friendlyDevice.TakeDamage(50,repairer.GetSelfSource());
Check(Repair(friendlyDevice,50,repairer)==0 && actual.Total(242)==0,"Tony self-damage and repair grants no XP");
friendlyDevice.TakeDamage(50,ally.GetSelfSource());
Check(Repair(friendlyDevice,50,repairer)==0 && actual.Total(242)==0,"teammate damage and repair grants no XP");
friendlyDevice.TakeDamage(50,null);
Check(Repair(friendlyDevice,50,repairer)==0 && actual.Total(242)==0,"environmental damage and repair grants no XP");
friendlyDevice.TakeDamage(50,enemy.GetSelfSource());
Check(Repair(friendlyDevice,49,repairer)==49 && actual.Total(242)==0,"repair reward banks actual enemy damage below threshold");
Check(Repair(friendlyDevice,100,repairer)==1 && actual.Total(242)==rules.ContinuousChunk,"Tony repairing his own enemy-damaged device earns XP with overheal clamped");
friendlyDevice.TakeDamage(40,enemy.GetSelfSource());
friendlyDevice.TakeDamage(40,repairer.GetSelfSource());
Check(Repair(friendlyDevice,80,repairer)==40,"mixed damage only credits the enemy portion");
friendlyDevice.TakeDamage(50,repairer.GetSelfSource());
Check(Repair(friendlyDevice,50,repairer)==0,"repair credit cannot be recycled by damaging the device again");
friendlyDevice.TakeDamage(50,enemy.GetSelfSource());
friendlyDevice.AddHealth(50); // Passive or unattributed healing must also consume enemy damage.
friendlyDevice.TakeDamage(50,repairer.GetSelfSource());
Check(Repair(friendlyDevice,50,repairer)==0,"passive healing consumes enemy repair credit");
friendlyDevice.TakeDamage(50,enemy.GetSelfSource());
Repair(friendlyDevice,50,ally);
friendlyDevice.TakeDamage(50,repairer.GetSelfSource());
Check(Repair(friendlyDevice,50,repairer)==0,"another healer consumes enemy repair credit");
var repairHero=Make(290,heroBlockCard,TeamType.Team1);repairHero.UpdateData(new UnitUpdate{Health=100});
repairHero.TakeDamage(50,enemy.GetSelfSource());
Check(Repair(repairHero,50,repairer)==50,"hero device units retain legitimate enemy repair credit");
var shieldedCard=new CardUnit{Id="repair_shield",DeviceType=DeviceType.Device,Data=new UnitDataCommon(),Health=deviceCard.Health};
heroCatalogue.Add(shieldedCard);db.Replicate(heroCatalogue);
var shielded=Make(291,shieldedCard,TeamType.Team1);shielded.UpdateData(new UnitUpdate{Health=100,Shield=30});
shielded.TakeDamage(new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){EnemyDeviceDamage=50},enemy.CreateImpactData(),false,enemy,enemy.Team);
Check(Repair(shielded,100,repairer)==20,"shield absorption never grants health repair credit");
var switched=new RepairDamageCredit();switched.Record(50,TeamType.Team1,TeamType.Team2);
Check(switched.Consume(50,TeamType.Team2)==0,"team change discards previous repair credit");
switched.Record(50,TeamType.Team1,TeamType.Neutral);
Check(switched.Consume(50,TeamType.Team1)==0,"neutral source never grants repair credit");

// Exercise the quantized voxel path, including legacy/passive heals and replacement.
var repairBlock=new CardBlock{Id="repair_voxel",BlockId=80,DeviceType=DeviceType.Hero,HasTeam=true,Destructible=true,CanStayInAir=true,Health=new Health{MaxHealth=255}};
heroCatalogue.Add(new CardBlock{Id="block_air",BlockId=0,Replaceable=true});heroCatalogue.Add(repairBlock);db.Replicate(heroCatalogue);
var repairMap=new MapBinary(3,new byte[4*4*4*6].Zip(0).ToArray(),new Vector3s(4,4,4),-1,new MapUpdater((_,_)=>{},(_,_)=>{},_=>{},_=>true));
var repairPos=new Vector3s(1,1,1);
void PlaceRepairBlock(){var block=repairMap[repairPos];block.Id=80;block.Team=TeamType.Team1;block.Damage=0;}
float RepairVoxel(float amount){repairMap.HealBlock(repairPos,amount,out _,out var credit);return credit;}
PlaceRepairBlock();
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},repairer);
Check(RepairVoxel(100)==0,"voxel self-damage grants no repair credit");
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},ally);
Check(RepairVoxel(100)==0,"voxel teammate damage grants no repair credit");
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},null);
Check(RepairVoxel(100)==0,"voxel environmental damage grants no repair credit");
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},enemy);
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},repairer);
Check(RepairVoxel(20)==20 && RepairVoxel(200)==30,"voxel mixed damage and full repair credit only remaining enemy damage");
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},enemy);
repairMap.HealBlock(repairPos,50,out _);
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},repairer);
Check(RepairVoxel(50)==0,"legacy voxel heal consumes enemy credit even without scoring");
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},enemy);
repairMap.RemoveBlock(repairPos);PlaceRepairBlock();
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=50},repairer);
Check(RepairVoxel(100)==0,"replacing a voxel cannot inherit old enemy damage");
repairMap.DamageBlock(repairPos,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=.5f},enemy);
Check(RepairVoxel(100)==0,"sub-byte voxel damage cannot create XP");
foreach(string route in new[]{"SplashDamageBlocksRaycast","SplashDamageBlocksFlood"})
{
 foreach(var source in new[]{enemy,repairer})
 {
  PlaceRepairBlock();
  typeof(MapBinary).GetMethod(route,flags)!.Invoke(repairMap,new object?[]{new[]{new Vector3(1.5f,1.5f,1.5f)},new DamageData(0,0,0,0,0,40,0,0,false,false,false,false),source.CreateImpactData(),1f,new List<Unit>(),source,source.Team});
  int removed=repairMap[repairPos].Damage;
  Check(removed>0 && RepairVoxel(255)==(source==enemy?removed:0),route+" only enemy splash contributes repair credit");
 }
}
var docTarget=Make(244,playerCard,TeamType.Team1,244);int beforeDoc=actual.Total(1);
docTarget.SendHealAttribution(a,50,abilityDoc.Key);
Check(actual.Total(1)==beforeDoc+rules.ContinuousChunk,"Doc F healing scores once, without a duplicate generic heal reward");
using(var doc=JsonDocument.Parse(actual.Snapshot(false)))Check(doc.RootElement.GetProperty("awards").EnumerateArray().Last().GetProperty("reason").GetString()=="Miracle cure","Doc F has distinct award text");
var grenadeVictim=Make(245,playerCard,TeamType.Team2,245);int beforeGrenade=actual.Total(1);
Call("ScoreDamage",grenadeVictim,10f,a.CreateImpactData(sourceKey:abilitySarge.Key),a,a);
Call("ScoreDamage",grenadeVictim,10f,a.CreateImpactData(sourceKey:abilitySarge.Key),a,a);
Check(actual.Total(1)==beforeGrenade+2*rules.SargeGrenadeHit,"separate Sarge grenade hits both score");
var mortarCard=new CardUnit{Id="unit_device_cogwheel_mortar",DeviceType=DeviceType.Hero,Data=new UnitDataCommon()};heroCatalogue.Add(mortarCard);db.Replicate(heroCatalogue);
var mortar=Make(246,mortarCard,TeamType.Team1);int beforeMortar=actual.Total(1);
Call("ScoreHeroDeviceDestroyed",destroyed,a,mortar,a.CreateImpactData(sourceKey:mortarCard.Key));
Check(actual.Total(1)==beforeMortar,"Cog mortar has no duplicate flat destruction award");
var lampPickup=Make(247,deviceCard,TeamType.Neutral);lampPickup.ScoreLampOwner=1;int beforeLamp=actual.Total(1);
Call("ScoreLampPickup",lampPickup,boosted);Call("ScoreLampPickup",lampPickup,boosted);
Check(actual.Total(1)==beforeLamp+rules.GenieLampPickup,"friendly lamp collection credits builder once");
lampPickup.ScoreLampOwner=1;Call("ScoreLampPickup",lampPickup,a);Call("ScoreLampPickup",lampPickup,grenadeVictim);
Check(actual.Total(1)==beforeLamp+rules.GenieLampPickup,"self and enemy lamp collection give no support reward");

// Verify lamp ownership travels through real loot creation, not through the collector's ownership.
var lampCard=new CardUnit{Id="unit_device_djinn_lamp",Data=new UnitDataCommon(),DeviceType=DeviceType.Hero};
var pickupCard=new CardUnit{Id="unit_pickup_medikit_djinn_lamp",Data=new UnitDataPickup()};
heroCatalogue.Add(lampCard);heroCatalogue.Add(pickupCard);db.Replicate(heroCatalogue);
var originalLamp=Make(280,lampCard,TeamType.Team1);originalLamp.OwnerPlayerId=1;
Unit? createdPickup=null;
Set("_defaultUnitUpdater",updater with {OnUnitInit=(u,_)=>createdPickup=u,GetTeamEffects=_=>Array.Empty<ConstEffectInfo>()});
Call("CreateLootUnit",new LootItemUnit{LootUnitKey=pickupCard.Key,KillerRelativeLootTeam=RelativeTeamType.Both},new ZoneTransform(),boosted,originalLamp);
Check(createdPickup?.ScoreLampOwner==1 && createdPickup.OwnerPlayerId==null,"actual lamp loot preserves builder credit without assigning gameplay ownership");
var editedRules=new ActionScoreRules{GenieLampPickup=37,KiraReloadBoost=19,HeroEffectCooldown=2,TonyRepairPerPoint=4};
var roundtripRules=JsonSerializer.Deserialize<ActionScoreRules>(JsonSerializer.Serialize(editedRules,JsonHelper.DefaultSerializerSettings),JsonHelper.DefaultSerializerSettings)!;
Check(roundtripRules.GenieLampPickup==37 && roundtripRules.KiraReloadBoost==19 && roundtripRules.HeroEffectCooldown==2 && roundtripRules.TonyRepairPerPoint==4,"hero score values and thresholds round-trip through CDB JSON");
bool badRepair=false;try{new ActionScoreRules{TonyRepairPerPoint=0}.Validate();}catch(InvalidDataException){badRepair=true;}
Check(badRepair,"zero repair denominator is rejected");
foreach(float cost in new[]{-1,0,1,40,200,600,float.NaN,float.PositiveInfinity,float.MaxValue})
 Check(ledger.BuildValue(cost)==0,"construction has zero score for cost "+cost);
var legacyBuild=JsonSerializer.Deserialize<ActionScoreRules>("{\"build_cost_per_point\":1,\"build_min\":100,\"build_max\":500}",JsonHelper.DefaultSerializerSettings)!;
Check(new ActionScoreLedger(legacyBuild).BuildValue(400)==0,"legacy live build settings cannot restore placement rewards");
int beforeBuilds=actual.Total(1);
buildMethod.Invoke(null,new object[]{a,DeviceType.Device,new Vector3(150,0,0),40f,"score_fixture_device"});
buildMethod.Invoke(null,new object[]{a,DeviceType.Hero,new Vector3(151,0,0),600f,"score_fixture_device"});
Check(actual.Total(1)==beforeBuilds,"confirmed device and hero builds earn no placement points");
buildMethod.Invoke(null,new object[]{a,DeviceType.Device,new Vector3(152,0,0),0f,"score_fixture_device"});
Check(actual.Total(1)==beforeBuilds,"free placement cannot earn build points");
int beforeObjectiveBuild=actual.Total(1);
Call("AwardAction",a,"Device built",200f,Vector3.Zero,null);
// The original cell is still in rebuild cooldown; changing cost must not bypass it.
Check(actual.Total(1)==beforeObjectiveBuild,"cost changes cannot bypass same-cell rebuild cooldown");
var bonusBuild=new ActionScoreLedger(rules);bonusBuild.Grant(1,"Device built",bonusBuild.BuildValue(200),true);
Check(bonusBuild.Total(1)==0,"placement near objectives earns no bonus");
int beforeExcludedBuilds=actual.Total(1);
string[] excludedBuilds=["block_fast_movement","block_fast_movement_ninja","block_bounce","block_bounce_hunter","block_bounce_kira","block_bounce_plastic","block_thorn_bush","block_thorn_bush_pale","block_glue","block_glue_alien","block_caltrops","block_caltrops_astro","block_caltrops_kreepy","block_bear_trap","block_bear_trap_astro","block_force_gate","block_force_gate_disco","block_force_gate_eliza"];
for(int i=0;i<excludedBuilds.Length;i++)
{
 buildMethod.Invoke(null,new object[]{a,DeviceType.Device,new Vector3(200+i,0,0),600f,excludedBuilds[i]});
 Check(actual.Total(1)==beforeExcludedBuilds,"excluded build gives no score: "+excludedBuilds[i]);
}
buildMethod.Invoke(null,new object[]{a,DeviceType.Hero,new Vector3(230,0,0),600f,"block_bounce_future_variant"});
Check(actual.Total(1)==beforeExcludedBuilds,"excluded family covers hero and future variants");
buildMethod.Invoke(null,new object[]{a,DeviceType.Device,new Vector3(231,0,0),600f,"unit_device_turret"});
Check(actual.Total(1)==beforeExcludedBuilds,"turret placement earns no points");
foreach(string excluded in new[]{"block_ice","unit_device_generic_landmine","unit_device_generic_landmine_abe","unit_device_generic_landmine_cogwheel","unit_device_generic_fire_trap","unit_device_generic_fire_trap_djinn"})
{
 int before=actual.Total(1);buildMethod.Invoke(null,new object[]{a,DeviceType.Hero,new Vector3(240,0,0),600f,excluded});
 Check(actual.Total(1)==before,"no build points for "+excluded);
}
var trapCards=new[]{"unit_device_generic_landmine","unit_device_generic_fire_trap"}.Select(id=>new CardUnit{Id=id,KillscoreIcon="trap",DeviceType=DeviceType.Device,Data=new UnitDataCommon()}).ToArray();
var trapEffects=new[]{"effect_status_slow_glue","effect_status_poison_thorn_bush","effect_status_burning_fire_trap"}.Select(id=>new CardEffect{Id=id,Effect=new ConstEffectBuff{Buffs=new(){{BuffType.RunSpeed,-.5f}}}}).ToArray();
var trapBlocks=new[]{"block_glue","block_thorn_bush","block_fire_from_fire_trap"}.Select((id,i)=>new CardBlock{Id=id,BlockId=(ushort)(90+i),HasTeam=true}).ToArray();
heroCatalogue.AddRange(trapCards);heroCatalogue.AddRange(trapEffects);heroCatalogue.AddRange(trapBlocks);db.Replicate(heroCatalogue);
foreach(var trapCard in trapCards)
{
 var trap=Make(heroTarget++,trapCard,TeamType.Team1);trap.OwnerPlayerId=1;
 var victim=Make(heroTarget++,playerCard,TeamType.Team2,heroTarget);
 float hitDamage=trapCard.Id!.Contains("landmine")?1f:rules.FireTrapDamageChunk;
 int reward=trapCard.Id!.Contains("landmine")?rules.MineAffected:rules.FireTrapExplosion;
 int before=actual.Total(1);var impact=trap.CreateImpactData();
 Call("ScoreDamage",victim,0f,impact,a,trap);Call("ScoreDamage",ally,10f,impact,a,trap);
 Check(actual.Total(1)==before,"zero and friendly trap damage do not score");
 Call("ScoreDamage",victim,hitDamage,impact,a,trap);
 Check(actual.Total(1)==before+reward,"actual trap damage credits owner: "+trapCard.Id);
 Call("ScoreDamage",victim,hitDamage,impact,a,trap);
 Check(actual.Total(1)==before+2*reward,"each repeated trap hit scores without cooldown");
 var secondVictim=Make(heroTarget++,playerCard,TeamType.Team2,heroTarget);
 Call("ScoreDamage",secondVictim,hitDamage,impact,a,trap);
 Check(actual.Total(1)==before+3*reward,"another enemy can earn independent trap points");
}
for(int i=0;i<trapBlocks.Length;i++)
{
 var pos=new Vector3s(2,1,1);var block=repairMap[pos];block.Id=trapBlocks[i].BlockId;block.Team=TeamType.Team1;
 repairMap.OwnedBlocks[pos]=a;
 var source=new BlockSource(pos,block.ToBlock(),repairMap.CreateImpactForBlock(pos,Vector3.Zero));
 var victim=Make(heroTarget++,playerCard,TeamType.Team2,heroTarget);
 int reward=i==0?rules.GlueAffected:i==1?rules.BushAffected:rules.FireTrapAffected;
 int before=actual.Total(1);
 victim.AddEffects([new ConstEffectInfo(trapEffects[i].Key)],source.Team,source);
 Check(actual.Total(1)==before+(i==0?reward:0),"only non-damaging glue effect credits builder: "+trapBlocks[i].Id);
 if(i==1)
 {
  // One poison tick through the zone's damage path: banked toward a 50-damage chunk, not paid 5 points at once.
  Call("ScoreDamage",victim,5f,source.Impact,a,a);
  Check(actual.Total(1)==before,"a single 5-damage bush tick pays nothing through the zone damage path");
  Call("ScoreDamage",victim,rules.BushDamageChunk-5f,source.Impact,a,a);
  Check(actual.Total(1)==before+reward,"50 bush damage through the zone pays one chunk of "+reward);
  before+=reward;   // that chunk is paid; the refresh check below adds one more
 }
 victim.AddEffects([new ConstEffectInfo(trapEffects[i].Key)],source.Team,source);
 if(i>0) Call("ScoreDamage",victim,i==2?rules.FireTrapDamageChunk:rules.BushDamageChunk,source.Impact,a,a);
 Check(actual.Total(1)==before+reward,"effect refresh does not duplicate real trap damage");
 ally.AddEffects([new ConstEffectInfo(trapEffects[i].Key)],source.Team,source);
 Check(actual.Total(1)==before+reward,"friendly block effect never scores");
 var noOwner=new BlockSource(pos,block.ToBlock(),new ImpactData{SourceKey=trapBlocks[i].Key});
 var otherVictim=Make(heroTarget++,playerCard,TeamType.Team2,heroTarget);
 otherVictim.AddEffects([new ConstEffectInfo(trapEffects[i].Key)],source.Team,noOwner);
 Check(actual.Total(1)==before+reward,"unowned environmental traps do not score");
}
// Explosion is a fixed hit award; only burn and ground-fire damage enter the bank.
Set("_fireEntryOwners",new Dictionary<uint,HashSet<uint>>());
var fireLedger = new ActionScoreLedger(rules); Set("_actionScores",fireLedger);
var fireTrap=Make(heroTarget++,trapCards[1],TeamType.Team1);fireTrap.OwnerPlayerId=1;
var fireVictim=Make(heroTarget++,playerCard,TeamType.Team2,heroTarget);
var fireImpact=fireTrap.CreateImpactData();
var burnImpact=(ImpactData)typeof(ImpactData).GetMethod("AsPeriodicEffect",BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(fireImpact,null)!;
Call("ScoreDamage",fireVictim,35f,fireImpact,a,fireTrap);
Check(fireLedger.Total(1)==10,"explosion immediately awards ten points");
for(int tick=0;tick<25;tick++)Call("ScoreDamage",fireVictim,.6f,burnImpact,a,fireTrap);
Check(fireLedger.Total(1)==10,"full 15 HP burn banks damage without re-awarding the explosion");
var groundImpact=new ImpactData{SourceKey=trapBlocks[2].Key};
Call("ScoreDamage",fireVictim,35f,groundImpact,a,a);
Check(fireLedger.Total(1)==15,"ground fire and burn share 50 HP bank excluding explosion damage");
Call("ScoreDamage",fireVictim,1f,fireImpact,a,fireTrap);
Call("ScoreDamage",fireVictim,100f,fireImpact,a,fireTrap);
Check(fireLedger.Total(1)==35,"explosion payout is fixed regardless of actual damage amount");
foreach(var invalidImpact in new[]{fireImpact,burnImpact,groundImpact}) {
 foreach(float amount in new[]{0f,-1f,float.NaN,float.PositiveInfinity})Call("ScoreDamage",fireVictim,amount,invalidImpact,a,fireTrap);
 Call("ScoreDamage",ally,100f,invalidImpact,a,fireTrap);
 Call("ScoreDamage",a,100f,invalidImpact,a,fireTrap);
 Call("ScoreDamage",fireVictim,100f,invalidImpact,null,fireTrap);
}
Check(fireLedger.Total(1)==35,"invalid friendly self and ownerless fire events earn nothing");
var fireOther=Make(heroTarget++,playerCard,TeamType.Team2,heroTarget);
Call("ScoreDamage",fireOther,10f,fireImpact,a,fireTrap);
Check(fireLedger.Total(1)==45,"explosion pays separately for another enemy hit");
Call("ScoreDamage",fireVictim,20f,burnImpact,a,fireTrap);
Call("ScoreDamage",fireOther,30f,burnImpact,a,fireTrap);
Check(fireLedger.Total(1)==50,"burn damage pools across targets without duplicate generic credit");
Call("ScoreFireEntries",fireVictim,new Unit[]{a,a});
Check(fireLedger.Total(1)==60,"fire entry pays ten once across overlapping blocks from one owner");
Call("ScoreFireEntries",fireVictim,new Unit[]{a});
Check(fireLedger.Total(1)==60,"remaining in fire or crossing adjacent same-owner blocks does not repay entry");
Call("ScoreFireEntries",fireOther,new Unit[]{a});
Check(fireLedger.Total(1)==70,"another enemy independently earns an entry award");
Call("ScoreFireEntries",fireVictim,Array.Empty<Unit>());
Call("ScoreFireEntries",fireVictim,new Unit[]{a});
Check(fireLedger.Total(1)==80,"leaving all fire and reentering earns a new entry award");
Call("ScoreFireEntries",ally,new Unit[]{a});
Call("ScoreFireEntries",a,new Unit[]{a});
Check(fireLedger.Total(1)==80,"friendly and self fire entry cannot score");
fireVictim.IsDead=true;Call("ScoreFireEntries",fireVictim,new Unit[]{a});fireVictim.IsDead=false;
Check(fireLedger.Total(1)==80,"dead targets cannot earn entry credit");
var splitFire=new ActionScoreLedger(rules);var lumpFire=new ActionScoreLedger(rules);
for(int tick=0;tick<100;tick++)splitFire.AccumulateChunks(1,"Fire trap affected",1,rules.FireTrapDamageChunk,rules.FireTrapAffected,false);
lumpFire.AccumulateChunks(1,"Fire trap affected",100,rules.FireTrapDamageChunk,rules.FireTrapAffected,false);
Check(splitFire.Total(1)==10 && splitFire.Total(1)==lumpFire.Total(1),"fire payout is independent of damage tick frequency");
var nearFire=new ActionScoreLedger(rules);nearFire.AccumulateChunks(1,"Fire trap affected",50,rules.FireTrapDamageChunk,rules.FireTrapAffected,true);
Check(nearFire.Total(1)==6,"fire objective bonus applies to paid chunks only");
// Thorn bush: paid per 50 damage like fire, not 5 points per 5-damage poison tick (2026-12-09 nerf).
var bushLedger=new ActionScoreLedger(rules);
bushLedger.AccumulateChunks(1,"Bush affected",5,rules.BushDamageChunk,rules.BushAffected,false);
Check(bushLedger.Total(1)==0,"one 5-damage bush tick no longer pays 5 points on its own");
for(int tick=1;tick<100;tick++)bushLedger.AccumulateChunks(1,"Bush affected",5,rules.BushDamageChunk,rules.BushAffected,false);
Check(rules.BushDamageChunk==50 && rules.BushAffected==5 && bushLedger.Total(1)==50,"100 bush ticks (500 damage) pay 50 points, not 500: "+bushLedger.Total(1));
bool invalidBushChunk=false;try{new ActionScoreRules{BushDamageChunk=0}.Validate();}catch(InvalidDataException){invalidBushChunk=true;}
Check(invalidBushChunk,"zero bush damage threshold rejected");
bool invalidFireChunk=false;try{new ActionScoreRules{FireTrapDamageChunk=0}.Validate();}catch(InvalidDataException){invalidFireChunk=true;}
Check(invalidFireChunk,"zero fire damage threshold rejected");
Set("_actionScores",actual);
var trapRules=new ActionScoreRules{MineAffected=21,FireTrapAffected=9,GlueAffected=8,BushAffected=7,TrapEffectCooldown=2};
var trapRoundtrip=JsonSerializer.Deserialize<ActionScoreRules>(JsonSerializer.Serialize(trapRules,JsonHelper.DefaultSerializerSettings),JsonHelper.DefaultSerializerSettings)!;
Check(trapRoundtrip.MineAffected==21 && trapRoundtrip.FireTrapAffected==9 && trapRoundtrip.GlueAffected==8 && trapRoundtrip.BushAffected==7 && trapRoundtrip.TrapEffectCooldown==2,"trap points and cooldown round-trip through CDB");
// Key assist: the top-damage assister earns it instead of a regular assist.
Check(new ActionScoreRules().KeyAssist==35 && new ActionScoreRules().KillObjectiveBonus==20,"key assist 35 and kill objective bonus 20 by default");
bool keyRejected=false;try{new ActionScoreRules{KeyAssist=10}.Validate();}catch(InvalidDataException){keyRejected=true;}
Check(keyRejected,"a key assist worth less than an assist is rejected");
var keyLedger=new ActionScoreLedger(rules);Set("_actionScores",keyLedger);
var helper2=Make(901,playerCard,TeamType.Team1,901);var keyVictim=Make(902,playerCard,TeamType.Team2,902);
Call("ScoreKill",keyVictim,a,true,false,new uint[]{2,901},null,new HashSet<uint>{2});
Check(keyLedger.Total(2)==rules.KeyAssist && keyLedger.Total(901)==rules.Assist && keyLedger.Total(1)==rules.Kill,"top damager gets a key assist; other assisters a regular assist; the killer only the kill");
Call("ScoreKill",keyVictim,a,true,false,new uint[]{2,901},null,new HashSet<uint>{2,901});
Check(keyLedger.Total(2)==2*rules.KeyAssist && keyLedger.Total(901)==rules.Assist+rules.KeyAssist,"tied top damagers each get a key assist");
Call("ScoreKill",keyVictim,a,true,false,new uint[]{2},null,new HashSet<uint>{1});
Check(keyLedger.Total(2)==2*rules.KeyAssist+rules.Assist,"the killer leading on damage leaves assisters with a regular assist");
// Kills near an objective earn at least +20; other actions keep the percentage.
var near=new ActionScoreLedger(rules);
near.Grant(1,"Kill",rules.Kill,true);Check(near.Total(1)==rules.Kill+20,"a kill near an objective earns +20");
near.Grant(2,"First kill",rules.FirstKill,true);Check(near.Total(2)==rules.FirstKill+Math.Max(rules.KillObjectiveBonus,(int)Math.Floor(rules.FirstKill*rules.ObjectiveBonus)),"accolade kills near an objective earn at least +20");
near.Grant(3,"Unbelievable",rules.Unbelievable,true);Check(near.Total(3)==rules.Unbelievable+(int)Math.Floor(rules.Unbelievable*rules.ObjectiveBonus),"large accolades keep the larger percentage bonus");
near.Grant(4,"Key assist",rules.KeyAssist,true);Check(near.Total(4)==rules.KeyAssist+(int)Math.Floor(rules.KeyAssist*rules.ObjectiveBonus),"assists keep the percentage objective bonus");
near.Grant(5,"Kill",rules.Kill,false);Check(near.Total(5)==rules.Kill,"kills away from objectives get no bonus");
// Ice gives no destruction score.
var iceCard=new CardUnit {Id="block_ice",DeviceType=DeviceType.Hero,BaseCost=400,Data=new UnitDataCommon(),Health=new UnitHealth{Health=new Health{MaxHealth=100,HealthType=HealthType.World}}};
var iceVariant=new CardUnit {Id="block_ice_abe",DeviceType=DeviceType.Hero,BaseCost=400,Data=new UnitDataCommon(),Health=new UnitHealth{Health=new Health{MaxHealth=100,HealthType=HealthType.World}}};
heroCatalogue.AddRange([cubeCard,iceCard,iceVariant]);db.Replicate(heroCatalogue);
var iceLedger=new ActionScoreLedger(rules);Set("_actionScores",iceLedger);
var ice=Make(903,iceCard,TeamType.Team2);var ice2=Make(904,iceVariant,TeamType.Team2);
Check(ice.UnitCard?.Id=="block_ice" && ice2.UnitCard?.Id=="block_ice_abe" && ice.UnitCard?.DeviceType==DeviceType.Hero,"ice fixture units resolve their cards");
Call("ScoreKill",ice,a,true,false,Array.Empty<uint>());
Call("ScoreKill",ice2,a,true,false,Array.Empty<uint>());
Check(iceLedger.Total(1)==0,"destroying enemy ice (and its variants) gives no device score");
Call("ScoreKill",Make(905,deviceCard,TeamType.Team2),a,true,false,Array.Empty<uint>());
Check(iceLedger.Total(1)==iceLedger.DeviceValue(400),"other enemy devices still score");
// Ice in play is a voxel block: the real destruction path is MapBinary.DamageBlock.
var iceBlock=new CardBlock{Id="block_ice",BlockId=81,DeviceType=DeviceType.Hero,HasTeam=true,Destructible=true,CanStayInAir=true,BaseCost=400,Health=new Health{MaxHealth=10}};
var deviceBlock=new CardBlock{Id="score_voxel_device",BlockId=82,DeviceType=DeviceType.Hero,HasTeam=true,Destructible=true,CanStayInAir=true,BaseCost=400,Health=new Health{MaxHealth=10}};
heroCatalogue.RemoveAll(c=>c.Id=="block_ice");heroCatalogue.AddRange([iceBlock,deviceBlock]);db.Replicate(heroCatalogue);
var voxels=new MapBinary(3,new byte[4*4*4*6].Zip(0).ToArray(),new Vector3s(4,4,4),-1,new MapUpdater((_,_)=>{},(_,_)=>{},_=>{},_=>true));
long VoxelDestroyed(ushort blockId,Vector3s at)
{
 var ledgerBefore=iceLedger.Total(1);var cell=voxels[at];cell.Id=blockId;cell.Team=TeamType.Team2;cell.Damage=0;
 voxels.DamageBlock(at,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=255},a);
 Check(voxels[at].Id!=blockId,"fixture voxel "+blockId+" was destroyed");
 return iceLedger.Total(1)-ledgerBefore;
}
Check(VoxelDestroyed(81,new Vector3s(1,1,1))==0,"destroying an enemy ice block gives no device score");
Check(VoxelDestroyed(82,new Vector3s(2,2,2))==iceLedger.DeviceValue(400),"destroying another enemy hero block still gives device score");
Check(GameZone.ExcludedDestroyScore("block_ice") && GameZone.ExcludedDestroyScore("block_ice_yeti") && !GameZone.ExcludedDestroyScore("block_icecream") && !GameZone.ExcludedDestroyScore(null),
    "ice exclusion matches the block_ice family only");

// Action-driven device scoring: real source attribution, usage callbacks and actual supply changes.
void Publish(List<Card> cards)=>db.Replicate(db.All.Concat(cards).GroupBy(c=>c.Id).Select(g=>g.Last()).ToList());
Publish([playerCard,cubeCard,deviceCard]);
units.Clear();players.Clear();ids.Clear();
a=Make(1,playerCard,TeamType.Team1,1);ally=Make(2,playerCard,TeamType.Team1,2);enemy=Make(3,playerCard,TeamType.Team2,3);
data.Phase.PhaseType=ZonePhaseType.Assault;data.MatchEnded=false;
var actionLedger=new ActionScoreLedger(rules);Set("_actionScores",actionLedger);
void Fresh(){actionLedger=new ActionScoreLedger(rules);Set("_actionScores",actionLedger);}
Unit Device(uint unitId,string name,uint owner=1)
{
 var c=new CardUnit{Id=name,DeviceType=DeviceType.Hero,Data=new UnitDataCommon(),Health=deviceCard.Health,BaseCost=200};
 Publish([c]);var u=Make(unitId,c,TeamType.Team1);u.OwnerPlayerId=owner;return u;
}
var turret=Device(800,"unit_device_engineer_turret_snowman");
void Hit(Unit source,Unit actionVictim,float hp,Key? sourceKey=null)=>Call("ScoreDamage",actionVictim,hp,new ImpactData{SourceKey=sourceKey??source.Key},a,source);
Hit(turret,enemy,99);Check(actionLedger.Total(1)==0,"turret waits for 100 actual HP");
Hit(turret,enemy,1);Check(actionLedger.Total(1)==5,"turret awards one 100-HP chunk without generic double credit");
Hit(turret,enemy,250);Check(actionLedger.Total(1)==15,"turret carries remainder across hits");
Hit(turret,ally,50);Hit(turret,a,50);Hit(turret,enemy,float.NaN);Check(actionLedger.Total(1)==15,"friendly self and invalid hits cannot fill turret chunks");
Hit(turret,enemy,50);Check(actionLedger.Total(1)==20,"turret remainder completes exactly");
foreach(var entry in new[]{("unit_device_generic_bomb_roly","Bomb affected",10),("unit_device_hunter_tiki","Tiki hit",5),("unit_device_cogwheel_mortar","Mortar hit",10),("unit_device_sarge_bomb","C4 hit",10),("unit_device_roly_toxic_waste","Goo affected",10),("block_bear_trap_astro","Bear trap affected",10),("block_caltrops_kreepy","Caltrops affected",5)})
{
 Fresh();var source=Device(801,entry.Item1);Hit(source,enemy,1);Hit(source,enemy,1);
 int expectedHits=entry.Item2=="Tiki hit"?1:2;
 Check(actionLedger.Total(1)==expectedHits*entry.Item3,entry.Item2+" follows its hit repeat rule");
 Call("ScoreKill",enemy,a,true,false,Array.Empty<uint>());
 Check(actionLedger.Total(1)==expectedHits*entry.Item3+rules.Kill,entry.Item2+" retains normal kill credit exactly once");
}
Fresh();var bomb=Device(802,"unit_device_generic_large_bomb");var actionVictim=Make(803,deviceCard,TeamType.Team2);
Hit(bomb,actionVictim,1);Check(actionLedger.Total(1)==rules.BombAffected,"bomb damage to enemy device scores");
actionVictim.Team=TeamType.Team1;Hit(bomb,actionVictim,1);actionVictim.Team=TeamType.Neutral;Hit(bomb,actionVictim,1);
Check(actionLedger.Total(1)==rules.BombAffected,"bomb friendly and neutral device damage does not score");actionVictim.Team=TeamType.Team2;
foreach(var name in new[]{"unit_device_cogwheel_mortar","unit_device_sarge_bomb"})
{
 Fresh();var source=Device(804,name);Call("ScoreKill",actionVictim,a,true,false,Array.Empty<uint>());Call("ScoreHeroDeviceDestroyed",actionVictim,a,source,source.CreateImpactData(sourceKey:source.Key));
 Check(actionLedger.Total(1)==actionLedger.DeviceValue(400),name+" awards destruction and normal device credit");
 var cell=new Vector3s(1,1,1);var block=voxels[cell];block.Id=82;block.Team=TeamType.Team2;block.Damage=0;
 int previous=actionLedger.Total(1);voxels.DamageBlock(cell,new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=255},source,scoreSource:source.Key);
 Check(actionLedger.Total(1)==previous+actionLedger.DeviceValue(400),name+" destruction of voxel device credits owner");
}

foreach(var route in new[]{"SplashDamageBlocksRaycast","SplashDamageBlocksFlood"})
foreach(var name in new[]{"unit_device_cogwheel_mortar","unit_device_sarge_bomb","unit_device_generic_bomb"})
{
 Fresh();var source=Device(850,name);var blastMap=new MapBinary(3,new byte[4*4*4*6].Zip(0).ToArray(),new Vector3s(4,4,4),-1,new MapUpdater((_,_)=>{},(_,_)=>{},_=>{},_=>true));
 var cell=new Vector3s(1,1,1);var blastBlock=blastMap[cell];blastBlock.Id=82;blastBlock.Team=TeamType.Team2;
 typeof(MapBinary).GetMethod(route,BindingFlags.Instance|BindingFlags.NonPublic)!.Invoke(blastMap,new object?[]{new[]{new Vector3(1.5f,1.5f,1.5f)},new DamageData(0,0,0,0,0,0,0,0,false,false,false,false){BlockDamage=1000},source.CreateImpactData(sourceKey:source.Key),3f,Array.Empty<Unit>(),source,TeamType.Team1});
 Check(blastMap[cell].Id!=82 && actionLedger.Total(1)==actionLedger.DeviceValue(400)+(name=="unit_device_generic_bomb"?10:0),route+" credits "+name+" actual voxel destruction");
}
Fresh();var portal=Device(805,"unit_device_kira_portal");var portal2=Device(806,"unit_device_kira_portal");
Call("ScoreDeviceUse",portal,ally,"Portal used");Call("ScoreDeviceUse",portal2,ally,"Portal used");Call("ScoreDeviceUse",portal,a,"Portal used");Call("ScoreDeviceUse",portal,enemy,"Portal used");
Check(actionLedger.Total(1)==10,"portal limits same ally across owner's portals; self/enemy use excluded");
var otherAlly=Make(807,playerCard,TeamType.Team1,807);Call("ScoreDeviceUse",portal,otherAlly,"Portal used");
Check(actionLedger.Total(1)==20,"another ally earns a separate portal reward");
var cooldownLedger=new ActionScoreLedger(rules);
Check(cooldownLedger.Ready(1,"Portal used:2",0,60)&&!cooldownLedger.Ready(1,"Portal used:2",59.99,60)&&cooldownLedger.Ready(1,"Portal used:2",60,60),"portal cooldown expires at exactly 60 seconds");
data.BlocksData=voxels;
Call("ScoreDeviceUse",portal,ally,"Ally spawned");Call("ScoreDeviceUse",portal,ally,"Ally spawned");
Check(actionLedger.Total(1)==40,"every successful allied spawn scores without repeat cooldown");
Fresh();var radar=Device(808,"unit_device_generic_radar_engineer");
var scanCard=new CardEffect{Id="score_device_scan",Effect=new ConstEffectBuff{Buffs=new(){{BuffType.VisionMark,1}}}};Publish([scanCard]);
actionVictim.AddEffects([new ConstEffectInfo(scanCard.Key)],radar.Team,radar.GetSelfSource(radar.CreateImpactData()));
actionVictim.ReportScoreSpots();actionVictim.ReportScoreSpots();
Check(actionLedger.Total(1)==5,"radar device discovery gives one fixed award, never tick rewards");
actionVictim.RemoveEffects([new ConstEffectInfo(scanCard.Key)],radar.Team,radar.GetSelfSource());
actionVictim.AddEffects([new ConstEffectInfo(scanCard.Key)],radar.Team,radar.GetSelfSource(radar.CreateImpactData()));actionVictim.ReportScoreSpots();
Check(actionLedger.Total(1)==5,"re-entering radar range cannot farm the same device");
enemy.AddEffects([new ConstEffectInfo(scanCard.Key)],radar.Team,radar.GetSelfSource(radar.CreateImpactData()));enemy.ReportScoreSpots();
Check(actionLedger.Total(1)==10,"radar hero spotting gives one award per scoring tick");
Fresh();var station=Device(809,"unit_device_generic_ammo_resupply_engineer");
var ammoGear=new CardGear{Id="score_supply_weapon",Ammo=[new AmmoData{MagSize=10,Pool=new AmmoPool{PoolSize=100,BaseRegen=1}}],Tools=[]};Publish([ammoGear]);
ally.Gears.Add(new GearData(ally,ammoGear.Key,0));var reserve=ally.Gears[0].Ammo[0];
ally.AddAmmo(10,station.GetSelfSource());Check(actionLedger.Total(1)==0,"full ammo earns nothing");
reserve.Pool=50;ally.AddAmmo(10,station.GetSelfSource());Check(actionLedger.Total(1)==5 && reserve.Pool==60,"actual ally ammo restored credits station owner");
ally.AddAmmo(10,station.GetSelfSource());Check(actionLedger.Total(1)==5 && reserve.Pool==70,"a repeat refill of the same ally inside the ammo cooldown earns nothing");
Set("_actionScoreRules",new ActionScoreRules{AmmoCooldown=.05f});Thread.Sleep(80);ally.AddAmmo(10,station.GetSelfSource());Check(actionLedger.Total(1)==10 && reserve.Pool==80,"the same ally scores again once the ammo cooldown expires");Set("_actionScoreRules",rules);
Fresh();station.OwnerPlayerId=ally.PlayerId;ally.AddAmmo(10,station.GetSelfSource());Check(actionLedger.Total(2)==0,"own ammo crate earns no self-supply reward");station.OwnerPlayerId=1;
Fresh();ally.AddAmmoPercent(.1f,station.GetSelfSource());Check(actionLedger.Total(1)==5,"percentage ammo restoration uses the same attribution gate");
Fresh();var ammoBuff=new CardEffect{Id="score_supply_regen",Effect=new ConstEffectBuff{Buffs=new(){{BuffType.AmmoRegen,1}}}};Publish([ammoBuff]);reserve.Pool=50;
ally.AddEffects([new ConstEffectInfo(ammoBuff.Key)],a.Team,station.GetSelfSource(station.CreateImpactData()));ally.ApplyBuffEffects(1);
Check(actionLedger.Total(1)==5,"station regeneration tick attributes actual supplied ammo");
Fresh();ally.SendHealAttribution(a,50,null,0);Check(actionLedger.Total(1)==0,"healing self/friendly/environmental damage cannot farm support score");
ally.SendHealAttribution(a,50,null,50);Check(actionLedger.Total(1)==5,"effective ally healing earns normal amount-based points");
var crossing=new ActionScoreLedger(rules);crossing.AccumulateChunks(1,"Turret damage",49,50,5,false);crossing.AccumulateChunks(1,"Turret damage",1,50,5,true);
Check(crossing.Total(1)==6,"moving into an objective area does not reset the turret damage remainder");
var extremeChunks=new ActionScoreLedger(rules);extremeChunks.AccumulateChunks(1,"Turret damage",float.MaxValue,1,100000,false);
Check(extremeChunks.Total(1)==int.MaxValue,"configured chunk rewards cannot overflow the score integer");
Fresh();var objective=Make(810,cubeCard,TeamType.Team2);Hit(turret,enemy,100);
Check(actionLedger.Total(1)==6,"turret action retains cube-area objective bonus");
units.Remove(objective.Id);var bbCard=new CardUnit{Id="score_bb_spot",Data=new UnitDataCommon(),Labels=[UnitLabel.DropPointBlockbuster]};Publish([bbCard]);Make(811,bbCard,TeamType.Neutral);
Fresh();Call("ScoreDeviceUse",portal,ally,"Portal used");Check(actionLedger.Total(1)==12,"portal use retains Blockbuster-area objective bonus");
Fresh();Call("AwardAction",a,"Device built",999f,Vector3.Zero,null);Call("AwardAction",a,"Build boost assist",1f,Vector3.Zero,null);
Check(actionLedger.Total(1)==0,"no placement or construction boost bonus even inside objective area");
data.MatchEnded=true;Call("ScoreDeviceUse",portal,ally,"Portal used");Hit(turret,enemy,50);Check(actionLedger.Total(1)==0,"ended matches cannot gain device action score");

// Revised device actions: exercise source resolution, thresholds, ownership and repeat behavior.
data.MatchEnded=false;units.Remove(811);data.BlocksData=voxels;
foreach(var name in new[]{"unit_dummy_astro_orbital_skybeam","unit_dummy_eliza_acid_cloud_acid_trap","unit_device_trondson_torpedo"})
{
 Fresh();var source=Device(880,name);Hit(source,enemy,49);Check(actionLedger.Total(1)==0,name+" waits for 50 actual HP");
 Hit(source,enemy,1);Hit(source,enemy,100);Check(actionLedger.Total(1)==15,name+" awards 5 per 50 HP with remainder");
 Hit(source,ally,50);Hit(source,a,50);Check(actionLedger.Total(1)==15,name+" excludes ally and self damage");
}
foreach(var name in new[]{"unit_device_boxer_gravity_well","unit_device_boxer_gravity_well_container","unit_device_kreepy_box"})
{
 Fresh();var source=Device(881,name);Hit(source,enemy,1);Hit(source,enemy,1);
 Check(actionLedger.Total(1)==10,name+" awards 5 per enemy hit without HP threshold or cooldown");
}
Fresh();portal.Transform.Position=new Vector3(3,0,0);Call("ScoreDeviceUse",portal,ally,"Ally spawned");Call("ScoreDeviceUse",portal,ally,"Ally spawned");
Check(actionLedger.Total(1)==40,"enemy-side spawns give 20 for every successful allied use");
portal.Transform.Position=new Vector3(2,0,0);Call("ScoreDeviceUse",portal,ally,"Ally spawned");
Check(actionLedger.Total(1)==50,"exact midline counts as friendly side, worth 10");
portal.Team=TeamType.Team2;a.Team=TeamType.Team2;ally.Team=TeamType.Team2;portal.Transform.Position=Vector3.Zero;
Call("ScoreDeviceUse",portal,ally,"Ally spawned");Check(actionLedger.Total(1)==70,"team two gets the bonus on the opposite half");
portal.Team=a.Team=ally.Team=TeamType.Team1;portal.Transform.Position=Vector3.Zero;
Fresh();enemy.RemoveEffects([new ConstEffectInfo(scanCard.Key)],radar.Team,radar.GetSelfSource());
enemy.AddEffects([new ConstEffectInfo(scanCard.Key)],radar.Team,radar.GetSelfSource(radar.CreateImpactData()));
Check(actionLedger.Total(1)==0,"radar effect admission does not add a duplicate scan award");
enemy.ReportScoreSpots();enemy.ReportScoreSpots();Check(actionLedger.Total(1)==5,"successive radar scan ticks inside the radar cooldown score once");
var secondRadar=Device(882,"unit_device_generic_radar");
enemy.AddEffects([new ConstEffectInfo(scanCard.Key)],secondRadar.Team,secondRadar.GetSelfSource(secondRadar.CreateImpactData()));
enemy.ReportScoreSpots();Check(actionLedger.Total(1)==5,"a second radar from the same owner cannot bypass the cooldown on that enemy");
Set("_actionScoreRules",new ActionScoreRules{RadarCooldown=.05f});Thread.Sleep(80);enemy.ReportScoreSpots();Check(actionLedger.Total(1)==10,"overlapping radars from one owner score once per target after the cooldown");Set("_actionScoreRules",rules);
Fresh();var realLamp=Device(883,"unit_device_djinn_lamp");
var gasCard=new CardUnit{Id="unit_dummy_djinn_acid_cloud_lamp",Data=new UnitDataCommon()};Publish([gasCard]);
createdPickup=null;
Call("CreateLootUnit",new LootItemUnit{LootUnitKey=gasCard.Key,KillerRelativeLootTeam=RelativeTeamType.Opponent},new ZoneTransform(),enemy,realLamp);
var gas=createdPickup!;
Check(gas.OwnerPlayerId==1 && gas.Team==TeamType.Team1 && gas.CreateImpactData().CasterPlayerId==1,"real lamp gas creation preserves builder and combat team");
var gasImpact=gas.CreateImpactData();Call("ScoreDamage",enemy,100f,gasImpact,a,gas);
Check(actionLedger.Total(1)==5,"lamp gas earns 5 per 100 enemy HP even with default impact source key");
Call("ScoreDamage",ally,100f,gasImpact,a,gas);Check(actionLedger.Total(1)==5,"lamp gas cannot score friendly damage");
foreach(var name in new[]{"unit_dummy_astro_orbital_skybeam","unit_device_cogwheel_mortar","unit_device_sarge_bomb"})
{
 Fresh();var source=Device(884,name);
 foreach(int cost in new[]{40,400,2000})
 {
  deviceCard.BaseCost=cost;int before=actionLedger.Total(1);
  Call("ScoreKill",actionVictim,a,true,false,Array.Empty<uint>());Call("ScoreHeroDeviceDestroyed",actionVictim,a,source,source.CreateImpactData());
  Check(actionLedger.Total(1)==before+actionLedger.DeviceValue(cost),name+" destruction scales with cost "+cost+" exactly once");
 }
}
Fresh();var falseCard=new CardBlock{Id="block_false",BlockId=100,HasTeam=true,Passable=BlockPassableType.Enemy,Special=new BlockSpecialInsideEffect{TriggerTeam=RelativeTeamType.Opponent}};
Publish([falseCard]);var fakePos=new Vector3s(1,1,1);var fakeCell=voxels[fakePos];fakeCell.Id=100;fakeCell.Team=TeamType.Team1;voxels.OwnedBlocks[fakePos]=a;
enemy.Transform.Position=new Vector3(1.5f,1.5f,1.5f);Call("RunBlockCheckForUnit",enemy);
Check(actionLedger.Total(1)==10,"enemy entering an owned fake block awards 10 through real block check");
Call("RunBlockCheckForUnit",enemy);Check(actionLedger.Total(1)==10,"remaining inside the fake block is not another trigger");
ally.Transform.Position=enemy.Transform.Position;Call("RunBlockCheckForUnit",ally);Check(actionLedger.Total(1)==10,"friendly fake-block entry earns no points");

// Hero damage is banked across targets and paid per full chunk, so single hits raise no notification.
Fresh();var far=new Vector3(5000,0,0);enemy.Transform.Position=far;spotted.Transform.Position=far;
Call("ScoreDamage",enemy,60f,new ImpactData(),a,a);Check(actionLedger.Total(1)==0,"hero damage below one chunk is banked without an award");
Call("ScoreDamage",spotted,60f,new ImpactData(),a,a);
using(var doc=JsonDocument.Parse(actionLedger.Snapshot(false))){var awards=doc.RootElement.GetProperty("awards");
 Check(actionLedger.Total(1)==rules.HeroDamagePoints && awards.GetArrayLength()==1 && awards[0].GetProperty("reason").GetString()=="Damage dealt","banked damage across two enemies pays one Damage dealt award per full chunk");}
Call("ScoreDamage",enemy,80f,new ImpactData(),a,a);Check(actionLedger.Total(1)==2*rules.HeroDamagePoints,"the remainder carries over to the next chunk");
Call("ScoreDamage",ally,500f,new ImpactData(),a,a);Check(actionLedger.Total(1)==2*rules.HeroDamagePoints,"friendly damage earns no Damage dealt");
Fresh();Call("ScoreDamage",enemy,100f,new ImpactData(),a,device);
using(var doc=JsonDocument.Parse(actionLedger.Snapshot(false))){var awards=doc.RootElement.GetProperty("awards");
 Check(awards.EnumerateArray().All(x=>x.GetProperty("reason").GetString()!="Damage dealt"),"device-credited damage stays Device damage, never Damage dealt");}
// Cumulative breakdown survives notification pruning and catch-up baselines.
var breakdownLedger=new ActionScoreLedger(rules);
for(int i=0;i<300;i++)breakdownLedger.Grant(88,"Kill",75,false);
breakdownLedger.Published();breakdownLedger.Grant(88,"Fire trap explosion",10,true);
var breakdown=breakdownLedger.Breakdown(88);
Check(breakdown.Values.Sum()==breakdownLedger.Total(88) && breakdown["Kill"]==22500 && breakdown["Objective bonus"]==2,"breakdown retains all awards after pruning and publish");
breakdown.Clear();Check(breakdownLedger.Breakdown(88).Count==3,"breakdown copies cannot mutate ledger");
using(var snapshot=JsonDocument.Parse(breakdownLedger.Snapshot(true))) {
 var player=snapshot.RootElement.GetProperty("players")[0];
 Check(player.GetProperty("reasons").EnumerateArray().Sum(p=>p.GetProperty("points").GetInt32())==player.GetProperty("total").GetInt32(),"baseline breakdown reconciles without replaying awards");
}
foreach(int version in new[]{0,2}) {
 var match=new CompletedMatchRecord{MatchId="breakdown",RatingVersion=version,Players=[new CompletedMatchPlayer{PlayerId=88,TotalScore=breakdownLedger.Total(88),ScoreBreakdown=breakdownLedger.Breakdown(88)},new CompletedMatchPlayer{PlayerId=89}]};
 using var stream=new MemoryStream();using var writer=new BinaryWriter(stream,System.Text.Encoding.UTF8,true);match.Write(writer);writer.Flush();stream.Position=0;
 var read=CompletedMatchRecord.ReadRecord(new BinaryReader(stream));
 Check(read.Players[0].ScoreBreakdown!.Values.Sum()==read.Players[0].TotalScore && read.Players[1].ScoreBreakdown==null,"score archive roundtrip with rating version "+version);
}
using(var finalSnapshot=JsonDocument.Parse(breakdownLedger.Snapshot(false,true)))
 Check(finalSnapshot.RootElement.GetProperty("players")[0].GetProperty("reasons").GetArrayLength()==3,"final results include full breakdown");
using(var regularSnapshot=JsonDocument.Parse(breakdownLedger.Snapshot(false)))
 Check(regularSnapshot.RootElement.GetProperty("players")[0].GetProperty("reasons").ValueKind==JsonValueKind.Null,"routine award updates do not resend full breakdowns");
Console.WriteLine($"PASS action scoring: {checks} checks");
public class EmptyInitiator : DispatchProxy
{
 protected override object? Invoke(MethodInfo? method,object?[]? args)=>method!.ReturnType.IsValueType?Activator.CreateInstance(method.ReturnType):null;
}



