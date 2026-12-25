using System.Numerics;
using System.Text.Json;
using BNLReloadedServer.BaseTypes;

namespace BNLReloadedServer.ServerTypes;

// MapTriggerSphere carries settings through editor saves, published maps and mirrors.
// All transitions occur on the zone queue. An unused spot has no running deadline.
internal sealed class TimedPickup(Vector3 position, string kind, int amount, int seconds, int duration)
{
    internal Vector3 Position { get; } = position;
    internal string Kind { get; } = kind;
    internal int Amount { get; } = amount;
    internal int Seconds { get; } = seconds;
    internal int Duration { get; } = duration;
    internal long ReadyAt { get; private set; }

    internal static List<TimedPickup> Load(MapData map)
    {
        List<TimedPickup> result = [];
        foreach (var trigger in (map.Triggers ?? []).OfType<MapTriggerSphere>())
        {
            if (trigger.Tag is not { Length: <= 48 } tag || !tag.StartsWith("bnl:pickup:1:", StringComparison.Ordinal)) continue;
            var f = tag.Split(':');
            if (f.Length != 7 || f[3] is not ("hp" or "ammo" or "shield") ||
                !int.TryParse(f[4], out var amount) || amount < 1 || amount > (f[3] == "hp" ? 500 : 100) ||
                !int.TryParse(f[5], out var seconds) || seconds is < 1 or > 300 ||
                !int.TryParse(f[6], out var duration) || (f[3] == "shield" ? duration is < 1 or > 120 : duration != 0)) continue;
            var p = trigger.Position;
            if (!(p.X >= 0 && p.Y >= 0 && p.Z >= 0 && p.X < map.Size.x && p.Y < map.Size.y && p.Z < map.Size.z)
                || result.Any(s => Vector3.DistanceSquared(s.Position,p) < 0.99f)) continue;
            result.Add(new(p,f[3],amount,seconds,duration));
            if (result.Count == 64) break;
        }
        return result;
    }

    internal bool TryTake(Unit unit, long now)
    {
        if (now < ReadyAt || unit.IsDead || !unit.IsActive || unit.AdminSpectatorEntity || unit.PlayerId == null ||
            !(Vector3.DistanceSquared(unit.Transform.Position + Vector3.UnitY * .5f, Position) <= .95f * .95f) ||
            !unit.TryMapPickup(this,now)) return false;
        ReadyAt = now + Seconds * 1000L;
        return true;
    }
}

public partial class GameZone
{
    private List<TimedPickup> _mapPickups = [];
    private readonly HashSet<uint> _pickupShieldUnits = [];

    private string? PickupSnapshot()
    {
        if (_mapPickups.Count == 0) return null;
        return JsonSerializer.Serialize(new {
            spots = _mapPickups.Select(s => new { x=s.Position.X, y=s.Position.Y, z=s.Position.Z,
                kind=s.Kind, amount=s.Amount, seconds=s.Seconds, duration=s.Duration, ready=s.ReadyAt }),
            shields = _playerUnits.Values.Where(u => u.PickupShieldUntil > 0 && u.PlayerId.HasValue)
                .Select(u => new { player=u.PlayerId, percent=u.PickupShieldPercent, until=u.PickupShieldUntil })
        });
    }

    private void TickMapPickups()
    {
        if (_mapPickups.Count == 0 || HasEnded) return;
        long now=DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        bool changed=_pickupShieldUnits.RemoveWhere(id => !_playerUnits.TryGetValue(id,out var u) || !u.RefreshPickupShield(now)) > 0;
        if (_zoneData.Phase.PhaseType is ZonePhaseType.Assault or ZonePhaseType.Assault2 or ZonePhaseType.SuddenDeath)
        {
            foreach (var spot in _mapPickups)
            {
                if (now < spot.ReadyAt) continue;
                foreach (var player in _playerUnits.Values)
                {
                    if (!spot.TryTake(player,now)) continue;
                    if (spot.Kind == "shield") _pickupShieldUnits.Add(player.Id);
                    changed=true;
                    break;
                }
            }
        }
        if (changed) _serviceZone.SendUpdateZone(new ZoneUpdate {TimedPickupsJson=PickupSnapshot()});
    }
}
