using System.Text.Json;
using System.Text.Json.Serialization;

namespace BNLReloadedServer.Bots;

// Per-hero weapon rules for server bots. Same file and meaning as the client bot harness
// (blocknload-unity-upgrade tools/Bots/hero_profiles.json): one rule per weapon mode, matched by gear key
// exactly or by prefix (perk variants are named <base gear>_<perk>); the longest matching key wins.
public sealed class BotProfileRule
{
    [JsonPropertyName("hero")] public string Hero { get; set; } = "";
    [JsonPropertyName("gear")] public string Gear { get; set; } = "";
    [JsonPropertyName("fire")] public string Fire { get; set; } = "primary";
    [JsonPropertyName("intent")] public string Intent { get; set; } = "skip";
    [JsonPropertyName("min")] public float Min { get; set; }
    [JsonPropertyName("best")] public float Best { get; set; } = -1f;
    [JsonPropertyName("max")] public float Max { get; set; }
    [JsonPropertyName("weight")] public float Weight { get; set; } = 1f;
    [JsonPropertyName("allyBelow")] public float AllyBelow { get; set; } = -1f;
    [JsonPropertyName("selfBelow")] public float SelfBelow { get; set; } = -1f;
    [JsonPropertyName("noEnemyWithin")] public float NoEnemyWithin { get; set; }
    [JsonPropertyName("aim")] public string Aim { get; set; } = "auto";
    [JsonPropertyName("note")] public string Note { get; set; } = "";
    // Scoped fire: at or beyond this distance the bot may stand still to shoot (a sniper aiming); closer it no-scopes
    // on the move like every other weapon. 0: never stands still.
    [JsonPropertyName("scopeAbove")] public float ScopeAbove { get; set; }
    // Follow-up: after a shot from this rule closer than followUpBelow, switch to this gear to finish the target
    // (e.g. a sniper's opener, then the revolver for damage per second).
    [JsonPropertyName("followUp")] public string FollowUp { get; set; } = "";
    [JsonPropertyName("followUpBelow")] public float FollowUpBelow { get; set; }
    // Now and then: after this rule fires, it rests about this many seconds (±25%) before it can be chosen again
    // (e.g. Eliza's chem grenade between bubble gun volleys). 0: no rest.
    [JsonPropertyName("every")] public float Every { get; set; }
    // Active abilities: what the ability is used on ("heroes", "devices" or "both") and how many of them must be in
    // range before an area ability is cast.
    // Only while the other mode of the same gear has an empty magazine (Kreepy's gloves: punch when the clip is out,
    // reload once the enemy is out of punching range). Never walked in to (CloseInReach).
    [JsonPropertyName("whenEmpty")] public bool WhenEmpty { get; set; }
    // Only at targets running away from the bot (Juan's triple shuriken at a hero breaking off).
    [JsonPropertyName("fleeing")] public bool Fleeing { get; set; }
    [JsonPropertyName("targets")] public string Targets { get; set; } = "heroes";
    [JsonPropertyName("count")] public int Count { get; set; } = 1;
    // Never aimed inside the team's own base: no target within this many metres of a living cube of the team's, or
    // beside one of its devices (Cogwheel's volley shells its own blocks). 0: anywhere.
    [JsonPropertyName("avoidOwnBase")] public float AvoidOwnBase { get; set; }

    [JsonIgnore] public byte Tool => Fire == "alt" ? (byte)1 : (byte)0;
    [JsonIgnore] public float BestRange => Best >= 0f ? Best : Max;
}

public sealed class BotProfileDefaults
{
    [JsonPropertyName("allyBelow")] public float AllyBelow { get; set; } = 0.7f;
    [JsonPropertyName("selfBelow")] public float SelfBelow { get; set; } = 0.6f;
    [JsonPropertyName("switchMargin")] public float SwitchMargin { get; set; } = 0.2f;
    [JsonPropertyName("minGearHold")] public float MinGearHold { get; set; } = 1.5f;
}

public sealed class BotProfileFile
{
    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("defaults")] public BotProfileDefaults Defaults { get; set; } = new();
    [JsonPropertyName("rules")] public List<BotProfileRule> Rules { get; set; } = [];
}

public static class BotProfiles
{
    private static BotProfileFile? _loaded;
    private static readonly object Gate = new();
    public static string? LoadError { get; private set; }

    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "Bots", "hero_profiles.json");

    public static BotProfileFile File
    {
        get
        {
            lock (Gate)
            {
                if (_loaded != null) return _loaded;
                try
                {
                    _loaded = JsonSerializer.Deserialize<BotProfileFile>(System.IO.File.ReadAllText(DefaultPath)) ?? new BotProfileFile();
                    if (_loaded.Rules.Count == 0) LoadError = "no rules in " + DefaultPath;
                }
                catch (Exception e)
                {
                    LoadError = e.Message;
                    _loaded = new BotProfileFile();
                }
                return _loaded;
            }
        }
    }

    // Test hook: load from an explicit file.
    public static void LoadFrom(string path)
    {
        lock (Gate)
        {
            _loaded = JsonSerializer.Deserialize<BotProfileFile>(System.IO.File.ReadAllText(path)) ?? new BotProfileFile();
            LoadError = null;
        }
    }

    public static List<BotProfileRule> For(string gearKey, byte tool)
    {
        var result = new List<BotProfileRule>();
        var bestLength = -1;
        foreach (var rule in File.Rules)
        {
            if (rule.Tool != tool || string.IsNullOrEmpty(rule.Gear)) continue;
            if (gearKey != rule.Gear && !gearKey.StartsWith(rule.Gear + "_", StringComparison.Ordinal)) continue;
            if (rule.Gear.Length > bestLength) { result.Clear(); bestLength = rule.Gear.Length; }
            if (rule.Gear.Length == bestLength) result.Add(rule);
        }
        return result;
    }
}
