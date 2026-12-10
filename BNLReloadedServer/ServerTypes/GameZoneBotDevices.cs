using System.Diagnostics;
using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Octree_Extensions;

namespace BNLReloadedServer.ServerTypes;

// Falling devices owned by server bots. When the block a device is attached to goes, the server only flags the
// device's movement active (OnDetached); the drop itself is simulated by the owner's client
// (DeviceFallingMovement: speed += gravity * dt, land on the first block that is not PassableBlockFalling or on
// a unit, fall damage on landing, then keep checking the ground). A bot has no client, so its devices hung in
// the air. This runs the same simulation on the server for units owned by a bot player id.
public partial class GameZone
{
    private sealed class BotFall
    {
        public float Speed, Highest, BottomOffset;
        public bool Landed;
    }

    private readonly Dictionary<uint, BotFall> _botFalling = new();
    private long _lastBotFallTick;

    internal int BotFallingCount => _botFalling.Count;

    // From OnDetached, before AttachedTo is cleared.
    private void StartBotDeviceFall(Unit unit, Vector3s? attachedTo)
    {
        if (unit.PlayerId != null || unit.OwnerPlayerId is not { } owner || !IsBotPlayer(owner) && !HasServerDeviceWeapons(unit)) return;
        if (unit.UnitCard?.Movement is not UnitMovementFalling falling) return;
        var pos = unit.Transform.Position;
        // Built units stand at their cell's centre; a floor-attached one rests on top of the block below it.
        var bottom = attachedTo is { } at && at.y < pos.Y - 0.01f ? pos.Y - (at.y + 1) : 0.5f;
        _botFalling[unit.Id] = new BotFall
        {
            Speed = MathF.Max(0f, falling.StartSpeed), Highest = pos.Y, BottomOffset = Math.Clamp(bottom, 0f, 2f)
        };
    }

    // A torpedo (block_binding none) is never attached, so its movement is active from the moment it is built and
    // the owner's client ran DeviceFallingMovement alongside DrillLogic: it bored forward and dropped under gravity
    // whenever nothing was under it. The server drives drills, so it must also start their fall (2026-12-09 report:
    // torpedoes went in a straight line and never fell).
    private void EnsureDrillFall(Unit drill)
    {
        if (drill.AttachedTo == null && !_botFalling.ContainsKey(drill.Id)) StartBotDeviceFall(drill, null);
    }

    private void TickBotDeviceFalls()
    {
        if (_botFalling.Count == 0) { _lastBotFallTick = 0; return; }
        var now = Stopwatch.GetTimestamp();
        var dt = _lastBotFallTick == 0 ? TickRate / 1000f : (float)Stopwatch.GetElapsedTime(_lastBotFallTick, now).TotalSeconds;
        _lastBotFallTick = now;
        StepBotDeviceFalls(Math.Clamp(dt, 0.005f, 0.25f));
    }

    internal void StepBotDeviceFalls(float dt)
    {
        foreach (var (id, fall) in _botFalling.ToList())
        {
            if (!_units.TryGetValue(id, out var unit) || unit.IsDead || unit.AttachedTo != null ||
                unit.UnitCard?.Movement is not UnitMovementFalling falling)
            {
                _botFalling.Remove(id);
                continue;
            }

            var pos = unit.Transform.Position;
            var bottom = pos with { Y = pos.Y - fall.BottomOffset };
            if (fall.Landed)
            {
                if (Grounded(unit, bottom)) continue;
                fall.Landed = false;
            }

            fall.Speed += MathF.Max(0f, falling.Gravity) * dt;
            var offset = fall.Speed * dt;
            float? landY = null;
            for (var y = (int)MathF.Floor(bottom.Y); y >= (int)MathF.Floor(bottom.Y - offset); y--)
            {
                var cell = new Vector3s((int)MathF.Floor(bottom.X), y, (int)MathF.Floor(bottom.Z));
                if (!MapBinary.ContainsBlock(cell)) continue;
                var block = MapBinary[cell];
                if (block.IsAir || block.Card.PassableBlockFalling) continue;
                landY = y + 1;
                break;
            }
            landY ??= UnitTopBelow(unit, bottom, offset);

            var newBottom = landY ?? bottom.Y - offset;
            var transform = new ZoneTransform
            {
                Position = pos with { Y = newBottom + fall.BottomOffset },
                Rotation = unit.Transform.Rotation,
                LocalVelocity = Vector3s.Zero
            };
            // A drill moves itself in the same tick; a move stamped with an earlier one's millisecond is dropped as stale.
            ReceivedMoveRequest(unit.Id, Math.Max((ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds(), unit.LastMoveUpdateTime + 1), transform);
            if (unit.IsDead) { _botFalling.Remove(id); continue; }
            fall.Highest = MathF.Max(fall.Highest, unit.Transform.Position.Y);
            if (landY == null) continue;

            var height = MathF.Max(0f, fall.Highest - unit.Transform.Position.Y);
            fall.Landed = true;
            fall.Highest = unit.Transform.Position.Y;
            fall.Speed = MathF.Max(0f, falling.StartSpeed);
            ApplyFallDamage(unit, height, false);
            if (unit.IsDead) { _botFalling.Remove(id); continue; }
            if (unit.IsFirstLand)
            {
                unit.IsFirstLand = false;
                _serviceZone.SendBroadcastZoneEvent(new ZoneEventUnitCommonLand { UnitId = unit.Id });
            }
        }
    }

    private bool Grounded(Unit unit, Vector3 bottom)
    {
        var below = (Vector3s)(bottom with { Y = bottom.Y - 0.1f });
        if (MapBinary.ContainsBlock(below) && MapBinary[below].IsSolid) return true;
        return UnitTopBelow(unit, bottom, 0.2f) != null;
    }

    // The client's RaycastUnitFalling: another unit right under the falling one's bottom centre.
    private float? UnitTopBelow(Unit unit, Vector3 bottom, float distance)
    {
        var centre = bottom with { Y = bottom.Y - distance / 2f + 0.1f };
        var box = new BoundingBoxEx(centre, new Vector3(0.2f, distance + 0.2f, 0.2f));
        float? top = null;
        foreach (var other in _unitOctree.GetColliding(box))
        {
            if (other == unit || other.IsDead || other.PlayerId != null || other.ProjectileUnitData != null) continue;
            if (other.UnitCard?.Size is not { } size || size == Vector3s.Zero) continue;
            var otherTop = other.Transform.Position.Y - 0.5f + size.y;
            if (otherTop > bottom.Y + 0.2f || otherTop < bottom.Y - distance - 0.01f) continue;
            top = top == null ? otherTop : MathF.Max(top.Value, otherTop);
        }
        return top;
    }
}
