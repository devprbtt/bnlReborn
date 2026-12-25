# Cinder Vale: one Cube and a Base over lava (2026-12-24)

Status: live in the **Custom** pool since 2026-12-25 02:24 UTC for playtesting; not in Casual or Ranked.
Not yet played in a real client.

Player note for the release that adds it to a pool:
New map: Cinder Vale. Three bridges cross a lava valley to three Blockbuster pads.
Hold the ridge or the rooftops, then storm the mountain keep. One Cube and a Base.

## Brief and result

| Brief | In the map |
| --- | --- |
| Two objectives per team | `unit_shield_line_1_to_base` (Cube) and `unit_base_shield_rush` (Base), like Tiki Tower or The Causeway |
| Lava kill plane, granite bottom 3 high | Granite y 0-2 under all land; lava plane and kill line at 1.0, so the granite shows two blocks above the lava. Pits and sea are open columns |
| First objective: middle height, light defence | Cube on an open terrace (ground y 16): four stubs and one broken wall |
| Middle of the map at the same height | All three pads: ground y 16 |
| Second objective: higher, fortified | Base in a walled keep (ground y 32) behind an upper bailey (y 24): barbican wall, two turrets, main stair, curtain wall, gatehouse, two towers, blast wall, breastworks |
| Three lanes with varied separators | South: rock ridge with stone pillars and an arch. North: brick houses, hedges, garden walls, a street and a roof bridge |
| Three visible Blockbuster spots, same approach | Pads at z 22, 60 and 98 on the centre line, equal walking distance from each lane's bridge, identical cover positions |
| 3x3 metal under each drop | Exactly nine metal blocks, flush with the ground, centred on the marker |
| Dirt on top, stone below | One dirt layer on stone on natural ground; steep faces, valley banks and some summits are bare stone |
| Pillars, hills, valleys | Lava valley and gorge per side, two lookout hills per side, ridge, mountains, gate pillars, free-standing lava pillars |

## Second version: feedback applied

| Feedback | Change |
| --- | --- |
| More elevation changes | Added a gorge (floor y 10) and an upper bailey (y 24); keep raised 26 to 32, valley lowered 9 to 8, lookout hills 22 to 25, decks 24 to 28; flank lanes cross a crest; rolling ground and higher rims |
| Double the distance between the objectives | 31 to 62 columns between the centres of Cube and Base |
| Granite two blocks above the lava | Lava plane and kill line moved from 3.5 to 1.0 |
| Less dirt, white brick floors, but keep the dirt look | White brick on courtyard, bailey way, Cube plaza, centre bridge, pad borders, village street and roofs. Dirt stays on lanes and hills. Dirt falls from 67% to 47% of the visible top surface |
| Taller structures in the middle | Three-storey houses with bell towers (top y 47), ridge spires (y 42) with a natural arch, and a climbable beacon tower on each outer rim (deck y 34) |

The map is 263 x 72 x 121. The odd width is deliberate: a 3x3 pad can only be centred on
the mirror line when there is a centre column. The client clamps its 12-block chunks to the
map size, so the width needs no multiple.

## Layout (team 1; team 2 is the exact mirror)

- **Spawn cave** (x 5-14): sealed metal room in the mountain, three force-field exits.
- **Keep** (x 15-37, y 32): three ways in. The main stair leads to the gatehouse; the north and
  south mountain roads lead to side gates. Stairs inside reach the wall walk.
- **Upper bailey** (x 38-56, y 24): between the main stair and the gorge; level links to both roads.
- **Gorge** (x 57-69, floor y 10): crossed by a sloping causeway with a passage under it.
- **Terrace** (x 70-96): the Cube, with a ruined tower (south) and a timber post (north) on hills.
- **Valley** (x 96-114, floor y 8): one bridge per lane at y 16 (concrete slab, white brick, timber),
  same length and width. The covered route runs underneath; open lava pits lie between the lanes.
- **Mid** (x 114-131): three lanes, linked by the pass under the ridge deck and by the village street.
  Vantage decks at y 28 cross both; each carries a resource drop.

## Files

| File | Purpose |
| --- | --- |
| `Maps/map_sr2_cinder_vale.bnlbin` | payload |
| `catalogue/map-cinder-vale-20261224/` | CDB card, and the release metadata with the objective roster for the map picker |
| `tools/build_cinder_vale_map.py` | deterministic generator; `--check` verifies the committed files |
| `tools/validate_cinder_vale_map.py` | independent checks of the payload |
| `tests/BNLReloadedServer.CinderValeMapFixture` | loads card and payload through the server's code |
| `tests/BNLReloadedServer.MapPlaytestFixture` | nine bots on any payload in a real zone |
| `docs/cinder-vale-validation.json` | validator report |

Trees are cut from The Causeway, Block Keep and Mountain Express at build time.

## Verification

```text
python tools/build_cinder_vale_map.py --check
python tools/validate_cinder_vale_map.py --cards <catalogue.json>
dotnet run -c Release --project tests/BNLReloadedServer.CinderValeMapFixture -- <catalogue.json>
dotnet run -c Release --project tests/BNLReloadedServer.MapPlaytestFixture -- <catalogue.json> <map> 240 <positions.csv>
```

Results on 2026-12-24 with the 2026-12-10 live catalogue dump:

- Validator: all 32 checks pass. Nineteen deliberately broken copies, at least one for each main design
  rule, were each caught by the intended check.
- Every pad: 34 steps from either bridge end, 38 from the Cube terrace, 31 from the valley floor.
  From spawn the Cube is 88 steps, the centre pad 135 and the flank pads 158. Spawn and Base stand 122 and
  107 columns from the centre, like Valentine (122 and 108).
- From mid, the Cube is visible from 14% of sampled standing positions and the Base from none.
- Server fixture: 4,666,736 checks pass.
- Bot match (240 s of assault, nine bots, four against five): 23 deaths (14/9), none in lava, no bot still
  for more than 10 s; team 1's Cube was destroyed.

Limits: the bots used only the centre lane past the Cubes; the flank lanes, bailey turrets and
towers are verified for routes, sight and cover only. The landing of a real crate was not simulated (clients
do that); the columns above the pads are clear and the live match card has no random drop offset. Balance,
feel and rendering need a playtest in the client.

## Rollout

Done with `tools/activate_cinder_vale.py` (dry run by default, undoes itself on failure): preview image
uploaded, payload installed, card created, id appended to `map_list.custom`, service restarted. The first
attempt rolled back because the script expected two `cubes`; the panel counts Cube lines, so 1 is right.

- `map_list` before the change: `/root/config-backups/cinder-vale-20261225T022408Z`.
- To remove: take the id out of `map_list.custom`, delete the card and the payload, restart.
- To update the payload: replace the file and the card's `data`. The payload is read at match load, so
  a restart is needed only for a new map id.
- Next: playtest, replace the rendered preview with a screenshot, then consider `friendly`.
