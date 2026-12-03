
"""Prepare the reviewed Nigel rifle falloff follow-up from a fresh live capture."""
import argparse
import copy
import hashlib
import json
import re
from pathlib import Path

from prepare_nigel_close_range import RIFLES, nodes


def prepare(source, target_range=30):
    old_range, old_damage = {30: (40, 36), 25: (30, 34)}[target_range]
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
            "max_damage_range": old_range, "min_damage_range": 100, "max_range": 100, "reduction_coeff": 0.55
        }, weapon
        assert damage["crit_modifier"] == 1.625, weapon

        assert damage["damage"]["player_damage"] == old_damage, weapon
        if old_damage != 34:
            change(path + ["damage", "player_damage"], old_damage, 34)
        change(path + ["falloff", "max_damage_range"], old_range, target_range)
        [reticle_index] = [i for i, reticle in enumerate(card["reticles"]) if reticle.get("type") == "crosshair"]
        change(["reticles", reticle_index, "preview_damage_range"], old_range, target_range)
        text = card["description"]["text"]
        revised, damage_count = re.subn(rf"(?m)^Damage - {old_damage}(?=\s)", "Damage - 34", text)
        revised, range_count = re.subn(rf"Max Damage Range - {old_range}(?=\s)", f"Max Damage Range - {target_range}", revised)
        assert damage_count == range_count == 1, weapon
        change(["description", "text"], text, revised)
        entries.append(dict(id=weapon, expected_revision=card["_rev"], changes=changes))
    return dict(schema_version=1, source_sha256=hashlib.sha256(source).hexdigest(), cards=entries), candidate


if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    parser.add_argument("--range", type=int, dest="target_range", choices=(25, 30), default=30)
    args = parser.parse_args()
    plan, candidate = prepare(args.source.read_bytes(), args.target_range)
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / f"nigel-falloff-{args.target_range}.patch.json").write_text(json.dumps(plan, indent=2) + "\n", encoding="utf-8")
    (args.output / "candidate-catalogue.json").write_text(json.dumps(candidate, indent=2) + "\n", encoding="utf-8")
    print(f"Prepared two rifle variants with {args.target_range} m falloff and 34 full body damage")
