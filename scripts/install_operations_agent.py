"""Install the per-user macOS monitor; leaves service data and backups untouched."""
import argparse
import os
from pathlib import Path
import plistlib
import shutil
import subprocess
from operations_service import ROOT

LABEL = 'com.project-lib.operations'


def install():
    runtime = Path.home()/'Library/Application Support/project-lib-operations'
    (runtime/'scripts').mkdir(parents=True, exist_ok=True, mode=0o700)
    runtime.chmod(0o700)
    shutil.copyfile(ROOT/'scripts/operations_service.py', runtime/'scripts/operations_service.py')
    (runtime/'scripts/operations_service.py').chmod(0o600)
    directory = runtime/'var/operations'
    directory.mkdir(parents=True, exist_ok=True, mode=0o700)
    directory.chmod(0o700)
    job = {
        'Label': LABEL,
        'ProgramArguments': ['/usr/bin/python3', str(runtime/'scripts/operations_service.py')],
        'WorkingDirectory': str(runtime),
        'EnvironmentVariables': {'PATH': '/usr/local/bin:/opt/homebrew/bin:/usr/bin:/bin:/usr/sbin:/sbin',
                                 'PYTHONDONTWRITEBYTECODE': '1'},
        'RunAtLoad': True, 'StartInterval': 60,
        'StandardOutPath': '/dev/null',
        'StandardErrorPath': str(directory/'launchd.stderr.log'),
    }
    staged = directory/(LABEL+'.plist')
    staged.write_bytes(plistlib.dumps(job)); staged.chmod(0o600)
    destination = Path.home()/'Library/LaunchAgents'/staged.name
    destination.parent.mkdir(parents=True, exist_ok=True)
    # Only replace this application's job; never boot out unrelated user jobs.
    domain = f'gui/{os.getuid()}'
    subprocess.run(['launchctl','bootout',domain+'/'+LABEL],capture_output=True)
    shutil.copyfile(staged,destination); destination.chmod(0o600)
    subprocess.run(['launchctl','bootstrap',domain,str(destination)],check=True)
    print('Installed', destination)


if __name__ == '__main__':
    argparse.ArgumentParser(description=__doc__).parse_args()
    install()
