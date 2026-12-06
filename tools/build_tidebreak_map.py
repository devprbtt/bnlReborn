"""Generate Maps/map_sr2_tidebreak.bnlbin, a new 3-cube (two Cubes and a Base) map.

Run from the server repository root:  python tools/build_tidebreak_map.py [--check]

The layout follows the measured conventions of the most-played 3-cube maps
(Wilson's Bay Mid Edit, Olympia Ivy Edit, Beach Base Mid Edit, Stone Temple Mid
Edit, Mountain Express, Sky Bridge Don Edit, Blockageddon 3 Cube):

* teams on the X axis, team1 at low X, exact mirror across the centre plane;
* base island at the far end, bridge to an enclosed spawn, main island with the
  two shield cubes in opposite lanes, neutral centre with the drops on X = W/2;
* front cube ~31 blocks from centre, second ~53, base ~104; build barriers at
  centre +/- 14.5;
* indestructible metal under every objective, metal rim around the base;
* spawn rooms walled in metal, doors of team-owned force field, interior filled
  with block_air_locked (the native no-build fill);
* every solid block connected to a stability anchor (metal, force field or the
  liquid-plane layer), so nothing collapses when the match loads.

Generation is deterministic (fixed seed). tools/validate_tidebreak_map.py checks
the output independently.
"""
import argparse
import base64
import hashlib
import json
from pathlib import Path
import zlib

import numpy as np

MAP_ID = 'map_sr2_tidebreak'
NAME = 'Tidebreak'
DESCRIPTION = ('Two harbour forts face off across a tidal channel. Push the causeway '
               'or flank over the reef bridges. Two Cubes and a Base.')
X, Y, Z = 256, 48, 104
HALF = X // 2
SEED = 20261206
PLANE = 2.5      # liquid surface; the y=2 layer anchors terrain stability
KILL = 1.5

AIR, DIRT, SAND, STONE, GRASS, BRICK, WOOD, METAL, TREE, LEAF = 0, 1, 2, 3, 5, 7, 8, 10, 11, 12
CRATE, ROCK, FORCE_FIELD, FLATGRASS, GRANITE, LOCKED, CONCRETE = 17, 27, 44, 45, 46, 59, 9
SANDBAG = 21
SLOPED = {DIRT, SAND, STONE, CONCRETE, LEAF, ROCK, GRANITE}

# Slope vdata is a bitmask of *missing* corners. Bit order (BlockCorner):
# C000, C100, C010, C001, C110, C011, C101, C111 (digits are x, y, z).
RAMP_DOWN = {(1, 0): 0x90, (-1, 0): 0x24, (0, 1): 0xA0, (0, -1): 0x14}
# Mirroring x swaps C0yz <-> C1yz.
MIRROR_BITS = [1, 0, 4, 6, 2, 7, 3, 5]

# Objectives (corner positions; pivot_type zero). Team2 is mirrored.
# Surface heights (top solid block y).
BASE_TOP, NORTH_TOP, SOUTH_TOP, RIDGE_TOP = 15, 16, 13, 13
SPAWN_FLOOR, CENTRE_TOP, PLAZA_TOP = 11, 8, 9
NORTH_DECK, SOUTH_DECK = 10, 9
BASE = (22, BASE_TOP + 1, 50)      # unit_base_shield_rush, 4x4x4
CUBE2 = (74, NORTH_TOP + 1, 80)    # unit_shield_line_2_to_base, 2x2x2 (north lane)
CUBE1 = (95, SOUTH_TOP + 1, 22)    # unit_shield_line_1_to_2, 2x2x2 (south lane)
SPAWN = (56.5, SPAWN_FLOOR + 1, 52.5)   # feet position inside the room


def value_noise(rng, scale, octaves=3):
    """Smooth fractal value noise on the team1 half (HALF x Z), range ~[-1, 1]."""
    out = np.zeros((HALF, Z))
    amp, total = 1.0, 0.0
    for o in range(octaves):
        cell = scale / (2 ** o)
        gx, gz = int(HALF / cell) + 3, int(Z / cell) + 3
        grid = rng.uniform(-1, 1, (gx, gz))
        xs = np.arange(HALF) / cell
        zs = np.arange(Z) / cell
        x0, z0 = xs.astype(int), zs.astype(int)
        fx, fz = xs - x0, zs - z0
        fx, fz = fx * fx * (3 - 2 * fx), fz * fz * (3 - 2 * fz)
        a = grid[x0][:, z0]
        b = grid[x0 + 1][:, z0]
        c = grid[x0][:, z0 + 1]
        d = grid[x0 + 1][:, z0 + 1]
        fx, fz = fx[:, None], fz[None, :]
        out += amp * ((a * (1 - fx) + b * fx) * (1 - fz) + (c * (1 - fx) + d * fx) * fz)
        total += amp
        amp *= 0.5
    return out / total


def ellipse(cx, cz, rx, rz):
    xs = np.arange(HALF)[:, None]
    zs = np.arange(Z)[None, :]
    return ((xs + 0.5 - cx) / rx) ** 2 + ((zs + 0.5 - cz) / rz) ** 2


def coast_distance(land):
    """4-neighbour BFS distance from water, inside land (0 on water)."""
    dist = np.where(land, 10 ** 6, 0)
    while True:
        nb_min = np.full_like(dist, 10 ** 6)       # map edges count as water
        nb_min[1:, :] = dist[:-1, :]
        nb_min[0, :] = 0
        nb_min[:-1, :] = np.minimum(nb_min[:-1, :], dist[1:, :])
        nb_min[-1, :] = np.minimum(nb_min[-1, :], dist[-1, :])  # mirror: x=128 equals x=127
        nb_min[:, 1:] = np.minimum(nb_min[:, 1:], dist[:, :-1])
        nb_min[:, 0] = 0
        nb_min[:, :-1] = np.minimum(nb_min[:, :-1], dist[:, 1:])
        nb_min[:, -1] = 0
        new = np.where(land, np.minimum(dist, nb_min + 1), 0)
        if (new == dist).all():
            return dist
        dist = new


def lipschitz_raise(h, land):
    """Raise land cells so that 4-neighbour steps are at most 1 (plateaus grow ramps)."""
    h = h.copy()
    while True:
        nb = np.full_like(h, -99)
        nb[1:, :] = np.maximum(nb[1:, :], h[:-1, :])
        nb[:-1, :] = np.maximum(nb[:-1, :], h[1:, :])
        nb[-1, :] = np.maximum(nb[-1, :], h[-1, :])  # mirrored neighbour
        nb[:, 1:] = np.maximum(nb[:, 1:], h[:, :-1])
        nb[:, :-1] = np.maximum(nb[:, :-1], h[:, 1:])
        new = np.where(land, np.maximum(h, nb - 1), h)
        if (new == h).all():
            return h
        h = new


def build():
    rng = np.random.RandomState(SEED)
    n1 = value_noise(rng, 24)
    n2 = value_noise(rng, 10)

    # ---- land masks (team1 half) ---------------------------------------
    base_island = ellipse(24, 52, 18, 20) + 0.25 * n2 < 1
    main_island = (ellipse(80, 52, 31, 47) + 0.18 * n1 + 0.08 * n2 < 1)
    main_island &= np.arange(HALF)[:, None] >= 47
    centre_isle = ellipse(128, 52, 15, 21) + 0.15 * n2 < 1
    causeway = np.zeros((HALF, Z), bool)
    causeway[100:HALF, 47:58] = True
    islets = (ellipse(40, 12, 5, 4) + 0.3 * n2 < 1) | (ellipse(38, 93, 4, 5) + 0.3 * n2 < 1)
    land = base_island | main_island | centre_isle | causeway | islets

    # ---- target heights (top solid y) ----------------------------------
    target = np.where(land, 10 + np.round(2 * n1 + 0.8 * n2), 0).astype(int)
    target[centre_isle | causeway] = CENTRE_TOP
    target[islets] = 6
    target = np.where(base_island, np.maximum(target, 11), target)
    target = np.where(ellipse(24, 52, 9, 10) < 1, BASE_TOP, target)        # base plateau
    target = np.where(ellipse(75, 81, 10, 9) < 1, NORTH_TOP, target)       # north hill (cube 2)
    target = np.where(ellipse(96, 23, 8, 7) < 1, SOUTH_TOP, target)        # south outcrop (cube 1)
    target = np.where(ellipse(88, 52, 6, 9) < 1, RIDGE_TOP, target)        # mid ridge
    target = np.where(ellipse(60, 52, 9, 8) < 1, SPAWN_FLOOR, target)      # spawn yard
    target = np.where(ellipse(128, 52, 7, 7) < 1, PLAZA_TOP, target)       # centre plaza
    target[land & (target < 5)] = 5

    h = lipschitz_raise(target, land)
    coast = coast_distance(land)
    h = np.where(land, np.minimum(h, 3 + coast), 0)   # beaches slope into the water
    # Flatten the plazas back after the coast cap (they sit well inland).
    for (cx, cz, rx, rz, v) in ((24, 52, 7, 8, BASE_TOP), (128, 52, 6, 6, PLAZA_TOP),
                                (60, 52, 7, 6, SPAWN_FLOOR)):
        m = (ellipse(cx, cz, rx, rz) < 1) & land
        h[m] = np.minimum(np.maximum(h[m], v), v)
    h = lipschitz_raise(h, land)
    h = np.where(land, np.minimum(h, 3 + coast), 0)

    ids = np.zeros((X, Y, Z), np.uint16)
    vdata = np.zeros((X, Y, Z), np.uint8)
    ldata = np.zeros((X, Y, Z), np.uint8)
    rock_noise = value_noise(rng, 6, 2)

    # ---- terrain columns ------------------------------------------------
    for x in range(HALF):
        for z in range(Z):
            if not land[x, z]:
                continue
            top = int(h[x, z])
            for y in range(0, top + 1):
                depth = top - y
                if top <= 5:
                    mat = SAND if depth < 3 else STONE
                elif depth == 0:
                    mat = DIRT
                elif depth < 3:
                    mat = DIRT
                elif depth < 6:
                    mat = GRANITE if rock_noise[x, z] > 0.25 else STONE
                else:
                    mat = STONE
                ids[x, y, z] = mat
            if top >= 13 and rock_noise[x, z] > 0.45:
                ids[x, top, z] = ROCK

    def fill(x0, x1, y0, y1, z0, z1, block, team=0):
        ids[x0:x1 + 1, y0:y1 + 1, z0:z1 + 1] = block
        vdata[x0:x1 + 1, y0:y1 + 1, z0:z1 + 1] = 0
        ldata[x0:x1 + 1, y0:y1 + 1, z0:z1 + 1] = team

    def clear_above(x0, x1, y0, z0, z1):
        fill(x0, x1, y0, Y - 1, z0, z1, AIR)

    def column_to(x, z, top, mat=DIRT):
        """Make (x, z) a solid column whose top block is at y=top."""
        for y in range(0, top + 1):
            if ids[x, y, z] == AIR:
                ids[x, y, z] = STONE if y < top - 2 else mat
        clear_above(x, x, top + 1, z, z)

    def surface(x, z):
        nz = np.nonzero(ids[x, :, z])[0]
        return int(nz.max()) if len(nz) else -1

    def wall(x, z, height, block=BRICK):
        """Stack blocks on the current surface (never floating)."""
        top = surface(x, z)
        if top >= int(PLANE):
            fill(x, x, top + 1, top + height, z, z, block)

    # ---- base: plateau, 6x6 metal pad, metal rim, low walls ------------
    bx, by, bz = BASE
    fill(bx - 1, bx + 4, by - 1, by - 1, bz - 1, bz + 4, METAL)
    fill(bx, bx + 3, by - 2, by - 2, bz, bz + 3, METAL)
    clear_above(bx - 1, bx + 4, by, bz - 1, bz + 4)
    fill(bx - 1, bx + 4, by, by, bz - 1, bz + 4, METAL)
    fill(bx, bx + 3, by, by + 3, bz, bz + 3, AIR)
    # Brick parapet on the enemy-facing side of the plateau, open where the
    # bridge ramp arrives (z 50..55), and a stone watch post at each end.
    for z in range(bz - 7, bz + 11):
        if 50 <= z <= 55:
            continue
        wall(bx + 9, z, 2)
    for pz in (bz - 9, bz + 11):
        for x in (bx + 8, bx + 9):
            for z in (pz, pz + 1):
                wall(x, z, 4, STONE)

    # ---- spawn room (metal shell, force-field doors, locked interior) ---
    sx0, sx1, sz0, sz1 = 52, 61, 49, 56
    fy0, fy1 = SPAWN_FLOOR, SPAWN_FLOOR + 6
    for x in range(sx0 - 4, sx1 + 5):
        for z in range(sz0 - 4, sz1 + 5):
            column_to(x, z, SPAWN_FLOOR)
    fill(sx0, sx1, fy0, fy1, sz0, sz1, METAL)
    fill(sx0 + 1, sx1 - 1, fy0 + 1, fy1 - 1, sz0 + 1, sz1 - 1, LOCKED)
    doors = [(sx1, sx1, sz0 + 2, sz1 - 2),      # east, toward the fight
             (sx0, sx0, sz0 + 2, sz1 - 2),      # west, toward the base bridge
             (sx0 + 3, sx1 - 3, sz1, sz1),      # north lane
             (sx0 + 3, sx1 - 3, sz0, sz0)]      # south lane
    for (x0, x1, z0, z1) in doors:
        fill(x0, x1, fy0 + 1, fy0 + 3, z0, z1, FORCE_FIELD, team=1)

    # ---- bridge base island -> spawn ------------------------------------
    for x in range(38, sx0):
        for z in range(51, 55):
            if not land[x, z] or h[x, z] < SPAWN_FLOOR:
                ids[x, SPAWN_FLOOR, z] = WOOD
                clear_above(x, x, SPAWN_FLOOR + 1, z, z)
        for z in (50, 55):
            if not land[x, z] or h[x, z] <= SPAWN_FLOOR:
                ids[x, SPAWN_FLOOR, z] = WOOD
                ids[x, SPAWN_FLOOR + 1, z] = BRICK
    # Ramp from the bridge landing (x=38, deck) up to the base plateau.
    for x in range(bx + 9, 38):
        for z in range(50, 56):
            column_to(x, z, min(BASE_TOP, SPAWN_FLOOR + 38 - x), STONE)

    # ---- objectives: metal foundations and rims ------------------------
    for (cx, cy, cz) in (CUBE2, CUBE1):
        for x in range(cx - 3, cx + 5):
            for z in range(cz - 3, cz + 5):
                column_to(x, z, cy - 1)
        fill(cx - 1, cx + 2, cy - 1, cy - 1, cz - 1, cz + 2, METAL)
        clear_above(cx - 1, cx + 2, cy, cz - 1, cz + 2)
        fill(cx - 1, cx + 2, cy, cy, cz - 1, cz + 2, METAL)
        fill(cx, cx + 1, cy, cy + 1, cz, cz + 1, AIR)
    # Cover near the cubes: a crenellated brick wall on the enemy side, plus a
    # low sea wall behind the front cube.
    for (cx, cy, cz) in (CUBE2, CUBE1):
        for z in range(cz - 4, cz + 6):
            if z in (cz, cz + 1):
                continue
            wall(cx + 5, z, 3 if (z % 2) else 2)
    cx, cy, cz = CUBE1
    for x in range(cx - 3, cx + 6):
        if x not in (cx, cx + 1):
            wall(x, cz - 5, 2)

    # ---- reef bridges and the causeway ----------------------------------
    def bridge(z0, z1, deck, x0):
        for x in range(x0, HALF):
            for z in range(z0, z1 + 1):
                if not land[x, z] or h[x, z] < deck:
                    ids[x, deck, z] = WOOD
                    clear_above(x, x, deck + 1, z, z)
            for z in (z0 - 1, z1 + 1):
                if (not land[x, z] or h[x, z] <= deck) and x % 4 != 1:
                    ids[x, deck, z] = WOOD
                    ids[x, deck + 1, z] = WOOD
        for px in (x0 + 4, HALF - 6):              # stone piers from the seabed
            for z in (z0, z1):
                for y in range(0, deck):
                    ids[px, y, z] = STONE
    bridge(81, 85, NORTH_DECK, 96)    # north reef bridge
    bridge(17, 21, SOUTH_DECK, 96)    # south reef bridge

    # Centre plaza: stone floor, four pillars and roof beams over the drop.
    for x in range(119, HALF):
        for z in range(43, 62):
            if land[x, z] and h[x, z] >= PLAZA_TOP - 1:
                ids[x, PLAZA_TOP, z] = STONE
                clear_above(x, x, PLAZA_TOP + 1, z, z)
    roof = PLAZA_TOP + 7
    for (px, pz) in ((120, 44), (120, 59)):
        fill(px, px + 1, PLAZA_TOP + 1, roof - 1, pz, pz + 1, STONE)
    fill(120, HALF - 1, roof, roof, 44, 45, CONCRETE)
    fill(120, HALF - 1, roof, roof, 59, 60, CONCRETE)
    fill(120, 121, roof, roof, 44, 60, CONCRETE)
    # Sandbag cover on the plaza approaches (drop cells on x=127/128 stay clear).
    for (sx, sz, n) in ((117, 47, 3), (117, 56, 3), (123, 40, 3), (123, 64, 3), (124, 51, 1), (124, 53, 1)):
        for i in range(n):
            wall(sx + (i if n == 1 else 0), sz + (0 if n == 1 else i), 1, SANDBAG)

    # ---- north overlook: stepped stone lookout behind the second cube ----
    lx, lz, peak = 66, 86, NORTH_TOP + 5
    for x in range(lx - 7, lx + 8):
        for z in range(lz - 7, lz + 8):
            if not (0 <= z < Z) or not land[x, z]:
                continue
            want = min(peak - max(abs(x - lx), abs(z - lz)) + 1, 3 + int(coast[x, z]))  # taper to the beach
            if want > surface(x, z):
                column_to(x, z, min(peak, want), STONE)
    for x in range(lx - 1, lx + 2):
        for z in range(lz - 1, lz + 2):
            if (x, z) != (lx, lz) and (x + z) % 2 == 0:
                wall(x, z, 1)

    # ---- spawn-exit cover and marked concrete paths ----------------------
    for z in (47, 48, 57, 58):
        wall(sx1 + 4, z, 2, CRATE)
    # Blast wall in front of the east door: no straight sightline into a spawn.
    for z in range(sz0 + 2, sz1 - 1):
        wall(sx1 + 5, z, 3)

    def paint_path(points, width=1):
        natural = {DIRT, SAND, STONE, GRANITE, ROCK}
        for (ax, az), (bx_, bz_) in zip(points, points[1:]):
            steps = max(abs(bx_ - ax), abs(bz_ - az))
            for i in range(steps + 1):
                px = round(ax + (bx_ - ax) * i / steps)
                pz = round(az + (bz_ - az) * i / steps)
                for dx in range(-width, width + 1):
                    for dz in range(-width, width + 1):
                        x, z = px + dx, pz + dz
                        if 0 <= x < HALF and 0 <= z < Z:
                            top = surface(x, z)
                            if top >= 0 and ids[x, top, z] in natural:
                                ids[x, top, z] = CONCRETE
    paint_path([(sx1 + 1, 52), (86, 52), (HALF - 1, 52)])            # causeway road
    paint_path([(56, sz1 + 1), (62, 70), (72, 78)])                  # to the second cube
    paint_path([(56, sz0 - 1), (70, 34), (93, 25)])                  # to the front cube
    paint_path([(97, 24), (100, 19)], 0)                             # front cube -> south bridge
    paint_path([(76, 82), (98, 83)], 0)                              # second cube -> north bridge

    # ---- trees, ruins and crates ----------------------------------------
    trees = [(66, 30), (70, 66), (84, 38), (90, 70), (102, 40), (60, 88), (50, 20),
             (100, 90), (16, 38), (16, 66), (82, 12), (110, 62), (110, 42)]
    for (tx, tz) in trees:
        if not land[tx, tz] or surface(tx, tz) < 5:
            continue
        base_y = surface(tx, tz) + 1
        fill(tx, tx, base_y, base_y + 4, tz, tz, TREE)
        for dx in range(-2, 3):
            for dy in range(-1, 3):
                for dz in range(-2, 3):
                    if dx * dx + dy * dy * 2 + dz * dz <= 6 and (dx or dz or dy > 0):
                        x, y, z = tx + dx, base_y + 4 + dy, tz + dz
                        if 0 <= x < HALF and ids[x, y, z] == AIR:
                            ids[x, y, z] = LEAF
    ruins = [(80, 44, 6, 'z'), (80, 62, 5, 'z'), (68, 40, 5, 'x'), (68, 66, 5, 'x'),
             (104, 30, 4, 'z'), (104, 76, 4, 'z'), (90, 88, 5, 'x'), (90, 14, 5, 'x')]
    for (rx, rz, length, axis) in ruins:
        for i in range(length):
            x, z = (rx + i, rz) if axis == 'x' else (rx, rz + i)
            if land[x, z]:
                wall(x, z, 3 if i % 3 != 2 else 1)
    for (cx_, cz_) in ((64, 46), (64, 60), (99, 52), (46, 72), (46, 34)):
        if land[cx_, cz_]:
            wall(cx_, cz_, 1, CRATE)

    # Decorative low grass on flat dirt (grounded, passable, replaceable).
    deco = value_noise(rng, 5, 1)
    for x in range(HALF):
        for z in range(Z):
            if land[x, z]:
                top = int(np.nonzero(ids[x, :, z])[0].max())
                if ids[x, top, z] == DIRT and deco[x, z] > 0.55 and top + 1 < Y and ids[x, top + 1, z] == AIR:
                    ids[x, top + 1, z] = FLATGRASS

    # ---- mirror to team2 ------------------------------------------------
    ids[HALF:] = ids[:HALF][::-1]
    ldata[HALF:] = np.where(ldata[:HALF][::-1] == 1, 2, ldata[:HALF][::-1])

    # ---- slopes on the terrain surface (team1 half, then mirrored) ------
    tops = np.full((X, Z), -1)
    for x in range(X):
        for z in range(Z):
            nz = np.nonzero(ids[x, :, z])[0]
            if len(nz):
                tops[x, z] = nz.max()
    solid_top = tops.copy()
    for x in range(X):
        for z in range(Z):
            t = solid_top[x, z]
            if t >= 0 and ids[x, t, z] == FLATGRASS:
                solid_top[x, z] = t - 1
    for x in range(HALF):
        for z in range(Z):
            t = solid_top[x, z]
            if t < 0 or ids[x, t, z] not in SLOPED or (t + 1 < Y and ids[x, t + 1, z] != AIR):
                continue
            lower = []
            for (dx, dz) in RAMP_DOWN:
                nx, nz_ = x + dx, z + dz
                if not (0 <= nx < X and 0 <= nz_ < Z):
                    continue
                if solid_top[nx, nz_] == t - 1 and ids[nx, t, nz_] == AIR:
                    lower.append((dx, dz))
            if len(lower) == 1:
                vdata[x, t, z] = RAMP_DOWN[lower[0]]
    left = vdata[:HALF]
    remapped = np.zeros_like(left)
    for bit, to in enumerate(MIRROR_BITS):
        remapped |= ((left >> bit) & 1) << to
    vdata[HALF:] = remapped[::-1]

    units = []

    def unit(key, team, pos):
        units.append({'position': {'x': pos[0], 'y': pos[1], 'z': pos[2]},
                      'rotation': {'x': 0, 'y': 0, 'z': 0}, 'unit_key': key, 'team': team})

    for key, (ux, uy, uz), size in (('unit_base_shield_rush', BASE, 4),
                                    ('unit_shield_line_2_to_base', CUBE2, 2),
                                    ('unit_shield_line_1_to_2', CUBE1, 2)):
        unit(key, 'team1', (ux, uy, uz))
        unit(key, 'team2', (X - size - ux, uy, uz))
    for z in (19.5, 52.5, 83.5):
        y = int(solid_top[HALF, int(z)]) + 1
        unit('unit_special_drop_point_blockbuster', 'neutral', (HALF, y, z))
    for z in (38.5, 66.5):
        y = int(solid_top[HALF, int(z)]) + 1
        unit('unit_special_drop_point', 'neutral', (HALF, y, z))

    spawns = [
        {'team': 'team1', 'position': {'x': SPAWN[0], 'y': SPAWN[1], 'z': SPAWN[2]},
         'direction': 'right', 'label': 'base'},
        {'team': 'team2', 'position': {'x': X - SPAWN[0], 'y': SPAWN[1], 'z': SPAWN[2]},
         'direction': 'left', 'label': 'base'},
    ]

    cells = np.stack([ids.astype(np.uint8), np.zeros_like(ldata), vdata, ldata], axis=-1)
    assert ids.max() < 256
    blocks = cells.tobytes()   # x-major, then y, then z: matches MapBinary
    colors = bytes(X * Y * Z)
    data = {
        'version': 1,
        'schema': 4,
        'match': 'shield_rush_2',
        'color_palette': [{'r': 108, 'g': 54, 'b': 0, 'a': 255},
                          {'r': 192, 'g': 192, 'b': 192, 'a': 255},
                          {'r': 255, 'g': 255, 'b': 255, 'a': 255}],
        'spawn_points': spawns,
        'units': units,
        'cameras': [],
        'triggers': [],
        'properties': {
            'audio_ambience': 'map_ambience_island_assault',
            'render': 'DaytimeWarm',
            'plane': 'WaterPlane',
            'plane_position': PLANE,
            'kill_position': KILL,
            'barrier_1_team_1': HALF - 14.5,
            'barrier_1_team_2': HALF + 14.5,
            'barrier_2_team_1': 0.5,
            'barrier_2_team_2': 0.5,
            'min_fall_height': 5,
            'max_fall_height': 25,
        },
        'size': {'x': X, 'y': Y, 'z': Z},
        'blocks_data': base64.b64encode(zlib.compress(blocks, 9)).decode('ascii'),
        'colors_data': base64.b64encode(zlib.compress(colors, 9)).decode('ascii'),
    }
    doc = {'name': NAME, 'description': DESCRIPTION, 'default_image': True,
           'is_published': False, 'map_id': MAP_ID, 'map': data}
    return zlib.compress(json.dumps(doc, separators=(',', ':'), ensure_ascii=False).encode(), 9)


def card():
    """The new CDB map card. Terrain, units and properties come from the .bnlbin."""
    def localized(text, translations):
        return {'text': text, 'data': {lang: {'original': text, 'translation': tr}
                                       for lang, tr in translations.items()}}
    return {
        '_id': MAP_ID,
        'category': 'map',
        'scope': 'public',
        'name': localized(NAME, {lang: NAME for lang in ('ru', 'es', 'de', 'pt', 'fr')}),
        'description': localized(DESCRIPTION, {
            'ru': 'Две гавани-крепости разделены приливным проливом. Прорывайтесь по дамбе '
                  'или обходите по рифовым мостам. Два куба и база.',
            'es': 'Dos fuertes portuarios separados por un canal de marea. Avanza por la calzada '
                  'o flanquea por los puentes del arrecife.\nDos generadores y un núcleo.',
            'de': 'Zwei Hafenfestungen getrennt durch einen Gezeitenkanal. Stürmt über den Damm '
                  'oder flankiert über die Riffbrücken. Zwei Generatoren und eine Basis.',
            'pt': 'Dois fortes portuários separados por um canal de maré. Avance pela passagem '
                  'ou flanqueie pelas pontes do recife. Dois Cubos e uma Base.',
            'fr': 'Deux forts portuaires séparés par un chenal de marée. Forcez la chaussée '
                  'ou contournez par les ponts du récif. Deux cubes et une base.',
        }),
        'image': 'https://blocknload.cc/images/maps/tidebreak-v1.png',
        'large_image': 'https://blocknload.cc/images/maps/tidebreak-v1.png',
        'dynamic_weather': True,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true', help='verify the committed payload is reproducible')
    args = parser.parse_args()
    root = Path.cwd()
    assert (root / 'BNLReloadedServer').is_dir(), 'Run from the server repository'
    target = root / 'Maps' / (MAP_ID + '.bnlbin')
    card_path = root / 'catalogue' / 'map-tidebreak-20261206' / (MAP_ID + '.card.json')
    output = build()
    card_text = json.dumps(card(), indent=2, ensure_ascii=False) + '\n'
    if args.check:
        assert target.read_bytes() == output, f'{target} differs from the generator output'
        assert card_path.read_text(encoding='utf-8') == card_text, f'{card_path} differs'
    else:
        target.write_bytes(output)
        card_path.parent.mkdir(parents=True, exist_ok=True)
        card_path.write_text(card_text, encoding='utf-8', newline='\n')
    print(target, len(output), hashlib.sha256(output).hexdigest())
    print(card_path)


if __name__ == '__main__':
    main()
