"""Publish free Snowman Pajamas Vander on the production host after beta.112.
Dry run by default. --apply backs up the two cards and verifies hot reload.
"""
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


hero = "unit_hero_magnus"
skin = "skin_magnus_snowman"
source = request("skin_magnus_s1")
before = {skin: fetch(skin), hero: request(hero)}
if (source["hero_key"], source["category"], source["bundle"], source["fps_bundle"],
        source["fps_prefab"]) != (hero, "skin", "character_magnus", "fps_magnus_s1",
                                  "Prefabs/Player/MagnusPlayerS1"):
    sys.exit("Unexpected Vander base skin")

card = {k: v for k, v in source.items() if k != "_rev"}
card.update(_id=skin, scope="public", prefab="Prefabs/Units/MagnusSnowman",
            icon_portrait="portrait_magnus_snowman", icon_portrait_profile=skin,
            name={"text": "Snowman Pajamas Vander", "data": {}})
unit = json.loads(json.dumps(before[hero]))
skins = unit["data"]["skins"]
if skins[0] != source["_id"] or skins.count(skin) > 1:
    sys.exit("Unexpected Vander skin list")
if skin not in skins:
    skins.append(skin)
if before[skin] is not None and before[skin] != dict(card, _rev=before[skin]["_rev"]):
    sys.exit("Existing skin differs, refusing to overwrite")

writes = {}
if before[skin] is None:
    writes[skin] = card
if unit != before[hero]:
    writes[hero] = unit
print("Planned writes", list(writes), flush=True)
if "--apply" not in sys.argv:
    sys.exit()
if writes:
    backup = Path("/root/config-backups") / time.strftime("snowman-vander-%Y%m%dT%H%M%SZ", time.gmtime())
    backup.mkdir(mode=0o700, parents=True)
    (backup / "before.json").write_text(json.dumps(before, indent=2))
    print("Snapshot", backup, flush=True)
    for key, doc in writes.items():
        request(key, doc)
for key, doc in [(skin, card), (hero, unit)]:
    saved = request(key)
    if saved != dict(doc, _rev=saved["_rev"]):
        sys.exit("Readback mismatch for " + key)
for _ in range(40):
    if skin in live(hero)["data"]["skins"]:
        current = live(skin)
        if all(current.get(k) == card[k] for k in (
                "hero_key", "scope", "prefab", "fps_prefab", "bundle", "fps_bundle",
                "icon_portrait", "icon_portrait_profile")):
            print("Verified public Snowman Pajamas Vander in running catalogue")
            break
    time.sleep(1)
else:
    sys.exit("Check running catalogue, reload not confirmed")

