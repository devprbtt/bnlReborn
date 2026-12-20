using System.Numerics;
using BNLReloadedServer.BaseTypes;
using BNLReloadedServer.ProtocolHelpers;

namespace BNLReloadedServer.Bots;

// The block map as a server bot sees it: the same rules as the client bot planner (RebornBotNav.Grid) on the
// server's MapBinary. A cell is open when the hero can occupy it (air, non-solid, a walkable slope, or a gate
// passable for the bot's team); it supports when it is solid and not passable for the team.
public sealed class BotGrid(MapBinary map, TeamType team)
{
    public const float EyeHeight = 1.6f;
    public const float SwimEyeHeight = 0.5f; // CrouchController.CrouchCameraHeight
    private const int MaxDrop = 4;

    private static readonly int[] Dx = [1, -1, 0, 0, 1, 1, -1, -1];
    private static readonly int[] Dz = [0, 0, 1, -1, 1, -1, 1, -1];

    private MapBinary GridMap => map;
    public int SizeX => map.SizeX;
    public int SizeY => map.SizeY;
    public int SizeZ => map.SizeZ;

    private bool Inside(int x, int y, int z) => x >= 0 && z >= 0 && y >= 0 && x < map.SizeX && z < map.SizeZ && y < map.SizeY;

    // Water (MapBinary.WaterFloor): the client holds heroes on a 1-block slab whose top is 0.3 below the surface, so
    // they swim with their feet on it and never sink. The cell under the swim cell is that slab: a floor, never open.
    private readonly int _slabCell = map.WaterFloor is { } w ? (int)MathF.Floor(w) - 1 : int.MinValue;
    public float? WaterFloor => map.WaterFloor;
    public bool WaterSlab(int x, int y, int z) => y == _slabCell && x >= 0 && z >= 0 && x < map.SizeX && z < map.SizeZ;

    // A bounce pad under the feet (or the pad block at feet height): stepping here launches the hero, so a route only
    // crosses one when it has to.
    public bool OnPad(int x, int y, int z) => IsPad(x, y - 1, z) || IsPad(x, y, z);
    private bool IsPad(int x, int y, int z) => Inside(x, y, z) && map[x, y, z] is { IsAir: false } b && b.Card.Special is BlockSpecialBounce;
    private const float PadCost = 8f;

    // Anything the feet rest on: a supporting block or the water slab.
    public bool Floor(int x, int y, int z) => Supports(x, y, z) || WaterSlab(x, y, z);

    // A rest height inside the swim cell is lifted to the water floor (a block top just under the surface is below it).
    public float OnWater(float y) => map.WaterFloor is { } w && y < w && y >= _slabCell + 1 ? w : y;

    // MovementController.IsSwimming: below the surface, deeper than MaxWadingDepth or with no block top within that
    // depth of the surface to wade on. Swimmers move at swim speed and take no fall damage on landing.
    public const float MaxWadingDepth = 1.05f;
    public bool Swimming(Vector3 feet)
    {
        if (map.WaterPlane is not { } plane) return false;
        var depth = plane - feet.Y;
        if (depth <= 0f) return false;
        if (depth > MaxWadingDepth) return true;
        int x = (int)MathF.Floor(feet.X), z = (int)MathF.Floor(feet.Z);
        float fx = feet.X - x, fz = feet.Z - z;
        for (var cy = (int)MathF.Floor(plane + 0.05f); cy >= (int)MathF.Floor(plane - MaxWadingDepth) - 1; cy--)
        {
            if (IsRamp(x, cy, z, out _)) { var top = cy + RampHeight(x, cy, z, fx, fz); if (top <= plane + 0.05f) return plane - top > MaxWadingDepth; continue; }
            if (Supports(x, cy, z)) return plane - (cy + 1) > MaxWadingDepth;
        }
        return true;
    }

    // A swim cell for routing: standing in it on the slab, not on a block (slower than walking).
    public bool SwimCell(int x, int y, int z) => y == _slabCell + 1 && !Supports(x, y - 1, z) && !RampTop(x, y - 1, z) && !RampFloor(x, y, z);

    public bool Clear(int x, int y, int z)
    {
        if (UnitCell(x, y, z) || BarrierColumn(x) || WaterSlab(x, y, z)) return false;
        if (y >= map.SizeY && x >= 0 && z >= 0 && x < map.SizeX && z < map.SizeZ) return true;
        if (!Inside(x, y, z)) return false;
        var block = map[x, y, z];
        if (block.IsAir) return true;
        return !block.IsSolid || PassableForTeam(block);
    }

    public bool Supports(int x, int y, int z)
    {
        if (UnitCell(x, y, z)) return true;   // an objective cube's top is a floor
        if (!Inside(x, y, z)) return false;
        var block = map[x, y, z];
        return !block.IsAir && block.IsSolid && !PassableForTeam(block);
    }

    private bool PassableForTeam(BlockBinary block)
    {
        var card = block.Card;
        if (card.IsVisualSlope && block.VData != 0) return true;
        // Solid prefab blocks (fences, railings, platforms, windows, tubes, lamps) are passable on their card, and the
        // zone accepts a move into them, but on the client their prefab colliders stop a hero: a fence is a thin wall
        // across the cell, a platform a slab at its top. A bot walking into them stood inside the fence (2026-12-08
        // owner screenshot), so for movement they are walls and floors.
        if (card.Solid && card.Visual?.Type == BlockVisualType.Prefab) return false;
        return card.Passable switch
        {
            BlockPassableType.Any => true,
            BlockPassableType.Ally => block.Team == team,
            BlockPassableType.Enemy => block.Team != team,
            _ => false
        };
    }

    // Trees -------------------------------------------------------------------------------------------------------
    // Trunks are block_tree, crowns block_leaf / block_leaf_cross. A tree falls when the zone's stability pass
    // (MapBinary.PropagateInstability) finds its blocks no longer connected through faces to the ground.

    public static bool IsTrunk(BlockBinary b) => !b.IsAir && b.Card.Id == "block_tree";
    private static bool IsTreeBlock(BlockBinary b) => !b.IsAir && b.Card.Id is "block_tree" or "block_leaf" or "block_leaf_cross";

    public bool TrunkAt((int X, int Y, int Z) c) => Inside(c.X, c.Y, c.Z) && IsTrunk(map[c.X, c.Y, c.Z]);
    public bool AirAt((int X, int Y, int Z) c) => !Inside(c.X, c.Y, c.Z) || map[c.X, c.Y, c.Z].IsAir;

    private static readonly (int X, int Y, int Z)[] Faces = [(1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)];

    // The tree block a hero stands on: in the column under its feet (up to three cells down), or under the edge it
    // stands on (the eight cells around, one down).
    public (int X, int Y, int Z)? TreeUnder(Vector3 feet)
    {
        int x = (int)MathF.Floor(feet.X), y = (int)MathF.Floor(feet.Y + 0.05f), z = (int)MathF.Floor(feet.Z);
        for (var d = 1; d <= 3; d++)
            if (Inside(x, y - d, z) && IsTreeBlock(map[x, y - d, z])) return (x, y - d, z);
        for (var i = 0; i < 8; i++)
            if (Inside(x + Dx[i], y - 1, z + Dz[i]) && IsTreeBlock(map[x + Dx[i], y - 1, z + Dz[i]])) return (x + Dx[i], y - 1, z + Dz[i]);
        return null;
    }

    // The trunk bases of the tree holding `cell`: trunk blocks resting on a block that is not part of the tree.
    public List<(int X, int Y, int Z)> TrunkBases((int X, int Y, int Z) cell, int limit = 2000)
    {
        var bases = new List<(int X, int Y, int Z)>();
        var seen = new HashSet<(int, int, int)> { cell };
        var queue = new Queue<(int X, int Y, int Z)>();
        queue.Enqueue(cell);
        while (queue.Count > 0 && seen.Count < limit)
        {
            var c = queue.Dequeue();
            if (IsTrunk(map[c.X, c.Y, c.Z]) && Inside(c.X, c.Y - 1, c.Z) && !map[c.X, c.Y - 1, c.Z].IsAir && !IsTreeBlock(map[c.X, c.Y - 1, c.Z]))
                bases.Add(c);
            foreach (var f in Faces)
            {
                var n = (X: c.X + f.X, Y: c.Y + f.Y, Z: c.Z + f.Z);
                if (!Inside(n.X, n.Y, n.Z) || !seen.Add(n) || !IsTreeBlock(map[n.X, n.Y, n.Z])) { continue; }
                queue.Enqueue(n);
            }
        }
        return bases;
    }

    // Whether `cell` loses its support once `removed` are gone: a flood through every touching non-air block that never
    // reaches the ground layer and stays small (a tree with its snow). Leaning on terrain or a building it stays up.
    public bool FallsWithout((int X, int Y, int Z) cell, IReadOnlyCollection<(int X, int Y, int Z)> removed, int cap = 4000)
    {
        var skip = new HashSet<(int, int, int)>(removed.Select(r => (r.X, r.Y, r.Z)));
        var seen = new HashSet<(int, int, int)> { cell };
        var queue = new Queue<(int X, int Y, int Z)>();
        queue.Enqueue(cell);
        while (queue.Count > 0)
        {
            var c = queue.Dequeue();
            if (c.Y <= 0 || seen.Count > cap) return false;
            foreach (var f in Faces)
            {
                var n = (X: c.X + f.X, Y: c.Y + f.Y, Z: c.Z + f.Z);
                if (!Inside(n.X, n.Y, n.Z) || skip.Contains(n) || map[n.X, n.Y, n.Z].IsAir || !seen.Add(n)) continue;
                queue.Enqueue(n);
            }
        }
        return true;
    }

    // The bare trunk above a base: trunk blocks straight up from it while nothing of the tree touches them sideways.
    // Cutting any one of them severs the crown from the base, and the base is often sunk in terrain a shot cannot
    // reach.
    public List<(int X, int Y, int Z)> TrunkSegment((int X, int Y, int Z) b, int max = 6)
    {
        var cells = new List<(int X, int Y, int Z)>();
        for (var y = b.Y; y < b.Y + max && Inside(b.X, y, b.Z) && IsTrunk(map[b.X, y, b.Z]); y++)
        {
            var side = false;
            for (var i = 0; i < 4; i++)
                if (Inside(b.X + Dx[i], y, b.Z + Dz[i]) && IsTreeBlock(map[b.X + Dx[i], y, b.Z + Dz[i]])) side = true;
            if (side && cells.Count > 0) break;
            cells.Add((b.X, y, b.Z));
        }
        return cells;
    }

    // Whether a shot from `eye` at the block's centre stops in that block. The zone moves a hit to the first solid
    // surface on its way (ConstrainShotHit), so a trunk behind a terrain lip takes nothing.
    public Vector3? ShotLandsIn(Vector3 eye, (int X, int Y, int Z) c)
    {
        var centre = new Vector3(c.X + 0.5f, c.Y + 0.5f, c.Z + 0.5f);
        var p = FirstBlocked(eye, centre);
        return p is { } at && (int)MathF.Floor(at.X) == c.X && (int)MathF.Floor(at.Y) == c.Y && (int)MathF.Floor(at.Z) == c.Z ? at : null;
    }

    // Places to stand beside a trunk block: standable cells up to two away, nearest first.
    public List<Vector3> StandsAround((int X, int Y, int Z) c)
    {
        var stands = new List<Vector3>();
        for (var dx = -2; dx <= 2; dx++)
        for (var dz = -2; dz <= 2; dz++)
        {
            if (dx == 0 && dz == 0) continue;
            for (var y = c.Y - 2; y <= c.Y + 2; y++)
                if (Standable(c.X + dx, y, c.Z + dz)) { stands.Add(new Vector3(c.X + dx + 0.5f, y, c.Z + dz + 0.5f)); break; }
        }
        return stands.OrderBy(s => new Vector2(s.X - c.X - 0.5f, s.Z - c.Z - 0.5f).Length()).ToList();
    }

    // Somewhere to land a splash shot so its radius reaches `centre` when `centre` itself is out of sight (a hero in
    // a tree crown): the closest of a few points around it within 90% of the radius that a shot from `eye` can reach.
    public Vector3? SplashPoint(Vector3 eye, Vector3 centre, float radius)
    {
        var r = radius * 0.6f;
        Vector3[] offsets = [Vector3.Zero, new(0f, -1.3f, 0f), new(0f, 1.2f, 0f), new(r, 0f, 0f), new(-r, 0f, 0f), new(0f, 0f, r), new(0f, 0f, -r),
            new(r, -1f, 0f), new(-r, -1f, 0f), new(0f, -1f, r), new(0f, -1f, -r)];
        foreach (var o in offsets.OrderBy(o => o.Length()))
        {
            var p = centre + o;
            if (o.Length() <= radius * 0.9f && Visible(eye, p)) return p;
        }
        return null;
    }

    // Whether the zone accepts a move to this position (GameZone.ReceivedMoveRequest): it refuses the whole move when
    // the feet cell holds a block that is not passable.
    public bool MoveAccepted(Vector3 p)
    {
        var c = (Vector3s)p;
        return !map.ContainsBlock(c) || map[c.x, c.y, c.z].IsPassable;
    }

    // Standing in a cell: open at feet and head, on a solid block below, on a ramp below whose top edge reaches the
    // cell, or on the ramp surface inside the cell itself (terrain is mostly slope blocks, often stacked).
    public bool Standable(int x, int y, int z) =>
        Clear(x, y, z) && Clear(x, y + 1, z) && (Floor(x, y - 1, z) || RampTop(x, y - 1, z) || RampFloor(x, y, z));

    private bool IsRamp(int x, int y, int z, out byte corners)
    {
        corners = 0;
        if (!Inside(x, y, z)) return false;
        var block = map[x, y, z];
        if (block.IsAir || !block.Card.IsVisualSlope || block.VData == 0) return false;
        corners = (byte)block.VData;
        return true;
    }

    private static bool Corner(byte data, BlockCorner c) => SlopeBuilder.IsCorner(c, data);

    // A ramp whose top face keeps at least two corners carries a hero standing in the cell above it.
    private bool RampTop(int x, int y, int z) =>
        IsRamp(x, y, z, out var d) &&
        new[] { BlockCorner.C010, BlockCorner.C110, BlockCorner.C011, BlockCorner.C111 }.Count(c => Corner(d, c)) >= 2;

    // A ramp with a floor (any bottom corner) is ground a hero stands on inside the cell.
    private bool RampFloor(int x, int y, int z) =>
        IsRamp(x, y, z, out var d) &&
        new[] { BlockCorner.C000, BlockCorner.C100, BlockCorner.C001, BlockCorner.C101 }.Any(c => Corner(d, c));

    // The ramp surface height (0..1) inside a slope cell at fractions fx, fz: each vertical edge stands 1 high when its
    // top corner exists, 0 when only the bottom one does; bilinear between them. Exact for straight ramps.
    public float RampHeight(int x, int y, int z, float fx, float fz)
    {
        if (!IsRamp(x, y, z, out var d)) return 0f;
        float H(BlockCorner top) => Corner(d, top) ? 1f : 0f;
        float h00 = H(BlockCorner.C010), h10 = H(BlockCorner.C110), h01 = H(BlockCorner.C011), h11 = H(BlockCorner.C111);
        return (h00 * (1 - fx) + h10 * fx) * (1 - fz) + (h01 * (1 - fx) + h11 * fx) * fz;
    }

    // Where the feet rest below (or up to stepUp above) a point: a solid block's top or a ramp surface.
    public float? SurfaceAt(Vector3 at, float stepUp, int maxDrop = 6)
    {
        int x = (int)MathF.Floor(at.X), z = (int)MathF.Floor(at.Z);
        float fx = at.X - x, fz = at.Z - z;
        var top = (int)MathF.Floor(at.Y + stepUp);
        for (var cy = top; cy >= top - maxDrop - 1; cy--)
        {
            if (WaterSlab(x, cy, z)) return map.WaterFloor <= at.Y + stepUp + 0.001f ? map.WaterFloor : null;
            if (!Inside(x, cy, z)) continue;
            if (IsRamp(x, cy, z, out _))
            {
                var surface = cy + RampHeight(x, cy, z, fx, fz);
                if (surface > cy + 0.001f || RampFloor(x, cy, z))
                    if (surface <= at.Y + stepUp + 0.001f) return OnWater(surface);
                continue;
            }
            if (Supports(x, cy, z) && cy + 1 <= at.Y + stepUp + 0.001f) return OnWater(cy + 1);
            if (Supports(x, cy, z)) return null;   // a wall in the way above the step height
        }
        return null;
    }

    // Whether a shot passes the cell, as the client decides it (ShotHelper.InstantShot / ProjectileMovementRocket.
    // CanPenetrate): any solid block stops a shot unless it is replaceable or its visual is marked passable by shots,
    // and force gate entrances let shots through (RaycastHelper.IsGateEntrance). Team passability does not matter:
    // a force field stops shots from both sides, so a bot cannot shoot through its own spawn field.
    public bool ShotClear(int x, int y, int z)
    {
        if (y >= map.SizeY && x >= 0 && z >= 0 && x < map.SizeX && z < map.SizeZ) return true;
        if (!Inside(x, y, z)) return false;
        var block = map[x, y, z];
        if (block.IsAir || !block.IsSolid) return true;
        var card = block.Card;
        if (card.IsVisualSlope && block.VData != 0) return true;
        if (card.Replaceable || card.Visual?.CanBePassedByShot == true) return true;
        return card.Id is "block_force_gate" or "block_force_gate_disco";
    }

    // Whether a shot passes the point p. ShotClear decides a whole cell; a slope cell with cut corners is only open
    // outside the hull of its remaining corners, where the client's collider is (SlopeSolid). Treating every cut
    // slope as open let turrets and bots shoot through terrain whose edges are slopes (2026-12-08 owner report).
    public bool ShotClearAt(Vector3 p)
    {
        int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y), z = (int)MathF.Floor(p.Z);
        if (!Inside(x, y, z)) return ShotClear(x, y, z);
        var block = map[x, y, z];
        if (block.IsAir || !block.IsSolid || !block.Card.IsVisualSlope || block.VData == 0) return ShotClear(x, y, z);
        var card = block.Card;
        if (card.Replaceable || card.Visual?.CanBePassedByShot == true) return true;
        return !SlopeSolid.Contains(block.VData, new Vector3(x, y, z), p);
    }

    // Whether a drilling device is stopped at p: DrillLogic's RaycastDrillMovement stops on any chunk collider, so
    // every solid block counts (replaceable and shot-passable ones too, and the drill's own team's), and a slope
    // only inside its hull.
    public bool DrillStopsAt(Vector3 p)
    {
        int x = (int)MathF.Floor(p.X), y = (int)MathF.Floor(p.Y), z = (int)MathF.Floor(p.Z);
        if (!Inside(x, y, z)) return y >= 0 && y < map.SizeY;   // the map's sides and floor; open sky above
        var block = map[x, y, z];
        if (block.IsAir) return false;
        // A falling torpedo rests on mud. Its drill must be able to clear that
        // support even though players can walk through it.
        if (!block.IsSolid)
            return block.Card.InsideScreenEffect == BlockInsideScreenEffectType.Mud && !block.Card.PassableBlockFalling;
        if (block.Card.IsVisualSlope && block.VData != 0) return SlopeSolid.Contains(block.VData, new Vector3(x, y, z), p);
        return true;
    }

    // The first point along a..b where a drill stops (sampled every 0.05 m), or null.
    public Vector3? FirstDrillStop(Vector3 a, Vector3 b)
    {
        var d = b - a;
        var steps = Math.Max(1, (int)MathF.Ceiling(d.Length() / 0.05f));
        for (var i = 1; i <= steps; i++)
        {
            var p = a + d * (i / (float)steps);
            if (DrillStopsAt(p)) return p;
        }
        return null;
    }

    // Objective cubes are units, not blocks, but they stop shots like walls: every cube blocks sight; the bot's own
    // team's cubes, and anything else that is not an objective of another team (a destroyed generator's debris), also
    // stop its shots (an enemy cube is a target, resolved with the other shot targets). A unit whose card blocks
    // movement (shield generators, base cubes, debris) also fills its footprint cells like a block for movement:
    // heroes cannot walk into it and stand on top of it.
    private readonly List<(Vector3 Centre, Vector3 Half, bool Own)> _cubes = [];
    private readonly HashSet<(int, int, int)> _unitCells = [];

    public BotGrid WithCubes(IEnumerable<Unit> units)
    {
        foreach (var o in units)
        {
            var size = o.UnitCard?.Size;
            var half = new Vector3((size?.x ?? 1) * 0.5f, (size?.y ?? 1) * 0.5f, (size?.z ?? 1) * 0.5f);
            var centre = o.GetMidpoint();
            var objective = o.UnitCard?.Health?.Health?.HealthType == HealthType.Objective;
            _cubes.Add((centre, half, o.Team == team || !objective));
            if (o.UnitCard?.BlockMovement != true) continue;
            var min = centre - half; var max = centre + half;
            for (var x = (int)MathF.Floor(min.X + 0.01f); x <= (int)MathF.Floor(max.X - 0.01f); x++)
            for (var y = (int)MathF.Floor(min.Y + 0.01f); y <= (int)MathF.Floor(max.Y - 0.01f); y++)
            for (var z = (int)MathF.Floor(min.Z + 0.01f); z <= (int)MathF.Floor(max.Z - 0.01f); z++)
                _unitCells.Add((x, y, z));
        }
        return this;
    }

    private bool UnitCell(int x, int y, int z) => _unitCells.Count > 0 && _unitCells.Contains((x, y, z));
    public bool InUnit(Vector3 p) => UnitCell((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z));

    // The build-phase barriers (ZoneBarrier splitters): walls across the map at x = floor(v) + 0.5, active in Build and
    // Build2. No hero crosses one, so the whole cell column it runs through is closed.
    private readonly List<int> _barrierColumns = [];

    public BotGrid WithBarriers(IEnumerable<float> xs)
    {
        foreach (var x in xs) _barrierColumns.Add((int)MathF.Floor(x));
        return this;
    }

    public bool HasBarriers => _barrierColumns.Count > 0;
    private bool BarrierColumn(int x) => _barrierColumns.Count > 0 && _barrierColumns.Contains(x);

    // Whether a point is on the same side of every active barrier as `home` (where the bot stands): build tasks beyond
    // a barrier wait for it to drop.
    public bool SameSide(Vector3 home, Vector3 p)
    {
        foreach (var column in _barrierColumns)
        {
            var wall = column + 0.5f;
            if (MathF.Sign(home.X - wall) != MathF.Sign(p.X - wall)) return false;
        }
        return true;
    }

    // The hero's body (a BodyRadius-wide column from the feet to head height) at `at` overlaps no closed cell.
    public const float BodyRadius = 0.3f;
    public bool BodyClear(Vector3 at)
    {
        int x0 = (int)MathF.Floor(at.X - BodyRadius), x1 = (int)MathF.Floor(at.X + BodyRadius);
        int z0 = (int)MathF.Floor(at.Z - BodyRadius), z1 = (int)MathF.Floor(at.Z + BodyRadius);
        int y0 = (int)MathF.Floor(at.Y + 0.1f), y1 = (int)MathF.Floor(at.Y + 1.7f);
        for (var x = x0; x <= x1; x++)
        for (var z = z0; z <= z1; z++)
        for (var y = y0; y <= y1; y++)
            if (!Clear(x, y, z)) return false;
        return true;
    }

    // Tesla arcs must clear the entire segment, including the last metre next to the target.
    public bool ClearTeslaArc(Vector3 a, Vector3 b)
    {
        if (!SameSide(a, b)) return false;
        // Walk every crossed cell, even when a corner falls between the slope samples.
        int Kind(int x, int y, int z) => ShotClear(x, y, z) ? map.ShotCellKind(x, y, z) : 1;
        if (ShotBoundaryTrace.Trace(a.X, a.Y, a.Z, b.X, b.Y, b.Z, Kind, out _) ||
            FirstShotStop(a, b).HasValue) return false;
        foreach (var c in _cubes)
            if (BotAim.SegmentHitsBox(a, b, c.Centre, c.Half, out var at) && (at - a).LengthSquared() > 0.01f)
                return false;
        return true;
    }

    // Clear line of fire from a to b through the block grid, sampled every 0.2 m; cells within 1 m of b are ignored
    // (the target may itself stand in them). No cube may stand in between either.
    public bool Visible(Vector3 a, Vector3 b)
    {
        var d = b - a;
        var steps = (int)MathF.Ceiling(d.Length() / 0.2f);
        for (var i = 1; i < steps; i++)
        {
            var p = a + d * (i / (float)steps);
            if ((b - p).LengthSquared() < 1f) break;
            if (!ShotClearAt(p)) return false;
        }
        foreach (var c in _cubes)
            if (BotAim.SegmentHitsBox(a, b, c.Centre, c.Half, out var at) && (b - at).LengthSquared() >= 1f && (at - a).LengthSquared() > 0.01f)
                return false;
        return true;
    }

    // The first point along a segment that stops a shot (a block, sampled every 0.1 m, or one of the team's own cubes),
    // or null.
    public Vector3? FirstBlocked(Vector3 a, Vector3 b)
    {
        var stop = FirstShotStop(a, b);
        var best = stop.HasValue ? Vector3.Distance(a, stop.Value) : float.MaxValue;
        foreach (var c in _cubes)
        {
            if (!c.Own || !BotAim.SegmentHitsBox(a, b, c.Centre, c.Half, out var at)) continue;
            var d = Vector3.Distance(a, at);
            if (d < best) { best = d; stop = at; }
        }
        return stop;
    }

    // The first cell along a segment that stops the hero's body (dashes), or null: allied force fields let it through.
    public Vector3? FirstBlockedBody(Vector3 a, Vector3 b) => FirstStop(a, b, Clear);

    private Vector3? FirstShotStop(Vector3 a, Vector3 b)
    {
        var d = b - a;
        var steps = Math.Max(1, (int)MathF.Ceiling(d.Length() / 0.1f));
        for (var i = 1; i <= steps; i++)
        {
            var p = a + d * (i / (float)steps);
            if (!ShotClearAt(p)) return p;
        }
        return null;
    }

    private static Vector3? FirstStop(Vector3 a, Vector3 b, Func<int, int, int, bool> open)
    {
        var d = b - a;
        var steps = Math.Max(1, (int)MathF.Ceiling(d.Length() / 0.1f));
        for (var i = 1; i <= steps; i++)
        {
            var p = a + d * (i / (float)steps);
            if (!open((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z))) return p;
        }
        return null;
    }

    public bool SettleStandable(Vector3 at, out int x, out int y, out int z) => SettleStandable(at, 3, 3, out x, out y, out z);

    // As above, looking up to `down` cells below and `up` above (a hero teleported into the air falls to the ground).
    public bool SettleStandable(Vector3 at, int down, int up, out int x, out int y, out int z)
    {
        x = (int)MathF.Floor(at.X); y = (int)MathF.Floor(at.Y + 0.1f); z = (int)MathF.Floor(at.Z);
        for (var d = 0; d <= Math.Max(down, up); d++)
        {
            if (d <= down && Standable(x, y - d, z)) { y -= d; return true; }
            if (d <= up && Standable(x, y + d, z)) { y += d; return true; }
        }
        return false;
    }

    private bool StepTarget(int cx, int cy, int cz, int nx, int nz, out int ny, out bool jump)
    {
        jump = false;
        ny = cy;
        if (Standable(nx, cy + 1, nz) && Clear(cx, cy + 2, cz)) { ny = cy + 1; jump = true; return true; }
        if (Standable(nx, cy, nz)) return true;
        if (!Clear(nx, cy, nz) || !Clear(nx, cy + 1, nz)) return false;
        for (var d = 1; d <= MaxDrop; d++)
        {
            if (!Clear(nx, cy - d, nz)) return false;
            if (Standable(nx, cy - d, nz)) { ny = cy - d; return true; }
        }
        return false;
    }

    public enum PathAction : byte { None, Dig, Build }

    // A waypoint; Dig: break Cells (feet, head) with the dig tool before stepping in; Build: place a crate in Cells[0]
    // and step up onto it.
    public readonly record struct Waypoint(Vector3 Position, bool Up, PathAction Action = PathAction.None, (int X, int Y, int Z)[]? Cells = null);

    // Digging: a block in the way the bot may break with its dig tool. Never locked or indestructible blocks, force
    // fields, metal, or its own team's blocks; at most MaxDigHits tool hits.
    public const int MaxDigHits = 12;
    public float DigDamage { get; set; } = 25f;   // a tool's mining world damage (25 for every hero tool)
    private readonly HashSet<(int, int, int)> _noWork = [];
    public void Forbid((int X, int Y, int Z) cell) => _noWork.Add(cell);

    public int DigHits(int x, int y, int z)
    {
        if (!Inside(x, y, z) || UnitCell(x, y, z) || BarrierColumn(x)) return -1;
        var b = map[x, y, z];
        if (b.IsAir || Clear(x, y, z)) return 0;
        var card = b.Card;
        if (b.IsLocked || !card.Destructible || card.Health is not { MaxHealth: > 0 } health || _noWork.Contains((x, y, z)) ||
            card.Id is "block_metal" or "block_force_gate" or "block_force_gate_disco" || (b.Team == team && b.Team != TeamType.Neutral)) return -1;
        var perHit = DigDamage - health.Toughness;
        if (perHit <= 0f) return -1;
        var left = health.MaxHealth * (1f - b.Damage / 255f);
        var hits = (int)MathF.Ceiling(left / perHit);
        return hits <= MaxDigHits ? Math.Max(1, hits) : -1;
    }

    public bool LastPathReached { get; private set; }
    public int LastExpansions { get; private set; }

    // A* over walk / jump-up-one / drop moves; with dig, also through diggable blocks at walking height; with build,
    // also up a crate placed in front (a step onto a ledge two up). Goal: any standable cell within goalRadius
    // horizontally (and 3 cells vertically) of goal; with sightRange > 0, any cell within sightRange of goal with a
    // clear grid line from eye height. When unreachable, the path leads to the explored cell closest to the goal
    // (LastPathReached false).
    public List<Waypoint> FindPath(Vector3 from, Vector3 goal, float goalRadius, float sightRange = 0f, int budget = 60000,
        bool dig = false, bool build = false)
    {
        var search = StartRoute(from, goal, goalRadius, sightRange, budget, dig, build);
        search.Step(int.MaxValue);
        LastPathReached = search.Reached;
        LastExpansions = search.Expansions;
        return search.Path();
    }

    // The same search, run a slice at a time: a zone gives its bots a fixed number of expansions per tick, so a long
    // search (a failed one runs its whole budget, ~300 ms on the live VPS) spreads over ticks instead of stalling the
    // zone and the server's other matches (2026-12-09).
    public RouteSearch StartRoute(Vector3 from, Vector3 goal, float goalRadius, float sightRange = 0f, int budget = 60000,
        bool dig = false, bool build = false) => new(this, from, goal, goalRadius, sightRange, budget, dig, build);

    public sealed class RouteSearch
    {
        private readonly BotGrid _grid;
        private readonly MapBinary _map;
        private readonly Vector3 _from, _goal;
        private readonly float _goalRadius, _sightRange;
        private readonly int _budget;
        private readonly bool _dig, _build;
        private readonly Dictionary<int, (PathAction Action, (int X, int Y, int Z)[] Cells)> _actions = new();
        private readonly Dictionary<int, float> _g = new();
        private readonly Dictionary<int, int> _parent = new();
        private readonly HashSet<int> _up = new();
        private readonly HashSet<int> _closed = new();
        private readonly PriorityQueue<int, float> _open = new();
        private readonly int _start, _sx, _sy, _sz;
        private int _best, _found = -1;
        private float _bestH;

        public bool Done { get; private set; }
        public bool Reached => _found >= 0;
        public int Expansions { get; private set; }
        public Vector3 Goal => _goal;

        internal RouteSearch(BotGrid grid, Vector3 from, Vector3 goal, float goalRadius, float sightRange, int budget, bool dig, bool build)
        {
            _grid = grid; _map = grid.GridMap; _from = from; _goal = goal; _goalRadius = goalRadius; _sightRange = sightRange;
            _budget = budget; _dig = dig; _build = build;
            if (!grid.SettleStandable(from, out _sx, out _sy, out _sz)) { Done = true; return; }
            _start = Key(_sx, _sy, _sz);
            _g[_start] = 0f;
            _open.Enqueue(_start, H(_sx, _sy, _sz));
            _best = _start; _bestH = H(_sx, _sy, _sz);
        }

        private int Key(int x, int y, int z) => x + _map.SizeX * (z + _map.SizeZ * y);
        private void Unkey(int k, out int x, out int y, out int z) { x = k % _map.SizeX; var r = k / _map.SizeX; z = r % _map.SizeZ; y = r / _map.SizeZ; }
        private float H(int x, int y, int z) => Vector3.Distance(new Vector3(x + 0.5f, y, z + 0.5f), _goal);

        private bool IsGoal(int x, int y, int z)
        {
            var c = new Vector3(x + 0.5f, y, z + 0.5f);
            // The bot's own cell is judged from its actual eye: from a cell's centre a line may clear a wall edge that
            // it grazes from where the bot stands, and the bot would stop with no shot.
            if (_sightRange > 0f)
            {
                var feet = x == _sx && y == _sy && z == _sz ? _from : c with { Y = _grid.OnWater(c.Y) };
                var eye = feet + Vector3.UnitY * (_grid.Swimming(feet) ? SwimEyeHeight : EyeHeight);
                return Vector3.Distance(eye, _goal) <= _sightRange && _grid.Visible(eye, _goal);
            }
            return new Vector2(c.X - _goal.X, c.Z - _goal.Z).Length() <= _goalRadius && MathF.Abs(c.Y - _goal.Y) <= 3f;
        }

        // Runs up to max expansions; returns how many it used. Done once the goal is found, the open set is empty, or
        // the search's own budget is spent.
        public int Step(int max)
        {
            var used = 0;
            while (!Done && used < max)
            {
                if (_open.Count == 0 || Expansions >= _budget) { Done = true; break; }
                var current = _open.Dequeue();
                if (!_closed.Add(current)) continue;
                Expansions++; used++;
                Unkey(current, out var cx, out var cy, out var cz);
                if (IsGoal(cx, cy, cz)) { _found = current; Done = true; break; }
                var h = H(cx, cy, cz);
                if (h < _bestH) { _bestH = h; _best = current; }
                var gc = _g[current];
                for (var i = 0; i < 8; i++)
                {
                    int nx = cx + Dx[i], nz = cz + Dz[i];
                    var diagonal = i >= 4;
                    if (diagonal && (!_grid.Clear(cx + Dx[i], cy, cz) || !_grid.Clear(cx, cy, cz + Dz[i]))) continue;
                    if (!_grid.StepTarget(cx, cy, cz, nx, nz, out var ny, out var jump)) continue;
                    var next = Key(nx, ny, nz);
                    var cost = gc + (diagonal ? 1.414f : 1f) * (_grid.SwimCell(nx, ny, nz) ? 2f : 1f) + (jump ? 1.5f : 0f) + (_grid.OnPad(nx, ny, nz) ? PadCost : 0f) + (ny < cy ? 0.3f * (cy - ny) : 0f);
                    if (_g.TryGetValue(next, out var known) && known <= cost) continue;
                    _g[next] = cost;
                    _parent[next] = current;
                    if (jump) _up.Add(next); else _up.Remove(next);
                    _actions.Remove(next);
                    _open.Enqueue(next, cost + H(nx, ny, nz));
                }
                if (!_dig && !_build) continue;
                for (var i = 0; i < 4; i++)   // work moves, straight only
                {
                    int nx = cx + Dx[i], nz = cz + Dz[i];
                    // Dig: break the blocks at feet and head height and walk in on the same floor.
                    if (_dig && _grid.Supports(nx, cy - 1, nz))
                    {
                        int feet = _grid.DigHits(nx, cy, nz), head = _grid.DigHits(nx, cy + 1, nz);
                        if (feet >= 0 && head >= 0 && feet + head > 0)
                        {
                            var next = Key(nx, cy, nz);
                            var cost = gc + 3f + 0.6f * (feet + head);
                            if (!_g.TryGetValue(next, out var known) || known > cost)
                            {
                                _g[next] = cost; _parent[next] = current; _up.Remove(next);
                                _actions[next] = (PathAction.Dig, feet > 0 && head > 0 ? [(nx, cy, nz), (nx, cy + 1, nz)] : feet > 0 ? [(nx, cy, nz)] : [(nx, cy + 1, nz)]);
                                _open.Enqueue(next, cost + H(nx, cy, nz));
                            }
                        }
                    }
                    // Build: a crate in the free cell ahead (on a floor), then up onto it; from there a ledge two up is a
                    // normal jump.
                    if (_build && _grid.Clear(nx, cy, nz) && _grid.Supports(nx, cy - 1, nz) && _grid.Clear(nx, cy + 1, nz) && _grid.Clear(nx, cy + 2, nz) &&
                        _grid.Clear(cx, cy + 2, cz) && !_grid._noWork.Contains((nx, cy, nz)) && !_grid.Standable(nx, cy + 1, nz))
                    {
                        var next = Key(nx, cy + 1, nz);
                        var cost = gc + 6f;
                        if (!_g.TryGetValue(next, out var known) || known > cost)
                        {
                            _g[next] = cost; _parent[next] = current; _up.Add(next);
                            _actions[next] = (PathAction.Build, [(nx, cy, nz)]);
                            _open.Enqueue(next, cost + H(nx, cy + 1, nz));
                        }
                    }
                }
            }
            return used;
        }

        // The route found, or toward the explored cell closest to the goal; empty when the start was not standable.
        public List<Waypoint> Path()
        {
            var path = new List<Waypoint>();
            if (_g.Count == 0) return path;
            var end = _found >= 0 ? _found : _best;
            var cells = new List<int>();
            for (var k = end; k != _start; k = _parent[k]) cells.Add(k);
            cells.Reverse();
            foreach (var k in cells)
            {
                Unkey(k, out var x, out var y, out var z);
                var work = _actions.TryGetValue(k, out var a) ? a : (PathAction.None, null);
                path.Add(new Waypoint(new Vector3(x + 0.5f, y, z + 0.5f), _up.Contains(k), work.Item1, work.Item2));
            }
            return path;
        }
    }
}
