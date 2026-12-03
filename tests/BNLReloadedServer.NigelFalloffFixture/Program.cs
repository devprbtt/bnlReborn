using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;

int checks=0;
var closeRange = args.Length == 4 && args[3] == "close-range";
var falloff25 = args.Length == 4 && args[3] == "falloff-25";
var earlierFalloff = falloff25 || (args.Length == 4 && args[3] == "falloff-30");
float fullDamage = earlierFalloff ? 34 : closeRange ? 36 : 40;
int falloffStart = falloff25 ? 25 : earlierFalloff ? 30 : 40;
void Check(bool ok,string label){if(!ok)throw new Exception(label);checks++;}
void Near(float value,float expected,string label)=>Check(MathF.Abs(value-expected)<.0002f,label);
var before=JsonNode.Parse(File.ReadAllText(args[0]))!.AsArray().ToDictionary(c=>c!["_id"]!.GetValue<string>(),c=>c!);
var after=JsonNode.Parse(File.ReadAllText(args[1]))!.AsArray().ToDictionary(c=>c!["_id"]!.GetValue<string>(),c=>c!);
IEnumerable<JsonObject> Nodes(JsonNode? node)
{
    if(node is JsonObject obj){yield return obj;foreach(var p in obj)foreach(var c in Nodes(p.Value))yield return c;}
    if(node is JsonArray arr)foreach(var item in arr)foreach(var c in Nodes(item))yield return c;
}
((ServerCatalogue)Databases.Catalogue).Replicate(File.ReadAllText(args[1]).Deserialize<List<Card>>()!);
var zone=(GameZone)RuntimeHelpers.GetUninitializedObject(typeof(GameZone));
const BindingFlags hidden=BindingFlags.Instance|BindingFlags.NonPublic;
typeof(GameZone).GetField("_gameInitiator",hidden)!.SetValue(zone,new WaitingArenaInitiator(new CardGameMode()));
var convert=typeof(GameZone).GetMethod("ConvertToDamageData",hidden)!;
float At(InstEffectDamage effect,float distance,bool crit=false)=>((DamageData)convert.Invoke(zone,
    [effect.Damage,new Vector3(distance,0,0),Vector3.Zero,null,false,crit,effect.CritModifier,effect.Falloff])!).EnemyDamage;
var csv=new List<string>{"gear,distance,before_body,after_body,before_critical,after_critical"};
foreach(var id in new[]{"gear_hunter_rifle","gear_hunter_rifle_spot_shot"})
{
    InstEffectDamage Damage(JsonNode card)=>Nodes(card["tools"]![0]).Single(n=>n["type"]?.GetValue<string>()=="damage").ToJsonString().Deserialize<InstEffectDamage>()!;
    var old=Damage(before[id]);var next=Damage(after[id]);
    Near(next.Damage!.PlayerDamage, fullDamage, "close body damage");
    Near(next.Damage.WorldDamage, old.Damage!.WorldDamage, "world damage preserved");
    Near(next.CritModifier,1.625f,"headshot multiplier preserved");
    Near(At(next, falloffStart), fullDamage, "full damage at the falloff threshold");
    Check(At(next, falloffStart + 0.01f) < fullDamage, "falloff starts immediately after the threshold");
    foreach (float distance in new[] { 25f, 30f, 40f, 50f, 60f, 70f, 80f, 90f, 100f })
    {
        float decay = MathF.Max(0f, distance - falloffStart) / (100f - falloffStart);
        float expected = fullDamage * (1f - 0.45f * decay);
        Near(At(next,distance),expected,"native body damage at"+distance);
        Near(At(next,distance,true),expected*1.625f,"native headshot damage at"+distance);
        Check(At(next,distance)<=At(old,distance)+.0001f,"range tuning cannot increase damage");
        csv.Add(FormattableString.Invariant($"{id},{distance},{At(old,distance)},{At(next,distance)},{At(old,distance,true)},{At(next,distance,true)}"));
    }
    Near(At(next,101),0,"maximum range remains100m");
}
Check(after.Keys.SequenceEqual(before.Keys),"no catalogue cards added or removed");
var changed=after.Keys.Where(id=>!JsonNode.DeepEquals(before[id],after[id])).ToHashSet();
Check(changed.SetEquals(["gear_hunter_rifle","gear_hunter_rifle_spot_shot"]),"only the two rifle variants change");
foreach(var id in changed)
{
    var normalized=after[id].DeepClone();
    var normalizedDamage = Nodes(normalized["tools"]![0]).Single(n => n["type"]?.GetValue<string>() == "damage");
    if (earlierFalloff)
    {
        int priorRange = falloff25 ? 30 : 40;
        int priorDamage = falloff25 ? 34 : 36;
        normalizedDamage["damage"]!["player_damage"] = priorDamage;
        normalizedDamage["falloff"]!["max_damage_range"] = priorRange;
        Check(normalized["reticles"]![0]!["preview_damage_range"]!.GetValue<int>() == falloffStart,
            "reticle reflects the new full-damage range");
        normalized["reticles"]![0]!["preview_damage_range"] = priorRange;
        normalized["description"]!["text"] = normalized["description"]!["text"]!.GetValue<string>()
            .Replace("Damage - 34", $"Damage - {priorDamage}")
            .Replace($"Max Damage Range - {falloffStart}", $"Max Damage Range - {priorRange}");
        VerifyScopedWire(before[id], after[id], id);
    }
    else if (closeRange)
    {
        normalizedDamage["damage"]!["player_damage"] = 40;
        normalized["description"]!["text"] = normalized["description"]!["text"]!.GetValue<string>()
            .Replace("Damage - 36", "Damage - 40");
        normalized["tools"]![0]!["timing"]!["pre_attack_time"] = 0.0001;
        normalized["tools"]![1] = before[id]["tools"]![1]!.DeepClone();
        VerifyScopedWire(before[id], after[id], id);
    }
    else
    {
        normalizedDamage["falloff"]!["max_damage_range"] = 50;
        normalized["description"]!["text"] = normalized["description"]!["text"]!.GetValue<string>()
            .Replace("Max Damage Range - 40", "Max Damage Range - 50");
        normalized["reticles"]![0]!["preview_damage_range"] = 50;
    }
    Check(JsonNode.DeepEquals(before[id],normalized),"all other weapon fields remain unchanged");
}
File.WriteAllLines(args[2],csv);
Console.WriteLine("NIGEL_FALLOFF PASS "+checks+" checks; actual engine damage saved");

void VerifyScopedWire(JsonNode oldCard, JsonNode nextCard, string id)
{
    CardGear oldGear = (CardGear)oldCard.ToJsonString().Deserialize<Card>()!;
    CardGear nextGear = (CardGear)nextCard.ToJsonString().Deserialize<Card>()!;
    using var wire = new MemoryStream();
    using var writer = new BinaryWriter(wire);
    CardGear.WriteRecord(writer, nextGear);
    writer.Flush();
    wire.Position = 0;
    CardGear replicated = CardGear.ReadRecord(new BinaryReader(wire));
    Check(wire.Position == wire.Length, id + " gear packet read completely");
    var oldAim = (ToolAiming)oldGear.Tools![1];
    var aimed = (ToolAiming)replicated.Tools![1];
    var cone = aimed.ConeOfFire!;
    Near(aimed.CameraFov, 30, id + " wider FOV survives the wire");
    Near(aimed.MoveSpeedMod, oldAim.MoveSpeedMod, id + " ADS movement speed unchanged");
    Near(cone.Angle, 0, id + " standing ADS spread");
    Near(cone.Angle + cone.CrouchMod, 0, id + " crouching ADS spread");
    Near(cone.Angle + cone.MoveMod, 0, id + " walking ADS spread");
    Near(cone.MaxBloom, 0, id + " no grounded ADS shot bloom");
    Near(cone.Angle + cone.JumpMod, oldAim.ConeOfFire!.Angle + oldAim.ConeOfFire!.JumpMod, id + " original airborne ADS cone");
    Check(cone.ResetSpeed * 0.0001f > 50f && ((ToolShot)replicated.Tools[0]).Timing!.PreAttackTime == 0.001f,
        id + " prior spread resolves before the first scoped projectile");
}
