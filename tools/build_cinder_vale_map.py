"""Generate Maps/map_sr2_cinder_vale.bnlbin: one Cube and a Base per team, over lava.

Run from the server repository root:  python tools/build_cinder_vale_map.py [--check]

Layout (team1 half, exact mirror across the centre column x = 131; Z lanes at 22, 60, 98):

    x   3..14   mountain with the spawn cave
    x  15..36   walled keep on a plateau at y 32: the Base (second objective)
    x  37..45   cliff and main stair; two mountain roads climb to the keep's side gates
    x  38..56   upper bailey at y 24 with a broken barbican wall and two turrets
    x  57..69   gorge (floor y 10, open lava pits) under a sloping causeway
    x  70..96   terrace at y 16: the Cube (first objective), lightly defended
    x  96..114  valley (floor y 8, open lava pits) crossed by one bridge per lane
    x 114..131  mid plateau at y 16, the same height as the Cube: three lanes, each with a
                Blockbuster pad on the centre column, separated by a rock ridge with stone
                spires (south) and a village with bell towers (north); beacon towers outside

The Cube and the Base stand 62 columns apart. Terrain is granite y 0-2, stone above it and a
dirt (or, where it is steep, bare stone) top; built floors are white brick. The lava plane and
the kill line are both at 1.0, so the granite shows two blocks above the lava; pits and sea are
open columns. The map is 263 wide because a 3x3 pad can only be centred on the mirror line when
the width is odd. Trees are cut from the stock maps in Maps/. Generation is deterministic;
tools/validate_cinder_vale_map.py checks the output independently.
"""
import argparse
import base64
import hashlib
import json
from collections import deque
from pathlib import Path
import zlib

import numpy as np

MAP_ID = 'map_sr2_cinder_vale'
CARD_DIR = 'map-cinder-vale-20261224'
NAME = 'Cinder Vale'
DESCRIPTION = ('Three bridges cross a lava valley to three Blockbuster pads. Hold the ridge '
               'or the rooftops, then storm the mountain keep. One Cube and a Base.')
X, Y, Z = 263, 72, 121
C, H = 131, 132                 # centre column, columns generated before mirroring
SEED = 20261224
PLANE = KILL = 1.0
BED = 2                         # top layer of the granite bed

AIR, DIRT, STONE, LAVA, GRASS, HIGHGRASS, BRICK, WOOD, CONCRETE, METAL, TREE, LEAF = 0, 1, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12
LAMP, CRATE, SANDBAG, ROCK, PANEL, POLE, FIELD, FLATGRASS, GRANITE, VINE, SLAB, LOCKED, WHITE = (
    13, 17, 21, 27, 33, 35, 44, 45, 46, 51, 53, 59, 66)
SLOPED = {DIRT, STONE, CONCRETE, LEAF, ROCK, GRANITE}
PLANTS = {HIGHGRASS, FLATGRASS}

# Slope vdata is a bitmask of missing corners: C000 C100 C010 C001 C110 C011 C101 C111.
RAMP = {(1, 0): 144, (-1, 0): 36, (0, 1): 160, (0, -1): 20}
HIP = {(1, 1): 240, (-1, -1): 53, (1, -1): 150, (-1, 1): 172}
CORNERS = [(0, 0, 0), (1, 0, 0), (0, 1, 0), (0, 0, 1), (1, 1, 0), (0, 1, 1), (1, 0, 1), (1, 1, 1)]

MID, FLOOR, GORGE, BAILEY, KEEP, DECK = 16, 8, 10, 24, 32, 28     # top solid y of each level
E = 31                                     # the terrace, valley and mid methods count columns from here
EC, EH = C - E, H - E                      # centre column and width in that eastern frame
VALLEY = 74                                # valley axis, eastern frame
LANES = (22, 60, 98)
BASE = (22, KEEP + 1, 59)                  # unit_base_shield_rush, 4x4x4
CUBE = (85, MID + 1, 60)                   # unit_shield_line_1_to_base, 2x2x2
SPAWN = (9.5, KEEP + 1, 60.5)


def remap(v, axes):
    """Slope vdata after mirroring the given axes ('x', 'z')."""
    out = 0
    for bit, c in enumerate(CORNERS):
        if (v >> bit) & 1:
            c = (1 - c[0] if 'x' in axes else c[0], c[1], 1 - c[2] if 'z' in axes else c[2])
            out |= 1 << CORNERS.index(c)
    return out


def noise(rng, scale, octaves=3):
    out, amp, total = np.zeros((H, Z)), 1.0, 0.0
    for o in range(octaves):
        cell = scale / 2 ** o
        grid = rng.uniform(-1, 1, (int(H / cell) + 3, int(Z / cell) + 3))
        xs, zs = np.arange(H) / cell, np.arange(Z) / cell
        i, j = xs.astype(int), zs.astype(int)
        fx, fz = xs - i, zs - j
        fx, fz = (fx * fx * (3 - 2 * fx))[:, None], (fz * fz * (3 - 2 * fz))[None]
        out += amp * ((grid[i][:, j] * (1 - fx) + grid[i + 1][:, j] * fx) * (1 - fz)
                      + (grid[i][:, j + 1] * (1 - fx) + grid[i + 1][:, j + 1] * fx) * fz)
        total += amp
        amp /= 2
    return out / total


def load_cells(name):
    m = json.loads(zlib.decompress(Path('Maps', name + '.bnlbin').read_bytes()))['map']
    size = [m['size'][a] for a in 'xyz']
    return np.frombuffer(zlib.decompress(base64.b64decode(m['blocks_data'])), np.uint8).reshape(*size, 4)


def tree_stencil(name, corner):
    """The connected trunk-and-crown component whose bounding box starts at `corner` in a stock map."""
    cells = load_cells(name)
    wood = np.isin(cells[..., 0], (TREE, LEAF))
    x0, y0, z0 = corner
    start = next(tuple(p + np.array(corner)) for p in np.argwhere(wood[x0:x0 + 10, y0:y0 + 13, z0:z0 + 8])
                 if cells[tuple(p + np.array(corner))][0] == TREE)
    seen, queue = {start}, deque([start])
    while queue:
        p = queue.popleft()
        for d in ((1, 0, 0), (-1, 0, 0), (0, 1, 0), (0, -1, 0), (0, 0, 1), (0, 0, -1)):
            n = tuple(int(p[i] + d[i]) for i in range(3))
            if n not in seen and wood[n]:
                seen.add(n)
                queue.append(n)
    trunk = min((p for p in seen if cells[p][0] == TREE), key=lambda p: (p[1], p[0], p[2]))
    return [(p[0] - trunk[0], p[1] - trunk[1], p[2] - trunk[2], int(cells[p][0]), int(cells[p][2])) for p in sorted(seen)]


class Builder:
    def __init__(self):
        self.ids = np.zeros((X, Y, Z), np.uint8)
        self.vdata = np.zeros_like(self.ids)
        self.ldata = np.zeros_like(self.ids)
        self.clearway = np.zeros((H, Z), bool)      # columns where decoration must not stand
        self.square = np.zeros((X, Z), bool)        # columns whose top stays a full cube
        self.rng = np.random.RandomState(SEED)
        self.w = H

    def frame(self, ox):
        """Count columns from `ox`: every array becomes a view that starts there."""
        for name, array in self.full.items():
            setattr(self, name, array[ox:])
        self.w = H - ox

    # ---- primitives -----------------------------------------------------
    def put(self, x, y, z, block, v=0, team=0):
        if 0 <= x < self.w and 0 <= y < Y and 0 <= z < Z:
            self.ids[x, y, z], self.vdata[x, y, z], self.ldata[x, y, z] = block, v, team

    def fill(self, xs, ys, zs, block, v=0, team=0):
        x0, x1 = max(xs[0], 0), min(xs[1], self.w - 1)
        s = np.s_[x0:x1 + 1, max(ys[0], 0):ys[1] + 1, max(zs[0], 0):zs[1] + 1]
        self.ids[s], self.vdata[s], self.ldata[s] = block, v, team

    def top(self, x, z, plants=False):
        column = self.ids[x, :, z]
        solid = np.nonzero((column != AIR) & (plants | ~np.isin(column, list(PLANTS))))[0]
        return int(solid[-1]) if len(solid) else -1

    def stack(self, x, z, height, block):
        """Stand `height` blocks on the current surface."""
        if 0 <= x < self.w and 0 <= z < Z and self.top(x, z) > PLANE:
            t = self.top(x, z)
            self.fill((x, x), (t + 1, t + height), (z, z), block)

    def keep_clear(self, xs, zs):
        self.clearway[xs[0]:xs[1] + 1, zs[0]:zs[1] + 1] = True

    # ---- terrain ----------------------------------------------------------
    def terrain(self):
        xs, zs = np.arange(H)[:, None], np.arange(Z)[None]
        e, dz = xs - E, np.abs(zs - 60)
        rough, fine = noise(self.rng, 16), noise(self.rng, 6, 2)
        across = np.abs(e - VALLEY)
        valley = np.clip(FLOOR + across - 1, FLOOR, MID)
        lane = np.min([np.abs(zs - c) for c in LANES], axis=0)

        # Coast: an irregular outline, with sea inlets at the ends of the valley and of the gorge.
        margin = 7 + 2.6 * rough + 1.6 * fine
        margin = margin + 7 * np.exp(-(across / 5.0) ** 2) + 6 * np.exp(-((xs - 64) / 3.6) ** 2)
        margin = margin + 9 * np.clip((13 - xs) / 13, 0, 1) ** 2
        edge = np.minimum(zs, Z - 1 - zs)
        land = (edge >= margin) & (xs >= np.clip(2.2 + 2.2 * rough + 1.4 * fine, 1, 4))

        h = np.where(e >= 60, valley, MID)
        # Rolling ground outside the lanes and the Cube terrace core.
        bumps = np.round(2.4 * rough + 0.8 * fine + 0.6).clip(0, 4)
        h = np.where((lane > 8) & (across > 9), h + bumps, h).astype(int)
        # Rocky rims outside the two flank lanes.
        rim = np.clip(np.round(1.3 * (dz - 47) + 2 * fine), 0, 7)
        h = np.where((dz > 47) & (across > 9) & (xs > 58), MID + rim, h)

        # Lookout hills on the terrace, between the lanes.
        for cz in (41, 79):
            d = np.maximum(np.hypot(e - 56, (zs - cz) * 1.05) - 2.6, 0)
            h = np.where(np.abs(zs - cz) < 12, np.maximum(h, np.round(25 - 0.97 * d)), h)
        # South separator: one long ridge that climbs from the valley lip to the vantage deck.
        off = np.abs(zs - 41) + 0.9 * fine
        spine = np.minimum(MID + e - 83, DECK)
        ridge = np.where(off <= 4.5, spine, np.where(off <= 6.5, spine - 3, np.where(off <= 7.6, spine - 6, 0)))
        h = np.where((e >= 84) & (e <= 95), np.maximum(h, ridge), h)
        # The pass between the two ridge halves, and the village street, stay level.
        for cz in (41, 79):
            h = np.where((e >= 96) & (np.abs(zs - cz) <= 9), MID, h)
        h = np.where((e >= 84) & (np.abs(zs - 79) <= 9), MID, h)
        # Lanes and the Cube terrace core are level.
        h = np.where((lane <= 7) & (xs >= 58) & (across > 9), MID, h)
        # Each flank lane crosses a low crest between the mountain road and the terrace.
        crest = MID + np.round(4 * np.exp(-((xs - 68) / 4.2) ** 2))
        h = np.where((dz >= 29) & (dz <= 47) & (xs >= 58) & (xs <= 78), np.maximum(h, crest), h)

        # Gorge between the bailey and the terrace: sheer on the west, walkable on the east and at its ends.
        gorge = GORGE + np.maximum(np.maximum(xs - 63, dz - 20), 0)
        gorge = np.where((xs <= 58) & (dz > 8), gorge + np.round(3 + 4 * fine), gorge)
        h = np.where((xs >= 57) & (xs <= 69) & (dz <= 27), np.clip(gorge, GORGE, MID), h)

        # Keep plateau, upper bailey, cliff and mountains.
        h = np.where(xs <= 37, KEEP, h)
        h = np.where((xs > 37) & (xs <= 56), np.where(dz <= 25, BAILEY, MID), h)
        peak = 46 - 0.95 * np.hypot((xs - 16) * 0.6, (dz - 42) * 0.95) + 1.8 * fine
        crag = 35 - 1.25 * np.hypot((xs - 51) * 0.8, dz - 46) + 1.8 * fine
        west = 44 - 1.5 * np.maximum(xs - 13, 0) - 0.02 * (dz - 8) ** 2 + 1.5 * fine
        west = np.where(xs <= 14, west, 0)

        # Weathered strata: three-block stone faces with a ledge on each.
        def strata(v):
            return np.floor((v + 1.6 * rough) / 3) * 3 + 1 + (fine > 0.35)
        mountain = np.maximum(strata(peak), strata(crag))
        h = np.where((xs <= 58) & (dz > 25), np.maximum(np.where(xs <= 37, 22, MID), mountain), h)
        h = np.where((xs <= 14) & (dz <= 25), np.maximum(KEEP, strata(west)), h)
        # Mountain roads: 1 step per 2 blocks from the flank lanes (x 58) to the keep's side gates (x 26).
        road = np.clip(np.round(KEEP - (xs - 26) / 2.0), MID, KEEP)
        h = np.where((np.abs(dz - 34) <= 3) & (xs >= 21) & (xs <= 60), np.where(xs < 26, KEEP, road), h)
        h = np.where((dz >= 25) & (dz <= 34) & (xs >= 21) & (xs <= 27), KEEP, h)
        # Shoulder between each road and the keep wall or the bailey, with a level link into the bailey.
        h = np.where((dz >= 26) & (dz <= 30) & (xs > 27) & (xs <= 58), np.clip(road + 1, MID, KEEP), h)
        h = np.where((dz >= 22) & (dz <= 31) & (xs >= 40) & (xs <= 44), BAILEY, h)
        # Uneven valley flanks and floor away from the bridges and the lane paths.
        h = np.where((across <= 9) & (lane > 8), np.clip(h + np.round(1.6 * fine), FLOOR - 1, MID + 1), h)
        # The rim crumbles towards the lava, and talus piles up at the foot of the cliffs.
        inner = np.pad(land, 1, constant_values=False)
        inner[-1] = inner[-2]
        around = [inner[2:, 1:-1], inner[:-2, 1:-1], inner[1:-1, 2:], inner[1:-1, :-2]]
        rim_cell = land & ~np.all(around, axis=0)
        h = np.where(rim_cell & (fine > -0.15) & (h > 12), h - 2 - np.round(5 * np.maximum(fine, 0)), h)
        talus = np.any(around, axis=0) & ~land & (rough + fine > -0.45)
        h = np.where(talus, 4 + np.round(5 * np.abs(fine) + 2 * rough), h)
        land = land | talus
        h = np.maximum(h, BED + 1)

        # Open lava pits on the valley and gorge floors, between the crossings.
        pools = np.zeros((H, Z), bool)
        for px, pz, rx, rz in ((VALLEY + E, 41, 4.3, 7), (VALLEY + E, 79, 4.3, 7), (60.5, 46, 2.3, 4.2), (60.5, 74, 2.3, 4.2)):
            pools |= ((xs - px) / rx) ** 2 + ((zs - pz) / rz) ** 2 + 0.25 * fine < 1
        pools &= land
        land = land & ~pools
        h = np.where(land, h, -1).astype(int)

        # Bare rock where the ground breaks away, dirt where it lies flat.
        low = np.pad(h, 1, mode='edge')
        drop = h - np.min([low[2:, 1:-1], low[:-2, 1:-1], low[1:-1, 2:], low[1:-1, :-2]], axis=0)
        bare = ((drop >= 3) & (fine > -0.35)) | ((h >= KEEP + 5) & (rough > 0.1))
        bare |= (h > FLOOR + 1) & (h < MID) & (xs >= 57) & (fine > -0.4)          # rock banks, earth floors
        for x, z in np.argwhere(land):
            t = h[x, z]
            self.ids[x, :BED + 1, z] = GRANITE
            self.ids[x, BED + 1:t, z] = STONE
            self.ids[x, t, z] = STONE if bare[x, z] else DIRT
        self.land, self.pools, self.fine = land, pools, fine
        for c in LANES:
            self.keep_clear((58, C), (c - 6, c + 6))
        for s in (-1, 1):
            a, b = sorted((60 + 30 * s, 60 + 38 * s))
            self.keep_clear((20, 60), (a, b))
        self.full = {n: getattr(self, n) for n in ('ids', 'vdata', 'ldata', 'clearway', 'square', 'land', 'pools', 'fine')}

    def sea_pillars(self):
        """Free-standing stone pillars in the lava, like the stock lava maps."""
        for px, pz, r, t, tree in ((64, 5, 3.6, 27, 'round'), (64, 115, 3.6, 27, 'round'),
                                   (105, 5, 3.0, 23, None), (105, 115, 3.0, 23, None),
                                   (85, 2, 2.0, 14, None), (84, 118, 2.0, 14, None),
                                   (74, 2, 1.8, 20, None), (75, 118, 1.8, 20, None),
                                   (114, 2, 2.2, 17, 'pine'), (114, 118, 2.2, 17, 'pine')):
            for x in range(px - 6, px + 7):
                for z in range(max(0, pz - 6), min(Z, pz + 7)):
                    d = np.hypot(x - px, z - pz) + 0.5 * self.fine[x, z]
                    # Waisted column: wide foot, narrow middle, overhanging cap.
                    if self.land[x, z] and d > r + 1.5:
                        continue
                    for y in range(0, t + 1):
                        wide = r + (1.2 if y < 7 else 0.6 if y >= t - 2 else -0.5 if t - 9 < y < t - 4 else 0)
                        if d <= wide and self.ids[x, y, z] == AIR:
                            self.ids[x, y, z] = GRANITE if y <= BED else DIRT if y == t else STONE
            if tree:
                self.tree(px, pz, tree, force=True)

    # ---- slopes -------------------------------------------------------------
    def slopes(self):
        """Ramp every one-step edge of natural ground and built ramps, as the stock maps do."""
        t = np.full((X, Z), -1)
        for x in range(X):
            for z in range(Z):
                t[x, z] = self.top(x, z)
        for x in range(H):
            for z in range(Z):
                y = t[x, z]
                if y < 0 or self.ids[x, y, z] not in (DIRT, STONE, CONCRETE) or self.vdata[x, y, z] or self.square[x, z]:
                    continue
                if y + 1 < Y and self.ids[x, y + 1, z] != AIR and self.ids[x, y + 1, z] not in PLANTS:
                    continue
                low = [d for d in RAMP if 0 <= x + d[0] < X and 0 <= z + d[1] < Z and t[x + d[0], z + d[1]] == y - 1]
                if any(0 <= x + d[0] < X and 0 <= z + d[1] < Z and t[x + d[0], z + d[1]] < y - 1 for d in RAMP):
                    continue
                shape = 0
                if len(low) == 1:
                    shape = RAMP[low[0]]
                elif len(low) == 2 and low[0][0] != -low[1][0]:
                    shape = HIP.get((low[0][0] + low[1][0], low[0][1] + low[1][1]), 0)
                if shape:
                    self.vdata[x, y, z] = shape
                    if y + 1 < Y and self.ids[x, y + 1, z] in PLANTS:
                        self.ids[x, y + 1, z] = AIR

    # ---- props ----------------------------------------------------------------
    def tree(self, x, z, kind, force=False):
        if not force and (self.clearway[x, z] or not self.land[x, z] or self.pools[x, z]):
            return
        options = self.trees[kind]
        cells = options[self.rng.randint(len(options))]
        axes = ''.join(a for a in 'xz' if self.rng.randint(2))
        y0 = self.top(x, z) + 1
        for dx, dy, dz, block, v in cells:
            px = x + (-dx if 'x' in axes else dx)
            pz = z + (-dz if 'z' in axes else dz)
            if 0 <= px < self.w and 0 <= pz < Z and y0 + dy < Y and self.ids[px, y0 + dy, pz] in (AIR, FLATGRASS, HIGHGRASS):
                self.put(px, y0 + dy, pz, block, remap(v, axes) if block == LEAF else 0)
        # A trunk on uneven ground still reaches the soil.
        self.square[x, z] = True

    def vines(self, x, z, dx, dz, y_top, length):
        """Hang a vine strip in the air column (x+dx, z+dz) against the wall at (x, z)."""
        vx, vz = x + dx, z + dz
        if not (0 <= vx < self.w and 0 <= vz < Z) or self.clearway[vx, vz]:
            return
        for y in range(y_top, y_top - length, -1):
            if self.ids[x, y, z] in (AIR, METAL, LOCKED) or self.ids[vx, y, vz] != AIR or y <= self.top_below(vx, y, vz) + 2:
                break
            self.put(vx, y, vz, VINE)

    def top_below(self, x, y, z):
        solid = np.nonzero(self.ids[x, :y, z])[0]
        return int(solid[-1]) if len(solid) else -1

    def crates(self, x, z, pattern, block=CRATE):
        """A crate cluster: pattern rows of heights, x across, z down."""
        for j, row in enumerate(pattern):
            for i, n in enumerate(row):
                if int(n):
                    self.stack(x + i, z + j, int(n), block)

    def lamp_post(self, x, z, height=3):
        t = self.top(x, z)
        self.put(x, t + 1, z, POLE, 1 << 5)
        for y in range(t + 2, t + height):
            self.put(x, y, z, POLE, 4 << 5)
        self.put(x, t + height, z, POLE, 2 << 5)

    def pave(self, xs, zs, y, worn):
        """White brick on every column whose top is at y, leaving earth where the ground noise exceeds `worn`."""
        for x in xs:
            for z in zs:
                if self.top(x, z) == y and self.ids[x, y, z] in (DIRT, STONE) and self.fine[x, z] <= worn:
                    self.put(x, y, z, WHITE)

    def spiral_tower(self, x0, z0, floor, deck, door, body, trim):
        """A 5x5 tower: a two-wide door, a spiral stair round a core and an open fighting deck."""
        cx, cz = x0 + 2, z0 + 2
        ring = [(-1, -1), (0, -1), (1, -1), (1, 0), (1, 1), (0, 1), (-1, 1), (-1, 0)]
        self.fill((x0, x0 + 4), (floor + 1, deck - 1), (z0, z0 + 4), body)
        self.fill((cx - 1, cx + 1), (floor + 1, deck - 1), (cz - 1, cz + 1), AIR)
        self.fill((x0, x0 + 4), (deck, deck), (z0, z0 + 4), WHITE)
        for x in (x0, x0 + 4):
            for z in (z0, z0 + 4):
                self.fill((x, x), (floor + 1, deck + 1), (z, z), trim)
        self.fill((cx, cx), (floor + 1, deck), (cz, cz), trim)
        side = {'west': 7, 'south': 1, 'east': 3, 'north': 5}[door]     # south is towards z 0
        out = ring[side]
        for dx, dz in (ring[side], ring[side - 1]):                     # door cells: the middle of the wall and one beside it
            self.fill((cx + dx + out[0],) * 2, (floor + 1, floor + 3), (cz + dz + out[1],) * 2, AIR)
        for i in range(deck - floor):
            dx, dz = ring[(side + 1 + i) % 8]
            y = floor + 1 + i
            self.put(cx + dx, y, cz + dz, WHITE if y == deck else WOOD)
            if deck - 3 <= y < deck:
                self.fill((cx + dx,) * 2, (y + 1, deck), (cz + dz,) * 2, AIR)
        for y in range(floor + 5, deck - 2, 4):                         # slit windows up the stair
            for dx, dz in ((2, 0), (-2, 0), (0, 2), (0, -2)):
                self.fill((cx + dx,) * 2, (y, y + 1), (cz + dz,) * 2, AIR)
        for x in range(x0, x0 + 5):
            for z in range(z0, z0 + 5):
                if (x in (x0, x0 + 4) or z in (z0, z0 + 4)) and (x - x0 + z - z0) % 2 == 0:
                    self.put(x, deck + 1, z, trim)
        self.square[x0:x0 + 5, z0:z0 + 5] = True

    def crenels(self, cells, y, block, every=2, height=1):
        for i, (x, z) in enumerate(cells):
            if i % (every + 1) != every:
                self.fill((x, x), (y, y + height - 1), (z, z), block)

    # ---- the keep: Base, spawn cave, walls ------------------------------------
    def keep(self):
        # Courtyard: worn white brick with a few patches of bare earth; the Base plinth is concrete.
        g = KEEP
        self.pave(range(15, 37), range(36, 85), g, 0.42)
        self.square[4:38, 34:87] = True
        bx, by, bz = BASE
        self.fill((bx - 3, bx + 6), (g, g), (bz - 3, bz + 6), CONCRETE)
        self.fill((bx - 1, bx + 4), (g - 1, g), (bz - 1, bz + 4), METAL)
        # Pavilion over the Base: four stone pillars, a stepped roof with a lit crown.
        for px in (bx - 4, bx + 6):
            for pz in (bz - 4, bz + 6):
                self.fill((px, px + 1), (g, g + 9), (pz, pz + 1), STONE)
                self.fill((px, px + 1), (g + 1, g + 1), (pz, pz + 1), GRANITE)
                self.fill((px, px + 1), (g + 8, g + 8), (pz, pz + 1), GRANITE)
        self.fill((bx - 5, bx + 8), (g + 10, g + 10), (bz - 5, bz + 8), CONCRETE)
        self.fill((bx - 4, bx + 7), (g + 11, g + 11), (bz - 4, bz + 7), SLAB)
        self.fill((bx - 1, bx + 4), (g + 10, g + 11), (bz - 1, bz + 4), AIR)     # open crown
        for x in range(bx - 5, bx + 9):
            for z in range(bz - 5, bz + 9):
                dx = -1 if x == bx - 5 else 1 if x == bx + 8 else 0
                dz = -1 if z == bz - 5 else 1 if z == bz + 8 else 0
                if dx or dz:
                    self.vdata[x, g + 10, z] = HIP[(dx, dz)] if dx and dz else RAMP[(dx, dz)]
        for px in (bx - 4, bx + 7):
            for pz in (bz - 4, bz + 7):
                self.fill((px, px), (g + 12, g + 12), (pz, pz), ROCK)
                self.put(px, g + 13, pz, LAMP, 1)
        # Blast wall between the gate and the Base; the way in is around its ends.
        wx = bx + 8
        self.fill((wx, wx), (g + 1, g + 4), (bz - 5, bz + 8), ROCK)
        self.crenels([(wx, z) for z in range(bz - 5, bz + 9)], g + 5, ROCK)
        self.fill((wx, wx), (g + 2, g + 2), (bz, bz + 3), PANEL, team=1)
        # Low crenellated breastworks either side of the pavilion.
        for z in (bz - 9, bz + 12):
            self.fill((bx - 2, bx + 5), (g + 1, g + 1), (z, z), ROCK)
            self.crenels([(x, z) for x in range(bx - 2, bx + 6)], g + 2, ROCK)
        self.keep_clear((14, 37), (38, 84))
        self.curtain_wall()
        self.spawn_room()
        self.courtyard()

    def curtain_wall(self):
        g = KEEP
        # Front wall: rock face on the cliff, stone body, concrete walkway, crenels outward.
        self.fill((34, 37), (g + 1, g + 5), (38, 82), STONE)
        self.fill((34, 37), (g + 5, g + 5), (38, 82), CONCRETE)
        for z in range(38, 83):
            self.fill((37, 37), (BED + 1, g), (z, z), STONE)
            if self.top(38, z) < g:
                foot = self.top(38, z)
                if z % 6 in (0, 1):                                  # buttresses
                    self.fill((38, 38), (foot + 1, g + 2), (z, z), ROCK)
                    self.fill((38, 38), (g + 2, g + 2), (z, z), CONCRETE, RAMP[(1, 0)])
            self.fill((37, 37), (g + 6, g + 6), (z, z), ROCK)
            if z % 3 != 2:
                self.put(37, g + 7, z, ROCK)
        self.fill((37, 37), (g + 4, g + 4), (38, 82), CONCRETE)
        # Glowing arrow slits, native style.
        for z in (44, 47, 50, 70, 73, 76):
            self.fill((37, 37), (g + 2, g + 3), (z, z), PANEL, team=1)
        # Gatehouse: 7 wide, 5 high, open to the central stair.
        self.fill((34, 38), (g + 1, g + 9), (54, 66), STONE)
        self.fill((34, 38), (g + 1, g + 5), (57, 63), AIR)
        for z in (57, 63):                                            # corbelled arch
            self.fill((34, 38), (g + 5, g + 5), (z, z), ROCK)
        self.fill((31, 38), (g, g), (57, 63), WHITE)
        self.fill((33, 39), (g + 9, g + 9), (53, 67), CONCRETE)
        self.fill((35, 37), (g + 6, g + 8), (56, 64), AIR)            # chamber over the gate
        self.fill((34, 38), (g + 6, g + 6), (57, 63), WOOD)
        self.fill((35, 37), (g + 6, g + 6), (57, 63), AIR)
        self.fill((35, 37), (g + 6, g + 8), (54, 55), AIR)            # wall walk passes through
        self.fill((35, 37), (g + 6, g + 8), (65, 66), AIR)
        self.fill((38, 38), (g + 6, g + 8), (54, 66), STONE)
        for z in (57, 60, 63):
            self.fill((38, 38), (g + 7, g + 7), (z - 1, z), AIR)      # firing windows
        ring = [(x, 53) for x in range(33, 40)] + [(39, z) for z in range(53, 68)] + [(x, 67) for x in range(39, 32, -1)]
        self.crenels(ring, g + 10, ROCK)
        for z in (55, 65):
            self.fill((39, 39), (g + 3, g + 4), (z, z), PANEL, team=1)
            self.put(39, g + 5, z, ROCK)
            self.put(39, g + 2, z, ROCK)
        # Corner towers with timber fighting tops.
        for z0 in (36, 78):
            self.fill((31, 38), (g + 1, g + 11), (z0, z0 + 6), STONE)
            for y in range(4, g + 1):
                for x in (37, 38):
                    self.fill((x, x), (y, y), (z0, z0 + 6), STONE)
            self.fill((32, 37), (g + 6, g + 10), (z0 + 1, z0 + 5), AIR)
            for cx in (31, 38):
                for cz in (z0, z0 + 6):
                    self.fill((cx, cx), (g + 1, g + 11), (cz, cz), ROCK)
            self.fill((30, 39), (g + 12, g + 12), (z0 - 1, z0 + 7), WOOD)
            rim = [(x, z) for x in range(30, 40) for z in range(z0 - 1, z0 + 8) if x in (30, 39) or z in (z0 - 1, z0 + 7)]
            for x, z in rim:
                corner = x in (30, 39) and z in (z0 - 1, z0 + 7)
                self.fill((x, x), (g + 13, g + (15 if corner else 13 + (x + z) % 2)), (z, z), TREE if corner else WOOD)
            for z in (z0 + 2, z0 + 4):                                # windows over the terrace
                self.fill((38, 38), (g + 7, g + 8), (z, z), AIR)
            self.fill((38, 38), (g + 7, g + 8), (z0 + 3, z0 + 3), PANEL, team=1)
            inner = z0 + 6 if z0 < 60 else z0
            self.fill((34, 36), (g + 6, g + 8), (inner, inner), AIR)  # wall walk enters the tower
        # Stairs from the courtyard to the wall walk, one per side.
        for s in (-1, 1):
            for i in range(5):
                z = 60 + s * (10 + i)
                self.fill((32, 33), (g + 1, g + 1 + i), (z, z), CONCRETE)
                self.fill((32, 33), (g + 1 + i, g + 1 + i), (z, z), CONCRETE, RAMP[(0, -s)])
            z = 60 + s * 15
            self.fill((32, 33), (g + 1, g + 5), (min(z, z + s), max(z, z + s)), CONCRETE)
        # Side walls with an arched gate where each mountain road arrives.
        for s in (-1, 1):
            a, b = sorted((60 + 25 * s, 60 + 26 * s))
            self.fill((15, 30), (g + 1, g + 5), (a, b), STONE)
            self.fill((15, 30), (g + 5, g + 5), (a, b), CONCRETE)
            outer = 60 + 26 * s
            self.crenels([(x, outer) for x in range(15, 31)], g + 6, ROCK)
            self.fill((21, 27), (g + 1, g + 6), (a, b), STONE)
            self.fill((21, 27), (g + 6, g + 6), (a, b), CONCRETE)
            self.fill((22, 26), (g + 1, g + 4), (a, b), AIR)
            for x in (22, 26):
                self.fill((x, x), (g + 4, g + 4), (a, b), ROCK)
            self.fill((22, 26), (g, g), (a, b), WHITE)
            self.keep_clear((20, 28), (min(60 + 22 * s, 60 + 36 * s), max(60 + 22 * s, 60 + 36 * s)))

    def spawn_room(self):
        """A sealed metal room inside the mountain; three team-only exits."""
        g = KEEP
        x0, x1, z0, z1 = 5, 14, 56, 65
        for x in range(3, 16):                                         # rock over and around the shell
            for z in range(z0 - 6, z1 + 7):
                if x <= 14 and self.top(x, z) < g + 8:
                    self.fill((x, x), (g + 1, g + 8), (z, z), STONE)
                    self.put(x, g + 9, z, DIRT)
        self.fill((x0, x1), (g, g + 6), (z0, z1), METAL)
        self.fill((x0 + 1, x1 - 1), (g + 1, g + 4), (z0 + 1, z1 - 1), LOCKED)
        self.fill((x1, x1), (g + 1, g + 3), (z0 + 3, z1 - 3), FIELD, team=1)
        self.fill((x0 + 4, x0 + 6), (g + 1, g + 3), (z0, z0), FIELD, team=1)
        self.fill((x0 + 4, x0 + 6), (g + 1, g + 3), (z1, z1), FIELD, team=1)
        # Side tunnels: out of the north and south doors, then east into the courtyard.
        for a, b, turn in ((z0 - 4, z0 - 1, z0 - 4), (z1 + 1, z1 + 4, z1 + 2)):
            self.fill((x0 + 3, x0 + 7), (g + 1, g + 4), (a, b), AIR)
            self.fill((x0 + 3, 16), (g + 1, g + 4), (turn, turn + 2), AIR)
            self.fill((x0 + 3, 14), (g, g), (turn, turn + 2), WHITE)
            self.put(x0 + 3, g + 4, turn + 1, LAMP, 3)
        # Cave mouths framed in masonry.
        for z, w in ((60, 3), (z0 - 3, 2), (z1 + 3, 2)):
            for side in (-w - 1, w + (0 if w == 2 else 2)):
                self.fill((15, 15), (g + 1, g + 5), (z + side, z + side), ROCK)
            self.fill((15, 15), (g + 5, g + 6), (z - w - 1, z + w + (0 if w == 2 else 2)), ROCK)
        self.fill((15, 15), (g + 1, g + 4), (z0 - 2, z0 + 1), ROCK)
        self.fill((15, 15), (g + 1, g + 4), (z1 - 1, z1 + 1), ROCK)

    def courtyard(self):
        g = KEEP
        # Barracks (brick, south) and timber store (north): cover and roof positions inside the walls.
        for z0, body, trim, roof in ((42, BRICK, ROCK, SLAB), (73, WOOD, TREE, WOOD)):
            x0, x1, z1 = 18, 25, z0 + 5
            self.fill((x0, x1), (g + 1, g + 4), (z0, z1), body)
            self.fill((x0 + 1, x1 - 1), (g + 1, g + 4), (z0 + 1, z1 - 1), AIR)
            for cx in (x0, x1):
                for cz in (z0, z1):
                    self.fill((cx, cx), (g + 1, g + 5), (cz, cz), trim)
            self.fill((x0, x1), (g + 5, g + 5), (z0, z1), roof)
            self.crenels([(x, z) for x in range(x0, x1 + 1) for z in (z0, z1)], g + 6, trim, 3)
            self.fill((x1, x1), (g + 1, g + 3), (z0 + 2, z0 + 3), AIR)
            self.fill((x0, x0), (g + 1, g + 3), (z0 + 2, z0 + 3), AIR)
            face = z1 if z0 < 60 else z0
            self.fill((x0 + 2, x0 + 2), (g + 2, g + 3), (face, face), PANEL, team=1)
            self.fill((x0 + 5, x0 + 5), (g + 2, g + 3), (face, face), PANEL, team=1)
        self.crates(28, 43, ('12', '21'))
        self.crates(28, 76, ('21', '13'))
        self.crates(16, 50, ('2', '1'))
        self.crates(16, 70, ('1', '2'))
        for x, z in ((30, 51), (30, 70)):
            self.lamp_post(x, z, 4)

    def approaches(self):
        """The main stair, the upper bailey, the causeway over the gorge, and dressing on the mountain roads."""
        for x in range(37, 46):
            y = KEEP + 37 - x
            self.fill((x, x), (BED + 1, y), (56, 64), STONE)
            self.fill((x, x), (y, y), (56, 64), CONCRETE, RAMP[(1, 0)] if x > 38 else 0)
            self.fill((x, x), (y + 1, KEEP + 5 if x <= 38 else Y - 1), (56, 64), AIR)
            for z in (55, 65):                                         # stepped side walls
                self.fill((x, x), (BED + 1, y), (z, z), STONE)
                self.put(x, y + 1, z, ROCK)
        self.square[37:47, 55:66] = True
        for z in (54, 66):
            self.fill((45, 46), (BAILEY + 1, BAILEY + 3), (z, z), ROCK)
            self.put(45, BAILEY + 4, z, LAMP, 1)
        self.keep_clear((37, 57), (54, 66))
        self.bailey()
        self.causeway()
        for s in (-1, 1):
            z = 60 + 38 * s
            for x in range(24, 58, 5):                                 # broken parapet on the outer edge
                if self.top(x, z) <= KEEP + 1:
                    self.stack(x, z, 1 + x % 2, ROCK)
                    self.stack(x + 1, z, 1, ROCK)
            # Boulders for cover on the crest of each flank lane.
            for x, d, n in ((66, 42, 2), (67, 42, 1), (66, 41, 1), (70, 34, 2), (70, 33, 1), (71, 34, 1)):
                self.stack(x, 60 + d * s, n, STONE)

    def bailey(self):
        """Upper bailey: the last line before the main stair. Broken wall, two turrets, a paved way."""
        g = BAILEY
        self.pave(range(46, 57), range(54, 67), g, 0.25)
        self.square[46:57, 54:67] = True
        for z in range(37, 84):                                        # barbican wall on the gorge edge
            n = (3, 4, 3, 1, 0, 2, 3, 4, 4, 2, 1)[(z * 3) % 11]
            if 54 <= z <= 66 or n == 0:
                continue
            self.fill((56, 56), (g + 1, g + n), (z, z), STONE if n < 4 else ROCK)
        for z in (54, 66):                                             # gate posts
            self.fill((55, 56), (g + 1, g + 5), (z, z), ROCK)
            self.put(56, g + 6, z, LAMP, 1)
        for z0, s in ((46, -1), (70, 1)):                              # turrets, climbed from the keep side
            self.fill((52, 56), (g + 1, g + 5), (z0, z0 + 4), STONE)
            self.fill((52, 56), (g + 5, g + 5), (z0, z0 + 4), WHITE)
            for x in (52, 56):
                for z in (z0, z0 + 4):
                    self.fill((x, x), (g + 1, g + 7), (z, z), ROCK)
            self.crenels([(56, z) for z in range(z0, z0 + 5)] + [(x, z0 if s < 0 else z0 + 4) for x in (55, 54, 53)], g + 6, ROCK, 1)
            for i in range(5):
                self.fill((47 + i, 47 + i), (g + 1, g + 1 + i), (z0 + 1, z0 + 3), STONE)
                self.fill((47 + i, 47 + i), (g + 1 + i, g + 1 + i), (z0 + 1, z0 + 3), CONCRETE, RAMP[(-1, 0)])
            self.square[46:57, z0:z0 + 5] = True
        self.crates(49, 53, ('12',))
        self.crates(49, 67, ('21',))
        self.crates(42, 40, ('21', '1'))
        self.crates(42, 79, ('12', '1'))

    def causeway(self):
        """A masonry ramp from the bailey (y 24) to the terrace (y 16), with a passage under it."""
        for x in range(57, 71):
            y = max(BAILEY + 56 - x, MID)
            for z in range(55, 66):
                floor = self.top(x, z)
                self.fill((x, x), (y + 1, Y - 1), (z, z), AIR)
                start = y - 2 if 60 <= x <= 64 else min(floor + 1, y)
                self.fill((x, x), (start, y), (z, z), STONE)
                if z in (55, 65):
                    self.put(x, y, z, ROCK)
                    if x % 4 != 1:
                        self.put(x, y + 1, z, ROCK)
                elif y > MID:
                    self.put(x, y, z, CONCRETE, RAMP[(1, 0)])
                else:
                    self.put(x, y, z, WHITE)
                self.square[x, z] = True
        for z in (55, 65):
            self.fill((70, 70), (MID + 1, MID + 2), (z, z), ROCK)
            self.put(70, MID + 3, z, LAMP, 1)
        # Free-standing pillars in the gorge.
        for px, pz, t in ((64, 42, 24), (61, 38, 20), (64, 78, 23), (61, 82, 21)):
            for x in range(px - 1, px + 2):
                for z in range(pz - 1, pz + 2):
                    if self.land[x, z]:
                        self.fill((x, x), (self.top(x, z), t - abs(x - px) - 2 * abs(z - pz)), (z, z), STONE)
                        self.square[x, z] = True

    # ---- terrace: the first objective -------------------------------------------
    def terrace(self):
        cx, cy, cz = CUBE[0] - E, CUBE[1], CUBE[2]
        # Worn white-brick plaza; earth shows through towards its edge.
        for x in range(42, 64):
            for z in range(49, 73):
                if np.hypot((x - cx - 1) / 10, (z - cz - 1) / 11) + 0.45 * self.fine[x, z] < 1:
                    self.pave((x,), (z,), MID, 9)
                    self.square[x, z] = True
        self.fill((cx - 2, cx + 3), (MID, MID), (cz - 2, cz + 3), CONCRETE)
        self.fill((cx - 1, cx + 2), (MID - 1, MID), (cz - 1, cz + 2), METAL)
        self.square[cx - 3:cx + 5, cz - 3:cz + 5] = True
        # Minimal defence: two corner stubs and one broken wall on the enemy side.
        for z in (cz - 3, cz + 4):
            self.stack(cx + 4, z, 3, ROCK)
            self.stack(cx - 3, z, 2, ROCK)
        for z, n in zip(range(57, 65), (1, 3, 2, 1, 1, 2, 3, 1)):
            self.stack(61, z, n, STONE if z % 3 else ROCK)
        self.crates(50, 53, ('21',))
        self.crates(50, 68, ('12',))
        # Lookout hills: a broken stone tower (south) and a timber watch post (north).
        t = self.top(56, 41)
        for x in range(54, 59):
            for z in range(39, 44):
                edge = x in (54, 58) or z in (39, 43)
                if edge and not (x == 54 and z in (40, 41, 42)):
                    self.stack(x, z, 1 + (x * 5 + z * 3) % 3 if x != 58 else 1, ROCK)
        t = self.top(56, 79)
        for x in (54, 58):
            for z in (77, 81):
                self.fill((x, x), (self.top(x, z) + 1, t + 5), (z, z), TREE)
        self.fill((53, 59), (t + 6, t + 6), (76, 82), WOOD)
        self.fill((54, 58), (t + 7, t + 7), (77, 81), WOOD)
        for z in (78, 79, 80):
            self.stack(58, z, 1, WOOD)

    # ---- valley -----------------------------------------------------------------
    def bridges(self):
        """One bridge per lane: same deck height, width and length, three different builds."""
        x0, x1 = 64, 84
        for lane, c in enumerate(LANES):
            deck = (SLAB, WHITE, WOOD)[lane]
            for x in range(x0, x1 + 1):
                for z in range(c - 3, c + 4):
                    self.put(x, MID, z, deck)
                    self.fill((x, x), (MID + 1, MID + 6), (z, z), AIR)
                    self.square[x, z] = True
                for z in (c - 4, c + 4):
                    self.put(x, MID, z, (ROCK, ROCK, TREE)[lane])
                    self.square[x, z] = True
                    self.fill((x, x), (MID + 1, MID + 6), (z, z), AIR)
            for z in (c - 4, c + 4):
                for x in range(x0, x1 + 1):
                    gap = (x * 7 + z) % 11 in (0, 1, 2) if lane == 0 else False
                    if lane == 0 and not gap:                          # south: ruined parapet
                        self.put(x, MID + 1, z, ROCK)
                    if lane == 1 and x % 4 != 2:                       # centre: solid stone parapet
                        self.put(x, MID + 1, z, ROCK)
                    if lane == 2 and x % 4 == 0:                       # north: log posts and rails
                        self.put(x, MID + 1, z, TREE)
                    elif lane == 2:
                        self.put(x, MID + 1, z, WOOD) if x % 4 != 2 else None
                for x in (x0, x1):
                    self.fill((x, x), (MID + 1, MID + 2), (z, z), (ROCK, ROCK, TREE)[lane])
                    self.put(x, MID + 3, z, LAMP, 1)
            if lane == 2:                                              # log trestles
                for x in (70, 78):
                    for z in (c - 3, c + 3):
                        self.fill((x, x), (self.top_below(x, MID, z) + 1, MID - 1), (z, z), TREE)
                    self.fill((x, x), (MID - 1, MID - 1), (c - 3, c + 3), TREE)
            else:                                                      # masonry arches
                for x in range(66, 83):
                    d = abs(x - VALLEY)
                    under = MID - 1 - max(0, d - 4) if lane == 1 else MID - 1 - max(0, d - 6) * 2
                    for z in range(c - 3, c + 4):
                        floor = self.top_below(x, MID, z)
                        for y in range(max(floor + 1, under), MID):
                            self.put(x, y, z, STONE if (x + z) % 5 else ROCK)
        # Boulders along the valley floor for cover on the low route.
        for x, z, n in ((72, 30, 2), (77, 14, 1), (76, 33, 1), (71, 52, 1), (77, 68, 1), (72, 90, 2), (77, 106, 1), (76, 87, 1)):
            if self.land[x, z] and not self.pools[x, z]:
                self.stack(x, z, n, STONE)
                self.stack(x + 1, z, max(1, n - 1), STONE)
                self.stack(x, z + 1, 1, STONE)

    # ---- mid map --------------------------------------------------------------------
    def pads(self):
        """Three identical Blockbuster pads: flush 3x3 metal, a stone border, identical cover."""
        for lane, c in enumerate(LANES):
            self.fill((EC - 3, EC), (MID, MID), (c - 3, c + 3), WHITE)
            self.fill((EC - 1, EC), (MID, MID), (c - 1, c + 1), METAL)
            self.square[EC - 4:EH, c - 4:c + 5] = True
            cover = (ROCK, SANDBAG, CRATE)[lane]
            for s in (-1, 1):
                self.stack(93, c + 5 * s, 2, cover)
                self.stack(93, c + 6 * s, 1, cover)
                self.stack(92, c + 5 * s, 1, cover)
                self.stack(87, c + 4 * s, 1, cover)
                self.stack(87, c + 5 * s, 2, cover)

    def gate_pillars(self):
        """Paired stone pillars at the valley lip: every lane enters mid through the same gate."""
        for c in LANES:
            for z in (c - 9, c + 9):
                for x in range(84, 88):
                    for dz in range(-2, 3):
                        d = np.hypot(x - 85.5, dz)
                        if d > 2.3 or not (0 <= z + dz < Z) or not self.land[x, z + dz]:
                            continue
                        top = 31 - int(round(d * 1.1)) - (1 if (x + dz) % 3 == 0 else 0)
                        t = self.top(x, z + dz)
                        if top > t:
                            self.fill((x, x), (t, top), (z + dz, z + dz), STONE)
                            self.square[x, z + dz] = True

    def ridge(self):
        """South separator: rock ridge, twin pillars and a natural arch over the pass."""
        for x in range(95, EH):                                         # arch deck across the pass
            for z in range(39, 44):
                self.fill((x, x), (DECK - (2 if x < 97 else 1), DECK - 1), (z, z), STONE)
                self.put(x, DECK, z, DIRT)
                self.square[x, z] = True
        for x in (95, 96, 97):
            for z in range(38, 45):
                self.fill((x, x), (DECK - 1 - (98 - x) * 2, DECK - 1), (z, z), STONE) if 39 <= z <= 43 else None
        for z in (38, 44):                                             # low rock lip, open in the middle
            for x in range(95, 99):
                if self.ids[x, DECK, z] == AIR and self.ids[x, DECK, 41] != AIR:
                    base = self.top(x, z)
                    self.fill((x, x), (max(base + 1, DECK - 1), DECK), (z, z), STONE)
                if x % 3:
                    self.put(x, DECK + 1, z, STONE)
        # Jagged stone spine on both shoulders; the notches between pillars overlook the two lanes.
        for px, z, r, t in ((86, 36, 1.6, 27), (90, 35, 2.4, 42), (94, 35, 1.8, 36),
                            (86, 46, 1.6, 28), (90, 47, 2.4, 38), (94, 47, 1.8, 41)):
            for x in range(px - 2, px + 3):
                for dz in range(-2, 3):
                    d = np.hypot(x - px, dz)
                    n = t - int(round(d * 2.2)) - (x + 2 * dz) % 2
                    b = self.top(x, z + dz)
                    if d <= r and n > b:
                        self.fill((x, x), (b, n), (z + dz, z + dz), STONE)
                        self.square[x, z + dz] = True
        # A great natural arch over the pass, beside the deck: the middle's landmark from both sides.
        for x in range(89, EH):
            for y in range(DECK - 8, DECK + 14):
                r = np.hypot(x - EC, (y - DECK) * 0.85)
                if 7.6 <= r <= 10.2 and y >= DECK:
                    for z in range(36, 39 if r > 8.4 else 38):
                        self.put(x, y, z, STONE)
        for x in range(89, 93):                                        # its feet stand on the ridge
            for z in range(36, 39):
                base = self.top_below(x, DECK, z)
                self.fill((x, x), (base + 1, DECK), (z, z), STONE)
        self.keep_clear((84, EC), (39, 44))
        # Boulder walls that finish the separator down to the lanes.
        for x, z, n in ((96, 34, 2), (95, 33, 1), (96, 48, 2), (95, 49, 1), (97, 33, 1), (97, 49, 1)):
            self.stack(x, z, n, STONE)

    def village(self):
        """North separator: a three-storey brick house per team with a bell tower, and a bridge over the street."""
        x0, x1, z0, z1 = 88, 95, 73, 85
        g, roof = MID, DECK
        self.square[86:EH, 70:89] = True
        self.pave(range(84, EH), range(71, 88), g, 0.4)                # street and yards
        self.fill((x0, x1), (g + 1, roof - 1), (z0, z1), BRICK)
        self.fill((x0 + 1, x1 - 1), (g + 1, roof - 1), (z0 + 1, z1 - 1), AIR)
        self.fill((x0, x1), (g, g), (z0, z1), WHITE)
        for x in range(x0, x1 + 1):
            for z in range(z0, z1 + 1):
                if x in (x0, x1) or z in (z0, z1):
                    self.put(x, g + 1, z, ROCK)                        # stone footing
        for floor in (g + 4, g + 8):
            self.fill((x0, x1), (floor, floor), (z0, z1), WOOD)
        for cx in (x0, x1):
            for cz in (z0, 79, z1):
                self.fill((cx, cx), (g + 1, roof), (cz, cz), ROCK)
        self.fill((x0 - 1, x1 + 1), (roof, roof), (z0 - 1, z1 + 1), WHITE)      # roof terrace
        # Doors west, east and to both lanes; windows and lit panels above.
        self.fill((x0, x0), (g + 1, g + 3), (76, 77), AIR)
        self.fill((x1, x1), (g + 1, g + 3), (81, 82), AIR)
        for z in (z0, z1):
            self.fill((91, 92), (g + 1, g + 3), (z, z), AIR)
        for y in (g + 6, g + 10):
            for z in (76, 82):
                self.fill((x0, x0), (y, y), (z - 1, z), AIR)
                self.fill((x1, x1), (y, y), (z - 1, z), AIR)
            for z in (z0, z1):
                self.fill((90, 90), (y, y), (z, z), AIR)
                self.fill((93, 93), (y, y), (z, z), AIR)
                self.fill((91, 92), (y, y), (z, z), PANEL, team=1)
        # Inner stairs: east side to the first floor, west side to the second.
        for sx, base in ((93, g), (89, g + 4)):
            for i in range(4):
                z = 83 - i
                self.fill((sx, sx + 1), (base + 1, base + 1 + i), (z, z), WOOD)
                self.fill((sx, sx + 1), (base + 2 + i, base + 7), (z, z), AIR)
        # Outer stair, on the own-team side, to the roof terrace.
        for i in range(12):
            z = 73 + i
            self.fill((85, 86), (g + 1, g + 1 + i), (z, z), STONE)
            self.put(85, g + 1 + i, z, CONCRETE, RAMP[(0, -1)])
            self.put(86, g + 1 + i, z, CONCRETE, RAMP[(0, -1)])
        self.fill((85, 87), (g + 1, roof), (85, 86), STONE)
        self.fill((85, 87), (roof, roof), (85, 86), WHITE)
        self.crenels([(x, z0 - 1) for x in range(x0 - 1, x1 + 2)] + [(x, z1 + 1) for x in range(x0, x1 + 2)], roof + 1, ROCK)
        self.crenels([(x0 - 1, z) for z in range(z0, 84)], roof + 1, ROCK)
        self.fill((x1 + 1, x1 + 1), (roof + 1, roof + 1), (z0, 75), ROCK)
        self.fill((x1 + 1, x1 + 1), (roof + 1, roof + 1), (83, z1), ROCK)
        # Timber bridge between the two roofs, over the street.
        self.fill((x1 + 1, EC), (roof, roof), (77, 81), WOOD)
        for z in (76, 82):
            self.fill((x1 + 1, EC), (roof, roof), (z, z), TREE)
            for x in range(x1 + 2, EH):
                if x % 3 != 1:
                    self.put(x, roof + 1, z, WOOD)
            self.fill((x1 + 1, x1 + 1), (g + 1, roof - 1), (z, z), TREE)
        # Bell tower on the lane side of the roof.
        tx, tz, deck = 91, 73, roof + 11
        self.spiral_tower(tx, tz, roof, deck, 'west', BRICK, ROCK)
        for x in (tx, tx + 4):
            for z in (tz, tz + 4):
                self.fill((x, x), (deck + 1, deck + 4), (z, z), ROCK)
        for x in range(tx - 1, tx + 6):
            for z in range(tz - 1, tz + 6):
                dx = -1 if x == tx - 1 else 1 if x == tx + 5 else 0
                dz = -1 if z == tz - 1 else 1 if z == tz + 5 else 0
                self.put(x, deck + 5, z, CONCRETE, HIP[(dx, dz)] if dx and dz else RAMP[(dx, dz)] if dx or dz else 0)
        self.fill((tx + 1, tx + 3), (deck + 6, deck + 6), (tz + 1, tz + 3), SLAB)
        self.put(tx + 2, deck + 7, tz + 2, ROCK)
        self.put(tx + 2, deck + 8, tz + 2, LAMP, 1)
        self.fill((tx + 2, tx + 2), (deck + 3, deck + 4), (tz + 2, tz + 2), METAL)       # the bell
        self.crates(88, 81, ('12',))
        self.stack(92, 80, 1, CRATE)
        # Garden walls and hedges between the houses and the lanes.
        for z in (70, 88):
            for x in range(89, 97):
                self.stack(x, z, 2 if x % 4 == 0 else 1, ROCK)
            for x in range(89, 97):
                if x % 4:
                    self.stack(x, z, 1, LEAF)
        self.keep_clear((84, EC), (71, 87))

    def beacons(self):
        """A stone beacon tower on each outer rim, watching one flank lane and its bridge."""
        for z0, door, apron in ((7, 'north', (12, 14)), (109, 'south', (106, 108))):
            for z in range(min(z0, apron[0]), max(z0 + 4, apron[1]) + 1):
                for x in range(88, 95):
                    foot = x in range(89, 94) and z in range(z0, z0 + 5)
                    if not (foot or apron[0] <= z <= apron[1]):
                        continue
                    self.fill((x, x), (MID, Y - 1), (z, z), AIR)
                    self.fill((x, x), (0, BED), (z, z), GRANITE)
                    self.fill((x, x), (BED + 1, MID), (z, z), STONE)
                    self.put(x, MID, z, WHITE)
                    self.land[x, z] = self.square[x, z] = True
            self.spiral_tower(89, z0, MID, 34, door, STONE, ROCK)
            self.fill((91, 91), (35, 36), (z0 + 2, z0 + 2), GRANITE)
            self.put(91, 37, z0 + 2, LAMP, 1)
            self.keep_clear((87, 95), (min(z0, apron[0]), max(z0 + 4, apron[1])))

    # ---- decoration ---------------------------------------------------------------------
    def decorate(self):
        # Trees frame the lanes and the keep; none stand in a lane or in a pad's sight cone.
        for x, z, kind in ((81, 34, 'round'), (81, 87, 'round'), (93, 33, 'pine'), (94, 47, 'pine'), (78, 46, 'pine'),
                           (93, 88, 'round'), (78, 75, 'pine'), (94, 72, 'pine'), (73, 48, 'round'), (73, 73, 'round'),
                           (81, 11, 'pine'), (89, 10, 'round'), (83, 108, 'round'), (91, 110, 'pine'), (116, 11, 'pine'),
                           (116, 110, 'pine'), (128, 10, 'pine'), (128, 110, 'pine'), (118, 48, 'pine'), (118, 34, 'pine'),
                           (72, 10, 'pine'), (72, 110, 'pine'),
                           (30, 99, 'pine'), (38, 101, 'round'), (30, 20, 'pine'), (37, 18, 'round'), (50, 103, 'pine'),
                           (50, 16, 'pine'), (20, 104, 'pine'), (20, 15, 'pine'), (10, 96, 'pine'), (9, 24, 'pine'),
                           (44, 45, 'round'), (44, 74, 'round'), (50, 39, 'pine'), (50, 81, 'pine')):
            self.tree(x, z, kind)
        # Bushes at the foot of cliffs and walls.
        for x in range(4, H):
            for z in range(4, Z - 4):
                if self.clearway[x, z] or not self.land[x, z] or self.pools[x, z]:
                    continue
                t = self.top(x, z)
                if self.ids[x, t, z] != DIRT:
                    continue
                r = self.rng.rand()
                foot = any(self.ids[min(max(x + d[0], 0), H - 1), t + 1:t + 4, z + d[1]].all() for d in RAMP)
                if foot and r < 0.3:
                    self.fill((x, x), (t + 1, t + 1 + int(r < 0.05)), (z, z), LEAF if r < 0.14 else VINE)
        # Vines on masonry and cliffs.
        for x in range(2, H - 1):
            for z in range(3, Z - 3):
                t = self.top(x, z)
                if t < 12 or self.ids[x, t, z] in (LEAF, VINE, LAMP, PANEL, POLE):
                    continue
                for dx, dz in RAMP:
                    drop = t - self.top(min(max(x + dx, 0), H - 1), z + dz)
                    if drop >= 5 and self.rng.rand() < 0.13:
                        start = t - self.rng.randint(0, 3)
                        self.vines(x, z, dx, dz, start, self.rng.randint(2, 6))
        # Meadow grass on open dirt, thick on hills and thin in the lanes.
        for x in range(H):
            for z in range(Z):
                t = self.top(x, z)
                if t < 5 or t + 1 >= Y or self.ids[x, t, z] != DIRT or self.ids[x, t + 1, z] != AIR:
                    continue
                density = 0.12 if self.clearway[x, z] else 0.55
                if self.fine[x, z] > -0.25 and self.rng.rand() < density:
                    self.put(x, t + 1, z, HIGHGRASS if self.rng.rand() < 0.3 and not self.clearway[x, z] else FLATGRASS)

    def prune(self):
        """Remove decoration that lost its support (a grass tuft on nothing, a vine off its wall)."""
        for x in range(H):
            for z in range(Z):
                for y in range(1, Y):
                    if self.ids[x, y, z] in PLANTS and self.ids[x, y - 1, z] != DIRT:
                        self.ids[x, y, z] = AIR

    def mirror(self):
        left_ids, left_v, left_l = self.ids[:C], self.vdata[:C], self.ldata[:C]
        table = np.array([remap(v, 'x') for v in range(256)], np.uint8)
        sloped = np.isin(left_ids, list(SLOPED))
        self.ids[H:] = left_ids[::-1]
        self.vdata[H:] = np.where(sloped, table[left_v], left_v)[::-1]
        self.ldata[H:] = np.where(left_l == 1, 2, left_l)[::-1]

    def build(self):
        self.trees = {
            'round': [tree_stencil('map_sr2_heroes_causeway', c) for c in ((20, 16, 44), (47, 16, 49))]
                     + [tree_stencil('map_sr2_mountain_express', (48, 15, 58))],
            'pine': [tree_stencil('map_sr2_block_keep', c) for c in ((112, 13, 13), (112, 12, 98))]
                    + [tree_stencil('map_sr2_mountain_express', (74, 29, 47))],
        }
        self.terrain()
        self.keep()
        self.approaches()
        self.frame(E)
        self.terrace()
        self.bridges()
        self.pads()
        self.ridge()
        self.village()
        self.beacons()
        self.gate_pillars()
        self.frame(0)
        self.sea_pillars()
        self.decorate()
        self.prune()
        self.mirror()
        self.slopes()
        self.mirror()
        return self


def payload():
    b = Builder().build()
    units = []

    def unit(key, team, x, y, z):
        units.append({'position': {'x': x, 'y': y, 'z': z}, 'rotation': {'x': 0, 'y': 0, 'z': 0},
                      'unit_key': key, 'team': team})
    for key, (x, y, z), size in (('unit_base_shield_rush', BASE, 4), ('unit_shield_line_1_to_base', CUBE, 2)):
        unit(key, 'team1', x, y, z)
        unit(key, 'team2', X - size - x, y, z)
    for z in LANES:
        unit('unit_special_drop_point_blockbuster', 'neutral', C + 0.5, MID + 1, z + 0.5)
    for z in (41, 79):
        unit('unit_special_drop_point', 'neutral', C + 0.5, DECK + 1, z + 0.5)
    spawns = [{'team': team, 'position': {'x': x, 'y': SPAWN[1], 'z': SPAWN[2]}, 'direction': d, 'label': 'base'}
              for team, x, d in (('team1', SPAWN[0], 'right'), ('team2', X - SPAWN[0], 'left'))]
    cells = np.stack([b.ids, np.zeros_like(b.ids), b.vdata, b.ldata], axis=-1)
    data = {
        'version': 1, 'schema': 4, 'match': 'shield_rush_2',
        'color_palette': [{'r': 108, 'g': 54, 'b': 0, 'a': 255}, {'r': 192, 'g': 192, 'b': 192, 'a': 255},
                          {'r': 255, 'g': 255, 'b': 255, 'a': 255}],
        'spawn_points': spawns, 'units': units, 'cameras': [], 'triggers': [],
        'properties': {
            'audio_ambience': 'map_ambience_the_last_bastion', 'render': 'Sunset',
            'plane': 'LavaPlane', 'plane_position': PLANE, 'kill_position': KILL,
            'barrier_1_team_1': E + 85.5, 'barrier_1_team_2': X - E - 85.5,
            'barrier_2_team_1': 0.5, 'barrier_2_team_2': 0.5,
            'min_fall_height': 5, 'max_fall_height': 25,
        },
        'size': {'x': X, 'y': Y, 'z': Z},
        'blocks_data': base64.b64encode(zlib.compress(cells.tobytes(), 9)).decode('ascii'),
        'colors_data': base64.b64encode(zlib.compress(bytes(X * Y * Z), 9)).decode('ascii'),
    }
    doc = {'name': NAME, 'description': DESCRIPTION, 'default_image': True, 'is_published': False,
           'map_id': MAP_ID, 'map': data}
    return zlib.compress(json.dumps(doc, separators=(',', ':'), ensure_ascii=False).encode(), 9)


def release_metadata(output):
    """What the release adds to the card: the objective roster the client's map picker counts."""
    m = json.loads(zlib.decompress(output))['map']
    return {'id': MAP_ID, 'payload_sha256': hashlib.sha256(output).hexdigest(), 'pool': 'custom',
            'catalogue_map_data': {'version': m['version'], 'schema': m['schema'], 'match': m['match'], 'size': m['size'],
                                   'units': [u for u in m['units'] if u['team'] != 'neutral']}}


def card():
    def localized(text, translations):
        return {'text': text, 'data': {k: {'original': text, 'translation': v} for k, v in translations.items()}}
    image = 'https://blocknload.cc/images/maps/cinder-vale-v1.png'
    return {
        '_id': MAP_ID, 'category': 'map', 'scope': 'public',
        'name': localized(NAME, {k: NAME for k in ('ru', 'es', 'de', 'pt', 'fr')}),
        'description': localized(DESCRIPTION, {
            'ru': 'Три моста ведут через лавовую долину к трём площадкам Блокбастера. Займите хребет или крыши, '
                  'затем штурмуйте горную крепость. Один куб и база.',
            'es': 'Tres puentes cruzan un valle de lava hacia tres plataformas de Blockbuster. Controla la cresta o los '
                  'tejados y asalta la fortaleza de la montaña. Un generador y un núcleo.',
            'de': 'Drei Brücken führen über ein Lavatal zu drei Blockbuster-Plattformen. Haltet den Grat oder die Dächer '
                  'und stürmt dann die Bergfestung. Ein Generator und eine Basis.',
            'pt': 'Três pontes cruzam um vale de lava até três plataformas de Blockbuster. Domine a crista ou os telhados '
                  'e invada a fortaleza na montanha. Um Cubo e uma Base.',
            'fr': 'Trois ponts franchissent une vallée de lave vers trois plateformes de Blockbuster. Tenez la crête ou '
                  'les toits, puis prenez la forteresse de montagne. Un cube et une base.',
        }),
        'image': image, 'large_image': image, 'dynamic_weather': True,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('--check', action='store_true', help='verify the committed files are reproducible')
    args = parser.parse_args()
    root = Path.cwd()
    assert (root / 'BNLReloadedServer').is_dir(), 'Run from the server repository root'
    target = root / 'Maps' / (MAP_ID + '.bnlbin')
    card_path = root / 'catalogue' / CARD_DIR / (MAP_ID + '.card.json')
    output, card_text = payload(), json.dumps(card(), indent=2, ensure_ascii=False) + '\n'
    meta_path, meta_text = card_path.with_name('release-metadata.json'), json.dumps(release_metadata(output), indent=2) + '\n'
    if args.check:
        assert target.read_bytes() == output, f'{target} differs from the generator output'
        assert card_path.read_text(encoding='utf-8') == card_text, f'{card_path} differs'
        assert meta_path.read_text(encoding='utf-8') == meta_text, f'{meta_path} differs'
    else:
        target.write_bytes(output)
        card_path.parent.mkdir(parents=True, exist_ok=True)
        card_path.write_text(card_text, encoding='utf-8', newline='\n')
        meta_path.write_text(meta_text, encoding='utf-8', newline='\n')
    print(target.name, len(output), hashlib.sha256(output).hexdigest())


if __name__ == '__main__':
    main()
