from app import create_app


def test_health_has_no_cookie_or_database_writes(tmp_path):
    path = tmp_path / 'health.db'
    app = create_app({'TESTING': True, 'DATABASE': str(path)})
    before = path.read_bytes()
    response = app.test_client().get('/health')
    assert response.status_code == 200
    assert response.json == {'status': 'ok'}
    assert 'Set-Cookie' not in response.headers
    assert path.read_bytes() == before


def test_correlation_preserved_and_invalid_id_replaced(tmp_path, caplog):
    app = create_app({'TESTING': True, 'DATABASE': str(tmp_path/'trace.db')})
    client = app.test_client()
    response = client.get('/api/loans/123456', headers={'X-Request-ID': 'trace_test-1'})
    assert response.status_code == 401
    assert response.headers['X-Request-ID'] == 'trace_test-1'
    assert 'trace_test-1' in caplog.text
    assert '"status": 401' in caplog.text
    response = client.get('/catalog', headers={'X-Request-ID': 'x'*65})
    assert len(response.headers['X-Request-ID']) == 32
