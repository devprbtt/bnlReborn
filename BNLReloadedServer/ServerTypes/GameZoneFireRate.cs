using BNLReloadedServer.BaseTypes;

namespace BNLReloadedServer.ServerTypes;

public partial class GameZone
{
    // Rate modifiers change attacks per second. Keep finite limits even for draft cards.
    internal static float WeaponRate(float modifier) =>
        float.IsFinite(modifier) ? Math.Clamp(1f + modifier, .1f, 5f) : 1f;

    private static ulong ChannelFireRateTicks(Unit player, ToolChannel channel) =>
        GetChannelIntervalTicks(channel.Interval / WeaponRate(player.GetBuff(BuffType.WeaponFireRate)), SecondsPerTick);

    internal static float WeaponCastInterval(Tool tool, float chargeSeconds)
    {
        static float Total(ToolTiming? t) => (t?.PreAttackTime ?? 0f) + (t?.AttackTime ?? 0f);
        return tool switch
        {
            ToolShot shot => Total(shot.Timing),
            ToolMelee melee => Total(melee.Timing),
            ToolThrow thrown => Total(thrown.Timing),
            ToolSpinup spin => spin.Timing?.AttackTime ?? 0f,
            ToolBurst burst => Math.Max(Total(burst.Timing),
                (burst.Timing?.PreAttackTime ?? 0f) + burst.BurstShotDelay * (burst.Bullet?.Count ?? 0)),
            ToolCharge charge => (chargeSeconds >= charge.MaxChargeTime
                ? charge.MaxOptions : charge.MinOptions)?.AttackTime ?? 0f,
            _ => 0f
        };
    }

    private static bool AcceptRateModifiedCast(Unit player, byte index, Tool tool)
    {
        var gear = player.CurrentGear;
        if (gear == null) return true;
        var modifier = player.GetBuff(BuffType.WeaponFireRate);
        var now = Environment.TickCount64;
        // The window absorbs ordinary arrival jitter without allowing repeated early casts.
        const int arrivalWindow = 35;
        if (now + arrivalWindow < gear.RateModifiedCastReadyAt) return false;
        if (modifier == 0f)
        {
            gear.RateModifiedCastReadyAt = 0;
            gear.RateModifiedBurstTool = null;
            gear.RateModifiedBurstShots = 0;
            return true;
        }

        var rate = WeaponRate(modifier);
        var interval = WeaponCastInterval(tool, player.StartChargeTime.HasValue ? player.LengthOfCharge : player.LastCompletedChargeLength);
        if (tool is ToolBurst { Bullet.Count: > 1 } burst)
        {
            // Each bullet in a burst arrives as its own cast. Enforce the inner delay,
            // then the rest of the full cycle after the last bullet.
            if (gear.RateModifiedBurstTool != index || now - gear.RateModifiedCastReadyAt > 1000 * interval / rate)
                gear.RateModifiedBurstShots = 0;
            gear.RateModifiedBurstTool = index;
            gear.RateModifiedBurstShots++;
            var delay = Math.Max(0f, burst.BurstShotDelay);
            if (gear.RateModifiedBurstShots >= burst.Bullet.Count)
            {
                interval = Math.Max(delay, interval - delay * (burst.Bullet.Count - 1));
                gear.RateModifiedBurstShots = 0;
            }
            else interval = delay;
        }
        else
        {
            gear.RateModifiedBurstTool = null;
            gear.RateModifiedBurstShots = 0;
        }

        if (float.IsFinite(interval) && interval > 0f)
            gear.RateModifiedCastReadyAt = Math.Max(now, gear.RateModifiedCastReadyAt) +
                Math.Max(1, (long)(1000f * interval / rate));
        return true;
    }
}
