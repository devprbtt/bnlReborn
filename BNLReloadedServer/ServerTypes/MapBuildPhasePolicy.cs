using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;

namespace BNLReloadedServer.ServerTypes;

// Matchmade build preparation uses the selected map's displayed cube count per side.
// Non-objective maps keep their mode timing; custom games use the host's value.
public static class MapBuildPhasePolicy
{
    public static int? Seconds(int cubesPerSide) => cubesPerSide switch { 1 => 180, 2 => 300, >= 3 => 360, _ => null };

    public static int? Seconds(MapData map, Func<Key, CardUnit?> resolveUnit) =>
        Seconds(CasualMapPool.CountCubes(map, resolveUnit));
}
