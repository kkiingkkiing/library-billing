"""Local health alarm for a supervisor/terminal; never sends external messages.

Exit 1 if a service is missing, stopped or unhealthy. Use --watch to keep polling;
only changed states are printed. Docker restart policy handles exited processes,
not unhealthy processes. No automatic destructive recovery is attempted here.
"""
import argparse
import json
from pathlib import Path
import subprocess
import time


def inspect_services():
    root = Path(__file__).resolve().parents[1]
    rows = {}
    for service in ('library', 'library-reader', 'billing'):
        ids = subprocess.check_output(['docker', 'compose', 'ps', '-a', '-q', service],
                                      cwd=root, text=True).split()
        if not ids:
            rows[service] = {'status': 'missing', 'healthy': False}
            continue
        item = json.loads(subprocess.check_output(['docker', 'inspect', ids[0]], text=True))[0]
        state = item['State']
        health = state.get('Health', {}).get('Status', 'missing')
        rows[service] = dict(status=state['Status'], health=health,
                             healthy=state['Running'] and health == 'healthy',
                             restarts=item['RestartCount'], oom_killed=state['OOMKilled'])
    return rows


if __name__ == '__main__':
    parser = argparse.ArgumentParser()
    parser.add_argument('--watch', action='store_true')
    args = parser.parse_args()
    previous = None
    while True:
        try:
            services = inspect_services()
            ok = all(s['healthy'] for s in services.values())
            report = dict(event='healthy' if ok else 'health_alert', services=services)
        except (subprocess.SubprocessError, OSError, ValueError):
            ok, report = False, dict(event='health_alert', error='Docker inspection failed')
        if report != previous:
            print(json.dumps(report), flush=True)
        if not args.watch:
            raise SystemExit(0 if ok else 1)
        previous = report
        time.sleep(15)
