"""Flask UI and a fixed-destination bridge to the C# billing API."""
from contextlib import closing
import re
import json
from flask import g
from urllib.request import Request, urlopen
from urllib.error import HTTPError, URLError
from flask import Blueprint, current_app, jsonify, render_template, request, session
from backend.database import get_db_connection
from backend.library_clock import library_now

billing_bp = Blueprint('billing', __name__)


@billing_bp.get('/my-loans')
def my_loans():
    return render_template('my_loans.html', patron_id=session.get('patron_id', '654321'),
                           demo_clock=current_app.config['DEMO_CLOCK'])


@billing_bp.get('/billing-assets/billing.js')
def script():
    return current_app.send_static_file('billing.js')


@billing_bp.get('/api/billing/members/<patron_id>/active')
def active(patron_id):
    if not re.fullmatch(r'[0-9]{6}', patron_id):
        return jsonify(error='Use a 6-digit member ID.'), 400
    with closing(get_db_connection()) as conn:
        rows = conn.execute('''SELECT r.id, r.book_id, r.due_date, b.title
            FROM borrow_records r JOIN books b ON b.id=r.book_id
            WHERE r.patron_id=? AND r.return_date IS NULL ORDER BY r.id DESC''', (patron_id,)).fetchall()
    return jsonify(loans=[dict(row) for row in rows], assessed_date=library_now().date().isoformat())


@billing_bp.route('/billing-service/api/<path:path>', methods=['GET', 'POST'])
def bridge(path):
    allowed = {
        'GET': r'(members/[0-9]{6}/(invoices|unbilled)|invoices/[0-9]+(/details)?|payments/[0-9a-fA-F-]{36}|loans/[0-9]+/quote|reports/invoices\.xml|reports/monthly|audit/loans/[0-9]+)',
        'POST': r'invoices/[0-9]+(/payments|/adjustments)?',
    }
    if not re.fullmatch(allowed[request.method], path):
        return jsonify(error='Unknown billing operation.'), 404
    url = current_app.config['BILLING_BASE_URL'].rstrip('/') + '/api/' + path
    if path.endswith('/quote'):
        # The date comes from the server's clock, never an arbitrary forwarded query.
        url += '?asOf=' + library_now().date().isoformat()
    elif path == 'reports/monthly':
        month = request.args.get('month', '')
        if not re.fullmatch(r'[0-9]{4}-(0[1-9]|1[0-2])', month):
            return jsonify(error='Use month format yyyy-MM.'), 400
        url += '?month=' + month
    return billing_request(url, request.method, request.get_data() if request.method == 'POST' else None)


def billing_request(url, method, data=None):
    user = getattr(g, 'user', None)
    # Billing records this actor in its audit trail for every invoice, payment and read.
    actor = f"user:{user['id']}:{user['role']}" if user else 'service:library'
    upstream = Request(url, data=data, method=method, headers={
        'Content-Type': 'application/json', 'X-Service-Token': current_app.config['BILLING_SERVICE_TOKEN'],
        'X-Request-ID': g.request_id, 'X-Actor': actor})
    try:
        with urlopen(upstream, timeout=7) as response:
            payload = response.read()
            if current_app.config['AUTH_REQUIRED'] and '/api/payments/' in url and g.user['role'] != 'admin':
                payment = json.loads(payload)
                with closing(get_db_connection()) as conn:
                    owner = conn.execute('SELECT patron_id FROM borrow_records WHERE id=?', (payment.get('loanId'),)).fetchone()
                if not owner or owner['patron_id'] != g.user['patron_id']:
                    return jsonify(error='Payment not available.'), 404
            return current_app.response_class(payload, status=response.status,
                                               content_type=response.headers.get('Content-Type', 'application/json'))
    except HTTPError as error:
        with error:
            result = current_app.response_class(error.read(), status=error.code,
                                                content_type=error.headers.get('Content-Type', 'application/octet-stream'))
            retry = error.headers.get('Retry-After', '')
            if retry.isascii() and retry.isdigit() and len(retry) <= 3:
                result.headers['Retry-After'] = str(min(300, max(1, int(retry))))
            return result
    except (URLError, TimeoutError, OSError):
        return jsonify(error='Billing service unavailable. Loans and returns are still available.'), 503


@billing_bp.get('/api/billing/members/<patron_id>/history')
def returned_history(patron_id):
    from datetime import datetime
    from zoneinfo import ZoneInfo
    if not re.fullmatch(r'[0-9]{6}', patron_id):
        return jsonify(error='Use a 6-digit member ID.'), 400

    def local_date(value):
        parsed = datetime.fromisoformat(value)
        if parsed.tzinfo is not None:
            parsed = parsed.astimezone(ZoneInfo('America/Toronto'))
        return parsed.date()

    with closing(get_db_connection()) as conn:
        rows = conn.execute('''SELECT r.id, b.title, b.author, r.borrow_date, r.return_date
            FROM borrow_records r JOIN books b ON b.id=r.book_id
            WHERE r.patron_id=? AND r.return_date IS NOT NULL
            ORDER BY r.return_date DESC, r.id DESC''', (patron_id,)).fetchall()
    history = []
    for row in rows:
        item = dict(row)
        try:
            borrowed, returned = local_date(row['borrow_date']), local_date(row['return_date'])
            item.update(borrow_date=borrowed.isoformat(), return_date=returned.isoformat(),
                        days_borrowed=(returned-borrowed).days if returned >= borrowed else None)
        except (TypeError, ValueError):
            item.update(borrow_date=None, return_date=None, days_borrowed=None)
        history.append(item)
    return jsonify(loans=history)
