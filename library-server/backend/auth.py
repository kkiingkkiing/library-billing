"""Session authentication and authorization for library and billing routes."""
import hmac
import re
import secrets
import sqlite3
import click
from datetime import timedelta
from pathlib import Path
from flask import Blueprint, current_app, g, session, request, redirect, render_template, jsonify
from werkzeug.security import generate_password_hash, check_password_hash
from backend.database import get_db_connection

auth = Blueprint('auth', __name__)
PASSWORD_METHOD = 'pbkdf2:sha256:600000'

def init_auth(app):
    app.config.update(SESSION_COOKIE_HTTPONLY=True, SESSION_COOKIE_SAMESITE='Lax',
                      PERMANENT_SESSION_LIFETIME=timedelta(hours=8), MAX_CONTENT_LENGTH=1024*1024)
    app.config.setdefault('AUTH_REQUIRED', True)
    app.config.setdefault('LOCAL_TEST_AUTH', __import__('os').environ.get('LIBRARY_LOCAL_TEST_AUTH') == '1')
    app.config.setdefault('BILLING_SERVICE_TOKEN', __import__('os').environ.get('BillingServiceToken', ''))
    if not app.config['BILLING_SERVICE_TOKEN']:
        token_path = Path(app.config['DATABASE']).parent / '.billing-service-token'
        try:
            with token_path.open('x') as file:
                token_path.chmod(0o600)
                file.write(secrets.token_hex(32))
        except FileExistsError:
            pass
        app.config['BILLING_SERVICE_TOKEN'] = token_path.read_text().strip()
    # Separate credentials per direction: billing presents LIBRARY_READ_TOKEN to read loans,
    # the library presents BILLING_API_TOKEN to call billing. Both fall back to the shared legacy token.
    environ = __import__('os').environ
    app.config.setdefault('LIBRARY_READ_TOKEN', environ.get('LibraryReadToken') or app.config['BILLING_SERVICE_TOKEN'])
    app.config.setdefault('BILLING_API_TOKEN', environ.get('BillingApiToken') or app.config['BILLING_SERVICE_TOKEN'])
    with app.app_context():
        conn = get_db_connection()
        conn.execute('''CREATE TABLE IF NOT EXISTS users (
            id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE,
            password_hash TEXT NOT NULL, patron_id TEXT NOT NULL UNIQUE,
            role TEXT NOT NULL DEFAULT 'member' CHECK(role IN ('member','admin')),
            created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP)''')
        if 'password' not in {row[1] for row in conn.execute('PRAGMA table_info(users)')}:
            conn.execute('ALTER TABLE users ADD COLUMN password TEXT')
        # Older local-test accounts stored plaintext passwords; hash them and erase the plaintext.
        for row in conn.execute('SELECT id, password FROM users WHERE password IS NOT NULL').fetchall():
            conn.execute("UPDATE users SET password_hash=?, password=NULL WHERE id=?",
                         (generate_password_hash(row[1], method=PASSWORD_METHOD), row[0]))
        conn.execute('CREATE TABLE IF NOT EXISTS login_sessions (token_hash TEXT PRIMARY KEY, data TEXT NOT NULL, expires_at REAL NOT NULL)')
        conn.execute('CREATE TABLE IF NOT EXISTS login_attempts (ip TEXT NOT NULL, attempted_at REAL NOT NULL)')
        conn.commit()
        conn.close()
    from backend.session_store import DatabaseSessionInterface
    app.session_interface = DatabaseSessionInterface()
    app.register_blueprint(auth)
    app.before_request(authorize)

    @app.cli.command('set-user-role')
    @click.argument('login_id')
    @click.argument('role', type=click.Choice(['member', 'admin'], case_sensitive=False))
    def set_user_role(login_id, role):
        """Provision an account role from the trusted local server environment."""
        conn = get_db_connection()
        try:
            conn.execute('BEGIN IMMEDIATE')
            cursor = conn.execute('UPDATE users SET role=? WHERE email=?',
                                  (role.casefold(), login_id.strip().casefold()))
            if cursor.rowcount != 1:
                conn.rollback()
                raise click.ClickException('Login ID not found; no role was changed.')
            conn.commit()
        finally:
            conn.close()
        click.echo(f'Updated role for {login_id.strip()} to {role.casefold()}.')

def deny(message, status=403):
    return jsonify(error=message), status

# Billing bridge paths, by the kind of record their ID names. Paths not listed are administrator-only.
BRIDGE_PATRON = re.compile(r'members/([0-9]{6})/(?:invoices|unbilled)')
BRIDGE_LOAN = re.compile(r'(?:invoices|loans)/([0-9]+)(?:/details|/payments|/quote)?')
BRIDGE_OWNER_CHECKED_LATER = re.compile(r'payments/[0-9a-fA-F-]{36}')


def check_ownership(patron_id):
    """Deny a member access to another member's records, using the matched route's own arguments."""
    args = request.view_args or {}
    owner, loan_id = args.get('patron_id'), args.get('loan_id')
    if request.endpoint == 'billing.bridge':
        path = args.get('path', '')
        if match := BRIDGE_PATRON.fullmatch(path):
            owner = match[1]
        elif match := BRIDGE_LOAN.fullmatch(path):
            loan_id = int(match[1])
        elif not BRIDGE_OWNER_CHECKED_LATER.fullmatch(path):
            return deny('Administrator access required.')
    if owner is not None and owner != patron_id:
        return deny('This record belongs to another member.')
    if loan_id is not None:
        conn = get_db_connection()
        try:
            row = conn.execute('SELECT patron_id FROM borrow_records WHERE id=?', (loan_id,)).fetchone()
        finally:
            conn.close()
        if not row or row['patron_id'] != patron_id:
            return deny('Loan not available.', 404)
    return None


def authorize():
    g.user = None
    if request.url_rule is None:
        return
    if request.endpoint == 'health':
        return
    if request.endpoint == 'api.returned_loan_list':
        token = current_app.config['LIBRARY_READ_TOKEN']
        if token and hmac.compare_digest(request.headers.get('X-Service-Token', ''), token):
            return
        return deny('Service credential required.', 401)
    if not current_app.config['AUTH_REQUIRED']:
        return
    conn = get_db_connection()
    try:
        if session.get('user_id'):
            row = conn.execute('SELECT id,email,patron_id,role FROM users WHERE id=?', (session['user_id'],)).fetchone()
            g.user = dict(row) if row else None
    finally:
        conn.close()
    path = request.path
    token = current_app.config['LIBRARY_READ_TOKEN']
    internal = bool(token) and hmac.compare_digest(request.headers.get('X-Service-Token',''), token)
    # Service credentials grant only the two read-only integration endpoints.
    if internal and request.method == 'GET' and (re.fullmatch(r'/api/billing/loans/\d+', path)
            or re.fullmatch(r'/api/billing/members/\d{6}/returned', path)):
        return
    public = path in ('/', '/catalog', '/search', '/login', '/register', '/health') or path.startswith('/static/')
    if not public and not g.user:
        if path.startswith(('/api/', '/billing-service/')):
            return deny('Please log in.', 401)
        return redirect('/login')
    if request.method == 'POST' and request.origin and request.origin != request.host_url.rstrip('/'):
        return deny('Cross-origin submission is not allowed.')
    if not g.user:
        return
    admin = g.user['role'] == 'admin'
    if (path.startswith(('/billing-service/api/reports/', '/billing-service/api/audit/'))
            or re.fullmatch(r'/billing-service/api/invoices/\d+/adjustments', path)) and not admin:
        return deny('Administrator access required.')
    if not admin:
        denied = check_ownership(g.user['patron_id'])
        if denied:
            return denied
        session['patron_id'] = g.user['patron_id']

@auth.route('/register', methods=['GET', 'POST'])
def register():
    error = None
    if request.method == 'POST':
        # Legacy column name retained for existing accounts; now also stores login IDs.
        email = request.form.get('username', request.form.get('email', '')).strip().casefold()
        local_test = current_app.config['LOCAL_TEST_AUTH'] and request.remote_addr in ('127.0.0.1', '::1')
        # Normal ID/password validation stays disabled only for explicit local testing.
        minimum = 1 if local_test else 10
        password = request.form.get('password','')
        # Previous email validation: re.fullmatch(r'[^\s@]+@[^\s@]+\.[^\s@]+', email)
        if not (1 if local_test else 2) <= len(email) <= 254 or (not local_test and any(c.isspace() for c in email)):
            error = 'Use an ID of at least 2 characters without spaces.'
        elif not minimum <= len(password) <= 128:
            error = f'Use a password between {minimum} and 128 characters.'
        else:
            conn = get_db_connection()
            try:
                conn.execute('BEGIN IMMEDIATE')
                # Never attach old demo loans to a newly registered account.
                while True:
                    patron = str(secrets.randbelow(900000) + 100000)
                    if not conn.execute('SELECT 1 FROM users WHERE patron_id=? UNION SELECT 1 FROM borrow_records WHERE patron_id=?', (patron,patron)).fetchone():
                        break
                # Local test mode relaxes length rules only; passwords are always hashed.
                cur = conn.execute('INSERT INTO users(email,password_hash,patron_id) VALUES(?,?,?)',
                                   (email, generate_password_hash(password, method=PASSWORD_METHOD), patron))
                conn.commit()
                session.clear()
                session.update(user_id=cur.lastrowid, patron_id=patron)
                session.permanent = True
                return redirect('/catalog')
            except sqlite3.IntegrityError:
                conn.rollback()
                error = 'Unable to register with this ID. Try logging in.'
            finally:
                conn.close()
    return render_template('auth.html', register=True, error=error), 400 if error else 200

@auth.route('/login', methods=['GET', 'POST'])
def login():
    error = None
    if request.method == 'POST':
        import time
        conn = get_db_connection()
        now = time.time()
        conn.execute('BEGIN IMMEDIATE')
        conn.execute('DELETE FROM login_attempts WHERE attempted_at < ?', (now - 60,))
        attempts = conn.execute('SELECT COUNT(*) FROM login_attempts WHERE ip=?', (request.remote_addr,)).fetchone()[0]
        if attempts >= 10:
            conn.commit()
            conn.close()
            return render_template('auth.html', register=False, error='Too many attempts. Try again in one minute.'), 429
        conn.execute('INSERT INTO login_attempts VALUES(?,?)', (request.remote_addr, now))
        conn.commit()
        row = conn.execute('SELECT * FROM users WHERE email=?', (request.form.get('username', request.form.get('email', '')).strip().casefold(),)).fetchone()
        conn.close()
        if len(request.form.get('password','')) < 10 and not (current_app.config['LOCAL_TEST_AUTH'] and request.remote_addr in ('127.0.0.1', '::1')):
            row = None
        password = request.form.get('password', '')
        matches = bool(row) and bool(row['password_hash']) and check_password_hash(row['password_hash'], password)
        if matches:
            session.clear()
            session.update(user_id=row['id'], patron_id=row['patron_id'])
            session.permanent = True
            return redirect('/catalog')
        error = 'Incorrect ID or password.'
    return render_template('auth.html', register=False, error=error), 400 if error else 200

@auth.post('/logout')
def logout():
    session.clear()
    return redirect('/catalog')
