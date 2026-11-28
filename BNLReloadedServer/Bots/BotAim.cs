using System.Numerics;
using BNLReloadedServer.BaseTypes;

namespace BNLReloadedServer.Bots;

// How a server bot's shots leave the gun, split the way a player's are:
//  1. aim error: where the crosshair is relative to the target. A drifting 2D angular offset (an
//     Ornstein-Uhlenbeck process: it wanders around the target with a stationary spread of Sigma degrees per axis and
//     a correlation time of Drift seconds), which starts wide when a target is acquired (the flick) and settles;
//  2. weapon spread: the client's own cone of fire, bloom and multi-bullet scatter (BloomLogic / RayScatter),
//     applied on top exactly as the client applies it.
// Sigma falls with distance (players track close strafing targets worst) and was fitted to recorded human matches
// with the definition in tests/BNLReloadedServer.ReplayAccuracy; ServerBotFixture holds the bot to those numbers.
// Two more human traits matter for the fit. A player aims at where the target appears on their screen, which trails
// the server by reaction plus interpolation (Lag seconds): at 5 m a sprinting strafer moves ~1 m in that time, which
// is most of a player's close-range misses. At range players let the bloom settle before firing again (they fire only
// while the cone is within Discipline times the target's angular width, or at its resting angle).
public sealed record AimProfile(float Base, float Close, float SelfMoving, float TargetMoving, float Drift, float Flick, float Lead,
    float Lag, float Discipline)
{
    // Fitted 2026-11-28 to 32 recorded public matches (6,540 aimed M60 casts); see ServerBotFixture.
    public static AimProfile Human { get; set; } = new(Base: 1.0f, Close: 4f, SelfMoving: 0.25f, TargetMoving: 0.25f,
        Drift: 0.35f, Flick: 3f, Lead: 0.6f, Lag: 0.28f, Discipline: 1.5f);

    // Where the bot aims: the target as a player would see it (Lag behind), led by Lead of the flight time.
    public Vector3 AimPoint(Vector3 point, Vector3 velocity, float flightSeconds) => point + velocity * (flightSeconds * Lead - Lag);

    public float Sigma(float distance, bool selfMoving, bool targetMoving) =>
        Base + Close / MathF.Max(distance, 2f) + (selfMoving ? SelfMoving : 0f) + (targetMoving ? TargetMoving : 0f);
}

public sealed class BotAimTracker
{
    private Vector2 _offset;   // degrees: x = yaw, y = pitch
    private object? _target;

    public Vector2 Offset => _offset;

    public static float Gaussian(Random random)
    {
        double u1 = 1.0 - random.NextDouble(), u2 = random.NextDouble();
        return (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * Math.Cos(2 * Math.PI * u2));
    }

    // Returns true when the target is new (the offset restarts as a flick).
    public bool Update(Random random, AimProfile profile, object target, float sigma, float dt)
    {
        if (!ReferenceEquals(target, _target))
        {
            _target = target;
            _offset = new Vector2(Gaussian(random), Gaussian(random)) * sigma * profile.Flick;
            return true;
        }
        var k = MathF.Min(1f, dt / profile.Drift);
        var noise = sigma * MathF.Sqrt(2f * k - k * k);   // keeps the stationary spread at sigma for any dt
        _offset = _offset * (1f - k) + new Vector2(Gaussian(random), Gaussian(random)) * noise;
        return false;
    }

    public void Clear() => _target = null;
}

// The client's BloomLogic: the cone widens by the tool's bloom per shot up to MaxBloom, shrinks at ResetSpeed after
// ResetDelay, and the live angle eases towards the target angle at ResetSpeed.
public sealed class BotBloom
{
    private float _bloom, _lastShot = -10f;
    public float Angle { get; private set; }

    public void Update(ConeOfFire? cone, float clock, float dt, bool moving, bool jumping)
    {
        if (cone == null) { _bloom = 0f; Angle = 0f; return; }
        if (_bloom > 0f && clock - _lastShot >= cone.ResetDelay) _bloom = MathF.Max(_bloom - cone.ResetSpeed * dt, 0f);
        var target = cone.Angle + _bloom + (jumping ? cone.JumpMod : moving ? cone.MoveMod : 0f);
        var step = cone.ResetSpeed * dt;
        Angle = MathF.Abs(target - Angle) <= step ? target : Angle + MathF.Sign(target - Angle) * step;
    }

    public void OnShot(ConeOfFire? cone, float bloom, float clock)
    {
        if (cone == null) return;
        _bloom = MathF.Min(_bloom + bloom, cone.MaxBloom);
        _lastShot = clock;
    }
}

public static class BotAim
{
    // RayScatter.Apply: tilt by a uniform angle in [0, angle/2], then spin by a uniform angle around the ray.
    public static Vector3 Scatter(Random random, Vector3 dir, float angle)
    {
        if (angle <= 0f) return dir;
        var axis = -Vector3.Cross(dir, Vector3.UnitY);
        axis = axis.Length() < 0.01f ? Vector3.UnitX : Vector3.Normalize(axis);
        var tilt = (float)random.NextDouble() * angle / 2f * MathF.PI / 180f;
        var spin = (float)random.NextDouble() * 2f * MathF.PI;
        var tilted = Vector3.Transform(dir, Quaternion.CreateFromAxisAngle(axis, tilt));
        return Vector3.Normalize(Vector3.Transform(tilted, Quaternion.CreateFromAxisAngle(dir, spin)));
    }

    // Rotate an aim direction by a yaw/pitch offset in degrees.
    public static Vector3 Offset(Vector3 dir, Vector2 degrees)
    {
        var side = Vector3.Cross(dir, MathF.Abs(dir.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX);
        side = Vector3.Normalize(side);
        var up = Vector3.Normalize(Vector3.Cross(side, dir));
        var rad = degrees * (MathF.PI / 180f);
        return Vector3.Normalize(dir + side * MathF.Tan(rad.X) + up * MathF.Tan(rad.Y));
    }

    // Shot directions for one cast, as the client builds them (ShotHelper.ProjectileShot): with a fixed multi-bullet
    // angle, one cone-scattered ray is shared and every bullet scatters around it; otherwise each bullet scatters
    // in the cone on its own.
    public static List<Vector3> Shots(Random random, Vector3 aimed, float coneAngle, MultipleBullets? bullets)
    {
        var count = Math.Max(1, bullets?.Count ?? 1);
        var result = new List<Vector3>(count);
        var shared = Scatter(random, aimed, coneAngle);
        for (var i = 0; i < count; i++)
            result.Add(bullets?.Angle is { } spread ? Scatter(random, shared, spread) : Scatter(random, aimed, coneAngle));
        return result;
    }

    // One cast: null while the bot holds fire for the bloom to settle; else the shot directions. The bloom is
    // advanced by the shot. Used by ServerBot and by the fixture's aim simulation, so both fire the same way.
    public static List<Vector3>? Fire(Random random, AimProfile profile, Vector3 baseDir, BotAimTracker tracker, BotBloom bloom,
        ConeOfFire? cone, float bloomPerShot, MultipleBullets? bullets, float distance, float clock, bool melee = false)
    {
        if (cone != null && !melee)
        {
            var targetWidth = 2f * MathF.Atan(0.5f / MathF.Max(distance, 0.5f)) * 180f / MathF.PI;
            if (bloom.Angle > MathF.Max(cone.Angle + 0.05f, targetWidth * profile.Discipline)) return null;
        }
        var aimed = Offset(baseDir, tracker.Offset);
        if (melee) return [aimed];
        var shots = Shots(random, aimed, bloom.Angle, bullets);
        bloom.OnShot(cone, bloomPerShot, clock);
        return shots;
    }

    // Segment a->b against an axis-aligned box (centre, half extents); the entry point when it hits.
    public static bool SegmentHitsBox(Vector3 a, Vector3 b, Vector3 centre, Vector3 half, out Vector3 point)
    {
        point = default;
        var d = b - a;
        float tMin = 0f, tMax = 1f;
        for (var axis = 0; axis < 3; axis++)
        {
            var o = axis == 0 ? a.X - centre.X : axis == 1 ? a.Y - centre.Y : a.Z - centre.Z;
            var dd = axis == 0 ? d.X : axis == 1 ? d.Y : d.Z;
            var h = axis == 0 ? half.X : axis == 1 ? half.Y : half.Z;
            if (MathF.Abs(dd) < 1e-6f) { if (MathF.Abs(o) > h) return false; continue; }
            var t1 = (-h - o) / dd; var t2 = (h - o) / dd;
            if (t1 > t2) (t1, t2) = (t2, t1);
            tMin = Math.Max(tMin, t1); tMax = Math.Min(tMax, t2);
            if (tMin > tMax) return false;
        }
        point = a + d * tMin;
        return true;
    }
}
