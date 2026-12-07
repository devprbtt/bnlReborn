using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;

namespace BNLReloadedServer.Bots;

// Which hero class a fill bot plays, and which bot leaves when a player takes its seat. A team aims for one of three
// line-ups of five, in this order of preference: 2 brains / 1 skill / 2 brawn, 2 / 2 / 1, then 1 / 2 / 2. The players
// on the team pick the line-up (the first one they overflow least); bots then fill the class furthest below it and,
// when a player joins, the bot whose class stands furthest above it leaves. Bots are never swapped only to rebalance.
public static class BotTeamComp
{
    public enum HeroClass { Brains, Skills, Brawn }

    public static readonly HeroClass[] Order = [HeroClass.Brains, HeroClass.Skills, HeroClass.Brawn];

    // (brains, skills, brawn) for a team of five, in order of preference.
    public static readonly int[][] LineUps = [[2, 1, 2], [2, 2, 1], [1, 2, 2]];

    public static HeroClass? ClassOf(Key heroKey)
    {
        var cls = (heroKey.GetCard<CardUnit>()?.Data as UnitDataPlayer)?.Class;
        if (cls == CatalogueHelper.BrainsClassKey) return HeroClass.Brains;
        if (cls == CatalogueHelper.SkillsClassKey) return HeroClass.Skills;
        if (cls == CatalogueHelper.BrawnClassKey) return HeroClass.Brawn;
        return null;
    }

    private static int[] Count(IEnumerable<HeroClass?> classes)
    {
        var n = new int[3];
        foreach (var c in classes) if (c is { } k) n[(int)k]++;
        return n;
    }

    // The line-up for the team's players, scaled to the team size: the first that they overflow least.
    public static double[] LineUp(IEnumerable<HeroClass?> players, int teamSize)
    {
        var have = Count(players);
        double[]? best = null; var bestOver = double.MaxValue;
        foreach (var lineUp in LineUps)
        {
            var target = lineUp.Select(t => t * teamSize / 5.0).ToArray();
            var over = Enumerable.Range(0, 3).Sum(i => Math.Max(0, have[i] - target[i]));
            if (over < bestOver - 1e-9) { bestOver = over; best = target; }
        }
        return best!;
    }

    // The class the next bot should play: the one furthest below the line-up (first in Order on a tie).
    public static HeroClass NextBot(IEnumerable<HeroClass?> players, IEnumerable<HeroClass?> bots, int teamSize)
    {
        var playerList = players.ToList();
        var target = LineUp(playerList, teamSize);
        var have = Count(playerList.Concat(bots));
        // Ties go to the class the team has fewest of, then to Order (three brawn players get a brain and a skill).
        return Order.OrderByDescending(c => target[(int)c] - have[(int)c]).ThenBy(c => have[(int)c]).ThenBy(c => (int)c).First();
    }

    // Which of the bots (by position in `bots`, oldest first) leaves for a player: one of the class furthest above
    // the line-up, the most recently added of them.
    public static int BotToRemove(IEnumerable<HeroClass?> players, IReadOnlyList<HeroClass?> bots, int teamSize)
    {
        if (bots.Count == 0) return -1;
        var playerList = players.ToList();
        var target = LineUp(playerList, teamSize);
        var have = Count(playerList.Concat(bots));
        var present = Order.Where(c => bots.Any(b => b == c)).ToList();
        if (present.Count == 0) return bots.Count - 1;
        var cls = present.OrderByDescending(c => have[(int)c] - target[(int)c]).ThenBy(c => (int)c).First();
        for (var i = bots.Count - 1; i >= 0; i--) if (bots[i] == cls) return i;
        return bots.Count - 1;
    }

    // A hero of that class for a bot: one nobody on the team plays yet if possible, else any of the class.
    public static Key? PickHero(HeroClass cls, IReadOnlyCollection<Key> taken, Random random)
    {
        var heroes = CatalogueHelper.GetHeroes().Where(h => ClassOf(h) == cls).ToList();
        if (heroes.Count == 0) return null;
        var free = heroes.Where(h => !taken.Contains(h)).ToList();
        var pool = free.Count > 0 ? free : heroes;
        return pool[random.Next(pool.Count)];
    }
}
