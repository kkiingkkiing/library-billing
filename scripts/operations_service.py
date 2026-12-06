"""Local operations loop, intended to run once per minute via launchd.

Docker access is limited to the configured Compose project's three services.
No external notifications, volume deletion, DB restore, or forced kill occurs.
"""
import argparse
import datetime as dt
import fcntl
import json
import os
from pathlib import Path
import shutil
import subprocess
import time

ROOT = Path(__file__).resolve().parents[1]
SERVICES = ('library', 'library-reader', 'billing')


def run(*args, timeout=90):
    return subprocess.check_output(args, cwd=ROOT, text=True, stderr=subprocess.PIPE, timeout=timeout)


def atomic_json(path, value):
    tmp = path.with_suffix('.tmp')
    tmp.write_text(json.dumps(value, indent=2) + '\n')
    tmp.chmod(0o600)
    tmp.replace(path)


def emit(directory, event, **fields):
    path = directory/'events.jsonl'
    if path.exists() and path.stat().st_size > 5*1024*1024:
        for i in (2, 1):
            src = directory/f'events.jsonl.{i}'
            if src.exists():
                src.replace(directory/f'events.jsonl.{i+1}')
        path.replace(directory/'events.jsonl.1')
    row = dict(at=dt.datetime.now(dt.timezone.utc).isoformat(), event=event, **fields)
    with path.open('a') as file:
        file.write(json.dumps(row) + '\n')
    path.chmod(0o600)
    print(json.dumps(row), flush=True)


def request_record(line):
    # Accept only our two structured request formats, never persist raw log bodies.
    try:
        value = json.loads(line[line.index('{'):])
        if value.get('event') == 'request':
            status = value.get('status')
        elif value.get('Category') == 'Library.Billing' and value.get('Message', '').startswith('request '):
            status = value.get('State', {}).get('Status')
        else:
            return None
        return {'status': status} if isinstance(status, int) and 100 <= status <= 599 else None
    except (ValueError, TypeError, AttributeError):
        return None


class Operations:
    def __init__(self, project='project-lib', compose=None, directory=None):
        self.project = project
        self.compose = Path(compose or ROOT/'compose.yaml').resolve()
        self.directory = Path(directory or ROOT/'var/operations').resolve()
        self.backups = self.directory.parent/'backups'
        for path in (self.directory, self.backups):
            path.mkdir(parents=True, exist_ok=True, mode=0o700)
            path.chmod(0o700)
        self.state_file = self.directory/'state.json'
        self.state = json.loads(self.state_file.read_text()) if self.state_file.exists() else {}

    def containers(self):
        rows = {}
        for service in SERVICES:
            ids = run('docker', 'ps', '-a', '-q',
                      '--filter', 'label=com.docker.compose.project='+self.project,
                      '--filter', 'label=com.docker.compose.service='+service,
                      '--filter', 'label=com.docker.compose.oneoff=False').split()
            if len(ids) > 1:
                raise RuntimeError('Multiple containers for one service; automatic action refused')
            if not ids:
                continue
            item = json.loads(run('docker', 'inspect', ids[0]))[0]
            if item['Config']['Labels'].get('com.docker.compose.project') != self.project:
                raise RuntimeError('Project boundary mismatch')
            rows[service] = item
        return rows

    def request_log_probe(self, containers):
        until = dt.datetime.now(dt.timezone.utc)
        since = self.state.get('last_log_check') or (until-dt.timedelta(seconds=60)).isoformat()
        window = {}
        for name, container in containers.items():
            response = subprocess.run(['docker', 'logs', '--since', since, '--until', until.isoformat(),
                                       '--tail', '2000', container['Id']],
                                      cwd=ROOT, capture_output=True, text=True, timeout=15, check=True)
            records = []
            for line in (response.stdout+'\n'+response.stderr).splitlines():
                record = request_record(line)
                if record is not None:
                    records.append(record)
            window[name] = dict(requests=len(records), errors_5xx=sum(r['status']>=500 for r in records))
        self.state['last_log_check'] = until.isoformat()
        self.state['last_request_window'] = dict(since=since, until=until.isoformat(), services=window,
                                               max_lines_per_service=2000)
        errors = {name:v['errors_5xx'] for name,v in window.items() if v['errors_5xx']}
        if errors:
            emit(self.directory, 'request_error_alert', since=since, until=until.isoformat(), errors_by_service=errors)
        return sum(errors.values())

    def restart_data_available(self, name, container):
        database = 'billing' if name == 'billing' else 'library'
        script = f'test -s /data/{database}.db && test -r /data/{database}.db'
        if name != 'library-reader':
            script += f' && test -w /data/{database}.db && test -w /data'
        try:
            run('docker', 'exec', container['Id'], 'sh', '-c', script, timeout=10)
            return True
        except (subprocess.SubprocessError, OSError):
            return False

    def dependency_probe(self, containers):
        # Authenticated read-only C# -> reader path, no business data written.
        code = """import urllib.request,json,os
r=urllib.request.urlopen(urllib.request.Request('http://billing:8080/api/members/000000/unbilled',headers={'X-Service-Token':os.environ.get('BillingApiToken') or os.environ['BillingServiceToken'],'X-Request-ID':'operations-probe'}),timeout=8)
assert r.status==200 and isinstance(json.load(r),list)
print('ok')
"""
        return run('docker', 'exec', containers['library']['Id'], 'python', '-c', code, timeout=12).strip() == 'ok'

    def storage_probe(self, containers):
        # Execute as each service's own user; a root helper would mask permissions.
        result = {}
        for name in ('library', 'billing'):
            script = ('test -w /data/'+name+'.db && '
                      'probe=$(mktemp /data/.write-probe.XXXXXX) && '
                      "trap 'rm -f \"$probe\"' EXIT && "
                      'printf x > "$probe" && df -Pk /data | tail -1')
            free_kib = int(run('docker', 'exec', containers[name]['Id'], 'sh', '-c', script,
                               timeout=10).split()[3])
            result[name] = dict(writable=True, free_bytes=free_kib*1024)
            if free_kib*1024 < 1024**3:
                raise RuntimeError('Container data storage below 1 GiB')
        return result

    def backup(self, containers):
        if shutil.disk_usage(self.backups).free < 1024**3:
            raise RuntimeError('Less than 1 GiB available for backups')
        stamp = dt.datetime.now(dt.timezone.utc).strftime('%Y%m%dT%H%M%S%fZ')
        destination = self.backups/stamp
        destination.mkdir(mode=0o700)
        mounts = []
        for service in ('library', 'billing'):
            mount = next(m for m in containers[service]['Mounts'] if m['Destination'] == '/data')
            if mount['Type'] != 'volume':
                raise RuntimeError('Expected named data volume')
            mounts += ['--mount', f"type=volume,src={mount['Name']},dst=/{service},readonly"]
        # Billing snapshot first: committed invoices refer to loans already stored.
        # A later library snapshot can have unbilled returns, which are recoverable.
        code = """import sqlite3,json,os,hashlib
os.makedirs('/backup',exist_ok=True)
result={}
for name in ['billing','library']:
 src=sqlite3.connect('file:/'+name+'/'+name+'.db?mode=ro',uri=True,timeout=5)
 target='/backup/'+name+'.db';dst=sqlite3.connect(target);src.backup(dst);src.close()
 assert dst.execute('pragma integrity_check').fetchone()[0]=='ok'
 assert not dst.execute('pragma foreign_key_check').fetchall()
 dst.close();os.chmod(target,0o600)
 result[name]={'sha256':hashlib.sha256(open(target,'rb').read()).hexdigest(),'bytes':os.path.getsize(target),'uid':os.stat('/'+name+'/'+name+'.db').st_uid,'gid':os.stat('/'+name+'/'+name+'.db').st_gid}
b=sqlite3.connect('/backup/billing.db');b.execute("attach database '/backup/library.db' as library")
assert b.execute('select count(*) from invoices i left join library.borrow_records r on r.id=i.loan_id where r.id is null or r.patron_id<>i.patron_id').fetchone()[0]==0
print(json.dumps(result))
"""
        # Copy through Docker's archive API: no Desktop host bind permission needed.
        helper = run('docker', 'create', '--network', 'none', '--user', '0', *mounts,
                     '--entrypoint', 'python', containers['library']['Image'], '-c', code).strip()
        try:
            metadata = json.loads(run('docker', 'start', '-a', helper))
            run('docker', 'cp', helper+':/backup/.', str(destination))
            for path in destination.iterdir():
                path.chmod(0o600)
        finally:
            # Never force-remove a helper that might still be snapshotting.
            if json.loads(run('docker', 'inspect', helper))[0]['State']['Running'] is False:
                run('docker', 'rm', helper)
        metadata.update(project=self.project, created_at=stamp,
                        images={s:containers[s]['Image'] for s in SERVICES},
                        consistency='billing-first online snapshots; cross-reference checked; not a distributed transaction')
        atomic_json(destination/'manifest.json', metadata)
        self.state['last_backup'] = time.time()
        self.state['last_backup_path'] = str(destination)
        emit(self.directory, 'backup_completed', path=str(destination))
        return destination

    def tick(self, now=None, recover=True, force_backup=False):
        now = time.time() if now is None else now
        containers = self.containers()
        report = {}
        counters = self.state.setdefault('failures', {})
        actions = self.state.setdefault('recoveries', {})
        for name in SERVICES:
            c = containers.get(name)
            if c is None:
                report[name] = dict(status='missing', healthy=False)
                continue
            state = c['State']; health = state.get('Health', {}).get('Status', 'missing')
            report[name] = dict(status=state['Status'], health=health,
                                healthy=state['Running'] and health=='healthy',
                                restarts=c['RestartCount'], paused=state.get('Paused', False))
            # Never restart a deliberately stopped/paused container.
            eligible = state['Running'] and not state.get('Paused', False) and health=='unhealthy'
            counters[name] = counters.get(name, 0)+1 if eligible else 0
            history = [t for t in actions.get(name, []) if now-t<86400]
            actions[name] = history
            if recover and counters[name]>=3 and len(history)<3 and (not history or now-history[-1]>=900):
                if not self.restart_data_available(name, c):
                    emit(self.directory, 'recovery_blocked_data_unavailable', service=name)
                    continue
                history.append(now)
                atomic_json(self.state_file, self.state)  # persist budget before requesting recovery
                emit(self.directory, 'recovery_requested', service=name, policy='graceful-no-force')
                try:
                    run('docker', 'restart', '--timeout', '-1', c['Id'], timeout=90)
                    counters[name] = 0
                    emit(self.directory, 'recovery_command_completed', service=name)
                except subprocess.TimeoutExpired:
                    emit(self.directory, 'recovery_waiting_manual_attention', service=name)
        healthy = all(r['healthy'] for r in report.values())
        if healthy:
            try:
                healthy = self.dependency_probe(containers)
                report['dependency'] = dict(healthy=healthy)
            except (subprocess.SubprocessError, OSError):
                healthy = False
                report['dependency'] = dict(healthy=False)
        if healthy:
            try:
                self.state['storage'] = self.storage_probe(containers)
                report['storage'] = dict(healthy=True)
            except (subprocess.SubprocessError, OSError, RuntimeError, ValueError):
                healthy = False
                report['storage'] = dict(healthy=False)
        can_backup = healthy
        try:
            recent_errors = self.request_log_probe(containers)
            report['recent_requests'] = dict(healthy=recent_errors == 0, errors_5xx=recent_errors)
            healthy = healthy and recent_errors == 0
        except (subprocess.SubprocessError, OSError):
            report['recent_requests'] = dict(healthy=False, reason='log_probe_failed')
            healthy = False
        if report != self.state.get('last_report'):
            emit(self.directory, 'healthy' if healthy else 'health_alert', services=report)
        self.state['last_report'] = report
        if can_backup and (force_backup or now-self.state.get('last_backup',0)>=21600):
            try:
                self.backup(containers)
            except Exception as error:
                healthy = False
                emit(self.directory, 'backup_failed', error=type(error).__name__)
        self.state['last_check'] = now
        atomic_json(self.state_file, self.state)
        return healthy


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--project', default='project-lib')
    parser.add_argument('--compose')
    parser.add_argument('--directory')
    parser.add_argument('--backup-now', action='store_true')
    parser.add_argument('--observe-only', action='store_true')
    args = parser.parse_args()
    ops = Operations(args.project, args.compose, args.directory)
    with (ops.directory/'run.lock').open('w') as lock:
        try:
            fcntl.flock(lock, fcntl.LOCK_EX|fcntl.LOCK_NB)
        except BlockingIOError:
            raise SystemExit(0)
        try:
            ok = ops.tick(recover=not args.observe_only, force_backup=args.backup_now)
        except Exception as error:
            emit(ops.directory, 'operations_failed', error=type(error).__name__)
            raise SystemExit(1)
        raise SystemExit(0 if ok else 1)
