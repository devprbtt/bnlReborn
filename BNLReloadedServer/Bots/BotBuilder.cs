using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.Bots;

// Build phase for server bots, the same plan as the client bot harness (RebornBotBuilder): around its team's nearest
// objective and facing the nearest enemy objective, support devices (turrets, stations, hero specials) behind it, a
// level three-high wall of the bot's toughest plain block in its own lane, and floor traps in front of the wall. The
// lanes of a team's bots line up into one wall with one-cell doors between them; every segment shares the team's
// wall top, so low ground is filled up to it instead of the wall following the terrain. A bot that finishes while
// the build phase lasts thickens its segment with more rows (Extend) instead of idling. Each hero
// block goes where it does its job (DeviceRole): turrets and tesla coils at both ends of the wall, landmine traps
// (gravity wells, acid, toxic waste) in front of it, the first portal at home; the second portal and drills go
// forward once the build barrier is down (PlanForward), bombs are for walls in the bot's way (ServerBot's breach).
// With the wall rows done and build time left, the bot improves the base (Improve) instead of standing still: what its
// hero is best at first (Cogwheel's mortars, a healer's heal + ammo sets, turrets, traps), then radars spread over the
// team's half, more stations, and blocks armouring the team's cube. Mid-match Cogwheel rebuilds mortars when he has
// none (PlanForward). Nothing is planned beyond a standing barrier. Movement blocks are left for the match; 25% of the resource is kept
// in reserve.
//
// A placement is made the way a client makes one (ToolLogicBuild + BuildGhostController.Place): the cell is checked
// with the client's placement rules (BuildHelper.ValidatePlacementDevice, floor attachment), then StartBuild, a hold
// for the build time, and a build-tool cast with a hit on the supporting block's top face. The zone's own build
// effect re-checks resource, cell and attachment. A placement counts only when the zone shows it: the cell holds the
// block, or a new unit of the bot's with the placed card stands there.
public sealed class BotBuilder
{
    private const float Reserve = 0.25f, PlaceTimeout = 15f, ReachTimeout = 10f, StandOff = 2f, ConfirmWait = 1.2f;
    private const int GroundSearch = 10, WallHalfWidth = 3, Attempts = 3;
    public const int WallHeight = 3, WallRows = 3, MaxFill = 5;

    public enum Kind { Wall, Trap, Support }

    public sealed class Task
    {
        public Kind Kind; public int Slot; public Key Device; public Key Placed; public bool IsUnit; public int Height = 1;
        public int X, Y, Z;               // the bottom cell the block or device occupies
        public Vector3 Stand;             // where the bot stands to place it
        public int Shifts;
        public (int X, int Y, int Z)? Planned;
    }

    private enum Stage { Approach, Holding, Confirming }

    private readonly List<Task> _tasks = [];
    private readonly HashSet<uint> _knownUnits = [];
    private int _index, _attempt;
    private bool _planned;
    private Stage _stage;
    private float _taskStarted, _placeStarted, _bestReach = float.MaxValue, _holdUntil, _fireAt, _confirmUntil, _startResource, _nextGearSwitch;
    private bool _fired;
    private ulong _shotId;

    public int Blocks, Devices, Traps, Failures, Unreachable, Rejected, StationTasks;
    public float Spent;
    public IReadOnlyList<Task> Tasks => _tasks;
    public bool Done => _planned && _index >= _tasks.Count;
    public bool Planned => _planned;
    private string _lastEvent = "";
    public Action<string>? OnEvent { get; set; }
    public string LastEvent { get => _lastEvent; private set { _lastEvent = value; OnEvent?.Invoke(value); } }

    public void Reset() { _keepReserve = false; _badSpots.Clear(); _planned = false; _tasks.Clear(); _index = 0; _knownUnits.Clear(); _stage = Stage.Approach; }

    // The wall this build phase's plan laid out, which Extend thickens row by row.
    private bool _hasWall;
    private int _wallSlot, _wallTop, _rows, _near;
    private Vector3 _wallCentre, _toward, _right;
    public int Rows => _rows;
    public int WallTop => _wallTop;

    // Placement rules -------------------------------------------------------------------------------------------

    // The client's check for a floor placement of `device` with its bottom cell at (x, y, z): every occupied cell is
    // in the map and empty or replaceable (never the locked build-blocker), nothing stands in it, and the block below
    // can carry it (present, not 'grounded', not a walk-through slope or gate). Prefab supports (crates) are allowed:
    // the client tests their top face, which the zone's attachment check (GetValidFaces) repeats.
    public static bool CanPlaceOnFloor(MapBinary map, CardDevice device, Card? placed, int x, int y, int z, Func<int, int, int, bool> unitInCell) =>
        PlaceRefusal(map, device, placed, x, y, z, unitInCell) == null;

    // Why the floor placement is refused, or null when it is allowed.
    public static string? PlaceRefusal(MapBinary map, CardDevice device, Card? placed, int x, int y, int z, Func<int, int, int, bool> unitInCell)
    {
        if (!device.AttachFloor) return "no floor attachment";
        var size = placed is CardUnit { Size: { } s } ? s : new Vector3s(1, 1, 1);
        for (var i = x; i < x + Math.Max((int)size.x, 1); i++)
        for (var j = y; j < y + Math.Max((int)size.y, 1); j++)
        for (var k = z; k < z + Math.Max((int)size.z, 1); k++)
        {
            if (i < 0 || j < 0 || k < 0 || i >= map.SizeX || j >= map.SizeY || k >= map.SizeZ) return "outside the map";
            var block = map[i, j, k];
            if (block.IsLocked || !block.IsAir && !block.IsReplaceable) return $"{block.Card.Id} at {i},{j},{k}";
            if (unitInCell(i, j, k)) return $"a unit at {i},{j},{k}";
        }
        if (y - 1 < 0) return "no floor";
        var below = map[x, y - 1, z];
        return !below.IsAir && !below.IsGrounded && !(below.Card.IsVisualSlope && below.VData != 0) && !below.IsPassable ? null : $"floor {below.Card.Id}";
    }

    // The ground surface (first clear cell above a supporting one) nearest height `near` in column (x, z).
    public static bool GroundAt(BotGrid grid, int x, int z, int near, int search, out int y)
    {
        for (var d = 0; d <= search; d++)
        foreach (var cy in d == 0 ? [near] : new[] { near + d, near - d })
            if (grid.Clear(x, cy, z) && grid.Supports(x, cy - 1, z)) { y = cy; return true; }
        y = 0;
        return false;
    }

    public static float BuildTime(Unit me, CardDevice device, Card? placed, ToolBuild tool, CardMatch? match)
    {
        var time = placed switch { CardUnit u => u.BuildTime ?? 0f, CardBlock b => b.BuildTime ?? 0f, _ => 0f };
        if (match?.DevicesLogic?.BuildTimeModifiers?.TryGetValue(device.Key, out var modifier) == true) time *= modifier;
        if (tool.BuildModifier > 0f) time /= tool.BuildModifier;
        var buff = me.GetBuff(BuffType.BuildSpeed);
        return buff <= -1f ? 0f : time / (1f + buff);
    }

    // Planning --------------------------------------------------------------------------------------------------

    // The cubes a team defends and attacks: the one at the front of each team's line queue (the only one that can be
    // damaged), else the nearest living one.
    public static (Unit? Own, Unit? Enemy) FrontCubes(IBotZone zone, TeamType team, Vector3 from)
    {
        var enemyTeam = team == TeamType.Team1 ? TeamType.Team2 : TeamType.Team1;
        var own = zone.ExposedObjectives(team).OrderBy(o => Vector3.Distance(from, o.Transform.Position)).FirstOrDefault()
                  ?? zone.Objectives().Where(o => o.Team == team).OrderBy(o => Vector3.Distance(from, o.Transform.Position)).FirstOrDefault();
        var at = own?.Transform.Position ?? from;
        var enemy = zone.ExposedObjectives(enemyTeam).OrderBy(o => Vector3.Distance(at, o.Transform.Position)).FirstOrDefault()
                    ?? zone.Objectives().Where(o => o.Team == enemyTeam).OrderBy(o => Vector3.Distance(at, o.Transform.Position)).FirstOrDefault();
        return (own, enemy);
    }

    private static (Vector3 Origin, Vector3 Toward, Vector3 Right) Frame(Unit? own, Unit? enemy, Vector3 fallback)
    {
        var origin = own == null ? fallback : FootprintCentre(own);
        var toward = (enemy == null ? origin + Vector3.UnitZ : FootprintCentre(enemy)) - origin; toward.Y = 0;
        toward = MathF.Abs(toward.X) > MathF.Abs(toward.Z) ? new Vector3(MathF.Sign(toward.X), 0, 0) : new Vector3(0, 0, toward.Z < 0 ? -1 : 1);
        return (origin, toward, new Vector3(toward.Z, 0, -toward.X));
    }

    // The middle of a unit's floor footprint: objectives are placed by their corner.
    public static Vector3 FootprintCentre(Unit u)
    {
        var p = u.Transform.Position;
        return u.UnitCard?.Size is { } s ? new Vector3(p.X + s.x * 0.5f, p.Y, p.Z + s.z * 0.5f) : p;
    }

    // Where a team keeps its paired heal and ammo stations: two sets beside its front cube, on its own side, and one in
    // the middle of the map (on its own half of the line between the two front cubes). Order is fill order.
    public static List<Vector3> StationSites(IBotZone zone, TeamType team, Vector3 from)
    {
        var (own, enemy) = FrontCubes(zone, team, from);
        var (origin, toward, right) = Frame(own, enemy, from);
        var size = own?.UnitCard?.Size;
        var behind = (size == null ? 1f : Math.Max((float)size.Value.x, size.Value.z) * 0.5f) + 2.5f;
        var sites = new List<Vector3> { origin - toward * behind + right * 3f };
        if (enemy != null)
        {
            var mid = Vector3.Lerp(origin, enemy.Transform.Position, 0.45f);
            sites.Add(mid);
        }
        sites.Add(origin - toward * behind - right * 3f);
        return sites;
    }

    public const int StationSets = 3;            // the team keeps more than two heal + ammo sets standing
    public const float SiteRadius = 6f;

    public static bool IsHealStation(Unit u) => u.UnitCard?.Id?.Contains("heal_station") == true;
    public static bool IsAmmoStation(Unit u) => u.UnitCard?.Id?.Contains("ammo_resupply") == true;

    // Whether a heal station and an ammo station of the team both stand within SiteRadius of the site.
    public static bool SiteHasSet(IEnumerable<Unit> teamDevices, Vector3 site)
    {
        bool heal = false, ammo = false;
        foreach (var u in teamDevices)
        {
            if (Horizontal(u.Transform.Position - site) > SiteRadius) continue;
            heal |= IsHealStation(u); ammo |= IsAmmoStation(u);
        }
        return heal && ammo;
    }

    private static (int Heal, int Ammo) StationSlots(Unit me)
    {
        int heal = 0, ammo = 0;
        foreach (var (slot, data) in me.Devices.OrderBy(kv => kv.Key))
        {
            var device = Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey);
            if (device?.Id == null || Placed(me, device) is not CardUnit u) continue;
            if (heal == 0 && u.Id?.Contains("heal_station") == true) heal = slot;
            if (ammo == 0 && u.Id?.Contains("ammo_resupply") == true) ammo = slot;
        }
        return (heal, ammo);
    }

    // The sites this healer looks after: site i goes to healer i mod (healers on the team); a lone healer keeps all.
    private static IEnumerable<int> MySites(int count, int healerIndex, int healers) =>
        Enumerable.Range(0, count).Where(i => healers <= 1 || i % healers == healerIndex);

    // Paired station tasks for every site of this healer that lacks a full set. Returns how many sets it planned.
    private int AddStationTasks(IBotZone zone, Unit me, BotGrid grid, int healerIndex, int healers)
    {
        var (healSlot, ammoSlot) = StationSlots(me);
        if (healSlot == 0 || ammoSlot == 0) return 0;
        var (own, enemy) = FrontCubes(zone, me.Team, me.Transform.Position);
        var (_, toward, right) = Frame(own, enemy, me.Transform.Position);
        var sites = StationSites(zone, me.Team, me.Transform.Position);
        var devices = zone.TeamDevices(me.Team).ToList();
        var sets = 0;
        foreach (var i in MySites(sites.Count, healerIndex, healers))
        {
            var site = sites[i];
            if (SiteHasSet(devices, site)) continue;
            var near = (int)MathF.Floor(site.Y + 0.1f);
            var before = _tasks.Count;
            AddGroundTask(grid, me, Kind.Support, healSlot, site - right * 0.75f, -toward, near, station: true);
            AddGroundTask(grid, me, Kind.Support, ammoSlot, site + right * 0.75f, -toward, near, station: true);
            if (_tasks.Count > before) sets++;
        }
        return sets;
    }

    // Mid-match: re-plan only the station sets this healer's sites are missing. True when there is work.
    public bool PlanStations(IBotZone zone, Unit me, BotGrid grid, uint playerId, int healerIndex, int healers)
    {
        Reset();
        _planned = true;
        _startResource = me.Resource;
        var sets = AddStationTasks(zone, me, grid, healerIndex, healers);
        foreach (var u in zone.OwnedUnits(playerId)) _knownUnits.Add(u.Id);
        if (sets > 0) LastEvent = $"stations: {sets} missing set(s), {_tasks.Count} tasks, resource {me.Resource}";
        return _tasks.Count > 0;
    }

    // The bot's toughest plain solid full-cube block device (brick or sandbag over a crate; no special blocks such as
    // ice), cheaper on a tie: the slot, or 0 without one.
    public static int WallSlot(Unit me)
    {
        int slot = 0; float health = -1f, cost = float.MaxValue;
        foreach (var (s, data) in me.Devices.OrderBy(kv => kv.Key))
        {
            var device = Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey);
            if (device?.Id == null || !device.FullBlock ||
                Placed(me, device) is not CardBlock { Solid: true, Visual.Type: BlockVisualType.Cube, Special: null } block) continue;
            var hp = block.Health?.MaxHealth ?? 0f;
            if (hp > health || hp == health && data.TotalCost < cost) { health = hp; cost = data.TotalCost; slot = s; }
        }
        return slot;
    }

    // The bot's cheapest solid full-cube block device (a crate), for stair steps: the slot, or 0 without one.
    public static int CrateSlot(Unit me)
    {
        int slot = 0; var cost = float.MaxValue;
        foreach (var (s, data) in me.Devices.OrderBy(kv => kv.Key))
        {
            var device = Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey);
            if (device?.Id == null || !device.FullBlock || Placed(me, device) is not CardBlock { Solid: true, Visual.Type: BlockVisualType.Cube }) continue;
            if (data.TotalCost < cost) { cost = data.TotalCost; slot = s; }
        }
        return slot;
    }

    // One crate in `cell`, placed from where the bot stands (a stair step on its route). False without a crate device
    // or the resource for it.
    public bool PlanCrate(IBotZone zone, Unit me, uint playerId, (int X, int Y, int Z) cell) =>
        PlanAt(zone, me, playerId, CrateSlot(me), cell, Kind.Wall, "stair crate");

    // One device from `slot` in exactly `cell`, placed from where the bot stands. False without the device or the
    // resource for it.
    public bool PlanAt(IBotZone zone, Unit me, uint playerId, int slot, (int X, int Y, int Z) cell, Kind kind, string what)
    {
        Reset();
        _planned = true;
        _startResource = me.Resource;
        if (slot == 0 || !me.Devices.TryGetValue(slot, out var data) || me.Resource < data.TotalCost) return false;
        var device = Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey)!;
        var placed = Placed(me, device);
        if (placed == null) return false;
        _tasks.Add(new Task { Kind = kind, Slot = slot, Device = device.Key, Placed = placed.Key, IsUnit = placed is CardUnit,
            X = cell.X, Y = cell.Y, Z = cell.Z, Stand = me.Transform.Position, Shifts = 4 });   // exactly this cell
        foreach (var u in zone.OwnedUnits(playerId)) _knownUnits.Add(u.Id);
        LastEvent = $"{what} at {cell.X},{cell.Y},{cell.Z}";
        return true;
    }

    // What a hero block is for, from the unit it places.
    public enum Role { Block, Support, Defence, Trap, Bomb, Portal, Drill, Artillery }

    public static Role DeviceRole(Card? placed) => placed switch
    {
        CardUnit { Data: UnitDataMortar } => Role.Artillery,
        CardUnit { Data: UnitDataBomb } => Role.Bomb,
        CardUnit { Data: UnitDataLandmine } => Role.Trap,
        CardUnit { Data: UnitDataTurret or UnitDataTeslaCoil } => Role.Defence,
        CardUnit { Data: UnitDataPortal } => Role.Portal,
        CardUnit { Data: UnitDataDrill } => Role.Drill,
        CardUnit => Role.Support,
        _ => Role.Block
    };

    public static Role SlotRole(Unit me, int slot) =>
        me.Devices.TryGetValue(slot, out var d) && Databases.Catalogue.GetCard<CardDevice>(d.DeviceKey) is { } device
            ? DeviceRole(Placed(me, device)) : Role.Block;

    // The bot's wall breaker: a bomb with a short fuse that hurts blocks (Sarge's C4, 8 s, 350 world damage), as
    // (slot, splash radius); (0, 0) without one. The match bomb (12 s) is too slow for a wall in the way.
    public const float BreachFuseMax = 10f;
    public static (int Slot, float Radius) BreachBomb(Unit me)
    {
        foreach (var (slot, data) in me.Devices.OrderBy(kv => kv.Key))
        {
            if (Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey) is not { } device ||
                Placed(me, device) is not CardUnit { Data: UnitDataBomb bomb } || bomb.Timeout > BreachFuseMax) continue;
            var splash = SplashOf(bomb.TriggerEffect);
            if (splash is { WorldDamage: > 0f }) return (slot, splash.Value.Radius);
        }
        return (0, 0f);
    }

    public static (float WorldDamage, float Radius)? SplashOf(InstEffect? effect) => effect switch
    {
        InstEffectSplashDamage s => (s.Damage?.WorldDamage ?? 0f, s.Radius),
        InstEffectBunch b => b.Instant?.Select(SplashOf).FirstOrDefault(x => x != null),
        _ => null
    };

    // After the build barrier drops, the hero blocks that belong forward: the second portal (a portal pair links home
    // with the middle of the map) and a drill aimed at the enemy cube. Planned at the team's side of the middle, in
    // the bot's lane. True when there is work.
    public bool PlanForward(IBotZone zone, Unit me, BotGrid grid, uint playerId, bool drill)
    {
        Reset();
        _planned = true;
        _startResource = me.Resource;
        var pos = me.Transform.Position;
        var (own, enemy) = FrontCubes(zone, me.Team, pos);
        if (own == null || enemy == null) return false;
        var (origin, toward, right) = Frame(own, enemy, pos);
        var mid = Vector3.Lerp(origin, enemy.Transform.Position, 0.45f);
        var near = (int)MathF.Floor(mid.Y + 0.1f);
        var owned = zone.OwnedUnits(playerId).ToList();
        var lane = LaneOffset(zone, me);
        // Cogwheel with no mortar standing has no volley: two new ones beside him, a step back toward home, first.
        var mortarSlot = SlotsOf(me, p => DeviceRole(p) == Role.Artillery).FirstOrDefault();
        if (mortarSlot > 0 && !owned.Any(u => !u.IsDead && IsMortar(u.UnitCard)))
        {
            var here = (int)MathF.Floor(pos.Y + 0.1f);
            foreach (var side in new[] { 1.5f, -1.5f })
                AddGroundTask(grid, me, Kind.Support, mortarSlot, pos - toward * 2f + right * side, -toward, here);
        }
        foreach (var (slot, data) in me.Devices.OrderBy(kv => kv.Key))
        {
            var device = Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey);
            var placed = device == null ? null : Placed(me, device);
            switch (DeviceRole(placed))
            {
                case Role.Portal when owned.Count(u => u.Key == placed!.Key) == 1:
                    AddGroundTask(grid, me, Kind.Support, slot, mid + right * lane, -toward, near);
                    break;
                case Role.Drill when drill:
                    // Stood behind it, so the build direction (eye to cell) points at the enemy.
                    AddGroundTask(grid, me, Kind.Support, slot, mid + toward * 2f + right * lane, -toward, near);
                    break;
            }
        }
        foreach (var u in owned) _knownUnits.Add(u.Id);
        if (_tasks.Count > 0) LastEvent = $"forward: {_tasks.Count} task(s) ({_tasks.Count(t => IsMortar(Databases.Catalogue.GetCard(t.Placed)))} mortars) at {mid}, resource {me.Resource}";
        return _tasks.Count > 0;
    }

    // The bot's lane across its team's line: its rank among the team's bots (players build where they like) gives
    // 0, +1, -1, +2, -2 ... segment widths from the middle, so a bot that joins later never moves an earlier bot's lane
    // and neighbouring segments leave a one-cell door between them.
    public static float LaneOffset(IBotZone zone, Unit me)
    {
        var bots = zone.LivingHeroes().Where(u => u.Team == me.Team && u.PlayerId is { } id && BNLReloadedServer.ServerTypes.GameZone.IsBotPlayer(id))
            .Select(u => u.Id).Append(me.Id).Distinct().OrderBy(id => id).ToList();
        return LaneOffset(bots.IndexOf(me.Id));
    }

    public static float LaneOffset(int rank) => (rank % 2 == 1 ? 1 : -1) * ((rank + 1) / 2) * (WallHalfWidth * 2 + 2);

    // A turret that only turns within a narrow arc (a tiki head) is placed facing the nearest enemy objective; anything
    // else faces away from the bot, as a player's placement does.
    private static Direction2D PlaceFacing(IBotZone zone, Unit me, Card? placed, Vector3 eye, Vector3 centre)
    {
        if (placed is CardUnit { Data: UnitDataTurret { AzimuthAngle: > 0f and < 180f } } &&
            zone.Objectives().Where(o => o.Team != me.Team && o.Team != TeamType.Neutral)
                .OrderBy(o => Vector3.Distance(o.Transform.Position, centre)).FirstOrDefault() is { } enemy)
        {
            var to = FootprintCentre(enemy) - centre; to.Y = 0f;
            if (to.LengthSquared() > 0.01f) return Direction2dHelper.Calc(to);
        }
        return Direction2dHelper.Calc(eye, centre);
    }

    // Where the bot waits once the plan is done: on its own side of its wall, facing the enemy cube.
    public Vector3? ReadyAt { get; private set; }
    public Vector3? ReadyFace { get; private set; }

    public void Plan(IBotZone zone, Unit me, BotGrid grid, uint playerId, int healerIndex = -1, int healers = 0)
    {
        _planned = true;
        _startResource = me.Resource;
        _hasWall = false; _rows = 0; JobsPlanned.Clear(); _badSpots.Clear(); _mortarRetries = 0;
        var pos = me.Transform.Position;
        var (own, enemy) = FrontCubes(zone, me.Team, pos);
        var (origin, toward, right) = Frame(own, enemy, pos);
        var lane = LaneOffset(zone, me);
        var near = (int)MathF.Floor(origin.Y + 0.1f);
        // Support devices go behind the objective, clear of its footprint.
        var ownSize = own?.UnitCard?.Size;
        var behind = (ownSize == null ? 1f : Math.Max((float)ownSize.Value.x, ownSize.Value.z) * 0.5f) + 1.5f;
        var wallCentre = origin + toward * Math.Max(6f, behind + 4f) + right * lane;

        int wallSlot = WallSlot(me), trapSlot = 0;
        var support = new List<int>(); var unitTraps = new List<int>(); var defence = new List<int>();
        foreach (var (slot, data) in me.Devices.OrderBy(kv => kv.Key))
        {
            var device = Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey);
            if (device?.Id == null) continue;
            var placed = Placed(me, device);
            if (device.Id.Contains("bounce") || device.Id.Contains("fast_movement")) continue;
            switch (DeviceRole(placed))
            {
                case Role.Block when placed is CardBlock block:
                    var solid = block.Solid && block.Visual?.Type == BlockVisualType.Cube;
                    if (!solid && device.AttachFloor && trapSlot == 0) trapSlot = slot;
                    break;
                case Role.Trap: unitTraps.Add(slot); break;
                case Role.Defence: defence.Add(slot); break;
                case Role.Support: support.Add(slot); break;
                case Role.Portal: support.Add(slot); break;   // the first one at home; the second goes forward later
                case Role.Artillery: support.Add(slot); break;   // the first mortar now; Improve adds the rest
            }
        }
        _frame = new BaseFrame(origin, toward, right, lane, near, behind, wallCentre, own, healerIndex, healers);
        _jobs = null;

        // A healer builds paired heal + ammo stations at its team's station sites first; its other support devices,
        // and everyone else's, go behind the cube.
        var stationSets = 0;
        if (healerIndex >= 0)
        {
            var (healSlot, ammoSlot) = StationSlots(me);
            if (healSlot > 0 && ammoSlot > 0)
            {
                stationSets = AddStationTasks(zone, me, grid, healerIndex, healers);
                support.Remove(healSlot); support.Remove(ammoSlot);
            }
        }
        float[] sides = [-2f, 2f, -4f, 4f];
        var s = 0;
        foreach (var slot in support)
            AddGroundTask(grid, me, Kind.Support, slot, origin - toward * behind + right * (lane + sides[s++ % sides.Length]), -toward, near);
        // Turrets and tesla coils: near each end of the segment, behind the wall's rows (not in the doors), covering
        // the approach over it.
        foreach (var slot in defence)
            foreach (var end in new[] { -1f, 1f })
                AddGroundTask(grid, me, Kind.Support, slot, wallCentre + right * (end * WallHalfWidth) - toward * (WallRows + 1), -toward, near);
        if (wallSlot > 0)
        {
            // One level top for the whole team: the ground in the middle of the line (lane 0) plus the wall height.
            var line = origin + toward * Math.Max(6f, behind + 4f);
            var top = GroundAt(grid, (int)MathF.Floor(line.X), (int)MathF.Floor(line.Z), near, GroundSearch, out var ly) ? ly : near;
            _hasWall = true; _wallSlot = wallSlot; _wallTop = top + WallHeight - 1; _near = near;
            _wallCentre = wallCentre; _toward = toward; _right = right;
            AddWallRow(zone, grid, me, 0);
            _rows = 1;
        }
        if (trapSlot > 0)
            for (var i = -2; i <= 2; i += 2) AddGroundTask(grid, me, Kind.Trap, trapSlot, wallCentre + toward * 3f + right * i, -toward, near);
        var ut = 0;
        float[] trapSpots = [-1f, 1f, -3f, 3f, 0f];
        foreach (var slot in unitTraps) AddGroundTask(grid, me, Kind.Trap, slot, wallCentre + toward * 2f + right * trapSpots[ut++ % trapSpots.Length], -toward, near);

        // A standing barrier closes the map's middle: whatever lies beyond it waits for it to drop.
        var beyond = _tasks.RemoveAll(t => !grid.SameSide(pos, new Vector3(t.X + 0.5f, t.Y, t.Z + 0.5f)) || !grid.SameSide(pos, t.Stand));

        SetReady(grid, wallCentre, toward, near, origin);

        foreach (var u in zone.OwnedUnits(playerId)) _knownUnits.Add(u.Id);
        LastEvent = $"plan {_tasks.Count} tasks (support {support.Count}, defence {defence.Count}, station sets {stationSets}, wall slot {wallSlot}, trap slot {trapSlot}, " +
                    $"unit traps {unitTraps.Count}, {beyond} beyond the barrier) " +
                    $"origin {origin} ({own?.UnitCard?.Id ?? "none"}) toward {toward} lane {lane} resource {me.Resource}";
    }

    private static Card? Placed(Unit me, CardDevice device)
    {
        var level = (byte)Math.Max(1, me.DeviceLevels.GetValueOrDefault(device.GroupKey, 1));
        var key = device.DeviceKeyAtLevel(level) ?? device.DeviceLevels?.FirstOrDefault();
        return key == null ? null : Databases.Catalogue.GetCard(key.Value);
    }

    private bool AddGroundTask(BotGrid grid, Unit me, Kind kind, int slot, Vector3 at, Vector3 standDir, int near, bool station = false)
    {
        if (station) StationTasks++;
        var device = Databases.Catalogue.GetCard<CardDevice>(me.Devices[slot].DeviceKey)!;
        var placed = Placed(me, device);
        if (placed == null) return false;
        int x = (int)MathF.Floor(at.X), z = (int)MathF.Floor(at.Z);
        if (!GroundAt(grid, x, z, near, GroundSearch, out var y)) return false;
        var height = placed is CardUnit { Size: { } size } ? Math.Max(1, (int)size.y) : 1;
        for (var h = 0; h < height; h++) if (!grid.Clear(x, y + h, z)) return false;
        if (_tasks.Any(t => t.X == x && t.Z == z && Math.Abs(t.Y - y) < height) || _badSpots.Contains((x, z))) return false;
        _tasks.Add(new Task { Kind = kind, Slot = slot, Device = device.Key, Placed = placed.Key, IsUnit = placed is CardUnit, Height = height,
            X = x, Y = y, Z = z, Stand = new Vector3(x + 0.5f, y, z + 0.5f) + Vector3.Normalize(standDir) * StandOff });
        return true;
    }

    // Waiting spot: two cells back from the wall's last row on the bot's own side, on the ground.
    private void SetReady(BotGrid grid, Vector3 wallCentre, Vector3 toward, int near, Vector3 origin)
    {
        var wait = wallCentre - toward * (Math.Max(_rows, 1) + 2f);
        ReadyAt = GroundAt(grid, (int)MathF.Floor(wait.X), (int)MathF.Floor(wait.Z), near, GroundSearch, out var wy)
            ? new Vector3(MathF.Floor(wait.X) + 0.5f, wy, MathF.Floor(wait.Z) + 0.5f) : null;
        ReadyFace = (ReadyAt ?? origin) + toward * 10f + Vector3.UnitY * BotGrid.EyeHeight;
    }

    // One row of the bot's wall segment, `row` cells back from the front: each column is filled from its ground up
    // to the team's wall top, so the top is level whatever the terrain does. Ground already at or above the top is
    // wall enough; a hole deeper than MaxFill gets MaxFill blocks. Bottom-up, so every block has its support.
    private void AddWallRow(IBotZone zone, BotGrid grid, Unit me, int row)
    {
        var device = Databases.Catalogue.GetCard<CardDevice>(me.Devices[_wallSlot].DeviceKey)!;
        var placed = Placed(me, device)!.Key;
        var centre = _wallCentre - _toward * row;
        for (var i = -WallHalfWidth; i <= WallHalfWidth; i++)
        {
            var column = centre + _right * i;
            int x = (int)MathF.Floor(column.X), z = (int)MathF.Floor(column.Z);
            if (!GroundAt(grid, x, z, _wallTop - WallHeight + 1, GroundSearch, out var y)) continue;
            // Grass and other replaceable ground cover is built over, as a player's block replaces it.
            while (y > 0 && zone.Map[x, y - 1, z] is var cover && !cover.IsAir && !cover.IsSolid && cover.IsReplaceable) y--;
            if (y > _wallTop) continue;
            var stand = new Vector3(x + 0.5f, y, z + 0.5f) - _toward * StandOff;
            for (var h = y; h <= Math.Min(_wallTop, y + MaxFill - 1); h++)
            {
                var cell = zone.Map[x, h, z];
                if (!cell.IsAir && (cell.IsSolid || !cell.IsReplaceable)) continue;
                _tasks.Add(new Task { Kind = Kind.Wall, Slot = _wallSlot, Device = device.Key, Placed = placed, X = x, Y = h, Z = z, Stand = stand });
            }
        }
    }

    // The plan is done and the build phase goes on: the next row behind the bot's wall segment, while rows and
    // resource last. True when there is work.
    public bool Extend(IBotZone zone, Unit me, BotGrid grid, uint playerId)
    {
        if (!_hasWall || !Done || me.Resource < _startResource * Reserve) return false;
        while (_rows < WallRows)
        {
            _tasks.Clear(); _index = 0; _stage = Stage.Approach;
            AddWallRow(zone, grid, me, _rows++);
            var pos = me.Transform.Position;
            _tasks.RemoveAll(t => !grid.SameSide(pos, new Vector3(t.X + 0.5f, t.Y, t.Z + 0.5f)) || !grid.SameSide(pos, t.Stand));
            SetReady(grid, _wallCentre, _toward, _near, _wallCentre);
            if (_tasks.Count == 0) continue;
            foreach (var u in zone.OwnedUnits(playerId)) _knownUnits.Add(u.Id);
            LastEvent = $"extend: wall row {_rows} of {WallRows}, {_tasks.Count} blocks, top {_wallTop}, resource {me.Resource}";
            return true;
        }
        return false;
    }

    // Improving the base ----------------------------------------------------------------------------------------

    // What this build phase's plan was laid out from, for the improvement jobs.
    private sealed record BaseFrame(Vector3 Origin, Vector3 Toward, Vector3 Right, float Lane, int Near, float Behind,
        Vector3 WallCentre, Unit? Own, int HealerIndex, int Healers);
    private BaseFrame? _frame;

    // After the plan and the wall rows, while the build phase lasts and resource is above the reserve, the bot works
    // through improvement jobs instead of standing still: what its hero is best at first, then the rest.
    public enum Job { Mortars, Stations, Defence, Traps, Radars, CubeShell }
    private Queue<Job>? _jobs;
    private bool _keepReserve;
    private int _mortarRetries;
    // Columns where a device could not be placed this build phase (unreachable, refused): later jobs try elsewhere.
    private readonly HashSet<(int X, int Z)> _badSpots = [];
    public List<Job> JobsPlanned { get; } = [];

    public const int MortarTarget = 3, RadarsPerJob = 3, TrapsPerJob = 6, DefencePerJob = 2, StationSitesPerJob = 2;
    public const float RadarSpacing = 10f, TrapSpacing = 2f, DefenceSpacing = 3f;

    public static bool IsRadar(Card? placed) => placed is CardUnit { Id: { } id } && id.Contains("radar");

    private static IEnumerable<(int Slot, Card Placed)> PlacedDevices(Unit me)
    {
        foreach (var (slot, data) in me.Devices.OrderBy(kv => kv.Key))
        {
            var device = Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey);
            if (device?.Id == null || device.Id.Contains("bounce") || device.Id.Contains("fast_movement")) continue;
            if (Placed(me, device) is { } placed) yield return (slot, placed);
        }
    }

    private static List<int> SlotsOf(Unit me, Func<Card, bool> what) => PlacedDevices(me).Where(d => what(d.Placed)).Select(d => d.Slot).ToList();

    // Floor traps: landmine units (gravity well, acid, toxic waste, fire trap) and walk-through trap blocks.
    private static List<int> TrapSlots(Unit me) => SlotsOf(me, p => DeviceRole(p) == Role.Trap ||
        p is CardBlock b && !(b.Solid && b.Visual?.Type == BlockVisualType.Cube) && FloorDevice(me, p));

    private static bool FloorDevice(Unit me, Card placed) =>
        me.Devices.Values.Select(d => Databases.Catalogue.GetCard<CardDevice>(d.DeviceKey))
            .Any(d => d != null && d.AttachFloor && Placed(me, d)?.Key == placed.Key);

    // The order this bot improves its base in: Cogwheel's mortars, a healer's stations, an engineer's turrets or
    // coils, a trapper's traps first; then radars, traps, turrets and stations; last, blocks around the team's cube.
    public static List<Job> JobOrder(Unit me, bool healer)
    {
        var roles = PlacedDevices(me).Select(d => DeviceRole(d.Placed)).ToHashSet();
        var (heal, ammo) = StationSlots(me);
        bool traps = TrapSlots(me).Count > 0, radar = SlotsOf(me, IsRadar).Count > 0;
        var order = new List<Job>();
        if (roles.Contains(Role.Artillery)) order.Add(Job.Mortars);
        if (healer && heal > 0 && ammo > 0) order.Add(Job.Stations);
        if (roles.Contains(Role.Defence)) order.Add(Job.Defence);
        if (traps) order.Add(Job.Traps);
        if (radar) order.Add(Job.Radars);
        if (heal > 0 || ammo > 0) order.Add(Job.Stations);
        if (WallSlot(me) > 0) order.Add(Job.CubeShell);
        return order.Distinct().ToList();
    }

    // The plan and its wall rows are done: the next improvement job with work in it. True when there is work.
    public bool Improve(IBotZone zone, Unit me, BotGrid grid, uint playerId)
    {
        if (_frame == null || !Done || me.Resource < _startResource * Reserve) return false;
        _jobs ??= new Queue<Job>(JobOrder(me, _frame.HealerIndex >= 0));
        var pos = me.Transform.Position;
        while (_jobs.Count > 0 || MortarsShort(zone, me, playerId))
        {
            // Mortars are what his volley needs: a spot that failed is retried elsewhere (twice) before moving on.
            Job job;
            if (JobsPlanned.LastOrDefault() == Job.Mortars && MortarsShort(zone, me, playerId)) { job = Job.Mortars; _mortarRetries++; }
            else if (_jobs.Count > 0) job = _jobs.Dequeue();
            else return false;
            _tasks.Clear(); _index = 0; _stage = Stage.Approach; _keepReserve = true;
            PlanJob(zone, me, grid, playerId, job);
            _tasks.RemoveAll(t => !grid.SameSide(pos, new Vector3(t.X + 0.5f, t.Y, t.Z + 0.5f)) || !grid.SameSide(pos, t.Stand));
            if (_tasks.Count == 0) continue;
            foreach (var u in zone.OwnedUnits(playerId)) _knownUnits.Add(u.Id);
            JobsPlanned.Add(job);
            LastEvent = $"improve: {job}, {_tasks.Count} task(s), resource {me.Resource}";
            return true;
        }
        return false;
    }

    private bool MortarsShort(IBotZone zone, Unit me, uint playerId) =>
        JobsPlanned.LastOrDefault() == Job.Mortars && _mortarRetries < 2 && SlotsOf(me, p => DeviceRole(p) == Role.Artillery).Count > 0 &&
        zone.OwnedUnits(playerId).Count(u => !u.IsDead && IsMortar(u.UnitCard)) < MortarTarget;

    private static Vector3 Centre(Task t) => new(t.X + 0.5f, t.Y, t.Z + 0.5f);

    // A unit of this kind of the team's, or one this job already planned, stands within `spacing` of the spot.
    private bool Crowded(IEnumerable<Unit> units, Func<Card?, bool> kind, Vector3 at, float spacing) =>
        units.Any(u => !u.IsDead && kind(u.UnitCard) && Horizontal(u.Transform.Position - at) < spacing) ||
        _tasks.Any(t => t.Kind != Kind.Wall && Horizontal(Centre(t) - at) < spacing && kind(Databases.Catalogue.GetCard(t.Placed)));

    private static bool IsMortar(Card? c) => c is CardUnit { Data: UnitDataMortar };
    private static bool HealCard(Card? c) => c?.Id?.Contains("heal_station") == true;
    private static bool AmmoCard(Card? c) => c?.Id?.Contains("ammo_resupply") == true;

    private void PlanJob(IBotZone zone, Unit me, BotGrid grid, uint playerId, Job job)
    {
        var f = _frame!;
        var team = zone.TeamDevices(me.Team).ToList();
        var (rank, bots) = BotRank(zone, me);
        var front = Math.Max(6f, f.Behind + 4f);
        switch (job)
        {
            case Job.Mortars:
            {
                // Up to MortarTarget of his own behind the cube, for his volley (each costs more than the last).
                var slot = SlotsOf(me, p => DeviceRole(p) == Role.Artillery).FirstOrDefault();
                if (slot == 0) return;
                var have = zone.OwnedUnits(playerId).Count(u => !u.IsDead && u.UnitCard?.Data is UnitDataMortar);
                foreach (var side in new[] { 1.5f, -1.5f, 3f, -3f, 4.5f, -4.5f })
                {
                    if (have >= MortarTarget) break;
                    var at = f.Origin - f.Toward * (f.Behind + 1.5f) + f.Right * (f.Lane + side);
                    if (Crowded(team, IsMortar, at, 1.5f)) continue;
                    if (AddGroundTask(grid, me, Kind.Support, slot, at, -f.Toward, f.Near)) have++;
                }
                return;
            }
            case Job.Stations:
            {
                if (f.HealerIndex >= 0) AddStationTasks(zone, me, grid, f.HealerIndex, f.Healers);
                var (heal, ammo) = StationSlots(me);
                // Behind this bot's wall segment, and out on the flank of its lane.
                Vector3[] sites = [f.WallCentre - f.Toward * (WallRows + 2), f.Origin + f.Right * (f.Lane + (f.Lane >= 0 ? 7f : -7f)) - f.Toward * f.Behind];
                foreach (var site in sites.Take(StationSitesPerJob))
                {
                    if (heal > 0 && !Crowded(team, HealCard, site, SiteRadius))
                        AddGroundTask(grid, me, Kind.Support, heal, site - f.Right * 0.75f, -f.Toward, f.Near, station: true);
                    if (ammo > 0 && !Crowded(team, AmmoCard, site, SiteRadius))
                        AddGroundTask(grid, me, Kind.Support, ammo, site + f.Right * 0.75f, -f.Toward, f.Near, station: true);
                }
                return;
            }
            case Job.Defence:
            {
                // Covering the team's cube from its flanks, and the doors either side of this bot's segment.
                var slots = SlotsOf(me, p => DeviceRole(p) == Role.Defence);
                if (slots.Count == 0) return;
                var half = CubeHalf(f.Own);
                Vector3[] sites =
                [
                    f.WallCentre + f.Right * (WallHalfWidth + 1) - f.Toward * (WallRows + 1),
                    f.WallCentre - f.Right * (WallHalfWidth + 1) - f.Toward * (WallRows + 1),
                    f.Origin + f.Right * (half + 2f) + f.Toward, f.Origin - f.Right * (half + 2f) + f.Toward
                ];
                var n = 0;
                foreach (var at in Rotate(sites, rank))
                {
                    if (n >= DefencePerJob) break;
                    if (Crowded(team, c => DeviceRole(c) == Role.Defence, at, DefenceSpacing)) continue;
                    if (AddGroundTask(grid, me, Kind.Support, slots[n % slots.Count], at, -f.Toward, f.Near)) n++;
                }
                return;
            }
            case Job.Traps:
            {
                // In front of the doors beside this bot's segment, then in a ring around the team's cube.
                var slots = TrapSlots(me);
                if (slots.Count == 0) return;
                var sites = new List<Vector3>();
                foreach (var door in new[] { -1f, 1f })
                foreach (var ahead in new[] { 1.5f, 3f })
                    sites.Add(f.WallCentre + f.Right * (door * (WallHalfWidth + 1)) + f.Toward * ahead);
                sites.AddRange(Rotate(CubeRing(f.Own, 2), rank * 3));
                var n = 0;
                foreach (var at in sites)
                {
                    if (n >= TrapsPerJob) break;
                    if (Crowded(team, c => DeviceRole(c) == Role.Trap, at, TrapSpacing)) continue;
                    if (AddGroundTask(grid, me, Kind.Trap, slots[n % slots.Count], at, -f.Toward, f.Near)) n++;
                }
                return;
            }
            case Job.Radars:
            {
                // Spread over the team's half: ahead of the wall, at the ends of the segment, out on the flanks and
                // behind the cube, none within RadarSpacing of another of the team's.
                var slot = SlotsOf(me, IsRadar).FirstOrDefault();
                if (slot == 0) return;
                Vector3[] sites =
                [
                    f.Origin + f.Toward * (front + 6f) + f.Right * f.Lane,
                    f.WallCentre + f.Right * (WallHalfWidth + 3) - f.Toward * 2f,
                    f.WallCentre - f.Right * (WallHalfWidth + 3) - f.Toward * 2f,
                    f.Origin + f.Right * (f.Lane + (f.Lane >= 0 ? 10f : -10f)),
                    f.Origin - f.Toward * (f.Behind + 6f) + f.Right * f.Lane
                ];
                var n = 0;
                foreach (var at in sites)
                {
                    if (n >= RadarsPerJob) break;
                    if (Crowded(team, IsRadar, at, RadarSpacing)) continue;
                    if (AddGroundTask(grid, me, Kind.Support, slot, at, -f.Toward, f.Near)) n++;
                }
                return;
            }
            case Job.CubeShell:
                AddCubeShell(zone, grid, me, f.Own, rank, bots);
                return;
        }
    }

    // The bot's rank among its team's bots and how many there are (the same order as its lane).
    private static (int Rank, int Count) BotRank(IBotZone zone, Unit me)
    {
        var bots = zone.LivingHeroes().Where(u => u.Team == me.Team && u.PlayerId is { } id && BNLReloadedServer.ServerTypes.GameZone.IsBotPlayer(id))
            .Select(u => u.Id).Append(me.Id).Distinct().OrderBy(id => id).ToList();
        return (bots.IndexOf(me.Id), bots.Count);
    }

    private static IEnumerable<T> Rotate<T>(IReadOnlyList<T> items, int by) =>
        items.Count == 0 ? [] : Enumerable.Range(0, items.Count).Select(i => items[(i + by) % items.Count]);

    private static float CubeHalf(Unit? cube) => cube?.UnitCard?.Size is { } s ? Math.Max((float)s.x, s.z) * 0.5f : 1f;

    // The footprint of a cube (placed by its corner): min cell and size.
    private static (int X, int Y, int Z, int SX, int SY, int SZ)? Footprint(Unit? cube)
    {
        if (cube == null) return null;
        var p = cube.Transform.Position;
        var s = cube.UnitCard?.Size ?? new Vector3s(1, 1, 1);
        return ((int)MathF.Floor(p.X + 0.01f), (int)MathF.Floor(p.Y + 0.1f), (int)MathF.Floor(p.Z + 0.01f),
            Math.Max(1, (int)s.x), Math.Max(1, (int)s.y), Math.Max(1, (int)s.z));
    }

    // Cell centres `gap` cells out from the cube's footprint, every other cell around it.
    private static List<Vector3> CubeRing(Unit? cube, int gap)
    {
        var ring = new List<Vector3>();
        if (Footprint(cube) is not { } fp) return ring;
        int x0 = fp.X - gap, x1 = fp.X + fp.SX - 1 + gap, z0 = fp.Z - gap, z1 = fp.Z + fp.SZ - 1 + gap;
        var i = 0;
        for (var x = x0; x <= x1; x++)
        for (var z = z0; z <= z1; z++)
            if ((x == x0 || x == x1 || z == z0 || z == z1) && i++ % 2 == 0) ring.Add(new Vector3(x + 0.5f, fp.Y, z + 0.5f));
        return ring;
    }

    // Armour for the team's cube: the ring of cells touching its footprint filled from the ground up to the cube's
    // top with the bot's wall block, so attackers must dig before their tools reach it. The ring is split between the
    // team's bots by column.
    private void AddCubeShell(IBotZone zone, BotGrid grid, Unit me, Unit? cube, int rank, int bots)
    {
        var slot = WallSlot(me);
        if (slot == 0 || Footprint(cube) is not { } fp) return;
        var device = Databases.Catalogue.GetCard<CardDevice>(me.Devices[slot].DeviceKey)!;
        var placed = Placed(me, device)!.Key;
        var centre = FootprintCentre(cube!);
        int x0 = fp.X - 1, x1 = fp.X + fp.SX, z0 = fp.Z - 1, z1 = fp.Z + fp.SZ, top = fp.Y + fp.SY - 1, column = 0;
        for (var x = x0; x <= x1; x++)
        for (var z = z0; z <= z1; z++)
        {
            if (x != x0 && x != x1 && z != z0 && z != z1) continue;
            if (column++ % Math.Max(1, bots) != rank) continue;
            if (!GroundAt(grid, x, z, fp.Y, 3, out var y)) continue;
            while (y > 0 && zone.Map[x, y - 1, z] is var cover && !cover.IsAir && !cover.IsSolid && cover.IsReplaceable) y--;
            var outward = new Vector3(x + 0.5f - centre.X, 0f, z + 0.5f - centre.Z);
            var stand = new Vector3(x + 0.5f, y, z + 0.5f) + (outward.LengthSquared() > 0.01f ? Vector3.Normalize(outward) : _toward) * StandOff;
            for (var h = y; h <= Math.Min(top, y + MaxFill - 1); h++)
            {
                var cell = zone.Map[x, h, z];
                if (!cell.IsAir && (cell.IsSolid || !cell.IsReplaceable)) continue;
                _tasks.Add(new Task { Kind = Kind.Wall, Slot = slot, Device = device.Key, Placed = placed, X = x, Y = h, Z = z, Stand = stand });
            }
        }
    }

    // Doing -----------------------------------------------------------------------------------------------------

    // One tick: returns where the bot should walk (null to stand) and the point to face.
    public (Vector3? Goal, Vector3? Face, float Sight) Tick(IBotZone zone, Unit me, BotGrid grid, uint playerId, float clock)
    {
        // Plan done: wait behind the wall facing the enemy instead of freezing wherever the last task left it.
        if (_index >= _tasks.Count)
            return ReadyAt is { } ready && Horizontal(ready - me.Transform.Position) > 1f ? (ready, ReadyFace, 0f) : (null, ReadyFace, 0f);
        var t = _tasks[_index];
        if (_taskStarted == 0f) _taskStarted = clock;
        var centre = new Vector3(t.X + 0.5f, t.Y, t.Z + 0.5f);
        if (Confirmed(zone, t, playerId)) { Succeed(me, t, clock); return (null, null, 0f); }
        if (_stage == Stage.Approach && !Affordable(me, t)) { Skip(zone, playerId, t, "resource", clock); return (null, null, 0f); }

        var pos = me.Transform.Position;
        var eye = pos + Vector3.UnitY * BotGrid.EyeHeight;
        var gear = me.Gears.Count > 0 ? me.Gears[0] : null;
        var toolIndex = gear == null ? -1 : Enumerable.Range(0, 2).FirstOrDefault(i => gear.GetTool((byte)i)?.Tool is ToolBuild, -1);
        if (gear == null || toolIndex < 0 || gear.GetTool((byte)toolIndex)?.Tool is not ToolBuild tool) { Skip(zone, playerId, t, "no build tool", clock); return (null, null, 0f); }

        // In reach like a player: the cell's centre within the build tool's range of the eye (the client's
        // ValidateDistance; capped so long-range build tools still build close), a clear line to it, and not
        // standing on it.
        var reach = MathF.Min(tool.Range, 6f) - 0.25f;
        var aim = centre + new Vector3(0f, 0.5f, 0f);
        var eyeDistance = Vector3.Distance(eye, aim);
        var toCell = Horizontal(centre - pos);
        var inReach = eyeDistance <= reach && toCell >= 1.2f && grid.Visible(eye, new Vector3(centre.X, t.Y + 0.05f, centre.Z));
        if (_stage == Stage.Approach && !inReach)
        {
            if (eyeDistance < _bestReach - 0.5f) { _bestReach = eyeDistance; _taskStarted = clock; }
            if (clock - _taskStarted > ReachTimeout) { Unreachable++; Skip(zone, playerId, t, $"unreachable (closest {_bestReach:0.0} m, reach {reach:0.0})", clock); return (null, null, 0f); }
            if (toCell < 1.2f)
            {
                var away = pos - centre; away.Y = 0;
                return (pos + (away.LengthSquared() > 0.01f ? Vector3.Normalize(away) : Vector3.UnitX) * 1.5f, aim, 0f);   // off the cell
            }
            return (aim, null, reach - 0.3f);
        }
        if (_placeStarted == 0f) _placeStarted = clock;
        if (clock - _placeStarted > PlaceTimeout) { Failures++; Skip(zone, playerId, t, $"not confirmed in time (stage {_stage})", clock); return (null, aim, 0f); }
        if (me.CurrentGear != gear)
        {
            if (clock >= _nextGearSwitch) { zone.SwitchGear(playerId, gear.Key); _nextGearSwitch = clock + Math.Max(0.3f, gear.Card.PickupTime) + 0.2f; }
            return (null, aim, 0f);
        }
        var device = Databases.Catalogue.GetCard<CardDevice>(t.Device)!;
        var placed = Databases.Catalogue.GetCard(t.Placed);

        switch (_stage)
        {
            case Stage.Approach:
            {
                if (clock < _nextGearSwitch) return (null, aim, 0f);
                if (PlaceRefusal(zone.Map, device, placed, t.X, t.Y, t.Z, (x, y, z) => zone.UnitInCell(x, y, z)) is { } refusal)
                {
                    if (t.Kind == Kind.Wall)
                    {
                        // A wall keeps its line: someone standing in the cell gets a moment to move, anything else
                        // is skipped rather than moved out of line.
                        if (refusal.StartsWith("a unit") && t.Shifts++ < 6) { _nextGearSwitch = clock + 0.5f; return (null, aim, 0f); }
                        Failures++; Skip(zone, playerId, t, "wall cell not placeable: " + refusal, clock); return (null, null, 0f);
                    }
                    // Like the client builder: try the four neighbours of the planned cell.
                    if (t.Shifts >= 4) { Failures++; Skip(zone, playerId, t, "no valid cell: " + refusal, clock); return (null, null, 0f); }
                    t.Planned ??= (t.X, t.Y, t.Z);
                    var around = new[] { (1, 0), (-1, 0), (0, 1), (0, -1) }[t.Shifts++];
                    t.X = t.Planned.Value.X + around.Item1; t.Z = t.Planned.Value.Z + around.Item2;
                    t.Y = GroundAt(grid, t.X, t.Z, t.Planned.Value.Y, 2, out var gy) ? gy : t.Planned.Value.Y;
                    LastEvent = $"shift {t.Kind} to {t.X},{t.Y},{t.Z}: planned cell not placeable";
                    _placeStarted = 0f; _bestReach = float.MaxValue; _taskStarted = clock;
                    return (null, aim, 0f);
                }
                var info = new BuildInfo
                {
                    ToolIndex = (byte)toolIndex, DeviceKey = me.Devices[t.Slot].DeviceKey,
                    BuildInsidePosition = new Vector3s(t.X, t.Y - 1, t.Z), BuildOutsidePosition = new Vector3s(t.X, t.Y, t.Z),
                    Direction = PlaceFacing(zone, me, placed, eye, centre), ShowGhost = false
                };
                var time = BuildTime(me, device, placed, tool, zone.Match);
                info.ShowGhost = time > 0f;
                zone.StartBuild(playerId, info);
                if (me.CurrentBuildInfo == null) { Rejected++; Retry(zone, playerId, t, "start refused", clock); return (null, aim, 0f); }
                // As ToolLogicBuild: hold for the build time (others see the ghost fill), then the tool fires (its
                // animation, a ZoneEventToolFire) and the device is placed after the tool's pre-attack time.
                _fireAt = clock + time;
                _holdUntil = _fireAt + (tool.Timing?.PreAttackTime ?? 0f);
                _fired = false;
                _stage = Stage.Holding;
                return (null, aim, 0f);
            }
            case Stage.Holding:
            {
                if (me.CurrentBuildInfo == null) { Retry(zone, playerId, t, "build cancelled", clock); return (null, aim, 0f); }
                if (!_fired && clock >= _fireAt) { zone.ToolFire(playerId, (byte)toolIndex); _fired = true; }
                if (clock < _holdUntil) return (null, aim, 0f);
                _shotId = BotShotIds.Next();
                var face = new Vector3(t.X + 0.5f, t.Y, t.Z + 0.5f);
                zone.Cast(playerId, new CastData { ToolIndex = (byte)toolIndex, ShotPos = eye, Shots = [new ShotData { ShotId = _shotId, TargetPos = face }] });
                zone.Hit((ulong)DateTimeOffset.Now.ToUnixTimeMilliseconds(), _shotId, new HitData
                {
                    InsidePoint = face - new Vector3(0, 0.01f, 0), OutsideShift = BlockShift.Top, Normal = (Vector3s)Vector3.UnitY,
                    Direction = me.CurrentBuildInfo.Direction, TargetId = null, Crit = false
                });
                _confirmUntil = clock + ConfirmWait;
                _stage = Stage.Confirming;
                return (null, aim, 0f);
            }
            default:
                if (clock < _confirmUntil) return (null, aim, 0f);
                Rejected++;
                // A mine or bomb that did not stand most likely went off as it died (a landmine's death is its
                // trigger, which hurts every team): trying the same cell again blew the bot up beside it, three times
                // over (fixture 2026-12-08), so the spot is given up at once.
                if (t.IsUnit && Databases.Catalogue.GetCard<CardUnit>(t.Placed)?.Data is UnitDataLandmine or UnitDataBomb)
                {
                    Failures++; Skip(zone, playerId, t, "explosive not confirmed after the hit", clock);
                    return (null, null, 0f);
                }
                Retry(zone, playerId, t, "not confirmed after the hit", clock);
                return (null, aim, 0f);
        }
    }

    private void Retry(IBotZone zone, uint playerId, Task t, string why, float clock)
    {
        if (zone.PlayerUnit(playerId)?.CurrentBuildInfo != null) zone.CancelBuild(playerId);
        _stage = Stage.Approach;
        if (++_attempt >= Attempts) { Failures++; Skip(zone, playerId, t, why, clock); }
        else LastEvent = $"retry {t.Kind} at {t.X},{t.Y},{t.Z}: {why}";
    }

    private bool Affordable(Unit me, Task t) =>
        me.Devices.TryGetValue(t.Slot, out var d) && me.Resource - d.TotalCost >= (_tasks.Count == 1 && !_keepReserve ? 0f : _startResource * Reserve);

    private bool Confirmed(IBotZone zone, Task t, uint playerId)
    {
        if (!t.IsUnit)
        {
            var b = zone.Map[t.X, t.Y, t.Z];
            return !b.IsAir && b.Card.Key == t.Placed;
        }
        foreach (var u in zone.OwnedUnits(playerId))
        {
            if (_knownUnits.Contains(u.Id) || u.Key != t.Placed) continue;
            if (Horizontal(u.Transform.Position - new Vector3(t.X + 0.5f, t.Y, t.Z + 0.5f)) >= 1.5f) continue;
            _knownUnits.Add(u.Id);
            return true;
        }
        return false;
    }

    private void Succeed(Unit me, Task t, float clock)
    {
        if (me.Devices.TryGetValue(t.Slot, out var data)) Spent += data.TotalCost;
        switch (t.Kind) { case Kind.Wall: Blocks++; break; case Kind.Trap: Traps++; break; default: Devices++; break; }
        LastEvent = $"built {t.Kind} {Databases.Catalogue.GetCard(t.Placed)?.Id} at {t.X},{t.Y},{t.Z} in {(_placeStarted > 0 ? clock - _placeStarted : 0):0.0} s";
        Next(clock);
    }

    private void Skip(IBotZone zone, uint playerId, Task t, string why, float clock)
    {
        if (zone.PlayerUnit(playerId)?.CurrentBuildInfo != null) zone.CancelBuild(playerId);
        if (t.Kind != Kind.Wall) _badSpots.Add((t.Planned?.X ?? t.X, t.Planned?.Z ?? t.Z));
        LastEvent = $"skip {t.Kind} {Databases.Catalogue.GetCard(t.Placed)?.Id} at {t.X},{t.Y},{t.Z}: {why}";
        Next(clock);
    }

    private void Next(float clock)
    {
        _index++; _attempt = 0; _stage = Stage.Approach; _taskStarted = clock; _placeStarted = 0f; _bestReach = float.MaxValue;
    }

    public string Summary() => $"blocks={Blocks} traps={Traps} devices={Devices} failures={Failures} unreachable={Unreachable} " +
                               $"rejected={Rejected} planned={_tasks.Count} spent={Spent:0}";

    private static float Horizontal(Vector3 v) => new Vector2(v.X, v.Z).Length();
}

public static class BotShotIds
{
    private static ulong _seed = (ulong)Random.Shared.NextInt64() | 1UL << 61;
    public static ulong Next() => Interlocked.Increment(ref _seed);
}
