from app import create_app as make_app
from backend.database import get_db_connection


def create_app(config):
    # These tests isolate auth/ownership. test_csrf.py covers the production CSRF path.
    return make_app({'CSRF_ENABLED': False, **config})


def signup(client, email):
    return client.post('/register', data={'email': email, 'password': 'Test-password-123'})


def test_accounts_ownership_csrf_and_logout(tmp_path):
    app = create_app({'TESTING': True, 'DATABASE': str(tmp_path/'auth.db')})
    alice, bob = app.test_client(), app.test_client()
    assert alice.get('/my-loans').status_code == 302
    assert alice.get('/api/loans/123456').status_code == 401
    assert signup(alice, 'alice@example.test').status_code == 302
    assert signup(bob, 'bob@example.test').status_code == 302
    with alice.session_transaction() as s:
        alice_id = s['patron_id']
    with bob.session_transaction() as s:
        bob_id = s['patron_id']
    assert alice_id != bob_id and alice_id != '123456'
    assert alice.post('/api/loans', json={'book_id': 1}, headers={'Origin':'https://other.invalid'}).status_code == 403
    response = alice.post('/api/loans', json={'patron_id': bob_id, 'book_id': 1})
    assert response.status_code == 200
    with app.app_context():
        conn = get_db_connection()
        row = conn.execute('SELECT * FROM borrow_records WHERE patron_id=?',(alice_id,)).fetchone()
        assert row and row['book_id'] == 1
        loan_id = row['id']
        user = conn.execute('SELECT * FROM users WHERE patron_id=?',(alice_id,)).fetchone()
        assert user['password_hash'] != 'Test-password-123'
        assert user['role'] == 'member'
        conn.close()
    assert bob.get(f'/api/loans/{alice_id}').status_code == 403
    assert bob.get(f'/api/billing/loans/{loan_id}').status_code == 404
    assert bob.get(f'/billing-service/api/invoices/{loan_id}').status_code == 404
    assert bob.get(f'/billing-service/api/members/{alice_id}/invoices').status_code == 403
    assert alice.get(f'/billing-service/api/audit/loans/{loan_id}').status_code == 403
    assert alice.post(f'/billing-service/api/invoices/{loan_id}/adjustments', json={}).status_code == 403
    assert alice.get('/my-loans').status_code == 200
    assert alice.post('/logout').status_code == 302
    assert alice.get('/my-loans').status_code == 302
    assert alice.post('/login', data={'email':'alice@example.test','password':'wrong'}).status_code == 400
    assert alice.post('/login', data={'email':'ALICE@example.test','password':'Test-password-123'}).status_code == 302
    guest = app.test_client()
    assert signup(guest, 'Alice@example.test').status_code == 400
    assert guest.get(f'/api/billing/loans/{loan_id}',headers={'X-Service-Token':app.config['BILLING_SERVICE_TOKEN']}).status_code == 200


def test_browser_signup_borrow_and_logout(app, page, live_url):
    app.config['AUTH_REQUIRED'] = True
    app.config['CSRF_ENABLED'] = True
    page.goto(live_url+'/register')
    page.get_by_label('ID', exact=True).fill('browser@example.test')
    page.get_by_label('Password', exact=True).fill('Browser-password-123')
    page.get_by_role('button',name='Create account',exact=True).click()
    page.wait_for_url('**/catalog')
    from playwright.sync_api import expect
    book = page.get_by_role('article', name='The Great Gatsby', exact=True)
    book.get_by_role('button', name='Borrow', exact=True).click()
    expect(book).to_contain_text('Available · 2 copies')
    page.get_by_role('link',name='My loans',exact=True).click()
    expect(page.locator('#active-loans article')).to_contain_text('The Great Gatsby')
    page.get_by_role('button', name='Return book', exact=True).click()
    expect(page.locator('#active-loans article')).to_have_count(0)
    page.get_by_role('button',name='Log out',exact=True).click()
    page.get_by_role('link',name='My loans',exact=True).click()
    page.wait_for_url('**/login')


def test_short_credentials_only_in_local_mode(tmp_path):
    app = create_app({'TESTING': True, 'DATABASE': str(tmp_path/'short.db')})
    client = app.test_client()
    def register():
        return client.post('/register', data={'username':'1','password':'1'})
    assert register().status_code == 400
    app.config['LOCAL_TEST_AUTH'] = True
    assert register().status_code == 302
    with app.app_context():
        conn = get_db_connection()
        user = conn.execute("SELECT password, password_hash FROM users WHERE email='1'").fetchone()
        conn.close()
    assert user['password'] is None and user['password_hash'].startswith('pbkdf2:sha256:')
    client.post('/logout')
    assert client.post('/login', data={'username':'1','password':'1'}).status_code == 302
    client.post('/logout')
    app.config['LOCAL_TEST_AUTH'] = False
    assert client.post('/login', data={'username':'1','password':'1'}).status_code == 400


def test_returned_history_ownership_and_dates(tmp_path):
    app=create_app({'TESTING':True,'DATABASE':str(tmp_path/'history.db')})
    client=app.test_client()
    signup(client,'history@example.test')
    with client.session_transaction() as s:
        patron=s['patron_id']
    with app.app_context():
        conn=get_db_connection()
        conn.executemany('INSERT INTO borrow_records(patron_id,book_id,borrow_date,due_date,return_date) VALUES(?,?,?,?,?)',[
            (patron,1,'2026-11-20T12:00:00','2026-12-04','2026-11-23T12:00:00'),
            (patron,1,'2026-11-24T01:00:00+00:00','2026-12-07','2026-11-24T03:00:00+00:00'),
            (patron,2,'2026-11-24','2026-12-08',None)])
        conn.commit();conn.close()
    rows=client.get(f'/api/billing/members/{patron}/history').json['loans']
    assert len(rows)==2
    assert sorted(r['days_borrowed'] for r in rows)==[0,3]
    assert all(r['return_date']=='2026-11-23' for r in rows)
    assert client.get('/api/billing/members/123456/history').status_code==403


def test_database_session_without_signing_key(tmp_path):
    app=create_app({'TESTING':True,'DATABASE':str(tmp_path/'sessions.db')})
    assert not app.secret_key
    assert not (tmp_path/'.library-session-secret').exists()
    client=app.test_client()
    signup(client,'session@example.test')
    old_cookie=client.get_cookie('session').value
    assert client.get('/my-loans').status_code==200
    client.post('/logout')
    client.set_cookie('session',old_cookie)
    assert client.get('/my-loans').status_code==302
    client.set_cookie('session','a'*64)
    assert client.get('/my-loans').status_code==302


def test_legacy_plaintext_passwords_are_hashed_at_startup(tmp_path):
    from werkzeug.security import check_password_hash
    app = create_app({'TESTING': True, 'DATABASE': str(tmp_path/'legacy.db')})
    with app.app_context():
        conn = get_db_connection()
        conn.execute("INSERT INTO users(email,password_hash,password,patron_id) VALUES('old','', 'old-password-1', '777777')")
        conn.commit()
        conn.close()
    app = create_app({'TESTING': True, 'DATABASE': str(tmp_path/'legacy.db')})
    with app.app_context():
        conn = get_db_connection()
        row = conn.execute("SELECT password, password_hash FROM users WHERE email='old'").fetchone()
        conn.close()
    assert row['password'] is None and check_password_hash(row['password_hash'], 'old-password-1')
    assert app.test_client().post('/login', data={'username': 'old', 'password': 'old-password-1'}).status_code == 302


def test_ownership_uses_route_arguments_not_id_length(tmp_path):
    app = create_app({'TESTING': True, 'DATABASE': str(tmp_path/'owner.db')})
    alice, bob = app.test_client(), app.test_client()
    signup(alice, 'alice@example.test')
    signup(bob, 'bob@example.test')
    with alice.session_transaction() as s:
        alice_id = s['patron_id']
    with app.app_context():
        conn = get_db_connection()
        # A six-digit loan ID must not be mistaken for a member ID.
        conn.execute("INSERT INTO borrow_records(id,patron_id,book_id,borrow_date,due_date,return_date) "
                     "VALUES(123457,?,1,'2026-11-01','2026-11-15','2026-11-18')", (alice_id,))
        conn.commit()
        conn.close()
    assert alice.get('/api/billing/loans/123457').status_code == 200
    assert bob.get('/api/billing/loans/123457').status_code == 404
    assert bob.get('/billing-service/api/loans/123457/quote').status_code == 404
    assert bob.get(f'/api/billing/members/{alice_id}/history').status_code == 403
    assert alice.get('/billing-service/api/reports/monthly?month=2026-12').status_code == 403
