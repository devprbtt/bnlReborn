using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.ServerTypes;

public sealed class DebugDummyMotion
{
    private const float Gravity = 10f;
    private const float ContactSkin = 0.002f;
    private const float MaxMoveStep = 0.2f;
    private Vector3 _velocity;
    private Vector3s? _activePad;
    private float? _fallPeak;
    private ManeuverSlip? _slip;
    private float _slipStartYaw;
    private float _slipElapsed;

    public Vector3 Velocity => _velocity;
    // Something other than the hero's own input is moving it: a launch, a slide, a pull.
    // Once launched it stays in charge until the hero is back on the ground: at the top of a vertical bounce the
    // velocity is momentarily zero, and handing back there left a server bot hovering in the air.
    public bool Active => _airborne || _velocity.LengthSquared() > 0.0025f || Pull != null || _slip != null;
    private bool _airborne;
    private bool _padLaunch;   // in the air from a bounce pad: a bot steers until it lands

    public void Stop()
    {
        _velocity = Vector3.Zero;
        _slip = null;
        _fallPeak = null;
        _airborne = false;
        _padLaunch = false;
    }

    // A bounce pad under or around the feet launches the hero once per pad entered; returns the pad's centre.
    // carry: the hero's own running velocity, kept through the launch as a player's is (a bounce from a standstill
    // with no momentum lands back on the same pad and bounces forever).
    public Vector3? TouchPad(MapBinary map, Vector3 position, Vector3 carry)
    {
        Vector3? pad = null;
        var before = _velocity;
        if (!Active) _velocity = carry with { Y = 0 };
        TryBounce(map, position, ref pad);
        if (pad == null) _velocity = before;
        return pad;
    }
    public ManeuverPull? Pull { get; set; }
    public float LandingHeight { get; private set; }
    public float? SlipYaw { get; private set; }

    public void ApplySlip(MapBinary map, Unit unit, ManeuverSlip slip)
    {
        if (slip.Time <= 0 || _velocity.Y > 0 || !IsGrounded(map, unit.Team, unit.Transform.Position)) return;
        _slip = slip;
        _slipStartYaw = ZoneTransformHelper.UnpackFromShort(unit.Transform.Rotation.y);
        _slipElapsed = 0;
    }

    public void ApplyKnockback(MapBinary map, Unit unit, ManeuverKnockback knockback)
    {
        var position = unit.Transform.Position;
        var offset = position + Vector3.UnitY - knockback.Origin;
        var direction = offset == Vector3.Zero ? Vector3.UnitY : Vector3.Normalize(offset);
        if (direction.Y < 0.707f)
        {
            var horizontal = direction with { Y = 0 };
            direction = horizontal == Vector3.Zero
                ? Vector3.UnitY
                : Vector3.Normalize(horizontal) * 0.707f + Vector3.UnitY * 0.707f;
        }
        var grounded = _velocity.Y <= 0 && IsGrounded(map, unit.Team, position);
        var launch = direction * (grounded ? knockback.Force : knockback.MidairForce);
        var horizontalLaunch = launch with { Y = 0 };
        var launchSpeed = horizontalLaunch.Length();
        if (launchSpeed > 0)
        {
            var horizontalDirection = horizontalLaunch / launchSpeed;
            var incomingSpeed = Vector3.Dot(_velocity, horizontalDirection);
            _velocity += horizontalDirection * Math.Max(0, launchSpeed - incomingSpeed);
        }

        if (launch.Y > 0) _velocity.Y = Math.Max(_velocity.Y, launch.Y);
        else if (launch.Y < 0) _velocity.Y = Math.Min(_velocity.Y, launch.Y);
    }

    // airWish: the direction a server bot holds while a bounce pad has it in the air (null: no input, as the dummy).
    public Vector3 Step(MapBinary map, TeamType team, Vector3 position, float dt, float airResistance,
        float friction, Vector3? pullOrigin, out bool grounded, out Vector3? bouncedPad,
        Vector3? airWish = null, float forwardAcceleration = 0f, float jumpSpeed = 0f)
    {
        bouncedPad = null;
        LandingHeight = 0;
        SlipYaw = null;
        grounded = _velocity.Y <= 0 && IsGrounded(map, team, position);
        TryBounce(map, position, ref bouncedPad);
        _fallPeak = Math.Max(_fallPeak ?? position.Y, position.Y);
        _velocity.Y = grounded && _velocity.Y <= 0 ? 0 : _velocity.Y - Gravity * dt;

        var horizontal = new Vector2(_velocity.X, _velocity.Z);
        var speed = horizontal.Length();
        if (_slip is { } slip && grounded && !bouncedPad.HasValue)
        {
            var yawChange = MathF.IEEERemainder(slip.DirectionAngle, 360);
            var yaw = float.DegreesToRadians(_slipStartYaw + yawChange);
            var activeTime = Math.Min(dt, slip.Time - _slipElapsed);
            var slipSpeed = slip.Distance / slip.Time * activeTime / dt;
            _velocity.X = MathF.Sin(yaw) * slipSpeed;
            _velocity.Z = MathF.Cos(yaw) * slipSpeed;
            _slipElapsed += dt;
            var turn = slip.RotationTime <= 0 ? 1 : Math.Min(1, _slipElapsed / slip.RotationTime);
            SlipYaw = MathF.IEEERemainder(_slipStartYaw + yawChange * turn, 360);
        }
        else if (_padLaunch && (!grounded || bouncedPad.HasValue) && airWish is { } wish && new Vector2(wish.X, wish.Z).LengthSquared() > 0.0001f)
        {
            // PlayerMovementJump with a direction held: accelerate along it (up to the current speed or the hero's jump
            // speed), while air resistance takes the velocity toward its projection on that direction. With no input
            // the projection is zero and a hero dropped back on the pad it came from, bouncing there for ever.
            var dir = Vector2.Normalize(new Vector2(wish.X, wish.Z));
            var limit = Math.Max(speed, jumpSpeed);
            var next = horizontal + dir * forwardAcceleration * dt;
            if (next.Length() > limit) next = Vector2.Normalize(next) * limit;
            var toward = dir * Vector2.Dot(next, dir) - next;
            var change = airResistance * dt;
            next = toward.Length() <= change ? next + toward : next + Vector2.Normalize(toward) * change;
            _velocity.X = next.X;
            _velocity.Z = next.Y;
        }
        else if (speed > 0)
        {
            horizontal *= Math.Max(0, 1 - (grounded && !bouncedPad.HasValue ? friction : airResistance) * dt / speed);
            _velocity.X = horizontal.X;
            _velocity.Z = horizontal.Y;
        }

        var pull = Vector3.Zero;
        if (pullOrigin.HasValue && Pull?.Force is > 0 and var pullForce)
        {
            var offset = pullOrigin.Value - position;
            var distance = offset.Length();
            if (distance > 0.6f) pull = offset * Math.Min(1 / dt, pullForce / distance);
        }

        // Sweep the standing hull a fraction of a block at a time. Resolve axes
        // independently so touching a wall does not stop a fall or a slide.
        var steps = Math.Max(1, (int)Math.Ceiling((_velocity + pull).Length() * dt / MaxMoveStep));
        var stepTime = dt / steps;
        for (var i = 0; i < steps; i++)
        {
            var delta = (_velocity + pull) * stepTime;
            if (!SlideAxis(map, team, ref position, Vector3.UnitY * delta.Y)) _velocity.Y = 0;
            if (!SlideAxis(map, team, ref position, Vector3.UnitX * delta.X)) _velocity.X = 0;
            if (!SlideAxis(map, team, ref position, Vector3.UnitZ * delta.Z)) _velocity.Z = 0;
            TryBounce(map, position, ref bouncedPad);
        }

        grounded = _velocity.Y <= 0 && IsGrounded(map, team, position);
        _airborne = !grounded && (_airborne || _velocity.LengthSquared() > 0.0025f || bouncedPad.HasValue);
        if (_slip is { } activeSlip && (!grounded || bouncedPad.HasValue || _slipElapsed >= activeSlip.Time))
        {
            _slip = null;
            if (!bouncedPad.HasValue)
            {
                _velocity.X *= 0.3f;
                _velocity.Z *= 0.3f;
            }
        }
        if (grounded && !bouncedPad.HasValue) _padLaunch = false;
        if (grounded)
        {
            // MovementController.OnLand sends no fall hit while swimming.
            LandingHeight = map.WaterPlane.HasValue && new Bots.BotGrid(map, team).Swimming(position) ? 0 : Math.Max(0, _fallPeak.Value - position.Y);
            _fallPeak = position.Y;
        }
        return position;
    }

    private static bool IsGrounded(MapBinary map, TeamType team, Vector3 position) =>
        !Fits(map, team, position - Vector3.UnitY * (ContactSkin * 4));

    private static bool SlideAxis(MapBinary map, TeamType team, ref Vector3 position, Vector3 delta)
    {
        if (delta == Vector3.Zero) return true;
        if (Fits(map, team, position + delta))
        {
            position += delta;
            return true;
        }

        var low = 0f;
        var high = 1f;
        for (var i = 0; i < 8; i++)
        {
            var mid = (low + high) * 0.5f;
            if (Fits(map, team, position + delta * mid)) low = mid;
            else high = mid;
        }
        position += delta * low;
        return false;
    }

    internal static bool Fits(MapBinary map, TeamType team, Vector3 feet)
    {
        var width = TeleportPlacement.PlayerHalfWidth - ContactSkin;
        var min = (Vector3s)(feet + new Vector3(-width, ContactSkin, -width));
        var max = (Vector3s)(feet + new Vector3(width, TeleportPlacement.PlayerHalfHeight * 2 - ContactSkin, width));
        // The water's 1-block slab (MapPlane movement bound) under its floor.
        if (map.WaterFloor is { } water && feet.Y + ContactSkin < water && feet.Y + TeleportPlacement.PlayerHalfHeight * 2 - ContactSkin > water - 1) return false;
        for (var x = min.x; x <= max.x; x++)
        for (var y = min.y; y <= max.y; y++)
        for (var z = min.z; z <= max.z; z++)
        {
            var cell = new Vector3s(x, y, z);
            if (!map.ContainsBlock(cell)) continue;
            var block = map[cell];
            if (block.Card.Passable == BlockPassableType.Any ||
                block.Card.Passable == BlockPassableType.Ally && block.Team == team ||
                block.Card.Passable == BlockPassableType.Enemy && block.Team != team) continue;
            return false;
        }
        return true;
    }

    private void TryBounce(MapBinary map, Vector3 position, ref Vector3? bouncedPad)
    {
        for (var y = -ContactSkin * 4; y <= 1; y += 1)
        {
            var cell = (Vector3s)(position + Vector3.UnitY * y);
            if (!map.ContainsBlock(cell)) continue;
            var block = map[cell];
            if (block.Card.Special is not BlockSpecialBounce pad) continue;
            if (_activePad != cell)
            {
                _activePad = cell;
                var normal = block.Card.Visual?.FaceAlign == true ? ((BlockFace)(block.VData & 7)) switch
                {
                    BlockFace.Top => -Vector3.UnitY,
                    BlockFace.Right => -Vector3.UnitX,
                    BlockFace.Left => Vector3.UnitX,
                    BlockFace.Forward => -Vector3.UnitZ,
                    BlockFace.Back => Vector3.UnitZ,
                    _ => Vector3.UnitY
                } : Vector3.UnitY;
                var force = normal * pad.BounceForce + Vector3.UnitY * 0.5f;
                var axis = Vector3.Normalize(force);
                _velocity += force - axis * Vector3.Dot(_velocity, axis);
                _fallPeak = position.Y;
                _padLaunch = true;
                bouncedPad = cell.ToVector3() + new Vector3(0.5f);
            }
            return;
        }
        _activePad = null;
    }
}
