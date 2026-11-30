"""A member's button-driven sample loans, using the real library and billing stores."""
import json
import secrets
from contextlib import closing
from datetime import date, datetime, timedelta
from uuid import uuid4
from flask import Blueprint, abort, current_app, flash, g, redirect, render_template, request, session
from backend.database import get_db_connection
from backend.library_clock import library_now
from backend.library_service import borrow_in_transaction, return_book_by_patron
from backend.routes.billing_routes import billing_request

demo_bp = Blueprint('billing_demo', __name__)
CASE = """SELECT c.*, r.patron_id, r.book_id, r.return_date, substr(r.due_date,1,10) AS due,
                 b.title FROM billing_demo_cases c JOIN borrow_records r ON r.id=c.loan_id
                 JOIN books b ON b.id=r.book_id WHERE c.owner=? ORDER BY c.loan_id DESC LIMIT 1"""


def billing(path, payload=None, optional=False):
    url = current_app.config['BILLING_BASE_URL'].rstrip('/') + '/api/' + path
    response = current_app.make_response(billing_request(url, 'GET' if payload is None else 'POST',
                                                        None if payload is None else json.dumps(payload).encode()))
    if optional and response.status_code == 404:
        return None
    body = response.get_json(silent=True) or {}
    if response.status_code >= 400:
        raise ValueError(body.get('error') or body.get('detail') or 'Billing unavailable. Try again.')
    return body


def start_case(owner, previous):
    with closing(get_db_connection()) as conn, conn:
        conn.execute('BEGIN IMMEDIATE')
        current = conn.execute(CASE, (owner,)).fetchone()
        if (current['loan_id'] if current else 0) != previous:
            return
        if current and not current['return_date']:
            raise ValueError('Return the current book first.')
        book = conn.execute('SELECT id FROM books WHERE available_copies>0 ORDER BY available_copies DESC,id LIMIT 1').fetchone()
        if not book:
            raise ValueError('No copies available for a sample loan.')
        patron = current['patron_id'] if current else None
        while patron is None:
            candidate = f'0{secrets.randbelow(100000):05d}'
            if not conn.execute('SELECT 1 FROM borrow_records WHERE patron_id=? UNION SELECT 1 FROM users WHERE patron_id=?',
                                (candidate, candidate)).fetchone():
                patron = candidate
        now = library_now()
        ok, message = borrow_in_transaction(conn, patron, book['id'], now)
        if not ok:
            raise ValueError(message)
        conn.execute('INSERT INTO billing_demo_cases VALUES(last_insert_rowid(),?,?,?)',
                     (owner, now.date().isoformat(), str(uuid4())))


@demo_bp.route('/billing-demo', methods=['GET', 'POST'])
def workspace():
    if not current_app.config['DEMO_CLOCK']:
        abort(404)
    owner = str(g.user['id']) if g.user else session.setdefault('demo_owner', str(uuid4()))
    with closing(get_db_connection()) as conn:
        case = conn.execute(CASE, (owner,)).fetchone()
    loan_id = case['loan_id'] if case else 0
    invoice_path = f'invoices/{loan_id}'
    details = quote = None
    try:
        if request.method == 'POST':
            if request.form.get('loan', type=int) != loan_id:
                raise ValueError('The sample has changed. Review the current loan.')
            action = request.form.get('action')
            if action == 'start':
                if case:
                    existing = billing(invoice_path + '/details', optional=True)
                    if not existing or existing['balance'] > 0:
                        raise ValueError('Finish the current sample first.')
                start_case(owner, loan_id)
            elif not case:
                raise ValueError('Start a sample loan first.')
            elif action in ('0', '1', '3'):
                day = date.fromisoformat(case['due']) + timedelta(days=int(action))
                with closing(get_db_connection()) as conn, conn:
                    conn.execute('UPDATE billing_demo_cases SET demo_date=? WHERE loan_id=?', (day.isoformat(), loan_id))
            elif action == 'return':
                if not case['return_date']:
                    when = datetime.fromisoformat(case['demo_date']+'T12:00').replace(tzinfo=library_now().tzinfo)
                    ok, message = return_book_by_patron(case['patron_id'], case['book_id'], returned_at=when, expected_id=loan_id)
                    if not ok:
                        raise ValueError(message)
                billing(invoice_path, {})
            elif action == 'pay':
                invoice = billing(invoice_path)
                billing(invoice_path + '/payments', dict(requestId=case['payment_key'], amount=invoice['amount'], currency=invoice['currency']))
            return redirect('/billing-demo', 303)
        if case:
            if case['return_date']:
                details = billing(invoice_path + '/details', optional=True)
            else:
                quote = billing(f"loans/{loan_id}/quote?asOf={case['demo_date']}")
    except ValueError as error:
        flash(str(error), 'error')
        if request.method == 'POST':
            return redirect('/billing-demo', 303)
    return render_template('billing_demo.html', case=case, details=details, quote=quote)
