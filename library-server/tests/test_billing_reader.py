import sqlite3
import pytest
from app import create_app
from backend.billing_reader import create_billing_reader
from backend.database import get_db_connection


def test_reader_auth_read_only_and_shared_commits(tmp_path):
    path = tmp_path / 'library.db'
    create_app({'TESTING': True, 'DATABASE': str(path)})
    reader = create_billing_reader({'TESTING': True, 'DATABASE': str(path),
                                    'BILLING_SERVICE_TOKEN': 'test-token'})
    client = reader.test_client()
    headers = {'X-Service-Token': 'test-token'}
    url = '/api/billing/loans/1'
    assert client.get(url).status_code == 401
    assert client.get(url, headers={'X-Service-Token': 'wrong'}).status_code == 401
    assert client.get(url, headers=headers).json['id'] == 1
    assert client.post(url, headers=headers).status_code == 405
    for path_url in ['/catalog', '/register', '/billing-service/api/invoices/1']:
        assert client.get(path_url, headers=headers).status_code == 404
    assert 'Set-Cookie' not in client.get(url, headers=headers).headers
    with reader.app_context():
        with get_db_connection() as conn:
            with pytest.raises(sqlite3.OperationalError, match='readonly'):
                conn.execute('DELETE FROM books')
        conn.close()
    with sqlite3.connect(path) as conn:
        conn.execute("UPDATE borrow_records SET return_date='2026-11-24' WHERE id=1")
    assert client.get(url, headers=headers).json['returned_date'] == '2026-11-24'
    assert len(client.get('/api/billing/members/123456/returned', headers=headers).json) == 1
    assert len(client.get('/api/billing/returned-loans', headers=headers).json) == 1


def test_reader_never_creates_missing_database(tmp_path):
    path = tmp_path / 'missing.db'
    app = create_billing_reader({'TESTING': True, 'DATABASE': str(path),
                                 'BILLING_SERVICE_TOKEN': 'test-token'})
    assert not path.exists()
    assert app.test_client().get('/api/billing/loans/1',
                                headers={'X-Service-Token': 'test-token'}).status_code == 503
    assert not path.exists()


def test_reader_requires_service_key(monkeypatch):
    monkeypatch.delenv('BillingServiceToken', raising=False)
    monkeypatch.delenv('LibraryReadToken', raising=False)
    with pytest.raises(RuntimeError, match='LibraryReadToken'):
        create_billing_reader()


def test_reader_rejects_billing_api_credential(tmp_path):
    path = tmp_path / 'library.db'
    create_app({'TESTING': True, 'DATABASE': str(path)})
    reader = create_billing_reader({'TESTING': True, 'DATABASE': str(path), 'LIBRARY_READ_TOKEN': 'read-token'})
    client = reader.test_client()
    assert client.get('/api/billing/loans/1', headers={'X-Service-Token': 'api-token'}).status_code == 401
    assert client.get('/api/billing/loans/1', headers={'X-Service-Token': 'read-token'}).status_code == 200
