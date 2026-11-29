using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.Database;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.Bots;

// Build phase for server bots, the same plan as the client bot harness (RebornBotBuilder): around its team's nearest
// objective and facing the nearest enemy objective, support devices (turrets, stations, hero specials) behind it, a
// two-high wall of the cheapest solid block in the bot's own lane, and floor traps in front of the wall. Bombs and
// movement blocks are left for the match; 25% of the resource is kept in reserve.
//
// A placement is made the way a client makes one (ToolLogicBuild + BuildGhostController.Place): the cell is checked
// with the client's placement rules (BuildHelper.ValidatePlacementDevice, floor attachment), then StartBuild, a hold
// for the build time, and a build-tool cast with a hit on the supporting block's top face. The zone's own build
// effect re-checks resource, cell and attachment. A placement counts only when the zone shows it: the cell holds the
// block, or a new unit of the bot's with the placed card stands there.
public sealed class BotBuilder
{
    private const float Reserve = 0.25f, PlaceTimeout = 15f, ReachTimeout = 10f, StandOff = 2f, ConfirmWait = 1.2f;
    private const int GroundSearch = 10, WallHalfWidth = 3, WallHeight = 2, Attempts = 3;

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
    private float _taskStarted, _placeStarted, _bestReach = float.MaxValue, _holdUntil, _confirmUntil, _startResource, _nextGearSwitch;
    private ulong _shotId;

    public int Blocks, Devices, Traps, Failures, Unreachable, Rejected;
    public float Spent;
    public IReadOnlyList<Task> Tasks => _tasks;
    public bool Done => _planned && _index >= _tasks.Count;
    public bool Planned => _planned;
    private string _lastEvent = "";
    public Action<string>? OnEvent { get; set; }
    public string LastEvent { get => _lastEvent; private set { _lastEvent = value; OnEvent?.Invoke(value); } }

    public void Reset() { _planned = false; _tasks.Clear(); _index = 0; _knownUnits.Clear(); _stage = Stage.Approach; }

    // Placement rules -------------------------------------------------------------------------------------------

    // The client's check for a floor placement of `device` with its bottom cell at (x, y, z): every occupied cell is
    // in the map and empty or replaceable (never the locked build-blocker), nothing stands in it, and the block below
    // can carry it (present, not 'grounded', not a walk-through slope or gate). Prefab supports (crates) are allowed:
    // the client tests their top face, which the zone's attachment check (GetValidFaces) repeats.
    public static bool CanPlaceOnFloor(MapBinary map, CardDevice device, Card? placed, int x, int y, int z, Func<int, int, int, bool> unitInCell)
    {
        if (!device.AttachFloor) return false;
        var size = placed is CardUnit { Size: { } s } ? s : new Vector3s(1, 1, 1);
        for (var i = x; i < x + Math.Max((int)size.x, 1); i++)
        for (var j = y; j < y + Math.Max((int)size.y, 1); j++)
        for (var k = z; k < z + Math.Max((int)size.z, 1); k++)
        {
            if (i < 0 || j < 0 || k < 0 || i >= map.SizeX || j >= map.SizeY || k >= map.SizeZ) return false;
            var block = map[i, j, k];
            if (block.IsLocked || !block.IsAir && !block.IsReplaceable) return false;
            if (unitInCell(i, j, k)) return false;
        }
        if (y - 1 < 0) return false;
        var below = map[x, y - 1, z];
        return !below.IsAir && !below.IsGrounded && !(below.Card.IsVisualSlope && below.VData != 0) && !below.IsPassable;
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

    public void Plan(IBotZone zone, Unit me, BotGrid grid, uint playerId, bool supportOnly = false)
    {
        _planned = true;
        _startResource = me.Resource;
        var pos = me.Transform.Position;
        var own = zone.Objectives().Where(o => o.Team == me.Team).OrderBy(o => Vector3.Distance(pos, o.Transform.Position)).FirstOrDefault();
        var enemy = zone.Objectives().Where(o => o.Team != me.Team && o.Team != TeamType.Neutral)
            .OrderBy(o => Vector3.Distance(pos, o.Transform.Position)).FirstOrDefault();
        var origin = own?.Transform.Position ?? pos;
        var toward = (enemy?.Transform.Position ?? origin + Vector3.UnitZ) - origin; toward.Y = 0;
        toward = MathF.Abs(toward.X) > MathF.Abs(toward.Z) ? new Vector3(MathF.Sign(toward.X), 0, 0) : new Vector3(0, 0, toward.Z < 0 ? -1 : 1);
        var right = new Vector3(toward.Z, 0, -toward.X);
        var team = zone.LivingHeroes().Where(u => u.Team == me.Team).Select(u => u.Id).Append(me.Id).Distinct().OrderBy(id => id).ToList();
        var lane = (team.IndexOf(me.Id) - (team.Count - 1) * 0.5f) * (WallHalfWidth * 2 + 2);
        var near = (int)MathF.Floor(origin.Y + 0.1f);
        // Support devices go behind the objective, clear of its footprint.
        var ownSize = own?.UnitCard?.Size;
        var behind = (ownSize == null ? 1f : Math.Max((float)ownSize.Value.x, ownSize.Value.z) * 0.5f) + 1.5f;
        var wallCentre = origin + toward * Math.Max(6f, behind + 4f) + right * lane;

        int wallSlot = 0, trapSlot = 0; var wallCost = float.MaxValue;
        var support = new List<int>(); var unitTraps = new List<int>();
        foreach (var (slot, data) in me.Devices.OrderBy(kv => kv.Key))
        {
            var device = Databases.Catalogue.GetCard<CardDevice>(data.DeviceKey);
            if (device?.Id == null) continue;
            var placed = Placed(me, device);
            if (device.Id.Contains("bomb") || device.Id.Contains("bounce") || device.Id.Contains("fast_movement")) continue;
            if (placed is CardBlock block)
            {
                var solid = block.Solid && block.Visual?.Type == BlockVisualType.Cube;
                if (solid && device.FullBlock && data.TotalCost < wallCost) { wallCost = data.TotalCost; wallSlot = slot; }
                else if (!solid && device.AttachFloor && trapSlot == 0) trapSlot = slot;
            }
            else if (placed is CardUnit) (device.Id.Contains("trap") ? unitTraps : support).Add(slot);
        }

        float[] sides = [-2f, 2f, -4f, 4f];
        var s = 0;
        if (supportOnly)
        {
            // Mid-match: only the support devices it no longer has standing.
            var standing = zone.OwnedUnits(playerId).Select(u => u.Key).ToHashSet();
            support = support.Where(slot => Placed(me, Databases.Catalogue.GetCard<CardDevice>(me.Devices[slot].DeviceKey)!) is not { } p ||
                                            !standing.Contains(p.Key)).ToList();
            wallSlot = 0; trapSlot = 0; unitTraps.Clear();
        }
        foreach (var slot in support)
            AddGroundTask(grid, me, Kind.Support, slot, origin - toward * behind + right * (lane + sides[s++ % sides.Length]), -toward, near);
        if (wallSlot > 0)
        {
            var device = Databases.Catalogue.GetCard<CardDevice>(me.Devices[wallSlot].DeviceKey)!;
            for (var i = -WallHalfWidth; i <= WallHalfWidth; i++)
            {
                var column = wallCentre + right * i;
                int x = (int)MathF.Floor(column.X), z = (int)MathF.Floor(column.Z);
                if (!GroundAt(grid, x, z, near, GroundSearch, out var y)) continue;
                for (var h = 0; h < WallHeight; h++)
                    if (zone.Map[x, y + h, z].IsAir)
                        _tasks.Add(new Task { Kind = Kind.Wall, Slot = wallSlot, Device = device.Key, Placed = Placed(me, device)!.Key,
                            X = x, Y = y + h, Z = z, Stand = new Vector3(x + 0.5f, y, z + 0.5f) - toward * StandOff });
            }
        }
        if (trapSlot > 0)
            for (var i = -2; i <= 2; i += 2) AddGroundTask(grid, me, Kind.Trap, trapSlot, wallCentre + toward * 3f + right * i, -toward, near);
        var ut = 0;
        foreach (var slot in unitTraps) AddGroundTask(grid, me, Kind.Trap, slot, wallCentre + toward * 2f + right * (ut++ * 2f - 1f), -toward, near);

        foreach (var u in zone.OwnedUnits(playerId)) _knownUnits.Add(u.Id);
        LastEvent = $"plan {_tasks.Count} tasks (support {support.Count}, wall slot {wallSlot}, trap slot {trapSlot}, unit traps {unitTraps.Count}) " +
                    $"origin {origin} toward {toward} lane {lane} resource {me.Resource}";
    }

    private static Card? Placed(Unit me, CardDevice device)
    {
        var level = (byte)Math.Max(1, me.DeviceLevels.GetValueOrDefault(device.GroupKey, 1));
        var key = device.DeviceKeyAtLevel(level) ?? device.DeviceLevels?.FirstOrDefault();
        return key == null ? null : Databases.Catalogue.GetCard(key.Value);
    }

    private void AddGroundTask(BotGrid grid, Unit me, Kind kind, int slot, Vector3 at, Vector3 standDir, int near)
    {
        var device = Databases.Catalogue.GetCard<CardDevice>(me.Devices[slot].DeviceKey)!;
        var placed = Placed(me, device);
        if (placed == null) return;
        int x = (int)MathF.Floor(at.X), z = (int)MathF.Floor(at.Z);
        if (!GroundAt(grid, x, z, near, GroundSearch, out var y)) return;
        var height = placed is CardUnit { Size: { } size } ? Math.Max(1, (int)size.y) : 1;
        for (var h = 0; h < height; h++) if (!grid.Clear(x, y + h, z)) return;
        _tasks.Add(new Task { Kind = kind, Slot = slot, Device = device.Key, Placed = placed.Key, IsUnit = placed is CardUnit, Height = height,
            X = x, Y = y, Z = z, Stand = new Vector3(x + 0.5f, y, z + 0.5f) + Vector3.Normalize(standDir) * StandOff });
    }

    // Doing -----------------------------------------------------------------------------------------------------

    // One tick: returns where the bot should walk (null to stand) and the point to face.
    public (Vector3? Goal, Vector3? Face, float Sight) Tick(IBotZone zone, Unit me, BotGrid grid, uint playerId, float clock)
    {
        if (_index >= _tasks.Count) return (null, null, 0f);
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
                if (!CanPlaceOnFloor(zone.Map, device, placed, t.X, t.Y, t.Z, (x, y, z) => zone.UnitInCell(x, y, z)))
                {
                    // Like the client builder: try the four neighbours of the planned cell.
                    if (t.Shifts >= 4) { Failures++; Skip(zone, playerId, t, "no valid cell", clock); return (null, null, 0f); }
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
                    Direction = Direction2dHelper.Calc(eye, centre), ShowGhost = false
                };
                var time = BuildTime(me, device, placed, tool, zone.Match);
                info.ShowGhost = time > 0f;
                zone.StartBuild(playerId, info);
                if (me.CurrentBuildInfo == null) { Rejected++; Retry(zone, playerId, t, "start refused", clock); return (null, aim, 0f); }
                _holdUntil = clock + time + (tool.Timing?.PreAttackTime ?? 0f);
                _stage = Stage.Holding;
                return (null, aim, 0f);
            }
            case Stage.Holding:
            {
                if (clock < _holdUntil) return (null, aim, 0f);
                if (me.CurrentBuildInfo == null) { Retry(zone, playerId, t, "build cancelled", clock); return (null, aim, 0f); }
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
        me.Devices.TryGetValue(t.Slot, out var d) && me.Resource - d.TotalCost >= _startResource * Reserve;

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
