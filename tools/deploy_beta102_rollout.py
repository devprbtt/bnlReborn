"""Root-only code transaction for beta102 (no map or catalogue changes). Preview by default; UPLOAD [--apply].

Installs BNLReloadedServer.dll/.pdb, REVISION and the new Bots/hero_profiles.json into a fresh immutable release
copied from the live one, after verifying the expected live base, upload hashes and dependency identity. Stops the
service, backs up player data, switches the release pointer, starts and runs the health gate; any failure restores
the previous release pointer and restarts it.
"""
import argparse
from datetime import datetime, timezone
import hashlib
import json
import os
from pathlib import Path
import re
import shutil
import sqlite3
import subprocess
import time
import urllib.request

FILES = ('BNLReloadedServer.dll', 'BNLReloadedServer.pdb', 'REVISION', 'hero_profiles.json')


def run(*args):
    return subprocess.check_output(args, text=True).strip()


def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()


def public_home():
    root = Path('/opt/bnlreloaded/current')
    cfg = {k.replace('_', '').lower(): v for k, v in json.loads((root/'Configs/configs.json').read_text()).items()}
    with urllib.request.urlopen('http://127.0.0.1:'+str(cfg.get('controlpanelport', 8080))+'/api/public/home', timeout=2) as response:
        return json.load(response)


# The Casual map count is read from the live server before the stop; a fixed number went stale when a map was added.
def health(started, revision, manifest, friendly_maps):
    root = Path('/opt/bnlreloaded/current')
    for _ in range(60):
        try:
            log = run('journalctl', '-q', '-u', 'bnlreloaded.service', '--since', started, '--no-pager')
            listeners = run('ss', '-ltn')
            home = public_home()
            if (run('systemctl', 'is-active', 'bnlreloaded.service') == 'active' and
                all('127.0.0.1:'+str(p) in listeners for p in (28100, 28101, 28102)) and
                'BNL Reborn signed game-ticket authentication is enabled.' in log and
                'Server running; press Ctrl+C to stop.' in log and
                home['play']['map_preferences_version'] == 2 and len(home['play']['friendly_maps']) == friendly_maps):
                break
        except Exception:
            pass
        time.sleep(1)
    else:
        raise RuntimeError('Startup health gate failed')
    assert not run('journalctl', '-q', '-u', 'bnlreloaded.service', '--since', started, '--no-pager', '-p', 'err..alert')
    assert (root/'REVISION').read_text().strip() == revision
    assert sha(root/'BNLReloadedServer.dll') == manifest['sha256']['BNLReloadedServer.dll']
    assert sha(root/'Bots/hero_profiles.json') == manifest['sha256']['hero_profiles.json']


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument('upload', type=Path)
    parser.add_argument('--apply', action='store_true')
    args = parser.parse_args()
    assert os.geteuid() == 0
    upload = args.upload.resolve()
    manifest = json.loads((upload/'deploy-manifest.json').read_text())
    revision = manifest['revision']
    assert re.fullmatch('[0-9a-f]{40}', revision)
    assert str(upload) == '/home/bnladmin/bnl-server-beta102-'+revision[:12]
    base = Path('/opt/bnlreloaded')
    current = base/'current'
    previous = current.resolve()
    assert current.is_symlink() and previous.parent == base/'releases'
    assert (current/'REVISION').read_text().strip() == manifest['expected_base'], 'Live base changed'
    for name in FILES:
        assert sha(upload/name) == manifest['sha256'][name], name
    assert (upload/'REVISION').read_text().strip() == revision
    json.loads((upload/'hero_profiles.json').read_text())
    assert json.loads((current/'BNLReloadedServer.deps.json').read_text())['libraries'] == \
        json.loads((upload/'BNLReloadedServer.deps.json').read_text())['libraries'], 'Dependency drift'
    assert run('systemctl', 'is-active', 'bnlreloaded.service') == 'active'
    friendly_maps = len(public_home()['play']['friendly_maps'])
    assert friendly_maps > 0
    print(json.dumps({'preflight': 'passed', 'base': manifest['expected_base'], 'revision': revision,
                      'friendly_maps': friendly_maps, 'catalogue_changes': 0, 'map_changes': 0,
                      'apply': args.apply}), flush=True)
    if not args.apply:
        return
    backup = Path('/root/config-backups')/('beta102-'+datetime.now(timezone.utc).strftime('%Y%m%dT%H%M%SZ'))
    backup.mkdir(mode=0o700)
    (backup/'previous-release').write_text(str(previous)+'\n')
    (backup/'deploy-manifest.json').write_bytes((upload/'deploy-manifest.json').read_bytes())
    release = base/'releases'/revision[:12]
    assert not release.exists(), 'Immutable release target exists'
    subprocess.run(['cp', '-a', '--reflink=auto', str(previous), str(release)], check=True)
    for name in ('BNLReloadedServer.dll', 'BNLReloadedServer.pdb', 'REVISION'):
        shutil.copyfile(upload/name, release/name); os.chmod(release/name, 0o644)
    (release/'Bots').mkdir(mode=0o755, exist_ok=True)
    shutil.copyfile(upload/'hero_profiles.json', release/'Bots/hero_profiles.json'); os.chmod(release/'Bots/hero_profiles.json', 0o644)
    started = datetime.now(timezone.utc).isoformat()
    stopped = False
    try:
        subprocess.run(['systemctl', 'stop', 'bnlreloaded.service'], check=True); stopped = True
        assert (current/'REVISION').read_text().strip() == manifest['expected_base']
        source = base/'shared/PlayerData/playerData.db'
        with sqlite3.connect(source.as_uri()+'?mode=ro', uri=True) as src, sqlite3.connect(backup/'playerData.db') as dst:
            src.backup(dst); assert dst.execute('PRAGMA quick_check').fetchone()[0] == 'ok'
        os.chmod(backup/'playerData.db', 0o600)
        pointer = base/'.current-beta102'; assert not pointer.exists() and not pointer.is_symlink()
        pointer.symlink_to(release); pointer.replace(current)
        subprocess.run(['systemctl', 'start', 'bnlreloaded.service'], check=True)
        health(started, revision, manifest, friendly_maps)
    except Exception:
        if stopped:
            subprocess.run(['systemctl', 'stop', 'bnlreloaded.service'], check=True)
            pointer = base/'.current-beta102-rollback'; assert not pointer.exists() and not pointer.is_symlink()
            pointer.symlink_to(previous); pointer.replace(current)
            subprocess.run(['systemctl', 'start', 'bnlreloaded.service'], check=True)
            print(json.dumps({'rolled_back_to': str(previous)}), flush=True)
        raise
    tables = []
    with sqlite3.connect((base/'shared/PlayerData/playerData.db').as_uri()+'?mode=ro', uri=True) as db:
        tables = [r[0] for r in db.execute("SELECT name FROM sqlite_master WHERE type='table' AND name='PlayerChatMutes'")]
    result = {'revision': revision, 'release': str(release), 'backup': str(backup), 'status': 'healthy',
              'catalogue_changes': 0, 'map_changes': 0, 'dll_sha256': sha(current/'BNLReloadedServer.dll'),
              'chat_mute_table': bool(tables)}
    (backup/'result.json').write_text(json.dumps(result, indent=2)+'\n')
    print(json.dumps(result), flush=True)


if __name__ == '__main__':
    main()
