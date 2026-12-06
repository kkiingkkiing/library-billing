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
    with app.app_context():
        conn = get_db_connection()
        conn.execute('''CREATE TABLE IF NOT EXISTS users (
            id INTEGER PRIMARY KEY, email TEXT NOT NULL UNIQUE,
            password_hash TEXT NOT NULL, patron_id TEXT NOT NULL UNIQUE,
            role TEXT NOT NULL DEFAULT 'member' CHECK(role IN ('member','admin')),
            created_at TEXT NOT NULL DEFAULT CURRENT_TIMESTAMP)''')
        if 'password' not in {row[1] for row in conn.execute('PRAGMA table_info(users)')}:
            conn.execute('ALTER TABLE users ADD COLUMN password TEXT')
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

def authorize():
    g.user = None
    if request.url_rule is None:
        return
    if request.endpoint == 'health':
        return
    if request.endpoint == 'api.returned_loan_list':
        token = current_app.config['BILLING_SERVICE_TOKEN']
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
    token = current_app.config['BILLING_SERVICE_TOKEN']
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
    # Authorize resource ownership before passing requests to C#.
    patron_match = re.search(r'/(?:members|loans)/(\d{6})(?:/|$)', path)
    if patron_match and not admin and patron_match[1] != g.user['patron_id']:
        return deny('This record belongs to another member.')
    loan_match = re.fullmatch(r'/api/billing/loans/(\d+)', path) or re.match(r'/billing-service/api/(?:invoices|loans)/(\d+)(?:/|$)', path)
    if loan_match and not admin:
        conn = get_db_connection()
        row = conn.execute('SELECT patron_id FROM borrow_records WHERE id=?', (loan_match[1],)).fetchone()
        conn.close()
        if not row or row['patron_id'] != g.user['patron_id']:
            return deny('Loan not available.', 404)
    if not admin:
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
                cur = conn.execute('INSERT INTO users(email,password_hash,password,patron_id) VALUES(?,?,?,?)',
                                   (email, '' if local_test else generate_password_hash(password, method='pbkdf2:sha256:600000'),
                                    password if local_test else None, patron))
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
        local_test = current_app.config['LOCAL_TEST_AUTH'] and request.remote_addr in ('127.0.0.1', '::1')
        matches = bool(row) and (row['password'] == password if local_test else check_password_hash(row['password_hash'], password))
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
