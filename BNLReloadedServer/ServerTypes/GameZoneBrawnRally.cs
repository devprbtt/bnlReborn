using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.Octree_Extensions;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.ServerTypes;

public partial class GameZone
{
    // Brawn I (Rally Point): only while it is the selected Brawn class perk.
    // High-bit spawn IDs distinguish mobile rally points without changing the existing wire record.
    private readonly Dictionary<uint, uint> _rallyPlayers = new(); // spawn ID -> player ID
    private readonly Dictionary<uint, long> _rallyCombatUntil = new();
    private Func<long> _rallyClock = () => Environment.TickCount64;
    private long _nextRallyRefresh;
    // Last grounded eligible spot per carrier: a jump keeps offering it instead of the airborne position.
    private readonly Dictionary<uint, (Vector3 Feet, Vector3 Spawn, long At)> _rallyGrounded = new();
    private const long RallyJumpMilliseconds = 1500;
    private const float RallyJumpRise = 3.5f, RallyJumpDrop = 1f, RallyJumpReach = 4f;
    private static long RallyCombatMilliseconds => ClassPerkCatalogue.QuietMilliseconds(ClassPerkCatalogue.BrawnId);

    private bool HasBrawnRally(Unit unit) => _gameInitiator is not WaitingArenaInitiator &&
        unit.PlayerId.HasValue && unit.ActiveClassPerk == ClassPerkCatalogue.BrawnId;

    private void MarkRallyCombat(Unit unit)
    {
        if (!HasBrawnRally(unit)) return;
        _rallyCombatUntil[unit.PlayerId!.Value] = _rallyClock() + RallyCombatMilliseconds;
        _nextRallyRefresh = 0;
    }

    private void RefreshRallySpawns()
    {
        long now = _rallyClock();
        if (now < _nextRallyRefresh) return;
        _nextRallyRefresh = now + 100;
        foreach (var unit in _playerUnits.Values)
        {
            if (!HasBrawnRally(unit) || _rallyPlayers.ContainsValue(unit.PlayerId!.Value)) continue;
            _rallyPlayers.Add(NewSpawnId() | 0x80000000u, unit.PlayerId.Value);
        }
        foreach (var (spawnId, playerId) in _rallyPlayers)
        {
            var host = GetPlayerFromPlayerId(playerId);
            if (host == null || host.IsDead || !host.IsActive || host.IsDropped || !HasBrawnRally(host))
            {
                _rallyGrounded.Remove(playerId);
                if (_zoneData.SpawnPoints.TryGetValue(spawnId, out var oldPoint) && oldPoint.Team != TeamType.Neutral)
                {
                    _zoneData.RemoveSpawn(spawnId);
                    _zoneData.UpdateSpawn(spawnId, SpawnPointLockType.ServerBlocked, playerId, true, team: TeamType.Neutral);
                }
                continue;
            }

            var state = RallyState(host, null, out _);
            _zoneData.UpdateSpawn(spawnId, state, playerId, true, host.Transform.Position, host.Team);
        }
    }

    private SpawnPointLockType RallyState(Unit host, Unit? guest, out Vector3 position)
    {
        position = default;
        if (!HasBrawnRally(host) || host.IsDead || !host.IsActive || host.IsDropped ||
            host.Team == TeamType.Neutral || host.IsBuff(BuffType.Disabled) ||
            (guest != null && (guest.PlayerId == host.PlayerId || guest.Team != host.Team || AreOpponents(guest, host))) ||
            _rallyClock() < _rallyCombatUntil.GetValueOrDefault(host.PlayerId!.Value) ||
            host.CurrentChannelData != null || host.Transform.IsWallClimb ||
            host.Transform.IsDash || host.Transform.IsGroundSlam)
            return SpawnPointLockType.ServerBlocked;

        var feet = host.Transform.Position;
        // Grounded clients always report a downward stick-to-ground velocity of at least 1m/s
        // (PlayerMovementGroundMove), so only upward motion, the jump flag or a missing footing
        // count as airborne.
        if (host.Transform.IsJump || host.Transform.GetLocalVelocity().Y > .1f || !RallySupported(feet))
            return RallyAirborneState(host, feet, out position);
        _rallyGrounded.Remove(host.PlayerId.Value);
        var state = RallySearch(feet, out position);
        if (state == SpawnPointLockType.Free) _rallyGrounded[host.PlayerId.Value] = (feet, position, _rallyClock());
        return state;
    }

    // Eight nearby spots, standing clearance for the arriving hero, and a clear path from the
    // given feet prevent spawning through a wall, on a ledge, or inside a player.
    private SpawnPointLockType RallySearch(Vector3 feet, out Vector3 position)
    {
        position = default;
        bool playerBlocked = false;
        foreach (var direction in RallyDirections)
        {
            var offset = Vector3.Normalize(direction) * ClassPerkCatalogue.Balance(ClassPerkCatalogue.BrawnId).SpawnDistance;
            var candidate = feet + offset;
            var spot = RallySpotState(feet, candidate);
            if (spot != SpawnPointLockType.Free) { playerBlocked |= spot == SpawnPointLockType.PlayerBlocked; continue; }
            position = candidate;
            return SpawnPointLockType.Free;
        }
        return playerBlocked ? SpawnPointLockType.PlayerBlocked : SpawnPointLockType.WorldBlocked;
    }

    private static readonly Vector3[] RallyDirections = { Vector3.UnitX, -Vector3.UnitX, Vector3.UnitZ, -Vector3.UnitZ,
        new(1, 0, 1), new(-1, 0, 1), new(1, 0, -1), new(-1, 0, -1) };

    // How far below a jumping carrier the ground may be for teammates to spawn under them.
    private const float RallyAirDrop = 3.5f;

    // Jumping, hopping or stepping off a ledge: teammates spawn on the ground under the carrier
    // when it is at most RallyAirDrop blocks down with a clear column up to the carrier.
    // Otherwise (over a gap) a short hop still offers the spot found before take-off.
    private SpawnPointLockType RallyAirborneState(Unit host, Vector3 feet, out Vector3 position)
    {
        position = default;
        if (!RallyGroundBelow(feet, out var ground)) return RallyJumpState(host, feet, out position);
        var state = RallySearch(ground, out position);
        if (state == SpawnPointLockType.Free) return state;
        if (RallyJumpState(host, feet, out var takeOff) != SpawnPointLockType.Free) return state;
        position = takeOff;
        return SpawnPointLockType.Free;
    }

    private bool RallyGroundBelow(Vector3 feet, out Vector3 ground)
    {
        ground = default;
        if (!float.IsFinite(feet.X) || !float.IsFinite(feet.Y) || !float.IsFinite(feet.Z)) return false;
        for (int y = (int)MathF.Floor(feet.Y + .15f); y >= feet.Y - RallyAirDrop - .001f; y--)
        {
            // Runtime controllers stand about 0.08 above the block top, like a grounded carrier.
            var candidate = new Vector3(feet.X, y + .08f, feet.Z);
            if (!RallySupported(candidate)) continue;
            // Standing room on that ground and nothing solid between it and the carrier.
            if (!RallyWorldClear(candidate)) return false;
            for (float h = candidate.Y + 1f; h <= feet.Y; h += 1f)
                if (!RallyWorldClear(new Vector3(feet.X, h, feet.Z))) return false;
            ground = candidate;
            return true;
        }
        return false;
    }

    // A short hop over a gap keeps the spot found just before take-off; long or high flight,
    // falls and carriers that travel away from it stay blocked. The spot itself is checked again.
    private SpawnPointLockType RallyJumpState(Unit host, Vector3 feet, out Vector3 position)
    {
        position = default;
        if (!_rallyGrounded.TryGetValue(host.PlayerId!.Value, out var ground) ||
            _rallyClock() - ground.At > RallyJumpMilliseconds ||
            feet.Y - ground.Feet.Y > RallyJumpRise || ground.Feet.Y - feet.Y > RallyJumpDrop ||
            Vector2.Distance(new Vector2(feet.X, feet.Z), new Vector2(ground.Spawn.X, ground.Spawn.Z)) > RallyJumpReach)
            return SpawnPointLockType.ServerBlocked;
        var spot = RallySpotState(ground.Feet, ground.Spawn);
        if (spot == SpawnPointLockType.Free) position = ground.Spawn;
        return spot;
    }

    private SpawnPointLockType RallySpotState(Vector3 feet, Vector3 candidate)
    {
        if (!RallySupported(candidate)) return SpawnPointLockType.WorldBlocked;
        for (int step = 1; step <= 4; step++)
            if (!RallyWorldClear(feet + (candidate - feet) * (step / 4f))) return SpawnPointLockType.WorldBlocked;
        var box = new BoundingBoxEx(candidate + new Vector3(0, .95f, 0), new Vector3(.9f, 1.88f, .9f));
        var occupants = _unitOctree.GetColliding(box).Where(u => !u.IsDead && u.IsActive).ToArray();
        if (occupants.Length == 0) return SpawnPointLockType.Free;
        return occupants.Any(u => u.PlayerId.HasValue) ? SpawnPointLockType.PlayerBlocked : SpawnPointLockType.WorldBlocked;
    }

    private bool RallySupported(Vector3 feet)
    {
        if (!float.IsFinite(feet.X) || !float.IsFinite(feet.Y) || !float.IsFinite(feet.Z) ||
            MathF.Abs(feet.Y - MathF.Round(feet.Y)) > .15f) return false;
        foreach (float x in new[] { -.4f, .4f }) foreach (float z in new[] { -.4f, .4f })
        {
            var cell = new Vector3s(MathF.Floor(feet.X + x), MathF.Floor(feet.Y - .16f), MathF.Floor(feet.Z + z));
            if (!MapBinary.ContainsBlock(cell) || MapBinary[cell].Card.Passable != BlockPassableType.None ||
                !MapBinary[cell].Card.Solid || MapBinary[cell].IsPassable) return false;
        }
        return true;
    }

    private bool RallyWorldClear(Vector3 feet)
    {
        for (int x = (int)MathF.Floor(feet.X - .44f); x <= (int)MathF.Floor(feet.X + .44f); x++)
        for (int y = (int)MathF.Floor(feet.Y + .02f); y <= (int)MathF.Floor(feet.Y + 1.9f); y++)
        for (int z = (int)MathF.Floor(feet.Z - .44f); z <= (int)MathF.Floor(feet.Z + .44f); z++)
        {
            var cell = new Vector3s(x, y, z);
            if (!MapBinary.ContainsBlock(cell) || MapBinary[cell].Card.Passable != BlockPassableType.Any) return false;
        }
        return true;
    }

    private bool TryRallyRespawn(Unit guest, uint spawnId)
    {
        if (!_rallyPlayers.TryGetValue(spawnId, out var playerId)) return false;
        var host = GetPlayerFromPlayerId(playerId);
        if (host == null || RallyState(host, guest, out var position) != SpawnPointLockType.Free) return false;
        if (!guest.Respawn(position, Quaternion.Identity, host.Transform.Rotation)) return false;
        _zoneData.UpdateSpawnTime(guest.PlayerId!.Value, null);
        ScoreDeviceUse(host, guest, "Ally spawned");
        // Respawn inserts its body into the octree synchronously. The next guest is checked again.
        _nextRallyRefresh = 0;
        return true;
    }
}
