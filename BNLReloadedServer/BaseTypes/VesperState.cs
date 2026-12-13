using System.Numerics;
using BNLReloadedServer.ProtocolHelpers;
using BNLReloadedServer.ServerTypes;
using Octree;

namespace BNLReloadedServer.BaseTypes;

public partial class Unit
{
    internal VesperState? Vesper;

    internal bool ReceiveReversal(Unit caster, float amount, Vector3 origin, Vector3 point)
    {
        var impact = caster.CreateImpactData(point, origin, sourceKey: VesperState.Guard, casterPlayerId: caster.PlayerId);
        var damage = new DamageData(0, 0, amount, 0, 0, 0, 0, 0, false, false, false, false);
        var previous = _health + _shield + _forcefield;
        TakeDamage(damage, impact, false, caster, caster.Team);
        return _health + _shield + _forcefield < previous;
    }
}

// The client addresses ammo by gear. Publish both views together from one per-life counter.
internal sealed class VesperState(Unit owner)
{
    internal static readonly Key Hero = new("unit_hero_vesper");
    internal static readonly Key Guard = new("gear_vesper_guard");
    private static readonly Key Revolver = new("gear_vesper_revolver");
    private static readonly Key Protection = new("effect_vesper_guard");
    private const int Capacity = 3;
    private int remaining = Capacity;
    private long refillAt, releaseAt, readyAt;
    private float absorbed;

    internal static bool IsDashAmmo(Key gear, int index) =>
        gear == Revolver && index == 1 || gear == Guard && index == 0;

    internal bool Spend(long now)
    {
        if (remaining == 0) return false;
        remaining--;
        refillAt = now + 10000;
        Publish();
        return true;
    }

    private void Publish()
    {
        owner.UpdateData(new UnitUpdate { Ammo = new()
        {
            [Revolver] = [new Ammo { Index = 1, Pool = remaining }],
            [Guard] = [new Ammo { Index = 0, Pool = remaining }]
        } }, null, true);
    }

    private void Refill()
    {
        refillAt = 0;
        if (remaining == Capacity) return;
        remaining = Capacity;
        Publish();
    }

    internal bool Begin(long now)
    {
        if (releaseAt != 0 || now < readyAt || owner.IsDead) return false;
        owner.AddEffects([new ConstEffectInfo(Protection)], owner.Team, owner.GetSelfSource(), true);
        if (!owner.ActiveEffects.Any(e => e.Key == Protection)) return false;
        releaseAt = now + 1500;
        readyAt = now + 2000;
        absorbed = 0;
        return true;
    }

    internal void Absorb(float amount, TeamType? team, long now)
    {
        if (releaseAt > now && team.HasValue && team != owner.Team && amount > 0 && float.IsFinite(amount))
            absorbed += amount;
    }

    internal void Tick(long now, IEnumerable<Unit> players, MapBinary map)
    {
        if (owner.IsDead) return;
        if (refillAt != 0 && now >= refillAt) Refill();
        if (releaseAt == 0 || now < releaseAt) return;
        releaseAt = 0;
        if (absorbed <= 0) return;

        // Resolve only the first enemy intersected by the view ray at release.
        var origin = owner.Transform.Position + Vector3.UnitY * (owner.Transform.IsCrouch ? .65f : 1.6f);
        var direction = Vector3.Transform(Vector3.UnitZ, owner.Transform.GetRotation());
        var ray = new Ray(origin, direction);
        Unit? target = null;
        float distance = 40;
        foreach (var candidate in players)
        {
            if (candidate.IsDead || candidate.Team == owner.Team || candidate.PlayerId == null) continue;
            var box = new BoundingBox(candidate.GetMidpoint(), new Vector3(1, candidate.Transform.IsCrouch ? 1 : 2, 1));
            if (!box.IntersectRay(ray, out float t) || t < 0 || t > distance) continue;
            target = candidate;
            distance = t;
        }
        if (target == null) return;
        var hit = origin + direction * distance;
        if (map.ReversalClear(origin, hit) && target.ReceiveReversal(owner, absorbed, origin, hit))
            Refill();
    }
}
