
"""Prepare the 30 m Nigel rifle falloff follow-up from a fresh live capture."""
import argparse
import copy
import hashlib
import json
import re
from pathlib import Path

from prepare_nigel_close_range import RIFLES, nodes


def prepare(source):
    candidate = copy.deepcopy(json.loads(source))
    cards = {card["_id"]: card for card in candidate}
    entries = []
    for weapon in RIFLES:
        card = cards[weapon]
        changes = []

        def change(path, before, after):
            parent = card
            for key in path[:-1]:
                parent = parent[key]
            key = path[-1]
            assert parent[key] == before, (weapon, path)
            parent[key] = after
            changes.append(dict(path=path, before_exists=True, before=before, after=after))

        shot, aim = card["tools"]
        assert shot["type"] == "shot" and aim["type"] == "aiming" and aim["camera_fov"] == 30, weapon
        [(path, damage)] = [(path, node) for path, node in nodes(shot, ["tools", 0]) if node.get("type") == "damage"]
        assert damage["falloff"] == {
            "max_damage_range": 40, "min_damage_range": 100, "max_range": 100, "reduction_coeff": 0.55
        }, weapon
        assert damage["crit_modifier"] == 1.625, weapon

        change(path + ["damage", "player_damage"], 36, 34)
        change(path + ["falloff", "max_damage_range"], 40, 30)
        [reticle_index] = [i for i, reticle in enumerate(card["reticles"]) if reticle.get("type") == "crosshair"]
        change(["reticles", reticle_index, "preview_damage_range"], 40, 30)
        text = card["description"]["text"]
        revised, damage_count = re.subn(r"(?m)^Damage - 36(?=\s)", "Damage - 34", text)
        revised, range_count = re.subn(r"Max Damage Range - 40(?=\s)", "Max Damage Range - 30", revised)
        assert damage_count == range_count == 1, weapon
        change(["description", "text"], text, revised)
        entries.append(dict(id=weapon, expected_revision=card["_rev"], changes=changes))
    return dict(schema_version=1, source_sha256=hashlib.sha256(source).hexdigest(), cards=entries), candidate


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    plan, candidate = prepare(args.source.read_bytes())
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "nigel-falloff-30.patch.json").write_text(json.dumps(plan, indent=2) + "\n", encoding="utf-8")
    (args.output / "candidate-catalogue.json").write_text(json.dumps(candidate, indent=2) + "\n", encoding="utf-8")
    print("Prepared two rifle variants with 30 m falloff and 34 full body damage")
