import re
from app import create_app


def test_session_bound_csrf_for_login_forms_and_json(tmp_path):
    app = create_app({'TESTING': True, 'DATABASE': str(tmp_path/'csrf.db')})
    client = app.test_client()
    assert client.post('/register', data={'username': 'csrf-reader', 'password': 'safe-test-password'}).status_code == 403
    html = client.get('/register').get_data(as_text=True)
    token = re.search(r'name="csrf_token" value="([^"]+)"', html)[1]
    assert client.post('/register', data={'username': 'csrf-reader', 'password': 'safe-test-password', 'csrf_token': token}).status_code == 302
    # Signing in rotates the session, so the anonymous form token cannot authorize writes.
    assert client.post('/api/loans', json={'book_id': 1}, headers={'X-CSRF-Token': token}).status_code == 403
    html = client.get('/my-loans').get_data(as_text=True)
    token = re.search(r'name="csrf-token" content="([^"]+)"', html)[1]
    assert client.post('/api/loans', json={'book_id': 1}).status_code == 403
    assert client.post('/api/loans', json={'book_id': 1}, headers={'X-CSRF-Token': token}).status_code == 200
    assert client.post('/logout', data={'csrf_token': token}).status_code == 302


def test_health_does_not_recreate_missing_database(tmp_path):
    path = tmp_path/'health.db'
    app = create_app({'TESTING': True, 'DATABASE': str(path)})
    path.unlink()
    assert app.test_client().get('/health').status_code == 503
    assert not path.exists()
    client = app.test_client()
    client.set_cookie('session', 'a'*64)
    assert client.get('/health').status_code == 503
    assert not path.exists()
