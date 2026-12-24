using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using BNLReloadedServer.Logging;

namespace BNLReloadedServer.ServerTypes;

public sealed record OfficialVideo(string Id, string Title, long PublishedAt, int DurationSeconds, bool ExternalOnly);

internal static class OfficialUploads
{
    internal const string Channel = "UCh2e0bCY5D4UmQDg51w7e3w";
    static readonly Regex IdFormat = new(@"\A[A-Za-z0-9_-]{11}\z", RegexOptions.CultureInvariant);
    static OfficialVideo? latest;
    static long expires;
    internal static OfficialVideo? Latest => Environment.TickCount64 < Interlocked.Read(ref expires)
        ? Volatile.Read(ref latest) : null;

    // A real HTTPS parent page supplies the embedding origin. No custom player controls or autoplay.
    internal static string? PlayerPage(string? id, OfficialVideo? current)
    {
        if (current == null || current.ExternalOnly || id == null || !IdFormat.IsMatch(id) || id != current?.Id) return null;
        return $$$"""
            <!doctype html><html lang="en"><head><meta charset="utf-8">
            <meta name="referrer" content="strict-origin-when-cross-origin">
            <title>Block N Load Reborn</title>
            <style>html,body,#player{width:100%;height:100%;margin:0;border:0;display:block;background:#101820;overflow:hidden}</style>
            </head><body><div id="player"></div>
            <script>
            const send = text => window.chrome?.webview?.postMessage(text);
            function onYouTubeIframeAPIReady(){
              new YT.Player("player",{videoId:"{{{id}}}",width:"100%",height:"100%",
                playerVars:{origin:location.origin,playsinline:1,autoplay:0},
                events:{onReady:()=>send("ready"),onError:()=>send("error")}});
            }
            </script><script src="https://www.youtube.com/iframe_api"></script></body></html>
            """;
    }

    internal static async Task Run(HttpClient http, string key, CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(30));
        try
        {
            do
            {
                try
                {
                    var video = await Fetch(http, key, stop);
                    Volatile.Write(ref latest, video);
                    Interlocked.Exchange(ref expires, Environment.TickCount64 + 6 * 3600000L);
                }
                catch (Exception e) when (!stop.IsCancellationRequested)
                {
                    Log.Warn(LogCat.Panel, "Official video refresh failed (" + e.GetType().Name + ")");
                }
            } while (await timer.WaitForNextTickAsync(stop));
        }
        catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
    }

    internal static async Task<OfficialVideo?> Fetch(HttpClient http, string key, CancellationToken ct)
    {
        async Task<JsonElement> Items(string query)
        {
            using var req = new HttpRequestMessage(HttpMethod.Get,"https://www.googleapis.com/youtube/v3/" + query);
            req.Headers.Add("X-Goog-Api-Key",key);
            using var response = await http.SendAsync(req,ct);
            response.EnsureSuccessStatusCode();
            using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(ct));
            return json.RootElement.GetProperty("items").Clone();
        }

        var channels = await Items("channels?part=contentDetails&id="+Channel);
        string uploads = channels[0].GetProperty("contentDetails").GetProperty("relatedPlaylists").GetProperty("uploads").GetString()!;
        var list = await Items("playlistItems?part=contentDetails&maxResults=20&playlistId="+Uri.EscapeDataString(uploads));
        var ids = list.EnumerateArray().Select(v=>v.GetProperty("contentDetails").GetProperty("videoId").GetString())
            .OfType<string>().Where(id=>IdFormat.IsMatch(id)).ToHashSet();
        if (ids.Count==0) return null;
        var items = await Items("videos?part=snippet,status,contentDetails,liveStreamingDetails&id="+string.Join(",",ids));
        OfficialVideo? pick = null;
        foreach (var v in items.EnumerateArray())
        {
            if (!v.TryGetProperty("status",out var status) || !v.TryGetProperty("snippet",out var snippet) ||
                !v.TryGetProperty("contentDetails",out var details) || v.TryGetProperty("liveStreamingDetails",out _) ||
                status.GetProperty("privacyStatus").GetString()!="public" ||
                snippet.GetProperty("channelId").GetString()!=Channel || snippet.GetProperty("liveBroadcastContent").GetString()!="none") continue;
            var id = v.GetProperty("id").GetString();
            var title = snippet.GetProperty("title").GetString()?.Trim();
            if (id==null || !ids.Contains(id) || string.IsNullOrEmpty(title) || title.Length>256 ||
                !snippet.GetProperty("publishedAt").TryGetDateTimeOffset(out var date) || date>DateTimeOffset.UtcNow) continue;
            int seconds;
            try { seconds = checked((int)XmlConvert.ToTimeSpan(details.GetProperty("duration").GetString()!).TotalSeconds); }
            catch (Exception e) when (e is FormatException or OverflowException or ArgumentNullException) { continue; }
            if (seconds>0 && (pick==null || date.ToUnixTimeSeconds()>pick.PublishedAt))
                pick = new OfficialVideo(id,title,date.ToUnixTimeSeconds(),seconds,!status.GetProperty("embeddable").GetBoolean());
        }
        return pick;
    }
}
