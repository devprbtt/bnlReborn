using BNLReloadedServer.BaseTypes;

namespace BNLReloadedServer.Database;

public static class StaticMapWeather
{
    public const string Preset="DaytimeCold";

    public static void Apply(Card card)
    {
        if(card is not CardMap map)return;
        map.DynamicWeather=false;
        if(map.Id==ParadiseWeatherRegistration.MapId)
        {
            map.Name=new LocalizedString{Text="Paradise",Data=[]};
            map.Description=new LocalizedString{Text="Clear, cold daylight throughout the match.",Data=[]};
        }
    }

    // Same resolved value for new matches and the public menu feed.
    // An absent file or "auto" follows the original UTC December rotation.
    private static readonly object SeasonLock = new();
    private static long nextRead;
    private static string? rule;

    public static bool WinterActive(DateTimeOffset now)
    {
        lock (SeasonLock)
        {
            if (Environment.TickCount64 >= nextRead)
            {
                var path = Path.Combine(Databases.ConfigsFolderPath, "season.txt");
                try { rule = File.Exists(path) ? File.ReadAllText(path).Trim().ToLowerInvariant() : null; }
                catch (IOException) { } // Keep the previous rule during a file replacement.
                catch (UnauthorizedAccessException) { }
                nextRead = Environment.TickCount64 + 2000;
            }
            return rule switch { "regular" => false, "winter" => true, _ => now.UtcDateTime.Month == 12 };
        }
    }

    internal static void ApplyDecemberRotation(MapData map, GameRankingType? ranking, DateTimeOffset now)
    {
        if (!WinterActive(now) || ranking is not (GameRankingType.Friendly or GameRankingType.Ranked))
            return;
        map.Properties ??= new MapDataProps();
        map.Properties.Render = Preset + "_winter";
    }

    public static MapData? Apply(MapData? map)
    {
        if(map is null)return null;
        map.Properties??=new MapDataProps();
        // Preserve the winter terrain theme while selecting the cold-sunny base preset.
        map.Properties.Render=map.Properties.Render?.EndsWith("_winter",StringComparison.OrdinalIgnoreCase)==true ? Preset+"_winter" : Preset;
        return map;
    }
}
