
"""Build the reviewed Nigel rifle patch from fresh CouchDB documents."""
import argparse
import copy
import hashlib
import json
import re
from pathlib import Path

RIFLES = {
    "gear_hunter_rifle": {"angle": 0, "crouch_mod": 0, "jump_mod": 15, "max_bloom": 0,
                          "move_mod": 1.5, "reset_delay": 0, "reset_speed": 1000},
    "gear_hunter_rifle_spot_shot": {"angle": 0.5, "crouch_mod": -0.5, "jump_mod": 15, "max_bloom": 10,
                                    "move_mod": 5, "reset_delay": 0, "reset_speed": 15},
}

def nodes(value, path):
    if isinstance(value, dict):
        yield path, value
        for key, child in value.items():
            yield from nodes(child, path + [key])
    elif isinstance(value, list):
        for index, child in enumerate(value):
            yield from nodes(child, path + [index])

def prepare(source):
    original = json.loads(source)
    candidate = copy.deepcopy(original)
    cards = {card["_id"]: card for card in candidate}
    entries = []
    for weapon, old_cone in RIFLES.items():
        card = cards[weapon]
        changes = []

        def change(path, after):
            parent = card
            for key in path[:-1]:
                parent = parent[key]
            key = path[-1]
            before = parent[key]
            if before != after:
                changes.append(dict(path=path, before_exists=True, before=before, after=after))
                parent[key] = after

        shot, aim = card["tools"]
        assert shot["type"] == "shot" and aim["type"] == "aiming"
        assert aim["camera_fov"] == 20 and aim["cone_of_fire"] == old_cone, weapon
        assert shot["timing"]["pre_attack_time"] == 0.0001 and shot["timing"]["attack_time"] == 1.15, weapon
        damage_path, damage = [(path, node) for path, node in nodes(shot, ["tools", 0]) if node.get("type") == "damage"][0]
        assert sum(node.get("type") == "damage" for _, node in nodes(shot, [])) == 1, weapon
        assert damage["damage"]["player_damage"] == 40 and damage["damage"]["world_damage"] == 40, weapon
        assert damage["crit_modifier"] == 1.625 and damage["falloff"] == {
            "max_damage_range": 40, "min_damage_range": 100, "max_range": 100, "reduction_coeff": 0.55
        }, weapon

        change(damage_path + ["damage", "player_damage"], 36)
        description, matches = re.subn(r"(?m)^Damage - 40(?=\s)", "Damage - 36", card["description"]["text"])
        assert matches == 1, weapon
        change(["description", "text"], description)
        change(["tools", 1, "camera_fov"], 30)
        # A positive precast lets the client's existing bloom Update see the new
        # ADS state before the projectile builds its ray, even in a long session.
        change(["tools", 0, "timing", "pre_attack_time"], 0.001)
        aimed = ["tools", 1, "cone_of_fire"]
        for field in ("angle", "crouch_mod", "move_mod", "max_bloom"):
            change(aimed + [field], 0)
        change(aimed + ["jump_mod"], old_cone["angle"] + old_cone["jump_mod"])
        # MoveTowards clears the prior hip-fire angle in one rendered frame,
        # while an airborne ADS shot resolves to the original base + jump cone.
        change(aimed + ["reset_speed"], 1_000_000)
        entries.append(dict(id=weapon, expected_revision=card["_rev"], changes=changes))
    return dict(schema_version=1, source_sha256=hashlib.sha256(source).hexdigest(), cards=entries), candidate

if __name__ == "__main__":
    parser = argparse.ArgumentParser()
    parser.add_argument("source", type=Path)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    plan, candidate = prepare(args.source.read_bytes())
    args.output.mkdir(parents=True, exist_ok=True)
    (args.output / "nigel-close-range.patch.json").write_text(json.dumps(plan, indent=2) + "\n", encoding="utf-8")
    (args.output / "candidate-catalogue.json").write_text(json.dumps(candidate, indent=2) + "\n", encoding="utf-8")
    print(f"Prepared {len(plan['cards'])} rifle variants, {sum(len(row['changes']) for row in plan['cards'])} changes")

