using System.Diagnostics;
using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Bots;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.ServerTypes;

// Server-controlled targeting, cadence and projectile flight for player-owned combat devices.
public partial class GameZone
{
    private sealed class BotTurret
    {
        public uint? Target;
        public float NextScan, SpinLeft, CycleStart = -1f, SpunUntil = -1f;
        public bool Fired, TargetCrouched;
    }

    private sealed class BotTesla
    {
        public uint? Target;
        public List<uint> Coils = [];
        public float NextScan;
    }

    private sealed class DeviceShot
    {
        public ulong ShotId;
        public Vector3 Position, Velocity;
        public float Gravity, Age, Timeout, Radius;
        public bool HitOnTimeout;
        public TeamType Team;
        public uint DeviceId;
    }

    private sealed record PendingMortar(uint MortarId, Vector3 Target, float At);

    private const float DeviceScanEvery = 0.1f, MortarFireDelay = 0.5f, DeviceShotStep = 0.02f;
    // A turret that fired this recently is still spun up: losing its target at the edge of range, or switching between
    // two enemies, must not cost it a whole spin-up again (2026-12-09 report: turrets stopped shooting with two people
    // in range until both left and came back).
    private const float TurretSpinGrace = 1f;

    private readonly Dictionary<uint, BotTurret> _botTurrets = new();
    private readonly Dictionary<uint, BotTesla> _botTeslas = new();
    private readonly List<DeviceShot> _deviceShots = [];
    private readonly Dictionary<uint, (float Start, float NextHit)> _drillTiming = [];
    private readonly List<PendingMortar> _pendingMortars = [];
    private float _deviceClock;
    private long _lastDeviceTick;

    internal int BotDeviceShots, BotDeviceHits, BotTeslaReports, BotMortarShells;

    private static readonly Key CannonKey = new("unit_device_generic_cannon");

    private static bool HasServerDeviceWeapons(Unit unit) =>
        (unit.OwnerPlayerId.HasValue || unit.Key == CannonKey) && unit.PlayerId == null &&
        (unit.TurretUnitData != null || unit.TeslaUnitData != null || unit.MortarUnitData != null || unit.DrillUnitData != null);

    internal bool ServerControlsDevice(uint id) => _units.TryGetValue(id, out var unit) && HasServerDeviceWeapons(unit);

    internal bool ServerControlsDeviceShot(ulong id) =>
        _shotInfo.TryGetValue(id, out var shot) && HasServerDeviceWeapons(shot.Caster) ||
        _deviceShots.Any(shot => shot.ShotId == id);

    private void TickBotDeviceWeapons()
    {
        var now = Stopwatch.GetTimestamp();
        var dt = _lastDeviceTick == 0 ? TickRate / 1000f : (float)Stopwatch.GetElapsedTime(_lastDeviceTick, now).TotalSeconds;
        _lastDeviceTick = now;
        StepBotDeviceWeapons(Math.Clamp(dt, 0.005f, 0.25f));
    }

    internal void StepBotDeviceWeapons(float dt)
    {
        _deviceClock += dt;
        if (HasEnded || _zoneData.MatchEnded)
        {
            foreach (var shot in _deviceShots) ReceivedProjDropRequest(shot.ShotId);
            _deviceShots.Clear();
            _pendingMortars.Clear();
            return;
        }
        var grids = new Dictionary<TeamType, BotGrid>();
        BotGrid Grid(TeamType team) => grids.TryGetValue(team, out var g) ? g
            : grids[team] = DeviceGrid(team);
        var buildPhase = _zoneData.Phase.PhaseType is ZonePhaseType.Build or ZonePhaseType.Build2;
        foreach (var unit in _units.Values.Where(u => !u.IsDead && HasServerDeviceWeapons(u)).ToList())
        {
            // Bot defenses already stay idle during build. Player devices can still
            // react to targets allowed in that phase, including practice dummies.
            if (buildPhase && unit.OwnerPlayerId is { } owner && IsBotPlayer(owner)) continue;
            if (unit.TurretUnitData is { } turret) TickBotTurret(unit, turret, Grid(unit.Team), dt);
            else if (unit.TeslaUnitData is { } tesla) TickBotTesla(unit, tesla, Grid(unit.Team));
            else if (unit.DrillUnitData is { } drill)
            {
                EnsureDrillFall(unit);
                TickDeviceDrill(unit, drill, Grid(unit.Team), dt);
            }
        }
        foreach (var id in _botTurrets.Keys.Where(id => !_units.TryGetValue(id, out var u) || u.IsDead).ToList()) _botTurrets.Remove(id);
        foreach (var id in _botTeslas.Keys.Where(id => !_units.TryGetValue(id, out var u) || u.IsDead).ToList()) _botTeslas.Remove(id);
        foreach (var id in _drillTiming.Keys.Where(id => !_units.TryGetValue(id, out var unit) || unit.IsDead).ToList())
        {
            _drillTiming.Remove(id);
            _drillBudget.Remove(id);
        }
        for (var i = _pendingMortars.Count - 1; i >= 0; i--)
        {
            if (_deviceClock < _pendingMortars[i].At) continue;
            var pending = _pendingMortars[i];
            _pendingMortars.RemoveAt(i);
            if (_units.TryGetValue(pending.MortarId, out var mortar) && !mortar.IsDead) FireBotMortar(mortar, pending.Target);
        }
        StepDeviceShots(dt, grids.Count > 0 ? grids : null);
    }

    // Turrets --------------------------------------------------------------------------------------------------

    // TurretLogic aims and fires from the prefab's MuzzleSpot (FindRecursively), not from the top of the cell. Offsets
    // from the unit's position (its bottom cell's centre, the prefab root) in the unit's own frame, read from the
    // recovered prefabs. A guessed 0.3 m above centre put the Tiki's muzzle 0.36 m too high: it saw and hit a player
    // standing on the block beside it, over the block's edge and above its 40 degree aim limit (2026-12-09 report:
    // "Tiki can hit through blocks").
    private static readonly Dictionary<string, Vector3> PrefabMuzzles = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Prefabs/Devices/Turret"] = new(0f, 0.989f, 0f),
        ["Prefabs/Devices/TurretSpaceTony"] = new(0f, 0.989f, 0f),
        ["Prefabs/Devices/TurretSnowman"] = new(0f, 0.752f, 0.384f),
        ["Prefabs/Devices/Tiki"] = new(0f, -0.058f, 0.289f),
        ["Prefabs/Devices/Cannon"] = new(0f, 0.075f, 0.497f),
        ["Prefabs/Devices/Fan"] = Vector3.Zero,
        ["Prefabs/Devices/KreepyBlock"] = new(0f, 0.86f, 0f),
    };

    // Other devices (mortars) keep the old estimate: near the top of the device's cell.
    private static Vector3 Muzzle(Unit u) =>
        u.UnitCard?.Prefab is { } prefab && PrefabMuzzles.TryGetValue(prefab, out var local)
            ? u.Transform.Position + Vector3.Transform(local, ZoneTransformHelper.ToQuaternion(u.Transform.Rotation))
            : u.Transform.Position + Vector3.UnitY * MathF.Max(0.3f, (u.UnitCard?.Size?.y ?? 1) * 0.5f - 0.2f);

    // TurretLogic.ValidateUnit: the hero's legs (0.5 m) or head (1.5 m) within range, inside the turret's zenith limit,
    // and seen. A chest point the client never tested let turrets lock on where neither passed.
    private bool TurretSees(Unit turret, UnitDataTurret data, Unit target, BotGrid grid, out Vector3 aim)
    {
        aim = default;
        if (!grid.SameSide(turret.Transform.Position, target.Transform.Position)) return false;
        var muzzle = Muzzle(turret);
        // The upper sample is above the entire crouching avatar (0.9 high).
        int samples = target.Transform.IsCrouch ? 1 : 2;
        for (int i = 0; i < samples; i++)
        {
            aim = target.Transform.Position + Vector3.UnitY * (0.5f + i);
            var to = aim - muzzle;
            if (to.Length() > data.AttackRange) continue;
            if (data.ZenithAngle is > 0f and < 360f)
            {
                var flat = new Vector2(to.X, to.Z).Length();
                var elevation = MathF.Atan2(MathF.Abs(to.Y), MathF.Max(flat, 1e-3f)) * 180f / MathF.PI;
                if (elevation > data.ZenithAngle / 2f) continue;
            }
            // As TurretLogic: the bearing in the turret's own frame stays within half the azimuth arc of its forward
            // (a tiki head only looks the way it was placed).
            if (data.AzimuthAngle is > 0f and < 360f)
            {
                var local = Vector3.Transform(to, Quaternion.Inverse(ZoneTransformHelper.ToQuaternion(turret.Transform.Rotation)));
                var bearing = MathF.Abs(MathF.Atan2(local.X, local.Z)) * 180f / MathF.PI;
                if (new Vector2(local.X, local.Z).LengthSquared() > 1e-4f && bearing > data.AzimuthAngle / 2f) continue;
            }
            if (grid.Visible(muzzle, aim)) return true;
        }
        aim = default;
        return false;
    }

    private IEnumerable<Unit> TurretCandidates(Unit turret) =>
        _playerUnits.Values.Where(u => !u.IsDead && u.IsActive && AreOpponents(u, turret))
            .Concat(_units.Values.Where(u => u.IsCombatPracticeTarget && !u.IsDead && AreOpponents(u, turret)));

    private bool HasEnemyInCannonZone(Unit cannon, UnitDataTurret data, BotGrid grid)
    {
        // The sphere enables the existing fixed-direction cycle. It never selects an aim target.
        float radius = data.DetectionRadius ?? 10f;
        if (!float.IsFinite(radius) || radius <= 0) return false;
        var center = cannon.Transform.Position;
        foreach (var candidate in TurretCandidates(cannon))
        {
            var pos = candidate.Transform.Position;
            if (candidate.IsActive && grid.SameSide(center, pos) &&
                Vector3.DistanceSquared(center, pos) <= radius * radius) return true;
        }
        return false;
    }

    private void TickBotTurret(Unit turret, UnitDataTurret data, BotGrid grid, float dt)
    {
        if (!_botTurrets.TryGetValue(turret.Id, out var state)) _botTurrets[turret.Id] = state = new BotTurret { SpinLeft = data.SpinupTime };
        var target = state.Target is { } tid ? _units.GetValueOrDefault(tid) : null;
        if (_deviceClock >= state.NextScan || (target != null && target.Transform.IsCrouch != state.TargetCrouched))
        {
            state.NextScan = _deviceClock + DeviceScanEvery;
            var disabled = turret.IsBuff(BuffType.Disabled);
            if (disabled) state.SpunUntil = -1f;
            if (disabled || target is not null && (target.IsDead || !target.IsActive || !AreOpponents(target, turret) || !TurretSees(turret, data, target, grid, out _)))
                target = null;
            if (data.RequiresTarget && target == null && !disabled)
                target = TurretCandidates(turret).OrderBy(u => Vector3.DistanceSquared(u.Transform.Position, turret.Transform.Position))
                    .FirstOrDefault(u => TurretSees(turret, data, u, grid, out _));
            state.TargetCrouched = target?.Transform.IsCrouch == true;
            if (target?.Id != state.Target)
            {
                state.Target = target?.Id;
                turret.SetTurretTarget(target?.Id ?? 0U);
                state.SpinLeft = target != null && _deviceClock <= state.SpunUntil ? 0f : data.SpinupTime;
                state.CycleStart = -1f;
            }
        }
        if (!turret.IsActive || turret.IsBuff(BuffType.Disabled) ||
            data.RequiresTarget && (target is not { IsDead: false, IsActive: true } || !AreOpponents(target, turret)))
            return;
        if (data.RequiresTarget && state.SpinLeft > 0f) { state.SpinLeft -= dt; return; }
        // DoAttackTargetProcess: the fire event at the start of each cycle, the shot after the pre-attack time, the
        // next cycle after the attack time.
        bool startCycle = state.CycleStart < 0f ||
            _deviceClock >= state.CycleStart + data.PreAttackTime + MathF.Max(data.AttackTime, 0.05f);
        if (turret.Key == CannonKey)
        {
            // Preserve cooldown across exits and recheck after any CDB wind-up.
            if (!startCycle && (state.Fired || _deviceClock < state.CycleStart + data.PreAttackTime)) return;
            if (!HasEnemyInCannonZone(turret, data, grid))
            {
                state.CycleStart = -1f;
                return;
            }
        }
        if (startCycle)
        {
            state.CycleStart = _deviceClock; state.Fired = false;
            _serviceZone.SendBroadcastZoneEvent(new ZoneEventTurretFire { TurretId = turret.Id });
        }
        if (state.Fired || _deviceClock < state.CycleStart + data.PreAttackTime) return;
        state.Fired = true;
        Vector3 aim;
        if (target == null)
            aim = Muzzle(turret) + Vector3.Transform(Vector3.UnitZ, ZoneTransformHelper.ToQuaternion(turret.Transform.Rotation));
        else if (!TurretSees(turret, data, target, grid, out aim))
            return;
        state.SpunUntil = _deviceClock + TurretSpinGrace;
        FireBotTurret(turret, data, aim, grid);
    }

    private void FireBotTurret(Unit turret, UnitDataTurret data, Vector3 aim, BotGrid grid)
    {
        var muzzle = Muzzle(turret);
        if (!grid.SameSide(turret.Transform.Position, muzzle)) return;
        var dir = Vector3.Normalize(aim - muzzle);
        var count = Math.Max(1, data.Bullets?.Count ?? 1);
        var spread = data.Bullets?.Angle ?? 0f;
        var shots = new List<ShotData>();
        var hits = new Dictionary<ulong, HitData>();
        for (var i = 0; i < count; i++)
        {
            var d = spread > 0f ? Scatter(dir, spread) : dir;
            var shotId = BotShotIds.Next();
            if (data.ProjectileKey is { } projectile)
            {
                shots.Add(new ShotData { ShotId = shotId, TargetPos = muzzle + d * data.AttackRange });
                var speed = MathF.Max(1f, data.ProjectileSpeed ?? 20f);
                LaunchDeviceShot(turret, projectile, shotId, muzzle, d * speed);
                continue;
            }
            var end = muzzle + d * data.AttackRange;
            var (point, unit) = FirstHit(turret.Team, turret, muzzle, end, 0.05f, grid);
            if (point is { } p && grid.SameSide(muzzle, p))
            {
                shots.Add(new ShotData { ShotId = shotId, TargetPos = p });
                hits[shotId] = new HitData { InsidePoint = p + d * 0.05f, OutsideShift = BlockShift.None, Normal = Vector3s.Zero, TargetId = unit?.Id, Crit = false };
            }
            else shots.Add(new ShotData { ShotId = null, TargetPos = end });
        }
        BotDeviceShots++;
        _serviceZone.SendTurretAttack(turret.Id, muzzle, shots);
        foreach (var shot in shots)
            if (shot.ShotId is { } id) _shotInfo[id] = new ShotInfo(id, turret, muzzle, shot.TargetPos);
        if (hits.Count > 0)
        {
            BotDeviceHits += hits.Values.Count(h => h.TargetId != null);
            ReceivedHit((ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds(), hits);
        }
    }

    private static Vector3 Scatter(Vector3 dir, float degrees)
    {
        var side = Vector3.Normalize(MathF.Abs(dir.Y) > 0.95f ? Vector3.Cross(dir, Vector3.UnitX) : Vector3.Cross(dir, Vector3.UnitY));
        var up = Vector3.Cross(side, dir);
        var r = MathF.Tan(degrees * MathF.PI / 180f) * MathF.Sqrt(Random.Shared.NextSingle());
        var a = Random.Shared.NextSingle() * 2f * MathF.PI;
        return Vector3.Normalize(dir + side * (r * MathF.Cos(a)) + up * (r * MathF.Sin(a)));
    }

    // What a shot from a device of `team` meets first along a..b: an opponent's hero, device or cube, or a block.
    private (Vector3? Point, Unit? Unit) FirstHit(TeamType team, Unit device, Vector3 a, Vector3 b, float radius, BotGrid grid)
    {
        Unit? best = null; var bestPoint = Vector3.Zero; var bestDistance = float.MaxValue;
        foreach (var u in _units.Values)
        {
            if (u.IsDead || !u.IsActive || u.Id == device.Id || u.ProjectileUnitData != null || !AreOpponents(u, device)) continue;
            if (u.PlayerId == null && !u.IsCombatPracticeTarget && u.UnitCard?.Health?.Health?.HealthType is not (HealthType.World or HealthType.Objective)) continue;
            if (!ServerBot.HitsUnit(u, a, b, radius, out var p)) continue;
            var d = Vector3.Distance(a, p);
            if (d < bestDistance) { best = u; bestPoint = p; bestDistance = d; }
        }
        if (grid.FirstBlocked(a, best != null ? bestPoint : b) is { } wall) return (wall, null);
        return best != null ? (bestPoint, best) : (null, null);
    }

    // Projectiles ----------------------------------------------------------------------------------------------

    private void LaunchDeviceShot(Unit device, Key projectileKey, ulong shotId, Vector3 from, Vector3 velocity)
    {
        var (gravity, timeout, hitOnTimeout, radius) = ServerBot.ProjectileFlight(projectileKey);
        ReceivedProjCreateRequest(shotId, new ProjectileInfo
        {
            ProjectileKey = projectileKey,
            Transform = new ZoneTransform { Position = from, Rotation = ServerBot.LookEuler(Vector3.Normalize(velocity)) },
            Speed = velocity.Length(), OwnerUnitId = device.Id, OwnerTeam = device.Team
        }, null);
        _deviceShots.Add(new DeviceShot { ShotId = shotId, Position = from, Velocity = velocity, Gravity = gravity, Timeout = timeout,
            HitOnTimeout = hitOnTimeout, Radius = radius, Team = device.Team, DeviceId = device.Id });
    }

    private void StepDeviceShots(float dt, Dictionary<TeamType, BotGrid>? grids)
    {
        if (_deviceShots.Count == 0) return;
        grids ??= new Dictionary<TeamType, BotGrid>();
        for (var i = _deviceShots.Count - 1; i >= 0; i--)
        {
            var s = _deviceShots[i];
            if (!_keepShotAlive.Contains(s.ShotId))
            {
                _deviceShots.RemoveAt(i);
                continue;
            }
            if (!_units.TryGetValue(s.DeviceId, out var device))
            {
                ReceivedProjDropRequest(s.ShotId); _deviceShots.RemoveAt(i); continue;
            }
            var grid = grids.TryGetValue(s.Team, out var g) ? g : grids[s.Team] = new BotGrid(MapBinary, s.Team).WithBarriers(((IBotZone)this).Barriers());
            var steps = Math.Max(1, (int)MathF.Ceiling(dt / DeviceShotStep));
            var h = dt / steps;
            var done = false;
            for (var k = 0; k < steps && !done; k++)
            {
                var from = s.Position;
                s.Velocity -= Vector3.UnitY * s.Gravity * h;
                var to = from + s.Velocity * h;
                s.Age += h;
                var (point, unit) = FirstHit(s.Team, device, from, to, s.Radius, grid);
                // A phase field consumes the crossing without creating an impact beyond it.
                if (!grid.SameSide(from, point ?? to)) { done = true; break; }
                if (point is { } p)
                {
                    SendDeviceHit(s, p, unit);
                    done = true;
                    break;
                }
                s.Position = to;
                if (s.Age >= s.Timeout || s.Position.Y < -10f)
                {
                    if (s.HitOnTimeout) SendDeviceHit(s, s.Position, null);
                    done = true;
                }
            }
            if (!done) continue;
            ReceivedProjDropRequest(s.ShotId);
            _deviceShots.RemoveAt(i);
        }
    }

    private void SendDeviceHit(DeviceShot s, Vector3 point, Unit? unit)
    {
        if (unit != null) BotDeviceHits++;
        var dir = s.Velocity.LengthSquared() > 1e-6f ? Vector3.Normalize(s.Velocity) : Vector3.UnitY;
        ReceivedHit((ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds(), new Dictionary<ulong, HitData>
        {
            [s.ShotId] = new HitData { InsidePoint = point + dir * 0.05f, OutsideShift = BlockShift.None, Normal = Vector3s.Zero,
                TargetId = unit?.Id, Crit = false }
        });
    }

    // DrillLogic.FixedUpdate, at the client's 50 Hz physics step: each step either hits what is within 1 m ahead
    // along the drill's -up (DrillAttack plus a Hit) or moves move_speed * step forward. The client never read
    // hit_interval, so a torpedo tore through blocks at 50 hits a second until hits_limit (230) ended it; the
    // server copy must too. A raycast hit's normal is PointOutside - PointInside (0.02 m), which packs to zero on
    // the wire: the damage lands on InsidePoint. A unit-length normal moved it a whole cell back into the air in
    // front of the wall, so server torpedoes hit stone forever without breaking it (2026-12-08 owner report).
    internal const float DrillStep = 0.02f;
    private const int MaxDrillStepsPerTick = 15;
    private readonly Dictionary<uint, float> _drillBudget = [];

    private void TickDeviceDrill(Unit drill, UnitDataDrill data, BotGrid grid, float dt)
    {
        if (!drill.IsActive || drill.IsBuff(BuffType.Disabled)) return;
        if (!_drillTiming.TryGetValue(drill.Id, out var timing))
        {
            var start = _deviceClock + Math.Max(0f, data.StartDelay);
            _drillTiming.Add(drill.Id, timing = (start, start));
        }
        if (_deviceClock < timing.Start) return;

        var budget = MathF.Min(_drillBudget.GetValueOrDefault(drill.Id) + dt, DrillStep * MaxDrillStepsPerTick);
        var transform = drill.Transform;
        var direction = Vector3.Transform(-Vector3.UnitY, ZoneTransformHelper.ToQuaternion(transform.Rotation));
        var position = transform.Position;
        var moved = false;
        for (; budget >= DrillStep && !drill.IsDead; budget -= DrillStep)
        {
            var (point, target) = DrillAhead(drill, position, direction, grid);
            var next = position + direction * data.MoveSpeed * DrillStep;
            if (!grid.SameSide(position, point ?? next)) { budget = 0; break; }
            if (point is { } hit)
            {
                var shotId = BotShotIds.Next();
                ReceivedDrillAttack(drill.Id, position, [new ShotData { ShotId = shotId, TargetPos = hit }], serverDriven: true);
                ReceivedHit((ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), new Dictionary<ulong, HitData>
                {
                    [shotId] = new HitData
                    {
                        InsidePoint = hit + direction * .01f, OutsideShift = BlockShift.None,
                        Normal = Vector3s.Zero, TargetId = target?.Id
                    }
                });
            }
            else if (data.MoveSpeed > 0)
            {
                position = next;
                moved = true;
            }
        }
        _drillBudget[drill.Id] = budget;
        // A move stamped with the previous move's millisecond is dropped as stale, and the drill loses that step.
        if (moved && !drill.IsDead)
            ReceivedMoveRequest(drill.Id, Math.Max((ulong)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), drill.LastMoveUpdateTime + 1), new ZoneTransform
            {
                Position = position, Rotation = transform.Rotation, LocalVelocity = transform.LocalVelocity
            });
    }

    // RaycastDrillMovement: the first unit (an opponent's hero, device or cube) or block within 1 m ahead.
    private (Vector3? Point, Unit? Unit) DrillAhead(Unit drill, Vector3 from, Vector3 direction, BotGrid grid)
    {
        var to = from + direction;
        Unit? best = null; var bestPoint = Vector3.Zero; var bestDistance = float.MaxValue;
        foreach (var u in _units.Values)
        {
            if (u.IsDead || !u.IsActive || u.Id == drill.Id || u.ProjectileUnitData != null || !AreOpponents(u, drill)) continue;
            if (u.PlayerId == null && !u.IsCombatPracticeTarget && u.UnitCard?.Health?.Health?.HealthType is not (HealthType.World or HealthType.Objective)) continue;
            if (!ServerBot.HitsUnit(u, from, to, 0.45f, out var p)) continue;
            var d = Vector3.Distance(from, p);
            if (d < bestDistance) { best = u; bestPoint = p; bestDistance = d; }
        }
        if (grid.FirstDrillStop(from, best != null ? bestPoint : to) is { } wall) return (wall, null);
        return best != null ? (bestPoint, best) : (null, null);
    }

    // Mortars --------------------------------------------------------------------------------------------------

    // Use the same half-second windup as the original mortar client.
    private void QueueBotMortar(Unit mortar, Vector3 target)
    {
        if (HasServerDeviceWeapons(mortar) && !mortar.IsDead) _pendingMortars.Add(new PendingMortar(mortar.Id, target, _deviceClock + MortarFireDelay));
    }

    private void FireBotMortar(Unit mortar, Vector3 target)
    {
        if (mortar.MortarUnitData is not { } data) return;
        var muzzle = mortar.Transform.Position + Vector3.UnitY * MathF.Max(0.5f, (mortar.UnitCard?.Size?.y ?? 1) - 0.5f);
        var velocity = BallisticStartVelocity(muzzle, target, data.Angle);
        if (!float.IsFinite(velocity.LengthSquared()) || velocity.LengthSquared() < 1e-4f) return;
        var shotId = BotShotIds.Next();
        BotMortarShells++;
        ReceivedMortarAttack(mortar.Id, muzzle, [new ShotData { ShotId = shotId, TargetPos = muzzle + velocity }], serverDriven: true);
        LaunchDeviceShot(mortar, data.ProjectileKey, shotId, muzzle, velocity);
    }

    // ShotHelper.CalcBallisticStartVelocity (gravity 10): the launch velocity at `angle` degrees that lands on `to`.
    internal static Vector3 BallisticStartVelocity(Vector3 from, Vector3 to, float angle)
    {
        var v = to - from;
        var flat = new Vector2(v.X, v.Z).Length();
        var cos = MathF.Cos(MathF.PI / 180f * angle);
        var tan = MathF.Tan(MathF.PI / 180f * angle);
        var f = 10f * flat * flat / (2f * cos * cos * (flat * tan - v.Y));
        var speed = MathF.Sqrt(MathF.Abs(f));
        var horizontal = flat > 1e-4f ? new Vector3(v.X / flat, 0f, v.Z / flat) : Vector3.UnitZ;
        return (horizontal * cos + Vector3.UnitY * MathF.Sin(MathF.PI / 180f * angle)) * speed;
    }

    // Tesla coils ----------------------------------------------------------------------------------------------

    private BotGrid DeviceGrid(TeamType team) => new BotGrid(MapBinary, team)
        .WithBarriers(((IBotZone)this).Barriers())
        .WithCubes(_units.Values.Where(u => !u.IsDead && u.UnitCard?.Health?.Health?.HealthType == HealthType.Objective));

    // Keep the node just inside the top of the two-block coil. Exactly +1 lands in the cell above.
    private static Vector3 TeslaNode(Unit coil) => coil.Transform.Position + Vector3.UnitY * 0.99f;

    private static bool TeslaSees(Unit coil, Unit target, BotGrid grid)
    {
        var from = TeslaNode(coil);
        if (target.PlayerId == null) return grid.ClearTeslaArc(from, TeslaNode(target));
        ReadOnlySpan<float> heights = target.Transform.IsCrouch ? [0.2f, 0.5f] : [0.2f, 0.5f, 1f, 1.5f];
        foreach (float height in heights)
            if (grid.ClearTeslaArc(from, target.Transform.Position + Vector3.UnitY * height)) return true;
        return false;
    }

    // TeslaLogic.UpdateTesla: the nearest unit its targeting matches and the team's coils in propagation range, sent
    // whenever either changes; the zone's own handler zaps with a charged coil.
    private void TickBotTesla(Unit coil, UnitDataTeslaCoil data, BotGrid grid)
    {
        if (!_botTeslas.TryGetValue(coil.Id, out var state)) _botTeslas[coil.Id] = state = new BotTesla();
        if (_deviceClock < state.NextScan) return;
        state.NextScan = _deviceClock + DeviceScanEvery;
        var pos = coil.Transform.Position;
        bool Ready(Unit u) => !u.IsDead && u.IsActive && !u.IsBuff(BuffType.Disabled);
        var coils = _units.Values.Where(u => u.Id != coil.Id && u.TeslaUnitData != null && Ready(u) && RelationshipApplies(u, coil, coil.Team, RelativeTeamType.Friendly) &&
                                             Vector3.Distance(pos, u.Transform.Position) <= data.PropagationRange && TeslaSees(coil, u, grid))
            .Select(u => u.Id).OrderBy(id => id).ToList();
        Unit? target = null;
        if (Ready(coil) && data.AttackTargeting is { } targeting)
            target = _units.Values.Where(u => u.TeslaUnitData == null && u.ProjectileUnitData == null && Ready(u) &&
                                              Vector3.Distance(pos, u.Transform.Position) <= data.AttackRange &&
                                              Match(targeting, coil, u))
                .OrderBy(u => Vector3.DistanceSquared(pos, u.Transform.Position))
                .FirstOrDefault(u => TeslaSees(coil, u, grid));
        if (target?.Id == state.Target && coils.SequenceEqual(state.Coils)) return;
        state.Target = target?.Id; state.Coils = coils;
        BotTeslaReports++;
        ResolveTesla(coil, target?.Id, coils, grid, orderedPath: false);
    }
}
