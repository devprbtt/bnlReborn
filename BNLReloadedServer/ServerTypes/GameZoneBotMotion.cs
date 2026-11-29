using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Bots;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.ServerTypes;

// Maneuvers (knockback, pulls, slips, teleports) are applied by the client that controls the hero. A server bot has
// no client, so the zone applies them itself with the practice-dummy motion model (DebugDummyMotion) and the bot gives
// up its own steering while that motion is active. Bounce pads it walks onto start the same motion.
public partial class GameZone
{
    private readonly Dictionary<uint, DebugDummyMotion> _botMotion = new();

    private DebugDummyMotion? BotMotion(Unit unit)
    {
        if (unit.PlayerId is not { } playerId || !_bots.ContainsKey(playerId)) return null;
        if (!_botMotion.TryGetValue(playerId, out var motion)) _botMotion[playerId] = motion = new DebugDummyMotion();
        return motion;
    }

    // Every maneuver for a hero goes through here: a server bot's is applied on the server, anyone else's is sent.
    private void SendManeuver(uint unitId, Maneuver maneuver)
    {
        if (_units.TryGetValue(unitId, out var unit) && BotMotion(unit) is { } motion)
        {
            switch (maneuver)
            {
                case ManeuverKnockback knockback: motion.ApplyKnockback(MapBinary, unit, knockback); break;
                case ManeuverSlip slip: motion.ApplySlip(MapBinary, unit, slip); break;
                case ManeuverPull pull: motion.Pull = pull.Enabled ? pull : null; break;
                case ManeuverTeleport teleport:
                    motion.Stop();
                    unit.UnitMove(new ZoneTransform { Position = teleport.Position, Rotation = unit.Transform.Rotation, NoInterpolation = true },
                        Math.Max(unit.LastMoveUpdateTime + 1, (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds()));
                    break;
            }
            return;
        }
        _serviceZone.SendUnitManeuver(unitId, maneuver);
    }

    bool IBotZone.ForcedMotion(uint playerId, float dt, Vector3s rotation)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var unitId) || !_playerUnits.TryGetValue(unitId, out var unit) ||
            BotMotion(unit) is not { Active: true } motion) return false;
        var movement = CatalogueHelper.MovementLogic;
        var pullOrigin = motion.Pull?.OriginPos;
        if (motion.Pull?.OriginUnitId is { } sourceId && _units.TryGetValue(sourceId, out var source))
            pullOrigin = source.Transform.Position;
        var previous = unit.Transform;
        var position = motion.Step(MapBinary, unit.Team, previous.Position, dt,
            movement?.JumpAirResistance ?? 0, movement?.GroundFriction ?? 10, pullOrigin, out var grounded, out var pad);
        var next = new ZoneTransform { Position = position, Rotation = rotation, IsJump = !grounded };
        if (motion.SlipYaw is { } yaw) next.Rotation = next.Rotation with { y = ZoneTransformHelper.PackToShort(yaw) };
        next.SetLocalVelocity(Vector3.Transform(motion.Velocity, Quaternion.Inverse(next.GetRotation())));
        // Moved like the practice dummy (UnitMove, not ReceivedMoveRequest): the motion model's contact skin lets the
        // feet rest a few millimetres into the floor cell, which the request path would refuse as inside a block.
        unit.LastMoveTime = DateTimeOffset.Now;
        unit.UnitMove(next, Math.Max(unit.LastMoveUpdateTime + 1, (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds()));
        if (pad.HasValue) _serviceZone.SendBroadcastZoneEvent(new ZoneEventJumpPadUsed { UnitId = unit.Id, Position = pad.Value });
        if (!unit.IsDead && motion.LandingHeight > 0) ApplyFallDamage(unit, motion.LandingHeight, false);
        return true;
    }

    void IBotZone.TouchPads(uint playerId, Vector3 velocity)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var unitId) || !_playerUnits.TryGetValue(unitId, out var unit) ||
            BotMotion(unit) is not { } motion) return;
        if (motion.TouchPad(MapBinary, unit.Transform.Position, velocity) is { } pad)
            _serviceZone.SendBroadcastZoneEvent(new ZoneEventJumpPadUsed { UnitId = unit.Id, Position = pad });
    }

    void IBotZone.ResetMotion(uint playerId) => _botMotion.Remove(playerId);

    bool IBotZone.AbilityReady(uint playerId) =>
        _playerIdToUnitId.TryGetValue(playerId, out var unitId) && _playerUnits.TryGetValue(unitId, out var unit) &&
        unit is { IsDead: false, AbilityTriggered: false, AbilityCharges: > 0, AbilityCard.Behavior: not null } &&
        !unit.IsBuff(BuffType.Disabled) && ValidateAbility(unit);

    bool IBotZone.CastAbility(uint playerId, AbilityCastData cast)
    {
        if (!_playerIdToUnitId.TryGetValue(playerId, out var unitId) || !_playerUnits.TryGetValue(unitId, out var unit)) return false;
        var (charges, triggered) = (unit.AbilityCharges, unit.AbilityTriggered);
        ReceivedAbilityCastRequest(0, playerId, cast, BotServiceZone.Create());
        return unit.AbilityCharges != charges || unit.AbilityTriggered != triggered;
    }
}
