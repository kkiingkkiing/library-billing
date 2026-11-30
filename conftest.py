import threading
import pytest
from werkzeug.serving import make_server
from app import create_app


@pytest.fixture
def app(tmp_path):
    return create_app({'TESTING': True, 'AUTH_REQUIRED': False, 'CSRF_ENABLED': False, 'DATABASE': str(tmp_path / 'test.db')})


@pytest.fixture
def client(app):
    return app.test_client()


@pytest.fixture
def live_url(app):
    yield from serve(app)


def serve(app):
    server = make_server('127.0.0.1', 0, app, threaded=True)
    thread = threading.Thread(target=server.serve_forever, daemon=True)
    thread.start()
    yield f'http://127.0.0.1:{server.server_port}'
    server.shutdown()
    thread.join()


@pytest.fixture
def page():
    from playwright.sync_api import sync_playwright
    with sync_playwright() as p:
        browser = p.chromium.launch()
        page = browser.new_page()
        yield page
        browser.close()
