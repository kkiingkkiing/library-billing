"""Restore a backup into NEW isolated volumes and verify HTTP, never overwrite live data."""
import argparse
import hashlib
import json
import os
from pathlib import Path
import secrets
import sqlite3
import time
import urllib.request
from operations_service import run, atomic_json, ROOT


def drill(backup, project, port):
    if not project.startswith('restorecheck-') or not project.replace('-', '').isalnum():
        raise ValueError('Use a new restorecheck-* project')
    overall_start = time.monotonic()
    backup = Path(backup).resolve()
    manifest = json.loads((backup/'manifest.json').read_text())
    expected = {}
    for name in ('library', 'billing'):
        c = sqlite3.connect((backup/f'{name}.db').as_uri()+'?mode=ro', uri=True)
        tables = ['books','users','borrow_records'] if name=='library' else ['invoices','payments']
        rows = {t:c.execute('select * from '+t+' order by 1').fetchall() for t in tables}
        expected[name] = hashlib.sha256(json.dumps(rows,sort_keys=True).encode()).hexdigest()
        c.close()
        assert hashlib.sha256((backup/f'{name}.db').read_bytes()).hexdigest()==manifest[name]['sha256']
    directory = ROOT/'var/restore-drills'/project
    directory.mkdir(parents=True, mode=0o700)  # refuses an existing drill
    directory.chmod(0o700)
    volumes = {name: f'{project}_{name}-data' for name in ('library', 'billing')}
    existing = set(run('docker', 'volume', 'ls', '--format', '{{.Name}}').split())
    if existing.intersection(volumes.values()):
        raise ValueError('Refusing to reuse existing volumes')
    for volume in volumes.values():
        run('docker', 'volume', 'create', volume)
    for name, volume in volumes.items():
        code = ("import shutil,os;shutil.copyfile('/tmp/"+name+".db','/target/"+name+
                ".db');os.chown('/target',"+str(manifest[name]['uid'])+","+str(manifest[name]['gid'])+");os.chmod('/target',0o700);os.chown('/target/"+name+".db',"+str(manifest[name]['uid'])+","+
                str(manifest[name]['gid'])+");os.chmod('/target/"+name+".db',0o600)")
        helper=run('docker','create','--network','none','--user','0',
            '--mount',f'type=volume,src={volume},dst=/target','--entrypoint','python',
            manifest['images']['library'],'-c',code).strip()
        try:
            run('docker','cp',str(backup/f'{name}.db'),helper+f':/tmp/{name}.db')
            run('docker','start','-a',helper)
            assert json.loads(run('docker','inspect',helper))[0]['State']['ExitCode']==0
        finally:
            if not json.loads(run('docker','inspect',helper))[0]['State']['Running']:
                run('docker','rm',helper)
    token = secrets.token_hex(32)
    cfg = {'services': {
        'library': {'image':manifest['images']['library'], 'ports':[f'127.0.0.1:{port}:5000'],
                    'environment':{'BillingServiceToken':token,'BILLING_BASE_URL':'http://billing:8080'},
                    'volumes':['library-data:/data']},
        'library-reader': {'image':manifest['images']['library-reader'],
                    'command':['gunicorn','--bind','0.0.0.0:5000','--workers','1','--threads','4','backend.billing_reader:create_billing_reader()'],
                    'environment':{'BillingServiceToken':token},'volumes':['library-data:/data:ro']},
        'billing': {'image':manifest['images']['billing'],'ports':[f'127.0.0.1:{port+1}:8080'],
                    'environment':{'BillingServiceToken':token,'LibraryBaseUrl':'http://library-reader:5000/','LocalPublishedPort':'true'},
                    'volumes':['billing-data:/data']}},
        'volumes':{name+'-data':{'external':True,'name':volume} for name,volume in volumes.items()}}
    config = directory/'compose.json';atomic_json(config,cfg)
    command = ['docker','compose','-p',project,'-f',str(config)]
    start = time.monotonic()
    try:
        run(*command,'up','-d','--pull','never')
        checks = {}
        for suffix, target in [('catalog',f'http://127.0.0.1:{port}/catalog'),
                               ('login_session_write',f'http://127.0.0.1:{port}/login'),
                               ('billing',f'http://127.0.0.1:{port+1}/')]:
            for _ in range(30):
                try:
                    with urllib.request.urlopen(target,timeout=8) as response:
                        assert response.status==200
                        body=response.read().decode()
                        assert 'role="alert"' not in body
                        checks[suffix]=response.status
                    break
                except Exception:
                    time.sleep(.5)
            else:
                raise RuntimeError('Restored HTTP flow failed')
        # Check schema and referential integrity from the restored files, not the source backup.
        mounts=[]
        for name,volume in volumes.items():
            mounts += ['--mount',f'type=volume,src={volume},dst=/{name},readonly']
        code="""import sqlite3,json,hashlib
result={}
for n in ['library','billing']:
 c=sqlite3.connect('file:/'+n+'/'+n+'.db?mode=ro',uri=True)
 tables=['books','users','borrow_records'] if n=='library' else ['invoices','payments']
 rows={t:c.execute('select * from '+t+' order by 1').fetchall() for t in tables}
 result[n]={'hash':hashlib.sha256(json.dumps(rows,sort_keys=True).encode()).hexdigest(),'counts':{t:c.execute('select count(*) from '+t).fetchone()[0] for t in tables},'integrity':c.execute('pragma integrity_check').fetchone()[0],'fk':c.execute('pragma foreign_key_check').fetchall()}
 assert result[n]['integrity']=='ok' and not result[n]['fk']
 # Verify live online backup as well, including committed WAL contents.
 snapshot=sqlite3.connect(':memory:');c.backup(snapshot)
 copied={t:snapshot.execute('select * from '+t+' order by 1').fetchall() for t in tables}
 result[n]['online_backup_hash']=hashlib.sha256(json.dumps(copied,sort_keys=True).encode()).hexdigest()
 result[n]['online_backup_integrity']=snapshot.execute('pragma integrity_check').fetchone()[0]
 assert result[n]['online_backup_hash']==result[n]['hash'] and result[n]['online_backup_integrity']=='ok'
 snapshot.close();c.close()
print(json.dumps(result))
"""
        integrity=json.loads(run('docker','run','--rm','--network','none','--user','0',*mounts,'--entrypoint','python',manifest['images']['library'],'-c',code))
        assert all(integrity[n]['hash']==expected[n] for n in expected), 'Restored business rows differ'
        result=dict(business_rows_match=True, total_seconds=time.monotonic()-overall_start, project=project,backup=str(backup),checks=checks,integrity=integrity,
                    seconds=time.monotonic()-start,volumes=volumes,completed=True)
        atomic_json(directory/'result.json',result)
        print(json.dumps(result))
        return result
    finally:
        run(*command,'stop','-t','30')


if __name__ == '__main__':
    parser=argparse.ArgumentParser()
    parser.add_argument('backup')
    parser.add_argument('--project',required=True)
    parser.add_argument('--port',type=int,default=16250)
    args=parser.parse_args()
    drill(args.backup,args.project,args.port)
