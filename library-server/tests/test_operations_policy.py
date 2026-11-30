import importlib.util
import json
import pytest
from pathlib import Path

spec=importlib.util.spec_from_file_location('ops_service', Path(__file__).resolve().parents[2]/'scripts/operations_service.py')
ops=importlib.util.module_from_spec(spec)
spec.loader.exec_module(ops)


@pytest.fixture(autouse=True)
def isolate_docker_logs(monkeypatch):
    monkeypatch.setattr(ops.Operations, 'request_log_probe', lambda *args: 0)


def test_recovery_budget_manual_stop_and_backup_failure(tmp_path, monkeypatch):
    service=ops.Operations(directory=tmp_path/'operations')
    rows={name:{'Id':name,'State':{'Running':True,'Status':'running','Health':{'Status':'unhealthy'}},'RestartCount':0} for name in ops.SERVICES}
    rows['library']['State'].update(Running=False,Status='exited')
    rows['billing']['State']['Paused']=True
    monkeypatch.setattr(service,'containers',lambda:rows)
    calls=[]
    monkeypatch.setattr(ops,'run',lambda *a,**k:calls.append(a) or '')
    for n in range(3):
        assert not service.tick(now=10000+n*60)
    assert [c for c in calls if c[:2]==('docker','restart')]==[('docker','restart','--timeout','-1','library-reader')]
    for n in range(10):service.tick(now=10200+n*60)
    assert len([c for c in calls if c[:2]==('docker','restart')])==1  # cooldown
    assert json.loads(service.state_file.read_text())['recoveries']['library-reader']


def test_dependency_failure_does_not_restart_healthy_services(tmp_path, monkeypatch):
    service=ops.Operations(directory=tmp_path/'operations')
    rows={name:{'Id':name,'State':{'Running':True,'Status':'running','Health':{'Status':'healthy'}},'RestartCount':0} for name in ops.SERVICES}
    monkeypatch.setattr(service,'containers',lambda:rows)
    monkeypatch.setattr(service,'dependency_probe',lambda _:False)
    monkeypatch.setattr(ops,'run',lambda *a,**k: (_ for _ in ()).throw(AssertionError('unexpected restart')))
    for n in range(5):assert not service.tick(now=10000+n*60)


def test_backup_failure_is_reported_and_not_marked_success(tmp_path, monkeypatch):
    service=ops.Operations(directory=tmp_path/'operations')
    rows={name:{'Id':name,'State':{'Running':True,'Status':'running','Health':{'Status':'healthy'}},'RestartCount':0} for name in ops.SERVICES}
    monkeypatch.setattr(service,'containers',lambda:rows)
    monkeypatch.setattr(service,'dependency_probe',lambda _:True)
    monkeypatch.setattr(service,'storage_probe',lambda _: {})
    monkeypatch.setattr(service,'backup',lambda _: (_ for _ in ()).throw(OSError('simulated full disk')))
    assert not service.tick(now=30000)
    assert 'last_backup' not in service.state
    assert 'backup_failed' in (service.directory/'events.jsonl').read_text()


def test_storage_failure_prevents_backup_without_restarting(tmp_path, monkeypatch):
    service=ops.Operations(directory=tmp_path/'operations')
    rows={name:{'Id':name,'State':{'Running':True,'Status':'running','Health':{'Status':'healthy'}},'RestartCount':0} for name in ops.SERVICES}
    monkeypatch.setattr(service,'containers',lambda:rows)
    monkeypatch.setattr(service,'dependency_probe',lambda _:True)
    monkeypatch.setattr(service,'storage_probe',lambda _: (_ for _ in ()).throw(RuntimeError('low disk')))
    monkeypatch.setattr(service,'backup',lambda _: (_ for _ in ()).throw(AssertionError('unexpected backup')))
    assert not service.tick(now=30000)
    assert service.state['last_report']['storage']=={'healthy':False}
    assert not any(service.state['recoveries'].values())


def test_missing_database_blocks_recovery_without_spending_budget(tmp_path, monkeypatch):
    service=ops.Operations(directory=tmp_path/'operations')
    rows={name:{'Id':name,'State':{'Running':True,'Status':'running','Health':{'Status':'unhealthy'}},'RestartCount':0} for name in ops.SERVICES}
    monkeypatch.setattr(service,'containers',lambda:rows)
    monkeypatch.setattr(service,'restart_data_available',lambda *args:False)
    monkeypatch.setattr(ops,'run',lambda *a,**k: (_ for _ in ()).throw(AssertionError('unexpected restart')))
    for n in range(4):assert not service.tick(now=30000+n*60)
    assert not any(service.state['recoveries'].values())
    assert 'recovery_blocked_data_unavailable' in (service.directory/'events.jsonl').read_text()


def test_request_log_formats_exclude_upstream_and_unstructured_text():
    flask='[date] ERROR in operations: '+json.dumps({'event':'request','status':502,'request_id':'id'})
    dotnet=json.dumps({'Category':'Library.Billing','Message':'request request_id=id status=503','State':{'Status':503}})
    upstream=json.dumps({'Category':'Library.Billing.LibraryHttpHandler','Message':'upstream status=0','State':{'Status':0}})
    assert ops.request_record(flask)=={'status':502}
    assert ops.request_record(dotnet)=={'status':503}
    assert ops.request_record(upstream) is None
    assert ops.request_record('not json') is None
    assert ops.request_record('[1]') is None
