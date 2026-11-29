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

// When a server bot uses its hero's ability. use: attack (the target it fights, min..max away, in sight), close (any
// enemy within max), fight (fighting a target within max), heal (an ally within max below `below`; `self` counts the
// bot too), escape (in a fight and itself below `below`), emplace (a trigger ability held while it fights a target
// min..max away, released after the fight).
public sealed class BotAbilityRule
{
    [JsonPropertyName("ability")] public string Ability { get; set; } = "";
    [JsonPropertyName("use")] public string Use { get; set; } = "";
    [JsonPropertyName("min")] public float Min { get; set; }
    [JsonPropertyName("max")] public float Max { get; set; } = 20f;
    [JsonPropertyName("below")] public float Below { get; set; } = 0.5f;
    [JsonPropertyName("self")] public bool Self { get; set; }
    [JsonPropertyName("note")] public string Note { get; set; } = "";
}

public sealed class BotProfileFile
{
    [JsonPropertyName("version")] public int Version { get; set; }
    [JsonPropertyName("defaults")] public BotProfileDefaults Defaults { get; set; } = new();
    [JsonPropertyName("rules")] public List<BotProfileRule> Rules { get; set; } = [];
    [JsonPropertyName("abilities")] public List<BotAbilityRule> Abilities { get; set; } = [];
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

    public static BotAbilityRule? Ability(string? abilityId) =>
        abilityId == null ? null : File.Abilities.FirstOrDefault(a => a.Ability == abilityId);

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
