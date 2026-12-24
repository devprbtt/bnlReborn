using System.Numerics;
using System.Runtime.CompilerServices;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;

namespace BNLReloadedServer.ServerTypes;

public partial class GameZone
{
    private const long LaunchCreditMs = 3000;
    private sealed record LaunchCredit(uint Player, Vector3 Start, long Time, uint? Pull);
    private readonly ConditionalWeakTable<Unit, LaunchCredit> _launches = new();

    private void RecordLaunch(Unit target, uint? owner, uint? pull, long time)
    {
        if (!target.PlayerId.HasValue) return;
        _launches.Remove(target);
        if (owner is not uint id || id == target.PlayerId || target.IsDead ||
            GetPlayerFromPlayerId(id) is not { } attacker || !AreOpponents(target, attacker)) return;
        _launches.Add(target, new LaunchCredit(id, target.Transform.Position, time, pull));
    }

    private void RecordPull(Unit target, ManeuverPull pull)
    {
        long now = Environment.TickCount64;
        if (!pull.Enabled)
        {
            if (_launches.TryGetValue(target, out var last) && last.Pull.HasValue)
                _launches.AddOrUpdate(target, last with { Time = now, Pull = null });
            return;
        }
        if (pull.Force > 0 && pull.OriginUnitId is uint id)
            RecordLaunch(target, _units.GetValueOrDefault(id)?.CombatOwnerPlayerId, id, now);
    }

    // Attribute only the death. Preserve the environmental cause and never
    // turn nonlethal fall damage into weapon damage, lifesteal or a hit.
    private ImpactData ResolveLaunchKill(Unit target, ImpactData impact, long time)
    {
        if (!_launches.TryGetValue(target, out var last)) return impact;
        _launches.Remove(target);
        if (impact.CasterPlayerId.HasValue || impact.CasterUnitId.HasValue ||
            (impact.SourceKey != CatalogueHelper.FallSource && impact.SourceKey != CatalogueHelper.LavaSource) ||
            (time - last.Time > LaunchCreditMs && !(last.Pull is uint pull &&
                _units.TryGetValue(pull, out var origin) && origin.IsActive && !origin.IsDead)) ||
            Vector3.DistanceSquared(target.Transform.Position, last.Start) < .01f ||
            GetPlayerFromPlayerId(last.Player) is not { } attacker || !AreOpponents(target, attacker)) return impact;
        var credited = impact.Clone();
        credited.CasterPlayerId = last.Player;
        credited.CasterUnitId = attacker.Id;
        credited.ShotPos = last.Start;
        return credited;
    }
}
