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
    // Free-for-all: every living hero but the player's own, and practice targets.
    IEnumerable<Unit> FreeForAllTargets(uint playerId) => LivingHeroes().Where(u => u.PlayerId != playerId);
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
    IEnumerable<Unit> ExposedObjectives(TeamType team);   // the team's living objectives that can be damaged now
    IEnumerable<Unit> TeamDevices(TeamType team);         // living placed devices of the team, any owner
    IEnumerable<Unit> OwnedUnits(uint playerId);          // living non-hero units the player owns (devices)
    bool UnitInCell(int x, int y, int z);
    void StartBuild(uint playerId, BuildInfo info);
    void CancelBuild(uint playerId);
    void ToolFire(uint playerId, byte toolIndex);         // the tool's fire animation on other clients (ZoneEventToolFire)
    void ToolFireLoop(uint playerId, byte toolIndex, bool active);   // a burst's firing loop and spin (ZoneEventToolFireLoop)
    void ToolHold(uint playerId, byte toolIndex, bool active) { }    // a throw being held (ZoneEventToolHold)
    // Dashes.
    void DashChargeStart(uint playerId, byte toolIndex);
    bool? DashChargeEnd(uint playerId, byte toolIndex);   // null: refused; else whether it was a maximum charge
    bool DashCast(uint playerId, byte toolIndex);         // false when the zone refused it (nothing paid)
    void DashHit(uint playerId, byte toolIndex, HitData hit);
    // Knockback, pulls, slips and bounce pads, applied by the zone as the hero's client would.
    // true: the zone moved the hero this tick. airWish: the way the bot holds while a bounce pad has it in the air.
    bool ForcedMotion(uint playerId, float dt, Vector3s rotation, Vector3 airWish);
    void TouchPads(uint playerId, Vector3 velocity);
    void ResetMotion(uint playerId);
    // The Blockbuster: living supply crates (objective health, so only a hero tool's melee breaks them), the pickups
    // lying in the world, and taking one (a client sends Pickup when its hero touches it).
    // The hero's active ability (F): true when the zone accepted the cast.
    bool CastAbility(uint playerId, AbilityCastData cast) => false;
    // The zone's own precondition (ValidateAbility: e.g. Cogwheel's volley needs a mortar of his), checked first so a
    // cast the zone would refuse is never sent.
    bool AbilityReady(uint playerId) => true;
    IEnumerable<Unit> Blockbusters() => [];
    // Units that stop heroes like blocks (cards with block_movement: shield generators, base cubes, debris), plus
    // every objective for sight.
    IEnumerable<Unit> Obstacles() => Objectives();
    // The X positions of the build-phase barriers standing now (none outside Build and Build2).
    IEnumerable<float> Barriers() => [];
    IEnumerable<Unit> Pickups() => [];
    void Pickup(uint playerId, uint pickupId) { }
    // Route search expansions the ticking bot may still use this tick, and what it used. GameZone hands each bot a
    // share of a fixed per-tick zone budget so bot route planning cannot take more than a slice of a core; outside
    // the zone's bot tick (fixtures driving a bot directly) it is unlimited.
    int RouteBudget => int.MaxValue;
    void SpendRoute(int expansions) { }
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
    private int _routeFailures;
    private float _routeFailedUntil;
    private Vector3 _routeFailedGoal;
    public int RouteBackoffs;
    private const int MaxProjectileSteps = 400;

    public uint PlayerId { get; }
    public Key Hero { get; }
    public TeamType Team { get; }
    public string Name { get; }
    // Deathmatch (the waiting arena): every hero is on the Neutral wire team with its own combat side, so every
    // other player is an enemy, the bot's only allies are its own units, and there are no cubes or build phase.
    public bool FreeForAll { get; init; }

    private IEnumerable<Unit> Foes(IBotZone zone) => FreeForAll ? zone.FreeForAllTargets(PlayerId) : zone.LivingTargets(Team);
    private bool IsAlly(Unit u) => FreeForAll ? u.PlayerId == PlayerId || u.OwnerPlayerId == PlayerId : u.Team == Team;
    // Enemy cubes, and Blockbuster crates (Neutral): shots strike and stop at both.
    private IEnumerable<Unit> EnemyCubes(IBotZone zone) => FreeForAll ? [] : zone.EnemyObjectives(Team).Concat(zone.Blockbusters());
    private IEnumerable<Unit> ExposedEnemyCubes(IBotZone zone) => FreeForAll ? [] : zone.ExposedObjectives(EnemyTeam);
    private IEnumerable<Unit> MyDevices(IBotZone zone) => FreeForAll ? zone.OwnedUnits(PlayerId) : zone.TeamDevices(Team);

    // Counters for tests and logs.
    public int Shots, Hits, Moves, Plans, GearSwitches, Reloads, Channels, AllyHits, Pulses, Orbs, Dashes, DashHits, DashTries, DashRefused, Reactions, Shoved, Teleports;
    public int Climbs, Unsticks, ObjectiveShots, StationPlans, ForwardPlans, ChargeShots, Breaches, BreachBombs, Swims;
    private float _stuckFor, _lastUnstick = -10f;
    private Vector3 _heading;   // the way it last walked

    // Launched by a bounce pad it holds the way it was walking (else where it faces), as a player holds forward:
    // the air control carries it off the pad instead of dropping it back on for another bounce.
    private Vector3 AirWish() => _heading != Vector3.Zero ? _heading : new Vector3(MathF.Sin(_yaw), 0f, MathF.Cos(_yaw));
    public bool Sprinting { get; private set; }
    public string LastMode { get; private set; } = "idle";
    // Tick failures, kept by the zone for log rate limiting.
    public int Failures, ConsecutiveFailures;
    public long LastFailureLog;

    private sealed class Choice
    {
        public int Gear; public byte Tool; public BotProfileRule Rule = null!; public Unit? Target; public float Score;
        public string Label = "";
        public Vector3? AimAt;   // a splash shot at a point beside a hidden target instead of the target itself
    }

    private sealed class Flight
    {
        public ulong ShotId; public Vector3 Position; public Vector3 Velocity; public float Gravity; public float Age;
        public float Timeout; public bool HitOnTimeout; public float Radius; public bool Allies;
        public bool Teleport;   // the hit effect moves the caster to where the projectile lands (Juan's smoke bomb)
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
    // The wind-up of the shot being fired (ToolTiming.PreAttackTime, plus a throw's hold): the client sends the fire
    // event, waits, then casts. Counters for the checks: shots with a wind-up, and the hold seconds of throws.
    private (int Gear, byte Tool)? _windup;
    private float _windupEnd;
    private bool _windupHold;
    public int Windups;
    public float LastHold, LastThrowSpeed;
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
    private string _forcedMode = "build";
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
    // The fire loop other clients play a gun's firing (and a gatling's spin) from: on at the start of a burst, off
    // when it ends (ToolLogicShot / ToolLogicSpinup.DoUse). A spin-up tool only shoots once spun up.
    private const float LoopIdle = 0.5f;
    private (int Gear, byte Tool)? _loop;
    private float _spinReady, _loopShot;
    public int FireLoops, ToolFires;

    private void LoopOn(IBotZone zone, int gear, byte tool, Tool spec, bool dig = false)
    {
        if (_loop is { } lp && lp.Gear == gear && lp.Tool == tool) { _loopDig = dig; return; }
        LoopOff(zone);
        zone.ToolFireLoop(PlayerId, tool, true);
        _loop = (gear, tool); FireLoops++; _loopDig = dig;
        _loopShot = _clock;
        _spinReady = _clock + (spec is ToolSpinup s ? s.SpinupTime : 0f);
    }

    private void LoopOff(IBotZone zone)
    {
        if (_loop is not { } lp) return;
        zone.ToolFireLoop(PlayerId, lp.Tool, false);
        _loop = null; _loopDig = false;
    }

    // The active ability (F), from profile rules keyed by the ability card id. The rule's intent says when to cast;
    // the card's application says how (as PlayerActAbilityUse does on a client):
    //   heal_area   (Eliza's Miracle Cure) the bot below selfBelow and in danger, or an ally below allyBelow within
    //               range; a low ally out of range is walked to first (AbilityGoal).
    //   buff_allies (Astarella, Tony, Kira, Trondson) in combat with at least `count` allies within range.
    //   area_attack (Vander, Kreepy, Sweet Science) at least `count` enemy heroes and/or devices (`targets`) within
    //               range; with selfBelow, also when the bot is that low and in danger (Sweet Science's regen).
    //   throw       (Sarge, Yeti, Cogwheel, Nigel, Genie) at the current enemy hero, or the nearest visible one in
    //               combat, else an enemy device when `targets` allows, between min and max.
    //   trigger     (Roly's emplacement) on with an enemy hero in range and sight; off after a quiet spell.
    //   escape      (Juan's vanish) below selfBelow and in danger.
    // In danger: being shot, or an enemy hero within NearbyDanger.
    public const float NearbyDanger = 20f, AbilityWalkTo = 30f, TriggerQuiet = 2.5f;
    public int AbilityCasts, AbilityRefused, AbilityNotReady;
    private Unit? _abilityGoal;
    private float _abilityRange, _nextAbilityTry, _triggerQuietSince = -1f;

    private sealed record AbilityPlan(Vector3 Point, Unit? Target, string Why);

    // The team's tesla coils short of a full charge.
    private List<Unit> Chargeable(IBotZone zone) =>
        MyDevices(zone).Where(u => u.TeslaUnitData != null && u.TeslaCharge != TeslaChargeType.FullSelfCharge).ToList();

    private IEnumerable<Unit> EnemyDevices(IBotZone zone) => FreeForAll ? [] : zone.TeamDevices(EnemyTeam);
    private bool IsFoe(Unit u) => !IsAlly(u) && (u.PlayerId != null || u.IsHeroPracticeTarget);

    private bool InDanger(IBotZone zone, Unit me) =>
        Threat != null || _threat != null ||
        Foes(zone).Any(e => e.PlayerId != null && Vector3.Distance(me.Transform.Position, e.Transform.Position) <= NearbyDanger);

    private bool InCombat(IBotZone zone, Unit me) =>
        InDanger(zone, me) || _current?.Target is { IsDead: false } t && IsFoe(t);

    private void UseAbility(IBotZone zone, Unit me, BotGrid grid)
    {
        _abilityGoal = null;
        if (me.AbilityKey is not { } key || me.AbilityCard is not { Behavior: { } behavior } card) return;
        var id = card.Id ?? "";
        var rules = BotProfiles.For(id, 0);
        if (me.AbilityTriggered)
        {
            // A trigger ability stays on while there is something to use it on; a second cast turns it off.
            var rule = rules.FirstOrDefault(r => r.Intent == "trigger");
            if (rule == null || TriggerPlan(zone, me, grid, rule, true) != null) { _triggerQuietSince = -1f; return; }
            if (_triggerQuietSince < 0f) _triggerQuietSince = _clock;
            if (_clock - _triggerQuietSince < TriggerQuiet || _clock < _nextAbilityTry) return;
            _nextAbilityTry = _clock + 1f;
            if (zone.CastAbility(PlayerId, CastData(key, Eye(me), NewShotId(), me.Transform.Position)))
                OnEvent?.Invoke($"ability {id}: off");
            return;
        }
        _triggerQuietSince = -1f;
        if (me.AbilityCharges <= 0 || me.IsBuff(BuffType.Disabled) || _clock < _nextAbilityTry) return;
        foreach (var r in rules)
        {
            if (Resting(r)) continue;
            var plan = r.Intent switch
            {
                "heal_area" => HealAreaPlan(zone, me, r),
                "buff_allies" => BuffAlliesPlan(zone, me, r),
                "area_attack" => AreaAttackPlan(zone, me, r),
                "throw" => ThrowPlan(zone, me, grid, r),
                "trigger" => TriggerPlan(zone, me, grid, r, false),
                "escape" => Fraction(me) < SelfBelow(r) && InDanger(zone, me)
                    ? new AbilityPlan(me.Transform.Position, null, $"self at {Fraction(me):0.00}") : null,
                _ => null
            };
            if (plan == null) continue;
            // The zone's own precondition (a mortar, a nest): wait for it rather than send a cast it refuses.
            if (!zone.AbilityReady(PlayerId)) { AbilityNotReady++; _nextAbilityTry = _clock + 2f; return; }
            if (!CastAbilityAt(zone, me, key, behavior, plan)) { AbilityRefused++; _nextAbilityTry = _clock + 1f; return; }
            AbilityCasts++;
            _nextAbilityTry = _clock + 0.5f;
            if (r.Every > 0f) _rest[r] = _clock + r.Every * (0.75f + 0.5f * (float)_random.NextDouble());
            OnEvent?.Invoke($"ability {id}: {plan.Why}");
            return;
        }
    }

    private static float SelfBelow(BotProfileRule r) => r.SelfBelow >= 0f ? r.SelfBelow : BotProfiles.File.Defaults.SelfBelow;
    private static float AbilityReach(BotProfileRule r) => MathF.Max(1f, r.Max - 0.5f);

    private AbilityPlan? HealAreaPlan(IBotZone zone, Unit me, BotProfileRule r)
    {
        var range = AbilityReach(r);
        var allyBelow = r.AllyBelow >= 0f ? r.AllyBelow : BotProfiles.File.Defaults.AllyBelow;
        var pos = me.Transform.Position;
        var hurt = zone.LivingHeroes().Where(u => IsAlly(u) && u.Id != me.Id && Fraction(u) < allyBelow)
            .OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).ToList();
        var inRange = hurt.FirstOrDefault(u => Vector3.Distance(pos, u.Transform.Position) <= range);
        if (Fraction(me) < SelfBelow(r) && InDanger(zone, me)) return new AbilityPlan(pos, null, $"self at {Fraction(me):0.00}");
        if (inRange != null)
            return new AbilityPlan(pos, inRange, $"ally {inRange.PlayerId} at {Fraction(inRange):0.00}, {Vector3.Distance(pos, inRange.Transform.Position):0.0} m");
        // Saving an ally needs them inside the ability's range: walk to the nearest low one that is close enough.
        _abilityGoal ??= hurt.FirstOrDefault(u => Vector3.Distance(pos, u.Transform.Position) <= AbilityWalkTo);
        _abilityRange = range;
        return null;
    }

    private AbilityPlan? BuffAlliesPlan(IBotZone zone, Unit me, BotProfileRule r)
    {
        if (!InCombat(zone, me)) return null;
        var range = AbilityReach(r);
        var pos = me.Transform.Position;
        var allies = zone.LivingHeroes().Count(u => IsAlly(u) && u.Id != me.Id && Vector3.Distance(pos, u.Transform.Position) <= range);
        return allies >= Math.Max(1, r.Count) ? new AbilityPlan(pos, null, $"{allies} allies within {range:0.0} m") : null;
    }

    private AbilityPlan? AreaAttackPlan(IBotZone zone, Unit me, BotProfileRule r)
    {
        var range = AbilityReach(r);
        var pos = me.Transform.Position;
        bool Near(Unit u) => Vector3.Distance(pos, u.Transform.Position) <= range;
        var heroes = r.Targets is "heroes" or "both" ? Foes(zone).Count(Near) : 0;
        var devices = r.Targets is "devices" or "both" ? EnemyDevices(zone).Count(u => !u.IsBuff(BuffType.Disabled) && Near(u)) : 0;
        if (heroes + devices >= Math.Max(1, r.Count)) return new AbilityPlan(pos, null, $"{heroes} enemies, {devices} devices within {range:0.0} m");
        if (r.SelfBelow > 0f && Fraction(me) < r.SelfBelow && InDanger(zone, me)) return new AbilityPlan(pos, null, $"self at {Fraction(me):0.00}");
        return null;
    }

    private AbilityPlan? ThrowPlan(IBotZone zone, Unit me, BotGrid grid, BotProfileRule r)
    {
        var eye = Eye(me);
        Vector3 Point(Unit u) => r.Aim == "feet" ? u.Transform.Position + Vector3.UnitY * 0.1f : u.GetMidpoint();
        bool Ok(Unit u)
        {
            var d = Vector3.Distance(eye, Point(u));
            return d >= r.Min && d <= r.Max && grid.Visible(eye, u.GetMidpoint()) && !(r.AvoidOwnBase > 0f && NearOwnBase(zone, Point(u), r.AvoidOwnBase));
        }
        Unit? pick = null;
        if (r.Targets != "devices")
        {
            if (_current?.Target is { IsDead: false } t && IsFoe(t) && Ok(t)) pick = t;
            else if (InCombat(zone, me)) pick = Foes(zone).Where(Ok).OrderBy(u => Vector3.Distance(eye, u.Transform.Position)).FirstOrDefault();
        }
        if (pick == null && r.Targets != "heroes")
            pick = EnemyDevices(zone).Where(u => !u.IsBuff(BuffType.Disabled) && Ok(u)).OrderBy(u => Vector3.Distance(eye, u.Transform.Position)).FirstOrDefault();
        return pick == null ? null
            : new AbilityPlan(Point(pick), pick, $"{(pick.PlayerId != null ? "hero " + pick.PlayerId : "device " + pick.Key)} at {Vector3.Distance(eye, Point(pick)):0.0} m");
    }

    // A point inside the team's base: within `radius` of one of its living cubes, or beside one of its devices. A
    // volley there would shell the team's own blocks and devices.
    private bool NearOwnBase(IBotZone zone, Vector3 point, float radius)
    {
        static float Flat(Vector3 v) => new Vector2(v.X, v.Z).Length();
        if (zone.Objectives().Any(o => o.Team == Team && !o.IsDead && Flat(BotBuilder.FootprintCentre(o) - point) <= radius)) return true;
        // Built devices only (device_type device or hero), not effect units such as an acid cloud or a lightning cage.
        return zone.TeamDevices(Team).Any(u => !u.IsDead && u.UnitCard?.DeviceType is DeviceType.Device or DeviceType.Hero &&
                                               Flat(u.Transform.Position - point) <= OwnDeviceClearance);
    }
    public const float OwnDeviceClearance = 5f;


    private AbilityPlan? TriggerPlan(IBotZone zone, Unit me, BotGrid grid, BotProfileRule r, bool holding)
    {
        var eye = Eye(me);
        var foe = Foes(zone).Where(u => Vector3.Distance(eye, u.GetMidpoint()) <= r.Max && grid.Visible(eye, u.GetMidpoint()))
            .OrderBy(u => Vector3.Distance(eye, u.Transform.Position)).FirstOrDefault();
        if (foe == null || !holding && !InCombat(zone, me)) return null;
        return new AbilityPlan(me.Transform.Position, foe, $"enemy {foe.PlayerId} at {Vector3.Distance(eye, foe.GetMidpoint()):0.0} m");
    }

    private static AbilityCastData CastData(Key key, Vector3 eye, ulong shotId, Vector3 targetPos) =>
        new() { AbilityKey = key, ShotPos = eye, Shots = [new ShotData { ShotId = shotId, TargetPos = targetPos }] };

    // The cast as the hero's client sends it, then what that client does once the zone accepts it.
    private bool CastAbilityAt(IBotZone zone, Unit me, Key key, AbilityBehavior behavior, AbilityPlan plan)
    {
        var eye = Eye(me);
        var pos = me.Transform.Position;
        var shotId = NewShotId();
        var toward = plan.Point - eye;
        var straight = toward.LengthSquared() > 1e-4f ? Vector3.Normalize(toward) : Vector3.UnitZ;
        switch (behavior)
        {
            case AbilityBehaviorCast { Application: AbilityApplicationProjectile app }:
            {
                // ApplicationProjectile: the shot aims 100 m along the throw; ProjectileSpawner then creates the
                // projectile, which the bot flies to its hit like a weapon's.
                var (gravity, timeout, hitOnTimeout, radius) = ProjectileFlight(app.ProjectileKey);
                var speed = MathF.Max(1f, app.Speed);
                var dir = AimDirection(eye, plan.Point, speed, gravity);
                if (!zone.CastAbility(PlayerId, CastData(key, eye, shotId, eye + dir * 100f))) return false;
                zone.CreateProjectile(shotId, new ProjectileInfo
                {
                    ProjectileKey = app.ProjectileKey,
                    Transform = new ZoneTransform { Position = eye, Rotation = LookEuler(dir) },
                    Speed = speed, OwnerUnitId = me.Id, OwnerTeam = me.Team
                });
                _flights.Add(new Flight { ShotId = shotId, Position = eye, Velocity = dir * speed, Gravity = gravity, Timeout = timeout,
                    HitOnTimeout = hitOnTimeout, Radius = radius, Allies = false });
                return true;
            }
            case AbilityBehaviorCast { Application: AbilityApplicationUnitProjectile app }:
                // The zone creates the projectile unit; the bot flies it (TickOrbs) as the caster's client would.
                if (!zone.CastAbility(PlayerId, CastData(key, eye, shotId, eye + straight * 100f))) return false;
                _orbLaunches.Enqueue((straight, app.Speed, _clock));
                return true;
            case AbilityBehaviorCast { Application: AbilityApplicationHitscan app }:
                if (!zone.CastAbility(PlayerId, CastData(key, eye, shotId, plan.Point))) return false;
                SendHit(zone, shotId, plan.Point, straight, app.IncludeTargetUnit ? plan.Target : null);
                return true;
            case AbilityBehaviorCast { Application: AbilityApplicationSelf self }:
                if (!zone.CastAbility(PlayerId, CastData(key, eye, shotId, pos))) return false;
                // ApplictionSelf: after the accept, a hit at the hero's feet (its own unit only when the application
                // includes it).
                zone.Hit(NowMs(), shotId, new HitData
                {
                    InsidePoint = pos + Vector3.UnitY * 0.05f - Vector3.UnitY, OutsideShift = BlockShift.None,
                    Normal = new Vector3s(0, 1, 0), TargetId = self.IncludeSelfUnit ? me.Id : null, Crit = false
                });
                return true;
            default:
                // TriggerAbility: the cast alone.
                return zone.CastAbility(PlayerId, CastData(key, eye, shotId, pos));
        }
    }

    // Occasional modes (a rule's "every"): when each may be chosen again.
    private readonly Dictionary<BotProfileRule, float> _rest = new();
    public int RestedUses;
    // Juan's smoke bomb: casts, landings the bot moved to, casts aimed away from danger; triple throws at runners.
    public int TeleportCasts, TeleportLandings, EscapeTeleports, FleeingThrows;
    // Hits on enemy devices (turrets, coils, traps...), and those made with the dig tool.
    public int DeviceHits, DeviceDigs;
    private BotProfileRule? _digRule;
    public Vector3? LastTeleportLanding;
    private bool Resting(BotProfileRule r) => r.Every > 0f && _rest.TryGetValue(r, out var until) && _clock < until;

    // A dig burst (route work, tree cuts) has no combat choice behind it: it ends on the idle timeout or a gear change.
    private bool _loopDig;

    // A gear switch as other clients play it (PlayerAnimation.DoSwitchGear): the old gear's drop, then the new one's
    // pickup. Tool events that arrive during the drop are dropped by their animation (isSwitching), so a burst's loop
    // sent too early never plays: like a player's client, the bot fires only after both.
    private void SwitchTo(IBotZone zone, Unit me, int gear)
    {
        if (_clock < _nextShot) return;
        var drop = Math.Max(0f, me.CurrentGear?.Card.DropTime ?? 0f);
        LoopOff(zone);
        zone.SwitchGear(PlayerId, me.Gears[gear].Key); GearSwitches++;
        _nextShot = _clock + drop + Math.Max(0.2f, me.Gears[gear].Card.PickupTime) + 0.1f;
    }

    // Each shot's cast sound and animation on other clients (ToolFire), sent before the cast as the client does.
    private void ToolFire(IBotZone zone, byte tool) { zone.ToolFire(PlayerId, tool); ToolFires++; }
    public int FollowUps, Scoped;
    private static ulong _shotSeed = (ulong)Random.Shared.NextInt64() | 1UL << 62;

    public ServerBot(uint playerId, Key hero, TeamType team, string name, int seed)
    {
        PlayerId = playerId; Hero = hero; Team = team; Name = name;
        _random = new Random(seed);
    }

    // This bot's tick time by part, for the zone's 10 s report.
    public BotCost Cost { get; } = new();

    // Route planning runs a slice at a time under the zone's per-tick route budget (IBotZone.RouteBudget): a search
    // that does not finish in this tick's share goes on next tick while the bot walks its previous route. The walk
    // search comes first; when it misses (or the bot was stuck on its route) a search with digs and crate steps
    // follows. Small searches finish within the tick they start, as before.
    private BotGrid.RouteSearch? _search;
    private Vector3 _searchGoal, _searchFrom;
    private float _searchRadius, _searchSight, _searchStarted;
    private string _searchMode = "";
    private bool _searchStrafe, _searchMayWork, _searchBuild, _searchWork, _walkReached;
    private List<BotGrid.Waypoint> _walkPath = [];

    private void AdvanceRoute(IBotZone zone, BotGrid grid, Vector3 pos)
    {
        var routeStart = System.Diagnostics.Stopwatch.GetTimestamp();
        try
        {
            while (_search is { } search)
            {
                var used = search.Step(Math.Max(0, zone.RouteBudget));
                zone.SpendRoute(used);
                Cost.Expansions += used;
                if (!search.Done) { Cost.Deferred++; return; }
                Cost.Searches++;
                _search = null;
                if (_searchStrafe) { ApplyRoute(search.Path(), true, pos); return; }
                if (!_searchWork)
                {
                    _walkPath = search.Path(); _walkReached = search.Reached;
                    if ((!_walkReached || _planWork) && _searchMayWork)
                    {
                        _searchWork = true;
                        _search = grid.StartRoute(_searchFrom, _searchGoal, _searchRadius, _searchSight, 30000, dig: true, build: _searchBuild);
                        continue;
                    }
                    _planWork = false;
                    ApplyRoute(_walkPath, _walkReached, pos);
                    return;
                }
                _planWork = false;
                var work = search.Path();
                if (search.Reached && work.Any(w => w.Action != BotGrid.PathAction.None))
                {
                    WorkPlans++;
                    OnEvent?.Invoke($"route with work ({_searchMode}): {work.Count(w => w.Action == BotGrid.PathAction.Dig)} digs, " +
                                    $"{work.Count(w => w.Action == BotGrid.PathAction.Build)} crate steps");
                    ApplyRoute(work, true, pos);
                }
                else ApplyRoute(_walkPath, _walkReached, pos);
                return;
            }
        }
        finally { Cost.Add(BotCost.Part.Route, routeStart); }
    }

    private void ApplyRoute(List<BotGrid.Waypoint> path, bool reached, Vector3 pos)
    {
        _path = path; _wp = 0; _pathGoal = _searchGoal; _nextPlan = _clock + ReplanEvery; Plans++;
        // Planned over several ticks: the bot may have walked on meanwhile, so it joins the route at its nearest
        // waypoint instead of walking back to where the search started.
        if (_clock > _searchStarted && path.Count > 0)
        {
            var nearest = 0;
            for (var i = 1; i < path.Count; i++)
                if (Horizontal(path[i].Position - pos) < Horizontal(path[nearest].Position - pos)) nearest = i;
            if (Horizontal(path[nearest].Position - pos) < 1.5f) _wp = nearest;
        }
        if (reached) _routeFailures = 0;
        else
        {
            _routeFailures = Math.Min(_routeFailures + 1, 3);
            _routeFailedGoal = _searchGoal; _routeFailedUntil = _clock + (1 << _routeFailures);   // 2, 4, then 8 s
            RouteBackoffs++;
        }
    }

    private BotGrid MakeGrid(IBotZone zone) => new BotGrid(zone.Map, Team).WithCubes(zone.Obstacles()).WithBarriers(zone.Barriers());

    private static ulong NewShotId() => Interlocked.Increment(ref _shotSeed);
    private static ulong NowMs() => (ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds();

    // A burst refreshes the alert without discarding the route on every hit.
    private const float DefenseSeconds = 12f;
    private Unit? _alertCube, _defending, _cubeAttacker;
    private Vector3 _attackFrom;
    private float _defendUntil;

    internal void AlertCube(Unit cube, Unit attacker)
    {
        _alertCube = cube;
        _cubeAttacker = attacker;
        _attackFrom = attacker.Transform.Position;
        _defendUntil = _clock + DefenseSeconds;
    }

    private void UpdateDefense(IBotZone zone, Unit me)
    {
        if (_alertCube == null && _defending == null) return;
        if (_clock >= _defendUntil || !zone.CombatAllowed ||
            _alertCube is not { IsDead: false, IsActive: true } || _alertCube.Team != Team)
            _alertCube = _cubeAttacker = null;
        if (_alertCube == _defending) return;

        _defending = _alertCube;
        _path.Clear(); _wp = 0; _search = null; _routeFailedUntil = 0;
        _lastPlan = -10f; _nextPlan = _nextDecision = _clock;
        _current = null; _cut = null; _workIndex = -1;
        if (me.CurrentBuildInfo != null) zone.CancelBuild(PlayerId);
        _maintaining = _forwarding = _icing = false;
    }

    public void Tick(IBotZone zone, float dt)
    {
        _clock += dt;
        TickFlights(zone, dt);
        TickOrbs(zone, dt);
        var me = zone.PlayerUnit(PlayerId);
        if (me == null || me.IsDead || !me.IsActive) _loop = null;   // the client ends a dead hero's fire loop itself
        else if (_loop is { } lp && (CurrentGearIndex(me) != lp.Gear || _clock > MathF.Max(_spinReady, _loopShot) + LoopIdle ||
                                     !_loopDig && (_current == null || _current.Gear != lp.Gear || _current.Tool != lp.Tool || _reloading)))
            LoopOff(zone);
        // A throw held for a mode the bot no longer wants (or a dead hero) is let go, so others stop seeing the hold.
        if (_windupHold && (me == null || me.IsDead || _current == null || _windup != (_current.Gear, _current.Tool)))
        {
            zone.ToolHold(PlayerId, _windup?.Tool ?? 0, false); _windupHold = false; _windup = null;
        }
        if (me == null || me.IsDead || !me.IsActive)
        {
            _current = null; _path.Clear(); _search = null; _reloading = false; _aim.Clear(); _dash = null; _threat = null; Sprinting = false; _lastPosition = null; LastMode = "dead";
            zone.ResetMotion(PlayerId);
            if (me?.CurrentChannelData != null) zone.EndChannel(PlayerId);
            return;
        }
        var gridStart = System.Diagnostics.Stopwatch.GetTimestamp();
        var grid = MakeGrid(zone);
        foreach (var c in _forbidden) grid.Forbid(c);
        if (DigTool(me).WorldDamage is > 0f and var dig) grid.DigDamage = dig;
        Cost.Add(BotCost.Part.Grid, gridStart);
        TakePickups(zone, me);

        // A dash owns the hero's movement until it ends.
        if (_dash != null) { TickDash(zone, me, grid, dt); return; }

        // A portal, recall or teleport moved the hero: the old route starts somewhere else now.
        if (_lastPosition is { } last && Vector3.Distance(last, me.Transform.Position) > 4f) { _path.Clear(); _wp = 0; _search = null; Teleports++; }

        UpdateDefense(zone, me);

        // Build phase: the builder plans once per build phase and drives movement; nothing to fight yet.
        if (zone.BuildAllowed && !FreeForAll)
        {
            if (_buildPhase != zone.Phase) { _buildPhase = zone.Phase; Builder.Reset(); }
            var planStart = System.Diagnostics.Stopwatch.GetTimestamp();
            if (!Builder.Planned)
            {
                var (index, count) = IsHealer(me) ? HealerSlot(zone) : (-1, 0);
                Builder.Plan(zone, me, grid, PlayerId, index, count);
            }
            // Time left: thicken the wall, then improve the base (mortars, stations, turrets, traps, radars, cube
            // armour) while resource lasts; only then wait behind the wall.
            else if (Builder.Done && !Builder.Extend(zone, me, grid, PlayerId)) Builder.Improve(zone, me, grid, PlayerId);
            Cost.Add(BotCost.Part.BuildPlan, planStart);
            DriveBuilder(zone, me, grid, dt, "build");
            return;
        }
        if (_buildPhase != null)
        {
            _buildPhase = null;
            if (me.CurrentBuildInfo != null) zone.CancelBuild(PlayerId);
        }
        if (EvadeBombs(zone, me, grid, dt)) return;
        UpdateRetreat(zone, me);
        if (!_retreating && _defending == null)
        {
            if (!FreeForAll && MaintainStations(zone, me, grid, dt)) return;
            if (!FreeForAll && MaintainForward(zone, me, grid, dt)) return;
            if (MaintainIce(zone, me, grid, dt) || FollowPing(zone, me, grid, dt)) return;
        }

        NoteThreat(me);
        UseAbility(zone, me, grid);
        if (_clock >= _nextDecision)
        {
            _nextDecision = _clock + DecideEvery;
            var decideStart = System.Diagnostics.Stopwatch.GetTimestamp();
            Decide(zone, me, grid);
            Cost.Add(BotCost.Part.Decide, decideStart);
        }
        var target = _current?.Target;
        if (target != null && (target.IsDead || !target.IsActive)) { _current = null; target = null; }
        // Nothing to shoot and the weapon in hand is out of its clip: reload now, as a player would.
        if (_current == null && !_reloading && zone.CombatAllowed && CurrentGearIndex(me) > 0 && me.CurrentGear is { } held &&
            held.GetTool(0) is { Tool.Ammo: not null } heldTool && !heldTool.IsEnoughAmmoToUse() && held.IsPossibleToReload())
        {
            zone.StartReload(PlayerId); _reloading = true; _reloadDone = _clock + held.GetReloadTime();
        }
        if (_reloading && _current == null && _clock >= _reloadDone) { zone.FinishReload(PlayerId); _reloading = false; Reloads++; }
        if (_defending == null && UpdateTreeCut(zone, me, grid, dt)) { _lastPosition = me.Transform.Position; return; }

        // Back to the primary weapon once there has been nothing to fire at for a moment (a sniper after its revolver).
        if (_current != null) _lastBusy = _clock;
        else if (_clock - _lastBusy > HomeGearAfter && !_reloading && me.Gears.Count > 1 && CurrentGearIndex(me) > 1 &&
                 (me.Gears[1].GetTool(0)?.IsEnoughAmmoToUse() == true || me.Gears[1].IsPossibleToReload()))
        {
            SwitchTo(zone, me, 1); _lastBusy = _clock;
        }
        // Knockback, a pull, a slip or a bounce pad moves the hero; it keeps aiming and firing meanwhile.
        if (zone.ForcedMotion(PlayerId, dt, FaceRotation(me, target), AirWish()))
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
        if (_current != null && zone.CombatAllowed && !me.IsBuff(BuffType.Disarm) && !_working) Fire(zone, me, grid);
    }

    // The builder steers: walk to the task, hold the build, place it.
    private void DriveBuilder(IBotZone zone, Unit me, BotGrid grid, float dt, string mode)
    {
        var builderStart = System.Diagnostics.Stopwatch.GetTimestamp();
        (_forcedGoal, _forcedFace, _forcedSight) = Builder.Tick(zone, me, grid, PlayerId, _clock);
        Cost.Add(BotCost.Part.BuilderTick, builderStart);
        _current = null; _healGoal = null; _forced = true; _forcedMode = mode;
        if (zone.ForcedMotion(PlayerId, dt, BotRotation(_yaw, _pitch), AirWish())) { Shoved++; _path.Clear(); _wp = 0; }
        else Steer(zone, me, grid, dt, null);
        _forced = false;
        _lastPosition = me.Transform.Position;
    }

    // A healer: any of its weapon modes heals allies (heal_ally or heal_area rules).
    public static bool IsHealer(Unit u)
    {
        for (var g = 1; g < u.Gears.Count && g <= 2; g++)
        for (byte t = 0; t < 2; t++)
            if (BotProfiles.For(u.Gears[g].Card.Id ?? "", t).Any(r => r.Intent is "heal_ally" or "heal_area")) return true;
        return false;
    }

    // This bot's place among its team's healer bots, which splits the station sites between them.
    private (int Index, int Count) HealerSlot(IBotZone zone)
    {
        var healers = zone.LivingHeroes().Where(u => IsAlly(u) && u.PlayerId is { } id && BNLReloadedServer.ServerTypes.GameZone.IsBotPlayer(id) && IsHealer(u))
            .Select(u => u.PlayerId!.Value).Append(PlayerId).Distinct().OrderBy(id => id).ToList();
        return (healers.IndexOf(PlayerId), healers.Count);
    }

    // Low on health with no enemy around: back to the team's nearest heal station, inside its aura until healed. An
    // enemy hero within NearbyEnemy, or someone shooting the bot, ends the retreat and it fights.
    public const float RetreatBelow = 0.35f, HealedAbove = 0.9f, StationStand = 1.8f;
    private bool _retreating;
    private Unit? _retreatTo;
    public int Retreats;
    public bool Retreating => _retreating;

    private void UpdateRetreat(IBotZone zone, Unit me)
    {
        var pos = me.Transform.Position;
        var hp = Fraction(me);
        var enemyNear = Threat != null || _threat != null || EnemyNearby(me, Foes(zone));
        _retreatTo = MyDevices(zone).Where(BotBuilder.IsHealStation).OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault();
        if (!_retreating && hp < RetreatBelow && !enemyNear && _retreatTo != null)
        {
            _retreating = true; Retreats++;
            if (_current?.Target is { } t && IsObjective(t)) _current = null;
            OnEvent?.Invoke($"retreat at {hp:0.00} health to the heal station at {_retreatTo.Transform.Position}");
        }
        else if (_retreating && (hp >= HealedAbove || enemyNear || _retreatTo == null))
        {
            _retreating = false;
            OnEvent?.Invoke(hp >= HealedAbove ? $"healed to {hp:0.00}" : enemyNear ? "retreat ended: enemy near, fighting" : "retreat ended: no heal station");
        }
    }

    private static Vector3 Floor(Unit u) => new(u.GetMidpoint().X, u.Transform.Position.Y, u.GetMidpoint().Z);

    // Mid-match, a healer with nothing around it rebuilds the heal + ammo sets its sites are missing. An enemy nearby,
    // or someone shooting it, ends the errand; it checks again every StationCheckEvery seconds.
    private const float StationCheckEvery = 15f;
    private bool _maintaining;
    private float _nextStationCheck = 5f;

    private bool MaintainStations(IBotZone zone, Unit me, BotGrid grid, float dt)
    {
        // A Blockbuster down is not quiet: the station errand waits (or ends) while there is one to fight for.
        var quiet = Threat == null && _threat == null && !EnemyNearby(me, Foes(zone)) && BlockbusterGoal(zone, me.Transform.Position) == null;
        if (_maintaining && (!quiet || Builder.Done))
        {
            if (me.CurrentBuildInfo != null) zone.CancelBuild(PlayerId);
            OnEvent?.Invoke(Builder.Done ? "stations: done " + Builder.Summary() : "stations: interrupted by an enemy");
            _maintaining = false; _nextStationCheck = _clock + StationCheckEvery;
            return false;
        }
        if (!_maintaining)
        {
            if (!quiet || _clock < _nextStationCheck || !IsHealer(me) || _forwarding) return false;
            _nextStationCheck = _clock + StationCheckEvery;
            var (index, count) = HealerSlot(zone);
            var planStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var planned = Builder.PlanStations(zone, me, grid, PlayerId, index, count);
            Cost.Add(BotCost.Part.BuildPlan, planStart);
            if (!planned) return false;
            _maintaining = true; StationPlans++;
        }
        DriveBuilder(zone, me, grid, dt, "stations");
        return true;
    }

    // Once the build barrier is down, with nothing around, the hero blocks that belong forward (BotBuilder.
    // PlanForward): Kira's second portal in the middle of the map, Trondson's torpedo toward the enemy cube (one every
    // DrillEvery seconds). Checked every ForwardCheckEvery seconds; an enemy nearby ends the errand.
    private const float ForwardCheckEvery = 10f, DrillEvery = 45f;
    private bool _forwarding;
    private float _nextForwardCheck = 2f, _nextDrillAt;

    private bool MaintainForward(IBotZone zone, Unit me, BotGrid grid, float dt)
    {
        var quiet = Threat == null && _threat == null && !EnemyNearby(me, Foes(zone)) && BlockbusterGoal(zone, me.Transform.Position) == null;
        if (_forwarding && (!quiet || Builder.Done))
        {
            if (me.CurrentBuildInfo != null) zone.CancelBuild(PlayerId);
            OnEvent?.Invoke(Builder.Done ? "forward: done " + Builder.Summary() : "forward: interrupted by an enemy");
            _forwarding = false; _nextForwardCheck = _clock + ForwardCheckEvery;
            return false;
        }
        if (!_forwarding)
        {
            if (!quiet || _clock < _nextForwardCheck || _maintaining || !zone.CombatAllowed || grid.HasBarriers) return false;
            _nextForwardCheck = _clock + ForwardCheckEvery;
            var drill = _clock >= _nextDrillAt;
            var planStart = System.Diagnostics.Stopwatch.GetTimestamp();
            var planned = Builder.PlanForward(zone, me, grid, PlayerId, drill);
            Cost.Add(BotCost.Part.BuildPlan, planStart);
            if (!planned) return false;
            if (Builder.Tasks.Any(t => BotBuilder.DeviceRole(Databases.Catalogue.GetCard(t.Placed)) == BotBuilder.Role.Drill)) _nextDrillAt = _clock + DrillEvery;
            _forwarding = true; ForwardPlans++;
        }
        DriveBuilder(zone, me, grid, dt, "forward");
        return true;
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
            if (_clock - at > ThreatWindow || attacker.IsDead || !attacker.IsActive || IsAlly(attacker) || attacker.Id == me.Id) continue;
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

    // How close a hunting or reacting bot gets to an enemy it can see: inside the best range of the attacks the hero can make now or after a reload: an empty pool rules a mode out (Sweet
    // Science with no pulls left has only his punches, so he walks in to punching range instead of standing off). Only modes
    private static float UsableReach(Unit me, float distance)
    {
        var reach = 0f;
        for (var g = 1; g < me.Gears.Count && g <= 2; g++)
        for (byte tool = 0; tool < 2; tool++)
        {
            if (me.Gears[g].GetTool(tool) is not { } logic || !Executable(logic.Tool)) continue;
            if (!logic.IsEnoughAmmoToUse() && !me.Gears[g].IsPossibleToReload()) continue;
            foreach (var r in BotProfiles.For(me.Gears[g].Card.Id ?? "", tool))
                if (r.Intent == "attack" && r.Min <= distance) reach = Math.Max(reach, Math.Min(r.BestRange, r.Max) * 0.9f);
        }
        return reach > 0f ? reach : 15f;
    }

    // The gear's other mode spends magazine ammo and its magazine is empty.
    private static bool OtherModeEmpty(GearData gear, byte tool)
    {
        var other = gear.GetTool((byte)(1 - tool));
        return other?.Tool?.Ammo != null && !other.IsEnoughAmmoToUse();
    }

    // Whether a whenEmpty rule on the other mode of the current gear has the current target in its reach.
    private static bool EmptyAlternativeInReach(Unit me, Choice c)
    {
        if (c.Target == null) return false;
        var key = me.Gears[c.Gear].Card.Id ?? "";
        var d = Vector3.Distance(me.Transform.Position, c.Target.Transform.Position);
        return BotProfiles.For(key, (byte)(1 - c.Tool)).Any(r => r.WhenEmpty && r.Intent == "attack" && d >= r.Min && d <= r.Max);
    }

    // While the current mode's magazine is empty (a reload is due), the reach of a shorter melee attack on the same
    // gear that is ready now: Sweet Science walks in to punch between pulls instead of circling at pull range.
    private static float CloseInReach(Unit me, Choice c)
    {
        if (c.Rule.Intent != "attack" || c.Gear >= me.Gears.Count) return 0f;
        var gear = me.Gears[c.Gear];
        if (gear.GetTool(c.Tool) is not { } logic || logic.IsEnoughAmmoToUse()) return 0f;
        var reach = 0f;
        for (byte t = 0; t < 2; t++)
        {
            if (t == c.Tool || gear.GetTool(t) is not { Tool: ToolMelee } melee || !melee.IsEnoughAmmoToUse()) continue;
            foreach (var r in BotProfiles.For(gear.Card.Id ?? "", t))
                if (r.Intent == "attack" && !r.WhenEmpty && r.Max < c.Rule.Max) reach = Math.Max(reach, Math.Min(r.BestRange, r.Max) * 0.9f);
        }
        return reach;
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

    private static Vector3 Eye(Unit u) => u.Transform.Position + Vector3.UnitY * (u.Transform.IsCrouch ? BotGrid.SwimEyeHeight : BotGrid.EyeHeight);

    private void Decide(IBotZone zone, Unit me, BotGrid grid)
    {
        var enemies = Foes(zone).ToList();
        var allies = zone.LivingHeroes().Where(u => IsAlly(u) && u.Id != me.Id).ToList();
        var eye = Eye(me);
        // Enemy heroes nearby come first. With none within NearbyEnemy, the enemy cube that can be damaged now is a
        // target too (shielded cubes take no damage).
        var attackTargets = enemies;
        if (_defending == null && !EnemyNearby(me, enemies) && !_retreating)
            attackTargets = enemies.Concat(ExposedEnemyCubes(zone)).ToList();
        // Enemy devices are targets too. One that can hit the bot where it stands (a turret, a tesla coil, a mortar,
        // in its reach and sight) ranks with an enemy hero, above one when the bot is being hurt (the zone credits a
        // device's damage to its owner, so the bot cannot tell which did it); any other device only when nothing
        // better is in reach.
        var devicePriority = DevicePriorities(zone, me, eye, grid);
        if (devicePriority.Count > 0) attackTargets = attackTargets.Concat(devicePriority.Keys).ToList();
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
                    if (Resting(rule) || rule.WhenEmpty && !OtherModeEmpty(gear, t)) continue;
                    var c = Evaluate(rule, me, enemies, allies, eye, grid, defaults, _cubeAttacker ?? Threat, attackTargets, logic.Tool,
                        rule.Intent == "charge_device" ? Chargeable(zone) : null, devicePriority,
                        u => _shotBlockedUntil.TryGetValue(u.Id, out var until) && _clock < until);
                    if (c == null) continue;
                    c.Gear = g; c.Tool = t; c.Label = key + "#" + rule.Fire + "#" + rule.Intent;
                    if (g == CurrentGearIndex(me)) c.Score *= 1.05f;
                    if (FollowingUp(me) && c.Target == _followTarget) c.Score *= IsGear(key, _followGear) ? 3f : 0.3f;
                    else if (BackToOpener(me) && key == _openerGear && c.Target != null &&
                             Vector3.Distance(me.Transform.Position, c.Target.Transform.Position) >= _openerBelow) c.Score *= 3f;
                    if (best == null || c.Score > best.Score) best = c;
                }
            }
        }
        if (_defending == null && !_retreating && CubeChoice(zone, me, enemies) is { } cubeHit) best = cubeHit;
        // An enemy device within DeviceDigWalk: the dig tool on it, walked up to, as a player tears a turret down
        // (2026-12-08 owner: always dig devices; shoot them only from further away). It takes over from any shot at
        // a device or the cube; an enemy hero still comes first.
        if (!_retreating && DeviceDig(me, eye, grid, devicePriority) is { } dig &&
            (best == null || best.Target is { PlayerId: null } bt && !bt.IsCombatPracticeTarget || dig.Score > best.Score)) best = dig;
        // An enemy hero showing up nearby ends work on the cube at once.
        if (_current?.Target is { } onCube && IsObjective(onCube) && (EnemyNearby(me, enemies) || best?.Target != onCube)) _current = null;
        (_healGoal, _healRule) = best == null ? HurtAllyToReach(me, allies, defaults) : (null, null);
        if (best == null) { _current = null; return; }
        if (_current != null && _current.Label == best.Label && _current.Target == best.Target) { _current.Score = best.Score; _current.AimAt = best.AimAt; return; }
        var currentValid = _current != null && _current.Target is { IsDead: false } && !Resting(_current.Rule) &&
            (!_current.Rule.WhenEmpty || OtherModeEmpty(me.Gears[_current.Gear], _current.Tool)) &&
            RangeFit(_current.Rule, Vector3.Distance(me.Transform.Position, _current.Target.Transform.Position)) > 0f;
        // The clip just ran out and the gear's punch fits: switch at once, no margin.
        var emptySwitch = best.Rule.WhenEmpty && _current != null && _current.Gear == best.Gear && _current.Tool != best.Tool;
        var followSwitch = emptySwitch || (FollowingUp(me) && IsGear(me.Gears[best.Gear].Card.Id ?? "", _followGear)) ||
                           (BackToOpener(me) && me.Gears[best.Gear].Card.Id == _openerGear && best.Target != null &&
                            Vector3.Distance(me.Transform.Position, best.Target.Transform.Position) >= _openerBelow);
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
        BotProfileDefaults defaults, Unit? threat = null, List<Unit>? attackTargets = null, Tool? tool = null, List<Unit>? devices = null,
        Dictionary<Unit, float>? devicePriority = null, Func<Unit, bool>? shotBlocked = null)
    {
        var c = new Choice { Rule = r };
        var nearestEnemy = enemies.Count == 0 ? float.MaxValue : enemies.Min(e => Vector3.Distance(me.Transform.Position, e.Transform.Position));
        switch (r.Intent)
        {
            case "attack":
            {
                var splash = SplashRadius(tool);
                foreach (var e in attackTargets ?? enemies)
                {
                    if (e.PlayerId == null && !CanDamage(tool, e)) continue;   // e.g. Vander's gloves cannot hurt a cube
                    if (r.Fleeing && !Fleeing(me, e)) continue;
                    if (splash <= 0f && shotBlocked?.Invoke(e) == true) continue;   // its shots kept hitting a wall: move first
                    var d = Vector3.Distance(me.Transform.Position, e.Transform.Position);
                    var fit = RangeFit(r, d);
                    if (fit <= 0f) continue;
                    Vector3? aimAt = null;
                    var indirect = 1f;
                    if (!grid.Visible(eye, e.GetMidpoint()))
                    {
                        // Out of sight (a hero inside a tree crown): a splash weapon still reaches it through a point
                        // beside it that a shot can reach.
                        if (splash <= 0f || e.PlayerId == null || grid.SplashPoint(eye, e.GetMidpoint(), splash) is not { } p) continue;
                        aimAt = p; indirect = 0.9f;
                    }
                    var score = (r.Weight * fit + 0.02f / (1f + d) + (e == threat ? ThreatBonus * r.Weight : 0f)) * indirect;
                    if (e.PlayerId == null && devicePriority != null && devicePriority.TryGetValue(e, out var priority)) score *= priority;
                    // Against a hero up a tree, area weapons first.
                    if (splash > 0f && e.PlayerId != null && grid.TreeUnder(e.Transform.Position) != null) score *= 1.5f;
                    if (score > c.Score) { c.Score = score; c.Target = e; c.AimAt = aimAt; }
                }
                return c.Target != null ? c : null;
            }
            case "escape":
            {
                // A teleport away (Juan's smoke bomb): low on health with an enemy within the rule's max, to the open
                // spot the projectile reaches that is farthest from every enemy.
                if (tool == null || Fraction(me) >= (r.SelfBelow >= 0f ? r.SelfBelow : defaults.SelfBelow) || nearestEnemy > r.Max) return null;
                var near = enemies.Where(e => e.PlayerId != null).OrderBy(e => Vector3.Distance(me.Transform.Position, e.Transform.Position)).FirstOrDefault();
                if (near == null || EscapePoint(me, enemies, eye, grid, tool) is not { } spot) return null;
                c.Target = near; c.AimAt = spot; c.Score = r.Weight * 2f;
                return c;
            }
            case "charge_device":
            {
                // Vander's zaps charge his team's tesla coils: with no enemy around, the nearest coil short of a full
                // charge that a shot reaches.
                if (devices == null || r.NoEnemyWithin > 0f && nearestEnemy < r.NoEnemyWithin) return null;
                foreach (var u in devices)
                {
                    var d = Vector3.Distance(me.Transform.Position, u.Transform.Position);
                    if (d < r.Min || d > r.Max || !grid.Visible(eye, u.GetMidpoint())) continue;
                    var score = r.Weight * (1f + 0.02f / (1f + d));
                    if (score > c.Score) { c.Score = score; c.Target = u; }
                }
                return c.Target != null ? c : null;
            }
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
            goal = _forcedGoal; goalRadius = 0.6f; sight = _forcedSight; mode = _forcedMode;
        }
        else if (_retreating && _retreatTo is { IsDead: false } station)
        {
            // Into the station's heal aura and wait there; it still shoots anything far off it can see.
            goal = Floor(station); goalRadius = StationStand; mode = "retreat";
        }
        else if (_defending is { } home)
        {
            // Hold the approach. Continue shooting in range without chasing a
            // distant attacker away from the objective.
            var center = CubeGoal(home);
            goal = center;
            goalRadius = CubeReach(home) + 2f;
            // Check the side that was hit if the cube blocks the shot. A last
            // known position keeps defenders local even if the attacker flees.
            if (target == null && Vector3.Distance(center, _attackFrom) <= CubeReach(home) + 7f)
            {
                goal = _attackFrom;
                goalRadius = 1.5f;
            }
            mode = "defend";
        }
        else if (_abilityGoal is { IsDead: false } saving)
        {
            // Into ability range of a low ally (it keeps firing on the way); the cast follows once they are inside it.
            goal = Floor(saving); goalRadius = _abilityRange * 0.6f; mode = "to-ability";
        }
        else if (target != null && _current != null && IsObjective(target))
        {
            mode = "cube";   // beside the cube with its tool: stay and hit it
        }
        else if (target != null && _current != null && target.PlayerId != null && _current.Rule.Intent == "attack" &&
                 Vector3.Distance(pos, target.Transform.Position) > NearbyEnemy &&
                 (BlockbusterGoal(zone, pos) ?? ExposedEnemyCubes(zone).OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault()) is { } goCube)
        {
            // A far enemy in sight: shoot while still heading for the Blockbuster, else the cube.
            (goal, goalRadius) = ObjectiveGoal(goCube); mode = IsBlockbuster(goCube) ? "blockbuster" : "objective";
        }
        else if (target != null && _current != null)
        {
            var d = Vector3.Distance(pos, target.Transform.Position);
            var r = _current.Rule;
            if (r.Intent == "heal_area") { if (target.Id != me.Id && d > r.Max * 0.5f) { goal = target.Transform.Position; goalRadius = r.Max * 0.4f; } mode = "pulse"; }
            else
            {
            var far = r.Intent == "heal_ally" ? Math.Max(r.Min + 0.5f, r.Max * 0.6f) : Math.Max(r.Min + 0.5f, Math.Min(r.BestRange, r.Max) * 0.9f);
            var closeIn = r.Intent == "escape" ? 0f : CloseInReach(me, _current);
            if (r.Intent == "escape")
            {
                var away = pos - target.Transform.Position; away.Y = 0;
                goal = pos + (away.LengthSquared() > 0.01f ? Vector3.Normalize(away) : Vector3.UnitX) * 4f; mode = "retreat";
            }
            else if (closeIn > 0f) { goal = target.Transform.Position; sight = closeIn; mode = "close-in"; }
            else if (d > far && !r.WhenEmpty) { goal = target.Transform.Position; sight = far; mode = "close"; }   // a punch with the clip out never chases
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
                goal = attacker.GetMidpoint(); sight = UsableReach(me, Vector3.Distance(pos, attacker.Transform.Position)); mode = "react";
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
            // Hunting: an enemy hero nearby, else the Blockbuster (its pickup, else the crate to break), else the enemy
            // cube that can be damaged now (into weapon reach of it), else the nearest enemy hero anywhere, else any
            // enemy objective.
            if (!goal.HasValue)
            {
                var heroes = Foes(zone).ToList();
                var nearHero = heroes.Where(u => Vector3.Distance(pos, u.Transform.Position) <= NearbyEnemy)
                    .OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault();
                var bb = nearHero == null ? BlockbusterGoal(zone, pos) : null;
                var cube = nearHero == null && bb == null ? ExposedEnemyCubes(zone).OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault() : null;
                if (nearHero != null) { goal = nearHero.GetMidpoint(); sight = MathF.Min(20f, UsableReach(me, Vector3.Distance(pos, nearHero.Transform.Position))); mode = "hunt"; }   // the body, as the weapon check sees it
                else if (bb != null) { (goal, goalRadius) = ObjectiveGoal(bb); mode = "blockbuster"; }
                else if (cube != null) { goal = CubeGoal(cube); goalRadius = CubeReach(cube); mode = "objective"; }
                else if ((heroes.OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault()?.GetMidpoint()
                          ?? EnemyCubes(zone).OrderBy(u => Vector3.Distance(pos, u.Transform.Position)).FirstOrDefault()?.Transform.Position) is { } far)
                { goal = far; sight = MathF.Min(20f, UsableReach(me, Vector3.Distance(pos, far))); mode = "hunt"; }
            }
        }
        LastMode = mode + (_current != null ? " " + _current.Label : "");

        // Sprint while travelling with nothing to fire at, facing the way it walks (players cannot fire while sprinting).
        var sprintSpeed = me.PlayerUnitData?.SprintSpeed ?? 0f;
        var firing = target != null && target.Id != me.Id && _current != null;
        var reactBlind = mode == "react" && Threat is { } blindTo && !grid.Visible(Eye(me), blindTo.GetMidpoint());
        var sprint = goal.HasValue && !firing && (mode is "defend" or "hunt" or "to-heal" or "objective" or "stations" or "forward" or "cut-tree" or "retreat" or "ping" or "evade-bomb" || reactBlind) && sprintSpeed > 0f;
        // In water at swim speed (PlayerMovementSwimming), sprinting at the swim sprint speed.
        var swimming = grid.Swimming(pos);
        if (swimming) Swims++;
        var speed = swimming
            ? MathF.Max(1f, (sprint ? me.PlayerUnitData?.SwimSprintSpeed ?? 3.5f : me.PlayerUnitData?.SwimSpeed ?? 1.75f) * MathF.Max(0f, 1f + me.GetBuff(BuffType.SwimSpeed)))
            : sprint
            ? MathF.Max(1f, sprintSpeed * MathF.Max(0f, 1f + me.GetBuff(BuffType.SprintSpeed)))
            : MathF.Max(1f, (me.PlayerUnitData?.RunSpeed ?? 3.5f) * MathF.Max(0f, 1f + me.GetBuff(BuffType.RunSpeed)));
        var rooted = me.IsBuff(BuffType.Root);
        if (rooted) { sprint = false; goal = null; }
        var wish = Vector3.Zero;
        Vector3? workFace = null;
        _working = false;
        if (goal.HasValue)
        {
            // A goal no route reached is not searched again at once: a failed search runs its whole budget (walking
            // and then with work, ~90k expansions, ~300 ms on the live VPS), and an empty path asked for a new one
            // every MinReplan, which lagged the zone (2026-12-08, a wall cell out of reach). The partial route is
            // walked meanwhile.
            var backingOff = _clock < _routeFailedUntil && Vector3.Distance(goal.Value, _routeFailedGoal) <= 3f;
            if (_search == null && !backingOff && _clock - _lastPlan >= MinReplan && (_clock >= _nextPlan || Vector3.Distance(goal.Value, _pathGoal) > 3f || _wp >= _path.Count))
            {
                _lastPlan = _clock;
                _searchGoal = goal.Value; _searchRadius = goalRadius; _searchSight = sight; _searchMode = mode; _searchFrom = pos;
                _searchStrafe = mode == "strafe";
                // No walking route (or stuck on one): plan again with digging and crate steps, not while fighting.
                _searchMayWork = !_searchStrafe && !firing && WorkMode(mode) && DigTool(me).Reach > 0f;
                _searchBuild = BotBuilder.CrateSlot(me) > 0;
                _searchWork = false; _searchStarted = _clock;
                _search = _searchStrafe ? grid.StartRoute(pos, goal.Value, goalRadius, 0f, 400) : grid.StartRoute(pos, goal.Value, goalRadius, sight);
            }
            if (_search != null) AdvanceRoute(zone, grid, pos);
            while (_wp < _path.Count && Horizontal(_path[_wp].Position - pos) < 0.35f && MathF.Abs(_path[_wp].Position.Y - pos.Y) < 1.2f) _wp++;
            if (_wp < _path.Count)
            {
                var to = _path[_wp].Position - pos; to.Y = 0;
                if (to.LengthSquared() > 0.0001f) wish = Vector3.Normalize(to) * speed;
            }
            // At a work waypoint: stand (or step where the crate placer wants) and dig or build.
            if (!rooted && WorkOnPath(zone, me, grid, out var stepTo) is { } wf)
            {
                workFace = wf;
                var step = stepTo is { } st ? st - pos : Vector3.Zero; step.Y = 0;
                wish = step.LengthSquared() > 0.09f ? Vector3.Normalize(step) * speed * 0.6f : Vector3.Zero;
            }
        }

        // Never fire standing still: strafe across the target's line, holding the rule's distance band (a scoped
        // sniper is the exception).
        if (firing && !rooted && mode is not ("scoped" or "cube" or "objective" or "retreat" or "close-in") && (mode == "strafe" || wish.LengthSquared() < 0.01f))
            wish = StrafeDirection(grid, pos, target!, _current!.Rule) * speed;
        if (mode == "scoped") { wish = Vector3.Zero; Scoped++; }

        if (wish.X * wish.X + wish.Z * wish.Z > 0.01f) _heading = Vector3.Normalize(wish with { Y = 0f });
        // Horizontal step, refused when the hero's body would overlap a closed cell (a block, a cube, a barrier) at
        // feet or head height; along a wall it slides on the free axis. Vertical follows the next waypoint's floor.
        var next = pos + new Vector3(wish.X, 0, wish.Z) * dt;
        if (!(_wp < _path.Count && _path[_wp].Up) && !StepOpen(grid, pos, next))
        {
            var slideX = new Vector3(next.X, pos.Y, pos.Z);
            var slideZ = new Vector3(pos.X, pos.Y, next.Z);
            next = StepOpen(grid, pos, slideX) ? slideX : StepOpen(grid, pos, slideZ) ? slideZ : pos;
        }
        // Feet follow ramp surfaces as well as block tops, up to a block above (a hero placed or landed inside a ramp).
        var floorY = grid.SurfaceAt(next, 1.0f) ?? FloorBelow(grid, next);
        var targetY = !rooted && _wp < _path.Count && _path[_wp].Up && Horizontal(_path[_wp].Position - pos) < 1.6f ? _path[_wp].Position.Y : floorY;
        var y = pos.Y;
        if (targetY > y) y = Math.Min(targetY, y + JumpSpeed * dt);
        else if (targetY < y) y = Math.Max(targetY, y - FallSpeed * dt);
        next.Y = y;
        // Never ask for a spot the zone refuses: it drops the whole move, so a bot stepping forward onto a ledge while
        // its feet were still below the top sent the same refused move every tick and froze half way up. Rise in
        // place first, then step over.
        if (!grid.MoveAccepted(next))
        {
            var climb = new Vector3(pos.X, y, pos.Z);
            next = grid.MoveAccepted(climb) ? climb : pos;
            Climbs++;
        }
        // Watchdog: wanting to walk but not getting anywhere for a second drops the route and replans from where the
        // bot actually is; after three seconds it also walks back to the middle of the nearest open cell.
        if (wish.LengthSquared() > 0.25f && Horizontal(next - pos) < 0.01f * Math.Max(1f, wish.Length()))
        {
            _stuckFor += dt;
            if (_stuckFor >= 1f && _clock - _lastUnstick >= 1f)
            {
                _lastUnstick = _clock; Unsticks++; _path.Clear(); _wp = 0; _nextPlan = 0f; _lastPlan = -10f;
                _planWork = true;   // the next route may dig or build its way out
                if (_stuckFor >= 3f && grid.SettleStandable(pos, out var ux, out var uy, out var uz))
                {
                    var centre = new Vector3(ux + 0.5f, uy, uz + 0.5f);
                    if (grid.MoveAccepted(centre)) next = new Vector3(Math.Clamp(centre.X, pos.X - 0.3f, pos.X + 0.3f), Math.Max(y, uy), Math.Clamp(centre.Z, pos.Z - 0.3f, pos.Z + 0.3f));
                    if (!grid.MoveAccepted(next)) next = pos;
                }
                OnEvent?.Invoke($"stuck {_stuckFor:0.0} s at {pos} ({mode}); replanning");
            }
        }
        else _stuckFor = 0f;
        _velocity = (next - pos) / Math.Max(dt, 0.001f);

        // Face the target while fighting, else the way it walks.
        var face = workFace is { } working ? working - Eye(me)
            : _forced && _forcedFace is { } buildFace ? buildFace - Eye(me)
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
            // PlayerMovementSwimming lowers the player via IsCrouch. Sample the sent
            // position so entry and exit do not lag the speed calculation by one tick.
            IsCrouch = grid.Swimming(next),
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

    // A step is open when the body fits at the new spot; a hero already squeezed into a closed cell (placed there, or
    // a cube built around it) may still step to any spot whose feet and head cells are open, so it can get out.
    private static bool StepOpen(BotGrid grid, Vector3 pos, Vector3 next)
    {
        if (grid.BodyClear(next)) return true;
        if (grid.BodyClear(pos)) return false;
        int x = (int)MathF.Floor(next.X), y = (int)MathF.Floor(pos.Y + 0.1f), z = (int)MathF.Floor(next.Z);
        return grid.Clear(x, y, z) && grid.Clear(x, y + 1, z);
    }

    private static bool Walkable(BotGrid grid, Vector3 at)
    {
        int x = (int)MathF.Floor(at.X), y = (int)MathF.Floor(at.Y + 0.1f), z = (int)MathF.Floor(at.Z);
        if (!grid.Clear(x, y, z) || !grid.Clear(x, y + 1, z)) return false;
        return grid.Floor(x, y - 1, z) || (grid.Clear(x, y - 1, z) && grid.Floor(x, y - 2, z));
    }

    // After a follow-up, back to the opener (the sniper) once the fight is at its range again.
    private bool BackToOpener(Unit me) => _openerGear.Length > 0 && !FollowingUp(me) && me.CurrentGear?.Card.Id != _openerGear;

    // A follow-up names a base gear; perk variants are <base gear>_<perk> (as BotProfiles.For matches rules).
    private static bool IsGear(string key, string gear) =>
        gear.Length > 0 && (key == gear || key.StartsWith(gear + "_", StringComparison.Ordinal));

    private bool FollowingUp(Unit me) =>
        _clock < _followUntil && _followTarget is { IsDead: false, IsActive: true } t &&
        Vector3.Distance(me.Transform.Position, t.Transform.Position) < MathF.Max(25f, _openerBelow);

    private static float FloorBelow(BotGrid grid, Vector3 at)
    {
        int x = (int)MathF.Floor(at.X), z = (int)MathF.Floor(at.Z), y = (int)MathF.Floor(at.Y + 0.1f);
        for (var d = 0; d <= 6; d++)
            if (grid.Floor(x, y - d - 1, z) && grid.Clear(x, y - d, z)) return grid.OnWater(y - d);   // water: on the slab
        return float.NegativeInfinity;   // nothing within reach below: keep falling, never hover
    }

    private static float Horizontal(Vector3 v) => new Vector2(v.X, v.Z).Length();

    // Firing -----------------------------------------------------------------------------------------------------

    private void Fire(IBotZone zone, Unit me, BotGrid grid)
    {
        var c = _current!;
        if (Resting(c.Rule)) return;   // an occasional mode just used: the next decision moves on
        var gear = me.Gears[c.Gear];
        if (CurrentGearIndex(me) != c.Gear)
        {
            SwitchTo(zone, me, c.Gear);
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
            // The clip is out and the gear's other mode is for exactly that (Kreepy's punch) with the target in its
            // reach: choose again now instead of reloading.
            if (EmptyAlternativeInReach(me, c)) { _nextDecision = _clock; return; }
            if (gear.IsPossibleToReload()) { zone.StartReload(PlayerId); _reloading = true; _reloadDone = _clock + gear.GetReloadTime(); }
            return;
        }
        var eye = Eye(me);
        var aimPoint = c.AimAt ?? (IsObjective(c.Target) ? Nearest(c.Target, eye) : c.Target.GetMidpoint());
        var tool = logic.Tool;
        if (tool is ToolShot { Range: <= 0f, Bullet: ToolBulletHitscan } pulse)
        {
            // Range-0 hitscan (Trondson's staff pulse): the client's ray ends at the camera, so the hit is reported
            // there and the hit effect applies around the hero.
            var pulseId = NewShotId();
            var forward = Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromYawPitchRoll(_yaw, 0f, 0f));
            ToolFire(zone, c.Tool);
            zone.Cast(PlayerId, new CastData { ToolIndex = c.Tool, ShotPos = eye, Shots = [new ShotData { ShotId = pulseId, TargetPos = eye }] });
            Shots++; Pulses++;
            SendHit(zone, pulseId, eye, forward, null);
            _nextShot = _clock + Math.Max(0.5f, (pulse.Timing?.PreAttackTime ?? 0f) + (pulse.Timing?.AttackTime ?? 0f));
            return;
        }
        var (speed, gravity, projectileKey, timeout, hitOnTimeout, radius) = Ballistics(tool);
        var range = tool switch { ToolShot s => s.Range, ToolSpinup s => s.Range, ToolMelee m => m.Range, _ => 40f };
        if (range > 0 && Vector3.Distance(eye, aimPoint) > range + 1.5f && tool is not ToolThrow) return;
        if (tool is ToolShot or ToolSpinup)
        {
            LoopOn(zone, c.Gear, c.Tool, tool);
            if (_clock < _spinReady) return;   // spinning up
        }

        // As the client's ToolLogicShot / ToolLogicMelee / ToolLogicThrow: the fire event, the pre-attack wait, for a
        // throw the hold (its length sets the throw speed, from the bullet's min to max speed over hold_interval), then
        // the cast; the next shot after the attack time. One cycle is pre-attack + hold + attack, as on a client.
        var timing = tool switch { ToolShot s => s.Timing, ToolSpinup s => s.Timing, ToolThrow t => t.Timing, ToolMelee m => m.Timing, _ => null };
        var hold = 0f;
        if (tool is ToolThrow { Bullet: ToolBulletProjectile throwBullet })
        {
            (hold, speed) = ThrowHold(throwBullet, eye, aimPoint, gravity);
        }
        var windup = (timing?.PreAttackTime ?? 0f) + hold;
        var early = false;
        if (windup > 0f)
        {
            if (_windup != (c.Gear, c.Tool) || _clock > _windupEnd + 0.5f)
            {
                _windup = (c.Gear, c.Tool); _windupEnd = _clock + windup; Windups++;
                if (tool is ToolThrow) { zone.ToolHold(PlayerId, c.Tool, true); _windupHold = true; }
                else ToolFire(zone, c.Tool);
                return;
            }
            if (_clock < _windupEnd) return;
            early = tool is not ToolThrow;
        }
        _windup = null;
        if (_windupHold) { zone.ToolHold(PlayerId, c.Tool, false); _windupHold = false; }
        if (tool is ToolThrow) { LastHold = hold; LastThrowSpeed = speed; }

        // The target as a player would see it, partly led over the flight time; then the crosshair error and the
        // gun's spread (BotAim.Fire).
        if (c.AimAt == null)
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
        // The shot as it will fly (an arc for a shell): one that would end in a wall short of the target is held, as a
        // player waits for a clear line; held for BlockedHold, the target counts as out of sight for a while and the
        // bot moves for a line instead (2026-12-08 owner: Cogwheel's shots kept hitting walls).
        if (c.Gear > 0 && c.AimAt == null && tool is not ToolMelee && c.Rule.Intent != "heal_ally" &&
            ShotEndsShort(grid, eye, dirs[0], speed, gravity, aimPoint, SplashRadius(tool)))
        {
            ShotsHeldBlocked++;
            if (_blockedTarget != c.Target.Id) { _blockedTarget = c.Target.Id; _blockedSince = _clock; }
            else if (_clock - _blockedSince > BlockedHold)
            {
                _shotBlockedUntil[c.Target.Id] = _clock + BlockedForget; _blockedTarget = null;
                _current = null; _nextDecision = _clock;
            }
            return;
        }
        _blockedTarget = null;
        var allies = c.Rule.Intent == "heal_ally";
        if (tool is ToolShot { Bullet: ToolBulletUnitProjectile unitBullet } orbShot)
        {
            // The server creates the projectile unit from the cast; the bot then flies it (TickOrbs).
            ToolFire(zone, c.Tool); _loopShot = _clock;
            zone.Cast(PlayerId, new CastData
            {
                ToolIndex = c.Tool, ShotPos = eye, UnitProjectileSpeed = unitBullet.MinSpeed,
                Shots = [new ShotData { ShotId = NewShotId(), TargetPos = eye + dirs[0] * 100f }]
            });
            _orbLaunches.Enqueue((dirs[0], unitBullet.MinSpeed, _clock));
            Shots++;
            if (!orbShot.AutoFire) LoopOff(zone);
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
        if (!early) ToolFire(zone, c.Tool);
        _loopShot = _clock;
        zone.Cast(PlayerId, cast);
        Shots++;
        if (c.Rule.Every > 0f)
        {
            // An occasional mode (a grenade): rest it, and choose again at once (back to the main weapon).
            _rest[c.Rule] = _clock + c.Rule.Every * (0.75f + 0.5f * (float)_random.NextDouble());
            RestedUses++; _nextDecision = _clock;
        }
        if (tool is ToolShot { AutoFire: false }) LoopOff(zone);   // a single shot is a burst of one
        if (c.Rule.FollowUp.Length > 0 && Vector3.Distance(eye, c.Target.GetMidpoint()) < c.Rule.FollowUpBelow)
        {
            _followGear = c.Rule.FollowUp; _followTarget = c.Target; _followUntil = _clock + FollowSeconds; FollowUps++;
            _openerGear = gear.Card.Id ?? ""; _openerBelow = c.Rule.FollowUpBelow;
            _nextDecision = _clock;   // switch right after the opener
        }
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
                ResolveRay(zone, grid, id, eye, dir, Math.Max(range, 10f), me, allies, c.Rule.Intent == "charge_device" ? c.Target : null);
                continue;
            }
            zone.CreateProjectile(id, new ProjectileInfo
            {
                ProjectileKey = projectileKey.Value,
                Transform = new ZoneTransform { Position = eye, Rotation = LookEuler(dir) },
                Speed = speed, OwnerUnitId = me.Id, OwnerTeam = me.Team
            });
            var teleport = TeleportsCaster(tool);
            _flights.Add(new Flight { ShotId = id, Position = eye, Velocity = dir * speed, Gravity = gravity, Timeout = timeout,
                HitOnTimeout = hitOnTimeout, Radius = radius, Allies = allies, Teleport = teleport });
            if (teleport)
            {
                TeleportCasts++;
                if (c.Rule.Intent == "escape") EscapeTeleports++;
                OnEvent?.Invoke($"teleport {c.Rule.Intent}: smoke bomb toward {aimPoint.X:0.0},{aimPoint.Y:0.0},{aimPoint.Z:0.0}");
            }
            if (c.Rule.Fleeing) FleeingThrows++;
        }
    }

    // Whether a tool's hit moves the caster to the hit (InstEffectTeleportTo, alone or in a bunch). The zone does not
    // move a hero for it: the caster's client does, so the bot moves itself when the projectile lands.
    private static bool TeleportsCaster(Tool tool)
    {
        var hit = tool switch { ToolShot s => s.HitEffect, ToolThrow t => t.HitEffect, _ => null };
        return hit is InstEffectTeleportTo || hit is InstEffectBunch { Instant: { } list } && list.Any(e => e is InstEffectTeleportTo);
    }

    // A target running away: its ground velocity carries it from the bot faster than a walk-by.
    private static bool Fleeing(Unit me, Unit e)
    {
        var v = Vector3.Transform(ZoneTransformHelper.ToVector3(e.Transform.LocalVelocity), ZoneTransformHelper.ToQuaternion(e.Transform.Rotation));
        var away = e.Transform.Position - me.Transform.Position;
        v.Y = 0f; away.Y = 0f;
        if (away.LengthSquared() < 0.01f) return false;
        return Vector3.Dot(v, Vector3.Normalize(away)) > 2f;
    }

    // Where a teleport shot should land to get away: around the bot, the point the projectile reaches before its
    // timeout, in sight and with ground under it, scored by its distance from the nearest enemy.
    private static Vector3? EscapePoint(Unit me, List<Unit> enemies, Vector3 eye, BotGrid grid, Tool tool)
    {
        var (speed, _, key, timeout, hitOnTimeout, _) = Ballistics(tool);
        var range = tool is ToolShot s && s.Range > 0f ? s.Range : 12f;
        var reach = key != null && hitOnTimeout && timeout > 0f ? MathF.Min(range, speed * timeout) - 1f : range - 1f;
        if (reach < 3f) return null;
        Vector3? best = null; var bestScore = float.MinValue;
        for (var i = 0; i < 16; i++)
        {
            var a = i * MathF.PI / 8f;
            var dir = new Vector3(MathF.Sin(a), 0f, MathF.Cos(a));
            var point = eye + dir * reach;
            if (!grid.Visible(eye, point)) continue;
            if (grid.SurfaceAt(point - Vector3.UnitY * BotGrid.EyeHeight, 1f, 4) is not { } floor) continue;
            var feet = new Vector3(point.X, floor, point.Z);
            if (!grid.BodyClear(feet)) continue;
            var score = enemies.Count == 0 ? 0f : enemies.Min(e => Vector3.Distance(feet, e.Transform.Position));
            if (score > bestScore) { bestScore = score; best = point; }
        }
        // Only a spot that is actually farther from the enemies than where the bot stands now.
        var now = enemies.Count == 0 ? 0f : enemies.Min(e => Vector3.Distance(me.Transform.Position, e.Transform.Position));
        return bestScore > now + 3f ? best : null;
    }

    // The bot's smoke bomb landed: move to it as the client does, on open ground just short of the hit.
    private const int TeleportFall = 8;

    private void LandTeleport(IBotZone zone, Vector3 hit, Vector3 velocity)
    {
        var me = zone.PlayerUnit(PlayerId);
        if (me == null || me.IsDead || !me.IsActive || _dash != null) return;
        var grid = MakeGrid(zone);
        var back = new Vector3(velocity.X, 0f, velocity.Z);
        back = back.LengthSquared() > 1e-4f ? -Vector3.Normalize(back) : Vector3.Zero;
        for (var step = 0.7f; step <= 4f; step += 0.5f)
        {
            var at = hit + back * step;
            // The client puts the hero at the smoke and lets them fall: the ground well below an airborne hit counts.
            if (!grid.SettleStandable(at - Vector3.UnitY * 1.0f, TeleportFall, 3, out var x, out var y, out var z)) continue;
            var feet = new Vector3(at.X, grid.SurfaceAt(new Vector3(at.X, y + 0.5f, at.Z), 0.6f) ?? y, at.Z);
            if (!grid.BodyClear(feet)) feet = new Vector3(x + 0.5f, grid.SurfaceAt(new Vector3(x + 0.5f, y + 0.5f, z + 0.5f), 0.6f) ?? y, z + 0.5f);
            if (!grid.BodyClear(feet)) continue;
            SendMove(zone, me, grid, feet, Vector3.Zero, false, false);
            _path.Clear(); _wp = 0;
            TeleportLandings++; LastTeleportLanding = feet;
            OnEvent?.Invoke($"teleport: hit {hit.X:0.0},{hit.Y:0.0},{hit.Z:0.0}, landed at {feet.X:0.0},{feet.Y:0.0},{feet.Z:0.0}");
            return;
        }
        OnEvent?.Invoke($"teleport: no open ground at the landing (hit {hit.X:0.0},{hit.Y:0.0},{hit.Z:0.0}, back {back.X:0.0},{back.Z:0.0})");
    }

    private static (float Speed, float Gravity, Key? Projectile, float Timeout, bool HitOnTimeout, float Radius) Ballistics(Tool tool)
    {
        var bullet = tool switch { ToolShot s => s.Bullet, ToolSpinup s => s.Bullet, ToolThrow t => t.Bullet, _ => null };
        if (bullet is not ToolBulletProjectile p) return (0f, 0f, null, 0f, false, 0f);
        var (gravity, timeout, hitOnTimeout, radius) = ProjectileFlight(p.ProjectileKey);
        return (Math.Max(1f, p.MinSpeed), gravity, p.ProjectileKey, timeout, hitOnTimeout, radius);
    }

    // A throw's hold: just long enough that the throw speed (lerp of min to max speed over hold_interval, as
    // ToolBulletProjectile.GetSpeed) reaches the point on a low arc, with a little to spare. Returns (hold, speed).
    private static (float Hold, float Speed) ThrowHold(ToolBulletProjectile bullet, Vector3 eye, Vector3 point, float gravity)
    {
        var min = Math.Max(1f, bullet.MinSpeed);
        if (bullet.HoldInterval is not > 0f || bullet.MaxSpeed is not { } max || max <= min || gravity <= 0f) return (0f, min);
        var to = point - eye;
        var range = new Vector2(to.X, to.Z).Length();
        // The least speed that reaches (range, dy) at all (the 45-degree-ish optimum), times 1.15 for a lower arc.
        var need = MathF.Sqrt(gravity * (to.Y + MathF.Sqrt(range * range + to.Y * to.Y))) * 1.15f;
        if (need <= min) return (0f, min);
        var t = Math.Clamp((need - min) / (max - min), 0f, 1f);
        return (t * bullet.HoldInterval.Value, min + t * (max - min));
    }

    // A projectile card's flight: gravity (a grenade's is the world's), timeout and trigger radius.
    internal static (float Gravity, float Timeout, bool HitOnTimeout, float Radius) ProjectileFlight(Key projectileKey)
    {
        var card = Databases.Catalogue.GetCard<CardProjectile>(projectileKey);
        var gravity = card?.Behaviour switch
        {
            ProjectileBehaviourGrenade => Gravity,
            ProjectileBehaviourRocket rocket => rocket.Gravity ?? 0f,
            _ => 0f
        };
        var radius = card?.Behaviour switch { ProjectileBehaviourGrenade g => g.TriggerRadius, ProjectileBehaviourRocket r => r.TriggerRadius, _ => 0.1f };
        return (gravity, card?.Behaviour?.Timeout ?? 5f, card?.Behaviour?.HitOnTimeout ?? false, radius);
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

    internal static Vector3s LookEuler(Vector3 dir) =>
        BotRotation(MathF.Atan2(dir.X, dir.Z), -MathF.Asin(Math.Clamp(dir.Y, -1f, 1f)));


    // A unit's hit box: its card size around its midpoint.
    internal static bool HitsUnit(Unit u, Vector3 a, Vector3 b, float radius, out Vector3 point)
    {
        var size = u.UnitCard?.Size;
        var half = new Vector3((size?.x ?? 1) * 0.5f + radius, (size?.y ?? 2) * 0.5f + radius, (size?.z ?? 1) * 0.5f + radius);
        return BotAim.SegmentHitsBox(a, b, u.GetMidpoint(), half, out point);
    }

    // An enemy device a shot can damage: alive, placed, with world health (traps and turrets; not a projectile).
    private static bool Shootable(Unit u) =>
        !u.IsDead && u.IsActive && u.UnitCard?.Health?.Health?.HealthType == HealthType.World;

    // How far an enemy device reaches a hero: a turret's and a tesla coil's attack range; a mortar shells from afar.
    private static float DeviceReach(Unit u) => u.UnitCard?.Data switch
    {
        UnitDataTurret t => t.AttackRange,
        UnitDataTeslaCoil t => t.AttackRange,
        UnitDataMortar => 40f,
        _ => 0f
    };

    // Score factors for the enemy devices worth a shot: 1 for a device that can hit the bot now (1.3 while the bot is
    // being hurt), 0.35 for any other within 45 m.
    private Dictionary<Unit, float> DevicePriorities(IBotZone zone, Unit me, Vector3 eye, BotGrid grid)
    {
        var result = new Dictionary<Unit, float>();
        foreach (var d in EnemyDevices(zone))
        {
            if (!Shootable(d)) continue;
            var distance = Vector3.Distance(me.Transform.Position, d.Transform.Position);
            if (distance > 45f) continue;
            if (d.BombUnitData is { } bomb)
            {
                // A bomb: torn down first while its fuse leaves time to; one that goes off when hit is shot only from
                // outside its blast; one about to go off is left alone (EvadeBombs).
                if (BombDiggable(d, me.Transform.Position)) result[d] = 1.4f;
                else if (bomb.TriggerOnDamage && distance > BlastRadius(d) + 1.5f && d.BombSecondsLeft is not < 2f) result[d] = 0.35f;
                continue;
            }
            var reach = DeviceReach(d);
            var danger = reach > 0f && distance <= reach + 1.5f && grid.Visible(d.GetMidpoint(), eye);
            result[d] = danger ? (Threat != null || _threat != null ? 1.3f : 1f) : 0.35f;
        }
        return result;
    }

    public const float DeviceDigWalk = 12f;

    // Yeti (2026-12-08 owner): his snowball and snow thrower share a small pool that mining refills
    // (MiningAmmoRefill). With no enemy near he keeps an ice block of his (his hero block) close, and when his ammo is
    // low he digs ice for it before the next fight.
    public const float IceNear = 6f, IceLowAmmo = 0.5f, IceCheckEvery = 3f, IcePlaceEvery = 20f;
    public int IcePlans, IceDigs;
    private bool _icing;
    private float _nextIceCheck, _nextIcePlace;

    private static int IceSlot(Unit me)
    {
        foreach (var (slot, data) in me.Devices.OrderBy(kv => kv.Key))
            if (Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey) is { } device &&
                device.DeviceKeyAtLevel(1) is { } placed && Databases.Catalogue.GetCard(placed)?.Id == "block_ice") return slot;
        return 0;
    }

    // The share of the hero's weapon ammo (gears 1 and 2, pool plus magazine) left; 1 without limited ammo.
    public static float AmmoFraction(Unit me)
    {
        float have = 0f, max = 0f;
        for (var g = 1; g < me.Gears.Count && g <= 2; g++)
        {
            var specs = me.Gears[g].Card.Ammo;
            if (specs == null) continue;
            foreach (var a in me.Gears[g].Ammo)
            {
                if (a.AmmoIndex < 0 || a.AmmoIndex >= specs.Count) continue;
                have += a.Pool + a.Mag;
                max += (specs[a.AmmoIndex].Pool?.PoolSize ?? 0f) + (specs[a.AmmoIndex].MagSize ?? 0f);
            }
        }
        return max <= 0f ? 1f : Math.Clamp(have / max, 0f, 1f);
    }

    private static (int X, int Y, int Z)? NearestIce(IBotZone zone, Vector3 pos, float radius)
    {
        (int, int, int)? best = null; var bestD = float.MaxValue;
        int cx = (int)MathF.Floor(pos.X), cy = (int)MathF.Floor(pos.Y), cz = (int)MathF.Floor(pos.Z), r = (int)MathF.Ceiling(radius);
        var map = zone.Map;
        for (var x = cx - r; x <= cx + r; x++)
        for (var z = cz - r; z <= cz + r; z++)
        for (var y = cy - 2; y <= cy + 3; y++)
        {
            if (x < 0 || y < 0 || z < 0 || x >= map.SizeX || y >= map.SizeY || z >= map.SizeZ) continue;
            var b = map[x, y, z];
            if (b.IsAir || b.Card.Id != "block_ice") continue;
            var d = Vector3.Distance(pos, new Vector3(x + 0.5f, y + 0.5f, z + 0.5f));
            if (d <= radius && d < bestD) { bestD = d; best = (x, y, z); }
        }
        return best;
    }

    private bool MaintainIce(IBotZone zone, Unit me, BotGrid grid, float dt)
    {
        var slot = IceSlot(me);
        if (slot == 0 || FreeForAll && !zone.CombatAllowed) return false;
        var quiet = Threat == null && _threat == null && !EnemyNearby(me, Foes(zone));
        if (_icing)
        {
            if (!quiet || Builder.Done)
            {
                if (me.CurrentBuildInfo != null) zone.CancelBuild(PlayerId);
                _icing = false; _nextIceCheck = _clock + IceCheckEvery;
                return false;
            }
            DriveBuilder(zone, me, grid, dt, "ice");
            return true;
        }
        if (!quiet || _maintaining || _forwarding || !zone.CombatAllowed) return false;
        var pos = me.Transform.Position;
        var ice = NearestIce(zone, pos, IceNear);
        // Low on ammo: to the ice and dig it.
        if (ice is { } cell && AmmoFraction(me) < IceLowAmmo)
        {
            var centre = new Vector3(cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f);
            if (ToolHitBlock(zone, me, grid, cell)) IceDigs++;
            var reach = DigTool(me).Reach;
            var near = Vector3.Distance(Eye(me), centre) <= reach;
            var toward = pos - centre; toward.Y = 0f;
            _forcedGoal = near ? null : new Vector3(cell.X + 0.5f, pos.Y, cell.Z + 0.5f) + (toward.LengthSquared() > 0.01f ? Vector3.Normalize(toward) : Vector3.UnitX) * 1.6f;
            _forcedFace = centre; _forcedSight = 0f;
            _current = null; _healGoal = null; _forced = true; _forcedMode = "ice";
            if (zone.ForcedMotion(PlayerId, dt, BotRotation(_yaw, _pitch), AirWish())) { Shoved++; _path.Clear(); _wp = 0; }
            else Steer(zone, me, grid, dt, null);
            _forced = false;
            _lastPosition = me.Transform.Position;
            return true;
        }
        // No ice near: place one beside him, now and then.
        if (ice != null || _clock < _nextIceCheck || _clock < _nextIcePlace) return false;
        _nextIceCheck = _clock + IceCheckEvery;
        var forward = new Vector3(MathF.Sin(_yaw), 0f, MathF.Cos(_yaw));
        foreach (var side in new[] { 0f, 1f, -1f })
        {
            var at = pos + forward * 1.6f + new Vector3(forward.Z, 0f, -forward.X) * side;
            int x = (int)MathF.Floor(at.X), z = (int)MathF.Floor(at.Z);
            if (!BotBuilder.GroundAt(grid, x, z, (int)MathF.Floor(pos.Y + 0.1f), 2, out var y)) continue;
            if (!Builder.PlanAt(zone, me, PlayerId, slot, (x, y, z), BotBuilder.Kind.Support, "yeti ice")) return false;
            _icing = true; IcePlans++; _nextIcePlace = _clock + IcePlaceEvery;
            DriveBuilder(zone, me, grid, dt, "ice");
            return true;
        }
        return false;
    }

    // Team pings: a place to go (sprinting) while nothing needs fighting; dropped on arrival or when it goes stale.
    public const float PingArrive = 3f, PingLasts = 25f;
    public int PingsHeard, PingsReached;
    private Vector3? _ping;
    private float _pingUntil;
    public Vector3? PingGoal => _ping;

    public void HearPing(Vector3 position)
    {
        _ping = position; _pingUntil = _clock + PingLasts; PingsHeard++; _path.Clear(); _wp = 0;
        OnEvent?.Invoke($"heard a team ping at {position}");
    }

    private bool FollowPing(IBotZone zone, Unit me, BotGrid grid, float dt)
    {
        if (_ping is not { } at) return false;
        var pos = me.Transform.Position;
        if (_clock > _pingUntil || !zone.CombatAllowed) { _ping = null; return false; }
        if (Horizontal(pos - at) <= PingArrive && MathF.Abs(pos.Y - at.Y) <= 3f) { _ping = null; PingsReached++; return false; }
        // Something to fight or someone to heal comes first; the ping waits (until it goes stale).
        if (_clock >= _nextDecision) { _nextDecision = _clock + DecideEvery; Decide(zone, me, grid); }
        if (Threat != null || _threat != null || EnemyNearby(me, Foes(zone)) || _current != null || _abilityGoal != null) return false;
        _forcedGoal = at; _forcedFace = null; _forcedSight = 0f;
        _current = null; _healGoal = null; _forced = true; _forcedMode = "ping";
        if (zone.ForcedMotion(PlayerId, dt, BotRotation(_yaw, _pitch), AirWish())) { Shoved++; _path.Clear(); _wp = 0; }
        else Steer(zone, me, grid, dt, null);
        _forced = false;
        _lastPosition = me.Transform.Position;
        return true;
    }

    public const float BlockedHold = 0.75f, BlockedForget = 2.5f;
    public int ShotsHeldBlocked;
    private readonly Dictionary<uint, float> _shotBlockedUntil = new();
    private uint? _blockedTarget;
    private float _blockedSince;

    // Whether a shot leaving the eye along `dir` (falling under `gravity` at `speed`; straight when either is 0) meets
    // a block before it reaches the target point (within `splash` of it is a hit).
    private static bool ShotEndsShort(BotGrid grid, Vector3 eye, Vector3 dir, float speed, float gravity, Vector3 target, float splash)
    {
        var distance = Vector3.Distance(eye, target);
        var slack = MathF.Max(0.6f, splash);
        if (gravity <= 0f || speed <= 0f)
            return grid.FirstBlocked(eye, eye + dir * distance) is { } wall && Vector3.Distance(wall, target) > slack;
        var flat = new Vector2(target.X - eye.X, target.Z - eye.Z).Length();
        var p = eye; var v = dir * speed;
        for (var t = 0f; t < 3f; t += 0.02f)
        {
            var next = p + v * 0.02f; v -= Vector3.UnitY * gravity * 0.02f;
            if (grid.FirstBlocked(p, next) is { } hit) return Vector3.Distance(hit, target) > slack;
            p = next;
            if (new Vector2(p.X - eye.X, p.Z - eye.Z).Length() >= flat) return false;
        }
        return false;
    }

    // Enemy bombs (2026-12-08 owner): dug while the fuse leaves time to walk over, dig and still get clear; with the
    // fuse nearly out, the bot leaves the blast instead.
    public const float BombDigMargin = 5f, BombRunSpeed = 4f, BombFleeMargin = 2f;
    public int BombEscapes;
    private uint? _evading;
    private Vector3? _evadeTo;

    private static float BlastRadius(Unit bomb) => BotBuilder.SplashOf(bomb.BombUnitData?.TriggerEffect)?.Radius ?? 4f;

    // Seconds the bot needs to get clear of the bomb's blast from `pos`, plus a moment to react.
    private static float EscapeSeconds(Unit bomb, Vector3 pos) =>
        MathF.Max(0f, BlastRadius(bomb) + 2f - Horizontal(pos - bomb.Transform.Position)) / BombRunSpeed + 1f;

    private static bool BombDiggable(Unit bomb, Vector3 pos) =>
        bomb.BombUnitData is { TriggerOnDamage: false } && !bomb.IsBuff(BuffType.Disabled) &&
        (bomb.BombSecondsLeft is not { } left || left > EscapeSeconds(bomb, pos) + BombDigMargin);

    // Inside an enemy bomb's blast with its fuse nearly out: walk clear of it (as a placed breach charge is left).
    private bool EvadeBombs(IBotZone zone, Unit me, BotGrid grid, float dt)
    {
        var pos = me.Transform.Position;
        Unit? danger = null;
        foreach (var b in EnemyDevices(zone))
        {
            if (b.BombUnitData == null || b.IsDead || b.IsBuff(BuffType.Disabled) || b.BombSecondsLeft is not { } left || left < -1f) continue;
            var reach = BlastRadius(b) + 1.5f;
            var to = pos - b.Transform.Position;
            if (Horizontal(to) > reach || MathF.Abs(to.Y) > reach) continue;
            if (left > EscapeSeconds(b, pos) + BombFleeMargin) continue;
            if (danger == null || left < danger.BombSecondsLeft) danger = b;
        }
        if (danger == null)
        {
            if (_evading != null) { _evading = null; _evadeTo = null; _path.Clear(); _wp = 0; }
            return false;
        }
        var bombAt = danger.Transform.Position;
        var safe = BlastRadius(danger) + 2f;
        if (_evading != danger.Id || _evadeTo == null)
        {
            _evading = danger.Id; BombEscapes++;
            var away = pos - bombAt; away.Y = 0f;
            _evadeTo = RetreatSpot(grid, pos, bombAt, bombAt, safe) ??
                       pos + (away.LengthSquared() > 0.01f ? Vector3.Normalize(away) : Vector3.UnitX) * safe;
            _path.Clear(); _wp = 0;
            OnEvent?.Invoke($"bomb {danger.UnitCard?.Id} at {bombAt} goes off in {danger.BombSecondsLeft:0.0} s: clearing its blast to {_evadeTo}");
        }
        if (me.CurrentChannelData != null) zone.EndChannel(PlayerId);
        LoopOff(zone);
        _forcedGoal = _evadeTo; _forcedFace = null; _forcedSight = 0f;
        _current = null; _healGoal = null; _forced = true; _forcedMode = "evade-bomb";
        if (zone.ForcedMotion(PlayerId, dt, BotRotation(_yaw, _pitch), AirWish())) { Shoved++; _path.Clear(); _wp = 0; }
        else Steer(zone, me, grid, dt, null);
        _forced = false;
        _lastPosition = me.Transform.Position;
        LastMode = "evade-bomb";
        return true;
    }

    // The dig tool on an enemy device within DeviceDigWalk (a dangerous one first): walked up to, then hit.
    private Choice? DeviceDig(Unit me, Vector3 eye, BotGrid grid, Dictionary<Unit, float> devicePriority)
    {
        if (devicePriority.Count == 0) return null;
        var (index, reach, damage) = DigTool(me);
        if (reach <= 0f || damage <= 0f) return null;
        _digRule ??= new BotProfileRule { Hero = "", Gear = "dig", Fire = index == 0 ? "primary" : "alt", Intent = "attack",
            Min = 0f, Best = reach, Max = reach + DeviceDigWalk, Weight = 1.3f, Note = "dig tool on an enemy device" };
        Choice? best = null;
        foreach (var (d, priority) in devicePriority)
        {
            var distance = Vector3.Distance(me.Transform.Position, d.Transform.Position);
            if (distance > _digRule.Max || !CanDamage(me.Gears[0].GetTool(index)?.Tool, d) || !grid.Visible(eye, d.GetMidpoint())) continue;
            if (d.BombUnitData != null && !BombDiggable(d, me.Transform.Position)) continue;
            var score = _digRule.Weight * RangeFit(_digRule, distance) * MathF.Max(priority, 0.8f);
            if (best == null || score > best.Score)
                best = new Choice { Rule = _digRule, Gear = 0, Tool = index, Target = d, Score = score, Label = "dig#device" };
        }
        return best;
    }

    // What a shot can strike: enemy heroes, practice targets and objectives (a shielded cube still stops the shot),
    // plus allied heroes (never the bot itself) for heals.
    private IEnumerable<Unit> ShotTargets(IBotZone zone, bool allies)
    {
        var enemy = Foes(zone).Concat(EnemyCubes(zone)).Concat(EnemyDevices(zone).Where(Shootable));
        return allies ? enemy.Concat(zone.LivingHeroes().Where(u => IsAlly(u) && u.PlayerId != PlayerId)) : enemy;
    }

    private void CountHit(Unit? target)
    {
        if (target == null) return;
        if (IsAlly(target)) AllyHits++; else Hits++;
        if (target.PlayerId == null && target.OwnerPlayerId != null && !IsAlly(target))
        {
            DeviceHits++;
            if (_current is { Gear: 0 }) DeviceDigs++;
        }
        if (target.UnitCard?.Health?.Health?.HealthType == HealthType.Objective) ObjectiveShots++;
    }

    // Whether a weapon mode's hit damage can apply to the unit, by the zone's targeting rule
    // (Unit.ContainsLabelOrIsUnitType): a damage effect with no unit-type or label filter, or one listing the unit's
    // type and labels. Projectile weapons without a tool hit effect carry their damage on the projectile: allowed.
    public static bool CanDamage(Tool? tool, Unit target)
    {
        var effect = tool switch
        {
            ToolShot s => s.HitEffect, ToolSpinup s => s.HitEffect, ToolThrow t => t.HitEffect, ToolMelee m => m.HitEffect, _ => null
        };
        var objective = IsObjective(target);
        // Cubes only take a damage effect's objective_damage: in the live catalogue that is every hero's tool (gear 0)
        // melee and no weapon, so a weapon without a tool hit effect never counts against one.
        return effect == null ? !objective && tool is ToolShot or ToolSpinup or ToolThrow : DamageApplies(effect, target, objective);
    }

    private static bool DamageApplies(InstEffect effect, Unit target, bool objective)
    {
        if (effect.Targeting is { } t && !Targets(t, target)) return false;
        return effect switch
        {
            InstEffectDamage d => objective ? d.Damage?.ObjectiveDamage > 0f
                : target.UnitCard?.Health?.Health?.HealthType != HealthType.World || d.Damage?.WorldDamage > 0f,
            InstEffectBunch b => b.Instant?.Any(i => DamageApplies(i, target, objective)) == true,
            InstEffectAllUnitsBunch b => b.Instant?.Any(i => DamageApplies(i, target, objective)) == true,
            _ => false
        };
    }

    // Where the bot walks for a cube: the middle of its footprint at its floor (a cube's position is its corner), to
    // just outside the footprint, within tool reach.
    // A pickup is walked onto; a crate or cube is stood beside.
    private static (Vector3, float) ObjectiveGoal(Unit u) =>
        u.PickupUnitData != null ? (Floor(u), 0.4f) : (CubeGoal(u), CubeReach(u));
    private static Vector3 CubeGoal(Unit cube) => new(cube.GetMidpoint().X, cube.Transform.Position.Y, cube.GetMidpoint().Z);
    private static float CubeReach(Unit cube) =>
        (cube.UnitCard?.Size is { } s ? Math.Max((float)s.x, s.z) * 0.5f : 0.5f) + 1.2f;

    // A weapon mode's splash radius (InstEffectSplashDamage in its hit effect), 0 without one.
    public static float SplashRadius(Tool? tool)
    {
        var effect = tool switch
        {
            ToolShot s => s.HitEffect, ToolSpinup s => s.HitEffect, ToolThrow t => t.HitEffect, ToolMelee m => m.HitEffect, _ => null
        };
        return effect == null ? 0f : Splash(effect);
        static float Splash(InstEffect e) => e switch
        {
            InstEffectSplashDamage s => s.Radius,
            // A spawned area that hurts opponents (Eliza's chem grenade cloud): its aura's reach counts as splash.
            InstEffectUnitSpawn u => Databases.Catalogue.GetCard<CardUnit>(u.UnitKey)?.InitEffects?
                .Select(k => Databases.Catalogue.GetCard<CardEffect>(k)?.Effect)
                .OfType<ConstEffectAura>().Where(a => a.Targeting?.AffectedTeam == RelativeTeamType.Opponent)
                .Select(a => a.OuterRadius).DefaultIfEmpty(0f).Max() ?? 0f,
            InstEffectBunch b => b.Instant?.Select(Splash).DefaultIfEmpty(0f).Max() ?? 0f,
            InstEffectAllUnitsBunch b => b.Instant?.Select(Splash).DefaultIfEmpty(0f).Max() ?? 0f,
            _ => 0f
        };
    }

    // Trees -----------------------------------------------------------------------------------------------------
    // An enemy hero up a tree within TreeNear: when cutting the trunk would drop the tree (BotGrid.FallsWithout) and
    // the hero is hidden in the crown or the bot is already close to the trunk, the bot walks to the trunk and hits
    // its base with its tool until it breaks. A tree that would not fall, or still stands once its base is gone, is
    // remembered and the bot goes back to finding an angle (and its splash weapons).
    public const float TreeNear = 25f, CutCloseEnough = 6f, CutTimeout = 20f;
    private sealed class TreeCut
    {
        public Unit Enemy = null!; public List<(int X, int Y, int Z)> Bases = []; public (int X, int Y, int Z) Support;
        public List<List<(int X, int Y, int Z)>> Segments = [];   // the bare trunk above each base
        public List<Vector3> Stands = [];
        public int StandIndex; public float StandSince;
        public float Started, BasesGoneAt = -1f;
    }
    private TreeCut? _cut;
    private readonly HashSet<(int, int, int)> _standingTrees = [];
    private float _nextTreeCheck;
    public int TreeCuts, TreesFelled, TreesStanding, TrunkHits;
    public bool Cutting => _cut != null;

    private bool UpdateTreeCut(IBotZone zone, Unit me, BotGrid grid, float dt)
    {
        if (_cut is { } cut)
        {
            string? end = null;
            if (_retreating) end = "retreating";
            else if (cut.Enemy.IsDead || !cut.Enemy.IsActive) end = "enemy gone";
            else if (Threat is { } shooter && shooter != cut.Enemy) end = "shot by another enemy";
            else if (_clock - cut.Started > CutTimeout) { end = "took too long"; Remember(cut); }
            else if (cut.Segments.All(s => s.Any(c => !grid.TrunkAt(c))))   // every trunk severed
            {
                if (cut.BasesGoneAt < 0f) cut.BasesGoneAt = _clock;
                if (grid.AirAt(cut.Support)) { end = "tree felled"; TreesFelled++; }
                else if (_clock - cut.BasesGoneAt > 1.5f) { end = "tree still standing; finding an angle"; TreesStanding++; Remember(cut); }
            }
            if (end != null) { OnEvent?.Invoke($"tree cut ended: {end}"); _cut = null; _path.Clear(); _wp = 0; return false; }
            CutTrunk(zone, me, grid, dt, cut);
            return true;
        }
        if (_retreating || _clock < _nextTreeCheck) return false;
        _nextTreeCheck = _clock + 0.5f;
        var pos = me.Transform.Position;
        var eye = Eye(me);
        // Busy with an enemy that is not up a tree: keep fighting it.
        if (_current?.Target is { PlayerId: not null } fighting && grid.TreeUnder(fighting.Transform.Position) == null &&
            Vector3.Distance(pos, fighting.Transform.Position) <= NearbyEnemy) return false;
        foreach (var e in Foes(zone).Where(u => u.PlayerId != null && Vector3.Distance(pos, u.Transform.Position) <= TreeNear)
                     .OrderBy(u => Vector3.Distance(pos, u.Transform.Position)))
        {
            if (grid.TreeUnder(e.Transform.Position) is not { } support) continue;
            var bases = grid.TrunkBases(support);
            if (bases.Count == 0 || bases.Any(b => _standingTrees.Contains(b)) || bases.Max(b => b.Y) >= e.Transform.Position.Y - 1.5f) continue;
            var nearest = bases.Min(b => Horizontal(new Vector3(b.X + 0.5f, pos.Y, b.Z + 0.5f) - pos));
            if (grid.Visible(eye, e.GetMidpoint()) && nearest > CutCloseEnough) continue;   // in sight from here: shoot it
            if (!grid.FallsWithout(support, bases)) { foreach (var b in bases) _standingTrees.Add(b); TreesStanding++; continue; }
            var segments = bases.Select(b => grid.TrunkSegment(b)).Where(s => s.Count > 0).ToList();
            _cut = new TreeCut
            {
                Enemy = e, Bases = bases, Support = support, Started = _clock, Segments = segments, StandSince = _clock,
                Stands = segments.SelectMany(s => grid.StandsAround(s[0])).OrderBy(p => Vector3.Distance(p, pos)).ToList()
            };
            TreeCuts++;
            OnEvent?.Invoke($"cutting the tree under player {e.PlayerId} at {e.Transform.Position}: bases {string.Join(" ", bases.Select(b => $"{b.X},{b.Y},{b.Z}"))}");
            CutTrunk(zone, me, grid, dt, _cut);
            return true;
        }
        return false;
    }

    private void Remember(TreeCut cut) { foreach (var b in cut.Bases) _standingTrees.Add(b); }

    // The dig tool: the tool gear's mining mode (a short hitscan shovel/drill/blade, or a melee swing) and its reach.
    private static (byte Index, float Reach, float WorldDamage) DigTool(Unit me)
    {
        if (me.Gears.Count == 0) return (0, 0f, 0f);
        for (byte t = 0; t < 2; t++)
        {
            var tool = me.Gears[0].GetTool(t)?.Tool;
            var reach = tool switch { ToolMelee m => m.Range, ToolShot { Bullet: ToolBulletHitscan } s => s.Range, _ => 0f };
            if (reach <= 0f) continue;
            var effect = tool switch { ToolMelee m => m.HitEffect, ToolShot s => s.HitEffect, _ => null };
            return (t, reach, effect == null ? 25f : WorldDamage(effect));
        }
        return (0, 0f, 0f);
        static float WorldDamage(InstEffect e) => e switch
        {
            InstEffectDamage d => d.Damage?.WorldDamage ?? 0f,
            InstEffectBunch b => b.Instant?.Select(WorldDamage).DefaultIfEmpty(0f).Max() ?? 0f,
            _ => 0f
        };
    }

    private float _nextBlockHit;

    // The next shot of a held trigger, on the client's fixed cadence (ToolLogicShot: start + n x interval): counted
    // from when this one was due, not from the tick that sent it, so tick lag never slows a held dig or burst. After a
    // pause the cadence starts again from now.
    private float NextCycle(float due, float interval) => _clock - due < 0.25f && due > 0f ? due + interval : _clock + interval;

    // One dig-tool hit on a block, as a player's client makes it: switch to the tool gear, cast at the block and report
    // the hit where the shot lands in it. ApplyInstEffect damages the block at InsidePoint + Normal, so the normal is
    // zero (an outward one moved the hit into the air in front of the block). True when a hit was sent.
    private bool ToolHitBlock(IBotZone zone, Unit me, BotGrid grid, (int X, int Y, int Z) cell)
    {
        var (toolIndex, reach, _) = DigTool(me);
        var eye = Eye(me);
        var centre = new Vector3(cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f);
        if (reach <= 0f || Vector3.Distance(eye, centre) > reach + 0.2f || grid.ShotLandsIn(eye, cell) is not { } hitAt) return false;
        if (CurrentGearIndex(me) != 0)
        {
            SwitchTo(zone, me, 0);
            return false;
        }
        if (_clock < _nextBlockHit || _clock < _nextShot) return false;
        // Other clients animate the dig from the same events a player's client sends for its auto-fire tool
        // (ToolLogicShot): the fire loop on for the burst, and a tool fire before every hit.
        if (me.Gears[0].GetTool(toolIndex)?.Tool is { } spec && spec is ToolShot or ToolSpinup)
        {
            LoopOn(zone, 0, toolIndex, spec, dig: true);
            if (_clock < _spinReady) return false;
        }
        ToolFire(zone, toolIndex); _loopShot = _clock;
        var dir = Vector3.Normalize(centre - eye);
        var id = NewShotId();
        zone.Cast(PlayerId, new CastData { ToolIndex = toolIndex, ShotPos = eye, Shots = [new ShotData { ShotId = id, TargetPos = centre }] });
        zone.Hit(NowMs(), id, new HitData { InsidePoint = hitAt + dir * 0.05f, OutsideShift = BlockShift.None, Normal = Vector3s.Zero, TargetId = null, Crit = false });
        var timing = me.Gears[0].GetTool(toolIndex)?.Tool switch { ToolShot s => s.Timing, ToolMelee m => m.Timing, _ => null };
        _nextBlockHit = NextCycle(_nextBlockHit, Math.Max(0.15f, timing?.AttackTime ?? 0.4f));
        return true;
    }

    // Route work -------------------------------------------------------------------------------------------------
    // When no walking route reaches the goal (or the bot is stuck), it plans with dig moves (break the blocks in the way
    // with the dig tool) and crate steps (place a crate ahead and climb it). At a work waypoint it stops, does the work,
    // then walks on; work that fails for WorkTimeout seconds is forbidden and the route replanned.
    public const float WorkTimeout = 8f;
    private readonly BotBuilder _stair = new();
    private readonly HashSet<(int, int, int)> _forbidden = [];
    private int _workIndex = -1;
    private float _workSince;
    private bool _working, _planWork, _stairPlanned;
    public int Digs, StairCrates, WorkAborts, WorkPlans;

    private static bool WorkMode(string mode) => mode is "defend" or "hunt" or "objective" or "to-heal" or "retreat" or "stations" or "build" or "forward" or "cut-tree" or "ping";

    // The bot is at a work waypoint: dig or place, and hold still. Returns the point to face, or null when there is no
    // work here (walk on).
    private Vector3? WorkOnPath(IBotZone zone, Unit me, BotGrid grid, out Vector3? stepTo)
    {
        stepTo = null;
        if (_breach != null) return Breach(zone, me, grid, out stepTo);
        if (_wp >= _path.Count || _path[_wp].Action == BotGrid.PathAction.None || _path[_wp].Cells is not { Length: > 0 } cells) return null;
        var pos = me.Transform.Position;
        var w = _path[_wp];
        if (_workIndex != _wp) { _workIndex = _wp; _workSince = _clock; _stairPlanned = false; }
        var near = cells.Any(c => Horizontal(new Vector3(c.X + 0.5f, pos.Y, c.Z + 0.5f) - pos) < 1.9f && MathF.Abs(c.Y - pos.Y) < 2.5f);
        if (!near) { _workSince = _clock; return null; }   // still walking to it
        if (_clock - _workSince > WorkTimeout)
        {
            foreach (var c in cells) _forbidden.Add(c);
            WorkAborts++;
            OnEvent?.Invoke($"route work failed: {w.Action} at {string.Join(" ", cells.Select(c => $"{c.X},{c.Y},{c.Z}"))}; replanning");
            if (me.CurrentBuildInfo != null) zone.CancelBuild(PlayerId);
            _path.Clear(); _wp = 0; _nextPlan = 0f; _lastPlan = -10f; _workIndex = -1;
            return null;
        }
        if (w.Action == BotGrid.PathAction.Dig)
        {
            var blocking = cells.Where(c => !grid.AirAt(c) && grid.DigHits(c.X, c.Y, c.Z) != 0).ToList();
            if (blocking.Count == 0) return null;   // dug: walk in
            if (StartBreach(zone, me, grid, blocking)) return Breach(zone, me, grid, out stepTo);
            var eye = Eye(me);
            var cell = blocking.OrderBy(c => Vector3.Distance(eye, new Vector3(c.X + 0.5f, c.Y + 0.5f, c.Z + 0.5f))).First();
            _working = true;
            if (ToolHitBlock(zone, me, grid, cell))
            {
                Digs++;
                if (grid.AirAt(cell)) OnEvent?.Invoke($"dug {cell.X},{cell.Y},{cell.Z}");
            }
            return new Vector3(cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f);
        }
        // Build: a crate in the cell ahead, then the waypoint's climb takes the bot onto it.
        var crate = cells[0];
        if (!grid.AirAt(crate)) return null;
        _working = true;
        if (!_stairPlanned)
        {
            _stairPlanned = true;
            if (!_stair.PlanCrate(zone, me, PlayerId, crate)) { _workSince = -WorkTimeout; return null; }   // no crate device or resource
        }
        var (goal, face, _) = _stair.Tick(zone, me, grid, PlayerId, _clock);
        if (!grid.AirAt(crate)) { StairCrates++; OnEvent?.Invoke($"stair crate at {crate.X},{crate.Y},{crate.Z}"); }
        else if (_stair.Done) _workSince = -WorkTimeout;   // the placer gave up: forbid and replan next tick
        stepTo = goal;
        return face ?? new Vector3(crate.X + 0.5f, crate.Y + 0.5f, crate.Z + 0.5f);
    }

    // Sarge's C4 on a wall in the way: a player-built wall that would take BreachHits or more tool hits gets a C4 at
    // its foot (the free cell the bot stands in), then the bot backs off past the blast along the way it came and waits
    // for the bang; what is left it digs as before. One breach per wall: a failed placement falls back to digging.
    public const int BreachHits = 4;
    private sealed class BreachState
    {
        public (int X, int Y, int Z) Cell; public Vector3 Wall; public float Radius, Since; public uint? Bomb; public bool Placing = true; public Vector3? Retreat;
    }
    private BreachState? _breach;
    // Blocks a player can build (a device places them): a wall of these is built, never terrain. Blocks carry no
    // team (has_team is false for bricks, crates and sandbags), so this is how a wall is told from the map.
    private static HashSet<Key>? _builtBlocks;
    private static HashSet<Key> BuiltBlocks => _builtBlocks ??= CatalogueHelper.GetCards<CardDevice>(CardCategory.Device)
        .SelectMany(d => d.DeviceLevels ?? []).Where(k => Databases.Catalogue.GetCard(k) is CardBlock).ToHashSet();
    private readonly HashSet<(int, int, int)> _breached = [];

    private bool StartBreach(IBotZone zone, Unit me, BotGrid grid, List<(int X, int Y, int Z)> blocking)
    {
        if (blocking.Any(_breached.Contains) || !zone.CombatAllowed) return false;
        var hits = blocking.Sum(c => Math.Max(0, grid.DigHits(c.X, c.Y, c.Z)));
        if (hits < BreachHits || !blocking.Any(c => BuiltBlocks.Contains(zone.Map[c.X, c.Y, c.Z].Card.Key))) return false;
        var (slot, radius) = BotBuilder.BreachBomb(me);
        if (slot == 0) return false;
        var pos = me.Transform.Position;
        // At the wall's foot: a free floor cell beside a wall block on the bot's level, not the one the bot stands in
        // (its body would refuse the placement), nearest first; else its own cell.
        var mine = ((int)MathF.Floor(pos.X), (int)MathF.Floor(pos.Y + 0.1f), (int)MathF.Floor(pos.Z));
        var cell = mine;
        var bestD = float.MaxValue;
        foreach (var w in blocking)
        for (var dx = -1; dx <= 1; dx++)
        for (var dz = -1; dz <= 1; dz++)
        {
            var n = (w.X + dx, mine.Item2, w.Z + dz);
            var side = new Vector2(n.Item1 - w.X, n.Item3 - w.Z);
            var toBot = new Vector2(pos.X - (w.X + 0.5f), pos.Z - (w.Z + 0.5f));
            if (Vector2.Dot(side, toBot) <= 0.1f) continue;   // the bot's side of the wall only
            if (n == mine || !grid.AirAt(n) || !grid.Standable(n.Item1, n.Item2, n.Item3) || zone.UnitInCell(n.Item1, n.Item2, n.Item3)) continue;
            var d = Horizontal(new Vector3(n.Item1 + 0.5f, pos.Y, n.Item3 + 0.5f) - pos);
            if (d < bestD) { bestD = d; cell = n; }
        }
        foreach (var b in blocking) _breached.Add(b);
        _stair.OnEvent = e => OnEvent?.Invoke("breach placer: " + e);
        if (!_stair.PlanAt(zone, me, PlayerId, slot, cell, BotBuilder.Kind.Trap, "breach C4")) { _stair.OnEvent = null; return false; }
        var wall = blocking.Aggregate(Vector3.Zero, (a, c) => a + new Vector3(c.X + 0.5f, c.Y + 0.5f, c.Z + 0.5f)) / blocking.Count;
        _breach = new BreachState { Cell = cell, Wall = wall, Radius = radius, Since = _clock };
        Breaches++;
        OnEvent?.Invoke($"breach: C4 for the wall at {wall} ({hits} hits to dig)");
        return true;
    }

    private Vector3? Breach(IBotZone zone, Unit me, BotGrid grid, out Vector3? stepTo)
    {
        var b = _breach!;
        stepTo = null;
        _workSince = _clock;   // the route's work timer waits for the bang
        _working = true;
        var bombAt = new Vector3(b.Cell.X + 0.5f, b.Cell.Y, b.Cell.Z + 0.5f);
        if (b.Placing)
        {
            var (goal, face, _) = _stair.Tick(zone, me, grid, PlayerId, _clock);
            var bomb = zone.OwnedUnits(PlayerId).FirstOrDefault(u => u.UnitCard?.Data is UnitDataBomb &&
                Horizontal(u.Transform.Position - bombAt) < 1.5f && MathF.Abs(u.Transform.Position.Y - bombAt.Y) < 1.5f);
            if (bomb != null) { b.Bomb = bomb.Id; b.Placing = false; BreachBombs++; _stair.OnEvent = null; OnEvent?.Invoke($"breach: C4 placed at {bombAt}"); }
            else if (_stair.Done || _clock - b.Since > 12f)
            {
                OnEvent?.Invoke("breach: C4 not placed; digging");
                _stair.OnEvent = null;
                _breach = null; _working = false;
                return null;
            }
            stepTo = goal;
            return face ?? b.Wall;
        }
        // Placed: away from it, back along the route, until the blast has gone off.
        var live = b.Bomb is { } id && zone.OwnedUnits(PlayerId).Any(u => u.Id == id);
        if (!live || _clock - b.Since > 20f)
        {
            OnEvent?.Invoke(live ? "breach: gave up waiting" : "breach: blown");
            _breach = null; _working = false;
            _path.Clear(); _wp = 0; _nextPlan = 0f; _lastPlan = -10f; _workIndex = -1;   // the way may be open now
            return null;
        }
        var safe = b.Radius + 2.5f;
        var pos = me.Transform.Position;
        if (Horizontal(pos - bombAt) < safe)
        {
            b.Retreat ??= RetreatSpot(grid, pos, bombAt, b.Wall, safe);
            stepTo = b.Retreat;
        }
        return b.Wall;
    }

    // Somewhere at least `safe` from the bomb that the bot can walk to in a straight line over solid ground (never off
    // a ledge): directions away from the wall first, then turning further round.
    private static Vector3? RetreatSpot(BotGrid grid, Vector3 pos, Vector3 bomb, Vector3 wall, float safe)
    {
        var away = pos - wall; away.Y = 0;
        var baseAngle = away.LengthSquared() > 0.01f ? MathF.Atan2(away.Z, away.X) : 0f;
        foreach (var turn in new[] { 0f, 30f, -30f, 60f, -60f, 90f, -90f, 120f, -120f, 150f, -150f, 180f })
        {
            var a = baseAngle + turn * MathF.PI / 180f;
            var dir = new Vector3(MathF.Cos(a), 0f, MathF.Sin(a));
            // Far enough along this direction to clear the blast, measured from the bomb.
            var along = 0f;
            for (var d = 0.5f; d <= safe * 2f; d += 0.5f)
                if (Horizontal(pos + dir * d - bomb) >= safe + 0.5f) { along = d; break; }
            if (along <= 0f) continue;
            var ok = true; var p = pos;
            for (var d = 0.5f; d <= along && ok; d += 0.5f)
            {
                var next = pos + dir * d;
                var floor = grid.SurfaceAt(new Vector3(next.X, p.Y, next.Z), 1.0f, 1);
                if (floor is not { } f || MathF.Abs(f - p.Y) > 1.01f || !grid.BodyClear(new Vector3(next.X, f, next.Z))) ok = false;
                else p = new Vector3(next.X, f, next.Z);
            }
            if (ok) return p;
        }
        return null;
    }

    // Hit the lowest bare-trunk block the tool can reach from here and that a shot actually lands in; when none is,
    // walk to the next standing spot around the trunk.
    private void CutTrunk(IBotZone zone, Unit me, BotGrid grid, float dt, TreeCut cut)
    {
        var eye = Eye(me);
        var pos = me.Transform.Position;
        byte toolIndex = 0; var reach = 0f;
        for (byte t = 0; t < 2 && me.Gears.Count > 0; t++)
        {
            var r = me.Gears[0].GetTool(t)?.Tool switch { ToolMelee m => m.Range, ToolShot { Bullet: ToolBulletHitscan } s => s.Range, _ => 0f };
            if (r > 0f) { toolIndex = t; reach = r; break; }
        }
        (int X, int Y, int Z)? target = null;
        foreach (var segment in cut.Segments.Where(s => s.All(grid.TrunkAt)))
        foreach (var cell in segment)
        {
            var centre = new Vector3(cell.X + 0.5f, cell.Y + 0.5f, cell.Z + 0.5f);
            if (Vector3.Distance(eye, centre) > reach + 0.2f || grid.ShotLandsIn(eye, cell) == null) continue;
            target = cell; break;
        }
        Vector3? goal = null; Vector3? face = null;
        if (target is { } tc)
        {
            face = new Vector3(tc.X + 0.5f, tc.Y + 0.5f, tc.Z + 0.5f);
            cut.StandSince = _clock;
            if (ToolHitBlock(zone, me, grid, tc)) TrunkHits++;
        }
        else if (cut.Stands.Count > 0)
        {
            // Nothing to hit from here: the next spot around the trunk, moving on after 4 s at one.
            if (_clock - cut.StandSince > 4f) { cut.StandIndex++; cut.StandSince = _clock; }
            var stand = cut.Stands[cut.StandIndex % cut.Stands.Count];
            if (Horizontal(stand - pos) > 0.5f || MathF.Abs(stand.Y - pos.Y) > 1.2f) goal = stand;
            var low = cut.Segments.Where(s => s.All(grid.TrunkAt)).Select(s => s[Math.Min(1, s.Count - 1)]).FirstOrDefault();
            face = new Vector3(low.X + 0.5f, low.Y + 0.5f, low.Z + 0.5f);
        }
        _forcedGoal = goal; _forcedFace = face; _forcedSight = 0f; _forcedMode = "cut-tree";
        _current = null; _healGoal = null; _forced = true;
        if (zone.ForcedMotion(PlayerId, dt, BotRotation(_yaw, _pitch), AirWish())) { Shoved++; _path.Clear(); _wp = 0; }
        else Steer(zone, me, grid, dt, null);
        _forced = false;
    }

    public static bool IsObjective(Unit u) => u.UnitCard?.Health?.Health?.HealthType == HealthType.Objective;
    public static bool IsBlockbuster(Unit u) => u.UnitCard?.Labels?.Contains(UnitLabel.SupplyBlockbuster) == true;

    // The Blockbuster to go for: a pickup lying in the world (the crate already broke), else the nearest crate.
    private Unit? BlockbusterGoal(IBotZone zone, Vector3 pos)
    {
        if (FreeForAll) return null;
        return zone.Pickups().Where(p => IsBlockbuster(p) && CanTake(p)).OrderBy(p => Vector3.Distance(pos, p.Transform.Position)).FirstOrDefault()
               ?? zone.Blockbusters().OrderBy(c => Vector3.Distance(pos, c.Transform.Position)).FirstOrDefault();
    }

    // A pickup this bot may take: one for anyone (Neutral) or for its own team.
    private bool CanTake(Unit pickup) => pickup.CanPickUp && (pickup.Team == TeamType.Neutral || pickup.Team == Team);

    // As a player's client does, a pickup the hero touches is taken.
    public int PickupsTaken;
    private void TakePickups(IBotZone zone, Unit me)
    {
        var mid = me.GetMidpoint();
        foreach (var p in zone.Pickups().ToList())
        {
            if (!CanTake(p)) continue;
            var d = p.GetMidpoint() - mid;
            if (d.X * d.X + d.Z * d.Z > PickupReach * PickupReach || MathF.Abs(d.Y) > 1.6f) continue;
            zone.Pickup(PlayerId, p.Id); PickupsTaken++;
            OnEvent?.Invoke($"took {p.UnitCard?.Id} at {p.Transform.Position}");
        }
    }
    public const float PickupReach = 1.1f;

    // The point of a unit's box nearest to `from` (a cube is hit on its surface, not at its centre).
    private static Vector3 Nearest(Unit u, Vector3 from)
    {
        var size = u.UnitCard?.Size;
        var half = new Vector3((size?.x ?? 1) * 0.5f, (size?.y ?? 2) * 0.5f, (size?.z ?? 1) * 0.5f);
        return Vector3.Clamp(from, u.GetMidpoint() - half, u.GetMidpoint() + half);
    }

    // With no enemy hero nearby and the enemy's damageable cube within reach of its tool's melee, the bot hits the cube.
    // A Blockbuster crate comes before any cube: while one is down, the bot breaks it instead.
    private Choice? CubeChoice(IBotZone zone, Unit me, List<Unit> enemies)
    {
        if (EnemyNearby(me, enemies) || me.Gears.Count == 0) return null;
        var eye = Eye(me);
        var crates = FreeForAll ? [] : zone.Blockbusters().ToList();
        var cube = (crates.Count > 0 ? crates : ExposedEnemyCubes(zone)).OrderBy(u => Vector3.Distance(eye, Nearest(u, eye))).FirstOrDefault();
        if (cube == null) return null;
        for (byte t = 0; t < 2; t++)
        {
            // The tool's mining mode: a melee swing or a short hitscan (Vander's electric shovel).
            var tool = me.Gears[0].GetTool(t)?.Tool;
            var range = tool switch { ToolMelee m => m.Range, ToolShot { Bullet: ToolBulletHitscan } s => s.Range, _ => 0f };
            if (range <= 0f || !CanDamage(tool, cube)) continue;
            if (Vector3.Distance(eye, Nearest(cube, eye)) > range + 0.5f) return null;
            return new Choice
            {
                Gear = 0, Tool = t, Target = cube, Score = 10f, Label = (me.Gears[0].Card.Id ?? "tool") + (IsBlockbuster(cube) ? "#blockbuster" : "#cube"),
                Rule = new BotProfileRule { Intent = "attack", Min = 0f, Max = 999f, Best = 999f, Weight = 10f }
            };
        }
        return null;
    }

    private static bool Targets(EffectTargeting t, Unit u)
    {
        if (u.UnitCard is not { } card) return false;
        if (t.AffectedLabels is { Count: > 0 } labels && card.Labels?.Intersect(labels).Any() != true) return false;
        return t.AffectedUnits is not { Count: > 0 } types || card.Data != null && types.Contains(card.Data.Type);
    }

    // Enemy heroes within NearbyEnemy keep the bot on them; beyond that it plays the objective.
    public const float NearbyEnemy = 30f;
    private TeamType EnemyTeam => Team == TeamType.Team1 ? TeamType.Team2 : TeamType.Team1;
    private static bool EnemyNearby(Unit me, IEnumerable<Unit> enemies) =>
        enemies.Any(e => Vector3.Distance(me.Transform.Position, e.Transform.Position) <= NearbyEnemy);

    private void ResolveRay(IBotZone zone, BotGrid grid, ulong id, Vector3 origin, Vector3 dir, float range, Unit me, bool allies, Unit? extra = null)
    {
        var end = origin + dir * range;
        var blocked = grid.FirstBlocked(origin, end);
        var limit = blocked ?? end;
        Unit? hitUnit = null; var hitPoint = limit; var bestDistance = Vector3.Distance(origin, limit);
        foreach (var u in extra == null ? ShotTargets(zone, allies) : ShotTargets(zone, allies).Append(extra))
        {
            if (!HitsUnit(u, origin, limit, 0f, out var p)) continue;
            var dist = Vector3.Distance(origin, p);
            if (dist < bestDistance) { bestDistance = dist; hitUnit = u; hitPoint = p; }
        }
        if (hitUnit != null && hitUnit == extra) ChargeShots++;
        if (hitUnit == null && blocked == null) return;   // a miss into the air
        SendHit(zone, id, hitPoint + dir * 0.05f, dir, hitUnit);
    }

    private void SendHit(IBotZone zone, ulong id, Vector3 point, Vector3 dir, Unit? target)
    {
        zone.Hit(NowMs(), id, new HitData
        {
            InsidePoint = point,
            OutsideShift = BlockShift.None,
            Normal = Vector3s.Zero,   // as a client's raycast hit: a 1 m normal moved block damage into the air in front of the block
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
        if (zone.LivingHeroes().Concat(Foes(zone)).Distinct()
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
            SendMove(zone, me, grid, pos, Vector3.Zero, false, false);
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
        foreach (var u in zone.LivingHeroes().Concat(Foes(zone)).Distinct())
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
            EndDash(zone, me, grid, hit != null ? "hit " + (hit.UnitCard?.Id ?? "unit") : "hit a block");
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
            SendMove(zone, me, grid, next, d.Direction * d.Speed, true, false);
        }
        if (blocked || _clock >= d.FlyUntil)
        {
            if (d.HitWithoutCollision)   // PlayerMovementDash.CreateMissHit: 0.3 m ahead of the camera; the zone treats it as a miss
                zone.DashHit(PlayerId, d.Tool, new HitData { InsidePoint = eye + d.Direction * 0.3f, OutsideShift = BlockShift.None,
                    Normal = ZoneTransformHelper.ToVector3s(-d.Direction * 0.1f), TargetId = null, Crit = false });
            EndDash(zone, me, grid, blocked ? "body blocked" : "time");
        }
    }

    private void EndDash(IBotZone zone, Unit me, BotGrid grid, string why)
    {
        var target = _dash?.Target;
        OnEvent?.Invoke($"dash ended: {why}; moved {Horizontal(me.Transform.Position - _dashFrom):0.0} m, target now " +
                        $"{(target == null ? -1 : Vector3.Distance(me.Transform.Position, target.Transform.Position)):0.0} m");
        _dash = null;
        SendMove(zone, me, grid, me.Transform.Position, Vector3.Zero, false, false);
        _lastPlan = -10f;   // replan from where the dash ended
    }

    private void SendMove(IBotZone zone, Unit me, BotGrid grid, Vector3 position, Vector3 velocity, bool dash, bool jump)
    {
        _velocity = velocity;
        var local = Vector3.Transform(velocity, Quaternion.Inverse(Quaternion.CreateFromYawPitchRoll(_yaw, 0f, 0f)));
        zone.Move(me.Id, NowMs(), new ZoneTransform
        {
            Position = position,
            Rotation = BotRotation(_yaw, _pitch),
            LocalVelocity = ZoneTransformHelper.ToVector3s(local),
            IsCrouch = !dash && grid.Swimming(position),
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
        var grid = MakeGrid(zone);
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
                RelativeTeamType.Friendly => zone.LivingHeroes().Where(IsAlly),
                // Opponent orbs (Genie's jinx) also stop on enemy devices, as on the client's unit colliders.
                RelativeTeamType.Opponent => Foes(zone).Concat(EnemyDevices(zone)),
                _ => zone.LivingHeroes().Concat(Foes(zone)).Concat(EnemyDevices(zone)).Distinct()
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
                Normal = Vector3s.Zero, TargetId = touched?.Id, Crit = false
            });
            CountHit(touched);
            orb.Done = true;
        }
    }

    private void TickFlights(IBotZone zone, float dt)
    {
        if (_flights.Count == 0) return;
        var grid = MakeGrid(zone);
        var enemies = Foes(zone).Concat(EnemyCubes(zone)).Concat(EnemyDevices(zone).Where(Shootable)).ToList();   // enemy cubes and devices stop projectiles too
        var withAllies = enemies.Concat(zone.LivingHeroes().Where(u => IsAlly(u) && u.PlayerId != PlayerId)).ToList();
        for (var i = _flights.Count - 1; i >= 0; i--)
        {
            var f = _flights[i];
            var targets = f.Allies ? withAllies : enemies;
            var done = false;
            var landed = f.Position;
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
                        Normal = Vector3s.Zero, TargetId = u.Id, Crit = false });
                    CountHit(u);
                    done = true; landed = p;
                    break;
                }
                if (done) break;
                if (grid.FirstBlocked(from, to) is { } wall)
                {
                    zone.Hit(NowMs(), f.ShotId, new HitData { InsidePoint = wall, OutsideShift = BlockShift.None,
                        Normal = Vector3s.Zero, TargetId = null, Crit = false });
                    done = true; landed = wall;
                    break;
                }
                f.Position = to;
                if (f.Age >= f.Timeout || f.Position.Y < -10f || f.Age * 50 > MaxProjectileSteps)
                {
                    if (f.HitOnTimeout)
                        zone.Hit(NowMs(), f.ShotId, new HitData { InsidePoint = f.Position, OutsideShift = BlockShift.None,
                            Normal = Vector3s.Zero, TargetId = null, Crit = false });
                    done = true; landed = f.Position;
                }
            }
            if (!done) continue;
            zone.DropProjectile(f.ShotId);
            _flights.RemoveAt(i);
            if (f.Teleport) LandTeleport(zone, landed, f.Velocity);
        }
    }
}
