using System.Text.Json;
using System.Reflection;
using BNLReloadedServer.Database;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ServerTypes;
void TestMode(IGameInitiator initiator, string expected)
{
    var game = new GameInstance(null!, null!, "test", initiator);
    var result = typeof(GameInstance).GetMethod("PublicMode",BindingFlags.NonPublic|BindingFlags.Instance)!.Invoke(game,null);
    if (!expected.Equals(result)) throw new Exception($"Expected {expected}, got {result}");
}
Databases.SetRegionDatabase(DispatchProxy.Create<IRegionServerDatabase, ModeStub>());
var trial = DispatchProxy.Create<IGameInitiator, ModeStub>();
TestMode(trial,"time_assault");
((ModeStub)trial).Editor=true;
TestMode(trial,"editor_test");
TestMode(new WaitingArenaInitiator(new CardGameMode()),"deathmatch");
((ModeStub)trial).Editor=false;
((ModeStub)trial).Mode="game_mode_tutorial";
TestMode(trial,"tutorial");
var players = new List<PublicHomePlayer>();
void Check(string activity, string? detail, string? mode=null, bool started=false,
    bool custom=false, bool spectator=false, bool editing=false, bool queued=false)
{
    var player = PublicHomePlayer.Create((uint)players.Count+1, "Test "+players.Count,
        spectator, custom, queued, editing, mode, started);
    if (player.Activity != activity || player.Detail != detail) throw new Exception(player.ToString());
    players.Add(player);
}
Check("menu",null);
Check("menu","map_editor",editing:true);
Check("game","editor_test","editor_test",true,editing:true);
Check("custom","custom_lobby",custom:true);
Check("custom","custom_match","custom_match",true,custom:true);
Check("spectating","spectating_game","custom_match",true,true,true);
Check("spectating","spectating_lobby",custom:true,spectator:true);
Check("spectating","spectating_game","ranked",true,spectator:true);
Check("queue",null,queued:true,editing:true);
Check("game","deathmatch","deathmatch",true,queued:true);
Check("game","match_lobby","casual");
foreach(var mode in new[]{"time_assault","tutorial","casual","ranked","conquest"})
    Check("game",mode,mode,true);
if(args.Length>0) File.WriteAllText(args[0],JsonSerializer.Serialize(new PublicHomeSnapshot(
    1,"region",DateTimeOffset.UtcNow.ToString("O"),players.ToArray()),
    new JsonSerializerOptions { PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower }));
Console.WriteLine($"PASS {players.Count} online activities and 4 game modes");

public class ModeStub : DispatchProxy
{
    public bool Editor;
    public string Mode="game_mode_time_trial";
    protected override object? Invoke(MethodInfo? method, object?[]? args) => method?.Name switch {
        "IsMapEditor" => Editor,
        "GetGameMode" => new Key(Mode),
        _ => throw new NotSupportedException(method?.Name)
    };
}
