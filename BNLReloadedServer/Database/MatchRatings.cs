using Moserware.Skills;

namespace BNLReloadedServer.Database;

/// <summary>All players have the same sensitivity. Historical deviation only feeds the confidence display.</summary>
public static class MatchRatings
{
    // Same scale as a seasonal reset. An even, full 5v5 starts at about +/-44 points.
    public const double Sensitivity = 3.0;

    public static Dictionary<Player<uint>, Rating> Update(Dictionary<Player<uint>, Rating>[] teams)
    {
        // Reuse the player objects so the existing participation weights are preserved.
        var equal = teams.Select(team => team.ToDictionary(p => p.Key,
            p => new Rating(p.Value.Mean, Sensitivity))).ToArray();
        var points = TrueSkillCalculator.CalculateNewRatings(Databases.DefaultGameInfo, equal, 1, 2);
        var confidence = TrueSkillCalculator.CalculateNewRatings(Databases.DefaultGameInfo, teams, 1, 2)
            .ToDictionary(p => p.Key.Id, p => p.Value.StandardDeviation);
        return points.ToDictionary(p => p.Key, p => new Rating(p.Value.Mean, confidence[p.Key.Id]));
    }
}
