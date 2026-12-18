"""Install five free winter outfits after both beta.113 feeds ship. Dry run unless --apply."""
import copy

import base64, json, sys, time, urllib.error, urllib.request
from pathlib import Path

c = json.loads(Path("/opt/bnlreloaded/current/Configs/configs.json").read_text())
c = {k.replace("_", "").lower(): v for k, v in c.items()}
base = c["couchdbendpoint"].rstrip("/") + "/" + c["couchdbdatabasename"]
auth = "Basic " + base64.b64encode((c["couchdbusername"] + ":" + c["couchdbpassword"]).encode()).decode()


def request(name, data=None):
    req = urllib.request.Request(base + "/" + name, headers={"Authorization": auth, "Content-Type": "application/json"},
                                 data=None if data is None else json.dumps(data).encode(),
                                 method="GET" if data is None else "PUT")
    with urllib.request.urlopen(req, timeout=30) as r:
        return json.load(r)


def fetch(name):
    try:
        return request(name)
    except urllib.error.HTTPError as e:
        if e.code != 404:
            raise
        return None


panel="http://127.0.0.1:"+str(c.get("controlpanelport",8080))+"/api/cards/"
def live(key):
    with urllib.request.urlopen(panel+key,timeout=8) as response:
        return json.load(response)


# Each source has the exact gear, skeleton and weapon bundle used for the new look.
outfits = [
    ("kira", 4, "kira_santa", "KiraSanta", "Santa Kira", "kira"),
    ("astro", 6, "astro_frost", "AstroGirlFrost", "Frost Asta", "astrogirl"),
    ("doc_eliza", 1, "doc_eliza_santa", "ElizaSanta", "Santa Eliza", "eliza"),
    ("hunter", 2, "hunter_wolf", "LongshotWolf", "Wolf Nigel", "longshot"),
    ("trondson", 1, "trondson_suit", "TrondsonSuit", "Trondson in a Suit", "trondson"),
]
before, cards, units = {}, {}, {}
for character, variant, key, model, label, bundle in outfits:
    hero = "unit_hero_" + character
    skin = "skin_" + key
    source = request(f"skin_{character}_s{variant}")
    if (source["category"], source["hero_key"], source["bundle"], source["fps_bundle"]) != (
            "skin", hero, "character_" + bundle, f"fps_{bundle}_s{variant}"):
        sys.exit("Unexpected base skin for " + skin)
    card = {k: v for k, v in source.items() if k != "_rev"}
    card.update(_id=skin, scope="public", prefab="Prefabs/Units/" + model,
                fps_prefab="Prefabs/Player/" + model + "Player",
                icon_portrait="portrait_" + key, icon_portrait_profile=skin,
                name={"text": label, "data": {}})
    before[skin] = fetch(skin)
    before[hero] = request(hero)
    unit = copy.deepcopy(before[hero])
    skins = unit["data"]["skins"]
    if not skins or source["_id"] not in skins or skins.count(skin) > 1:
        sys.exit("Unexpected hero list for " + hero)
    if skin not in skins:
        skins.append(skin)
    if before[skin] is not None and before[skin] != dict(card, _rev=before[skin]["_rev"]):
        sys.exit("Existing skin differs, refusing to overwrite " + skin)
    cards[skin] = card
    units[hero] = unit

writes = {key: doc for key, doc in {**cards, **units}.items()
          if before[key] is None or (key in units and before[key] != doc)}
print("Planned writes", list(writes), flush=True)
if "--apply" not in sys.argv:
    sys.exit()
for platform in ("windows-x64", "linux-x64"):
    with urllib.request.urlopen("https://downloads.blocknload.cc/channels/beta/" + platform + "/manifest.json",timeout=40) as response:
        if json.load(response)["version"] != "0.2.0-beta.113":
            sys.exit("Publish both clients before enabling skins")
if writes:
    backup = Path("/root/config-backups") / time.strftime("ivy-winter-%Y%m%dT%H%M%SZ", time.gmtime())
    backup.mkdir(mode=0o700, parents=True)
    (backup / "before.json").write_text(json.dumps(before, indent=2))
    print("Snapshot", backup, flush=True)
    for key, doc in writes.items():
        result = request(key, doc)
        if not result["ok"] or request(key) != dict(doc, _rev=result["rev"]):
            sys.exit("Readback mismatch for " + key)
for _ in range(45):
    if all(live(hero)["data"]["skins"] == doc["data"]["skins"] for hero, doc in units.items()):
        for skin, doc in cards.items():
            current = live(skin)
            for field in ("hero_key", "scope", "prefab", "fps_prefab", "bundle", "fps_bundle",
                          "icon_portrait", "icon_portrait_profile"):
                if current.get(field) != doc[field]:
                    sys.exit(f"Live mismatch {skin} {field}")
        print("Verified all five outfits in running catalogue")
        break
    time.sleep(1)
else:
    sys.exit("Reload not confirmed")

