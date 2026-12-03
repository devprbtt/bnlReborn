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
    private const int MaxDrop = 4;

    private static readonly int[] Dx = [1, -1, 0, 0, 1, 1, -1, -1];
    private static readonly int[] Dz = [0, 0, 1, -1, 1, -1, 1, -1];

    public int SizeX => map.SizeX;
    public int SizeY => map.SizeY;
    public int SizeZ => map.SizeZ;

    private bool Inside(int x, int y, int z) => x >= 0 && z >= 0 && y >= 0 && x < map.SizeX && z < map.SizeZ && y < map.SizeY;

    public bool Clear(int x, int y, int z)
    {
        if (y >= map.SizeY && x >= 0 && z >= 0 && x < map.SizeX && z < map.SizeZ) return true;
        if (!Inside(x, y, z)) return false;
        var block = map[x, y, z];
        if (block.IsAir) return true;
        return !block.IsSolid || PassableForTeam(block);
    }

    public bool Supports(int x, int y, int z)
    {
        if (!Inside(x, y, z)) return false;
        var block = map[x, y, z];
        return !block.IsAir && block.IsSolid && !PassableForTeam(block);
    }

    private bool PassableForTeam(BlockBinary block)
    {
        var card = block.Card;
        if (card.IsVisualSlope && block.VData != 0) return true;
        return card.Passable switch
        {
            BlockPassableType.Any => true,
            BlockPassableType.Ally => block.Team == team,
            BlockPassableType.Enemy => block.Team != team,
            _ => false
        };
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
        Clear(x, y, z) && Clear(x, y + 1, z) && (Supports(x, y - 1, z) || RampTop(x, y - 1, z) || RampFloor(x, y, z));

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
            if (!Inside(x, cy, z)) continue;
            if (IsRamp(x, cy, z, out _))
            {
                var surface = cy + RampHeight(x, cy, z, fx, fz);
                if (surface > cy + 0.001f || RampFloor(x, cy, z))
                    if (surface <= at.Y + stepUp + 0.001f) return surface;
                continue;
            }
            if (Supports(x, cy, z) && cy + 1 <= at.Y + stepUp + 0.001f) return cy + 1;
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

    // Objective cubes are units, not blocks, but they stop shots like walls: every cube blocks sight; the bot's own
    // team's cubes also stop its shots (an enemy cube is a target, resolved with the other shot targets).
    private readonly List<(Vector3 Centre, Vector3 Half, bool Own)> _cubes = [];

    public BotGrid WithCubes(IEnumerable<Unit> objectives)
    {
        foreach (var o in objectives)
        {
            var size = o.UnitCard?.Size;
            var half = new Vector3((size?.x ?? 1) * 0.5f, (size?.y ?? 1) * 0.5f, (size?.z ?? 1) * 0.5f);
            _cubes.Add((o.GetMidpoint(), half, o.Team == team));
        }
        return this;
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
            if (!ShotClear((int)MathF.Floor(p.X), (int)MathF.Floor(p.Y), (int)MathF.Floor(p.Z))) return false;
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
        var stop = FirstStop(a, b, ShotClear);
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

    public bool SettleStandable(Vector3 at, out int x, out int y, out int z)
    {
        x = (int)MathF.Floor(at.X); y = (int)MathF.Floor(at.Y + 0.1f); z = (int)MathF.Floor(at.Z);
        for (var d = 0; d <= 3; d++)
        {
            if (Standable(x, y - d, z)) { y -= d; return true; }
            if (Standable(x, y + d, z)) { y += d; return true; }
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

    public readonly record struct Waypoint(Vector3 Position, bool Up);

    // A* over walk / jump-up-one / drop moves. Goal: any standable cell within goalRadius horizontally (and 3 cells
    // vertically) of goal; with sightRange > 0, any cell within sightRange of goal with a clear grid line from eye
    // height. When unreachable, the path leads to the explored cell closest to the goal.
    public List<Waypoint> FindPath(Vector3 from, Vector3 goal, float goalRadius, float sightRange = 0f, int budget = 60000)
    {
        var path = new List<Waypoint>();
        if (!SettleStandable(from, out var sx, out var sy, out var sz)) return path;
        int Key(int x, int y, int z) => x + map.SizeX * (z + map.SizeZ * y);
        void Unkey(int k, out int x, out int y, out int z) { x = k % map.SizeX; var r = k / map.SizeX; z = r % map.SizeZ; y = r / map.SizeZ; }
        float H(int x, int y, int z) => Vector3.Distance(new Vector3(x + 0.5f, y, z + 0.5f), goal);
        bool IsGoal(int x, int y, int z)
        {
            var c = new Vector3(x + 0.5f, y, z + 0.5f);
            if (sightRange > 0f)
                return Vector3.Distance(c + Vector3.UnitY * EyeHeight, goal) <= sightRange && Visible(c + Vector3.UnitY * EyeHeight, goal);
            return new Vector2(c.X - goal.X, c.Z - goal.Z).Length() <= goalRadius && MathF.Abs(c.Y - goal.Y) <= 3f;
        }

        var start = Key(sx, sy, sz);
        var g = new Dictionary<int, float> { [start] = 0f };
        var parent = new Dictionary<int, int>();
        var up = new HashSet<int>();
        var closed = new HashSet<int>();
        var open = new PriorityQueue<int, float>();
        open.Enqueue(start, H(sx, sy, sz));
        int best = start; var bestH = H(sx, sy, sz); int found = -1;
        var expansions = 0;
        while (open.Count > 0 && expansions < budget)
        {
            var current = open.Dequeue();
            if (!closed.Add(current)) continue;
            expansions++;
            Unkey(current, out var cx, out var cy, out var cz);
            if (IsGoal(cx, cy, cz)) { found = current; break; }
            var h = H(cx, cy, cz);
            if (h < bestH) { bestH = h; best = current; }
            var gc = g[current];
            for (var i = 0; i < 8; i++)
            {
                int nx = cx + Dx[i], nz = cz + Dz[i];
                var diagonal = i >= 4;
                if (diagonal && (!Clear(cx + Dx[i], cy, cz) || !Clear(cx, cy, cz + Dz[i]))) continue;
                if (!StepTarget(cx, cy, cz, nx, nz, out var ny, out var jump)) continue;
                var next = Key(nx, ny, nz);
                var cost = gc + (diagonal ? 1.414f : 1f) + (jump ? 1.5f : 0f) + (ny < cy ? 0.3f * (cy - ny) : 0f);
                if (g.TryGetValue(next, out var known) && known <= cost) continue;
                g[next] = cost;
                parent[next] = current;
                if (jump) up.Add(next); else up.Remove(next);
                open.Enqueue(next, cost + H(nx, ny, nz));
            }
        }
        var end = found >= 0 ? found : best;
        var cells = new List<int>();
        for (var k = end; k != start; k = parent[k]) cells.Add(k);
        cells.Reverse();
        foreach (var k in cells)
        {
            Unkey(k, out var x, out var y, out var z);
            path.Add(new Waypoint(new Vector3(x + 0.5f, y, z + 0.5f), up.Contains(k)));
        }
        return path;
    }
}
