using System.Text.Json;
using BNLReloadedServer.ServerTypes;
using System.Net.Http.Json;

var mock = new Mock();
var v = await OfficialUploads.Fetch(new HttpClient(mock),"fixture",default);
if(v is not { Id:"ZFa9JLkOyig", DurationSeconds:323 } || mock.Calls!=3)throw new Exception("selection");
var body=JsonSerializer.Serialize(new LiveStreamSnapshot(1,[],v), new JsonSerializerOptions {PropertyNamingPolicy=JsonNamingPolicy.SnakeCaseLower});
if(!body.Contains("\"duration_seconds\":323")||!body.Contains("\"published_at\"")||body.Contains("fixture"))throw new Exception("wire");
var html=OfficialUploads.PlayerPage(v.Id,v)!;
if(!html.Contains("autoplay:0") || !html.Contains(v.Id) || OfficialUploads.PlayerPage("xxxxxxxxxxx",v)!=null ||
    OfficialUploads.PlayerPage(null,null)!=null || OfficialUploads.PlayerPage("<script>",v)!=null) throw new Exception("player page");
if(args.Length==1)File.WriteAllText(args[0],html);
mock.Restricted=true;
var external=await OfficialUploads.Fetch(new HttpClient(mock),"fixture",default);
if(external is not {ExternalOnly:true,Id:"abcdefghijk"} || OfficialUploads.PlayerPage(external.Id,external)!=null)throw new Exception("external fallback");
mock.Empty=true;
if(await OfficialUploads.Fetch(new HttpClient(mock),"fixture",default)!=null || mock.Calls!=8)throw new Exception("empty");
Console.WriteLine("OFFICIAL_VIDEO_OK");

sealed class Mock:HttpMessageHandler
{
    public int Calls;
    public bool Empty,Restricted;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r,CancellationToken ct)
    {
        Calls++;
        var u=r.RequestUri!;
        if(u.Host!="www.googleapis.com"||u.Query.Contains("fixture")||r.Headers.GetValues("X-Goog-Api-Key").Single()!="fixture")throw new Exception("key");
        object Video(string id,int day,bool embed=true,string privacy="public",string channel=OfficialUploads.Channel,string live="none") =>
            new { id,status=new {privacyStatus=privacy,embeddable=embed},snippet=new {channelId=channel,title="Test upload",publishedAt=$"2026-01-0{day}T00:00:00Z",liveBroadcastContent=live},contentDetails=new{duration="PT5M23S"} };
        var ids=new[]{"ZFa9JLkOyig","abcdefghijk","bcdefghijkl","cdefghijklm","defghijklmn","efghijklmno","../bad"};
        object items=u.Segments.Last() switch{
            "channels" when u.Query.Contains(OfficialUploads.Channel)=>new[]{new{contentDetails=new{relatedPlaylists=new{uploads="test-list"}}}},
            "playlistItems" when u.Query.Contains("test-list")=>ids.Take(Empty?0:ids.Length).Select(videoId=>new{contentDetails=new{videoId}}).ToArray(),
            "videos" when !u.Query.Contains("bad")=>new[]{Video(ids[1],Restricted?6:1,false),Video(ids[2],7,privacy:"private"),Video(ids[3],8,channel:"other"),Video(ids[4],9,live:"live"),Video(ids[0],2),Video(ids[5],1),Video("xxxxxxxxxxx",9)},
            _=>throw new Exception("unexpected request")
        };
        return Task.FromResult(new HttpResponseMessage{Content=JsonContent.Create(new{items})});
    }
}
