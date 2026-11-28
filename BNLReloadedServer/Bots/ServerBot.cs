using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.Bots;

// What a server bot needs from its zone. GameZone implements it on the zone's own thread; every action goes
// through the same handlers a connected player's messages reach, so the server's own validation, damage, effects
// and broadcasts apply to bots exactly as to players.
public interface IBotZone
{
    MapBinary Map { get; }
    Unit? PlayerUnit(uint playerId);
    IEnumerable<Unit> LivingHeroes();
    IEnumerable<Unit> LivingTargets(TeamType enemyOf);   // enemy heroes and practice targets
    IEnumerable<Unit> EnemyObjectives(TeamType enemyOf);
    bool CombatAllowed { get; }
    void Move(uint unitId, ulong time, ZoneTransform transform);
    void SwitchGear(uint playerId, Key gearKey);
    void Cast(uint playerId, CastData cast);
    void CreateProjectile(ulong shotId, ProjectileInfo info);
    void Hit(ulong time, ulong shotId, HitData hit);
    void DropProjectile(ulong shotId);
    void StartReload(uint playerId);
    void FinishReload(uint playerId);
}

// A hero played by the server. Weapon modes are chosen with the hero profile rules (the same scoring as the
// client bot harness: distance bands, weights, health thresholds, hysteresis); the bot moves on planned routes at
// the hero's run speed and fires through casts, projectiles it simulates itself, and hits.
public sealed class ServerBot
{
    private const float DecideEvery = 0.2f, ReplanEvery = 1.5f, SwitchMargin = 1.2f, GearHold = 1.5f;
    // Aim model (human-like, not an aimbot): a reaction delay after acquiring a target, a base error, more error while
    // either side moves and with distance, plus the weapon's own cone.
    private const float ReactionSeconds = 0.35f, BaseAimError = 2.2f, MovingAimError = 1.8f, TargetMovingAimError = 2.2f;
    private const float Gravity = 9.81f, JumpSpeed = 6f, FallSpeed = 12f, MinReplan = 0.5f;
    private const int MaxProjectileSteps = 400;

    public uint PlayerId { get; }
    public Key Hero { get; }
    public TeamType Team { get; }
    public string Name { get; }

    // Counters for tests and logs.
    public int Shots, Hits, Moves, Plans, GearSwitches, Reloads;
    public string LastMode { get; private set; } = "idle";

    private sealed class Choice
    {
        public int Gear; public byte Tool; public BotProfileRule Rule = null!; public Unit? Target; public float Score;
        public string Label = "";
    }

    private sealed class Flight
    {
        public ulong ShotId; public Vector3 Position; public Vector3 Velocity; public float Gravity; public float Age;
        public float Timeout; public bool HitOnTimeout; public float Radius;
    }

    private readonly Random _random;
    private readonly List<Flight> _flights = [];
    private Choice? _current;
    private float _clock, _nextDecision, _nextShot, _gearChosenAt, _reloadDone, _nextPlan, _strafeFlip, _acquiredAt, _lastPlan = -10f;
    private Unit? _acquired;
    private bool _reloading, _strafeRight;
    private List<BotGrid.Waypoint> _path = [];
    private int _wp;
    private Vector3 _pathGoal;
    private Vector3 _velocity;
    private float _yaw, _pitch;
    private static ulong _shotSeed = (ulong)Random.Shared.NextInt64() | 1UL << 62;

    public ServerBot(uint playerId, Key hero, TeamType team, string name, int seed)
    {
        PlayerId = playerId; Hero = hero; Team = team; Name = name;
        _random = new Random(seed);
    }

    private static ulong NewShotId() => Interlocked.Increment(ref _shotSeed);
    private static ulong NowMs() => (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds();

    public void Tick(IBotZone zone, float dt)
    {
        _clock += dt;
        TickFlights(zone, dt);
        var me = zone.PlayerUnit(PlayerId);
        if (me == null || me.IsDead || !me.IsActive) { _current = null; _path.Clear(); _reloading = false; LastMode = "dead"; return; }
        var grid = new BotGrid(zone.Map, Team);

        if (_clock >= _nextDecision)
        {
            _nextDecision = _clock + DecideEvery;
            Decide(zone, me, grid);
        }
        var target = _current?.Target;
        if (target != null && (target.IsDead || !target.IsActive)) { _current = null; target = null; }

        Steer(zone, me, grid, dt, target);
        if (_current != null && zone.CombatAllowed) Fire(zone, me, grid);
    }

    // Decision ---------------------------------------------------------------------------------------------------

    private static float Fraction(Unit u) => Math.Clamp(u.HealthPercentage, 0f, 1f);

    private static float RangeFit(BotProfileRule r, float d)
    {
        if (d < r.Min || d > r.Max) return 0f;
        var best = Math.Clamp(r.BestRange, r.Min, r.Max);
        if (d <= best || r.Max <= best) return 1f;
        return 1f - 0.5f * (d - best) / (r.Max - best);
    }

    // Modes the server bot can fire today: shots, spin-ups and throws (projectile or hitscan), and melee.
    private static bool Executable(Tool? tool) => tool switch
    {
        ToolShot { Bullet: ToolBulletProjectile or ToolBulletHitscan } => true,
        ToolSpinup { Bullet: ToolBulletProjectile or ToolBulletHitscan } => true,
        ToolThrow { Bullet: ToolBulletProjectile } => true,
        ToolMelee => true,
        _ => false
    };

    private static Vector3 Eye(Unit u) => u.Transform.Position + Vector3.UnitY * BotGrid.EyeHeight;

    private void Decide(IBotZone zone, Unit me, BotGrid grid)
    {
        var enemies = zone.LivingTargets(Team).ToList();
        var allies = zone.LivingHeroes().Where(u => u.Team == Team && u.Id != me.Id).ToList();
        var eye = Eye(me);
        var defaults = BotProfiles.File.Defaults;
        Choice? best = null;
        for (var g = 1; g < me.Gears.Count && g <= 2; g++)
        {
            var gear = me.Gears[g];
            var key = gear.Card.Id ?? "";
            for (byte t = 0; t < 2; t++)
            {
                var logic = gear.GetTool(t);
                if (logic == null || !Executable(logic.Tool)) continue;
                var hasAmmo = logic.IsEnoughAmmoToUse() || gear.IsPossibleToReload();
                if (!hasAmmo) continue;
                foreach (var rule in BotProfiles.For(key, t))
                {
                    var c = Evaluate(rule, me, enemies, allies, eye, grid, defaults);
                    if (c == null) continue;
                    c.Gear = g; c.Tool = t; c.Label = key + "#" + rule.Fire + "#" + rule.Intent;
                    if (g == CurrentGearIndex(me)) c.Score *= 1.05f;
                    if (best == null || c.Score > best.Score) best = c;
                }
            }
        }
        if (best == null) { _current = null; return; }
        if (_current != null && _current.Label == best.Label && _current.Target == best.Target) { _current.Score = best.Score; return; }
        var currentValid = _current != null && _current.Target is { IsDead: false } &&
            RangeFit(_current.Rule, Vector3.Distance(me.Transform.Position, _current.Target.Transform.Position)) > 0f;
        var gearLocked = _current != null && best.Gear != _current.Gear && _clock - _gearChosenAt < GearHold && currentValid;
        if (currentValid && (best.Score <= _current!.Score * SwitchMargin || gearLocked)) return;
        if (_current == null || best.Gear != _current.Gear) _gearChosenAt = _clock;
        _current = best;
    }

    private static Choice? Evaluate(BotProfileRule r, Unit me, List<Unit> enemies, List<Unit> allies, Vector3 eye, BotGrid grid,
        BotProfileDefaults defaults)
    {
        var c = new Choice { Rule = r };
        var nearestEnemy = enemies.Count == 0 ? float.MaxValue : enemies.Min(e => Vector3.Distance(me.Transform.Position, e.Transform.Position));
        switch (r.Intent)
        {
            case "attack":
                foreach (var e in enemies)
                {
                    var d = Vector3.Distance(me.Transform.Position, e.Transform.Position);
                    var fit = RangeFit(r, d);
                    if (fit <= 0f || !grid.Visible(eye, e.GetMidpoint())) continue;
                    var score = r.Weight * fit + 0.02f / (1f + d);
                    if (score > c.Score) { c.Score = score; c.Target = e; }
                }
                return c.Target != null ? c : null;
            case "heal_ally":
            {
                if (r.NoEnemyWithin > 0f && nearestEnemy < r.NoEnemyWithin) return null;
                var below = r.AllyBelow >= 0f ? r.AllyBelow : defaults.AllyBelow;
                foreach (var a in allies)
                {
                    var d = Vector3.Distance(me.Transform.Position, a.Transform.Position);
                    var f = Fraction(a);
                    if (f >= below || d < r.Min || d > r.Max || !grid.Visible(eye, a.GetMidpoint())) continue;
                    var score = r.Weight * (1f + (below - f));
                    if (score > c.Score) { c.Score = score; c.Target = a; }
                }
                return c.Target != null ? c : null;
            }
            default:
                return null;   // heal_area, aim and skip are not executed by server bots yet
        }
    }

    private static int CurrentGearIndex(Unit me)
    {
        var current = me.CurrentGear;
        return current == null ? -1 : me.Gears.IndexOf(current);
    }

    // Movement ---------------------------------------------------------------------------------------------------

    private void Steer(IBotZone zone, Unit me, BotGrid grid, float dt, Unit? target)
    {
        var pos = me.Transform.Position;
        Vector3? goal = null;
        float goalRadius = 1.5f, sight = 0f;
        var mode = "idle";
        if (target != null && _current != null)
        {
            var d = Vector3.Distance(pos, target.Transform.Position);
            var r = _current.Rule;
            var far = Math.Max(r.Min + 0.5f, Math.Min(r.BestRange, r.Max) * 0.9f);
            if (d > far) { goal = target.Transform.Position; sight = far; mode = "close"; }
            else if (d < r.Min + 0.3f)
            {
                var away = pos - target.Transform.Position; away.Y = 0;
                goal = pos + (away.LengthSquared() > 0.01f ? Vector3.Normalize(away) : Vector3.UnitX) * 3f; mode = "back";
            }
            else
            {
                if (_clock >= _strafeFlip) { _strafeRight = !_strafeRight; _strafeFlip = _clock + 0.8f + (float)_random.NextDouble(); }
                var to = target.Transform.Position - pos; to.Y = 0;
                var side = to.LengthSquared() > 0.01f ? Vector3.Normalize(new Vector3(to.Z, 0, -to.X)) * (_strafeRight ? 1f : -1f) : Vector3.UnitX;
                goal = pos + side * 2f; goalRadius = 0.6f; mode = "strafe";
            }
        }
        else
        {
            // Nothing to fire at: walk towards the nearest enemy hero, else the nearest enemy objective.
            var hunt = zone.LivingTargets(Team).OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault()?.Transform.Position
                       ?? zone.EnemyObjectives(Team).OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault()?.Transform.Position;
            if (hunt.HasValue) { goal = hunt; sight = 20f; mode = "hunt"; }
        }
        LastMode = mode + (_current != null ? " " + _current.Label : "");

        var speed = me.PlayerUnitData?.RunSpeed ?? 3.5f;
        var wish = Vector3.Zero;
        if (goal.HasValue)
        {
            if (_clock - _lastPlan >= MinReplan && (_clock >= _nextPlan || Vector3.Distance(goal.Value, _pathGoal) > 3f || _wp >= _path.Count))
            {
                _lastPlan = _clock;
                _path = mode == "strafe" ? grid.FindPath(pos, goal.Value, goalRadius, 0f, 400) : grid.FindPath(pos, goal.Value, goalRadius, sight);
                _wp = 0; _pathGoal = goal.Value; _nextPlan = _clock + ReplanEvery; Plans++;
            }
            while (_wp < _path.Count && Horizontal(_path[_wp].Position - pos) < 0.35f && MathF.Abs(_path[_wp].Position.Y - pos.Y) < 1.2f) _wp++;
            if (_wp < _path.Count)
            {
                var to = _path[_wp].Position - pos; to.Y = 0;
                if (to.LengthSquared() > 0.0001f) wish = Vector3.Normalize(to) * speed;
            }
        }

        // Horizontal step, refused into blocked cells; vertical follows the next waypoint's floor.
        var next = pos + new Vector3(wish.X, 0, wish.Z) * dt;
        if (!grid.Clear((int)MathF.Floor(next.X), (int)MathF.Floor(pos.Y + 0.1f), (int)MathF.Floor(next.Z)) &&
            !(_wp < _path.Count && _path[_wp].Up))
            next = pos;
        var floorY = FloorBelow(grid, next);
        var targetY = _wp < _path.Count && _path[_wp].Up && Horizontal(_path[_wp].Position - pos) < 1.6f ? _path[_wp].Position.Y : floorY;
        var y = pos.Y;
        if (targetY > y) y = Math.Min(targetY, y + JumpSpeed * dt);
        else if (targetY < y) y = Math.Max(targetY, y - FallSpeed * dt);
        next.Y = y;
        _velocity = (next - pos) / Math.Max(dt, 0.001f);

        // Face the target while fighting, else the way it walks.
        var face = target != null ? target.GetMidpoint() - Eye(me) : new Vector3(_velocity.X, 0, _velocity.Z);
        if (face.LengthSquared() > 0.0001f)
        {
            _yaw = MathF.Atan2(face.X, face.Z);
            _pitch = -MathF.Atan2(face.Y, new Vector2(face.X, face.Z).Length());
        }
        var rotation = Quaternion.CreateFromYawPitchRoll(_yaw, 0f, 0f);
        var local = Vector3.Transform(_velocity, Quaternion.Inverse(rotation));
        var transform = new ZoneTransform
        {
            Position = next,
            Rotation = ZoneTransformHelper.ToVector3s(Quaternion.CreateFromYawPitchRoll(_yaw, _pitch, 0f)),
            LocalVelocity = ZoneTransformHelper.ToVector3s(local),
            IsJump = targetY > pos.Y + 0.05f
        };
        zone.Move(me.Id, NowMs(), transform);
        Moves++;
    }

    private static float FloorBelow(BotGrid grid, Vector3 at)
    {
        int x = (int)MathF.Floor(at.X), z = (int)MathF.Floor(at.Z), y = (int)MathF.Floor(at.Y + 0.1f);
        for (var d = 0; d <= 6; d++)
            if (grid.Supports(x, y - d - 1, z) && grid.Clear(x, y - d, z)) return y - d;
        return at.Y;
    }

    private static float Horizontal(Vector3 v) => new Vector2(v.X, v.Z).Length();

    // Firing -----------------------------------------------------------------------------------------------------

    private void Fire(IBotZone zone, Unit me, BotGrid grid)
    {
        var c = _current!;
        var gear = me.Gears[c.Gear];
        if (CurrentGearIndex(me) != c.Gear)
        {
            if (_clock >= _nextShot) { zone.SwitchGear(PlayerId, gear.Key); GearSwitches++; _nextShot = _clock + Math.Max(0.2f, gear.Card.PickupTime) + 0.1f; }
            return;
        }
        if (_reloading)
        {
            if (_clock < _reloadDone) return;
            zone.FinishReload(PlayerId); _reloading = false; Reloads++;
        }
        var logic = gear.GetTool(c.Tool);
        if (c.Target != _acquired) { _acquired = c.Target; _acquiredAt = _clock; }
        if (logic?.Tool == null || c.Target == null || _clock < _nextShot || _clock - _acquiredAt < ReactionSeconds) return;
        if (!logic.IsEnoughAmmoToUse())
        {
            if (gear.IsPossibleToReload()) { zone.StartReload(PlayerId); _reloading = true; _reloadDone = _clock + gear.GetReloadTime(); }
            return;
        }
        var eye = Eye(me);
        var aimPoint = c.Target.GetMidpoint();
        var tool = logic.Tool;
        var (speed, gravity, projectileKey, timeout, hitOnTimeout, radius) = Ballistics(tool);
        var range = tool switch { ToolShot s => s.Range, ToolSpinup s => s.Range, ToolMelee m => m.Range, _ => 40f };
        if (range > 0 && Vector3.Distance(eye, aimPoint) > range + 1.5f && tool is not ToolThrow) return;

        var baseDir = AimDirection(eye, aimPoint, speed, gravity);
        var bullets = tool switch { ToolShot s => s.Bullets, ToolSpinup s => s.Bullets, ToolThrow t => t.Bullets, _ => null };
        var count = Math.Max(1, bullets?.Count ?? 1);
        var cone = (gear.Card.ConeOfFire?.Angle ?? 1f) * 0.5f;
        var distance = Vector3.Distance(eye, aimPoint);
        var aimError = BaseAimError + (_velocity.LengthSquared() > 1f ? MovingAimError : 0f) +
                       (c.Target.Transform.LocalVelocity != Vector3s.Zero ? TargetMovingAimError : 0f) + distance * 0.03f;
        var cast = new CastData { ToolIndex = c.Tool, ShotPos = eye, Shots = [] };
        var ids = new List<(ulong Id, Vector3 Dir)>();
        for (var i = 0; i < count; i++)
        {
            var dir = Perturb(baseDir, aimError + (count > 1 ? cone : cone * 0.5f));
            var id = NewShotId();
            ids.Add((id, dir));
            cast.Shots.Add(new ShotData { ShotId = id, TargetPos = eye + dir * Math.Max(range, 10f) });
        }
        zone.Cast(PlayerId, cast);
        Shots++;
        var timing = tool switch { ToolShot s => s.Timing, ToolSpinup s => s.Timing, ToolThrow t => t.Timing, ToolMelee m => m.Timing, _ => null };
        _nextShot = _clock + Math.Max(0.08f, timing?.AttackTime ?? 0.5f);

        foreach (var (id, dir) in ids)
        {
            if (tool is ToolMelee)
            {
                if (Vector3.Distance(eye, aimPoint) <= range + 0.8f) SendHit(zone, id, aimPoint, dir, c.Target);
                continue;
            }
            if (projectileKey == null)
            {
                // Hitscan: resolve the ray now.
                ResolveRay(zone, grid, id, eye, dir, Math.Max(range, 10f), me.Team);
                continue;
            }
            zone.CreateProjectile(id, new ProjectileInfo
            {
                ProjectileKey = projectileKey.Value,
                Transform = new ZoneTransform { Position = eye, Rotation = ZoneTransformHelper.ToVector3s(LookRotation(dir)) },
                Speed = speed, OwnerUnitId = me.Id, OwnerTeam = me.Team
            });
            _flights.Add(new Flight { ShotId = id, Position = eye, Velocity = dir * speed, Gravity = gravity, Timeout = timeout,
                HitOnTimeout = hitOnTimeout, Radius = radius });
        }
    }

    private static (float Speed, float Gravity, Key? Projectile, float Timeout, bool HitOnTimeout, float Radius) Ballistics(Tool tool)
    {
        var bullet = tool switch { ToolShot s => s.Bullet, ToolSpinup s => s.Bullet, ToolThrow t => t.Bullet, _ => null };
        if (bullet is not ToolBulletProjectile p) return (0f, 0f, null, 0f, false, 0f);
        var card = Databases.Catalogue.GetCard<CardProjectile>(p.ProjectileKey);
        var gravity = card?.Behaviour switch
        {
            ProjectileBehaviourGrenade => Gravity,
            ProjectileBehaviourRocket rocket => rocket.Gravity ?? 0f,
            _ => 0f
        };
        var radius = card?.Behaviour switch { ProjectileBehaviourGrenade g => g.TriggerRadius, ProjectileBehaviourRocket r => r.TriggerRadius, _ => 0.1f };
        return (Math.Max(1f, p.MinSpeed), gravity, p.ProjectileKey, card?.Behaviour?.Timeout ?? 5f, card?.Behaviour?.HitOnTimeout ?? false, radius);
    }

    // Straight at the point, or the low ballistic arc for projectiles with gravity.
    private static Vector3 AimDirection(Vector3 eye, Vector3 point, float speed, float gravity)
    {
        var to = point - eye;
        var horizontal = new Vector2(to.X, to.Z).Length();
        if (gravity <= 0f || speed <= 0f || horizontal < 0.01f) return Vector3.Normalize(to);
        var v2 = speed * speed;
        var root = v2 * v2 - gravity * (gravity * horizontal * horizontal + 2f * to.Y * v2);
        var angle = root < 0f ? MathF.PI / 4f : MathF.Atan((v2 - MathF.Sqrt(root)) / (gravity * horizontal));
        var flat = Vector3.Normalize(new Vector3(to.X, 0, to.Z));
        return Vector3.Normalize(flat * MathF.Cos(angle) + Vector3.UnitY * MathF.Sin(angle));
    }

    private Vector3 Perturb(Vector3 dir, float degrees)
    {
        // Gaussian error around the aim direction.
        double u1 = 1.0 - _random.NextDouble(), u2 = _random.NextDouble();
        var magnitude = (float)(Math.Sqrt(-2.0 * Math.Log(u1)) * degrees * Math.PI / 180.0 * 0.5);
        var angle = (float)(2 * Math.PI * u2);
        var side = Vector3.Normalize(Vector3.Cross(dir, MathF.Abs(dir.Y) < 0.99f ? Vector3.UnitY : Vector3.UnitX));
        var upward = Vector3.Cross(side, dir);
        return Vector3.Normalize(dir + (side * MathF.Cos(angle) + upward * MathF.Sin(angle)) * MathF.Tan(magnitude));
    }

    private static Quaternion LookRotation(Vector3 dir) =>
        Quaternion.CreateFromYawPitchRoll(MathF.Atan2(dir.X, dir.Z), -MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)), 0f);

    // A unit's hit box: its card size around its midpoint.
    private static bool HitsUnit(Unit u, Vector3 a, Vector3 b, float radius, out Vector3 point)
    {
        point = default;
        var size = u.UnitCard?.Size;
        var half = new Vector3((size?.x ?? 1) * 0.5f + radius, (size?.y ?? 2) * 0.5f + radius, (size?.z ?? 1) * 0.5f + radius);
        var centre = u.GetMidpoint();
        // Slab test of segment a->b against the box.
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

    private void ResolveRay(IBotZone zone, BotGrid grid, ulong id, Vector3 origin, Vector3 dir, float range, TeamType team)
    {
        var end = origin + dir * range;
        var blocked = grid.FirstBlocked(origin, end);
        var limit = blocked ?? end;
        Unit? hitUnit = null; var hitPoint = limit; var bestDistance = Vector3.Distance(origin, limit);
        foreach (var u in zone.LivingTargets(team))
        {
            if (!HitsUnit(u, origin, limit, 0f, out var p)) continue;
            var dist = Vector3.Distance(origin, p);
            if (dist < bestDistance) { bestDistance = dist; hitUnit = u; hitPoint = p; }
        }
        if (hitUnit == null && blocked == null) return;   // a miss into the air
        SendHit(zone, id, hitPoint + dir * 0.05f, dir, hitUnit);
    }

    private void SendHit(IBotZone zone, ulong id, Vector3 point, Vector3 dir, Unit? target)
    {
        zone.Hit(NowMs(), id, new HitData
        {
            InsidePoint = point,
            OutsideShift = BlockShift.None,
            Normal = ZoneTransformHelper.ToVector3s(-dir),
            TargetId = target?.Id,
            Crit = false
        });
        if (target != null) Hits++;
    }

    private void TickFlights(IBotZone zone, float dt)
    {
        if (_flights.Count == 0) return;
        var grid = new BotGrid(zone.Map, Team);
        var targets = zone.LivingTargets(Team).ToList();
        for (var i = _flights.Count - 1; i >= 0; i--)
        {
            var f = _flights[i];
            var done = false;
            var steps = Math.Max(1, (int)MathF.Ceiling(dt / 0.02f));
            var h = dt / steps;
            for (var s = 0; s < steps && !done; s++)
            {
                var from = f.Position;
                f.Velocity -= Vector3.UnitY * f.Gravity * h;
                var to = from + f.Velocity * h;
                f.Age += h;
                foreach (var u in targets)
                {
                    if (!HitsUnit(u, from, to, f.Radius, out var p)) continue;
                    zone.Hit(NowMs(), f.ShotId, new HitData { InsidePoint = p, OutsideShift = BlockShift.None,
                        Normal = ZoneTransformHelper.ToVector3s(-Vector3.Normalize(f.Velocity)), TargetId = u.Id, Crit = false });
                    Hits++;
                    done = true;
                    break;
                }
                if (done) break;
                if (grid.FirstBlocked(from, to) is { } wall)
                {
                    zone.Hit(NowMs(), f.ShotId, new HitData { InsidePoint = wall, OutsideShift = BlockShift.None,
                        Normal = ZoneTransformHelper.ToVector3s(-Vector3.Normalize(f.Velocity)), TargetId = null, Crit = false });
                    done = true;
                    break;
                }
                f.Position = to;
                if (f.Age >= f.Timeout || f.Position.Y < -10f || f.Age * 50 > MaxProjectileSteps)
                {
                    if (f.HitOnTimeout)
                        zone.Hit(NowMs(), f.ShotId, new HitData { InsidePoint = f.Position, OutsideShift = BlockShift.None,
                            Normal = Vector3s.Zero, TargetId = null, Crit = false });
                    done = true;
                }
            }
            if (!done) continue;
            zone.DropProjectile(f.ShotId);
            _flights.RemoveAt(i);
        }
    }
}
