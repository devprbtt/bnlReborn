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
    void StartChannel(uint playerId, ChannelData channel);
    void EndChannel(uint playerId);
    IEnumerable<Unit> OwnedUnitProjectiles(uint playerId);   // live projectile units the player's client would fly
    void UnitProjectileHit(uint unitId, HitData hit);
    // Build phase.
    bool BuildAllowed { get; }
    ZonePhaseType Phase { get; }
    CardMatch? Match { get; }
    IEnumerable<Unit> Objectives();                       // every living objective, both teams
    IEnumerable<Unit> OwnedUnits(uint playerId);          // living non-hero units the player owns (devices)
    bool UnitInCell(int x, int y, int z);
    void StartBuild(uint playerId, BuildInfo info);
    void CancelBuild(uint playerId);
    // Dashes.
    void DashChargeStart(uint playerId, byte toolIndex);
    bool? DashChargeEnd(uint playerId, byte toolIndex);   // null: refused; else whether it was a maximum charge
    bool DashCast(uint playerId, byte toolIndex);         // false when the zone refused it (nothing paid)
    void DashHit(uint playerId, byte toolIndex, HitData hit);
    // Knockback, pulls, slips and bounce pads, applied by the zone as the hero's client would.
    bool ForcedMotion(uint playerId, float dt, Vector3s rotation);   // true: the zone moved the hero this tick
    void TouchPads(uint playerId, Vector3 velocity);
    void ResetMotion(uint playerId);
    // Abilities: ready (a charge, a behaviour, its device requirement met, not disabled, no trigger held) and cast
    // through the zone's ability request; true when the zone accepted it (a charge spent or a trigger toggled).
    bool AbilityReady(uint playerId);
    bool CastAbility(uint playerId, AbilityCastData cast);
}

// A hero played by the server. Weapon modes are chosen with the hero profile rules (the same scoring as the
// client bot harness: distance bands, weights, health thresholds, hysteresis); the bot moves on planned routes at
// the hero's run speed and fires through casts, projectiles it simulates itself, and hits.
public sealed class ServerBot
{
    private const float DecideEvery = 0.2f, ReplanEvery = 1.5f, SwitchMargin = 1.2f, GearHold = 1.5f;
    // Aim: a reaction delay after acquiring a target, then BotAim (a drifting human-fitted crosshair error plus the
    // client's own cone, bloom and scatter).
    public const float ReactionSeconds = 0.35f;
    private const float Gravity = 9.81f, JumpSpeed = 6f, FallSpeed = 12f, MinReplan = 0.5f;
    private const int MaxProjectileSteps = 400;

    public uint PlayerId { get; }
    public Key Hero { get; }
    public TeamType Team { get; }
    public string Name { get; }

    // Counters for tests and logs.
    public int Shots, Hits, Moves, Plans, GearSwitches, Reloads, Channels, AllyHits, Pulses, Orbs, Dashes, DashHits, DashTries, DashRefused, Reactions, Shoved, Teleports;
    public bool Sprinting { get; private set; }
    public string LastMode { get; private set; } = "idle";
    // Tick failures, kept by the zone for log rate limiting.
    public int Failures, ConsecutiveFailures;
    public long LastFailureLog;

    private sealed class Choice
    {
        public int Gear; public byte Tool; public BotProfileRule Rule = null!; public Unit? Target; public float Score;
        public string Label = "";
    }

    private sealed class Flight
    {
        public ulong ShotId; public Vector3 Position; public Vector3 Velocity; public float Gravity; public float Age;
        public float Timeout; public bool HitOnTimeout; public float Radius; public bool Allies;
    }

    private readonly Random _random;
    private readonly List<Flight> _flights = [];

    // A projectile unit (the Genie's heal orb) the bot flies as the caster's client would (UnitProjectileMovement).
    private sealed class Orb
    {
        public uint UnitId; public Vector3 Position, Direction; public float InitSpeed, Age; public bool Done;
    }
    private readonly Dictionary<uint, Orb> _orbs = new();
    private readonly Queue<(Vector3 Dir, float Speed, float At)> _orbLaunches = new();
    private Choice? _current;
    private float _clock, _nextDecision, _nextShot, _gearChosenAt, _reloadDone, _nextPlan, _strafeFlip, _acquiredAt, _lastPlan = -10f;
    private Unit? _acquired, _healGoal;
    // Who last shot the bot: an enemy that damaged it within ThreatWindow. After the reaction delay the bot turns to
    // it, prefers it as a target, and when it cannot see it walks to where it can.
    private const float ThreatWindow = 2f, ThreatMemory = 5f, ThreatBonus = 0.5f;
    private Unit? _threat;
    private float _threatSince, _threatUntil;
    private BotProfileRule? _healRule;
    private readonly BotAimTracker _aim = new();

    // A dash in progress (ToolLogicDash + PlayerMovementDash): charging until ChargeUntil, then flying along
    // Direction at Speed until FlyUntil or the first unit or block within 2 m ahead of the eye.
    private sealed class DashRun
    {
        public byte Tool; public Unit? Target; public float ChargeUntil, FlyUntil, Speed; public bool Flying, HitWithoutCollision;
        public Vector3 Direction;
    }
    private DashRun? _dash;
    private Vector3 _dashFrom;
    public Action<string>? OnEvent { get; set; }
    public BotBuilder Builder { get; } = new();
    private ZonePhaseType? _buildPhase;
    private Vector3? _forcedGoal, _forcedFace;
    private float _forcedSight;
    private bool _forced;
    private readonly BotBloom _bloom = new();
    private bool _reloading, _strafeRight;
    private List<BotGrid.Waypoint> _path = [];
    private int _wp;
    private Vector3 _pathGoal;
    private Vector3 _velocity;
    private float _yaw, _pitch;
    private Vector3? _lastPosition;
    // Follow-up gear after a close opener (BotProfileRule.FollowUp), and when it last had something to fire at.
    private string _followGear = "", _openerGear = "";
    private float _openerBelow;
    private Unit? _followTarget;
    private float _followUntil, _lastBusy;
    private const float FollowSeconds = 4f, HomeGearAfter = 1.5f;
    public int FollowUps, Scoped;
    // Abilities and mid-match building.
    private float _nextAbility, _nextMidBuild = 20f;
    private bool _midBuild;
    public int AbilityUses, AbilityRefused, MidBuilds;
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
        TickOrbs(zone, dt);
        var me = zone.PlayerUnit(PlayerId);
        if (me == null || me.IsDead || !me.IsActive)
        {
            _current = null; _path.Clear(); _reloading = false; _aim.Clear(); _dash = null; _threat = null; Sprinting = false; _lastPosition = null; LastMode = "dead";
            zone.ResetMotion(PlayerId);
            if (me?.CurrentChannelData != null) zone.EndChannel(PlayerId);
            return;
        }
        var grid = new BotGrid(zone.Map, Team);

        // A dash owns the hero's movement until it ends.
        if (_dash != null) { TickDash(zone, me, grid, dt); return; }

        // A portal, recall or teleport moved the hero: the old route starts somewhere else now.
        if (_lastPosition is { } last && Vector3.Distance(last, me.Transform.Position) > 4f) { _path.Clear(); _wp = 0; Teleports++; }

        // Build phase: the builder plans once per build phase and drives movement; nothing to fight yet.
        if (zone.BuildAllowed)
        {
            if (_buildPhase != zone.Phase) { _buildPhase = zone.Phase; Builder.Reset(); }
            if (!Builder.Planned) Builder.Plan(zone, me, grid, PlayerId);
            (_forcedGoal, _forcedFace, _forcedSight) = Builder.Tick(zone, me, grid, PlayerId, _clock);
            _current = null; _healGoal = null; _forced = true;
            if (zone.ForcedMotion(PlayerId, dt, BotRotation(_yaw, _pitch))) { Shoved++; _path.Clear(); _wp = 0; }
            else Steer(zone, me, grid, dt, null);
            _forced = false;
            _lastPosition = me.Transform.Position;
            return;
        }
        if (_buildPhase != null)
        {
            _buildPhase = null;
            if (me.CurrentBuildInfo != null) zone.CancelBuild(PlayerId);
        }

        NoteThreat(me);
        if (_clock >= _nextDecision)
        {
            _nextDecision = _clock + DecideEvery;
            Decide(zone, me, grid);
            TryAbility(zone, me, grid);
        }
        // Mid-match building: with nothing to fight near its own objective, put back missing support devices.
        if (MidMatchBuild(zone, me, grid, dt)) return;
        var target = _current?.Target;
        if (target != null && (target.IsDead || !target.IsActive)) { _current = null; target = null; }

        // Back to the primary weapon once there has been nothing to fire at for a moment (a sniper after its revolver).
        if (_current != null) _lastBusy = _clock;
        else if (_clock - _lastBusy > HomeGearAfter && !_reloading && me.Gears.Count > 1 && CurrentGearIndex(me) > 1 &&
                 (me.Gears[1].GetTool(0)?.IsEnoughAmmoToUse() == true || me.Gears[1].IsPossibleToReload()))
        {
            zone.SwitchGear(PlayerId, me.Gears[1].Key); GearSwitches++; _lastBusy = _clock;
        }
        // Knockback, a pull, a slip or a bounce pad moves the hero; it keeps aiming and firing meanwhile.
        if (zone.ForcedMotion(PlayerId, dt, FaceRotation(me, target)))
        {
            Shoved++; _velocity = Vector3.Zero; Sprinting = false; _path.Clear(); _wp = 0;
            LastMode = "shoved" + (_current != null ? " " + _current.Label : "");
        }
        else Steer(zone, me, grid, dt, target);
        _lastPosition = me.Transform.Position;
        _bloom.Update(me.CurrentGear?.Card.ConeOfFire, _clock, dt, Horizontal(_velocity) > 1f, false);
        if (target != null)
        {
            var d = Vector3.Distance(Eye(me), target.GetMidpoint());
            _aim.Update(_random, AimProfile.Human, target, AimProfile.Human.Sigma(d, Horizontal(_velocity) > 1f, IsMoving(target)), dt);
        }
        else _aim.Clear();
        // A channel stays on only while the bot still wants that tool on that target.
        if (me.CurrentChannelData is { } channel &&
            (_current == null || !zone.CombatAllowed || me.IsBuff(BuffType.Disarm) || CurrentGearIndex(me) != _current.Gear ||
             channel.ToolIndex != _current.Tool || channel.TargetUnit != _current.Target?.Id))
            zone.EndChannel(PlayerId);
        if (_current != null && zone.CombatAllowed && !me.IsBuff(BuffType.Disarm)) Fire(zone, me, grid);
    }

    // Unit.RecentDamagers sets an attacker's assist expiry on every hit, so an expiry that moved forward since the
    // last tick is a new hit, timed on the bot's own clock. The latest living enemy hit within ThreatWindow counts.
    private readonly Dictionary<Unit, DateTimeOffset> _seenHits = new();
    private readonly Dictionary<Unit, float> _hitAt = new();

    private void NoteThreat(Unit me)
    {
        foreach (var (attacker, expiry) in me.RecentDamagers)
        {
            if (_seenHits.TryGetValue(attacker, out var seen) && seen >= expiry) continue;
            _seenHits[attacker] = expiry;
            _hitAt[attacker] = _clock;
        }
        Unit? latest = null; var latestAt = float.MinValue;
        foreach (var (attacker, at) in _hitAt)
        {
            if (_clock - at > ThreatWindow || attacker.IsDead || !attacker.IsActive || attacker.Team == Team || attacker.Id == me.Id) continue;
            if (at > latestAt) { latestAt = at; latest = attacker; }
        }
        if (latest != null)
        {
            if (latest != _threat) { _threat = latest; _threatSince = latestAt; Reactions++; }
            _threatUntil = latestAt + ThreatMemory;
        }
        else if (_threat != null && (_clock > _threatUntil || _threat.IsDead || !_threat.IsActive)) _threat = null;
        if (_hitAt.Count > 32)
            foreach (var old in _hitAt.Where(h => _clock - h.Value > ThreatMemory).Select(h => h.Key).ToList()) { _hitAt.Remove(old); _seenHits.Remove(old); }
    }

    // How close a reacting bot gets to an attacker it can see: inside its longest attack rule's best range.
    private static float AttackReach(Unit me)
    {
        var reach = 0f;
        for (var g = 1; g < me.Gears.Count && g <= 2; g++)
        for (byte tool = 0; tool < 2; tool++)
            foreach (var r in BotProfiles.For(me.Gears[g].Card.Id ?? "", tool))
                if (r.Intent == "attack") reach = Math.Max(reach, Math.Min(r.BestRange, r.Max) * 0.9f);
        return reach > 0f ? reach : 15f;
    }

    // The attacker the bot is reacting to, once its reaction delay has passed.
    private Unit? Threat => _threat != null && _clock - _threatSince >= ReactionSeconds ? _threat : null;

    private static bool IsMoving(Unit u)
    {
        var v = ZoneTransformHelper.ToVector3(u.Transform.LocalVelocity);
        return v.X * v.X + v.Z * v.Z > 1f;   // horizontal: grounded clients report a downward Y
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

    // Modes the server bot can fire today: shots, spin-ups and throws (projectile or hitscan), melee and channels.
    private static bool Executable(Tool? tool) => tool switch
    {
        ToolChannel => true,
        ToolDash => true,
        ToolShot { Bullet: ToolBulletProjectile or ToolBulletHitscan or ToolBulletUnitProjectile } => true,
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
                    var c = Evaluate(rule, me, enemies, allies, eye, grid, defaults, Threat);
                    if (c == null) continue;
                    c.Gear = g; c.Tool = t; c.Label = key + "#" + rule.Fire + "#" + rule.Intent;
                    if (g == CurrentGearIndex(me)) c.Score *= 1.05f;
                    if (FollowingUp(me) && c.Target == _followTarget) c.Score *= key == _followGear ? 3f : 0.3f;
                    else if (BackToOpener(me) && key == _openerGear && c.Target != null &&
                             Vector3.Distance(me.Transform.Position, c.Target.Transform.Position) >= _openerBelow) c.Score *= 3f;
                    if (best == null || c.Score > best.Score) best = c;
                }
            }
        }
        (_healGoal, _healRule) = best == null ? HurtAllyToReach(me, allies, defaults) : (null, null);
        if (best == null) { _current = null; return; }
        if (_current != null && _current.Label == best.Label && _current.Target == best.Target) { _current.Score = best.Score; return; }
        var currentValid = _current != null && _current.Target is { IsDead: false } &&
            RangeFit(_current.Rule, Vector3.Distance(me.Transform.Position, _current.Target.Transform.Position)) > 0f;
        var followSwitch = (FollowingUp(me) && me.Gears[best.Gear].Card.Id == _followGear) ||
                           (BackToOpener(me) && me.Gears[best.Gear].Card.Id == _openerGear);
        if (_openerGear.Length > 0 && me.CurrentGear?.Card.Id == _openerGear && !FollowingUp(me)) _openerGear = "";
        var gearLocked = !followSwitch && _current != null && best.Gear != _current.Gear && _clock - _gearChosenAt < GearHold && currentValid;
        if (currentValid && !followSwitch && (best.Score <= _current!.Score * SwitchMargin || gearLocked)) return;
        if (_current == null || best.Gear != _current.Gear) _gearChosenAt = _clock;
        _current = best;
    }

    // With nothing to do in range, a bot that carries an ally heal walks to the most hurt ally it could heal.
    private static (Unit?, BotProfileRule?) HurtAllyToReach(Unit me, List<Unit> allies, BotProfileDefaults defaults)
    {
        Unit? best = null; BotProfileRule? bestRule = null; var lowest = float.MaxValue;
        for (var g = 1; g < me.Gears.Count && g <= 2; g++)
        for (byte t = 0; t < 2; t++)
        {
            var logic = me.Gears[g].GetTool(t);
            if (logic == null || !Executable(logic.Tool)) continue;
            // Pools such as the caulk gun's only refill from pickups, stations and respawn: an empty tool heals no one.
            if (!logic.IsEnoughAmmoToUse() && !me.Gears[g].IsPossibleToReload()) continue;
            foreach (var rule in BotProfiles.For(me.Gears[g].Card.Id ?? "", t))
            {
                if (rule.Intent is not ("heal_ally" or "heal_area")) continue;
                var below = rule.AllyBelow >= 0f ? rule.AllyBelow : defaults.AllyBelow;
                foreach (var a in allies)
                    if (Fraction(a) < below && Fraction(a) < lowest) { lowest = Fraction(a); best = a; bestRule = rule; }
            }
        }
        return (best, bestRule);
    }

    private static Choice? Evaluate(BotProfileRule r, Unit me, List<Unit> enemies, List<Unit> allies, Vector3 eye, BotGrid grid,
        BotProfileDefaults defaults, Unit? threat = null)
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
                    var score = r.Weight * fit + 0.02f / (1f + d) + (e == threat ? ThreatBonus * r.Weight : 0f);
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
            case "heal_area":
            {
                // A pulse around the bot: worth it for hurt allies inside the radius, and a little for itself.
                if (r.NoEnemyWithin > 0f && nearestEnemy < r.NoEnemyWithin) return null;
                var below = r.AllyBelow >= 0f ? r.AllyBelow : defaults.AllyBelow;
                var selfBelow = r.SelfBelow >= 0f ? r.SelfBelow : defaults.SelfBelow;
                float need = 0f, worst = 1f;
                foreach (var a in allies)
                {
                    var f = Fraction(a);
                    if (f >= below || Vector3.Distance(me.Transform.Position, a.Transform.Position) > r.Max - 0.5f) continue;
                    need += below - f;
                    if (f < worst) { worst = f; c.Target = a; }
                }
                if (Fraction(me) < selfBelow) need += 0.5f * (selfBelow - Fraction(me));
                if (need <= 0f) return null;
                c.Score = r.Weight * (1f + need);
                c.Target ??= me;
                return c;
            }
            default:
                return null;   // aim and skip are not executed by server bots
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
        if (_forced)
        {
            goal = _forcedGoal; goalRadius = 0.6f; sight = _forcedSight; mode = "build";
        }
        else if (target != null && _current != null)
        {
            var d = Vector3.Distance(pos, target.Transform.Position);
            var r = _current.Rule;
            if (r.Intent == "heal_area") { if (target.Id != me.Id && d > r.Max * 0.5f) { goal = target.Transform.Position; goalRadius = r.Max * 0.4f; } mode = "pulse"; }
            else
            {
            var far = r.Intent == "heal_ally" ? Math.Max(r.Min + 0.5f, r.Max * 0.6f) : Math.Max(r.Min + 0.5f, Math.Min(r.BestRange, r.Max) * 0.9f);
            if (d > far) { goal = target.Transform.Position; sight = far; mode = "close"; }
            else if (d < r.Min + 0.3f)
            {
                var away = pos - target.Transform.Position; away.Y = 0;
                goal = pos + (away.LengthSquared() > 0.01f ? Vector3.Normalize(away) : Vector3.UnitX) * 3f; mode = "back";
            }
            else if (r.ScopeAbove > 0f && d >= r.ScopeAbove) mode = "scoped";   // a sniper aiming stands still
            else mode = "strafe";
            }
        }
        else
        {
            // Nothing to fire at: turn on whoever just shot it and get a line on them, else walk to a hurt ally it can
            // heal, else the nearest enemy hero, else the nearest enemy objective.
            if (Threat is { } attacker)
            {
                goal = attacker.Transform.Position; sight = AttackReach(me); mode = "react";
            }
            else if (_healGoal is { IsDead: false } patient && _healRule != null)
            {
                // Into the heal rule's band with a clear line, or back out of it when too close.
                var d = Vector3.Distance(pos, patient.Transform.Position);
                if (d < _healRule.Min + 0.3f)
                {
                    var away = pos - patient.Transform.Position; away.Y = 0;
                    goal = pos + (away.LengthSquared() > 0.01f ? Vector3.Normalize(away) : Vector3.UnitX) * 3f;
                }
                else { goal = patient.Transform.Position; sight = Math.Max(_healRule.Min + 0.5f, _healRule.Max * 0.6f); }
                mode = "to-heal";
            }
            var hunt = goal.HasValue ? null : zone.LivingTargets(Team).OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault()?.Transform.Position
                       ?? zone.EnemyObjectives(Team).OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault()?.Transform.Position;
            if (hunt.HasValue) { goal = hunt; sight = 20f; mode = "hunt"; }
        }
        LastMode = mode + (_current != null ? " " + _current.Label : "");

        // Sprint while travelling with nothing to fire at, facing the way it walks (players cannot fire while sprinting).
        var sprintSpeed = me.PlayerUnitData?.SprintSpeed ?? 0f;
        var firing = target != null && target.Id != me.Id && _current != null;
        var reactBlind = mode == "react" && Threat is { } blindTo && !grid.Visible(Eye(me), blindTo.GetMidpoint());
        var sprint = goal.HasValue && !firing && (mode is "hunt" or "to-heal" || reactBlind) && sprintSpeed > 0f;
        var speed = sprint
            ? MathF.Max(1f, sprintSpeed * MathF.Max(0f, 1f + me.GetBuff(BuffType.SprintSpeed)))
            : MathF.Max(1f, (me.PlayerUnitData?.RunSpeed ?? 3.5f) * MathF.Max(0f, 1f + me.GetBuff(BuffType.RunSpeed)));
        var rooted = me.IsBuff(BuffType.Root) || (me.AbilityTriggered && BotProfiles.Ability(me.AbilityCard?.Id)?.Use == "emplace");
        if (rooted) { sprint = false; goal = null; }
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

        // Never fire standing still: strafe across the target's line, holding the rule's distance band (a scoped
        // sniper is the exception).
        if (firing && !rooted && mode != "scoped" && (mode == "strafe" || wish.LengthSquared() < 0.01f))
            wish = StrafeDirection(grid, pos, target!, _current!.Rule) * speed;
        if (mode == "scoped") { wish = Vector3.Zero; Scoped++; }

        // Horizontal step, refused into blocked cells; vertical follows the next waypoint's floor.
        var next = pos + new Vector3(wish.X, 0, wish.Z) * dt;
        if (!grid.Clear((int)MathF.Floor(next.X), (int)MathF.Floor(pos.Y + 0.1f), (int)MathF.Floor(next.Z)) &&
            !(_wp < _path.Count && _path[_wp].Up))
            next = pos;
        // Feet follow ramp surfaces as well as block tops, up to a block above (a hero placed or landed inside a ramp).
        var floorY = grid.SurfaceAt(next, 1.0f) ?? FloorBelow(grid, next);
        var targetY = !rooted && _wp < _path.Count && _path[_wp].Up && Horizontal(_path[_wp].Position - pos) < 1.6f ? _path[_wp].Position.Y : floorY;
        var y = pos.Y;
        if (targetY > y) y = Math.Min(targetY, y + JumpSpeed * dt);
        else if (targetY < y) y = Math.Max(targetY, y - FallSpeed * dt);
        next.Y = y;
        _velocity = (next - pos) / Math.Max(dt, 0.001f);

        // Face the target while fighting, else the way it walks.
        var face = _forced && _forcedFace is { } buildFace ? buildFace - Eye(me)
            : target != null && target.Id != me.Id ? target.GetMidpoint() - Eye(me)
            : mode == "react" && !reactBlind && Threat is { } shooter ? shooter.GetMidpoint() - Eye(me)
            : new Vector3(_velocity.X, 0, _velocity.Z);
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
            Rotation = BotRotation(_yaw, _pitch),
            LocalVelocity = ZoneTransformHelper.ToVector3s(local),
            IsJump = targetY > pos.Y + 0.05f,
            IsSprint = sprint && Horizontal(_velocity) > 0.5f
        };
        Sprinting = transform.IsSprint;
        zone.Move(me.Id, NowMs(), transform);
        Moves++;
        zone.TouchPads(PlayerId, _velocity);
    }

    // A strafe step across the line to the target, leaning in or out to stay inside the rule's band; flips side when
    // the way is blocked or would drop more than one block.
    private Vector3 StrafeDirection(BotGrid grid, Vector3 pos, Unit target, BotProfileRule rule)
    {
        if (_clock >= _strafeFlip) { _strafeRight = !_strafeRight; _strafeFlip = _clock + 0.8f + (float)_random.NextDouble(); }
        var to = target.Transform.Position - pos; to.Y = 0;
        if (to.LengthSquared() < 0.01f) to = Vector3.UnitZ;
        var d = to.Length();
        var n = to / d;
        var side = new Vector3(n.Z, 0, -n.X);
        var lean = d > Math.Min(rule.BestRange, rule.Max) * 0.9f ? 0.5f : d < rule.Min + 1.5f ? -0.6f : 0f;
        foreach (var s in _strafeRight ? new[] { 1f, -1f } : new[] { -1f, 1f })
        {
            var dir = Vector3.Normalize(side * s + n * lean);
            if (Walkable(grid, pos + dir * 0.7f)) { _strafeRight = s > 0; return dir; }
        }
        foreach (var dir in new[] { n * MathF.Sign(lean == 0f ? -1f : lean), -n * MathF.Sign(lean == 0f ? -1f : lean) })
            if (Walkable(grid, pos + dir * 0.7f)) return dir;
        return Vector3.Zero;
    }

    private static bool Walkable(BotGrid grid, Vector3 at)
    {
        int x = (int)MathF.Floor(at.X), y = (int)MathF.Floor(at.Y + 0.1f), z = (int)MathF.Floor(at.Z);
        if (!grid.Clear(x, y, z) || !grid.Clear(x, y + 1, z)) return false;
        return grid.Supports(x, y - 1, z) || (grid.Clear(x, y - 1, z) && grid.Supports(x, y - 2, z));
    }

    // After a follow-up, back to the opener (the sniper) once the fight is at its range again.
    private bool BackToOpener(Unit me) => _openerGear.Length > 0 && !FollowingUp(me) && me.CurrentGear?.Card.Id != _openerGear;

    private bool FollowingUp(Unit me) =>
        _clock < _followUntil && _followTarget is { IsDead: false, IsActive: true } t &&
        Vector3.Distance(me.Transform.Position, t.Transform.Position) < 25f;

    private static float FloorBelow(BotGrid grid, Vector3 at)
    {
        int x = (int)MathF.Floor(at.X), z = (int)MathF.Floor(at.Z), y = (int)MathF.Floor(at.Y + 0.1f);
        for (var d = 0; d <= 6; d++)
            if (grid.Supports(x, y - d - 1, z) && grid.Clear(x, y - d, z)) return y - d;
        return float.NegativeInfinity;   // nothing within reach below: keep falling, never hover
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
        if (logic?.Tool is ToolChannel channelTool && c.Target != null) { FireChannel(zone, me, grid, c, logic, channelTool); return; }
        if (logic?.Tool is ToolDash dashTool && c.Target != null)
        {
            if (_clock < _nextShot || _clock - _acquiredAt < ReactionSeconds || !logic.IsEnoughAmmoToUse()) return;
            StartDash(zone, me, grid, c, dashTool);
            return;
        }
        if (logic?.Tool == null || c.Target == null || _clock < _nextShot || _clock - _acquiredAt < ReactionSeconds) return;
        if (!logic.IsEnoughAmmoToUse())
        {
            if (gear.IsPossibleToReload()) { zone.StartReload(PlayerId); _reloading = true; _reloadDone = _clock + gear.GetReloadTime(); }
            return;
        }
        var eye = Eye(me);
        var aimPoint = c.Target.GetMidpoint();
        var tool = logic.Tool;
        if (tool is ToolShot { Range: <= 0f, Bullet: ToolBulletHitscan } pulse)
        {
            // Range-0 hitscan (Trondson's staff pulse): the client's ray ends at the camera, so the hit is reported
            // there and the hit effect applies around the hero.
            var pulseId = NewShotId();
            var forward = Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromYawPitchRoll(_yaw, 0f, 0f));
            zone.Cast(PlayerId, new CastData { ToolIndex = c.Tool, ShotPos = eye, Shots = [new ShotData { ShotId = pulseId, TargetPos = eye }] });
            Shots++; Pulses++;
            SendHit(zone, pulseId, eye, forward, null);
            _nextShot = _clock + Math.Max(0.5f, (pulse.Timing?.PreAttackTime ?? 0f) + (pulse.Timing?.AttackTime ?? 0f));
            return;
        }
        var (speed, gravity, projectileKey, timeout, hitOnTimeout, radius) = Ballistics(tool);
        var range = tool switch { ToolShot s => s.Range, ToolSpinup s => s.Range, ToolMelee m => m.Range, _ => 40f };
        if (range > 0 && Vector3.Distance(eye, aimPoint) > range + 1.5f && tool is not ToolThrow) return;

        // The target as a player would see it, partly led over the flight time; then the crosshair error and the
        // gun's spread (BotAim.Fire).
        {
            var v = ZoneTransformHelper.ToVector3(c.Target.Transform.LocalVelocity);
            var world = Vector3.Transform(v, ZoneTransformHelper.ToQuaternion(c.Target.Transform.Rotation));
            world.Y = 0f;   // grounded clients report a downward Y; aim on the ground plane
            var flight = speed > 0f && projectileKey != null ? Vector3.Distance(eye, aimPoint) / speed : 0f;
            aimPoint = AimProfile.Human.AimPoint(aimPoint, world, flight);
        }
        var bullets = tool switch { ToolShot s => s.Bullets, ToolSpinup s => s.Bullets, ToolThrow t => t.Bullets, _ => null };
        var bloomPerShot = tool switch { ToolShot s => s.Bloom, ToolSpinup s => s.Bloom, ToolThrow t => t.Bloom, _ => null } ?? 0f;
        var dirs = BotAim.Fire(_random, AimProfile.Human, AimDirection(eye, aimPoint, speed, gravity), _aim, _bloom, gear.Card.ConeOfFire,
            bloomPerShot, bullets, Vector3.Distance(eye, aimPoint), _clock, tool is ToolMelee);
        if (dirs == null) return;   // letting the bloom settle
        var allies = c.Rule.Intent == "heal_ally";
        if (tool is ToolShot { Bullet: ToolBulletUnitProjectile unitBullet } orbShot)
        {
            // The server creates the projectile unit from the cast; the bot then flies it (TickOrbs).
            zone.Cast(PlayerId, new CastData
            {
                ToolIndex = c.Tool, ShotPos = eye, UnitProjectileSpeed = unitBullet.MinSpeed,
                Shots = [new ShotData { ShotId = NewShotId(), TargetPos = eye + dirs[0] * 100f }]
            });
            _orbLaunches.Enqueue((dirs[0], unitBullet.MinSpeed, _clock));
            Shots++;
            _nextShot = _clock + Math.Max(0.3f, (orbShot.Timing?.PreAttackTime ?? 0f) + (orbShot.Timing?.AttackTime ?? 0.5f));
            return;
        }
        var cast = new CastData { ToolIndex = c.Tool, ShotPos = eye, Shots = [] };
        var ids = new List<(ulong Id, Vector3 Dir)>();
        foreach (var dir in dirs)
        {
            var id = NewShotId();
            ids.Add((id, dir));
            cast.Shots.Add(new ShotData { ShotId = id, TargetPos = eye + dir * Math.Max(range, 10f) });
        }
        zone.Cast(PlayerId, cast);
        Shots++;
        if (c.Rule.FollowUp.Length > 0 && Vector3.Distance(eye, c.Target.GetMidpoint()) < c.Rule.FollowUpBelow)
        {
            _followGear = c.Rule.FollowUp; _followTarget = c.Target; _followUntil = _clock + FollowSeconds; FollowUps++;
            _openerGear = gear.Card.Id ?? ""; _openerBelow = c.Rule.FollowUpBelow;
            _nextDecision = _clock;   // switch right after the opener
        }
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
                ResolveRay(zone, grid, id, eye, dir, Math.Max(range, 10f), me, allies);
                continue;
            }
            zone.CreateProjectile(id, new ProjectileInfo
            {
                ProjectileKey = projectileKey.Value,
                Transform = new ZoneTransform { Position = eye, Rotation = LookEuler(dir) },
                Speed = speed, OwnerUnitId = me.Id, OwnerTeam = me.Team
            });
            _flights.Add(new Flight { ShotId = id, Position = eye, Velocity = dir * speed, Gravity = gravity, Timeout = timeout,
                HitOnTimeout = hitOnTimeout, Radius = radius, Allies = allies });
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

    // Abilities ---------------------------------------------------------------------------------------------------

    private void TryAbility(IBotZone zone, Unit me, BotGrid grid)
    {
        if (me.AbilityCard is not { Behavior: not null } card || BotProfiles.Ability(card.Id) is not { } rule) return;
        var eye = Eye(me);
        var target = _current?.Rule.Intent == "attack" ? _current.Target : null;
        var d = target == null ? float.MaxValue : Vector3.Distance(eye, target.GetMidpoint());
        if (me.AbilityTriggered)
        {
            // A held trigger (Roly's emplacement) is released once the fight is over; the use spacing does not apply.
            if (rule.Use == "emplace" && target == null && _clock - _lastBusy > 1.5f) CastAbility(zone, me, card, null, eye);
            return;
        }
        if (_clock < _nextAbility || !zone.CombatAllowed || me.IsBuff(BuffType.Disarm)) return;
        if (!zone.AbilityReady(PlayerId)) return;
        var pos = me.Transform.Position;
        var use = rule.Use switch
        {
            "attack" => target != null && d >= rule.Min && d <= rule.Max && grid.Visible(eye, target.GetMidpoint()),
            "close" => zone.LivingTargets(Team).Any(e => e.PlayerId != null && Vector3.Distance(pos, e.Transform.Position) <= rule.Max &&
                                                         grid.Visible(eye, e.GetMidpoint())),
            "fight" => target != null && d <= rule.Max,
            "heal" => zone.LivingHeroes().Any(a => a.Team == Team && a.Id != me.Id && Fraction(a) < rule.Below &&
                                                   Vector3.Distance(pos, a.Transform.Position) <= rule.Max) ||
                      (rule.Self && Fraction(me) < rule.Below),
            "escape" => (target != null || Threat != null) && Fraction(me) < rule.Below,
            "emplace" => target != null && d >= rule.Min && d <= rule.Max,
            _ => false
        };
        if (use) CastAbility(zone, me, card, target, eye);
    }

    private void CastAbility(IBotZone zone, Unit me, CardAbility card, Unit? target, Vector3 eye)
    {
        _nextAbility = _clock + 1f;
        var cast = new AbilityCastData { AbilityKey = card.Key, ShotPos = eye };
        var application = (card.Behavior as AbilityBehaviorCast)?.Application;
        Vector3 dir = Vector3.Zero; ulong shotId = 0;
        float speed = 0f, gravity = 0f, timeout = 5f, radius = 0.1f; var hitOnTimeout = false; Key? projectile = null;
        if (application is AbilityApplicationProjectile or AbilityApplicationHitscan or AbilityApplicationUnitProjectile)
        {
            if (target == null) return;
            if (application is AbilityApplicationProjectile ap)
                (speed, gravity, projectile, timeout, hitOnTimeout, radius) = ProjectileBallistics(ap.ProjectileKey, ap.Speed);
            if (application is AbilityApplicationUnitProjectile au) speed = au.Speed;
            var point = target.GetMidpoint();
            var v = ZoneTransformHelper.ToVector3(target.Transform.LocalVelocity);
            var world = Vector3.Transform(v, ZoneTransformHelper.ToQuaternion(target.Transform.Rotation)); world.Y = 0f;
            if (speed > 0f) point = AimProfile.Human.AimPoint(point, world, Vector3.Distance(eye, point) / speed);
            dir = AimDirection(eye, point, speed, gravity);
            // A thrower's hand is not a crosshair: a couple of degrees of error.
            dir = Vector3.Normalize(dir + new Vector3((float)_random.NextDouble() - 0.5f, (float)_random.NextDouble() - 0.5f,
                (float)_random.NextDouble() - 0.5f) * 0.06f);
            shotId = NewShotId();
            cast.Shots = [new ShotData { ShotId = shotId, TargetPos = eye + dir * Math.Max(10f, Vector3.Distance(eye, point)) }];
        }
        if (!zone.CastAbility(PlayerId, cast)) { AbilityRefused++; _nextAbility = _clock + 3f; return; }
        AbilityUses++;
        _nextAbility = _clock + 5f;   // spaced like a player's, even with charges left (three grenades in a row is a bot tell)
        OnEvent?.Invoke($"ability {card.Id}" + (target != null ? $" at {target.Id}" : ""));
        switch (application)
        {
            case AbilityApplicationProjectile when projectile != null:
                zone.CreateProjectile(shotId, new ProjectileInfo
                {
                    ProjectileKey = projectile.Value, Transform = new ZoneTransform { Position = eye, Rotation = LookEuler(dir) },
                    Speed = speed, OwnerUnitId = me.Id, OwnerTeam = me.Team
                });
                _flights.Add(new Flight { ShotId = shotId, Position = eye, Velocity = dir * speed, Gravity = gravity, Timeout = timeout,
                    HitOnTimeout = hitOnTimeout, Radius = radius });
                break;
            case AbilityApplicationHitscan hitscan:
                ResolveRay(zone, new BotGrid(zone.Map, Team), shotId, eye, dir, Math.Max(hitscan.Range, 10f), me, false);
                break;
            case AbilityApplicationUnitProjectile au:
                _orbLaunches.Enqueue((dir, au.Speed, _clock));
                break;
        }
    }

    private static (float Speed, float Gravity, Key? Projectile, float Timeout, bool HitOnTimeout, float Radius) ProjectileBallistics(Key key, float speed)
    {
        var card = Databases.Catalogue.GetCard<CardProjectile>(key);
        var gravity = card?.Behaviour switch { ProjectileBehaviourGrenade => Gravity, ProjectileBehaviourRocket rocket => rocket.Gravity ?? 0f, _ => 0f };
        var radius = card?.Behaviour switch { ProjectileBehaviourGrenade g => g.TriggerRadius, ProjectileBehaviourRocket r => r.TriggerRadius, _ => 0.1f };
        return (Math.Max(1f, speed), gravity, key, card?.Behaviour?.Timeout ?? 5f, card?.Behaviour?.HitOnTimeout ?? false, radius);
    }

    // Mid-match building ----------------------------------------------------------------------------------------

    // Every MidBuildEvery seconds, with nothing to fight and within MidBuildRange of its own nearest objective, the
    // bot plans the support devices it is missing (turrets, stations, mortars, nests) and builds them; a target or an
    // attacker ends it.
    private const float MidBuildEvery = 30f, MidBuildRange = 35f;

    private bool MidMatchBuild(IBotZone zone, Unit me, BotGrid grid, float dt)
    {
        if (_midBuild)
        {
            if (_current != null || Threat != null || Builder.Done)
            {
                if (me.CurrentBuildInfo != null) zone.CancelBuild(PlayerId);
                _midBuild = false; _nextMidBuild = _clock + MidBuildEvery;
                return false;
            }
            (_forcedGoal, _forcedFace, _forcedSight) = Builder.Tick(zone, me, grid, PlayerId, _clock);
            _forced = true;
            if (zone.ForcedMotion(PlayerId, dt, BotRotation(_yaw, _pitch))) Shoved++;
            else Steer(zone, me, grid, dt, null);
            _forced = false;
            _lastPosition = me.Transform.Position;
            LastMode = "build (match)";
            return true;
        }
        if (_clock < _nextMidBuild || _current != null || Threat != null || !zone.CombatAllowed) return false;
        _nextMidBuild = _clock + MidBuildEvery;
        var own = zone.Objectives().Where(o => o.Team == Team).OrderBy(o => Vector3.Distance(me.Transform.Position, o.Transform.Position)).FirstOrDefault();
        if (own == null || Vector3.Distance(me.Transform.Position, own.Transform.Position) > MidBuildRange) return false;
        Builder.Reset();
        Builder.Plan(zone, me, grid, PlayerId, supportOnly: true);
        if (Builder.Done) return false;
        _midBuild = true; MidBuilds++;
        return false;
    }

    // Facing while something else moves the hero: the target, else the attacker it is reacting to, else unchanged.
    private Vector3s FaceRotation(Unit me, Unit? target)
    {
        var at = target != null && target.Id != me.Id ? target : Threat;
        if (at != null)
        {
            var face = at.GetMidpoint() - Eye(me);
            if (face.LengthSquared() > 0.0001f)
            {
                _yaw = MathF.Atan2(face.X, face.Z);
                _pitch = -MathF.Atan2(face.Y, new Vector2(face.X, face.Z).Length());
            }
        }
        return BotRotation(_yaw, _pitch);
    }

    // Rotations go to clients as Unity Euler angles (x pitch, y yaw; ZoneTransformHelper.ToQuaternion on the client is
    // Quaternion.Euler). ZoneTransformHelper.ToVector3s(Quaternion) uses roll-pitch-yaw on X-Y-Z instead and mirrors
    // any heading more than 90 degrees from +Z, so bots facing that way were seen shooting sideways or backwards.
    public static Vector3s BotRotation(float yaw, float pitch) => new(
        ZoneTransformHelper.PackToShort(float.RadiansToDegrees(pitch)),
        ZoneTransformHelper.PackToShort(float.RadiansToDegrees(yaw)), (short)0);

    private static Vector3s LookEuler(Vector3 dir) =>
        BotRotation(MathF.Atan2(dir.X, dir.Z), -MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)));


    // A unit's hit box: its card size around its midpoint.
    private static bool HitsUnit(Unit u, Vector3 a, Vector3 b, float radius, out Vector3 point)
    {
        var size = u.UnitCard?.Size;
        var half = new Vector3((size?.x ?? 1) * 0.5f + radius, (size?.y ?? 2) * 0.5f + radius, (size?.z ?? 1) * 0.5f + radius);
        return BotAim.SegmentHitsBox(a, b, u.GetMidpoint(), half, out point);
    }

    // What a shot can strike: enemy heroes and practice targets, plus allied heroes (never the bot itself) for heals.
    private IEnumerable<Unit> ShotTargets(IBotZone zone, bool allies) =>
        allies ? zone.LivingTargets(Team).Concat(zone.LivingHeroes().Where(u => u.Team == Team && u.PlayerId != PlayerId))
               : zone.LivingTargets(Team);

    private void CountHit(Unit? target)
    {
        if (target == null) return;
        if (target.Team == Team) AllyHits++; else Hits++;
    }

    private void ResolveRay(IBotZone zone, BotGrid grid, ulong id, Vector3 origin, Vector3 dir, float range, Unit me, bool allies)
    {
        var end = origin + dir * range;
        var blocked = grid.FirstBlocked(origin, end);
        var limit = blocked ?? end;
        Unit? hitUnit = null; var hitPoint = limit; var bestDistance = Vector3.Distance(origin, limit);
        foreach (var u in ShotTargets(zone, allies))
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
        CountHit(target);
    }

    // Dashes (Boxer's Blitz, Roly's booster): charge long enough for the far dash when the target is beyond the
    // short one, then fly at the target as the client's PlayerMovementDash does.
    private void StartDash(IBotZone zone, Unit me, BotGrid grid, Choice c, ToolDash tool)
    {
        var target = c.Target!;
        var eye = Eye(me);
        var distance = Vector3.Distance(me.Transform.Position, target.Transform.Position);
        if (me.IsBuff(BuffType.Root) || distance > me.DashDistance(tool.MaxDashDistance) + 1.5f || !grid.Visible(eye, target.GetMidpoint())) return;
        // The dash probe stops on any hero (PlayerMovementDash / RaycastDash: hero triggers of both teams), so like a
        // player the bot dashes only with a clear lane to its target.
        var lane = target.GetMidpoint() with { Y = eye.Y };
        // The flight is level at eye height: a block on that line would end the dash where it starts.
        if (grid.FirstBlockedBody(eye, lane) != null) return;
        if (zone.LivingHeroes().Concat(zone.LivingTargets(Team)).Distinct()
            .Any(u => u.Id != target.Id && u.PlayerId != PlayerId && HitsUnit(u, eye, lane, 0.3f, out _))) return;
        var full = tool.MaxChargeTime > 0f && distance > me.DashDistance(tool.MinDashDistance) + 0.5f;
        zone.DashChargeStart(PlayerId, c.Tool);
        DashTries++;
        _dash = new DashRun
        {
            Tool = c.Tool, Target = target, HitWithoutCollision = tool.HitWithoutCollision,
            ChargeUntil = _clock + (full ? tool.MaxChargeTime + 0.05f : Math.Max(0f, tool.MinChargeTime))
        };
        _nextShot = _clock + 1f;
        TickDash(zone, me, grid, 0f);
    }

    private void TickDash(IBotZone zone, Unit me, BotGrid grid, float dt)
    {
        var d = _dash!;
        var tool = me.CurrentGear?.GetTool(d.Tool)?.Tool as ToolDash;
        if (tool == null) { _dash = null; return; }
        var pos = me.Transform.Position;
        if (!d.Flying)
        {
            // Charging: stand and face the target (the hero may still walk unless the tool roots it).
            if (d.Target is { IsDead: false } t)
            {
                var face = t.GetMidpoint() - Eye(me);
                _yaw = MathF.Atan2(face.X, face.Z);
                _pitch = -MathF.Atan2(face.Y, new Vector2(face.X, face.Z).Length());
            }
            SendMove(zone, me, pos, Vector3.Zero, false, false);
            if (_clock < d.ChargeUntil) return;
            var max = zone.DashChargeEnd(PlayerId, d.Tool);
            if (max == null || !zone.DashCast(PlayerId, d.Tool)) { DashRefused++; _dash = null; return; }
            var distance = me.DashDistance(max.Value ? tool.MaxDashDistance : tool.MinDashDistance);
            var time = Math.Max(0.05f, me.DashTime(max.Value ? tool.MaxDashTime : tool.MinDashTime));
            // The client dashes along the crosshair; the bot's crosshair is on the target, with its aim error.
            var aimAt = d.Target?.GetMidpoint() ?? Eye(me) + Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromYawPitchRoll(_yaw, 0f, 0f));
            var dir = BotAim.Offset(Vector3.Normalize(aimAt - Eye(me)), _aim.Offset);
            dir.Y = 0f;   // along the ground: the bot's movement keeps the hero on the floor
            d.Direction = dir.LengthSquared() > 1e-4f ? Vector3.Normalize(dir) : Vector3.UnitZ;
            d.Speed = distance / time;
            d.FlyUntil = _clock + time;
            d.Flying = true;
            Dashes++;
            _dashFrom = pos;
            OnEvent?.Invoke($"dash {(max.Value ? "max" : "min")} {distance:0.0} m in {time:0.00} s, target at {(d.Target == null ? -1 : Vector3.Distance(pos, d.Target.Transform.Position)):0.0} m");
            return;
        }

        // Flying: the client's RaycastDash probe, 2 m ahead of the eye with a 0.3 m radius, stops at the first
        // unit (not the bot) or block.
        var eye = Eye(me);
        var ahead = eye + d.Direction * 2f;
        Unit? hit = null; var hitPoint = ahead; var best = float.MaxValue;
        foreach (var u in zone.LivingHeroes().Concat(zone.LivingTargets(Team)).Distinct())
        {
            if (u.PlayerId == PlayerId) continue;
            if (!HitsUnit(u, eye, ahead, 0.3f, out var p)) continue;
            var dist = Vector3.Distance(eye, p);
            if (dist < best) { best = dist; hit = u; hitPoint = p; }
        }
        var wall = hit == null ? grid.FirstBlockedBody(eye, ahead) : null;
        if (hit != null || wall != null)
        {
            var point = hit != null ? hitPoint : wall!.Value;
            zone.DashHit(PlayerId, d.Tool, new HitData { InsidePoint = point, OutsideShift = BlockShift.None,
                Normal = ZoneTransformHelper.ToVector3s(-d.Direction), TargetId = hit?.Id, Crit = false });
            if (hit != null) { DashHits++; CountHit(hit); }
            EndDash(zone, me, hit != null ? "hit " + (hit.UnitCard?.Id ?? "unit") : "hit a block");
            return;
        }
        // Like the character controller: slide along a wall (keep the free axis) and climb a one-block step.
        var step = d.Direction * d.Speed * dt;
        bool BodyFits(Vector3 p, float feet) =>
            grid.Clear((int)MathF.Floor(p.X), (int)MathF.Floor(feet + 0.1f), (int)MathF.Floor(p.Z)) &&
            grid.Clear((int)MathF.Floor(p.X), (int)MathF.Floor(feet + 1.1f), (int)MathF.Floor(p.Z));
        Vector3? moved = null;
        foreach (var candidate in new[] { pos + step, pos + new Vector3(step.X, 0, 0), pos + new Vector3(0, 0, step.Z) })
        {
            if (Horizontal(candidate - pos) < Horizontal(step) * 0.3f) continue;
            if (BodyFits(candidate, pos.Y)) { moved = candidate; break; }
            var up = MathF.Floor(pos.Y + 0.1f) + 1f;
            if (BodyFits(candidate, up) && grid.Clear((int)MathF.Floor(pos.X), (int)MathF.Floor(pos.Y + 2.1f), (int)MathF.Floor(pos.Z)))
            { moved = candidate with { Y = up }; break; }
        }
        var blocked = moved == null;
        if (moved is { } next)
        {
            var floor = FloorBelow(grid, next);
            next.Y = floor < next.Y ? Math.Max(floor, next.Y - FallSpeed * dt) : next.Y;
            SendMove(zone, me, next, d.Direction * d.Speed, true, false);
        }
        if (blocked || _clock >= d.FlyUntil)
        {
            if (d.HitWithoutCollision)   // PlayerMovementDash.CreateMissHit: 0.3 m ahead of the camera; the zone treats it as a miss
                zone.DashHit(PlayerId, d.Tool, new HitData { InsidePoint = eye + d.Direction * 0.3f, OutsideShift = BlockShift.None,
                    Normal = ZoneTransformHelper.ToVector3s(-d.Direction * 0.1f), TargetId = null, Crit = false });
            EndDash(zone, me, blocked ? "body blocked" : "time");
        }
    }

    private void EndDash(IBotZone zone, Unit me, string why)
    {
        var target = _dash?.Target;
        OnEvent?.Invoke($"dash ended: {why}; moved {Horizontal(me.Transform.Position - _dashFrom):0.0} m, target now " +
                        $"{(target == null ? -1 : Vector3.Distance(me.Transform.Position, target.Transform.Position)):0.0} m");
        _dash = null;
        SendMove(zone, me, me.Transform.Position, Vector3.Zero, false, false);
        _lastPlan = -10f;   // replan from where the dash ended
    }

    private void SendMove(IBotZone zone, Unit me, Vector3 position, Vector3 velocity, bool dash, bool jump)
    {
        _velocity = velocity;
        var local = Vector3.Transform(velocity, Quaternion.Inverse(Quaternion.CreateFromYawPitchRoll(_yaw, 0f, 0f)));
        zone.Move(me.Id, NowMs(), new ZoneTransform
        {
            Position = position,
            Rotation = BotRotation(_yaw, _pitch),
            LocalVelocity = ZoneTransformHelper.ToVector3s(local),
            IsJump = jump, IsDash = dash
        });
        Moves++;
    }

    // Channels (Tony's caulk gun): start on the target once the reaction delay has passed, and hold while the
    // target stays in the tool's range and sight; the zone applies the pulses and drains ammo, and ends the channel
    // itself when ammo runs out. Tick() ends it when the bot's choice moves on.
    private void FireChannel(IBotZone zone, Unit me, BotGrid grid, Choice c, ToolLogic logic, ToolChannel channel)
    {
        var target = c.Target!;
        var eye = Eye(me);
        var point = target.GetMidpoint();
        var reachable = Vector3.Distance(eye, point) <= channel.Range + 0.6f && grid.Visible(eye, point);
        if (me.CurrentChannelData is { } live && live.ToolIndex == c.Tool && live.TargetUnit == target.Id)
        {
            if (!reachable) zone.EndChannel(PlayerId);
            return;
        }
        if (!reachable || _clock < _nextShot || _clock - _acquiredAt < ReactionSeconds) return;
        if (!logic.IsEnoughAmmoToUse(channel.Ammo?.Rate)) return;
        zone.StartChannel(PlayerId, new ChannelData { ToolIndex = c.Tool, HitPos = point, TargetUnit = target.Id });
        _nextShot = _clock + 0.3f;   // no faster restarts than a player's re-press
        if (me.CurrentChannelData != null) Channels++;
    }

    // UnitProjectileMovement: straight along the launch direction at InitSpeed plus Acceleration x age, capped at
    // MaxSpeed; it stops at the first unit of the team it collides with (never its owner) or at a block, reports
    // UnitProjectileHit there and stays put for the rest of its lifetime (the orb's heal aura does the healing).
    private void TickOrbs(IBotZone zone, float dt)
    {
        var live = zone.OwnedUnitProjectiles(PlayerId).ToList();
        // A launch the zone refused never produces a unit: drop it rather than give its direction to a later orb.
        while (_orbLaunches.Count > 0 && _clock - _orbLaunches.Peek().At > 1f) _orbLaunches.Dequeue();
        foreach (var u in live)
        {
            if (_orbs.ContainsKey(u.Id)) continue;
            var (dir, speed, _) = _orbLaunches.Count > 0 ? _orbLaunches.Dequeue() : (Vector3.UnitZ, 0f, 0f);
            _orbs[u.Id] = new Orb { UnitId = u.Id, Position = u.Transform.Position, Direction = dir, InitSpeed = speed };
            Orbs++;
        }
        foreach (var id in _orbs.Keys.Where(id => live.All(u => u.Id != id)).ToList()) _orbs.Remove(id);
        if (_orbs.Count == 0) { _orbLaunches.Clear(); return; }
        var grid = new BotGrid(zone.Map, Team);
        foreach (var orb in _orbs.Values)
        {
            if (orb.Done) continue;
            var unit = live.First(u => u.Id == orb.UnitId);
            if (unit.ProjectileUnitData is not { } data) { orb.Done = true; continue; }
            if (data.MovementTimeout is { } stopAfter && orb.Age > stopAfter) { orb.Done = true; continue; }
            var speed = Math.Clamp(orb.InitSpeed + data.Acceleration * orb.Age, 0f, data.MaxSpeed);
            orb.Age += dt;
            var from = orb.Position;
            var to = from + orb.Direction * speed * dt;
            Unit? touched = null; var hitPoint = to;
            var candidates = data.CollideWith switch
            {
                RelativeTeamType.Friendly => zone.LivingHeroes().Where(h => h.Team == Team),
                RelativeTeamType.Opponent => zone.LivingTargets(Team),
                _ => zone.LivingHeroes().Concat(zone.LivingTargets(Team)).Distinct()
            };
            foreach (var h in candidates)
            {
                if (h.PlayerId == PlayerId) continue;
                if (HitsUnit(h, from, to, data.TriggerRadius + 0.2f, out var p)) { touched = h; hitPoint = p; break; }
            }
            var wall = touched == null ? grid.FirstBlocked(from, to) : null;
            orb.Position = touched != null ? hitPoint : wall ?? to;
            zone.Move(orb.UnitId, NowMs(), new ZoneTransform { Position = orb.Position, Rotation = LookEuler(orb.Direction) });
            if (touched == null && wall == null) continue;
            zone.UnitProjectileHit(orb.UnitId, new HitData
            {
                InsidePoint = orb.Position, OutsideShift = BlockShift.None,
                Normal = ZoneTransformHelper.ToVector3s(-orb.Direction), TargetId = touched?.Id, Crit = false
            });
            CountHit(touched);
            orb.Done = true;
        }
    }

    private void TickFlights(IBotZone zone, float dt)
    {
        if (_flights.Count == 0) return;
        var grid = new BotGrid(zone.Map, Team);
        var enemies = zone.LivingTargets(Team).ToList();
        var withAllies = enemies.Concat(zone.LivingHeroes().Where(u => u.Team == Team && u.PlayerId != PlayerId)).ToList();
        for (var i = _flights.Count - 1; i >= 0; i--)
        {
            var f = _flights[i];
            var targets = f.Allies ? withAllies : enemies;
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
                    CountHit(u);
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
