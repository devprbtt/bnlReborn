using BNLReloadedServer.ServerTypes;

namespace BNLReloadedServer.BaseTypes;

public partial class Unit
{
    internal long PickupShieldUntil { get; private set; }
    internal int PickupShieldPercent { get; private set; }

    internal bool RefreshPickupShield(long now)
    {
        if (!IsDead && IsActive && PickupShieldUntil > now) return true;
        PickupShieldUntil=0;
        PickupShieldPercent=0;
        return false;
    }

    private float ApplyPickupShield(float damage)
    {
        if (PickupShieldUntil==0 || !RefreshPickupShield(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())) return damage;
        return damage * ((100-PickupShieldPercent)/100f);
    }

    internal bool TryMapPickup(TimedPickup spot,long now)
    {
        switch (spot.Kind)
        {
            case "hp": return AddHealth(spot.Amount)>0;
            case "ammo":
                var update=new UnitUpdate();
                if (AddAmmoPercent(spot.Amount/100f,update,useCurrentCapacity:true)<=0) return false;
                UpdateData(update);
                return true;
            case "shield":
                if (RefreshPickupShield(now)) return false;
                PickupShieldPercent=spot.Amount;
                PickupShieldUntil=now+spot.Duration*1000L;
                return true;
            default: return false;
        }
    }
}
