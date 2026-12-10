"""Configure respawn timing on the shield-rush match cards.

Casual/custom/friendly/graveyard (match_shield_rush_v2) and Ranked (match_shield_rush_v2_ranked) get a
constant 15 s timer (empty increment sequences) and sync_team_respawns on with no cap: a teammate's death
moves every waiting teammate's timer out to the new one. Both sync fields are server-only (RespawnLogic);
a server without them ignores the fields.

``--blockbuster-scaling`` keeps the current base timer and team sync, and adds 5 s after each
Blockbuster drop through 35:00 of assault. Deploy server support before applying that mode.

Read-only by default; ``--apply`` writes revision-checked documents with a private backup and readback.
``--revert <backup dir>`` puts back the respawn_logic saved in that backup's before.json.
Re-running plans nothing.
"""

import base64
import copy
import json
import sys
import time
import urllib.parse
import urllib.request
from pathlib import Path

MATCH_IDS = ("match_shield_rush_v2", "match_shield_rush_v2_ranked")
RESPAWN_SECONDS = 15
SYNC_MAX_EXTRA_SECONDS = None   # no cap for this release


def plan(card, restore=None, blockbuster_scaling=False):
    changed = copy.deepcopy(card)
    logic = changed["respawn_logic"]
    if restore is not None:
        changed["respawn_logic"] = copy.deepcopy(restore)
        return changed
    if blockbuster_scaling:
        logic.update(
            increment_sequence=[],
            increment_repeat_sequence=[],
            increment_repeat_limit=None,
            blockbuster_respawn_increase_seconds=5,
            blockbuster_respawn_cutoff_seconds=35 * 60,
        )
        return changed
    logic.pop("blockbuster_respawn_increase_seconds", None)
    logic.pop("blockbuster_respawn_cutoff_seconds", None)
    logic["base_respawn_time"] = RESPAWN_SECONDS
    logic["increment_sequence"] = []
    logic["increment_repeat_sequence"] = []
    logic["increment_repeat_limit"] = None
    logic["sync_team_respawns"] = True
    logic["sync_max_extra_seconds"] = SYNC_MAX_EXTRA_SECONDS
    return changed


def audit(cards):
    return {match_id: cards[match_id]["respawn_logic"] for match_id in MATCH_IDS}


config = json.loads(Path("/opt/bnlreloaded/current/Configs/configs.json").read_text())
config = {key.replace("_", "").lower(): value for key, value in config.items()}
base_url = config["couchdbendpoint"].rstrip("/") + "/" + config["couchdbdatabasename"]
auth = "Basic " + base64.b64encode(
    (config["couchdbusername"] + ":" + config["couchdbpassword"]).encode()
).decode()


def request(name, data=None):
    req = urllib.request.Request(
        base_url + "/" + urllib.parse.quote(name, safe=""),
        headers={"Authorization": auth, "Content-Type": "application/json"},
        data=None if data is None else json.dumps(data).encode(),
        method="GET" if data is None else "PUT",
    )
    with urllib.request.urlopen(req, timeout=30) as response:
        return json.load(response)


restore = None
if "--revert" in sys.argv:
    saved_before = json.loads((Path(sys.argv[sys.argv.index("--revert") + 1]) / "before.json").read_text())
    restore = {match_id: saved_before[match_id]["respawn_logic"] for match_id in MATCH_IDS}

before = {match_id: request(match_id) for match_id in MATCH_IDS}
blockbuster_scaling = "--blockbuster-scaling" in sys.argv
after = {match_id: plan(card, restore and restore[match_id], blockbuster_scaling) for match_id, card in before.items()}
changes = {k: v for k, v in after.items() if v != before[k]}
print(json.dumps({"write": list(changes), "revisions": {k: v["_rev"] for k, v in before.items()},
                  "after": audit(after)}, indent=2), flush=True)
if "--apply" not in sys.argv or not changes:
    sys.exit()

backup_prefix = "blockbuster-respawn" if blockbuster_scaling else "constant-team-respawn"
backup = Path("/root/config-backups") / (backup_prefix + "-" + time.strftime("%Y%m%dT%H%M%SZ", time.gmtime()))
backup.mkdir(mode=0o700)
(backup / "before.json").write_text(json.dumps(before, indent=2))
for match_id, card in changes.items():
    request(match_id, card)
saved = {match_id: request(match_id) for match_id in MATCH_IDS}
for match_id, planned in after.items():
    assert {k: v for k, v in saved[match_id].items() if k != "_rev"} == \
        {k: v for k, v in planned.items() if k != "_rev"}, "readback differs for " + match_id
print(json.dumps({"backup": str(backup), "revisions": {k: v["_rev"] for k, v in saved.items()},
                  "verified": audit(saved)}, indent=2), flush=True)
