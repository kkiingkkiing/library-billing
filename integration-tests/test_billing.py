import json
import os
from pathlib import Path
import subprocess
import time
from urllib.request import Request, urlopen
from urllib.error import HTTPError
import pytest
import uuid
from concurrent.futures import ThreadPoolExecutor

from backend.database import get_db_connection


def test_real_dotnet_integration(app, live_url, tmp_path):
    root = Path(__file__).resolve().parents[1]
    local_sdk = root / '.tools/dotnet/dotnet'
    dotnet = str(local_sdk) if local_sdk.is_file() else 'dotnet'
    if not (root / 'billing-server/Library.Billing/bin/Debug/net10.0/Library.Billing.dll').exists():
        message = 'Build billing-server/Library.Billing before running the integration test.'
        if os.environ.get('CI'):
            pytest.fail(message)  # never let CI pass by silently skipping the real C# integration
        pytest.skip(message)
    with app.app_context():
        conn = get_db_connection()
        conn.execute("UPDATE borrow_records SET due_date='2026-11-20T12:00:00', return_date='2026-11-23T12:00:00' WHERE id=1")
        conn.commit()
        conn.close()
    env = dict(os.environ, LibraryBaseUrl=live_url, BillingServiceToken=app.config['BILLING_SERVICE_TOKEN'],
               ASPNETCORE_CONTENTROOT=str(root / 'billing-server/Library.Billing'),
               BillingDatabase=str(tmp_path / 'billing.db'),
               ASPNETCORE_URLS='http://127.0.0.1:0')
    log_path = tmp_path / 'billing.log'
    with log_path.open('w') as log:
        process = subprocess.Popen([
            dotnet,
            str(root / 'billing-server/Library.Billing/bin/Debug/net10.0/Library.Billing.dll')],
            env=env, stdout=log, stderr=log)
        try:
            import re
            for _ in range(100):
                match = re.search(r'Now listening on: (http://127\.0\.0\.1:\d+)', log_path.read_text())
                if match:
                    base = match[1]
                    break
                assert process.poll() is None, log_path.read_text()
                time.sleep(0.1)
            else:
                raise AssertionError(log_path.read_text())

            def call(path, method='GET', body=None):
                try:
                    request = Request(base + path, method=method,
                                      data=json.dumps(body).encode() if body is not None else None,
                                      headers={'Content-Type': 'application/json', 'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']})
                    with urlopen(request, timeout=10) as response:
                        return response.status, json.load(response)
                except HTTPError as error:
                    return error.code, None

            status, invoice = call('/api/invoices/1', 'POST')
            assert status == 200 and invoice['amount'] == 1.5
            assert call('/api/invoices/1', 'POST') == (200, invoice)
            assert call('/api/invoices/1') == (200, invoice)
            assert call('/api/invoices/999', 'POST')[0] == 404
            with app.app_context():
                conn = get_db_connection()
                conn.execute("INSERT INTO borrow_records(patron_id,book_id,borrow_date,due_date) VALUES('654321',1,'2026-11-01','2026-11-15')")
                conn.commit()
                conn.close()
            assert call('/api/invoices/2', 'POST')[0] == 409
            assert call('/api/members/123456/invoices')[1][0]['status'] == 'unpaid'
            assert call('/api/members/654321/invoices') == (200, [])
            assert call('/api/members/invalid/invoices')[0] == 400
            request_id = str(uuid.uuid4())
            body = dict(requestId=request_id, amount=1.5, currency='USD')
            # Discard the first success response to simulate the caller not receiving it.
            call('/api/invoices/1/payments', 'POST', body)
            retry = call('/api/invoices/1/payments', 'POST', body)
            assert retry[0] == 200
            assert call('/api/payments/' + request_id) == retry
            assert call('/api/invoices/1/details')[1]['balance'] == 0
            assert call('/api/invoices/1/payments', 'POST', dict(body, amount=2))[0] == 409
            assert call('/api/invoices/1/payments', 'POST', dict(body, requestId=str(uuid.uuid4())))[0] == 409
            assert call('/api/invoices/1/payments', 'POST', dict(body, amount=1.505))[0] == 400
            assert call('/api/invoices/1/payments', 'POST', {'amount': 1.5})[0] == 400
            assert call('/api/invoices/1/payments', 'POST', [1, 2])[0] == 400
            assert call('/api/invoices/1/payments', 'POST')[0] == 400
            with app.app_context():
                conn = get_db_connection()
                conn.execute("UPDATE borrow_records SET return_date='2026-11-18' WHERE id=2")
                conn.commit()
                conn.close()
            # Return was stored independently while no invoice existed; recover it later.
            assert call('/api/members/654321/unbilled')[1][0]['id'] == 2
            assert call('/api/invoices/2', 'POST')[0] == 200
            assert call('/api/members/654321/unbilled') == (200, [])
            with ThreadPoolExecutor(max_workers=8) as pool:
                results = list(pool.map(lambda _: call('/api/invoices/2/payments', 'POST',
                    dict(requestId=str(uuid.uuid4()), amount=1.5, currency='USD'))[0], range(8)))
            assert sorted(results) == [200] + [409] * 7
            with app.app_context():
                conn = get_db_connection()
                conn.execute("INSERT INTO borrow_records(patron_id,book_id,borrow_date,due_date,return_date) VALUES('654321',1,'2026-11-01','broken','2026-11-03')")
                conn.commit()
                conn.close()
            assert call('/api/invoices/3', 'POST')[0] == 502
            assert call('/api/invoices/3')[0] == 404
        finally:
            process.terminate()
            process.wait(timeout=10)


@pytest.fixture
def billing_url(app, live_url, tmp_path):
    yield from start_billing(app, live_url, tmp_path, BillingServiceToken=app.config['BILLING_SERVICE_TOKEN'])


def start_billing(app, live_url, tmp_path, **tokens):
    root = Path(__file__).resolve().parents[1]
    local_sdk = root / '.tools/dotnet/dotnet'
    dotnet = str(local_sdk) if local_sdk.is_file() else 'dotnet'
    with app.app_context():
        conn = get_db_connection()
        conn.execute("UPDATE borrow_records SET due_date='2026-11-20', return_date='2026-11-23' WHERE id=1")
        conn.commit()
        conn.close()
    env = dict(os.environ, LibraryBaseUrl=live_url, **tokens,
               BillingDatabase=str(tmp_path / 'ui-billing.db'),
               ASPNETCORE_CONTENTROOT=str(root / 'billing-server/Library.Billing'),
               ASPNETCORE_URLS='http://127.0.0.1:0')
    log_path = tmp_path / 'ui-billing.log'
    with log_path.open('w') as log:
        process = subprocess.Popen([dotnet,
            str(root / 'billing-server/Library.Billing/bin/Debug/net10.0/Library.Billing.dll')],
            env=env, stdout=log, stderr=log)
        try:
            import re
            for _ in range(100):
                match = re.search(r'Now listening on: (http://127\.0\.0\.1:\d+)', log_path.read_text())
                if match:
                    yield match[1]
                    break
                assert process.poll() is None, log_path.read_text()
                time.sleep(0.1)
            else:
                raise AssertionError(log_path.read_text())
        finally:
            process.terminate()
            process.wait(timeout=10)


def test_billing_upstream_failures(app, billing_url, monkeypatch):
    def create_invoice():
        try:
            with urlopen(Request(billing_url + '/api/invoices/1', method='POST', headers={'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']}), timeout=10) as response:
                return response.status
        except HTTPError as error:
            return error.code

    responses = [
        ({'error': 'maintenance'}, 503),
        ([], 200),
        ({'id': 1, 'patron_id': 'bad', 'due_date': '2026-11-20', 'returned_date': '2026-11-23'}, 200),
        ({'id': 1, 'patron_id': '123456', 'due_date': '2026-11-20', 'returned_date': 'bad'}, 200),
    ]
    for payload, status in responses:
        monkeypatch.setitem(app.view_functions, 'api.billing_loan', lambda loan_id: (payload, status))
        assert create_invoice() == 502
    monkeypatch.setitem(app.view_functions, 'api.billing_loan',
        lambda loan_id: app.response_class('{broken', mimetype='application/json'))
    assert create_invoice() == 502

    def slow_loan(loan_id):
        time.sleep(5.5)
        return {'id': loan_id}
    monkeypatch.setitem(app.view_functions, 'api.billing_loan', slow_loan)
    assert create_invoice() == 504
    with urlopen(Request(billing_url + '/api/members/123456/invoices', headers={'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']})) as response:
        assert json.load(response) == []


def test_admin_review_and_issue_invoice(page, billing_url):
    from playwright.sync_api import expect
    page.goto(billing_url)
    assert page.request.post(billing_url, form={"loan": "1"}, headers={"Origin": "https://other.invalid"}).status == 400
    assert page.request.get(billing_url, headers={"Host": "untrusted.example"}).status == 403
    page.get_by_role('button', name='Review fee').click()
    expect(page.get_by_text('1.50 USD')).to_be_visible()
    page.get_by_role('button', name='Create invoice').click()
    expect(page.get_by_role('status')).to_have_text('Invoice issued for loan #1.')
    page.reload()
    expect(page.get_by_role('status')).to_be_visible()
    expect(page.get_by_role('button', name='Create invoice')).to_have_count(0)


def test_quote_read_only_and_returned_freeze(billing_url, app):
    def quote(date):
        with urlopen(Request(billing_url + '/api/loans/1/quote?asOf=' + date, headers={'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']})) as response:
            return json.load(response)
    assert quote('2027-01-01')['amount'] == 1.5
    with app.app_context():
        conn = get_db_connection()
        conn.execute('UPDATE borrow_records SET return_date=NULL WHERE id=1')
        conn.commit()
        conn.close()
    assert quote('2026-11-20')['amount'] == 0
    assert quote('2026-11-21')['amount'] == .5
    assert quote('2027-01-01')['amount'] == 20
    with pytest.raises(HTTPError) as error:
        quote('invalid')
    assert error.value.code == 400
    with urlopen(Request(billing_url + '/api/members/123456/invoices', headers={'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']})) as response:
        assert json.load(response) == []


def test_authenticated_billing_bridge(app, billing_url):
    from werkzeug.security import generate_password_hash
    app.config.update(AUTH_REQUIRED=True, BILLING_BASE_URL=billing_url)
    with app.app_context():
        conn = get_db_connection()
        conn.execute('INSERT INTO users(email,password_hash,patron_id) VALUES(?,?,?)',
                     ('billing@example.test', generate_password_hash('Billing-password-123', method='pbkdf2:sha256:600000'), '123456'))
        user_id = conn.execute('SELECT id FROM users WHERE patron_id=?', ('123456',)).fetchone()[0]
        conn.commit()
        conn.close()
    client = app.test_client()
    with client.session_transaction() as session:
        session['user_id'] = user_id
    invoice = client.post('/billing-service/api/invoices/1', json={})
    assert invoice.status_code == 200 and invoice.json['amount'] == 1.5
    request_id = str(uuid.uuid4())
    paid = client.post('/billing-service/api/invoices/1/payments',
                       json={'requestId':request_id, 'amount':1.5, 'currency':'USD'})
    assert paid.status_code == 200
    assert client.get('/billing-service/api/payments/'+request_id).status_code == 200
    assert client.get('/billing-service/api/members/654321/invoices').status_code == 403
    with pytest.raises(HTTPError) as error:
        urlopen(billing_url+'/api/invoices/1')
    assert error.value.code == 401


def test_sample_workspace_on_time_and_paid(page, app, live_url, billing_url):
    from playwright.sync_api import expect
    app.config.update(AUTH_REQUIRED=True, DEMO_CLOCK=True, BILLING_BASE_URL=billing_url)
    page.goto(live_url + '/register')
    page.locator('[name=username]').fill('demo-reader')
    page.locator('[name=password]').fill('sample-passphrase')
    page.locator('button[type=submit], form button').last.click()
    page.goto(live_url + '/billing-demo')
    def click(name):
        page.get_by_role('button', name=name, exact=True).click()
    def amount(label, value):
        expect(page.locator('dl div').filter(has=page.get_by_text(label, exact=True)).locator('dd')).to_have_text(value)
    click('Start sample loan')
    click('Due date')
    amount('Estimated fee', '$0.00')
    amount('Final invoice', '—')
    click('Return & finalize invoice')
    expect(page.get_by_text('No payment required')).to_be_visible()
    amount('Final invoice', '$0.00')
    click('Start another sample')
    click('1 day late')
    amount('Estimated fee', '$0.50')
    click('3 days late')
    amount('Estimated fee', '$1.50')
    click('Return & finalize invoice')
    click('Due date')
    amount('Final invoice', '$1.50')
    amount('Remaining balance', '$1.50')
    click('Pay in full (demo)')
    page.reload()
    expect(page.get_by_text('Paid', exact=True)).to_be_visible()
    amount('Remaining balance', '$0.00')
    amount('Final invoice', '$1.50')


def test_calculator_reports_library_outage(page, billing_url, app, monkeypatch):
    from playwright.sync_api import expect
    monkeypatch.setitem(app.view_functions, 'api.returned_loan_list', lambda: ('Unavailable', 503))
    response = page.goto(billing_url)
    assert response.status == 502
    expect(page.get_by_role('alert')).to_contain_text('Cannot read data from the library')
    expect(page.get_by_text('No returned loans yet.')).to_have_count(0)


def test_rate_limit_correlation_and_diagnostics(app, billing_url, monkeypatch):
    from flask import request
    observed = []
    def limited(**kwargs):
        observed.append(request.headers.get('X-Request-ID'))
        return {'error': 'limited'}, 429, {'Retry-After': '2'}
    monkeypatch.setitem(app.view_functions, 'api.billing_loan', limited)
    monkeypatch.setitem(app.view_functions, 'api.billing_returned_loans', limited)
    headers = {'X-Service-Token': app.config['BILLING_SERVICE_TOKEN'], 'X-Request-ID': 'reliability-test'}
    for path, method in [('/api/loans/1/quote', 'GET'), ('/api/invoices/1', 'POST'),
                         ('/api/members/123456/unbilled', 'GET')]:
        with pytest.raises(HTTPError) as error:
            urlopen(Request(billing_url+path, method=method, headers=headers))
        assert error.value.code == 429
        assert error.value.headers['Retry-After'] == '2'
        assert error.value.headers['X-Request-ID'] == 'reliability-test'
    assert observed == ['reliability-test']*3
    with pytest.raises(HTTPError) as error:
        urlopen(billing_url+'/api/diagnostics/runtime')
    assert error.value.code == 401
    with urlopen(Request(billing_url+'/api/diagnostics/runtime', headers=headers)) as response:
        metrics = json.load(response)
    assert metrics['managedBytes'] > 0 and metrics['gen0'] >= 0


def test_bridge_preserves_retry_after(app, billing_url, monkeypatch):
    app.config.update(BILLING_BASE_URL=billing_url, AUTH_REQUIRED=False)
    monkeypatch.setitem(app.view_functions, 'api.billing_loan',
        lambda loan_id: ({'error': 'limited'}, 429, {'Retry-After': '2'}))
    response = app.test_client().get('/billing-service/api/loans/1/quote',
                                     headers={'X-Request-ID': 'bridge-test'})
    assert response.status_code == 429
    assert response.headers['Retry-After'] == '2'
    assert response.headers['X-Request-ID'] == 'bridge-test'


def test_wal_busy_payment_recovery(app, billing_url, tmp_path):
    """An external writer must not block reads or cause duplicate retry payments."""
    import sqlite3
    headers = {'X-Service-Token': app.config['BILLING_SERVICE_TOKEN'],
               'Content-Type': 'application/json'}
    def call(path, method='GET', body=None):
        req = Request(billing_url + path, method=method, headers=headers,
                      data=json.dumps(body).encode() if body is not None else None)
        try:
            with urlopen(req, timeout=10) as response:
                return response.status, json.load(response), response.headers
        except HTTPError as error:
            return error.code, json.load(error), error.headers

    assert call('/api/invoices/1', 'POST')[0] == 200
    body = dict(requestId=str(uuid.uuid4()), amount=1.5, currency='USD')
    with sqlite3.connect(tmp_path / 'ui-billing.db') as writer:
        writer.execute('BEGIN IMMEDIATE')
        try:
            with ThreadPoolExecutor(max_workers=3) as pool:
                requests = [pool.submit(call, '/api/invoices/1/payments', 'POST', body) for _ in range(3)]
                assert call('/api/invoices/1/details')[1]['balance'] == 1.5
                assert call('/health')[0] == 200
                replies = [request.result() for request in requests]
            assert all(status == 503 and headers['Retry-After'] == '1' for status, _, headers in replies)
            assert writer.execute('SELECT COUNT(*) FROM payments').fetchone()[0] == 0
        finally:
            writer.rollback()
    # The read made while the database was locked is still recorded once the lock clears.
    assert any(e['action'] == 'read /api/invoices/{loanId:int}/details' and e['status'] == 200
               for e in call('/api/audit/loans/1')[1])
    first = call('/api/invoices/1/payments', 'POST', body)
    retry = call('/api/invoices/1/payments', 'POST', body)
    assert first[0] == retry[0] == 200 and first[1] == retry[1]
    assert call('/api/payments/' + body['requestId'])[1] == first[1]
    assert call('/api/invoices/1/details')[1]['balance'] == 0


def test_fee_uses_toronto_date_at_midnight(billing_url, app):
    """C# is the only fee calculator; returns near midnight follow the Toronto calendar date."""
    def quote_for_return(returned_at):
        with app.app_context():
            conn = get_db_connection()
            conn.execute('UPDATE borrow_records SET due_date=?, return_date=? WHERE id=1',
                         ('2026-11-20T12:00:00-05:00', returned_at))
            conn.commit()
            conn.close()
        with urlopen(Request(billing_url + '/api/loans/1/quote',
                             headers={'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']})) as response:
            return json.load(response)

    # 23:30 in Toronto on the due date is already the next day in UTC; no fee is owed.
    before = quote_for_return('2026-11-21T04:30:00+00:00')
    assert (before['assessedDate'], before['daysOverdue'], before['amount']) == ('2026-11-20', 0, 0)
    # 00:30 in Toronto the next day is one day overdue.
    after = quote_for_return('2026-11-21T05:30:00+00:00')
    assert (after['assessedDate'], after['daysOverdue'], after['amount']) == ('2026-11-21', 1, 0.5)


def test_audit_trail_records_actor_for_writes_and_reads(billing_url, app):
    def call(path, method='GET', body=None, actor='user:42:admin'):
        request = Request(billing_url + path, method=method,
                          data=json.dumps(body).encode() if body is not None else None,
                          headers={'Content-Type': 'application/json', 'X-Actor': actor,
                                   'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']})
        with urlopen(request, timeout=10) as response:
            return json.load(response)

    call('/api/invoices/1', 'POST', actor='user:7:member')
    assert call('/api/invoices/1/details')['issuedBy'] == 'user:7:member'
    request_id = str(uuid.uuid4())
    call('/api/invoices/1/payments', 'POST', dict(requestId=request_id, amount=1.5, currency='USD'), actor='user:7:member')
    call('/api/invoices/1', actor='not a valid actor')
    events = call('/api/audit/loans/1')
    summary = [(e['actor'], e['action']) for e in events]
    assert summary == [('user:7:member', 'invoice.issued'),
                       ('user:42:admin', 'read /api/invoices/{loanId:int}/details'),
                       ('user:7:member', 'payment.recorded'),
                       ('service:unidentified', 'read /api/invoices/{loanId:int}')]
    assert events[2]['requestId'] == request_id and events[1]['status'] == 200
    # Reading the audit trail is itself recorded.
    assert call('/api/audit/loans/1')[-1]['action'] == 'read /api/audit/loans/{loanId:int}'


def test_refund_is_appended_without_changing_payment(billing_url, app):
    def call(path, method='GET', body=None):
        request = Request(billing_url + path, method=method,
                          data=json.dumps(body).encode() if body is not None else None,
                          headers={'Content-Type': 'application/json', 'X-Actor': 'user:1:admin',
                                   'X-Service-Token': app.config['BILLING_SERVICE_TOKEN']})
        try:
            with urlopen(request, timeout=10) as response:
                return response.status, json.load(response)
        except HTTPError as error:
            return error.code, json.load(error)

    call('/api/invoices/1', 'POST')
    payment = call('/api/invoices/1/payments', 'POST', dict(requestId=str(uuid.uuid4()), amount=1.5, currency='USD'))[1]
    refund = dict(adjustmentId=str(uuid.uuid4()), kind='refund', amount=1.5, currency='USD', reason='Book was returned on time')
    status, created = call('/api/invoices/1/adjustments', 'POST', refund)
    assert status == 200 and created['createdBy'] == 'user:1:admin'
    assert call('/api/invoices/1/adjustments', 'POST', refund) == (200, created)
    details = call('/api/invoices/1/details')[1]
    assert details['status'] == 'refunded' and details['payment'] == payment and details['invoice']['amount'] == 1.5
    assert call('/api/invoices/1/adjustments', 'POST', dict(refund, adjustmentId=str(uuid.uuid4())))[0] == 409
    assert call('/api/invoices/1/adjustments', 'POST', dict(refund, reason=''))[0] == 400



def test_split_service_credentials(app, live_url, tmp_path):
    """Billing accepts only its API credential and reads loans with the library-read credential."""
    billing = start_billing(app, live_url, tmp_path, BillingApiToken='billing-api-credential',
                            LibraryReadToken=app.config['LIBRARY_READ_TOKEN'])
    try:
        url = next(billing)

        def issue(token):
            try:
                with urlopen(Request(url + '/api/invoices/1', method='POST',
                                     headers={'X-Service-Token': token}), timeout=10) as response:
                    return response.status
            except HTTPError as error:
                return error.code
        assert issue(app.config['LIBRARY_READ_TOKEN']) == 401
        assert issue('billing-api-credential') == 200
    finally:
        billing.close()
