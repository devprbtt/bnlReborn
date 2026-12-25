"""Add Cinder Vale to the Custom pool on the production host. Dry run by default.

    sudo python3 activate_cinder_vale.py PAYLOAD CARD RELEASE_METADATA [--apply] [--wait-minutes N]

MapDatabase scans the Maps directory at startup only, so --apply restarts the service. It waits
until no match, spectator or match confirmation is active on two checks 20 s apart, backs up
map_list, and undoes its own changes if any step or the health check fails.
"""
import argparse, base64, copy, hashlib, json, os, subprocess, time, urllib.error, urllib.request
from pathlib import Path

parser = argparse.ArgumentParser(description=__doc__)
for name in ('payload', 'card', 'metadata'):
    parser.add_argument(name, type=Path)
parser.add_argument('--apply', action='store_true')
parser.add_argument('--restart-now', action='store_true', help='owner decision: restart even during a match')
parser.add_argument('--wait-minutes', type=float, default=0)
args = parser.parse_args()
MAP = 'map_sr2_cinder_vale'
root = Path('/opt/bnlreloaded/current')
target = root/'Maps'/f'{MAP}.bnlbin'
config = {k.replace('_', '').lower(): v for k, v in json.loads((root/'Configs/configs.json').read_text()).items()}
base = config['couchdbendpoint'].rstrip('/')+'/'+config['couchdbdatabasename']
auth = 'Basic '+base64.b64encode((config['couchdbusername']+':'+config['couchdbpassword']).encode()).decode()
control = 'http://127.0.0.1:'+str(config.get('controlpanelport', 8080))


def request(name, data=None, method=None):
    req = urllib.request.Request(base+'/'+name, headers={'Authorization': auth, 'Content-Type': 'application/json'},
                                 data=None if data is None else json.dumps(data).encode(),
                                 method=method or ('GET' if data is None else 'PUT'))
    with urllib.request.urlopen(req, timeout=30) as response:
        return json.load(response)


def optional(name):
    try:
        return request(name)
    except urllib.error.HTTPError as error:
        if error.code != 404:
            raise
        return None


def panel(route):
    with urllib.request.urlopen(control+'/api/'+route, timeout=15) as response:
        return json.load(response)


def clean(document):
    return {k: v for k, v in document.items() if k != '_rev'}


def service(action):
    subprocess.run(['systemctl', action, 'bnlreloaded.service'], check=True)


def busy():
    activity = panel('activity')
    confirming = any(q['confirm_deadline'] for q in panel('queues')['queues'])
    return bool(activity['by_mode'] or activity['spectating'] or confirming), activity


payload = args.payload.read_bytes()
metadata = json.loads(args.metadata.read_text(encoding='utf-8'))
assert metadata['id'] == MAP and hashlib.sha256(payload).hexdigest() == metadata['payload_sha256'], 'Payload mismatch'
card = json.loads(args.card.read_text(encoding='utf-8'))
assert card['_id'] == MAP
card['data'] = metadata['catalogue_map_data']                # objective roster for the client's map picker
before = request('map_list')
assert optional(MAP) is None and not target.exists() and MAP not in before['custom'], 'Already (partly) installed'
with urllib.request.urlopen(card['image'], timeout=20) as response:
    assert response.read(8) == b'\x89PNG\r\n\x1a\n', 'Preview image is not hosted yet'
print(json.dumps({'map': MAP, 'pool': 'custom', 'custom_maps_before': len(before['custom']), 'activity': busy()[1]}), flush=True)
if not args.apply:
    raise SystemExit(0)

assert os.geteuid() == 0, 'Run apply through sudo'
give_up, quiet = time.monotonic()+args.wait_minutes*60, 0
while quiet < 2 and not args.restart_now:
    is_busy, activity = busy()
    quiet = 0 if is_busy else quiet+1
    if quiet < 2:
        if is_busy and time.monotonic() >= give_up:
            raise SystemExit('A match is still active; nothing was changed')
        time.sleep(20)
print(json.dumps({'restarting_with': busy()[1]}), flush=True)

before = request('map_list')
assert MAP not in before['custom']
after = copy.deepcopy(before)
after['custom'].append(MAP)
backup = Path('/root/config-backups')/time.strftime('cinder-vale-%Y%m%dT%H%M%SZ', time.gmtime())
backup.mkdir(mode=0o700)
(backup/'map_list.before.json').write_text(json.dumps(before, indent=2))
card_written = pool_written = False
try:
    service('stop')
    temp = target.with_name(target.name+'.new')
    temp.write_bytes(payload)
    temp.chmod(0o644)
    temp.replace(target)
    request(MAP, card)
    card_written = True
    request('map_list', after)                                 # _rev rejects a concurrent edit
    pool_written = True
    service('start')
    deadline = time.monotonic()+90
    while True:
        try:
            item = next(m for m in panel('maps')['maps'] if m['key'] == MAP)
            # 'cubes' counts distinct Cube lines: 1 here, as on Tiki Tower.
            assert item['pools'] == ['custom'] and item['cubes'] == 1 and item['bases'] == 2, item
            status = panel('status')
            assert status['master_running'] and status['region_running']
            break
        except Exception:
            if time.monotonic() >= deadline:
                raise
            time.sleep(1)
    assert clean(request('map_list')) == clean(after) and clean(request(MAP)) == card
    assert target.read_bytes() == payload
except Exception:
    service('stop')
    if pool_written:
        current = request('map_list')
        if clean(current) == clean(after):
            request('map_list', {**before, '_rev': current['_rev']})
        else:
            print('map_list changed concurrently: remove the entry by hand', flush=True)
    if card_written:
        request(MAP+'?rev='+request(MAP)['_rev'], method='DELETE')
    target.unlink(missing_ok=True)
    service('start')
    raise
print(json.dumps({'active': True, 'name': item['name'], 'pools': item['pools'], 'cubes': item['cubes'],
                  'bases': item['bases'], 'backup': str(backup)}), flush=True)
