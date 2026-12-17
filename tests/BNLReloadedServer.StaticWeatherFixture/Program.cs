using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;

var original = Environment.CurrentDirectory;
var sandbox = Directory.CreateTempSubdirectory("season-test-");
Environment.CurrentDirectory = sandbox.FullName;
try
{
int checks=0;
void Check(bool value,string message){if(!value)throw new Exception(message);checks++;}
foreach(var id in new[]{"map_sr2_eco_city",ParadiseWeatherRegistration.MapId,"map_tutorial","map_custom"})
foreach(var configured in new[]{false,true})
{
    var map=new CardMap{Id=id,Key=new Key(id),DynamicWeather=configured};
    StaticMapWeather.Apply(map);
    Check(!map.DynamicWeather,"catalogue dynamic flag cleared: "+id);
    Check(!ParadiseWeatherRegistration.IsEnabled(map.Key,configured),"stale flag cannot enable weather: "+id);
    Check(ParadiseWeatherRegistration.StartTime(map.Key,DateTimeOffset.UtcNow,configured)==null,"no weather epoch: "+id);
    using var bytes=new MemoryStream();map.Write(new BinaryWriter(bytes));bytes.Position=0;
    Check(!CardMap.ReadRecord(new BinaryReader(bytes)).DynamicWeather,"disabled flag reaches clients");
}
foreach(var old in new[]{"DaytimeWarm","Night","Sunset","Overcast","DaytimeCold","", "unknown"})
{
    var map=new MapData{Properties=new MapDataProps{Render=old,AudioAmbience="ambient_test",Plane="WaterPlane",PlanePosition=42}};
    Check(ReferenceEquals(map,StaticMapWeather.Apply(map))&&map.Properties.Render=="DaytimeCold","all render presets become Cold Sunny");
    Check(map.Properties.AudioAmbience=="ambient_test"&&map.Properties.PlanePosition==42&&map.Properties.Plane=="WaterPlane","unrelated map properties preserved");
}
var winter=new MapData{Properties=new MapDataProps{Render="DaytimeWarm_winter"}};StaticMapWeather.Apply(winter);
Check(winter.Properties.Render=="DaytimeCold_winter","winter terrain keeps its theme with cold daylight");
Check(StaticMapWeather.Apply((MapData?)null)==null,"missing map remains missing");
var empty=new MapData();StaticMapWeather.Apply(empty);Check(empty.Properties?.Render=="DaytimeCold","maps without properties get fixed preset");
var legacy=new CardMap{Id=ParadiseWeatherRegistration.MapId,DynamicWeather=true};StaticMapWeather.Apply(legacy);
Check(legacy.Name?.Text=="Paradise"&&!legacy.Description!.Text!.Contains("night"),"legacy map no longer advertises dynamic weather");
var applyRotation = typeof(StaticMapWeather).GetMethod("ApplyDecemberRotation",
    System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
foreach (var ranking in Enum.GetValues<GameRankingType>())
foreach (int month in new[] { 1, 11, 12 })
{
    var map = new MapData { Properties = new MapDataProps { Render = "DaytimeCold", Plane = "WaterPlane", PlanePosition = 42 } };
    applyRotation.Invoke(null, [map, ranking, new DateTimeOffset(2026, month, 2, 0, 0, 0, TimeSpan.Zero)]);
    string expected = month == 12 && ranking is GameRankingType.Friendly or GameRankingType.Ranked
        ? "DaytimeCold_winter" : "DaytimeCold";
    Check(map.Properties.Render == expected && map.Properties.Plane == "WaterPlane" && map.Properties.PlanePosition == 42,
        "only December Casual and Ranked use the seasonal render, with map properties preserved");
}
Directory.CreateDirectory(Databases.ConfigsFolderPath);
var path = Path.Combine(Databases.ConfigsFolderPath,"season.txt");
foreach (var (mode,month,expected) in new[] { ("regular",12,false), ("winter",7,true), ("auto",7,false) })
{
    File.WriteAllText(path,mode);
    Thread.Sleep(2100);
    var now = new DateTimeOffset(2026,month,2,0,0,0,TimeSpan.Zero);
    var map = new MapData { Properties = new MapDataProps { Render = "DaytimeCold" } };
    applyRotation.Invoke(null,[map,GameRankingType.Friendly,now]);
    Check(map.Properties.Render == (expected ? "DaytimeCold_winter" : "DaytimeCold"),"override "+mode);
    var home = new BNLReloadedServer.ServerTypes.PublicHomeSnapshot(1,"region","",[]);
    if(mode!="auto") Check(home.Season==mode,"home override "+mode);
}
Console.WriteLine($"STATIC_WEATHER_FIXTURE_OK checks={checks}");
}
finally
{
    Environment.CurrentDirectory = original;
    sandbox.Delete(true);
}
