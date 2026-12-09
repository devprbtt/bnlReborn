using System.Diagnostics;

namespace BNLReloadedServer.Bots;

// Where a bot's tick time goes, summed over the zone's 10 s report window (GameZone.TickBots logs and resets it).
// Stopwatch timestamps cost tens of nanoseconds; a bot tick is hundreds of microseconds or more.
public sealed class BotCost
{
    public enum Part { Grid, BuildPlan, BuilderTick, Route, Decide }
    public static readonly int Parts = Enum.GetValues<Part>().Length;

    public readonly double[] Ms = new double[Parts];
    public long Searches, Expansions, Deferred;

    public void Add(Part part, long start) => Ms[(int)part] += Stopwatch.GetElapsedTime(start).TotalMilliseconds;

    public void AddTo(BotCost total)
    {
        for (var i = 0; i < Parts; i++) total.Ms[i] += Ms[i];
        total.Searches += Searches; total.Expansions += Expansions; total.Deferred += Deferred;
    }

    public void Clear() { Array.Clear(Ms); Searches = Expansions = Deferred = 0; }

    public string Describe() =>
        string.Join(", ", Enum.GetValues<Part>().Select(p => $"{p} {Ms[(int)p]:0.0}")) +
        $" ms; {Searches} route searches, {Expansions} expansions, {Deferred} deferred";
}
